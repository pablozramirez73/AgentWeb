using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;

namespace AgentWeb.Web.Lightning;

// Proxy OpenAI-compatibile per gli agenti (server/proxy.py + routes/proxy.py dell'originale): instrada sul modello
// configurato, forza i parametri di campionamento del modo (train/val), chiede token id (e in train logprobs),
// ritenta gli errori transitori dell'upstream e registra ogni risposta come evento model_request del rollout/attempt nel path.
public sealed class LightningProxy(
    LightningStore store,
    ProxyPauseState pause,
    IHttpClientFactory http,
    IOptions<LightningOptions> options,
    ILogger<LightningProxy> log)
{
    public const string HttpClientName = "agl-upstream";
    public const int ClientClosedRequest = 499;

    static readonly HashSet<string> UpstreamPaths = ["chat/completions", "completions"];

    public async Task<IResult> ForwardAsync(HttpContext ctx, string rolloutId, string attemptId, string mode, string upstreamPath)
    {
        var ct = ctx.RequestAborted;
        if (mode is not ("train" or "val")) return Problem(404, $"Unsupported proxy mode: {mode}");
        if (!UpstreamPaths.Contains(upstreamPath)) return Problem(404, $"Unsupported upstream path: {upstreamPath}");
        if (!RolloutLifecycle.IdPattern().IsMatch(attemptId)) return Problem(400, "attempt_id non valido.");
        if (store.Get(rolloutId) is null) return Problem(404, $"Rollout not found: {rolloutId}");

        JsonObject body;
        try
        {
            using var reader = new StreamReader(ctx.Request.Body, Encoding.UTF8);
            var raw = await reader.ReadToEndAsync(ct);
            var parsed = raw.Length == 0 ? new JsonObject() : JsonNode.Parse(raw);
            if (parsed is not JsonObject o) return Problem(400, "Request body must be a JSON object");
            body = o;
        }
        catch (JsonException) { return Problem(400, "Invalid JSON in request body"); }

        var o2 = options.Value;
        var modelName = o2.DefaultProxy.ModelName;
        var server = store.SelectServer(modelName, rolloutId)
            ?? (string.IsNullOrEmpty(o2.DefaultProxy.Endpoint) ? null : new ModelEndpoint(modelName, o2.DefaultProxy.Endpoint));
        if (server is null) return Problem(503, $"No servers available for model '{modelName}'");

        JsonObject prepared;
        try { prepared = PrepareBody(body, mode, o2.DefaultProxy); }
        catch (ArgumentException ex) { return Problem(400, ex.Message); }

        if (pause.TryEnter() is { } paused)
        {
            ctx.Response.Headers.RetryAfter = paused.RetryAfterSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
            ctx.Response.Headers["X-Agl-Paused"] = "true";
            return Results.Json(new JsonObject { ["error"] = "gateway paused", ["reason"] = paused.Reason }, statusCode: 429);
        }
        try
        {
            if (StreamRequested(prepared["stream"]))
                return Problem(400, "Streaming responses are not supported: stream must be false or omitted");
            return await SendAsync(rolloutId, attemptId, upstreamPath, prepared, server, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Agente disconnesso: richiesta upstream e ritenti annullati dal token, nessun evento, slot rilasciato nel finally.
            log.LogInformation("Proxy: agente disconnesso, richiesta annullata ({RolloutId}/{AttemptId})", rolloutId, attemptId);
            return Results.StatusCode(ClientClosedRequest);
        }
        finally
        {
            pause.Exit();
        }
    }

    public static JsonObject PrepareBody(JsonObject body, string mode, DefaultProxyOptions o)
    {
        var sampling = mode == "train" ? o.Train : o.Val;
        var prepared = body.DeepClone().AsObject();
        prepared["model"] = o.ModelName;
        prepared["temperature"] = sampling.Temperature;
        prepared["return_token_ids"] = true;
        if (sampling.TopP is { } topP) prepared["top_p"] = topP;
        if (sampling.TopK is { } topK) prepared["top_k"] = topK;
        if (sampling.MinP is { } minP) prepared["min_p"] = minP;
        if (mode != "train") return prepared;

        if (o.IncludeLogProbs) prepared["logprobs"] = true;
        if (o.IncludeRoutedExperts)
        {
            // Il formato triplet e l'evento portano gli esperti di una sola choice (la prima, come token_ids e logprobs).
            if (ChoiceCount(prepared) != 1)
                throw new ArgumentException("Routed experts capture requires a single choice (n = 1)");
            prepared["return_routed_experts"] = true;
        }
        if (o.ScoreCentering.Enabled)
        {
            if (sampling.Temperature <= 0 || ChoiceCount(prepared) != 1)
                throw new ArgumentException("SC capture requires positive temperature and a single choice");
            prepared["return_score_centering"] = true;
            prepared["logprobs"] = true;
            prepared["top_logprobs"] = o.ScoreCentering.TopLogprobsNum;
            prepared["min_p"] = 0;
            prepared["presence_penalty"] = 0;
            prepared["frequency_penalty"] = 0;
            prepared["repetition_penalty"] = 1;
        }
        return prepared;
    }

    static int ChoiceCount(JsonObject body) => body["n"] is JsonValue nv && nv.TryGetValue<int>(out var n) ? n : 1;

    // Qualunque valore diverso da assente/null/false chiede lo streaming (1, "true", ... compresi): solo risposte JSON intere.
    static bool StreamRequested(JsonNode? stream) =>
        stream is not null && stream.GetValueKind() is not (JsonValueKind.False or JsonValueKind.Null);

    async Task<IResult> SendAsync(string rolloutId, string attemptId, string upstreamPath, JsonObject prepared, ModelEndpoint server, CancellationToken ct)
    {
        var o = options.Value;
        var client = http.CreateClient(HttpClientName);
        var url = $"{server.Endpoint.TrimEnd('/')}/{upstreamPath}";
        var payload = prepared.ToJsonString();
        var maxAttempts = Math.Max(1, o.UpstreamMaxAttempts);
        var sw = Stopwatch.StartNew();

        for (var attempt = 0; ; attempt++)
        {
            var last = attempt == maxAttempts - 1;
            using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(payload, Encoding.UTF8, "application/json") };
            // La chiave del gateway non arriva mai all'upstream; solo quella dell'upstream, se configurata.
            if (!string.IsNullOrEmpty(o.DefaultProxy.ApiKey) && server.Endpoint == o.DefaultProxy.Endpoint)
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", o.DefaultProxy.ApiKey);

            HttpResponseMessage resp;
            try
            {
                resp = await client.SendAsync(req, ct);
            }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested)
            {
                if (last) return Problem(504, "Upstream model server timed out");
                await RetryDelay(attempt, "timeout", ct);
                continue;
            }
            catch (HttpRequestException ex)
            {
                if (last) return Problem(502, "Upstream model server request failed");
                await RetryDelay(attempt, $"transport error: {ex.Message}", ct);
                continue;
            }

            using (resp)
            {
                var status = (int)resp.StatusCode;
                if (IsRetryable(status) && !last)
                {
                    await RetryDelay(attempt, $"status {status}", ct);
                    continue;
                }

                var latencyMs = sw.Elapsed.TotalMilliseconds;
                var responseBody = await ReadJsonObject(resp, ct);
                if (responseBody is null)
                {
                    // Un 2xx senza oggetto JSON non è un completamento: niente evento "ok" con risposta vuota.
                    if (status < 400)
                    {
                        log.LogWarning("Proxy: l'upstream ha risposto {Status} con un body non JSON ({MediaType}) per {RolloutId}/{AttemptId}",
                            status, resp.Content.Headers.ContentType?.MediaType ?? "-", rolloutId, attemptId);
                        return Problem(502, "Upstream model server returned a non-JSON body");
                    }
                    responseBody = new JsonObject(); // errore upstream senza body JSON: lo stato passa all'agente, l'evento resta "error"
                }
                var routedExperts = PopRoutedExperts(responseBody);
                Record(rolloutId, attemptId, prepared, responseBody, server, latencyMs, status, attempt, routedExperts);
                return Results.Json(responseBody, statusCode: status);
            }
        }
    }

    static bool IsRetryable(int status) => status is 408 or 409 or 429 || status >= 500;

    async Task RetryDelay(int attempt, string reason, CancellationToken ct)
    {
        var o = options.Value;
        var delay = Math.Min(o.UpstreamRetryBaseSeconds * Math.Pow(2, attempt), o.UpstreamRetryCapSeconds) * (0.75 + Random.Shared.NextDouble() * 0.5);
        log.LogWarning("Proxy: ritento l'upstream (tentativo {Attempt}/{Max}, attesa {Delay:F3}s): {Reason}", attempt + 1, o.UpstreamMaxAttempts, delay, reason);
        await Task.Delay(TimeSpan.FromSeconds(delay), ct);
    }

    // Corpo JSON dell'upstream; null se il content-type non è JSON o il JSON non è un oggetto.
    static async Task<JsonObject?> ReadJsonObject(HttpResponseMessage resp, CancellationToken ct)
    {
        if (resp.Content.Headers.ContentType?.MediaType?.StartsWith("application/json", StringComparison.OrdinalIgnoreCase) != true)
            return null;
        try { return JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct)) as JsonObject; }
        catch (JsonException) { return null; }
    }

    // routed_experts (MoE) va nell'evento, non all'agente: tolto da tutte le choice, nell'evento quello della prima
    // che lo porta (con n = 1 imposto da PrepareBody è l'unica).
    static JsonNode? PopRoutedExperts(JsonObject responseBody)
    {
        if (responseBody["choices"] is not JsonArray choices) return null;
        JsonNode? first = null;
        foreach (var choice in choices)
            if (choice is JsonObject c && c.TryGetPropertyValue("routed_experts", out var re))
            {
                c.Remove("routed_experts");
                first ??= re;
            }
        return first;
    }

    void Record(string rolloutId, string attemptId, JsonObject request, JsonObject response, ModelEndpoint server,
        double latencyMs, int httpStatus, int retryCount, JsonNode? routedExperts)
    {
        var data = new JsonObject
        {
            ["model"] = server.Model,
            ["model_version"] = server.Version,
            ["request"] = request.DeepClone(),
            ["response"] = response.DeepClone(),
            ["server"] = new JsonObject { ["model"] = server.Model, ["endpoint"] = server.Endpoint, ["version"] = server.Version },
            ["latency_ms"] = latencyMs,
            ["http_status"] = httpStatus,
            ["status"] = httpStatus < 400 ? "ok" : "error",
            ["retry_count"] = retryCount,
            ["routed_experts"] = routedExperts,
            ["usage"] = response["usage"] is JsonObject usage ? usage.DeepClone() : null,
            ["finish_reason"] = response["choices"] is JsonArray { Count: > 0 } cs && cs[0] is JsonObject c0
                && c0["finish_reason"] is JsonValue fr && fr.TryGetValue<string>(out var reason) && reason.Length > 0 ? reason : null,
        };
        try
        {
            store.AppendEvent(rolloutId, attemptId, LightningTriplets.ModelRequest, JsonSerializer.SerializeToElement(data));
        }
        catch (Exception ex) when (ex is KeyNotFoundException or RolloutConflictException)
        {
            // Rollout cancellato nel frattempo o limite eventi: la risposta all'agente parte comunque.
            log.LogWarning("Proxy: model_request non registrato per {RolloutId}/{AttemptId}: {Reason}", rolloutId, attemptId, ex.Message);
        }
    }

    static IResult Problem(int status, string detail) => Results.Problem(detail: detail, statusCode: status);
}
