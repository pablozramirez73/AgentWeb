using System.Text.Json;
using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using AgentWeb.Shared.Workspace;
using Microsoft.EntityFrameworkCore;

using static AgentWeb.Shared.Lang;

namespace AgentWeb.Web;

// Eventi in tempo reale dentro il processo: li ascoltano le pagine Blazor Server e l'hub SignalR (che li instrada per canale).
public sealed class WorkspaceBus(ILogger<WorkspaceBus> log)
{
    public event Action<WorkspaceEvent>? Published;

    public void Publish(WorkspaceEvent e)
    {
        foreach (var h in Published?.GetInvocationList().Cast<Action<WorkspaceEvent>>() ?? [])
            try { h(e); } // un client rotto non deve fermare gli altri, ma deve restare traccia
            catch (Exception ex) { log.LogWarning(ex, "Evento {Kind} del canale {Channel} non consegnato a {Handler}", e.Kind, e.ChannelId, h.Method.DeclaringType?.Name); }
    }
}

// ParentId: risponde in quel thread. MessageId: il messaggio che l'ha attivato (la richiesta, anche senza @menzione nei messaggi diretti).
// OriginId: se MessageId è la risposta a una card, il messaggio con la richiesta originale (ActionCardEntity.RequestId).
public sealed record AgentJob(int ChannelId, string Agent, int? TaskId, int Depth, long? ParentId = null, long? MessageId = null, long? OriginId = null);

// Coda limitata come quella del realtime (WorkspaceHubBridge): se il worker resta indietro (LLM lento, daemon offline) la memoria
// non cresce senza fine. A coda piena il job viene scartato con un warning; i task scartati restano "da fare" e
// AgentWorker li riprende all'avvio (RecoverAgentTasksAsync).
public sealed class AgentQueue(ILogger<AgentQueue> log)
{
    public const int Capacity = 5_000;
    readonly Channel<AgentJob> jobs = Channel.CreateBounded<AgentJob>(new BoundedChannelOptions(Capacity) { FullMode = BoundedChannelFullMode.Wait });

    public bool Enqueue(AgentJob job)
    {
        if (jobs.Writer.TryWrite(job)) return true; // con FullMode.Wait TryWrite fallisce a coda piena invece di scartare in silenzio
        log.LogWarning("Coda degli agenti piena ({Capacity}): job di {Agent} nel canale {Channel} scartato", Capacity, job.Agent, job.ChannelId);
        return false;
    }

    public int Count => jobs.Reader.Count;
    public IAsyncEnumerable<AgentJob> ReadAllAsync(CancellationToken ct) => jobs.Reader.ReadAllAsync(ct);
}

// Metodi con parametro "user": chiamati per conto di una persona, passano da ChannelVisibility.
// PostAsync/StartTaskAsync/FinishTaskAsync: autorità interna del server (agenti e messaggi di sistema).
public sealed partial class WorkspaceStore(IDbContextFactory<AppDb> dbf, WorkspaceBus bus, AgentQueue queue, AgentSettingsStore settings, MemoryStore memory, IConfiguration config, AgentIcons icons, ChannelCache channelCache,
    ILogger<WorkspaceStore> log)
{
    const int MaxMentionDepth = 3;          // agente che menziona agente: massimo 3 salti, niente loop infiniti
    public const int NoMentions = MaxMentionDepth; // depth per messaggi le cui @menzioni non devono attivare agenti (deleghe)
    readonly int replayHorizon = config.GetValue("Workspace:ReplayHorizon", 500);
    // Inserimento + pubblicazione serializzati per canale: gli eventi escono in ordine di Id (ordine monotono per canale).
    // shortcut: lock in memoria, vale per una replica; con più repliche l'ordine lo ricostruisce il client ordinando per Id.
    readonly ConcurrentDictionary<int, SemaphoreSlim> channelLocks = new();

    public async Task<List<ChannelDto>> GetChannelsAsync(string user)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var visible = await (
            from c in ChannelVisibility.Visible(db, user)
            join r in db.ReadCursors.Where(r => r.UserName == user) on c.Id equals r.ChannelId into rc
            from r in rc.DefaultIfEmpty()
            orderby c.Name
            select new { c.Id, c.Name, c.IsPrivate, c.CreatedBy, c.DirectKey, LastReadId = r != null ? r.LastReadId : 0L }
        ).AsNoTracking().ToListAsync();
        if (visible.Count == 0) return [];

        var visibleIds = visible.Select(c => c.Id).ToList();
        var minLastRead = visible.Min(c => c.LastReadId);
        var unreadByChannel = await (
            from c in db.Channels.Where(c => visibleIds.Contains(c.Id))
            join r in db.ReadCursors.Where(r => r.UserName == user) on c.Id equals r.ChannelId into rc
            from r in rc.DefaultIfEmpty()
            let lastRead = r != null ? r.LastReadId : 0L
            join m in db.Messages on c.Id equals m.ChannelId
            where m.Id > minLastRead && m.Id > lastRead && m.Author != user && m.Kind != AuthorKind.System
            group m by c.Id into g
            select new { ChannelId = g.Key, Count = g.Count() }
        ).ToDictionaryAsync(x => x.ChannelId, x => x.Count);

        Dictionary<int, int> mentionsByChannel;
        if (unreadByChannel.Count == 0)
        {
            mentionsByChannel = [];
        }
        else
        {
            var handle = MentionHandle(user);
            var unreadChannelIds = unreadByChannel.Keys.ToList();
            mentionsByChannel = await (
                from c in db.Channels.Where(c => unreadChannelIds.Contains(c.Id))
                join r in db.ReadCursors.Where(r => r.UserName == user) on c.Id equals r.ChannelId into rc
                from r in rc.DefaultIfEmpty()
                let lastRead = r != null ? r.LastReadId : 0L
                join mm in db.MessageMentions.Where(mm => mm.Handle == handle) on c.Id equals mm.ChannelId
                join m in db.Messages on mm.MessageId equals m.Id
                where mm.MessageId > minLastRead && mm.MessageId > lastRead && m.Author != user && m.Kind != AuthorKind.System
                group mm by c.Id into g
                select new { ChannelId = g.Key, Count = g.Count() }
            ).ToDictionaryAsync(x => x.ChannelId, x => x.Count);
        }

        return visible.Select(c => new ChannelDto(
            c.Id, c.Name, c.IsPrivate, c.CreatedBy,
            unreadByChannel.GetValueOrDefault(c.Id),
            mentionsByChannel.GetValueOrDefault(c.Id),
            DirectWith(c.DirectKey, user)
        )).ToList();
    }

    // Metadati dei canali visibili senza conteggi di non letti o @menzioni (usata da Task, Orchestrazioni, Flussi).
    public async Task<List<ChannelDto>> GetChannelMetadataAsync(string user)
    {
        await using var db = await dbf.CreateDbContextAsync();
        return (await ChannelVisibility.Visible(db, user)
            .OrderBy(c => c.Name)
            .Select(c => new { c.Id, c.Name, c.IsPrivate, c.CreatedBy, c.DirectKey })
            .AsNoTracking()
            .ToListAsync())
            .Select(c => new ChannelDto(c.Id, c.Name, c.IsPrivate, c.CreatedBy, 0, 0, DirectWith(c.DirectKey, user)))
            .ToList();
    }

    // Risolve un canale visibile per nome (case-insensitive) con una sola query di visibilità, senza leggere Messages né ReadCursors.
    public async Task<int?> ResolveVisibleChannelIdAsync(string user, string name)
    {
        var normalized = name.Trim().TrimStart('#').ToLowerInvariant();
        if (normalized.Length == 0) return null;
        await using var db = await dbf.CreateDbContextAsync();
        return await ChannelVisibility.Visible(db, user)
            .Where(c => c.Name.ToLower() == normalized)
            .Select(c => (int?)c.Id)
            .FirstOrDefaultAsync();
    }

    // Handle normalizzato minuscolo dalla parte locale dell'email ("alice.smith" per "Alice.Smith@esempio.it").
    public static string MentionHandle(string user) => user.Split('@')[0].ToLowerInvariant();

    // Estrae gli handle @menzionati in un messaggio (minuscoli, deduplicati, fino a 256 caratteri).
    public static IReadOnlyList<string> ExtractMentionHandles(string text)
    {
        if (string.IsNullOrEmpty(text) || !text.Contains('@')) return [];
        HashSet<string>? seen = null;
        List<string>? result = null;
        foreach (Match match in UserMentionRegex().Matches(text))
        {
            var raw = match.Groups[1].Value;
            if (raw.Length is 0 or > 256) continue;
            var handle = raw.ToLowerInvariant();
            seen ??= new(StringComparer.Ordinal);
            if (seen.Add(handle))
            {
                result ??= [];
                result.Add(handle);
            }
        }
        return (IReadOnlyList<string>?)result ?? [];
    }

    // Il cursore avanza soltanto (GREATEST): un client in ritardo non fa ricomparire messaggi già letti.
    public async Task MarkReadAsync(int channelId, string user, long lastId)
    {
        await using var db = await dbf.CreateDbContextAsync();
        await channelCache.EnsureAccessAsync(channelId, user);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO "ReadCursors" ("UserName", "ChannelId", "LastReadId") VALUES ({user}, {channelId}, {lastId})
            ON CONFLICT ("UserName", "ChannelId") DO UPDATE SET "LastReadId" = GREATEST("ReadCursors"."LastReadId", EXCLUDED."LastReadId")
            """);
    }

    public async Task<ChannelNotifyDto> GetChannelNotifyAsync(int channelId, string user)
    {
        await using var db = await dbf.CreateDbContextAsync();
        await channelCache.EnsureAccessAsync(channelId, user);
        return new(await db.ChannelNotify.Where(n => n.UserName == user && n.ChannelId == channelId).Select(n => n.Level).FirstOrDefaultAsync() ?? NotifyLevels.Default);
    }

    public async Task SetChannelNotifyAsync(int channelId, string user, string level)
    {
        if (!NotifyLevels.Values.Contains(level)) throw new ArgumentException(T("ws.badNotifyLevel", level));
        await using var db = await dbf.CreateDbContextAsync();
        await channelCache.EnsureAccessAsync(channelId, user);
        if (level == NotifyLevels.Default)
        {
            await db.ChannelNotify.Where(n => n.UserName == user && n.ChannelId == channelId).ExecuteDeleteAsync();
            return;
        }
        // Upsert in un solo statement (come i ReadCursors): niente finestra in cui la preferenza sparisce, niente conflitto di chiave.
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "ChannelNotify" ("UserName", "ChannelId", "Level") VALUES ({user}, {channelId}, {level})
            ON CONFLICT ("UserName", "ChannelId") DO UPDATE SET "Level" = EXCLUDED."Level"
            """);
    }

    public async Task MarkThreadReadAsync(int channelId, string user, long rootId, long lastId)
    {
        await using var db = await dbf.CreateDbContextAsync();
        await channelCache.EnsureAccessAsync(channelId, user);
        if (!await db.Messages.AnyAsync(m => m.Id == rootId && m.ChannelId == channelId && m.ParentId == null)) throw new KeyNotFoundException(T("nf.thread", rootId));
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO "ThreadReadCursors" ("UserName", "RootId", "LastReadId") VALUES ({user}, {rootId}, {lastId})
            ON CONFLICT ("UserName", "RootId") DO UPDATE SET "LastReadId" = GREATEST("ThreadReadCursors"."LastReadId", EXCLUDED."LastReadId")
            """);
    }

    // Inbox della pagina Attività: i canali visibili con l'ultimo messaggio fuori dai thread, più i thread che riguardano
    // l'utente (radice o risposta sua, oppure una sua @menzione indicizzata in MessageMentions). Tutto passa da ChannelVisibility.
    public async Task<List<FeedItemDto>> GetFeedAsync(string user)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var visibleChannels = await (
            from c in ChannelVisibility.Visible(db, user)
            join r in db.ReadCursors.Where(r => r.UserName == user) on c.Id equals r.ChannelId into rc
            from r in rc.DefaultIfEmpty()
            select new { c.Id, c.Name, c.IsPrivate, c.DirectKey, LastReadId = r != null ? r.LastReadId : 0L }
        ).AsNoTracking().ToListAsync();
        if (visibleChannels.Count == 0) return [];

        var visibleIds = visibleChannels.Select(c => c.Id).ToList();
        var visibleById = visibleChannels.ToDictionary(c => c.Id);

        // Riepilogo per canale: ultimo Id radice (1 voce di indice per canale) + conteggio non letti limitato da minLastRead su IX_Messages_ChannelId_Id_Roots.
        var lastRootByChannel = await db.Channels
            .Where(c => visibleIds.Contains(c.Id))
            .Select(c => new
            {
                ChannelId = c.Id,
                LastId = db.Messages
                    .Where(m => m.ChannelId == c.Id && m.ParentId == null)
                    .OrderByDescending(m => m.Id)
                    .Select(m => (long?)m.Id)
                    .FirstOrDefault(),
            })
            .Where(x => x.LastId != null)
            .ToDictionaryAsync(x => x.ChannelId, x => x.LastId!.Value);

        var minLastRead = visibleChannels.Min(c => c.LastReadId);
        var unreadRootByChannel = lastRootByChannel.Count == 0
            ? new Dictionary<int, int>()
            : await (
                from c in db.Channels.Where(c => visibleIds.Contains(c.Id))
                join r in db.ReadCursors.Where(r => r.UserName == user) on c.Id equals r.ChannelId into rc
                from r in rc.DefaultIfEmpty()
                let lastRead = r != null ? r.LastReadId : 0L
                join m in db.Messages.Where(m => m.ParentId == null) on c.Id equals m.ChannelId
                where m.Id > minLastRead && m.Id > lastRead && m.Author != user && m.Kind != AuthorKind.System
                group m by c.Id into g
                select new { ChannelId = g.Key, Count = g.Count() }
            ).ToDictionaryAsync(x => x.ChannelId, x => x.Count);

        // Thread rilevanti (max 40 più recenti): radici in cui l'utente ha scritto o è stato @menzionato (in radice o risposta).
        var handle = MentionHandle(user);
        var authoredRootIds = db.Messages
            .Where(m => m.Author == user && visibleIds.Contains(m.ChannelId))
            .Select(m => m.ParentId ?? m.Id);
        var mentionedRootIds = db.MessageMentions
            .Where(mm => mm.Handle == handle && visibleIds.Contains(mm.ChannelId))
            .Join(db.Messages, mm => mm.MessageId, m => m.Id, (mm, m) => m.ParentId ?? m.Id);
        var relevantRootIds = authoredRootIds.Union(mentionedRootIds);

        var topThreads = await db.Messages
            .Where(m => m.ParentId != null && relevantRootIds.Contains(m.ParentId.Value))
            .GroupBy(m => m.ParentId!.Value)
            .Select(g => new
            {
                RootId = g.Key,
                LastReplyId = g.Max(x => x.Id),
                Replies = g.Count(),
            })
            .OrderByDescending(x => x.LastReplyId)
            .Take(40)
            .ToListAsync();

        var messageIds = lastRootByChannel.Values
            .Concat(topThreads.Select(t => t.RootId))
            .Concat(topThreads.Select(t => t.LastReplyId))
            .Distinct()
            .ToList();
        var messagesById = messageIds.Count == 0
            ? new Dictionary<long, MessageEntity>()
            : await db.Messages.AsNoTracking().Where(m => messageIds.Contains(m.Id)).ToDictionaryAsync(m => m.Id);

        Dictionary<long, int> threadUnread;
        if (topThreads.Count == 0)
        {
            threadUnread = [];
        }
        else
        {
            var topRootIds = topThreads.Select(t => t.RootId).ToList();
            var threadCursors = await db.ThreadReadCursors
                .AsNoTracking()
                .Where(tc => tc.UserName == user && topRootIds.Contains(tc.RootId))
                .ToDictionaryAsync(tc => tc.RootId, tc => tc.LastReadId);

            var unreadCandidateRootIds = new List<long>();
            foreach (var t in topThreads)
            {
                if (!messagesById.TryGetValue(t.RootId, out var root)) continue;
                var channelRead = visibleById.TryGetValue(root.ChannelId, out var ch) ? ch.LastReadId : 0L;
                var threadRead = threadCursors.GetValueOrDefault(t.RootId);
                if (t.LastReplyId > Math.Max(channelRead, threadRead))
                    unreadCandidateRootIds.Add(t.RootId);
            }

            threadUnread = unreadCandidateRootIds.Count == 0
                ? []
                : await (
                    from m in db.Messages
                    where m.ParentId != null && unreadCandidateRootIds.Contains(m.ParentId.Value) && m.Author != user
                    join r in db.Messages on m.ParentId!.Value equals r.Id
                    join cc in db.ReadCursors.Where(x => x.UserName == user) on r.ChannelId equals cc.ChannelId into ccj
                    from cc in ccj.DefaultIfEmpty()
                    join tc in db.ThreadReadCursors.Where(x => x.UserName == user) on m.ParentId!.Value equals tc.RootId into tcj
                    from tc in tcj.DefaultIfEmpty()
                    let readId = (cc != null ? cc.LastReadId : 0L) > (tc != null ? tc.LastReadId : 0L)
                        ? (cc != null ? cc.LastReadId : 0L)
                        : (tc != null ? tc.LastReadId : 0L)
                    where m.Id > readId
                    group m by m.ParentId!.Value into g
                    select new { RootId = g.Key, Count = g.Count() }
                ).ToDictionaryAsync(x => x.RootId, x => x.Count);
        }

        var items = new List<FeedItemDto>(lastRootByChannel.Count + topThreads.Count);
        foreach (var (channelId, lastId) in lastRootByChannel)
        {
            if (!visibleById.TryGetValue(channelId, out var ch) || !messagesById.TryGetValue(lastId, out var last)) continue;
            items.Add(new FeedItemDto(ch.Id, ch.Name, ch.IsPrivate, null, ToDto(last), 0, unreadRootByChannel.GetValueOrDefault(channelId), DirectWith(ch.DirectKey, user)));
        }
        foreach (var t in topThreads)
        {
            if (!messagesById.TryGetValue(t.RootId, out var root) || !messagesById.TryGetValue(t.LastReplyId, out var last)) continue;
            var ch = visibleById.GetValueOrDefault(root.ChannelId);
            items.Add(new FeedItemDto(
                root.ChannelId,
                ch?.Name ?? "",
                ch?.IsPrivate ?? false,
                ToDto(root),
                ToDto(last),
                t.Replies,
                threadUnread.GetValueOrDefault(t.RootId),
                ch is not null ? DirectWith(ch.DirectKey, user) : null));
        }
        return items.OrderByDescending(f => f.Last.Id).ToList();
    }

    // Ricerca full-text su tutti i canali visibili (stessa regola di ChannelVisibility), i più recenti per primi.
    // Attività visibile all'utente: lavori degli agenti e task aperti dei soli canali che vede (ChannelVisibility).
    public async Task<ActivityDto> GetActivityAsync(string user, AgentActivity activity)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var channels = await ChannelVisibility.Visible(db, user).ToDictionaryAsync(c => c.Id, c => c.Name);
        if (channels.Count == 0) return new([], [], []);
        var ids = channels.Keys.ToList();
        var open = await db.Tasks.AsNoTracking()
            .Where(t => ids.Contains(t.ChannelId) && (t.Status == WorkStatus.Todo || t.Status == WorkStatus.InProgress))
            .OrderByDescending(t => t.UpdatedAt).Take(50).ToListAsync();
        var (running, recent) = activity.Snapshot();
        List<AgentRunDto> Visible(IEnumerable<AgentActivity.Run> runs) => runs.Where(r => channels.ContainsKey(r.ChannelId))
            .Select(r => new AgentRunDto(r.Agent, r.ChannelId, channels[r.ChannelId], r.Kind, r.StartedAt, r.Seconds, r.Error)).ToList();
        return new(Visible(running), Visible(recent).Take(30).ToList(), open.Select(ToDto).ToList());
    }

    // I workflow MAF dei task (pagina Orchestrazioni): solo quelli dei canali che l'utente può vedere.
    public async Task<List<WorkflowRunDto>> GetWorkflowsAsync(string user, WorkflowRuns runs)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var channels = await ChannelVisibility.Visible(db, user).ToDictionaryAsync(c => c.Id, c => c.Name);
        return runs.Snapshot(channels.ContainsKey).Select(r => r with { ChannelName = channels[r.ChannelId] }).ToList();
    }

    // Un'unica scansione di AgentRuns (CTE materializzata) per aggregati giornalieri, per agente, per modello e ultimi 20 errori.
    public const string AgentRunStatsSql = """
        WITH filtered AS MATERIALIZED (
            SELECT "Agent", "ChannelId", "Kind", "Model", "StartedAt", "Seconds", "Error", "InputTokens", "OutputTokens"
            FROM "AgentRuns"
            WHERE "StartedAt" >= @since AND "ChannelId" = ANY(@ids)
        )
        SELECT
            'day' AS "Section",
            date_trunc('day', "StartedAt", 'UTC') AS "Ts",
            NULL::text AS "Key",
            NULL::integer AS "ChannelId",
            NULL::text AS "Kind",
            NULL::text AS "Error",
            COUNT(*)::integer AS "Runs",
            COUNT(*) FILTER (WHERE "Error" IS NOT NULL)::integer AS "Errors",
            COALESCE(SUM("InputTokens"), 0)::bigint AS "InputTokens",
            COALESCE(SUM("OutputTokens"), 0)::bigint AS "OutputTokens",
            0::double precision AS "AvgSeconds",
            0::double precision AS "MaxSeconds"
        FROM filtered
        GROUP BY date_trunc('day', "StartedAt", 'UTC')
        UNION ALL
        SELECT
            'agent',
            NULL::timestamptz,
            "Agent",
            NULL::integer,
            NULL::text,
            NULL::text,
            COUNT(*)::integer,
            COUNT(*) FILTER (WHERE "Error" IS NOT NULL)::integer,
            COALESCE(SUM("InputTokens"), 0)::bigint,
            COALESCE(SUM("OutputTokens"), 0)::bigint,
            AVG("Seconds")::double precision,
            MAX("Seconds")::double precision
        FROM filtered
        GROUP BY "Agent"
        UNION ALL
        SELECT
            'model',
            NULL::timestamptz,
            "Model",
            NULL::integer,
            NULL::text,
            NULL::text,
            COUNT(*)::integer,
            0::integer,
            COALESCE(SUM("InputTokens"), 0)::bigint,
            COALESCE(SUM("OutputTokens"), 0)::bigint,
            0::double precision,
            0::double precision
        FROM filtered
        WHERE "Model" IS NOT NULL
        GROUP BY "Model"
        UNION ALL
        (
            SELECT
                'error',
                "StartedAt",
                "Agent",
                "ChannelId",
                "Kind",
                "Error",
                0::integer,
                0::integer,
                0::bigint,
                0::bigint,
                "Seconds"::double precision,
                0::double precision
            FROM filtered
            WHERE "Error" IS NOT NULL
            ORDER BY "StartedAt" DESC
            LIMIT 20
        )
        """;

    sealed class AgentRunStatsRow
    {
        public string Section { get; set; } = "";
        public DateTimeOffset? Ts { get; set; }
        public string? Key { get; set; }
        public int? ChannelId { get; set; }
        public string? Kind { get; set; }
        public string? Error { get; set; }
        public int Runs { get; set; }
        public int Errors { get; set; }
        public long InputTokens { get; set; }
        public long OutputTokens { get; set; }
        public double AvgSeconds { get; set; }
        public double MaxSeconds { get; set; }
    }

    static DateOnly UtcDay(DateTimeOffset at) => DateOnly.FromDateTime(at.UtcDateTime);

    // Aggregati calcolati in SQL (al massimo 90 giorni): 1 pass su AgentRuns + query parallele limitate (max 3 contesti).
    public async Task<StatsDto> GetStatsAsync(string user, int days)
    {
        days = Math.Clamp(days, 1, 90);
        var since = new DateTimeOffset(DateTime.UtcNow.Date.AddDays(1 - days), TimeSpan.Zero);
        Dictionary<int, string> channels;
        await using (var db = await dbf.CreateDbContextAsync())
            channels = await ChannelVisibility.Visible(db, user).ToDictionaryAsync(c => c.Id, c => c.Name);
        if (channels.Count == 0)
        {
            var emptyDaily = Enumerable.Range(0, days)
                .Select(i => new DayStatDto(DateOnly.FromDateTime(since.UtcDateTime).AddDays(i), 0, 0, 0, 0, 0))
                .ToList();
            return new(days, emptyDaily, [], [], [], []);
        }

        var ids = channels.Keys.ToArray();
        var runsTask = QueryAgentRunStatsAsync(ids, since);
        var messagesTask = QueryMessagesByDayAsync(ids, since);
        var tasksTask = QueryTaskStatusCountsAsync(ids);
        await Task.WhenAll(runsTask, messagesTask, tasksTask);

        var rows = await runsTask;
        var messagesByDay = await messagesTask;
        var tasks = await tasksTask;

        var runsByDay = new Dictionary<DateOnly, (int Runs, int Errors, long In, long Out)>();
        var agents = new List<AgentStatDto>();
        var models = new List<ModelStatDto>();
        var errors = new List<AgentRunDto>();
        foreach (var r in rows)
        {
            switch (r.Section)
            {
                case "day":
                    runsByDay[UtcDay(r.Ts!.Value)] = (r.Runs, r.Errors, r.InputTokens, r.OutputTokens);
                    break;
                case "agent":
                    agents.Add(new(r.Key!, r.Runs, r.Errors, r.InputTokens, r.OutputTokens, r.AvgSeconds, r.MaxSeconds));
                    break;
                case "model":
                    models.Add(new(r.Key!, r.Runs, r.InputTokens, r.OutputTokens));
                    break;
                case "error":
                    errors.Add(new(r.Key!, r.ChannelId!.Value, channels[r.ChannelId.Value], r.Kind!, r.Ts!.Value, r.AvgSeconds, r.Error));
                    break;
            }
        }

        agents.Sort((a, b) =>
        {
            var cmp = (b.InputTokens + b.OutputTokens).CompareTo(a.InputTokens + a.OutputTokens);
            return cmp != 0 ? cmp : b.Runs.CompareTo(a.Runs);
        });
        models.Sort((a, b) => (b.InputTokens + b.OutputTokens).CompareTo(a.InputTokens + a.OutputTokens));
        errors.Sort((a, b) => b.StartedAt.CompareTo(a.StartedAt));

        var daily = Enumerable.Range(0, days).Select(i => DateOnly.FromDateTime(since.UtcDateTime).AddDays(i)).Select(d =>
            runsByDay.TryGetValue(d, out var r) ? new DayStatDto(d, r.Runs, r.Errors, r.In, r.Out, messagesByDay.GetValueOrDefault(d))
                : new DayStatDto(d, 0, 0, 0, 0, messagesByDay.GetValueOrDefault(d))).ToList();
        return new(days, daily, agents, models, errors, tasks);
    }

    async Task<List<AgentRunStatsRow>> QueryAgentRunStatsAsync(int[] ids, DateTimeOffset since)
    {
        await using var db = await dbf.CreateDbContextAsync();
        return await db.Database.SqlQueryRaw<AgentRunStatsRow>(
            AgentRunStatsSql,
            new Npgsql.NpgsqlParameter("since", since),
            new Npgsql.NpgsqlParameter("ids", ids)).ToListAsync();
    }

    async Task<Dictionary<DateOnly, int>> QueryMessagesByDayAsync(int[] ids, DateTimeOffset since)
    {
        await using var db = await dbf.CreateDbContextAsync();
        return (await db.Messages.AsNoTracking()
            .Where(m => m.At >= since && ids.Contains(m.ChannelId) && m.Kind != AuthorKind.System)
            .GroupBy(m => EF.Functions.DateTrunc("day", m.At, "UTC"))
            .Select(g => new { Day = g.Key, Count = g.Count() })
            .ToListAsync()).ToDictionary(x => UtcDay(x.Day), x => x.Count);
    }

    async Task<List<StatusCountDto>> QueryTaskStatusCountsAsync(int[] ids)
    {
        await using var db = await dbf.CreateDbContextAsync();
        return (await db.Tasks.AsNoTracking()
            .Where(t => ids.Contains(t.ChannelId))
            .GroupBy(t => t.Status)
            .Select(g => new { g.Key, Count = g.Count() })
            .ToListAsync()).Select(t => new StatusCountDto(t.Key, t.Count)).OrderBy(t => t.Status).ToList();
    }

    // Statistiche → Agenti: cosa fa un agente (storico dei lavori) e la sua comunicazione con persone e altri agenti
    // (suoi messaggi, @menzioni, deleghe ricevute), solo nei canali visibili (ChannelVisibility).
    public async Task<AgentLogDto> GetAgentLogAsync(string user, string agent, int days)
    {
        agent = Required(agent, 256, "field.agent");
        var since = DateTimeOffset.UtcNow.AddDays(-Math.Clamp(days, 1, 90));
        Dictionary<int, string> channels;
        await using (var db = await dbf.CreateDbContextAsync())
            channels = await ChannelVisibility.Visible(db, user).ToDictionaryAsync(c => c.Id, c => c.Name);
        if (channels.Count == 0) return new(agent, [], [], []);

        var ids = channels.Keys.ToArray();
        // @nome seguito da un carattere che non può stare in un nome (come MentionRegex): @Ricercatore non trova @RicercatoreSenior.
        var name = Regex.Escape(agent);
        // Deleghe ("→ chiedo a X:"): in ogni lingua, perché restano salvate in quella attiva quando sono state scritte.
        string mention = $"@{name}([^[:alnum:]_-]|$)",
            asked = string.Join("|", Every("agent.asks").Select(t => Regex.Escape(string.Format(t, "\u0001", "").TrimEnd()).Replace("\u0001", name)));

        var runsTask = QueryAgentRunsAsync(agent, ids, since);
        var totalsTask = QueryAgentRunTotalsAsync(agent, ids, since);
        var messagesTask = QueryAgentMessagesAsync(agent, ids, since, mention, asked);
        await Task.WhenAll(runsTask, totalsTask, messagesTask);

        var runs = await runsTask;
        var totals = await totalsTask;
        var messages = await messagesTask;
        return new(agent, totals,
            runs.Select(r => new RunLogDto(r.ChannelId, channels[r.ChannelId], r.Kind, r.StartedAt, r.Seconds, r.Error, r.Model, r.InputTokens, r.OutputTokens)).ToList(),
            messages.Select(m => new SearchHitDto(ToDto(m), channels[m.ChannelId])).ToList());
    }

    async Task<List<AgentRunEntity>> QueryAgentRunsAsync(string agent, int[] ids, DateTimeOffset since)
    {
        await using var db = await dbf.CreateDbContextAsync();
        return await db.AgentRuns.AsNoTracking()
            .Where(r => r.Agent == agent && r.StartedAt >= since && ids.Contains(r.ChannelId))
            .OrderByDescending(r => r.StartedAt).Take(200).ToListAsync();
    }

    async Task<List<RunTotalsDto>> QueryAgentRunTotalsAsync(string agent, int[] ids, DateTimeOffset since)
    {
        await using var db = await dbf.CreateDbContextAsync();
        return await db.AgentRuns.AsNoTracking()
            .Where(r => r.Agent == agent && r.StartedAt >= since && ids.Contains(r.ChannelId))
            .GroupBy(r => r.ChannelId)
            .Select(g => new RunTotalsDto(g.Key, g.Count(), g.Count(r => r.Error != null),
                g.Count(r => r.Kind == "delega"), g.Sum(r => r.InputTokens), g.Sum(r => r.OutputTokens)))
            .ToListAsync();
    }

    async Task<List<MessageEntity>> QueryAgentMessagesAsync(string agent, int[] ids, DateTimeOffset since, string mention, string asked)
    {
        await using var db = await dbf.CreateDbContextAsync();
        return await db.Messages.AsNoTracking()
            .Where(m => m.At >= since && ids.Contains(m.ChannelId) && m.Kind != AuthorKind.System
                && (m.Author == agent || Regex.IsMatch(m.Text, mention, RegexOptions.IgnoreCase) || Regex.IsMatch(m.Text, asked, RegexOptions.IgnoreCase)))
            .OrderByDescending(m => m.Id).Take(200).ToListAsync();
    }

    public async Task<List<SearchHitDto>> SearchAsync(string user, string query, int take = 50)
    {
        query = Required(query, 200, "field.search");
        await using var db = await dbf.CreateDbContextAsync();
        var visible = ChannelVisibility.Visible(db, user);
        var hits = await db.Messages
            .Where(m => m.Kind != AuthorKind.System && visible.Any(c => c.Id == m.ChannelId)
                && EF.Functions.ToTsVector("simple", m.Text).Matches(EF.Functions.WebSearchToTsQuery("simple", query)))
            .OrderByDescending(m => m.Id).Take(take)
            .Join(db.Channels, m => m.ChannelId, c => c.Id, (m, c) => new { m, c.Name })
            .ToListAsync();
        return hits.Select(h => new SearchHitDto(ToDto(h.m), h.Name)).ToList();
    }

    // Thread: la radice e le sue risposte, in ordine.
    public async Task<List<MessageDto>> GetThreadAsync(int channelId, string user, long rootId)
    {
        await using var db = await dbf.CreateDbContextAsync();
        await channelCache.EnsureAccessAsync(channelId, user);
        var list = await db.Messages.Where(m => m.ChannelId == channelId && (m.Id == rootId || m.ParentId == rootId)).OrderBy(m => m.Id).ToListAsync();
        if (list.All(m => m.Id != rootId)) throw new KeyNotFoundException(T("nf.message", rootId));
        return list.Select(ToDto).ToList();
    }

    public async Task<bool> CanAccessAsync(int channelId, string user)
    {
        await using var db = await dbf.CreateDbContextAsync();
        return await channelCache.CanAccessAsync(channelId, user);
    }

    // L'altro partecipante visto da "user" (persona o agente), null se non è un messaggio diretto.
    public static string? DirectWith(string? key, string user)
    {
        if (key is null) return null;
        var other = key.Split('|').FirstOrDefault(p => p != user) ?? user; // con sé stessi: sé stessi
        return other.StartsWith("agent:") ? other[6..] : other;
    }

    // Messaggi diretti: un canale privato con i due partecipanti come membri (stesse regole di visibilità, notifiche e
    // non letti degli altri canali). Con un agente: l'utente è l'unico membro e l'agente è nel canale e risponde a ogni messaggio.
    public async Task<ChannelDto> OpenDirectAsync(string user, string with)
    {
        with = Required(with, 256, "field.recipient");
        var agent = settings.Get().EnabledAgentNames().FirstOrDefault(a => a.Equals(with.TrimStart('@'), StringComparison.OrdinalIgnoreCase));
        await using var db = await dbf.CreateDbContextAsync();
        string key;
        if (agent is not null) key = $"{user}|agent:{agent}";
        else
        {
            var person = await db.Users.Where(u => u.UserName == with).Select(u => u.UserName).FirstOrDefaultAsync()
                ?? throw new ArgumentException(T("nf.user", with));
            key = string.Join('|', new[] { user, person! }.Distinct().Order(StringComparer.Ordinal));
        }
        var existing = await db.Channels.FirstOrDefaultAsync(c => c.DirectKey == key);
        if (existing is null)
        {
            existing = new ChannelEntity { Name = $"dm-{Guid.NewGuid():N}"[..15], IsPrivate = true, CreatedAt = DateTimeOffset.UtcNow, CreatedBy = user, DirectKey = key };
            await using var tx = await db.Database.BeginTransactionAsync();
            db.Channels.Add(existing);
            try { await db.SaveChangesAsync(); }
            catch (DbUpdateException) // l'altro l'ha aperta nello stesso istante
            {
                await tx.RollbackAsync();
                await using var again = await dbf.CreateDbContextAsync();
                existing = await again.Channels.SingleAsync(c => c.DirectKey == key);
                return new(existing.Id, existing.Name, true, existing.CreatedBy, With: DirectWith(key, user));
            }
            foreach (var member in key.Split('|').Where(p => !p.StartsWith("agent:")))
                db.ChannelMembers.Add(new() { ChannelId = existing.Id, UserName = member, AddedAt = DateTimeOffset.UtcNow });
            if (agent is not null) db.ChannelAgents.Add(new() { ChannelId = existing.Id, AgentName = agent, AddedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
            await tx.CommitAsync();
            channelCache.Invalidate(existing.Id); // letto a metà (canale senza membri) mentre la transazione era aperta
        }
        return new(existing.Id, existing.Name, true, existing.CreatedBy, With: DirectWith(key, user));
    }

    // Per scegliere a chi scrivere: solo persone che l'utente vede già nei suoi canali (niente elenco completo degli utenti).
    public async Task<List<string>> GetPeopleAsync(string user)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var visible = ChannelVisibility.Visible(db, user);
        var authors = db.Messages.Where(m => m.Kind == AuthorKind.User && visible.Any(c => c.Id == m.ChannelId)).Select(m => m.Author);
        var members = db.ChannelMembers.Where(m => visible.Any(c => c.Id == m.ChannelId)).Select(m => m.UserName);
        return await authors.Union(members).Where(n => n != user).OrderBy(n => n).ToListAsync();
    }

    public async Task<ChannelDto> CreateChannelAsync(string name, string user, bool isPrivate = false)
    {
        name = Regex.Replace(Required(name, 50, "field.channelName").ToLowerInvariant(), @"\s+", "-");
        await using var db = await dbf.CreateDbContextAsync();
        if (await db.Channels.FirstOrDefaultAsync(c => c.Name == name) is { } existing)
        {
            if (await channelCache.CanAccessAsync(existing.Id, user)) return new(existing.Id, existing.Name, existing.IsPrivate, existing.CreatedBy);
            throw new ArgumentException(T("ws.channelNameTaken"));
        }
        var c = new ChannelEntity { Name = name, IsPrivate = isPrivate, CreatedAt = DateTimeOffset.UtcNow, CreatedBy = user };
        await using (var tx = await db.Database.BeginTransactionAsync()) // canale privato e creatore-membro insieme, o niente
        {
            db.Channels.Add(c);
            await db.SaveChangesAsync();
            if (isPrivate) db.ChannelMembers.Add(new() { ChannelId = c.Id, UserName = user, AddedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
            await tx.CommitAsync();
        }
        channelCache.Invalidate(c.Id);
        var dto = new ChannelDto(c.Id, c.Name, c.IsPrivate, c.CreatedBy);
        bus.Publish(new("channel", c.Id, Channel: dto));
        await PostAsync(c.Id, "Sistema", AuthorKind.System, T(isPrivate ? "sys.createdPrivateChannel" : "sys.createdChannel", user));
        return dto;
    }

    // Membri: per un canale pubblico la lista è vuota (lo vedono tutti); per un privato solo i membri possono aggiungerne.
    public async Task<List<string>> GetMembersAsync(int channelId, string user)
    {
        await using var db = await dbf.CreateDbContextAsync();
        await channelCache.EnsureAccessAsync(channelId, user);
        return await db.ChannelMembers.Where(m => m.ChannelId == channelId).OrderBy(m => m.UserName).Select(m => m.UserName).ToListAsync();
    }

    public async Task AddMemberAsync(int channelId, string user, string newMember)
    {
        newMember = Required(newMember, 256, "field.user");
        await using var db = await dbf.CreateDbContextAsync();
        await channelCache.EnsureAccessAsync(channelId, user);
        var channel = await db.Channels.SingleAsync(c => c.Id == channelId);
        if (!channel.IsPrivate) throw new ArgumentException(T("ws.channelIsPublic"));
        if (channel.DirectKey is not null) throw new ArgumentException(T("ws.dmIsForTwo"));
        if (!await db.Users.AnyAsync(u => u.UserName == newMember)) throw new ArgumentException(T("nf.user", newMember));
        if (await db.ChannelMembers.AnyAsync(m => m.ChannelId == channelId && m.UserName == newMember)) return;
        db.ChannelMembers.Add(new() { ChannelId = channelId, UserName = newMember, AddedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();
        channelCache.Invalidate(channelId);
        bus.Publish(new("channel", channelId, Channel: new(channel.Id, channel.Name, true, channel.CreatedBy))); // il nuovo membro lo vede comparire
        await PostAsync(channelId, "Sistema", AuthorKind.System, T("sys.addedMember", user, newMember));
    }

    // Chi ha creato il canale toglie gli altri; ognuno può uscire da solo. Il creatore resta (altrimenti nessuno sceglie più gli agenti).
    public async Task RemoveMemberAsync(int channelId, string user, string member)
    {
        member = Required(member, 256, "field.user");
        await using var db = await dbf.CreateDbContextAsync();
        await channelCache.EnsureAccessAsync(channelId, user);
        var channel = await db.Channels.SingleAsync(c => c.Id == channelId);
        if (channel.DirectKey is not null) throw new ArgumentException(T("ws.cannotLeaveDm"));
        if (member == channel.CreatedBy) throw new ArgumentException(T("ws.cannotRemoveCreator"));
        if (member != user && user != channel.CreatedBy) throw new UnauthorizedAccessException(T("ws.onlyCreatorRemoves"));
        if (await db.ChannelMembers.Where(m => m.ChannelId == channelId && m.UserName == member).ExecuteDeleteAsync() == 0)
            throw new ArgumentException(T("ws.notMember", member));
        channelCache.Invalidate(channelId); // prima dell'evento e del messaggio: chi è uscito non deve più riceverli
        bus.Publish(new("members", channelId));
        await PostAsync(channelId, "Sistema", AuthorKind.System, member == user ? T("sys.leftChannel", user) : T("sys.removedMember", user, member));
    }

    public async Task<List<MessageDto>> GetMessagesAsync(int channelId, string user, int take = ChannelCache.RecentWindow)
    {
        await channelCache.EnsureAccessAsync(channelId, user);
        return [.. await RecentAsync(channelId, take)];
    }

    // Pagina Canali: le ultime `roots` conversazioni (messaggi fuori dai thread) con le loro risposte; before = Id della radice
    // più vecchia già mostrata, per "Messaggi precedenti". La prima pagina esce dalla cache se la finestra la contiene tutta:
    // le risposte hanno Id maggiore della radice, quindi una radice nella finestra ha lì anche tutte le sue risposte.
    const int RepliesPerConversation = 100; // come il tetto di GetThreadAsync

    public async Task<List<MessageDto>> GetConversationsAsync(int channelId, string user, int roots, long? before = null)
    {
        roots = Math.Clamp(roots, 1, 50);
        await channelCache.EnsureAccessAsync(channelId, user);
        if (before is null)
        {
            var recent = await RecentAsync(channelId, ChannelCache.RecentWindow);
            var ids = recent.Where(m => m.ParentId is null).Select(m => m.Id).TakeLast(roots).ToHashSet();
            if (ids.Count == roots || recent.Count < ChannelCache.RecentWindow) // finestra = canale intero, oppure abbastanza radici
                return recent.Where(m => ids.Contains(m.ParentId ?? m.Id)).ToList();
        }
        await using var db = await dbf.CreateDbContextAsync();
        var page = await db.Messages.Where(m => m.ChannelId == channelId && m.ParentId == null && (before == null || m.Id < before))
            .OrderByDescending(m => m.Id).Take(roots).Select(m => m.Id).ToListAsync();
        // Le radici sempre; di ogni thread le 100 risposte più recenti (LATERAL JOIN per radice): un thread enorme non toglie
        // le risposte agli altri, né le conversazioni più nuove alla pagina.
        var heads = await db.Messages.Where(m => page.Contains(m.Id)).ToListAsync();
        var replies = await db.Messages.Where(r => page.Contains(r.Id))
            .SelectMany(r => db.Messages.Where(x => x.ParentId == r.Id).OrderByDescending(x => x.Id).Take(RepliesPerConversation)).ToListAsync();
        return heads.Concat(replies).OrderBy(m => m.Id).Select(ToDto).ToList();
    }

    Task<IReadOnlyList<MessageDto>> RecentAsync(int channelId, int take) =>
        channelCache.RecentAsync(channelId, take, db => LatestAsync(db, channelId, ChannelCache.RecentWindow));

    // Replay dopo una disconnessione: fino a replayHorizon messaggi dopo afterId; oltre, Reset e il client ricarica.
    public async Task<ReplayDto> GetMessagesSinceAsync(int channelId, string user, long afterId)
    {
        await using var db = await dbf.CreateDbContextAsync();
        await channelCache.EnsureAccessAsync(channelId, user);
        var list = await db.Messages.Where(m => m.ChannelId == channelId && m.Id > afterId).OrderBy(m => m.Id).Take(replayHorizon + 1).ToListAsync();
        return list.Count > replayHorizon ? new([], Reset: true) : new(list.Select(ToDto).ToList(), Reset: false);
    }

    public async Task<MessageDto> PostUserMessageAsync(int channelId, string user, string text, string? clientId = null, long? parentId = null)
    {
        text = Required(text, 4000, "field.message");
        if (clientId is { Length: > 64 }) throw new ArgumentException(T("field.tooLong", "ClientId", 64));
        await using (var db = await dbf.CreateDbContextAsync())
        {
            await channelCache.EnsureAccessAsync(channelId, user);
            if (parentId is { } p)
                // Un solo livello: rispondere a una risposta vuol dire rispondere nel suo thread.
                parentId = await db.Messages.Where(m => m.Id == p && m.ChannelId == channelId).Select(m => (long?)(m.ParentId ?? m.Id)).FirstOrDefaultAsync()
                    ?? throw new ArgumentException(T("ws.messageNotInChannel", p));
        }
        return await PostAsync(channelId, user, AuthorKind.User, text, 0, clientId, parentId);
    }

    public async Task<MessageDto> PostAsync(int channelId, string author, AuthorKind kind, string text, int depth = 0, string? clientId = null, long? parentId = null)
    {
        MessageDto dto;
        var gate = channelLocks.GetOrAdd(channelId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync();
        try
        {
            await using var db = await dbf.CreateDbContextAsync();
            if (await channelCache.GetAsync(channelId) is null) throw new KeyNotFoundException(T("nf.channel", channelId));
            // Idempotenza: stesso (canale, autore, ClientId) -> stesso messaggio, nessun nuovo evento, nessuna nuova menzione.
            if (clientId != null && await db.Messages.FirstOrDefaultAsync(m => m.ChannelId == channelId && m.Author == author && m.ClientId == clientId) is { } dup)
                return ToDto(dup);
            var m = new MessageEntity { ChannelId = channelId, Author = author, Kind = kind, Text = text.Trim(), At = DateTimeOffset.UtcNow, ClientId = clientId, ParentId = parentId };
            db.Messages.Add(m);
            if (kind != AuthorKind.System)
            {
                foreach (var handle in ExtractMentionHandles(m.Text))
                    db.MessageMentions.Add(new MessageMentionEntity { Message = m, ChannelId = channelId, Handle = handle });
            }
            await db.SaveChangesAsync();
            dto = ToDto(m);
            await channelCache.AppendAsync(dto); // prima dell'evento: chi ricarica dopo averlo ricevuto lo trova già
            bus.Publish(new("message", channelId, Message: dto));
        }
        finally { gate.Release(); }

        if (kind != AuthorKind.System && depth < MaxMentionDepth)
        {
            // Rispondono solo gli agenti del canale; a una persona che menziona un agente assente si spiega perché tace.
            var inChannel = await ChannelAgentNamesAsync(channelId);
            // Risposta di una persona nel thread di un task che l'agente le ha passato (gli serviva una decisione): l'agente riprende
            // da dove era, con la risposta come contesto. Un task finito o fallito non si riapre: il suo risultato resta.
            string? resumed = null;
            if (kind == AuthorKind.User && parentId is { } thread)
            {
                await using var db = await dbf.CreateDbContextAsync();
                if (await db.Tasks.AsNoTracking().FirstOrDefaultAsync(t => t.MessageId == thread) is { } task && await TryResumeTaskAsync(task, inChannel, thread))
                    resumed = task.Agent;
            }
            // Se la risposta ha appena ripreso un task di quell'agente, il task basta: niente seconda risposta di chat.
            if (kind == AuthorKind.User && await DirectAgentAsync(channelId) is { } direct && inChannel.Contains(direct, StringComparer.OrdinalIgnoreCase)
                && !direct.Equals(resumed, StringComparison.OrdinalIgnoreCase) && !Mentions(text).Contains(direct, StringComparer.OrdinalIgnoreCase))
                await EnqueueOrTellAsync(new(channelId, direct, null, depth + 1, parentId, dto.Id), kind); // in un messaggio diretto con un agente non serve la @menzione
            foreach (var agent in Mentions(text).Where(a => !a.Equals(author, StringComparison.OrdinalIgnoreCase) && !a.Equals(resumed, StringComparison.OrdinalIgnoreCase)))
            {
                if (inChannel.Contains(agent, StringComparer.OrdinalIgnoreCase)) await EnqueueOrTellAsync(new(channelId, agent, null, depth + 1, parentId, dto.Id), kind);
                else if (kind == AuthorKind.User)
                    await PostAsync(channelId, "Sistema", AuthorKind.System, T("sys.agentNotInChannel", agent), parentId: parentId);
            }
        }
        return dto;
    }

    // Coda degli agenti piena: alla persona che ha scritto si dice che l'agente non risponderà, invece di tacere.
    async Task EnqueueOrTellAsync(AgentJob job, AuthorKind kind)
    {
        if (!queue.Enqueue(job) && kind == AuthorKind.User)
            await PostAsync(job.ChannelId, "Sistema", AuthorKind.System, T("sys.agentQueueFull", job.Agent), parentId: job.ParentId);
    }

    // Task passato a una persona (Da fare, non di un agente, con il suo agente ancora nel canale): torna all'agente e riparte.
    // Condizionato: se un'altra risposta l'ha appena ridato all'agente (o il worker l'ha preso), non lo rimettiamo in coda due volte.
    // Vero se il task era in attesa di questa persona (anche se un'altra risposta l'ha appena rimesso in coda).
    async Task<bool> TryResumeTaskAsync(TaskEntity task, IReadOnlyCollection<string> inChannel, long? thread)
    {
        if (task.Agent is null || task.Status != WorkStatus.Todo || task.AssigneeIsAgent || !inChannel.Contains(task.Agent, StringComparer.OrdinalIgnoreCase)) return false;
        await using var db = await dbf.CreateDbContextAsync();
        var now = DateTimeOffset.UtcNow;
        if (await db.Tasks.Where(x => x.Id == task.Id && x.Status == WorkStatus.Todo && !x.AssigneeIsAgent).ExecuteUpdateAsync(u => u
                .SetProperty(x => x.Assignee, task.Agent).SetProperty(x => x.AssigneeIsAgent, true)
                .SetProperty(x => x.Status, WorkStatus.Todo).SetProperty(x => x.UpdatedAt, now)) > 0)
        {
            task.Assignee = task.Agent; task.AssigneeIsAgent = true; task.UpdatedAt = now;
            bus.Publish(new("task", task.ChannelId, Task: ToDto(task)));
            queue.Enqueue(new(task.ChannelId, task.Agent, task.Id, 0, thread));
        }
        return true;
    }

    async Task<string?> DirectAgentAsync(int channelId) =>
        (await channelCache.GetAsync(channelId))?.DirectKey?.Split("|agent:") is [_, var agent] ? agent : null;

    public Task<List<string>> GetAgentsAsync() => Task.FromResult(settings.Get().EnabledAgentNames().ToList());
    public Task<Dictionary<string, string>> GetAgentIconsAsync() => Task.FromResult(icons.For(settings.Get().LocalAgents.Where(a => a.Enabled)));

    // Memoria del canale vista dalle persone: chi vede il canale la consulta e carica documenti;
    // cancella chi ha creato l'elemento o il canale.
    public async Task<List<MemoryDto>> GetChannelMemoryAsync(int channelId, string user)
    {
        await channelCache.EnsureAccessAsync(channelId, user);
        return await memory.ListChannelAsync(channelId);
    }

    // Ricerca per significato nella memoria del canale (documenti e note), per chi vede il canale.
    public async Task<List<MemoryHit>> SearchChannelMemoryAsync(int channelId, string user, string query, int take)
    {
        await channelCache.EnsureAccessAsync(channelId, user);
        return await memory.SearchAsync("", channelId, Required(query, 500, "field.search"), take); // agente "": solo la memoria del canale
    }

    public async Task<int> UploadDocumentAsync(int channelId, string user, string fileName, string text)
    {
        await channelCache.EnsureAccessAsync(channelId, user);
        var chunks = await memory.AddDocumentAsync(channelId, fileName, text, user);
        await PostAsync(channelId, "Sistema", AuthorKind.System, T("sys.uploadedDocument", user, fileName));
        return chunks;
    }

    public async Task DeleteChannelMemoryAsync(int channelId, string user, long memoryId, string? sourceId)
    {
        await using var db = await dbf.CreateDbContextAsync();
        await channelCache.EnsureAccessAsync(channelId, user);
        var owner = await db.Channels.Where(c => c.Id == channelId).Select(c => c.CreatedBy).SingleAsync();
        var author = await db.Memories.Where(m => m.ChannelId == channelId && (sourceId != null ? m.SourceId == sourceId : m.Id == memoryId))
            .Select(m => m.CreatedBy).FirstOrDefaultAsync() ?? throw new KeyNotFoundException(T("ws.memoryNotFound"));
        if (author != user && owner != user) throw new UnauthorizedAccessException(T("ws.memoryDeleteDenied"));
        if (sourceId != null) await memory.DeleteDocumentAsync(channelId, sourceId); else await memory.DeleteChannelMemoryAsync(channelId, memoryId);
    }

    // Agenti del canale ancora abilitati nelle impostazioni (autorità interna: menzioni, task, deleghe).
    public async Task<List<string>> ChannelAgentNamesAsync(int channelId)
    {
        var chosen = (await channelCache.GetAsync(channelId))?.Agents ?? [];
        var enabled = settings.Get().EnabledAgentNames().ToList();
        return chosen.Select(n => enabled.FirstOrDefault(e => e.Equals(n, StringComparison.OrdinalIgnoreCase))).OfType<string>().ToList();
    }

    // L'utente può raggiungere l'agente: almeno un canale che vede lo contiene (la stessa regola di una @menzione).
    // Per autorizzare si legge dal database, non dalla cache: un membro appena tolto non deve passare.
    public async Task<bool> CanReachAgentAsync(string user, string agentName)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var name = agentName.ToLowerInvariant();
        return await db.ChannelAgents.AnyAsync(a => a.AgentName.ToLower() == name
            && ChannelVisibility.Visible(db, user).Any(c => c.Id == a.ChannelId));
    }

    public async Task<ChannelAgentsDto> GetChannelAgentsAsync(int channelId, string user)
    {
        var owner = (await channelCache.EnsureAccessAsync(channelId, user)).CreatedBy;
        var agents = await ChannelAgentNamesAsync(channelId);
        var available = settings.Get().EnabledAgentNames().Where(n => !agents.Contains(n, StringComparer.OrdinalIgnoreCase)).ToList();
        return new(agents, available, owner == user);
    }

    // Solo chi ha creato il canale sceglie i suoi agenti.
    public async Task AddChannelAgentAsync(int channelId, string user, string agent)
    {
        await using var db = await dbf.CreateDbContextAsync();
        await EnsureOwnerAsync(channelId, user);
        var name = settings.Get().EnabledAgentNames().FirstOrDefault(a => a.Equals(agent?.Trim().TrimStart('@'), StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException(T("ws.agentNotFound", agent));
        // Senza maiuscole, come RemoveChannelAgentAsync e ChannelAgentNamesAsync: un agente rinominato solo nelle maiuscole
        // non si aggiunge due volte. ON CONFLICT: due aggiunte contemporanee (doppio clic, due audit) non diventano un 500.
        var lower = name.ToLowerInvariant(); // come lower() di Postgres, qualunque sia la cultura del server
        if (await db.ChannelAgents.AnyAsync(a => a.ChannelId == channelId && a.AgentName.ToLower() == lower)) return;
        var now = DateTimeOffset.UtcNow;
        if (await db.Database.ExecuteSqlInterpolatedAsync(
                $"""INSERT INTO "ChannelAgents" ("ChannelId", "AgentName", "AddedAt") VALUES ({channelId}, {name}, {now}) ON CONFLICT DO NOTHING""") == 0) return;
        channelCache.Invalidate(channelId);
        bus.Publish(new("agents", channelId));
        await PostAsync(channelId, "Sistema", AuthorKind.System, T("sys.addedAgent", user, name));
    }

    public async Task RemoveChannelAgentAsync(int channelId, string user, string agent)
    {
        await using var db = await dbf.CreateDbContextAsync();
        await EnsureOwnerAsync(channelId, user);
        var removed = await db.ChannelAgents.Where(a => a.ChannelId == channelId && a.AgentName.ToLower() == agent.Trim().ToLower()).ExecuteDeleteAsync();
        if (removed == 0) return;
        channelCache.Invalidate(channelId);
        bus.Publish(new("agents", channelId));
        await PostAsync(channelId, "Sistema", AuthorKind.System, T("sys.removedAgent", user, agent.Trim()));
    }

    // Solo chi ha creato il canale (es. l'audit, che vi aggiunge agenti): ArgumentException/KeyNotFound come AddChannelAgentAsync.
    public Task EnsureChannelOwnerAsync(int channelId, string user) => EnsureOwnerAsync(channelId, user);

    async Task EnsureOwnerAsync(int channelId, string user)
    {
        if ((await channelCache.EnsureAccessAsync(channelId, user)).CreatedBy != user)
            throw new UnauthorizedAccessException(T("ws.onlyCreatorAgents"));
    }

    // Contesto che ricevono gli agenti (autorità interna): l'eventuale riassunto della parte vecchia + gli ultimi 30 messaggi.
    public async Task<string> TranscriptAsync(int channelId)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var sb = new StringBuilder();
        if (await memory.LatestSummaryAsync(channelId) is { } summary)
            sb.AppendLine(T("ctx.summary")).AppendLine(summary.Text).AppendLine().AppendLine(T("ctx.recent"));
        foreach (var m in await LatestAsync(db, channelId, 30)) sb.AppendLine($"[{m.Author}]: {m.Text}");
        return sb.ToString();
    }

    // Per gli strumenti nativi degli agenti (autorità interna, sempre sul canale in cui l'agente lavora).
    public async Task<MessageDto?> MessageAsync(int channelId, long id)
    {
        await using var db = await dbf.CreateDbContextAsync();
        return await db.Messages.FirstOrDefaultAsync(m => m.Id == id && m.ChannelId == channelId) is { } m ? ToDto(m) : null;
    }

    public async Task<List<MessageDto>> LatestMessagesAsync(int channelId, int take)
    {
        await using var db = await dbf.CreateDbContextAsync();
        return await LatestAsync(db, channelId, take);
    }

    public async Task<List<MessageDto>> SearchMessagesAsync(int channelId, string query, int take)
    {
        // Stessa espressione dell'indice GIN (to_tsvector('simple', "Text")) e di SearchAsync: niente ILIKE '%…%' riga per riga.
        // Ogni parola vale anche come prefisso ("deploy" trova "deployment"), così la ricerca degli agenti resta tollerante.
        var tsQuery = PrefixTsQuery(query);
        if (tsQuery is null) return [];
        await using var db = await dbf.CreateDbContextAsync();
        var hits = await db.Messages.AsNoTracking()
            .Where(m => m.ChannelId == channelId && EF.Functions.ToTsVector("simple", m.Text).Matches(EF.Functions.ToTsQuery("simple", tsQuery)))
            .OrderByDescending(m => m.Id).Take(Math.Clamp(take, 1, 100)).ToListAsync();
        return hits.AsEnumerable().Reverse().Select(ToDto).ToList();
    }

    // "Fonti  sul-tema!" → "fonti:* & sul:* & tema:*": al massimo 6 parole, solo lettere e cifre (nessun operatore tsquery dall'input).
    public static string? PrefixTsQuery(string? query)
    {
        var words = TsWordRegex().Matches(query ?? "").Select(m => m.Value.ToLowerInvariant()).Distinct().Take(6).ToList();
        return words.Count == 0 ? null : string.Join(" & ", words.Select(w => w + ":*"));
    }

    public async Task<List<TaskDto>> TasksForAgentsAsync(int channelId)
    {
        await using var db = await dbf.CreateDbContextAsync();
        return (await db.Tasks.Where(t => t.ChannelId == channelId).OrderBy(t => t.Id).ToListAsync()).Select(ToDto).ToList();
    }

    // Un agente affida lavoro a un altro agente del canale. Limite ai task aperti creati da agenti: niente catene infinite.
    public async Task<TaskDto?> CreateTaskByAgentAsync(int channelId, string agent, string title, string description, string assignee, int maxOpen)
    {
        title = Required(title, 200, "field.title");
        description = (description ?? "").Trim();
        if (description.Length > 4000) description = description[..4000];
        var agents = settings.Get().EnabledAgentNames().ToHashSet(StringComparer.OrdinalIgnoreCase);
        await using var db = await dbf.CreateDbContextAsync();
        var open = await db.Tasks.CountAsync(t => t.ChannelId == channelId && t.Status != WorkStatus.Done && t.Status != WorkStatus.Failed && t.Status != WorkStatus.Closed);
        var openByAgents = (await db.Tasks.Where(t => t.ChannelId == channelId && t.Status != WorkStatus.Done && t.Status != WorkStatus.Failed && t.Status != WorkStatus.Closed)
            .Select(t => t.CreatedBy).ToListAsync()).Count(agents.Contains);
        if (openByAgents >= maxOpen) return null;
        var t = new TaskEntity
        {
            ChannelId = channelId, Title = title, Description = description, Assignee = assignee, AssigneeIsAgent = true, Agent = assignee,
            Status = WorkStatus.Todo, CreatedBy = agent, UpdatedAt = DateTimeOffset.UtcNow,
        };
        db.Tasks.Add(t);
        await db.SaveChangesAsync();
        var dto = ToDto(t);
        bus.Publish(new("task", channelId, Task: dto));
        await PostAsync(channelId, "Sistema", AuthorKind.System, T("sys.agentCreatedTask", agent, t.Id, title, assignee));
        queue.Enqueue(new(channelId, assignee, t.Id, 0));
        return dto;
    }

    // "Crea task dal messaggio": il task punta al messaggio (radice del thread) e lo prende l'agente menzionato,
    // o l'unico agente del canale; senza agenti resta da assegnare. Un messaggio ha al massimo un task.
    public async Task<TaskDto> CreateTaskFromMessageAsync(int channelId, long messageId, string user)
    {
        await using var db = await dbf.CreateDbContextAsync();
        await channelCache.EnsureAccessAsync(channelId, user);
        var m = await db.Messages.FirstOrDefaultAsync(x => x.Id == messageId && x.ChannelId == channelId && x.Kind != AuthorKind.System)
            ?? throw new KeyNotFoundException(T("nf.message", messageId));
        if (m.ParentId is { } root) m = await db.Messages.SingleAsync(x => x.Id == root); // il task è della richiesta, non di una risposta
        if (await db.Tasks.FirstOrDefaultAsync(t => t.MessageId == m.Id) is { } existing) return ToDto(existing);
        var inChannel = await ChannelAgentNamesAsync(channelId);
        var agent = Mentions(m.Text).FirstOrDefault(a => inChannel.Contains(a, StringComparer.OrdinalIgnoreCase)) ?? (inChannel.Count == 1 ? inChannel[0] : null);
        if (await AddMessageTaskAsync(db, m, m.Author, agent, null, messageId) is { } created) return created;
        await using var again = await dbf.CreateDbContextAsync(); // l'ha creato qualcun altro nello stesso istante
        return ToDto(await again.Tasks.SingleAsync(t => t.MessageId == m.Id));
    }

    // "Come task": il messaggio non attiva le @menzioni (risponderebbe due volte), il task lo fa partire.
    public async Task<TaskDto> SendAsTaskAsync(int channelId, string user, string text)
    {
        text = Required(text, 4000, "field.message");
        await channelCache.EnsureAccessAsync(channelId, user);
        var posted = await PostAsync(channelId, user, AuthorKind.User, text, NoMentions);
        return await CreateTaskFromMessageAsync(channelId, posted.Id, user);
    }

    // L'agente ha deciso che la richiesta è un lavoro vero: lo prende come task (chi ha chiesto ne resta l'autore).
    public async Task<TaskDto?> TakeAsTaskAsync(int channelId, string agent, long messageId, string plan)
    {
        await using var db = await dbf.CreateDbContextAsync();
        if (await db.Messages.FirstOrDefaultAsync(x => x.Id == messageId && x.ChannelId == channelId) is not { } m) return null;
        if (m.ParentId is { } root) m = await db.Messages.SingleAsync(x => x.Id == root);
        if (await db.Tasks.AnyAsync(t => t.MessageId == m.Id)) return null;
        return await AddMessageTaskAsync(db, m, m.Author, agent, plan, messageId);
    }

    // null = un'altra richiesta ha creato il task di questo messaggio nello stesso istante (indice unico su MessageId).
    // requestId: il messaggio da cui nasce il task (m, o una risposta nel suo thread): le domande a cui si è già risposto passano al task.
    async Task<TaskDto?> AddMessageTaskAsync(AppDb db, MessageEntity m, string createdBy, string? agent, string? plan, long requestId)
    {
        var firstLine = m.Text.ReplaceLineEndings("\n").Split('\n')[0].Trim();
        var t = new TaskEntity
        {
            ChannelId = m.ChannelId, Title = firstLine.Length > 120 ? firstLine[..120] + "…" : firstLine, Description = m.Text,
            Assignee = agent, AssigneeIsAgent = agent is not null, Agent = agent, MessageId = m.Id,
            Status = WorkStatus.Todo, CreatedBy = createdBy, UpdatedAt = DateTimeOffset.UtcNow,
        };
        db.Tasks.Add(t);
        try { await db.SaveChangesAsync(); }
        catch (DbUpdateException e) when (e.InnerException is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation }) { return null; }
        // Prima della coda: le scelte stanno nel thread della card, il task le legge da CardAnswersForTaskAsync (anche per il piano).
        // Il task è già salvato: se il collegamento non riesce parte lo stesso, senza le scelte.
        if (agent is not null)
        {
            try
            {
                await db.ActionCards.Where(c => c.ChannelId == m.ChannelId && (c.RequestId == requestId || c.RequestId == m.Id) && c.TaskId == null
                        && c.AnsweredBy != null && c.ApprovalState == null && c.Author.ToLower() == agent.ToLower())
                    .ExecuteUpdateAsync(u => u.SetProperty(c => c.TaskId, t.Id));
            }
            catch (Exception ex) { log.LogWarning(ex, "Task {Task}: le scelte fatte sulle card della richiesta {Message} non sono state collegate", t.Id, requestId); }
        }
        var dto = ToDto(t);
        bus.Publish(new("task", m.ChannelId, Task: dto));
        if (agent is not null)
        {
            // Prima in coda: se la conferma non si pubblica il task parte lo stesso. La conferma va nel thread della richiesta.
            queue.Enqueue(new(m.ChannelId, agent, t.Id, 0, m.Id));
            await PostAsync(m.ChannelId, agent, AuthorKind.Agent, T("agent.takesTask", t.Id) + (string.IsNullOrWhiteSpace(plan) ? "" : $"\n{plan.Trim()}"), NoMentions, parentId: m.Id);
        }
        return dto;
    }

    // L'agente ha bisogno di una decisione (o gli è stato chiesto di far controllare il lavoro): il task passa a chi l'ha chiesto.
    // Se l'ha chiesto un agente non c'è nessuno a cui passarlo (e un "Da fare" di un agente nessuno lo rimette in coda):
    // il task fallisce con la nota. Restituisce true se è passato a una persona.
    public async Task<bool> HandToRequesterAsync(int taskId, string note)
    {
        await using var db = await dbf.CreateDbContextAsync();
        if (await db.Tasks.FindAsync(taskId) is not { } t) return false;
        if (settings.Get().EnabledAgentNames().Contains(t.CreatedBy, StringComparer.OrdinalIgnoreCase))
        {
            await SaveStatusAsync(db, t, WorkStatus.Failed, note);
            return false;
        }
        t.Assignee = t.CreatedBy; t.AssigneeIsAgent = false;
        await SaveStatusAsync(db, t, WorkStatus.Todo, note);
        return true;
    }

    // Conversazione del task (thread della richiesta), per il prompt dell'agente.
    public async Task<string> ThreadTranscriptAsync(long rootId)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var sb = new StringBuilder();
        foreach (var m in await db.Messages.Where(m => m.Id == rootId || m.ParentId == rootId).OrderBy(m => m.Id).Take(100).ToListAsync())
            sb.AppendLine($"[{m.Author}]: {m.Text}");
        return sb.ToString();
    }

    public async Task<List<TaskDto>> GetTasksAsync(int channelId, string user)
    {
        await using var db = await dbf.CreateDbContextAsync();
        await channelCache.EnsureAccessAsync(channelId, user);
        return (await db.Tasks.Where(t => t.ChannelId == channelId).OrderBy(t => t.Id).ToListAsync()).Select(ToDto).ToList();
    }

    // I passi del flusso da cui nasce il task (FlowStore.RunAsync), null per ogni altro task.
    public async Task<IReadOnlyList<Subtask>?> FlowPlanAsync(int taskId, CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var plan = await db.Tasks.Where(t => t.Id == taskId).Select(t => t.FlowPlan).FirstOrDefaultAsync(ct);
        return plan is null ? null : JsonSerializer.Deserialize<List<Subtask>>(plan);
    }

    // I passi del flusso già riusciti, se il task riprende dopo essersi fermato su una persona (vuoto = niente da riusare).
    public async Task<IReadOnlyList<SubtaskResult>> FlowResultsAsync(int taskId, CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var results = await db.Tasks.Where(t => t.Id == taskId).Select(t => t.FlowResults).FirstOrDefaultAsync(ct);
        return results is null ? [] : JsonSerializer.Deserialize<List<SubtaskResult>>(results) ?? [];
    }

    // Aggiunge un passo riuscito. In una sola istruzione: i passi di una fase finiscono in parallelo e non devono sovrascriversi.
    public async Task AddFlowResultAsync(int taskId, SubtaskResult result, CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var json = JsonSerializer.Serialize(new[] { result });
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""UPDATE "Tasks" SET "FlowResults" = COALESCE("FlowResults", '[]'::jsonb) || {json}::jsonb WHERE "Id" = {taskId}""", ct);
    }

    // flow: i passi di un flusso riutilizzabile, che diventano il piano fisso del task.
    public async Task<TaskDto> CreateTaskAsync(int channelId, NewTaskRequest req, string user, IReadOnlyList<Subtask>? flow = null)
    {
        var title = Required(req.Title, 200, "field.title");
        var description = (req.Description ?? "").Trim();
        if (description.Length > 4000) throw new ArgumentException(T("field.tooLong", T("field.description"), 4000));
        string? assignee = null;
        var isAgent = false;
        if (req.Assignee == NewTaskRequest.Me) assignee = user;
        else if (!string.IsNullOrWhiteSpace(req.Assignee))
        {
            assignee = (await ChannelAgentNamesAsync(channelId)).FirstOrDefault(a => a.Equals(req.Assignee, StringComparison.OrdinalIgnoreCase))
                ?? throw new ArgumentException(T("ws.assigneeNotInChannel", req.Assignee));
            isAgent = true;
        }

        await using var db = await dbf.CreateDbContextAsync();
        await channelCache.EnsureAccessAsync(channelId, user);
        var t = new TaskEntity
        {
            ChannelId = channelId, Title = title, Description = description, Assignee = assignee, AssigneeIsAgent = isAgent, Agent = isAgent ? assignee : null,
            Status = WorkStatus.Todo, CreatedBy = user, UpdatedAt = DateTimeOffset.UtcNow,
            FlowPlan = flow is null ? null : JsonSerializer.Serialize(flow),
        };
        db.Tasks.Add(t);
        await db.SaveChangesAsync();
        var dto = ToDto(t);
        bus.Publish(new("task", channelId, Task: dto));
        await PostAsync(channelId, "Sistema", AuthorKind.System, assignee is null ? T("sys.createdTask", user, t.Id, title) : T("sys.createdTaskFor", user, t.Id, title, assignee));
        if (isAgent) queue.Enqueue(new(channelId, assignee!, t.Id, 0));
        return dto;
    }

    // Dall'utente: "Fatto" sui task umani, "Riapri" su qualsiasi task (un task di agente riaperto torna in coda).
    public async Task<List<TaskDto>> GetAllTasksAsync(string user)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var visible = ChannelVisibility.Visible(db, user);
        // shortcut: gli ultimi 500 aggiornati; oltre servirebbe la paginazione lato server.
        return (await db.Tasks.Where(t => visible.Any(c => c.Id == t.ChannelId)).OrderByDescending(t => t.UpdatedAt).Take(500).ToListAsync())
            .Select(ToDto).ToList();
    }

    public async Task SetStatusByUserAsync(int taskId, WorkStatus status, string user)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var t = await db.Tasks.FindAsync(taskId);
        if (t is null || !await channelCache.CanAccessAsync(t.ChannelId, user)) throw new KeyNotFoundException(T("nf.task", taskId));
        if (status == t.Status) return;
        // Il JSON dell'API accetta anche un numero qualsiasi: uno stato che non esiste non si salva.
        if (status == WorkStatus.Failed || !Enum.IsDefined(status)) throw new ArgumentException(T("ws.statusNotAllowed"));
        // Gli agenti gestiscono da soli "In corso" e "Fatto"; mentre ci lavorano il task non si sposta.
        if (t.AssigneeIsAgent && status is WorkStatus.InProgress or WorkStatus.Done) throw new ArgumentException(T("ws.agentTasksCloseThemselves"));
        if (t.AssigneeIsAgent && t.Status == WorkStatus.InProgress) throw new ArgumentException(T("ws.agentWorking", t.Assignee));
        // Scrittura condizionata allo stato letto: se nel frattempo il worker l'ha preso (StartTaskAsync), non lo sovrascriviamo.
        var observed = t.Status;
        var result = status == WorkStatus.Todo ? null : t.Result;
        var now = DateTimeOffset.UtcNow;
        var changed = await db.Tasks.Where(x => x.Id == taskId && x.Status == observed)
            .ExecuteUpdateAsync(u => u.SetProperty(x => x.Status, status).SetProperty(x => x.Result, result).SetProperty(x => x.UpdatedAt, now)
                .SetProperty(x => x.FlowResults, (string?)null)); // riaperto da una persona: il flusso si rifà da capo
        if (changed == 0)
            throw new ArgumentException(t.AssigneeIsAgent ? T("ws.agentWorking", t.Assignee) : T("ws.taskChanged"));
        t.Status = status; t.Result = result; t.UpdatedAt = now;
        bus.Publish(new("task", t.ChannelId, Task: ToDto(t)));
        var key = status switch
        {
            WorkStatus.Done => "sys.taskDone", WorkStatus.Todo => "sys.taskReopened", WorkStatus.InProgress => "sys.taskStarted",
            WorkStatus.Backlog => "sys.taskBacklog", _ => "sys.taskClosed",
        };
        await PostAsync(t.ChannelId, "Sistema", AuthorKind.System, T(key, user, t.Id));
        if (status == WorkStatus.Todo && t.AssigneeIsAgent) queue.Enqueue(new(t.ChannelId, t.Assignee!, t.Id, 0));
    }

    // Dal worker: prende il task solo se è ancora "Da fare". Aggiornamento condizionale nel DB (atomico): con più lavoratori
    // in parallelo, o più repliche, un solo job lo ottiene anche se il task è finito in coda due volte.
    public async Task<TaskDto?> StartTaskAsync(int taskId)
    {
        await using var db = await dbf.CreateDbContextAsync();
        // Solo se è ancora di un agente: un job rimasto in coda non prende un task passato a una persona (PER TE:).
        var taken = await db.Tasks.Where(t => t.Id == taskId && t.Status == WorkStatus.Todo && t.AssigneeIsAgent)
            .ExecuteUpdateAsync(u => u.SetProperty(t => t.Status, WorkStatus.InProgress).SetProperty(t => t.Result, (string?)null).SetProperty(t => t.UpdatedAt, DateTimeOffset.UtcNow));
        if (taken == 0) return null;
        var dto = ToDto(await db.Tasks.AsNoTracking().SingleAsync(t => t.Id == taskId));
        bus.Publish(new("task", dto.ChannelId, Task: dto));
        return dto;
    }

    // Dal worker, dopo HandToRequesterAsync: la risposta alla card è arrivata prima del passaggio, quando il task era ancora
    // "In corso", e quindi nessuno lo ha rimesso in coda. Torna all'agente e "In corso" in un'unica scrittura condizionata.
    // Null se non è più in attesa della persona: una risposta lo ha già rimesso in coda (ci pensa quel job) o qualcuno lo ha chiuso.
    public async Task<TaskDto?> ReclaimTaskAsync(int taskId)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var taken = await db.Tasks.Where(t => t.Id == taskId && t.Status == WorkStatus.Todo && !t.AssigneeIsAgent && t.Agent != null)
            .ExecuteUpdateAsync(u => u.SetProperty(t => t.Assignee, t => t.Agent).SetProperty(t => t.AssigneeIsAgent, true)
                .SetProperty(t => t.Status, WorkStatus.InProgress).SetProperty(t => t.Result, (string?)null).SetProperty(t => t.UpdatedAt, DateTimeOffset.UtcNow));
        if (taken == 0) return null;
        var dto = ToDto(await db.Tasks.AsNoTracking().SingleAsync(t => t.Id == taskId));
        bus.Publish(new("task", dto.ChannelId, Task: dto));
        return dto;
    }

    public async Task FinishTaskAsync(int taskId, WorkStatus status, string result)
    {
        await using var db = await dbf.CreateDbContextAsync();
        if (await db.Tasks.FindAsync(taskId) is not { } t) return;
        t.FlowResults = null; // lavoro chiuso: se si riapre, il flusso si rifà
        await SaveStatusAsync(db, t, status, result);
    }

    // All'avvio: i task rimasti "In corso" (server spento a metà) tornano "Da fare" e si rimettono in coda.
    public async Task<List<TaskEntity>> RecoverAgentTasksAsync()
    {
        await using var db = await dbf.CreateDbContextAsync();
        await db.Tasks.Where(t => t.AssigneeIsAgent && t.Status == WorkStatus.InProgress).ExecuteUpdateAsync(s => s.SetProperty(t => t.Status, WorkStatus.Todo));
        return await db.Tasks.Where(t => t.AssigneeIsAgent && t.Status == WorkStatus.Todo).OrderBy(t => t.Id).ToListAsync();
    }

    // Membri di un canale privato (null se pubblico): serve all'hub per mandare gli eventi "channel" solo a loro.
    public async Task<List<string>?> PrivateMembersAsync(int channelId) =>
        await channelCache.GetAsync(channelId) is { IsPrivate: true } c ? [.. c.Members] : null;

    async Task<TaskDto> SaveStatusAsync(AppDb db, TaskEntity t, WorkStatus status, string? result)
    {
        t.Status = status;
        t.Result = result;
        t.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();
        var dto = ToDto(t);
        bus.Publish(new("task", t.ChannelId, Task: dto));
        return dto;
    }

    static async Task<List<MessageDto>> LatestAsync(AppDb db, int channelId, int take)
    {
        var list = await db.Messages.Where(m => m.ChannelId == channelId).OrderByDescending(m => m.Id).Take(take).ToListAsync();
        return list.AsEnumerable().Reverse().Select(ToDto).ToList();
    }

    List<string> Mentions(string text)
    {
        var agents = settings.Get().EnabledAgentNames().ToList();
        return MentionRegex().Matches(text)
            .Select(m => agents.FirstOrDefault(a => a.Equals(m.Groups[1].Value, StringComparison.OrdinalIgnoreCase)))
            .OfType<string>().Distinct().ToList();
    }

    // field: chiave i18n del nome del campo.
    static string Required(string? value, int max, string field)
    {
        value = value?.Trim() ?? "";
        if (value.Length == 0) throw new ArgumentException(T("field.required", T(field)));
        if (value.Length > max) throw new ArgumentException(T("field.tooLong", T(field), max));
        return value;
    }

    static MessageDto ToDto(MessageEntity m) => new(m.Id, m.ChannelId, m.Author, m.Kind, m.Text, m.At, m.ParentId);
    static TaskDto ToDto(TaskEntity t) => new(t.Id, t.ChannelId, t.Title, t.Description, t.Assignee, t.AssigneeIsAgent, t.Status, t.Result, t.CreatedBy, t.UpdatedAt, t.MessageId, t.Agent);

    [GeneratedRegex(@"@([\p{L}\p{N}_-]+)")]
    private static partial Regex MentionRegex();

    // Estrae gli handle utente (supporta lettere, cifre, punti interni, underscore e trattini; ignora indirizzi email e punti finali).
    [GeneratedRegex(@"(?:^|[^\p{L}\p{N}_.-])@([\p{L}\p{N}_-]+(?:\.[\p{L}\p{N}_-]+)*)")]
    private static partial Regex UserMentionRegex();

    [GeneratedRegex(@"[\p{L}\p{N}]+")]
    private static partial Regex TsWordRegex();
}
