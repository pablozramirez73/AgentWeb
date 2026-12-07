using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using A2A;
using AgentWeb.Shared.Agents;
using AgentWeb.Shared.Workspace;
using AgentWeb.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Microsoft.Extensions.Logging.Abstractions;
using static AgentWeb.Shared.Lang;

namespace AgentWeb.Tests;

// Finto LLM su una porta locale: parla OpenAI (/v1/chat/completions, /v1/models), Anthropic (/v1/messages) e Ollama (/api/tags).
// Per OpenAI la risposta dipende dal modello richiesto:
//   "capo"    -> al primo giro chiama lo strumento ask_agent verso Esperto, al secondo compone "sintesi: <risposta>";
//                senza strumenti offerti (es. il piano di un task) risponde subito "sintesi: ", come farebbe un modello vero
//   "prende"  -> in chat risponde "TASK: …" (prende la richiesta come task), nel task "risultato del task"
//   altrimenti -> il testo fisso passato a StartAsync
public sealed class FakeLlm : IAsyncDisposable
{
    readonly WebApplication app;
    public string Url { get; }
    public List<string> Requests { get; } = [];
    // Per modello: gli strumenti offerti nell'ultima richiesta e il system prompt ricevuto.
    public System.Collections.Concurrent.ConcurrentDictionary<string, List<string>> ToolsSeen { get; } = new();
    public System.Collections.Concurrent.ConcurrentDictionary<string, string> SystemSeen { get; } = new();
    // Per modello: il testo dei messaggi utente di ogni richiesta, nell'ordine di arrivo.
    public System.Collections.Concurrent.ConcurrentDictionary<string, System.Collections.Concurrent.ConcurrentQueue<string>> PromptsSeen { get; } = new();

    FakeLlm(WebApplication app, string url) { this.app = app; Url = url; }

    public static async Task<FakeLlm> StartAsync(string reply)
    {
        var b = WebApplication.CreateSlimBuilder();
        b.WebHost.UseUrls("http://127.0.0.1:0");
        var app = b.Build();
        FakeLlm? self = null;
        app.MapPost("/v1/chat/completions", async (HttpRequest r) =>
        {
            using var body = await JsonDocument.ParseAsync(r.Body);
            var model = body.RootElement.GetProperty("model").GetString();
            // Gli agenti nel canale chiedono la risposta in streaming (SSE), le altre chiamate intera.
            var stream = body.RootElement.TryGetProperty("stream", out var st) && st.ValueKind == JsonValueKind.True;
            IResult Completion(string m, string? content, string finish, object? toolCalls) =>
                stream ? new StreamedCompletion(m, content, finish, toolCalls, m.StartsWith("goccia") ? Drip : default) : FakeLlm.Completion(m, content, finish, toolCalls);
            lock (self!.Requests) self.Requests.Add($"openai {r.Headers.Authorization} {model}");
            if (model?.StartsWith("lento") == true) await Task.Delay(1500); // per misurare il parallelismo
            var toolResult = body.RootElement.GetProperty("messages").EnumerateArray()
                .Where(m => m.GetProperty("role").GetString() == "tool").Select(m => m.GetProperty("content").ToString()).FirstOrDefault();
            self.ToolsSeen[model!] = body.RootElement.TryGetProperty("tools", out var tools)
                ? tools.EnumerateArray().Select(t => t.GetProperty("function").GetProperty("name").GetString()!).ToList() : [];
            self.SystemSeen[model!] = body.RootElement.GetProperty("messages").EnumerateArray()
                .Where(m => m.GetProperty("role").GetString() == "system").Select(m => m.GetProperty("content").ToString()).FirstOrDefault() ?? "";
            var userText = string.Join("\n", body.RootElement.GetProperty("messages").EnumerateArray()
                .Where(m => m.GetProperty("role").GetString() == "user").Select(m => m.GetProperty("content").ToString()));
            self.PromptsSeen.GetOrAdd(model!, _ => new()).Enqueue(userText);
            // "tool:<nome>:<argomenti JSON>": al primo giro chiama lo strumento, al secondo risponde "fatto: <risultato>".
            if (model!.StartsWith("tool:"))
            {
                var parts = model.Split(':', 3);
                if (toolResult is null)
                    return Completion(model, null, "tool_calls", new[] { new { id = "call_t", type = "function", function = new { name = parts[1], arguments = parts[2].Replace("{URL}", self.Url) } } });
                return Completion(model, $"fatto: {toolResult}", "stop", null);
            }
            if (model == "capo" && toolResult is null && self.ToolsSeen[model].Contains("ask_agent"))
                return Completion(model, content: null, finish: "tool_calls", toolCalls: new[]
                {
                    new { id = "call_1", type = "function", function = new { name = "ask_agent", arguments = """{"agent":"Esperto","question":"dammi un parere"}""" } },
                });
            if (model == "muto") return Completion(model, "", "stop", null); // risposta vuota
            // "prende": in chat prende la richiesta come task (il prompt di chat spiega il marcatore "TASK:"), nel task risponde.
            if (model == "prende")
                return Completion(model, userText.Contains("\"TASK:\"") ? "TASK: lo faccio io" : "risultato del task", "stop", null);
            // "prende-rotto": prende la richiesta come task, poi il provider va in errore (400: il client non riprova).
            if (model == "prende-rotto")
                return userText.Contains("\"TASK:\"") ? Completion(model, "TASK: lo faccio io", "stop", null)
                    : Results.Json(new { error = new { message = "modello non disponibile", type = "invalid_request_error" } }, statusCode: 400);
            return Completion(model, model == "capo" ? $"sintesi: {toolResult}" : reply, "stop", null);
        });
        app.MapGet("/v1/models", () => Results.Json(new { data = new[] { new { id = "modello-b" }, new { id = "modello-a" } } }));
        app.MapGet("/pagina", () => Results.Content("<html><head><script>alert(1)</script></head><body><h1>Listino 2027</h1><p>Il piano Pro costa 42 euro.</p></body></html>", "text/html"));
        app.MapGet("/api/tags", () => Results.Json(new { models = new[] { new { name = "gemma4:e4b-mlx" } } }));
        app.MapPost("/v1/messages", (HttpRequest r) =>
        {
            lock (self!.Requests) self.Requests.Add("anthropic " + r.Headers.Authorization); // SDK Anthropic 13+: la chiave va in Authorization: Bearer
            return Results.Json(new
            {
                id = "msg_1", type = "message", role = "assistant", model = "finto",
                content = new[] { new { type = "text", text = reply } },
                stop_reason = "end_turn", stop_sequence = (string?)null,
                usage = new { input_tokens = 1, output_tokens = 1 },
            });
        });
        await app.StartAsync();
        self = new FakeLlm(app, app.Urls.First());
        return self;
    }

    // Il modello della risposta è quello richiesto, come fanno i provider veri (le Statistiche lo usano).
    internal static IResult Completion(string model, string? content, string finish, object? toolCalls) => Results.Json(new
    {
        id = "chatcmpl-1", @object = "chat.completion", created = 1, model,
        choices = new[] { new { index = 0, message = new { role = "assistant", content, tool_calls = toolCalls }, finish_reason = finish } },
        usage = new { prompt_tokens = 1, completion_tokens = 1, total_tokens = 2 },
    });

    // La stessa risposta come la manda un server OpenAI in streaming: il testo a pezzi di pochi caratteri (così i tag
    // del ragionamento arrivano spezzati), le chiamate agli strumenti, la fine e infine i token usati.
    // Modelli "goccia…": in streaming un pezzo ogni Drip, così una risposta lunga dura abbastanza da poterla fermare.
    public static readonly TimeSpan Drip = TimeSpan.FromMilliseconds(40);

    sealed class StreamedCompletion(string model, string? content, string finish, object? toolCalls, TimeSpan delay = default) : IResult
    {
        public const int ChunkSize = 4;

        public async Task ExecuteAsync(HttpContext http)
        {
            http.Response.ContentType = "text/event-stream";
            async Task Send(object chunk)
            {
                await http.Response.WriteAsync("data: " + JsonSerializer.Serialize(chunk) + "\n\n");
                await http.Response.Body.FlushAsync();
            }
            object Chunk(object delta, string? finishReason) => new
            {
                id = "chatcmpl-1", @object = "chat.completion.chunk", created = 1, model,
                choices = new[] { new { index = 0, delta, finish_reason = finishReason } },
            };
            await Send(Chunk(new { role = "assistant", content = "" }, null));
            for (var i = 0; content is not null && i < content.Length; i += ChunkSize)
            {
                if (delay > TimeSpan.Zero) await Task.Delay(delay, http.RequestAborted);
                await Send(Chunk(new { content = content.Substring(i, Math.Min(ChunkSize, content.Length - i)) }, null));
            }
            if (toolCalls is not null)
            {
                var calls = JsonSerializer.SerializeToNode(toolCalls)!.AsArray();
                for (var i = 0; i < calls.Count; i++) calls[i]!["index"] = i;
                await Send(Chunk(new { tool_calls = calls }, null));
            }
            await Send(Chunk(new { }, finish));
            await Send(new { id = "chatcmpl-1", @object = "chat.completion.chunk", created = 1, model, choices = Array.Empty<object>(),
                usage = new { prompt_tokens = 1, completion_tokens = 1, total_tokens = 2 } });
            await http.Response.WriteAsync("data: [DONE]\n\n");
        }
    }

    public async ValueTask DisposeAsync() { await app.StopAsync(); await app.DisposeAsync(); }
}

public sealed class Phase6ProviderTests
{
    [Fact]
    public void Validation_PerAgent_CatchesMissingKeyAndModel()
    {
        var s = new AgentSettings
        {
            LocalAgents =
            [
                new() { Name = "A", Prompt = "p", Llm = new() { Kind = LlmKinds.Anthropic, Url = "https://api.anthropic.com", DefaultModel = "m" } },
                new() { Name = "B", Prompt = "p", Llm = new() { Kind = LlmKinds.OllamaLocal, Url = "http://localhost:11434" } },
            ],
        };
        var errors = s.Validate(allowStdio: false);
        Assert.Contains(errors, e => e.Contains("\"A\"") && e.Contains("token API"));
        Assert.Contains(errors, e => e.Contains("\"B\"") && e.Contains("modello"));
    }

    // Il tipo scelto non torna mai "Ollama locale" da solo: neppure per un agente disabilitato salvato senza modello.
    [Fact]
    public void ChosenKind_SurvivesReload_EvenWithoutAModel()
    {
        var json = """
            {"LocalAgents":[{"Name":"A","Prompt":"p","Enabled":false,"Llm":{"Kind":"anthropic","Url":"https://api.anthropic.com","ApiKey":"k","DefaultModel":""}},
                            {"Name":"B","Prompt":"p","Llm":{"Kind":"openai","Url":"https://api.openai.com/v1","DefaultModel":"gpt-5-mini"}},
                            {"Name":"C","Prompt":"p"}]}
            """;
        var s = JsonSerializer.Deserialize<AgentSettings>(json)!.Normalize("http://ollama:11434", "default");
        Assert.Equal((LlmKinds.Anthropic, "k", ""), (s.LocalAgents[0].Llm.Kind, s.LocalAgents[0].Llm.ApiKey, s.LocalAgents[0].Llm.DefaultModel));
        Assert.Equal((LlmKinds.OpenAI, "gpt-5-mini"), (s.LocalAgents[1].Llm.Kind, s.LocalAgents[1].Llm.DefaultModel));
        Assert.Equal((LlmKinds.OllamaLocal, "http://ollama:11434", "default"), (s.LocalAgents[2].Llm.Kind, s.LocalAgents[2].Llm.Url, s.LocalAgents[2].Llm.DefaultModel));
    }

    [Fact]
    public void OldSettings_WithSeparateProviders_AreConvertedIntoTheAgents()
    {
        var json = """
            {"LocalAgents":[{"Name":"A","Prompt":"p","Provider":"cloud","Model":"gpt-oss:120b"},{"Name":"B","Prompt":"p"}],
             "Providers":[{"Name":"locale","Kind":"ollama-local","Url":"http://localhost:11434","DefaultModel":"gemma"},
                          {"Name":"cloud","Kind":"ollama-cloud","Url":"https://ollama.com","ApiKey":"k","DefaultModel":"x"}]}
            """;
        var s = JsonSerializer.Deserialize<AgentSettings>(json)!.Normalize("http://localhost:11434", "default");
        Assert.Equal((LlmKinds.OllamaCloud, "k", "gpt-oss:120b"), (s.LocalAgents[0].Llm.Kind, s.LocalAgents[0].Llm.ApiKey, s.LocalAgents[0].Llm.DefaultModel));
        Assert.Equal((LlmKinds.OllamaLocal, "gemma"), (s.LocalAgents[1].Llm.Kind, s.LocalAgents[1].Llm.DefaultModel));
        Assert.DoesNotContain("Providers", JsonSerializer.Serialize(s)); // salvando, il formato vecchio sparisce
    }

    [Theory]
    [InlineData(LlmKinds.OpenAI, "openai Bearer chiave-openai finto")]
    [InlineData(LlmKinds.Anthropic, "anthropic Bearer chiave-anthropic")]
    public async Task ProviderTest_TalksTheRightProtocol_WithTheKey(string kind, string expectedRequest)
    {
        await using var fake = await FakeLlm.StartAsync("ok");
        var key = kind == LlmKinds.OpenAI ? "chiave-openai" : "chiave-anthropic";
        var url = kind == LlmKinds.OpenAI ? fake.Url + "/v1" : fake.Url;
        var result = await LlmClients.TestAsync(new LlmProviderConfig { Kind = kind, Url = url, ApiKey = key, DefaultModel = "finto" }, default);
        Assert.Contains("risponde: ok", result);
        Assert.Equal([expectedRequest], fake.Requests);
    }

    [Theory]
    [InlineData(LlmKinds.OllamaLocal, "", "gemma4:e4b-mlx")]
    [InlineData(LlmKinds.OpenAI, "/v1", "modello-a,modello-b")]
    [InlineData(LlmKinds.Anthropic, "", "modello-a,modello-b")]
    public async Task LoadModels_ReadsTheServerList(string kind, string path, string expected)
    {
        await using var fake = await FakeLlm.StartAsync("ok");
        var models = await LlmClients.ListModelsAsync(new LlmProviderConfig { Kind = kind, Url = fake.Url + path, ApiKey = "k" }, default);
        Assert.Equal(expected, string.Join(",", models));
    }
}

// Agenti che collaborano, esposti via MCP e A2A, con un LLM OpenAI-compatibile finto.
public sealed class Phase6AgentsTests : IAsyncLifetime
{
    TestApp app = null!;
    FakeLlm llm = null!;

    public async Task InitializeAsync()
    {
        llm = await FakeLlm.StartAsync("parere dell'esperto");
        app = new TestApp();
        LlmProviderConfig Llm(string model) => new() { Kind = LlmKinds.OpenAI, Url = llm.Url + "/v1", ApiKey = "k", DefaultModel = model };
        var settings = new AgentSettings
        {
            LocalAgents =
            [
                new() { Name = "Capo", Prompt = "Coordini il lavoro.", Llm = Llm("capo") },
                new() { Name = "Esperto", Prompt = "Dai pareri tecnici.", Protocol = AgentProtocols.Mcp, Llm = Llm("esperto") },
                new() { Name = "Pubblico", Prompt = "Agente esposto via A2A.", Protocol = AgentProtocols.A2A, Llm = Llm("esperto") },
                new() { Name = "Docs", Prompt = "Istruzioni interne segrete.", PublicDescription = "Consulta la documentazione pubblica.", Protocol = AgentProtocols.A2A, Llm = Llm("esperto") },
            ],
        };
        await File.WriteAllTextAsync(Path.Combine(app.Dir, "agentsettings.json"), JsonSerializer.Serialize(settings));
        await app.CreateUserAsync("alice@test.it");
        await app.CreateUserAsync("bob@test.it");
    }

    public async Task DisposeAsync() { app.Dispose(); await llm.DisposeAsync(); }

    async Task<string> TokenAsync(string user)
    {
        using var http = await app.LoginAsync(user);
        var r = await http.PostAsJsonAsync("/api/account/tokens", new NewApiTokenRequest("test"));
        r.EnsureSuccessStatusCode();
        return (await r.Content.ReadFromJsonAsync<ApiTokenDto>())!.Token;
    }

    Task<McpClient> McpAsync(string token)
    {
        var http = app.CreateClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(app.Server.BaseAddress, "mcp"), TransportMode = HttpTransportMode.StreamableHttp,
        }, http, ownsHttpClient: true);
        return McpClient.CreateAsync(transport);
    }

    static string Text(CallToolResult r) => string.Concat(r.Content.OfType<TextContentBlock>().Select(t => t.Text));

    // Il cuore della richiesta: un task affidato a un agente che, per svolgerlo, consulta un altro agente.
    [Fact]
    public async Task Task_IsCoordinatedByOneAgent_ThatAsksAnotherAgent()
    {
        using var alice = await app.LoginAsync("alice@test.it");
        var channel = (await (await alice.PostAsJsonAsync("/api/workspace/channels", new NewChannelRequest("progetto"))).Content.ReadFromJsonAsync<ChannelDto>())!;
        foreach (var a in new[] { "Capo", "Esperto" })
            (await alice.PostAsJsonAsync($"/api/workspace/channels/{channel.Id}/agents", new { name = a })).EnsureSuccessStatusCode();
        var task = (await (await alice.PostAsJsonAsync($"/api/workspace/channels/{channel.Id}/tasks", new NewTaskRequest("analisi", "serve un parere tecnico", "Capo"))).Content.ReadFromJsonAsync<TaskDto>())!;

        TaskDto? done = null;
        for (var i = 0; i < 100 && done is null; i++)
        {
            await Task.Delay(100);
            done = (await alice.GetFromJsonAsync<List<TaskDto>>($"/api/workspace/channels/{channel.Id}/tasks"))!
                .FirstOrDefault(t => t.Id == task.Id && t.Status is WorkStatus.Done or WorkStatus.Failed);
        }
        Assert.NotNull(done);
        Assert.Equal(WorkStatus.Done, done.Status);
        Assert.Contains("sintesi:", done.Result);
        Assert.Contains("parere dell'esperto", done.Result); // il risultato usa la risposta dell'altro agente

        var messages = (await alice.GetFromJsonAsync<List<MessageDto>>($"/api/workspace/channels/{channel.Id}/messages"))!;
        Assert.Contains(messages, m => m.Author == "Capo" && m.Text == "→ chiedo a Esperto: dammi un parere");
        Assert.Contains(messages, m => m.Author == "Esperto" && m.Text == "parere dell'esperto");
        Assert.Contains(llm.Requests, r => r.EndsWith(" esperto")); // Esperto ha usato il suo LLM

        // Statistiche: la delega è un lavoro di Esperto, con il suo modello e i suoi token; Capo conta solo le sue chiamate
        // (3: il piano del workflow del task, che qui non divide il lavoro, poi chiede lo strumento, poi la sintesi),
        // Esperto la sua (1). Il FakeLlm riporta 1 token in e 1 out per chiamata.
        StatsDto? stats = null;
        for (var i = 0; i < 50 && stats?.Agents.Count != 2; i++)
        {
            if (i > 0) await Task.Delay(100); // lo storico si scrive appena finisce il lavoro, dopo lo stato del task
            stats = await alice.GetFromJsonAsync<StatsDto>("/api/workspace/stats?days=1");
        }
        var byAgent = stats!.Agents.ToDictionary(a => a.Agent, a => (a.Runs, a.InputTokens, a.OutputTokens));
        Assert.Equal((1, 3L, 3L), byAgent["Capo"]);
        Assert.Equal((1, 1L, 1L), byAgent["Esperto"]);
        Assert.Equal(new Dictionary<string, long> { ["capo"] = 6, ["esperto"] = 2 },
            stats.Models.ToDictionary(m => m.Model, m => m.InputTokens + m.OutputTokens));
    }

    [Fact]
    public async Task WithoutAToken_McpAnswers401()
    {
        using var http = app.CreateClient();
        var r = await http.PostAsJsonAsync("/mcp", new { jsonrpc = "2.0", id = 1, method = "tools/list" });
        Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
    }

    [Fact]
    public async Task ApiToken_DoesNotOpenTheRestOfTheApi()
    {
        using var http = app.Bearer(await TokenAsync("alice@test.it"));
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("/api/workspace/channels")).StatusCode);
    }

    [Fact]
    public async Task McpTools_RespectChannelVisibility()
    {
        using (var alice = await app.LoginAsync("alice@test.it"))
            (await alice.PostAsJsonAsync("/api/workspace/channels", new NewChannelRequest("segreto", true))).EnsureSuccessStatusCode();

        await using var bob = await McpAsync(await TokenAsync("bob@test.it"));
        var tools = (await bob.ListToolsAsync()).Select(t => t.Name).ToHashSet();
        Assert.Superset(new HashSet<string> { "list_channels", "read_messages", "send_message", "list_tasks", "create_task", "set_task_status", "list_agents", "ask_agent" }, tools);
        Assert.DoesNotContain("segreto", Text(await bob.CallToolAsync("list_channels")));
        var write = await bob.CallToolAsync("send_message", new Dictionary<string, object?> { ["channel"] = "segreto", ["text"] = "intrusione" });
        Assert.True(write.IsError);
    }

    [Fact]
    public async Task OnlyMcpAgents_AreReachableFromMcp()
    {
        await using var mcp = await McpAsync(await TokenAsync("alice@test.it"));
        using (var alice = await app.LoginAsync("alice@test.it"))
        {
            var lavoro = (await (await alice.PostAsJsonAsync("/api/workspace/channels", new NewChannelRequest("lavoro"))).Content.ReadFromJsonAsync<ChannelDto>())!;
            (await alice.PostAsJsonAsync($"/api/workspace/channels/{lavoro.Id}/agents", new { name = "Esperto" })).EnsureSuccessStatusCode();
        }

        var listed = Text(await mcp.CallToolAsync("list_agents"));
        Assert.Contains("Esperto", listed);
        Assert.DoesNotContain("Capo", listed); // interno
        Assert.DoesNotContain("Pubblico", listed); // solo A2A

        var internalAgent = await mcp.CallToolAsync("ask_agent", new Dictionary<string, object?> { ["agent"] = "Capo", ["channel"] = "lavoro", ["question"] = "x" });
        Assert.True(internalAgent.IsError);

        var answer = await mcp.CallToolAsync("ask_agent", new Dictionary<string, object?>
            { ["agent"] = "Esperto", ["channel"] = "lavoro", ["question"] = "come va?", ["timeout_seconds"] = 30 });
        Assert.NotEqual(true, answer.IsError); // IsError è null quando il tool riesce
        Assert.Equal("parere dell'esperto", Text(answer));
    }

    // ask_agent via MCP: vale come risposta solo il messaggio dell'agente nel thread della domanda. Un altro messaggio dello stesso
    // agente nel canale (un altro task, una risposta in coda) mentre si aspetta non viene restituito al client.
    [Fact]
    public async Task McpAskAgent_TakesOnlyTheReplyInTheQuestionsThread()
    {
        app.Services.GetRequiredService<AgentSettingsStore>().Update(s => { s.FindLocal("Esperto")!.Llm.DefaultModel = "lento"; return true; });
        await using var mcp = await McpAsync(await TokenAsync("alice@test.it"));
        using var alice = await app.LoginAsync("alice@test.it");
        var lavoro = (await (await alice.PostAsJsonAsync("/api/workspace/channels", new NewChannelRequest("lavoro"))).Content.ReadFromJsonAsync<ChannelDto>())!;
        (await alice.PostAsJsonAsync($"/api/workspace/channels/{lavoro.Id}/agents", new { name = "Esperto" })).EnsureSuccessStatusCode();
        var ws = app.Services.GetRequiredService<WorkspaceStore>();

        var asking = mcp.CallToolAsync("ask_agent", new Dictionary<string, object?>
            { ["agent"] = "Esperto", ["channel"] = "lavoro", ["question"] = "come va?", ["timeout_seconds"] = 30 }).AsTask();
        MessageDto? question = null;
        for (var i = 0; i < 100 && question is null; i++, await Task.Delay(20))
            question = (await ws.LatestMessagesAsync(lavoro.Id, 10)).FirstOrDefault(m => m.Text == "@Esperto come va?");
        Assert.NotNull(question);
        await ws.PostAsync(lavoro.Id, "Esperto", AuthorKind.Agent, "aggiornamento su un altro task", WorkspaceStore.NoMentions); // l'LLM "lento" ci mette 1,5 s

        var answer = await asking;
        Assert.NotEqual(true, answer.IsError);
        Assert.Equal("parere dell'esperto", Text(answer));
        var messages = await ws.LatestMessagesAsync(lavoro.Id, 10);
        Assert.Equal(question!.Id, messages.Single(m => m.Text == "parere dell'esperto").ParentId); // la risposta è nel thread della domanda
    }

    // ask_agent via MCP verso un agente che prende la domanda come task: la conferma "lo prendo io" non è la risposta,
    // il client riceve il risultato del task.
    [Fact]
    public async Task McpAskAgent_WhenTheAgentTakesATask_ReturnsTheTaskResult()
    {
        app.Services.GetRequiredService<AgentSettingsStore>().Update(s => { s.FindLocal("Esperto")!.Llm.DefaultModel = "prende"; return true; });
        await using var mcp = await McpAsync(await TokenAsync("alice@test.it"));
        using var alice = await app.LoginAsync("alice@test.it");
        var lavoro = (await (await alice.PostAsJsonAsync("/api/workspace/channels", new NewChannelRequest("lavoro"))).Content.ReadFromJsonAsync<ChannelDto>())!;
        (await alice.PostAsJsonAsync($"/api/workspace/channels/{lavoro.Id}/agents", new { name = "Esperto" })).EnsureSuccessStatusCode();

        var answer = await mcp.CallToolAsync("ask_agent", new Dictionary<string, object?>
            { ["agent"] = "Esperto", ["channel"] = "lavoro", ["question"] = "scrivi un'analisi", ["timeout_seconds"] = 60 });

        Assert.NotEqual(true, answer.IsError);
        Assert.Equal("risultato del task", Text(answer));
        var ws = app.Services.GetRequiredService<WorkspaceStore>();
        var task = Assert.Single(await ws.GetTasksAsync(lavoro.Id, "alice@test.it"));
        Assert.Equal((WorkStatus.Done, "risultato del task"), (task.Status, task.Result));
        Assert.Contains(await ws.LatestMessagesAsync(lavoro.Id, 10), m => m.ParentId == task.MessageId && m.Text.StartsWith(T("agent.takesTask", task.Id)));
    }

    // Il task preso dall'agente fallisce per un errore del provider: il client riceve la causa vera, non «mi serve una decisione».
    [Fact]
    public async Task McpAskAgent_WhenTheTaskFails_ReportsTheRealCause()
    {
        app.Services.GetRequiredService<AgentSettingsStore>().Update(s => { s.FindLocal("Esperto")!.Llm.DefaultModel = "prende-rotto"; return true; });
        await using var mcp = await McpAsync(await TokenAsync("alice@test.it"));
        using var alice = await app.LoginAsync("alice@test.it");
        var lavoro = (await (await alice.PostAsJsonAsync("/api/workspace/channels", new NewChannelRequest("lavoro"))).Content.ReadFromJsonAsync<ChannelDto>())!;
        (await alice.PostAsJsonAsync($"/api/workspace/channels/{lavoro.Id}/agents", new { name = "Esperto" })).EnsureSuccessStatusCode();

        var answer = await mcp.CallToolAsync("ask_agent", new Dictionary<string, object?>
            { ["agent"] = "Esperto", ["channel"] = "lavoro", ["question"] = "scrivi un'analisi", ["timeout_seconds"] = 60 });

        Assert.True(answer.IsError);
        var task = Assert.Single(await app.Services.GetRequiredService<WorkspaceStore>().GetTasksAsync(lavoro.Id, "alice@test.it"));
        Assert.Equal(WorkStatus.Failed, task.Status);
        Assert.Contains("modello non disponibile", task.Result);
        Assert.Contains(T("agent.taskFailed", task.Id, task.Title, task.Result!), Text(answer));
        Assert.DoesNotContain("decisione", Text(answer));
    }

    // Coda degli agenti piena: ask_agent dà errore e nel thread della domanda resta la spiegazione, come per una @menzione.
    [Fact]
    public async Task McpAskAgent_WithAFullQueue_FailsAndExplainsItInTheThread()
    {
        using (var alice = await app.LoginAsync("alice@test.it"))
        {
            var lavoro = (await (await alice.PostAsJsonAsync("/api/workspace/channels", new NewChannelRequest("lavoro"))).Content.ReadFromJsonAsync<ChannelDto>())!;
            (await alice.PostAsJsonAsync($"/api/workspace/channels/{lavoro.Id}/agents", new { name = "Esperto" })).EnsureSuccessStatusCode();
        }
        var full = new AgentQueue(NullLogger<AgentQueue>.Instance);
        for (var i = 0; i < AgentQueue.Capacity; i++) full.Enqueue(new(0, "x", null, 0));
        var sp = app.Services;
        var user = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
            [new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Name, "alice@test.it")], "test"));
        var tools = new AgentWebMcpTools(sp.GetRequiredService<WorkspaceStore>(), sp.GetRequiredService<WorkspaceBus>(), full,
            sp.GetRequiredService<AgentSettingsStore>(), new HttpContextAccessor { HttpContext = new DefaultHttpContext { User = user } },
            sp.GetRequiredService<AuditTeam>());

        var error = await Assert.ThrowsAsync<ModelContextProtocol.McpException>(() => tools.AskAgent("Esperto", "lavoro", "come va?", 5));

        Assert.Equal(T("sys.agentQueueFull", "Esperto"), error.Message);
        var ws = sp.GetRequiredService<WorkspaceStore>();
        var channel = (await ws.GetChannelsAsync("alice@test.it")).Single(c => c.Name == "lavoro");
        var messages = await ws.LatestMessagesAsync(channel.Id, 10);
        var question = messages.Single(m => m.Text == "@Esperto come va?");
        Assert.Contains(messages, m => m.Kind == AuthorKind.System && m.ParentId == question.Id && m.Text == T("sys.agentQueueFull", "Esperto"));
    }

    // Da un client MCP: canale nuovo, agente nuovo con l'LLM di uno esistente, aggiunto al canale e subito interrogabile.
    [Fact]
    public async Task Mcp_CreatesChannelAndAgent_OnlyAnAdminCreatesAgents()
    {
        await app.CreateUserAsync("root@test.it", admin: true);
        await using var root = await McpAsync(await TokenAsync("root@test.it"));
        var channel = await root.CallToolAsync("create_channel", new Dictionary<string, object?> { ["name"] = "Ricerca Hermes" });
        Assert.NotEqual(true, channel.IsError);
        Assert.Contains("ricerca-hermes", Text(channel));

        var created = await root.CallToolAsync("create_agent", new Dictionary<string, object?>
            { ["name"] = "hermes", ["purpose"] = "Fai ricerche.", ["like"] = "Esperto", ["model"] = "altro", ["protocol"] = "mcp", ["channel"] = "ricerca-hermes" });
        Assert.NotEqual(true, created.IsError);
        var agent = app.Services.GetRequiredService<AgentSettingsStore>().Get().FindLocal("hermes")!;
        Assert.Equal((LlmKinds.OpenAI, llm.Url + "/v1", "k", "altro"), (agent.Llm.Kind, agent.Llm.Url, agent.Llm.ApiKey, agent.Llm.DefaultModel));

        var answer = await root.CallToolAsync("ask_agent", new Dictionary<string, object?>
            { ["agent"] = "hermes", ["channel"] = "ricerca-hermes", ["question"] = "ciao", ["timeout_seconds"] = 30 });
        Assert.Equal("parere dell'esperto", Text(answer));

        await using var bob = await McpAsync(await TokenAsync("bob@test.it"));
        var refused = await bob.CallToolAsync("create_agent", new Dictionary<string, object?> { ["name"] = "intruso", ["purpose"] = "x" });
        Assert.True(refused.IsError);
        Assert.Null(app.Services.GetRequiredService<AgentSettingsStore>().Get().FindLocal("intruso"));
        var notHis = await bob.CallToolAsync("add_agent_to_channel", new Dictionary<string, object?> { ["agent"] = "Capo", ["channel"] = "ricerca-hermes" });
        Assert.True(notHis.IsError); // il canale è di root
    }

    // Documenti via MCP: caricare, elencare, cercare, eliminare; chi non vede il canale non li tocca.
    [Fact]
    public async Task Mcp_Documents_UploadListSearchDelete()
    {
        app.Services.GetRequiredService<MemoryStore>().UseEmbedder(new FakeEmbedder());
        await using var alice = await McpAsync(await TokenAsync("alice@test.it"));
        Assert.NotEqual(true, (await alice.CallToolAsync("create_channel", new Dictionary<string, object?> { ["name"] = "docs", ["private"] = true })).IsError);
        var up = await alice.CallToolAsync("upload_document", new Dictionary<string, object?>
            { ["channel"] = "docs", ["title"] = "manuale.md", ["text"] = "Il deploy si fa con docker compose.\n\nLe chiavi stanno nel volume /data." });
        Assert.NotEqual(true, up.IsError);

        var listed = Text(await alice.CallToolAsync("list_documents", new Dictionary<string, object?> { ["channel"] = "docs" }));
        Assert.Contains("manuale.md", listed);
        var found = Text(await alice.CallToolAsync("search_documents", new Dictionary<string, object?> { ["channel"] = "docs", ["query"] = "deploy docker" }));
        Assert.Contains("docker compose", found);

        await using var bob = await McpAsync(await TokenAsync("bob@test.it"));
        Assert.True((await bob.CallToolAsync("search_documents", new Dictionary<string, object?> { ["channel"] = "docs", ["query"] = "deploy" })).IsError); // canale privato di alice

        Assert.NotEqual(true, (await alice.CallToolAsync("delete_document", new Dictionary<string, object?> { ["channel"] = "docs", ["document"] = "manuale.md" })).IsError);
        Assert.DoesNotContain("manuale.md", Text(await alice.CallToolAsync("list_documents", new Dictionary<string, object?> { ["channel"] = "docs" })));
    }

    [Fact]
    public async Task Mcp_Members_AddAndRemove_WithChannelRules()
    {
        await using var alice = await McpAsync(await TokenAsync("alice@test.it"));
        await using var bob = await McpAsync(await TokenAsync("bob@test.it"));
        Assert.NotEqual(true, (await alice.CallToolAsync("create_channel", new Dictionary<string, object?> { ["name"] = "riservato", ["private"] = true })).IsError);
        Assert.True((await bob.CallToolAsync("read_messages", new Dictionary<string, object?> { ["channel"] = "riservato" })).IsError);

        Assert.NotEqual(true, (await alice.CallToolAsync("add_member", new Dictionary<string, object?> { ["channel"] = "riservato", ["user"] = "bob@test.it" })).IsError);
        Assert.NotEqual(true, (await bob.CallToolAsync("read_messages", new Dictionary<string, object?> { ["channel"] = "riservato" })).IsError);
        Assert.True((await bob.CallToolAsync("remove_member", new Dictionary<string, object?> { ["channel"] = "riservato", ["user"] = "alice@test.it" })).IsError); // il creatore resta

        Assert.NotEqual(true, (await alice.CallToolAsync("remove_member", new Dictionary<string, object?> { ["channel"] = "riservato", ["user"] = "bob@test.it" })).IsError);
        Assert.True((await bob.CallToolAsync("read_messages", new Dictionary<string, object?> { ["channel"] = "riservato" })).IsError);
    }

    [Fact]
    public async Task Mcp_UpdateAgent_AndA2APeers_AreAdminOnly()
    {
        await app.CreateUserAsync("root@test.it", admin: true);
        await using var root = await McpAsync(await TokenAsync("root@test.it"));
        await using var bob = await McpAsync(await TokenAsync("bob@test.it"));
        var store = app.Services.GetRequiredService<AgentSettingsStore>();

        Assert.True((await bob.CallToolAsync("update_agent", new Dictionary<string, object?> { ["name"] = "Capo", ["enabled"] = false })).IsError);
        var updated = await root.CallToolAsync("update_agent", new Dictionary<string, object?> { ["name"] = "Capo", ["model"] = "nuovo", ["protocol"] = "mcp", ["purpose"] = "Coordini meglio." });
        Assert.NotEqual(true, updated.IsError);
        var capo = store.Get().LocalAgents.Single(a => a.Name == "Capo");
        Assert.Equal(("nuovo", AgentProtocols.Mcp, "Coordini meglio.", "k"), (capo.Llm.DefaultModel, capo.Protocol, capo.Prompt, capo.Llm.ApiKey));

        Assert.True((await bob.CallToolAsync("add_a2a_agent", new Dictionary<string, object?> { ["name"] = "hermes", ["url"] = "http://127.0.0.1:1" })).IsError);
        var bad = await root.CallToolAsync("add_a2a_agent", new Dictionary<string, object?> { ["name"] = "hermes", ["url"] = "http://127.0.0.1:1" });
        Assert.True(bad.IsError); // Agent Card irraggiungibile: non si salva
        Assert.Empty(store.Get().A2AAgents);
        Assert.True((await root.CallToolAsync("remove_a2a_agent", new Dictionary<string, object?> { ["name"] = "hermes" })).IsError);
    }

    [Fact]
    public async Task RevokedToken_StopsWorkingImmediately()
    {
        var token = await TokenAsync("alice@test.it");
        await using (var mcp = await McpAsync(token)) await mcp.CallToolAsync("list_channels");
        using (var alice = await app.LoginAsync("alice@test.it"))
        {
            var sessions = await alice.GetFromJsonAsync<List<SessionDto>>("/api/account/sessions");
            (await alice.PostAsync($"/api/account/sessions/{sessions!.Single(s => s.Kind == "token").Id}/revoke", null)).EnsureSuccessStatusCode();
        }
        using var http = app.Bearer(token);
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.PostAsJsonAsync("/mcp", new { jsonrpc = "2.0", id = 1, method = "tools/list" })).StatusCode);
    }

    // Un canale privato di `owner` con l'agente dentro: è la via che autorizza le chiamate A2A.
    async Task ChannelWithAgentAsync(string owner, string agent)
    {
        using var http = await app.LoginAsync(owner);
        var channel = (await (await http.PostAsJsonAsync("/api/workspace/channels", new NewChannelRequest($"a2a-{Guid.NewGuid():N}", IsPrivate: true))).Content.ReadFromJsonAsync<ChannelDto>())!;
        (await http.PostAsJsonAsync($"/api/workspace/channels/{channel.Id}/agents", new { name = agent })).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task A2AAgent_PublishesItsCard_AndAnswersWithAToken()
    {
        using var anon = app.CreateClient();
        Assert.Equal(HttpStatusCode.NotFound, (await anon.GetAsync("/a2a/Capo/.well-known/agent-card.json")).StatusCode); // interno: non esiste per A2A
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.PostAsJsonAsync("/a2a/Pubblico", new { jsonrpc = "2.0", id = 1, method = "SendMessage" })).StatusCode);

        // La card è pubblica (scoperta) ma non pubblica il prompt.
        static async Task<AgentCard> CardAsync(HttpClient http, string agent) =>
            JsonSerializer.Deserialize<AgentCard>(await http.GetStringAsync($"/a2a/{agent}/.well-known/agent-card.json"), A2AJsonUtilities.DefaultOptions)!;
        var pubblico = await CardAsync(anon, "Pubblico");
        Assert.False(string.IsNullOrWhiteSpace(pubblico.Description));
        Assert.DoesNotContain("Agente esposto via A2A", pubblico.Description); // mai il prompt
        Assert.DoesNotContain("Agente esposto via A2A", await anon.GetStringAsync("/a2a/Pubblico/.well-known/agent-card.json"));
        var docs = await CardAsync(anon, "Docs");
        Assert.Equal("Consulta la documentazione pubblica.", docs.Description); // descrizione pubblica scelta
        Assert.Equal(docs.Description, Assert.Single(docs.Skills).Description);
        Assert.DoesNotContain("Istruzioni interne segrete", await anon.GetStringAsync("/a2a/Docs/.well-known/agent-card.json"));

        await ChannelWithAgentAsync("alice@test.it", "Pubblico");
        var http = app.Bearer(await TokenAsync("alice@test.it"));
        var card = await new A2ACardResolver(new Uri(app.Server.BaseAddress, "a2a/Pubblico/"), http).GetAgentCardAsync();
        Assert.Equal("Pubblico", card.Name);
        var client = A2AClientFactory.Create(card, http);
        Assert.Equal("parere dell'esperto", await AgentConnections.AskA2AAsync(client, "ciao"));
        Assert.Contains(card.SupportedInterfaces, i => i.ProtocolBinding == "HTTP+JSON" && i.Url.EndsWith("/a2a/Pubblico/rest"));
    }

    [Fact]
    public async Task A2AAgent_AnswersOnTheHttpJsonBinding_Too()
    {
        using var anon = app.CreateClient();
        var body = new { message = new { messageId = Guid.NewGuid().ToString(), role = "ROLE_USER", parts = new[] { new { text = "ciao" } } } };
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.PostAsJsonAsync("/a2a/Pubblico/rest/message:send", body)).StatusCode);

        await ChannelWithAgentAsync("alice@test.it", "Pubblico");
        var http = app.Bearer(await TokenAsync("alice@test.it"));
        http.DefaultRequestHeaders.Add("A2A-Version", "1.0");
        var r = await http.PostAsJsonAsync("/a2a/Pubblico/rest/message:send", body);
        var json = await r.Content.ReadAsStringAsync();
        Assert.True(r.IsSuccessStatusCode, json);
        Assert.Contains("parere dell'esperto", json);
    }

    // Token valido ma nessun canale in comune con l'agente: 403, non l'esecuzione dell'agente.
    [Fact]
    public async Task A2AAgent_WithATokenButNoSharedChannel_IsForbidden()
    {
        using var bob = app.Bearer(await TokenAsync("bob@test.it"));
        Assert.Equal(HttpStatusCode.Forbidden, (await bob.PostAsJsonAsync("/a2a/Pubblico", new { jsonrpc = "2.0", id = 1, method = "SendMessage" })).StatusCode);
        bob.DefaultRequestHeaders.Add("A2A-Version", "1.0");
        var body = new { message = new { messageId = Guid.NewGuid().ToString(), role = "ROLE_USER", parts = new[] { new { text = "ciao" } } } };
        Assert.Equal(HttpStatusCode.Forbidden, (await bob.PostAsJsonAsync("/a2a/Pubblico/rest/message:send", body)).StatusCode);
    }

    // Un canale privato che non vedi non rivela chi lo abita: l'accesso si controlla prima degli agenti.
    [Fact]
    public async Task Mcp_AskAgentInAPrivateChannel_DoesNotRevealItsAgents()
    {
        int withAgent, withoutAgent;
        using (var alice = await app.LoginAsync("alice@test.it"))
        {
            async Task<int> PrivateChannelAsync(string? agent)
            {
                var c = (await (await alice.PostAsJsonAsync("/api/workspace/channels", new NewChannelRequest($"priv-{Guid.NewGuid():N}", IsPrivate: true))).Content.ReadFromJsonAsync<ChannelDto>())!;
                if (agent is not null) (await alice.PostAsJsonAsync($"/api/workspace/channels/{c.Id}/agents", new { name = agent })).EnsureSuccessStatusCode();
                return c.Id;
            }
            withAgent = await PrivateChannelAsync("Esperto");
            withoutAgent = await PrivateChannelAsync(null);
        }

        await using var bob = await McpAsync(await TokenAsync("bob@test.it"));
        // Stessa risposta nei due casi: non si distingue se l'agente è nel canale.
        var inChannel = await bob.CallToolAsync("ask_agent", new Dictionary<string, object?> { ["agent"] = "Esperto", ["channel"] = withAgent.ToString(), ["question"] = "x" });
        var notInChannel = await bob.CallToolAsync("ask_agent", new Dictionary<string, object?> { ["agent"] = "Esperto", ["channel"] = withoutAgent.ToString(), ["question"] = "x" });
        Assert.True(inChannel.IsError);
        Assert.True(notInChannel.IsError);
        Assert.Contains(AgentWeb.Shared.Lang.T("nf.channel", withAgent), Text(inChannel));
        Assert.Contains(AgentWeb.Shared.Lang.T("nf.channel", withoutAgent), Text(notInChannel));
        Assert.DoesNotContain("Esperto", Text(inChannel) + Text(notInChannel)); // non si rivela chi è nel canale
    }

    // Un task in un canale privato che non vedi: 404, non "assignee non nel canale" (che direbbe chi c'è dentro).
    [Fact]
    public async Task CreateTaskInAPrivateChannel_DoesNotRevealItsAgents()
    {
        int withAgent, withoutAgent;
        using (var alice = await app.LoginAsync("alice@test.it"))
        {
            async Task<int> PrivateChannelAsync(string? agent)
            {
                var c = (await (await alice.PostAsJsonAsync("/api/workspace/channels", new NewChannelRequest($"priv-{Guid.NewGuid():N}", IsPrivate: true))).Content.ReadFromJsonAsync<ChannelDto>())!;
                if (agent is not null) (await alice.PostAsJsonAsync($"/api/workspace/channels/{c.Id}/agents", new { name = agent })).EnsureSuccessStatusCode();
                return c.Id;
            }
            withAgent = await PrivateChannelAsync("Esperto");
            withoutAgent = await PrivateChannelAsync(null);
        }
        using var bob = await app.LoginAsync("bob@test.it");
        foreach (var id in new[] { withAgent, withoutAgent })
            Assert.Equal(HttpStatusCode.NotFound, (await bob.PostAsJsonAsync($"/api/workspace/channels/{id}/tasks", new NewTaskRequest("t", "d", "Esperto"))).StatusCode);

    }
}

// Contro un Ollama vero: AGENTWEB_TEST_OLLAMA=http://localhost:11434 AGENTWEB_TEST_OLLAMA_MODEL=gemma4:e4b-mlx
public sealed class OllamaFactAttribute : FactAttribute
{
    public OllamaFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("AGENTWEB_TEST_OLLAMA") is null) Skip = "Imposta AGENTWEB_TEST_OLLAMA per provare un Ollama vero.";
    }
}

public sealed class Phase6RealOllamaTests
{
    static LlmProviderConfig Config => new()
    {
        Kind = LlmKinds.OllamaLocal, Url = Environment.GetEnvironmentVariable("AGENTWEB_TEST_OLLAMA")!,
        DefaultModel = Environment.GetEnvironmentVariable("AGENTWEB_TEST_OLLAMA_MODEL") ?? "gemma4:e4b-mlx",
    };

    [OllamaFact]
    public async Task LocalOllama_ListsModels_AndAnswers()
    {
        Assert.Contains(Config.DefaultModel, await LlmClients.ListModelsAsync(Config, default));
        var result = await LlmClients.TestAsync(Config, default);
        Assert.Contains("risponde:", result);
        Assert.DoesNotContain("(vuoto)", result);
    }
}

// Collaborazione con un modello vero (lento: minuti). Stesso gate di Phase6RealOllamaTests.
public sealed class Phase6RealOllamaCollaborationTests
{
    [OllamaFact]
    public async Task RealModel_DelegatesToAnotherAgent()
    {
        var llm = new LlmProviderConfig
        {
            Kind = LlmKinds.OllamaLocal, Url = Environment.GetEnvironmentVariable("AGENTWEB_TEST_OLLAMA")!,
            DefaultModel = Environment.GetEnvironmentVariable("AGENTWEB_TEST_OLLAMA_MODEL") ?? "gemma4:e4b-mlx",
        };
        using var app = new TestApp();
        var settings = new AgentSettings
        {
            LocalAgents =
            [
                new() { Name = "Capo", Prompt = "Coordini i task. Prima di rispondere chiedi SEMPRE un parere all'agente Esperto con lo strumento ask_agent, poi riassumi in una frase. Rispondi in italiano.", Llm = llm },
                new() { Name = "Esperto", Prompt = "Sei un esperto di database. Rispondi in italiano, massimo 40 parole.", Llm = llm },
            ],
        };
        await File.WriteAllTextAsync(Path.Combine(app.Dir, "agentsettings.json"), JsonSerializer.Serialize(settings));
        await app.CreateUserAsync("alice@test.it");
        using var alice = await app.LoginAsync("alice@test.it");
        var channel = (await (await alice.PostAsJsonAsync("/api/workspace/channels", new NewChannelRequest("reale"))).Content.ReadFromJsonAsync<ChannelDto>())!;
        foreach (var a in new[] { "Capo", "Esperto" }) await alice.PostAsJsonAsync($"/api/workspace/channels/{channel.Id}/agents", new { name = a });
        await alice.PostAsJsonAsync($"/api/workspace/channels/{channel.Id}/tasks", new NewTaskRequest("Postgres o SQLite per AgentWeb?", "", "Capo"));

        TaskDto? done = null;
        for (var i = 0; i < 300 && done is null; i++)
        {
            await Task.Delay(1000);
            done = (await alice.GetFromJsonAsync<List<TaskDto>>($"/api/workspace/channels/{channel.Id}/tasks"))!.FirstOrDefault(t => t.Status is WorkStatus.Done or WorkStatus.Failed);
        }
        var messages = (await alice.GetFromJsonAsync<List<MessageDto>>($"/api/workspace/channels/{channel.Id}/messages"))!;
        var log = string.Join("\n", messages.Select(m => $"[{m.Author}] {m.Text}"));
        Assert.True(done?.Status == WorkStatus.Done, log);
        Assert.Contains(messages, m => m.Author == "Capo" && m.Text.StartsWith("→ chiedo a Esperto"));
        Assert.Contains(messages, m => m.Author == "Esperto");
    }
}

// Ollama irraggiungibile dal server: errore in pochi secondi, con la spiegazione (localhost è il server, non il computer di chi configura).
public sealed class LlmConnectionErrorTests
{
    [Fact]
    public async Task LocalhostRefused_ExplainsItIsTheServer_AndPointsToTheDaemon()
    {
        using var app = new TestApp();
        var store = app.Services.GetRequiredService<AgentSettingsStore>();
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.ListModelsAsync(new() { Kind = LlmKinds.OllamaLocal, Url = "http://localhost:1" }));
        Assert.Contains("non il tuo computer", e.Message);
        Assert.Contains("agentweb daemon", e.Message);
    }

    [Fact]
    public async Task UnreachableHost_FailsFast_InsteadOfLookingLikeItIsLoading()
    {
        using var app = new TestApp();
        var store = app.Services.GetRequiredService<AgentSettingsStore>();
        var clock = Stopwatch.StartNew();
        var e = await Assert.ThrowsAnyAsync<Exception>(() =>
            store.ListModelsAsync(new() { Kind = LlmKinds.OllamaRemote, Url = "http://10.255.255.1:11434" })); // nessuno risponde
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(25), $"{clock.Elapsed.TotalSeconds:F0} s"); // prima 30-40 s; il margine regge i test in parallelo
        Assert.Contains("10.255.255.1", e.Message);
    }
}

public sealed class A2ASettingsTests
{
    [Fact]
    public async Task A2AAgent_IsSaved_AndReadBack()
    {
        using var app = new TestApp();
        await app.CreateUserAsync("admin@test.it", admin: true);
        using var admin = await app.LoginAsync("admin@test.it");
        var view = (await admin.GetFromJsonAsync<AgentSettingsView>("/api/settings"))!;
        view.Settings.A2AAgents.Add(new() { Name = "hermes", Url = "https://hermes.example.com" });
        var r = await admin.PutAsJsonAsync("/api/settings", view.Settings);
        Assert.True(r.IsSuccessStatusCode, await r.Content.ReadAsStringAsync());
        var again = (await admin.GetFromJsonAsync<AgentSettingsView>("/api/settings"))!;
        Assert.Contains(again.Settings.A2AAgents, a => a.Name == "hermes" && a.Url == "https://hermes.example.com");
    }
}
