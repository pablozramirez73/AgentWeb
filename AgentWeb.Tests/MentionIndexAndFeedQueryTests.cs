using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using AgentWeb.Shared.Pages;
using AgentWeb.Shared.Workspace;
using AgentWeb.Web;
using Microsoft.AspNetCore.Components;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace AgentWeb.Tests;

// Indicizzazione delle @menzioni in scrittura, backfill in migrazione, query aggregate per canali/feed,
// risoluzione leggera dei canali per MCP e metadati senza conteggi per Task/Orchestrazioni.
public sealed class MentionIndexAndFeedQueryTests : IAsyncLifetime
{
    readonly TestApp app = new();
    HttpClient alice = null!, bob = null!;

    public async Task InitializeAsync()
    {
        await app.CreateUserAsync("alice@test.it");
        await app.CreateUserAsync("bob@test.it");
        alice = await app.LoginAsync("alice@test.it");
        bob = await app.LoginAsync("bob@test.it");
    }

    public Task DisposeAsync() { app.Dispose(); return Task.CompletedTask; }

    async Task<int> ChannelAsync(HttpClient http, string name, bool isPrivate = false) =>
        (await (await http.PostAsJsonAsync("/api/workspace/channels", new NewChannelRequest(name, isPrivate))).Content.ReadFromJsonAsync<ChannelDto>())!.Id;

    [Theory]
    [InlineData("", new string[0])]
    [InlineData("nessuna menzione qui", new string[0])]
    [InlineData("scrivi a alice@example.com per favore", new string[0])]
    [InlineData("ciao @Alice!", new[] { "alice" })]
    [InlineData("ciao @Alice e @ALICE e @bob.", new[] { "alice", "bob" })]
    [InlineData("controlla @Alice.Smith-1_2, @a_b e (@carol.99).", new[] { "alice.smith-1_2", "a_b", "carol.99" })]
    [InlineData("@mario.rossi. ", new[] { "mario.rossi" })]
    public void ExtractMentionHandles_NormalizesDeduplicatesAndHandlesEmailLocalParts(string text, string[] expected)
    {
        Assert.Equal(expected, WorkspaceStore.ExtractMentionHandles(text));
    }

    [Fact]
    public void ExtractMentionHandles_SkipsHandlesLongerThan256Chars()
    {
        var tooLong = "@" + new string('a', 257) + " @ok";
        Assert.Equal(["ok"], WorkspaceStore.ExtractMentionHandles(tooLong));
    }

    [Fact]
    public async Task PostAsync_PersistsDeduplicatedLowercaseMentions_AndSkipsSystemMessages()
    {
        var ch = await ChannelAsync(alice, "menzioni");
        var ws = app.Services.GetRequiredService<WorkspaceStore>();

        var userMsg = await ws.PostAsync(ch, "alice@test.it", AuthorKind.User, "Ehi @Bob, @BOB e @Alice.Smith-1_2. (mail bob@test.it)", WorkspaceStore.NoMentions);
        var sysMsg = await ws.PostAsync(ch, "Sistema", AuthorKind.System, "Sistema cita @bob");

        await using var db = await app.Services.GetRequiredService<IDbContextFactory<AppDb>>().CreateDbContextAsync();
        var userHandles = await db.MessageMentions.Where(m => m.MessageId == userMsg.Id).OrderBy(m => m.Handle).Select(m => m.Handle).ToListAsync();
        Assert.Equal(["alice.smith-1_2", "bob"], userHandles);
        Assert.Empty(await db.MessageMentions.Where(m => m.MessageId == sysMsg.Id).ToListAsync());
    }

    [Fact]
    public async Task Migration_BackfillsExistingNonSystemMessages_Only()
    {
        var dbName = TestDb.NewName();
        try
        {
            var opts = new DbContextOptionsBuilder<AppDb>().UseNpgsql(TestDb.ConnectionString(dbName)).Options;
            await using (var db = new AppDb(opts))
            {
                await db.Database.EnsureCreatedAsync();
            }
            // Ricreiamo il DB pulito fermandoci alla migrazione precedente a MessageMentionsIndex.
            TestDb.Drop(dbName);
            await using (var db = new AppDb(opts))
            {
                await db.GetService<IMigrator>().MigrateAsync("20261227210446_AgentVotes");
                var ch = new ChannelEntity { Name = "storico", CreatedAt = DateTimeOffset.UtcNow, CreatedBy = "alice@test.it" };
                db.Channels.Add(ch);
                await db.SaveChangesAsync();

                db.Messages.AddRange(
                    new MessageEntity { ChannelId = ch.Id, Author = "alice@test.it", Kind = AuthorKind.User, Text = "Ciao @Bob.Rossi e @bob.rossi! Scrivi a fake@domain.it", At = DateTimeOffset.UtcNow },
                    new MessageEntity { ChannelId = ch.Id, Author = "agente", Kind = AuthorKind.Agent, Text = "Pronto @a_b-1.", At = DateTimeOffset.UtcNow },
                    new MessageEntity { ChannelId = ch.Id, Author = "Sistema", Kind = AuthorKind.System, Text = "Messaggio di sistema per @bob.rossi", At = DateTimeOffset.UtcNow });
                await db.SaveChangesAsync();
            }

            await using (var db = new AppDb(opts))
            {
                await Database.MigrateAsync(db);
                var mentions = await db.MessageMentions.AsNoTracking().OrderBy(m => m.Handle).ToListAsync();
                Assert.Equal(["a_b-1", "bob.rossi"], mentions.Select(m => m.Handle));
            }
        }
        finally
        {
            TestDb.Drop(dbName);
        }
    }

    [Fact]
    public async Task ChannelsAndFeed_SupportEmailLocalPartEdgeCases_SelfMentionExclusion_AndVisibility()
    {
        const string dottedUser = "Alice.Smith-1_2@test.it";
        await app.CreateUserAsync(dottedUser);
        using var dotted = await app.LoginAsync(dottedUser);

        var pub = await ChannelAsync(alice, "pubblico");
        var priv = await ChannelAsync(alice, "privato", isPrivate: true);
        var ws = app.Services.GetRequiredService<WorkspaceStore>();

        // Menzione in chiaro e con punto finale nel canale pubblico + auto-menzione (non deve contare tra le menzioni non lette).
        var root = await ws.PostAsync(pub, "alice@test.it", AuthorKind.User, "Discussione iniziale", WorkspaceStore.NoMentions);
        await ws.PostAsync(pub, "alice@test.it", AuthorKind.User, "Puoi vedere @ALICE.SMITH-1_2.", WorkspaceStore.NoMentions, parentId: root.Id);
        await ws.PostAsync(pub, dottedUser, AuthorKind.User, "Nota per me @alice.smith-1_2", WorkspaceStore.NoMentions);

        // Menzione nel canale privato in cui dottedUser NON è membro: non deve mai apparire.
        var privRoot = await ws.PostAsync(priv, "alice@test.it", AuthorKind.User, "Segreto per @alice.smith-1_2", WorkspaceStore.NoMentions);
        await ws.PostAsync(priv, "alice@test.it", AuthorKind.User, "Risposta segreta @alice.smith-1_2", WorkspaceStore.NoMentions, parentId: privRoot.Id);

        var channels = (await dotted.GetFromJsonAsync<List<ChannelDto>>("/api/workspace/channels"))!;
        Assert.DoesNotContain(channels, c => c.Id == priv);
        var pubDto = Assert.Single(channels, c => c.Id == pub);
        Assert.Equal(2, pubDto.Unread);   // root + reply di alice (non il messaggio proprio)
        Assert.Equal(1, pubDto.Mentions); // solo la menzione di alice, non l'auto-menzione

        var feed = (await dotted.GetFromJsonAsync<List<FeedItemDto>>("/api/workspace/feed"))!;
        Assert.DoesNotContain(feed, f => f.ChannelId == priv);
        var thread = Assert.Single(feed, f => f.Root is not null && f.Root.Id == root.Id);
        Assert.Equal(1, thread.Replies);
        Assert.Equal(1, thread.Unread);
    }

    [Fact]
    public async Task Feed_LimitsToTop40ThreadsOrderedByLatestReplyId()
    {
        var ch = await ChannelAsync(alice, "molti-thread");
        var ws = app.Services.GetRequiredService<WorkspaceStore>();
        var replyIds = new List<long>();
        for (var i = 0; i < 45; i++)
        {
            var root = await ws.PostAsync(ch, "alice@test.it", AuthorKind.User, $"Thread {i} per @bob", WorkspaceStore.NoMentions);
            var reply = await ws.PostAsync(ch, "alice@test.it", AuthorKind.User, $"Risposta {i}", WorkspaceStore.NoMentions, parentId: root.Id);
            replyIds.Add(reply.Id);
        }

        var feed = (await bob.GetFromJsonAsync<List<FeedItemDto>>("/api/workspace/feed"))!;
        var threads = feed.Where(f => f.Root is not null).ToList();
        Assert.Equal(40, threads.Count);
        Assert.Equal(replyIds.OrderDescending().Take(40), threads.Select(t => t.Last.Id));
    }

    [Fact]
    public async Task ResolveVisibleChannelId_AndMetadataEndpoint_SkipMessagesAndReadCursors()
    {
        var pub = await ChannelAsync(alice, "Generale");
        var priv = await ChannelAsync(alice, "Segreto", isPrivate: true);
        var ws = app.Services.GetRequiredService<WorkspaceStore>();
        await ws.PostAsync(pub, "alice@test.it", AuthorKind.User, "Ciao @bob", WorkspaceStore.NoMentions);

        // Risoluzione MCP: case-insensitive, con o senza '#', rispetta ChannelVisibility.
        Assert.Equal(pub, await ws.ResolveVisibleChannelIdAsync("bob@test.it", "#generale"));
        Assert.Equal(pub, await ws.ResolveVisibleChannelIdAsync("bob@test.it", "GENERALE"));
        Assert.Null(await ws.ResolveVisibleChannelIdAsync("bob@test.it", "segreto"));
        Assert.Equal(priv, await ws.ResolveVisibleChannelIdAsync("alice@test.it", "segreto"));

        // Endpoint /api/workspace/channels?counts=false salta i conteggi mentre /api/workspace/channels li calcola.
        var full = (await bob.GetFromJsonAsync<List<ChannelDto>>("/api/workspace/channels"))!.Single(c => c.Id == pub);
        var meta = (await bob.GetFromJsonAsync<List<ChannelDto>>("/api/workspace/channels?counts=false"))!.Single(c => c.Id == pub);
        Assert.Equal((1, 1), (full.Unread, full.Mentions));
        Assert.Equal((0, 0), (meta.Unread, meta.Mentions));
        Assert.Equal((full.Id, full.Name, full.IsPrivate, full.CreatedBy, full.With), (meta.Id, meta.Name, meta.IsPrivate, meta.CreatedBy, meta.With));

        // Verifica SQL: né ResolveVisibleChannelIdAsync né GetChannelMetadataAsync toccano Messages, MessageMentions o ReadCursors.
        var recorder = new SqlRecorder();
        var connStr = app.Services.GetRequiredService<IDbContextFactory<AppDb>>().CreateDbContext().Database.GetConnectionString()!;
        var options = new DbContextOptionsBuilder<AppDb>().UseNpgsql(connStr).AddInterceptors(recorder).Options;
        var isolatedStore = CreateStoreWith(options);

        recorder.Commands.Clear();
        Assert.Equal(pub, await isolatedStore.ResolveVisibleChannelIdAsync("bob@test.it", "generale"));
        Assert.Single(recorder.Commands);
        Assert.DoesNotContain(recorder.Commands, sql => sql.Contains("\"Messages\"") || sql.Contains("\"MessageMentions\"") || sql.Contains("\"ReadCursors\""));

        recorder.Commands.Clear();
        var metaList = await isolatedStore.GetChannelMetadataAsync("bob@test.it");
        Assert.Contains(metaList, c => c.Id == pub && c.Unread == 0 && c.Mentions == 0);
        Assert.Single(recorder.Commands);
        Assert.DoesNotContain(recorder.Commands, sql => sql.Contains("\"Messages\"") || sql.Contains("\"MessageMentions\"") || sql.Contains("\"ReadCursors\""));
    }

    [Fact]
    public async Task TasksPage_RequestsChannelMetadataWithoutCounts()
    {
        var ws = DispatchProxy.Create<IWorkspaceClient, RecordingWorkspace>();
        var rec = (RecordingWorkspace)(object)ws;
        await using var services = new ServiceCollection()
            .AddSingleton(ws)
            .AddSingleton<NavigationManager, StubNavigation>()
            .BuildServiceProvider();
        await using var renderer = new TasksPageTests.PageRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var root = renderer.BeginRenderingComponent(typeof(Tasks), ParameterView.Empty);
            await root.QuiescenceTask;
        });

        Assert.NotEmpty(rec.IncludeCountsArgs);
        Assert.All(rec.IncludeCountsArgs, includeCounts => Assert.False(includeCounts));
    }

    [Fact]
    public async Task ChannelsAndFeedQueries_UseIndexScansWithoutSeqScanOrILikeOnMessages()
    {
        // Popola un dataset abbastanza grande da far scegliere gli indici al planner Postgres.
        var channelIds = new List<int>();
        for (var i = 0; i < 12; i++)
            channelIds.Add(await ChannelAsync(alice, $"perf-{i:D2}"));

        await using (var seedDb = await app.Services.GetRequiredService<IDbContextFactory<AppDb>>().CreateDbContextAsync())
        {
            var now = DateTimeOffset.UtcNow;
            var messages = new List<MessageEntity>(8000);
            for (var i = 0; i < 8000; i++)
            {
                var chId = channelIds[i % channelIds.Count];
                var text = i % 250 == 0 ? $"Aggiornamento {i} per @bob" : $"Messaggio normale numero {i}";
                var author = i % 400 == 0 ? "bob@test.it" : "alice@test.it";
                messages.Add(new MessageEntity { ChannelId = chId, Author = author, Kind = AuthorKind.User, Text = text, At = now });
            }
            seedDb.Messages.AddRange(messages);
            await seedDb.SaveChangesAsync();

            // Aggiunge risposte su alcuni thread e popola MessageMentions (multi-utente realistico).
            var replies = new List<MessageEntity>();
            for (var idx = 0; idx < messages.Count; idx++)
            {
                var m = messages[idx];
                if (idx % 250 == 0)
                {
                    seedDb.MessageMentions.Add(new MessageMentionEntity { MessageId = m.Id, ChannelId = m.ChannelId, Handle = "bob" });
                    replies.Add(new MessageEntity { ChannelId = m.ChannelId, Author = "alice@test.it", Kind = AuthorKind.User, Text = "Risposta al thread", At = now, ParentId = m.Id });
                }
                else if (idx % 3 == 0)
                {
                    seedDb.MessageMentions.Add(new MessageMentionEntity { MessageId = m.Id, ChannelId = m.ChannelId, Handle = $"user{idx % 25}" });
                }
            }
            seedDb.Messages.AddRange(replies);
            await seedDb.SaveChangesAsync();

            // Cursore di lettura quasi alla fine su quasi tutti i canali, come nello stato tipico di un utente attivo.
            var maxId = messages[^1].Id;
            foreach (var chId in channelIds)
                seedDb.ReadCursors.Add(new ReadCursorEntity { UserName = "bob@test.it", ChannelId = chId, LastReadId = maxId - 150 });
            await seedDb.SaveChangesAsync();

            await seedDb.Database.ExecuteSqlRawAsync("""ANALYZE "Channels"; ANALYZE "Messages"; ANALYZE "MessageMentions"; ANALYZE "ReadCursors"; ANALYZE "ThreadReadCursors";""");
        }

        var recorder = new SqlRecorder();
        var connStr = app.Services.GetRequiredService<IDbContextFactory<AppDb>>().CreateDbContext().Database.GetConnectionString()!;
        var options = new DbContextOptionsBuilder<AppDb>().UseNpgsql(connStr).AddInterceptors(recorder).Options;
        var isolatedStore = CreateStoreWith(options);

        recorder.Captured.Clear();
        var channels = await isolatedStore.GetChannelsAsync("bob@test.it");
        Assert.Equal(channelIds.Count, channels.Count);
        var channelsQueries = recorder.Captured.ToList();

        recorder.Captured.Clear();
        var feed = await isolatedStore.GetFeedAsync("bob@test.it");
        Assert.NotEmpty(feed);
        var feedQueries = recorder.Captured.ToList();

        // Nessuna query deve fare ILIKE su Messages.Text.
        Assert.DoesNotContain(channelsQueries.Concat(feedQueries), q => q.Sql.Contains("ILIKE", StringComparison.OrdinalIgnoreCase));

        await using var conn = new NpgsqlConnection(connStr);
        await conn.OpenAsync();

        var sawMentionIndexInChannels = false;
        foreach (var q in channelsQueries)
        {
            var plan = await ExplainAsync(conn, q.Sql, q.Parameters);
            Assert.False(plan.Any(line => line.Contains("Seq Scan on \"Messages\"", StringComparison.Ordinal)),
                $"Unexpected Seq Scan in GetChannelsAsync:\n{q.Sql}\n\n{string.Join('\n', plan)}");
            if (plan.Any(line => line.Contains("IX_MessageMentions_Handle_ChannelId_MessageId", StringComparison.Ordinal)))
                sawMentionIndexInChannels = true;
        }
        Assert.True(sawMentionIndexInChannels, "GetChannelsAsync should use IX_MessageMentions_Handle_ChannelId_MessageId");

        var sawMentionIndexInFeed = false;
        foreach (var q in feedQueries)
        {
            var plan = await ExplainAsync(conn, q.Sql, q.Parameters);
            Assert.False(plan.Any(line => line.Contains("Seq Scan on \"Messages\"", StringComparison.Ordinal)),
                $"Unexpected Seq Scan in GetFeedAsync:\n{q.Sql}\n\n{string.Join('\n', plan)}");
            if (plan.Any(line => line.Contains("IX_MessageMentions_Handle_ChannelId_MessageId", StringComparison.Ordinal)))
                sawMentionIndexInFeed = true;
        }
        Assert.True(sawMentionIndexInFeed, "GetFeedAsync should use IX_MessageMentions_Handle_ChannelId_MessageId");
    }

    WorkspaceStore CreateStoreWith(DbContextOptions<AppDb> options)
    {
        var sp = app.Services;
        return new WorkspaceStore(
            new SimpleDbFactory(options),
            sp.GetRequiredService<WorkspaceBus>(),
            sp.GetRequiredService<AgentQueue>(),
            sp.GetRequiredService<AgentSettingsStore>(),
            sp.GetRequiredService<MemoryStore>(),
            sp.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>(),
            sp.GetRequiredService<AgentIcons>(),
            sp.GetRequiredService<ChannelCache>(),
            sp.GetRequiredService<HubGroups>(),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<WorkspaceStore>>());
    }

    static async Task<List<string>> ExplainAsync(NpgsqlConnection conn, string sql, IReadOnlyList<(string Name, object? Value)> parameters)
    {
        await using var cmd = new NpgsqlCommand("EXPLAIN (FORMAT TEXT) " + sql, conn);
        foreach (var (name, value) in parameters)
            cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        var lines = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync()) lines.Add(reader.GetString(0));
        return lines;
    }

    sealed class SimpleDbFactory(DbContextOptions<AppDb> options) : IDbContextFactory<AppDb>
    {
        public AppDb CreateDbContext() => new(options);
    }

    sealed class SqlRecorder : DbCommandInterceptor
    {
        public List<string> Commands { get; } = [];
        public List<(string Sql, List<(string Name, object? Value)> Parameters)> Captured { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Record(command);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
        {
            Record(command);
            return base.ReaderExecuting(command, eventData, result);
        }

        void Record(DbCommand command)
        {
            Commands.Add(command.CommandText);
            var ps = new List<(string, object?)>(command.Parameters.Count);
            foreach (DbParameter p in command.Parameters)
                ps.Add((p.ParameterName, p.Value));
            Captured.Add((command.CommandText, ps));
        }
    }

    sealed class StubNavigation : NavigationManager
    {
        public StubNavigation() => Initialize("http://localhost/", "http://localhost/");
    }

    public class RecordingWorkspace : DispatchProxy
    {
        public List<bool> IncludeCountsArgs { get; } = [];

        protected override object? Invoke(MethodInfo? method, object?[]? args) => method!.Name switch
        {
            nameof(IWorkspaceClient.WhoAmIAsync) => Task.FromResult("alice@test.it"),
            nameof(IWorkspaceClient.GetChannelsAsync) => RecordChannels(args),
            nameof(IWorkspaceClient.GetAllTasksAsync) => Task.FromResult(new List<TaskDto>()),
            _ => throw new NotSupportedException(method.Name),
        };

        Task<List<ChannelDto>> RecordChannels(object?[]? args)
        {
            IncludeCountsArgs.Add(args is [bool b] ? b : true);
            return Task.FromResult(new List<ChannelDto> { new(1, "generale") });
        }
    }
}
