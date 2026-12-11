using AgentWeb.Shared.Agents;
using AgentWeb.Shared.Workspace;
using Microsoft.Extensions.AI;
using static AgentWeb.Shared.Lang;

namespace AgentWeb.Web;

// Dove si svolge una conversazione tra agenti: il canale (per mostrare le deleghe) e quanto è profonda la catena.
// Focus: la richiesta su cui l'agente lavora (testo della menzione o del task): serve a richiamare i ricordi pertinenti.
// TaskId: il task che sta svolgendo (null = risposta di chat); ThreadId: il thread in cui risponde (dove compaiono le sue domande).
// Plan: solo nel turno di un task, segna se l'agente l'ha diviso in passi (plan_tasks, run_flow): allora il task aspetta i passi.
public sealed record AgentCall(int ChannelId, int Depth, string? Focus = null, int? TaskId = null, long? ThreadId = null, TaskPlanState? Plan = null);

public sealed class TaskPlanState { public bool Planned { get; set; } }

// Esegue un agente (LLM del suo provider + tool MCP + strumenti per collaborare, oppure remoto via A2A).
// Collaborazione: un agente chiama ask_agent per consultare un altro agente; domanda e risposta compaiono nel canale.
public sealed class AgentRuntime(LlmClients llms, AgentSettingsStore store, WorkspaceStore ws, WorkspaceBus bus, NativeTools native, MemoryStore memory, AgentActivity activity, AgentLimits limits, A2APeers peers, ILogger<AgentRuntime> log)
{
    public const int MaxDelegationDepth = 2; // A chiede a B, B può chiedere a C; C non delega oltre (niente catene infinite)

    public async Task<string> AskAsync(string agent, string prompt, CancellationToken ct, AgentCall? call = null)
    {
        var s = store.Get();
        if (s.FindLocal(agent) is { DaemonOwner: { } owner } onDaemon)
        {
            // Il prompt (con il contesto del canale) esce verso il computer di owner: solo se owner vede quel canale.
            if (call is not null && !await ws.CanAccessAsync(call.ChannelId, owner))
                throw new InvalidOperationException(T("agent.daemonCannotSee", onDaemon.Name, owner));
            List<ChatMessage> messages = [new(ChatRole.System, onDaemon.Prompt + await RecallAsync(onDaemon, call, ct)), new(ChatRole.User, prompt)];
            return (await llms.For(onDaemon).GetResponseAsync(messages, null, ct)).Text.Trim();
        }
        if (s.FindLocal(agent) is { } local)
        {
            // Solo i server MCP e gli strumenti nativi che la scheda dell'agente consente.
            var (tools, clients, notices) = await AgentConnections.ConnectMcpToolsAsync(
                s.McpServers.Where(m => local.Can(AgentTools.McpPrefix + m.Name)), store.AllowStdio, ct);
            foreach (var n in notices) log.LogWarning("{Notice}", n);
            if (call is not null)
            {
                var team = await ws.ChannelAgentNamesAsync(call.ChannelId);
                if (local.Can(AgentTools.Collaborate)) { await WarmTeamAsync(s, team, ct); tools.AddRange(CollaborationTools(s, local.Name, call, team, ct)); }
                tools.AddRange(native.For(local, call, team));
            }
            try
            {
                List<ChatMessage> messages = [new(ChatRole.System, local.Prompt + await RecallAsync(local, call, ct)), new(ChatRole.User, prompt)];
                var llm = llms.For(local);
                try
                {
                    var response = await llm.GetResponseAsync(messages, tools.Count > 0 ? new ChatOptions { Tools = tools } : null, ct);
                    return response.Text.Trim();
                }
                // Modelli senza function calling (alcuni modelli Ollama piccoli): l'agente risponde lo stesso, senza strumenti.
                catch (Exception ex) when (tools.Count > 0 && !ct.IsCancellationRequested && ex.GetBaseException().Message.Contains("does not support tools", StringComparison.OrdinalIgnoreCase))
                {
                    log.LogWarning("Il modello di {Agent} non supporta gli strumenti: risponde senza deleghe né tool MCP", local.Name);
                    return (await llm.GetResponseAsync(messages, null, ct)).Text.Trim();
                }
            }
            finally
            {
                foreach (var c in clients) await c.DisposeAsync();
            }
        }
        if (s.A2AAgents.FirstOrDefault(a => a.Enabled && a.Name.Equals(agent, StringComparison.OrdinalIgnoreCase)) is { } remote)
        {
            var reply = await peers.AskAsync(remote, prompt, ConversationKey(call), ct, resumable: call is not { Depth: > 0 });
            if (!reply.NeedsInput) return reply.Text.Trim();
            // L'agente remoto aspetta una risposta. Nel suo task: il task passa a chi l'ha chiesto e, alla sua risposta nel thread,
            // torna qui e continua lo stesso task A2A. Altrove (risposta in chat, delega): la sua domanda è la risposta.
            return call is { TaskId: not null, Depth: 0 } ? T("agent.handMarker") + " " + reply.Text.Trim() : T("conn.needsInput", reply.Text.Trim());
        }
        throw new InvalidOperationException(T("agent.notFound", agent));
    }

    // Una conversazione A2A per task, per thread o per canale; le deleghe ne hanno una a parte (le chiede un altro agente).
    static string? ConversationKey(AgentCall? call) => call switch
    {
        null => null,
        { Depth: > 0 } => $"channel:{call.ChannelId}:delegate",
        { TaskId: { } t } => $"task:{t}",
        { ThreadId: { } m } => $"thread:{m}",
        _ => $"channel:{call.ChannelId}",
    };

    // Fino a 3 ricordi pertinenti (dell'agente e del canale) aggiunti al system prompt: la memoria aiuta anche i modelli
    // che usano poco gli strumenti. Solo ricordi abbastanza vicini alla richiesta (distanza coseno < 0,55).
    async Task<string> RecallAsync(LocalAgentConfig agent, AgentCall? call, CancellationToken ct)
    {
        if (call?.Focus is not { Length: > 0 } focus || !agent.Can(AgentTools.Memory)) return "";
        var hits = (await memory.SearchAsync(agent.Name, call.ChannelId, focus, 3, ct)).Where(h => h.Distance < 0.55).ToList();
        return hits.Count == 0 ? "" :
            "\n\n" + T("agent.recall") + "\n" +
            string.Join("\n", hits.Select(h => $"- {(h.Kind == "document" ? $"[{h.Title}] " : "")}{(h.Content.Length > 600 ? h.Content[..600] + "…" : h.Content)}"));
    }

    // Elenco "Nome: scopo" degli altri agenti del canale, da mettere nel prompt di chi può delegare.
    // Gli agenti A2A remoti si descrivono con la loro card (descrizione e competenze): così chi delega sceglie quello giusto.
    public string Directory(AgentSettings s, string except, IReadOnlyCollection<string> team)
    {
        bool InTeam(string n) => !n.Equals(except, StringComparison.OrdinalIgnoreCase) && team.Contains(n, StringComparer.OrdinalIgnoreCase);
        return string.Join("\n", s.LocalAgents.Where(a => a.Enabled && InTeam(a.Name)).Select(a => $"- {a.Name}: {Short(a.Prompt)}")
            .Concat(s.A2AAgents.Where(a => a.Enabled && InTeam(a.Name)).Select(a => $"- {a.Name}: {peers.Describe(a)}")));
    }

    // Prima di un elenco: le card degli agenti remoti della squadra, lette al più ogni A2APeers.CardTtl.
    public Task WarmTeamAsync(AgentSettings s, IReadOnlyCollection<string> team, CancellationToken ct) =>
        peers.WarmAsync(s.A2AAgents.Where(a => a.Enabled && team.Contains(a.Name, StringComparer.OrdinalIgnoreCase)), ct);

    // La squadra è quella del canale: un agente collabora solo con gli agenti che chi ha creato il canale vi ha inserito.
    List<AITool> CollaborationTools(AgentSettings s, string self, AgentCall call, List<string> team, CancellationToken ct) =>
    [
        AIFunctionFactory.Create(() => Directory(s, self, team) is { Length: > 0 } d ? d : T("agent.noOtherAgents"),
            "list_agents", T("tool.list_agents")),
        AIFunctionFactory.Create(
            async (string agent, string question) => await DelegateAsync(s, self, agent, question, call, team, ct),
            "ask_agent", T("tool.ask_agent")),
    ];

    async Task<string> DelegateAsync(AgentSettings s, string self, string target, string question, AgentCall call, List<string> team, CancellationToken ct)
    {
        var name = team.FirstOrDefault(n => n.Equals(target.TrimStart('@'), StringComparison.OrdinalIgnoreCase));
        if (name is null) return T("agent.notInChannel", target, Directory(s, self, team));
        if (name.Equals(self, StringComparison.OrdinalIgnoreCase)) return T("agent.selfDelegation");
        if (call.Depth >= MaxDelegationDepth) return T("agent.delegationLimit");

        // Senza "@": la delega non deve far partire anche la risposta automatica alle menzioni.
        await ws.PostAsync(call.ChannelId, self, AuthorKind.Agent, T("agent.asks", name, question), WorkspaceStore.NoMentions);
        bus.Publish(new("typing", call.ChannelId, Agent: name, Typing: true));
        try
        {
            var prompt = T("agent.prompt.delegate", name, self, question, await ws.TranscriptAsync(call.ChannelId));
            // Un lavoro a sé: i token e il modello di chi risponde non finiscono nel lavoro di chi ha chiesto.
            var answer = "";
            await activity.TrackAsync(new AgentJob(call.ChannelId, name, null, call.Depth + 1),
                async () => answer = await limits.WithinTimeLimitAsync(name, token => AskAsync(name, prompt, token, call with { Depth = call.Depth + 1 }), ct), "delega", ct);
            if (answer.Length == 0) answer = T("agent.noAnswer");
            await ws.PostAsync(call.ChannelId, name, AuthorKind.Agent, answer, WorkspaceStore.NoMentions);
            return answer;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            log.LogWarning(ex, "Delega da {From} a {To} fallita", self, name);
            return T("agent.couldNotAnswer", name, ex.GetBaseException().Message);
        }
        finally
        {
            bus.Publish(new("typing", call.ChannelId, Agent: name, Typing: false));
        }
    }

    static string Short(string text) => text.Length <= 140 ? text : text[..140] + "…";
}

// Lavoratore degli agenti: risponde alle @menzioni e svolge i task assegnati, pubblicando tutto nel canale.
// Prende i job dalla coda persistente (AgentQueue) e li toglie solo a lavoro finito: un riavvio li ritrova.
// Parallelo: fino a Agents:MaxParallel job insieme (default: numero di core). Due job dello stesso agente nello stesso canale
// restano in ordine (la seconda risposta vede la prima); agenti diversi, o canali diversi, lavorano contemporaneamente.
// Ogni lavoro ha un tempo massimo (AgentLimits): oltre, si ferma con un errore nel canale e il task risulta fallito.
public sealed class AgentWorker(AgentQueue queue, WorkspaceStore ws, AgentRuntime runtime, AgentSettingsStore settings, WorkspaceBus bus,
    MemoryStore memory, LlmClients llms, AgentActivity activity, AgentLimits limits, IConfiguration config, ILogger<AgentWorker> log) : BackgroundService
{
    readonly int parallelism = Math.Max(1, config.GetValue("Agents:MaxParallel", Environment.ProcessorCount));
    readonly KeyedLocks conversations = new();
    static readonly TimeSpan Poll = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await RecoverAsync(ct);
        log.LogInformation("Agenti: fino a {Parallelism} job in parallelo", parallelism);

        using var slots = new SemaphoreSlim(parallelism, parallelism);
        var inFlight = new System.Collections.Concurrent.ConcurrentDictionary<long, Task>();
        try
        {
            while (true)
            {
                await slots.WaitAsync(ct);
                var job = await NextAsync(ct);
                var id = job.JobId!.Value;
                // Task.Run senza ct: un job preso deve sempre finire in CompleteAsync o ReleaseAsync e restituire il posto.
                inFlight[id] = Task.Run(async () =>
                {
                    try { await RunJobAsync(job, ct); }
                    finally { slots.Release(); inFlight.TryRemove(id, out _); }
                }, CancellationToken.None);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        await Task.WhenAll(inFlight.Values);
    }

    // Il prossimo job; un errore del DB (es. Postgres che riparte) non deve fermare il worker: si riprova.
    async Task<AgentJob> NextAsync(CancellationToken ct)
    {
        while (true)
        {
            try
            {
                if (await queue.TryTakeAsync(ct) is { } job) return job;
                // Niente in attesa: si riprovano i task rifiutati, poi si aspetta comunque (un nuovo rifiuto non fa girare a vuoto:
                // il prossimo tentativo arriva quando un job finisce e libera un posto).
                if (queue.TakeRefusedTasks())
                {
                    try { await RequeueOrphanTasksAsync(ct); }
                    catch { queue.MarkRefusedTasks(); throw; } // DB non raggiungibile: il segno resta per il prossimo giro
                    if (await queue.TryTakeAsync(ct) is { } requeued) return requeued;
                }
                await queue.WaitAsync(Poll, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                log.LogWarning(ex, "Coda degli agenti non leggibile: nuovo tentativo tra 5 s");
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
            }
        }
    }

    async Task RunJobAsync(AgentJob job, CancellationToken ct)
    {
        try
        {
            using (await conversations.LockAsync($"{job.Agent.ToLowerInvariant()}|{job.ChannelId}", ct))
                await HandleAsync(job, ct);
        }
        catch (Exception ex) when (ct.IsCancellationRequested)
        {
            // Spegnimento a metà lavoro: il job resta in coda e riparte al prossimo avvio.
            log.LogInformation(ex is OperationCanceledException ? null : ex, "Job {Job} di {Agent} interrotto dallo spegnimento: resta in coda", job.JobId, job.Agent);
            try { await queue.ReleaseAsync(job.JobId!.Value); }
            catch (Exception releaseEx) { log.LogWarning(releaseEx, "Job {Job} non rimesso in attesa: riparte comunque all'avvio", job.JobId); }
            return;
        }
        catch (Exception ex) { log.LogError(ex, "Job {Job} di {Agent} terminato con un errore non gestito", job.JobId, job.Agent); }
        try { await queue.CompleteAsync(job.JobId!.Value); }
        catch (Exception ex) { log.LogWarning(ex, "Job {Job} finito ma non tolto dalla coda: potrebbe ripartire al prossimo avvio", job.JobId); }
    }

    // All'avvio: job interrotti di nuovo in attesa, quelli abbandonati detti nel canale, task degli agenti senza job in coda.
    // Il DB può non essere ancora pronto (Postgres che riparte insieme al server): si riprova invece di fermare il worker.
    async Task RecoverAsync(CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                foreach (var j in await queue.RecoverAsync(ct)) await ReportAbandonedAsync(j);
                await ws.RecoverAgentTasksAsync(); // "In corso" senza più un worker -> "Da fare"
                await RequeueOrphanTasksAsync(ct);
                return;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                log.LogWarning(ex, "Ripresa della coda degli agenti non riuscita (tentativo {Attempt}): nuovo tentativo tra 5 s", attempt);
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
            }
        }
    }

    async Task ReportAbandonedAsync(AgentJobEntity j)
    {
        var reason = T("agent.jobAbandoned", AgentQueue.MaxAttempts);
        try
        {
            if (j.TaskId is { } taskId) await ws.FinishTaskAsync(taskId, WorkStatus.Failed, reason);
            await ws.PostAsync(j.ChannelId, "Sistema", AuthorKind.System, T("agent.couldNotAnswer", j.Agent, reason), WorkspaceStore.NoMentions, parentId: j.ThreadId);
        }
        // Errore passeggero del DB: si esce senza toglierlo, la ripresa riprova e l'avviso non va perso.
        // Altri errori (es. canale eliminato): l'avviso non si potrà mai dare, il job si toglie comunque.
        catch (Exception ex) when (!IsTransient(ex))
        {
            log.LogWarning(ex, "Job abbandonato {Job} non riportato nel canale {Channel}", j.Id, j.ChannelId);
        }
        await queue.DropAsync(j.Id);
    }

    // Errore passeggero del DB in qualunque punto della catena (EF avvolge le eccezioni di Npgsql, Npgsql quelle dei socket).
    static bool IsTransient(Exception ex)
    {
        for (Exception? e = ex; e is not null; e = e.InnerException)
            if (e is Npgsql.NpgsqlException { IsTransient: true } or TimeoutException) return true;
        return false;
    }

    // Task "Da fare" di un agente senza job: rifiutati a coda piena (si riprova quando la coda si svuota) o di prima della coda.
    async Task RequeueOrphanTasksAsync(CancellationToken ct)
    {
        foreach (var t in await queue.OrphanTasksAsync(ct))
            if (!await queue.EnqueueAsync(new(t.ChannelId, t.Assignee!, t.Id, 0), ct)) return; // ancora piena: ci si riprova più avanti
    }

    Task<string> AskLimitedAsync(AgentJob job, string prompt, AgentCall call, CancellationToken ct) =>
        limits.WithinTimeLimitAsync(job.Agent, token => runtime.AskAsync(job.Agent, prompt, token, call), ct);

    async Task HandleAsync(AgentJob job, CancellationToken ct)
    {
        bus.Publish(new("typing", job.ChannelId, Agent: job.Agent, Typing: true));
        try
        {
            await activity.TrackAsync(job, async () =>
            {
                if (job.TaskId is { } id) await RunTaskAsync(job, id, ct);
                else await ReplyAsync(job, ct);
                await SummarizeAsync(job, ct);
            }, ct: ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            log.LogWarning(ex, "Agente {Agent} fallito", job.Agent);
            // Il canale può essere stato cancellato nel frattempo: un errore qui non deve uscire dal worker (spegnerebbe l'host).
            try { await ws.PostAsync(job.ChannelId, "Sistema", AuthorKind.System, T("agent.couldNotAnswer", job.Agent, ex.GetBaseException().Message)); }
            catch (Exception postEx) { log.LogWarning(postEx, "Avviso di errore non pubblicato nel canale {Channel}", job.ChannelId); }
        }
        finally
        {
            bus.Publish(new("typing", job.ChannelId, Agent: job.Agent, Typing: false));
        }
    }

    async Task<string> TeamAsync(string agent, int channelId, CancellationToken ct = default)
    {
        var (s, team) = (settings.Get(), await ws.ChannelAgentNamesAsync(channelId));
        await runtime.WarmTeamAsync(s, team, ct);
        return runtime.Directory(s, agent, team) is { Length: > 0 } d ? "\n" + T("agent.team", d) + "\n" : "";
    }

    // Canale lungo: la parte vecchia diventa un riassunto (memoria del canale) con l'LLM dell'agente che ha appena lavorato.
    async Task SummarizeAsync(AgentJob job, CancellationToken ct)
    {
        if (settings.Get().FindLocal(job.Agent) is not { } agent) return;
        try { await memory.MaybeSummarizeAsync(job.ChannelId, llms.For(agent), ct: ct); }
        catch (Exception ex) when (!ct.IsCancellationRequested) { log.LogWarning(ex, "Riassunto del canale {Channel} non riuscito", job.ChannelId); }
    }

    async Task ReplyAsync(AgentJob job, CancellationToken ct)
    {
        var prompt = T("agent.prompt.reply", job.Agent, await ws.TranscriptAsync(job.ChannelId), TakeMarker, await TeamAsync(job.Agent, job.ChannelId)) + SecretHint(job.Agent);
        var request = job.MessageId is { } id ? await ws.MessageAsync(job.ChannelId, id)
            : (await ws.LatestMessagesAsync(job.ChannelId, 5)).LastOrDefault(m => m.Text.Contains('@' + job.Agent, StringComparison.OrdinalIgnoreCase));
        var focus = request?.Text;
        var reply = await AskLimitedAsync(job, prompt, new AgentCall(job.ChannelId, 0, focus, ThreadId: job.ParentId), ct);
        // Agente daemon che chiede un segreto: scheda cifrata per il suo computer; risponde chi l'ha menzionato.
        if (IsDaemon(job.Agent) && SecretRules.ParseMarker(reply) is { } asked)
        {
            try
            {
                await ws.CreateSecretCardAsync(job.ChannelId, job.Agent, asked.Name, asked.Question, null, job.ParentId ?? request?.Id,
                    request is { Kind: AuthorKind.User } r ? r.Author : null);
                return;
            }
            catch (ArgumentException ex) { reply = ex.Message; } // es. computer senza chiave: lo si dice nel canale invece della scheda
        }
        // Lavoro vero: diventa un task della richiesta (conferma nel suo thread, poi il lavoro parte dalla coda).
        if (reply.TrimStart().StartsWith(TakeMarker, StringComparison.OrdinalIgnoreCase))
        {
            var plan = reply.TrimStart()[TakeMarker.Length..].Trim();
            if (request is not null && await ws.TakeAsTaskAsync(job.ChannelId, job.Agent, request.Id, plan) is not null) return;
            reply = plan; // task non creabile (es. la richiesta ne ha già uno): resta il piano, mai il marcatore grezzo
        }
        await ws.PostAsync(job.ChannelId, job.Agent, AuthorKind.Agent, reply.Length > 0 ? reply : T("agent.noAnswer"), job.Depth, parentId: job.ParentId);
    }

    // Il task è del suo assegnatario, che lo coordina: può dividerlo tra gli altri agenti (ask_agent) e poi compone il risultato.
    const string TakeMarker = "TASK:";

    bool IsDaemon(string agent) => settings.Get().FindLocal(agent)?.DaemonOwner is not null;

    // Solo agli agenti daemon: un segreto cifrato ha senso solo se la chiave per aprirlo sta sul computer, non sul server.
    string SecretHint(string agent) => IsDaemon(agent) ? "\n" + T("agent.prompt.secret", SecretRules.Marker) : "";
    static string HandMarker => T("agent.handMarker");

    async Task RunTaskAsync(AgentJob job, int taskId, CancellationToken ct)
    {
        if (await ws.StartTaskAsync(taskId) is not { } task) return; // già preso o chiuso
        string result;
        var startedAt = DateTimeOffset.UtcNow;
        var plan = new TaskPlanState();
        try
        {
            // Task nato da un messaggio: il thread della richiesta è la sua conversazione (risultato, domande, correzioni).
            var thread = task.MessageId is { } root ? await ws.ThreadTranscriptAsync(root) : null;
            var answers = await ws.CardAnswersForTaskAsync(taskId);
            // Passo di un piano: richiesta generale e risultati dei passi prima; task diviso in passi: i loro risultati, da comporre.
            var planContext = await ws.PlanContextAsync(task);
            var prompt = T("agent.prompt.task", job.Agent, task.Id, task.Title, task.Description,
                (thread is null ? "" : T("agent.prompt.taskThread", thread)) + (answers.Length == 0 ? "" : T("agent.prompt.taskAnswers", answers)) + planContext,
                await ws.TranscriptAsync(job.ChannelId), await TeamAsync(job.Agent, job.ChannelId), HandMarker) + SecretHint(job.Agent);
            startedAt = DateTimeOffset.UtcNow;
            result = (await AskLimitedAsync(job, prompt,
                new AgentCall(job.ChannelId, 0, $"{task.Title}\n{task.Description}", task.Id, task.MessageId, plan), ct)).Trim();
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // Diviso in passi prima dell'errore: i passi sono partiti, il task li aspetta (e tornerà all'agente per comporre).
            if (plan.Planned) await ws.WaitForPlanAsync(taskId, ex.GetBaseException().Message);
            else await ws.FinishTaskAsync(taskId, WorkStatus.Failed, ex.GetBaseException().Message);
            throw;
        }
        // Da qui il lavoro è fatto: un errore nel pubblicare non deve trasformare il task in «Fallito» perdendo il risultato.
        if (result.Length == 0) result = T("agent.noResult");
        // Agente daemon che chiede un segreto: scheda cifrata per il suo computer nel thread del task (OpenCardForTaskAsync lo ferma qui sotto).
        if (IsDaemon(job.Agent) && SecretRules.ParseMarker(result) is { } asked)
        {
            try { await ws.CreateSecretCardAsync(job.ChannelId, job.Agent, asked.Name, asked.Question, taskId, task.MessageId, null); }
            catch (ArgumentException ex) // computer senza chiave o task chiesto da un agente: il task si ferma con il motivo
            {
                await ws.FinishTaskAsync(taskId, WorkStatus.Failed, ex.Message);
                await ws.PostAsync(job.ChannelId, job.Agent, AuthorKind.Agent, T("agent.stuck", task.Id, task.Title, ex.Message), WorkspaceStore.NoMentions, parentId: task.MessageId);
                return;
            }
        }
        // Ha diviso il task in passi: il task aspetta che finiscano, poi torna a lui con i risultati.
        if (plan.Planned)
        {
            await ws.PostAsync(job.ChannelId, job.Agent, AuthorKind.Agent, result, WorkspaceStore.NoMentions, parentId: task.MessageId);
            await ws.WaitForPlanAsync(taskId, result);
            return;
        }
        // Ha fatto una domanda con ask_question: il task aspetta la risposta, qualunque cosa abbia scritto dopo
        // (non ci si affida al modello per il marcatore). La scheda è già nel thread; qui solo l'avviso a chi deve rispondere.
        if (await ws.OpenCardForTaskAsync(taskId, startedAt) is { } card)
        {
            if (await ws.HandToRequesterAsync(taskId, card.Question))
                await ws.PostAsync(job.ChannelId, job.Agent, AuthorKind.Agent, T("card.handedOver", task.CreatedBy.Split('@')[0], task.Id),
                    WorkspaceStore.NoMentions, parentId: task.MessageId);
            return;
        }
        if (result.StartsWith(HandMarker, StringComparison.OrdinalIgnoreCase))
        {
            var note = result[HandMarker.Length..].Trim();
            var text = await ws.HandToRequesterAsync(taskId, note)
                ? T("agent.handedOver", task.CreatedBy.Split('@')[0], task.Id, note)
                : T("agent.stuck", task.Id, task.Title, note);
            await ws.PostAsync(job.ChannelId, job.Agent, AuthorKind.Agent, text, WorkspaceStore.NoMentions, parentId: task.MessageId);
            return;
        }
        await ws.FinishTaskAsync(taskId, WorkStatus.Done, result);
        if (task.MessageId is { } r) await ws.PostAsync(job.ChannelId, job.Agent, AuthorKind.Agent, result, WorkspaceStore.NoMentions, parentId: r);
        else await ws.PostAsync(job.ChannelId, job.Agent, AuthorKind.Agent, T("agent.taskCompleted", task.Id, task.Title, result), job.Depth);
    }
}

// Lock per chiave, creati al bisogno e rimossi quando nessuno li usa (la memoria non cresce con agenti × canali).
public sealed class KeyedLocks
{
    readonly Dictionary<string, (SemaphoreSlim Gate, int Users)> locks = [];

    public async Task<IDisposable> LockAsync(string key, CancellationToken ct)
    {
        SemaphoreSlim gate;
        lock (locks)
        {
            var entry = locks.TryGetValue(key, out var e) ? e : (new SemaphoreSlim(1, 1), 0);
            locks[key] = (entry.Item1, entry.Item2 + 1);
            gate = entry.Item1;
        }
        try { await gate.WaitAsync(ct); }
        catch { Release(key, gate, entered: false); throw; }
        return new Releaser(() => Release(key, gate, entered: true));
    }

    void Release(string key, SemaphoreSlim gate, bool entered)
    {
        if (entered) gate.Release();
        lock (locks)
        {
            var (g, users) = locks[key];
            if (users == 1) locks.Remove(key); else locks[key] = (g, users - 1);
        }
    }

    sealed class Releaser(Action release) : IDisposable
    {
        int done;
        public void Dispose() { if (Interlocked.Exchange(ref done, 1) == 0) release(); }
    }
}
