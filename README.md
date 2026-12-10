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

## A2A: agenti remoti ed esposti

- **Agenti remoti** (Impostazioni → agenti A2A), da client:
  - La Agent Card si legge al più ogni 10 minuti. Descrizione e competenze compaiono nell'elenco degli agenti del canale, così chi delega o fa un piano sceglie l'agente giusto.
  - Ogni conversazione riusa il suo `contextId`, salvato in `A2ASessions`: uno per task, per thread o per canale, uno a parte per le deleghe.
  - Se l'agente remoto chiede un chiarimento (`input-required`), la richiesta dopo continua lo stesso task A2A. In un task, il task passa a chi l'ha chiesto e la sua risposta nel thread lo restituisce all'agente remoto.
  - Lavori lunghi: in streaming se la card lo dichiara, altrimenti si controlla lo stato del task finché non finisce. Il tempo massimo del lavoro ferma l'attesa e chiede all'agente remoto di annullare il task.
- **Agenti esposti** (protocollo A2A, `/a2a/<nome>`):
  - Ogni richiesta è un task A2A: inviato, in lavorazione, risultato come artifact, completato o fallito. Si può seguire in streaming.
  - Valgono tempo massimo e budget di token dell'agente, e ogni chiamata compare nello storico dei lavori (tipo `a2a`).
  - Stesso `contextId` e stesso utente: l'agente vede gli ultimi 10 scambi della conversazione (`A2AExchanges`, al massimo 50 per conversazione). Un `contextId` usato da un altro utente non apre la conversazione di nessuno.
  - Le *competenze pubbliche* della scheda dell'agente diventano le skill della card.
  - I task A2A in corso stanno in memoria (`InMemoryTaskStore`): un riavvio interrompe quelli non finiti. Le conversazioni restano nel DB.

## Training RL di agenti esterni (Lightning)

Gateway compatibile con il server di [Agent Lightning](https://github.com/microsoft/agent-lightning) (Microsoft, MIT), allineato al codice originale al commit `6d7f272` (v1.0.3). È una reimplementazione in ASP.NET Core dal contratto HTTP: nessun codice copiato, nessuna affiliazione con Microsoft.

L'agente non importa nulla e non cambia codice: usa la base URL OpenAI-compatibile che riceve. Il gateway inoltra le chiamate al modello e le registra come eventi `model_request`. Il trainer Python originale (verl) e il suo controller funzionano senza modifiche puntando la base URL a `<server>/agl`.

Codice in `AgentWeb.Web/Lightning/`, test in `AgentWeb.Tests/LightningTests.cs`.

### Cosa c'è e cosa no

| Componente | Stato |
|---|---|
| Rollout (`queuing → running → succeeded\|failed`), eventi per attempt, registro modelli, cursore dei terminali | ✅ in memoria |
| Eventi in formato `triplet` (token id + logprobs, dedupe per prompt) e gestione `routed_experts` (MoE) | ✅ |
| Proxy: modello forzato, temperatura/top_p/top_k/min_p per `train`/`val`, `return_token_ids`, `logprobs` in train, ritenti con backoff, pin del rollout su un endpoint, annullamento se l'agente si disconnette | ✅ |
| Score centering: solo i parametri della richiesta e i campi nel triplet | ✅ |
| `pause`/`resume`/`state` (429 + `Retry-After` durante la pausa) | ✅ |
| Controller locale: agenti come sottoprocessi, `env_map` sui path di `input`, timeout, arresto pulito | ✅ |
| Controller Kubernetes (Job da template Jinja) | ❌ si può usare quello Python originale contro questo gateway |
| Trainer (verl, vLLM, advantage/loss per rollout, async collection) | ❌ resta il trainer Python originale |

### Configurazione (sezione `Lightning`, disattivata di default)

```json
"Lightning": {
  "Enabled": true,
  "DefaultProxy": {
    "ModelName": "Qwen/Qwen2.5-1.5B-Instruct",
    "Train": { "Temperature": 1.0 },
    "Val": { "Temperature": 0.7 }
  },
  "Controller": {
    "Enabled": true,
    "PublicBaseUrl": "http://localhost:5294",
    "MaximumSize": 50,
    "Agents": {
      "calc": { "Command": "python", "Arguments": [ "agents/calc.py" ], "WorkingDirectory": "/srv/agents" }
    },
    "PythonExecutable": "/srv/venv/bin/python",
    "AllowedAgentModules": [ "examples.calc_x" ]
  }
}
```

La chiave va in variabile d'ambiente, mai nei file: `Lightning__Key=...`. Se è vuota l'autenticazione è disattivata e il server lo scrive nei log all'avvio (solo sviluppo).

`DefaultProxy.ModelName` deve coincidere con il nome che il trainer registra via `POST /api/models` (in verl: `actor_rollout_ref.model.path`). Il campo `model` mandato dall'agente viene sovrascritto.

### Rotte (prefisso `/agl`; chiave con `Authorization: Bearer <key>` o `x-api-key`)

| Rotta | Uso |
|---|---|
| `GET /agl/healthz` | senza chiave |
| `POST /agl/api/rollouts` · `GET /agl/api/rollouts?state_in=queuing&state_in=running&limit=` | crea una lista (idempotente se passi `rollout_id`) / elenca |
| `GET /agl/api/rollouts/terminal?after=&limit=` | `{items, next_after, total_terminal}` in ordine di completamento |
| `GET /agl/api/rollouts/{id}` | `{rollout, attempts}` |
| `PATCH /agl/api/rollouts/{id}` | solo `{"status": {...}}`; transizioni non valide → 409 |
| `DELETE /agl/api/rollouts/{id}` | idempotente, 204 |
| `POST /agl/api/rollouts/{id}/attempt/{a}/events` | un evento (`reward`, …) |
| `GET /agl/api/rollouts/{id}/events?event_type=&format=triplet&include_routed_experts=` | eventi dell'attempt corrente |
| `POST\|DELETE /agl/api/models` | endpoint di inferenza `{model, endpoint, version}` |
| `POST /agl/proxy/pause` · `POST /agl/proxy/resume` · `GET /agl/proxy/state` | pausa prima dell'update dei pesi |
| `POST /agl/proxy/rollout/{id}/attempt/{a}/mode/{train\|val}/openai/v1/{chat/completions\|completions}` | base URL dell'agente |

### Agenti lanciati dal controller

`config.local.agent_class` sceglie una voce di `Agents` per nome. In alternativa può indicare una classe Python `modulo:Classe` dell'originale, eseguita con il worker di `agentlightning`: serve `PythonExecutable` e il modulo deve stare in `AllowedAgentModules`. Il payload non può mai indicare un comando arbitrario.

L'agente parte con un ambiente pulito, senza connection string né segreti del server: le variabili da passargli si aggiungono con `PassThroughEnvironment`. Riceve inoltre:

| Variabile | Valore |
|---|---|
| `AGL_OPENAI_BASE_URL`, `OPENAI_BASE_URL` | base URL del proxy per questo rollout (attempt `0`) |
| `AGL_KEY`, `OPENAI_API_KEY` | chiave del gateway, che non viene mai inoltrata all'upstream |
| `AGL_EVENT_URL` | dove inviare il reward: `{"event_type":"reward","data":{"value":1.0}}` |
| `AGL_ROLLOUT_ID`, `AGL_MODE`, `AGL_INPUT` | contesto (`AGL_INPUT` è JSON) |
| `env_map` | `NOME → "input.a.b"` (valore preso dall'input del rollout) oppure un letterale; non può sovrascrivere `AGL_*`/`OPENAI_*` |

Exit code 0 = `succeeded`; qualunque altro = `failed` con la coda di stderr. Oltre `timeout_seconds` il processo viene terminato con tutto l'albero.

### Verifica con il codice Python originale

`tools/lightning-compat/run.sh` avvia AgentWeb con `/agl` attivo e un finto server vLLM. Poi riproduce le chiamate del trainer verl (`agl_rollout_manager.py`, `trainer.py`) e valida ogni risposta con i modelli Pydantic di `agentlightning`. Le fasi sono due:

- `upstream`: i rollout li esegue il `LocalReconciler` Python originale;
- `dotnet`: li esegue il controller .NET.

```bash
dotnet build AgentWeb.Web -c Release
```

```bash
AGL_PYTHON=/percorso/venv/bin/python AGENTWEB_TEST_PG='Host=localhost;Username=...;Password=...;Database=postgres' tools/lightning-compat/run.sh upstream
```

```bash
AGL_PYTHON=/percorso/venv/bin/python AGENTWEB_TEST_PG='Host=localhost;Username=...;Password=...;Database=postgres' tools/lightning-compat/run.sh dotnet
```

`AGL_PYTHON` deve avere `agentlightning` installato (verificato con 1.0.3, commit `6d7f272`: 29/29 controlli in entrambe le fasi). Non gira in CI.

### Differenze volute rispetto all'originale

- **Controller**: comandi solo da allowlist e ambiente pulito. L'originale importa qualunque `agent_class` e passa all'agente tutto l'ambiente del server.
- **Store**: con lock, perché Kestrel è multi-thread. Gli id sono validati (`[A-Za-z0-9._:-]`) e c'è un tetto di eventi per attempt (`MaxEventsPerAttempt`).
- **Proxy**: `Endpoint`/`ApiKey` opzionali come upstream di fallback quando non ci sono server registrati.

### Limiti

- **Stato in memoria**: si perde a ogni riavvio. Con più repliche (Redis), `/agl` va instradato sempre alla stessa.
- **Chiave unica**: chi ha la chiave legge e scrive gli eventi di qualunque rollout di cui conosce l'id. Non esiste un'identità per agente.
- **Streaming**: non supportato, come nell'originale (400).
