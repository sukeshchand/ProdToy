// The terminal screen of a Consolidated Launcher terminal tab. The page only
// draws and forwards: every decision about bytes (which key becomes what, what
// a paste does) is taken by the app, so it can be tested without a browser.
(function () {
  'use strict';
  var host = window.chrome && window.chrome.webview;
  function post(message) { if (host) host.postMessage(message); }

  function toBase64(bytes) {
    var text = '';
    for (var i = 0; i < bytes.length; i += 0x8000)
      text += String.fromCharCode.apply(null, bytes.subarray(i, i + 0x8000));
    return btoa(text);
  }
  function fromBase64(text) {
    var raw = atob(text), bytes = new Uint8Array(raw.length);
    for (var i = 0; i < raw.length; i++) bytes[i] = raw.charCodeAt(i);
    return bytes;
  }

  var term = new Terminal({
    allowProposedApi: true,
    cursorBlink: true,
    scrollback: 10000,
    fontFamily: 'Cascadia Mono, Consolas, monospace',
    fontSize: 13,
    windowsPty: { backend: 'conpty' }
  });
  var fit = new FitAddon.FitAddon();
  term.loadAddon(fit);
  var element = document.getElementById('t');
  term.open(element);

  var encoder = new TextEncoder();
  term.onData(function (data) { post({ t: 'in', d: toBase64(encoder.encode(data)) }); });
  term.onBinary(function (data) { post({ t: 'in', d: btoa(data) }); });
  term.onResize(function (size) { post({ t: 'size', cols: size.cols, rows: size.rows }); });
  term.onTitleChange(function (title) { post({ t: 'title', s: title }); });

  function copySelection() {
    post({ t: 'copy', s: term.getSelection() });
    term.clearSelection();
  }

  // Keys the app decides about. Returns the kind, or null for xterm's own handling.
  function special(ev) {
    var key = ev.key, ctrl = ev.ctrlKey, shift = ev.shiftKey, alt = ev.altKey;
    if (key === 'Enter' && (shift || ctrl) && !alt) return 'enter';
    if (ctrl && !alt && (key === 'v' || key === 'V')) return 'paste';
    if (shift && !ctrl && !alt && key === 'Insert') return 'paste';
    if (ctrl && !alt && (key === 'c' || key === 'C') && (shift || term.hasSelection())) return 'copy';
    if (ctrl && !shift && !alt && key === 'Insert' && term.hasSelection()) return 'copy';
    return null;
  }

  // A key taken on keydown is also swallowed on its keypress / keyup, so xterm
  // never sends a second, plain version of it.
  var swallow = null;
  term.attachCustomKeyEventHandler(function (ev) {
    if (ev.type === 'keydown') {
      var kind = special(ev);
      if (!kind) { swallow = null; return true; }
      swallow = ev.code;
      if (kind === 'enter') post({ t: 'key', k: 'Enter', c: ev.ctrlKey, s: ev.shiftKey, a: ev.altKey });
      else if (kind === 'paste') post({ t: 'paste' });
      else copySelection();
      ev.preventDefault();
      return false;
    }
    if (swallow !== null && ev.code === swallow) {
      if (ev.type === 'keyup') swallow = null;
      ev.preventDefault();
      return false;
    }
    return true;
  });

  // Right click: copy the selection when there is one, else paste.
  element.addEventListener('contextmenu', function (ev) {
    ev.preventDefault();
    if (term.hasSelection()) copySelection(); else post({ t: 'paste' });
  });

  // A dropped file: the app gets the real paths and types them in.
  document.addEventListener('dragover', function (ev) { ev.preventDefault(); });
  document.addEventListener('drop', function (ev) {
    ev.preventDefault();
    var files = ev.dataTransfer && ev.dataTransfer.files;
    if (files && files.length && host && host.postMessageWithAdditionalObjects)
      host.postMessageWithAdditionalObjects({ t: 'drop' }, files);
  });

  function applyLook(look) {
    if (look.fontFamily) term.options.fontFamily = look.fontFamily;
    if (look.fontSize) term.options.fontSize = look.fontSize;
    if (look.theme) {
      term.options.theme = look.theme;
      if (look.theme.background) document.body.style.background = look.theme.background;
    }
    refit();
  }

  function refit() {
    try { fit.fit(); } catch (e) { /* not laid out yet */ }
  }

  if (host) host.addEventListener('message', function (ev) {
    var m = ev.data;
    if (!m) return;
    switch (m.t) {
      case 'out': term.write(fromBase64(m.d)); break;
      case 'reset': term.reset(); break;
      case 'paste': term.paste(m.s); break;
      case 'look': applyLook(m); break;
      case 'focus': term.focus(); break;
      case 'note': term.write('\r\n\x1b[0m\x1b[90m' + m.s + '\x1b[0m\r\n'); break;
      case 'cursor': term.options.cursorBlink = !!m.on; break;
    }
  });

  var timer = null;
  new ResizeObserver(function () {
    clearTimeout(timer);
    timer = setTimeout(refit, 60);
  }).observe(element);

  refit();
  post({ t: 'ready', cols: term.cols, rows: term.rows });
})();
