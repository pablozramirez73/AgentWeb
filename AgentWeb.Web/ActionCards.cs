using AgentWeb.Shared.Workspace;
using Microsoft.EntityFrameworkCore;
using static AgentWeb.Shared.Lang;

namespace AgentWeb.Web;

// Regole delle action card, senza I/O: validano la domanda dell'agente e la risposta della persona.
public static class CardRules
{
    public const int MaxQuestion = 500, MaxOption = 100, MinOptions = 2, MaxOptions = 8, MaxOther = 1000, MaxHours = 720, DefaultHours = 72;

    // Opzioni ripulite (spazi, vuote, doppioni senza distinzione di maiuscole). Una card Text non ha opzioni.
    public static (string Question, List<string> Options) ValidateNew(string? question, IEnumerable<string>? options, CardKind kind)
    {
        question = question?.Trim() ?? "";
        if (question.Length == 0) throw new ArgumentException(T("card.err.question"));
        if (question.Length > MaxQuestion) throw new ArgumentException(T("card.err.questionLong", MaxQuestion));
        if (kind == CardKind.Text) return (question, []);
        var list = (options ?? []).Select(o => o?.Trim() ?? "").Where(o => o.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (list.Count is < MinOptions or > MaxOptions) throw new ArgumentException(T("card.err.options", MinOptions, MaxOptions));
        if (list.FirstOrDefault(o => o.Length > MaxOption) is { } longOne) throw new ArgumentException(T("card.err.optionLong", longOne[..20], MaxOption));
        return (question, list);
    }

    // Selected deve usare il testo esatto delle opzioni; Other è il testo libero ("Altro" o la risposta di una card Text).
    public static (List<string> Selected, string? Other) ValidateAnswer(CardKind kind, IReadOnlyList<string> options, bool allowOther, CardAnswerRequest answer)
    {
        var selected = (answer.Selected ?? []).Select(s => s?.Trim() ?? "").Where(s => s.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        var other = string.IsNullOrWhiteSpace(answer.Other) ? null : answer.Other.Trim();
        if (other is { Length: > MaxOther }) throw new ArgumentException(T("card.err.answerLong", MaxOther));
        if (selected.FirstOrDefault(s => !options.Contains(s, StringComparer.Ordinal)) is { } unknown)
            throw new ArgumentException(T("card.err.notAnOption", unknown));

        switch (kind)
        {
            case CardKind.Text:
                if (selected.Count > 0 || other is null) throw new ArgumentException(T("card.err.writeAnswer"));
                break;
            case CardKind.Single:
                if (other is not null && !allowOther) throw new ArgumentException(T("card.err.pickOption"));
                if (selected.Count + (other is null ? 0 : 1) != 1) throw new ArgumentException(T("card.err.onlyOne"));
                break;
            default:
                if (other is not null && !allowOther) throw new ArgumentException(T("card.err.pickAmong"));
                if (selected.Count == 0 && other is null) throw new ArgumentException(T("card.err.atLeastOne"));
                break;
        }
        return (selected, other);
    }

    // Il testo del messaggio di risposta nel thread: lo leggono le persone e, nel contesto, l'agente.
    public static string Describe(string question, IReadOnlyList<string> selected, string? other)
    {
        var parts = selected.Concat(other is null ? [] : [other]);
        return T("card.answerText", question.Length <= 80 ? question : question[..80] + "…", string.Join("; ", parts));
    }

    public static CardStatus StatusOf(ActionCardEntity c, DateTimeOffset now) =>
        c.AnsweredBy is not null ? CardStatus.Answered : c.ExpiresAt is { } e && e <= now ? CardStatus.Expired : CardStatus.Open;
}

// Action card nel workspace: le crea un agente (strumento ask_question), le risponde una persona.
// Rispondere a una card di un task gli restituisce il task (come una risposta nel thread); fuori dai task l'agente risponde nel thread.
public sealed partial class WorkspaceStore
{
    const int MaxCardsListed = 200;

    // Autorità interna: chiamato dallo strumento dell'agente, sempre nel canale in cui lavora.
    // Nei task la domanda è per chi l'ha chiesto, che deve essere una persona (un agente non compila schede).
    public async Task<ActionCardDto> CreateCardAsync(int channelId, string agent, string question, CardKind kind, IEnumerable<string>? options,
        bool allowOther, int hours, int? taskId, long? threadId, string? approvalState = null, string? audience = null, long? requestId = null)
    {
        var (q, opts) = CardRules.ValidateNew(question, options, kind);
        if (taskId is { } id)
        {
            await using var db = await dbf.CreateDbContextAsync();
            var task = await db.Tasks.AsNoTracking().FirstOrDefaultAsync(t => t.Id == id && t.ChannelId == channelId)
                ?? throw new KeyNotFoundException(T("card.err.taskNotFound", id));
            if (settings.Get().EnabledAgentNames().Contains(task.CreatedBy, StringComparer.OrdinalIgnoreCase))
                throw new ArgumentException(T("card.err.agentRequester", id, task.CreatedBy));
            audience = task.CreatedBy;
        }

        // shortcut: messaggio e card in due scritture (PostAsync serializza per canale con il suo contesto). Se la seconda fallisce
        // resta il messaggio con il testo della domanda, che si può comunque rispondere nel thread.
        var message = await PostAsync(channelId, agent, AuthorKind.Agent, q, NoMentions, parentId: threadId);
        var now = DateTimeOffset.UtcNow;
        var card = new ActionCardEntity
        {
            ChannelId = channelId, MessageId = message.Id, TaskId = taskId, Author = agent, Question = q, Kind = kind, Options = opts,
            AllowOther = kind != CardKind.Text && allowOther, Audience = audience, CreatedAt = now,
            ExpiresAt = now.AddHours(Math.Clamp(hours, 1, CardRules.MaxHours)), ApprovalState = approvalState, RequestId = requestId,
        };
        await using (var db = await dbf.CreateDbContextAsync())
        {
            db.ActionCards.Add(card);
            await db.SaveChangesAsync();
        }
        var dto = ToDto(card, now);
        bus.Publish(new("card", channelId, Card: dto));
        return dto;
    }

    public async Task<List<ActionCardDto>> GetCardsAsync(int channelId, string user)
    {
        await using var db = await dbf.CreateDbContextAsync();
        await channelCache.EnsureAccessAsync(channelId, user);
        var now = DateTimeOffset.UtcNow;
        var list = await db.ActionCards.AsNoTracking().Where(c => c.ChannelId == channelId).OrderByDescending(c => c.Id).Take(MaxCardsListed).ToListAsync();
        return list.AsEnumerable().Reverse().Select(c => ToDto(c, now)).ToList();
    }

    public async Task<ActionCardDto> AnswerCardAsync(long cardId, string user, CardAnswerRequest answer)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var card = await db.ActionCards.AsNoTracking().FirstOrDefaultAsync(c => c.Id == cardId);
        // Card di un canale che non vedi: per te non esiste (stessa regola dei canali privati).
        if (card is null || !await channelCache.CanAccessAsync(card.ChannelId, user)) throw new KeyNotFoundException(T("card.err.notFound", cardId));
        if (card.Audience is { } who && who != user) throw new UnauthorizedAccessException(T("card.err.notForYou", who));
        var now = DateTimeOffset.UtcNow;
        EnsureOpen(card, now);
        // Segreto: arriva già cifrato dal browser; qui si controlla solo la forma. Opzioni e testo libero non esistono.
        List<string> selected = [];
        string? other = null, sealedValue = null;
        if (card.Kind == CardKind.Secret) { SecretRules.CheckJwe(answer.Sealed); sealedValue = answer.Sealed; }
        else (selected, other) = CardRules.ValidateAnswer(card.Kind, card.Options, card.AllowOther, answer);

        // Condizionato a "ancora aperta": due risposte insieme (due persone, doppio clic) -> ne passa una sola.
        var changed = await db.ActionCards.Where(c => c.Id == cardId && c.AnsweredBy == null && (c.ExpiresAt == null || c.ExpiresAt > now))
            .ExecuteUpdateAsync(u => u.SetProperty(c => c.AnsweredBy, user).SetProperty(c => c.AnsweredAt, now)
                .SetProperty(c => c.Selected, selected).SetProperty(c => c.Other, other).SetProperty(c => c.Sealed, sealedValue));
        if (changed == 0) EnsureOpen(await db.ActionCards.AsNoTracking().SingleAsync(c => c.Id == cardId), now);

        card.AnsweredBy = user; card.AnsweredAt = now; card.Selected = selected; card.Other = other;
        var dto = ToDto(card, now);
        bus.Publish(new("card", card.ChannelId, Card: dto));

        // La risposta resta anche come messaggio nel thread della domanda: storico leggibile e contesto per l'agente.
        // NoMentions: chi deve ripartire lo decide la card, non le @menzioni del testo.
        var root = await db.Messages.Where(m => m.Id == card.MessageId).Select(m => (long?)(m.ParentId ?? m.Id)).FirstOrDefaultAsync() ?? card.MessageId;
        var text = card.Kind == CardKind.Secret ? T("secret.sent", card.SecretName, card.Machine) : CardRules.Describe(card.Question, selected, other);
        var reply = await PostAsync(card.ChannelId, user, AuthorKind.User, text, NoMentions, parentId: root);

        var inChannel = await ChannelAgentNamesAsync(card.ChannelId);
        if (card.TaskId is { } taskId)
        {
            if (await db.Tasks.AsNoTracking().FirstOrDefaultAsync(t => t.Id == taskId) is { } task)
                await TryResumeTaskAsync(task, inChannel, root, card.ApprovalState is null ? null : card.Id);
        }
        else if (inChannel.FirstOrDefault(a => a.Equals(card.Author, StringComparison.OrdinalIgnoreCase)) is { } agent)
            queue.Enqueue(new(card.ChannelId, agent, null, 1, root, reply.Id, OriginId: card.RequestId));
        return dto;
    }

    // Per il worker: la domanda aperta fatta nel task durante questa esecuzione (since): il task allora aspetta la risposta.
    // Una card rimasta aperta da un giro precedente (si è risposto a testo nel thread) non ferma di nuovo il task.
    public async Task<ActionCardDto?> OpenCardForTaskAsync(int taskId, DateTimeOffset since)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var now = DateTimeOffset.UtcNow;
        var card = await db.ActionCards.AsNoTracking().Where(c => c.TaskId == taskId && c.CreatedAt >= since && c.AnsweredBy == null && (c.ExpiresAt == null || c.ExpiresAt > now))
            .OrderByDescending(c => c.Id).FirstOrDefaultAsync();
        return card is null ? null : ToDto(card, now);
    }

    // Per il worker: una card aperta durante questa esecuzione (since) ha già la risposta, e non è tra quelle già usate (used).
    public async Task<bool> HasAnsweredCardForTaskAsync(int taskId, DateTimeOffset since, IReadOnlyCollection<long> used)
    {
        await using var db = await dbf.CreateDbContextAsync();
        return await db.ActionCards.AnyAsync(c => c.TaskId == taskId && c.CreatedAt >= since && c.AnsweredBy != null && !used.Contains(c.Id));
    }

    // Per il worker: la risposta a una card di approvazione del task, consumata una volta sola (lo stato si svuota nella
    // stessa scrittura condizionata, così due esecuzioni non riprendono la stessa sessione). Approvato = scelta la prima opzione.
    public async Task<(string State, bool Approved, string By)?> TakeApprovalAsync(int taskId)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var card = await db.ActionCards.AsNoTracking().Where(c => c.TaskId == taskId && c.AnsweredBy != null && c.ApprovalState != null)
            .OrderByDescending(c => c.Id).FirstOrDefaultAsync();
        return card is null ? null : await ConsumeApprovalAsync(db, card);
    }

    // Per il workflow del task: la card di approvazione appena creata, anche se ha già ricevuto risposta.
    // Lo stato resta sulla card finché la decisione non viene consumata (TakeCardApprovalAsync lo svuota).
    public async Task<ApprovalCard?> PendingApprovalForTaskAsync(int taskId, DateTimeOffset since)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var now = DateTimeOffset.UtcNow;
        var card = await db.ActionCards.AsNoTracking()
            .Where(c => c.TaskId == taskId && c.ApprovalState != null && c.CreatedAt >= since
                && (c.AnsweredBy != null || c.ExpiresAt == null || c.ExpiresAt > now))
            .OrderByDescending(c => c.Id).Select(c => new { c.Id, c.ApprovalState }).FirstOrDefaultAsync();
        return card is null ? null : new(card.Id, card.ApprovalState!);
    }

    // Dopo il passaggio al richiedente, ricontrolla la risposta: può essere arrivata mentre il task era ancora in corso.
    public async Task<bool> HandOffApprovalAsync(int taskId, long cardId)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var card = await db.ActionCards.AsNoTracking().FirstAsync(c => c.Id == cardId && c.TaskId == taskId);
        if (!await HandToRequesterAsync(taskId, card.Question)) return false;
        if (await db.ActionCards.AsNoTracking().AnyAsync(c => c.Id == cardId && c.AnsweredBy != null)
            && await db.Tasks.AsNoTracking().FirstOrDefaultAsync(t => t.Id == taskId) is { } task)
            await TryResumeTaskAsync(task, await ChannelAgentNamesAsync(card.ChannelId), task.MessageId, cardId);
        return true;
    }

    // Per il workflow del task: la risposta alla card cardId (null = nessuna risposta ancora). Ripetibile: la catena da
    // riprendere è nel checkpoint del workflow, quindi la decisione si rilegge dalla card anche dopo un riavvio. Lo stato
    // sulla card si svuota comunque, così TakeApprovalAsync (task senza workflow) non riprende due volte la stessa sessione.
    public async Task<ApprovalAnswer?> TakeCardApprovalAsync(int taskId, long cardId)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var card = await db.ActionCards.AsNoTracking().FirstOrDefaultAsync(c => c.Id == cardId && c.TaskId == taskId && c.AnsweredBy != null);
        if (card is null) return null;
        if (card.ApprovalState is not null)
            await db.ActionCards.Where(c => c.Id == cardId).ExecuteUpdateAsync(u => u.SetProperty(c => c.ApprovalState, (string?)null));
        return new(IsApproved(card), card.AnsweredBy!);
    }

    // Per il worker: la risposta a una card di approvazione chiesta in chat (fuori dai task) da agent nel thread threadRoot,
    // consumata una volta sola come TakeApprovalAsync. AnswerCardAsync rimette l'agente in coda proprio con quel thread.
    public async Task<(string State, bool Approved, string By)?> TakeChatApprovalAsync(int channelId, string agent, long threadRoot)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var name = agent.ToLower();
        var card = await db.ActionCards.AsNoTracking()
            .Where(c => c.ChannelId == channelId && c.TaskId == null && c.AnsweredBy != null && c.ApprovalState != null && c.Author.ToLower() == name)
            .Where(c => db.Messages.Any(m => m.Id == c.MessageId && (m.ParentId == threadRoot || m.Id == threadRoot)))
            .OrderByDescending(c => c.Id).FirstOrDefaultAsync();
        return card is null ? null : await ConsumeApprovalAsync(db, card);
    }

    // Per il worker: l'agente ha appena chiesto in chat un'approvazione ancora aperta (dopo since).
    public async Task<bool> AwaitsChatApprovalAsync(int channelId, string agent, DateTimeOffset since)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var name = agent.ToLower();
        return await db.ActionCards.AnyAsync(c => c.ChannelId == channelId && c.TaskId == null && c.ApprovalState != null && c.AnsweredBy == null
            && c.CreatedAt >= since && c.Author.ToLower() == name);
    }

    static async Task<(string State, bool Approved, string By)?> ConsumeApprovalAsync(AppDb db, ActionCardEntity card)
    {
        if (await db.ActionCards.Where(c => c.Id == card.Id && c.ApprovalState != null)
                .ExecuteUpdateAsync(u => u.SetProperty(c => c.ApprovalState, (string?)null)) == 0) return null;
        return (card.ApprovalState!, IsApproved(card), card.AnsweredBy!);
    }

    // Approvato = scelta la prima opzione (Approva).
    static bool IsApproved(ActionCardEntity card) => card.Selected is [var choice] && card.Options is [var approve, ..] && choice == approve;

    // Per il prompt del task: domande già fatte e risposte ricevute (anche per i task senza thread).
    public async Task<string> CardAnswersForTaskAsync(int taskId)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var answered = await db.ActionCards.AsNoTracking().Where(c => c.TaskId == taskId && c.AnsweredBy != null).OrderBy(c => c.Id).ToListAsync();
        return string.Join("\n", answered.Select(c => c.Kind == CardKind.Secret
            ? $"- «{c.Question}» → {T("secret.inEnv", c.SecretName)} (da {c.AnsweredBy})" // il valore non c'è: è nel runtime come variabile d'ambiente
            : $"- «{c.Question}» → {string.Join("; ", (c.Selected ?? []).Concat(c.Other is null ? [] : [c.Other]))} (da {c.AnsweredBy})"));
    }

    static void EnsureOpen(ActionCardEntity card, DateTimeOffset now)
    {
        switch (CardRules.StatusOf(card, now))
        {
            case CardStatus.Answered: throw new ArgumentException(T("card.err.answered", card.AnsweredBy));
            case CardStatus.Expired: throw new ArgumentException(T("card.err.expired"));
        }
    }

    static ActionCardDto ToDto(ActionCardEntity c, DateTimeOffset now) => new(c.Id, c.ChannelId, c.MessageId, c.TaskId, c.Author, c.Question, c.Kind,
        c.Options, c.AllowOther, c.Audience, c.CreatedAt, c.ExpiresAt, CardRules.StatusOf(c, now), c.AnsweredBy, c.AnsweredAt, c.Selected, c.Other,
        c.SecretName, c.Machine, c.KeyX, c.KeyY); // mai Sealed: il testo cifrato va solo al daemon
}
