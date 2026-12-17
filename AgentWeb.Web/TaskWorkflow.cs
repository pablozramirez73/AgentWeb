using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Agents.AI.Workflows;

namespace AgentWeb.Web;

// Messaggi del workflow di un task. Finiscono nei checkpoint (JSON, TaskWorkflowJson): solo dati, niente servizi.
public sealed record TaskWorkflowStart(int TaskId);
public sealed record Subtask(string Agent, string Question);
public sealed record TaskPlan(List<Subtask> Subtasks);
public sealed record SubtaskResult(int Slot, Subtask? Subtask, string? Answer); // Subtask null = slot senza lavoro
public sealed record TaskComposeInput(List<SubtaskResult> Results);

[JsonSerializable(typeof(TaskWorkflowStart))]
[JsonSerializable(typeof(TaskPlan))]
[JsonSerializable(typeof(SubtaskResult))]
[JsonSerializable(typeof(TaskComposeInput))]
internal sealed partial class TaskWorkflowJson : JsonSerializerContext;

// I tre lavori veri del workflow, dall'esterno (AgentWorker): il workflow decide solo ordine, parallelismo e checkpoint.
// Plan: i sotto-compiti scelti da chi coordina (vuoto = nessuna divisione); Consult: un sotto-compito affidato a un agente;
// Compose: chi coordina scrive il risultato del task con le risposte raccolte.
public sealed record TaskWorkflowSteps(
    Func<CancellationToken, Task<IReadOnlyList<Subtask>>> PlanAsync,
    Func<Subtask, CancellationToken, Task<string>> ConsultAsync,
    Func<IReadOnlyList<SubtaskResult>, CancellationToken, Task<string>> ComposeAsync);

// Un task come workflow di Microsoft Agent Framework:
//   plan ──fan-out──▶ subtask-0 … subtask-{MaxSubtasks-1} ──fan-in──▶ gather ──▶ compose ──▶ risultato
// I sotto-compiti girano nello stesso superstep, quindi in parallelo. Ogni slot risponde sempre (anche senza lavoro),
// così la barriera del fan-in si chiude. A ogni superstep MAF salva un checkpoint (WorkflowCheckpointStore, sessione
// "task-{id}"): dopo un riavvio il task riparte dall'ultimo, senza rifare i passi già conclusi.
public static class TaskWorkflow
{
    public const int MaxSubtasks = 4;

    public static string SessionId(int taskId) => $"task-{taskId}";

    public static Workflow Build(TaskWorkflowSteps steps)
    {
        ExecutorBinding plan = new FunctionExecutor<TaskWorkflowStart>("plan", async (_, context, ct) =>
        {
            var subtasks = (await steps.PlanAsync(ct)).Take(MaxSubtasks).ToList();
            await context.SendMessageAsync(new TaskPlan(subtasks), ct);
        }, sentMessageTypes: [typeof(TaskPlan)]);

        var slots = Enumerable.Range(0, MaxSubtasks).Select(slot => (ExecutorBinding)new FunctionExecutor<TaskPlan>($"subtask-{slot}", async (p, context, ct) =>
        {
            var subtask = slot < p.Subtasks.Count ? p.Subtasks[slot] : null;
            var answer = subtask is null ? null : await steps.ConsultAsync(subtask, ct);
            await context.SendMessageAsync(new SubtaskResult(slot, subtask, answer), ct);
        }, sentMessageTypes: [typeof(SubtaskResult)])).ToList();

        // La barriera consegna tutti i risultati nello stesso superstep, uno alla volta: la lista vive solo dentro quel passo
        // (il checkpoint arriva dopo, con TaskComposeInput già in coda), quindi non serve stato salvato.
        List<SubtaskResult> gathered = [];
        ExecutorBinding gather = new FunctionExecutor<SubtaskResult>("gather", async (result, context, ct) =>
        {
            gathered.Add(result);
            if (gathered.Count < MaxSubtasks) return;
            List<SubtaskResult> done = [.. gathered.Where(r => r.Subtask is not null).OrderBy(r => r.Slot)];
            gathered.Clear();
            await context.SendMessageAsync(new TaskComposeInput(done), ct);
        }, sentMessageTypes: [typeof(TaskComposeInput)]);

        // L'esecutore dichiara il tipo che produce: MAF scarta un output non dichiarato.
        ExecutorBinding compose = new FunctionExecutor<TaskComposeInput>("compose",
            async (input, context, ct) => await context.YieldOutputAsync(await steps.ComposeAsync(input.Results, ct), ct),
            outputTypes: [typeof(string)]);

        return new WorkflowBuilder(plan)
            .AddFanOutEdge(plan, slots)
            .AddFanInBarrierEdge(slots, gather)
            .AddEdge(gather, compose)
            .WithOutputFrom(compose)
            .WithName("task")
            .Build();
    }
}

// Esegue il workflow di un task con i checkpoint su Postgres. Se il task ha un checkpoint (server spento a metà) riprende
// da lì; altrimenti parte da capo. Checkpoint cancellati quando il workflow finisce o fallisce; restano solo se il lavoro
// viene interrotto (spegnimento del server o pulsante Ferma: in quel caso li cancella AgentWorker con ForgetAsync).
public sealed class TaskWorkflowRunner(WorkflowCheckpointStore store, ILogger<TaskWorkflowRunner> log)
{
    public async Task<string> RunAsync(int taskId, TaskWorkflowSteps steps, CancellationToken ct)
    {
        var session = TaskWorkflow.SessionId(taskId);
        steps = Linked(steps, ct);
        var manager = store.CreateManager(TaskWorkflowJson.Default.Options);
        try
        {
            string? output = null;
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
                if (resumed is not null) output = await WatchAsync(resumed, ct);
            }
            if (output is null)
            {
                // Nessun checkpoint, oppure l'ultimo era già a fine lavoro: esecuzione nuova, senza mescolare i checkpoint vecchi.
                await store.DeleteSessionAsync(session, ct);
                output = await WatchAsync(await InProcessExecution.RunStreamingAsync(TaskWorkflow.Build(steps), new TaskWorkflowStart(taskId), manager, session, ct), ct)
                    ?? throw new InvalidOperationException($"Il workflow del task {taskId} si è chiuso senza risultato.");
            }
            await ForgetAsync(taskId);
            return output;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            await ForgetAsync(taskId); // il task diventa Fallito: niente da riprendere
            throw;
        }
    }

    // Ogni passo vede anche il token del lavoro (server che si spegne, pulsante Ferma), oltre a quello del workflow.
    static TaskWorkflowSteps Linked(TaskWorkflowSteps steps, CancellationToken work) => new(
        async token => { using var both = CancellationTokenSource.CreateLinkedTokenSource(work, token); return await steps.PlanAsync(both.Token); },
        async (subtask, token) => { using var both = CancellationTokenSource.CreateLinkedTokenSource(work, token); return await steps.ConsultAsync(subtask, both.Token); },
        async (results, token) => { using var both = CancellationTokenSource.CreateLinkedTokenSource(work, token); return await steps.ComposeAsync(results, both.Token); });

    // I checkpoint del task non servono più (concluso, fallito o fermato da una persona). Un errore qui non cambia l'esito.
    public async Task ForgetAsync(int taskId)
    {
        try { await store.DeleteSessionAsync(TaskWorkflow.SessionId(taskId), CancellationToken.None); }
        catch (Exception ex) { log.LogWarning(ex, "Task {Task}: checkpoint del workflow non cancellati", taskId); }
    }

    // L'esito del workflow: il testo prodotto da compose, oppure null se non c'era niente da eseguire. Gli errori degli
    // esecutori escono come eccezioni originali (il task diventa Fallito con il loro messaggio).
    static async Task<string?> WatchAsync(StreamingRun run, CancellationToken ct)
    {
        await using var _ = run;
        string? output = null;
        await foreach (var evt in run.WatchStreamAsync(blockOnPendingRequest: false, ct))
        {
            switch (evt)
            {
                case WorkflowOutputEvent { Data: string text }:
                    output = text;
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
        return output;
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
