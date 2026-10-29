'use strict';

// Keyword highlighting for terminal output (MobaXterm-style). Matches are wrapped in SGR colour
// codes, but only in plain text that is still in the default colour and outside the alternate
// screen — so device colouring and full-screen programs (vim, htop, mc) are left alone.
const Highlighter = (() => {
  const SGR = { red: '31', green: '32', yellow: '33', blue: '94', magenta: '35', cyan: '36' };
  const CSS = { red: '#f0717b', green: '#7ec699', yellow: '#e6c07b', blue: '#82c0ff', magenta: '#c678dd', cyan: '#56b6c2' };
  const octet = '(?:25[0-5]|2[0-4]\\d|1\\d\\d|[1-9]?\\d)';
  const hex2 = '[0-9a-f]{2}';
  const BUILTIN = {
    ip: { color: 'cyan', src: `(?<![\\d.])(?:${octet}\\.){3}${octet}(?:\\/\\d{1,2})?(?![\\d.])` },
    mac: { color: 'magenta', src: `(?<![\\w:.-])(?:${hex2}(?::${hex2}){5}|${hex2}(?:-${hex2}){5}|[0-9a-f]{4}\\.[0-9a-f]{4}\\.[0-9a-f]{4})(?![\\w:.-])` },
    iface: {
      color: 'blue',
      src: '(?<![\\w/.-])(?:' +
        // MikroTik
        '(?:ether|sfp-sfpplus|sfpplus|qsfpplus|sfp|combo|wlan|wifi|bond|vlan|lte|bridge|wireguard|wg|' +
        '(?:pppoe|l2tp|ovpn|sstp|pptp)-(?:out|in)|(?:gre|eoip|ipip|6to4)-tunnel)\\d+(?:-\\d+)?|' +
        // Cisco, Aruba and friends
        '(?:GigabitEthernet|FastEthernet|TenGigabitEthernet|TwentyFiveGigE|FortyGigabitEthernet|HundredGigE|' +
        'Ethernet|Port-channel|Loopback|Tunnel|Vlan|Gi|Fa|Te|Tw|Fo|Hu|Eth|Po|Vl|Lo|Tu)\\d+(?:\\/\\d+)*(?:\\.\\d+)?' +
        ')(?![\\w/-])',
    },
  };
  const ESC = /\x1b(?:\[[0-?]*[ -\/]*[@-~]|\][^\x07\x1b]*(?:\x07|\x1b\\)|P[^\x1b]*\x1b\\|[ -\/]*[0-~])/y;

  let re = null;
  let colors = [];
  let pending = '';      // an escape sequence cut off at the end of the previous chunk
  let defaultFg = true;  // current foreground is the terminal default
  let alt = false;       // alternate screen (full-screen program)

  const escapeWord = w => w.trim().replace(/[.*+?^${}()|[\]\\]/g, '\\$&').replace(/\s+/g, '\\s+');

  /** cfg: { enabled, rules: [{ color, words: "a, b c, d" }], ip, mac, iface } */
  function build(cfg) {
    if (!cfg?.enabled) return { re: null, colors: [] };
    const groups = [];
    for (const r of cfg.rules || []) {
      const words = String(r.words || '').split(/[,\n;]+/).map(escapeWord).filter(Boolean)
        .sort((a, b) => b.length - a.length); // longest first: "timed out" before "out"
      if (words.length && SGR[r.color])
        groups.push({ color: r.color, src: `(?<![\\p{L}\\p{N}_-])(?:${words.join('|')})(?![\\p{L}\\p{N}_-])` });
    }
    for (const key of ['ip', 'mac', 'iface']) if (cfg[key]) groups.push(BUILTIN[key]);
    if (!groups.length) return { re: null, colors: [] };
    return { re: new RegExp(groups.map(g => `(${g.src})`).join('|'), 'giu'), colors: groups.map(g => g.color) };
  }

  function configure(cfg) {
    ({ re, colors } = build(cfg));
  }

  function colorOf(match) {
    for (let k = 1; k <= colors.length; k++) if (match[k] !== undefined) return colors[k - 1];
    return null;
  }

  function plain(text) {
    if (!text || !re || alt || !defaultFg) return text;
    return text.replace(re, (...m) => `\x1b[${SGR[colorOf(m)]}m${m[0]}\x1b[39m`);
  }

  function track(seq) {
    if (seq[1] !== '[') return;
    const final = seq[seq.length - 1];
    const body = seq.slice(2, -1);
    if (final === 'm') {
      const p = body.split(/[;:]/).map(x => (x === '' ? 0 : +x));
      for (let k = 0; k < p.length; k++) {
        const v = p[k];
        if (v === 0 || v === 39) defaultFg = true;
        else if ((v >= 30 && v <= 37) || (v >= 90 && v <= 97)) defaultFg = false;
        else if (v === 38 || v === 48) {
          if (v === 38) defaultFg = false;
          k += p[k + 1] === 5 ? 2 : p[k + 1] === 2 ? 4 : 0;
        }
      }
    } else if ((final === 'h' || final === 'l') && /^\?(1049|1047|47)$/.test(body)) {
      alt = final === 'h';
    }
  }

  /** Text as it comes from the device → text with highlight colours added. */
  function process(text) {
    if (!re && !pending) return text;
    const s = pending + text;
    pending = '';
    let out = '';
    let i = 0;
    for (;;) {
      const j = s.indexOf('\x1b', i);
      if (j < 0) { out += plain(s.slice(i)); break; }
      out += plain(s.slice(i, j));
      ESC.lastIndex = j;
      const m = ESC.exec(s);
      if (!m) {
        if (s.length - j < 256) { pending = s.slice(j); break; } // finish it with the next chunk
        out += '\x1b';
        i = j + 1;
        continue;
      }
      track(m[0]);
      out += m[0];
      i = j + m[0].length;
    }
    return out;
  }

  /** Preview for the settings page: the same rules as HTML spans. */
  function toHtml(text, cfg) {
    const { re: r, colors: c } = build(cfg);
    const esc = t => t.replace(/[&<>]/g, ch => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;' }[ch]));
    if (!r) return esc(text);
    let html = '', last = 0;
    for (const m of text.matchAll(r)) {
      let color = null;
      for (let k = 1; k <= c.length; k++) if (m[k] !== undefined) { color = c[k - 1]; break; }
      html += esc(text.slice(last, m.index)) + `<span style="color:${CSS[color]}">${esc(m[0])}</span>`;
      last = m.index + m[0].length;
    }
    return html + esc(text.slice(last));
  }

  return { configure, process, toHtml, colors: CSS };
})();
