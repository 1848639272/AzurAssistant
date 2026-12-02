// AzurAssistant cloud-game bridge, injected into the top-level page. Read-only: it never changes the page's DOM,
// globals or prototypes and never cancels or alters an event. It copies the game picture into a shared buffer the
// assistant posted, reports page state every 500 ms (game geometry, visibility, disconnect texts, the page's network
// line and menu quality), and reports pointer-lock results, focus changes and a performance line (passive listeners).
(() => {
  'use strict';
  if (window.top !== window) return;
  const webview = window.chrome && window.chrome.webview;
  if (!webview) return;

  const post = (message) => { try { webview.postMessage(message); } catch (e) { /* host gone */ } };
  let rules = { gameElementIds: ['WelinkGameVideo'], disconnectedClassPrefix: '_disconnected_', fatal: [], transient: [], notInGame: [] };
  let buffer = null;
  let bufferBytes = 0;
  let animationFrames = 0;
  let textDirty = true;
  let pageText = '';
  let scratch = null;
  let scratchContext = null;

  // Rendering smoothness: gaps between animation frames (a capture on the main thread shows up as a long gap).
  let lastFrameAt = 0, gaps33 = 0, gaps50 = 0, maxGap = 0;
  const tick = (now) => {
    animationFrames++;
    if (lastFrameAt) {
      const gap = now - lastFrameAt;
      if (gap > 33) gaps33++;
      if (gap > 50) gaps50++;
      if (gap > maxGap) maxGap = gap;
    }
    lastFrameAt = now;
    requestAnimationFrame(tick);
  };
  requestAnimationFrame(tick);

  // Input delay: how long the user's keys and clicks waited before the page could handle them (listen only). Every
  // tenth mouse move is sampled; key, button and wheel events all are.
  let inputDelays = [];
  let moveCount = 0;
  const noteInput = (e) => {
    if (!e.isTrusted) return;
    if (e.type === 'mousemove' && (++moveCount % 10) !== 0) return;
    const delay = performance.now() - e.timeStamp;
    if (delay >= 0 && delay < 5000 && inputDelays.length < 4000) inputDelays.push(delay);
  };
  for (const type of ['keydown', 'keyup', 'mousedown', 'mouseup', 'wheel', 'mousemove'])
    window.addEventListener(type, noteInput, { capture: true, passive: true });

  webview.addEventListener('sharedbufferreceived', (event) => {
    try { buffer = event.getBuffer(); bufferBytes = buffer.byteLength; } catch (e) { buffer = null; bufferBytes = 0; }
  });
  webview.addEventListener('message', (event) => {
    const message = event.data;
    if (!message || typeof message !== 'object') return;
    if (message.type === 'rules' && message.rules) { rules = message.rules; textDirty = true; report(); }
    else if (message.type === 'capture') capture(message.id);
    else if (message.type === 'capture-mode') captureMode = message.mode === 'main' ? 'main' : 'auto';
    else if (message.type === 'perf-interval') perfSeconds = Math.max(10, Math.min(120, Number(message.seconds) || 60));
  });

  // Identity per game element without touching the element: a new stream recreates the element and gets a new uid.
  const uids = new WeakMap();
  let nextUid = 1;
  const uidOf = (el) => { let uid = uids.get(el); if (!uid) { uid = nextUid++; uids.set(el, uid); } return uid; };
  const isMedia = (el) => el instanceof HTMLVideoElement || el instanceof HTMLCanvasElement;
  const nativeSize = (el) => el instanceof HTMLVideoElement ? [el.videoWidth, el.videoHeight]
    : el instanceof HTMLCanvasElement ? [el.width, el.height] : [0, 0];
  function shown(el) {
    const r = el.getBoundingClientRect();
    if (r.width <= 0 || r.height <= 0) return false;
    const style = getComputedStyle(el);
    return style.visibility !== 'hidden' && style.display !== 'none';
  }
  function findGame() {
    for (const id of rules.gameElementIds || []) {
      const el = document.getElementById(id);
      if (el && isMedia(el) && shown(el)) return el;
    }
    let best = null;
    let bestArea = 0;
    for (const el of document.querySelectorAll('video,canvas')) {
      if (!shown(el)) continue;
      const [w, h] = nativeSize(el);
      const r = el.getBoundingClientRect();
      const area = r.width * r.height;
      if (w > 0 && h > 0 && area >= 200000 && area > bestArea) { best = el; bestArea = area; }
    }
    return best;
  }
  function describe(el) {
    if (!el) return null;
    const r = el.getBoundingClientRect();
    const [w, h] = nativeSize(el);
    const game = { kind: el.tagName.toLowerCase(), id: el.id || '', uid: uidOf(el), w, h, x: r.left, y: r.top, cw: r.width, ch: r.height };
    if (el instanceof HTMLVideoElement) {
      game.paused = el.paused;
      try { game.frames = el.getVideoPlaybackQuality().totalVideoFrames; } catch (e) { /* unsupported */ }
    }
    return game;
  }

  // With 「网络状态 = 详细」 (or 简洁) the page shows a line such as "延迟：26ms 丢包率：0% 带宽率：0.9MB/s FPS：30". Its
  // element is found once and then read directly, so its updates do not make the whole page text be re-read.
  let netEl = null;
  let netSearchAt = -1e9;
  const netPattern = /延迟\s*[:：]\s*\d/;
  function findNetLine() {
    const walker = document.createTreeWalker(document.body, NodeFilter.SHOW_TEXT);
    for (let node = walker.nextNode(); node; node = walker.nextNode()) {
      if ((node.nodeValue || '').indexOf('延迟') < 0) continue;
      let el = node.parentElement;
      for (let depth = 0; el && el !== document.body && depth < 4; depth++, el = el.parentElement) {
        const t = el.textContent || '';
        if (t.length < 300 && netPattern.test(t) && /丢包|FPS|帧|带宽/i.test(t)) return el;
      }
    }
    return null;
  }
  function netLine() {
    if (netEl && (!netEl.isConnected || !netPattern.test(netEl.textContent || ''))) netEl = null;
    if (!netEl && document.body && pageText.indexOf('延迟') >= 0) {
      const now = performance.now();
      if (now - netSearchAt >= 2000) { netSearchAt = now; netEl = findNetLine(); }
    }
    return netEl ? (netEl.textContent || '').replace(/\s+/g, ' ').trim().slice(0, 300) : '';
  }

  // The selected picture quality, network display and frame rate, visible only while the floating-ball menu is open.
  // The page marks the selected option with an "_active_" class.
  const menuGroups = [['quality', ['标清', '高清', '超清', '原画']], ['netMode', ['关闭', '简洁', '详细']], ['fps', ['30帧', '60帧']]];
  function menuChoices() {
    if (pageText.indexOf('画质') < 0 && pageText.indexOf('网络状态') < 0) return null;
    let found = null;
    for (const el of document.querySelectorAll('[class*="active"]')) {
      const t = (el.textContent || '').replace(/\s+/g, '');
      if (!t || t.length > 12) continue;
      for (const [name, options] of menuGroups) {
        const option = options.find(o => t.startsWith(o));
        if (!option) continue;
        // The parent row must hold another option of the same group (a lone "关闭" elsewhere is not the setting).
        const row = (el.parentElement && el.parentElement.textContent) || '';
        if (!options.some(o => o !== option && row.indexOf(o) >= 0)) continue;
        (found = found || {})[name] = option;
      }
    }
    return found;
  }

  const observer = new MutationObserver((records) => {
    if (textDirty) return;
    for (const r of records) if (!netEl || !netEl.contains(r.target)) { textDirty = true; return; }
  });
  (function observe() {
    if (document.body) observer.observe(document.body, { subtree: true, childList: true, characterData: true, attributes: true, attributeFilter: ['class', 'style', 'hidden'] });
    else setTimeout(observe, 100);
  })();

  function hits(list) {
    const found = [];
    for (const rule of list || []) {
      if (!rule.text) continue;
      const i = pageText.indexOf(rule.text);
      if (i >= 0) found.push({ text: rule.text, snippet: pageText.slice(Math.max(0, i - 40), i + rule.text.length + 40).replace(/\s+/g, ' ') });
    }
    return found;
  }
  function disconnectedText() {
    const prefix = rules.disconnectedClassPrefix;
    if (!prefix) return '';
    for (const el of document.querySelectorAll('[class*="' + prefix + '"]')) {
      if (shown(el)) return ((el.innerText || '').trim().replace(/\s+/g, ' ') || '(无文字)').slice(0, 200);
    }
    return '';
  }

  const label = (el) => el ? (el.id || el.tagName.toLowerCase()) : '';
  let mouseDowns = 0;
  let lastDownAt = -1e9;
  let lastLockTarget = '';
  document.addEventListener('mousedown', () => { mouseDowns++; lastDownAt = performance.now(); }, { capture: true, passive: true });
  document.addEventListener('pointerlockchange', () => {
    const el = document.pointerLockElement;
    if (el) lastLockTarget = el.id || '';
    post({ type: 'lock', ev: 'change', locked: !!el, target: label(el), focus: document.hasFocus(), downs: mouseDowns });
  }, true);
  // sinceDown tells the host whether the refused request came from a click (then a retry cannot help) or from the
  // page re-locking on its own after a menu closed (WebView2 may require a click for that; the host can supply one).
  document.addEventListener('pointerlockerror', () => {
    post({ type: 'lock', ev: 'error', focus: document.hasFocus(), downs: mouseDowns, active: label(document.activeElement),
      sinceDown: performance.now() - lastDownAt, last: lastLockTarget });
  }, true);
  // Modern Chromium also rejects the requestPointerLock() promise with the reason; the page may leave it unhandled.
  window.addEventListener('unhandledrejection', (event) => {
    const r = event.reason;
    const text = String(r && r.name ? r.name + ': ' + r.message : r);
    if (/pointer ?lock/i.test(text)) post({ type: 'lock', ev: 'rejected', text: text.slice(0, 300), focus: document.hasFocus(),
      sinceDown: performance.now() - lastDownAt, last: lastLockTarget });
  });
  window.addEventListener('focus', () => post({ type: 'pagefocus', focused: true }));
  window.addEventListener('blur', () => post({ type: 'pagefocus', focused: false, locked: !!document.pointerLockElement }));

  // While the user plays, the assistant must not press F into the chat box (the SDK focuses a hidden text field for
  // chat and IME input) and must not send keys while the window is not the user's. Reported at once on every change.
  const plainInputs = ['button', 'checkbox', 'radio', 'range', 'submit', 'reset', 'image', 'file', 'color'];
  const isTextField = (el) => !!el && (el.isContentEditable || el instanceof HTMLTextAreaElement
    || (el instanceof HTMLInputElement && !plainInputs.includes(el.type)));
  let composing = false;
  const focusInfo = () => ({ focus: document.hasFocus(), active: label(document.activeElement), typing: isTextField(document.activeElement), composing });
  const reportFocus = () => post(Object.assign({ type: 'inputfocus' }, focusInfo()));
  document.addEventListener('focusin', reportFocus, { capture: true, passive: true });
  document.addEventListener('focusout', () => setTimeout(reportFocus, 0), { capture: true, passive: true });
  document.addEventListener('compositionstart', () => { composing = true; reportFocus(); }, { capture: true, passive: true });
  document.addEventListener('compositionend', () => { composing = false; reportFocus(); }, { capture: true, passive: true });
  window.addEventListener('focus', reportFocus);
  window.addEventListener('blur', () => { composing = false; reportFocus(); });

  let longTasks = 0;
  let longTaskMs = 0;
  try {
    new PerformanceObserver((list) => { for (const e of list.getEntries()) { longTasks++; longTaskMs += e.duration; } })
      .observe({ type: 'longtask', buffered: false });
  } catch (e) { longTasks = -1; }
  // Every minute; every 30 seconds while the real-time assist runs (the host sends 'perf-interval').
  // Checked every 5 seconds, so a changed interval applies at once.
  let perfSeconds = 60;
  let perfLast = { at: performance.now(), raf: 0, frames: -1, dropped: -1 };
  const percentile = (sorted, p) => sorted.length ? sorted[Math.min(sorted.length - 1, Math.ceil(sorted.length * p) - 1)] : -1;
  function perfTick() {
    const now = performance.now();
    if (now - perfLast.at < perfSeconds * 1000 - 50) return;
    const el = findGame();
    // The game picture is a canvas; a hidden <video> behind it (if the SDK uses one) still tells the decoded frame rate.
    const video = el instanceof HTMLVideoElement ? el : Array.from(document.querySelectorAll('video')).find(v => v.srcObject || v.src);
    let frames = -1;
    let dropped = -1;
    if (video) {
      try { const q = video.getVideoPlaybackQuality(); frames = q.totalVideoFrames; dropped = q.droppedVideoFrames; } catch (e) { /* unsupported */ }
    }
    const seconds = (now - perfLast.at) / 1000;
    const delays = inputDelays.sort((a, b) => a - b);
    if (el && seconds > 0) {
      post({
        type: 'perf', seconds, raf: (animationFrames - perfLast.raf) / seconds,
        videoFps: frames >= 0 && perfLast.frames >= 0 ? (frames - perfLast.frames) / seconds : -1,
        dropped: dropped >= 0 && perfLast.dropped >= 0 ? dropped - perfLast.dropped : -1,
        longTasks, longTaskMs: Math.round(longTaskMs), locked: !!document.pointerLockElement,
        gaps33, gaps50, maxGap: Math.round(maxGap),
        inputs: delays.length, inputP50: percentile(delays, 0.5), inputP95: percentile(delays, 0.95), inputMax: delays.length ? delays[delays.length - 1] : -1,
        capture: captureMode, worker: workerState()
      });
    }
    longTasks = longTasks < 0 ? -1 : 0;
    longTaskMs = 0;
    gaps33 = gaps50 = maxGap = 0;
    inputDelays = [];
    perfLast = { at: now, raf: animationFrames, frames, dropped };
  }
  setInterval(perfTick, 5000);

  function report() {
    if (textDirty && document.body) { pageText = (document.body.innerText || '').slice(0, 20000); textDirty = false; }
    post({
      type: 'state', href: location.href, visibility: document.visibilityState, focus: document.hasFocus(),
      active: label(document.activeElement), typing: isTextField(document.activeElement), composing,
      innerWidth: window.innerWidth, innerHeight: window.innerHeight, dpr: window.devicePixelRatio, raf: animationFrames,
      game: describe(findGame()), fatal: hits(rules.fatal), transient: hits(rules.transient), notInGame: hits(rules.notInGame),
      disconnected: disconnectedText(), hasBuffer: !!buffer, locked: !!document.pointerLockElement,
      net: netLine(), menu: menuChoices()
    });
  }
  setInterval(report, 500);

  // Frame capture. "main" draws the game into a CPU canvas and reads it back on the main thread, blocking the SDK
  // (drawing, forwarding keys) for 20–50 ms per frame. "auto" only takes a GPU snapshot there and lets a worker read the
  // pixels; it falls back to "main" for good after 3 failures in a row or when the page does not allow a worker.
  let captureMode = 'auto';
  let worker = null;
  let workerBroken = '';
  let workerFailures = 0;
  const workerPending = new Map();
  const workerSource = `
    let canvas = null, context = null;
    self.onmessage = (event) => {
      const { id, bitmap } = event.data;
      const started = performance.now();
      try {
        const w = bitmap.width, h = bitmap.height;
        if (!canvas || canvas.width !== w || canvas.height !== h) {
          canvas = new OffscreenCanvas(w, h);
          context = canvas.getContext('2d', { willReadFrequently: true });
        }
        context.clearRect(0, 0, w, h);
        context.drawImage(bitmap, 0, 0);
        bitmap.close();
        const data = context.getImageData(0, 0, w, h).data;
        const step = 4 * Math.max(1, Math.floor((w * h) / 997));
        let opaque = 0;
        for (let i = 3; i < data.length && opaque < 8; i += step) if (data[i] !== 0) opaque++;
        if (opaque === 0) { self.postMessage({ id, ok: false, error: 'blank' }); return; }
        self.postMessage({ id, ok: true, w, h, pixels: data.buffer, ms: performance.now() - started }, [data.buffer]);
      } catch (error) {
        try { bitmap.close(); } catch (e) { /* already closed */ }
        self.postMessage({ id, ok: false, error: String((error && error.name) || error) });
      }
    };`;
  const workerState = () => workerBroken ? 'fallback:' + workerBroken : worker ? 'on' : 'off';

  function breakWorker(reason) {
    if (workerBroken) return;
    workerBroken = reason || 'unknown';
    try { if (worker) worker.terminate(); } catch (e) { /* gone */ }
    worker = null;
    post({ type: 'capture-fallback', reason: workerBroken });
    // Requests in flight are answered on the main thread so the assistant is not kept waiting.
    for (const [id] of workerPending) captureMain(id, 'main');
    workerPending.clear();
  }

  function ensureWorker() {
    if (worker || workerBroken) return worker;
    try {
      worker = new Worker(URL.createObjectURL(new Blob([workerSource], { type: 'text/javascript' })));
      worker.onmessage = onWorkerFrame;
      worker.onerror = (e) => breakWorker('worker-error:' + ((e && e.message) || ''));
    } catch (error) { breakWorker('no-worker:' + String((error && error.name) || error)); }
    return worker;
  }

  function onWorkerFrame(event) {
    const m = event.data || {};
    const pending = workerPending.get(m.id);
    if (!pending) return;
    workerPending.delete(m.id);
    if (!m.ok) {
      if (++workerFailures >= 3) breakWorker(m.error);
      captureMain(m.id, 'main');
      return;
    }
    const copyStarted = performance.now();
    const { w, h, game } = pending;
    const bytes = w * h * 4;
    if (!buffer || bufferBytes < bytes || m.w !== w || m.h !== h) { captureMain(m.id, 'main'); return; }
    new Uint8Array(buffer, 0, bytes).set(new Uint8Array(m.pixels, 0, bytes));
    workerFailures = 0;
    const mainMs = pending.mainMs + (performance.now() - copyStarted);
    post({ type: 'frame', id: m.id, ok: true, w, h, game, ms: performance.now() - pending.started, mainMs, workerMs: m.ms,
      method: 'worker', raf: animationFrames });
  }

  function capture(id) {
    const el = findGame();
    if (!el) { post({ type: 'frame', id, ok: false, error: 'no-game' }); return; }
    if (captureMode === 'auto' && typeof createImageBitmap === 'function' && ensureWorker()) captureWorker(id, el);
    else captureMain(id, workerBroken && captureMode === 'auto' ? 'main-fallback' : 'main');
  }

  function captureWorker(id, el) {
    const started = performance.now();
    const game = describe(el);
    const w = game.w, h = game.h;
    if (!w || !h) { post({ type: 'frame', id, ok: false, error: 'no-size', game }); return; }
    if (!buffer || bufferBytes < w * h * 4) { post({ type: 'frame', id, ok: false, error: buffer ? 'buffer-small' : 'no-buffer', game }); return; }
    let snapshot;
    try { snapshot = createImageBitmap(el); }
    catch (error) { breakWorker('snapshot:' + String((error && error.name) || error)); captureMain(id, 'main'); return; }
    const mainMs = performance.now() - started;
    workerPending.set(id, { started, game, w, h, mainMs });
    snapshot.then((bitmap) => {
      if (!workerPending.has(id) || !worker) { try { bitmap.close(); } catch (e) { /* closed */ } return; }
      const pending = workerPending.get(id);
      pending.w = bitmap.width;
      pending.h = bitmap.height;
      worker.postMessage({ id, bitmap }, [bitmap]);
    }, (error) => {
      if (!workerPending.delete(id)) return;
      if (++workerFailures >= 3) breakWorker('snapshot:' + String((error && error.name) || error));
      captureMain(id, 'main');
    });
  }

  function captureMain(id, method) {
    const started = performance.now();
    const el = findGame();
    if (!el) { post({ type: 'frame', id, ok: false, error: 'no-game' }); return; }
    const game = describe(el);
    const w = game.w;
    const h = game.h;
    if (!w || !h) { post({ type: 'frame', id, ok: false, error: 'no-size', game }); return; }
    const bytes = w * h * 4;
    if (!buffer || bufferBytes < bytes) { post({ type: 'frame', id, ok: false, error: buffer ? 'buffer-small' : 'no-buffer', game }); return; }
    try {
      if (!scratch || scratch.width !== w || scratch.height !== h) {
        scratch = new OffscreenCanvas(w, h);
        scratchContext = scratch.getContext('2d', { willReadFrequently: true });
      }
      scratchContext.clearRect(0, 0, w, h);
      scratchContext.drawImage(el, 0, 0, w, h);
      const data = scratchContext.getImageData(0, 0, w, h).data;
      // A WebGL canvas without a preserved drawing buffer reads back fully transparent: report it so the host can fall back.
      const step = 4 * Math.max(1, Math.floor((w * h) / 997));
      let opaque = 0;
      for (let i = 3; i < data.length && opaque < 8; i += step) if (data[i] !== 0) opaque++;
      if (opaque === 0) { post({ type: 'frame', id, ok: false, error: 'blank', game }); return; }
      new Uint8Array(buffer, 0, bytes).set(data);
      const ms = performance.now() - started;
      post({ type: 'frame', id, ok: true, w, h, game, ms, mainMs: ms, method, raf: animationFrames });
    } catch (error) {
      post({ type: 'frame', id, ok: false, error: String((error && error.name) || error), game });
    }
  }

  post({ type: 'hello', href: location.href });
})();
