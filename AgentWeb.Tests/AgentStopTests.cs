using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentWeb.Shared.Agents;
using AgentWeb.Shared.Workspace;
using AgentWeb.Web;
using Microsoft.AspNetCore.SignalR.Client;

namespace AgentWeb.Tests;

// Pulsante "Ferma": una risposta (o un task) in streaming si interrompe dall'hub o via HTTP; il testo già scritto resta
// come messaggio segnato "interrotto", la risposta completa non arriva mai, e chi non vede il canale non ferma niente.
public sealed class AgentStopTests : IAsyncLifetime
{
    // Lunga: 4 caratteri ogni FakeLlm.Drip, qualche secondo in tutto. Si ferma ben prima della fine.
    static readonly string Answer = string.Concat(Enumerable.Range(1, 80).Select(i => $"frase {i}. "));

    TestApp app = null!;
    FakeLlm llm = null!;

    public async Task InitializeAsync()
    {
        llm = await FakeLlm.StartAsync(Answer);
        app = new TestApp();
        var settings = new AgentSettings
        {
            LocalAgents =
            [
                new() { Name = "Lento", Prompt = "Rispondi.", Llm = new() { Kind = LlmKinds.OpenAI, Url = llm.Url + "/v1", ApiKey = "k", DefaultModel = "goccia" } },
            ],
        };
        await File.WriteAllTextAsync(Path.Combine(app.Dir, "agentsettings.json"), JsonSerializer.Serialize(settings));
        await app.CreateUserAsync("alice@test.it");
        await app.CreateUserAsync("bob@test.it");
    }

    public async Task DisposeAsync() { app.Dispose(); await llm.DisposeAsync(); }

    async Task<(HttpClient Http, Live Live, int Channel)> PrivateChannelAsync()
    {
        var token = (await app.LoginTokensAsync("alice@test.it")).AccessToken;
        var http = app.Bearer(token);
        var channel = (await (await http.PostAsJsonAsync("/api/workspace/channels", new NewChannelRequest("ferma", IsPrivate: true))).Content.ReadFromJsonAsync<ChannelDto>())!.Id;
        (await http.PostAsJsonAsync($"/api/workspace/channels/{channel}/agents", new { name = "Lento" })).EnsureSuccessStatusCode();
        var live = await app.ConnectAsync(token, messagePack: true);
        Assert.True(await live.WatchAsync(channel));
        return (http, live, channel);
    }

    // Aspetta il primo pezzo dell'anteprima: da lì l'agente sta scrivendo e c'è qualcosa da fermare.
    static async Task WaitForDeltaAsync(Live live, int channel) =>
        Assert.NotEmpty(await live.CollectAsync(e => e is { Kind: "stream", Typing: true } && e.ChannelId == channel, TimeSpan.FromSeconds(20), stopAfter: 1));

    static async Task<List<WorkspaceEvent>> UntilAsync(Live live, int channel, Func<List<WorkspaceEvent>, bool> done)
    {
        var got = new List<WorkspaceEvent>();
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < deadline && !done(got))
            got.AddRange(await live.CollectAsync(e => e.ChannelId == channel, TimeSpan.FromMilliseconds(200)));
        return got;
    }

    [Fact]
    public async Task StopFromHub_SavesThePartialReplyMarkedAsStopped_AndTheFullAnswerNeverArrives()
    {
        var (http, live, channel) = await PrivateChannelAsync();
        await using var _ = live;
        using var __ = http;
        (await http.PostAsJsonAsync($"/api/workspace/channels/{channel}/messages", new NewMessageRequest("@Lento raccontami tutto"))).EnsureSuccessStatusCode();
        await WaitForDeltaAsync(live, channel);

        // Chi non vede il canale privato non ferma niente (e non scopre se c'è un lavoro in corso).
        var bobToken = (await app.LoginTokensAsync("bob@test.it")).AccessToken;
        await using (var bob = await app.ConnectAsync(bobToken))
            Assert.False(await bob.Hub.InvokeAsync<bool>("StopAgent", channel, "Lento"));
        using (var bobHttp = app.Bearer(bobToken))
            Assert.Equal(HttpStatusCode.NotFound, (await bobHttp.PostAsync($"/api/workspace/channels/{channel}/agents/Lento/stop", null)).StatusCode);

        Assert.True(await live.Hub.InvokeAsync<bool>("StopAgent", channel, "lento")); // il nome non distingue maiuscole

        var events = await UntilAsync(live, channel, got => got.Any(e => e is { Kind: "typing", Agent: "Lento", Typing: false }));
        var saved = Assert.Single(events, e => e is { Kind: "message", Message.Author: "Lento" }).Message!;
        Assert.Contains("⏹", saved.Text);
        Assert.Contains("alice", saved.Text);
        Assert.DoesNotContain("@test.it", saved.Text); // niente email nel canale
        var partial = saved.Text[..saved.Text.IndexOf("\n\n", StringComparison.Ordinal)];
        Assert.StartsWith("frase 1.", partial);
        Assert.True(Answer.StartsWith(partial, StringComparison.Ordinal), "il testo salvato è l'inizio della risposta");
        Assert.True(partial.Length < Answer.Trim().Length, "fermato prima della fine");
        Assert.Contains(events, e => e is { Kind: "stream", Agent: "Lento", Typing: false }); // l'anteprima si chiude

        // Più niente dopo: né la risposta intera né un avviso d'errore. Fermare di nuovo non trova lavori.
        var later = await live.CollectAsync(e => e is { Kind: "message" } && e.ChannelId == channel, TimeSpan.FromSeconds(1));
        Assert.Empty(later);
        Assert.False(await live.Hub.InvokeAsync<bool>("StopAgent", channel, "Lento"));
        Assert.Equal(HttpStatusCode.Conflict, (await http.PostAsync($"/api/workspace/channels/{channel}/agents/Lento/stop", null)).StatusCode);
        var messages = (await http.GetFromJsonAsync<List<MessageDto>>($"/api/workspace/channels/{channel}/messages"))!;
        Assert.Single(messages, m => m.Author == "Lento");
    }

    [Fact]
    public async Task StopFromHttp_FailsTheTask_WithTheReason_AndKeepsThePartialText()
    {
        var (http, live, channel) = await PrivateChannelAsync();
        await using var _ = live;
        using var __ = http;
        var task = (await (await http.PostAsJsonAsync($"/api/workspace/channels/{channel}/tasks", new NewTaskRequest("relazione", "scrivi tutto", "Lento")))
            .Content.ReadFromJsonAsync<TaskDto>())!;
        await WaitForDeltaAsync(live, channel);

        Assert.Equal(HttpStatusCode.NoContent, (await http.PostAsync($"/api/workspace/channels/{channel}/agents/Lento/stop", null)).StatusCode);

        var events = await UntilAsync(live, channel, got => got.Any(e => e is { Kind: "typing", Agent: "Lento", Typing: false }));
        var saved = Assert.Single(events, e => e is { Kind: "message", Message.Author: "Lento" }).Message!;
        Assert.Contains("⏹", saved.Text);
        var stopped = (await http.GetFromJsonAsync<List<TaskDto>>($"/api/workspace/channels/{channel}/tasks"))!.Single(t => t.Id == task.Id);
        Assert.Equal(WorkStatus.Failed, stopped.Status); // non torna "da fare": ripartirebbe da solo al riavvio
        Assert.Contains("alice", stopped.Result);
    }
}

// Il registro dei lavori fermabili, senza server: chiave per canale e agente, un solo "Ferma" vince, la fine libera la chiave.
public sealed class AgentStopScopeTests
{
    [Fact]
    public void Scope_IsKeyedByChannelAndAgent_AndRemovedWhenTheWorkEnds()
    {
        var stops = new AgentStops(null!, Microsoft.Extensions.Logging.Abstractions.NullLogger<AgentStops>.Instance);
        using (var scope = stops.Start(1, "Capo", CancellationToken.None))
        {
            Assert.True(stops.IsRunning(1, "capo"));
            Assert.False(stops.IsRunning(2, "Capo"));
            Assert.Null(scope.StoppedBy);
        }
        Assert.False(stops.IsRunning(1, "Capo"));
    }

    [Fact]
    public void ServerShutdown_CancelsTheWork_WithoutAPersonWhoStoppedIt()
    {
        var stops = new AgentStops(null!, Microsoft.Extensions.Logging.Abstractions.NullLogger<AgentStops>.Instance);
        using var server = new CancellationTokenSource();
        using var scope = stops.Start(1, "Capo", server.Token);
        server.Cancel();
        Assert.True(scope.Token.IsCancellationRequested);
        Assert.Null(scope.StoppedBy); // il worker lo distingue da un "Ferma": nessun messaggio interrotto
    }
}
