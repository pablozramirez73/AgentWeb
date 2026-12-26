using AgentWeb.Shared.Debate;
using AgentWeb.Shared.Workspace;

namespace AgentWeb.Web;

// I dibattiti (DebateWorkflow, group chat MAF) per la pagina Orchestrazioni: in corso e ultimi conclusi, per chi li ha avviati.
// DebateChatClient lo aggiorna con lo stato che già calcola per AG-UI (DebateStateTracker) ai confini degli interventi.
// shortcut: in memoria e per replica, come WorkflowRuns. Un riavvio azzera lo storico (un dibattito non riprende comunque).
public sealed class DebateRuns(TimeProvider time)
{
    public const int KeepFinished = 20; // per utente

    sealed class Entry(int id, string user, WorkflowGraphDto graph, DateTimeOffset startedAt)
    {
        public readonly int Id = id;
        public readonly string User = user;
        public readonly WorkflowGraphDto Graph = graph;
        public readonly DateTimeOffset StartedAt = startedAt;
        public DateTimeOffset? FinishedAt;
        public string Status = WorkflowPhases.Running;
        public string? Error;
        public int Turn, TotalTurns;
        public List<DebateRunSpeakerDto> Speakers = [];
    }

    readonly Lock gate = new();
    readonly Dictionary<int, Entry> running = [];
    readonly LinkedList<Entry> finished = new();
    int next;

    public int Started(string user, DebateState state, WorkflowGraphDto graph)
    {
        lock (gate)
        {
            var e = new Entry(++next, user, graph, time.GetUtcNow());
            Copy(e, state);
            running[e.Id] = e;
            return e.Id;
        }
    }

    public void Update(int id, DebateState state)
    {
        lock (gate) if (running.TryGetValue(id, out var e)) Copy(e, state);
    }

    // status: WorkflowPhases.Succeeded, Failed o Stopped (la pagina chiusa o il pulsante Ferma annullano la richiesta).
    public void Finished(int id, string status, DebateState state, string? error = null)
    {
        lock (gate)
        {
            if (!running.Remove(id, out var e)) return;
            Copy(e, state);
            e.Status = status;
            e.Error = error is { Length: > 500 } ? error[..500] + "…" : error;
            e.FinishedAt = time.GetUtcNow();
            if (status != WorkflowPhases.Succeeded) e.Speakers = [.. e.Speakers.Select(s => s with { Speaking = false })];
            finished.AddFirst(e);
            // Il limite vale per utente: i dibattiti di uno non cancellano lo storico degli altri.
            var kept = 0;
            for (var n = finished.First; n is not null;)
            {
                var following = n.Next;
                if (n.Value.User == e.User && ++kept > KeepFinished) finished.Remove(n);
                n = following;
            }
        }
    }

    // In corso prima (dal più recente), poi i conclusi; solo quelli di user.
    public List<DebateRunDto> Snapshot(string user)
    {
        lock (gate)
            return running.Values.OrderByDescending(e => e.StartedAt).Concat(finished)
                .Where(e => e.User == user).Select(ToDto).ToList();
    }

    static void Copy(Entry e, DebateState s)
    {
        e.Turn = s.Turn;
        e.TotalTurns = s.TotalTurns;
        e.Speakers = [.. s.Participants.Select(p => new DebateRunSpeakerDto(p.Name, p.Turns, p.Status == DebateSpeakerStatus.Speaking))];
    }

    static DebateRunDto ToDto(Entry e) =>
        new(e.Id, e.StartedAt, e.FinishedAt, e.Status, e.Turn, e.TotalTurns, [.. e.Speakers], e.Graph, States(e.Graph, e.Status, e.Speakers), e.Error);

    // Stato dei nodi: l'host del group chat lavora finché il dibattito gira; un partecipante parla, ha parlato o aspetta.
    // I nodi dei partecipanti hanno come Label il nome dell'agente (DebateWorkflow.Graph); l'host non ha Label.
    public static Dictionary<string, string> States(WorkflowGraphDto graph, string status, IReadOnlyList<DebateRunSpeakerDto> speakers)
    {
        var active = status == WorkflowPhases.Running;
        Dictionary<string, string> states = [];
        foreach (var n in graph.Nodes)
        {
            var i = n.Label is null ? -1 : speakers.ToList().FindIndex(s => s.Name == n.Label);
            states[n.Id] = i < 0
                ? active ? WorkflowNodeStates.Running : status == WorkflowPhases.Succeeded ? WorkflowNodeStates.Done : WorkflowNodeStates.Halted
                : speakers[i].Speaking && active ? WorkflowNodeStates.Running
                : speakers[i].Turns > 0 ? WorkflowNodeStates.Done
                : active ? WorkflowNodeStates.Idle : WorkflowNodeStates.Skipped;
        }
        return states;
    }
}
