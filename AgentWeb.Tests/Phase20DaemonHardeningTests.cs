using System.Net.Http.Json;
using System.Text.Json;
using AgentWeb.Cli;
using AgentWeb.Shared.Agents;
using AgentWeb.Shared.Workspace;

namespace AgentWeb.Tests;

// Fase 20 — daemon più robusto (dall'audit della CLI): solo https verso il server, un runtime appeso viene interrotto,
// un errore di rete sull'invio del risultato non ferma il daemon né fa rieseguire il lavoro, l'errore di un runtime
// che scrive il motivo su stdout arriva a chi l'ha chiesto.
public sealed class Phase20DaemonHardeningTests : IAsyncLifetime
{
    readonly TestApp app = new(new() { ["Agents:DaemonLeaseSeconds"] = "2", ["Agents:DaemonPollSeconds"] = "1" });
    readonly CancellationTokenSource stop = new();
    readonly StringWriter daemonLog = new();
    HttpClient alice = null!;
    string script = null!, pidFile = null!, runs = null!;
    Task<int>? daemon;

    string CliDir => Path.Combine(app.Dir, "cli-pc");

    public async Task InitializeAsync()
    {
        pidFile = Path.Combine(app.Dir, "pid.txt");
        runs = Path.Combine(app.Dir, "runs.txt");
        script = Path.Combine(app.Dir, "eco.sh");
        // Runtime finto: conta le esecuzioni; "DORMI" non risponde mai; "FALLISCI" scrive il motivo su stdout ed esce con 1.
        await File.WriteAllTextAsync(script, $$"""
            #!/bin/sh
            input=$(cat)
            echo x >> '{{runs}}'
            case "$input" in *DORMI*) echo $$ > '{{pidFile}}'; sleep 60;; esac
            case "$input" in *FALLISCI*) echo "HTTP 429: limite giornaliero del modello esaurito"; echo "session_id: 1" >&2; exit 1;; esac
            echo "eco: fatto"
            """);
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var settings = new AgentSettings
        {
            LocalAgents = [new() { Name = "Locale", Prompt = "Sei un agente locale.", Llm = new() { Kind = LlmKinds.Daemon, Url = "alice@test.it", DefaultModel = "eco" } }],
        };
        await File.WriteAllTextAsync(Path.Combine(app.Dir, "agentsettings.json"), JsonSerializer.Serialize(settings));
        await app.CreateUserAsync("alice@test.it");
        alice = await app.LoginAsync("alice@test.it");
    }

    public async Task DisposeAsync() { stop.Cancel(); if (daemon is not null) await daemon; app.Dispose(); }

    CliEnvironment Env(string? stdin = null, CancellationToken cancel = default, Func<HttpMessageHandler>? handler = null, TimeSpan? timeout = null) => new()
    {
        In = new StringReader(stdin ?? ""), Out = new StringWriter(), Err = daemonLog,
        ConfigDir = CliDir, CreateHandler = handler ?? (() => app.Server.CreateHandler()), DefaultServer = app.Server.BaseAddress.ToString(),
        Cancel = cancel, DaemonHeartbeat = TimeSpan.FromMilliseconds(300), DaemonRetry = TimeSpan.FromMilliseconds(50),
        DaemonTimeout = timeout ?? Daemon.DefaultTimeout,
        Log = new CliLog(CliLogLevel.Debug, Path.Combine(app.Dir, "daemon.log"), CliLogLevel.Off, TextWriter.Null, json: false),
    };

    async Task StartDaemonAsync(Func<HttpMessageHandler>? handler = null, TimeSpan? timeout = null)
    {
        Assert.Equal(0, await CliApp.RunAsync(["login", "--email", "alice@test.it", "--password-stdin"], Env(TestApp.Password)));
        var env = Env(cancel: stop.Token, handler: handler, timeout: timeout);
        daemon = Task.Run(() => Daemon.RunAsync(ConnectAs(env), env, [Daemon.ParseRuntime($"eco={script}")], "pc-di-alice", [], 1));
        await Until(async () => (await alice.GetFromJsonAsync<List<MachineDto>>("/api/daemon/machines"))!.Count == 1, "il daemon non si è registrato");
    }

    ApiClient ConnectAs(CliEnvironment env)
    {
        var store = new CredentialStore(CliDir);
        var http = new HttpClient(env.CreateHandler()) { BaseAddress = CliApp.ServerUri(app.Server.BaseAddress.ToString()) };
        return new ApiClient(http, store, store.Load()!, env.Log);
    }

    async Task<int> ChannelAsync(string name)
    {
        var c = (await (await alice.PostAsJsonAsync("/api/workspace/channels", new NewChannelRequest(name, false))).Content.ReadFromJsonAsync<ChannelDto>())!.Id;
        (await alice.PostAsJsonAsync($"/api/workspace/channels/{c}/agents", new { name = "Locale" })).EnsureSuccessStatusCode();
        return c;
    }

    async Task<MessageDto> WaitMessageAsync(int channel, Func<MessageDto, bool> match, int seconds = 20)
    {
        MessageDto? found = null;
        List<MessageDto> seen = [];
        try
        {
            await Until(async () => (found = (seen = (await alice.GetFromJsonAsync<List<MessageDto>>($"/api/workspace/channels/{channel}/messages"))!).FirstOrDefault(match)) is not null,
                "messaggio atteso non arrivato", seconds);
        }
        catch (Xunit.Sdk.XunitException) { Assert.Fail("messaggio atteso non arrivato; nel canale: " + string.Join(" | ", seen.Select(m => $"{m.Author}: {m.Text}"))); }
        return found!;
    }

    static async Task Until(Func<Task<bool>> condition, string why, int seconds = 15)
    {
        var end = DateTime.UtcNow.AddSeconds(seconds);
        while (!await condition())
        {
            Assert.True(DateTime.UtcNow < end, why);
            await Task.Delay(100);
        }
    }

    [Theory]
    [InlineData("https://agent.example.com", true)]
    [InlineData("https://agent.example.com:8443/base/", true)]
    [InlineData("http://localhost:5294", true)]
    [InlineData("http://127.0.0.1:5294/", true)]
    [InlineData("http://[::1]:5294", true)]
    [InlineData("http://agent.example.com", false)]
    [InlineData("http://192.168.1.10:5294", false)]
    [InlineData("agent.example.com:5294", false)]
    [InlineData("ftp://agent.example.com", false)]
    [InlineData("non un indirizzo", false)]
    public void TheServer_MustBeHttps_ExceptOnThisComputer(string server, bool ok)
    {
        if (ok) Assert.EndsWith("/", CliApp.ServerUri(server).ToString());
        else Assert.Equal(ExitCodes.Usage, Assert.Throws<CliException>(() => CliApp.ServerUri(server)).ExitCode);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("1441")]
    public async Task ATimeoutOutOfRange_IsRefused_WithItsOwnMessage(string minutes)
    {
        var err = new StringWriter();
        var code = await CliApp.RunAsync(["daemon", "install", "--runtime", "eco=cat", "--timeout", minutes],
            new CliEnvironment { In = new StringReader(""), Out = new StringWriter(), Err = err, ConfigDir = CliDir });
        Assert.Equal(ExitCodes.Usage, code);
        Assert.Contains("da 1 a 1440", err.ToString());
    }

    [Fact]
    public async Task Login_OverPlainHttp_IsRefusedBeforeSendingThePassword()
    {
        var sent = 0;
        var env = Env(TestApp.Password, handler: () => new Counting(app.Server.CreateHandler(), () => sent++));
        var err = new StringWriter();
        var code = await CliApp.RunAsync(["login", "--server", "http://agent.example.com", "--email", "alice@test.it", "--password-stdin"],
            new CliEnvironment { In = env.In, Out = env.Out, Err = err, ConfigDir = CliDir, CreateHandler = env.CreateHandler });
        Assert.Equal(ExitCodes.Usage, code);
        Assert.Contains("https://", err.ToString());
        Assert.Equal(0, sent);
        Assert.False(File.Exists(Path.Combine(CliDir, "credentials.json")));
    }

    [Fact]
    public async Task AHungRuntime_IsStoppedAtTheTimeout_AndTheChannelIsTold()
    {
        await StartDaemonAsync(timeout: TimeSpan.FromSeconds(2));
        var c = await ChannelAsync("appeso");
        await alice.PostAsJsonAsync($"/api/workspace/channels/{c}/messages", new NewMessageRequest("@Locale DORMI"));
        await Until(() => Task.FromResult(File.Exists(pidFile) && File.ReadAllText(pidFile).Trim().Length > 0), "il runtime non è partito");
        var pid = int.Parse((await File.ReadAllTextAsync(pidFile)).Trim());

        var m = await WaitMessageAsync(c, m => m.Text.Contains("non ha risposto entro"));
        Assert.Contains("eco", m.Text);
        await Until(() => Task.FromResult(!Alive(pid)), "il runtime appeso è ancora vivo");
        Assert.False(daemon!.IsCompleted); // il daemon continua a lavorare

        // Il lavoro dopo arriva e viene eseguito (in un altro canale: qui la cronologia con "DORMI" finirebbe nel prompt).
        var other = await ChannelAsync("dopo");
        await alice.PostAsJsonAsync($"/api/workspace/channels/{other}/messages", new NewMessageRequest("@Locale ciao"));
        await WaitMessageAsync(other, m => m.Author == "Locale" && m.Text == "eco: fatto");
    }

    [Fact]
    public async Task ANetworkErrorWhileSendingTheResult_IsRetried_WithoutStoppingTheDaemon()
    {
        var failures = 2; // le prime due consegne del risultato non arrivano
        await StartDaemonAsync(() => new FailingComplete(app.Server.CreateHandler(), () => Interlocked.Decrement(ref failures) >= 0));
        var c = await ChannelAsync("rete-instabile");
        await alice.PostAsJsonAsync($"/api/workspace/channels/{c}/messages", new NewMessageRequest("@Locale ciao"));

        await WaitMessageAsync(c, m => m.Author == "Locale" && m.Text == "eco: fatto");
        Assert.Single(await File.ReadAllLinesAsync(runs));
        Assert.False(daemon!.IsCompleted);
        Assert.Contains("result not sent, retrying", await File.ReadAllTextAsync(Path.Combine(app.Dir, "daemon.log")));
    }

    // La rete resta giù oltre tutti i tentativi: il lease scade, il server riconsegna, il daemon rimanda il risultato già pronto.
    [Fact]
    public async Task WhenEveryRetryFails_TheRedeliveryGetsTheSameResult_WithoutRunningTheRuntimeAgain()
    {
        var failures = 6; // tutti i tentativi della prima consegna
        await StartDaemonAsync(() => new FailingComplete(app.Server.CreateHandler(), () => Interlocked.Decrement(ref failures) >= 0));
        var c = await ChannelAsync("rete-giu");
        await alice.PostAsJsonAsync($"/api/workspace/channels/{c}/messages", new NewMessageRequest("@Locale ciao"));

        await WaitMessageAsync(c, m => m.Author == "Locale" && m.Text == "eco: fatto", seconds: 30);
        Assert.Single(await File.ReadAllLinesAsync(runs));
        Assert.False(daemon!.IsCompleted);
        Assert.Contains("result not sent, kept for the redelivery", await File.ReadAllTextAsync(Path.Combine(app.Dir, "daemon.log")));
    }

    [Fact]
    public async Task ARuntimeThatExplainsTheFailureOnStdout_ReachesWhoAsked()
    {
        await StartDaemonAsync();
        var c = await ChannelAsync("motivo");
        await alice.PostAsJsonAsync($"/api/workspace/channels/{c}/messages", new NewMessageRequest("@Locale FALLISCI"));
        var m = await WaitMessageAsync(c, m => m.Text.Contains("uscito con codice 1"));
        Assert.Contains("HTTP 429: limite giornaliero del modello esaurito", m.Text);
    }

    [Fact]
    public async Task Credentials_AreWrittenPrivate_FromTheStart()
    {
        Assert.Equal(0, await CliApp.RunAsync(["login", "--email", "alice@test.it", "--password-stdin"], Env(TestApp.Password)));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(CliDir, "credentials.json")));
        Assert.False(File.Exists(Path.Combine(CliDir, "credentials.json.tmp")));
    }

    static bool Alive(int pid)
    {
        try { return !System.Diagnostics.Process.GetProcessById(pid).HasExited; }
        catch (ArgumentException) { return false; }
    }

    sealed class Counting(HttpMessageHandler inner, Action onSend) : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) { onSend(); return base.SendAsync(request, ct); }
    }

    // Simula la rete che cade proprio sull'invio del risultato (il runtime ha già lavorato).
    sealed class FailingComplete(HttpMessageHandler inner, Func<bool> fail) : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            request.RequestUri!.AbsolutePath.EndsWith("/complete") && fail()
                ? throw new HttpRequestException("rete assente (test)")
                : base.SendAsync(request, ct);
    }
}
