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


  setInterval(() => {
    if (!browserCount && !fixedCount) return;
    post({ type: 'mousefix-stats', browserSum, browserCount, fixedSum, fixedCount, dpr: window.devicePixelRatio, enabled, virtual });
    browserSum = browserCount = fixedSum = fixedCount = 0;
  }, 5000);
})();
