namespace AgentWeb.Shared.Workspace;

// Il workflow MAF di un task (piano → sotto-compiti in parallelo → composizione), come lo mostra la pagina Orchestrazioni.
// Phase: "plan", "subtasks", "compose", "done"; Status: "running", "waiting" (fermo su una card di approvazione), "done", "failed", "stopped".
// Resumed: ripreso da un checkpoint dopo un riavvio (i sotto-compiti conclusi prima non si rivedono).
public sealed record WorkflowRunDto(int TaskId, int ChannelId, string Title, string Coordinator, DateTimeOffset StartedAt,
    DateTimeOffset? FinishedAt, string Phase, string Status, bool Resumed, List<WorkflowSubtaskDto> Subtasks, string? Error = null, string ChannelName = "");

// Un sotto-compito affidato a un agente del canale. Answer: l'inizio della risposta (la risposta intera è nel canale).
public sealed record WorkflowSubtaskDto(string Agent, string Question, bool Done, string? Answer = null);

public static class WorkflowPhases
{
    public const string Plan = "plan", Subtasks = "subtasks", Compose = "compose", Done = "done";
    public const string Running = "running", Waiting = "waiting", Succeeded = "done", Failed = "failed", Stopped = "stopped";
}
