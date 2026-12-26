using static AgentWeb.Shared.Lang;

namespace AgentWeb.Shared.Workspace;

// Nome di uno stato per le pagine. Il database (o un server più nuovo dell'app installata) può contenere un valore che questa
// versione non conosce: si mostra come "Sconosciuto", non deve impedire di vedere tutti gli altri task.
public static class TaskStatusText
{
    public static string Label(WorkStatus s) =>
        s == WorkStatus.Backlog ? "Backlog" : T(Enum.IsDefined(s) ? $"task.status.{s}" : "task.status.unknown");

    // Stato con cui board e filtri trattano il task: uno sconosciuto sta tra i chiusi, dove si vede e si può spostare.
    public static WorkStatus Known(WorkStatus s) => Enum.IsDefined(s) ? s : WorkStatus.Closed;

    // "Riapri" (torna "Da fare") nell'elenco del canale: per tutto ciò che non è già da fare o in corso.
    public static bool CanReopen(WorkStatus s) => Known(s) is WorkStatus.Done or WorkStatus.Failed or WorkStatus.Closed or WorkStatus.Backlog;
}
