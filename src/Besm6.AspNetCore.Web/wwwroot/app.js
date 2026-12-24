(() => {
  const t = Besm6I18n.t, ui = (id, value) => Besm6I18n.text(document.getElementById(id), value);
  const $ = id => document.getElementById(id);
  const connection = new signalR.HubConnectionBuilder().withUrl('/emulator').withAutomaticReconnect().build();
  const plotter = new Besm6Plotter($('plotterCanvas'), $('plotterRaw'), $('plotterEmpty'));
  const punch = new Besm6PunchOutput();
  const lamps = new Besm6LampPanel($('lampPanel'));
  let media;
  let ready = false, uploaded = false, uploading = false, hasSnapshot = false;
  let jobFormat = 'dub';
  // Profiles/modes come from the application profiles.json via /api/profiles.
  let osProfiles = {};
  let profilesById = {};
  const populateProfiles = profiles => {
    osProfiles = {}; profilesById = {};
    const select = $('machineModel'); select.replaceChildren();
    const groups = new Map();
    for (const profile of profiles) {
      profilesById[profile.id] = profile;
      if (profile.osProfile) osProfiles[profile.id] = profile;
      const groupName = profile.group || 'Modes';
      if (!groups.has(groupName)) {
        const group = document.createElement('optgroup'); group.label = groupName; groups.set(groupName, group); select.append(group);
      }
      const option = document.createElement('option');
      option.value = profile.id; option.textContent = profile.label;
      groups.get(groupName).append(option);
    }
    if (profiles.length && !profilesById[select.value])
      select.value = profilesById.dubna ? 'dubna' : profiles[0].id;
  };
  const applyProfileDefaults = profile => {
    if (!profile) return;
    $('speed').value = profile.speed;
    $('instructionLimit').value = String(profile.instructionLimit);
    $('wallClockLimit').value = String((profile.wallClockLimitMs || 0) / 1000);
    document.querySelector(`input[name=mode][value="${profile.mode}"]`).checked = true;
    $('guestClock').checked = !!profile.guestClock;
    $('jit').checked = !!profile.jit;
    $('statistics').checked = !!profile.statistics;
    $('autoRefresh').checked = !!profile.autoRefresh;
    $('decodeMemory').checked = !!profile.decodeMemory;
    if ($('keepOsReady')) $('keepOsReady').checked = !!(profile.keepOsReady || profile.liveOs);
  };
  const currentMachineModel = () => profilesById[$('machineModel').value]?.machineModel || $('machineModel').value;
  const selectJobFormat = format => {
    jobFormat = format;
    const model = currentMachineModel();
    const supervisor = model.startsWith('supervisor-');
    if (format === 'json' && !supervisor && !['native', 'os-boot', 'native-boot'].includes(model)) $('machineModel').value = 'supervisor-functional';
  };
  let terminalPending = false;
  let activeMode = 'full', state = 'Idle';
  let jobQueue = [];
  // A kept native OS session (Dubna or Dispak) stays live in the worker and
  // accepts queued .dub jobs without a reboot. The queue belongs to the session,
  // not to the currently selected dropdown item.
  let liveOsProfile = null, startedProfile = null, startedKeepOs = false;
  const isLiveOs = () => liveOsProfile && profilesById[liveOsProfile]?.osProfile === true;
  const renderJobQueue = () => {
    const isOsProfile = profilesById[$('machineModel').value]?.osProfile === true || isLiveOs();
    $('jobQueuePanel').hidden = !isOsProfile;
    $('jobQueueList').hidden = jobQueue.length === 0;
    $('jobQueueList').replaceChildren(...jobQueue.map((name, index) => {
      const item = document.createElement('li'); item.textContent = `${index + 1}. ${name}`; return item;
    }));
    ui('jobQueueMessage', jobQueue.length === 0 ? 'No queued tasks' : t('{count} queued', { count: jobQueue.length }));
  };
  let autoStepTimer = 0, autoStepInFlight = false;
  const stopAutoStep = () => {
    clearTimeout(autoStepTimer); autoStepTimer = 0;
    $('autoStep').checked = false;
  };
  const scheduleAutoStep = () => {
    clearTimeout(autoStepTimer); autoStepTimer = 0;
    if (!$('autoStep').checked) return;
    const delay = Number($('stepDelay').value);
    if (!$('stepDelay').value.trim() || !$('stepDelay').checkValidity() || !Number.isFinite(delay)) {
      stopAutoStep(); refreshButtons();
      showError({ message: 'Use a step delay from 0.01 to 60 seconds.' }); return;
    }
    if (!ready || activeMode !== 'debug' || state !== 'Paused' || autoStepInFlight) return;
    // A single-shot timer, rearmed only after both the worker's Paused event
    // and command acknowledgement. Slow instructions never queue more steps.
    autoStepTimer = setTimeout(async () => {
      autoStepTimer = 0;
      if (!$('autoStep').checked || !ready || state !== 'Paused' || autoStepInFlight) return;
      autoStepInFlight = true; setState('Stepping');
      const ok = await command('step');
      autoStepInFlight = false;
      if (!ok) { stopAutoStep(); if (state === 'Stepping') setState('Paused'); }
      scheduleAutoStep(); refreshButtons();
    }, delay * 1000);
  };
  let memoryAddress = -1, snapshotPending = false, snapshotStarted = 0, plotterFrame = 0;
  let lastRunningSnapshotRequest = -Infinity;
  let plotterPage = 0;
  let numberBase = 8, lastRegisters = null, lastMemory = [], lastMounts = [];
  let lastDetailedState = null, lastStatistics = null;
  const pendingOutput = new Map();
  let outputFrame = 0;
  const printerBuffers = new Map();
  const terminalBuffers = new Map([['terminal', []]]);
  const paperPunchBytes = new Map();
  const cardReaderState = new Map();
  let peripheralProfile = null;
  let plotterClcWords = [];
  let sessionId = null, panelChannel = null, panelWatchUntil = 0;
  const panelPost = (type, data) => {
    try { panelChannel?.postMessage({ type, data }); }
    catch { /* The mirror is optional; the console must keep working. */ }
  };
  const syncVisualization = () => {
    const link = $('panelVisualize');
    link.setAttribute('aria-disabled', String(!sessionId));
    link.href = sessionId ? `panel.html?session=${encodeURIComponent(sessionId)}` : '#';
  };
  const openPanelChannel = id => {
    panelChannel?.close(); panelChannel = null;
    sessionId = id;
    if ('BroadcastChannel' in window) {
      panelChannel = new BroadcastChannel(`besm6-panel:${id}`);
      panelChannel.onmessage = event => {
        if (event.data?.type === 'watch') {
          panelWatchUntil = performance.now() + 4000;
          return;
        }
        if (event.data?.type !== 'request') return;
        panelPost('registers', lastRegisters);
        panelPost('detail', lastDetailedState);
        panelPost('state', state);
        panelPost('base', numberBase);
      };
    }
    syncVisualization();
  };
  const closePanelChannel = () => {
    panelPost('disconnected');
    panelChannel?.close(); panelChannel = null; sessionId = null; panelWatchUntil = 0; syncVisualization();
  };
  const activeStates = new Set(['Loading', 'Running', 'WaitingInput', 'Paused', 'Pausing', 'Stepping', 'Stopping', 'Resetting']);
  const setState = value => {
    state = value;
    if (!['Paused', 'Stepping'].includes(value)) stopAutoStep();
    ui('status', value); lamps.updateState(value); refreshButtons(); scheduleAutoStep();
    panelPost('state', value);
  };
  const refreshButtons = () => {
    const active = activeStates.has(state);
    $('run').disabled = !ready || !uploaded || uploading || active;
    $('reset').disabled = !ready || uploading || ['Loading', 'Resetting', 'Stopping'].includes(state);
    for (const id of ['exampleLoad', 'exampleRun']) $(id).disabled = !ready || uploading || active || !$('exampleSelect').value;
    for (const id of ['sourceLoad', 'sourceRun']) $(id).disabled = !ready || uploading || active || !$('sourceText').value.trim();
    $('exampleEdit').disabled = !$('exampleSelect').value || $('exampleSource').dataset.loaded !== $('exampleSelect').value;
    $('terminalSend').disabled = !ready || terminalPending || ['Loading', 'Resetting', 'Stopping'].includes(state);
    media?.updateState(ready, state);
    $('pause').disabled = !ready || (state !== 'Running' && !$('autoStep').checked);
    $('resume').disabled = !ready || state !== 'Paused';
    $('step').disabled = !ready || activeMode !== 'debug' || state !== 'Paused' || $('autoStep').checked || autoStepInFlight;
    $('autoStep').disabled = !ready || activeMode !== 'debug' || !['Paused', 'Stepping'].includes(state);
    $('stepDelay').disabled = $('autoStep').disabled;
    $('stop').disabled = !ready || !['Running', 'WaitingInput', 'Paused', 'Stepping', 'Loading'].includes(state);
    $('file').disabled = !ready || uploading || active;
    $('dropzone').setAttribute('aria-disabled', String($('file').disabled));
    const osProfile = Object.hasOwn(osProfiles, $('machineModel').value) || isLiveOs();
    $('queueAdd').disabled = !ready || uploading || !osProfile;
    $('queueFile').disabled = $('queueAdd').disabled;
    renderJobQueue();
    document.querySelectorAll('input[name=mode], #speed, #machineModel, #instructionLimit, #wallClockLimit, #guestClock, #jit, #statistics')
      .forEach(input => { input.disabled = active || uploading; });
    $('inspect').disabled = !ready || ['Loading', 'WaitingInput'].includes(state) || (!hasSnapshot && !['Running', 'Paused'].includes(state));
    $('panelRefresh').disabled = $('inspect').disabled;
    $('panelLive').disabled = !ready || uploading;
    $('panelLive').checked = $('autoRefresh').checked;
  };
  const showError = e => { ui('error', e?.message || String(e)); };
  const command = async (type, more = {}) => {
    try { await connection.invoke('Command', { type, ...more }); return true; }
    catch (e) { showError(e); return false; }
  };
  const applyOsProfile = async id => {
    const profile = osProfiles[id];
    if (!profile || !ready) return;
    // Choosing a profile only updates launch settings; it never loads an example
    // or replaces the uploaded file, queue or active session.
    $('machineModel').value = id;
    applyProfileDefaults(profile);
    ui('error', '');
    refreshButtons();
  };
  const appendText = (element, text) => {
    pendingOutput.set(element, (pendingOutput.get(element) || '') + text);
    if (!outputFrame) outputFrame = requestAnimationFrame(() => {
      outputFrame = 0;
      for (const [target, chunk] of pendingOutput) {
        target.append(document.createTextNode(chunk));
        if (target.closest('.tab-pane').classList.contains('active')) target.scrollTop = target.scrollHeight;
      }
      pendingOutput.clear();
    });
  };
  const channelUnit = (channel, prefix) => {
    if (channel === prefix) return 0;
    if (!channel.startsWith(prefix + ':')) return null;
    const unit = Number(channel.slice(prefix.length + 1));
    return Number.isInteger(unit) && unit >= 0 ? unit : null;
  };
  const printerChannel = (kind, unit) => kind === 'es'
    ? (unit === 0 ? 'esprint' : `esprint:${unit}`)
    : (unit === 0 ? 'print' : `print:${unit}`);
  const terminalChannel = (kind, unit) => {
    if (kind === 'console') return unit === 0 ? 'terminal' : `console:${unit}`;
    if (kind === 'serial') return unit === 1 ? 'terminal' : `serial:${unit}`;
    return 'terminal';
  };
  const appendChunk = (map, channel, text) => {
    const chunks = map.get(channel);
    if (chunks) chunks.push(text); else map.set(channel, [text]);
  };
  const bufferText = (map, channel) => (map.get(channel) || []).join('');
  const showBuffer = (element, map, channel) => {
    element.textContent = bufferText(map, channel);
    element.scrollTop = element.scrollHeight;
  };
  const appendOutput = (channel, text) => {
    if (channel === 'punch') { punch.appendText(text); return; }
    if (channel === 'terminal' || channel.startsWith('console:') || channel.startsWith('serial:')) {
      appendChunk(terminalBuffers, channel, text);
      if ($('terminalLine').value === channel) appendText($('terminalOutput'), text);
      return;
    }
    const printUnit = channelUnit(channel, 'print');
    if (printUnit != null) {
      appendChunk(printerBuffers, channel, text);
      if ($('printerUnit').value === String(printUnit)) appendText($('printOutput'), text);
      return;
    }
    const esUnit = channelUnit(channel, 'esprint');
    if (esUnit != null) {
      appendChunk(printerBuffers, channel, text);
      if ($('esPrinterUnit').value === String(esUnit)) appendText($('esPrintOutput'), text);
      return;
    }
    if (Object.hasOwn(plotter.buffers, channel)) {
      if (!Object.values(plotter.buffers).some(value => value.length)) $('plotterType').value = channel;
      plotter.append(channel, text);
      schedulePlotter(); return;
    }
    appendText($('printOutput'), text);
  };
  const renderPlotter = () => {
    const type = $('plotterType').value;
    plotter.render(type);
    ui('plotterInfo', `Page ${Math.max(1, plotterPage)} · ${plotter.buffers[type].length} bytes`);
  };
  const schedulePlotter = () => {
    if ($('plotterPane').classList.contains('active') && !plotterFrame)
      plotterFrame = requestAnimationFrame(() => { plotterFrame = 0; renderPlotter(); });
  };
  const renderRows = (id, rows) => $(id).replaceChildren(...rows.map(values => {
    const row = document.createElement('tr');
    row.append(...values.map(value => { const cell = document.createElement('td'); cell.textContent = t(value); return cell; }));
    return row;
  }));
  const fillSelect = (id, entries, preferred) => {
    const select = $(id);
    select.replaceChildren(...entries.map(([value, label]) => {
      const option = document.createElement('option'); option.value = value; option.textContent = label; return option;
    }));
    if (!entries.length) return null;
    select.value = entries.some(([value]) => value === preferred) ? preferred : entries[0][0];
    return select.value;
  };
  const paperPunchText = bytes => bytes.map((value, index) =>
    value.toString(16).toUpperCase().padStart(2, '0') + ((index + 1) % 16 === 0 ? '\n' : ' ')).join('').trim();
  const updatePaperPunch = () => {
    const unit = Number($('paperPunchUnit').value || 0);
    const bytes = paperPunchBytes.get(unit) || [];
    $('paperPunchOutput').textContent = paperPunchText(bytes);
    $('paperPunchCount').textContent = t('{count} bytes', { count: bytes.length });
  };
  const appendPaperPunch = data => {
    const bytes = paperPunchBytes.get(data.unit) || [];
    bytes.push(Number(data.value) & 0xFF);
    paperPunchBytes.set(data.unit, bytes);
    if (Number($('paperPunchUnit').value || 0) !== data.unit) return;
    const index = bytes.length - 1;
    const separator = index === 0 ? '' : ((index + 1) % 16 === 0 ? '\n' : ' ');
    $('paperPunchOutput').append(separator + bytes[index].toString(16).toUpperCase().padStart(2, '0'));
    $('paperPunchCount').textContent = t('{count} bytes', { count: bytes.length });
  };
  const renderPaperReaders = () => {
    const readers = peripheralProfile?.paperTapeReaders || [];
    renderRows('paperReaders', readers.map(unit => [String(unit), t('Attached'), t('Paper tape')]));
  };
  const renderCardReaders = () => {
    const units = new Set([...(peripheralProfile?.cardReaders || []), ...cardReaderState.keys()]);
    const rows = [...units].sort((left, right) => left - right).map(unit => {
      const item = cardReaderState.get(unit) || { state: 'Attached' };
      return [String(unit), t(item.state), item.cards == null ? '' : String(item.cards),
        item.column == null ? '' : String(item.column), item.data || ''];
    });
    renderRows('cardReaders', rows);
  };
  const updateCardReader = data => {
    const current = cardReaderState.get(data.unit) || { state: 'Attached', cards: null, column: null, data: '' };
    if (data.event === 'attached') {
      current.state = 'Attached'; current.cards = data.cards; current.column = null; current.data = '';
    } else if (data.event === 'control') {
      current.state = `${t('Control')} ${Number(data.command).toString(8).toUpperCase()}`;
    } else if (data.event === 'column') {
      current.state = 'Reading';
      current.column = data.column < 0 ? '' : data.column;
      current.data = data.column < 0 ? '' : Number(data.register || 0).toString(8).padStart(8, '0');
    }
    cardReaderState.set(data.unit, current);
    renderCardReaders();
  };
  const appendPlotterWord = data => {
    plotterClcWords.push(data);
    const output = $('plotterClcOutput');
    const line = `${data.move ? t('Move') : t('Output')}  ${Number(data.value).toString(16).toUpperCase().padStart(12, '0')}`;
    output.append((output.childNodes.length ? '\n' : '') + line);
    $('plotterClcInfo').textContent = t('{count} words', { count: plotterClcWords.length });
  };
  const applyPeripheralProfile = profile => {
    peripheralProfile = profile;
    const printers = profile.printers || [];
    const regular = printers.filter(printer => printer.kind !== 'es');
    const es = printers.filter(printer => printer.kind === 'es');
    $('printerSection').hidden = regular.length === 0;
    $('esPrinterSection').hidden = es.length === 0;
    const printerValue = fillSelect('printerUnit', regular.map(printer => [String(printer.unit), String(printer.unit)]), $('printerUnit').value);
    const esValue = fillSelect('esPrinterUnit', es.map(printer => [String(printer.unit), String(printer.unit)]), $('esPrinterUnit').value);
    if (printerValue != null) showBuffer($('printOutput'), printerBuffers, printerChannel('adpu', Number(printerValue)));
    if (esValue != null) showBuffer($('esPrintOutput'), printerBuffers, printerChannel('es', Number(esValue)));
    const readers = profile.paperTapeReaders || [];
    const punches = profile.paperTapePunches || [];
    renderPaperReaders();
    fillSelect('paperPunchUnit', punches.map(unit => [String(unit), String(unit)]), $('paperPunchUnit').value);
    updatePaperPunch();
    renderCardReaders();
    const outputLines = [];
    const addLine = channel => {
      if (outputLines.some(([value]) => value === channel)) return;
      let label = t('Primary terminal');
      if (channel.startsWith('console:')) label = t('Console 1');
      else if (channel.startsWith('serial:')) label = t('Serial {line}', { line: Number(channel.slice(7)) });
      outputLines.push([channel, label]);
    };
    if (profile.hostedTerminal || (profile.consoles || []).includes(0) || (profile.serialTerminals || []).includes(1)) addLine('terminal');
    for (const unit of profile.consoles || []) if (unit !== 0) addLine(`console:${unit}`);
    for (const line of profile.serialTerminals || []) if (line !== 1) addLine(`serial:${line}`);
    const line = fillSelect('terminalLine', outputLines, $('terminalLine').value);
    if (line != null) showBuffer($('terminalOutput'), terminalBuffers, line);
    const inputs = [];
    if (profile.hostedTerminal) inputs.push(['terminal', t('Guest terminal (*71)')]);
    if (profile.teletype) inputs.push(['teletype', t('Teletype')]);
    for (const unit of profile.consoles || [])
      inputs.push([`console:${unit}`, unit === 0 ? t('Console 0 (tty25)') : t('Console 1')]);
    for (const serial of profile.serialTerminals || [])
      inputs.push([`serial:${serial}`, t('Serial {line}', { line: serial })]);
    if (inputs.length) fillSelect('terminalTarget', inputs, $('terminalTarget').value);
    else $('terminalTarget').replaceChildren();
    const plotterTypes = profile.plotterTypes || [];
    $('plotterCanvasSection').hidden = !plotterTypes.some(type => ['watanabe', 'calcomp', 'tektronix'].includes(type));
    $('plotterClcSection').hidden = !plotterTypes.includes('clc');
    media?.setProfile(profile);
    const visibility = {
      printTab: printers.length > 0,
      punchTab: (profile.cardPunches || []).length > 0,
      plotterTab: plotterTypes.length > 0,
      terminalTab: inputs.length > 0,
      storageTab: profile.hostedStorage || profile.standaloneStorage,
      paperTapeTab: readers.length > 0 || punches.length > 0,
      cardReaderTab: (profile.cardReaders || []).length > 0
    };
    for (const [id, visible] of Object.entries(visibility)) {
      const button = $(id);
      if (button) button.closest('li').hidden = !visible;
    }
    const active = document.querySelector('.output-card .nav-link.active');
    if (active && active.closest('li')?.hidden) bootstrap.Tab.getOrCreateInstance($('manualTab')).show();
  };
  const requestSnapshot = async (includeMachineState = true) => {
    if (!ready || snapshotPending) return;
    const now = performance.now();
    if (state === 'Running') {
      if (now - lastRunningSnapshotRequest < 1000) return;
      lastRunningSnapshotRequest = now;
    }
    snapshotPending = true; snapshotStarted = now;
    if (!await command(includeMachineState ? 'snapshot' : 'devices', { memoryAddress, memoryCount: 32, decodeMemory: $('decodeMemory').checked })) snapshotPending = false;
  };
  const formatNumber = (value, sourceBase, bits = 15) => {
    const text = parseInt(value, sourceBase).toString(numberBase).toUpperCase();
    return numberBase === 10 ? text : text.padStart(Math.ceil(bits / (numberBase === 8 ? 3 : 4)), '0');
  };
  const addressName = () => ({ 8: 'octal', 10: 'decimal', 16: 'hexadecimal' }[numberBase]);
  const addressWidth = () => numberBase === 16 ? 4 : 5;
  const renderMemory = () => {
    $('memory').textContent = lastMemory.map(w => `${formatNumber(w.address, 8).padStart(addressWidth(), '0')}  ${formatNumber(w.hex, 16, 48)}${$('decodeMemory').checked && w.disassembly != null ? '  ' + Besm6Source.disassembly(w.disassembly, numberBase) : ''}`).join('\n');
  };
  const renderDetailedState = d => {
    lamps.updateDetail(d);
    ui('machineStateInfo', d ? `${d.memoryModel} / ${d.executionModel}`
      + (d.serviceRuntime === 'HostedDubna' ? ' · ' + t('Hosted Dubna services') : '')
      + (d.hardwareNanoseconds == null ? ' · ' + t('Read buffers require hardware mode') : ` · ${d.hardwareNanoseconds} ns`) : 'Состояние появится после загрузки машины.');
    const named = d?.registers ?? [];
    $('machineRegisters').textContent = d ? [
      ...[...d.buffers.filter(b => b.name === 'БРЧ'), ...d.buffers.filter(b => b.name !== 'БРЧ')].map(b => `${b.name}[${b.slot}] ${formatNumber(String(b.value), 10, 48)}${b.address == null ? '' : ' @' + formatNumber(String(b.address), 10, 16)}${b.active == null ? '' : ' · active=' + Number(b.active)}${b.ready == null ? '' : ' ready=' + Number(b.ready)}${b.pendingWrite == null ? '' : ' pendingWrite=' + Number(b.pendingWrite)}`),
      ...(d.controlFlags == null ? [] : [`УУ ${formatNumber(String(d.controlFlags),10)}`]),
      ...named.filter(r => r.group === 'Supervisor').map(r => `${r.name} ${formatNumber(String(r.value),10,r.width)}`),
      ...named.filter(r => r.group === 'Interrupts').map(r => `${r.name} ${formatNumber(String(r.value),10,r.width)}`),
      ...d.arithmeticCommands.map((value, i) => `БАК[${i}] ${formatNumber(String(value),10,24)}`),
      ...d.pageAssignment.map((value, i) => `РП[${i.toString(8)}] ${formatNumber(String(value),10)}`),
      ...(d.operandProtection == null ? [] : [`РЗ ${formatNumber(String(d.operandProtection),10,32)}`])
    ].join('\n') || 'В текущем режиме буферные регистры отсутствуют.' : '';
    panelPost('detail', d);
  };
  const renderMounts = () => renderRows('storageMounts', lastMounts.map(m => [m.kind, formatNumber(m.unit, 8, 6), m.words.toLocaleString(Besm6I18n.language), m.readOnly ? 'Read only' : 'Read / write']));
  const renderRegisters = d => {
    lamps.updateRegisters(d);
    lamps.setBase(numberBase);
    const fields = [['K', d ? `${formatNumber(d.k, 8)}${d.rightHalf ? ' R' : ' L'}` : '—'],
      ['A', d ? formatNumber(d.a, 16, 48) : '—'], ['Y', d ? formatNumber(d.y, 16, 48) : '—'],
      ['R', d ? formatNumber(d.r, 8, 6) : '—'], ['C', d ? formatNumber(d.c, 8) : '—'],
      ...Array.from({length: 16}, (_, i) => [`M${i}`, d ? formatNumber(d.m[i], 8) : '—'])];
    $('registers').replaceChildren(...fields.map(([name, value]) => {
      const item = document.createElement('div'); item.className = 'register';
      const key = document.createElement('dt'); key.textContent = name;
      const cell = document.createElement('dd'); cell.textContent = value;
      item.append(key, cell); return item;
    }));
    const count = d?.instructions ?? 0;
    ui('instructionCount', `${count} ${count === 1 ? 'instruction' : 'instructions'}`);
    const disassembly = d ? Besm6Source.disassembly(d.disassembly, numberBase) : '';
    $('disassembly').textContent = d ? `K ${formatNumber(d.k, 8)}: ${disassembly}` : '—';
    panelPost('registers', d);
  };
  const renderStatistics = d => {
    lastStatistics = d;
    $('statisticsPanel').hidden = !d;
    const fields = d ? [
      ['Instructions', d.completedInstructions.toLocaleString(Besm6I18n.language)],
      ['Elapsed', `${d.elapsedSeconds.toFixed(3)} s`],
      ['Throughput', `${(d.instructionsPerSecond / 1e6).toFixed(3)} MIPS`],
      ['Model time', d.modelSeconds == null ? '—' : `${d.modelSeconds.toFixed(6)} s`],
      ['Model cycles', d.modelCycles?.toLocaleString(Besm6I18n.language) ?? '—'],
      ['Allocated', `${d.allocatedBytes.toLocaleString(Besm6I18n.language)} bytes`],
      ['Gen 0 collections', d.gen0Collections.toLocaleString(Besm6I18n.language)]] : [];
    $('statisticsOutput').replaceChildren(...fields.map(([label, value]) => {
      const item = document.createElement('div'), key = document.createElement('dt'), text = document.createElement('dd');
      key.textContent = t(label); text.textContent = value; item.append(key, text); return item;
    }));
  };
  const clearMachine = () => {
    stopAutoStep();
    hasSnapshot = false;
    lastRegisters = null; lastMemory = []; lastMounts = [];
    lastDetailedState = null; renderDetailedState(null);
    pendingOutput.clear(); renderStatistics(null);
    punch.clear(); media?.clear(); ui('terminalMessage', '');
    terminalPending = false;
    renderRegisters(null);
    $('memory').textContent = '';
    printerBuffers.clear(); terminalBuffers.clear(); terminalBuffers.set('terminal', []);
    paperPunchBytes.clear(); cardReaderState.clear(); plotterClcWords = [];
    $('printOutput').textContent = ''; $('esPrintOutput').textContent = '';
    $('punchOutput').textContent = ''; $('terminalOutput').textContent = '';
    $('paperPunchOutput').textContent = ''; $('plotterClcOutput').textContent = '';
    $('paperPunchCount').textContent = t('{count} bytes', { count: 0 });
    $('plotterClcInfo').textContent = t('{count} words', { count: 0 });
    renderPaperReaders(); renderCardReaders();
    snapshotPending = false; memoryAddress = -1; $('address').value = '';
    lastRunningSnapshotRequest = -Infinity;
    plotterPage = 0; plotter.reset(); renderPlotter();
    $('storageMounts').replaceChildren(); $('storageFiles').replaceChildren();
  };
  connection.on('sessionReady', id => { ready = true; openPanelChannel(id); ui('connection', 'Connected'); refreshButtons(); });
  connection.on('uploaded', name => {
    uploaded = true; ui('fileName', name); jobQueue = []; renderJobQueue(); refreshButtons();
  });
  connection.on('jobQueued', name => {
    jobQueue.push(name); ui('jobQueueMessage', t('Task queued: {name}', { name })); renderJobQueue();
  });
  connection.on('jobOptions', options => {
    selectJobFormat(options.format);
    for (const [field, id] of [['speed','speed'], ['instructionLimit','instructionLimit']])
      if (options[field] != null) $(id).value = String(options[field]);
    if (options.machineModel != null) {
      const incoming = String(options.machineModel);
      const selected = $('machineModel').value;
      if (incoming === 'os-boot') {
        if (!osProfiles[selected]) {
          const fallback = profilesById['os-dubna-card'] || Object.values(profilesById).find(profile => profile.osProfile);
          if (fallback) $('machineModel').value = fallback.id;
        }
      } else $('machineModel').value = incoming;
    }
    for (const id of ['guestClock','jit','statistics','autoRefresh','decodeMemory'])
      if (options[id] != null) $(id).checked = options[id];
    if (options.mode != null) document.querySelector(`input[name=mode][value="${options.mode}"]`).checked = true;
    if (options.speed != null) $('wallClockLimit').value = '0';
    window.dispatchEvent(new Event('exampleSelectionChanged'));
  });
  connection.on('mediaUploaded', data => media.uploaded(data));
  connection.on('workerEvent', event => {
    const d = event.data;
    switch (event.type) {
      case 'state': setState(d.status); break;
      case 'peripherals': applyPeripheralProfile(d); break;
      case 'output': appendOutput(d.channel, d.text); break;
      case 'punchcard': punch.append(d); break;
      case 'paperPunch': appendPaperPunch(d); break;
      case 'cardReader': updateCardReader(d); break;
      case 'plotterWord': appendPlotterWord(d); break;
      case 'mediaView':
        media.display(d);
        if (d.loadedAddress != null) { memoryAddress = d.loadedAddress; $('address').value = memoryAddress.toString(numberBase).toUpperCase(); }
        break;
      case 'inputRequest': {
        const target = $('terminalTarget');
        if ([...target.options].some(option => option.value === 'terminal')) target.value = 'terminal';
        else if (target.options.length) target.value = target.options[0].value;
        ui('terminalMessage', 'Программа ждёт строку ввода.');
        bootstrap.Tab.getOrCreateInstance($('terminalTab')).show(); $('terminalInput').focus();
        break;
      }
      case 'inputAccepted': terminalPending = false; $('terminalInput').value = ''; ui('terminalMessage', 'Строка передана устройству.'); refreshButtons(); break;
      case 'registers': {
        hasSnapshot = true;
        lastRegisters = d;
        renderRegisters(d);
        refreshButtons();
        break;
      }
      case 'memory':
        lastMemory = d.words; renderMemory();
        break;
      case 'machineRegisters': lastDetailedState = d; renderDetailedState(d); break;
      case 'plotter':
        if (plotterPage !== d.page) { plotterPage = d.page; schedulePlotter(); }
        break;
      case 'storage':
        media.storage(d);
        lastMounts = d.mounts; renderMounts();
        renderRows('storageFiles', d.files.map(f => [f.name, f.bytes.toLocaleString(Besm6I18n.language)]));
        snapshotPending = false;
        break;
      case 'commandError':
        stopAutoStep(); terminalPending = false; refreshButtons(); showError(d); break;
      case 'error': stopAutoStep(); refreshButtons(); showError(d); break;
      case 'reset':
        liveOsProfile = null; startedProfile = null; startedKeepOs = false;
        clearMachine(); ui('error', ''); break;
      case 'statistics': renderStatistics(d); break;
      case 'completed':
        stopAutoStep();
        if (d.success && startedProfile && profilesById[startedProfile]?.osProfile && startedKeepOs)
          liveOsProfile = startedProfile;
        else liveOsProfile = null;
        refreshButtons();
        if (!d.success) showError({message: d.errorMessage || (d.limitExceeded ? 'Instruction or time limit reached.' : 'Execution failed.')});
        break;
    }
  });
  connection.onreconnecting(() => {
    ready = false; uploaded = false; liveOsProfile = null; startedProfile = null; startedKeepOs = false;
    closePanelChannel();
    media.sessionLost();
    $('file').value = '';
    ui('fileName', 'Connection lost. Upload the job again after reconnecting.');
    clearMachine(); setState('Idle');
    ui('connection', 'Reconnecting…');
  });
  connection.onreconnected(() => { if (!ready) ui('connection', 'Connecting session…'); });
  connection.onclose(e => { stopAutoStep(); closePanelChannel(); ready = false; ui('connection', 'Disconnected'); if (e) showError(e); refreshButtons(); });
  async function upload(file) {
    if (!file || !ready || uploading || activeStates.has(state)) return;
    uploaded = false;
    refreshButtons();
    if (!/\.(dub|json)$/i.test(file.name) || file.size > 10_000_000 || !file.size) {
      ui('fileName', 'No valid job selected');
      showError({message: 'Select a .dub or .json file between 1 byte and 10 MB.'}); return;
    }
    uploading = true; refreshButtons();
    ui('fileName', `Uploading ${file.name}…`);
    try {
      const bytes = new Uint8Array(await file.arrayBuffer());
      let binary = '';
      for (let i = 0; i < bytes.length; i += 8192)
        binary += String.fromCharCode(...bytes.subarray(i, i + 8192));
      await connection.invoke('UploadWithModel', btoa(binary), file.name, currentMachineModel());
      ui('error', '');
    }
    catch (e) { showError(e); ui('fileName', 'Upload failed'); }
    finally { uploading = false; refreshButtons(); }
  }
  $('file').addEventListener('change', e => upload(e.target.files[0]));
  $('queueAdd').addEventListener('click', () => { if (!$('queueAdd').disabled) $('queueFile').click(); });
  $('queueFile').addEventListener('change', async e => {
    const files = [...e.target.files]; e.target.value = '';
    if (!files.length || !ready || uploading) return;
    if (files.some(file => !/\.dub$/i.test(file.name) || !file.size || file.size > 10_000_000)) {
      showError({ message: t('Select .dub task files up to 10 MB.') }); return;
    }
    uploading = true; refreshButtons();
    try {
      for (const file of files) {
        ui('jobQueueMessage', t('Queueing {name}…', { name: file.name }));
        const bytes = new Uint8Array(await file.arrayBuffer());
        let binary = '';
        for (let i = 0; i < bytes.length; i += 8192) binary += String.fromCharCode(...bytes.subarray(i, i + 8192));
        await connection.invoke('QueueJob', btoa(binary), file.name, $('machineModel').value);
      }
      ui('error', '');
    } catch (error) { showError(error); ui('jobQueueMessage', t('Queue upload failed')); }
    finally { uploading = false; refreshButtons(); }
  });
  $('machineModel').addEventListener('change', async () => {
    if (!ready || uploading) return;
    const selected = $('machineModel').value;
    if (osProfiles[selected]) { await applyOsProfile(selected); return; }
    applyProfileDefaults(profilesById[selected]);
    window.dispatchEvent(new Event('exampleSelectionChanged'));
  });
  window.addEventListener('exampleSelectionChanged', refreshButtons);
  window.addEventListener('sourceChanged', refreshButtons);
  for (const id of ['sourceLoad', 'sourceRun']) $(id).addEventListener('click', async () => {
    if ($(id).disabled) return;
    uploading = true; refreshButtons(); let loaded = false;
    try {
      const text = $('sourceText').value;
      await connection.invoke('UploadTextWithModel', text, currentMachineModel());
      $('file').value = ''; ui('error', ''); loaded = true;
    }
    catch (error) { showError(error); }
    finally { uploading = false; refreshButtons(); }
    if (loaded && id === 'sourceRun') $('run').click();
  });
  $('terminalForm').addEventListener('submit', async event => {
    event.preventDefault(); if ($('terminalSend').disabled) return;
    terminalPending = true; refreshButtons();
    if (!await command('input', { text: $('terminalInput').value, inputTarget: $('terminalTarget').value })) { terminalPending = false; refreshButtons(); }
  });
  media = new Besm6Media(command, async file => {
    const bytes = new Uint8Array(await file.arrayBuffer()); let binary = '';
    for (let i = 0; i < bytes.length; i += 8192) binary += String.fromCharCode(...bytes.subarray(i, i + 8192));
    await connection.invoke('UploadMedia', btoa(binary), file.name);
  }, showError);
  for (const id of ['exampleLoad', 'exampleRun']) $(id).addEventListener('click', async () => {
    const example = $('exampleSelect').value;
    if (!example || $(id).disabled) return;
    uploading = true; refreshButtons();
    let loaded = false, submittedLive = false;
    try {
      if (isLiveOs() && /\.dub$/i.test(example)) {
        await connection.invoke('SubmitLiveJob', example);
        submittedLive = true;
      } else {
        await connection.invoke('LoadExampleWithModel', example, currentMachineModel());
      }
      $('file').value = ''; ui('error', ''); loaded = true;
    } catch (error) { showError(error); }
    finally { uploading = false; refreshButtons(); }
    if (loaded && id === 'exampleRun' && !submittedLive) $('run').click();
  });
  const drop = $('dropzone');
  ['dragenter', 'dragover'].forEach(name => drop.addEventListener(name, e => { e.preventDefault(); if (!$('file').disabled) drop.classList.add('dragging'); }));
  ['dragleave', 'drop'].forEach(name => drop.addEventListener(name, e => { e.preventDefault(); drop.classList.remove('dragging'); }));
  drop.addEventListener('drop', e => upload(e.dataTransfer.files[0]));
  $('run').addEventListener('click', async () => {
    if ($('run').disabled) return;
    if (jobFormat === 'json' && !['supervisor-functional', 'supervisor-hardware', 'native', 'os-boot', 'native-boot'].includes(currentMachineModel())) {
      showError({message: 'Загружена конфигурация машины .json. Выберите Supervisor — functional, hardware, Native или Native OS Dubna.'});
      return;
    }
    const instructionLimit = Number($('instructionLimit').value);
    const wallClockLimitMs = Math.round(Number($('wallClockLimit').value) * 1000);
    if (!$('instructionLimit').value.trim() || !$('wallClockLimit').value.trim()
      || !$('instructionLimit').checkValidity() || !$('wallClockLimit').checkValidity()
      || !Number.isInteger(instructionLimit) || instructionLimit < 0 || instructionLimit > 1_000_000_000
      || !Number.isInteger(wallClockLimitMs) || wallClockLimitMs < 0 || wallClockLimitMs > 3_600_000) {
      showError({message: 'Use 0–1,000,000,000 instructions (0 = unlimited) and a time limit from 0 to 3,600 seconds.'}); return;
    }
    activeMode = document.querySelector('input[name=mode]:checked').value;
    const speed = $('speed').value;
    const guestClock = $('guestClock').checked;
    const statistics = $('statistics').checked;
    const jit = $('jit').checked;
    const selectedProfile = $('machineModel').value;
    liveOsProfile = null;
    startedProfile = Object.hasOwn(osProfiles, selectedProfile) ? selectedProfile : null;
    startedKeepOs = $('keepOsReady').checked;
    clearMachine(); ui('error', '');
    setState('Loading');
    if (!await command('start', { mode: activeMode, speed, guestClock, statistics, jit, instructionLimit, wallClockLimitMs, machineModel: currentMachineModel(), decodeMemory: $('decodeMemory').checked, keepOsReady: startedKeepOs })) setState('Idle');
  });
  for (const [id, nextState] of [['pause', 'Pausing'], ['resume', 'Running'], ['step', 'Stepping'], ['stop', 'Stopping'], ['reset', 'Resetting']])
    $(id).addEventListener('click', async () => {
      if ($(id).disabled) return;
      if (id === 'pause' && $('autoStep').checked) { stopAutoStep(); refreshButtons(); return; }
      stopAutoStep();
      const previous = state; setState(nextState);
      if (!await command(id)) setState(previous);
    });
  $('autoStep').addEventListener('change', () => { refreshButtons(); scheduleAutoStep(); });
  $('stepDelay').addEventListener('input', () => { clearTimeout(autoStepTimer); autoStepTimer = 0; });
  $('stepDelay').addEventListener('change', scheduleAutoStep);
  const inspect = () => {
    if ($('inspect').disabled) return;
    const text = $('address').value.trim();
    const address = text ? parseInt(text, numberBase) : -1;
    const valid = { 8: /^[0-7]+$/, 10: /^[0-9]+$/, 16: /^[0-9a-f]+$/i }[numberBase];
    if (text && (!valid.test(text) || address > 32767)) { showError({message: `Enter a ${addressName()} address from 0 to ${(32767).toString(numberBase).toUpperCase()}.`}); return; }
    memoryAddress = address;
    snapshotPending = false;
    requestSnapshot();
  };
  $('inspect').addEventListener('click', inspect);
  $('address').addEventListener('keydown', e => { if (e.key === 'Enter') { e.preventDefault(); inspect(); } });
  $('plotterType').addEventListener('change', renderPlotter);
  $('plotterTab').addEventListener('shown.bs.tab', renderPlotter);
  $('printerUnit').addEventListener('change', () =>
    showBuffer($('printOutput'), printerBuffers, printerChannel('adpu', Number($('printerUnit').value))));
  $('esPrinterUnit').addEventListener('change', () =>
    showBuffer($('esPrintOutput'), printerBuffers, printerChannel('es', Number($('esPrinterUnit').value))));
  $('paperPunchUnit').addEventListener('change', updatePaperPunch);
  $('terminalLine').addEventListener('change', () =>
    showBuffer($('terminalOutput'), terminalBuffers, $('terminalLine').value));
  window.addEventListener('languagechange', () => { if (peripheralProfile) applyPeripheralProfile(peripheralProfile); });
  $('numberBase').addEventListener('change', () => {
    const draft = $('address').value.trim(), oldBase = numberBase;
    numberBase = Number($('numberBase').value);
    panelPost('base', numberBase);
    if (draft && { 8: /^[0-7]+$/, 10: /^[0-9]+$/, 16: /^[0-9a-f]+$/i }[oldBase].test(draft))
      $('address').value = parseInt(draft, oldBase).toString(numberBase).toUpperCase();
    $('address').placeholder = t(`Address (${({8:'OCT',10:'DEC',16:'HEX'})[numberBase]})`);
    $('address').setAttribute('aria-label', t(`Memory address in ${addressName()}`));
    $('address').inputMode = numberBase === 16 ? 'text' : 'numeric';
    document.querySelector('#storageMounts').closest('table').querySelectorAll('th')[1].textContent = t('Unit');
    renderRegisters(lastRegisters); renderMemory(); renderMounts();
    renderDetailedState(lastDetailedState);
    media.setBase(numberBase);
  });
  $('autoRefresh').addEventListener('change', () => {
    $('panelLive').checked = $('autoRefresh').checked;
    if ($('autoRefresh').checked && state === 'Running') requestSnapshot();
  });
  $('panelLive').addEventListener('change', () => {
    $('autoRefresh').checked = $('panelLive').checked;
    $('autoRefresh').dispatchEvent(new Event('change'));
  });
  $('panelRefresh').addEventListener('click', () => requestSnapshot());
  $('panelTab').addEventListener('shown.bs.tab', () => {
    lamps.render();
    if (ready && (hasSnapshot || ['Running', 'Paused'].includes(state))) requestSnapshot();
  });
  $('panelVisualize').addEventListener('click', event => {
    event.preventDefault();
    if (sessionId) window.open($('panelVisualize').href, '_blank', 'noopener');
  });
  $('decodeMemory').addEventListener('change', () => { renderMemory(); if (ready && hasSnapshot && state !== 'Loading') requestSnapshot(); });
  $('machineTemplate').addEventListener('click', async () => {
    try {
      const response = await fetch('/api/machine-template'); if (!response.ok) throw new Error('Cannot load machine template.');
      $('sourceText').value = await response.text(); $('sourceText').dispatchEvent(new Event('input'));
      if (!$('machineModel').disabled) $('machineModel').value = 'supervisor-hardware';
    } catch (error) { showError(error); }
  });

  // При выборе примера: автоматически заполняем исходный текст, подставляем профиль машины и загружаем в фон
  window.addEventListener('exampleContentLoaded', async (e) => {
    const { id, text } = e.detail;
    $('sourceText').value = text;
    $('sourceText').dispatchEvent(new Event('input'));
    selectJobFormat(id.endsWith('.json') ? 'json' : 'dub');
    if (isLiveOs() && /\.dub$/i.test(id)) return;
    if (ready && !uploading && !activeStates.has(state)) {
      try {
        uploading = true; refreshButtons();
        await connection.invoke('LoadExampleWithModel', id, currentMachineModel());
        $('file').value = ''; $('error').textContent = '';
      } catch (error) { showError(error); }
      finally { uploading = false; refreshButtons(); }
    }
  });

  // При смене профиля/режима машины — перефильтровать примеры.

  const refreshTimer = setInterval(() => {
    if (ready && state === 'Running') {
      if (snapshotPending && performance.now() - snapshotStarted > 1500) snapshotPending = false;
      requestSnapshot($('autoRefresh').checked || performance.now() < panelWatchUntil);
    }
  }, 1000);
  // Console and mirror share the same one-second diagnostic budget during RUN.
  window.addEventListener('pagehide', () => {
    stopAutoStep(); closePanelChannel(); clearInterval(refreshTimer);
  });
  window.addEventListener('languagechange', () => {
    $('address').placeholder = t(`Address (${({8:'OCT',10:'DEC',16:'HEX'})[numberBase]})`);
    $('address').setAttribute('aria-label', t(`Memory address in ${addressName()}`));
    document.querySelector('#storageMounts').closest('table').querySelectorAll('th')[1].textContent = t('Unit');
    renderRegisters(lastRegisters); renderDetailedState(lastDetailedState);
    renderStatistics(lastStatistics); renderMounts(); renderPlotter(); punch.render();
    media.options(); if (media.view) media.display(media.view);
    lamps.schedule();
  });
  clearMachine(); refreshButtons();
  fetch('/api/profiles')
    .then(response => { if (!response.ok) throw new Error('Cannot load profiles.'); return response.json(); })
    .then(profiles => { populateProfiles(profiles); refreshButtons(); connection.start().catch(showError); })
    .catch(error => { showError(error); connection.start().catch(showError); });
})();
