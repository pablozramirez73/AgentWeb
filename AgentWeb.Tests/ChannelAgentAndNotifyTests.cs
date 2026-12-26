using System.Text.Json;
using AgentWeb.Shared.Agents;
using AgentWeb.Shared.Workspace;
using AgentWeb.Web;
using Microsoft.Extensions.DependencyInjection;

namespace AgentWeb.Tests;

// Scritture del workspace che un audit ha trovato non atomiche: aggiunta di un agente a un canale e preferenza di notifica.
public sealed class ChannelAgentAndNotifyTests : IAsyncLifetime
{
    TestApp app = null!;
    WorkspaceStore ws = null!;
    int channel;

    public async Task InitializeAsync()
    {
        app = new TestApp();
        var settings = new AgentSettings
        {
            LocalAgents = [new() { Name = "Esperto", Prompt = "Dai pareri.", Llm = new() { Kind = LlmKinds.OpenAI, Url = "http://127.0.0.1:9/v1", ApiKey = "k", DefaultModel = "m" } }],
        };
        await File.WriteAllTextAsync(Path.Combine(app.Dir, "agentsettings.json"), JsonSerializer.Serialize(settings));
        await app.CreateUserAsync("alice@test.it");
        ws = app.Services.GetRequiredService<WorkspaceStore>();
        channel = (await ws.CreateChannelAsync("squadra", "alice@test.it")).Id;
    }

    public Task DisposeAsync() { app.Dispose(); return Task.CompletedTask; }

    // Due aggiunte contemporanee (doppio clic, due audit nello stesso canale): nessun errore, un solo agente, un solo avviso.
    [Fact]
    public async Task ConcurrentAdds_OfTheSameAgent_AllSucceed_AndAddItOnce()
    {
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => ws.AddChannelAgentAsync(channel, "alice@test.it", "Esperto"))));

        Assert.Equal(["Esperto"], await ws.ChannelAgentNamesAsync(channel));
        Assert.Single(await ws.LatestMessagesAsync(channel, 20), m => m.Kind == AuthorKind.System && m.Text.Contains("Esperto"));
    }

    // Un admin rinomina l'agente cambiando solo le maiuscole: aggiungerlo di nuovo non crea una seconda riga.
    [Fact]
    public async Task AgentRenamedOnlyInCase_IsNotAddedTwice()
    {
        await ws.AddChannelAgentAsync(channel, "alice@test.it", "Esperto");
        app.Services.GetRequiredService<AgentSettingsStore>().Update(s => { s.FindLocal("Esperto")!.Name = "ESPERTO"; return true; });

        await ws.AddChannelAgentAsync(channel, "alice@test.it", "ESPERTO");

        Assert.Equal(["ESPERTO"], await ws.ChannelAgentNamesAsync(channel));
    }

    [Fact]
    public async Task NotifyLevel_IsReplacedInPlace_AndDefaultRemovesIt()
    {
        await ws.SetChannelNotifyAsync(channel, "alice@test.it", NotifyLevels.Mute);
        await ws.SetChannelNotifyAsync(channel, "alice@test.it", NotifyLevels.Mentions);
        Assert.Equal(NotifyLevels.Mentions, (await ws.GetChannelNotifyAsync(channel, "alice@test.it")).Level);

        await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Task.Run(() =>
            ws.SetChannelNotifyAsync(channel, "alice@test.it", i % 2 == 0 ? NotifyLevels.All : NotifyLevels.Mute))));
        Assert.Contains((await ws.GetChannelNotifyAsync(channel, "alice@test.it")).Level, new[] { NotifyLevels.All, NotifyLevels.Mute });

        await ws.SetChannelNotifyAsync(channel, "alice@test.it", NotifyLevels.Default);
        Assert.Equal(NotifyLevels.Default, (await ws.GetChannelNotifyAsync(channel, "alice@test.it")).Level);
    }
}
