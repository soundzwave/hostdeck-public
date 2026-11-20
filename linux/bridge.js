// Emulate only the message transport used by the shared Windows pages.
// Installed into the top frame of trusted hostdeck://app/ views, never device websites.
(() => {
  'use strict';
  const listeners = new Set();
  window.__hostdeckErrors = [];
  window.addEventListener('error', event => {
    const text = `${event.message} at ${event.filename}:${event.lineno} ${event.error?.stack || ''}`;
    window.__hostdeckErrors.push(text);
    console.error(text);
    window.webkit.messageHandlers.hostdeck.postMessage(JSON.stringify({ t: 'jsError', text }));
  });
  window.HOSTDECK_PLATFORM = 'linux';
  window.chrome = { webview: {
    postMessage: message => window.webkit.messageHandlers.hostdeck.postMessage(JSON.stringify(message)),
    addEventListener: (type, listener) => { if (type === 'message') listeners.add(listener); },
    removeEventListener: (type, listener) => { if (type === 'message') listeners.delete(listener); },
  } };
  window.__hostdeckReceive = message => {
    for (const listener of listeners) listener({ data: message });
  };
  let last = 0;
  for (const type of ['pointerdown', 'keydown', 'touchstart', 'wheel']) {
    document.addEventListener(type, () => {
      const now = Date.now();
      if (now - last > 15000) {
        last = now;
        window.chrome.webview.postMessage({ t: 'activity' });
      }
    }, { capture: true, passive: true });
  }
})();
