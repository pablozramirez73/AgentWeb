using AgentWeb.Shared.Workspace;
using Microsoft.EntityFrameworkCore;

namespace AgentWeb.Web;

// Coda persistente dei lavori degli agenti, in Postgres (tabella AgentJobs): un riavvio o un deploy non perde le @menzioni
// né i task in attesa. Il worker (AgentWorker) è l'unico che prende i job.
// Una sola istanza del server (scelta di progetto): la presa è un semplice UPDATE senza lease né proprietario, e all'avvio
// tutti i job "in corso" sono di un processo che non c'è più. Con più repliche servirebbero lease come in DaemonBroker.
// Limite: al massimo Capacity job in attesa o in corso (Agents:QueueCapacity, default 5000): un worker bloccato, es. LLM spento,
// non fa crescere la tabella senza fine. Un task rifiutato non si perde: resta "Da fare" e il worker lo rimette in coda
// quando non ha più lavori in attesa (svegliato dalla fine di un job) o al prossimo avvio.
public sealed class AgentQueue(IDbContextFactory<AppDb> dbf, TimeProvider time, IConfiguration config, ILogger<AgentQueue> log)
{
    public int Capacity { get; } = Math.Max(1, config.GetValue("Agents:QueueCapacity", 5_000));
    public const int MaxAttempts = 3; // prese interrotte da un crash: alla terza il job si abbandona (non deve far cadere il server per sempre)

    readonly SemaphoreSlim signal = new(0, 1); // al massimo un risveglio in sospeso: il worker, sveglio, prende tutto ciò che trova
    int pending; // job in attesa o in corso: contato qui per non interrogare il DB a ogni menzione (una sola istanza)
    int refusedTasks; // 1 = un task non è entrato in coda: il worker cerca i task orfani appena la coda si svuota

    public int Count => Volatile.Read(ref pending);

    // False se il job non è entrato in coda (coda piena o DB non raggiungibile): chi chiama lo dice a chi aspettava una risposta.
    // Un errore del DB non esce da qui (il messaggio o il task che ha generato il job è già salvato e non deve risultare fallito);
    // esce solo l'annullamento di ct.
    // Chi mette in coda dentro un lavoro di un agente (menzione, task creato con uno strumento) ne diventa il figlio nell'albero.
    public async Task<bool> EnqueueAsync(AgentJob job, CancellationToken ct = default)
    {
        if (Count >= Capacity)
        {
            log.LogWarning("Coda degli agenti piena ({Capacity}): job di {Agent} nel canale {Channel} rifiutato", Capacity, job.Agent, job.ChannelId);
            return Refused(job);
        }
        var run = AgentActivity.Current.Value;
        try
        {
            await using var db = await dbf.CreateDbContextAsync(ct);
            db.AgentJobs.Add(new AgentJobEntity
            {
                ChannelId = job.ChannelId, Agent = job.Agent, TaskId = job.TaskId, Depth = job.Depth, ThreadId = job.ParentId, MessageId = job.MessageId,
                ParentRunId = job.ParentRunId ?? run?.RunId, RootRunId = job.RootRunId ?? run?.RootId, CreatedAt = time.GetUtcNow(),
            });
            await db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            log.LogError(ex, "Job di {Agent} nel canale {Channel} non salvato nella coda", job.Agent, job.ChannelId);
            return Refused(job);
        }
        Interlocked.Increment(ref pending);
        Wake();
        return true;
    }

    // Nessun risveglio qui: a coda piena non c'è posto finché un job non finisce, ed è CompleteAsync a svegliare il worker.
    bool Refused(AgentJob job)
    {
        if (job.TaskId is not null) MarkRefusedTasks();
        return false;
    }

    public void MarkRefusedTasks() => Volatile.Write(ref refusedTasks, 1);

    void Wake()
    {
        try { signal.Release(); }
        catch (SemaphoreFullException) { } // un risveglio è già in sospeso
    }

    // Vero una volta dopo ogni rifiuto di un task: il worker allora rimette in coda i task orfani.
    public bool TakeRefusedTasks() => Interlocked.Exchange(ref refusedTasks, 0) == 1;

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

    // Finito (bene o con un errore già riportato nel canale): via dalla coda. Qualche tentativo se il DB sbaglia: una riga rimasta
    // "in corso" ripartirebbe al prossimo avvio (lavoro ripetuto). Falliti tutti, lo si scrive nel log.
    public async Task CompleteAsync(long jobId)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await using var db = await dbf.CreateDbContextAsync();
                if (await db.AgentJobs.Where(j => j.Id == jobId).ExecuteDeleteAsync() > 0) Interlocked.Decrement(ref pending);
                if (Volatile.Read(ref refusedTasks) == 1) Wake(); // c'è un posto: il worker riprova i task rifiutati
                return;
            }
            catch (Exception ex) when (attempt < 3)
            {
                log.LogWarning(ex, "Job {Job} finito ma non ancora tolto dalla coda: nuovo tentativo", jobId);
                await Task.Delay(TimeSpan.FromSeconds(attempt));
            }
        }
    }

    // Interrotto dallo spegnimento del server: torna in attesa senza contare come tentativo.
    public async Task ReleaseAsync(long jobId)
    {
        await using var db = await dbf.CreateDbContextAsync();
        await db.AgentJobs.Where(j => j.Id == jobId).ExecuteUpdateAsync(u => u
            .SetProperty(j => j.StartedAt, (DateTimeOffset?)null).SetProperty(j => j.Attempts, j => j.Attempts > 0 ? j.Attempts - 1 : 0));
    }

    // All'avvio: i job rimasti "in corso" (il server si è fermato a metà) tornano in attesa; quelli già interrotti MaxAttempts volte
    // si abbandonano: restano "in corso" e si restituiscono, il worker lo dice nel canale e solo dopo li toglie (DropAsync).
    // Così, se la ripresa si interrompe a metà, al nuovo tentativo l'avviso non è perso.
    public async Task<List<AgentJobEntity>> RecoverAsync(CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        await db.AgentJobs.Where(j => j.StartedAt != null && j.Attempts < MaxAttempts)
            .ExecuteUpdateAsync(u => u.SetProperty(j => j.StartedAt, (DateTimeOffset?)null), ct);
        var abandoned = await db.AgentJobs.AsNoTracking().Where(j => j.StartedAt != null).OrderBy(j => j.Id).ToListAsync(ct);
        foreach (var j in abandoned)
            log.LogWarning("Job {Job} di {Agent} nel canale {Channel} abbandonato dopo {Attempts} tentativi interrotti", j.Id, j.Agent, j.ChannelId, j.Attempts);
        Volatile.Write(ref pending, await db.AgentJobs.CountAsync(ct));
        return abandoned;
    }

    // Un job abbandonato, già riportato nel canale: via dalla coda.
    public Task DropAsync(long jobId) => CompleteAsync(jobId);

    // Task "Da fare" di un agente senza un job in coda: rifiutati a coda piena, o nati prima della coda persistente.
    public async Task<List<TaskEntity>> OrphanTasksAsync(CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        return await db.Tasks.AsNoTracking()
            .Where(t => t.AssigneeIsAgent && t.Assignee != null && t.Status == WorkStatus.Todo && !db.AgentJobs.Any(j => j.TaskId == t.Id))
            .OrderBy(t => t.Id).ToListAsync(ct);
    }
}
