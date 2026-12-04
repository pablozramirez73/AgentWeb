using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace AgentWeb.Web.Lightning;

public sealed class RolloutConflictException(string message) : Exception(message);

// Stato in memoria del gateway (server/store.py + la logica dei route handler dell'originale): un solo processo,
// nessuna replica. Kestrel è multi-thread, quindi a differenza dell'originale ("single-threaded, no locks") ogni
// accesso passa da un unico lock. Le transizioni sono validate qui: API, proxy e controller non possono aggirarle.
public sealed class LightningStore(IOptions<LightningOptions> options, TimeProvider time)
{
    sealed class Entry(Rollout rollout)
    {
        public Rollout Rollout = rollout;
        public readonly Dictionary<string, List<RolloutEvent>> Events = []; // [attempt] → eventi in ordine di arrivo
    }

    readonly Lock _gate = new();
    readonly Dictionary<string, Entry> _rollouts = []; // l'ordine di inserimento resta quello di creazione
    // Id in ordine di completamento: il cursore di GET /rollouts/terminal è un indice qui dentro.
    // Un rollout cancellato lascia null al suo posto (il cursore non scorre); _terminalIndex dà la posizione per id.
    readonly List<string?> _terminalOrder = [];
    readonly Dictionary<string, int> _terminalIndex = [];
    readonly Dictionary<string, Dictionary<string, ModelEndpoint>> _models = []; // [model][endpoint]

    double Now() => (time.GetUtcNow() - DateTimeOffset.UnixEpoch).TotalSeconds;

    // Idempotente: un rollout_id già noto restituisce l'entità esistente, senza toccarla né toccarne gli eventi.
    public IReadOnlyList<Rollout> Enqueue(IReadOnlyList<RolloutCreate> items)
    {
        foreach (var c in items)
        {
            if (c.RolloutId is { } id && !RolloutLifecycle.IdPattern().IsMatch(id))
                throw new ArgumentException("rollout_id non valido: ammessi [A-Za-z0-9._:-], 1-128 caratteri.");
            if (c.Config is { TimeoutSeconds: <= 0 })
                throw new ArgumentException("config.timeout_seconds deve essere > 0.");
        }

        var result = new List<Rollout>(items.Count);
        lock (_gate)
        {
            foreach (var c in items)
            {
                if (c.RolloutId is { } existingId && _rollouts.TryGetValue(existingId, out var existing))
                {
                    result.Add(existing.Rollout);
                    continue;
                }
                var now = Now();
                var r = new Rollout(c.RolloutId ?? Guid.NewGuid().ToString("N"), c.Input, c.IsTrain, c.Config ?? new RolloutConfig(),
                    c.Metadata ?? new RolloutMetadata(), new RolloutStatus(RolloutState.Queuing, null, null, null, 1, now, now));
                _rollouts[r.RolloutId] = new Entry(r);
                result.Add(r);
            }
        }
        return result;
    }

    public IReadOnlyList<Rollout> List(IReadOnlySet<RolloutState>? stateIn = null, int limit = 500)
    {
        lock (_gate)
        {
            IEnumerable<Rollout> q = _rollouts.Values.Select(e => e.Rollout);
            if (stateIn is { Count: > 0 }) q = q.Where(r => stateIn.Contains(r.Status.State));
            return q.Take(Math.Max(0, limit)).ToList();
        }
    }

    public Rollout? Get(string id)
    {
        lock (_gate) return _rollouts.GetValueOrDefault(id)?.Rollout;
    }

    public RolloutDetail? Detail(string id)
    {
        lock (_gate)
        {
            if (_rollouts.GetValueOrDefault(id) is not { } e) return null;
            var attempts = e.Events
                .OrderBy(kv => kv.Value.Count > 0 ? kv.Value[0].Timestamp : double.PositiveInfinity)
                .Select(kv => kv.Key)
                .ToList();
            return new RolloutDetail(e.Rollout, attempts);
        }
    }

    // Unico punto in cui cambia lo stato. Body vuoto = nessuna modifica (nemmeno version).
    // expectedAttemptId: il controller marca solo l'attempt che ha lanciato.
    public Rollout Patch(string id, RolloutStatusPatch patch, string? expectedAttemptId = null)
    {
        if (patch.LastAttemptId is { IsSet: true, Value: { } a } && !RolloutLifecycle.IdPattern().IsMatch(a))
            throw new ArgumentException("last_attempt_id non valido.");
        lock (_gate)
        {
            var e = _rollouts.GetValueOrDefault(id) ?? throw new KeyNotFoundException($"Rollout not found: {id}");
            var s = e.Rollout.Status;
            if (expectedAttemptId is not null && s.LastAttemptId != expectedAttemptId)
                throw new RolloutConflictException($"Rollout {id}: attempt corrente {s.LastAttemptId}, atteso {expectedAttemptId}.");
            if (patch.IsEmpty) return e.Rollout;
            if (patch.State.IsSet && !RolloutLifecycle.CanTransition(s.State, patch.State.Value))
                throw new RolloutConflictException($"Rollout {id}: cannot transition {Name(s.State)} -> {Name(patch.State.Value)}");

            var updated = e.Rollout with
            {
                Status = s with
                {
                    State = patch.State.IsSet ? patch.State.Value : s.State,
                    K8sJobName = patch.K8sJobName.IsSet ? patch.K8sJobName.Value : s.K8sJobName,
                    LastAttemptId = patch.LastAttemptId.IsSet ? patch.LastAttemptId.Value : s.LastAttemptId,
                    ErrorMessage = patch.ErrorMessage.IsSet ? patch.ErrorMessage.Value : s.ErrorMessage,
                    Version = s.Version + 1,
                    UpdatedAt = Now(),
                },
            };
            e.Rollout = updated;
            // Transizione verso un terminale: avviene una sola volta (i terminali sono assorbenti) → append una volta.
            if (patch.State.IsSet && RolloutLifecycle.IsTerminal(patch.State.Value))
            {
                _terminalIndex[id] = _terminalOrder.Count;
                _terminalOrder.Add(id);
            }
            return updated;
        }
    }

    // Idempotente: un id inesistente non è un errore.
    public void Delete(string id)
    {
        lock (_gate)
        {
            // La voce terminale diventa null invece di sparire: gli indici restano stabili e un rollout ricreato con lo
            // stesso id, se torna terminale, compare una sola volta (nella nuova posizione).
            if (_rollouts.Remove(id) && _terminalIndex.Remove(id, out var pos)) _terminalOrder[pos] = null;
        }
    }

    // Rollout terminali in ordine di completamento a partire dall'indice "after"; next_after va ripassato come after.
    public TerminalRolloutsPage Terminal(int after, int limit)
    {
        after = Math.Max(0, after);
        limit = Math.Max(1, limit);
        lock (_gate)
        {
            var total = _terminalOrder.Count;
            var slice = _terminalOrder.Skip(after).Take(limit).ToList();
            var items = slice
                .Select(rid => rid is null ? null : _rollouts.GetValueOrDefault(rid)?.Rollout)
                .OfType<Rollout>()
                .Select(r => new TerminalRolloutItem(r.RolloutId, r.Status.State, DataId(r), r.IsTrain))
                .ToList();
            return new TerminalRolloutsPage(items, after + slice.Count, total);
        }
    }

    static string DataId(Rollout r)
    {
        if (r.Input is not { ValueKind: JsonValueKind.Object } input) return "";
        foreach (var key in (ReadOnlySpan<string>)["data_id", "instance_id"])
            if (input.TryGetProperty(key, out var v) && v.ValueKind is not (JsonValueKind.Null or JsonValueKind.False)
                && !(v.ValueKind == JsonValueKind.String && v.GetString() == "") && !(v.ValueKind == JsonValueKind.Number && v.GetDouble() == 0))
                return v.ValueKind == JsonValueKind.String ? v.GetString()! : v.GetRawText();
        return "";
    }

    public RolloutEvent AppendEvent(string rolloutId, string attemptId, string eventType, JsonElement? data)
    {
        if (string.IsNullOrWhiteSpace(eventType) || eventType.Length > 128) throw new ArgumentException("event_type obbligatorio (max 128 caratteri).");
        if (!RolloutLifecycle.IdPattern().IsMatch(attemptId)) throw new ArgumentException("attempt_id non valido.");
        var payload = data switch
        {
            null or { ValueKind: JsonValueKind.Null } => JsonSerializer.SerializeToElement(new Dictionary<string, object>()),
            { ValueKind: JsonValueKind.Object } d => d.Clone(), // indipendente dal documento della richiesta
            _ => throw new ArgumentException("data deve essere un oggetto JSON."),
        };
        lock (_gate)
        {
            var e = _rollouts.GetValueOrDefault(rolloutId) ?? throw new KeyNotFoundException($"Rollout not found: {rolloutId}");
            if (!e.Events.TryGetValue(attemptId, out var list)) e.Events[attemptId] = list = [];
            if (list.Count >= options.Value.MaxEventsPerAttempt)
                throw new RolloutConflictException($"Rollout {rolloutId}/{attemptId}: limite di {options.Value.MaxEventsPerAttempt} eventi raggiunto.");
            LightningTriplets.DropSupersededRoutedExperts(list, eventType, payload);
            var ev = new RolloutEvent(eventType, rolloutId, attemptId, Now(), payload);
            list.Add(ev);
            return ev;
        }
    }

    // Eventi dell'attempt corrente (last_attempt_id, altrimenti "0"), come l'originale; attemptId esplicito è un'estensione.
    public IReadOnlyList<RolloutEvent> Events(string rolloutId, string? eventType = null, string? attemptId = null)
    {
        lock (_gate)
        {
            var e = _rollouts.GetValueOrDefault(rolloutId) ?? throw new KeyNotFoundException($"Rollout not found: {rolloutId}");
            var aid = attemptId ?? e.Rollout.Status.LastAttemptId ?? RolloutLifecycle.DefaultAttemptId;
            IEnumerable<RolloutEvent> q = e.Events.TryGetValue(aid, out var l) ? l : [];
            if (eventType is not null) q = q.Where(ev => ev.EventType == eventType);
            return q.ToList();
        }
    }

    // Upsert per (model, endpoint).
    public IReadOnlyList<ModelEndpoint> RegisterModels(IReadOnlyList<ModelEndpoint> models)
    {
        foreach (var m in models)
        {
            if (string.IsNullOrWhiteSpace(m.Model)) throw new ArgumentException("model obbligatorio.");
            if (!Uri.TryCreate(m.Endpoint, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https"))
                throw new ArgumentException($"endpoint non valido per {m.Model}: serve un URL http(s) assoluto.");
        }
        lock (_gate)
        {
            foreach (var m in models)
            {
                if (!_models.TryGetValue(m.Model, out var byEndpoint)) _models[m.Model] = byEndpoint = [];
                byEndpoint[m.Endpoint] = m;
            }
        }
        return models;
    }

    public void DeleteModels(string? model = null)
    {
        lock (_gate)
        {
            if (model is null) _models.Clear();
            else _models.Remove(model);
        }
    }

    public IReadOnlyList<ModelEndpoint> Models()
    {
        lock (_gate) return _models.Values.SelectMany(d => d.Values).ToList();
    }

    // Ogni rollout resta sullo stesso endpoint (sha256 dell'id sugli endpoint ordinati) per riusare la prefix cache.
    public ModelEndpoint? SelectServer(string model, string rolloutId)
    {
        lock (_gate)
        {
            if (!_models.TryGetValue(model, out var byEndpoint) || byEndpoint.Count == 0) return null;
            var pool = byEndpoint.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => kv.Value).ToList();
            var digest = SHA256.HashData(Encoding.UTF8.GetBytes(rolloutId));
            var index = System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(digest) % (ulong)pool.Count;
            return pool[(int)index];
        }
    }

    static string Name(RolloutState s) => JsonSerializer.Serialize(s, LightningJson.Options).Trim('"');
}
