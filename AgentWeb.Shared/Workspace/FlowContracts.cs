namespace AgentWeb.Shared.Workspace;

using static AgentWeb.Shared.Lang;

// Flussi riutilizzabili (pagina Orchestrazioni): fasi in sequenza, ognuna con uno o più agenti in parallelo. Ogni fase riceve
// i risultati delle precedenti; alla fine chi coordina compone. Un flusso avviato è un task con questo piano (TaskWorkflow).
public sealed record FlowStepDto(string Agent, string Instructions);

// CanEdit: chi guarda può modificarlo o eliminarlo (chi l'ha creato o un admin). Vederlo e avviarlo può chiunque sia collegato.
public sealed record FlowDto(int Id, string Name, string Description, string Coordinator, List<List<FlowStepDto>> Phases, string CreatedBy,
    DateTimeOffset UpdatedAt, bool CanEdit);

// UpdatedAt: la versione che si sta modificando; se intanto qualcuno ne ha salvata un'altra si rifiuta (null = nessun controllo).
public sealed record SaveFlowRequest(string Name, string? Description, string Coordinator, List<List<FlowStepDto>> Phases, DateTimeOffset? UpdatedAt = null);

// Input: il testo di partenza di questa esecuzione (diventa la descrizione del task).
public sealed record RunFlowRequest(int ChannelId, string? Input);

public static class FlowRules
{
    public const int MaxName = 100, MaxDescription = 500, MaxAgent = 100, MaxInstructions = 2000, MaxInput = 4000;
    public const int MaxPhases = 6;
    public const int MaxParallel = 4; // agenti in parallelo in una fase: come i sotto-compiti di un task

    // Spazi e "@" tolti, null sostituiti: la stessa forma per il controllo e per il salvataggio.
    public static SaveFlowRequest Normalize(SaveFlowRequest? r) => new((r?.Name ?? "").Trim(), (r?.Description ?? "").Trim(), Agent(r?.Coordinator),
        [.. (r?.Phases ?? []).Select(p => (p ?? []).Select(s => new FlowStepDto(Agent(s?.Agent), (s?.Instructions ?? "").Trim())).ToList())], r?.UpdatedAt);

    // Gli errori di un flusso già normalizzato, pronti da mostrare: gli stessi nell'editor e sul server.
    public static List<string> Validate(SaveFlowRequest r)
    {
        List<string> errors = [];
        if (r.Name.Length == 0) errors.Add(T("flow.err.name"));
        if (r.Name.Length > MaxName) errors.Add(T("field.tooLong", T("flow.name"), MaxName));
        if (r.Description!.Length > MaxDescription) errors.Add(T("field.tooLong", T("field.description"), MaxDescription));
        if (r.Coordinator.Length is 0 or > MaxAgent) errors.Add(T("flow.err.coordinator"));
        if (r.Phases.Count == 0) errors.Add(T("flow.err.noPhases"));
        if (r.Phases.Count > MaxPhases) errors.Add(T("flow.err.tooManyPhases", MaxPhases));
        for (var i = 0; i < Math.Min(r.Phases.Count, MaxPhases); i++)
        {
            var phase = r.Phases[i];
            if (phase.Count is 0 or > MaxParallel) errors.Add(T("flow.err.phaseSize", i + 1, MaxParallel));
            if (phase.Any(s => s.Agent.Length is 0 or > MaxAgent)) errors.Add(T("flow.err.agent", i + 1));
            if (phase.Any(s => s.Instructions.Length == 0)) errors.Add(T("flow.err.instructions", i + 1));
            if (phase.Any(s => s.Instructions.Length > MaxInstructions)) errors.Add(T("flow.err.instructionsTooLong", i + 1, MaxInstructions));
            // Un agente non delega a se stesso, e in una fase riceve un solo incarico.
            if (r.Coordinator.Length > 0 && phase.Any(s => s.Agent.Equals(r.Coordinator, StringComparison.OrdinalIgnoreCase)))
                errors.Add(T("flow.err.coordinatorInPhase", i + 1, r.Coordinator));
            if (phase.Where(s => s.Agent.Length > 0).GroupBy(s => s.Agent, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1) is { } twice)
                errors.Add(T("flow.err.agentTwice", i + 1, twice.Key));
        }
        return errors;
    }

    static string Agent(string? name) => (name ?? "").Trim().TrimStart('@').Trim();
}

// Il disegno di un flusso prima di avviarlo: gli agenti di ogni fase, poi chi coordina. Avviato, il grafo lo dà il workflow vero.
public static class FlowPreview
{
    public const string Compose = "compose";

    public static WorkflowGraphDto Of(string coordinator, IReadOnlyList<IReadOnlyList<string>> phases)
    {
        List<WorkflowNodeDto> nodes = [];
        List<WorkflowEdgeDto> edges = [];
        List<string> previous = [];
        var layer = 0;
        foreach (var phase in phases.Where(p => p.Count > 0))
        {
            List<string> current = [];
            for (var row = 0; row < phase.Count; row++)
            {
                var id = $"step-{layer}-{row}";
                nodes.Add(new(id, WorkflowGraphKinds.Executor, layer, row, phase[row].Length == 0 ? "?" : phase[row]));
                edges.AddRange(previous.Select(p => new WorkflowEdgeDto(p, id, WorkflowGraphKinds.Direct)));
                current.Add(id);
            }
            previous = current;
            layer++;
        }
        nodes.Add(new(Compose, WorkflowGraphKinds.Executor, layer, 0, coordinator.Length == 0 ? "?" : coordinator));
        edges.AddRange(previous.Select(p => new WorkflowEdgeDto(p, Compose, WorkflowGraphKinds.Direct)));
        return new("flow", nodes[0].Id, nodes, edges);
    }

    public static WorkflowGraphDto Of(FlowDto flow) => Of(flow.Coordinator, [.. flow.Phases.Select(p => p.Select(s => s.Agent).ToList())]);
}
