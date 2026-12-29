(function () {
  'use strict';

  const MAX_LOGS = 500;
  const state = {
    token: null,
    status: null,
    statusKey: '',
    svs: [],
    svKey: '',
    logs: [],
    lastSeq: 0,
    liveEnabled: true,
    liveAbort: null,
    liveTimer: null,
    logRenderScheduled: false,
    stickToBottom: true,
    scenarioInputs: new Map(),
    lastPollError: '',
    lastShownError: '',
    pollBusy: false,
  };

  const els = {};
  const ids = [
    'eqp-no', 'device-identity', 'host-dot', 'hsms-state', 'type-id', 'log-path', 'refresh-btn',
    'banner', 'banner-text', 'banner-close',
    'state-hsms', 'state-communications', 'state-control', 'state-processing',
    'op-online', 'op-offline', 'op-local', 'op-remote', 'operator-hint',
    'stations', 'scenarios',
    'sv-search', 'sv-count', 'sv-body',
    'filter-kind', 'filter-live', 'filter-apply', 'filter-clear',
    'logs', 'log-count', 'scroll-bottom',
  ];

  function cacheElements() {
    ids.forEach((id) => { els[id] = document.getElementById(id); });
  }

  function readToken() {
    const hash = location.hash.startsWith('#') ? location.hash.slice(1) : '';
    const fromHash = new URLSearchParams(hash).get('token');
    if (fromHash) {
      try { sessionStorage.setItem('eapsim.token', fromHash); } catch (e) { /* ignore */ }
      history.replaceState(null, '', location.pathname + location.search);
      return fromHash;
    }
    try { return sessionStorage.getItem('eapsim.token'); } catch (e) { return null; }
  }

  let bannerTimer = null;
  function showError(err) {
    const message = typeof err === 'string'
      ? err
      : '[' + (err.code || 'error') + '] ' + (err.message || String(err)) + (err.path ? '（' + err.path + '）' : '');
    els['banner-text'].textContent = message;
    els.banner.classList.remove('hidden');
    if (bannerTimer) clearTimeout(bannerTimer);
    bannerTimer = setTimeout(hideBanner, 8000);
  }

  function hideBanner() {
    els.banner.classList.add('hidden');
  }

  async function api(path, options) {
    const opts = options || {};
    const headers = Object.assign({ Authorization: 'Bearer ' + state.token }, opts.headers || {});
    if (opts.body !== undefined && opts.body !== null) {
      headers['Content-Type'] = 'application/json';
    }
    let response;
    try {
      response = await fetch(path, Object.assign({}, opts, { headers }));
    } catch (err) {
      throw { code: 'network_error', message: '无法连接宿主：' + err.message };
    }
    let payload;
    try {
      payload = await response.json();
    } catch (err) {
      throw { code: 'bad_response', message: '宿主响应不是 JSON（HTTP ' + response.status + '）' };
    }
    if (!payload || payload.ok !== true) {
      throw (payload && payload.error) || { code: 'http_' + response.status, message: '请求失败 HTTP ' + response.status };
    }
    return payload.data;
  }

  function createEl(tag, className, text) {
    const node = document.createElement(tag);
    if (className) node.className = className;
    if (text !== undefined && text !== null) node.textContent = String(text);
    return node;
  }

  function jsonText(value) {
    try { return JSON.stringify(value, null, 2); } catch (e) { return String(value); }
  }

  function formatTime(ts) {
    if (!ts) return '';
    const date = new Date(ts);
    if (Number.isNaN(date.getTime())) return String(ts);
    const pad = (value, width) => String(value).padStart(width, '0');
    return pad(date.getHours(), 2) + ':' + pad(date.getMinutes(), 2) + ':' + pad(date.getSeconds(), 2) + '.' + pad(date.getMilliseconds(), 3);
  }

  function formatValue(value, type) {
    if (value === undefined) return '';
    if (type === 'binary' && Array.isArray(value)) return value.join(',');
    if (typeof value === 'boolean') return value ? 'true' : 'false';
    if (typeof value === 'string') return value;
    return JSON.stringify(value);
  }

  function formatRange(range) {
    if (!range) return '无额外范围';
    const parts = [];
    if (range.min !== undefined || range.max !== undefined) {
      parts.push((range.min !== undefined ? range.min : '-∞') + ' … ' + (range.max !== undefined ? range.max : '+∞'));
    }
    if (range.minLength !== undefined || range.maxLength !== undefined) {
      parts.push('长度 ' + (range.minLength !== undefined ? range.minLength : 0) + '…' + (range.maxLength !== undefined ? range.maxLength : '∞'));
    }
    return parts.length ? parts.join('；') : '无额外范围';
  }

  function renderHeader() {
    const status = state.status;
    if (!status) return;
    els['eqp-no'].textContent = status.eqpNo || '-';
    els['device-identity'].textContent = (status.mdln || '-') + ' / ' + (status.softrev || '-');
    els['hsms-state'].textContent = status.hsmsState || '-';
    els['type-id'].textContent = status.typeId || '-';
    els['log-path'].textContent = status.logPath || '(未启用文件日志)';
    els['host-dot'].className = 'dot ' + (state.lastPollError ? 'dot-err' : 'dot-ok');
    els['host-dot'].title = state.lastPollError ? '宿主不可达' : '宿主在线';
  }

  function setStateText(el, text, cls) {
    el.textContent = text || '-';
    el.className = cls || '';
  }

  function renderStates() {
    const status = state.status;
    if (!status) return;
    setStateText(els['state-hsms'], status.hsmsState, status.hsmsState === 'Selected' ? 'state-ok' : 'state-warn');
    setStateText(
      els['state-communications'],
      status.communications,
      status.communications === 'COMMUNICATING' ? 'state-ok' : 'state-warn');
    let controlClass = 'state-warn';
    if (status.control && status.control.indexOf('ON-LINE') === 0) controlClass = 'state-ok';
    if (status.control === 'EQUIPMENT OFF-LINE') controlClass = 'state-err';
    setStateText(els['state-control'], status.control, controlClass);
    setStateText(els['state-processing'], status.processing, '');
  }

  function renderOperator() {
    const status = state.status;
    if (!status) return;
    const control = status.control || '';
    const online = control.indexOf('ON-LINE') === 0;
    els['op-online'].disabled = control !== 'EQUIPMENT OFF-LINE' || status.communications !== 'COMMUNICATING';
    els['op-offline'].disabled = control === 'EQUIPMENT OFF-LINE';
    els['op-local'].disabled = !online || control === 'ON-LINE LOCAL';
    els['op-remote'].disabled = !online || control === 'ON-LINE REMOTE';
    els['operator-hint'].textContent =
      '当前 CONTROL：' + control +
      (control === 'ATTEMPT ON-LINE' ? '（等待主机 S1F2 应答）' : '') +
      '。ON-LINE 仅 COMMUNICATING + EQUIPMENT OFF-LINE 可用；LOCAL/REMOTE 仅 ON-LINE 可切换。';
  }

  function scenarioById(id) {
    const scenarios = (state.status && state.status.scenarios) || [];
    return scenarios.find((item) => item.id === id) || null;
  }

  function buildScenarioCard(scenario) {
    const card = createEl('div', 'scenario-card');
    card.appendChild(createEl('div', 'scenario-title', scenario.label || scenario.id));
    const form = createEl('div', 'scenario-form');
    const controls = [];
    (scenario.inputs || []).forEach((input) => {
      const label = createEl('label', '', input.label || input.name);
      let control;
      const key = scenario.id + '.' + input.name;
      const stored = state.scenarioInputs.get(key);
      if (input.type === 'select') {
        control = createEl('select');
        (input.options || []).forEach((option) => {
          const opt = createEl('option', '', option);
          opt.value = option;
          control.appendChild(opt);
        });
        const preferred = stored !== undefined && (input.options || []).includes(stored) ? stored
          : (input.default !== undefined && input.default !== null ? input.default : (input.options || [])[0]);
        if (preferred !== undefined) control.value = preferred;
        control.addEventListener('change', () => state.scenarioInputs.set(key, control.value));
      } else {
        control = createEl('input');
        control.type = 'text';
        control.value = stored !== undefined ? stored : (input.default || '');
        control.addEventListener('input', () => state.scenarioInputs.set(key, control.value));
      }
      control.dataset.inputName = input.name;
      controls.push(control);
      label.appendChild(control);
      form.appendChild(label);
    });
    const btn = createEl('button', 'btn btn-primary', '执行');
    btn.type = 'button';
    btn.addEventListener('click', async () => {
      const inputs = {};
      controls.forEach((control) => {
        const value = control.value;
        if (value !== undefined && value !== null && value !== '') inputs[control.dataset.inputName] = value;
      });
      btn.disabled = true;
      try {
        const result = await api('/api/scenarios/' + encodeURIComponent(scenario.id) + '/run', {
          method: 'POST',
          body: JSON.stringify({ inputs }),
        });
        btn.textContent = '已执行 ' + result.stepsExecuted + ' 步';
        setTimeout(() => { btn.textContent = '执行'; btn.disabled = false; }, 1200);
        await refreshAll();
      } catch (err) {
        showError(err);
        btn.disabled = false;
      }
    });
    form.appendChild(btn);
    card.appendChild(form);
    return { card, btn };
  }

  function renderScenarios() {
    const status = state.status;
    if (!status) return;
    const stationsContainer = els.stations;
    const genericContainer = els.scenarios;
    stationsContainer.textContent = '';
    genericContainer.textContent = '';
    const used = new Set();
    (status.stations || []).forEach((station) => {
      const box = createEl('div', 'station');
      const head = createEl('div', 'station-head');
      head.appendChild(createEl('span', 'station-name', station.name || station.id));
      head.appendChild(createEl('span', 'state-badge', station.kind || 'station'));
      head.appendChild(createEl('span', station.occupied ? 'occupied' : 'empty-slot',
        station.occupied ? '● 有载具' : '○ 空'));
      box.appendChild(head);
      const body = createEl('div', 'station-body');
      body.appendChild(createEl('span', '', '载具ID: ' + (station.carrierId || '-')));
      body.appendChild(createEl('span', '', '条码: ' + (station.barcode || '-')));
      box.appendChild(body);
      Object.values(station.scenarios || {}).forEach((scenarioId) => {
        used.add(scenarioId);
        const scenario = scenarioById(scenarioId);
        if (scenario) box.appendChild(buildScenarioCard(scenario).card);
      });
      stationsContainer.appendChild(box);
    });
    const others = (status.scenarios || []).filter((scenario) => !used.has(scenario.id));
    if (others.length) {
      const title = createEl('div', 'scenario-group-title', '其他场景');
      genericContainer.appendChild(title);
      others.forEach((scenario) => {
        genericContainer.appendChild(buildScenarioCard(scenario).card);
      });
    }
    if (!stationsContainer.childElementCount && !others.length) {
      stationsContainer.appendChild(createEl('div', 'empty', '配置中没有预设场景'));
    }
  }

  function renderSvTable() {
    const tbody = els['sv-body'];
    tbody.textContent = '';
    const search = (els['sv-search'].value || '').trim().toLowerCase();
    let visible = 0;
    (state.svs || []).forEach((sv) => {
      const row = createEl('tr', sv.editable ? '' : 'readonly');
      const searchText = (String(sv.id) + ' ' + sv.name + ' ' + (sv.group || '')).toLowerCase();
      row.dataset.search = searchText;
      if (search && searchText.indexOf(search) < 0) row.classList.add('hidden'); else visible++;

      row.appendChild(createEl('td', '', sv.id));
      const nameCell = createEl('td', '', sv.name);
      if (sv.builtin) nameCell.appendChild(createEl('span', 'builtin-tag', '状态机'));
      row.appendChild(nameCell);
      row.appendChild(createEl('td', '', sv.type));

      const valueCell = createEl('td');
      let editor = null;
      if (!sv.editable) {
        valueCell.textContent = formatValue(sv.value, sv.type);
      } else if (sv.type === 'bool') {
        editor = createEl('select');
        ['true', 'false'].forEach((v) => {
          const option = createEl('option', '', v);
          option.value = v;
          editor.appendChild(option);
        });
        editor.value = sv.value === true ? 'true' : 'false';
        valueCell.appendChild(editor);
      } else {
        editor = createEl('input');
        editor.type = 'text';
        editor.value = formatValue(sv.value, sv.type);
        valueCell.appendChild(editor);
      }
      row.appendChild(valueCell);
      row.appendChild(createEl('td', '', formatValue(sv.defaultValue, sv.type)));
      row.appendChild(createEl('td', 'range-text', formatRange(sv.range)));
      row.appendChild(createEl('td', '', sv.group || '-'));
      const actionCell = createEl('td');
      const actions = createEl('div', 'sv-actions');
      if (sv.editable) {
        const applyBtn = createEl('button', 'btn btn-primary', '应用');
        applyBtn.type = 'button';
        applyBtn.addEventListener('click', () => applySv(sv, editor, applyBtn));
        const resetBtn = createEl('button', 'btn', '重置');
        resetBtn.type = 'button';
        resetBtn.addEventListener('click', () => resetSv(sv.id, resetBtn));
        actions.appendChild(applyBtn);
        actions.appendChild(resetBtn);
      } else {
        actions.appendChild(createEl('span', 'hint', '只读'));
      }
      actionCell.appendChild(actions);
      row.appendChild(actionCell);
      tbody.appendChild(row);
    });
    els['sv-count'].textContent = visible + ' / ' + state.svs.length + ' 个';
    if (!state.svs.length) {
      const row = createEl('tr');
      const cell = createEl('td', 'empty', '暂无 SV');
      cell.colSpan = 8;
      row.appendChild(cell);
      tbody.appendChild(row);
    }
  }

  function svInputToJson(sv, editor) {
    if (sv.type === 'bool') return editor.value === 'true';
    const raw = editor.value;
    if (sv.type === 'binary') {
      if (raw.trim() === '') return [];
      return raw.split(',').map((part) => {
        const value = Number(part.trim());
        if (!Number.isInteger(value) || value < 0 || value > 255) {
          throw new Error('binary 必须是 0–255 的逗号分隔字节');
        }
        return value;
      });
    }
    if (sv.type === 'ascii') return raw;
    const number = Number(raw);
    if (raw.trim() === '' || Number.isNaN(number)) {
      throw new Error('请输入数字');
    }
    return number;
  }

  async function applySv(sv, editor, button) {
    let value;
    try {
      value = svInputToJson(sv, editor);
    } catch (err) {
      showError({ code: 'sv_invalid', message: err.message });
      return;
    }
    button.disabled = true;
    try {
      await api('/api/svs/' + sv.id, { method: 'POST', body: JSON.stringify({ value }) });
      await refreshAll();
    } catch (err) {
      showError(err);
    } finally {
      button.disabled = false;
    }
  }

  async function resetSv(id, button) {
    button.disabled = true;
    try {
      await api('/api/svs/' + id + '/reset', { method: 'POST', body: '{}' });
      await refreshAll();
    } catch (err) {
      showError(err);
    } finally {
      button.disabled = false;
    }
  }

  async function runOperator(action) {
    try {
      const status = await api('/api/operator/' + action, { method: 'POST', body: '{}' });
      state.status = status;
      state.statusKey = JSON.stringify(status);
      renderAllFromStatus();
      await refreshSvs();
    } catch (err) {
      showError(err);
    }
  }

  function renderAllFromStatus() {
    renderHeader();
    renderStates();
    renderOperator();
    renderScenarios();
  }

  async function refreshStatus() {
    const data = await api('/api/status');
    const key = JSON.stringify(data);
    state.status = data;
    if (key !== state.statusKey) {
      state.statusKey = key;
      renderAllFromStatus();
    }
    renderHeader();
  }

  async function refreshSvs() {
    const data = await api('/api/svs');
    const key = JSON.stringify(data.svs || []);
    if (key !== state.svKey) {
      state.svKey = key;
      state.svs = data.svs || [];
      renderSvTable();
    }
  }

  async function refreshAll() {
    try {
      await refreshStatus();
      await refreshSvs();
      state.lastPollError = '';
      state.lastShownError = '';
    } catch (err) {
      const key = (err.code || 'error') + ':' + (err.message || '');
      state.lastPollError = key;
      renderHeader();
      if (key !== state.lastShownError) {
        state.lastShownError = key;
        showError(err);
      }
    }
  }

  function stopLive() {
    if (state.liveAbort) {
      const controller = state.liveAbort;
      state.liveAbort = null;
      controller.abort();
    }
    if (state.liveTimer) {
      clearTimeout(state.liveTimer);
      state.liveTimer = null;
    }
  }

  function scheduleReconnect() {
    if (!state.liveEnabled || state.liveTimer) return;
    state.liveTimer = setTimeout(() => {
      state.liveTimer = null;
      loadSnapshot();
    }, 1000);
  }

  function startLive(afterSeq) {
    stopLive();
    if (!state.liveEnabled) return;
    const controller = new AbortController();
    state.liveAbort = controller;
    const params = new URLSearchParams();
    const kind = els['filter-kind'].value;
    if (kind) params.set('kind', kind);
    params.set('afterSeq', String(afterSeq));
    connectSse(params, controller).catch(() => {
      if (!controller.signal.aborted) scheduleReconnect();
    });
  }

  async function connectSse(params, controller) {
    let response;
    try {
      response = await fetch('/api/logs/stream?' + params.toString(), {
        headers: { Authorization: 'Bearer ' + state.token },
        signal: controller.signal,
      });
    } catch (err) {
      if (controller.signal.aborted) return;
      throw err;
    }
    if (!response.ok || !response.body) {
      throw { code: 'stream_error', message: '日志流连接失败 HTTP ' + response.status };
    }
    const reader = response.body.getReader();
    const decoder = new TextDecoder();
    let buffer = '';
    try {
      while (true) {
        const chunk = await reader.read();
        if (chunk.done) break;
        buffer += decoder.decode(chunk.value, { stream: true });
        let index;
        while ((index = buffer.indexOf('\n\n')) >= 0) {
          const block = buffer.slice(0, index);
          buffer = buffer.slice(index + 2);
          handleSseBlock(block);
        }
      }
    } catch (err) {
      if (controller.signal.aborted) return;
      throw err;
    }
    if (!controller.signal.aborted && state.liveEnabled) {
      scheduleReconnect();
    }
  }

  function handleSseBlock(block) {
    const dataLines = [];
    block.split(/\r?\n/).forEach((line) => {
      if (line.startsWith('data:')) dataLines.push(line.slice(5).trimStart());
    });
    if (!dataLines.length) return;
    let entry;
    try {
      entry = JSON.parse(dataLines.join('\n'));
    } catch (err) {
      return;
    }
    if (entry.seq !== undefined && entry.seq <= state.lastSeq) return;
    if (entry.seq !== undefined) state.lastSeq = entry.seq;
    state.logs.push(entry);
    if (state.logs.length > MAX_LOGS) {
      state.logs.splice(0, state.logs.length - MAX_LOGS);
    }
    renderLogsSoon();
  }

  async function loadSnapshot() {
    stopLive();
    try {
      const kind = els['filter-kind'].value;
      const params = new URLSearchParams();
      if (kind) params.set('kind', kind);
      params.set('limit', String(MAX_LOGS));
      params.set('offset', '0');
      let page = await api('/api/logs?' + params.toString());
      if (page.total > MAX_LOGS) {
        params.set('offset', String(page.total - MAX_LOGS));
        page = await api('/api/logs?' + params.toString());
      }
      state.logs = page.entries || [];
      state.lastSeq = page.nextSeq || 0;
      state.stickToBottom = true;
      els['scroll-bottom'].classList.add('hidden');
      renderLogs(true);
      if (state.liveEnabled) startLive(state.lastSeq);
    } catch (err) {
      showError(err);
    }
  }

  function renderLogsSoon() {
    if (state.logRenderScheduled) return;
    state.logRenderScheduled = true;
    requestAnimationFrame(() => {
      state.logRenderScheduled = false;
      renderLogs(false);
    });
  }

  function buildLogRow(entry) {
    const row = createEl('div', 'log-row');
    const line = createEl('div', 'log-line');
    const time = createEl('span', 'log-time', formatTime(entry.ts));
    if (entry.ts) time.title = entry.ts;
    line.appendChild(time);
    const kind = entry.kind || 'unknown';
    line.appendChild(createEl('span', 'kind-badge kind-' + kind, kind));
    const summary = [];
    if (entry.header) {
      const h = entry.header;
      summary.push('S' + h.stream + 'F' + h.function + ' W=' + (h.w ? '1' : '0') + ' sysb=' + h.systemBytes);
      if (h.deviceId !== undefined) summary.push('dev=' + h.deviceId);
    }
    if (entry.event) summary.push('event=' + entry.event);
    if (entry.source) summary.push('source=' + entry.source);
    if (entry.name) summary.push('name=' + entry.name);
    if (entry.model) summary.push(entry.model + ': ' + (entry.from || '?') + ' → ' + (entry.to || '?'));
    if (entry.svId !== undefined) summary.push('SVID ' + entry.svId + (entry.name ? ' (' + entry.name + ')' : ''));
    if (entry.value !== undefined && entry.value !== null) summary.push('value=' + entry.value);
    if (entry.scenarioId) summary.push('scenario=' + entry.scenarioId);
    if (entry.code) summary.push(entry.code);
    if (entry.message) summary.push(entry.message);
    if (summary.length) line.appendChild(createEl('span', 'log-summary', summary.join('  ')));
    row.appendChild(line);

    const hasBody = Object.prototype.hasOwnProperty.call(entry, 'body') && entry.body !== undefined && entry.body !== null;
    if (hasBody) {
      const details = createEl('details');
      details.appendChild(createEl('summary', '', 'body'));
      details.appendChild(createEl('pre', '', jsonText(entry.body)));
      row.appendChild(details);
    }
    if (entry.kind === 'error' || entry.kind === 'state' || entry.kind === 'sv' || entry.kind === 'scenario') {
      const details = createEl('details');
      details.appendChild(createEl('summary', '', 'raw JSON'));
      details.appendChild(createEl('pre', '', jsonText(entry)));
      row.appendChild(details);
    }
    return row;
  }

  function renderLogs(forceScroll) {
    const container = els.logs;
    els['log-count'].textContent = String(state.logs.length);
    if (forceScroll) {
      state.stickToBottom = true;
      els['scroll-bottom'].classList.add('hidden');
    }
    container.textContent = '';
    if (!state.logs.length) {
      container.appendChild(createEl('div', 'empty', '暂无时间线记录'));
    } else {
      const fragment = document.createDocumentFragment();
      state.logs.forEach((entry) => fragment.appendChild(buildLogRow(entry)));
      container.appendChild(fragment);
    }
    if (forceScroll || state.stickToBottom) {
      container.scrollTop = container.scrollHeight;
    }
  }

  function updateScrollState() {
    const container = els.logs;
    const nearBottom = container.scrollHeight - container.scrollTop - container.clientHeight < 60;
    state.stickToBottom = nearBottom;
    els['scroll-bottom'].classList.toggle('hidden', nearBottom);
  }

  function bindEvents() {
    els['refresh-btn'].addEventListener('click', async () => {
      await refreshAll();
      await loadSnapshot();
    });
    els['banner-close'].addEventListener('click', hideBanner);
    els['op-online'].addEventListener('click', () => runOperator('online'));
    els['op-offline'].addEventListener('click', () => runOperator('offline'));
    els['op-local'].addEventListener('click', () => runOperator('local'));
    els['op-remote'].addEventListener('click', () => runOperator('remote'));
    els['sv-search'].addEventListener('input', () => {
      const search = (els['sv-search'].value || '').trim().toLowerCase();
      let visible = 0;
      Array.from(els['sv-body'].children).forEach((row) => {
        const text = row.dataset.search || '';
        const hide = search && text.indexOf(search) < 0;
        row.classList.toggle('hidden', !!hide);
        if (!hide) visible++;
      });
      els['sv-count'].textContent = visible + ' / ' + state.svs.length + ' 个';
    });
    els['filter-apply'].addEventListener('click', () => loadSnapshot());
    els['filter-kind'].addEventListener('change', () => loadSnapshot());
    els['filter-clear'].addEventListener('click', () => {
      state.logs = [];
      renderLogs(false);
    });
    els['filter-live'].addEventListener('change', () => {
      state.liveEnabled = els['filter-live'].checked;
      if (state.liveEnabled) loadSnapshot(); else stopLive();
    });
    els.logs.addEventListener('scroll', updateScrollState, { passive: true });
    els['scroll-bottom'].addEventListener('click', () => {
      state.stickToBottom = true;
      els.logs.scrollTop = els.logs.scrollHeight;
      els['scroll-bottom'].classList.add('hidden');
    });
  }

  async function init() {
    cacheElements();
    bindEvents();
    state.token = readToken();
    if (!state.token) {
      showError('缺少 token：请使用 eapsim start 输出中的 uiUrl（包含 #token=...）打开页面。');
      els['host-dot'].className = 'dot dot-err';
      return;
    }
    await refreshAll();
    await loadSnapshot();
    setInterval(async () => {
      if (state.pollBusy) return;
      state.pollBusy = true;
      try {
        await refreshAll();
      } finally {
        state.pollBusy = false;
      }
    }, 1000);
  }

  if (document.readyState === 'loading') {
    document.addEventListener('DOMContentLoaded', init);
  } else {
    init();
  }
})();
