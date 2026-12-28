using System.Collections.Concurrent;
using AgentWeb.Shared.Agents;
using AgentWeb.Shared.Workspace;
using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using static AgentWeb.Shared.Lang;

namespace AgentWeb.Web;

// Dove si svolge una conversazione tra agenti: il canale (per mostrare le deleghe) e quanto è profonda la catena.
// Focus: la richiesta su cui l'agente lavora (testo della menzione o del task): serve a richiamare i ricordi pertinenti.
// TaskId: il task che sta svolgendo (null = risposta di chat); ThreadId: il thread in cui risponde (dove compaiono le sue domande).
// Requester e RequestId: in chat, la persona che ha menzionato l'agente e il suo messaggio (lì va la card di approvazione dei tool).
// Origin: in chat, il messaggio con la richiesta originale. Di solito è RequestId; dopo una card RequestId è la risposta alla card.
public sealed record AgentCall(int ChannelId, int Depth, string? Focus = null, int? TaskId = null, long? ThreadId = null,
    string? Requester = null, long? RequestId = null, MessageDto? Origin = null)
{
    // La richiesta a cui si legano i voti sulla risposta: quella originale se c'è, altrimenti ciò su cui l'agente lavora.
    public string? Topic => Origin?.Text ?? Focus;

    // Risposta in chat di primo livello (non task, non delega): ha una sessione per canale e può chiedere approvazioni.
    public bool InChat => TaskId is null && Depth == 0;
}

// Esegue un agente (LLM del suo provider + tool MCP + strumenti per collaborare, oppure remoto via A2A).
// Collaborazione: un agente chiama ask_agent per consultare un altro agente; domanda e risposta compaiono nel canale.
public sealed class AgentRuntime(LlmClients llms, AgentSettingsStore store, WorkspaceStore ws, WorkspaceBus bus, NativeTools native, MemoryStore memory, AgentVotes votes,
    AgentActivity activity, AgentLimits limits, A2APeers peers, AgentSessionStore sessions, ILogger<AgentRuntime> log)
{
    public const int MaxDelegationDepth = 2; // A chiede a B, B può chiedere a C; C non delega oltre (niente catene infinite)

    // stream: se c'è, la risposta di un agente locale arriva a pezzi nel canale mentre la scrive (daemon e A2A restano interi).
    // needsInput: chiamato se il testo non è una risposta ma la domanda di un agente remoto che aspetta un chiarimento.
    public async Task<string> AskAsync(string agent, string prompt, CancellationToken ct, AgentCall? call = null, AgentStream? stream = null, Action? needsInput = null)
    {
        var s = store.Get();
        if (s.FindLocal(agent) is { DaemonOwner: { } owner } onDaemon)
        {
            // Il prompt (con il contesto del canale) esce verso il computer di owner: solo se owner vede quel canale.
            if (call is not null && !await ws.CanAccessAsync(call.ChannelId, owner))
                throw new InvalidOperationException(T("agent.daemonCannotSee", onDaemon.Name, owner));
            var recall = await MemoryContextProvider.RecallAsync(memory, votes, onDaemon, call, ct);
            List<ChatMessage> messages = [new(ChatRole.System, onDaemon.Prompt + (recall is null ? "" : "\n" + recall)), new(ChatRole.User, prompt)];
            return (await llms.For(onDaemon).GetResponseAsync(messages, null, ct)).Text.Trim();
        }
        if (s.FindLocal(agent) is { } local)
            return await RunLocalAsync(s, local, call, [call is { InChat: true } ? SessionHistory.Request(prompt, call.Focus) : new(ChatRole.User, prompt)], null, stream, ct);
        if (s.A2AAgents.FirstOrDefault(a => a.Enabled && a.Name.Equals(agent, StringComparison.OrdinalIgnoreCase)) is { } remote)
        {
            var reply = await peers.AskAsync(remote, prompt, ConversationKey(call), ct, resumable: call is not { Depth: > 0 });
            if (!reply.NeedsInput) return reply.Text.Trim();
            needsInput?.Invoke();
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

    // Riprende un lavoro fermo su una card di approvazione: stessa sessione dell'agente, più la decisione della persona.
    // Approvato: il FunctionInvokingChatClient esegue le chiamate in sospeso; rifiutato: il modello riceve il rifiuto e prosegue.
    // Se lo strumento lo voleva un delegato, la catena riparte dal più interno: ogni risposta compare nel canale e diventa
    // il risultato della chiamata ask_agent di chi aveva delegato, fino all'agente di primo livello (agent, autore della card).
    public async Task<string> ResumeApprovalAsync(string agent, string state, bool approved, string by, AgentCall call, CancellationToken ct, AgentStream? stream = null)
    {
        var s = store.Get();
        var chain = ToolApprovals.Parse(state, agent);
        var reason = approved ? null : T("approval.rejectedBy", by);
        var answer = "";
        for (var i = 0; i < chain.Count; i++)
        {
            var frame = chain[i];
            var depth = chain.Count - 1 - i;
            if (s.FindLocal(frame.Agent) is not { DaemonOwner: null } local) throw new InvalidOperationException(T("agent.notFound", frame.Agent));
            List<ChatMessage> messages = i == 0
                ? [new(ChatRole.User, [.. frame.Requests.Select(r => (AIContent)r.CreateResponse(approved, reason))])]
                : [new(ChatRole.User, T("approval.delegateAnswered", chain[i - 1].Agent))];
            DelegateAnswer? delegated = i == 0 ? null : new(chain[i - 1].Agent, frame.CallId, answer);
            if (depth == 0) return await RunLocalAsync(s, local, call with { Depth = 0 }, messages, frame.Session, stream, ct, delegated);
            try
            {
                answer = await AsDelegateAsync(call.ChannelId, frame.Agent, depth,
                    token => RunLocalAsync(s, local, call with { Depth = depth, Focus = frame.Focus, Origin = null }, messages, frame.Session, null, token, delegated), ct);
            }
            // Il delegato vuole un altro strumento: nuova card, con le sessioni di chi aspetta ancora sopra di lui.
            catch (DelegationPausedException p)
            {
                var root = s.FindLocal(chain[^1].Agent) ?? throw new InvalidOperationException(T("agent.notFound", chain[^1].Agent));
                return await AskApprovalAsync([.. p.Chain, .. chain.Skip(i + 1)], root, call with { Depth = 0 }, "");
            }
            var answered = answer.Length > 0;
            if (!answered) answer = T("agent.noAnswer");
            var posted = await ws.PostAsync(call.ChannelId, frame.Agent, AuthorKind.Agent, answer, WorkspaceStore.NoMentions);
            if (answered) await votes.RecordAsync(posted, frame.Focus);
        }
        return answer; // non si arriva qui: l'ultimo della catena è sempre di primo livello
    }

    // La risposta di un delegato ripreso dopo l'approvazione, per la chiamata ask_agent (CallId) di chi l'aveva chiesta.
    sealed record DelegateAnswer(string Agent, string? CallId, string Answer);

    // Agente locale: LLM del suo provider + tool MCP e strumenti nativi consentiti dalla scheda, come ChatClientAgent di MAF.
    async Task<string> RunLocalAsync(AgentSettings s, LocalAgentConfig local, AgentCall? call, List<ChatMessage> messages, JsonElement? savedSession,
        AgentStream? stream, CancellationToken ct, DelegateAnswer? delegated = null)
    {
        // Solo i server MCP e gli strumenti nativi che la scheda dell'agente consente; ogni tool MCP passa dalla card di approvazione,
        // tranne quelli dei server fidati.
        var servers = s.McpServers.Where(m => local.Can(AgentTools.McpPrefix + m.Name)).ToList();
        var (byServer, clients, notices) = await AgentConnections.ConnectMcpByServerAsync(servers, store.AllowStdio, ct);
        foreach (var n in notices) log.LogWarning("{Notice}", n);
        var tools = ToolApprovals.Tools(byServer, [.. servers.Where(m => m.Trusted).Select(m => m.Name)]);
        var pause = new PendingDelegation(); // un delegato fermo su un'approvazione durante questo giro
        if (call is not null)
        {
            var team = await ws.ChannelAgentNamesAsync(call.ChannelId);
            if (local.Can(AgentTools.Collaborate)) { await WarmTeamAsync(s, team, ct); tools.AddRange(CollaborationTools(s, local.Name, call, team, pause, ct)); }
            tools.AddRange(native.For(local, call, team));
        }
        try
        {
            // Agente di Microsoft Agent Framework sopra il client di LlmClients, usato così com'è: function invocation,
            // limite di parallelismo, conteggio token e telemetria li aggiunge già LlmClients. La memoria entra
            // nelle istruzioni tramite MemoryContextProvider.
            var llm = new ChatClientAgent(llms.For(local), new ChatClientAgentOptions
            {
                Name = local.Name,
                ChatOptions = new ChatOptions { Instructions = local.Prompt },
                AIContextProviders = [new MemoryContextProvider(memory, votes, local, call)],
                UseProvidedChatClientAsIs = true,
            });
            // In chat la sessione del canale continua (SessionHistory); un task o una delega parte da zero, una ripresa dalla card.
            var session = savedSession is { } saved ? await llm.DeserializeSessionAsync(saved, cancellationToken: ct)
                : call is { InChat: true } ? await ChannelSessionAsync(llm, local.Name, call.ChannelId, ct)
                : await llm.CreateSessionAsync(ct);
            if (delegated is not null && !AnswerDelegation(llm, session, delegated))
                messages = [new(ChatRole.User, T("approval.delegateAnswer", delegated.Agent, delegated.Answer))];
            AgentResponse response;
            try
            {
                response = await RunAsync(llm, messages, session, RunOptions(tools.Count > 0 ? tools : null), stream, ct);
            }
            // Modelli senza function calling (alcuni modelli Ollama piccoli): l'agente risponde lo stesso, senza strumenti.
            catch (Exception ex) when (tools.Count > 0 && !ct.IsCancellationRequested && ex.GetBaseException().Message.Contains("does not support tools", StringComparison.OrdinalIgnoreCase))
            {
                log.LogWarning("Il modello di {Agent} non supporta gli strumenti: risponde senza deleghe né tool MCP", local.Name);
                stream?.Reset();
                session = await llm.CreateSessionAsync(ct);
                response = await RunAsync(llm, messages, session, RunOptions(null), stream, ct);
            }
            // Un delegato aspetta un'approvazione: questo agente si ferma con lui (ask_agent ha chiuso il giro con Terminate).
            if (pause.Value is { } waiting)
                return await AskApprovalAsync([.. waiting.Chain, new(local.Name, await llm.SerializeSessionAsync(session, cancellationToken: ct), [], waiting.CallId, call?.Topic)],
                    local, call, response.Text.Trim());
            var requests = ToolApprovals.Requests(response.Messages);
            if (requests.Count > 0)
                return await AskApprovalAsync([new(local.Name, await llm.SerializeSessionAsync(session, cancellationToken: ct), requests, Focus: call?.Topic)], local, call, response.Text.Trim());
            if (call is { InChat: true }) await KeepChannelSessionAsync(llm, session, local.Name, call.ChannelId, ct);
            return response.Text.Trim();
        }
        finally
        {
            foreach (var c in clients) await c.DisposeAsync();
        }
    }

    // L'agente (o un suo delegato) vuole usare strumenti MCP, che chiedono sempre approvazione. La card Approva/Rifiuta porta
    // le sessioni salvate (chain, dal più interno a questo agente): in un task va nel suo thread (RunTaskAsync vede la card aperta
    // e mette il task in attesa); in chat va nel thread della richiesta e può rispondere solo chi ha menzionato l'agente
    // (AnswerCardAsync rimette l'agente in coda in quel thread). In una delega la catena risale a chi ha delegato
    // (DelegationPausedException), fino al primo livello. In chat, quando a chiedere è un agente, lo strumento non parte e l'agente lo dice.
    async Task<string> AskApprovalAsync(IReadOnlyList<PausedAgent> chain, LocalAgentConfig local, AgentCall? call, string text)
    {
        if (call is { Depth: > 0 }) throw new DelegationPausedException(chain);
        var names = ToolApprovals.Names(chain[0].Requests);
        if (call is null || call.TaskId is null && call.Requester is null) return T("approval.needsTask", names);
        var state = ToolApprovals.Serialize(chain);
        try
        {
            await ws.CreateCardAsync(call.ChannelId, local.Name, ToolApprovals.Question(chain), CardKind.Single,
                [T("approval.approve"), T("approval.reject")], allowOther: false, CardRules.DefaultHours, call.TaskId,
                call.TaskId is null ? call.ThreadId ?? call.RequestId : call.ThreadId, state, audience: call.TaskId is null ? call.Requester : null, requestId: call.Origin?.Id);
        }
        catch (ArgumentException ex) { return T("approval.cannotAsk", names, ex.Message); } // es. task chiesto da un agente
        log.LogInformation("Agente {Agent}: {Where} in attesa di approvazione per {Tools} di {Owner}", local.Name,
            call.TaskId is { } taskId ? $"task {taskId}" : $"canale {call.ChannelId}", names, chain[0].Agent);
        // In chat la card basta: senza testo dell'agente non si pubblica nient'altro (ReplyAsync).
        return text.Length > 0 || call.InChat ? text : T("approval.waiting", names);
    }

    // Ripresa di chi aveva delegato: la chiamata ask_agent rimasta in attesa riceve la risposta vera del delegato al posto
    // dell'avviso di attesa, così il modello la vede come risultato dello strumento. Con una storia tenuta dal servizio
    // del modello (non in memoria) o senza quella chiamata, false: la risposta va nel messaggio di ripresa.
    static bool AnswerDelegation(ChatClientAgent llm, AgentSession session, DelegateAnswer delegated)
    {
        if (llm.ChatHistoryProvider is not InMemoryChatHistoryProvider history || delegated.CallId is null) return false;
        var messages = history.GetMessages(session).ToList();
        var found = false;
        foreach (var m in messages)
            for (var i = 0; i < m.Contents.Count; i++)
                if (m.Contents[i] is FunctionResultContent r && r.CallId == delegated.CallId)
                {
                    m.Contents[i] = new FunctionResultContent(r.CallId, delegated.Answer);
                    found = true;
                }
        if (found) history.SetMessages(session, messages);
        return found;
    }

    // La sessione dell'agente in questo canale, se ce n'è una recente e leggibile; altrimenti una nuova.
    async Task<AgentSession> ChannelSessionAsync(ChatClientAgent llm, string agent, int channelId, CancellationToken ct)
    {
        if (await sessions.LoadAsync(channelId, agent, ct) is { } kept)
        {
            try { return await llm.DeserializeSessionAsync(kept, cancellationToken: ct); }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or NotSupportedException)
            {
                log.LogWarning(ex, "Sessione di {Agent} nel canale {Channel} non ripristinabile: riparte da zero", agent, channelId);
            }
        }
        return await llm.CreateSessionAsync(ct);
    }

    // Salva la sessione del canale ridotta da SessionHistory. Un errore qui non deve far perdere la risposta già pronta.
    async Task KeepChannelSessionAsync(ChatClientAgent llm, AgentSession session, string agent, int channelId, CancellationToken ct)
    {
        // Storia gestita dal servizio del modello (conversation id): niente da conservare qui.
        if (llm.ChatHistoryProvider is not InMemoryChatHistoryProvider history) return;
        try
        {
            history.SetMessages(session, SessionHistory.Compact(history.GetMessages(session)));
            await sessions.SaveAsync(channelId, agent, await llm.SerializeSessionAsync(session, cancellationToken: ct), ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            log.LogWarning(ex, "Sessione di {Agent} nel canale {Channel} non salvata", agent, channelId);
        }
    }

    // Con uno stream la risposta arriva con RunStreamingAsync di MAF: ogni testo va all'anteprima del canale, il resto
    // (chiamate e risultati degli strumenti, richieste di approvazione, token) finisce nella risposta ricomposta come con RunAsync.
    static async Task<AgentResponse> RunAsync(ChatClientAgent llm, List<ChatMessage> messages, AgentSession session, ChatClientAgentRunOptions options,
        AgentStream? stream, CancellationToken ct)
    {
        if (stream is null) return await llm.RunAsync(messages, session, options, ct);
        List<AgentResponseUpdate> updates = [];
        await foreach (var update in llm.RunStreamingAsync(messages, session, options, ct))
        {
            updates.Add(update);
            var text = string.Concat(update.Contents.OfType<TextContent>().Select(t => t.Text));
            if (text.Length > 0) stream.Push(text);
            else stream.Flush(); // strumento in arrivo o in esecuzione: esce il testo trattenuto
        }
        return updates.ToAgentResponse();
    }

    static ChatClientAgentRunOptions RunOptions(List<AITool>? tools) => new() { ChatOptions = tools is null ? null : new ChatOptions { Tools = tools } };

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
    List<AITool> CollaborationTools(AgentSettings s, string self, AgentCall call, List<string> team, PendingDelegation pause, CancellationToken ct) =>
    [
        AIFunctionFactory.Create(() => Directory(s, self, team) is { Length: > 0 } d ? d : T("agent.noOtherAgents"),
            "list_agents", T("tool.list_agents")),
        AIFunctionFactory.Create(
            async (string agent, string question) => await DelegateAsync(s, self, agent, question, call, team, pause, ct),
            "ask_agent", T("tool.ask_agent")),
    ];

    // Sotto-compito del workflow di un task (TaskWorkflow): come una chiamata ask_agent di self (domanda e risposta nel canale),
    // ma fuori da un giro del modello, quindi senza una sessione di chi coordina da mettere in pausa. Se il delegato vuole
    // uno strumento da approvare la risposta lo dice, e chi coordina può chiederlo di nuovo con ask_agent nella composizione.
    // context: altro materiale per il delegato (es. i risultati delle fasi prima di un flusso), che non si ripete nel canale.
    // Answered: il delegato ha risposto davvero; false se Text spiega perché non l'ha fatto (errore, approvazione, domanda, non nel canale).
    public async Task<(string Text, bool Answered)> ConsultAsync(string self, string target, string question, AgentCall call, CancellationToken ct, string context = "")
    {
        var delegation = new PendingDelegation();
        var text = await DelegateAsync(store.Get(), self, target, question, call, await ws.ChannelAgentNamesAsync(call.ChannelId), delegation, ct, context);
        return (text, delegation.Answered);
    }

    async Task<string> DelegateAsync(AgentSettings s, string self, string target, string question, AgentCall call, List<string> team,
        PendingDelegation pause, CancellationToken ct, string context = "")
    {
        var name = team.FirstOrDefault(n => n.Equals(target.TrimStart('@'), StringComparison.OrdinalIgnoreCase));
        if (name is null) return T("agent.notInChannel", target, Directory(s, self, team));
        if (name.Equals(self, StringComparison.OrdinalIgnoreCase)) return T("agent.selfDelegation");
        if (call.Depth >= MaxDelegationDepth) return T("agent.delegationLimit");
        var invocation = FunctionInvokingChatClient.CurrentContext; // questa chiamata ask_agent (letta prima di entrare nel delegato)

        // Senza "@": la delega non deve far partire anche la risposta automatica alle menzioni.
        await ws.PostAsync(call.ChannelId, self, AuthorKind.Agent, T("agent.asks", name, question), WorkspaceStore.NoMentions);
        // Il delegato lavora sulla domanda che riceve, non sulla richiesta iniziale. In un flusso la domanda è l'istruzione fissa del passo:
        // l'argomento sta nel task, quindi si tengono entrambi.
        var focus = context.Length == 0 ? question : $"{question}\n{call.Focus}";
        try
        {
            var prompt = T("agent.prompt.delegate", name, self, question + context, await ws.TranscriptAsync(call.ChannelId));
            var asksBack = false;
            var answer = await AsDelegateAsync(call.ChannelId, name, call.Depth + 1,
                token => AskAsync(name, prompt, token, call with { Depth = call.Depth + 1, Focus = focus, Origin = null }, needsInput: () => asksBack = true), ct);
            var answered = answer.Length > 0 && !asksBack;
            if (answer.Length == 0) answer = T("agent.noAnswer");
            var posted = await ws.PostAsync(call.ChannelId, name, AuthorKind.Agent, answer, WorkspaceStore.NoMentions);
            if (answered) await votes.RecordAsync(posted, focus);
            pause.Answered = answered;
            return answer;
        }
        // Il delegato aspetta un'approvazione: il giro di questo agente si chiude qui (Terminate) e RunLocalAsync risale la catena.
        // Una sola attesa per giro: se due deleghe parallele si fermano, la seconda torna come strumento non approvato.
        catch (DelegationPausedException p)
        {
            var names = ToolApprovals.Names(p.Chain[0].Requests);
            if (invocation is null) return T("approval.cannotAsk", names, T("approval.inSubtask")); // sotto-compito del workflow (ConsultAsync)
            if (!pause.TrySet(p.Chain, invocation.CallContent.CallId))
                return T("approval.cannotAsk", names, T("approval.oneAtATime"));
            invocation.Terminate = true;
            return T("approval.delegateWaiting", name, names);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            log.LogWarning(ex, "Delega da {From} a {To} fallita", self, name);
            return T("agent.couldNotAnswer", name, ex.GetBaseException().Message);
        }
    }

    // Il lavoro di un delegato: un lavoro a sé (i token e il modello di chi risponde non finiscono in quello di chi ha chiesto),
    // con l'indicatore "sta scrivendo". Fermarsi su un'approvazione non è un errore: l'attesa esce dopo aver chiuso il lavoro.
    async Task<string> AsDelegateAsync(int channelId, string name, int depth, Func<CancellationToken, Task<string>> work, CancellationToken ct)
    {
        bus.Publish(new("typing", channelId, Agent: name, Typing: true));
        try
        {
            var answer = "";
            DelegationPausedException? paused = null;
            await activity.TrackAsync(new AgentJob(channelId, name, null, depth), async () =>
            {
                try { answer = await limits.WithinTimeLimitAsync(name, work, ct); } // tempo massimo del delegato (AgentLimits)
                catch (DelegationPausedException p) { paused = p; }
            }, "delega", ct);
            return paused is null ? answer : throw paused;
        }
        finally
        {
            bus.Publish(new("typing", channelId, Agent: name, Typing: false));
        }
    }

    // Il delegato fermo su un'approvazione durante il giro di un agente, e la chiamata ask_agent che aspetta la sua risposta.
    sealed class PendingDelegation
    {
        (IReadOnlyList<PausedAgent> Chain, string CallId)? value;
        readonly Lock gate = new();

        public bool Answered { get; set; } // letto solo da ConsultAsync, che ne crea una per ogni delega

        public (IReadOnlyList<PausedAgent> Chain, string CallId)? Value { get { lock (gate) return value; } }

        public bool TrySet(IReadOnlyList<PausedAgent> chain, string callId)
        {
            lock (gate)
            {
                if (value is not null) return false;
                value = (chain, callId);
                return true;
            }
        }
    }

    static string Short(string text) => text.Length <= 140 ? text : text[..140] + "…";
}

// Lavoratore degli agenti: risponde alle @menzioni e svolge i task assegnati, pubblicando tutto nel canale.
// Parallelo: fino a Agents:MaxParallel job insieme (default: numero di core). Due job dello stesso agente nello stesso canale
// restano in ordine (la seconda risposta vede la prima); agenti diversi, o canali diversi, lavorano contemporaneamente.
public sealed class AgentWorker(AgentQueue queue, WorkspaceStore ws, AgentRuntime runtime, AgentSettingsStore settings, WorkspaceBus bus,
    MemoryStore memory, AgentVotes votes, LlmClients llms, AgentActivity activity, AgentLimits limits, AgentStops stops, TaskWorkflowRunner workflows, WorkflowRuns runs, TimeProvider time, IConfiguration config,
    ILogger<AgentWorker> log) : BackgroundService
{
    readonly int parallelism = Math.Max(1, config.GetValue("Agents:MaxParallel", Environment.ProcessorCount));
    readonly KeyedLocks conversations = new();

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        foreach (var t in await ws.RecoverAgentTasksAsync()) queue.Enqueue(new(t.ChannelId, t.Assignee!, t.Id, 0));
        log.LogInformation("Agenti: fino a {Parallelism} job in parallelo", parallelism);

        await Parallel.ForEachAsync(queue.ReadAllAsync(ct), new ParallelOptions { MaxDegreeOfParallelism = parallelism, CancellationToken = ct },
            async (job, token) =>
            {
                using var _ = await conversations.LockAsync($"{job.Agent.ToLowerInvariant()}|{job.ChannelId}", token);
                await HandleAsync(job, token);
            });
    }

    async Task HandleAsync(AgentJob job, CancellationToken ct)
    {
        // Il token del lavoro: si annulla quando si ferma il server (ct) o quando una persona preme "Ferma" (stop.StoppedBy).
        using var stop = stops.Start(job.ChannelId, job.Agent, ct);
        var work = stop.Token;
        bus.Publish(new("typing", job.ChannelId, Agent: job.Agent, Typing: true));
        try
        {
            await activity.TrackAsync(job, async () =>
            {
                if (job.TaskId is { } id) await RunTaskAsync(job, id, stop, work);
                else await ReplyAsync(job, stop, work);
                await SummarizeAsync(job, work);
            }, ct: work);
        }
        // Fermato da una persona: il testo già scritto è stato salvato (ReplyAsync/RunTaskAsync), non è un errore.
        catch (Exception) when (Stopped(stop, ct))
        {
            log.LogInformation("Agente {Agent} fermato nel canale {Channel}", job.Agent, job.ChannelId);
        }
        catch (Exception ex) when (!work.IsCancellationRequested)
        {
            log.LogWarning(ex, "Agente {Agent} fallito", job.Agent);
            // Il canale può essere stato cancellato nel frattempo: un errore qui non deve uscire dal worker (spegnerebbe l'host).
            try { await ws.PostAsync(job.ChannelId, "Sistema", AuthorKind.System, T("agent.couldNotAnswer", job.Agent, ex.GetBaseException().Message),
                parentId: job.TaskId is null ? job.ParentId : null); } // in chat nel thread della richiesta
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

    // Anteprima della risposta nel canale (nel thread parentId) mentre l'agente la scrive; i marcatori non escono mai come testo.
    AgentStream StreamFor(AgentJob job, long? parentId) =>
        new(bus.Publish, time, job.ChannelId, job.Agent, parentId, [TakeMarker, HandMarker, SecretRules.Marker]);

    // Fermato da una persona e non perché si spegne il server (in quel caso il lavoro riparte o resta da fare, niente messaggio).
    static bool Stopped(AgentStops.Scope stop, CancellationToken serverCt) => stop.StoppedBy is not null && !serverCt.IsCancellationRequested;

    async Task ReplyAsync(AgentJob job, AgentStops.Scope stop, CancellationToken ct)
    {
        var stream = StreamFor(job, job.ParentId);
        try { await ReplyAsync(job, stream, ct); }
        catch (Exception) when (stop.StoppedBy is { } by && ct.IsCancellationRequested)
        {
            // Quello che si vedeva nell'anteprima resta nel canale, segnato come interrotto. @menzioni spente: una risposta
            // a metà non deve far partire altri agenti.
            await ws.PostAsync(job.ChannelId, job.Agent, AuthorKind.Agent, StoppedText(job.Agent, stream, by), WorkspaceStore.NoMentions, parentId: job.ParentId);
            throw;
        }
        finally { stream.End(); }
    }

    // Il testo già uscito come anteprima (Sent: niente ragionamento né marcatori) più la nota di chi l'ha fermato.
    internal static string StoppedText(string agent, AgentStream stream, string by)
    {
        stream.Flush();
        var who = by.Split('@')[0];
        var partial = stream.Sent.TrimEnd();
        return partial.Length > 0 ? $"{partial}\n\n{T("agent.stoppedBy", who)}" : T("agent.stoppedBefore", agent, who);
    }

    async Task ReplyAsync(AgentJob job, AgentStream stream, CancellationToken ct)
    {
        var request = job.MessageId is { } id ? await ws.MessageAsync(job.ChannelId, id)
            : (await ws.LatestMessagesAsync(job.ChannelId, 5)).LastOrDefault(m => m.Text.Contains('@' + job.Agent, StringComparison.OrdinalIgnoreCase));
        // Dopo una card il messaggio che riattiva l'agente è la risposta della persona ("Approva"): la richiesta è quella salvata sulla card.
        var origin = job.OriginId is { } first ? await ws.MessageAsync(job.ChannelId, first) : request;
        var call = new AgentCall(job.ChannelId, 0, request?.Text, ThreadId: job.ParentId,
            Requester: request is { Kind: AuthorKind.User } asker ? asker.Author : null, RequestId: request?.Id, Origin: origin);
        var asked = call.Topic;
        var startedAt = DateTimeOffset.UtcNow;
        string reply;
        // Risposta a una card di approvazione chiesta in chat: riprende la sessione salvata sulla card con la decisione.
        if (job.ParentId is { } root && await ws.TakeChatApprovalAsync(job.ChannelId, job.Agent, root) is { } approval)
        {
            asked = ToolApprovals.Parse(approval.State, job.Agent)[^1].Focus ?? asked;
            reply = (await limits.WithinTimeLimitAsync(job.Agent, token => runtime.ResumeApprovalAsync(job.Agent, approval.State, approval.Approved, approval.By, call with { Requester = approval.By, Focus = asked }, token, stream), ct)).Trim();
        }
        else
        {
            var prompt = T("agent.prompt.reply", job.Agent, await ws.TranscriptAsync(job.ChannelId), TakeMarker, await TeamAsync(job.Agent, job.ChannelId)) + SecretHint(job.Agent);
            reply = await limits.WithinTimeLimitAsync(job.Agent, token => runtime.AskAsync(job.Agent, prompt, token, call, stream), ct);
        }
        // Fermo su una card di approvazione appena chiesta: la domanda è già nel thread, nessun altro messaggio.
        if (reply.Length == 0 && await ws.AwaitsChatApprovalAsync(job.ChannelId, job.Agent, startedAt)) return;
        // Agente daemon che chiede un segreto: scheda cifrata per il suo computer; risponde chi l'ha menzionato.
        if (IsDaemon(job.Agent) && SecretRules.ParseMarker(reply) is { } secret)
        {
            try
            {
                await ws.CreateSecretCardAsync(job.ChannelId, job.Agent, secret.Name, secret.Question, null, job.ParentId ?? request?.Id,
                    request is { Kind: AuthorKind.User } r ? r.Author : null, origin?.Id);
                return;
            }
            catch (ArgumentException ex) // es. computer senza chiave: lo si dice nel canale invece della scheda
            {
                reply = ex.Message;
                asked = null; // è un errore del server, non una risposta dell'agente: i voti non ne fanno un esempio
            }
        }
        // Lavoro vero: diventa un task della richiesta (conferma nel suo thread, poi il lavoro parte dalla coda).
        if (reply.TrimStart().StartsWith(TakeMarker, StringComparison.OrdinalIgnoreCase))
        {
            var plan = reply.TrimStart()[TakeMarker.Length..].Trim();
            // Dopo una card il task è della richiesta originale: la risposta alla card sta nel thread di un messaggio dell'agente.
            if ((origin ?? request) is { } source && await ws.TakeAsTaskAsync(job.ChannelId, job.Agent, source.Id, plan) is not null) return;
            reply = plan; // task non creabile (es. la richiesta ne ha già uno): resta il piano, mai il marcatore grezzo
        }
        var posted = await ws.PostAsync(job.ChannelId, job.Agent, AuthorKind.Agent, reply.Length > 0 ? reply : T("agent.noAnswer"), job.Depth, parentId: job.ParentId);
        if (reply.Length > 0) await votes.RecordAsync(posted, asked);
    }

    // Il task è del suo assegnatario, che lo coordina: può dividerlo tra gli altri agenti (ask_agent) e poi compone il risultato.
    const string TakeMarker = "TASK:";

    bool IsDaemon(string agent) => settings.Get().FindLocal(agent)?.DaemonOwner is not null;

    // Solo agli agenti daemon: un segreto cifrato ha senso solo se la chiave per aprirlo sta sul computer, non sul server.
    string SecretHint(string agent) => IsDaemon(agent) ? "\n" + T("agent.prompt.secret", SecretRules.Marker) : "";
    static string HandMarker => T("agent.handMarker");

    // Il piano del task: chi coordina sceglie i sotto-compiti da affidare in parallelo agli altri agenti del canale.
    // Solo agenti locali (sul server) che possono collaborare, e solo se nel canale c'è qualcuno a cui affidarli.
    // Un modello che non risponde in JSON, o un errore, vuol dire nessun piano: il task procede come prima, tutto in composizione.
    async Task<IReadOnlyList<Subtask>> PlanAsync(AgentJob job, TaskDto task, string context, CancellationToken ct)
    {
        var s = settings.Get();
        // Il coordinatore degli audit ha un piano fisso: i tre revisori del canale, sempre (AuditTeam).
        if (AuditTeam.FixedPlan(job.Agent, task.Description, await ws.ChannelAgentNamesAsync(job.ChannelId)) is { } fixedPlan) return fixedPlan;
        if (s.FindLocal(job.Agent) is not { DaemonOwner: null } local || !local.Can(AgentTools.Collaborate)) return [];
        var team = await ws.ChannelAgentNamesAsync(job.ChannelId);
        await runtime.WarmTeamAsync(s, team, ct);
        var directory = runtime.Directory(s, job.Agent, team);
        if (directory.Length == 0) return [];
        var prompt = T("agent.prompt.plan", job.Agent, task.Id, task.Title, (task.Description + "\n" + context).Trim(), directory, TaskWorkflow.MaxSubtasks);
        try
        {
            var reply = await llms.For(local).GetResponseAsync([new(ChatRole.System, local.Prompt), new(ChatRole.User, prompt)], null, ct);
            var plan = TaskPlanParser.Parse(reply.Text, team, job.Agent);
            log.LogInformation("Task {Task}: {Count} sotto-compiti in parallelo", task.Id, plan.Count);
            return plan;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            log.LogWarning(ex, "Task {Task}: piano non riuscito, procede senza sotto-compiti", task.Id);
            return [];
        }
    }

    static string Subtasks(IReadOnlyList<SubtaskResult> results) => results.Count == 0 ? "" : T("agent.prompt.taskSubtasks", Answers(results));

    static string Answers(IReadOnlyList<SubtaskResult> results) =>
        string.Join("\n\n", results.Select(r => $"[{r.Subtask!.Agent}] {r.Subtask.Question}\n{r.Answer}"));

    // Cosa riceve ogni passo di un flusso oltre alle sue istruzioni: il testo di partenza, i risultati delle fasi precedenti e
    // le risposte già date dalle persone alle schede del task.
    static string FlowContext(TaskDto task, IReadOnlyList<SubtaskResult> earlier, string answers) =>
        (task.Description.Length == 0 ? "" : T("agent.prompt.flowInput", task.Description))
        + (earlier.Count == 0 ? "" : T("agent.prompt.flowEarlier", Answers(earlier)))
        + (answers.Length == 0 ? "" : "\n\n" + T("agent.prompt.taskAnswers", answers));

    async Task RunTaskAsync(AgentJob job, int taskId, AgentStops.Scope stop, CancellationToken ct)
    {
        if (await ws.StartTaskAsync(taskId) is not { } task) return; // già preso o chiuso
        var stream = StreamFor(job, task.MessageId);
        try { await RunTaskAsync(job, task, stream, ct); }
        catch (Exception) when (stop.StoppedBy is { } by && ct.IsCancellationRequested)
        {
            // Task fermato: non torna "da fare" (ripartirebbe da solo al riavvio), si chiude come fallito con il motivo.
            // Anche i checkpoint del suo workflow non servono più.
            await workflows.ForgetAsync(taskId);
            var text = StoppedText(job.Agent, stream, by);
            await ws.FinishTaskAsync(taskId, WorkStatus.Failed, T("agent.stoppedTask", by.Split('@')[0]));
            await ws.PostAsync(job.ChannelId, job.Agent, AuthorKind.Agent, text, WorkspaceStore.NoMentions, parentId: task.MessageId);
            throw;
        }
        finally { stream.End(); }
    }

    async Task RunTaskAsync(AgentJob job, TaskDto task, AgentStream stream, CancellationToken ct)
    {
        var taskId = task.Id;
        string result;
        var startedAt = DateTimeOffset.UtcNow;
        HashSet<long> decided = []; // card di approvazione la cui risposta è già stata usata dal workflow in questo giro
        stream.Reset(); // se il task riparte (sotto), l'anteprima del giro precedente si svuota
        try
        {
            var call = new AgentCall(job.ChannelId, 0, $"{task.Title}\n{task.Description}", task.Id, task.MessageId);
            // Card di approvazione aperta prima dei workflow (task senza checkpoint) a cui si è risposto: riprende la stessa
            // sessione dell'agente con la decisione. Con il workflow la ripresa passa dal suo RequestPort (sotto).
            if (!await workflows.HasCheckpointAsync(taskId, ct) && await ws.TakeApprovalAsync(taskId) is { } approval)
            {
                startedAt = DateTimeOffset.UtcNow;
                result = (await limits.WithinTimeLimitAsync(job.Agent, token => runtime.ResumeApprovalAsync(job.Agent, approval.State, approval.Approved, approval.By, call, token, stream), ct)).Trim();
            }
            else
            {
                // Task nato da un messaggio: il thread della richiesta è la sua conversazione (risultato, domande, correzioni).
                var thread = task.MessageId is { } root ? await ws.ThreadTranscriptAsync(root) : null;
                var answers = await ws.CardAnswersForTaskAsync(taskId);
                var context = (thread is null ? "" : T("agent.prompt.taskThread", thread)) + (answers.Length == 0 ? "" : T("agent.prompt.taskAnswers", answers));
                startedAt = DateTimeOffset.UtcNow;
                // Task nato da un flusso: i passi sono quelli del flusso, fase per fase, non scelti dal modello.
                var flow = await ws.FlowPlanAsync(taskId, ct);
                // I passi riusciti prima che il task si fermasse su una persona: quegli agenti non rifanno il lavoro. Un passo si salva solo
                // se sono riusciti anche tutti quelli delle fasi prima: altrimenti ha lavorato su un errore e va rifatto con loro.
                var succeeded = new ConcurrentDictionary<(int Stage, string Agent), string>();
                if (flow is not null)
                    foreach (var done in await ws.FlowResultsAsync(taskId, ct)) succeeded[(done.Subtask!.Stage, done.Subtask.Agent)] = done.Answer ?? ""; // doppione: vale l'ultimo
                List<int>? stages = flow?.CountBy(s => s.Stage).OrderBy(g => g.Key).Select(g => g.Value).ToList();
                runs.Started(taskId, job.ChannelId, task.Title, job.Agent, flow, stages is null ? null : WorkflowGraph.ForStages(stages));
                // Workflow MAF con checkpoint: piano, sotto-compiti in parallelo, composizione. Riprende dopo un riavvio.
                // Tutto il workflow sta nel tempo massimo dell'agente che coordina (AgentLimits).
                Task<TaskWorkflowResult> RunWorkflowAsync() => limits.WithinTimeLimitAsync(job.Agent, work => workflows.RunAsync(taskId, new TaskWorkflowSteps(
                    PlanAsync: async token =>
                    {
                        var plan = flow ?? await PlanAsync(job, task, context, token);
                        runs.Planned(taskId, plan);
                        return plan;
                    },
                    ConsultAsync: async (subtask, token) =>
                    {
                        runs.SubtaskStarted(taskId, subtask);
                        if (!succeeded.TryGetValue((subtask.Stage, subtask.Agent), out var answer))
                        {
                            (answer, var answered) = await runtime.ConsultAsync(job.Agent, subtask.Agent, subtask.Question, call, token,
                                flow is null ? "" : FlowContext(task, subtask.Earlier, answers));
                            if (answered && flow is not null && flow.Where(s => s.Stage < subtask.Stage).All(s => succeeded.ContainsKey((s.Stage, s.Agent))))
                            {
                                await ws.AddFlowResultAsync(taskId, new(0, subtask, answer), token);
                                succeeded[(subtask.Stage, subtask.Agent)] = answer;
                            }
                        }
                        runs.SubtaskDone(taskId, subtask, answer);
                        return answer;
                    },
                    ComposeAsync: async (results, token) =>
                    {
                        runs.Composing(taskId);
                        var prompt = T("agent.prompt.task", job.Agent, task.Id, task.Title, task.Description, context + Subtasks(results),
                            await ws.TranscriptAsync(job.ChannelId), await TeamAsync(job.Agent, job.ChannelId), HandMarker) + SecretHint(job.Agent);
                        return await runtime.AskAsync(job.Agent, prompt, token, call, stream);
                    },
                    // Strumenti da approvare: il workflow aspetta la card nel suo RequestPort e riprende con la decisione.
                    AwaitingApprovalAsync: (since, _) => ws.PendingApprovalForTaskAsync(taskId, since),
                    DecisionAsync: async (cardId, _) =>
                    {
                        var answer = await ws.TakeCardApprovalAsync(taskId, cardId);
                        if (answer is not null) decided.Add(cardId);
                        return answer;
                    },
                    ResumeAsync: (decision, token) =>
                    {
                        runs.Resuming(taskId);
                        stream.Reset();
                        return runtime.ResumeApprovalAsync(job.Agent, decision.Request.State, decision.Approved, decision.By, call, token, stream);
                    },
                    Stages: stages), work), ct);
                var outcome = await RunWorkflowAsync();
                while (outcome.Waiting)
                {
                    var pending = await ws.OpenCardForTaskAsync(taskId, startedAt);
                    if (pending is null)
                    {
                        // La card è stata risposta mentre il workflow si fermava: riprende dal checkpoint.
                        outcome = await RunWorkflowAsync();
                        continue;
                    }
                    if (await ws.HandToRequesterAsync(taskId, pending.Question))
                        await ws.PostAsync(job.ChannelId, job.Agent, AuthorKind.Agent, T("card.handedOver", task.CreatedBy.Split('@')[0], task.Id),
                            WorkspaceStore.NoMentions, parentId: task.MessageId);
                    // Dopo il passaggio a una persona, una risposta successiva rimette sempre il task in coda.
                    // Se è arrivata fra la prima lettura e il passaggio, il task torna all'agente e il workflow riprende subito.
                    // Se non si può riprendere, è già in coda per un altro job o una persona lo ha chiuso: qui non si tocca più.
                    if (await ws.OpenCardForTaskAsync(taskId, startedAt) is null && await ws.ReclaimTaskAsync(taskId) is not null)
                    {
                        outcome = await RunWorkflowAsync();
                        continue;
                    }
                    runs.Finished(taskId, WorkflowPhases.Waiting);
                    return;
                }
                result = outcome.Text.Trim();
                runs.Finished(taskId, WorkflowPhases.Succeeded);
            }
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            runs.Finished(taskId, WorkflowPhases.Stopped); // fermato (pulsante Ferma) o server in arresto
            throw;
        }
        catch (Exception ex)
        {
            runs.Finished(taskId, WorkflowPhases.Failed, ex.GetBaseException().Message);
            await workflows.ForgetAsync(taskId); // es. tempo massimo: il workflow non va ripreso
            await ws.FinishTaskAsync(taskId, WorkStatus.Failed, ex.GetBaseException().Message);
            throw;
        }
        // Da qui il lavoro è fatto: un errore nel pubblicare non deve trasformare il task in «Fallito» perdendo il risultato.
        var hasResult = result.Length > 0;
        if (!hasResult) result = T("agent.noResult");
        // Agente daemon che chiede un segreto: scheda cifrata per il suo computer nel thread del task (OpenCardForTaskAsync lo ferma qui sotto).
        if (IsDaemon(job.Agent) && SecretRules.ParseMarker(result) is { } asked)
        {
            try { await ws.CreateSecretCardAsync(job.ChannelId, job.Agent, asked.Name, asked.Question, taskId, task.MessageId, null); }
            catch (ArgumentException ex) // computer senza chiave o task chiesto da un agente: il task si ferma con il motivo
            {
                await ws.FinishTaskAsync(taskId, WorkStatus.Failed, ex.Message);
                await ws.PostAsync(job.ChannelId, job.Agent, AuthorKind.Agent, T("agent.taskFailed", task.Id, task.Title, ex.Message), WorkspaceStore.NoMentions, parentId: task.MessageId);
                return;
            }
        }
        // Ha fatto una domanda con ask_question: il task aspetta la risposta, qualunque cosa abbia scritto dopo
        // (non ci si affida al modello per il marcatore). La scheda è già nel thread; qui solo l'avviso a chi deve rispondere.
        if (await ws.OpenCardForTaskAsync(taskId, startedAt) is { } card)
        {
            if (await ws.HandToRequesterAsync(taskId, card.Question))
                await ws.PostAsync(job.ChannelId, job.Agent, AuthorKind.Agent, T("card.handedOver", task.CreatedBy.Split('@')[0], task.Id),
                    WorkspaceStore.NoMentions, parentId: task.MessageId);
            // Come nel workflow: risposta arrivata fra la lettura della card e il passaggio, il task riparte con la risposta nel contesto.
            if (await ws.OpenCardForTaskAsync(taskId, startedAt) is null && await ws.ReclaimTaskAsync(taskId) is { } reclaimed)
                await RunTaskAsync(job, reclaimed, stream, ct);
            return;
        }
        // Risposta arrivata mentre l'agente scriveva ancora: non l'ha vista, quindi il testo di questo giro non è il risultato.
        // Il task è ancora suo e "In corso": riparte con la risposta. Ogni ripartenza richiede una nuova risposta di una persona.
        if (await ws.HasAnsweredCardForTaskAsync(taskId, startedAt, decided))
        {
            await RunTaskAsync(job, task, stream, ct);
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
        var posted = task.MessageId is { } r
            ? await ws.PostAsync(job.ChannelId, job.Agent, AuthorKind.Agent, result, WorkspaceStore.NoMentions, parentId: r)
            : await ws.PostAsync(job.ChannelId, job.Agent, AuthorKind.Agent, T("agent.taskCompleted", task.Id, task.Title, result), job.Depth);
        if (hasResult) await votes.RecordAsync(posted, $"{task.Title}\n{task.Description}"); // come il Focus del task: è ciò che si cerca la volta dopo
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
