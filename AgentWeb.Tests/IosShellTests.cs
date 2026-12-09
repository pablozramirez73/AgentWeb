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

    // Il layout da telefono (tab bar, canali a tutto schermo) è lo stesso su iPhone e Android; mai sul desktop.
    [Theory]
    [InlineData("iOS", true)]
    [InlineData("iPadOS", true)]
    [InlineData("Android", true)]
    [InlineData("android", true)]
    [InlineData("MacCatalyst", false)]
    [InlineData("WinUI", false)]
    [InlineData("", false)]
    public void NativeShell_UsesMobileLayout_OnIPhoneAndAndroid(string platform, bool expected) =>
        Assert.Equal(expected, new NativeShell(platform).UsesMobileLayout);

    [Theory]
    [InlineData("1.1", "2", "a1b2c3d", "1.1 (build 2) · a1b2c3d")]
    [InlineData("1.1", "2", null, "1.1 (build 2)")]
    [InlineData("1.1", "", null, "1.1")]
    [InlineData(null, "2", "a1b2c3d", null)]
    public void NativeShell_VersionLabel(string? version, string? build, string? commit, string? expected) =>
        Assert.Equal(expected, new NativeShell("iOS", version, build, commit).VersionLabel);

    [Theory]
    [InlineData("1.0.0+a1b2c3d4e5f60718", "a1b2c3d")]
    [InlineData("1.0.0+abc", "abc")]
    [InlineData("1.0.0", null)]
    [InlineData("1.0.0+", null)]
    [InlineData(null, null)]
    public void NativeShell_CommitFrom_InformationalVersion(string? informational, string? expected) =>
        Assert.Equal(expected, NativeShell.CommitFrom(informational));

    // La versione dell'app compare solo nell'app (NativeShell); sul sito l'account non la mostra.
    [Fact]
    public async Task Website_Account_HasNoAppVersion()
    {
        var html = await PageAsync("/account");
        Assert.Contains("Cambia password", html);
        Assert.DoesNotContain("Versione dell'app", html);
    }

    [Fact]
    public async Task Website_ChannelList_KeepsTheWebShell_WithoutIosMarkup()
    {
        var html = await PageAsync("/");

        Assert.Contains("class=\"topbar\"", html);
        Assert.Contains("class=\"workspace  panel-auto\"", html); // sito: pannello di dettaglio automatico, niente ios-home
        AssertNoIosMarkup(html);
    }

    [Fact]
    public async Task Website_Conversation_KeepsPanelTabsAndComposer_WithoutIosMarkup()
    {
        var id = (await (await api.PostAsJsonAsync("/api/workspace/channels", new NewChannelRequest("generale", false))).Content.ReadFromJsonAsync<ChannelDto>())!.Id;

        (await api.PostAsJsonAsync($"/api/workspace/channels/{id}/messages", new NewMessageRequest("ciao dal web", null, null))).EnsureSuccessStatusCode();

        var page = await browser.GetAsync($"/channels/{id}");
        var html = WebUtility.HtmlDecode(await page.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Contains("class=\"details-tabs\"", html);   // Dettagli, Task, Memoria nel pannello a destra
        Assert.Contains("class=\"composer composer-box\"", html);
        Assert.Contains("class=\"composer-hint \"", html);
        Assert.Contains("ciao dal web", html); // il messaggio c'è, ma senza tabindex (serve solo al tocco su iPhone)
        AssertNoIosMarkup(html);
    }

    // Pagina Task: il sito tiene board e filtri; l'elenco a sezioni con la testata pesca è solo dell'app per iPhone.
    [Fact]
    public async Task Website_Tasks_KeepsBoardAndToolbar_WithoutIosMarkup()
    {
        var html = await PageAsync("/tasks");

        Assert.Contains("class=\"tasks-page\"", html);
        Assert.Contains("class=\"toolbar\"", html);
        AssertNoIosMarkup(html);
        foreach (var marker in new[] { "ios-tasks", "ios-task-section", "Creati da te" })
            Assert.DoesNotContain(marker, html);
    }

    [Fact]
    public void TaskGroups_EachTaskOnce_AssignedBeforeStarted()
    {
        static TaskDto Task(int id, string? assignee, string createdBy) =>
            new(id, 1, $"t{id}", "", assignee, false, WorkStatus.Todo, null, createdBy, DateTimeOffset.UtcNow);
        var me = "alice@test.it";

        var groups = TaskGroups.Split(
        [
            Task(1, me, "bob@test.it"),          // assegnato a me
            Task(2, "Alice@Test.it", me),        // creato e assegnato a me: solo tra gli assegnati (email senza distinzione di maiuscole)
            Task(3, null, me),                   // creato da me, senza assegnatario
            Task(4, "bob@test.it", me),          // creato da me, assegnato ad altri
            Task(5, "bob@test.it", "bob@test.it"),
        ], me);

        Assert.Equal([1, 2], groups.AssignedToMe.Select(t => t.Id));
        Assert.Equal([3, 4], groups.StartedByMe.Select(t => t.Id));
        Assert.Equal([5], groups.Others.Select(t => t.Id));
    }

    static void AssertNoIosMarkup(string html)
    {
        foreach (var marker in new[] { "ios-tabbar", "ios-head", "ios-home", "ios-room", "composer-ios", "tabindex=\"-1\"" })
            Assert.DoesNotContain(marker, html);
    }

    async Task<string> PageAsync(string path) => WebUtility.HtmlDecode(await browser.GetStringAsync(path));
}
