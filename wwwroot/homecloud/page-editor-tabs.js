// Tabs für den Orchard-Page-Editor: Inhalt und Einstellungen.
(() => {
  function initialize() {
    const form = [...document.querySelectorAll('form.no-multisubmit')].find(candidate =>
      candidate.querySelector('.content-part-wrapper-flow-part') &&
      candidate.querySelector('[data-page-settings]'));
    if (!form || form.dataset.pageTabsInitialized === 'true') return;
    const flow = form.querySelector('.content-part-wrapper-flow-part');
    const settings = form.querySelector('[data-page-settings]');
    if (!flow || !settings) return;

    const parts = form.querySelector('.edit-item-parts');
    if (!parts) return;
    form.dataset.pageTabsInitialized = 'true';

    const tabs = document.createElement('div');
    tabs.className = 'page-editor-tabs';
    tabs.setAttribute('role', 'tablist');
    tabs.setAttribute('aria-label', 'Seiteneditor');

    const contentTab = document.createElement('button');
    contentTab.type = 'button';
    contentTab.className = 'page-editor-tab active';
    contentTab.id = 'page-editor-tab-content';
    contentTab.dataset.tab = 'content';
    contentTab.setAttribute('role', 'tab');
    contentTab.setAttribute('aria-selected', 'true');
    contentTab.setAttribute('aria-controls', 'page-editor-panel-content');
    contentTab.textContent = 'Inhalt';

    const settingsTab = document.createElement('button');
    settingsTab.type = 'button';
    settingsTab.className = 'page-editor-tab';
    settingsTab.id = 'page-editor-tab-settings';
    settingsTab.dataset.tab = 'settings';
    settingsTab.setAttribute('role', 'tab');
    settingsTab.setAttribute('aria-selected', 'false');
    settingsTab.setAttribute('aria-controls', 'page-editor-panel-settings');
    settingsTab.textContent = 'Einstellungen';

    tabs.append(contentTab, settingsTab);

    const contentPanel = document.createElement('div');
    contentPanel.className = 'page-editor-tab-panel active';
    contentPanel.id = 'page-editor-panel-content';
    contentPanel.dataset.panel = 'content';
    contentPanel.setAttribute('role', 'tabpanel');
    contentPanel.setAttribute('aria-labelledby', contentTab.id);

    const settingsPanel = document.createElement('div');
    settingsPanel.className = 'page-editor-tab-panel';
    settingsPanel.id = 'page-editor-panel-settings';
    settingsPanel.dataset.panel = 'settings';
    settingsPanel.setAttribute('role', 'tabpanel');
    settingsPanel.setAttribute('aria-labelledby', settingsTab.id);
    settingsPanel.hidden = true;

    const title = form.querySelector('.content-part-wrapper-title-part');
    const autoroute = form.querySelector('.content-part-wrapper-autoroute-part');
    if (title) settingsPanel.appendChild(title);
    if (autoroute) settingsPanel.appendChild(autoroute);
    settingsPanel.appendChild(settings);

    parts.insertBefore(tabs, parts.firstChild);
    parts.insertBefore(contentPanel, tabs.nextSibling);
    parts.insertBefore(settingsPanel, contentPanel.nextSibling);
    contentPanel.appendChild(flow);

    function activate(name) {
      for (const tab of [contentTab, settingsTab]) {
        const selected = tab.dataset.tab === name;
        tab.classList.toggle('active', selected);
        tab.setAttribute('aria-selected', String(selected));
        tab.tabIndex = selected ? 0 : -1;
      }
      contentPanel.hidden = name !== 'content';
      settingsPanel.hidden = name !== 'settings';
      contentPanel.classList.toggle('active', name === 'content');
      settingsPanel.classList.toggle('active', name === 'settings');
    }

    contentTab.addEventListener('click', () => activate('content'));
    settingsTab.addEventListener('click', () => activate('settings'));
    tabs.addEventListener('keydown', event => {
      if (event.key !== 'ArrowLeft' && event.key !== 'ArrowRight') return;
      event.preventDefault();
      const next = document.activeElement === contentTab ? settingsTab : contentTab;
      next.focus();
      activate(next.dataset.tab);
    });
    activate('content');
  }

  if (document.readyState === 'loading') {
    document.addEventListener('DOMContentLoaded', initialize, { once: true });
  } else {
    initialize();
  }
})();
