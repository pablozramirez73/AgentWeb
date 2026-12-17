using System.Text;
using AgentWeb.Shared.Workspace;

namespace AgentWeb.Web;

// La risposta di un agente mentre la scrive: pezzi di testo (delta) verso chi guarda il canale, come eventi "stream".
// È solo un'anteprima: il messaggio vero resta quello salvato a fine lavoro (stesso testo, con il filtro completo),
// che prende il posto dell'anteprima. Chi entra a metà o perde un delta (Offset diverso dalla sua lunghezza) aspetta quel messaggio.
//
// Cosa non esce:
// - il ragionamento: i blocchi <think>… li toglie già ReasoningFilterChatClient sotto l'agente, TextReasoningContent non è testo;
//   resta "…</think>" senza apertura, che in streaming si riconosce solo alla chiusura: allora l'anteprima riparte da Strip;
// - i canali harmony (<|channel|>analysis…): niente anteprima;
// - le risposte che iniziano con un marcatore (TASK:, PER TE:, SECRET:): diventano un task, un passaggio o una scheda, non testo.
//   Finché l'inizio potrebbe ancora essere un marcatore il testo resta trattenuto.
// Delta raggruppati: al massimo uno ogni Interval per risposta, così un modello veloce non riempie la coda del realtime.
public sealed class AgentStream
{
    public static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(120);
    // Canali harmony di gpt-oss da server che non li interpretano: analisi e risposta finale nello stesso testo.
    // Strip li separa solo a risposta intera, quindi niente anteprima: resta l'indicatore "sta lavorando".
    const string Harmony = "<|channel|>";

    readonly Action<WorkspaceEvent> publish;
    readonly TimeProvider time;
    readonly int channelId;
    readonly string agent;
    readonly long? parentId;
    readonly string[] markers;
    readonly StringBuilder text = new();   // tutto il testo ricevuto finora (già senza blocchi di ragionamento)
    int sent;                              // caratteri di text già pubblicati
    long lastPublish;
    bool suppressed, started, ended;

    public AgentStream(Action<WorkspaceEvent> publish, TimeProvider time, int channelId, string agent, long? parentId, IEnumerable<string> markers)
    {
        this.publish = publish;
        this.time = time;
        this.channelId = channelId;
        this.agent = agent;
        this.parentId = parentId;
        this.markers = [.. markers.Where(m => m.Length > 0), Harmony];
    }

    // Quanto testo è uscito davvero (per i test e per i log).
    public string Sent => text.ToString(0, sent);

    public void Push(string delta)
    {
        if (ended || suppressed || delta.Length == 0) return;
        text.Append(delta);
        var all = text.ToString();
        if (HasOrphanClose(delta, all))
        {
            // "ragionamento…</think>risposta": quello già uscito era ragionamento. L'anteprima riparte dal testo pulito.
            all = ReasoningFilter.Strip(all);
            text.Clear().Append(all);
            sent = 0;
            if (started) { Publish(all, 0); return; }
        }
        if (all.Contains(Harmony, StringComparison.Ordinal))
        {
            if (started) Publish("", 0);
            suppressed = true;
            return;
        }
        if (!started)
        {
            if (StartsWithMarker(all)) { suppressed = true; return; }
            if (MayBecomeMarker(all)) return;
            Release(all);
            return;
        }
        if (time.GetElapsedTime(lastPublish) >= Interval) Flush();
    }

    // Esce quello che è in attesa (es. prima di una chiamata a uno strumento, che può durare).
    public void Flush()
    {
        if (ended || suppressed || !started || sent == text.Length) return;
        Publish(text.ToString(sent, text.Length - sent), sent);
    }

    // Il modello riparte da capo (es. senza strumenti dopo "does not support tools"): l'anteprima si svuota.
    public void Reset()
    {
        if (ended) return;
        if (started) Publish("", 0);
        text.Clear();
        sent = 0;
        started = suppressed = false;
    }

    // Fine del lavoro: chi mostra l'anteprima la toglie (il messaggio salvato, se c'è, è già arrivato).
    public void End()
    {
        if (ended) return;
        ended = true;
        if (started) publish(new WorkspaceEvent("stream", channelId, Agent: agent, Typing: false, ParentId: parentId));
    }

    void Release(string all)
    {
        started = true;
        Publish(all, 0);
    }

    void Publish(string delta, int offset)
    {
        sent = offset + delta.Length;
        lastPublish = time.GetTimestamp();
        publish(new WorkspaceEvent("stream", channelId, Agent: agent, Typing: true, Text: delta, Offset: offset, ParentId: parentId));
    }

    bool StartsWithMarker(string all)
    {
        var s = all.TrimStart();
        return markers.Any(m => s.StartsWith(m, StringComparison.OrdinalIgnoreCase));
    }

    bool MayBecomeMarker(string all)
    {
        var s = all.TrimStart();
        return s.Length == 0 || markers.Any(m => s.Length < m.Length && m.StartsWith(s, StringComparison.OrdinalIgnoreCase));
    }

    // I blocchi interi li toglie già il filtro sotto l'agente: una chiusura rimasta nel testo è senza apertura.
    // Si cerca solo quando il delta può averla completata.
    static bool HasOrphanClose(string delta, string all)
    {
        if (delta.IndexOf('>') < 0) return false;
        return ReasoningFilter.Tags.Any(t => all.Contains($"</{t}>", StringComparison.OrdinalIgnoreCase));
    }
}
