namespace AgentWeb.Web.Lightning;

// Sezione "Lightning" della configurazione: rispecchia config/server.yaml e config/controller.yaml dell'originale.
// Disattivata di default: senza Enabled=true nessuna rotta /agl viene mappata.
public sealed class LightningOptions
{
    public const string Section = "Lightning";

    public bool Enabled { get; set; }

    // Chiave unica di server (Authorization: Bearer <key> o x-api-key). Vuota = autenticazione disattivata (solo sviluppo).
    // In produzione: variabile d'ambiente Lightning__Key, mai nei file del repository.
    public string Key { get; set; } = "";

    public double UpstreamTimeoutSeconds { get; set; } = 300;
    // Ritenti verso l'upstream su timeout, errori di trasporto, 408/409/429 e 5xx, con backoff esponenziale e jitter.
    public int UpstreamMaxAttempts { get; set; } = 6;
    public double UpstreamRetryBaseSeconds { get; set; } = 0.5;
    public double UpstreamRetryCapSeconds { get; set; } = 8;

    public DefaultProxyOptions DefaultProxy { get; set; } = new();

    // Estensione: tetto agli eventi per attempt, per non esaurire la memoria (l'originale non ne ha).
    public int MaxEventsPerAttempt { get; set; } = 10_000;

    public LocalControllerOptions Controller { get; set; } = new();
}

public sealed class DefaultProxyOptions
{
    // Il proxy instrada sempre su questo modello (il campo "model" dell'agente viene sovrascritto):
    // deve coincidere con il nome registrato dal trainer via POST /api/models (in verl: actor_rollout_ref.model.path).
    public string ModelName { get; set; } = "Qwen/Qwen2.5-7B-Instruct";
    public bool IncludeLogProbs { get; set; } = true;
    public bool IncludeRoutedExperts { get; set; }
    public ScoreCenteringOptions ScoreCentering { get; set; } = new();
    public SamplingOptions Train { get; set; } = new() { Temperature = 1 };
    public SamplingOptions Val { get; set; } = new() { Temperature = 0.7 };

    // Estensioni: upstream usato quando nessun server è registrato per ModelName, con la sua chiave opzionale.
    // La chiave del gateway non viene mai inoltrata all'upstream.
    public string? Endpoint { get; set; }
    public string? ApiKey { get; set; }
}

public sealed class SamplingOptions
{
    public double Temperature { get; set; }
    public double? TopP { get; set; }
    public int? TopK { get; set; }
    public double? MinP { get; set; }
}

public sealed class ScoreCenteringOptions
{
    public bool Enabled { get; set; }
    public int TopLogprobsNum { get; set; } = 128;
}

public sealed class LocalControllerOptions
{
    public bool Enabled { get; set; }
    public double PollIntervalSeconds { get; set; } = 10;
    public int MaximumSize { get; set; } = 50;
    // URL con cui gli agenti raggiungono il gateway, es. http://localhost:5294 (agl_server.agent_url dell'originale).
    public string? PublicBaseUrl { get; set; }

    // Allowlist dei comandi: config.local.agent_class di un rollout sceglie una di queste voci per nome.
    public Dictionary<string, AgentCommand> Agents { get; set; } = [];

    // Compatibilità con gli agenti Python dell'originale ("modulo:Classe", eseguiti col worker di agentlightning):
    // attiva solo se PythonExecutable è impostato e agent_class inizia con uno dei moduli ammessi.
    public string? PythonExecutable { get; set; }
    public List<string> AllowedAgentModules { get; set; } = [];

    // Variabili del server che l'agente eredita oltre a quelle di base. Tutto il resto, segreti compresi, resta fuori.
    public List<string> PassThroughEnvironment { get; set; } = [];
}

public sealed class AgentCommand
{
    public string Command { get; set; } = "";
    public List<string> Arguments { get; set; } = [];
    public string? WorkingDirectory { get; set; }
}
