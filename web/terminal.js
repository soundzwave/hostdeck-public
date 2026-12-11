'use strict';

// Bridge between xterm.js and SshView (C#). Messages are {t: type, ...}.
const host = window.chrome.webview;
const post = m => host.postMessage(m);
const el = document.getElementById('term');
let term = null, fit = null, copyOnSelect = true, baseFontSize = 14;

const theme = {
  background: '#16181d', foreground: '#d4d7dc', cursor: '#d4d7dc', cursorAccent: '#16181d',
  selectionBackground: '#3d5a8099',
  black: '#2b2d31', red: '#f0717b', green: '#7ec699', yellow: '#e6c07b',
  blue: '#61afef', magenta: '#c678dd', cyan: '#56b6c2', white: '#d4d7dc',
  brightBlack: '#6b7079', brightRed: '#ff8a92', brightGreen: '#98e0b0', brightYellow: '#f2d48f',
  brightBlue: '#82c0ff', brightMagenta: '#d99af0', brightCyan: '#77d1dc', brightWhite: '#ffffff',
};

function bytes(b64) {
  const bin = atob(b64);
  const out = new Uint8Array(bin.length);
  for (let i = 0; i < bin.length; i++) out[i] = bin.charCodeAt(i);
  return out;
}

// Status lines may carry server-provided text: strip control characters so they cannot inject escapes.
const clean = s => String(s).replace(/[\x00-\x1f\x7f-\x9f]/g, ' ');

function info(text, level) {
  const color = level === 'error' ? '31' : level === 'ok' ? '32' : '90';
  flushHeld();
  term.write(`\r\n\x1b[${color}m${clean(text)}\x1b[0m\r\n`);
}

function copySelection() {
  const s = term.getSelection();
  if (s) post({ t: 'copy', d: s });
}

let fitQueued = false;
function scheduleFit() {
  if (fitQueued) return;
  fitQueued = true;
  requestAnimationFrame(() => {
    fitQueued = false;
    if (!fit || el.clientWidth < 40 || el.clientHeight < 20) return; // hidden tab
    try { fit.fit(); } catch { }
  });
}

function setFontSize(size) {
  term.options.fontSize = Math.max(7, Math.min(40, size));
  scheduleFit();
}

// Output is decoded here (not by xterm) so the highlighter sees text; stream mode keeps split UTF-8 intact.
// While lines pour in, the highlighter keeps the unfinished one back until the next piece; once the output
// pauses for 50 ms (the prompt at the end), it goes out.
const decoder = new TextDecoder('utf-8');
let heldTimer = 0;
function flushHeld() {
  clearTimeout(heldTimer);
  heldTimer = 0;
  const t = Highlighter.flush();
  if (t) term.write(t);
}
function write(b64) {
  clearTimeout(heldTimer);
  term.write(Highlighter.process(decoder.decode(bytes(b64), { stream: true })));
  heldTimer = Highlighter.holding() ? setTimeout(flushHeld, 50) : 0;
}

// ── snippet picker (Ctrl+Shift+S): the chosen snippet is typed by the C# side, so MultiExec repeats it ──
let snippets = [], multiExec = false;
const snip = { box: document.getElementById('snip'), q: document.getElementById('snip-q'), list: document.getElementById('snip-list'), sel: 0, shown: [] };
const escHtml = s => String(s).replace(/[&<>"]/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;' })[c]);

function openSnippets() {
  snip.q.value = '';
  snip.sel = 0;
  renderSnippets();
  snip.box.classList.remove('hidden');
  snip.q.focus();
}

function closeSnippets() {
  snip.box.classList.add('hidden');
  term?.focus();
}

function renderSnippets() {
  const w = snip.q.value.trim().toLowerCase();
  snip.shown = snippets.filter(s => !w || s.name.toLowerCase().includes(w) || s.preview.toLowerCase().includes(w));
  snip.sel = Math.max(0, Math.min(snip.sel, snip.shown.length - 1));
  snip.list.innerHTML = snip.shown.length
    ? snip.shown.map((s, i) => `<div class="it${i === snip.sel ? ' sel' : ''}" data-i="${i}"><span class="nm">${escHtml(s.name)}</span><span class="pv">${escHtml(s.preview)}</span></div>`).join('')
    : `<div class="none">${escHtml(snippets.length ? t('Nothing found.') : t('No snippets yet.'))} <a data-manage>${escHtml(t('Add snippet'))}</a></div>`;
  document.getElementById('snip-me').innerHTML = multiExec ? `<span class="me">${escHtml(t('MultiExec: goes to all checked terminals'))}</span>` : '';
  snip.list.querySelector('.sel')?.scrollIntoView({ block: 'nearest' });
}

function sendSnippet(s) {
  if (!s) return;
  closeSnippets();
  post({ t: 'snippet', id: s.id });
}

snip.q.addEventListener('input', () => { snip.sel = 0; renderSnippets(); });
snip.q.addEventListener('keydown', e => {
  if (e.key === 'ArrowDown' || e.key === 'ArrowUp') {
    e.preventDefault();
    snip.sel += e.key === 'ArrowDown' ? 1 : -1;
    renderSnippets();
  } else if (e.key === 'Enter') { e.preventDefault(); sendSnippet(snip.shown[snip.sel]); }
  else if (e.key === 'Escape' || (e.ctrlKey && e.shiftKey && (e.key === 'S' || e.key === 's'))) { e.preventDefault(); closeSnippets(); }
});
snip.box.addEventListener('mousedown', e => {
  const it = e.target.closest('.it');
  if (it) { e.preventDefault(); sendSnippet(snip.shown[+it.dataset.i]); return; }
  if (e.target.closest('[data-manage]')) { e.preventDefault(); closeSnippets(); post({ t: 'cmd', c: 'snippets' }); }
});
el.addEventListener('mousedown', () => { if (!snip.box.classList.contains('hidden')) closeSnippets(); });

// ── search in the scrollback (Ctrl+Shift+F) ──
let search = null;
const find = { box: document.getElementById('find'), q: document.getElementById('find-q'), count: document.getElementById('find-count'), caseSensitive: false, regex: false };
const FIND_COLORS = {
  matchBackground: '#4a3d18', matchBorder: '#7a6428', matchOverviewRuler: '#f2c46d',
  activeMatchBackground: '#a8781e', activeMatchBorder: '#f2c46d', activeMatchColorOverviewRuler: '#ffd27a',
};

function openFind() {
  const selected = term.getSelection();
  if (selected && !selected.includes('\n')) find.q.value = selected;
  find.box.classList.remove('hidden');
  find.q.focus();
  find.q.select();
  if (find.q.value) runFind('next', true);
}

function closeFind() {
  find.box.classList.add('hidden');
  search?.clearDecorations();
  find.count.textContent = '';
  term?.focus();
}

function runFind(direction, incremental = false) {
  const text = find.q.value;
  find.q.classList.remove('bad');
  if (!text) { search.clearDecorations(); find.count.textContent = ''; return; }
  if (find.regex) {
    try { new RegExp(text); } catch { find.q.classList.add('bad'); find.count.textContent = t('invalid expression'); return; }
  }
  const options = { caseSensitive: find.caseSensitive, regex: find.regex, incremental, decorations: FIND_COLORS };
  const found = direction === 'prev' ? search.findPrevious(text, options) : search.findNext(text, options);
  if (!found) find.count.textContent = t('no matches');
}

find.q.addEventListener('input', () => runFind('next', true));
find.q.addEventListener('keydown', e => {
  if (e.key === 'Enter' || e.key === 'F3') { e.preventDefault(); runFind(e.shiftKey ? 'prev' : 'next'); }
  else if (e.key === 'Escape' || (e.ctrlKey && e.shiftKey && (e.key === 'F' || e.key === 'f'))) { e.preventDefault(); closeFind(); }
});
find.box.addEventListener('mousedown', e => {
  const b = e.target.closest('[data-find]');
  if (!b) return;
  e.preventDefault(); // keep the focus in the search field
  const action = b.dataset.find;
  if (action === 'close') { closeFind(); return; }
  if (action === 'case' || action === 'regex') {
    const key = action === 'case' ? 'caseSensitive' : 'regex';
    find[key] = !find[key];
    b.classList.toggle('on', find[key]);
    runFind('next', true);
    return;
  }
  runFind(action);
});

// Background picture: a layer under the terminal; the terminal's default background turns transparent (same RGB,
// so inverse text blends as before). Cells the device colours itself stay opaque.
const BG_FITS = {
  cover: ['cover', 'no-repeat'], contain: ['contain', 'no-repeat'], stretch: ['100% 100%', 'no-repeat'],
  center: ['auto', 'no-repeat'], tile: ['auto', 'repeat'],
};
let bgKey = '';
function applyBackground(b) {
  const key = b ? JSON.stringify(b) : '';
  if (key === bgKey) return;
  bgKey = key;
  const layer = document.getElementById('bg');
  document.body.classList.toggle('with-bg', !!b);
  // The usual selection colour is too close to a dimmed picture: a brighter blue instead.
  term.options.theme = b
    ? { ...theme, background: theme.background + '00', selectionBackground: '#4f8cff99', selectionInactiveBackground: '#4f8cff66' }
    : theme;
  if (!b) { layer.removeAttribute('style'); return; }
  const [size, repeat] = BG_FITS[b.fit] || BG_FITS.cover;
  // Blur softens the edges too: the layer reaches past the window so they stay out of sight.
  const blur = Math.max(0, Math.min(30, b.blur | 0));
  Object.assign(layer.style, {
    backgroundImage: `url("${encodeURI(b.url)}")`, backgroundSize: size, backgroundRepeat: repeat,
    opacity: Math.max(5, Math.min(100, b.opacity)) / 100,
    filter: blur ? `blur(${blur}px)` : '', inset: blur ? `${-2 * blur}px` : '0',
  });
}

function applyConfig(cfg) {
  applyBackground(cfg.background || null);
  snippets = cfg.snippets || [];
  multiExec = !!cfg.multiExec;
  if (!snip.box.classList.contains('hidden')) renderSnippets();
  Highlighter.configure(cfg.highlight);
  copyOnSelect = !!cfg.copyOnSelect;
  baseFontSize = cfg.fontSize;
  term.options.fontFamily = cfg.fontFamily;
  term.options.fontSize = cfg.fontSize;
  term.options.scrollback = cfg.scrollback;
  scheduleFit();
}

function onKey(e) {
  if (e.type !== 'keydown') return true;
  const k = e.key, ctrl = e.ctrlKey && !e.altKey, shift = e.shiftKey;
  const consume = () => { e.preventDefault(); e.stopPropagation(); return false; };

  if (ctrl && k === 'Tab') { post({ t: 'cmd', c: shift ? 'prevTab' : 'nextTab' }); return consume(); }
  if (ctrl && (k === 'PageUp' || k === 'PageDown')) {
    const left = k === 'PageUp';
    post({ t: 'cmd', c: shift ? (left ? 'moveTabLeft' : 'moveTabRight') : (left ? 'prevTab' : 'nextTab') });
    return consume();
  }
  if (ctrl && k === 'F4') { post({ t: 'cmd', c: 'closeTab' }); return consume(); }
  if (ctrl && shift && (k === 'M' || k === 'm')) { post({ t: 'cmd', c: 'multiexec' }); return consume(); }
  if (ctrl && shift && (k === 'T' || k === 't')) { post({ t: 'cmd', c: 'newShell' }); return consume(); }
  if (ctrl && shift && (k === 'S' || k === 's')) { openSnippets(); return consume(); }
  if (ctrl && shift && (k === 'F' || k === 'f')) { openFind(); return consume(); }
  if (k === 'F3' && !find.box.classList.contains('hidden')) { runFind(shift ? 'prev' : 'next'); return consume(); }
  // Ctrl+C copies only when something is selected, otherwise it is ^C for the device.
  if (ctrl && (k === 'c' || k === 'C') && (shift || term.hasSelection())) {
    copySelection();
    if (!shift) term.clearSelection();
    return consume();
  }
  if ((ctrl && (k === 'v' || k === 'V')) || (shift && k === 'Insert')) { post({ t: 'paste' }); return consume(); }
  if (ctrl && (k === '=' || k === '+')) { setFontSize(term.options.fontSize + 1); return consume(); }
  if (ctrl && k === '-') { setFontSize(term.options.fontSize - 1); return consume(); }
  if (ctrl && k === '0') { setFontSize(baseFontSize); return consume(); }
  return true;
}

function init(cfg) {
  term = new Terminal({
    fontFamily: cfg.fontFamily,
    fontSize: cfg.fontSize,
    scrollback: cfg.scrollback,
    theme,
    cursorBlink: true,
    drawBoldTextInBrightColors: true,
    allowProposedApi: true,
  });
  fit = new FitAddon.FitAddon();
  term.loadAddon(fit);
  term.loadAddon(new WebLinksAddon.WebLinksAddon((e, uri) => { if (e.ctrlKey) post({ t: 'open', url: uri }); }));
  search = new SearchAddon.SearchAddon();
  term.loadAddon(search);
  search.onDidChangeResults(({ resultIndex, resultCount }) => {
    if (find.box.classList.contains('hidden')) return;
    find.count.textContent = !resultCount ? t('no matches')
      : resultIndex < 0 ? t('{0}+ matches', resultCount) : t('{0} of {1}', resultIndex + 1, resultCount);
  });
  term.open(el);
  applyConfig(cfg);
  try { fit.fit(); } catch { }

  term.onData(d => post({ t: 'in', d }));
  term.onBinary(d => post({ t: 'bin', d }));
  term.onResize(({ cols, rows }) => post({ t: 'resize', cols, rows }));
  term.onSelectionChange(() => { if (copyOnSelect && term.hasSelection()) copySelection(); });
  term.attachCustomKeyEventHandler(onKey);
  new ResizeObserver(scheduleFit).observe(el);

  // Right click pastes. With copy-on-select the selection is already in the clipboard, so select + right
  // click pastes it (PuTTY, MobaXterm). Without it, Windows Terminal style: a selection is copied instead.
  el.addEventListener('contextmenu', e => {
    e.preventDefault();
    if (!copyOnSelect && term.hasSelection()) { copySelection(); term.clearSelection(); return; }
    term.clearSelection();
    post({ t: 'paste' });
  });
  el.addEventListener('wheel', e => {
    if (!e.ctrlKey) return;
    e.preventDefault();
    setFontSize(term.options.fontSize + (e.deltaY < 0 ? 1 : -1));
  }, { passive: false });

  term.focus();
  post({ t: 'ready', cols: term.cols, rows: term.rows });
}

host.addEventListener('message', ev => {
  const m = ev.data;
  switch (m.t) {
    case 'init': init(m); break;
    case 'config': applyConfig(m); break;
    case 'out': write(m.b); break;
    case 'info': info(m.text, m.level); break;
    case 'paste': term.paste(m.d); term.focus(); break;
    case 'focus':
      if (!term) break;
      if (!snip.box.classList.contains('hidden')) snip.q.focus();
      else if (!find.box.classList.contains('hidden')) find.q.focus();
      else term.focus();
      break;
    case 'multiexec': multiExec = m.on; break;
    case 'snippets': // the snippets button in the tab strip
      if (!term) break;
      if (snip.box.classList.contains('hidden')) openSnippets();
      else closeSnippets();
      break;
  }
});

post({ t: 'loaded' });
