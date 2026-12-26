using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Text.Json;
using AgentWeb.Shared.Agents;
using AgentWeb.Shared.Workspace;
using AgentWeb.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Server;

namespace AgentWeb.Tests;

// Finto server MCP su una porta locale con un solo strumento, write_note, che registra le chiamate.
public sealed class FakeMcp : IAsyncDisposable
{
    readonly WebApplication app;
    public string Url { get; }
    public ConcurrentQueue<string> Calls { get; }

    FakeMcp(WebApplication app, string url, ConcurrentQueue<string> calls) { this.app = app; Url = url; Calls = calls; }

    public static async Task<FakeMcp> StartAsync()
    {
        var calls = new ConcurrentQueue<string>();
        var b = WebApplication.CreateSlimBuilder();
        b.WebHost.UseUrls("http://127.0.0.1:0");
        b.Services.AddMcpServer().WithHttpTransport(o => o.Stateless = true).WithTools(
        [
            McpServerTool.Create((string text) => { calls.Enqueue(text); return $"nota salvata: {text}"; },
                new McpServerToolCreateOptions { Name = "write_note", Description = "Salva una nota." }),
        ]);
        var app = b.Build();
        app.MapMcp("/mcp");
        await app.StartAsync();
        return new FakeMcp(app, app.Urls.First(), calls);
    }

    public async ValueTask DisposeAsync() { await app.StopAsync(); await app.DisposeAsync(); }
}

// Punto 3: ogni strumento MCP si ferma su una card Approva/Rifiuta nel task;
// la risposta riprende la stessa sessione dell'agente (Microsoft Agent Framework).
public sealed class ToolApprovalTests : IAsyncLifetime
{
    TestApp app = null!;
    FakeLlm llm = null!;
    FakeMcp mcp = null!;
    HttpClient alice = null!;
    int channel;

    const string WriteNote = """tool:write_note:{"text":"ciao"}""";

    public async Task InitializeAsync()
    {
        llm = await FakeLlm.StartAsync("risposta");
        mcp = await FakeMcp.StartAsync();
        app = new TestApp();
    }

    public async Task DisposeAsync() { alice?.Dispose(); app.Dispose(); await mcp.DisposeAsync(); await llm.DisposeAsync(); }

    async Task SetupAsync(bool trusted = false)
    {
        var settings = new AgentSettings
        {
            McpServers = [new McpServerConfig { Name = "note", Url = mcp.Url + "/mcp", Trusted = trusted }],
            LocalAgents = [new LocalAgentConfig { Name = "Scrivano", Prompt = "Scrivi note.", Tools = [AgentTools.McpPrefix + "note"],
                Llm = new() { Kind = LlmKinds.OpenAI, Url = llm.Url + "/v1", ApiKey = "k", DefaultModel = WriteNote } }],
        };
        await File.WriteAllTextAsync(Path.Combine(app.Dir, "agentsettings.json"), JsonSerializer.Serialize(settings));
        await app.CreateUserAsync("alice@test.it");
        alice = await app.LoginAsync("alice@test.it");
        channel = (await (await alice.PostAsJsonAsync("/api/workspace/channels", new NewChannelRequest("note"))).Content.ReadFromJsonAsync<ChannelDto>())!.Id;
        (await alice.PostAsJsonAsync($"/api/workspace/channels/{channel}/agents", new { name = "Scrivano" })).EnsureSuccessStatusCode();
    }

    async Task<TaskDto> NewTaskAsync() =>
        (await (await alice.PostAsJsonAsync($"/api/workspace/channels/{channel}/tasks", new NewTaskRequest("salva la nota", "", "Scrivano"))).Content.ReadFromJsonAsync<TaskDto>())!;

    async Task<T> WaitAsync<T>(Func<Task<T?>> probe) where T : class
    {
        for (var i = 0; i < 150; i++)
        {
            if (await probe() is { } found) return found;
            await Task.Delay(100);
        }
        throw new TimeoutException("condizione non raggiunta");
    }

    Task<ActionCardDto> OpenCardAsync() => WaitAsync(async () =>
        (await alice.GetFromJsonAsync<List<ActionCardDto>>($"/api/workspace/channels/{channel}/cards"))!.FirstOrDefault(c => c.Status == CardStatus.Open));

    Task<TaskDto> FinishedAsync(int id) => WaitAsync(async () =>
        (await alice.GetFromJsonAsync<List<TaskDto>>($"/api/workspace/channels/{channel}/tasks"))!.FirstOrDefault(t => t.Id == id && t.Status is WorkStatus.Done or WorkStatus.Failed));

    [Fact]
    public async Task GuardedTool_WaitsForApproval_ThenRunsInTheSameSession()
    {
        await SetupAsync();
        var task = await NewTaskAsync();

        var card = await OpenCardAsync();
        Assert.Equal(task.Id, card.TaskId);
        Assert.Contains("write_note", card.Question);
        Assert.Contains("ciao", card.Question);
        Assert.Equal(["Approva", "Rifiuta"], card.Options);
        Assert.Empty(mcp.Calls); // niente parte prima del sì
        await WaitingInTheWorkflowAsync(task.Id); // il workflow del task è fermo sul RequestPort, con checkpoint su Postgres

        (await alice.PostAsJsonAsync($"/api/workspace/cards/{card.Id}/answer", new CardAnswerRequest(["Approva"], null))).EnsureSuccessStatusCode();
        var done = await FinishedAsync(task.Id);
        Assert.Equal(WorkStatus.Done, done.Status);
        Assert.Contains("nota salvata: ciao", done.Result);
        Assert.Equal(["ciao"], mcp.Calls.ToArray()); // eseguito una volta, con gli argomenti mostrati nella card
        Assert.False(await Runner.HasCheckpointAsync(task.Id, CancellationToken.None));
    }

    // Server fidato (lo segna un admin): lo strumento parte subito, senza card, come serve ai sotto-compiti paralleli degli audit.
    [Fact]
    public async Task TrustedServer_RunsItsToolsWithoutACard()
    {
        await SetupAsync(trusted: true);
        var task = await NewTaskAsync();

        var done = await FinishedAsync(task.Id);
        Assert.Equal(WorkStatus.Done, done.Status);
        Assert.Contains("nota salvata: ciao", done.Result);
        Assert.Equal(["ciao"], mcp.Calls.ToArray());
        Assert.Empty(await alice.GetFromJsonAsync<List<ActionCardDto>>($"/api/workspace/channels/{channel}/cards") ?? []);
    }

    // Checkpoint rimasti perché la cancellazione è fallita: il workflow è finito, quindi il risultato vale e non si riesegue.
    [Fact]
    public async Task CheckpointsThatCannotBeDeleted_DoNotLoseTheResult_NorRunTheWorkAgain()
    {
        await SetupAsync(trusted: true);
        await InDbAsync(db => db.Database.ExecuteSqlRawAsync("""
            CREATE FUNCTION keep_checkpoints() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'cancellazione non riuscita'; END $$;
            CREATE TRIGGER keep_checkpoints BEFORE DELETE ON "WorkflowCheckpoints" FOR EACH ROW EXECUTE FUNCTION keep_checkpoints();
            """));
        var task = await NewTaskAsync();

        var done = await FinishedAsync(task.Id);
        Assert.True(await Runner.HasCheckpointAsync(task.Id, CancellationToken.None)); // il guasto c'è stato davvero
        Assert.Equal(WorkStatus.Done, done.Status);
        Assert.Contains("nota salvata: ciao", done.Result);
        Assert.Equal(["ciao"], mcp.Calls.ToArray());
    }

    TaskWorkflowRunner Runner => app.Services.GetRequiredService<TaskWorkflowRunner>();

    // Il task è passato a chi l'ha chiesto e il suo workflow ha i checkpoint (salvati a fine superstep, dopo la card).
    Task<TaskDto> WaitingInTheWorkflowAsync(int id) => WaitAsync(async () =>
        await Runner.HasCheckpointAsync(id, CancellationToken.None)
            ? (await alice.GetFromJsonAsync<List<TaskDto>>($"/api/workspace/channels/{channel}/tasks"))!.FirstOrDefault(t => t.Id == id && t.Status == WorkStatus.Todo && !t.AssigneeIsAgent)
            : null);

    // Card aperta prima dei workflow (nessun checkpoint del task, solo lo stato sulla card): la risposta la riprende come prima.
    [Fact]
    public async Task CardFromBeforeTheWorkflow_StillResumesTheAgentsSession()
    {
        await SetupAsync();
        var task = await NewTaskAsync();
        var card = await OpenCardAsync();
        await WaitingInTheWorkflowAsync(task.Id);
        await Runner.ForgetAsync(task.Id); // come un task fermo su una card della versione precedente

        (await alice.PostAsJsonAsync($"/api/workspace/cards/{card.Id}/answer", new CardAnswerRequest(["Approva"], null))).EnsureSuccessStatusCode();
        var done = await FinishedAsync(task.Id);
        Assert.Equal(WorkStatus.Done, done.Status);
        Assert.Contains("nota salvata: ciao", done.Result);
        Assert.Equal(["ciao"], mcp.Calls.ToArray());
    }

    // Esegue answer una volta sola, nell'istante in cui il task passa a chi l'ha chiesto: il passaggio è già nel DB e il worker
    // non ha ancora ricontrollato la card. Restituisce gli stati del task dal passaggio in poi.
    ConcurrentQueue<(WorkStatus Status, bool Agent)> OnHandover(Func<int, Task> answer)
    {
        var states = new ConcurrentQueue<(WorkStatus, bool)>();
        var fired = 0;
        app.Services.GetRequiredService<WorkspaceBus>().Published += e =>
        {
            if (e is not { Kind: "task", Task: { } t }) return;
            var handed = t is { Status: WorkStatus.Todo, AssigneeIsAgent: false };
            if (!handed && fired == 0) return;
            states.Enqueue((t.Status, t.AssigneeIsAgent));
            if (handed && Interlocked.Exchange(ref fired, 1) == 0) answer(t.Id).GetAwaiter().GetResult();
        };
        return states;
    }

    async Task<T> InDbAsync<T>(Func<AppDb, Task<T>> work)
    {
        await using var db = await app.Services.GetRequiredService<IDbContextFactory<AppDb>>().CreateDbContextAsync();
        return await work(db);
    }

    // La risposta salvata mentre il task era ancora "In corso": chi risponde non lo rimette in coda, tocca al worker.
    Task ApproveWithoutResumingAsync(int taskId) => InDbAsync(db => db.ActionCards.Where(c => c.TaskId == taskId)
        .ExecuteUpdateAsync(u => u.SetProperty(c => c.AnsweredBy, "alice@test.it").SetProperty(c => c.AnsweredAt, DateTimeOffset.UtcNow)
            .SetProperty(c => c.Selected, new List<string> { "Approva" })));

    [Fact]
    public async Task AnswerJustBeforeTheHandover_TheAgentTakesTheTaskBack_BeforeResuming()
    {
        await SetupAsync();
        var states = OnHandover(ApproveWithoutResumingAsync);
        var task = await NewTaskAsync();

        var done = await FinishedAsync(task.Id);
        Assert.Equal((WorkStatus.Done, "Scrivano", true), (done.Status, done.Assignee, done.AssigneeIsAgent));
        Assert.Contains("nota salvata: ciao", done.Result);
        Assert.Equal(["ciao"], mcp.Calls.ToArray());
        // "In corso" dell'agente durante la ripresa: così un riavvio lo recupera e nessuno può chiuderlo intanto.
        Assert.Equal([(WorkStatus.Todo, false), (WorkStatus.InProgress, true), (WorkStatus.Done, true)], states.ToArray());
    }

    [Fact]
    public async Task AnswerJustAfterTheHandover_OnlyTheQueuedJobResumes()
    {
        await SetupAsync();
        var states = OnHandover(async id =>
        {
            var card = await InDbAsync(db => db.ActionCards.Where(c => c.TaskId == id).Select(c => c.Id).SingleAsync());
            await app.Services.GetRequiredService<WorkspaceStore>().AnswerCardAsync(card, "alice@test.it", new CardAnswerRequest(["Approva"], null));
        });
        var task = await NewTaskAsync();

        var done = await FinishedAsync(task.Id);
        Assert.Equal(WorkStatus.Done, done.Status);
        Assert.Contains("nota salvata: ciao", done.Result);
        Assert.Equal(["ciao"], mcp.Calls.ToArray());
        // Rimesso in coda dalla risposta, preso dal suo job, finito una volta.
        Assert.Equal([(WorkStatus.Todo, false), (WorkStatus.Todo, true), (WorkStatus.InProgress, true), (WorkStatus.Done, true)], states.ToArray());
    }

    // Approvata appena la card compare, prima che il workflow la veda: lo strumento parte lo stesso, una volta sola.
    [Fact]
    public async Task ApprovalAnsweredBeforeTheWorkflowSeesTheCard_StillRunsTheTool()
    {
        await SetupAsync();
        var store = app.Services.GetRequiredService<WorkspaceStore>();
        app.Services.GetRequiredService<WorkspaceBus>().Published += e =>
        {
            if (e is { Kind: "card", Card: { Status: CardStatus.Open } c })
                store.AnswerCardAsync(c.Id, "alice@test.it", new CardAnswerRequest(["Approva"], null)).GetAwaiter().GetResult();
        };
        var task = await NewTaskAsync();

        var done = await FinishedAsync(task.Id);
        Assert.Equal(WorkStatus.Done, done.Status);
        Assert.Contains("nota salvata: ciao", done.Result);
        Assert.Equal(["ciao"], mcp.Calls.ToArray());
    }

    [Fact]
    public async Task TaskClosedByTheRequesterAtTheHandover_IsNotResumed()
    {
        await SetupAsync();
        OnHandover(async id =>
        {
            await ApproveWithoutResumingAsync(id);
            await app.Services.GetRequiredService<WorkspaceStore>().SetStatusByUserAsync(id, WorkStatus.Done, "alice@test.it");
        });
        var task = await NewTaskAsync();
        await FinishedAsync(task.Id);

        // L'avviso del passaggio esce subito prima del ricontrollo della card: un secondo basta a vedere una ripresa sbagliata.
        await WaitAsync(async () => (await MessagesAsync()).FirstOrDefault(m => m.Author == "Scrivano" && m.Text.Contains("passa a te")));
        await Task.Delay(1000);
        Assert.Empty(mcp.Calls);
        var closed = await FinishedAsync(task.Id);
        Assert.Equal((WorkStatus.Done, "alice@test.it", false), (closed.Status, closed.Assignee, closed.AssigneeIsAgent));
    }

    [Fact]
    public async Task GuardedTool_Rejected_DoesNotRun_AndTheAgentIsTold()
    {
        await SetupAsync();
        var task = await NewTaskAsync();
        var card = await OpenCardAsync();

        (await alice.PostAsJsonAsync($"/api/workspace/cards/{card.Id}/answer", new CardAnswerRequest(["Rifiuta"], null))).EnsureSuccessStatusCode();
        var done = await FinishedAsync(task.Id);
        Assert.Equal(WorkStatus.Done, done.Status);
        Assert.Contains("alice@test.it", done.Result); // il motivo del rifiuto arriva al modello
        Assert.Empty(mcp.Calls);
    }

    Task<List<MessageDto>> MessagesAsync() => alice.GetFromJsonAsync<List<MessageDto>>($"/api/workspace/channels/{channel}/messages")!;

    // In chat: la card va nel thread della richiesta, solo chi ha menzionato l'agente approva, la risposta arriva nel thread.
    async Task<(MessageDto Request, ActionCardDto Card)> MentionAndWaitForCardAsync()
    {
        (await alice.PostAsJsonAsync($"/api/workspace/channels/{channel}/messages", new NewMessageRequest("@Scrivano salva la nota ciao"))).EnsureSuccessStatusCode();
        var card = await OpenCardAsync();
        var request = (await MessagesAsync()).Single(m => m.Text == "@Scrivano salva la nota ciao");
        return (request, card);
    }

    [Fact]
    public async Task InChat_TheToolWaitsForTheRequestersApproval_ThenTheReplyComesInTheThread()
    {
        await SetupAsync();
        await app.CreateUserAsync("bob@test.it");
        using var bob = await app.LoginAsync("bob@test.it");

        var (request, card) = await MentionAndWaitForCardAsync();
        Assert.Null(card.TaskId);
        Assert.Equal("alice@test.it", card.Audience); // solo chi ha chiesto
        Assert.Contains("write_note", card.Question);
        Assert.Equal(request.Id, (await MessagesAsync()).Single(m => m.Id == card.MessageId).ParentId); // nel thread della richiesta
        Assert.Empty(mcp.Calls);
        Assert.DoesNotContain(await MessagesAsync(), m => m.Author == "Scrivano" && m.Id != card.MessageId); // la card basta

        Assert.Equal(System.Net.HttpStatusCode.Forbidden,
            (await bob.PostAsJsonAsync($"/api/workspace/cards/{card.Id}/answer", new CardAnswerRequest(["Approva"], null))).StatusCode);
        (await alice.PostAsJsonAsync($"/api/workspace/cards/{card.Id}/answer", new CardAnswerRequest(["Approva"], null))).EnsureSuccessStatusCode();

        var reply = await WaitAsync(async () => (await MessagesAsync()).FirstOrDefault(m => m.Author == "Scrivano" && m.Text.Contains("nota salvata: ciao")));
        Assert.Equal(request.Id, reply.ParentId);
        Assert.Equal(["ciao"], mcp.Calls.ToArray());
    }

    [Fact]
    public async Task InChat_Rejected_TheToolDoesNotRun()
    {
        await SetupAsync();
        var (request, card) = await MentionAndWaitForCardAsync();

        (await alice.PostAsJsonAsync($"/api/workspace/cards/{card.Id}/answer", new CardAnswerRequest(["Rifiuta"], null))).EnsureSuccessStatusCode();
        var reply = await WaitAsync(async () => (await MessagesAsync()).FirstOrDefault(m => m.Author == "Scrivano" && m.Text.StartsWith("fatto:")));
        Assert.Equal(request.Id, reply.ParentId);
        Assert.Contains("alice@test.it", reply.Text); // il motivo del rifiuto arriva al modello
        Assert.Empty(mcp.Calls);
    }

    // Punto 2: la sessione dell'agente resta nel canale. Il finto LLM risponde "fatto: <risultato>" appena trova un risultato
    // di strumento nella conversazione: alla menzione successiva lo vede ancora, quindi non richiama lo strumento.
    [Fact]
    public async Task InChat_TheChannelSessionKeepsToolResults_ForTheNextMention()
    {
        await SetupAsync();
        var (_, card) = await MentionAndWaitForCardAsync();
        (await alice.PostAsJsonAsync($"/api/workspace/cards/{card.Id}/answer", new CardAnswerRequest(["Approva"], null))).EnsureSuccessStatusCode();
        await WaitAsync(async () => (await MessagesAsync()).FirstOrDefault(m => m.Author == "Scrivano" && m.Text.Contains("nota salvata: ciao")));

        (await alice.PostAsJsonAsync($"/api/workspace/channels/{channel}/messages", new NewMessageRequest("@Scrivano cosa hai salvato?"))).EnsureSuccessStatusCode();
        var second = await WaitAsync(async () => (await MessagesAsync()).FirstOrDefault(m => m.Author == "Scrivano" && m.ParentId == null));
        Assert.Contains("nota salvata: ciao", second.Text);
        Assert.Single(mcp.Calls); // nessuna nuova chiamata
        Assert.DoesNotContain((await alice.GetFromJsonAsync<List<ActionCardDto>>($"/api/workspace/channels/{channel}/cards"))!, c => c.Status == CardStatus.Open);

        using var scope = app.Services.CreateScope();
        await using var db = await scope.ServiceProvider.GetRequiredService<Microsoft.EntityFrameworkCore.IDbContextFactory<AppDb>>().CreateDbContextAsync();
        var saved = Assert.Single(db.AgentSessions.Where(x => x.ChannelId == channel));
        Assert.Equal("Scrivano", saved.Agent);
        Assert.DoesNotContain("Conversazione recente", saved.State); // il prompt con la trascrizione non resta nella sessione
        Assert.Contains("cosa hai salvato?", saved.State); // la richiesta resta solo in forma breve
    }

    [Fact]
    public void ApprovalState_RoundTrips_AndTheQuestionFitsACard()
    {
        var call = new FunctionCallContent("call_1", "write_note", new Dictionary<string, object?> { ["text"] = new string('x', 2000) });
        List<ToolApprovalRequestContent> requests = [new("req_1", call)];
        using var session = JsonDocument.Parse("""{"stateBag":{},"chatHistory":[]}""");

        var chain = ToolApprovals.Parse(ToolApprovals.Serialize([new PausedAgent("Scrivano", session.RootElement, requests)]), "Scrivano");
        var only = Assert.Single(chain);
        Assert.Equal("Scrivano", only.Agent);
        Assert.Equal(session.RootElement.GetRawText(), only.Session.GetRawText());
        var back = Assert.Single(only.Requests);
        Assert.Equal("req_1", back.RequestId);
        Assert.Equal("write_note", Assert.IsType<FunctionCallContent>(back.ToolCall).Name);

        var q = ToolApprovals.Question(chain);
        Assert.True(q.Length <= CardRules.MaxQuestion);
        Assert.Contains("write_note", q);
        Assert.Equal("write_note", ToolApprovals.Names(requests));
    }

    // Delega: la catena va dal delegato che vuole lo strumento a chi ha avviato la conversazione, con le sessioni di tutti.
    [Fact]
    public void ApprovalState_OfADelegation_KeepsTheWholeChain()
    {
        List<ToolApprovalRequestContent> requests = [new("req_1", new FunctionCallContent("call_t", "write_note", new Dictionary<string, object?> { ["text"] = "ciao" }))];
        using var inner = JsonDocument.Parse("""{"chatHistory":["esperto"]}""");
        using var middle = JsonDocument.Parse("""{"chatHistory":["vice"]}""");
        using var outer = JsonDocument.Parse("""{"chatHistory":["capo"]}""");

        var chain = ToolApprovals.Parse(ToolApprovals.Serialize(
        [
            new PausedAgent("Esperto", inner.RootElement, requests),
            new PausedAgent("Vice", middle.RootElement, [], "call_2"),
            new PausedAgent("Capo", outer.RootElement, [], "call_1"),
        ]), "Capo");

        Assert.Equal(new[] { "Esperto", "Vice", "Capo" }, chain.Select(c => c.Agent));
        Assert.Equal(new string?[] { null, "call_2", "call_1" }, chain.Select(c => c.CallId));
        Assert.Equal(outer.RootElement.GetRawText(), chain[2].Session.GetRawText());
        Assert.Equal("req_1", Assert.Single(chain[0].Requests).RequestId);
        Assert.Empty(chain[1].Requests);

        var q = ToolApprovals.Question(chain);
        Assert.Contains("Esperto", q);
        Assert.Contains("Vice", q); // per conto di chi lo vuole
        Assert.Contains("write_note", q);
    }

    // Card salvate prima delle deleghe: solo "session" e "requests", dell'autore della card.
    [Fact]
    public void ApprovalState_InTheOldFormat_IsTheCardAuthorsSession()
    {
        var old = """{"session":{"chatHistory":[]},"requests":[]}""";
        var only = Assert.Single(ToolApprovals.Parse(old, "Scrivano"));
        Assert.Equal("Scrivano", only.Agent);
        Assert.Null(only.CallId);
    }
}
