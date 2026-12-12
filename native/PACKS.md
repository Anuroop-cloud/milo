# Milo packs (schema 1)

A pack is a folder of plain data: `%APPDATA%\Milo\packs\<id>\manifest.json` (+ PNGs for a skin). Nothing in it runs: no scripts, programs, web requests or AI calls. Packs start **disabled**; `/packs enable <id>` turns one on. Editing a pack afterwards turns it off again, because enabling records a hash of its files.

## manifest.json
UTF-8 JSON object, at most 64 KB. Unknown keys are ignored (skins also list them as notes). Wrong types or values make the pack fail to load, and `/packs` says why.

| Key | Required | Rule |
|---|---|---|
| `schema` | yes | `1` |
| `id` | yes | lowercase slug `a-z 0-9 -`, 1-32 chars, same as the folder name (not `default`/`none`/`off`) |
| `name` | yes | up to 40 chars |
| `version` | yes | semver, e.g. `1.0.0` |
| `kind` | yes | `"skin"` or `"skill"` |
| `author`, `description` | no | up to 60 / 200 chars |
| `minMilo` | no | semver; this Milo is `1.0.0` |

## Skins: `"kind": "skin"`
```json
"skin": {
  "palette": { "body": "#ffd9b8", "bodyShade": "#f2a47a", "visor": "#3b2140", "visorDark": "#12060f",
               "eyes": "#fff1d6", "antenna": "#ff4f7b", "stem": "#d98a6a", "bolts": "#ffe3cc" },
  "faces": { "idle": "faces/idle.png", "happy": ["faces/happy1.png", "faces/happy2.png"] },
  "fps": 3, "pixelArt": true
}
```
- `palette`: any of the 8 keys, `#rrggbb` only. The shades in between are derived from these.
- `faces`: a sprite (or 1-4 animation frames) per face, drawn in the visor in place of the eyes: `idle happy love wow sleepy thinking error dizzy angry wink starstruck working done sad meh focus`. Faces without a sprite use the built-in eyes. The visor is 176×78 design units, so draw at that aspect ratio (44×20 works for pixel art). Sprites still blink and look around.
- `fps` 1-12 (default 4). `pixelArt: true` scales sprites without smoothing.
- PNG only, inside the pack, at most 256 KB and 256×256 px each, 1 M px in all. The header is checked before decoding. If any color or image is bad, the whole skin is refused and Milo keeps his own look.
- `/skin`, `/skin use <id>` (also enables it), `/skin default`, or tray menu → **Skin**.

## Skills: `"kind": "skill"`
```json
"commands": [
  { "name": "standup", "help": "a standup template", "reply": "Standup, {day} {date}\nToday: {args}" },
  { "name": "deepwork", "help": "focus 50 min", "alias": "focus", "args": "50" }
]
```
- 1-20 commands. `name`: `a-z 0-9 -`, starts with a letter, up to 24 chars. It can't be one of Milo's own commands (`/help` lists them), and built-ins always win anyway. If two enabled packs use a name, the first by id keeps it and the other gets a note.
- `reply` (up to 1000 chars): `{date}` (2026-12-12), `{time}` (09:05), `{day}` (Saturday), `{name}` (your name, or "friend"), `{args}` (what you typed after the command, one line, up to 300 chars). `{{` and `}}` give literal braces. Any other `{...}` is an error. Values are inserted once and never expanded again, so typing `{name}` in `{args}` stays literal.
- `alias`: one of `resume`, `shift`, `meeting`, `focus`, `help`, with fixed `args` (up to 100 chars). What you type after an alias isn't passed on.
- No AI in v0. Packs work in the Ctrl+M bar only, never in Terminal Milo or Pocket Milo.

## Installing
- Copy the folder into `%APPDATA%\Milo\packs\`, then `/packs reload`.
- Or `/packs install C:\path\pack.zip` (or a folder). The manifest may sit at the top or inside one folder. URLs, `\\server` shares and network drives are refused. Limits: 4 MB zip, 64 files, 1 MB per file, 4 MB in all, 4 folder levels. Names must be plain ASCII with no `..`, drive letters, `:`, or device names. No links, encryption or zip64. The pack is checked in a staging folder and only moved into place if it loads cleanly. An installed id is never overwritten: delete its folder first.
- `/packs` lists packs and errors. `/packs enable|disable <id>`, `/packs reload`.
