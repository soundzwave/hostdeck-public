'use strict';

// Session tree next to the tabs (MobaXterm-style). Data comes from SidebarView (C#);
// editing happens in the hosts tab, the sidebar only asks for it.
let S = { devices: [], shells: [], vault: {}, version: '', open: {}, page: 'hosts', home: true, counts: {} };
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
    b.innerHTML = `${icon('download')}<div><div>${esc(t('Hostdeck {0} is available', u.latest))}</div><small>${esc(u.progress != null ? t('downloading {0}%', u.progress) : t("what's new and install"))}</small></div>`;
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
  return root;
}

const matches = (d, w) => [d.title, d.host, d.group, d.effectiveUser].some(v => v && v.toLowerCase().includes(w));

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

const folderRow = r =>
  `<div class="tr folder${r.open ? ' open' : ''}" data-key="${esc(r.key)}" style="--d:${r.depth}">` +
  `<span class="chev">${icon('chevron')}</span><span class="fi">${icon(r.open ? 'folderOpen' : 'folder')}</span>` +
  `<span class="nm">${esc(r.f.name)}</span><span class="cnt">${r.f.count}</span></div>`;

function hostRow(r) {
  const d = r.d, live = S.open[d.id];
  const tip = [d.host, PROTO[d.preferred], connectInfo(d)].filter(Boolean).join(' · ');
  return `<div class="tr host" data-key="${esc(r.key)}" style="--d:${r.depth}" title="${esc(tip)}">${tile(d, 'xs')}` +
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
  if (open) expanded.add(path); else expanded.delete(path);
  saveExpanded();
  renderTree();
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
  menu(x, y, folderMenuItems(path, [{ text: t('New host in group…'), icon: 'plus', run: () => post({ t: 'newHost', group: path }) }]));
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
  } else if (e.key === 'F2' && r?.type === 'host') {
    post({ t: 'edit', id: r.d.id });
  }
});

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
  const target = e.target;
  const nav = target.closest('.nav[data-page]');
  if (nav) { post({ t: 'page', name: nav.dataset.page }); return; }
  const shell = target.closest('[data-shell]');
  if (shell) { post({ t: 'shell', id: shell.dataset.shell }); return; }
  if (target.closest('#update-btn')) { post({ t: 'page', name: 'settings' }); return; }
  if (target.closest('#vault-btn')) {
    const v = S.vault;
    post({ t: 'vault', action: !v.exists ? 'setup' : v.unlocked ? 'lock' : 'unlock' });
    return;
  }
  if (target.closest('#new-host')) {
    const r = rowOf(ui.sel);
    post({ t: 'newHost', group: r?.type === 'folder' ? r.f.path : r?.d.group || '' });
    return;
  }
  if (target.closest('#collapse-all')) { expanded.clear(); saveExpanded(); renderTree(); }
});

document.addEventListener('keydown', e => {
  if (e.ctrlKey && !e.shiftKey && (e.key === 'f' || e.key === 'F')) { e.preventDefault(); $('#q').focus(); $('#q').select(); }
  if (e.ctrlKey && !e.shiftKey && (e.key === 'n' || e.key === 'N')) { e.preventDefault(); post({ t: 'newHost', group: '' }); }
});

post({ t: 'ready' });
