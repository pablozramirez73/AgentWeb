using AgentWeb.Shared.Debate;
using AgentWeb.Shared.Workspace;
using AgentWeb.Web;
using static AgentWeb.Shared.Workspace.WorkflowNodeStates;

namespace AgentWeb.Tests;

// I dibattiti nella pagina Orchestrazioni: grafo del group chat letto da MAF e stato dei nodi durante e dopo il dibattito.
public sealed class DebateRunsTests
{
    [Fact]
    public void TheDebateGraph_IsTheGroupChatHostWithOneNodePerParticipant()
    {
        var g = DebateWorkflow.Graph(["Anna", "Bruno"]);

        Assert.Equal(("debate", DebateHost), (g.Name, g.Start));
        var host = Assert.Single(g.Nodes, n => n.Id == DebateHost);
        Assert.Equal((0, (string?)null), (host.Layer, host.Label));
        var people = g.Nodes.Where(n => n.Id != DebateHost).ToList();
        Assert.Equal(["Anna", "Bruno"], people.Select(n => n.Label));
        Assert.All(people, n => Assert.Equal(1, n.Layer));

        // L'host dà la parola a ognuno e ognuno la restituisce: due archi per partecipante, quello di ritorno all'indietro.
        Assert.Equal(4, g.Edges.Count);
        Assert.All(people, n =>
        {
            Assert.Contains(new WorkflowEdgeDto(DebateHost, n.Id, WorkflowGraphKinds.Direct), g.Edges);
            Assert.Contains(new WorkflowEdgeDto(n.Id, DebateHost, WorkflowGraphKinds.Direct, Back: true), g.Edges);
        });
    }

    [Fact]
    public void ARun_ShowsWhoSpeaks_ThenEndsAmongTheFinished()
    {
        var runs = new DebateRuns(TimeProvider.System);
        var graph = DebateWorkflow.Graph(["Anna", "Bruno"]);
        var state = new DebateState
        {
            TotalTurns = 4,
            Participants = [new() { Name = "Anna" }, new() { Name = "Bruno" }],
        };
        var id = runs.Started("alice@test.it", state, graph);

        state.Turn = 1;
        state.Participants[0].Status = DebateSpeakerStatus.Speaking;
        runs.Update(id, state);
        var mid = Assert.Single(runs.Snapshot("alice@test.it"));
        Assert.Equal((WorkflowPhases.Running, 1, 4), (mid.Status, mid.Turn, mid.TotalTurns));
        Assert.Equal(Running, mid.States[DebateHost]);
        Assert.Equal([Running, Idle], graph.Nodes.Where(n => n.Label is not null).Select(n => mid.States[n.Id]));
        Assert.Empty(runs.Snapshot("bob@test.it")); // solo chi l'ha avviato

        state.Participants[0].Status = DebateSpeakerStatus.Waiting;
        state.Participants[0].Turns = 1;
        runs.Finished(id, WorkflowPhases.Stopped, state);
        var end = Assert.Single(runs.Snapshot("alice@test.it"));
        Assert.Equal(WorkflowPhases.Stopped, end.Status);
        Assert.NotNull(end.FinishedAt);
        Assert.Equal(Halted, end.States[DebateHost]);
        Assert.Equal([Done, Skipped], graph.Nodes.Where(n => n.Label is not null).Select(n => end.States[n.Id]));
        runs.Update(id, state); // in ritardo: non riapre il dibattito
        Assert.Equal(WorkflowPhases.Stopped, Assert.Single(runs.Snapshot("alice@test.it")).Status);
    }

    [Fact]
    public void OnlyTheLastFinished_AreKept()
    {
        var runs = new DebateRuns(TimeProvider.System);
        var graph = DebateWorkflow.Graph(["Anna"]);
        for (var i = 0; i < DebateRuns.KeepFinished + 3; i++)
        {
            var state = new DebateState { Participants = [new() { Name = "Anna" }] };
            runs.Finished(runs.Started("a", state, graph), WorkflowPhases.Succeeded, state);
        }
        Assert.Equal(DebateRuns.KeepFinished, runs.Snapshot("a").Count);
    }

    // Il limite dei conclusi è per utente: tanti dibattiti di uno non cancellano lo storico di un altro.
    [Fact]
    public void TheFinishedLimit_IsPerUser()
    {
        var runs = new DebateRuns(TimeProvider.System);
        var graph = DebateWorkflow.Graph(["Anna"]);
        void Run(string user)
        {
            var state = new DebateState { Participants = [new() { Name = "Anna" }] };
            runs.Finished(runs.Started(user, state, graph), WorkflowPhases.Succeeded, state);
        }
        Run("b");
        for (var i = 0; i < DebateRuns.KeepFinished + 3; i++) Run("a");

        Assert.Single(runs.Snapshot("b"));
        Assert.Equal(DebateRuns.KeepFinished, runs.Snapshot("a").Count);
    }

    // Un timeout HTTP del provider (TaskCanceledException senza annullamento di chi chiede) è un fallimento, non un "fermato".
    [Fact]
    public void OnlyTheRequestsCancellation_StopsADebate_OtherCancellationsFailIt()
    {
        using var aborted = new CancellationTokenSource();
        aborted.Cancel();
        Assert.True(DebateChatClient.IsFailure(new TaskCanceledException("timeout"), CancellationToken.None));
        Assert.True(DebateChatClient.IsFailure(new InvalidOperationException("x"), aborted.Token));
        Assert.False(DebateChatClient.IsFailure(new OperationCanceledException(aborted.Token), aborted.Token));
    }
}
