using System.Text.Json;
using System.Text.Json.Nodes;
using AgentWeb.Shared.Agents;
using Microsoft.Extensions.AI;

using static AgentWeb.Shared.Lang;

namespace AgentWeb.Web;

// Approvazione dei tool (punto 3 di MAF): ogni strumento dei server MCP diventa ApprovalRequiredAIFunction. Il FunctionInvokingChatClient di LlmClients allora non li esegue: la risposta dell'agente
// contiene ToolApprovalRequestContent, la sessione dell'agente si salva sulla card Approva/Rifiuta e il task riprende
// da lì con la decisione (ToolApprovalResponseContent). In una delega (ask_agent) la card salva la catena intera, dal delegato
// che vuole lo strumento a chi ha avviato la conversazione. Solo regole e formato, senza I/O.
public static class ToolApprovals
{
    const int MaxArgs = 150;

    // Gli strumenti MCP che l'agente può usare, incartati: nessuno parte senza il sì di una persona, tranne quelli dei server
    // che un admin ha segnato come fidati (McpServerConfig.Trusted).
    public static List<AITool> Tools(Dictionary<string, List<AITool>> byServer, IReadOnlyCollection<string> trusted) =>
        byServer.SelectMany(kv => trusted.Contains(kv.Key, StringComparer.OrdinalIgnoreCase) ? kv.Value : kv.Value.Select(Guard)).ToList();

    static AITool Guard(AITool tool) => tool is AIFunction f and not ApprovalRequiredAIFunction ? new ApprovalRequiredAIFunction(f) : tool;

    public static List<ToolApprovalRequestContent> Requests(IEnumerable<ChatMessage> messages) =>
        messages.SelectMany(m => m.Contents).OfType<ToolApprovalRequestContent>().ToList();

    public static string Names(IEnumerable<ToolApprovalRequestContent> requests) =>
        string.Join(", ", requests.Select(r => Name(r.ToolCall)).Distinct(StringComparer.Ordinal));

    // Il testo della card: strumento e argomenti di ogni chiamata, entro la lunghezza massima di una domanda.
    // In una delega dice anche chi vuole lo strumento e per conto di chi (la card è di chi ha avviato la catena).
    public static string Question(IReadOnlyList<PausedAgent> chain)
    {
        var lines = string.Join("\n", chain[0].Requests.Select(r => $"- {Name(r.ToolCall)}({Short(Arguments(r.ToolCall), MaxArgs)})"));
        var q = chain.Count > 1 ? T("approval.questionDelegated", chain[0].Agent, chain[1].Agent, lines) : T("approval.question", lines);
        return Short(q, CardRules.MaxQuestion);
    }

    // Stato salvato sulla card: la catena degli agenti fermi, dal più interno (quello che vuole lo strumento) a chi l'ha avviata.
    // In cima "session" e "requests" del più interno, come nel formato di una sola sessione; "callers" sono gli agenti che
    // delegavano, ognuno con la sua sessione e la chiamata ask_agent che aspetta la risposta.
    public static string Serialize(IReadOnlyList<PausedAgent> chain) => new JsonObject
    {
        ["agent"] = chain[0].Agent,
        ["session"] = JsonNode.Parse(chain[0].Session.GetRawText()),
        ["requests"] = JsonSerializer.SerializeToNode(chain[0].Requests.Cast<AIContent>().ToList(), AIJsonUtilities.DefaultOptions),
        ["focus"] = chain[0].Focus,
        ["callers"] = new JsonArray(chain.Skip(1).Select(c => (JsonNode?)new JsonObject
        {
            ["agent"] = c.Agent,
            ["session"] = JsonNode.Parse(c.Session.GetRawText()),
            ["callId"] = c.CallId,
            ["focus"] = c.Focus,
        }).ToArray()),
    }.ToJsonString();

    // rootAgent: l'autore della card. Uno stato senza "agent" (card create prima delle deleghe) è la sola sessione di rootAgent.
    public static List<PausedAgent> Parse(string state, string rootAgent)
    {
        using var doc = JsonDocument.Parse(state);
        var root = doc.RootElement;
        var requests = root.GetProperty("requests").Deserialize<List<AIContent>>(AIJsonUtilities.DefaultOptions) ?? [];
        var agent = root.TryGetProperty("agent", out var a) && a.GetString() is { Length: > 0 } name ? name : rootAgent;
        List<PausedAgent> chain = [new(agent, root.GetProperty("session").Clone(), requests.OfType<ToolApprovalRequestContent>().ToList(), Focus: Focus(root))];
        if (root.TryGetProperty("callers", out var callers))
            chain.AddRange(callers.EnumerateArray().Select(c => new PausedAgent(c.GetProperty("agent").GetString()!, c.GetProperty("session").Clone(), [],
                c.GetProperty("callId").GetString(), Focus(c))));
        return chain;

        static string? Focus(JsonElement e) => e.TryGetProperty("focus", out var f) ? f.GetString() : null; // assente nelle card di prima
    }

    static string Name(ToolCallContent call) => call is FunctionCallContent f ? f.Name : call.CallId;

    static string Arguments(ToolCallContent call) => call is FunctionCallContent { Arguments: { } a }
        ? JsonSerializer.Serialize(a, AIJsonUtilities.DefaultOptions)
        : "";

    static string Short(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";
}

// Un agente fermo su un'approvazione: la sua sessione MAF serializzata. Requests: le chiamate da approvare (solo per l'agente
// più interno, quello che vuole lo strumento); CallId: per chi delegava, la chiamata ask_agent che aspetta la risposta del delegato.
// Focus: la richiesta su cui lavorava (AgentCall.Focus); alla ripresa il messaggio che riattiva l'agente è solo la risposta alla card.
public sealed record PausedAgent(string Agent, JsonElement Session, IReadOnlyList<ToolApprovalRequestContent> Requests, string? CallId = null, string? Focus = null);

// Un delegato (Depth > 0) si è fermato su un'approvazione: risale la catena delle deleghe fino all'agente di primo livello,
// che ha il canale, il thread e la persona a cui chiederla. Ogni agente attraversato aggiunge la propria sessione.
public sealed class DelegationPausedException(IReadOnlyList<PausedAgent> chain) : Exception("Delega in attesa di approvazione")
{
    public IReadOnlyList<PausedAgent> Chain { get; } = chain;
}
