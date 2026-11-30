using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;

namespace AgentWeb.Web.Lightning;

// Proxy OpenAI-compatibile per gli agenti: inoltra all'upstream, forza i parametri del modo (train/val),
// chiede token id e logprobs e registra ogni chiamata completata come evento model_request del rollout/attempt nel path.
public sealed class LightningProxy(
    LightningStore store,
    ProxyPauseState pause,
    IHttpClientFactory http,
    IOptions<LightningOptions> options,
    ILogger<LightningProxy> log)
{
    public const string HttpClientName = "agl-upstream";
    public const string ModelRequestEvent = "model_request";

    static readonly HashSet<string> CompletionPaths = ["chat/completions", "completions"];

    public async Task<IResult> ForwardAsync(HttpContext ctx, string rolloutId, string attemptId, string mode, string upstreamPath)
    {
        var ct = ctx.RequestAborted;
        if (mode is not ("train" or "val")) return Problem(400, "mode deve essere train o val.");
        if (!RolloutLifecycle.IdPattern().IsMatch(attemptId)) return Problem(400, "attempt_id non valido.");
        if (upstreamPath.Contains("..", StringComparison.Ordinal)) return Problem(400, "Path upstream non valido.");

        var rollout = store.Get(rolloutId);
        if (rollout is null) return Problem(404, $"Rollout {rolloutId} inesistente.");
        if (RolloutLifecycle.IsTerminal(rollout.Status.State)) return Problem(409, $"Rollout {rolloutId} già terminato.");

        JsonObject body;
        try
        {
            body = await JsonNode.ParseAsync(ctx.Request.Body, cancellationToken: ct) as JsonObject
                ?? throw new JsonException("Il body deve essere un oggetto JSON.");
        }
        catch (JsonException ex) { return Problem(400, ex.Message); }

        if (body["model"] is not JsonValue mv || !mv.TryGetValue<string>(out var model) || model.Length == 0)
            return Problem(400, "Campo model mancante o non stringa.");
        var target = Resolve(model);
        if (target is null) return Problem(404, $"model not found: {model}");

        if (!pause.TryEnter())
        {
            ctx.Response.Headers.RetryAfter = "1";
            return Problem(503, "Gateway in pausa per l'aggiornamento dei pesi: riprova.");
        }
        try
        {
            return await SendAsync(ctx, rolloutId, attemptId, mode, upstreamPath, body, model, target, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Client disconnesso: richiesta upstream annullata dal token, nessun evento, slot rilasciato nel finally.
            log.LogInformation("Proxy: client disconnesso, rollout {RolloutId}/{AttemptId}", rolloutId, attemptId);
            return Results.Empty;
        }
        finally
        {
            pause.Exit();
        }
    }

    sealed record Target(string Endpoint, long Version, string? ApiKey);

    Target? Resolve(string model)
    {
        if (store.ResolveModel(model) is { } m) return new Target(m.Endpoint, m.Version, null);
        var d = options.Value.DefaultProxy;
        return d.ModelName == model && !string.IsNullOrEmpty(d.Endpoint) ? new Target(d.Endpoint, 0, d.ApiKey) : null;
    }

    async Task<IResult> SendAsync(HttpContext ctx, string rolloutId, string attemptId, string mode, string upstreamPath,
        JsonObject body, string model, Target target, CancellationToken ct)
    {
        var o = options.Value;
        var original = body.DeepClone();
        var adjusted = new JsonObject();
        if (CompletionPaths.Contains(upstreamPath))
        {
            Set(body, adjusted, "temperature", mode == "train" ? o.TrainTemperature : o.ValTemperature);
            // chat: logprobs booleano; completions legacy: numero di top-logprobs.
            Set(body, adjusted, "logprobs", upstreamPath == "chat/completions" ? JsonValue.Create(true) : JsonValue.Create(1));
            Set(body, adjusted, "return_token_ids", true); // vLLM: token id di prompt e risposta per il trainer
        }
        var stream = body["stream"]?.GetValueKind() == JsonValueKind.True;

        using var req = new HttpRequestMessage(HttpMethod.Post, $"{target.Endpoint.TrimEnd('/')}/{upstreamPath}")
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        // La chiave del gateway (Authorization/x-api-key dell'agente) non arriva mai all'upstream.
        if (!string.IsNullOrEmpty(target.ApiKey)) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", target.ApiKey);

        var client = http.CreateClient(HttpClientName);
        var sw = Stopwatch.StartNew();
        HttpResponseMessage resp;
        try
        {
            resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch (HttpRequestException ex)
        {
            Record(rolloutId, attemptId, model, target, original, adjusted, null, sw, 502, "error", ex.Message);
            return Problem(502, "Upstream non raggiungibile.");
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            Record(rolloutId, attemptId, model, target, original, adjusted, null, sw, 504, "error", "upstream timeout");
            return Problem(504, "Timeout dell'upstream.");
        }

        using (resp)
        {
            var status = (int)resp.StatusCode;
            ctx.Response.StatusCode = status;
            if (resp.Content.Headers.ContentType is { } contentType) ctx.Response.ContentType = contentType.ToString();

            // Copia verso l'agente mentre si cattura (fino al limite) quello che finirà nell'evento.
            await using var upstream = await resp.Content.ReadAsStreamAsync(ct);
            using var captured = new MemoryStream();
            var buffer = new byte[16 * 1024];
            var truncated = false;
            int n;
            while ((n = await upstream.ReadAsync(buffer, ct)) > 0)
            {
                await ctx.Response.Body.WriteAsync(buffer.AsMemory(0, n), ct);
                if (stream) await ctx.Response.Body.FlushAsync(ct);
                if (captured.Length + n <= o.MaxCapturedResponseBytes) captured.Write(buffer, 0, n);
                else truncated = true;
            }

            var raw = Encoding.UTF8.GetString(captured.GetBuffer(), 0, (int)captured.Length);
            var ok = resp.IsSuccessStatusCode;
            Record(rolloutId, attemptId, model, target, original, adjusted, ParseResponse(raw, stream, truncated), sw, status,
                ok ? "success" : "error", ok ? null : $"upstream HTTP {status}");
            return Results.Empty;
        }
    }

    static void Set(JsonObject body, JsonObject adjusted, string key, JsonNode? value)
    {
        body[key] = value;
        adjusted[key] = value?.DeepClone();
    }

    static JsonNode? ParseResponse(string raw, bool stream, bool truncated)
    {
        if (stream || truncated) return new JsonObject { ["raw"] = raw, ["stream"] = stream, ["truncated"] = truncated };
        try { return JsonNode.Parse(raw); }
        catch (JsonException) { return new JsonObject { ["raw"] = raw }; }
    }

    void Record(string rolloutId, string attemptId, string model, Target target, JsonNode request, JsonObject adjusted,
        JsonNode? response, Stopwatch sw, int httpStatus, string status, string? error)
    {
        var data = new JsonObject
        {
            ["model"] = model,
            ["model_version"] = target.Version,
            ["request"] = request,
            ["adjusted_params"] = adjusted,
            ["response"] = response,
            ["latency_ms"] = Math.Round(sw.Elapsed.TotalMilliseconds, 1),
            ["http_status"] = httpStatus,
            ["status"] = status,
            ["retry_count"] = 0,
            ["usage"] = response?["usage"]?.DeepClone(),
            ["finish_reason"] = response?["choices"]?[0]?["finish_reason"]?.DeepClone(),
            ["error"] = error,
        };
        try
        {
            store.AppendEvent(rolloutId, attemptId, ModelRequestEvent, JsonSerializer.SerializeToElement(data));
        }
        catch (Exception ex) when (ex is KeyNotFoundException or RolloutConflictException)
        {
            // Rollout cancellato o limite eventi: la risposta all'agente è già partita, si logga e basta.
            log.LogWarning("Proxy: evento model_request non registrato per {RolloutId}/{AttemptId}: {Reason}", rolloutId, attemptId, ex.Message);
        }
    }

    static IResult Problem(int status, string detail) => Results.Problem(detail: detail, statusCode: status);
}
