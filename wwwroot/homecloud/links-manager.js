(() => {
  if (window.homeCloudLinksManagerLoaded) return;
  window.homeCloudLinksManagerLoaded = true;

  const imagePrefix = 'image:';
  const packPrefix = 'pack:';
  const tablerPrefix = 'tabler:';
  const fontAwesomePrefix = 'fa:';
  const faviconValue = 'favicon';
  const loading = new WeakSet();
  const pagesLoading = new WeakSet();
  const pageChoices = new WeakMap();
  const rowTemplates = new WeakMap();
  let rowSequence = 0;
  let linkSpriteRequested = false;
  let tablerSpriteRequested = false;
  let iconPackPromise = null;
  let iconPackItems = [];
  let tablerPackPromise = null;
  let tablerItems = [];

  function loadLinkSprite() {
    if (linkSpriteRequested || document.getElementById('link-icons')) return;
    linkSpriteRequested = true;
    fetch('/homecloud/link-icons.svg', { credentials: 'same-origin' })
      .then(response => {
        if (!response.ok) throw new Error(`HTTP ${response.status}`);
        return response.text();
      })
      .then(sprite => {
        if (!document.getElementById('link-icons')) {
          document.body.insertAdjacentHTML('afterbegin', sprite);
        }
      })
      .catch(() => { linkSpriteRequested = false; });
  }

  function loadTablerSprite() {
    if (tablerSpriteRequested || document.getElementById('tabler-icons')) return;
    tablerSpriteRequested = true;
    fetch('/homecloud/tabler-icons.svg', { credentials: 'same-origin' })
      .then(response => {
        if (!response.ok) throw new Error(`HTTP ${response.status}`);
        return response.text();
      })
      .then(sprite => {
        if (!document.getElementById('tabler-icons')) {
          document.body.insertAdjacentHTML('afterbegin', sprite);
        }
      })
      .catch(() => { tablerSpriteRequested = false; });
  }

  function tablerSvg(key) {
    if (!/^[a-z0-9-]+$/.test(key)) return null;
    const svg = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
    svg.setAttribute('class', 'wol-icon tabler-icon');
    svg.setAttribute('viewBox', '0 0 24 24');
    svg.setAttribute('width', '20');
    svg.setAttribute('height', '20');
    svg.setAttribute('aria-hidden', 'true');
    const use = document.createElementNS('http://www.w3.org/2000/svg', 'use');
    use.setAttribute('href', `#tabler-${key}`);
    svg.appendChild(use);
    return svg;
  }

  function fontAwesomeParts(value) {
    if (!value.startsWith(fontAwesomePrefix)) return null;
    const parts = value.slice(fontAwesomePrefix.length).split(':');
    if (parts.length !== 2 || !['solid', 'regular', 'brands'].includes(parts[0]) ||
        !/^[a-z0-9-]+$/.test(parts[1])) return null;
    return { style: parts[0], key: parts[1] };
  }

  async function getIconPackItems() {
    if (!iconPackPromise) {
      iconPackPromise = fetch('/homecloud/fontawesome-icons.json', { credentials: 'same-origin' })
        .then(response => {
          if (!response.ok) throw new Error(`HTTP ${response.status}`);
          return response.json();
        })
        .then(items => {
          iconPackItems = Array.isArray(items) ? items : [];
          return iconPackItems;
        })
        .catch(error => {
          iconPackPromise = null;
          throw error;
        });
    }
    return iconPackPromise;
  }

  async function getTablerItems() {
    if (!tablerPackPromise) {
      tablerPackPromise = fetch('/homecloud/tabler-icons.json', { credentials: 'same-origin' })
        .then(response => {
          if (!response.ok) throw new Error(`HTTP ${response.status}`);
          return response.json();
        })
        .then(items => {
          tablerItems = Array.isArray(items) ? items : [];
          return tablerItems;
        })
        .catch(error => {
          tablerPackPromise = null;
          throw error;
        });
    }
    return tablerPackPromise;
  }

  function iconPackEntries(picker) {
    const query = (picker.querySelector('[data-icon-pack-search]')?.value || '')
      .trim().toLowerCase();
    const style = picker.querySelector('[data-icon-pack-style]')?.value || '';
    return iconPackItems.flatMap(item => {
      const styles = Array.isArray(item.styles) ? item.styles : [];
      return styles
        .filter(candidate => !style || candidate === style)
        .map(candidate => ({ item, style: candidate }));
    }).filter(entry => {
      if (!query) return true;
      const terms = Array.isArray(entry.item.terms) ? entry.item.terms.join(' ') : '';
      const haystack = `${entry.item.key} ${entry.item.label} ${terms} ${entry.style}`.toLowerCase();
      return haystack.includes(query);
    });
  }

  function packSource(picker) {
    return picker.querySelector('[data-icon-pack-source]')?.value || 'fontawesome';
  }

  function tablerEntries(picker) {
    const query = (picker.querySelector('[data-icon-pack-search]')?.value || '')
      .trim().toLowerCase();
    return tablerItems.filter(item => {
      if (!query) return true;
      const terms = Array.isArray(item.terms) ? item.terms.join(' ') : '';
      return `${item.key} ${item.label} ${terms}`.toLowerCase().includes(query);
    }).map(item => ({ item, style: 'tabler' }));
  }

  function renderIconPackPicker(picker) {
    const grid = picker.querySelector('[data-icon-pack-grid]');
    if (!grid) return;
    const source = packSource(picker);
    const styleSelect = picker.querySelector('[data-icon-pack-style]');
    if (styleSelect) styleSelect.hidden = source === 'tabler';
    const entries = source === 'tabler' ? tablerEntries(picker) : iconPackEntries(picker);
    const shown = Number(picker.dataset.shown || 120);
    const visible = entries.slice(0, shown);
    const row = picker.closest('[data-link-id], [data-link-new]');
    const currentValue = row?.querySelector('[data-field="icon"]')?.value || '';
    const current = fontAwesomeParts(currentValue);
    const currentTabler = currentValue.startsWith(tablerPrefix) ? currentValue.slice(tablerPrefix.length) : '';
    grid.replaceChildren();
    visible.forEach(({ item, style }) => {
      const button = document.createElement('button');
      button.type = 'button';
      if (source === 'tabler') {
        button.className = 'link-pack-choice tabler-choice';
        button.dataset.tablerIcon = item.key;
        const selected = currentTabler === item.key;
        button.classList.toggle('is-selected', selected);
        button.setAttribute('aria-pressed', String(Boolean(selected)));
        button.title = item.label;
        button.setAttribute('aria-label', item.label);
        const svg = tablerSvg(item.key);
        if (svg) button.appendChild(svg);
      } else {
        button.className = 'link-pack-choice fontawesome-choice';
        button.dataset.faStyle = style;
        button.dataset.faKey = item.key;
        const selected = current && current.style === style && current.key === item.key;
        button.classList.toggle('is-selected', selected);
        button.setAttribute('aria-pressed', String(Boolean(selected)));
        button.title = `${item.label} (${style})`;
        button.setAttribute('aria-label', button.title);
        const icon = document.createElement('i');
        icon.className = `fa-${style} fa-${item.key} link-font-awesome-icon`;
        icon.setAttribute('aria-hidden', 'true');
        button.appendChild(icon);
      }
      grid.appendChild(button);
    });
    if (visible.length === 0) {
      const empty = document.createElement('p');
      empty.className = 'link-icon-pack-empty';
      empty.textContent = 'Keine Icons gefunden.';
      grid.appendChild(empty);
    }
    const more = picker.querySelector('[data-action="more-icon-pack"]');
    if (more) {
      more.hidden = shown >= entries.length;
      more.textContent = `Weitere anzeigen (${Math.max(0, entries.length - shown)})`;
    }
  }

  async function ensureIconPackPicker(picker) {
    if (!picker || picker.dataset.loading === 'true') return;
    const source = packSource(picker);
    if (picker.dataset.loadedSource === source) {
      renderIconPackPicker(picker);
      return;
    }
    picker.dataset.loading = 'true';
    try {
      if (source === 'tabler') {
        await getTablerItems();
        loadTablerSprite();
      } else await getIconPackItems();
      picker.dataset.loadedSource = source;
      renderIconPackPicker(picker);
    } catch {
      const grid = picker.querySelector('[data-icon-pack-grid]');
      if (grid) grid.textContent = 'Icon-Pack konnte nicht geladen werden.';
    } finally {
      delete picker.dataset.loading;
    }
  }

  function updateLinkType(row) {
    const type = row.querySelector('[data-field="type"]')?.value || 'external';
    const internal = type === 'internal';
    const external = row.querySelector('.link-external-target');
    const internalTarget = row.querySelector('.link-internal-target');
    if (external) external.hidden = internal;
    if (internalTarget) internalTarget.hidden = !internal;
    const status = row.querySelector('[data-field="checkStatus"]');
    if (status) {
      status.disabled = internal;
      if (internal) status.checked = false;
    }
  }

  function populatePageSelects(container, pages) {
    container.querySelectorAll('select[data-field="contentItemId"]').forEach(select => {
      const current = select.value;
      const currentText = select.selectedOptions[0]?.textContent || current;
      select.replaceChildren(new Option('Seite auswählen…', ''));
      for (const page of pages) {
        select.add(new Option(`${page.title} (${page.url})`, page.id));
      }
      if (current && ![...select.options].some(option => option.value === current)) {
        select.add(new Option(`${currentText} (nicht verfügbar)`, current));
      }
      select.value = current;
    });
    syncLinksJson(container);
  }

  async function loadInternalPages(container) {
    if (pageChoices.has(container)) {
      populatePageSelects(container, pageChoices.get(container));
      return;
    }
    if (pagesLoading.has(container)) return;
    pagesLoading.add(container);
    try {
      const response = await fetch(`${container.dataset.baseUrl}/links/pages`, {
        credentials: 'same-origin',
        headers: { 'Accept': 'application/json' },
      });
      if (!response.ok || response.redirected) throw new Error(`HTTP ${response.status}`);
      const pages = await response.json();
      pageChoices.set(container, pages);
      populatePageSelects(container, pages);
    } catch {
      showStatus(container, 'Die Seitenliste konnte nicht geladen werden.', true);
    } finally {
      pagesLoading.delete(container);
    }
  }

  function values(scope) {
    const result = {};
    scope.querySelectorAll('[data-field]').forEach(input => {
      result[input.dataset.field] = input.type === 'checkbox'
        ? input.checked
        : input.value;
    });
    return result;
  }

  function linkValues(scope) {
    const data = values(scope);
    if (data.type) {
      data.linkType = data.type;
      delete data.type;
    }
    return data;
  }

  function linksJsonInput(container) {
    const legacyId = container.dataset.baseUrl.split('/').filter(Boolean).pop();
    return [...document.querySelectorAll(`input[data-legacy-widget-id="${legacyId}"]`)]
      .find(input => input.name === 'LinksJson' || input.name.endsWith('.LinksJson'));
  }

  function syncLinksJson(container) {
    const input = linksJsonInput(container);
    const newScopes = [...container.querySelectorAll('[data-link-new]')];
    if (!input) return;

    const links = [...container.querySelectorAll('[data-link-id]')].map(row => ({
      id: Number(row.dataset.linkId),
      ...linkValues(row),
    }));

    for (const scope of newScopes) {
      const data = linkValues(scope);
      if (data.name || data.url || data.icon || data.contentItemId || data.linkType === 'internal') {
        links.push({ id: 0, ...data });
      }
    }
    input.value = JSON.stringify(links);
  }

  function showStatus(container, message, isError = false) {
    let status = container.querySelector('.link-manager-status');
    if (!message) {
      status?.remove();
      return;
    }
    if (!status) {
      status = document.createElement('p');
      status.className = 'link-manager-status notice';
      status.setAttribute('role', 'status');
      status.setAttribute('aria-live', 'polite');
      container.appendChild(status);
    }
    status.textContent = message;
    status.classList.toggle('error', isError);
  }

  function ensureRowIds(row) {
    const key = `link-row-${++rowSequence}`;
    const ids = new Map();
    row.querySelectorAll('[id]').forEach(element => {
      const oldId = element.id;
      const newId = `${key}-${oldId}`;
      ids.set(oldId, newId);
      element.id = newId;
    });
    row.querySelectorAll('label[for]').forEach(label => {
      const newId = ids.get(label.htmlFor);
      if (newId) label.htmlFor = newId;
    });
    row.querySelectorAll('[aria-describedby]').forEach(element => {
      const newId = ids.get(element.getAttribute('aria-describedby'));
      if (newId) element.setAttribute('aria-describedby', newId);
    });
  }

  function faviconUrl(target) {
    if (!target) return '';
    try {
      const url = new URL(target, window.location.href);
      if (url.protocol !== 'http:' && url.protocol !== 'https:') return '';
      if (!url.hostname) return '';
      return `${url.origin}/favicon.ico`;
    } catch {
      return '';
    }
  }

  function modeFor(value) {
    if (value.startsWith(imagePrefix)) return 'image';
    if (value === faviconValue) return 'favicon';
    if (value.startsWith(tablerPrefix)) return 'tabler';
    if (value.startsWith(fontAwesomePrefix)) return 'fontawesome';
    if (value.startsWith(packPrefix)) return 'pack';
    return 'unicode';
  }

  function packSvg(key) {
    if (!/^[a-z0-9-]+$/.test(key)) return null;
    const svg = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
    svg.setAttribute('class', 'wol-icon link-pack-icon');
    svg.setAttribute('viewBox', '0 0 24 24');
    svg.setAttribute('width', '20');
    svg.setAttribute('height', '20');
    svg.setAttribute('aria-hidden', 'true');
    const use = document.createElementNS('http://www.w3.org/2000/svg', 'use');
    use.setAttribute('href', `#link-${key}`);
    svg.appendChild(use);
    return svg;
  }

  function updatePreview(row) {
    const preview = row.querySelector('[data-symbol-preview]');
    const hidden = row.querySelector('[data-field="icon"]');
    if (!preview || !hidden) return;
    const value = hidden.value || '';
    preview.replaceChildren();

    if (value.startsWith(imagePrefix)) {
      const url = value.slice(imagePrefix.length);
      if (url.toLowerCase().startsWith('/files/raw?path=linkicons/')) {
        const image = document.createElement('img');
        image.className = 'link-symbol-image';
        image.alt = '';
        image.src = url;
        preview.appendChild(image);
        return;
      }
    }

    if (value === faviconValue) {
      const target = row.querySelector('[data-field="url"]')?.value || '';
      const container = row.closest('.link-manager');
      const base = container?.dataset.baseUrl;
      const url = base && target
        ? `${base}/links/favicon/image?url=${encodeURIComponent(target)}`
        : faviconUrl(target);
      if (url) {
        const image = document.createElement('img');
        image.className = 'link-symbol-image';
        image.alt = '';
        image.src = url;
        preview.appendChild(image);
        return;
      }
    }

    if (value.startsWith(tablerPrefix)) {
      const svg = tablerSvg(value.slice(tablerPrefix.length));
      if (svg) {
        preview.appendChild(svg);
        return;
      }
    }

    const fontAwesome = fontAwesomeParts(value);
    if (fontAwesome) {
      const icon = document.createElement('i');
      icon.className = `fa-${fontAwesome.style} fa-${fontAwesome.key} link-font-awesome-icon`;
      icon.setAttribute('aria-hidden', 'true');
      preview.appendChild(icon);
      return;
    }

    if (value.startsWith(packPrefix)) {
      const svg = packSvg(value.slice(packPrefix.length));
      if (svg) {
        preview.appendChild(svg);
        return;
      }
    }
    preview.textContent = value || '?';
  }

  function setIcon(row, value) {
    const hidden = row.querySelector('[data-field="icon"]');
    if (!hidden) return;
    value = value || '';
    hidden.value = value;
    row.dataset.iconMode = modeFor(value);
    updatePreview(row);
  }

  function initializeRow(row) {
    const hidden = row.querySelector('[data-field="icon"]');
    if (!hidden) return;
    const value = hidden.value || '';
    row.dataset.iconMode = modeFor(value);
    updatePreview(row);
    updateLinkType(row);
  }

  function closeRowPopovers(row) {
    const popover = row.querySelector('[data-link-symbol-popover]');
    if (!popover) return;
    popover.hidden = true;
    row.querySelector('[data-action="toggle-link-symbol-popover"]')?.setAttribute('aria-expanded', 'false');
    const picker = row.querySelector('[data-link-icon-pack-picker]');
    if (picker) picker.hidden = true;
  }

  function closeAllPopovers() {
    document.querySelectorAll('[data-link-id], [data-link-new]').forEach(closeRowPopovers);
  }

  function toggleSymbolPopover(row) {
    const popover = row.querySelector('[data-link-symbol-popover]');
    const trigger = row.querySelector('[data-action="toggle-link-symbol-popover"]');
    if (!popover || !trigger) return;
    const open = popover.hidden;
    closeRowPopovers(row);
    popover.hidden = !open;
    trigger.setAttribute('aria-expanded', String(open));
  }

  function clearRow(row) {
    row.querySelectorAll('[data-field]').forEach(input => {
      if (input.type === 'checkbox') input.checked = input.dataset.field === 'checkStatus';
      else input.value = '';
    });
    const type = row.querySelector('[data-field="type"]');
    if (type) type.value = 'external';
    const contentItem = row.querySelector('[data-field="contentItemId"]');
    if (contentItem) contentItem.value = '';
    row.dataset.iconMode = 'unicode';
    closeRowPopovers(row);
    updatePreview(row);
    updateLinkType(row);
  }

  function addNewRow(container) {
    const rows = container.querySelector('.link-manager-rows') || container;
    let template = rowTemplates.get(container);
    if (!template) {
      const current = container.querySelector('[data-link-new]');
      if (!current) return null;
      template = current.cloneNode(true);
      rowTemplates.set(container, template);
    }
    const row = template.cloneNode(true);
    row.removeAttribute('data-link-id');
    row.setAttribute('data-link-new', '');
    clearRow(row);
    ensureRowIds(row);
    rows.appendChild(row);
    initializeRow(row);
    loadInternalPages(container);
    syncLinksJson(container);
    return row;
  }

  function prepareContainer(container) {
    const currentNew = container.querySelector('[data-link-new]');
    if (currentNew && !rowTemplates.has(container)) {
      rowTemplates.set(container, currentNew.cloneNode(true));
    }
    container.querySelectorAll('[data-link-id], [data-link-new]').forEach(row => {
      ensureRowIds(row);
      initializeRow(row);
    });
    if (!container.querySelector('[data-link-new]')) addNewRow(container);
    syncLinksJson(container);
    loadLinkSprite();
    loadInternalPages(container);
  }

  async function load(container) {
    if (loading.has(container)) return;
    loading.add(container);
    try {
      const response = await fetch(container.dataset.managerUrl, {
        credentials: 'same-origin',
        headers: { 'HX-Request': 'true' },
      });
      if (!response.ok || response.redirected) throw new Error(`HTTP ${response.status}`);
      const html = await response.text();
      const template = document.createElement('template');
      template.innerHTML = html;
      if (!template.content.querySelector('.link-manager-new')) {
        throw new Error('Die Linkliste konnte nicht geladen werden. Bitte Seite neu laden.');
      }
      rowTemplates.delete(container);
      container.innerHTML = html;
      prepareContainer(container);
      showStatus(container, '');
    } catch (error) {
      showStatus(container, error.message || 'Die Linkliste konnte nicht geladen werden.', true);
    } finally {
      loading.delete(container);
    }
  }

  async function uploadIcon(container, row, input) {
    const file = input.files?.[0];
    if (!file) return;
    const button = row.querySelector('[data-action="upload-link-icon"]');
    if (button) button.disabled = true;
    showStatus(container, 'Symbol wird hochgeladen …');
    const data = new FormData();
    data.append('file', file);
    const token = container.dataset.csrf ||
      document.querySelector('input[name="__RequestVerificationToken"]')?.value || '';
    if (token) data.append('__RequestVerificationToken', token);
    const headers = { 'X-Requested-With': 'XMLHttpRequest' };
    if (token) headers['X-CSRF-Token'] = token;
    try {
      const response = await fetch(`${container.dataset.baseUrl}/links/icon`, {
        method: 'POST',
        credentials: 'same-origin',
        headers,
        body: data,
      });
      if (!response.ok || response.redirected) {
        const text = await response.text();
        throw new Error(text.trim() || `HTTP ${response.status}`);
      }
      const payload = await response.json();
      if (typeof payload.icon !== 'string' || !payload.icon) throw new Error('Kein Symbol erhalten.');
      setIcon(row, payload.icon);
      closeRowPopovers(row);
      syncLinksJson(container);
      showStatus(container, 'Symbol hochgeladen. Speichere die Seite, um den Link zu übernehmen.');
    } catch (error) {
      showStatus(container, error.message || 'Das Symbol konnte nicht hochgeladen werden.', true);
    } finally {
      if (button) button.disabled = false;
      input.value = '';
    }
  }

  loadLinkSprite();
  document.querySelectorAll('.link-manager').forEach(load);
  document.addEventListener('htmx:afterSwap', event => {
    const target = event.detail?.target;
    if (!target) return;
    const managers = [];
    if (target.matches?.('.link-manager')) managers.push(target);
    if (target.querySelectorAll) target.querySelectorAll('.link-manager').forEach(item => managers.push(item));
    managers.forEach(container => {
      rowTemplates.delete(container);
      prepareContainer(container);
    });
    loadLinkSprite();
  });
  document.addEventListener('input', event => {
    const target = event.target;
    const container = target.closest?.('.link-manager');
    const row = target.closest?.('[data-link-id], [data-link-new]');
    if (!container) return;
    const packPicker = target.closest('[data-link-icon-pack-picker]');
    if (packPicker && target.matches('[data-icon-pack-search]')) {
      packPicker.dataset.shown = '120';
      ensureIconPackPicker(packPicker);
      return;
    }
    if (row && target.matches('[data-field="url"]')) updatePreview(row);
    syncLinksJson(container);
  });
  document.addEventListener('change', event => {
    const target = event.target;
    const container = target.closest?.('.link-manager');
    const row = target.closest?.('[data-link-id], [data-link-new]');
    if (!container) return;
    const packPicker = target.closest('[data-link-icon-pack-picker]');
    if (packPicker && target.matches('[data-icon-pack-source]')) {
      packPicker.dataset.shown = '120';
      ensureIconPackPicker(packPicker);
      return;
    }
    if (row && target.matches('[data-field="type"]')) {
      updateLinkType(row);
      syncLinksJson(container);
      return;
    }
    if (row && target.matches('[data-link-icon-file]')) {
      uploadIcon(container, row, target);
      return;
    }
    if (packPicker && target.matches('[data-icon-pack-style]')) {
      packPicker.dataset.shown = '120';
      ensureIconPackPicker(packPicker);
      return;
    }
    if (row && target.matches('[data-field="url"]')) updatePreview(row);
    syncLinksJson(container);
  });
  document.addEventListener('submit', event => {
    document.querySelectorAll('.link-manager').forEach(syncLinksJson);
  }, true);
  document.addEventListener('keydown', event => {
    if (event.key === 'Escape') closeAllPopovers();
  });
  document.addEventListener('click', event => {
    if (!(event.target instanceof Element)) return;
    const target = event.target;
    if (!target.closest('.link-symbol-popover-root, .link-status-control')) closeAllPopovers();
    const container = target.closest('.link-manager');
    if (!container) return;

    const add = target.closest('[data-action="add-link-row"]');
    if (add) {
      event.preventDefault();
      addNewRow(container);
      return;
    }

    const remove = target.closest('[data-action="delete-link"]');
    if (remove) {
      event.preventDefault();
      const row = remove.closest('[data-link-id], [data-link-new]');
      if (!row) return;
      const wasNew = row.hasAttribute('data-link-new');
      row.remove();
      if (!container.querySelector('[data-link-new]')) addNewRow(container);
      syncLinksJson(container);
      if (!wasNew) {
        showStatus(container, 'Der Link wird beim Speichern der gesamten Seite entfernt.');
      }
      return;
    }

    const symbolToggle = target.closest('[data-action="toggle-link-symbol-popover"]');
    if (symbolToggle) {
      event.preventDefault();
      const row = symbolToggle.closest('[data-link-id], [data-link-new]');
      if (row) toggleSymbolPopover(row);
      return;
    }

    const iconPack = target.closest('[data-action="choose-link-icon-pack"]');
    if (iconPack) {
      event.preventDefault();
      const row = iconPack.closest('[data-link-id], [data-link-new]');
      const picker = row?.querySelector('[data-link-icon-pack-picker]');
      if (picker) {
        picker.hidden = false;
        ensureIconPackPicker(picker);
      }
      return;
    }

    const more = target.closest('[data-action="more-icon-pack"]');
    if (more) {
      event.preventDefault();
      const picker = more.closest('[data-link-icon-pack-picker]');
      if (!picker) return;
      picker.dataset.shown = String(Number(picker.dataset.shown || 120) + 120);
      ensureIconPackPicker(picker);
      return;
    }

    const fontAwesomeChoice = target.closest('[data-fa-key]');
    if (fontAwesomeChoice) {
      event.preventDefault();
      const row = fontAwesomeChoice.closest('[data-link-id], [data-link-new]');
      if (!row) return;
      const style = fontAwesomeChoice.dataset.faStyle || 'solid';
      const key = fontAwesomeChoice.dataset.faKey || '';
      setIcon(row, `${fontAwesomePrefix}${style}:${key}`);
      closeRowPopovers(row);
      syncLinksJson(container);
      return;
    }

    const tablerChoice = target.closest('[data-tabler-icon]');
    if (tablerChoice) {
      event.preventDefault();
      const row = tablerChoice.closest('[data-link-id], [data-link-new]');
      if (!row) return;
      setIcon(row, `${tablerPrefix}${tablerChoice.dataset.tablerIcon || ''}`);
      closeRowPopovers(row);
      syncLinksJson(container);
      return;
    }

    const packChoice = target.closest('[data-pack-icon]');
    if (packChoice) {
      event.preventDefault();
      const row = packChoice.closest('[data-link-id], [data-link-new]');
      if (!row) return;
      setIcon(row, `${packPrefix}${packChoice.dataset.packIcon || ''}`);
      closeRowPopovers(row);
      syncLinksJson(container);
      return;
    }

    const upload = target.closest('[data-action="upload-link-icon"]');
    if (upload) {
      event.preventDefault();
      const row = upload.closest('[data-link-id], [data-link-new]');
      row?.querySelector('[data-link-icon-file]')?.click();
      closeRowPopovers(row);
      return;
    }

    const favicon = target.closest('[data-action="use-link-favicon"]');
    if (favicon) {
      event.preventDefault();
      const row = favicon.closest('[data-link-id], [data-link-new]');
      if (!row) return;
      const url = row.querySelector('[data-field="url"]')?.value || '';
      if (!url) {
        showStatus(container, 'Bitte zuerst eine Zieladresse eintragen.', true);
        return;
      }
      setIcon(row, faviconValue);
      closeRowPopovers(row);
      syncLinksJson(container);
      showStatus(container, 'Das Favicon der Zielseite wird beim Speichern der Seite übernommen.');
    }
  });
})();
