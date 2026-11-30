using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace AgentWeb.Web.Lightning;

// Contratti del protocollo "Agent Lightning" (microsoft/agent-lightning, MIT): stessi nomi di campo snake_case
// dei modelli Pydantic, così un trainer Python (verl) parla con questo gateway senza adattatori.
// Reimplementazione dal contratto HTTP, nessun codice copiato.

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

    // Gli id finiscono nei path del proxy e degli eventi: niente '/', spazi o caratteri da escape.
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
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record Rollout(string RolloutId, JsonElement? Input, bool IsTrain, RolloutConfig Config, RolloutMetadata Metadata, RolloutStatus Status);

public sealed record RolloutCreate(
    string? RolloutId = null,
    JsonElement? Input = null,
    bool IsTrain = true,
    RolloutConfig? Config = null,
    RolloutMetadata? Metadata = null);

// PATCH scrive solo lo stato: ogni campo sconosciuto è un 400 (extra="forbid").
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record RolloutPatch(RolloutStatusPatch Status);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record RolloutStatusPatch(
    RolloutState State,
    string? K8sJobName = null,
    string? LastAttemptId = null,
    string? ErrorMessage = null);

// Traccia append-only: l'identità è la posizione nella lista, il timestamp lo mette lo store.
public sealed record RolloutEvent(string EventType, string RolloutId, string AttemptId, DateTimeOffset Timestamp, JsonElement? Data);

public sealed record EventCreate(string EventType, JsonElement? Data = null);

// Endpoint di inferenza registrato dal trainer; version = step di training del modello servito.
public sealed record ModelEndpoint(string Model, string Endpoint, long Version = 0);

public sealed record TerminalPage(IReadOnlyList<Rollout> Rollouts, int Cursor);

public sealed record PauseResult(bool Paused, int ProxyInflightAtPause, double ProxyDrainSeconds, bool Drained);

public sealed record ProxyState(bool Paused, int Inflight);

public static class LightningJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DictionaryKeyPolicy = null, // env_map e simili: chiavi così come arrivano
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };
}
