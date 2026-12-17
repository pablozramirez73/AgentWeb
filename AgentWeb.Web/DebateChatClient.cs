using System.Runtime.CompilerServices;
using AgentWeb.Shared.Debate;
using Microsoft.Extensions.AI;

using static AgentWeb.Shared.Lang;

namespace AgentWeb.Web;

// Il dibattito per AG-UI (/api/chat): un unico stream in cui ogni intervento è un messaggio con MessageId e AuthorName propri,
// così UIAgent lo rende come blocco separato attribuito all'agente giusto. I turni li orchestra DebateWorkflow (group chat MAF).
// Partecipanti: gli agenti locali abilitati (ognuno col suo provider LLM) + gli agenti A2A remoti abilitati.
// Niente tool MCP: chiedono sempre l'approvazione di una persona (ToolApprovals) e il dibattito non si ferma ad aspettarla.
// Stato condiviso (DebateStateTracker): snapshot all'avvio, patch ai confini degli interventi, riepilogo finale come attività.
public sealed class DebateChatClient(LlmClients llms, AgentSettingsStore store, int rounds = 2) : IChatClient
{
    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var settings = store.Get();
        var notices = new List<string>();
        var participants = settings.LocalAgents.Where(a => a.Enabled).Select(a => new DebateParticipant(a.Name, a.Prompt, llms.For(a))).ToList();
        var kinds = participants.Select(p => (p.Name, Kind: DebateSpeakerKind.Llm)).ToList();
        foreach (var a in settings.A2AAgents.Where(a => a.Enabled))
        {
            try
            {
                var remote = (await AgentConnections.ConnectA2AAsync(a, cancellationToken)).Client;
                participants.Add(new DebateParticipant(a.Name, null, null, (request, ct) => AgentConnections.AskA2AAsync(remote, request, ct)));
                kinds.Add((a.Name, DebateSpeakerKind.A2A));
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { notices.Add(T("debate.a2aUnavailable", a.Name, ex.Message)); }
        }

        if (notices.Count > 0)
        {
            yield return Say("Sistema", "sistema", string.Join("\n", notices));
            yield return new ChatResponseUpdate { Role = ChatRole.Assistant, AuthorName = "Sistema", FinishReason = ChatFinishReason.Stop };
        }

        var tracker = new DebateStateTracker(kinds, rounds);
        yield return State(tracker.Snapshot());

        await foreach (var update in DebateWorkflow.RunAsync(participants, messages, rounds, cancellationToken))
        {
            var started = tracker.BeforeUpdate(update);
            var ended = tracker.AfterUpdate(update);
            // L'indice serve solo al tracker: non esce nel campo raw degli eventi AG-UI.
            update.AdditionalProperties?.Remove(DebateWorkflow.ParticipantKey);
            if (started is not null) yield return State(started);
            yield return update;
            if (ended is not null) yield return State(ended);
        }

        var (final, summary) = tracker.Finish();
        yield return State(final);
        yield return State(summary);
    }

    // Update senza testo né MessageId: /api/chat lo traduce in STATE_SNAPSHOT/STATE_DELTA/ACTIVITY_SNAPSHOT (AgUiState.WithAgUiStateEvents).
    static ChatResponseUpdate State(AIContent content) => new() { Role = ChatRole.Assistant, Contents = [content] };

    static ChatResponseUpdate Say(string author, string messageId, string text) =>
        new(ChatRole.Assistant, text) { AuthorName = author, MessageId = messageId };

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        => GetStreamingResponseAsync(messages, options, cancellationToken).ToChatResponseAsync(cancellationToken);

    public object? GetService(Type serviceType, object? serviceKey = null) => serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

    public void Dispose() { } // i client LLM sono condivisi (LlmClients): non si chiudono qui
}
