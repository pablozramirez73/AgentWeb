using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentWeb.Shared.Debate;
using Microsoft.Extensions.AI;

namespace AgentWeb.Web;

// Segue gli interventi del dibattito e produce lo stato condiviso AG-UI: uno snapshot all'avvio, poi patch RFC 6902
// solo ai confini degli interventi (prima del primo pezzo di testo, dopo la chiusura), mai a metà di un messaggio:
// UIAgent chiude il blocco di testo attivo a ogni update senza testo. Alla fine il riepilogo come attività (UI generativa).
public sealed class DebateStateTracker
{
    readonly DebateState state;
    readonly StringBuilder[] texts;
    readonly long started = Stopwatch.GetTimestamp();
    readonly HashSet<string> ended = [];
    int current = -1;
    string? currentMessageId;

    public DebateStateTracker(IReadOnlyList<(string Name, string Kind)> participants, int rounds)
    {
        // Con un solo partecipante il workflow chiude dopo un intervento (vedi DebateWorkflow).
        var plannedRounds = participants.Count switch { 0 => 0, 1 => 1, _ => Math.Max(1, rounds) };
        state = new DebateState
        {
            Status = DebateStatus.Running,
            Rounds = plannedRounds,
            TotalTurns = plannedRounds * participants.Count,
            Participants = [.. participants.Select(p => new DebateSpeaker { Name = p.Name, Kind = p.Kind })],
        };
        texts = [.. participants.Select(_ => new StringBuilder())];
    }

    public DebateState State => state;

    public StateSnapshotContent Snapshot() => new(JsonSerializer.SerializeToElement(state, DebateProtocol.Json));

    // Da chiamare prima di inoltrare l'update: se apre un intervento nuovo restituisce la patch "parla X".
    public StateDeltaContent? BeforeUpdate(ChatResponseUpdate update)
    {
        var index = ParticipantOf(update);
        if (index < 0 || (index == current && update.MessageId == currentMessageId)) return null;
        // Un intervento si chiude al primo FinishReason.Stop (anche quello del provider): gli update successivi
        // con lo stesso MessageId (la chiusura di DebateParticipantAgent) non aprono un turno nuovo.
        if (update.MessageId is { } id && ended.Contains(id)) return null;

        var ops = current >= 0 ? EndTurnOps() : [];
        current = index;
        currentMessageId = update.MessageId;
        state.Turn++;
        state.Round = state.Participants.Count == 0 ? 0 : (state.Turn - 1) / state.Participants.Count + 1;
        state.Speaker = state.Participants[index].Name;
        state.Participants[index].Status = DebateSpeakerStatus.Speaking;
        ops.Add(Replace("/turn", state.Turn));
        ops.Add(Replace("/round", state.Round));
        ops.Add(Replace("/speaker", state.Speaker));
        ops.Add(Replace($"/participants/{index}/status", DebateSpeakerStatus.Speaking));
        return Delta(ops);
    }

    // Da chiamare dopo aver inoltrato l'update: accumula il testo e, alla chiusura dell'intervento, restituisce la patch.
    public StateDeltaContent? AfterUpdate(ChatResponseUpdate update)
    {
        var index = ParticipantOf(update);
        if (index < 0 || index != current) return null;
        texts[index].Append(update.Text);
        if (update.FinishReason != ChatFinishReason.Stop) return null;
        var ops = EndTurnOps();
        current = -1;
        currentMessageId = null;
        return Delta(ops);
    }

    // Fine del dibattito: patch finale (stato "done") e riepilogo per la UI generativa.
    public (StateDeltaContent Delta, ActivitySnapshotContent Summary) Finish()
    {
        var ops = current >= 0 ? EndTurnOps() : [];
        current = -1;
        state.Status = DebateStatus.Done;
        state.Speaker = null;
        ops.Add(Replace("/speaker", null));
        ops.Add(Replace("/status", DebateStatus.Done));
        var summary = new DebateSummary
        {
            Rounds = state.Round,
            Turns = state.Turn,
            DurationMs = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds,
            Participants = [.. state.Participants.Select(p => new DebateSpeaker { Name = p.Name, Kind = p.Kind, Status = p.Status, Turns = p.Turns, Words = p.Words })],
        };
        return (Delta(ops), new ActivitySnapshotContent(Guid.NewGuid().ToString("N"), DebateProtocol.SummaryActivity,
            JsonSerializer.SerializeToElement(summary, DebateProtocol.Json)));
    }

    List<JsonObject> EndTurnOps()
    {
        if (currentMessageId is not null) ended.Add(currentMessageId);
        var p = state.Participants[current];
        p.Turns++;
        p.Words += CountWords(texts[current].ToString());
        texts[current].Clear();
        p.Status = DebateSpeakerStatus.Waiting;
        return
        [
            Replace($"/participants/{current}/status", p.Status),
            Replace($"/participants/{current}/turns", p.Turns),
            Replace($"/participants/{current}/words", p.Words),
        ];
    }

    int ParticipantOf(ChatResponseUpdate update) =>
        update.AdditionalProperties?.TryGetValue(DebateWorkflow.ParticipantKey, out var v) == true && v is int i && i >= 0 && i < state.Participants.Count ? i : -1;

    static int CountWords(string text) => text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;

    static JsonObject Replace(string path, JsonNode? value) => new() { ["op"] = "replace", ["path"] = path, ["value"] = value };

    static StateDeltaContent Delta(List<JsonObject> ops) => new(JsonSerializer.SerializeToElement(new JsonArray(ops.ToArray<JsonNode?>())));
}
