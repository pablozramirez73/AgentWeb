using System.Collections.Concurrent;
using A2A;
using AgentWeb.Shared.Agents;
using Microsoft.EntityFrameworkCore;
using static AgentWeb.Shared.Lang;

namespace AgentWeb.Web;

// Risposta di un agente A2A remoto. NeedsInput: il suo task aspetta una risposta (input-required); la prossima richiesta
// nella stessa conversazione (stessa chiave) continua quel task invece di aprirne uno nuovo.
public sealed record A2AReply(string Text, bool NeedsInput);

// Agenti A2A remoti, da client:
// - la Agent Card si legge una volta e si tiene per CardTtl (le sue competenze finiscono nell'elenco degli agenti del canale);
// - ogni conversazione (chiave: il task, il thread o il canale da cui si chiama) riusa il suo contextId, salvato nel DB;
// - lavori lunghi: in streaming se la card lo dichiara, altrimenti si controlla lo stato finché il task non finisce.
//   Il tempo massimo del lavoro (AgentLimits) ferma l'attesa e chiede all'agente remoto di annullare il task.
public sealed class A2APeers(IDbContextFactory<AppDb> dbf, TimeProvider clock, ILogger<A2APeers> log)
{
    public static readonly TimeSpan CardTtl = TimeSpan.FromMinutes(10);
    static readonly TimeSpan MaxPoll = TimeSpan.FromSeconds(5);

    public static readonly TimeSpan FailedTtl = TimeSpan.FromMinutes(1);

    readonly ConcurrentDictionary<string, (AgentCard Card, DateTimeOffset At)> cards = new(StringComparer.OrdinalIgnoreCase);
    readonly ConcurrentDictionary<string, DateTimeOffset> failed = new(StringComparer.OrdinalIgnoreCase);

    public async Task<AgentCard> CardAsync(A2AAgentConfig a, CancellationToken ct)
    {
        var key = CacheKey(a);
        if (cards.TryGetValue(key, out var c) && clock.GetUtcNow() - c.At < CardTtl) return c.Card;
        try
        {
            var card = await AgentConnections.ResolveA2ACardAsync(a, ct);
            cards[key] = (card, clock.GetUtcNow());
            failed.TryRemove(key, out _);
            return card;
        }
        catch (Exception) when (!ct.IsCancellationRequested) { failed[key] = clock.GetUtcNow(); throw; }
    }

    // Per l'elenco degli agenti (sincrono): la descrizione e le competenze dalla card già letta, altrimenti un'etichetta generica.
    public string Describe(A2AAgentConfig a)
    {
        if (!cards.TryGetValue(CacheKey(a), out var c)) return T("agent.remoteA2A");
        var skills = (c.Card.Skills ?? []).Select(s => string.IsNullOrWhiteSpace(s.Description) || s.Description == c.Card.Description ? s.Name : $"{s.Name} ({s.Description})")
            .Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
        var text = string.IsNullOrWhiteSpace(c.Card.Description) ? T("agent.remoteA2A") : c.Card.Description.Trim();
        // Testo scritto da altri, che finisce nei prompt: corto e su una riga (una card non detta istruzioni lunghe).
        var line = (skills.Count == 0 ? text : $"{text} — {T("agent.skills", string.Join("; ", skills.Take(10)))}").ReplaceLineEndings(" ");
        return line.Length <= 300 ? line : line[..300] + "…";
    }

    // Legge in anticipo le card degli agenti remoti della squadra, senza far aspettare chi chiede oltre qualche secondo.
    public async Task WarmAsync(IEnumerable<A2AAgentConfig> agents, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(3));
        // Un agente che non ha risposto da poco non fa aspettare di nuovo (la domanda vera, se arriva, ci riprova).
        var now = clock.GetUtcNow();
        agents = agents.Where(a => !failed.TryGetValue(CacheKey(a), out var at) || now - at >= FailedTtl).ToList();
        await Task.WhenAll(agents.Select(async a =>
        {
            try { await CardAsync(a, cts.Token); }
            catch (Exception ex) when (!ct.IsCancellationRequested) { log.LogDebug(ex, "Card di {Agent} non letta", a.Name); }
        }));
    }

    // conversation: null = una domanda a sé (es. una prova); altrimenti la chiave della conversazione da continuare.
    // resumable false (deleghe: ogni domanda è a sé): si riusa il contextId ma mai un task rimasto in attesa di risposta.
    public async Task<A2AReply> AskAsync(A2AAgentConfig a, string text, string? conversation, CancellationToken ct, bool resumable = true)
    {
        AgentCard card;
        try { card = await CardAsync(a, ct); }
        catch (Exception ex) when (!ct.IsCancellationRequested) { throw new InvalidOperationException(T("a2a.cardUnreachable", a.Name, ex.GetBaseException().Message), ex); }
        var client = AgentConnections.CreateA2AClient(a, card);
        var session = conversation is null ? null : await SessionAsync(a.Name, conversation, ct);
        var message = new Message
        {
            MessageId = Guid.NewGuid().ToString("N"), Role = Role.User, Parts = [Part.FromText(text)],
            ContextId = session?.ContextId is { Length: > 0 } cid ? cid : null,
            TaskId = resumable ? session?.TaskId : null, // l'agente remoto aspettava questa risposta: continua il suo task
        };
        string? taskId = null;
        try
        {
            var result = card.Capabilities?.Streaming == true
                ? await StreamAsync(client, message, id => taskId = id, ct)
                : await SendAsync(client, message, id => taskId = id, ct);
            if (session is not null) await SaveSessionAsync(session, result.ContextId, resumable && result.State == TaskState.InputRequired ? result.TaskId : null);
            return Interpret(result);
        }
        catch (Exception) when (!ct.IsCancellationRequested && session?.TaskId is not null)
        {
            // Il task in attesa non si è potuto continuare (es. l'agente remoto l'ha dimenticato): la prossima richiesta ne apre uno nuovo.
            await SaveSessionAsync(session, session.ContextId, null);
            throw;
        }
        catch (Exception) when (ct.IsCancellationRequested && taskId is not null)
        {
            // Tempo massimo superato o spegnimento: si chiede all'agente remoto di fermarsi (al meglio: se non risponde, pazienza).
            try { using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(5)); await client.CancelTaskAsync(new CancelTaskRequest { Id = taskId }, cancel.Token); }
            catch (Exception cancelEx) { log.LogDebug(cancelEx, "Annullamento del task A2A {Task} di {Agent} non riuscito", taskId, a.Name); }
            throw;
        }
    }

    sealed record Outcome(TaskState? State, string Text, string Status, string? TaskId, string? ContextId);

    static A2AReply Interpret(Outcome r) => r.State switch
    {
        null or TaskState.Completed => new(r.Text.Length > 0 ? r.Text : r.Status, false),
        TaskState.InputRequired => new(r.Status.Length > 0 ? r.Status : r.Text, true),
        TaskState.AuthRequired => throw new InvalidOperationException(T("conn.needsAuth", r.Status)),
        var s => throw new InvalidOperationException(T("conn.taskState", r.TaskId, s) + (r.Status.Length > 0 ? ": " + r.Status : "")),
    };

    static bool Terminal(TaskState s) => s is TaskState.Completed or TaskState.Failed or TaskState.Canceled or TaskState.Rejected
        or TaskState.InputRequired or TaskState.AuthRequired;

    // Bloccante; se l'agente remoto torna subito con un task ancora in corso, se ne controlla lo stato (1 s, poi fino a 5 s).
    async Task<Outcome> SendAsync(IA2AClient client, Message message, Action<string> started, CancellationToken ct)
    {
        var response = await client.SendMessageAsync(new SendMessageRequest { Message = message }, ct);
        if (response.PayloadCase == SendMessageResponseCase.Message)
            return new(null, AgentConnections.TextOf(response.Message!.Parts), "", null, response.Message.ContextId);
        var task = response.Task!;
        started(task.Id);
        var wait = TimeSpan.FromSeconds(1);
        while (!Terminal(task.Status.State))
        {
            await Task.Delay(wait, clock, ct);
            wait = TimeSpan.FromTicks(Math.Min(MaxPoll.Ticks, wait.Ticks * 2));
            task = await client.GetTaskAsync(new GetTaskRequest { Id = task.Id }, ct);
        }
        return OutcomeOf(task);
    }

    // Streaming: si raccolgono i pezzi dei risultati (artifact, anche a pezzi) e l'ultimo stato.
    static async Task<Outcome> StreamAsync(IA2AClient client, Message message, Action<string> started, CancellationToken ct)
    {
        var artifacts = new Dictionary<string, System.Text.StringBuilder>();
        var order = new List<string>();
        TaskState? state = null;
        string status = "", direct = "";
        string? taskId = null, contextId = null;
        await foreach (var e in client.SendStreamingMessageAsync(new SendMessageRequest { Message = message }, ct))
        {
            switch (e.PayloadCase)
            {
                case StreamResponseCase.Message:
                    direct += AgentConnections.TextOf(e.Message!.Parts);
                    contextId ??= e.Message.ContextId;
                    break;
                case StreamResponseCase.Task:
                    var t = e.Task!;
                    if (taskId is null) started(t.Id);
                    (taskId, contextId, state) = (t.Id, t.ContextId, t.Status.State);
                    if (t.Status.Message is { } sm) status = AgentConnections.TextOf(sm.Parts);
                    foreach (var art in t.Artifacts ?? []) Collect(art, append: false);
                    break;
                case StreamResponseCase.StatusUpdate:
                    var u = e.StatusUpdate!;
                    if (taskId is null) started(u.TaskId);
                    (taskId, contextId, state) = (u.TaskId, u.ContextId, u.Status.State);
                    if (u.Status.Message is { } um) status = AgentConnections.TextOf(um.Parts);
                    break;
                case StreamResponseCase.ArtifactUpdate:
                    var au = e.ArtifactUpdate!;
                    (taskId, contextId) = (au.TaskId, au.ContextId);
                    Collect(au.Artifact, au.Append);
                    break;
            }
        }
        var text = string.Join("\n", order.Select(id => artifacts[id].ToString())) is { Length: > 0 } output ? output : direct;
        return new(state, text, status, taskId, contextId);

        void Collect(Artifact art, bool append)
        {
            var id = art.ArtifactId ?? "";
            if (!artifacts.TryGetValue(id, out var sb)) { artifacts[id] = sb = new(); order.Add(id); }
            else if (!append) sb.Clear();
            sb.Append(AgentConnections.TextOf(art.Parts));
        }
    }

    static Outcome OutcomeOf(AgentTask task) => new(task.Status.State,
        string.Join("\n", (task.Artifacts ?? []).Select(art => AgentConnections.TextOf(art.Parts))),
        task.Status.Message is { } m ? AgentConnections.TextOf(m.Parts) : "", task.Id, task.ContextId);

    async Task<A2ASessionEntity> SessionAsync(string agent, string key, CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        return await db.A2ASessions.AsNoTracking().FirstOrDefaultAsync(s => s.Agent == agent && s.Key == key, ct)
            ?? new A2ASessionEntity { Agent = agent, Key = key };
    }

    // Il contextId lo sceglie l'agente remoto alla prima risposta; si salva per le richieste dopo.
    // Un errore qui non deve far perdere la risposta già arrivata: la conversazione dopo ripartirà da capo.
    async Task SaveSessionAsync(A2ASessionEntity s, string? contextId, string? pendingTask)
    {
        try
        {
            await using var db = await dbf.CreateDbContextAsync();
            var now = clock.GetUtcNow();
            var cid = contextId ?? s.ContextId;
            var updated = await db.A2ASessions.Where(x => x.Agent == s.Agent && x.Key == s.Key)
                .ExecuteUpdateAsync(u => u.SetProperty(x => x.ContextId, cid).SetProperty(x => x.TaskId, pendingTask).SetProperty(x => x.UpdatedAt, now));
            if (updated > 0) return;
            db.A2ASessions.Add(new A2ASessionEntity { Agent = s.Agent, Key = s.Key, ContextId = cid, TaskId = pendingTask, UpdatedAt = now });
            await db.SaveChangesAsync();
        }
        catch (Exception ex) { log.LogWarning(ex, "Conversazione A2A con {Agent} non salvata", s.Agent); }
    }

    static string CacheKey(A2AAgentConfig a) => a.Name + "\n" + a.Url.TrimEnd('/');
}
