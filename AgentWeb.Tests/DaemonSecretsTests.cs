using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using AgentWeb.Cli;
using AgentWeb.Shared.Agents;
using AgentWeb.Shared.Workspace;
using AgentWeb.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static AgentWeb.Shared.Lang;

namespace AgentWeb.Tests;

// JWE ECDH-ES + A256GCM: chi ha la chiave apre, chi non ce l'ha no; qualsiasi alterazione si vede.
public sealed class JweTests
{
    static (ECDiffieHellman Key, DaemonKey Public) NewKey()
    {
        var k = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        return (k, DaemonKeys.Public(k));
    }

    [Fact]
    public void SealThenOpen_RoundTrips()
    {
        var (key, pub) = NewKey();
        var jwe = Jwe.Seal(pub, "ghp_segreto è ✓");
        Assert.Equal("ghp_segreto è ✓", Jwe.Open(key, jwe));
        Assert.DoesNotContain("ghp_segreto", jwe);
        SecretRules.CheckJwe(jwe); // la forma che il server accetta
    }

    [Fact]
    public void WrongKeyOrTampering_Fails()
    {
        var (_, pub) = NewKey();
        var (other, _) = NewKey();
        var jwe = Jwe.Seal(pub, "valore");
        Assert.ThrowsAny<CryptographicException>(() => Jwe.Open(other, jwe));

        var (key, pub2) = NewKey();
        var parts = Jwe.Seal(pub2, "valore").Split('.');
        var ct = B64.Decode(parts[3]);
        ct[0] ^= 1;
        parts[3] = B64.Encode(ct);
        Assert.ThrowsAny<CryptographicException>(() => Jwe.Open(key, string.Join('.', parts)));
        // header alterato = dato autenticato diverso
        var h = parts.ToArray();
        h[0] = B64.Encode(System.Text.Encoding.UTF8.GetBytes(System.Text.Encoding.UTF8.GetString(B64.Decode(parts[0])).Replace("A256GCM", "A128GCM")));
        Assert.ThrowsAny<CryptographicException>(() => Jwe.Open(key, string.Join('.', h)));
    }

    // Lo stesso sealed.js che gira nel browser, eseguito con Node (Web Crypto è lo stesso standard): il daemon deve aprirlo.
    [Fact]
    public async Task BrowserSealedJs_IsOpenedByTheDaemon()
    {
        var node = Which("node");
        if (node is null) return; // shortcut: senza Node (sviluppo locale) il test non ha come eseguire il JS; in CI c'è
        var (key, pub) = NewKey();
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !Directory.Exists(Path.Combine(root.FullName, "AgentWeb.Shared"))) root = root.Parent;
        var module = new Uri(Path.Combine(root!.FullName, "AgentWeb.Shared", "wwwroot", "sealed.js")).AbsoluteUri;
        var script = Path.Combine(Directory.CreateTempSubdirectory("sealjs-").FullName, "run.mjs");
        await File.WriteAllTextAsync(script, $"import {{ sealEcdhEsA256Gcm }} from '{module}';\nprocess.stdout.write(await sealEcdhEsA256Gcm(process.argv[2], process.argv[3], process.argv[4]));\n");
        var psi = new ProcessStartInfo(node) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in new[] { script, pub.X, pub.Y, "token dal browser ✓" }) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var output = await p.StandardOutput.ReadToEndAsync();
        await p.WaitForExitAsync();
        Assert.True(p.ExitCode == 0, await p.StandardError.ReadToEndAsync());
        SecretRules.CheckJwe(output);
        Assert.Equal("token dal browser ✓", Jwe.Open(key, output));
    }

    static string? Which(string name) => (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
        .Select(d => Path.Combine(d, name)).FirstOrDefault(File.Exists);
}

public sealed class SecretRulesTests
{
    [Theory]
    [InlineData("SECRET: GITHUB_TOKEN | Mi serve un token", "GITHUB_TOKEN", "Mi serve un token")]
    [InlineData("  secret:OPENAI_API_KEY|chiave\naltro testo", "OPENAI_API_KEY", "chiave")]
    [InlineData("SECRET: DB_PASSWORD", "DB_PASSWORD", "DB_PASSWORD")]
    public void Marker_IsParsed(string text, string name, string question) => Assert.Equal((name, question), SecretRules.ParseMarker(text));

    [Theory]
    [InlineData("SECRET: path | x")]            // minuscolo
    [InlineData("SECRET: PATH | x")]            // variabile di sistema
    [InlineData("SECRET: AGENTWEB_TOKEN | x")]  // variabili di AgentWeb
    [InlineData("SECRET: LD_PRELOAD | x")]
    [InlineData("Ecco il risultato. SECRET: X_Y | x")] // solo all'inizio della risposta
    public void Marker_RejectsUnsafeNames(string text) => Assert.Null(SecretRules.ParseMarker(text));

    [Theory]
    [InlineData("")]
    [InlineData("a.b.c.d.e")]
    [InlineData("eyJhbGciOiJub25lIn0..AAAAAAAAAAAAAAAA.AA.AAAAAAAAAAAAAAAAAAAAAA")] // alg "none"
    public void CheckJwe_RejectsGarbage(string jwe) => Assert.Throws<ArgumentException>(() => SecretRules.CheckJwe(jwe));

    [Fact]
    public void Vault_KeepsSecretsPerAgent_InAPrivateFile()
    {
        var dir = Directory.CreateTempSubdirectory("vault-").FullName;
        var vault = new SecretVault(dir);
        vault.Set("Dev", "GITHUB_TOKEN", "uno");
        vault.Set("Ops", "GITHUB_TOKEN", "due");
        Assert.Equal("uno", new SecretVault(dir).For("dev")["GITHUB_TOKEN"]);
        Assert.Equal("due", vault.For("Ops")["GITHUB_TOKEN"]);
        Assert.Empty(vault.For(null));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(dir, SecretVault.FileName)));
    }

    [Fact]
    public void Runtime_GetsTheAgentSecrets_ButNotThroughSudo()
    {
        var secrets = new Dictionary<string, string> { ["GITHUB_TOKEN"] = "t" };
        Assert.Equal("t", Daemon.StartInfo(Daemon.ParseRuntime("eco=/bin/eco"), [], null, secrets).Environment["GITHUB_TOKEN"]);
        Assert.False(Daemon.StartInfo(Daemon.ParseRuntime("eco=/bin/eco"), [], "runner", secrets).Environment.ContainsKey("GITHUB_TOKEN"));
    }
}

// API e flusso completo: il server conserva solo testo cifrato, lo consegna solo al computer giusto e poi lo cancella.
public sealed class DaemonSecretsFlowTests : IAsyncLifetime
{
    const string Token = "ghp_test_0123456789";
    readonly TestApp app = new(new() { ["Agents:DaemonLeaseSeconds"] = "2", ["Agents:DaemonPollSeconds"] = "1" });
    HttpClient alice = null!, bob = null!;
    string script = null!;
    readonly CancellationTokenSource stop = new();
    readonly StringWriter daemonLog = new();
    Task<int>? daemon;

    string CliDir => Path.Combine(app.Dir, "cli-pc");

    public async Task InitializeAsync()
    {
        script = Path.Combine(app.Dir, "dev.sh");
        // Runtime finto: senza il token lo chiede con il marcatore; con il token conferma di averlo (senza stamparlo).
        await File.WriteAllTextAsync(script, $$"""
            #!/bin/sh
            input=$(cat)
            if [ -z "$GITHUB_TOKEN" ]; then echo "SECRET: GITHUB_TOKEN | Mi serve un token GitHub in lettura"; exit 0; fi
            if [ "$GITHUB_TOKEN" = "{{Token}}" ]; then echo "token ricevuto, lavoro fatto"; else echo "token sbagliato"; fi
            """);
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var settings = new AgentSettings
        {
            LocalAgents =
            [
                new() { Name = "Dev", Prompt = "Sviluppatore.", Llm = new() { Kind = LlmKinds.Daemon, Url = "alice@test.it", DefaultModel = "dev" } },
                new() { Name = "Server", Prompt = "p", Llm = new() { Kind = LlmKinds.OpenAI, Url = "http://127.0.0.1:9/v1", ApiKey = "k", DefaultModel = "m" } },
            ],
        };
        await File.WriteAllTextAsync(Path.Combine(app.Dir, "agentsettings.json"), JsonSerializer.Serialize(settings));
        await app.CreateUserAsync("alice@test.it");
        await app.CreateUserAsync("bob@test.it");
        alice = await app.LoginAsync("alice@test.it");
        bob = await app.LoginAsync("bob@test.it");
    }

    public async Task DisposeAsync() { stop.Cancel(); if (daemon is not null) await daemon; alice.Dispose(); bob.Dispose(); app.Dispose(); }

    CliEnvironment Env(string? stdin = null, CancellationToken cancel = default) => new()
    {
        In = new StringReader(stdin ?? ""), Out = new StringWriter(), Err = daemonLog,
        ConfigDir = CliDir, CreateHandler = () => app.Server.CreateHandler(), DefaultServer = app.Server.BaseAddress.ToString(),
        Cancel = cancel, DaemonHeartbeat = TimeSpan.FromMilliseconds(300),
    };

    static async Task Until(Func<Task<bool>> check, string what)
    {
        for (var i = 0; i < 150; i++) { if (await check()) return; await Task.Delay(100); }
        Assert.Fail(what);
    }

    async Task<int> ChannelAsync()
    {
        var c = (await (await alice.PostAsJsonAsync("/api/workspace/channels", new NewChannelRequest("sviluppo"))).Content.ReadFromJsonAsync<ChannelDto>())!.Id;
        foreach (var a in new[] { "Dev", "Server" }) (await alice.PostAsJsonAsync($"/api/workspace/channels/{c}/agents", new { name = a })).EnsureSuccessStatusCode();
        return c;
    }

    Task<HttpResponseMessage> Poll(HttpClient who, DaemonKey? key) =>
        who.PostAsJsonAsync("/api/daemon/poll", new DaemonPollRequest("pc-di-alice", ["dev"], key));

    [Fact]
    public async Task TheDaemonAsks_ThePersonAnswers_TheRuntimeGetsTheValue_TheServerNeverHasIt()
    {
        Assert.Equal(0, await CliApp.RunAsync(["login", "--email", "alice@test.it", "--password-stdin"], Env(TestApp.Password)));
        daemon = Task.Run(() => CliApp.RunAsync(["daemon", "--runtime", $"dev={script}", "--machine", "pc-di-alice"], Env(cancel: stop.Token)));
        await Until(async () => (await alice.GetFromJsonAsync<List<MachineDto>>("/api/daemon/machines"))!.Count == 1, "il daemon non si è registrato");
        var channel = await ChannelAsync();

        var task = (await (await alice.PostAsJsonAsync($"/api/workspace/channels/{channel}/tasks/from-text", new { text = "@Dev aggiorna le dipendenze" })).Content.ReadFromJsonAsync<TaskDto>())!;
        ActionCardDto? card = null;
        await Until(async () => (card = (await alice.GetFromJsonAsync<List<ActionCardDto>>($"/api/workspace/channels/{channel}/cards"))!.FirstOrDefault()) is not null,
            "la scheda segreto non è arrivata");
        Assert.Equal((CardKind.Secret, "GITHUB_TOKEN", "pc-di-alice", "alice@test.it", task.Id), (card!.Kind, card.SecretName, card.Machine, card.Audience, card.TaskId));
        // La scheda compare prima che il task passi alla persona.
        TaskDto handed = null!;
        await Until(async () => !(handed = (await alice.GetFromJsonAsync<List<TaskDto>>($"/api/workspace/channels/{channel}/tasks"))!.Single()).AssigneeIsAgent,
            "il task non è passato a chi lo ha chiesto");
        Assert.Equal(("alice@test.it", WorkStatus.Todo), (handed.Assignee, handed.Status)); // il task aspetta il segreto

        // Il browser cifra per la chiave della scheda (qui lo stesso formato con il codice C#): al server arriva solo il JWE.
        var jwe = Jwe.Seal(new DaemonKey(card.KeyX!, card.KeyY!), Token);
        Assert.Equal(HttpStatusCode.Forbidden, (await bob.PostAsJsonAsync($"/api/workspace/cards/{card.Id}/answer", new CardAnswerRequest(null, null, jwe))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await alice.PostAsJsonAsync($"/api/workspace/cards/{card.Id}/answer", new CardAnswerRequest(null, Token))).StatusCode); // in chiaro: no
        Assert.Equal(HttpStatusCode.OK, (await alice.PostAsJsonAsync($"/api/workspace/cards/{card.Id}/answer", new CardAnswerRequest(null, null, jwe))).StatusCode);

        // Il task riparte; il daemon scarica e apre il segreto prima di eseguire, il runtime lo trova nell'ambiente.
        await Until(async () => (await alice.GetFromJsonAsync<List<TaskDto>>($"/api/workspace/channels/{channel}/tasks"))!.Single().Status == WorkStatus.Done,
            "il task non è ripartito con il segreto\n" + daemonLog);
        Assert.Equal("token ricevuto, lavoro fatto", (await alice.GetFromJsonAsync<List<TaskDto>>($"/api/workspace/channels/{channel}/tasks"))!.Single().Result);

        // Sul server: nessuna traccia del valore, e dopo la consegna nemmeno del testo cifrato.
        await using (var db = await app.Services.GetRequiredService<IDbContextFactory<AppDb>>().CreateDbContextAsync())
        {
            var row = await db.ActionCards.SingleAsync();
            Assert.Null(row.Sealed);
            Assert.NotNull(row.DeliveredAt);
            Assert.False(await db.Messages.AnyAsync(m => m.Text.Contains(Token)));
        }
        var messages = (await alice.GetFromJsonAsync<List<MessageDto>>($"/api/workspace/channels/{channel}/messages"))!;
        Assert.Contains(messages, m => m.Text.Contains("🔒 GITHUB_TOKEN"));
        // Sul computer: il valore c'è, solo per Dev, in un file leggibile solo dall'utente.
        Assert.Equal(Token, new SecretVault(CliDir).For("Dev")["GITHUB_TOKEN"]);
        Assert.DoesNotContain(Token, daemonLog.ToString());
    }

    // Task chiesto da un agente: nessuna persona può compilare la scheda. Il task fallisce e nel canale c'è la causa vera.
    [Fact]
    public async Task SecretCardThatCannotBeCreated_FailsTheTask_WithTheRealCauseInTheChannel()
    {
        Assert.Equal(0, await CliApp.RunAsync(["login", "--email", "alice@test.it", "--password-stdin"], Env(TestApp.Password)));
        daemon = Task.Run(() => CliApp.RunAsync(["daemon", "--runtime", $"dev={script}", "--machine", "pc-di-alice"], Env(cancel: stop.Token)));
        await Until(async () => (await alice.GetFromJsonAsync<List<MachineDto>>("/api/daemon/machines"))!.Count == 1, "il daemon non si è registrato");
        var channel = await ChannelAsync();

        var task = (await app.Services.GetRequiredService<WorkspaceStore>().CreateTaskByAgentAsync(channel, "Server", "aggiorna le dipendenze", "", "Dev", 5))!;
        MessageDto? told = null;
        await Until(async () => (told = (await alice.GetFromJsonAsync<List<MessageDto>>($"/api/workspace/channels/{channel}/messages"))!
            .FirstOrDefault(m => m.Author == "Dev" && m.Text.Contains($"#{task.Id}"))) is not null, "l'esito del task non è nel canale\n" + daemonLog);

        var failed = (await alice.GetFromJsonAsync<List<TaskDto>>($"/api/workspace/channels/{channel}/tasks"))!.Single(t => t.Id == task.Id);
        Assert.Equal((WorkStatus.Failed, T("card.err.agentRequester", task.Id, "Server")), (failed.Status, failed.Result));
        Assert.Equal(T("agent.taskFailed", task.Id, task.Title, failed.Result!), told!.Text);
        Assert.Empty((await alice.GetFromJsonAsync<List<ActionCardDto>>($"/api/workspace/channels/{channel}/cards"))!);
    }

    [Fact]
    public async Task SecretsGoOnlyToTheComputerWithTheKey_AndAreDeletedAfterTheAck()
    {
        using var key = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        Assert.Equal(HttpStatusCode.BadRequest, (await Poll(alice, new DaemonKey("AAAA", "BBBB"))).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Poll(alice, DaemonKeys.Public(key))).StatusCode);
        var channel = await ChannelAsync();
        var store = app.Services.GetRequiredService<WorkspaceStore>();

        var card = await store.CreateSecretCardAsync(channel, "Dev", "OPENAI_API_KEY", "Chiave OpenAI?", null, null, "alice@test.it");
        Assert.Equal(DaemonKeys.Public(key), new DaemonKey(card.KeyX!, card.KeyY!));
        (await alice.PostAsJsonAsync($"/api/workspace/cards/{card.Id}/answer", new CardAnswerRequest(null, null, Jwe.Seal(DaemonKeys.Public(key), "sk-123")))).EnsureSuccessStatusCode();

        Assert.Empty((await bob.GetFromJsonAsync<List<SealedSecretDto>>("/api/daemon/secrets"))!); // bob non ha quel computer
        var pending = Assert.Single((await alice.GetFromJsonAsync<List<SealedSecretDto>>("/api/daemon/secrets"))!);
        Assert.Equal(("Dev", "OPENAI_API_KEY", "sk-123"), (pending.Agent, pending.Name, Jwe.Open(key, pending.Jwe)));
        Assert.Equal(HttpStatusCode.NotFound, (await bob.PostAsJsonAsync($"/api/daemon/secrets/{pending.Id}/ack", new SecretAckRequest(null))).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await alice.PostAsJsonAsync($"/api/daemon/secrets/{pending.Id}/ack", new SecretAckRequest(null))).StatusCode);
        Assert.Empty((await alice.GetFromJsonAsync<List<SealedSecretDto>>("/api/daemon/secrets"))!);

        // Non si apre (chiave cambiata): si dice nel thread, e il testo cifrato si cancella comunque.
        var second = await store.CreateSecretCardAsync(channel, "Dev", "DB_PASSWORD", "Password?", null, null, "alice@test.it");
        (await alice.PostAsJsonAsync($"/api/workspace/cards/{second.Id}/answer", new CardAnswerRequest(null, null, Jwe.Seal(DaemonKeys.Public(key), "x")))).EnsureSuccessStatusCode();
        var id = (await alice.GetFromJsonAsync<List<SealedSecretDto>>("/api/daemon/secrets"))!.Single().Id;
        (await alice.PostAsJsonAsync($"/api/daemon/secrets/{id}/ack", new SecretAckRequest("chiave diversa"))).EnsureSuccessStatusCode();
        var messages = (await alice.GetFromJsonAsync<List<MessageDto>>($"/api/workspace/channels/{channel}/messages"))!;
        Assert.Contains(messages, m => m.Kind == AuthorKind.System && m.Text.Contains("DB_PASSWORD") && m.Text.Contains("chiave diversa"));
    }

    // In chat, computer senza chiave: nel canale compare il motivo, che non è una risposta dell'agente da votare.
    [Fact]
    public async Task InChat_ASecretThatCannotBeAsked_IsNotRecordedAsAReply()
    {
        var channel = await ChannelAsync();
        Assert.Equal(HttpStatusCode.NoContent, (await Poll(alice, null)).StatusCode); // daemon vecchio: nessuna chiave
        (await alice.PostAsJsonAsync($"/api/workspace/channels/{channel}/messages", new NewMessageRequest("@Dev aggiorna le dipendenze"))).EnsureSuccessStatusCode();
        DaemonDelivery? work = null;
        await Until(async () =>
        {
            var r = await Poll(alice, null);
            if (r.StatusCode == HttpStatusCode.OK) work = await r.Content.ReadFromJsonAsync<DaemonDelivery>();
            return work is not null;
        }, "nessuna consegna");
        (await alice.PostAsJsonAsync($"/api/daemon/deliveries/{work!.Id}/complete", new DaemonResult("SECRET: API_KEY | Mi serve una chiave", null))).EnsureSuccessStatusCode();
        await Until(async () => (await alice.GetFromJsonAsync<List<MessageDto>>($"/api/workspace/channels/{channel}/messages"))!
            .Any(m => m.Author == "Dev" && m.Text.Contains("non ha ancora una chiave")), "il motivo non è nel canale");
        // Il lavoro è chiuso (è nello storico): da qui in poi non si registra più nulla.
        await using var db = await app.Services.GetRequiredService<IDbContextFactory<AppDb>>().CreateDbContextAsync();
        await Until(() => db.AgentRuns.AnyAsync(r => r.Agent == "Dev"), "lavoro non concluso");
        Assert.False(await db.AgentReplies.AnyAsync());
    }

    [Fact]
    public async Task ServerAgents_AndComputersWithoutKey_CannotAskForSecrets()
    {
        var channel = await ChannelAsync();
        var store = app.Services.GetRequiredService<WorkspaceStore>();
        var e1 = await Assert.ThrowsAsync<ArgumentException>(() => store.CreateSecretCardAsync(channel, "Server", "API_KEY", "?", null, null, null));
        Assert.Contains("gira sul server", e1.Message);
        Assert.Equal(HttpStatusCode.NoContent, (await Poll(alice, null)).StatusCode); // daemon vecchio: nessuna chiave
        var e2 = await Assert.ThrowsAsync<ArgumentException>(() => store.CreateSecretCardAsync(channel, "Dev", "API_KEY", "?", null, null, null));
        Assert.Contains("non ha ancora una chiave", e2.Message);
    }
}
