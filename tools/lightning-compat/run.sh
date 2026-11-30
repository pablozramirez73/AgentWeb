#!/bin/bash
# Verifica di compatibilità del gateway Lightning (/agl) con il codice Python originale di agent-lightning.
# Uso: tools/lightning-compat/run.sh <upstream|dotnet>
#   upstream: i rollout li esegue il LocalReconciler Python originale
#   dotnet:   li esegue il controller .NET (worker Python originale, AllowedAgentModules)
# Requisiti (variabili d'ambiente):
#   AGL_PYTHON        python con agentlightning installato (pip install agentlightning oppure dal repo)
#   AGENTWEB_TEST_PG  Postgres con pgvector, come per i test (Host=...;Username=...;Password=...;Database=postgres)
# Prima: dotnet build AgentWeb.Web -c Release
set -u
PHASE=${1:?upstream|dotnet}
: "${AGL_PYTHON:?serve AGL_PYTHON}"; : "${AGENTWEB_TEST_PG:?serve AGENTWEB_TEST_PG}"
DIR=$(cd "$(dirname "$0")" && pwd); ROOT=$(cd "$DIR/../.." && pwd)
PORT=${AGL_COMPAT_PORT:-5310}; VLLM_PORT=8011
WORK=$(mktemp -d)

"$AGL_PYTHON" "$DIR/fake_vllm.py" $VLLM_PORT "$WORK/vllm.log" & VLLM=$!
trap 'kill $VLLM ${SRV:-} 2>/dev/null; rm -rf "$WORK"' EXIT
export ASPNETCORE_URLS=http://127.0.0.1:$PORT ASPNETCORE_ENVIRONMENT=Development OTEL_EXPORTER_OTLP_ENDPOINT=
export ConnectionStrings__Default="${AGENTWEB_TEST_PG/Database=postgres/Database=agentweb_lightning_compat_${PHASE}_$$}"
export AgentSettings__Path="$WORK/agentsettings.json"
export Lightning__Enabled=true Lightning__Key=compat-key Lightning__DefaultProxy__ModelName=Qwen/compat-test
export PYTHONPATH="$DIR"   # compat_agent importabile dal worker
if [ "$PHASE" = dotnet ]; then
  export Lightning__Controller__Enabled=true Lightning__Controller__PollIntervalSeconds=0.5 \
         Lightning__Controller__PublicBaseUrl=http://127.0.0.1:$PORT \
         Lightning__Controller__PythonExecutable="$AGL_PYTHON" Lightning__Controller__AllowedAgentModules__0=compat_agent \
         Lightning__Controller__PassThroughEnvironment__0=PYTHONPATH
fi
(cd "$ROOT/AgentWeb.Web" && exec dotnet bin/Release/net11.0/AgentWeb.Web.dll) > "$WORK/server.log" 2>&1 & SRV=$!
for _ in $(seq 1 60); do curl -sf http://127.0.0.1:$PORT/agl/healthz >/dev/null && break; sleep 1; done
"$AGL_PYTHON" "$DIR/driver.py" http://127.0.0.1:$PORT/agl compat-key "$PHASE" "$WORK/vllm.log"; RC=$?
[ $RC -ne 0 ] && tail -50 "$WORK/server.log"
kill $SRV $VLLM 2>/dev/null; wait $SRV $VLLM 2>/dev/null
exit $RC
