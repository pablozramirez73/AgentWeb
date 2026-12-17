using System.Collections.Concurrent;
using static AgentWeb.Shared.Lang;

namespace AgentWeb.Web;

// Pulsante "Ferma": i lavori degli agenti in corso che una persona può interrompere, uno per agente e canale
// (come il lock di AgentWorker, quindi al massimo uno alla volta per chiave). Fermare annulla il token del lavoro:
// la chiamata al modello si chiude, AgentWorker salva il testo già scritto come messaggio interrotto.
// shortcut: registro in memoria, per replica (come AgentActivity). Con più repliche un "Ferma" arrivato a una replica
// diversa da quella che esegue il lavoro non trova niente: servirebbe un messaggio sul backplane Redis.
public sealed class AgentStops(WorkspaceStore ws, ILogger<AgentStops> log)
{
    readonly ConcurrentDictionary<(int Channel, string Agent), Scope> running = new();

    static (int, string) Key(int channelId, string agent) => (channelId, agent.ToLowerInvariant());

    // Il lavoro di agent nel canale parte: il suo token si annulla quando si ferma il server (ct) o con StopAsync.
    public Scope Start(int channelId, string agent, CancellationToken ct)
    {
        var scope = new Scope(this, Key(channelId, agent), ct);
        running[scope.Key] = scope;
        return scope;
    }

    public bool IsRunning(int channelId, string agent) => running.ContainsKey(Key(channelId, agent));

    // Ferma il lavoro di agent nel canale per conto di user. false = niente da fermare (già finito, o mai partito qui).
    // KeyNotFoundException se user non vede il canale (come il resto dell'API: 404, non 403).
    public async Task<bool> StopAsync(int channelId, string agent, string user)
    {
        if (!await ws.CanAccessAsync(channelId, user)) throw new KeyNotFoundException(T("nf.channel", channelId));
        if (!running.TryGetValue(Key(channelId, agent), out var scope) || !await scope.StopAsync(user)) return false;
        log.LogInformation("Lavoro di {Agent} nel canale {Channel} fermato", agent, channelId);
        return true;
    }

    public sealed class Scope : IDisposable
    {
        readonly AgentStops owner;
        readonly CancellationTokenSource cts;
        string? stoppedBy;
        int disposed;

        internal Scope(AgentStops owner, (int, string) key, CancellationToken ct)
        {
            this.owner = owner;
            Key = key;
            cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        }

        internal (int, string) Key { get; }
        public CancellationToken Token => cts.Token;
        // Chi l'ha fermato (null = nessuno: il lavoro è finito da solo, o si è fermato il server).
        public string? StoppedBy => Volatile.Read(ref stoppedBy);

        internal async Task<bool> StopAsync(string by)
        {
            if (Interlocked.CompareExchange(ref stoppedBy, by, null) is not null) return false; // doppio clic: già fermato
            try { await cts.CancelAsync(); }
            catch (ObjectDisposedException) { return false; } // finito proprio adesso
            return true;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 1) return;
            owner.running.TryRemove(new KeyValuePair<(int, string), Scope>(Key, this));
            cts.Dispose();
        }
    }
}
