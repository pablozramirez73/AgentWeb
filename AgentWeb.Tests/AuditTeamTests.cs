using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentWeb.Shared.Agents;
using AgentWeb.Shared.Workspace;
using Microsoft.Extensions.DependencyInjection;

namespace AgentWeb.Tests;

// Audit sopra i workflow MAF: alla prima chiamata crea i tre revisori (difetti, sicurezza, performance) e il coordinatore,
// li mette nel canale e crea il task del coordinatore, che consulta i revisori in parallelo (piano fisso) e compone il verdetto.
// Le chiamate successive non duplicano niente, e chi non ha creato il canale non può avviarlo.
public sealed class AuditTeamTests
{
    const string Alice = "alice@test.it", Bob = "bob@test.it";
    static readonly string[] Team = ["bug-auditor", "security-auditor", "performance-auditor", "audit-lead"];

    static AgentSettings Seed(FakeLlm llm) => new()
    {
        LocalAgents = [new() { Name = "Capo", Prompt = "Coordini il lavoro.", Llm = new() { Kind = LlmKinds.OpenAI, Url = llm.Url + "/v1", ApiKey = "k", DefaultModel = "capo" } }],
    };

    // Il modello dei revisori si sceglie in configurazione (Audit:Llm), mai copiandolo da un altro agente.
    static TestApp AppFor(FakeLlm llm, Dictionary<string, string?>? extra = null)
    {
        var config = new Dictionary<string, string?>
        {
            ["Audit:Llm:Kind"] = LlmKinds.OpenAI, ["Audit:Llm:Url"] = llm.Url + "/v1", ["Audit:Llm:ApiKey"] = "chiave-audit", ["Audit:Llm:DefaultModel"] = "revisore",
        };
        foreach (var (k, v) in extra ?? []) config[k] = v;
        return new TestApp(config);
    }

    static async Task<(HttpClient Alice, int Channel)> WorldAsync(TestApp app, FakeLlm llm)
    {
        await File.WriteAllTextAsync(Path.Combine(app.Dir, "agentsettings.json"), JsonSerializer.Serialize(Seed(llm)));
        await app.CreateUserAsync(Alice, admin: true); // il primo audit crea gli agenti: serve un admin
        var alice = await app.LoginAsync(Alice);
        var channel = (await (await alice.PostAsJsonAsync("/api/workspace/channels", new NewChannelRequest("audit"))).Content.ReadFromJsonAsync<ChannelDto>())!;
        return (alice, channel.Id);
    }

    static Task<HttpResponseMessage> StartAsync(HttpClient http, int channel, string target) =>
        http.PostAsJsonAsync("/api/workspace/audits", new StartAuditRequest(channel, target));

    static AgentSettings Stored(TestApp app) =>
        JsonSerializer.Deserialize<AgentSettings>(File.ReadAllText(Path.Combine(app.Dir, "agentsettings.json")))!;

    static async Task<T> EventuallyAsync<T>(Func<Task<T>> read, Func<T, bool> done)
    {
        for (var i = 0; i < 200; i++) { var v = await read(); if (done(v)) return v; await Task.Delay(100); }
        return await read();
    }

    [Fact]
    public async Task FirstAudit_CreatesTheTeam_AndRunsTheReviewersInParallel_ThenTheVerdict()
    {
        await using var llm = await FakeLlm.StartAsync("NO FINDINGS: letto tutto.");
        using var app = AppFor(llm);
        var (alice, channel) = await WorldAsync(app, llm);

        var run = (await (await StartAsync(alice, channel, "src/AgentWeb.Web/WorkspaceStore.cs")).Content.ReadFromJsonAsync<AuditRunDto>())!;

        Assert.Equal(channel, run.ChannelId);
        Assert.Equal(Team, run.Agents);
        Assert.True(run.TaskId > 0);

        // Gli agenti: i quattro nuovi, con il modello scelto in configurazione (Audit:Llm), nessuno inventato o copiato.
        var stored = Stored(app);
        foreach (var name in Team)
        {
            var agent = Assert.Single(stored.LocalAgents.Where(a => a.Name == name));
            Assert.True(agent.Enabled);
            Assert.False(string.IsNullOrWhiteSpace(agent.Prompt));
            Assert.Equal(llm.Url + "/v1", agent.Llm.Url);
            Assert.Contains(AgentTools.ReadChannel, agent.Tools!);
        }
        Assert.Equal(Team.Order(), (await alice.GetFromJsonAsync<ChannelAgentsDto>($"/api/workspace/channels/{channel}/agents"))!.Agents.Order());

        // Un solo task, del coordinatore, con il bersaglio come descrizione; finisce con il verdetto.
        var task = await EventuallyAsync(async () => (await alice.GetFromJsonAsync<List<TaskDto>>($"/api/workspace/channels/{channel}/tasks"))!.Single(),
            t => t.Status == WorkStatus.Done);
        Assert.Equal(run.TaskId, task.Id);
        Assert.Equal("audit-lead", task.Assignee);
        Assert.Equal("src/AgentWeb.Web/WorkspaceStore.cs", task.Description);
        Assert.Equal(WorkStatus.Done, task.Status);

        // Il workflow: piano fisso con i tre revisori (non scelto dal modello), tutti consultati, poi la composizione.
        var wf = Assert.Single((await alice.GetFromJsonAsync<List<WorkflowRunDto>>("/api/workspace/workflows"))!);
        Assert.Equal((run.TaskId, "audit-lead", WorkflowPhases.Succeeded, WorkflowPhases.Done), (wf.TaskId, wf.Coordinator, wf.Status, wf.Phase));
        Assert.Equal("audit", wf.ChannelName);
        Assert.Equal(["bug-auditor", "security-auditor", "performance-auditor"], wf.Subtasks.Select(s => s.Agent));
        Assert.All(wf.Subtasks, s => Assert.True(s.Done));
        Assert.All(wf.Subtasks, s => Assert.Contains("src/AgentWeb.Web/WorkspaceStore.cs", s.Question)); // {input} sostituito
    }

    [Fact]
    public async Task SecondAudit_ReusesTheSameAgents()
    {
        await using var llm = await FakeLlm.StartAsync("NO FINDINGS: letto tutto.");
        using var app = AppFor(llm);
        var (alice, channel) = await WorldAsync(app, llm);

        var first = (await (await StartAsync(alice, channel, "primo giro")).Content.ReadFromJsonAsync<AuditRunDto>())!;
        var second = (await (await StartAsync(alice, channel, "secondo giro")).Content.ReadFromJsonAsync<AuditRunDto>())!;

        Assert.NotEqual(first.TaskId, second.TaskId); // due audit distinti
        var stored = Stored(app);
        Assert.All(Team, name => Assert.Single(stored.LocalAgents.Where(a => a.Name == name))); // nessun doppione
    }

    [Fact]
    public async Task Audit_OnAChannelOfSomebodyElse_IsForbidden_AndLeavesNoTrace()
    {
        await using var llm = await FakeLlm.StartAsync("NO FINDINGS: letto tutto.");
        using var app = AppFor(llm);
        await File.WriteAllTextAsync(Path.Combine(app.Dir, "agentsettings.json"), JsonSerializer.Serialize(Seed(llm)));
        await app.CreateUserAsync(Alice, admin: true);
        await app.CreateUserAsync(Bob);
        var alice = await app.LoginAsync(Alice);
        var bob = await app.LoginAsync(Bob);
        var channel = (await (await bob.PostAsJsonAsync("/api/workspace/channels", new NewChannelRequest("suo"))).Content.ReadFromJsonAsync<ChannelDto>())!;

        var r = await StartAsync(alice, channel.Id, "src/");

        Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
        Assert.DoesNotContain(Stored(app).LocalAgents, a => a.Name == "bug-auditor"); // niente agenti creati
        Assert.Empty((await bob.GetFromJsonAsync<List<TaskDto>>($"/api/workspace/channels/{channel.Id}/tasks"))!);
    }

    // Creare agenti scrive la configurazione globale: chi non è admin non può farlo nemmeno passando dall'audit.
    [Fact]
    public async Task FirstAudit_ByANonAdmin_IsForbidden_AndDoesNotTouchTheSettings()
    {
        await using var llm = await FakeLlm.StartAsync("NO FINDINGS: letto tutto.");
        using var app = AppFor(llm);
        await File.WriteAllTextAsync(Path.Combine(app.Dir, "agentsettings.json"), JsonSerializer.Serialize(Seed(llm)));
        var before = await File.ReadAllTextAsync(Path.Combine(app.Dir, "agentsettings.json"));
        await app.CreateUserAsync(Bob);
        var bob = await app.LoginAsync(Bob);
        var channel = (await (await bob.PostAsJsonAsync("/api/workspace/channels", new NewChannelRequest("suo"))).Content.ReadFromJsonAsync<ChannelDto>())!;

        var r = await StartAsync(bob, channel.Id, "src/");

        Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
        Assert.Contains("admin", await r.Content.ReadAsStringAsync());
        Assert.Equal(before, await File.ReadAllTextAsync(Path.Combine(app.Dir, "agentsettings.json"))); // configurazione intatta
        Assert.Empty((await bob.GetFromJsonAsync<List<TaskDto>>($"/api/workspace/channels/{channel.Id}/tasks"))!); // niente audit
    }

    // Dopo il primo audit di un admin la squadra esiste: un utente qualsiasi la usa nel suo canale, senza creare nulla.
    [Fact]
    public async Task AfterTheAdminsFirstAudit_ANonAdmin_CanStartOne_InTheirChannel()
    {
        await using var llm = await FakeLlm.StartAsync("NO FINDINGS: letto tutto.");
        using var app = AppFor(llm);
        var (alice, aliceChannel) = await WorldAsync(app, llm);
        Assert.Equal(HttpStatusCode.OK, (await StartAsync(alice, aliceChannel, "primo giro")).StatusCode);
        var after = await File.ReadAllTextAsync(Path.Combine(app.Dir, "agentsettings.json"));
        await app.CreateUserAsync(Bob);
        var bob = await app.LoginAsync(Bob);
        var channel = (await (await bob.PostAsJsonAsync("/api/workspace/channels", new NewChannelRequest("suo"))).Content.ReadFromJsonAsync<ChannelDto>())!;

        var r = await StartAsync(bob, channel.Id, "src/");

        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Equal(Team, (await r.Content.ReadFromJsonAsync<AuditRunDto>())!.Agents);
        Assert.Equal(after, await File.ReadAllTextAsync(Path.Combine(app.Dir, "agentsettings.json")));
    }

    // Due primi audit nello stesso istante: nessuno dei due fallisce e la squadra è una sola.
    [Fact]
    public async Task TwoFirstAudits_AtTheSameTime_BothStart_WithOneTeam()
    {
        await using var llm = await FakeLlm.StartAsync("NO FINDINGS: letto tutto.");
        using var app = AppFor(llm);
        var (alice, channel) = await WorldAsync(app, llm);
        var other = (await (await alice.PostAsJsonAsync("/api/workspace/channels", new NewChannelRequest("audit-2"))).Content.ReadFromJsonAsync<ChannelDto>())!;

        var both = await Task.WhenAll(StartAsync(alice, channel, "primo"), StartAsync(alice, other.Id, "secondo"));

        Assert.All(both, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        Assert.All(Team, n => Assert.Single(Stored(app).LocalAgents, a => a.Name == n));
    }

    [Theory]
    [InlineData(null, "audit.llmMissing")]        // niente Audit:Llm: si rifiuta invece di indovinare
    [InlineData(LlmKinds.Daemon, "audit.llmDaemon")] // un daemon non è mai il modello dei revisori
    public async Task FirstAudit_WithoutAValidConfiguredModel_IsRefused_AndChangesNothing(string? kind, string message)
    {
        await using var llm = await FakeLlm.StartAsync("NO FINDINGS: letto tutto.");
        using var app = AppFor(llm, kind is null
            ? new() { ["Audit:Llm:Kind"] = null, ["Audit:Llm:Url"] = null, ["Audit:Llm:ApiKey"] = null, ["Audit:Llm:DefaultModel"] = null }
            : new() { ["Audit:Llm:Kind"] = kind, ["Audit:Llm:Url"] = Bob });
        var (alice, channel) = await WorldAsync(app, llm);
        var before = await File.ReadAllTextAsync(Path.Combine(app.Dir, "agentsettings.json"));

        var r = await StartAsync(alice, channel, "src/");

        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.Equal(AgentWeb.Shared.Lang.T(message), await r.Content.ReadAsStringAsync());
        Assert.Equal(before, await File.ReadAllTextAsync(Path.Combine(app.Dir, "agentsettings.json")));
        Assert.Empty((await alice.GetFromJsonAsync<List<TaskDto>>($"/api/workspace/channels/{channel}/tasks"))!);
    }

    // Richiesta annullata (client disconnesso) prima della preparazione: si ferma senza toccare le impostazioni.
    [Fact]
    public async Task ACancelledStart_StopsBeforeChangingAnything()
    {
        await using var llm = await FakeLlm.StartAsync("NO FINDINGS: letto tutto.");
        using var app = AppFor(llm);
        var (alice, channel) = await WorldAsync(app, llm);
        var before = await File.ReadAllTextAsync(Path.Combine(app.Dir, "agentsettings.json"));
        var team = app.Services.GetRequiredService<AgentWeb.Web.AuditTeam>();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            team.StartAsync(channel, Alice, isAdmin: true, "src/", new CancellationToken(canceled: true)));

        Assert.Equal(before, await File.ReadAllTextAsync(Path.Combine(app.Dir, "agentsettings.json")));
        Assert.Empty((await alice.GetFromJsonAsync<List<TaskDto>>($"/api/workspace/channels/{channel}/tasks"))!);
    }

    // Un revisore omonimo spento da un admin: errore chiaro prima di toccare canale e configurazione, a ogni tentativo.
    [Fact]
    public async Task ADisabledTeamAgent_StopsTheAudit_BeforeTouchingTheChannel()
    {
        await using var llm = await FakeLlm.StartAsync("NO FINDINGS: letto tutto.");
        using var app = AppFor(llm);
        var seed = Seed(llm);
        seed.LocalAgents.Add(new() { Name = "security-auditor", Enabled = false, Prompt = "Spento da un admin.", Llm = new() { Kind = LlmKinds.OpenAI, Url = llm.Url + "/v1", ApiKey = "k", DefaultModel = "capo" } });
        await File.WriteAllTextAsync(Path.Combine(app.Dir, "agentsettings.json"), JsonSerializer.Serialize(seed));
        var before = await File.ReadAllTextAsync(Path.Combine(app.Dir, "agentsettings.json"));
        await app.CreateUserAsync(Alice, admin: true);
        var alice = await app.LoginAsync(Alice);
        var channel = (await (await alice.PostAsJsonAsync("/api/workspace/channels", new NewChannelRequest("audit"))).Content.ReadFromJsonAsync<ChannelDto>())!.Id;
        var messagesBefore = (await alice.GetFromJsonAsync<List<MessageDto>>($"/api/workspace/channels/{channel}/messages"))!.Count;

        foreach (var attempt in new[] { 1, 2 })
        {
            var r = await StartAsync(alice, channel, "src/");
            Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
            Assert.Equal(AgentWeb.Shared.Lang.T("audit.agentDisabled", "security-auditor"), await r.Content.ReadAsStringAsync());
        }
        Assert.Empty((await alice.GetFromJsonAsync<ChannelAgentsDto>($"/api/workspace/channels/{channel}/agents"))!.Agents);
        Assert.Equal(messagesBefore, (await alice.GetFromJsonAsync<List<MessageDto>>($"/api/workspace/channels/{channel}/messages"))!.Count);
        Assert.Equal(before, await File.ReadAllTextAsync(Path.Combine(app.Dir, "agentsettings.json")));
    }

    // Il piano fisso vale solo per il coordinatore degli audit, e solo con i revisori presenti nel canale.
    [Fact]
    public void FixedPlan_OnlyForTheLead_WithTheReviewersInTheChannel()
    {
        Assert.Null(AgentWeb.Web.AuditTeam.FixedPlan("Capo", "x", Team));
        var plan = AgentWeb.Web.AuditTeam.FixedPlan("Audit-Lead", " src/App.cs ", ["audit-lead", "bug-auditor", "performance-auditor"])!;
        Assert.Equal(["bug-auditor", "performance-auditor"], plan.Select(s => s.Agent));
        Assert.All(plan, s => Assert.Contains("src/App.cs", s.Question));
        Assert.All(plan, s => Assert.DoesNotContain("{input}", s.Question));
    }

    [Fact]
    public async Task TooLongTarget_IsA400()
    {
        await using var llm = await FakeLlm.StartAsync("NO FINDINGS: letto tutto.");
        using var app = AppFor(llm);
        var (alice, channel) = await WorldAsync(app, llm);

        var r = await StartAsync(alice, channel, new string('x', AgentWeb.Web.AuditTeam.MaxTarget + 1));

        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.DoesNotContain(Stored(app).LocalAgents, a => a.Name == "bug-auditor");
    }

    // Un daemon in testa alle impostazioni non diventa il modello dei revisori: usano solo quello configurato.
    [Fact]
    public async Task TheReviewers_UseTheConfiguredModel_NeverAnotherAgentsDaemonOrKey()
    {
        await using var llm = await FakeLlm.StartAsync("NO FINDINGS: letto tutto.");
        using var app = AppFor(llm);
        var seed = Seed(llm);
        seed.LocalAgents.Insert(0, new() { Name = "SulMac", Prompt = "Gira sul computer di Bob.", Llm = new() { Kind = LlmKinds.Daemon, Url = Bob, DefaultModel = "claude" } });
        await File.WriteAllTextAsync(Path.Combine(app.Dir, "agentsettings.json"), JsonSerializer.Serialize(seed));
        await app.CreateUserAsync(Alice, admin: true);
        var alice = await app.LoginAsync(Alice);
        var channel = (await (await alice.PostAsJsonAsync("/api/workspace/channels", new NewChannelRequest("audit"))).Content.ReadFromJsonAsync<ChannelDto>())!;

        Assert.Equal(HttpStatusCode.OK, (await StartAsync(alice, channel.Id, "src/")).StatusCode);

        var team = Stored(app).LocalAgents.Where(a => Team.Contains(a.Name)).ToList();
        Assert.Equal(4, team.Count);
        Assert.All(team, a => Assert.Equal((LlmKinds.OpenAI, "revisore", "chiave-audit"), (a.Llm.Kind, a.Llm.DefaultModel, a.Llm.ApiKey)));
        Assert.All(team, a => Assert.Null(a.DaemonOwner));
    }

    // Una Audit:Llm presente ma non valida (URL sbagliato): 400 con l'errore dei revisori, mai un 500, file intatto.
    [Fact]
    public async Task FirstAudit_WithAnInvalidConfiguredModel_IsA400_NamingTheReviewers()
    {
        await using var llm = await FakeLlm.StartAsync("NO FINDINGS: letto tutto.");
        using var app = AppFor(llm, new() { ["Audit:Llm:Url"] = "non-un-url" });
        var (alice, channel) = await WorldAsync(app, llm);
        var before = await File.ReadAllTextAsync(Path.Combine(app.Dir, "agentsettings.json"));

        var r = await StartAsync(alice, channel, "src/");

        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        var body = await r.Content.ReadAsStringAsync();
        Assert.StartsWith(AgentWeb.Shared.Lang.T("audit.llmInvalid", "").Trim()[..20], body);
        Assert.Contains("bug-auditor", body);
        Assert.Equal(before, await File.ReadAllTextAsync(Path.Combine(app.Dir, "agentsettings.json")));
    }

    // Un agente che era già invalido nel file non è colpa di Audit:Llm: l'errore lo dice, e il file resta com'era.
    [Fact]
    public async Task AnAgentAlreadyInvalid_IsReportedAsSuch_NotAsAnAuditModelError()
    {
        await using var llm = await FakeLlm.StartAsync("NO FINDINGS: letto tutto.");
        using var app = AppFor(llm);
        var (alice, channel) = await WorldAsync(app, llm);
        var path = Path.Combine(app.Dir, "agentsettings.json");
        var broken = JsonSerializer.Deserialize<AgentSettings>(await File.ReadAllTextAsync(path))!;
        broken.LocalAgents.Add(new() { Name = "Rotto", Prompt = "p", Llm = new() { Kind = LlmKinds.OpenAI, Url = llm.Url + "/v1", DefaultModel = "" } });
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(broken)); // a mano: Save lo rifiuterebbe
        var before = await File.ReadAllTextAsync(path);

        var r = await StartAsync(alice, channel, "src/");

        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        var body = await r.Content.ReadAsStringAsync();
        Assert.Contains("Rotto", body);
        Assert.Contains(AgentWeb.Shared.Lang.T("audit.settingsInvalid", "").Trim()[..20], body);
        Assert.Equal(before, await File.ReadAllTextAsync(path));
    }

    // I revisori non leggono disco né repository: niente strumenti sui file, e il prompt dice di rispondere NO ACCESS
    // invece di inventare finding; il coordinatore non riempie un ambito non letto.
    [Fact]
    public async Task TheReviewers_CannotReadFiles_AndAreToldToSayNoAccess()
    {
        await using var llm = await FakeLlm.StartAsync("NO FINDINGS: letto tutto.");
        using var app = AppFor(llm);
        var (alice, channel) = await WorldAsync(app, llm);

        Assert.Equal(HttpStatusCode.OK, (await StartAsync(alice, channel, "src/")).StatusCode);

        var team = Stored(app).LocalAgents.Where(a => Team.Contains(a.Name)).ToList();
        Assert.Equal(4, team.Count);
        Assert.All(team, a => Assert.Empty(a.Files));
        Assert.All(team.Where(a => a.Name != "audit-lead"), a => Assert.Contains("NO ACCESS", a.Prompt));
        Assert.Contains("NO ACCESS", team.Single(a => a.Name == "audit-lead").Prompt);
    }

    // Audit:Llm sbagliata e un agente già invalido insieme: il messaggio riporta entrambi, non solo il primo.
    [Fact]
    public async Task BothAnInvalidAuditModel_AndAnInvalidAgent_AreReportedTogether()
    {
        await using var llm = await FakeLlm.StartAsync("NO FINDINGS: letto tutto.");
        using var app = AppFor(llm, new() { ["Audit:Llm:Url"] = "non-un-url" });
        var (alice, channel) = await WorldAsync(app, llm);
        var path = Path.Combine(app.Dir, "agentsettings.json");
        var broken = JsonSerializer.Deserialize<AgentSettings>(await File.ReadAllTextAsync(path))!;
        broken.LocalAgents.Add(new() { Name = "Rotto", Prompt = "p", Llm = new() { Kind = LlmKinds.OpenAI, Url = llm.Url + "/v1", DefaultModel = "" } });
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(broken));

        var r = await StartAsync(alice, channel, "src/");

        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        var body = await r.Content.ReadAsStringAsync();
        Assert.Contains("bug-auditor", body);
        Assert.Contains("Rotto", body);
        Assert.Contains(AgentWeb.Shared.Lang.T("audit.settingsInvalid", "").Trim()[..20], body);
    }

    // Il verdetto "non valutabile" è tra quelli ammessi nella riga VERDETTO del coordinatore, in ogni lingua.
    [Theory]
    [InlineData("it", "|non valutabile\"")]
    [InlineData("en", "|cannot be assessed\"")]
    public void TheLeadsVerdictLine_AllowsNotAssessable(string lang, string option) =>
        Assert.Contains(option, AgentWeb.Shared.Lang.All[lang]["audit.agent.lead.prompt"]);

    // Leggi-modifica-scrivi sotto lo stesso lock: tante modifiche in parallelo, nessuna persa.
    [Fact]
    public async Task ParallelSettingsUpdates_LoseNothing()
    {
        await using var llm = await FakeLlm.StartAsync("ok");
        using var app = AppFor(llm);
        await File.WriteAllTextAsync(Path.Combine(app.Dir, "agentsettings.json"), JsonSerializer.Serialize(Seed(llm)));
        var store = app.Services.GetRequiredService<AgentWeb.Web.AgentSettingsStore>();

        await Task.WhenAll(Enumerable.Range(0, 40).Select(i => Task.Run(() => store.Update(st =>
        {
            st.LocalAgents.Add(new() { Name = $"agente-{i}", Prompt = "p", Llm = new() { Kind = LlmKinds.OpenAI, Url = llm.Url + "/v1", ApiKey = "k", DefaultModel = "m" } });
            return true;
        }))));

        var names = Stored(app).LocalAgents.Select(a => a.Name).ToHashSet();
        Assert.All(Enumerable.Range(0, 40), i => Assert.Contains($"agente-{i}", names));
        Assert.Contains("Capo", names);
    }

    // Nel log della CLI il comando compare con il suo nome, non come "unknown".
    [Fact]
    public async Task AuditStart_FromTheCli_IsLoggedByName()
    {
        await using var llm = await FakeLlm.StartAsync("NO FINDINGS: letto tutto.");
        using var app = AppFor(llm);
        await WorldAsync(app, llm);
        var config = Path.Combine(app.Dir, "cli");
        async Task<(int Code, string Out)> Cli(string? stdin, params string[] args)
        {
            var o = new StringWriter();
            var env = new AgentWeb.Cli.CliEnvironment
            {
                In = new StringReader(stdin ?? ""), Out = o, Err = new StringWriter(), ConfigDir = config,
                CreateHandler = () => app.Server.CreateHandler(), DefaultServer = app.Server.BaseAddress.ToString(), GetEnv = _ => null,
            };
            return (await AgentWeb.Cli.CliApp.RunAsync(args, env), o.ToString());
        }

        Assert.Equal(0, (await Cli(TestApp.Password, "login", "--email", Alice, "--password-stdin")).Code);
        Assert.Equal(0, (await Cli(null, "audit", "start", "audit", "src/")).Code);
        var log = (await Cli(null, "log", "tail", "--lines", "50")).Out;
        Assert.Contains("command=audit start", log);
        Assert.DoesNotContain("command=unknown", log);
    }
}
