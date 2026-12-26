using System.Net.Http.Json;
using AgentWeb.Shared.Workspace;
using AgentWeb.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace AgentWeb.Tests;

// Statistiche: ogni lavoro degli agenti finisce nello storico con i token del modello; ognuno vede solo i propri canali.
public sealed class StatsTests
{
    [Fact]
    public async Task Runs_AreStoredWithTokens_AndOnlyVisibleChannelsCount()
    {
        using var app = new TestApp();
        await app.CreateUserAsync("alice@test.it");
        await app.CreateUserAsync("bob@test.it");
        using var alice = await app.LoginAsync("alice@test.it");
        using var bob = await app.LoginAsync("bob@test.it");
        var secret = await CreateChannelAsync(alice, "segreto", true);
        var open = await CreateChannelAsync(alice, "generale", false);

        var activity = app.Services.GetRequiredService<AgentActivity>();
        await activity.TrackAsync(new AgentJob(open, "Ricercatore", null, 0), () =>
        {
            AgentActivity.Current.Value!.Add(new UsageDetails { InputTokenCount = 1200, OutputTokenCount = 300 }, "gemma4");
            AgentActivity.Current.Value!.Add(new UsageDetails { InputTokenCount = 800, OutputTokenCount = 100 }, "gemma4");
            return Task.CompletedTask;
        });
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            activity.TrackAsync(new AgentJob(secret, "Ricercatore", 7, 0), () => throw new InvalidOperationException("modello irraggiungibile")));

        var mine = (await alice.GetFromJsonAsync<StatsDto>("/api/workspace/stats?days=7"))!;
        Assert.Equal(7, mine.Daily.Count);
        Assert.Equal(2, mine.Daily[^1].Runs);
        Assert.Equal(1, mine.Daily[^1].Errors);
        Assert.Equal(2000, mine.Daily[^1].InputTokens);
        var agent = Assert.Single(mine.Agents);
        Assert.Equal((2, 1, 2000L, 400L), (agent.Runs, agent.Errors, agent.InputTokens, agent.OutputTokens));
        Assert.Equal("gemma4", Assert.Single(mine.Models).Model);
        Assert.Equal("modello irraggiungibile", Assert.Single(mine.Errors).Error);

        // Bob non vede il canale privato di Alice: né il lavoro fallito né il suo errore.
        var his = (await bob.GetFromJsonAsync<StatsDto>("/api/workspace/stats?days=7"))!;
        Assert.Equal((1, 0), (his.Daily[^1].Runs, his.Daily[^1].Errors));
        Assert.Empty(his.Errors);
    }

    // Redeploy: i lavori annullati dal loro token non sono errori e non entrano nelle statistiche;
    // un'annullamento che non viene dal token (es. timeout HTTP verso l'LLM) resta un errore.
    [Fact]
    public async Task CancelledRuns_AreNotErrors_ButTimeoutsAre()
    {
        using var app = new TestApp();
        await app.CreateUserAsync("alice@test.it");
        using var alice = await app.LoginAsync("alice@test.it");
        var channel = await CreateChannelAsync(alice, "generale", false);
        var activity = app.Services.GetRequiredService<AgentActivity>();

        using var stopping = new CancellationTokenSource();
        await stopping.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            activity.TrackAsync(new AgentJob(channel, "Ricercatore", null, 0), () => Task.Delay(1000, stopping.Token), ct: stopping.Token));
        await Assert.ThrowsAsync<TaskCanceledException>(() =>
            activity.TrackAsync(new AgentJob(channel, "Ricercatore", null, 0), () => throw new TaskCanceledException("timeout del modello"), ct: CancellationToken.None));

        var stats = (await alice.GetFromJsonAsync<StatsDto>("/api/workspace/stats?days=1"))!;
        Assert.Equal((1, 1), (stats.Daily[^1].Runs, stats.Daily[^1].Errors));
        Assert.Equal("timeout del modello", Assert.Single(stats.Errors).Error);
        Assert.Single(activity.Snapshot().Recent);
    }

    // Statistiche → Agenti: lavori e messaggi di un agente (suoi, @menzioni, deleghe ricevute), solo nei canali visibili.
    [Fact]
    public async Task AgentLog_HasRunsAndConversation_OnlyInVisibleChannels()
    {
        using var app = new TestApp();
        await app.CreateUserAsync("alice@test.it");
        await app.CreateUserAsync("bob@test.it");
        using var alice = await app.LoginAsync("alice@test.it");
        using var bob = await app.LoginAsync("bob@test.it");
        var secret = await CreateChannelAsync(alice, "segreto", true);
        var open = await CreateChannelAsync(alice, "generale", false);

        var activity = app.Services.GetRequiredService<AgentActivity>();
        await activity.TrackAsync(new AgentJob(open, "Ricercatore", null, 1), () => Task.CompletedTask, "delega");
        await activity.TrackAsync(new AgentJob(secret, "Ricercatore", null, 0), () => Task.CompletedTask);
        await activity.TrackAsync(new AgentJob(open, "Scrittore", null, 0), () => Task.CompletedTask);
        var ws = app.Services.GetRequiredService<WorkspaceStore>();
        await ws.PostAsync(open, "Scrittore", AuthorKind.Agent, "→ chiedo a Ricercatore: fonti sul tema?", WorkspaceStore.NoMentions);
        await ws.PostAsync(open, "Ricercatore", AuthorKind.Agent, "Ecco tre fonti.", WorkspaceStore.NoMentions);
        await ws.PostAsync(open, "Scrittore", AuthorKind.Agent, "Bozza pronta.", WorkspaceStore.NoMentions);
        await ws.PostAsync(secret, "Ricercatore", AuthorKind.Agent, "Riservato.", WorkspaceStore.NoMentions);
        await ws.PostAsync(open, "Scrittore", AuthorKind.Agent, "Domanda per @RicercatoreSenior", WorkspaceStore.NoMentions);
        await ws.PostAsync(open, "Scrittore", AuthorKind.Agent, "Grazie @ricercatore!", WorkspaceStore.NoMentions);

        var mine = (await alice.GetFromJsonAsync<AgentLogDto>("/api/workspace/agents/Ricercatore/log?days=1"))!;
        Assert.Equal(2, mine.Runs.Count);
        Assert.Equal((2, 1), (mine.Totals.Sum(t => t.Runs), mine.Totals.Sum(t => t.Delegations)));
        Assert.Equal(["Grazie @ricercatore!", "Riservato.", "Ecco tre fonti.", "→ chiedo a Ricercatore: fonti sul tema?"], mine.Messages.Select(m => m.Message.Text));

        var his = (await bob.GetFromJsonAsync<AgentLogDto>("/api/workspace/agents/Ricercatore/log?days=1"))!;
        Assert.Equal("delega", Assert.Single(his.Runs).Kind);
        Assert.DoesNotContain(his.Messages, m => m.Message.ChannelId == secret);
        Assert.Equal(3, his.Messages.Count);
    }

    [Fact]
    public async Task EmptyVisibleChannels_ShortCircuits_StatsAgentLogAndActivity()
    {
        using var app = new TestApp();
        await app.CreateUserAsync("alice@test.it");
        await app.CreateUserAsync("bob@test.it");
        using var alice = await app.LoginAsync("alice@test.it");
        using var bob = await app.LoginAsync("bob@test.it");
        var secret = await CreateChannelAsync(alice, "solo-alice", true);

        var activity = app.Services.GetRequiredService<AgentActivity>();
        await activity.TrackAsync(new AgentJob(secret, "Ricercatore", null, 0), () => Task.CompletedTask);
        var ws = app.Services.GetRequiredService<WorkspaceStore>();
        await ws.PostAsync(secret, "Ricercatore", AuthorKind.Agent, "Messaggio riservato", WorkspaceStore.NoMentions);
        await ws.CreateTaskAsync(secret, new NewTaskRequest("Task segreto", "", null), "alice@test.it");

        // Bob non ha alcun canale visibile: risposte vuote con forma esatta.
        var stats = (await bob.GetFromJsonAsync<StatsDto>("/api/workspace/stats?days=7"))!;
        Assert.Equal(7, stats.Days);
        Assert.Equal(7, stats.Daily.Count);
        Assert.All(stats.Daily, d => Assert.Equal((0, 0, 0L, 0L, 0), (d.Runs, d.Errors, d.InputTokens, d.OutputTokens, d.Messages)));
        Assert.Empty(stats.Agents);
        Assert.Empty(stats.Models);
        Assert.Empty(stats.Errors);
        Assert.Empty(stats.Tasks);

        var log = (await bob.GetFromJsonAsync<AgentLogDto>("/api/workspace/agents/Ricercatore/log?days=7"))!;
        Assert.Equal("Ricercatore", log.Agent);
        Assert.Empty(log.Totals);
        Assert.Empty(log.Runs);
        Assert.Empty(log.Messages);

        var act = (await bob.GetFromJsonAsync<ActivityDto>("/api/workspace/activity"))!;
        Assert.Empty(act.Running);
        Assert.Empty(act.Recent);
        Assert.Empty(act.OpenTasks);
    }

    [Fact]
    public async Task Stats_ConsolidatedSql_HandlesNullModels_TieBreaking_MultiDay_AndTop20Errors()
    {
        using var app = new TestApp();
        await app.CreateUserAsync("alice@test.it");
        await app.CreateUserAsync("bob@test.it");
        using var alice = await app.LoginAsync("alice@test.it");
        using var bob = await app.LoginAsync("bob@test.it");
        var open = await CreateChannelAsync(alice, "generale", false);
        var secret = await CreateChannelAsync(alice, "segreto", true);

        var nowUtc = new DateTimeOffset(DateTime.UtcNow.Date.AddHours(12), TimeSpan.Zero);
        var twoDaysAgo = nowUtc.AddDays(-2);
        var outsideWindow = nowUtc.AddDays(-10);

        await using (var db = await app.Services.GetRequiredService<IDbContextFactory<AppDb>>().CreateDbContextAsync())
        {
            // AgentA: 1 run with 1000 total tokens, model "gpt-5"
            db.AgentRuns.Add(new AgentRunEntity
            {
                Agent = "AgentA", ChannelId = open, Kind = "chat", Model = "gpt-5",
                StartedAt = nowUtc, Seconds = 2.0, InputTokens = 600, OutputTokens = 400
            });
            // AgentB: 2 runs totaling 1000 tokens (tie on tokens with AgentA, more runs -> AgentB ranks first), one with null model
            db.AgentRuns.Add(new AgentRunEntity
            {
                Agent = "AgentB", ChannelId = open, Kind = "chat", Model = null,
                StartedAt = nowUtc.AddMinutes(-10), Seconds = 1.0, InputTokens = 300, OutputTokens = 200
            });
            db.AgentRuns.Add(new AgentRunEntity
            {
                Agent = "AgentB", ChannelId = open, Kind = "task", Model = "claude",
                StartedAt = twoDaysAgo, Seconds = 5.0, InputTokens = 300, OutputTokens = 200
            });
            // Outside 7-day window: must be excluded
            db.AgentRuns.Add(new AgentRunEntity
            {
                Agent = "OldAgent", ChannelId = open, Kind = "chat", Model = "old-model",
                StartedAt = outsideWindow, Seconds = 9.0, Error = "troppo vecchio", InputTokens = 9999, OutputTokens = 9999
            });
            // Private channel run: visible to Alice, invisible to Bob
            db.AgentRuns.Add(new AgentRunEntity
            {
                Agent = "SecretAgent", ChannelId = secret, Kind = "chat", Model = "secret-model",
                StartedAt = nowUtc.AddMinutes(-1), Seconds = 3.0, Error = "errore privato", InputTokens = 5000, OutputTokens = 5000
            });
            // 25 errors in open channel: only top 20 most recent returned, strictly descending by StartedAt
            for (var i = 1; i <= 25; i++)
            {
                db.AgentRuns.Add(new AgentRunEntity
                {
                    Agent = "ErrAgent", ChannelId = open, Kind = "task", Model = null,
                    StartedAt = twoDaysAgo.AddMinutes(i), Seconds = i * 0.5, Error = $"err-{i:D2}",
                    InputTokens = 10, OutputTokens = 5
                });
            }
            // Tasks in multiple statuses
            db.Tasks.AddRange(
                new TaskEntity { ChannelId = open, Title = "T1", Status = WorkStatus.Todo, CreatedBy = "alice@test.it", UpdatedAt = nowUtc },
                new TaskEntity { ChannelId = open, Title = "T2", Status = WorkStatus.Done, CreatedBy = "alice@test.it", UpdatedAt = nowUtc },
                new TaskEntity { ChannelId = open, Title = "T3", Status = WorkStatus.Done, CreatedBy = "alice@test.it", UpdatedAt = nowUtc },
                new TaskEntity { ChannelId = secret, Title = "T4", Status = WorkStatus.Failed, CreatedBy = "alice@test.it", UpdatedAt = nowUtc });
            await db.SaveChangesAsync();
        }

        var bobStats = (await bob.GetFromJsonAsync<StatsDto>("/api/workspace/stats?days=7"))!;
        Assert.Equal(7, bobStats.Daily.Count);
        Assert.DoesNotContain(bobStats.Agents, a => a.Agent is "OldAgent" or "SecretAgent");
        Assert.DoesNotContain(bobStats.Models, m => m.Model is "old-model" or "secret-model");

        // Models exclude null-model runs and are sorted by total tokens descending
        Assert.Equal(2, bobStats.Models.Count);
        Assert.Equal("gpt-5", bobStats.Models[0].Model);
        Assert.Equal((1, 600L, 400L), (bobStats.Models[0].Runs, bobStats.Models[0].InputTokens, bobStats.Models[0].OutputTokens));
        Assert.Equal("claude", bobStats.Models[1].Model);
        Assert.Equal((1, 300L, 200L), (bobStats.Models[1].Runs, bobStats.Models[1].InputTokens, bobStats.Models[1].OutputTokens));

        // Agent tie-breaker: AgentB (1000 tokens, 2 runs) before AgentA (1000 tokens, 1 run), then ErrAgent (375 tokens, 25 runs)
        Assert.Equal(["AgentB", "AgentA", "ErrAgent"], bobStats.Agents.Select(a => a.Agent));
        Assert.Equal(3.0, bobStats.Agents[0].AvgSeconds, 5);
        Assert.Equal(5.0, bobStats.Agents[0].MaxSeconds, 5);

        // Top 20 errors only, descending by StartedAt (err-25 down to err-06)
        Assert.Equal(20, bobStats.Errors.Count);
        Assert.Equal("err-25", bobStats.Errors[0].Error);
        Assert.Equal("err-06", bobStats.Errors[^1].Error);
        for (var i = 1; i < bobStats.Errors.Count; i++)
            Assert.True(bobStats.Errors[i - 1].StartedAt >= bobStats.Errors[i].StartedAt);

        // Multi-day UTC bucketing
        var todayBucket = bobStats.Daily[^1];
        var twoDaysBucket = bobStats.Daily[^3];
        Assert.Equal(DateOnly.FromDateTime(nowUtc.UtcDateTime), todayBucket.Day);
        Assert.Equal((2, 0, 900L, 600L), (todayBucket.Runs, todayBucket.Errors, todayBucket.InputTokens, todayBucket.OutputTokens));
        Assert.Equal(DateOnly.FromDateTime(twoDaysAgo.UtcDateTime), twoDaysBucket.Day);
        Assert.Equal((26, 25, 550L, 325L), (twoDaysBucket.Runs, twoDaysBucket.Errors, twoDaysBucket.InputTokens, twoDaysBucket.OutputTokens));

        // Tasks status counts sorted by WorkStatus, excluding secret channel
        Assert.Equal([(WorkStatus.Todo, 1), (WorkStatus.Done, 2)], bobStats.Tasks.Select(t => (t.Status, t.Count)));

        // Alice sees the secret channel's error at the top (most recent) and its failed task
        var aliceStats = (await alice.GetFromJsonAsync<StatsDto>("/api/workspace/stats?days=7"))!;
        Assert.Equal("errore privato", aliceStats.Errors[0].Error);
        Assert.Equal("segreto", aliceStats.Errors[0].Channel);
        Assert.Contains(aliceStats.Tasks, t => t.Status == WorkStatus.Failed && t.Count == 1);
    }

    static async Task<int> CreateChannelAsync(HttpClient http, string name, bool isPrivate)
    {
        var r = await http.PostAsJsonAsync("/api/workspace/channels", new NewChannelRequest(name, isPrivate));
        r.EnsureSuccessStatusCode();
        return (await r.Content.ReadFromJsonAsync<ChannelDto>())!.Id;
    }
}
