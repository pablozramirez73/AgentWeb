using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;

namespace AgentWeb.Web;

// Il ragionamento dei modelli che "pensano" non deve finire nelle risposte degli agenti.
// Quando il provider lo separa (Ollama "thinking", Anthropic thinking, OpenAI reasoning) arriva come TextReasoningContent
// e ChatResponse.Text lo esclude già. Ma molti modelli/server lo mettono DENTRO il testo:
//   - <think>…</think> (deepseek-r1, qwen3, … su Ollama senza "think", vLLM, LM Studio, llama.cpp), anche <thinking>/<reasoning>/<thought>;
//   - solo "…</think>" quando il template del modello apre già il tag nel prompt;
//   - "Thinking...\n…\n...done thinking." (`ollama run` usato come runtime del daemon);
//   - canali harmony di gpt-oss ("<|channel|>analysis<|message|>…<|channel|>final<|message|>…") da server che non li interpretano.
public static partial class ReasoningFilter
{
    internal static readonly string[] Tags = ["think", "thinking", "reasoning", "thought"];

    [GeneratedRegex(@"<(think|thinking|reasoning|thought)(\s[^>]*)?>.*?</\1\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex Block();

    // Un blocco aperto e mai chiuso (risposta troncata): è tutto ragionamento fino alla fine.
    [GeneratedRegex(@"<(think|thinking|reasoning|thought)(\s[^>]*)?>.*\z", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex Unclosed();

    // Chiusura senza apertura: il ragionamento è tutto ciò che la precede.
    [GeneratedRegex(@"\A.*</(think|thinking|reasoning|thought)\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex OrphanClose();

    [GeneratedRegex(@"\A\s*Thinking\.\.\.\r?\n.*?\.\.\.done thinking\.", RegexOptions.Singleline)]
    private static partial Regex OllamaCli();

    [GeneratedRegex(@"<\|channel\|>\s*final\s*<\|message\|>(.*?)(?:<\|(?:end|return|call)\|>|\z)", RegexOptions.Singleline)]
    private static partial Regex HarmonyFinal();

    [GeneratedRegex(@"\n{3,}")]
    private static partial Regex ExtraBlankLines();

    public static string Strip(string? text)
    {
        if (string.IsNullOrEmpty(text)) return text ?? "";
        var s = text;
        if (s.Contains("<|channel|>", StringComparison.Ordinal))
        {
            var finals = HarmonyFinal().Matches(s);
            if (finals.Count > 0) s = string.Concat(finals.Select(m => m.Groups[1].Value));
        }
        s = OllamaCli().Replace(s, "");
        if (s.IndexOf('<') < 0) return s == text ? text : s.Trim();
        s = Block().Replace(s, "");
        s = OrphanClose().Replace(s, "");
        s = Unclosed().Replace(s, "");
        return s == text ? text : ExtraBlankLines().Replace(s, "\n\n").Trim();
    }
}

// Stesso filtro sullo streaming, a pezzi: i tag possono arrivare spezzati tra due chunk, quindi si trattiene
// la coda che potrebbe essere l'inizio di un tag. Un blocco non chiuso a fine stream viene scartato.
// Limite: "…</think>" senza apertura in streaming non si riconosce (il testo prima è già uscito); lo gestisce Strip sulle risposte intere.
public sealed class ReasoningStreamFilter
{
    readonly StringBuilder pending = new();
    string? closing; // il tag di chiusura atteso, se siamo dentro un blocco di ragionamento

    public string Push(string chunk)
    {
        pending.Append(chunk);
        var output = new StringBuilder();
        while (pending.Length > 0)
        {
            var s = pending.ToString();
            if (closing is not null)
            {
                var end = s.IndexOf(closing, StringComparison.OrdinalIgnoreCase);
                if (end < 0) { Keep(s, PartialSuffix(s, [closing])); break; }
                pending.Remove(0, end + closing.Length);
                closing = null;
                continue;
            }
            var (at, open, tag) = FirstOpen(s);
            if (at < 0) { var hold = PartialSuffix(s, ReasoningFilter.Tags.Select(t => "<" + t).ToArray()); output.Append(s, 0, s.Length - hold); Keep(s, hold); break; }
            var gt = s.IndexOf('>', at + open);
            if (gt < 0) { output.Append(s, 0, at); Keep(s, s.Length - at); break; } // attributi del tag non ancora arrivati
            output.Append(s, 0, at);
            pending.Remove(0, gt + 1);
            closing = $"</{tag}>";
        }
        return output.ToString();
    }

    // Fine stream: la coda trattenuta esce solo se non è ragionamento.
    public string Flush()
    {
        var rest = closing is null ? pending.ToString() : "";
        pending.Clear();
        closing = null;
        return rest;
    }

    void Keep(string s, int tail)
    {
        pending.Clear();
        if (tail > 0) pending.Append(s, s.Length - tail, tail);
    }

    static (int At, int Length, string Tag) FirstOpen(string s)
    {
        var best = (-1, 0, "");
        foreach (var tag in ReasoningFilter.Tags)
        {
            var open = "<" + tag;
            for (var i = s.IndexOf(open, StringComparison.OrdinalIgnoreCase); i >= 0; i = s.IndexOf(open, i + 1, StringComparison.OrdinalIgnoreCase))
            {
                // "<think>" o "<think attr…>", non "<thinker>"; un "<think" a fine buffer resta in attesa.
                var after = i + open.Length;
                if (after < s.Length && s[after] is not ('>' or ' ' or '\t' or '\r' or '\n')) continue;
                if (best.Item1 < 0 || i < best.Item1 || (i == best.Item1 && open.Length > best.Item2)) best = (i, open.Length, tag);
                break;
            }
        }
        return best;
    }

    // Quanti caratteri finali di s sono l'inizio di uno dei marcatori (da trattenere per il prossimo chunk).
    static int PartialSuffix(string s, string[] markers)
    {
        var lt = s.LastIndexOf('<');
        if (lt < 0) return 0;
        var tail = s[lt..];
        return markers.Any(m => m.StartsWith(tail, StringComparison.OrdinalIgnoreCase)) ? tail.Length : 0;
    }
}

// Applica il filtro a ogni chiamata al modello, sotto UseFunctionInvocation: così anche i turni intermedi con strumenti
// (e la storia rimandata al modello) restano senza ragionamento, per tutti i provider.
public sealed class ReasoningFilterChatClient(IChatClient inner) : DelegatingChatClient(inner)
{
    public override async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var response = await base.GetResponseAsync(messages, options, cancellationToken);
        foreach (var m in response.Messages) Clean(m);
        return response;
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var filter = new ReasoningStreamFilter();
        ChatResponseUpdate? last = null;
        await foreach (var u in base.GetStreamingResponseAsync(messages, options, cancellationToken))
        {
            last = u;
            for (var i = u.Contents.Count - 1; i >= 0; i--)
            {
                if (u.Contents[i] is not TextContent t) continue;
                t.Text = filter.Push(t.Text);
                if (t.Text.Length == 0) u.Contents.RemoveAt(i);
            }
            yield return u;
        }
        if (filter.Flush() is { Length: > 0 } rest)
            yield return new ChatResponseUpdate(ChatRole.Assistant, rest) { MessageId = last?.MessageId, ResponseId = last?.ResponseId, ModelId = last?.ModelId };
    }

    // Il testo di un messaggio può essere in più TextContent: si filtra l'insieme, che diventa un solo TextContent.
    static void Clean(ChatMessage m)
    {
        var texts = m.Contents.OfType<TextContent>().ToList();
        if (texts.Count == 0) return;
        var joined = string.Concat(texts.Select(t => t.Text));
        var clean = ReasoningFilter.Strip(joined);
        if (ReferenceEquals(clean, joined) || clean == joined) return;
        var at = m.Contents.IndexOf(texts[0]);
        foreach (var t in texts) m.Contents.Remove(t);
        if (clean.Length > 0) m.Contents.Insert(at, new TextContent(clean));
    }
}
