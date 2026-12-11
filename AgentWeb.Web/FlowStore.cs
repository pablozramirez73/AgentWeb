using System.Text.Json;
using AgentWeb.Shared.Workspace;
using Microsoft.EntityFrameworkCore;
using static AgentWeb.Shared.Lang;

namespace AgentWeb.Web;

// Flussi riutilizzabili: li definisce chiunque usi il workspace, li avvia una persona (StartFlowAsync) o un agente
// dentro un suo task (come piano). Modificarli o eliminarli non tocca i flussi già avviati: i passi sono già task.
public sealed class FlowStore(IDbContextFactory<AppDb> dbf, ILogger<FlowStore> log)
{
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<List<FlowDto>> ListAsync(CancellationToken ct = default)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        return (await db.Flows.AsNoTracking().OrderBy(f => f.Name).Take(500).ToListAsync(ct)).Select(ToDto).ToList();
    }

    public async Task<FlowDto> GetAsync(int id, CancellationToken ct = default)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        return await db.Flows.AsNoTracking().FirstOrDefaultAsync(f => f.Id == id, ct) is { } f ? ToDto(f) : throw new KeyNotFoundException(T("nf.flow", id));
    }

    public async Task<FlowDto> FindAsync(string name, CancellationToken ct = default)
    {
        var key = Key(name ?? "");
        await using var db = await dbf.CreateDbContextAsync(ct);
        return await db.Flows.AsNoTracking().FirstOrDefaultAsync(f => f.NameKey == key, ct) is { } f ? ToDto(f) : throw new KeyNotFoundException(T("nf.flowName", name ?? ""));
    }

    // id null = nuovo. Il nome è unico (maiuscole a parte): si usa per avviarlo da MCP e dagli agenti.
    public async Task<FlowDto> SaveAsync(int? id, SaveFlowRequest req, string user, CancellationToken ct = default)
    {
        // Prima si normalizza (spazi, "@" davanti all'agente), poi si controlla: "@" da solo non è un agente.
        var steps = req?.Steps?.Select(s => s is null ? s! : s with
        {
            Title = (s.Title ?? "").Trim(), Description = (s.Description ?? "").Trim(), Assignee = (s.Assignee ?? "").Trim().TrimStart('@').Trim(),
            After = s.After is { Count: > 0 } a ? [.. a.Distinct().Order()] : null,
        }).ToList() ?? [];
        var errors = PlanRules.ValidateFlow(req is null ? null : req with { Steps = steps });
        if (errors.Count > 0) throw new ArgumentException(string.Join(" ", errors));
        var name = req!.Name.Trim();
        var key = Key(name);
        await using var db = await dbf.CreateDbContextAsync(ct);
        if (await db.Flows.AnyAsync(f => f.NameKey == key && f.Id != id, ct)) throw new FlowNameTakenException(T("flow.nameTaken", name));
        FlowEntity f;
        if (id is { } existing) f = await db.Flows.FirstOrDefaultAsync(x => x.Id == existing, ct) ?? throw new KeyNotFoundException(T("nf.flow", existing));
        else db.Flows.Add(f = new FlowEntity { CreatedBy = user });
        f.Name = name;
        f.NameKey = key;
        f.Description = (req.Description ?? "").Trim();
        f.Steps = JsonSerializer.Serialize(steps, Json);
        f.UpdatedAt = DateTimeOffset.UtcNow;
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException e) when (e.InnerException is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation })
        {
            throw new FlowNameTakenException(T("flow.nameTaken", name)); // salvato da un altro nello stesso istante
        }
        log.LogInformation("Flusso {Flow} salvato ({Steps} passi)", f.Id, steps.Count);
        return ToDto(f);
    }

    public async Task DeleteAsync(int id, CancellationToken ct = default)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        if (await db.Flows.Where(f => f.Id == id).ExecuteDeleteAsync(ct) == 0) throw new KeyNotFoundException(T("nf.flow", id));
    }

    // Il nome è unico senza distinguere le maiuscole: il DB lo garantisce sull'indice unico di NameKey.
    static string Key(string name) => name.Trim().ToLowerInvariant();

    static FlowDto ToDto(FlowEntity f) =>
        new(f.Id, f.Name, f.Description, JsonSerializer.Deserialize<List<PlanStepDto>>(f.Steps, Json) ?? [], f.CreatedBy, f.UpdatedAt);
}

// Nome di flusso già usato: è un 400 come gli altri errori di validazione (ArgumentException), ma chi crea un flusso
// "se manca" (AuditTeam) lo distingue da un errore vero e rilegge quello salvato nel frattempo.
public sealed class FlowNameTakenException(string message) : ArgumentException(message);
