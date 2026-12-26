#!/usr/bin/env bash
# =====================================================================================================
# iphone_build.sh — compila, firma e installa l'app MAUI AgentWeb sull'iPhone, con log di ogni istruzione.
# =====================================================================================================
#
# USO
#   ./iphone_build.sh [opzioni]
#
# COSA FA, IN ORDINE (si ferma al primo errore)
#   1. Controlli: macOS, Xcode (xcodebuild, devicectl), dotnet con il workload maui-ios.
#   2. iPhone: trova il dispositivo (--device, oppure il primo iPhone abbinato) e verifica che sia raggiungibile.
#   3. Firma: cerca un profilo di provisioning valido (non scaduto) per il bundle id che includa l'iPhone,
#      e un'identità "Apple Development" nel portachiavi. Se manca o è scaduto lo RIGENERA da solo: crea con xcodegen
#      un progetto Xcode vuoto con lo stesso bundle id e lo compila con `xcodebuild -allowProvisioningUpdates`
#      (firma automatica, come fa Xcode con Run). Il team è quello di --team o dei profili già presenti.
#   4. Build firmata: dotnet build -f net11.0-ios -c Release -r ios-arm64 -p:AgentWebServer=<server>.
#      La firma la fa MSBuild con l'identità e il profilo trovati (o quelli passati con --identity/--profile).
#   5. Verifiche sul pacchetto: URL del server davvero compilato nell'app (senza, l'app punta a localhost e
#      sul telefono non mostra canali) e firma valida (codesign --verify --deep --strict).
#   6. Installazione con xcrun devicectl e, salvo --no-launch, avvio dell'app.
#
# OPZIONI
#   -s, --server URL        server compilato nell'app (default https://agent.syntaxnode.work/)
#   -d, --device ID         UDID/identificativo devicectl dell'iPhone (default: il primo iPhone abbinato)
#       --identity NOME     identità di firma (CodesignKey), es. "Apple Development: nome@dominio (TEAMID)"
#       --profile NOME      profilo di provisioning (CodesignProvision), es. "iOS Team Provisioning Profile: <bundle id>"
#       --team ID           team Apple per rigenerare il profilo (default: il team dei profili già presenti)
#       --bundle-id ID      bundle id dell'app (default com.lucaguelfi.agentweb, come in AgentWeb.csproj)
#       --apns              abilita le notifiche APNs (-p:ApnsPush=true: serve un account Apple Developer a pagamento)
#       --coreclr           CoreCLR al posto di Mono (-p:CoreClr=true, sperimentale)
#       --clean             cancella bin/obj dell'app iOS prima di compilare
#       --no-install        compila e firma soltanto
#       --no-launch         installa senza avviare l'app
#   -h, --help              mostra questa documentazione
#
# LOG
#   Ogni istruzione eseguita dallo script (bash xtrace, righe che iniziano con "+ [riga N]") e tutto l'output
#   dei comandi (build, codesign, devicectl) vanno a video e nel file .logs/iphone-AAAAMMGG-HHMMSS.log
#   nella radice del repo (cartella esclusa da git). Ogni riga ha data e ora.
#
# PROFILO SCADUTO O MANCANTE (team personale gratuito: i profili durano 7 giorni)
#   Lo script lo rigenera da solo (serve xcodegen: brew install xcodegen, e l'Apple ID in Xcode → Settings → Accounts).
#   Se non ci riesce, a mano, una volta ogni 7 giorni con l'iPhone collegato:
#     Xcode → File → New → Project → iOS App; Bundle Identifier = com.lucaguelfi.agentweb;
#     Signing & Capabilities → Team = il tuo team personale, "Automatically manage signing";
#     scegli l'iPhone come destinazione e premi Run una volta. Poi rilancia questo script.
#
# ESEMPI
#   ./iphone_build.sh                                      # build per produzione, installa e avvia
#   ./iphone_build.sh -s http://macbook.local:5294/        # app che punta al server di sviluppo sul Mac
#   ./iphone_build.sh --no-install                         # solo build firmata
#
# SICUREZZA
#   Nessuna identità di firma, team ID o profilo nello script né nel .csproj: si leggono dal portachiavi
#   e dai profili locali, o si passano da riga di comando (vedi CLAUDE.md).
# =====================================================================================================

set -Eeuo pipefail

# ---------- configurazione ----------
PROJECT="AgentWeb/AgentWeb.csproj"
TFM="net11.0-ios"
RID="ios-arm64"
CONFIG="Release"
SERVER="https://agent.syntaxnode.work/"
BUNDLE_ID="com.lucaguelfi.agentweb"
DEVICE=""; IDENTITY=""; PROFILE=""; TEAM=""
APNS=0; CORECLR=0; CLEAN=0; INSTALL=1; LAUNCH=1

# ---------- argomenti ----------
while [[ $# -gt 0 ]]; do
  case "$1" in
    -s|--server) SERVER="${2:?URL mancante}"; shift 2 ;;
    -d|--device) DEVICE="${2:?manca il dispositivo}"; shift 2 ;;
    --identity) IDENTITY="${2:?identità mancante}"; shift 2 ;;
    --profile) PROFILE="${2:?manca il profilo}"; shift 2 ;;
    --team) TEAM="${2:?manca il team}"; shift 2 ;;
    --bundle-id) BUNDLE_ID="${2:?manca il bundle id}"; shift 2 ;;
    --apns) APNS=1; shift ;;
    --coreclr) CORECLR=1; shift ;;
    --clean) CLEAN=1; shift ;;
    --no-install) INSTALL=0; LAUNCH=0; shift ;;
    --no-launch) LAUNCH=0; shift ;;
    -h|--help) awk '/^# =====/ {n++; if (n == 3) exit; next} n >= 1 {sub(/^# ?/, ""); print}' "$0"; exit 0 ;;
    *) echo "Opzione sconosciuta: $1 (vedi --help)" >&2; exit 2 ;;
  esac
done
[[ "$SERVER" == */ ]] || SERVER="$SERVER/"

# ---------- log a video e su file ----------
REPO="$(cd "$(dirname "$0")" && git rev-parse --show-toplevel)"
cd "$REPO"
mkdir -p .logs
LOG="$REPO/.logs/iphone-$(date +%Y%m%d-%H%M%S).log"
# Il logger gira in un processo a parte (avviato prima di xtrace, così non traccia se stesso):
# ogni riga di stdout/stderr riceve data e ora e va a video e nel file. All'uscita si aspetta che abbia scritto tutto.
FIFO="$(mktemp -u "${TMPDIR:-/tmp}/iphone_build.XXXXXX")"; mkfifo -m 600 "$FIFO"
(while IFS= read -r riga || [[ -n "$riga" ]]; do printf '%s %s\n' "$(date '+%F %T')" "$riga"; done < "$FIFO" | tee -a "$LOG") &
LOGGER=$!
exec > "$FIFO" 2>&1
rm -f "$FIFO"
trap 'set +x; exec 1>&- 2>&-; wait "$LOGGER" 2>/dev/null' EXIT
trap 'rc=$?; set +x; echo "[ERRORE] interrotto (codice $rc) durante: $BASH_COMMAND"; echo "Log completo: $LOG"' ERR

log()    { echo "[INFO] $*"; }
passo()  { echo; echo "==================== $* ===================="; }
errore() { set +x; echo "[ERRORE] $*"; echo "Log completo: $LOG"; exit 1; }

log "iphone_build.sh avviato da $(whoami) su $(hostname -s); log: $LOG"
# Da qui ogni istruzione viene stampata (con il numero di riga) prima di essere eseguita.
PS4='+ [riga ${LINENO}] '
set -x

# ---------- 1. controlli ----------
passo "1. Controlli"
[[ "$(uname -s)" == "Darwin" ]] || errore "serve macOS con Xcode"
command -v xcodebuild >/dev/null || errore "Xcode non trovato"
xcodebuild -version
command -v dotnet >/dev/null || errore "dotnet non trovato"
dotnet --version
WORKLOADS="$(dotnet workload list || true)"   # in una variabile: con pipefail, grep -q darebbe SIGPIPE a dotnet
grep -q '^maui-ios' <<<"$WORKLOADS" || errore "manca il workload maui-ios: dotnet workload install maui-ios"
git log --oneline -1

# ---------- 2. iPhone ----------
TMPJSON="$(mktemp "${TMPDIR:-/tmp}/devices.XXXXXX")"
if [[ $INSTALL -eq 1 ]]; then
  passo "2. iPhone"
  xcrun devicectl list devices --json-output "$TMPJSON" >/dev/null
  # Riga per ogni iPhone: identificativo, UDID, nome, modello, stato del collegamento.
  ELENCO="$(python3 -I - "$TMPJSON" <<'PY'
import json, sys
d = json.load(open(sys.argv[1]))
for x in d.get("result", {}).get("devices", []):
    hw, cp, dp = x.get("hardwareProperties", {}), x.get("connectionProperties", {}), x.get("deviceProperties", {})
    if hw.get("platform") == "iOS" and hw.get("deviceType") == "iPhone":
        print("\t".join([x.get("identifier", ""), hw.get("udid", ""), dp.get("name", ""), hw.get("marketingName", ""),
                         cp.get("tunnelState", "?"), cp.get("pairingState", "?")]))
PY
)"
  rm -f "$TMPJSON"
  [[ -n "$ELENCO" ]] || errore "nessun iPhone abbinato a questo Mac: collegalo col cavo e accetta 'Autorizza questo computer'"
  echo "$ELENCO"
  if [[ -z "$DEVICE" ]]; then
    RIGA="$(echo "$ELENCO" | head -1)"
  else
    RIGA="$(echo "$ELENCO" | awk -F'\t' -v d="$DEVICE" '$1 == d || $2 == d' | head -1)"
    [[ -n "$RIGA" ]] || errore "dispositivo $DEVICE non trovato tra quelli abbinati"
  fi
  DEVICE="$(echo "$RIGA" | cut -f2)"; [[ -n "$DEVICE" ]] || DEVICE="$(echo "$RIGA" | cut -f1)"
  TUNNEL="$(echo "$RIGA" | cut -f5)"
  log "iPhone scelto: $(echo "$RIGA" | cut -f3,4) — UDID $DEVICE — collegamento: $TUNNEL"
  # "unavailable" = spento, bloccato da tempo, fuori dalla rete o senza cavo: l'installazione fallirebbe.
  if [[ "$TUNNEL" == "unavailable" ]]; then
    errore "l'iPhone non è raggiungibile: sbloccalo, collegalo col cavo (o stessa rete Wi-Fi) e verifica Modalità sviluppatore attiva"
  fi
else
  rm -f "$TMPJSON"
fi

# ---------- 3. firma ----------
passo "3. Firma"
IDENTITA="$(security find-identity -v -p codesigning || true)"
grep -q "Apple Development" <<<"$IDENTITA" || errore "nessuna identità 'Apple Development' nel portachiavi: accedi con il tuo Apple ID in Xcode → Settings → Accounts"
ADESSO="$(date -u +%Y-%m-%dT%H:%M:%SZ)"
# Cerca un profilo valido per BUNDLE_ID (e per l'iPhone, se si installa): nome in TROVATO; annota un team in TEAM_VISTO.
TEAM_VISTO=""
cerca_profilo() {
  TROVATO=""
  local DIR F P NOME APPID SCADE HA_DEVICE TEAM_P DISPOSITIVI
  for DIR in "$HOME/Library/Developer/Xcode/UserData/Provisioning Profiles" "$HOME/Library/MobileDevice/Provisioning Profiles"; do
    [[ -d "$DIR" ]] || continue
    for F in "$DIR"/*.mobileprovision; do
      [[ -f "$F" ]] || continue
      P="$(mktemp "${TMPDIR:-/tmp}/profile.XXXXXX")"
      security cms -D -i "$F" > "$P" 2>/dev/null || { rm -f "$P"; continue; }
      NOME="$(plutil -extract Name raw -o - "$P" 2>/dev/null || true)"
      APPID="$(plutil -extract Entitlements.application-identifier raw -o - "$P" 2>/dev/null || true)"
      SCADE="$(plutil -extract ExpirationDate raw -o - "$P" 2>/dev/null || true)"
      TEAM_P="$(plutil -extract TeamIdentifier.0 raw -o - "$P" 2>/dev/null || true)"
      HA_DEVICE=1
      if [[ $INSTALL -eq 1 ]]; then
        # Prima in una variabile: con pipefail, grep -q che esce al primo risultato darebbe SIGPIPE a plutil.
        DISPOSITIVI="$(plutil -extract ProvisionedDevices xml1 -o - "$P" 2>/dev/null || true)"
        grep -q -F "$DEVICE" <<<"$DISPOSITIVI" || HA_DEVICE=0
      fi
      rm -f "$P"
      # application-identifier = <TEAMID>.<bundle id> (o <TEAMID>.* per un profilo jolly)
      case "${APPID#*.}" in "$BUNDLE_ID"|"*") ;; *) continue ;; esac
      [[ -n "$TEAM_VISTO" ]] || TEAM_VISTO="$TEAM_P"   # solo da un profilo per questa app
      if [[ "$SCADE" < "$ADESSO" ]]; then log "profilo scaduto il $SCADE: $NOME"; continue; fi
      if [[ $HA_DEVICE -eq 0 ]]; then log "profilo senza questo iPhone: $NOME"; continue; fi
      TROVATO="$NOME"; log "profilo valido: $NOME (scade $SCADE)"; return 0
    done
  done
  return 1
}

# Rigenera il profilo come farebbe Xcode con Run: progetto vuoto con lo stesso bundle id, firma automatica.
rinnova_profilo() {
  command -v xcodegen >/dev/null || errore "profilo mancante e xcodegen non installato (brew install xcodegen), oppure rigeneralo con Xcode (vedi --help)"
  local T="${TEAM:-$TEAM_VISTO}"
  [[ -n "$T" ]] || errore "profilo mancante e team sconosciuto: passa --team <TEAMID> (Xcode → Settings → Accounts)"
  local STUB; STUB="$(mktemp -d "${TMPDIR:-/tmp}/stub.XXXXXX")"
  mkdir -p "$STUB/Stub"
  printf 'import UIKit\nUIApplicationMain(CommandLine.argc, CommandLine.unsafeArgv, nil, nil)\n' > "$STUB/Stub/main.swift"
  cat > "$STUB/project.yml" <<YML
name: Stub
targets:
  Stub:
    type: application
    platform: iOS
    deploymentTarget: "15.0"
    sources: [Stub]
    info: { path: Stub/Info.plist, properties: { UILaunchStoryboardName: "" } }
    settings: { PRODUCT_BUNDLE_IDENTIFIER: $BUNDLE_ID, DEVELOPMENT_TEAM: $T, CODE_SIGN_STYLE: Automatic }
YML
  (cd "$STUB" && xcodegen generate -q)
  local DEST="generic/platform=iOS"; [[ $INSTALL -eq 1 ]] && DEST="id=$DEVICE"
  xcodebuild -project "$STUB/Stub.xcodeproj" -scheme Stub -destination "$DEST" -derivedDataPath "$STUB/dd" \
    -allowProvisioningUpdates -allowProvisioningDeviceRegistration build \
    || { rm -rf "$STUB"; errore "xcodebuild non è riuscito a creare il profilo: controlla l'Apple ID in Xcode → Settings → Accounts"; }
  rm -rf "$STUB"
}

if [[ -z "$PROFILE" ]] && ! cerca_profilo; then
  log "nessun profilo valido per $BUNDLE_ID: lo rigenero con xcodebuild"
  rinnova_profilo
  cerca_profilo || errore "profilo ancora assente dopo il rinnovo: rigeneralo con Xcode (vedi --help)"
fi
[[ -n "$PROFILE" ]] || PROFILE="$TROVATO"

# ---------- 4. build firmata ----------
passo "4. Build firmata"
if [[ $CLEAN -eq 1 ]]; then rm -rf AgentWeb/bin/$CONFIG/$TFM AgentWeb/obj/$CONFIG/$TFM; fi
ARGS=(build "$PROJECT" -f "$TFM" -c "$CONFIG" -r "$RID" -nologo "-p:AgentWebServer=$SERVER" "-p:CodesignProvision=$PROFILE")
[[ -n "$IDENTITY" ]] && ARGS+=("-p:CodesignKey=$IDENTITY")
[[ $APNS -eq 1 ]] && ARGS+=("-p:ApnsPush=true")
[[ $CORECLR -eq 1 ]] && ARGS+=("-p:CoreClr=true")
INIZIO=$SECONDS
dotnet "${ARGS[@]}"
log "build completata in $((SECONDS - INIZIO))s"

# ---------- 5. verifiche sul pacchetto ----------
passo "5. Verifiche"
APP="AgentWeb/bin/$CONFIG/$TFM/$RID/AgentWeb.app"
[[ -d "$APP" ]] || errore "pacchetto non trovato: $APP"
grep -a -q -F "$SERVER" "$APP/AgentWeb.dll" || errore "l'URL $SERVER non risulta compilato nell'app"
log "server compilato nell'app: $SERVER"
codesign --verify --deep --strict --verbose=2 "$APP"
codesign -dvv "$APP" 2>&1 | grep -E '^(Identifier|Authority|TeamIdentifier|Signed Time)=' || true
/usr/libexec/PlistBuddy -c 'Print :CFBundleShortVersionString' -c 'Print :CFBundleVersion' "$APP/Info.plist"

# ---------- 6. installazione ----------
if [[ $INSTALL -eq 1 ]]; then
  passo "6. Installazione su iPhone"
  xcrun devicectl device install app --device "$DEVICE" "$APP"
  if [[ $LAUNCH -eq 1 ]]; then
    # Al primo avvio dopo una nuova firma iOS può chiedere di autorizzare lo sviluppatore:
    # Impostazioni → Generali → VPN e gestione dispositivi.
    xcrun devicectl device process launch --device "$DEVICE" "$BUNDLE_ID" || log "app installata ma non avviata (telefono bloccato o sviluppatore da autorizzare): aprila a mano"
  fi
else
  log "installazione saltata (--no-install)"
fi

set +x
passo "Fatto"
log "app: $APP — server: $SERVER${DEVICE:+ — iPhone: $DEVICE}"
log "log completo: $LOG"
