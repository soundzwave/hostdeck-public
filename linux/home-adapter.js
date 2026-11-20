
// Linux-only adaptations; the original pages remain shared with the Windows build.
PROTO.Serial = t('Serial port');
const originalRenderSettings = renderSettings;
renderSettings = function () {
  originalRenderSettings();
  const section = document.getElementById('page-settings');
  for (const key of ['mobaAutoImport', 'mobaPath']) {
    section.querySelector(`[data-set="${key}"]`)?.closest('.setting')?.remove();
  }
  // logind's LockedHint replaces the Windows workstation lock notification.
  const lock = section.querySelector('[data-set="lockWithWindows"]')?.closest('.setting');
  if (lock) {
    const label = lock.querySelector('.label');
    label.textContent = LANG === 'ru' ? 'Блокировать вместе с сеансом Linux' : 'Lock with Linux session';
  }
  section.querySelector('[data-import="capture"]')?.remove();
  section.querySelector('[data-import="winbox"]')?.remove();
  section.querySelector('[data-import="moba"]')?.remove();
  const monitor = section.querySelector('[data-set="hostMonitor"]')?.closest('.setting')?.querySelector('small');
  if (monitor) monitor.textContent = LANG === 'ru' ? 'Показатели Linux и RouterOS под SSH-терминалом каждые 5 секунд.' : 'Linux and RouterOS readings below the SSH terminal every 5 seconds.';
  const update = section.querySelector('#update-section');
  if (update) {
    update.replaceChildren();
    const h = document.createElement('h3'); h.textContent = t('Updates');
    const p = document.createElement('p');
    p.textContent = LANG === 'ru' ? 'Установите новую версию пакета Hostdeck .deb.' : 'Install a newer Hostdeck .deb package to update.';
    update.append(h, p);
  }
};
// Use the lossless Hostdeck config/vault import on Linux instead of Windows app discovery.
document.getElementById('import-btn').onclick = event => {
  event.stopPropagation();
  post({ t: 'import', what: 'hostdeck' });
};
