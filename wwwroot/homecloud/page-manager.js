// Bestätigungsdialog für das Löschen von Seiten und Ordnern.
(() => {
  const modal = document.getElementById('page-delete-modal');
  if (!modal) return;
  const message = modal.querySelector('#page-delete-modal-message');
  let pendingForm = null;

  function close() {
    pendingForm = null;
    if (modal.open) modal.close();
  }

  modal.querySelector('[data-page-delete-cancel]')?.addEventListener('click', close);
  modal.querySelector('[data-page-delete-confirm]')?.addEventListener('click', () => {
    const form = pendingForm;
    if (!form) return;
    close();
    form.dataset.confirmed = 'true';
    form.requestSubmit();
  });
  modal.addEventListener('cancel', event => {
    event.preventDefault();
    close();
  });
  modal.addEventListener('click', event => {
    if (event.target === modal) close();
  });

  document.addEventListener('submit', event => {
    const form = event.target.closest('form[data-page-delete]');
    if (!form || form.dataset.confirmed === 'true') return;
    event.preventDefault();
    event.stopImmediatePropagation();
    pendingForm = form;
    const title = form.closest('.page-manager-item')?.querySelector('strong')?.textContent.trim();
    message.textContent = title
      ? `„${title}“ einschließlich aller Unterelemente endgültig löschen?`
      : 'Seite oder Ordner einschließlich aller Unterelemente endgültig löschen?';
    if (!modal.open) modal.showModal();
    modal.querySelector('[data-page-delete-cancel]')?.focus();
  }, true);
})();
