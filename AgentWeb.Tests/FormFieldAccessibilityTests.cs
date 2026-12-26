using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.RegularExpressions;
using AgentWeb.Shared.Agents;
using AgentWeb.Shared.Layout;
using AgentWeb.Shared.Pages;
using AgentWeb.Shared.Workspace;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;

namespace AgentWeb.Tests;

// Verifica accessibilità (WCAG 2.2 SC 1.3.1, 1.3.5, 3.3.1, 3.3.2, 4.1.2) del componente condiviso FormField
// e delle sei viste rifattorizzate (Settings, Account, Devices, Channels, Orchestrations, LoginForm).
public sealed partial class FormFieldAccessibilityTests
{
    [Fact]
    public void AgentSettings_ValidateDetailed_MapsFieldTargetsAndPreservesValidateMessages()
    {
        var duplicateA = new LocalAgentConfig
        {
            Name = "DupBot",
            Prompt = "",
            Enabled = true,
            TimeoutMinutes = AgentSettings.MaxTimeoutMinutes + 1,
            TokenBudget = -10,
            Llm = new LlmProviderConfig { Kind = LlmKinds.Anthropic, Url = "not-a-url", ApiKey = "", DefaultModel = "" },
            Files = [new FileRule { Path = "../secret", Read = true }],
        };
        var duplicateB = new LocalAgentConfig
        {
            Name = "DupBot",
            Prompt = "Valid prompt",
            Enabled = true,
            Llm = new LlmProviderConfig { Kind = LlmKinds.OllamaLocal, Url = "http://localhost:11434", DefaultModel = "llama3" },
        };
        var mcp = new McpServerConfig { Name = "", Transport = "stdio", Command = "", Headers = "broken-header" };
        var a2a = new A2AAgentConfig { Name = "Bad Name", Url = "ftp://invalid" };

        var settings = new AgentSettings
        {
            LocalAgents = [duplicateA, duplicateB],
            McpServers = [mcp],
            A2AAgents = [a2a],
        };

        var detailed = settings.ValidateDetailed(allowStdio: false);
        var flat = settings.Validate(allowStdio: false);

        Assert.Equal(flat, detailed.Select(e => e.Message).ToList());
        // Entrambi gli agenti duplicati ricevono l'errore sul campo "name", ma Validate() lo emette una volta sola.
        Assert.Contains(detailed, e => e.Matches(duplicateA, "name"));
        Assert.Contains(detailed, e => e.Matches(duplicateB, "name"));
        Assert.Contains(detailed, e => e.Matches(duplicateA, "prompt"));
        Assert.Contains(detailed, e => e.Matches(duplicateA, "llm-url"));
        Assert.Contains(detailed, e => e.Matches(duplicateA, "llm-apikey"));
        Assert.Contains(detailed, e => e.Matches(duplicateA, "llm-model"));
        Assert.Contains(detailed, e => e.Matches(duplicateA, "timeout"));
        Assert.Contains(detailed, e => e.Matches(duplicateA, "token-budget"));
        Assert.Contains(detailed, e => e.Matches(duplicateA.Files[0], "file-path"));
        Assert.Contains(detailed, e => e.Matches(mcp, "name"));
        Assert.Contains(detailed, e => e.Matches(mcp, "transport"));
        Assert.Contains(detailed, e => e.Matches(mcp, "command"));
        Assert.Contains(detailed, e => e.Matches(mcp, "headers"));
        Assert.Contains(detailed, e => e.Matches(a2a, "name"));
        Assert.Contains(detailed, e => e.Matches(a2a, "url"));
    }

    [Fact]
    public async Task SettingsPage_MultipleCardsAndFailedSave_HasUniqueIdsLabelPairsAndFieldErrors()
    {
        var settings = new AgentSettings
        {
            LocalAgents =
            [
                new LocalAgentConfig
                {
                    Name = "",
                    Prompt = "",
                    Protocol = AgentProtocols.A2A,
                    Llm = new LlmProviderConfig { Kind = LlmKinds.Anthropic, Url = "bad", ApiKey = "", DefaultModel = "" },
                    Files = [new FileRule { Path = "../bad", Read = true }],
                },
                new LocalAgentConfig
                {
                    Name = "DaemonBot",
                    Prompt = "Help",
                    Protocol = AgentProtocols.Internal,
                    Llm = new LlmProviderConfig { Kind = LlmKinds.Daemon, Url = "not-an-email", DefaultModel = "" },
                },
            ],
            McpServers =
            [
                new McpServerConfig { Name = "", Transport = "http", Url = "bad", Headers = "badheader" },
                new McpServerConfig { Name = "LocalMcp", Transport = "stdio", Command = "" },
            ],
            A2AAgents =
            [
                new A2AAgentConfig { Name = "", Url = "bad" },
                new A2AAgentConfig { Name = "PeerTwo", Url = "http://localhost:5048" },
            ],
        };

        var services = new ServiceCollection()
            .AddSingleton<IAgentSettingsService>(new FakeSettingsService(settings))
            .AddSingleton<IUserAdminService>(new FakeAdminService())
            .AddSingleton<NavigationManager>(new FakeNavigationManager("http://localhost/settings"))
            .BuildServiceProvider();

        var html = await RenderAsync<InvalidSaveSettingsPage>(services);

        AssertNoDuplicateIds(html);
        AssertAllLabelsMatchIds(html);
        AssertAllFormControlsHaveLabels(html);
        // Sia il riepilogo in fondo sia gli errori collegati ai campi devono essere presenti.
        Assert.Contains("role=\"alert\"", html);
        Assert.Contains("aria-invalid=\"true\"", html);
        Assert.Contains("class=\"form-error\"", html);
        AssertDescribedByIdsExist(html);
    }

    [Fact]
    public async Task AccountPage_HasAutocompleteVisibleLabelsRulesAndMismatchErrorLinks()
    {
        var services = new ServiceCollection()
            .AddSingleton<IUserSession>(new FakeUserSession())
            .AddSingleton<IAccountClient>(new FakeAccountClient())
            .AddSingleton<IUserAdminService>(new FakeAdminService())
            .AddSingleton<IJSRuntime>(new FakeJsRuntime())
            .AddSingleton<NavigationManager>(new FakeNavigationManager("http://localhost/account"))
            .BuildServiceProvider();

        var initialHtml = await RenderAsync<Account>(services);
        AssertNoDuplicateIds(initialHtml);
        AssertAllLabelsMatchIds(initialHtml);
        AssertAllFormControlsHaveLabels(initialHtml);
        Assert.Contains("id=\"display-name\"", initialHtml);
        Assert.Contains("autocomplete=\"name\"", initialHtml);
        Assert.Contains("for=\"account-current-password\"", initialHtml);
        Assert.Contains("for=\"account-new-password\"", initialHtml);
        Assert.Contains("for=\"account-confirm-password\"", initialHtml);
        Assert.Contains("id=\"account-new-password-help\"", initialHtml);
        Assert.Contains("aria-describedby=\"account-new-password-help\"", initialHtml);
        Assert.DoesNotContain("aria-invalid=\"true\"", initialHtml);

        var mismatchHtml = await RenderAsync<MismatchAccountPage>(services);
        AssertNoDuplicateIds(mismatchHtml);
        AssertAllLabelsMatchIds(mismatchHtml);
        Assert.Contains("id=\"account-confirm-password-error\"", mismatchHtml);
        Assert.Contains("aria-invalid=\"true\"", mismatchHtml);
        AssertDescribedByIdsExist(mismatchHtml);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DevicesPage_HasVisibleLabelsAndUniqueIds(bool twoFactorEnabled)
    {
        var services = new ServiceCollection()
            .AddSingleton<IAccountClient>(new FakeAccountClient(twoFactorEnabled))
            .AddSingleton<IUserAdminService>(new FakeAdminService())
            .AddSingleton<NavigationManager>(new FakeNavigationManager("http://localhost/devices"))
            .BuildServiceProvider();

        var html = await RenderAsync<Devices>(services);

        AssertNoDuplicateIds(html);
        AssertAllLabelsMatchIds(html);
        AssertAllFormControlsHaveLabels(html);
        Assert.Contains(twoFactorEnabled ? "for=\"devices-2fa-disable\"" : "for=\"devices-2fa-enable\"", html);
        Assert.Contains("for=\"devices-token-name\"", html);
        Assert.DoesNotContain("aria-invalid=\"true\"", html);
    }

    [Fact]
    public async Task ChannelsActionCards_MultipleCardsHaveVisibleLabelsAndUniqueIds()
    {
        await using var ws = new RemoteWorkspaceClient(new HttpClient(new OrchestrationsFakeServer()) { BaseAddress = new("http://localhost/") });
        var services = new ServiceCollection()
            .AddSingleton<IWorkspaceClient>(ws)
            .AddSingleton<IJSRuntime>(new FakeJsRuntime())
            .AddSingleton<NavigationManager>(new FakeNavigationManager("http://localhost/channels/1"))
            .BuildServiceProvider();

        var html = await RenderAsync<ActionCardsHarness>(services);

        AssertNoDuplicateIds(html);
        AssertAllLabelsMatchIds(html);
        AssertAllFormControlsHaveLabels(html);
        Assert.Contains("for=\"card-secret-101\"", html);
        Assert.Contains("id=\"card-secret-101\"", html);
        Assert.Contains("for=\"card-secret-102\"", html);
        Assert.Contains("id=\"card-secret-102\"", html);
        Assert.Contains("for=\"card-answer-201\"", html);
        Assert.Contains("id=\"card-answer-201\"", html);
        Assert.Contains("for=\"card-answer-202\"", html);
        Assert.Contains("id=\"card-answer-202\"", html);
    }

    [Fact]
    public async Task OrchestrationsStartForms_ExposeRequiredAndLinkSubmitErrors()
    {
        await using var ws = new RemoteWorkspaceClient(new HttpClient(new OrchestrationsFakeServer()) { BaseAddress = new("http://localhost/") });
        var services = new ServiceCollection()
            .AddSingleton<IWorkspaceClient>(ws)
            .BuildServiceProvider();

        var initialHtml = await RenderAsync<StartTabOrchestrationsPage>(services);
        AssertNoDuplicateIds(initialHtml);
        AssertAllLabelsMatchIds(initialHtml);
        AssertAllFormControlsHaveLabels(initialHtml);
        Assert.Contains("aria-required=\"true\"", initialHtml);
        Assert.DoesNotContain("aria-invalid=\"true\"", initialHtml);

        var failedHtml = await RenderAsync<FailedSubmitOrchestrationsPage>(services);
        AssertNoDuplicateIds(failedHtml);
        AssertAllLabelsMatchIds(failedHtml);
        Assert.Contains("id=\"job-title-error\"", failedHtml);
        Assert.Contains("id=\"audit-target-error\"", failedHtml);
        Assert.Contains("aria-invalid=\"true\"", failedHtml);
        AssertDescribedByIdsExist(failedHtml);
    }

    [Fact]
    public async Task LoginForm_ExposesRequiredAndLinksClientAndServerErrors()
    {
        var services = new ServiceCollection()
            .AddSingleton<IUserSession>(new FakeUserSession(loginError: "Credenziali non valide"))
            .BuildServiceProvider();

        var initialHtml = await RenderAsync<LoginForm>(services);
        AssertNoDuplicateIds(initialHtml);
        AssertAllLabelsMatchIds(initialHtml);
        AssertAllFormControlsHaveLabels(initialHtml);
        Assert.Contains("aria-required=\"true\"", initialHtml);
        Assert.DoesNotContain("aria-invalid=\"true\"", initialHtml);

        var emptyHtml = await RenderAsync<EmptySubmitLoginForm>(services);
        AssertNoDuplicateIds(emptyHtml);
        Assert.Contains("id=\"login-email-error\"", emptyHtml);
        Assert.Contains("id=\"login-password-error\"", emptyHtml);
        Assert.Contains("aria-invalid=\"true\"", emptyHtml);
        AssertDescribedByIdsExist(emptyHtml);

        var serverErrorHtml = await RenderAsync<ServerErrorLoginForm>(services);
        AssertNoDuplicateIds(serverErrorHtml);
        Assert.Contains("id=\"login-error\"", serverErrorHtml);
        Assert.Contains("aria-describedby=\"login-error\"", serverErrorHtml);
        Assert.Contains("aria-invalid=\"true\"", serverErrorHtml);
        AssertDescribedByIdsExist(serverErrorHtml);
    }

    // ---------- Helper di asserzione DOM ----------

    static void AssertNoDuplicateIds(string html)
    {
        var ids = IdAttr().Matches(html).Select(m => m.Groups[1].Value).ToList();
        var dupes = ids.GroupBy(id => id, StringComparer.Ordinal).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
        Assert.Empty(dupes);
    }

    static void AssertAllLabelsMatchIds(string html)
    {
        var ids = IdAttr().Matches(html).Select(m => m.Groups[1].Value).ToHashSet(StringComparer.Ordinal);
        foreach (Match m in LabelTag().Matches(html))
        {
            var tag = m.Value;
            var forMatch = ForAttr().Match(tag);
            if (forMatch.Success)
            {
                Assert.Contains(forMatch.Groups[1].Value, ids);
            }
            else
            {
                // Le sole <label> senza "for" ammesse sono quelle che wrappano direttamente un controllo (<input type="checkbox|radio|file">).
                var idx = m.Index + m.Length;
                var endIdx = html.IndexOf("</label>", idx, StringComparison.OrdinalIgnoreCase);
                Assert.True(endIdx > idx, $"Orphan label without for attribute: {tag}");
                var inner = html[idx..endIdx];
                Assert.True(inner.Contains("<input", StringComparison.OrdinalIgnoreCase), $"Unassociated label without for or wrapped input: {tag}{inner}</label>");
            }
        }
    }

    static void AssertAllFormControlsHaveLabels(string html)
    {
        var labelFors = ForAttr().Matches(html).Select(m => m.Groups[1].Value).ToHashSet(StringComparer.Ordinal);
        // Esclude i controlli di ricerca nella SettingsShell (input type="search" con aria-label) e checkbox/radio/file wrappati in <label>.
        foreach (Match m in ControlTag().Matches(html))
        {
            var tag = m.Value;
            if (tag.Contains("type=\"checkbox\"", StringComparison.OrdinalIgnoreCase)
                || tag.Contains("type=\"radio\"", StringComparison.OrdinalIgnoreCase)
                || tag.Contains("type=\"file\"", StringComparison.OrdinalIgnoreCase)
                || tag.Contains("type=\"search\"", StringComparison.OrdinalIgnoreCase))
                continue;

            var idMatch = IdAttr().Match(tag);
            Assert.True(idMatch.Success, $"Form control missing id attribute: {tag}");
            Assert.Contains(idMatch.Groups[1].Value, labelFors);
        }
    }

    static void AssertDescribedByIdsExist(string html)
    {
        var ids = IdAttr().Matches(html).Select(m => m.Groups[1].Value).ToHashSet(StringComparer.Ordinal);
        foreach (Match m in DescribedByAttr().Matches(html))
        {
            foreach (var token in m.Groups[1].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                Assert.Contains(token, ids);
        }
    }

    static async Task<string> RenderAsync<TComponent>(IServiceProvider services) where TComponent : IComponent
    {
        await using var renderer = new TasksPageTests.PageRenderer(services);
        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var root = renderer.BeginRenderingComponent(typeof(TComponent), ParameterView.Empty);
            await root.QuiescenceTask;
            using var text = new StringWriter();
            root.WriteHtmlTo(text);
            return WebUtility.HtmlDecode(text.ToString());
        });
    }

    [GeneratedRegex(@"\bid=""([^""]+)""")]
    private static partial Regex IdAttr();

    [GeneratedRegex(@"\bfor=""([^""]+)""")]
    private static partial Regex ForAttr();

    [GeneratedRegex(@"\baria-describedby=""([^""]+)""")]
    private static partial Regex DescribedByAttr();

    [GeneratedRegex(@"<label\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex LabelTag();

    [GeneratedRegex(@"<(?:input|select|textarea)\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex ControlTag();

    // ---------- Componenti di test ----------

    sealed class InvalidSaveSettingsPage : Settings
    {
        protected override async Task OnInitializedAsync()
        {
            await base.OnInitializedAsync();
            var save = typeof(Settings).GetMethod("Save", BindingFlags.Instance | BindingFlags.NonPublic)!;
            await (Task)save.Invoke(this, null)!;
        }
    }

    sealed class MismatchAccountPage : Account
    {
        protected override async Task OnInitializedAsync()
        {
            await base.OnInitializedAsync();
            typeof(Account).GetField("currentPassword", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(this, "OldPass1!");
            typeof(Account).GetField("newPassword", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(this, "NewPass1!");
            typeof(Account).GetField("confirmPassword", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(this, "Different1!");
            var change = typeof(Account).GetMethod("ChangePasswordAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            await (Task)change.Invoke(this, null)!;
        }
    }

    sealed class StartTabOrchestrationsPage : Orchestrations
    {
        protected override async Task OnInitializedAsync()
        {
            await base.OnInitializedAsync();
            var select = typeof(Orchestrations).GetMethod("SelectAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            await (Task)select.Invoke(this, ["start"])!;
        }
    }

    sealed class FailedSubmitOrchestrationsPage : Orchestrations
    {
        protected override async Task OnInitializedAsync()
        {
            await base.OnInitializedAsync();
            var select = typeof(Orchestrations).GetMethod("SelectAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            await (Task)select.Invoke(this, ["start"])!;
            var startJob = typeof(Orchestrations).GetMethod("StartJobAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            await (Task)startJob.Invoke(this, null)!;
            var startAudit = typeof(Orchestrations).GetMethod("StartAuditAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            await (Task)startAudit.Invoke(this, null)!;
        }
    }

    sealed class EmptySubmitLoginForm : LoginForm
    {
        protected override async Task OnInitializedAsync()
        {
            await base.OnInitializedAsync();
            var login = typeof(LoginForm).GetMethod("LoginAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            await (Task)login.Invoke(this, null)!;
        }
    }

    sealed class ServerErrorLoginForm : LoginForm
    {
        protected override async Task OnInitializedAsync()
        {
            await base.OnInitializedAsync();
            typeof(LoginForm).GetField("email", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(this, "alice@test.it");
            typeof(LoginForm).GetField("password", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(this, "WrongPass1!");
            var login = typeof(LoginForm).GetMethod("LoginAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            await (Task)login.Invoke(this, null)!;
        }
    }

    sealed class ActionCardsHarness : Channels
    {
        static readonly ActionCardDto[] Cards =
        [
            new(101, 1, 1, null, "Bot", "Provide API key", CardKind.Secret, [], false, null, DateTimeOffset.UtcNow, null, CardStatus.Open, SecretName: "OPENAI_API_KEY", Machine: "devbox"),
            new(102, 1, 2, null, "Bot", "Provide DB token", CardKind.Secret, [], false, null, DateTimeOffset.UtcNow, null, CardStatus.Open, SecretName: "DB_TOKEN", Machine: "devbox"),
            new(201, 1, 3, null, "Bot", "Explain your choice", CardKind.Text, [], false, null, DateTimeOffset.UtcNow, null, CardStatus.Open),
            new(202, 1, 4, null, "Bot", "Pick an option", CardKind.Single, ["Yes", "No"], true, null, DateTimeOffset.UtcNow, null, CardStatus.Open),
        ];

        protected override Task OnInitializedAsync() => Task.CompletedTask;
        protected override Task OnParametersSetAsync() => Task.CompletedTask;

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            var cardMethod = typeof(Channels).GetMethod("Card", BindingFlags.Instance | BindingFlags.NonPublic)!;
            foreach (var c in Cards)
            {
                var fragment = (RenderFragment)cardMethod.Invoke(this, [c])!;
                builder.AddContent(0, fragment);
            }
        }
    }

    // ---------- Fakes ----------

    sealed class FakeSettingsService(AgentSettings settings) : IAgentSettingsService
    {
        public Task<AgentSettingsView> GetAsync(CancellationToken ct = default) => Task.FromResult(new AgentSettingsView(settings, AllowStdio: false, AllowExecute: false));
        public Task SaveAsync(AgentSettings s, CancellationToken ct = default) => Task.CompletedTask;
        public Task<string> TestMcpAsync(McpServerConfig server, CancellationToken ct = default) => Task.FromResult("ok");
        public Task<string> TestLlmAsync(LlmProviderConfig provider, CancellationToken ct = default) => Task.FromResult("ok");
        public Task<List<string>> ListModelsAsync(LlmProviderConfig provider, CancellationToken ct = default) => Task.FromResult<List<string>>([]);
        public Task<string> TestA2AAsync(A2AAgentConfig agent, CancellationToken ct = default) => Task.FromResult("ok");
    }

    sealed class FakeAdminService : IUserAdminService
    {
        public Task<bool> IsAdminAsync() => Task.FromResult(true);
        public Task<List<string>> GetUsersAsync() => Task.FromResult<List<string>>([]);
        public Task CreateUserAsync(string email, string password) => Task.CompletedTask;
        public Task<List<UserAdminDto>> GetUserDetailsAsync() => Task.FromResult<List<UserAdminDto>>([]);
        public Task UpdateUserAsync(string userName, UpdateUserRequest request) => Task.CompletedTask;
        public Task DeleteUserAsync(string userName) => Task.CompletedTask;
    }

    sealed class FakeUserSession(string? loginError = null) : IUserSession
    {
        public event Action? Changed { add { } remove { } }
        public bool NeedsLogin => false;
        public string? UserName => "alice@test.it";
        public Task InitializeAsync() => Task.CompletedTask;
        public Task<string?> LoginAsync(string email, string password, string? code = null) => Task.FromResult(loginError);
        public Task<string?> RegisterAsync(string email, string password) => Task.FromResult(loginError);
        public Task<bool> CanRegisterAsync() => Task.FromResult(false);
        public Task LogoutAsync() => Task.CompletedTask;
    }

    sealed class FakeAccountClient(bool twoFactorEnabled = false) : IAccountClient
    {
        public Uri ServerBase => new("http://localhost/");
        public Task<ProfileDto> GetProfileAsync() => Task.FromResult(new ProfileDto("alice@test.it", "Alice", null, true, false, [], []));
        public Task SaveProfileAsync(string? displayName) => Task.CompletedTask;
        public Task SetAvatarAsync(string? contentType, byte[]? data) => Task.CompletedTask;
        public Task SendConfirmationEmailAsync() => Task.CompletedTask;
        public Task RemoveLoginAsync(string provider) => Task.CompletedTask;
        public Task<NotificationSettingsDto> GetNotificationSettingsAsync() => Task.FromResult(new NotificationSettingsDto(true, true, true));
        public Task SaveNotificationSettingsAsync(NotificationSettingsDto settings) => Task.CompletedTask;
        public Task<PushConfigDto> GetPushConfigAsync() => Task.FromResult(new PushConfigDto("", []));
        public Task RegisterPushDeviceAsync(PushDeviceRequest device) => Task.CompletedTask;
        public Task UnregisterPushDeviceAsync(string token) => Task.CompletedTask;
        public Task<int> SendTestPushAsync() => Task.FromResult(0);
        public Task<List<SessionDto>> GetSessionsAsync() => Task.FromResult<List<SessionDto>>([]);
        public Task RevokeSessionAsync(string id) => Task.CompletedTask;
        public Task<int> RevokeAllSessionsAsync() => Task.FromResult(0);
        public Task<ApiTokenDto> CreateTokenAsync(string name) => Task.FromResult(new ApiTokenDto("1", name, "awt_1_secret"));
        public Task ChangePasswordAsync(string currentPassword, string newPassword) => Task.CompletedTask;
        public Task<TwoFactorDto> GetTwoFactorAsync() => Task.FromResult(new TwoFactorDto(twoFactorEnabled, "ABCDEF123456", "otpauth://totp/AgentWeb:alice"));
        public Task EnableTwoFactorAsync(string code) => Task.CompletedTask;
        public Task DisableTwoFactorAsync(string code) => Task.CompletedTask;
    }

    sealed class FakeNavigationManager : NavigationManager
    {
        public FakeNavigationManager(string uri) => Initialize("http://localhost/", uri);
        protected override void NavigateToCore(string uri, NavigationOptions options) { }
    }

    sealed class FakeJsRuntime : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => ValueTask.FromResult(default(TValue)!);
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) => ValueTask.FromResult(default(TValue)!);
    }

    sealed class OrchestrationsFakeServer : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => Task.FromResult(request.RequestUri!.AbsolutePath switch
        {
            "/api/workspace/workflows" => Ok(new List<WorkflowRunDto>()),
            "/api/workspace/workflows/graph" => new HttpResponseMessage(HttpStatusCode.NotFound),
            "/api/workspace/channels" => Ok(new List<ChannelDto> { new(1, "general") }),
            "/api/workspace/channels/1/agents" => Ok(new ChannelAgentsDto(["Architect"], ["Architect"], true)),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound) { RequestMessage = request },
        });

        static HttpResponseMessage Ok<T>(T body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
    }
}
