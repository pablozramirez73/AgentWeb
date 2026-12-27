using AgentWeb.Shared.Agents;
using Microsoft.Agents.AI;

using static AgentWeb.Shared.Lang;

namespace AgentWeb.Web;

// Memoria come AIContextProvider di Microsoft Agent Framework: prima di ogni esecuzione aggiunge alle istruzioni
// dell'agente fino a 3 ricordi pertinenti (dell'agente e del canale). La memoria aiuta anche i modelli che usano poco
// gli strumenti. Solo ricordi abbastanza vicini alla richiesta (distanza coseno < 0,55) e solo se la scheda consente la memoria.
// Con lo stesso permesso e la stessa soglia aggiunge fino a 2 sue risposte votate con 👍 o 👎 nel canale (AgentVotes).
// Un'istanza per esecuzione: la richiesta da cercare è il Topic della chiamata (menzione, task o domanda ricevuta), non l'ultimo messaggio.
public sealed class MemoryContextProvider(MemoryStore memory, AgentVotes votes, LocalAgentConfig agent, AgentCall? call) : AIContextProvider
{
    const int MaxHits = 3, MaxVoted = 2;
    const double MaxDistance = 0.55;
    const int MaxChars = 600;

    protected override async ValueTask<AIContext> ProvideAIContextAsync(InvokingContext context, CancellationToken cancellationToken = default) =>
        new() { Instructions = await RecallAsync(memory, votes, agent, call, cancellationToken) };

    // Il blocco da aggiungere alle istruzioni, o null se non c'è nulla da ricordare.
    // Pubblico perché gli agenti daemon non passano da ChatClientAgent ma ricevono lo stesso testo nel prompt.
    public static async Task<string?> RecallAsync(MemoryStore memory, AgentVotes votes, LocalAgentConfig agent, AgentCall? call, CancellationToken ct)
    {
        if (call?.Topic is not { Length: > 0 } topic || !agent.Can(AgentTools.Memory)) return null;
        if (await memory.TryEmbedAsync(topic, ct) is not { } query) return null;
        var hits = (await memory.SearchAsync(agent.Name, call.ChannelId, query, MaxHits, ct)).Where(h => h.Distance < MaxDistance).ToList();
        var voted = (await votes.SearchAsync(agent.Name, call.ChannelId, query, MaxVoted, ct)).Where(v => v.Distance < MaxDistance).ToList();
        var text = "";
        if (hits.Count > 0)
            text += "\n" + T("agent.recall") + "\n" + string.Join("\n", hits.Select(h => $"- {(h.Kind == "document" ? $"[{h.Title}] " : "")}{Short(h.Content)}"));
        if (voted.Count > 0)
            text += "\n" + T("agent.votes") + "\n" + string.Join("\n", voted.Select(v => "- " + T(v.Liked ? "agent.votes.liked" : "agent.votes.disliked", Short(v.Request), Short(v.Reply))));
        return text.Length == 0 ? null : text;
    }

    static string Short(string s) => s.Length > MaxChars ? s[..MaxChars] + "…" : s;
}
