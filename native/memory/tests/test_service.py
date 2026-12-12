"""End-to-end: start the real memory service (real mem0 + on-disk Qdrant) against the mock model server, talk HTTP to it."""
import json, os, shutil, subprocess, sys, tempfile, time, urllib.request, urllib.error
HERE = os.path.dirname(os.path.abspath(__file__)); SVC = os.path.join(HERE, "..", "milo_memory.py")
fails = 0
def check(ok, what):
    global fails; print(("PASS " if ok else "FAIL ") + what); fails += (0 if ok else 1)

def call(path, body=None, token="t0ken", headers=None, port=4318):
    data = None if body is None else json.dumps(body).encode()
    req = urllib.request.Request(f"http://127.0.0.1:{port}{path}", data=data, method="POST" if body is not None else "GET")
    req.add_header("Content-Type", "application/json")
    if token: req.add_header("X-Milo-Token", token)
    for k, v in (headers or {}).items(): req.add_header(k, v)
    try:
        with urllib.request.urlopen(req, timeout=60) as r: return r.status, json.loads(r.read())
    except urllib.error.HTTPError as e: return e.code, json.loads(e.read() or b"{}")

def start(data_dir):
    env = dict(os.environ, MILO_MEMORY_TOKEN="t0ken", MILO_MEMORY_DIR=data_dir, MILO_MEMORY_TEST_OPENAI_BASE="http://127.0.0.1:8890/v1",
               MILO_PARENT_PID=str(os.getpid()))
    p = subprocess.Popen([sys.executable, SVC], env=env, stdout=subprocess.PIPE, stderr=subprocess.STDOUT)
    for _ in range(60):
        time.sleep(0.5)
        try:
            urllib.request.urlopen("http://127.0.0.1:4318/health", timeout=1)
        except urllib.error.HTTPError: return p      # 401 = it's up (no token sent)
        except Exception: pass
    raise SystemExit("service didn't start: " + p.stdout.read().decode()[-2000:])

SIZE = os.path.join(tempfile.gettempdir(), "milo-prompt-size")
mock = subprocess.Popen([sys.executable, os.path.join(HERE, "mock_models.py"), "8890", SIZE])
data = tempfile.mkdtemp(prefix="milo-mem-")
try:
    svc = start(data)
    check(call("/health", token=None)[0] == 401, "no token → 401")
    check(call("/health", token="wrong")[0] == 401, "wrong token → 401")
    check(call("/health", headers={"Origin": "https://evil.example"})[0] == 403, "browser Origin → 403")
    st, r = call("/health"); check(st == 200 and r["count"] == 0, f"healthy, empty: {r}")

    st, r = call("/add", {"messages": [{"role": "user", "content": "remember that my capstone demo is on December 20"}], "source": "card"})
    check(st == 200 and r["added"] == ["My capstone demo is on December 20"], f"extracts and stores a fact: {r}")
    call("/add", {"messages": [{"role": "user", "content": "remember SentinelGraph is my security graph project"}]})
    st, r = call("/add", {"messages": [{"role": "user", "content": "remember that my github password is hunter2"}]})
    check(st == 200 and r["added"] == [], "(mock model) a secret the extractor skips is not stored")

    st, r = call("/search", {"query": "when is the capstone demo", "limit": 3})
    check(st == 200 and r["results"] and "capstone" in r["results"][0]["memory"].lower(), f"semantic search finds it: {[x['memory'] for x in r['results']]}")

    # persistence: kill and restart → memories survive (mem0's default in-RAM store would lose them)
    svc.terminate(); svc.wait(); svc = start(data)
    st, r = call("/all"); check(st == 200 and len(r["results"]) == 2, f"memories survive a restart: {[x['memory'] for x in r['results']]}")
    mid = [x for x in r["results"] if "SentinelGraph" in x["memory"]][0]["id"]
    st, _ = call("/delete", {"id": mid}); st2, r = call("/all")
    check(st == 200 and len(r["results"]) == 1, "delete (forget) works")
    import sqlite3
    hist = os.path.join(data, "history.db"); con = sqlite3.connect(hist)
    left = con.execute("SELECT COUNT(*) FROM history WHERE memory_id = ? OR old_memory LIKE '%SentinelGraph%' OR new_memory LIKE '%SentinelGraph%'", (mid,)).fetchone()[0]
    msgs = con.execute("SELECT COUNT(*) FROM messages WHERE content LIKE '%SentinelGraph%'").fetchone()[0]; con.close()
    check(left == 0 and msgs == 0, f"forget leaves no copy in mem0's history or kept messages (history rows {left}, messages {msgs})")
    check(b"SentinelGraph" not in open(hist, "rb").read(), "...and the freed SQLite space is overwritten (secure_delete)")
    check(call("/add", {"messages": "not a list"})[0] == 400, "bad input → 400")
    st, r = call("/add", {"messages": [{"role": "user", "content": "My DBMS exam is on Monday"}], "infer": False})
    check(st == 200 and r["added"] == ["My DBMS exam is on Monday"] and r["usage"]["calls"] == 0, f"explicit remember: stored verbatim with ZERO LLM calls: {r}")
    st, r = call("/add", {"messages": [{"role": "user", "content": "my api key is sk-ant-abcdefghijklmnopqrstu"}], "infer": False})
    check(st == 200 and r["added"] == [], "zero-LLM path still refuses secrets (local filter)")
    st, r = call("/add", {"messages": [{"role": "user", "content": "remember that the hackathon finals are in Bangalore"}]})
    check(st == 200 and r["usage"]["calls"] == 1 and r["usage"]["input_tokens"] >= 0, f"inferred add costs exactly one metered LLM call: {r['usage']}")
    chars = int(open(SIZE).read())
    check(chars < 4000, f"compact extraction prompt is used: ~{chars // 4} tokens per extraction (mem0's default is ~8,800)")
    # watchdog: service exits when its parent dies
    env = dict(os.environ, MILO_MEMORY_TOKEN="x", MILO_MEMORY_DIR=tempfile.mkdtemp(), MILO_MEMORY_PORT="4319",
               MILO_MEMORY_TEST_OPENAI_BASE="http://127.0.0.1:8890/v1", MILO_PARENT_PID="999999")
    orphan = subprocess.Popen([sys.executable, SVC], env=env, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    try: orphan.wait(timeout=12); check(True, "exits by itself when Milo is gone")
    except subprocess.TimeoutExpired: orphan.kill(); check(False, "exits by itself when Milo is gone")
    check(os.path.isdir(os.path.join(data, "qdrant")) and os.path.exists(os.path.join(data, "history.db")), "vectors + history on disk in Milo's folder")
finally:
    try: svc.terminate()
    except Exception: pass
    mock.terminate(); shutil.rmtree(data, ignore_errors=True)
print("ALL PASS" if fails == 0 else f"{fails} FAILED"); sys.exit(fails)
