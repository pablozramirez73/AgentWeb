using System.Diagnostics;
using System.Text;
using AgentWeb.Shared.Workspace;

namespace AgentWeb.Tests;

// Incremental Markdown parser: exact equivalence with MessageMarkdown.Parse across streaming chunks,
// edge cases (unclosed/newly-closed fences, CRLF splits, resets, non-prefix edits), and linear scaling.
public sealed class MessageMarkdownIncrementalTests
{
    static readonly string RichDocument =
        "# Titolo principale\n" +
        "Primo paragrafo con **grassetto**, *corsivo*, _altro_, ~~barrato~~ e `codice inline`.\n" +
        "Seconda riga dello stesso paragrafo con https://esempio.it/docs e [link](https://esempio.it/a).\n" +
        "\n" +
        "```csharp\n" +
        "var x = \"**non formattato**\";\n" +
        "Console.WriteLine(x);\n" +
        "```\n" +
        "\n" +
        "> Citazione su prima riga\n" +
        "> e **seconda** riga\n" +
        "\n" +
        "- primo punto\n" +
        "- secondo *punto*\n" +
        "3. numerato tre\n" +
        "4. numerato **quattro**\n" +
        "\n" +
        "## Sottotitolo\n" +
        "Paragrafo finale con allegato ![img.png](attachment:" + new string('a', 32) + ")";

    static void AssertBlocksEqual(IReadOnlyList<MdBlock> expected, IReadOnlyList<MdBlock> actual)
    {
        Assert.Equal(expected.Count, actual.Count);
        for (var i = 0; i < expected.Count; i++)
        {
            Assert.Equal(expected[i].GetType(), actual[i].GetType());
            switch (expected[i])
            {
                case MdParagraph ep:
                    AssertInlinesEqual(ep.Inlines, ((MdParagraph)actual[i]).Inlines);
                    break;
                case MdHeading eh:
                    var ah = (MdHeading)actual[i];
                    Assert.Equal(eh.Level, ah.Level);
                    AssertInlinesEqual(eh.Inlines, ah.Inlines);
                    break;
                case MdCodeBlock ec:
                    var ac = (MdCodeBlock)actual[i];
                    Assert.Equal(ec.Code, ac.Code);
                    Assert.Equal(ec.Language, ac.Language);
                    break;
                case MdQuote eq:
                    AssertInlinesEqual(eq.Inlines, ((MdQuote)actual[i]).Inlines);
                    break;
                case MdList el:
                    var al = (MdList)actual[i];
                    Assert.Equal(el.Ordered, al.Ordered);
                    Assert.Equal(el.Start, al.Start);
                    Assert.Equal(el.Items.Count, al.Items.Count);
                    for (var j = 0; j < el.Items.Count; j++)
                        AssertInlinesEqual(el.Items[j], al.Items[j]);
                    break;
                default:
                    Assert.Fail($"Unexpected block type {expected[i].GetType()}");
                    break;
            }
        }
    }

    static void AssertInlinesEqual(IReadOnlyList<MdInline> expected, IReadOnlyList<MdInline> actual)
    {
        Assert.Equal(expected.Count, actual.Count);
        for (var i = 0; i < expected.Count; i++)
        {
            Assert.Equal(expected[i].GetType(), actual[i].GetType());
            switch (expected[i])
            {
                case MdText et:
                    Assert.Equal(et.Text, ((MdText)actual[i]).Text);
                    break;
                case MdLineBreak:
                    break;
                case MdCode ec:
                    Assert.Equal(ec.Code, ((MdCode)actual[i]).Code);
                    break;
                case MdBold eb:
                    AssertInlinesEqual(eb.Inlines, ((MdBold)actual[i]).Inlines);
                    break;
                case MdItalic ei:
                    AssertInlinesEqual(ei.Inlines, ((MdItalic)actual[i]).Inlines);
                    break;
                case MdStrike es:
                    AssertInlinesEqual(es.Inlines, ((MdStrike)actual[i]).Inlines);
                    break;
                case MdLink el:
                    var al = (MdLink)actual[i];
                    Assert.Equal(el.Url, al.Url);
                    AssertInlinesEqual(el.Inlines, al.Inlines);
                    break;
                case MdImage eimg:
                    var aimg = (MdImage)actual[i];
                    Assert.Equal(eimg.AttachmentId, aimg.AttachmentId);
                    Assert.Equal(eimg.Alt, aimg.Alt);
                    break;
                default:
                    Assert.Fail($"Unexpected inline type {expected[i].GetType()}");
                    break;
            }
        }
    }

    [Fact]
    public void IncrementalParser_MatchesFullParse_CharacterByCharacter()
    {
        var parser = new MessageMarkdown.IncrementalParser();
        for (var len = 0; len <= RichDocument.Length; len++)
        {
            var prefix = RichDocument[..len];
            AssertBlocksEqual(MessageMarkdown.Parse(prefix), parser.Parse(prefix));
        }
    }

    [Theory]
    [InlineData(3)]
    [InlineData(7)]
    [InlineData(19)]
    [InlineData(41)]
    public void IncrementalParser_MatchesFullParse_AcrossVariableChunks_IncludingCrLf(int chunkSize)
    {
        var crlfDoc = RichDocument.Replace("\n", "\r\n");
        var parser = new MessageMarkdown.IncrementalParser();
        for (var len = chunkSize; len < crlfDoc.Length; len += chunkSize)
        {
            var prefix = crlfDoc[..len];
            AssertBlocksEqual(MessageMarkdown.Parse(prefix), parser.Parse(prefix));
        }
        AssertBlocksEqual(MessageMarkdown.Parse(crlfDoc), parser.Parse(crlfDoc));
    }

    // Parse divide le righe con ReplaceLineEndings: valgono anche form feed, NEL e i separatori Unicode di riga e paragrafo.
    [Theory]
    [InlineData('\f')]
    [InlineData('\u0085')]
    [InlineData('\u2028')]
    [InlineData('\u2029')]
    public void IncrementalParser_MatchesFullParse_WithOtherLineEndings(char newline)
    {
        var text = RichDocument.Replace('\n', newline);
        var parser = new MessageMarkdown.IncrementalParser();
        for (var i = 1; i <= text.Length; i++) AssertBlocksEqual(MessageMarkdown.Parse(text[..i]), parser.Parse(text[..i]));
    }

    [Fact]
    public void IncrementalParser_HandlesUnclosedAndFalseClosingCodeFences()
    {
        var parser = new MessageMarkdown.IncrementalParser();
        string[] steps =
        [
            "```js\nconst a = 1;\n```",
            "```js\nconst a = 1;\n``` not-a-closing-fence",
            "```js\nconst a = 1;\n``` not-a-closing-fence\n```",
            "```js\nconst a = 1;\n``` not-a-closing-fence\n```\nAfter code",
        ];

        foreach (var step in steps)
            AssertBlocksEqual(MessageMarkdown.Parse(step), parser.Parse(step));
    }

    [Fact]
    public void IncrementalParser_FallsBackOnResetAndNonPrefixEdits_AndCachesUnchangedInput()
    {
        var parser = new MessageMarkdown.IncrementalParser();
        var first = parser.Parse("First paragraph\n\nSecond paragraph");
        var same = parser.Parse("First paragraph\n\nSecond paragraph");
        Assert.Same(first, same);

        // Reset to shorter text
        var reset = parser.Parse("Short");
        AssertBlocksEqual(MessageMarkdown.Parse("Short"), reset);

        // Non-prefix edit of same/longer length
        var edited = parser.Parse("# Heading instead\n\nNew body");
        AssertBlocksEqual(MessageMarkdown.Parse("# Heading instead\n\nNew body"), edited);
    }

    [Fact]
    public void IncrementalParser_ScalesLinearlyInsteadOfQuadratically()
    {
        static List<string> BuildStream(int paragraphs)
        {
            var sb = new StringBuilder();
            var chunks = new List<string>(paragraphs * 2);
            for (var i = 0; i < paragraphs; i++)
            {
                sb.Append("Paragraph ").Append(i).Append(" with **bold** and `code` and https://example.com/").Append(i).Append('\n');
                chunks.Add(sb.ToString());
                sb.Append("Second line of paragraph ").Append(i).Append(" with *italic* text.\n\n");
                chunks.Add(sb.ToString());
            }
            return chunks;
        }

        // Warm up JIT
        var warmup = BuildStream(20);
        var warmParser = new MessageMarkdown.IncrementalParser();
        foreach (var s in warmup)
        {
            MessageMarkdown.Parse(s);
            warmParser.Parse(s);
        }

        static TimeSpan MeasureIncremental(List<string> chunks)
        {
            var p = new MessageMarkdown.IncrementalParser();
            var sw = Stopwatch.StartNew();
            IReadOnlyList<MdBlock>? last = null;
            foreach (var c in chunks) last = p.Parse(c);
            sw.Stop();
            Assert.NotNull(last);
            return sw.Elapsed;
        }

        static TimeSpan MeasureFull(List<string> chunks)
        {
            var sw = Stopwatch.StartNew();
            IReadOnlyList<MdBlock>? last = null;
            foreach (var c in chunks) last = MessageMarkdown.Parse(c);
            sw.Stop();
            Assert.NotNull(last);
            return sw.Elapsed;
        }

        var small = BuildStream(100);
        var large = BuildStream(400); // 4x length -> O(N) is ~4x, O(N^2) is ~16x

        // Minimum of several runs: a GC or scheduler pause only ever adds time.
        static TimeSpan Best(Func<TimeSpan> measure) => Enumerable.Range(0, 7).Min(_ => measure());
        var incSmall = Best(() => MeasureIncremental(small));
        var incLarge = Best(() => MeasureIncremental(large));
        var fullLarge = Best(() => MeasureFull(large));

        // Incremental parsing on 400 paragraphs (800 chunks) must be dramatically faster than full O(N^2) re-parsing
        Assert.True(incLarge < fullLarge / 4,
            $"Expected incremental parsing ({incLarge.TotalMilliseconds:F2} ms) to be >4x faster than full parsing ({fullLarge.TotalMilliseconds:F2} ms)");

        // And scaling from 100 -> 400 paragraphs (4x size) should stay well below quadratic (16x)
        var ratio = incLarge.TotalMilliseconds / Math.Max(incSmall.TotalMilliseconds, 0.01);
        Assert.True(ratio < 10.0,
            $"Expected near-linear scaling (ratio < 10 for 4x size), got {ratio:F2}x ({incSmall.TotalMilliseconds:F2} ms -> {incLarge.TotalMilliseconds:F2} ms)");
    }
}
