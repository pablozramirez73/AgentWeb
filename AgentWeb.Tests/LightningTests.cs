using System.Net;
using System.Net.Http.Headers;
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
// I comportamenti attesi sono quelli del server originale (microsoft/agent-lightning @ 6d7f272).
public sealed class LightningTests
{
    const string Key = "test-key";
    const string ModelName = "qwen-test";

    sealed class FakeUpstream : HttpMessageHandler
    {
        public readonly List<(Uri Url, AuthenticationHeaderValue? Auth, JsonObject Body)> Calls = [];
        public TaskCompletionSource? Gate; // se impostato, la risposta aspetta il rilascio (o la cancellazione)
        public readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Func<int, JsonObject, HttpResponseMessage>? Respond; // (indice chiamata, body) → risposta

        public static HttpResponseMessage Ok(JsonNode body) =>
            new(HttpStatusCode.OK) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };

        public static JsonObject Completion() => new()
        {
            ["id"] = "x",
            ["prompt_token_ids"] = new JsonArray(1, 2, 3),
            ["choices"] = new JsonArray(new JsonObject
            {
                ["index"] = 0,
                ["message"] = new JsonObject { ["role"] = "assistant", ["content"] = "4" },
                ["token_ids"] = new JsonArray(4, 5),
                ["logprobs"] = new JsonObject { ["content"] = new JsonArray(new JsonObject { ["logprob"] = -0.5 }, new JsonObject { ["logprob"] = -0.25 }) },
                ["finish_reason"] = "stop",
            }),
            ["usage"] = new JsonObject { ["prompt_tokens"] = 3, ["completion_tokens"] = 2, ["total_tokens"] = 5 },
        };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!.AsObject();
            int index;
            lock (Calls)
            {
                index = Calls.Count;
                Calls.Add((request.RequestUri!, request.Headers.Authorization, body));
            }
            Entered.TrySetResult();
            if (Gate is { } g) await g.Task.WaitAsync(ct);
            return Respond?.Invoke(index, body) ?? Ok(Completion());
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
            ["Lightning:UpstreamRetryBaseSeconds"] = "0.001",
            ["Lightning:DefaultProxy:ModelName"] = ModelName,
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

    static async Task<string> RunningRolloutAsync(Host h, string id = "r1", bool isTrain = true, params string[] endpoints)
    {
        (await h.Http.PostAsync("/agl/api/rollouts", Json($$"""[{"rollout_id":"{{id}}","input":{"q":"2+2"},"is_train":{{(isTrain ? "true" : "false")}}}]"""))).EnsureSuccessStatusCode();
        (await h.Http.PatchAsync($"/agl/api/rollouts/{id}", Json("""{"status":{"state":"running","last_attempt_id":"0"}}"""))).EnsureSuccessStatusCode();
        var models = new JsonArray((endpoints.Length > 0 ? endpoints : ["http://upstream.test/v1"])
            .Select(e => (JsonNode)new JsonObject { ["model"] = ModelName, ["endpoint"] = e, ["version"] = 7 }).ToArray());
        (await h.Http.PostAsync("/agl/api/models", Json(models.ToJsonString()))).EnsureSuccessStatusCode();
        return id;
    }

    static string ProxyUrl(string id, string mode = "train", string path = "chat/completions") =>
        $"/agl/proxy/rollout/{id}/attempt/0/mode/{mode}/openai/v1/{path}";

    const string ChatBody = """{"model":"whatever-the-agent-says","messages":[{"role":"user","content":"2+2?"}],"temperature":0.3}""";

    static JsonElement El(string json) => JsonDocument.Parse(json).RootElement.Clone();

    static JsonNode Data(RolloutEvent e) => JsonNode.Parse(e.Data.GetRawText())!;

    // ── rollouts ─────────────────────────────────────────────────────────────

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
    public async Task Re_enqueue_does_not_clobber_a_running_rollout_or_its_events()
    {
        await using var h = await StartAsync();
        await RunningRolloutAsync(h, "a");
        h.Store.AppendEvent("a", "0", "reward", El("""{"value":1}"""));
        var again = await Body(await h.Http.PostAsync("/agl/api/rollouts", Json("""[{"rollout_id":"a","input":"other"}]""")));
        Assert.Equal("running", (string?)again[0]!["status"]!["state"]);
        Assert.Equal("2+2", (string?)again[0]!["input"]!["q"]);
        Assert.Single(h.Store.Events("a"));
    }

    [Fact]
    public async Task Rollout_json_matches_the_pydantic_contract()
    {
        await using var h = await StartAsync();
        var r = await Body(await h.Http.PostAsync("/agl/api/rollouts",
            Json("""[{"input":{"x":1},"is_train":false,"config":{"timeout_seconds":5,"local":{"agent_class":"calc","env_map":{"FOO":"input.x"}}},"metadata":{"batch_idx":2,"sample_idx_in_batch":3,"tag":"t"}}]""")));
        var o = r[0]!;
        Assert.Matches("^[0-9a-f]{32}$", (string)o["rollout_id"]!); // uuid4().hex
        Assert.False((bool)o["is_train"]!);
        Assert.Equal(5, (int)o["config"]!["timeout_seconds"]!);
        Assert.Equal("input.x", (string?)o["config"]!["local"]!["env_map"]!["FOO"]);
        Assert.Equal(2, (int)o["metadata"]!["batch_idx"]!);
        Assert.Equal("t", (string?)o["metadata"]!["tag"]); // extra="allow"
        var status = o["status"]!;
        Assert.Equal("queuing", (string?)status["state"]);
        Assert.Equal(1, (int)status["version"]!);
        Assert.Equal(JsonValueKind.Number, status["created_at"]!.GetValueKind()); // float epoch, non ISO
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        Assert.InRange((double)status["created_at"]!, now - 60, now + 60);
        Assert.Null(status["last_attempt_id"]);
    }

    [Fact]
    public async Task List_filters_by_repeated_state_in_and_limit()
    {
        await using var h = await StartAsync();
        h.Store.Enqueue([new RolloutCreate("q1"), new RolloutCreate("q2"), new RolloutCreate("r1"), new RolloutCreate("d1")]);
        h.Store.Patch("r1", new RolloutStatusPatch { State = RolloutState.Running });
        h.Store.Patch("d1", new RolloutStatusPatch { State = RolloutState.Failed });
        var both = (await Body(await h.Http.GetAsync("/agl/api/rollouts?state_in=queuing&state_in=running"))).AsArray();
        Assert.Equal(["q1", "q2", "r1"], both.Select(r => (string)r!["rollout_id"]!));
        Assert.Single((await Body(await h.Http.GetAsync("/agl/api/rollouts?state_in=queuing&limit=1"))).AsArray());
    }

    [Fact]
    public async Task Get_rollout_returns_rollout_and_attempts()
    {
        await using var h = await StartAsync();
        h.Store.Enqueue([new RolloutCreate("a")]);
        h.Store.AppendEvent("a", "1", "x", null);
        h.Store.AppendEvent("a", "0", "x", null);
        var d = await Body(await h.Http.GetAsync("/agl/api/rollouts/a"));
        Assert.Equal("a", (string?)d["rollout"]!["rollout_id"]);
        Assert.Equal(["1", "0"], d["attempts"]!.AsArray().Select(x => (string)x!)); // per primo evento
        Assert.Equal(HttpStatusCode.NotFound, (await h.Http.GetAsync("/agl/api/rollouts/nope")).StatusCode);
    }

    [Fact]
    public async Task Terminal_page_is_a_projection_and_the_cursor_never_repeats_or_skips()
    {
        await using var h = await StartAsync();
        var empty = await Body(await h.Http.GetAsync("/agl/api/rollouts/terminal?after=0"));
        Assert.Empty(empty["items"]!.AsArray());
        Assert.Equal(0, (int)empty["next_after"]!);
        Assert.Equal(0, (int)empty["total_terminal"]!);

        var ids = Enumerable.Range(0, 7).Select(i => $"t{i}").ToList();
        h.Store.Enqueue(ids.Select(i => new RolloutCreate(i, El($$"""{"data_id":"d-{{i}}"}"""))).ToList());
        var seen = new List<string>();
        var cursor = 0;
        foreach (var id in ids)
        {
            h.Store.Patch(id, new RolloutStatusPatch { State = RolloutState.Running });
            h.Store.Patch(id, new RolloutStatusPatch { State = id == "t3" ? RolloutState.Failed : RolloutState.Succeeded });
            if (id == "t1") h.Store.Delete("t1"); // cancellato: saltato, ma il cursore avanza lo stesso
            var page = await Body(await h.Http.GetAsync($"/agl/api/rollouts/terminal?after={cursor}&limit=2"));
            seen.AddRange(page["items"]!.AsArray().Select(r => (string)r!["rollout_id"]!));
            cursor = (int)page["next_after"]!;
        }
        Assert.Equal(ids.Where(i => i != "t1"), seen);
        Assert.Equal(7, cursor);

        var item = (await Body(await h.Http.GetAsync("/agl/api/rollouts/terminal?after=3&limit=1")))["items"]![0]!.AsObject();
        Assert.Equal(["rollout_id", "state", "data_id", "is_train"], item.Select(kv => kv.Key));
        Assert.Equal("failed", (string?)item["state"]);
        Assert.Equal("d-t3", (string?)item["data_id"]);
    }

    [Fact]
    public async Task Deleted_and_recreated_rollout_is_listed_once_as_terminal()
    {
        await using var h = await StartAsync();
        h.Store.Enqueue([new RolloutCreate("r"), new RolloutCreate("other")]);
        h.Store.Patch("r", new RolloutStatusPatch { State = RolloutState.Running });
        h.Store.Patch("r", new RolloutStatusPatch { State = RolloutState.Failed });
        Assert.Equal(HttpStatusCode.NoContent, (await h.Http.DeleteAsync("/agl/api/rollouts/r")).StatusCode);
        (await h.Http.PostAsync("/agl/api/rollouts", Json("""[{"rollout_id":"r"}]"""))).EnsureSuccessStatusCode();

        // Ricreato ma non terminale: la vecchia posizione non lo riporta come terminale.
        Assert.Empty((await Body(await h.Http.GetAsync("/agl/api/rollouts/terminal?after=0")))["items"]!.AsArray());

        h.Store.Patch("other", new RolloutStatusPatch { State = RolloutState.Running });
        h.Store.Patch("other", new RolloutStatusPatch { State = RolloutState.Succeeded });
        h.Store.Patch("r", new RolloutStatusPatch { State = RolloutState.Running });
        h.Store.Patch("r", new RolloutStatusPatch { State = RolloutState.Failed });

        var seen = new List<string>();
        var cursor = 0;
        for (var i = 0; i < 5; i++)
        {
            var page = await Body(await h.Http.GetAsync($"/agl/api/rollouts/terminal?after={cursor}&limit=1"));
            seen.AddRange(page["items"]!.AsArray().Select(r => (string)r!["rollout_id"]!));
            cursor = (int)page["next_after"]!;
        }
        Assert.Equal(["other", "r"], seen); // una volta sola, nell'ordine del nuovo completamento
        Assert.Equal(3, cursor); // la voce cancellata resta nel cursore: indici stabili per chi pagina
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
        if (from != "queuing") h.Store.Patch("a", new RolloutStatusPatch { State = RolloutState.Running });
        if (from is "succeeded") h.Store.Patch("a", new RolloutStatusPatch { State = RolloutState.Succeeded });
        if (from is "failed") h.Store.Patch("a", new RolloutStatusPatch { State = RolloutState.Failed });
        var r = await h.Http.PatchAsync("/agl/api/rollouts/a", Json($$$"""{"status":{"state":"{{{to}}}"}}"""));
        Assert.Equal(HttpStatusCode.Conflict, r.StatusCode);
    }

    [Fact]
    public async Task Patch_rejects_unknown_fields_and_applies_only_set_fields()
    {
        await using var h = await StartAsync();
        h.Store.Enqueue([new RolloutCreate("a")]);
        Assert.Equal(HttpStatusCode.BadRequest, (await h.Http.PatchAsync("/agl/api/rollouts/a", Json("""{"status":{"state":"running"},"input":"hack"}"""))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await h.Http.PatchAsync("/agl/api/rollouts/a", Json("""{"status":{"state":"running","version":99}}"""))).StatusCode);
        Assert.Equal(RolloutState.Queuing, h.Store.Get("a")!.Status.State);

        // Body vuoto: nessuna modifica, nemmeno la version.
        var same = await Body(await h.Http.PatchAsync("/agl/api/rollouts/a", Json("{}")));
        Assert.Equal(1, (int)same["status"]!["version"]!);

        var withError = await Body(await h.Http.PatchAsync("/agl/api/rollouts/a", Json("""{"status":{"error_message":"x","k8s_job_name":"job-1"}}""")));
        Assert.Equal("queuing", (string?)withError["status"]!["state"]); // solo i campi presenti
        Assert.Equal(2, (int)withError["status"]!["version"]!);
        var cleared = await Body(await h.Http.PatchAsync("/agl/api/rollouts/a", Json("""{"status":{"error_message":null}}""")));
        Assert.Null(cleared["status"]!["error_message"]); // null esplicito sovrascrive
        Assert.Equal("job-1", (string?)cleared["status"]!["k8s_job_name"]);
    }

    [Fact]
    public async Task Delete_is_idempotent()
    {
        await using var h = await StartAsync();
        h.Store.Enqueue([new RolloutCreate("a")]);
        Assert.Equal(HttpStatusCode.NoContent, (await h.Http.DeleteAsync("/agl/api/rollouts/a")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await h.Http.DeleteAsync("/agl/api/rollouts/a")).StatusCode);
        Assert.Null(h.Store.Get("a"));
    }

    [Fact]
    public async Task Invalid_rollout_id_is_rejected()
    {
        await using var h = await StartAsync();
        Assert.Equal(HttpStatusCode.BadRequest, (await h.Http.PostAsync("/agl/api/rollouts", Json("""[{"rollout_id":"../x"}]"""))).StatusCode);
    }

    // ── eventi ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task Events_are_read_from_the_current_attempt_with_server_timestamp()
    {
        await using var h = await StartAsync();
        h.Store.Enqueue([new RolloutCreate("a")]);
        var posted = await h.Http.PostAsync("/agl/api/rollouts/a/attempt/0/events", Json("""{"event_type":"reward","data":{"value":1.0,"source":"agent"}}"""));
        Assert.Equal(HttpStatusCode.OK, posted.StatusCode);
        var ev = await Body(posted);
        Assert.Equal("a", (string?)ev["rollout_id"]);
        Assert.Equal(JsonValueKind.Number, ev["timestamp"]!.GetValueKind());
        (await h.Http.PostAsync("/agl/api/rollouts/a/attempt/0/events", Json("""{"event_type":"custom"}"""))).EnsureSuccessStatusCode();
        (await h.Http.PostAsync("/agl/api/rollouts/a/attempt/1/events", Json("""{"event_type":"other"}"""))).EnsureSuccessStatusCode();

        var current = (await Body(await h.Http.GetAsync("/agl/api/rollouts/a/events"))).AsArray(); // last_attempt_id assente → "0"
        Assert.Equal(["reward", "custom"], current.Select(e => (string)e!["event_type"]!));
        Assert.Equal(JsonValueKind.Object, current[1]!["data"]!.GetValueKind()); // data di default {}
        Assert.Single((await Body(await h.Http.GetAsync("/agl/api/rollouts/a/events?event_type=reward"))).AsArray());

        h.Store.Patch("a", new RolloutStatusPatch { State = RolloutState.Running, LastAttemptId = "1" });
        Assert.Equal("other", (string?)(await Body(await h.Http.GetAsync("/agl/api/rollouts/a/events")))[0]!["event_type"]);

        Assert.Equal(HttpStatusCode.NotFound, (await h.Http.PostAsync("/agl/api/rollouts/zz/attempt/0/events", Json("""{"event_type":"x"}"""))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await h.Http.PostAsync("/agl/api/rollouts/a/attempt/0/events", Json("""{"event_type":"x","data":[1]}"""))).StatusCode);
    }

    [Fact]
    public async Task Triplet_format_trims_and_dedupes_by_prompt()
    {
        await using var h = await StartAsync();
        h.Store.Enqueue([new RolloutCreate("a")]);
        static string Req(string prompt, string tokens) => $$$"""
            {"model":"m","request":{"messages":[]},"server":{"model":"m","endpoint":"http://e","version":3},"http_status":200,"status":"ok",
             "response":{"prompt_token_ids":{{{prompt}}},"choices":[{"token_ids":{{{tokens}}},"logprobs":{"content":[{"logprob":-1.5}]},"finish_reason":"stop"}]}}
            """;
        h.Store.AppendEvent("a", "0", "model_request", El(Req("[1,2]", "[3]")));
        h.Store.AppendEvent("a", "0", "model_request", El(Req("[1,2]", "[9]"))); // stesso prompt: vince questo
        h.Store.AppendEvent("a", "0", "model_request", El(Req("[1,2,9,7]", "[8]")));
        h.Store.AppendEvent("a", "0", "reward", El("""{"value":0.5,"message":"long text","source":"agent"}"""));

        var events = (await Body(await h.Http.GetAsync("/agl/api/rollouts/a/events?format=triplet"))).AsArray();
        Assert.Equal(3, events.Count);
        var first = events[0]!["data"]!;
        Assert.Equal("[1,2]", first["prompt_token_ids"]!.ToJsonString());
        Assert.Equal("[9]", first["response_token_ids"]!.ToJsonString());
        Assert.Equal("[-1.5]", first["response_log_probs"]!.ToJsonString());
        Assert.Equal("""{"model":"m","version":3}""", first["server"]!.ToJsonString());
        Assert.Equal(200, (int)first["http_status"]!);
        Assert.Null(first["request"]);
        Assert.Equal("""{"value":0.5,"source":"agent"}""", events[2]!["data"]!.ToJsonString());
        // Gli eventi grezzi restano intatti.
        Assert.Equal(4, (await Body(await h.Http.GetAsync("/agl/api/rollouts/a/events"))).AsArray().Count);
    }

    [Fact]
    public void Choice_logprobs_reject_unusable_values()
    {
        Assert.Equal([-0.5, -1.0], LightningTriplets.ChoiceLogProbs(El("""{"logprobs":{"token_logprobs":[-0.5,"-1.0"]}}"""))!);
        Assert.Null(LightningTriplets.ChoiceLogProbs(El("""{"logprobs":{"content":[{"token":"a"}]}}""")));
        Assert.Null(LightningTriplets.ChoiceLogProbs(El("""{"logprobs":{"token_logprobs":["NaN"]}}""")));
        Assert.Null(LightningTriplets.ChoiceLogProbs(El("""{"logprobs":null}""")));
    }

    [Fact]
    public async Task Routed_experts_are_kept_only_on_the_last_request_of_a_trajectory()
    {
        await using var h = await StartAsync();
        h.Store.Enqueue([new RolloutCreate("a")]);
        static string Req(string prompt, string tokens) => $$$"""
            {"routed_experts":[[1]],"response":{"prompt_token_ids":{{{prompt}}},"choices":[{"token_ids":{{{tokens}}}}]}}
            """;
        h.Store.AppendEvent("a", "0", "model_request", El(Req("[1,2]", "[3]")));
        h.Store.AppendEvent("a", "0", "model_request", El(Req("[1,2,3,4]", "[5]"))); // estende il contesto [1,2,3]
        var raw = h.Store.Events("a");
        Assert.False(raw[0].Data.TryGetProperty("routed_experts", out _));
        Assert.True(raw[1].Data.TryGetProperty("routed_experts", out _));

        var stripped = (await Body(await h.Http.GetAsync("/agl/api/rollouts/a/events?include_routed_experts=false"))).AsArray();
        Assert.All(stripped, e => Assert.Null(e!["data"]!["routed_experts"]));
    }

    [Fact]
    public async Task Routed_experts_survive_when_prompts_are_unknown()
    {
        await using var h = await StartAsync();
        var store = h.Store;
        store.Enqueue([new RolloutCreate("a")]);
        // Upstream che ignora return_token_ids: nessun prompt_token_ids, quindi due prompt non confrontabili.
        store.AppendEvent("a", "0", "model_request", El("""{"routed_experts":[[1]],"response":{"choices":[{"message":{"content":"x"}}]}}"""));
        store.AppendEvent("a", "0", "model_request", El("""{"routed_experts":[[2]],"response":{"choices":[{"message":{"content":"y"}}]}}"""));
        var events = store.Events("a");
        Assert.Equal("[[1]]", Data(events[0])["routed_experts"]!.ToJsonString());
        Assert.Equal("[[2]]", Data(events[1])["routed_experts"]!.ToJsonString());

        // Prompt noto dopo uno sconosciuto: nemmeno qui si confronta con il vuoto.
        store.AppendEvent("a", "0", "model_request", El("""{"routed_experts":[[3]],"response":{"prompt_token_ids":[1,2],"choices":[{"token_ids":[3]}]}}"""));
        Assert.Equal("[[2]]", Data(store.Events("a")[1])["routed_experts"]!.ToJsonString());
    }

    // ── modelli ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task Models_are_upserted_by_model_and_endpoint_and_deleted_all_together()
    {
        await using var h = await StartAsync();
        (await h.Http.PostAsync("/agl/api/models", Json("""[{"model":"m","endpoint":"http://a/v1"},{"model":"m","endpoint":"http://b/v1"}]"""))).EnsureSuccessStatusCode();
        var upd = await h.Http.PostAsync("/agl/api/models", Json("""[{"model":"m","endpoint":"http://a/v1","version":3}]"""));
        Assert.Equal(HttpStatusCode.Created, upd.StatusCode);
        Assert.Equal(2, h.Store.Models().Count);
        Assert.Equal(3, h.Store.Models().Single(m => m.Endpoint == "http://a/v1").Version);
        var del = await h.Http.DeleteAsync("/agl/api/models");
        Assert.Equal("ok", (string?)(await Body(del))["status"]);
        Assert.Empty(h.Store.Models());
    }

    // ── auth ─────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Api_and_proxy_require_the_key_but_healthz_does_not()
    {
        await using var h = await StartAsync();
        var anon = h.App.GetTestClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.PostAsync("/agl/api/rollouts", Json("[]"))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.PostAsync(ProxyUrl("r1"), Json(ChatBody))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.PostAsync("/agl/proxy/pause", Json("{}"))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("/agl/proxy/state")).StatusCode);
        anon.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "wrong");
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("/agl/api/rollouts")).StatusCode);
        var health = await h.App.GetTestClient().GetAsync("/agl/healthz");
        Assert.Equal("ok", (string?)(await Body(health))["status"]);

        Assert.Equal(HttpStatusCode.OK, (await h.Http.GetAsync("/agl/api/rollouts")).StatusCode);
        var apiKey = h.App.GetTestClient();
        apiKey.DefaultRequestHeaders.Add("x-api-key", Key);
        Assert.Equal(HttpStatusCode.OK, (await apiKey.GetAsync("/agl/api/rollouts")).StatusCode);
        Assert.Empty(h.Upstream.Calls); // il proxy non ha inoltrato nulla senza chiave
    }

    [Fact]
    public async Task Empty_key_fails_closed()
    {
        await using var h = await StartAsync(key: "");
        Assert.Equal(HttpStatusCode.NotFound, (await h.Http.GetAsync("/agl/healthz")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await h.Http.GetAsync("/agl/api/rollouts")).StatusCode);
    }

    [Fact]
    public async Task Disabled_feature_maps_no_routes()
    {
        await using var h = await StartAsync(enabled: false);
        Assert.Equal(HttpStatusCode.NotFound, (await h.Http.GetAsync("/agl/healthz")).StatusCode);
    }

    // ── proxy ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Train_proxy_rewrites_params_and_records_one_model_request()
    {
        await using var h = await StartAsync(extra: new() { ["Lightning:DefaultProxy:Train:TopP"] = "0.9" });
        var id = await RunningRolloutAsync(h);
        var r = await h.Http.PostAsync(ProxyUrl(id), Json(ChatBody));
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Equal("4", (string?)(await Body(r))["choices"]![0]!["message"]!["content"]);

        var (url, auth, sent) = Assert.Single(h.Upstream.Calls);
        Assert.Equal("http://upstream.test/v1/chat/completions", url.ToString());
        Assert.Null(auth); // la chiave del gateway non esce
        Assert.Equal(ModelName, (string?)sent["model"]); // il modello dell'agente viene sovrascritto
        Assert.Equal(1.0, (double)sent["temperature"]!);
        Assert.Equal(0.9, (double)sent["top_p"]!);
        Assert.True((bool)sent["return_token_ids"]!);
        Assert.True((bool)sent["logprobs"]!);

        var ev = Assert.Single(h.Store.Events(id));
        Assert.Equal("model_request", ev.EventType);
        var data = Data(ev);
        Assert.Equal(ModelName, (string?)data["model"]);
        Assert.Equal(7, (long)data["model_version"]!);
        Assert.Equal(1.0, (double)data["request"]!["temperature"]!); // body preparato, come l'originale
        Assert.Equal("http://upstream.test/v1", (string?)data["server"]!["endpoint"]);
        Assert.Equal(200, (int)data["http_status"]!);
        Assert.Equal("ok", (string?)data["status"]);
        Assert.Equal(0, (int)data["retry_count"]!);
        Assert.Equal("stop", (string?)data["finish_reason"]);
        Assert.Equal(5, (int)data["usage"]!["total_tokens"]!);
        Assert.Equal(0, h.Pause.State.Inflight);
    }

    [Fact]
    public async Task Val_proxy_uses_val_temperature_and_no_logprobs()
    {
        await using var h = await StartAsync();
        var id = await RunningRolloutAsync(h, isTrain: false);
        (await h.Http.PostAsync(ProxyUrl(id, "val"), Json(ChatBody))).EnsureSuccessStatusCode();
        var sent = Assert.Single(h.Upstream.Calls).Body;
        Assert.Equal(0.7, (double)sent["temperature"]!);
        Assert.Null(sent["logprobs"]);
        Assert.True((bool)sent["return_token_ids"]!);
    }

    [Fact]
    public async Task Proxy_rejects_bad_mode_path_rollout_stream_and_missing_servers()
    {
        await using var h = await StartAsync();
        h.Store.Enqueue([new RolloutCreate("a")]);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await h.Http.PostAsync(ProxyUrl("a"), Json(ChatBody))).StatusCode); // nessun modello registrato
        var id = await RunningRolloutAsync(h);
        Assert.Equal(HttpStatusCode.NotFound, (await h.Http.PostAsync(ProxyUrl(id, "eval"), Json(ChatBody))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await h.Http.PostAsync(ProxyUrl(id, path: "embeddings"), Json(ChatBody))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await h.Http.PostAsync(ProxyUrl("nope"), Json(ChatBody))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await h.Http.PostAsync(ProxyUrl(id), Json("[1]"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await h.Http.PostAsync(ProxyUrl(id), Json("""{"messages":[],"stream":true}"""))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await h.Http.PostAsync(ProxyUrl(id), Json("""{"messages":[],"stream":1}"""))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await h.Http.PostAsync(ProxyUrl(id), Json("""{"messages":[],"stream":"true"}"""))).StatusCode);
        Assert.Empty(h.Upstream.Calls);
        Assert.Empty(h.Store.Events(id));
        Assert.Equal(0, h.Pause.State.Inflight);
    }

    [Fact]
    public async Task Proxy_retries_transient_upstream_errors()
    {
        await using var h = await StartAsync();
        var id = await RunningRolloutAsync(h);
        h.Upstream.Respond = (i, _) => i < 2 ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : FakeUpstream.Ok(FakeUpstream.Completion());
        Assert.Equal(HttpStatusCode.OK, (await h.Http.PostAsync(ProxyUrl(id), Json(ChatBody))).StatusCode);
        Assert.Equal(3, h.Upstream.Calls.Count);
        Assert.Equal(2, (int)Data(Assert.Single(h.Store.Events(id)))["retry_count"]!);

        // Errore permanente (400): nessun ritento, evento con status "error", risposta inoltrata così com'è.
        h.Upstream.Respond = (_, _) => new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("""{"error":{"message":"bad"}}""", Encoding.UTF8, "application/json") };
        var bad = await h.Http.PostAsync(ProxyUrl(id), Json(ChatBody));
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.Equal("bad", (string?)(await Body(bad))["error"]!["message"]);
        Assert.Equal(4, h.Upstream.Calls.Count);
        var errData = Data(h.Store.Events(id)[1]);
        Assert.Equal("error", (string?)errData["status"]);
        Assert.Equal(400, (int)errData["http_status"]!);

        // Sempre 503: dopo 6 tentativi passa l'ultima risposta.
        h.Upstream.Respond = (_, _) => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await h.Http.PostAsync(ProxyUrl(id), Json(ChatBody))).StatusCode);
        Assert.Equal(10, h.Upstream.Calls.Count);
    }

    [Fact]
    public async Task Explicit_non_streaming_requests_are_forwarded()
    {
        await using var h = await StartAsync();
        var id = await RunningRolloutAsync(h);
        (await h.Http.PostAsync(ProxyUrl(id), Json("""{"messages":[],"stream":false}"""))).EnsureSuccessStatusCode();
        (await h.Http.PostAsync(ProxyUrl(id), Json("""{"messages":[],"stream":null}"""))).EnsureSuccessStatusCode();
        Assert.Equal(2, h.Upstream.Calls.Count);
    }

    [Theory]
    [InlineData("text/html", "<html>proxy error</html>")]
    [InlineData("text/event-stream", "data: {}\n\n")]
    [InlineData("application/json", "[1,2]")]
    [InlineData("application/json", "{not json")]
    public async Task Successful_upstream_status_without_a_json_object_is_a_502_and_records_nothing(string mediaType, string body)
    {
        await using var h = await StartAsync();
        var id = await RunningRolloutAsync(h);
        h.Upstream.Respond = (_, _) => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, mediaType) };
        var r = await h.Http.PostAsync(ProxyUrl(id), Json(ChatBody));
        Assert.Equal(HttpStatusCode.BadGateway, r.StatusCode);
        Assert.Contains("non-JSON", (string?)(await Body(r))["detail"]);
        Assert.Single(h.Upstream.Calls); // non è un errore transitorio: nessun ritento
        Assert.Empty(h.Store.Events(id));
        Assert.Equal(0, h.Pause.State.Inflight);
    }

    [Fact]
    public async Task Each_rollout_is_pinned_to_one_endpoint()
    {
        await using var h = await StartAsync();
        string[] endpoints = ["http://a.test/v1", "http://b.test/v1", "http://c.test/v1"];
        await RunningRolloutAsync(h, "r1", true, endpoints);
        for (var i = 0; i < 4; i++) (await h.Http.PostAsync(ProxyUrl("r1"), Json(ChatBody))).EnsureSuccessStatusCode();
        Assert.Single(h.Upstream.Calls.Select(c => c.Url.Host).Distinct());

        var hosts = Enumerable.Range(0, 30).Select(i => h.Store.SelectServer(ModelName, $"x{i}")!.Endpoint).ToHashSet();
        Assert.Equal(3, hosts.Count); // rollout diversi si distribuiscono
    }

    [Fact]
    public async Task Default_endpoint_is_used_when_no_server_is_registered()
    {
        await using var h = await StartAsync(extra: new()
        {
            ["Lightning:DefaultProxy:Endpoint"] = "http://vllm.test/v1",
            ["Lightning:DefaultProxy:ApiKey"] = "upstream-secret",
        });
        h.Store.Enqueue([new RolloutCreate("a")]);
        (await h.Http.PostAsync(ProxyUrl("a"), Json(ChatBody))).EnsureSuccessStatusCode();
        var (url, auth, _) = Assert.Single(h.Upstream.Calls);
        Assert.Equal("http://vllm.test/v1/chat/completions", url.ToString());
        Assert.Equal("upstream-secret", auth!.Parameter);
    }

    [Fact]
    public async Task Routed_experts_go_to_the_event_not_to_the_agent()
    {
        await using var h = await StartAsync();
        var id = await RunningRolloutAsync(h);
        h.Upstream.Respond = (_, _) =>
        {
            var c = FakeUpstream.Completion();
            c["choices"]![0]!["routed_experts"] = new JsonArray(1, 2);
            return FakeUpstream.Ok(c);
        };
        var r = await Body(await h.Http.PostAsync(ProxyUrl(id), Json(ChatBody)));
        Assert.Null(r["choices"]![0]!["routed_experts"]);
        Assert.Equal("[1,2]", Data(Assert.Single(h.Store.Events(id)))["routed_experts"]!.ToJsonString());
    }

    [Fact]
    public async Task Routed_experts_capture_requires_a_single_choice()
    {
        await using var h = await StartAsync(extra: new() { ["Lightning:DefaultProxy:IncludeRoutedExperts"] = "true" });
        var id = await RunningRolloutAsync(h);
        var r = await h.Http.PostAsync(ProxyUrl(id), Json("""{"messages":[],"n":2}"""));
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.Contains("single choice", (string?)(await Body(r))["detail"]);
        Assert.Empty(h.Upstream.Calls);

        (await h.Http.PostAsync(ProxyUrl(id), Json("""{"messages":[],"n":1}"""))).EnsureSuccessStatusCode();
        Assert.True((bool)Assert.Single(h.Upstream.Calls).Body["return_routed_experts"]!);
        // In val gli esperti non si chiedono: n resta libero.
        (await h.Http.PostAsync(ProxyUrl(id, "val"), Json("""{"messages":[],"n":2}"""))).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task Routed_experts_are_removed_from_every_choice()
    {
        await using var h = await StartAsync();
        var id = await RunningRolloutAsync(h);
        h.Upstream.Respond = (_, _) =>
        {
            var c = FakeUpstream.Completion();
            var second = c["choices"]![0]!.DeepClone();
            second["index"] = 1;
            c["choices"]!.AsArray().Add(second);
            c["choices"]![0]!["routed_experts"] = new JsonArray(1, 2);
            c["choices"]![1]!["routed_experts"] = new JsonArray(3, 4);
            return FakeUpstream.Ok(c);
        };
        var r = await Body(await h.Http.PostAsync(ProxyUrl(id), Json(ChatBody)));
        Assert.All(r["choices"]!.AsArray(), c => Assert.False(c!.AsObject().ContainsKey("routed_experts")));
        var data = Data(Assert.Single(h.Store.Events(id)));
        Assert.Equal("[1,2]", data["routed_experts"]!.ToJsonString()); // quelli della prima choice, allineati a token_ids
        Assert.All(data["response"]!["choices"]!.AsArray(), c => Assert.False(c!.AsObject().ContainsKey("routed_experts")));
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
    public async Task Pause_rejects_new_requests_reports_inflight_and_resume_restores()
    {
        await using var h = await StartAsync();
        var id = await RunningRolloutAsync(h);
        h.Upstream.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inflight = h.Http.PostAsync(ProxyUrl(id), Json(ChatBody));
        await h.Upstream.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Come il trainer: pause (risposta immediata con gli in-flight), poi poll di /proxy/state fino a 0.
        var paused = await Body(await h.Http.PostAsync("/agl/proxy/pause", Json("""{"reason":"rollout_done step=1","retry_after_seconds":7}""")));
        Assert.True((bool)paused["paused"]!);
        Assert.Equal(1, (int)paused["inflight"]!);
        Assert.Equal("rollout_done step=1", (string?)paused["reason"]);

        var rejected = await h.Http.PostAsync(ProxyUrl(id), Json(ChatBody));
        Assert.Equal(HttpStatusCode.TooManyRequests, rejected.StatusCode);
        Assert.Equal("7", rejected.Headers.GetValues("Retry-After").Single());
        Assert.Equal("true", rejected.Headers.GetValues("X-Agl-Paused").Single());
        Assert.Equal("gateway paused", (string?)(await Body(rejected))["error"]);

        h.Upstream.Gate.SetResult();
        Assert.Equal(HttpStatusCode.OK, (await inflight).StatusCode);
        Assert.Equal(0, (int)(await Body(await h.Http.GetAsync("/agl/proxy/state")))["inflight"]!);

        h.Upstream.Gate = null;
        var resumed = await Body(await h.Http.PostAsync("/agl/proxy/resume", null));
        Assert.False((bool)resumed["paused"]!);
        Assert.Null(resumed["reason"]);
        Assert.Equal(HttpStatusCode.OK, (await h.Http.PostAsync(ProxyUrl(id), Json(ChatBody))).StatusCode);
        Assert.Equal(2, h.Store.Events(id).Count); // in volo + dopo resume; il rifiutato non conta
    }

    // ── wiring nel server vero (Program.cs, Postgres) ───────────────────────

    [Fact]
    public async Task Program_maps_lightning_outside_user_auth_and_status_pages()
    {
        await using var app = new TestApp(new() { ["Lightning:Enabled"] = "true", ["Lightning:Key"] = Key });
        using var anon = app.CreateClient(new() { AllowAutoRedirect = false });
        Assert.Equal(HttpStatusCode.OK, (await anon.GetAsync("/agl/healthz")).StatusCode);
        // 401 vero, non redirect al login né pagina /not-found
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("/agl/api/rollouts")).StatusCode);

        using var http = app.CreateClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Key);
        Assert.Equal(HttpStatusCode.Created, (await http.PostAsync("/agl/api/rollouts", Json("""[{"rollout_id":"p1","input":null}]"""))).StatusCode);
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

    // Abilitato ma senza chiave: non si monta nulla (fail closed), invece di /agl aperto a chiunque.
    [Fact]
    public async Task Program_with_lightning_enabled_but_no_key_maps_nothing()
    {
        await using var app = new TestApp(new() { ["Lightning:Enabled"] = "true" });
        using var anon = app.CreateClient(new() { AllowAutoRedirect = false });
        Assert.Equal(HttpStatusCode.NotFound, (await anon.GetAsync("/agl/healthz")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await anon.GetAsync("/agl/api/rollouts")).StatusCode);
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

    static RolloutCreate ShRollout(string id, int timeout = 3600, Dictionary<string, string>? envMap = null, string agent = "sh", string? input = null) =>
        new(id, input is null ? null : El(input), Config: new RolloutConfig(timeout, new LocalRolloutConfig(agent, envMap)));

    [Fact]
    public async Task Controller_runs_agent_with_protocol_env_and_without_server_secrets()
    {
        if (OperatingSystem.IsWindows()) return;
        var outFile = Path.Combine(Path.GetTempPath(), $"agl-{Guid.NewGuid():N}.txt");
        Environment.SetEnvironmentVariable("AGL_TEST_SERVER_SECRET", "leak");
        try
        {
            await using var h = await StartAsync(extra: ControllerSettings(
                """printf '%s|%s|%s|%s|%s|%s|%s|%s' "$AGL_OPENAI_BASE_URL" "$AGL_EVENT_URL" "$AGL_KEY" "$AGL_INPUT" "${AGL_TEST_SERVER_SECRET:-none}" "$QUESTION" "$WHOLE" "$OPENAI_BASE_URL" > "$OUT" """));
            h.Store.Enqueue([ShRollout("c1", input: """{"q":{"text":"2+2"},"list":[10,20]}""", envMap: new()
            {
                ["OUT"] = outFile,              // letterale
                ["QUESTION"] = "input.q.text",  // path nell'input
                ["WHOLE"] = "input.q",          // non stringa → JSON
                ["AGL_KEY"] = "override",       // ignorato: le variabili del protocollo non si sovrascrivono
            })]);

            var r = await WaitTerminal(h, "c1");
            Assert.Equal(RolloutState.Succeeded, r.Status.State);
            Assert.Equal("0", r.Status.LastAttemptId);
            var parts = (await File.ReadAllTextAsync(outFile)).Split('|');
            Assert.Equal("http://gateway.test/agl/proxy/rollout/c1/attempt/0/mode/train/openai/v1", parts[0]);
            Assert.Equal("http://gateway.test/agl/api/rollouts/c1/attempt/0/events", parts[1]);
            Assert.Equal(Key, parts[2]);
            Assert.Equal("""{"q":{"text":"2+2"},"list":[10,20]}""", parts[3]);
            Assert.Equal("none", parts[4]); // ambiente del server non ereditato
            Assert.Equal("2+2", parts[5]);
            Assert.Equal("""{"text":"2+2"}""", parts[6]);
            Assert.Equal(parts[0], parts[7]);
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
        h.Store.Enqueue([ShRollout("c1")]);
        var r = await WaitTerminal(h, "c1");
        Assert.Equal(RolloutState.Failed, r.Status.State);
        Assert.StartsWith("subprocess exited with code 3", r.Status.ErrorMessage);
        Assert.Contains("boom", r.Status.ErrorMessage);
    }

    [Fact]
    public async Task Controller_kills_agent_on_timeout()
    {
        if (OperatingSystem.IsWindows()) return;
        await using var h = await StartAsync(extra: ControllerSettings("sleep 30"));
        h.Store.Enqueue([ShRollout("c1", timeout: 1)]);
        var r = await WaitTerminal(h, "c1");
        Assert.Equal(RolloutState.Failed, r.Status.State);
        Assert.Equal("local subprocess timed out", r.Status.ErrorMessage);
    }

    [Fact]
    public async Task Controller_fails_bad_configs_and_stays_alive()
    {
        if (OperatingSystem.IsWindows()) return;
        await using var h = await StartAsync(extra: ControllerSettings("exit 0"));
        h.Store.Enqueue([
            ShRollout("unknown", agent: "rm -rf /"),
            new RolloutCreate("missing", Config: new RolloutConfig()),
            ShRollout("badpath", envMap: new() { ["X"] = "input.nope" }, input: "{}"),
            ShRollout("python", agent: "evil.module:Agent"), // nessun PythonExecutable/AllowedAgentModules
        ]);
        Assert.Contains("non ammesso", (await WaitTerminal(h, "unknown")).Status.ErrorMessage);
        Assert.Equal("local subprocess spawn failed: invalid rollout config: missing config.local.agent_class", (await WaitTerminal(h, "missing")).Status.ErrorMessage);
        Assert.Equal("local subprocess spawn failed: local.env_map path not found: input.nope", (await WaitTerminal(h, "badpath")).Status.ErrorMessage);
        Assert.Contains("non ammesso", (await WaitTerminal(h, "python")).Status.ErrorMessage);

        h.Store.Enqueue([ShRollout("good")]);
        Assert.Equal(RolloutState.Succeeded, (await WaitTerminal(h, "good")).Status.State);
    }

    [Fact]
    public async Task Controller_runs_python_agent_classes_only_from_allowed_modules()
    {
        if (OperatingSystem.IsWindows()) return;
        var outFile = Path.Combine(Path.GetTempPath(), $"agl-{Guid.NewGuid():N}.txt");
        var fakePython = Path.Combine(Path.GetTempPath(), $"agl-python-{Guid.NewGuid():N}.sh");
        try
        {
            // Un finto "python" che registra gli argomenti: verifica comando e allowlist senza dipendere da Python.
            await File.WriteAllTextAsync(fakePython, $"#!/bin/sh\nprintf '%s\\n' \"$@\" > {outFile}\n");
            File.SetUnixFileMode(fakePython, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var settings = ControllerSettings("exit 0");
            settings["Lightning:Controller:PythonExecutable"] = fakePython;
            settings["Lightning:Controller:AllowedAgentModules:0"] = "examples.calc_x";
            await using var h = await StartAsync(extra: settings);

            h.Store.Enqueue([ShRollout("ok", agent: "examples.calc_x.agent:CalcAgent"), ShRollout("prefix", agent: "examples.calc_xevil:Agent")]);
            Assert.Equal(RolloutState.Succeeded, (await WaitTerminal(h, "ok")).Status.State);
            var args = await File.ReadAllLinesAsync(outFile);
            Assert.Equal("-c", args[0]);
            Assert.Contains("_run_local_reconciler_worker", args[1]);
            Assert.Equal("examples.calc_x.agent:CalcAgent", args[2]);
            Assert.Contains("non ammesso", (await WaitTerminal(h, "prefix")).Status.ErrorMessage);
        }
        finally
        {
            File.Delete(outFile);
            File.Delete(fakePython);
        }
    }

    [Fact]
    public async Task Controller_stop_fails_running_rollouts()
    {
        if (OperatingSystem.IsWindows()) return;
        var h = await StartAsync(extra: ControllerSettings("sleep 30"));
        h.Store.Enqueue([ShRollout("c1")]);
        await WaitUntil(() => h.Store.Get("c1")!.Status.State == RolloutState.Running);
        var store = h.Store;
        await h.DisposeAsync();
        var r = store.Get("c1")!;
        Assert.Equal(RolloutState.Failed, r.Status.State);
        Assert.Equal("local controller shutdown", r.Status.ErrorMessage);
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
