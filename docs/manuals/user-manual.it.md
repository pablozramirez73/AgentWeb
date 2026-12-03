# AgentWeb — Manuale per utenti e operatori (italiano)

Prodotto: AgentWeb · Versione: `b7b97e3` (output di `git describe --tags --always --dirty`) · Repository: https://github.com/pablozramirez73/AgentWeb

Questo manuale cita le etichette italiane, che il server mostra di default. Con l'impostazione `Language` a `en` le etichette diventano inglesi: le trovi nel manuale inglese (`docs/manuals/user-manual.en.md`).

Le righe marcate `UNVERIFIED: Rn` accompagnano un comando che l'autore non ha potuto eseguire. La sezione 12.2 spiega ogni codice.

## 1. Cosa fa il prodotto

AgentWeb è uno spazio di lavoro condiviso in cui persone e agenti AI parlano nei canali.
Scrivi messaggi, assegni task e ricevi risposte dagli agenti nello stesso posto.
Ogni agente usa il modello linguistico che un amministratore sceglie per lui.
Lo usi dal browser, dall'app Android o iPhone, oppure dal terminale.
Un amministratore gestisce un server per al massimo 5 persone.

## 2. Prima di iniziare

### 2.1 Requisiti

| Elemento | Versione | Come verificarla |
|---|---|---|
| .NET SDK (server, CLI, app) | 11.0 (`net11.0` in ogni `.csproj`) | `dotnet --version` |
| PostgreSQL con pgvector | immagine `pgvector/pgvector:pg17` (come in CI) | `docker image ls pgvector/pgvector` |
| Docker (facoltativo) | client verificato 29.9.3 | `docker --version` |
| Git | verificato 2.43.0 | `git --version` |
| Browser | un browser aggiornato | apri l'URL del server |
| Telefono Android (app) | Android 7.0, API 24 o successive | impostazioni del telefono |
| iPhone (app) | iOS 15.0 o successivo, più un Mac con Xcode | impostazioni del telefono |
| LLM per gli agenti (facoltativo) | Ollama su `http://localhost:11434` di default | `curl http://localhost:11434` |

Sulla macchina dell'autore mancavano l'SDK .NET e un daemon Docker attivo: `dotnet --version` ha stampato `bash: dotnet: command not found`. Le versioni minime vengono da `AgentWeb.Web/AgentWeb.Web.csproj`, `AgentWeb/AgentWeb.csproj` e `.github/workflows/ci.yml`.

### 2.2 Segnaposto usati nel manuale

| Segnaposto | Significato |
|---|---|
| `PG_PASSWORD` | password che scegli per l'utente PostgreSQL `agentweb` |
| `PG_HOST` | host di PostgreSQL visto dal server (`localhost` per 3.3) |
| `SERVER_URL` | indirizzo del tuo server AgentWeb, con `/` finale |
| `UI_LANGUAGE` | `it` per le etichette italiane, `en` per l'inglese |
| `EMAIL` | email di un account AgentWeb |
| `API_TOKEN` | token mostrato una volta da "Crea token" (sezione 7.4) |
| `CHANNEL` | id o nome di un canale |

## 3. Installazione

Tutti i comandi partono dalla root del repository, salvo diversa indicazione nella prima riga di commento.

### 3.1 Scarica il codice

1. Clona il repository.

```bash
# cwd: any folder
git clone https://github.com/pablozramirez73/AgentWeb.git
```

`UNVERIFIED: R3`

2. Entra nella cartella.

```bash
# cwd: the folder that contains AgentWeb/
cd AgentWeb
```

### 3.2 Database

1. Avvia PostgreSQL con pgvector in Docker.

```bash
# cwd: repository root
docker run -d --name agentweb-pg -e POSTGRES_USER=agentweb -e POSTGRES_PASSWORD=PG_PASSWORD -p 5432:5432 -v agentweb-pg:/var/lib/postgresql/data pgvector/pgvector:pg17
```

`UNVERIFIED: R2, R3`

Il server crea database e tabelle al primo avvio. L'utente PostgreSQL deve avere il permesso di creare database.

### 3.3 Server dal codice sorgente

1. Imposta la connection string nella shell da cui avvii il server.

```bash
# cwd: repository root
export ConnectionStrings__Default='Host=PG_HOST;Username=agentweb;Password=PG_PASSWORD;Database=agentweb'
```

2. Scegli la lingua dell'interfaccia.

```bash
# cwd: repository root
export Language=UI_LANGUAGE
```

3. Avvia il server.

```bash
# cwd: repository root
dotnet run --project AgentWeb.Web
```

`UNVERIFIED: R1`

Il server ascolta su `http://localhost:5294`. Senza connection string si ferma con `Manca ConnectionStrings:Default (Postgres).`

### 3.4 Server in Docker

1. Costruisci l'immagine.

```bash
# cwd: repository root
docker build -t agentweb .
```

`UNVERIFIED: R2, R3`

2. Avvia il container con un volume persistente.

```bash
# cwd: repository root
docker run -d --name agentweb -p 8080:8080 -v agentweb-data:/data -e ConnectionStrings__Default='Host=PG_HOST;Username=agentweb;Password=PG_PASSWORD;Database=agentweb' -e Language=UI_LANGUAGE agentweb
```

`UNVERIFIED: R2`

Dentro un container `localhost` è il container stesso: imposta `PG_HOST` su un nome che il container raggiunge, per esempio con entrambi i container su una stessa rete Docker. Il container ascolta sulla porta 8080 e tiene i suoi file in `/data`. L'immagine non contiene `curl`: configura l'health check (`GET /healthz`) nell'orchestratore.

### 3.5 Strumento da riga di comando `agentweb`

1. Crea il pacchetto dello strumento.

```bash
# cwd: repository root
dotnet pack AgentWeb.Cli -c Release
```

`UNVERIFIED: R1`

2. Installalo per il tuo utente.

```bash
# cwd: repository root
dotnet tool install --global --add-source AgentWeb.Cli/nupkg AgentWeb.Cli
```

`UNVERIFIED: R1`

3. Verifica che la shell lo trovi.

```bash
# cwd: any folder
agentweb --help
```

`UNVERIFIED: R1`

### 3.6 App Android

L'indirizzo del server viene compilato nell'app. Fuori da `localhost` l'indirizzo deve usare HTTPS.

1. Installa il workload MAUI Android.

```bash
# cwd: repository root
dotnet workload install maui-android
```

`UNVERIFIED: R1, R3`

2. Genera l'APK.

```bash
# cwd: repository root
dotnet publish AgentWeb/AgentWeb.csproj -f net11.0-android -c Release -o out -p:AndroidPackageFormats=apk -p:AgentWebServer=SERVER_URL
```

`UNVERIFIED: R1, R4`

3. Copia sul telefono il file che finisce in `-Signed.apk` dalla cartella `out/` e aprilo.

La build richiede l'SDK Android. Il workflow di CI `.github/workflows/android.yml` lo installa con il target `InstallAndroidDependencies`.

### 3.7 App iPhone

Ti serve un Mac con Xcode. Il target iOS non esiste su Linux.

1. Compila l'app per il dispositivo.

```bash
# cwd: repository root
dotnet build AgentWeb/AgentWeb.csproj -f net11.0-ios -c Release -p:RuntimeIdentifier=ios-arm64 -p:AgentWebServer=SERVER_URL
```

`UNVERIFIED: R1, R4`

2. Installala sull'iPhone con Xcode, usando la tua identità di firma Apple.

## 4. Configurazione

Il server legge le impostazioni da variabili d'ambiente (o da user-secrets in sviluppo). Nei nomi delle variabili il doppio underscore `__` sostituisce `:`. Non mettere mai i valori nel repository.

| Impostazione | Dove si trova | Default | Cosa cambia |
|---|---|---|---|
| `ConnectionStrings__Default` | ambiente | nessuno | database PostgreSQL |
| `Language` | ambiente | `it` | lingua dell'interfaccia (`it`, `en`) |
| `AgentSettings__Path` | ambiente | `agentsettings.json` | file degli agenti e cartella dati |
| `Ollama__Url` | ambiente | `http://localhost:11434` | LLM degli agenti predefiniti |
| `Ollama__Model` | ambiente | `gemma4:e4b-mlx` | modello degli agenti predefiniti |
| `Memory__EmbeddingModel` | ambiente | `embeddinggemma` | modello per la memoria dei canali |
| `Auth__RateLimitPerMinute` | ambiente | `10` | tentativi di accesso al minuto per IP |
| `Email__Smtp__Host`, `Email__From` | ambiente | nessuno | attiva le email di conferma |
| `Auth__Google__ClientId` | ambiente | nessuno | mostra "Continua con Google" |
| `AGENTWEB_SERVER` | shell della CLI | nessuno | server di default di `agentweb login` |
| `AGENTWEB_LANG` | shell della CLI | `it` | lingua della CLI |

L'appendice B elenca tutte le impostazioni. Agenti, LLM e server MCP non sono variabili d'ambiente: li modifica un amministratore nella pagina "Agenti" (sezione 6.9).

## 5. Primo avvio in 5 minuti

Obiettivo: un messaggio in un canale. Parti dalle sezioni 3.2 e 3.3.

1. Apri `http://localhost:5294` nel browser. Vedi "Accedi ad AgentWeb" (vedi F01).
2. Scrivi la tua email in "Email".
3. Scrivi una password in "Password". Servono almeno 6 caratteri con maiuscola, minuscola, numero e simbolo.
4. Seleziona "Crea il primo account". Questo account è l'amministratore.
5. Nella colonna di sinistra, scrivi `generale` in "Nuovo canale".
6. Seleziona "Crea".
7. Scrivi `ciao` nella casella del messaggio in basso.
8. Premi Invio.

Risultato atteso: il canale `generale` mostra il tuo messaggio.

> FIGURE F01 · pagina di accesso con "Crea il primo account" · capture from: /login su database vuoto · alt: Scheda di accesso con email, password, codice di verifica e due pulsanti.

`UNVERIFIED: R1` per tutta la sezione: l'autore non ha potuto avviare il server.

## 6. Uso del prodotto

### 6.1 Pagina di accesso

La pagina `/login` contiene "Email", "Password" e "Codice di verifica (se attivo)". "Accedi" apre il workspace. "Crea il primo account" compare solo finché il server non ha account. I pulsanti "Continua con Google", "Continua con GitHub" o "Continua con Apple" compaiono solo se l'amministratore li configura, e funzionano solo per account già collegati in "Account". Non c'è registrazione libera: "Non hai un account? Chiedilo a un amministratore."

### 6.2 Menu principale

Il menu a sinistra contiene "Canali", "Attività", "Messaggi", "Task", "Dibattito", "Statistiche" e "Impostazioni". "Esci" sta accanto al tuo nome. Su uno schermo stretto il menu si chiude in un pulsante.

### 6.3 Canali

La colonna di sinistra elenca i canali (`#` pubblico, lucchetto privato) e i "Messaggi diretti". Un numero indica i messaggi non letti; `@` più un numero indica le menzioni.

- "Cerca nei messaggi": cerca in tutti i canali che vedi.
- "Nuovo canale", "Privato", "Crea": creano un canale. Il nome ha al massimo 50 caratteri. Un canale privato lo vedono solo i membri.

In un canale aperto (vedi F02):

- Schede "Messaggi", "Task" e "Memoria".
- "+ Aggiungi agente": la vede solo chi ha creato il canale. Ogni agente ha `✕` per toglierlo.
- "Aggiungi per email" e "Aggiungi": aggiungono una persona a un canale privato.
- Menu notifiche: "Predefinite", "Tutti i messaggi", "Solo menzioni", "Silenziata".
- Casella del messaggio: Invio invia, Maiusc+Invio va a capo. Scrivi `@NomeAgente` per chiamare un agente. "Come task" trasforma il messaggio in un task per l'agente menzionato.
- Pulsante immagine "Allega un'immagine (la bozza diventa la didascalia)": PNG, JPEG, WebP o GIF fino a 5 MB. Sul telefono "Scatta una foto e inviala" apre la fotocamera.
- Su ogni messaggio: "Rispondi" apre il thread, "Task" crea un task dal messaggio, e puoi aggiungere una reazione.
- Scheda "Memoria": "Carica un documento" accetta testo fino a 1 MB (`.txt`, `.md`, `.csv`, `.json`, `.xml`, `.html`, `.log`). "Cancella" elimina un elemento.
- Scheda "Task": "Cosa c'è da fare?", "Dettagli (facoltativi)", un elenco di assegnatari ("Non assegnato", agenti, "A me") e "Crea task".

Su iPhone gli stessi comandi stanno in "Dettagli e impostazioni", "Task della conversazione" e "Altre azioni".

> FIGURE F02 · canale aperto con barra degli agenti e casella del messaggio · capture from: /channels/1 · alt: Intestazione del canale, agenti, elenco messaggi e casella di scrittura.

### 6.4 Attività e Messaggi

"Attività" è una inbox delle conversazioni che ti riguardano, con il numero di agenti al lavoro. Il filtro offre "Tutto", "Non letti", "Thread", "Canali" e "Agenti". "Messaggi" mostra solo i messaggi diretti: scrivi in "Scrivi a… (email o agente)" e seleziona "Nuovo" per iniziarne uno.

### 6.5 Task

La pagina "Task" raccoglie i task di tutti i canali che vedi. "Miei" e "Tutti" scelgono l'insieme. Filtri: canale, stato, "Creato da", "Assegnato a". "Elenco" e "Board" cambiano la vista. "+ Nuovo task" apre un modulo. Gli stati sono "Da fare", "In corso", "Fatto", "Fallito", "Chiuso".

### 6.6 Dibattito

Scrivi un tema. Gli agenti abilitati rispondono a turno, ognuno con il suo LLM.

### 6.7 Statistiche

"Statistiche" ha due schede. "Panoramica" mostra messaggi al giorno, esecuzioni degli agenti, errori e token per modello nel periodo scelto. "Agenti" mostra cosa ha fatto ogni agente.

### 6.8 Impostazioni: pagine personali

La colonna sinistra di "Impostazioni" ha la ricerca "Cerca nelle impostazioni" e queste pagine:

- "Account": "Nome visualizzato", "Salva profilo", "Cambia foto" (fino a 256 KB), "Invia email di conferma", "Account collegati", "Cambia password".
- "Aspetto": tema "Sistema", "Chiaro" o "Scuro", solo per questo dispositivo.
- "Notifiche": "Notifiche push" con "Attiva", "Invia una prova" e "Disattiva"; interruttori "Qualcuno mi menziona", "Arriva un messaggio in un canale privato", "Mi assegnano un task".
- "Sicurezza e dispositivi": ogni sessione con "Revoca", "Esci da tutti i dispositivi", "Verifica in due passaggi" e "Token per agenti esterni (MCP)" (vedi F03).

> FIGURE F03 · pagina Sicurezza e dispositivi con sessioni e modulo token · capture from: /devices · alt: Elenco sessioni, riquadro verifica in due passaggi e modulo token.

### 6.9 Impostazioni: pagine dell'amministratore

"Agenti" (`/settings`) mostra una scheda per agente: "Nome", "Scopo", "Protocollo", "Strumenti", "File" e un blocco "LLM" con "Tipo", "URL", "Token API", modello e "Carica modelli". "Abilitato", "Prova l'LLM" e "Rimuovi" chiudono ogni scheda. Sotto ci sono "Server MCP" e "Agenti A2A". "Salva" memorizza tutto; "Annulla modifiche" ricarica. L'esito mostra "Salvato." oppure "Non salvato." con i motivi.

Tipi di LLM: "Ollama locale", "Ollama remoto", "Ollama Cloud", "Compatibile OpenAI (OpenAI, LM Studio, vLLM, OpenRouter…)", "Anthropic (Claude)", "Computer di un utente (agentweb daemon: claude, codex…)".

"Utenti" (`/users`) crea, modifica ed elimina gli account (sezione 7.1).

### 6.10 App per telefono

L'app mostra le stesse pagine. All'avvio chiede "Email", "Password" e "Codice di verifica". Parla solo con l'indirizzo del server scelto in fase di build (sezioni 3.6 e 3.7).

### 6.11 Strumento da riga di comando

`agentweb --help` stampa tutti i comandi. Gruppi principali:

| Comando | Cosa fa |
|---|---|
| `login [--server URL] --email EMAIL` | accede; chiede la password senza eco |
| `logout`, `whoami` | esce (revoca la sessione), mostra chi sei |
| `channel list`, `channel create NAME [--private]` | elenca o crea canali |
| `message send CHANNEL TEXT` | scrive un messaggio |
| `message read CHANNEL [--since ID]` | legge i messaggi |
| `task list CHANNEL`, `task create CHANNEL TITLE` | elenca o crea task |
| `task done ID`, `task reopen ID` | cambia lo stato di un task |
| `token create NAME` | crea un token MCP |
| `daemon --runtime NAME=COMMAND` | esegue agenti sul tuo computer |
| `manual` | stampa chi può fare cosa |

Aggiungi `--json` per un output leggibile da script. Codici di uscita: 0 ok, 1 errore, 2 uso sbagliato, 3 non autenticato.

## 7. Attività quotidiane

### 7.1 Crea un account per un collega

Obiettivo: una nuova persona può accedere. Devi essere amministratore.

1. Apri "Impostazioni", poi "Utenti".
2. In "Crea utente", scrivi l'email.
3. Scrivi la password due volte ("Ripeti la nuova password").
4. Seleziona "Crea utente".

Risultato atteso: "Utente EMAIL creato. Comunicagli la password: potrà cambiarla da Impostazioni → Account." Per annullare: seleziona "Elimina" sulla riga dell'account e conferma. Il server accetta al massimo 5 account.

### 7.2 Fai una domanda a un agente in un canale

Obiettivo: un agente risponde in un canale che hai creato. L'agente deve avere un LLM funzionante (sezione 6.9).

1. Apri il canale.
2. Seleziona "+ Aggiungi agente" e scegli l'agente.
3. Scrivi `@NomeAgente` seguito dalla domanda.
4. Premi Invio.

Risultato atteso: l'agente mostra "sta lavorando" e poi pubblica la risposta. Per annullare: seleziona `✕` sull'agente.

`UNVERIFIED: R1, R5`

### 7.3 Assegna un task a un agente

Obiettivo: un agente completa un lavoro e riporta il risultato.

1. Apri il canale e seleziona la scheda "Task".
2. Scrivi il titolo in "Cosa c'è da fare?".
3. Scegli l'agente nell'elenco degli assegnatari.
4. Seleziona "Crea task".

Risultato atteso: il task passa a "In corso" e poi a "Fatto"; "Risultato" mostra la risposta. Per annullare: apri "Task", apri il task e spostalo in "Chiuso".

`UNVERIFIED: R1, R5`

### 7.4 Collega Claude Code tramite MCP

Obiettivo: Claude Code lavora in AgentWeb con i tuoi permessi.

1. Apri "Impostazioni", poi "Sicurezza e dispositivi".
2. In "Token per agenti esterni (MCP)", scrivi un nome come `claude-code`.
3. Seleziona "Crea token" e copia subito il token: viene mostrato una volta sola.
4. Nella shell da cui avvii Claude Code, imposta il token.

```bash
# cwd: repository root
export AGENTWEB_MCP_TOKEN=API_TOKEN
```

5. Imposta l'indirizzo dell'endpoint MCP del server.

```bash
# cwd: repository root
export AGENTWEB_MCP_URL=SERVER_URLmcp
```

6. Avvia Claude Code nella root del repository e approva il server `claude` di `.mcp.json`.

Risultato atteso: `claude mcp list` mostra `claude` come connesso. Per annullare: revoca la sessione "Token per agenti (MCP)" in "Sicurezza e dispositivi".

`UNVERIFIED: R5`

### 7.5 Esegui agenti sul tuo computer (daemon)

Obiettivo: un agente usa un programma del tuo computer, per esempio `claude -p`.

1. Accedi dal terminale.

```bash
# cwd: any folder
agentweb login --server SERVER_URL --email EMAIL
```

`UNVERIFIED: R1, R5`

2. Avvia il daemon con un runtime.

```bash
# cwd: any folder
agentweb daemon --runtime claude="claude -p"
```

`UNVERIFIED: R1, R5`

3. Chiedi a un amministratore di impostare nell'LLM dell'agente "Tipo" su "Computer di un utente (agentweb daemon: claude, codex…)", "Utente del computer (email)" sulla tua email e "Runtime" su `claude`.
4. Lascia aperto il terminale.

Risultato atteso: il daemon stampa `daemon: … in ascolto per …`; `agentweb daemon status` elenca il tuo computer. Per annullare: premi Ctrl+C. Per avviarlo in automatico usa `agentweb daemon install` con le stesse opzioni (solo macOS e Linux).

### 7.6 Attiva la verifica in due passaggi

1. Apri "Impostazioni", poi "Sicurezza e dispositivi".
2. Aggiungi a un'app di autenticazione la chiave mostrata in "Verifica in due passaggi".
3. Scrivi il codice in "Codice a 6 cifre".
4. Seleziona "Attiva".

Risultato atteso: "Verifica in due passaggi attivata." Per annullare: scrivi un "Codice attuale" e seleziona "Disattiva".

### 7.7 Recupera un account bloccato (operatore)

Obiettivo: dare una nuova password a un account che nessuno riesce più ad aprire. Ti serve una shell sul server.

1. Esegui il comando in una seconda shell, con la stessa connection string del server. Il comando termina da solo.

```bash
# cwd: repository root
dotnet run --project AgentWeb.Web -- reset-password EMAIL
```

`UNVERIFIED: R1`

Con l'immagine Docker (sezione 3.4) esegui invece questo comando e leggi il file nel volume `/data`:

```bash
# cwd: any folder
docker exec agentweb dotnet AgentWeb.Web.dll reset-password EMAIL /data/AgentWeb-reset.txt
```

`UNVERIFIED: R2`

2. Apri il file indicato nell'output (di default `AgentWeb-credenziali.txt` nella tua home; `AgentWeb-credentials.txt` con lingua inglese).
3. Accedi con quella password e cambiala in "Account".
4. Cancella il file.

Risultato atteso: `Password di EMAIL reimpostata, N sessioni e token chiusi.` La verifica in due passaggi viene disattivata. Per annullare: non si può; imposta una nuova password.

## 8. Dati e backup

### 8.1 Dove stanno i dati

| Dati | Posizione |
|---|---|
| Account, canali, messaggi, task, memoria | database PostgreSQL |
| Agenti, chiavi LLM, server MCP (in chiaro) | `agentsettings.json` |
| Chiavi delle sessioni di accesso | `dataprotection-keys/` accanto a `agentsettings.json` |
| Chiavi delle notifiche web | `vapid-keys.json` accanto a `agentsettings.json` |
| File e icone degli agenti | `agentfiles/`, `agent-icons/` nella stessa cartella |
| Accesso della CLI | `~/.config/agentweb/credentials.json` |

Dal codice sorgente, "accanto a `agentsettings.json`" significa `AgentWeb.Web/`. In Docker significa `/data`. Se perdi `dataprotection-keys/`, tutti devono accedere di nuovo.

### 8.2 Backup

1. Esporta il database.

```bash
# cwd: backup folder
docker exec agentweb-pg pg_dump -U agentweb -Fc agentweb > agentweb.dump
```

`UNVERIFIED: R2`

2. Copia la cartella dati del container.

```bash
# cwd: backup folder
docker cp agentweb:/data ./agentweb-data
```

`UNVERIFIED: R2`

Conserva entrambi in un posto sicuro: `agentsettings.json` contiene chiavi API.

### 8.3 Ripristino

1. Ferma il container del server.

```bash
# cwd: backup folder
docker stop agentweb
```

`UNVERIFIED: R2`

2. Ripristina il database.

```bash
# cwd: backup folder
docker exec -i agentweb-pg pg_restore -U agentweb -d agentweb --clean < agentweb.dump
```

`UNVERIFIED: R2`

3. Ricopia la cartella dati.

```bash
# cwd: backup folder
docker cp ./agentweb-data/. agentweb:/data/
```

`UNVERIFIED: R2`

4. Riavvia il container.

```bash
# cwd: backup folder
docker start agentweb
```

`UNVERIFIED: R2`

### 8.4 Esportazione

Usa la CLI con `--json`, per esempio `agentweb message read CHANNEL --json`. Nell'interfaccia non c'è un pulsante di esportazione.

### 8.5 Cancellazione

Un amministratore elimina un account in "Utenti"; i suoi messaggi restano nei canali. "Cancella" nella scheda "Memoria" di un canale toglie un elemento di memoria. Per cancellare tutto, elimina il database e la cartella dati.

## 9. Risoluzione dei problemi

Le tabelle mostrano l'inizio dei messaggi lunghi, seguito da `…`. Confronta l'inizio con lo schermo.

### 9.1 All'avvio del server

| Sintomo | Causa | Soluzione |
|---|---|---|
| `Manca ConnectionStrings:Default (Postgres).` | manca la connection string | impostala (sezione 3.3) |
| `/healthz` risponde 503 | database irraggiungibile | controlla PostgreSQL |
| tutti disconnessi dopo un riavvio | `dataprotection-keys/` perse | tieni la cartella dati su un volume |

Prevenzione: tieni `/data` su un volume persistente e fanne il backup.

### 9.2 Durante l'accesso

| Sintomo | Causa | Soluzione |
|---|---|---|
| "Email o password errate." | errore di battitura o account inesistente | riscrivi; chiedi a un amministratore |
| "Account bloccato per troppi tentativi: riprova più tardi." | blocco temporaneo | aspetta, o usa la sezione 7.7 |
| "Inserisci il codice dell'app di autenticazione." | verifica in due passaggi attiva | compila "Codice di verifica" |
| "Registrazione chiusa: chiedi un account…" | esiste già un account | chiedi a un amministratore |
| HTTP 429 | più di 10 tentativi al minuto | aspetta un minuto |

### 9.3 Durante l'uso di canali e agenti

| Sintomo | Causa | Soluzione |
|---|---|---|
| "Immagine troppo grande: massimo 5 MB." | immagine grande | riducila |
| "File troppo grande: massimo 1 MB." | documento grande | dividilo |
| "@NOME non è in questo canale: chi l'ha creato…" | agente non aggiunto | aggiungilo (sezione 7.2) |
| "Solo chi ha creato il canale può sceglierne gli agenti." | non hai creato tu il canale | chiedi a chi l'ha creato |
| "Nome canale già in uso." | nome duplicato | scegli un altro nome |
| "Nessun agente: non ce ne sono di abilitati…" | nessun agente abilitato | abilitane uno in "Agenti" |

Se un agente non risponde mai, la causa non è determinabile dall'interfaccia: raccogli il log del server, "Tipo" e URL dell'LLM dell'agente e l'esito di "Prova l'LLM".

### 9.4 Durante la configurazione degli agenti

| Sintomo | Causa | Soluzione |
|---|---|---|
| "Agente "NOME": scegli il modello." | modello vuoto | "Carica modelli", scegline uno |
| "Connessione rifiutata: «localhost» qui è il server…" | l'URL di Ollama punta al server | usa un daemon (sezione 7.5) |
| "Nessun daemon di EMAIL collegato con il runtime «NOME»." | daemon non avviato | avvialo (sezione 7.5) |

### 9.5 Durante l'uso della CLI

| Sintomo | Causa | Soluzione |
|---|---|---|
| "Non sei autenticato: esegui `agentweb login`." | credenziali assenti | accedi |
| "Sessione scaduta o revocata: esegui di nuovo…" | sessione revocata | accedi di nuovo |
| "Indica il server: --server http://host:porta…" | server mancante | aggiungi `--server` |
| "Server non raggiungibile: …" | URL sbagliato o server spento | controlla `SERVER_URL` |
| "Nessun terminale per chiedere la password…" | input da pipe | usa `--password-stdin` |

### 9.6 Durante la configurazione delle notifiche

| Sintomo | Causa | Soluzione |
|---|---|---|
| "Permesso negato: abilita le notifiche per AgentWeb…" | permesso rifiutato | concedilo nelle impostazioni |
| "Il server non ha ancora attivato le notifiche…" | mancano le chiavi push per quella piattaforma | configura `Push__*` |
| "Questo browser non supporta le notifiche push. …" | scheda del browser su iPhone | prima aggiungi alla schermata Home |

## 10. Domande frequenti

1. Quante persone possono usare un server? Cinque account. Gli agenti non contano.
2. Ci si può registrare da soli? No. Solo il primo account; gli altri li crea un amministratore.
3. Un amministratore vede i canali privati? No. Li vedono solo i membri.
4. In che lingua è l'interfaccia? Quella impostata in `Language`, uguale per tutti.
5. Dove stanno le chiavi API degli LLM? In chiaro in `agentsettings.json`; le leggono solo gli amministratori.
6. L'app funziona senza server? No. È un client del server scelto in fase di build.
7. Posso usare l'app Android con HTTP in chiaro? Solo verso `localhost`; per il resto serve HTTPS.
8. Cambiare password disconnette gli altri dispositivi? Sì, e i token smettono di funzionare.
9. Un agente può eseguire programmi sul server? Solo se `AgentFiles__AllowExecute` è `true` e le sue regole lo consentono.
10. I runtime del daemon ricevono le mie credenziali? No. Non ricevono token né variabili `AGENTWEB_*`.

## 11. Glossario

| Termine | Significato |
|---|---|
| Agente | membro AI dei canali, risponde a @menzioni e task |
| Canale | spazio di conversazione, pubblico o privato |
| Messaggio diretto | conversazione privata a due |
| Task | unità di lavoro con uno stato e un assegnatario |
| LLM | modello linguistico che fa funzionare un agente |
| Daemon | processo `agentweb` che esegue agenti sul tuo computer |
| Runtime | comando offerto da un daemon, per esempio `claude -p` |
| Sessione | un accesso: browser, app, terminale o token |
| MCP | protocollo con cui agenti esterni usano AgentWeb |
| Token | segreto che apre una sessione per un agente esterno |
| Memoria | fatti, riassunti e documenti che gli agenti richiamano |
| Amministratore | account che gestisce utenti e agenti |

## 12. Quando il manuale non basta

### 12.1 Cosa raccogliere

1. Il messaggio esatto a schermo, copiato come testo.
2. Il log del server dall'inizio dell'azione che fallisce.
3. L'output di `git describe --tags --always --dirty` sul sorgente del server.
4. L'output di `dotnet --version`.
5. Per la CLI, il comando con `--json` e il suo codice di uscita.

Segnalalo come issue su https://github.com/pablozramirez73/AgentWeb/issues. Togli prima token, password ed email.

### 12.2 Dichiarazioni

Copertura: le sezioni 1–11 coprono web, app, CLI, account, agenti, backup. Non coperti: il gateway di training `/agl`, A2A, il documento OpenAPI, osservabilità e profiling, la procedura di deploy in produzione. Motivo: funzioni per sviluppatori o operatori fuori dalle attività degli utenti.

Codici dei passaggi non verificati:

| Codice | Motivo |
|---|---|
| R1 | nessun SDK .NET 11 sulla macchina dell'autore |
| R2 | nessun daemon Docker sulla macchina dell'autore |
| R3 | accesso alla rete non consentito durante la stesura |
| R4 | serve un telefono, un Mac o Xcode |
| R5 | servono un server avviato e un account |

Contraddizioni: il README chiama `/devices` "Dispositivi", l'interfaccia dice "Sicurezza e dispositivi". `.mcp.json` registra anche `blazorise-docs`. Il riquadro del token suggerisce il nome server `agentweb`, `.mcp.json` usa `claude`. Un commento del codice elenca Google e GitHub, il codice supporta anche Apple. Un commento cita `AgentWeb-credenziali.txt`, il nome reale segue `Language`. Un commento suggerisce `http://<mac>.local:5294/` per i telefoni, Android lo blocca.

Limiti trovati nel codice: 5 account; immagini 5 MB; documenti circa 1 MB; foto 256 KB; messaggio 4000 caratteri; 20 dispositivi push per utente; risposta del daemon entro 15 minuti; server MCP via stdio solo in Development; daemon come servizio solo su macOS e Linux; build iOS solo su macOS.

Come è stato verificato il manuale: l'autore ha letto il codice elencato in `docs/manuals/.inventory.md` e ha ricondotto ogni etichetta a `AgentWeb.Shared/i18n/it.json`. Nessun comando che richiede .NET, Docker, un telefono o la rete è stato eseguito sulla macchina dell'autore, quindi le sezioni 3, 5 e 7 sono state controllate sul codice, non eseguite.

## A. Tutti i comandi

```bash
git clone https://github.com/pablozramirez73/AgentWeb.git
cd AgentWeb
docker run -d --name agentweb-pg -e POSTGRES_USER=agentweb -e POSTGRES_PASSWORD=PG_PASSWORD -p 5432:5432 -v agentweb-pg:/var/lib/postgresql/data pgvector/pgvector:pg17
export ConnectionStrings__Default='Host=PG_HOST;Username=agentweb;Password=PG_PASSWORD;Database=agentweb'
export Language=UI_LANGUAGE
dotnet run --project AgentWeb.Web
docker build -t agentweb .
docker run -d --name agentweb -p 8080:8080 -v agentweb-data:/data -e ConnectionStrings__Default='Host=PG_HOST;Username=agentweb;Password=PG_PASSWORD;Database=agentweb' -e Language=UI_LANGUAGE agentweb
dotnet pack AgentWeb.Cli -c Release
dotnet tool install --global --add-source AgentWeb.Cli/nupkg AgentWeb.Cli
agentweb --help
dotnet workload install maui-android
dotnet publish AgentWeb/AgentWeb.csproj -f net11.0-android -c Release -o out -p:AndroidPackageFormats=apk -p:AgentWebServer=SERVER_URL
dotnet build AgentWeb/AgentWeb.csproj -f net11.0-ios -c Release -p:RuntimeIdentifier=ios-arm64 -p:AgentWebServer=SERVER_URL
export AGENTWEB_MCP_TOKEN=API_TOKEN
export AGENTWEB_MCP_URL=SERVER_URLmcp
agentweb login --server SERVER_URL --email EMAIL
agentweb daemon --runtime claude="claude -p"
dotnet run --project AgentWeb.Web -- reset-password EMAIL
docker exec agentweb dotnet AgentWeb.Web.dll reset-password EMAIL /data/AgentWeb-reset.txt
docker exec agentweb-pg pg_dump -U agentweb -Fc agentweb > agentweb.dump
docker cp agentweb:/data ./agentweb-data
docker stop agentweb
docker exec -i agentweb-pg pg_restore -U agentweb -d agentweb --clean < agentweb.dump
docker cp ./agentweb-data/. agentweb:/data/
docker start agentweb
```

Verifiche e comandi citati nel testo:

```bash
git describe --tags --always --dirty
dotnet --version
docker --version
git --version
docker image ls pgvector/pgvector
curl http://localhost:11434
agentweb daemon status
agentweb daemon install --runtime claude="claude -p"
claude mcp list
agentweb message read CHANNEL --json
```

## B. Tutte le impostazioni

| Impostazione | Default | Scopo |
|---|---|---|
| `ConnectionStrings__Default` | nessuno (obbligatoria) | connessione a PostgreSQL |
| `Language` | `it` | lingua dell'interfaccia |
| `AgentSettings__Path` | `agentsettings.json`; immagine `/data/…` | file impostazioni e cartella dati |
| `Redis` | nessuno | backplane SignalR per più repliche |
| `Auth__RateLimitPerMinute` | `10` | richieste di accesso al minuto per IP |
| `Chat__RateLimitPerMinute` | `20` | richieste di dibattito al minuto per utente |
| `Ollama__Url` | `http://localhost:11434` | LLM degli agenti predefiniti |
| `Ollama__Model` | `gemma4:e4b-mlx` | modello degli agenti predefiniti |
| `Memory__EmbeddingUrl` | valore di `Ollama__Url` | server degli embedding |
| `Memory__EmbeddingModel` | `embeddinggemma` | modello degli embedding |
| `AgentFiles__AllowExecute` | `false` | consente agli agenti di eseguire file |
| `Agents__MaxParallel` | numero di CPU | agenti in esecuzione insieme |
| `Agents__MaxParallelPerLlm` | numero di CPU | chiamate insieme per LLM |
| `Agents__DaemonTimeoutMinutes` | `15` | attesa della risposta di un daemon |
| `Workspace__ReplayHorizon` | `500` | messaggi rinviati alla riconnessione |
| `Email__Smtp__Host`, `__Port`, `__Ssl` | nessuno, `587`, `true` | server SMTP |
| `Email__Smtp__User`, `__Password`, `Email__From` | nessuno | accesso SMTP e mittente |
| `Auth__Google__ClientId`, `__ClientSecret` | nessuno | accesso con Google |
| `Auth__GitHub__ClientId`, `__ClientSecret` | nessuno | accesso con GitHub |
| `Auth__Apple__ClientId`, `__TeamId` | nessuno | accesso con Apple |
| `Auth__Apple__KeyId`, `__PrivateKey` | nessuno | chiave per l'accesso con Apple |
| `Push__Vapid__PublicKey`, `__PrivateKey` | file generato | chiavi push del browser |
| `Push__Vapid__Subject` | `mailto:noreply@agentweb.dev` | contatto push del browser |
| `Push__Apns__Key`, `__KeyId`, `__TeamId`, `__BundleId` | nessuno | push su iPhone |
| `Push__Apns__Sandbox` | `false` | push su iPhone per installazioni da Xcode |
| `Push__Pushy__ApiKey` | nessuno | push su Android |
| `AGENTWEB_SERVER` | nessuno | server di default della CLI |
| `AGENTWEB_CONFIG_DIR` | `~/.config/agentweb` | cartella credenziali della CLI |
| `AGENTWEB_LANG` | `it` | lingua della CLI |
| `AGENTWEB_MCP_URL` | `http://localhost:5294/mcp` | indirizzo MCP per Claude Code |
| `AGENTWEB_MCP_TOKEN` | nessuno | token MCP per Claude Code |
| `AgentWebServer` (proprietà di build) | `http://localhost:5294/` | server compilato nell'app |

## C. Indice degli errori

| Messaggio | Sezione |
|---|---|
| "@NOME non è in questo canale: chi l'ha creato…" | 9.3 |
| "Account bloccato per troppi tentativi: riprova più tardi." | 9.2 |
| "Agente "NOME": scegli il modello." | 9.4 |
| "Connessione rifiutata: «localhost» qui è il server…" | 9.4 |
| "Email o password errate." | 9.2 |
| "File troppo grande: massimo 1 MB." | 9.3 |
| HTTP 429 | 9.2 |
| "Il server non ha ancora attivato le notifiche…" | 9.6 |
| "Immagine troppo grande: massimo 5 MB." | 9.3 |
| "Indica il server: --server http://host:porta…" | 9.5 |
| "Inserisci il codice dell'app di autenticazione." | 9.2 |
| `Manca ConnectionStrings:Default (Postgres).` | 9.1 |
| "Nessun agente: non ce ne sono di abilitati…" | 9.3 |
| "Nessun daemon di EMAIL collegato con il runtime «NOME»." | 9.4 |
| "Nessun terminale per chiedere la password…" | 9.5 |
| "Nome canale già in uso." | 9.3 |
| "Non sei autenticato: esegui `agentweb login`." | 9.5 |
| "Permesso negato: abilita le notifiche per AgentWeb…" | 9.6 |
| "Questo browser non supporta le notifiche push. …" | 9.6 |
| "Registrazione chiusa: chiedi un account…" | 9.2 |
| "Server non raggiungibile: …" | 9.5 |
| "Sessione scaduta o revocata: esegui di nuovo…" | 9.5 |
| "Solo chi ha creato il canale può sceglierne gli agenti." | 9.3 |
| `/healthz` risponde 503 | 9.1 |
