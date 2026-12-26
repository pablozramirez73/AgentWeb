using AgentWeb.Shared.Workspace;

namespace AgentWeb.Shared.Pages;

// Thread a cui si risponde. Quoted è il messaggio mostrato sopra il composer: la radice o, se non è caricata, quello scelto.
public sealed record ReplyTarget(long RootId, MessageDto Quoted);

// Quello che si sta scrivendo in un canale.
public sealed class ComposerDraft
{
    public string Text { get; set; } = "";
    public bool AsTask { get; set; }
    public ReplyTarget? ReplyTo { get; set; }

    // Svuota la bozza per l'invio, che non è istantaneo: ciò che si scrive nel frattempo è già il messaggio dopo.
    // keepAsTask: un'immagine non può diventare un task, la scelta resta per il prossimo messaggio.
    public ComposerDraft Take(bool keepAsTask = false)
    {
        var sent = new ComposerDraft { Text = Text.Trim(), AsTask = !keepAsTask && AsTask && ReplyTo is null, ReplyTo = ReplyTo };
        Text = "";
        AsTask &= keepAsTask || ReplyTo is not null; // in un thread la scelta non vale e non si vede: resta com'era
        ReplyTo = null;
        return sent;
    }

    // Invio fallito: torna tutto al suo posto, prima di ciò che si è scritto nel frattempo.
    public void Restore(ComposerDraft sent)
    {
        Text = Text.Length == 0 ? sent.Text : sent.Text.Length == 0 ? Text : sent.Text + "\n" + Text;
        AsTask |= sent.AsTask;
        ReplyTo ??= sent.ReplyTo;
    }
}

// Bozze per utente e canale, finché l'app è aperta. Fuori dai componenti perché si smontano: il composer quando si cambia canale
// o scheda, sul sito anche tutta la pagina Channels. L'utente è nella chiave: nell'app si può uscire ed entrare con un altro.
public sealed class ComposerDrafts
{
    readonly Dictionary<(string User, int ChannelId), ComposerDraft> drafts = [];

    public ComposerDraft For(string user, int channelId) =>
        drafts.TryGetValue((user, channelId), out var d) ? d : drafts[(user, channelId)] = new();
}
