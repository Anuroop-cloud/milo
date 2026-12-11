# Milo

Milo is a small robot desktop pet for Windows. He sits in the corner of your screen (or of the terminal you're using), reacts live to Claude Code, keeps a private work journal on your PC, and hands back your place when you return: what you were working on, which repos have uncommitted or unpushed work, and which Claude Code sessions are waiting for you. He's a single native program (`Milo.exe`, C#), with no Node, browser or server window.

The app lives in [`native/`](native/). [`native/README.md`](native/README.md) has the full details; this page is the overview.

## Requirements
- Windows 10 or 11.
- The C# compiler that ships with Windows (.NET Framework 4, `%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe`). Nothing to install.
- git (optional): the work radar and the journal's commit/branch events read your repos with read-only `git status`. Without git, Milo still runs, but without repo info.
- An OpenAI API key (optional) for chat, `/recap` wording and speech input. Without one, everything local still works: the pet, the journal, `/resume`, `/focus`, a rule-based `/recap`, and the Windows voice.
- Optional long-term memory ("remember that ..."): Python and [Ollama](https://ollama.com), set up once with `native\setup-memory.cmd` (see the native README).

## Install and run
Double-click **`native\install.cmd`**. It compiles `native\src\*.cs`, installs Milo to `%LOCALAPPDATA%\Programs\Milo\` (outside OneDrive, so sync can't lock or offload the running exe), and starts him. It stops a running Milo first. Run it again after changing the source. If the build fails, the compiler output is in `native\build.log`.

Right-click Milo (or his tray icon) for outfit, size, terminal behaviour, your name, **OpenAI API key…**, **Connect Claude Code**, **Journal**, **Focus**, **Today's recap**, **Start with Windows** and Quit. Settings live in `%APPDATA%\Milo\settings.json`.

## Ctrl+M: the bar
Press **Ctrl+M** anywhere to open a card showing what needs you, plus a text box. Type a question to ask Milo, or `remember that …` / `forget …` / `what do you remember?` for his memory. The hotkey is the `"Hotkey"` setting.

Anything starting with `/` is a command. Commands are handled on your PC and never sent to the AI, including unknown ones (those just show the help).

| Command | What it does |
|---|---|
| `/resume` | "Where was I?": your last three things, open repos, Claude Code sessions waiting for you |
| `/focus [minutes]` · `/focus stop` | A focus session (25 min by default; `/focus 50`, `/focus 1h`) with one gentle nudge if a distracting app comes up |
| `/recap` | Today in five lines |
| `/private` · `/private 30m` · `/private off` | Pause the journal (until `/private off`, which survives a restart, or for a while) |
| `/forget 15m` · `2h` · `today` · `yesterday` · `all` · `14:00-15:30` | Delete journal entries in that time range |
| `/help` | List the commands |

The "Where was I?" card also appears by itself after more than 10 minutes away, and as a morning card on your first return each day. It's built locally from the journal and the radar, with no AI and no network.

## Claude Code
Right-click → **Connect Claude Code** adds Milo's hooks to `%USERPROFILE%\.claude\settings.json`. Your existing settings and hooks are kept, a backup is written to `settings.json.milo-backup`, and clicking it again removes only Milo's entries. The hooks post to a loopback-only listener on `127.0.0.1:4317`, and Milo shows the result: thinking, working, done, needs you, or error. Milo always replies `204`, so he can never block or steer Claude. If he isn't running, Claude Code carries on normally.

**Auto-reconnect:** if something strips the hooks (the Claude desktop app sometimes rewrites that file), Milo puts back the missing ones each time he starts and tells you in a tray balloon. Disconnecting from the menu (or `Milo.exe --disconnect-claude`) turns this off (`"AutoConnectClaude": false`).

## Journal and privacy
- **Where:** `%LOCALAPPDATA%\Milo\journal.db` (SQLite through Windows' own `winsqlite3.dll`). Local AppData never roams and isn't in OneDrive.
- **What is captured:** every 15 s, the foreground app's process name and window title (cut to 200 characters), merged into spans. Also idle periods, lock/unlock, git commits and branch switches (repo and branch names only), Claude Code state changes (project folder name and the first 8 characters of the session id), and focus sessions (times and counts only).
- **What never is:** screenshots, keystrokes, clipboard, file contents, commit messages, diffs. Nothing is recorded while the PC is locked or idle, during `/private`, or for Milo's own windows.
- **Exclude list:** a window whose process name or title contains (any case) an entry of `"JournalExclude"` leaves no row at all. Defaults: InPrivate, Incognito, Private Browsing, 1Password, KeePass, Bitwarden, LastPass, Dashlane. An explicit empty list (`[]`) means nothing is excluded; a missing key gets the defaults.
- **Retention:** entries older than `"JournalRetentionDays"` (30) are deleted at startup and daily. `/forget` overwrites deleted rows with zeros and flushes the WAL file.
- **What goes to the AI:** only `/recap` sends anything from the journal: a few facts made of project, app, repo and branch names with times and counts, under a fixed token budget. Raw window titles stay on the PC unless you set `"SendWindowTitles": true`. Ctrl+M briefings and questions send only the question you typed (or the transcript of what you said) plus the facts Milo shows you (repo and branch names, change counts, times, Claude Code's state). With memory set up, your own messages from a card session may go in one extra call so Milo can learn from them. File contents and hook payloads are never sent.
- **Off switch:** `"Journal": false` (restart Milo). With the journal off, `/resume` and `/recap` only report your repos. Delete `journal.db` to erase everything at once.

## Voice
- **Output:** answers to spoken questions are read aloud by the built-in Windows voice (free, offline). `"TtsProvider"`: `windows` (default) or `off`.
- **Input:** hold Ctrl+M (or Space in an empty bar) and talk. Locally trimmed speech is transcribed by OpenAI (`"SttModel"`, default `gpt-4o-mini-transcribe`). Nothing listens until you hold the key, and audio never enters the chat.
- `Milo.exe --voice-test` checks the voice, mic, transcription and brain, and writes `%APPDATA%\Milo\voice-test.txt`.

## Costs and the daily cap
Nothing automatic calls the API. Hooks, the radar, the journal, `/resume` and `/focus` are local and free. Only Ctrl+M briefings, your questions, voice input and `/recap` can spend money, and they cost fractions of a cent each (a heavy day is roughly half a cent). Two hard daily caps stop all cloud calls until tomorrow: `"DailyTokenBudget"` (200,000 tokens) and `"DailyDollarBudget"` ($0.05, chat + voice). Whichever is hit first applies. `/recap` is capped separately at `"RecapInputTokenBudget"` (400) in and `"RecapOutputTokens"` (120) out, and falls back to a rule-based recap within 5 seconds.

## Model deadlines
- The brain stays on OpenAI `gpt-4o-mini` by the owner's choice (`"BrainProvider": "openai"`, `"BrainModel": "gpt-4o-mini"`). OpenAI shuts `gpt-4o-mini` down on **2027-01-14**. Switching is just the `BrainModel` setting (add the new model's price to `native\src\Usage.cs` for the cost estimate). A Claude provider (`"BrainProvider": "claude"`) also exists.
- OpenAI retires the `gpt-4o-mini-transcribe` speech-to-text model on **2027-02-26**. Set `"SttModel"` to `gpt-transcribe` before then.
- Milo no longer uses OpenAI's text-to-speech (shut down 2027-01-06). Voice output is the Windows voice.

## Tests
From the repo root:
```
test.cmd
```
It builds `native\tests\*.cs` together with `native\src\*.cs` into `%TEMP%\MiloTests.exe` and runs every test. The exit code is the number of failures. It never touches the installed Milo, your real settings, your journal or your Claude Code settings, and it makes no network calls. The optional Python memory service has its own tests in `native\memory\tests` (they need the memory environment from `setup-memory.cmd`).

## Repo layout
| Path | What |
|---|---|
| `native\src\` | The app (C#): pet, bar, journal, commands, resume, focus, recap, voice, brain, Claude Code bridge |
| `native\tests\` | Tests (a tiny dependency-free runner; `[Test]` static methods) |
| `native\memory\` | Optional mem0 memory service (Python) and its tests |
| `native\install.cmd` | Build, install to `%LOCALAPPDATA%\Programs\Milo` and start |
| `native\test.cmd`, `test.cmd` | Run the tests (the root one just calls the native one) |
| `archive\node-electron\` | The retired Node/Electron/terminal version, kept for history only |

To uninstall, see the end of the "Use" section in [`native/README.md`](native/README.md).
