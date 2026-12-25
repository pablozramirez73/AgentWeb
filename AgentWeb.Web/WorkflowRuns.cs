using AgentWeb.Shared.Workspace;

namespace AgentWeb.Web;

// Stato dei workflow MAF dei task (TaskWorkflow) per la pagina Orchestrazioni: in corso e ultimi conclusi.
// AgentWorker lo aggiorna a ogni passo (piano, sotto-compito iniziato e concluso, composizione, esito).
// shortcut: in memoria e per replica, come "in corso" e "recenti" di AgentActivity. Un riavvio azzera lo storico; un workflow
// ripreso da un checkpoint ricompare come "ripreso" con i soli sotto-compiti eseguiti dopo la ripresa;
// un flusso ripreso elenca invece tutti i suoi passi, quelli delle fasi già concluse come fatti.
public sealed class WorkflowRuns(TimeProvider time)
{
    public const int KeepFinished = 50;
    const int AnswerPreview = 280;

    sealed class Entry(int taskId, int channelId, string title, string coordinator, DateTimeOffset startedAt)
    {
        public readonly int TaskId = taskId, ChannelId = channelId;
        public readonly string Title = title, Coordinator = coordinator;
        public readonly DateTimeOffset StartedAt = startedAt;
        public DateTimeOffset? FinishedAt;
        public string Phase = WorkflowPhases.Plan, Status = WorkflowPhases.Running;
        public bool Resumed, AfterApproval;
        public string? Error;
        public WorkflowGraphDto? Graph; // solo per i flussi
        public readonly List<WorkflowSubtaskDto> Subtasks = [];
    }

    readonly Lock gate = new();
    readonly Dictionary<int, Entry> running = [];
    readonly LinkedList<Entry> finished = new();

    // flow: i passi di un flusso, noti già prima del piano (anche quando riprende da un checkpoint), con il suo grafo.
    public void Started(int taskId, int channelId, string title, string coordinator, IReadOnlyList<Subtask>? flow = null, WorkflowGraphDto? graph = null)
    {
        lock (gate)
        {
            // Ripreso dopo una card di approvazione: la voce conclusa ("in attesa") lascia il posto a quella nuova.
            for (var n = finished.First; n is not null; n = n.Next)
                if (n.Value.TaskId == taskId) { finished.Remove(n); break; }
            var entry = running[taskId] = new(taskId, channelId, title, coordinator, time.GetUtcNow()) { Graph = graph };
            entry.Subtasks.AddRange((flow ?? []).Select(ToDto));
        }
    }

    // Il piano è fatto: i sotto-compiti scelti (anche nessuno: allora si passa subito alla composizione).
    public void Planned(int taskId, IReadOnlyList<Subtask> subtasks) => Update(taskId, e =>
    {
        e.Phase = subtasks.Count > 0 ? WorkflowPhases.Subtasks : WorkflowPhases.Compose;
        e.Subtasks.Clear();
        e.Subtasks.AddRange(subtasks.Select(ToDto));
    });

    // Un sotto-compito che parte senza un piano visto qui è un workflow ripreso da un checkpoint.
    public void SubtaskStarted(int taskId, Subtask subtask) => Update(taskId, e =>
    {
        if (e.Phase == WorkflowPhases.Plan) e.Resumed = true;
        e.Phase = WorkflowPhases.Subtasks;
        CompleteBefore(e, subtask.Stage);
        if (Find(e, subtask) < 0) e.Subtasks.Add(ToDto(subtask));
    });

    public void SubtaskDone(int taskId, Subtask subtask, string answer) => Update(taskId, e =>
    {
        var preview = answer.Length <= AnswerPreview ? answer : answer[..AnswerPreview] + "…";
        var i = Find(e, subtask);
        if (i < 0) e.Subtasks.Add(ToDto(subtask) with { Done = true, Answer = preview });
        else e.Subtasks[i] = e.Subtasks[i] with { Done = true, Answer = preview };
    });

    public void Composing(int taskId) => Update(taskId, e =>
    {
        if (e.Phase == WorkflowPhases.Plan) e.Resumed = true;
        e.Phase = WorkflowPhases.Compose;
        CompleteBefore(e, int.MaxValue);
    });

    // La risposta a una card di approvazione fa ripartire il workflow dal RequestPort: gira l'esecutore "resume".
    public void Resuming(int taskId) => Update(taskId, e =>
    {
        e.Phase = WorkflowPhases.Compose;
        e.AfterApproval = true;
        CompleteBefore(e, int.MaxValue);
    });

    // status: WorkflowPhases.Succeeded, Waiting (card di approvazione aperta), Failed o Stopped.
    public void Finished(int taskId, string status, string? error = null)
    {
        lock (gate)
        {
            if (!running.Remove(taskId, out var e)) return;
            e.Status = status;
            e.Error = error is { Length: > 500 } ? error[..500] + "…" : error;
            e.FinishedAt = time.GetUtcNow();
            if (status == WorkflowPhases.Succeeded) e.Phase = WorkflowPhases.Done;
            finished.AddFirst(e);
            while (finished.Count > KeepFinished) finished.RemoveLast();
        }
    }

    // In corso prima (dal più recente), poi i conclusi; solo i canali indicati (quelli che chi guarda può vedere).
    public List<WorkflowRunDto> Snapshot(Func<int, bool> visible)
    {
        lock (gate)
            return running.Values.OrderByDescending(e => e.StartedAt).Concat(finished)
                .Where(e => visible(e.ChannelId)).Select(ToDto).ToList();
    }


    void Update(int taskId, Action<Entry> change)
    {
        lock (gate) if (running.TryGetValue(taskId, out var e)) change(e);
    }

    // Una fase parte solo quando le precedenti sono concluse: in un flusso ripreso da un checkpoint i loro passi sono già fatti.
    static void CompleteBefore(Entry e, int stage)
    {
        for (var i = 0; i < e.Subtasks.Count; i++)
            if (e.Subtasks[i].Stage < stage && !e.Subtasks[i].Done) e.Subtasks[i] = e.Subtasks[i] with { Done = true };
    }

    static WorkflowSubtaskDto ToDto(Subtask s) => new(s.Agent, s.Question, false, Stage: s.Stage);

    static int Find(Entry e, Subtask s) =>
        e.Subtasks.FindIndex(x => x.Stage == s.Stage && x.Agent.Equals(s.Agent, StringComparison.OrdinalIgnoreCase) && x.Question == s.Question);

    static WorkflowRunDto ToDto(Entry e) =>
        new(e.TaskId, e.ChannelId, e.Title, e.Coordinator, e.StartedAt, e.FinishedAt, e.Phase, e.Status, e.Resumed, [.. e.Subtasks], e.Error, AfterApproval: e.AfterApproval, Graph: e.Graph);
}
