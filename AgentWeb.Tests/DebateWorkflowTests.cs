using System.Runtime.CompilerServices;
using AgentWeb.Shared;
using AgentWeb.Web;
using Microsoft.Extensions.AI;

namespace AgentWeb.Tests;

// Il dibattito come group chat dei Workflow MAF: turni a rotazione, trascrizione condivisa, un blocco per intervento.
public sealed class DebateWorkflowTests
{
    [Fact]
    public async Task Participants_SpeakInTurn_AndEachSeesTheWholeDiscussion()
    {
        var a = new ScriptedLlm("A");
        var b = new ScriptedLlm("B");
        var updates = await DebateWorkflow.RunAsync([new("Alfa", "Sei Alfa.", a), new("Beta", "Sei Beta.", b)],
            [new(ChatRole.User, "tema del giorno")], rounds: 2).ToListAsync();

        // Quattro interventi in ordine Alfa, Beta, Alfa, Beta, ognuno chiuso da FinishReason.Stop col suo MessageId.
        var blocks = Blocks(updates);
        Assert.Equal(["Alfa:A1", "Beta:B1", "Alfa:A2", "Beta:B2"], blocks.Select(x => $"{x.Author}:{x.Text}"));
        Assert.Equal(4, blocks.Select(x => x.MessageId).Distinct().Count());

        // Ogni agente riceve il suo system prompt e la discussione completa, in ordine.
        Assert.All(a.Systems, s => Assert.Equal("Sei Alfa.", s));
        Assert.All(b.Systems, s => Assert.Equal("Sei Beta.", s));
        var user = Lang.T("field.user");
        Assert.Equal(Lang.T("debate.prompt", $"[{user}]: tema del giorno\n", "Alfa"), a.Requests[0].ReplaceLineEndings("\n"));
        Assert.Equal(Lang.T("debate.prompt", $"[{user}]: tema del giorno\n[Alfa]: A1\n", "Beta"), b.Requests[0].ReplaceLineEndings("\n"));
        Assert.Equal(Lang.T("debate.prompt", $"[{user}]: tema del giorno\n[Alfa]: A1\n[Beta]: B1\n", "Alfa"), a.Requests[1].ReplaceLineEndings("\n"));
        Assert.Equal(Lang.T("debate.prompt", $"[{user}]: tema del giorno\n[Alfa]: A1\n[Beta]: B1\n[Alfa]: A2\n", "Beta"), b.Requests[1].ReplaceLineEndings("\n"));
    }

    [Fact]
    public async Task Rounds_LimitTheNumberOfTurns()
    {
        var a = new ScriptedLlm("A");
        var b = new ScriptedLlm("B");
        var updates = await DebateWorkflow.RunAsync([a.As("Alfa"), b.As("Beta")], [new(ChatRole.User, "x")], rounds: 3).ToListAsync();
        Assert.Equal(["A1", "B1", "A2", "B2", "A3", "B3"], Blocks(updates).Select(x => x.Text));
    }

    // Il GroupChatHost di MAF chiude se tocca di nuovo a chi ha appena parlato (non ha nulla di nuovo a cui rispondere):
    // con un solo agente il dibattito è un intervento solo, qualunque sia rounds.
    [Fact]
    public async Task SingleParticipant_SpeaksOnce()
    {
        var a = new ScriptedLlm("A");
        var updates = await DebateWorkflow.RunAsync([a.As("Solo")], [new(ChatRole.User, "x")], rounds: 3).ToListAsync();
        Assert.Equal(["A1"], Blocks(updates).Select(x => x.Text));
    }

    [Fact]
    public async Task Reasoning_NeverLeavesTheServer()
    {
        var a = new ScriptedLlm("A", reasoning: "PENSIERO SEGRETO");
        var updates = await DebateWorkflow.RunAsync([new("Alfa", null, a)], [new(ChatRole.User, "x")], rounds: 1).ToListAsync();
        Assert.DoesNotContain(updates.SelectMany(u => u.Contents), c => c is TextReasoningContent);
        Assert.Equal("A1", Assert.Single(Blocks(updates)).Text);
    }

    [Fact]
    public async Task RemoteParticipant_GetsTheTranscript_AndItsErrorBecomesText()
    {
        var requests = new List<string>();
        var a = new ScriptedLlm("A");
        DebateParticipant remote = new("Remoto", null, null, (request, _) =>
        {
            requests.Add(request);
            return requests.Count == 1 ? Task.FromResult("R1") : throw new HttpRequestException("giù");
        });
        var updates = await DebateWorkflow.RunAsync([a.As("Alfa"), remote], [new(ChatRole.User, "x")], rounds: 2).ToListAsync();

        Assert.Equal(["Alfa:A1", "Remoto:R1", "Alfa:A2", $"Remoto:{Lang.T("debate.a2aError", "giù")}"],
            Blocks(updates).Select(x => $"{x.Author}:{x.Text}"));
        Assert.Contains("[Alfa]: A1", requests[0]);
        Assert.Contains("[Remoto]: R1", requests[1]);
    }

    [Fact]
    public async Task NoParticipants_NoOutput() =>
        Assert.Empty(await DebateWorkflow.RunAsync([], [new(ChatRole.User, "x")], rounds: 2).ToListAsync());

    [Fact]
    public async Task LlmFailure_IsNotSwallowed()
    {
        var a = new ScriptedLlm("A", fail: true);
        await Assert.ThrowsAnyAsync<Exception>(async () =>
            await DebateWorkflow.RunAsync([new("Alfa", null, a)], [new(ChatRole.User, "x")], rounds: 1).ToListAsync());
    }

    record Block(string Author, string MessageId, string Text);

    // Raggruppa gli aggiornamenti per MessageId; ogni blocco deve chiudersi con FinishReason.Stop dello stesso autore.
    static List<Block> Blocks(List<ChatResponseUpdate> updates)
    {
        var result = new List<Block>();
        var text = new System.Text.StringBuilder();
        string? open = null;
        foreach (var u in updates)
        {
            Assert.NotNull(u.MessageId);
            Assert.False(string.IsNullOrEmpty(u.AuthorName));
            open ??= u.MessageId;
            Assert.Equal(open, u.MessageId); // nessun intervento si mescola con un altro
            text.Append(u.Text);
            if (u.FinishReason == ChatFinishReason.Stop)
            {
                result.Add(new(u.AuthorName!, u.MessageId!, text.ToString()));
                text.Clear();
                open = null;
            }
        }
        Assert.Null(open); // l'ultimo intervento è chiuso
        return result;
    }

    // LLM finto: risponde "<prefisso><n>" in due chunk e registra system prompt e richiesta di ogni turno.
    sealed class ScriptedLlm(string prefix, string? reasoning = null, bool fail = false) : IChatClient
    {
        public List<string> Requests { get; } = [];
        public List<string?> Systems { get; } = [];

        public DebateParticipant As(string name) => new(name, null, this);

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var list = messages.ToList();
            Systems.Add(list.FirstOrDefault(m => m.Role == ChatRole.System)?.Text);
            Requests.Add(list.Last(m => m.Role == ChatRole.User).Text);
            await Task.Yield();
            if (fail) throw new InvalidOperationException("LLM giù");
            if (reasoning is not null) yield return new ChatResponseUpdate(ChatRole.Assistant, [new TextReasoningContent(reasoning)]);
            var reply = $"{prefix}{Requests.Count}";
            yield return new ChatResponseUpdate(ChatRole.Assistant, reply[..1]);
            yield return new ChatResponseUpdate(null, reply[1..]);
        }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            GetStreamingResponseAsync(messages, options, cancellationToken).ToChatResponseAsync(cancellationToken);

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
