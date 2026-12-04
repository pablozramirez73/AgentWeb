using System.Net.Http.Json;
using System.Text.RegularExpressions;
using AgentWeb.Shared.Workspace;
using AgentWeb.Web;
using Microsoft.EntityFrameworkCore;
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
}
