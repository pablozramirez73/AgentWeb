# Usato da tools/lightning-compat/run.sh.
# Finto server vLLM OpenAI-compatibile: registra i body ricevuti e risponde con token id e logprobs.
import json, sys
from http.server import BaseHTTPRequestHandler, HTTPServer

LOG = sys.argv[2]

class H(BaseHTTPRequestHandler):
    def do_POST(self):
        body = json.loads(self.rfile.read(int(self.headers["content-length"])))
        with open(LOG, "a") as f:
            f.write(json.dumps({"path": self.path, "auth": self.headers.get("authorization"), "body": body}) + "\n")
        n = len(body.get("messages", []))
        resp = {
            "id": "cmpl", "object": "chat.completion", "model": body["model"],
            "prompt_token_ids": list(range(1, 3 + n)),
            "choices": [{"index": 0, "message": {"role": "assistant", "content": "4"},
                         "token_ids": [101, 102],
                         "logprobs": {"content": [{"token": "4", "logprob": -0.1}, {"token": "", "logprob": -0.2}]},
                         "finish_reason": "stop"}],
            "usage": {"prompt_tokens": 2 + n, "completion_tokens": 2, "total_tokens": 4 + n},
        }
        data = json.dumps(resp).encode()
        self.send_response(200)
        self.send_header("content-type", "application/json")
        self.send_header("content-length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)
    def log_message(self, *a): pass

HTTPServer(("127.0.0.1", int(sys.argv[1])), H).serve_forever()
