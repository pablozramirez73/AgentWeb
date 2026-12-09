using Microsoft.EntityFrameworkCore;

namespace AgentWeb.Web;

// Coda persistente dei lavori degli agenti, in Postgres (tabella AgentJobs): un riavvio o un deploy non perde le @menzioni
// né i task in attesa. Il worker (AgentWorker) è l'unico che prende i job: una sola istanza del server, quindi la presa è
// un semplice UPDATE senza lease. Il segnale in memoria sveglia il worker appena arriva un job.
// Limite: al massimo Capacity job in attesa o in corso (Agents:QueueCapacity, default 5000): un worker bloccato, es. LLM spento,
// non fa crescere la tabella senza fine.
public sealed class AgentQueue(IDbContextFactory<AppDb> dbf, TimeProvider time, IConfiguration config, ILogger<AgentQueue> log)
{
    public int Capacity { get; } = Math.Max(1, config.GetValue("Agents:QueueCapacity", 5_000));
    public const int MaxAttempts = 3; // prese interrotte da un crash: alla terza il job si abbandona (non deve far cadere il server per sempre)

    readonly SemaphoreSlim signal = new(0);
    int pending; // job in attesa o in corso: contato qui per non interrogare il DB a ogni menzione (una sola istanza)

    public int Count => Volatile.Read(ref pending);

    // Chi mette in coda dentro un lavoro di un agente (menzione, task creato con uno strumento) ne diventa il figlio nell'albero.
    public async Task<bool> EnqueueAsync(AgentJob job, CancellationToken ct = default)
    {
        if (Count >= Capacity)
        {
            log.LogWarning("Coda degli agenti piena ({Capacity}): job di {Agent} nel canale {Channel} scartato", Capacity, job.Agent, job.ChannelId);
            return false;
        }
        var run = AgentActivity.Current.Value;
        await using (var db = await dbf.CreateDbContextAsync(ct))
        {
            db.AgentJobs.Add(new AgentJobEntity
            {
                ChannelId = job.ChannelId, Agent = job.Agent, TaskId = job.TaskId, Depth = job.Depth, ThreadId = job.ParentId, MessageId = job.MessageId,
                ParentRunId = job.ParentRunId ?? run?.RunId, RootRunId = job.RootRunId ?? run?.RootId, CreatedAt = time.GetUtcNow(),
            });
            await db.SaveChangesAsync(ct);
        }
        Interlocked.Increment(ref pending);
        signal.Release();
        return true;
    }

    // Il job in attesa più vecchio, segnato "in corso"; null se non ce ne sono.
    public async Task<AgentJob?> TryTakeAsync(CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var row = await db.AgentJobs.Where(j => j.StartedAt == null).OrderBy(j => j.Id).FirstOrDefaultAsync(ct);
        if (row is null) return null;
        row.StartedAt = time.GetUtcNow();
        row.Attempts++;
        await db.SaveChangesAsync(ct);
        return new(row.ChannelId, row.Agent, row.TaskId, row.Depth, row.ThreadId, row.MessageId, row.Id, row.ParentRunId, row.RootRunId);
    }

    // Aspetta un nuovo job (o al massimo "poll": rete di sicurezza se un segnale andasse perso).
    public async Task WaitAsync(TimeSpan poll, CancellationToken ct) => await signal.WaitAsync(poll, ct);

    // Finito (bene o con un errore già riportato nel canale): via dalla coda.
    public async Task CompleteAsync(long jobId)
    {
        await using var db = await dbf.CreateDbContextAsync();
        if (await db.AgentJobs.Where(j => j.Id == jobId).ExecuteDeleteAsync() > 0) Interlocked.Decrement(ref pending);
    }

    // Interrotto dallo spegnimento del server: torna in attesa senza contare come tentativo.
    public async Task ReleaseAsync(long jobId)
    {
        await using var db = await dbf.CreateDbContextAsync();
        await db.AgentJobs.Where(j => j.Id == jobId).ExecuteUpdateAsync(u => u
            .SetProperty(j => j.StartedAt, (DateTimeOffset?)null).SetProperty(j => j.Attempts, j => j.Attempts > 0 ? j.Attempts - 1 : 0));
    }

    // All'avvio: i job rimasti "in corso" (il server si è fermato a metà) tornano in attesa; quelli già interrotti MaxAttempts volte
    // si abbandonano. Restituisce i task dei job abbandonati (il worker li chiude come falliti) e i task ancora in coda.
    public async Task<(List<int> AbandonedTasks, HashSet<int> QueuedTasks)> RecoverAsync(CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var abandoned = await db.AgentJobs.Where(j => j.StartedAt != null && j.Attempts >= MaxAttempts).ToListAsync(ct);
        foreach (var j in abandoned)
            log.LogWarning("Job {Job} di {Agent} nel canale {Channel} abbandonato dopo {Attempts} tentativi interrotti", j.Id, j.Agent, j.ChannelId, j.Attempts);
        if (abandoned.Count > 0) await db.AgentJobs.Where(j => j.StartedAt != null && j.Attempts >= MaxAttempts).ExecuteDeleteAsync(ct);
        await db.AgentJobs.Where(j => j.StartedAt != null).ExecuteUpdateAsync(u => u.SetProperty(j => j.StartedAt, (DateTimeOffset?)null), ct);
        var queued = await db.AgentJobs.Where(j => j.TaskId != null).Select(j => j.TaskId!.Value).ToListAsync(ct);
        Volatile.Write(ref pending, await db.AgentJobs.CountAsync(ct));
        return ([.. abandoned.Where(j => j.TaskId is not null).Select(j => j.TaskId!.Value)], [.. queued]);
    }
}
