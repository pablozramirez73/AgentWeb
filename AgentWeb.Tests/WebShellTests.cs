using System.Net;
using System.Net.Http.Json;
using AgentWeb.Shared.Workspace;

namespace AgentWeb.Tests;

// Guscio in stile chat del sito: barra in alto con la ricerca globale (?q=), binario di icone, tavolozza web,
// elenco canali con i messaggi diretti. Si verifica sull'HTML del prerender, come le altre pagine.
public sealed class WebShellTests : IAsyncLifetime
{
    readonly TestApp app = new();
    HttpClient browser = null!, api = null!;

    public async Task InitializeAsync()
    {
        await app.CreateUserAsync("alice@test.it");
        await app.CreateUserAsync("bob@test.it");
        browser = await SettingsPagesTests.BrowserLoginAsync(app, "alice@test.it");
        api = await app.LoginAsync("alice@test.it");
    }

    public Task DisposeAsync() { browser.Dispose(); api.Dispose(); app.Dispose(); return Task.CompletedTask; }

    [Fact]
    public async Task Layout_HasTopBarSearch_IconRail_AndTheWebPalette()
    {
        var page = await browser.GetAsync("/");
        var html = await page.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Contains("class=\"topbar\"", html);
        Assert.Contains("id=\"global-search\"", html);
        Assert.Contains("name=\"q\"", html);
        Assert.Contains("method=\"get\"", html);
        Assert.Contains("_content/AgentWeb.Shared/web.css", html);
        Assert.Matches("class=\"nav-label\"[^>]*>Canali<", html);
        Assert.Matches("class=\"nav-label\"[^>]*>Impostazioni<", html);
    }

    [Fact]
    public async Task WebPalette_IsServed_AndRedefinesTheShellTokens()
    {
        var css = await browser.GetStringAsync("/_content/AgentWeb.Shared/web.css");
        Assert.Contains("--chrome:", css);
        Assert.Contains("--highlight:", css);
        Assert.Contains("[data-theme=dark]", css);
    }

    [Fact]
    public async Task GlobalSearch_QueryParameter_ShowsResultsOnlyFromVisibleChannels()
    {
        var open = await ChannelAsync("generale");
        await PostAsync(open, "il rilascio di venerdì è confermato");

        var html = await PageAsync("/?q=rilascio");
        Assert.Contains("Ricerca: «rilascio»", html);
        Assert.Contains("il rilascio di venerdì è confermato", html);

        var none = await PageAsync("/?q=inesistente");
        Assert.Contains("Ricerca: «inesistente»", none);
        Assert.Contains("0 risultati", none);

        using var bobApi = await app.LoginAsync("bob@test.it");
        var secret = (await (await bobApi.PostAsJsonAsync("/api/workspace/channels", new NewChannelRequest("riservato", true))).Content.ReadFromJsonAsync<ChannelDto>())!.Id;
        await PostAsync(secret, "piano segretissimo", bobApi);
        var forAlice = await PageAsync("/?q=segretissimo");
        Assert.DoesNotContain("piano segretissimo", forAlice);
    }

    [Fact]
    public async Task Sidebar_ListsDirectMessages_InTheirOwnSection()
    {
        (await api.PostAsJsonAsync("/api/workspace/direct", new { name = "bob@test.it" })).EnsureSuccessStatusCode();

        var html = await PageAsync("/");
        Assert.Contains("Messaggi diretti", html);
        Assert.Matches("<span[^>]*>bob</span>", html);
    }

    // Guscio "Carbone": binario di sole icone con le impostazioni in fondo, sezioni dell'elenco comprimibili,
    // conversazione al centro con il compositore a riquadro, pannello di dettaglio a destra (Dettagli, Task, Memoria).
    [Fact]
    public async Task Channel_HasDetailsPanel_WithTabs_AndTheBoxedComposer()
    {
        var id = await ChannelAsync("code-audit");

        var html = await PageAsync($"/channels/{id}");
        Assert.Contains("class=\"nav-list nav-bottom\"", html);
        Assert.Contains("class=\"section-toggle\"", html);
        Assert.Contains("class=\"head-actions\"", html);
        Assert.Matches("<aside class=\"details\"[^>]*aria-label=\"Dettagli e impostazioni\"", html);
        Assert.Matches("class=\"details-tab active\"[^>]*>(.|\\n)*?Dettagli", html);
        Assert.Contains(">Task", html);
        Assert.Contains(">Memoria", html);
        Assert.Contains("class=\"composer-tools\"", html);
        Assert.Contains("Ancora nessun messaggio", html);  // solo il messaggio di sistema "ha creato il canale"
        Assert.Contains("panel-auto", html);              // aperto in automatico sugli schermi larghi (web.css)
        Assert.Contains("@Agente per coinvolgere un agente", html); // il sito spiega le menzioni nel segnaposto
    }

    [Fact]
    public async Task Channel_WithMessages_HasNoEmptyState()
    {
        var id = await ChannelAsync("generale");
        await PostAsync(id, "ciao a tutti");

        var html = await PageAsync($"/channels/{id}");
        Assert.Contains("ciao a tutti", html);
        Assert.DoesNotContain("Ancora nessun messaggio", html);
    }

    [Fact]
    public async Task WebPalette_DefinesTheCharcoalShell_AndLayoutRules()
    {
        var css = await browser.GetStringAsync("/_content/AgentWeb.Shared/web.css");
        Assert.Contains("--highlight: #F5C84B", css);   // giallo dell'accento nel tema scuro
        Assert.Contains("--ink: #8A6400", css);          // tema chiaro: testo e icone in giallo scuro (WCAG AA), mai il giallo vivo
        Assert.Contains(".details-tab.active", css);
        Assert.Contains(".composer.composer-box:focus-within { border-color: var(--ink);", css); // focus visibile anche nel chiaro
        Assert.Contains(".panel-auto", css);
        Assert.Contains(".focus-mode", css);
        Assert.Contains("[data-contrast=high]", css);
        Assert.Contains("prefers-contrast: more", css);

        var appCss = await browser.GetStringAsync("/_content/AgentWeb.Shared/app.css");
        Assert.Contains("[data-contrast=high]", appCss);
        Assert.Contains("prefers-contrast: more", appCss);
        Assert.DoesNotContain(":focus-visible { outline: none", appCss);
    }

    // Il prerender codifica i caratteri non ASCII (« », è): si confronta il testo decodificato.
    async Task<string> PageAsync(string path) => WebUtility.HtmlDecode(await browser.GetStringAsync(path));

    async Task<int> ChannelAsync(string name) =>
        (await (await api.PostAsJsonAsync("/api/workspace/channels", new NewChannelRequest(name, false))).Content.ReadFromJsonAsync<ChannelDto>())!.Id;

    async Task PostAsync(int channel, string text, HttpClient? http = null) =>
        (await (http ?? api).PostAsJsonAsync($"/api/workspace/channels/{channel}/messages", new NewMessageRequest(text, null, null))).EnsureSuccessStatusCode();
}
