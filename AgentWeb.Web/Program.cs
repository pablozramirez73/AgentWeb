using AgentWeb.Shared.Agents;
using AgentWeb.Shared.Services;
using AgentWeb.Shared.Workspace;
using AgentWeb.Web;
using AgentWeb.Web.Components;
using AgentWeb.Web.Lightning;
using AgentWeb.Web.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

var builder = WebApplication.CreateBuilder(args);
AgentWeb.Shared.Lang.Use(builder.Configuration["Language"]); // lingua dell'installazione (default italiano)

// OpenTelemetry (tracce → Tempo, metriche → Prometheus, log → Loki, tutto su Grafana) via OTLP verso un collector:
// attivo solo se è configurato OTEL_EXPORTER_OTLP_ENDPOINT (es. http://localhost:4318 con docker-compose.observability.yml).
if (!string.IsNullOrWhiteSpace(builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]))
    builder.Services.AddOpenTelemetry()
        .ConfigureResource(r => r.AddService(builder.Configuration["OTEL_SERVICE_NAME"] ?? "agentweb"))
        .WithTracing(t =>
        {
            // AGUI.Server: uno span agui.run per ogni richiesta a /api/chat (dibattito), con sotto gli span dei modelli.
            t.AddSource(AgentWeb.Web.AgentActivity.Name, AGUI.Server.AGUIServerInstrumentation.ActivitySourceName, "Npgsql")
                .AddAspNetCoreInstrumentation(o => o.Filter = ctx => !ctx.Request.Path.StartsWithSegments("/healthz"))
                .AddHttpClientInstrumentation();
            // Span profiles: ogni span porta il suo profilo CPU, in Grafana Tempo → "Profiles for this span".
            // Solo col profiler nativo caricato (immagine Docker con PYROSCOPE_PROFILING_ENABLED=1), non in sviluppo su macOS.
            if (builder.Configuration["PYROSCOPE_PROFILING_ENABLED"] == "1") t.AddProcessor(new Pyroscope.OpenTelemetry.PyroscopeSpanProcessor());
        })
        .WithMetrics(m => m
            .AddMeter(AgentWeb.Web.AgentActivity.Name, "Npgsql")
            .AddAspNetCoreInstrumentation()
            .AddHttpClientInstrumentation()
            .AddRuntimeInstrumentation())
        .WithLogging()
        .UseOtlpExporter();

// Interattività solo WebAssembly (AgentWeb.Web.Client): il server fa prerender e risponde a /api e /hubs, niente circuiti.
builder.Services.AddRazorComponents()
    .AddInteractiveWebAssemblyComponents();
// SignalR: JSON (browser WebAssembly) e MessagePack binario, più compatto, per i client .NET nativi (app iOS/Android).
var signalR = builder.Services.AddSignalR().AddMessagePackProtocol();
// Più repliche dietro un load balancer: con "Redis" configurato gli eventi SignalR arrivano ai client di ogni replica.
if (builder.Configuration["Redis"] is { Length: > 0 } redis) signalR.AddStackExchangeRedis(redis, o => o.Configuration.ChannelPrefix = StackExchange.Redis.RedisChannel.Literal("agentweb"));

// Device-specific services used by the AgentWeb.Shared project
builder.Services.AddSingleton<IFormFactor, FormFactor>();

// Utenti: cookie per il web, token bearer (/identity/login) per l'app MAUI.
// Postgres. In sviluppo la stringa di connessione sta in user-secrets (dotnet user-secrets set "ConnectionStrings:Default" ...),
// in produzione nella variabile d'ambiente ConnectionStrings__Default: mai nei file del repository.
builder.Services.AddDbContextFactory<AppDb>(o => o.UseNpgsql(builder.Configuration.GetConnectionString("Default")
    ?? throw new InvalidOperationException("Manca ConnectionStrings:Default (Postgres).")));
builder.Services.AddScoped(sp => sp.GetRequiredService<IDbContextFactory<AppDb>>().CreateDbContext());
// Chiavi di cookie, token dell'app e antiforgery: accanto ad agentsettings.json (volume persistente), altrimenti
// nel container restano in memoria e ogni riavvio o deploy disconnette tutti.
// shortcut: cartella locale, una sola replica; con più repliche servono chiavi condivise (PersistKeysToDbContext).
builder.Services.AddDataProtection().SetApplicationName("AgentWeb").PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(
    Path.GetDirectoryName(Path.GetFullPath(builder.Configuration["AgentSettings:Path"] ?? Path.Combine(builder.Environment.ContentRootPath, "agentsettings.json")))!,
    "dataprotection-keys")));
builder.Services.AddIdentityApiEndpoints<AppUser>()
    .AddRoles<IdentityRole>()
    .AddErrorDescriber<LocalizedIdentityErrors>()
    .AddEntityFrameworkStores<AppDb>();
builder.Services.ConfigureApplicationCookie(o => o.LoginPath = "/login");
builder.Services.AddAuthorizationBuilder().AddPolicy(AccountEndpoints.AdminRole, p => p.RequireRole(AccountEndpoints.AdminRole));
builder.Services.AddCascadingAuthenticationState();

// Sessioni revocabili: ogni login ha una riga in UserSessions e il claim "sid", verificato a ogni autenticazione.
builder.Services.AddSingleton<SessionConnections>();
builder.Services.AddSingleton<HubConnections>(); // connessioni SignalR per utente (uscita da un canale: eviction dal gruppo)
builder.Services.AddSingleton<HubGroups>();
builder.Services.AddSingleton<SessionStore>();
builder.Services.AddSingleton<Mailer>();
builder.AddExternalProviders(); // Google/GitHub, solo se configurati (Auth:Google:ClientId, Auth:GitHub:ClientId)

// Server MCP (/mcp) per agenti esterni (Claude, Hermes…): autenticazione con token API personali (Bearer awt_...).
builder.Services.AddHttpContextAccessor();
builder.Services.AddAuthentication().AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, ApiTokenAuthenticationHandler>(ApiTokenAuthenticationHandler.Scheme, null);
builder.Services.AddAuthorizationBuilder().AddPolicy("mcp", p => p
    .AddAuthenticationSchemes(ApiTokenAuthenticationHandler.Scheme, IdentityConstants.BearerScheme)
    .RequireAuthenticatedUser());
builder.Services.AddMcpServer(o => o.ServerInfo = new() { Name = "agentweb", Version = "0.7.0" })
    .WithHttpTransport(o => o.Stateless = true) // ogni richiesta porta il suo token: niente sessioni MCP da tenere in memoria
    .WithTools<AgentWebMcpTools>();
builder.Services.AddA2AExposure(); // agenti con protocollo A2A su /a2a/<nome>
builder.Services.ConfigureApplicationCookie(SessionValidation.ForCookie);
builder.Services.Configure<Microsoft.AspNetCore.Authentication.BearerToken.BearerTokenOptions>(IdentityConstants.BearerScheme, SessionValidation.ForBearer);
builder.Services.Configure<SecurityStampValidatorOptions>(SessionEndpoints.KeepSessionClaimOnCookieRefresh);
// Utente del prerender (servizi Local*). Le sessioni revocate le chiudono cookie (ogni richiesta /api) e SessionConnections (SignalR).
builder.Services.AddScoped<Microsoft.AspNetCore.Components.Authorization.AuthenticationStateProvider, Microsoft.AspNetCore.Components.Server.ServerAuthenticationStateProvider>();

// Rate limit su login, refresh e registrazione, per IP (oltre al lockout per account di Identity).
var authPerMinute = builder.Configuration.GetValue("Auth:RateLimitPerMinute", 10);
var chatPerMinute = builder.Configuration.GetValue("Chat:RateLimitPerMinute", 20);
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    o.AddPolicy(SessionEndpoints.AuthRateLimit, http => System.Threading.RateLimiting.RateLimitPartition.GetFixedWindowLimiter(
        http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new System.Threading.RateLimiting.FixedWindowRateLimiterOptions { PermitLimit = authPerMinute, Window = TimeSpan.FromMinutes(1) }));
    // /api/chat fa girare il dibattito tra LLM: la rotta più costosa, limitata per utente.
    o.AddPolicy(AgentApi.ChatRateLimit, http => System.Threading.RateLimiting.RateLimitPartition.GetFixedWindowLimiter(
        http.User.Identity?.Name ?? http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new System.Threading.RateLimiting.FixedWindowRateLimiterOptions { PermitLimit = chatPerMinute, Window = TimeSpan.FromMinutes(1) }));
});

// Agenti: ogni agente usa il provider LLM scelto nelle Impostazioni (Ollama locale/remoto/Cloud, OpenAI-compatibile, Anthropic).
builder.Services.AddOpenApi(OpenApiSecurity.Configure); // /openapi/v1.json (OpenAPI 3.2, default di .NET 11) per SDK e client generati
builder.Services.AddSingleton<DaemonBroker>();   // lavoro degli agenti "daemon" verso i computer degli utenti
builder.Services.AddHostedService(sp => sp.GetRequiredService<DaemonBroker>()); // scadenza dei lease
builder.Services.AddSingleton<AgentSettingsStore>();
builder.Services.AddSingleton<LlmClients>();
builder.Services.AddSingleton<AgentIcons>();
builder.Services.AddSingleton<MemoryStore>();   // memoria semantica (pgvector + embedding locale)
builder.Services.AddSingleton<AgentVotes>();    // 👍/👎 sulle risposte degli agenti come esempi per le richieste simili
builder.Services.AddSingleton<SafeFetch>();     // fetch_url sicuro per gli agenti
builder.Services.AddSingleton(sp => { var s = sp.GetRequiredService<AgentSettingsStore>(); return new AgentFiles(s.FilesRoot, s.AllowExecute); });
builder.Services.AddSingleton<NativeTools>();
builder.Services.AddSingleton<AGUI.Formatting.IAGUIEventStreamFormatter, AGUI.Formatting.SseEventStreamFormatter>();
builder.Services.AddSingleton<DebateRuns>(); // dibattiti in corso e recenti per la pagina Orchestrazioni (in memoria, per replica)
builder.Services.AddScoped<IChatClient>(sp => new DebateChatClient(sp.GetRequiredService<LlmClients>(), sp.GetRequiredService<AgentSettingsStore>(),
    sp.GetRequiredService<DebateRuns>(), sp.GetRequiredService<IHttpContextAccessor>().HttpContext?.User.Identity?.Name));

// Workspace: canali, messaggi, task, eventi in tempo reale e worker degli agenti.
builder.Services.AddSingleton<WorkspaceBus>();
builder.Services.AddSingleton<AgentQueue>();
builder.Services.AddSingleton<AgentLimits>(); // tempo massimo e budget di token di ogni lavoro (scheda dell'agente o Agents:*)
builder.Services.AddSingleton<AgentActivity>();
builder.Services.AddSingleton<AgentStops>(); // pulsante "Ferma" dei lavori in corso
builder.Services.AddSingleton<ChannelCache>(); // canali, membri, agenti e ultimi messaggi in memoria (vedi ChannelCache)
builder.Services.AddSingleton<WorkspaceStore>();
builder.Services.AddSingleton<AgentSessionStore>(); // sessione degli agenti per canale (SessionHistory)
builder.Services.AddSingleton<WorkflowCheckpointStore>(); // checkpoint dei workflow MAF su Postgres (ripresa dopo un riavvio)
builder.Services.AddSingleton<TaskWorkflowRunner>(); // i task degli agenti come workflow MAF (piano, sotto-compiti in parallelo, composizione)
builder.Services.AddSingleton<A2APeers>(); // agenti A2A remoti: card, conversazioni, task da continuare
builder.Services.AddSingleton<WorkflowRuns>(); // stato dei workflow dei task per la pagina Orchestrazioni (in memoria, per replica)
builder.Services.AddSingleton<FlowStore>(); // flussi riutilizzabili della pagina Orchestrazioni
builder.Services.AddSingleton<AuditTeam>(); // audit del codice: tre revisori in parallelo e un coordinatore, come workflow di un task
builder.Services.AddSingleton<AgentRuntime>();
builder.Services.AddHostedService<AgentWorker>();
builder.Services.AddHostedService<AgentVoteIndexer>();
builder.Services.AddSingleton<PushSender>();
builder.Services.AddHostedService<PushNotifier>(); // notifiche push per menzioni, canali privati e task
builder.Services.AddHostedService<WorkspaceHubBridge>();
builder.Services.AddScoped<IWorkspaceClient, LocalWorkspaceClient>();
builder.Services.AddScoped<AgentWeb.Shared.Pages.ComposerDrafts>();
builder.Services.AddScoped<IUserSession, LocalUserSession>();
builder.Services.AddScoped<IAccountClient, LocalAccountClient>();
builder.Services.AddScoped<AgentWeb.Shared.Services.IDevicePush, AgentWeb.Shared.Services.BrowserPush>();
builder.Services.AddScoped<IAgentSettingsService, LocalAgentSettingsService>();
builder.Services.AddScoped<UserAdmin>(); // modifica/cancellazione account: API e pagina Utenti
builder.Services.AddScoped<IUserAdminService, LocalUserAdminService>();

// Compressione delle risposte: zstd (RFC 8878) per chi lo accetta, poi Brotli e Gzip (default di ASP.NET Core 11).
// Niente su HTTPS (EnableForHttps resta false): con cookie e token nelle pagine si apre BREACH.
// Dietro un proxy TLS (Caddy) IsHttps è vero solo con ASPNETCORE_FORWARDEDHEADERS_ENABLED=true (nel compose del VPS);
// e il proxy stesso non deve comprimere l'HTML (Caddy: encode solo per css/js/wasm/svg/font).
builder.Services.AddResponseCompression();

// Training RL di agenti esterni (protocollo Agent Lightning) su /agl: disattivato senza Lightning:Enabled=true.
builder.Services.AddLightning(builder.Configuration);

var app = builder.Build();
app.UseResponseCompression();

// Schema dalle migrazioni EF (Migrations/); i DB creati con il vecchio EnsureCreated vengono agganciati al baseline.
using (var scope = app.Services.CreateScope())
    await Database.MigrateAsync(scope.ServiceProvider.GetRequiredService<AppDb>());

// Manutenzione: "-- reset-password <email> [file]" reimposta la password ed esce senza avviare il server.
if (args is ["reset-password", var resetEmail, ..])
    return await AccountMaintenance.ResetPasswordAsync(app.Services, resetEmail, args.ElementAtOrDefault(2));

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    // The default HSTS value is 30 days. You may want to change this for production scenarios, see https://aka.ms/aspnetcore-hsts.
    app.UseHsts();
}
// Le pagine d'errore HTML solo per il web: l'app deve ricevere 401/404 veri, non un redirect al login.
app.UseWhen(ctx => !ctx.Request.Path.StartsWithSegments("/api") && !ctx.Request.Path.StartsWithSegments("/openapi") && !ctx.Request.Path.StartsWithSegments("/healthz") && !ctx.Request.Path.StartsWithSegments("/identity") && !ctx.Request.Path.StartsWithSegments("/hubs") && !ctx.Request.Path.StartsWithSegments("/mcp") && !ctx.Request.Path.StartsWithSegments("/a2a") && !ctx.Request.Path.StartsWithSegments(LightningEndpoints.Prefix),
    b => b.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true));
app.UseHttpsRedirection();

app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();
app.UseAntiforgery();

// Ogni endpoint dichiara la sua policy (RoutePolicyTests fallisce altrimenti): file statici esplicitamente pubblici.
app.MapStaticAssets().AllowAnonymous();
app.MapAccountEndpoints();
app.MapTwoFactorEndpoints();
app.MapPushEndpoints();
app.MapProfileEndpoints(); // profilo, foto, verifica email, accessi esterni
app.MapSessionEndpoints(); // /identity/login e /identity/refresh con sessione; MapIdentityApi non è più mappato (niente self-signup)
// Riconnessione con stato: in una breve perdita di rete i messaggi restano nel buffer e vengono reinviati,
// senza nuova connessione né replay del canale (oltre il buffer subentra la riconnessione normale + replay).
app.MapHub<WorkspaceHub>("/hubs/workspace", o => o.AllowStatefulReconnects = true);
app.MapMcp("/mcp").RequireAuthorization("mcp");
app.MapA2AExposure();
app.MapAgentApi();
app.MapDaemonEndpoints();
app.MapLightning(); // /agl, chiave propria (Lightning:Key)
app.MapOpenApi().RequireAuthorization(); // l'elenco delle rotte non è pubblico
// Health check per load balancer e container: 200 se il database risponde, 503 altrimenti. Nessun dato.
app.MapGet("/language", () => AgentWeb.Shared.Lang.Code).AllowAnonymous(); // browser (WASM) e app la chiedono all'avvio
app.MapGet("/healthz", async (AppDb db, CancellationToken ct) => await db.Database.CanConnectAsync(ct) ? Results.Ok("ok") : Results.StatusCode(503)).AllowAnonymous();

app.MapRazorComponents<App>()
    .AddInteractiveWebAssemblyRenderMode()
    .AddAdditionalAssemblies(typeof(AgentWeb.Shared._Imports).Assembly, typeof(AgentWeb.Web.Client._Imports).Assembly)
    .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = IdentityConstants.ApplicationScheme }); // senza login -> /login

app.Run();
return 0;

public partial class Program; // per WebApplicationFactory nei test
