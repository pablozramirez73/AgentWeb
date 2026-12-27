namespace AgentWeb.Shared.Workspace;

// Unread: messaggi altrui dopo l'ultimo letto; Mentions: tra questi, quelli che citano @<utente> (parte prima della @ dell'email).
// With: nei messaggi diretti, l'altro partecipante (email della persona o nome dell'agente); null nei canali normali.
public sealed record ChannelDto(int Id, string Name, bool IsPrivate = false, string? CreatedBy = null, int Unread = 0, int Mentions = 0, string? With = null);

// Agenti del canale (rispondono alle @menzioni, ricevono task, collaborano qui), quelli che si possono ancora aggiungere
// e se l'utente può gestirli (solo chi ha creato il canale).
public sealed record ChannelAgentsDto(List<string> Agents, List<string> Available, bool CanManage);

public enum AuthorKind { User, Agent, System }

// ParentId: il messaggio radice del thread (null = messaggio del canale). I thread hanno un solo livello.
public sealed record MessageDto(long Id, int ChannelId, string Author, AuthorKind Kind, string Text, DateTimeOffset At, long? ParentId = null);

// Risultato della ricerca: solo nei canali che l'utente vede.
public sealed record SearchHitDto(MessageDto Message, string ChannelName);

public sealed record MarkReadRequest(long LastId);

// Backlog e Closed in fondo: i valori già salvati nel DB (interi) non cambiano significato.
// Backlog = parcheggiato (gli agenti non lo prendono); Closed = annullato senza farlo.
public enum WorkStatus { Todo, InProgress, Done, Failed, Backlog, Closed }

// Pagina Attività: lavori degli agenti in corso e ultimi terminati (Seconds/Error), task aperti.
public sealed record AgentRunDto(string Agent, int ChannelId, string Channel, string Kind, DateTimeOffset StartedAt, double? Seconds, string? Error);
// Pagina Statistiche: ultimi Days giorni (UTC), solo canali visibili. Errors: gli ultimi lavori falliti.
public sealed record StatsDto(int Days, List<DayStatDto> Daily, List<AgentStatDto> Agents, List<ModelStatDto> Models,
    List<AgentRunDto> Errors, List<StatusCountDto> Tasks);
public sealed record DayStatDto(DateOnly Day, int Runs, int Errors, long InputTokens, long OutputTokens, int Messages);
public sealed record AgentStatDto(string Agent, int Runs, int Errors, long InputTokens, long OutputTokens, double AvgSeconds, double MaxSeconds);
public sealed record ModelStatDto(string Model, int Runs, long InputTokens, long OutputTokens);
public sealed record StatusCountDto(WorkStatus Status, int Count);
public sealed record ActivityDto(List<AgentRunDto> Running, List<AgentRunDto> Recent, List<TaskDto> OpenTasks);
// Statistiche → Agenti: un agente negli ultimi Days giorni, solo canali visibili, più recenti per primi (max 200 per elenco).
// Messages: scritti da lui, che lo @menzionano o che gli delegano lavoro ("→ chiedo a <agente>:").
// Totals: per canale, su tutto il periodo (anche oltre i 200 lavori elencati).
public sealed record AgentLogDto(string Agent, List<RunTotalsDto> Totals, List<RunLogDto> Runs, List<SearchHitDto> Messages);
public sealed record RunTotalsDto(int ChannelId, int Runs, int Errors, int Delegations, long InputTokens, long OutputTokens);
public sealed record RunLogDto(int ChannelId, string Channel, string Kind, DateTimeOffset StartedAt, double Seconds, string? Error,
    string? Model, long InputTokens, long OutputTokens);

// Pagina Attività (inbox): una voce per canale (Root = null) o per thread che ti riguarda (scritto, risposto o menzionato).
// Last: l'ultimo messaggio (del canale fuori dai thread, oppure del thread). Unread: messaggi altrui non ancora letti.
public sealed record FeedItemDto(int ChannelId, string Channel, bool IsPrivate, MessageDto? Root, MessageDto Last, int Replies, int Unread, string? With = null);

// MessageId: il messaggio da cui nasce il task (il suo thread è la conversazione del task); Agent: l'agente che ci lavora,
// anche quando ha passato il task a una persona per una decisione (una risposta nel thread glielo restituisce).
public sealed record TaskDto(int Id, int ChannelId, string Title, string Description, string? Assignee, bool AssigneeIsAgent,
    WorkStatus Status, string? Result, string CreatedBy, DateTimeOffset UpdatedAt, long? MessageId = null, string? Agent = null);

public sealed record NewTaskRequest(string Title, string Description, string? Assignee)
{
    public const string Me = "\u0001me"; // Assignee speciale: il server lo sostituisce con l'utente che crea il task
}

// Action card: una domanda strutturata di un agente, attaccata a un suo messaggio (MessageId). Una sola risposta: la prima vince.
// Single = una opzione, Multiple = una o più, Text = solo testo libero. AllowOther: oltre alle opzioni si può scrivere "Altro".
// Audience: chi può rispondere (null = chiunque veda il canale; per i task, chi l'ha chiesto). TaskId: il task fermo in attesa della risposta.
// Secret: un valore (es. una chiave API) cifrato nel browser per il computer su cui gira l'agente daemon: il server non lo legge.
public enum CardKind { Single, Multiple, Text, Secret }
public enum CardStatus { Open, Answered, Expired }

public sealed record ActionCardDto(long Id, int ChannelId, long MessageId, int? TaskId, string Author, string Question, CardKind Kind,
    List<string> Options, bool AllowOther, string? Audience, DateTimeOffset CreatedAt, DateTimeOffset? ExpiresAt, CardStatus Status,
    string? AnsweredBy = null, DateTimeOffset? AnsweredAt = null, List<string>? Selected = null, string? Other = null,
    string? SecretName = null, string? Machine = null, string? KeyX = null, string? KeyY = null);

// Selected: le opzioni scelte (testo esatto); Other: il testo libero ("Altro" o la risposta di una card Text).
// Sealed: solo per le card Secret, il valore già cifrato dal browser (JWE compatto); il testo in chiaro non arriva mai al server.
public sealed record CardAnswerRequest(List<string>? Selected, string? Other, string? Sealed = null);

// Un solo tipo di evento in tempo reale: Kind = "channel" | "message" | "task" | "card" | "typing" | "stream" | "agents" | "resync".
// "message" arriva per ogni canale che l'utente vede (una volta sola): quello osservato lo mostra, gli altri aggiornano i badge dei non letti.
// "typing": Agent = chi sta scrivendo/lavorando, Human = true se è una persona. "agents": cambiati gli agenti del canale.
// "card": action card creata o risposta, solo per il canale osservato (come "task").
// "stream": la risposta di un agente mentre la scrive, solo per il canale osservato. Agent = l'agente, ParentId = il thread (null = canale);
//   Typing = true con Text = un pezzo di testo che va dopo i primi Offset caratteri (Offset 0 = riparti da Text), Typing = false = fine.
//   È un'anteprima: il messaggio salvato ("message") la sostituisce. Offset diverso dal testo già ricevuto = pezzo perso, si aspetta il messaggio.
// "resync" lo genera il client dopo una riconnessione lunga: la pagina recupera i messaggi persi.
// Reazioni: un insieme fisso di emoji (niente testo libero da validare o da moderare). Users in ordine di reazione.
public static class Reactions
{
    // Su una risposta di un agente sono un voto: diventa un esempio da seguire o da evitare (AgentVotes). Le altre non hanno effetti.
    public const string Like = "👍", Dislike = "👎";
    public static readonly IReadOnlyList<string> Allowed = [Like, Dislike, "❤️", "😂", "🎉", "😮", "😢", "👀", "✅"];
}

public sealed record ReactionDto(long MessageId, string Emoji, List<string> Users);
public sealed record ReactionRequest(string Emoji);

// Immagine allegata: PNG, JPEG, WebP o GIF fino a 5 MB (controllati i byte, non il tipo dichiarato).
// Nel testo del messaggio compare come ![nome](attachment:<id>), che MessageMarkdown mostra come immagine.
public sealed record AttachmentDto(string ContentType, byte[] Data, string FileName);
public sealed record NewImageRequest(string FileName, string Base64, string? Caption = null, long? ParentId = null, string? ClientId = null);

// "reactions": MessageId e tutte le reazioni attuali di quel messaggio (lista vuota = nessuna), solo per il canale osservato.
public sealed record WorkspaceEvent(string Kind, int ChannelId, MessageDto? Message = null, TaskDto? Task = null,
    ChannelDto? Channel = null, string? Agent = null, bool Typing = false, bool Human = false, ActionCardDto? Card = null,
    long? MessageId = null, List<ReactionDto>? Reactions = null, string? Text = null, int? Offset = null, long? ParentId = null);

// Replay dopo una disconnessione: i messaggi con Id > AfterId. Reset = il buco supera l'orizzonte, ricaricare da capo.
public sealed record ReplayDto(List<MessageDto> Messages, bool Reset);

public sealed record NewMessageRequest(string Text, string? ClientId = null, long? ParentId = null); // ClientId: idempotenza dei retry; ParentId: risposta in un thread

// Memoria del canale vista dalle persone: ricordi, riassunti e documenti caricati (un documento = una voce, Chunks pezzi).
public sealed record MemoryDto(long Id, string Kind, string? Title, string Content, string CreatedBy, DateTimeOffset CreatedAt, string? SourceId, int Chunks);

// Risposte dei metodi dell'hub (/hubs/workspace): Error valorizzato al posto di un'eccezione, così il testo arriva intatto.
// NotFound = canale inesistente o non visibile (come il 404 dell'API HTTP).
public sealed record HubWatchReply(bool NotFound, ReplayDto? Replay, string? Error = null);
// Solo l'id: il messaggio completo arriva comunque a tutti come evento, inutile rimandarlo a chi l'ha scritto.
public sealed record HubSendReply(long? MessageId, bool NotFound = false, string? Error = null);

public sealed record NewChannelRequest(string Name, bool IsPrivate = false);

// Implementato in-process dal server web e via HTTP + SignalR dall'app MAUI e dal browser (WebAssembly).
// Visibilità: un canale privato esiste solo per i suoi membri (chi non lo vede riceve 404, non 403).
public static class ChannelPaging
{
    public const int ConversationPage = 5; // la pagina Canali apre sulle ultime 5 conversazioni; "Messaggi precedenti" ne carica altre 5
}

public interface IWorkspaceClient
{
    event Action<WorkspaceEvent>? Changed;
    Task StartAsync();
    // Eventi di messaggi/task/typing arrivano solo per il canale osservato (null = nessuno).
    // afterId >= 0: nella stessa chiamata restituisce anche i messaggi successivi (recupero), senza una richiesta in più.
    // KeyNotFoundException se il canale non è visibile.
    Task<ReplayDto?> WatchChannelAsync(int? channelId, long afterId = -1);
    Task SetTypingAsync(int channelId, bool typing); // "sta scrivendo…" per gli altri che guardano il canale
    // "Ferma": interrompe il lavoro in corso di agent nel canale; il testo già scritto resta come messaggio interrotto.
    // false = niente da fermare (già finito). KeyNotFoundException se il canale non è visibile.
    Task<bool> StopAgentAsync(int channelId, string agent);
    Task<ChannelAgentsDto> GetChannelAgentsAsync(int channelId);
    Task AddChannelAgentAsync(int channelId, string agent);    // solo chi ha creato il canale
    Task RemoveChannelAgentAsync(int channelId, string agent);
    Task<List<MemoryDto>> GetChannelMemoryAsync(int channelId);
    Task UploadDocumentAsync(int channelId, string fileName, string text); // testo (.txt, .md, .csv, .json…), max 1 MB
    Task DeleteMemoryAsync(int channelId, long memoryId);
    Task DeleteDocumentAsync(int channelId, string sourceId);
    Task<List<ChannelDto>> GetChannelsAsync(bool includeCounts = true);
    Task<ChannelDto> CreateChannelAsync(string name, bool isPrivate = false);
    Task<List<string>> GetMembersAsync(int channelId);
    Task AddMemberAsync(int channelId, string userName);
    Task<List<MessageDto>> GetMessagesAsync(int channelId);
    // Pagina Canali: le ultime ConversationPage conversazioni (radici fuori dai thread + risposte), prima di `before` se dato.
    Task<List<MessageDto>> GetConversationsAsync(int channelId, long? before = null);
    Task<ReplayDto> GetMessagesSinceAsync(int channelId, long afterId);
    Task SendMessageAsync(int channelId, string text, long? parentId = null); // parentId: risposta nel thread di quel messaggio
    Task MarkReadAsync(int channelId, long lastId); // il cursore avanza soltanto
    Task<List<SearchHitDto>> SearchAsync(string query);
    Task<string> WhoAmIAsync(); // utente corrente (per riconoscere le proprie @menzioni)
    Task<ActivityDto> GetActivityAsync(); // cosa stanno facendo gli agenti, solo nei canali visibili
    Task<List<WorkflowRunDto>> GetWorkflowsAsync(); // workflow MAF dei task in corso e recenti, solo nei canali visibili
    Task<WorkflowGraphDto?> GetWorkflowGraphAsync(); // struttura (nodi e archi) del workflow MAF dei task, uguale per tutti; null = server più vecchio, senza grafo
    Task<List<DebateRunDto>> GetDebatesAsync(); // dibattiti in corso e recenti avviati da chi guarda
    Task<AuditRunDto> StartAuditAsync(StartAuditRequest request); // crea se mancano i revisori e avvia l'audit come task
    Task<List<FlowDto>> GetFlowsAsync(); // flussi riutilizzabili, di tutti
    Task<FlowDto> SaveFlowAsync(int? id, SaveFlowRequest flow); // id null = nuovo; ArgumentException con gli errori se non è valido
    Task DeleteFlowAsync(int id);
    Task<TaskDto> RunFlowAsync(int id, RunFlowRequest request); // il task, affidato a chi coordina
    Task<StatsDto> GetStatsAsync(int days); // token, errori e lavori degli ultimi giorni, solo nei canali visibili
    Task<AgentLogDto> GetAgentLogAsync(string agent, int days); // lavori e messaggi di un agente, solo nei canali visibili
    Task<List<FeedItemDto>> GetFeedAsync(); // inbox della pagina Attività, più recenti per primi
    Task<List<MessageDto>> GetThreadAsync(int channelId, long rootId);
    Task MarkThreadReadAsync(int channelId, long rootId, long lastId); // segna letto il thread senza toccare il resto del canale
    Task<List<TaskDto>> GetTasksAsync(int channelId);
    Task<List<TaskDto>> GetAllTasksAsync();
    Task<ChannelNotifyDto> GetChannelNotifyAsync(int channelId);
    Task SetChannelNotifyAsync(int channelId, string level); // NotifyLevels
    Task<ChannelDto> OpenDirectAsync(string with); // conversazione diretta con una persona (email) o un agente: la crea la prima volta
    Task<List<string>> GetPeopleAsync();          // persone viste nei canali che l'utente vede (per scegliere a chi scrivere) // pagina Task: tutti i task dei canali visibili, aggiornati di recente per primi
    Task<TaskDto> CreateTaskAsync(int channelId, NewTaskRequest task);
    Task<TaskDto> CreateTaskFromMessageAsync(int channelId, long messageId); // lo prende l'agente menzionato (o l'unico del canale)
    Task<TaskDto> SendAsTaskAsync(int channelId, string text);              // "Come task": messaggio e task insieme
    Task SetTaskStatusAsync(int taskId, WorkStatus status);
    Task<List<ActionCardDto>> GetCardsAsync(int channelId);
    Task<List<ReactionDto>> GetReactionsAsync(int channelId);  // reazioni dei messaggi recenti del canale
    Task ToggleReactionAsync(int channelId, long messageId, string emoji); // aggiunge o toglie la propria
    Task SendImageAsync(int channelId, string fileName, byte[] data, string? caption = null, long? parentId = null);
    Task<AttachmentDto> GetAttachmentAsync(string id);          // KeyNotFoundException se non esiste o il canale non è visibile
    // ArgumentException se la risposta non è valida, la card è già risposta o scaduta; UnauthorizedAccessException se non tocca a te.
    Task<ActionCardDto> AnswerCardAsync(long cardId, CardAnswerRequest answer);
    Task<List<string>> GetAgentsAsync();
    Task<Dictionary<string, string>> GetAgentIconsAsync(); // nome agente -> SVG quadrato (da mostrare solo come <img>)
}

// Sessioni dell'utente (una per login: web, app, CLI). Revocarne una la chiude subito ovunque.
public sealed record SessionDto(string Id, string Kind, string? Device, DateTimeOffset CreatedAt, bool Current);

public sealed record AccountInfo(string UserName, bool IsAdmin, string? SessionId);

// Token API per agenti esterni (Claude, Hermes… tramite il server MCP /mcp). Token = il segreto, mostrato una volta sola.
public sealed record ApiTokenDto(string Id, string Name, string Token);

public sealed record NewApiTokenRequest(string Name);

public sealed record ChangePasswordRequest(string CurrentPassword, string NewPassword);

// Verifica in due passaggi (TOTP, app tipo Authenticator). SharedKey/AuthenticatorUri solo finché non è attiva.
public sealed record TwoFactorDto(bool Enabled, string? SharedKey, string? AuthenticatorUri);

public sealed record TwoFactorCodeRequest(string Code);

// Profilo: Avatar è un data URL (data:image/...;base64,...) pronto per <img>; Providers = accessi esterni configurati sul server.
public sealed record ProfileDto(string UserName, string? DisplayName, string? Avatar, bool EmailConfirmed, bool CanSendEmail,
    List<ExternalLoginDto> Logins, List<string> Providers);

// Notifiche push. Kind del dispositivo: "web" (Web Push, Token = endpoint), "apns" (iPhone), "pushy" (Android).
public sealed record NotificationSettingsDto(bool Mentions, bool Private, bool Tasks);
// Notifiche di una sola conversazione. Default ("") = segue le impostazioni dell'account.
public sealed record ChannelNotifyDto(string Level);
public static class NotifyLevels
{
    public const string Default = "", All = "all", Mentions = "mentions", Mute = "mute";
    public static readonly string[] Values = [Default, All, Mentions, Mute];
}
public sealed record PushDeviceRequest(string Kind, string Token, string? P256dh = null, string? Auth = null);
public sealed record PushTokenRequest(string Token);
public sealed record PushConfigDto(string VapidPublicKey, List<string> Kinds); // Kinds: i servizi attivi sul server

public sealed record ExternalLoginDto(string Provider, string? Account);

public sealed record ProfileRequest(string? DisplayName);

public sealed record AvatarRequest(string ContentType, string Base64);

// Implementato in-process dal server web e via HTTP da browser (WebAssembly) e app MAUI.
public interface IAccountClient
{
    Task<ProfileDto> GetProfileAsync();
    Task SaveProfileAsync(string? displayName);
    Task SetAvatarAsync(string? contentType, byte[]? data); // null = rimuove la foto
    Task SendConfirmationEmailAsync();
    Task RemoveLoginAsync(string provider);
    Task<NotificationSettingsDto> GetNotificationSettingsAsync();
    Task SaveNotificationSettingsAsync(NotificationSettingsDto settings);
    Task<PushConfigDto> GetPushConfigAsync();
    Task RegisterPushDeviceAsync(PushDeviceRequest device);
    Task UnregisterPushDeviceAsync(string token);
    Task<int> SendTestPushAsync(); // dispositivi raggiunti
    Task<List<SessionDto>> GetSessionsAsync();
    Task RevokeSessionAsync(string id);
    Task<int> RevokeAllSessionsAsync();
    Task<ApiTokenDto> CreateTokenAsync(string name);
    Task ChangePasswordAsync(string currentPassword, string newPassword); // chiude le altre sessioni web/app
    Task<TwoFactorDto> GetTwoFactorAsync();
    Task EnableTwoFactorAsync(string code);  // il codice prova che l'app è configurata
    Task DisableTwoFactorAsync(string code);
    Uri ServerBase { get; } // indirizzo del server, per mostrare l'URL dell'endpoint MCP (/mcp)
}

// Gestione utenti, solo amministratori (pagina Impostazioni → Utenti). Implementato in-process dal server web
// e via HTTP (/api/account/me, /api/admin/users) da browser WebAssembly e app MAUI.
public interface IUserAdminService
{
    Task<bool> IsAdminAsync();
    Task<List<string>> GetUsersAsync();                  // UnauthorizedAccessException se non sei amministratore
    Task CreateUserAsync(string email, string password); // InvalidOperationException con il messaggio da mostrare
    Task<List<UserAdminDto>> GetUserDetailsAsync();      // come GetUsersAsync, con nome, ruolo e "sei tu"
    // InvalidOperationException con il messaggio da mostrare (utente inesistente, ultimo amministratore, password debole…).
    Task UpdateUserAsync(string userName, UpdateUserRequest request);
    Task DeleteUserAsync(string userName);               // non te stesso, non l'ultimo amministratore
}

// Riga della pagina Utenti. L'email (UserName) non si modifica: è l'identità a cui puntano messaggi, canali e sessioni.
public sealed record UserAdminDto(string UserName, string? DisplayName, bool IsAdmin, bool IsYou);

// NewPassword null o vuota = password invariata. Cambiare ruolo o password chiude le sessioni aperte dell'utente.
public sealed record UpdateUserRequest(string? DisplayName, bool IsAdmin, string? NewPassword = null);

public static class UserLimits
{
    public const int MaxHumanUsers = 5; // per installazione; gli agenti non sono account
}

public interface IUserSession
{
    event Action? Changed;
    bool NeedsLogin { get; }
    string? UserName { get; }
    Task InitializeAsync();
    Task<string?> LoginAsync(string email, string password, string? code = null); // null = ok, altrimenti messaggio d'errore; code = TOTP
    Task<string?> RegisterAsync(string email, string password);
    Task<bool> CanRegisterAsync(); // vero solo finché il server non ha account (il primo diventa admin)
    Task LogoutAsync();
}
