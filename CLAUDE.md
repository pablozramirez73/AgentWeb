# CLAUDE.md

Istruzioni per Claude Code su questo repo. Rispondi in italiano, tecnico e conciso.

## Struttura (.NET 11, `AgentWeb.sln`)

| Progetto | Ruolo |
|---|---|
| `AgentWeb.Web` | Server ASP.NET Core: Blazor, API, hub SignalR, MCP (`/mcp`), A2A, gateway Lightning (`/agl`), EF Core + Postgres (pgvector) |
| `AgentWeb.Web.Client` | Blazor WebAssembly |
| `AgentWeb.Shared` | Razor class library condivisa (pagine, servizi, i18n in `i18n/*.json`) |
| `AgentWeb` | App MAUI Blazor Hybrid: `net11.0-android` sempre, `net11.0-ios` solo fuori da Linux |
| `AgentWeb.Cli` | CLI `agentweb` (dotnet tool) |
| `AgentWeb.Tests` | xUnit + `WebApplicationFactory`, Postgres reale |

UI: segui [`DESIGN_SYSTEM.md`](DESIGN_SYSTEM.md). Dettagli su MCP e Lightning in [`README.md`](README.md).

## Comandi

```bash
dotnet build AgentWeb.Web -c Release
dotnet run --project AgentWeb.Web                     # http://localhost:5294
dotnet test AgentWeb.Tests/AgentWeb.Tests.csproj -c Release   # come in CI
dotnet test AgentWeb.Tests/AgentWeb.Tests.csproj --filter "FullyQualifiedName~LightningTests"
```

- I test creano un DB usa-e-getta: servono `AGENTWEB_TEST_PG` (es. `Host=localhost;Username=agentweb;Password=agentweb;Database=postgres`) oppure gli user-secrets `ConnectionStrings:Default` di `AgentWeb.Web`. Il ruolo deve avere `CREATEDB`.
- Non compilare la soluzione intera su Linux/CI: l'app MAUI non serve al server. La CI (`.github/workflows/ci.yml`) esegue `AgentWeb.Tests` con `pgvector/pgvector:pg17` e compila l'immagine dal `Dockerfile`, senza pubblicarla.
- Migrazioni EF in `AgentWeb.Web/Migrations/`, applicate all'avvio (`Database.MigrateAsync`). Nuova migrazione: `dotnet ef migrations add <Nome> --project AgentWeb.Web`.
- Nel container cloud l'SDK .NET 11 può non essere scaricabile (proxy): in quel caso dichiaralo e non affermare che build/test passano.

### App MAUI iOS (solo macOS con Xcode)

```bash
dotnet build AgentWeb/AgentWeb.csproj -f net11.0-ios -c Release \
  -p:RuntimeIdentifier=ios-arm64 -p:AgentWebServer=https://<server>/
```

- `AgentWebServer` (default `http://localhost:5294/`) è compilato nell'app come `AssemblyMetadata`.
- Opzionali: `-p:ApnsPush=true` (richiede account Apple a pagamento), `-p:CoreClr=true` (CoreCLR al posto di Mono, sperimentale).
- Simulatore e device si comportano diversamente (push, camera, permessi): verifica sul device quando conta.
- Script e skill: `iphone_build.sh` (skill `ios-build`), `android_build.sh` (skill `android-build`).

## Server MCP

- Endpoint `/mcp` (HTTP Streamable, stateless) in `AgentWeb.Web/Program.cs`, tool in `AgentWeb.Web/McpTools.cs`.
- Auth `Authorization: Bearer awt_<id>_<segreto>`; ogni tool agisce con i permessi dell'utente del token. Senza token: 401.
- `.mcp.json` registra il server come `claude` leggendo `AGENTWEB_MCP_URL` (default `http://localhost:5294/mcp`) e `AGENTWEB_MCP_TOKEN` dall'ambiente. Non scrivere mai il token in file versionati.

## Deploy

- Immagine Docker dal `Dockerfile` (publish di `AgentWeb.Web`, porta 8080, volume `/data`, health check `GET /healthz`).
- Sul VPS: `/opt/agentweb/deploy/compose.yaml`, build da `/opt/agentweb/src`. Configurazione solo da variabili d'ambiente (`ConnectionStrings__Default`, `Redis`, `AgentSettings__Path`, `Lightning__Key`, …), mai nell'immagine.
- Il deploy è un'azione irreversibile verso produzione: non eseguirlo senza conferma esplicita.

## Segreti e identità

- Nessun segreto nel repo: connection string, token, chiavi API, chiavi VAPID (`vapid-keys.json`), `agentsettings.json`. In locale usa user-secrets o variabili d'ambiente.
- Nessuna identità di firma Apple (certificati, provisioning profile, team ID) nel repo né nel `.csproj`: si passano da riga di comando o dal keychain locale.
- Niente PII nei log (email, contenuto dei messaggi, token).

## Principi di codice

- Nullable reference types attivi: niente `null` non intenzionali, validazione ai confini (endpoint, hub, tool MCP).
- Async end-to-end con `CancellationToken`; mai `.Result`/`.Wait()`.
- Tieni separati dominio, applicazione e infrastruttura (EF/HTTP/IO) nel codice nuovo; DI esplicita, niente service locator. Nessun refactor non richiesto.
- Errori API come `ProblemDetails`; eccezioni gestite al confine, mai ingoiate, loggate con `ILogger` e contesto di correlazione.
- Paginazione ed evitare N+1 nelle query EF.
- Ogni modifica arriva con test xUnit nuovi o aggiornati in `AgentWeb.Tests`.
- Nessuna libreria NuGet nuova senza conferma. Cerca nel repo prima di usare un simbolo: non inventare API.

## Modo di lavorare

- Task lunghi o ambigui: prima un piano breve a step, max 3 domande mirate, poi procedi con assunzioni esplicite.
- Root cause, non sintomi: controlla anche i call path simili.
- Prima di dichiarare "fatto": build e test realmente eseguiti, con l'esito riportato. Se non puoi eseguirli, dillo.
