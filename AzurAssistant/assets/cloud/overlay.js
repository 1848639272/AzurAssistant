// AzurAssistant cloud-game overlay, injected into the top-level page: the UID mask of the real-time assist, the status
// border, the floating log and a notice line, drawn on top of the game picture and placed by the game element's own
// position, so it lines up in every layout.
//   · pointer-events: none — clicks, the mouse lock and the assistant's "is this button on top" check pass through;
//   · a sibling of <body>: the assistant reads <body> text for queue / kick / time messages, and log lines must never
//     be taken for those;
//   · only <div> and <img>, never a canvas or video, so it is never mistaken for the game picture. Captures come from
//     the game element itself, so recognition still sees the original picture.
// Text is set with textContent only.
(() => {
  'use strict';
  if (window.top !== window) return;
  const webview = window.chrome && window.chrome.webview;
  if (!webview) return;

  let gameIds = ['WelinkGameVideo'];
  let uid = null;      // { src, x, y, w, h } in 1920×1080 reference pixels
  let status = null;   // { color, heading, lines: [...newest first], scale }
  let notice = null;   // { text, color, ms, id, until } — one line, e.g. 「已记录第 5 个点」
  let noticeTimer = 0, noticeReported = -1;
  let root = null, mask = null, border = null, panel = null, content = null, heading = null, list = null, note = null;
  const active = () => !!(uid || status || notice);
  let frame = 0;
  let lastKey = '';

  const shown = (el) => {
    const r = el.getBoundingClientRect();
    if (r.width <= 0 || r.height <= 0) return false;
    const s = getComputedStyle(el);
    return s.visibility !== 'hidden' && s.display !== 'none';
  };
  function findGame() {
    for (const id of gameIds) {
      const el = document.getElementById(id);
      if (el && (el instanceof HTMLVideoElement || el instanceof HTMLCanvasElement) && shown(el)) return el;
    }
    let best = null, bestArea = 0;
    for (const el of document.querySelectorAll('video,canvas')) {
      if (!shown(el)) continue;
      const r = el.getBoundingClientRect();
      const area = r.width * r.height;
      if (area >= 200000 && area > bestArea) { best = el; bestArea = area; }
    }
    return best;
  }

  // The official page's game layer paints above an ordinary z-index, so the overlay goes into the browser's top layer
  // (a manual popover: above every z-index, never closed by Esc or clicks); the highest z-index is the fallback.
  const popover = typeof HTMLElement.prototype.showPopover === 'function';
  function raise() {
    if (!popover || !root || !root.isConnected) return;
    try {
      if (root.matches(':popover-open')) root.hidePopover();
      root.showPopover();
    } catch (e) { }
  }
  // A later top-layer element (the page going full screen, a dialog) would paint above; get back on top.
  document.addEventListener('fullscreenchange', () => { if (active()) raise(); }, true);

  function build() {
    if (root && root.isConnected) return;
    root = document.createElement('div');
    root.setAttribute('data-azur-overlay', '');
    if (popover) root.setAttribute('popover', 'manual');
    // Explicit values for everything the popover defaults would set (inset/margin/border/padding/background/overflow).
    root.style.cssText = 'position:fixed;inset:auto;left:0;top:0;width:0;height:0;margin:0;padding:0;border:0;background:transparent;'
      + 'overflow:visible;pointer-events:none;z-index:2147483647;color:inherit;';
    mask = document.createElement('img');
    mask.style.cssText = 'position:fixed;display:none;pointer-events:none;user-select:none;';
    mask.draggable = false;
    border = document.createElement('div');
    border.style.cssText = 'position:fixed;display:none;box-sizing:border-box;border:2px solid transparent;pointer-events:none;';
    panel = document.createElement('div');
    panel.style.cssText = 'position:fixed;display:none;overflow:hidden;pointer-events:none;';
    content = document.createElement('div');
    content.style.cssText = 'position:absolute;left:0;top:0;transform-origin:0 0;display:flex;flex-direction:column;justify-content:flex-end;overflow:hidden;'
      + 'font:12px/14px "Microsoft YaHei UI","Segoe UI",sans-serif;color:#fff;text-shadow:0 1px 3px #000,0 0 2px #000;';
    list = document.createElement('div');
    heading = document.createElement('div');
    heading.style.cssText = 'font-weight:500;margin-bottom:1px;';
    content.append(list, heading);
    panel.append(content);
    note = document.createElement('div');
    note.style.cssText = 'position:fixed;display:none;pointer-events:none;box-sizing:border-box;white-space:nowrap;overflow:hidden;'
      + 'text-overflow:ellipsis;text-align:center;color:#fff;border-radius:6px;padding:0 14px;'
      + 'font:600 16px/32px "Microsoft YaHei UI","Segoe UI",sans-serif;text-shadow:0 1px 2px rgba(0,0,0,.6);box-shadow:0 2px 10px rgba(0,0,0,.35);';
    root.append(border, panel, mask, note);
    mask.addEventListener('load', () => { reported = ''; });
    mask.addEventListener('error', () => { reported = ''; });
    document.documentElement.appendChild(root);
    raise();
  }

  // Tells the assistant whether the mask is really on top of the game picture (logged once per change).
  let reported = '', reportAt = 0;
  function report(game) {
    if (!uid || !game) return;
    const now = performance.now();
    if (now < reportAt) return;
    reportAt = now + 1000;
    const loaded = mask.complete && mask.naturalWidth > 0;
    const layer = popover && root.matches(':popover-open') ? 'top-layer' : 'page';
    // Hit-test the mask's centre with hit-testing briefly enabled (synchronous: no event can arrive in between).
    let onTop = false;
    const r = mask.getBoundingClientRect();
    if (r.width > 0 && r.height > 0) {
      mask.style.pointerEvents = 'auto';
      root.style.pointerEvents = 'auto';
      try { onTop = document.elementFromPoint(r.left + r.width / 2, r.top + r.height / 2) === mask; } catch (e) { }
      mask.style.pointerEvents = 'none';
      root.style.pointerEvents = 'none';
    }
    let z = '';
    for (let el = game; el && el !== document.documentElement; el = el.parentElement) {
      const s = getComputedStyle(el);
      if (s.zIndex !== 'auto') z += (z ? ',' : '') + s.zIndex;
    }
    const game2 = game.tagName.toLowerCase() + (game.id ? '#' + game.id : '');
    const key = [loaded, layer, onTop, game2, z].join('|');
    if (key === reported) return;
    reported = key;
    webview.postMessage({ type: 'overlay-state', loaded, layer, onTop, game: game2, z, x: Math.round(r.left), y: Math.round(r.top), w: Math.round(r.width), h: Math.round(r.height) });
  }

  function line(text) {
    const el = document.createElement('div');
    el.textContent = text;
    el.style.cssText = 'margin-bottom:1px;max-height:42px;overflow:hidden;word-break:break-all;';
    return el;
  }

  function place() {
    frame = 0;
    // visibility (not display) so the popover stays open in the top layer while nothing is shown.
    if (!active()) { if (root) root.style.visibility = 'hidden'; lastKey = ''; reported = ''; return; }
    build();
    const game = findGame();
    if (!game) { root.style.visibility = 'hidden'; lastKey = ''; schedule(); return; }
    root.style.visibility = '';
    const r = game.getBoundingClientRect();
    const key = [r.left, r.top, r.width, r.height].map(v => v.toFixed(2)).join(',');
    if (key !== lastKey) {
      lastKey = key;
      const sx = r.width / 1920, sy = r.height / 1080;
      if (uid) {
        // Same rounding as the local mask: the covered area never shrinks below the UID region.
        const left = Math.floor(uid.x * sx), top = Math.floor(uid.y * sy);
        const right = Math.ceil((uid.x + uid.w) * sx), bottom = Math.ceil((uid.y + uid.h) * sy);
        Object.assign(mask.style, { left: (r.left + left) + 'px', top: (r.top + top) + 'px', width: (right - left) + 'px', height: (bottom - top) + 'px' });
      }
      Object.assign(border.style, { left: r.left + 'px', top: r.top + 'px', width: r.width + 'px', height: r.height + 'px' });
      layoutPanel(r);
      layoutNote(r);
    }
    report(game);
    reportNote();
    schedule();
  }

  // The notice line: centred near the top of the game picture, scaled with it (readable in normal, collapsed, full screen).
  function layoutNote(r) {
    if (!notice) return;
    const fit = Math.max(.6, Math.min(1.6, Math.min(r.width / 1920, r.height / 1080) * 1.6));
    const width = Math.min(r.width * .8, 900 * fit);
    Object.assign(note.style, {
      left: (r.left + (r.width - width) / 2) + 'px', top: (r.top + r.height * .12) + 'px', width: width + 'px',
      fontSize: (16 * fit) + 'px', lineHeight: (32 * fit) + 'px'
    });
  }

  // Reports once per notice whether the line is really the topmost thing at its centre (self-test, diagnostics).
  function reportNote() {
    // Not in the same task that created the overlay: the top layer is only hit-tested after the next rendering update.
    if (!notice || noticeReported === notice.id || note.style.display === 'none' || performance.now() - notice.at < 50) return;
    const r = note.getBoundingClientRect();
    if (r.width <= 0 || r.height <= 0) return;
    noticeReported = notice.id;
    let onTop = false;
    note.style.pointerEvents = 'auto'; root.style.pointerEvents = 'auto';
    try { onTop = document.elementFromPoint(r.left + r.width / 2, r.top + r.height / 2) === note; } catch (e) { }
    note.style.pointerEvents = 'none'; root.style.pointerEvents = 'none';
    webview.postMessage({ type: 'notice-state', shown: true, onTop, x: Math.round(r.left), y: Math.round(r.top), w: Math.round(r.width), h: Math.round(r.height) });
  }

  function layoutPanel(r) {
    if (!status || !status.lines) return;
    // Same layout as the local floating log (GameStatusWindow.LayoutFor): left side, below the quest list.
    const fit = Math.min(r.width / 1920, r.height / 1080);
    const scale = fit * Math.min(200, Math.max(50, status.scale || 100)) / 100;
    const width = Math.min(270 * scale, r.width * 420 / 1920);
    const height = r.height * 495 / 1080;
    Object.assign(panel.style, { left: (r.left + r.width * 32 / 1920) + 'px', top: (r.top + r.height * 435 / 1080) + 'px', width: width + 'px', height: height + 'px' });
    Object.assign(content.style, { width: (width / scale) + 'px', height: (height / scale) + 'px', transform: 'scale(' + scale + ')' });
  }

  // Follow the game element every frame while something is shown (layout switches, 1080p lock, window resize).
  function schedule() { if (!frame && active()) frame = requestAnimationFrame(place); }

  function apply() {
    build();
    mask.style.display = uid ? '' : 'none';
    if (uid && mask.getAttribute('src') !== uid.src) mask.setAttribute('src', uid.src);
    border.style.display = status && status.color ? '' : 'none';
    if (status && status.color) border.style.borderColor = status.color;
    const showLog = !!(status && status.lines);
    panel.style.display = showLog ? '' : 'none';
    if (showLog) {
      heading.textContent = status.heading || '';
      heading.style.display = status.heading ? '' : 'none';
      // Newest last (at the bottom); older lines are cut off at the top.
      list.replaceChildren(...status.lines.slice(0, 40).reverse().map(line));
    }
    note.style.display = notice ? '' : 'none';
    if (notice) { note.textContent = String(notice.text || ''); note.style.background = notice.color || '#3A4650'; }
    lastKey = '';
    place();
  }

  function showNotice(n) {
    clearTimeout(noticeTimer);
    if (!n || !n.text) { notice = null; apply(); return; }
    notice = { text: n.text, color: n.color, id: n.id || Date.now(), at: performance.now() };
    apply();
    raise();
    noticeTimer = setTimeout(() => { notice = null; apply(); }, Math.max(500, Math.min(60000, Number(n.ms) || 3000)));
  }

  webview.addEventListener('message', (event) => {
    const m = event.data;
    if (!m || typeof m !== 'object' || m.type !== 'overlay') return;
    if (Array.isArray(m.gameIds) && m.gameIds.length) gameIds = m.gameIds;
    if ('uid' in m) uid = m.uid || null;
    if ('status' in m) status = m.status || null;
    if ('notice' in m) { showNotice(m.notice); return; }
    apply();
  });
})();
