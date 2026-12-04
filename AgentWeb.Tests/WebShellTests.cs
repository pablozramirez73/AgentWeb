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

    // Il menu su telefono è un pulsante vero con aria-expanded (non una checkbox); sul sito il guscio è statico,
    // quindi porta data-static e lo gestisce NavMenu.razor.js.
    [Fact]
    public async Task MobileMenuToggler_IsAButton_WithExpandedState()
    {
        var html = await browser.GetStringAsync("/");

        var toggler = Assert.Single(System.Text.RegularExpressions.Regex.Matches(html, "<button[^>]*class=\"navbar-toggler\"[^>]*>"));
        Assert.Contains("type=\"button\"", toggler.Value);
        Assert.Contains("aria-expanded=\"false\"", toggler.Value);
        Assert.Contains("aria-controls=\"nav-scrollable\"", toggler.Value);
        Assert.Contains("data-static", toggler.Value);
        Assert.DoesNotContain("type=\"checkbox\" title=\"Menu\"", html);
        Assert.Contains("id=\"nav-scrollable\"", html);
    }

    // La freccia dei select segue il primario di ogni palette: niente viola fisso sul sito teal.
    [Fact]
    public async Task SelectChevron_IsAThemeToken_InEveryPalette()
    {
        var appCss = await browser.GetStringAsync("/_content/AgentWeb.Shared/app.css");
        var web = await browser.GetStringAsync("/_content/AgentWeb.Shared/web.css");

        Assert.Contains(".form-select { background-image: var(--select-chevron);", appCss);
        Assert.Equal(3, CountOf(appCss, "--select-chevron: url("));  // chiaro + scuro di sistema + scuro forzato
        Assert.Equal(3, CountOf(web, "--select-chevron: url("));
        Assert.Contains("stroke='%230F766E'", web);
        Assert.Contains("stroke='%232DD4BF'", web);
        Assert.Contains("--r-squircle:", appCss);

        static int CountOf(string text, string value) => text.Split(value).Length - 1;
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

    // Il prerender codifica i caratteri non ASCII (« », è): si confronta il testo decodificato.
    async Task<string> PageAsync(string path) => WebUtility.HtmlDecode(await browser.GetStringAsync(path));

    async Task<int> ChannelAsync(string name) =>
        (await (await api.PostAsJsonAsync("/api/workspace/channels", new NewChannelRequest(name, false))).Content.ReadFromJsonAsync<ChannelDto>())!.Id;

    async Task PostAsync(int channel, string text, HttpClient? http = null) =>
        (await (http ?? api).PostAsJsonAsync($"/api/workspace/channels/{channel}/messages", new NewMessageRequest(text, null, null))).EnsureSuccessStatusCode();
}
