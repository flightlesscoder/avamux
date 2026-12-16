// avamux browser panes: where a link goes, shown in the lower-left corner while the pointer is on it (or the keyboard
// is), as browsers do. The native web view sits above everything avamux draws, so the bar is drawn by the page itself:
// one element in a closed shadow root, styled through the CSSOM (allowed under any Content-Security-Policy), outside
// <body>. A frame inside the page sends its links to the app, which shows them in the top page's bar.
(function () {
  'use strict';
  if (window.__avxLinkStatus) { window.__avxLinkStatus.on(); return; }
  var isTop = window === window.top;
  var handler = window.webkit && window.webkit.messageHandlers && window.webkit.messageHandlers.postAvWebViewMessage;
  var invoke = typeof window.invokeCSharpAction === 'function' ? window.invokeCSharpAction : null;
  var enabled = true, host = null, box = null, hideTimer = 0, shown = null, right = false, sentFromFrame = null;
  // Whether the link shown came from a frame (through the app): only then does a frame's "no link" take it away.
  var viaFrame = false;

  function linkOf(path) {
    for (var i = 0; i < path.length; i++) {
      var n = path[i];
      if (!n || n.nodeType !== 1) continue;
      var tag = n.localName;
      if (tag !== 'a' && tag !== 'area') continue;
      var h = n.href;
      // An SVG link's href is an animated string, relative to the document.
      if (h && typeof h === 'object' && 'baseVal' in h) { try { h = new URL(h.baseVal, document.baseURI).href; } catch (e) { h = h.baseVal; } }
      if (typeof h === 'string' && h) return h;
    }
    return null;
  }
  function readable(h) { try { return decodeURI(h); } catch (e) { return h; } }

  function dark() { try { return window.matchMedia('(prefers-color-scheme: dark)').matches; } catch (e) { return false; } }
  function build() {
    host = document.createElement('avx-link-status');
    host.setAttribute('data-avx-overlay', '');
    host.setAttribute('aria-hidden', 'true');
    var root = host.attachShadow({ mode: 'closed' });
    box = document.createElement('div');
    root.appendChild(box);
  }
  function place() {
    var d = dark();
    host.style.cssText = 'all:initial;position:fixed;bottom:0;z-index:2147483647;pointer-events:none;display:block;contain:layout style;' +
      (right ? 'right:0;left:auto;' : 'left:0;right:auto;');
    box.style.cssText = 'display:block;box-sizing:border-box;white-space:nowrap;overflow:hidden;text-overflow:ellipsis;' +
      'max-width:max(33vw, min(calc(100vw - 24px), 460px));padding:2px 8px 3px;' +
      'font:12px/1.45 system-ui,-apple-system,"Segoe UI",Ubuntu,Cantarell,sans-serif;letter-spacing:normal;text-align:left;' +
      'border:1px solid ' + (d ? '#5f6368' : '#d3d6da') + ';border-bottom:0;' + (right ? 'border-right:0;border-top-left-radius:5px;' : 'border-left:0;border-top-right-radius:5px;') +
      'background:' + (d ? 'rgba(40,41,45,.97)' : 'rgba(247,248,249,.97)') + ';color:' + (d ? '#e8eaed' : '#202124') + ';box-shadow:0 0 4px rgba(0,0,0,.14);';
  }

  function show(h) {
    if (!enabled || !isTop) return;
    clearTimeout(hideTimer); hideTimer = 0;
    if (!document.documentElement) return;
    if (!host) build();
    var wasHidden = !shown || !host.isConnected;
    if (shown !== h) { shown = h; box.textContent = readable(h); }
    if (!host.isConnected) document.documentElement.appendChild(host);
    if (wasHidden) right = false; // otherwise it stays on the side it moved to
    place();
  }
  function hide(now) {
    clearTimeout(hideTimer);
    var go = function () { hideTimer = 0; shown = null; if (host) host.style.display = 'none'; };
    if (now) go(); else hideTimer = setTimeout(go, 120); // moving from one link to the next does not flicker
  }

  // A frame's links go to the app, which passes them on to the top page (no message to the page's own listeners).
  function tell(h) {
    if (h === sentFromFrame) return;
    sentFromFrame = h;
    try { var s = JSON.stringify({ avx: 1, top: false, k: 'link', href: h }); if (handler) handler.postMessage(s); else if (invoke) invoke(s); } catch (e) { }
  }
  function point(h) { if (!enabled) return; if (isTop) { viaFrame = false; if (h) show(h); else hide(false); } else tell(h); }

  function onOver(e) { point(linkOf(e.composedPath ? e.composedPath() : [e.target])); }
  function onOut(e) { if (!e.relatedTarget) point(null); } // the pointer left the page
  function onMove(e) {
    // The bar moves out of the way, to the right, when the pointer comes near it; and back once it leaves.
    if (!isTop || !shown || !host || host.style.display === 'none') return;
    var r = box.getBoundingClientRect();
    var near = e.clientY >= r.top - 24 && (right ? e.clientX >= r.left - 24 : e.clientX <= r.right + 24);
    if (near) { right = !right; place(); }
  }
  function onFocus(e) {
    var t = e.composedPath ? e.composedPath()[0] : e.target;
    var visible = false;
    try { visible = t && t.matches && t.matches(':focus-visible'); } catch (x) { }
    if (visible) point(linkOf([t]));
  }
  function onBlur() { point(null); }

  document.addEventListener('mouseover', onOver, true);
  document.addEventListener('mouseout', onOut, true);
  document.addEventListener('mousemove', onMove, { capture: true, passive: true });
  document.addEventListener('focusin', onFocus, true);
  document.addEventListener('focusout', onBlur, true);
  window.addEventListener('pagehide', function () { hide(true); }, true);

  Object.defineProperty(window, '__avxLinkStatus', {
    value: {
      on: function () { enabled = true; },
      off: function () { enabled = false; hide(true); if (!isTop) tell(null); },
      // From the app: a link in a frame. A frame's "no link" may come after the page's own next link; then it is old news.
      show: function (h) { if (h) { show(String(h)); viaFrame = true; } else if (viaFrame) hide(false); },
    },
    configurable: true, enumerable: false, writable: true,
  });
})();
