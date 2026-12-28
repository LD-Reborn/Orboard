(() => {
  if (window.homeCloudWolManagerLoaded) return;
  window.homeCloudWolManagerLoaded = true;

  const loading = new WeakSet();

  function loadIconSprite() {
    if (document.getElementById('wol-icons')) return;
    fetch('/homecloud/wol-icons.svg')
      .then(response => response.text())
      .then(sprite => document.body.insertAdjacentHTML('afterbegin', sprite))
      .catch(() => { /* Icons remain optional if the sprite cannot be loaded. */ });
  }
  loadIconSprite();

  function showStatus(container, message, isError = false) {
    let status = container.querySelector('.wol-manager-status');
    if (!message) {
      status?.remove();
      return;
    }
    if (!status) {
      status = document.createElement('p');
      status.className = 'wol-manager-status notice';
      status.setAttribute('role', 'status');
      status.setAttribute('aria-live', 'polite');
      container.appendChild(status);
    }
    status.textContent = message;
    status.classList.toggle('error', isError);
  }

  function values(scope) {
    const result = {};
    scope.querySelectorAll('[data-field]').forEach(input => {
      result[input.dataset.field] = input.type === 'checkbox'
        ? (input.checked ? 'true' : 'false')
        : input.value;
    });
    return result;
  }

  function csrfToken() {
    return document.querySelector('input[name="__RequestVerificationToken"]')?.value || '';
  }

  function devicesJsonInput(container) {
    const legacyId = container.dataset.baseUrl.split('/').filter(Boolean).pop();
    return document.querySelector(`input[data-legacy-widget-id="${legacyId}"][name$=".WolDevicesJson"]`);
  }

  function syncDevicesJson(container) {
    const input = devicesJsonInput(container);
    if (!input) return;
    const devices = [...container.querySelectorAll('[data-device-id]')].map(row => ({
      id: Number(row.dataset.deviceId),
      ...values(row),
      visible: true,
    }));

    const newScope = container.querySelector('.wol-device-new');
    if (newScope) {
      const data = values(newScope);
      if (data.name || data.mac || data.ip) {
        devices.push({ id: 0, ...data, visible: true });
      }
    }
    input.value = JSON.stringify(devices);
  }

  async function load(container) {
    if (loading.has(container)) return;
    loading.add(container);
    try {
      const response = await fetch(container.dataset.managerUrl, {
        credentials: 'same-origin',
        headers: { 'HX-Request': 'true' },
      });
      if (!response.ok) throw new Error(await response.text());
      container.innerHTML = await response.text();
      syncDevicesJson(container);
      showStatus(container, '');
    } catch (error) {
      showStatus(container, error.message || 'Die Geräteliste konnte nicht geladen werden.', true);
    } finally {
      loading.delete(container);
    }
  }

  function renderScanResults(container, html) {
    let results = container.querySelector('.wol-scan-results');
    if (!results) {
      results = document.createElement('div');
      results.className = 'wol-scan-results';
      results.setAttribute('aria-live', 'polite');
      const status = container.querySelector('.wol-manager-status');
      if (status) container.insertBefore(results, status);
      else container.appendChild(results);
    }
    results.innerHTML = html;
    const count = results.querySelector('[data-count]')?.dataset.count;
    showStatus(container, count ? `${count} Gerät(e) gefunden.` : 'Geräte gesucht.');
  }

  async function runAction(container, button) {
    const action = button.dataset.action;
    const base = container.dataset.baseUrl;
    const row = button.closest('[data-device-id], [data-scan-result]');
    const scope = row || container.querySelector('.wol-device-new') || container;
    const data = action === 'add' || action === 'add-found' || action === 'update' || action === 'wake'
      ? values(scope)
      : {};

    let url = `${base}/wol`;
    let accept = 'application/json';
    if (action === 'update') {
      if (!row) return;
      url += `/${row.dataset.deviceId}`;
      data._method = 'PUT';
    } else if (action === 'delete') {
      if (!row) return;
      url += `/${row.dataset.deviceId}`;
      data._method = 'DELETE';
    } else if (action === 'wake') {
      if (!row) return;
      url += `/${row.dataset.deviceId}/wake`;
    } else if (action === 'scan') {
      url = `${base}/wol/manager/scan`;
      accept = 'text/html';
    } else if (action === 'add-found') {
      if (!row) return;
    } else if (action !== 'add') {
      return;
    }

    const body = new URLSearchParams(data);
    const token = csrfToken();
    if (token) body.set('__RequestVerificationToken', token);
    const headers = {
      'Content-Type': 'application/x-www-form-urlencoded; charset=UTF-8',
      'X-Requested-With': 'XMLHttpRequest',
      'Accept': accept,
    };
    if (token) headers['X-CSRF-Token'] = token;

    button.disabled = true;
    showStatus(container, action === 'scan' ? 'Geräte werden gesucht …' : 'Änderung wird gespeichert …');
    try {
      const response = await fetch(url, {
        method: 'POST',
        credentials: 'same-origin',
        headers,
        body: body.toString(),
      });
      if (!response.ok) {
        const text = await response.text();
        let message = text;
        try {
          const payload = JSON.parse(text);
          message = payload.error || payload.message || text;
        } catch {
          // The endpoint can also return a validation partial as text.
        }
        throw new Error(message || `HTTP ${response.status}`);
      }

      if (action === 'scan') {
        renderScanResults(container, await response.text());
        return;
      }

      await load(container);
      showStatus(container, action === 'add-found' ? 'Gerät hinzugefügt.' : 'Änderung gespeichert.');
    } catch (error) {
      showStatus(container, error.message || 'Die Änderung ist fehlgeschlagen.', true);
    } finally {
      button.disabled = false;
    }
  }

  function closeWolSymbolPopovers() {
    document.querySelectorAll('[data-wol-symbol-popover]').forEach(popover => {
      popover.hidden = true;
      popover.closest('.wol-symbol-popover-root')
        ?.querySelector('[data-wol-symbol-toggle]')?.setAttribute('aria-expanded', 'false');
    });
  }

  document.addEventListener('click', event => {
    if (!(event.target instanceof Element)) return;
    const toggle = event.target.closest('[data-wol-symbol-toggle]');
    if (toggle) {
      event.preventDefault();
      const root = toggle.closest('.wol-symbol-popover-root');
      const popover = root?.querySelector('[data-wol-symbol-popover]');
      if (!popover) return;
      const open = popover.hidden;
      closeWolSymbolPopovers();
      popover.hidden = !open;
      toggle.setAttribute('aria-expanded', String(open));
      return;
    }
    if (!event.target.closest('.wol-symbol-popover-root')) closeWolSymbolPopovers();
  });

  document.addEventListener('keydown', event => {
    if (event.key === 'Escape') closeWolSymbolPopovers();
  });

  document.addEventListener('change', event => {
    if (!(event.target instanceof Element)) return;
    const radio = event.target.closest('input[name^="symbolwahl-"]');
    if (!radio) return;
    const select = radio.closest('.wol-icon-select');
    if (!select) return;
    const hidden = select.querySelector('input[data-field="icon"]');
    if (hidden) hidden.value = radio.value;
    const use = select.querySelector('.wol-icon-button use');
    if (use) use.setAttribute('href', `#wol-${radio.value || 'unbekannt'}`);
    closeWolSymbolPopovers();
  });

  document.querySelectorAll('.wol-device-manager').forEach(load);
  document.addEventListener('input', event => {
    const container = event.target.closest?.('.wol-device-manager');
    if (container) syncDevicesJson(container);
  });
  document.addEventListener('change', event => {
    const container = event.target.closest?.('.wol-device-manager');
    if (container) syncDevicesJson(container);
  });
  document.addEventListener('submit', event => {
    document.querySelectorAll('.wol-device-manager').forEach(syncDevicesJson);
  }, true);
  document.addEventListener('click', event => {
    if (!(event.target instanceof Element)) return;
    const button = event.target.closest('[data-action]');
    if (!button) return;
    const container = button.closest('.wol-device-manager');
    if (!container) return;
    event.preventDefault();
    runAction(container, button);
  });
})();
