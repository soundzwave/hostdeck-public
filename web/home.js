'use strict';

// Hosts tab: cards, keychain, known hosts, settings. State comes from HomeView (C#) as {t:'state'};
// actions go back as messages. Shared helpers are in common.js; navigation is in the sidebar.
let S = { devices: [], folders: [], credentials: [], knownHosts: [], settings: {}, vault: {}, shells: [], version: '' };
const ui = { page: 'hosts', folder: '', query: '', view: 'grid', sel: null, results: [], shown: '' };
try { ui.view = localStorage.getItem('view') || 'grid'; } catch { }

host?.addEventListener('message', ev => {
  const m = ev.data;
  switch (m.t) {
    case 'state': S = m; renderAll(); break;
    case 'result': resolveRequest(m); break;
    case 'toast': toast(m.text, m.kind); break;
    case 'focusSearch': go('hosts'); $('#q').focus(); $('#q').select(); break;
    case 'newHost': go('hosts'); editHost(null, false, m.group); break;
    case 'editHost': go('hosts'); editHost(m.id, !!m.duplicate); break;
    case 'page': go(m.name); break;
  }
});

// ── rendering ──
function renderAll() {
  document.body.classList.toggle('still', S.settings.animations === false);
  shimmer();
  const groups = allGroups();
  // The open folder went away (deleted, renamed, its last host moved out): show the nearest one still there.
  while (ui.folder && !groups.includes(ui.folder)) ui.folder = parentPath(ui.folder);
  $('#groups-list').innerHTML = groups.map(g => `<option value="${esc(g)}">`).join('');
  renderPage();
}

// The background glow drifts and shifts hue (home.css .aurora). A timer moves it four times a second instead of a
// CSS animation: a running animation keeps the compositor drawing 60 frames a second, 10–20% of a core here, the
// timer about 1.5%. A step of a pixel or two in a blurry glow does not show. Stops while the page is not on screen.
const aurora = { start: performance.now(), timer: 0 };
function shimmer() {
  const still = document.body.classList.contains('still');
  const run = !still && document.visibilityState === 'visible';
  if (run === !!aurora.timer) return;
  if (run) {
    moveAurora();
    aurora.timer = setInterval(moveAurora, 250);
    return;
  }
  clearInterval(aurora.timer);
  aurora.timer = 0;
  if (still) $('.aurora').style.transform = $('.aurora').style.filter = '';
}
function moveAurora() {
  const t = (performance.now() - aurora.start) / 1000, el = $('.aurora');
  el.style.transform = `translate3d(${6 * Math.sin(t / 6.1)}%, ${4 * Math.sin(t / 4.7 + 1)}%, 0) ` +
    `rotate(${7 * Math.sin(t / 8.3)}deg) scale(${1 + .04 * Math.sin(t / 5.9)})`;
  el.style.filter = `hue-rotate(${45 * Math.sin(t / 5.5)}deg)`;
}
document.addEventListener('visibilitychange', shimmer);

function renderPage() {
  if (ui.page === 'hosts') renderHosts();
  else if (ui.page === 'keychain') renderKeychain();
  else if (ui.page === 'snippets') renderSnippets();
  else if (ui.page === 'known') renderKnown();
  else if (ui.page === 'settings') renderSettings();
}

function go(page) {
  if (page !== ui.page) ui.shown = ''; // coming back to the hosts page plays its entrance again
  ui.page = page;
  document.querySelectorAll('.page').forEach(p => p.classList.toggle('hidden', p.id !== 'page-' + page));
  document.querySelectorAll('.actions[data-for]').forEach(a => a.classList.toggle('hidden', a.dataset.for !== page));
  $('.search').classList.toggle('hidden', page !== 'hosts');
  const title = { keychain: t('Keys & passwords'), snippets: t('Snippets'), known: t('Known hosts'), settings: t('Settings') }[page];
  $('#page-title').textContent = title || '';
  $('#page-title').classList.toggle('hidden', !title);
  post({ t: 'page', name: page }); // the sidebar highlights the open page
  renderPage();
}

const allGroups = () => allFolderPaths(S.devices, S.folders).sort(cmp);

function folderChildren(path) {
  const prefix = path ? path + '/' : '';
  const counts = new Map();
  for (const d of S.devices) {
    if (!d.group || !d.group.startsWith(prefix) || d.group === path) continue;
    const name = d.group.slice(prefix.length).split('/')[0];
    counts.set(name, (counts.get(name) || 0) + 1);
  }
  // Empty folders made with "New folder" (or folders with only empty ones inside)
  for (const f of S.folders || []) {
    if (!f.startsWith(prefix) || f === path) continue;
    const name = f.slice(prefix.length).split('/')[0];
    if (!counts.has(name)) counts.set(name, 0);
  }
  return [...counts].map(([name, count]) => ({ name, full: prefix + name, count })).sort((a, b) => cmp(a.name, b.name));
}

const matches = (d, w) => [d.title, d.host, d.group, d.effectiveUser, d.notes, d.platformName].some(v => v && v.toLowerCase().includes(w));
const looksLikeTarget = t => t && (isUrl(t) || (!/\s/.test(t) && /^[\w.\-:@\[\]]+$/.test(t)));

function renderHosts() {
  const raw = ui.query.trim(), q = raw.toLowerCase();
  let folders = [], hosts;
  if (q) {
    const words = q.split(/\s+/);
    hosts = S.devices.filter(d => words.every(w => matches(d, w)));
    $('#crumbs').innerHTML = `<span>${t('Search: {0}', p(hosts.length, '{0} host|{0} hosts'))}</span>`;
  } else {
    folders = folderChildren(ui.folder);
    hosts = S.devices.filter(d => d.group === ui.folder);
    const parts = ui.folder ? ui.folder.split('/') : [];
    $('#crumbs').innerHTML = [`<a data-path="">${t('All hosts')}</a>`]
      .concat(parts.map((p, i) => `${icon('chevron')}<a data-path="${esc(parts.slice(0, i + 1).join('/'))}">${esc(p)}</a>`)).join('');
  }
  hosts.sort((a, b) => cmp(a.title, b.title));
  ui.results = hosts;

  const quick = $('#quick');
  const direct = looksLikeTarget(raw);
  quick.classList.toggle('hidden', !direct);
  if (direct)
    quick.innerHTML = isComPort(raw)
      ? `${t('Open port {0}', `<b>${esc(raw.toUpperCase())}</b>`)}<button class="btn small" data-quick="Serial">${PROTO.Serial}</button>` +
        `<span class="note">${t('Enter — open; baud rate after a colon: COM3:115200')}</span>`
      : isUrl(raw)
      ? `${t('Open {0}', `<b>${esc(raw)}</b>`)}<button class="btn small" data-quick="Web">${PROTO.Web}</button><span class="note">${t('Enter — open in a tab')}</span>`
      : t('Connect to {0}', `<b>${esc(raw)}</b>`) +
        Object.entries(PROTO).filter(([p]) => p !== 'Serial').map(([p, n]) => `<button class="btn small" data-quick="${p}">${n}</button>`).join('') +
        `<span class="note">${t('Enter — {0}, Shift+Enter — WinBox', raw.includes('@') || !hosts.length ? 'SSH' : t('first matching host'))}</span>`;

  $('#groups-block').classList.toggle('hidden', !folders.length);
  $('#groups').innerHTML = folders.map(f =>
    `<div class="card" data-folder="${esc(f.full)}" draggable="true"><div class="tile folder">${icon('folder')}</div>` +
    `<div class="meta"><div class="name">${esc(f.name)}</div><div class="sub">${f.count ? p(f.count, '{0} host|{0} hosts') : t('empty')}</div></div></div>`).join('');
  $('#hosts-block').classList.toggle('hidden', !hosts.length);
  $('#hosts-title').textContent = q ? t('Search results') : t('Hosts');
  $('#hosts').className = ui.view === 'list' ? 'list' : 'grid';
  $('#hosts').innerHTML = hosts.map(ui.view === 'list' ? hostRow : hostCard).join('');

  const empty = $('#empty');
  const nothing = !folders.length && !hosts.length;
  empty.classList.toggle('hidden', !nothing);
  if (nothing)
    empty.innerHTML = !S.devices.length
      ? `<div class="big">${t('No hosts yet')}</div><div>${t('Add a host or import from WinBox and MobaXterm.')}</div>
         <button class="btn primary" data-empty="new">${icon('plus')}${t('New host')}</button> <button class="btn" data-empty="import">${icon('download')}${t('Import')}</button>`
      : q ? `<div class="big">${t('Nothing found')}</div><div>${direct ? t('You can connect directly with the buttons above.') : ''}</div>`
        : `<div class="big">${t('This folder is empty')}</div><div>${t('Drag hosts here from other folders, or add a new one.')}</div>
           <button class="btn primary" data-empty="new">${icon('plus')}${t('New host')}</button>`;

  document.querySelectorAll('#view-toggle button').forEach(b => b.classList.toggle('on', b.dataset.view === ui.view));
  // Cards come in one after another when a folder or the view opens, not on every refresh (status, sessions) or keystroke.
  const shown = [ui.folder, ui.view, q ? 'search' : ''].join('|');
  if (shown !== ui.shown) {
    ui.shown = shown;
    enter(document.querySelectorAll('#groups > .card, #hosts > *'));
  }
  markSelection();
}

const hostActions = d =>
  `<div class="card-actions"><button class="icon-btn go" data-act="connect" title="${t('Connect — {0}', PROTO[d.preferred])}">${icon('play')}</button>` +
  `<button class="icon-btn" data-act="edit" title="${t('Edit')}">${icon('edit')}</button></div>`;

const hostCard = d =>
  `<div class="card" data-host="${d.id}" draggable="true">${tile(d)}<div class="meta"><div class="name">${esc(d.title)}</div>` +
  `<div class="sub">${[d.title !== d.host ? d.host : '', d.platformName, PROTO[d.preferred], connectInfo(d)].filter(Boolean).map(esc).join(' · ')}</div></div>${hostActions(d)}</div>`;

const hostRow = d =>
  `<div class="row" data-host="${d.id}" draggable="true">${tile(d, 'small')}<div class="name">${esc(d.title)}</div><div class="c">${esc(d.host)}</div>` +
  `<div><span class="chip p-${d.preferred}">${PROTO[d.preferred]}</span></div><div class="c">${esc(connectInfo(d) || '—')}</div>` +
  `<div class="c">${esc(d.group || '—')}</div>${hostActions(d)}</div>`;

function markSelection() {
  document.querySelectorAll('[data-host]').forEach(e => e.classList.toggle('sel', e.dataset.host === ui.sel));
  document.querySelector(`[data-host="${ui.sel}"]`)?.scrollIntoView({ block: 'nearest' });
}

function renderKeychain() {
  const v = S.vault;
  $('#vault-banner').innerHTML = !v.exists
    ? banner(t('Password vault not created'),
        (v.legacy ? t('{0} from the previous version will move into it.', p(v.legacy, '{0} saved password|{0} saved passwords')) + ' ' : '') +
        t('Passwords and SSH keys are stored encrypted (AES-256) and unlocked with the master password or Windows Hello.'), 'setup', t('Create vault'))
    : !v.unlocked ? banner(t('Vault locked'), t('Logins are visible; passwords and keys after unlocking.'), 'unlock', v.hello ? t('Unlock · Windows Hello') : t('Open'))
    : '';
  const creds = [...S.credentials].sort((a, b) => (b.isDefault - a.isDefault) || cmp(a.name, b.name));
  $('#creds').innerHTML = creds.length ? creds.map(c => {
    const bits = [c.user || t('no login'), c.hasPassword ? t('password') : '', c.keyType ? t('{0} key', c.keyType) : '', c.uses ? p(c.uses, '{0} host|{0} hosts') : ''].filter(Boolean);
    return `<div class="card" data-cred="${c.id}"><div class="tile key">${icon('key')}</div><div class="meta"><div class="name">${esc(c.name)} ${c.isDefault ? `<span class="chip default">${t('default')}</span>` : ''}</div>` +
      `<div class="sub">${bits.map(esc).join(' · ')}</div></div><div class="card-actions">` +
      (c.hasPassword ? `<button class="icon-btn" data-act="copy" title="${t('Copy password')}">${icon('copy')}</button>` : '') +
      `<button class="icon-btn" data-act="edit" title="${t('Edit')}">${icon('edit')}</button></div></div>`;
  }).join('') : `<div class="empty" style="grid-column:1/-1"><div class="big">${t('No accounts')}</div><div>${t('An account is a login with a password or SSH key shared by many hosts: change the password once and it updates everywhere.')}</div>
      <button class="btn primary" data-act="new-cred">${icon('plus')}${t('Account')}</button></div>`;
}

const banner = (title, text, action, button) =>
  `<div class="banner"><div class="tile key">${icon('lock')}</div><div class="meta"><div class="name">${title}</div><div class="sub">${text}</div></div>` +
  `<button class="btn primary" data-vault="${action}">${button}</button></div>`;

function renderSnippets() {
  const list = [...(S.snippets || [])].sort((a, b) => cmp(a.name, b.name));
  $('#snippets').innerHTML = list.length ? list.map(s => {
    const lines = s.text.split('\n');
    const bits = [p(lines.length, '{0} line|{0} lines'), s.run ? t('with Enter') : t('without Enter')];
    return `<div class="card snippet" data-snippet="${s.id}"><div class="tile snip">${icon('zap')}</div><div class="meta"><div class="name">${esc(s.name)}</div>` +
      `<div class="sub mono">${esc(lines[0])}${lines.length > 1 ? ' …' : ''}</div><div class="sub">${bits.join(' · ')}</div></div>` +
      `<div class="card-actions"><button class="icon-btn" data-act="edit" title="${t('Edit')}">${icon('edit')}</button></div></div>`;
  }).join('') : `<div class="empty" style="grid-column:1/-1"><div class="big">${t('No snippets')}</div>` +
    `<div>${t('A snippet is commands you type often: {0}, {1}, a piece of config.', '<span class="mono">/system resource print</span>', '<span class="mono">show ip int brief</span>')} ` +
    `${t('In a terminal, Ctrl+Shift+S picks one and sends it; with MultiExec on, the snippet goes to all checked terminals.')}</div>` +
    `<button class="btn primary" data-act="new-snippet">${icon('plus')}${t('Snippet')}</button></div>`;
}

function editSnippet(id) {
  const src = id ? S.snippets.find(s => s.id === id) : null;
  const s = src ? { ...src } : { id: null, name: '', text: '', run: true };
  const body =
    field(t('Name'), `<input class="in" name="name" value="${esc(s.name)}" placeholder="${t('e.g. “router resources”')}">`) +
    field(t('Commands'), `<textarea class="in key" name="text" rows="10" spellcheck="false" placeholder="/system resource print">${esc(s.text)}</textarea>`) +
    `<div class="setting" style="border:0;padding:4px 0"><div class="label">${t('Press Enter after the last line')}` +
    `<small>${t('Turn off to leave the command on the input line, so you can finish or check it before running.')}</small></div>${toggle('snippetRun', s.run)}</div>` +
    `<div class="note">${t('Lines are sent one at a time with an 80 ms pause, so a long config does not lose characters on slow devices.')} ` +
    `${t('In a terminal: Ctrl+Shift+S or the tab menu → “Snippets”.')}</div>`;
  const foot = (s.id ? `<button class="btn danger" data-act="delete" title="${t('Delete snippet')}">${icon('trash')}</button>` : '') +
    `<span class="grow"></span><button class="btn" data-act="cancel">${t('Cancel')}</button><button class="btn primary" data-act="save">${t('Save')}</button>`;
  const dr = openDrawer(s.id ? t('Snippet') : t('New snippet'), body, foot);
  const val = n => dr.querySelector(`[name="${n}"]`)?.value ?? '';
  dr.querySelector('[data-act="save"]').onclick = async () => {
    if (!val('text').trim()) { dr.querySelector('[name="text"]').focus(); return toast(t('Add at least one command'), 'error'); }
    const r = await request({ t: 'saveSnippet', snippet: { id: s.id, name: val('name').trim(), text: val('text'), run: dr.querySelector('[data-set="snippetRun"]').checked } });
    if (!r.ok) return toast(r.error, 'error');
    closeDrawer();
  };
  dr.querySelector('[data-act="delete"]')?.addEventListener('click', async () => {
    if (!await confirmBox(t('Delete “{0}”?', s.name), t('The snippet will disappear from all terminals.'), t('Delete'))) return;
    post({ t: 'deleteSnippet', id: s.id });
    closeDrawer();
  });
  setTimeout(() => dr.querySelector(s.id ? '[name="text"]' : '[name="name"]').focus(), 60);
}

function renderKnown() {
  $('#known').innerHTML = S.knownHosts.length
    ? `<div class="table">${S.knownHosts.map(k =>
        `<div class="trow"><div class="name">${esc(k.key)}</div><div class="mono" title="${esc(k.value)}">${esc(k.value)}</div>` +
        `<button class="icon-btn" data-known="${esc(k.key)}" title="${t('Forget key')}">${icon('trash')}</button></div>`).join('')}</div>
       <p class="note">${t('SSH server keys and self-signed certificates of web interfaces (https://…) are remembered on the first connection. If a key or certificate changes, Hostdeck warns you. A forgotten one is remembered again on the next connection.')}</p>`
    : `<div class="empty"><div class="big">${t('Nothing here yet')}</div><div>${t('SSH server keys and web interface certificates appear here after the first connection.')}</div></div>`;
}

function renderSettings() {
  const page = $('#page-settings');
  const st = S.settings, v = S.vault;
  // While the user types in a field, only the vault block is refreshed so the input keeps focus.
  if (page.contains(document.activeElement) && page.querySelector('#vault-section')) {
    page.querySelector('#vault-section').outerHTML = vaultSection();
    return;
  }
  const opt = (value, text, cur) => `<option value="${value}" ${String(value) === String(cur) ? 'selected' : ''}>${text}</option>`;
  page.innerHTML = vaultSection() + `
    <div class="section"><h3>${t('Connection')}</h3>
      <div class="setting"><div class="label">${t('Double-click on a host')}<small>${t('If a host has its own choice, that one is used.')}</small></div>
        <select class="in" style="width:410px" data-set="doubleClick">${opt('Auto', t('Auto: MikroTik → WinBox, Windows → RDP, others → SSH'), st.doubleClick)}${opt('Ssh', t('Always SSH'), st.doubleClick)}${opt('WinBox', t('Always WinBox'), st.doubleClick)}</select></div>
      <div class="setting"><div class="label">WinBox<small>${st.winboxFound ? esc(st.winboxFound) : t('not found')}</small></div>
        <div class="with-btn" style="width:430px"><input class="in" data-set="winboxPath" value="${esc(st.winboxPath)}" placeholder="${t('find automatically')}">
        <button class="btn small" data-act="browse-winbox">${t('Browse…')}</button><button class="btn small" data-act="find-winbox">${t('Find')}</button></div></div>
    </div>
    <div class="section"><h3>${t('Terminal')}</h3>
      <div class="setting"><div class="label">${t('Restore tabs')}<small>${t('On startup, reopen the tabs that were open when Hostdeck was closed (except captured WinBox windows).')}</small></div>${toggle('restoreTabs', st.restoreTabs)}</div>
      <div class="setting"><div class="label">${t('On startup open')}<small>${st.restoreTabs
          ? t('The Hosts tab is always on the left; this is the tab that opens next to it if there is nothing to restore.')
          : t('The Hosts tab is always on the left; this is the tab that opens next to it.')}</small></div>
        <select class="in" style="width:300px" data-set="startupTab">${opt('auto', t('PowerShell (7 if installed)'), st.startupTab)}${
          S.shells.map(s => opt(s.id, esc(s.title), st.startupTab)).join('')}${opt('hosts', t('Hosts only'), st.startupTab)}</select></div>
      <div class="setting"><div class="label">${t('Font')}</div><input class="in" style="width:300px" list="fonts-list" data-set="fontFamily" value="${esc(st.fontFamily)}"></div>
      <div class="setting"><div class="label">${t('Font size')}</div><input class="in short" type="number" min="7" max="40" data-set="fontSize" value="${st.fontSize}"></div>
      <div class="setting"><div class="label">${t('Scrollback lines')}</div><input class="in short" type="number" min="1000" max="200000" step="1000" data-set="scrollback" value="${st.scrollback}"></div>
      <div class="setting"><div class="label">${t('Copy on select')}<small>${t('Selected text goes straight to the clipboard and right-click pastes. When off, right-click copies the selection, or pastes when nothing is selected. With a selection, Ctrl+C always copies; Ctrl+V and Shift+Insert paste.')}</small></div>${toggle('copyOnSelect', st.copyOnSelect)}</div>
      <div class="setting"><div class="label">${t('Resource monitor')}<small>${t('At the bottom of an SSH tab: CPU, memory, disk and uptime of MikroTik and Linux, plus load and network for Linux. Refreshes every 5 seconds while the tab is on screen.')}</small></div>${toggle('hostMonitor', st.hostMonitor)}</div>
    </div>
    ${backgroundSection(st.background || {})}
    <div class="section"><h3>${t('Interface')}</h3>
      <div class="setting"><div class="label">Language · Язык<small>${st.language !== st.languageRunning
          ? `${t('The new language takes effect after Hostdeck restarts.')} <a href="#" data-act="restart">${t('Restart now')}</a>`
          : t('Takes effect after Hostdeck restarts; open tabs reopen if “Restore tabs” is on.')}</small></div>
        <select class="in" style="width:300px" data-set="language">${(st.languages || []).map(l => opt(l.code, esc(l.name), st.language)).join('')}</select></div>
      <div class="setting"><div class="label">${t('Animations')}<small>${t('Tabs slide apart and away smoothly, cards and folders unfold, menus and windows fade in, the connection dot pulses, and the Hosts tab background shimmers.')}</small></div>${toggle('animations', st.animations)}</div>
    </div>
    ${syncSection(st.sync || {})}
    <div class="section"><h3>${t('Session logging')}</h3><p>${t('Terminal output is saved as plain text, without colors or control sequences. To turn it on for one tab: tab menu → “Log to file”.')}</p>
      <div class="setting"><div class="label">${t('Log all sessions')}<small>${t('Every new SSH, Telnet, COM and local terminal tab goes to its own file named with the date and title.')}</small></div>${toggle('logSessions', st.logSessions)}</div>
      <div class="setting"><div class="label">${t('Folder')}</div>
        <div class="with-btn" style="width:430px"><input class="in" data-set="logFolder" value="${esc(st.logFolder)}" placeholder="${esc(st.logFolderDefault)}">
        <button class="btn small" data-act="browse-logs">${t('Browse…')}</button><button class="btn small" data-act="open-logs">${t('Open')}</button></div></div>
      <div class="setting"><div class="label">${t('Timestamp at the start of lines')}<small>${t('[17:05:12] before each line.')}</small></div>${toggle('logTimestamps', st.logTimestamps)}</div>
    </div>
    ${highlightSection(st.highlight)}
    <div class="section"><h3>${t('Import')}</h3><p>${t('Hosts from other programs. Addresses that already exist are unchecked by default.')}</p>
      <div class="setting"><div class="label">${t('Auto-import from MobaXterm')}<small>${t('On startup and whenever MobaXterm sessions change: new ones are added, changed ones are updated. Hosts deleted here do not come back.')}</small></div>${toggle('mobaAutoImport', st.mobaAutoImport)}</div>
      <div class="setting"><div class="label">${t('MobaXterm sessions file')}<small>${st.mobaFound ? esc(st.mobaFound) : t('not found')}</small></div>
        <div class="with-btn" style="width:430px"><input class="in" data-set="mobaPath" value="${esc(st.mobaPath)}" placeholder="${t('the installed MobaXterm\'s file')}">
        <button class="btn small" data-act="browse-moba">${t('Browse…')}</button><button class="btn small" data-import="mobasync">${t('Sync')}</button></div></div>
      <div class="buttons" style="margin-top:12px"><button class="btn" data-import="winbox">${icon('download')}${t('WinBox address book')}</button>
      <button class="btn" data-import="moba">${icon('download')}${t('MobaXterm sessions')}</button>
      <button class="btn" data-import="putty">${icon('download')}${t('PuTTY sessions')}</button>
      <button class="btn" data-import="rdm">${icon('download')}Remote Desktop Manager</button>
      <button class="btn" data-import="csv">${icon('download')}${t('CSV table')}</button>
      <button class="btn" data-import="capture">${icon('window')}${t('Capture open WinBox windows')}</button>
      <button class="btn" data-import="duplicates" title="${t('Hosts with the same address: keep one (completed from the others) or all of them')}">${icon('copy')}${t('Address matches…')}</button></div>
    </div>
    ${updateSection(S.update || {})}
    ${reportSection(S.report || {})}
    <div class="section" id="about-section"><h3>${t('About')}</h3><p>${t('Hostdeck {0} — SSH, SFTP, Telnet, COM port, WinBox, RDP, VNC, web interfaces and local terminals in tabs.', esc(S.version))}<br>${t('Settings: {0}', `<span class="mono">${esc(S.configPath)}</span>`)}</p>
      <p>${t('Authors: {0} and {1}.', 'soundzwave', 'Claude (Anthropic)')} ${t('Open source under the MIT License.')}</p>
      <div class="buttons"><button class="btn" data-act="open-project">${icon('link')}${t('Project on GitHub')}</button></div></div>`;
  updateHighlightPreview();
  updateBackgroundPreview();
}

const BG_FITS = {
  cover: ['Fill', 'cover', 'no-repeat'], contain: ['Fit', 'contain', 'no-repeat'],
  stretch: ['Stretch', '100% 100%', 'no-repeat'], center: ['Center', 'auto', 'no-repeat'], tile: ['Tile', 'auto', 'repeat'],
};

function backgroundSection(b) {
  const opt = (value, text) => `<option value="${value}" ${value === b.fit ? 'selected' : ''}>${text}</option>`;
  const range = (key, min, max, step, value, unit) =>
    `<div class="range"><input type="range" min="${min}" max="${max}" step="${step}" data-set="${key}" value="${value}"><span>${value}${unit}</span></div>`;
  return `<div class="section" id="bg-section"><h3>${t('Terminal background')}</h3>
    <p>${t('A picture behind the text of SSH, Telnet, COM port and local terminals, as in Windows Terminal. It is kept on this computer: sync does not carry it.')}</p>
    <div class="setting"><div class="label">${t('Picture')}<small>${b.url ? esc(b.name || '') : t('none · JPEG, PNG, GIF, WebP or BMP up to {0} MB', b.maxMb)}</small></div>
      <div class="buttons"><button class="btn small" data-act="pick-bg">${b.url ? t('Change…') : t('Choose…')}</button>${
        b.url ? `<button class="btn small" data-act="clear-bg">${t('Remove')}</button>` : ''}</div></div>
    ${b.url ? `
    <div class="setting"><div class="label">${t('Visibility')}<small>${t('Lower — a darker picture and easier-to-read text.')}</small></div>${range('backgroundOpacity', 5, 100, 5, b.opacity, '%')}</div>
    <div class="setting"><div class="label">${t('Blur')}</div>${range('backgroundBlur', 0, 30, 1, b.blur, ' px')}</div>
    <div class="setting"><div class="label">${t('Placement')}</div>
      <select class="in" style="width:220px" data-set="backgroundFit">${Object.entries(BG_FITS).map(([k, [label]]) => opt(k, t(label))).join('')}</select></div>
    <div class="bg-preview" data-url="${esc(b.url)}"><div class="bg-layer"></div><div class="hl-preview" id="bg-preview-text"></div></div>` : ''}
  </div>`;
}

/** The preview takes what is in the form right now (saving waits half a second). */
function updateBackgroundPreview() {
  const section = $('#bg-section'), box = section?.querySelector('.bg-preview');
  if (!box) return;
  const val = key => section.querySelector(`[data-set="${key}"]`).value;
  for (const r of section.querySelectorAll('.range')) {
    const input = r.querySelector('input');
    r.querySelector('span').textContent = input.value + (input.dataset.set === 'backgroundBlur' ? ' px' : '%');
  }
  const [, size, repeat] = BG_FITS[val('backgroundFit')] || BG_FITS.cover;
  const blur = +val('backgroundBlur');
  Object.assign(box.querySelector('.bg-layer').style, {
    backgroundImage: `url("${encodeURI(box.dataset.url)}")`, backgroundSize: size, backgroundRepeat: repeat,
    opacity: +val('backgroundOpacity') / 100, filter: blur ? `blur(${blur}px)` : '', inset: blur ? `${-2 * blur}px` : '0',
  });
  const text = $('#bg-preview-text');
  if (!text.innerHTML) text.innerHTML = HL_SAMPLE.map(line => Highlighter.toHtml(line, S.settings.highlight)).join('<br>');
}

function syncSection(y) {
  const computers = (y.computers || []).map(c => esc(c.name) + (c.me ? ' ' + t('(this one)') : '')).join(', ');
  const state = !y.enabled ? t('Off.')
    : y.error ? `<span style="color:var(--bad)">${esc(y.error)}</span>`
    : y.last ? t('Synced at {0} · computers: {1}', esc(y.last), computers)
    : t('Preparing…');
  const secrets = {
    Shared: t('Passwords and SSH keys are synced, encrypted with the master password.'),
    Locked: t('Passwords are synced while the vault is unlocked.'),
    NeedJoin: t('Passwords from the other computers are not connected yet: their vault’s master password is needed.'),
    None: t('There is no password vault: hosts are synced without passwords.'),
  }[y.secrets] || '';
  return `<div class="section" id="sync-section"><h3>${t('Sync')}</h3>
    <p>${t('Hosts, accounts, snippets, known host keys and personal settings stay the same on all your computers. Each computer writes its own file to a shared folder; passwords and keys are stored there only encrypted. The window, open tabs and program paths stay per computer.')}</p>
    <div class="setting"><div class="label">${t('Sync between computers')}<small>${state}</small></div>${toggle('syncEnabled', y.enabled)}</div>
    <div class="setting"><div class="label">${t('Folder')}<small>${t('The same folder on every computer, for example in OneDrive.')}</small></div>
      <div class="with-btn" style="width:430px"><input class="in" data-set="syncFolder" value="${esc(y.folder)}" placeholder="${esc(y.defaultFolder || t('choose a folder'))}">
      <button class="btn small" data-act="browse-sync">${t('Browse…')}</button></div></div>
    ${y.enabled ? `<div class="setting"><div class="label">${t('Passwords')}<small>${secrets}</small></div><div class="buttons">
      ${y.secrets === 'NeedJoin' ? `<button class="btn small primary" data-act="sync-join">${t('Connect the vault')}</button>` : ''}
      <button class="btn small" data-act="sync-now">${icon('refresh')}${t('Sync now')}</button></div></div>` : ''}
  </div>`;
}

function updateSection(u) {
  const state = u.checking ? t('Checking…')
    : u.progress != null ? t('Downloading Hostdeck {0}: {1}%', esc(u.latest), u.progress)
    : u.available ? `<span style="color:var(--ok)">${t('Hostdeck {0} is available', esc(u.latest))}</span>${u.date ? ' ' + t('(released {0})', esc(u.date)) : ''}`
    : u.error ? `<span style="color:var(--bad)">${esc(u.error)}</span>`
    : u.checkedAt ? t('Latest version installed · checked at {0}', esc(u.checkedAt))
    : t('Not checked yet.');
  // Release notes are the CHANGELOG section: "- " items, `code`.
  const notes = u.available && u.notes ? `<div class="release-notes">${esc(u.notes).replace(/`([^`]+)`/g, '<code>$1</code>')}</div>` : '';
  return `<div class="section" id="update-section"><h3>${t('Updates')}</h3>
    <p>${t(u.signed
      ? 'New versions are published on GitHub ({0}): Hostdeck downloads the MSI, verifies its SHA-256 and signature, installs it and starts again. A file with another signature or none is not installed.'
      : 'New versions are published on GitHub ({0}): Hostdeck downloads the MSI, verifies its SHA-256, installs it and starts again.',
      `<a href="#" data-act="open-releases">${t('project releases')}</a>`)}</p>
    <div class="setting"><div class="label">Hostdeck ${esc(u.current || S.version)}<small>${state}</small></div><div class="buttons">
      <button class="btn small" data-act="update-check" ${u.checking ? 'disabled' : ''}>${icon('refresh')}${t('Check')}</button>
      ${u.available ? `<button class="btn small primary" data-act="update-install" ${u.progress != null || !u.hasMsi ? 'disabled' : ''}>${icon('download')}${t('Install {0}', esc(u.latest))}</button>` : ''}
    </div></div>
    <div class="setting"><div class="label">${t('Check on startup')}</div>${toggle('checkUpdates', u.enabled)}</div>
    ${notes}
  </div>`;
}

function reportSection(r) {
  const log = r.errors
    ? t('The error log has {0}, the latest at {1}.', p(r.errors, '{0} entry|{0} entries'), esc(r.last || ''))
    : t('The error log is empty.');
  return `<div class="section" id="report-section"><h3>${t('Report a problem')}</h3>
    <p>${t('A new GitHub issue opens with the Hostdeck version, Windows and the latest error log entries filled in. Describe what happened and submit it. Issues are public: before submitting, remove addresses, names and anything else that should not be on the internet.')}</p>
    <div class="setting"><div class="label">${t('Error log')}<small>${log}</small></div><div class="buttons">
      ${r.errors ? `<button class="btn small" data-act="open-error-log">${t('Open the log')}</button>` : ''}
      <button class="btn small primary" data-act="report-problem">${t('Report a problem')}</button>
    </div></div>
  </div>`;
}

const HL_GROUPS = { red: 'Bad', green: 'Good', yellow: 'Warning', violet: 'Info' };
const HL_SAMPLE = [
  'ether1: link up, running=true disabled=false',
  'GigabitEthernet1/0/24 is down, line protocol is down (err-disabled)',
  'interface Gi1/0/1 switchport mode trunk, native vlan 1; Gi1/0/2 access vlan 20',
  'BGP neighbor 10.0.0.1 established, peer 4C:5E:0C:12:34:56 reachable',
  'warning: connection timed out, retry in 5s, CRC errors: 12',
];

function highlightSection(h) {
  const words = color => h.rules.find(r => r.color === color)?.words || '';
  const c = Highlighter.colors;
  return `<div class="section" id="hl-section"><h3>${t('Terminal highlighting')}</h3>
    <p>${t('Words in SSH and local terminal output are colored. Text the device has colored itself and full-screen programs (vim, htop, mc) are left alone.')}</p>
    <div class="setting"><div class="label">${t('Highlight words')}</div>${toggle('highlight', h.enabled)}</div>
    ${Object.entries(HL_GROUPS).map(([color, label]) =>
      `<div class="setting"><div class="label"><span class="swatch" style="background:${c[color]}"></span>${t(label)}<small>${t('comma-separated, phrases allowed')}</small></div>` +
      `<textarea class="in hl-words" data-set="hlWords:${color}" spellcheck="false">${esc(words(color))}</textarea></div>`).join('')}
    <div class="setting"><div class="label">${t('IP addresses')} <span class="mono" style="color:${c.cyan}">10.0.0.1/24</span></div>${toggle('highlightIp', h.ip)}</div>
    <div class="setting"><div class="label">${t('MAC addresses')} <span class="mono" style="color:${c.magenta}">4C:5E:0C:12:34:56</span></div>${toggle('highlightMac', h.mac)}</div>
    <div class="setting"><div class="label">${t('Interfaces')} <span class="mono" style="color:${c.blue}">ether1 · Gi1/0/24</span></div>${toggle('highlightInterfaces', h.iface)}</div>
    <div class="hl-preview" id="hl-preview"></div>
    <div class="buttons" style="margin-top:10px"><button class="btn small" data-act="hl-reset">${t('Restore default words')}</button></div>
  </div>`;
}

/** Live preview from what is in the form right now (saving is debounced). */
function updateHighlightPreview() {
  const section = $('#hl-section');
  if (!section) return;
  const on = key => section.querySelector(`[data-set="${key}"]`).checked;
  const cfg = {
    enabled: on('highlight'), ip: on('highlightIp'), mac: on('highlightMac'), iface: on('highlightInterfaces'),
    rules: Object.keys(HL_GROUPS).map(color => ({ color, words: section.querySelector(`[data-set="hlWords:${color}"]`).value })),
  };
  $('#hl-preview').innerHTML = HL_SAMPLE.map(line => Highlighter.toHtml(line, cfg)).join('<br>');
}

const toggle = (key, on, disabled) =>
  `<label class="switch"><input type="checkbox" data-set="${key}" ${on ? 'checked' : ''} ${disabled ? 'disabled' : ''}><span></span></label>`;

function vaultSection() {
  const v = S.vault, st = S.settings;
  const opt = (value, text) => `<option value="${value}" ${value === st.autoLockMinutes ? 'selected' : ''}>${text}</option>`;
  if (!v.exists)
    return `<div class="section" id="vault-section"><h3>${t('Password vault')}</h3><p>${t('Not created. Passwords and SSH keys will be stored encrypted (AES-256, master password + Windows Hello).')}` +
      (v.legacy ? ' ' + t('Found {0} from the previous version — they will move into the vault.', p(v.legacy, '{0} saved password|{0} saved passwords')) : '') +
      `</p><button class="btn primary" data-vault="setup">${t('Create vault')}</button></div>`;
  return `<div class="section" id="vault-section"><h3>${t('Password vault')}</h3><p>${v.unlocked ? t('Unlocked.') : t('Locked.')} ${t('The master password cannot be recovered — without it, saved passwords cannot be read.')}</p>
    <div class="buttons" style="margin-bottom:8px">${v.unlocked ? `<button class="btn" data-vault="lock">${t('Lock')}</button>` : `<button class="btn primary" data-vault="unlock">${t('Open')}</button>`}
      <button class="btn" data-vault="change">${t('Change master password')}</button></div>
    <div class="setting"><div class="label">Windows Hello<small>${v.helloAvailable ? t('Unlock with a PIN, fingerprint or face.') : t('Not available on this computer.')}</small></div>${toggle('hello', v.hello, !v.helloAvailable)}</div>
    <div class="setting"><div class="label">${t('Lock when idle')}</div><select class="in" style="width:170px" data-set="autoLockMinutes">${
      opt(5, p(5, '{0} minute|{0} minutes'))}${opt(15, p(15, '{0} minute|{0} minutes'))}${opt(30, p(30, '{0} minute|{0} minutes'))}${
      opt(60, p(1, '{0} hour|{0} hours'))}${opt(240, p(4, '{0} hour|{0} hours'))}${opt(0, t('never'))}</select></div>
    <div class="setting"><div class="label">${t('Lock with Windows')}<small>${t('Win+L or locking the session also locks the vault.')}</small></div>${toggle('lockWithWindows', st.lockWithWindows)}</div>
  </div>`;
}

// ── drawer ──
function openDrawer(title, body, foot) {
  const d = $('#drawer');
  d.innerHTML = `<div class="drawer-head"><h3>${title}</h3><button class="icon-btn" data-act="close">${icon('x')}</button></div>` +
    `<div class="drawer-body">${body}</div><div class="drawer-foot">${foot}</div>`;
  $('#scrim').classList.remove('hidden');
  requestAnimationFrame(() => d.classList.add('open'));
  d.querySelector('[data-act="close"]').onclick = closeDrawer;
  d.querySelector('[data-act="cancel"]')?.addEventListener('click', closeDrawer);
  return d;
}

function closeDrawer() {
  $('#drawer').classList.remove('open');
  $('#scrim').classList.add('hidden');
}

const field = (label, html) => `<div class="field"><label>${label}</label>${html}</div>`;
const port = (label, name, value) => `<div><span>${label}</span><input class="in" type="number" min="1" max="65535" name="${name}" value="${value}"></div>`;
const BAUD_RATES = [1200, 2400, 4800, 9600, 19200, 38400, 57600, 115200, 230400, 460800, 921600];
const SERIAL_FORMATS = ['8N1', '8E1', '8O1', '8N2', '7E1', '7O1', '7N1'];
const FLOW = { None: t('None'), XonXoff: 'XON/XOFF', RtsCts: 'RTS/CTS' };
const options = (values, current, label = v => v) =>
  values.map(v => `<option value="${esc(String(v))}" ${String(v) === String(current) ? 'selected' : ''}>${esc(label(v))}</option>`).join('');

function passwordField(name, saved, label = t('Password')) {
  return field(label, `<div class="with-btn"><input class="in" type="password" name="${name}" autocomplete="new-password"
      placeholder="${saved ? '•••••••• ' + t('saved in the vault') : t('not saved')}">` +
    (saved ? `<button type="button" class="icon-btn" data-reveal="${name}" title="${t('Show')}">${icon('eye')}</button>` +
      `<button type="button" class="icon-btn" data-clear="${name}" title="${t('Delete saved password')}">${icon('trash')}</button>` : '') + `</div>`);
}

function wireSecrets(d, scope, id, state) {
  d.querySelectorAll('[data-reveal]').forEach(b => b.onclick = async () => {
    const r = await request({ t: 'reveal', scope, id, field: b.dataset.reveal });
    if (!r.ok) return toast(r.error || t('The vault is not unlocked'), 'error');
    const input = d.querySelector(`[name="${b.dataset.reveal}"]`);
    input.type = 'text';
    input.value = r.value || '';
  });
  d.querySelectorAll('[data-clear]').forEach(b => b.onclick = () => {
    state['clear_' + b.dataset.clear] = true;
    const input = d.querySelector(`[name="${b.dataset.clear}"]`);
    input.value = '';
    input.type = 'password';
    input.placeholder = t('will be deleted on save');
  });
}

function editHost(id, duplicate, group) {
  const src = id ? S.devices.find(x => x.id === id) : null;
  const d = src ? { ...src } : {
    id: null, name: '', host: '', group: group ?? (ui.query ? '' : ui.folder), kind: 'MikroTik', protocol: 'Auto', sshPort: 22, winboxPort: 8291, rdpPort: 3389, vncPort: 5900,
    telnetPort: 23, webPort: 443, baudRate: 9600, serialFormat: '8N1', flowControl: 'None',
    user: '', credentialId: null, hasPassword: false, keyFile: '', notes: '', jumpHostId: null,
  };
  if (duplicate) { d.id = null; d.name = t('{0} (copy)', src.title); d.hasPassword = false; }
  if (d.protocol === 'Auto' && isComPort(d.host)) d.protocol = 'Serial';
  const def = S.credentials.find(c => c.isDefault);
  const state = {};
  const serial = d.protocol === 'Serial';
  const platformOptions = network => (S.platforms ?? []).filter(p => p.network === network).map(p =>
    `<option value="${esc(p.id)}" ${p.id === d.platformId ? 'selected' : ''}>${esc(p.name)}</option>`).join('');
  const body =
    `<div class="net">${field(t('Address'), `<input class="in" name="host" value="${esc(serial ? '' : d.host)}" placeholder="${t('IP or name, host:port allowed')}">`)}</div>` +
    `<div class="com">${field(t('COM port'), `<div class="serial-grid">` +
      `<div><span>${t('Port')}</span><input class="in" name="comPort" list="com-list" value="${esc(serial ? d.host : '')}" placeholder="COM3"><datalist id="com-list"></datalist></div>` +
      `<div><span>${t('Baud rate')}</span><select class="in" name="baudRate">${options(BAUD_RATES, d.baudRate)}</select></div>` +
      `<div><span>${t('Format')}</span><select class="in" name="serialFormat">${options(SERIAL_FORMATS.includes(d.serialFormat) ? SERIAL_FORMATS : [d.serialFormat, ...SERIAL_FORMATS], d.serialFormat)}</select></div>` +
      `<div><span>${t('Flow control')}</span><select class="in" name="flowControl">${options(Object.keys(FLOW), d.flowControl, f => FLOW[f])}</select></div>` +
      `</div><div class="note" id="com-ports"></div>`)}</div>` +
    field(t('Name'), `<input class="in" name="name" value="${esc(d.name)}" placeholder="${t('how to show it in the list')}">`) +
    `<div class="cols">${field(t('Group'), `<input class="in" name="group" list="groups-list" value="${esc(d.group)}" placeholder="${t('no group')}">`)}` +
    field(t('Type'), `<select class="in" name="kind">${Object.entries(KIND).map(([k, v]) => `<option value="${k}" ${k === d.kind ? 'selected' : ''}>${v}</option>`).join('')}</select>`) + `</div>` +
    field(t('Device / OS icon'), `<select class="in" name="platformId"><option value="">${esc(d.platformName && !d.platformId ? t('Auto — {0}', d.platformName) : t('Auto'))}</option>
      <optgroup label="${esc(t('Network equipment'))}">${platformOptions(true)}</optgroup>
      <optgroup label="${esc(t('Operating systems'))}">${platformOptions(false)}</optgroup></select>`) +
    field(t('Double-click opens'), `<div class="seg" id="proto">${['Auto', ...Object.keys(PROTO)].map(p =>
      `<button type="button" data-p="${p}" class="${p === d.protocol ? 'on' : ''}">${p === 'Auto' ? t('Auto') : PROTO[p]}</button>`).join('')}</div>`) +
    `<div class="net">${field(t('Ports'), `<div class="ports">${port('SSH', 'sshPort', d.sshPort)}${port('WinBox', 'winboxPort', d.winboxPort)}` +
      `${port('RDP', 'rdpPort', d.rdpPort)}${port('VNC', 'vncPort', d.vncPort)}${port('Telnet', 'telnetPort', d.telnetPort)}` +
      `${port(t('Web'), 'webPort', d.webPort)}</div><div class="note">${t('Web: 80, 8080, 8000, 8008 are http, the rest are https.')}</div>`)}` +
    field(t('Connect via'), `<select class="in" name="jumpHostId"><option value="">${t('Directly')}</option>` +
      S.devices.filter(x => x.id !== d.id && !isComPort(x.host)).sort((a, b) => a.title.localeCompare(b.title)).map(x =>
        `<option value="${x.id}" ${x.id === d.jumpHostId ? 'selected' : ''}>${esc(x.title)}${x.group ? ' — ' + esc(x.group) : ''}</option>`).join('') +
      `</select><div class="note">${t('Jump host: SSH, SFTP, Telnet, WinBox, RDP, VNC and web go through an SSH tunnel to the selected host.')} ` +
      `${t('On MikroTik, forwarding is turned on with {0}.', '<span class="mono">/ip ssh set forwarding-enabled=local</span>')}</div>`) + `</div>` +
    `<div class="net"><h4>${t('Sign-in')}</h4>` +
    field(t('Account'), `<select class="in" name="credentialId"><option value="">${def ? t('Own credentials, otherwise “{0}”', esc(def.name)) : t('Own login and password')}</option>` +
      S.credentials.map(c => `<option value="${c.id}" ${c.id === d.credentialId ? 'selected' : ''}>${esc(c.name)}${c.user ? ' — ' + esc(c.user) : ''}</option>`).join('') + `</select>`) +
    `<div id="own">` +
    field(t('Login'), `<input class="in" name="user" value="${esc(d.user)}" placeholder="${esc(def?.user || '')}">`) +
    passwordField('password', d.hasPassword) +
    (d.keyFile ? field(t('Key file'), `<input class="in" name="keyFile" value="${esc(d.keyFile)}">`) : '') +
    `<div class="note">${t('With an empty password, Hostdeck asks for it when connecting (you can save it there). For shared logins, accounts in Keys & passwords are handier.')} ` +
    `${t('Over Telnet, the saved login and password are entered automatically when the device asks for them.')}</div></div></div>` +
    field(t('Notes'), `<textarea class="in" name="notes">${esc(d.notes)}</textarea>`);
  const foot = (d.id ? `<button class="btn danger" data-act="delete" title="${t('Delete host')}">${icon('trash')}</button>` : '') +
    `<span class="grow"></span><button class="btn" data-act="cancel">${t('Cancel')}</button><button class="btn" data-act="save">${t('Save')}</button>` +
    `<button class="btn primary" data-act="connect">${icon('play')}${t('Connect')}</button>`;
  const dr = openDrawer(d.id ? t('Host') : t('New host'), body, foot);

  let protocol = d.protocol;
  // A COM port host has no address, ports or login: its own block replaces them.
  const syncKind = () => {
    const com = protocol === 'Serial';
    dr.querySelectorAll('.net').forEach(x => x.classList.toggle('hidden', com));
    dr.querySelectorAll('.com').forEach(x => x.classList.toggle('hidden', !com));
  };
  dr.querySelectorAll('#proto button').forEach(b => b.onclick = () => {
    protocol = b.dataset.p;
    dr.querySelectorAll('#proto button').forEach(x => x.classList.toggle('on', x === b));
    const host = dr.querySelector('[name="host"]'), com = dr.querySelector('[name="comPort"]');
    if (protocol === 'Serial' && !com.value && isComPort(host.value)) com.value = host.value.toUpperCase();
    syncKind();
  });
  syncKind();
  request({ t: 'serialPorts' }).then(r => {
    const ports = r.ok ? r.value : [];
    dr.querySelector('#com-list').innerHTML = ports.map(p => `<option value="${esc(p.name)}">${esc(p.description)}</option>`).join('');
    dr.querySelector('#com-ports').textContent = ports.length
      ? t('Available now: {0}', ports.map(p => p.description ? `${p.name} (${p.description})` : p.name).join(', '))
      : t('No COM ports right now — connect a console cable.');
  });
  const credSel = dr.querySelector('[name="credentialId"]');
  const syncOwn = () => dr.querySelector('#own').classList.toggle('hidden', credSel.value !== '');
  credSel.onchange = syncOwn;
  syncOwn();
  wireSecrets(dr, 'host', d.id, state);

  const val = n => dr.querySelector(`[name="${n}"]`)?.value ?? '';
  async function save(connect) {
    const com = protocol === 'Serial';
    const address = (com ? val('comPort') : val('host')).trim();
    if (!address) { dr.querySelector(com ? '[name="comPort"]' : '[name="host"]').focus(); return toast(com ? t('Enter a COM port') : t('Enter the host address'), 'error'); }
    if (com && !isComPort(address)) { dr.querySelector('[name="comPort"]').focus(); return toast(t('A COM port is written like COM3'), 'error'); }
    const r = await request({
      t: 'saveHost', connect,
      host: {
        id: d.id, name: val('name').trim(), host: address, group: val('group').trim().replace(/\\/g, '/'), kind: val('kind'), protocol,
        sshPort: +val('sshPort') || 22, winboxPort: +val('winboxPort') || 8291, rdpPort: +val('rdpPort') || 3389, vncPort: +val('vncPort') || 5900,
        telnetPort: +val('telnetPort') || 23, webPort: +val('webPort') || 443, baudRate: +val('baudRate') || 9600, serialFormat: val('serialFormat'), flowControl: val('flowControl'),
        user: val('user').trim(), credentialId: credSel.value || null, keyFile: val('keyFile').trim(), notes: val('notes'),
        jumpHostId: val('jumpHostId') || null, platformId: val('platformId') || null,
      },
      password: val('password') || null, clearPassword: !!state.clear_password,
    });
    if (!r.ok) return toast(r.error, 'error');
    ui.sel = r.value;
    closeDrawer();
  }
  dr.querySelector('[data-act="save"]').onclick = () => save(false);
  dr.querySelector('[data-act="connect"]').onclick = () => save(true);
  dr.querySelector('[data-act="delete"]')?.addEventListener('click', () => deleteHost(src));
  dr.querySelectorAll('input.in, select.in').forEach(i => i.addEventListener('keydown', e => { if (e.key === 'Enter') save(false); }));
  setTimeout(() => dr.querySelector(d.id ? '[name="name"]' : '[name="host"]').focus(), 60);
}

async function deleteHost(d) {
  if (!await confirmDeleteHost(d)) return;
  post({ t: 'deleteHost', id: d.id });
  closeDrawer();
}

function editCred(id) {
  const src = id ? S.credentials.find(c => c.id === id) : null;
  const c = src ? { ...src } : { id: null, name: '', user: '', hasPassword: false, keyType: '', isDefault: !S.credentials.length, uses: 0 };
  const state = { key: null };
  const body =
    field(t('Name'), `<input class="in" name="name" value="${esc(c.name)}" placeholder="${t('e.g. “admin on routers”')}">`) +
    field(t('Login'), `<input class="in" name="user" value="${esc(c.user)}">`) +
    passwordField('password', c.hasPassword) +
    `<h4>${t('SSH key')}</h4><div class="field"><div class="note" id="key-status" style="margin:0 0 8px">${c.keyType ? t('Saved key: {0}.', esc(c.keyType)) : t('No key.')}</div>
      <div class="buttons"><button type="button" class="btn small" data-act="load-key">${icon('download')}${t('Load from file')}</button>
      <button type="button" class="btn small" data-act="paste-key">${t('Paste as text')}</button>
      ${c.keyType ? `<button type="button" class="btn small danger" data-act="drop-key">${t('Delete key')}</button>` : ''}</div>
      <textarea class="in key hidden" name="key" placeholder="-----BEGIN OPENSSH PRIVATE KEY-----" spellcheck="false"></textarea></div>` +
    passwordField('passphrase', false, t('Key passphrase')) +
    `<div class="setting" style="border:0;padding:4px 0"><div class="label">${t('Use by default')}<small>${t('For hosts without their own login and password.')}</small></div>${toggle('isDefault', c.isDefault)}</div>` +
    (c.uses ? `<div class="note">${t('Used by {0}.', p(c.uses, '{0} host|{0} hosts'))}</div>` : '');
  const foot = (c.id ? `<button class="btn danger" data-act="delete">${icon('trash')}</button>` : '') +
    `<span class="grow"></span><button class="btn" data-act="cancel">${t('Cancel')}</button><button class="btn primary" data-act="save">${t('Save')}</button>`;
  const dr = openDrawer(c.id ? t('Account') : t('New account'), body, foot);
  wireSecrets(dr, 'credential', c.id, state);
  const keyArea = dr.querySelector('[name="key"]');
  dr.querySelector('[data-act="paste-key"]').onclick = () => { keyArea.classList.remove('hidden'); keyArea.focus(); };
  dr.querySelector('[data-act="load-key"]').onclick = async () => {
    const r = await request({ t: 'loadKey' });
    if (!r.ok) { if (r.error) toast(r.error, 'error'); return; }
    keyArea.value = r.value.content;
    keyArea.classList.add('hidden');
    dr.querySelector('#key-status').textContent = t('The key from {0} will be saved.', r.value.name);
  };
  dr.querySelector('[data-act="drop-key"]')?.addEventListener('click', () => {
    state.clear_key = true;
    keyArea.value = '';
    dr.querySelector('#key-status').textContent = t('The key will be deleted on save.');
  });
  const val = n => dr.querySelector(`[name="${n}"]`)?.value ?? '';
  dr.querySelector('[data-act="save"]').onclick = async () => {
    if (!val('name').trim() && !val('user').trim()) return toast(t('Enter a name or login'), 'error');
    const r = await request({
      t: 'saveCredential',
      cred: { id: c.id, name: val('name').trim() || val('user').trim(), user: val('user').trim(), isDefault: dr.querySelector('[data-set="isDefault"]').checked },
      password: val('password') || null, clearPassword: !!state.clear_password,
      privateKey: val('key').trim() || null, clearKey: !!state.clear_key, passphrase: val('passphrase') || null,
    });
    if (!r.ok) return toast(r.error, 'error');
    closeDrawer();
  };
  dr.querySelector('[data-act="delete"]')?.addEventListener('click', async () => {
    const text = c.uses ? t('It is used by {0} — they will switch to the default account.', p(c.uses, '{0} host|{0} hosts')) : t('The password and key will be deleted from the vault.');
    if (!await confirmBox(t('Delete “{0}”?', c.name), text, t('Delete'))) return;
    post({ t: 'deleteCredential', id: c.id });
    closeDrawer();
  });
  setTimeout(() => dr.querySelector('[name="name"]').focus(), 60);
}

function hostMenu(d, x, y) {
  menu(x, y, hostMenuItems(d, { edit: () => editHost(d.id), duplicate: () => editHost(d.id, true), remove: () => deleteHost(d) }));
}

function folderMenu(folder, x, y) {
  menu(x, y, folderMenuItems(folder, {
    extra: [{ text: t('New host in group…'), icon: 'plus', run: () => editHost(null, false, folder) }],
    hasHosts: folderHasHosts(S.devices, folder),
  }));
}

// ── actions ──
function quickConnect(protocol) {
  const target = ui.query.trim();
  if (target) post({ t: 'quick', text: target, protocol });
}

const settingsTimers = {};
function saveSetting(input) {
  const key = input.dataset.set;
  if (key === 'hello') { post({ t: 'vault', action: input.checked ? 'helloOn' : 'helloOff' }); return; }
  if (key === 'isDefault' || key === 'snippetRun') return; // parts of the credential and snippet editors
  if (key === 'language') input.blur(); // the page redraws only without focus inside: then it offers the restart
  const value = input.type === 'checkbox' ? input.checked
    : input.type === 'number' || input.type === 'range' || key === 'autoLockMinutes' ? +input.value : input.value;
  if (input.closest('#hl-section')) updateHighlightPreview();
  if (input.closest('#bg-section')) updateBackgroundPreview();
  // One timer per setting, so a quick toggle does not cancel a text edit that is still waiting.
  clearTimeout(settingsTimers[key]);
  settingsTimers[key] = setTimeout(() => post({ t: 'saveSettings', key, value }), input.type === 'checkbox' || input.tagName === 'SELECT' ? 0 : 500);
}

document.addEventListener('click', e => {
  const el = e.target;
  const vaultAction = el.closest('[data-vault]');
  if (vaultAction) { post({ t: 'vault', action: vaultAction.dataset.vault }); return; }
  const imp = el.closest('[data-import]');
  if (imp) { post({ t: 'import', what: imp.dataset.import }); return; }
  if (el.closest('#scrim')) { closeDrawer(); return; }
  const crumb = el.closest('[data-path]');
  if (crumb) { ui.folder = crumb.dataset.path; renderHosts(); return; }
  const folder = el.closest('[data-folder]');
  if (folder) { ui.folder = folder.dataset.folder; ui.query = ''; $('#q').value = ''; renderHosts(); $('.page:not(.hidden)').scrollTop = 0; return; }
  const q = el.closest('[data-quick]');
  if (q) { quickConnect(q.dataset.quick); return; }
  const known = el.closest('[data-known]');
  if (known) { post({ t: 'deleteKnownHost', key: known.dataset.known }); return; }
  const view = el.closest('[data-view]');
  if (view) { ui.view = view.dataset.view; try { localStorage.setItem('view', ui.view); } catch { } renderHosts(); return; }
  const empty = el.closest('[data-empty]');
  if (empty) { if (empty.dataset.empty === 'new') editHost(null); else importMenu(empty); return; }
  if (el.closest('#new-host')) { editHost(null); return; }
  if (el.closest('#new-folder')) { newFolder(ui.query ? '' : ui.folder); return; }
  if (el.closest('#new-cred') || el.closest('[data-act="new-cred"]')) { editCred(null); return; }
  if (el.closest('#new-snippet') || el.closest('[data-act="new-snippet"]')) { editSnippet(null); return; }
  const snipEl = el.closest('[data-snippet]');
  if (snipEl) { editSnippet(snipEl.dataset.snippet); return; }
  if (el.closest('#import-btn')) { importMenu(el.closest('#import-btn')); return; }
  if (el.closest('[data-act="browse-winbox"]')) { request({ t: 'browseWinBox' }).then(r => { if (r.ok && r.value) post({ t: 'saveSettings', key: 'winboxPath', value: r.value }); }); return; }
  if (el.closest('[data-act="pick-bg"]')) {
    document.activeElement?.blur(); // lets the next state re-render the whole settings page
    request({ t: 'pickBackground' }).then(r => { if (!r.ok && r.error) toast(r.error, 'error'); });
    return;
  }
  if (el.closest('[data-act="clear-bg"]')) {
    document.activeElement?.blur();
    post({ t: 'saveSettings', key: 'backgroundClear', value: true });
    return;
  }
  if (el.closest('[data-act="hl-reset"]')) {
    document.activeElement?.blur(); // lets the next state re-render the whole settings page
    post({ t: 'saveSettings', key: 'highlightReset', value: true });
    return;
  }
  if (el.closest('[data-act="update-check"]')) { post({ t: 'cmd', c: 'updateCheck' }); return; }
  if (el.closest('[data-act="update-install"]')) { post({ t: 'cmd', c: 'updateInstall' }); return; }
  if (el.closest('[data-act="restart"]')) { e.preventDefault(); post({ t: 'cmd', c: 'restart' }); return; }
  if (el.closest('[data-act="open-project"]')) { post({ t: 'openUrl', url: S.projectUrl }); return; }
  if (el.closest('[data-act="open-releases"]')) { e.preventDefault(); post({ t: 'openUrl', url: (S.update || {}).page }); return; }
  if (el.closest('[data-act="report-problem"]')) { post({ t: 'cmd', c: 'report' }); return; }
  if (el.closest('[data-act="open-error-log"]')) { post({ t: 'cmd', c: 'errorLog' }); return; }
  if (el.closest('[data-act="browse-logs"]')) { request({ t: 'browseLogFolder' }).then(r => { if (r.ok && r.value) post({ t: 'saveSettings', key: 'logFolder', value: r.value }); }); return; }
  if (el.closest('[data-act="open-logs"]')) { post({ t: 'openLogFolder' }); return; }
  if (el.closest('[data-act="browse-sync"]')) { request({ t: 'browseSync' }).then(r => { if (r.ok && r.value) post({ t: 'saveSettings', key: 'syncFolder', value: r.value }); }); return; }
  if (el.closest('[data-act="sync-now"]')) { post({ t: 'syncNow' }); return; }
  if (el.closest('[data-act="sync-join"]')) { post({ t: 'syncJoinVault' }); return; }
  if (el.closest('[data-act="browse-moba"]')) { request({ t: 'browseMoba' }).then(r => { if (r.ok && r.value) post({ t: 'saveSettings', key: 'mobaPath', value: r.value }); }); return; }
  if (el.closest('[data-act="find-winbox"]')) { request({ t: 'findWinBox' }).then(r => r.ok ? post({ t: 'saveSettings', key: 'winboxPath', value: r.value }) : toast(t('WinBox not found'), 'error')); return; }

  const hostEl = el.closest('[data-host]');
  if (hostEl) {
    const act = el.closest('[data-act]')?.dataset.act;
    if (act === 'connect') connect(hostEl.dataset.host);
    else if (act === 'edit') editHost(hostEl.dataset.host);
    else { ui.sel = hostEl.dataset.host; markSelection(); }
    return;
  }
  const credEl = el.closest('[data-cred]');
  if (credEl) {
    const act = el.closest('[data-act]')?.dataset.act;
    if (act === 'copy') post({ t: 'copySecret', id: credEl.dataset.cred });
    else editCred(credEl.dataset.cred);
  }
});

function importMenu(anchor) {
  const r = anchor.getBoundingClientRect();
  menu(r.left, r.bottom + 6, [
    { text: t('WinBox address book'), icon: 'download', run: () => post({ t: 'import', what: 'winbox' }) },
    { text: t('MobaXterm sessions'), icon: 'download', run: () => post({ t: 'import', what: 'moba' }) },
    { text: t('PuTTY sessions'), icon: 'download', run: () => post({ t: 'import', what: 'putty' }) },
    { text: 'Remote Desktop Manager', icon: 'download', run: () => post({ t: 'import', what: 'rdm' }) },
    { text: t('CSV table'), icon: 'download', run: () => post({ t: 'import', what: 'csv' }) },
    '-',
    { text: t('Capture open WinBox windows'), icon: 'window', run: () => post({ t: 'import', what: 'capture' }) },
    { text: t('Address matches…'), icon: 'copy', run: () => post({ t: 'import', what: 'duplicates' }) },
  ]);
}

document.addEventListener('dblclick', e => {
  const hostEl = e.target.closest('[data-host]');
  if (hostEl && !e.target.closest('[data-act]')) connect(hostEl.dataset.host);
});

// ── drag & drop: host and folder cards onto a folder card, or onto the path above to move them up ──
let dragged = null, dropEl = null, openTimer = 0;

/** The folder card or path link under the pointer and the folder it stands for. */
function dropTarget(target) {
  const card = target.closest('[data-folder]');
  if (card) return { el: card, folder: card.dataset.folder };
  const crumb = target.closest('#crumbs a[data-path]');
  return crumb ? { el: crumb, folder: crumb.dataset.path } : null;
}

function clearDrop() {
  clearTimeout(openTimer);
  dropEl?.classList.remove('drop');
  dropEl = null;
}

document.addEventListener('dragstart', e => {
  const hostEl = e.target.closest?.('[data-host]'), folderEl = e.target.closest?.('[data-folder]');
  const d = hostEl && S.devices.find(x => x.id === hostEl.dataset.host);
  dragged = d ? { host: d.id, group: d.group || '' } : folderEl ? { path: folderEl.dataset.folder } : null;
  if (!dragged) return;
  e.dataTransfer.effectAllowed = 'move';
  e.dataTransfer.setData('text/plain', d ? d.title : dragged.path);
  (hostEl || folderEl).classList.add('dragging');
});
document.addEventListener('dragover', e => {
  if (!dragged) return;
  const t = dropTarget(e.target);
  if (!t || moveTarget(dragged, t.folder) == null) { clearDrop(); return; }
  e.preventDefault();
  e.dataTransfer.dropEffect = 'move';
  if (t.el === dropEl) return;
  clearDrop();
  dropEl = t.el;
  dropEl.classList.add('drop');
  // Holding over a folder card opens it, so the item can go deeper.
  if (t.el.dataset.folder != null) openTimer = setTimeout(() => { ui.folder = t.folder; dropEl = null; renderHosts(); }, 800);
});
document.addEventListener('drop', e => {
  if (!dragged) return;
  e.preventDefault();
  const item = dragged, t = dropTarget(e.target);
  dragged = null;
  clearDrop();
  if (t && moveInto(item, t.folder) && item.host) ui.sel = item.host;
});
document.addEventListener('dragend', () => {
  dragged = null;
  clearDrop();
  document.querySelectorAll('.dragging').forEach(x => x.classList.remove('dragging'));
}, true);

document.addEventListener('contextmenu', e => {
  if (e.target.closest('input, textarea')) return;
  e.preventDefault();
  const hostEl = e.target.closest('[data-host]');
  if (hostEl) {
    ui.sel = hostEl.dataset.host;
    markSelection();
    hostMenu(S.devices.find(d => d.id === hostEl.dataset.host), e.clientX, e.clientY);
    return;
  }
  const folder = e.target.closest('[data-folder]');
  if (folder) folderMenu(folder.dataset.folder, e.clientX, e.clientY);
});

document.addEventListener('change', e => { if (e.target.dataset.set) saveSetting(e.target); });
document.addEventListener('input', e => { if (e.target.dataset.set && e.target.type !== 'checkbox' && e.target.tagName !== 'SELECT') saveSetting(e.target); });

$('#q').addEventListener('input', e => { ui.query = e.target.value; ui.sel = null; renderHosts(); });
$('#q').addEventListener('keydown', e => {
  const list = ui.results;
  if (e.key === 'ArrowDown' || e.key === 'ArrowUp') {
    e.preventDefault();
    if (!list.length) return;
    const i = list.findIndex(d => d.id === ui.sel);
    const next = e.key === 'ArrowDown' ? Math.min(i + 1, list.length - 1) : Math.max(i - 1, 0);
    ui.sel = list[next].id;
    markSelection();
  } else if (e.key === 'Enter') {
    e.preventDefault();
    const target = ui.query.trim();
    if (e.shiftKey) { if (target) quickConnect('WinBox'); return; }
    if (ui.sel) connect(ui.sel);
    else if (isUrl(target)) quickConnect('Web');
    else if (target.includes('@') || (!list.length && looksLikeTarget(target))) quickConnect('Ssh');
    else if (list.length) connect(list[0].id);
  } else if (e.key === 'Escape') {
    e.target.value = '';
    ui.query = '';
    renderHosts();
  }
});

document.addEventListener('keydown', e => {
  if (e.key === 'Escape' && $('#drawer').classList.contains('open') && !document.querySelector('.modal')) closeDrawer();
  if (e.ctrlKey && !e.shiftKey && (e.key === 'f' || e.key === 'F' || e.key === 'l' || e.key === 'L')) { e.preventDefault(); go('hosts'); $('#q').focus(); $('#q').select(); }
  if (e.ctrlKey && !e.shiftKey && (e.key === 'n' || e.key === 'N')) { e.preventDefault(); go('hosts'); editHost(null); }
});

post({ t: 'ready' });
