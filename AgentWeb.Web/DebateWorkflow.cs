using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Workflows;
using Microsoft.Extensions.AI;
using AgentWeb.Shared.Workspace;

using static AgentWeb.Shared.Lang;

namespace AgentWeb.Web;

// Un partecipante al dibattito: agente locale (Llm) oppure agente remoto (Ask, es. A2A). Esattamente uno dei due.
public sealed record DebateParticipant(string Name, string? Prompt, IChatClient? Llm, Func<string, CancellationToken, Task<string>>? Ask = null);

// Il dibattito come group chat dei Workflow di Microsoft Agent Framework: ogni partecipante è un AIAgent,
// il RoundRobinGroupChatManager dà la parola a turno e chiude dopo rounds × partecipanti interventi.
// Con un solo partecipante l'intervento è uno: il GroupChatHost chiude se tocca di nuovo a chi ha appena parlato.
// Il GroupChatHost di MAF tiene la conversazione e la inoltra a tutti; ogni agente la vede nella sua sessione.
public static class DebateWorkflow
{
    // Indice del partecipante (int) nelle AdditionalProperties di ogni update: lo usa DebateStateTracker.
    public const string ParticipantKey = "agentweb.debate.participant";

    public static Workflow Build(IReadOnlyList<DebateParticipant> participants, int rounds)
    {
        if (participants.Count == 0) throw new ArgumentException("Il dibattito richiede almeno un partecipante.", nameof(participants));
        // Ogni partecipante dentro OpenTelemetryAgent di MAF: un intervento è uno span "invoke_agent <nome>(pN)" (convenzioni
        // GenAI) sotto agui.run, con sotto lo span "chat <modello>" di LlmClients. Contenuti esclusi (EnableSensitiveData spento).
        var agents = participants.Select((p, i) => new DebateParticipantAgent($"p{i}", p).AsBuilder()
            .UseOpenTelemetry(sourceName: AgentActivity.Name).Build()).ToList();
        return AgentWorkflowBuilder
            .CreateGroupChatBuilderWith(a => new RoundRobinGroupChatManager(a) { MaximumIterationCount = Math.Max(1, rounds) * a.Count })
            .AddParticipants(agents)
            .WithName("debate")
            .Build();
    }

    // Il grafo del group chat per la pagina Orchestrazioni, letto dal workflow vero (WorkflowGraph): l'host di MAF che dà la
    // parola e un nodo per partecipante, con il nome dell'agente come Label. Gli esecutori dei partecipanti hanno id
    // "{nome}_{id}" (GetDescriptiveId di MAF): il partecipante si riconosce dall'agente della binding (id "p{indice}").
    public static WorkflowGraphDto Graph(IReadOnlyList<string> names)
    {
        var workflow = Build([.. names.Select(n => new DebateParticipant(n, null, null, (_, _) => throw new NotSupportedException()))], 1);
        var agents = workflow.ReflectExecutors()
            .Where(b => b.Value is AIAgentBinding)
            .ToDictionary(b => b.Key, b => ParticipantIndex(((AIAgentBinding)b.Value).Agent.Id, names.Count));
        var graph = WorkflowGraph.From(workflow);
        return graph with
        {
            Nodes = [.. graph.Nodes.Select(n => agents.GetValueOrDefault(n.Id) is { } i ? n with { Label = names[i] } : n)],
        };
    }

    // Esegue il workflow e restituisce gli interventi in streaming: ogni intervento ha MessageId e AuthorName propri
    // e si chiude con FinishReason.Stop (UIAgent, preview, altrimenti unisce testi consecutivi).
    public static async IAsyncEnumerable<ChatResponseUpdate> RunAsync(IReadOnlyList<DebateParticipant> participants,
        IEnumerable<ChatMessage> messages, int rounds, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (participants.Count == 0) yield break;

        // L'autore resta nel messaggio: i partecipanti costruiscono la trascrizione "[autore]: testo" anche per l'input.
        List<ChatMessage> input = [.. messages.Select(m =>
        {
            var c = m.Clone();
            c.AuthorName ??= T(m.Role == ChatRole.User ? "field.user" : "field.agent");
            return c;
        })];

        await using var run = await InProcessExecution.RunStreamingAsync(Build(participants, rounds), input, cancellationToken: cancellationToken);
        await run.TrySendMessageAsync(new TurnToken(emitEvents: true));
        await foreach (var evt in run.WatchStreamAsync(cancellationToken))
        {
            switch (evt)
            {
                case AgentResponseUpdateEvent e:
                    // Una copia, con proprietà sue: l'update è lo stesso oggetto che l'host di MAF sta ancora raccogliendo per comporre
                    // la risposta del partecipante. Scriverci dentro mentre lo legge interrompe il dibattito ("Collection was modified").
                    var update = e.Update.AsChatResponseUpdate().Clone();
                    if (ParticipantIndex(e.Update.AgentId ?? e.ExecutorId, participants.Count) is { } index)
                        update.AdditionalProperties = new(update.AdditionalProperties ?? []) { [ParticipantKey] = index };
                    yield return update;
                    break;
                case ExecutorFailedEvent { Data: { } ex }:
                    ExceptionDispatchInfo.Throw(ex);
                    break;
                case ExecutorFailedEvent f:
                    throw new InvalidOperationException($"Partecipante {f.ExecutorId} fallito.");
                case WorkflowErrorEvent { Exception: { } ex }:
                    ExceptionDispatchInfo.Throw(ex);
                    break;
            }
        }
        // WatchStreamAsync termina senza eccezione quando il token viene annullato.
        cancellationToken.ThrowIfCancellationRequested();
    }

    // Gli agenti hanno id "p{indice}" (Build); l'executor del group chat può aggiungere un suffisso ("p0_..."): si legge il prefisso.
    static int? ParticipantIndex(string? id, int count)
    {
        if (id is not { Length: > 1 } || id[0] != 'p') return null;
        var end = 1;
        while (end < id.Length && char.IsAsciiDigit(id[end])) end++;
        return end > 1 && int.TryParse(id.AsSpan(1, end - 1), out var i) && i < count ? i : null;
    }
}

// Sessione di un partecipante: la conversazione vista finora (input, interventi altrui e i propri).
public sealed class DebateSession : AgentSession
{
    public List<ChatMessage> History { get; init; } = [];
}

// Adatta un partecipante ad AIAgent. A ogni turno riceve i messaggi nuovi (gli altri agenti arrivano come "user"
// con AuthorName, grazie a ReassignOtherAgentsAsUsers del group chat) e risponde al prompt del dibattito.
public sealed class DebateParticipantAgent(string id, DebateParticipant participant) : AIAgent
{
    protected override string? IdCore => id;
    public override string? Name => participant.Name;

    protected override ValueTask<AgentSession> CreateSessionCoreAsync(CancellationToken cancellationToken = default) => new(new DebateSession());

    protected override ValueTask<JsonElement> SerializeSessionCoreAsync(AgentSession session, JsonSerializerOptions? jsonSerializerOptions = null, CancellationToken cancellationToken = default) =>
        new(JsonSerializer.SerializeToElement(((DebateSession)session).History, jsonSerializerOptions ?? AIJsonUtilities.DefaultOptions));

    protected override ValueTask<AgentSession> DeserializeSessionCoreAsync(JsonElement serializedState, JsonSerializerOptions? jsonSerializerOptions = null, CancellationToken cancellationToken = default) =>
        new(new DebateSession { History = serializedState.Deserialize<List<ChatMessage>>(jsonSerializerOptions ?? AIJsonUtilities.DefaultOptions) ?? [] });

    protected override async Task<AgentResponse> RunCoreAsync(IEnumerable<ChatMessage> messages, AgentSession? session = null,
        AgentRunOptions? options = null, CancellationToken cancellationToken = default) =>
        (await RunCoreStreamingAsync(messages, session, options, cancellationToken).ToListAsync(cancellationToken)).ToAgentResponse();

    protected override async IAsyncEnumerable<AgentResponseUpdate> RunCoreStreamingAsync(IEnumerable<ChatMessage> messages, AgentSession? session = null,
        AgentRunOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var history = (session as DebateSession ?? new DebateSession()).History;
        history.AddRange(messages);

        var transcript = new StringBuilder();
        foreach (var m in history)
            transcript.AppendLine($"[{m.AuthorName ?? T(m.Role == ChatRole.User ? "field.user" : "field.agent")}]: {m.Text}");
        var request = T("debate.prompt", transcript, participant.Name);
        var messageId = Guid.NewGuid().ToString("N");
        var reply = new StringBuilder();

        if (participant.Llm is { } llm)
        {
            List<ChatMessage> turn = [new(ChatRole.System, participant.Prompt), new(ChatRole.User, request)];
            await foreach (var update in llm.GetStreamingResponseAsync(turn, null, cancellationToken))
            {
                // Il ragionamento separato dal provider (Ollama "thinking", Anthropic thinking) diventerebbe un evento
                // AG-UI REASONING_* e la pagina del dibattito lo mostrerebbe: non esce dal server.
                for (var c = update.Contents.Count - 1; c >= 0; c--)
                    if (update.Contents[c] is TextReasoningContent) update.Contents.RemoveAt(c);
                reply.Append(update.Text);
                update.AuthorName = participant.Name;
                update.Role ??= ChatRole.Assistant;
                if (update.Role == ChatRole.Assistant) update.MessageId = messageId;
                yield return new AgentResponseUpdate(update) { AgentId = Id };
            }
        }
        else if (participant.Ask is { } ask)
        {
            string text;
            try { text = await ask(request, cancellationToken); }
            catch (Exception ex) when (ex is not OperationCanceledException) { text = T("debate.a2aError", ex.Message); }
            reply.Append(text);
            yield return new AgentResponseUpdate(ChatRole.Assistant, text) { AuthorName = participant.Name, MessageId = messageId, AgentId = Id };
        }

        // Chiude il blocco dell'intervento nella pagina, come prima del workflow.
        yield return new AgentResponseUpdate { Role = ChatRole.Assistant, AuthorName = participant.Name, MessageId = messageId, FinishReason = ChatFinishReason.Stop, AgentId = Id };
        history.Add(new ChatMessage(ChatRole.Assistant, reply.ToString()) { AuthorName = participant.Name, MessageId = messageId });
    }
}
