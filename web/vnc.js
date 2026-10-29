import RFB from './novnc.js';

// Bridge between noVNC and VncView (C#), which owns the TCP socket. Messages are {t: type, ...}.
const host = window.chrome.webview;
const post = m => host.postMessage(m);
const screen = document.getElementById('screen');
const status = document.getElementById('status');
let rfb = null, channel = null, retry = false;

function bytes(b64) {
  const bin = atob(b64);
  const out = new Uint8Array(bin.length);
  for (let i = 0; i < bin.length; i++) out[i] = bin.charCodeAt(i);
  return out;
}

function base64(u8) {
  let s = '';
  for (let i = 0; i < u8.length; i += 0x8000) s += String.fromCharCode.apply(null, u8.subarray(i, i + 0x8000));
  return btoa(s);
}

// WebSocket-shaped object for noVNC (see rawChannelProps in noVNC's websock.js).
class HostChannel {
  constructor() {
    this.binaryType = 'arraybuffer';
    this.protocol = '';
    this.readyState = 'connecting';
    this.onopen = null;
    this.onmessage = null;
    this.onclose = null;
    this.onerror = null;
  }
  // noVNC passes a view of its reusable send buffer, so it is encoded right away.
  send(data) {
    if (this.readyState === 'open' && this === channel)
      post({ t: 'tx', b: base64(new Uint8Array(data.buffer, data.byteOffset, data.byteLength)) });
  }
  close() {
    if (this.readyState === 'closed') return;
    if (this === channel) post({ t: 'hangup' });
    this.closed();
  }
  opened() { this.readyState = 'open'; this.onopen?.(); }
  closed() {
    if (this.readyState === 'closed') return;
    this.readyState = 'closed';
    this.onclose?.({ code: 1000, reason: '', wasClean: true });
  }
}

function showStatus(text, canRetry) {
  retry = !!canRetry;
  status.textContent = text;
  status.hidden = !text;
  status.classList.toggle('retry', retry);
}

function start(scale) {
  // The previous session is muted first: its disconnect must not hang up the new connection.
  const old = rfb;
  rfb = null;
  channel = new HostChannel();
  if (old) { try { old.disconnect(); } catch { } }
  screen.replaceChildren();

  const me = new RFB(screen, channel, { shared: true });
  rfb = me;
  me.scaleViewport = scale;
  me.resizeSession = false;
  me.background = '#16181d';
  const on = (name, handler) => me.addEventListener(name, e => { if (rfb === me) handler(e); });
  on('connect', () => { me.focus(); post({ t: 'connected' }); });
  on('disconnect', () => post({ t: 'disconnected' }));
  on('credentialsrequired', e => post({ t: 'credentials', types: e.detail.types }));
  on('securityfailure', e => post({ t: 'securityfailure', reason: e.detail.reason || t('code {0}', e.detail.status) }));
  on('clipboard', e => post({ t: 'clipboard', d: e.detail.text }));
}

status.addEventListener('click', () => { if (retry) post({ t: 'reconnect' }); });
document.addEventListener('keydown', e => { if (retry && e.key === 'Enter') post({ t: 'reconnect' }); });

host.addEventListener('message', ev => {
  const m = ev.data;
  switch (m.t) {
    case 'start': start(m.scale); break;
    case 'open': channel?.opened(); break;
    case 'rx': channel?.onmessage?.({ data: bytes(m.b).buffer }); break;
    case 'closed': channel?.closed(); break;
    case 'status': showStatus(m.text, m.retry); break;
    case 'credentials': rfb?.sendCredentials({ username: m.username, password: m.password }); break;
    case 'scale': if (rfb) rfb.scaleViewport = m.on; break;
    case 'cad': rfb?.sendCtrlAltDel(); break;
    case 'focus':
      if (!rfb) break;
      if (m.clip && channel?.readyState === 'open') rfb.clipboardPasteFrom(m.clip);
      rfb.focus();
      break;
  }
});

post({ t: 'loaded' });
