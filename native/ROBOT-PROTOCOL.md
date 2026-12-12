# Milo robot protocol v0 (draft, for the firmware developer)

Milo (the desktop pet) will drive a small desk robot: a face, LEDs, a pan/tilt head, a buzzer, and a few sensors. This is the wire contract. Milo's host side is in `src\Robot.cs`, and a reference fake device that passes the tests is in `src\RobotSim.cs`. Milo does not open serial ports yet. So far only the session is implemented and tested (framing, handshake, heartbeat/offline, commands). Reconnect, the mood stream timing and sensor handling below are the agreed contract for later.

## Transport and framing
- **USB serial (CDC or USB-UART), 115200 baud, 8N1, no flow control.** The host asserts DTR and RTS. A board that resets when the port opens must answer `hello` within 2 s.
- **NDJSON:** one JSON object per line, UTF-8, ending in LF. The receiver also accepts CRLF and ignores blank lines.
- **A line is at most 255 bytes, counting its LF (and a CR before it),** so it fits a 256-byte buffer plus NUL. Senders never emit a longer line. Receivers drop oversize or malformed lines (bad JSON, bad UTF-8, no `"t"`), count them, and resync at the next LF. A bad line never gets an answer.
- Every line has `"t"` (the type: lowercase, `[a-z][a-z0-9_]{0,15}`) and `"seq"` (the sender's line counter, 0-65535, +1 per line, wraps). `seq` restarts at 0 with `hello` and `hello_ack`. Receivers use seq gaps only to count lost lines and never reject on them.

## Session
1. The host sends `hello`. The device sends nothing until it gets one, then replies `hello_ack` with its protocol version, id, firmware version and capabilities. The host repeats `hello` once a second, for up to 3 s (2 s when probing an unknown port).
2. If the versions differ, the host goes into a clear "version mismatch" error and sends nothing more. The device still answers `hello_ack` with its own `v`.
3. After the handshake, both sides send `hb` every 1 s. **A peer is offline after 3 s without any valid line** (any type counts; malformed lines don't). The host then closes the port and reconnects with backoff (1, 2, 4 … 30 s). The device stops sending heartbeats and sensor lines, shows "sleep", and waits for the next `hello`.
4. The host only sends commands for capabilities the device advertised, and clamps values first.

## Messages (one example line each)
| Dir | `t` | Example | Notes |
|---|---|---|---|
| H→D | `hello` | `{"t":"hello","seq":0,"v":0,"host":"milo","hv":"1.0.0"}` | `v` = protocol version |
| D→H | `hello_ack` | `{"t":"hello_ack","seq":0,"v":0,"dev":"milo-bot-01","fw":"0.1.0","caps":["face","leds","servo_pan","servo_tilt","buzzer","touch","light","distance","imu"],"pan":[-60,60],"tilt":[-20,30]}` | `dev` ≤ 32 chars, `fw` ≤ 16. `pan`/`tilt` (optional): the mechanical range in degrees, inside the protocol range |
| both | `hb` | `{"t":"hb","seq":12}` | every 1 s |
| H→D | `state` | `{"t":"state","seq":13,"s":"thinking"}` | Milo's mood: `idle thinking working needs_you done error focus happy sleep`. Sent on change (≤ 4/s) plus a refresh every 5 s. No id and no ack. The device picks the face/LEDs for it |
| H→D | `face` | `{"t":"face","seq":14,"id":7,"e":"happy"}` | cap `face`; `e`: `idle happy love wow sleepy thinking working focus done sad error` |
| H→D | `leds` | `{"t":"leds","seq":15,"id":8,"c":"20c0ff","p":"breathe"}` | cap `leds`; `c` = rrggbb hex; `p`: `off solid breathe blink rainbow` |
| H→D | `pan` / `tilt` | `{"t":"pan","seq":16,"id":9,"a":-30}` | caps `servo_pan` / `servo_tilt`; `a` in degrees, 0 = ahead/level; pan −90…90, tilt −45…45 |
| H→D | `beep` | `{"t":"beep","seq":17,"id":10,"hz":880,"ms":80}` | cap `buzzer`; 200-4000 Hz, 10-300 ms. Off by default on the host |
| D→H | `ack` | `{"t":"ack","seq":40,"id":7}` | within 1 s of the command, or the host counts a timeout |
| D→H | `nack` | `{"t":"nack","seq":41,"id":9,"err":"range","msg":"pan limit 60"}` | `msg` optional, ≤ 80 chars |
| D→H | `touch` | `{"t":"touch","seq":42,"on":true}` | cap `touch`; on press and release |
| D→H | `light` | `{"t":"light","seq":43,"lux":120}` | cap `light`; ≤ 2/s is plenty |
| D→H | `dist` | `{"t":"dist","seq":44,"mm":340}` | cap `distance`; 0-10000 |
| D→H | `imu` | `{"t":"imu","seq":45,"ax":12,"ay":-3,"az":1002,"ev":"shake"}` | cap `imu`; milli-g, \|v\| ≤ 16000. `ev` (optional): `tap shake tilt`. Either part may be sent alone |

Every command has an `id` (1-65535, unique while in flight, at most 4 in flight). The device answers each one with exactly one `ack` or `nack` carrying the same id. Planned on the host: sensor rate limits (touch 10/s, light 2/s, distance/imu 5/s, the rest dropped), a touch makes Milo react happily, and a shake or tap makes him surprised.

## Error codes (`nack.err`)
`bad_msg` (missing field or wrong type) · `unknown_type` (a message with an `id` whose type the device doesn't know) · `unsupported` (a capability it didn't advertise) · `range` (a value outside the range or list) · `busy` (try again later) · `internal` (anything else).

## Compatibility rules
- `v` is a single integer. Adding a message, field, capability, face, pattern or mood keeps v0. A breaking change makes it v1.
- Ignore unknown fields. Ignore unknown message types that have no `id`. A message with an `id` and an unknown type gets `nack unknown_type`. The host ignores capabilities it doesn't know.
- A device that later supports several versions answers `hello` with the highest one ≤ the host's `v`.

## Open questions for the hardware side
1. Board and USB chip (native CDC or CP210x/CH340)? Does it reset on port open, and can it answer `hello` within 2 s?
2. Face: a small display, an LED matrix, or eyes on servos? Which of the 11 expressions are realistic, and are a few of them enough for v0?
3. Real servo limits and speed. Should a move that is still running nack `busy`, or should the newer command replace it?
4. LED count and layout: is one colour plus a pattern enough, or do we need per-LED control (that would be a new message, still v0)?
5. Which sensors actually go in, and at what sample rates? Is "near" (someone sits down) worth a `dist` threshold on the device?
6. Power: USB only? Must the device stay quiet (no beeps, LEDs dim) during `sleep`?
7. Should a unique `dev` id be burned in, so Milo can tell two robots apart?

Host-side work left for when a device exists: the SerialPort transport, port discovery (hello only, skip busy ports, cache negatives), reconnect, a `/robot` command, Milo's mood and touch reactions in `Pet.cs`, and a conformance check a firmware dev can run.
