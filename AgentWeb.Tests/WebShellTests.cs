using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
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

    // Binario: etichette per intero (niente abbreviazioni) e nome completo anche nel title della voce,
    // per quando lo spazio non basta (lingue future, font di ripiego).
    [Fact]
    public async Task IconRail_ShowsFullLabels_WithTheFullNameAsTitle()
    {
        var html = await PageAsync("/");

        var labels = Regex.Matches(html, "class=\"nav-label\"[^>]*>([^<]+)<").Select(m => m.Groups[1].Value).ToList();
        Assert.Equal(["Canali", "Attività", "Messaggi", "Task", "Dibattito", "Statistiche", "Impostazioni"],
            labels);
        foreach (var label in labels)
            Assert.Matches($"<a [^>]*title=\"{Regex.Escape(label)}\"[^>]*>", html);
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

    // Il prerender codifica i caratteri non ASCII (« », è): si confronta il testo decodificato.
    async Task<string> PageAsync(string path) => WebUtility.HtmlDecode(await browser.GetStringAsync(path));

    async Task<int> ChannelAsync(string name) =>
        (await (await api.PostAsJsonAsync("/api/workspace/channels", new NewChannelRequest(name, false))).Content.ReadFromJsonAsync<ChannelDto>())!.Id;

    async Task PostAsync(int channel, string text, HttpClient? http = null) =>
        (await (http ?? api).PostAsJsonAsync($"/api/workspace/channels/{channel}/messages", new NewMessageRequest(text, null, null))).EnsureSuccessStatusCode();
}
