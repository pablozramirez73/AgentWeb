using AgentWeb.Shared.Agents;
using AgentWeb.Shared.Workspace;

using static AgentWeb.Shared.Lang;

namespace AgentWeb.Web;

// Orchestratore di audit di AgentWeb: un flusso a quattro passi con tre revisori (difetti, sicurezza, performance) e un
// coordinatore che compone il verdetto dai loro risultati. Si crea da sé: alla prima chiamata aggiunge gli agenti che
// mancano (con il modello scelto in configurazione, Audit:Llm), salva il flusso, mette tutti nel canale e avvia l'audit.
// Idempotente: richiamarlo sullo stesso canale riavvia un nuovo audit con gli stessi agenti e lo stesso flusso.
public sealed class AuditTeam(AgentSettingsStore settings, FlowStore flows, WorkspaceStore ws, IConfiguration config, ILogger<AuditTeam> log)
{
    public const string Lead = "audit-lead", Bugs = "bug-auditor", Security = "security-auditor", Performance = "performance-auditor";
    public const string FlowName = "audit-completo";
    // Due primi audit insieme (stessa replica): uno alla volta prepara squadra e flusso, l'altro trova tutto già pronto.
    // Le impostazioni sono protette da AgentSettingsStore.Update; questo gate serve al flusso (un solo "audit-completo").
    readonly SemaphoreSlim setup = new(1, 1);

    // Nell'ordine del flusso: prima i tre revisori (indipendenti), poi il coordinatore che li legge.
    static readonly (string Name, string PromptKey)[] Members =
    [
        (Bugs, "audit.agent.bugs.prompt"),
        (Security, "audit.agent.security.prompt"),
        (Performance, "audit.agent.performance.prompt"),
        (Lead, "audit.agent.lead.prompt"),
    ];

    // isAdmin: creare gli agenti scrive la configurazione globale (agentsettings.json), come /api/settings e il tool MCP
    // create_agents: solo un admin. Chi non lo è può avviare audit soltanto quando la squadra esiste già.
    public async Task<AuditRunDto> StartAsync(int channelId, string user, bool isAdmin, string target, CancellationToken ct = default)
    {
        target = (target ?? "").Trim();
        if (target.Length == 0) throw new ArgumentException(T("audit.targetRequired"));
        if (target.Length > PlanRules.MaxInput) throw new ArgumentException(T("field.tooLong", T("audit.target"), PlanRules.MaxInput));
        // Gli agenti vanno aggiunti al canale: lo può fare solo chi lo ha creato. Si controlla prima di toccare la configurazione.
        await ws.EnsureChannelOwnerAsync(channelId, user);
        List<string> names;
        FlowDto flow;
        await setup.WaitAsync(ct);
        try
        {
            names = EnsureAgents(isAdmin);
            // I passi eseguiti sono sempre questi, non quelli salvati: i flussi sono globali e chiunque li modifica,
            // e chi riscrivesse "audit-completo" sceglierebbe agenti e istruzioni dell'audit degli altri.
            flow = await EnsureFlowAsync(user, ct) with { Steps = Steps() };
        }
        finally { setup.Release(); }
        foreach (var n in names) await ws.AddChannelAgentAsync(channelId, user, n);
        var root = await ws.StartFlowAsync(channelId, user, flow, target);
        log.LogInformation("Audit avviato nel canale {Channel} come task #{Task} ({Agents})", channelId, root.Id, string.Join(", ", names));
        return new(channelId, root.Id, flow.Name, names);
    }

    // Crea gli agenti mancanti e restituisce tutti e quattro i nomi (anche quelli già configurati, che si lasciano com'erano).
    // Tutto dentro settings.Update: si legge la versione corrente e si scrive sotto lo stesso lock di ogni altro salvataggio,
    // così un admin che salva le impostazioni nel frattempo non perde le sue modifiche (e nemmeno un altro audit).
    List<string> EnsureAgents(bool isAdmin)
    {
        var added = new List<string>();
        settings.Update(s => AddMissing(s, isAdmin, added));
        if (added.Count > 0) log.LogInformation("Agenti di audit creati: {Agents}", string.Join(", ", added));
        return [.. Members.Select(m => m.Name)];
    }

    bool AddMissing(AgentSettings s, bool isAdmin, List<string> added)
    {
        // Prima di toccare il canale: un omonimo disabilitato non si ricrea (il nome è occupato) né si riabilita da qui
        // (l'ha spento un admin), e AddChannelAgentAsync lo rifiuterebbe dopo aver già aggiunto gli altri al canale.
        // Un omonimo abilitato, invece, è una scelta di un admin (solo loro scrivono gli agenti) e si usa com'è.
        if (Members.Select(m => s.LocalAgents.FirstOrDefault(a => a.Name.Equals(m.Name, StringComparison.OrdinalIgnoreCase)))
            .FirstOrDefault(a => a is { Enabled: false }) is { } off)
            throw new ArgumentException(T("audit.agentDisabled", off.Name));
        // Senza i permessi per crearli, la squadra deve esserci già tutta.
        if (!isAdmin && Members.Any(m => !s.LocalAgents.Any(a => a.Name.Equals(m.Name, StringComparison.OrdinalIgnoreCase))))
            throw new UnauthorizedAccessException(T("audit.adminFirst"));
        LlmProviderConfig? llm = null;
        foreach (var (name, promptKey) in Members)
        {
            if (s.LocalAgents.Any(a => a.Name.Equals(name, StringComparison.OrdinalIgnoreCase))) continue;
            llm ??= ConfiguredLlm();
            s.LocalAgents.Add(new LocalAgentConfig
            {
                Name = name,
                Prompt = T(promptKey),
                Tools = [AgentTools.Collaborate, AgentTools.ReadChannel, AgentTools.Memory, AgentTools.Web],
                Llm = new LlmProviderConfig { Kind = llm.Kind, Url = llm.Url, ApiKey = llm.ApiKey, DefaultModel = llm.DefaultModel },
            });
            added.Add(name);
        }
        if (added.Count == 0) return false;
        // Save rivaluta tutto il file: si distingue l'errore dei revisori nuovi (Audit:Llm) da quello di un agente che era
        // già invalido, invece di attribuire tutto ad Audit:Llm. In entrambi i casi 400 e file intatto (non un 500).
        var errors = s.ClearUnsupportedLimits().Validate(settings.AllowStdio, settings.AllowExecute);
        var ours = errors.Where(e => added.Any(n => e.Contains(n, StringComparison.OrdinalIgnoreCase))).ToList();
        var others = errors.Except(ours).ToList();
        // Entrambi i messaggi quando sbagliano sia Audit:Llm sia un agente già presente: chi corregge uno solo non deve
        // scoprire l'altro al tentativo successivo.
        var why = new List<string>();
        if (ours.Count > 0) why.Add(T("audit.llmInvalid", string.Join(" ", ours)));
        if (others.Count > 0) why.Add(T("audit.settingsInvalid", string.Join(" ", others)));
        if (why.Count > 0) throw new ArgumentException(string.Join(" ", why));
        return true;
    }

    // L'LLM degli agenti nuovi si sceglie in configurazione (Audit:Llm:Kind, Url, ApiKey, DefaultModel; ApiKey da variabile
    // d'ambiente, mai nel repo). Niente indovinare dagli agenti esistenti: si userebbero chiave e quota di un altro agente,
    // o il daemon di un utente, che si troverebbe a eseguire sul suo computer bersagli scelti da altri. Mai un daemon.
    LlmProviderConfig ConfiguredLlm()
    {
        var llm = config.GetSection("Audit:Llm").Get<LlmProviderConfig>();
        if (llm is null || string.IsNullOrWhiteSpace(llm.Kind) || string.IsNullOrWhiteSpace(llm.DefaultModel))
            throw new ArgumentException(T("audit.llmMissing"));
        if (llm.Kind == LlmKinds.Daemon) throw new ArgumentException(T("audit.llmDaemon"));
        return llm;
    }

    async Task<FlowDto> EnsureFlowAsync(string user, CancellationToken ct)
    {
        try { return await flows.FindAsync(FlowName, ct); }
        catch (KeyNotFoundException) { } // primo audit su questa installazione
        FlowDto flow;
        try { flow = await flows.SaveAsync(null, new SaveFlowRequest(FlowName, T("audit.flow.description"), Steps()), user, ct); }
        catch (FlowNameTakenException)
        {
            // Salvato nello stesso istante da un'altra replica (il gate vale per una sola): si usa quello.
            if (await TryFindFlowAsync(ct) is { } other) return other;
            throw;
        }
        log.LogInformation("Flusso {Flow} creato con {Steps} passi", flow.Name, flow.Steps.Count);
        return flow;
    }

    // Il flusso dell'audit: tre revisori indipendenti, poi il verdetto che li legge.
    static List<PlanStepDto> Steps() =>
    [
        new(T("audit.step.bugs.title"), T("audit.step.bugs.description"), Bugs),
        new(T("audit.step.security.title"), T("audit.step.security.description"), Security),
        new(T("audit.step.performance.title"), T("audit.step.performance.description"), Performance),
        new(T("audit.step.verdict.title"), T("audit.step.verdict.description"), Lead, [1, 2, 3]),
    ];

    async Task<FlowDto?> TryFindFlowAsync(CancellationToken ct)
    {
        try { return await flows.FindAsync(FlowName, ct); }
        catch (KeyNotFoundException) { return null; }
    }
}
