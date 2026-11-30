using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace AgentWeb.Web.Lightning;

// Gateway per il training RL di agenti esterni (protocollo Agent Lightning) sotto /agl:
//   /agl/healthz                                    senza auth
//   /agl/api/...                                    rollouts, eventi, modelli, pause/resume/state
//   /agl/proxy/rollout/{r}/attempt/{a}/mode/{m}/openai/v1/{path}   base URL OpenAI-compatibile per l'agente
// Autenticazione: chiave unica Lightning:Key (Authorization: Bearer o x-api-key), separata dagli utenti di AgentWeb.
// Stato in memoria: una sola replica deve servire /agl (con Redis e più repliche, instradare /agl sempre alla stessa).
public static class LightningEndpoints
{
    public const string Prefix = "/agl";

    public static IServiceCollection AddLightning(this IServiceCollection services, IConfiguration config)
    {
        services.Configure<LightningOptions>(config.GetSection(LightningOptions.Section));
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<LightningStore>();
        services.AddSingleton<ProxyPauseState>();
        services.AddSingleton<LightningProxy>();
        services.AddHttpClient(LightningProxy.HttpClientName, (sp, c) =>
            c.Timeout = TimeSpan.FromSeconds(sp.GetRequiredService<IOptions<LightningOptions>>().Value.UpstreamTimeoutSeconds));
        services.AddHostedService<LocalRolloutController>(); // no-op se Lightning:Controller:Enabled è false
        return services;
    }

    public static void MapLightning(this IEndpointRouteBuilder app)
    {
        var options = app.ServiceProvider.GetRequiredService<IOptions<LightningOptions>>().Value;
        if (!options.Enabled) return;
        var log = app.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("AgentWeb.Lightning");
        if (string.IsNullOrEmpty(options.Key))
            log.LogWarning("Lightning:Key non impostata — autenticazione di /agl disattivata. Non usare in produzione.");

        var root = app.MapGroup(Prefix).AllowAnonymous().ExcludeFromDescription(); // auth propria, non quella degli utenti
        root.MapGet("/healthz", () => Results.Ok("ok"));

        var api = root.MapGroup("/api").AddEndpointFilter(RequireKey).AddEndpointFilter(MapErrors);
        MapRollouts(api);
        MapEvents(api);
        MapModels(api);
        MapManagement(api);

        root.MapPost("/proxy/rollout/{rolloutId}/attempt/{attemptId}/mode/{mode}/openai/v1/{**upstreamPath}",
                (HttpContext ctx, string rolloutId, string attemptId, string mode, string upstreamPath, LightningProxy proxy) =>
                    proxy.ForwardAsync(ctx, rolloutId, attemptId, mode, upstreamPath))
            .AddEndpointFilter(RequireKey);
    }

    static void MapRollouts(RouteGroupBuilder api)
    {
        // Accetta un oggetto o una lista; risponde sempre con la lista (201).
        api.MapPost("/rollouts", async (HttpRequest req, LightningStore store) =>
        {
            using var doc = await JsonDocument.ParseAsync(req.Body, cancellationToken: req.HttpContext.RequestAborted);
            var items = doc.RootElement.ValueKind == JsonValueKind.Array
                ? doc.RootElement.Deserialize<List<RolloutCreate>>(LightningJson.Options)!
                : [doc.RootElement.Deserialize<RolloutCreate>(LightningJson.Options)!];
            if (items.Count is 0 or > 10_000) throw new ArgumentException("Da 1 a 10000 rollout per richiesta.");
            // Input clonati: il documento della richiesta viene liberato a fine handler.
            var created = store.Enqueue(items.Select(i => i with { Input = i.Input?.Clone() }).ToList());
            return Results.Json(created, LightningJson.Options, statusCode: StatusCodes.Status201Created);
        });

        api.MapGet("/rollouts", (HttpRequest req, LightningStore store, int? limit) =>
            Results.Json(store.List(ParseStates(req.Query["state_in"]), limit), LightningJson.Options));

        api.MapGet("/rollouts/terminal", (LightningStore store, int? after, int? limit) =>
            Results.Json(store.Terminal(after ?? 0, limit ?? 100), LightningJson.Options));

        api.MapGet("/rollouts/{rolloutId}", (string rolloutId, LightningStore store) =>
            store.Get(rolloutId) is { } r ? Results.Json(r, LightningJson.Options) : NotFound(rolloutId));

        api.MapPatch("/rollouts/{rolloutId}", async (string rolloutId, HttpRequest req, LightningStore store) =>
        {
            var patch = await Read<RolloutPatch>(req);
            return Results.Json(store.Patch(rolloutId, patch.Status), LightningJson.Options);
        });

        api.MapDelete("/rollouts/{rolloutId}", (string rolloutId, LightningStore store) =>
            store.Delete(rolloutId) ? Results.NoContent() : NotFound(rolloutId));
    }

    static void MapEvents(RouteGroupBuilder api)
    {
        // Un evento o una lista; il timestamp lo assegna lo store.
        api.MapPost("/rollouts/{rolloutId}/attempt/{attemptId}/events", async (string rolloutId, string attemptId, HttpRequest req, LightningStore store) =>
        {
            using var doc = await JsonDocument.ParseAsync(req.Body, cancellationToken: req.HttpContext.RequestAborted);
            var items = doc.RootElement.ValueKind == JsonValueKind.Array
                ? doc.RootElement.Deserialize<List<EventCreate>>(LightningJson.Options)!
                : [doc.RootElement.Deserialize<EventCreate>(LightningJson.Options)!];
            var stored = items.Select(e => store.AppendEvent(rolloutId, attemptId, e.EventType, e.Data)).ToList();
            return Results.Json(stored, LightningJson.Options, statusCode: StatusCodes.Status201Created);
        });

        api.MapGet("/rollouts/{rolloutId}/events", (string rolloutId, string? attemptId, LightningStore store) =>
            Results.Json(store.Events(rolloutId, attemptId), LightningJson.Options));
    }

    static void MapModels(RouteGroupBuilder api)
    {
        api.MapPost("/models", async (HttpRequest req, LightningStore store) =>
        {
            using var doc = await JsonDocument.ParseAsync(req.Body, cancellationToken: req.HttpContext.RequestAborted);
            var items = doc.RootElement.ValueKind == JsonValueKind.Array
                ? doc.RootElement.Deserialize<List<ModelEndpoint>>(LightningJson.Options)!
                : [doc.RootElement.Deserialize<ModelEndpoint>(LightningJson.Options)!];
            return Results.Json(store.RegisterModels(items), LightningJson.Options, statusCode: StatusCodes.Status201Created);
        });
        api.MapGet("/models", (LightningStore store) => Results.Json(store.Models(), LightningJson.Options));
        // Senza ?model= rimuove tutte le registrazioni.
        api.MapDelete("/models", (string? model, LightningStore store) =>
        {
            store.DeleteModels(model);
            return Results.NoContent();
        });
    }

    static void MapManagement(RouteGroupBuilder api)
    {
        api.MapPost("/pause", async (ProxyPauseState pause, IOptions<LightningOptions> o, double? timeoutSeconds, CancellationToken ct) =>
            Results.Json(await pause.PauseAsync(TimeSpan.FromSeconds(timeoutSeconds ?? o.Value.PauseDrainTimeoutSeconds), ct), LightningJson.Options));
        api.MapPost("/resume", (ProxyPauseState pause) =>
        {
            pause.Resume();
            return Results.Json(pause.State, LightningJson.Options);
        });
        api.MapGet("/state", (ProxyPauseState pause) => Results.Json(pause.State, LightningJson.Options));
    }

    static async Task<T> Read<T>(HttpRequest req) =>
        await JsonSerializer.DeserializeAsync<T>(req.Body, LightningJson.Options, req.HttpContext.RequestAborted)
        ?? throw new JsonException("Body vuoto.");

    static HashSet<RolloutState>? ParseStates(Microsoft.Extensions.Primitives.StringValues values)
    {
        var names = values.SelectMany(v => (v ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).ToList();
        if (names.Count == 0) return null;
        return names.Select(n => JsonSerializer.Deserialize<RolloutState>($"\"{n}\"", LightningJson.Options)).ToHashSet();
    }

    static IResult NotFound(string id) => Results.Problem(detail: $"Rollout {id} inesistente.", statusCode: 404);

    // Chiave confrontata a tempo costante (hash SHA-256 di entrambe: stessa lunghezza, nessun timing sul contenuto).
    static async ValueTask<object?> RequireKey(EndpointFilterInvocationContext ctx, EndpointFilterDelegate next)
    {
        var key = ctx.HttpContext.RequestServices.GetRequiredService<IOptions<LightningOptions>>().Value.Key;
        if (string.IsNullOrEmpty(key)) return await next(ctx);
        var h = ctx.HttpContext.Request.Headers;
        var presented = h.Authorization.ToString() is { } auth && auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            ? auth["Bearer ".Length..].Trim()
            : h["x-api-key"].ToString();
        var ok = presented.Length > 0 && CryptographicOperations.FixedTimeEquals(
            SHA256.HashData(Encoding.UTF8.GetBytes(presented)), SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        return ok ? await next(ctx) : Results.Problem(detail: "Chiave Lightning mancante o non valida.", statusCode: 401);
    }

    static async ValueTask<object?> MapErrors(EndpointFilterInvocationContext ctx, EndpointFilterDelegate next)
    {
        try { return await next(ctx); }
        catch (KeyNotFoundException ex) { return Results.Problem(detail: ex.Message, statusCode: 404); }
        catch (RolloutConflictException ex) { return Results.Problem(detail: ex.Message, statusCode: 409); }
        catch (ArgumentException ex) { return Results.Problem(detail: ex.Message, statusCode: 400); }
        catch (JsonException ex) { return Results.Problem(detail: $"JSON non valido: {ex.Message}", statusCode: 400); }
        catch (BadHttpRequestException ex) { return Results.Problem(detail: ex.Message, statusCode: 400); }
    }
}
