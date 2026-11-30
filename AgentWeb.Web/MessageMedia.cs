using System.Text.RegularExpressions;
using AgentWeb.Shared.Workspace;
using Microsoft.EntityFrameworkCore;
using static AgentWeb.Shared.Lang;

namespace AgentWeb.Web;

// Regole degli allegati, senza I/O.
public static partial class MessageMedia
{
    public const int MaxBytes = 5 * 1024 * 1024, MaxFileName = 100, MaxCaption = 3500;

    // Il tipo lo decidono i primi byte, non il nome né il tipo dichiarato: niente SVG o HTML mascherati da immagine.
    public static string? Sniff(ReadOnlySpan<byte> d) =>
        Profile.SniffImage(d) ?? (d.StartsWith("GIF87a"u8) || d.StartsWith("GIF89a"u8) ? "image/gif" : null);

    // Nome mostrato nel testo come ![nome](…): senza percorso né caratteri che chiuderebbero il Markdown.
    public static string SafeFileName(string? name)
    {
        var n = Path.GetFileName((name ?? "").Replace('\\', '/'));
        n = Unsafe().Replace(n, "_").Trim();
        if (n.Length == 0) n = "immagine";
        return n.Length <= MaxFileName ? n : n[..MaxFileName];
    }

    public static string ImageMarkdown(string fileName, string id) => $"![{fileName}](attachment:{id})";

    [GeneratedRegex(@"[\[\]()\r\n\t\p{C}]")] private static partial Regex Unsafe();
}

// Reazioni e immagini dei messaggi. Tutto passa da ChannelVisibility con l'utente che agisce.
public sealed partial class WorkspaceStore
{
    const int ReactionWindow = 200; // come i messaggi caricati da una pagina (GetMessagesAsync)

    public async Task<List<ReactionDto>> GetReactionsAsync(int channelId, string user)
    {
        await using var db = await dbf.CreateDbContextAsync();
        await ChannelVisibility.EnsureAccessAsync(db, channelId, user);
        var from = await db.Messages.Where(m => m.ChannelId == channelId).OrderByDescending(m => m.Id).Skip(ReactionWindow - 1)
            .Select(m => (long?)m.Id).FirstOrDefaultAsync() ?? 0;
        var rows = await db.Reactions.AsNoTracking().Where(r => r.ChannelId == channelId && r.MessageId >= from)
            .OrderBy(r => r.At).ToListAsync();
        return Group(rows);
    }

    // Aggiunge la reazione o, se c'è già, la toglie. Restituisce le reazioni del messaggio dopo il cambio (anche agli altri, come evento).
    public async Task<List<ReactionDto>> ToggleReactionAsync(int channelId, long messageId, string user, string emoji)
    {
        if (!Reactions.Allowed.Contains(emoji)) throw new ArgumentException(T("react.notAllowed"));
        await using var db = await dbf.CreateDbContextAsync();
        await ChannelVisibility.EnsureAccessAsync(db, channelId, user);
        if (!await db.Messages.AnyAsync(m => m.Id == messageId && m.ChannelId == channelId && m.Kind != AuthorKind.System))
            throw new KeyNotFoundException(T("nf.message", messageId));
        // Toglie se c'è; altrimenti aggiunge (ON CONFLICT: due clic insieme non fanno errore).
        if (await db.Reactions.Where(r => r.MessageId == messageId && r.UserName == user && r.Emoji == emoji).ExecuteDeleteAsync() == 0)
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO "Reactions" ("MessageId", "UserName", "Emoji", "ChannelId", "At") VALUES ({messageId}, {user}, {emoji}, {channelId}, {DateTimeOffset.UtcNow})
                ON CONFLICT DO NOTHING
                """);
        var current = Group(await db.Reactions.AsNoTracking().Where(r => r.MessageId == messageId).OrderBy(r => r.At).ToListAsync());
        bus.Publish(new("reactions", channelId, MessageId: messageId, Reactions: current));
        return current;
    }

    // Immagine come messaggio: allegato salvato, poi il messaggio con la didascalia e il riferimento ![nome](attachment:id).
    // Le @menzioni della didascalia funzionano come in un messaggio normale (stesso PostUserMessageAsync).
    public async Task<MessageDto> SendImageAsync(int channelId, string user, string? fileName, byte[] data, string? caption, long? parentId, string? clientId)
    {
        if (data.Length == 0) throw new ArgumentException(T("att.empty"));
        if (data.Length > MessageMedia.MaxBytes) throw new ArgumentException(T("att.tooLarge", MessageMedia.MaxBytes / 1024 / 1024));
        var type = MessageMedia.Sniff(data) ?? throw new ArgumentException(T("att.format"));
        caption = caption?.Trim();
        if (caption is { Length: > MessageMedia.MaxCaption }) throw new ArgumentException(T("field.tooLong", T("att.caption"), MessageMedia.MaxCaption));
        var name = MessageMedia.SafeFileName(fileName);
        var attachment = new AttachmentEntity
        {
            Id = Guid.NewGuid().ToString("N"), ChannelId = channelId, UploadedBy = user, FileName = name, ContentType = type,
            Size = data.Length, Data = data, CreatedAt = DateTimeOffset.UtcNow,
        };
        await using (var db = await dbf.CreateDbContextAsync())
        {
            await ChannelVisibility.EnsureAccessAsync(db, channelId, user);
            db.Attachments.Add(attachment);
            await db.SaveChangesAsync();
        }
        var text = (string.IsNullOrEmpty(caption) ? "" : caption + "\n") + MessageMedia.ImageMarkdown(name, attachment.Id);
        return await PostUserMessageAsync(channelId, user, text, clientId, parentId);
    }

    // Chi non vede il canale dell'allegato non lo vede (404 come i canali privati), anche se ne conosce l'id.
    public async Task<AttachmentDto> GetAttachmentAsync(string id, string user)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var a = id.Length == 32 ? await db.Attachments.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id) : null;
        if (a is null || !await ChannelVisibility.CanAccessAsync(db, a.ChannelId, user)) throw new KeyNotFoundException(T("att.notFound"));
        return new(a.ContentType, a.Data, a.FileName);
    }

    static List<ReactionDto> Group(IEnumerable<ReactionEntity> rows) =>
        rows.GroupBy(r => (r.MessageId, r.Emoji))
            .OrderBy(g => g.Key.MessageId).ThenBy(g => Reactions.Allowed.ToList().IndexOf(g.Key.Emoji))
            .Select(g => new ReactionDto(g.Key.MessageId, g.Key.Emoji, g.Select(r => r.UserName).ToList())).ToList();
}
