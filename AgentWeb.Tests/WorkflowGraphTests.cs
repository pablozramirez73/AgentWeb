using System.Net;
using System.Net.Http.Json;
using AgentWeb.Shared.Workspace;
using AgentWeb.Web;
using static AgentWeb.Shared.Workspace.WorkflowNodeStates;

namespace AgentWeb.Tests;

// Il grafo del workflow dei task (pagina Orchestrazioni): struttura letta da MAF, strati del disegno e stato di ogni nodo.
public sealed class WorkflowGraphTests
{
    static readonly string[] Slots = [.. Enumerable.Range(0, TaskWorkflow.MaxSubtasks).Select(i => $"subtask-{i}")];

    [Fact]
    public void TheTaskGraph_IsReadFromTheMafWorkflow()
    {
        var g = WorkflowGraph.ForTasks;

        Assert.Equal(("task", "plan"), (g.Name, g.Start));
        Assert.Equal(["plan", .. Slots, "gather", "compose", TaskWorkflow.ApprovalPort, "resume"], g.Nodes.Select(n => n.Id));
        Assert.Equal(WorkflowGraphKinds.Port, g.Nodes.Single(n => n.Id == TaskWorkflow.ApprovalPort).Kind);
        Assert.All(g.Nodes.Where(n => n.Id != TaskWorkflow.ApprovalPort), n => Assert.Equal(WorkflowGraphKinds.Executor, n.Kind));

        // Strati: piano, i sotto-compiti affiancati, raccolta, composizione, approvazione, ripresa.
        Assert.Equal([0, 1, 1, 1, 1, 2, 3, 4, 5], g.Nodes.Select(n => n.Layer));
        Assert.Equal([0, 1, 2, 3], g.Nodes.Where(n => n.Layer == 1).Select(n => n.Row));

        Assert.Equal(Slots.Order(), g.Edges.Where(e => e.Kind == WorkflowGraphKinds.FanOut).Select(e => e.To).Order());
        Assert.All(g.Edges.Where(e => e.Kind == WorkflowGraphKinds.FanOut), e => Assert.Equal("plan", e.From));
        Assert.Equal(Slots.Order(), g.Edges.Where(e => e.Kind == WorkflowGraphKinds.FanIn).Select(e => e.From).Order());
        Assert.All(g.Edges.Where(e => e.Kind == WorkflowGraphKinds.FanIn), e => Assert.Equal("gather", e.To));
        Assert.Equal(12, g.Edges.Count); // 4 fan-out + 4 fan-in + gather→compose, compose→approval, approval→resume, resume→approval
        Assert.Equal(("resume", "approval"), g.Edges.Where(e => e.Back).Select(e => (e.From, e.To)).Single());
    }

    // Il grafo ha solo id che WorkflowNodeStates conosce: un nodo nuovo in TaskWorkflow resterebbe sempre "idle".
    [Fact]
    public void EveryNodeOfTheTaskGraph_HasAState()
    {
        var known = new HashSet<string>(["plan", "gather", "compose", "approval", "resume"]);
        Assert.All(WorkflowGraph.ForTasks.Nodes, n => Assert.True(known.Contains(n.Id) || n.Id.StartsWith(SubtaskPrefix), n.Id));
    }

    [Fact]
    public void States_FollowTheRun()
    {
        var g = WorkflowGraph.ForTasks;
        var planning = Run(WorkflowPhases.Plan, WorkflowPhases.Running);
        Assert.Equal(Running, WorkflowNodeStates.For(planning, g)["plan"]);
        Assert.All(Slots, s => Assert.Equal(Idle, Of(planning, s)));

        // Due sotto-compiti su quattro slot: uno fatto, uno in corso, due senza lavoro.
        var working = Run(WorkflowPhases.Subtasks, WorkflowPhases.Running, new WorkflowSubtaskDto("a", "q", true), new WorkflowSubtaskDto("b", "q", false));
        Assert.Equal([Done, Done, Running, Skipped, Skipped, Idle, Idle, Idle, Idle], g.Nodes.Select(n => Of(working, n.Id)));

        // Card di approvazione aperta: la composizione ha finito, il RequestPort aspetta.
        var waiting = Run(WorkflowPhases.Compose, WorkflowPhases.Waiting, new WorkflowSubtaskDto("a", "q", true));
        Assert.Equal((Done, Done, Waiting, Idle), (Of(waiting, "gather"), Of(waiting, "compose"), Of(waiting, "approval"), Of(waiting, "resume")));

        // Ripartito con la risposta alla card: approvazione fatta, ripresa in corso; i sotto-compiti di prima non si conoscono.
        var resumed = Run(WorkflowPhases.Compose, WorkflowPhases.Running) with { AfterApproval = true };
        Assert.Equal((Done, Done, Running, Idle), (Of(resumed, "compose"), Of(resumed, "approval"), Of(resumed, "resume"), Of(resumed, "subtask-0")));

        var failed = Run(WorkflowPhases.Compose, WorkflowPhases.Failed, new WorkflowSubtaskDto("a", "q", true));
        Assert.Equal((Done, Halted, Idle), (Of(failed, "plan"), Of(failed, "compose"), Of(failed, "approval")));

        var done = Run(WorkflowPhases.Done, WorkflowPhases.Succeeded, new WorkflowSubtaskDto("a", "q", true));
        Assert.Equal((Done, Done, Skipped, Idle), (Of(done, "compose"), Of(done, "subtask-0"), Of(done, "subtask-1"), Of(done, "resume")));
    }

    // La ripresa dopo una card di approvazione si vede nello stato del workflow (prima restava sulla fase "piano").
    [Fact]
    public void Resuming_AfterAnApproval_IsTracked()
    {
        var runs = new WorkflowRuns(TimeProvider.System);
        runs.Started(8, 1, "t", "capo");
        runs.Resuming(8);
        var r = runs.Snapshot(_ => true).Single();
        Assert.Equal((WorkflowPhases.Compose, true), (r.Phase, r.AfterApproval));
    }

    [Fact]
    public async Task Api_ReturnsTheGraph_OnlyToSignedInUsers()
    {
        using var app = new TestApp();
        using var anonymous = app.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/workspace/workflows/graph")).StatusCode);

        await app.CreateUserAsync("alice@test.it");
        using var alice = await app.LoginAsync("alice@test.it");
        var g = (await alice.GetFromJsonAsync<WorkflowGraphDto>("/api/workspace/workflows/graph"))!;
        Assert.Equal(WorkflowGraph.ForTasks.Nodes, g.Nodes);
        Assert.Equal(WorkflowGraph.ForTasks.Edges, g.Edges);
    }

    static WorkflowRunDto Run(string phase, string status, params WorkflowSubtaskDto[] subtasks) =>
        new(1, 1, "t", "capo", DateTimeOffset.UnixEpoch, null, phase, status, false, [.. subtasks]);
}
