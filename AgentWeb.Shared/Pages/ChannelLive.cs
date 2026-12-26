using AgentWeb.Shared.Workspace;

namespace AgentWeb.Shared.Pages;

public sealed record LiveReply(string Text, long? ParentId, bool Lost);

// Chi sta lavorando o scrivendo nel canale aperto, e le risposte in arrivo. Lo tiene la pagina e non ChannelStreamOverlay, che si smonta
// con la ricerca o cambiando scheda nell'app: gli eventi non si ripetono, quindi persi quelli lo stato non si ricostruisce.
// Da usare solo sul dispatcher della pagina.
public sealed class ChannelLive
{
    readonly HashSet<string> typing = [];
    readonly Dictionary<string, LiveReply> streams = [];
    readonly Dictionary<string, DateTimeOffset> peopleTyping = []; // persona -> quando scompare l'indicatore se non arriva lo stop
    readonly HashSet<string> stopping = new(StringComparer.OrdinalIgnoreCase);

    public event Action? Changed;

    public int Version { get; private set; }
    public IReadOnlyCollection<string> People => peopleTyping.Keys;
    public IReadOnlyList<string> Agents => [.. typing.Union(streams.Keys)];

    public bool IsWorking(string agent) => typing.Contains(agent);
    public bool IsStopping(string agent) => stopping.Contains(agent);
    public LiveReply? Reply(string agent) => streams.GetValueOrDefault(agent);

    public void Clear()
    {
        typing.Clear();
        streams.Clear();
        peopleTyping.Clear();
        stopping.Clear();
        Notify();
    }

    public void Apply(WorkspaceEvent e)
    {
        var changed = false;
        switch (e.Kind)
        {
            case "typing" when e.Agent is { } a && e.Human:
                changed = !e.Typing && peopleTyping.Remove(a);
                if (e.Typing)
                {
                    peopleTyping[a] = DateTimeOffset.UtcNow.AddSeconds(6);
                    changed = true;
                }
                break;
            case "typing" when e.Agent is { } a:
                changed = e.Typing ? typing.Add(a) : typing.Remove(a) | streams.Remove(a);
                break;
            case "stream" when e.Agent is { } a:
                changed = e.Typing || streams.Remove(a);
                if (e.Typing) streams[a] = Next(streams.GetValueOrDefault(a), e);
                break;
            case "message" when e.Message is { } m:
                changed = m.Kind == AuthorKind.Agent ? typing.Remove(m.Author) : peopleTyping.Remove(m.Author);
                // Il messaggio salvato sostituisce la sua anteprima: la fine dello stream arriva dopo. Si confronta il testo perché
                // un agente può mandare altri messaggi a metà lavoro (es. una domanda a un collega) e l'anteprima deve restare.
                if (m.Kind == AuthorKind.Agent && Reply(m.Author) is { } r && r.ParentId == m.ParentId
                    && m.Text.TrimStart().StartsWith(r.Text.Trim(), StringComparison.Ordinal)) changed |= streams.Remove(m.Author);
                break;
        }
        if (changed) Notify();
    }

    public bool BeginStop(string agent)
    {
        if (!stopping.Add(agent)) return false;
        Notify();
        return true;
    }

    public void EndStop(string agent)
    {
        if (stopping.Remove(agent)) Notify();
    }

    public void SweepExpired(DateTimeOffset now)
    {
        var expired = peopleTyping.Where(p => p.Value < now).Select(p => p.Key).ToList();
        foreach (var p in expired) peopleTyping.Remove(p);
        if (expired.Count > 0) Notify();
    }

    void Notify()
    {
        Version++;
        Changed?.Invoke();
    }

    static LiveReply Next(LiveReply? prev, WorkspaceEvent e)
    {
        var text = e.Text ?? "";
        if (e.Offset is null or 0) return new(text, e.ParentId, false);
        return prev is { Lost: false } p && p.Text.Length == e.Offset ? p with { Text = p.Text + text } : new(prev?.Text ?? "", e.ParentId, true);
    }
}
