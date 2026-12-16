using AgentWeb.Shared.Agents;
using Microsoft.Agents.AI;

using static AgentWeb.Shared.Lang;

namespace AgentWeb.Web;

// Memoria come AIContextProvider di Microsoft Agent Framework: prima di ogni esecuzione aggiunge alle istruzioni
// dell'agente fino a 3 ricordi pertinenti (dell'agente e del canale). La memoria aiuta anche i modelli che usano poco
// gli strumenti. Solo ricordi abbastanza vicini alla richiesta (distanza coseno < 0,55) e solo se la scheda consente la memoria.
// Un'istanza per esecuzione: la richiesta da cercare è il Focus della chiamata (menzione o task), non l'ultimo messaggio.
public sealed class MemoryContextProvider(MemoryStore memory, LocalAgentConfig agent, AgentCall? call) : AIContextProvider
{
    const int MaxHits = 3;
    const double MaxDistance = 0.55;
    const int MaxChars = 600;

    protected override async ValueTask<AIContext> ProvideAIContextAsync(InvokingContext context, CancellationToken cancellationToken = default) =>
        new() { Instructions = await RecallAsync(memory, agent, call, cancellationToken) };

    // Il blocco da aggiungere alle istruzioni, o null se non c'è nulla da ricordare.
    // Pubblico perché gli agenti daemon non passano da ChatClientAgent ma ricevono lo stesso testo nel prompt.
    public static async Task<string?> RecallAsync(MemoryStore memory, LocalAgentConfig agent, AgentCall? call, CancellationToken ct)
    {
        if (call?.Focus is not { Length: > 0 } focus || !agent.Can(AgentTools.Memory)) return null;
        var hits = (await memory.SearchAsync(agent.Name, call.ChannelId, focus, MaxHits, ct)).Where(h => h.Distance < MaxDistance).ToList();
        return hits.Count == 0 ? null :
            "\n" + T("agent.recall") + "\n" +
            string.Join("\n", hits.Select(h => $"- {(h.Kind == "document" ? $"[{h.Title}] " : "")}{(h.Content.Length > MaxChars ? h.Content[..MaxChars] + "…" : h.Content)}"));
    }
}
