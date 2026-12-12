# Milo test guide

Type slash commands in the Ctrl+M bar unless it says otherwise. Anything starting with `/` runs locally and never goes to the AI.

## 1. Status

| Stage | Feature | Commit | State |
|---|---|---|---|
| 1-3 | `/shift`, `/meeting`, `/memory` | 87b5d0f, 7e163a0, 4002768 | done |
| 4 | Terminal Milo (`milo`) | 9700491 | done |
| 5 | Pocket Milo (`/pocket`) | e232a62 | done |
| 6 | Skins and skill packs (`/packs`, `/skin`) | 81da520 | done |
| 7 | `/canvas` | 7825431 | done |
| 8 | Co-working pets (`/cowork`) | 9447282 | done |
| 9 | Desk robot protocol draft | 01bd348 | doc + simulator only (for Rithwik), not wired into Milo |
| 10 | `/search` | c314fea, 9098acb | done |

231 automated tests pass: run `test.cmd` at the repo root. It does not touch your installed Milo or real settings.

## 2. Before you start

- [ ] Run `install.cmd` (compiles `src\*.cs`, installs to `%LOCALAPPDATA%\Programs\Milo`, starts Milo). If a build fails, read `build.log`.
- [ ] Right-click Milo -> **OpenAI API key...** and paste your key. Without it, only local features work.
- [ ] Press **Ctrl+M**: the bar opens. `/help` lists every command.
- [ ] Memory and semantic search: install Ollama, then double-click `setup-memory.cmd` (private Python env, pulls `nomic-embed-text`, ~270 MB). Check with `/memory`.
- [ ] Right-click Milo -> **Connect Claude Code**. A backup is written to `%USERPROFILE%\.claude\settings.json.milo-backup`.
- [ ] For `milo` in any terminal: add `%LOCALAPPDATA%\Programs\Milo` to your user PATH, then open a new terminal.

## 3. Test each feature

### Core
- [ ] Open Windows Terminal: Milo glides to its bottom-right corner. Switch away: he walks back.
- [ ] Ctrl+M, type `remember that my demo is on the 20th`; then `what do you remember?` lists it; then `forget the demo` removes it.
- [ ] Hold Ctrl+M, speak, release: you get a spoken 1-2 sentence answer.

### /focus, /recap, /resume
- [ ] `/focus 1` -> concentrating face. `/focus` shows time left. `/focus stop`.
- [ ] `/recap` -> five lines in under 5 s (rule-based if no key).
- [ ] `/resume` -> "Where was I?" card above Milo; Esc closes it.

### /shift
- [ ] Run a Claude Code session in a terminal, then `/shift`: a card lists the session, with state and two summary lines.
- [ ] Trigger a permission prompt in Claude Code: the bar placeholder says "needs your approval".
- [ ] Browser: `http://127.0.0.1:4317/sessions` returns JSON.

### /meeting
- [ ] Put a `.ics` file with a meeting in the next hour in `%APPDATA%\Milo\calendar\`.
- [ ] `/meeting` previews the next one: title, time, who, related work. Without the file you should see a "no meeting" message.
- [ ] `/meeting off` and `/meeting on` toggle the automatic brief (2 min before start).

### /memory
- [ ] `/memory` shows on/off and a count. `/memory list` lists memories.
- [ ] `/memory forget <words>` removes one. `/memory clear` asks first; `/memory clear yes` within 2 minutes deletes all.
- [ ] Ollama stopped or not set up: cards show one line "Memory not set up" and nothing breaks.

### Terminal Milo
- [ ] New terminal: `milo help` lists commands. `milo shift`, `milo resume`, `milo recap`.
- [ ] `milo` alone opens the live view; `q` quits.
- [ ] Quit Milo (tray), run `milo resume`: still answers read-only from the journal. `milo focus start` should refuse (needs running Milo).
- [ ] `milo ask "what did I do today"` makes one brain call.

### Pocket Milo (opt-in, phone on the same Wi-Fi)
- [ ] `/pocket on`. Windows Firewall prompt: tick **Private networks** only.
- [ ] `/pocket pair` shows a 6-digit code and a URL like `http://192.168.x.x:4318/`.
- [ ] On the phone, open the URL, enter the code: page shows mood, shift panel, recap, journal tail. It is view-only.
- [ ] Code works once; a second phone with the same code is refused. 5 wrong guesses kill a code.
- [ ] `/private` on the PC: refresh the phone, it says only "private".
- [ ] `/pocket status`, `/pocket forget` (phone loses access), `/pocket off`.

### Skins and packs
- [ ] `/packs` lists `sunset` and `standup-kit`, both disabled.
- [ ] `/packs enable sunset`, then `/skin use sunset`: Milo recolors. `/skin default` restores him.
- [ ] `/packs enable standup-kit`, then try `/standup`, `/today` (templated reply, date and name filled in) and `/deepwork` (starts a 50-min focus).
- [ ] Edit any file in `%APPDATA%\Milo\packs\standup-kit\` and `/packs reload`: it is disabled again.
- [ ] A pack command named like a built-in (for example `focus`) never overrides the built-in.

### /canvas
- [ ] `/canvas # Hello` then a list line: black document window opens.
- [ ] Turn on **Editing**, click a block, type; Enter makes a block; Ctrl+B bolds a selection.
- [ ] Add a table via **+**; add a comment on a block.
- [ ] `/canvas file C:\path\notes.md`, edit, Ctrl+S: the file on disk changes (comments appear as `<!-- milo-comment ... -->`).
- [ ] **Share** -> export Markdown and HTML; open the HTML in a browser.
- [ ] A `[x](file:///...)` or `\\server` link is not opened; an `.exe` link only shows in Explorer.

### /search
- [ ] `/search <word you used today>` opens results on a canvas with source, time, snippet. First run builds `%LOCALAPPDATA%\Milo\search.db`.
- [ ] `/search status` shows index counts. `/search reindex` rebuilds. `/search clear` deletes the file.
- [ ] Meaning match: `remember that I like green tea`, wait a minute, `/search beverage` should find it (needs Ollama).
- [ ] Stop Ollama, `/search` again: still works and says it used words only.

### /private and /forget across features
- [ ] `/private`: use some apps for a minute, `/private off`. `/search` for a title from that stretch finds nothing.
- [ ] While `/private` is on, the Pocket page shows only "private" and a cowork friend sees "private".
- [ ] `/forget 15m`: `/search` for something from that window finds nothing right away; the Pocket page no longer lists it.
- [ ] `/forget` does not touch memory: use `/memory forget <words>` for that.

### /cowork (opt-in, needs a second Windows PC with Milo, same home network)
- [ ] Check both PCs' clocks are within 2 minutes, or packets are refused.
- [ ] Both: `/cowork on` (firewall: Private only). PC A: `/cowork pair` shows a code. PC B: `/cowork join <code>`.
- [ ] A ghost friend with a name appears next to Milo on each PC. `/cowork friends` lists them.
- [ ] Start `/focus` on one: the other Milo nods. `/private` on one: the other sees "private".
- [ ] Turn one PC off: the friend goes offline after about 45 s. `/cowork forget <name>` on both PCs.

## 4. Known limits / not yet hand-tested

- [ ] The new windows (canvas, cowork ghosts, cards) have never been run by hand. Expect cosmetic bugs.
- [ ] Pocket is plain HTTP: use it only on your home network, never public Wi-Fi.
- [ ] Skill-pack aliases can toggle settings (for example start a focus session) once a pack is enabled. Read a pack's manifest before enabling it.
- [ ] The cowork crypto (SPAKE2, AES, HMAC) is hand-written and has no outside review. Treat it as a toy on your LAN.
- [ ] `gpt-4o-mini` shuts down 2027-01-14. Change `BrainModel` in `%APPDATA%\Milo\settings.json` and restart. `gpt-4o-mini-transcribe` retires 2027-02-26.
- [ ] The desk robot is not wired into Milo: no serial port, no `/robot` command. Only the protocol doc and the simulator exist.
- [ ] Windows' SQLite may lack FTS5: search falls back to plain word matching and says so.

## 5. If something breaks

- Build failed: read `build.log` in the repo's `native` folder.
- Files in `%APPDATA%\Milo\`: `settings.json`, `voice.log`, `voice-test.txt`, `packs\`, `calendar\`. Under `%LOCALAPPDATA%\Milo\`: `journal.log` (counts only), `journal.db`, `search.db`, `pocket-phones.json`, `cowork-friends.json`.
- Voice: run `Milo.exe --voice-test` (from `%LOCALAPPDATA%\Programs\Milo`), then open `%APPDATA%\Milo\voice-test.txt`.
- Hooks missing: right-click -> Connect Claude Code (or `Milo.exe --connect-claude`).
- Wrong settings: delete the key from `settings.json` and restart Milo.
- Run `test.cmd` to see whether the code itself still passes.
- When you report a bug, copy: what you typed, what you expected, what happened, the last lines of `voice.log` and `journal.log`, and `build.log` if it was a build error. Do not paste `settings.json` without checking it, and never paste key files.

## 6. Road to real users (what's left)
1. **Hand-test this guide** on your PC, then a second PC and a phone; fix what breaks.
2. **Brain model:** gpt-4o-mini shuts down 2027-01-14. Pick its replacement before anyone else installs Milo.
3. **Keys and cost:** decide between users pasting their own OpenAI key and you running a paid backend (accounts, billing, privacy policy). This is the biggest decision.
4. **Code signing:** an Authenticode certificate, so Windows Defender and SmartScreen stop flagging Milo.exe (paid, yearly).
5. **Real installer:** MSIX or Inno Setup with Start menu entry, uninstall, PATH for `milo` and auto-update. It replaces install.cmd.
6. **First-run setup:** one flow for the key, Claude Code hooks and memory. Python plus Ollama (~270 MB) is too heavy for most users, so make memory optional or bundle it.
7. **Security pass:** HTTPS for Pocket, an outside review of the /cowork encryption, and showing alias arguments in `/packs list`.
8. **Compatibility:** Windows 10 and 11, high-DPI and multi-monitor, .NET Framework 4.8 present, low-end PCs (idle CPU and RAM).
9. **Opt-in crash reports and feedback channel**, then a small closed beta (5-20 people).
10. **Legal:** privacy policy, terms, OpenAI usage-policy check, trademark check on the name "Milo".
11. **Distribution:** GitHub Releases or a website download, later the Microsoft Store (needs a developer account). Include a user-facing README and support page.
12. **Monetization:** apply the paid-features plan (agent control tower as the main paid feature).
13. **Desk robot:** when Rithwik's hardware is ready, wire native\ROBOT-PROTOCOL.md into Milo (serial transport, /robot, conformance check).
