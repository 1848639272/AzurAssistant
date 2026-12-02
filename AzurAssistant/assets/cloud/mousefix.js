// AzurAssistant cloud-game turning fix, injected into the top-level page. While the mouse is locked, the embedded
// browser on some machines reports wildly wrong movementX/movementY, so the camera spins at random. With the fix on:
//   1) Turning comes from the real mouse (Windows raw input), converted like Edge, and is delivered as mousemove events
//      on the locked element; the browser's own locked mousemove events are dropped.
//   2) Virtual pointer lock: requestPointerLock / exitPointerLock / pointerLockElement are answered by the assistant,
//      which hides the cursor and holds it over the game. The browser never locks, so its "press Esc to show the
//      cursor" bar never appears and re-locking after a menu closes needs no click.
// Generated mouse events carry the real Shift/Ctrl/Alt state: the Welink SDK releases a modifier that a mouse event
// says is not held. Clicks, wheel and keys pass through unchanged.
(() => {
  'use strict';
  if (window.top !== window) return;
  const webview = window.chrome && window.chrome.webview;
  if (!webview) return;
  const post = (m) => { try { webview.postMessage(m); } catch (e) { /* host gone */ } };

  let enabled = false;
  let last = { clientX: 0, clientY: 0, screenX: 0, screenY: 0, buttons: 0 };
  const mods = { shiftKey: false, ctrlKey: false, altKey: false, metaKey: false };
  let browserSum = 0, browserCount = 0, fixedSum = 0, fixedCount = 0;

  const setMods = (e) => { mods.shiftKey = e.shiftKey; mods.ctrlKey = e.ctrlKey; mods.altKey = e.altKey; mods.metaKey = e.metaKey; };

  const realRequest = Element.prototype.requestPointerLock;
  const realExit = Document.prototype.exitPointerLock;
  const lockDescriptor = Object.getOwnPropertyDescriptor(Document.prototype, 'pointerLockElement');
  let virtual = false;
  let vElement = null;
  let seq = 0;
  const pending = new Map();
  const style = document.createElement('style');
  style.textContent = 'html[data-azur-vlock], html[data-azur-vlock] * { cursor: none !important; }';
  const ensureStyle = () => { if (!style.isConnected) (document.head || document.documentElement).appendChild(style); };

  const isLocked = () => virtual ? !!vElement : !!(lockDescriptor && lockDescriptor.get.call(document));
  const fire = (type) => document.dispatchEvent(new Event(type, { bubbles: true }));

  if (lockDescriptor && lockDescriptor.get) {
    Object.defineProperty(Document.prototype, 'pointerLockElement', {
      configurable: true, enumerable: lockDescriptor.enumerable,
      get() { return virtual && this === document ? vElement : lockDescriptor.get.call(this); }
    });
  }
  Element.prototype.requestPointerLock = function (options) {
    if (!virtual) return realRequest.call(this, options);
    const el = this;
    if (vElement === el) return Promise.resolve();
    return new Promise((resolve, reject) => {
      const id = ++seq;
      const timer = setTimeout(() => answer(id, false, 'timeout'), 1500);
      pending.set(id, { el, resolve, reject, timer });
      post({ type: 'vlock-request', id });
    });
  };
  Document.prototype.exitPointerLock = function () {
    if (!virtual) return realExit.call(this);
    release('page');
  };

  function answer(id, ok, reason) {
    const p = pending.get(id);
    if (!p) return;
    pending.delete(id);
    clearTimeout(p.timer);
    if (ok && p.el.isConnected) {
      vElement = p.el;
      ensureStyle();
      document.documentElement.setAttribute('data-azur-vlock', '');
      fire('pointerlockchange');
      p.resolve();
    } else {
      fire('pointerlockerror');
      p.reject(new DOMException('Pointer lock refused by the assistant (' + (reason || 'not playing') + ').', 'NotAllowedError'));
    }
  }

  function release(reason) {
    if (!vElement) return;
    document.documentElement.removeAttribute('data-azur-vlock');
    vElement = null;
    post({ type: 'vlock-release', reason });
    fire('pointerlockchange');
  }

  // Runs before any page listener (window, capture phase, registered at document creation).
  window.addEventListener('mousemove', (e) => {
    if (!e.isTrusted) return;
    last = { clientX: e.clientX, clientY: e.clientY, screenX: e.screenX, screenY: e.screenY, buttons: e.buttons };
    setMods(e);
    if (!enabled || !isLocked()) return;
    browserSum += Math.abs(e.movementX) + Math.abs(e.movementY);
    browserCount++;
    e.stopImmediatePropagation();
  }, true);
  for (const type of ['mousedown', 'mouseup']) {
    window.addEventListener(type, (e) => { if (e.isTrusted) { last.buttons = e.buttons; setMods(e); } }, true);
  }
  for (const type of ['keydown', 'keyup']) {
    window.addEventListener(type, (e) => { if (e.isTrusted) setMods(e); }, true);
  }
  window.addEventListener('blur', () => {
    mods.shiftKey = mods.ctrlKey = mods.altKey = mods.metaKey = false;
    if (virtual) release('blur');
  });

  webview.addEventListener('message', (event) => {
    const m = event.data;
    if (!m || typeof m !== 'object') return;
    switch (m.type) {
      case 'mousefix':
        enabled = !!m.enabled;
        if (virtual && !m.virtualLock) release('mode');
        virtual = enabled && !!m.virtualLock;
        return;
      case 'vlock-grant': answer(m.id, !!m.ok, m.reason); return;
      case 'vlock-exit': release('host'); return;
      case 'rawmove': break;
      default: return;
    }
    if (!enabled) return;
    const target = virtual ? vElement : (lockDescriptor && lockDescriptor.get.call(document));
    if (!target || (!m.dx && !m.dy)) return;
    fixedSum += Math.abs(m.dx) + Math.abs(m.dy);
    fixedCount++;
    target.dispatchEvent(new MouseEvent('mousemove', {
      bubbles: true, cancelable: true, composed: true, view: window,
      clientX: last.clientX, clientY: last.clientY, screenX: last.screenX, screenY: last.screenY,
      movementX: m.dx, movementY: m.dy, buttons: last.buttons,
      shiftKey: mods.shiftKey, ctrlKey: mods.ctrlKey, altKey: mods.altKey, metaKey: mods.metaKey
    }));
  });

  // Camera turning for routes: mousemove events with an exact movementX on the game's input layer. The SDK adds each
  // event's movement (clamped to ±127) to the relative counter it sends, locked or not, so neither pointer lock nor the
  // browser's coordinate conversion is involved. No buttons or modifiers: the SDK releases a modifier an event says is up.
  // Called by the assistant through Runtime.evaluate (synchronous result), never by a page event.
  Object.defineProperty(window, '__azurAssistMove', {
    configurable: false, enumerable: false, writable: false,
    value: (dx, dy, ids) => {
      const target = (Array.isArray(ids) ? ids : []).map((id) => document.getElementById(id)).find(Boolean);
      if (!target) return { ok: false, reason: 'no-target' };
      const r = target.getBoundingClientRect();
      const cx = r.left + r.width / 2, cy = r.top + r.height / 2;
      let restX = Math.trunc(dx) || 0, restY = Math.trunc(dy) || 0, events = 0;
      while ((restX || restY) && events < 64) {
        const sx = Math.max(-127, Math.min(127, restX)), sy = Math.max(-127, Math.min(127, restY));
        target.dispatchEvent(new MouseEvent('mousemove', {
          bubbles: true, cancelable: true, composed: true, view: window,
          clientX: cx, clientY: cy, screenX: window.screenX + cx, screenY: window.screenY + cy,
          movementX: sx, movementY: sy, buttons: 0, shiftKey: false, ctrlKey: false, altKey: false, metaKey: false
        }));
        restX -= sx; restY -= sy; events++;
      }
      return { ok: restX === 0 && restY === 0, events, target: target.id || target.tagName.toLowerCase() };
    }
  });

  // Key watchdog: a key the assistant holds for navigation (W, or a short step) is released by the page itself when
  // the assistant does not renew or release it in time (assistant UI thread stalled, DevTools calls queued). The SDK
  // reads keyCode from document key events; a synthetic event gets its keyCode defined explicitly.
  const holds = new Map();
  function releaseHeld(code, reason) {
    const h = holds.get(code);
    if (!h) return;
    clearTimeout(h.timer);
    holds.delete(code);
    if (reason !== 'host') {
      const e = new KeyboardEvent('keyup', { key: h.key, code, bubbles: true, cancelable: true, composed: true });
      try { Object.defineProperty(e, 'keyCode', { get: () => h.keyCode }); Object.defineProperty(e, 'which', { get: () => h.keyCode }); } catch (x) { }
      (document.activeElement || document).dispatchEvent(e);
      post({ type: 'assist-watchdog', code, reason });
    }
  }
  webview.addEventListener('message', (event) => {
    const m = event.data;
    if (!m || typeof m !== 'object') return;
    if (m.type === 'assist-hold' && typeof m.code === 'string') {
      const old = holds.get(m.code);
      if (old) clearTimeout(old.timer);
      const ttl = Math.max(100, Math.min(5000, Number(m.ttl) || 1200));
      holds.set(m.code, { key: String(m.key || ''), keyCode: Number(m.keyCode) || 0, timer: setTimeout(() => releaseHeld(m.code, 'expired'), ttl) });
    } else if (m.type === 'assist-release') {
      if (typeof m.code === 'string') releaseHeld(m.code, 'host');
      else for (const code of [...holds.keys()]) releaseHeld(code, 'host');
    }
  });
  window.addEventListener('pagehide', () => { for (const code of [...holds.keys()]) releaseHeld(code, 'stream'); });

  setInterval(() => {
    if (!browserCount && !fixedCount) return;
    post({ type: 'mousefix-stats', browserSum, browserCount, fixedSum, fixedCount, dpr: window.devicePixelRatio, enabled, virtual });
    browserSum = browserCount = fixedSum = fixedCount = 0;
  }, 5000);
})();
