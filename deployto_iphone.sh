#!/usr/bin/env bash
# Compila l'app MAUI per iOS e la installa/avvia sull'iPhone collegato.
# Uso: ./deployto_iphone.sh [UDID]
#   UDID              opzionale; altrimenti IPHONE_UDID o rilevato con devicectl
#   AGENTWEB_SERVER   server compilato nell'app (default https://agent.syntaxnode.work/)
#   CONFIG            Debug (default) o Release
#   BUILD_LOG         file del log di build (default AgentWeb/bin/deployto_iphone-build.log)
# La firma è automatica (keychain + profili di Xcode): nessuna identità nel repo.
# L'output della build va solo su file: a video (e nel contesto di un agente) arrivano
# al massimo 20 righe di errore.
set -euo pipefail

BUNDLE_ID="com.lucaguelfi.agentweb"
SERVER="${AGENTWEB_SERVER:-https://agent.syntaxnode.work/}"
CONFIG="${CONFIG:-Debug}"
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
PROJECT="$ROOT/AgentWeb/AgentWeb.csproj"
APP="$ROOT/AgentWeb/bin/$CONFIG/net11.0-ios/ios-arm64/AgentWeb.app"
BUILD_LOG="${BUILD_LOG:-$ROOT/AgentWeb/bin/deployto_iphone-build.log}"

die()  { printf '\033[31mERRORE:\033[0m %s\n' "$*" >&2; exit 1; }
warn() { printf '\033[33mATTENZIONE:\033[0m %s\n' "$*" >&2; }
step() { printf '\n\033[36m==>\033[0m %s\n' "$*"; }

[[ "$(uname)" == "Darwin" ]] || die "serve macOS con Xcode."
for cmd in dotnet xcrun jq plutil security; do
  command -v "$cmd" >/dev/null || die "comando '$cmd' non trovato nel PATH."
done
[[ -f "$PROJECT" ]] || die "progetto non trovato: $PROJECT"
[[ "$CONFIG" == "Debug" || "$CONFIG" == "Release" ]] || die "CONFIG deve essere Debug o Release (ricevuto: $CONFIG)."
[[ "$SERVER" == */ ]] || SERVER="$SERVER/"

TMP="$(mktemp -d)"
trap 'rm -rf "$TMP"' EXIT

# --- 1. iPhone ---------------------------------------------------------------
step "Cerco l'iPhone con devicectl"
UDID="${1:-${IPHONE_UDID:-}}"
xcrun devicectl list devices --json-output "$TMP/devices.json" >/dev/null 2>&1 \
  || die "'xcrun devicectl list devices' è fallito. Xcode è installato e configurato (xcode-select -p)?"
DEVICES="$(jq -r '.result.devices[]
  | select(.hardwareProperties.platform == "iOS" and .connectionProperties.pairingState == "paired")
  | "\(.hardwareProperties.udid)\t\(.deviceProperties.name)"' "$TMP/devices.json")"

if [[ -n "$UDID" ]]; then
  grep -q "^$UDID	" <<<"$DEVICES" || die "nessun iPhone abbinato con UDID $UDID. Dispositivi visti:
${DEVICES:-  (nessuno)}"
else
  COUNT="$(grep -c . <<<"$DEVICES" || true)"
  [[ "$COUNT" -gt 0 ]] || die "nessun iPhone abbinato. Collegalo via USB (o stessa Wi-Fi), sbloccalo, accetta 'Autorizza questo computer' e attiva Modalità sviluppatore."
  [[ "$COUNT" -eq 1 ]] || die "più iPhone abbinati: passa l'UDID come argomento o in IPHONE_UDID.
$DEVICES"
  UDID="$(cut -f1 <<<"$DEVICES")"
fi
echo "Dispositivo: $(grep "^$UDID	" <<<"$DEVICES" | cut -f2) ($UDID)"

# --- 2. Profilo di provisioning (solo avviso) --------------------------------
step "Controllo il profilo di provisioning"
NOW="$(date -u +%s)"; BEST=0
for dir in "$HOME/Library/Developer/Xcode/UserData/Provisioning Profiles" "$HOME/Library/MobileDevice/Provisioning Profiles"; do
  for p in "$dir"/*.mobileprovision; do
    [[ -f "$p" ]] || continue
    security cms -D -i "$p" >"$TMP/p.plist" 2>/dev/null || continue
    appid="$(plutil -extract Entitlements.application-identifier raw "$TMP/p.plist" 2>/dev/null || true)"
    [[ "$appid" == *".$BUNDLE_ID" || "$appid" == *".*" ]] || continue
    plutil -extract ProvisionedDevices xml1 -o - "$TMP/p.plist" 2>/dev/null | grep -qi "$UDID" || continue
    exp="$(plutil -extract ExpirationDate raw "$TMP/p.plist")"
    ts="$(date -j -u -f '%Y-%m-%dT%H:%M:%SZ' "$exp" +%s 2>/dev/null || echo 0)"
    (( ts > BEST )) && BEST=$ts
  done
done
if (( BEST == 0 )); then
  warn "nessun profilo per $BUNDLE_ID e questo iPhone: la build proverà la firma automatica. Se fallisce, apri un progetto con lo stesso bundle id in Xcode col telefono collegato."
else
  DAYS=$(( (BEST - NOW) / 86400 ))
  EXP_TXT="$(date -r "$BEST" '+%Y-%m-%d %H:%M')"
  if (( BEST <= NOW )); then
    die "il profilo è scaduto il $EXP_TXT. Rinnovalo da Xcode (build sul dispositivo col telefono collegato) e riprova."
  elif (( DAYS < 7 )); then
    warn "il profilo scade il $EXP_TXT (tra $DAYS giorni): dopo l'app non si aprirà più. Rinnovalo da Xcode."
  else
    echo "Profilo valido fino al $EXP_TXT."
  fi
fi

# --- 3. Build ----------------------------------------------------------------
step "Compilo ($CONFIG, ios-arm64, server $SERVER)"
mkdir -p "$(dirname "$BUILD_LOG")"
echo "Log completo: $BUILD_LOG"
if ! dotnet build "$PROJECT" -f net11.0-ios -c "$CONFIG" -p:RuntimeIdentifier=ios-arm64 \
      -p:AgentWebServer="$SERVER" -nologo -v:minimal >"$BUILD_LOG" 2>&1; then
  grep -E ': error ' "$BUILD_LOG" | sed -E 's/ \[[^]]*\.csproj[^]]*\]$//' | sort -u | head -n 20 >&2 \
    || tail -n 20 "$BUILD_LOG" >&2
  if grep -qiE 'provisioning|codesign|signing identity' "$BUILD_LOG"; then
    warn "errore di firma: apri Xcode col telefono collegato per rigenerare il profilo, o passa -p:CodesignKey=\"Apple Development\"."
  fi
  die "build fallita. Dettagli in $BUILD_LOG"
fi
echo "Build ok ($(grep -c ': warning ' "$BUILD_LOG" || true) warning nel log)."
[[ -d "$APP" ]] || die "bundle non trovato dopo la build: $APP"
grep -aqF "$SERVER" "$APP/AgentWeb.dll" \
  || die "l'URL $SERVER non risulta compilato in AgentWeb.dll: l'app non saprebbe a quale server collegarsi."

# --- 4. Installazione e avvio ------------------------------------------------
step "Installo sull'iPhone"
xcrun devicectl device install app --device "$UDID" "$APP" >"$TMP/install.log" 2>&1 || {
  tail -n 15 "$TMP/install.log" >&2
  die "installazione fallita. Telefono sbloccato, Modalità sviluppatore attiva, sviluppatore autorizzato in Impostazioni > Generali > VPN e gestione dispositivi?"
}

step "Avvio l'app"
xcrun devicectl device process launch --device "$UDID" --terminate-existing "$BUNDLE_ID" >"$TMP/launch.log" 2>&1 || {
  tail -n 10 "$TMP/launch.log" >&2
  warn "installata, ma l'avvio è fallito (telefono bloccato?). Aprila a mano."
}

printf '\n\033[32mFatto:\033[0m AgentWeb (%s) aggiornata sul dispositivo %s.\n' "$CONFIG" "$UDID"
