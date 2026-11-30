using System.Text.Json;
using Microsoft.Extensions.Options;

namespace AgentWeb.Web.Lightning;

public sealed class RolloutConflictException(string message) : Exception(message);

// Stato in memoria del gateway: un solo processo, nessuna replica (come l'originale). Kestrel è multi-thread,
// quindi a differenza dell'originale "single-threaded, no locks" ogni accesso passa da un unico lock.
// Le transizioni di stato sono validate qui, non nei route handler: proxy, controller e API non possono aggirarle.
public sealed class LightningStore(IOptions<LightningOptions> options, TimeProvider time)
{
    sealed class Entry(Rollout rollout)
    {
        public Rollout Rollout = rollout;
        public readonly Dictionary<string, List<RolloutEvent>> Events = []; // [attempt] → eventi in ordine di arrivo
    }

    readonly Lock _gate = new();
    readonly Dictionary<string, Entry> _rollouts = [];
    readonly List<string> _creationOrder = [];
    // Id in ordine di completamento: il cursore di GET /rollouts/terminal è un indice qui dentro.
    readonly List<string> _terminalOrder = [];
    readonly Dictionary<string, Dictionary<string, ModelEndpoint>> _models = []; // [model][endpoint]
    long _roundRobin;

    // Idempotente: un rollout_id già noto restituisce l'entità esistente, senza toccarla (niente clobber di un running).
    public IReadOnlyList<Rollout> Enqueue(IReadOnlyList<RolloutCreate> items)
    {
        foreach (var c in items)
        {
            if (c.RolloutId is { } id && !RolloutLifecycle.IdPattern().IsMatch(id))
                throw new ArgumentException($"rollout_id non valido: ammessi [A-Za-z0-9._:-], 1-128 caratteri.");
            if (c.Config is { TimeoutSeconds: <= 0 })
                throw new ArgumentException("config.timeout_seconds deve essere > 0.");
        }

        var now = time.GetUtcNow();
        var result = new List<Rollout>(items.Count);
        lock (_gate)
        {
            foreach (var c in items)
            {
                var id = c.RolloutId ?? $"ro-{Guid.NewGuid():N}";
                if (_rollouts.TryGetValue(id, out var existing)) { result.Add(existing.Rollout); continue; }
                var r = new Rollout(id, c.Input, c.IsTrain, c.Config ?? new RolloutConfig(), c.Metadata ?? new RolloutMetadata(),
                    new RolloutStatus(RolloutState.Queuing, null, null, null, 0, now, now));
                _rollouts[id] = new Entry(r);
                _creationOrder.Add(id);
                result.Add(r);
            }
        }
        return result;
    }

    public IReadOnlyList<Rollout> List(IReadOnlySet<RolloutState>? stateIn = null, int? limit = null)
    {
        lock (_gate)
        {
            IEnumerable<Rollout> q = _creationOrder.Select(id => _rollouts.GetValueOrDefault(id)?.Rollout).OfType<Rollout>();
            if (stateIn is { Count: > 0 }) q = q.Where(r => stateIn.Contains(r.Status.State));
            if (limit is { } l) q = q.Take(l);
            return q.ToList();
        }
    }

    public Rollout? Get(string id)
    {
        lock (_gate) return _rollouts.GetValueOrDefault(id)?.Rollout;
    }

    // Unico punto in cui cambia lo stato. expectedAttemptId: il controller marca solo l'attempt che ha lanciato.
    public Rollout Patch(string id, RolloutStatusPatch patch, string? expectedAttemptId = null)
    {
        lock (_gate)
        {
            var e = _rollouts.GetValueOrDefault(id) ?? throw new KeyNotFoundException($"Rollout {id} inesistente.");
            var s = e.Rollout.Status;
            if (expectedAttemptId is not null && s.LastAttemptId != expectedAttemptId)
                throw new RolloutConflictException($"Rollout {id}: attempt corrente {s.LastAttemptId}, atteso {expectedAttemptId}.");
            if (!RolloutLifecycle.CanTransition(s.State, patch.State))
                throw new RolloutConflictException($"Transizione non valida per {id}: {Name(s.State)} → {Name(patch.State)}.");
            if (patch.LastAttemptId is { } a && !RolloutLifecycle.IdPattern().IsMatch(a))
                throw new ArgumentException("last_attempt_id non valido.");

            var updated = e.Rollout with
            {
                Status = s with
                {
                    State = patch.State,
                    K8sJobName = patch.K8sJobName ?? s.K8sJobName,
                    LastAttemptId = patch.LastAttemptId ?? s.LastAttemptId ?? (patch.State == RolloutState.Running ? RolloutLifecycle.DefaultAttemptId : null),
                    ErrorMessage = patch.ErrorMessage ?? s.ErrorMessage,
                    Version = s.Version + 1,
                    UpdatedAt = time.GetUtcNow(),
                },
            };
            e.Rollout = updated;
            if (RolloutLifecycle.IsTerminal(patch.State)) _terminalOrder.Add(id);
            return updated;
        }
    }

    public bool Delete(string id)
    {
        lock (_gate)
        {
            // L'id resta in _terminalOrder/_creationOrder: gli indici del cursore non scorrono; Terminal() salta i cancellati.
            return _rollouts.Remove(id);
        }
    }

    // Rollout terminali dopo l'indice "after", in ordine di completamento. Il cursore restituito va ripassato come after.
    public TerminalPage Terminal(int after, int limit)
    {
        if (after < 0) throw new ArgumentException("after deve essere >= 0.");
        if (limit is < 1 or > 10_000) throw new ArgumentException("limit deve essere tra 1 e 10000.");
        lock (_gate)
        {
            var items = new List<Rollout>();
            var i = Math.Min(after, _terminalOrder.Count);
            for (; i < _terminalOrder.Count && items.Count < limit; i++)
                if (_rollouts.GetValueOrDefault(_terminalOrder[i]) is { } e) items.Add(e.Rollout);
            return new TerminalPage(items, i);
        }
    }

    public RolloutEvent AppendEvent(string rolloutId, string attemptId, string eventType, JsonElement? data)
    {
        if (string.IsNullOrWhiteSpace(eventType) || eventType.Length > 128) throw new ArgumentException("event_type obbligatorio (max 128 caratteri).");
        if (!RolloutLifecycle.IdPattern().IsMatch(attemptId)) throw new ArgumentException("attempt_id non valido.");
        lock (_gate)
        {
            var e = _rollouts.GetValueOrDefault(rolloutId) ?? throw new KeyNotFoundException($"Rollout {rolloutId} inesistente.");
            if (!e.Events.TryGetValue(attemptId, out var list)) e.Events[attemptId] = list = [];
            if (list.Count >= options.Value.MaxEventsPerAttempt)
                throw new RolloutConflictException($"Rollout {rolloutId}/{attemptId}: limite di {options.Value.MaxEventsPerAttempt} eventi raggiunto.");
            // Clone: il JsonElement non deve dipendere dal documento della richiesta, che viene liberato.
            var ev = new RolloutEvent(eventType, rolloutId, attemptId, time.GetUtcNow(), data?.Clone());
            list.Add(ev);
            return ev;
        }
    }

    public IReadOnlyList<RolloutEvent> Events(string rolloutId, string? attemptId = null)
    {
        lock (_gate)
        {
            var e = _rollouts.GetValueOrDefault(rolloutId) ?? throw new KeyNotFoundException($"Rollout {rolloutId} inesistente.");
            if (attemptId is not null) return e.Events.TryGetValue(attemptId, out var l) ? l.ToList() : [];
            return e.Events.Values.SelectMany(l => l).ToList();
        }
    }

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
                byEndpoint[m.Endpoint] = m; // stessa coppia (model, endpoint): aggiorna la versione
            }
        }
        return models;
    }

    public void DeleteModels(string? model)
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

    // Round-robin tra gli endpoint registrati per quel modello; null se il modello non è registrato.
    public ModelEndpoint? ResolveModel(string model)
    {
        lock (_gate)
        {
            if (!_models.TryGetValue(model, out var byEndpoint) || byEndpoint.Count == 0) return null;
            var all = byEndpoint.Values.ToList();
            return all[(int)(_roundRobin++ % all.Count)];
        }
    }

    static string Name(RolloutState s) => JsonSerializer.Serialize(s, LightningJson.Options).Trim('"');
}
