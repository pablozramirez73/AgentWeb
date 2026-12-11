using System.Net.Http.Json;
using System.Text.Json;
using AgentWeb.Shared.Workspace;
using static AgentWeb.Shared.Lang;

namespace AgentWeb.Cli;

// `agentweb` — la stessa CLI per persone e agenti. Usa solo le API pubbliche del server con il token dell'utente:
// nessuna rotta riservata, stessa autorizzazione di web e app (ChannelVisibility, ruoli, sessioni revocabili).
public static class CliApp
{
    static string Help => T("cli.help");

    // Riassunto leggibile delle regole: quella eseguibile è Phase3AuthorizationTests.Matrix. Cambiando una regola, aggiornare entrambe.
    static string Manual => T("cli.manual");

    static readonly HashSet<string> Flags =["--json", "--private", "--password-stdin", "--help", "-h", "-v"];

    sealed record Args(List<string> Positional, Dictionary<string, string> Options, HashSet<string> Switches, Dictionary<string, List<string>> All)
    {
        public List<string> Many(string name) => All.GetValueOrDefault(name) ?? [];
        public bool Json => Switches.Contains("--json");
        public string? Opt(string name) => Options.GetValueOrDefault(name);
        public string At(int i, string what) => i < Positional.Count ? Positional[i] : throw new CliException(T("cli.missing", what), ExitCodes.Usage);
        public string Rest(int from, string what) => Positional.Count > from ? string.Join(' ', Positional.Skip(from)) : throw new CliException(T("cli.missing", what), ExitCodes.Usage);
    }

    // Ogni comando è un evento di log con id, nome (solo le parole del comando, mai gli argomenti: possono essere testo
    // dell'utente), codice d'uscita e durata.
    public static async Task<int> RunAsync(string[] argv, CliEnvironment env)
    {
        Args a;
        try { a = Parse(argv); env.Log = CreateLog(a, env); }
        catch (CliException ex) { env.Err.WriteLine(ex.Message); return ex.ExitCode; }
        using var scope = CliLog.Scope(CliLog.NewId());
        using var timed = env.Log.Time("cli", "command").With("command", CommandName(a))
            .With("version", typeof(CliApp).Assembly.GetName().Version?.ToString(3));
        try
        {
            var code = await RunCoreAsync(a, env);
            timed.With("exit", code);
            if (code != ExitCodes.Ok) timed.Level(CliLogLevel.Warn);
            return code;
        }
        catch (Exception ex) { timed.With("exit", "crash").Fail(ex); throw; }
    }

    // Solo parole di comando note: un comando sbagliato ("ciao mondo") non porta nel log quello che l'utente ha scritto.
    static readonly HashSet<string> Commands = ["login", "logout", "whoami", "sessions", "token", "2fa", "channel", "message", "task", "flow", "run",
        "a2a", "agent", "user", "daemon", "manual", "log", "audit"];
    static readonly HashSet<string> Verbs = ["list", "create", "send", "read", "reply", "thread", "search", "members", "invite", "done", "reopen", "approve",
        "show", "run", "save", "delete", "status", "setup", "enable", "disable", "revoke", "install", "uninstall", "path", "tail", "card", "start"];

    static string CommandName(Args a) => a.Positional.ElementAtOrDefault(0) switch
    {
        null => "help",
        var c when !Commands.Contains(c) => "unknown",
        var c => a.Positional.ElementAtOrDefault(1) is { } v && Verbs.Contains(v) ? $"{c} {v}" : c,
    };

    // --log-level / AGENTWEB_LOG_LEVEL (terminale; -v = debug), --log-file PATH|none / AGENTWEB_LOG_FILE,
    // --log-format text|json / AGENTWEB_LOG_FORMAT. Il file riceve sempre almeno info (e debug/trace se chiesti).
    static CliLog CreateLog(Args a, CliEnvironment env)
    {
        var console = a.Switches.Contains("-v") ? CliLogLevel.Debug : CliLogLevel.Off;
        if ((a.Opt("--log-level") ?? env.GetEnv("AGENTWEB_LOG_LEVEL")) is { Length: > 0 } text && !CliLog.TryParse(text, out console))
            throw new CliException(T("cli.badLogLevel", text), ExitCodes.Usage);
        var format = (a.Opt("--log-format") ?? env.GetEnv("AGENTWEB_LOG_FORMAT") ?? "text").Trim().ToLowerInvariant();
        if (format is not ("text" or "json")) throw new CliException(T("cli.badLogFormat", format), ExitCodes.Usage);
        var path = (a.Opt("--log-file") ?? env.GetEnv("AGENTWEB_LOG_FILE")) switch
        {
            "none" or "off" => null,
            { Length: > 0 } f => Path.GetFullPath(f),
            _ => CliLog.DefaultFile(env.ConfigDir),
        };
        var fileLevel = console is CliLogLevel.Trace or CliLogLevel.Debug ? console : CliLogLevel.Info;
        var log = new CliLog(fileLevel, path, console, env.Err, format == "json");
        if (log.FileError is { } why && a.Positional.FirstOrDefault() != "log") env.Err.WriteLine(T("cli.logFileUnavailable", path, why));
        return log;
    }

    // log path | log tail [--lines N] [--level LIVELLO] [--json]: senza server, legge il file di log locale.
    static int LogCommand(Args a, CliEnvironment env)
    {
        var path = env.Log.FilePath ?? throw new CliException(env.Log.FileError is { } why ? T("cli.logFileUnavailable", "", why).Trim() : T("cli.logDisabled"), ExitCodes.Usage);
        if (a.Positional.ElementAtOrDefault(1) == "path") { env.Out.WriteLine(path); return ExitCodes.Ok; }
        if (a.Positional.ElementAtOrDefault(1) != "tail") throw new CliException(T("cli.unknownCommand", string.Join(' ', a.Positional.Take(2))), ExitCodes.Usage);
        var lines = a.Opt("--lines") is { } n ? Int(n) : 50;
        var min = CliLogLevel.Trace;
        if (a.Opt("--level") is { } l && !CliLog.TryParse(l, out min)) throw new CliException(T("cli.badLogLevel", l), ExitCodes.Usage);
        var events = CliLog.Tail(path, Math.Clamp(lines, 1, 10_000), min);
        env.Out.WriteLine(events.Count == 0 ? T("cli.none") : string.Join('\n', a.Json ? events : events.Select(CliLog.Pretty)));
        return ExitCodes.Ok;
    }

    static async Task<int> RunCoreAsync(Args a, CliEnvironment env)
    {
        try
        {
            if (a.Positional.Count == 0 || a.Switches.Contains("--help") || a.Switches.Contains("-h"))
            {
                env.Out.WriteLine(Help);
                return a.Positional.Count == 0 && !a.Switches.Contains("--help") && !a.Switches.Contains("-h") ? ExitCodes.Usage : ExitCodes.Ok;
            }
            var command = string.Join(' ', a.Positional.Take(2));
            var store = new CredentialStore(env.ConfigDir);
            switch (a.Positional[0])
            {
                case "login": return await LoginAsync(a, env, store);
                case "logout": return await LogoutAsync(env, store);
                case "manual": env.Out.WriteLine(Manual); return ExitCodes.Ok;
                case "log": return LogCommand(a, env);
                case "daemon" when a.Positional.ElementAtOrDefault(1) is "install" or "uninstall": return Service(a, env);
            }
            if (command == "daemon") { Daemon.CheckOptions(a.Many("--runtime").Count, DaemonEnv(a), a.Opt("--as-user")); DaemonTimeout(a); }
            var api = Connect(env, store);
            return command switch
            {
                "whoami" or "whoami " => Print(env, a, await api.GetAsync<AccountInfo>("api/account/me"), i => $"{i.UserName}{(i.IsAdmin ? " (admin)" : "")}"),
                "sessions list" => Print(env, a, await api.GetAsync<List<SessionDto>>("api/account/sessions"),
                    l => Lines(l, s => $"{s.Id}  {s.Kind,-4} {s.CreatedAt.ToLocalTime():yyyy-MM-dd HH:mm}{(s.Current ? T("cli.thisSession") : "")}  {s.Device}")),
                "token create" => Print(env, a, await api.PostAsync<ApiTokenDto>("api/account/tokens", new NewApiTokenRequest(a.Rest(2, T("cli.arg.tokenName")))),
                    t => T("cli.tokenCreated", t.Name) + $"\n{t.Token}\n\nClaude Code:\n  claude mcp add --transport http agentweb {api.Server}mcp --header \"Authorization: Bearer {t.Token}\""
                        + "\n\n" + T("cli.tokenA2A", $"{api.Server}a2a/<{T("tokens.agentName")}>/.well-known/agent-card.json")),
                "2fa status" => Print(env, a, await api.GetAsync<TwoFactorDto>("api/account/2fa"), t => T(t.Enabled ? "cli.2fa.on" : "cli.2fa.off")),
                "2fa setup" => Print(env, a, await api.GetAsync<TwoFactorDto>("api/account/2fa"), t => t.Enabled ? T("cli.2fa.already") : T("cli.2fa.setup", t.SharedKey, t.AuthenticatorUri)),
                "2fa enable" => await Done(env, a, api.PostAsync("api/account/2fa/enable", new TwoFactorCodeRequest(a.At(2, T("cli.arg.code"))))),
                "2fa disable" => await Done(env, a, api.PostAsync("api/account/2fa/disable", new TwoFactorCodeRequest(a.At(2, T("cli.arg.code"))))),
                "sessions revoke" => await Done(env, a, api.PostAsync($"api/account/sessions/{Uri.EscapeDataString(a.At(2, T("cli.arg.sessionId")))}/revoke", null)),

                "channel list" => Print(env, a, await api.GetAsync<List<ChannelDto>>("api/workspace/channels"),
                    l => Lines(l, c => $"{c.Id,4}  {(c.IsPrivate ? "🔒" : "#")} {c.Name}{(c.Unread > 0 ? "  " + (c.Mentions > 0 ? T("cli.unreadMentions", c.Unread, c.Mentions) : T("cli.unread", c.Unread)) : "")}")),
                "channel read" => await MarkReadAsync(env, a, api),
                "channel create" => Print(env, a, await api.PostAsync<ChannelDto>("api/workspace/channels",
                    new NewChannelRequest(a.At(2, T("cli.arg.channelName")), a.Switches.Contains("--private"))), c => $"{c.Id}  {c.Name}"),
                "channel members" => Print(env, a, await api.GetAsync<List<string>>($"api/workspace/channels/{await ChannelAsync(api, a.At(2, T("cli.arg.channel")))}/members"),
                    l => l.Count == 0 ? T("cli.publicChannel") : string.Join('\n', l)),
                "channel invite" => await Done(env, a, api.PostAsync($"api/workspace/channels/{await ChannelAsync(api, a.At(2, T("cli.arg.channel")))}/members",
                    new { name = a.At(3, T("cli.arg.userEmail")) })),

                "message send" => await Done(env, a, api.PostAsync($"api/workspace/channels/{await ChannelAsync(api, a.At(2, T("cli.arg.channel")))}/messages",
                    new NewMessageRequest(a.Rest(3, T("cli.arg.text")), Guid.NewGuid().ToString("N")))),
                "message read" => await ReadMessagesAsync(env, a, api),
                "message reply" => await Done(env, a, api.PostAsync($"api/workspace/channels/{await ChannelAsync(api, a.At(2, T("cli.arg.channel")))}/messages",
                    new NewMessageRequest(a.Rest(4, T("cli.arg.text")), Guid.NewGuid().ToString("N"), Long(a.At(3, T("cli.arg.messageId")))))),
                "message thread" => Print(env, a, await api.GetAsync<List<MessageDto>>(
                    $"api/workspace/channels/{await ChannelAsync(api, a.At(2, T("cli.arg.channel")))}/messages/{Long(a.At(3, T("cli.arg.messageId")))}/thread"), MessageLines),
                "message search" => Print(env, a, await api.GetAsync<List<SearchHitDto>>($"api/workspace/search?q={Uri.EscapeDataString(a.Rest(2, T("cli.arg.searchText")))}"),
                    l => Lines(l, h => $"#{h.ChannelName} [{h.Message.Id}] {h.Message.At.ToLocalTime():yyyy-MM-dd HH:mm} {h.Message.Author}: {h.Message.Text}")),

                "task list" => Print(env, a, await api.GetAsync<List<TaskDto>>($"api/workspace/channels/{await ChannelAsync(api, a.At(2, T("cli.arg.channel")))}/tasks"),
                    l => Lines(l, TaskLine)),
                "task create" => Print(env, a, await api.PostAsync<TaskDto>($"api/workspace/channels/{await ChannelAsync(api, a.At(2, T("cli.arg.channel")))}/tasks",
                    new NewTaskRequest(a.Rest(3, T("cli.arg.title")), a.Opt("--description") ?? "", a.Opt("--assign") is "me" ? NewTaskRequest.Me : a.Opt("--assign"))),
                    t => $"#{t.Id} {t.Title}"),
                "task done" => await Done(env, a, api.PostAsync($"api/workspace/tasks/{Int(a.At(2, T("cli.arg.taskId")))}/status", new { status = WorkStatus.Done })),
                "task reopen" => await Done(env, a, api.PostAsync($"api/workspace/tasks/{Int(a.At(2, T("cli.arg.taskId")))}/status", new { status = WorkStatus.Todo })),
                // Un passo di piano "da approvare" passa da In attesa a Da fare: il server accetta solo se i passi prima sono fatti.
                "task approve" => await Done(env, a, api.PostAsync($"api/workspace/tasks/{Int(a.At(2, T("cli.arg.taskId")))}/status", new { status = WorkStatus.Todo })),

                "flow list" => Print(env, a, await api.GetAsync<List<FlowDto>>("api/workspace/flows"),
                    l => Lines(l, f => $"{f.Id,4}  {f.Name}  ({T("cli.flowSteps", f.Steps.Count)}){(f.Description.Length > 0 ? "  " + f.Description : "")}")),
                "flow show" => Print(env, a, await FlowAsync(api, a.At(2, T("cli.arg.flow"))), FlowText),
                "flow run" => await RunFlowAsync(env, a, api),
                "flow save" => await SaveFlowAsync(env, a, api),
                "flow delete" => await Done(env, a, api.DeleteAsync($"api/workspace/flows/{(await FlowAsync(api, a.At(2, T("cli.arg.flow")))).Id}")),
                "audit start" => await StartAuditAsync(env, a, api),

                "run list" => Print(env, a, await api.GetAsync<List<RunNodeDto>>($"api/workspace/runs?roots={(a.Opt("--roots") is { } n ? Int(n) : 10)}"), RunTree),
                "a2a card" => await A2ACardAsync(env, a, api),

                "agent list" => Print(env, a, await api.GetAsync<List<string>>("api/workspace/agents"), l => string.Join('\n', l.Select(n => "@" + n))),
                "user create" => await CreateUserAsync(env, a, api),
                "daemon" => await Daemon.RunAsync(api, env, a.Many("--runtime").Select(Daemon.ParseRuntime).ToList(),
                    a.Opt("--machine") ?? Environment.MachineName,
                    DaemonEnv(a),
                    a.Opt("--parallel") is { } p ? Int(p) : 1, a.Opt("--as-user"), DaemonTimeout(a)),
                "daemon status" => Print(env, a, await api.GetAsync<List<MachineDto>>("api/daemon/machines"),
                    l => Lines(l, m => T("cli.machine", m.Machine, string.Join(", ", m.Runtimes), m.Running, m.LastSeen.ToLocalTime().ToString("HH:mm:ss")))),
                _ => throw new CliException(T("cli.unknownCommand", command), ExitCodes.Usage),
            };
        }
        catch (CliException ex)
        {
            // Il messaggio può ripetere ciò che l'utente ha scritto (nomi, testo): nel log solo il codice d'uscita.
            env.Log.Warn("cli", "command failed", ("exit", ex.ExitCode));
            env.Err.WriteLine(ex.Message);
            return ex.ExitCode;
        }
        catch (HttpRequestException ex)
        {
            env.Log.Error("cli", "server unreachable", ex);
            env.Err.WriteLine(T("cli.unreachable", ex.Message));
            return ExitCodes.Error;
        }
    }

    static Args Parse(string[] argv)
    {
        var positional = new List<string>();
        var options = new Dictionary<string, string>();
        var all = new Dictionary<string, List<string>>(); // opzioni ripetibili (--runtime)
        var switches = new HashSet<string>();
        for (var i = 0; i < argv.Length; i++)
        {
            var t = argv[i];
            if (Flags.Contains(t)) switches.Add(t);
            else if (t.StartsWith("--"))
            {
                if (i + 1 >= argv.Length) throw new CliException(T("cli.optionNeedsValue", t), ExitCodes.Usage);
                options[t] = argv[++i];
                (all.TryGetValue(t, out var l) ? l : all[t] = []).Add(options[t]);
            }
            else positional.Add(t);
        }
        return new(positional, options, switches, all);
    }

    static ApiClient Connect(CliEnvironment env, CredentialStore store)
    {
        var creds = store.Load() ?? throw new CliException(T("cli.notSignedIn"), ExitCodes.Unauthenticated);
        return new ApiClient(Http(env, creds.Server), store, creds, env.Log);
    }

    static HttpClient Http(CliEnvironment env, string server)
    {
        var http = new HttpClient(env.CreateHandler()) { BaseAddress = ServerUri(server), Timeout = TimeSpan.FromSeconds(60) };
        // Riconoscibile nella pagina "Dispositivi" e in `agentweb sessions list`.
        http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent",
            $"agentweb-cli/{typeof(CliApp).Assembly.GetName().Version?.ToString(3)} ({Environment.MachineName}; {System.Runtime.InteropServices.RuntimeInformation.OSDescription})");
        return http;
    }

    // Solo https: password, token e i lavori del daemon (prompt che questo computer esegue) non viaggiano in chiaro,
    // e chi sta in rete non può rispondere al long-poll al posto del server. http solo verso questo computer (sviluppo).
    public static Uri ServerUri(string server)
    {
        if (!Uri.TryCreate(server.EndsWith('/') ? server : server + "/", UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback))
            throw new CliException(T("cli.needHttps", server), ExitCodes.Usage);
        return uri;
    }

    // --timeout MINUTI del daemon (1-1440); assente: Daemon.DefaultTimeout.
    static TimeSpan? DaemonTimeout(Args a) => a.Opt("--timeout") is { } m
        ? Int(m) is var v and >= 1 and <= 1440 ? TimeSpan.FromMinutes(v) : throw new CliException(T("cli.badTimeout", m), ExitCodes.Usage)
        : null;

    static async Task<int> LoginAsync(Args a, CliEnvironment env, CredentialStore store)
    {
        var server = a.Opt("--server") ?? env.DefaultServer ?? store.Load()?.Server
            ?? throw new CliException(T("cli.needServer"), ExitCodes.Usage);
        var email = a.Opt("--email") ?? throw new CliException(T("cli.missing", "--email"), ExitCodes.Usage);
        if (a.Opt("--password") is not null) throw new CliException(T("cli.noPasswordArg"), ExitCodes.Usage);
        string? password;
        if (a.Switches.Contains("--password-stdin")) password = env.In.ReadLine();
        else if (env.ReadSecret is { } read) { env.Err.Write("Password: "); password = read(); }
        else throw new CliException(T("cli.noTerminal"), ExitCodes.Usage);

        using var http = Http(env, server);
        var r = await http.PostAsJsonAsync("identity/login", new { email, password });
        if (r.StatusCode == System.Net.HttpStatusCode.Unauthorized && (await r.Content.ReadAsStringAsync()).Contains("RequiresTwoFactor"))
        {
            r.Dispose();
            string? code;
            if (a.Switches.Contains("--password-stdin")) code = env.In.ReadLine();
            else if (env.ReadSecret is { } read) { env.Err.Write(T("cli.codePrompt")); code = read(); }
            else code = null;
            if (string.IsNullOrWhiteSpace(code)) throw new CliException(T("cli.codeRequired"), ExitCodes.Unauthenticated);
            r = await http.PostAsJsonAsync("identity/login", new { email, password, twoFactorCode = code.Trim() });
            if (r.StatusCode == System.Net.HttpStatusCode.Unauthorized) { r.Dispose(); throw new CliException(T("auth.badCode"), ExitCodes.Unauthenticated); }
        }
        using var _ = r;
        if (r.StatusCode == System.Net.HttpStatusCode.Unauthorized) throw new CliException(T("auth.badCredentials"), ExitCodes.Unauthenticated);
        if (!r.IsSuccessStatusCode) throw new CliException(T("cli.loginFailed", (int)r.StatusCode));
        var t = (await r.Content.ReadFromJsonAsync<JsonElement>())!;
        store.Save(new Credentials(server, email, t.GetProperty("accessToken").GetString()!, t.GetProperty("refreshToken").GetString()!));
        if (a.Json) env.Out.WriteLine(JsonSerializer.Serialize(new { userName = email, server }, CliJson.Options));
        else env.Out.WriteLine(T("cli.signedIn", email, server));
        return ExitCodes.Ok;
    }

    static async Task<int> LogoutAsync(CliEnvironment env, CredentialStore store)
    {
        if (store.Load() is { } creds)
        {
            try
            {
                var api = new ApiClient(Http(env, creds.Server), store, creds, env.Log);
                var me = await api.GetAsync<AccountInfo>("api/account/me");
                if (me.SessionId is { } sid) await api.PostAsync($"api/account/sessions/{sid}/revoke", null);
            }
            catch (CliException) { /* già scaduta: basta cancellare le credenziali locali */ }
            store.Delete();
        }
        env.Out.WriteLine(T("cli.signedOut"));
        return ExitCodes.Ok;
    }

    static async Task<int> ReadMessagesAsync(CliEnvironment env, Args a, ApiClient api)
    {
        var channel = await ChannelAsync(api, a.At(2, T("cli.arg.channel")));
        List<MessageDto> list;
        if (a.Opt("--since") is { } since)
        {
            var replay = await api.GetAsync<ReplayDto>($"api/workspace/channels/{channel}/messages/since/{Long(since)}");
            if (replay.Reset) throw new CliException(T("cli.tooManySince"));
            list = replay.Messages;
        }
        else list = await api.GetAsync<List<MessageDto>>($"api/workspace/channels/{channel}/messages");
        return Print(env, a, list, MessageLines);
    }

    static string MessageLines(List<MessageDto> l) =>
        Lines(l, m => $"[{m.Id}]{(m.ParentId is { } p ? $" ↳{p}" : "")} {m.At.ToLocalTime():HH:mm} {m.Author}: {m.Text}");

    // Fino all'ultimo messaggio del canale (il cursore sul server avanza soltanto).
    static async Task<int> MarkReadAsync(CliEnvironment env, Args a, ApiClient api)
    {
        var channel = await ChannelAsync(api, a.At(2, T("cli.arg.channel")));
        var last = (await api.GetAsync<List<MessageDto>>($"api/workspace/channels/{channel}/messages")).LastOrDefault()?.Id ?? 0;
        return await Done(env, a, api.PostAsync($"api/workspace/channels/{channel}/read", new MarkReadRequest(last)));
    }

    static List<string> DaemonEnv(Args a) => (a.Opt("--env") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    // Scrive (o rimuove) il file di avvio automatico; caricarlo resta un comando esplicito dell'utente.
    static int Service(Args a, CliEnvironment env)
    {
        var keep = new[] { "--runtime", "--machine", "--env", "--parallel", "--timeout", "--as-user", "--log-level", "--log-file", "--log-format" };
        // --log-file relativo: il servizio parte da un'altra cartella, quindi si salva il percorso assoluto.
        var args = keep.SelectMany(k => a.Many(k).SelectMany(v => new[] { k, k == "--log-file" && v is not ("none" or "off") ? Path.GetFullPath(v) : v })).ToList();
        if (a.Positional[1] == "install" && a.Many("--runtime").Count == 0) throw new CliException(T("cli.needRuntime"), ExitCodes.Usage);
        foreach (var r in a.Many("--runtime")) Daemon.ParseRuntime(r); // errori di sintassi subito, non al primo avvio
        if (a.Positional[1] == "install") { Daemon.CheckOptions(a.Many("--runtime").Count, DaemonEnv(a), a.Opt("--as-user")); DaemonTimeout(a); }
        var (path, content, hint) = Daemon.ServiceFile(env.ExecutablePath, args, Environment.GetEnvironmentVariable("AGENTWEB_CONFIG_DIR"));
        if (a.Positional[1] == "uninstall")
        {
            if (File.Exists(path)) File.Delete(path);
            env.Out.WriteLine(T("cli.serviceRemoved", path, OperatingSystem.IsMacOS() ? $"launchctl unload {path}" : "systemctl --user disable --now agentweb-daemon"));
            return ExitCodes.Ok;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        env.Out.WriteLine(T("cli.serviceWritten", path, hint));
        return ExitCodes.Ok;
    }

    static async Task<int> CreateUserAsync(CliEnvironment env, Args a, ApiClient api)
    {
        var email = a.At(2, T("cli.arg.email"));
        string? password;
        if (a.Switches.Contains("--password-stdin")) password = env.In.ReadLine();
        else if (env.ReadSecret is { } read) { env.Err.Write(T("cli.passwordFor", email)); password = read(); }
        else throw new CliException(T("cli.newUserPassword"), ExitCodes.Usage);
        await api.PostAsync("api/admin/users", new { email, password });
        return Print(env, a, new { userName = email }, _ => T("cli.userCreated", email));
    }

    // Task con le informazioni di piano: passo di quale task, dopo quali passi, da approvare.
    static string TaskLine(TaskDto t) =>
        $"#{t.Id,-4} {t.Status,-10} {t.Title}{(t.Assignee is null ? "" : $"  → {(t.AssigneeIsAgent ? "@" : "")}{t.Assignee}")}"
        + (t.ParentTaskId is { } p ? "  " + T("cli.stepOf", p) : "")
        + (t.DependsOn is { Count: > 0 } d ? "  " + T("cli.after", string.Join(",", d.Select(x => "#" + x))) : "")
        + (t.NeedsApproval ? "  " + T("cli.needsApproval") : "");

    // <flusso> = id o nome (senza differenza tra maiuscole e minuscole, come sul server).
    static async Task<FlowDto> FlowAsync(ApiClient api, string idOrName)
    {
        var flows = await api.GetAsync<List<FlowDto>>("api/workspace/flows");
        return (int.TryParse(idOrName, out var id) ? flows.FirstOrDefault(f => f.Id == id) : null)
            ?? flows.FirstOrDefault(f => f.Name.Equals(idOrName, StringComparison.OrdinalIgnoreCase))
            ?? throw new CliException(T("cli.flowNotFound", idOrName));
    }

    static string FlowText(FlowDto f) =>
        $"{f.Id}  {f.Name}" + (f.Description.Length > 0 ? "\n" + f.Description : "") + "\n"
        + string.Join('\n', f.Steps.Select((s, i) => $"  {i + 1}. {s.Title}  → @{s.Assignee}"
            + (s.After is { Count: > 0 } d ? "  " + T("cli.after", string.Join(",", d)) : "")
            + (s.Approval ? "  " + T("cli.needsApproval") : "")));

    // flow run <flusso> <canale> [testo...]: il testo prende il posto di {input} nei passi.
    static async Task<int> RunFlowAsync(CliEnvironment env, Args a, ApiClient api)
    {
        var flow = await FlowAsync(api, a.At(2, T("cli.arg.flow")));
        var channel = await ChannelAsync(api, a.At(3, T("cli.arg.channel")));
        var input = a.Positional.Count > 4 ? string.Join(' ', a.Positional.Skip(4)) : "";
        var root = await api.PostAsync<TaskDto>($"api/workspace/flows/{flow.Id}/run", new RunFlowRequest(channel, input));
        return Print(env, a, root, t => T("cli.flowStarted", flow.Name, t.Id));
    }

    // audit start <canale> <bersaglio...>: crea se mancano i tre revisori e il coordinatore, poi avvia i quattro passi.
    static async Task<int> StartAuditAsync(CliEnvironment env, Args a, ApiClient api)
    {
        var channel = await ChannelAsync(api, a.At(2, T("cli.arg.channel")));
        var target = a.Positional.Count > 3 ? string.Join(' ', a.Positional.Skip(3)) : "";
        var run = await api.PostAsync<AuditRunDto>("api/workspace/audits", new StartAuditRequest(channel, target));
        return Print(env, a, run, r => T("cli.auditStarted", r.Flow, r.RootTaskId, string.Join(", ", r.Agents)));
    }

    // flow save --file F.json (o - per stdin): JSON { name, description, steps: [{ title, description, assignee, after, approval }] }.
    // Esiste già un flusso con quel nome -> lo aggiorna; altrimenti ne crea uno nuovo.
    static async Task<int> SaveFlowAsync(CliEnvironment env, Args a, ApiClient api)
    {
        var file = a.Opt("--file") ?? throw new CliException(T("cli.missing", "--file"), ExitCodes.Usage);
        var json = file == "-" ? await env.In.ReadToEndAsync() : await File.ReadAllTextAsync(file);
        SaveFlowRequest req;
        try { req = JsonSerializer.Deserialize<SaveFlowRequest>(json, CliJson.Options) ?? throw new JsonException(); }
        catch (JsonException ex) { throw new CliException(T("cli.badFlowJson", ex.Message), ExitCodes.Usage); }
        if (PlanRules.ValidateFlow(req) is { Count: > 0 } errors) throw new CliException(string.Join('\n', errors), ExitCodes.Usage);
        var existing = (await api.GetAsync<List<FlowDto>>("api/workspace/flows")).FirstOrDefault(f => f.Name.Equals(req.Name.Trim(), StringComparison.OrdinalIgnoreCase));
        var saved = existing is null
            ? await api.PostAsync<FlowDto>("api/workspace/flows", req)
            : await api.PutAsync<FlowDto>($"api/workspace/flows/{existing.Id}", req);
        return Print(env, a, saved, f => T("cli.flowSaved", f.Name, f.Id));
    }

    // Albero dei lavori: radici più recenti prima, figli indentati sotto chi li ha avviati.
    static string RunTree(List<RunNodeDto> runs)
    {
        if (runs.Count == 0) return T("cli.none");
        var kids = runs.Where(r => r.ParentRunId is not null).ToLookup(r => r.ParentRunId!.Value);
        var lines = new List<string>();
        void Add(RunNodeDto r, int depth)
        {
            lines.Add($"{new string(' ', depth * 2)}{(depth > 0 ? "↳ " : "")}{r.Agent}  {r.Kind}  #{r.Channel}  {r.StartedAt.ToLocalTime():yyyy-MM-dd HH:mm}  {r.Seconds:0.#}s  "
                + $"{r.InputTokens + r.OutputTokens} tok{(r.Error is { } e ? "  ✗ " + e.ReplaceLineEndings(" ") : "")}");
            foreach (var k in kids[r.RunId].OrderBy(k => k.StartedAt)) Add(k, Math.Min(depth + 1, 8));
        }
        foreach (var r in runs.Where(r => r.RunId == r.RootRunId).OrderByDescending(r => r.StartedAt))
        {
            Add(r, 0);
            if (r.TreeCut) lines.Add("  " + T("cli.treeCut", RunTreeLimits.MaxPerTree));
        }
        return string.Join('\n', lines);
    }

    // a2a card <agente>: la scheda pubblica di un agente esposto via A2A (URL, interfacce, competenze).
    static async Task<int> A2ACardAsync(CliEnvironment env, Args a, ApiClient api)
    {
        var name = a.At(2, T("cli.arg.agent")).TrimStart('@');
        var path = $"a2a/{Uri.EscapeDataString(name)}/.well-known/agent-card.json";
        using var r = await api.SendRawAsync(HttpMethod.Get, path, null, default);
        if (r.StatusCode == System.Net.HttpStatusCode.NotFound) throw new CliException(T("cli.notExposed", name));
        if (!r.IsSuccessStatusCode) throw new CliException(T("cli.httpStatus", (int)r.StatusCode));
        var card = await r.Content.ReadFromJsonAsync<JsonElement>();
        if (a.Json) { env.Out.WriteLine(JsonSerializer.Serialize(card, CliJson.Options)); return ExitCodes.Ok; }
        string Str(JsonElement e, string p) => e.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
        var lines = new List<string> { $"{Str(card, "name")}  {Str(card, "description")}", T("cli.a2aCard", api.Server + path) };
        if (card.TryGetProperty("supportedInterfaces", out var ifs) && ifs.ValueKind == JsonValueKind.Array)
            lines.AddRange(ifs.EnumerateArray().Select(i => $"  {Str(i, "protocolBinding"),-10} {Str(i, "url")}"));
        if (card.TryGetProperty("skills", out var sk) && sk.ValueKind == JsonValueKind.Array)
            lines.Add(T("cli.a2aSkills", string.Join(", ", sk.EnumerateArray().Select(s => Str(s, "name")))));
        lines.Add(T("cli.a2aAuth"));
        env.Out.WriteLine(string.Join('\n', lines));
        return ExitCodes.Ok;
    }

    // <canale> = id numerico o nome (risolto tra i canali che l'utente vede: un privato altrui "non esiste").
    static async Task<int> ChannelAsync(ApiClient api, string idOrName)
    {
        if (int.TryParse(idOrName, out var id)) return id;
        var name = idOrName.TrimStart('#');
        var channels = await api.GetAsync<List<ChannelDto>>("api/workspace/channels");
        return channels.FirstOrDefault(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase))?.Id
            ?? throw new CliException(T("cli.channelNotFound", idOrName));
    }

    static int Print<T>(CliEnvironment env, Args a, T value, Func<T, string> human)
    {
        env.Out.WriteLine(a.Json ? JsonSerializer.Serialize(value, CliJson.Options) : human(value));
        return ExitCodes.Ok;
    }

    static async Task<int> Done(CliEnvironment env, Args a, Task action)
    {
        await action;
        env.Out.WriteLine(a.Json ? "{ \"ok\": true }" : T("cli.done"));
        return ExitCodes.Ok;
    }

    static string Lines<TItem>(List<TItem> items, Func<TItem, string> line) => items.Count == 0 ? T("cli.none") : string.Join('\n', items.Select(line));

    static int Int(string s) => int.TryParse(s, out var v) ? v : throw new CliException(T("cli.notANumber", s), ExitCodes.Usage);
    static long Long(string s) => long.TryParse(s, out var v) ? v : throw new CliException(T("cli.notANumber", s), ExitCodes.Usage);
}
