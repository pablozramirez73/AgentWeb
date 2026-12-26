using System.Collections.Concurrent;
using System.Data.Common;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using AgentWeb.Shared.Workspace;
using AgentWeb.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentWeb.Tests;

// Audit di performance P78: ricerca degli agenti sull'indice GIN, statistiche aggregate in SQL, anteprime della memoria,
// indice coprente del feed, code limitate. Il comportamento visibile resta quello di prima.
public sealed class PerformanceAuditTests : IAsyncLifetime
{
    readonly TestApp app = new();
    HttpClient alice = null!;

    public async Task InitializeAsync()
    {
        await app.CreateUserAsync("alice@test.it");
        alice = await app.LoginAsync("alice@test.it");
    }

    public Task DisposeAsync() { app.Dispose(); return Task.CompletedTask; }

    async Task<int> ChannelAsync(string name) =>
        (await (await alice.PostAsJsonAsync("/api/workspace/channels", new NewChannelRequest(name))).Content.ReadFromJsonAsync<ChannelDto>())!.Id;

    [Theory]
    [InlineData("deploy", "deploy:*")]
    [InlineData("  Fonti  sul-tema! ", "fonti:* & sul:* & tema:*")]
    [InlineData("a & b | !c <-> d", "a:* & b:* & c:* & d:*")] // nessun operatore tsquery passa dall'input
    [InlineData("uno due tre quattro cinque sei sette", "uno:* & due:* & tre:* & quattro:* & cinque:* & sei:*")]
    [InlineData("x x X", "x:*")]
    [InlineData("':*&|!()", null)]
    [InlineData("", null)]
    public void PrefixTsQuery_KeepsOnlyWords(string query, string? expected) => Assert.Equal(expected, WorkspaceStore.PrefixTsQuery(query));

    [Fact]
    public async Task SearchMessages_UsesFullTextPrefixes_InTheChannelOnly()
    {
        var lab = await ChannelAsync("lab");
        var other = await ChannelAsync("altro");
        var ws = app.Services.GetRequiredService<WorkspaceStore>();
        await ws.PostAsync(lab, "alice@test.it", AuthorKind.User, "Deployment completato in produzione", WorkspaceStore.NoMentions);
        await ws.PostAsync(lab, "alice@test.it", AuthorKind.User, "Il deploy di ieri è fallito", WorkspaceStore.NoMentions);
        await ws.PostAsync(lab, "alice@test.it", AuthorKind.User, "Nota su tutt'altro", WorkspaceStore.NoMentions);
        await ws.PostAsync(other, "alice@test.it", AuthorKind.User, "deploy riservato", WorkspaceStore.NoMentions);

        Assert.Equal(["Deployment completato in produzione", "Il deploy di ieri è fallito"], (await ws.SearchMessagesAsync(lab, "deploy", 20)).Select(m => m.Text));
        Assert.Equal("Il deploy di ieri è fallito", Assert.Single(await ws.SearchMessagesAsync(lab, "DEPLOY fallito", 20)).Text);
        Assert.Equal("Il deploy di ieri è fallito", Assert.Single(await ws.SearchMessagesAsync(lab, "deploy", 1)).Text); // i più recenti
        Assert.Empty(await ws.SearchMessagesAsync(lab, "& | !", 20));
        Assert.Empty(await ws.SearchMessagesAsync(lab, "riservato", 20));
    }

    // L'espressione tradotta da EF deve essere quella dell'indice GIN (to_tsvector('simple', "Text")), altrimenti il planner non lo usa.
    [Fact]
    public async Task SearchExpression_MatchesTheGinIndex()
    {
        await using var db = await app.Services.GetRequiredService<IDbContextFactory<AppDb>>().CreateDbContextAsync();
        var tsQuery = "deploy:*";
        var sql = db.Messages.Where(m => m.ChannelId == 1 && EF.Functions.ToTsVector("simple", m.Text).Matches(EF.Functions.ToTsQuery("simple", tsQuery))).ToQueryString();
        Assert.Matches(new Regex("""to_tsvector\('simple'(::regconfig)?, \w+\."Text"\)"""), sql);

        var conn = (Npgsql.NpgsqlConnection)db.Database.GetDbConnection();
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await using (var off = new Npgsql.NpgsqlCommand("SET LOCAL enable_seqscan = off", conn, tx)) await off.ExecuteNonQueryAsync();
        await using var explain = new Npgsql.NpgsqlCommand("""EXPLAIN SELECT "Id" FROM "Messages" WHERE to_tsvector('simple', "Text") @@ to_tsquery('simple', 'deploy:*')""", conn, tx);
        var plan = new List<string>();
        await using (var r = await explain.ExecuteReaderAsync()) while (await r.ReadAsync()) plan.Add(r.GetString(0));
        Assert.Contains(plan, l => l.Contains("IX_Messages_Text"));
    }

    [Fact]
    public async Task FeedIndex_IsPartialAndCovering()
    {
        await using var db = await app.Services.GetRequiredService<IDbContextFactory<AppDb>>().CreateDbContextAsync();
        var def = await db.Database.SqlQuery<string>($"""SELECT indexdef AS "Value" FROM pg_indexes WHERE indexname = 'IX_Messages_ChannelId_Id_Roots'""").SingleAsync();
        Assert.Contains("""("ChannelId", "Id") INCLUDE ("Author", "Kind") WHERE ("ParentId" IS NULL)""", def);
    }

    [Fact]
    public async Task Stats_CountMessagesPerDay_WithoutSystemMessages()
    {
        var lab = await ChannelAsync("lab");
        var ws = app.Services.GetRequiredService<WorkspaceStore>();
        for (var i = 0; i < 3; i++) await ws.PostAsync(lab, "alice@test.it", AuthorKind.User, $"messaggio {i}", WorkspaceStore.NoMentions);
        await ws.PostAsync(lab, "Sistema", AuthorKind.System, "evento di sistema");

        var stats = (await alice.GetFromJsonAsync<StatsDto>("/api/workspace/stats?days=3"))!;
        Assert.Equal(3, stats.Daily.Count);
        Assert.Equal(DateOnly.FromDateTime(DateTime.UtcNow), stats.Daily[^1].Day);
        Assert.Equal((3, 0, 0), (stats.Daily[^1].Messages, stats.Daily[^1].Runs, stats.Daily[0].Messages));
        Assert.Empty(stats.Agents);
    }

    [Fact]
    public async Task MemoryList_PreviewsDocumentsFromTheFirstChunk_AndKeepsNotesWhole()
    {
        var lab = await ChannelAsync("lab");
        var memory = app.Services.GetRequiredService<MemoryStore>();
        memory.UseEmbedder(new FakeEmbedder());
        var text = string.Join("\n\n", Enumerable.Range(0, 20).Select(i => $"Sezione {i}: " + string.Join(" ", Enumerable.Repeat($"parola{i}", 60))));
        var chunks = await memory.AddDocumentAsync(lab, "manuale.md", text, "alice@test.it");
        var note = "Nota lunga " + new string('x', 500);
        await memory.RememberAsync("channel", null, lab, note, "alice@test.it");

        var list = await memory.ListChannelAsync(lab);
        var doc = Assert.Single(list, m => m.Kind == "document");
        Assert.Equal((chunks, "manuale.md"), (doc.Chunks, doc.Title));
        Assert.Equal(200, doc.Content.Length);
        Assert.StartsWith("Sezione 0:", doc.Content);
        Assert.Equal(note, Assert.Single(list, m => m.Kind == "fact").Content);
    }

    [Fact]
    public void AgentQueue_IsBounded_AndRefusesWhenFull()
    {
        var queue = new AgentQueue(NullLogger<AgentQueue>.Instance);
        for (var i = 0; i < AgentQueue.Capacity; i++) Assert.True(queue.Enqueue(new(1, "Agente", null, 0)));
        Assert.False(queue.Enqueue(new(1, "Agente", null, 0)));
        Assert.Equal(AgentQueue.Capacity, queue.Count);
    }

    [Fact]
    public async Task CompositeTimeIndexes_ExistAndReplaceSingleColumnTasksIndex()
    {
        await using var db = await app.Services.GetRequiredService<IDbContextFactory<AppDb>>().CreateDbContextAsync();
        var indexes = await db.Database.SqlQuery<IndexDefRow>($"""
            SELECT indexname AS "Name", indexdef AS "Def"
            FROM pg_indexes
            WHERE indexname IN ('IX_Messages_ChannelId_At', 'IX_AgentRuns_Agent_StartedAt', 'IX_Tasks_ChannelId_UpdatedAt', 'IX_Tasks_ChannelId')
            """).ToDictionaryAsync(x => x.Name, x => x.Def);

        Assert.Contains("""("ChannelId", "At")""", indexes["IX_Messages_ChannelId_At"]);
        Assert.Contains("""("Agent", "StartedAt")""", indexes["IX_AgentRuns_Agent_StartedAt"]);
        Assert.Contains("""("ChannelId", "UpdatedAt")""", indexes["IX_Tasks_ChannelId_UpdatedAt"]);
        Assert.False(indexes.ContainsKey("IX_Tasks_ChannelId"));
    }

    [Fact]
    public async Task StatsAgentLogActivityAndTasks_UseCompositeTimeIndexes_AndSingleAgentRunsScan()
    {
        var lab = await ChannelAsync("lab");
        var ws = app.Services.GetRequiredService<WorkspaceStore>();
        await ws.PostAsync(lab, "alice@test.it", AuthorKind.User, "ciao @Ricercatore", WorkspaceStore.NoMentions);
        await ws.CreateTaskAsync(lab, new NewTaskRequest("Task 1", "Dettaglio", null), "alice@test.it");
        var activity = app.Services.GetRequiredService<AgentActivity>();
        await activity.TrackAsync(new AgentJob(lab, "Ricercatore", null, 0), () => Task.CompletedTask);

        await using var db = await app.Services.GetRequiredService<IDbContextFactory<AppDb>>().CreateDbContextAsync();
        var conn = (Npgsql.NpgsqlConnection)db.Database.GetDbConnection();
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await using (var off = new Npgsql.NpgsqlCommand("SET LOCAL enable_seqscan = off", conn, tx)) await off.ExecuteNonQueryAsync();

        var since = DateTimeOffset.UtcNow.AddDays(-7);
        int[] ids = [lab];

        static async Task<List<string>> ExplainAsync(Npgsql.NpgsqlConnection c, Npgsql.NpgsqlTransaction t, string sql, params Npgsql.NpgsqlParameter[] parameters)
        {
            await using var cmd = new Npgsql.NpgsqlCommand("EXPLAIN (ANALYZE, BUFFERS) " + sql, c, t);
            cmd.Parameters.AddRange(parameters);
            var lines = new List<string>();
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync()) lines.Add(r.GetString(0));
            return lines;
        }

        // 1. Consolidated AgentRuns stats query: scans AgentRuns via IX_AgentRuns_StartedAt exactly once (materialized CTE).
        var statsRunsPlan = await ExplainAsync(conn, tx, WorkspaceStore.AgentRunStatsSql,
            new Npgsql.NpgsqlParameter("since", since),
            new Npgsql.NpgsqlParameter("ids", ids));
        Assert.Contains(statsRunsPlan, l => l.Contains("IX_AgentRuns_StartedAt"));
        Assert.Contains(statsRunsPlan, l => l.Contains("CTE Scan on filtered"));
        Assert.Equal(1, statsRunsPlan.Count(l => l.Contains("on \"AgentRuns\"")));

        // 2. Messages daily stats query uses IX_Messages_ChannelId_At.
        var statsMsgPlan = await ExplainAsync(conn, tx, """
            SELECT date_trunc('day', "At", 'UTC'), COUNT(*)
            FROM "Messages"
            WHERE "At" >= @since AND "ChannelId" = ANY(@ids) AND "Kind" <> 2
            GROUP BY 1
            """,
            new Npgsql.NpgsqlParameter("since", since),
            new Npgsql.NpgsqlParameter("ids", ids));
        Assert.Contains(statsMsgPlan, l => l.Contains("IX_Messages_ChannelId_At"));

        // 3. AgentRuns agent-log query uses IX_AgentRuns_Agent_StartedAt.
        var agentLogRunsPlan = await ExplainAsync(conn, tx, """
            SELECT "Id", "ChannelId", "Kind", "StartedAt", "Seconds", "Error", "Model", "InputTokens", "OutputTokens"
            FROM "AgentRuns"
            WHERE "Agent" = @agent AND "StartedAt" >= @since AND "ChannelId" = ANY(@ids)
            ORDER BY "StartedAt" DESC
            LIMIT 200
            """,
            new Npgsql.NpgsqlParameter("agent", "Ricercatore"),
            new Npgsql.NpgsqlParameter("since", since),
            new Npgsql.NpgsqlParameter("ids", ids));
        Assert.Contains(agentLogRunsPlan, l => l.Contains("IX_AgentRuns_Agent_StartedAt"));

        // 4. Activity open tasks query uses IX_Tasks_ChannelId_UpdatedAt.
        var activityTasksPlan = await ExplainAsync(conn, tx, """
            SELECT "Id", "ChannelId", "Title", "Status", "UpdatedAt"
            FROM "Tasks"
            WHERE "ChannelId" = ANY(@ids) AND "Status" IN (0, 1)
            ORDER BY "UpdatedAt" DESC
            LIMIT 50
            """,
            new Npgsql.NpgsqlParameter("ids", ids));
        Assert.Contains(activityTasksPlan, l => l.Contains("IX_Tasks_ChannelId_UpdatedAt"));

        // 5. All-tasks query uses IX_Tasks_ChannelId_UpdatedAt.
        var allTasksPlan = await ExplainAsync(conn, tx, """
            SELECT t."Id", t."ChannelId", t."Title", t."UpdatedAt"
            FROM "Tasks" AS t
            WHERE EXISTS (
                SELECT 1 FROM "Channels" AS c
                WHERE (NOT c."IsPrivate" OR EXISTS (
                    SELECT 1 FROM "ChannelMembers" AS m WHERE m."ChannelId" = c."Id" AND m."UserName" = @user
                )) AND c."Id" = t."ChannelId"
            )
            ORDER BY t."UpdatedAt" DESC
            LIMIT 500
            """,
            new Npgsql.NpgsqlParameter("user", "alice@test.it"));
        Assert.Contains(allTasksPlan, l => l.Contains("IX_Tasks_ChannelId_UpdatedAt"));
    }

    [Fact]
    public async Task GetStatsAsync_QueriesAgentRunsOnce_AndShortCircuitsWhenNoVisibleChannels()
    {
        await app.CreateUserAsync("bob@test.it");
        var secret = (await (await alice.PostAsJsonAsync("/api/workspace/channels", new NewChannelRequest("segreto", IsPrivate: true)))
            .Content.ReadFromJsonAsync<ChannelDto>())!.Id;

        var recorder = new SqlRecorder();
        var options = new DbContextOptionsBuilder<AppDb>()
            .UseNpgsql(TestDb.ConnectionString(app.Database))
            .AddInterceptors(recorder)
            .Options;
        var factory = new TestDbContextFactory(options);
        var ws = new WorkspaceStore(
            factory,
            app.Services.GetRequiredService<WorkspaceBus>(),
            app.Services.GetRequiredService<AgentQueue>(),
            app.Services.GetRequiredService<AgentSettingsStore>(),
            app.Services.GetRequiredService<MemoryStore>(),
            app.Services.GetRequiredService<IConfiguration>(),
            app.Services.GetRequiredService<AgentIcons>(),
            app.Services.GetRequiredService<ChannelCache>());

        // Alice vede il canale privato: 1 query canali + 1 su AgentRuns + 1 su Messages + 1 su Tasks = 4 query totali.
        recorder.Clear();
        var aliceStats = await ws.GetStatsAsync("alice@test.it", 7);
        Assert.Equal(7, aliceStats.Daily.Count);
        var aliceSql = recorder.Snapshot();
        Assert.Equal(1, aliceSql.Count(s => s.Contains("\"AgentRuns\"")));
        Assert.Equal(4, aliceSql.Count);

        // Bob non vede alcun canale: short-circuit immediato con 1 sola query sui canali.
        recorder.Clear();
        var bobStats = await ws.GetStatsAsync("bob@test.it", 7);
        Assert.Equal(7, bobStats.Daily.Count);
        Assert.Empty(bobStats.Agents);
        Assert.Empty(bobStats.Models);
        Assert.Empty(bobStats.Errors);
        Assert.Empty(bobStats.Tasks);
        Assert.Single(recorder.Snapshot());

        recorder.Clear();
        var bobLog = await ws.GetAgentLogAsync("bob@test.it", "Ricercatore", 7);
        Assert.Empty(bobLog.Runs);
        Assert.Empty(bobLog.Totals);
        Assert.Empty(bobLog.Messages);
        Assert.Single(recorder.Snapshot());

        recorder.Clear();
        var bobActivity = await ws.GetActivityAsync("bob@test.it", app.Services.GetRequiredService<AgentActivity>());
        Assert.Empty(bobActivity.Running);
        Assert.Empty(bobActivity.Recent);
        Assert.Empty(bobActivity.OpenTasks);
        Assert.Single(recorder.Snapshot());

        _ = secret;
    }

    sealed record IndexDefRow(string Name, string Def);

    sealed class TestDbContextFactory(DbContextOptions<AppDb> options) : IDbContextFactory<AppDb>
    {
        public AppDb CreateDbContext() => new(options);
    }

    sealed class SqlRecorder : DbCommandInterceptor
    {
        readonly ConcurrentQueue<string> commands = new();

        public void Clear() { while (commands.TryDequeue(out _)) { } }
        public List<string> Snapshot() => [.. commands];

        public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
        {
            commands.Enqueue(command.CommandText);
            return base.ReaderExecuting(command, eventData, result);
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            commands.Enqueue(command.CommandText);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
