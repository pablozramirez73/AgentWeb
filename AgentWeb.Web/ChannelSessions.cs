using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;

using static AgentWeb.Shared.Lang;

namespace AgentWeb.Web;

// Sessione dell'agente per canale: la conversazione di Microsoft Agent Framework (AgentSession) di ogni agente in ogni canale
// resta tra una risposta in chat e la successiva, così chiamate e risultati degli strumenti non si perdono.
// Il prompt di ogni giro porta già la trascrizione del canale: nella sessione la richiesta resta solo in forma breve,
// e restano gli ultimi giri con testi e risultati accorciati. Solo regole, senza I/O.
public static class SessionHistory
{
    public const int MaxTurns = 6, MaxText = 2000, MaxRequest = 300;
    public const string RequestKey = "agentweb.request";
    // Una sessione ferma da più di così riparte da zero: i risultati vecchi degli strumenti non sono più affidabili.
    public static readonly TimeSpan MaxAge = TimeSpan.FromDays(2);

    // Il messaggio della richiesta di chat: il prompt intero per questo giro, marcato con la richiesta breve
    // che nella sessione salvata prende il suo posto.
    public static ChatMessage Request(string prompt, string? focus) => new(ChatRole.User, prompt)
    {
        AdditionalProperties = new() { [RequestKey] = Short(focus ?? "", MaxRequest) },
    };

    // La storia da salvare: richieste brevi, approvazioni ridotte alla chiamata, niente chiamate senza risultato
    // (giri interrotti, approvazioni mai risposte), testi lunghi accorciati, ultimi MaxTurns giri.
    public static List<ChatMessage> Compact(IEnumerable<ChatMessage> history)
    {
        List<ChatMessage> messages = [];
        foreach (var m in history)
        {
            List<AIContent> contents = m.Role == ChatRole.User && RequestOf(m) is { } request
                ? [new TextContent(T("session.request", request))]
                : m.Contents.Select(Simplify).OfType<AIContent>().ToList();
            messages.Add(new ChatMessage(m.Role, contents) { AuthorName = m.AuthorName });
        }

        // Una chiamata resta solo con il suo risultato (e una volta sola), un risultato solo con la sua chiamata:
        // i provider rifiutano una storia con chiamate a metà.
        var results = messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Select(r => r.CallId).ToHashSet(StringComparer.Ordinal);
        HashSet<string> calls = new(StringComparer.Ordinal), answered = new(StringComparer.Ordinal);
        foreach (var m in messages)
            m.Contents = m.Contents.Where(c => c switch
            {
                FunctionCallContent f => results.Contains(f.CallId) && calls.Add(f.CallId),
                FunctionResultContent r => calls.Contains(r.CallId) && answered.Add(r.CallId),
                _ => true,
            }).ToList();
        messages.RemoveAll(m => m.Contents.Count == 0);

        // Un giro comincia da un messaggio della persona (i risultati degli strumenti hanno ruolo Tool).
        var starts = messages.Select((m, i) => (m.Role, i)).Where(x => x.Role == ChatRole.User).Select(x => x.i).ToList();
        return starts.Count == 0 ? [] : messages.Skip(starts[Math.Max(0, starts.Count - MaxTurns)]).ToList();
    }

    static string? RequestOf(ChatMessage m) => m.AdditionalProperties?.TryGetValue(RequestKey, out var v) == true
        ? v switch { string s => s, JsonElement { ValueKind: JsonValueKind.String } e => e.GetString(), _ => null }
        : null;

    static AIContent? Simplify(AIContent c) => c switch
    {
        ToolApprovalRequestContent { ToolCall: FunctionCallContent call } => call,
        ToolApprovalRequestContent or ToolApprovalResponseContent => null,
        TextReasoningContent or UsageContent => null, // ragionamento e token: servono solo nel giro in cui nascono
        TextContent t => t.Text.Length > MaxText ? new TextContent(Short(t.Text, MaxText)) : t,
        FunctionResultContent r => new FunctionResultContent(r.CallId, Short(ResultText(r.Result), MaxText)),
        _ => c,
    };

    static string ResultText(object? result) => result switch
    {
        null => "",
        string s => s,
        JsonElement { ValueKind: JsonValueKind.String } e => e.GetString() ?? "",
        JsonElement e => e.GetRawText(),
        _ => JsonSerializer.Serialize(result, AIJsonUtilities.DefaultOptions),
    };

    static string Short(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";
}

// Le sessioni salvate, una per agente e canale. Lette e scritte solo dal worker sotto il lock agente|canale:
// due risposte dello stesso agente nello stesso canale non si sovrascrivono la sessione.
public sealed class AgentSessionStore(IDbContextFactory<AppDb> dbf, TimeProvider time, ILogger<AgentSessionStore> log)
{
    public const int MaxStateChars = 256_000;

    public async Task<JsonElement?> LoadAsync(int channelId, string agent, CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var since = time.GetUtcNow() - SessionHistory.MaxAge;
        var state = await db.AgentSessions.AsNoTracking()
            .Where(s => s.ChannelId == channelId && s.Agent == agent && s.UpdatedAt > since)
            .Select(s => s.State).FirstOrDefaultAsync(ct);
        if (state is null) return null;
        try
        {
            using var doc = JsonDocument.Parse(state);
            return doc.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            log.LogWarning(ex, "Sessione di {Agent} nel canale {Channel} illeggibile: riparte da zero", agent, channelId);
            return null;
        }
    }

    public async Task SaveAsync(int channelId, string agent, JsonElement session, CancellationToken ct)
    {
        var state = session.GetRawText();
        if (state.Length > MaxStateChars)
        {
            // Già accorciata da SessionHistory: succede solo con molti strumenti in un giro. Meglio ripartire che crescere.
            log.LogWarning("Sessione di {Agent} nel canale {Channel} troppo grande ({Chars} caratteri): non salvata", agent, channelId, state.Length);
            await ForgetAsync(channelId, agent, ct);
            return;
        }
        await using var db = await dbf.CreateDbContextAsync(ct);
        var now = time.GetUtcNow();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "AgentSessions" ("ChannelId", "Agent", "State", "UpdatedAt") VALUES ({channelId}, {agent}, {state}, {now})
            ON CONFLICT ("ChannelId", "Agent") DO UPDATE SET "State" = EXCLUDED."State", "UpdatedAt" = EXCLUDED."UpdatedAt"
            """, ct);
    }

    public async Task ForgetAsync(int channelId, string agent, CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        await db.AgentSessions.Where(s => s.ChannelId == channelId && s.Agent == agent).ExecuteDeleteAsync(ct);
    }
}
