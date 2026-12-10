#!/usr/bin/env node
// Fallback for Claude Code versions without HTTP hooks: a command hook that forwards
// the event JSON from stdin to milo-server. Register it with "async": true so it never
// slows Claude down.
//
// It must print NOTHING to stdout: for UserPromptSubmit and SessionStart, Claude Code adds
// plain-text stdout to Claude's context. It always exits 0 so it can never block a tool call.
const PORT = process.env.MILO_PORT || 4317;
let body = '';
process.stdin.setEncoding('utf8');
process.stdin.on('data', (c) => { body += c; });
process.stdin.on('end', async () => {
  try {
    await fetch(`http://127.0.0.1:${PORT}/hook`, {
      method: 'POST', headers: { 'Content-Type': 'application/json' }, body,
      signal: AbortSignal.timeout(800),
    });
  } catch { /* server not running → mascot just doesn't react */ }
  process.exit(0);
});
