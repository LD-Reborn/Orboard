// Fehler bei HTMX-Anfragen sichtbar machen, ohne Eingaben zu verlieren.
(() => {
  // Formulare zeigen den Fehler selbst an, einzelne Knöpfe ihr Widget.
  // Automatische Abfragen (Status, Nachladen) bleiben still.
  function container(config) {
    const form = config.elt.closest('form');
    if (form) return form;
    return config.triggeringEvent?.type === 'click' ? config.elt.closest('.widget') : null;
  }

  function show(box, message) {
    clear(box);
    const p = document.createElement('p');
    p.className = 'error request-error';
    p.setAttribute('role', 'alert');
    p.textContent = message;
    box.prepend(p);
  }

  function clear(box) {
    box?.querySelector('.request-error')?.remove();
  }

  document.addEventListener('htmx:beforeRequest', (event) => {
    clear(container(event.detail.requestConfig));
  });

  document.addEventListener('htmx:beforeSwap', (event) => {
    const {xhr, requestConfig} = event.detail;
    // 422 liefert das Formular samt Eingaben und Hinweis zurück.
    if (xhr.status < 400 || xhr.status === 422) return;
    const box = container(requestConfig);
    if (box) {
      event.detail.shouldSwap = false;
      show(box, xhr.responseText.trim() || 'Interner Fehler');
    }
  });

  document.addEventListener('htmx:sendError', (event) => {
    const box = container(event.detail.requestConfig);
    if (box) show(box, 'Server nicht erreichbar.');
    // Live-Werte nicht als aktuell stehen lassen; die nächste Antwort ersetzt sie.
    if (event.detail.elt.matches('.system')) event.detail.elt.classList.add('offline');
  });

  document.querySelectorAll('.header-menu').forEach(menu => {
    const summary = menu.querySelector('summary');
    const syncExpanded = () => summary?.setAttribute('aria-expanded', String(menu.open));
    menu.addEventListener('toggle', syncExpanded);
    syncExpanded();

    document.addEventListener('keydown', event => {
      if (event.key === 'Escape' && menu.open) {
        menu.open = false;
        summary?.focus();
      }
    });
    document.addEventListener('click', event => {
      if (menu.open && !menu.contains(event.target)) menu.open = false;
    });
  });
})();

// Widget-Kacheln wie in der Go-Anwendung: Sprite, Status und Aktionen.
(() => {
  if (window.homeCloudWolWidgetLoaded) return;
  window.homeCloudWolWidgetLoaded = true;

  const requestedSprites = new Set();

  function loadSvgSprite(path, id) {
    if (requestedSprites.has(path) || document.getElementById(id)) return;
    requestedSprites.add(path);
    fetch(path, { credentials: 'same-origin' })
      .then(response => {
        if (!response.ok) throw new Error(`HTTP ${response.status}`);
        return response.text();
      })
      .then(sprite => {
        if (!document.getElementById(id)) {
          document.body.insertAdjacentHTML('afterbegin', sprite);
        }
      })
      .catch(() => { requestedSprites.delete(path); });
  }

  function loadSprite() {
    loadSvgSprite('/homecloud/wol-icons.svg', 'wol-icons');
    loadSvgSprite('/homecloud/link-icons.svg', 'link-icons');
    if (document.querySelector('.tabler-icon')) {
      loadSvgSprite('/homecloud/tabler-icons.svg', 'tabler-icons');
    }
  }

  function showDot(status, online, onlineLabel, offlineLabel) {
    let dot = status.querySelector('.dot');
    if (!dot) {
      dot = document.createElement('span');
      dot.className = 'dot';
      dot.setAttribute('role', 'img');
      status.appendChild(dot);
    }
    dot.classList.toggle('up', online);
    dot.classList.toggle('down', !online);
    const label = online ? onlineLabel : offlineLabel;
    dot.setAttribute('aria-label', label);
    dot.title = online ? onlineLabel : `${offlineLabel}${status.hasAttribute('data-wol-status-url') ? ' (oder gerade weggeschaltet)' : ''}`;
  }

  async function updateStatus(status) {
    if (status.dataset.loading === 'true') return;
    status.dataset.loading = 'true';
    const isLink = status.hasAttribute('data-link-status-url');
    const url = isLink ? status.dataset.linkStatusUrl : status.dataset.wolStatusUrl;
    try {
      const response = await fetch(url, {
        credentials: 'same-origin',
        headers: { 'Accept': 'application/json' },
      });
      if (!response.ok) return;
      const payload = await response.json();
      if (isLink) {
        if (typeof payload.online === 'boolean') {
          showDot(status, payload.online, 'erreichbar', 'nicht erreichbar');
        }
      } else {
        const device = payload.devices?.[0];
        if (typeof device?.online === 'boolean') {
          showDot(status, device.online, 'im Netz sichtbar', 'nicht im Netz sichtbar');
        }
      }
    } catch {
      // Bei einem Fehler bleibt der zuletzt bekannte Status stehen.
    } finally {
      delete status.dataset.loading;
    }
  }

  function updateStatuses() {
    if (document.visibilityState !== 'visible') return;
    document.querySelectorAll('[data-wol-status-url], [data-link-status-url]').forEach(updateStatus);
  }

  function showError(root, message) {
    let box = root.querySelector('.wol-widget-error');
    if (!box) {
      box = document.createElement('p');
      box.className = 'error wol-widget-error';
      box.setAttribute('role', 'alert');
      root.prepend(box);
    }
    box.textContent = message;
  }

  async function reloadWidget(form) {
    const root = form.closest('[data-wol-widget]');
    const id = root?.dataset.instanceId;
    if (!id) return;
    const response = await fetch(`/w/${id}`, {
      credentials: 'same-origin',
      headers: { 'HX-Request': 'true' },
    });
    if (!response.ok) throw new Error(`HTTP ${response.status}`);
    const html = await response.text();
    const template = document.createElement('template');
    template.innerHTML = html;
    const target = document.getElementById(`w-${id}`);
    const current = target?.querySelector('.wol');
    const incoming = template.content.querySelector('.wol');
    if (current && incoming) {
      current.replaceWith(incoming);
    } else if (target) {
      target.replaceChildren(...template.content.childNodes);
    } else {
      window.location.reload();
    }
    loadSprite();
    updateStatuses();
  }

  document.addEventListener('submit', event => {
    const form = event.target.closest?.('form[data-wol-wake]');
    if (!form) return;
    event.preventDefault();
    const root = form.closest('[data-wol-widget]');
    const button = form.querySelector('button[type="submit"]');
    if (button) button.disabled = true;
    root?.querySelector('.wol-widget-error')?.remove();
    const token = form.querySelector('input[name="__RequestVerificationToken"]')?.value || '';
    const headers = { 'X-Requested-With': 'XMLHttpRequest' };
    if (token) headers['X-CSRF-Token'] = token;
    fetch(form.action, {
      method: 'POST',
      credentials: 'same-origin',
      headers,
      body: new FormData(form),
    })
      .then(async response => {
        if (!response.ok) {
          const text = await response.text();
          throw new Error(text.trim() || `HTTP ${response.status}`);
        }
        await reloadWidget(form);
      })
      .catch(error => {
        if (root) showError(root, error.message || 'Das Wecken ist fehlgeschlagen.');
      })
      .finally(() => {
        if (button) button.disabled = false;
      });
  });

  document.addEventListener('htmx:afterSwap', event => {
    const target = event.detail?.target;
    if (target?.matches?.('[data-wol-widget], [data-links-widget]') ||
        target?.querySelector?.('[data-wol-widget], [data-links-widget]')) {
      loadSprite();
      updateStatuses();
    }
  });
  document.addEventListener('visibilitychange', updateStatuses);
  loadSprite();
  updateStatuses();
  window.setInterval(updateStatuses, 60000);
})();
