using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;

using static AgentWeb.Shared.Lang;

namespace AgentWeb.Web;

// Cosa stanno facendo gli agenti: lavori in corso e ultimi completati (pagina Attività), più la telemetria
// OpenTelemetry dello stesso punto: uno span per lavoro, contatore ed istogramma della durata, numero in corso.
// shortcut: "in corso" e "recenti" sono in memoria e per replica (con più repliche ognuna mostra i suoi); lo storico per le
// Statistiche (durata, esito, token) va invece nel DB, tabella AgentRuns.
public sealed class AgentActivity
{
    public const string Name = "AgentWeb";
    public static readonly ActivitySource Source = new(Name);
    static readonly Meter Meter = new(Name);
    static readonly Counter<long> Runs = Meter.CreateCounter<long>("agentweb.agent.runs", description: "Lavori degli agenti terminati (risposte e task)");
    static readonly Histogram<double> Duration = Meter.CreateHistogram<double>("agentweb.agent.duration", "s", "Durata di un lavoro di un agente");

    public sealed record Run(Guid Id, string Agent, int ChannelId, string Kind, DateTimeOffset StartedAt, double? Seconds = null, string? Error = null);

    const int Keep = 100;
    readonly ConcurrentDictionary<Guid, Run> running = new();
    readonly ConcurrentQueue<Run> recent = new();

    readonly IDbContextFactory<AppDb> dbf;
    readonly ILogger<AgentActivity> log;

    readonly AgentLimits limits;

    public AgentActivity(IDbContextFactory<AppDb> dbf, AgentLimits limits, ILogger<AgentActivity> log)
    {
        this.dbf = dbf; this.limits = limits; this.log = log;
        Meter.CreateObservableGauge("agentweb.agent.running", () => running.Count, description: "Lavori degli agenti in corso");
    }

    // Il lavoro in corso: identità nell'albero delle esecuzioni e token. UsageChatClient ci somma ogni risposta del modello fatta
    // dentro TrackAsync (anche dagli strumenti) e prima di ogni chiamata controlla il budget.
    // Albero in processo: una delega (ask_agent) è un lavoro figlio con Parent; i suoi token contano anche nel "sottoalbero" di
    // ogni antenato, così il budget di un agente copre anche il lavoro che ha delegato. I job messi in coda da un agente
    // (menzioni, task) sono lavori a sé: collegati nell'albero (ParentRunId), con il budget del loro agente.
    public sealed class Usage(Guid runId, Guid rootId, string agent, long budget, Usage? parent)
    {
        long input, output, subtree;
        public Guid RunId => runId;
        public Guid RootId => rootId;
        public string Agent => agent;
        public long Budget => budget; // token massimi, deleghe comprese; 0 = nessun limite
        public Usage? Parent => parent;
        public long Input => Interlocked.Read(ref input);
        public long Output => Interlocked.Read(ref output);
        public long Subtree => Interlocked.Read(ref subtree);
        public string? Model { get; set; }

        public void Add(UsageDetails? d, string model)
        {
            if (d is null) return;
            var (i, o) = (d.InputTokenCount ?? 0, d.OutputTokenCount ?? 0);
            Interlocked.Add(ref input, i);
            Interlocked.Add(ref output, o);
            for (var u = this; u is not null; u = u.Parent) Interlocked.Add(ref u.subtree, i + o);
            Model = model;
        }

        // Prima di una chiamata al modello: se questo lavoro o un suo antenato ha finito il budget, ci si ferma.
        public void EnsureBudget()
        {
            for (var u = this; u is not null; u = u.Parent)
                if (u.Budget > 0 && u.Subtree >= u.Budget) throw new TokenBudgetExceededException(u.Agent, u.Budget, u.Subtree);
        }
    }
    public static readonly AsyncLocal<Usage?> Current = new();

    // kind: "risposta" o "task" dal job; "delega" quando un agente lavora per un altro (ask_agent), con token e modello suoi.
    // ct: il token del lavoro. Se è lui ad annullarlo (server che si ferma, redeploy) non è un errore e non va nello storico;
    // un'OperationCanceledException senza ct annullato (es. timeout HTTP verso l'LLM) resta un errore vero.
    public async Task TrackAsync(AgentJob job, Func<Task> work, string? kind = null, CancellationToken ct = default)
    {
        kind ??= job.TaskId is null ? "risposta" : "task";
        var run = new Run(Guid.NewGuid(), job.Agent, job.ChannelId, kind, DateTimeOffset.UtcNow);
        // Padre: il lavoro in corso in questo flusso (delega) o quello che ha messo il job in coda.
        var parent = Current.Value;
        var parentRunId = parent?.RunId ?? job.ParentRunId;
        var rootId = parent?.RootId ?? job.RootRunId ?? job.ParentRunId ?? run.Id;
        using var span = Source.StartActivity($"agent {kind}");
        span?.SetTag("agentweb.agent", job.Agent);
        span?.SetTag("agentweb.channel", job.ChannelId);
        span?.SetTag("agentweb.run", run.Id);
        span?.SetTag("agentweb.run.root", rootId);
        if (job.TaskId is { } t) span?.SetTag("agentweb.task", t);
        running[run.Id] = run;
        var usage = Current.Value = new Usage(run.Id, rootId, job.Agent, limits.TokenBudgetFor(job.Agent), parent);
        try { await TrackCoreAsync(job, work, kind, ct, run, parentRunId, rootId, usage, span); }
        finally { Current.Value = parent; } // esplicito: chi ha delegato torna al suo lavoro anche se il flusso fosse condiviso
    }

    async Task TrackCoreAsync(AgentJob job, Func<Task> work, string kind, CancellationToken ct, Run run, Guid? parentRunId, Guid rootId, Usage usage, Activity? span)
    {
        var watch = Stopwatch.StartNew();
        string? error = null;
        var cancelled = false;
        try { await work(); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { cancelled = true; throw; }
        catch (Exception ex)
        {
            error = ex.GetBaseException().Message;
            span?.SetStatus(ActivityStatusCode.Error, error);
            throw;
        }
        finally
        {
            running.TryRemove(run.Id, out _);
            var seconds = watch.Elapsed.TotalSeconds;
            if (!cancelled)
            {
                await SaveAsync(run, parentRunId, rootId, seconds, error, usage);
                recent.Enqueue(run with { Seconds = seconds, Error = error });
                while (recent.Count > Keep) recent.TryDequeue(out _);
            }
            KeyValuePair<string, object?>[] tags = [new("agent", job.Agent), new("kind", kind), new("outcome", cancelled ? "cancelled" : error is null ? "ok" : "error")];
            Runs.Add(1, tags);
            Duration.Record(seconds, tags);
        }
    }

    // Lo storico non deve mai far fallire il lavoro: un errore di salvataggio finisce nel log.
    async Task SaveAsync(Run run, Guid? parentRunId, Guid rootId, double seconds, string? error, Usage usage)
    {
        try
        {
            await using var db = await dbf.CreateDbContextAsync();
            db.AgentRuns.Add(new AgentRunEntity
            {
                RunId = run.Id, ParentRunId = parentRunId, RootRunId = rootId,
                Agent = run.Agent, ChannelId = run.ChannelId, Kind = run.Kind, StartedAt = run.StartedAt, Seconds = seconds,
                Error = error is { Length: > 2000 } ? error[..2000] : error, Model = usage.Model, InputTokens = usage.Input, OutputTokens = usage.Output,
            });
            await db.SaveChangesAsync();
        }
        catch (Exception ex) { log.LogWarning(ex, "Storico del lavoro di {Agent} non salvato", run.Agent); }
    }

    public (List<Run> Running, List<Run> Recent) Snapshot() =>
        (running.Values.OrderBy(r => r.StartedAt).ToList(), recent.Reverse().ToList());
}

// Budget di token di un lavoro finito: il lavoro si ferma con un errore leggibile (nel canale e nel task).
public sealed class TokenBudgetExceededException(string agent, long budget, long used)
    : InvalidOperationException(T("agent.budgetExceeded", agent, used, budget));
