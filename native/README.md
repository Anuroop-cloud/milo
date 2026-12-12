# Milo (native)

A small robot who lives in the corner of your screen. He's a real Windows program (`Milo.exe`, ~100 KB), not a web page. No Node, no npm, no server window. (The old Node/Electron version is retired and archived in `archive\node-electron\`.)

- **On your desktop:** he sits in the bottom-right corner, blinks, breathes, watches your mouse and has little habits.
- **In any terminal you focus** (Windows Terminal, cmd, PowerShell, Git Bash, …): he glides into that window's bottom-right corner and follows it. Clicks pass straight through him, and he fades when your mouse comes near so he never hides text.
- **When you switch away:** he walks back to his desktop corner. Fullscreen apps hide him.
- **Always alive:** he starts with Windows, falls asleep when you're away, and wakes up to greet you (also when you unlock or wake the laptop).
- **Claude Code:** thinking (•••), working (dots), done (✓, which waits for you if you weren't looking), needs you (a "!" and a gentle hop until you look).

## Ctrl+M: what's up
Press **Ctrl+M** anywhere: Milo wakes up and opens a card with what needs you. It covers unpushed commits, work on hold (uncommitted and untouched for 2+ days), work in progress, Claude Code's state, and what's playing. Type in the box to ask Milo something.
- `remember that my demo is on the 20th` stores it.
- `forget the demo` removes it: the one memory containing those words, or a close match by meaning. If several fit, or nothing is close, nothing is deleted.
- `what do you remember?` lists what he knows.

Ctrl+M also means "indent" in Word and a focus toggle in VS Code, and Milo takes it over everywhere. To change it, edit `"Hotkey"` in `%APPDATA%\Milo\settings.json` (for example `"Ctrl+Alt+M"`), then restart Milo.

## Voice: hold to talk
- **Hold Ctrl+M** (instead of tapping it) and talk; let go to send. Or open the bar and **hold Space** while it's empty.
- Milo transcribes what you said, answers in 1-2 sentences, and reads the answer aloud. Typed questions still get typed answers.
- Right-click → **Voice** turns it off; **Milo's voice** picks Windows (free, offline) or Silent.
- `Milo.exe --voice-test` checks the Windows voice, mic, transcription and the brain, and writes `%APPDATA%\Milo\voice-test.txt`.

Settings: `SttModel` (`gpt-4o-mini-transcribe` default, or `gpt-transcribe`, `whisper-1`), `TtsProvider` (`windows` default | `off`), `DailyDollarBudget` (default `0.05`).
The OpenAI key's project must be allowed to use the transcription models (platform.openai.com → Settings → Project → Limits).

| Voice step | Cost | Why it stays small |
|---|---|---|
| Holding the key | $0 | Nothing listens until you hold it: no wake word, no always-on mic, no streaming |
| Silence / a click / a breath | $0 | Trimmed locally; a clip with < 0.25 s of speech is never uploaded |
| A 4 s question | ~$0.0002 | Only trimmed speech is sent, 16 kHz mono, max 30 s |
| The answer (text) | ~$0.0001 | Spoken mode asks for ≤ 2 sentences, ≤ 110 output tokens |
| Reading it aloud (Windows voice) | $0 | Built into Windows, offline; capped at 400 characters, repeated phrases come from a disk cache |

Only the transcript goes to the brain, exactly like a typed question; audio never enters the chat context.
Every voice call is metered in dollars and counts against the same daily budget: chat tokens trip `DailyTokenBudget`, and chat + voice dollars trip `DailyDollarBudget`, whichever comes first. Over budget, Milo stops listening (hard stop, no cloud calls) and can still speak, since the Windows voice is free.
Note: Milo no longer uses OpenAI's `/v1/audio/speech` voice, which OpenAI shuts down on 2027-01-06; an older settings.json with `"TtsProvider": "openai"` is switched to `windows` on load. OpenAI also retires `gpt-4o-mini-transcribe` on 2027-02-26 (replacement: `gpt-transcribe`, $0.0045/min). ElevenLabs can be added as another `ITextToSpeech` in `Voice.cs`.

## Architecture
```
 Milo.exe (C#, always running, ~0% CPU idle)                     milo_memory.py (Python, started by Milo)
 ├─ body: layered window, springs, behaviours                    └─ mem0 2.2.1
 ├─ senses (local, free, no AI):                                    ├─ extraction: same LLM as the brain (compact prompt)
 │   ├─ work radar: read-only `git status` of your repos            ├─ embeddings: Ollama nomic-embed-text (local, free)
 │   ├─ foreground window: terminal corner, editor → repo           └─ storage: Qdrant + SQLite in %APPDATA%\Milo\memory
 │   ├─ Claude Code hooks → 127.0.0.1:4317
 │   └─ music: audio peak meter + Spotify title                  LLM API (gpt-4o-mini now): only on Ctrl+M / your questions
 └─ brain: Brain.cs → Providers.cs (OpenAI | Claude)  ◀── facts are metadata only (repo names, counts, times), never file contents
```

## Choosing the model

`%APPDATA%\Milo\settings.json` → `"BrainProvider"` (`"openai"` default, or `"claude"`) and `"BrainModel"` (default `gpt-4o-mini` / `claude-haiku-5-5`). Restart Milo after changing them. Each provider keeps its own encrypted key file (`openai.key`, `claude.key`). Note: OpenAI shuts `gpt-4o-mini` down on 2027-01-14 and names `gpt-6-luna` as the replacement; switching is just the `BrainModel` setting (add its price to `Usage.cs` for the $ estimate).

## Cost design (measured with Haiku 5.5 at $0.10 / $0.50 per million tokens; gpt-4o-mini is $0.15 / $0.60)
Rule 1: **nothing automatic calls the API.** Hooks, the radar, app focus and music are all local and free. Only Ctrl+M and your questions can spend tokens.

| Action | Tokens | Cost |
|---|---|---|
| Ctrl+M, nothing needs you | 0 (deterministic) | $0 |
| Ctrl+M, same situation within 30 min | 0 (cached on a stable key) | $0 |
| Ctrl+M briefing | ~400 in / ≤100 out | ~$0.0001 |
| Ask a question | ~500 in / ≤180 out | ~$0.00014 |
| "remember …" | 0 (stored verbatim, embedded locally) | $0 |
| Memories on the meeting brief and `/shift` | 0 (local vector search) | $0 |
| Journal → memory digest (opt-in, ≤ once a day, at `/recap` or `/memory digest`) | ≤1 call, ~300 in + mem0's extraction | ~$0.0001 |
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
3. Right-click Milo → **OpenAI API key…** (or **Claude API key…** if `"BrainProvider": "claude"`) and paste your key. Memory starts automatically.

To go back to mem0's original prompt, set the environment variable `MILO_FULL_MEM0_PROMPT=1`. Tests live in `memory\tests` and run with no API key, against a mock model.

## Memory in the rest of Milo
`/memory` (in the Ctrl+M bar) shows whether memory is on, how many things Milo remembers, and if it isn't on, why and how to set it up.
- `/memory list` lists what he remembers (15 at a time). `/memory forget <words>` removes one, with the same rules as `forget …` in the bar. `/memory clear` asks first; `/memory clear yes` within 2 minutes deletes everything.
- Forgetting really forgets: besides the memory itself, the copy mem0 keeps in its history (`history.db`) and in its last raw messages are deleted too, and SQLite overwrites the freed space.
- **Meeting brief:** up to 2 memories about the meeting's title and attendees, under **Remembered**. **`/shift`:** one memory per project on the panel. Both are a local vector search (Ollama embeddings, no AI call, $0) with a 1.5 s timeout, built off the UI thread; if memory answers slowly, Milo stops asking for 2 minutes. Only memories scoring 0.3 or more are shown (the same bar as the chat). Memories never go into the meeting's **Summarize** call or `GET /sessions`.
- **Not set up?** Everything still works; the cards show one line such as "Memory not set up · run setup-memory.cmd · /memory", and no request is made.
- **Journal → memory** (`"MemoryFromJournal"`, default `false`; `/memory journal on` / `off`). When on, at most once a day (at `/recap` or with `/memory digest`), Milo sends mem0 a short digest of today's journal: project names with time, commits per repo, the number of coding-agent sessions, focus minutes, the number of meetings, and your own "remember …" notes from today. No window titles, app names, meeting titles or paths. mem0 makes one compact extraction call (the brain model, counted toward the daily token and dollar caps; skipped once the budget is used up). Nothing is sent while `/private` is on, nothing from a `/private` stretch, and since the journal is read at that moment, ranges you `/forget` are already gone (`/forget` also drops today's notes in its range). `/forget` can't reach into memory afterwards; it says so, and `/memory forget` removes what you don't want kept. The day of the last digest is kept in `"MemoryDigestDate"`.

## Install / update
Double-click **`install.cmd`**. It compiles `src\*.cs` with the C# compiler built into Windows, installs Milo to `%LOCALAPPDATA%\Programs\Milo\`, and starts him. This folder is in OneDrive, and an always-running app shouldn't live in a synced folder: OneDrive locks files while uploading them and can turn them into cloud-only placeholders. After editing the source, run `install.cmd` again.

## Use
Right-click him (or his tray icon near the clock) for:
Outfit · Size · In terminals (corner / top edge / stay on desktop) · Your name · **Connect Claude Code** · Start with Windows · Quit.

**Connect Claude Code** adds Milo's hooks to `%USERPROFILE%\.claude\settings.json`. It keeps all your existing settings and hooks, writes a backup to `settings.json.milo-backup`, and clicking it again removes only Milo's entries.

If something strips the hooks (the Claude desktop app sometimes rewrites that file), Milo puts back whichever ones are missing each time he starts, says so in a tray balloon, and logs it to `%APPDATA%\Milo\voice.log`. If nothing is missing, he doesn't write or back up anything. If the file can't be parsed, he leaves it alone. Disconnecting from the menu (or `Milo.exe --disconnect-claude`) turns this off by setting `"AutoConnectClaude": false` in `%APPDATA%\Milo\settings.json`. Connecting turns it back on.

Tests: `test.cmd` in the repo root (or `native\test.cmd`) builds `tests\*.cs` with `src\*.cs` into `%TEMP%\MiloTests.exe` and runs them. It doesn't touch the installed Milo, your journal, or your real Milo and Claude settings.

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
| `src\Brain.cs` | Provider-neutral LLM call: DPAPI-encrypted key per provider, budget check, usage metering |
| `src\Providers.cs` | `IChatProvider` + OpenAI (Chat Completions) and Claude (Messages) request/response shapes |
| `src\Memory.cs` | Starts and talks to the mem0 service (per-launch token, key passed only via its environment); `IMemoryStore` |
| `src\MemoryLink.cs` | Memory in the other features: local recall for the meeting brief and `/shift`, the journal digest (opt-in, once a day), `/memory` |
| `src\Usage.cs` | Daily token ledger + hard budget |
| `src\Voice.cs` | Push-to-talk mic (winmm), silence trimming, `ISpeechToText` (OpenAI) / `ITextToSpeech` (Windows) providers, phrase cache, speaker |
| `src\VoiceSelfTest.cs` | `Milo.exe --voice-test` |
| `src\Card.cs` | The Ctrl+M card and the API-key dialog |
| `src\Music.cs` | Core Audio peak meter + Spotify now-playing |
| `src\Sqlite.cs` | Minimal P/Invoke wrapper over Windows' own `winsqlite3.dll` (parameterised queries only) |
| `src\Journal.cs` | The local work journal: storage, sampling decisions, git change detection, `Journal.ForAI` |
| `src\JournalService.cs` | 15 s background sampler + single writer thread + daily retention purge |
| `src\Commands.cs` | `/private`, `/forget`, `/resume`, `/focus`, `/recap`, `/shift`, `/meeting`, `/memory`, `/pocket`, `/cowork`, `/skin`, `/packs`, `/canvas`, `/search`, `/help` in the Ctrl+M bar (handled locally, never sent to the AI) |
| `src\Resume.cs` | "Where was I?": builds the card from the journal + radar (`ResumeBuilder`) and decides when to show it (`AwayTracker`) |
| `src\ResumeCard.cs` | The "Where was I?" card: a no-focus window above Milo with clickable rows |
| `src\Focus.cs` | `/focus` sessions: minute counting, the one-nudge distraction check, the growth meter |
| `src\Cli.cs`, `src\CliConsole.cs` | Terminal Milo (`--cli` / `--tui`): commands, bridge link to the running Milo, read-only local fallback, live view |
| `src\Shift.cs` | Agent shift: per-session tracker (start / approval / finish, expiry), two-line summaries, the `/shift` card, text and JSON |
| `src\Meeting.cs` | Meeting sidekick: the `.ics` reader (TZID, RRULE, EXDATE), the cached calendar files, when a brief fires, the brief itself |
| `src\Codex.cs` | Read-only Codex rollout parsing and the cached 30 s scan of `%CODEX_HOME%\sessions` |
| `src\Pocket.cs` | Pocket Milo: LAN-only read-only page for a phone (`/pocket`): address filter, one-time pairing codes, hashed phone tokens, bounded HTTP parser |
| `src\Cowork.cs` | Co-working pets (`/cowork`): UDP LAN beacons, SPAKE2 pairing codes, DPAPI friend secrets, encrypted + HMAC'd coarse status with replay checks |
| `src\Canvas.cs`, `src\CanvasCard.cs` | `/canvas`: markdown ↔ blocks (tables, comments) with round trips, safe links, local images, HTML export (pure); the black editable document window |
| `src\Search.cs` | `/search`: `search.db` (FTS5 or a LIKE fallback, plus Ollama embedding vectors), incremental sync that mirrors the journal, RRF hybrid ranking, `/forget` + `/private` handling, the `IWebSearchProvider` seam (none configured), results as a read-only canvas |
| `src\Packs.cs` | Skins and skill packs: strict manifest/PNG checks, safe zip reader, templates, `/packs` and `/skin` (format: `PACKS.md`) |
| `src\Recap.cs` | `/recap`: today's facts under a fixed token budget, one brain call, rule-based fallback |
| `src\MiloBar.cs` | The Ctrl+M text bar (typed and push-to-talk input) |
| `src\Robot.cs`, `src\RobotSim.cs` | Desk robot protocol v0 (`ROBOT-PROTOCOL.md`): strict NDJSON codec, line framer, host session (handshake, heartbeat, 3 s offline, commands); an in-process fake device. Not wired into Milo yet |
| `src\Program.cs` | Entry point: single instance, `--connect-claude` / `--disconnect-claude` / `--voice-test` |
| `tests\*.cs` | Tests, run by `test.cmd` |
| `memory\milo_memory.py` | mem0 service: compact prompt, telemetry off, loopback + token, exits with Milo |

Settings and logs live in `%APPDATA%\Milo\`. To uninstall: Quit, untick "Start with Windows" first (or delete the `Milo` value under `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`), untick "Connect Claude Code", then delete `%LOCALAPPDATA%\Programs\Milo`, `%LOCALAPPDATA%\Milo` (the journal) and `%APPDATA%\Milo`.

## Where was I?
When you come back, Milo shows a small card above his head so you can pick up where you left off.
- **When:** after more than 10 minutes away (screen locked, PC asleep, or no input for 2+ minutes that lasted over 10 minutes in total), and a **morning card** instead on the first return (or first start) of each day. Type `/resume` in the Ctrl+M bar to see it any time.
- **What:** the last three things you worked on (by project, or by app when there's no project; under a minute doesn't count), repos with uncommitted or unpushed work, and Claude Code sessions waiting for you (needed you or finished in the last 12 hours, with nothing after). The morning card shows the last task of your last working day and the open loops.
- **One click** on a row opens its folder in VS Code (if `code` is on your PATH) or Explorer. Esc, a click anywhere else, or 25 seconds closes it. It never takes the keyboard from the app you're typing in.
- **No AI, no network:** it's built on this PC from the journal and the radar in milliseconds (the build time is logged to `%LOCALAPPDATA%\Milo\journal.log`, counts only). It still works while `/private` is on, from what was already recorded, and records nothing itself. With the journal off it only lists your repos.

## Focus
`/focus` (25 min), `/focus 50`, `/focus 1h`, `/focus stop`. Also in the tray menu under **Focus**.
- Milo puts on his concentrating face and sits quietly beside you (no idle tricks). `/focus` while a session runs tells you how long is left.
- **One gentle nudge:** if a distracting app comes to the front, Milo shows a small bubble and nods (no sound). One nudge per distraction episode: switching back and forth doesn't repeat it; the episode ends only after 60 s back on something else, and there's never more than one nudge per 5 minutes.
- **What counts as distracting:** `"FocusDistractions"` (process names, exact, any case; default Discord, steam, steamwebhelper, EpicGamesLauncher, Spotify, Telegram, WhatsApp) and `"FocusDistractionTitles"` (whole words in the window title; default YouTube, Netflix, Reddit, Twitter, X.com, Twitch, Instagram). The title is checked live on this PC and never stored or sent.
- **Minutes:** time with no input for 2+ minutes (or a locked screen) doesn't count. Stopping early keeps what you did. Each session is saved in the journal (`focus_sessions`: start, end, planned and focused minutes, nudge count; no app names) unless `/private` is on.
- **Growth meter:** all-time focused minutes (`"FocusMinutesTotal"`, kept in settings so the 30-day journal purge never shrinks it): seedling → sprout (60 min) → plant (300) → tree (1500). Shown in the tray menu and when a session ends.

## Recap
`/recap` (or **Today's recap** in the tray menu): today's journal in five lines.
- Milo compresses today (local day) into a short list of facts: total time and first/last activity, top projects/apps by time, commits per repo, branch switches, number of Claude Code sessions, focus minutes, repos still uncommitted or unpushed.
- **What is sent to the AI:** only those facts: project, app, repo and branch names with times and counts. Spans go through `Journal.ForAI`, so window titles are left out unless `"SendWindowTitles": true`. Nothing is sent without an API key or once today's budget is used up.
- **Fixed token budget:** the whole prompt is capped at `"RecapInputTokenBudget"` (default 400, estimated conservatively as chars ÷ 3.5); the least important facts are dropped until it fits. The reply is capped at `"RecapOutputTokens"` (default 120). One call to the brain (gpt-4o-mini by default), and it counts toward the daily token and dollar caps.
- **Always under 5 seconds:** the AI only words the recap. If there's no key, the budget is used up, the call fails, or it takes over 4.5 s, you get a rule-based five-line recap from the same facts instead. The API-reported input/output tokens of each recap are logged to `%LOCALAPPDATA%\Milo\journal.log` (numbers only).

## Agent shift
`/shift` (or **Agent shift** in the tray menu): every Claude Code and Codex session running on this PC in one card, the ones waiting for your approval first.
- **Per session:** project, state (thinking / working / done / needs approval / waiting for input / finished), last activity, and two lines on what it did: what it's doing now (plus the start of your last prompt), then files touched, tool calls by tool, prompts, errors and how long it has run. Built from counts and names on this PC; no AI, no network, $0.
- **Needs approval:** a `PermissionRequest` hook, or a `Notification` that is a permission prompt. It clears as soon as the tool runs, the turn stops or you send a new prompt. When something needs approval, the Ctrl+M bar says so in its placeholder ("milo (Claude Code) needs your approval · /shift") and the tray menu shows the count.
- **Claude Code** sessions come from the hooks Milo already installs (keyed by the first 8 characters of `session_id`). A session that ends disappears 15 minutes later; one that goes silent for 3 hours (12 hours if it's waiting for approval) is treated as finished. After Milo restarts, a session shows up again on its next hook event.
- **Codex** (best effort, read-only): every 30 s Milo looks at today's and yesterday's rollout files in `%CODEX_HOME%\sessions` (default `%USERPROFILE%\.codex\sessions`). A session counts as running if its file changed in the last 20 minutes, or in the last 3 hours while a `codex*` process is running. Unchanged files aren't re-read; big ones are read only at the head and the last 1 MB. Files touched come from `apply_patch` headers. Codex shows as needing approval only if it writes the approval request into the rollout file, which some versions don't.
- **Journal:** start, needs-approval and finish are recorded as `shift` events (project, short session id, e.g. `claude approval`), and the card lists the latest related ones under **From the journal**. `/private`, `/forget` and the 30-day purge apply as usual.
- **`GET http://127.0.0.1:4317/sessions`** returns the same panel as JSON (counts, names and summaries without prompts or paths). Requests with an `Origin` header, which is what a web page's fetch sends, are refused.
- **Only on this PC:** the prompt snippet (first 60 characters) and the full project path (used to open the folder when you click a row) stay in memory. They never go into the journal, the JSON or the AI. The brain only gets one extra line, the number of sessions waiting for approval, and only when there are any.

## Meeting sidekick
Two minutes before a meeting starts, Milo shows a small card: the title, the time, where (room or join link; click it to open the link), who's coming, the related work from the journal and what's still open. `/meeting` (or **Next meeting** in the tray menu) previews the next one any time.
- **Calendar = local `.ics` files only.** No calendar account, no sign-in, no network. Milo reads `"CalendarIcsPaths"` in `settings.json` (files, folders, or wildcards such as `"D:\\cal\\*.ics"`). When it isn't set he looks in `%USERPROFILE%\calendar*.ics` and every `.ics` in `%APPDATA%\Milo\calendar\`. A file is read again only when its size or modified time changes.
- **Pointing Milo at your calendar:**
  - Outlook (desktop): File → Save Calendar → choose a date range ("Whole calendar" or the next 30 days), save as `calendar.ics` into `%APPDATA%\Milo\calendar\`.
  - Google Calendar: Settings → Import & export → Export, unzip, and drop the `.ics` into that folder.
  - Anything that syncs an `.ics` file to disk works too: point `"CalendarIcsPaths"` at it, e.g. `"CalendarIcsPaths": ["C:\\Users\\me\\OneDrive\\work.ics"]`. Re-export (or let the sync update the file) when your calendar changes; Milo picks it up on the next check.
- **What's understood:** events with `DTSTART`/`DTEND` (or `DURATION`) in UTC, with a `TZID` (Windows ids from Outlook, IANA ids such as `Europe/Berlin` from Google/Apple, fixed-offset custom zones), or floating local time; folded lines; repeating events with `FREQ=DAILY` or `FREQ=WEEKLY` (`BYDAY`, `INTERVAL`, `COUNT`, `UNTIL`), `EXDATE` and moved or cancelled single occurrences (`RECURRENCE-ID`). Monthly/yearly rules only show their first occurrence. All-day and cancelled events never get a brief.
- **When:** checked every 30 s; the brief appears `"MeetingLeadMinutes"` before the start (default 2, 0–60), and each meeting fires once (UID + start time). Like the other cards it waits while a fullscreen app is in front, the PC is locked or you've been away for 2+ minutes, and it's still shown if you come back within 5 minutes of the start. `/meeting off` (or `"MeetingBriefs": false`) stops the automatic brief; `/meeting on` turns it back on. A `/meeting` preview doesn't use up the automatic one.
- **Related work:** journal time, commits and agent sessions from the last 3 days whose project name matches a word of the meeting title (or appears in it), plus windows whose title mentions a title word or an attendee (your own `"Name"` is left out). **Open items:** agent sessions waiting for approval (Agent shift), unpushed repos (related ones first) and uncommitted changes in related repos (work radar).
- **No AI unless you click.** The brief is built on this PC in milliseconds. The card's **Summarize** row (shown only with a key and budget left) makes one call to the brain (gpt-4o-mini by default, at most 80 output tokens, counted toward the daily token and dollar caps). It sends only the meeting title, the related project/app names with times and counts, and the open items: no attendees, location, link, description or window titles.
- **Journal:** each brief shown is recorded as a `meeting` event (the title cut to 80 characters and the top related project). `/private`, `/forget` and the 30-day purge apply as usual.

## Terminal Milo
`milo` in any terminal (`milo.cmd`, installed next to Milo.exe; add `%LOCALAPPDATA%\Programs\Milo` to your PATH). It's `Milo.exe --cli <command>` / `--tui`, not a second program: no second pet, tray icon, bridge or memory service.
- `milo` alone: the live view (a small ASCII Milo, the agent shift panel, a prompt; `q` quits). `milo help` lists the commands: `resume`, `recap`, `shift`, `meeting`, `memory`, `focus`, `journal tail [n] [--titles]`, `ask "..."`.
- When Milo is running, answers come from him over the bridge (`POST /cli`, per-launch token) with live sessions and repo status; otherwise from the journal on disk (read-only) and `settings.json` (never written). Writes (`focus start/stop`) only go through the running Milo.
- `ask` and the AI-worded `recap` are one brain call each, only when typed, under the same daily caps (shared across both processes).

## Pocket Milo (home network only)
A small read-only page for your phone: Milo's mood and focus, the agent shift panel (view only: approve or deny on the PC), today's rule-based recap (no AI call) and the journal tail. **Off by default.**
- `/pocket on` starts it on its own port, `"PocketPort"` (default 4318, never the bridge's 4317, whose `/cli` and hook endpoints stay on 127.0.0.1). `/pocket pair` shows a 6-digit code and the URL (e.g. `http://192.168.1.5:4318/`); open it on the phone (same Wi-Fi) and enter the code. `/pocket status`, `/pocket forget` (unpair every phone), `/pocket off` (stop and unpair every phone). The setting survives a restart; paired phones stay paired for 30 days.
- **Who can connect:** only loopback and private/link-local addresses (10/8, 172.16/12, 192.168/16, 169.254/16, IPv6 `fc00::/7` and `fe80::/10`); anything else is hung up on before a byte is read. The `Host` must be an IP address, `localhost` or this PC's name (DNS rebinding); posts from other sites are refused.
- **Pairing:** a code works once, for 5 minutes, and dies after 5 wrong guesses; guesses are limited to 5 a minute per address and 20 a minute overall. The phone gets a random 256-bit token as an `HttpOnly`, `SameSite=Strict` cookie; only its SHA-256 is stored, in `%LOCALAPPDATA%\Milo\pocket-phones.json`. The page has an **Unpair this phone** button.
- **What's on it:** project, app, repo and branch names with times and counts, agent sessions without prompts or paths. Never window titles (even with `"SendWindowTitles": true`) or meeting titles. Read live on every request, so `/forget` takes effect at once; while `/private` is on, the page says only "private". Every reply is `no-store` with `Content-Security-Policy: default-src 'self'`; the page has no script and loads nothing from other hosts. Small limits: 4 KB request head, 512-byte body, 10 s per request, 16 connections.
- **Plain HTTP (v0):** anyone on the same Wi-Fi who can sniff traffic could read the page or copy the cookie. Use it on your home network only, not on public Wi-Fi.
- **Windows Firewall** may ask once, when Milo first listens, whether Milo may communicate on networks. Allow **Private networks** only. Milo never adds a firewall rule; if you said no, the phone can't connect (Windows Security → Firewall → Allow an app). It uses a plain `TcpListener`, so no `netsh http add urlacl` is needed.

## Co-working pets (home network only)
Paired Milos on the same home network show up as small ghost friends beside Milo, with their name. **Off by default**, Ctrl+M bar only (never Terminal Milo or Pocket Milo).
- `/cowork on` listens on **UDP port 4319** (IPv4) and sends a beacon (only a random per-launch id and the protocol version) every 15 s to the broadcast address of each private network this PC is on. `/cowork off` stops it; friends are kept.
- **Pairing:** `/cowork pair` shows a 6-digit code (works once, for 5 minutes, 5 attempts; attempts limited to 5 a minute per address and 20 overall). On the other PC: `/cowork join 123456`. The code never travels: both sides run SPAKE2 with it, so a recorded exchange can't be brute-forced offline. Each friendship gets its own 256-bit secret, stored DPAPI-protected in `%LOCALAPPDATA%\Milo\cowork-friends.json`. `/cowork friends` lists them, `/cowork forget <name or number>` removes one (do it on both PCs).
- **What a friend sees:** your Settings name, idle / working / focus / away, focus minutes left, and whether Milo is out. Never window titles, apps, projects, journal content or agent sessions. While `/private` is on they see only "private". Status is encrypted (AES-256) and authenticated (HMAC-SHA256 over payload, timestamp and nonce) every 15 s; packets more than 2 minutes off or seen before are refused (keep both PCs' clocks right). A friend is offline after 45 s of silence. When a friend starts focusing, Milo nods (no sound).
- Only private / link-local IPv4 peers are listened to; packets over 1 KB or not exactly in the format are dropped. No cloud, relay or internet. **Windows Firewall** may ask once: allow **Private networks** only. Milo adds no firewall rule.

## Skins and skill packs
Packs are folders of plain data in `%APPDATA%\Milo\packs\<id>\` with a `manifest.json` (format: [PACKS.md](PACKS.md)). A **skin** recolors Milo (8 palette keys) and can swap faces for small PNG sprites. A **skill** adds slash commands that reply with templated text (`{date}`, `{time}`, `{day}`, `{name}`, `{args}`), or that run `/resume`, `/shift`, `/meeting`, `/focus` or `/help` with fixed args.
- **Data only:** nothing in a pack runs. No scripts, programs, web requests or AI calls. A pack can never replace a built-in command; built-ins always win.
- **Disabled until you say so:** `/packs` lists each pack, what it adds and any errors. `/packs enable <id>`, `/packs disable <id>`, `/packs reload`. Enabling remembers a hash of the pack's files, so a pack that changes on disk is off again until you re-enable it.
- **Install from this PC only:** `/packs install C:\path\pack.zip` (or a folder). Size, file-count and path limits apply (no zip-slip). URLs and network shares are refused, and an installed id is never overwritten.
- **Skins:** `/skin`, `/skin use <id>`, `/skin default`, or the tray menu's **Skin**. A skin with any bad color or image isn't used, and Milo keeps his own look.
- Packs work in the Ctrl+M bar only, never in Terminal Milo or Pocket Milo. Samples are in `packs\samples\` (`sunset`, `standup-kit`); `install.cmd` copies them in, still disabled.

## Canvas
`/canvas` opens a black, editable document window (Ctrl+M bar only; never Terminal Milo or Pocket Milo). `/canvas <markdown>` shows your text, `/canvas file C:\notes\plan.md` opens a local `.md`/`.txt` (up to 512 KB), and `/canvas` alone reopens the last one. The last canvas is kept in memory only, never on disk.
- **Editing:** turn on **Editing** and click a block to edit its markdown in place. Enter makes a new block, Shift+Enter a line break, Backspace at the start joins blocks, Tab indents a list item, Ctrl+B/Ctrl+I wrap the selection. The bottom toolbar has table, block type, lists, **+** (table, divider, image from this PC, code) and **⋯** (export, copy, clear). Ctrl+click opens a link while editing.
- **Markdown is the source of truth.** Blocks are serialized back after every edit. Comments are local and are stored after their block as hidden `<!-- milo-comment … -->` lines.
- **Saving:** a `/canvas file` doc is written back only when you click **Save** or press Ctrl+S. For a `.txt` file, comments stay in memory. **Share** exports Markdown or a self-contained HTML page, or copies Markdown. Nothing is uploaded.
- **Safe by design:** links open only http(s) pages and existing folders/files on local drives (no other schemes, no network shares). Programs and scripts (`.exe`, `.bat`, `.lnk`, …) are only shown selected in Explorer. Images are local PNG/JPG files under 4 MB, and remote images are never fetched.
- Other features call `Canvas.Show(new CanvasDoc { … Items = … })`. Result rows show under the doc, and clicking one opens its link.

## Search (no AI call)
`/search <words>` in the Ctrl+M bar (or `milo search "words"` while Milo runs) looks through your journal, your "remember …" notes, canvas files you opened or saved, and mem0 memories. Results open on the canvas (read-only), with source, time and a snippet. A file result opens through the canvas's safe link rules. Nothing is sent to an AI and it costs $0.
- **How:** words go through a SQLite FTS5 index (falling back to plain word matching if Windows' SQLite lacks FTS5, with a one-line note). Meaning goes through Ollama's local `nomic-embed-text` (the model `setup-memory.cmd` pulls). The two are fused with reciprocal rank fusion. If Ollama isn't running, search uses words only and says so.
- **Index:** `%LOCALAPPDATA%\Milo\search.db`, kept apart from the journal. It doesn't exist until your first `/search`. After that a background step runs once a minute: it syncs and embeds a few batches. `/search status`, `/search reindex`, and `/search clear` (which deletes the file) manage it.
- **Privacy:** window titles are indexed only if `SendWindowTitles` is on. Nothing from a `/private` stretch is indexed. `/forget` deletes its range from `search.db` right away, and the index mirrors the journal's 30-day purge (notes and file copies expire too).
- **Web search:** there's an interface only (`IWebSearchProvider`: `Name`, `Configured`, `Search(query, max)`), and the default is "none configured". To plug a provider in, implement the interface and pass it to `SearchService` in `Pet.cs`. It must use short timeouts and keep its own key. Its results join the fusion as one more list. Milo ships no provider, uses no keys and makes no web calls.

## Desk robot (protocol draft)
A future USB desk robot will show Milo's mood and react to touch. **`ROBOT-PROTOCOL.md`** is the v0 handoff for the firmware developer: serial 115200 8N1, NDJSON lines under 256 bytes, hello/hello_ack with capabilities, 1 s heartbeats, offline after 3 s, plus the message table, error codes and open questions. The host session and a fake device are in `src\Robot.cs` / `src\RobotSim.cs` and are covered by tests. Milo doesn't open serial ports yet and has no `/robot` command.

## Journal & privacy
Milo keeps a small work journal so he can later tell you what you worked on. It stays on this PC.
- **Where:** `%LOCALAPPDATA%\Milo\journal.db` (SQLite, via the `winsqlite3.dll` built into Windows). Local AppData never roams and isn't in OneDrive.
- **What:** every 15 s, the foreground app's process name and window title (cut to 200 characters). Consecutive samples of the same window merge into one span. Also: idle periods (no input for 2 minutes), lock/unlock, git commits and branch switches in your repos (repo name and branch name only, no messages or diffs), and Claude Code state changes (thinking / working / done / needs you) with the project folder name and the first 8 characters of the session id. Agent sessions starting, needing approval and finishing (`shift` events, same fields). Meeting briefs shown (`meeting` events: the meeting title cut to 80 characters and the top related project).
- **Never:** screenshots, keystrokes, clipboard, file contents, full paths. Nothing is recorded while the PC is locked or you're idle, or for Milo's own windows.
- **Excluded windows** leave no row at all (no app name, no title): any window whose process name or title contains an entry of `"JournalExclude"` in `settings.json`. Defaults: InPrivate, Incognito, Private Browsing, 1Password, KeePass, Bitwarden, LastPass, Dashlane. A browser that doesn't put "private" in its window title can't be detected this way: add the browser's process name, or use `/private`.
- **Commands** (type them in the Ctrl+M bar; anything starting with `/` is handled on the PC and never sent to the AI):
  - `/private` pauses the journal until `/private off` (this survives a restart). `/private 30m` or `/private 2h` pauses it for a while. The tray menu has the same switch under **Journal**, plus **Open journal folder**.
  - `/forget 15m`, `/forget 2h`, `/forget today`, `/forget yesterday`, `/forget all`, `/forget 14:00-15:30` (today) deletes that range. A window that was open across the edge of the range is cut at the edge, so no second inside the range survives. Deleted rows are overwritten with zeros (`secure_delete`) and flushed out of the WAL file.
  - `/focus`, `/recap`, `/shift`, `/meeting` and `/memory`: see their sections above. `/forget` also deletes focus sessions in the range.
  - `/help` lists the commands.
- **Retention:** entries older than 30 days are removed at startup and once a day (`"JournalRetentionDays"`).
- **Off the PC:** raw window titles never leave the PC unless you set `"SendWindowTitles": true`. Only `/recap` sends anything from the journal (a few counted facts, see **Recap**), and it goes through `Journal.ForAI`, which keeps only the app and project name unless that setting is on. A meeting card's **Summarize** row, only when you click it, sends the related project/app names with times and counts (never window titles, see **Meeting sidekick**). With `"MemoryFromJournal": true`, the once-a-day digest sends project names and counts plus your own notes (see **Memory in the rest of Milo**).
- **Switch it off:** `"Journal": false` in `settings.json` (restart Milo). Delete `journal.db` to erase everything at once.

## Privacy and safety
- Hook payloads contain your prompts and tool inputs. Milo reads only `hook_event_name`, `tool_name` and `agent_id`, plus the last folder name of `cwd` and the first 8 characters of `session_id` for the journal. For **Agent shift** he also keeps, in memory only, the file name (not the path) from `tool_input`, the first 60 characters of a prompt, the full `cwd` (to open the folder) and whether a notification is a permission prompt.
- He listens on 127.0.0.1 only. He rejects requests with a foreign `Host` header (DNS rebinding) and cross-site posts from web pages (an `Origin` header without JSON), so no website you visit can puppet him.
- `GET /sessions` refuses requests with an `Origin` header and never includes prompts or paths.
- He replies `204` with an empty body, so he can never block or steer Claude.
- If Milo isn't running, Claude Code carries on normally: an unreachable HTTP hook is a non-blocking error.
