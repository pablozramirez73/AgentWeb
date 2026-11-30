namespace AgentWeb.Web.Lightning;

// Sezione "Lightning" della configurazione. Disattivata di default: senza Enabled=true nessuna rotta /agl viene mappata.
public sealed class LightningOptions
{
    public const string Section = "Lightning";

    public bool Enabled { get; set; }

    // Chiave unica di server (Authorization: Bearer <key> o x-api-key). Vuota = autenticazione disattivata (solo sviluppo).
    // In produzione: variabile d'ambiente Lightning__Key, mai nei file del repository.
    public string Key { get; set; } = "";

    // Temperature forzate dal proxy per modo train/val.
    public double TrainTemperature { get; set; } = 1.0;
    public double ValTemperature { get; set; } = 0.0;

    // Upstream di fallback quando il modello richiesto non è registrato via POST /models.
    public DefaultProxyOptions DefaultProxy { get; set; } = new();

    public int MaxEventsPerAttempt { get; set; } = 10_000;
    public int MaxCapturedResponseBytes { get; set; } = 4 * 1024 * 1024;
    public int PauseDrainTimeoutSeconds { get; set; } = 120;
    public int UpstreamTimeoutSeconds { get; set; } = 600;

    public LocalControllerOptions Controller { get; set; } = new();
}

public sealed class DefaultProxyOptions
{
    // Deve coincidere con il campo "model" che manda l'agente (in verl: actor_rollout_ref.model.path).
    public string? ModelName { get; set; }
    // Base OpenAI-compatibile comprensiva di /v1, es. http://localhost:8000/v1.
    public string? Endpoint { get; set; }
    // Chiave dell'upstream (opzionale). La chiave del gateway non viene mai inoltrata.
    public string? ApiKey { get; set; }
}

public sealed class LocalControllerOptions
{
    public bool Enabled { get; set; }
    public double PollIntervalSeconds { get; set; } = 2;
    public int MaxConcurrent { get; set; } = 4;
    // URL con cui gli agenti raggiungono il gateway, es. http://localhost:5294.
    public string? PublicBaseUrl { get; set; }
    // Allowlist: config.local.agent_class di un rollout sceglie una di queste voci, mai un comando arbitrario.
    public Dictionary<string, AgentCommand> Agents { get; set; } = [];
    // Variabili del server che l'agente eredita (oltre a quelle di base). Tutto il resto, segreti compresi, resta fuori.
    public List<string> PassThroughEnvironment { get; set; } = [];
}

public sealed class AgentCommand
{
    public string Command { get; set; } = "";
    public List<string> Arguments { get; set; } = [];
    public string? WorkingDirectory { get; set; }
}
