'use strict';

// Ping, traceroute and port check of one host. DiagView (C#) sends the probes and keeps the counts; this page
// draws them. Shared helpers (icons, toasts, app shortcuts) are in common.js.
const SHOWN = 120; // samples on the chart: two minutes at one a second
const st = { mode: 'ping', samples: [], stats: null, running: { ping: true, trace: true }, trace: null, ports: [], host: null };

host?.addEventListener('message', ev => {
  const m = ev.data;
  switch (m.t) {
    case 'host': st.host = m; renderHost(); break;
    case 'history': st.samples = m.samples; st.stats = m.stats; renderPing(); break;
    case 'ping':
      st.samples.push(m.sample);
      if (st.samples.length > 300) st.samples.shift();
      st.stats = m.stats;
      renderPing();
      break;
    case 'running': st.running = { ping: m.ping, trace: m.trace }; renderBar(); break;
    case 'trace': st.trace = m; renderTrace(); break;
    case 'ports': st.ports = m.list; renderPorts(); break;
    case 'toast': toast(m.text, m.kind); break;
    case 'focus': if (!document.activeElement || document.activeElement === document.body) $('#modes .on')?.focus(); break;
  }
});

/** Milliseconds as ping prints them: "<1 ms" for a reply faster than the timer's step. */
const ms = v => v == null ? '—' : v === 0 ? t('<1 ms') : t('{0} ms', v);
const lossClass = l => l === 0 ? 'loss-ok' : l < 100 ? 'loss-some' : 'loss-all';

function renderHost() {
  const h = st.host;
  document.title = h.title;
  $('#title').textContent = h.title;
  // Title, then the address as typed and as resolved — each only when it adds something.
  $('#address').textContent = [h.host !== h.title ? h.host : '', h.address !== h.host ? h.address : ''].filter(Boolean).join(' · ');
  const text = h.error || (h.jump ? t('Checks go from this computer directly, not through the jump host "{0}": ping cannot travel through an SSH tunnel.', h.jump) : '');
  const note = $('#note');
  note.textContent = text;
  note.classList.toggle('hidden', !text);
  note.classList.toggle('error', !!h.error);
}

function renderBar() {
  document.querySelectorAll('#modes button').forEach(b => b.classList.toggle('on', b.dataset.mode === st.mode));
  for (const mode of ['ping', 'trace', 'ports']) $(`#pane-${mode}`).classList.toggle('hidden', mode !== st.mode);
  const ports = st.mode === 'ports';
  const running = st.running[st.mode];
  const toggle = $('#toggle');
  toggle.innerHTML = running ? `${icon('pause')}${esc(t('Pause'))}` : `${icon('play')}${esc(t('Resume'))}`;
  toggle.classList.toggle('hidden', ports);
  $('#reset').classList.toggle('hidden', ports);
  $('#paused').classList.toggle('hidden', ports || running);
}

// ── ping ──
function renderPing() {
  const s = st.stats || {};
  const last = st.samples[st.samples.length - 1];
  const tiles = [
    [t('Loss'), s.sent ? `${s.loss}%` : '—', !s.sent ? '' : s.loss === 0 ? 'ok' : s.loss < 100 ? 'warn' : 'bad', s.sent ? t('{0} of {1}', s.sent - s.received, s.sent) : ''],
    [t('Last'), !last ? '—' : last.ms == null ? t('no response') : ms(last.ms), last && last.ms == null ? 'bad' : ''],
    [t('Min'), ms(s.min)],
    [t('Avg'), ms(s.avg)],
    [t('Max'), ms(s.max)],
    [t('Jitter'), ms(s.jitter)],
    ['TTL', last?.ttl ?? '—'],
  ];
  $('#stats').innerHTML = tiles.map(([label, value, cls, sub]) =>
    `<div class="stat"><small>${esc(label)}${sub ? ' · ' + esc(sub) : ''}</small><b class="${cls || ''}">${esc(value)}</b></div>`).join('');
  renderChart();
  $('#log').innerHTML = st.samples.slice(-100).reverse().map(x => x.ms == null
    ? `<div class="lost"><span class="t">${esc(x.time)}</span>${esc(x.problem || t('no response'))}</div>`
    : `<div><span class="t">${esc(x.time)}</span>${esc(t('reply from {0}: {1}, TTL={2}', x.from, ms(x.ms), x.ttl ?? '—'))}</div>`).join('');
}

/** A round upper bound for the chart: 5, 10, 20, 50, 100… ms. */
function niceMax(v) {
  for (let base = 1; ; base *= 10) for (const k of [5, 10, 20]) if (base * k >= v) return base * k;
}

function renderChart() {
  const shown = st.samples.slice(-SHOWN);
  const top = niceMax(Math.max(1, ...shown.map(x => x.ms ?? 0)) * 1.1);
  const avg = st.stats?.avg || 0;
  const bars = shown.map((x, i) => {
    const left = SHOWN - shown.length + i + 0.1;
    if (x.ms == null) return `<rect class="lost" x="${left}" y="0" width=".8" height="100"><title>${esc(x.time)} — ${esc(x.problem || t('no response'))}</title></rect>`;
    const h = Math.max(1.5, x.ms / top * 100);
    // A reply far slower than usual stands out in yellow.
    const cls = x.ms > Math.max(avg * 3, avg + 20) ? 'slow' : 'ok';
    return `<rect class="${cls}" x="${left}" y="${100 - h}" width=".8" height="${h}"><title>${esc(x.time)} — ${esc(ms(x.ms))}</title></rect>`;
  }).join('');
  $('#chart').innerHTML =
    `<span class="y" style="top:8px">${esc(ms(top))}</span>` +
    `<span class="y" style="top:calc(8px + (100% - 26px) / 2)">${esc(ms(top / 2))}</span>` +
    `<span class="x" style="left:44px">${esc(t('−{0} s', SHOWN))}</span><span class="x" style="right:8px">${esc(t('now'))}</span>` +
    `<svg viewBox="0 0 ${SHOWN} 100" preserveAspectRatio="none">` +
    [0, 50, 100].map(y => `<line class="grid" x1="0" y1="${y}" x2="${SHOWN}" y2="${y}"/>`).join('') + bars + '</svg>';
}

// ── traceroute ──
function renderTrace() {
  const tr = st.trace;
  if (!tr) return;
  const head = `<div class="row head"><span>#</span><span>${esc(t('Host'))}</span>` +
    [t('Loss'), t('Sent'), t('Last'), t('Avg'), t('Best'), t('Worst')].map(h => `<span class="r">${esc(h)}</span>`).join('') + '</div>';
  const rows = tr.hops.map(h => h.address
    ? `<div class="row"><span>${h.ttl}</span><div class="node">${h.name ? `<span>${esc(h.name)}</span>` : ''}<span class="mono">${esc(h.address)}</span>` +
      `${h.note ? `<span class="note">${esc(h.note)}</span>` : ''}</div><span class="r ${lossClass(h.loss)}">${h.loss}%</span><span class="r">${h.sent}</span>` +
      [h.last, h.avg, h.best, h.worst].map(v => `<span class="r">${esc(ms(v))}</span>`).join('') + '</div>'
    : `<div class="row silent"><span>${h.ttl}</span><span>${esc(t('no response'))}</span><span class="r">${h.sent ? '100%' : ''}</span><span class="r">${h.sent}</span></div>`).join('');
  $('#hops').innerHTML = tr.hops.length ? head + rows : `<div class="empty">${esc(tr.error || (tr.running ? t('Traceroute is starting…') : t('Traceroute is paused.')))}</div>`;
  $('#trace-hint').textContent = tr.error || !tr.hops.length ? '' : tr.reached
    ? t('Every second each hop gets one request. Loss that starts at a hop and continues to the end is a problem at that hop. Loss at an intermediate hop only usually means the router simply does not answer ICMP.')
    : t('The host itself has not answered yet: nothing answers after the last hop in the table. The host or a filter on the way may not answer ICMP.');
}

// ── ports ──
// "open" has its own entry: "opened" is a file opened after download (sftp.js), "открыт" in Russian.
const PORT_STATE = { open: 'open', closed: 'closed', filtered: 'no response', checking: 'checking…', error: 'error' };

function renderPorts() {
  const head = `<div class="row head"><span class="r">${esc(t('Port'))}</span><span>${esc(t('Service'))}</span><span>${esc(t('Status'))}</span><span class="r">${esc(t('Time'))}</span><span></span></div>`;
  $('#ports').innerHTML = head + st.ports.map(p =>
    `<div class="row"><span class="r mono">${p.port}</span><span>${esc(p.name)}</span>` +
    `<span><span class="pst ${esc(p.state)}">${p.state === 'checking' ? '<span class="spin"></span>' : ''}${esc(t(PORT_STATE[p.state] || p.state))}</span></span>` +
    `<span class="r">${p.ms == null ? '' : esc(ms(p.ms))}</span><span class="mono">${esc(p.error || '')}</span></div>`).join('');
}

function addPort() {
  const v = Number($('#port').value.trim());
  if (!Number.isInteger(v) || v < 1 || v > 65535) { toast(t('A port is a number from 1 to 65535.'), 'error'); return; }
  $('#port').value = '';
  post({ t: 'addPort', port: String(v) });
}

// ── copy as text (for a chat or a ticket) ──
function copyText() {
  const h = st.host || {};
  const head = `${h.title} (${h.address || h.host})`;
  if (st.mode === 'ping') {
    const s = st.stats || {};
    return [head,
      t('Ping: {0} sent, {1} received, {2}% loss', s.sent ?? 0, s.received ?? 0, s.loss ?? 0),
      t('Min / avg / max: {0} / {1} / {2}, jitter {3}', ms(s.min), ms(s.avg), ms(s.max), ms(s.jitter))].join('\n');
  }
  if (st.mode === 'trace') {
    const rows = (st.trace?.hops || []).map(x => [
      String(x.ttl).padStart(2),
      (x.address ? (x.name ? `${x.name} (${x.address})` : x.address) : '???').padEnd(42),
      `${x.loss}%`.padStart(6), String(x.sent).padStart(5), ms(x.avg).padStart(9), ms(x.best).padStart(9), ms(x.worst).padStart(9),
    ].join(' '));
    return [head, t('Traceroute: hop, host, loss, sent, average, best, worst'), ...rows].join('\n');
  }
  return [head, ...st.ports.map(p => `${String(p.port).padStart(5)}  ${(p.name || '').padEnd(7)} ${t(PORT_STATE[p.state] || p.state)}${p.ms != null ? ' ' + ms(p.ms) : ''}`)].join('\n');
}

$('#modes').addEventListener('click', e => {
  const b = e.target.closest('[data-mode]');
  if (!b) return;
  st.mode = b.dataset.mode;
  renderBar();
  post({ t: 'mode', mode: st.mode });
});
$('#toggle').onclick = () => post({ t: 'toggle', what: st.mode });
$('#reset').onclick = () => post({ t: 'reset', what: st.mode });
$('#copy').onclick = () => { post({ t: 'copy', text: copyText() }); toast(t('Copied')); };
$('#add-port').onclick = addPort;
$('#port').onkeydown = e => { if (e.key === 'Enter') addPort(); };
$('#check-ports').onclick = () => post({ t: 'checkPorts' });

renderBar();
post({ t: 'loaded' });
