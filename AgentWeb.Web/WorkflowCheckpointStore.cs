using System.Text.Json;
using Microsoft.Agents.AI.Workflows;
using Microsoft.Agents.AI.Workflows.Checkpointing;
using Microsoft.EntityFrameworkCore;

namespace AgentWeb.Web;

// Checkpoint dei workflow di Microsoft Agent Framework su Postgres: un workflow eseguito con il CheckpointManager di
// CreateManager salva lo stato a ogni superstep e, dopo un riavvio del server, riprende dall'ultimo checkpoint
// (CheckpointManager.GetLatestCheckpointAsync + InProcessExecution.ResumeStreamingAsync).
// Il valore resta "text" e non "jsonb": jsonb riordina le proprietà, e il JSON polimorfico di MAF vuole "$type" per primo.
// L'interfaccia di MAF (ICheckpointStore) non passa CancellationToken: le query usano CancellationToken.None.
public sealed class WorkflowCheckpointStore(IDbContextFactory<AppDb> dbf, TimeProvider time, ILogger<WorkflowCheckpointStore> log) : JsonCheckpointStore
{
    public const int MaxSessionId = 100;

    // Il CheckpointManager di MAF sopra questo store. options: servono se messaggi o stato del workflow usano tipi propri.
    public CheckpointManager CreateManager(JsonSerializerOptions? options = null) => CheckpointManager.CreateJson(this, options);

    public override async ValueTask<CheckpointInfo> CreateCheckpointAsync(string sessionId, JsonElement value, CheckpointInfo? parent = null)
    {
        Validate(sessionId);
        var key = new CheckpointInfo(sessionId, Guid.NewGuid().ToString("N"));
        var json = value.GetRawText();
        await using var db = await dbf.CreateDbContextAsync();
        db.WorkflowCheckpoints.Add(new WorkflowCheckpointEntity
        {
            SessionId = sessionId,
            CheckpointId = key.CheckpointId,
            ParentId = parent?.CheckpointId,
            Value = json,
            CreatedAt = time.GetUtcNow(),
        });
        await db.SaveChangesAsync();
        log.LogDebug("Checkpoint {Checkpoint} del workflow {Session} salvato ({Chars} caratteri)", key.CheckpointId, sessionId, json.Length);
        return key;
    }

    public override async ValueTask<JsonElement> RetrieveCheckpointAsync(string sessionId, CheckpointInfo key)
    {
        Validate(sessionId);
        ArgumentNullException.ThrowIfNull(key);
        await using var db = await dbf.CreateDbContextAsync();
        var json = await db.WorkflowCheckpoints.AsNoTracking()
            .Where(c => c.SessionId == sessionId && c.CheckpointId == key.CheckpointId)
            .Select(c => c.Value).FirstOrDefaultAsync()
            ?? throw new KeyNotFoundException($"Checkpoint '{key.CheckpointId}' del workflow '{sessionId}' non trovato.");
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    // In ordine di commit, dal più vecchio al più recente: CheckpointManager prende l'ultimo come punto di ripresa.
    // withParent: solo i checkpoint figli di quello indicato.
    public override async ValueTask<IEnumerable<CheckpointInfo>> RetrieveIndexAsync(string sessionId, CheckpointInfo? withParent = null)
    {
        Validate(sessionId);
        await using var db = await dbf.CreateDbContextAsync();
        var query = db.WorkflowCheckpoints.AsNoTracking().Where(c => c.SessionId == sessionId);
        if (withParent is not null) query = query.Where(c => c.ParentId == withParent.CheckpointId);
        var ids = await query.OrderBy(c => c.Id).Select(c => c.CheckpointId).ToListAsync();
        return ids.Select(id => new CheckpointInfo(sessionId, id)).ToList();
    }

    // Esecuzione conclusa (o abbandonata): i suoi checkpoint non servono più.
    public async Task<int> DeleteSessionAsync(string sessionId, CancellationToken ct)
    {
        Validate(sessionId);
        await using var db = await dbf.CreateDbContextAsync(ct);
        return await db.WorkflowCheckpoints.Where(c => c.SessionId == sessionId).ExecuteDeleteAsync(ct);
    }

    public async Task<bool> HasSessionAsync(string sessionId, CancellationToken ct)
    {
        Validate(sessionId);
        await using var db = await dbf.CreateDbContextAsync(ct);
        return await db.WorkflowCheckpoints.AnyAsync(c => c.SessionId == sessionId, ct);
    }

    static void Validate(string sessionId)
    {
        ArgumentException.ThrowIfNullOrEmpty(sessionId);
        if (sessionId.Length > MaxSessionId)
            throw new ArgumentException($"SessionId del workflow oltre {MaxSessionId} caratteri.", nameof(sessionId));
    }
}
