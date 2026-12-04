namespace AgentWeb.Shared.Workspace;

// Elenco task dell'app per iPhone: sezioni "Assegnati a te", "Creati da te" e (solo con "Tutti") "Altri".
// Un task assegnato a te che hai anche creato sta solo tra gli assegnati: ogni task compare una volta sola.
public sealed record TaskGroups(IReadOnlyList<TaskDto> AssignedToMe, IReadOnlyList<TaskDto> StartedByMe, IReadOnlyList<TaskDto> Others)
{
    public static TaskGroups Split(IEnumerable<TaskDto> tasks, string me)
    {
        ArgumentNullException.ThrowIfNull(tasks);
        List<TaskDto> assigned = [], started = [], others = [];
        foreach (var t in tasks)
        {
            if (string.Equals(t.Assignee, me, StringComparison.OrdinalIgnoreCase)) assigned.Add(t);
            else if (string.Equals(t.CreatedBy, me, StringComparison.OrdinalIgnoreCase)) started.Add(t);
            else others.Add(t);
        }
        return new(assigned, started, others);
    }
}
