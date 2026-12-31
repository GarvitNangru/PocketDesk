'use strict';
(() => {
  const $ = (s) => document.querySelector(s);
  const canvas = $('#screen');
  const ctx = canvas.getContext('2d', { alpha: false, desynchronized: true });
  const bar = $('#bar'), handle = $('#barHandle'), modeBtn = $('#modeBtn'), scrollBtn = $('#scrollBtn');
  const overlay = $('#overlay'), ovTitle = $('#ovTitle'), ovText = $('#ovText');
  const statsEl = $('#stats'), settingsEl = $('#settings');
  const kb = $('#kb'), kbBtn = $('#kbBtn'), gameBtn = $('#gameBtn');
  const fkb = $('#fkb'), fkbKeys = $('#fkbKeys'), fkbBar = $('#fkbBar'), fkbEcho = $('#fkbEcho');
  const fkbWrite = $('#fkbWrite'), fkbPad = $('#fkbPad'), fkbWriteKeys = $('#fkbWriteKeys');
  const game = $('#game'), gpKeys = $('#gpKeys'), gpStick = $('#gpStick'), gpKnob = $('#gpKnob');

  // ?debug records every message in window.__pdSent; ?offline also skips connecting (tests on the PC).
  const params = new URLSearchParams(location.search);
  const DEBUG = params.has('debug'), OFFLINE = params.has('offline');
  if (DEBUG) window.__pdSent = [];

  // ---------------------------------------------------------------- settings
  const S = Object.assign(
    { fingers: 'touch', gamma: 1, br: 30, fps: 60, side: 'left', stats: false, collapsed: false, autoKb: true, kbPos: null, stick: 18, kbMode: 'keys', kbSize: 1, draw: false },
    readJson(localStorage.getItem('pd.settings')));
  if (!['touch', 'scroll', 'off'].includes(S.fingers)) S.fingers = 'touch';
  const saveSettings = () => localStorage.setItem('pd.settings', JSON.stringify(S));

  localStorage.removeItem('pd.device');
  const ua = navigator.userAgent;
  const isIPad = /iPad/.test(ua) || (/Macintosh/.test(ua) && navigator.maxTouchPoints > 1);
  const deviceName = isIPad ? 'iPad' : /Android/.test(ua) ? 'Android device' : 'Browser';

  function readJson(s) { try { return JSON.parse(s) || {}; } catch { return {}; } }
  function esc(s) { return String(s).replace(/[&<>"']/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c])); }
  const clamp01 = (v) => (v < 0 ? 0 : v > 1 ? 1 : v);
  const r5 = (v) => Math.round(v * 100000) / 100000;
  const r3 = (v) => Math.round(v * 1000) / 1000;

  // ---------------------------------------------------------------- overlay
  function show(title, html) {
    ovTitle.textContent = title;
    ovText.innerHTML = html || '';
    overlay.hidden = false;
    const again = $('#again');
    if (again) again.onclick = (e) => { e.preventDefault(); kicked = false; failures = 0; connect(); };
  }
  const hideOverlay = () => { overlay.hidden = true; };

  if (!window.isSecureContext || typeof VideoDecoder === 'undefined') {
    const secure = window.isSecureContext;
    fetch('/info').then((r) => r.json()).then((i) => {
      show(secure ? 'Browser too old' : 'Use the secure address',
        secure ? 'This browser cannot decode video in a web page. Update it, or use Chrome on Android and iPadOS 16.4 or newer on an iPad.'
               : `The picture only works on the secure (https) address. <a href="https://${esc(location.hostname)}:${Number(i.httpsPort)}/">Open it</a>`);
    }).catch(() => show('Use the secure address', 'Open the setup page on the PC address.'));
    return;
  }

  // ---------------------------------------------------------------- who this device is
  // The private key cannot be read out of the browser, not even by this page; the PC only ever sees signatures.
  const base64 = (buf) => btoa(String.fromCharCode(...new Uint8Array(buf)));
  const asked = (request) => new Promise((ok, no) => { request.onsuccess = () => ok(request.result); request.onerror = () => no(request.error); });

  async function loadIdentity() {
    let db = null, pair = null;
    try {
      const open = indexedDB.open('pocketdesk', 1);
      open.onupgradeneeded = () => open.result.createObjectStore('keys');
      db = await asked(open);
      pair = await asked(db.transaction('keys').objectStore('keys').get('device'));
    } catch { /* private window: a new key each time */ }
    if (!pair) {
      pair = await crypto.subtle.generateKey({ name: 'ECDSA', namedCurve: 'P-256' }, false, ['sign']);
      try { await asked(db.transaction('keys', 'readwrite').objectStore('keys').put(pair, 'device')); } catch { /* as above */ }
    }
    return { sign: pair.privateKey, key: base64(await crypto.subtle.exportKey('spki', pair.publicKey)) };
  }
  const identity = loadIdentity();

  async function prove(sock, nonce) {
    const text = new TextEncoder().encode(`PocketDesk login\n${nonce}`);
    const sig = await crypto.subtle.sign({ name: 'ECDSA', hash: 'SHA-256' }, (await identity).sign, text);
    if (ws === sock) send({ t: 'proof', sig: base64(sig) });
  }

  // ---------------------------------------------------------------- layout
  let dpr = 1, frameW = 0, frameH = 0;
  const view = { x: 0, y: 0, w: 1, h: 1 }; // CSS pixels of the picture inside the page

  function layout() {
    dpr = window.devicePixelRatio || 1;
    // With the device's own keyboard open, fit the picture into the part of the screen still visible.
    const vv = window.visualViewport;
    const W = window.innerWidth, H = vv ? Math.min(window.innerHeight, Math.round(vv.height)) : window.innerHeight;
    canvas.width = Math.round(W * dpr);
    canvas.height = Math.round(H * dpr);
    const fw = frameW || 16, fh = frameH || 9;
    const k = Math.min(W / fw, H / fh);
    view.w = fw * k; view.h = fh * k;
    view.x = (W - view.w) / 2; view.y = (H - view.h) / 2;
    bar.style.top = handle.style.top = `${H / 2}px`;
    ctx.fillStyle = '#000';
    ctx.fillRect(0, 0, canvas.width, canvas.height);
    ctx.imageSmoothingEnabled = true;
    ctx.imageSmoothingQuality = 'high';
    if (!fkb.hidden) placeFkb();
  }
  window.addEventListener('resize', layout);
  if (window.visualViewport) window.visualViewport.addEventListener('resize', layout);

  /** page point -> 0..1 inside the mirrored screen */
  const norm = (cx, cy) => [r5(clamp01((cx - view.x) / view.w)), r5(clamp01((cy - view.y) / view.h))];

  // ---------------------------------------------------------------- connection
  let ws = null, retry = 0, approved = false, kicked = false, gotFrame = false, failures = 0;
  let pcScreen = { fit: true, canFit: false };

  function send(o) {
    if (DEBUG) window.__pdSent.push(o);
    if (ws && ws.readyState === 1) ws.send(JSON.stringify(o));
  }

  function connect() {
    clearTimeout(retry);
    if (OFFLINE) { approved = true; hideOverlay(); return; }
    const sock = new WebSocket((location.protocol === 'https:' ? 'wss://' : 'ws://') + location.host + '/ws');
    sock.binaryType = 'arraybuffer';
    ws = sock;
    gotFrame = false;
    bestRtt = Infinity; haveClock = false;
    show('Connecting…', esc(location.hostname));
    sock.onopen = async () => {
      const px = window.devicePixelRatio || 1;
      const { key } = await identity;
      if (ws !== sock) return;
      send({
        t: 'hello', key, name: deviceName, br: S.br, fps: S.fps,
        w: Math.round(screen.width * px), h: Math.round(screen.height * px), d: px,
      });
      ping();
    };
    sock.onmessage = (ev) => (typeof ev.data === 'string' ? onText(JSON.parse(ev.data), sock) : onBinary(ev.data));
    sock.onclose = () => {
      if (ws !== sock) return;
      ws = null;
      approved = false;
      resetInput();
      closeDecoder();
      if (!kicked) {
        show('Disconnected', ++failures < 5 ? 'Trying again…'
          : 'Still trying. Is PocketDesk running on the PC? If the PC got a new address, its tray menu has the new one: <b>Copy address for the device</b>.');
        if (!document.hidden) retry = setTimeout(connect, 1500);
      }
    };
  }

  function disconnect() {
    kicked = true;
    send({ t: 'bye' });
    if (ws) ws.close();
    show('Disconnected', 'The PC has its monitor back. <a href="#" id="again">Connect again</a>');
    if (document.fullscreenElement) document.exitFullscreen().catch(() => {});
  }

  function onText(m, sock) {
    switch (m.t) {
      case 'prove':
        prove(sock, m.nonce);
        break;
      case 'pending':
        show('Allow this device on the PC', `A question just popped up on the PC. Check that it shows <b>${Number(m.code)}</b>, then click <b>Yes</b> there.`);
        break;
      case 'newsize':
        show('New screen size', 'Windows is asking on the PC to add this device\'s screen size. Click <b>Yes</b> there. This happens once per device.');
        break;
      case 'denied':
        kicked = true;
        show('Not allowed', 'The PC did not allow this device. <a href="#" id="again">Ask again</a>');
        break;
      case 'kicked':
        kicked = true;
        show('Disconnected', 'Another device took over, or the PC disconnected this one. <a href="#" id="again">Connect again</a>');
        break;
      case 'hello':
        approved = true;
        failures = 0;
        pcScreen = m;
        if (!settingsEl.hidden) showPcScreen();
        if (!gotFrame) show('Starting the picture…', esc(m.pc || ''));
        break;
      case 'pong':
        onPong(m);
        break;
      case 'field':
        onField(m.on, m.id);
        break;
      case 'blocked':
        gotFrame = false;
        show('Look at the PC', 'Windows is locked or asking for permission. Only the PC\'s own keyboard and mouse can answer that.' +
          (m.fit ? ' Press <b>Esc</b> on the PC\'s keyboard to cancel a question. To see such questions on the monitor, set <b>PC monitor</b> to <b>Stays on</b> in the settings here first.' : ''));
        break;
      case 'error':
        gotFrame = false;
        show('Problem on the PC', esc(m.msg));
        break;
    }
  }
  if (DEBUG) window.__pdRecv = onText;

  // ---------------------------------------------------------------- video
  let decoder = null, waitingKey = true, useHw = true, decodeErrors = 0;
  const pendingTs = new Map();
  const stat = { frames: 0, bytes: 0, lat: [], dec: [] };

  function closeDecoder() {
    if (decoder) { try { decoder.close(); } catch { /* already closed */ } }
    decoder = null;
  }

  function configure(avcc) {
    closeDecoder();
    const codec = 'avc1.' + [avcc[1], avcc[2], avcc[3]].map((b) => b.toString(16).padStart(2, '0')).join('');
    const d = new VideoDecoder({
      output: onFrame,
      error: (e) => {
        console.warn('decoder error', e);
        if (decoder !== d) return;
        decoder = null;
        if (++decodeErrors >= 2) useHw = false;
        send({ t: 'kf' });
      },
    });
    const conf = { codec, description: avcc, optimizeForLatency: true };
    if (useHw) conf.hardwareAcceleration = 'prefer-hardware';
    try {
      d.configure(conf);
    } catch (e) {
      try { delete conf.hardwareAcceleration; useHw = false; d.configure(conf); }
      catch (e2) { show('Video not supported', esc(e2)); return; }
    }
    decoder = d;
    waitingKey = true;
    pendingTs.clear();
  }

  function onBinary(buf) {
    const dv = new DataView(buf);
    const type = dv.getUint8(0);
    if (type === 2) { configure(new Uint8Array(buf, 16).slice()); return; }
    if (type !== 1) return;
    stat.bytes += buf.byteLength;
    if (!decoder || decoder.state !== 'configured') return;
    const key = (dv.getUint8(1) & 1) === 1;
    if (waitingKey) { if (!key) return; waitingKey = false; }
    const ts = dv.getUint32(4, true) * 1000;
    pendingTs.set(ts, { host: dv.getFloat64(8, true), recv: performance.now() });
    if (pendingTs.size > 120) pendingTs.delete(pendingTs.keys().next().value);
    try {
      decoder.decode(new EncodedVideoChunk({ type: key ? 'key' : 'delta', timestamp: ts, data: new Uint8Array(buf, 16) }));
    } catch (e) {
      console.warn(e);
      waitingKey = true;
      send({ t: 'kf' });
    }
  }

  function onFrame(frame) {
    if (frame.displayWidth !== frameW || frame.displayHeight !== frameH) {
      frameW = frame.displayWidth; frameH = frame.displayHeight;
      layout();
    }
    ctx.drawImage(frame, view.x * dpr, view.y * dpr, view.w * dpr, view.h * dpr);
    const info = pendingTs.get(frame.timestamp);
    if (info) {
      pendingTs.delete(frame.timestamp);
      const now = performance.now();
      stat.dec.push(now - info.recv);
      if (haveClock) stat.lat.push(now + clockOffset - info.host);
    }
    frame.close();
    stat.frames++;
    if (!gotFrame) { gotFrame = true; decodeErrors = 0; hideOverlay(); }
  }

  // ---------------------------------------------------------------- clock + stats
  let clockOffset = 0, haveClock = false, rtt = 0, bestRtt = Infinity;
  const ping = () => send({ t: 'ping', c: performance.now() });
  setInterval(ping, 2000);

  function onPong(m) {
    const now = performance.now();
    rtt = now - m.c;
    const off = m.s - (m.c + rtt / 2); // host clock = page clock + offset
    if (!haveClock) { clockOffset = off; haveClock = true; bestRtt = rtt; return; }
    if (rtt <= bestRtt * 1.5) { clockOffset = clockOffset * 0.7 + off * 0.3; bestRtt = Math.min(bestRtt, rtt); }
  }

  const avg = (a) => (a.length ? a.reduce((x, y) => x + y, 0) / a.length : NaN);
  setInterval(() => {
    if (S.stats) {
      const lat = avg(stat.lat), dec = avg(stat.dec);
      statsEl.textContent =
        `${stat.frames} fps   ${(stat.bytes * 8 / 1e6).toFixed(1)} Mbps\n` +
        `delay after encode ${isNaN(lat) ? '–' : lat.toFixed(0)} ms\n` +
        `decode ${isNaN(dec) ? '–' : dec.toFixed(1)} ms   round trip ${rtt.toFixed(0)} ms`;
    }
    stat.frames = 0; stat.bytes = 0; stat.lat.length = 0; stat.dec.length = 0;
  }, 1000);

  // ---------------------------------------------------------------- pen
  let penDown = false, penId = -1, lastPenAt = -1e9, eraser = false;
  const isPen = (e) => e.pointerType === 'pen' || e.pointerType === 'mouse';
  const shapePressure = (p) => Math.pow(clamp01(p), S.gamma);

  function penPts(e, down) {
    const co = e.getCoalescedEvents ? e.getCoalescedEvents() : null;
    const list = co && co.length ? co : [e];
    return list.map((ev) => {
      const [x, y] = norm(ev.clientX, ev.clientY);
      const raw = ev.pointerType === 'mouse' ? (down ? 0.5 : 0) : ev.pressure || 0;
      const p = down ? Math.max(0.01, shapePressure(raw)) : 0;
      return [x, y, r3(p), Math.round(ev.tiltX || 0), Math.round(ev.tiltY || 0)];
    });
  }

  canvas.addEventListener('pointerdown', (e) => {
    e.preventDefault();
    keepAwake();
    if (!approved || (e.pointerType !== 'mouse' && canFullscreen())) return;
    if (isPen(e)) {
      if (e.pointerType === 'mouse' && e.button !== 0) return;
      try { canvas.setPointerCapture(e.pointerId); } catch { /* ignore */ }
      liftFingers(); // a hand that touched down just before the pen should not keep clicking
      penDown = true; penId = e.pointerId; lastPenAt = performance.now();
      send({ t: 'pen', e: 'down', pts: penPts(e, true), er: eraser });
    } else if (e.pointerType === 'touch') {
      fingerDown(e);
    }
  }, { passive: false });

  canvas.addEventListener('pointermove', (e) => {
    if (!approved) return;
    if (isPen(e)) {
      lastPenAt = performance.now();
      if (penDown && e.pointerId !== penId) return;
      send({ t: 'pen', e: penDown ? 'move' : 'hover', pts: penPts(e, penDown), er: eraser });
    } else if (e.pointerType === 'touch') {
      fingerMove(e);
    }
  });

  function penUp(e) {
    if (!penDown || e.pointerId !== penId) return;
    penDown = false;
    lastPenAt = performance.now();
    const [x, y] = norm(e.clientX, e.clientY);
    send({ t: 'pen', e: 'up', pts: [[x, y, 0, 0, 0]], er: eraser });
  }
  canvas.addEventListener('pointerup', (e) => (isPen(e) ? penUp(e) : e.pointerType === 'touch' && fingerUp(e, false)));
  canvas.addEventListener('pointercancel', (e) => (isPen(e) ? penUp(e) : e.pointerType === 'touch' && fingerUp(e, true)));
  canvas.addEventListener('pointerleave', (e) => { if (isPen(e) && !penDown && approved) send({ t: 'pen', e: 'leave' }); });

  // ---------------------------------------------------------------- fingers
  // Fingers are a Windows touchscreen: Windows does taps, swipes, pinches and press-and-hold itself.
  // Many programs (terminals, for one) only scroll with a mouse wheel, so two fingers moving the same way turn
  // the wheel, and in Scroll mode one finger does.
  const SLOP = 8, HOLD_MS = 450;           // CSS pixels a finger may wobble; how long until it counts as held
  const WHEEL_PER_PX = 2.5, WHEEL_STEP = 40; // 120 is one notch of a real wheel
  const fingers = new Map();               // pointerId -> { x, y, x0, y0, sent, timer }
  let gesture = null;                      // null: undecided, 'touch': Windows handles it, 'wheel'
  let wheel = null, coasting = 0;

  function sendFinger(id, f, state) {
    f.sent = state < 2;
    send({ t: 'touch', pts: [[id, state, ...norm(f.x, f.y)]] });
  }

  // Tell the PC log why a finger was not used, so problems can be found without looking at the device.
  let lastDiag = 0;
  function diag(reason, e) {
    const now = performance.now();
    if (now - lastDiag < 1500) return;
    lastDiag = now;
    send({ t: 'diag', msg: `finger ignored: ${reason} (contact ${Math.round(e.width)}x${Math.round(e.height)} px)` });
  }

  function fingerDown(e) {
    if (S.fingers === 'off') { diag('Pen only mode is on', e); return; }
    if (penDown) { diag('the pen is touching', e); return; }
    if (performance.now() - lastPenAt < 350) { diag('the pen was just used', e); return; }
    // Only a really big contact (flat palm) is ignored; fingertips and thumbs are well under this.
    if (e.width > 110 && e.height > 110) { diag('palm-sized', e); return; }
    try { canvas.setPointerCapture(e.pointerId); } catch { /* ignore */ }
    const f = { x: e.clientX, y: e.clientY, x0: e.clientX, y0: e.clientY, sent: false, timer: 0 };
    fingers.set(e.pointerId, f);
    if (coasting) { stopCoasting(); gesture = 'wheel'; wheel.v = wheel.px = 0; wheel.caught = f; return; } // a tap stops it, a drag scrolls on
    if (gesture === 'wheel') {
      if (!wheel.caught || travel(wheel.caught) > SLOP) return;
      gesture = null;
    }
    if (S.fingers === 'scroll' && fingers.size === 1) {
      f.timer = setTimeout(() => { gesture = 'touch'; sendFinger(e.pointerId, f, 0); }, HOLD_MS);
      return;
    }
    for (const [id, g] of fingers) {
      clearTimeout(g.timer);
      if (!g.sent) sendFinger(id, g, 0);
      if (g !== f && travel(g) > SLOP) gesture = 'touch';
    }
    if (fingers.size > 2) gesture = 'touch';
  }

  const travel = (f) => Math.hypot(f.x - f.x0, f.y - f.y0);

  function fingerMove(e) {
    const f = fingers.get(e.pointerId);
    if (!f) return;
    const dx = e.clientX - f.x, dy = e.clientY - f.y;
    f.x = e.clientX; f.y = e.clientY;
    if (gesture === 'wheel') { turnWheel(dx / fingers.size, dy / fingers.size); return; }
    if (gesture === 'touch' || (fingers.size === 1 && f.sent)) { sendFinger(e.pointerId, f, 1); return; }
    if (fingers.size === 1) { if (travel(f) > SLOP) startWheel(f); return; }
    const [a, b] = [...fingers.values()];
    const together = (a.x - a.x0) * (b.x - b.x0) + (a.y - a.y0) * (b.y - b.y0) > 0;
    const spread = Math.abs(Math.hypot(a.x - b.x, a.y - b.y) - Math.hypot(a.x0 - b.x0, a.y0 - b.y0));
    const far = Math.max(travel(a), travel(b));
    if (together && far > SLOP && Math.min(travel(a), travel(b)) > SLOP / 2 && spread < far * 0.6) startWheel(f);
    else if (spread > SLOP * 1.5 || far > SLOP * 4) gesture = 'touch';
  }

  function fingerUp(e, cancelled) {
    const id = e.pointerId, f = fingers.get(id);
    if (!f) return;
    clearTimeout(f.timer);
    fingers.delete(id);
    if (gesture === 'wheel') { if (!fingers.size) coast(); }
    else if (f.sent) { f.x = e.clientX; f.y = e.clientY; sendFinger(id, f, cancelled ? 3 : 2); }
    else if (!cancelled) { sendFinger(id, f, 0); setTimeout(() => sendFinger(id, f, 2), 40); }
    if (!fingers.size) gesture = null;
  }

  function liftFingers() {
    stopCoasting();
    const down = [...fingers].filter(([, f]) => f.sent);
    for (const f of fingers.values()) clearTimeout(f.timer);
    if (down.length) send({ t: 'touch', pts: down.map(([id, f]) => [id, 3, ...norm(f.x, f.y)]) });
    fingers.clear();
    gesture = null;
  }

  function startWheel(f) {
    const down = [...fingers].filter(([, g]) => g.sent);
    if (down.length) send({ t: 'touch', pts: down.map(([id, g]) => { g.sent = false; return [id, 3, ...norm(g.x0, g.y0)]; }) });
    gesture = 'wheel';
    wheel = { h: Math.abs(f.x - f.x0) > Math.abs(f.y - f.y0), left: 0, v: 0, px: 0, t: performance.now(), caught: null };
    const [x, y] = norm(f.x0, f.y0);
    send({ t: 'wh', d: 0, x, y }); // the wheel works on whatever is under the mouse pointer
  }

  function rollWheel(px) {
    wheel.left += px * WHEEL_PER_PX;
    const d = Math.trunc(wheel.left / WHEEL_STEP) * WHEEL_STEP;
    if (!d) return;
    wheel.left -= d;
    send({ t: 'wh', d, h: wheel.h });
  }

  function turnWheel(dx, dy) {
    const px = wheel.h ? -dx : dy, now = performance.now();
    wheel.px += px;
    if (now - wheel.t >= 12) {
      wheel.v = wheel.v * 0.6 + (wheel.px / (now - wheel.t)) * 0.4;
      wheel.t = now;
      wheel.px = 0;
    }
    rollWheel(px);
  }

  function coast() {
    if (performance.now() - wheel.t > 60 || Math.abs(wheel.v) < 0.25) return;
    let last = performance.now();
    const step = (now) => {
      const dt = Math.min(50, Math.max(0, now - last));
      last = now;
      rollWheel(wheel.v * dt);
      wheel.v *= Math.exp(-dt / 300);
      coasting = Math.abs(wheel.v) > 0.03 ? requestAnimationFrame(step) : 0;
    };
    coasting = requestAnimationFrame(step);
  }
  function stopCoasting() { cancelAnimationFrame(coasting); coasting = 0; }

  // ---------------------------------------------------------------- toolbar
  const held = new Map(); // toolbar modifiers: key -> { latched, t }

  bar.addEventListener('pointerdown', (e) => {
    const b = e.target.closest('button');
    if (!b) return;
    e.preventDefault();
    keepAwake();
    try { b.setPointerCapture(e.pointerId); } catch { /* ignore */ }
    if (b.dataset.hold) {
      const k = b.dataset.hold, st = held.get(k);
      if (st && st.latched) {
        held.delete(k);
        b.classList.remove('latched', 'on');
        send({ t: 'k', k, d: false });
        b.dataset.skipUp = '1';
        return;
      }
      held.set(k, { latched: false, t: performance.now() });
      b.classList.add('on');
      send({ t: 'k', k, d: true });
    } else {
      b.classList.add('pressed');
    }
  });

  function toggleEraser() {
    eraser = !eraser;
    bar.querySelector('[data-toggle=eraser]').classList.toggle('on', eraser);
    if (!penDown) send({ t: 'pen', e: 'leave' });
  }

  function barRelease(e, cancelled) {
    const b = e.target.closest && e.target.closest('button');
    if (!b) return;
    b.classList.remove('pressed');
    if (b.dataset.hold) {
      if (b.dataset.skipUp) { delete b.dataset.skipUp; return; }
      const k = b.dataset.hold, st = held.get(k);
      if (!st) return;
      if (!cancelled && performance.now() - st.t < 280) { st.latched = true; b.classList.add('latched'); }
      else { held.delete(k); b.classList.remove('on'); send({ t: 'k', k, d: false }); }
      return;
    }
    if (cancelled) return;
    if (b.dataset.combo) send({ t: 'kc', k: b.dataset.combo });
    else if (b.dataset.toggle === 'eraser') toggleEraser();
    else if (b.dataset.action === 'mode') {
      liftFingers();
      S.fingers = S.fingers === 'off' ? 'touch' : 'off';
      saveSettings(); applyUi();
    } else if (b.dataset.action === 'scroll') {
      liftFingers();
      S.fingers = S.fingers === 'scroll' ? 'touch' : 'scroll';
      saveSettings(); applyUi();
    } else if (b.dataset.action === 'disconnect') disconnect();
    else if (b.dataset.action === 'keyboard') toggleKeyboard();
    else if (b.dataset.action === 'game') toggleGame();
    else if (b.dataset.action === 'settings') openSettings();
    else if (b.dataset.action === 'collapse') { S.collapsed = true; saveSettings(); applyUi(); }
  }
  bar.addEventListener('pointerup', (e) => barRelease(e, false));
  bar.addEventListener('pointercancel', (e) => barRelease(e, true));
  handle.addEventListener('pointerup', () => { S.collapsed = false; saveSettings(); applyUi(); });

  function applyUi() {
    bar.classList.toggle('right', S.side === 'right');
    handle.classList.toggle('right', S.side === 'right');
    bar.hidden = S.collapsed;
    handle.hidden = !S.collapsed;
    handle.textContent = S.side === 'right' ? '‹' : '›';
    $('#collapseBtn').textContent = S.side === 'right' ? '›' : '‹';
    bar.classList.toggle('drawing', S.draw);
    scrollBtn.classList.toggle('on', S.fingers === 'scroll');
    modeBtn.classList.toggle('on', S.fingers === 'off');
    statsEl.hidden = !S.stats;
  }

  // ---------------------------------------------------------------- floating keyboard
  // Our own keyboard: iPadOS never lets a page open its keyboard by itself, and this one can pop up
  // whenever a text field is selected on the PC. 🌐 opens the device's own keyboard when needed.
  // Main page = a PC keyboard: every key it has, Shift gives the symbol shown small on the key (? on /, ! on 1).
  // #+= holds the extra characters a PC keyboard doesn't have.
  const LAYOUTS = {
    abc: [
      ['`', '1', '2', '3', '4', '5', '6', '7', '8', '9', '0', '-', '=', '⌫'],
      ['Tab', 'q', 'w', 'e', 'r', 't', 'y', 'u', 'i', 'o', 'p', '[', ']', '\\'],
      ['Esc', 'a', 's', 'd', 'f', 'g', 'h', 'j', 'k', 'l', ';', "'", '↵'],
      ['⇧', 'z', 'x', 'c', 'v', 'b', 'n', 'm', ',', '.', '/', '⇧'],
      ['#+=', 'space', '←', '↑', '↓', '→', '🌐', '✍'],
    ],
    sym: [
      ['₹', '€', '£', '¥', '¢', '°', '•', '…', '§', '¶', '©', '⌫'],
      ['±', '×', '÷', '≈', '≠', '≤', '≥', '√', '∞', 'µ', '™', '®'],
      ['¿', '¡', '«', '»', '“', '”', '‘', '’', '–', '—', '↵'],
      ['½', '¼', '¾', '²', '³', '†', '‡', '‰', '′', '″', 'ø', 'ß'],
      ['abc', 'space', '←', '↑', '↓', '→', '🌐', '✍'],
    ],
  };
  const SHIFTED = {
    '`': '~', 1: '!', 2: '@', 3: '#', 4: '$', 5: '%', 6: '^', 7: '&', 8: '*', 9: '(', 0: ')', '-': '_', '=': '+',
    '[': '{', ']': '}', '\\': '|', ';': ':', "'": '"', ',': '<', '.': '>', '/': '?',
  };
  const KEY_ACTION = { '⌫': 'backspace', '↵': 'enter', Esc: 'esc', Tab: 'tab', '←': 'left', '↑': 'up', '↓': 'down', '→': 'right' };
  const FN_KEYS = new Set(['⌫', '↵', '⇧', '#+=', 'abc', 'Esc', 'Tab', 'space', '←', '↑', '↓', '→', '🌐', '✍']);
  const REPEATS = new Set(['⌫', '←', '↑', '↓', '→', 'space']);
  const WIDE = { space: 5, '#+=': 1.6, abc: 1.6, Esc: 1.7, Tab: 1.5, '⇧': 2.3, '↵': 2, '⌫': 1.6 };
  let layer = 'abc', shift = 0, lastShiftTap = 0; // shift: 0 off, 1 next key only, 2 caps lock (letters)
  let autoOpened = false, fieldId = 0, dismissedField = -1, fieldOffTimer = 0, repeatTimer = 0;

  function renderKeys() {
    fkbKeys.textContent = '';
    for (const row of LAYOUTS[layer]) {
      const r = document.createElement('div');
      r.className = 'fkb-row';
      for (const k of row) {
        const b = document.createElement('button');
        b.type = 'button';
        b.dataset.k = k;
        const letter = /^[a-z]$/.test(k);
        const alt = layer === 'abc' ? SHIFTED[k] : undefined;
        if (alt) {
          // two-symbol key: the one Shift gives sits small in the corner (swapped while Shift is on)
          const on = shift === 1;
          const small = document.createElement('span');
          small.className = 'alt';
          small.textContent = on ? k : alt;
          b.append(small, on ? alt : k);
        } else {
          b.textContent = k === 'space' ? 'space' : letter && shift ? k.toUpperCase() : k;
        }
        b.style.flexGrow = WIDE[k] || 1;
        if (FN_KEYS.has(k)) b.classList.add('fn');
        if (k === '⇧' && shift) b.classList.add(shift === 2 ? 'locked' : 'on');
        r.appendChild(b);
      }
      fkbKeys.appendChild(r);
    }
  }

  // The strip above the keys shows what was typed straight away; the PC picture shows it a moment later.
  let echoText = '';
  function echo(s) {
    if (s === null) echoText = echoText.slice(0, -1);
    else echoText = (echoText + s).slice(-200);
    const px = parseFloat(getComputedStyle(fkbEcho).fontSize) || 17;
    const fit = Math.max(8, Math.floor((fkbEcho.clientWidth - 20) / (px * 0.61)));
    fkbEcho.textContent = echoText.slice(-fit);
  }
  function clearEcho() { echoText = ''; fkbEcho.textContent = ''; }

  function pressKey(k) {
    if (KEY_ACTION[k]) {
      send({ t: 'kc', k: KEY_ACTION[k] });
      if (k === '⌫') echo(null); else if (k === '↵') echo(' ⏎ '); else if (k === 'Tab') echo(' ⇥ ');
      return;
    }
    if (k === 'space') { send({ t: 'txt', s: ' ' }); echo(' '); return; }
    if (k === '⇧') {
      const now = performance.now();
      shift = shift === 0 ? 1 : shift === 1 && now - lastShiftTap < 350 ? 2 : 0;
      lastShiftTap = now;
      renderKeys();
      return;
    }
    if (k === '#+=') { layer = 'sym'; renderKeys(); return; }
    if (k === 'abc') { layer = 'abc'; renderKeys(); return; }
    if (k === '🌐') return; // opened on touchend below: iPadOS only shows its keyboard after a real touch
    if (k === '✍') { switchKbMode('write'); return; }
    const letter = /^[a-z]$/.test(k);
    const alt = layer === 'abc' ? SHIFTED[k] : undefined;
    const ch = letter && shift ? k.toUpperCase() : alt && shift === 1 ? alt : k;
    send({ t: 'txt', s: ch });
    echo(ch);
    if (shift === 1 && (letter || alt)) { shift = 0; renderKeys(); }
  }

  function stopRepeat() { clearTimeout(repeatTimer); clearInterval(repeatTimer); repeatTimer = 0; }

  fkbKeys.addEventListener('pointerdown', (e) => {
    const b = e.target.closest('button');
    if (!b) return;
    e.preventDefault();
    keepAwake();
    try { b.setPointerCapture(e.pointerId); } catch { /* ignore */ }
    b.classList.add('down');
    const k = b.dataset.k;
    pressKey(k);
    stopRepeat();
    if (REPEATS.has(k)) repeatTimer = setTimeout(() => { repeatTimer = setInterval(() => pressKey(k), 70); }, 420);
  });
  const keyRelease = (e) => {
    const b = e.target.closest && e.target.closest('button');
    if (b) {
      b.classList.remove('down');
      if (b.dataset.k === '🌐' && e.type === 'pointerup' && e.pointerType === 'mouse') openSystemKeyboard();
    }
    stopRepeat();
  };
  fkbKeys.addEventListener('pointerup', keyRelease);
  fkbKeys.addEventListener('pointercancel', keyRelease);
  fkbKeys.addEventListener('touchend', (e) => {
    const b = e.target.closest && e.target.closest('button');
    if (b && b.dataset.k === '🌐') { e.preventDefault(); openSystemKeyboard(); }
  });

  function placeFkb() {
    const W = window.innerWidth, H = window.innerHeight, w = fkb.offsetWidth, h = fkb.offsetHeight;
    let x = S.kbPos ? S.kbPos.x : (W - w) / 2;
    let y = S.kbPos ? S.kbPos.y : H - h - 16;
    x = Math.round(Math.max(4, Math.min(W - w - 4, x)));
    y = Math.round(Math.max(4, Math.min(H - h - 4, y)));
    if (S.kbPos) S.kbPos = { x, y };
    fkb.style.left = `${x}px`;
    fkb.style.top = `${y}px`;
  }

  function showFkb(auto) {
    if (!fkb.hidden) return;
    autoOpened = auto;
    layer = 'abc';
    if (shift === 1) shift = 0;
    fkb.style.setProperty('--k', S.kbSize);
    renderKeys();
    clearEcho();
    clearPad();
    fkb.hidden = false;
    setKbMode(S.kbMode);
    kbBtn.classList.add('on');
  }

  // ---- Keys / Write tabs
  function setKbMode(mode) {
    S.kbMode = mode === 'write' ? 'write' : 'keys';
    const write = S.kbMode === 'write';
    fkbKeys.hidden = fkbEcho.hidden = write;
    fkbWrite.hidden = !write;
    fkb.querySelectorAll('[data-kbmode]').forEach((b) => b.classList.toggle('on', b.dataset.kbmode === S.kbMode));
    placeFkb();
  }
  // Switch on touch-down (not on lift: iPadOS does not always deliver the lift), with click as a backup.
  // Both just set the mode, so getting both is harmless.
  function switchKbMode(mode) { if (S.kbMode !== mode) { setKbMode(mode); saveSettings(); } }
  fkb.querySelectorAll('[data-kbmode]').forEach((b) => {
    const go = (e) => { e.preventDefault(); e.stopPropagation(); switchKbMode(b.dataset.kbmode); };
    b.addEventListener('pointerdown', go);
    b.addEventListener('click', go);
  });

  // ---- Write: handwriting pad. The tablet turns pen writing into text in this box (iPad Scribble,
  // Samsung S Pen to text, Gboard handwriting); whatever changes in the box is typed on the PC.
  // Scratching a word out deletes it on the PC too. The box assumes the PC's cursor stays at the end.
  let padPrev = [];
  function clearPad() { fkbPad.value = ''; padPrev = []; }
  function padSync() {
    const now = Array.from(fkbPad.value); // by character, so an emoji counts once
    let i = 0;
    while (i < padPrev.length && i < now.length && padPrev[i] === now[i]) i++;
    const del = padPrev.length - i, add = now.slice(i).join('');
    for (let n = 0; n < del; n++) send({ t: 'kc', k: 'backspace' });
    if (add) send({ t: 'txt', s: add });
    padPrev = now;
  }
  fkbPad.addEventListener('input', (e) => { if (!e.isComposing && !typingBlocked()) padSync(); });
  fkbPad.addEventListener('compositionend', () => { if (!typingBlocked()) padSync(); });

  fkbWriteKeys.addEventListener('pointerdown', (e) => {
    const b = e.target.closest('button');
    if (!b) return;
    e.preventDefault(); // keep the pad's cursor where it is
    b.classList.add('down');
    const w = b.dataset.w;
    if (w === 'space') { fkbPad.value += ' '; padSync(); }
    else if (w === 'back') {
      if (fkbPad.value) { fkbPad.value = Array.from(fkbPad.value).slice(0, -1).join(''); padSync(); }
      else send({ t: 'kc', k: 'backspace' });
    } else if (w === 'enter') { send({ t: 'kc', k: 'enter' }); clearPad(); }
    else if (w === 'clear') clearPad();
    else if (w === 'keys') { b.classList.remove('down'); switchKbMode('keys'); }
  });
  const writeKeyUp = (e) => { const b = e.target.closest && e.target.closest('button'); if (b) b.classList.remove('down'); };
  fkbWriteKeys.addEventListener('pointerup', writeKeyUp);
  fkbWriteKeys.addEventListener('pointercancel', writeKeyUp);
  function hideFkb() {
    fkb.hidden = true;
    autoOpened = false;
    stopRepeat();
    kbBtn.classList.remove('on');
  }
  function closeFkbByHand() {
    if (autoOpened) dismissedField = fieldId; // stay closed for this field; the next field opens it again
    hideFkb();
  }
  function toggleKeyboard() {
    if (document.activeElement === kb) { kb.blur(); return; }
    if (fkb.hidden) showFkb(false); else closeFkbByHand();
  }

  $('#fkbClose').addEventListener('pointerdown', (e) => { e.preventDefault(); e.stopPropagation(); });
  $('#fkbClose').addEventListener('pointerup', (e) => { e.preventDefault(); closeFkbByHand(); });

  let drag = null;
  fkbBar.addEventListener('pointerdown', (e) => {
    if (e.target.closest('button')) return;
    e.preventDefault();
    try { fkbBar.setPointerCapture(e.pointerId); } catch { /* ignore */ }
    drag = { id: e.pointerId, dx: e.clientX - fkb.offsetLeft, dy: e.clientY - fkb.offsetTop };
  });
  fkbBar.addEventListener('pointermove', (e) => {
    if (!drag || e.pointerId !== drag.id) return;
    S.kbPos = { x: e.clientX - drag.dx, y: e.clientY - drag.dy };
    placeFkb();
  });
  const endDrag = (e) => { if (drag && e.pointerId === drag.id) { drag = null; saveSettings(); } };
  fkbBar.addEventListener('pointerup', endDrag);
  fkbBar.addEventListener('pointercancel', endDrag);

  /** The PC says a text field got (or lost) keyboard focus. */
  function onField(on, id) {
    // another field on the PC: what the pad and the strip show belongs to the old one
    if (on && id !== fieldId && !fkb.hidden) { clearPad(); clearEcho(); }
    fieldId = id;
    clearTimeout(fieldOffTimer);
    if (on) {
      // not while the game pad is up: a game's chat box shouldn't throw a keyboard over the controls
      if (S.autoKb && id !== dismissedField && fkb.hidden && game.hidden && document.activeElement !== kb) showFkb(true);
    } else if (autoOpened) {
      // focus often passes through something else for a moment between two fields
      fieldOffTimer = setTimeout(() => { if (autoOpened) hideFkb(); }, 450);
    }
  }

  // ---------------------------------------------------------------- the device's own keyboard + attached keyboard
  // Printable characters are sent as text (the PC types them with its own layout, as real key presses);
  // modifiers, shortcuts and special keys go as key down / key up so holding them works.
  const SENTINEL = '  ';
  const CODE = {
    Enter: 'enter', NumpadEnter: 'enter', Backspace: 'backspace', Tab: 'tab', Escape: 'esc', Space: 'space',
    ArrowLeft: 'left', ArrowRight: 'right', ArrowUp: 'up', ArrowDown: 'down', Delete: 'delete', Insert: 'insert',
    Home: 'home', End: 'end', PageUp: 'pageup', PageDown: 'pagedown',
    ShiftLeft: 'shift', ShiftRight: 'shift', ControlLeft: 'ctrl', ControlRight: 'ctrl',
    MetaLeft: 'ctrl', MetaRight: 'ctrl', AltLeft: 'alt', AltRight: 'alt',
    Minus: '-', Equal: '=', BracketLeft: '[', BracketRight: ']', Backslash: '\\', Semicolon: ';', Quote: "'",
    Comma: ',', Period: '.', Slash: '/', Backquote: '`',
    NumpadAdd: 'numplus', NumpadSubtract: 'numminus', NumpadMultiply: 'numstar', NumpadDivide: 'numslash', NumpadDecimal: 'numdot',
  };
  for (let i = 0; i < 26; i++) { const ch = String.fromCharCode(97 + i); CODE['Key' + ch.toUpperCase()] = ch; }
  for (let i = 0; i <= 9; i++) { CODE['Digit' + i] = String(i); CODE['Numpad' + i] = 'num' + i; }
  for (let i = 1; i <= 12; i++) CODE['F' + i] = 'f' + i;
  const MODIFIER_CODES = new Set(['ShiftLeft', 'ShiftRight', 'ControlLeft', 'ControlRight', 'MetaLeft', 'MetaRight', 'AltLeft', 'AltRight']);
  const SPECIAL_KEY = {
    Enter: 'enter', Backspace: 'backspace', Tab: 'tab', Escape: 'esc', ArrowLeft: 'left', ArrowRight: 'right',
    ArrowUp: 'up', ArrowDown: 'down', Delete: 'delete', Home: 'home', End: 'end', PageUp: 'pageup', PageDown: 'pagedown',
  };
  const physDown = new Set();

  function resetKb() {
    kb.value = SENTINEL;
    try { kb.setSelectionRange(SENTINEL.length, SENTINEL.length); } catch { /* not focusable yet */ }
  }
  resetKb();

  // While the device's keyboard is up only the buttons that go with typing stay on the toolbar, so it fits above the keys.
  function setSystemKbUi(open) {
    bar.classList.toggle('kbopen', open);
    kbBtn.classList.toggle('on', open || !fkb.hidden);
    setTimeout(layout, 50);
  }
  function openSystemKeyboard() {
    hideFkb();
    resetKb();
    kb.focus();
    setSystemKbUi(document.activeElement === kb);
  }
  kb.addEventListener('focus', () => setSystemKbUi(true));
  kb.addEventListener('blur', () => setSystemKbUi(false));

  function releasePhysicalKeys() {
    for (const code of physDown) send({ t: 'k', k: CODE[code], d: false });
    physDown.clear();
  }

  const typingBlocked = () => !approved || !settingsEl.hidden;

  document.addEventListener('keydown', (e) => {
    if (typingBlocked() || e.target === fkbPad) return; // the handwriting pad sends its own changes
    if (e.isComposing || e.key === 'Unidentified' || e.key === 'Process' || e.keyCode === 229) return; // the input event will bring the text
    const code = e.code, name = code ? CODE[code] : undefined;
    if (MODIFIER_CODES.has(code)) {
      e.preventDefault();
      if (!physDown.has(code)) { physDown.add(code); send({ t: 'k', k: name, d: true }); }
      return;
    }
    const withMod = e.ctrlKey || e.metaKey || e.altKey;
    if (e.key.length === 1 && !withMod) { e.preventDefault(); send({ t: 'txt', s: e.key }); return; }
    // With ⌘/Ctrl/Alt held (already down on the PC) send a tap: iPadOS often never sends the keyup for these.
    if (name && withMod) { e.preventDefault(); send({ t: 'kc', k: name }); return; }
    if (name) { e.preventDefault(); physDown.add(code); send({ t: 'k', k: name, d: true }); return; }
    const sp = SPECIAL_KEY[e.key];
    if (sp) { e.preventDefault(); send({ t: 'kc', k: sp }); }
  }, true);

  document.addEventListener('keyup', (e) => {
    if (!physDown.has(e.code)) return;
    e.preventDefault();
    physDown.delete(e.code);
    send({ t: 'k', k: CODE[e.code], d: false });
  }, true);

  // Text from the device's keyboard that did not come as a usable keydown (autocomplete, dictation, paste, accents).
  // Works only from what is in the box, so composition + input events can never send the same text twice.
  function flushKb(inputType) {
    const v = kb.value;
    if (!typingBlocked()) {
      if (inputType === 'insertLineBreak' || inputType === 'insertParagraph' || v === SENTINEL + '\n') send({ t: 'kc', k: 'enter' });
      else if (v.length < SENTINEL.length) send({ t: 'kc', k: 'backspace' });
      else if (v.startsWith(SENTINEL) && v.length > SENTINEL.length) send({ t: 'txt', s: v.slice(SENTINEL.length) });
    }
    resetKb();
  }
  kb.addEventListener('input', (e) => { if (!e.isComposing) flushKb(e.inputType); });
  kb.addEventListener('compositionend', () => flushKb(''));

  window.addEventListener('blur', releasePhysicalKeys);

  // ---------------------------------------------------------------- game controls
  // Keys stay down while a finger is on them; sliding a finger from W to D switches keys like a real pad.
  const gpHeld = new Map();   // key -> number of fingers on it
  const gpFinger = new Map(); // pointerId -> key under that finger

  const gpPress = (k) => {
    const n = (gpHeld.get(k) || 0) + 1;
    gpHeld.set(k, n);
    if (n === 1) {
      const [kind, name] = k.split(':');
      send(kind === 'm' ? { t: 'mb', b: name, d: true } : { t: 'k', k: name, d: true });
      game.querySelectorAll(`[data-g${kind}="${name}"]`).forEach((b) => b.classList.add('on'));
    }
  };
  const gpRelease = (k) => {
    const n = (gpHeld.get(k) || 0) - 1;
    if (n > 0) { gpHeld.set(k, n); return; }
    gpHeld.delete(k);
    const [kind, name] = k.split(':');
    send(kind === 'm' ? { t: 'mb', b: name, d: false } : { t: 'k', k: name, d: false });
    game.querySelectorAll(`[data-g${kind}="${name}"]`).forEach((b) => b.classList.remove('on'));
  };
  const gpKeyAt = (x, y) => {
    const el = document.elementFromPoint(x, y);
    const b = el && el.closest && el.closest('#game button');
    if (!b) return null;
    return b.dataset.gk ? `k:${b.dataset.gk}` : b.dataset.gm ? `m:${b.dataset.gm}` : null;
  };

  function gpDown(e) {
    const k = gpKeyAt(e.clientX, e.clientY);
    if (!k) return;
    e.preventDefault();
    keepAwake();
    try { e.currentTarget.setPointerCapture(e.pointerId); } catch { /* ignore */ }
    gpFinger.set(e.pointerId, k);
    gpPress(k);
  }
  function gpMove(e) {
    if (!gpFinger.has(e.pointerId)) return;
    const k = gpKeyAt(e.clientX, e.clientY), was = gpFinger.get(e.pointerId);
    if (!k || k === was || !k.startsWith('k:') || !was.startsWith('k:')) return;
    gpFinger.set(e.pointerId, k);
    gpPress(k);
    gpRelease(was);
  }
  function gpUp(e) {
    const k = gpFinger.get(e.pointerId);
    if (!k) return;
    gpFinger.delete(e.pointerId);
    gpRelease(k);
  }
  for (const el of [gpKeys, $('.gp-mouse')]) {
    el.addEventListener('pointerdown', gpDown);
    el.addEventListener('pointermove', gpMove);
    el.addEventListener('pointerup', gpUp);
    el.addEventListener('pointercancel', gpUp);
  }

  // Joystick: how far the knob is pushed sets how fast the mouse moves.
  let stick = null, stickRaf = 0;
  function stickUpdate(e) {
    const r = gpStick.getBoundingClientRect(), R = r.width / 2;
    let dx = e.clientX - (r.left + R), dy = e.clientY - (r.top + R);
    const len = Math.hypot(dx, dy), max = R - 20;
    if (len > max) { dx *= max / len; dy *= max / len; }
    gpKnob.style.transform = `translate(${dx}px, ${dy}px)`;
    stick.vx = dx / max; stick.vy = dy / max;
  }
  function stickTick(now) {
    if (!stick) return;
    // Speed is per second, not per frame, so it feels the same at 60 or 120 Hz or when frames drop.
    const dt = Math.min(0.05, Math.max(0, (now - stick.last) / 1000));
    stick.last = now;
    const mag = Math.hypot(stick.vx, stick.vy);
    if (mag > 0.12) {
      const speed = S.stick * 60 * dt * Math.pow((mag - 0.12) / 0.88, 1.6);
      stick.ax += (stick.vx / mag) * speed;
      stick.ay += (stick.vy / mag) * speed;
      const mx = Math.trunc(stick.ax), my = Math.trunc(stick.ay);
      if (mx || my) { send({ t: 'mr', dx: mx, dy: my }); stick.ax -= mx; stick.ay -= my; }
    }
    stickRaf = requestAnimationFrame(stickTick);
  }
  gpStick.addEventListener('pointerdown', (e) => {
    if (stick) return;
    e.preventDefault();
    keepAwake();
    try { gpStick.setPointerCapture(e.pointerId); } catch { /* ignore */ }
    stick = { id: e.pointerId, vx: 0, vy: 0, ax: 0, ay: 0, last: performance.now() };
    gpStick.classList.add('on');
    stickUpdate(e);
    cancelAnimationFrame(stickRaf);
    stickRaf = requestAnimationFrame(stickTick);
  });
  gpStick.addEventListener('pointermove', (e) => { if (stick && e.pointerId === stick.id) stickUpdate(e); });
  const stickEnd = (e) => {
    if (!stick || e.pointerId !== stick.id) return;
    stick = null;
    cancelAnimationFrame(stickRaf);
    gpKnob.style.transform = '';
    gpStick.classList.remove('on');
  };
  gpStick.addEventListener('pointerup', stickEnd);
  gpStick.addEventListener('pointercancel', stickEnd);

  function releaseGame() {
    for (const k of [...gpHeld.keys()]) { gpHeld.set(k, 1); gpRelease(k); }
    gpFinger.clear();
    if (stick) stickEnd({ pointerId: stick.id });
  }
  function toggleGame() {
    if (!game.hidden) releaseGame();
    game.hidden = !game.hidden;
    gameBtn.classList.toggle('on', !game.hidden);
  }

  function resetInput() {
    penDown = false;
    liftFingers();
    releasePhysicalKeys();
    releaseGame();
    for (const k of held.keys()) { const b = bar.querySelector(`[data-hold="${k}"]`); if (b) b.classList.remove('on', 'latched'); }
    held.clear();
  }

  // ---------------------------------------------------------------- settings panel
  const setFingers = $('#setFingers'), setGamma = $('#setGamma'), setBr = $('#setBr'), setFps = $('#setFps');
  const setSide = $('#setSide'), setAutoKb = $('#setAutoKb'), setStats = $('#setStats'), setStick = $('#setStick');
  const setKbSize = $('#setKbSize'), setDraw = $('#setDraw'), setMonitor = $('#setMonitor');
  const curve = $('#curve');

  function openSettings() {
    setFingers.value = S.fingers; setGamma.value = S.gamma; setBr.value = String(S.br); setFps.value = String(S.fps);
    setSide.value = S.side; setAutoKb.checked = S.autoKb; setStats.checked = S.stats; setStick.value = S.stick;
    setKbSize.value = S.kbSize; setDraw.checked = S.draw;
    showPcScreen();
    drawCurve();
    settingsEl.hidden = false;
  }

  function showPcScreen() {
    $('#rowMonitor').hidden = !pcScreen.canFit;
    setMonitor.value = pcScreen.fit ? 'off' : 'on';
  }

  function drawCurve() {
    const c = curve.getContext('2d'), w = curve.width, h = curve.height, pad = 8;
    c.clearRect(0, 0, w, h);
    c.strokeStyle = 'rgba(255,255,255,0.12)';
    c.strokeRect(pad, pad, w - 2 * pad, h - 2 * pad);
    c.strokeStyle = '#4c9eff';
    c.lineWidth = 2.5;
    c.beginPath();
    for (let i = 0; i <= 40; i++) {
      const x = i / 40, y = Math.pow(x, S.gamma);
      const px = pad + x * (w - 2 * pad), py = h - pad - y * (h - 2 * pad);
      if (i) c.lineTo(px, py); else c.moveTo(px, py);
    }
    c.stroke();
  }

  setFingers.onchange = () => { liftFingers(); S.fingers = setFingers.value; saveSettings(); applyUi(); };
  setGamma.oninput = () => { S.gamma = +setGamma.value; saveSettings(); drawCurve(); };
  setStick.oninput = () => { S.stick = +setStick.value; saveSettings(); };
  setKbSize.oninput = () => {
    S.kbSize = +setKbSize.value;
    saveSettings();
    fkb.style.setProperty('--k', S.kbSize);
    if (!fkb.hidden) placeFkb();
  };
  setBr.onchange = () => { S.br = +setBr.value; saveSettings(); send({ t: 'cfg', br: S.br }); };
  setFps.onchange = () => { S.fps = +setFps.value; saveSettings(); send({ t: 'cfg', fps: S.fps }); };
  setMonitor.onchange = () => send({ t: 'cfg', fit: setMonitor.value === 'off' });
  setDraw.onchange = () => { S.draw = setDraw.checked; if (!S.draw && eraser) toggleEraser(); saveSettings(); applyUi(); };
  setSide.onchange = () => { S.side = setSide.value; saveSettings(); applyUi(); };
  setAutoKb.onchange = () => { S.autoKb = setAutoKb.checked; saveSettings(); };
  setStats.onchange = () => { S.stats = setStats.checked; saveSettings(); applyUi(); };
  $('#setReconnect').onclick = () => { settingsEl.hidden = true; kicked = false; if (ws) ws.close(); else connect(); };
  $('#setClose').onclick = () => { settingsEl.hidden = true; };

  // ---------------------------------------------------------------- browser behaviour
  // The handwriting pad keeps the browser's own behaviour so the tablet's handwriting recognition works there.
  const allowDefault = (t) => t && t.closest && t.closest('#settings, #overlay, #fkbPad');
  for (const type of ['touchstart', 'touchmove']) {
    document.addEventListener(type, (e) => { if (!allowDefault(e.target)) e.preventDefault(); }, { passive: false });
  }
  for (const type of ['gesturestart', 'gesturechange', 'contextmenu', 'dblclick', 'selectstart']) {
    document.addEventListener(type, (e) => { if (!allowDefault(e.target)) e.preventDefault(); });
  }

  let wakeLock = null;
  async function keepAwake() {
    if (wakeLock || !('wakeLock' in navigator)) return;
    try {
      wakeLock = await navigator.wakeLock.request('screen');
      wakeLock.addEventListener('release', () => { wakeLock = null; });
    } catch { /* not allowed right now */ }
  }

  document.addEventListener('visibilitychange', () => {
    if (document.visibilityState === 'visible') {
      keepAwake();
      if (!ws && !kicked) connect();
    } else {
      if (penDown) { penDown = false; send({ t: 'pen', e: 'leave' }); }
      resetInput();
      send({ t: 'rel' });
      clearTimeout(retry);
      if (ws) ws.close(); // so the PC gets its own monitors back while this device is put away
    }
  });

  // Browsers only allow full screen right after a tap. That tap is not passed on to the PC.
  let fullscreenRefused = false;
  function canFullscreen() {
    return document.fullscreenEnabled && !document.fullscreenElement && !fullscreenRefused
      && !matchMedia('(display-mode: fullscreen), (display-mode: standalone)').matches;
  }
  document.addEventListener('pointerup', async (e) => {
    if (e.pointerType === 'mouse' || !canFullscreen() || !(approved || e.target.id === 'again')) return;
    try { await document.documentElement.requestFullscreen({ navigationUI: 'hide' }); }
    catch { fullscreenRefused = true; return; }
    try { await screen.orientation.lock('landscape'); } catch { /* not on this device */ }
  }, true);

  applyUi();
  layout();
  connect();
})();
