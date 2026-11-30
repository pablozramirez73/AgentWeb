using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentWeb.Web.Lightning;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace AgentWeb.Tests;

// Gateway Lightning su un host minimale (TestServer): niente Postgres, upstream OpenAI finto.
public sealed class LightningTests
{
    const string Key = "test-key";
    const string ModelName = "qwen-test";

    sealed class FakeUpstream : HttpMessageHandler
    {
        public readonly List<(HttpRequestMessage Request, JsonObject Body)> Calls = [];
        public TaskCompletionSource? Gate; // se impostato, la risposta aspetta il rilascio (o la cancellazione)
        public readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!.AsObject();
            lock (Calls) Calls.Add((request, body));
            Entered.TrySetResult();
            if (Gate is { } g) await g.Task.WaitAsync(ct);
            var json = """{"id":"x","choices":[{"index":0,"message":{"role":"assistant","content":"4"},"finish_reason":"stop"}],"usage":{"prompt_tokens":5,"completion_tokens":1,"total_tokens":6}}""";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }

    sealed class Host : IAsyncDisposable
    {
        public required WebApplication App { get; init; }
        public required HttpClient Http { get; init; }
        public required FakeUpstream Upstream { get; init; }
        public LightningStore Store => App.Services.GetRequiredService<LightningStore>();
        public ProxyPauseState Pause => App.Services.GetRequiredService<ProxyPauseState>();

        public async ValueTask DisposeAsync()
        {
            Http.Dispose();
            await App.StopAsync();
            await App.DisposeAsync();
        }
    }

    static async Task<Host> StartAsync(string key = Key, bool enabled = true, Dictionary<string, string?>? extra = null)
    {
        var b = WebApplication.CreateSlimBuilder();
        b.WebHost.UseTestServer();
        var settings = new Dictionary<string, string?>
        {
            ["Lightning:Enabled"] = enabled ? "true" : "false",
            ["Lightning:Key"] = key,
            ["Lightning:TrainTemperature"] = "1.0",
            ["Lightning:ValTemperature"] = "0",
        };
        foreach (var (k, v) in extra ?? []) settings[k] = v;
        b.Configuration.AddInMemoryCollection(settings);
        b.Services.AddProblemDetails();
        b.Services.AddLightning(b.Configuration);
        var upstream = new FakeUpstream();
        b.Services.AddHttpClient(LightningProxy.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => upstream);
        var app = b.Build();
        app.MapLightning();
        await app.StartAsync();
        var http = app.GetTestClient();
        if (key.Length > 0) http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
        return new Host { App = app, Http = http, Upstream = upstream };
    }

    static StringContent Json(string json) => new(json, Encoding.UTF8, "application/json");

    static async Task<JsonNode> Body(HttpResponseMessage r) => JsonNode.Parse(await r.Content.ReadAsStringAsync())!;

    static async Task<string> RunningRolloutAsync(Host h, string id = "r1", bool isTrain = true)
    {
        (await h.Http.PostAsync("/agl/api/rollouts", Json($$"""{"rollout_id":"{{id}}","input":{"q":"2+2"},"is_train":{{(isTrain ? "true" : "false")}}}"""))).EnsureSuccessStatusCode();
        (await h.Http.PatchAsync($"/agl/api/rollouts/{id}", Json("""{"status":{"state":"running","last_attempt_id":"0"}}"""))).EnsureSuccessStatusCode();
        (await h.Http.PostAsync("/agl/api/models", Json($$"""[{"model":"{{ModelName}}","endpoint":"http://upstream.test/v1","version":7}]"""))).EnsureSuccessStatusCode();
        return id;
    }

    static string ProxyUrl(string id, string mode = "train", string attempt = "0") =>
        $"/agl/proxy/rollout/{id}/attempt/{attempt}/mode/{mode}/openai/v1/chat/completions";

    const string ChatBody = $$"""{"model":"{{ModelName}}","messages":[{"role":"user","content":"2+2?"}],"temperature":0.3}""";

    // ── store + API ──────────────────────────────────────────────────────────

    [Fact]
    public async Task Enqueue_with_client_rollout_id_is_idempotent()
    {
        await using var h = await StartAsync();
        var r1 = await h.Http.PostAsync("/agl/api/rollouts", Json("""[{"rollout_id":"a","input":1}]"""));
        var r2 = await h.Http.PostAsync("/agl/api/rollouts", Json("""[{"rollout_id":"a","input":1}]"""));
        Assert.Equal(HttpStatusCode.Created, r1.StatusCode);
        Assert.Equal(await r1.Content.ReadAsStringAsync(), await r2.Content.ReadAsStringAsync());
        Assert.Single(h.Store.List());
    }

    [Fact]
    public async Task Re_enqueue_does_not_clobber_a_running_rollout()
    {
        await using var h = await StartAsync();
        await RunningRolloutAsync(h, "a");
        var again = await Body(await h.Http.PostAsync("/agl/api/rollouts", Json("""{"rollout_id":"a","input":"other"}""")));
        Assert.Equal("running", (string?)again[0]!["status"]!["state"]);
        Assert.Equal("2+2", (string?)again[0]!["input"]!["q"]);
    }

    [Fact]
    public async Task Rollout_json_uses_snake_case_contract()
    {
        await using var h = await StartAsync();
        var r = await Body(await h.Http.PostAsync("/agl/api/rollouts",
            Json("""{"rollout_id":"a","input":{"x":1},"is_train":false,"config":{"timeout_seconds":5,"local":{"agent_class":"calc","env_map":{"FOO":"1"}}},"metadata":{"batch_idx":2,"sample_idx_in_batch":3,"tag":"t"}}""")));
        var o = r[0]!;
        Assert.False((bool)o["is_train"]!);
        Assert.Equal(5, (int)o["config"]!["timeout_seconds"]!);
        Assert.Equal("calc", (string?)o["config"]!["local"]!["agent_class"]);
        Assert.Equal("1", (string?)o["config"]!["local"]!["env_map"]!["FOO"]);
        Assert.Equal(2, (int)o["metadata"]!["batch_idx"]!);
        Assert.Equal("t", (string?)o["metadata"]!["tag"]); // extra="allow"
        Assert.Equal("queuing", (string?)o["status"]!["state"]);
    }

    [Fact]
    public async Task Terminal_cursor_never_repeats_or_skips()
    {
        await using var h = await StartAsync();
        var empty = await Body(await h.Http.GetAsync("/agl/api/rollouts/terminal?after=0"));
        Assert.Empty(empty["rollouts"]!.AsArray());
        Assert.Equal(0, (int)empty["cursor"]!);

        var ids = Enumerable.Range(0, 7).Select(i => $"t{i}").ToList();
        h.Store.Enqueue(ids.Select(i => new RolloutCreate(i)).ToList());
        var seen = new List<string>();
        var cursor = 0;
        foreach (var id in ids)
        {
            h.Store.Patch(id, new RolloutStatusPatch(RolloutState.Running));
            h.Store.Patch(id, new RolloutStatusPatch(id == "t3" ? RolloutState.Failed : RolloutState.Succeeded));
            if (id == "t1") h.Store.Delete("t1"); // cancellato: saltato, ma il cursore non scorre
            var page = await Body(await h.Http.GetAsync($"/agl/api/rollouts/terminal?after={cursor}&limit=2"));
            seen.AddRange(page["rollouts"]!.AsArray().Select(r => (string)r!["rollout_id"]!));
            cursor = (int)page["cursor"]!;
        }
        var rest = await Body(await h.Http.GetAsync($"/agl/api/rollouts/terminal?after={cursor}"));
        seen.AddRange(rest["rollouts"]!.AsArray().Select(r => (string)r!["rollout_id"]!));
        Assert.Equal(ids.Where(i => i != "t1"), seen);
    }

    [Theory]
    [InlineData("queuing", "succeeded")]
    [InlineData("running", "queuing")]
    [InlineData("succeeded", "failed")]
    [InlineData("failed", "running")]
    public async Task Invalid_transitions_are_rejected_with_409(string from, string to)
    {
        await using var h = await StartAsync();
        h.Store.Enqueue([new RolloutCreate("a")]);
        if (from != "queuing") h.Store.Patch("a", new RolloutStatusPatch(RolloutState.Running));
        if (from is "succeeded") h.Store.Patch("a", new RolloutStatusPatch(RolloutState.Succeeded));
        if (from is "failed") h.Store.Patch("a", new RolloutStatusPatch(RolloutState.Failed));
        var r = await h.Http.PatchAsync("/agl/api/rollouts/a", Json($$$"""{"status":{"state":"{{{to}}}"}}"""));
        Assert.Equal(HttpStatusCode.Conflict, r.StatusCode);
    }

    [Fact]
    public async Task Patch_rejects_unknown_fields()
    {
        await using var h = await StartAsync();
        h.Store.Enqueue([new RolloutCreate("a")]);
        var top = await h.Http.PatchAsync("/agl/api/rollouts/a", Json("""{"status":{"state":"running"},"input":"hack"}"""));
        var inner = await h.Http.PatchAsync("/agl/api/rollouts/a", Json("""{"status":{"state":"running","version":99}}"""));
        Assert.Equal(HttpStatusCode.BadRequest, top.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, inner.StatusCode);
        Assert.Equal(RolloutState.Queuing, h.Store.Get("a")!.Status.State);
    }

    [Fact]
    public async Task Events_are_append_only_per_attempt_with_server_timestamp()
    {
        await using var h = await StartAsync();
        h.Store.Enqueue([new RolloutCreate("a")]);
        (await h.Http.PostAsync("/agl/api/rollouts/a/attempt/0/events", Json("""{"event_type":"reward","data":{"value":1.0,"source":"test"}}"""))).EnsureSuccessStatusCode();
        (await h.Http.PostAsync("/agl/api/rollouts/a/attempt/1/events", Json("""[{"event_type":"custom","data":"x"}]"""))).EnsureSuccessStatusCode();
        var all = (await Body(await h.Http.GetAsync("/agl/api/rollouts/a/events"))).AsArray();
        var a1 = (await Body(await h.Http.GetAsync("/agl/api/rollouts/a/events?attemptId=1"))).AsArray();
        Assert.Equal(["reward", "custom"], all.Select(e => (string)e!["event_type"]!));
        Assert.Single(a1);
        Assert.NotNull(all[0]!["timestamp"]);
        Assert.Equal(HttpStatusCode.NotFound, (await h.Http.PostAsync("/agl/api/rollouts/zz/attempt/0/events", Json("""{"event_type":"x"}"""))).StatusCode);
    }

    [Fact]
    public async Task Invalid_rollout_id_is_rejected()
    {
        await using var h = await StartAsync();
        var r = await h.Http.PostAsync("/agl/api/rollouts", Json("""{"rollout_id":"../x"}"""));
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
    }

    // ── auth ─────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Api_and_proxy_require_the_key_but_healthz_does_not()
    {
        await using var h = await StartAsync();
        var anon = h.App.GetTestClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.PostAsync("/agl/api/rollouts", Json("{}"))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.PostAsync(ProxyUrl("r1"), Json(ChatBody))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.PostAsync("/agl/api/pause", null)).StatusCode);
        anon.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "wrong");
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("/agl/api/rollouts")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await h.App.GetTestClient().GetAsync("/agl/healthz")).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await h.Http.GetAsync("/agl/api/rollouts")).StatusCode);
        var apiKey = h.App.GetTestClient();
        apiKey.DefaultRequestHeaders.Add("x-api-key", Key);
        Assert.Equal(HttpStatusCode.OK, (await apiKey.GetAsync("/agl/api/rollouts")).StatusCode);
        Assert.Empty(h.Upstream.Calls); // il proxy non ha inoltrato nulla senza chiave
    }

    [Fact]
    public async Task Empty_key_disables_auth()
    {
        await using var h = await StartAsync(key: "");
        Assert.Equal(HttpStatusCode.OK, (await h.Http.GetAsync("/agl/api/rollouts")).StatusCode);
    }

    [Fact]
    public async Task Disabled_feature_maps_no_routes()
    {
        await using var h = await StartAsync(enabled: false);
        Assert.Equal(HttpStatusCode.NotFound, (await h.Http.GetAsync("/agl/healthz")).StatusCode);
    }

    // ── proxy ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Proxy_forwards_adjusts_params_and_records_one_model_request()
    {
        await using var h = await StartAsync();
        var id = await RunningRolloutAsync(h);
        var r = await h.Http.PostAsync(ProxyUrl(id), Json(ChatBody));
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Equal("4", (string?)(await Body(r))["choices"]![0]!["message"]!["content"]);

        var (req, sent) = Assert.Single(h.Upstream.Calls);
        Assert.Equal("http://upstream.test/v1/chat/completions", req.RequestUri!.ToString());
        Assert.Null(req.Headers.Authorization); // la chiave del gateway non esce
        Assert.Equal(1.0, (double)sent["temperature"]!);
        Assert.True((bool)sent["logprobs"]!);
        Assert.True((bool)sent["return_token_ids"]!);

        var ev = Assert.Single(h.Store.Events(id, "0"));
        Assert.Equal("model_request", ev.EventType);
        var data = JsonNode.Parse(ev.Data!.Value.GetRawText())!;
        Assert.Equal(ModelName, (string?)data["model"]);
        Assert.Equal(7, (long)data["model_version"]!);
        Assert.Equal(0.3, (double)data["request"]!["temperature"]!); // richiesta originale dell'agente
        Assert.Equal(1.0, (double)data["adjusted_params"]!["temperature"]!);
        Assert.Equal(200, (int)data["http_status"]!);
        Assert.Equal("success", (string?)data["status"]);
        Assert.Equal("stop", (string?)data["finish_reason"]);
        Assert.Equal(6, (int)data["usage"]!["total_tokens"]!);
        Assert.Equal(0, h.Pause.State.Inflight);
    }

    [Fact]
    public async Task Val_mode_forces_val_temperature()
    {
        await using var h = await StartAsync();
        var id = await RunningRolloutAsync(h, isTrain: false);
        (await h.Http.PostAsync(ProxyUrl(id, "val"), Json(ChatBody))).EnsureSuccessStatusCode();
        Assert.Equal(0.0, (double)Assert.Single(h.Upstream.Calls).Body["temperature"]!);
    }

    [Fact]
    public async Task Proxy_rejects_unknown_model_rollout_and_terminal_rollout()
    {
        await using var h = await StartAsync();
        var id = await RunningRolloutAsync(h);
        Assert.Equal(HttpStatusCode.NotFound, (await h.Http.PostAsync(ProxyUrl(id), Json("""{"model":"other","messages":[]}"""))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await h.Http.PostAsync(ProxyUrl("nope"), Json(ChatBody))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await h.Http.PostAsync(ProxyUrl(id, "eval"), Json(ChatBody))).StatusCode);
        h.Store.Patch(id, new RolloutStatusPatch(RolloutState.Succeeded));
        Assert.Equal(HttpStatusCode.Conflict, (await h.Http.PostAsync(ProxyUrl(id), Json(ChatBody))).StatusCode);
        Assert.Empty(h.Upstream.Calls);
        Assert.Empty(h.Store.Events(id));
    }

    [Fact]
    public async Task Default_proxy_is_used_when_model_is_not_registered()
    {
        await using var h = await StartAsync(extra: new()
        {
            ["Lightning:DefaultProxy:ModelName"] = "fallback",
            ["Lightning:DefaultProxy:Endpoint"] = "http://vllm.test/v1",
            ["Lightning:DefaultProxy:ApiKey"] = "upstream-secret",
        });
        h.Store.Enqueue([new RolloutCreate("a")]);
        (await h.Http.PostAsync(ProxyUrl("a"), Json("""{"model":"fallback","messages":[]}"""))).EnsureSuccessStatusCode();
        var (req, _) = Assert.Single(h.Upstream.Calls);
        Assert.Equal("http://vllm.test/v1/chat/completions", req.RequestUri!.ToString());
        Assert.Equal("upstream-secret", req.Headers.Authorization!.Parameter);
    }

    [Fact]
    public async Task Client_disconnect_records_no_event_and_releases_the_slot()
    {
        await using var h = await StartAsync();
        var id = await RunningRolloutAsync(h);
        h.Upstream.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); // mai rilasciato
        using var cts = new CancellationTokenSource();
        var call = h.Http.PostAsync(ProxyUrl(id), Json(ChatBody), cts.Token);
        await h.Upstream.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, h.Pause.State.Inflight);
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);

        await WaitUntil(() => h.Pause.State.Inflight == 0);
        Assert.Empty(h.Store.Events(id));
    }

    [Fact]
    public async Task Pause_drains_inflight_rejects_new_requests_and_resume_restores()
    {
        await using var h = await StartAsync();
        var id = await RunningRolloutAsync(h);
        h.Upstream.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inflight = h.Http.PostAsync(ProxyUrl(id), Json(ChatBody));
        await h.Upstream.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var pause = h.Http.PostAsync("/agl/api/pause?timeoutSeconds=10", null);
        await WaitUntil(() => h.Pause.State.Paused);
        var rejected = await h.Http.PostAsync(ProxyUrl(id), Json(ChatBody));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, rejected.StatusCode);
        Assert.True(rejected.Headers.Contains("Retry-After"));
        Assert.False(pause.IsCompleted); // aspetta il drain

        h.Upstream.Gate.SetResult();
        Assert.Equal(HttpStatusCode.OK, (await inflight).StatusCode);
        var result = await Body(await pause);
        Assert.True((bool)result["drained"]!);
        Assert.Equal(1, (int)result["proxy_inflight_at_pause"]!);

        h.Upstream.Gate = null;
        (await h.Http.PostAsync("/agl/api/resume", null)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.OK, (await h.Http.PostAsync(ProxyUrl(id), Json(ChatBody))).StatusCode);
        Assert.Equal(2, h.Store.Events(id).Count); // in volo + dopo resume; il rifiutato non conta
    }

    [Fact]
    public async Task Pause_reports_not_drained_on_timeout()
    {
        await using var h = await StartAsync();
        var id = await RunningRolloutAsync(h);
        h.Upstream.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inflight = h.Http.PostAsync(ProxyUrl(id), Json(ChatBody));
        await h.Upstream.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var result = await Body(await h.Http.PostAsync("/agl/api/pause?timeoutSeconds=0.2", null));
        Assert.False((bool)result["drained"]!);
        Assert.True((bool)(await Body(await h.Http.GetAsync("/agl/api/state")))["paused"]!);
        h.Upstream.Gate.SetResult();
        await inflight;
    }

    // ── wiring nel server vero (Program.cs, Postgres) ───────────────────────

    [Fact]
    public async Task Program_maps_lightning_outside_user_auth_and_status_pages()
    {
        await using var app = new TestApp(new() { ["Lightning:Enabled"] = "true", ["Lightning:Key"] = Key });
        using var anon = app.CreateClient(new() { AllowAutoRedirect = false });
        Assert.Equal(HttpStatusCode.OK, (await anon.GetAsync("/agl/healthz")).StatusCode);
        // 401 vero, non redirect al login né pagina /not-found
        var denied = await anon.GetAsync("/agl/api/rollouts");
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);

        using var http = app.CreateClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Key);
        Assert.Equal(HttpStatusCode.Created, (await http.PostAsync("/agl/api/rollouts", Json("""{"rollout_id":"p1"}"""))).StatusCode);
        var missing = await http.GetAsync("/agl/api/rollouts/nope");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal("application/problem+json", missing.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task Program_without_lightning_config_exposes_nothing()
    {
        await using var app = new TestApp();
        using var anon = app.CreateClient(new() { AllowAutoRedirect = false });
        Assert.NotEqual(HttpStatusCode.OK, (await anon.GetAsync("/agl/healthz")).StatusCode);
    }

    // ── controller locale ────────────────────────────────────────────────────

    static Dictionary<string, string?> ControllerSettings(string script) => new()
    {
        ["Lightning:Controller:Enabled"] = "true",
        ["Lightning:Controller:PollIntervalSeconds"] = "0.05",
        ["Lightning:Controller:PublicBaseUrl"] = "http://gateway.test/",
        ["Lightning:Controller:Agents:sh:Command"] = "/bin/sh",
        ["Lightning:Controller:Agents:sh:Arguments:0"] = "-c",
        ["Lightning:Controller:Agents:sh:Arguments:1"] = script,
    };

    static async Task<Rollout> WaitTerminal(Host h, string id)
    {
        await WaitUntil(() => RolloutLifecycle.IsTerminal(h.Store.Get(id)!.Status.State), TimeSpan.FromSeconds(20));
        return h.Store.Get(id)!;
    }

    [Fact]
    public async Task Controller_runs_agent_with_protocol_env_and_without_server_secrets()
    {
        if (OperatingSystem.IsWindows()) return;
        var outFile = Path.Combine(Path.GetTempPath(), $"agl-{Guid.NewGuid():N}.txt");
        Environment.SetEnvironmentVariable("AGL_TEST_SERVER_SECRET", "leak");
        try
        {
            await using var h = await StartAsync(extra: ControllerSettings(
                """printf '%s|%s|%s|%s|%s|%s|%s' "$AGL_OPENAI_BASE_URL" "$AGL_EVENT_URL" "$AGL_KEY" "$AGL_INPUT" "${AGL_TEST_SERVER_SECRET:-none}" "$CUSTOM" "$OPENAI_BASE_URL" > "$OUT" """));
            h.Store.Enqueue([new RolloutCreate("c1", JsonDocument.Parse("""{"q":1}""").RootElement,
                Config: new RolloutConfig(Local: new LocalRolloutConfig("sh", new Dictionary<string, string> { ["OUT"] = outFile, ["CUSTOM"] = "ok", ["AGL_KEY"] = "override" })))]);

            var r = await WaitTerminal(h, "c1");
            Assert.Equal(RolloutState.Succeeded, r.Status.State);
            Assert.Equal("0", r.Status.LastAttemptId);
            var parts = (await File.ReadAllTextAsync(outFile)).Split('|');
            Assert.Equal("http://gateway.test/agl/proxy/rollout/c1/attempt/0/mode/train/openai/v1", parts[0]);
            Assert.Equal("http://gateway.test/agl/api/rollouts/c1/attempt/0/events", parts[1]);
            Assert.Equal(Key, parts[2]); // env_map non sovrascrive AGL_*
            Assert.Equal("""{"q":1}""", parts[3]);
            Assert.Equal("none", parts[4]); // ambiente del server non ereditato
            Assert.Equal("ok", parts[5]);
            Assert.Equal(parts[0], parts[6]);
        }
        finally
        {
            Environment.SetEnvironmentVariable("AGL_TEST_SERVER_SECRET", null);
            File.Delete(outFile);
        }
    }

    [Fact]
    public async Task Controller_marks_failed_on_nonzero_exit_with_stderr_tail()
    {
        if (OperatingSystem.IsWindows()) return;
        await using var h = await StartAsync(extra: ControllerSettings("echo boom >&2; exit 3"));
        h.Store.Enqueue([new RolloutCreate("c1", Config: new RolloutConfig(Local: new LocalRolloutConfig("sh")))]);
        var r = await WaitTerminal(h, "c1");
        Assert.Equal(RolloutState.Failed, r.Status.State);
        Assert.Contains("exit code 3", r.Status.ErrorMessage);
        Assert.Contains("boom", r.Status.ErrorMessage);
    }

    [Fact]
    public async Task Controller_kills_agent_on_timeout()
    {
        if (OperatingSystem.IsWindows()) return;
        await using var h = await StartAsync(extra: ControllerSettings("sleep 30"));
        h.Store.Enqueue([new RolloutCreate("c1", Config: new RolloutConfig(TimeoutSeconds: 1, Local: new LocalRolloutConfig("sh")))]);
        var r = await WaitTerminal(h, "c1");
        Assert.Equal(RolloutState.Failed, r.Status.State);
        Assert.Contains("timeout", r.Status.ErrorMessage);
    }

    [Fact]
    public async Task Controller_fails_unknown_agent_and_stays_alive()
    {
        if (OperatingSystem.IsWindows()) return;
        await using var h = await StartAsync(extra: ControllerSettings("exit 0"));
        h.Store.Enqueue([new RolloutCreate("bad", Config: new RolloutConfig(Local: new LocalRolloutConfig("rm -rf /")))]);
        var bad = await WaitTerminal(h, "bad");
        Assert.Equal(RolloutState.Failed, bad.Status.State);
        Assert.Contains("non configurato", bad.Status.ErrorMessage);

        h.Store.Enqueue([new RolloutCreate("good", Config: new RolloutConfig(Local: new LocalRolloutConfig("sh")))]);
        Assert.Equal(RolloutState.Succeeded, (await WaitTerminal(h, "good")).Status.State);
    }

    [Fact]
    public async Task Controller_stop_fails_running_rollouts()
    {
        if (OperatingSystem.IsWindows()) return;
        var h = await StartAsync(extra: ControllerSettings("sleep 30"));
        h.Store.Enqueue([new RolloutCreate("c1", Config: new RolloutConfig(Local: new LocalRolloutConfig("sh")))]);
        await WaitUntil(() => h.Store.Get("c1")!.Status.State == RolloutState.Running);
        var store = h.Store;
        await h.DisposeAsync();
        var r = store.Get("c1")!;
        Assert.Equal(RolloutState.Failed, r.Status.State);
        Assert.Equal("controller arrestato", r.Status.ErrorMessage);
    }

    static async Task WaitUntil(Func<bool> condition, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(10));
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("Condizione non raggiunta.");
            await Task.Delay(20);
        }
    }
}
