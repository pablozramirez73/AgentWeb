namespace AgentWeb.Shared.Workspace;

// Il workflow MAF di un task (piano → sotto-compiti in parallelo → composizione), come lo mostra la pagina Orchestrazioni.
// Phase: "plan", "subtasks", "compose", "done"; Status: "running", "waiting" (fermo su una card di approvazione), "done", "failed", "stopped".
// Resumed: ripreso da un checkpoint dopo un riavvio (i sotto-compiti conclusi prima non si rivedono; un flusso li elenca comunque tutti).
// AfterApproval: ripartito dalla risposta a una card di approvazione (gira l'esecutore "resume" dopo il RequestPort).
public sealed record WorkflowRunDto(int TaskId, int ChannelId, string Title, string Coordinator, DateTimeOffset StartedAt,
    DateTimeOffset? FinishedAt, string Phase, string Status, bool Resumed, List<WorkflowSubtaskDto> Subtasks, string? Error = null, string ChannelName = "",
    bool AfterApproval = false, WorkflowGraphDto? Graph = null); // Graph: solo per i flussi, che hanno un grafo loro; null = quello di ogni task

// Un sotto-compito affidato a un agente del canale. Answer: l'inizio della risposta (la risposta intera è nel canale).
// Stage: la fase del flusso (da 0); senza flusso è sempre 0.
public sealed record WorkflowSubtaskDto(string Agent, string Question, bool Done, string? Answer = null, int Stage = 0);

public static class WorkflowPhases
{
    public const string Plan = "plan", Subtasks = "subtasks", Compose = "compose", Done = "done";
    public const string Running = "running", Waiting = "waiting", Succeeded = "done", Failed = "failed", Stopped = "stopped";
}

// La struttura di un workflow MAF come grafo, letta dal Workflow costruito (Workflow.ReflectEdges/ReflectPorts), non scritta a mano.
// Nodi: esecutori e RequestPort; Layer = colonna del disegno (passi dall'inizio, ritorni esclusi), Row = posizione nella colonna.
// Archi: diretti, fan-out e fan-in (uno per coppia sorgente→destinazione); Back = arco che torna indietro (ciclo approvazione↔ripresa).
public sealed record WorkflowGraphDto(string Name, string Start, List<WorkflowNodeDto> Nodes, List<WorkflowEdgeDto> Edges);
// Label: nome da mostrare deciso dal server (es. l'agente di un partecipante al dibattito); null = lo sceglie la pagina dall'id.
public sealed record WorkflowNodeDto(string Id, string Kind, int Layer, int Row, string? Label = null);
public sealed record WorkflowEdgeDto(string From, string To, string Kind, bool Back = false);

public static class WorkflowGraphKinds
{
    public const string Executor = "executor", Port = "port";
    public const string Direct = "direct", FanOut = "fanout", FanIn = "fanin";
}

// Lo stato di ogni nodo del grafo del workflow di un task, ricavato da fasi e sotto-compiti di WorkflowRunDto.
// Gli id sono quelli di TaskWorkflow (AgentWeb.Web): "plan", "subtask-{n}", "gather", "compose", "approval", "resume".
// In un flusso con più fasi "subtask-{n}" conta attraverso le fasi e ogni fase dopo la prima ha la sua raccolta, "gather-{fase}".
public static class WorkflowNodeStates
{
    public const string Idle = "idle", Running = "running", Done = "done", Waiting = "waiting", Skipped = "skipped", Halted = "halted";
    public const string SubtaskPrefix = "subtask-", GatherPrefix = "gather-";
    public const string DebateHost = "GroupChatHost"; // l'esecutore di MAF che dà la parola nel group chat del dibattito

    static readonly string[] Order = [WorkflowPhases.Plan, WorkflowPhases.Subtasks, WorkflowPhases.Compose, WorkflowPhases.Done];

    public static Dictionary<string, string> For(WorkflowRunDto run, WorkflowGraphDto graph) =>
        graph.Nodes.ToDictionary(n => n.Id, n => Of(run, n.Id));

    // La fase del flusso a cui si è arrivati: la prima con un passo non concluso (le fasi dopo non sono ancora partite).
    static int CurrentStage(WorkflowRunDto r) => r.Subtasks.Where(s => !s.Done).Select(s => s.Stage).DefaultIfEmpty(int.MaxValue).Min();

    // Un passo di una fase che non è ancora partita. In un flusso i passi si conoscono già durante il piano.
    public static bool NotStarted(WorkflowRunDto r, WorkflowSubtaskDto s) =>
        !s.Done && (s.Stage > CurrentStage(r) || r.Graph is not null && r.Phase == WorkflowPhases.Plan);

    public static string Of(WorkflowRunDto r, string node)
    {
        var at = Array.IndexOf(Order, r.Phase);
        var active = r.Status is WorkflowPhases.Running;
        // Il passo in cui il workflow sta (o si è fermato): in corso, oppure fermato/fallito lì.
        string Current() => active ? Running : r.Status == WorkflowPhases.Waiting ? Done : Halted;
        string Phase(string phase)
        {
            var i = Array.IndexOf(Order, phase);
            return i < at || r.Phase == WorkflowPhases.Done ? Done : i > at ? Idle : Current();
        }

        if (node.StartsWith(SubtaskPrefix, StringComparison.Ordinal) && int.TryParse(node.AsSpan(SubtaskPrefix.Length), out var slot))
        {
            if (slot < r.Subtasks.Count)
            {
                var s = r.Subtasks[slot];
                if (s.Done) return Done;
                if (NotStarted(r, s)) return Idle;
                return r.Phase == WorkflowPhases.Subtasks ? Current() : Done;
            }
            // Slot senza lavoro: dopo il piano non riceve nulla. In un workflow ripreso non si sa cosa è girato prima.
            return at <= 0 || r.Resumed || r.AfterApproval ? Idle : Skipped;
        }
        // Raccolta di una fase intermedia: fatta quando si è passati alla fase dopo.
        bool Passed(int stage) => at >= 2 || r.Subtasks.Any(s => s.Stage > stage) && CurrentStage(r) > stage;
        if (node.StartsWith(GatherPrefix, StringComparison.Ordinal) && int.TryParse(node.AsSpan(GatherPrefix.Length), out var gathered))
            return Passed(gathered) ? Done : Idle;
        return node switch
        {
            "plan" => Phase(WorkflowPhases.Plan),
            "gather" => Passed(0) ? Done : Idle,
            "compose" => r.AfterApproval ? Done : Phase(WorkflowPhases.Compose),
            "approval" => r.Status == WorkflowPhases.Waiting ? Waiting : r.AfterApproval ? Done : Idle,
            "resume" => !r.AfterApproval ? Idle : r.Status == WorkflowPhases.Waiting ? Done : Phase(WorkflowPhases.Compose),
            _ => Idle,
        };
    }
}

// Un dibattito (group chat MAF, DebateWorkflow) visto dalla pagina Orchestrazioni: chi parla, quanti interventi, grafo e stato
// dei nodi (calcolato dal server, che conosce gli id degli esecutori). Status: come WorkflowPhases (running, done, failed, stopped).
public sealed record DebateRunDto(int Id, DateTimeOffset StartedAt, DateTimeOffset? FinishedAt, string Status, int Turn, int TotalTurns,
    List<DebateRunSpeakerDto> Participants, WorkflowGraphDto Graph, Dictionary<string, string> States, string? Error = null);
public sealed record DebateRunSpeakerDto(string Name, int Turns, bool Speaking);
