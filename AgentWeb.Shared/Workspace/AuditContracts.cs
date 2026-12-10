namespace AgentWeb.Shared.Workspace;

// Orchestratore di audit: chi lo avvia indica il canale in cui lavorare e il bersaglio da controllare
// (un percorso del repository, un servizio, una descrizione: è il testo che arriva ai quattro agenti).
public sealed record StartAuditRequest(int ChannelId, string Target);

// Esito dell'avvio: il task che coordina i quattro passi e i revisori dell'audit.
public sealed record AuditRunDto(int ChannelId, int RootTaskId, string Flow, List<string> Agents);
