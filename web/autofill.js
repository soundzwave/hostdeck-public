// Login forms in a device's web UI (FortiGate, WebFig, Aruba): injected into every page of a web tab.
// When a sign-in form shows up it asks Hostdeck for the host's saved login; Hostdeck answers only on the
// host's own address. Fills the fields, never submits: a wrong saved password must not lock the account.
(() => {
  const host = window.chrome?.webview;
  if (!host || window.top !== window) return;
  let asked = false;

  const usable = el => !el.disabled && !el.readOnly && el.getClientRects().length > 0 && getComputedStyle(el).visibility !== 'hidden';
  // One empty password field: a sign-in form, not "change password" (old / new / repeat).
  function passwordField() {
    const fields = [...document.querySelectorAll('input[type=password]')].filter(usable);
    return fields.length === 1 && !fields[0].value ? fields[0] : null;
  }
  // The text field right before the password field (the login), in its form if it has one.
  function userField(pass) {
    const fields = [...(pass.form || document).querySelectorAll('input')]
      .filter(i => ['text', 'email', 'tel'].includes(i.type) && usable(i));
    return fields.filter(i => i.compareDocumentPosition(pass) & Node.DOCUMENT_POSITION_FOLLOWING).pop() || null;
  }
  // The native setter and real events, so pages built with React / Vue / Angular see the value too.
  const setter = Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value').set;
  function put(el, value) {
    el.focus();
    setter.call(el, value);
    el.dispatchEvent(new Event('input', { bubbles: true }));
    el.dispatchEvent(new Event('change', { bubbles: true }));
  }

  function scan() {
    if (asked || !passwordField()) return;
    asked = true;
    host.postMessage({ t: 'login-form' });
  }
  host.addEventListener('message', e => {
    if (e.data?.t !== 'fill') return;
    const pass = passwordField();
    if (!pass) return;
    const user = userField(pass);
    if (user && e.data.user) put(user, e.data.user);
    put(pass, e.data.password);
  });

  // Many web UIs draw the form with script after the page loads.
  let queued = false;
  new MutationObserver(() => {
    if (asked || queued) return;
    queued = true;
    setTimeout(() => { queued = false; scan(); }, 150);
  }).observe(document, { childList: true, subtree: true, attributes: true, attributeFilter: ['type', 'style', 'class', 'hidden'] });
  document.addEventListener('DOMContentLoaded', scan);
  addEventListener('load', scan);
})();
