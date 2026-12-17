using System.Text.Json;
using AgentWeb.Cli;
using AgentWeb.Shared.Agents;
using AgentWeb.Shared.Workspace;

namespace AgentWeb.Tests;

// La CLI per gli agenti esposti via A2A: scheda dell'agente e istruzioni A2A dopo `token create`.
public sealed class CliA2ATests : IDisposable
{
    readonly TestApp app = new();

    sealed record Run(int Code, string Out, string Err);

    async Task<Run> Cli(string? stdin, params string[] args)
    {
        var o = new StringWriter();
        var e = new StringWriter();
        var env = new CliEnvironment
        {
            In = new StringReader(stdin ?? ""), Out = o, Err = e,
            ConfigDir = Path.Combine(app.Dir, "cli-alice"),
            CreateHandler = () => app.Server.CreateHandler(),
            DefaultServer = app.Server.BaseAddress.ToString(),
        };
        var code = await CliApp.RunAsync(args, env);
        return new(code, o.ToString().Trim(), e.ToString().Trim());
    }

    async Task<FakeLlm> WorldAsync()
    {
        var llm = await FakeLlm.StartAsync("fatto");
        var cfg = new LlmProviderConfig { Kind = LlmKinds.OpenAI, Url = llm.Url + "/v1", ApiKey = "k", DefaultModel = "esperto" };
        await File.WriteAllTextAsync(Path.Combine(app.Dir, "agentsettings.json"), JsonSerializer.Serialize(new AgentSettings
        {
            LocalAgents =
            [
                new() { Name = "Esperto", Prompt = "Dai pareri.", Llm = cfg },
                new() { Name = "Pubblico", Prompt = "Rispondi.", Llm = cfg, Protocol = AgentProtocols.A2A, PublicDescription = "Agente pubblico", PublicSkills = ["Traduzioni"] },
            ],
        }));
        await app.CreateUserAsync("alice@test.it");
        Assert.Equal(0, (await Cli(TestApp.Password, "login", "--email", "alice@test.it", "--password-stdin")).Code);
        Assert.Equal(0, (await Cli(null, "channel", "create", "lavori")).Code);
        using var alice = await app.LoginAsync("alice@test.it");
        var channels = await System.Net.Http.Json.HttpClientJsonExtensions.GetFromJsonAsync<List<ChannelDto>>(alice, "/api/workspace/channels");
        var id = channels!.Single(c => c.Name == "lavori").Id;
        foreach (var a in new[] { "Esperto", "Pubblico" })
            (await System.Net.Http.Json.HttpClientJsonExtensions.PostAsJsonAsync(alice, $"/api/workspace/channels/{id}/agents", new { name = a })).EnsureSuccessStatusCode();
        return llm;
    }

    [Fact]
    public async Task A2ACard_AndTokenInstructions()
    {
        await using var llm = await WorldAsync();
        var card = await Cli(null, "a2a", "card", "@Pubblico");
        Assert.Equal(0, card.Code);
        Assert.Contains("Pubblico  Agente pubblico", card.Out);
        Assert.Contains("JSONRPC", card.Out);
        Assert.Contains("Competenze: Traduzioni", card.Out);
        Assert.Equal(1, (await Cli(null, "a2a", "card", "Esperto")).Code); // non esposto via A2A

        var token = await Cli(null, "token", "create", "client-a2a");
        Assert.Contains("a2a/<nome>/.well-known/agent-card.json", token.Out);
    }

    public void Dispose() => app.Dispose();
}
