namespace AgentWeb.Shared.Workspace;

// Orchestratore di audit: chi lo avvia indica il canale in cui lavorare e il bersaglio da controllare
// (il codice incollato o un URL pubblico: è il testo che arriva ai quattro agenti).
public sealed record StartAuditRequest(int ChannelId, string Target);

// Esito dell'avvio: il task del coordinatore (un workflow MAF: tre revisori in parallelo, poi il verdetto) e la squadra.
public sealed record AuditRunDto(int ChannelId, int TaskId, List<string> Agents);
