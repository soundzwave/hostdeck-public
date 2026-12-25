'use strict';

// Session tree next to the tabs (MobaXterm-style). Data comes from SidebarView (C#);
// editing happens in the hosts tab, the sidebar only asks for it.
let S = { devices: [], folders: [], shells: [], vault: {}, version: '', open: {}, page: 'hosts', home: true, counts: {} };
const ui = { query: '', sel: null, rows: [] };
let expanded = new Set();
try { expanded = new Set(JSON.parse(localStorage.getItem('expanded') || '[]')); } catch { }
const saveExpanded = () => { try { localStorage.setItem('expanded', JSON.stringify([...expanded])); } catch { } };

host?.addEventListener('message', ev => {
  const m = ev.data;
  switch (m.t) {
    case 'state': S = { ...S, ...m }; render(); break;
    case 'open': S.open = m.open; renderTree(); break;
    case 'page': S.page = m.name; S.home = m.home; renderNav(); break;
    case 'focusSearch': $('#q').focus(); $('#q').select(); break;
    case 'toast': toast(m.text, m.kind); break;
  }
});

function render() {
  document.body.classList.toggle('still', S.animations === false);
  $('#version').textContent = S.version;
  $('#count-hosts').textContent = S.devices.length || '';
  $('#count-creds').textContent = S.counts.credentials || '';
  renderNav();
  $('#shells').innerHTML = S.shells.map(s =>
    `<button data-shell="${s.id}" title="${esc(t('{0} (Ctrl+Shift+T opens the first one)', s.title))}">${icon('terminal')}${esc(s.short)}</button>`).join('');
  renderVault();
  renderUpdate();
  renderTree();
}

function renderUpdate() {
  const u = S.update || {}, b = $('#update-btn');
  b.classList.toggle('hidden', !u.available);
  if (u.available)
    b.innerHTML = `${icon('download')}<div><div>${esc(t('Hostdeck {0} is available', u.latest))}</div><small>${esc(u.progress != null ? t('downloading {0}%', u.progress) : t('what\'s new and install'))}</small></div>`;
}

function renderNav() {
  document.querySelectorAll('.nav[data-page]').forEach(n => n.classList.toggle('active', S.home && n.dataset.page === S.page));
}

function renderVault() {
  const v = S.vault, b = $('#vault-btn');
  const [title, sub, ic] = !v.exists ? [t('Vault is not set up'), t('create'), 'lock']
    : v.unlocked ? [t('Vault is unlocked'), t('lock'), 'unlock']
    : [t('Vault is locked'), v.hello ? t('unlock · Windows Hello') : t('unlock'), 'lock'];
  b.className = 'vault' + (v.unlocked ? ' open' : '');
  b.innerHTML = `${icon(ic)}<div><div>${title}</div><small>${sub}</small></div>`;
}

// ── tree ──
function buildTree() {
  const root = { path: '', name: '', folders: new Map(), hosts: [], count: 0 };
  for (const d of S.devices) {
    let node = root;
    if (d.group) {
      let path = '';
      for (const part of d.group.split('/')) {
        path = path ? path + '/' + part : part;
        if (!node.folders.has(part)) node.folders.set(part, { path, name: part, folders: new Map(), hosts: [], count: 0 });
        node = node.folders.get(part);
        node.count++;
      }
    }
    node.hosts.push(d);
  }
  // Empty folders made with "New folder"
  for (const f of S.folders || []) {
    let node = root, path = '';
    for (const part of f.split('/')) {
      path = path ? path + '/' + part : part;
      if (!node.folders.has(part)) node.folders.set(part, { path, name: part, folders: new Map(), hosts: [], count: 0 });
      node = node.folders.get(part);
    }
  }
  return root;
}

const matches = (d, w) => [d.title, d.host, d.group, d.effectiveUser, d.platformName].some(v => v && v.toLowerCase().includes(w));

function visibleRows() {
  const q = ui.query.trim().toLowerCase();
  if (q) {
    const words = q.split(/\s+/);
    return S.devices.filter(d => words.every(w => matches(d, w)))
      .sort((a, b) => cmp(a.title, b.title)).map(d => ({ key: 'h:' + d.id, type: 'host', d, depth: 0, showGroup: true }));
  }
  const rows = [];
  (function walk(node, depth) {
    for (const f of [...node.folders.values()].sort((a, b) => cmp(a.name, b.name))) {
      const open = expanded.has(f.path);
      rows.push({ key: 'f:' + f.path, type: 'folder', f, depth, open });
      if (open) walk(f, depth + 1);
    }
    for (const d of [...node.hosts].sort((a, b) => cmp(a.title, b.title))) rows.push({ key: 'h:' + d.id, type: 'host', d, depth });
  })(buildTree(), 0);
  return rows;
}

// Rows can be dragged onto folders in the tree view (not in search results, which have no folders).
const drag = () => ui.query ? '' : ' draggable="true"';

const folderRow = r =>
  `<div class="tr folder${r.open ? ' open' : ''}" data-key="${esc(r.key)}" style="--d:${r.depth}"${drag()}>` +
  `<span class="chev">${icon('chevron')}</span><span class="fi">${icon(r.open ? 'folderOpen' : 'folder')}</span>` +
  `<span class="nm">${esc(r.f.name)}</span><span class="cnt">${r.f.count || ''}</span></div>`;

function hostRow(r) {
  const d = r.d, live = S.open[d.id];
  const tip = [d.host, d.platformName, PROTO[d.preferred], connectInfo(d), d.jumpHost ? t('via {0}', d.jumpHost) : ''].filter(Boolean).join(' · ');
  return `<div class="tr host" data-key="${esc(r.key)}" style="--d:${r.depth}" title="${esc(tip)}"${drag()}>${tile(d, 'xs')}` +
    `<span class="nm">${esc(d.title)}${r.showGroup && d.group ? `<small>${esc(d.group)}</small>` : ''}</span>` +
    (live ? `<span class="live ${live}" title="${esc(t('Open in a tab'))}"></span>` : `<span class="proto p-${d.preferred}">${PROTO[d.preferred]}</span>`) + `</div>`;
}

function renderTree() {
  ui.rows = visibleRows();
  $('#tree').innerHTML = ui.rows.map(r => r.type === 'folder' ? folderRow(r) : hostRow(r)).join('') ||
    `<div class="tree-empty">${esc(ui.query ? t('Nothing found') : t('No hosts yet: “+” at the top, or import in Settings'))}</div>`;
  markSel(false);
}

function markSel(scroll = true) {
  document.querySelectorAll('.tr').forEach(e => e.classList.toggle('sel', e.dataset.key === ui.sel));
  if (scroll) document.querySelector(`.tr[data-key="${CSS.escape(ui.sel || '')}"]`)?.scrollIntoView({ block: 'nearest' });
}

const rowOf = key => ui.rows.find(r => r.key === key);

function toggle(path, open = !expanded.has(path)) {
  const before = new Map([...document.querySelectorAll('.tr')].map(e => [e.dataset.key, e.getBoundingClientRect().top]));
  if (open) expanded.add(path); else expanded.delete(path);
  saveExpanded();
  renderTree();
  if (document.body.classList.contains('still')) return;
  // The folder's arrow turns, its contents come in under it, and the rows below glide to their new places.
  document.querySelector(`.tr[data-key="${CSS.escape('f:' + path)}"]`)?.classList.add(open ? 'turn' : 'unturn');
  const fresh = [];
  for (const e of document.querySelectorAll('.tr')) {
    const was = before.get(e.dataset.key), now = e.getBoundingClientRect().top;
    if (was == null) fresh.push(e);
    else if (Math.abs(was - now) > 1)
      e.animate([{ transform: `translateY(${was - now}px)` }, { transform: 'none' }], { duration: 220, easing: 'cubic-bezier(.2, .8, .2, 1)' });
  }
  enter(fresh);
}

function activate(r) {
  if (!r) return;
  if (r.type === 'folder') toggle(r.f.path);
  else connect(r.d.id);
}

function hostMenu(d, x, y) {
  menu(x, y, hostMenuItems(d, {
    edit: () => post({ t: 'edit', id: d.id }),
    duplicate: () => post({ t: 'edit', id: d.id, duplicate: true }),
    remove: async () => { if (await confirmDeleteHost(d)) post({ t: 'deleteHost', id: d.id }); },
  }));
}

function folderMenu(path, x, y) {
  menu(x, y, folderMenuItems(path, {
    extra: [{ text: t('New host in group…'), icon: 'plus', run: () => post({ t: 'newHost', group: path }) }],
    hasHosts: folderHasHosts(S.devices, path),
    made: showFolder,
  }));
}

/** "New folder" here makes it next to the selection: in the selected folder or in the selected host's folder. */
async function newFolderHere() {
  const r = rowOf(ui.sel);
  const path = await newFolder(ui.query ? '' : r?.type === 'folder' ? r.f.path : r?.d.group || '');
  if (path) showFolder(path);
}

/** Opens the folders around a new folder and selects it; the tree catches up when the state comes back. */
function showFolder(path) {
  let p = '';
  for (const part of parentPath(path).split('/').filter(Boolean)) expanded.add(p = p ? `${p}/${part}` : part);
  saveExpanded();
  ui.sel = 'f:' + path;
  renderTree();
}

const tree = $('#tree');
tree.addEventListener('click', e => {
  const el = e.target.closest('.tr');
  if (!el) return;
  ui.sel = el.dataset.key;
  const r = rowOf(ui.sel);
  if (r?.type === 'folder') toggle(r.f.path);
  else markSel(false);
});
tree.addEventListener('dblclick', e => {
  const r = rowOf(e.target.closest('.tr')?.dataset.key);
  if (r?.type === 'host') connect(r.d.id);
});
tree.addEventListener('contextmenu', e => {
  e.preventDefault();
  const el = e.target.closest('.tr');
  if (!el) return;
  ui.sel = el.dataset.key;
  markSel(false);
  const r = rowOf(ui.sel);
  if (r.type === 'host') hostMenu(r.d, e.clientX, e.clientY);
  else folderMenu(r.f.path, e.clientX, e.clientY);
});
tree.addEventListener('keydown', e => {
  const i = ui.rows.findIndex(r => r.key === ui.sel);
  const r = ui.rows[i];
  if (e.key === 'ArrowDown' || e.key === 'ArrowUp') {
    e.preventDefault();
    const next = ui.rows[Math.max(0, Math.min(ui.rows.length - 1, i + (e.key === 'ArrowDown' ? 1 : -1)))];
    if (next) { ui.sel = next.key; markSel(); }
  } else if (e.key === 'ArrowRight' && r?.type === 'folder' && !r.open) {
    toggle(r.f.path, true);
  } else if (e.key === 'ArrowLeft' && r) {
    if (r.type === 'folder' && r.open) toggle(r.f.path, false);
    else {
      const parent = r.type === 'host' ? r.d.group : r.f.path.split('/').slice(0, -1).join('/');
      if (parent && rowOf('f:' + parent)) { ui.sel = 'f:' + parent; markSel(); }
    }
  } else if (e.key === 'Enter') {
    e.preventDefault();
    activate(r);
  } else if (e.key === 'Delete' && r?.type === 'host') {
    confirmDeleteHost(r.d).then(ok => { if (ok) post({ t: 'deleteHost', id: r.d.id }); });
  } else if (e.key === 'Delete' && r?.type === 'folder' && !folderHasHosts(S.devices, r.f.path)) {
    post({ t: 'deleteFolder', path: r.f.path });
  } else if (e.key === 'F2' && r?.type === 'host') {
    post({ t: 'edit', id: r.d.id });
  }
});

// ── drag & drop: a host or a folder onto a folder; onto a host — into that host's folder; onto empty space — top level ──
let dragged = null, dropRow = null, expandTimer = 0;

/** The folder a drop at this element would go into. */
function dropFolder(target) {
  const r = rowOf(target.closest('.tr')?.dataset.key);
  return !r ? '' : r.type === 'folder' ? r.f.path : r.d.group || '';
}

function clearDrop() {
  clearTimeout(expandTimer);
  dropRow = null;
  document.querySelectorAll('.tr.drop').forEach(x => x.classList.remove('drop'));
  tree.classList.remove('drop-root');
}

tree.addEventListener('dragstart', e => {
  const r = rowOf(e.target.closest('.tr')?.dataset.key);
  if (!r) return;
  dragged = r.type === 'host' ? { host: r.d.id, group: r.d.group || '' } : { path: r.f.path };
  e.dataTransfer.effectAllowed = 'move';
  e.dataTransfer.setData('text/plain', r.key);
  e.target.closest('.tr').classList.add('dragging');
});
tree.addEventListener('dragover', e => {
  if (!dragged) return;
  const folder = dropFolder(e.target);
  if (moveTarget(dragged, folder) == null) { clearDrop(); return; }
  e.preventDefault();
  e.dataTransfer.dropEffect = 'move';
  const row = folder ? tree.querySelector(`.tr[data-key="${CSS.escape('f:' + folder)}"]`) : null;
  if (row === dropRow && (row || tree.classList.contains('drop-root'))) return;
  clearDrop();
  dropRow = row;
  if (row) row.classList.add('drop');
  else tree.classList.add('drop-root');
  // Holding over a closed folder opens it, so a host can go deeper.
  if (row && !expanded.has(folder)) expandTimer = setTimeout(() => { toggle(folder, true); dropRow = null; }, 700);
});
tree.addEventListener('dragleave', e => { if (!tree.contains(e.relatedTarget)) clearDrop(); });
tree.addEventListener('drop', e => {
  e.preventDefault();
  const item = dragged, folder = dropFolder(e.target);
  dragged = null;
  clearDrop();
  const to = moveTarget(item, folder);
  if (to == null || !moveInto(item, folder)) return;
  // Keep the moved item in sight: its new folder open and the item selected.
  const wasOpen = !item.host && expanded.has(item.path);
  let path = '';
  for (const part of (item.host ? folder : to).split('/').filter(Boolean)) expanded.add(path = path ? path + '/' + part : part);
  if (!item.host && !wasOpen) expanded.delete(to); // a moved folder stays open or closed, as it was
  saveExpanded();
  ui.sel = item.host ? 'h:' + item.host : 'f:' + to;
});
document.addEventListener('dragend', () => {
  dragged = null;
  clearDrop();
  document.querySelectorAll('.dragging').forEach(x => x.classList.remove('dragging'));
}, true);

$('#q').addEventListener('input', e => {
  ui.query = e.target.value;
  ui.sel = null;
  renderTree();
  if (ui.query && ui.rows.length) { ui.sel = ui.rows[0].key; markSel(false); }
});
$('#q').addEventListener('keydown', e => {
  if (e.key === 'Enter') {
    e.preventDefault();
    const target = ui.query.trim();
    const r = rowOf(ui.sel) || ui.rows[0];
    if (r?.type === 'host' && !target.includes('@')) connect(r.d.id);
    else if (target) post({ t: 'quick', text: target, protocol: e.shiftKey ? 'WinBox' : 'Ssh' });
  } else if (e.key === 'ArrowDown') {
    e.preventDefault();
    tree.focus();
    if (!ui.sel && ui.rows.length) ui.sel = ui.rows[0].key;
    markSel();
  } else if (e.key === 'Escape') {
    e.target.value = '';
    ui.query = '';
    renderTree();
  }
});

document.addEventListener('click', e => {
  const t = e.target;
  const nav = t.closest('.nav[data-page]');
  if (nav) { post({ t: 'page', name: nav.dataset.page }); return; }
  const shell = t.closest('[data-shell]');
  if (shell) { post({ t: 'shell', id: shell.dataset.shell }); return; }
  if (t.closest('#update-btn')) { post({ t: 'page', name: 'settings' }); return; }
  if (t.closest('#vault-btn')) {
    const v = S.vault;
    post({ t: 'vault', action: !v.exists ? 'setup' : v.unlocked ? 'lock' : 'unlock' });
    return;
  }
  if (t.closest('#new-host')) {
    const r = rowOf(ui.sel);
    post({ t: 'newHost', group: r?.type === 'folder' ? r.f.path : r?.d.group || '' });
    return;
  }
  if (t.closest('#new-folder')) { newFolderHere(); return; }
  if (t.closest('#collapse-all')) { expanded.clear(); saveExpanded(); renderTree(); }
});

document.addEventListener('keydown', e => {
  if (e.ctrlKey && !e.shiftKey && (e.key === 'f' || e.key === 'F')) { e.preventDefault(); $('#q').focus(); $('#q').select(); }
  if (e.ctrlKey && !e.shiftKey && (e.key === 'n' || e.key === 'N')) { e.preventDefault(); post({ t: 'newHost', group: '' }); }
});

post({ t: 'ready' });
