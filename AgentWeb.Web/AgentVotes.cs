using AgentWeb.Shared.Workspace;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AgentWeb.Web;

// Una risposta passata dell'agente, votata dalle persone del canale: esempio da seguire (Liked) o da evitare.
public sealed record VotedReply(string Request, string Reply, bool Liked, double Distance);

// Voti sulle risposte degli agenti: 👍 e 👎 su un messaggio di un agente diventano esempi per le sue richieste simili nello stesso canale.
// Non è addestramento (i pesi del modello non cambiano): gli esempi entrano nelle istruzioni con MemoryContextProvider.
// Il voto non si copia da nessuna parte, si legge dalle reazioni: togliere l'emoji lo annulla subito.
// Una persona vale un voto: se ha messo sia 👍 sia 👎 conta l'ultimo. Un voto non autorizza nessuno strumento.
public sealed class AgentVotes(IDbContextFactory<AppDb> dbf, MemoryStore memory, AgentSettingsStore settings, ILogger<AgentVotes> log)
{
    const int Batch = 32;

    // Lega il messaggio dell'agente alla richiesta che l'ha generato: senza, un voto non direbbe quale lavoro premia.
    // La risposta è già nel canale: un errore qui finisce nel log e non la fa fallire.
    public async Task RecordAsync(MessageDto reply, string? request)
    {
        if (string.IsNullOrWhiteSpace(request)) return;
        try
        {
            await using var db = await dbf.CreateDbContextAsync();
            db.AgentReplies.Add(new AgentReplyEntity
            {
                MessageId = reply.Id, ChannelId = reply.ChannelId, Agent = reply.Author, Request = request.Trim(),
                Model = settings.Get().FindLocal(reply.Author)?.Llm.DefaultModel is { Length: > 0 } m ? m[..Math.Min(m.Length, 200)] : null,
            });
            await db.SaveChangesAsync();
        }
        catch (Exception ex) { log.LogWarning(ex, "Richiesta della risposta {Message} non salvata: i voti su quel messaggio non avranno effetto", reply.Id); }
    }

    // Calcola l'embedding delle richieste votate che non ce l'hanno ancora, a gruppi. Restituisce quante ne ha completate.
    // Solo le votate: la maggior parte delle risposte non riceve reazioni e non costa nulla.
    // Si avanza per MessageId: una richiesta che il modello rifiuta resta indietro (si ritenta al giro dopo) senza fermare le altre.
    public async Task<int> IndexAsync(CancellationToken ct = default)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var (done, after) = (0, 0L);
        while (true)
        {
            var pending = await db.Database.SqlQuery<PendingReply>($"""
                SELECT a."MessageId", a."Request" FROM "AgentReplies" a
                WHERE a."Embedding" IS NULL AND a."MessageId" > {after}
                  AND EXISTS (SELECT 1 FROM "Reactions" r WHERE r."MessageId" = a."MessageId" AND r."Emoji" IN ({Reactions.Like}, {Reactions.Dislike}))
                ORDER BY a."MessageId" LIMIT {Batch}
                """).ToListAsync(ct);
            if (pending.Count == 0) return done;
            after = pending[^1].MessageId;
            var ready = await EmbedAsync(pending, ct);
            if (ready.Count == 0) continue;
            done += await db.Database.ExecuteSqlRawAsync("""
                UPDATE "AgentReplies" a SET "Embedding" = CAST(v.e AS vector)
                FROM unnest(@ids, @vecs) AS v(id, e) WHERE a."MessageId" = v.id
                """, [new NpgsqlParameter("ids", ready.Select(r => r.MessageId).ToArray()),
                      new NpgsqlParameter("vecs", ready.Select(r => MemoryStore.Literal(r.Vector)).ToArray())], ct);
        }
    }

    // Il gruppo in una chiamata sola; se fallisce ma il servizio risponde, una richiesta alla volta saltando quelle rifiutate.
    // Se il servizio è spento l'errore esce subito: niente tentativi (e timeout) per ogni riga.
    async Task<List<(long MessageId, float[] Vector)>> EmbedAsync(List<PendingReply> pending, CancellationToken ct)
    {
        try
        {
            var vectors = await memory.EmbedAsync([.. pending.Select(p => p.Request)], ct);
            return [.. pending.Select((p, i) => (p.MessageId, vectors[i]))];
        }
        catch (Exception ex) when (!ct.IsCancellationRequested) { log.LogDebug(ex, "Gruppo di {Count} richieste votate non indicizzato: si prova una alla volta", pending.Count); }

        await memory.EmbedAsync(["ok"], ct); // il servizio risponde?
        List<(long, float[])> ready = [];
        foreach (var p in pending)
        {
            try { ready.Add((p.MessageId, (await memory.EmbedAsync([p.Request], ct))[0])); }
            catch (Exception ex) when (!ct.IsCancellationRequested) { log.LogWarning(ex, "Richiesta della risposta {Message} non indicizzabile: il voto per ora non ha effetto", p.MessageId); }
        }
        return ready;
    }

    // Le risposte votate di questo agente in questo canale (mai in altri: un canale privato resta privato), dalla richiesta più vicina.
    // I voti in parità non insegnano nulla e restano fuori.
    public async Task<List<VotedReply>> SearchAsync(string agent, int channelId, float[] query, int k, CancellationToken ct = default)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        return await db.Database.SqlQueryRaw<VotedReply>("""
            WITH votes AS (
                SELECT DISTINCT ON ("MessageId", "UserName") "MessageId", "Emoji"
                FROM "Reactions" WHERE "ChannelId" = @channel AND "Emoji" IN (@like, @dislike)
                ORDER BY "MessageId", "UserName", "At" DESC),
            scores AS (
                SELECT "MessageId", SUM(CASE WHEN "Emoji" = @like THEN 1 ELSE -1 END) AS score FROM votes GROUP BY "MessageId")
            SELECT a."Request", m."Text" AS "Reply", s.score > 0 AS "Liked", a."Embedding" <=> CAST(@q AS vector) AS "Distance"
            FROM "AgentReplies" a
            JOIN scores s ON s."MessageId" = a."MessageId" AND s.score <> 0
            JOIN "Messages" m ON m."Id" = a."MessageId"
            WHERE a."ChannelId" = @channel AND lower(a."Agent") = lower(@agent) AND a."Embedding" IS NOT NULL
            ORDER BY "Distance" LIMIT @k
            """, new NpgsqlParameter("channel", channelId), new NpgsqlParameter("like", Reactions.Like), new NpgsqlParameter("dislike", Reactions.Dislike),
            new NpgsqlParameter("q", MemoryStore.Literal(query)), new NpgsqlParameter("agent", agent), new NpgsqlParameter("k", k)).ToListAsync(ct);
    }

    sealed record PendingReply(long MessageId, string Request);
}

// Un 👍 o 👎 sveglia l'indicizzazione, fuori dalla richiesta HTTP: il clic resta immediato anche se il modello di embedding è lento.
// L'evento è solo una sveglia: il lavoro da fare si legge dal database. Un voto perso (riavvio, embedding spento) si recupera
// all'avvio o al giro successivo.
public sealed class AgentVoteIndexer(WorkspaceBus bus, AgentVotes votes, ILogger<AgentVoteIndexer> log) : BackgroundService
{
    static readonly TimeSpan Retry = TimeSpan.FromMinutes(5);
    readonly SemaphoreSlim wake = new(0);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        bus.Published += OnEvent;
        try
        {
            while (true)
            {
                try { await votes.IndexAsync(ct); }
                catch (Exception ex) when (!ct.IsCancellationRequested) { log.LogWarning(ex, "Voti sulle risposte degli agenti non indicizzati: nuovo tentativo più tardi"); }
                await wake.WaitAsync(Retry, ct);
                while (wake.Wait(0, CancellationToken.None)) { } // più voti insieme: un giro solo
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally { bus.Published -= OnEvent; }
    }

    void OnEvent(WorkspaceEvent e)
    {
        if (e.Kind == "reactions" && e.Reactions?.Any(r => r.Emoji is Reactions.Like or Reactions.Dislike) == true) wake.Release();
    }
}
