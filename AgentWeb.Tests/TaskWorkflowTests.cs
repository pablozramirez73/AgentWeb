using System.Collections.Concurrent;
using AgentWeb.Web;
using Microsoft.Extensions.DependencyInjection;

namespace AgentWeb.Tests;

// I task come workflow MAF: piano, sotto-compiti in parallelo (fan-out/fan-in), composizione, checkpoint su Postgres.
// I passi sono finti (niente LLM): qui si verificano ordine, parallelismo, ripresa dopo un riavvio e pulizia dei checkpoint.
public sealed class TaskWorkflowTests
{
    static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    static Subtask[] Plan(params string[] agents) => [.. agents.Select(a => new Subtask(a, $"parte di {a}"))];

    static string Compose(IReadOnlyList<SubtaskResult> results) =>
        "risultato: " + string.Join(" | ", results.Select(r => $"{r.Subtask!.Agent}={r.Answer}"));

    [Fact]
    public async Task Subtasks_RunInParallel_AndComposeSeesThemInPlanOrder()
    {
        using var app = new TestApp();
        var runner = app.Services.GetRequiredService<TaskWorkflowRunner>();
        // Ogni sotto-compito aspetta che siano partiti tutti e tre: in sequenza il test scadrebbe.
        var started = 0;
        var allStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskWorkflowSteps steps = new(
            _ => Task.FromResult<IReadOnlyList<Subtask>>(Plan("Alfa", "Beta", "Gamma")),
            async (s, ct) =>
            {
                if (Interlocked.Increment(ref started) == 3) allStarted.SetResult();
                await allStarted.Task.WaitAsync(Timeout, ct);
                await Task.Delay(s.Agent == "Alfa" ? 200 : 0, ct); // Alfa finisce per ultimo: l'ordine resta quello del piano
                return s.Agent.ToLowerInvariant();
            },
            (results, _) => Task.FromResult(Compose(results)));

        var result = await runner.RunAsync(1, steps, CancellationToken.None).WaitAsync(Timeout);

        Assert.Equal("risultato: Alfa=alfa | Beta=beta | Gamma=gamma", result);
    }

    [Fact]
    public async Task EmptyPlan_GoesStraightToCompose()
    {
        using var app = new TestApp();
        var runner = app.Services.GetRequiredService<TaskWorkflowRunner>();
        var consulted = 0;
        IReadOnlyList<SubtaskResult>? seen = null;
        TaskWorkflowSteps steps = new(
            _ => Task.FromResult<IReadOnlyList<Subtask>>([]),
            (_, _) => { Interlocked.Increment(ref consulted); return Task.FromResult(""); },
            (results, _) => { seen = results; return Task.FromResult("da solo"); });

        Assert.Equal("da solo", await runner.RunAsync(2, steps, CancellationToken.None).WaitAsync(Timeout));
        Assert.Equal(0, consulted);
        Assert.Empty(seen!);
    }

    [Fact]
    public async Task Plan_IsCappedAtMaxSubtasks()
    {
        using var app = new TestApp();
        var runner = app.Services.GetRequiredService<TaskWorkflowRunner>();
        var consulted = new ConcurrentBag<string>();
        TaskWorkflowSteps steps = new(
            _ => Task.FromResult<IReadOnlyList<Subtask>>(Plan("A", "B", "C", "D", "E", "F")),
            (s, _) => { consulted.Add(s.Agent); return Task.FromResult("ok"); },
            (results, _) => Task.FromResult(results.Count.ToString()));

        Assert.Equal(TaskWorkflow.MaxSubtasks.ToString(), await runner.RunAsync(3, steps, CancellationToken.None).WaitAsync(Timeout));
        Assert.Equal(["A", "B", "C", "D"], consulted.Order());
    }

    // Server spento mentre chi coordina compone: i checkpoint restano. Il server riavviato (stesso DB) riprende dalla
    // composizione, senza rifare il piano né i sotto-compiti già conclusi; a lavoro finito i checkpoint spariscono.
    [Fact]
    public async Task AfterARestart_ResumesFromTheLastCheckpoint_WithoutRedoingFinishedSteps()
    {
        const int taskId = 42;
        using var first = new TestApp();
        using (var shutdown = new CancellationTokenSource())
        {
            var composing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskWorkflowSteps steps = new(
                _ => Task.FromResult<IReadOnlyList<Subtask>>(Plan("Alfa", "Beta")),
                (s, _) => Task.FromResult($"{s.Agent} fatto"),
                async (_, ct) =>
                {
                    composing.SetResult();
                    await Task.Delay(Timeout, ct); // il server si spegne a metà composizione
                    return "mai";
                });
            var run = first.Services.GetRequiredService<TaskWorkflowRunner>().RunAsync(taskId, steps, shutdown.Token);
            await composing.Task.WaitAsync(Timeout);
            await shutdown.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(Timeout));
        }
        var store = first.Services.GetRequiredService<WorkflowCheckpointStore>();
        Assert.NotEmpty(await store.RetrieveIndexAsync(TaskWorkflow.SessionId(taskId)));

        using var restarted = new TestApp(sharedDatabase: first.Database);
        var planned = 0;
        var consulted = 0;
        TaskWorkflowSteps again = new(
            _ => { Interlocked.Increment(ref planned); return Task.FromResult<IReadOnlyList<Subtask>>([]); },
            (_, _) => { Interlocked.Increment(ref consulted); return Task.FromResult(""); },
            (results, _) => Task.FromResult(Compose(results)));

        var result = await restarted.Services.GetRequiredService<TaskWorkflowRunner>().RunAsync(taskId, again, CancellationToken.None).WaitAsync(Timeout);

        Assert.Equal("risultato: Alfa=Alfa fatto | Beta=Beta fatto", result);
        Assert.Equal(0, planned);
        Assert.Equal(0, consulted);
        Assert.Empty(await store.RetrieveIndexAsync(TaskWorkflow.SessionId(taskId)));
    }

    // Un passo che fallisce: l'errore originale esce (il task diventa Fallito con il suo messaggio), niente da riprendere.
    [Fact]
    public async Task FailingStep_SurfacesTheError_AndForgetsTheCheckpoints()
    {
        using var app = new TestApp();
        var runner = app.Services.GetRequiredService<TaskWorkflowRunner>();
        TaskWorkflowSteps steps = new(
            _ => Task.FromResult<IReadOnlyList<Subtask>>(Plan("Alfa")),
            (_, _) => Task.FromResult("ok"),
            (_, _) => throw new InvalidOperationException("modello giù"));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => runner.RunAsync(7, steps, CancellationToken.None).WaitAsync(Timeout));

        Assert.Equal("modello giù", error.Message);
        Assert.Empty(await app.Services.GetRequiredService<WorkflowCheckpointStore>().RetrieveIndexAsync(TaskWorkflow.SessionId(7)));
    }
}

public sealed class TaskPlanParserTests
{
    static readonly string[] Team = ["Capo", "Esperto", "Grafico", "Revisore", "Traduttore", "Analista"];

    [Fact]
    public void ReadsJson_InsideTextOrFences_KeepingOnlyTeammates()
    {
        var text = """
            Ecco il piano:
            ```json
            {"subtasks":[
              {"agent":"@esperto","question":"stima i costi"},
              {"agent":"Sconosciuto","question":"x"},
              {"agent":"Capo","question":"me stesso"},
              {"agent":"Esperto","question":"doppione"},
              {"agent":"Grafico","question":"  "},
              {"agent":"Revisore","question":"rileggi"}
            ]}
            ```
            """;

        var plan = TaskPlanParser.Parse(text, Team, "Capo");

        Assert.Equal([new Subtask("Esperto", "stima i costi"), new Subtask("Revisore", "rileggi")], plan);
    }

    [Fact]
    public void KeepsAtMostMaxSubtasks()
    {
        var text = """{"subtasks":[{"agent":"Esperto","question":"1"},{"agent":"Grafico","question":"2"},{"agent":"Revisore","question":"3"},{"agent":"Traduttore","question":"4"},{"agent":"Analista","question":"5"}]}""";
        Assert.Equal(TaskWorkflow.MaxSubtasks, TaskPlanParser.Parse(text, Team, "Capo").Count);
    }

    [Theory]
    [InlineData("")]
    [InlineData("niente da dividere")]
    [InlineData("""{"subtasks":[]}""")]
    [InlineData("""{"subtasks":"Esperto"}""")]
    [InlineData("""{"subtasks":[{"agent":1,"question":true}]}""")]
    [InlineData("{ non è json }")]
    public void UnreadableOrEmpty_MeansNoPlan(string text) => Assert.Empty(TaskPlanParser.Parse(text, Team, "Capo"));
}
