'use strict';

// Shared by home.html and sidebar.html: messaging, icons, host tiles, menus, dialogs, toasts.
const host = window.chrome?.webview;
const post = m => host?.postMessage(m);
const $ = s => document.querySelector(s);
const esc = s => String(s ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
const cmp = (a, b) => String(a).localeCompare(String(b), 'ru', { numeric: true, sensitivity: 'base' });

const ICONS = {
  server: '<rect x="2" y="3" width="20" height="8" rx="2"/><rect x="2" y="13" width="20" height="8" rx="2"/><line x1="6" y1="7" x2="6.01" y2="7"/><line x1="6" y1="17" x2="6.01" y2="17"/>',
  key: '<circle cx="7.5" cy="15.5" r="4.5"/><path d="M10.7 12.3 21 2m-4 4 3 3m-6-0 2 2"/>',
  shield: '<path d="M12 22s8-4 8-10V5l-8-3-8 3v7c0 6 8 10 8 10z"/>',
  sliders: '<line x1="4" y1="21" x2="4" y2="14"/><line x1="4" y1="10" x2="4" y2="3"/><line x1="12" y1="21" x2="12" y2="12"/><line x1="12" y1="8" x2="12" y2="3"/><line x1="20" y1="21" x2="20" y2="16"/><line x1="20" y1="12" x2="20" y2="3"/><line x1="1" y1="14" x2="7" y2="14"/><line x1="9" y1="8" x2="15" y2="8"/><line x1="17" y1="16" x2="23" y2="16"/>',
  lock: '<rect x="3" y="11" width="18" height="11" rx="2"/><path d="M7 11V7a5 5 0 0 1 10 0v4"/>',
  unlock: '<rect x="3" y="11" width="18" height="11" rx="2"/><path d="M7 11V7a5 5 0 0 1 9.9-1"/>',
  search: '<circle cx="11" cy="11" r="7.5"/><line x1="21" y1="21" x2="16.5" y2="16.5"/>',
  plus: '<line x1="12" y1="5" x2="12" y2="19"/><line x1="5" y1="12" x2="19" y2="12"/>',
  grid: '<rect x="3" y="3" width="7" height="7" rx="1.5"/><rect x="14" y="3" width="7" height="7" rx="1.5"/><rect x="14" y="14" width="7" height="7" rx="1.5"/><rect x="3" y="14" width="7" height="7" rx="1.5"/>',
  list: '<line x1="8" y1="6" x2="21" y2="6"/><line x1="8" y1="12" x2="21" y2="12"/><line x1="8" y1="18" x2="21" y2="18"/><line x1="3" y1="6" x2="3.01" y2="6"/><line x1="3" y1="12" x2="3.01" y2="12"/><line x1="3" y1="18" x2="3.01" y2="18"/>',
  folder: '<path d="M22 19a2 2 0 0 1-2 2H4a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2h5l2 3h9a2 2 0 0 1 2 2z"/>',
  folderOpen: '<path d="M2 19V5a2 2 0 0 1 2-2h5l2 3h7a2 2 0 0 1 2 2v2"/><path d="M2 19l3-8h17l-3 8z"/>',
  folderPlus: '<path d="M22 19a2 2 0 0 1-2 2H4a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2h5l2 3h9a2 2 0 0 1 2 2z"/><line x1="12" y1="11" x2="12" y2="17"/><line x1="9" y1="14" x2="15" y2="14"/>',
  edit: '<path d="M12 20h9"/><path d="M16.5 3.5a2.1 2.1 0 0 1 3 3L7 19l-4 1 1-4z"/>',
  play: '<polygon points="6 4 19 12 6 20 6 4"/>',
  zap: '<polygon points="13 2 4 14 12 14 11 22 20 10 12 10 13 2"/>',
  globe: '<circle cx="12" cy="12" r="10"/><line x1="2" y1="12" x2="22" y2="12"/><path d="M12 2a15.3 15.3 0 0 1 4 10 15.3 15.3 0 0 1-4 10 15.3 15.3 0 0 1-4-10 15.3 15.3 0 0 1 4-10z"/>',
  file: '<path d="M14 2H6a2 2 0 0 0-2 2v16a2 2 0 0 0 2 2h12a2 2 0 0 0 2-2V8z"/><polyline points="14 2 14 8 20 8"/>',
  upload: '<path d="M21 15v4a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2v-4"/><polyline points="17 8 12 3 7 8"/><line x1="12" y1="3" x2="12" y2="15"/>',
  refresh: '<polyline points="23 4 23 10 17 10"/><path d="M20.5 15a9 9 0 1 1-2.1-9.4L23 10"/>',
  up: '<polyline points="18 15 12 9 6 15"/>',
  link: '<path d="M10 13a5 5 0 0 0 7.5.5l3-3a5 5 0 0 0-7-7l-1.7 1.7"/><path d="M14 11a5 5 0 0 0-7.5-.5l-3 3a5 5 0 0 0 7 7l1.7-1.7"/>',
  files: '<path d="M22 19a2 2 0 0 1-2 2H4a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2h5l2 3h9a2 2 0 0 1 2 2z"/><polyline points="12 11 12 17"/><polyline points="9 14 12 17 15 14"/>',
  terminal: '<polyline points="4 17 10 11 4 5"/><line x1="12" y1="19" x2="20" y2="19"/>',
  monitor: '<rect x="2" y="3" width="20" height="14" rx="2"/><line x1="8" y1="21" x2="16" y2="21"/><line x1="12" y1="17" x2="12" y2="21"/>',
  download: '<path d="M21 15v4a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2v-4"/><polyline points="7 10 12 15 17 10"/><line x1="12" y1="15" x2="12" y2="3"/>',
  x: '<line x1="18" y1="6" x2="6" y2="18"/><line x1="6" y1="6" x2="18" y2="18"/>',
  eye: '<path d="M1 12s4-8 11-8 11 8 11 8-4 8-11 8-11-8-11-8z"/><circle cx="12" cy="12" r="3"/>',
  copy: '<rect x="9" y="9" width="13" height="13" rx="2"/><path d="M5 15H4a2 2 0 0 1-2-2V4a2 2 0 0 1 2-2h9a2 2 0 0 1 2 2v1"/>',
  trash: '<polyline points="3 6 5 6 21 6"/><path d="M19 6v14a2 2 0 0 1-2 2H7a2 2 0 0 1-2-2V6m3 0V4a2 2 0 0 1 2-2h4a2 2 0 0 1 2 2v2"/>',
  chevron: '<polyline points="9 18 15 12 9 6"/>',
  collapse: '<polyline points="7 15 12 10 17 15"/><polyline points="7 9 12 4 17 9" opacity=".5"/>',
  window: '<rect x="3" y="4" width="18" height="16" rx="2"/><line x1="3" y1="9" x2="21" y2="9"/>',
  activity: '<polyline points="22 12 18 12 15 21 9 3 6 12 2 12"/>',
  pause: '<rect x="6" y="4" width="4" height="16" rx="1"/><rect x="14" y="4" width="4" height="16" rx="1"/>',
};
const icon = name => `<svg class="i" viewBox="0 0 24 24">${ICONS[name] || ''}</svg>`;
const KIND = { MikroTik: 'MikroTik', Cisco: 'Cisco', Aruba: 'Aruba', Windows: 'Windows', Linux: 'Linux', Other: t('Other') };
const PROTO = { Ssh: 'SSH', WinBox: 'WinBox', Rdp: 'RDP', Vnc: 'VNC', Telnet: 'Telnet', Web: t('Web'), Serial: 'COM' };
const PROTO_ICON = { WinBox: 'window', Rdp: 'monitor', Vnc: 'monitor', Web: 'globe' };
const isUrl = t => /^https?:\/\/\S+$/i.test(t.trim());
const isComPort = t => /^com\d+(:\d+)?$/i.test(t.trim());
/** Ways to open a host: a COM port only as a console, a network host by anything but COM. */
const protocolsFor = d => d.preferred === 'Serial' ? ['Serial'] : Object.keys(PROTO).filter(p => p !== 'Serial');
/** Login for network hosts, line settings for COM ports. */
const connectInfo = d => d.preferred === 'Serial' ? `${d.baudRate} ${d.serialFormat}` : d.effectiveUser;

/** Platform tile; size is 'small' (30 px), 'xs' (20 px) or default (40 px). */
function tile(d, size) {
  const classes = size ? ' ' + size : '';
  if (d.platformIcon && /^[a-z0-9-]+$/.test(d.platformIcon)) {
    const generic = d.platformIcon === 'network' || d.platformIcon === 'server';
    const mark = generic ? d.platformName.split(/[ /]/)[0].slice(0, 3).toUpperCase() : '';
    return `<div class="tile platform${generic ? ' generic' : ''}${classes}" title="${esc(d.platformName)}">` +
      `<img alt="${esc(d.platformName)}" src="/platforms/${d.platformIcon}.svg">` +
      (mark ? `<span aria-hidden="true">${esc(mark)}</span>` : '') + '</div>';
  }
  const inner = d.preferred === 'Serial' ? icon('terminal') : esc((d.title[0] || '?').toUpperCase());
  return `<div class="tile k-Other${classes}">${inner}</div>`;
}

// ── request/response with the C# side ──
let reqId = 0;
const waiting = new Map();
function request(msg) {
  const req = ++reqId;
  post({ ...msg, req });
  return new Promise(resolve => waiting.set(req, resolve));
}
function resolveRequest(m) {
  waiting.get(m.req)?.(m);
  waiting.delete(m.req);
}

// ── menus ──
function menu(x, y, items) {
  const m = $('#menu');
  m.innerHTML = '';
  for (const it of items) {
    if (it === '-') { m.appendChild(document.createElement('hr')); continue; }
    const b = document.createElement('button');
    b.className = (it.strong ? 'strong ' : '') + (it.danger ? 'danger' : '');
    b.innerHTML = `${icon(it.icon || 'chevron')}${esc(it.text)}`;
    b.onclick = () => { hideMenu(); it.run(); };
    m.appendChild(b);
  }
  m.classList.remove('hidden');
  const r = m.getBoundingClientRect();
  m.style.left = Math.max(4, Math.min(x, innerWidth - r.width - 8)) + 'px';
  m.style.top = Math.max(4, Math.min(y, innerHeight - r.height - 8)) + 'px';
}
const hideMenu = () => $('#menu').classList.add('hidden');

const connect = (id, protocol) => post({ t: 'connect', id, protocol: protocol || null });

/** Right-click menu of a host; edit/duplicate/remove differ between the hosts page and the sidebar. */
function hostMenuItems(d, { edit, duplicate, remove }) {
  return [
    ...protocolsFor(d).map(p => ({
      text: PROTO[p], icon: PROTO_ICON[p] || 'terminal', strong: p === d.preferred, run: () => connect(d.id, p),
    })),
    ...(d.preferred === 'Serial' ? [] : [
      { text: t('Files (SFTP)'), icon: 'files', run: () => connect(d.id, 'Sftp') },
      { text: t('Ping, traceroute, ports'), icon: 'activity', run: () => connect(d.id, 'Diag') },
    ]),
    '-',
    { text: t('Edit'), icon: 'edit', run: edit },
    { text: t('Duplicate'), icon: 'copy', run: duplicate },
    { text: t('Copy address'), icon: 'copy', run: () => post({ t: 'copy', text: d.host }) },
    '-',
    { text: t('Delete'), icon: 'trash', danger: true, run: remove },
  ];
}

// ── drag & drop between folders (the session panel and the hosts tab) ──
// A dragged item is { host: id, group } or { path } (a folder); dropping it on a folder moves it there.
const parentPath = path => path.split('/').slice(0, -1).join('/');
const lastPart = path => path.split('/').pop();

/** The host's new group or the folder's new path, or null when the drop would change nothing or is impossible. */
function moveTarget(item, folder) {
  if (!item) return null;
  if (item.host) return item.group === folder ? null : folder;
  if (folder === item.path || folder.startsWith(item.path + '/') || folder === parentPath(item.path)) return null;
  return folder ? `${folder}/${lastPart(item.path)}` : lastPart(item.path);
}

/** Moves a dragged host or folder into <folder> ('' — the top level); false when nothing changed. */
function moveInto(item, folder) {
  const to = moveTarget(item, folder);
  if (to == null) return false;
  if (item.host) post({ t: 'moveHosts', ids: [item.host], group: folder });
  else post({ t: 'renameGroup', from: item.path, to });
  return true;
}

// ── folders: a host's group is its folder path; empty folders made with "New folder" come as S.folders ──
const folderHasHosts = (devices, path) => devices.some(d => d.group === path || (d.group || '').startsWith(path + '/'));

/** Every folder path: the hosts' groups and the empty folders, each with the folders around it. */
function allFolderPaths(devices, folders) {
  const all = new Set();
  for (const path of [...devices.map(d => d.group), ...(folders || [])]) {
    if (!path) continue;
    let p = '';
    for (const part of path.split('/')) all.add(p = p ? `${p}/${part}` : part);
  }
  return [...all];
}

/** Asks for a name and makes the folder in <parent> ('' — the top level); "a/b" makes one inside another. */
async function newFolder(parent) {
  const name = await promptBox(t('New folder'), '');
  const clean = (name || '').replace(/\\/g, '/').split('/').map(s => s.trim()).filter(Boolean).join('/');
  if (!clean) return null;
  const path = parent ? `${parent}/${clean}` : clean;
  post({ t: 'newFolder', path });
  return path;
}

/** made(path) — after "New folder…" made a folder inside this one. */
function folderMenuItems(folder, { extra = [], hasHosts = true, made = () => { } } = {}) {
  return [
    { text: t('Open all'), icon: 'play', run: () => post({ t: 'openGroup', group: folder }) },
    { text: t('Open all via SSH'), icon: 'terminal', run: () => post({ t: 'openGroup', group: folder, protocol: 'Ssh' }) },
    { text: t('Open all via WinBox'), icon: 'window', run: () => post({ t: 'openGroup', group: folder, protocol: 'WinBox' }) },
    '-',
    ...extra,
    { text: t('New folder…'), icon: 'folderPlus', run: async () => { const path = await newFolder(folder); if (path) made(path); } },
    { text: t('Rename…'), icon: 'edit', run: async () => {
      const name = await promptBox(t('Rename group'), folder);
      if (name && name !== folder) post({ t: 'renameGroup', from: folder, to: name.replace(/\\/g, '/') });
    } },
    // Only an empty folder: deleting hosts stays one host at a time, with its own question.
    ...(hasHosts ? [] : ['-', { text: t('Delete folder'), icon: 'trash', danger: true, run: () => post({ t: 'deleteFolder', path: folder }) }]),
  ];
}

const confirmDeleteHost = d =>
  confirmBox(t('Delete host?'), t('“{0}” ({1}) will be removed from the list together with its saved password.', d.title, d.host), t('Delete'));

// ── dialogs, toast ──
function modal(html) {
  const m = document.createElement('div');
  m.className = 'modal';
  m.innerHTML = `<div class="box">${html}</div>`;
  document.body.appendChild(m);
  return m;
}

function confirmBox(title, text, ok) {
  return new Promise(resolve => {
    const m = modal(`<h3>${esc(title)}</h3><p>${esc(text)}</p><div class="buttons"><button class="btn" data-r="0">${esc(t('Cancel'))}</button><button class="btn primary" data-r="1">${esc(ok)}</button></div>`);
    m.querySelectorAll('[data-r]').forEach(b => b.onclick = () => { m.remove(); resolve(b.dataset.r === '1'); });
    m.querySelector('[data-r="1"]').focus();
  });
}

function promptBox(title, value) {
  return new Promise(resolve => {
    const m = modal(`<h3>${esc(title)}</h3><input class="in" value="${esc(value)}"><div class="buttons"><button class="btn" data-r="0">${esc(t('Cancel'))}</button><button class="btn primary" data-r="1">OK</button></div>`);
    const input = m.querySelector('input');
    const done = ok => { m.remove(); resolve(ok ? input.value.trim() : null); };
    m.querySelectorAll('[data-r]').forEach(b => b.onclick = () => done(b.dataset.r === '1'));
    input.onkeydown = e => { if (e.key === 'Enter') done(true); if (e.key === 'Escape') done(false); };
    input.focus();
    input.select();
  });
}

let toastTimer;
function toast(text, kind) {
  const t = $('#toast');
  t.textContent = text;
  t.className = 'toast ' + (kind || '');
  clearTimeout(toastTimer);
  toastTimer = setTimeout(() => {
    t.classList.add('out'); // fades away (home.css), then is gone
    toastTimer = setTimeout(() => t.classList.add('hidden'), 220);
  }, 3500);
}

/** Entrance of freshly drawn cards, rows or tree items: one after another (home.css .enter). */
function enter(elements, step = 1) {
  [...elements].forEach((el, i) => {
    el.style.setProperty('--i', Math.min(i, 16) * step);
    el.classList.add('enter');
  });
}

// App shortcuts that must work while focus is inside a page.
document.addEventListener('keydown', e => {
  if (e.key === 'Escape') hideMenu();
  if (e.ctrlKey && e.key === 'Tab') { e.preventDefault(); post({ t: 'cmd', c: e.shiftKey ? 'prevTab' : 'nextTab' }); }
  if (e.ctrlKey && e.key === 'F4') { e.preventDefault(); post({ t: 'cmd', c: 'closeTab' }); }
  if (e.ctrlKey && (e.key === 'PageUp' || e.key === 'PageDown')) {
    e.preventDefault();
    const left = e.key === 'PageUp';
    post({ t: 'cmd', c: e.shiftKey ? (left ? 'moveTabLeft' : 'moveTabRight') : (left ? 'prevTab' : 'nextTab') });
  }
  if (e.ctrlKey && e.shiftKey && (e.key === 'T' || e.key === 't')) { e.preventDefault(); post({ t: 'cmd', c: 'newShell' }); }
  if (e.ctrlKey && e.shiftKey && (e.key === 'M' || e.key === 'm')) { e.preventDefault(); post({ t: 'cmd', c: 'multiexec' }); }
  if (e.ctrlKey && !e.shiftKey && (e.key === 'b' || e.key === 'B')) { e.preventDefault(); post({ t: 'cmd', c: 'sidebar' }); }
});
document.addEventListener('click', e => { if (!e.target.closest('#menu')) hideMenu(); }, true);
window.addEventListener('blur', hideMenu);
document.querySelectorAll('svg[data-icon]').forEach(s => { s.setAttribute('viewBox', '0 0 24 24'); s.innerHTML = ICONS[s.dataset.icon]; });
