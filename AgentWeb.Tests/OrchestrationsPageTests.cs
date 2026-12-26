using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using AgentWeb.Shared.Pages;
using AgentWeb.Shared.Workspace;
using AgentWeb.Web;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace AgentWeb.Tests;

// Il grafo del workflow nella pagina Orchestrazioni: un errore passeggero non lo nasconde fino alla riapertura della pagina,
// un server più vecchio (404) non riceve una richiesta a ogni aggiornamento. Client vero, risposte HTTP finte.
public sealed class OrchestrationsPageTests
{
    [Fact]
    public async Task TransientError_TheGraphComesWithTheNextRefresh()
    {
        var (html, asked) = await RenderAsync(HttpStatusCode.ServiceUnavailable, HttpStatusCode.OK);

        Assert.Contains("Lavoro lungo", html);
        Assert.Contains("wf-graph-box", html);
        Assert.Equal(2, asked); // riuscita: al terzo caricamento non si richiede
    }

    [Fact]
    public async Task ServerWithoutTheGraph_IsAskedOnce()
    {
        var (html, asked) = await RenderAsync(HttpStatusCode.NotFound);

        Assert.Contains("Lavoro lungo", html); // la pagina resta, senza disegno
        Assert.DoesNotContain("wf-graph-box", html);
        Assert.Equal(1, asked);
    }

    // Apre la pagina e la aggiorna due volte; graph: gli esiti delle richieste del grafo, l'ultimo vale anche per le successive.
    static async Task<(string Html, int Asked)> RenderAsync(params HttpStatusCode[] graph)
    {
        var server = new FakeServer(graph);
        await using var ws = new RemoteWorkspaceClient(new HttpClient(server) { BaseAddress = new("http://localhost/") });
        await using var services = new ServiceCollection().AddSingleton<IWorkspaceClient>(ws).BuildServiceProvider();
        await using var renderer = new TasksPageTests.PageRenderer(services);
        var html = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var root = renderer.BeginRenderingComponent(typeof(RefreshedPage), ParameterView.Empty);
            await root.QuiescenceTask;
            using var text = new StringWriter();
            root.WriteHtmlTo(text);
            return WebUtility.HtmlDecode(text.ToString());
        });
        return (html, server.GraphRequests);
    }

    // La pagina dopo due giri del suo timer (che nel renderer statico non parte).
    sealed class RefreshedPage : Orchestrations
    {
        protected override async Task OnInitializedAsync()
        {
            await base.OnInitializedAsync();
            var load = typeof(Orchestrations).GetMethod("LoadAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            for (var i = 0; i < 2; i++) await (Task)load.Invoke(this, null)!;
        }
    }

    sealed class FakeServer(HttpStatusCode[] graph) : HttpMessageHandler
    {
        public int GraphRequests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => Task.FromResult(request.RequestUri!.AbsolutePath switch
        {
            "/api/workspace/workflows/graph" => Graph(),
            "/api/workspace/workflows" => Ok(new List<WorkflowRunDto> { new(1, 1, "Lavoro lungo", "Capo", DateTimeOffset.UtcNow, null, WorkflowPhases.Plan, WorkflowPhases.Running, false, []) }),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound) { RequestMessage = request }, // es. i dibattiti: la pagina ne fa a meno
        });

        HttpResponseMessage Graph()
        {
            var status = graph[Math.Min(GraphRequests++, graph.Length - 1)];
            return status == HttpStatusCode.OK ? Ok(WorkflowGraph.ForTasks) : new HttpResponseMessage(status);
        }

        static HttpResponseMessage Ok<T>(T body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
    }
}
