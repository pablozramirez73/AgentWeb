using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace AgentWeb.Web.Lightning;

// Controller locale (controller/local_reconciler.py dell'originale): prende i rollout in queuing, lancia l'agente come
// sottoprocesso, li marca running con attempt "0" e riporta succeeded/failed. Gira nello stesso processo del gateway
// e usa direttamente lo store, quindi passa dalle stesse validazioni di transizione delle API.
//
// Differenze volute rispetto all'originale, per sicurezza:
// - agent_class sceglie un comando dall'allowlist (Lightning:Controller:Agents), oppure una classe Python solo se il
//   suo modulo è tra AllowedAgentModules: il payload non può mai far eseguire un comando arbitrario;
// - l'agente parte con un ambiente pulito (niente connection string o segreti del server) più le variabili AGL_*,
//   e env_map non può sovrascrivere AGL_*/OPENAI_*.
public sealed partial class LocalRolloutController(
    LightningStore store,
    IOptions<LightningOptions> options,
    ILogger<LocalRolloutController> log) : BackgroundService
{
    const int ErrorTailChars = 2048;
    static readonly string[] BaseEnvironment = ["PATH", "HOME", "LANG", "LC_ALL", "TMPDIR", "TEMP", "TMP", "SYSTEMROOT"];

    // Stesso worker dell'originale: importa "modulo:Classe" e ne esegue run() (sincrono o async).
    const string PythonWorker =
        "import sys; from agentlightning.controller.local_reconciler import _run_local_reconciler_worker; " +
        "sys.exit(_run_local_reconciler_worker(sys.argv[1]))";

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*(\.[A-Za-z_][A-Za-z0-9_]*)*(:[A-Za-z_][A-Za-z0-9_]*)?$")]
    private static partial Regex PythonClassPath();

    readonly ConcurrentDictionary<string, Process> _running = new(); // rollout_id → processo

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var o = options.Value;
        if (!o.Enabled || !o.Controller.Enabled) return;
        if (string.IsNullOrWhiteSpace(o.Controller.PublicBaseUrl))
        {
            log.LogError("Lightning:Controller:PublicBaseUrl mancante: controller locale non avviato.");
            return;
        }

        var poll = TimeSpan.FromSeconds(Math.Max(0.05, o.Controller.PollIntervalSeconds));
        var tasks = new List<Task>();
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                tasks.RemoveAll(t => t.IsCompleted);
                var free = o.Controller.MaximumSize - _running.Count;
                if (free > 0)
                    foreach (var r in store.List(new HashSet<RolloutState> { RolloutState.Queuing }, free))
                        if (Launch(r, o, stoppingToken) is { } t) tasks.Add(t);
                await Task.Delay(poll, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }

        // Shutdown: nessun nuovo lancio; i processi vivi vengono terminati e i loro rollout marcati failed.
        await Task.WhenAll(tasks);
    }

    Task? Launch(Rollout r, LightningOptions o, CancellationToken stoppingToken)
    {
        const string attemptId = RolloutLifecycle.DefaultAttemptId;
        ProcessStartInfo psi;
        try
        {
            psi = BuildStartInfo(r, attemptId, o);
        }
        catch (ArgumentException ex)
        {
            Fail(r.RolloutId, null, $"local subprocess spawn failed: {ex.Message}");
            return null;
        }

        Process process;
        try
        {
            process = Process.Start(psi) ?? throw new InvalidOperationException("Process.Start ha restituito null.");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Fail(r.RolloutId, null, $"local subprocess spawn failed: {ex.Message}");
            return null;
        }

        try
        {
            store.Patch(r.RolloutId, new RolloutStatusPatch { State = RolloutState.Running, LastAttemptId = attemptId });
        }
        catch (Exception ex) when (ex is RolloutConflictException or KeyNotFoundException)
        {
            // Preso da un altro attore o cancellato nel frattempo: il processo appena avviato non serve.
            Kill(process);
            process.Dispose();
            return null;
        }
        _running[r.RolloutId] = process;
        log.LogInformation("Lightning: rollout {RolloutId} avviato (agent_class {AgentClass}, pid {Pid})", r.RolloutId, r.Config.Local?.AgentClass, process.Id);
        return MonitorAsync(r, attemptId, process, stoppingToken);
    }

    ProcessStartInfo BuildStartInfo(Rollout r, string attemptId, LightningOptions o)
    {
        var agentClass = r.Config.Local?.AgentClass;
        if (string.IsNullOrEmpty(agentClass)) throw new ArgumentException("invalid rollout config: missing config.local.agent_class");

        ProcessStartInfo psi;
        if (o.Controller.Agents.TryGetValue(agentClass, out var agent) && !string.IsNullOrWhiteSpace(agent.Command))
        {
            psi = new ProcessStartInfo(agent.Command) { WorkingDirectory = agent.WorkingDirectory ?? "" };
            foreach (var a in agent.Arguments) psi.ArgumentList.Add(a);
        }
        else if (IsAllowedPythonClass(agentClass, o.Controller))
        {
            psi = new ProcessStartInfo(o.Controller.PythonExecutable!);
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(PythonWorker);
            psi.ArgumentList.Add(agentClass);
        }
        else throw new ArgumentException($"agent_class '{agentClass}' non ammesso (Lightning:Controller:Agents / AllowedAgentModules).");

        psi.UseShellExecute = false;
        psi.RedirectStandardInput = true; // stdin chiuso subito, come DEVNULL
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        BuildEnvironment(psi.Environment, r, attemptId, o);
        return psi;
    }

    static bool IsAllowedPythonClass(string agentClass, LocalControllerOptions c) =>
        !string.IsNullOrWhiteSpace(c.PythonExecutable)
        && PythonClassPath().IsMatch(agentClass)
        && c.AllowedAgentModules.Any(m => agentClass.StartsWith(m + ".", StringComparison.Ordinal) || agentClass.StartsWith(m + ":", StringComparison.Ordinal));

    async Task MonitorAsync(Rollout r, string attemptId, Process process, CancellationToken stoppingToken)
    {
        var stderr = new StringBuilder();
        // Le pipe vanno svuotate sempre, altrimenti un agente verboso si blocca a buffer pieno.
        process.OutputDataReceived += (_, _) => { };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            lock (stderr)
            {
                stderr.AppendLine(e.Data);
                if (stderr.Length > ErrorTailChars * 2) stderr.Remove(0, stderr.Length - ErrorTailChars);
            }
        };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        process.StandardInput.Close();

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(r.Config.TimeoutSeconds));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
            process.WaitForExit(); // svuota gli ultimi eventi di stdout/stderr
            if (process.ExitCode == 0)
            {
                Finish(r.RolloutId, attemptId, new RolloutStatusPatch { State = RolloutState.Succeeded, LastAttemptId = attemptId });
            }
            else
            {
                string tail;
                lock (stderr) tail = stderr.Length > ErrorTailChars ? stderr.ToString(stderr.Length - ErrorTailChars, ErrorTailChars) : stderr.ToString();
                var message = $"subprocess exited with code {process.ExitCode}";
                if (tail.Trim() is { Length: > 0 } t) message += $": {t}";
                Fail(r.RolloutId, attemptId, message);
            }
        }
        catch (OperationCanceledException)
        {
            Kill(process);
            Fail(r.RolloutId, attemptId, stoppingToken.IsCancellationRequested ? "local controller shutdown" : "local subprocess timed out");
        }
        finally
        {
            _running.TryRemove(r.RolloutId, out _);
            process.Dispose();
        }
    }

    void Fail(string rolloutId, string? attemptId, string error) =>
        Finish(rolloutId, attemptId, new RolloutStatusPatch { State = RolloutState.Failed, ErrorMessage = error });

    void Finish(string rolloutId, string? attemptId, RolloutStatusPatch patch)
    {
        try
        {
            store.Patch(rolloutId, patch, expectedAttemptId: attemptId);
            log.LogInformation("Lightning: rollout {RolloutId} → {State}", rolloutId, patch.State.Value);
        }
        catch (Exception ex) when (ex is RolloutConflictException or KeyNotFoundException)
        {
            // Già marcato da un altro attore o cancellato: lo stato esistente vince.
            log.LogDebug("Lightning: esito di {RolloutId} non applicato: {Reason}", rolloutId, ex.Message);
        }
    }

    static void Kill(Process p)
    {
        try { if (!p.HasExited) p.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { } // già uscito
    }

    internal static void BuildEnvironment(IDictionary<string, string?> env, Rollout r, string attemptId, LightningOptions o)
    {
        var inherited = env.ToDictionary(kv => kv.Key, kv => kv.Value);
        env.Clear();
        foreach (var name in BaseEnvironment.Concat(o.Controller.PassThroughEnvironment))
            if (inherited.TryGetValue(name, out var v)) env[name] = v;

        foreach (var (k, v) in ResolveEnvMap(r.Input, r.Config.Local?.EnvMap))
            if (!k.StartsWith("AGL_", StringComparison.OrdinalIgnoreCase) && !k.StartsWith("OPENAI_", StringComparison.OrdinalIgnoreCase))
                env[k] = v;

        var baseUrl = o.Controller.PublicBaseUrl!.TrimEnd('/') + LightningEndpoints.Prefix;
        var mode = r.IsTrain ? "train" : "val";
        var openAi = $"{baseUrl}/proxy/rollout/{r.RolloutId}/attempt/{attemptId}/mode/{mode}/openai/v1";
        env["AGL_KEY"] = o.Key;
        env["AGL_OPENAI_BASE_URL"] = openAi;
        env["AGL_EVENT_URL"] = $"{baseUrl}/api/rollouts/{r.RolloutId}/attempt/{attemptId}/events";
        // Estensioni: contesto del rollout e variabili standard dell'SDK OpenAI, così un agente invariato funziona.
        env["AGL_ROLLOUT_ID"] = r.RolloutId;
        env["AGL_ATTEMPT_ID"] = attemptId;
        env["AGL_MODE"] = mode;
        env["AGL_INPUT"] = r.Input is { } input ? input.GetRawText() : "null";
        env["OPENAI_BASE_URL"] = openAi;
        env["OPENAI_API_KEY"] = string.IsNullOrEmpty(o.Key) ? "agl-no-key" : o.Key;
    }

    // env_map: NOME → "input" | "input.a.0.b" (valore preso dall'input del rollout) | letterale.
    // Stringhe così come sono, il resto serializzato in JSON. Un path inesistente fa fallire il rollout.
    internal static Dictionary<string, string> ResolveEnvMap(JsonElement? input, IReadOnlyDictionary<string, string>? envMap)
    {
        var env = new Dictionary<string, string>();
        foreach (var (name, path) in envMap ?? new Dictionary<string, string>())
        {
            if (path != "input" && !path.StartsWith("input.", StringComparison.Ordinal)) { env[name] = path; continue; }
            JsonElement? value = input;
            foreach (var part in path.Split('.').Skip(1))
            {
                if (value is { ValueKind: JsonValueKind.Object } obj && obj.TryGetProperty(part, out var child)) value = child;
                else if (value is { ValueKind: JsonValueKind.Array } arr && part.All(char.IsAsciiDigit) && int.TryParse(part, out var i) && i < arr.GetArrayLength()) value = arr[i];
                else throw new ArgumentException($"local.env_map path not found: {path}");
            }
            env[name] = value switch
            {
                null => "null",
                { ValueKind: JsonValueKind.String } s => s.GetString()!,
                { } v => v.GetRawText(),
            };
        }
        return env;
    }
}
