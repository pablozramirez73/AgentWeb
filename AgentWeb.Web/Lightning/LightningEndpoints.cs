using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace AgentWeb.Web.Lightning;

// Gateway per il training RL di agenti esterni, compatibile con il server di Agent Lightning, montato sotto /agl.
// Il trainer e il controller Python originali funzionano puntando la loro base URL a <server>/agl:
//   /agl/healthz                                                     senza auth
//   /agl/api/rollouts, /agl/api/rollouts/{id}/events, /agl/api/models
//   /agl/proxy/rollout/{r}/attempt/{a}/mode/{train|val}/openai/v1/{chat/completions|completions}
//   /agl/proxy/pause, /agl/proxy/resume, /agl/proxy/state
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
        {
            // Senza chiave /agl sarebbe aperto a chiunque: meglio non montarlo affatto.
            log.LogError("Lightning:Key non impostata: /agl non viene montato. Imposta Lightning__Key (o Lightning__Enabled=false).");
            return;
        }

        var root = app.MapGroup(Prefix).AllowAnonymous().ExcludeFromDescription(); // auth propria, non quella degli utenti
        root.MapGet("/healthz", () => Results.Json(new { status = "ok" }));

        var api = root.MapGroup("/api").AddEndpointFilter(RequireKey).AddEndpointFilter(MapErrors);
        MapRollouts(api);
        MapEvents(api);
        MapModels(api);

        var proxy = root.MapGroup("/proxy").AddEndpointFilter(RequireKey).AddEndpointFilter(MapErrors);
        proxy.MapPost("/rollout/{rolloutId}/attempt/{attemptId}/mode/{mode}/openai/v1/{**upstreamPath}",
            (HttpContext ctx, string rolloutId, string attemptId, string mode, string upstreamPath, LightningProxy p) =>
                p.ForwardAsync(ctx, rolloutId, attemptId, mode, upstreamPath));
        MapManagement(proxy);
    }

    static void MapRollouts(RouteGroupBuilder api)
    {
        // Lista di RolloutCreate (un oggetto singolo è un'estensione); risponde sempre con la lista, 201.
        api.MapPost("/rollouts", async (HttpRequest req, LightningStore store) =>
        {
            var items = await ReadOneOrMany<RolloutCreate>(req);
            if (items.Count > 10_000) throw new ArgumentException("Al massimo 10000 rollout per richiesta.");
            return Results.Json(store.Enqueue(items), LightningJson.Options, statusCode: StatusCodes.Status201Created);
        });

        api.MapGet("/rollouts", (HttpRequest req, LightningStore store, int? limit) =>
            Results.Json(store.List(ParseStates(req.Query["state_in"]), limit ?? 500), LightningJson.Options));

        api.MapGet("/rollouts/terminal", (LightningStore store, int? after, int? limit) =>
            Results.Json(store.Terminal(after ?? 0, limit ?? 1000), LightningJson.Options));

        api.MapGet("/rollouts/{rolloutId}", (string rolloutId, LightningStore store) =>
            store.Detail(rolloutId) is { } d ? Results.Json(d, LightningJson.Options) : NotFound(rolloutId));

        api.MapPatch("/rollouts/{rolloutId}", async (string rolloutId, HttpRequest req, LightningStore store) =>
        {
            var patch = RolloutStatusPatch.Parse(await JsonNode.ParseAsync(req.Body, cancellationToken: req.HttpContext.RequestAborted));
            return Results.Json(store.Patch(rolloutId, patch), LightningJson.Options);
        });

        api.MapDelete("/rollouts/{rolloutId}", (string rolloutId, LightningStore store) =>
        {
            store.Delete(rolloutId);
            return Results.NoContent();
        });
    }

    static void MapEvents(RouteGroupBuilder api)
    {
        api.MapPost("/rollouts/{rolloutId}/attempt/{attemptId}/events", async (string rolloutId, string attemptId, HttpRequest req, LightningStore store) =>
        {
            using var doc = await JsonDocument.ParseAsync(req.Body, cancellationToken: req.HttpContext.RequestAborted);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                var one = doc.RootElement.Deserialize<EventCreate>(LightningJson.Options) ?? throw new JsonException("Body vuoto.");
                return Results.Json(store.AppendEvent(rolloutId, attemptId, one.EventType, one.Data), LightningJson.Options);
            }
            var many = doc.RootElement.Deserialize<List<EventCreate>>(LightningJson.Options)!; // estensione: più eventi in una chiamata
            return Results.Json(many.Select(e => store.AppendEvent(rolloutId, attemptId, e.EventType, e.Data)).ToList(), LightningJson.Options);
        });

        // Eventi dell'attempt corrente. format=triplet: ridotti per il training e deduplicati per prompt.
        api.MapGet("/rollouts/{rolloutId}/events", (string rolloutId, LightningStore store, HttpRequest req) =>
        {
            var q = req.Query;
            var includeRouted = q["include_routed_experts"].ToString() is not { Length: > 0 } flag || ParseBool(flag);
            IEnumerable<RolloutEvent> events = store.Events(rolloutId, NullIfEmpty(q["event_type"]), NullIfEmpty(q["attempt_id"]));
            if (q["format"] == "triplet")
                events = LightningTriplets.DedupeModelRequestsByPrompt(events.Select(LightningTriplets.ToTriplet).ToList());
            if (!includeRouted) events = events.Select(LightningTriplets.WithoutRoutedExperts);
            return Results.Json(events.ToList(), LightningJson.Options);
        });
    }

    static void MapModels(RouteGroupBuilder api)
    {
        api.MapPost("/models", async (HttpRequest req, LightningStore store) =>
            Results.Json(store.RegisterModels(await ReadOneOrMany<ModelEndpoint>(req)), LightningJson.Options, statusCode: StatusCodes.Status201Created));
        api.MapGet("/models", (LightningStore store) => Results.Json(store.Models(), LightningJson.Options)); // estensione
        api.MapDelete("/models", (string? model, LightningStore store) =>
        {
            store.DeleteModels(model); // senza ?model= (estensione) rimuove tutto, come l'originale
            return Results.Json(new { status = "ok" });
        });
    }

    static void MapManagement(RouteGroupBuilder proxy)
    {
        proxy.MapPost("/pause", async (HttpRequest req, ProxyPauseState pause) =>
        {
            using var reader = new StreamReader(req.Body, Encoding.UTF8);
            var raw = await reader.ReadToEndAsync(req.HttpContext.RequestAborted);
            var body = string.IsNullOrWhiteSpace(raw) ? new PauseRequest() : JsonSerializer.Deserialize<PauseRequest>(raw, LightningJson.Options) ?? new PauseRequest();
            if (body.RetryAfterSeconds < 0) throw new ArgumentException("retry_after_seconds deve essere >= 0.");
            return Results.Json(pause.Pause(body), LightningJson.Options);
        });
        proxy.MapPost("/resume", (ProxyPauseState pause) => Results.Json(pause.Resume(), LightningJson.Options));
        proxy.MapGet("/state", (ProxyPauseState pause) => Results.Json(pause.State, LightningJson.Options));
    }

    static async Task<List<T>> ReadOneOrMany<T>(HttpRequest req)
    {
        using var doc = await JsonDocument.ParseAsync(req.Body, cancellationToken: req.HttpContext.RequestAborted);
        var root = doc.RootElement;
        var items = root.ValueKind == JsonValueKind.Array
            ? root.Deserialize<List<T>>(LightningJson.Options)!
            : [root.Deserialize<T>(LightningJson.Options) ?? throw new JsonException("Body vuoto.")];
        // JsonElement dentro gli item (input, data) vanno clonati: il documento viene liberato all'uscita.
        return JsonSerializer.Deserialize<List<T>>(JsonSerializer.Serialize(items, LightningJson.Options), LightningJson.Options)!;
    }

    static HashSet<RolloutState>? ParseStates(Microsoft.Extensions.Primitives.StringValues values)
    {
        var names = values.SelectMany(v => (v ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).ToList();
        if (names.Count == 0) return null;
        return names.Select(n => JsonSerializer.Deserialize<RolloutState>($"\"{n}\"", LightningJson.Options)).ToHashSet();
    }

    static bool ParseBool(string v) => v.ToLowerInvariant() switch
    {
        "true" or "1" or "yes" or "on" => true,
        "false" or "0" or "no" or "off" => false,
        _ => throw new ArgumentException("include_routed_experts deve essere un booleano."),
    };

    static string? NullIfEmpty(Microsoft.Extensions.Primitives.StringValues v) => v.Count == 0 || string.IsNullOrEmpty(v[0]) ? null : v[0];

    static IResult NotFound(string id) => Results.Problem(detail: $"Rollout not found: {id}", statusCode: 404);

    // Chiave confrontata a tempo costante (hash SHA-256 di entrambe: stessa lunghezza, nessun timing sul contenuto).
    static async ValueTask<object?> RequireKey(EndpointFilterInvocationContext ctx, EndpointFilterDelegate next)
    {
        var key = ctx.HttpContext.RequestServices.GetRequiredService<IOptions<LightningOptions>>().Value.Key;
        // Senza chiave non si passa: MapLightning non monta le rotte in quel caso, e questo resta come difesa in profondità.
        if (string.IsNullOrEmpty(key)) return Results.Problem(detail: "Lightning API key not configured", statusCode: 503);
        var h = ctx.HttpContext.Request.Headers;
        var auth = h.Authorization.ToString();
        // Come l'originale: va bene "Authorization: Bearer <key>" oppure "x-api-key: <key>".
        var ok = (auth.StartsWith("Bearer ", StringComparison.Ordinal) && Matches(auth["Bearer ".Length..], key)) || Matches(h["x-api-key"].ToString(), key);
        return ok ? await next(ctx) : Results.Problem(detail: "Invalid or missing API key", statusCode: 401);
    }

    static bool Matches(string presented, string key) => presented.Length > 0 && CryptographicOperations.FixedTimeEquals(
        SHA256.HashData(Encoding.UTF8.GetBytes(presented)), SHA256.HashData(Encoding.UTF8.GetBytes(key)));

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
