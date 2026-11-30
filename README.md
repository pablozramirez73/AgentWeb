# AgentWeb

Workspace di canali, messaggi, task e agenti (web Blazor, app MAUI, CLI `agentweb`).

Interfaccia: sistema visivo "Pastel Pop & Bubbly Bento". Token, raggi e classi riutilizzabili sono in [`DESIGN_SYSTEM.md`](DESIGN_SYSTEM.md).

## Collegare Claude Code al server MCP di AgentWeb

AgentWeb espone un server MCP su `/mcp` (`AgentWeb.Web/Program.cs`, tool in `AgentWeb.Web/McpTools.cs`):

| | |
|---|---|
| Trasporto | HTTP Streamable, stateless |
| URL | `<server>/mcp`, in locale `http://localhost:5294/mcp` (profilo `http` di `launchSettings.json`) |
| Autenticazione | `Authorization: Bearer awt_<id>_<segreto>` (token API personale) |
| Tool | `list_channels`, `read_messages`, `send_message`, `list_tasks`, `create_task`, `set_task_status`, `list_agents`, `ask_agent`, … |

Ogni tool lavora con l'utente del token: stessi permessi di web, app e CLI (canali privati compresi). Senza token `/mcp` risponde 401.

Il file [`.mcp.json`](.mcp.json) nella root registra il server per Claude Code con il nome `claude`. Non contiene segreti: URL e token arrivano da variabili d'ambiente.

| Variabile | Obbligatoria | Default |
|---|---|---|
| `AGENTWEB_MCP_URL` | no | `http://localhost:5294/mcp` |
| `AGENTWEB_MCP_TOKEN` | sì | — |

### Passi

1. **Crea un token API** (viene mostrato una sola volta):
   - dal web: pagina **Dispositivi** (`/devices`) → *Token per agenti esterni (MCP)* → *Crea token*;
   - oppure da CLI: `agentweb login --server <url> --email <email>` e poi `agentweb token create claude-code`.
2. **Esporta le variabili** nella shell da cui avvii Claude Code (non metterle in file versionati):
   ```bash
   export AGENTWEB_MCP_TOKEN='awt_...'
   export AGENTWEB_MCP_URL='https://agentweb.example.com/mcp'   # ometti per usare localhost:5294
   ```
   Per una sessione Claude Code nel cloud, impostale tra le variabili d'ambiente dell'environment.
3. **Avvia Claude Code nella root del repo.** Al primo avvio chiede di approvare i server MCP del progetto definiti in `.mcp.json`: accetta `claude`.
4. **Verifica**: `claude mcp list` deve mostrare `claude` come connesso; dentro Claude Code, `/mcp` elenca i tool (es. `mcp__claude__list_channels`).

### Problemi comuni

- **401 Unauthorized**: `AGENTWEB_MCP_TOKEN` mancante, sbagliato o revocato (i token compaiono come sessioni "Token" in `/devices` e si revocano da lì).
- **Server non raggiungibile**: AgentWeb non è avviato (`dotnet run --project AgentWeb.Web`) oppure `AGENTWEB_MCP_URL` punta all'host sbagliato. Il path deve terminare con `/mcp`.
- **Server duplicato**: se in passato hai usato il comando suggerito da web/CLI (`claude mcp add --transport http agentweb …`), avrai anche un server `agentweb` con gli stessi tool. Rimuovilo con `claude mcp remove agentweb` se usi `.mcp.json`.
