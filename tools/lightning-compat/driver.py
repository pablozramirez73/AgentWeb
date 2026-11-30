# Usato da tools/lightning-compat/run.sh.
# Riproduce le chiamate del trainer verl (agl_rollout_manager.py / trainer.py) contro il gateway .NET,
# validando ogni risposta con i modelli Pydantic originali. Fase "upstream": i rollout li esegue il
# LocalReconciler Python originale; fase "dotnet": li esegue il controller .NET.
import asyncio, json, sys, time, uuid
from omegaconf import OmegaConf
from agentlightning.client import AgentLightningSyncClient, AgentLightningAsyncClient
from agentlightning.schemas import Event, Model, Rollout, RolloutCreate, RolloutState, TERMINAL_STATES
from agentlightning.controller.local_reconciler import LocalReconciler

BASE, KEY, PHASE, VLLM_LOG = sys.argv[1], sys.argv[2], sys.argv[3], sys.argv[4]
MODEL = "Qwen/compat-test"
c = AgentLightningSyncClient(base_url=BASE, key=KEY, timeout=30)
checks = []
def ok(cond, msg):
    checks.append((bool(cond), msg)); print(("PASS " if cond else "FAIL ") + msg); 

# healthz senza chiave
ok(AgentLightningSyncClient(base_url=BASE).get("/healthz").json() == {"status": "ok"}, "healthz")
ok(AgentLightningSyncClient(base_url=BASE).get("/api/rollouts", params={"state_in": "queuing"}).status_code == 401, "api senza chiave -> 401")

# register_model come il trainer
models = [Model(model=MODEL, endpoint=f"http://127.0.0.1:8011/v1", version=3)]
r = c.post_with_retry("/api/models", json=[m.model_dump(mode="json") for m in models])
ok(r.status_code == 201 and [Model.model_validate(x) for x in r.json()] == models, "POST /api/models")

# _create_rollouts come il trainer (id preassegnati, exclude_none, metadata={})
cfg = {"timeout_seconds": 60, "local": {"agent_class": "compat_agent:Agent", "env_map": {"QUESTION": "input.question", "EXPECTED": "input.answer"}}}
reqs = []
for i in range(3):
    rq = RolloutCreate(input={"question": f"{i}+2?", "answer": "4", "data_id": f"d{i}"}, is_train=(i != 2), config=cfg, metadata={})
    reqs.append(rq.model_copy(update={"rollout_id": uuid.uuid4().hex}))
broken = RolloutCreate(input={"x": 1}, config={"timeout_seconds": 60, "local": {"agent_class": "compat_agent:Broken"}}, metadata={}).model_copy(update={"rollout_id": uuid.uuid4().hex})
reqs.append(broken)
payload = [q.model_dump(mode="json", exclude_none=True) for q in reqs]
r = c.post_with_retry("/api/rollouts", json=payload)
created = [Rollout.model_validate(x) for x in r.json()]
ok(r.status_code == 201 and [x.rollout_id for x in created] == [q.rollout_id for q in reqs], "POST /api/rollouts (Rollout.model_validate)")
r2 = c.post_with_retry("/api/rollouts", json=payload)
ok([Rollout.model_validate(x) for x in r2.json()] == created, "POST /api/rollouts idempotente")

async def run_upstream_controller(stop_after):
    cfg = OmegaConf.create({"runner_type": "local", "agl_server": {"url": BASE, "agent_url": None, "key": KEY},
                            "local_runner": {"maximum_size": 10, "poll_interval": 0.5}})
    async with AgentLightningAsyncClient(base_url=BASE, key=KEY, timeout=30) as api:
        rec = LocalReconciler(api, cfg)
        task = asyncio.create_task(rec.run())
        await asyncio.to_thread(stop_after)
        rec.stop(); await task

def wait_terminal():
    deadline = time.time() + 90
    pending = {q.rollout_id for q in reqs}
    while pending and time.time() < deadline:
        for rid in list(pending):
            p = c.get(f"/api/rollouts/{rid}").json()
            ro = Rollout.model_validate(p["rollout"] if "rollout" in p else p)  # come _get_rollout
            if ro.status.state in TERMINAL_STATES: pending.discard(rid)
        time.sleep(0.3)
    ok(not pending, f"tutti i rollout terminali ({PHASE})")

if PHASE == "upstream": asyncio.run(run_upstream_controller(wait_terminal))
else: wait_terminal()

for q in reqs[:3]:
    det = c.get(f"/api/rollouts/{q.rollout_id}").json()
    ro = Rollout.model_validate(det["rollout"])
    ok(ro.status.state == RolloutState.SUCCEEDED and ro.status.last_attempt_id == "0" and det["attempts"] == ["0"], f"{q.rollout_id[:8]} succeeded, attempts=['0']")
    raw = [Event.model_validate(e) for e in c.get(f"/api/rollouts/{q.rollout_id}/events", params={"include_routed_experts": False}).json()]
    trip = [Event.model_validate(e) for e in c.get(f"/api/rollouts/{q.rollout_id}/events", params={"format": "triplet"}).json()]
    mr = [e for e in raw if e.event_type == "model_request"]
    ok(len(mr) == 2 and all(e.data["status"] == "ok" and e.data["model"] == MODEL and e.data["server"]["version"] == 3 for e in mr), "  2 model_request grezzi")
    rew = [e for e in trip if e.event_type == "reward"]
    ok(rew and rew[0].data == {"value": 1.0, "source": "agent"}, "  reward in triplet")
    tm = [e.data for e in trip if e.event_type == "model_request"]
    ok(len(tm) == 2 and tm[0]["response_token_ids"] == [101, 102] and tm[0]["response_log_probs"] == [-0.1, -0.2]
       and tm[1]["prompt_token_ids"] == [1, 2, 3, 4, 5] and set(tm[0]) >= {"prompt_token_ids", "response_token_ids", "response_log_probs", "server"}, "  triplet model_request")

b = Rollout.model_validate(c.get(f"/api/rollouts/{broken.rollout_id}").json()["rollout"])
ok(b.status.state == RolloutState.FAILED and "exited with code 1" in (b.status.error_message or ""), f"agente che fallisce -> failed ({b.status.error_message!r})")

# body inviati al finto vLLM: modello forzato, temperatura per modo, token id, logprobs solo in train
sent = [json.loads(l) for l in open(VLLM_LOG)]
train = [s["body"] for s in sent if s["body"]["temperature"] == 1]
val = [s["body"] for s in sent if s["body"]["temperature"] == 0.7]
ok(len(train) == 4 and len(val) == 2, f"upstream: 4 chiamate train, 2 val (trovate {len(train)}/{len(val)})")
ok(all(s["body"]["model"] == MODEL and s["body"]["return_token_ids"] is True and s["auth"] is None for s in sent), "upstream: modello forzato, return_token_ids, nessuna chiave del gateway")
ok(all(b.get("logprobs") is True for b in train) and all("logprobs" not in b for b in val), "upstream: logprobs solo in train")

page = c.get("/api/rollouts/terminal", params={"after": 0, "limit": 1000}).json()
ok(page["total_terminal"] == 4 and page["next_after"] == 4 and {i["data_id"] for i in page["items"]} >= {"d0", "d1", "d2"}, "GET /api/rollouts/terminal")

# pause/drain come trainer._pause_and_drain_gateway
p = c.post_with_retry("/proxy/pause", json={"reason": "rollout_done step=1"}, timeout=300.0).json()
ok(p["paused"] is True and p["inflight"] == 0, "POST /proxy/pause")
rid = reqs[0].rollout_id
pr = AgentLightningSyncClient(base_url=BASE, key=KEY).post(f"/proxy/rollout/{rid}/attempt/0/mode/train/openai/v1/chat/completions", json={"messages": []})
ok(pr.status_code == 429 and pr.headers.get("x-agl-paused") == "true", "proxy in pausa -> 429")
ok(c.get("/proxy/state").json()["inflight"] == 0, "GET /proxy/state")
ok(c.post_with_retry("/proxy/resume").json()["paused"] is False, "POST /proxy/resume")

ok(c.delete("/api/models").json() == {"status": "ok"}, "DELETE /api/models")
ok(c.delete(f"/api/rollouts/{rid}").status_code == 204 and c.delete(f"/api/rollouts/{rid}").status_code == 204, "DELETE rollout idempotente")

failed = [m for good, m in checks if not good]
print(f"\n{len(checks) - len(failed)}/{len(checks)} controlli passati ({PHASE})")
sys.exit(1 if failed else 0)
