using System.Net.Http.Json;
using AgentWeb.Shared.Workspace;
using AgentWeb.Web;
using Microsoft.Extensions.DependencyInjection;

namespace AgentWeb.Tests;

// Lo stato dei workflow dei task per la pagina Orchestrazioni: fasi, sotto-compiti, esito, ripresa e visibilità per canale.
public sealed class WorkflowRunsTests
{
    static readonly Subtask Bugs = new("bug-auditor", "cerca bug"), Perf = new("performance-auditor", "cerca costi");

    [Fact]
    public void AWorkflow_GoesThroughItsPhases_AndEndsAmongTheFinished()
    {
        var runs = new WorkflowRuns(TimeProvider.System);
        runs.Started(7, 1, "Audit: src/", "audit-lead");
        Assert.Equal((WorkflowPhases.Plan, WorkflowPhases.Running), Phase(runs, 7));

        runs.Planned(7, [Bugs, Perf]);
        Assert.Equal(WorkflowPhases.Subtasks, Phase(runs, 7).Phase);
        runs.SubtaskStarted(7, Bugs);
        runs.SubtaskDone(7, Bugs, new string('a', 1000));
        var mid = runs.Snapshot(_ => true).Single();
        Assert.Equal([true, false], mid.Subtasks.Select(s => s.Done));
        Assert.Equal(281, mid.Subtasks[0].Answer!.Length); // anteprima di 280 caratteri + "…"
        Assert.False(mid.Resumed);

        runs.SubtaskDone(7, Perf, "ok");
        runs.Composing(7);
        Assert.Equal(WorkflowPhases.Compose, Phase(runs, 7).Phase);
        runs.Finished(7, WorkflowPhases.Succeeded);

        var done = runs.Snapshot(_ => true).Single();
        Assert.Equal((WorkflowPhases.Done, WorkflowPhases.Succeeded), (done.Phase, done.Status));
        Assert.NotNull(done.FinishedAt);
        Assert.All(done.Subtasks, s => Assert.True(s.Done));
    }

    // Dopo un riavvio il workflow riparte da un checkpoint: niente piano visto qui, il primo passo dice che è ripreso.
    [Fact]
    public void AStepWithoutAPlan_MarksTheWorkflowAsResumed()
    {
        var runs = new WorkflowRuns(TimeProvider.System);
        runs.Started(1, 1, "t", "capo");
        runs.Composing(1);
        Assert.True(runs.Snapshot(_ => true).Single().Resumed);

        runs.Started(2, 1, "t", "capo");
        runs.SubtaskStarted(2, Bugs);
        var r = runs.Snapshot(_ => true).Single(x => x.TaskId == 2);
        Assert.True(r.Resumed);
        Assert.Equal(Bugs.Agent, Assert.Single(r.Subtasks).Agent);
    }

    [Fact]
    public void Failures_KeepTheError_AndStepsAfterTheEndAreIgnored()
    {
        var runs = new WorkflowRuns(TimeProvider.System);
        runs.Started(3, 1, "t", "capo");
        runs.Finished(3, WorkflowPhases.Failed, new string('e', 900));
        runs.Composing(3); // in ritardo: non riapre il workflow
        runs.Finished(99, WorkflowPhases.Failed); // mai partito: niente

        var r = runs.Snapshot(_ => true).Single();
        Assert.Equal((WorkflowPhases.Plan, WorkflowPhases.Failed), (r.Phase, r.Status));
        Assert.Equal(501, r.Error!.Length);
    }

    // Fermo su una card di approvazione: "in attesa"; quando la risposta lo fa ripartire c'è una sola voce, quella nuova.
    [Fact]
    public void AWaitingWorkflow_IsReplaced_WhenItStartsAgain()
    {
        var runs = new WorkflowRuns(TimeProvider.System);
        runs.Started(4, 1, "t", "capo");
        runs.Composing(4);
        runs.Finished(4, WorkflowPhases.Waiting);
        Assert.Equal(WorkflowPhases.Waiting, runs.Snapshot(_ => true).Single().Status);

        runs.Started(4, 1, "t", "capo");

        var r = Assert.Single(runs.Snapshot(_ => true));
        Assert.Equal(WorkflowPhases.Running, r.Status);
    }

    [Fact]
    public void Snapshot_ShowsOnlyVisibleChannels_RunningFirst_AndKeepsTheLastFinished()
    {
        var runs = new WorkflowRuns(TimeProvider.System);
        for (var i = 1; i <= WorkflowRuns.KeepFinished + 5; i++)
        {
            runs.Started(i, i % 2, "t", "capo");
            runs.Finished(i, WorkflowPhases.Succeeded);
        }
        runs.Started(1000, 1, "in corso", "capo");

        var all = runs.Snapshot(_ => true);
        Assert.Equal(WorkflowRuns.KeepFinished + 1, all.Count);
        Assert.Equal(1000, all[0].TaskId);
        Assert.DoesNotContain(all, r => r.TaskId <= 5); // i più vecchi escono
        Assert.All(runs.Snapshot(c => c == 1), r => Assert.Equal(1, r.ChannelId));
    }

    // Dall'API: ognuno vede solo i workflow dei canali che può vedere (un canale privato altrui no).
    [Fact]
    public async Task Api_ShowsOnlyTheWorkflowsOfVisibleChannels()
    {
        using var app = new TestApp();
        await app.CreateUserAsync("alice@test.it");
        await app.CreateUserAsync("bob@test.it");
        var alice = await app.LoginAsync("alice@test.it");
        var bob = await app.LoginAsync("bob@test.it");
        var mine = (await (await alice.PostAsJsonAsync("/api/workspace/channels", new NewChannelRequest("segreto", IsPrivate: true))).Content.ReadFromJsonAsync<ChannelDto>())!;
        var runs = app.Services.GetRequiredService<WorkflowRuns>();
        runs.Started(5, mine.Id, "privato", "capo");

        var seen = Assert.Single((await alice.GetFromJsonAsync<List<WorkflowRunDto>>("/api/workspace/workflows"))!);
        Assert.Equal(("segreto", 5), (seen.ChannelName, seen.TaskId));
        Assert.Empty((await bob.GetFromJsonAsync<List<WorkflowRunDto>>("/api/workspace/workflows"))!);
    }

    static (string Phase, string Status) Phase(WorkflowRuns runs, int taskId) =>
        runs.Snapshot(_ => true).Where(r => r.TaskId == taskId).Select(r => (r.Phase, r.Status)).Single();
}
