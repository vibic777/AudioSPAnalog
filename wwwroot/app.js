(() => {
  'use strict';

  const $ = id => document.getElementById(id);
  const form = $('settings-form');
  const fieldsets = ['source-fields', 'signal-fields', 'encoding-fields'].map($);
  const levelHistory = [];
  const HISTORY_POINTS = 20;
  const state = {
    token: '',
    settings: null,
    settingsReady: false,
    dirty: false,
    connected: false,
    running: false,
    recording: false,
    busy: false,
    busyAction: '',
    archiveSignature: '',
    archiveBusy: false,
    archiveLoaded: false,
    lastArchive: 0,
    offlineReported: false,
    lastProblem: ''
  };

  const MODE_HELP = {
    clips: 'Новый файл на каждый сигнал; закрывается после заданной паузы.',
    continuous: 'Один общий файл; длинные паузы удаляются, короткий хвост сохраняется.',
    interval: 'Запись начинается по сигналу, тишина сохраняется, файлы делятся по максимальной длине.'
  };
  const PLATFORM_NAMES = { Windows: 'Windows', Linux: 'Linux', macOS: 'macOS' };

  class ApiError extends Error {
    constructor(message, status) {
      super(message);
      this.name = 'ApiError';
      this.status = status;
    }
  }

  function timeout(ms) {
    return typeof AbortSignal.timeout === 'function' ? AbortSignal.timeout(ms) : undefined;
  }

  async function api(path, options = {}) {
    const method = options.method || 'GET';
    const headers = { Accept: 'application/json' };
    if (options.body !== undefined) headers['Content-Type'] = 'application/json';
    if (state.token && method !== 'GET' && method !== 'HEAD') headers['X-AudioSP-Token'] = state.token;
    const response = await fetch(path, {
      method,
      headers,
      body: options.body === undefined ? undefined : JSON.stringify(options.body),
      cache: 'no-store',
      signal: options.signal || timeout(10000)
    });
    const text = await response.text();
    let data = null;
    if (text) {
      try { data = JSON.parse(text); } catch { data = text; }
    }
    if (!response.ok) {
      const message = data && typeof data === 'object' && data.error
        ? data.error
        : typeof data === 'string' && data.trim()
          ? data.trim()
          : `Сервис ответил ошибкой ${response.status}.`;
      throw new ApiError(message, response.status);
    }
    return data;
  }

  function reportError(message) {
    if (!message) return;
    const list = $('error-list');
    for (const item of list.children) {
      if (item.dataset.message === message) return;
    }
    const item = document.createElement('li');
    item.className = 'error-item';
    item.dataset.message = message;
    const text = document.createElement('p');
    text.textContent = message;
    const dismiss = document.createElement('button');
    dismiss.type = 'button';
    dismiss.className = 'error-dismiss';
    dismiss.setAttribute('aria-label', 'Скрыть сообщение');
    dismiss.textContent = '×';
    dismiss.addEventListener('click', () => {
      item.remove();
      if (!list.children.length) $('errors').hidden = true;
    });
    item.append(text, dismiss);
    list.append(item);
    while (list.children.length > 5) list.firstElementChild.remove();
    $('errors').hidden = false;
  }

  function clearErrors() {
    $('error-list').replaceChildren();
    $('errors').hidden = true;
  }

  function plural(count, forms) {
    const mod10 = count % 10;
    const mod100 = count % 100;
    if (mod10 === 1 && mod100 !== 11) return forms[0];
    if (mod10 >= 2 && mod10 <= 4 && (mod100 < 12 || mod100 > 14)) return forms[1];
    return forms[2];
  }

  function formatDb(value) {
    if (!Number.isFinite(value) || value <= -99.9) return '−∞';
    return value.toFixed(1).replace('-', '−');
  }

  function formatBytes(bytes) {
    if (!Number.isFinite(bytes) || bytes <= 0) return '0 Б';
    const units = ['Б', 'КБ', 'МБ', 'ГБ'];
    let value = bytes;
    let index = 0;
    while (value >= 1024 && index < units.length - 1) { value /= 1024; index++; }
    return `${value.toFixed(index === 0 || value >= 10 ? 0 : 1)} ${units[index]}`;
  }

  function formatDate(value) {
    const date = new Date(value);
    if (Number.isNaN(date.getTime())) return '';
    return new Intl.DateTimeFormat('ru-RU', { dateStyle: 'short', timeStyle: 'medium' }).format(date);
  }

  function baseName(path) {
    return path ? path.split(/[\\/]/).pop() : '';
  }

  function deviceLabel(text) {
    return state.running ? `${text} · запись идёт` : text;
  }

  function settingsFromForm() {
    return {
      deviceId: $('device').value,
      outputFolder: $('folder').value,
      format: $('format').value,
      sampleRate: Number($('sample-rate').value),
      bits: 16,
      mp3BitrateKbps: Number($('bitrate').value),
      thresholdDb: Number($('threshold').value),
      silenceSeconds: Number($('silence').value),
      maxFileMinutes: Number($('maxmin').value),
      preRollMs: Number($('preroll').value),
      mode: $('mode').value
    };
  }

  function settingsEqual(a, b) {
    if (!a || !b) return false;
    return ['deviceId', 'outputFolder', 'format', 'sampleRate', 'bits', 'mp3BitrateKbps',
      'thresholdDb', 'silenceSeconds', 'maxFileMinutes', 'preRollMs', 'mode']
      .every(key => String(a[key] ?? '') === String(b[key] ?? ''));
  }

  function updateDirty() {
    state.dirty = state.settingsReady && state.settings !== null && !settingsEqual(settingsFromForm(), state.settings);
    const indicator = $('settings-state');
    indicator.classList.toggle('is-dirty', state.dirty);
    if (!state.connected) indicator.textContent = 'Нет связи с сервисом';
    else if (!state.settingsReady) indicator.textContent = 'Загрузка настроек…';
    else if (state.running) indicator.textContent = 'Запись идёт — настройки недоступны';
    else if (state.dirty) indicator.textContent = 'Есть несохранённые изменения';
    else indicator.textContent = 'Настройки сохранены';
    updateControls();
  }

  function updateControls() {
    const locked = !state.connected || !state.settingsReady || state.busy;
    for (const fieldset of fieldsets) fieldset.disabled = locked || state.running;
    $('refresh-devices').disabled = locked || state.running;
    $('save').disabled = locked || state.running;
    $('reset-settings').disabled = locked || state.running || !state.dirty;
    $('start').disabled = locked || state.running;
    $('stop').disabled = locked || !state.running;
    $('refresh-archive').disabled = state.archiveBusy;
    $('start-label').textContent = state.busy
      ? (state.busyAction === 'start' ? 'Запуск…' : 'Подождите…')
      : state.running ? 'Запись идёт' : 'Начать запись';
    $('stop-label').textContent = state.busy && state.busyAction === 'stop' ? 'Остановка…' : 'Остановить';
  }

  function fillForm(settings) {
    $('folder').value = settings.outputFolder ?? '';
    $('maxmin').value = settings.maxFileMinutes ?? 0;
    $('mode').value = settings.mode ?? 'clips';
    $('threshold').value = settings.thresholdDb ?? -38;
    $('threshold-range').value = settings.thresholdDb ?? -38;
    $('silence').value = settings.silenceSeconds ?? 2;
    $('preroll').value = settings.preRollMs ?? 300;
    $('format').value = settings.format ?? 'WAV';
    const hasRate = Array.from($('sample-rate').options).some(option => Number(option.value) === settings.sampleRate);
    if (hasRate) $('sample-rate').value = String(settings.sampleRate);
    $('bits').value = '16 бит';
    $('bitrate').value = settings.mp3BitrateKbps ?? 64;
    if (settings.deviceId) {
      $('device').value = settings.deviceId;
      if ($('device').value !== settings.deviceId) {
        const missing = document.createElement('option');
        missing.value = settings.deviceId;
        missing.textContent = `${settings.deviceId} · недоступно`;
        $('device').append(missing);
        $('device').value = settings.deviceId;
      }
    }
    updateFormat();
    updateThreshold();
    updateModeHelp();
    updateDirty();
  }

  function updateThreshold() {
    const raw = Number($('threshold').value);
    const value = Number.isFinite(raw) ? Math.min(0, Math.max(-100, raw)) : -100;
    $('threshold-range').value = String(value);
    $('threshold-label').textContent = `Порог: ${formatDb(value)} dB`;
    const marker = $('threshold-marker');
    marker.hidden = !state.settingsReady;
    marker.style.left = `${((value + 100) / 100) * 100}%`;
    updateDirty();
  }

  function updateFormat() {
    const mp3 = $('format').value === 'MP3';
    $('bitrate-field').hidden = !mp3;
    $('bits-field').hidden = false;
    $('format-help').textContent = mp3
      ? 'MP3 кодируется после завершения файла. При сбое WAV сохраняется.'
      : 'WAV PCM 16 бит, без сжатия.';
    updateDirty();
  }

  function updateModeHelp() {
    $('mode-help').textContent = MODE_HELP[$('mode').value] || MODE_HELP.clips;
  }

  function setConnection(online, message) {
    state.connected = online;
    const badge = $('connection');
    badge.className = 'badge ' + (online ? 'online' : 'offline');
    $('connection-text').textContent = message;
    $('reconnect').hidden = online;
    if (!online) {
      state.running = false;
      state.recording = false;
      levelHistory.length = 0;
      drawWave();
    }
    updateDirty();
  }

  function applyStatus(status) {
    const wasRunning = state.running;
    state.running = Boolean(status && status.running);
    state.recording = Boolean(status && status.recording);
    const db = status && Number.isFinite(status.levelDb) ? status.levelDb : -100;

    $('console').classList.toggle('is-recording', state.recording);
    const recordingBadge = $('recording-state');
    recordingBadge.className = 'badge ' + (state.recording ? 'recording' : state.running ? 'waiting' : '');
    $('recording-text').textContent = !state.running
      ? (status && status.message === 'Остановлено' ? 'Остановлено' : 'Не записывает')
      : state.recording ? 'Идёт запись' : 'Ожидание сигнала';

    $('status-message').textContent = status && status.message ? status.message : 'Состояние неизвестно';
    $('transport-help').textContent = state.running
      ? 'Запись выполняет сервис; вкладку можно закрыть.'
      : 'Запуск доступен после подключения.';
    $('clips').textContent = String(status && Number.isFinite(status.clipsSaved) ? status.clipsSaved : 0);
    $('file').textContent = status && status.currentFile ? baseName(status.currentFile) : 'Нет активного файла';

    if (state.running) {
      levelHistory.push(Math.min(0, Math.max(-100, db)));
      while (levelHistory.length > HISTORY_POINTS) levelHistory.shift();
      $('db').textContent = formatDb(db);
      $('bar').style.transform = `scaleX(${Math.min(1, Math.max(0, (db + 100) / 100))})`;
      $('level-meter').setAttribute('aria-valuenow', String(Math.round(db * 10) / 10));
      $('level-meter').setAttribute('aria-valuetext', `${db.toFixed(1)} dB`);
      $('signal-hint').textContent = state.recording ? 'Сигнал выше порога' : 'Ниже порога';
      $('wave-empty').textContent = levelHistory.length ? '' : 'Сигнал появится здесь';
    } else {
      levelHistory.length = 0;
      $('db').textContent = '—';
      $('bar').style.transform = 'scaleX(0)';
      $('level-meter').setAttribute('aria-valuenow', '-100');
      $('level-meter').setAttribute('aria-valuetext', 'Запись не запущена');
      $('signal-hint').textContent = 'Сервис не пишет';
      $('wave-empty').textContent = 'Здесь появится ваш сигнал';
    }
    drawWave();
    const message = status && typeof status.message === 'string' ? status.message : '';
    if (message.startsWith('Захват прерван')) {
      if (state.lastProblem !== message) {
        reportError(message);
        state.lastProblem = message;
      }
    } else if (state.running) {
      state.lastProblem = '';
    }
    if (wasRunning && !state.running) refreshArchive(true);
    updateDirty();
  }

  function updatePlatform(platform) {
    $('platform').textContent = `Локальная консоль · ${PLATFORM_NAMES[platform] || platform || 'сервис'}`;
  }

  async function refreshDevices(quiet) {
    const select = $('device');
    const wanted = select.value || (state.settings && state.settings.deviceId) || '';
    const count = $('device-count');
    if (!quiet) count.textContent = 'Обновление…';
    try {
      const devices = await api('/api/devices');
      if (!Array.isArray(devices) || devices.length === 0) {
        select.replaceChildren();
        const option = document.createElement('option');
        option.textContent = 'Устройства не найдены';
        option.value = '';
        select.append(option);
        count.textContent = '0 устройств';
        return;
      }
      select.replaceChildren();
      for (const device of devices) {
        const option = document.createElement('option');
        option.value = device.id;
        option.textContent = deviceLabel(device.name || device.id);
        select.append(option);
      }
      const saved = (state.settings && state.settings.deviceId) || wanted;
      if (saved && devices.some(device => device.id === saved)) select.value = saved;
      else select.selectedIndex = 0;
      count.textContent = `${devices.length} ${plural(devices.length, ['устройство', 'устройства', 'устройств'])}`;
      updateDirty();
    } catch (error) {
      count.textContent = 'Не удалось получить список';
      if (!quiet) reportError(error.message);
    }
  }

  async function saveSettings(notify) {
    const saved = await api('/api/settings', { method: 'PUT', body: settingsFromForm() });
    state.settings = saved;
    fillForm(saved);
    updateDirty();
    if (notify) $('settings-state').textContent = 'Настройки сохранены';
    return saved;
  }

  async function loadInitialStatus(data) {
    state.token = data.token;
    updatePlatform(data.platform);
    if (!state.settingsReady) {
      state.settings = data.settings;
      state.settingsReady = true;
      $('settings-help').textContent = 'Изменения вступят в силу после сохранения. Во время записи настройки заблокированы.';
      fillForm(data.settings);
      await refreshDevices(true);
      if (data.settings && data.settings.deviceId) {
        $('device').value = data.settings.deviceId;
      } else if ($('device').value) {
        // The server resolves an empty device id to the first available input.
        state.settings = { ...state.settings, deviceId: $('device').value };
      }
      updateDirty();
    }
    applyStatus(data.status);
    setConnection(true, 'Подключено');
    $('reconnect').hidden = true;
    state.offlineReported = false;
    if (!state.archiveLoaded) refreshArchive(true);
  }

  function handleOffline(error) {
    if (state.connected || !state.offlineReported) {
      setConnection(false, 'Нет связи');
      $('status-message').textContent = 'Нет связи с сервисом. Проверьте, что приложение запущено.';
      $('recording-text').textContent = 'Состояние неизвестно';
      $('recording-state').className = 'badge offline';
      if (!state.offlineReported) {
        reportError('Нет связи с локальным сервисом. Проверьте, что приложение запущено на этом компьютере.');
        state.offlineReported = true;
      }
    }
    updateDirty();
    return error;
  }

  let pollTimer = 0;
  let polling = false;
  let pollInFlight = false;
  let bootstrapping = false;

  async function poll() {
    clearTimeout(pollTimer);
    if (!polling || pollInFlight) return;
    pollInFlight = true;
    try {
      const data = await api('/api/status', { signal: timeout(4000) });
      await loadInitialStatus(data);
    } catch (error) {
      handleOffline(error);
    } finally {
      pollInFlight = false;
      if (polling) pollTimer = setTimeout(poll, state.connected ? 500 : 1500);
    }
  }

  async function bootstrap() {
    if (bootstrapping) return;
    bootstrapping = true;
    $('reconnect').hidden = true;
    $('connection').className = 'badge';
    $('connection-text').textContent = 'Подключение…';
    try {
      const data = await api('/api/status');
      await loadInitialStatus(data);
      polling = true;
      clearTimeout(pollTimer);
      pollTimer = setTimeout(poll, 500);
      if (!state.archiveLoaded) await refreshArchive(true);
    } catch (error) {
      handleOffline(error);
      polling = true;
      clearTimeout(pollTimer);
      pollTimer = setTimeout(poll, 1500);
    } finally {
      bootstrapping = false;
      updateControls();
    }
  }

  async function withBusy(action, run) {
    if (state.busy) return;
    state.busy = true;
    state.busyAction = action;
    updateControls();
    try {
      await run();
      clearErrors();
    } catch (error) {
      reportError(error.message);
    } finally {
      state.busy = false;
      state.busyAction = '';
      updateControls();
    }
  }

  function buildRecording(file) {
    const item = document.createElement('li');
    item.className = 'recording-row';
    const info = document.createElement('div');
    info.className = 'recording-info';
    const name = document.createElement('div');
    name.className = 'recording-name';
    name.textContent = file.name;
    const meta = document.createElement('div');
    meta.className = 'recording-meta';
    const type = document.createElement('span');
    type.className = 'file-type';
    type.textContent = file.name.toLowerCase().endsWith('.mp3') ? 'MP3' : 'WAV';
    const date = document.createElement('span');
    date.textContent = formatDate(file.modifiedUtc);
    const size = document.createElement('span');
    size.textContent = formatBytes(file.size);
    meta.append(type, date, size);
    info.append(name, meta);

    const audioWrap = document.createElement('div');
    audioWrap.className = 'audio-wrap';
    const audio = document.createElement('audio');
    audio.controls = true;
    audio.preload = 'none';
    audio.src = file.url;
    audio.setAttribute('aria-label', `Воспроизвести ${file.name}`);
    audio.addEventListener('error', () => {
      if (audioWrap.querySelector('.player-help')) return;
      const hint = document.createElement('p');
      hint.className = 'player-help';
      hint.textContent = 'Браузер не воспроизводит этот файл. Скачайте его.';
      audioWrap.append(hint);
    }, { once: true });
    audioWrap.append(audio);

    const download = document.createElement('a');
    download.className = 'button button-quiet button-small download-link';
    download.href = file.url;
    download.download = file.name;
    download.textContent = 'Скачать';

    item.append(info, audioWrap, download);
    return item;
  }

  async function refreshArchive(force) {
    if (!state.connected || state.archiveBusy) return;
    state.archiveBusy = true;
    $('archive').setAttribute('aria-busy', 'true');
    updateControls();
    try {
      const data = await api('/api/recordings');
      const files = Array.isArray(data.files) ? data.files : [];
      const signature = files.map(file => `${file.name}:${file.size}:${file.modifiedUtc}`).join('|');
      state.lastArchive = Date.now();
      $('archive-updated').textContent = `Обновлено в ${new Date().toLocaleTimeString('ru-RU')}`;
      $('archive-truncated').hidden = !data.truncated;
      $('archive-count').textContent = String(files.length);
      const empty = $('archive-empty');
      empty.hidden = files.length > 0;
      if (!files.length) {
        $('archive-empty-title').textContent = 'Архив пуст';
        $('archive-empty-text').textContent = 'Завершённые записи появятся здесь автоматически.';
      }
      if (signature === state.archiveSignature && !force) return;
      const wasLoaded = state.archiveLoaded;
      state.archiveSignature = signature;
      state.archiveLoaded = true;
      const fragment = document.createDocumentFragment();
      for (const file of files) fragment.append(buildRecording(file));
      $('recordings').replaceChildren(fragment);
      if (wasLoaded && !force) {
        const announcement = $('archive-announcement');
        announcement.textContent = files.length
          ? `Архив обновлён: ${files.length} ${plural(files.length, ['файл', 'файла', 'файлов'])}.`
          : 'Архив пуст.';
        setTimeout(() => { announcement.textContent = ''; }, 4000);
      }
    } catch (error) {
      $('archive-updated').textContent = 'Не удалось обновить архив';
      if (error.status !== 403) reportError(error.message);
    } finally {
      state.archiveBusy = false;
      $('archive').setAttribute('aria-busy', 'false');
      updateControls();
    }
  }

  const canvas = $('waveform');
  function drawWave() {
    const width = canvas.clientWidth;
    const height = canvas.clientHeight;
    if (!width || !height) return;
    const ratio = window.devicePixelRatio || 1;
    if (canvas.width !== Math.round(width * ratio) || canvas.height !== Math.round(height * ratio)) {
      canvas.width = Math.round(width * ratio);
      canvas.height = Math.round(height * ratio);
    }
    const ctx = canvas.getContext('2d');
    if (!ctx) return;
    ctx.setTransform(ratio, 0, 0, ratio, 0, 0);
    ctx.clearRect(0, 0, width, height);
    if (!state.running || levelHistory.length < 2) {
      $('wave-empty').hidden = false;
      return;
    }
    $('wave-empty').hidden = true;
    const pad = 4;
    const usable = Math.max(1, height - pad * 2);
    const points = levelHistory.map((db, index) => ({
      x: (index / Math.max(1, levelHistory.length - 1)) * width,
      y: pad + (1 - (db + 100) / 100) * usable
    }));
    const gradient = ctx.createLinearGradient(0, pad, 0, height);
    gradient.addColorStop(0, 'rgba(100, 215, 187, .28)');
    gradient.addColorStop(1, 'rgba(100, 215, 187, .02)');
    ctx.beginPath();
    ctx.moveTo(points[0].x, height);
    for (const point of points) ctx.lineTo(point.x, point.y);
    ctx.lineTo(points[points.length - 1].x, height);
    ctx.closePath();
    ctx.fillStyle = gradient;
    ctx.fill();
    ctx.beginPath();
    points.forEach((point, index) => index === 0 ? ctx.moveTo(point.x, point.y) : ctx.lineTo(point.x, point.y));
    ctx.strokeStyle = '#64d7bb';
    ctx.lineWidth = 1.5;
    ctx.lineJoin = 'round';
    ctx.stroke();
    const threshold = Number($('threshold').value);
    if (Number.isFinite(threshold)) {
      const y = pad + (1 - (Math.min(0, Math.max(-100, threshold)) + 100) / 100) * usable;
      ctx.beginPath();
      ctx.setLineDash([4, 4]);
      ctx.moveTo(0, y);
      ctx.lineTo(width, y);
      ctx.strokeStyle = 'rgba(229, 238, 232, .5)';
      ctx.lineWidth = 1;
      ctx.stroke();
      ctx.setLineDash([]);
    }
  }

  let resizeTimer = 0;
  function scheduleDraw() {
    clearTimeout(resizeTimer);
    resizeTimer = setTimeout(drawWave, 80);
  }

  form.addEventListener('submit', event => {
    event.preventDefault();
    if (state.busy || !state.connected || !state.settingsReady) return;
    if (!form.reportValidity()) return;
    const startRequested = Boolean(event.submitter && event.submitter.id === 'start');
    withBusy(startRequested ? 'start' : 'save', async () => {
      await saveSettings(!startRequested);
      if (!startRequested || state.running) return;
      state.lastProblem = '';
      const status = await api('/api/start', { method: 'POST' });
      levelHistory.length = 0;
      applyStatus(status);
      $('settings-state').textContent = 'Запись запущена';
      $('console').scrollIntoView({ behavior: 'smooth', block: 'nearest' });
    });
  });

  $('stop').addEventListener('click', () => {
    withBusy('stop', async () => {
      const status = await api('/api/stop', { method: 'POST' });
      applyStatus(status);
    });
  });

  $('reconnect').addEventListener('click', () => {
    clearTimeout(pollTimer);
    bootstrap();
  });

  $('refresh-devices').addEventListener('click', () => {
    refreshDevices(false);
    $('device').blur();
  });

  $('refresh-archive').addEventListener('click', () => refreshArchive(true));

  $('reset-settings').addEventListener('click', () => {
    if (!state.settings || state.running) return;
    fillForm(state.settings);
    clearErrors();
  });

  $('threshold-range').addEventListener('input', () => {
    $('threshold').value = $('threshold-range').value;
    updateThreshold();
  });

  $('threshold').addEventListener('input', () => {
    const value = Number($('threshold').value);
    if (Number.isFinite(value)) {
      $('threshold-range').value = String(Math.min(0, Math.max(-100, value)));
    }
    updateThreshold();
  });

  $('format').addEventListener('change', () => {
    updateFormat();
    updateDirty();
  });

  $('mode').addEventListener('change', () => {
    updateModeHelp();
    updateDirty();
  });

  form.addEventListener('input', updateDirty);
  form.addEventListener('change', updateDirty);

  $('recordings').addEventListener('play', event => {
    if (!(event.target instanceof HTMLAudioElement)) return;
    for (const audio of $('recordings').querySelectorAll('audio')) {
      if (audio !== event.target) audio.pause();
    }
  }, true);

  document.addEventListener('visibilitychange', () => {
    if (!document.hidden && state.connected) {
      clearTimeout(pollTimer);
      poll();
    }
  });

  window.addEventListener('resize', scheduleDraw);

  if (typeof ResizeObserver === 'function') {
    new ResizeObserver(scheduleDraw).observe($('waveform').parentElement);
  }

  setInterval(() => {
    if (state.connected && Date.now() - state.lastArchive > 5000) refreshArchive(false);
  }, 2500);

  bootstrap();
})();
