namespace AgentWeb.Shared.Pages;

// Quello che si sta scrivendo in un canale. Lo tiene Channels: il composer si smonta a ogni cambio di canale (e, nell'app,
// quando si passa a Task o Memoria) e qui ritrova testo e "come task".
public sealed class ComposerDraft
{
    public string Text { get; set; } = "";
    public bool AsTask { get; set; }
}
