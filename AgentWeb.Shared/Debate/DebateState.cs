using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentWeb.Shared.Debate;

// Stato condiviso del dibattito (AG-UI STATE_SNAPSHOT / STATE_DELTA): il server lo possiede e lo manda a ogni run,
// il client lo ricostruisce applicando le patch RFC 6902. Le patch puntano ai nomi JSON camelCase di Json.Options.
public sealed class DebateState
{
    public string Status { get; set; } = DebateStatus.Idle;
    public int Round { get; set; }
    public int Rounds { get; set; }
    public int Turn { get; set; }
    public int TotalTurns { get; set; }
    public string? Speaker { get; set; }
    public List<DebateSpeaker> Participants { get; set; } = [];
}

public sealed class DebateSpeaker
{
    public string Name { get; set; } = "";
    public string Kind { get; set; } = DebateSpeakerKind.Llm;
    public string Status { get; set; } = DebateSpeakerStatus.Waiting;
    public int Turns { get; set; }
    public int Words { get; set; }
}

public static class DebateStatus
{
    public const string Idle = "idle", Running = "running", Done = "done";
}

public static class DebateSpeakerKind
{
    public const string Llm = "llm", A2A = "a2a";
}

public static class DebateSpeakerStatus
{
    public const string Waiting = "waiting", Speaking = "speaking";
}

// Riepilogo a fine dibattito: arriva come ACTIVITY_SNAPSHOT (UI generativa) e il client lo rende come card nella conversazione.
public sealed class DebateSummary
{
    public int Rounds { get; set; }
    public int Turns { get; set; }
    public long DurationMs { get; set; }
    public List<DebateSpeaker> Participants { get; set; } = [];
}

public static class DebateProtocol
{
    // Tipo dell'attività AG-UI del riepilogo: stringa libera scelta dal produttore.
    public const string SummaryActivity = "agentweb.debate.summary";

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };
}
