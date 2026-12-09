#!/usr/bin/env bash
# =====================================================================================================
# totale.sh — commit, review, push e deploy di AgentWeb in un solo comando, con log completo.
# =====================================================================================================
#
# USO
#   ./totale.sh -m "messaggio di commit" [opzioni]
#
# COSA FA, IN ORDINE (si ferma al primo errore)
#   1. Controlli: repository git, branch diverso da main/master, strumenti presenti (git, ssh, curl, dotnet).
#   2. Commit: aggiunge i file GIÀ TRACCIATI modificati o cancellati (`git add -u`) e fa il commit con -m.
#      I file nuovi NON tracciati vengono solo elencati: aggiungili tu con `git add <file>` prima, oppure usa --nuovi.
#      Non entrano mai: video.mp4, *.bak, .openqodex/reviews, .openqodex-review (oltre a ciò che .gitignore esclude).
#      Se non c'è niente da committare, passa oltre.
#   3. Test: `dotnet test AgentWeb.Tests -c Release` (come in CI). Servono AGENTWEB_TEST_PG o gli user-secrets.
#   4. Review OpenQodex (obbligatoria prima del push, vedi CLAUDE.md): exit 1 = verdetto "blocked" → stop;
#      exit 2 = review non completa → stop.
#   5. Push del branch corrente su origin (con -u se il branch locale non ha ancora un upstream).
#   6. Deploy sul VPS Contabo (host ssh "contabo") — AZIONE IRREVERSIBILE VERSO PRODUZIONE:
#        - chiede conferma scrivendo "deploy" (salvo --si);
#        - copia `git archive HEAD` in /opt/agentweb/src.new, poi scambia: src → src.prev, src.new → src
#          (così i file cancellati nel repo spariscono anche sul server; src.prev resta come copia precedente);
#        - `docker compose -p agentweb --env-file .env up -d --build` in /opt/agentweb/deploy;
#        - attende che https://agent.syntaxnode.work/healthz risponda 200 (fino a 3 minuti).
#
# OPZIONI
#   -m, --messaggio TESTO   messaggio di commit (obbligatorio solo se ci sono modifiche da committare)
#       --nuovi             aggiunge anche i file non tracciati (git add -A), sempre esclusi video.mp4, *.bak, .openqodex/reviews e .openqodex-review
#       --no-test           salta i test
#       --no-review         salta la review OpenQodex (sconsigliato: CLAUDE.md la richiede prima di ogni push)
#       --no-deploy         si ferma dopo il push
#       --solo-deploy       nessun commit/test/review/push: deploy dell'HEAD corrente (che deve essere già su origin)
#       --si                non chiede conferma per il deploy (per uso non interattivo)
#       --prova             dry run: stampa e registra i comandi senza eseguire nulla che modifichi qualcosa
#   -h, --help              mostra questa documentazione
#
# LOG
#   Tutto (comandi, output e risposte dei comandi, esito ed errori) va a video e nel file
#   .logs/totale-AAAAMMGG-HHMMSS.log nella radice del repo (cartella esclusa da git).
#   Ogni riga ha data e ora; ogni passo riporta il codice di uscita e la durata.
#
# ESEMPI
#   ./totale.sh -m "fix(web): ..."            # commit + test + review + push + deploy (con conferma)
#   ./totale.sh -m "docs: ..." --no-deploy    # tutto tranne il deploy
#   ./totale.sh --solo-deploy                 # rideploy dell'ultimo commit pushato
#   ./totale.sh -m "prova" --prova            # vedi cosa farebbe, senza farlo
#
# SICUREZZA
#   - Nessun segreto nello script: la configurazione di produzione resta in /opt/agentweb/deploy/.env sul VPS.
#   - Non fa push su main/master e non usa mai --force.
# =====================================================================================================

set -Eeuo pipefail

# ---------- configurazione ----------
SSH_HOST="contabo"
REMOTE_ROOT="/opt/agentweb"
COMPOSE_PROJECT="agentweb"
HEALTH_URL="https://agent.syntaxnode.work/healthz"
OPENQODEX="${OPENQODEX:-$HOME/.openqodex/bin/openqodex}"
ESCLUSI=(':(exclude)video.mp4' ':(exclude)*.bak' ':(exclude).openqodex/reviews' ':(exclude).openqodex-review')

# ---------- argomenti ----------
MSG=""; NUOVI=0; TEST=1; REVIEW=1; DEPLOY=1; SOLO_DEPLOY=0; SI=0; PROVA=0
while [[ $# -gt 0 ]]; do
  case "$1" in
    -m|--messaggio) MSG="${2:-}"; shift 2 ;;
    --nuovi) NUOVI=1; shift ;;
    --no-test) TEST=0; shift ;;
    --no-review) REVIEW=0; shift ;;
    --no-deploy) DEPLOY=0; shift ;;
    --solo-deploy) SOLO_DEPLOY=1; shift ;;
    --si) SI=1; shift ;;
    --prova) PROVA=1; shift ;;
    -h|--help) awk '/^# =====/ {n++; if (n == 3) exit; next} n >= 1 {sub(/^# ?/, ""); print}' "$0"; exit 0 ;;
    *) echo "Opzione sconosciuta: $1 (vedi --help)" >&2; exit 2 ;;
  esac
done

# ---------- log a video e su file ----------
REPO="$(git rev-parse --show-toplevel 2>/dev/null)" || { echo "Non sono in un repository git." >&2; exit 1; }
cd "$REPO"
mkdir -p .logs
LOG="$REPO/.logs/totale-$(date +%Y%m%d-%H%M%S).log"
# Ogni riga (stdout e stderr, anche dei comandi lanciati) passa da qui: data/ora davanti, a video e nel file.
# Il logger gira in un processo a parte: all'uscita si aspetta che abbia scritto tutto (anche le righe di errore finali).
FIFO="$(mktemp -u "${TMPDIR:-/tmp}/totale.XXXXXX")"; mkfifo -m 600 "$FIFO"
(while IFS= read -r riga || [[ -n "$riga" ]]; do printf '%s %s\n' "$(date '+%F %T')" "$riga"; done < "$FIFO" | tee -a "$LOG") &
LOGGER=$!
exec > "$FIFO" 2>&1
rm -f "$FIFO"
trap 'exec 1>&- 2>&-; wait "$LOGGER" 2>/dev/null' EXIT

log()   { echo "[INFO] $*"; }
passo() { echo; echo "==================== $* ===================="; }
errore(){ echo "[ERRORE] $*"; exit 1; }
trap 'rc=$?; echo "[ERRORE] interrotto (codice $rc) durante: $BASH_COMMAND"; echo "Log completo: $LOG"' ERR

# Esegue un comando, ne registra testo, output, codice di uscita e durata. In --prova lo mostra soltanto.
esegui() {
  echo "\$ $*"
  if [[ $PROVA -eq 1 ]]; then echo "[PROVA] non eseguito"; return 0; fi
  local inizio=$SECONDS rc=0
  "$@" || rc=$?
  echo "[ESITO] codice $rc in $((SECONDS - inizio))s"
  return $rc
}
# Come esegui, ma per una pipeline/espressione di shell.
esegui_sh() {
  echo "\$ $1"
  if [[ $PROVA -eq 1 ]]; then echo "[PROVA] non eseguito"; return 0; fi
  local inizio=$SECONDS rc=0
  bash -o pipefail -c "$1" || rc=$?
  echo "[ESITO] codice $rc in $((SECONDS - inizio))s"
  return $rc
}

log "totale.sh avviato da $(whoami) su $(hostname -s); log: $LOG"
[[ $PROVA -eq 1 ]] && log "MODALITÀ PROVA: nessuna modifica verrà fatta"

# ---------- 1. controlli ----------
passo "1. Controlli"
BRANCH="$(git branch --show-current)"
[[ -n "$BRANCH" ]] || errore "HEAD staccato: passa su un branch."
[[ "$BRANCH" == "main" || "$BRANCH" == "master" ]] && errore "Sei su $BRANCH: crea prima un branch (git switch -c <nome>)."
log "branch: $BRANCH — ultimo commit: $(git log --oneline -1)"
for t in git ssh curl; do command -v "$t" >/dev/null || errore "manca $t"; done
[[ $TEST -eq 1 && $SOLO_DEPLOY -eq 0 ]] && { command -v dotnet >/dev/null || errore "manca dotnet (oppure usa --no-test)"; }
[[ $REVIEW -eq 1 && $SOLO_DEPLOY -eq 0 ]] && { [[ -x "$OPENQODEX" ]] || errore "OpenQodex non trovato in $OPENQODEX (oppure --no-review)"; }
echo "\$ git status --short"; git status --short

if [[ $SOLO_DEPLOY -eq 0 ]]; then
  # ---------- 2. commit ----------
  passo "2. Commit"
  # Le esclusioni di git add valgono solo per i file da aggiungere: toglie dall'indice quelli già in stage.
  esegui git reset -q -- video.mp4 '*.bak' .openqodex/reviews .openqodex-review
  if [[ $NUOVI -eq 1 ]]; then esegui git add -A -- . "${ESCLUSI[@]}"; else esegui git add -u -- . "${ESCLUSI[@]}"; fi
  NON_TRACCIATI="$(git ls-files --others --exclude-standard)"
  [[ -n "$NON_TRACCIATI" ]] && { log "file non tracciati NON inclusi (usa git add o --nuovi):"; echo "$NON_TRACCIATI" | sed 's/^/    /'; }
  if git diff --cached --quiet; then
    log "niente da committare"
  else
    [[ -n "$MSG" ]] || errore "ci sono modifiche da committare: serve -m \"messaggio\""
    esegui git diff --cached --stat
    esegui git commit -m "$MSG"
  fi

  # ---------- 3. test ----------
  if [[ $TEST -eq 1 ]]; then
    passo "3. Test"
    esegui dotnet test AgentWeb.Tests/AgentWeb.Tests.csproj -c Release --nologo || errore "test falliti: niente push né deploy"
  else
    log "test saltati (--no-test)"
  fi

  # ---------- 4. review OpenQodex ----------
  if [[ $REVIEW -eq 1 ]]; then
    passo "4. Review OpenQodex"
    rc=0; esegui "$OPENQODEX" review || rc=$?
    case $rc in
      0) log "review completa, niente blocca il push" ;;
      1) errore "verdetto BLOCKED: correggi i finding (openqodex findings all) e rilancia" ;;
      *) errore "review non completa (codice $rc): niente push" ;;
    esac
  else
    log "review saltata (--no-review)"
  fi

  # ---------- 5. push ----------
  passo "5. Push"
  if git rev-parse --abbrev-ref --symbolic-full-name '@{u}' >/dev/null 2>&1; then
    esegui git push origin "$BRANCH"
  else
    esegui git push -u origin "$BRANCH"
  fi
fi

# ---------- 6. deploy ----------
if [[ $DEPLOY -eq 0 ]]; then
  log "deploy saltato (--no-deploy)"
else
  passo "6. Deploy in produzione"
  [[ $PROVA -eq 1 ]] || git fetch -q origin "$BRANCH"
  if [[ $PROVA -eq 0 && "$(git rev-parse HEAD)" != "$(git rev-parse "origin/$BRANCH" 2>/dev/null)" ]]; then
    errore "HEAD non coincide con origin/$BRANCH: fai prima il push"
  fi
  COMMIT="$(git rev-parse --short HEAD)"
  log "commit da deployare: $(git log --oneline -1)"
  if [[ $SI -eq 0 && $PROVA -eq 0 ]]; then
    # Senza terminale (es. `! ./totale.sh` da Claude Code, cron, CI) la domanda non si può fare: serve --si.
    { : < /dev/tty; } 2>/dev/null || errore "nessun terminale per chiedere la conferma del deploy: rilancia con --si se vuoi davvero deployare"
    printf 'Il deploy è IRREVERSIBILE verso produzione (%s). Scrivi "deploy" per continuare: ' "$SSH_HOST" > /dev/tty
    read -r risposta < /dev/tty
    log "risposta alla conferma: '$risposta'"
    [[ "$risposta" == "deploy" ]] || errore "deploy annullato"
  fi
  esegui_sh "ssh $SSH_HOST 'rm -rf $REMOTE_ROOT/src.new && mkdir -p $REMOTE_ROOT/src.new'"
  esegui_sh "COPYFILE_DISABLE=1 git archive HEAD | ssh $SSH_HOST 'tar x -C $REMOTE_ROOT/src.new'"
  esegui_sh "ssh $SSH_HOST 'cd $REMOTE_ROOT && rm -rf src.prev && mv src src.prev && mv src.new src && echo $COMMIT > src/.commit'"
  esegui_sh "ssh $SSH_HOST 'cd $REMOTE_ROOT/deploy && docker compose -p $COMPOSE_PROJECT --env-file .env up -d --build'"
  esegui_sh "ssh $SSH_HOST 'docker compose -p $COMPOSE_PROJECT -f $REMOTE_ROOT/deploy/compose.yaml ps'"

  passo "7. Health check"
  if [[ $PROVA -eq 1 ]]; then
    echo "\$ curl $HEALTH_URL"; echo "[PROVA] non eseguito"
  else
    ok=0
    for i in $(seq 1 18); do   # al massimo 18 × (5s di curl + 5s di attesa) = 3 minuti
      code="$(curl -s -o /dev/null -w '%{http_code}' --max-time 5 "$HEALTH_URL" || true)"
      log "tentativo $i: $HEALTH_URL → HTTP $code"
      [[ "$code" == "200" ]] && { ok=1; break; }
      sleep 5
    done
    [[ $ok -eq 1 ]] || errore "il servizio non risponde 200 dopo 3 minuti: controlla 'ssh $SSH_HOST docker logs ${COMPOSE_PROJECT}-server-1'. Copia precedente in $REMOTE_ROOT/src.prev"
  fi
fi

passo "Fatto"
log "branch $BRANCH, commit $(git log --oneline -1)"
log "log completo: $LOG"
