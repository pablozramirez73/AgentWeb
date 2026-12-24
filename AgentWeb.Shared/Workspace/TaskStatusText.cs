using static AgentWeb.Shared.Lang;

namespace AgentWeb.Shared.Workspace;

// Nome di uno stato per le pagine. Il database (o un server più nuovo dell'app installata) può contenere un valore che questa
// versione non conosce: si mostra come "Sconosciuto", non deve impedire di vedere tutti gli altri task.
public static class TaskStatusText
{
    public static string Label(WorkStatus s) =>
        s == WorkStatus.Backlog ? "Backlog" : T(Enum.IsDefined(s) ? $"task.status.{s}" : "task.status.unknown");
}
