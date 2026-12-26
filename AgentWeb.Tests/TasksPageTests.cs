using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using AgentWeb.Shared.Pages;
using AgentWeb.Shared.Services;
using AgentWeb.Shared.Workspace;
using AgentWeb.Web;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.HtmlRendering.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentWeb.Tests;

// Uno stato che questa versione non conosce (salvato da un'altra versione del server) non deve bloccare la pagina Task:
// nell'app restava su "Caricamento…" con "Si è verificato un errore imprevisto".
public sealed class TasksPageTests
{
    const string Me = "alice@test.it";
    const WorkStatus Unknown = (WorkStatus)6;

    [Theory]
    [InlineData("iOS")]
    [InlineData("Android")]
    [InlineData(null)] // sito: board
    public async Task UnknownStatus_IsShown_AndTheOtherTasksToo(string? platform)
    {
        var html = await RenderAsync<Tasks>(platform, [Item(1, "Task normale", WorkStatus.Todo), Item(2, "Task strano", Unknown)]);

        Assert.Contains("Task normale", html);
        Assert.Contains("Task strano", html);
        Assert.Contains("Sconosciuto", html);
        Assert.DoesNotContain("Caricamento", html);
    }

    // Il filtro "Chiuso" trova anche lo stato sconosciuto, che la board mostra tra i chiusi; gli altri filtri no.
    [Theory]
    [InlineData(WorkStatus.Closed, true)]
    [InlineData(WorkStatus.Todo, false)]
    public async Task StatusFilter_TreatsAnUnknownStatusAsClosed(WorkStatus filter, bool shown)
    {
        var html = await RenderAsync<FilteredTasks>("iOS", [Item(2, "Task strano", Unknown)],
            new() { [nameof(FilteredTasks.Status)] = filter.ToString() });

        Assert.Equal(shown, html.Contains("Task strano"));
    }

    [Fact]
    public async Task Stats_ShowAnUnknownStatusByName()
    {
        var html = await RenderAsync<Stats>(null, [Item(2, "Task strano", Unknown)]);

        Assert.Contains("Sconosciuto", html);
        Assert.DoesNotContain("stats.status.", html);
    }

    [Theory]
    [InlineData(WorkStatus.Todo, false)]
    [InlineData(WorkStatus.InProgress, false)]
    [InlineData(WorkStatus.Done, true)]
    [InlineData(WorkStatus.Failed, true)]
    [InlineData(WorkStatus.Backlog, true)]
    [InlineData(WorkStatus.Closed, true)]
    [InlineData(Unknown, true)]
    public void CanReopen_EverythingNotAlreadyOpen_UnknownIncluded(WorkStatus status, bool expected) =>
        Assert.Equal(expected, TaskStatusText.CanReopen(status));

    // Il pulsante "Riapri" su un task salvato con uno stato sconosciuto deve funzionare anche sul server.
    [Fact]
    public async Task Api_ReopensATaskWithAnUnknownStatus()
    {
        using var app = new TestApp();
        await app.CreateUserAsync(Me);
        using var alice = await app.LoginAsync(Me);
        var channel = (await (await alice.PostAsJsonAsync("/api/workspace/channels", new { name = "stati" })).Content.ReadFromJsonAsync<ChannelDto>())!.Id;
        var task = (await (await alice.PostAsJsonAsync($"/api/workspace/channels/{channel}/tasks", new NewTaskRequest("t", "", null))).Content.ReadFromJsonAsync<TaskDto>())!;
        await using var db = await app.Services.GetRequiredService<IDbContextFactory<AppDb>>().CreateDbContextAsync();
        await db.Tasks.Where(t => t.Id == task.Id).ExecuteUpdateAsync(u => u.SetProperty(t => t.Status, Unknown));

        (await alice.PostAsJsonAsync($"/api/workspace/tasks/{task.Id}/status", new { status = WorkStatus.Todo })).EnsureSuccessStatusCode();

        Assert.Equal(WorkStatus.Todo, (await db.Tasks.AsNoTracking().SingleAsync(t => t.Id == task.Id)).Status);
    }

    [Fact]
    public void EveryKnownStatus_HasALabel() =>
        Assert.All(Enum.GetValues<WorkStatus>(), s => Assert.DoesNotContain("task.status", TaskStatusText.Label(s)));

    [Fact]
    public async Task Api_RejectsAStatusThatDoesNotExist()
    {
        using var app = new TestApp();
        await app.CreateUserAsync(Me);
        using var alice = await app.LoginAsync(Me);
        var channel = (await (await alice.PostAsJsonAsync("/api/workspace/channels", new { name = "stati" })).Content.ReadFromJsonAsync<ChannelDto>())!.Id;
        var task = (await (await alice.PostAsJsonAsync($"/api/workspace/channels/{channel}/tasks", new NewTaskRequest("t", "", null))).Content.ReadFromJsonAsync<TaskDto>())!;

        var r = await alice.PostAsJsonAsync($"/api/workspace/tasks/{task.Id}/status", new { status = 6 });

        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        await using var db = await app.Services.GetRequiredService<IDbContextFactory<AppDb>>().CreateDbContextAsync();
        Assert.Equal(WorkStatus.Todo, (await db.Tasks.SingleAsync(t => t.Id == task.Id)).Status);
    }

    static TaskDto Item(int id, string title, WorkStatus status) => new(id, 1, title, "", null, false, status, null, Me, DateTimeOffset.UtcNow);

    // La pagina con una casella del filtro per stato già scelta (il renderer statico non ha clic).
    sealed class FilteredTasks : Tasks
    {
        [Parameter] public string Status { get; set; } = "";
        protected override void OnParametersSet() =>
            ((HashSet<string>)typeof(Tasks).GetField("statusFilter", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(this)!).Add(Status);
    }

    static async Task<string> RenderAsync<TPage>(string? platform, List<TaskDto> tasks, Dictionary<string, object>? parameters = null) where TPage : IComponent
    {
        var ws = DispatchProxy.Create<IWorkspaceClient, FakeWorkspace>();
        ((FakeWorkspace)(object)ws).Tasks = tasks;
        await using var services = new ServiceCollection().AddSingleton(ws).AddSingleton<NavigationManager, FakeNavigation>().BuildServiceProvider();
        await using var renderer = new PageRenderer(services);
        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            RenderFragment page = b => { b.OpenComponent<TPage>(0); b.AddMultipleAttributes(1, parameters); b.CloseComponent(); };
            var root = renderer.BeginRenderingComponent(typeof(CascadingValue<NativeShell?>), ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["Value"] = platform is null ? null : new NativeShell(platform),
                ["ChildContent"] = page,
            }));
            await root.QuiescenceTask;
            using var html = new StringWriter();
            root.WriteHtmlTo(html);
            return WebUtility.HtmlDecode(html.ToString());
        });
    }

    // Come la BlazorWebView dell'app: @rendermode della pagina non conta, il componente si crea e basta.
    internal sealed class PageRenderer(IServiceProvider services) : StaticHtmlRenderer(services, NullLoggerFactory.Instance)
    {
        protected override IComponent ResolveComponentForRenderMode(Type componentType, int? parentComponentId, IComponentActivator componentActivator, IComponentRenderMode renderMode) =>
            componentActivator.CreateInstance(componentType);
    }

    sealed class FakeNavigation : NavigationManager
    {
        public FakeNavigation() => Initialize("http://localhost/", "http://localhost/");
    }

    public class FakeWorkspace : DispatchProxy
    {
        public List<TaskDto> Tasks { get; set; } = [];

        protected override object? Invoke(MethodInfo? method, object?[]? args) => method!.Name switch
        {
            nameof(IWorkspaceClient.WhoAmIAsync) => Later(Me),
            nameof(IWorkspaceClient.GetChannelsAsync) => Later(new List<ChannelDto> { new(1, "generale") }),
            nameof(IWorkspaceClient.GetAllTasksAsync) => Later(Tasks),
            nameof(IWorkspaceClient.GetStatsAsync) => Later(new StatsDto(7, [new(DateOnly.FromDateTime(DateTime.UtcNow), 1, 0, 1, 1, 1)], [], [], [],
                [.. Tasks.GroupBy(t => t.Status).Select(g => new StatusCountDto(g.Key, g.Count()))])),
            _ => throw new NotSupportedException(method.Name),
        };

        static async Task<T> Later<T>(T value) { await Task.Yield(); return value; }
    }
}
