namespace AgentWeb.Shared.Workspace;

// Daemon (`agentweb daemon`): processo sul computer di un utente che esegue gli agenti legati a lui con runtime locali
// (claude, codex, qualsiasi comando che legge il prompt da stdin e scrive la risposta su stdout).
// Il server non esegue nulla e non dà credenziali: il daemon prende il lavoro con il login dell'utente, come la CLI.
// Key: chiave pubblica P-256 del computer (coordinate in base64url): i segreti chiesti dai suoi agenti vengono cifrati per lei.
public sealed record DaemonPollRequest(string Machine, List<string> Runtimes, DaemonKey? Key = null);

public sealed record DaemonKey(string X, string Y);

// Agent: l'agente per cui si esegue (le sue variabili segrete, e solo le sue, arrivano al runtime). Null dai server vecchi.
public sealed record DaemonDelivery(string Id, string Runtime, string Prompt, string? Agent = null);

public sealed record DaemonResult(string? Text, string? Error);

public sealed record MachineDto(string Machine, List<string> Runtimes, DateTimeOffset LastSeen, int Running);

// Segreto cifrato (JWE compatto ECDH-ES + A256GCM) per questo computer: il daemon lo apre, lo salva in locale e conferma.
public sealed record SealedSecretDto(long Id, string Agent, string Name, string Jwe);

public sealed record SecretAckRequest(string? Error);
