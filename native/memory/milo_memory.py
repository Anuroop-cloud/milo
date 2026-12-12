"""milo_memory.py — Milo's long-term memory, powered by mem0 (open source, runs on this PC).

Milo.exe starts this as a hidden child process and talks to it over loopback HTTP:

    Milo.exe ──(POST http://127.0.0.1:4318/..., X-Milo-Token)──▶ this service ──▶ mem0
                                                                           ├─ facts:  gpt-4o-mini or Claude (your key, passed in by Milo)
                                                                           ├─ vectors: Ollama nomic-embed-text (local, free)
                                                                           └─ storage: Qdrant on disk + SQLite in %APPDATA%\\Milo\\memory

Endpoints (JSON in/out, all need the X-Milo-Token header):
    GET  /health                         → {"ok": true, "count": n}
    POST /add     {"messages": [...], "infer": true}  → {"added": [...], "usage": {...}}
                  infer=true:  one LLM call; mem0 decides what is worth remembering
                  infer=false: zero LLM calls; the text is stored as given (for an explicit "remember X")
    POST /search  {"query": "...", "limit": 6} → {"results": [{"id","memory","score"}]}
    GET  /all                            → {"results": [{"id","memory","created_at"}]}
    POST /delete  {"id": "..."}          → {"ok": true}

Safety:
  * binds 127.0.0.1 only; every request needs the random per-launch token Milo generated (other programs and
    web pages can't read or write your memories); requests carrying a browser Origin header are refused
  * mem0 telemetry is switched off before mem0 is imported
  * exits on its own when Milo exits (parent PID watchdog)
  * the extraction prompt tells mem0 never to store passwords, keys, tokens or other secrets
"""
import json
import os
import re
import sys
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

os.environ["MEM0_TELEMETRY"] = "False"            # must be set before mem0 is imported

HOST = "127.0.0.1"
PORT = int(os.environ.get("MILO_MEMORY_PORT", "4318"))
TOKEN = os.environ.get("MILO_MEMORY_TOKEN", "")
USER = "owner"
MAX_BODY = 200_000

# mem0's built-in extraction prompt is ~8,400 tokens (mostly worked examples about unrelated domains), and it is sent with
# EVERY extraction. This compact prompt keeps mem0's exact output schema at ~5% of the size. Set MILO_FULL_MEM0_PROMPT=1
# to switch back to mem0's original if extraction quality ever looks worse.
COMPACT_EXTRACTION_PROMPT = """You maintain long-term memory for a personal desktop assistant (Milo) that helps one user, a CS student and developer.
From "New Messages", extract facts worth remembering in future conversations.

Keep: projects and what they are for, deadlines/exams/events with dates, goals and plans, preferences (including how the
assistant should behave), people they work with, decisions they made.
Skip: questions, small talk, one-off moods, the assistant's own suggestions unless the user accepted them, and anything already
covered by "Existing Memories" or "Recently Extracted Memories" (if a fact CHANGED, write the new version as a new memory).
Never store secrets: passwords, API keys, tokens, OTPs, card or account numbers.

Each memory is one short, self-contained sentence in the third person, e.g. "User's capstone demo is on December 22, 2026".
Turn relative dates ("next Monday") into absolute dates using "Current Date".

Return ONLY JSON:
{"memory": [{"id": "0", "text": "...", "attributed_to": "user"}]}
Return {"memory": []} when nothing qualifies (this is the common case)."""

CUSTOM_INSTRUCTIONS = """You are extracting memories for Milo, a desktop-pet assistant for one person (a CS student and developer).
Remember durable, useful facts: their projects and what each is for, deadlines and exams, goals, plans, preferences for how
Milo should behave, people they work with, and decisions they made.
Do NOT remember: passwords, API keys, tokens, card or account numbers, or any other secret; one-off small talk;
Milo's own suggestions unless the person accepted them. Keep each memory short and self-contained."""


def build_config():
    data_dir = os.environ.get("MILO_MEMORY_DIR") or os.path.join(os.environ.get("APPDATA", os.path.expanduser("~")), "Milo", "memory")
    os.makedirs(data_dir, exist_ok=True)
    os.environ.setdefault("MEM0_DIR", data_dir)
    test_base = os.environ.get("MILO_MEMORY_TEST_OPENAI_BASE")      # only used by the test suite (mock model server)
    if test_base:
        llm = {"provider": "openai", "config": {"model": "mock", "openai_base_url": test_base, "api_key": "test"}}
        embedder = {"provider": "openai", "config": {"model": "mock-embed", "openai_base_url": test_base, "api_key": "test", "embedding_dims": 768}}
    else:
        if os.environ.get("MILO_BRAIN_PROVIDER", "openai") == "openai":
            llm = {"provider": "openai", "config": {    # key comes from OPENAI_API_KEY, set by Milo for this process only
                "model": os.environ.get("MILO_BRAIN_MODEL", "gpt-4o-mini"),
                "max_tokens": 1000,
            }}
        else:
            llm = {"provider": "anthropic", "config": {
                "model": os.environ.get("MILO_BRAIN_MODEL", "claude-haiku-5-5"),
                "max_tokens": 1000,
                "enable_sampling_parameters": False,   # let the API use its defaults: no model-specific sampling rules to trip over
            }}
        embedder = {"provider": "ollama", "config": {
            "model": os.environ.get("MILO_EMBED_MODEL", "nomic-embed-text"),
            "embedding_dims": 768,                     # nomic-embed-text is 768-d (mem0's default of 512 would not match)
            "ollama_base_url": os.environ.get("OLLAMA_HOST", "http://127.0.0.1:11434"),
        }}
    return {
        "llm": llm,
        "embedder": embedder,
        "vector_store": {"provider": "qdrant", "config": {
            "collection_name": "milo",
            "path": os.path.join(data_dir, "qdrant"),
            "on_disk": True,                           # mem0's default keeps vectors in RAM only: they'd vanish on restart
            "embedding_model_dims": 768,
        }},
        "history_db_path": os.path.join(data_dir, "history.db"),
        # with the compact prompt the rules already live in the system prompt; don't pay for them twice
        "custom_instructions": CUSTOM_INSTRUCTIONS if os.environ.get("MILO_FULL_MEM0_PROMPT") == "1" else None,
    }


MEMORY = None
LOCK = threading.Lock()                               # embedded Qdrant is single-writer; serialize access
USAGE = {"calls": 0, "input_tokens": 0, "output_tokens": 0}   # LLM tokens spent by mem0 for the current request

# Cheap local guard for the zero-LLM path (infer=false has no model to apply the "never store secrets" instruction).
SECRET = re.compile(r"(sk-[A-Za-z0-9_\-]{16,}|ghp_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{20,}|AKIA[0-9A-Z]{16}|xox[abp]-[A-Za-z0-9-]{10,}"
                    r"|-----BEGIN [A-Z ]*PRIVATE KEY|\b(password|passwd|pwd|passcode|pin|otp|api[ _-]?key|secret|token)\b\s*(is|=|:))", re.I)


def looks_secret(text):
    return bool(SECRET.search(text or ""))


def _meter(llm):
    """Wrap the provider client so every LLM call mem0 makes is counted (Milo shows and budgets real usage)."""
    client = getattr(llm, "client", None)
    target = None
    if client is not None and hasattr(client, "messages"):
        target, attr = client.messages, "create"                       # Anthropic
    elif client is not None and hasattr(client, "chat"):
        target, attr = client.chat.completions, "create"               # OpenAI (and the test mock)
    if target is None:
        return
    original = getattr(target, attr)

    def counted(*a, **kw):
        r = original(*a, **kw)
        u = getattr(r, "usage", None)
        USAGE["calls"] += 1
        USAGE["input_tokens"] += int(getattr(u, "input_tokens", None) or getattr(u, "prompt_tokens", 0) or 0)
        USAGE["output_tokens"] += int(getattr(u, "output_tokens", None) or getattr(u, "completion_tokens", 0) or 0)
        return r
    setattr(target, attr, counted)


def get_memory():
    global MEMORY
    if MEMORY is None:
        from mem0 import Memory
        if os.environ.get("MILO_FULL_MEM0_PROMPT") != "1":
            import mem0.memory.main as mm                     # pinned mem0ai==2.2.1: main.py reads this module-level name
            mm.ADDITIVE_EXTRACTION_PROMPT = COMPACT_EXTRACTION_PROMPT
        MEMORY = Memory.from_config(build_config())
        _meter(MEMORY.llm)
    return MEMORY


def _items(res):
    return res.get("results", res) if isinstance(res, dict) else (res or [])


def scrub(mem, memory_id, text, none_left):
    """Forget means forget. mem0 2.2.1's delete() removes the vector but keeps the memory's text in history.db (the ADD row's
    new_memory and a DELETE row's old_memory), and its messages table keeps the last raw messages it was given. Remove this
    memory's history rows and any kept message containing its text (all kept messages once nothing is left), with
    secure_delete on so SQLite overwrites the freed space."""
    db = getattr(mem, "db", None)
    conn = getattr(db, "connection", None)
    if conn is None:
        return
    with getattr(db, "_lock", None) or threading.Lock():
        conn.execute("PRAGMA secure_delete=ON")
        conn.execute("DELETE FROM history WHERE memory_id = ?", (memory_id,))
        if none_left:
            conn.execute("DELETE FROM messages")
        elif text:
            conn.execute("DELETE FROM messages WHERE instr(lower(content), lower(?)) > 0", (text,))
        conn.commit()


class Handler(BaseHTTPRequestHandler):
    server_version = "milo-memory"

    def log_message(self, fmt, *args):               # never log request contents
        pass

    def _send(self, code, obj):
        body = json.dumps(obj).encode("utf-8")
        self.send_response(code)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def _guard(self):
        if self.headers.get("Host") not in (f"127.0.0.1:{PORT}", f"localhost:{PORT}"):
            self._send(403, {"error": "bad host"}); return False
        if self.headers.get("Origin"):
            self._send(403, {"error": "browsers not allowed"}); return False
        if not TOKEN or self.headers.get("X-Milo-Token") != TOKEN:
            self._send(401, {"error": "bad token"}); return False
        return True

    def _json(self):
        n = int(self.headers.get("Content-Length") or 0)
        if n < 0 or n > MAX_BODY:
            raise ValueError("body too large")
        return json.loads(self.rfile.read(n) or b"{}")

    def do_GET(self):
        if not self._guard():
            return
        try:
            if self.path == "/health":
                with LOCK:
                    n = len(_items(get_memory().get_all(filters={"user_id": USER}, top_k=1000)))
                self._send(200, {"ok": True, "count": n})
            elif self.path == "/all":
                with LOCK:
                    items = _items(get_memory().get_all(filters={"user_id": USER}, top_k=1000))
                self._send(200, {"results": [{"id": m.get("id"), "memory": m.get("memory"), "created_at": m.get("created_at")} for m in items]})
            else:
                self._send(404, {"error": "not found"})
        except Exception as e:
            self._send(500, {"error": type(e).__name__ + ": " + str(e)[:300]})

    def do_POST(self):
        if not self._guard():
            return
        try:
            body = self._json()
            if self.path == "/add":
                msgs = body.get("messages")
                if not isinstance(msgs, list) or not msgs:
                    return self._send(400, {"error": "messages must be a non-empty list"})
                msgs = [{"role": m.get("role", "user"), "content": str(m.get("content", ""))[:4000]} for m in msgs if isinstance(m, dict)]
                infer = bool(body.get("infer", True))
                if not infer:
                    msgs = [m for m in msgs if m["role"] == "user" and m["content"].strip() and not looks_secret(m["content"])]
                    if not msgs:
                        return self._send(200, {"added": [], "usage": {"calls": 0, "input_tokens": 0, "output_tokens": 0}})
                with LOCK:
                    for k in USAGE: USAGE[k] = 0
                    res = get_memory().add(msgs, user_id=USER, infer=infer, metadata={"source": str(body.get("source", "milo"))[:40]})
                    used = dict(USAGE)
                added = [m.get("memory") for m in _items(res) if m.get("event", "ADD") == "ADD" and m.get("memory")]
                self._send(200, {"added": added, "usage": used})
            elif self.path == "/search":
                q = str(body.get("query", ""))[:1000]
                limit = max(1, min(20, int(body.get("limit", 6))))
                with LOCK:
                    res = get_memory().search(q, filters={"user_id": USER}, top_k=limit)
                self._send(200, {"results": [{"id": m.get("id"), "memory": m.get("memory"), "score": m.get("score")} for m in _items(res)]})
            elif self.path == "/delete":
                mid = str(body.get("id", ""))
                with LOCK:
                    mem = get_memory()
                    try:
                        old = (mem.get(mid) or {}).get("memory")
                    except Exception:
                        old = None
                    mem.delete(mid)
                    try:
                        scrub(mem, mid, old, len(_items(mem.get_all(filters={"user_id": USER}, top_k=1))) == 0)
                    except Exception as e:                # the memory itself is gone; say so in the log, not the reply
                        print("scrub failed: " + type(e).__name__, file=sys.stderr)
                self._send(200, {"ok": True})
            else:
                self._send(404, {"error": "not found"})
        except Exception as e:
            self._send(500, {"error": type(e).__name__ + ": " + str(e)[:300]})


def parent_alive(pid):
    if pid <= 0:
        return True
    if os.name == "nt":
        import ctypes
        SYNCHRONIZE = 0x00100000
        h = ctypes.windll.kernel32.OpenProcess(SYNCHRONIZE, False, pid)
        if not h:
            return False
        try:
            return ctypes.windll.kernel32.WaitForSingleObject(h, 0) != 0      # WAIT_OBJECT_0 (0) = it exited
        finally:
            ctypes.windll.kernel32.CloseHandle(h)
    try:
        os.kill(pid, 0)
        return True
    except OSError:
        return False


def watchdog(pid):
    while True:
        time.sleep(3)
        if not parent_alive(pid):
            os._exit(0)


def selftest():
    """Used by setup-memory.cmd: checks the packages import and the local embedder answers (no Claude call, no cost)."""
    cfg = build_config()
    from mem0.embeddings.ollama import OllamaEmbedding
    from mem0.configs.embeddings.base import BaseEmbedderConfig
    emb = OllamaEmbedding(BaseEmbedderConfig(**cfg["embedder"]["config"]))
    v = emb.embed("Milo says hi", "add")
    assert len(v) == 768, f"expected 768-d embeddings, got {len(v)}"
    print("memory self-test OK: mem0 imports, Ollama embeddings work (768-d)")


if __name__ == "__main__":
    if "--selftest" in sys.argv:
        selftest()
        sys.exit(0)
    if not TOKEN:
        sys.exit("MILO_MEMORY_TOKEN not set: Milo starts this service, you don't need to run it yourself.")
    threading.Thread(target=watchdog, args=(int(os.environ.get("MILO_PARENT_PID", "0")),), daemon=True).start()
    ThreadingHTTPServer((HOST, PORT), Handler).serve_forever()
