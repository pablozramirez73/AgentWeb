using System.Text;
using System.Text.RegularExpressions;

namespace AgentWeb.Shared.Workspace;

// Markdown dei messaggi: un sottoinsieme da chat, trasformato in una struttura (blocchi e pezzi di riga) che i componenti
// Blazor disegnano come testo. Mai HTML: niente MarkupString, quindi niente XSS anche con testo scritto da agenti o da altri.
// Blocchi: paragrafi (gli a capo restano), ``` codice ```, # titoli (1-3), > citazioni, elenchi - * + e 1. 2.
// In riga: `codice`, **grassetto**, *corsivo* / _corsivo_, ~~barrato~~, [testo](https://…), indirizzi http(s) nudi,
// ![nome](attachment:<id>) = immagine allegata al messaggio (solo allegati di AgentWeb, mai URL esterni).
public abstract record MdBlock;
public sealed record MdParagraph(IReadOnlyList<MdInline> Inlines) : MdBlock;
public sealed record MdHeading(int Level, IReadOnlyList<MdInline> Inlines) : MdBlock;
public sealed record MdCodeBlock(string Code, string? Language) : MdBlock;
public sealed record MdQuote(IReadOnlyList<MdInline> Inlines) : MdBlock;
public sealed record MdList(bool Ordered, int Start, IReadOnlyList<IReadOnlyList<MdInline>> Items) : MdBlock;

public abstract record MdInline;
public sealed record MdText(string Text) : MdInline;
public sealed record MdLineBreak : MdInline { public static readonly MdLineBreak Instance = new(); }
public sealed record MdCode(string Code) : MdInline;
public sealed record MdBold(IReadOnlyList<MdInline> Inlines) : MdInline;
public sealed record MdItalic(IReadOnlyList<MdInline> Inlines) : MdInline;
public sealed record MdStrike(IReadOnlyList<MdInline> Inlines) : MdInline;
public sealed record MdLink(string Url, IReadOnlyList<MdInline> Inlines) : MdInline;
public sealed record MdImage(string AttachmentId, string Alt) : MdInline;

public static partial class MessageMarkdown
{
    const int MaxDepth = 4; // grassetto dentro corsivo dentro link…: oltre si resta testo

    public static IReadOnlyList<MdBlock> Parse(string? text)
    {
        var lines = (text ?? "").ReplaceLineEndings("\n").Split('\n');
        var blocks = new List<MdBlock>();
        var paragraph = new List<string>();

        void FlushParagraph()
        {
            if (paragraph.Count == 0) return;
            blocks.Add(new MdParagraph(InlineLines(paragraph)));
            paragraph.Clear();
        }

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (Fence().Match(line) is { Success: true } fence)
            {
                FlushParagraph();
                var code = new List<string>();
                for (i++; i < lines.Length && !Fence().IsMatch(lines[i]); i++) code.Add(lines[i]);
                var lang = fence.Groups[1].Value.Trim();
                blocks.Add(new MdCodeBlock(string.Join("\n", code), lang.Length > 0 ? lang : null)); // senza chiusura: fino alla fine
                continue;
            }
            if (line.Trim().Length == 0) { FlushParagraph(); continue; }
            if (Heading().Match(line) is { Success: true } h)
            {
                FlushParagraph();
                blocks.Add(new MdHeading(h.Groups[1].Length, Inline(h.Groups[2].Value.Trim(), 0)));
                continue;
            }
            if (line.StartsWith('>'))
            {
                FlushParagraph();
                var quoted = new List<string>();
                for (; i < lines.Length && lines[i].StartsWith('>'); i++) quoted.Add(lines[i][1..].TrimStart());
                i--;
                blocks.Add(new MdQuote(InlineLines(quoted)));
                continue;
            }
            if (Bullet().IsMatch(line) || Numbered().IsMatch(line))
            {
                FlushParagraph();
                var ordered = Numbered().Match(line) is { Success: true } first;
                var start = ordered && int.TryParse(Numbered().Match(line).Groups[1].Value, out var s) ? s : 1;
                var items = new List<IReadOnlyList<MdInline>>();
                for (; i < lines.Length; i++)
                {
                    var m = ordered ? Numbered().Match(lines[i]) : Bullet().Match(lines[i]);
                    if (!m.Success) break;
                    items.Add(Inline(m.Groups[ordered ? 2 : 1].Value, 0));
                }
                i--;
                blocks.Add(new MdList(ordered, start, items));
                continue;
            }
            paragraph.Add(line);
        }
        FlushParagraph();
        return blocks;
    }

    // Testo semplice per anteprime e notifiche: segni tolti, immagini come "🖼 nome".
    public static string PlainText(string? text) =>
        string.Join(" ", Parse(text).Select(b => b switch
        {
            MdCodeBlock c => c.Code,
            MdList l => string.Join(" ", l.Items.Select(Plain)),
            MdParagraph p => Plain(p.Inlines),
            MdHeading hd => Plain(hd.Inlines),
            MdQuote q => Plain(q.Inlines),
            _ => "",
        }).Where(s => s.Length > 0));

    // Gli id degli allegati citati nel testo (per sapere quali immagini porta un messaggio).
    public static IEnumerable<string> AttachmentIds(string? text) => ImageRef().Matches(text ?? "").Select(m => m.Groups[2].Value);

    static string Plain(IReadOnlyList<MdInline> inlines)
    {
        var sb = new StringBuilder();
        foreach (var i in inlines)
            sb.Append(i switch
            {
                MdText t => t.Text, MdLineBreak => " ", MdCode c => c.Code, MdImage img => $"🖼 {img.Alt}",
                MdBold b => Plain(b.Inlines), MdItalic it => Plain(it.Inlines), MdStrike s => Plain(s.Inlines), MdLink l => Plain(l.Inlines),
                _ => "",
            });
        return sb.ToString().Trim();
    }

    static List<MdInline> InlineLines(IEnumerable<string> lines)
    {
        var result = new List<MdInline>();
        foreach (var line in lines)
        {
            if (result.Count > 0) result.Add(MdLineBreak.Instance);
            result.AddRange(Inline(line, 0));
        }
        return result;
    }

    static List<MdInline> Inline(string s, int depth)
    {
        var result = new List<MdInline>();
        var text = new StringBuilder();
        void Flush() { if (text.Length > 0) { result.Add(new MdText(text.ToString())); text.Clear(); } }
        void Add(MdInline inline) { Flush(); result.Add(inline); }

        for (var i = 0; i < s.Length;)
        {
            var c = s[i];
            if (depth < MaxDepth)
            {
                if (c == '`' && s.IndexOf('`', i + 1) is var end and > 0 && end > i + 1)
                {
                    Add(new MdCode(s[(i + 1)..end])); i = end + 1; continue;
                }
                if (c == '!' && ImageRef().Match(s, i) is { Success: true } img && img.Index == i)
                {
                    Add(new MdImage(img.Groups[2].Value, img.Groups[1].Value)); i += img.Length; continue;
                }
                if (c == '[' && LinkRef().Match(s, i) is { Success: true } link && link.Index == i)
                {
                    Add(new MdLink(link.Groups[2].Value, Inline(link.Groups[1].Value, depth + 1))); i += link.Length; continue;
                }
                if (c == 'h' && (i == 0 || !char.IsLetterOrDigit(s[i - 1])) && BareUrl().Match(s, i) is { Success: true } url && url.Index == i)
                {
                    var u = url.Value.TrimEnd('.', ',', ';', ':', '!', '?', ')', '\'', '"');
                    Add(new MdLink(u, [new MdText(u)])); i += u.Length; continue;
                }
                if (Delimited(s, i, "**") is { } bold) { Add(new MdBold(Inline(bold.Inner, depth + 1))); i = bold.Next; continue; }
                if (Delimited(s, i, "~~") is { } strike) { Add(new MdStrike(Inline(strike.Inner, depth + 1))); i = strike.Next; continue; }
                if (c == '*' && Delimited(s, i, "*") is { } it1) { Add(new MdItalic(Inline(it1.Inner, depth + 1))); i = it1.Next; continue; }
                // "_" solo a inizio parola: nomi_con_trattini_bassi restano testo
                if (c == '_' && (i == 0 || !char.IsLetterOrDigit(s[i - 1])) && Delimited(s, i, "_") is { } it2
                    && (it2.Next >= s.Length || !char.IsLetterOrDigit(s[it2.Next])))
                {
                    Add(new MdItalic(Inline(it2.Inner, depth + 1))); i = it2.Next; continue;
                }
            }
            text.Append(c);
            i++;
        }
        Flush();
        return result;
    }

    // marker…marker con contenuto non vuoto che non inizia né finisce con uno spazio (come in GitHub: "2 * 3 * 4" resta testo).
    static (string Inner, int Next)? Delimited(string s, int i, string marker)
    {
        if (string.CompareOrdinal(s, i, marker, 0, marker.Length) != 0) return null;
        var from = i + marker.Length;
        if (from >= s.Length || char.IsWhiteSpace(s[from])) return null;
        var end = s.IndexOf(marker, from + 1, StringComparison.Ordinal);
        if (marker == "*") while (end > 0 && end + 1 < s.Length && s[end + 1] == '*') end = s.IndexOf(marker, end + 2, StringComparison.Ordinal); // "**" non chiude "*"
        if (end < 0 || char.IsWhiteSpace(s[end - 1])) return null;
        return (s[from..end], end + marker.Length);
    }

    [GeneratedRegex(@"^```\s*([\w+#.-]*)\s*$")] private static partial Regex Fence();
    [GeneratedRegex(@"^(#{1,3})\s+(.+)$")] private static partial Regex Heading();
    [GeneratedRegex(@"^\s{0,3}[-*+]\s+(.*)$")] private static partial Regex Bullet();
    [GeneratedRegex(@"^\s{0,3}(\d{1,6})[.)]\s+(.*)$")] private static partial Regex Numbered();
    [GeneratedRegex(@"!\[([^\]\n]{0,200})\]\(attachment:([0-9a-f]{32})\)")] private static partial Regex ImageRef();
    // Solo http e https: niente javascript:, data:, file: e simili.
    [GeneratedRegex(@"\[([^\]\n]{1,500})\]\((https?://[^\s()<>]{1,2000})\)", RegexOptions.IgnoreCase)] private static partial Regex LinkRef();
    [GeneratedRegex(@"https?://[^\s<>]{1,2000}", RegexOptions.IgnoreCase)] private static partial Regex BareUrl();
}
