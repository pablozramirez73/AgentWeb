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
        var html = await RenderAsync(platform, [Item(1, "Task normale", WorkStatus.Todo), Item(2, "Task strano", Unknown)]);

        Assert.Contains("Task normale", html);
        Assert.Contains("Task strano", html);
        Assert.Contains("Sconosciuto", html);
        Assert.DoesNotContain("Caricamento", html);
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

    static async Task<string> RenderAsync(string? platform, List<TaskDto> tasks)
    {
        var ws = DispatchProxy.Create<IWorkspaceClient, FakeWorkspace>();
        ((FakeWorkspace)(object)ws).Tasks = tasks;
        await using var services = new ServiceCollection().AddSingleton(ws).BuildServiceProvider();
        await using var renderer = new PageRenderer(services);
        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            RenderFragment page = b => { b.OpenComponent<Tasks>(0); b.CloseComponent(); };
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
    sealed class PageRenderer(IServiceProvider services) : StaticHtmlRenderer(services, NullLoggerFactory.Instance)
    {
        protected override IComponent ResolveComponentForRenderMode(Type componentType, int? parentComponentId, IComponentActivator componentActivator, IComponentRenderMode renderMode) =>
            componentActivator.CreateInstance(componentType);
    }

    public class FakeWorkspace : DispatchProxy
    {
        public List<TaskDto> Tasks { get; set; } = [];

        protected override object? Invoke(MethodInfo? method, object?[]? args) => method!.Name switch
        {
            nameof(IWorkspaceClient.WhoAmIAsync) => Later(Me),
            nameof(IWorkspaceClient.GetChannelsAsync) => Later(new List<ChannelDto> { new(1, "generale") }),
            nameof(IWorkspaceClient.GetAllTasksAsync) => Later(Tasks),
            _ => throw new NotSupportedException(method.Name),
        };

        static async Task<T> Later<T>(T value) { await Task.Yield(); return value; }
    }
}
