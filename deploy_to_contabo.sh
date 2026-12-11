#!/usr/bin/env bash
# =====================================================================================================
# deploy_to_contabo.sh — deploy automatico di AgentWeb sul VPS Contabo (host ssh "contabo"), con log completo.
# =====================================================================================================
#
# USO
#   ./deploy_to_contabo.sh [opzioni]
#
# COSA FA, IN ORDINE (si ferma al primo errore)
#   1. Controlli: repository git, strumenti (git, ssh, curl), commit da deployare (default HEAD) già su origin,
#      VPS raggiungibile. Le modifiche non committate NON vanno in produzione: vengono solo elencate.
#   2. Conferma: il deploy è IRREVERSIBILE verso produzione; chiede di scrivere "deploy" (salvo --si).
#   3. Copia `git archive <commit>` in /opt/agentweb/src.new, poi, sul VPS e sotto un lock (niente deploy in parallelo):
#      src → src.prev, src.new → src (i file cancellati nel repo spariscono anche dal server; il primo deploy,
#      senza src, funziona lo stesso). In src/.commit resta il commit deployato.
#   4. `docker compose -p agentweb --env-file .env up -d --build` in /opt/agentweb/deploy.
#   5. Verifica: https://agent.syntaxnode.work/healthz deve rispondere 200 (fino a 3 minuti), poi controlla
#      il log del container dall'avvio (righe fail/crit/Unhandled) e mostra la riga "Agenti:".
#   Se la verifica fallisce lo script esce con 1 e indica il rollback: ./deploy_to_contabo.sh --rollback
#
# OPZIONI
#   -r, --ref COMMIT     commit, tag o branch da deployare (default HEAD)
#       --rollback       rimette la copia precedente (src.prev ↔ src) e ricostruisce: annulla l'ultimo deploy
#       --stato          mostra solo cosa gira in produzione (commit, container, healthz) e esce
#       --anche-locale   permette un commit non ancora su origin (sconsigliato: il deploy non è riproducibile)
#       --si             non chiede conferma (uso non interattivo, es. CI)
#       --prova          dry run: mostra i comandi senza eseguire nulla che modifichi qualcosa
#   -h, --help           mostra questa documentazione
#
# LOG
#   Tutto (comandi, output, esito, durata) va a video e in .logs/deploy-AAAAMMGG-HHMMSS.log (cartella esclusa da git).
#
# SICUREZZA
#   - Nessun segreto nello script: la configurazione di produzione resta in /opt/agentweb/deploy/.env sul VPS.
#   - Va in produzione solo codice committato (git archive), mai file locali non tracciati o segreti.
#   - Il log del container si scansiona sul VPS: qui arrivano solo i conteggi e la riga "Agenti:", mai altro.
# =====================================================================================================

set -Eeuo pipefail

# ---------- configurazione ----------
SSH_HOST="${AGENTWEB_SSH_HOST:-contabo}"
REMOTE_ROOT="/opt/agentweb"
COMPOSE_PROJECT="agentweb"
CONTAINER="${COMPOSE_PROJECT}-server-1"
HEALTH_URL="${AGENTWEB_HEALTH_URL:-https://agent.syntaxnode.work/healthz}"
HEALTH_SECONDS=180

# ---------- argomenti ----------
REF="HEAD"; ROLLBACK=0; STATO=0; LOCALE=0; SI=0; PROVA=0
while [[ $# -gt 0 ]]; do
  case "$1" in
    -r|--ref) [[ -n "${2:-}" ]] || { echo "--ref vuole un commit" >&2; exit 2; }; REF="$2"; shift 2 ;;
    --rollback) ROLLBACK=1; shift ;;
    --stato) STATO=1; shift ;;
    --anche-locale) LOCALE=1; shift ;;
    --si) SI=1; shift ;;
    --prova) PROVA=1; shift ;;
    -h|--help) awk '/^# =====/ {n++; if (n == 3) exit; next} n >= 1 {sub(/^# ?/, ""); print}' "$0"; exit 0 ;;
    *) echo "Opzione sconosciuta: $1 (vedi --help)" >&2; exit 2 ;;
  esac
done
[[ $ROLLBACK -eq 1 && "$REF" != "HEAD" ]] && { echo "--rollback non accetta --ref" >&2; exit 2; }

# ---------- log a video e su file ----------
REPO="$(git rev-parse --show-toplevel 2>/dev/null)" || { echo "Non sono in un repository git." >&2; exit 1; }
cd "$REPO"
mkdir -p .logs
LOG="$REPO/.logs/deploy-$(date +%Y%m%d-%H%M%S).log"
FIFO="$(mktemp -u "${TMPDIR:-/tmp}/deploy.XXXXXX")"; mkfifo -m 600 "$FIFO"
(while IFS= read -r riga || [[ -n "$riga" ]]; do printf '%s %s\n' "$(date '+%F %T')" "$riga"; done < "$FIFO" | tee -a "$LOG") &
LOGGER=$!
exec > "$FIFO" 2>&1
rm -f "$FIFO"
trap 'exec 1>&- 2>&-; wait "$LOGGER" 2>/dev/null' EXIT

log()   { echo "[INFO] $*"; }
passo() { echo; echo "==================== $* ===================="; }
errore(){ echo "[ERRORE] $*"; echo "Log completo: $LOG"; exit 1; }
trap 'rc=$?; echo "[ERRORE] interrotto (codice $rc) durante: $BASH_COMMAND"; echo "Log completo: $LOG"' ERR

# Esegue una riga di shell e ne registra testo, codice di uscita e durata. In --prova la mostra soltanto.
esegui() {
  echo "\$ $1"
  if [[ $PROVA -eq 1 ]]; then echo "[PROVA] non eseguito"; return 0; fi
  local inizio=$SECONDS rc=0
  bash -o pipefail -c "$1" || rc=$?
  echo "[ESITO] codice $rc in $((SECONDS - inizio))s"
  return $rc
}

conferma() {
  [[ $SI -eq 1 || $PROVA -eq 1 ]] && return 0
  { : < /dev/tty; } 2>/dev/null || errore "nessun terminale per chiedere la conferma: rilancia con --si se vuoi davvero procedere"
  printf '%s IRREVERSIBILE verso produzione (%s). Scrivi "deploy" per continuare: ' "$1" "$SSH_HOST" > /dev/tty
  local risposta; IFS= read -r risposta < /dev/tty
  [[ "$risposta" == "deploy" ]] || errore "annullato"
}

# Healthz 200 entro HEALTH_SECONDS, poi il log del container dall'avvio (scansionato sul VPS: qui solo i conteggi).
verifica() {
  passo "Verifica"
  [[ $PROVA -eq 1 ]] && { echo "\$ curl $HEALTH_URL (fino a ${HEALTH_SECONDS}s)"; echo "[PROVA] non eseguito"; return 0; }
  local fine=$((SECONDS + HEALTH_SECONDS)) codice=000
  while (( SECONDS < fine )); do
    codice="$(curl -s -o /dev/null -w '%{http_code}' --max-time 10 "$HEALTH_URL" || true)"
    [[ "$codice" == "200" ]] && break
    sleep 3
  done
  log "healthz: $codice"
  [[ "$codice" == "200" ]] || errore "il servizio non risponde 200 dopo ${HEALTH_SECONDS}s: 'ssh $SSH_HOST docker logs $CONTAINER'. Per tornare indietro: ./deploy_to_contabo.sh --rollback"
  local avvio problemi
  avvio="$(ssh "$SSH_HOST" "docker inspect -f '{{.State.StartedAt}}' $CONTAINER")"
  problemi="$(ssh "$SSH_HOST" "docker logs --since '$avvio' $CONTAINER 2>&1 | grep -ciE 'fail:|crit:|unhandled' || true")"
  ssh "$SSH_HOST" "docker logs --since '$avvio' $CONTAINER 2>&1 | grep -m1 'Agenti:' || true"
  if [[ "${problemi:-0}" -gt 0 ]]; then
    errore "$problemi righe fail/crit/Unhandled nel log dall'avvio ($avvio): 'ssh $SSH_HOST docker logs --since $avvio $CONTAINER'. Rollback: ./deploy_to_contabo.sh --rollback"
  fi
  log "nessun errore nel log dall'avvio ($avvio)"
}

stato() {
  passo "Produzione"
  esegui "ssh $SSH_HOST 'cat $REMOTE_ROOT/src/.commit 2>/dev/null || echo \"(commit sconosciuto: deploy fatto senza questo script)\"; docker compose -p $COMPOSE_PROJECT -f $REMOTE_ROOT/deploy/compose.yaml ps --format \"table {{.Name}}\t{{.Status}}\"'"
  esegui "curl -s -o /dev/null -w 'healthz: %{http_code}\n' --max-time 10 '$HEALTH_URL'"
}

log "deploy_to_contabo.sh avviato da $(whoami) su $(hostname -s); log: $LOG"
[[ $PROVA -eq 1 ]] && log "MODALITÀ PROVA: nessuna modifica verrà fatta"

# ---------- 1. controlli ----------
passo "1. Controlli"
for t in git ssh curl; do command -v "$t" >/dev/null || errore "manca $t"; done
ssh -o BatchMode=yes -o ConnectTimeout=10 "$SSH_HOST" true || errore "VPS non raggiungibile via ssh ($SSH_HOST)"
log "VPS raggiungibile: $SSH_HOST"

if [[ $STATO -eq 1 ]]; then stato; exit 0; fi

if [[ $ROLLBACK -eq 1 ]]; then
  passo "2. Rollback"
  esegui "ssh $SSH_HOST 'test -d $REMOTE_ROOT/src.prev'" || errore "nessuna copia precedente ($REMOTE_ROOT/src.prev) sul VPS"
  esegui "ssh $SSH_HOST 'echo \"ora: \$(cat $REMOTE_ROOT/src/.commit 2>/dev/null || echo ?)  →  torna a: \$(cat $REMOTE_ROOT/src.prev/.commit 2>/dev/null || echo ?)\"'"
  conferma "Il rollback è"
  esegui "ssh $SSH_HOST 'set -e; exec 9>$REMOTE_ROOT/.deploy.lock; flock -n 9 || { echo \"un altro deploy è in corso\"; exit 1; }; cd $REMOTE_ROOT && mv src src.rollback && mv src.prev src && mv src.rollback src.prev && cd deploy && docker compose -p $COMPOSE_PROJECT --env-file .env up -d --build'"
  verifica
  stato
  log "rollback completato. Log: $LOG"
  exit 0
fi

COMMIT="$(git rev-parse --verify --quiet "$REF^{commit}")" || errore "commit non trovato: $REF"
log "da deployare: $(git log --oneline -1 "$COMMIT")"
esegui "git fetch -q origin" || errore "git fetch fallito"
if [[ -z "$(git branch -r --contains "$COMMIT" 2>/dev/null)" ]]; then
  [[ $LOCALE -eq 1 ]] || errore "il commit $COMMIT non è su origin: fai prima il push (o --anche-locale, sconsigliato)"
  log "ATTENZIONE: commit non ancora su origin (--anche-locale)"
fi
if [[ "$REF" == "HEAD" && -n "$(git status --porcelain --untracked-files=no)" ]]; then
  log "modifiche non committate che NON vanno in produzione:"; git status --short --untracked-files=no | sed 's/^/    /'
fi

# ---------- 2. conferma ----------
passo "2. Conferma"
esegui "ssh $SSH_HOST 'echo \"in produzione ora: \$(cat $REMOTE_ROOT/src/.commit 2>/dev/null || echo sconosciuto)\"'"
conferma "Il deploy di ${COMMIT:0:7} è"

# ---------- 3. copia ----------
passo "3. Copia del codice"
esegui "ssh $SSH_HOST 'rm -rf $REMOTE_ROOT/src.new && mkdir -p $REMOTE_ROOT/src.new'"
esegui "COPYFILE_DISABLE=1 git archive $COMMIT | ssh $SSH_HOST 'tar x -C $REMOTE_ROOT/src.new && echo $COMMIT > $REMOTE_ROOT/src.new/.commit'"

# ---------- 4. scambio e build ----------
passo "4. Scambio e build"
# Sotto lock: due deploy insieme si pesterebbero i piedi su src/src.prev. Primo deploy: src non c'è ancora.
esegui "ssh $SSH_HOST 'set -e; exec 9>$REMOTE_ROOT/.deploy.lock; flock -n 9 || { echo \"un altro deploy è in corso\"; exit 1; }; cd $REMOTE_ROOT && rm -rf src.prev && if [ -d src ]; then mv src src.prev; fi && mv src.new src && cd deploy && docker compose -p $COMPOSE_PROJECT --env-file .env up -d --build'"
esegui "ssh $SSH_HOST 'docker compose -p $COMPOSE_PROJECT -f $REMOTE_ROOT/deploy/compose.yaml ps --format \"table {{.Name}}\t{{.Status}}\"'"

# ---------- 5. verifica ----------
verifica
log "deploy di $(git log --oneline -1 "$COMMIT") completato. Log: $LOG"
