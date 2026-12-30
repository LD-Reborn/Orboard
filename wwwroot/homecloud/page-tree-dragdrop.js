// Drag-and-drop für den ContentTree in den Seiteneinstellungen und im Admin-Baum.
(() => {
  let dragged = null;

  function containerFor(node) {
    return node.closest('[data-page-settings]') ||
      node.closest('[data-page-tree-admin]') ||
      node.closest('[data-page-tree-picker]');
  }

  function rootListFor(container) {
    if (container.matches('[data-page-tree-picker]')) return container;
    return container.querySelector('[data-page-tree-picker], .page-nav-list');
  }

  function isSettingsContainer(container) {
    return container.hasAttribute('data-page-settings') ||
      container.matches('[data-page-tree-picker]');
  }

  function parentForList(list, container) {
    if (list === rootListFor(container)) return '';
    const parent = list.parentElement?.closest('[data-content-item-id]');
    return parent?.dataset.contentItemId || '';
  }

  function dropTargetFor(target, container, event) {
    const settings = isSettingsContainer(container);
    const node = target.closest('[data-content-item-id][draggable="true"]');
    if (node && container.contains(node)) {
      if (!settings && dragged?.node === node) return null;

      // Ordner-Symbol oder Alt-Taste = darin ablegen;
      // linker/rechter Rand = vor/nach dem Ziel eintragen.
      const folderDrop = node.dataset.isFolder === 'true' &&
        (target.closest('[data-drop-into="true"], .page-nav-folder-icon, .page-tree-picker-folder-icon') || event.altKey);
      if (folderDrop) {
        return {
          element: node,
          parentId: node.dataset.contentItemId,
          targetContentItemId: node.dataset.contentItemId,
          placement: 'into',
        };
      }

      const row = node.querySelector(':scope > .page-nav-row') ||
        node.querySelector(':scope > .page-tree-picker-title') || node;
      const rect = row.getBoundingClientRect();
      const after = event.clientX > rect.left + rect.width / 2;
      return {
        element: node,
        parentId: node.dataset.parentContentItemId || '',
        targetContentItemId: node.dataset.contentItemId,
        placement: after ? 'after' : 'before',
      };
    }

    const list = target.closest('ul.page-nav-list, [data-page-tree-picker]');
    if (list && container.contains(list)) {
      return {
        element: list,
        parentId: parentForList(list, container),
        targetContentItemId: '',
        placement: 'append',
      };
    }

    if (target === container) {
      return {
        element: container,
        parentId: '',
        targetContentItemId: '',
        placement: 'append',
      };
    }
    return null;
  }

  function currentPageIdFor(container, sourceId) {
    if (!isSettingsContainer(container)) return sourceId;
    const settings = container.closest('[data-page-settings]');
    return settings?.dataset.pageId || container.dataset.pageId || '';
  }

  function updateEditorTree(container, html, currentPageId) {
    const updatedDocument = new DOMParser().parseFromString(html, 'text/html');
    const updatedRoot = updatedDocument.querySelector('[data-page-tree-admin] > .page-nav-list');
    const currentRoot = container.querySelector('.page-tree-admin-tree > .page-nav-list');
    if (!updatedRoot || !currentRoot) {
      throw new Error('Der aktualisierte Baum konnte nicht gelesen werden.');
    }
    currentRoot.replaceWith(document.importNode(updatedRoot, true));

    const parentInput = container.querySelector('[data-page-parent-input]');
    const positionInput = container.querySelector('[data-page-position-input]');
    const placementInput = container.querySelector('[data-page-placement-input]');
    const currentNode = currentPageId
      ? container.querySelector(`[data-content-item-id="${currentPageId}"]`)
      : null;
    if (currentNode) {
      if (parentInput) parentInput.value = currentNode.dataset.parentContentItemId || '';
      if (positionInput) positionInput.value = currentNode.dataset.position || '0';
    }
    // Der Move wurde bereits direkt gespeichert. Ein späteres Publish darf
    // die aktuell bearbeitete Seite nicht noch einmal verschieben.
    if (placementInput) placementInput.value = 'false';
    const status = container.querySelector('[data-page-tree-status]');
    if (status) status.textContent = 'Baum aktualisiert.';
  }

  function clearTargets() {
    document.querySelectorAll('.is-drop-target').forEach(element => {
      element.classList.remove('is-drop-target');
      element.removeAttribute('data-drop-placement');
    });
  }

  function finish() {
    if (dragged?.node) dragged.node.classList.remove('is-dragging');
    dragged = null;
    clearTargets();
  }

  function showError(container, message) {
    let box = container.querySelector('.page-tree-drag-error');
    if (!box) {
      box = document.createElement('p');
      box.className = 'error page-tree-drag-error';
      box.setAttribute('role', 'alert');
      container.prepend(box);
    }
    box.textContent = message;
  }

  document.addEventListener('dragstart', event => {
    const node = event.target.closest('[data-content-item-id][draggable="true"]');
    if (!node) return;
    const container = containerFor(node);
    if (!container) return;
    dragged = { node, container };
    node.classList.add('is-dragging');
    event.dataTransfer.effectAllowed = 'move';
    event.dataTransfer.setData('text/plain', node.dataset.contentItemId);
  });

  document.addEventListener('dragend', finish);

  document.addEventListener('dragover', event => {
    if (!dragged) return;
    const target = dropTargetFor(event.target, dragged.container, event);
    if (!target || !dragged.container.contains(target.element)) return;
    event.preventDefault();
    event.dataTransfer.dropEffect = 'move';
    clearTargets();
    target.element.classList.add('is-drop-target');
    target.element.dataset.dropPlacement = target.placement;
  });

  document.addEventListener('drop', async event => {
    if (!dragged) return;
    const target = dropTargetFor(event.target, dragged.container, event);
    if (!target || !dragged.container.contains(target.element)) return;
    event.preventDefault();
    const source = dragged.node;
    const container = dragged.container;
    const sourceId = source.dataset.contentItemId;
    const currentPageId = currentPageIdFor(container, sourceId);
    const parentId = target.parentId;
    const targetId = target.targetContentItemId;
    const placement = target.placement;
    const isAdmin = container.hasAttribute('data-page-tree-admin');

    if (targetId === sourceId || (placement === 'into' && parentId === sourceId)) {
      showError(container, 'Eine Seite kann nicht sich selbst oder einem Unterelement untergeordnet werden.');
      finish();
      return;
    }

    const csrf = isAdmin
      ? container.dataset.csrf || ''
      : container.closest('form')?.querySelector('input[name="__RequestVerificationToken"]')?.value || '';
    if (!csrf) {
      showError(container, 'Das CSRF-Token für das Verschieben fehlt.');
      finish();
      return;
    }

    const body = new URLSearchParams({
      parentContentItemId: parentId,
      position: '0',
      targetContentItemId: targetId,
      placement: placement,
      baseVersion: source.dataset.baseVersion || '',
      __RequestVerificationToken: csrf,
    });
    try {
      const response = await fetch(`/Admin/Pages/move/${sourceId}`, {
        method: 'POST',
        credentials: 'same-origin',
        headers: { 'Content-Type': 'application/x-www-form-urlencoded; charset=UTF-8' },
        body: body.toString(),
      });
      const responseText = await response.text();
      if (!response.ok) {
        throw new Error(responseText.trim() || `HTTP ${response.status}`);
      }
      if (isAdmin) {
        window.location.reload();
        return;
      }

      finish();
      updateEditorTree(container, responseText, currentPageId);
      return;
    } catch (error) {
      showError(container, error.message || 'Das Platzieren ist fehlgeschlagen.');
      finish();
    }
  });
})();
