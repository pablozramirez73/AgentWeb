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

## Training RL di agenti esterni (Lightning)

Gateway compatibile con il protocollo HTTP di [Agent Lightning](https://github.com/microsoft/agent-lightning) (Microsoft, MIT): reimplementazione in ASP.NET Core dal contratto, nessun codice copiato, nessuna affiliazione con Microsoft. L'agente non importa nulla e non cambia codice: basta che usi la base URL OpenAI-compatibile che riceve. Il gateway inoltra le chiamate al modello, le registra come eventi `model_request`, e un trainer RL esterno (es. verl in Python) le trasforma in campioni di training.

Codice in `AgentWeb.Web/Lightning/`, test in `AgentWeb.Tests/LightningTests.cs`.

### Cosa c'è e cosa no

| Componente | Stato |
|---|---|
| Rollout (`queuing → running → succeeded\|failed`), eventi append-only per attempt, registro modelli, cursore dei terminali | ✅ in memoria |
| Proxy OpenAI-compatibile: temperatura forzata per `train`/`val`, `logprobs` e `return_token_ids` (vLLM), streaming, disconnessione del client | ✅ |
| `pause`/`resume`/`state` con drain delle richieste in volo prima dell'update dei pesi | ✅ |
| Controller locale: agenti come sottoprocessi, timeout, arresto pulito | ✅ |
| Controller Kubernetes (Job da template Jinja) | ❌ non implementato |
| Integrazione col trainer (verl, vLLM, advantage/loss per rollout, async collection) | ❌ resta nel trainer Python, che parla con queste API |

### Configurazione (sezione `Lightning`, disattivata di default)

```json
"Lightning": {
  "Enabled": true,
  "TrainTemperature": 1.0,
  "ValTemperature": 0.0,
  "DefaultProxy": { "ModelName": "Qwen/Qwen2.5-1.5B-Instruct", "Endpoint": "http://localhost:8000/v1" },
  "Controller": {
    "Enabled": true,
    "PublicBaseUrl": "http://localhost:5294",
    "MaxConcurrent": 4,
    "Agents": {
      "calc": { "Command": "python", "Arguments": [ "agents/calc.py" ], "WorkingDirectory": "/srv/agents" }
    }
  }
}
```

La chiave va in variabile d'ambiente, mai nei file: `Lightning__Key=...`. Se è vuota l'autenticazione è disattivata e il server lo scrive nei log all'avvio (solo sviluppo).

### Rotte (tutte sotto `/agl`, chiave con `Authorization: Bearer <key>` o `x-api-key`)

| Rotta | Uso |
|---|---|
| `GET /agl/healthz` | senza chiave |
| `POST /agl/api/rollouts` · `GET /agl/api/rollouts?state_in=queuing,running` | crea (idempotente se passi `rollout_id`) / elenca |
| `GET /agl/api/rollouts/terminal?after=<cursor>&limit=` | terminali in ordine di completamento; risponde `{rollouts, cursor}` |
| `GET\|PATCH\|DELETE /agl/api/rollouts/{id}` | il PATCH accetta solo `{"status": {...}}`; transizioni non valide → 409 |
| `POST /agl/api/rollouts/{id}/attempt/{a}/events` · `GET /agl/api/rollouts/{id}/events?attemptId=` | eventi (`reward`, `model_request`, …) |
| `POST\|GET\|DELETE /agl/api/models` | endpoint di inferenza `{model, endpoint, version}` |
| `POST /agl/api/pause?timeoutSeconds=` · `POST /agl/api/resume` · `GET /agl/api/state` | drain prima dell'update dei pesi |
| `POST /agl/proxy/rollout/{id}/attempt/{a}/mode/{train\|val}/openai/v1/{path}` | base URL dell'agente |

### Agenti lanciati dal controller

`config.local.agent_class` sceglie una voce di `Lightning:Controller:Agents`: il payload non può mai indicare un comando arbitrario. L'agente parte con un ambiente pulito, senza connection string né segreti del server (aggiungine con `PassThroughEnvironment`), più queste variabili:

| Variabile | Valore |
|---|---|
| `AGL_OPENAI_BASE_URL`, `OPENAI_BASE_URL` | base URL del proxy per questo rollout/attempt |
| `AGL_KEY`, `OPENAI_API_KEY` | chiave del gateway, che non viene mai inoltrata all'upstream |
| `AGL_EVENT_URL` | dove inviare il reward: `{"event_type":"reward","data":{"value":1.0}}` |
| `AGL_ROLLOUT_ID`, `AGL_ATTEMPT_ID`, `AGL_MODE`, `AGL_INPUT` | contesto (`AGL_INPUT` è JSON) |

Exit code 0 = `succeeded`; qualunque altro = `failed` con la coda di stderr; oltre `timeout_seconds` il processo viene terminato con tutto l'albero.

### Limiti

- **Stato in memoria**: si perde a ogni riavvio. Con più repliche (Redis), `/agl` va instradato sempre alla stessa.
- **Chiave unica**: chi ha la chiave legge e scrive gli eventi di qualunque rollout di cui conosce l'id. Non esiste un'identità per agente.
- I nomi delle rotte seguono il protocollo ricostruito. Contro il trainer Python originale vanno verificati: il formato della risposta di `/rollouts/terminal` e il path di pause/resume possono differire.
