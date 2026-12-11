using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using AgentWeb.Shared.Workspace;
using static AgentWeb.Shared.Lang;

namespace AgentWeb.Cli;

// `agentweb daemon`: esegue su questo computer gli agenti che un admin ha legato al tuo utente (LLM "daemon").
// Ogni runtime è un comando che legge il prompt da stdin e scrive la risposta su stdout (es. claude="claude -p").
// Credenziali: il processo figlio NON riceve il token di AgentWeb né le variabili AGENTWEB_*: l'ambiente è ripulito
// e resta solo una lista minima (PATH, HOME, lingua…) più le variabili chieste con --env. Il prompt passa da stdin, mai da argv.
// Revoca: se la sessione del daemon viene revocata, il primo poll o heartbeat riceve 401, i processi figli vengono
// terminati e il daemon esce con codice 3.
// Isolamento vero: con lo stesso utente del sistema il runtime potrebbe leggere ~/.config/agentweb/credentials.json.
// --as-user UTENTE lo avvia come un altro utente (sudo -n -u UTENTE), che quel file non può leggerlo. Serve una regola sudoers
// senza password solo verso quell'utente, es.:  tu ALL=(agentweb-runner) NOPASSWD: ALL
// Segreti: il computer ha una chiave P-256 (daemon-key.pem, 0600) e manda al server solo la pubblica. I valori che le persone
// inseriscono nelle schede "segreto" arrivano cifrati per lei, si aprono qui e restano in daemon-secrets.json (0600);
// il runtime li riceve come variabili d'ambiente, solo quelli del suo agente. Con --as-user sudo azzera l'ambiente: niente segreti.
public static class Daemon
{
    public sealed record Runtime(string Name, string File, List<string> Args);

    static readonly string[] SafeEnv = ["PATH", "HOME", "USER", "LOGNAME", "SHELL", "LANG", "LC_ALL", "LC_CTYPE", "TMPDIR", "TERM"];
    const int MaxOutput = 200_000;
    // Un runtime appeso non deve tenere occupato il daemon: il server smette di aspettare dopo 15 minuti (Agents:DaemonTimeoutMinutes).
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(14);
    const int CompleteAttempts = 6; // ~1 minuto di tentativi; poi il risultato resta in `done` e torna alla riconsegna

    // "nome=comando arg1 arg2". shortcut: argomenti separati da spazi, senza virgolette; per comandi complessi usare uno script.
    public static Runtime ParseRuntime(string spec)
    {
        var eq = spec.IndexOf('=');
        var parts = eq > 0 ? spec[(eq + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries) : [];
        if (eq <= 0 || parts.Length == 0) throw new CliException(T("daemon.badRuntime", spec), ExitCodes.Usage);
        return new(spec[..eq].Trim(), parts[0], parts.Skip(1).ToList());
    }

    public static async Task<int> RunAsync(ApiClient api, CliEnvironment env, List<Runtime> runtimes, string machine, List<string> passEnv, int parallel, string? asUser = null, TimeSpan? timeout = null)
    {
        CheckOptions(runtimes.Count, passEnv, asUser);
        var byName = runtimes.ToDictionary(r => r.Name, StringComparer.OrdinalIgnoreCase);
        var done = new ConcurrentDictionary<string, DaemonResult>(); // consegne già eseguite: una riconsegna non rilancia il runtime
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(env.Cancel);
        using var key = DaemonKeys.LoadOrCreate(env.ConfigDir);
        var secrets = new Secrets(key, DaemonKeys.Public(key), new SecretVault(env.ConfigDir));
        // L'email nel log di launchd/systemd è mascherata come nel file di log (niente PII nei log).
        env.Err.WriteLine(T(asUser is null ? "daemon.listening" : "daemon.listeningAs", machine, CliLog.MaskEmail(api.UserName), api.Server, string.Join(", ", byName.Keys), asUser));
        env.Log.Info("daemon", "started", ("machine", machine), ("runtimes", string.Join(",", byName.Keys)), ("parallel", parallel),
            ("isolated", asUser is not null), ("passEnv", passEnv.Count), ("server", api.Server));
        return await RunWorkersAsync(api, env, byName, done, stop, machine, passEnv, parallel, asUser, secrets, timeout ?? env.DaemonTimeout);
    }

    // Errori d'uso prima di qualsiasi richiesta al server (anche da `daemon install`).
    public static void CheckOptions(int runtimes, List<string> passEnv, string? asUser)
    {
        if (runtimes == 0) throw new CliException(T("cli.needRuntime"), ExitCodes.Usage);
        if (asUser is not null && !System.Text.RegularExpressions.Regex.IsMatch(asUser, "^[A-Za-z_][A-Za-z0-9_.-]{0,31}$"))
            throw new CliException(T("daemon.badUser", asUser), ExitCodes.Usage);
        if (asUser is not null && passEnv.Count > 0)
            throw new CliException(T("daemon.envWithUser"), ExitCodes.Usage);
        if (passEnv.FirstOrDefault(n => n.StartsWith("AGENTWEB_", StringComparison.OrdinalIgnoreCase)) is { } bad)
            throw new CliException(T("daemon.noAgentwebVars", bad), ExitCodes.Usage);
    }

    sealed record Secrets(System.Security.Cryptography.ECDiffieHellman Key, DaemonKey Public, SecretVault Vault);

    // Scarica i segreti cifrati per questo computer, li apre e li salva; poi conferma, così il server cancella il testo cifrato.
    // Un segreto che non si apre (chiave cambiata, dati alterati) si conferma con l'errore: chi l'ha inviato lo vede nel thread.
    static async Task SyncSecretsAsync(ApiClient api, CliEnvironment env, Secrets s, CancellationToken ct)
    {
        using var r = await api.SendRawAsync(HttpMethod.Get, "api/daemon/secrets", null, ct);
        if (!r.IsSuccessStatusCode) return; // server vecchio (404) o rete: si riprova alla prossima consegna
        foreach (var secret in await r.Content.ReadFromJsonAsync<List<SealedSecretDto>>(CliJson.Options, ct) ?? [])
        {
            string? error = null;
            try
            {
                if (!SecretVault.ValidName(secret.Name)) throw new System.Security.Cryptography.CryptographicException(T("daemon.secretName", secret.Name));
                s.Vault.Set(secret.Agent, secret.Name, Jwe.Open(s.Key, secret.Jwe));
                env.Err.WriteLine(T("daemon.secretSaved", secret.Name, secret.Agent)); // mai il valore
                env.Log.Info("daemon", "secret saved", ("name", secret.Name), ("agent", secret.Agent));
            }
            catch (System.Security.Cryptography.CryptographicException ex) { error = ex.Message; env.Log.Error("daemon", "secret not opened", ex, ("name", secret.Name), ("agent", secret.Agent)); }
            (await api.SendRawAsync(HttpMethod.Post, $"api/daemon/secrets/{secret.Id}/ack", new SecretAckRequest(error), ct)).Dispose();
        }
    }

    static async Task<int> RunWorkersAsync(ApiClient api, CliEnvironment env, Dictionary<string, Runtime> byName, ConcurrentDictionary<string, DaemonResult> done,
        CancellationTokenSource stop, string machine, List<string> passEnv, int parallel, string? asUser, Secrets secrets, TimeSpan timeout)
    {

        async Task Worker()
        {
            while (!stop.IsCancellationRequested)
            {
                HttpResponseMessage r;
                try { r = await api.SendRawAsync(HttpMethod.Post, "api/daemon/poll", new DaemonPollRequest(machine, [.. byName.Keys], secrets.Public), stop.Token); }
                // Anche il timeout di HttpClient (TaskCanceledException senza stop): è rete lenta, non uno spegnimento.
                catch (Exception ex) when (ex is HttpRequestException || ex is TaskCanceledException && !stop.IsCancellationRequested)
                {
                    env.Err.WriteLine(T("daemon.unreachable", ex.Message));
                    env.Log.Warn("daemon", "server unreachable, retrying in 5 s", ("error", ex.Message));
                    await Task.Delay(TimeSpan.FromSeconds(5), stop.Token);
                    continue;
                }
                using var _ = r;
                if (r.StatusCode == HttpStatusCode.NoContent) continue;
                if (!r.IsSuccessStatusCode)
                {
                    env.Err.WriteLine(T("daemon.httpError", (int)r.StatusCode));
                    env.Log.Warn("daemon", "poll refused, retrying in 5 s", ("status", (int)r.StatusCode));
                    await Task.Delay(TimeSpan.FromSeconds(5), stop.Token);
                    continue;
                }
                var d = (await r.Content.ReadFromJsonAsync<DaemonDelivery>(CliJson.Options, stop.Token))!;
                using var scope = CliLog.Scope("dlv-" + d.Id[..Math.Min(8, d.Id.Length)]); // gli eventi di questa consegna
                env.Err.WriteLine($"daemon: → {d.Id[..8]} {d.Runtime}"); // mai il prompt nei log
                var replay = done.ContainsKey(d.Id);
                env.Log.Info("daemon", "delivery received", ("delivery", d.Id), ("runtime", d.Runtime), ("agent", d.Agent), ("promptChars", d.Prompt.Length), ("replay", replay));
                using var timed = env.Log.Time("daemon", "delivery finished").With("delivery", d.Id).With("runtime", d.Runtime);
                if (!done.TryGetValue(d.Id, out var result))
                {
                    // Prima di eseguire: i segreti appena inviati (la risposta che ha fatto ripartire questo lavoro) devono esserci già.
                    try { await SyncSecretsAsync(api, env, secrets, stop.Token); }
                    catch (Exception ex) when (ex is HttpRequestException || ex is TaskCanceledException && !stop.IsCancellationRequested) { }
                    result = byName.TryGetValue(d.Runtime, out var rt) ? await ExecuteAsync(api, env, rt, d, passEnv, asUser, secrets.Vault.For(d.Agent), timeout, stop.Token)
                        : new(null, T("daemon.runtimeMissing", d.Runtime));
                    done[d.Id] = result;
                    if (done.Count > 1000) done.Clear(); // basta ricordare le ultime
                }
                var accepted = await CompleteAsync(api, env, d.Id, result, stop.Token);
                timed.With("ok", result.Error is null).With("outputChars", result.Text?.Length ?? 0).With("accepted", accepted);
                // Il testo dell'errore può contenere lo stderr del runtime (e quindi pezzi del lavoro): nel log solo che è fallita.
                if (result.Error is not null) timed.Level(CliLogLevel.Warn).With("errorChars", result.Error.Length);
                env.Err.WriteLine($"daemon: ← {d.Id[..8]} {(result.Error is null ? "ok" : T("daemon.error", result.Error))}");
            }
        }

        var workers = Enumerable.Range(0, Math.Max(1, parallel)).Select(_ => Task.Run(Worker)).ToList();
        try
        {
            await await Task.WhenAny(workers); // il primo errore (es. sessione revocata) ferma tutti
            return ExitCodes.Ok;
        }
        catch (OperationCanceledException) when (env.Cancel.IsCancellationRequested) { return ExitCodes.Ok; }
        finally
        {
            stop.Cancel(); // termina i processi figli ancora attivi
            try { await Task.WhenAll(workers); } catch { /* già riportato dal primo */ }
            env.Err.WriteLine("daemon: fermato");
            env.Log.Info("daemon", "stopped", ("signal", env.Cancel.IsCancellationRequested));
        }
    }

    // Consegna il risultato. Un errore di rete non ferma il daemon e non perde il lavoro: si riprova con attesa crescente
    // e, se la rete non torna, il risultato resta in `done`: quando il lease scade il server riconsegna e si rimanda senza rieseguire.
    // true = accettato; false = rifiutato (404: già scaduta e riassegnata, o annullata) o non consegnato. 401 (revoca) si propaga.
    static async Task<bool> CompleteAsync(ApiClient api, CliEnvironment env, string id, DaemonResult result, CancellationToken stop)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var completed = await api.SendRawAsync(HttpMethod.Post, $"api/daemon/deliveries/{id}/complete", result, stop);
                return completed.IsSuccessStatusCode;
            }
            catch (Exception ex) when (ex is HttpRequestException || ex is TaskCanceledException && !stop.IsCancellationRequested)
            {
                if (attempt >= CompleteAttempts)
                {
                    env.Log.Warn("daemon", "result not sent, kept for the redelivery", ("attempts", attempt), ("error", ex.Message));
                    return false;
                }
                var wait = env.DaemonRetry * (1 << (attempt - 1));
                env.Log.Warn("daemon", "result not sent, retrying", ("attempt", attempt), ("waitMs", (int)wait.TotalMilliseconds), ("error", ex.Message));
                await Task.Delay(wait, stop);
            }
        }
    }

    // Esegue il runtime con ambiente ripulito; ogni DaemonHeartbeat conferma al server che la consegna è ancora in corso.
    // 404 sull'heartbeat = consegna annullata o riassegnata: il processo viene terminato.
    // Nessuna shell: comando e argomenti passano come lista. Ambiente ripulito; con asUser lo ripulisce anche sudo (env_reset).
    public static ProcessStartInfo StartInfo(Runtime rt, IEnumerable<string> passEnv, string? asUser, IReadOnlyDictionary<string, string>? secrets = null)
    {
        var psi = new ProcessStartInfo(asUser is null ? rt.File : "/usr/bin/sudo")
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        if (asUser is not null) foreach (var a in new[] { "-n", "-u", asUser, "-H", "--", rt.File }) psi.ArgumentList.Add(a);
        foreach (var a in rt.Args) psi.ArgumentList.Add(a);
        psi.Environment.Clear();
        foreach (var name in SafeEnv.Concat(passEnv))
            if (Environment.GetEnvironmentVariable(name) is { } v) psi.Environment[name] = v;
        // I segreti dell'agente vincono sulle variabili di sistema con lo stesso nome; con asUser sudo li toglierebbe comunque.
        if (asUser is null) foreach (var (name, value) in secrets ?? new Dictionary<string, string>()) psi.Environment[name] = value;
        return psi;
    }

    // Con asUser il daemon può segnalare sudo (tiene il suo uid reale), ma non i processi sotto, che girano come asUser (EPERM).
    // Quindi prima si uccidono quelli, come asUser e dal basso, finché sudo è vivo: morto sudo, finirebbero orfani sotto
    // init/launchd e pgrep -P non li troverebbe più. Poi il tree kill, che senza asUser basta da solo.
    static void Kill(Process process, string? asUser)
    {
        // Già uscito (fine normale) o già rilasciato: niente da fermare, e pgrep -P non troverebbe più i figli.
        try { if (process.HasExited) return; } catch (InvalidOperationException) { return; }
        if (asUser is not null)
        {
            var killer = new ProcessStartInfo("/usr/bin/sudo") { UseShellExecute = false, RedirectStandardError = true };
            foreach (var a in new[] { "-n", "-u", asUser, "--", "/bin/sh", "-c",
                "t() { for c in $(pgrep -P \"$1\"); do t \"$c\"; done; kill -KILL \"$1\" 2>/dev/null; }; for c in $(pgrep -P \"$0\"); do t \"$c\"; done",
                process.Id.ToString() }) killer.ArgumentList.Add(a);
            try { Process.Start(killer)?.WaitForExit(5000); } catch (Exception) { }
        }
        try { process.Kill(entireProcessTree: true); } catch (Exception) { }
    }

    static async Task<DaemonResult> ExecuteAsync(ApiClient api, CliEnvironment env, Runtime rt, DaemonDelivery d, List<string> passEnv, string? asUser,
        IReadOnlyDictionary<string, string> secrets, TimeSpan timeout, CancellationToken stop)
    {
        using var run = CancellationTokenSource.CreateLinkedTokenSource(stop);
        if (asUser is not null && secrets.Count > 0) env.Err.WriteLine(T("daemon.secretsAsUser", d.Agent));
        using var process = new Process { StartInfo = StartInfo(rt, passEnv, asUser, secrets) };
        try { process.Start(); }
        catch (Exception ex)
        {
            env.Log.Error("daemon", "runtime did not start", ex, ("runtime", rt.Name), ("file", rt.File));
            return new(null, T("daemon.cannotStart", rt.File, ex.Message));
        }
        env.Log.Debug("daemon", "runtime started", ("runtime", rt.Name), ("pid", process.Id), ("secrets", secrets.Count), ("isolated", asUser is not null));
        // Fuori dal callback: Cancel() esegue le registrazioni in fila, e il kill via sudo può attendere fino a 5 s per processo.
        using var kill = run.Token.Register(() => _ = Task.Run(() => Kill(process, asUser)));

        var stdout = ReadCappedAsync(process.StandardOutput);
        var stderr = ReadCappedAsync(process.StandardError);
        // Un runtime che esce subito (o non legge stdin) chiude la pipe: l'esito lo danno codice d'uscita e stderr.
        try { await process.StandardInput.WriteAsync(d.Prompt); process.StandardInput.Close(); }
        catch (IOException) { }

        var heartbeat = Task.Run(async () =>
        {
            while (!run.IsCancellationRequested)
            {
                await Task.Delay(env.DaemonHeartbeat, run.Token);
                try
                {
                    using var h = await api.SendRawAsync(HttpMethod.Post, $"api/daemon/deliveries/{d.Id}/heartbeat", null, run.Token);
                    env.Log.Trace("daemon", "heartbeat", ("status", (int)h.StatusCode));
                    if (h.StatusCode == HttpStatusCode.NotFound) { env.Log.Warn("daemon", "delivery cancelled or reassigned by the server"); return; } // annullata o riassegnata
                }
                // Rete assente o lenta per un attimo (anche il timeout di HttpClient): ci pensa il lease se dura troppo.
                catch (Exception ex) when (ex is HttpRequestException || ex is TaskCanceledException && !run.IsCancellationRequested)
                {
                    env.Log.Warn("daemon", "heartbeat failed", ("error", ex.Message));
                }
            }
        });

        var exited = process.WaitForExitAsync(CancellationToken.None);
        var expired = Task.Delay(timeout, run.Token);
        var first = await Task.WhenAny(exited, heartbeat, expired);
        if (first == expired && !expired.IsCanceled)
        {
            run.Cancel(); // il processo (e i suoi figli) viene terminato; il server riceve l'errore e non aspetta oltre
            await exited;
            try { await heartbeat; } catch (OperationCanceledException) { }
            stop.ThrowIfCancellationRequested();
            env.Log.Warn("daemon", "runtime timed out", ("runtime", rt.Name), ("minutes", timeout.TotalMinutes));
            return new(null, T("daemon.timedOut", rt.Name, timeout.TotalMinutes.ToString("0.##")));
        }
        if (first == heartbeat)
        {
            run.Cancel(); // consegna annullata (404) o sessione revocata (401): il processo si ferma subito
            await exited;
            if (heartbeat.IsFaulted) await heartbeat; // rilancia la revoca (CliException, codice 3)
            stop.ThrowIfCancellationRequested();
            return new(null, T("daemon.cancelled"));
        }
        run.Cancel();
        try { await heartbeat; } catch (OperationCanceledException) { }
        stop.ThrowIfCancellationRequested();
        var (output, error) = (await stdout, await stderr);
        // Mai l'output del runtime nel log (è la risposta dell'agente): solo codice d'uscita e dimensioni.
        env.Log.Write(process.ExitCode == 0 ? CliLogLevel.Debug : CliLogLevel.Warn, "daemon", "runtime exited", null,
            ("runtime", rt.Name), ("exitCode", process.ExitCode), ("stdoutChars", output.Length), ("stderrChars", error.Length));
        if (process.ExitCode == 0) return new(output.Trim(), null);
        // Alcuni runtime (es. hermes) scrivono il motivo su stdout e su stderr solo poche parole: allora conta anche lo stdout.
        var why = error.Trim().Length >= 120 ? error : $"{error.Trim()}\n{output.Trim()}".Trim();
        return new(null, T("daemon.exited", rt.Name, process.ExitCode, Tail(why)));
    }

    static async Task<string> ReadCappedAsync(StreamReader reader)
    {
        var sb = new StringBuilder();
        var buffer = new char[8192];
        int n;
        while ((n = await reader.ReadAsync(buffer)) > 0)
            if (sb.Length < MaxOutput) sb.Append(buffer, 0, Math.Min(n, MaxOutput - sb.Length)); // oltre il limite si legge e si scarta
        return sb.ToString();
    }

    static string Tail(string s) => s.Length <= 500 ? s.Trim() : "…" + s[^500..].Trim();

    // Avvio automatico al login: launchd (macOS) o systemd utente (Linux), con gli stessi argomenti del daemon.
    public static (string Path, string Content, string Hint) ServiceFile(string exe, IEnumerable<string> daemonArgs, string? configDir)
    {
        var args = new[] { exe, "daemon" }.Concat(daemonArgs).ToList();
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        // Il servizio non eredita l'ambiente della shell: profilo e lingua vanno scritti nel file.
        var vars = new List<(string Key, string Value)>();
        if (configDir is not null) vars.Add(("AGENTWEB_CONFIG_DIR", configDir));
        if (Code != Default) vars.Add(("AGENTWEB_LANG", Code));
        if (OperatingSystem.IsMacOS())
        {
            var path = Path.Combine(home, "Library", "LaunchAgents", "it.agentweb.daemon.plist");
            static string X(string s) => System.Security.SecurityElement.Escape(s);
            var env = vars.Count == 0 ? "" : $"<key>EnvironmentVariables</key><dict>{string.Concat(vars.Select(v => $"<key>{v.Key}</key><string>{X(v.Value)}</string>"))}</dict>";
            return (path, $"""
                <?xml version="1.0" encoding="UTF-8"?>
                <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
                <plist version="1.0"><dict>
                  <key>Label</key><string>it.agentweb.daemon</string>
                  <key>ProgramArguments</key><array>{string.Concat(args.Select(a => $"<string>{X(a)}</string>"))}</array>
                  {env}
                  <key>RunAtLoad</key><true/><key>KeepAlive</key><dict><key>SuccessfulExit</key><false/></dict>
                  <key>StandardErrorPath</key><string>{X(Path.Combine(home, "Library", "Logs", "agentweb-daemon.log"))}</string>
                </dict></plist>
                """, $"launchctl load -w {path}");
        }
        if (OperatingSystem.IsLinux())
        {
            var path = Path.Combine(home, ".config", "systemd", "user", "agentweb-daemon.service");
            static string Q(string s) => "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
            return (path, $"""
                [Unit]
                Description=AgentWeb daemon
                [Service]
                ExecStart={string.Join(' ', args.Select(Q))}
                {string.Join("\n", vars.Select(v => $"Environment={v.Key}={Q(v.Value)}"))}
                Restart=on-failure
                [Install]
                WantedBy=default.target
                """, "systemctl --user daemon-reload && systemctl --user enable --now agentweb-daemon");
        }
        throw new CliException(T("daemon.serviceUnsupported"), ExitCodes.Usage);
    }
}
