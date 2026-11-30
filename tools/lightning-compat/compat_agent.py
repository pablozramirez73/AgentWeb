# Usato da tools/lightning-compat/run.sh.
# Agente di prova nel formato dell'originale ("modulo:Classe" con run()): usa solo le variabili AGL_*.
import os, httpx

class Agent:
    def run(self):
        base, key = os.environ["AGL_OPENAI_BASE_URL"], os.environ["AGL_KEY"]
        h = {"Authorization": f"Bearer {key}"}
        q = os.environ.get("QUESTION", "?")
        msgs = [{"role": "user", "content": q}]
        r1 = httpx.post(f"{base}/chat/completions", json={"model": "agent-picks-anything", "messages": msgs}, headers=h, timeout=30)
        r1.raise_for_status()
        msgs += [r1.json()["choices"][0]["message"], {"role": "user", "content": "sure?"}]
        r2 = httpx.post(f"{base}/chat/completions", json={"model": "x", "messages": msgs}, headers=h, timeout=30)
        r2.raise_for_status()
        reward = 1.0 if r2.json()["choices"][0]["message"]["content"] == os.environ.get("EXPECTED") else 0.0
        e = httpx.post(os.environ["AGL_EVENT_URL"], json={"event_type": "reward", "data": {"value": reward, "source": "agent"}}, headers=h, timeout=30)
        e.raise_for_status()

class Broken:
    def run(self):
        raise RuntimeError("boom from agent")
