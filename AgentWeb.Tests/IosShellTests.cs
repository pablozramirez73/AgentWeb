using System.Net;
using System.Net.Http.Json;
using AgentWeb.Shared.Services;
using AgentWeb.Shared.Workspace;

namespace AgentWeb.Tests;

// Layout "nativo" per iPhone: lo attiva solo il NativeShell che l'app MAUI passa a cascata (AppRoot).
// Il sito non lo passa, quindi il suo HTML resta quello del guscio web: nessun markup iOS nel prerender.
public sealed class IosShellTests : IAsyncLifetime
{
    readonly TestApp app = new();
    HttpClient browser = null!, api = null!;

    public async Task InitializeAsync()
    {
        await app.CreateUserAsync("alice@test.it");
        browser = await SettingsPagesTests.BrowserLoginAsync(app, "alice@test.it");
        api = await app.LoginAsync("alice@test.it");
    }

    public Task DisposeAsync() { browser.Dispose(); api.Dispose(); app.Dispose(); return Task.CompletedTask; }

    [Theory]
    [InlineData("iOS", true)]
    [InlineData("ios", true)]
    [InlineData("iPadOS", true)]
    [InlineData("Android", false)]
    [InlineData("MacCatalyst", false)]
    [InlineData("", false)]
    public void NativeShell_IsIos_OnlyOnIPhoneAndIPad(string platform, bool expected) =>
        Assert.Equal(expected, new NativeShell(platform).IsIos);

    [Fact]
    public async Task Website_ChannelList_KeepsTheWebShell_WithoutIosMarkup()
    {
        var html = await PageAsync("/");

        Assert.Contains("class=\"topbar\"", html);
        Assert.Contains("class=\"workspace \"", html);
        AssertNoIosMarkup(html);
    }

    [Fact]
    public async Task Website_Conversation_KeepsTabsAndComposer_WithoutIosMarkup()
    {
        var id = (await (await api.PostAsJsonAsync("/api/workspace/channels", new NewChannelRequest("generale", false))).Content.ReadFromJsonAsync<ChannelDto>())!.Id;

        (await api.PostAsJsonAsync($"/api/workspace/channels/{id}/messages", new NewMessageRequest("ciao dal web", null, null))).EnsureSuccessStatusCode();

        var page = await browser.GetAsync($"/channels/{id}");
        var html = WebUtility.HtmlDecode(await page.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Contains("class=\"nav-tabs\"", html);
        Assert.Contains("class=\"composer\"", html);
        Assert.Contains("class=\"composer-hint \"", html);
        Assert.Contains("ciao dal web", html); // il messaggio c'è, ma senza tabindex (serve solo al tocco su iPhone)
        AssertNoIosMarkup(html);
    }

    static void AssertNoIosMarkup(string html)
    {
        foreach (var marker in new[] { "ios-tabbar", "ios-head", "ios-home", "ios-room", "composer-ios", "tabindex=\"-1\"" })
            Assert.DoesNotContain(marker, html);
    }

    async Task<string> PageAsync(string path) => WebUtility.HtmlDecode(await browser.GetStringAsync(path));
}
