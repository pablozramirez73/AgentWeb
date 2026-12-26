using System.Net;
using System.Text.RegularExpressions;

namespace AgentWeb.Tests;

// Le sezioni delle impostazioni condividono il menu a sinistra e si aprono (prerender) per un utente collegato dal browser.
public sealed class SettingsPagesTests
{
    [Theory]
    [InlineData("/account", "Account", "Cambia password")]
    [InlineData("/appearance", "Aspetto", "Segue il dispositivo")]
    [InlineData("/notifications", "Notifiche", "Qualcuno mi menziona")]
    [InlineData("/devices", "Sicurezza e dispositivi", "Verifica in due passaggi")]
    [InlineData("/settings", "Agenti", "Server MCP")]
    [InlineData("/users", "Utenti", "Crea utente")]
    public async Task EverySection_HasTheSettingsMenu(string path, string title, string content)
    {
        using var app = new TestApp();
        await app.CreateUserAsync("alice@test.it", admin: true);
        using var browser = await BrowserLoginAsync(app, "alice@test.it");

        var page = await browser.GetAsync(path);
        var html = await page.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Contains("Cerca nelle impostazioni", html);
        Assert.Matches($"class=\"settings-title\"[^>]*>{title}<", html); // [^>]*: l'attributo dell'isolamento CSS
        Assert.Contains(content, html);
    }

    // Il token API vale per MCP e per gli agenti esposti via A2A: la pagina lo dice e mostra l'indirizzo /a2a/<nome>.
    [Fact]
    public async Task AppearancePage_HasContrastSwitcher_AndThemeJsSupportsHighContrast()
    {
        using var app = new TestApp();
        await app.CreateUserAsync("alice@test.it");
        using var browser = await BrowserLoginAsync(app, "alice@test.it");

        var html = WebUtility.HtmlDecode(await (await browser.GetAsync("/appearance")).Content.ReadAsStringAsync());
        Assert.Contains("Contrasto", html);
        Assert.Contains("Alto contrasto", html);
        Assert.Contains("name=\"contrast\"", html);

        var js = await browser.GetStringAsync("/_content/AgentWeb.Shared/theme.js");
        Assert.Contains("agentweb-contrast", js);
        Assert.Contains("prefers-contrast: more", js);
        Assert.Contains("getContrast", js);
        Assert.Contains("setContrast", js);
    }

    // Il token API vale per MCP e per gli agenti esposti via A2A: la pagina lo dice e mostra l'indirizzo /a2a/<nome>.
    [Fact]
    public async Task DevicesPage_ExplainsTheTokenAlsoForA2A()
    {
        using var app = new TestApp();
        await app.CreateUserAsync("alice@test.it");
        using var browser = await BrowserLoginAsync(app, "alice@test.it");
        var html = await (await browser.GetAsync("/devices")).Content.ReadAsStringAsync();
        Assert.Contains("Token per agenti esterni (MCP e A2A)", html);
        Assert.Contains("/a2a/&lt;nome&gt;", html);
    }

    // Agenti: come Utenti, voce del menu e pagina solo per gli amministratori. Prima un utente normale vedeva
    // un modulo vuoto con "Impossibile leggere le impostazioni: … 403".
    [Fact]
    public async Task AgentsSection_IsOnlyForAdmins()
    {
        using var app = new TestApp();
        await app.CreateUserAsync("capo@test.it", admin: true);
        await app.CreateUserAsync("bob@test.it");

        using var admin = await BrowserLoginAsync(app, "capo@test.it");
        Assert.Contains("href=\"settings\"", await (await admin.GetAsync("/account")).Content.ReadAsStringAsync());

        using var bob = await BrowserLoginAsync(app, "bob@test.it");
        Assert.DoesNotContain("href=\"settings\"", await (await bob.GetAsync("/account")).Content.ReadAsStringAsync());
        var page = await bob.GetAsync("/settings");
        var denied = WebUtility.HtmlDecode(await page.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Contains("Solo gli amministratori possono vedere e modificare gli agenti.", denied);
        Assert.DoesNotContain("Impossibile leggere le impostazioni", denied);
        Assert.DoesNotContain("Server MCP", denied);
    }

    // Utenti: la voce del menu e la pagina sono solo per gli amministratori.
    [Fact]
    public async Task UsersSection_IsOnlyForAdmins()
    {
        using var app = new TestApp();
        await app.CreateUserAsync("capo@test.it", admin: true);
        await app.CreateUserAsync("bob@test.it");

        using var admin = await BrowserLoginAsync(app, "capo@test.it");
        var adminHtml = await (await admin.GetAsync("/account")).Content.ReadAsStringAsync();
        Assert.Contains("href=\"users\"", adminHtml);
        var usersHtml = await (await admin.GetAsync("/users")).Content.ReadAsStringAsync();
        Assert.Contains("bob@test.it", usersHtml);
        Assert.Contains("Account (2/5)", usersHtml);

        using var bob = await BrowserLoginAsync(app, "bob@test.it");
        var bobHtml = await (await bob.GetAsync("/account")).Content.ReadAsStringAsync();
        Assert.DoesNotContain("href=\"users\"", bobHtml);
        var denied = await (await bob.GetAsync("/users")).Content.ReadAsStringAsync();
        Assert.Contains("Solo gli amministratori possono gestire gli utenti.", denied);
        Assert.DoesNotContain("capo@test.it", denied);
        Assert.DoesNotContain("Crea utente</button>", denied);
    }

    internal static async Task<HttpClient> BrowserLoginAsync(TestApp app, string email)
    {
        var browser = app.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var login = await (await browser.GetAsync("/login")).Content.ReadAsStringAsync();
        var field = Regex.Match(login, "name=\"([^\"]+)\" value=\"([^\"]+)\"");
        var r = await browser.PostAsync("/account/login", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            [field.Groups[1].Value] = WebUtility.HtmlDecode(field.Groups[2].Value), ["email"] = email, ["password"] = TestApp.Password,
        }));
        Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
        return browser;
    }
}
