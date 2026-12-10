using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentWeb.Shared.Agents;
using AgentWeb.Shared.Workspace;
using AgentWeb.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AgentWeb.Tests;

// Fase 2 dell'orchestratore: piani (un task diviso in passi con dipendenze), approvazioni e flussi riutilizzabili.
public sealed class Phase15PlansAndFlowsTests
{
    const string Alice = "alice@test.it";

    static LlmProviderConfig Llm(FakeLlm llm, string model) => new() { Kind = LlmKinds.OpenAI, Url = llm.Url + "/v1", ApiKey = "k", DefaultModel = model };

    static string PlanModel(params object[] steps) => "plan:" + JsonSerializer.Serialize(new { steps }, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    // Capo divide il lavoro (il suo modello chiama plan_tasks con i passi dati); Esperto risponde subito, Lento in 1,5 s, Rotto fallisce.
    static AgentSettings Team(FakeLlm llm, string capoModel) => new()
    {
        LocalAgents =
        [
            new() { Name = "Capo", Prompt = "Coordini il lavoro.", Llm = Llm(llm, capoModel) },
            new() { Name = "Esperto", Prompt = "Dai pareri tecnici.", Llm = Llm(llm, "esperto") },
            new() { Name = "Lento", Prompt = "Rispondi con calma.", Llm = Llm(llm, "lento") },
            new() { Name = "Rotto", Prompt = "Non funzioni.", Llm = Llm(llm, "rotto") },
        ],
    };

    static async Task<(HttpClient Alice, int Channel)> WorldAsync(TestApp app, AgentSettings settings, params string[] agents)
    {
        await File.WriteAllTextAsync(Path.Combine(app.Dir, "agentsettings.json"), JsonSerializer.Serialize(settings));
        await app.CreateUserAsync(Alice);
        var alice = await app.LoginAsync(Alice);
        var c = (await (await alice.PostAsJsonAsync("/api/workspace/channels", new NewChannelRequest("piani"))).Content.ReadFromJsonAsync<ChannelDto>())!;
        foreach (var a in agents) (await alice.PostAsJsonAsync($"/api/workspace/channels/{c.Id}/agents", new { name = a })).EnsureSuccessStatusCode();
        return (alice, c.Id);
    }

    static async Task<TaskDto> NewTaskAsync(HttpClient alice, int channel, string assignee) =>
        (await (await alice.PostAsJsonAsync($"/api/workspace/channels/{channel}/tasks", new NewTaskRequest("Analisi", "Analizza il progetto", assignee)))
            .Content.ReadFromJsonAsync<TaskDto>())!;

    static async Task<List<TaskDto>> WaitForTasksAsync(HttpClient alice, int channel, Func<List<TaskDto>, bool> done)
    {
        for (var i = 0; i < 250; i++)
        {
            var tasks = (await alice.GetFromJsonAsync<List<TaskDto>>($"/api/workspace/channels/{channel}/tasks"))!;
            if (done(tasks)) return tasks;
            await Task.Delay(100);
        }
        throw new TimeoutException("I task non hanno raggiunto lo stato atteso entro 25 s.");
    }

    static async Task WaitForMessageAsync(HttpClient alice, int channel, Func<MessageDto, bool> match)
    {
        for (var i = 0; i < 100; i++)
        {
            if ((await MessagesAsync(alice, channel)).Any(match)) return;
            await Task.Delay(100);
        }
        throw new TimeoutException("Messaggio atteso non arrivato entro 10 s.");
    }

    static Task<List<MessageDto>> MessagesAsync(HttpClient alice, int channel) =>
        alice.GetFromJsonAsync<List<MessageDto>>($"/api/workspace/channels/{channel}/messages")!;

    // Il passo 2 parte solo quando il passo 1 è fatto, e riceve il suo risultato; finiti i passi il task torna al capo,
    // che compone il risultato da quelli dei passi.
    [Fact]
    public async Task Plan_RunsStepsInDependencyOrder_ThenReturnsToTheCoordinator()
    {
        await using var llm = await FakeLlm.StartAsync("parere dell'esperto");
        using var app = new TestApp();
        var model = PlanModel(new { title = "Raccolta", description = "Raccogli i dati", assignee = "Esperto" },
                              new { title = "Revisione", description = "Rivedi i dati", assignee = "Lento", after = new[] { 1 } });
        var (alice, channel) = await WorldAsync(app, Team(llm, model), "Capo", "Esperto", "Lento");
        using var _ = alice;
        var task = await NewTaskAsync(alice, channel, "Capo");

        var tasks = await WaitForTasksAsync(alice, channel, ts => ts.Single(t => t.Id == task.Id).Status == WorkStatus.Done);
        var parent = tasks.Single(t => t.Id == task.Id);
        Assert.Equal("composto ok", parent.Result);
        var steps = tasks.Where(t => t.ParentTaskId == task.Id).OrderBy(t => t.Id).ToList();
        Assert.Equal(2, steps.Count);
        Assert.All(steps, s => Assert.Equal(WorkStatus.Done, s.Status));
        Assert.Equal(("Esperto", "Lento"), (steps[0].Assignee, steps[1].Assignee));
        Assert.Null(steps[0].DependsOn);
        Assert.Equal([steps[0].Id], steps[1].DependsOn!);
        Assert.Equal("Capo", steps[1].CreatedBy);

        // Il passo dopo ha nel prompt la richiesta generale e il risultato del passo prima.
        var lento = Assert.Single(llm.PromptsSeen["lento"]);
        Assert.Contains("Richiesta generale", lento);
        Assert.Contains("Risultati dei passi da cui dipende", lento);
        Assert.Contains("parere dell'esperto", lento);
        // Il capo ha lavorato due volte: piano, poi composizione; i passi sono partiti uno dopo l'altro.
        // Lo storico si scrive a fine lavoro, dopo il risultato del task: lo si aspetta.
        var dbf = app.Services.GetRequiredService<IDbContextFactory<AppDb>>();
        List<AgentRunEntity> runs = [];
        for (var i = 0; i < 100 && runs.Count(r => r.Agent == "Capo") < 2; i++)
        {
            if (i > 0) await Task.Delay(100);
            await using var db = await dbf.CreateDbContextAsync();
            runs = await db.AgentRuns.AsNoTracking().OrderBy(r => r.Id).ToListAsync();
        }
        Assert.Equal(2, runs.Count(r => r.Agent == "Capo"));
        var esperto = runs.Single(r => r.Agent == "Esperto");
        var lentoRun = runs.Single(r => r.Agent == "Lento");
        Assert.True(lentoRun.StartedAt > esperto.StartedAt, "Lento è partito prima di Esperto");

        var messages = await MessagesAsync(alice, channel);
        Assert.Contains(messages, m => m.Kind == AuthorKind.System && m.Text.Contains($"ha diviso il task #{task.Id} in passi"));
        Assert.Contains("plan_tasks", llm.ToolsSeen[model]); // offerto nel turno di un proprio task
    }

    // Un passo che fallisce fa fallire quelli che dipendono da lui (senza farli partire); il capo compone lo stesso e lo dice.
    [Fact]
    public async Task FailedStep_FailsItsDependents_AndTheCoordinatorStillComposes()
    {
        await using var llm = await FakeLlm.StartAsync("ok");
        using var app = new TestApp();
        var model = PlanModel(new { title = "Primo", description = "", assignee = "Rotto" },
                              new { title = "Secondo", description = "", assignee = "Esperto", after = new[] { 1 } });
        var (alice, channel) = await WorldAsync(app, Team(llm, model), "Capo", "Esperto", "Rotto");
        using var _ = alice;
        var task = await NewTaskAsync(alice, channel, "Capo");

        var tasks = await WaitForTasksAsync(alice, channel, ts => ts.Single(t => t.Id == task.Id).Status == WorkStatus.Done);
        Assert.Equal("composto ko", tasks.Single(t => t.Id == task.Id).Result);
        var steps = tasks.Where(t => t.ParentTaskId == task.Id).OrderBy(t => t.Id).ToList();
        Assert.All(steps, s => Assert.Equal(WorkStatus.Failed, s.Status));
        Assert.Contains($"#{steps[0].Id}", steps[1].Result);
        Assert.False(llm.PromptsSeen.ContainsKey("esperto")); // il passo dopo non è mai partito
    }

    // Un passo da approvare aspetta "In attesa" finché una persona non lo sposta in "Da fare".
    [Fact]
    public async Task StepNeedingApproval_WaitsForAPerson()
    {
        await using var llm = await FakeLlm.StartAsync("fatto");
        using var app = new TestApp();
        var model = PlanModel(new { title = "Pubblica", description = "Pubblica il rilascio", assignee = "Esperto", approval = true });
        var (alice, channel) = await WorldAsync(app, Team(llm, model), "Capo", "Esperto");
        using var _ = alice;
        var task = await NewTaskAsync(alice, channel, "Capo");

        var tasks = await WaitForTasksAsync(alice, channel, ts => ts.Single(t => t.Id == task.Id).Status == WorkStatus.Waiting && ts.Any(t => t.ParentTaskId == task.Id));
        var step = tasks.Single(t => t.ParentTaskId == task.Id);
        Assert.Equal(WorkStatus.Waiting, step.Status);
        Assert.True(step.NeedsApproval);
        await Task.Delay(500);
        Assert.False(llm.PromptsSeen.ContainsKey("esperto"));
        await WaitForMessageAsync(alice, channel, m => m.Kind == AuthorKind.System && m.Text.Contains($"#{step.Id}") && m.Text.Contains("approvazione"));
        (await alice.PostAsJsonAsync($"/api/workspace/tasks/{step.Id}/status", new { status = WorkStatus.Todo })).EnsureSuccessStatusCode();
        tasks = await WaitForTasksAsync(alice, channel, ts => ts.Single(t => t.Id == task.Id).Status == WorkStatus.Done);
        Assert.Equal(WorkStatus.Done, tasks.Single(t => t.Id == step.Id).Status);
        await WaitForMessageAsync(alice, channel, m => m.Text.Contains($"ha approvato il task #{step.Id}"));
        // "In attesa" non si sceglie a mano: lo decide il piano.
        Assert.Equal(HttpStatusCode.BadRequest, (await alice.PostAsJsonAsync($"/api/workspace/tasks/{step.Id}/status", new { status = WorkStatus.Waiting })).StatusCode);
    }

    // Un passo da approvare non si approva prima che i passi da cui dipende siano fatti; un task con passi aperti non si sposta;
    // l'avviso di approvazione compare una volta sola.
    [Fact]
    public async Task Approval_WaitsForDependencies_AndAPlanWithOpenStepsDoesNotMove()
    {
        await using var llm = await FakeLlm.StartAsync("fatto");
        using var app = new TestApp();
        var model = PlanModel(new { title = "Prepara", description = "", assignee = "Lento" },
                              new { title = "Pubblica", description = "", assignee = "Esperto", after = new[] { 1 }, approval = true });
        var (alice, channel) = await WorldAsync(app, Team(llm, model), "Capo", "Esperto", "Lento");
        using var _ = alice;
        var task = await NewTaskAsync(alice, channel, "Capo");

        var tasks = await WaitForTasksAsync(alice, channel, ts => ts.Count(t => t.ParentTaskId == task.Id) == 2 && ts.Single(t => t.Id == task.Id).Status == WorkStatus.Waiting);
        var publish = tasks.Where(t => t.ParentTaskId == task.Id).OrderBy(t => t.Id).Last();
        var early = await alice.PostAsJsonAsync($"/api/workspace/tasks/{publish.Id}/status", new { status = WorkStatus.Todo });
        Assert.Equal(HttpStatusCode.BadRequest, early.StatusCode); // "Prepara" non è ancora fatto
        Assert.Equal(HttpStatusCode.BadRequest, (await alice.PostAsJsonAsync($"/api/workspace/tasks/{task.Id}/status", new { status = WorkStatus.Closed })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await alice.PostAsJsonAsync($"/api/workspace/tasks/{publish.Id}/status", new { status = WorkStatus.Backlog })).StatusCode);

        await WaitForMessageAsync(alice, channel, m => m.Kind == AuthorKind.System && m.Text.Contains($"#{publish.Id}") && m.Text.Contains("approvazione"));
        (await alice.PostAsJsonAsync($"/api/workspace/tasks/{publish.Id}/status", new { status = WorkStatus.Todo })).EnsureSuccessStatusCode();
        await WaitForTasksAsync(alice, channel, ts => ts.Single(t => t.Id == task.Id).Status == WorkStatus.Done);
        Assert.Single(await MessagesAsync(alice, channel), m => m.Kind == AuthorKind.System && m.Text.Contains($"#{publish.Id}") && m.Text.Contains("approvazione"));
    }

    // Un flusso si salva una volta e si avvia quando serve: {input} diventa il testo di partenza, e il task del flusso
    // (di nessun agente) si chiude da solo con i risultati dei passi.
    [Fact]
    public async Task Flow_IsSavedOnce_AndRunWithAnInput()
    {
        await using var llm = await FakeLlm.StartAsync("risposta");
        using var app = new TestApp();
        var (alice, channel) = await WorldAsync(app, Team(llm, "capo"), "Esperto", "Lento");
        using var _ = alice;
        var save = new SaveFlowRequest("Revisione codice", "Due revisori in fila",
        [
            new("Prima lettura di {input}", "Leggi {input}", "@Esperto"),
            new("Seconda lettura", "Ricontrolla", "Lento", [1]),
        ]);
        var flow = (await (await alice.PostAsJsonAsync("/api/workspace/flows", save)).Content.ReadFromJsonAsync<FlowDto>())!;
        Assert.Equal("Esperto", flow.Steps[0].Assignee);
        // Nome già usato (maiuscole a parte) e dipendenza da un passo dopo: rifiutati.
        Assert.Equal(HttpStatusCode.BadRequest, (await alice.PostAsJsonAsync("/api/workspace/flows", save with { Name = "REVISIONE codice" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await alice.PostAsJsonAsync("/api/workspace/flows",
            new SaveFlowRequest("Ciclo", "", [new("A", "", "Esperto", [2]), new("B", "", "Lento")]))).StatusCode);

        var run = await alice.PostAsJsonAsync($"/api/workspace/flows/{flow.Id}/run", new RunFlowRequest(channel, "la PR 42"));
        run.EnsureSuccessStatusCode();
        var root = (await run.Content.ReadFromJsonAsync<TaskDto>())!;
        Assert.Equal("Revisione codice: la PR 42", root.Title);

        var tasks = await WaitForTasksAsync(alice, channel, ts => ts.Single(t => t.Id == root.Id).Status == WorkStatus.Done);
        var steps = tasks.Where(t => t.ParentTaskId == root.Id).OrderBy(t => t.Id).ToList();
        Assert.Equal("Prima lettura di la PR 42", steps[0].Title);
        Assert.Equal("Leggi la PR 42", steps[0].Description);
        Assert.Contains("risposta", tasks.Single(t => t.Id == root.Id).Result);
        await WaitForMessageAsync(alice, channel, m => m.Kind == AuthorKind.System && m.Text.Contains("tutti i passi sono fatti")); // dopo lo stato
        Assert.Single((await alice.GetFromJsonAsync<List<FlowDto>>("/api/workspace/flows"))!);
    }

    // Un flusso con un agente che non è nel canale non parte, e non lascia un task vuoto.
    [Fact]
    public async Task Flow_WithAnAgentNotInTheChannel_IsRefused_WithoutLeavingATask()
    {
        await using var llm = await FakeLlm.StartAsync("risposta");
        using var app = new TestApp();
        var (alice, channel) = await WorldAsync(app, Team(llm, "capo"), "Esperto");
        using var _ = alice;
        var flow = (await (await alice.PostAsJsonAsync("/api/workspace/flows", new SaveFlowRequest("Solo Lento", "", [new("Passo", "", "Lento")])))
            .Content.ReadFromJsonAsync<FlowDto>())!;
        var run = await alice.PostAsJsonAsync($"/api/workspace/flows/{flow.Id}/run", new RunFlowRequest(channel, "x"));
        Assert.Equal(HttpStatusCode.BadRequest, run.StatusCode);
        Assert.Contains("Lento", await run.Content.ReadAsStringAsync());
        Assert.Empty((await alice.GetFromJsonAsync<List<TaskDto>>($"/api/workspace/channels/{channel}/tasks"))!);
        Assert.Equal(HttpStatusCode.NotFound, (await alice.PostAsJsonAsync("/api/workspace/flows/999/run", new RunFlowRequest(channel, "x"))).StatusCode);
    }

    [Fact]
    public void PlanRules_RejectEmptyLongAndCyclicPlans()
    {
        Assert.NotEmpty(PlanRules.Validate([]));
        Assert.NotEmpty(PlanRules.Validate([.. Enumerable.Range(0, PlanRules.MaxSteps + 1).Select(i => new PlanStepDto($"P{i}", "", "Esperto"))]));
        Assert.NotEmpty(PlanRules.Validate([new("A", "", "Esperto", [1])]));      // dipende da sé
        Assert.NotEmpty(PlanRules.Validate([new("", "", "Esperto")]));             // senza titolo
        Assert.NotEmpty(PlanRules.Validate([new("A", "", " ")]));                  // senza agente
        Assert.Empty(PlanRules.Validate([new("A", "", "Esperto"), new("B", "", "Lento", [1]), new("C", "", "Lento", [1, 2])]));
        Assert.Equal("Leggi x", PlanRules.Fill("Leggi {input}", "x"));
    }
}
