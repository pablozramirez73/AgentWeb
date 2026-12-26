using System.Runtime.CompilerServices;
using System.Text.Json;
using AGUI.Abstractions;
using AgentWeb.Shared;
using AgentWeb.Shared.Debate;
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

    // Ogni update porta l'indice del partecipante: DebateStateTracker lo usa al posto del nome.
    [Fact]
    public async Task Updates_CarryTheParticipantIndex()
    {
        var updates = await DebateWorkflow.RunAsync([new ScriptedLlm("A").As("Alfa"), new ScriptedLlm("B").As("Beta")],
            [new(ChatRole.User, "x")], rounds: 1).ToListAsync();
        Assert.All(updates, u => Assert.True(u.AdditionalProperties?.ContainsKey(DebateWorkflow.ParticipantKey)));
        string TextOf(int index) => string.Concat(updates.Where(u => (int)u.AdditionalProperties![DebateWorkflow.ParticipantKey]! == index).Select(u => u.Text));
        Assert.Equal(("A1", "B1"), (TextOf(0), TextOf(1)));
    }

    // L'indice va su una copia: l'host di MAF sta ancora leggendo gli update originali per comporre la risposta del partecipante,
    // e scriverci dentro interrompeva ogni tanto il dibattito ("Collection was modified").
    [Fact]
    public async Task ParticipantIndex_IsNotWrittenOnTheProvidersUpdates()
    {
        var a = new ScriptedLlm("A", properties: true);
        var updates = await DebateWorkflow.RunAsync([a.As("Alfa")], [new(ChatRole.User, "x")], rounds: 1).ToListAsync();

        Assert.Equal(2, a.Sent.Count);
        Assert.All(a.Sent, u => Assert.DoesNotContain(DebateWorkflow.ParticipantKey, u.AdditionalProperties!.Keys));
        // Chi consuma il dibattito vede sia le proprietà del provider sia l'indice.
        Assert.All(updates.Where(u => u.Text.Length > 0), u => Assert.Equal((0, "x"),
            ((int)u.AdditionalProperties![DebateWorkflow.ParticipantKey]!, (string)u.AdditionalProperties["provider"]!)));
    }

    // Stato condiviso AG-UI: lo snapshot iniziale più le patch, applicate come fa il client, danno lo stato finale del server.
    [Fact]
    public async Task StateTracker_SnapshotPlusDeltas_RebuildTheServerState()
    {
        var tracker = new DebateStateTracker([("Alfa", DebateSpeakerKind.Llm), ("Beta", DebateSpeakerKind.A2A)], rounds: 2);
        var client = new DebateState();
        Assert.True(DebateStateReducer.TryReduce(new StateSnapshotEvent { Snapshot = tracker.Snapshot().Snapshot }, client, out client));
        Assert.Equal(DebateStatus.Running, client.Status);
        Assert.Equal(4, client.TotalTurns);
        Assert.Equal(["Alfa", "Beta"], client.Participants.Select(p => p.Name));

        var speakers = new List<string?>();
        var deltas = 0;
        void Apply(StateDeltaContent? d)
        {
            if (d is null) return;
            deltas++;
            Assert.True(DebateStateReducer.TryReduce(new StateDeltaEvent { Delta = d.Patch }, client, out client));
        }
        await foreach (var u in DebateWorkflow.RunAsync([new ScriptedLlm("A").As("Alfa"), new ScriptedLlm("B").As("Beta")], [new(ChatRole.User, "x")], rounds: 2))
        {
            Apply(tracker.BeforeUpdate(u));
            if (u.Text.Length > 0)
            {
                // Mentre arriva il testo di un intervento, lo stato dice chi sta parlando.
                Assert.Equal(u.AuthorName, client.Speaker);
                Assert.Equal(DebateSpeakerStatus.Speaking, client.Participants.Single(p => p.Name == u.AuthorName).Status);
                speakers.Add(client.Speaker);
            }
            Apply(tracker.AfterUpdate(u));
        }
        var (final, summary) = tracker.Finish();
        Apply(final);

        // Un elemento per chunk di testo: si compattano i ripetuti consecutivi per avere l'ordine dei turni.
        Assert.Equal(["Alfa", "Beta", "Alfa", "Beta"], speakers.Where((name, i) => i == 0 || speakers[i - 1] != name));
        Assert.Equal(4 * 2 + 1, deltas); // inizio e fine di ogni intervento, più la chiusura
        Assert.Equal(JsonSerializer.Serialize(tracker.State, DebateProtocol.Json), JsonSerializer.Serialize(client, DebateProtocol.Json));
        Assert.Equal(DebateStatus.Done, client.Status);
        Assert.Null(client.Speaker);
        Assert.Equal((4, 2), (client.Turn, client.Round));
        Assert.All(client.Participants, p => Assert.Equal((2, 2, DebateSpeakerStatus.Waiting), (p.Turns, p.Words, p.Status)));

        // Il riepilogo per la UI generativa.
        Assert.Equal(DebateProtocol.SummaryActivity, summary.ActivityType);
        var s = summary.Content.Deserialize<DebateSummary>(DebateProtocol.Json)!;
        Assert.Equal((4, 2), (s.Turns, s.Rounds));
        Assert.Equal(["Alfa:2", "Beta:2"], s.Participants.Select(p => $"{p.Name}:{p.Turns}"));
        Assert.Equal(DebateSpeakerKind.A2A, s.Participants[1].Kind);
    }

    // Il provider chiude con FinishReason.Stop e poi DebateParticipantAgent chiude di nuovo lo stesso messaggio: un turno solo.
    [Fact]
    public void StateTracker_DoubleStop_IsOneTurn()
    {
        var tracker = new DebateStateTracker([("Solo", DebateSpeakerKind.Llm)], rounds: 3);
        ChatResponseUpdate U(string text, bool stop = false) => new(ChatRole.Assistant, text)
        {
            MessageId = "m1", AuthorName = "Solo", FinishReason = stop ? ChatFinishReason.Stop : null,
            AdditionalProperties = new() { [DebateWorkflow.ParticipantKey] = 0 },
        };
        foreach (var u in new[] { U("uno due"), U(" tre", stop: true), U("", stop: true) })
        {
            tracker.BeforeUpdate(u);
            tracker.AfterUpdate(u);
        }
        tracker.Finish();
        Assert.Equal((1, 1, 1), (tracker.State.Turn, tracker.State.Rounds, tracker.State.TotalTurns));
        Assert.Equal((1, 3), (tracker.State.Participants[0].Turns, tracker.State.Participants[0].Words));
    }

    // Update senza indice (gli avvisi "Sistema") non toccano lo stato.
    [Fact]
    public void StateTracker_IgnoresUpdatesWithoutParticipant()
    {
        var tracker = new DebateStateTracker([("Alfa", DebateSpeakerKind.Llm)], rounds: 1);
        var notice = new ChatResponseUpdate(ChatRole.Assistant, "avviso") { AuthorName = "Sistema", MessageId = "sistema" };
        Assert.Null(tracker.BeforeUpdate(notice));
        Assert.Null(tracker.AfterUpdate(notice));
        Assert.Equal(0, tracker.State.Turn);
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
    sealed class ScriptedLlm(string prefix, string? reasoning = null, bool fail = false, bool properties = false) : IChatClient
    {
        public List<string> Requests { get; } = [];
        public List<string?> Systems { get; } = [];
        public List<ChatResponseUpdate> Sent { get; } = []; // gli stessi oggetti consegnati al workflow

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
            yield return Track(new(ChatRole.Assistant, reply[..1]));
            yield return Track(new(null, reply[1..]));
        }

        ChatResponseUpdate Track(ChatResponseUpdate update)
        {
            if (properties) update.AdditionalProperties = new() { ["provider"] = "x" };
            Sent.Add(update);
            return update;
        }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            GetStreamingResponseAsync(messages, options, cancellationToken).ToChatResponseAsync(cancellationToken);

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
