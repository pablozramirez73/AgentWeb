namespace AgentWeb.Shared.Services;

// Guscio nativo dell'app MAUI: AppRoot lo passa alle pagine come valore a cascata. Sul sito non c'è (parametro null),
// quindi le pagine condivise disegnano la versione web. Su iPhone/iPad le pagine usano il layout "nativo iOS":
// elenco dei canali a tutto schermo, conversazione a schermo intero con barra in alto e compositore in basso, tab bar.
public sealed record NativeShell(string Platform)
{
    // DeviceInfo.Platform: "iOS" su iPhone (e iPad); "iPadOS" per sicurezza se una versione futura lo distingue.
    public bool IsIos => Platform.Equals("iOS", StringComparison.OrdinalIgnoreCase) || Platform.Equals("iPadOS", StringComparison.OrdinalIgnoreCase);
}
