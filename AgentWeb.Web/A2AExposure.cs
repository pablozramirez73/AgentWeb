using A2A;
using A2A.AspNetCore;
using AgentWeb.Shared.Agents;

using static AgentWeb.Shared.Lang;

namespace AgentWeb.Web;

// Agenti con protocollo "A2A": ognuno è un agente A2A su /a2a/<nome> (JSON-RPC), con la sua Agent Card in
// /a2a/<nome>/.well-known/agent-card.json. La card è pubblica (scoperta); i messaggi richiedono un token API (awt_...).
// Un solo server A2A per tutti: l'agente da eseguire si legge dal percorso della richiesta (le impostazioni cambiano a caldo).
public sealed class ExposedAgentHandler(AgentRuntime runtime, AgentSettingsStore store, IHttpContextAccessor http) : IAgentHandler
{
    public async Task ExecuteAsync(RequestContext context, AgentEventQueue eventQueue, CancellationToken cancellationToken)
    {
        var responder = new MessageResponder(eventQueue, context.ContextId);
        var name = http.HttpContext?.GetRouteValue("agent") as string;
        if (name is null || A2AExposure.Find(store.Get(), name) is not { } agent)
        {
            await responder.ReplyAsync(T("a2a.notExposed"), cancellationToken: cancellationToken);
            return;
        }
        var answer = await runtime.AskAsync(agent.Name, context.UserText ?? "", cancellationToken);
        await responder.ReplyAsync(answer.Length > 0 ? answer : T("agent.noAnswer"), cancellationToken: cancellationToken);
    }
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
                Capabilities = new AgentCapabilities { Streaming = false },
                Skills = [new AgentSkill { Id = "ask", Name = a.Name, Description = description, Tags = ["agentweb"] }],
            };
            return Results.Text(System.Text.Json.JsonSerializer.Serialize(card, A2AJsonUtilities.DefaultOptions), "application/json");
        }).AllowAnonymous();
    }

    // La card è pubblica: mai il prompt. La descrizione scelta dall'admin, altrimenti un'etichetta generica.
    public static string CardDescription(LocalAgentConfig a) =>
        string.IsNullOrWhiteSpace(a.PublicDescription) ? T("a2a.cardDescription", a.Name) : a.PublicDescription.Trim();
}
