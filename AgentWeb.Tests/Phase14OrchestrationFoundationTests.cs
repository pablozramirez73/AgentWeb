using System.Net.Http.Json;
using System.Text.Json;
using AgentWeb.Shared.Agents;
using AgentWeb.Shared.Workspace;
using AgentWeb.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AgentWeb.Tests;

// Fase 1 dell'orchestratore: coda dei lavori persistente, albero delle esecuzioni, tempo massimo e budget di token per lavoro.
public sealed class Phase14OrchestrationFoundationTests
{
    const string Alice = "alice@test.it";

    static LlmProviderConfig Llm(FakeLlm llm, string model) => new() { Kind = LlmKinds.OpenAI, Url = llm.Url + "/v1", ApiKey = "k", DefaultModel = model };

    // "capo" delega a Esperto con ask_agent e poi compone; "esperto" risponde subito; "lento" impiega 1,5 s.
    static AgentSettings Team(FakeLlm llm, long capoBudget = 0) => new()
    {
        LocalAgents =
        [
            new() { Name = "Capo", Prompt = "Coordini il lavoro.", Llm = Llm(llm, "capo"), TokenBudget = capoBudget },
            new() { Name = "Esperto", Prompt = "Dai pareri tecnici.", Llm = Llm(llm, "esperto") },
            new() { Name = "Lento", Prompt = "Rispondi con calma.", Llm = Llm(llm, "lento") },
        ],
    };

    static async Task<(HttpClient Alice, int Channel)> WorldAsync(TestApp app, AgentSettings settings, params string[] agents)
    {
        await File.WriteAllTextAsync(Path.Combine(app.Dir, "agentsettings.json"), JsonSerializer.Serialize(settings));
        await app.CreateUserAsync(Alice);
        var alice = await app.LoginAsync(Alice);
        var c = (await (await alice.PostAsJsonAsync("/api/workspace/channels", new NewChannelRequest("orchestra"))).Content.ReadFromJsonAsync<ChannelDto>())!;
        foreach (var a in agents) (await alice.PostAsJsonAsync($"/api/workspace/channels/{c.Id}/agents", new { name = a })).EnsureSuccessStatusCode();
        return (alice, c.Id);
    }

    static async Task<List<MessageDto>> WaitForAsync(HttpClient alice, int channel, Func<List<MessageDto>, bool> done)
    {
        for (var i = 0; i < 200; i++)
        {
            var messages = (await alice.GetFromJsonAsync<List<MessageDto>>($"/api/workspace/channels/{channel}/messages"))!;
            if (done(messages)) return messages;
            await Task.Delay(100);
        }
        throw new TimeoutException("Il canale non ha raggiunto lo stato atteso entro 20 s.");
    }

    static async Task<List<AgentRunEntity>> RunsAsync(TestApp app, int expected)
    {
        var dbf = app.Services.GetRequiredService<IDbContextFactory<AppDb>>();
        for (var i = 0; i < 100; i++)
        {
            await using var db = await dbf.CreateDbContextAsync();
            var runs = await db.AgentRuns.AsNoTracking().OrderBy(r => r.Id).ToListAsync();
            if (runs.Count >= expected) return runs;
            await Task.Delay(100);
        }
        throw new TimeoutException($"Attesi {expected} lavori nello storico.");
    }

    // Un job "in corso" quando il server si è fermato riparte al riavvio; uno già interrotto troppe volte si abbandona
    // e il suo task risulta fallito (un job che fa cadere il server non lo fa cadere per sempre).
    [Fact]
    public async Task InterruptedJobs_ResumeAfterARestart_AndRepeatedCrashesAreAbandoned()
    {
        await using var llm = await FakeLlm.StartAsync("ripreso dopo il riavvio");
        var settings = Team(llm);
        int channel, stuckTask;
        // Il primo server resta acceso fino alla fine (chiuderlo eliminerebbe il DB di prova): se ne ferma solo il worker,
        // come se il processo fosse caduto a metà lavoro.
        using var first = new TestApp();
        {
            var (alice, ch) = await WorldAsync(first, settings, "Esperto");
            using var _ = alice;
            channel = ch;
            await first.Services.GetServices<Microsoft.Extensions.Hosting.IHostedService>().OfType<AgentWorker>().Single().StopAsync(CancellationToken.None);
            stuckTask = (await (await alice.PostAsJsonAsync($"/api/workspace/channels/{channel}/tasks", new NewTaskRequest("bloccato", "", NewTaskRequest.Me)))
                .Content.ReadFromJsonAsync<TaskDto>())!.Id;
            await using var db = await first.Services.GetRequiredService<IDbContextFactory<AppDb>>().CreateDbContextAsync();
            // Due job "presi" dal server che si è fermato.
            db.AgentJobs.Add(new AgentJobEntity { ChannelId = channel, Agent = "Esperto", Depth = 1, CreatedAt = DateTimeOffset.UtcNow, StartedAt = DateTimeOffset.UtcNow, Attempts = 1 });
            db.AgentJobs.Add(new AgentJobEntity { ChannelId = channel, Agent = "Esperto", TaskId = stuckTask, CreatedAt = DateTimeOffset.UtcNow, StartedAt = DateTimeOffset.UtcNow, Attempts = AgentQueue.MaxAttempts });
            await db.Tasks.Where(t => t.Id == stuckTask).ExecuteUpdateAsync(u => u.SetProperty(t => t.Assignee, "Esperto").SetProperty(t => t.AssigneeIsAgent, true).SetProperty(t => t.Status, WorkStatus.InProgress));
            await db.SaveChangesAsync();
        }

        using var second = new TestApp(sharedDatabase: first.Database);
        await File.WriteAllTextAsync(Path.Combine(second.Dir, "agentsettings.json"), JsonSerializer.Serialize(settings));
        using var alice2 = await second.LoginAsync(Alice);
        var after = await WaitForAsync(alice2, channel, m => m.Any(x => x.Kind == AuthorKind.Agent && x.Text == "ripreso dopo il riavvio"));
        Assert.Contains(after, x => x.Kind == AuthorKind.System && x.Text.Contains("interrotto 3 volte")); // l'abbandono si dice nel canale

        var task = (await alice2.GetFromJsonAsync<List<TaskDto>>($"/api/workspace/channels/{channel}/tasks"))!.Single(t => t.Id == stuckTask);
        Assert.Equal(WorkStatus.Failed, task.Status);
        Assert.Contains("interrotto 3 volte", task.Result);
        await using var check = await second.Services.GetRequiredService<IDbContextFactory<AppDb>>().CreateDbContextAsync();
        for (var i = 0; i < 50 && await check.AgentJobs.AnyAsync(); i++) await Task.Delay(100);
        Assert.False(await check.AgentJobs.AnyAsync()); // finiti o abbandonati: la coda è vuota
    }

    // Una delega è un lavoro figlio: stesso albero (radice = il lavoro del capo), padre = il capo.
    [Fact]
    public async Task Delegation_IsRecordedAsAChildRun_InTheSameTree()
    {
        await using var llm = await FakeLlm.StartAsync("parere dell'esperto");
        using var app = new TestApp();
        var (alice, channel) = await WorldAsync(app, Team(llm), "Capo", "Esperto");
        using var _ = alice;
        (await alice.PostAsJsonAsync($"/api/workspace/channels/{channel}/messages", new NewMessageRequest("@Capo serve un parere"))).EnsureSuccessStatusCode();
        await WaitForAsync(alice, channel, m => m.Any(x => x.Author == "Capo" && x.Text.StartsWith("sintesi:")));

        var runs = await RunsAsync(app, 2);
        var capo = Assert.Single(runs, r => r.Agent == "Capo");
        var esperto = Assert.Single(runs, r => r.Agent == "Esperto");
        Assert.NotNull(capo.RunId);
        Assert.Null(capo.ParentRunId);
        Assert.Equal(capo.RunId, capo.RootRunId);
        Assert.Equal(capo.RunId, esperto.ParentRunId);
        Assert.Equal(capo.RunId, esperto.RootRunId);
        Assert.Equal("delega", esperto.Kind);
        // Dopo la delega il capo torna al suo lavoro: la sua seconda chiamata (la sintesi) conta per lui, non per l'esperto.
        Assert.Equal(4, capo.InputTokens + capo.OutputTokens);    // 2 chiamate da 2 token
        Assert.Equal(2, esperto.InputTokens + esperto.OutputTokens);
    }

    // Un agente che menziona un altro agente mette in coda un lavoro a sé, collegato all'albero di chi l'ha scritto.
    [Fact]
    public async Task JobQueuedByAnAgent_IsLinkedToTheRunThatQueuedIt()
    {
        await using var llm = await FakeLlm.StartAsync("@Lento tocca a te");
        using var app = new TestApp();
        var (alice, channel) = await WorldAsync(app, Team(llm), "Esperto", "Lento");
        using var _ = alice;
        (await alice.PostAsJsonAsync($"/api/workspace/channels/{channel}/messages", new NewMessageRequest("@Esperto inizia tu"))).EnsureSuccessStatusCode();

        var runs = await RunsAsync(app, 2);
        var first = runs.First(r => r.Agent == "Esperto");
        var second = runs.First(r => r.Agent == "Lento");
        Assert.Equal(first.RunId, second.ParentRunId);
        Assert.Equal(first.RootRunId, second.RootRunId);
    }

    // Oltre il tempo massimo il lavoro si ferma: il task è fallito con il motivo (non resta "In corso" per sempre).
    [Fact]
    public async Task Task_PastTheTimeLimit_FailsWithTheReason()
    {
        await using var llm = await FakeLlm.StartAsync("troppo tardi");
        using var app = new TestApp(new() { ["Agents:TimeoutMinutes"] = "0.005" }); // 0,3 s contro 1,5 s dell'LLM "lento"
        var (alice, channel) = await WorldAsync(app, Team(llm), "Lento");
        using var _ = alice;
        var task = (await (await alice.PostAsJsonAsync($"/api/workspace/channels/{channel}/tasks", new NewTaskRequest("analisi", "", "Lento"))).Content.ReadFromJsonAsync<TaskDto>())!;

        TaskDto? done = null;
        for (var i = 0; i < 100 && done is null; i++)
        {
            await Task.Delay(100);
            done = (await alice.GetFromJsonAsync<List<TaskDto>>($"/api/workspace/channels/{channel}/tasks"))!.FirstOrDefault(t => t.Id == task.Id && t.Status != WorkStatus.Todo && t.Status != WorkStatus.InProgress);
        }
        Assert.NotNull(done);
        Assert.Equal(WorkStatus.Failed, done.Status);
        Assert.Contains("tempo massimo", done.Result);
        var run = Assert.Single(await RunsAsync(app, 1));
        Assert.Contains("tempo massimo", run.Error);
    }

    // Il budget del capo copre anche il lavoro delegato: finito il budget, il capo si ferma e lo dice nel canale.
    [Fact]
    public async Task TokenBudget_StopsTheAgent_DelegationsIncluded()
    {
        await using var llm = await FakeLlm.StartAsync("parere dell'esperto");
        using var app = new TestApp();
        var (alice, channel) = await WorldAsync(app, Team(llm, capoBudget: 1), "Capo", "Esperto"); // ogni risposta del finto LLM costa 2 token
        using var _ = alice;
        (await alice.PostAsJsonAsync($"/api/workspace/channels/{channel}/messages", new NewMessageRequest("@Capo serve un parere"))).EnsureSuccessStatusCode();

        var messages = await WaitForAsync(alice, channel, m => m.Any(x => x.Kind == AuthorKind.System && x.Text.Contains("budget di token")));
        Assert.DoesNotContain(messages, x => x.Author == "Capo" && x.Text.StartsWith("sintesi:"));
        Assert.Contains(messages, x => x.Text.Contains("2 usati su 1"));
        var capo = (await RunsAsync(app, 1)).First(r => r.Agent == "Capo");
        Assert.Contains("budget di token", capo.Error);
        Assert.Equal(2, capo.InputTokens + capo.OutputTokens); // la prima risposta (la delega), poi più nessuna chiamata
    }

    // Coda piena (Agents:QueueCapacity): il job in più si rifiuta e a chi ha scritto si spiega che l'agente non risponderà.
    [Fact]
    public async Task FullQueue_RefusesTheJob_AndTellsThePerson()
    {
        await using var llm = await FakeLlm.StartAsync("fatto");
        using var app = new TestApp(new() { ["Agents:QueueCapacity"] = "1", ["Agents:MaxParallel"] = "1" });
        var (alice, channel) = await WorldAsync(app, Team(llm), "Lento");
        using var _ = alice;
        var queue = app.Services.GetRequiredService<AgentQueue>();
        Assert.True(await queue.EnqueueAsync(new(channel, "Lento", null, 1))); // 1,5 s di lavoro: resta in coda (in corso)
        Assert.Equal(1, queue.Count);
        (await alice.PostAsJsonAsync($"/api/workspace/channels/{channel}/messages", new NewMessageRequest("@Lento anche questo"))).EnsureSuccessStatusCode();

        var messages = await WaitForAsync(alice, channel, m => m.Any(x => x.Kind == AuthorKind.System && x.Text.Contains("Lento")));
        Assert.Contains(messages, x => x.Kind == AuthorKind.System && x.Text.Contains("Lento"));
        await WaitForAsync(alice, channel, m => m.Count(x => x.Kind == AuthorKind.Agent) == 1); // risponde solo al primo job
        for (var i = 0; i < 50 && queue.Count > 0; i++) await Task.Delay(100);
        Assert.Equal(0, queue.Count);
    }

    // Un task rifiutato a coda piena non si perde: nel canale lo si dice e parte da solo appena la coda si libera.
    [Fact]
    public async Task TaskRefusedByAFullQueue_StartsByItself_WhenThereIsRoom()
    {
        await using var llm = await FakeLlm.StartAsync("fatto");
        using var app = new TestApp(new() { ["Agents:QueueCapacity"] = "1", ["Agents:MaxParallel"] = "1" });
        var (alice, channel) = await WorldAsync(app, Team(llm), "Lento", "Esperto");
        using var _ = alice;
        Assert.True(await app.Services.GetRequiredService<AgentQueue>().EnqueueAsync(new(channel, "Lento", null, 1))); // occupa l'unico posto per 1,5 s
        var task = (await (await alice.PostAsJsonAsync($"/api/workspace/channels/{channel}/tasks", new NewTaskRequest("analisi", "", "Esperto"))).Content.ReadFromJsonAsync<TaskDto>())!;

        await WaitForAsync(alice, channel, m => m.Any(x => x.Kind == AuthorKind.System && x.Text.Contains($"task #{task.Id}") && x.Text.Contains("Partirà da solo")));
        TaskDto? done = null;
        for (var i = 0; i < 100 && done is null; i++)
        {
            await Task.Delay(100);
            done = (await alice.GetFromJsonAsync<List<TaskDto>>($"/api/workspace/channels/{channel}/tasks"))!.FirstOrDefault(t => t.Id == task.Id && t.Status == WorkStatus.Done);
        }
        Assert.NotNull(done);
    }

    // Una delega ha il tempo massimo del suo agente: oltre, chi ha delegato riceve il motivo e continua (qui lo riassume).
    [Fact]
    public async Task Delegation_PastTheDelegatesTimeLimit_ReturnsTheReasonToTheCaller()
    {
        await using var llm = await FakeLlm.StartAsync("troppo tardi");
        using var app = new TestApp(new() { ["Agents:TimeoutMinutes"] = "0.005" }); // default 0,3 s: vale per l'esperto lento
        var team = Team(llm);
        team.LocalAgents[0].TimeoutMinutes = 1;            // il capo ha un minuto
        team.LocalAgents[1].Llm.DefaultModel = "lento";    // l'esperto ci mette 1,5 s
        var (alice, channel) = await WorldAsync(app, team, "Capo", "Esperto");
        using var _ = alice;
        (await alice.PostAsJsonAsync($"/api/workspace/channels/{channel}/messages", new NewMessageRequest("@Capo serve un parere"))).EnsureSuccessStatusCode();

        var messages = await WaitForAsync(alice, channel, m => m.Any(x => x.Author == "Capo" && x.Text.StartsWith("sintesi:")));
        Assert.Contains("tempo massimo", messages.Single(x => x.Author == "Capo" && x.Text.StartsWith("sintesi:")).Text);
    }

    [Fact]
    public void Limits_AreValidated()
    {
        var s = new AgentSettings { LocalAgents = [new() { Name = "A", Prompt = "p", Llm = new() { DefaultModel = "m" }, TimeoutMinutes = -1, TokenBudget = -5 }] };
        var errors = s.Validate(allowStdio: false);
        Assert.Contains(errors, e => e.Contains("tempo massimo"));
        Assert.Contains(errors, e => e.Contains("token massimi"));
        s.LocalAgents[0].TimeoutMinutes = AgentSettings.MaxTimeoutMinutes;
        s.LocalAgents[0].TokenBudget = 50_000;
        Assert.Empty(s.Validate(allowStdio: false));

        // Un daemon non riporta i token: il budget si azzera (alla lettura e al salvataggio) invece di bloccare il salvataggio.
        s.LocalAgents[0].Llm = new() { Kind = LlmKinds.Daemon, Url = "bob@test.it", DefaultModel = "claude" };
        s.Normalize("http://localhost:11434", "m");
        Assert.Equal(0, s.LocalAgents[0].TokenBudget);
        s.LocalAgents[0].TokenBudget = 50_000;
        Assert.Empty(s.ClearUnsupportedLimits().Validate(allowStdio: false));
        Assert.Equal(0, s.LocalAgents[0].TokenBudget);
    }
}
