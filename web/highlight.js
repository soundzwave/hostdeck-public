'use strict';

// Keyword highlighting for terminal output (MobaXterm-style). Matches are wrapped in SGR colour
// codes, but only in plain text that is still in the default colour and outside the alternate
// screen — so device colouring and full-screen programs (vim, htop, mc) are left alone.
const Highlighter = (() => {
  // violet ("Info") is 24-bit: the 16 terminal colours left over are too close to blue and magenta.
  const SGR = { red: '31', green: '32', yellow: '33', violet: '38;2;157;140;255', blue: '94', magenta: '35', cyan: '36' };
  const CSS = { red: '#f0717b', green: '#7ec699', yellow: '#e6c07b', violet: '#9d8cff', blue: '#82c0ff', magenta: '#c678dd', cyan: '#56b6c2' };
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
  // ESC [, ESC ] and ESC P only open CSI, OSC and DCS, so they are never a whole sequence by themselves.
  const ESC = /\x1b(?:\[[0-?]*[ -\/]*[@-~]|\][^\x07\x1b]*(?:\x07|\x1b\\)|P[^\x1b]*\x1b\\|[ -\/]*[0-OQ-Z\\^-~])/y;
  // The start of one of those, cut off by the end of the chunk.
  const ESC_START = /\x1b(?:\[[0-?]*[ -\/]*|\][^\x07\x1b]*\x1b?|P[^\x1b]*\x1b?|[ -\/]*)$/y;

  // Output arrives in pieces cut anywhere ("Inter" + "face Ethernet1/0/1" + "2"), so while lines are pouring in
  // the unfinished last one waits for the next piece and is coloured whole; flush() lets it out once nothing
  // follows (the prompt at the end). A piece without a line break outside such a stream (typing echo) goes at once.
  const HOLD_CHARS = 4096; // a longer line keeps back only its last word
  const HOLD_MS = 250;     // a line still unfinished after this long goes out anyway

  let re = null;
  let colors = [];
  let pending = '';      // an escape sequence cut off at the end of the previous chunk
  let held = '';         // plain text after the last line break of the previous chunk, not written yet
  let heldSince = 0;     // when the oldest held character arrived
  let stream = false;    // lines are pouring in: a piece had a line feed and no flush() came since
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

  /** Plain text at the end of a chunk → the part to write now; the unfinished line goes to `held`. */
  /** Plain text ending the piece → the part to write now; the unfinished line goes to `held`. */
  function hold(text, carried, now) {
    if (!stream || !re || alt || !defaultFg) return text;
    let k = Math.max(text.lastIndexOf('\n'), text.lastIndexOf('\r')) + 1;
    if (text.length - k > HOLD_CHARS) {
      k = text.length;
      while (k > 0 && text.length - k < HOLD_CHARS && !/\s/.test(text[k - 1])) k--;
      if (text.length - k >= HOLD_CHARS) k = text.length;
    }
    if (k === 0 && carried) { // the same line goes on
      if (now - heldSince > HOLD_MS) { stream = false; return text; }
    } else heldSince = now;
    held = text.slice(k);
    return text.slice(0, k);
  }

  /** Text as it comes from the device → text with highlight colours added. Call flush() when no more comes. */
  function process(text, now = Date.now()) {
    if (!re && !pending && !held) return text;
    if (text.includes('\n')) stream = true;
    const carried = held !== '';
    const s = held + pending + text; // at most one of the two is set
    pending = '';
    held = '';
    let out = '';
    let i = 0;
    for (;;) {
      const j = s.indexOf('\x1b', i);
      if (j < 0) { out += plain(hold(s.slice(i), carried && i === 0, now)); break; }
      out += plain(s.slice(i, j));
      ESC.lastIndex = j;
      const m = ESC.exec(s);
      if (!m) {
        ESC_START.lastIndex = j;
        if (s.length - j < 256 && ESC_START.test(s)) { pending = s.slice(j); break; } // finish it with the next chunk
        out += '\x1b'; // not a sequence we know: pass it through
        i = j + 1;
        continue;
      }
      track(m[0]);
      out += m[0];
      i = j + m[0].length;
    }
    return out;
  }

  /** The output has paused: the held unfinished line, coloured, to write now ('' when nothing is held). */
  function flush() {
    const t = held;
    held = '';
    stream = false;
    return plain(t);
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

  return { configure, process, flush, holding: () => held !== '', toHtml, colors: CSS };
})();
