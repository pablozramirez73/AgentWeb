using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentWeb.Shared.Agents;
using AgentWeb.Shared.Pages;
using AgentWeb.Shared.Workspace;
using AgentWeb.Web;
using Microsoft.AspNetCore.Components;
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

    static async Task<TestApp> AppAsync(FakeLlm llm)
    {
        var app = new TestApp();
        LocalAgentConfig Agent(string name) => new() { Name = name, Prompt = $"Sei {name}.", Llm = new() { Kind = LlmKinds.OpenAI, Url = llm.Url + "/v1", ApiKey = "k", DefaultModel = "m-" + name.ToLowerInvariant() } };
        await File.WriteAllTextAsync(Path.Combine(app.Dir, "agentsettings.json"),
            JsonSerializer.Serialize(new AgentSettings { LocalAgents = [Agent("Capo"), Agent("Alfa"), Agent("Beta"), Agent("Gamma")] }));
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

        TaskDto done = task;
        for (var i = 0; i < 300 && done.Status is not (WorkStatus.Done or WorkStatus.Failed); i++)
        {
            await Task.Delay(100);
            done = (await alice.GetFromJsonAsync<List<TaskDto>>($"/api/workspace/channels/{channel}/tasks"))!.Single();
        }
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
