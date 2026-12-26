namespace AgentWeb.Shared.Workspace;

// Cached thread projection for a channel's loaded messages: rebuilt only when messages load, merge, or append.
public sealed record ThreadProjection(
    HashSet<long> Loaded,
    ILookup<long, MessageDto> Replies,
    List<MessageDto> Flow,
    bool HasNonSystemMessages)
{
    public static readonly ThreadProjection Empty = new(
        [],
        Array.Empty<MessageDto>().ToLookup(x => x.Id),
        [],
        false);

    public static ThreadProjection Build(IReadOnlyList<MessageDto> messages)
    {
        if (messages.Count == 0) return Empty;
        var loaded = messages.Select(x => x.Id).ToHashSet();
        var replies = messages.Where(x => x.ParentId is { } p && loaded.Contains(p)).ToLookup(x => x.ParentId!.Value);
        var flow = messages.Where(x => x.ParentId is not { } p || !loaded.Contains(p)).ToList();
        var hasNonSystem = messages.Any(x => x.Kind != AuthorKind.System);
        return new ThreadProjection(loaded, replies, flow, hasNonSystem);
    }
}
