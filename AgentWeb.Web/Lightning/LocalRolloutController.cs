using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace AgentWeb.Web.Lightning;

// Controller locale: prende i rollout in queuing, li marca running con un nuovo attempt, lancia l'agente come
// sottoprocesso e riporta succeeded/failed. Gira nello stesso processo del gateway e usa direttamente lo store,
// quindi passa dalle stesse validazioni di transizione delle API.
//
// Sicurezza: il comando viene solo dall'allowlist in configurazione (Lightning:Controller:Agents), mai dal payload;
// l'agente parte con un ambiente pulito (niente connection string o segreti del server) più le variabili AGL_*.
public sealed class LocalRolloutController(
    LightningStore store,
    IOptions<LightningOptions> options,
    ILogger<LocalRolloutController> log) : BackgroundService
{
    const int ErrorTailBytes = 2048;
    static readonly string[] BaseEnvironment = ["PATH", "HOME", "LANG", "LC_ALL", "TMPDIR", "TEMP", "TMP", "SYSTEMROOT"];

    readonly ConcurrentDictionary<string, Process> _running = new(); // rollout_id → processo dell'attempt corrente

    public int RunningCount => _running.Count;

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
                var free = o.Controller.MaxConcurrent - _running.Count;
                if (free > 0)
                    foreach (var r in store.List(new HashSet<RolloutState> { RolloutState.Queuing }, free))
                        if (Launch(r, o, stoppingToken) is { } t) tasks.Add(t);
                await Task.Delay(poll, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }

        // Shutdown: nessun nuovo lancio; i processi ancora vivi vengono chiusi e i loro rollout marcati failed.
        await Task.WhenAll(tasks);
    }

    Task? Launch(Rollout r, LightningOptions o, CancellationToken stoppingToken)
    {
        var attemptId = NextAttempt(r.Status.LastAttemptId);
        try
        {
            store.Patch(r.RolloutId, new RolloutStatusPatch(RolloutState.Running, LastAttemptId: attemptId));
        }
        catch (Exception ex) when (ex is RolloutConflictException or KeyNotFoundException)
        {
            return null; // preso da un altro attore o cancellato nel frattempo
        }

        var agentName = r.Config.Local?.AgentClass;
        if (agentName is null || !o.Controller.Agents.TryGetValue(agentName, out var agent) || string.IsNullOrWhiteSpace(agent.Command))
        {
            Finish(r.RolloutId, attemptId, RolloutState.Failed, $"agent_class '{agentName}' non configurato in Lightning:Controller:Agents.");
            return null;
        }

        var psi = new ProcessStartInfo(agent.Command)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = agent.WorkingDirectory ?? "",
        };
        foreach (var a in agent.Arguments) psi.ArgumentList.Add(a);
        BuildEnvironment(psi.Environment, r, attemptId, o);

        Process process;
        try
        {
            process = Process.Start(psi) ?? throw new InvalidOperationException("Process.Start ha restituito null.");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Finish(r.RolloutId, attemptId, RolloutState.Failed, $"Avvio dell'agente fallito: {ex.Message}");
            return null;
        }
        _running[r.RolloutId] = process;
        log.LogInformation("Lightning: rollout {RolloutId} attempt {AttemptId} avviato (agente {Agent}, pid {Pid})", r.RolloutId, attemptId, agentName, process.Id);
        return MonitorAsync(r, attemptId, process, stoppingToken);
    }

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
                if (stderr.Length > ErrorTailBytes * 2) stderr.Remove(0, stderr.Length - ErrorTailBytes);
            }
        };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(r.Config.TimeoutSeconds));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
            process.WaitForExit(); // svuota gli ultimi eventi di stdout/stderr
            if (process.ExitCode == 0) Finish(r.RolloutId, attemptId, RolloutState.Succeeded, null);
            else
            {
                string tail;
                lock (stderr) tail = stderr.Length > ErrorTailBytes ? stderr.ToString(stderr.Length - ErrorTailBytes, ErrorTailBytes) : stderr.ToString();
                Finish(r.RolloutId, attemptId, RolloutState.Failed, $"exit code {process.ExitCode}: {tail.Trim()}");
            }
        }
        catch (OperationCanceledException)
        {
            Kill(process);
            Finish(r.RolloutId, attemptId, RolloutState.Failed,
                stoppingToken.IsCancellationRequested ? "controller arrestato" : $"timeout dopo {r.Config.TimeoutSeconds} s");
        }
        finally
        {
            _running.TryRemove(r.RolloutId, out _);
            process.Dispose();
        }
    }

    void Finish(string rolloutId, string attemptId, RolloutState state, string? error)
    {
        try
        {
            store.Patch(rolloutId, new RolloutStatusPatch(state, ErrorMessage: error), expectedAttemptId: attemptId);
            log.LogInformation("Lightning: rollout {RolloutId} attempt {AttemptId} → {State}", rolloutId, attemptId, state);
        }
        catch (Exception ex) when (ex is RolloutConflictException or KeyNotFoundException)
        {
            // Già marcato (es. dall'agente via PATCH) o cancellato: lo stato esistente vince.
            log.LogDebug("Lightning: esito di {RolloutId}/{AttemptId} non applicato: {Reason}", rolloutId, attemptId, ex.Message);
        }
    }

    static void Kill(Process p)
    {
        try { if (!p.HasExited) p.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { } // già uscito
    }

    static string NextAttempt(string? last) =>
        last is not null && int.TryParse(last, NumberStyles.None, CultureInfo.InvariantCulture, out var n)
            ? (n + 1).ToString(CultureInfo.InvariantCulture)
            : RolloutLifecycle.DefaultAttemptId;

    internal static void BuildEnvironment(IDictionary<string, string?> env, Rollout r, string attemptId, LightningOptions o)
    {
        var inherited = env.ToDictionary(kv => kv.Key, kv => kv.Value);
        env.Clear();
        foreach (var name in BaseEnvironment.Concat(o.Controller.PassThroughEnvironment))
            if (inherited.TryGetValue(name, out var v)) env[name] = v;

        // env_map del rollout: non può sovrascrivere le variabili del protocollo.
        foreach (var (k, v) in r.Config.Local?.EnvMap ?? new Dictionary<string, string>())
            if (!k.StartsWith("AGL_", StringComparison.OrdinalIgnoreCase) && !k.StartsWith("OPENAI_", StringComparison.OrdinalIgnoreCase))
                env[k] = v;

        var baseUrl = o.Controller.PublicBaseUrl!.TrimEnd('/') + LightningEndpoints.Prefix;
        var mode = r.IsTrain ? "train" : "val";
        var openAi = $"{baseUrl}/proxy/rollout/{r.RolloutId}/attempt/{attemptId}/mode/{mode}/openai/v1";
        env["AGL_OPENAI_BASE_URL"] = openAi;
        env["AGL_EVENT_URL"] = $"{baseUrl}/api/rollouts/{r.RolloutId}/attempt/{attemptId}/events";
        env["AGL_KEY"] = o.Key;
        env["AGL_ROLLOUT_ID"] = r.RolloutId;
        env["AGL_ATTEMPT_ID"] = attemptId;
        env["AGL_MODE"] = mode;
        env["AGL_INPUT"] = r.Input is { } input ? JsonSerializer.Serialize(input, LightningJson.Options) : "null";
        // Agenti invariati che usano l'SDK OpenAI: basta la base URL standard, la chiave del gateway fa da API key.
        env["OPENAI_BASE_URL"] = openAi;
        env["OPENAI_API_KEY"] = string.IsNullOrEmpty(o.Key) ? "agl-no-key" : o.Key;
    }
}
