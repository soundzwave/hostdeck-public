'use strict';

// SFTP tab: remote files and transfers. SftpView (C#) does the SFTP work; this page shows the folder,
// keeps the selection and sends actions. Shared helpers (icons, menus, dialogs, toasts) are in common.js.
const st = { path: '', entries: [], sel: new Set(), anchor: null, sort: 'name', desc: false, transfers: [], connected: false };

host?.addEventListener('message', ev => {
  const m = ev.data;
  switch (m.t) {
    case 'host': document.title = m.title; break;
    case 'dir':
      if (m.path !== st.path) { st.sel.clear(); st.anchor = null; }
      st.path = m.path;
      st.entries = m.entries;
      st.connected = true;
      for (const name of [...st.sel]) if (!m.entries.some(e => e.name === name)) st.sel.delete(name);
      render();
      break;
    case 'status': setStatus(m); break;
    case 'transfers': st.transfers = m.list; renderTransfers(); break;
    case 'conflict': resolveConflict(m); break;
    case 'toast': toast(m.text, m.kind); break;
    case 'focus': if (!document.activeElement || document.activeElement === document.body) $('#list').focus(); break;
  }
});

// ── formatting ──
function size(n) {
  if (n < 0) return '';
  if (n < 1024) return t('{0} B', n);
  const units = [t('KB'), t('MB'), t('GB'), t('TB')];
  let v = n / 1024, i = 0;
  while (v >= 1024 && i < units.length - 1) { v /= 1024; i++; }
  return `${v < 10 ? v.toFixed(1) : Math.round(v)} ${units[i]}`;
}

const sorted = () => {
  const dir = st.desc ? -1 : 1;
  const by = {
    name: (a, b) => cmp(a.name, b.name),
    size: (a, b) => a.size - b.size || cmp(a.name, b.name),
    mtime: (a, b) => cmp(a.mtime, b.mtime) || cmp(a.name, b.name),
  }[st.sort];
  // Folders always first, like Explorer.
  return [...st.entries].sort((a, b) => (b.dir - a.dir) || by(a, b) * dir);
};

// ── folder ──
function render() {
  $('#path').value = st.path;
  $('#drop-path').textContent = st.path;
  document.querySelectorAll('.head [data-sort]').forEach(h => {
    h.classList.toggle('on', h.dataset.sort === st.sort);
    h.dataset.arrow = h.dataset.sort === st.sort ? (st.desc ? ' ↓' : ' ↑') : '';
  });
  const list = sorted();
  st.view = list;
  $('#rows').innerHTML = list.map(e => {
    const kind = e.dir ? 'dir' : e.link ? 'link' : 'file';
    return `<div class="row${st.sel.has(e.name) ? ' sel' : ''}" data-name="${esc(e.name)}">` +
      `<div class="nm"><svg class="i ${kind}" viewBox="0 0 24 24">${ICONS[kind === 'dir' ? 'folder' : kind === 'link' ? 'link' : 'file']}</svg><span>${esc(e.name)}</span></div>` +
      `<div class="c r">${e.dir ? '' : size(e.size)}</div><div class="c">${esc(e.mtime)}</div><div class="c mono">${esc(e.perms)}</div></div>`;
  }).join('');
  $('#empty').classList.toggle('hidden', list.length > 0 || !st.connected);
  updateButtons();
}

function updateButtons() {
  $('#download').disabled = !st.sel.size || !st.connected;
  for (const id of ['#up', '#refresh', '#mkdir', '#upload']) $(id).disabled = !st.connected;
}

function setStatus(m) {
  const box = $('#status');
  box.classList.toggle('hidden', !m.text);
  box.classList.toggle('error', !!m.retry);
  $('#status-text').textContent = m.text;
  $('#spin').classList.toggle('hidden', !m.busy);
  $('#retry').classList.toggle('hidden', !m.retry);
  if (m.retry || m.busy) { st.connected = false; render(); }
}

const entry = name => st.entries.find(e => e.name === name);
const selected = () => sorted().filter(e => st.sel.has(e.name));

function select(name, e) {
  const view = st.view || [];
  if (e?.shiftKey && st.anchor) {
    const a = view.findIndex(x => x.name === st.anchor), b = view.findIndex(x => x.name === name);
    if (!e.ctrlKey) st.sel.clear();
    for (let i = Math.min(a, b); i <= Math.max(a, b); i++) st.sel.add(view[i].name);
  } else if (e?.ctrlKey) {
    st.sel.has(name) ? st.sel.delete(name) : st.sel.add(name);
    st.anchor = name;
  } else {
    st.sel.clear();
    st.sel.add(name);
    st.anchor = name;
  }
  document.querySelectorAll('.row').forEach(r => r.classList.toggle('sel', st.sel.has(r.dataset.name)));
  document.querySelector(`.row[data-name="${CSS.escape(name)}"]`)?.scrollIntoView({ block: 'nearest' });
  updateButtons();
}

// ── actions ──
const open = e => post({ t: 'open', name: e.name, dir: e.dir, link: e.link });

function download(items = selected()) {
  if (!items.length) return;
  post({ t: 'download', names: items.map(e => e.name), dirs: items.filter(e => e.dir).map(e => e.name) });
}

async function rename(e) {
  const to = await promptBox(t('Rename'), e.name);
  if (to && to !== e.name) post({ t: 'rename', from: e.name, to });
}

async function remove(items = selected()) {
  if (!items.length) return;
  const folders = items.filter(e => e.dir).length;
  const title = items.length === 1 ? t('Delete “{0}”?', items[0].name) : t('Delete {0}?', p(items.length, '{0} item|{0} items'));
  const text = folders ? t('Folders are deleted with all their contents.') + ' ' : '';
  if (!await confirmBox(title, text + t('This cannot be undone.'), t('Delete'))) return;
  post({ t: 'delete', names: items.map(e => e.name), dirs: items.filter(e => e.dir).map(e => e.name) });
}

async function mkdir() {
  const name = await promptBox(t('New folder'), '');
  if (name) post({ t: 'mkdir', name });
}

/** Names already taken at the destination: replace, skip them, or cancel. */
function resolveConflict(m) {
  const names = m.names.slice(0, 5).join(', ') + (m.names.length > 5 ? ' ' + t('and {0} more', m.names.length - 5) : '');
  const title = m.kind === 'upload' ? t('Already exists on the device') : t('Already exists in the folder');
  const box = modal(`<h3>${esc(title)}</h3><p>${esc(names)}</p><div class="buttons">` +
    `<button class="btn" data-r="cancel">${esc(t('Cancel'))}</button><button class="btn" data-r="skip">${esc(t('Skip'))}</button>` +
    `<button class="btn primary" data-r="replace">${esc(t('Replace'))}</button></div>`);
  box.querySelector('[data-r="replace"]').focus();
  box.querySelectorAll('[data-r]').forEach(b => b.onclick = () => {
    box.remove();
    if (b.dataset.r === 'cancel') return;
    const overwrite = b.dataset.r === 'replace';
    if (m.kind === 'upload') post({ t: 'upload', paths: m.paths, overwrite });
    else post({ t: 'download', names: m.all, dirs: m.dirs, folder: m.folder, overwrite });
  });
}

// ── transfers ──
function renderTransfers() {
  const list = st.transfers;
  $('#transfers').classList.toggle('hidden', !list.length);
  const active = list.filter(x => x.state === 'run' || x.state === 'wait').length;
  $('#tsum').textContent = active ? t('{0} in progress', active) : '';
  $('#trows').innerHTML = list.map(x => {
    const pct = x.total > 0 ? Math.min(100, x.done / x.total * 100) : x.state === 'ok' ? 100 : 0;
    const amount = x.total >= 0 ? t('{0} of {1}', size(x.done), size(x.total)) : '';
    const info = {
      wait: t('queued'),
      run: [amount, x.speed ? t('{0}/s', size(x.speed)) : ''].filter(Boolean).join(' · ') || t('starting…'),
      ok: x.open ? t('opened') : t('done · {0}', size(x.total)),
      error: x.error || t('error'),
      canceled: t('cancelled'),
    }[x.state];
    const action = x.state === 'run' || x.state === 'wait'
      ? `<button class="icon-btn" data-cancel="${x.id}" title="${esc(t('Cancel transfer'))}">${icon('x')}</button>`
      : x.state === 'ok' && !x.up ? `<button class="icon-btn" data-reveal="${x.id}" title="${esc(t('Show in folder'))}">${icon('folder')}</button>` : '';
    return `<div class="tr ${x.state}"><span class="dirn" title="${esc(x.up ? t('Uploading') : t('Downloading'))}">${x.up ? '↑' : '↓'}</span>` +
      `<div class="nm" title="${esc(x.name)}">${esc(x.name)}${x.folder && x.files ? `<small>${esc(p(x.files, '{0} file|{0} files'))}</small>` : ''}</div>` +
      `<div class="pbar"><i style="width:${pct.toFixed(1)}%"></i></div><div class="info" title="${esc(info)}">${esc(info)}</div>${action}</div>`;
  }).join('');
}

// ── events ──
$('#up').onclick = () => post({ t: 'up' });
$('#refresh').onclick = () => post({ t: 'refresh' });
$('#mkdir').onclick = mkdir;
$('#upload').onclick = () => post({ t: 'pickUpload' });
$('#download').onclick = () => download();
$('#ssh').onclick = () => post({ t: 'cmd', c: 'ssh' });
$('#retry').onclick = () => post({ t: 'reconnect' });
$('#clear').onclick = () => post({ t: 'clearDone' });
$('#path').addEventListener('keydown', e => {
  if (e.key === 'Enter') { e.preventDefault(); post({ t: 'list', path: e.target.value.trim() || '/' }); $('#list').focus(); }
  if (e.key === 'Escape') { e.target.value = st.path; $('#list').focus(); }
});

document.querySelector('.head').addEventListener('click', e => {
  const h = e.target.closest('[data-sort]');
  if (!h) return;
  if (st.sort === h.dataset.sort) st.desc = !st.desc;
  else { st.sort = h.dataset.sort; st.desc = false; }
  render();
});

$('#rows').addEventListener('mousedown', e => {
  const row = e.target.closest('.row');
  if (!row) return;
  if (e.button === 2 && st.sel.has(row.dataset.name)) return; // right click keeps a multi-selection
  select(row.dataset.name, e);
});
$('#rows').addEventListener('dblclick', e => {
  const row = e.target.closest('.row');
  if (row) open(entry(row.dataset.name));
});
$('#list').addEventListener('mousedown', e => {
  if (!e.target.closest('.row') && !e.target.closest('.head') && e.button === 0) { st.sel.clear(); render(); }
});

document.addEventListener('contextmenu', e => {
  if (e.target.closest('input')) return;
  e.preventDefault();
  if (!st.connected) return;
  const row = e.target.closest('.row');
  const items = selected();
  const one = row && items.length === 1 ? items[0] : null;
  const actions = [];
  if (one) actions.push({ text: one.dir ? t('Open folder') : t('Open'), icon: one.dir ? 'folder' : 'play', strong: true, run: () => open(one) });
  if (row && items.length) actions.push({ text: items.length > 1 ? t('Download ({0})…', items.length) : t('Download…'), icon: 'download', run: () => download(items) });
  if (one) actions.push({ text: t('Rename'), icon: 'edit', run: () => rename(one) });
  if (one) actions.push({ text: t('Copy path'), icon: 'copy', run: () => post({ t: 'copyPath', name: one.name }) });
  if (row && items.length) actions.push({ text: items.length > 1 ? t('Delete ({0})', items.length) : t('Delete'), icon: 'trash', danger: true, run: () => remove(items) });
  if (actions.length) actions.push('-');
  actions.push({ text: t('New folder…'), icon: 'plus', run: mkdir });
  actions.push({ text: t('Upload here…'), icon: 'upload', run: () => post({ t: 'pickUpload' }) });
  actions.push({ text: t('Refresh'), icon: 'refresh', run: () => post({ t: 'refresh' }) });
  menu(e.clientX, e.clientY, actions);
});

$('#list').addEventListener('keydown', e => {
  if (!st.connected || document.querySelector('.modal')) return;
  const view = st.view || [];
  const current = view.findIndex(x => x.name === st.anchor);
  if (e.key === 'ArrowDown' || e.key === 'ArrowUp') {
    e.preventDefault();
    const next = Math.max(0, Math.min(view.length - 1, current + (e.key === 'ArrowDown' ? 1 : -1)));
    if (view[next]) select(view[next].name, { shiftKey: e.shiftKey });
  } else if (e.key === 'Enter') {
    const items = selected();
    if (items.length === 1) open(items[0]);
  } else if (e.key === 'Backspace') { e.preventDefault(); post({ t: 'up' }); }
  else if (e.key === 'Delete') remove();
  else if (e.key === 'F2') { const items = selected(); if (items.length === 1) rename(items[0]); }
  else if (e.ctrlKey && (e.key === 'a' || e.key === 'A')) {
    e.preventDefault();
    view.forEach(x => st.sel.add(x.name));
    render();
  }
});
document.addEventListener('keydown', e => {
  if (e.key === 'F5') { e.preventDefault(); post({ t: 'refresh' }); }
});

$('#trows').addEventListener('click', e => {
  const cancel = e.target.closest('[data-cancel]');
  if (cancel) post({ t: 'cancel', id: +cancel.dataset.cancel });
  const reveal = e.target.closest('[data-reveal]');
  if (reveal) post({ t: 'reveal', id: +reveal.dataset.reveal });
});

// Files dragged from Explorer: WebView2 hands their local paths to C# with the message.
let dragDepth = 0;
const isFileDrag = e => [...(e.dataTransfer?.types || [])].includes('Files');
document.addEventListener('dragenter', e => {
  if (!isFileDrag(e) || !st.connected) return;
  e.preventDefault();
  dragDepth++;
  $('#drop').classList.remove('hidden');
});
document.addEventListener('dragover', e => {
  if (!isFileDrag(e)) return;
  e.preventDefault();
  e.dataTransfer.dropEffect = st.connected ? 'copy' : 'none';
});
document.addEventListener('dragleave', e => {
  if (!isFileDrag(e)) return;
  if (--dragDepth <= 0) { dragDepth = 0; $('#drop').classList.add('hidden'); }
});
document.addEventListener('drop', e => {
  if (!isFileDrag(e)) return;
  e.preventDefault();
  dragDepth = 0;
  $('#drop').classList.add('hidden');
  if (st.connected && e.dataTransfer.files.length) host.postMessageWithAdditionalObjects({ t: 'upload' }, e.dataTransfer.files);
});

updateButtons();
post({ t: 'loaded' });
