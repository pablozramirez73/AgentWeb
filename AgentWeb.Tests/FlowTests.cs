using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Text.Json;
using AgentWeb.Shared.Agents;
using AgentWeb.Shared.Pages;
using AgentWeb.Shared.Workspace;
using AgentWeb.Web;
using Microsoft.AspNetCore.Components;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

using static AgentWeb.Shared.Workspace.WorkflowNodeStates;

namespace AgentWeb.Tests;

// Flussi riutilizzabili: le regole dell'editor, uguali nel browser e sul server.
public sealed class FlowRulesTests
{
    static FlowStepDto Step(string agent, string instructions = "fai") => new(agent, instructions);
    static SaveFlowRequest Flow(params List<FlowStepDto>[] phases) => new("Rilascio", null, "Capo", [.. phases]);
    static List<string> Errors(SaveFlowRequest r) => FlowRules.Validate(FlowRules.Normalize(r));

    [Fact]
    public void AValidFlow_HasNoErrors_AndIsNormalized()
    {
        var r = new SaveFlowRequest(" Rilascio ", null, " @Capo ", [[Step("@Alfa ", " scrivi ")], [Step("Alfa"), Step("Beta")]]);
        Assert.Empty(Errors(r)); // lo stesso agente può tornare in un'altra fase
        var n = FlowRules.Normalize(r);
        Assert.Equal(("Rilascio", "", "Capo"), (n.Name, n.Description, n.Coordinator));
        Assert.Equal(new FlowStepDto("Alfa", "scrivi"), n.Phases[0][0]);
    }

    [Fact]
    public void MistakesAreRejected()
    {
        List<FlowStepDto> ok = [Step("Alfa")];
        Assert.Single(Errors(Flow(ok) with { Name = " " }));
        Assert.Single(Errors(Flow(ok) with { Name = new('n', FlowRules.MaxName + 1) }));
        Assert.Single(Errors(Flow(ok) with { Coordinator = "@" }));
        Assert.Single(Errors(Flow()));
        Assert.Single(Errors(Flow([.. Enumerable.Repeat(ok, FlowRules.MaxPhases + 1)])));
        Assert.Single(Errors(Flow(ok, [])));
        Assert.Single(Errors(Flow([Step("A"), Step("B"), Step("C"), Step("D"), Step("E")])));
        Assert.Single(Errors(Flow([Step("")])));
        Assert.Single(Errors(Flow([Step("Alfa", " ")])));
        Assert.Single(Errors(Flow([Step("Alfa", new('x', FlowRules.MaxInstructions + 1))])));
        Assert.Contains("Capo", Assert.Single(Errors(Flow([Step("capo")])))); // non delega a se stesso
        Assert.Contains("alfa", Assert.Single(Errors(Flow([Step("alfa"), Step("Alfa")]))));
        Assert.NotEmpty(FlowRules.Validate(FlowRules.Normalize(null))); // corpo vuoto: errori, non un'eccezione
        Assert.NotEmpty(Errors(new(null!, null, null!, [null!, [null!]])));
    }

    [Fact]
    public void Preview_ShowsThePhases_ThenTheCoordinator()
    {
        var g = FlowPreview.Of("Capo", [["Alfa", "Beta"], [""]]);
        Assert.Equal([("Alfa", 0), ("Beta", 0), ("?", 1), ("Capo", 2)], g.Nodes.Select(n => (n.Label!, n.Layer)));
        Assert.Equal(3, g.Edges.Count);
        Assert.Single(FlowPreview.Of("", []).Nodes); // editor appena aperto
    }
}

// Il workflow MAF con più fasi: ordine, risultati passati avanti, ripresa dai checkpoint, grafo e stati.
public sealed class FlowWorkflowTests
{
    static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);
    static readonly Subtask[] Steps = [new("Alfa", "a", 0), new("Beta", "b", 0), new("Gamma", "c", 1), new("Alfa", "d", 2)];
    static readonly int[] Stages = [2, 1, 1];

    static string Compose(IReadOnlyList<SubtaskResult> results) => string.Join(" | ", results.Select(r => $"{r.Subtask!.Question}={r.Answer}"));

    [Fact]
    public async Task Phases_RunInOrder_EachWithTheEarlierResults()
    {
        using var app = new TestApp();
        var earlier = new ConcurrentDictionary<string, string>();
        var together = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = 0;
        TaskWorkflowSteps steps = new(
            _ => Task.FromResult<IReadOnlyList<Subtask>>(Steps),
            async (s, ct) =>
            {
                earlier[s.Question] = Compose(s.Earlier);
                if (s.Stage == 0)
                {
                    if (Interlocked.Increment(ref first) == 2) together.SetResult();
                    await together.Task.WaitAsync(Timeout, ct); // in sequenza scadrebbe
                }
                return s.Question.ToUpperInvariant();
            },
            (results, _) => Task.FromResult(Compose(results)), Stages: Stages);

        var result = await app.Services.GetRequiredService<TaskWorkflowRunner>().RunAsync(61, steps, CancellationToken.None).WaitAsync(Timeout);

        Assert.Equal("a=A | b=B | c=C | d=D", result.Text);
        Assert.Equal(("", "", "a=A | b=B", "a=A | b=B | c=C"), (earlier["a"], earlier["b"], earlier["c"], earlier["d"]));
    }

    // Server spento durante la seconda fase: riavviato, la prima non si rifà e i suoi risultati ci sono ancora.
    [Fact]
    public async Task AfterARestart_InALaterPhase_TheEarlierOnesAreNotRedone()
    {
        const int taskId = 62;
        using var app = new TestApp();
        using (var shutdown = new CancellationTokenSource())
        {
            var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskWorkflowSteps steps = new(
                _ => Task.FromResult<IReadOnlyList<Subtask>>(Steps),
                async (s, ct) =>
                {
                    if (s.Stage == 0) return s.Question.ToUpperInvariant();
                    reached.SetResult();
                    await Task.Delay(Timeout, ct);
                    return "mai";
                },
                (_, _) => Task.FromResult("mai"), Stages: Stages);
            var run = app.Services.GetRequiredService<TaskWorkflowRunner>().RunAsync(taskId, steps, shutdown.Token);
            await reached.Task.WaitAsync(Timeout);
            await shutdown.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(Timeout));
        }

        using var restarted = new TestApp(sharedDatabase: app.Database);
        var redone = new ConcurrentQueue<string>();
        TaskWorkflowSteps again = new(
            _ => throw new InvalidOperationException("il piano non si rifà"),
            (s, _) => { redone.Enqueue(s.Question); return Task.FromResult(s.Question.ToUpperInvariant()); },
            (results, _) => Task.FromResult(Compose(results)), Stages: Stages);
        var result = await restarted.Services.GetRequiredService<TaskWorkflowRunner>().RunAsync(taskId, again, CancellationToken.None).WaitAsync(Timeout);

        Assert.Equal("a=A | b=B | c=C | d=D", result.Text);
        Assert.Equal(["c", "d"], redone);
    }

    [Fact]
    public void Graph_HasOneGatherPerPhase_AndTheStatesFollowTheRun()
    {
        var g = WorkflowGraph.ForStages(Stages);
        Assert.Equal(["plan", "subtask-0", "subtask-1", "gather", "subtask-2", "gather-1", "subtask-3", "gather-2", "compose", "approval", "resume"], g.Nodes.Select(n => n.Id));

        var runs = new WorkflowRuns(TimeProvider.System);
        runs.Started(1, 1, "t", "Capo", Steps, g);
        string[] States() => [.. For(runs.Snapshot(_ => true).Single(), g).Values];
        Assert.Equal([Running, Idle, Idle, Idle, Idle, Idle, Idle, Idle, Idle, Idle, Idle], States());
        var planning = runs.Snapshot(_ => true).Single();
        Assert.All(planning.Subtasks, s => Assert.True(NotStarted(planning, s))); // l'elenco dei passi dice lo stesso del grafo

        runs.Planned(1, Steps);
        runs.SubtaskDone(1, Steps[0], "A");
        Assert.Equal([Done, Done, Running, Idle, Idle, Idle, Idle, Idle, Idle, Idle, Idle], States()); // le fasi dopo aspettano

        runs.SubtaskDone(1, Steps[1], "B");
        runs.SubtaskStarted(1, Steps[2]);
        Assert.Equal([Done, Done, Done, Done, Running, Idle, Idle, Idle, Idle, Idle, Idle], States());

        runs.SubtaskDone(1, Steps[2], "C");
        runs.SubtaskDone(1, Steps[3], "D"); // stesso agente della prima fase: è un altro passo
        runs.Composing(1);
        Assert.Equal([Done, Done, Done, Done, Done, Done, Done, Done, Running, Idle, Idle], States());
        Assert.Equal(["A", "B", "C", "D"], runs.Snapshot(_ => true).Single().Subtasks.Select(s => s.Answer));
    }

    // Ripreso da un checkpoint nella seconda fase: i passi si conoscono tutti e quelli della prima risultano fatti.
    [Fact]
    public void AResumedFlow_KnowsTheEarlierPhasesAreDone()
    {
        var runs = new WorkflowRuns(TimeProvider.System);
        runs.Started(1, 1, "t", "Capo", Steps, WorkflowGraph.ForStages(Stages));
        runs.SubtaskStarted(1, Steps[2]);
        var r = runs.Snapshot(_ => true).Single();
        Assert.True(r.Resumed);
        Assert.Equal([true, true, false, false], r.Subtasks.Select(s => s.Done));
        Assert.Equal((Running, Idle), (Of(r, "subtask-2"), Of(r, "subtask-3")));
    }
}

// L'API dei flussi: salvataggio, permessi e un'esecuzione vera (LLM finto) dal flusso al risultato del task.
public sealed class FlowApiTests
{
    const string Alice = "alice@test.it", Bob = "bob@test.it", Admin = "admin@test.it";

    static readonly SaveFlowRequest Release = new("Rilascio", "Dalla bozza alla nota", "Capo",
        [[new("Alfa", "scrivi la bozza"), new("Beta", "cerca i rischi")], [new("Gamma", "rivedi tutto")]]);

    static async Task<TestApp> AppAsync(FakeLlm llm, string coordinatorModel = "m-capo", string betaModel = "m-beta", string? remoteBeta = null)
    {
        var app = new TestApp();
        LocalAgentConfig Agent(string name) => new() { Name = name, Prompt = $"Sei {name}.", Tools = [AgentTools.Ask], Llm = new() { Kind = LlmKinds.OpenAI, Url = llm.Url + "/v1", ApiKey = "k", DefaultModel = name == "Capo" ? coordinatorModel : name == "Beta" ? betaModel : "m-" + name.ToLowerInvariant() } };
        await File.WriteAllTextAsync(Path.Combine(app.Dir, "agentsettings.json"),
            JsonSerializer.Serialize(new AgentSettings
            {
                LocalAgents = [Agent("Capo"), Agent("Alfa"), Agent("Gamma"), .. remoteBeta is null ? new[] { Agent("Beta") } : []],
                A2AAgents = remoteBeta is null ? [] : [new() { Name = "Beta", Url = remoteBeta }],
            }));
        await app.CreateUserAsync(Alice);
        await app.CreateUserAsync(Bob);
        await app.CreateUserAsync(Admin, admin: true);
        return app;
    }

    static async Task<T> ReadAsync<T>(HttpResponseMessage r)
    {
        Assert.True(r.IsSuccessStatusCode, $"{r.StatusCode}: {await r.Content.ReadAsStringAsync()}");
        return (await r.Content.ReadFromJsonAsync<T>())!;
    }

    static async Task<int> ChannelAsync(HttpClient http, string name, bool isPrivate, params string[] agents)
    {
        var c = await ReadAsync<ChannelDto>(await http.PostAsJsonAsync("/api/workspace/channels", new NewChannelRequest(name, isPrivate)));
        foreach (var a in agents) (await http.PostAsJsonAsync($"/api/workspace/channels/{c.Id}/agents", new { name = a })).EnsureSuccessStatusCode();
        return c.Id;
    }

    [Fact]
    public async Task EverybodySeesAFlow_OnlyItsAuthorOrAnAdminChangesIt()
    {
        await using var llm = await FakeLlm.StartAsync("ok");
        using var app = await AppAsync(llm);
        using var anonymous = app.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/workspace/flows")).StatusCode);
        using var alice = await app.LoginAsync(Alice);
        using var bob = await app.LoginAsync(Bob);
        using var admin = await app.LoginAsync(Admin);

        var saved = await ReadAsync<FlowDto>(await alice.PostAsJsonAsync("/api/workspace/flows", Release));
        Assert.True(saved.CanEdit);
        var url = $"/api/workspace/flows/{saved.Id}";
        var seen = Assert.Single((await bob.GetFromJsonAsync<List<FlowDto>>("/api/workspace/flows"))!);
        Assert.False(seen.CanEdit);
        Assert.Equal(Release.Phases, seen.Phases);

        Assert.Equal(HttpStatusCode.Forbidden, (await bob.PutAsJsonAsync(url, Release with { Name = "Suo" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await bob.DeleteAsync(url)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await alice.PutAsJsonAsync(url, Release with { Phases = [] })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await alice.PutAsJsonAsync("/api/workspace/flows/9999", Release)).StatusCode);

        var renamed = await ReadAsync<FlowDto>(await admin.PutAsJsonAsync(url, Release with { Name = "Nuovo" }));
        Assert.Equal(("Nuovo", Alice), (renamed.Name, renamed.CreatedBy)); // l'autore resta
        Assert.Equal(HttpStatusCode.NoContent, (await alice.DeleteAsync(url)).StatusCode);
        Assert.Empty((await alice.GetFromJsonAsync<List<FlowDto>>("/api/workspace/flows"))!);
    }

    [Fact]
    public async Task Run_NeedsAVisibleChannel_WithAllTheAgents()
    {
        await using var llm = await FakeLlm.StartAsync("ok");
        using var app = await AppAsync(llm);
        using var alice = await app.LoginAsync(Alice);
        using var bob = await app.LoginAsync(Bob);
        var run = $"/api/workspace/flows/{(await ReadAsync<FlowDto>(await alice.PostAsJsonAsync("/api/workspace/flows", Release))).Id}/run";
        var partial = await ChannelAsync(alice, "parziale", false, "Capo", "Alfa");
        var secret = await ChannelAsync(alice, "segreto", true, "Capo", "Alfa", "Beta", "Gamma");

        var missing = await alice.PostAsJsonAsync(run, new RunFlowRequest(partial, "x"));
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        Assert.Contains("Beta, Gamma", await missing.Content.ReadAsStringAsync());
        Assert.Empty((await alice.GetFromJsonAsync<List<TaskDto>>($"/api/workspace/channels/{partial}/tasks"))!);

        Assert.Equal(HttpStatusCode.NotFound, (await bob.PostAsJsonAsync(run, new RunFlowRequest(secret, "x"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await alice.PostAsJsonAsync("/api/workspace/flows/9999/run", new RunFlowRequest(secret, "x"))).StatusCode);
    }

    [Fact]
    public async Task Run_ExecutesTheSavedPhases_AndLaterEditsDoNotTouchIt()
    {
        await using var llm = await FakeLlm.StartAsync("contributo");
        using var app = await AppAsync(llm);
        using var alice = await app.LoginAsync(Alice);
        var flow = await ReadAsync<FlowDto>(await alice.PostAsJsonAsync("/api/workspace/flows", Release));
        var channel = await ChannelAsync(alice, "rilasci", false, "Capo", "Alfa", "Beta", "Gamma");

        var task = await ReadAsync<TaskDto>(await alice.PostAsJsonAsync($"/api/workspace/flows/{flow.Id}/run", new RunFlowRequest(channel, "versione 1.2")));
        Assert.Equal(("Rilascio", "versione 1.2", "Capo"), (task.Title, task.Description, task.Assignee));
        (await alice.DeleteAsync($"/api/workspace/flows/{flow.Id}")).EnsureSuccessStatusCode(); // il lavoro ha la sua copia dei passi

        var done = await TaskAsync(alice, channel, t => t.Status is WorkStatus.Done or WorkStatus.Failed);
        Assert.Equal((WorkStatus.Done, "contributo"), (done.Status, done.Result));

        // I passi del flusso, non un piano del modello: chi coordina è chiamato una volta sola, per comporre.
        Assert.Single(llm.PromptsSeen["m-capo"]);
        var first = Assert.Single(llm.PromptsSeen["m-alfa"]);
        Assert.Contains("scrivi la bozza", first);
        Assert.Contains("versione 1.2", first);
        Assert.DoesNotContain("Risultati delle fasi precedenti", first);
        var second = Assert.Single(llm.PromptsSeen["m-gamma"]);
        Assert.Contains("versione 1.2", second);
        Assert.Contains("Risultati delle fasi precedenti:\n[Alfa] scrivi la bozza\ncontributo\n\n[Beta] cerca i rischi\ncontributo", second);

        var wf = Assert.Single((await alice.GetFromJsonAsync<List<WorkflowRunDto>>("/api/workspace/workflows"))!);
        Assert.Equal((WorkflowPhases.Succeeded, false), (wf.Status, wf.Resumed));
        Assert.Equal([("Alfa", 0, true), ("Beta", 0, true), ("Gamma", 1, true)], wf.Subtasks.Select(s => (s.Agent, s.Stage, s.Done)));
        Assert.Contains(wf.Graph!.Nodes, n => n.Id == "gather-1");

        // Riaperto da una persona: il flusso si rifà davvero, non riusa i risultati di prima.
        (await alice.PostAsJsonAsync($"/api/workspace/tasks/{task.Id}/status", new { status = WorkStatus.Todo })).EnsureSuccessStatusCode();
        await TaskAsync(alice, channel, t => t.Status is WorkStatus.Done or WorkStatus.Failed);
        Assert.Equal((2, 2, 2), (llm.PromptsSeen["m-alfa"].Count, llm.PromptsSeen["m-beta"].Count, llm.PromptsSeen["m-gamma"].Count));
    }

    // Chi coordina fa una domanda componendo: dopo la risposta riprende solo la composizione, gli agenti delle fasi non rifanno il lavoro.
    [Fact]
    public async Task AnsweringTheCoordinator_DoesNotRunThePhasesAgain()
    {
        const string asks = """tool:ask_question:{"question":"PDF o Markdown?","options":["PDF","Markdown"],"allowOther":false}""";
        await using var llm = await FakeLlm.StartAsync("contributo");
        using var app = await AppAsync(llm, asks);
        using var alice = await app.LoginAsync(Alice);
        var flow = await ReadAsync<FlowDto>(await alice.PostAsJsonAsync("/api/workspace/flows", Release));
        var channel = await ChannelAsync(alice, "rilasci", false, "Capo", "Alfa", "Beta", "Gamma");
        await ReadAsync<TaskDto>(await alice.PostAsJsonAsync($"/api/workspace/flows/{flow.Id}/run", new RunFlowRequest(channel, "versione 1.2")));
        await TaskAsync(alice, channel, t => t.Assignee == Alice); // ferma sulla domanda
        var card = Assert.Single((await alice.GetFromJsonAsync<List<ActionCardDto>>($"/api/workspace/channels/{channel}/cards"))!);
        var before = llm.PromptsSeen[asks].Count;
        // Un passo registrato due volte (es. due server che si sovrappongono al riavvio) non impedisce la ripresa.
        await using (var db = await app.Services.GetRequiredService<IDbContextFactory<AppDb>>().CreateDbContextAsync())
            await db.Database.ExecuteSqlRawAsync("""UPDATE "Tasks" SET "FlowResults" = "FlowResults" || "FlowResults" """);

        (await alice.PostAsJsonAsync($"/api/workspace/cards/{card.Id}/answer", new CardAnswerRequest(["Markdown"], null))).EnsureSuccessStatusCode();
        for (var i = 0; i < 300 && llm.PromptsSeen[asks].Count == before; i++) await Task.Delay(100);

        var again = llm.PromptsSeen[asks].ElementAt(before);
        Assert.Contains("«PDF o Markdown?» → Markdown", again); // la risposta, non solo la domanda
        Assert.Contains("[Gamma] rivedi tutto\ncontributo", again); // i risultati delle fasi ci sono ancora
        Assert.Equal((1, 1, 1), (llm.PromptsSeen["m-alfa"].Count, llm.PromptsSeen["m-beta"].Count, llm.PromptsSeen["m-gamma"].Count));

        // Se invece le fasi vanno rifatte (qui senza i risultati salvati), ogni agente riceve anche la risposta già data.
        await TaskAsync(alice, channel, t => t.Assignee == Alice);
        await using (var db = await app.Services.GetRequiredService<IDbContextFactory<AppDb>>().CreateDbContextAsync())
            await db.Tasks.ExecuteUpdateAsync(u => u.SetProperty(t => t.FlowResults, (string?)null));
        var second = (await alice.GetFromJsonAsync<List<ActionCardDto>>($"/api/workspace/channels/{channel}/cards"))!.Single(c => c.Status == CardStatus.Open);
        (await alice.PostAsJsonAsync($"/api/workspace/cards/{second.Id}/answer", new CardAnswerRequest(["PDF"], null))).EnsureSuccessStatusCode();
        for (var i = 0; i < 300 && llm.PromptsSeen["m-alfa"].Count == 1; i++) await Task.Delay(100);
        Assert.Contains("Risposte alle tue domande", llm.PromptsSeen["m-alfa"].ElementAt(1));
    }

    // Un passo fallito, o un agente remoto che ha risposto con una domanda, non vale come risultato: dopo la risposta si riprova,
    // insieme alle fasi che hanno lavorato su quel testo.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AStepWithoutAnAnswer_IsRetried_WithThePhasesAfterIt_ButNotTheOnesThatSucceeded(bool remote)
    {
        const string asks = """tool:ask_question:{"question":"PDF o Markdown?","options":["PDF","Markdown"],"allowOther":false}""", broken = "prende-rotto";
        await using var llm = await FakeLlm.StartAsync("contributo");
        await using var a2a = await FakeA2A.StartAsync();
        using var app = await AppAsync(llm, asks, broken, remote ? a2a.Url : null);
        int Beta() => remote ? a2a.Seen.Count : llm.PromptsSeen[broken].Count;
        using var alice = await app.LoginAsync(Alice);
        var flow = await ReadAsync<FlowDto>(await alice.PostAsJsonAsync("/api/workspace/flows", Release));
        var channel = await ChannelAsync(alice, "rilasci", false, "Capo", "Alfa", "Beta", "Gamma");
        await ReadAsync<TaskDto>(await alice.PostAsJsonAsync($"/api/workspace/flows/{flow.Id}/run", new RunFlowRequest(channel, "chiedimi la versione")));
        await TaskAsync(alice, channel, t => t.Assignee == Alice);
        var card = Assert.Single((await alice.GetFromJsonAsync<List<ActionCardDto>>($"/api/workspace/channels/{channel}/cards"))!);
        var before = llm.PromptsSeen[asks].Count;

        (await alice.PostAsJsonAsync($"/api/workspace/cards/{card.Id}/answer", new CardAnswerRequest(["Markdown"], null))).EnsureSuccessStatusCode();
        for (var i = 0; i < 300 && llm.PromptsSeen[asks].Count == before; i++) await Task.Delay(100);

        Assert.Equal((1, 2, 2), (llm.PromptsSeen["m-alfa"].Count, Beta(), llm.PromptsSeen["m-gamma"].Count));
    }

    // Due persone aprono lo stesso flusso: chi salva per ultimo non cancella in silenzio il lavoro dell'altro.
    [Fact]
    public async Task SavingOverANewerVersion_IsRefused()
    {
        await using var llm = await FakeLlm.StartAsync("ok");
        using var app = await AppAsync(llm);
        using var alice = await app.LoginAsync(Alice);
        var opened = await ReadAsync<FlowDto>(await alice.PostAsJsonAsync("/api/workspace/flows", Release));
        var url = $"/api/workspace/flows/{opened.Id}";
        SaveFlowRequest From(FlowDto version, string name) => Release with { Name = name, UpdatedAt = version.UpdatedAt };

        // Insieme, dalla stessa versione: ne passa una sola.
        var both = await Task.WhenAll(alice.PutAsJsonAsync(url, From(opened, "Uno")), alice.PutAsJsonAsync(url, From(opened, "Due")));
        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.BadRequest], both.Select(r => r.StatusCode).Order());
        var winner = await ReadAsync<FlowDto>(both.Single(r => r.IsSuccessStatusCode));
        var listed = (await alice.GetFromJsonAsync<List<FlowDto>>("/api/workspace/flows"))!.Single();
        Assert.Equal((winner.Name, winner.UpdatedAt), (listed.Name, listed.UpdatedAt));

        // Riaperto sulla versione nuova, si salva.
        Assert.Equal("Tre", (await ReadAsync<FlowDto>(await alice.PutAsJsonAsync(url, From(listed, "Tre")))).Name);
    }

    // Un'altra richiesta elimina il flusso fra la lettura e la scrittura (qui un trigger che annulla la scrittura): 404, non 500.
    [Fact]
    public async Task AFlowThatDisappearsMeanwhile_IsNotFound()
    {
        await using var llm = await FakeLlm.StartAsync("ok");
        using var app = await AppAsync(llm);
        using var alice = await app.LoginAsync(Alice);
        var url = $"/api/workspace/flows/{(await ReadAsync<FlowDto>(await alice.PostAsJsonAsync("/api/workspace/flows", Release))).Id}";
        await using (var db = await app.Services.GetRequiredService<IDbContextFactory<AppDb>>().CreateDbContextAsync())
            await db.Database.ExecuteSqlRawAsync("""
                CREATE FUNCTION gone() RETURNS trigger LANGUAGE plpgsql AS 'BEGIN RETURN NULL; END';
                CREATE TRIGGER gone BEFORE UPDATE OR DELETE ON "SavedFlows" FOR EACH ROW EXECUTE FUNCTION gone();
                """);

        Assert.Equal(HttpStatusCode.NotFound, (await alice.DeleteAsync(url)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await alice.PutAsJsonAsync(url, Release with { Name = "Altro" })).StatusCode);
    }

    static async Task<TaskDto> TaskAsync(HttpClient http, int channel, Func<TaskDto, bool> ready)
    {
        for (var i = 0; i < 300; i++)
        {
            var t = (await http.GetFromJsonAsync<List<TaskDto>>($"/api/workspace/channels/{channel}/tasks"))!.Single();
            if (ready(t)) return t;
            await Task.Delay(100);
        }
        throw new TimeoutException("Il task non è arrivato allo stato atteso.");
    }

    // La pagina: il pulsante per crearne una nuova c'è subito, e scheda, editor e avvio funzionano con l'API vera.
    [Fact]
    public async Task Page_HasTheNewButton_AndTheFlowsTabListsAndEditsFlows()
    {
        await using var llm = await FakeLlm.StartAsync("ok");
        using var app = await AppAsync(llm);
        var alice = await app.LoginAsync(Alice);
        var flow = await ReadAsync<FlowDto>(await alice.PostAsJsonAsync("/api/workspace/flows", Release));
        await using var ws = new RemoteWorkspaceClient(alice);

        Assert.Contains("+ Nuova orchestrazione", await RenderAsync<Orchestrations>(ws));
        var list = await RenderAsync<FlowsPanel>(ws);
        Assert.Contains("Alfa + Beta", list);
        Assert.Contains("Modifica", list);
        var editor = await RenderAsync<FlowEditor>(ws, new() { ["Flow"] = flow with { Coordinator = "Sparito" }, ["Agents"] = await ws.GetAgentsAsync() });
        Assert.Contains("scrivi la bozza", editor);
        Assert.Contains("Fase 2", editor);
        Assert.Contains("Sparito (non disponibile)", editor); // l'agente tolto dalle impostazioni non sparisce in silenzio

        // Il client: modifica ed eliminazione passano da PUT e DELETE.
        Assert.Equal("Altro", (await ws.SaveFlowAsync(flow.Id, Release with { Name = "Altro" })).Name);
        await ws.DeleteFlowAsync(flow.Id);
        Assert.Contains("Nessun flusso salvato", await RenderAsync<FlowsPanel>(ws));
    }

    // Primo caricamento della scheda fallito: tornandoci si riprova, senza riaprire la pagina.
    [Fact]
    public async Task Page_ReloadsTheFlows_WhenTheTabIsOpenedAgain()
    {
        var server = new FlakyServer();
        await using var ws = new RemoteWorkspaceClient(new HttpClient(server) { BaseAddress = new("http://localhost/") });
        await using var services = new ServiceCollection().AddSingleton<IWorkspaceClient>(ws).BuildServiceProvider();
        await using var renderer = new TasksPageTests.PageRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            CapturedPage? page = null;
            var root = renderer.BeginRenderingComponent(typeof(CapturedPage), ParameterView.FromDictionary(new Dictionary<string, object?> { ["Ready"] = (Action<CapturedPage>)(p => page = p) }));
            await root.QuiescenceTask;
            string Html() { using var text = new StringWriter(); root.WriteHtmlTo(text); return WebUtility.HtmlDecode(text.ToString()); }

            await page!.OpenAsync("flows");
            for (var i = 0; i < 50 && server.Asked == 0; i++) await Task.Delay(20);
            Assert.Equal(1, server.Asked);
            Assert.DoesNotContain("Salvato prima", Html());

            await page.OpenAsync("workflows");
            await page.OpenAsync("flows");
            Assert.Contains("Salvato prima", Html());

            // Il canale scelto non c'è più: la scelta passa a uno che esiste, invece di far fallire l'avvio.
            var panel = typeof(Orchestrations).GetField("flowsPanel", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(page)!;
            var chosen = typeof(FlowsPanel).GetField("channel", BindingFlags.Instance | BindingFlags.NonPublic)!;
            Assert.Equal(1, chosen.GetValue(panel));
            await page.OpenAsync("start");
            Assert.Equal((1, 1), (Chosen("jobChannel"), Chosen("auditChannel")));
            server.Channels = [new(2, "nuovo")];
            await page.OpenAsync("flows");
            Assert.Equal(2, chosen.GetValue(panel));
            await page.OpenAsync("start");
            Assert.Equal((2, 2), (Chosen("jobChannel"), Chosen("auditChannel")));

            // Mentre una richiesta è in corso non si annulla né si apre altro: il flusso partirebbe comunque.
            await page.OpenAsync("flows");
            foreach (var (starting, deleting, buttons) in new[] { (0, 0, 4), (1, 0, 3), (0, 1, 4) })
            {
                Set("starting", starting); Set("deleting", deleting); Set("busy", true);
                await ((FlowsPanel)panel).LoadAsync();
                var shown = Regex.Matches(Html()[Html().IndexOf("flows-bar", StringComparison.Ordinal)..], "<button[^>]*>");
                Assert.Equal(buttons, shown.Count);
                Assert.All(shown, b => Assert.Contains(" disabled", b.Value));
            }

            void Set(string field, object value) => typeof(FlowsPanel).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(panel, value);
            int Chosen(string field) => (int)typeof(Orchestrations).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(page)!;
        });
    }

    sealed class CapturedPage : Orchestrations
    {
        [Parameter] public Action<CapturedPage>? Ready { get; set; }

        protected override async Task OnInitializedAsync()
        {
            await base.OnInitializedAsync();
            Ready!(this);
        }

        public async Task OpenAsync(string tab)
        {
            await (Task)typeof(Orchestrations).GetMethod("SelectAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(this, [tab])!;
            StateHasChanged();
        }
    }

    sealed class FlakyServer : HttpMessageHandler
    {
        public int Asked { get; private set; }
        public List<ChannelDto> Channels { get; set; } = [new(1, "vecchio")];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => Task.FromResult(request.RequestUri!.AbsolutePath switch
        {
            "/api/workspace/flows" when Asked++ == 0 => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
            "/api/workspace/flows" => Ok(new List<FlowDto> { new(1, "Salvato prima", "", "Capo", Release.Phases, Alice, DateTimeOffset.UtcNow, true) }),
            "/api/workspace/agents" => Ok(new List<string> { "Capo" }),
            "/api/workspace/workflows" => Ok(new List<WorkflowRunDto>()),
            "/api/workspace/channels" => Ok(Channels),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound) { RequestMessage = request },
        });

        static HttpResponseMessage Ok<T>(T body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
    }

    static async Task<string> RenderAsync<TComponent>(IWorkspaceClient ws, Dictionary<string, object?>? parameters = null) where TComponent : IComponent
    {
        await using var services = new ServiceCollection().AddSingleton(ws).BuildServiceProvider();
        await using var renderer = new TasksPageTests.PageRenderer(services);
        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var root = renderer.BeginRenderingComponent(typeof(TComponent), ParameterView.FromDictionary(parameters ?? []));
            await root.QuiescenceTask;
            using var text = new StringWriter();
            root.WriteHtmlTo(text);
            return WebUtility.HtmlDecode(text.ToString());
        });
    }
}
