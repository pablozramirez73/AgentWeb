using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentWeb.Shared.Workspace;
using Microsoft.Agents.AI.Workflows;

namespace AgentWeb.Web;

// Messaggi del workflow di un task. Finiscono nei checkpoint (JSON, TaskWorkflowJson): solo dati, niente servizi.
public sealed record TaskWorkflowStart(int TaskId);
// Stage: la fase del flusso (da 0; senza flusso c'è solo quella).
public sealed record Subtask(string Agent, string Question, int Stage = 0)
{
    // I risultati delle fasi precedenti, solo per chi esegue il passo (ConsultAsync): nei checkpoint stanno già in TaskPlan.
    [JsonIgnore] public IReadOnlyList<SubtaskResult> Earlier { get; init; } = [];
}
// Done: i risultati delle fasi già concluse (flussi con più fasi).
public sealed record TaskPlan(List<Subtask> Subtasks, List<SubtaskResult>? Done = null);
// Subtask null = slot senza lavoro. Plan: il piano che passa alla fase dopo, portato solo dal primo passo di ogni fase.
public sealed record SubtaskResult(int Slot, Subtask? Subtask, string? Answer, TaskPlan? Plan = null);
public sealed record TaskComposeInput(List<SubtaskResult> Results);
// L'agente vuole usare strumenti che chiedono approvazione: la card CardId è aperta nel thread del task. State è la catena
// di sessioni salvate (ToolApprovals) da riprendere con la decisione; Text è ciò che l'agente ha scritto intanto.
public sealed record ApprovalNeeded(long CardId, string State, string Text);
// La risposta della persona alla card, consegnata dal RequestPort all'esecutore "resume".
public sealed record ApprovalDecision(ApprovalNeeded Request, bool Approved, string By);
public sealed record ApprovalAnswer(bool Approved, string By);
public sealed record ApprovalCard(long CardId, string State);

[JsonSerializable(typeof(TaskWorkflowStart))]
[JsonSerializable(typeof(TaskPlan))]
[JsonSerializable(typeof(SubtaskResult))]
[JsonSerializable(typeof(TaskComposeInput))]
[JsonSerializable(typeof(ApprovalNeeded))]
[JsonSerializable(typeof(ApprovalDecision))]
internal sealed partial class TaskWorkflowJson : JsonSerializerContext;

// I lavori veri del workflow, dall'esterno (AgentWorker): il workflow decide solo ordine, parallelismo e checkpoint.
// Plan: i sotto-compiti scelti da chi coordina (vuoto = nessuna divisione); Consult: un sotto-compito affidato a un agente;
// Compose: chi coordina scrive il risultato del task con le risposte raccolte.
// Approvazione degli strumenti (facoltativa): AwaitingApproval = la card di approvazione aperta da since (null = nessuna);
// Decision = la risposta alla card (null = non ancora risposta); Resume = la sessione dell'agente riprende con la decisione.
// Stages (flussi): quanti passi ha ogni fase, in ordine; PlanAsync restituisce i passi nello stesso ordine. null = un task
// normale, una sola fase con MaxSubtasks slot. La forma del workflow dipende da qui: per riprendere un checkpoint deve restare uguale.
public sealed record TaskWorkflowSteps(
    Func<CancellationToken, Task<IReadOnlyList<Subtask>>> PlanAsync,
    Func<Subtask, CancellationToken, Task<string>> ConsultAsync,
    Func<IReadOnlyList<SubtaskResult>, CancellationToken, Task<string>> ComposeAsync,
    Func<DateTimeOffset, CancellationToken, Task<ApprovalCard?>>? AwaitingApprovalAsync = null,
    Func<long, CancellationToken, Task<ApprovalAnswer?>>? DecisionAsync = null,
    Func<ApprovalDecision, CancellationToken, Task<string>>? ResumeAsync = null,
    IReadOnlyList<int>? Stages = null);

// Un task come workflow di Microsoft Agent Framework:
//   plan ──fan-out──▶ subtask-0 … subtask-{MaxSubtasks-1} ──fan-in──▶ gather ──▶ compose ──▶ risultato
//                                                                                    │  ▲
//                                                 approvazione strumenti (RequestPort) ▼  │
//                                                                  approval ──▶ resume ──▶ risultato (o di nuovo approval)
// I sotto-compiti girano nello stesso superstep, quindi in parallelo. Ogni slot risponde sempre (anche senza lavoro),
// così la barriera del fan-in si chiude. Un flusso con più fasi ripete fan-out e fan-in: la raccolta di una fase
// ("gather", "gather-1", …) fa partire la successiva, che riceve i risultati fin lì. A ogni superstep MAF salva un checkpoint (WorkflowCheckpointStore, sessione
// "task-{id}"): dopo un riavvio il task riparte dall'ultimo, senza rifare i passi già conclusi.
public static class TaskWorkflow
{
    public const int MaxSubtasks = FlowRules.MaxParallel;

    public const string ApprovalPort = "approval";

    public static string SessionId(int taskId) => $"task-{taskId}";

    public static Workflow Build(TaskWorkflowSteps steps)
    {
        ExecutorBinding plan = new FunctionExecutor<TaskWorkflowStart>("plan", async (_, context, ct) =>
        {
            var subtasks = (await steps.PlanAsync(ct)).Take(steps.Stages?.Sum() ?? MaxSubtasks).ToList();
            await context.SendMessageAsync(new TaskPlan(subtasks), ct);
        }, sentMessageTypes: [typeof(TaskPlan)]);

        var sizes = steps.Stages ?? [MaxSubtasks];
        List<(List<ExecutorBinding> Slots, ExecutorBinding Gather)> stages = [];
        for (int stage = 0, first = 0; stage < sizes.Count; first += sizes[stage++])
            stages.Add(Stage(steps, stage, first, sizes[stage], last: stage == sizes.Count - 1));

        // L'esecutore dichiara i tipi che produce e che manda: MAF scarta un output non dichiarato.
        // Se l'agente ha aperto una card di approvazione, invece del risultato la domanda va al RequestPort: il workflow
        // si ferma lì (con checkpoint) finché la persona non risponde, anche dopo un riavvio del server.
        ExecutorBinding compose = new FunctionExecutor<TaskComposeInput>("compose",
            async (input, context, ct) => await FinishAsync(steps, DateTimeOffset.UtcNow, token => steps.ComposeAsync(input.Results, token), context, ct),
            sentMessageTypes: [typeof(ApprovalNeeded)], outputTypes: [typeof(string)]);

        ExecutorBinding approval = RequestPort.Create<ApprovalNeeded, ApprovalDecision>(ApprovalPort);

        ExecutorBinding resume = new FunctionExecutor<ApprovalDecision>("resume",
            async (decision, context, ct) => await FinishAsync(steps, DateTimeOffset.UtcNow,
                token => steps.ResumeAsync is { } r ? r(decision, token) : throw new InvalidOperationException("Workflow senza ripresa dell'approvazione."), context, ct),
            sentMessageTypes: [typeof(ApprovalNeeded)], outputTypes: [typeof(string)]);

        var builder = new WorkflowBuilder(plan);
        var from = plan; // chi fa partire la fase: il piano, poi la raccolta della fase prima
        foreach (var (slots, gather) in stages)
        {
            builder = builder.AddFanOutEdge(from, slots).AddFanInBarrierEdge(slots, gather);
            from = gather;
        }
        return builder
            .AddEdge(from, compose)
            .AddEdge(compose, approval)
            .AddEdge(approval, resume)
            .AddEdge(resume, approval) // la ripresa può chiedere un'altra approvazione
            .WithOutputFrom(compose, resume)
            .WithName("task")
            .Build();
    }

    // Una fase: gli slot in parallelo e la loro raccolta. first: il primo slot della fase, contando attraverso le fasi.
    static (List<ExecutorBinding> Slots, ExecutorBinding Gather) Stage(TaskWorkflowSteps steps, int stage, int first, int size, bool last)
    {
        var slots = Enumerable.Range(first, size).Select(slot => (ExecutorBinding)new FunctionExecutor<TaskPlan>($"subtask-{slot}", async (p, context, ct) =>
        {
            var subtask = slot < p.Subtasks.Count ? p.Subtasks[slot] : null;
            var answer = subtask is null ? null : await steps.ConsultAsync(subtask with { Earlier = p.Done ?? [] }, ct);
            await context.SendMessageAsync(new SubtaskResult(slot, subtask, answer, slot == first && steps.Stages is not null ? p : null), ct);
        }, sentMessageTypes: [typeof(SubtaskResult)])).ToList();

        // La barriera consegna tutti i risultati nello stesso superstep, uno alla volta: la lista vive solo dentro quel passo
        // (il checkpoint arriva dopo, con il messaggio per il passo successivo già in coda), quindi non serve stato salvato.
        List<SubtaskResult> gathered = [];
        ExecutorBinding gather = new FunctionExecutor<SubtaskResult>(stage == 0 ? "gather" : $"gather-{stage}", async (result, context, ct) =>
        {
            gathered.Add(result);
            if (gathered.Count < size) return;
            var plan = gathered.Select(r => r.Plan).FirstOrDefault(p => p is not null);
            List<SubtaskResult> done = [.. plan?.Done ?? [], .. gathered.Where(r => r.Subtask is not null).OrderBy(r => r.Slot).Select(r => r with { Plan = null })];
            gathered.Clear();
            if (last) await context.SendMessageAsync(new TaskComposeInput(done), ct);
            else await context.SendMessageAsync(plan! with { Done = done }, ct);
        }, sentMessageTypes: [last ? typeof(TaskComposeInput) : typeof(TaskPlan)]);
        return (slots, gather);
    }

    // Il testo dell'agente diventa il risultato del workflow, oppure una richiesta di approvazione se intanto ha aperto una card.
    static async Task FinishAsync(TaskWorkflowSteps steps, DateTimeOffset since, Func<CancellationToken, Task<string>> work, IWorkflowContext context, CancellationToken ct)
    {
        var text = await work(ct);
        if (steps.AwaitingApprovalAsync is { } awaiting && await awaiting(since, ct) is { } card)
            await context.SendMessageAsync(new ApprovalNeeded(card.CardId, card.State, text), ct);
        else
            await context.YieldOutputAsync(text, ct);
    }
}

// Come è finito un giro del workflow. Waiting: fermo su una card di approvazione (Text è quanto scritto fin lì), altrimenti
// Text è il risultato. Lo dice il workflow, non la presenza dei checkpoint: possono restare se la cancellazione fallisce.
public sealed record TaskWorkflowResult(string Text, bool Waiting);

// Esegue il workflow di un task con i checkpoint su Postgres. Se il task ha un checkpoint (server spento a metà, o in
// attesa di un'approvazione) riprende da lì; altrimenti parte da capo. Checkpoint cancellati quando il workflow finisce o
// fallisce; restano se il lavoro viene interrotto (spegnimento del server o pulsante Ferma: lì li cancella AgentWorker con
// ForgetAsync) o se aspetta la risposta a una card di approvazione.
public sealed class TaskWorkflowRunner(WorkflowCheckpointStore store, ILogger<TaskWorkflowRunner> log)
{
    // Come si è fermato un giro del workflow. Waiting = card di approvazione appena aperta, il task aspetta la persona;
    // Stale = ripreso fermo su una card a cui nessuno ha risposto (il task è ripartito per altro, es. una risposta a testo).
    enum Stop { Output, Waiting, Stale, Nothing }
    sealed record Outcome(Stop Stop, string? Text = null);

    public async Task<TaskWorkflowResult> RunAsync(int taskId, TaskWorkflowSteps steps, CancellationToken ct)
    {
        var session = TaskWorkflow.SessionId(taskId);
        steps = Linked(steps, ct);
        var manager = store.CreateManager(TaskWorkflowJson.Default.Options);
        try
        {
            Outcome? outcome = null;
            if (await manager.GetLatestCheckpointAsync(session, ct) is { } latest)
            {
                log.LogInformation("Task {Task}: riprende il workflow dal checkpoint {Checkpoint}", taskId, latest.CheckpointId);
                StreamingRun? resumed = null;
                try { resumed = await InProcessExecution.ResumeStreamingAsync(TaskWorkflow.Build(steps), latest, manager, ct); }
                // Checkpoint non ripristinabile (es. workflow cambiato con un aggiornamento): si riparte da capo.
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    log.LogWarning(ex, "Task {Task}: checkpoint {Checkpoint} non ripristinabile, il workflow riparte da capo", taskId, latest.CheckpointId);
                }
                if (resumed is not null) outcome = await DriveAsync(taskId, resumed, steps, ct);
                if (outcome?.Stop == Stop.Stale)
                    log.LogInformation("Task {Task}: la card di approvazione è ancora senza risposta, il workflow riparte da capo", taskId);
            }
            if (outcome is null or { Stop: Stop.Stale or Stop.Nothing })
            {
                // Nessun checkpoint, l'ultimo era già a fine lavoro o fermo su una card ignorata: esecuzione nuova, senza
                // mescolare i checkpoint vecchi.
                await store.DeleteSessionAsync(session, ct);
                outcome = await DriveAsync(taskId, await InProcessExecution.RunStreamingAsync(TaskWorkflow.Build(steps), new TaskWorkflowStart(taskId), manager, session, ct), steps, ct);
                if (outcome.Stop is not (Stop.Output or Stop.Waiting))
                    throw new InvalidOperationException($"Il workflow del task {taskId} si è chiuso senza risultato.");
            }
            // In attesa dell'approvazione i checkpoint restano: la risposta alla card fa ripartire il task da lì.
            if (outcome.Stop == Stop.Output) await ForgetAsync(taskId);
            return new(outcome.Text ?? "", outcome.Stop == Stop.Waiting);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            await ForgetAsync(taskId); // il task diventa Fallito: niente da riprendere
            throw;
        }
    }

    // Il task ha un workflow in corso (checkpoint salvati): per AgentWorker, che altrimenti riprende le card vecchie fuori dal workflow.
    public Task<bool> HasCheckpointAsync(int taskId, CancellationToken ct) => store.HasSessionAsync(TaskWorkflow.SessionId(taskId), ct);

    // Ogni passo vede anche il token del lavoro (server che si spegne, pulsante Ferma), oltre a quello del workflow.
    static TaskWorkflowSteps Linked(TaskWorkflowSteps steps, CancellationToken work) => new(
        token => WithBoth(work, token, t => steps.PlanAsync(t)),
        (subtask, token) => WithBoth(work, token, t => steps.ConsultAsync(subtask, t)),
        (results, token) => WithBoth(work, token, t => steps.ComposeAsync(results, t)),
        steps.AwaitingApprovalAsync is { } awaiting ? (since, token) => WithBoth(work, token, t => awaiting(since, t)) : null,
        steps.DecisionAsync,
        steps.ResumeAsync is { } resume ? (decision, token) => WithBoth(work, token, t => resume(decision, t)) : null,
        steps.Stages);

    static async Task<T> WithBoth<T>(CancellationToken work, CancellationToken token, Func<CancellationToken, Task<T>> step)
    {
        using var both = CancellationTokenSource.CreateLinkedTokenSource(work, token);
        return await step(both.Token);
    }

    // I checkpoint del task non servono più (concluso, fallito o fermato da una persona). Un errore qui non cambia l'esito.
    public async Task ForgetAsync(int taskId)
    {
        try { await store.DeleteSessionAsync(TaskWorkflow.SessionId(taskId), CancellationToken.None); }
        catch (Exception ex) { log.LogWarning(ex, "Task {Task}: checkpoint del workflow non cancellati", taskId); }
    }

    // Porta avanti un'esecuzione fino al risultato o a una card di approvazione senza risposta. Una richiesta del RequestPort
    // con la card già risposta riceve subito la decisione (anche dopo un riavvio: la richiesta in sospeso è nel checkpoint e
    // MAF la ripubblica). Gli errori degli esecutori escono come eccezioni originali (il task diventa Fallito con il loro messaggio).
    async Task<Outcome> DriveAsync(int taskId, StreamingRun run, TaskWorkflowSteps steps, CancellationToken ct)
    {
        await using var _ = run;
        while (true)
        {
            string? output = null;
            ExternalRequest? pending = null;
            var asked = false; // la card l'ha aperta questo giro (compose o resume conclusi qui), non un giro precedente
            await foreach (var evt in run.WatchStreamAsync(blockOnPendingRequest: false, ct))
            {
                switch (evt)
                {
                    case WorkflowOutputEvent { Data: string text }:
                        output = text;
                        break;
                    case RequestInfoEvent { Request: var request } when request.PortInfo.PortId == TaskWorkflow.ApprovalPort:
                        pending = request;
                        break;
                    case ExecutorCompletedEvent { ExecutorId: "compose" or "resume" }:
                        asked = true;
                        break;
                    case ExecutorFailedEvent { Data: { } ex }:
                        ExceptionDispatchInfo.Throw(ex);
                        break;
                    case ExecutorFailedEvent f:
                        throw new InvalidOperationException($"Passo {f.ExecutorId} del workflow fallito.");
                    case WorkflowErrorEvent { Exception: { } ex }:
                        ExceptionDispatchInfo.Throw(ex);
                        break;
                }
            }
            ct.ThrowIfCancellationRequested();
            if (output is not null) return new(Stop.Output, output);
            if (pending is null || !pending.TryGetDataAs<ApprovalNeeded>(out var needed)) return new(Stop.Nothing);
            if (steps.DecisionAsync is { } decide && await decide(needed.CardId, ct) is { } answer)
            {
                log.LogInformation("Task {Task}: card {Card} {Decision}, il workflow riprende", taskId, needed.CardId, answer.Approved ? "approvata" : "rifiutata");
                await run.SendResponseAsync(pending.CreateResponse(new ApprovalDecision(needed, answer.Approved, answer.By)));
                continue;
            }
            if (!asked) return new(Stop.Stale);
            log.LogInformation("Task {Task}: workflow fermo sulla card di approvazione {Card}", taskId, needed.CardId);
            return new(Stop.Waiting, needed.Text);
        }
    }
}

// Il piano di chi coordina: JSON {"subtasks":[{"agent":..,"question":..}]} anche dentro testo o blocchi ```json.
// Tiene solo agenti della squadra (non chi coordina), uno per agente, al massimo MaxSubtasks. Testo illeggibile = nessun piano.
public static class TaskPlanParser
{
    public static List<Subtask> Parse(string text, IReadOnlyCollection<string> team, string self)
    {
        var start = text.IndexOf('{');
        var end = text.LastIndexOf('}');
        if (start < 0 || end <= start) return [];
        List<Subtask> plan = [];
        try
        {
            using var doc = JsonDocument.Parse(text[start..(end + 1)]);
            if (!doc.RootElement.TryGetProperty("subtasks", out var list) || list.ValueKind != JsonValueKind.Array) return [];
            foreach (var item in list.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object
                    || !item.TryGetProperty("agent", out var a) || a.ValueKind != JsonValueKind.String
                    || !item.TryGetProperty("question", out var q) || q.ValueKind != JsonValueKind.String) continue;
                var name = team.FirstOrDefault(n => n.Equals(a.GetString()!.Trim().TrimStart('@'), StringComparison.OrdinalIgnoreCase));
                var question = q.GetString()!.Trim();
                if (name is null || question.Length == 0 || name.Equals(self, StringComparison.OrdinalIgnoreCase)
                    || plan.Any(s => s.Agent.Equals(name, StringComparison.OrdinalIgnoreCase))) continue;
                plan.Add(new(name, question));
                if (plan.Count == TaskWorkflow.MaxSubtasks) break;
            }
        }
        catch (JsonException) { return []; }
        return plan;
    }
}
