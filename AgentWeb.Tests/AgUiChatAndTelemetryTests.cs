using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Text;
using System.Text.Json;
using AgentWeb.Shared.Agents;
using AgentWeb.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace AgentWeb.Tests;

// Raccoglie gli span e le misure dei test: listener globali di processo, quindi ogni test filtra per un nome o un id suo.
sealed class TelemetryCapture : IDisposable
{
    readonly ActivityListener activities;
    readonly MeterListener meters = new();
    public ConcurrentQueue<Activity> Spans { get; } = new();
    public ConcurrentQueue<(string Instrument, long Value, Dictionary<string, object?> Tags)> Measurements { get; } = new();

    public TelemetryCapture(params string[] sources)
    {
        activities = new ActivityListener
        {
            ShouldListenTo = s => sources.Contains(s.Name),
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = Spans.Enqueue,
        };
        ActivitySource.AddActivityListener(activities);

        meters.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == AgentActivity.Name) listener.EnableMeasurementEvents(instrument);
        };
        meters.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            var d = new Dictionary<string, object?>();
            foreach (var t in tags) d[t.Key] = t.Value;
            Measurements.Enqueue((instrument.Name, value, d));
        });
        meters.Start();
    }

    // Uno span si chiude appena finisce il lavoro, ma la risposta HTTP può arrivare un attimo prima: si aspetta un po'.
    public async Task<Activity> WaitForAsync(Func<Activity, bool> match)
    {
        for (var i = 0; i < 50; i++)
        {
            if (Spans.FirstOrDefault(match) is { } a) return a;
            await Task.Delay(100);
        }
        throw new Xunit.Sdk.XunitException("Span atteso non trovato. Span visti: " + string.Join(", ", Spans.Select(s => s.DisplayName)));
    }

    public void Dispose() { activities.Dispose(); meters.Dispose(); }
}

// Endpoint AG-UI /api/chat (il dibattito) dal capo alla coda: autenticazione, sequenza degli eventi in streaming,
// ragionamento del modello che non esce dal server, span agui.run con sotto gli span del modello.
// Finto Ollama che risponde in streaming NDJSON: prima il "thinking", poi il testo in due pezzi.
public sealed class AgUiChatEndpointTests : IAsyncLifetime
{
    TestApp app = null!;
    WebApplication ollama = null!;

    public async Task InitializeAsync()
    {
        var b = WebApplication.CreateSlimBuilder();
        b.WebHost.UseUrls("http://127.0.0.1:0");
        ollama = b.Build();
        ollama.MapPost("/api/chat", async (HttpContext http) =>
        {
            http.Response.ContentType = "application/x-ndjson";
            string Line(string content, string? thinking, bool done) => JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["model"] = "relatore", ["created_at"] = "2026-12-17T00:00:00Z", ["done"] = done,
                ["message"] = new Dictionary<string, object?> { ["role"] = "assistant", ["content"] = content, ["thinking"] = thinking },
                ["done_reason"] = done ? "stop" : null,
            }) + "\n";
            await http.Response.WriteAsync(Line("", "RAGIONAMENTO RISERVATO", false));
            await http.Response.WriteAsync(Line("Risposta ", null, false));
            await http.Response.WriteAsync(Line("in streaming", null, false));
            await http.Response.WriteAsync(Line("", null, true));
        });
        await ollama.StartAsync();

        app = new TestApp(new() { ["Chat:RateLimitPerMinute"] = "10000" });
        var settings = new AgentSettings
        {
            LocalAgents = [new() { Name = "Relatore", Prompt = "Rispondi.", Llm = new() { Kind = LlmKinds.OllamaRemote, Url = ollama.Urls.First(), DefaultModel = "relatore" } }],
        };
        await File.WriteAllTextAsync(Path.Combine(app.Dir, "agentsettings.json"), JsonSerializer.Serialize(settings));
        await app.CreateUserAsync("bruno@test.it");
    }

    public async Task DisposeAsync() { app.Dispose(); await ollama.StopAsync(); await ollama.DisposeAsync(); }

    static StringContent Input(string threadId, string runId) => new($$$"""
        {"threadId":"{{{threadId}}}","runId":"{{{runId}}}","state":{},"messages":[{"id":"m1","role":"user","content":"ciao"}],"tools":[],"context":[],"forwardedProps":{}}
        """, Encoding.UTF8, "application/json");

    // Eventi SSE ("data: {json}") nell'ordine in cui sono arrivati.
    static List<JsonElement> Events(string sse) => sse.Split('\n')
        .Where(l => l.StartsWith("data:", StringComparison.Ordinal))
        .Select(l => JsonDocument.Parse(l["data:".Length..].Trim()).RootElement.Clone())
        .ToList();

    static string Type(JsonElement e) => e.GetProperty("type").GetString()!;

    [Fact]
    public async Task Chat_WithoutLogin_Is401()
    {
        using var anonymous = app.CreateClient();
        using var r = await anonymous.PostAsync("/api/chat", Input("t0", "r0"));
        Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
    }

    [Fact]
    public async Task Chat_StreamsAGUIEvents_InOrder_AndKeepsReasoningOnTheServer()
    {
        using var bruno = await app.LoginAsync("bruno@test.it");
        using var r = await bruno.PostAsync("/api/chat", Input("thread-1", "run-1"));
        r.EnsureSuccessStatusCode();
        Assert.Equal("text/event-stream", r.Content.Headers.ContentType?.MediaType);
        Assert.Contains("no-cache", r.Headers.CacheControl?.ToString());

        var sse = await r.Content.ReadAsStringAsync();
        var events = Events(sse);
        Assert.NotEmpty(events);

        // Il run si apre e si chiude con gli id che il client ha mandato, senza errori in mezzo.
        Assert.Equal("RUN_STARTED", Type(events[0]));
        Assert.Equal("thread-1", events[0].GetProperty("threadId").GetString());
        Assert.Equal("run-1", events[0].GetProperty("runId").GetString());
        Assert.Equal("RUN_FINISHED", Type(events[^1]));
        Assert.Equal("run-1", events[^1].GetProperty("runId").GetString());
        Assert.DoesNotContain(events, e => Type(e) == "RUN_ERROR");

        // Il ragionamento separato dal provider non diventa un evento REASONING_* e non compare da nessuna parte.
        Assert.DoesNotContain(events, e => Type(e).StartsWith("REASONING", StringComparison.Ordinal));
        Assert.DoesNotContain("RAGIONAMENTO RISERVATO", sse);

        // Ogni messaggio di testo: START prima dei suoi CONTENT, poi END; il testo ricomposto è quello del modello.
        var texts = new Dictionary<string, StringBuilder>();
        var open = new HashSet<string>();
        foreach (var e in events)
        {
            switch (Type(e))
            {
                case "TEXT_MESSAGE_START":
                    var started = e.GetProperty("messageId").GetString()!;
                    Assert.True(open.Add(started), $"Messaggio {started} aperto due volte");
                    texts[started] = new();
                    break;
                case "TEXT_MESSAGE_CONTENT":
                    var id = e.GetProperty("messageId").GetString()!;
                    Assert.Contains(id, open);
                    texts[id].Append(e.GetProperty("delta").GetString());
                    break;
                case "TEXT_MESSAGE_CHUNK": // forma compatta del protocollo: apre il messaggio da sé
                    var chunk = e.GetProperty("messageId").GetString()!;
                    if (!texts.ContainsKey(chunk)) texts[chunk] = new();
                    texts[chunk].Append(e.TryGetProperty("delta", out var d) ? d.GetString() : null);
                    break;
                case "TEXT_MESSAGE_END":
                    Assert.True(open.Remove(e.GetProperty("messageId").GetString()!), "END senza START");
                    break;
            }
        }
        Assert.Empty(open);
        Assert.NotEmpty(texts);
        Assert.All(texts.Values, t => Assert.Equal("Risposta in streaming", t.ToString()));
    }

    [Fact]
    public async Task Chat_RunSpan_WrapsTheModelSpans()
    {
        using var telemetry = new TelemetryCapture(AGUI.Server.AGUIServerInstrumentation.ActivitySourceName, AgentActivity.Name);
        var runId = "run-" + Guid.NewGuid().ToString("N");
        using var bruno = await app.LoginAsync("bruno@test.it");
        using var r = await bruno.PostAsync("/api/chat", Input("thread-2", runId));
        r.EnsureSuccessStatusCode();
        await r.Content.ReadAsStringAsync();

        var run = await telemetry.WaitForAsync(a => a.OperationName == "agui.run" && (a.GetTagItem("agui.run_id") as string) == runId);
        Assert.Equal("success", run.GetTagItem("agui.run.outcome"));
        // Gli span "chat <modello>" di LlmClients (UseOpenTelemetry) stanno nella stessa traccia, sotto il run.
        // Ogni intervento del dibattito è uno span invoke_agent di MAF (OpenTelemetryAgent) nella stessa traccia del run,
        // e lo span "chat <modello>" di LlmClients (UseOpenTelemetry) sta sotto l'intervento.
        var turn = await telemetry.WaitForAsync(a => a.TraceId == run.TraceId && a.DisplayName.StartsWith("invoke_agent Relatore", StringComparison.Ordinal));
        Assert.Equal(AgentActivity.InvokeAgent, turn.GetTagItem(AgentActivity.Tags.Operation));
        var chat = await telemetry.WaitForAsync(a => a.TraceId == run.TraceId && a.DisplayName.Contains("relatore") && a != turn);
        Assert.Equal(turn.SpanId, chat.ParentSpanId);
    }
}

// Telemetria per agente: ogni lavoro è uno span "invoke_agent <agente>" (convenzioni GenAI) con modello, token ed esito,
// e i token finiscono nel contatore agentweb.agent.tokens con l'agente come dimensione.
public sealed class AgentTelemetryTests : IDisposable
{
    readonly TestApp app = new();

    public void Dispose() => app.Dispose();

    [Fact]
    public async Task Job_IsAnInvokeAgentSpan_WithModelAndTokens_AndCountsTokensPerAgent()
    {
        using var telemetry = new TelemetryCapture(AgentActivity.Name);
        var activity = app.Services.GetRequiredService<AgentActivity>();
        var agent = "Misurato-" + Guid.NewGuid().ToString("N")[..8];

        await activity.TrackAsync(new AgentJob(1, agent, null, 0), () =>
        {
            // Come fa UsageChatClient a ogni risposta del modello dentro il lavoro.
            AgentActivity.Current.Value!.Add(new UsageDetails { InputTokenCount = 12, OutputTokenCount = 5 }, "modello-x");
            AgentActivity.Current.Value!.Add(new UsageDetails { InputTokenCount = 3, OutputTokenCount = 1 }, "modello-x");
            return Task.CompletedTask;
        });

        var span = await telemetry.WaitForAsync(a => (a.GetTagItem(AgentActivity.Tags.AgentName) as string) == agent);
        Assert.Equal($"invoke_agent {agent}", span.DisplayName);
        Assert.Equal(AgentActivity.InvokeAgent, span.GetTagItem(AgentActivity.Tags.Operation));
        Assert.Equal("risposta", span.GetTagItem("agentweb.kind"));
        Assert.Equal("ok", span.GetTagItem("agentweb.outcome"));
        Assert.Equal("modello-x", span.GetTagItem(AgentActivity.Tags.ResponseModel));
        Assert.Equal(15L, span.GetTagItem(AgentActivity.Tags.InputTokens));
        Assert.Equal(6L, span.GetTagItem(AgentActivity.Tags.OutputTokens));
        Assert.NotEqual(ActivityStatusCode.Error, span.Status);

        var tokens = telemetry.Measurements.Where(m => m.Instrument == "agentweb.agent.tokens" && (m.Tags["agent"] as string) == agent).ToList();
        Assert.Equal(15L, tokens.Where(m => (string?)m.Tags["type"] == "input").Sum(m => m.Value));
        Assert.Equal(6L, tokens.Where(m => (string?)m.Tags["type"] == "output").Sum(m => m.Value));
        Assert.Contains(telemetry.Measurements, m => m.Instrument == "agentweb.agent.runs" && (m.Tags["agent"] as string) == agent && (string?)m.Tags["outcome"] == "ok");
    }

    [Fact]
    public async Task FailedJob_MarksTheSpanAsError_WithTheExceptionType()
    {
        using var telemetry = new TelemetryCapture(AgentActivity.Name);
        var activity = app.Services.GetRequiredService<AgentActivity>();
        var agent = "Fallito-" + Guid.NewGuid().ToString("N")[..8];

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            activity.TrackAsync(new AgentJob(1, agent, 7, 0), () => throw new InvalidOperationException("modello irraggiungibile")));

        var span = await telemetry.WaitForAsync(a => (a.GetTagItem(AgentActivity.Tags.AgentName) as string) == agent);
        Assert.Equal(ActivityStatusCode.Error, span.Status);
        Assert.Equal(typeof(InvalidOperationException).FullName, span.GetTagItem(AgentActivity.Tags.ErrorType));
        Assert.Equal("task", span.GetTagItem("agentweb.kind"));
        Assert.Equal("error", span.GetTagItem("agentweb.outcome"));
        Assert.Null(span.GetTagItem(AgentActivity.Tags.InputTokens)); // nessuna risposta del modello: niente token
        Assert.DoesNotContain(telemetry.Measurements, m => m.Instrument == "agentweb.agent.tokens" && (m.Tags["agent"] as string) == agent);
    }
}
