using System.Text.Json;
using AgentWeb.Shared.Workspace;
using Microsoft.EntityFrameworkCore;

using static AgentWeb.Shared.Lang;

namespace AgentWeb.Web;

// Flussi riutilizzabili (pagina Orchestrazioni). Li vede e li avvia chiunque sia collegato; li modifica e li elimina chi li ha
// creati o un admin. Avviarne uno crea un task con una copia dei passi: modificarlo o eliminarlo dopo non tocca i lavori avviati.
public sealed class FlowStore(IDbContextFactory<AppDb> dbf, WorkspaceStore ws, ILogger<FlowStore> log)
{
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<List<FlowDto>> ListAsync(string user, bool isAdmin, CancellationToken ct = default)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        // shortcut: i primi 500 per nome; oltre servirebbe la paginazione.
        return [.. (await db.SavedFlows.AsNoTracking().OrderBy(f => f.Name).ThenBy(f => f.Id).Take(500).ToListAsync(ct)).Select(f => ToDto(f, user, isAdmin))];
    }

    // id null = nuovo.
    public async Task<FlowDto> SaveAsync(int? id, SaveFlowRequest request, string user, bool isAdmin, CancellationToken ct = default)
    {
        var r = FlowRules.Normalize(request);
        if (FlowRules.Validate(r) is { Count: > 0 } errors) throw new ArgumentException(string.Join(" ", errors));
        await using var db = await dbf.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        SavedFlowEntity f;
        if (id is { } existing)
        {
            f = await EditableAsync(db, existing, user, isAdmin, ct);
            if (r.UpdatedAt is { } opened && opened != f.UpdatedAt) throw new ArgumentException(T("flow.err.changed"));
        }
        else db.SavedFlows.Add(f = new SavedFlowEntity { CreatedBy = user });
        (f.Name, f.Description, f.Coordinator) = (r.Name, r.Description!, r.Coordinator);
        f.Phases = JsonSerializer.Serialize(r.Phases, Json);
        var now = DateTimeOffset.UtcNow;
        f.UpdatedAt = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMicrosecond)); // la precisione di Postgres: chi salva riceve la stessa data che si rilegge
        await SaveAsync(db, f.Id, ct);
        await tx.CommitAsync(ct);
        log.LogInformation("Flusso {Flow} salvato ({Phases} fasi)", f.Id, r.Phases.Count);
        return ToDto(f, user, isAdmin);
    }

    public async Task DeleteAsync(int id, string user, bool isAdmin, CancellationToken ct = default)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        db.SavedFlows.Remove(await EditableAsync(db, id, user, isAdmin, ct));
        await SaveAsync(db, id, ct);
        await tx.CommitAsync(ct);
        log.LogInformation("Flusso {Flow} eliminato", id);
    }

    // Avvia il flusso in un canale: chi coordina e tutti gli agenti dei passi devono esserci già (li aggiunge chi ha creato il canale).
    public async Task<TaskDto> RunAsync(int id, RunFlowRequest request, string user, CancellationToken ct = default)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var f = await db.SavedFlows.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw new KeyNotFoundException(T("nf.flow", id));
        var team = (await ws.GetChannelAgentsAsync(request.ChannelId, user)).Agents; // controlla anche che il canale sia visibile
        List<Subtask> steps = [.. Phases(f).SelectMany((phase, i) => phase.Select(s => new Subtask(s.Agent, s.Instructions, i)))];
        var missing = steps.Select(s => s.Agent).Prepend(f.Coordinator).Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(a => !team.Contains(a, StringComparer.OrdinalIgnoreCase)).ToList();
        if (missing.Count > 0) throw new ArgumentException(T("flow.err.notInChannel", string.Join(", ", missing)));
        return await ws.CreateTaskAsync(request.ChannelId, new NewTaskRequest(f.Name, request.Input ?? "", f.Coordinator), user, steps);
    }

    // Eliminato da un'altra richiesta dopo la lettura: non esiste più (404), non un errore del server.
    static async Task SaveAsync(AppDb db, int id, CancellationToken ct)
    {
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { throw new KeyNotFoundException(T("nf.flow", id)); }
    }

    // FOR UPDATE (nella transazione di chi chiama): due modifiche insieme si mettono in fila e la seconda vede la prima.
    static async Task<SavedFlowEntity> EditableAsync(AppDb db, int id, string user, bool isAdmin, CancellationToken ct)
    {
        var f = (await db.SavedFlows.FromSql($"""SELECT * FROM "SavedFlows" WHERE "Id" = {id} FOR UPDATE""").ToListAsync(ct)).FirstOrDefault() ?? throw new KeyNotFoundException(T("nf.flow", id));
        return CanEdit(f, user, isAdmin) ? f : throw new UnauthorizedAccessException(T("flow.err.notYours"));
    }

    static bool CanEdit(SavedFlowEntity f, string user, bool isAdmin) => isAdmin || f.CreatedBy == user;

    static List<List<FlowStepDto>> Phases(SavedFlowEntity f) => JsonSerializer.Deserialize<List<List<FlowStepDto>>>(f.Phases, Json) ?? [];

    static FlowDto ToDto(SavedFlowEntity f, string user, bool isAdmin) =>
        new(f.Id, f.Name, f.Description, f.Coordinator, Phases(f), f.CreatedBy, f.UpdatedAt, CanEdit(f, user, isAdmin));
}
