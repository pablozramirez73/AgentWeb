using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;

using static AgentWeb.Shared.Lang;

namespace AgentWeb.Web;

// Cosa stanno facendo gli agenti: lavori in corso e ultimi completati (pagina Attività), più la telemetria
// OpenTelemetry dello stesso punto: uno span per lavoro, contatore ed istogramma della durata, token per agente, numero in corso.
// Lo span segue le convenzioni GenAI (invoke_agent): gli span "chat" del modello (UseOpenTelemetry in LlmClients) e quelli
// HTTP/DB ci finiscono sotto, così in Tempo ogni lavoro mostra agente, modello e token in un solo albero.
// shortcut: "in corso" e "recenti" sono in memoria e per replica (con più repliche ognuna mostra i suoi); lo storico per le
// Statistiche (durata, esito, token) va invece nel DB, tabella AgentRuns.
public sealed class AgentActivity
{
    public const string Name = "AgentWeb";
    public static readonly ActivitySource Source = new(Name);
    static readonly Meter Meter = new(Name);
    static readonly Counter<long> Runs = Meter.CreateCounter<long>("agentweb.agent.runs", description: "Lavori degli agenti terminati (risposte e task)");
    static readonly Histogram<double> Duration = Meter.CreateHistogram<double>("agentweb.agent.duration", "s", "Durata di un lavoro di un agente");
    static readonly Counter<long> Tokens = Meter.CreateCounter<long>("agentweb.agent.tokens", "{token}", "Token usati dagli agenti, per agente e tipo (input/output)");

    // Nomi degli attributi (OpenTelemetry GenAI semantic conventions) e operazione dello span di un lavoro.
    public const string InvokeAgent = "invoke_agent";
    public static class Tags
    {
        public const string Operation = "gen_ai.operation.name";
        public const string AgentName = "gen_ai.agent.name";
        public const string ResponseModel = "gen_ai.response.model";
        public const string InputTokens = "gen_ai.usage.input_tokens";
        public const string OutputTokens = "gen_ai.usage.output_tokens";
        public const string ErrorType = "error.type";
    }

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

    // Token del lavoro in corso: UsageChatClient ci somma ogni risposta del modello fatta dentro TrackAsync (anche dagli strumenti)
    // e prima di ogni chiamata controlla il budget. Una delega (ask_agent) è un lavoro figlio con Parent: i suoi token contano
    // anche in quelli di ogni antenato ("sottoalbero"), così il budget di un agente copre anche il lavoro che ha delegato.
    public sealed class Usage(string agent, long budget, Usage? parent)
    {
        long input, output, subtree;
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
        using var span = Source.StartActivity($"{InvokeAgent} {job.Agent}");
        span?.SetTag(Tags.Operation, InvokeAgent);
        span?.SetTag(Tags.AgentName, job.Agent);
        span?.SetTag("agentweb.agent", job.Agent); // nome storico, per le query già salvate
        span?.SetTag("agentweb.kind", kind);
        span?.SetTag("agentweb.channel", job.ChannelId);
        if (job.TaskId is { } t) span?.SetTag("agentweb.task", t);
        running[run.Id] = run;
        var usage = Current.Value = new Usage(job.Agent, limits.TokenBudgetFor(job.Agent), Current.Value);
        var watch = Stopwatch.StartNew();
        string? error = null;
        var cancelled = false;
        try { await work(); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { cancelled = true; throw; }
        catch (Exception ex)
        {
            error = ex.GetBaseException().Message;
            span?.SetStatus(ActivityStatusCode.Error, error);
            span?.SetTag(Tags.ErrorType, ex.GetBaseException().GetType().FullName);
            throw;
        }
        finally
        {
            running.TryRemove(run.Id, out _);
            var seconds = watch.Elapsed.TotalSeconds;
            if (!cancelled)
            {
                await SaveAsync(run, seconds, error, usage);
                recent.Enqueue(run with { Seconds = seconds, Error = error });
                while (recent.Count > Keep) recent.TryDequeue(out _);
            }
            var outcome = cancelled ? "cancelled" : error is null ? "ok" : "error";
            KeyValuePair<string, object?>[] tags = [new("agent", job.Agent), new("kind", kind), new("outcome", outcome)];
            Runs.Add(1, tags);
            Duration.Record(seconds, tags);
            RecordUsage(span, job.Agent, kind, outcome, usage);
        }
    }

    // Token e modello del lavoro sullo span e nel contatore per agente. Niente contenuti (prompt, risposte): solo numeri e nomi.
    static void RecordUsage(Activity? span, string agent, string kind, string outcome, Usage usage)
    {
        span?.SetTag("agentweb.outcome", outcome);
        if (usage.Model is { } model) span?.SetTag(Tags.ResponseModel, model);
        if (usage.Input == 0 && usage.Output == 0) return;
        span?.SetTag(Tags.InputTokens, usage.Input);
        span?.SetTag(Tags.OutputTokens, usage.Output);
        KeyValuePair<string, object?>[] input = [new("agent", agent), new("kind", kind), new("type", "input")];
        KeyValuePair<string, object?>[] output = [new("agent", agent), new("kind", kind), new("type", "output")];
        Tokens.Add(usage.Input, input);
        Tokens.Add(usage.Output, output);
    }

    // Lo storico non deve mai far fallire il lavoro: un errore di salvataggio finisce nel log.
    async Task SaveAsync(Run run, double seconds, string? error, Usage usage)
    {
        try
        {
            await using var db = await dbf.CreateDbContextAsync();
            db.AgentRuns.Add(new AgentRunEntity
            {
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
