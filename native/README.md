# Milo (native)

A small robot who lives in the corner of your screen. He's a real Windows program (`Milo.exe`, ~100 KB), not a web page. No Node, no npm, no server window.

- **On your desktop:** he sits in the bottom-right corner, blinks, breathes, watches your mouse and has little habits.
- **In any terminal you focus** (Windows Terminal, cmd, PowerShell, Git Bash, …): he glides into that window's bottom-right corner and follows it. Clicks pass straight through him, and he fades when your mouse comes near so he never hides text.
- **When you switch away:** he walks back to his desktop corner. Fullscreen apps hide him.
- **Always alive:** he starts with Windows, falls asleep when you're away, and wakes up to greet you (also when you unlock or wake the laptop).
- **Claude Code:** thinking (•••), working (dots), done (✓, which waits for you if you weren't looking), needs you (a "!" and a gentle hop until you look).

## Ctrl+M: what's up
Press **Ctrl+M** anywhere: Milo wakes up and opens a card with what needs you. It covers unpushed commits, work on hold (uncommitted and untouched for 2+ days), work in progress, Claude Code's state, and what's playing. Type in the box to ask Milo something.
- `remember that my demo is on the 20th` stores it.
- `forget the demo` removes it.
- `what do you remember?` lists what he knows.

Ctrl+M also means "indent" in Word and a focus toggle in VS Code, and Milo takes it over everywhere. To change it, edit `"Hotkey"` in `%APPDATA%\Milo\settings.json` (for example `"Ctrl+Alt+M"`), then restart Milo.

## Architecture
```
 Milo.exe (C#, always running, ~0% CPU idle)                     milo_memory.py (Python, started by Milo)
 ├─ body: layered window, springs, behaviours                    └─ mem0 2.2.1
 ├─ senses (local, free, no AI):                                    ├─ extraction: Claude Haiku 5.5 (compact prompt)
 │   ├─ work radar: read-only `git status` of your repos            ├─ embeddings: Ollama nomic-embed-text (local, free)
 │   ├─ foreground window: terminal corner, editor → repo           └─ storage: Qdrant + SQLite in %APPDATA%\Milo\memory
 │   ├─ Claude Code hooks → 127.0.0.1:4317
 │   └─ music: audio peak meter + Spotify title                  Claude API (Haiku 5.5): only on Ctrl+M / your questions
 └─ brain: Brain.cs → Claude API  ◀── facts are metadata only (repo names, counts, times), never file contents
```

## Cost design (measured, Haiku 5.5 at $0.10 / $0.50 per million tokens)
Rule 1: **nothing automatic calls the API.** Hooks, the radar, app focus and music are all local and free. Only Ctrl+M and your questions can spend tokens.

| Action | Tokens | Cost |
|---|---|---|
| Ctrl+M, nothing needs you | 0 (deterministic) | $0 |
| Ctrl+M, same situation within 30 min | 0 (cached on a stable key) | $0 |
| Ctrl+M briefing | ~400 in / ≤100 out | ~$0.0001 |
| Ask a question | ~500 in / ≤180 out | ~$0.00014 |
| "remember …" | 0 (stored verbatim, embedded locally) | $0 |
| Learning from a card session | ≤1 call, ~600 in, only if you stated something durable | ~$0.0001 |

How it gets there:
- mem0's own extraction prompt is ~8,400 tokens per call. Milo swaps in a ~270-token prompt that produces the same output schema (−95%).
- Facts go to Claude as terse lines, not JSON (−68%).
- Output limits are tight (output tokens cost 5× input).
- Learning is batched to one call per card session, and only your own messages go in.
- There are no automatic retries.
- A **hard daily budget** (`DailyTokenBudget`, default 200,000 tokens) stops all calls until tomorrow. The menu shows today's real usage, taken from the API's own counts.

Even a heavy day (30 questions, 10 briefings) comes to roughly half a cent.

## Memory setup (once)
1. Install [Ollama](https://ollama.com) if you haven't already.
2. Double-click `setup-memory.cmd`. It creates a private Python environment, installs the pinned packages, and pulls `nomic-embed-text` (~270 MB).
3. Right-click Milo → **Claude API key…** and paste your key. Memory starts automatically.

To go back to mem0's original prompt, set the environment variable `MILO_FULL_MEM0_PROMPT=1`. Tests live in `memory\tests` and run with no API key, against a mock model.

## Install / update
Double-click **`install.cmd`**. It compiles `src\*.cs` with the C# compiler built into Windows, installs Milo to `%LOCALAPPDATA%\Programs\Milo\`, and starts him. This folder is in OneDrive, and an always-running app shouldn't live in a synced folder: OneDrive locks files while uploading them and can turn them into cloud-only placeholders. After editing the source, run `install.cmd` again.

## Use
Right-click him (or his tray icon near the clock) for:
Outfit · Size · In terminals (corner / top edge / stay on desktop) · Your name · **Connect Claude Code** · Start with Windows · Quit.

**Connect Claude Code** adds Milo's hooks to `%USERPROFILE%\.claude\settings.json`. It keeps all your existing settings and hooks, writes a backup to `settings.json.milo-backup`, and clicking it again removes only Milo's entries.

Running Milo again while he's already running just makes him say hi. If a build fails, the compiler's message is in `build.log`.

| File | What it does |
|---|---|
| `src\Renderer.cs` | Draws Milo (superellipse body n=3.2, visor, 16 faces, 6 outfits, bubbles) with GDI+ |
| `src\Pet.cs` | The window, spring physics, behaviour, terminal following, menu |
| `src\Bridge.cs` | Loopback-only HTTP listener on 127.0.0.1:4317 for Claude Code hooks |
| `src\ClaudeSetup.cs` | Safe merge/unmerge of the hooks into Claude Code's settings |
| `src\Native.cs` | Win32: per-pixel-alpha window, foreground window, idle time, DPI |
| `src\Settings.cs` | `%APPDATA%\Milo\settings.json` (first run reads `defaults.json`) |
| `src\Radar.cs` | Finds git repos; safe read-only status (no locks, fsmonitor disabled, OneDrive placeholders skipped) |
| `src\Brain.cs` | Claude API (DPAPI-encrypted key, budget check, usage metering) |
| `src\Memory.cs` | Starts and talks to the mem0 service (per-launch token, key passed only via its environment) |
| `src\Usage.cs` | Daily token ledger + hard budget |
| `src\Card.cs` | The Ctrl+M card and the API-key dialog |
| `src\Music.cs` | Core Audio peak meter + Spotify now-playing |
| `memory\milo_memory.py` | mem0 service: compact prompt, telemetry off, loopback + token, exits with Milo |

Settings and logs live in `%APPDATA%\Milo\`. To uninstall: Quit, untick "Start with Windows" first (or delete the `Milo` value under `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`), untick "Connect Claude Code", then delete `%LOCALAPPDATA%\Programs\Milo` and `%APPDATA%\Milo`.

## Privacy and safety
- Hook payloads contain your prompts and tool inputs. Milo reads only `hook_event_name`, `tool_name` and `agent_id`.
- He listens on 127.0.0.1 only. He rejects requests with a foreign `Host` header (DNS rebinding) and cross-site posts from web pages (an `Origin` header without JSON), so no website you visit can puppet him.
- He replies `204` with an empty body, so he can never block or steer Claude.
- If Milo isn't running, Claude Code carries on normally: an unreachable HTTP hook is a non-blocking error.
