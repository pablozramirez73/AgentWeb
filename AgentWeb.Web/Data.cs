using AgentWeb.Shared.Workspace;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace AgentWeb.Web;

public sealed class AppUser : IdentityUser
{
    public string? DisplayName { get; set; } // nome mostrato al posto dell'email; l'email (UserName) resta l'identità
    public byte[]? Avatar { get; set; }      // foto profilo, max 256 KB (PNG, JPEG o WebP: controllati i byte, non solo il tipo)
    public string? AvatarType { get; set; }
    // Notifiche push: quali eventi avvisano l'utente sui suoi dispositivi (vedi PushNotifier).
    public bool NotifyMentions { get; set; } = true;
    public bool NotifyPrivate { get; set; } = true;
    public bool NotifyTasks { get; set; } = true;
}

// Un dispositivo che riceve notifiche push. Kind: "web" (Web Push, Token = endpoint del browser), "apns" (iPhone), "pushy" (Android).
// Sid: la sessione che l'ha registrato; revocarla cancella anche il dispositivo (niente notifiche a un telefono perso).
public sealed class PushDeviceEntity
{
    public long Id { get; set; }
    public string UserName { get; set; } = "";
    public string? Sid { get; set; }
    public string Kind { get; set; } = "";
    public string Token { get; set; } = "";
    public string? P256dh { get; set; }
    public string? Auth { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class ChannelEntity
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public bool IsPrivate { get; set; } // privato: lo vedono solo i membri (ChannelVisibility), nemmeno gli admin
    public string? CreatedBy { get; set; } // chi l'ha creato: è l'unico che sceglie gli agenti del canale
    // Messaggio diretto: "alice@x|bob@y" (persone in ordine) oppure "alice@x|agent:Cindy". Unico: una sola conversazione per coppia.
    public string? DirectKey { get; set; }
}

// Agenti del canale: solo loro rispondono alle @menzioni, ricevono task e si delegano lavoro in questo canale.
public sealed class ChannelAgentEntity
{
    public int ChannelId { get; set; }
    public string AgentName { get; set; } = "";
    public DateTimeOffset AddedAt { get; set; }
}

// Memoria degli agenti. Scope "agent": privata dell'agente (lo segue in ogni canale); "channel": condivisa dagli agenti del canale.
// Kind: "fact" (ricordo), "document" (pezzo di un documento caricato, SourceId = documento), "summary" (riassunto fino a UpToMessageId).
// L'embedding (vector(768), pgvector) non è mappato da EF: lo scrive e lo legge MemoryStore con SQL.
public sealed class MemoryEntity
{
    public long Id { get; set; }
    public string Scope { get; set; } = "";
    public string? AgentName { get; set; }
    public int? ChannelId { get; set; }
    public string Kind { get; set; } = "";
    public string? Title { get; set; }
    public string Content { get; set; } = "";
    public string? SourceId { get; set; }
    public long? UpToMessageId { get; set; }
    public string CreatedBy { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
}

// Membri dei canali privati (nei pubblici entra chiunque abbia un account).
public sealed class ChannelMemberEntity
{
    public int ChannelId { get; set; }
    public string UserName { get; set; } = "";
    public DateTimeOffset AddedAt { get; set; }
}

// Notifiche scelte per una conversazione (canale o messaggio diretto): vince sulle impostazioni dell'account.
// Nessuna riga = predefinite. Level: NotifyLevels.All / Mentions / Mute.
public sealed class ChannelNotifyEntity
{
    public string UserName { get; set; } = "";
    public int ChannelId { get; set; }
    public string Level { get; set; } = "";
}

public sealed class MessageEntity
{
    public long Id { get; set; }
    public int ChannelId { get; set; }
    public string Author { get; set; } = "";
    public AuthorKind Kind { get; set; }
    public string Text { get; set; } = "";
    public DateTimeOffset At { get; set; }
    public string? ClientId { get; set; } // chiave di idempotenza scelta dal client: un retry non duplica il messaggio
    public long? ParentId { get; set; }   // radice del thread (sempre un messaggio senza ParentId dello stesso canale)
}

// @menzioni estratte in scrittura dai messaggi non di sistema (handle normalizzato minuscolo):
// evita scansioni ILIKE su Messages.Text nella lista canali e nel feed Attività.
public sealed class MessageMentionEntity
{
    public long MessageId { get; set; }
    public int ChannelId { get; set; }
    public string Handle { get; set; } = "";
    public MessageEntity? Message { get; set; }
}

// Fin dove un utente ha letto un canale: i non letti sono i messaggi altrui con Id maggiore. Avanza soltanto.
// Thread letti dalla pagina Attività: vale il più avanti tra questo e il cursore del canale.
public sealed class ThreadReadCursorEntity
{
    public string UserName { get; set; } = "";
    public long RootId { get; set; }
    public long LastReadId { get; set; }
}

public sealed class ReadCursorEntity
{
    public string UserName { get; set; } = "";
    public int ChannelId { get; set; }
    public long LastReadId { get; set; }
}

// Lavoro per un daemon (agente "daemon"): in tabella perché più repliche condividano coda e lease.
public sealed class DaemonDeliveryEntity
{
    public string Id { get; set; } = "";
    public string Owner { get; set; } = "";   // minuscolo
    public string Runtime { get; set; } = ""; // minuscolo
    public string? Agent { get; set; }        // per quale agente: il daemon gli passa solo i suoi segreti
    public string Prompt { get; set; } = "";
    public string? Sid { get; set; }          // sessione del daemon che l'ha presa (null = in coda)
    public DateTimeOffset? LeaseUntil { get; set; }
    public int Attempts { get; set; }
    public bool Done { get; set; }
    public string? Result { get; set; }
    public string? Error { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset WaiterSeenAt { get; set; } // AskAsync lo rinnova a ogni tick: se smette, nessuno aspetta più la risposta
}

// Un daemon collegato, per sessione: vivo finché fa poll o heartbeat.
public sealed class DaemonMachineEntity
{
    public string Sid { get; set; } = "";
    public string Owner { get; set; } = "";
    public string Name { get; set; } = "";
    public List<string> Runtimes { get; set; } = [];
    public DateTimeOffset LastSeen { get; set; }
    public string? KeyX { get; set; } // chiave pubblica P-256 del computer (base64url): i segreti dei suoi agenti si cifrano per lei
    public string? KeyY { get; set; }
}

// Una riga per login (cookie web o token app): la revoca ha effetto alla richiesta successiva.
public sealed class UserSessionEntity
{
    public string Id { get; set; } = "";
    public string UserName { get; set; } = "";
    public string Kind { get; set; } = ""; // "web" | "app" | "token" (token API per agenti esterni via MCP)
    public string? SecretHash { get; set; } // solo "token": SHA-256 del segreto, il segreto in chiaro non viene salvato
    public string? Device { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
}

public sealed class TaskEntity
{
    public int Id { get; set; }
    public int ChannelId { get; set; }
    public string Title { get; set; } = "";
    public string Description { get; set; } = "";
    public string? Assignee { get; set; }
    public bool AssigneeIsAgent { get; set; }
    public WorkStatus Status { get; set; }
    public string? Result { get; set; }
    public string CreatedBy { get; set; } = "";
    public DateTimeOffset UpdatedAt { get; set; }
    public long? MessageId { get; set; } // messaggio da cui nasce: il suo thread è la conversazione del task
    public string? Agent { get; set; }   // agente che ci lavora (resta anche se passa il task a una persona)
    public string? FlowPlan { get; set; } // nato da un flusso: copia dei passi (List<Subtask> in JSON), il piano fisso del suo workflow
    // I passi riusciti (List<SubtaskResult> in JSON) finché il task non si chiude: se riprende dopo la risposta di una
    // persona, gli agenti dei passi non rifanno il lavoro.
    public string? FlowResults { get; set; }
}

// Flusso riutilizzabile (FlowStore). Phases: List<List<FlowStepDto>> in JSON.
public sealed class SavedFlowEntity
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public string Coordinator { get; set; } = "";
    public string Phases { get; set; } = "[]";
    public string CreatedBy { get; set; } = "";
    public DateTimeOffset UpdatedAt { get; set; }
}

// Conversazione con un agente A2A remoto: per agente e "dove" (un task, un thread, un canale), il contextId da riusare
// e, se l'agente remoto aspetta una risposta (input-required), il suo task da continuare.
public sealed class A2ASessionEntity
{
    public long Id { get; set; }
    public string Agent { get; set; } = "";
    public string Key { get; set; } = "";
    public string ContextId { get; set; } = "";
    public string? TaskId { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

// Scambi con chi chiama un nostro agente esposto via A2A: la memoria della conversazione (stesso contextId, stesso utente).
public sealed class A2AExchangeEntity
{
    public long Id { get; set; }
    public string Agent { get; set; } = "";
    public string Caller { get; set; } = "";
    public string ContextId { get; set; } = "";
    public string Question { get; set; } = "";
    public string Answer { get; set; } = "";
    public DateTimeOffset At { get; set; }
}

// Action card (domanda strutturata di un agente). Lo stato non è una colonna: risposta = AnsweredBy valorizzato,
// scaduta = ExpiresAt passato senza risposta. Rispondere è un UPDATE condizionato a "ancora aperta": vince la prima risposta.
public sealed class ActionCardEntity
{
    public long Id { get; set; }
    public int ChannelId { get; set; }
    public long MessageId { get; set; }  // il messaggio dell'agente che porta la domanda (testo = domanda)
    public int? TaskId { get; set; }     // task passato a chi l'ha chiesto in attesa della risposta
    public string Author { get; set; } = ""; // agente
    public string Question { get; set; } = "";
    public CardKind Kind { get; set; }
    public List<string> Options { get; set; } = [];
    public bool AllowOther { get; set; }
    public long? RequestId { get; set; } // in chat: il messaggio a cui l'agente stava rispondendo quando ha fatto la domanda
    public string? Audience { get; set; } // chi può rispondere (null = chi vede il canale)
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
    public string? AnsweredBy { get; set; }
    public DateTimeOffset? AnsweredAt { get; set; }
    public List<string>? Selected { get; set; }
    public string? Other { get; set; }
    // Solo Kind = Secret: per quale variabile, per quale computer (utente e chiave pubblica del computer al momento della domanda),
    // il valore cifrato dal browser finché il daemon non conferma di averlo ricevuto (poi null: il server non lo conserva).
    public string? SecretName { get; set; }
    public string? RecipientOwner { get; set; } // utente del computer (minuscolo): con KeyX individua il destinatario
    public string? Machine { get; set; }
    public string? KeyX { get; set; }
    public string? KeyY { get; set; }
    public string? Sealed { get; set; }
    public DateTimeOffset? DeliveredAt { get; set; }
    // Solo card di approvazione dei tool: sessione dell'agente (Microsoft Agent Framework) e richieste in attesa, in JSON.
    // Si svuota quando il task riprende (TakeApprovalAsync): una risposta riprende il lavoro una volta sola.
    public string? ApprovalState { get; set; }
}

// Sessione di Microsoft Agent Framework di un agente in un canale (SessionHistory): chiamate e risultati degli strumenti
// restano tra una risposta in chat e la successiva. Una riga per agente e canale, riscritta a ogni risposta.
public sealed class AgentSessionEntity
{
    public int ChannelId { get; set; }
    public string Agent { get; set; } = "";
    public string State { get; set; } = ""; // AgentSession serializzata (JSON)
    public DateTimeOffset UpdatedAt { get; set; }
}

// Checkpoint di un workflow di Microsoft Agent Framework (WorkflowCheckpointStore): uno per superstep, nell'ordine di commit (Id).
// SessionId raggruppa i checkpoint di un'esecuzione (es. "task-42"); Value è il checkpoint JSON così come MAF lo produce.
public sealed class WorkflowCheckpointEntity
{
    public long Id { get; set; }
    public string SessionId { get; set; } = "";
    public string CheckpointId { get; set; } = "";
    public string? ParentId { get; set; } // checkpoint da cui discende (null = primo dell'esecuzione)
    public string Value { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
}

// Storico dei lavori degli agenti (pagina Statistiche): durata, esito e token usati. Token a 0 quando il provider non li riporta (es. daemon).
public sealed class AgentRunEntity
{
    public long Id { get; set; }
    public string Agent { get; set; } = "";
    public int ChannelId { get; set; }
    public string Kind { get; set; } = "";
    public string? Model { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public double Seconds { get; set; }
    public string? Error { get; set; }
    public long InputTokens { get; set; }
    public long OutputTokens { get; set; }
}

// Reazione di una persona a un messaggio (una per emoji). ChannelId copiato dal messaggio: le reazioni di un canale in una query.
public sealed class ReactionEntity
{
    public long MessageId { get; set; }
    public string UserName { get; set; } = "";
    public string Emoji { get; set; } = "";
    public int ChannelId { get; set; }
    public DateTimeOffset At { get; set; }
}

// La richiesta a cui risponde un messaggio di un agente (AgentVotes). Il voto non sta qui: si legge da Reactions.
// Come per Memories, l'embedding della richiesta (vector(768)) non è mappato da EF; c'è solo se la risposta è stata votata.
public sealed class AgentReplyEntity
{
    public long MessageId { get; set; }
    public int ChannelId { get; set; }
    public string Agent { get; set; } = "";
    public string Request { get; set; } = "";
    public string? Model { get; set; }
}

// Immagine allegata a un messaggio. shortcut: i byte stanno in Postgres (bytea, max 5 MB) come le foto profilo; con molti allegati
// andrebbero su un object storage (S3/MinIO) con qui solo i metadati.
public sealed class AttachmentEntity
{
    public string Id { get; set; } = "";       // 32 caratteri esadecimali (Guid "N"), quello scritto nel testo del messaggio
    public int ChannelId { get; set; }
    public string UploadedBy { get; set; } = "";
    public string FileName { get; set; } = "";
    public string ContentType { get; set; } = "";
    public int Size { get; set; }
    public byte[] Data { get; set; } = [];
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class AppDb(DbContextOptions<AppDb> options) : IdentityDbContext<AppUser>(options)
{
    public DbSet<ChannelEntity> Channels => Set<ChannelEntity>();
    public DbSet<MessageEntity> Messages => Set<MessageEntity>();
    public DbSet<MessageMentionEntity> MessageMentions => Set<MessageMentionEntity>();
    public DbSet<TaskEntity> Tasks => Set<TaskEntity>();
    public DbSet<A2ASessionEntity> A2ASessions => Set<A2ASessionEntity>();
    public DbSet<A2AExchangeEntity> A2AExchanges => Set<A2AExchangeEntity>();
    public DbSet<ChannelMemberEntity> ChannelMembers => Set<ChannelMemberEntity>();
    public DbSet<UserSessionEntity> UserSessions => Set<UserSessionEntity>();
    public DbSet<ChannelAgentEntity> ChannelAgents => Set<ChannelAgentEntity>();
    public DbSet<MemoryEntity> Memories => Set<MemoryEntity>();
    public DbSet<ReadCursorEntity> ReadCursors => Set<ReadCursorEntity>();
    public DbSet<ThreadReadCursorEntity> ThreadReadCursors => Set<ThreadReadCursorEntity>();
    public DbSet<DaemonDeliveryEntity> DaemonDeliveries => Set<DaemonDeliveryEntity>();
    public DbSet<DaemonMachineEntity> DaemonMachines => Set<DaemonMachineEntity>();
    public DbSet<PushDeviceEntity> PushDevices => Set<PushDeviceEntity>();
    public DbSet<ChannelNotifyEntity> ChannelNotify => Set<ChannelNotifyEntity>();
    public DbSet<AgentRunEntity> AgentRuns => Set<AgentRunEntity>();
    public DbSet<ActionCardEntity> ActionCards => Set<ActionCardEntity>();
    public DbSet<AgentSessionEntity> AgentSessions => Set<AgentSessionEntity>();
    public DbSet<ReactionEntity> Reactions => Set<ReactionEntity>();
    public DbSet<AgentReplyEntity> AgentReplies => Set<AgentReplyEntity>();
    public DbSet<AttachmentEntity> Attachments => Set<AttachmentEntity>();
    public DbSet<WorkflowCheckpointEntity> WorkflowCheckpoints => Set<WorkflowCheckpointEntity>();
    public DbSet<SavedFlowEntity> SavedFlows => Set<SavedFlowEntity>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        base.OnModelCreating(b);
        b.Entity<AppUser>().Property(u => u.DisplayName).HasMaxLength(60);
        b.Entity<AppUser>().Property(u => u.AvatarType).HasMaxLength(20);
        b.Entity<AppUser>().Property(u => u.NotifyMentions).HasDefaultValue(true);
        b.Entity<AppUser>().Property(u => u.NotifyPrivate).HasDefaultValue(true);
        b.Entity<AppUser>().Property(u => u.NotifyTasks).HasDefaultValue(true);
        b.Entity<AgentRunEntity>().HasIndex(r => r.StartedAt);
        b.Entity<AgentRunEntity>().HasIndex(r => new { r.Agent, r.StartedAt });
        b.Entity<AgentRunEntity>().Property(r => r.Agent).HasMaxLength(100);
        b.Entity<AgentRunEntity>().Property(r => r.Kind).HasMaxLength(20);
        b.Entity<AgentRunEntity>().Property(r => r.Model).HasMaxLength(200);
        b.Entity<AgentRunEntity>().Property(r => r.Error).HasMaxLength(2000);
        b.Entity<AgentSessionEntity>().HasKey(s => new { s.ChannelId, s.Agent });
        b.Entity<AgentSessionEntity>().Property(s => s.Agent).HasMaxLength(100);
        b.Entity<ChannelNotifyEntity>().HasKey(n => new { n.UserName, n.ChannelId });
        b.Entity<ChannelNotifyEntity>().Property(n => n.Level).HasMaxLength(10);
        b.Entity<PushDeviceEntity>().HasIndex(d => d.Token).IsUnique();
        b.Entity<PushDeviceEntity>().HasIndex(d => d.UserName);
        b.Entity<PushDeviceEntity>().HasIndex(d => d.Sid);
        b.Entity<PushDeviceEntity>().Property(d => d.Kind).HasMaxLength(10);
        b.Entity<PushDeviceEntity>().Property(d => d.Token).HasMaxLength(1000);
        b.Entity<ChannelEntity>().HasIndex(c => c.Name).IsUnique();
        b.Entity<ChannelEntity>().HasIndex(c => c.DirectKey).IsUnique();
        // (ChannelId, Id): i non letti (Id > cursore) si contano leggendo solo i messaggi nuovi, non tutta la storia del canale.
        b.Entity<MessageEntity>().HasIndex(m => new { m.ChannelId, m.Id });
        // (ChannelId, At): statistiche giornaliere e log agente filtrano per canale e finestra temporale senza scansionare tutta la storia.
        b.Entity<MessageEntity>().HasIndex(m => new { m.ChannelId, m.At });
        // Feed della pagina Attività: ultimo messaggio e non letti fuori dai thread di ogni canale letti dal solo indice (index-only scan).
        b.Entity<MessageEntity>().HasIndex(m => new { m.ChannelId, m.Id }, "IX_Messages_ChannelId_Id_Roots")
            .IncludeProperties(m => new { m.Author, m.Kind }).HasFilter("\"ParentId\" IS NULL");
        // Feed della pagina Attività: thread in cui l'utente ha scritto (radice o risposta) letti dall'indice senza scansionare Messages.
        b.Entity<MessageEntity>().HasIndex(m => new { m.Author, m.ChannelId, m.Id }, "IX_Messages_Author_ChannelId_Id")
            .IncludeProperties(m => m.ParentId);
        b.Entity<MessageEntity>().HasIndex(m => new { m.ChannelId, m.Author, m.ClientId }).IsUnique().HasFilter("\"ClientId\" IS NOT NULL");
        b.Entity<MessageEntity>().HasIndex(m => m.ParentId).HasFilter("\"ParentId\" IS NOT NULL");
        // Ricerca full-text dei messaggi (to_tsvector 'simple': nessuna lingua imposta, parole intere).
        b.Entity<MessageEntity>().HasIndex(m => m.Text).HasMethod("GIN").IsTsVectorExpressionIndex("simple");
        b.Entity<MessageMentionEntity>().HasKey(m => new { m.MessageId, m.Handle });
        b.Entity<MessageMentionEntity>().Property(m => m.Handle).HasMaxLength(256);
        b.Entity<MessageMentionEntity>().HasIndex(m => new { m.Handle, m.ChannelId, m.MessageId });
        b.Entity<MessageMentionEntity>().HasOne(m => m.Message).WithMany().HasForeignKey(m => m.MessageId).OnDelete(DeleteBehavior.Cascade);
        b.Entity<ReadCursorEntity>().HasKey(r => new { r.UserName, r.ChannelId });
        b.Entity<ThreadReadCursorEntity>().HasKey(r => new { r.UserName, r.RootId });
        b.Entity<DaemonDeliveryEntity>().HasIndex(d => new { d.Owner, d.Sid });
        b.Entity<DaemonMachineEntity>().HasKey(m => m.Sid);
        b.Entity<DaemonMachineEntity>().HasIndex(m => m.Owner);
        // (ChannelId, UpdatedAt): copre sia il filtro per canale che l'ordinamento per aggiornamento recente (Attività e pagina Task).
        b.Entity<TaskEntity>().HasIndex(t => new { t.ChannelId, t.UpdatedAt });
        b.Entity<A2ASessionEntity>().HasIndex(s => new { s.Agent, s.Key }).IsUnique();
        b.Entity<A2AExchangeEntity>().HasIndex(e => new { e.Agent, e.Caller, e.ContextId, e.Id });
        b.Entity<TaskEntity>().HasIndex(t => t.MessageId).IsUnique().HasFilter("\"MessageId\" IS NOT NULL"); // un messaggio, al massimo un task
        b.Entity<ChannelMemberEntity>().HasKey(m => new { m.ChannelId, m.UserName });
        b.Entity<ChannelAgentEntity>().HasKey(a => new { a.ChannelId, a.AgentName });
        b.Entity<ChannelMemberEntity>().HasIndex(m => m.UserName);
        b.Entity<UserSessionEntity>().HasIndex(s => s.UserName);
        b.Entity<MemoryEntity>().HasIndex(m => new { m.Scope, m.ChannelId });
        b.Entity<MemoryEntity>().HasIndex(m => new { m.Scope, m.AgentName });
        b.Entity<ActionCardEntity>().HasIndex(c => c.ChannelId);
        b.Entity<ActionCardEntity>().HasIndex(c => c.MessageId).IsUnique(); // un messaggio porta al massimo una card
        b.Entity<ActionCardEntity>().HasIndex(c => c.TaskId).HasFilter("\"TaskId\" IS NOT NULL");
        b.Entity<ActionCardEntity>().Property(c => c.Author).HasMaxLength(100);
        b.Entity<ActionCardEntity>().Property(c => c.Question).HasMaxLength(CardRules.MaxQuestion);
        b.Entity<ActionCardEntity>().Property(c => c.Audience).HasMaxLength(256);
        b.Entity<ActionCardEntity>().Property(c => c.AnsweredBy).HasMaxLength(256);
        b.Entity<ActionCardEntity>().Property(c => c.Other).HasMaxLength(CardRules.MaxOther);
        b.Entity<ActionCardEntity>().Property(c => c.SecretName).HasMaxLength(64);
        b.Entity<ActionCardEntity>().Property(c => c.RecipientOwner).HasMaxLength(256);
        b.Entity<ActionCardEntity>().Property(c => c.Machine).HasMaxLength(100);
        b.Entity<ActionCardEntity>().Property(c => c.KeyX).HasMaxLength(64);
        b.Entity<ActionCardEntity>().Property(c => c.KeyY).HasMaxLength(64);
        b.Entity<ActionCardEntity>().Property(c => c.Sealed).HasMaxLength(SecretRules.MaxJwe);
        // Segreti da consegnare a un computer: il daemon li chiede per la sua sessione.
        b.Entity<ActionCardEntity>().HasIndex(c => new { c.RecipientOwner, c.KeyX }).HasFilter("\"Sealed\" IS NOT NULL");
        b.Entity<DaemonMachineEntity>().Property(m => m.KeyX).HasMaxLength(64);
        b.Entity<DaemonMachineEntity>().Property(m => m.KeyY).HasMaxLength(64);
        b.Entity<ReactionEntity>().HasKey(r => new { r.MessageId, r.UserName, r.Emoji });
        b.Entity<ReactionEntity>().HasIndex(r => new { r.ChannelId, r.MessageId });
        b.Entity<ReactionEntity>().Property(r => r.UserName).HasMaxLength(256);
        b.Entity<ReactionEntity>().Property(r => r.Emoji).HasMaxLength(16);
        b.Entity<AgentReplyEntity>().HasKey(r => r.MessageId);
        b.Entity<AgentReplyEntity>().Property(r => r.MessageId).ValueGeneratedNever(); // l'id del messaggio
        b.Entity<AgentReplyEntity>().HasIndex(r => r.ChannelId);
        b.Entity<AgentReplyEntity>().Property(r => r.Agent).HasMaxLength(100);
        b.Entity<AgentReplyEntity>().Property(r => r.Model).HasMaxLength(200);
        b.Entity<AttachmentEntity>().HasKey(a => a.Id);
        b.Entity<AttachmentEntity>().HasIndex(a => a.ChannelId);
        b.Entity<AttachmentEntity>().Property(a => a.Id).HasMaxLength(32);
        b.Entity<AttachmentEntity>().Property(a => a.UploadedBy).HasMaxLength(256);
        b.Entity<AttachmentEntity>().Property(a => a.FileName).HasMaxLength(MessageMedia.MaxFileName);
        b.Entity<AttachmentEntity>().Property(a => a.ContentType).HasMaxLength(20);
        b.Entity<WorkflowCheckpointEntity>().Property(c => c.SessionId).HasMaxLength(WorkflowCheckpointStore.MaxSessionId);
        b.Entity<WorkflowCheckpointEntity>().Property(c => c.CheckpointId).HasMaxLength(32);
        b.Entity<WorkflowCheckpointEntity>().Property(c => c.ParentId).HasMaxLength(32);
        b.Entity<WorkflowCheckpointEntity>().HasIndex(c => new { c.SessionId, c.CheckpointId }).IsUnique();
        b.Entity<WorkflowCheckpointEntity>().HasIndex(c => new { c.SessionId, c.Id }); // indice della sessione in ordine di commit
        b.Entity<TaskEntity>().Property(t => t.FlowPlan).HasColumnType("jsonb");
        b.Entity<TaskEntity>().Property(t => t.FlowResults).HasColumnType("jsonb");
        b.Entity<SavedFlowEntity>().Property(f => f.Name).HasMaxLength(FlowRules.MaxName);
        b.Entity<SavedFlowEntity>().Property(f => f.Description).HasMaxLength(FlowRules.MaxDescription);
        b.Entity<SavedFlowEntity>().Property(f => f.Coordinator).HasMaxLength(FlowRules.MaxAgent);
        b.Entity<SavedFlowEntity>().Property(f => f.Phases).HasColumnType("jsonb");
        b.Entity<SavedFlowEntity>().Property(f => f.CreatedBy).HasMaxLength(256);
        b.HasPostgresExtension("vector");
    }
}
