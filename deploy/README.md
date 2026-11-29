# Deploy su VPS (Contabo)

Il workflow `.github/workflows/deploy.yml` esegue tre passi:

1. esegue i test, con Postgres e pgvector;
2. compila l'immagine e la pubblica su `ghcr.io/pablozramirez73/agentweb`;
3. via SSH copia `deploy/docker-compose.yml` sul server e avvia `docker compose up -d`.

Le pull request eseguono solo i test. Un push su `main` fa anche il deploy. Da **Actions → CI e deploy → Run workflow** si fa il deploy di un qualunque branch.

## Primo avvio (una volta sola)

1. **Sul VPS**: installa Docker con il plugin compose e crea un utente per il deploy nel gruppo `docker`.
   ```bash
   adduser --disabled-password deploy && usermod -aG docker deploy
   ```
2. **Chiave dedicata al deploy**: generala in locale, non sul server.
   ```bash
   ssh-keygen -t ed25519 -N '' -C agentweb-deploy -f agentweb_deploy
   ```
   Aggiungi `agentweb_deploy.pub` a `/home/deploy/.ssh/authorized_keys` sul VPS.
3. **File `.env` sul server**, in `/opt/agentweb/.env` (oppure nel percorso della variabile `AGENTWEB_PATH`), di proprietà di `deploy` e con permessi `600`:
   ```
   POSTGRES_PASSWORD=<password lunga e casuale>
   # facoltative:
   # AGENTWEB_BIND=127.0.0.1:8080        # default; 0.0.0.0:8080 per esporlo senza reverse proxy
   # AGENTWEB_DB=Host=...;Database=...   # Postgres esterno (con pgvector) al posto di quello del compose
   # Redis=...                           # backplane SignalR, solo con più repliche
   ```
   Altre impostazioni dell'app (email, accessi esterni, push) vanno nello stesso file, come variabili d'ambiente ASP.NET (`Sezione__Chiave=valore`).
4. **Secret GitHub**, in *Settings → Secrets and variables → Actions*. Meglio nell'environment `production`, dove puoi anche chiedere un'approvazione manuale prima di ogni deploy.

   | Secret | Valore |
   |---|---|
   | `CONTABO_HOST` | IP o hostname del VPS |
   | `CONTABO_USER` | `deploy` |
   | `CONTABO_SSH_KEY` | contenuto di `agentweb_deploy` (la chiave privata) |
   | `CONTABO_KNOWN_HOSTS` | output di `ssh-keyscan <host>`, verificato con l'impronta mostrata dal server (`ssh-keygen -lf /etc/ssh/ssh_host_ed25519_key.pub`) |

   Facoltativa, come *variabile* e non come secret: `AGENTWEB_PATH`, che di default è `/opt/agentweb`.
5. **TLS**: l'app ascolta su `127.0.0.1:8080`. Davanti serve un reverse proxy con HTTPS. Con Caddy basta:
   ```
   agentweb.tuodominio.it {
       reverse_proxy 127.0.0.1:8080
   }
   ```
   SignalR usa i WebSocket, che Caddy gestisce senza configurazione in più.

## Dopo il deploy

- Le migrazioni del database girano all'avvio dell'app. Il primo account registrato diventa amministratore.
- Il workflow controlla `/healthz` sul server. Se fallisce, nel log del job trovi le ultime righe del container.
- Rollback: rilancia il workflow da un commit precedente. Ogni immagine è taggata con lo SHA del commit.
