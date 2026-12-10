using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Text.Json;
using A2A;
using A2A.AspNetCore;
using AgentWeb.Shared.Agents;
using AgentWeb.Shared.Workspace;
using AgentWeb.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentWeb.Tests;

// Agente A2A remoto finto su una porta locale. Se la richiesta (nuova) contiene "chiedimi" chiede un chiarimento (input-required);
// alla risposta, che continua lo stesso task, risponde "... (continuato)". streaming: la card lo dichiara e il risultato arriva in due pezzi.
public sealed class FakeA2A : IAsyncDisposable
{
    readonly WebApplication app;
    public string Url { get; }
    public ConcurrentQueue<(string ContextId, string? TaskId, bool Continuation, string Text)> Seen { get; }

    FakeA2A(WebApplication app, string url, ConcurrentQueue<(string, string?, bool, string)> seen) { this.app = app; Url = url; Seen = seen; }

    public static async Task<FakeA2A> StartAsync(bool streaming = false)
    {
        var b = WebApplication.CreateSlimBuilder();
        b.WebHost.UseUrls("http://127.0.0.1:0");
        var app = b.Build();
        var handler = new Handler(streaming);
        var server = new A2AServer(handler, new InMemoryTaskStore(), new ChannelEventNotifier(), NullLogger<A2AServer>.Instance);
        app.MapA2A(server, "/agent");
        app.MapGet("/agent/.well-known/agent-card.json", (HttpContext http) => Results.Text(JsonSerializer.Serialize(new AgentCard
        {
            Name = "Remoto", Description = "Agente remoto di prova", Version = "1.0.0",
            SupportedInterfaces = [new AgentInterface { Url = $"{http.Request.Scheme}://{http.Request.Host}/agent", ProtocolBinding = "JSONRPC", ProtocolVersion = "1.0" }],
            DefaultInputModes = ["text/plain"], DefaultOutputModes = ["text/plain"],
            Capabilities = new AgentCapabilities { Streaming = streaming },
            Skills = [new AgentSkill { Id = "review", Name = "Revisione di codice", Description = "Rivede pull request", Tags = ["code"] }],
        }, A2AJsonUtilities.DefaultOptions), "application/json"));
        await app.StartAsync();
        return new FakeA2A(app, app.Urls.First() + "/agent", handler.Seen);
    }

    sealed class Handler(bool streaming) : IAgentHandler
    {
        public ConcurrentQueue<(string, string?, bool, string)> Seen { get; } = new();

        public async Task ExecuteAsync(RequestContext c, AgentEventQueue q, CancellationToken ct)
        {
            Seen.Enqueue((c.ContextId, c.Task?.Id, c.IsContinuation, c.UserText ?? ""));
            var u = new TaskUpdater(q, c.TaskId, c.ContextId);
            if (c.Task is null) await u.SubmitAsync(cancellationToken: ct);
            await u.StartWorkAsync(cancellationToken: ct);
            if (!c.IsContinuation && (c.UserText ?? "").Contains("chiedimi"))
            {
                await u.RequireInputAsync(new Message { MessageId = Guid.NewGuid().ToString("N"), Role = Role.Agent, Parts = [Part.FromText("Quale versione?")] }, cancellationToken: ct);
                return;
            }
            var suffix = c.IsContinuation ? " (continuato)" : "";
            if (streaming)
            {
                await u.AddArtifactAsync([Part.FromText("prima parte, ")], artifactId: "a1", cancellationToken: ct);
                await u.AddArtifactAsync([Part.FromText("seconda parte" + suffix)], artifactId: "a1", append: true, lastChunk: true, cancellationToken: ct);
            }
            else await u.AddArtifactAsync([Part.FromText("risposta remota" + suffix)], cancellationToken: ct);
            await u.CompleteAsync(cancellationToken: ct);
        }
    }

    public async ValueTask DisposeAsync() { await app.StopAsync(); await app.DisposeAsync(); }
}

// Fase 3 dell'orchestratore: A2A di prima classe (conversazioni che continuano, domande dell'agente remoto, streaming,
// competenze dalla card) e agenti esposti come task A2A con memoria della conversazione e storico.
public sealed class Phase16A2ATests
{
    const string Alice = "alice@test.it", Bob = "bob@test.it";

    static LlmProviderConfig Llm(FakeLlm llm, string model) => new() { Kind = LlmKinds.OpenAI, Url = llm.Url + "/v1", ApiKey = "k", DefaultModel = model };

    static async Task<(HttpClient Alice, int Channel)> WorldAsync(TestApp app, AgentSettings settings, params string[] agents)
    {
        await File.WriteAllTextAsync(Path.Combine(app.Dir, "agentsettings.json"), JsonSerializer.Serialize(settings));
        await app.CreateUserAsync(Alice);
        var alice = await app.LoginAsync(Alice);
        return (alice, await ChannelAsync(alice, agents));
    }

    static async Task<int> ChannelAsync(HttpClient user, params string[] agents)
    {
        var c = (await (await user.PostAsJsonAsync("/api/workspace/channels", new NewChannelRequest($"a2a-{Guid.NewGuid():N}"[..20], IsPrivate: true))).Content.ReadFromJsonAsync<ChannelDto>())!;
        foreach (var a in agents) (await user.PostAsJsonAsync($"/api/workspace/channels/{c.Id}/agents", new { name = a })).EnsureSuccessStatusCode();
        return c.Id;
    }

    static async Task<List<MessageDto>> WaitForAsync(HttpClient alice, int channel, Func<List<MessageDto>, bool> done)
    {
        for (var i = 0; i < 200; i++)
        {
            var messages = (await alice.GetFromJsonAsync<List<MessageDto>>($"/api/workspace/channels/{channel}/messages"))!;
            if (done(messages)) return messages;
            await Task.Delay(100);
        }
        throw new TimeoutException("Il canale non ha raggiunto lo stato atteso entro 20 s.");
    }

    static async Task<TaskDto> WaitForTaskAsync(HttpClient alice, int channel, int id, Func<TaskDto, bool> done)
    {
        for (var i = 0; i < 200; i++)
        {
            var t = (await alice.GetFromJsonAsync<List<TaskDto>>($"/api/workspace/channels/{channel}/tasks"))!.Single(x => x.Id == id);
            if (done(t)) return t;
            await Task.Delay(100);
        }
        throw new TimeoutException("Il task non ha raggiunto lo stato atteso entro 20 s.");
    }

    // In chat: l'agente remoto chiede un chiarimento; la menzione dopo, nello stesso canale, continua lo stesso task A2A
    // (stesso contextId, stesso task) invece di aprirne uno nuovo.
    [Fact]
    public async Task RemoteQuestion_IsAnswered_InTheSameA2ATask()
    {
        await using var remote = await FakeA2A.StartAsync();
        await using var llm = await FakeLlm.StartAsync("ok");
        using var app = new TestApp();
        var (alice, channel) = await WorldAsync(app, new AgentSettings { LocalAgents = [], A2AAgents = [new() { Name = "Remoto", Url = remote.Url }] }, "Remoto");
        using var _ = alice;

        (await alice.PostAsJsonAsync($"/api/workspace/channels/{channel}/messages", new NewMessageRequest("@Remoto chiedimi la versione"))).EnsureSuccessStatusCode();
        await WaitForAsync(alice, channel, m => m.Any(x => x.Author == "Remoto" && x.Text.Contains("Quale versione?")));
        (await alice.PostAsJsonAsync($"/api/workspace/channels/{channel}/messages", new NewMessageRequest("@Remoto la 2.0"))).EnsureSuccessStatusCode();
        await WaitForAsync(alice, channel, m => m.Any(x => x.Author == "Remoto" && x.Text == "risposta remota (continuato)"));

        var seen = remote.Seen.ToList();
        Assert.Equal(2, seen.Count);
        Assert.False(seen[0].Continuation);
        Assert.True(seen[1].Continuation);
        Assert.Equal(seen[0].ContextId, seen[1].ContextId);
        Assert.NotNull(seen[1].TaskId);
    }

    // Un task remoto in attesa che l'agente remoto non conosce più (es. si è riavviato): la richiesta fallisce una volta,
    // poi la conversazione riparte con un task nuovo invece di fallire per sempre.
    [Fact]
    public async Task ForgottenRemoteTask_DoesNotBlockTheConversation()
    {
        await using var remote = await FakeA2A.StartAsync();
        using var app = new TestApp();
        var (alice, channel) = await WorldAsync(app, new AgentSettings { LocalAgents = [], A2AAgents = [new() { Name = "Remoto", Url = remote.Url }] }, "Remoto");
        using var _ = alice;
        await using (var db = await app.Services.GetRequiredService<IDbContextFactory<AppDb>>().CreateDbContextAsync())
        {
            db.A2ASessions.Add(new A2ASessionEntity { Agent = "Remoto", Key = $"channel:{channel}", ContextId = "ctx-vecchio", TaskId = "task-sparito", UpdatedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }
        (await alice.PostAsJsonAsync($"/api/workspace/channels/{channel}/messages", new NewMessageRequest("@Remoto prima"))).EnsureSuccessStatusCode();
        // La prima: il task in attesa non esiste più dall'altra parte (errore nel canale, o una risposta in un task nuovo).
        await WaitForAsync(alice, channel, m => m.Any(x => (x.Kind == AuthorKind.System && x.Text.Contains("Remoto non")) || x.Author == "Remoto"));
        await using (var db = await app.Services.GetRequiredService<IDbContextFactory<AppDb>>().CreateDbContextAsync())
        {
            for (var i = 0; i < 50 && await db.A2ASessions.AnyAsync(x => x.TaskId == "task-sparito"); i++) await Task.Delay(100);
            Assert.False(await db.A2ASessions.AnyAsync(x => x.TaskId != null)); // il task sparito non si ripropone
        }
        (await alice.PostAsJsonAsync($"/api/workspace/channels/{channel}/messages", new NewMessageRequest("@Remoto seconda"))).EnsureSuccessStatusCode();
        await WaitForAsync(alice, channel, m => m.Count(x => x.Author == "Remoto" && x.Text == "risposta remota") >= 1 && m.Any(x => x.Text.Contains("seconda")));
        Assert.False(remote.Seen.Last().Continuation); // un task nuovo
    }

    // In un task: la domanda dell'agente remoto passa il task a chi l'ha chiesto; la sua risposta nel thread lo restituisce
    // all'agente remoto, che continua lo stesso task A2A e chiude il task.
    [Fact]
    public async Task RemoteQuestion_InATask_GoesToTheRequester_AndTheReplyContinuesIt()
    {
        await using var remote = await FakeA2A.StartAsync();
        using var app = new TestApp();
        var (alice, channel) = await WorldAsync(app, new AgentSettings { LocalAgents = [], A2AAgents = [new() { Name = "Remoto", Url = remote.Url }] }, "Remoto");
        using var _ = alice;
        var request = (await (await alice.PostAsJsonAsync($"/api/workspace/channels/{channel}/tasks/from-text", new { text = "chiedimi quale release preparare" }))
            .Content.ReadFromJsonAsync<TaskDto>())!;

        var handed = await WaitForTaskAsync(alice, channel, request.Id, t => !t.AssigneeIsAgent);
        Assert.Equal((Alice, WorkStatus.Todo), (handed.Assignee, handed.Status));
        Assert.Contains("Quale versione?", handed.Result);

        (await alice.PostAsJsonAsync($"/api/workspace/channels/{channel}/messages", new NewMessageRequest("la 2.0", ParentId: handed.MessageId))).EnsureSuccessStatusCode();
        var done = await WaitForTaskAsync(alice, channel, request.Id, t => t.Status == WorkStatus.Done);
        Assert.Equal("risposta remota (continuato)", done.Result);
        var seen = remote.Seen.ToList();
        Assert.True(seen[^1].Continuation);
        Assert.Equal(seen[0].ContextId, seen[^1].ContextId);
    }

    // Card con streaming: il risultato arriva a pezzi e si ricompone.
    [Fact]
    public async Task StreamingRemote_ResultChunks_AreJoined()
    {
        await using var remote = await FakeA2A.StartAsync(streaming: true);
        using var app = new TestApp();
        var (alice, channel) = await WorldAsync(app, new AgentSettings { LocalAgents = [], A2AAgents = [new() { Name = "Remoto", Url = remote.Url }] }, "Remoto");
        using var _ = alice;
        (await alice.PostAsJsonAsync($"/api/workspace/channels/{channel}/messages", new NewMessageRequest("@Remoto dimmi"))).EnsureSuccessStatusCode();
        await WaitForAsync(alice, channel, m => m.Any(x => x.Author == "Remoto" && x.Text == "prima parte, seconda parte"));
    }

    // Chi delega vede le competenze dell'agente remoto (dalla sua card), non un'etichetta generica.
    [Fact]
    public async Task Team_DescribesRemoteAgents_WithTheSkillsOfTheirCard()
    {
        await using var remote = await FakeA2A.StartAsync();
        await using var llm = await FakeLlm.StartAsync("ok");
        using var app = new TestApp();
        var settings = new AgentSettings
        {
            LocalAgents = [new() { Name = "Capo", Prompt = "Coordini.", Llm = Llm(llm, "esperto") }],
            A2AAgents = [new() { Name = "Remoto", Url = remote.Url }],
        };
        var (alice, channel) = await WorldAsync(app, settings, "Capo", "Remoto");
        using var _ = alice;
        (await alice.PostAsJsonAsync($"/api/workspace/channels/{channel}/messages", new NewMessageRequest("@Capo chi rivede il codice?"))).EnsureSuccessStatusCode();
        await WaitForAsync(alice, channel, m => m.Any(x => x.Author == "Capo"));
        var prompt = Assert.Single(llm.PromptsSeen["esperto"]);
        Assert.Contains("Remoto: Agente remoto di prova", prompt);
        Assert.Contains("Revisione di codice (Rivede pull request)", prompt);
    }

    // Un nostro agente esposto: card con le competenze pubbliche e lo streaming; ogni richiesta è un task completato con il
    // risultato; stesso contextId = stessa conversazione, ma solo per lo stesso utente; ogni chiamata finisce nello storico.
    [Fact]
    public async Task ExposedAgent_RemembersTheConversation_PerCaller_AndIsRecorded()
    {
        await using var llm = await FakeLlm.StartAsync("risposta esposta");
        using var app = new TestApp();
        var settings = new AgentSettings
        {
            LocalAgents = [new() { Name = "Pubblico", Prompt = "Rispondi.", Protocol = AgentProtocols.A2A, Llm = Llm(llm, "esperto"), PublicSkills = ["Revisione di codice", " ", "Traduzioni"] }],
        };
        var (alice, _) = await WorldAsync(app, settings, "Pubblico");
        await app.CreateUserAsync(Bob);
        using var bobWeb = await app.LoginAsync(Bob);
        await ChannelAsync(bobWeb, "Pubblico");

        async Task<IA2AClient> ClientAsync(HttpClient web)
        {
            var r = await web.PostAsJsonAsync("/api/account/tokens", new NewApiTokenRequest("a2a"));
            var http = app.Bearer((await r.Content.ReadFromJsonAsync<ApiTokenDto>())!.Token);
            var card = await new A2ACardResolver(new Uri(app.Server.BaseAddress, "a2a/Pubblico/"), http).GetAgentCardAsync();
            Assert.True(card.Capabilities!.Streaming);
            Assert.Equal(["Revisione di codice", "Traduzioni"], card.Skills!.Select(s => s.Name));
            return A2AClientFactory.Create(card, http);
        }
        static async Task<AgentTask> SendAsync(IA2AClient client, string text, string context)
        {
            var response = await client.SendMessageAsync(new SendMessageRequest
            {
                Message = new Message { MessageId = Guid.NewGuid().ToString("N"), Role = Role.User, Parts = [Part.FromText(text)], ContextId = context },
            });
            return Assert.IsType<AgentTask>(response.Task);
        }

        var a = await ClientAsync(alice);
        var first = await SendAsync(a, "domanda segreta di alice", "conv-1");
        Assert.Equal(TaskState.Completed, first.Status.State);
        Assert.Equal("risposta esposta", string.Concat(Assert.Single(first.Artifacts!).Parts.Select(p => p.Text)));
        await SendAsync(a, "seconda domanda", "conv-1");
        await SendAsync(await ClientAsync(bobWeb), "domanda di bob", "conv-1"); // stesso contextId, altro utente

        var prompts = llm.PromptsSeen["esperto"].ToList();
        Assert.Equal(3, prompts.Count);
        Assert.DoesNotContain("Conversazione finora", prompts[0]);
        Assert.Contains("domanda segreta di alice", prompts[1]);
        Assert.Contains("risposta esposta", prompts[1]);
        Assert.DoesNotContain("domanda segreta di alice", prompts[2]);

        await using var db = await app.Services.GetRequiredService<IDbContextFactory<AppDb>>().CreateDbContextAsync();
        for (var i = 0; i < 50 && await db.AgentRuns.CountAsync(r => r.Kind == "a2a") < 3; i++) await Task.Delay(100);
        Assert.Equal(3, await db.AgentRuns.CountAsync(r => r.Kind == "a2a" && r.Agent == "Pubblico"));
        alice.Dispose();
    }
}
