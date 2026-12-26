namespace AgentWeb.Shared.Pages;

// Risposte alle card non ancora inviate. Le tiene la pagina: la lista messaggi si smonta con la ricerca o cambiando scheda nell'app.
public sealed class CardInputs
{
    public Dictionary<long, HashSet<string>> Picks { get; } = []; // card -> opzioni scelte
    public Dictionary<long, string> Other { get; } = [];          // card -> testo libero
    public Dictionary<long, string> Secrets { get; } = [];
    public HashSet<long> Sending { get; } = [];

    public int Version { get; private set; } // cambia a ogni modifica: dice alla lista quando ridisegnarsi

    public void Touch() => Version++;

    public void Clear()
    {
        Picks.Clear();
        Other.Clear();
        Secrets.Clear();
        Touch();
    }
}
