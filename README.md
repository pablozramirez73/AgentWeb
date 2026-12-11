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

## Lavori degli agenti: coda, albero, limiti

Fondamenta dell'orchestratore (fase 1). Codice in `AgentWeb.Web/AgentQueue.cs`, `AgentWorker.cs`, `AgentActivity.cs`, `AgentLimits.cs`; test in `AgentWeb.Tests/Phase14OrchestrationFoundationTests.cs`.

- **Coda persistente**: ogni lavoro (risposta a una @menzione, task, ripresa dopo una scheda) è una riga di `AgentJobs` in Postgres, tolta solo a lavoro finito. Un riavvio o un deploy non perde nulla: all'avvio i job "in corso" tornano in attesa. Un job interrotto da un crash per 3 volte si abbandona (il suo task risulta fallito). Pensata per una sola istanza del server.
- **Albero delle esecuzioni**: in `AgentRuns` ogni lavoro ha `RunId`, `ParentRunId` e `RootRunId`. Una delega (`ask_agent`) e un lavoro messo in coda da un agente (menzione, task creato con uno strumento) sono figli di chi li ha avviati.
- **Limiti per lavoro**, dalla scheda dell'agente in Impostazioni (0 = default del server):

| Chiave | Default | Cosa fa |
|---|---|---|
| `Agents:TimeoutMinutes` | `30` | tempo massimo di un lavoro, deleghe comprese; oltre, il lavoro si ferma e il task risulta fallito (`0` = nessun limite) |
| `Agents:TokenBudget` | `0` | token massimi di un lavoro, deleghe comprese (`0` = nessun limite); controllati prima di ogni chiamata al modello |
| `Agents:QueueCapacity` | `5000` | job in attesa o in corso; oltre, la richiesta si rifiuta; se l'aveva fatta una persona, o è un task, nel canale si spiega perché (un task rifiutato resta "Da fare" e riparte da solo quando non ci sono più lavori in attesa, o al riavvio) |
| `Agents:MaxParallel` | numero di core | job eseguiti insieme |

Agenti daemon e A2A non riportano i token: per loro vale solo il tempo massimo (un budget su un agente daemon si ignora e si azzera). Una delega ha il tempo massimo del suo agente, dentro quello di chi ha delegato.
La coda presuppone **una sola istanza** del server: all'avvio tutti i job "in corso" si considerano interrotti. Con più repliche servirebbero lease per job, come in `DaemonBroker`.

## Piani, approvazioni e flussi

- **Piani**: nel turno di un suo task, un agente con il gruppo *Collaborare* può dividere il lavoro in passi con `plan_tasks`. Ogni passo è un sotto-task (`ParentTaskId`) affidato a un agente del canale e può dipendere da passi precedenti (`DependsOn`).
  - Un passo senza dipendenze parte subito (se non è da approvare); gli altri restano **In attesa** e partono, anche in parallelo, quando i passi da cui dipendono sono fatti. Un passo riceve nel prompt la richiesta generale e i risultati dei passi da cui dipende.
  - Se un passo fallisce o viene chiuso, falliscono con lui i passi che ne dipendono, senza partire.
  - Finiti i passi, il task torna all'agente che l'ha diviso: riceve i loro risultati e compone il risultato finale.
  - Limiti: 10 passi per piano, 20 passi in tutto per task, un passo può dividersi a sua volta al massimo 2 livelli.
- **Approvazioni**: un passo con `approval: true`, quando è pronto, aspetta **In attesa** che una persona lo approvi ("Approva", o spostandolo in "Da fare"). Nel canale compare l'avviso.
- **Flussi**: sequenze di passi definite una volta e riusate. `{input}` in titolo e descrizione diventa il testo con cui si avvia il flusso.
  - Si gestiscono con l'API `/api/workspace/flows` (`GET`, `POST`, `PUT /{id}`, `DELETE /{id}`, `POST /{id}/run` con `channelId` e `input`) o con i tool MCP `list_flows`, `save_flow`, `run_flow`.
  - Avviato da una persona, un flusso crea un task contenitore che si chiude da solo con i risultati dei passi (fallito se un passo non è riuscito).
  - Un agente può usarlo come piano del suo task (`list_flows`, `run_flow`).
  - Gli agenti dei passi devono essere nel canale; un flusso si rifiuta prima di creare qualsiasi task.

## Orchestrazioni

La pagina **Orchestrazioni** (`/orchestrations`, nel binario e nel menu "Altro" dell'app) mostra solo i canali che vedi e ha tre schede:

- **Piani**: i task divisi in passi, con l'avanzamento, gli stati, le dipendenze, i risultati e il pulsante *Approva* sui passi in attesa.
- **Flussi**: in cima *Audit del codice* (vedi la sezione sotto), poi l'editor dei flussi riutilizzabili (passi con agente, "dopo i passi", approvazione; `{input}` diventa il testo di partenza) e avvio in un canale.
- **Lavori**: albero degli ultimi lavori degli agenti (deleghe, passi, job messi in coda da un agente), con durata, errori e token del sotto-albero. API: `GET /api/workspace/runs?roots=30`.

Da terminale: `agentweb flow list|show|run|save --file F.json|delete`, `agentweb audit start <canale> <bersaglio>`, `agentweb task approve <id>`, `agentweb run list` e `agentweb a2a card <agente>` (scheda di un agente esposto; lo stesso token di `agentweb token create` vale per MCP e A2A).

Server della CLI solo in `https://` (`http://` solo verso questo computer, es. `http://localhost:5294`): password, token e lavori del daemon non viaggiano in chiaro. Il daemon interrompe un runtime che non risponde entro `--timeout` minuti (default 14: il server aspetta al massimo 15) e, se la rete cade mentre invia il risultato, riprova per circa un minuto; poi lo tiene pronto per la riconsegna del server, senza rieseguire il runtime.

Log della CLI e del daemon: JSON in `~/.config/agentweb/logs/agentweb.log` (0600, ruotato a 5 MB × 7), `agentweb log tail [--level warn]`, `-v` o `--log-level debug` per vedere anche le richieste HTTP sul terminale. Mai testi, prompt, token o segreti; email mascherate.

## Audit del codice (orchestratore)

`POST /api/workspace/audits` con `{ channelId, target }` — oppure `agentweb audit start <canale> <bersaglio>`, oppure il tool MCP `start_audit`. Alla prima chiamata crea gli agenti che mancano (`bug-auditor`, `security-auditor`, `performance-auditor`, `audit-lead`, vedi `AuditTeam.cs`) con il modello scelto in configurazione (`Audit__Llm__Kind`, `Audit__Llm__Url`, `Audit__Llm__DefaultModel`, `Audit__Llm__ApiKey`; mai un daemon, mai copiato da un altro agente: senza, il primo audit si rifiuta). Il primo audit lo avvia un admin, salva il flusso `audit-completo` e li aggiunge al canale; poi avvia i quattro passi: i tre revisori lavorano in parallelo, il coordinatore compone il verdetto dai loro risultati. Le chiamate successive riusano agenti e flusso, senza duplicati. Il bersaglio è il codice incollato o un URL pubblico: i revisori non hanno accesso al disco del server né al repository (le regole `Files` valgono solo nella cartella di ogni agente), e quello che non possono aprire lo riportano come `NO ACCESS` invece di inventare finding. Gli agenti già esistenti con quei nomi tengono il loro prompt: per avere queste regole va aggiornato a mano.

- I tre revisori rispondono con blocchi `FINDING n / severity / file / what / why / fix` (`NO FINDINGS` se non trovano nulla): è il formato che il coordinatore sa unire.
- Serve che il canale sia tuo: gli agenti vanno aggiunti al canale, e questo lo può fare solo chi lo ha creato (`403` altrimenti, senza creare né agenti né flusso).
- I revisori hanno i gruppi *Collaborare*, *Leggere il canale*, *Memoria* e *Web*; si modificano come qualsiasi agente dalla pagina Agenti (prompt compreso).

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
