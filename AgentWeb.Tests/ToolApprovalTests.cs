using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Text.Json;
using AgentWeb.Shared.Agents;
using AgentWeb.Shared.Workspace;
using AgentWeb.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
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

    async Task SetupAsync()
    {
        var settings = new AgentSettings
        {
            McpServers = [new McpServerConfig { Name = "note", Url = mcp.Url + "/mcp" }],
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

        (await alice.PostAsJsonAsync($"/api/workspace/cards/{card.Id}/answer", new CardAnswerRequest(["Approva"], null))).EnsureSuccessStatusCode();
        var done = await FinishedAsync(task.Id);
        Assert.Equal(WorkStatus.Done, done.Status);
        Assert.Contains("nota salvata: ciao", done.Result);
        Assert.Equal(["ciao"], mcp.Calls.ToArray()); // eseguito una volta, con gli argomenti mostrati nella card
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

    [Fact]
    public async Task OutsideATask_TheToolDoesNotRun_AndTheAgentSaysToAskForATask()
    {
        await SetupAsync();
        (await alice.PostAsJsonAsync($"/api/workspace/channels/{channel}/messages", new NewMessageRequest("@Scrivano salva la nota ciao"))).EnsureSuccessStatusCode();

        var reply = await WaitAsync(async () => (await alice.GetFromJsonAsync<List<MessageDto>>($"/api/workspace/channels/{channel}/messages"))!
            .FirstOrDefault(m => m.Author == "Scrivano"));
        Assert.Contains("chiedimelo come task", reply.Text);
        Assert.Empty(mcp.Calls);
        Assert.Empty((await alice.GetFromJsonAsync<List<ActionCardDto>>($"/api/workspace/channels/{channel}/cards"))!);
    }

    [Fact]
    public void ApprovalState_RoundTrips_AndTheQuestionFitsACard()
    {
        var call = new FunctionCallContent("call_1", "write_note", new Dictionary<string, object?> { ["text"] = new string('x', 2000) });
        List<ToolApprovalRequestContent> requests = [new("req_1", call)];
        using var session = JsonDocument.Parse("""{"stateBag":{},"chatHistory":[]}""");

        var (savedSession, saved) = ToolApprovals.Parse(ToolApprovals.Serialize(session.RootElement, requests));
        Assert.Equal(session.RootElement.GetRawText(), savedSession.GetRawText());
        var back = Assert.Single(saved);
        Assert.Equal("req_1", back.RequestId);
        Assert.Equal("write_note", Assert.IsType<FunctionCallContent>(back.ToolCall).Name);

        var q = ToolApprovals.Question(requests);
        Assert.True(q.Length <= CardRules.MaxQuestion);
        Assert.Contains("write_note", q);
        Assert.Equal("write_note", ToolApprovals.Names(requests));
    }
}
