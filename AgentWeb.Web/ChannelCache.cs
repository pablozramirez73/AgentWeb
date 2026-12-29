using AgentWeb.Shared.Workspace;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

using static AgentWeb.Shared.Lang;

namespace AgentWeb.Web;

// Ciò che serve a ogni richiesta e a ogni evento per un canale: tipo, creatore, agenti scelti. I membri non stanno qui:
// cambiano raramente ma decidono l'accesso, e una cache li terrebbe validi fino a 10 minuti su un'altra replica.
public sealed record ChannelInfo(int Id, string Name, bool IsPrivate, string CreatedBy, string? DirectKey, IReadOnlyList<string> Agents);

// Cache in memoria dei canali e dei loro ultimi messaggi. Prima ogni controllo di accesso (HTTP, hub, filtro degli eventi,
// notifiche push per ogni utente) e ogni messaggio (agenti del canale) era una query a Postgres.
// - Metadati: invalidati da chi modifica canali, membri e agenti (WorkspaceStore, UserAdmin); scadenza di sicurezza Ttl.
// - Membri: mai in cache, si leggono dal database a ogni controllo (ChannelVisibility.AllowsAsync): una rimozione
//   fatta su un'altra replica vale subito.
// - Ultimi messaggi: finestra di RecentWindow per canale; PostAsync aggiunge in coda. I messaggi non si modificano né si cancellano.
// shortcut: cache locale di una replica (come i lock per canale di WorkspaceStore). Con più repliche le modifiche ai metadati
// fatte su un'altra replica si vedono qui solo alla scadenza: serve un'invalidazione distribuita (es. Redis pub/sub) prima di scalare.
public sealed class ChannelCache : IDisposable
{
    public const int RecentWindow = 200; // come GetMessagesAsync: la pagina e gli strumenti MCP leggono sempre dentro questa finestra
    static readonly TimeSpan Ttl = TimeSpan.FromMinutes(10);

    readonly MemoryCache cache;
    readonly IDbContextFactory<AppDb> dbf;
    // Lock a strisce (canale % Stripes): numero fisso, non cresce con i canali toccati.
    const int Stripes = 64;
    readonly SemaphoreSlim[] recentLocks = [.. Enumerable.Range(0, Stripes).Select(_ => new SemaphoreSlim(1, 1))];
    // Cresce a ogni invalidazione. Una lettura iniziata prima di un'invalidazione non deve restare in cache con dati vecchi
    // (es. un agente appena tolto): dopo il Set, se il numero è cambiato, la voce si scarta.
    long generation;

    public ChannelCache(IDbContextFactory<AppDb> dbf, IConfiguration config)
    {
        this.dbf = dbf;
        // Limite in "unità": un canale vale 1, una finestra di messaggi il numero di messaggi.
        // 200.000 messaggi da al più 4000 caratteri: nel caso peggiore qualche centinaio di MB, tipicamente pochi MB.
        cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = config.GetValue("Cache:ChannelUnits", 200_000L) });
    }

    record struct InfoKey(int ChannelId);
    record struct RecentKey(int ChannelId);

    public async Task<ChannelInfo?> GetAsync(int channelId)
    {
        if (cache.TryGetValue(new InfoKey(channelId), out ChannelInfo? hit)) return hit;
        var seen = Interlocked.Read(ref generation);
        await using var db = await dbf.CreateDbContextAsync();
        var c = await db.Channels.AsNoTracking().Where(x => x.Id == channelId)
            .Select(x => new { x.Name, x.IsPrivate, x.CreatedBy, x.DirectKey }).FirstOrDefaultAsync();
        if (c is null) return null; // niente cache dei "non esiste": l'Id potrebbe nascere subito dopo
        var agents = await db.ChannelAgents.Where(a => a.ChannelId == channelId).OrderBy(a => a.AddedAt).Select(a => a.AgentName).ToListAsync();
        var info = new ChannelInfo(channelId, c.Name, c.IsPrivate, c.CreatedBy, c.DirectKey, agents);
        cache.Set(new InfoKey(channelId), info, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = Ttl });
        // Invalidazione arrivata durante la lettura: questa copia può essere vecchia, la prossima richiesta rilegge.
        // (L'incremento precede la Remove in Invalidate: o vediamo il numero nuovo qui, o la sua Remove arriva dopo il nostro Set.)
        if (Interlocked.Read(ref generation) != seen) cache.Remove(new InfoKey(channelId));
        return info;
    }

    public async Task<bool> CanAccessAsync(int channelId, string user) =>
        await GetAsync(channelId) is { } c && await AllowsAsync(c, user);

    // Per chi non vede il canale è come se non esistesse: 404, non 403 (come ChannelVisibility.EnsureAccessAsync).
    public async Task<ChannelInfo> EnsureAccessAsync(int channelId, string user) =>
        await GetAsync(channelId) is { } c && await AllowsAsync(c, user) ? c : throw new KeyNotFoundException(T("nf.channel", channelId));

    // L'appartenenza non è in cache: per i canali privati si legge dal database a ogni controllo.
    async Task<bool> AllowsAsync(ChannelInfo channel, string user)
    {
        if (!channel.IsPrivate) return true;
        await using var db = await dbf.CreateDbContextAsync();
        return await ChannelVisibility.AllowsAsync(db, channel, user);
    }

    // I membri di un canale, letti ora (filtro degli eventi realtime, notifiche).
    public async Task<List<string>> MembersAsync(int channelId)
    {
        await using var db = await dbf.CreateDbContextAsync();
        return await db.ChannelMembers.Where(m => m.ChannelId == channelId).Select(m => m.UserName).ToListAsync();
    }

    public void Invalidate(int channelId)
    {
        Interlocked.Increment(ref generation);
        cache.Remove(new InfoKey(channelId));
    }

    // Utente cancellato: sparisce da tutti i canali privati in cui era.
    public void InvalidateAllChannels()
    {
        Interlocked.Increment(ref generation);
        foreach (var key in cache.Keys.OfType<InfoKey>().ToList()) cache.Remove(key);
    }

    // Gli ultimi `take` messaggi (take <= RecentWindow), dalla cache o da Postgres. Il caricamento avviene sotto il lock del canale,
    // lo stesso di Append: un messaggio pubblicato durante la lettura non può restare fuori dalla finestra.
    public async Task<IReadOnlyList<MessageDto>> RecentAsync(int channelId, int take, Func<AppDb, Task<List<MessageDto>>> load)
    {
        take = Math.Clamp(take, 1, RecentWindow);
        if (!cache.TryGetValue(new RecentKey(channelId), out IReadOnlyList<MessageDto>? list))
        {
            var gate = Gate(channelId);
            await gate.WaitAsync();
            try
            {
                if (!cache.TryGetValue(new RecentKey(channelId), out list))
                {
                    await using var db = await dbf.CreateDbContextAsync();
                    list = await load(db);
                    Store(channelId, list);
                }
            }
            finally { gate.Release(); }
        }
        return list!.Count <= take ? list : list.Skip(list.Count - take).ToList();
    }

    // Messaggio appena salvato: in coda alla finestra, se il canale è in cache (altrimenti lo leggerà il prossimo RecentAsync).
    public async Task AppendAsync(MessageDto m)
    {
        var gate = Gate(m.ChannelId);
        await gate.WaitAsync();
        try
        {
            if (!cache.TryGetValue(new RecentKey(m.ChannelId), out IReadOnlyList<MessageDto>? list) || list!.Any(x => x.Id >= m.Id)) return;
            Store(m.ChannelId, [.. list.Skip(Math.Max(0, list.Count + 1 - RecentWindow)), m]);
        }
        finally { gate.Release(); }
    }

    SemaphoreSlim Gate(int channelId) => recentLocks[(uint)channelId % Stripes];

    void Store(int channelId, IReadOnlyList<MessageDto> list) =>
        cache.Set(new RecentKey(channelId), list, new MemoryCacheEntryOptions { Size = Math.Max(1, list.Count), SlidingExpiration = Ttl });

    public void Dispose()
    {
        cache.Dispose();
        foreach (var gate in recentLocks) gate.Dispose();
    }
}
