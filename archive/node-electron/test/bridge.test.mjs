// Run: node --test test/
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { spawn, execFileSync } from 'node:child_process';
import http from 'node:http';
import { mapEvent } from '../server.mjs';

const PORT = 4399;
const BASE = `http://127.0.0.1:${PORT}`;

test('mapEvent: lifecycle events map to the right states', () => {
  assert.equal(mapEvent({ hook_event_name: 'UserPromptSubmit', prompt: 'secret' }).state, 'thinking');
  assert.deepEqual(mapEvent({ hook_event_name: 'PreToolUse', tool_name: 'Bash' }), { state: 'working', label: 'Bash' });
  assert.equal(mapEvent({ hook_event_name: 'PostToolUseFailure', tool_name: 'Bash' }).state, 'error');
  assert.equal(mapEvent({ hook_event_name: 'Notification' }).state, 'attention');
  assert.equal(mapEvent({ hook_event_name: 'Stop' }).state, 'done');
  assert.equal(mapEvent({ hook_event_name: 'Stop', agent_id: 'sub-1' }), null, 'subagent Stop must not mark the turn done');
  assert.equal(mapEvent({ hook_event_name: 'SessionEnd' }).state, 'sleep');
  assert.equal(mapEvent({ hook_event_name: 'SomethingNew' }), null);
  assert.equal(mapEvent(null), null);
});

test('mapEvent: never leaks prompt or tool input into the label', () => {
  const m = mapEvent({ hook_event_name: 'PreToolUse', tool_name: 'Bash', tool_input: { command: 'cat .env' } });
  assert.ok(!JSON.stringify(m).includes('.env'));
});

test('end to end: hook POST → SSE state frames', async (t) => {
  const srv = spawn(process.execPath, ['server.mjs'], { env: { ...process.env, MILO_PORT: String(PORT) }, stdio: 'pipe' });
  t.after(() => srv.kill());
  await new Promise((r) => srv.stdout.once('data', r));

  // subscribe like the browser does
  const frames = [];
  const sse = await new Promise((resolve) => {
    const req = http.get(`${BASE}/events`, (res) => { res.setEncoding('utf8'); res.on('data', (c) => frames.push(c)); resolve(req); });
  });
  t.after(() => sse.destroy());

  const post = (body, host) => fetch(`${BASE}/hook`, { method: 'POST', body: typeof body === 'string' ? body : JSON.stringify(body), headers: host ? { Host: host } : {} });
  for (const ev of [
    { hook_event_name: 'UserPromptSubmit', prompt: 'run the tests' },
    { hook_event_name: 'PreToolUse', tool_name: 'Bash', tool_input: { command: 'npm test' } },
    { hook_event_name: 'PostToolUseFailure', tool_name: 'Bash' },
    { hook_event_name: 'Stop' },
  ]) {
    const r = await post(ev);
    assert.equal(r.status, 204);
    assert.equal(await r.text(), '', 'hook response body must be empty for Claude Code');
  }
  assert.equal((await post('not json')).status, 400);

  // fallback command hook pipes stdin through to the same endpoint
  execFileSync(process.execPath, ['hook.mjs'], { input: JSON.stringify({ hook_event_name: 'Notification' }), env: { ...process.env, MILO_PORT: String(PORT) } });

  await new Promise((r) => setTimeout(r, 150));
  const states = frames.join('').split('\n').filter((l) => l.startsWith('data: ')).map((l) => JSON.parse(l.slice(6)).state);
  assert.deepEqual(states, ['idle', 'thinking', 'working', 'error', 'done', 'attention']);
  assert.ok(!frames.join('').includes('npm test'), 'tool input must not reach the browser');
});

test('DNS-rebinding guard rejects foreign Host headers', async (t) => {
  const srv = spawn(process.execPath, ['server.mjs'], { env: { ...process.env, MILO_PORT: String(PORT + 1) }, stdio: 'pipe' });
  t.after(() => srv.kill());
  await new Promise((r) => srv.stdout.once('data', r));
  const status = await new Promise((resolve) => {
    http.get({ host: '127.0.0.1', port: PORT + 1, path: '/health', headers: { Host: 'evil.example:4400' } }, (res) => resolve(res.statusCode));
  });
  assert.equal(status, 403);
});
