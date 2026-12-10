using System.Text;
using AgentWeb.Shared;
using AgentWeb.Shared.Workspace;
using Microsoft.EntityFrameworkCore;
using static AgentWeb.Shared.Lang;

namespace AgentWeb.Web;

// Piani: un task diviso in passi (sotto-task con dipendenze) affidati agli agenti del canale.
// - Un passo senza dipendenze parte subito; gli altri restano "In attesa" e partono quando i passi da cui dipendono sono fatti.
//   Se uno di quei passi fallisce o viene chiuso, il passo fallisce con il motivo (e così quelli che dipendono da lui).
// - Il task del piano resta "In attesa" finché i passi non sono tutti finiti; poi, se è di un agente, torna a lui (che compone
//   il risultato dai risultati dei passi), altrimenti (flusso avviato da una persona) si chiude da solo con i risultati.
// - Ogni passaggio di stato è un UPDATE condizionato allo stato atteso: due passi che finiscono insieme non fanno partire due volte lo stesso lavoro.
public sealed partial class WorkspaceStore
{
    // createdBy: l'agente che ha fatto il piano o la persona che ha avviato il flusso. input: il testo che sostituisce {input}.
    public async Task<List<TaskDto>> CreatePlanAsync(int channelId, int parentTaskId, string createdBy, IReadOnlyList<PlanStepDto> steps, string? input = null)
    {
        if ((input ?? "").Length > PlanRules.MaxInput) throw new ArgumentException(T("field.tooLong", T("flow.input"), PlanRules.MaxInput));
        var assignees = await PlanAssigneesAsync(channelId, steps);
        await using var db = await dbf.CreateDbContextAsync();
        var parent = await db.Tasks.SingleOrDefaultAsync(t => t.Id == parentTaskId && t.ChannelId == channelId)
            ?? throw new KeyNotFoundException(T("nf.task", parentTaskId));
        var depth = 0;
        for (var p = parent.ParentTaskId; p is { } id; depth++)
            p = await db.Tasks.Where(t => t.Id == id).Select(t => t.ParentTaskId).SingleOrDefaultAsync();
        if (depth >= PlanRules.MaxDepth) throw new ArgumentException(T("plan.tooDeep", PlanRules.MaxDepth));
        var children = await db.Tasks.Where(t => t.ParentTaskId == parentTaskId).Select(t => t.Status).ToListAsync();
        if (children.Any(s => !PlanRules.IsFinished(s))) throw new ArgumentException(T("plan.alreadyRunning", parentTaskId));
        if (children.Count + steps.Count > PlanRules.MaxChildren) throw new ArgumentException(T("plan.tooManyChildren", PlanRules.MaxChildren));

        var created = new List<TaskEntity>();
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            for (var i = 0; i < steps.Count; i++)
            {
                var s = steps[i];
                var deps = (s.After ?? []).Distinct().Order().Select(a => created[a - 1].Id).ToList();
                var title = PlanRules.Fill(s.Title, input).Trim();
                var description = PlanRules.Fill(s.Description, input).Trim(); // con {input} può superare i limiti del passo
                var t = new TaskEntity
                {
                    ChannelId = channelId, Title = title.Length > 200 ? title[..199] + "…" : title, Description = description.Length > 4000 ? description[..3999] + "…" : description,
                    Assignee = assignees[i], AssigneeIsAgent = true, Agent = assignees[i], ParentTaskId = parentTaskId, DependsOn = deps,
                    NeedsApproval = s.Approval, Status = deps.Count == 0 && !s.Approval ? WorkStatus.Todo : WorkStatus.Waiting,
                    CreatedBy = createdBy, UpdatedAt = DateTimeOffset.UtcNow,
                };
                db.Tasks.Add(t);
                await db.SaveChangesAsync(); // l'Id serve ai passi dopo (After)
                created.Add(t);
            }
            await tx.CommitAsync();
        }

        foreach (var t in created) bus.Publish(new("task", channelId, Task: ToDto(t)));
        var lines = created.Select(t => $"#{t.Id} {t.Title} → @{t.Assignee}"
            + (t.DependsOn.Count > 0 ? " " + T("plan.after", string.Join(", ", t.DependsOn.Select(d => "#" + d))) : "")
            + (t.NeedsApproval ? " " + T("plan.needsApproval") : ""));
        await PostAsync(channelId, "Sistema", AuthorKind.System, T("sys.planCreated", createdBy, parentTaskId, string.Join("\n", lines)), NoMentions, parentId: parent.MessageId);
        foreach (var t in created)
        {
            if (t.Status == WorkStatus.Todo) await EnqueueOrNoticeAsync(new(channelId, t.Assignee!, t.Id, 0));
            else if (t.DependsOn.Count == 0) await AskApprovalAsync(t, parent.MessageId); // pronto subito, ma da approvare
        }
        return created.Select(ToDto).ToList();
    }

    // Cambi di stato a mano su un piano. Un task in attesa si approva (passo da approvare, con i passi prima già fatti) o si chiude;
    // un task con passi ancora aperti non si sposta (si chiudono i passi); un passo non va nel Backlog, che il piano aspetterebbe per sempre.
    async Task EnsurePlanAllowsAsync(AppDb db, TaskEntity t, WorkStatus to)
    {
        if (t.ParentTaskId is not null && to == WorkStatus.Backlog) throw new ArgumentException(T("plan.noBacklog"));
        if (t.Status != WorkStatus.Waiting) return;
        if (await db.Tasks.AnyAsync(x => x.ParentTaskId == t.Id && x.Status != WorkStatus.Done && x.Status != WorkStatus.Failed && x.Status != WorkStatus.Closed))
            throw new ArgumentException(T("plan.waitsForSteps", t.Id));
        if (to == WorkStatus.Closed) return;
        if (to != WorkStatus.Todo || !t.NeedsApproval) throw new ArgumentException(T("plan.waitingMoves"));
        var open = await db.Tasks.Where(x => t.DependsOn.Contains(x.Id) && x.Status != WorkStatus.Done).Select(x => x.Id).ToListAsync();
        if (open.Count > 0) throw new ArgumentException(T("plan.waitsForDeps", string.Join(", ", open.Select(d => "#" + d))));
    }

    // Flusso avviato da una persona: un task "contenitore" (di nessun agente) con i passi del flusso come piano.
    public async Task<TaskDto> StartFlowAsync(int channelId, string user, FlowDto flow, string input)
    {
        await channelCache.EnsureAccessAsync(channelId, user);
        input = (input ?? "").Trim();
        if (input.Length > PlanRules.MaxInput) throw new ArgumentException(T("field.tooLong", T("flow.input"), PlanRules.MaxInput));
        await PlanAssigneesAsync(channelId, flow.Steps); // prima di creare il task: un passo senza agente nel canale non lascia un task vuoto
        var firstLine = input.ReplaceLineEndings("\n").Split('\n')[0].Trim();
        var title = firstLine.Length == 0 ? flow.Name : $"{flow.Name}: {firstLine}";
        await using var db = await dbf.CreateDbContextAsync();
        var root = new TaskEntity
        {
            ChannelId = channelId, Title = title.Length > 200 ? title[..199] + "…" : title, Description = input,
            Status = WorkStatus.Waiting, CreatedBy = user, UpdatedAt = DateTimeOffset.UtcNow,
        };
        db.Tasks.Add(root);
        await db.SaveChangesAsync();
        bus.Publish(new("task", channelId, Task: ToDto(root)));
        await PostAsync(channelId, "Sistema", AuthorKind.System, T("sys.flowStarted", user, flow.Name, root.Id), NoMentions);
        try { await CreatePlanAsync(channelId, root.Id, user, flow.Steps, input); }
        catch (Exception ex)
        {
            await SaveStatusAsync(db, root, WorkStatus.Failed, ex.Message); // es. agente tolto dal canale nel frattempo
            throw;
        }
        return ToDto(root);
    }

    // Il task del piano, dopo il turno dell'agente che l'ha diviso: aspetta i passi. Se sono già tutti finiti (passi velocissimi
    // o falliti subito) riparte qui, perché nessun passo che finisce lo troverebbe più "In attesa".
    public async Task WaitForPlanAsync(int taskId, string note)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var parked = await db.Tasks.Where(t => t.Id == taskId && t.Status == WorkStatus.InProgress)
            .ExecuteUpdateAsync(u => u.SetProperty(t => t.Status, WorkStatus.Waiting).SetProperty(t => t.Result, note).SetProperty(t => t.UpdatedAt, DateTimeOffset.UtcNow));
        if (parked == 0) return;
        var t = await db.Tasks.AsNoTracking().SingleAsync(x => x.Id == taskId);
        bus.Publish(new("task", t.ChannelId, Task: ToDto(t)));
        await ResumeParentIfFinishedAsync(taskId);
    }

    // Per il prompt di un passo o del task del piano: la richiesta generale, i risultati dei passi da cui dipende,
    // e (per chi ha fatto il piano) i risultati di tutti i passi.
    public async Task<string> PlanContextAsync(TaskDto task)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var sb = new StringBuilder();
        if (task.ParentTaskId is { } pid && await db.Tasks.AsNoTracking().FirstOrDefaultAsync(t => t.Id == pid) is { } parent)
            sb.Append(T("agent.prompt.planParent", parent.Id, parent.Title, Short(parent.Description, 2000)));
        if (task.DependsOn is { Count: > 0 } deps)
        {
            var inputs = await db.Tasks.AsNoTracking().Where(t => deps.Contains(t.Id)).OrderBy(t => t.Id).ToListAsync();
            sb.Append(T("agent.prompt.planInputs", string.Join("\n\n", inputs.Select(StepResult))));
        }
        var steps = await db.Tasks.AsNoTracking().Where(t => t.ParentTaskId == task.Id).OrderBy(t => t.Id).ToListAsync();
        if (steps.Count > 0) sb.Append(T("agent.prompt.planSteps", string.Join("\n\n", steps.Select(StepResult))));
        return sb.ToString();
    }

    static string StepResult(TaskEntity t) => $"#{t.Id} [{t.Status}] {t.Title} (@{t.Assignee}):\n{Short(t.Result ?? "", 3000)}";

    static string Short(string s, int max) => s.Length <= max ? s : s[..max] + "…";

    // Gli assegnatari dei passi: agenti del canale (lo stesso nome scritto come nel canale), uno per passo.
    async Task<List<string>> PlanAssigneesAsync(int channelId, IReadOnlyList<PlanStepDto> steps)
    {
        var errors = PlanRules.Validate(steps);
        if (errors.Count > 0) throw new ArgumentException(string.Join(" ", errors));
        var inChannel = await ChannelAgentNamesAsync(channelId);
        return steps.Select(s => inChannel.FirstOrDefault(a => a.Equals(s.Assignee.Trim().TrimStart('@'), StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException(T("ws.assigneeNotInChannel", s.Assignee))).ToList();
    }

    // Un passo ha cambiato stato: se è finito, i passi che dipendono da lui possono partire (o falliscono con lui),
    // e se il piano è tutto finito torna a chi l'ha fatto.
    async Task AdvancePlanAsync(TaskEntity changed)
    {
        if (changed.ParentTaskId is not { } parentId || !PlanRules.IsFinished(changed.Status)) return;
        await using var db = await dbf.CreateDbContextAsync();
        var finished = new Queue<int>([changed.Id]);
        while (finished.TryDequeue(out var doneId))
        {
            var steps = await db.Tasks.AsNoTracking().Where(t => t.ParentTaskId == parentId).ToListAsync();
            var byId = steps.ToDictionary(t => t.Id);
            foreach (var t in steps.Where(t => t.Status == WorkStatus.Waiting && t.DependsOn.Contains(doneId)))
            {
                // Un passo da cui dipende non riuscito (o sparito): questo non può farsi, e fallisce con il motivo.
                var failedId = t.DependsOn.FirstOrDefault(d => byId.GetValueOrDefault(d) is null or { Status: WorkStatus.Failed or WorkStatus.Closed });
                if (failedId != 0)
                {
                    if (await MoveAsync(db, t.Id, WorkStatus.Waiting, WorkStatus.Failed, T("plan.depFailed", failedId))) finished.Enqueue(t.Id);
                }
                else if (t.DependsOn.All(d => byId[d].Status == WorkStatus.Done))
                {
                    if (t.NeedsApproval) await AskApprovalAsync(t, await ThreadOfAsync(db, parentId));
                    else if (await MoveAsync(db, t.Id, WorkStatus.Waiting, WorkStatus.Todo, null)) await EnqueueOrNoticeAsync(new(t.ChannelId, t.Assignee!, t.Id, 0));
                }
            }
        }
        await ResumeParentIfFinishedAsync(parentId);
    }

    async Task ResumeParentIfFinishedAsync(int parentId)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var steps = await db.Tasks.AsNoTracking().Where(t => t.ParentTaskId == parentId).OrderBy(t => t.Id).ToListAsync();
        if (steps.Count == 0 || steps.Any(t => !PlanRules.IsFinished(t.Status))) return;
        if (await db.Tasks.FindAsync(parentId) is not { Status: WorkStatus.Waiting } parent) return;
        if (parent.AssigneeIsAgent && parent.Assignee is { } coordinator)
        {
            // Torna all'agente che l'ha diviso: compone il risultato (PlanContextAsync gli dà i risultati dei passi).
            if (await MoveAsync(db, parentId, WorkStatus.Waiting, WorkStatus.Todo, parent.Result))
                await EnqueueOrNoticeAsync(new(parent.ChannelId, coordinator, parentId, 0, parent.MessageId));
            return;
        }
        // Flusso di una persona: si chiude da solo con i risultati dei passi (fallito se un passo non è riuscito).
        var ok = steps.All(t => t.Status == WorkStatus.Done);
        var result = string.Join("\n\n", steps.Select(StepResult));
        var changed = await db.Tasks.Where(t => t.Id == parentId && t.Status == WorkStatus.Waiting)
            .ExecuteUpdateAsync(u => u.SetProperty(t => t.Status, ok ? WorkStatus.Done : WorkStatus.Failed).SetProperty(t => t.Result, result).SetProperty(t => t.UpdatedAt, DateTimeOffset.UtcNow));
        if (changed == 0) return;
        var done = await db.Tasks.AsNoTracking().SingleAsync(t => t.Id == parentId);
        bus.Publish(new("task", done.ChannelId, Task: ToDto(done)));
        await PostAsync(done.ChannelId, "Sistema", AuthorKind.System, T(ok ? "sys.planDone" : "sys.planFailed", done.Id, done.Title), NoMentions, parentId: done.MessageId);
        await AdvancePlanAsync(done); // un flusso dentro un piano: avanza anche quello di sopra
    }

    async Task<bool> MoveAsync(AppDb db, int taskId, WorkStatus from, WorkStatus to, string? result, bool onlyIfNoResult = false)
    {
        var moved = await db.Tasks.Where(t => t.Id == taskId && t.Status == from && (!onlyIfNoResult || t.Result == null))
            .ExecuteUpdateAsync(u => u.SetProperty(t => t.Status, to).SetProperty(t => t.Result, result).SetProperty(t => t.UpdatedAt, DateTimeOffset.UtcNow));
        if (moved == 0) return false;
        var t = await db.Tasks.AsNoTracking().SingleAsync(x => x.Id == taskId);
        bus.Publish(new("task", t.ChannelId, Task: ToDto(t)));
        return true;
    }

    // Una volta sola: la nota "da approvare" nel risultato fa da segno (due passi che finiscono insieme non ripetono l'avviso).
    async Task AskApprovalAsync(TaskEntity t, long? thread)
    {
        await using var db = await dbf.CreateDbContextAsync();
        if (!await MoveAsync(db, t.Id, WorkStatus.Waiting, WorkStatus.Waiting, T("plan.awaitingApproval"), onlyIfNoResult: true)) return;
        await PostAsync(t.ChannelId, "Sistema", AuthorKind.System, T("sys.planApproval", t.Id, t.Title, t.Assignee!), NoMentions, parentId: thread);
    }

    static Task<long?> ThreadOfAsync(AppDb db, int taskId) => db.Tasks.Where(t => t.Id == taskId).Select(t => t.MessageId).SingleOrDefaultAsync();
}
