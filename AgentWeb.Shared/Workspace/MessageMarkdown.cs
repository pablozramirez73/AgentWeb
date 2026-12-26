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

    // Parser incrementale per testo in streaming che cresce in coda: i blocchi top-level già chiusi restano in cache,
    // e a ogni chunk si riparsa solo la coda attiva. Su reset o modifiche non-prefisso riparte da zero.
    public sealed class IncrementalParser
    {
        readonly List<MdBlock> stableBlocks = [];
        int stableOffset;
        string? lastText;
        IReadOnlyList<MdBlock> currentBlocks = [];

        public IReadOnlyList<MdBlock> Update(string? text)
        {
            var normalizedInput = text ?? "";
            if (lastText is not null && string.Equals(normalizedInput, lastText, StringComparison.Ordinal))
                return currentBlocks;

            if (normalizedInput.Length == 0)
            {
                stableBlocks.Clear();
                stableOffset = 0;
                lastText = "";
                currentBlocks = [];
                return currentBlocks;
            }

            if (lastText is null || normalizedInput.Length < lastText.Length || !normalizedInput.StartsWith(lastText, StringComparison.Ordinal))
            {
                stableBlocks.Clear();
                stableOffset = 0;
            }

            lastText = normalizedInput;
            var lines = SplitLinesWithOffsets(normalizedInput, stableOffset);
            var activeBlocks = new List<MdBlock>();
            var paragraph = new List<string>();
            var paragraphStartOffset = -1;
            var committed = true; // finché tutti i blocchi finora emessi sono stabili, possiamo avanzare stableOffset

            void EmitBlock(MdBlock block, bool isStable, int nextStableOffset)
            {
                if (committed && isStable)
                {
                    stableBlocks.Add(block);
                    stableOffset = nextStableOffset;
                }
                else
                {
                    committed = false;
                    activeBlocks.Add(block);
                }
            }

            void FlushParagraph(bool breakerTerminated, int nextStableOffset)
            {
                if (paragraph.Count == 0) return;
                EmitBlock(new MdParagraph(InlineLines(paragraph)), breakerTerminated, nextStableOffset);
                paragraph.Clear();
                paragraphStartOffset = -1;
            }

            for (var i = 0; i < lines.Count; i++)
            {
                var line = lines[i];
                if (Fence().Match(line.Text) is { Success: true } fence)
                {
                    FlushParagraph(line.Terminated, line.Start);
                    var code = new List<string>();
                    var closed = false;
                    var closeTerminated = false;
                    var nextAfterClose = line.NextLineStart;
                    for (i++; i < lines.Count; i++)
                    {
                        if (Fence().IsMatch(lines[i].Text))
                        {
                            closed = true;
                            closeTerminated = lines[i].Terminated;
                            nextAfterClose = lines[i].NextLineStart;
                            break;
                        }
                        code.Add(lines[i].Text);
                    }
                    var lang = fence.Groups[1].Value.Trim();
                    EmitBlock(
                        new MdCodeBlock(string.Join("\n", code), lang.Length > 0 ? lang : null),
                        closed && closeTerminated,
                        nextAfterClose);
                    continue;
                }
                if (line.Text.Trim().Length == 0)
                {
                    FlushParagraph(line.Terminated, line.NextLineStart);
                    if (committed && line.Terminated) stableOffset = line.NextLineStart;
                    continue;
                }
                if (Heading().Match(line.Text) is { Success: true } h)
                {
                    FlushParagraph(line.Terminated, line.Start);
                    EmitBlock(
                        new MdHeading(h.Groups[1].Length, Inline(h.Groups[2].Value.Trim(), 0)),
                        line.Terminated,
                        line.NextLineStart);
                    continue;
                }
                if (line.Text.StartsWith('>'))
                {
                    FlushParagraph(line.Terminated, line.Start);
                    var quoted = new List<string>();
                    for (; i < lines.Count && lines[i].Text.StartsWith('>'); i++)
                        quoted.Add(lines[i].Text[1..].TrimStart());
                    var hasBreaker = i < lines.Count;
                    var breakerTerminated = hasBreaker && lines[i].Terminated;
                    var nextOffset = hasBreaker ? lines[i].Start : normalizedInput.Length;
                    i--;
                    EmitBlock(new MdQuote(InlineLines(quoted)), breakerTerminated, nextOffset);
                    continue;
                }
                if (Bullet().IsMatch(line.Text) || Numbered().IsMatch(line.Text))
                {
                    FlushParagraph(line.Terminated, line.Start);
                    var ordered = Numbered().Match(line.Text) is { Success: true };
                    var start = ordered && int.TryParse(Numbered().Match(line.Text).Groups[1].Value, out var s) ? s : 1;
                    var items = new List<IReadOnlyList<MdInline>>();
                    for (; i < lines.Count; i++)
                    {
                        var m = ordered ? Numbered().Match(lines[i].Text) : Bullet().Match(lines[i].Text);
                        if (!m.Success) break;
                        items.Add(Inline(m.Groups[ordered ? 2 : 1].Value, 0));
                    }
                    var hasBreaker = i < lines.Count;
                    var breakerTerminated = hasBreaker && lines[i].Terminated;
                    var nextOffset = hasBreaker ? lines[i].Start : normalizedInput.Length;
                    i--;
                    EmitBlock(new MdList(ordered, start, items), breakerTerminated, nextOffset);
                    continue;
                }
                if (paragraph.Count == 0) paragraphStartOffset = line.Start;
                paragraph.Add(line.Text);
            }

            FlushParagraph(breakerTerminated: false, nextStableOffset: paragraphStartOffset >= 0 ? paragraphStartOffset : stableOffset);

            currentBlocks = activeBlocks.Count == 0
                ? (stableBlocks.Count == 0 ? [] : new CombinedBlockList(stableBlocks, stableBlocks.Count, []))
                : (stableBlocks.Count == 0 ? activeBlocks : new CombinedBlockList(stableBlocks, stableBlocks.Count, activeBlocks));
            return currentBlocks;
        }

        readonly record struct LineSlice(string Text, int Start, int NextLineStart, bool Terminated);

        // Divide text[startOffset..] esattamente come ReplaceLineEndings("\n").Split('\n'), tracciando gli offset grezzi.
        // Un '\r' all'ultimo carattere non è considerato terminato perché il chunk successivo potrebbe iniziare con '\n'.
        static List<LineSlice> SplitLinesWithOffsets(string text, int startOffset)
        {
            var result = new List<LineSlice>();
            var lineStart = startOffset;
            var i = startOffset;
            while (i < text.Length)
            {
                var c = text[i];
                if (c == '\r')
                {
                    if (i + 1 < text.Length && text[i + 1] == '\n')
                    {
                        result.Add(new LineSlice(text[lineStart..i], lineStart, i + 2, Terminated: true));
                        i += 2;
                        lineStart = i;
                    }
                    else
                    {
                        // '\r' seguito da un altro carattere (non '\n') è un fine riga definitivo; a fine stringa resta aperto.
                        var terminated = i + 1 < text.Length;
                        result.Add(new LineSlice(text[lineStart..i], lineStart, i + 1, Terminated: terminated));
                        i++;
                        lineStart = i;
                    }
                }
                else if (c is '\n' or '\u0085' or '\u2028' or '\u2029')
                {
                    result.Add(new LineSlice(text[lineStart..i], lineStart, i + 1, Terminated: true));
                    i++;
                    lineStart = i;
                }
                else
                {
                    i++;
                }
            }
            result.Add(new LineSlice(text[lineStart..], lineStart, text.Length, Terminated: false));
            return result;
        }

        sealed class CombinedBlockList(List<MdBlock> stable, int stableCount, List<MdBlock> active) : IReadOnlyList<MdBlock>
        {
            public int Count => stableCount + active.Count;
            public MdBlock this[int index] => index < stableCount ? stable[index] : active[index - stableCount];

            public IEnumerator<MdBlock> GetEnumerator()
            {
                for (var i = 0; i < stableCount; i++) yield return stable[i];
                for (var i = 0; i < active.Count; i++) yield return active[i];
            }

            System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
        }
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
