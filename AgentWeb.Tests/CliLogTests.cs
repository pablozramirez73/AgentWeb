using System.Text.Json;
using AgentWeb.Cli;
using AgentWeb.Shared.Workspace;

namespace AgentWeb.Tests;

// Logger della CLI: livelli, file JSON ruotato e privato, correlazione, mascheramento di email e token,
// e il collegamento ai comandi (`-v`, `--log-*`, `log path`, `log tail`). Mai testo dei messaggi nei log.
public sealed class CliLogTests : IDisposable
{
    readonly string dir = Path.Combine(Path.GetTempPath(), "clilog-" + Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData("scrive pabloz73@gmail.com", "scrive pa***@gmail.com")]
    [InlineData("token awt_AbC123_xyz-9 usato", "token awt_*** usato")]
    [InlineData("Authorization: Bearer abc.def-ghi", "Authorization: Bearer ***")]
    [InlineData("jwt eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxIn0.c2lnbmF0dXJl fine", "jwt ***jwt*** fine")]
    [InlineData("password=segreta123 e api_key: \"k-1\"", "password=*** e api_key: \"***\"")]
    [InlineData("niente da nascondere", "niente da nascondere")]
    public void Redact_MasksEmailsAndSecrets(string input, string expected) => Assert.Equal(expected, CliLog.Redact(input));

    [Theory]
    [InlineData("debug", CliLogLevel.Debug)]
    [InlineData(" WARNING ", CliLogLevel.Warn)]
    [InlineData("off", CliLogLevel.Off)]
    public void Levels_Parse(string text, CliLogLevel expected)
    {
        Assert.True(CliLog.TryParse(text, out var level));
        Assert.Equal(expected, level);
    }

    [Theory]
    [InlineData("3")]
    [InlineData("verbose")]
    [InlineData("")]
    public void Levels_RejectNonsense(string text) => Assert.False(CliLog.TryParse(text, out _));

    [Fact]
    public void File_IsJsonLines_Private_Correlated_AndFiltersByLevel()
    {
        var path = Path.Combine(dir, "logs", "agentweb.log");
        using var log = new CliLog(CliLogLevel.Info, path, CliLogLevel.Off, null, json: false);
        log.Debug("test", "non scritto"); // sotto il livello del file
        using (CliLog.Scope("abc"))
        {
            using (log.Time("test", "fatto").With("n", 3)) { }
            log.Error("test", "rotto per mario@example.com", new InvalidOperationException("Bearer xyz"));
        }
        var lines = File.ReadAllLines(path);
        Assert.Equal(2, lines.Length);
        var first = JsonDocument.Parse(lines[0]).RootElement;
        Assert.Equal("info", first.GetProperty("lvl").GetString());
        Assert.Equal("abc", first.GetProperty("cid").GetString());
        Assert.Equal(3, first.GetProperty("n").GetInt32());
        Assert.True(first.GetProperty("ms").GetInt64() >= 0);
        var second = JsonDocument.Parse(lines[1]).RootElement;
        Assert.Equal("rotto per ma***@example.com", second.GetProperty("msg").GetString());
        Assert.Equal("InvalidOperationException: Bearer ***", second.GetProperty("err").GetString());
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
    }

    [Fact]
    public void File_RotatesAndKeepsTheLastFiles_TailReadsAcrossThem()
    {
        var path = Path.Combine(dir, "agentweb.log");
        using var log = new CliLog(CliLogLevel.Info, path, CliLogLevel.Off, null, json: false, maxBytes: 600);
        for (var i = 0; i < 200; i++) log.Info("test", $"evento {i}");
        Assert.True(new FileInfo(path).Length <= 600);
        Assert.True(File.Exists(Path.Combine(dir, "agentweb.1.log")));
        Assert.False(File.Exists(Path.Combine(dir, $"agentweb.{CliLog.Keep + 1}.log")));
        var tail = CliLog.Tail(path, 5, CliLogLevel.Trace);
        Assert.Equal(["evento 195", "evento 196", "evento 197", "evento 198", "evento 199"],
            tail.Select(l => JsonDocument.Parse(l).RootElement.GetProperty("msg").GetString()));
    }

    // Un percorso di log impossibile (una cartella "sotto" un file) non fa fallire nulla: il log su file si spegne.
    [Fact]
    public void UnwritableLogPath_DisablesTheFileButNotTheCommand()
    {
        Directory.CreateDirectory(dir);
        var blocker = Path.Combine(dir, "file");
        File.WriteAllText(blocker, "");
        using var log = new CliLog(CliLogLevel.Info, Path.Combine(blocker, "logs", "agentweb.log"), CliLogLevel.Off, null, json: false);
        Assert.Null(log.FilePath);
        Assert.NotNull(log.FileError);
        log.Info("test", "nessuna eccezione");
    }

    [Fact]
    public void Console_PrintsOnlyFromItsLevel_AsTextOrJson()
    {
        var text = new StringWriter();
        using (var log = new CliLog(CliLogLevel.Off, null, CliLogLevel.Warn, text, json: false))
        {
            log.Info("test", "nascosto");
            log.Warn("test", "visibile", ("k", "v"));
        }
        Assert.Matches(@"^\d\d:\d\d:\d\d\.\d{3} WARN  test: visibile k=v\s*$", text.ToString());

        var json = new StringWriter();
        using (var log = new CliLog(CliLogLevel.Off, null, CliLogLevel.Debug, json, json: true)) log.Debug("test", "dbg");
        Assert.Equal("debug", JsonDocument.Parse(json.ToString()).RootElement.GetProperty("lvl").GetString());
    }

    // Dalla CLI: ogni comando è un evento (nome, uscita, durata) senza argomenti; -v mostra le richieste HTTP;
    // log tail le rilegge. Il testo del messaggio inviato non compare mai.
    [Fact]
    public async Task Commands_AreLogged_WithoutUserText()
    {
        using var app = new TestApp();
        await app.CreateUserAsync("alice@test.it");
        var config = Path.Combine(app.Dir, "cli");
        async Task<(int Code, string Out, string Err)> Cli(string? stdin, params string[] args)
        {
            var o = new StringWriter(); var e = new StringWriter();
            var env = new CliEnvironment
            {
                In = new StringReader(stdin ?? ""), Out = o, Err = e, ConfigDir = config,
                CreateHandler = () => app.Server.CreateHandler(), DefaultServer = app.Server.BaseAddress.ToString(), GetEnv = _ => null,
            };
            return (await CliApp.RunAsync(args, env), o.ToString().Trim(), e.ToString().Trim());
        }

        Assert.Equal(0, (await Cli(TestApp.Password, "login", "--email", "alice@test.it", "--password-stdin")).Code);
        Assert.Equal(0, (await Cli(null, "channel", "create", "log")).Code);
        var verbose = await Cli(null, "message", "send", "log", "testo", "riservato", "-v");
        Assert.Equal(0, verbose.Code);
        Assert.Matches(@"DEBUG http: request method=POST path=api/workspace/channels/\d+/messages status=204", verbose.Err);
        Assert.Equal(2, (await Cli(null, "whoami", "--log-level", "rumoroso")).Code);

        var path = (await Cli(null, "log", "path")).Out;
        Assert.Equal(CliLog.DefaultFile(config), path);
        var all = await File.ReadAllTextAsync(path);
        Assert.DoesNotContain("riservato", all);
        Assert.DoesNotContain("alice@test.it", all);

        var events = (await Cli(null, "log", "tail", "--lines", "200", "--json")).Out.Split('\n').Select(l => JsonDocument.Parse(l).RootElement).ToList();
        var send = events.Single(e => e.GetProperty("msg").GetString() == "command" && e.GetProperty("command").GetString() == "message send");
        Assert.Equal(0, send.GetProperty("exit").GetInt32());
        Assert.True(send.TryGetProperty("cid", out _));
        Assert.Contains(events, e => e.GetProperty("msg").GetString() == "request" && e.GetProperty("cid").GetString() == send.GetProperty("cid").GetString());
        // Un livello non valido si rifiuta prima di aprire il log: nessun evento per quel comando.
        Assert.DoesNotContain(events, e => e.TryGetProperty("command", out var c) && c.GetString() == "whoami");

        Assert.Equal(2, (await Cli(null, "ciao", "segreto")).Code); // comando sconosciuto: nel log solo "unknown"
        var warn = (await Cli(null, "log", "tail", "--level", "warn")).Out;
        Assert.Contains("command=unknown", warn);
        Assert.DoesNotContain("segreto", await File.ReadAllTextAsync(path));
        Assert.DoesNotContain(" INFO ", warn);

        Assert.Equal(2, (await Cli(null, "log", "path", "--log-file", "none")).Code);
    }

    public void Dispose() { try { Directory.Delete(dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
}
