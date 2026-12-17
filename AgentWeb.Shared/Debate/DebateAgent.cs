using System.Text.Json;
using System.Text.Json.Nodes;
using AGUI.Abstractions;
using Microsoft.AspNetCore.Components.AI;
using Microsoft.Extensions.AI;

namespace AgentWeb.Shared.Debate;

// UIAgent della pagina del dibattito, con stato condiviso e UI generativa:
// - STATE_SNAPSHOT / STATE_DELTA (AGUIChatClient li passa come RawRepresentation dell'update) → AgentState<DebateState>;
// - ACTIVITY_SNAPSHOT "agentweb.debate.summary" → DebateSummaryBlock, reso con un componente nella conversazione.
public static class DebateAgent
{
    public static UIAgent<DebateState> Create(IChatClient chatClient)
    {
        UIAgent<DebateState>? agent = null;
        agent = new UIAgent<DebateState>(chatClient, options =>
        {
            // Lo stato del server sostituisce quello locale: niente stato predittivo, il client non lo modifica.
            options.StateMapper = context =>
            {
                if (agent is not null && DebateStateReducer.TryReduce(context.Update.RawRepresentation, agent.State.Value, out var next))
                    context.SetState(next);
            };
            options.AddBlockHandler(new DebateSummaryHandler());
        });
        return agent;
    }
}

// Riduttore puro: dato l'evento AG-UI e lo stato corrente restituisce il nuovo stato. Una patch che non si applica
// (fuori sequenza o malformata) viene ignorata: lo snapshot del run successivo riallinea il client.
public static class DebateStateReducer
{
    public static bool TryReduce(object? rawEvent, DebateState current, out DebateState next)
    {
        next = current;
        try
        {
            switch (rawEvent)
            {
                case StateSnapshotEvent snapshot when snapshot.Snapshot.ValueKind == JsonValueKind.Object:
                    next = snapshot.Snapshot.Deserialize<DebateState>(DebateProtocol.Json) ?? current;
                    return !ReferenceEquals(next, current);
                case StateDeltaEvent delta:
                    var document = JsonSerializer.SerializeToNode(current, DebateProtocol.Json);
                    var patched = JsonPatch.Apply(document, delta.Delta);
                    next = patched?.Deserialize<DebateState>(DebateProtocol.Json) ?? current;
                    return !ReferenceEquals(next, current);
                default:
                    return false;
            }
        }
        catch (Exception ex) when (ex is JsonPatchException or JsonException)
        {
            next = current;
            return false;
        }
    }
}

public sealed class DebateSummaryBlock : ActivityContentBlock
{
    // messageId dell'attività AG-UI: gli ACTIVITY_DELTA successivi la usano per trovare il blocco.
    public string ActivityMessageId { get; internal set; } = "";
    public DebateSummary? Summary { get; private set; }

    internal void Refresh()
    {
        try { Summary = Content.ValueKind == JsonValueKind.Object ? Content.Deserialize<DebateSummary>(DebateProtocol.Json) : null; }
        catch (JsonException) { Summary = null; }
    }
}

// Converte l'ACTIVITY_SNAPSHOT del riepilogo in un blocco; gli ACTIVITY_DELTA (JSON Patch) lo aggiornano.
public sealed class DebateSummaryHandler : ActivityHandler<DebateSummaryBlock>
{
    protected override bool TryCreateBlock(BlockMappingContext context, DebateSummaryBlock state)
    {
        if (context.Update.RawRepresentation is not ActivitySnapshotEvent { ActivityType: DebateProtocol.SummaryActivity } snapshot)
            return false;
        state.ActivityMessageId = snapshot.MessageId;
        state.ActivityType = snapshot.ActivityType;
        state.Content = snapshot.Content;
        context.MarkUpdateHandled();
        return true;
    }

    protected override bool TryUpdateBlock(BlockMappingContext context, DebateSummaryBlock state, out bool isCompleted)
    {
        isCompleted = false;
        switch (context.Update.RawRepresentation)
        {
            case ActivitySnapshotEvent snapshot when snapshot.MessageId == state.ActivityMessageId && snapshot.Replace != false:
                state.Content = snapshot.Content;
                break;
            case ActivityDeltaEvent delta when delta.MessageId == state.ActivityMessageId:
                try
                {
                    var patched = JsonPatch.Apply(JsonNode.Parse(state.Content.GetRawText()), delta.Patch);
                    if (patched is not null) state.Content = JsonSerializer.SerializeToElement(patched);
                }
                catch (Exception ex) when (ex is JsonPatchException or JsonException)
                {
                    // Patch non applicabile: il blocco resta com'era (lo stream è del server, non c'è nulla da correggere qui).
                }
                break;
            default:
                return false;
        }
        context.MarkUpdateHandled();
        return true;
    }

    protected override void OnContentUpdated(DebateSummaryBlock state) => state.Refresh();
}
