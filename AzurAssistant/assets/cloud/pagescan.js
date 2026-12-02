// AzurAssistant cloud page scan. READ-ONLY: it reads the page and returns a description; it never changes the DOM,
// never clicks and never calls page functions. The host evaluates it through CDP Runtime.evaluate as
//   (<this function>)({ mode: 'scan' | 'snapshot' | 'probe', x, y })
// and decides itself what (if anything) to click, with real CDP mouse events.
(function (opts) {
  'use strict';
  opts = opts || {};
  const vw = window.innerWidth, vh = window.innerHeight;
  const clean = (s) => (s || '').replace(/\s+/g, ' ').trim();
  const clip = (s, n) => (s.length > n ? s.slice(0, n) + '…' : s);

  function visibleRect(el) {
    const r = el.getBoundingClientRect();
    if (r.width < 2 || r.height < 2) return null;
    const x1 = Math.max(0, r.left), y1 = Math.max(0, r.top), x2 = Math.min(vw, r.right), y2 = Math.min(vh, r.bottom);
    if (x2 - x1 < 2 || y2 - y1 < 2) return null;
    const style = getComputedStyle(el);
    if (style.visibility === 'hidden' || style.display === 'none' || Number(style.opacity) === 0) return null;
    return { x: x1, y: y1, w: x2 - x1, h: y2 - y1, full: { x: r.left, y: r.top, w: r.width, h: r.height } };
  }

  // True when the element is what a click at its visible centre would actually hit (not covered by another layer).
  function onTop(el, rect) {
    const hit = document.elementFromPoint(rect.x + rect.w / 2, rect.y + rect.h / 2);
    return !!hit && (hit === el || el.contains(hit));
  }

  // The open dialog (portal child of #dialog-root) that contains the element, if any.
  const dialogRoot = document.getElementById('dialog-root');
  function dialogOf(el) {
    if (!dialogRoot || !dialogRoot.contains(el)) return null;
    let node = el;
    while (node.parentElement && node.parentElement !== dialogRoot) node = node.parentElement;
    return node;
  }

  function ownText(el) {
    // The element's text without very long containers (a whole panel is not a button label).
    const t = clean(el.innerText || el.value || el.getAttribute('aria-label') || '');
    return t.length > 40 ? '' : t;
  }

  // The description of an image element, or of the first described image inside it (the floating ball is a div with images).
  function altOf(el) {
    if (!el || !el.getAttribute) return '';
    const own = clean(el.getAttribute('alt'));
    if (own) return own;
    const img = Array.from(el.querySelectorAll ? el.querySelectorAll('img[alt]') : []).find(i => clean(i.getAttribute('alt')));
    return img ? clean(img.getAttribute('alt')) : '';
  }

  function className(el) {
    const c = typeof el.className === 'string' ? el.className : (el.className && el.className.baseVal) || '';
    return clip(clean(c), 120);
  }

  const result = {
    href: location.href, path: location.pathname, title: document.title, vw, vh,
    buttons: [], images: [], dialogs: [], iframes: [], inputs: [],
  };

  // Clickable candidates: real buttons, links, role=button, and short-text pointer elements.
  const seen = new Set();
  const candidates = Array.from(document.querySelectorAll('button, [role="button"], a, input[type="button"], input[type="submit"]'));
  for (const el of document.querySelectorAll('div, span, p')) {
    // The assistant's own overlay (UID mask, status border, log lines; assets/cloud/overlay.js) is not part of the page.
    if (el.closest('[data-azur-overlay]')) continue;
    if (candidates.length > 1500) break;
    if (el.children.length > 3) continue;
    const t = clean(el.innerText);
    if (!t || t.length > 24) continue;
    const wanted = Array.isArray(opts.texts) && opts.texts.some(w => w && t.includes(w));
    if (wanted || getComputedStyle(el).cursor === 'pointer') candidates.push(el);
  }
  for (const el of candidates) {
    if (seen.has(el)) continue;
    seen.add(el);
    const rect = visibleRect(el);
    if (!rect) continue;
    const text = ownText(el);
    const dialog = dialogOf(el);
    result.buttons.push({
      text, tag: el.tagName.toLowerCase(), cls: className(el), id: el.id || '',
      x: rect.x, y: rect.y, w: rect.w, h: rect.h,
      top: onTop(el, rect), disabled: !!el.disabled || el.getAttribute('aria-disabled') === 'true',
      busy: !!el.querySelector('[class*="spinning"], [class*="loading"]'),
      dialog: dialog ? clip(clean(dialog.innerText), 300) : null,
    });
    if (result.buttons.length >= 200) break;
  }

  // Images with a description (the floating ball is <img alt="悬浮球"> inside a clickable div).
  for (const img of document.querySelectorAll('img[alt]')) {
    const alt = clean(img.getAttribute('alt'));
    if (!alt) continue;
    const holder = img.parentElement || img;
    const rect = visibleRect(holder);
    if (!rect) continue;
    result.images.push({ alt, cls: className(holder), x: rect.x, y: rect.y, w: rect.w, h: rect.h, top: onTop(holder, rect) });
    if (result.images.length >= 80) break;
  }

  if (dialogRoot) {
    for (const child of dialogRoot.children) {
      const rect = visibleRect(child) || visibleRect(child.firstElementChild || child);
      const text = clip(clean(child.innerText), 600);
      if (text || rect) result.dialogs.push({ text, cls: className(child) });
    }
  }

  // Embedded pages (captcha widgets and login forms usually live in iframes).
  for (const frame of document.querySelectorAll('iframe')) {
    const rect = visibleRect(frame);
    if (!rect) continue;
    result.iframes.push({ src: clip(frame.src || '', 200), x: rect.x, y: rect.y, w: rect.w, h: rect.h });
  }

  // Inputs (a visible phone / code field means a login form).
  for (const input of document.querySelectorAll('input, textarea')) {
    if (input.type === 'hidden') continue;
    const rect = visibleRect(input);
    if (!rect) continue;
    result.inputs.push({ type: input.type || '', placeholder: clip(clean(input.placeholder), 60), x: rect.x, y: rect.y, w: rect.w, h: rect.h });
    if (result.inputs.length >= 30) break;
  }

  // probe: what a click at (x, y) would hit, and the label of its clickable ancestor.
  if (opts.mode === 'probe') {
    const hit = document.elementFromPoint(opts.x, opts.y);
    let node = hit, label = '';
    for (let i = 0; node && i < 6; i++, node = node.parentElement) {
      const t = ownText(node) || altOf(node);
      if (t) { label = t; break; }
    }
    return { href: location.href, path: location.pathname, hit: hit ? hit.tagName.toLowerCase() + (hit.id ? '#' + hit.id : '') : '', label,
      dialog: hit && dialogOf(hit) ? clip(clean(dialogOf(hit).innerText), 300) : null };
  }

  // snapshot: a wider dump of every visible element with text, for diagnosing page changes.
  if (opts.mode === 'snapshot') {
    const all = [];
    for (const el of document.querySelectorAll('body *')) {
      if (all.length >= 600) break;
      if (el.tagName === 'SCRIPT' || el.tagName === 'STYLE') continue;
      const own = Array.from(el.childNodes).filter(n => n.nodeType === 3).map(n => n.textContent).join(' ');
      const text = clean(own);
      const alt = el.getAttribute('alt') || '';
      const isMedia = el.tagName === 'VIDEO' || el.tagName === 'CANVAS';
      if (!text && !alt && !isMedia && !el.id) continue;
      const rect = visibleRect(el);
      if (!rect) continue;
      all.push({ tag: el.tagName.toLowerCase(), id: el.id || '', cls: className(el), text: clip(text, 120), alt: clip(alt, 60),
        x: Math.round(rect.x), y: Math.round(rect.y), w: Math.round(rect.w), h: Math.round(rect.h),
        cursor: getComputedStyle(el).cursor === 'pointer' });
    }
    result.elements = all;
    result.bodyText = clip(clean(document.body ? document.body.innerText : ''), 4000);
  }
  return result;
})
