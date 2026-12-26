#!/usr/bin/env bash
# =====================================================================================================
# android_build.sh — compila, firma e installa l'app MAUI AgentWeb su Android, con log di ogni istruzione.
# =====================================================================================================
#
# USO
#   ./android_build.sh [opzioni]
#
# COSA FA, IN ORDINE (si ferma al primo errore)
#   1. Controlli: dotnet con il workload maui-android, Android SDK (ANDROID_HOME), JDK, adb, apksigner.
#   2. Dispositivo: trova il telefono/emulatore (--device, oppure il primo collegato) e verifica che sia autorizzato.
#   3. Build: dotnet build -f net11.0-android -c Release -p:AgentWebServer=<server> -p:AndroidPackageFormats=<apk|aab>.
#      Senza --keystore firma con la chiave di debug (va bene per installare a mano, non per il Play Store).
#   4. Verifiche: URL del server davvero compilato nell'app (senza, l'app punta a localhost e non mostra canali),
#      firma del pacchetto (apksigner) e package/versione (aapt2).
#   5. Installazione con adb e, salvo --no-launch, avvio dell'app. Un .aab non si installa: solo build.
#
# OPZIONI
#   -s, --server URL        server compilato nell'app (default https://agent.syntaxnode.work/)
#   -d, --device SERIALE    seriale adb del dispositivo (default: il primo collegato; vedi `adb devices`)
#       --format apk|aab    formato del pacchetto (default apk; aab per il Play Store, implica --no-install)
#       --keystore FILE     keystore di release (fuori dal repo); password nella variabile AGENTWEB_ANDROID_KEYSTORE_PASS
#       --alias NOME        alias della chiave nel keystore (obbligatorio con --keystore)
#       --clean             cancella bin/obj dell'app Android prima di compilare
#       --no-install        compila e firma soltanto
#       --no-launch         installa senza avviare l'app
#   -h, --help              mostra questa documentazione
#
# LOG
#   Ogni istruzione eseguita (righe "+ [riga N]") e tutto l'output dei comandi vanno a video e nel file
#   .logs/android-AAAAMMGG-HHMMSS.log nella radice del repo (cartella esclusa da git). Ogni riga ha data e ora.
#
# DISPOSITIVO NON TROVATO O "unauthorized"
#   Sul telefono: Impostazioni → Info sul telefono → tocca 7 volte "Numero build"; poi Opzioni sviluppatore →
#   Debug USB attivo. Collegalo col cavo e accetta "Consenti debug USB" per questo Mac.
#   In alternativa: Debug wireless, poi `adb pair <ip:porta>` e `adb connect <ip:porta>`.
#
# INSTALLAZIONE FALLITA PER FIRMA DIVERSA (INSTALL_FAILED_UPDATE_INCOMPATIBLE)
#   L'app già installata è firmata con un'altra chiave (es. debug di un altro Mac): disinstallala dal telefono
#   (o `adb uninstall com.companyname.agentweb`; cancella i dati dell'app) e rilancia.
#
# ESEMPI
#   ./android_build.sh                                         # build per produzione, installa e avvia
#   ./android_build.sh -s http://macbook.local:5294/           # app che punta al server di sviluppo sul Mac
#   ./android_build.sh --no-install                            # solo l'APK
#   AGENTWEB_ANDROID_KEYSTORE_PASS=... ./android_build.sh --format aab --keystore ~/keys/agentweb.keystore --alias agentweb
#
# SICUREZZA
#   Nessun keystore né password nello script, nel .csproj o nel repo: il keystore si passa con --keystore,
#   la password solo dalla variabile d'ambiente e non compare nei log (vedi CLAUDE.md).
# =====================================================================================================

set -Eeuo pipefail

# ---------- configurazione ----------
PROJECT="AgentWeb/AgentWeb.csproj"
TFM="net11.0-android"
CONFIG="Release"
SERVER="https://agent.syntaxnode.work/"
FORMAT="apk"
DEVICE=""; KEYSTORE=""; ALIAS=""
CLEAN=0; INSTALL=1; LAUNCH=1

# ---------- argomenti ----------
while [[ $# -gt 0 ]]; do
  case "$1" in
    -s|--server) SERVER="${2:?URL mancante}"; shift 2 ;;
    -d|--device) DEVICE="${2:?manca il dispositivo}"; shift 2 ;;
    --format) FORMAT="${2:?manca il formato}"; shift 2 ;;
    --keystore) KEYSTORE="${2:?manca il keystore}"; shift 2 ;;
    --alias) ALIAS="${2:?alias mancante}"; shift 2 ;;
    --clean) CLEAN=1; shift ;;
    --no-install) INSTALL=0; LAUNCH=0; shift ;;
    --no-launch) LAUNCH=0; shift ;;
    -h|--help) awk '/^# =====/ {n++; if (n == 3) exit; next} n >= 1 {sub(/^# ?/, ""); print}' "$0"; exit 0 ;;
    *) echo "Opzione sconosciuta: $1 (vedi --help)" >&2; exit 2 ;;
  esac
done
[[ "$SERVER" == */ ]] || SERVER="$SERVER/"
case "$FORMAT" in apk) ;; aab) INSTALL=0; LAUNCH=0 ;; *) echo "Formato non valido: $FORMAT (apk o aab)" >&2; exit 2 ;; esac
if [[ -n "$KEYSTORE" ]]; then
  [[ -f "$KEYSTORE" ]] || { echo "Keystore non trovato: $KEYSTORE" >&2; exit 2; }
  [[ -n "$ALIAS" ]] || { echo "Con --keystore serve --alias" >&2; exit 2; }
  [[ -n "${AGENTWEB_ANDROID_KEYSTORE_PASS:-}" ]] || { echo "Con --keystore serve la variabile AGENTWEB_ANDROID_KEYSTORE_PASS" >&2; exit 2; }
fi

# ---------- log a video e su file ----------
REPO="$(cd "$(dirname "$0")" && git rev-parse --show-toplevel)"
cd "$REPO"
mkdir -p .logs
LOG="$REPO/.logs/android-$(date +%Y%m%d-%H%M%S).log"
# Il logger gira in un processo a parte (avviato prima di xtrace, così non traccia se stesso):
# ogni riga di stdout/stderr riceve data e ora e va a video e nel file. All'uscita si aspetta che abbia scritto tutto.
FIFO="$(mktemp -u "${TMPDIR:-/tmp}/android_build.XXXXXX")"; mkfifo -m 600 "$FIFO"
(while IFS= read -r riga || [[ -n "$riga" ]]; do printf '%s %s\n' "$(date '+%F %T')" "$riga"; done < "$FIFO" | tee -a "$LOG") &
LOGGER=$!
exec > "$FIFO" 2>&1
rm -f "$FIFO"
PASSFILE=""
trap 'set +x; [[ -n "$PASSFILE" ]] && rm -f "$PASSFILE"; exec 1>&- 2>&-; wait "$LOGGER" 2>/dev/null' EXIT
trap 'rc=$?; set +x; echo "[ERRORE] interrotto (codice $rc) durante: $BASH_COMMAND"; echo "Log completo: $LOG"' ERR

log()    { echo "[INFO] $*"; }
passo()  { echo; echo "==================== $* ===================="; }
errore() { set +x; echo "[ERRORE] $*"; echo "Log completo: $LOG"; exit 1; }

log "android_build.sh avviato da $(whoami) su $(hostname -s); log: $LOG"
# Da qui ogni istruzione viene stampata (con il numero di riga) prima di essere eseguita.
PS4='+ [riga ${LINENO}] '
set -x

# ---------- 1. controlli ----------
passo "1. Controlli"
command -v dotnet >/dev/null || errore "dotnet non trovato"
dotnet --version
WORKLOADS="$(dotnet workload list || true)"   # in una variabile: con pipefail, grep -q darebbe SIGPIPE a dotnet
grep -q '^maui-android' <<<"$WORKLOADS" || errore "manca il workload maui-android: dotnet workload install maui-android"
SDK="${ANDROID_HOME:-${ANDROID_SDK_ROOT:-$HOME/Library/Android/sdk}}"
[[ -d "$SDK/platforms" ]] || errore "Android SDK non trovato ($SDK): imposta ANDROID_HOME"
ADB="$SDK/platform-tools/adb"
[[ -x "$ADB" ]] || errore "adb non trovato in $SDK/platform-tools: installa platform-tools con sdkmanager"
BUILD_TOOLS="$(find "$SDK/build-tools" -mindepth 1 -maxdepth 1 -type d 2>/dev/null | sort -V | tail -1)"
[[ -n "$BUILD_TOOLS" ]] || errore "build-tools non trovati in $SDK/build-tools"
if [[ -n "${JAVA_HOME:-}" ]]; then "$JAVA_HOME/bin/java" -version; else java -version || errore "JDK non trovato: imposta JAVA_HOME"; fi
git log --oneline -1

# ---------- 2. dispositivo ----------
if [[ $INSTALL -eq 1 ]]; then
  passo "2. Dispositivo"
  "$ADB" start-server
  ELENCO="$("$ADB" devices | awk 'NR > 1 && NF >= 2 {print $1 "\t" $2}')"
  [[ -n "$ELENCO" ]] || errore "nessun dispositivo Android collegato: attiva il Debug USB e collega il telefono (vedi --help)"
  echo "$ELENCO"
  if [[ -z "$DEVICE" ]]; then
    RIGA="$(echo "$ELENCO" | head -1)"
  else
    RIGA="$(echo "$ELENCO" | awk -F'\t' -v d="$DEVICE" '$1 == d' | head -1)"
    [[ -n "$RIGA" ]] || errore "dispositivo $DEVICE non trovato tra quelli collegati"
  fi
  DEVICE="$(echo "$RIGA" | cut -f1)"; STATO="$(echo "$RIGA" | cut -f2)"
  case "$STATO" in
    device) ;;
    unauthorized) errore "il dispositivo $DEVICE non ha autorizzato questo Mac: sblocca il telefono e accetta 'Consenti debug USB'" ;;
    *) errore "il dispositivo $DEVICE è in stato '$STATO': ricollegalo" ;;
  esac
  MODELLO="$("$ADB" -s "$DEVICE" shell getprop ro.product.model | tr -d '\r')"
  VERSIONE="$("$ADB" -s "$DEVICE" shell getprop ro.build.version.release | tr -d '\r')"
  ABI="$("$ADB" -s "$DEVICE" shell getprop ro.product.cpu.abi | tr -d '\r')"
  log "dispositivo scelto: $MODELLO (Android $VERSIONE, $ABI) — seriale $DEVICE"
fi

# ---------- 3. build ----------
passo "3. Build"
if [[ $CLEAN -eq 1 ]]; then rm -rf AgentWeb/bin/$CONFIG/$TFM AgentWeb/obj/$CONFIG/$TFM; fi
ARGS=(build "$PROJECT" -f "$TFM" -c "$CONFIG" -nologo "-p:AgentWebServer=$SERVER" "-p:AndroidPackageFormats=$FORMAT")
if [[ -n "$KEYSTORE" ]]; then
  # La password resta fuori dalla riga di comando e dai log: env: per l'APK, file temporaneo per l'AAB (env: lì non è supportato).
  if [[ "$FORMAT" == "aab" ]]; then
    PASSFILE="$(mktemp "${TMPDIR:-/tmp}/ks.XXXXXX")"; chmod 600 "$PASSFILE"
    { set +x; } 2>/dev/null; printf '%s' "$AGENTWEB_ANDROID_KEYSTORE_PASS" > "$PASSFILE"; set -x
    PASSREF="file:$PASSFILE"
  else
    PASSREF="env:AGENTWEB_ANDROID_KEYSTORE_PASS"
  fi
  ARGS+=("-p:AndroidKeyStore=true" "-p:AndroidSigningKeyStore=$KEYSTORE" "-p:AndroidSigningKeyAlias=$ALIAS"
         "-p:AndroidSigningStorePass=$PASSREF" "-p:AndroidSigningKeyPass=$PASSREF")
else
  log "nessun --keystore: firma con la chiave di debug"
fi
INIZIO=$SECONDS
dotnet "${ARGS[@]}"
log "build completata in $((SECONDS - INIZIO))s"

# ---------- 4. verifiche ----------
passo "4. Verifiche"
OUT="AgentWeb/bin/$CONFIG/$TFM"
PKG=""
for F in "$OUT"/*-Signed."$FORMAT"; do   # il più recente, senza leggere l'output di ls
  [[ -f "$F" ]] || continue
  [[ -z "$PKG" || "$F" -nt "$PKG" ]] && PKG="$F"
done
[[ -n "$PKG" && -f "$PKG" ]] || errore "pacchetto firmato non trovato in $OUT"
ls -la "$PKG"
# Nell'APK gli assembly sono compressi (libassembly-store.so): si verifica la DLL dopo il linker, quella impacchettata.
DLL="AgentWeb/obj/$CONFIG/$TFM/android-arm64/linked/AgentWeb.dll"
[[ -f "$DLL" ]] || errore "assembly dopo il linker non trovato: $DLL"
grep -a -q -F "$SERVER" "$DLL" || errore "l'URL $SERVER non risulta compilato nell'app"
log "server compilato nell'app: $SERVER"
if [[ "$FORMAT" == "apk" ]]; then
  "$BUILD_TOOLS/apksigner" verify --print-certs "$PKG" | grep -E 'Signer: certificate (DN|SHA-256 digest):'
  "$BUILD_TOOLS/aapt2" dump badging "$PKG" | grep -E '^(package|sdkVersion|targetSdkVersion)'
  APPID="$("$BUILD_TOOLS/aapt2" dump packagename "$PKG")"
else
  jarsigner -verify "$PKG" >/dev/null || errore "firma dell'AAB non valida: $PKG"
  log "firma dell'AAB valida"
  APPID=""
fi

# ---------- 5. installazione ----------
if [[ $INSTALL -eq 1 ]]; then
  passo "5. Installazione"
  "$ADB" -s "$DEVICE" install -r "$PKG" \
    || errore "installazione fallita: se il motivo è INSTALL_FAILED_UPDATE_INCOMPATIBLE disinstalla l'app dal telefono (vedi --help)"
  if [[ $LAUNCH -eq 1 ]]; then
    # Activity principale risolta dal package e avviata con am start (monkey invierebbe anche un tocco a caso).
    ACTIVITY="$("$ADB" -s "$DEVICE" shell cmd package resolve-activity --brief "$APPID" | tr -d '\r' | tail -1)"
    "$ADB" -s "$DEVICE" shell am start -W -n "$ACTIVITY" \
      || log "app installata ma non avviata (telefono bloccato?): aprila a mano"
  fi
else
  log "installazione saltata (--no-install o formato aab)"
fi

set +x
passo "Fatto"
log "pacchetto: $PKG — server: $SERVER${DEVICE:+ — dispositivo: $DEVICE}"
log "log completo: $LOG"
