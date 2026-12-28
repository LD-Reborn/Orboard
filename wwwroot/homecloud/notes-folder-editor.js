(() => {
  if (window.homeCloudNotesFolderEditorLoaded) return;
  window.homeCloudNotesFolderEditorLoaded = true;

  function update(editor) {
    const select = editor.querySelector('[data-folder-selection]');
    const fields = editor.querySelector('[data-new-folder-fields]');
    if (!select || !fields) return;
    const newFolderValue = editor.dataset.newFolderValue || 'new';
    fields.hidden = select.value !== newFolderValue;
  }

  function initialize(root) {
    if (root.matches?.('[data-notes-folder-editor]')) update(root);
    root.querySelectorAll?.('[data-notes-folder-editor]').forEach(update);
  }

  initialize(document);

  document.addEventListener('change', event => {
    const editor = event.target.closest?.('[data-notes-folder-editor]');
    if (editor) update(editor);
  });

  document.addEventListener('htmx:afterSwap', event => {
    const target = event.detail?.target;
    if (target) initialize(target);
    initialize(document);
  });
})();
