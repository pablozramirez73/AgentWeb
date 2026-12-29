using System.Net.Http.Json;
using AgentWeb.Shared.Workspace;
using AgentWeb.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace AgentWeb.Tests;

// Cache in memoria di canali e ultimi messaggi (ChannelCache) e pagina Canali per conversazioni (ultime 5, poi "Messaggi precedenti").
public sealed class ChannelCacheTests
{
    [Fact]
    public async Task Conversations_LastFiveRootsWithTheirReplies_ThenOlderPage()
    {
        using var app = new TestApp();
        await app.CreateUserAsync("alice@test.it");
        var store = app.Services.GetRequiredService<WorkspaceStore>();
        var c = await store.CreateChannelAsync("progetto", "alice@test.it"); // + messaggio di sistema (radice 0)
        var roots = new List<MessageDto>();
        for (var i = 1; i <= 8; i++) roots.Add(await store.PostUserMessageAsync(c.Id, "alice@test.it", $"radice {i}"));
        var reply = await store.PostUserMessageAsync(c.Id, "alice@test.it", "risposta alla 5", parentId: roots[4].Id);

        var page = await store.GetConversationsAsync(c.Id, "alice@test.it", ChannelPaging.ConversationPage);
        Assert.Equal(["radice 4", "radice 5", "radice 6", "radice 7", "radice 8"], page.Where(m => m.ParentId is null).Select(m => m.Text));
        Assert.Contains(page, m => m.Id == reply.Id); // la risposta arriva con la sua radice, anche se più recente delle altre
        Assert.Equal(page.Select(m => m.Id).Order(), page.Select(m => m.Id)); // ordine per Id, come il realtime

        var older = await store.GetConversationsAsync(c.Id, "alice@test.it", ChannelPaging.ConversationPage, before: page[0].Id);
        Assert.Equal(4, older.Count); // sistema + radici 1–3
        Assert.Equal("radice 3", older[^1].Text);
    }

    // L'API della pagina nel browser (RemoteWorkspaceClient) e il controllo di accesso: 404 per chi non vede il canale.
    [Fact]
    public async Task ConversationsEndpoint_PagesAndHidesPrivateChannels()
    {
        using var app = new TestApp();
        await app.CreateUserAsync("alice@test.it");
        await app.CreateUserAsync("bob@test.it");
        var store = app.Services.GetRequiredService<WorkspaceStore>();
        var c = await store.CreateChannelAsync("segreto", "alice@test.it", isPrivate: true);
        for (var i = 1; i <= 7; i++) await store.PostUserMessageAsync(c.Id, "alice@test.it", $"m{i}");

        using var alice = await app.LoginAsync("alice@test.it");
        var ws = new RemoteWorkspaceClient(alice);
        var first = await ws.GetConversationsAsync(c.Id);
        Assert.Equal(["m3", "m4", "m5", "m6", "m7"], first.Select(m => m.Text));
        var older = await ws.GetConversationsAsync(c.Id, first[0].Id);
        Assert.Equal(3, older.Count); // sistema + m1 + m2

        using var bob = await app.LoginAsync("bob@test.it");
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await bob.GetAsync($"/api/workspace/channels/{c.Id}/conversations")).StatusCode);
    }

    // Un messaggio pubblicato dopo che la finestra è in cache ci entra (AppendAsync), senza ricaricare da Postgres.
    [Fact]
    public async Task RecentMessages_StayFresh_AfterPosting()
    {
        using var app = new TestApp();
        await app.CreateUserAsync("alice@test.it");
        var store = app.Services.GetRequiredService<WorkspaceStore>();
        var c = await store.CreateChannelAsync("generale-2", "alice@test.it");
        Assert.Single(await store.GetMessagesAsync(c.Id, "alice@test.it")); // carica la finestra

        var m = await store.PostUserMessageAsync(c.Id, "alice@test.it", "nuovo");
        Assert.Equal(m.Id, (await store.GetMessagesAsync(c.Id, "alice@test.it"))[^1].Id);
        Assert.Equal(m.Id, (await store.GetConversationsAsync(c.Id, "alice@test.it", 5))[^1].Id);
    }

    // L'appartenenza non è in cache: aggiungere, togliere e cancellare un utente si vede subito, non alla scadenza.
    [Fact]
    public async Task Membership_ChangesInvalidateTheCache()
    {
        using var app = new TestApp();
        await app.CreateUserAsync("capo@test.it", admin: true);
        await app.CreateUserAsync("bob@test.it");
        await app.CreateUserAsync("carla@test.it");
        var store = app.Services.GetRequiredService<WorkspaceStore>();
        var c = await store.CreateChannelAsync("riservato", "capo@test.it", isPrivate: true);

        Assert.False(await store.CanAccessAsync(c.Id, "bob@test.it")); // ora in cache
        await store.AddMemberAsync(c.Id, "capo@test.it", "bob@test.it");
        Assert.True(await store.CanAccessAsync(c.Id, "bob@test.it"));
        Assert.Contains("bob@test.it", (await store.PrivateMembersAsync(c.Id))!);

        await store.RemoveMemberAsync(c.Id, "capo@test.it", "bob@test.it");
        Assert.False(await store.CanAccessAsync(c.Id, "bob@test.it"));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => store.GetMessagesAsync(c.Id, "bob@test.it"));

        await store.AddMemberAsync(c.Id, "capo@test.it", "carla@test.it");
        Assert.True(await store.CanAccessAsync(c.Id, "carla@test.it"));
        using (var scope = app.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<UserAdmin>().DeleteAsync("capo@test.it", "carla@test.it");
        Assert.False(await store.CanAccessAsync(c.Id, "carla@test.it"));
        Assert.DoesNotContain("carla@test.it", (await store.PrivateMembersAsync(c.Id))!);
    }

    // Un thread enorme non deve spingere fuori dalla pagina le conversazioni più nuove (tetto sulle risposte, non sulle righe).
    [Fact]
    public async Task OlderPage_KeepsEveryRoot_EvenWithAHugeThread()
    {
        using var app = new TestApp();
        await app.CreateUserAsync("alice@test.it");
        var store = app.Services.GetRequiredService<WorkspaceStore>();
        var c = await store.CreateChannelAsync("chiacchiere", "alice@test.it");
        var a = await store.PostUserMessageAsync(c.Id, "alice@test.it", "A");
        for (var i = 0; i < 101; i++) await store.PostUserMessageAsync(c.Id, "alice@test.it", $"r{i}", parentId: a.Id);
        var b = await store.PostUserMessageAsync(c.Id, "alice@test.it", "B");
        var newest = await store.PostUserMessageAsync(c.Id, "alice@test.it", "C");

        var page = await store.GetConversationsAsync(c.Id, "alice@test.it", roots: 1, before: newest.Id); // pagina da Postgres
        Assert.Equal(["B"], page.Select(m => m.Text));
        var withThread = await store.GetConversationsAsync(c.Id, "alice@test.it", roots: 1, before: b.Id);
        Assert.Equal(a.Id, withThread[0].Id);  // la radice c'è sempre
        Assert.Equal(101, withThread.Count);   // radice + le 100 risposte più recenti (tetto)
        Assert.Equal("r100", withThread[^1].Text);
    }

    // Tetto per thread, non per pagina: un thread enorme non toglie le risposte alle altre conversazioni della stessa pagina.
    [Fact]
    public async Task OlderPage_CapsRepliesPerThread()
    {
        using var app = new TestApp();
        await app.CreateUserAsync("alice@test.it");
        var store = app.Services.GetRequiredService<WorkspaceStore>();
        var c = await store.CreateChannelAsync("thread-lunghi", "alice@test.it");
        var a = await store.PostUserMessageAsync(c.Id, "alice@test.it", "A");
        var b = await store.PostUserMessageAsync(c.Id, "alice@test.it", "B");
        for (var i = 0; i < 3; i++) await store.PostUserMessageAsync(c.Id, "alice@test.it", $"a{i}", parentId: a.Id);
        for (var i = 0; i < 201; i++) await store.PostUserMessageAsync(c.Id, "alice@test.it", $"b{i}", parentId: b.Id);
        var newest = await store.PostUserMessageAsync(c.Id, "alice@test.it", "C");

        var page = await store.GetConversationsAsync(c.Id, "alice@test.it", roots: 2, before: newest.Id);
        Assert.Equal(3, page.Count(m => m.ParentId == a.Id));   // prima le toglieva il thread di B
        Assert.Equal(100, page.Count(m => m.ParentId == b.Id)); // le 100 più recenti di B
        Assert.Equal("b200", page.Last(m => m.ParentId == b.Id).Text);
        Assert.Equal(page.Select(m => m.Id).Order(), page.Select(m => m.Id));
    }

    // Corsa (revisione OpenQodex 4/5): una lettura dei metadati iniziata prima dell'invalidazione finisce dopo.
    // Quella copia vecchia non deve restare in cache. L'interceptor ferma la lettura subito dopo la query degli agenti.
    [Fact]
    public async Task StaleReadDuringInvalidation_IsNotCached()
    {
        using var app = new TestApp();
        await app.CreateUserAsync("capo@test.it");
        var store = app.Services.GetRequiredService<WorkspaceStore>();
        var c = await store.CreateChannelAsync("stanza", "capo@test.it");

        var options = new DbContextOptionsBuilder<AppDb>()
            .UseNpgsql(TestDb.ConnectionString(app.Database)).Options;
        await using (var db = new AppDb(options))
        {
            db.ChannelAgents.Add(new() { ChannelId = c.Id, AgentName = "Agente", AddedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }

        var pause = new PauseAfterAgents();
        var cache = new ChannelCache(new Factory(new DbContextOptionsBuilder<AppDb>()
            .UseNpgsql(TestDb.ConnectionString(app.Database)).AddInterceptors(pause).Options), new ConfigurationBuilder().Build());

        var stale = cache.GetAsync(c.Id);    // legge "Agente" tra gli agenti, poi resta in pausa
        await pause.Reached.Task;
        await using (var db = new AppDb(options))
            await db.ChannelAgents.Where(a => a.ChannelId == c.Id).ExecuteDeleteAsync();
        cache.Invalidate(c.Id);              // come una modifica ai canali, mentre la lettura vecchia è ancora in corso
        pause.Release.SetResult();
        Assert.Contains("Agente", (await stale)!.Agents); // quella richiesta ha visto i dati di prima...

        Assert.DoesNotContain("Agente", (await cache.GetAsync(c.Id))!.Agents); // ...ma non sono rimasti in cache
    }

    sealed class Factory(DbContextOptions<AppDb> options) : IDbContextFactory<AppDb>
    {
        public AppDb CreateDbContext() => new(options);
    }

    sealed class PauseAfterAgents : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int paused;

        public override async ValueTask<System.Data.Common.DbDataReader> ReaderExecutedAsync(System.Data.Common.DbCommand command,
            Microsoft.EntityFrameworkCore.Diagnostics.CommandExecutedEventData eventData, System.Data.Common.DbDataReader result, CancellationToken ct = default)
        {
            if (command.CommandText.Contains("\"ChannelAgents\"") && Interlocked.Exchange(ref paused, 1) == 0)
            {
                Reached.SetResult();
                await Release.Task;
            }
            return result;
        }
    }

    // Un Id che non esiste non resta in cache come "inesistente": il canale creato dopo si vede.
    [Fact]
    public async Task MissingChannel_IsNotCached()
    {
        using var app = new TestApp();
        await app.CreateUserAsync("alice@test.it");
        var cache = app.Services.GetRequiredService<ChannelCache>();
        int next;
        await using (var db = await app.Services.GetRequiredService<IDbContextFactory<AppDb>>().CreateDbContextAsync())
            next = (await db.Channels.MaxAsync(c => (int?)c.Id) ?? 0) + 1;
        Assert.Null(await cache.GetAsync(next));

        var c = await app.Services.GetRequiredService<WorkspaceStore>().CreateChannelAsync("nuovo", "alice@test.it");
        Assert.Equal(c.Id, (await cache.GetAsync(c.Id))?.Id);
    }
}
