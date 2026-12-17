using System.Text.Json;
using AGUI.Abstractions;
using AGUI.Server;
using Microsoft.Extensions.AI;

namespace AgentWeb.Web;

// Contenuti Microsoft.Extensions.AI per lo stato condiviso e la UI generativa: chi produce lo stream (DebateChatClient)
// non dipende dal protocollo; è /api/chat che li traduce in eventi AG-UI con AgUiState.StreamOptions.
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
    public static AGUIStreamOptions StreamOptions() => new AGUIStreamOptions().MapContent(Map);

    static IEnumerable<BaseEvent>? Map(AIContent content) => content switch
    {
        StateSnapshotContent s => [new StateSnapshotEvent { Snapshot = s.Snapshot }],
        StateDeltaContent d => [new StateDeltaEvent { Delta = d.Patch }],
        ActivitySnapshotContent a => [new ActivitySnapshotEvent { MessageId = a.MessageId, ActivityType = a.ActivityType, Content = a.Content }],
        _ => null,
    };
}
