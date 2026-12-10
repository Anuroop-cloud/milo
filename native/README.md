# Milo (native)

A small robot who lives in the corner of your screen. He's a real Windows program (`Milo.exe`, ~100 KB), not a web page. No Node, no npm, no server window.

- **On your desktop:** he sits in the bottom-right corner, blinks, breathes, watches your mouse and has little habits.
- **In any terminal you focus** (Windows Terminal, cmd, PowerShell, Git Bash, …): he glides into that window's bottom-right corner and follows it. Clicks pass straight through him, and he fades when your mouse comes near so he never hides text.
- **When you switch away:** he walks back to his desktop corner. Fullscreen apps hide him.
- **Always alive:** he starts with Windows, falls asleep when you're away, and wakes up to greet you (also when you unlock or wake the laptop).
- **Claude Code:** thinking (•••), working (dots), done (✓, which waits for you if you weren't looking), needs you (a "!" and a gentle hop until you look).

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

Settings and logs live in `%APPDATA%\Milo\`. To uninstall: Quit, untick "Start with Windows" first (or delete the `Milo` value under `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`), untick "Connect Claude Code", then delete `%LOCALAPPDATA%\Programs\Milo` and `%APPDATA%\Milo`.

## Privacy and safety
- Hook payloads contain your prompts and tool inputs. Milo reads only `hook_event_name`, `tool_name` and `agent_id`.
- He listens on 127.0.0.1 only. He rejects requests with a foreign `Host` header (DNS rebinding) and cross-site posts from web pages (an `Origin` header without JSON), so no website you visit can puppet him.
- He replies `204` with an empty body, so he can never block or steer Claude.
- If Milo isn't running, Claude Code carries on normally: an unreachable HTTP hook is a non-blocking error.
