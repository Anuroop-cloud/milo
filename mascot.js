/*!
 * mascot.js — a code-only robot mascot. Pure SVG + JS, zero images, zero deps.
 *
 * Design numbers:
 *   body   superellipse |x/a|^n + |y/b|^n = 1, n = 3.2, 2a = 220, 2b = 184
 *   visor  rx 39      side bolt r 13
 *   hop(height: 90, squash: .14)   rotate(360, ease: inOut)
 *   squish(x: 1.18, y: .84)        nod(angle: 10, times: 2)
 *   dance(sway: 30, tilt: 12)      breathe(scale: .03, rate: .5)
 *   blink every 2 s for 0.18 s     antenna pulse 1 Hz     squash on every landing
 *
 * Usage:
 *   const bot = Mascot.create(document.getElementById('slot'), { size: 280 });
 *   bot.face('happy'); bot.outfit('crown'); bot.play('hop'); bot.state('thinking');
 */
(function (global) {
  'use strict';
  const NS = 'http://www.w3.org/2000/svg';
  let uid = 0;

  // ---------- geometry ----------
  const CX = 160, CY = 175;          // body centre (viewBox 320 x 340)
  const A = 110, B = 92;             // semi-axes → 220 x 184
  const FOOT = CY + B;               // squash pivot: the bottom of the body
  const EYE_L = 132, EYE_R = 188, EYE_Y = 172;
  const EYE = '#eaf6ff';

  /** Superellipse as an SVG path. n=2 is an ellipse; n→∞ approaches a rectangle. */
  function superellipse(cx, cy, a, b, n, steps = 160) {
    const e = 2 / n;
    let d = '';
    for (let i = 0; i < steps; i++) {
      const t = (i / steps) * Math.PI * 2;
      const c = Math.cos(t), s = Math.sin(t);
      const x = cx + a * Math.sign(c) * Math.pow(Math.abs(c), e);
      const y = cy + b * Math.sign(s) * Math.pow(Math.abs(s), e);
      d += (i ? 'L' : 'M') + x.toFixed(2) + ' ' + y.toFixed(2);
    }
    return d + 'Z';
  }

  // ---------- faces: "each mood is just a new pair of eye shapes" ----------
  const both = (fn) => fn(EYE_L, 1) + fn(EYE_R, -1);
  const pill = (c, y = 155, h = 34, w = 18) =>
    `<rect x="${c - w / 2}" y="${y}" width="${w}" height="${h}" rx="${w / 2}" fill="${EYE}"/>`;
  const arc = (c, up = true, sw = 6) =>
    `<path d="M${c - 12} ${up ? 179 : 170} Q${c} ${up ? 157 : 182} ${c + 12} ${up ? 179 : 170}" fill="none" stroke="${EYE}" stroke-width="${sw}" stroke-linecap="round"/>`;
  const heart = (c) =>
    `<path transform="translate(${c} ${EYE_Y}) scale(1.05)" d="M0 9 C-14 0 -12 -11 -5.5 -11 C-2.5 -11 -.8 -9 0 -7 C.8 -9 2.5 -11 5.5 -11 C12 -11 14 0 0 9Z" fill="#ff5c8a"/>`;
  const star = (c) => {
    let p = '';
    for (let i = 0; i < 10; i++) {
      const r = i % 2 ? 5.2 : 12.5, t = -Math.PI / 2 + (i * Math.PI) / 5;
      p += (i ? 'L' : 'M') + (c + r * Math.cos(t)).toFixed(2) + ' ' + (EYE_Y + r * Math.sin(t)).toFixed(2);
    }
    return `<path d="${p}Z" fill="#ffc531" stroke="#ffc531" stroke-width="2" stroke-linejoin="round"/>`;
  };
  const spiral = (c) => {
    let p = '';
    for (let i = 0; i <= 60; i++) {
      const t = i * 0.3, r = 1 + t * 1.05;
      p += (i ? 'L' : 'M') + (c + r * Math.cos(t)).toFixed(2) + ' ' + (EYE_Y + r * Math.sin(t)).toFixed(2);
    }
    return `<path d="${p}" fill="none" stroke="${EYE}" stroke-width="2.6" stroke-linecap="round"/>`;
  };

  const FACES = {
    idle:       { blink: true,  svg: both((c) => pill(c)) },
    happy:      { blink: false, svg: both((c) => arc(c, true)) },
    love:       { blink: true,  svg: both(heart) },
    wow:        { blink: true,  svg: both((c) => `<circle cx="${c}" cy="${EYE_Y}" r="9.5" fill="none" stroke="${EYE}" stroke-width="5"/>`) },
    sleepy:     { blink: false, svg: both((c) => arc(c, false, 4.5)) },
    thinking:   { blink: true,  svg: both((c) => pill(c + 3, 150, 30)) },
    error:      { blink: false, svg: both((c) => `<path d="M${c - 8} ${EYE_Y - 8}L${c + 8} ${EYE_Y + 8}M${c + 8} ${EYE_Y - 8}L${c - 8} ${EYE_Y + 8}" stroke="#ff5a4f" stroke-width="5" stroke-linecap="round"/>`) },
    dizzy:      { blink: false, svg: both(spiral) },
    angry:      { blink: false, svg: both((c, side) => `<path d="M${c - 10} ${side > 0 ? 158 : 166}L${c + 10} ${side > 0 ? 166 : 158}L${c + 10} 186Q${c + 10} 189 ${c + 7} 189L${c - 7} 189Q${c - 10} 189 ${c - 10} 186Z" fill="${EYE}" stroke="${EYE}" stroke-width="3" stroke-linejoin="round"/>`) },
    wink:       { blink: false, svg: arc(EYE_L, true) + pill(EYE_R) },
    starstruck: { blink: false, svg: both(star) },
    working:    { blink: false, svg: [140, 160, 180].map((x, i) => `<circle class="dot" data-i="${i}" cx="${x}" cy="${EYE_Y}" r="5.5" fill="${EYE}"/>`).join('') },
    done:       { blink: false, svg: both((c) => `<path d="M${c - 9} ${EYE_Y}L${c - 3} ${EYE_Y + 7}L${c + 10} ${EYE_Y - 7}" fill="none" stroke="#3ddc84" stroke-width="5" stroke-linecap="round" stroke-linejoin="round"/>`) },
    sad:        { blink: true,  svg: both((c) => pill(c, 160, 26) + `<path d="M${c + 6} 188 q3 5 0 8 q-3 -3 0 -8Z" fill="#8cc8ff"/>`) },
    meh:        { blink: false, svg: both((c) => `<rect x="${c - 11}" y="${EYE_Y - 2}" width="22" height="4" rx="2" fill="${EYE}" opacity=".16"/>`) },
    focus:      { blink: false, svg: both((c) => `<rect x="${c - 11}" y="${EYE_Y - 3.5}" width="22" height="7" rx="3.5" fill="${EYE}"/>`) },
  };

  // ---------- outfits: "every hat is a few lines of SVG" ----------
  // hideAntenna: hats sit where the antenna is; headphones go around it.
  const OUTFITS = {
    none: { hideAntenna: false, svg: '' },
    party: {
      hideAntenna: true,
      svg: `<clipPath id="§party"><path d="M124 96 L166 14 L198 96 Q161 104 124 96Z"/></clipPath>
        <path d="M124 96 L166 14 L198 96 Q161 104 124 96Z" fill="#ff8a1f"/>
        <g clip-path="url(#§party)" fill="#4b6bfb"><path d="M100 46 L230 34 L230 48 L100 60Z"/><path d="M100 76 L230 64 L230 80 L100 92Z"/></g>
        <circle cx="166" cy="14" r="9" fill="#ffc531"/>`,
    },
    gradcap: {
      hideAntenna: true,
      svg: `<path d="M120 70 L200 70 L198 94 Q160 100 122 94Z" fill="#17171a"/>
        <path d="M74 62 L160 44 L246 62 L160 76Z" fill="#232327"/>
        <path d="M160 58 L214 62 L214 84" fill="none" stroke="#ff8a1f" stroke-width="3" stroke-linecap="round"/>
        <circle cx="160" cy="58" r="4" fill="#ff8a1f"/><rect x="209" y="80" width="10" height="16" rx="3" fill="#ff8a1f"/>`,
    },
    headphones: {
      hideAntenna: false,
      svg: `<path d="M56 186 C50 84 106 56 160 56 C214 56 270 84 264 186" fill="none" stroke="#17171a" stroke-width="10" stroke-linecap="round"/>
        <rect x="40" y="156" width="28" height="62" rx="10" fill="#17171a"/><rect x="48" y="166" width="7" height="42" rx="3.5" fill="#ff8a1f"/>
        <rect x="252" y="156" width="28" height="62" rx="10" fill="#17171a"/><rect x="265" y="166" width="7" height="42" rx="3.5" fill="#ff8a1f"/>`,
    },
    crown: {
      hideAntenna: true,
      svg: `<path d="M118 96 L114 50 L138 72 L160 42 L182 72 L206 50 L202 96Z" fill="#ffc531" stroke="#e8a412" stroke-width="3.5" stroke-linejoin="round"/>
        <circle cx="160" cy="80" r="6" fill="#ff5c8a"/><circle cx="136" cy="84" r="4" fill="#4b6bfb"/><circle cx="184" cy="84" r="4" fill="#4b6bfb"/>`,
    },
    beanie: {
      hideAntenna: true,
      svg: `<circle cx="160" cy="44" r="17" fill="#fff" stroke="#e4e4e7" stroke-width="2"/>
        <path d="M68 112 C68 52 252 52 252 112Z" fill="#2f5bf0"/>
        <g stroke="#6f8dff" stroke-width="3" stroke-linecap="round"><path d="M100 104V76"/><path d="M130 104V64"/><path d="M160 104V60"/><path d="M190 104V64"/><path d="M220 104V76"/></g>
        <rect x="56" y="100" width="208" height="26" rx="13" fill="#3e68f5"/>`,
    },
    chef: {
      hideAntenna: true,
      svg: `<g fill="#fff" stroke="#d6d6da" stroke-width="2.5">
          <circle cx="118" cy="62" r="26"/><circle cx="202" cy="62" r="26"/><circle cx="160" cy="44" r="34"/>
          <rect x="106" y="62" width="108" height="40" fill="#fff" stroke="none"/>
          <path d="M106 66 V102 M214 66 V102" fill="none"/>
          <rect x="98" y="84" width="124" height="26" rx="5"/></g>`,
    },
  };

  // ---------- spring physics ----------
  // Damped harmonic oscillator integrated with semi-implicit Euler.
  // k = stiffness (how hard it pulls to target), c = damping (how fast it settles).
  class Spring {
    constructor(v, k = 220, c = 16) { this.v = v; this.t = v; this.vel = 0; this.k = k; this.c = c; }
    step(dt) { this.vel += (-this.k * (this.v - this.t) - this.c * this.vel) * dt; this.v += this.vel * dt; }
    snap(v) { this.v = this.t = v; this.vel = 0; }
  }
  const easeInOut = (p) => (p < 0.5 ? 4 * p * p * p : 1 - Math.pow(-2 * p + 2, 3) / 2);

  // One shared ticker for every mascot on the page; offscreen mascots don't tick.
  const live = new Set();
  let raf = 0, last = 0;
  function tick(now) {
    const dt = Math.min(0.05, (now - last) / 1000 || 0.016);
    last = now;
    for (const m of live) if (m._visible) m._update(dt, now / 1000);
    raf = live.size ? requestAnimationFrame(tick) : 0;
  }
  function start(m) { live.add(m); if (!raf) { last = performance.now(); raf = requestAnimationFrame(tick); } }

  const GRAVITY = 2600; // viewBox px / s²

  function create(host, opts = {}) {
    const id = 'm' + ++uid;
    const o = Object.assign({ size: 240, face: 'idle', outfit: 'none', n: 3.2, shadow: true, autoIdleMs: 2600 }, opts);
    const svgSrc = `
<svg xmlns="${NS}" viewBox="0 0 320 340" width="${o.size}" height="${(o.size * 340) / 320}" role="img" aria-label="robot mascot" style="overflow:visible;display:block">
  <defs>
    <radialGradient id="${id}body" cx="40%" cy="28%" r="80%">
      <stop offset="0" stop-color="#ffffff"/><stop offset=".55" stop-color="#f6f6f7"/><stop offset=".85" stop-color="#e4e4e7"/><stop offset="1" stop-color="#d4d4d8"/>
    </radialGradient>
    <linearGradient id="${id}visor" x1="0" y1="0" x2="0" y2="1"><stop offset="0" stop-color="#2a2b31"/><stop offset=".35" stop-color="#121216"/><stop offset="1" stop-color="#050506"/></linearGradient>
    <radialGradient id="${id}ball" cx="35%" cy="30%" r="75%"><stop offset="0" stop-color="#ffb27a"/><stop offset=".45" stop-color="#ff7a1a"/><stop offset="1" stop-color="#d4520a"/></radialGradient>
    <radialGradient id="${id}bolt" cx="40%" cy="35%" r="70%"><stop offset="0" stop-color="#f4f4f5"/><stop offset="1" stop-color="#b8b8be"/></radialGradient>
    <filter id="${id}glow" x="-50%" y="-50%" width="200%" height="200%"><feGaussianBlur stdDeviation="2.4" result="b"/><feMerge><feMergeNode in="b"/><feMergeNode in="b"/><feMergeNode in="SourceGraphic"/></feMerge></filter>
    <filter id="${id}soft" x="-50%" y="-200%" width="200%" height="500%"><feGaussianBlur stdDeviation="7"/></filter>
    <filter id="${id}halo" x="-100%" y="-100%" width="300%" height="300%"><feGaussianBlur stdDeviation="4"/></filter>
    <filter id="${id}drop" x="-20%" y="-20%" width="140%" height="150%"><feDropShadow dx="0" dy="6" stdDeviation="7" flood-color="#000" flood-opacity=".10"/></filter>
  </defs>
  <ellipse class="shadow" cx="160" cy="316" rx="86" ry="9" fill="#18181b" opacity=".22" filter="url(#${id}soft)"/>
  <g class="spin">
   <g class="squash">
    <g class="antenna">
      <path d="M160 86 L163 44" stroke="#c4c4ca" stroke-width="4.5" stroke-linecap="round"/>
      <circle class="halo" cx="163" cy="38" r="15" fill="#ff7a1a" opacity=".35" filter="url(#${id}halo)"/>
      <circle class="ball" cx="163" cy="38" r="9.5" fill="url(#${id}ball)"/>
      <circle cx="160" cy="35" r="2.6" fill="#fff" opacity=".7"/>
    </g>
    <circle cx="${CX - A - 4}" cy="${CY + 6}" r="13" fill="url(#${id}bolt)"/><circle cx="${CX - A - 6}" cy="${CY + 6}" r="4.5" fill="#a1a1aa" opacity=".55"/>
    <circle cx="${CX + A + 4}" cy="${CY + 6}" r="13" fill="url(#${id}bolt)"/><circle cx="${CX + A + 6}" cy="${CY + 6}" r="4.5" fill="#a1a1aa" opacity=".55"/>
    <path class="body" fill="url(#${id}body)" filter="url(#${id}drop)"/>
    <path class="rim" fill="none" stroke="#ffffff" stroke-opacity=".9" stroke-width="2"/>
    <g class="visor">
      <rect x="72" y="133" width="176" height="78" rx="39" fill="url(#${id}visor)"/>
      <rect x="96" y="140" width="96" height="7" rx="3.5" fill="#fff" opacity=".13"/>
      <g class="face" filter="url(#${id}glow)"></g>
    </g>
    <g class="outfit"></g>
   </g>
  </g>
  <g class="fx" font-family="ui-sans-serif,system-ui,sans-serif" font-weight="800"></g>
</svg>`;
    host.innerHTML = svgSrc;
    const svg = host.firstElementChild;
    const $ = (s) => svg.querySelector(s);
    const el = {
      shadow: $('.shadow'), spin: $('.spin'), squash: $('.squash'), antenna: $('.antenna'),
      halo: $('.halo'), ball: $('.ball'), body: $('.body'), rim: $('.rim'), visor: $('.visor'),
      face: $('.face'), outfit: $('.outfit'), fx: $('.fx'),
    };

    // physical state
    const S = {
      x: new Spring(0, 160, 14), rot: new Spring(0, 200, 16),
      sx: new Spring(1, 320, 9), sy: new Spring(1, 320, 9),   // low damping → jelly wobble
      pitch: new Spring(0, 420, 22), hatY: new Spring(0, 260, 10), hatRot: new Spring(0, 140, 9),
    };
    let y = 0, vy = 0, airborne = false, hopSquash = 0.14;
    let spinTween = null, danceUntil = 0, danceT0 = 0, lastBeat = -1;
    let sleeping = false, breatheAmp = 0.012, nextBlink = 0, blinkT0 = -1;
    let faceName = 'idle', baseFace = 'idle', outfitName = 'none', stateName = 'idle';
    let timers = [], clock = 0, shakeUntil = 0;
    const zs = [];

    const api = {};
    function later(ms, fn) { timers.push({ at: clock + ms / 1000, fn }); }
    function clearTimers() { timers = []; }

    function setShape(n) {
      o.n = n;
      const d = superellipse(CX, CY, A, B, n);
      el.body.setAttribute('d', d);
      el.rim.setAttribute('d', superellipse(CX, CY, A - 1.5, B - 1.5, n));
    }

    function setFace(name, { temp = false } = {}) {
      if (!FACES[name]) throw new Error('unknown face: ' + name + ' (try ' + Object.keys(FACES).join(', ') + ')');
      if (!temp) baseFace = name;
      if (name === faceName && el.face.childNodes.length) return api;
      faceName = name;
      el.face.innerHTML = FACES[name].svg;
      return api;
    }

    function setOutfit(name) {
      if (!OUTFITS[name]) throw new Error('unknown outfit: ' + name);
      outfitName = name;
      el.outfit.innerHTML = OUTFITS[name].svg.replace(/§/g, id);
      el.antenna.style.display = OUTFITS[name].hideAntenna ? 'none' : '';
      S.hatY.v = -26; S.hatY.vel = 0;           // drop the hat on with a little bounce
      return api;
    }

    function wake() {
      if (!sleeping) return;
      sleeping = false; breatheAmp = 0.012;
      for (const z of zs) z.node.remove();
      zs.length = 0;
      setFace(baseFace, { temp: true });
    }

    // ---- motions ----
    const MOTIONS = {
      hop({ height = 90, squash = 0.14 } = {}) {
        hopSquash = squash;
        S.sx.t = 1 + squash; S.sy.t = 1 - squash;              // anticipation
        later(110, () => {
          vy = -Math.sqrt(2 * GRAVITY * height); airborne = true; // v0 = √(2gh) reaches exactly `height`
          S.sx.t = 1 - squash * 0.35; S.sy.t = 1 + squash * 0.45; // stretch on take-off
          later(140, () => { S.sx.t = 1; S.sy.t = 1; });
        });
      },
      spin({ deg = 360, ms = 900 } = {}) {
        spinTween = { from: 0, to: deg, t0: clock, dur: ms / 1000 };
        S.sx.t = 1.06; S.sy.t = 0.94; later(ms * 0.8, () => { S.sx.t = 1; S.sy.t = 1; });
      },
      squish({ x = 1.18, y: yy = 0.84 } = {}) {
        S.sx.t = x; S.sy.t = yy;
        later(260, () => { S.sx.t = 1; S.sy.t = 1; });          // release → underdamped wobble
      },
      nod({ angle = 10, times = 2 } = {}) {
        for (let i = 0; i < times; i++) {
          later(i * 380, () => { S.pitch.t = angle; });
          later(i * 380 + 190, () => { S.pitch.t = 0; });
        }
      },
      dance({ sway = 30, tilt = 12, ms = 2600 } = {}) {
        danceT0 = clock; danceUntil = clock + ms / 1000; lastBeat = -1;
        api._sway = sway; api._tilt = tilt;
      },
      shake() { shakeUntil = clock + 0.45; },
      sleep() {
        sleeping = true; breatheAmp = 0.03;
        setFace('sleepy', { temp: true });
      },
    };
    const MOTION_FACE = { hop: 'happy', spin: 'wow', squish: 'happy', dance: 'happy', nod: null, shake: null };

    function play(name, params, { face = true } = {}) {
      if (!MOTIONS[name]) throw new Error('unknown motion: ' + name);
      if (name !== 'sleep') wake();
      clearTimers();
      const f = face && MOTION_FACE[name];
      if (f) {
        setFace(f, { temp: true });
        const dur = name === 'dance' ? (params?.ms || 2600) + 200 : 1100;
        later(dur, () => setFace(baseFace, { temp: true }));
      }
      MOTIONS[name](params || {});   // `null` would bypass destructuring defaults
      return api;
    }

    // ---- Claude Code states: a tiny state machine ----
    const STATES = {
      idle:     () => { setFace('idle'); },
      thinking: () => { setFace('thinking'); },
      working:  () => { setFace('working'); },
      done:     () => { setFace('done'); MOTIONS.hop({ height: 60, squash: 0.14 });
                        if (o.autoIdleMs) later(o.autoIdleMs, () => setState('idle')); },
      error:    () => { setFace('error'); MOTIONS.shake(); },
      attention:() => { setFace('wow'); MOTIONS.nod({ angle: 10, times: 2 }); },
      sleep:    () => { play('sleep'); },
    };
    function setState(name) {
      if (!STATES[name]) throw new Error('unknown state: ' + name);
      if (name !== 'sleep') wake();
      clearTimers();
      stateName = name;
      STATES[name]();
      renderFx();
      if (o.onState) o.onState(name);
      return api;
    }

    function renderFx() {
      // thinking bubble "•••" lives outside the rig so it doesn't spin with the head
      el.fx.querySelectorAll('.think').forEach((n) => n.remove());
      if (stateName === 'thinking') {
        el.fx.insertAdjacentHTML('beforeend',
          [0, 1, 2].map((i) => `<circle class="think" data-i="${i}" cx="${258 + i * 11}" cy="56" r="3.6" fill="#18181b"/>`).join(''));
      }
    }

    // speech bubble, top-right of the head. textContent, never innerHTML: the text may come from outside.
    let sayTimer;
    function say(text, ms = 2200) {
      el.fx.querySelectorAll('.say').forEach((n) => n.remove());
      clearTimeout(sayTimer);
      if (!text) return api;
      const w = Math.max(46, String(text).length * 9.5 + 26);
      el.fx.insertAdjacentHTML('beforeend',
        `<g class="say"><rect x="${238 - w / 2}" y="2" width="${w}" height="32" rx="16" fill="#121214"/>` +
        `<path d="M214 30 L228 30 L206 46Z" fill="#121214"/>` +
        `<text x="238" y="23" text-anchor="middle" font-size="15" fill="#fff"></text></g>`);
      el.fx.querySelector('.say text').textContent = String(text);
      sayTimer = setTimeout(() => say(''), ms);
      return api;
    }

    // wake-up greeting: asleep → eyes pop open → hop + "hi!"
    function greet(text = 'hi!') {
      setState('sleep');
      setTimeout(() => { setState('idle'); setFace('wow', { temp: true }); }, 1400);
      setTimeout(() => { play('hop'); say(text); }, 1950);
      return api;
    }

    function spawnZ(t) {
      const node = document.createElementNS(NS, 'text');
      node.textContent = zs.length % 2 ? 'Z' : 'z';
      node.setAttribute('fill', '#5b7cfa');
      el.fx.appendChild(node);
      zs.push({ node, t0: t, x: 236 + Math.random() * 8, big: zs.length % 2 });
    }

    // ---- per-frame update ----
    api._update = (dt, now) => {
      // substep for stability with stiff springs
      const steps = Math.ceil(dt / (1 / 240));
      const h = dt / steps;
      for (let k = 0; k < steps; k++) {
        clock += h;
        // timers
        if (timers.length) {
          const due = timers.filter((t) => t.at <= clock);
          if (due.length) { timers = timers.filter((t) => t.at > clock); due.forEach((t) => t.fn()); }
        }
        // ballistic hop
        if (airborne) {
          vy += GRAVITY * h; y += vy * h;
          if (vy > 0 && y >= 0) {                     // landing → squash on every landing
            y = 0; airborne = false; vy = 0;
            S.sx.v = 1 + hopSquash; S.sy.v = 1 - hopSquash;
            S.sx.t = 1; S.sy.t = 1;
            S.hatY.vel += 260;                          // hat keeps falling a moment (secondary motion)
          }
        }
        // dance: sway + tilt on a 1 Hz cycle, small bounce every half-beat
        if (clock < danceUntil) {
          const p = clock - danceT0, w = 2 * Math.PI * 1.0;
          const env = Math.min(1, p / 0.25, (danceUntil - clock) / 0.3);
          S.x.t = api._sway * Math.sin(w * p) * env;
          S.rot.t = api._tilt * Math.sin(w * p) * env;
          const beat = Math.floor(p / 0.5);
          if (beat !== lastBeat) { lastBeat = beat; S.sy.v = 0.93; S.sx.v = 1.05; }
        } else if (danceUntil) { S.x.t = 0; S.rot.t = 0; danceUntil = 0; }
        // shake (error)
        if (clock < shakeUntil) S.x.t = Math.sin(clock * 60) * 7; else if (shakeUntil) { S.x.t = 0; shakeUntil = 0; }
        // secondary hat motion follows body tilt with lag
        S.hatRot.t = -S.rot.vel * 0.02;
        for (const s of Object.values(S)) s.step(h);
      }

      // spin tween overrides the rotation spring
      let rot = S.rot.v;
      if (spinTween) {
        const p = Math.min(1, (clock - spinTween.t0) / spinTween.dur);
        rot = spinTween.from + (spinTween.to - spinTween.from) * easeInOut(p);
        if (p >= 1) { spinTween = null; rot = 0; S.rot.snap(0); }
      }

      // breathing (always on, deeper while asleep): breathe(scale: .03, rate: .5)
      const br = breatheAmp * Math.sin(2 * Math.PI * 0.5 * now);
      const sx = S.sx.v * (1 - br * 0.4), sy = S.sy.v * (1 + br);

      el.spin.setAttribute('transform', `translate(${S.x.v.toFixed(2)} ${y.toFixed(2)}) rotate(${rot.toFixed(2)} ${CX} ${CY})`);
      el.squash.setAttribute('transform', `translate(${CX} ${FOOT}) scale(${sx.toFixed(4)} ${sy.toFixed(4)}) translate(${-CX} ${-FOOT})`);

      // nod: the visor slides down as the head pitches forward
      const pv = S.pitch.v;
      el.visor.setAttribute('transform', `translate(0 ${(pv * 0.9).toFixed(2)})`);
      el.outfit.setAttribute('transform', `translate(0 ${(S.hatY.v + pv * 0.3).toFixed(2)}) rotate(${S.hatRot.v.toFixed(2)} ${CX} 96)`);
      el.antenna.setAttribute('transform', `rotate(${(-pv * 0.8 + S.hatRot.v * 2).toFixed(2)} 160 86)`);

      // shadow shrinks and fades as he rises
      const lift = Math.min(1, -y / 120);
      el.shadow.setAttribute('transform', `translate(${S.x.v.toFixed(2)} 0) translate(160 316) scale(${(1 - lift * 0.45).toFixed(3)} 1) translate(-160 -316)`);
      el.shadow.setAttribute('opacity', (0.22 * (1 - lift * 0.6)).toFixed(3));

      // blink: every 2 s, 0.18 s long
      let eyeScale = 1;
      if (!sleeping && FACES[faceName].blink) {
        if (now >= nextBlink) { blinkT0 = now; nextBlink = now + 2; }
        const p = (now - blinkT0) / 0.18;
        if (p >= 0 && p <= 1) eyeScale = 1 - 0.9 * Math.sin(Math.PI * p);
      }
      el.face.setAttribute('transform', `translate(0 ${EYE_Y}) scale(1 ${eyeScale.toFixed(3)}) translate(0 ${-EYE_Y})`);

      // working dots bounce in sequence
      if (faceName === 'working') el.face.querySelectorAll('.dot').forEach((d) => {
        const i = +d.dataset.i; d.setAttribute('cy', (EYE_Y - Math.max(0, Math.sin(now * 7 - i * 0.9)) * 6).toFixed(2));
      });
      if (stateName === 'thinking') el.fx.querySelectorAll('.think').forEach((d) => {
        const i = +d.dataset.i; d.setAttribute('opacity', (0.25 + 0.75 * Math.max(0, Math.sin(now * 5 - i * 0.8))).toFixed(2));
      });

      // antenna glow: 1 Hz pulse (2 Hz while working, dim while asleep)
      const hz = faceName === 'working' ? 2 : 1;
      const g = 0.5 + 0.5 * Math.sin(2 * Math.PI * hz * now);
      const dim = sleeping ? 0.35 : 1;
      el.halo.setAttribute('r', (12 + 6 * g).toFixed(2));
      el.halo.setAttribute('opacity', ((0.18 + 0.35 * g) * dim).toFixed(3));

      // sleep Zz float up and fade
      if (sleeping) {
        if (!zs.length || now - zs[zs.length - 1].t0 > 1.1) spawnZ(now);
        for (let i = zs.length - 1; i >= 0; i--) {
          const z = zs[i], p = (now - z.t0) / 3;
          if (p > 1) { z.node.remove(); zs.splice(i, 1); continue; }
          z.node.setAttribute('x', (z.x + Math.sin(p * 6) * 5 + p * 14).toFixed(1));
          z.node.setAttribute('y', (84 - p * 60).toFixed(1));
          z.node.setAttribute('font-size', (z.big ? 22 : 15) * (0.8 + p * 0.5));
          z.node.setAttribute('opacity', (p < 0.15 ? p / 0.15 : 1 - (p - 0.15) / 0.85).toFixed(2));
        }
      }
    };

    // public API
    Object.assign(api, {
      el: svg,
      face: setFace, outfit: setOutfit, shape: setShape, play, state: setState, say, greet,
      get current() { return { face: faceName, outfit: outfitName, state: stateName, n: o.n, sleeping }; },
      destroy() { live.delete(api); io && io.disconnect(); host.innerHTML = ''; },
    });

    // pause when offscreen
    api._visible = true;
    const io = 'IntersectionObserver' in global
      ? new IntersectionObserver(([e]) => { api._visible = e.isIntersecting; })
      : null;
    io && io.observe(svg);

    setShape(o.n);
    setFace(o.face);
    setOutfit(o.outfit);
    S.hatY.snap(0);
    nextBlink = performance.now() / 1000 + 0.6 + Math.random() * 1.4; // desync blinks across mascots
    start(api);
    return api;
  }

  global.Mascot = {
    create, superellipse,
    faces: Object.keys(FACES),
    outfits: Object.keys(OUTFITS).filter((k) => k !== 'none'),
    motions: ['hop', 'spin', 'squish', 'nod', 'dance', 'sleep'],
    states: ['idle', 'thinking', 'working', 'done', 'error', 'attention', 'sleep'],
  };
})(typeof window !== 'undefined' ? window : globalThis);
