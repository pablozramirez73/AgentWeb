using System.Text.Json;
using AgentWeb.Shared.Agents;

using static AgentWeb.Shared.Lang;

namespace AgentWeb.Web;

// shortcut: file JSON in chiaro (token inclusi) nella content root; per produzione passare a user-secrets/Key Vault.
public sealed class AgentSettingsStore(IWebHostEnvironment env, IConfiguration config, DaemonBroker daemons, AgentIcons icons) : IAgentSettingsService
{
    static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    readonly string path = config["AgentSettings:Path"] ?? Path.Combine(env.ContentRootPath, "agentsettings.json");
    readonly Lock gate = new();
    string? cached; // testo del file: rileggerlo a ogni job serializzava gli agenti in parallelo sul lock
    DateTime cachedAt; // ora di modifica del file letto: se cambia (altra replica, modifica a mano) si rilegge

    string? Text()
    {
        lock (gate)
        {
            var stamp = File.GetLastWriteTimeUtc(path); // stat economico; file assente = data fissa del 1601
            if (cached is null || stamp != cachedAt) { cached = File.Exists(path) ? File.ReadAllText(path) : null; cachedAt = stamp; }
            return cached;
        }
    }

    public bool AllowStdio => env.IsDevelopment(); // stdio esegue comandi sul server: mai esporlo fuori da Development

    // Cartelle degli agenti accanto a agentsettings.json (sul VPS il volume /data). L'esecuzione di file va accesa a mano:
    // un file eseguito gira con l'utente del server e può leggere quello che legge il server.
    public string FilesRoot => Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, "agentfiles");
    public bool AllowExecute => config.GetValue<bool>("AgentFiles:AllowExecute");

    // Restituisce sempre una copia: le modifiche nella UI non toccano la config attiva finché non si salva.
    public AgentSettings Get()
    {
        var s = Text() is { } text ? JsonSerializer.Deserialize<AgentSettings>(text) ?? new() : new(); // copia nuova a ogni chiamata
        // Ogni agente ha il suo LLM; le impostazioni precedenti (provider separati o solo Ollama) vengono convertite.
        s.Normalize(config["Ollama:Url"] ?? "http://localhost:11434", config["Ollama:Model"] ?? "gemma4:e4b-mlx");
        return s;
    }

    public void Save(AgentSettings settings)
    {
        var errors = settings.ClearUnsupportedLimits().Validate(AllowStdio, AllowExecute);
        if (errors.Count > 0) throw new InvalidOperationException(string.Join(" ", errors));
        lock (gate)
        {
            // Prima le cartelle, poi il file: se una cartella non si crea, agente e diritti non vengono salvati.
            foreach (var a in settings.LocalAgents.Where(a => a.Files.Count > 0)) Directory.CreateDirectory(AgentFiles.DirFor(FilesRoot, a.Name));
            var tmp = path + ".tmp";
            var text = JsonSerializer.Serialize(settings, Json);
            File.WriteAllText(tmp, text);
            File.Move(tmp, path, overwrite: true); // scrittura atomica: niente file troncato se il processo cade
            cached = text;
            cachedAt = File.GetLastWriteTimeUtc(path);
        }
        icons.For(settings.LocalAgents.Where(a => a.Enabled)); // agenti nuovi: l'icona si disegna subito, in background
    }

    // Leggi-modifica-scrivi sotto lo stesso gate di Save: chi cambia un pezzo (un agente, un peer A2A) non sovrascrive
    // ciò che un altro ha salvato nel frattempo, perché legge la versione aggiornata e scrive prima che altri possano farlo.
    // mutate riceve una copia fresca e deve essere breve e sincrona (gira sotto lock); true = salva, false = niente da fare.
    // Un'eccezione di mutate o della validazione lascia il file com'era. Vale per questa replica: tra repliche, l'ultima vince.
    public bool Update(Func<AgentSettings, bool> mutate)
    {
        lock (gate) // Lock è rientrante: Get (Text) e Save lo riprendono
        {
            var s = Get();
            if (!mutate(s)) return false;
            Save(s);
            return true;
        }
    }

    public Task<AgentSettingsView> GetAsync(CancellationToken ct = default) => Task.FromResult(new AgentSettingsView(Get(), AllowStdio, AllowExecute));

    public Task SaveAsync(AgentSettings settings, CancellationToken ct = default) { Save(settings); return Task.CompletedTask; }

    public Task<string> TestMcpAsync(McpServerConfig server, CancellationToken ct = default) => AgentConnections.TestMcpAsync(server, AllowStdio, ct);

    public Task<string> TestA2AAsync(A2AAgentConfig agent, CancellationToken ct = default) => AgentConnections.TestA2AAsync(agent, ct);

    public async Task<string> TestLlmAsync(LlmProviderConfig provider, CancellationToken ct = default) => provider.Kind != LlmKinds.Daemon
        ? await Explained(() => LlmClients.TestAsync(provider, ct), provider, ct)
        : await daemons.OffersAsync(provider.Url.Trim(), provider.DefaultModel)
            ? T("settings.daemonOk", provider.Url.Trim(), provider.DefaultModel)
            : throw new InvalidOperationException(T("settings.daemonMissing", provider.Url.Trim(), provider.DefaultModel));

    // Per un daemon i "modelli" sono i runtime che i suoi computer collegati offrono.
    public Task<List<string>> ListModelsAsync(LlmProviderConfig provider, CancellationToken ct = default) =>
        provider.Kind == LlmKinds.Daemon ? daemons.RuntimesAsync(provider.Url.Trim()) : Explained(() => LlmClients.ListModelsAsync(provider, ct), provider, ct);

    static async Task<T> Explained<T>(Func<Task<T>> call, LlmProviderConfig provider, CancellationToken ct)
    {
        try { return await call(); }
        catch (Exception e) when (!ct.IsCancellationRequested && e is HttpRequestException or TaskCanceledException or TimeoutException)
        { throw LlmClients.Explain(e, provider); }
    }
}
