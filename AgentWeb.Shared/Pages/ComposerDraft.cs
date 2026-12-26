namespace AgentWeb.Shared.Pages;

// Quello che si sta scrivendo in un canale.
public sealed class ComposerDraft
{
    public string Text { get; set; } = "";
    public bool AsTask { get; set; }
}

// Bozze per utente e canale, finché l'app è aperta. Fuori dai componenti perché si smontano: il composer quando si cambia canale
// o scheda, sul sito anche tutta la pagina Channels. L'utente è nella chiave: nell'app si può uscire ed entrare con un altro.
public sealed class ComposerDrafts
{
    readonly Dictionary<(string User, int ChannelId), ComposerDraft> drafts = [];

    public ComposerDraft For(string user, int channelId) =>
        drafts.TryGetValue((user, channelId), out var d) ? d : drafts[(user, channelId)] = new();
}
