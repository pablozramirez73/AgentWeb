using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

using static AgentWeb.Shared.Lang;

namespace AgentWeb.Shared.Agents;

// Agente di AgentWeb: nome (da @menzionare), scopo (system prompt), come è raggiungibile e l'LLM che lo fa girare.
public sealed class LocalAgentConfig
{
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public string Prompt { get; set; } = ""; // lo scopo dell'agente: diventa il suo system prompt
    // Testo pubblico per la Agent Card A2A (/a2a/<nome>): non è il prompt e non lo rivela. Vuoto: etichetta generica.
    public string PublicDescription { get; set; } = "";
    // Competenze pubbliche, una per voce (es. "Revisione di codice"): diventano le skill della Agent Card, per chi sceglie a chi chiedere.
    public List<string> PublicSkills { get; set; } = [];
    public string Protocol { get; set; } = AgentProtocols.Internal;
    public LlmProviderConfig Llm { get; set; } = new();
    // Limiti di ogni suo lavoro (AgentWeb.Web/AgentLimits): minuti e token massimi, deleghe comprese. 0 = default del server.
    public int TimeoutMinutes { get; set; }
    public long TokenBudget { get; set; }
    // Strumenti consentiti: gruppi nativi (AgentTools) e server MCP come "mcp:<nome>". null = impostazioni precedenti (vedi Normalize).
    public List<string>? Tools { get; set; }

    public bool Can(string tool) => Tools?.Contains(tool, StringComparer.OrdinalIgnoreCase) == true;

    // Diritti sui file della sua cartella sul server (AgentFiles): salvati con l'agente, nello stesso file e nella stessa scrittura.
    public List<FileRule> Files { get; set; } = [];

    // Utente sul cui computer gira l'agente (LLM "daemon"), altrimenti null.
    [JsonIgnore] public string? DaemonOwner => Llm.Kind == LlmKinds.Daemon ? Llm.Url.Trim() : null;

    // Solo per leggere le impostazioni della versione con i provider separati (vedi AgentSettings.Normalize).
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Provider { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Model { get; set; }
}

// Diritto di un agente su una parte della sua cartella. Path relativo alla cartella: * = un livello, ** = qualsiasi
// profondità; un percorso senza * vale anche per tutto ciò che contiene (docs = docs e docs/**).
public sealed class FileRule
{
    public string Path { get; set; } = "";
    public bool Read { get; set; }
    public bool Write { get; set; }
    public bool Execute { get; set; }

    public override string ToString() => $"{Path}={(Read ? "r" : "")}{(Write ? "w" : "")}{(Execute ? "x" : "")}";

    // Relativo e dentro la cartella: niente assoluti, "..", \ o : (unità Windows).
    public static bool IsValidPath(string p) =>
        p.Length is > 0 and <= 260 && !p.StartsWith('/') && !p.Contains('\\') && !p.Contains(':') && !p.Any(char.IsControl)
        && p.Split('/').All(s => s != "..");

    // Formato testuale per MCP: "docs/**=r; out/**=rw; run.sh=x".
    public static List<FileRule> ParseList(string text) =>
        [.. text.Split([';', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(Parse)];

    static FileRule Parse(string s)
    {
        var eq = s.LastIndexOf('=');
        var flags = eq < 0 ? "" : s[(eq + 1)..].Trim().ToLowerInvariant();
        if (eq <= 0 || flags.Length == 0 || flags.Any(c => c is not ('r' or 'w' or 'x'))) throw new FormatException(T("val.fileRule", s));
        return new() { Path = s[..eq].Trim(), Read = flags.Contains('r'), Write = flags.Contains('w'), Execute = flags.Contains('x') };
    }
}

// Gruppi di strumenti nativi che un agente può usare (si scelgono nella sua scheda, insieme ai server MCP).
public static class AgentTools
{
    public const string Collaborate = "collaborate", ReadChannel = "workspace.read", WriteChannel = "workspace.write",
        Ask = "workspace.ask", Web = "web.fetch", Memory = "memory", McpPrefix = "mcp:";

    // Proprietà, non campi statici: le etichette seguono la lingua scelta all'avvio.
    public static (string Id, string Label, string Help)[] Native =>
    [
        (Collaborate, T("tools.collaborate"), T("tools.collaborate.help")),
        (ReadChannel, T("tools.read"), "read_channel, search_messages, list_tasks."),
        (WriteChannel, T("tools.write"), T("tools.write.help")),
        (Ask, T("tools.ask"), T("tools.ask.help")),
        (Web, T("tools.web"), T("tools.web.help")),
        (Memory, T("tools.memory"), T("tools.memory.help")),
    ];

    public static readonly List<string> Defaults = [Collaborate, ReadChannel, Ask, Memory];
}

// Come un agente è raggiungibile. Tra loro gli agenti di AgentWeb collaborano sempre (deleghe con ask_agent e canali).
public static class AgentProtocols
{
    public const string Internal = "internal", A2A = "a2a", Mcp = "mcp";

    public static (string Value, string Label, string Help)[] All =>
    [
        (Internal, T("protocol.internal"), T("protocol.internal.help")),
        (A2A, "A2A", T("protocol.a2a.help")),
        (Mcp, "MCP", T("protocol.mcp.help")),
    ];
}

// Tipi di provider: quelli Ollama differiscono solo per URL e chiave, ma li distinguiamo per guidare chi configura.
public static class LlmKinds
{
    public const string OllamaLocal = "ollama-local", OllamaRemote = "ollama-remote", OllamaCloud = "ollama-cloud",
        OpenAI = "openai", Anthropic = "anthropic",
        Daemon = "daemon"; // sul computer di un utente: Url = l'utente (email), DefaultModel = il runtime del suo daemon

    public static (string Kind, string Label, string DefaultUrl, bool NeedsKey)[] All =>
    [
        (OllamaLocal, T("llmKind.ollamaLocal"), "http://localhost:11434", false),
        (OllamaRemote, T("llmKind.ollamaRemote"), "http://server:11434", false),
        (OllamaCloud, "Ollama Cloud", "https://ollama.com", true),
        (OpenAI, T("llmKind.openai"), "https://api.openai.com/v1", true),
        (Anthropic, "Anthropic (Claude)", "https://api.anthropic.com", true),
        (Daemon, T("llmKind.daemon"), "", false),
    ];

    public static bool IsOllama(string kind) => kind is OllamaLocal or OllamaRemote or OllamaCloud;
}

// Un endpoint LLM. shortcut: la chiave API è salvata in chiaro in agentsettings.json (come i token A2A), letta solo dagli admin.
public sealed class LlmProviderConfig
{
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public string Kind { get; set; } = LlmKinds.OllamaLocal;
    public string Url { get; set; } = "http://localhost:11434";
    public string ApiKey { get; set; } = "";
    public string DefaultModel { get; set; } = ""; // il modello scelto (dalla lista caricata con "Carica modelli" o scritto a mano)
}

public sealed class McpServerConfig
{
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public string Transport { get; set; } = "http"; // "http" | "stdio"
    public string Url { get; set; } = "";
    public string Command { get; set; } = "";
    public string Arguments { get; set; } = "";
    public string Headers { get; set; } = ""; // una per riga: "Chiave: Valore"
    // Fidato (lo decide un admin): i suoi strumenti partono senza la card di approvazione, anche nei sotto-compiti in parallelo
    // di un workflow, dove una card non si può chiedere. Per server di sola lettura (es. lettura del codice di un repo).
    public bool Trusted { get; set; }
}

public sealed class A2AAgentConfig
{
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public string Url { get; set; } = ""; // base URL: la card è in /.well-known/agent-card.json
    public string BearerToken { get; set; } = "";
}

public sealed partial class AgentSettings
{
    public List<LocalAgentConfig> LocalAgents { get; set; } =
    [
        new() { Name = T("defaults.architect"), Prompt = T("defaults.architect.prompt") },
        new() { Name = T("defaults.critic"), Prompt = T("defaults.critic.prompt") },
    ];
    public List<McpServerConfig> McpServers { get; set; } = [];
    public List<A2AAgentConfig> A2AAgents { get; set; } = [];

    // Solo lettura delle impostazioni precedenti (provider separati): Normalize li porta dentro gli agenti.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public List<LlmProviderConfig>? Providers { get; set; }

    // Ogni agente deve avere il suo LLM: dal vecchio provider scelto, altrimenti (solo se è ancora Ollama locale) il modello di default.
    // Un tipo scelto dall'utente non si cambia mai: senza modello resta così e la validazione chiede di sceglierlo.
    public AgentSettings Normalize(string defaultOllamaUrl, string defaultModel)
    {
        foreach (var a in LocalAgents)
        {
            if (string.IsNullOrWhiteSpace(a.Llm.DefaultModel))
            {
                var legacy = Providers?.FirstOrDefault(p => p.Enabled && (string.IsNullOrWhiteSpace(a.Provider) || p.Name.Equals(a.Provider, StringComparison.OrdinalIgnoreCase)));
                if (legacy is not null)
                    a.Llm = new LlmProviderConfig { Kind = legacy.Kind, Url = legacy.Url, ApiKey = legacy.ApiKey, DefaultModel = string.IsNullOrWhiteSpace(a.Model) ? legacy.DefaultModel : a.Model };
                else if (a.Llm.Kind == LlmKinds.OllamaLocal)
                {
                    a.Llm.DefaultModel = string.IsNullOrWhiteSpace(a.Model) ? defaultModel : a.Model;
                    if (a.Llm.Url is "" or "http://localhost:11434") a.Llm.Url = defaultOllamaUrl;
                }
            }
            a.Llm.Name = a.Name;
            // Agenti salvati prima dei permessi: tengono ciò che avevano (collaborazione e tutti i server MCP) più lettura e memoria.
            a.Files ??= []; // agenti salvati prima dei diritti sui file, o file modificato a mano
            a.PublicSkills = [.. (a.PublicSkills ?? []).OfType<string>().Select(k => k.Trim()).Where(k => k.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)];
            a.Tools ??= [.. AgentTools.Defaults, .. McpServers.Select(m => AgentTools.McpPrefix + m.Name)];
            if (AgentProtocols.All.All(p => p.Value != a.Protocol)) a.Protocol = AgentProtocols.Internal;
            a.Provider = null;
            a.Model = null;
        }
        Providers = null;
        return ClearUnsupportedLimits();
    }

    // Un daemon non riporta i token: un budget non si potrebbe rispettare. Si toglie alla lettura e al salvataggio
    // (es. agente passato a daemon con un budget già scritto), invece di bloccare il salvataggio di tutte le impostazioni.
    public AgentSettings ClearUnsupportedLimits()
    {
        foreach (var a in LocalAgents.Where(a => a.DaemonOwner is not null)) a.TokenBudget = 0;
        return this;
    }

    public LocalAgentConfig? FindLocal(string name) =>
        LocalAgents.FirstOrDefault(a => a.Enabled && a.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    public List<string> Validate(bool allowStdio, bool allowExecute = false) =>
        ValidateDetailed(allowStdio, allowExecute).Select(e => e.Message).ToList();

    public List<AgentValidationError> ValidateDetailed(bool allowStdio, bool allowExecute = false)
    {
        var errors = new List<AgentValidationError>();
        void Add(string message, string? field = null, params object[] targets) =>
            errors.Add(new AgentValidationError(message, field, targets));

        foreach (var a in LocalAgents.Where(a => a.Enabled))
        {
            var p = a.Llm;
            if (LlmKinds.All.All(k => k.Kind != p.Kind)) Add(T("val.llmKind", a.Name, p.Kind), "llm-kind", a);
            if (p.Kind == LlmKinds.Daemon ? !p.Url.Contains('@') : !IsHttpUrl(p.Url))
                Add(T(p.Kind == LlmKinds.Daemon ? "val.daemonUser" : "val.llmUrl", a.Name), "llm-url", a);
            if (p.Kind is LlmKinds.OllamaCloud or LlmKinds.Anthropic && string.IsNullOrWhiteSpace(p.ApiKey))
                Add(T("val.apiKey", a.Name), "llm-apikey", a);
            if (string.IsNullOrWhiteSpace(p.DefaultModel)) Add(T("val.model", a.Name), "llm-model", a);
            if (AgentProtocols.All.All(x => x.Value != a.Protocol)) Add(T("val.protocol", a.Name, a.Protocol), "protocol", a);
            if (a.TimeoutMinutes is < 0 or > MaxTimeoutMinutes) Add(T("val.timeout", a.Name, MaxTimeoutMinutes), "timeout", a);
            var skills = (a.PublicSkills ?? []).Select(k => k?.Trim() ?? "").Where(k => k.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList(); // come le salva Normalize
            if (skills.Count > MaxPublicSkills || skills.Any(k => k.Length > 80)) Add(T("val.publicSkills", a.Name, MaxPublicSkills, 80), "public-skills", a);
            if (a.TokenBudget < 0) Add(T("val.tokenBudget", a.Name), "token-budget", a);
            foreach (var t in a.Tools ?? [])
            {
                if (t.StartsWith(AgentTools.McpPrefix) ? McpServers.All(m => !m.Name.Equals(t[AgentTools.McpPrefix.Length..], StringComparison.OrdinalIgnoreCase))
                                                       : AgentTools.Native.All(n => n.Id != t))
                    Add(T("val.tool", a.Name, t), "tools", a);
            }
            a.Files ??= []; // corpo di una PUT con "Files": null
            if (a.Files.Count > 0 && a.DaemonOwner is not null) Add(T("val.filesDaemon", a.Name), "files", a);
            foreach (var r in a.Files)
            {
                if (!FileRule.IsValidPath(r.Path ?? "")) Add(T("val.filePath", a.Name, r.Path), "file-path", r);
                else if (!(r.Read || r.Write || r.Execute)) Add(T("val.fileFlags", a.Name, r.Path), "file-path", r);
                if (r.Execute && !allowExecute) Add(T("val.fileExecute", a.Name, r.Path), "file-path", r);
            }
        }
        void Names(IEnumerable<(object Target, string Name)> items, string kind)
        {
            var list = items.ToList();
            foreach (var item in list.Where(x => string.IsNullOrWhiteSpace(x.Name)))
                Add(T("val.nameRequired", kind), "name", item.Target);
            foreach (var d in list.Where(x => !string.IsNullOrWhiteSpace(x.Name)).GroupBy(x => x.Name.Trim(), StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
                Add(T("val.nameDuplicate", kind, d.Key), "name", d.Select(x => x.Target).ToArray());
        }
        Names(McpServers.Select(s => ((object)s, s.Name)), "MCP");
        // Agenti locali e A2A condividono i nomi: sono quelli che si @menzionano nei canali.
        var allAgents = LocalAgents.Select(a => ((object)a, a.Name)).Concat(A2AAgents.Select(a => ((object)a, a.Name))).ToList();
        Names(allAgents, T("settings.agents"));
        foreach (var (target, n) in allAgents.Where(x => !string.IsNullOrWhiteSpace(x.Name) && !AgentName().IsMatch(x.Name)))
            Add(T("val.agentName", n, n.Replace(" ", "")), "name", target);
        foreach (var a in LocalAgents.Where(a => string.IsNullOrWhiteSpace(a.Prompt)))
            Add(T("val.prompt", a.Name), "prompt", a);

        foreach (var s in McpServers)
        {
            if (s.Transport == "stdio")
            {
                if (!allowStdio) Add(T("val.stdio", s.Name), "transport", s);
                if (string.IsNullOrWhiteSpace(s.Command)) Add(T("val.command", s.Name), "command", s);
            }
            else if (!IsHttpUrl(s.Url)) Add(T("val.url", "MCP", s.Name), "url", s);

            foreach (var line in HeaderLines(s.Headers).Where(l => !l.Contains(':')))
                Add(T("val.header", s.Name, line), "headers", s);
        }
        foreach (var a in A2AAgents.Where(a => !IsHttpUrl(a.Url)))
            Add(T("val.url", "A2A", a.Name), "url", a);
        return errors;
    }

    public const int MaxTimeoutMinutes = 24 * 60, MaxPublicSkills = 10;

    public static IEnumerable<string> HeaderLines(string headers) =>
        headers.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public IEnumerable<string> EnabledAgentNames() =>
        LocalAgents.Where(a => a.Enabled).Select(a => a.Name).Concat(A2AAgents.Where(a => a.Enabled).Select(a => a.Name));

    [GeneratedRegex(@"^[\p{L}\p{N}_-]+$")]
    private static partial Regex AgentName();

    static bool IsHttpUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps);
}


public sealed record AgentValidationError(string Message, string? Field = null, IReadOnlyList<object>? Targets = null)
{
    public bool Matches(object target, string field) =>
        string.Equals(Field, field, StringComparison.Ordinal) && Targets?.Contains(target) == true;
}

public sealed record AgentSettingsView(AgentSettings Settings, bool AllowStdio, bool AllowExecute = false);

// Implementata in locale dal server web e via HTTP dall'app MAUI: le pagine non sanno dove gira la logica.
public interface IAgentSettingsService
{
    Task<AgentSettingsView> GetAsync(CancellationToken ct = default);
    Task SaveAsync(AgentSettings settings, CancellationToken ct = default); // InvalidOperationException se non valida
    Task<string> TestMcpAsync(McpServerConfig server, CancellationToken ct = default);
    Task<string> TestLlmAsync(LlmProviderConfig provider, CancellationToken ct = default); // risposta breve del modello
    Task<List<string>> ListModelsAsync(LlmProviderConfig provider, CancellationToken ct = default); // "Carica modelli"
    Task<string> TestA2AAsync(A2AAgentConfig agent, CancellationToken ct = default);
}
