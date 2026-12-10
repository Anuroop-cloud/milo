"""Tiny stand-in for an OpenAI-compatible model server, so the memory service can be tested without paid calls.
Embeddings: hashed bag-of-words (similar words → similar vectors). Extraction: returns the sentence after "remember (that)"."""
import hashlib, json, math, re, sys
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

def embed(text, dims=768):
    v = [0.0] * dims
    for w in re.findall(r"[a-z0-9]+", text.lower()):
        v[int(hashlib.md5(w.encode()).hexdigest(), 16) % dims] += 1.0
    n = math.sqrt(sum(x * x for x in v)) or 1.0
    return [x / n for x in v]

class H(BaseHTTPRequestHandler):
    def log_message(self, *a): pass
    def _send(self, obj):
        b = json.dumps(obj).encode(); self.send_response(200); self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(b))); self.end_headers(); self.wfile.write(b)
    def do_POST(self):
        body = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
        if self.path.endswith("/embeddings"):
            inp = body["input"]; inp = inp if isinstance(inp, list) else [inp]
            return self._send({"object": "list", "data": [{"object": "embedding", "index": i, "embedding": embed(t)} for i, t in enumerate(inp)], "model": "mock"})
        prompt = body["messages"][-1]["content"]
        sysmsg = next((m["content"] for m in body["messages"] if m["role"] == "system"), "")
        open(sys.argv[2], "w").write(str(len(sysmsg) + len(prompt))) if len(sys.argv) > 2 else None
        facts = []
        for m in re.finditer(r"remember (?:that )?([^.\n\"]+)", prompt):
            f = m.group(1).strip()
            if "password" in f.lower() or "api key" in f.lower(): continue   # mimics the custom instruction
            facts.append({"text": f[0].upper() + f[1:]})
        content = json.dumps({"memory": facts})
        self._send({"id": "x", "object": "chat.completion", "model": "mock", "choices": [{"index": 0, "finish_reason": "stop", "message": {"role": "assistant", "content": content}}],
                    "usage": {"prompt_tokens": 1, "completion_tokens": 1, "total_tokens": 2}})

ThreadingHTTPServer(("127.0.0.1", int(sys.argv[1])), H).serve_forever()
