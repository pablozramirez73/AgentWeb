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

        var result = (await runner.RunAsync(1, steps, CancellationToken.None).WaitAsync(Timeout)).Text;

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

        Assert.Equal("da solo", (await runner.RunAsync(2, steps, CancellationToken.None).WaitAsync(Timeout)).Text);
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

        Assert.Equal(TaskWorkflow.MaxSubtasks.ToString(), (await runner.RunAsync(3, steps, CancellationToken.None).WaitAsync(Timeout)).Text);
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

        var result = (await restarted.Services.GetRequiredService<TaskWorkflowRunner>().RunAsync(taskId, again, CancellationToken.None).WaitAsync(Timeout)).Text;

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

// L'approvazione degli strumenti come RequestPort del workflow: la card aperta ferma il workflow (con checkpoint), la risposta
// lo fa ripartire da lì, anche dopo un riavvio. Passi finti: la card e la ripresa sono simulate.
public sealed class TaskWorkflowApprovalTests
{
    static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    // Passi con una card di approvazione: compose apre la card firstCard; la ripresa ne apre un'altra se again è indicato.
    sealed class Fake
    {
        public int Planned, Composed, Resumed;
        public long? OpenAfterCompose;
        public long? OpenAfterResume;
        public readonly Dictionary<long, ApprovalAnswer> Answers = [];
        public readonly List<ApprovalDecision> Decisions = [];
        long? opened;

        public TaskWorkflowSteps Steps => new(
            _ => { Interlocked.Increment(ref Planned); return Task.FromResult<IReadOnlyList<Subtask>>([]); },
            (_, _) => Task.FromResult(""),
            (_, _) => { Interlocked.Increment(ref Composed); opened = OpenAfterCompose; OpenAfterCompose = null; return Task.FromResult("aspetto l'ok"); },
            (_, _) => { var card = opened; opened = null; return Task.FromResult<ApprovalCard?>(card is { } id ? new ApprovalCard(id, $"stato-{id}") : null); },
            (cardId, _) => Task.FromResult<ApprovalAnswer?>(Answers.GetValueOrDefault(cardId)),
            (decision, _) =>
            {
                Interlocked.Increment(ref Resumed);
                Decisions.Add(decision);
                opened = OpenAfterResume; OpenAfterResume = null;
                return Task.FromResult($"fatto con {decision.Request.State}: {(decision.Approved ? "sì" : "no")} da {decision.By}");
            });
    }

    [Fact]
    public async Task OpenCard_StopsTheWorkflow_KeepingTheCheckpoints_ThenTheAnswerResumesIt()
    {
        const int taskId = 51;
        using var app = new TestApp();
        var runner = app.Services.GetRequiredService<TaskWorkflowRunner>();
        var fake = new Fake { OpenAfterCompose = 9 };

        Assert.Equal("aspetto l'ok", (await runner.RunAsync(taskId, fake.Steps, CancellationToken.None).WaitAsync(Timeout)).Text);
        Assert.True(await runner.HasCheckpointAsync(taskId, CancellationToken.None));
        Assert.Equal(0, fake.Resumed);

        fake.Answers[9] = new(true, "alice@test.it");
        var result = (await runner.RunAsync(taskId, fake.Steps, CancellationToken.None).WaitAsync(Timeout)).Text;

        Assert.Equal("fatto con stato-9: sì da alice@test.it", result);
        Assert.Equal((1, 1, 1), (fake.Planned, fake.Composed, fake.Resumed)); // né piano né composizione rifatti
        Assert.Equal(9, Assert.Single(fake.Decisions).Request.CardId);
        Assert.False(await runner.HasCheckpointAsync(taskId, CancellationToken.None));
    }

    // Server riavviato mentre il task aspetta la card: la richiesta in sospeso è nel checkpoint su Postgres.
    [Fact]
    public async Task AfterARestart_TheWaitingRequestIsStillThere_AndARejectionReachesTheAgent()
    {
        const int taskId = 52;
        using var first = new TestApp();
        Assert.Equal(new TaskWorkflowResult("aspetto l'ok", Waiting: true), await first.Services.GetRequiredService<TaskWorkflowRunner>()
            .RunAsync(taskId, new Fake { OpenAfterCompose = 3 }.Steps, CancellationToken.None).WaitAsync(Timeout));

        using var restarted = new TestApp(sharedDatabase: first.Database);
        var fake = new Fake();
        fake.Answers[3] = new(false, "bob@test.it");
        var result = (await restarted.Services.GetRequiredService<TaskWorkflowRunner>().RunAsync(taskId, fake.Steps, CancellationToken.None).WaitAsync(Timeout)).Text;

        Assert.Equal("fatto con stato-3: no da bob@test.it", result);
        Assert.Equal((0, 0, 1), (fake.Planned, fake.Composed, fake.Resumed));
    }

    // La ripresa chiede un altro strumento: il workflow torna sul RequestPort con la card nuova, poi finisce.
    [Fact]
    public async Task Resume_CanAskForAnotherApproval()
    {
        const int taskId = 53;
        using var app = new TestApp();
        var runner = app.Services.GetRequiredService<TaskWorkflowRunner>();
        var fake = new Fake { OpenAfterCompose = 1, OpenAfterResume = 2 };
        await runner.RunAsync(taskId, fake.Steps, CancellationToken.None).WaitAsync(Timeout);

        fake.Answers[1] = new(true, "alice@test.it");
        Assert.Equal("fatto con stato-1: sì da alice@test.it", (await runner.RunAsync(taskId, fake.Steps, CancellationToken.None).WaitAsync(Timeout)).Text);
        Assert.True(await runner.HasCheckpointAsync(taskId, CancellationToken.None)); // ferma sulla card 2

        fake.Answers[2] = new(true, "alice@test.it");
        Assert.Equal("fatto con stato-2: sì da alice@test.it", (await runner.RunAsync(taskId, fake.Steps, CancellationToken.None).WaitAsync(Timeout)).Text);
        Assert.Equal([1L, 2L], fake.Decisions.Select(d => d.Request.CardId));
        Assert.False(await runner.HasCheckpointAsync(taskId, CancellationToken.None));
    }

    // Task ripartito senza risposta alla card (es. una risposta a testo nel thread): come prima dei workflow, si riparte da capo.
    [Fact]
    public async Task UnansweredCard_OnAnotherRun_StartsOver()
    {
        const int taskId = 54;
        using var app = new TestApp();
        var runner = app.Services.GetRequiredService<TaskWorkflowRunner>();
        var fake = new Fake { OpenAfterCompose = 4 };
        await runner.RunAsync(taskId, fake.Steps, CancellationToken.None).WaitAsync(Timeout);

        Assert.Equal("aspetto l'ok", (await runner.RunAsync(taskId, fake.Steps, CancellationToken.None).WaitAsync(Timeout)).Text);

        Assert.Equal((2, 2, 0), (fake.Planned, fake.Composed, fake.Resumed));
        Assert.False(await runner.HasCheckpointAsync(taskId, CancellationToken.None)); // nessuna card nuova: lavoro concluso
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
