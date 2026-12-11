using System.Net;
using System.Net.Http.Json;
using AgentWeb.Shared.Workspace;
using AgentWeb.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AgentWeb.Tests;

// Fase 4 dell'orchestratore: pagina Orchestrazioni (piani, editor dei flussi, albero dei lavori).
public sealed class Phase17OrchestrationsTests
{
    static async Task<int> ChannelAsync(HttpClient c, string name, bool isPrivate = false) =>
        (await (await c.PostAsJsonAsync("/api/workspace/channels", new NewChannelRequest(name, isPrivate))).Content.ReadFromJsonAsync<ChannelDto>())!.Id;

    static AgentRunEntity Run(Guid id, Guid? parent, Guid root, string agent, int channel, int minutesAgo, long tokens = 10, string? error = null) => new()
    {
        RunId = id, ParentRunId = parent, RootRunId = root, Agent = agent, ChannelId = channel, Kind = parent is null ? "task" : "delegate",
        StartedAt = DateTimeOffset.UtcNow.AddMinutes(-minutesAgo), Seconds = 1, InputTokens = tokens, OutputTokens = tokens, Error = error,
    };

    // L'albero: la radice con i figli e i nipoti; i lavori dei canali privati di altri non si vedono, nemmeno come figli.
    [Fact]
    public async Task RunTrees_ReturnTheVisibleTreesOnly()
    {
        using var app = new TestApp();
        await app.CreateUserAsync("alice@test.it");
        await app.CreateUserAsync("bob@test.it");
        using var alice = await app.LoginAsync("alice@test.it");
        using var bob = await app.LoginAsync("bob@test.it");
        var mine = await ChannelAsync(alice, "lavori");
        var hidden = await ChannelAsync(bob, "segreto", isPrivate: true);

        Guid root = Guid.NewGuid(), child = Guid.NewGuid(), grandchild = Guid.NewGuid(), elsewhere = Guid.NewGuid(), other = Guid.NewGuid();
        await using (var db = await app.Services.GetRequiredService<IDbContextFactory<AppDb>>().CreateDbContextAsync())
        {
            db.AgentRuns.AddRange(
                Run(root, null, root, "Capo", mine, 10),
                Run(child, root, root, "Esperto", mine, 9),
                Run(grandchild, child, root, "Revisore", mine, 8, error: "tempo scaduto"),
                Run(elsewhere, root, root, "Spia", hidden, 7), // figlio in un canale che Alice non vede
                Run(other, null, other, "Bob", hidden, 5));
            await db.SaveChangesAsync();
        }

        var runs = (await alice.GetFromJsonAsync<List<RunNodeDto>>("/api/workspace/runs"))!;
        Assert.Equal([root, child, grandchild], runs.OrderBy(r => r.StartedAt).Select(r => r.RunId));
        Assert.All(runs, r => Assert.Equal(root, r.RootRunId));
        Assert.Equal("lavori", runs.Single(r => r.RunId == root).Channel);
        Assert.Equal(child, runs.Single(r => r.RunId == grandchild).ParentRunId);
        Assert.Equal("tempo scaduto", runs.Single(r => r.RunId == grandchild).Error);

        var bobs = (await bob.GetFromJsonAsync<List<RunNodeDto>>("/api/workspace/runs?roots=1"))!;
        Assert.Equal([other], bobs.Select(r => r.RunId)); // roots=1: solo la radice più recente
    }

    // Un albero molto grande si taglia ai primi MaxRunsPerTree lavori: c'è sempre la radice e nessun figlio resta senza padre.
    [Fact]
    public async Task RunTrees_CapEachTreeKeepingParents()
    {
        using var app = new TestApp();
        await app.CreateUserAsync("alice@test.it");
        using var alice = await app.LoginAsync("alice@test.it");
        var ch = await ChannelAsync(alice, "grande");
        var root = Guid.NewGuid();
        var small = Guid.NewGuid();
        await using (var db = await app.Services.GetRequiredService<IDbContextFactory<AppDb>>().CreateDbContextAsync())
        {
            db.AgentRuns.Add(Run(root, null, root, "Capo", ch, 500));
            var parent = root;
            for (var i = 0; i < WorkspaceStore.MaxRunsPerTree + 20; i++)
            {
                var id = Guid.NewGuid();
                db.AgentRuns.Add(Run(id, parent, root, "Esperto", ch, 499 - i));
                parent = id;
            }
            db.AgentRuns.Add(Run(small, null, small, "Capo", ch, 1)); // un albero più recente, piccolo
            await db.SaveChangesAsync();
        }
        var runs = (await alice.GetFromJsonAsync<List<RunNodeDto>>("/api/workspace/runs"))!;
        var big = runs.Where(r => r.RootRunId == root).ToList();
        Assert.Equal(WorkspaceStore.MaxRunsPerTree, big.Count);
        Assert.Contains(big, r => r.RunId == root);
        Assert.All(big.Where(r => r.ParentRunId is not null), r => Assert.Contains(big, p => p.RunId == r.ParentRunId));
        Assert.All(big, r => Assert.True(r.TreeCut));
        Assert.Contains(runs, r => r.RunId == small && !r.TreeCut);
    }

    [Fact]
    public async Task RunTrees_NeedALogin()
    {
        using var app = new TestApp();
        using var anon = app.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("/api/workspace/runs")).StatusCode);
    }

    // Editor: spostando il passo 3 in cima, "3 dopo 1" non vale più (1 ora viene dopo) e "2 dopo 1" segue il passo 1.
    [Fact]
    public void RemapAfter_KeepsDependenciesWithTheirSteps()
    {
        IReadOnlyCollection<int>[] after = [[], [1], [1, 2]];
        Assert.Equal([[], [], [2]], PlanUi.RemapAfter(after, [2, 0, 1]));
        // Togliere il passo 1: le dipendenze verso di lui spariscono, "3 dopo 2" diventa "2 dopo 1".
        Assert.Equal([[], [1]], PlanUi.RemapAfter(after, [1, 2]));
        // Scambiare 1 e 2: il vecchio passo 2 ("dopo 1") ora è il primo e non può aspettare nessuno; il passo 3 resta dopo entrambi.
        Assert.Equal([[], [], [1, 2]], PlanUi.RemapAfter(after, [1, 0, 2]));
    }
}
