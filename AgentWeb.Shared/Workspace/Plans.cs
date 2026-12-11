using static AgentWeb.Shared.Lang;

namespace AgentWeb.Shared.Workspace;

// Un passo di un piano (plan_tasks di un agente) o di un flusso salvato. After: i passi, numerati da 1, che devono finire
// prima (solo passi precedenti: il piano non può avere cicli); Approval: quando è pronto aspetta l'ok di una persona.
// In un flusso, "{input}" in titolo e descrizione diventa il testo con cui lo si avvia.
public sealed record PlanStepDto(
    [property: LDescription("plan.step.title")] string Title,
    [property: LDescription("plan.step.description")] string Description,
    [property: LDescription("plan.step.assignee")] string Assignee,
    [property: LDescription("plan.step.after")] List<int>? After = null,
    [property: LDescription("plan.step.approval")] bool Approval = false);

// Flusso: una sequenza di passi definita una volta e avviata quando serve, in un canale, con un testo di partenza.
public sealed record FlowDto(int Id, string Name, string Description, List<PlanStepDto> Steps, string CreatedBy, DateTimeOffset UpdatedAt);
public sealed record SaveFlowRequest(string Name, string Description, List<PlanStepDto> Steps);
public sealed record RunFlowRequest(int ChannelId, string Input);

public static class PlanRules
{
    // MaxDepth: un passo può fare a sua volta un piano, ma non oltre (niente catene infinite di agenti che si dividono il lavoro).
    // MaxChildren: passi totali di un task, compresi i piani rifatti dopo un passo fallito.
    public const int MaxSteps = 10, MaxDepth = 2, MaxChildren = 20, MaxName = 80, MaxInput = 4000;
    public const string InputPlaceholder = "{input}";

    public static List<string> Validate(IReadOnlyList<PlanStepDto>? steps)
    {
        if (steps is not { Count: > 0 }) return [T("plan.noSteps")];
        var errors = new List<string>();
        if (steps.Count > MaxSteps) errors.Add(T("plan.tooManySteps", MaxSteps));
        for (var i = 0; i < steps.Count; i++)
        {
            var (s, n) = (steps[i], i + 1);
            if (s is null) { errors.Add(T("plan.stepTitle", n)); continue; }
            if (string.IsNullOrWhiteSpace(s.Title)) errors.Add(T("plan.stepTitle", n));
            else if (s.Title.Trim().Length > 200) errors.Add(T("field.tooLong", T("field.title"), 200));
            if ((s.Description ?? "").Length > 4000) errors.Add(T("field.tooLong", T("field.description"), 4000));
            if (string.IsNullOrWhiteSpace((s.Assignee ?? "").Trim().TrimStart('@'))) errors.Add(T("plan.stepAssignee", n));
            foreach (var a in s.After ?? []) if (a < 1 || a >= n) errors.Add(T("plan.stepAfter", n, a));
        }
        return errors;
    }

    public static List<string> ValidateFlow(SaveFlowRequest? f)
    {
        if (f is null) return [T("plan.noSteps")];
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(f.Name)) errors.Add(T("flow.nameRequired"));
        else if (f.Name.Trim().Length > MaxName) errors.Add(T("field.tooLong", T("flow.name"), MaxName));
        if ((f.Description ?? "").Length > 1000) errors.Add(T("field.tooLong", T("field.description"), 1000));
        errors.AddRange(Validate(f.Steps));
        return errors;
    }

    public static string Fill(string? text, string? input) => (text ?? "").Replace(InputPlaceholder, input ?? "");

    public static bool IsFinished(WorkStatus s) => s is WorkStatus.Done or WorkStatus.Failed or WorkStatus.Closed;
}

public static class PlanUi
{
    // "Approva" solo quando il server lo accetta: passo da approvare in attesa, con i passi da cui dipende già fatti.
    public static bool CanApprove(TaskDto t, IReadOnlyCollection<TaskDto> all) =>
        t is { Status: WorkStatus.Waiting, NeedsApproval: true }
        && (t.DependsOn ?? []).All(d => all.Any(x => x.Id == d && x.Status == WorkStatus.Done));

    // Editor dei flussi, dopo aver spostato o tolto passi: after[k] = dipendenze (numeri da 1) del passo k di prima,
    // order[i] = posizione di prima (da 0) del passo che ora è l'i-esimo. Le dipendenze seguono i passi; restano solo
    // quelle verso passi che vengono ancora prima (un passo tolto o finito dopo non si aspetta).
    public static List<List<int>> RemapAfter(IReadOnlyList<IReadOnlyCollection<int>> after, IReadOnlyList<int> order)
    {
        var now = new Dictionary<int, int>();
        for (var i = 0; i < order.Count; i++) now[order[i]] = i;
        return [.. order.Select((old, i) => (List<int>)[.. after[old]
            .Select(n => now.TryGetValue(n - 1, out var j) ? j : -1).Where(j => j >= 0 && j < i).Select(j => j + 1).Distinct().Order()])];
    }
}
