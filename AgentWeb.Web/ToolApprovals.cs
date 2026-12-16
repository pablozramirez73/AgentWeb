using System.Text.Json;
using System.Text.Json.Nodes;
using AgentWeb.Shared.Agents;
using Microsoft.Extensions.AI;

using static AgentWeb.Shared.Lang;

namespace AgentWeb.Web;

// Approvazione dei tool (punto 3 di MAF): ogni strumento dei server MCP diventa ApprovalRequiredAIFunction. Il FunctionInvokingChatClient di LlmClients allora non li esegue: la risposta dell'agente
// contiene ToolApprovalRequestContent, la sessione dell'agente si salva sulla card Approva/Rifiuta e il task riprende
// da lì con la decisione (ToolApprovalResponseContent). Solo regole e formato, senza I/O.
public static class ToolApprovals
{
    const int MaxArgs = 150;

    // Gli strumenti MCP che l'agente può usare, tutti incartati: nessuno parte senza il sì di una persona.
    public static List<AITool> Tools(Dictionary<string, List<AITool>> byServer) => byServer.Values.SelectMany(t => t).Select(Guard).ToList();

    static AITool Guard(AITool tool) => tool is AIFunction f and not ApprovalRequiredAIFunction ? new ApprovalRequiredAIFunction(f) : tool;

    public static List<ToolApprovalRequestContent> Requests(IEnumerable<ChatMessage> messages) =>
        messages.SelectMany(m => m.Contents).OfType<ToolApprovalRequestContent>().ToList();

    public static string Names(IEnumerable<ToolApprovalRequestContent> requests) =>
        string.Join(", ", requests.Select(r => Name(r.ToolCall)).Distinct(StringComparer.Ordinal));

    // Il testo della card: strumento e argomenti di ogni chiamata, entro la lunghezza massima di una domanda.
    public static string Question(IEnumerable<ToolApprovalRequestContent> requests)
    {
        var lines = string.Join("\n", requests.Select(r => $"- {Name(r.ToolCall)}({Short(Arguments(r.ToolCall), MaxArgs)})"));
        var q = T("approval.question", lines);
        return Short(q, CardRules.MaxQuestion);
    }

    // Stato salvato sulla card: la sessione serializzata da MAF e le richieste a cui rispondere.
    public static string Serialize(JsonElement session, IReadOnlyList<ToolApprovalRequestContent> requests) => new JsonObject
    {
        ["session"] = JsonNode.Parse(session.GetRawText()),
        ["requests"] = JsonSerializer.SerializeToNode(requests.Cast<AIContent>().ToList(), AIJsonUtilities.DefaultOptions),
    }.ToJsonString();

    public static (JsonElement Session, List<ToolApprovalRequestContent> Requests) Parse(string state)
    {
        using var doc = JsonDocument.Parse(state);
        var requests = doc.RootElement.GetProperty("requests").Deserialize<List<AIContent>>(AIJsonUtilities.DefaultOptions) ?? [];
        return (doc.RootElement.GetProperty("session").Clone(), requests.OfType<ToolApprovalRequestContent>().ToList());
    }

    static string Name(ToolCallContent call) => call is FunctionCallContent f ? f.Name : call.CallId;

    static string Arguments(ToolCallContent call) => call is FunctionCallContent { Arguments: { } a }
        ? JsonSerializer.Serialize(a, AIJsonUtilities.DefaultOptions)
        : "";

    static string Short(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";
}
