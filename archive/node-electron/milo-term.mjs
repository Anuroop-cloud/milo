#!/usr/bin/env node
// milo-term — Milo, living in your terminal.
//
//   node milo-term.mjs            draws Milo + runs the Claude Code bridge (or joins one already running)
//   node milo-term.mjs --light    for light terminal themes
//   node milo-term.mjs --name Anuroop   greeting says "hi Anuroop!"
//   keys: h / space = hop · d = dance · s = sleep · q = quit
//
// How it draws: every character cell holds two "pixels" using the half block ▀
// (foreground colour = top pixel, background colour = bottom pixel), in 24-bit colour.
// The scene is the same geometry as mascot.js (superellipse n=3.2, visor rx 39, …) sampled
// 2×2 times per pixel for smooth edges. Zero dependencies. Needs a truecolor terminal
// (Windows Terminal, VS Code, iTerm2, most Linux terminals).
import http from 'node:http';

const args = process.argv.slice(2);
const flag = (f) => args.includes(f);
const opt = (f, d) => { const i = args.indexOf(f); return i >= 0 && args[i + 1] ? args[i + 1] : d; };
const LIGHT = flag('--light');
const PORT = Number(process.env.MILO_PORT || 4317);
const NAME = opt('--name', process.env.MILO_NAME || '');
const BG = LIGHT ? [250, 247, 243] : [12, 12, 12];   // assumed terminal background, used only to anti-alias edges

// ---------------------------------------------------------------- geometry (same numbers as mascot.js)
const CX = 160, CY = 175, A = 110, B = 92, N = 3.2, FOOT = CY + B, EYE_L = 132, EYE_R = 188, EYE_Y = 172;
const VIEW = { x0: 22, y0: 4, w: 276, h: 326 };       // crop of the 320×340 SVG canvas
const C = {
  eye: [234, 246, 255], pink: [255, 92, 138], red: [255, 90, 79], green: [61, 220, 132], gold: [255, 197, 49],
  stem: [196, 196, 202], bolt: [190, 190, 196], visorTop: [42, 43, 49], visorBot: [6, 6, 8],
  ballHi: [255, 178, 122], ball: [255, 122, 26], ballLo: [212, 82, 10],
};
const mix = (a, b, t) => [a[0] + (b[0] - a[0]) * t, a[1] + (b[1] - a[1]) * t, a[2] + (b[2] - a[2]) * t];
const clamp = (v, a = 0, b = 1) => Math.max(a, Math.min(b, v));

// signed-distance helpers (negative = inside)
const segD = (px, py, ax, ay, bx, by) => {
  const dx = bx - ax, dy = by - ay, t = clamp(((px - ax) * dx + (py - ay) * dy) / (dx * dx + dy * dy || 1));
  return Math.hypot(px - ax - t * dx, py - ay - t * dy);
};
const quadPts = (x0, y0, cx, cy, x1, y1, n = 14) => Array.from({ length: n + 1 }, (_, i) => {
  const t = i / n, u = 1 - t; return [u * u * x0 + 2 * u * t * cx + t * t * x1, u * u * y0 + 2 * u * t * cy + t * t * y1];
});
const polyD = (px, py, pts) => { let d = 1e9; for (let i = 1; i < pts.length; i++) d = Math.min(d, segD(px, py, ...pts[i - 1], ...pts[i])); return d; };
const pill = (px, py, c, y0, h, w = 18) => segD(px, py, c, y0 + w / 2, c, y0 + h - w / 2) - w / 2;

// faces as SDFs: { d(x,y,t) → distance, color }
const both = (f) => (x, y, t) => Math.min(f(x, y, EYE_L, t), f(x, y, EYE_R, t));
const ARC_UP = [EYE_L, EYE_R].map((c) => quadPts(c - 12, 179, c, 157, c + 12, 179));
const ARC_DN = [EYE_L, EYE_R].map((c) => quadPts(c - 12, 170, c, 182, c + 12, 170));
const FACES = {
  idle:     { color: C.eye, blink: true, d: both((x, y, c) => pill(x, y, c, 155, 34)) },
  happy:    { color: C.eye, d: (x, y) => Math.min(polyD(x, y, ARC_UP[0]), polyD(x, y, ARC_UP[1])) - 3 },
  sleepy:   { color: C.eye, d: (x, y) => Math.min(polyD(x, y, ARC_DN[0]), polyD(x, y, ARC_DN[1])) - 2.3 },
  thinking: { color: C.eye, blink: true, d: both((x, y, c) => pill(x, y, c + 3, 150, 30)) },
  wow:      { color: C.eye, blink: true, d: both((x, y, c) => Math.abs(Math.hypot(x - c, y - EYE_Y) - 9.5) - 2.6) },
  working:  { color: C.eye, d: (x, y, t) => Math.min(...[140, 160, 180].map((dx, i) =>
                Math.hypot(x - dx, y - (EYE_Y - Math.max(0, Math.sin(t * 7 - i * 0.9)) * 6)) - 5.5)) },
  done:     { color: C.green, d: both((x, y, c) => polyD(x, y, [[c - 9, EYE_Y], [c - 3, EYE_Y + 7], [c + 10, EYE_Y - 7]]) - 2.6) },
  error:    { color: C.red, d: both((x, y, c) => Math.min(segD(x, y, c - 8, EYE_Y - 8, c + 8, EYE_Y + 8), segD(x, y, c + 8, EYE_Y - 8, c - 8, EYE_Y + 8)) - 2.6) },
  love:     { color: C.pink, d: both((x, y, c) => {       // heart curve (x²+y²−1)³ − x²y³ ≤ 0, as a rough distance
                const u = (x - c) / 11, v = -(y - EYE_Y - 1) / 11, f = (u * u + v * v - 1) ** 3 - u * u * v ** 3;
                return f * 6; }) },
};

// ---------------------------------------------------------------- physics (same springs as mascot.js)
class Spring {
  constructor(v, k = 220, c = 16) { this.v = v; this.t = v; this.vel = 0; this.k = k; this.c = c; }
  step(dt) { this.vel += (-this.k * (this.v - this.t) - this.c * this.vel) * dt; this.v += this.vel * dt; }
}
const S = { x: new Spring(0, 160, 14), rot: new Spring(0, 200, 16), sx: new Spring(1, 320, 9), sy: new Spring(1, 320, 9), pitch: new Spring(0, 420, 22) };
const G = 2600;
let y = 0, vy = 0, air = false, clock = 0, timers = [];
let face = 'sleepy', base = 'idle', state = 'sleep', sleeping = true, nextBlink = 2, blinkT0 = -9;
let greeting = true;
let danceUntil = 0, danceT0 = 0, shakeUntil = 0, bubble = null, label = 'waking up…', online = false;
const later = (s, fn) => timers.push({ at: clock + s, fn });

function hop(h = 55, sq = 0.14) {   // 55 not 90: the terminal canvas has less headroom
  S.sx.t = 1 + sq; S.sy.t = 1 - sq;
  later(0.11, () => { vy = -Math.sqrt(2 * G * h); air = true; S.sx.t = 1 - sq * 0.35; S.sy.t = 1 + sq * 0.45; later(0.14, () => { S.sx.t = 1; S.sy.t = 1; }); });
}
const tempFace = (f, s) => { face = f; later(s, () => { face = base; }); };
function setState(s) {
  timers = []; state = s; sleeping = s === 'sleep';
  const f = { idle: 'idle', thinking: 'thinking', working: 'working', done: 'done', error: 'error', attention: 'wow', sleep: 'sleepy' }[s] || 'idle';
  face = f; base = sleeping ? 'idle' : f;
  if (s === 'done') { hop(60); later(2.6, () => setState('idle')); }
  if (s === 'error') shakeUntil = clock + 0.45;
  if (s === 'attention') for (let i = 0; i < 2; i++) { later(i * 0.38, () => { S.pitch.t = 10; }); later(i * 0.38 + 0.19, () => { S.pitch.t = 0; }); }
}
const say = (text, s = 2.4) => { bubble = { text, until: clock + s }; };

function physics(dt) {
  const n = Math.max(1, Math.ceil(dt * 240)), h = dt / n;   // fixed ~4 ms substeps, however long the frame took
  for (let k = 0; k < n; k++) {
    clock += h;
    const due = timers.filter((t) => t.at <= clock); if (due.length) { timers = timers.filter((t) => t.at > clock); due.forEach((t) => t.fn()); }
    if (air) { vy += G * h; y += vy * h; if (vy > 0 && y >= 0) { y = 0; vy = 0; air = false; S.sx.v = 1.14; S.sy.v = 0.86; S.sx.t = S.sy.t = 1; } }
    if (clock < danceUntil) { const p = clock - danceT0, e = Math.min(1, p / 0.25, (danceUntil - clock) / 0.3);
      S.x.t = 30 * Math.sin(2 * Math.PI * p) * e; S.rot.t = 12 * Math.sin(2 * Math.PI * p) * e;
      if (Math.floor(p / 0.5) !== Math.floor((p - h) / 0.5)) { S.sy.v = 0.93; S.sx.v = 1.05; } }
    else if (danceUntil) { S.x.t = 0; S.rot.t = 0; danceUntil = 0; }
    if (clock < shakeUntil) S.x.t = Math.sin(clock * 60) * 7; else if (shakeUntil) { S.x.t = 0; shakeUntil = 0; }
    for (const s of Object.values(S)) s.step(h);
  }
}

// ---------------------------------------------------------------- scene: colour of one sample point
function sample(wx, wy, F) {
  // shadow lives in world space (doesn't hop)
  let out = null;
  const lift = Math.min(1, -y / 120), rx = 86 * (1 - lift * 0.45);
  const sv = ((wx - 160 - S.x.v) / rx) ** 2 + ((wy - 316) / 11) ** 2;
  if (sv < 1) out = [LIGHT ? [24, 24, 27] : [70, 70, 78], 0.28 * (1 - lift * 0.6) * (1 - sv)];

  // undo the rig transform: translate → rotate about centre → squash about the feet
  let px = wx - S.x.v, py = wy - y;
  const r = (-F.rot * Math.PI) / 180, cr = Math.cos(r), sr = Math.sin(r);
  [px, py] = [CX + (px - CX) * cr - (py - CY) * sr, CY + (px - CX) * sr + (py - CY) * cr];
  px = CX + (px - CX) / F.sx; py = FOOT + (py - FOOT) / F.sy;

  const layers = [];
  // antenna
  if (segD(px, py, 160, 86, 163, 44) < 2.4) layers.push([C.stem, 1]);
  const dh = Math.hypot(px - 163, py - 38), haloR = 12 + 6 * F.glow;
  if (dh < haloR) layers.push([C.ball, (1 - dh / haloR) * (0.25 + 0.4 * F.glow) * (sleeping ? 0.35 : 1)]);
  if (dh < 9.5) { const t = clamp(Math.hypot(px - 159, py - 34) / 14); layers.push([t < 0.45 ? mix(C.ballHi, C.ball, t / 0.45) : mix(C.ball, C.ballLo, (t - 0.45) / 0.55), 1]); }
  // side bolts
  for (const bx of [CX - A - 4, CX + A + 4]) if (Math.hypot(px - bx, py - CY - 6) < 13) layers.push([mix([244, 244, 245], C.bolt, clamp((py - CY + 7) / 20)), 1]);
  // body: superellipse |x/a|^n + |y/b|^n ≤ 1, lit from the top-left
  const v = Math.abs((px - CX) / A) ** N + Math.abs((py - CY) / B) ** N;
  if (v <= 1) {
    const t = clamp(Math.hypot((px - CX + 0.2 * A) / A, (py - CY + 0.45 * B) / B) / 1.5);
    let col = t < 0.55 ? mix([255, 255, 255], [246, 246, 247], t / 0.55) : mix([246, 246, 247], [212, 212, 216], (t - 0.55) / 0.45);
    if (v > 0.9) col = mix(col, [205, 205, 210], (v - 0.9) * 6);
    layers.push([col, 1]);
    // visor (pill, rx 39) slides down when nodding
    const vy2 = py - F.pitch * 0.9, vd = segD(px, vy2, 111, 172, 209, 172) - 39;
    if (vd <= 0) {
      layers.push([mix(C.visorTop, C.visorBot, clamp((vy2 - 133) / 78)), 1]);
      if (px > 96 && px < 192 && vy2 > 140 && vy2 < 147) layers.push([[255, 255, 255], 0.13]);
      // eyes: blink squashes them vertically around the eye line
      const ey = EYE_Y + (vy2 - EYE_Y) / F.blink, fd = FACES[F.face].d(px, ey, clock);
      if (fd <= 0) layers.push([FACES[F.face].color, 1]);
      else if (fd < 6) layers.push([FACES[F.face].color, 0.3 * (1 - fd / 6)]);  // glow
    }
  }
  // composite bottom → top
  let col = out ? out[0] : [0, 0, 0], a = out ? out[1] : 0;
  for (const [c, al] of layers) { col = a > 0 ? mix(col, c, al) : c; a = a + al * (1 - a); }
  return [col, a];
}

// ---------------------------------------------------------------- frame → ANSI
const ESC = '\x1b[';
const fg = (c) => `${ESC}38;2;${c[0] | 0};${c[1] | 0};${c[2] | 0}m`;
const bgc = (c) => `${ESC}48;2;${c[0] | 0};${c[1] | 0};${c[2] | 0}m`;
const STATE_COL = { idle: [75, 107, 251], thinking: C.pink, working: [255, 138, 31], done: C.green, error: C.red, attention: C.gold, sleep: [113, 113, 122] };

function render(cols, rows, now) {
  const W = Math.max(16, Math.min(56, cols - 2, Math.floor(((rows - 4) * 2 * VIEW.w) / VIEW.h)));
  const H = Math.round((W * VIEW.h) / VIEW.w / 2) * 2, SS = Number(process.env.MILO_SS || 2);
  // per-frame inputs
  const bp = (now - blinkT0) / 0.18;
  if (!sleeping && FACES[face].blink && now >= nextBlink) { blinkT0 = now; nextBlink = now + 2; }
  const br = (sleeping ? 0.03 : 0.012) * Math.sin(2 * Math.PI * 0.5 * now);      // breathe(scale .03, rate .5)
  const F = { rot: S.rot.v, sx: S.sx.v * (1 - br * 0.4), sy: S.sy.v * (1 + br), pitch: S.pitch.v, face,
              blink: !sleeping && FACES[face].blink && bp >= 0 && bp <= 1 ? Math.max(0.1, 1 - 0.9 * Math.sin(Math.PI * bp)) : 1,
              glow: 0.5 + 0.5 * Math.sin(2 * Math.PI * (face === 'working' ? 2 : 1) * now) };
  const px = new Array(W * H);
  for (let j = 0; j < H; j++) for (let i = 0; i < W; i++) {
    let r = 0, g = 0, b = 0, a = 0;
    for (let sj = 0; sj < SS; sj++) for (let si = 0; si < SS; si++) {
      const [c, al] = sample(VIEW.x0 + ((i + (si + 0.5) / SS) / W) * VIEW.w, VIEW.y0 + ((j + (sj + 0.5) / SS) / H) * VIEW.h, F);
      r += c[0] * al; g += c[1] * al; b += c[2] * al; a += al;
    }
    const n = SS * SS;
    px[j * W + i] = a / n < 0.06 ? null : mix(BG, [r / a, g / a, b / a], clamp(a / n));
  }
  // text overlays in cell coordinates: speech bubble, thinking dots, Zz
  const toCell = (sx, sy) => [Math.round(((sx - VIEW.x0) / VIEW.w) * W), Math.round(((sy - VIEW.y0) / VIEW.h) * H / 2)];
  const over = new Map();
  const put = (cx, cy, text, color, bg) => [...text].forEach((ch, k) => { if (cx + k >= 0 && cx + k < W && cy >= 0) over.set(cy * W + cx + k, { ch, color, bg }); });
  if (bubble && clock < bubble.until) { const [cx, cy] = toCell(236, 16); const t = ` ${bubble.text} `; put(Math.min(W - t.length, cx - (t.length >> 1)), cy, t, [255, 255, 255], [18, 18, 20]); }
  if (state === 'thinking') { const [cx, cy] = toCell(262, 52); for (let k = 0; k < 3; k++) put(cx + k, cy, '•', mix(BG, LIGHT ? [24, 24, 27] : [230, 230, 235], 0.3 + 0.7 * Math.max(0, Math.sin(now * 5 - k * 0.8)))); }
  if (sleeping) for (let k = 0; k < 3; k++) { const p = ((now / 3 + k / 3) % 1); const [cx, cy] = toCell(232 + p * 30 + Math.sin(p * 6) * 6, 90 - p * 70); put(cx, cy, k % 2 ? 'Z' : 'z', mix(BG, [91, 124, 250], 1 - p)); }

  const pad = ' '.repeat(Math.max(0, (cols - W) >> 1));
  let s = `${ESC}H`;
  for (let r = 0; r < H / 2; r++) {
    s += pad;
    for (let i = 0; i < W; i++) {
      const o = over.get(r * W + i);
      if (o) { s += (o.bg ? bgc(o.bg) : (px[r * 2 * W + i] ? bgc(px[r * 2 * W + i]) : `${ESC}49m`)) + fg(o.color) + o.ch; continue; }
      const t = px[r * 2 * W + i], b = px[(r * 2 + 1) * W + i];
      if (!t && !b) s += `${ESC}0m `;
      else if (t && b) s += fg(t) + bgc(b) + '▀';
      else if (t) s += `${ESC}49m` + fg(t) + '▀';
      else s += `${ESC}49m` + fg(b) + '▄';
    }
    s += `${ESC}0m${ESC}K\n`;
  }
  const status = `● ${label}`, hint = online ? 'h hop · d dance · s sleep · q quit' : `bridge offline · retrying 127.0.0.1:${PORT}`;
  s += `${ESC}K\n` + ' '.repeat(Math.max(0, (cols - status.length) >> 1)) + fg(STATE_COL[state] || [150, 150, 150]) + '● ' + `${ESC}0m` + label + `${ESC}K\n`;
  s += ' '.repeat(Math.max(0, (cols - hint.length) >> 1)) + `${ESC}2m${hint}${ESC}0m${ESC}K${ESC}J`;
  return s;
}

// ---------------------------------------------------------------- bridge connection (SSE)
function connect() {
  const req = http.get({ host: '127.0.0.1', port: PORT, path: '/events' }, (res) => {
    online = true; let buf = '';
    res.setEncoding('utf8');
    res.on('data', (chunk) => {
      buf += chunk; let i;
      while ((i = buf.indexOf('\n\n')) >= 0) {
        const block = buf.slice(0, i); buf = buf.slice(i + 2);
        const data = block.split('\n').find((l) => l.startsWith('data: '));
        if (!data) continue;
        try {
          const m = JSON.parse(data.slice(6));
          label = String(m.label ?? '').slice(0, 40);
          if (greeting && (m.state === 'idle' || m.state === 'sleep')) continue;   // don't interrupt hello
          if (m.state !== state || m.state === 'done' || m.state === 'error') setState(m.state);
        } catch { /* ignore malformed frame */ }
      }
    });
    res.on('end', retry);
  });
  req.on('error', retry);
}
let retrying = false;
function retry() { online = false; if (retrying) return; retrying = true; setTimeout(() => { retrying = false; connect(); }, 2000); }

// ---------------------------------------------------------------- main
if (process.env.MILO_BENCH) {                 // node milo-term.mjs with MILO_BENCH=1 → frame timing, no TTY needed
  for (const f of ['idle', 'happy', 'working']) {
    face = f; sleeping = false; const t0 = performance.now();
    for (let i = 0; i < 20; i++) render(Number(process.env.COLS || 120), Number(process.env.ROWS || 40), i / 30);
    console.log(f.padEnd(8), ((performance.now() - t0) / 20).toFixed(1), 'ms/frame');
  }
  process.exit(0);
}
const out = process.stdout;
if (!out.isTTY) { console.error('milo-term needs an interactive terminal.'); process.exit(1); }
const restore = () => out.write(`${ESC}0m${ESC}?25h${ESC}?1049l`);
process.on('exit', restore);
for (const sig of ['SIGINT', 'SIGTERM']) process.on(sig, () => process.exit(0));
out.write(`${ESC}?1049h${ESC}?25l${ESC}2J`);     // alternate screen, hide cursor

// run the bridge here too, unless one is already running (then we just join it)
if (!flag('--no-server')) {
  try { const srv = await import('./server.mjs'); srv.setLogger(() => {}); await srv.start(); } catch { /* fine: view-only */ }
}
connect();

// wake-up greeting: asleep → eyes pop open → hop + "hi!"
setState('sleep'); label = 'waking up…';
// Each step is scheduled from the previous one: setState() clears pending timers,
// so queuing all three up front would let step 1 cancel steps 2 and 3.
later(1.4, () => {
  setState('idle'); face = 'wow';
  later(0.55, () => {
    hop(); tempFace('happy', 1.1); say(NAME ? `hi ${NAME}!` : 'hi!');
    label = online ? 'watching Claude Code' : 'idle';
    later(0.65, () => { greeting = false; });
  });
});

if (process.stdin.isTTY) {
  process.stdin.setRawMode(true); process.stdin.resume(); process.stdin.setEncoding('utf8');
  process.stdin.on('data', (k) => {
    if (k === 'q' || k === '\u0003') process.exit(0);
    if (k === 'h' || k === ' ') { if (sleeping) setState('idle'); hop(); tempFace('happy', 1.1); }
    if (k === 'd') { if (sleeping) setState('idle'); danceT0 = clock; danceUntil = clock + 2.6; tempFace('happy', 2.8); }
    if (k === 's') setState('sleep');
    if (k === 'l') { tempFace('love', 1.5); hop(40); }
  });
}

let last = performance.now();
setInterval(() => {
  const now = performance.now(), dt = Math.min(0.25, (now - last) / 1000); last = now;   // real elapsed time: slow frames don't slow Milo down
  physics(dt);
  out.write(render(out.columns || 80, out.rows || 30, now / 1000));
}, 1000 / 30);
