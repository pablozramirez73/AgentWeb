using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace AgentWeb.Web.Lightning;

// Contratti del protocollo Agent Lightning (microsoft/agent-lightning, MIT, agentlightning/schemas.py @ 6d7f272):
// stessi campi snake_case e stessi tipi (timestamp in secondi epoch float, version da 1), così il trainer Python
// valida le risposte di questo gateway con i suoi modelli Pydantic. Reimplementazione dal contratto, nessun codice copiato.

[JsonConverter(typeof(JsonStringEnumConverter<RolloutState>))]
public enum RolloutState
{
    [JsonStringEnumMemberName("queuing")] Queuing,
    [JsonStringEnumMemberName("running")] Running,
    [JsonStringEnumMemberName("succeeded")] Succeeded,
    [JsonStringEnumMemberName("failed")] Failed,
}

public static partial class RolloutLifecycle
{
    public const string DefaultAttemptId = "0";

    // queuing → running → succeeded|failed, più queuing → failed. I terminali sono assorbenti.
    static readonly Dictionary<RolloutState, RolloutState[]> Valid = new()
    {
        [RolloutState.Queuing] = [RolloutState.Running, RolloutState.Failed],
        [RolloutState.Running] = [RolloutState.Succeeded, RolloutState.Failed],
        [RolloutState.Succeeded] = [],
        [RolloutState.Failed] = [],
    };

    public static bool IsTerminal(RolloutState s) => s is RolloutState.Succeeded or RolloutState.Failed;
    public static bool CanTransition(RolloutState from, RolloutState to) => Valid[from].Contains(to);

    // Più restrittivo dell'originale (che accetta qualunque stringa): gli id finiscono nei path del proxy
    // e degli eventi. Gli uuid hex del trainer passano.
    [GeneratedRegex("^[A-Za-z0-9._:-]{1,128}$")]
    public static partial Regex IdPattern();
}

public sealed record LocalRolloutConfig(string? AgentClass = null, IReadOnlyDictionary<string, string>? EnvMap = null);

public sealed record K8sRolloutConfig(string? JobTemplate = null);

public sealed record RolloutConfig(int TimeoutSeconds = 3600, LocalRolloutConfig? Local = null, K8sRolloutConfig? K8s = null);

public sealed record RolloutMetadata
{
    public int? BatchIdx { get; init; }
    public int? SampleIdxInBatch { get; init; }
    // extra="allow": i campi sconosciuti viaggiano intatti.
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; init; }
}

public sealed record RolloutStatus(
    RolloutState State,
    string? K8sJobName,
    string? LastAttemptId,
    string? ErrorMessage,
    long Version,
    double CreatedAt,
    double UpdatedAt);

public sealed record Rollout(string RolloutId, JsonElement? Input, bool IsTrain, RolloutConfig Config, RolloutMetadata Metadata, RolloutStatus Status);

public sealed record RolloutCreate(
    string? RolloutId = null,
    JsonElement? Input = null,
    bool IsTrain = true,
    RolloutConfig? Config = null,
    RolloutMetadata? Metadata = null);

// Valore "impostato o no" per le PATCH: come exclude_unset di Pydantic, un campo assente non tocca nulla,
// un campo presente (anche null) sovrascrive.
public readonly record struct Optional<T>(bool IsSet, T Value)
{
    public static implicit operator Optional<T>(T value) => new(true, value);
}

public sealed record RolloutStatusPatch
{
    public Optional<RolloutState> State { get; init; }
    public Optional<string?> K8sJobName { get; init; }
    public Optional<string?> LastAttemptId { get; init; }
    public Optional<string?> ErrorMessage { get; init; }

    public bool IsEmpty => !State.IsSet && !K8sJobName.IsSet && !LastAttemptId.IsSet && !ErrorMessage.IsSet;

    static readonly HashSet<string> StatusFields = ["state", "k8s_job_name", "last_attempt_id", "error_message"];

    // Body di PATCH /rollouts/{id}: {"status": {...}} e nient'altro (extra="forbid" a entrambi i livelli).
    public static RolloutStatusPatch Parse(JsonNode? body)
    {
        if (body is not JsonObject root) throw new JsonException("Il body deve essere un oggetto JSON.");
        if (root.Select(kv => kv.Key).FirstOrDefault(k => k != "status") is { } extra)
            throw new JsonException($"Campo non ammesso: {extra}.");
        if (root["status"] is null) return new RolloutStatusPatch();
        if (root["status"] is not JsonObject s) throw new JsonException("status deve essere un oggetto.");
        if (s.Select(kv => kv.Key).FirstOrDefault(k => !StatusFields.Contains(k)) is { } extraStatus)
            throw new JsonException($"Campo non ammesso: status.{extraStatus}.");

        var patch = new RolloutStatusPatch();
        if (s.ContainsKey("state"))
            patch = patch with { State = s["state"]?.Deserialize<RolloutState>(LightningJson.Options) ?? throw new JsonException("status.state non può essere null.") };
        if (s.ContainsKey("k8s_job_name")) patch = patch with { K8sJobName = Str(s, "k8s_job_name") };
        if (s.ContainsKey("last_attempt_id")) patch = patch with { LastAttemptId = Str(s, "last_attempt_id") };
        if (s.ContainsKey("error_message")) patch = patch with { ErrorMessage = Str(s, "error_message") };
        return patch;
    }

    static string? Str(JsonObject o, string key) => o[key] switch
    {
        null => null,
        JsonValue v when v.TryGetValue<string>(out var str) => str,
        _ => throw new JsonException($"status.{key} deve essere una stringa o null."),
    };
}

// Traccia append-only: l'identità è la posizione nella lista, il timestamp lo mette lo store.
// Data è un JsonElement (immutabile, sempre un oggetto): letto da più richieste in parallelo senza copie.
public sealed record RolloutEvent(string EventType, string RolloutId, string AttemptId, double Timestamp, JsonElement Data);

public sealed record EventCreate(string EventType, JsonElement? Data = null);

// GET /rollouts/{id}: il rollout più gli attempt che hanno eventi, in ordine di primo evento.
public sealed record RolloutDetail(Rollout Rollout, IReadOnlyList<string> Attempts);

// Proiezione leggera di GET /rollouts/terminal: niente input/config, solo quanto serve per decidere cosa leggere.
public sealed record TerminalRolloutItem(string RolloutId, RolloutState State, string DataId, bool IsTrain);

public sealed record TerminalRolloutsPage(IReadOnlyList<TerminalRolloutItem> Items, int NextAfter, int TotalTerminal);

// Endpoint di inferenza registrato dal trainer; version = step di training del modello servito.
public sealed record ModelEndpoint(string Model, string Endpoint, long Version = 0);

public sealed record PauseRequest(int RetryAfterSeconds = 5, string? Reason = null);

public sealed record PauseStateResponse(bool Paused, int RetryAfterSeconds, string? Reason, int Inflight);

public static class LightningJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DictionaryKeyPolicy = null, // env_map e simili: chiavi così come arrivano
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };
}
