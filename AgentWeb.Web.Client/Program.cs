using AgentWeb.Shared.Workspace;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.WebAssembly.Hosting;
using Microsoft.Extensions.AI;

// Tutte le pagine interattive (@rendermode InteractiveWebAssembly) girano qui, nel browser; il server fa solo prerender.
// Gli agenti (Ollama, MCP, A2A) e i dati restano sul server: il browser usa /api, /hubs/workspace e AG-UI su /api/chat,
// stessa origine, quindi il cookie di login viaggia da solo (niente token in localStorage).
var builder = WebAssemblyHostBuilder.CreateDefault(args);

// Nessun timeout totale: il dibattito può durare minuti.
builder.Services.AddScoped(sp => new HttpClient(new SessionExpiredHandler(sp.GetRequiredService<NavigationManager>()))
    { BaseAddress = new Uri(builder.HostEnvironment.BaseAddress), Timeout = Timeout.InfiniteTimeSpan });
builder.Services.AddScoped<IChatClient>(sp => new AGUI.Client.AGUIChatClient(new(sp.GetRequiredService<HttpClient>(), "api/chat")));
builder.Services.AddScoped<AgentWeb.Shared.Pages.ComposerDrafts>();
builder.Services.AddScoped<IWorkspaceClient>(sp => new RemoteWorkspaceClient(sp.GetRequiredService<HttpClient>()));
builder.Services.AddScoped<IAccountClient>(sp => new RemoteAccountClient(sp.GetRequiredService<HttpClient>()));
builder.Services.AddScoped<IUserAdminService>(sp => new RemoteUserAdminService(sp.GetRequiredService<HttpClient>())); // Utenti e menu delle impostazioni
builder.Services.AddScoped<IUserSession>(sp => new CookieUserSession(sp.GetRequiredService<HttpClient>(), sp.GetRequiredService<NavigationManager>()));
builder.Services.AddScoped<AgentWeb.Shared.Agents.IAgentSettingsService>(sp => new AgentWeb.Shared.Agents.RemoteAgentSettingsService(sp.GetRequiredService<HttpClient>()));
builder.Services.AddScoped<AgentWeb.Shared.Services.IDevicePush, AgentWeb.Shared.Services.BrowserPush>();

// Lingua dell'installazione: la decide il server.
using (var probe = new HttpClient { BaseAddress = new Uri(builder.HostEnvironment.BaseAddress), Timeout = TimeSpan.FromSeconds(5) })
    try { AgentWeb.Shared.Lang.Use(await probe.GetStringAsync("language")); }
    catch (HttpRequestException) { } // server irraggiungibile: italiano
    catch (TaskCanceledException) { } // timeout: italiano

await builder.Build().RunAsync();

// Cookie scaduto: le /api rispondono 401 (non un redirect), quindi si ricarica la pagina e il server porta al login.
sealed class SessionExpiredHandler(NavigationManager nav) : DelegatingHandler(new HttpClientHandler())
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var response = await base.SendAsync(request, ct);
        if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized) nav.Refresh(forceReload: true);
        return response;
    }
}
