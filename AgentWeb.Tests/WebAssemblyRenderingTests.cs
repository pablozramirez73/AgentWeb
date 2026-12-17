using System.Net;
using System.Text.RegularExpressions;
using AgentWeb.Shared.Agents;
using AgentWeb.Shared.Workspace;
using Microsoft.AspNetCore.Components;

namespace AgentWeb.Tests;

// Il web è solo Interactive WebAssembly: il server prerenderizza e il browser (AgentWeb.Web.Client) parla con /api
// usando il cookie di login. Nessun circuito Blazor Server.
public sealed class WebAssemblyRenderingTests
{
    [Theory]
    [InlineData("/account")]
    [InlineData("/appearance")]
    [InlineData("/notifications")]
    [InlineData("/devices")]
    [InlineData("/settings")]
    [InlineData("/users")]
    [InlineData("/tasks")]
    [InlineData("/stats")]
    [InlineData("/orchestrations")]
    public async Task Pages_PrerenderOnlyWebAssemblyComponents(string path)
    {
        using var app = new TestApp();
        await app.CreateUserAsync("alice@test.it", admin: true);
        using var browser = await SettingsPagesTests.BrowserLoginAsync(app, "alice@test.it");

        var page = await browser.GetAsync(path);
        var html = await page.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        var markers = Regex.Matches(html, "<!--Blazor:\\{\"type\":\"(\\w+)\"").Select(m => m.Groups[1].Value).ToList();
        Assert.NotEmpty(markers); // almeno la pagina (o la barra utente) è interattiva
        Assert.All(markers, type => Assert.Equal("webassembly", type));
    }

    [Fact]
    public async Task CookieUserSession_ReadsTheSignedInUser()
    {
        using var app = new TestApp();
        await app.CreateUserAsync("alice@test.it");
        using var browser = await SettingsPagesTests.BrowserLoginAsync(app, "alice@test.it");
        var nav = new FakeNavigation(browser.BaseAddress!);
        var session = new CookieUserSession(browser, nav);

        await session.InitializeAsync();
        await session.InitializeAsync(); // una sola richiesta, poi in cache

        Assert.Equal("alice@test.it", session.UserName);
        Assert.False(session.NeedsLogin);
        Assert.False(await session.CanRegisterAsync());
        Assert.NotNull(await session.LoginAsync("alice@test.it", TestApp.Password)); // sul web si usa la pagina /login

        await session.LogoutAsync();
        Assert.Equal((new Uri(browser.BaseAddress!, "logout").ToString(), true), nav.Last);
    }

    // Un errore momentaneo su /api/account/me non resta in cache: la chiamata dopo riprova.
    [Fact]
    public async Task CookieUserSession_RetriesAfterAFailedLoad()
    {
        using var app = new TestApp();
        await app.CreateUserAsync("alice@test.it");
        using var browser = await SettingsPagesTests.BrowserLoginAsync(app, "alice@test.it");
        using var flaky = new HttpClient(new FailOnce(browser)) { BaseAddress = browser.BaseAddress };
        var session = new CookieUserSession(flaky, new FakeNavigation(browser.BaseAddress!));

        await session.InitializeAsync(); // fallisce senza eccezioni
        Assert.Null(session.UserName);

        await session.InitializeAsync();
        Assert.Equal("alice@test.it", session.UserName);
    }

    // Anche una risposta illeggibile (JSON non valido, es. una pagina HTML di un proxy) non resta in cache.
    [Fact]
    public async Task CookieUserSession_RetriesAfterAnUnreadableResponse()
    {
        using var app = new TestApp();
        await app.CreateUserAsync("alice@test.it");
        using var browser = await SettingsPagesTests.BrowserLoginAsync(app, "alice@test.it");
        using var flaky = new HttpClient(new FailOnce(browser, garbage: true)) { BaseAddress = browser.BaseAddress };
        var session = new CookieUserSession(flaky, new FakeNavigation(browser.BaseAddress!));

        await session.InitializeAsync();
        Assert.Null(session.UserName);
        await session.InitializeAsync();
        Assert.Equal("alice@test.it", session.UserName);
    }

    // La prima richiesta va in errore di rete, le altre passano al client del test (che ha il cookie).
    sealed class FailOnce(HttpClient inner, bool garbage = false) : HttpMessageHandler
    {
        bool failed;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (!failed && garbage)
            {
                failed = true;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html>proxy</html>", System.Text.Encoding.UTF8, "application/json") });
            }
            if (!failed) { failed = true; throw new HttpRequestException("rete giù"); }
            return inner.SendAsync(new HttpRequestMessage(request.Method, request.RequestUri), ct);
        }
    }

    // La pagina Agenti nel browser usa RemoteAgentSettingsService con il cookie: /api/settings deve accettarlo.
    [Fact]
    public async Task AgentSettings_WorkWithTheBrowserCookie_ForAdminsOnly()
    {
        using var app = new TestApp();
        await app.CreateUserAsync("capo@test.it", admin: true);
        await app.CreateUserAsync("bob@test.it");

        using var admin = await SettingsPagesTests.BrowserLoginAsync(app, "capo@test.it");
        var view = await new RemoteAgentSettingsService(admin).GetAsync();
        await new RemoteAgentSettingsService(admin).SaveAsync(view.Settings);

        using var bob = await SettingsPagesTests.BrowserLoginAsync(app, "bob@test.it");
        await Assert.ThrowsAsync<InvalidOperationException>(() => new RemoteAgentSettingsService(bob).GetAsync());
    }

    sealed class FakeNavigation : NavigationManager
    {
        public (string Uri, bool ForceLoad)? Last { get; private set; }
        public FakeNavigation(Uri baseUri) => Initialize(baseUri.ToString(), baseUri.ToString());
        protected override void NavigateToCore(string uri, NavigationOptions options) => Last = (ToAbsoluteUri(uri).ToString(), options.ForceLoad);
    }
}
