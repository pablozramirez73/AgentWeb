using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentWeb.Shared.Workspace;
using Microsoft.EntityFrameworkCore;
using static AgentWeb.Shared.Lang;

namespace AgentWeb.Web;

// Segreti per gli agenti daemon. Il server non ha la chiave per aprirli: controlla solo che il JWE abbia la forma giusta
// (così non conserva né inoltra spazzatura), lo tiene finché il computer non conferma di averlo ricevuto, poi lo cancella.
public static partial class SecretRules
{
    public const int MaxJwe = 8192, MaxPlaintext = 4096;
    public const string Marker = "SECRET:";

    // Come una variabile d'ambiente, senza quelle di sistema o di AgentWeb (stessa regola di SecretVault nel daemon).
    public static bool ValidName(string? name) => name is not null && EnvName().IsMatch(name) && !name.StartsWith("AGENTWEB_", StringComparison.Ordinal)
        && name is not ("PATH" or "HOME" or "USER" or "LOGNAME" or "SHELL" or "LANG" or "LC_ALL" or "LC_CTYPE" or "TMPDIR" or "TERM"
            or "LD_PRELOAD" or "LD_LIBRARY_PATH" or "DYLD_INSERT_LIBRARIES");

    // "SECRET: NOME | domanda" (la prima riga della risposta di un agente daemon). Null se non è un marcatore valido.
    public static (string Name, string Question)? ParseMarker(string? text)
    {
        var line = (text ?? "").TrimStart().ReplaceLineEndings("\n").Split('\n')[0];
        if (!line.StartsWith(Marker, StringComparison.OrdinalIgnoreCase)) return null;
        var parts = line[Marker.Length..].Split('|', 2);
        var name = parts[0].Trim();
        var question = parts.Length > 1 ? parts[1].Trim() : "";
        return ValidName(name) ? (name, question.Length > 0 ? question : name) : null;
    }

    // Forma di un JWE compatto ECDH-ES + A256GCM (la crittografia la verifica il daemon, che ha la chiave).
    public static void CheckJwe(string? compact)
    {
        if (compact is not { Length: > 0 and <= MaxJwe }) throw new ArgumentException(T("secret.badSealed"));
        var p = compact.Split('.');
        if (p.Length != 5 || p[1].Length != 0) throw new ArgumentException(T("secret.badSealed"));
        try
        {
            using var header = JsonDocument.Parse(Decode(p[0]));
            var h = header.RootElement;
            var ok = h.GetProperty("alg").GetString() == "ECDH-ES" && h.GetProperty("enc").GetString() == "A256GCM"
                && h.GetProperty("epk") is { } epk && epk.GetProperty("kty").GetString() == "EC" && epk.GetProperty("crv").GetString() == "P-256"
                && Decode(epk.GetProperty("x").GetString()!).Length == 32 && Decode(epk.GetProperty("y").GetString()!).Length == 32
                && Decode(p[2]).Length == 12 && Decode(p[4]).Length == 16 && Decode(p[3]).Length is > 0 and <= MaxPlaintext;
            if (!ok) throw new ArgumentException(T("secret.badSealed"));
        }
        catch (Exception e) when (e is JsonException or FormatException or KeyNotFoundException or InvalidOperationException or NullReferenceException)
        {
            throw new ArgumentException(T("secret.badSealed"));
        }
    }

    public static bool ValidKeyPart(string? s) { try { return s is { Length: 43 } && Decode(s).Length == 32; } catch (FormatException) { return false; } }

    static byte[] Decode(string s)
    {
        s = s.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(s + new string('=', (4 - s.Length % 4) % 4));
    }

    [GeneratedRegex("^[A-Z][A-Z0-9_]{1,63}$")] private static partial Regex EnvName();
}

public sealed partial class WorkspaceStore
{
    // Autorità interna (worker): l'agente daemon ha chiesto un segreto. Va cifrato per il computer del suo utente che ha
    // il suo runtime e una chiave (il più recente). audience: chi può rispondere (nei task chi l'ha chiesto, in chat chi l'ha menzionato).
    public async Task<ActionCardDto> CreateSecretCardAsync(int channelId, string agent, string name, string question, int? taskId, long? threadId, string? audience, long? requestId = null)
    {
        if (!SecretRules.ValidName(name)) throw new ArgumentException(T("secret.badName", name));
        var (q, _) = CardRules.ValidateNew(question, null, CardKind.Text);
        var config = settings.Get().FindLocal(agent);
        if (config?.DaemonOwner is not { } owner) throw new ArgumentException(T("secret.onlyDaemon", agent));
        var (o, runtime) = (owner.Trim().ToLowerInvariant(), config.Llm.DefaultModel.Trim().ToLowerInvariant());
        await using var db = await dbf.CreateDbContextAsync();
        if (taskId is { } id)
        {
            var task = await db.Tasks.AsNoTracking().FirstOrDefaultAsync(t => t.Id == id && t.ChannelId == channelId)
                ?? throw new KeyNotFoundException(T("card.err.taskNotFound", id));
            if (settings.Get().EnabledAgentNames().Contains(task.CreatedBy, StringComparer.OrdinalIgnoreCase))
                throw new ArgumentException(T("card.err.agentRequester", id, task.CreatedBy));
            audience = task.CreatedBy;
        }
        var machine = await db.DaemonMachines.AsNoTracking().Where(m => m.Owner == o && m.KeyX != null && m.KeyY != null && m.Runtimes.Contains(runtime))
            .OrderByDescending(m => m.LastSeen).FirstOrDefaultAsync()
            ?? throw new ArgumentException(T("secret.noKey", owner));

        var message = await PostAsync(channelId, agent, AuthorKind.Agent, q, NoMentions, parentId: threadId);
        var now = DateTimeOffset.UtcNow;
        var card = new ActionCardEntity
        {
            ChannelId = channelId, MessageId = message.Id, TaskId = taskId, Author = agent, Question = q, Kind = CardKind.Secret, Options = [],
            Audience = audience, CreatedAt = now, ExpiresAt = now.AddHours(CardRules.DefaultHours),
            SecretName = name, RecipientOwner = o, Machine = machine.Name, KeyX = machine.KeyX, KeyY = machine.KeyY, RequestId = requestId,
        };
        db.ActionCards.Add(card);
        await db.SaveChangesAsync();
        var dto = ToDto(card, now);
        bus.Publish(new("card", channelId, Card: dto));
        return dto;
    }

    // Per il daemon: i segreti cifrati per la chiave del suo computer (stesso utente), ancora da consegnare.
    public async Task<List<SealedSecretDto>> SecretsForAsync(string owner, string sid)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var o = owner.Trim().ToLowerInvariant();
        var key = await db.DaemonMachines.AsNoTracking().Where(m => m.Sid == sid && m.Owner == o).Select(m => m.KeyX).FirstOrDefaultAsync();
        if (key is null) return [];
        return await db.ActionCards.AsNoTracking().Where(c => c.RecipientOwner == o && c.KeyX == key && c.Sealed != null)
            .OrderBy(c => c.Id).Select(c => new SealedSecretDto(c.Id, c.Author, c.SecretName!, c.Sealed!)).ToListAsync();
    }

    // Il daemon ha aperto (o non è riuscito ad aprire) il segreto: il testo cifrato si cancella in entrambi i casi.
    // Se non è riuscito lo si dice nel thread della domanda, così chi l'ha inviato sa che deve rifarlo.
    public async Task<bool> AckSecretAsync(string owner, string sid, long cardId, string? error)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var o = owner.Trim().ToLowerInvariant();
        var key = await db.DaemonMachines.AsNoTracking().Where(m => m.Sid == sid && m.Owner == o).Select(m => m.KeyX).FirstOrDefaultAsync();
        var card = key is null ? null : await db.ActionCards.AsNoTracking().FirstOrDefaultAsync(c => c.Id == cardId && c.RecipientOwner == o && c.KeyX == key && c.Sealed != null);
        if (card is null) return false;
        var now = DateTimeOffset.UtcNow;
        await db.ActionCards.Where(c => c.Id == cardId).ExecuteUpdateAsync(u => u.SetProperty(c => c.Sealed, (string?)null).SetProperty(c => c.DeliveredAt, now));
        if (error is { Length: > 0 })
        {
            var root = await db.Messages.Where(m => m.Id == card.MessageId).Select(m => (long?)(m.ParentId ?? m.Id)).FirstOrDefaultAsync() ?? card.MessageId;
            await PostAsync(card.ChannelId, "Sistema", AuthorKind.System, T("secret.failed", card.SecretName, card.Machine, error.Length > 200 ? error[..200] : error), parentId: root);
        }
        return true;
    }
}
