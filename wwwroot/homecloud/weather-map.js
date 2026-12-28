(() => {
  // The editor can contain more than one weather widget. Load the behaviour only once.
  if (window.homeCloudWeatherMapLoaded) return;
  window.homeCloudWeatherMapLoaded = true;

  const setups = new WeakMap();
  const reverseStates = new WeakMap();
  const reversePendingLabel = 'Ortsnamen wird ermittelt …';

  function number(value) {
    const parsed = Number.parseFloat(value);
    return Number.isFinite(parsed) ? parsed : null;
  }

  function validCoordinate(latitude, longitude) {
    return latitude !== null && longitude !== null &&
      latitude >= -90 && latitude <= 90 && longitude >= -180 && longitude <= 180;
  }

  function tokenFor(container) {
    const input = container.querySelector('.weather-csrf') ||
      container.querySelector('input[name="__RequestVerificationToken"]') ||
      document.querySelector('input[name="__RequestVerificationToken"]');
    return input ? input.value : '';
  }

  function showStatus(container, message, isError = false) {
    const status = container.querySelector('.weather-status');
    if (!status) return;
    status.textContent = message;
    status.classList.toggle('error', isError);
  }

  function updateMapLink(container, latitude, longitude) {
    const link = container.querySelector('.weather-map-link');
    if (link) {
      link.href = `https://www.openstreetmap.org/?mlat=${latitude}&mlon=${longitude}#map=12/${latitude}/${longitude}`;
    }
  }

  async function post(container, path, values, accept, signal) {
    const body = new URLSearchParams();
    Object.entries(values).forEach(([name, value]) => body.set(name, value ?? ''));

    const token = tokenFor(container);
    const headers = {
      'Content-Type': 'application/x-www-form-urlencoded; charset=UTF-8',
      'X-Requested-With': 'XMLHttpRequest',
      'Accept': accept,
    };
    if (token) {
      body.set('__RequestVerificationToken', token);
      headers['X-CSRF-Token'] = token;
    }

    const response = await fetch(path, {
      method: 'POST',
      credentials: 'same-origin',
      headers,
      body: body.toString(),
      signal,
    });
    if (!response.ok) {
      const message = await response.text();
      throw new Error(message || `HTTP ${response.status}`);
    }
    return response;
  }

  async function search(container) {
    if (!container) return;
    const input = container.querySelector('.weather-search-input');
    const button = container.querySelector('.weather-search-button');
    const query = input.value.trim();
    if (query.length < 2) {
      showStatus(container, 'Bitte einen Ort mit mindestens zwei Zeichen suchen.', true);
      input.focus();
      return;
    }

    button.disabled = true;
    showStatus(container, 'Ortsuche läuft …');
    try {
      const response = await post(container, '/cms-widget-config/weather/search', {
        contentItemId: container.dataset.contentItemId,
        query,
      }, 'text/html');
      container.querySelector('.weather-results').innerHTML = await response.text();
      showStatus(container, '');
    } catch (error) {
      showStatus(container, error.message || 'Die Ortsuche ist fehlgeschlagen.', true);
    } finally {
      button.disabled = false;
    }
  }

  async function save(container) {
    if (!container) return;
    const latitudeInput = container.querySelector('.weather-latitude');
    const longitudeInput = container.querySelector('.weather-longitude');
    const locationInput = container.querySelector('.weather-location');
    const button = container.querySelector('.weather-save-button');
    const latitude = number(latitudeInput.value);
    const longitude = number(longitudeInput.value);
    const location = locationInput.value.trim();

    if (!validCoordinate(latitude, longitude)) {
      showStatus(container, 'Breiten- und Längengrad müssen gültige Koordinaten sein.', true);
      return;
    }
    if (location.length > 200) {
      showStatus(container, 'Der Ortsname darf höchstens 200 Zeichen lang sein.', true);
      return;
    }

    button.disabled = true;
    showStatus(container, 'Ort wird gespeichert …');
    try {
      const response = await post(container, '/cms-widget-config/weather/place', {
        contentItemId: container.dataset.contentItemId,
        latitude: String(latitude),
        longitude: String(longitude),
        location,
      }, 'application/json');
      const result = await response.json();
      showStatus(container, result.message || 'Ort gespeichert.');
      const mapElement = container.querySelector('.weather-map');
      mapElement.dataset.latitude = String(latitude);
      mapElement.dataset.longitude = String(longitude);
    } catch (error) {
      showStatus(container, error.message || 'Der Ort konnte nicht gespeichert werden.', true);
    } finally {
      button.disabled = false;
    }
  }

  function cancelReverse(container) {
    const state = reverseStates.get(container);
    if (!state) return;
    if (state.timer) clearTimeout(state.timer);
    state.controller.abort();
    reverseStates.delete(container);
    const saveButton = container.querySelector('.weather-save-button');
    if (saveButton) saveButton.disabled = false;
  }

  function requestReverseLocation(container, latitude, longitude) {
    cancelReverse(container);
    const controller = new AbortController();
    const state = { controller, timer: null };
    reverseStates.set(container, state);

    const locationInput = container.querySelector('.weather-location');
    const saveButton = container.querySelector('.weather-save-button');
    const coordinateFallback = `${latitude}, ${longitude}`;
    locationInput.value = reversePendingLabel;
    if (saveButton) saveButton.disabled = true;
    showStatus(container, 'Ort wird ermittelt …');

    // Debounce map clicks and ignore stale responses after another selection.
    state.timer = setTimeout(async () => {
      try {
        const response = await post(container, '/cms-widget-config/weather/reverse', {
          latitude: String(latitude),
          longitude: String(longitude),
        }, 'application/json', controller.signal);
        const result = await response.json();
        if (reverseStates.get(container) !== state) return;
        locationInput.value = result.location || coordinateFallback;
        showStatus(container, result.location
          ? ''
          : 'Kein Ortsname gefunden; Koordinaten wurden übernommen.', !result.location);
      } catch (error) {
        if (error.name === 'AbortError' || reverseStates.get(container) !== state) return;
        locationInput.value = coordinateFallback;
        showStatus(container, 'Ort konnte nicht ermittelt werden. Koordinaten wurden übernommen.', true);
      } finally {
        if (reverseStates.get(container) === state) {
          reverseStates.delete(container);
          if (saveButton) saveButton.disabled = false;
        }
      }
    }, 500);
  }

  function setup(container) {
    const mapElement = container.querySelector('.weather-map');
    if (!mapElement || container.dataset.weatherMapInitialized === 'true') return;
    if (typeof L === 'undefined') {
      showStatus(container, 'Die Karte konnte nicht geladen werden. Koordinaten können weiterhin manuell eingegeben werden.', true);
      return;
    }

    const latitudeInput = container.querySelector('.weather-latitude');
    const longitudeInput = container.querySelector('.weather-longitude');
    const locationInput = container.querySelector('.weather-location');
    const initialLatitude = number(mapElement.dataset.latitude);
    const initialLongitude = number(mapElement.dataset.longitude);
    const hasInitialPosition = validCoordinate(initialLatitude, initialLongitude);
    const center = hasInitialPosition
      ? [initialLatitude, initialLongitude]
      : [52.52, 13.405];

    const map = L.map(mapElement).setView(center, hasInitialPosition ? 12 : 5);
    L.tileLayer('https://tile.openstreetmap.org/{z}/{x}/{y}.png', {
      maxZoom: 19,
      // Orchard defaults to no-referrer; OSM requires an identifiable web referrer.
      // Send only the origin, not the editor URL or any query parameters.
      referrerPolicy: 'strict-origin-when-cross-origin',
      attribution: '&copy; <a href="https://www.openstreetmap.org/copyright">OpenStreetMap</a>-Mitwirkende',
    }).addTo(map);

    let marker = hasInitialPosition
      ? L.marker(center, { draggable: true }).addTo(map)
      : null;

    function select(latitude, longitude, location, moveMap = true, reverseLocation = false) {
      if (!validCoordinate(latitude, longitude)) return;
      cancelReverse(container);
      const point = L.latLng(latitude, longitude);
      if (moveMap) map.setView(point, Math.max(map.getZoom(), 12));
      if (marker) {
        marker.setLatLng(point);
      } else {
        marker = L.marker(point, { draggable: true }).addTo(map);
        marker.on('dragend', () => {
          const position = marker.getLatLng();
          select(position.lat, position.lng, '', false, true);
        });
      }

      latitudeInput.value = String(latitude);
      longitudeInput.value = String(longitude);
      locationInput.value = reverseLocation
        ? reversePendingLabel
        : location || `${latitude}, ${longitude}`;
      updateMapLink(container, latitude, longitude);
      showStatus(container, '');
      if (reverseLocation) requestReverseLocation(container, latitude, longitude);
    }

    if (marker) {
      marker.on('dragend', () => {
        const position = marker.getLatLng();
        select(position.lat, position.lng, '', false, true);
      });
    }

    map.on('click', event => {
      select(event.latlng.lat, event.latlng.lng, '', true, true);
    });
    [latitudeInput, longitudeInput].forEach(input => input.addEventListener('change', () => {
      const latitude = number(latitudeInput.value);
      const longitude = number(longitudeInput.value);
      if (validCoordinate(latitude, longitude)) {
        select(latitude, longitude, locationInput.value);
      }
    }));
    locationInput.addEventListener('input', () => cancelReverse(container));
    container.closest('form')?.addEventListener('submit', event => {
      if (!reverseStates.has(container)) return;
      event.preventDefault();
      event.stopImmediatePropagation();
      showStatus(container, 'Bitte auf den Ortsnamen warten …', true);
    }, true);
    map.whenReady(() => map.invalidateSize());
    container.dataset.weatherMapInitialized = 'true';
    setups.set(container, select);
  }

  document.querySelectorAll('.weather-config').forEach(setup);

  document.addEventListener('click', event => {
    if (!(event.target instanceof Element)) return;
    const searchButton = event.target.closest('.weather-search-button');
    if (searchButton) {
      event.preventDefault();
      search(searchButton.closest('.weather-config'));
      return;
    }

    const saveButton = event.target.closest('.weather-save-button');
    if (saveButton) {
      event.preventDefault();
      save(saveButton.closest('.weather-config'));
      return;
    }

    const choice = event.target.closest('.weather-place-choice button');
    if (!choice) return;
    event.preventDefault();
    const container = choice.closest('.weather-config');
    const select = setups.get(container);
    if (select) {
      select(
        number(choice.dataset.latitude),
        number(choice.dataset.longitude),
        choice.dataset.location || '',
      );
    } else {
      showStatus(container, 'Die Karte ist nicht verfügbar. Bitte Koordinaten manuell eingeben.', true);
    }
  });

  document.addEventListener('keydown', event => {
    if (event.key !== 'Enter' || !(event.target instanceof Element)) return;
    const input = event.target.closest('.weather-search-input');
    if (!input) return;
    event.preventDefault();
    search(input.closest('.weather-config'));
  });
})();
