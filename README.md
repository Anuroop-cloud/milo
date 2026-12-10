# Milo

A small robot mascot made entirely from code: SVG and JavaScript, with no images and no dependencies. Milo has 16 faces, 6 outfits and spring-physics motion, and reacts live to what Claude Code is doing. He runs in three places:

| Where | Run | What you get |
|---|---|---|
| **Terminal** | `node milo-term.mjs` | Milo drawn in colour with half-block characters, in a split pane next to Claude Code |
| **Desktop** | `cd desktop && npm install && npm start` | Transparent, always-on-top pet in the corner of your screen, with a tray menu |
| **Browser** | `node server.mjs` → http://127.0.0.1:4317 | The same live Milo in a tab |

On launch he wakes up and says hi. The desktop pet says hi again when you unlock or wake the laptop.

## Requirements (Windows)
- Node 18+ (`node -v`)
- Terminal version: **Windows Terminal** or the VS Code terminal. The old `cmd.exe` console window has no 24-bit colour.
- Desktop version: the first `npm install` downloads Electron (~100 MB).

## 1. Terminal

```
node milo-term.mjs --name Anuroop
```
In Windows Terminal press **Alt+Shift+D** to split the pane: run `claude` in one side and Milo in the other.
Keys: `h`/space hop · `d` dance · `s` sleep · `l` love · `q` quit. Use `--light` on a light terminal theme.

## 2. Desktop pet

```
cd desktop
npm install
npm start
```
- Drag Milo anywhere; he remembers his position. Click him to make him hop.
- Right-click the tray icon (near the clock) for: Say hi, Dance, Sleep, Outfit, Always on top, **Start when Windows starts**, Quit.
- Your name and defaults are in `desktop/config.json`.

## 3. Connect Claude Code (all three versions)

The terminal and desktop apps both start the bridge themselves. If one is already running, the other joins it. To connect Claude Code:

1. Merge the `"hooks"` object from `claude-hooks.json` into `%USERPROFILE%\.claude\settings.json`. If you already have hooks for an event, append to that event's array instead of replacing it.
2. Run `/hooks` inside Claude Code to confirm they're registered.

| Claude Code event | Milo |
|---|---|
| UserPromptSubmit, PreCompact | thinking (••• bubble) |
| PreToolUse / PostToolUse / SubagentStart | working (bouncing dots, label = tool name) |
| PostToolUseFailure, StopFailure | error (red X + shake) |
| Notification, PermissionRequest | attention (wide eyes + nod) |
| Stop (main agent only) | done (green checks + hop) |
| SessionEnd, or 5 min with no events | sleep |

If your Claude Code is too old for `"type": "http"` hooks, use `{"type": "command", "command": "node C:/path/to/milo/hook.mjs", "async": true}` instead.

## Use the engine in your own page

```html
<div id="milo"></div>
<script src="mascot.js"></script>
<script>
  const milo = Mascot.create(document.getElementById('milo'), { size: 240 });
  milo.face('love');          // Mascot.faces    → 16 names
  milo.outfit('headphones');  // Mascot.outfits  → party, gradcap, headphones, crown, beanie, chef
  milo.play('hop');           // hop, spin, squish, nod, dance, sleep
  milo.state('thinking');     // idle, thinking, working, done, error, attention, sleep
  milo.say('hello');  milo.greet('hi!');  milo.shape(7);
</script>
```

## Files

| File | What it is |
|---|---|
| `mascot.js` | The SVG engine, used by the browser and desktop versions |
| `milo-term.mjs` | Terminal renderer: same geometry, drawn with half-block characters |
| `server.mjs` | Bridge: hook POST `/hook` → SSE `/events` |
| `live.html` | Live page that the bridge serves (`?desktop=1` is the transparent pet mode) |
| `desktop/` | Electron desktop pet (`main.js`, `preload.js`, `config.json`, `icon.png`) |
| `claude-hooks.json` | Hook config to merge into your Claude Code settings |
| `hook.mjs` | Fallback command hook for older Claude Code |
| `src/showcase.html` → `dist/index.html` | Showcase page (`python build.py` inlines the engine) |
| `test/bridge.test.mjs` | `npm test` |

## Safety notes
- If the bridge isn't running, Claude Code carries on as normal: an unreachable HTTP hook is a non-blocking error.
- `/hook` replies `204` with an empty body. A text body counts as a hook error, and a JSON body is read as hook output, which can block or steer Claude.
- `hook.mjs` must never print to stdout: for `UserPromptSubmit`/`SessionStart`, Claude Code adds stdout to Claude's context.
- Hook payloads contain your prompts and tool inputs. The bridge reads only `hook_event_name`, `tool_name` and `agent_id`, binds to 127.0.0.1, and rejects foreign `Host` headers (DNS-rebinding guard).
- The desktop window can't navigate away or open new windows. Its preload exposes only "move window" and "receive tray command".
- There's one global state: two Claude Code sessions at once will interleave.
