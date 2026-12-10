using System.Text.Json;
using AgentWeb.Cli;
using AgentWeb.Shared.Agents;
using AgentWeb.Shared.Workspace;

namespace AgentWeb.Tests;

// La CLI allineata alle fasi 2–4: flussi (salva, mostra, avvia, elimina), passi di piano nei task, albero dei lavori,
// scheda degli agenti esposti via A2A e istruzioni A2A dopo `token create`.
public sealed class Phase18CliOrchestrationTests : IDisposable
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
    public async Task Flows_SaveShowRunAndDelete_FromTheCli()
    {
        await using var llm = await WorldAsync();
        const string json = """
            { "name": "Revisione", "description": "Due passi",
              "steps": [ { "title": "Analizza {input}", "assignee": "@Esperto" },
                         { "title": "Riassumi", "assignee": "Esperto", "after": [1], "approval": true } ] }
            """;
        Assert.Equal(0, (await Cli(json, "flow", "save", "--file", "-")).Code);
        // Stesso nome (maiuscole diverse): aggiorna invece di crearne un secondo.
        Assert.Equal(0, (await Cli(json.Replace("\"Revisione\"", "\"revisione\"").Replace("Due passi", "Aggiornato"), "flow", "save", "--file", "-")).Code);
        var flows = JsonSerializer.Deserialize<List<FlowDto>>((await Cli(null, "flow", "list", "--json")).Out, CliJson.Options)!;
        var flow = Assert.Single(flows);
        Assert.Equal("Aggiornato", flow.Description);
        Assert.Equal("revisione", flow.Name); // il salvataggio aggiorna anche il nome

        var shown = await Cli(null, "flow", "show", "REVISIONE");
        Assert.Contains("2. Riassumi  → @Esperto  dopo 1  [da approvare]", shown.Out);

        var started = await Cli(null, "flow", "run", "Revisione", "lavori", "il", "modulo", "pagamenti", "--json");
        Assert.Equal(0, started.Code);
        var root = JsonSerializer.Deserialize<TaskDto>(started.Out, CliJson.Options)!;
        Assert.Equal("revisione: il modulo pagamenti", root.Title);

        // I passi nell'elenco dei task: di quale task, dopo cosa, da approvare. Il secondo aspetta il primo e la tua approvazione.
        string list = "";
        for (var i = 0; i < 100; i++)
        {
            list = (await Cli(null, "task", "list", "lavori")).Out;
            if (list.Contains("Done") && list.Contains("Waiting")) break;
            await Task.Delay(100);
        }
        Assert.Contains($"Analizza il modulo pagamenti  → @Esperto  (passo di #{root.Id})", list);
        Assert.Matches(@"#(\d+)\s+Waiting\s+Riassumi  → @Esperto  \(passo di #\d+\)  dopo #\d+  \[da approvare\]", list);
        var step = System.Text.RegularExpressions.Regex.Match(list, @"#(\d+)\s+Waiting\s+Riassumi").Groups[1].Value;
        Assert.Equal(0, (await Cli(null, "task", "approve", step)).Code);

        Assert.Equal(0, (await Cli(null, "flow", "delete", "Revisione")).Code);
        Assert.Equal(1, (await Cli(null, "flow", "show", "Revisione")).Code);
    }

    [Fact]
    public async Task FlowSave_RejectsAnInvalidFlowBeforeCallingTheServer()
    {
        await using var llm = await WorldAsync();
        var r = await Cli("""{ "name": "Vuoto", "steps": [] }""", "flow", "save", "--file", "-");
        Assert.Equal(ExitCodes.Usage, r.Code);
        Assert.Equal(2, (await Cli("{ non json", "flow", "save", "--file", "-")).Code);
    }

    [Fact]
    public async Task RunList_ShowsTheTreeOfAgentRuns()
    {
        await using var llm = await WorldAsync();
        Assert.Equal(0, (await Cli(null, "message", "send", "lavori", "@Esperto", "ciao")).Code);
        string tree = "";
        for (var i = 0; i < 100 && !tree.Contains("Esperto"); i++) { tree = (await Cli(null, "run", "list")).Out; await Task.Delay(100); }
        Assert.Matches(@"^Esperto  \w+  #lavori  ", tree);
        var json = JsonSerializer.Deserialize<List<RunNodeDto>>((await Cli(null, "run", "list", "--roots", "1", "--json")).Out, CliJson.Options)!;
        Assert.All(json, r => Assert.Equal("lavori", r.Channel));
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
