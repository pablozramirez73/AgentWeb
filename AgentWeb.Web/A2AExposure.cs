using A2A;
using A2A.AspNetCore;
using AgentWeb.Shared.Agents;
using Microsoft.EntityFrameworkCore;

using static AgentWeb.Shared.Lang;

namespace AgentWeb.Web;

// Agenti con protocollo "A2A": ognuno è un agente A2A su /a2a/<nome> (JSON-RPC), con la sua Agent Card in
// /a2a/<nome>/.well-known/agent-card.json. La card è pubblica (scoperta); i messaggi richiedono un token API (awt_...).
// Un solo server A2A per tutti: l'agente da eseguire si legge dal percorso della richiesta (le impostazioni cambiano a caldo).
// Ogni richiesta è un task A2A (inviato → in lavorazione → risultato come artifact → completato o fallito): chi chiama può
// seguirlo in streaming o chiederne lo stato. Come un lavoro nel canale: tempo massimo e budget dell'agente, e una riga nello storico.
// Stesso contextId (e stesso utente) = stessa conversazione: l'agente vede gli ultimi scambi.
public sealed class ExposedAgentHandler(AgentRuntime runtime, AgentSettingsStore store, IHttpContextAccessor http, AgentActivity activity,
    AgentLimits limits, IDbContextFactory<AppDb> dbf, ILogger<ExposedAgentHandler> log) : IAgentHandler
{
    public const int HistoryTurns = 10, KeptTurns = 50, RetentionDays = 30;

    public async Task ExecuteAsync(RequestContext context, AgentEventQueue eventQueue, CancellationToken cancellationToken)
    {
        var name = http.HttpContext?.GetRouteValue("agent") as string;
        if (name is null || A2AExposure.Find(store.Get(), name) is not { } agent)
        {
            await new MessageResponder(eventQueue, context.ContextId).ReplyAsync(T("a2a.notExposed"), cancellationToken: cancellationToken);
            return;
        }
        var caller = http.HttpContext?.User.Identity?.Name ?? "";
        var question = context.UserText ?? "";
        var updater = new TaskUpdater(eventQueue, context.TaskId, context.ContextId);
        if (context.Task is null) await updater.SubmitAsync(cancellationToken: cancellationToken);
        await updater.StartWorkAsync(cancellationToken: cancellationToken);
        try
        {
            var prompt = await HistoryAsync(agent.Name, caller, context.ContextId, cancellationToken) + question;
            var answer = "";
            // ChannelId 0: un lavoro fuori dai canali (lo storico lo conta, la pagina Attività non lo mostra a nessuno).
            await activity.TrackAsync(new AgentJob(0, agent.Name, null, 0),
                async () => answer = await limits.WithinTimeLimitAsync(agent.Name, ct => runtime.AskAsync(agent.Name, prompt, ct), cancellationToken),
                "a2a", cancellationToken);
            if (answer.Length == 0) answer = T("agent.noAnswer");
            await RememberAsync(agent.Name, caller, context.ContextId, question, answer); // prima di chiudere: la richiesta dopo lo vede già
            await updater.AddArtifactAsync([Part.FromText(answer)], name: "risposta", cancellationToken: cancellationToken);
            await updater.CompleteAsync(cancellationToken: cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            log.LogWarning(ex, "Agente {Agent} esposto via A2A fallito", agent.Name);
            // A chi chiama da fuori solo i motivi che lo riguardano (tempo, budget); il resto (errori interni) resta nel log.
            var reason = ex is TimeoutException or TokenBudgetExceededException ? ex.Message : T("a2a.failed", agent.Name);
            await updater.FailAsync(new Message { MessageId = Guid.NewGuid().ToString("N"), Role = Role.Agent, Parts = [Part.FromText(reason)] },
                cancellationToken: cancellationToken);
        }
    }

    // Gli ultimi scambi di questa conversazione, solo di chi chiama (un contextId altrui non apre la sua conversazione).
    async Task<string> HistoryAsync(string agent, string caller, string contextId, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(contextId) || caller.Length == 0) return "";
        await using var db = await dbf.CreateDbContextAsync(ct);
        var turns = await db.A2AExchanges.AsNoTracking().Where(e => e.Agent == agent && e.Caller == caller && e.ContextId == contextId)
            .OrderByDescending(e => e.Id).Take(HistoryTurns).ToListAsync(ct);
        if (turns.Count == 0) return "";
        turns.Reverse();
        return T("a2a.prompt.history", string.Join("\n\n", turns.Select(t => T("a2a.prompt.turn", Short(t.Question), Short(t.Answer))))) + "\n\n";
    }

    // Dopo la risposta: un errore qui non la toglie a chi l'ha chiesta (la prossima richiesta avrà solo meno contesto).
    async Task RememberAsync(string agent, string caller, string contextId, string question, string answer)
    {
        if (string.IsNullOrEmpty(contextId) || caller.Length == 0) return;
        try
        {
            await using var db = await dbf.CreateDbContextAsync();
            db.A2AExchanges.Add(new A2AExchangeEntity { Agent = agent, Caller = caller, ContextId = contextId, Question = Short(question), Answer = Short(answer), At = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
            // Si tengono gli ultimi KeptTurns scambi di ogni conversazione: la tabella non cresce senza fine.
            var old = db.A2AExchanges.Where(e => e.Agent == agent && e.Caller == caller && e.ContextId == contextId).OrderByDescending(e => e.Id).Skip(KeptTurns).Select(e => e.Id);
            await db.A2AExchanges.Where(e => old.Contains(e.Id)).ExecuteDeleteAsync();
            // E le conversazioni ferme da oltre RetentionDays giorni di chi chiama: tanti contextId diversi non la gonfiano.
            var cutoff = DateTimeOffset.UtcNow.AddDays(-RetentionDays);
            await db.A2AExchanges.Where(e => e.Agent == agent && e.Caller == caller && e.At < cutoff).ExecuteDeleteAsync();
        }
        catch (Exception ex) { log.LogWarning(ex, "Scambio A2A con {Agent} non salvato", agent); }
    }

    static string Short(string s) => s.Length <= 4000 ? s : s[..4000] + "…";
}

public static class A2AExposure
{
    public static LocalAgentConfig? Find(AgentSettings s, string name) =>
        s.FindLocal(name) is { Protocol: AgentProtocols.A2A } a ? a : null;

    public static void AddA2AExposure(this IServiceCollection services)
    {
        services.AddSingleton<ExposedAgentHandler>();
        services.AddSingleton<ITaskStore, InMemoryTaskStore>();
        services.AddSingleton<ChannelEventNotifier>();
        services.AddSingleton(sp => new A2AServer(sp.GetRequiredService<ExposedAgentHandler>(), sp.GetRequiredService<ITaskStore>(),
            sp.GetRequiredService<ChannelEventNotifier>(), sp.GetRequiredService<ILogger<A2AServer>>()));
    }

    public static void MapA2AExposure(this WebApplication app)
    {
        var server = app.Services.GetRequiredService<A2AServer>();
        // Chi chiama deve poter raggiungere l'agente: almeno un canale che vede lo contiene (stessa regola di una
        // @menzione in un canale). Senza token risponde la policy "mcp" (401); con un token valido ma senza
        // accesso all'agente risponde questo filtro (403).
        var a2a = app.MapGroup("/a2a");
        a2a.AddEndpointFilter(async (ctx, next) =>
        {
            var name = ctx.HttpContext.GetRouteValue("agent") as string;
            var user = ctx.HttpContext.User.Identity?.Name;
            var settings = ctx.HttpContext.RequestServices.GetRequiredService<AgentSettingsStore>().Get();
            var workspace = ctx.HttpContext.RequestServices.GetRequiredService<WorkspaceStore>();
            if (name is not null && Find(settings, name) is { } agent && (user is null || !await workspace.CanReachAgentAsync(user, agent.Name)))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            return await next(ctx);
        });
        a2a.MapA2A(server, "/{agent}").RequireAuthorization("mcp");                 // binding JSONRPC
        a2a.MapHttpA2A(server, "/{agent}/rest").RequireAuthorization("mcp");        // binding HTTP+JSON (POST .../message:send, GET .../tasks/{id}, ...)

        app.MapGet("/a2a/{agent}/.well-known/agent-card.json", (string agent, AgentSettingsStore store, HttpContext http) =>
        {
            if (Find(store.Get(), agent) is not { } a) return Results.NotFound();
            var url = $"{http.Request.Scheme}://{http.Request.Host}/a2a/{Uri.EscapeDataString(a.Name)}";
            var description = CardDescription(a);
            var card = new AgentCard
            {
                Name = a.Name,
                Description = description,
                Version = "1.0.0",
                SupportedInterfaces = // in ordine di preferenza
                [
                    new AgentInterface { Url = url, ProtocolBinding = "JSONRPC", ProtocolVersion = "1.0" },
                    new AgentInterface { Url = url + "/rest", ProtocolBinding = "HTTP+JSON", ProtocolVersion = "1.0" },
                ],
                DefaultInputModes = ["text/plain"],
                DefaultOutputModes = ["text/plain"],
                Capabilities = new AgentCapabilities { Streaming = true }, // stato del task e risultato come eventi
                Skills = Skills(a, description),
            };
            return Results.Text(System.Text.Json.JsonSerializer.Serialize(card, A2AJsonUtilities.DefaultOptions), "application/json");
        }).AllowAnonymous();
    }

    // Una skill per competenza pubblica; senza competenze, una sola skill generica con la descrizione.
    static List<AgentSkill> Skills(LocalAgentConfig a, string description) => a.PublicSkills is { Count: > 0 } skills
        ? [.. skills.Select((k, i) => new AgentSkill { Id = $"skill-{i + 1}", Name = k, Description = k, Tags = ["agentweb"] })]
        : [new AgentSkill { Id = "ask", Name = a.Name, Description = description, Tags = ["agentweb"] }];

    // La card è pubblica: mai il prompt. La descrizione scelta dall'admin, altrimenti un'etichetta generica.
    public static string CardDescription(LocalAgentConfig a) =>
        string.IsNullOrWhiteSpace(a.PublicDescription) ? T("a2a.cardDescription", a.Name) : a.PublicDescription.Trim();
}
