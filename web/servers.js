'use strict';

// TFTP and HTTP servers of this computer. ServersView (C#) runs them and reports state, files and transfers; this
// page shows them and the commands to type on a device. Shared helpers (icons, toasts, shortcuts) are in common.js.
const st = { state: null, files: [], filesError: null, transfers: new Map(), fw: null, ip: null, file: null };

host?.addEventListener('message', ev => {
  const m = ev.data;
  switch (m.t) {
    case 'state': st.state = m; renderState(); renderCommands(); renderFirewall(); break;
    case 'files': st.files = m.list; st.filesError = m.error; renderFiles(); renderCommands(); break;
    case 'transfers': st.transfers = new Map(m.list.map(x => [x.id, x])); renderTransfers(); break;
    case 'transfer': st.transfers.set(m.item.id, m.item); renderTransfers(); break;
    case 'firewall': st.fw = m; renderFirewall(); break;
    case 'toast': toast(m.text, m.kind); break;
    case 'focus': break;
  }
});

function size(n) {
  if (n == null || n < 0) return '';
  if (n < 1024) return t('{0} B', n);
  const units = [t('KB'), t('MB'), t('GB'), t('TB')];
  let v = n / 1024, i = 0;
  while (v >= 1024 && i < units.length - 1) { v /= 1024; i++; }
  return `${v < 10 ? v.toFixed(1) : Math.round(v)} ${units[i]}`;
}

/** A file name as it goes into a URL: every path part escaped, the slashes kept. */
const urlPath = name => name.split('/').map(encodeURIComponent).join('/');

// ── servers ──
function renderState() {
  const s = st.state;
  $('#folder').textContent = s.folder;
  $('#folder').title = s.folder;
  $('#uploads').checked = s.uploads;
  for (const what of ['tftp', 'http']) {
    const x = s[what];
    $(`#srv-${what}`).classList.toggle('on', x.on);
    $(`[data-what="${what}"]`).checked = x.on;
    const port = $(`[data-port="${what}"]`);
    if (document.activeElement !== port) port.value = x.port;
    const state = $(`[data-state="${what}"]`);
    state.className = 'pst' + (x.on ? ' on' : x.error ? ' bad' : '');
    state.textContent = x.on ? t('running') : x.error ? t('not started') : t('off');
    const err = $(`[data-error="${what}"]`);
    err.textContent = x.error || '';
    err.classList.toggle('hidden', !x.error);
  }
  // The address devices should use: the one picked, else the one with the default gateway.
  if (!s.addresses.some(a => a.ip === st.ip)) st.ip = s.addresses[0]?.ip || null;
  $('#addrs').innerHTML = s.addresses.length
    ? `<span>${esc(t('This computer\'s address:'))}</span>` + s.addresses.map(a =>
        `<button class="addr${a.ip === st.ip ? ' on' : ''}" data-ip="${esc(a.ip)}" title="${esc(a.name)}">${esc(a.ip)}</button>`).join('')
    : `<span>${esc(t('This computer has no IPv4 addresses.'))}</span>`;
}

// ── firewall ──
function renderFirewall() {
  const f = st.fw, s = st.state;
  const box = $('#fw');
  if (!f || !s) { box.classList.add('hidden'); return; }
  // What the servers that are on (or, with both off, both) need to get through.
  const wanted = s.tftp.on || s.http.on ? { udp: s.tftp.on, tcp: s.http.on } : { udp: true, tcp: true };
  let text = '', cls = '', fix = false;
  if (f.error) text = t('Could not check Windows Firewall: {0}', f.error);
  else if (f.thirdParty) {
    cls = 'warn';
    text = t('Incoming connections on this computer are filtered by {0}, not by Windows Firewall, and Hostdeck cannot see its rules. For devices to get through, {0} has to allow Hostdeck (UDP {1}, TCP {2}); usually its administrators do that in a policy.',
      f.thirdParty, s.tftp.port, s.http.port);
  }
  else if (!f.guarded) text = '';
  else if (f.policy) { cls = 'bad'; text = t('Group policy blocks incoming connections to this computer: devices will not reach the servers. Domain administrators decide this.'); }
  else if (f.blocked) { cls = 'bad'; fix = true; text = t('Windows Firewall blocks incoming connections to Hostdeck (this happens after “Cancel” in Windows\' access prompt). Devices will not reach the servers.'); }
  else if (wanted.udp && !f.udp || wanted.tcp && !f.tcp) { cls = 'warn'; fix = true; text = t('Windows Firewall will not let devices reach the servers: there is no rule for Hostdeck. Administrator rights are needed. If Windows asks about access itself, choose “Allow”, not “Cancel”.'); }
  box.className = 'fw' + (cls ? ' ' + cls : '') + (text ? '' : ' hidden');
  $('#fw-text').textContent = text;
  $('#fw-fix').classList.toggle('hidden', !fix);
}

// ── files ──
function renderFiles() {
  const list = st.files.filter(f => !f.dir);
  if (st.file && !list.some(f => f.name === st.file)) st.file = null;
  if (!st.file && list.length === 1) st.file = list[0].name;
  const box = $('#files');
  if (st.filesError) { box.innerHTML = `<div class="empty">${esc(st.filesError)}</div>`; return; }
  if (!st.files.length) {
    box.innerHTML = `<div class="empty">${esc(t('The folder is empty. Put firmware or a config here: “Open folder” at the top.'))}</div>`;
    return;
  }
  box.innerHTML = st.files.map(f => f.dir
    ? `<div class="frow dir"><div class="nm">${icon('folder')}<span>${esc(f.name)}/</span></div><span></span><span class="c">${esc(f.mtime)}</span></div>`
    : `<div class="frow${f.name === st.file ? ' sel' : ''}" data-file="${esc(f.name)}" title="${esc(t('Use in the commands'))}">` +
      `<div class="nm">${icon('file')}<span>${esc(f.name)}</span></div><span class="c r">${esc(size(f.size))}</span><span class="c">${esc(f.mtime)}</span>` +
      `<div class="acts"><button class="icon-btn" data-copy-url="tftp" title="${esc(t('Copy the TFTP address'))}">${icon('copy')}</button>` +
      `<button class="icon-btn" data-copy-url="http" title="${esc(t('Copy the HTTP address'))}">${icon('link')}</button>` +
      `<button class="icon-btn" data-reveal title="${esc(t('Show in Explorer'))}">${icon('folderOpen')}</button></div></div>`).join('');
}

// ── commands for the device ──
function hosts() {
  const s = st.state, ip = st.ip || t('<address>');
  return {
    tftp: s.tftp.port === 69 ? ip : `${ip}:${s.tftp.port}`,
    http: `http://${ip}${s.http.port === 80 ? '' : ':' + s.http.port}`,
  };
}

function renderCommands() {
  const s = st.state;
  if (!s) return;
  const h = hosts();
  const f = st.file || t('file.bin');
  const u = st.file ? urlPath(st.file) : f;
  const groups = [
    ['Cisco IOS', 'tftp', [
      [t('Download the file to the device'), `copy tftp://${h.tftp}/${u} flash:`],
      [t('Save the config to this computer (asks for a name)'), `copy running-config tftp://${h.tftp}/`],
    ]],
    ['MikroTik', 'http', [
      [t('Download the file to the router'), `/tool fetch url="${h.http}/${u}"`],
    ]],
    ['Linux, Windows', 'http', [
      [t('Download'), `curl -O ${h.http}/${u}`],
      [t('Put a file into the folder'), `curl -T ${t('file')} ${h.http}/`],
    ]],
    [t('File addresses'), null, [
      ['TFTP', `tftp://${h.tftp}/${u}`],
      ['HTTP', `${h.http}/${u}`],
    ]],
  ];
  $('#cmds').innerHTML = groups.map(([title, server, items]) =>
    `<div class="cmd-group">${esc(title)}${server && !s[server].on ? ' · ' + esc(t('{0} server is off', server.toUpperCase())) : ''}</div>` +
    items.map(([label, cmd]) => `<div class="cmd${server && !s[server].on ? ' off' : ''}"><div><small>${esc(label)}</small><code>${esc(cmd)}</code></div>` +
      `<button class="icon-btn" data-copy="${esc(cmd)}" title="${esc(t('Copy'))}">${icon('copy')}</button></div>`).join('')).join('') +
    `<div class="cmd-note">${esc(st.file ? t('Commands for “{0}”. Click another file for its commands.', st.file) : t('Click a file on the left to use its name.'))}</div>`;
}

// ── transfers ──
function renderTransfers() {
  const list = [...st.transfers.values()].sort((a, b) => b.id - a.id);
  $('#clear').classList.toggle('hidden', !list.some(x => x.done));
  if (!list.length) {
    $('#transfers').innerHTML = `<div class="empty">${esc(t('Nothing yet. Files devices take or send will show up here.'))}</div>`;
    return;
  }
  $('#transfers').innerHTML = list.map(x => {
    const cls = x.error ? 'error' : x.done ? 'ok' : '';
    const pct = x.size ? Math.min(100, x.bytes / x.size * 100) : x.done ? 100 : 0;
    const amount = x.size != null ? `${size(x.bytes)} ${t('of')} ${size(x.size)}` : size(x.bytes);
    const info = x.error || [amount, x.speed ? t('{0}/s', size(x.speed)) : '', x.done ? t('done') : ''].filter(Boolean).join(' · ');
    const dirn = x.upload ? t('the device sends a file') : t('the device takes a file');
    return `<div class="trow ${cls}"><span class="t">${esc(x.time)}</span><span class="dirn" title="${esc(dirn)}">${icon(x.upload ? 'download' : 'upload')}</span>` +
      `<span class="proto">${esc(x.protocol)}</span><span class="ip">${esc(x.client)}</span><span class="nm" title="${esc(x.path)}">${esc(x.path)}</span>` +
      `<div class="pbar"><i style="width:${pct}%"></i></div><span class="info" title="${esc(info)}">${esc(info)}</span></div>`;
  }).join('');
}

// ── events ──
document.addEventListener('change', e => {
  const sw = e.target.closest('[data-what]');
  if (sw) post({ t: 'toggle', what: sw.dataset.what, on: sw.checked });
  if (e.target.id === 'uploads') post({ t: 'uploads', on: e.target.checked });
});

for (const input of document.querySelectorAll('[data-port]')) {
  const apply = () => {
    const what = input.dataset.port;
    if (input.value.trim() !== String(st.state?.[what].port)) post({ t: 'port', what, port: input.value.trim() });
  };
  input.addEventListener('keydown', e => {
    if (e.key === 'Enter') input.blur();
    if (e.key === 'Escape') { input.value = st.state?.[input.dataset.port].port ?? ''; input.blur(); }
  });
  input.addEventListener('blur', apply);
}

document.addEventListener('click', e => {
  const addr = e.target.closest('[data-ip]');
  if (addr) { st.ip = addr.dataset.ip; renderState(); renderCommands(); return; }
  const copy = e.target.closest('[data-copy]');
  if (copy) { post({ t: 'copy', text: copy.dataset.copy }); toast(t('Copied')); return; }
  const row = e.target.closest('[data-file]');
  if (!row) return;
  const name = row.dataset.file;
  if (e.target.closest('[data-reveal]')) { post({ t: 'reveal', name }); return; }
  const url = e.target.closest('[data-copy-url]');
  if (url) {
    const h = hosts();
    post({ t: 'copy', text: url.dataset.copyUrl === 'tftp' ? `tftp://${h.tftp}/${urlPath(name)}` : `${h.http}/${urlPath(name)}` });
    toast(t('Copied'));
    return;
  }
  st.file = name;
  renderFiles();
  renderCommands();
});

$('#open-folder').onclick = () => post({ t: 'openFolder' });
$('#choose').onclick = () => post({ t: 'chooseFolder' });
$('#fw-fix').onclick = () => post({ t: 'firewallFix' });
$('#fw-check').onclick = () => post({ t: 'firewallCheck' });
$('#clear').onclick = () => post({ t: 'clear' });

renderTransfers();
post({ t: 'loaded' });
