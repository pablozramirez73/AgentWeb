namespace AgentWeb.Shared.Workspace;

// Proiezione in cache dei thread del canale: ricostruita solo quando cambia la lista dei messaggi.
public sealed class ChannelThreadProjection
{
    public static readonly ChannelThreadProjection Empty = new(
        [],
        Array.Empty<MessageDto>().ToLookup(x => x.Id),
        [],
        allSystem: true);

    public HashSet<long> Loaded { get; }
    public ILookup<long, MessageDto> Replies { get; }
    public IReadOnlyList<MessageDto> Flow { get; }
    public bool AllSystem { get; }

    ChannelThreadProjection(HashSet<long> loaded, ILookup<long, MessageDto> replies, IReadOnlyList<MessageDto> flow, bool allSystem)
    {
        Loaded = loaded;
        Replies = replies;
        Flow = flow;
        AllSystem = allSystem;
    }

    public static ChannelThreadProjection Build(IReadOnlyList<MessageDto> messages)
    {
        if (messages.Count == 0) return Empty;
        var loaded = messages.Select(x => x.Id).ToHashSet();
        var replies = messages.Where(x => x.ParentId is { } p && loaded.Contains(p)).ToLookup(x => x.ParentId!.Value);
        var flow = messages.Where(x => x.ParentId is not { } p || !loaded.Contains(p)).ToList();
        var allSystem = messages.All(x => x.Kind == AuthorKind.System);
        return new ChannelThreadProjection(loaded, replies, flow, allSystem);
    }
}
