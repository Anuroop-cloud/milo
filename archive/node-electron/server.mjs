#!/usr/bin/env node
// milo-server — lets the mascot watch Claude Code work, live.
//
//   Claude Code ──(HTTP hook POST /hook)──▶ this server ──(SSE /events)──▶ live.html (the mascot)
//
// Zero dependencies (Node 18+). Binds to 127.0.0.1 only.
// Privacy: prompts and tool inputs arrive in hook payloads; this server reads only
// hook_event_name, tool_name and agent_id, and never logs or forwards anything else.

import http from 'node:http';
import { readFile } from 'node:fs/promises';
import { fileURLToPath } from 'node:url';
import path from 'node:path';

const PORT = Number(process.env.MILO_PORT || 4317);
const HOST = '127.0.0.1';
const SLEEP_AFTER_MS = Number(process.env.MILO_SLEEP_MS || 5 * 60_000);
const MAX_BODY = 1_000_000;
const DIR = path.dirname(fileURLToPath(import.meta.url));

// Hook event → mascot state. Anything unknown is ignored rather than guessed at.
export function mapEvent(p) {
  const ev = p?.hook_event_name;
  const tool = typeof p?.tool_name === 'string' ? p.tool_name.slice(0, 60) : undefined;
  const inSubagent = Boolean(p?.agent_id);
  switch (ev) {
    case 'SessionStart':       return { state: 'idle', label: 'session started' };
    case 'UserPromptSubmit':   return { state: 'thinking', label: 'thinking' };
    case 'PreToolUse':         return { state: 'working', label: tool || 'working' };
    case 'PostToolUse':        return { state: 'working', label: tool || 'working' };
    case 'PostToolUseFailure': return { state: 'error', label: `${tool || 'tool'} failed` };
    case 'SubagentStart':      return { state: 'working', label: 'subagent' };
    case 'PreCompact':         return { state: 'thinking', label: 'compacting' };
    case 'PermissionRequest':
    case 'Notification':       return { state: 'attention', label: 'needs you' };
    case 'Stop':               return inSubagent ? null : { state: 'done', label: 'done' }; // a subagent finishing ≠ turn finished
    case 'StopFailure':        return { state: 'error', label: 'API error' };
    case 'SessionEnd':         return { state: 'sleep', label: 'session ended' };
    default:                   return null;
  }
}

let log = (...a) => console.log(...a);
export function setLogger(fn) { log = fn; }

let current = { state: 'idle', label: 'waiting for Claude Code', at: Date.now() };
const clients = new Set();
let sleepTimer;

function broadcast(msg) {
  current = { ...msg, at: Date.now() };
  const frame = `event: state\ndata: ${JSON.stringify(current)}\n\n`;
  for (const res of clients) res.write(frame);
  clearTimeout(sleepTimer);
  if (msg.state !== 'sleep') sleepTimer = setTimeout(() => broadcast({ state: 'sleep', label: 'zzz' }), SLEEP_AFTER_MS);
}

// DNS-rebinding guard: a malicious web page could resolve its own domain to 127.0.0.1
// and talk to us. Only accept requests addressed to localhost by name or IP.
const ALLOWED_HOSTS = new Set([`127.0.0.1:${PORT}`, `localhost:${PORT}`]);

const STATIC = {
  '/': ['live.html', 'text/html; charset=utf-8'],
  '/mascot.js': ['mascot.js', 'text/javascript; charset=utf-8'],
};

const server = http.createServer(async (req, res) => {
  if (!ALLOWED_HOSTS.has(req.headers.host)) { res.writeHead(403).end(); return; }
  const url = new URL(req.url, `http://${req.headers.host}`);

  if (req.method === 'POST' && url.pathname === '/hook') {
    let size = 0; const chunks = [];
    req.on('data', (c) => { size += c.length; if (size > MAX_BODY) { res.writeHead(413).end(); req.destroy(); } else chunks.push(c); });
    req.on('end', () => {
      if (res.writableEnded) return;
      let payload;
      try { payload = JSON.parse(Buffer.concat(chunks).toString('utf8')); } catch { res.writeHead(400).end(); return; }
      const msg = mapEvent(payload);
      if (msg) { broadcast(msg); log(new Date().toLocaleTimeString(), payload.hook_event_name, '→', msg.state, msg.label); }
      // 2xx with an EMPTY body = "success, no output" to Claude Code. Never return text here:
      // a plain-text body is treated as a hook error, and JSON would be parsed as hook output.
      res.writeHead(204).end();
    });
    return;
  }

  if (req.method === 'GET' && url.pathname === '/events') {
    res.writeHead(200, { 'Content-Type': 'text/event-stream', 'Cache-Control': 'no-cache', Connection: 'keep-alive' });
    res.write(`retry: 1500\nevent: state\ndata: ${JSON.stringify(current)}\n\n`);
    clients.add(res);
    const ping = setInterval(() => res.write(': ping\n\n'), 15_000);
    req.on('close', () => { clearInterval(ping); clients.delete(res); });
    return;
  }

  if (req.method === 'GET' && url.pathname === '/health') {
    res.writeHead(200, { 'Content-Type': 'application/json' }).end(JSON.stringify({ ok: true, clients: clients.size, current }));
    return;
  }

  const file = STATIC[url.pathname];
  if (req.method === 'GET' && file) {
    try {
      const body = await readFile(path.join(DIR, file[0]));
      res.writeHead(200, { 'Content-Type': file[1], 'Cache-Control': 'no-store' }).end(body);
    } catch { res.writeHead(500).end(); }
    return;
  }
  res.writeHead(404).end();
});

/** Start the bridge in-process. Resolves true if we're listening, false if another Milo already is. */
export function start(port = PORT) {
  return new Promise((resolve, reject) => {
    server.once('error', (e) => (e.code === 'EADDRINUSE' ? resolve(false) : reject(e)));
    server.listen(port, HOST, () => resolve(true));
  });
}

// Only start listening when run directly (lets tests and the terminal/desktop apps import it).
if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  start().then((ok) => console.log(ok
    ? `milo is awake → open http://${HOST}:${PORT}  (hooks POST to /hook)`
    : `port ${PORT} is busy: another Milo bridge is probably already running`));
}
export { server, PORT };
