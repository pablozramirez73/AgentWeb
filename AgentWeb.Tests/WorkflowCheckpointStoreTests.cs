using System.Text.Json;
using AgentWeb.Web;
using Microsoft.Agents.AI.Workflows;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AgentWeb.Tests;

// Checkpoint dei workflow MAF su Postgres: contratto di ICheckpointStore e ripresa di un workflow dopo un riavvio del server.
public sealed class WorkflowCheckpointStoreTests
{
    static JsonElement Json(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    [Fact]
    public async Task Index_IsInCommitOrder_PerSession_AndFiltersByParent()
    {
        using var app = new TestApp();
        var store = app.Services.GetRequiredService<WorkflowCheckpointStore>();

        var a1 = await store.CreateCheckpointAsync("task-1", Json("""{"n":1}"""));
        var b1 = await store.CreateCheckpointAsync("task-2", Json("""{"n":1}"""));
        var a2 = await store.CreateCheckpointAsync("task-1", Json("""{"n":2}"""), a1);
        var a3 = await store.CreateCheckpointAsync("task-1", Json("""{"n":3}"""), a2);
        var a2bis = await store.CreateCheckpointAsync("task-1", Json("""{"n":4}"""), a1); // ramo da a1 (ripristino)

        Assert.Equal([a1, a2, a3, a2bis], await store.RetrieveIndexAsync("task-1"));
        Assert.Equal([b1], await store.RetrieveIndexAsync("task-2"));
        Assert.Equal([a2, a2bis], await store.RetrieveIndexAsync("task-1", a1));
        Assert.Empty(await store.RetrieveIndexAsync("task-3"));
        Assert.Equal(a2bis, await store.CreateManager().GetLatestCheckpointAsync("task-1"));
    }

    // Il JSON torna identico, ordine delle proprietà compreso: il JSON polimorfico di MAF vuole "$type" per primo.
    [Fact]
    public async Task Value_RoundTrips_WithPropertyOrder()
    {
        using var app = new TestApp();
        var store = app.Services.GetRequiredService<WorkflowCheckpointStore>();
        const string raw = """{"z":1,"$type":"x","a":{"b":[1,2,"tre"]}}""";

        var key = await store.CreateCheckpointAsync("task-1", Json(raw));

        Assert.Equal(raw, (await store.RetrieveCheckpointAsync("task-1", key)).GetRawText());
    }

    [Fact]
    public async Task MissingCheckpoint_OrOtherSession_IsKeyNotFound()
    {
        using var app = new TestApp();
        var store = app.Services.GetRequiredService<WorkflowCheckpointStore>();
        var key = await store.CreateCheckpointAsync("task-1", Json("{}"));

        await Assert.ThrowsAsync<KeyNotFoundException>(async () => await store.RetrieveCheckpointAsync("task-2", key));
        await Assert.ThrowsAsync<KeyNotFoundException>(async () => await store.RetrieveCheckpointAsync("task-1", new CheckpointInfo("task-1", "manca")));
    }

    [Fact]
    public async Task InvalidSessionId_IsRejected()
    {
        using var app = new TestApp();
        var store = app.Services.GetRequiredService<WorkflowCheckpointStore>();

        await Assert.ThrowsAsync<ArgumentException>(async () => await store.CreateCheckpointAsync("", Json("{}")));
        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await store.RetrieveIndexAsync(new string('x', WorkflowCheckpointStore.MaxSessionId + 1)));
    }

    [Fact]
    public async Task DeleteSession_RemovesOnlyThatSession()
    {
        using var app = new TestApp();
        var store = app.Services.GetRequiredService<WorkflowCheckpointStore>();
        await store.CreateCheckpointAsync("task-1", Json("{}"));
        await store.CreateCheckpointAsync("task-1", Json("{}"));
        var kept = await store.CreateCheckpointAsync("task-2", Json("{}"));

        Assert.Equal(2, await store.DeleteSessionAsync("task-1", CancellationToken.None));

        Assert.Empty(await store.RetrieveIndexAsync("task-1"));
        Assert.Equal([kept], await store.RetrieveIndexAsync("task-2"));
    }

    // Un workflow fermo su una richiesta esterna (come un'approvazione) sopravvive al riavvio: il secondo server, sullo
    // stesso database, trova l'ultimo checkpoint, riceve di nuovo la richiesta in sospeso, risponde e il workflow conclude.
    [Fact]
    public async Task Workflow_ResumesFromTheLatestCheckpoint_AfterAServerRestart()
    {
        const string session = "task-42";
        using var first = new TestApp();
        string requestId;
        await using (var run = await InProcessExecution.RunStreamingAsync(ApprovalWorkflow(), "usa lo strumento",
            first.Services.GetRequiredService<WorkflowCheckpointStore>().CreateManager(), session))
        {
            ExternalRequest? pending = null;
            await foreach (var evt in run.WatchStreamAsync(blockOnPendingRequest: false))
            {
                if (evt is RequestInfoEvent info) pending = info.Request;
                Assert.IsNotType<WorkflowOutputEvent>(evt); // senza risposta il workflow non conclude
            }
            requestId = Assert.IsType<ExternalRequest>(pending).RequestId;
            Assert.True(pending.TryGetDataAs<string>(out var asked));
            Assert.Equal("usa lo strumento", asked);
        }

        // Il "server riavviato": un'altra istanza sullo stesso database, nessuno stato in memoria condiviso con la prima.
        using var restarted = new TestApp(sharedDatabase: first.Database);
        await ResumeAndApproveAsync(restarted, session, requestId);
    }

    static async Task ResumeAndApproveAsync(TestApp app, string session, string requestId)
    {
        var store = app.Services.GetRequiredService<WorkflowCheckpointStore>();
        await using (var db = await app.Services.GetRequiredService<IDbContextFactory<AppDb>>().CreateDbContextAsync())
            Assert.True(await db.WorkflowCheckpoints.CountAsync(c => c.SessionId == session) > 0);

        var manager = store.CreateManager();
        var latest = await manager.GetLatestCheckpointAsync(session);
        Assert.NotNull(latest);
        await using var resumed = await InProcessExecution.ResumeStreamingAsync(ApprovalWorkflow(), latest, manager);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        ExternalRequest? again = null;
        await foreach (var evt in resumed.WatchStreamAsync(blockOnPendingRequest: false, timeout.Token))
            if (evt is RequestInfoEvent info) again = info.Request;
        Assert.Equal(requestId, Assert.IsType<ExternalRequest>(again).RequestId);

        await resumed.SendResponseAsync(again.CreateResponse("approvato"));
        List<string> outputs = [];
        await foreach (var evt in resumed.WatchStreamAsync(blockOnPendingRequest: false, timeout.Token))
        {
            if (evt is WorkflowErrorEvent error) Assert.Fail($"Workflow in errore: {error.Exception}");
            if (evt is WorkflowOutputEvent { Data: string text }) outputs.Add(text);
        }
        Assert.Equal(["eseguito dopo: approvato"], outputs);
    }

    // Richiesta esterna (la "card") → esecutore che conclude con la risposta ricevuta.
    static Workflow ApprovalWorkflow()
    {
        var approval = RequestPort.Create<string, string>("approval");
        // L'esecutore dichiara il tipo che produce: MAF scarta (WorkflowErrorEvent) un output non dichiarato.
        ExecutorBinding done = new FunctionExecutor<string>("finish",
            (reply, context, ct) => context.YieldOutputAsync($"eseguito dopo: {reply}", ct), outputTypes: [typeof(string)]);
        return new WorkflowBuilder(approval).AddEdge(approval, done).WithOutputFrom(done).Build();
    }
}
