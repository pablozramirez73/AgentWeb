using System.Runtime.CompilerServices;
using System.Text.Json;
using AGUI.Abstractions;
using Microsoft.Extensions.AI;

namespace AgentWeb.Web;

// Contenuti Microsoft.Extensions.AI per lo stato condiviso e la UI generativa: chi produce lo stream (DebateChatClient)
// non dipende dal protocollo; è /api/chat che li traduce in eventi AG-UI con AgUiState.WithAgUiStateEvents.
public sealed class StateSnapshotContent(JsonElement snapshot) : AIContent
{
    public JsonElement Snapshot { get; } = snapshot;
}

// Delta come JSON Patch RFC 6902 contro l'ultimo stato inviato.
public sealed class StateDeltaContent(JsonElement patch) : AIContent
{
    public JsonElement Patch { get; } = patch;
}

// Attività (UI generativa): il client la rende con il componente registrato per activityType.
public sealed class ActivitySnapshotContent(string messageId, string activityType, JsonElement content) : AIContent
{
    public string MessageId { get; } = messageId;
    public string ActivityType { get; } = activityType;
    public JsonElement Content { get; } = content;
}

public static class AgUiState
{
    // AsAGUIEventStreamAsync serializza ogni ChatResponseUpdate (campo raw degli eventi) e un AIContent non registrato
    // nel polimorfismo di M.E.AI fa fallire il run (RUN_ERROR). Un update con un BaseEvent in RawRepresentation
    // invece viene emesso così com'è: si sostituiscono i contenuti di stato prima della conversione.
    public static async IAsyncEnumerable<ChatResponseUpdate> WithAgUiStateEvents(this IAsyncEnumerable<ChatResponseUpdate> updates,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var update in updates.WithCancellation(cancellationToken))
            yield return update.Contents is [var content] && ToEvent(content) is { } evt ? new ChatResponseUpdate { RawRepresentation = evt } : update;
    }

    public static BaseEvent? ToEvent(AIContent content) => content switch
    {
        StateSnapshotContent s => new StateSnapshotEvent { Snapshot = s.Snapshot },
        StateDeltaContent d => new StateDeltaEvent { Delta = d.Patch },
        ActivitySnapshotContent a => new ActivitySnapshotEvent { MessageId = a.MessageId, ActivityType = a.ActivityType, Content = a.Content },
        _ => null,
    };
}
