(() => {
  'use strict';

  const THEMES = ['obsidian', 'crimson', 'oled', 'cyberpunk', 'aurora', 'titanium', 'sakura', 'daylight'];

  const state = {
    activeView: 'overview',
    paused: false,
    uptimeSec: 0,
    sessionSamples: 0,
    miniHudOpen: false,
    identity: null,
    settings: {
      samplingIntervalMs: 2000,
      retentionDays: 0,
      theme: 'obsidian',
      tempUnit: 'C',
      netUnit: 'auto',
      trayBadgeMode: 'cpu',
      fanMode: 'auto',
      manualCpuFanPct: 55,
      manualGpuFanPct: 55,
      customCpuTemps: [40, 55, 64, 73, 80, 88],
      customCpuDuties: [35, 44, 54, 65, 78, 92],
      customGpuTemps: [40, 55, 61, 68, 75, 83],
      customGpuDuties: [0, 42, 52, 64, 78, 92],
      enableDndOverlayAlert: true,
      lowFanWarningEnabled: true,
      lowFanAlertCpuC: 82,
      lowFanAlertGpuC: 76,
      autoRestoreFanOnCriticalTemp: true,
      syncFanWithPowerPlan: true
    },
    fanControl: null,
    current: null,
    liveBuffer: [],
    recentEvents: [],
    windowsSchemes: [],
    msiScenarios: [],
    displayInfo: null,
    drives: [],
    sensorCatFilter: '',
    activeSession: null,
    sessions: [],
    benchmark: null,
    diagnostics: null,
    sensors: [],
    sessionCpuMin: Infinity,
    sessionCpuMax: -Infinity,
    sessionGpuMin: Infinity,
    sessionGpuMax: -Infinity,

    // Overview Interactive Chart State
    ovRangeMs: 0, // 0 = Live buffer, >0 = historical DB query
    ovHistoryPoints: [],
    ovRightMetric: 'fan', // fan, load, power, clock, none
    ovChartFrozen: false,

    // Fan Curve Editor State
    editingCurveChannel: 'cpu', // cpu or gpu
    editCpuTemps: [40, 55, 64, 73, 80, 88],
    editCpuDuties: [35, 44, 54, 65, 78, 92],
    editGpuTemps: [40, 55, 61, 68, 75, 83],
    editGpuDuties: [0, 42, 52, 64, 78, 92],
    curveDirty: false,
    draggingNodeIdx: -1,

    // Stress Lab
    stressMode: 'combined_soak',
    stressDurationSec: 60,
    stressIntensityPct: 100,
    stressChartSource: 'run',   // 'run' (Selected/Last Benchmark Run) or 'live' (Rolling Live Buffer)
    stressRightMetric: 'power', // 'power', 'fan', 'clock', 'load'
    selectedBenchmarkId: 0,
    selectedBenchmarkMeta: null,
    stressReplayPoints: [],

    // Graphs View
    graphMode: 'combined',
    selectedPresetMs: 300000,
    customFromTs: 0,
    customToTs: 0,
    historyPoints: [],
    historyEvents: [],
    historyResolution: 'raw',
    sharedHoverTs: null,
    dragZoom: { active: false, canvasId: null, startX: 0, curX: 0 }
  };

  const SERIES_META = {
    cpuTempC:    { label: 'CPU Temp',  unit: '°C',  color: '#38bdf8', axis: 'left',  unitKey: 'C',   get: p => p.cpuTempC },
    gpuTempC:    { label: 'GPU Temp',  unit: '°C',  color: '#10b981', axis: 'left',  unitKey: 'C',   get: p => p.gpuTempC > 1 ? p.gpuTempC : null },
    ssdTempC:    { label: 'SSD Temp',  unit: '°C',  color: '#fb7185', axis: 'left',  unitKey: 'C',   get: p => p.ssdTempC > 1 ? p.ssdTempC : null },
    cpuPowerW:   { label: 'CPU Power', unit: 'W',   color: '#f59e0b', axis: 'right', unitKey: 'W',   get: p => p.cpuPowerW },
    gpuPowerW:   { label: 'GPU Power', unit: 'W',   color: '#eab308', axis: 'right', unitKey: 'W',   get: p => p.gpuPowerW },
    cpuFanRpm:   { label: 'Fan 1 RPM', unit: 'RPM', color: '#f59e0b', axis: 'right', unitKey: 'RPM', get: p => p.cpuFanRpm || 0 },
    gpuFanRpm:   { label: 'Fan 2 RPM', unit: 'RPM', color: '#a78bfa', axis: 'right', unitKey: 'RPM', get: p => p.gpuFanRpm || 0 },
    cpuClockGhz: { label: 'CPU Clock', unit: 'GHz', color: '#a78bfa', axis: 'right', unitKey: 'GHz', get: p => +(p.cpuClockMhz / 1000).toFixed(2) },
    cpuLoadPct:  { label: 'CPU Load',  unit: '%',   color: '#f472b6', axis: 'right', unitKey: '%',   get: p => p.cpuLoadPct },
    gpuLoadPct:  { label: 'GPU Load',  unit: '%',   color: '#2dd4bf', axis: 'right', unitKey: '%',   get: p => p.gpuLoadPct }
  };

  const $ = id => document.getElementById(id);

  // Expose view switcher for native C# DND alert banner ("Fan Studio" button)
  window.__switchAppView = viewName => switchView(viewName);

  function toDispTemp(c) {
    return state.settings?.tempUnit === 'F' ? (c * 9 / 5 + 32) : c;
  }
  function tempSym() {
    return state.settings?.tempUnit === 'F' ? '°F' : '°C';
  }
  function syncTempUnitLabels() {
    const sym = tempSym();
    document.querySelectorAll('.unit-temp').forEach(el => { el.textContent = sym; });
    document.querySelectorAll('[data-scale-c]').forEach(el => {
      const cVal = Number(el.dataset.scaleC);
      if (Number.isFinite(cVal)) el.textContent = `${toDispTemp(cVal).toFixed(0)}°`;
    });
    if ($('gsOver85Lbl')) $('gsOver85Lbl').textContent = `≥${toDispTemp(85).toFixed(0)}°`;
    if ($('stackTempTitle')) $('stackTempTitle').textContent = `Temperatures (${toDispTemp(20).toFixed(0)}${sym} – ${toDispTemp(100).toFixed(0)}${sym})`;
  }
  function getCustomAbRange() {
    const fA = new Date($('abFromA')?.value).getTime();
    const tA = new Date($('abToA')?.value).getTime();
    const fB = new Date($('abFromB')?.value).getTime();
    const tB = new Date($('abToB')?.value).getTime();
    if ([fA, tA, fB, tB].some(isNaN) || tA <= fA || tB <= fB) return null;
    return { fromA: fA, toA: tA, labelA: 'Custom A', fromB: fB, toB: tB, labelB: 'Custom B' };
  }
  function fmtRateKbps(kibPerSec, forceMode) {
    const mode = forceMode || state.settings?.netUnit || 'mbps';
    const bytesPerSec = kibPerSec * 1024.0;
    if (mode === 'mbps') {
      const kbpsBits = (bytesPerSec * 8.0) / 1000.0;
      return kbpsBits >= 1000.0
        ? `${(kbpsBits / 1000.0).toFixed(2)} Mbps`
        : `${kbpsBits.toFixed(0)} Kbps`;
    }
    return kibPerSec >= 1024.0
      ? `${(kibPerSec / 1024.0).toFixed(2)} MB/s`
      : `${kibPerSec.toFixed(1)} KB/s`;
  }

  function applyTheme(themeName) {
    let normalized = themeName;
    if (normalized === 'emerald') normalized = 'aurora';
    const t = THEMES.includes(normalized) ? normalized : 'obsidian';
    document.documentElement.setAttribute('data-theme', t);
    document.querySelectorAll('#themeSwatches .theme-card').forEach(c => {
      c.classList.toggle('active', c.dataset.themePick === t);
    });
    if (state.activeView === 'overview') renderOverviewChart();
    else if (state.activeView === 'fans') renderFanCurveCanvas();
    else if (state.activeView === 'graphs') renderGraphViewCharts();
    else if (state.activeView === 'stress') renderStressLiveChart();
  }

  // ---------- Native WebView2 IPC Bridge (+ Fetch Fallback) ----------
  window.__jsErrors = [];
  window.__crossspaceErrors = window.__jsErrors;
  window.addEventListener('error', ev => window.__jsErrors.push(String(ev.message || ev.error)));
  window.addEventListener('unhandledrejection', ev => window.__jsErrors.push(String(ev.reason)));

  let _ipcSeq = 1;
  const _ipcPending = new Map();
  let _pollLiveInFlight = false;
  let _diagInFlight = false;
  let _sensorsInFlight = false;
  let _settingsSaveInFlight = 0;
  let _ovHistSeq = 0;
  let _histSeq = 0;
  let _replaySeq = 0;
  let _abCompareSeq = 0;
  const safeFiniteNum = (val, fallback) => {
    const n = Number(val);
    return Number.isFinite(n) ? n : fallback;
  };
  const SLOW_IPC_ROUTES = ['/api/updates/check', '/api/db/vacuum', '/api/export', '/api/ram/optimize', '/api/diagnostics'];
  if (window.chrome && window.chrome.webview) {
    window.chrome.webview.addEventListener('message', ev => {
      try {
        const msg = typeof ev.data === 'string' ? JSON.parse(ev.data) : ev.data;
        if (msg && msg.id && _ipcPending.has(msg.id)) {
          const resolve = _ipcPending.get(msg.id);
          _ipcPending.delete(msg.id);
          resolve({
            ok: msg.status >= 200 && msg.status < 300,
            status: msg.status || 0,
            payload: msg.payload ?? null,
            error: msg.error || null
          });
        }
      } catch (err) {
        window.__jsErrors.push(String(err));
      }
    });
  }

  function ipcCall(method, url, bodyObj) {
    if (window.chrome && window.chrome.webview) {
      const isSlow = SLOW_IPC_ROUTES.some(p => url.startsWith(p));
      const timeoutMs = isSlow ? 25000 : 10000;
      return new Promise(resolve => {
        const id = _ipcSeq++;
        const timer = setTimeout(() => {
          if (_ipcPending.has(id)) {
            _ipcPending.delete(id);
            resolve({ ok: false, status: 408, payload: null, error: 'IPC timeout' });
          }
        }, timeoutMs);
        _ipcPending.set(id, val => {
          clearTimeout(timer);
          resolve(val);
        });
        window.chrome.webview.postMessage(JSON.stringify({
          id,
          method,
          url,
          body: bodyObj ? JSON.stringify(bodyObj) : ''
        }));
      });
    }
    return null;
  }

  async function getJson(url) {
    if (window.chrome && window.chrome.webview) {
      const ipcRes = await ipcCall('GET', url, null);
      return (ipcRes && ipcRes.ok) ? ipcRes.payload : null;
    }
    try { const r = await fetch(url, { cache: 'no-store' }); return r.ok ? await r.json() : null; }
    catch { return null; }
  }
  async function postJson(url, body) {
    if (window.chrome && window.chrome.webview) {
      const ipcRes = await ipcCall('POST', url, body || {});
      return (ipcRes && ipcRes.ok) ? ipcRes.payload : null;
    }
    try {
      const r = await fetch(url, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body || {}) });
      return r.ok ? await r.json() : null;
    } catch { return null; }
  }

  // ---------- Interactive Bindings ----------
  function initBindings() {
    document.querySelectorAll('.nav-btn').forEach(btn => {
      btn.addEventListener('click', () => switchView(btn.dataset.view));
    });
    document.querySelectorAll('[data-jump-view]').forEach(el => {
      el.addEventListener('click', e => {
        e.stopPropagation();
        switchView(el.dataset.jumpView);
      });
    });

    // Frameless Combined Title Bar Drag (4px threshold so double-click never gets swallowed!), Double-Click Maximize & Edge/Corner Resize
    const sendWinCmd = winCmd => {
      if (window.chrome && window.chrome.webview) {
        window.chrome.webview.postMessage(JSON.stringify({ winCmd }));
      }
    };

    const getEdgeResizeZone = (clientX, clientY) => {
      if (window.__winIsMaximized) return null;
      const w = window.innerWidth, h = window.innerHeight;
      const edge = 6, corner = 13;
      const l = clientX < edge, r = clientX > w - edge, t = clientY < edge, b = clientY > h - edge;
      const cl = clientX < corner, cr = clientX > w - corner, ct = clientY < corner, cb = clientY > h - corner;
      if ((t && cl) || (l && ct)) return { cmd: 'resize_tl', cur: 'nwse-resize' };
      if ((t && cr) || (r && ct)) return { cmd: 'resize_tr', cur: 'nesw-resize' };
      if ((b && cl) || (l && cb)) return { cmd: 'resize_bl', cur: 'nesw-resize' };
      if ((b && cr) || (r && cb)) return { cmd: 'resize_br', cur: 'nwse-resize' };
      if (l) return { cmd: 'resize_l', cur: 'ew-resize' };
      if (r) return { cmd: 'resize_r', cur: 'ew-resize' };
      if (t) return { cmd: 'resize_t', cur: 'ns-resize' };
      if (b) return { cmd: 'resize_b', cur: 'ns-resize' };
      return null;
    };

    window.addEventListener('mousemove', e => {
      const rz = getEdgeResizeZone(e.clientX, e.clientY);
      document.documentElement.style.cursor = rz ? rz.cur : '';
    });

    window.addEventListener('mousedown', e => {
      if (e.button !== 0) return;
      const rz = getEdgeResizeZone(e.clientX, e.clientY);
      if (rz) {
        e.preventDefault();
        e.stopPropagation();
        sendWinCmd(rz.cmd);
      }
    }, true);

    const bindDragRegion = el => {
      if (!el) return;
      let dragCandidate = false;
      let startX = 0, startY = 0;

      el.addEventListener('mousedown', e => {
        if (e.button !== 0) return;
        if (getEdgeResizeZone(e.clientX, e.clientY)) return;
        if (e.target.closest('button, select, input, .no-drag')) return;

        // Second click of a double-click -> immediately Maximize / Restore!
        if (e.detail >= 2) {
          dragCandidate = false;
          e.preventDefault();
          sendWinCmd('max');
          return;
        }

        dragCandidate = true;
        startX = e.screenX;
        startY = e.screenY;
      });

      window.addEventListener('mousemove', e => {
        if (!dragCandidate) return;
        if ((e.buttons & 1) === 0) { dragCandidate = false; return; }
        if (Math.hypot(e.screenX - startX, e.screenY - startY) >= 4) {
          dragCandidate = false;
          sendWinCmd('drag');
        }
      });

      window.addEventListener('mouseup', () => { dragCandidate = false; });
    };
    bindDragRegion($('unifiedTitlebar'));
    bindDragRegion($('brandEmblemDrag'));

    $('btnWinMin').addEventListener('click', () => sendWinCmd('min'));
    $('btnWinMax').addEventListener('click', () => sendWinCmd('max'));
    $('btnWinClose').addEventListener('click', () => sendWinCmd('close'));

    // Topbar actions
    $('btnCycleTheme').addEventListener('click', async () => {
      if (!state._loadedInitialSettings) return;
      const idx = (THEMES.indexOf(state.settings?.theme || 'obsidian') + 1) % THEMES.length;
      const nextTheme = THEMES[idx];
      state.settings.theme = nextTheme;
      applyTheme(nextTheme);
      _settingsSaveInFlight++;
      try {
        const saved = await postJson('/api/settings', state.settings);
        if (saved) state.settings = saved;
      } finally {
        _settingsSaveInFlight--;
      }
    });

    // MSI User Scenario Dropdown (Bidirectionally synced with MSI Center & Hardware EC)
    $('msiScenarioSelect').addEventListener('change', async e => {
      const rawVal = e.target.value;
      e.target.blur();
      if (rawVal !== '') {
        const res = await postJson('/api/msi/scenario', { id: parseInt(rawVal, 10) });
        if (res) {
          if (res.msiScenarios) state.msiScenarios = res.msiScenarios;
          if (res.windowsSchemes) state.windowsSchemes = res.windowsSchemes;
          applyFanApiResponse(res);
        }
      }
    });

    // Integrated Stage Mode Ribbon (1-to-1 with all 5 MSI User Scenarios + Cooler Boost, EC Fan Modes, or Universal Windows Power Plans!)
    document.querySelectorAll('#stageFanRibbon .stage-mode-tab').forEach(btn => {
      btn.addEventListener('click', async e => {
        const isMsi = !!state.identity?.isMsiHardware;
        const canCtrl = !!state.identity?.canControlFans;
        const msiIdAttr = btn.dataset.msiId;

        if (!isMsi && !canCtrl) {
          if (btn.dataset.winGuid) {
            e.stopPropagation();
            const res = await postJson('/api/power/activate', { guid: btn.dataset.winGuid });
            if (res) {
              if (res.windowsSchemes) state.windowsSchemes = res.windowsSchemes;
              applyFanApiResponse(res);
            }
            return;
          }
          if (btn.dataset.jumpView) {
            switchView(btn.dataset.jumpView);
          }
          return;
        }

        // On MSI hardware, clicking Extreme Perf (1), Balanced (2), Silent (3), Super Battery (4), or User Custom (5)
        // directly selects that exact MSI Scenario! (Clicking User Custom when already in mode 5 opens Fan Studio.)
        if (isMsi && msiIdAttr) {
          const targetId = parseInt(msiIdAttr, 10);
          const curMsiId = state.current?.msiScenarioId ?? 2;
          if (targetId === 5 && curMsiId === 5) {
            switchView('fans');
            return;
          }
          e.stopPropagation();
          const res = await postJson('/api/msi/scenario', { id: targetId });
          if (res) applyFanApiResponse(res);
          return;
        }

        if (btn.dataset.qfan) {
          e.stopPropagation();
          const clickedMode = btn.dataset.qfan;
          const curBoost = state.fanControl?.mode === 'cooler_boost' || state.fanControl?.coolerBoostActive;
          const mode = (clickedMode === 'cooler_boost' && curBoost) ? 'auto' : clickedMode;
          const res = await postJson('/api/fans/apply', { mode, syncScenario: true });
          if (res) applyFanApiResponse(res);
        }
      });
    });

    $('btnTopResetPeaks').addEventListener('click', async () => {
      await postJson('/api/sensors/reset', {});
      state.sessionCpuMin = Infinity;
      state.sessionCpuMax = -Infinity;
      state.sessionGpuMin = Infinity;
      state.sessionGpuMax = -Infinity;
      await pollLive();
    });

    $('btnOvRamClean').addEventListener('click', e => {
      e.stopPropagation();
      runRamOptimizer('sideRamToast');
    });
    $('btnSettingsRamClean').addEventListener('click', () => runRamOptimizer('settingsRamResult'));

    $('btnMiniHudToggle').addEventListener('click', async () => {
      const r = await postJson('/api/minihud/toggle', {});
      if (r && typeof r.miniHudOpen === 'boolean') state.miniHudOpen = r.miniHudOpen;
      await pollLive();
    });

    $('btnPauseToggle').addEventListener('click', async () => {
      const res = await postJson('/api/pause', { paused: !state.paused });
      if (res) { state.paused = !!res.paused; renderTopBarTimer(); }
    });

    $('winSchemeSelect').addEventListener('change', async e => {
      const guid = e.target.value;
      e.target.blur();
      if (guid) {
        const res = await postJson('/api/power/activate', { guid });
        if (res) {
          if (res.windowsSchemes) state.windowsSchemes = res.windowsSchemes;
          if (res.msiScenarios) state.msiScenarios = res.msiScenarios;
          applyFanApiResponse(res);
        } else {
          await pollLive();
        }
      }
    });

    $('btnSessionRecord').addEventListener('click', async () => {
      if (state.activeSession) {
        await postJson('/api/sessions/stop', {});
        await pollLive();
      } else {
        $('inpSessionName').value = `Session ${new Date().toLocaleTimeString('en-US', { hour: '2-digit', minute: '2-digit', hour12: false })}`;
        $('sessionModal').classList.remove('hidden');
        $('inpSessionName').focus();
      }
    });
    $('btnCancelSessionModal').addEventListener('click', () => $('sessionModal').classList.add('hidden'));
    $('btnConfirmStartSession').addEventListener('click', async () => {
      const name = $('inpSessionName').value.trim();
      $('sessionModal').classList.add('hidden');
      await postJson('/api/sessions/start', { name });
      await pollLive();
    });

    // Overview Quick Fan Buttons handled via unified [data-qfan] selector above

    // Overview Interactive Graph Controls
    document.querySelectorAll('#ovRangeChips .chip').forEach(chip => {
      chip.addEventListener('click', async () => {
        document.querySelectorAll('#ovRangeChips .chip').forEach(c => c.classList.remove('active'));
        chip.classList.add('active');
        state.ovRangeMs = parseInt(chip.dataset.ovrange, 10);
        if (state.ovRangeMs > 0) {
          await fetchOverviewHistory();
        } else {
          renderOverviewChart();
        }
      });
    });

    document.querySelectorAll('#ovTempToggles input[type="checkbox"]').forEach(cb => {
      cb.addEventListener('change', () => renderOverviewChart());
    });

    document.querySelectorAll('#ovRightMetricSwitch .mode-btn').forEach(mb => {
      mb.addEventListener('click', () => {
        document.querySelectorAll('#ovRightMetricSwitch .mode-btn').forEach(b => b.classList.remove('active'));
        mb.classList.add('active');
        state.ovRightMetric = mb.dataset.ovright;
        renderOverviewChart();
      });
    });

    $('btnOvFreezeChart').addEventListener('click', () => {
      state.ovChartFrozen = !state.ovChartFrozen;
      $('btnOvFreezeChart').textContent = state.ovChartFrozen ? '▶ Live' : '❚❚ Freeze';
      $('btnOvFreezeChart').classList.toggle('active-hud', state.ovChartFrozen);
      if (!state.ovChartFrozen) renderOverviewChart();
    });

    // ---------- Fan & Cooling Studio Bindings ----------
    document.querySelectorAll('#fanModeCards .fan-mode-card').forEach(card => {
      card.addEventListener('click', async () => {
        const mode = card.dataset.fmode;
        const payload = { mode };
        if (mode === 'manual') {
          payload.manualCpuPct = parseInt($('rngManualCpu').value, 10);
          payload.manualGpuPct = parseInt($('rngManualGpu').value, 10);
        } else if (mode === 'custom') {
          payload.customCpuDuties = state.editCpuDuties;
          payload.customGpuDuties = state.editGpuDuties;
          payload.customCpuTemps = state.editCpuTemps;
          payload.customGpuTemps = state.editGpuTemps;
        }
        const res = await postJson('/api/fans/apply', payload);
        if (res) {
          if (mode !== 'custom') state.curveDirty = false;
          applyFanApiResponse(res);
          flashMsg('fanApplyToast', `✓ ${res.fanControl.modeLabel} active`);
        }
      });
    });

    $('btnRestorePlanAuto').addEventListener('click', async () => {
      const res = await postJson('/api/fans/auto', {});
      if (res) {
        state.curveDirty = false;
        applyFanApiResponse(res);
        flashMsg('fanApplyToast', '✓ Restored Auto fan control for active power plan');
      }
    });

    $('btnFanCoolerBoostToggle').addEventListener('click', async () => {
      const res = await postJson('/api/fans/coolerboost', {});
      if (res) {
        state.curveDirty = false;
        applyFanApiResponse(res);
      }
    });

    $('rngManualCpu').addEventListener('input', e => { $('lblManualCpuPct').textContent = `${e.target.value}%`; });
    $('rngManualGpu').addEventListener('input', e => { $('lblManualGpuPct').textContent = `${e.target.value}%`; });
    $('btnApplyManualSliders').addEventListener('click', async () => {
      const res = await postJson('/api/fans/apply', {
        mode: 'manual',
        manualCpuPct: parseInt($('rngManualCpu').value, 10),
        manualGpuPct: parseInt($('rngManualGpu').value, 10)
      });
      if (res) {
        state.curveDirty = false;
        applyFanApiResponse(res);
        flashMsg('fanApplyToast', `✓ Manual speed applied (${res.fanControl.manualCpuPct}% / ${res.fanControl.manualGpuPct}%)`);
      }
    });

    document.querySelectorAll('#curveChannelSwitch .mode-btn').forEach(mb => {
      mb.addEventListener('click', () => {
        document.querySelectorAll('#curveChannelSwitch .mode-btn').forEach(b => b.classList.remove('active'));
        mb.classList.add('active');
        state.editingCurveChannel = mb.dataset.fchan;
        renderFanCurveCanvas();
      });
    });

    $('btnApplyCustomCurve').addEventListener('click', async () => {
      const res = await postJson('/api/fans/apply', {
        mode: 'custom',
        customCpuTemps: state.editCpuTemps,
        customCpuDuties: state.editCpuDuties,
        customGpuTemps: state.editGpuTemps,
        customGpuDuties: state.editGpuDuties
      });
      if (res) {
        state.curveDirty = false;
        applyFanApiResponse(res);
        flashMsg('fanApplyToast', '✓ Custom 6-point CPU & GPU curves applied');
      }
    });

    $('btnCopyPresetToCustom').addEventListener('click', () => {
      state.editCpuTemps = [40, 55, 64, 73, 80, 88];
      state.editCpuDuties = [36, 43, 50, 58, 68, 80];
      state.editGpuTemps = [40, 55, 61, 68, 75, 83];
      state.editGpuDuties = [0, 40, 48, 56, 66, 78];
      state.curveDirty = true;
      renderFanCurveCanvas();
    });

    $('btnSaveFanGuard').addEventListener('click', async () => {
      if (!state._loadedInitialSettings) return;
      const next = {
        ...state.settings,
        enableDndOverlayAlert: $('chkDndOverlay').checked,
        lowFanWarningEnabled: $('chkLowFanWarn').checked,
        lowFanAlertCpuC: safeFiniteNum($('inpLowFanCpuC').value, state.settings.lowFanAlertCpuC ?? 82),
        lowFanAlertGpuC: safeFiniteNum($('inpLowFanGpuC').value, state.settings.lowFanAlertGpuC ?? 76),
        autoRestoreFanOnCriticalTemp: $('chkAutoRestoreFan').checked,
        syncFanWithPowerPlan: $('chkSyncFanPlan').checked
      };
      _settingsSaveInFlight++;
      try {
        const saved = await postJson('/api/settings', next);
        if (saved) {
          state.settings = saved;
          flashMsg('fanGuardSaveMsg', '✓ Thermal & DND protection settings saved');
        } else {
          flashMsg('fanGuardSaveMsg', '✕ Could not save protection settings');
        }
      } finally {
        _settingsSaveInFlight--;
      }
    });

    $('btnTestDndAlert').addEventListener('click', async () => {
      const res = await postJson('/api/alerts/test', {});
      if (res && res.ok) {
        flashMsg('fanGuardSaveMsg', '✓ Priority alert overlay displayed');
      } else {
        flashMsg('fanGuardSaveMsg', '✕ Failed to display alert overlay');
      }
    });

    initFanCurveDragCanvas();

    // Manufacturer Specs Modal
    if ($('btnOpenSpecsModal')) {
      $('btnOpenSpecsModal').addEventListener('click', e => {
        e.stopPropagation();
        renderSpecsModal();
        $('specsModal').classList.remove('hidden');
      });
    }
    if ($('btnCloseSpecsModal')) {
      $('btnCloseSpecsModal').addEventListener('click', () => $('specsModal').classList.add('hidden'));
    }
    if ($('specsModal')) {
      $('specsModal').addEventListener('click', e => {
        if (e.target === $('specsModal')) $('specsModal').classList.add('hidden');
      });
    }

    // Stress Lab
    document.querySelectorAll('.stress-mode-card').forEach(card => {
      card.addEventListener('click', () => {
        document.querySelectorAll('.stress-mode-card').forEach(c => c.classList.remove('active'));
        card.classList.add('active');
        state.stressMode = card.dataset.smode;
      });
    });
    document.querySelectorAll('#stressDurGroup .chip').forEach(c => {
      c.addEventListener('click', () => {
        document.querySelectorAll('#stressDurGroup .chip').forEach(x => x.classList.remove('active'));
        c.classList.add('active');
        const v = parseInt(c.dataset.sdur, 10);
        if ($('inpCustomStressSec')) $('inpCustomStressSec').classList.toggle('hidden', v !== -1);
        state.stressDurationSec = v === -1
          ? Math.max(15, Math.min(3600, Math.round(safeFiniteNum($('inpCustomStressSec')?.value, 120))))
          : v;
      });
    });
    if ($('inpCustomStressSec')) {
      $('inpCustomStressSec').addEventListener('input', e => {
        state.stressDurationSec = Math.max(15, Math.min(3600, Math.round(safeFiniteNum(e.target.value, 120))));
      });
    }
    document.querySelectorAll('#stressIntGroup .chip').forEach(c => {
      c.addEventListener('click', () => {
        document.querySelectorAll('#stressIntGroup .chip').forEach(x => x.classList.remove('active'));
        c.classList.add('active');
        state.stressIntensityPct = parseInt(c.dataset.sint, 10);
      });
    });

    $('btnRunStressLab').addEventListener('click', async () => {
      const activeDurChip = document.querySelector('#stressDurGroup .chip.active');
      const durAttr = activeDurChip ? parseInt(activeDurChip.dataset.sdur, 10) : 60;
      const dur = durAttr === -1
        ? Math.max(15, Math.min(3600, Math.round(safeFiniteNum($('inpCustomStressSec')?.value, 120))))
        : durAttr;
      const autoCoolerBoost = !!$('chkStressAutoBoost')?.checked;
      await postJson('/api/stress/start', {
        mode: state.stressMode,
        durationSec: dur,
        intensityPct: state.stressIntensityPct,
        autoCoolerBoost
      });
      await pollLive();
    });
    $('btnStopStressLab').addEventListener('click', async () => { await postJson('/api/stress/cancel', {}); await pollLive(); });
    $('btnCancelBenchBanner').addEventListener('click', async () => { await postJson('/api/stress/cancel', {}); await pollLive(); });

    if ($('btnClearBenchHistory')) {
      $('btnClearBenchHistory').addEventListener('click', async () => {
        const r = await postJson('/api/benchmarks/clear', {});
        if (r) {
          state.selectedBenchmarkId = 0;
          state.selectedBenchmarkMeta = null;
          state.stressReplayPoints = [];
          await refreshDiagnostics();
          renderStressLiveChart();
        }
      });
    }

    document.querySelectorAll('#stressChartSourceSwitch .mode-btn').forEach(mb => {
      mb.addEventListener('click', () => {
        document.querySelectorAll('#stressChartSourceSwitch .mode-btn').forEach(b => b.classList.remove('active'));
        mb.classList.add('active');
        state.stressChartSource = mb.dataset.stsrc;
        renderStressLiveChart();
      });
    });

    document.querySelectorAll('#stressRightMetricSwitch .mode-btn').forEach(mb => {
      mb.addEventListener('click', () => {
        document.querySelectorAll('#stressRightMetricSwitch .mode-btn').forEach(b => b.classList.remove('active'));
        mb.classList.add('active');
        state.stressRightMetric = mb.dataset.stright;
        renderStressLiveChart();
      });
    });

    // Exports & Elevation
    $('btnQuickExport').addEventListener('click', () => triggerExport(true));
    $('btnExportAll').addEventListener('click', () => triggerExport(true));
    $('btnOpenAppFolder').addEventListener('click', () => postJson('/api/open-folder', {}));
    $('btnElevateSidebar').addEventListener('click', () => postJson('/api/elevate', {}));
    $('btnElevateFanView').addEventListener('click', () => postJson('/api/elevate', {}));
    if ($('btnElevateUniversalBanner')) $('btnElevateUniversalBanner').addEventListener('click', () => postJson('/api/elevate', {}));
    if ($('fanWinPlanSelect')) {
      $('fanWinPlanSelect').addEventListener('change', async e => {
        const guid = e.target.value;
        e.target.blur();
        if (guid) {
          const res = await postJson('/api/power/activate', { guid });
          if (res) {
            if (res.windowsSchemes) state.windowsSchemes = res.windowsSchemes;
            applyFanApiResponse(res);
          } else {
            await pollLive();
          }
        }
      });
    }

    // One-Time First-Run Setup Wizard
    if ($('btnOpenSetupWizard')) $('btnOpenSetupWizard').addEventListener('click', () => openSetupWizard());
    if ($('btnCloseSetupWizard')) {
      $('btnCloseSetupWizard').addEventListener('click', () => $('setupWizardModal')?.classList.add('hidden'));
    }
    if ($('setupWizardModal')) {
      $('setupWizardModal').addEventListener('click', e => {
        if (e.target === $('setupWizardModal') && state.settings?.firstRunSetupCompleted) {
          $('setupWizardModal').classList.add('hidden');
        }
      });
    }
    window.addEventListener('keydown', e => {
      if (e.key === 'Escape' && state.settings?.firstRunSetupCompleted) {
        $('setupWizardModal')?.classList.add('hidden');
      }
    });
    document.querySelectorAll('input[name="wizAdminChoice"]').forEach(rad => {
      rad.addEventListener('change', () => {
        const isGrant = $('wizRadAdmin')?.checked;
        if ($('wizOptAdminCard')) $('wizOptAdminCard').classList.toggle('active', !!isGrant);
        if ($('wizOptStdCard')) $('wizOptStdCard').classList.toggle('active', !isGrant);
      });
    });
    if ($('btnFinishSetupWizard')) {
      $('btnFinishSetupWizard').addEventListener('click', async () => {
        const btn = $('btnFinishSetupWizard');
        const msg = $('wizStatusMsg');
        btn.disabled = true;
        if (msg) msg.textContent = 'Applying universal configuration...';
        const payload = {
          grantAdmin: !!($('wizRadAdmin')?.checked),
          tempUnit: $('wizTempUnit')?.value || 'C',
          netUnit: $('wizNetUnit')?.value || 'mbps',
          startWithWindows: !!($('wizStartWithWin')?.checked),
          enableAlerts: !!($('wizEnableAlerts')?.checked)
        };
        const res = await postJson('/api/setup/complete', payload);
        btn.disabled = false;
        if (res && res.ok) {
          if (res.settings) {
            state.settings = res.settings;
            populateSettingsForm();
          }
          if (res.elevating) {
            if (msg) msg.textContent = 'Accept the 1-time UAC prompt to finish silent Administrator setup...';
            setTimeout(() => $('setupWizardModal')?.classList.add('hidden'), 1500);
          } else {
            $('setupWizardModal')?.classList.add('hidden');
            renderOverviewCards();
            renderFanStudioView();
          }
        } else if (msg) {
          msg.textContent = 'Could not save setup; please try again.';
        }
      });
    }

    // Quick Hardware Controls & OS Shortcuts
    if ($('btnOvQuickHud')) $('btnOvQuickHud').addEventListener('click', async () => { const r = await postJson('/api/minihud/toggle', {}); if (r && typeof r.miniHudOpen === 'boolean') state.miniHudOpen = r.miniHudOpen; await pollLive(); });
    if ($('btnSetToggleHud')) $('btnSetToggleHud').addEventListener('click', async () => { const r = await postJson('/api/minihud/toggle', {}); if (r && typeof r.miniHudOpen === 'boolean') state.miniHudOpen = r.miniHudOpen; await pollLive(); });
    if ($('btnSwapNetUnit')) {
      $('btnSwapNetUnit').addEventListener('click', async e => {
        e.stopPropagation();
        if (!state._loadedInitialSettings || !state.settings) return;
        const nextUnit = (state.settings.netUnit || 'mbps') === 'mbps' ? 'auto' : 'mbps';
        state.settings.netUnit = nextUnit;
        renderOverviewCards();
        _settingsSaveInFlight++;
        try {
          const saved = await postJson('/api/settings', state.settings);
          if (saved) { state.settings = saved; populateSettingsForm(); }
        } finally {
          _settingsSaveInFlight--;
        }
      });
    }
    document.querySelectorAll('[data-systool]').forEach(btn => {
      btn.addEventListener('click', e => {
        e.stopPropagation();
        postJson('/api/system/tool', { tool: btn.dataset.systool });
      });
    });

    if ($('ovBrightnessSlider')) {
      $('ovBrightnessSlider').addEventListener('input', e => {
        if ($('ovBrightnessVal')) $('ovBrightnessVal').textContent = `${e.target.value}%`;
      });
      $('ovBrightnessSlider').addEventListener('change', async e => {
        const pct = parseInt(e.target.value || '75', 10);
        const r = await postJson('/api/display/brightness', { pct });
        if (r && r.displayInfo) state.displayInfo = r.displayInfo;
      });
    }

    if ($('btnDiagRefresh')) {
      $('btnDiagRefresh').addEventListener('click', async () => {
        const orig = $('btnDiagRefresh').textContent;
        $('btnDiagRefresh').textContent = '↻ ...';
        await refreshDiagnostics();
        $('btnDiagRefresh').textContent = orig;
      });
    }
    if ($('btnDiagExport')) {
      $('btnDiagExport').addEventListener('click', () => triggerExport(true));
    }

    // Sensors
    document.querySelectorAll('#sensorCatChips .chip[data-scat]').forEach(chip => {
      chip.addEventListener('click', () => {
        document.querySelectorAll('#sensorCatChips .chip[data-scat]').forEach(c => c.classList.remove('active'));
        chip.classList.add('active');
        state.sensorCatFilter = chip.dataset.scat || '';
        renderAllSensors();
      });
    });
    $('sensorFilterInput').addEventListener('input', () => {
      $('btnClearSensorSearch').classList.toggle('hidden', !$('sensorFilterInput').value);
      renderAllSensors();
    });
    $('btnClearSensorSearch').addEventListener('click', () => {
      $('sensorFilterInput').value = '';
      $('btnClearSensorSearch').classList.add('hidden');
      renderAllSensors();
    });
    $('btnResetMinMax').addEventListener('click', async () => {
      await postJson('/api/sensors/reset', {});
      state.sessionCpuMin = Infinity;
      state.sessionCpuMax = -Infinity;
      state.sessionGpuMin = Infinity;
      state.sessionGpuMax = -Infinity;
      await refreshSensors();
    });

    // Graphs View Toolbar
    $('btnToggleCustomRange').addEventListener('click', () => {
      $('customRangeDrawer').classList.toggle('hidden');
      setTimeout(() => renderGraphViewCharts(), 20);
    });

    document.querySelectorAll('#rangePresets .chip[data-range]').forEach(chip => {
      chip.addEventListener('click', () => {
        document.querySelectorAll('#rangePresets .chip[data-range]').forEach(c => c.classList.remove('active'));
        chip.classList.add('active');
        state.selectedPresetMs = parseInt(chip.dataset.range, 10);
        $('btnResetZoom').classList.add('hidden');
        fetchHistoryAndRender();
      });
    });

    document.querySelectorAll('#view-graphs .mode-switch .mode-btn').forEach(mb => {
      mb.addEventListener('click', () => {
        document.querySelectorAll('#view-graphs .mode-switch .mode-btn').forEach(b => b.classList.remove('active'));
        mb.classList.add('active');
        state.graphMode = mb.dataset.gmode;
        const isComb = state.graphMode === 'combined';
        const isStack = state.graphMode === 'stacked';
        const isAnalytic = state.graphMode === 'scatter' || state.graphMode === 'histogram';
        $('combinedSeriesToggles').classList.toggle('hidden', !isComb);
        $('combinedChartCard').classList.toggle('hidden', !isComb);
        $('stackedChartsContainer').classList.toggle('hidden', !isStack);
        $('analyticsChartCard').classList.toggle('hidden', !isAnalytic);
        renderGraphViewCharts();
      });
    });

    document.querySelectorAll('#combinedSeriesToggles input[type="checkbox"]').forEach(cb => {
      cb.addEventListener('change', () => {
        if (cb.checked && cb.dataset.axis === 'right') {
          const chosenUnit = cb.dataset.unit;
          document.querySelectorAll('#combinedSeriesToggles input[data-axis="right"]').forEach(other => {
            if (other.dataset.unit !== chosenUnit) other.checked = false;
          });
        }
        renderGraphViewCharts();
      });
    });

    $('btnApplyCustomRange').addEventListener('click', () => {
      const fTs = new Date($('customFromInput').value).getTime();
      const tTs = new Date($('customToInput').value).getTime();
      if (isNaN(fTs) || isNaN(tTs) || tTs <= fTs) return;
      document.querySelectorAll('#rangePresets .chip').forEach(c => c.classList.remove('active'));
      state.selectedPresetMs = -1;
      state.customFromTs = fTs;
      state.customToTs = tTs;
      $('btnResetZoom').classList.remove('hidden');
      fetchHistoryAndRender();
    });

    $('btnResetZoom').addEventListener('click', () => {
      state.selectedPresetMs = 3600000;
      document.querySelectorAll('#rangePresets .chip').forEach(c => c.classList.toggle('active', c.dataset.range === '3600000'));
      $('btnResetZoom').classList.add('hidden');
      fetchHistoryAndRender();
    });

    $('btnRunCompare').addEventListener('click', () => {
      const isCustom = !!document.querySelector('#abQuickPairs .chip[data-abpair="custom"].active');
      if (isCustom) {
        const range = getCustomAbRange();
        if (range) runAbComparison(range);
      } else {
        runAbComparison();
      }
    });
    const onAbSelectChange = () => {
      if ($('abCustomBar')) $('abCustomBar').classList.add('hidden');
      document.querySelectorAll('#abQuickPairs .chip').forEach(x => x.classList.remove('active'));
      runAbComparison();
    };
    if ($('abSelectA')) $('abSelectA').addEventListener('change', onAbSelectChange);
    if ($('abSelectB')) $('abSelectB').addEventListener('change', onAbSelectChange);
    if ($('btnSwapAb')) {
      $('btnSwapAb').addEventListener('click', () => {
        const isCustom = !!document.querySelector('#abQuickPairs .chip[data-abpair="custom"].active');
        if (isCustom) {
          const fA = $('abFromA'), tA = $('abToA'), fB = $('abFromB'), tB = $('abToB');
          if (!fA || !tA || !fB || !tB) return;
          const tmpF = fA.value, tmpT = tA.value;
          fA.value = fB.value; tA.value = tB.value;
          fB.value = tmpF; tB.value = tmpT;
          const range = getCustomAbRange();
          if (range) runAbComparison(range);
          return;
        }
        const selA = $('abSelectA'), selB = $('abSelectB');
        if (!selA || !selB) return;
        const tmp = selA.selectedIndex;
        selA.selectedIndex = selB.selectedIndex;
        selB.selectedIndex = tmp;
        runAbComparison();
      });
    }
    document.querySelectorAll('#abQuickPairs .chip[data-abpair]').forEach(chip => {
      chip.addEventListener('click', () => {
        document.querySelectorAll('#abQuickPairs .chip').forEach(x => x.classList.remove('active'));
        chip.classList.add('active');
        const mode = chip.dataset.abpair;
        if ($('abCustomBar')) $('abCustomBar').classList.toggle('hidden', mode !== 'custom');
        if (mode === 'custom') {
          const toIsoLocal = ms => {
            const d = new Date(ms - new Date().getTimezoneOffset() * 60000);
            return d.toISOString().slice(0, 16);
          };
          const now = Date.now();
          if ($('abFromA') && !$('abFromA').value) $('abFromA').value = toIsoLocal(now - 7200000);
          if ($('abToA') && !$('abToA').value) $('abToA').value = toIsoLocal(now - 3600000);
          if ($('abFromB') && !$('abFromB').value) $('abFromB').value = toIsoLocal(now - 3600000);
          if ($('abToB') && !$('abToB').value) $('abToB').value = toIsoLocal(now);
          return;
        }
        const selA = $('abSelectA'), selB = $('abSelectB');
        if (!selA || !selB) return;
        const pickKey = (sel, key) => {
          const idx = Array.from(sel.options).findIndex(o => o.textContent.toLowerCase().includes(key));
          if (idx >= 0) sel.selectedIndex = idx;
        };
        if (mode === 'early_recent') {
          pickKey(selA, 'earliest half');
          pickKey(selB, 'recent half');
        } else if (mode === 'hour_vs_prev') {
          pickKey(selA, 'previous 1 hour');
          pickKey(selB, 'last 1 hour');
        } else if (mode === 'day_vs_prev') {
          pickKey(selA, 'previous 24 hours');
          pickKey(selB, 'last 24 hours');
        }
        runAbComparison();
      });
    });
    if ($('btnApplyAbCustom')) {
      $('btnApplyAbCustom').addEventListener('click', () => {
        const range = getCustomAbRange();
        if (!range) return;
        runAbComparison(range);
      });
    }

    // Settings Studio
    document.querySelectorAll('#themeSwatches .theme-card').forEach(tc => {
      tc.addEventListener('click', async () => {
        const picked = tc.dataset.themePick;
        applyTheme(picked);
        if (state.settings) {
          state.settings.theme = picked;
          const saved = await postJson('/api/settings', state.settings);
          if (saved) state.settings = saved;
        }
      });
    });
    bindChipGroup('tempUnitGroup');
    bindChipGroup('netUnitGroup');
    bindChipGroup('trayModeGroup');

    $('inpHudOpacity').addEventListener('input', e => {
      $('hudOpacityVal').textContent = `${e.target.value}%`;
    });

    document.querySelectorAll('#intervalPresets .chip').forEach(c => {
      c.addEventListener('click', () => {
        document.querySelectorAll('#intervalPresets .chip').forEach(x => x.classList.remove('active'));
        c.classList.add('active');
        $('customIntRow').classList.toggle('hidden', c.dataset.int !== '-1');
      });
    });
    document.querySelectorAll('#retentionPresets .chip').forEach(c => {
      c.addEventListener('click', () => {
        document.querySelectorAll('#retentionPresets .chip').forEach(x => x.classList.remove('active'));
        c.classList.add('active');
        $('customRetRow').classList.toggle('hidden', c.dataset.ret !== '-1');
      });
    });

    $('btnVacuumDb').addEventListener('click', async () => {
      const r = await postJson('/api/db/vacuum', {});
      if (r) $('settingsDbStatsLabel').textContent = `Compacted → ${r.dbSizeMb.toFixed(2)} MB`;
    });
    $('btnClearEvents').addEventListener('click', async () => {
      const res = await postJson('/api/db/clear-events', {});
      if (res && res.ok) flashMsg('settingsSaveMsg', '✓ Event log cleared');
      else flashMsg('settingsSaveMsg', '✕ Failed to clear event log');
    });
    $('btnSaveSettings').addEventListener('click', saveSettingsFromForm);
    if ($('btnCheckUpdatesNow')) {
      $('btnCheckUpdatesNow').addEventListener('click', async () => {
        const btn = $('btnCheckUpdatesNow');
        const lbl = $('updateStatusLabel');
        const openBtn = $('btnOpenReleasePage');
        btn.disabled = true;
        if (lbl) lbl.textContent = 'Checking GitHub Releases...';
        try {
          const res = await postJson('/api/updates/check', {});
          if (!res) {
            if (lbl) lbl.textContent = 'Update check failed (offline)';
            return;
          }
          if (lbl) lbl.textContent = res.message || `v${res.currentVersion || '1.0.0'}`;
          if (openBtn) {
            openBtn.classList.toggle('hidden', !(res.updateAvailable && res.releaseUrl));
            openBtn.dataset.releaseUrl = res.releaseUrl || '';
          }
        } finally {
          btn.disabled = false;
        }
      });
    }
    if ($('btnOpenReleasePage')) {
      $('btnOpenReleasePage').addEventListener('click', async () => {
        const url = $('btnOpenReleasePage')?.dataset.releaseUrl || '';
        if (url) await postJson('/api/updates/open', { url });
      });
    }
    bindOverlayStudioEvents();

    // Chart Interactions
    bindChartInteractions('overviewLiveCanvas', 'overviewTooltip', () => getOverviewChartPoints(), false);
    bindChartInteractions('stressLiveCanvas', 'stressTooltip', () => getStressChartPoints(), false);
    bindChartInteractions('historyCombinedCanvas', 'combinedTooltip', () => state.historyPoints, true);
    bindChartInteractions('stackTempCanvas', 'stackTip0', () => state.historyPoints, true, true);
    bindChartInteractions('stackPowerCanvas', 'stackTip1', () => state.historyPoints, true, true);
    bindChartInteractions('stackLoadCanvas', 'stackTip2', () => state.historyPoints, true, true);

    window.addEventListener('resize', () => {
      if (state.activeView === 'overview') {
        renderOverviewChart();
        renderPerCoreAndProcesses();
      } else if (state.activeView === 'fans') {
        renderFanCurveCanvas();
      } else if (state.activeView === 'graphs') {
        renderGraphViewCharts();
      } else if (state.activeView === 'stress') {
        renderStressLiveChart();
      }
    });
  }

  function bindChipGroup(groupId) {
    document.querySelectorAll(`#${groupId} .chip`).forEach(c => {
      c.addEventListener('click', () => {
        document.querySelectorAll(`#${groupId} .chip`).forEach(x => x.classList.remove('active'));
        c.classList.add('active');
      });
    });
  }

  function flashMsg(id, text) {
    const el = $(id);
    if (!el) return;
    el.textContent = text;
    setTimeout(() => { if (el.textContent === text) el.textContent = ''; }, 3200);
  }

  function applyFanApiResponse(res) {
    if (res.settings) state.settings = res.settings;
    if (res.fanControl) state.fanControl = res.fanControl;
    if (res.current) state.current = res.current;
    if (res.msiScenarios) state.msiScenarios = res.msiScenarios;
    if (res.windowsSchemes) state.windowsSchemes = res.windowsSchemes;
    syncFanEditorFromSettings();
    renderSidebarAndHeader(state.diagnostics?.databaseSizeMb || 0);
    if (state.activeView === 'overview') {
      renderOverviewCards();
      renderPerCoreAndProcesses();
    }
    if (state.activeView === 'fans') renderFanStudioView();
  }

  async function runRamOptimizer(targetId) {
    const el = $(targetId);
    if (el) { el.textContent = 'Optimizing...'; el.classList.remove('hidden'); }
    const res = await postJson('/api/ram/optimize', {});
    if (el) {
      el.textContent = res ? `✓ ${res.message}` : '✕ Memory optimization failed';
      setTimeout(() => { if (targetId === 'sideRamToast') el.classList.add('hidden'); }, 5000);
    }
    await pollLive();
  }

  function switchView(viewName) {
    state.activeView = viewName;
    document.querySelectorAll('.nav-btn').forEach(b => b.classList.toggle('active', b.dataset.view === viewName));
    document.querySelectorAll('.view').forEach(v => v.classList.toggle('active', v.id === `view-${viewName}`));

    if (viewName === 'overview') {
      renderOverviewCards();
      renderOverviewChart();
    } else if (viewName === 'fans') {
      syncFanEditorFromSettings();
      renderFanStudioView();
    } else if (viewName === 'graphs') {
      fetchHistoryAndRender();
    } else if (viewName === 'stress') {
      refreshDiagnostics();
      renderStressLiveChart();
    } else if (viewName === 'diagnostics') {
      refreshDiagnostics().then(() => {
        if ($('abSelectA') && $('abSelectA').options.length === 0) populateAbDropdowns();
        else if ($('abCompareBody') && $('abCompareBody').children.length === 0) runAbComparison();
      });
    } else if (viewName === 'sensors') {
      refreshSensors();
    } else if (viewName === 'overlay') {
      populateOverlayStudio();
      renderOverlayInPagePreview();
    } else if (viewName === 'settings') {
      populateSettingsForm();
    }
  }

  async function triggerExport(openFolder) {
    const res = await postJson(`/api/export?open=${openFolder ? 1 : 0}`, {});
    if (res && res.htmlReportPath && $('exportResultMsg')) {
      $('exportResultMsg').textContent = `Saved: ${res.htmlReportPath}`;
    }
  }

  // ---------- Live Ticking 1Hz Stopwatch + Polling ----------
  function renderTopBarTimer() {
    $('recDot').classList.toggle('paused', state.paused);
    $('recStatusText').textContent = state.paused ? `Paused ${fmtHms(state.uptimeSec)}` : fmtHms(state.uptimeSec);
    $('btnPauseToggle').textContent = state.paused ? '▶' : '❚❚';
  }

  function fmtHms(totalSec) {
    const h = Math.floor(totalSec / 3600);
    const m = Math.floor((totalSec % 3600) / 60);
    const s = totalSec % 60;
    return `${String(h).padStart(2, '0')}:${String(m).padStart(2, '0')}:${String(s).padStart(2, '0')}`;
  }

  async function pollLive() {
    if (_pollLiveInFlight) return;
    _pollLiveInFlight = true;
    try {
      const data = await getJson('/api/live');
      if (!data) return;

      state.paused = !!data.paused;
      if (!state.paused) {
        state.uptimeSec = data.uptimeSec || state.uptimeSec;
      }
      state.sessionSamples = data.sessionSamples || 0;
      state.miniHudOpen = !!data.miniHudOpen;
      state.identity = data.identity;
      if (data.fanControl) state.fanControl = data.fanControl;

      const firstSettings = !state._loadedInitialSettings;
      const hasPendingSettingsEdit = _overlaySaveTimer !== null || _settingsSaveInFlight > 0;
      if (data.settings && (firstSettings || !hasPendingSettingsEdit)) {
        const prevFanMode = state.settings?.fanMode;
        const prevMsiMode = state.settings?.msiScenarioMode;
        state.settings = data.settings;
        if (firstSettings) {
          state._loadedInitialSettings = true;
          syncFanEditorFromSettings();
          applyTheme(state.settings.theme || 'obsidian');
          syncTempUnitLabels();
          populateSettingsForm();
          populateOverlayStudio();
        } else if (!state.curveDirty && (prevFanMode !== state.settings.fanMode || prevMsiMode !== state.settings.msiScenarioMode)) {
          syncFanEditorFromSettings();
        }
        if ($('btnWinClose')) {
          $('btnWinClose').title = state.settings.minimizeToTrayOnClose === false ? 'Exit CrossSpace' : 'Minimize to System Tray';
        }
        if (state.settings.firstRunSetupCompleted === false && !state._setupWizardShownOnce) {
          state._setupWizardShownOnce = true;
          openSetupWizard();
        }
      }

      state.current = data.current;
      state.liveBuffer = data.liveBuffer || [];
      state.recentEvents = data.recentEvents || [];
      state.windowsSchemes = data.windowsSchemes || [];
      state.msiScenarios = data.msiScenarios || [];
      if (data.displayInfo) state.displayInfo = data.displayInfo;
      if (data.drives) state.drives = data.drives;
      state.activeSession = data.activeSession || null;
      state.sessions = data.sessions || [];
      state.benchmark = data.benchmark;

      if (state.current && state.current.cpuTempC > 0) {
        state.sessionCpuMin = Math.min(state.sessionCpuMin, state.current.cpuTempC);
        state.sessionCpuMax = Math.max(state.sessionCpuMax, state.current.cpuTempC);
      }
      if (state.current && state.current.gpuTempC > 0) {
        state.sessionGpuMin = Math.min(state.sessionGpuMin, state.current.gpuTempC);
        state.sessionGpuMax = Math.max(state.sessionGpuMax, state.current.gpuTempC);
      }

      renderSidebarAndHeader(data.dbSizeMb || 0);
      renderStressStateEverywhere();

      if (state.activeView === 'overview') {
        renderOverviewCards();
        if (!state.ovChartFrozen) {
          if (state.ovRangeMs > 0) await fetchOverviewHistory();
          else renderOverviewChart();
        }
        renderPerCoreAndProcesses();
      } else if (state.activeView === 'fans') {
        renderFanStudioView();
      } else if (state.activeView === 'graphs' && state.selectedPresetMs === 300000) {
        await fetchHistoryAndRender();
      } else if (state.activeView === 'stress') {
        renderStressLiveChart();
      } else if (state.activeView === 'sensors') {
        await refreshSensors();
      } else if (state.activeView === 'overlay') {
        syncOverlayTopButtons();
        renderOverlayInPagePreview();
      } else if (state.activeView === 'settings' && state.current) {
        $('settingsRamLabel').textContent = `${state.current.ramUsedGb.toFixed(2)} / ${state.current.ramTotalGb.toFixed(1)} GB (${state.current.ramLoadPct.toFixed(0)}%)`;
        $('settingsRamBar').style.width = `${Math.min(100, state.current.ramLoadPct)}%`;
        $('settingsDbStatsLabel').textContent = `${(data.dbSizeMb || 0).toFixed(2)} MB on disk`;
      }
    } finally {
      _pollLiveInFlight = false;
    }
  }

  async function fetchOverviewHistory() {
    const seq = ++_ovHistSeq;
    const toTs = Date.now();
    const fromTs = toTs - state.ovRangeMs;
    const res = await getJson(`/api/history?from=${fromTs}&to=${toTs}&maxPoints=600`);
    if (res && seq === _ovHistSeq) {
      state.ovHistoryPoints = res.points || [];
      renderOverviewChart();
    }
  }

  async function refreshDiagnostics() {
    if (_diagInFlight) return;
    _diagInFlight = true;
    try {
      const rep = await getJson('/api/diagnostics');
      if (!rep) return;
      state.diagnostics = rep;
      renderOverviewVerdictCard();
      renderDiagnosticsView();
      const benches = rep.benchmarks || [];
      if (benches.length === 0) {
        state.selectedBenchmarkId = null;
        state.selectedBenchmarkMeta = null;
        state.stressReplayPoints = [];
        if (state.stressChartSource === 'run') {
          state.stressChartSource = 'live';
          document.querySelectorAll('#stressChartSourceSwitch .mode-btn').forEach(b => {
            b.classList.toggle('active', b.dataset.stsrc === 'live');
          });
        }
        if (state.activeView === 'stress') renderStressLiveChart();
      } else if (!state.selectedBenchmarkId || !benches.some(x => x.id === state.selectedBenchmarkId)) {
        await loadBenchmarkReplay(benches[0], false);
      }
      renderBenchmarkHistoryTable(benches);
      if ($('abSelectA') && $('abSelectA').options.length === 0) {
        populateAbDropdowns();
      }
    } finally {
      _diagInFlight = false;
    }
  }

  async function loadBenchmarkReplay(bench, switchSourceToRun = true) {
    if (!bench) return;
    const seq = ++_replaySeq;
    state.selectedBenchmarkId = bench.id;
    state.selectedBenchmarkMeta = bench;
    state.stressReplayPoints = [];
    if (switchSourceToRun) {
      state.stressChartSource = 'run';
      document.querySelectorAll('#stressChartSourceSwitch .mode-btn').forEach(b => {
        b.classList.toggle('active', b.dataset.stsrc === 'run');
      });
    }
    const startMs = (bench.startTs && bench.startTs > 0) ? bench.startTs : (bench.ts - (bench.durationSec || 60) * 1000);
    const res = await getJson(`/api/history?from=${startMs - 4000}&to=${bench.ts + 3000}&maxPoints=600`);
    if (seq !== _replaySeq) return;
    state.stressReplayPoints = (res && Array.isArray(res.points)) ? res.points : [];
    renderBenchmarkHistoryTable(state.diagnostics?.benchmarks || []);
    if (state.activeView === 'stress') renderStressLiveChart();
  }

  async function refreshSensors() {
    if (_sensorsInFlight) return;
    _sensorsInFlight = true;
    try {
      const res = await getJson('/api/sensors');
      if (!res) return;
      state.sensors = res.sensors || [];
      renderAllSensors();
    } finally {
      _sensorsInFlight = false;
    }
  }

  // ---------- Unified Header, Dropdowns & Stage Ribbon ----------
  function renderSidebarAndHeader(dbSizeMb) {
    const c = state.current;
    const id = state.identity;
    if (id) {
      $('headerDeviceName').textContent = id.laptopModel || id.machineName || 'Windows System';
      const biosPart = id.biosVersion ? `BIOS ${id.biosVersion}` : '';
      const ecPart = id.ecVersion ? ` • EC ${id.ecVersion}` : '';
      const pwrPart = c
        ? (id.hasBattery ? ` • ${c.acOnline ? 'AC Power' : 'Battery'} ${c.batteryPct.toFixed(0)}%` : ' • Desktop AC Power')
        : '';
      $('headerDeviceMeta').textContent = `${biosPart}${ecPart}${pwrPart}`.replace(/^\s*•\s*/, '') || `${shortCpuName(id.cpuName)} • ${shortGpuName(id.gpuName)}`;
      $('btnElevateSidebar').classList.toggle('hidden', !!id.isElevatedAdmin);
      $('msiDropdownWrap').classList.toggle('hidden', !id.isMsiHardware);
    }

    const fc = state.fanControl;
    const activeMode = fc?.mode || state.settings?.fanMode || 'auto';
    const isBoost = activeMode === 'cooler_boost' || !!fc?.coolerBoostActive;
    const isMsi = !!id?.isMsiHardware;
    const canCtrl = !!id?.canControlFans;
    const activeMsiOpt = state.msiScenarios.find(m => m.active);
    const msiId = activeMsiOpt ? activeMsiOpt.id : (c?.msiScenarioId ?? 2);
    const winPlanName = c?.windowsPowerPlan || '';

    // Show/label exact MSI 5-Scenario tabs, EC Fan Modes, or Universal Windows Power Plans on Stage Ribbon
    if (isMsi || canCtrl) {
      if ($('ribBtnPerf')) { $('ribBtnPerf').classList.remove('hidden'); $('ribBtnPerf').textContent = isMsi ? 'Extreme Perf' : 'Performance'; delete $('ribBtnPerf').dataset.winGuid; }
      if ($('ribBtnBal')) { $('ribBtnBal').classList.remove('hidden'); $('ribBtnBal').textContent = isMsi ? 'Balanced' : 'Balance (Auto)'; delete $('ribBtnBal').dataset.winGuid; }
      if ($('ribBtnSilent')) { $('ribBtnSilent').classList.remove('hidden'); $('ribBtnSilent').textContent = isMsi ? 'Silent' : 'Quiet'; delete $('ribBtnSilent').dataset.winGuid; }
      if ($('ribBtnBattery')) $('ribBtnBattery').classList.toggle('hidden', !isMsi);
      if ($('ribBtnBoost')) $('ribBtnBoost').classList.remove('hidden');
      if ($('ribBtnCustom')) $('ribBtnCustom').textContent = isMsi ? 'User Custom ⚙' : 'Custom Curve ⚙';

      if (isMsi) {
        document.querySelectorAll('#stageFanRibbon .stage-mode-tab').forEach(tab => {
          if (tab.dataset.qfan === 'cooler_boost') {
            tab.classList.toggle('active', isBoost);
          } else if (tab.dataset.msiId) {
            const tid = parseInt(tab.dataset.msiId, 10);
            const matchScenario = !isBoost && (
              (activeMode === 'custom' || activeMode === 'manual') ? tid === 5 :
              (msiId === tid || (msiId === 0 && tid === 2))
            );
            tab.classList.toggle('active', matchScenario);
          } else {
            tab.classList.remove('active');
          }
        });
      } else {
        let effectiveRibbonTab = activeMode;
        if (isBoost) effectiveRibbonTab = 'cooler_boost';
        else if (activeMode === 'custom' || activeMode === 'manual') effectiveRibbonTab = 'custom';
        else if (activeMode === 'auto') {
          if (/High|Ultimate/i.test(winPlanName)) effectiveRibbonTab = 'performance';
          else if (/Saver/i.test(winPlanName)) effectiveRibbonTab = 'silent';
          else effectiveRibbonTab = 'auto';
        } else if (activeMode === 'balanced') {
          effectiveRibbonTab = 'auto';
        }
        document.querySelectorAll('#stageFanRibbon .stage-mode-tab').forEach(tab => {
          if (tab.dataset.qfan) tab.classList.toggle('active', tab.dataset.qfan === effectiveRibbonTab);
          else tab.classList.toggle('active', effectiveRibbonTab === 'custom');
        });
      }
    } else {
      // Universal BIOS-managed / Standard User fallback: map ribbon directly to real Windows Power Plans
      if ($('ribBtnBattery')) $('ribBtnBattery').classList.add('hidden');
      if ($('ribBtnBoost')) $('ribBtnBoost').classList.add('hidden');
      if ($('ribBtnCustom')) {
        $('ribBtnCustom').textContent = 'Cooling Info ⚙';
        $('ribBtnCustom').classList.remove('active');
      }
      const schemes = state.windowsSchemes || [];
      const slots = ['ribBtnPerf', 'ribBtnBal', 'ribBtnSilent'];
      slots.forEach((slotId, idx) => {
        const el = $(slotId);
        if (!el) return;
        const sc = schemes[idx];
        if (sc) {
          el.classList.remove('hidden');
          el.textContent = sc.name;
          el.dataset.winGuid = sc.guid;
          el.classList.toggle('active', !!sc.active);
        } else {
          el.classList.add('hidden');
          delete el.dataset.winGuid;
          el.classList.remove('active');
        }
      });
    }

    if (c && $('topMsiPlan')) {
      $('topMsiPlan').textContent = isMsi
        ? `MSI: ${c.msiPowerPlan} • Win: ${c.windowsPowerPlan}`
        : c.windowsPowerPlan;
    }

    $('btnMiniHudToggle').classList.toggle('active-hud', state.miniHudOpen);
    const sessBtn = $('btnSessionRecord');
    sessBtn.classList.toggle('recording-sess', !!state.activeSession);
    sessBtn.title = state.activeSession ? `Stop session "${state.activeSession.name}"` : 'Tag Named Session';

    const syncSelectOptions = (selectEl, items, getVal, getLbl) => {
      if (!selectEl || !items || items.length === 0) return;
      if (document.hasFocus() && document.activeElement === selectEl) return;

      const sig = items.map(it => `${getVal(it)}:${getLbl(it)}`).join('|');
      if (selectEl.dataset.optSig !== sig) {
        selectEl.innerHTML = '';
        items.forEach(it => {
          selectEl.add(new Option(getLbl(it), String(getVal(it)), !!it.active, !!it.active));
        });
        selectEl.dataset.optSig = sig;
      }
      let activeIdx = items.findIndex(it => it.active);
      if (activeIdx < 0) activeIdx = 0;
      const activeVal = String(getVal(items[activeIdx]));
      Array.from(selectEl.options).forEach((opt, i) => {
        opt.selected = (i === activeIdx);
      });
      if (selectEl.selectedIndex !== activeIdx) selectEl.selectedIndex = activeIdx;
      if (selectEl.value !== activeVal) selectEl.value = activeVal;
    };

    syncSelectOptions($('msiScenarioSelect'), state.msiScenarios, ms => ms.id, ms => ms.name);
    syncSelectOptions($('winSchemeSelect'), state.windowsSchemes, sc => sc.guid, sc => sc.name);
    syncSelectOptions($('fanWinPlanSelect'), state.windowsSchemes, sc => sc.guid, sc => sc.name);

    renderTopBarTimer();
  }

  function openSetupWizard() {
    const id = state.identity || {};
    const cfg = state.settings || {};
    const modal = $('setupWizardModal');
    if (!modal) return;

    const isAdm = !!id.isElevatedAdmin;
    if ($('wizHwBadge')) {
      $('wizHwBadge').textContent = isAdm ? 'Administrator Ready' : (id.vendorFamily || 'Universal PC');
    }
    if ($('wizHwSummary')) {
      const cpu = shortCpuName(id.cpuName);
      const gpuTxt = id.hasDiscreteGpu
        ? (id.hasHybridDualGpu ? `${shortGpuName(id.gpuName)} + ${id.integratedGpuName}` : shortGpuName(id.gpuName))
        : (id.hasIntegratedGpu ? id.integratedGpuName : 'Basic Display Adapter');
      const fanTxt = id.hasHardwareFanRpm
        ? `${id.detectedFanCount || id.fanCount || 1} Fan Tachometer(s)`
        : 'BIOS / Power-Plan Cooling';
      $('wizHwSummary').textContent = `Detected: ${cpu} • ${gpuTxt} • ${fanTxt}. Choices below are asked once and saved locally.`;
    }

    if ($('wizTempUnit')) $('wizTempUnit').value = cfg.tempUnit || 'C';
    if ($('wizNetUnit')) $('wizNetUnit').value = cfg.netUnit || 'mbps';
    if ($('wizStartWithWin')) $('wizStartWithWin').checked = cfg.startWithWindows !== false;
    if ($('wizEnableAlerts')) $('wizEnableAlerts').checked = cfg.enableAlerts !== false;

    const grantDefault = !cfg.firstRunSetupCompleted ? !cfg.adminElevationDeclined : isAdm;
    if ($('wizRadAdmin')) $('wizRadAdmin').checked = grantDefault;
    if ($('wizRadStd')) $('wizRadStd').checked = !grantDefault;
    if ($('wizOptAdminCard')) $('wizOptAdminCard').classList.toggle('active', grantDefault);
    if ($('wizOptStdCard')) $('wizOptStdCard').classList.toggle('active', !grantDefault);
    if ($('btnCloseSetupWizard')) $('btnCloseSetupWizard').classList.toggle('hidden', !cfg.firstRunSetupCompleted);
    if ($('wizStatusMsg')) {
      $('wizStatusMsg').textContent = isAdm
        ? 'Already running with full Administrator access & silent startup.'
        : 'Only asked once — you can change any preference later in Settings.';
    }
    modal.classList.remove('hidden');
  }

  function renderStressStateEverywhere() {
    const b = state.benchmark;
    const c = state.current;
    const id = state.identity;
    const running = !!(b && b.running);

    const hasDgpu = !id || !!id.hasDiscreteGpu;
    const hasIgpu = !!(id && id.hasIntegratedGpu);

    if ($('stressCardDgpu')) $('stressCardDgpu').classList.toggle('hidden', !hasDgpu);
    if ($('stressCardIgpu')) $('stressCardIgpu').classList.toggle('hidden', !hasIgpu);

    if (id && $('stressCombinedTitle')) {
      if (hasDgpu) {
        $('stressCombinedTitle').textContent = '⚡ Full System (CPU + dGPU)';
        if ($('stressCombinedDesc')) $('stressCombinedDesc').textContent = `100% ${id.logicalCores || ''}T AVX2/FMA CPU + 100% ${shortGpuName(id.gpuName)} simultaneously to test max wattage & cooling capacity.`;
      } else if (hasIgpu) {
        $('stressCombinedTitle').textContent = '⚡ Full System (CPU + iGPU)';
        if ($('stressCombinedDesc')) $('stressCombinedDesc').textContent = `100% ${id.logicalCores || ''}T AVX2/FMA CPU + integrated GPU shaders simultaneously for full SoC thermal load.`;
      } else {
        $('stressCombinedTitle').textContent = '⚡ Full System (All-Core CPU)';
        if ($('stressCombinedDesc')) $('stressCombinedDesc').textContent = `100% ${id.logicalCores || ''}T AVX2/FMA CPU + memory saturation soak test.`;
      }
    }
    if (id && $('stressDgpuTitle') && hasDgpu) {
      $('stressDgpuTitle').textContent = `🔥 ${shortGpuName(id.gpuName)}`;
      if ($('stressDgpuDesc')) $('stressDgpuDesc').textContent = 'Sustains 100% discrete GPU compute & dedicated VRAM shader load at full rated TGP.';
    }
    if (id && $('stressIgpuTitle') && hasIgpu) {
      const shortIgpu = (id.integratedGpuName || 'Integrated GPU').replace(/\(R\)|\(TM\)|Graphics/gi, '').trim() || 'Integrated';
      $('stressIgpuTitle').textContent = `💠 ${shortIgpu} iGPU Compute`;
      if ($('stressIgpuDesc')) $('stressIgpuDesc').textContent = `Stresses integrated ${shortIgpu} 3D compute & shared system memory bandwidth.`;
    }
    if (!running && ((state.stressMode === 'gpu_compute' && !hasDgpu) || (state.stressMode === 'igpu_compute' && !hasIgpu))) {
      state.stressMode = 'cpu_multi';
      document.querySelectorAll('#stressModeCards .stress-mode-card').forEach(card => {
        card.classList.toggle('active', card.dataset.smode === 'cpu_multi');
      });
    }

    // Detect completion transition so Stress History table & replay curve update automatically!
    if (state._wasStressRunning && !running) {
      state.selectedBenchmarkId = 0;
      refreshDiagnostics();
    }
    state._wasStressRunning = running;

    $('globalBenchBanner').classList.toggle('hidden', !running);
    $('btnRunStressLab').classList.toggle('hidden', running);
    $('btnStopStressLab').classList.toggle('hidden', !running);

    if (running) {
      $('benchBannerPhase').textContent = b.phase;
      $('benchBannerMsg').textContent = b.statusMessage;
      $('benchBannerBar').style.width = `${b.progressPct}%`;
    }

    if (c && $('stLiveCpu')) {
      const last = b?.lastResult;
      const pCpu = running ? Math.max(c.cpuTempC, b.livePeakCpuC || 0) : (last?.peakCpuTempC || c.cpuTempC);
      const pGpu = running ? Math.max(c.gpuTempC, b.livePeakGpuC || 0) : (last?.peakGpuTempC || c.gpuTempC);
      const pCpuW = running ? Math.max(c.cpuPowerW, b.livePeakCpuW || 0) : (last?.peakCpuPowerW || c.cpuPowerW);
      const curCombW = c.cpuPowerW + c.gpuPowerW;
      const pCombW = running
        ? Math.max(curCombW, b.livePeakCombinedW || 0)
        : (last?.peakCombinedW || Math.max(curCombW, (last?.peakCpuPowerW || 0) + (last?.peakGpuPowerW || 0)));
      const gflops = running ? (b.liveGflops || 0) : (last?.computeGflops || 0);
      const throtPct = running ? (b.liveThrottlePct || 0) : (last?.throttlePct || 0);
      const verdict = running ? (b.verdict || 'RUNNING') : (last?.verdict || 'READY');

      $('stressLiveStateTitle').textContent = running ? b.phase : (last ? `Last Run: ${fmtStressMode(last.mode)} (${last.score}/100)` : 'Ready');
      if ($('stElapsedTimerLbl')) {
        if (running) {
          $('stElapsedTimerLbl').textContent = b.endlessLoop
            ? `♾ ${fmtMmSs(b.elapsedSec)}`
            : `${fmtMmSs(b.elapsedSec)} / ${fmtMmSs(b.totalSec)}`;
        } else {
          $('stElapsedTimerLbl').textContent = last ? `${fmtMmSs(last.durationSec)}` : '00:00';
        }
      }
      if ($('stVerdictBadge')) {
        $('stVerdictBadge').textContent = verdict;
        const vTone = (verdict === 'PASS' || verdict === 'PASSING' || verdict === 'READY') ? 'good'
          : (verdict === 'COOLDOWN' || verdict === 'RUNNING') ? 'info'
          : (verdict === 'WARM PASS') ? 'warn'
          : 'danger';
        $('stVerdictBadge').className = `status-badge ${vTone}`;
      }
      if ($('stInlineProgBar')) {
        const pct = running ? (b.endlessLoop ? 100 : b.progressPct) : (last ? 100 : 0);
        $('stInlineProgBar').style.width = `${pct}%`;
        $('stInlineProgBar').className = verdict.includes('THROTTL') || verdict === 'CUTOFF' ? 'therm-bar-fill hot' : 'therm-bar-fill';
      }
      if ($('stActiveProfileBadge')) {
        $('stActiveProfileBadge').textContent = id?.isMsiHardware ? `MSI ${c.msiPowerPlan}` : c.windowsPowerPlan;
      }

      $('stLiveCpu').textContent = `${toDispTemp(c.cpuTempC).toFixed(1)} / ${toDispTemp(pCpu).toFixed(1)} ${tempSym()}`;
      if ($('stLiveCpuPwr')) {
        $('stLiveCpuPwr').textContent = `${c.cpuLoadPct.toFixed(0)}% · ${c.cpuPowerW.toFixed(1)}W · ${(c.cpuClockMhz / 1000).toFixed(2)} GHz`;
      }
      const isGpuD3 = c.gpuPState === 'D3 Sleep';
      const hasGpuTemp = c.gpuTempC > 1;
      if (isGpuD3 && id?.hasHybridDualGpu) {
        const iLoad = (c.integratedGpuLoadPct ?? 0).toFixed(0);
        $('stLiveGpu').textContent = pGpu > 1 ? `iGPU ${iLoad}% / dGPU Pk ${toDispTemp(pGpu).toFixed(1)} ${tempSym()}` : `iGPU ${iLoad}%`;
      } else if (isGpuD3) {
        $('stLiveGpu').textContent = pGpu > 1 ? `D3 Sleep / Pk ${toDispTemp(pGpu).toFixed(1)} ${tempSym()}` : 'D3 Sleep';
      } else if (!hasGpuTemp && !hasDgpu) {
        $('stLiveGpu').textContent = 'No Sensor';
      } else {
        $('stLiveGpu').textContent = `${toDispTemp(c.gpuTempC).toFixed(1)} / ${toDispTemp(pGpu).toFixed(1)} ${tempSym()}`;
      }
      const dLoad = c.discreteGpuLoadPct ?? c.gpuLoadPct ?? 0;
      $('stLiveGpuPwr').textContent = (isGpuD3 && id?.hasHybridDualGpu)
        ? `3D ${(c.integratedGpu3DPct ?? 0).toFixed(0)}% · Vid ${(c.integratedGpuVideoPct ?? 0).toFixed(0)}% · dGPU 0W`
        : isGpuD3
          ? `RTD3 Suspended · 0W`
          : `${dLoad.toFixed(0)}% · ${c.gpuPowerW.toFixed(0)}/${(c.gpuPowerLimitW || id?.gpuMaxPowerW || 60).toFixed(0)}W · ${c.gpuClockMhz.toFixed(0)}MHz`;
      if ($('stLiveIgpuRam')) {
        const gflTxt = gflops > 0 ? `${gflops >= 1000 ? (gflops / 1000).toFixed(2) + ' TFLOPS' : gflops.toFixed(0) + ' GFLOPS'}` : `RAM ${c.ramLoadPct.toFixed(0)}%`;
        const iTxt = id?.hasHybridDualGpu
          ? `iGPU ${(c.integratedGpuLoadPct ?? 0).toFixed(0)}%`
          : `VRAM ${c.gpuVramUsedMb.toFixed(0)}MB`;
        $('stLiveIgpuRam').textContent = `${iTxt} · ${gflTxt}`;
      }
      const throtTxt = throtPct > 0
        ? `⚠ ${throtPct.toFixed(0)}% Throt`
        : ((c.cpuThrottling || c.gpuThrottling) ? '⚠ Throttling' : '0% Throt');
      $('stLiveCombW').textContent = `${curCombW.toFixed(0)}W · Pk ${pCombW.toFixed(0)}W · ${throtTxt}`;
      if (b && b.statusMessage) $('stressLiveMsgBox').textContent = b.statusMessage;

      const fScale = state.settings?.tempUnit === 'F' ? 9 / 5 : 1;
      const tjMax = id?.cpuTjMaxC || 100.0;
      const gpuLim = id?.gpuThermalLimitC || 87.0;
      const maxRpm = id?.fanMaxRatedRpm || 5600.0;
      const cpuMargin = Math.max(0, tjMax - c.cpuTempC);
      const gpuMargin = Math.max(0, gpuLim - c.gpuTempC);
      if ($('stCpuHeadroomTxt')) $('stCpuHeadroomTxt').textContent = `${(cpuMargin * fScale).toFixed(1)}${tempSym()} to TjMax (${toDispTemp(tjMax).toFixed(0)}${tempSym()})`;
      if ($('stCpuHeadroomBar')) {
        $('stCpuHeadroomBar').style.width = `${Math.min(100, Math.max(5, (c.cpuTempC / tjMax) * 100)).toFixed(0)}%`;
        $('stCpuHeadroomBar').className = c.cpuTempC >= 93 ? 'therm-bar-fill hot' : c.cpuTempC >= 85 ? 'therm-bar-fill warm' : 'therm-bar-fill cpu-cool';
      }
      if ($('stGpuHeadroomTxt')) {
        if (isGpuD3) $('stGpuHeadroomTxt').textContent = 'D3 Sleep (RTD3)';
        else if (!hasGpuTemp) $('stGpuHeadroomTxt').textContent = 'No Sensor';
        else $('stGpuHeadroomTxt').textContent = `${(gpuMargin * fScale).toFixed(1)}${tempSym()} to Target (${toDispTemp(gpuLim).toFixed(0)}${tempSym()})`;
      }
      if ($('stGpuHeadroomBar')) {
        $('stGpuHeadroomBar').style.width = (isGpuD3 || !hasGpuTemp)
          ? '5%'
          : `${Math.min(100, Math.max(5, (c.gpuTempC / gpuLim) * 100)).toFixed(0)}%`;
      }
      if (!id?.hasHardwareFanRpm && id) {
        if ($('stFanVelocityTxt')) $('stFanVelocityTxt').textContent = 'BIOS / Power-Plan Managed';
        if ($('stFanVelocityBar')) $('stFanVelocityBar').style.width = '0%';
      } else {
        const pkRpmNote = running && b.livePeakFanRpm > 0 ? ` (Pk ${b.livePeakFanRpm})` : ` (Max ${maxRpm.toFixed(0)})`;
        if ($('stFanVelocityTxt')) $('stFanVelocityTxt').textContent = `${c.cpuFanRpm} / ${c.gpuFanRpm} RPM${pkRpmNote}`;
        if ($('stFanVelocityBar')) $('stFanVelocityBar').style.width = `${Math.min(100, Math.max(5, (Math.max(c.cpuFanRpm, c.gpuFanRpm) / maxRpm) * 100)).toFixed(0)}%`;
      }
      const boostLabel = $('chkStressAutoBoost')?.closest('label');
      if (boostLabel && id) {
        boostLabel.classList.toggle('hidden', !id.canControlFans);
        if (!id.canControlFans) $('chkStressAutoBoost').checked = false;
      }
    }
  }

  function fmtMmSs(totalSec) {
    const s = Math.max(0, Math.floor(totalSec || 0));
    return `${String(Math.floor(s / 60)).padStart(2, '0')}:${String(s % 60).padStart(2, '0')}`;
  }

  function getStressChartPoints() {
    const running = !!(state.benchmark && state.benchmark.running);
    if (running) {
      const startCutoff = (state.benchmark.runStartTs || 0) - 8000;
      const runPts = (state.liveBuffer || []).filter(p => p.ts >= startCutoff);
      return runPts.length >= 2 ? runPts : (state.liveBuffer || []);
    }
    if (state.stressChartSource === 'run') {
      return state.stressReplayPoints || [];
    }
    return state.liveBuffer || [];
  }

  function renderStressLiveChart() {
    if (!$('stressLiveCanvas')) return;
    const pts = getStressChartPoints();
    const sym = tempSym();
    const running = !!(state.benchmark && state.benchmark.running);

    const series = [
      { key: 'cpuTempC', label: 'CPU Temp', unit: sym, unitKey: 'C', color: '#38bdf8', axis: 'left', fill: true, get: p => toDispTemp(p.cpuTempC) },
      { key: 'gpuTempC', label: 'GPU Temp', unit: sym, unitKey: 'C', color: '#10b981', axis: 'left', fill: false, get: p => p.gpuTempC > 1 ? toDispTemp(p.gpuTempC) : null }
    ];

    if (state.stressRightMetric === 'fan') {
      series.push({ key: 'fan1', label: 'Fan 1 RPM', unit: 'RPM', unitKey: 'RPM', color: '#f59e0b', axis: 'right', fill: false, get: p => p.cpuFanRpm || 0 });
      series.push({ key: 'fan2', label: 'Fan 2 RPM', unit: 'RPM', unitKey: 'RPM', color: '#a78bfa', axis: 'right', fill: false, get: p => p.gpuFanRpm || 0 });
    } else if (state.stressRightMetric === 'clock') {
      series.push({ key: 'clk', label: 'CPU Clock', unit: 'GHz', unitKey: 'GHz', color: '#a78bfa', axis: 'right', fill: false, get: p => +(p.cpuClockMhz / 1000).toFixed(2) });
    } else if (state.stressRightMetric === 'load') {
      series.push({ key: 'cpuLd', label: 'CPU Load', unit: '%', unitKey: '%', color: '#f59e0b', axis: 'right', fill: false, get: p => p.cpuLoadPct });
      series.push({ key: 'gpuLd', label: 'GPU Load', unit: '%', unitKey: '%', color: '#a78bfa', axis: 'right', fill: false, get: p => p.gpuLoadPct });
    } else {
      series.push({ key: 'cpuPowerW', label: 'CPU Power', unit: 'W', unitKey: 'W', color: '#f59e0b', axis: 'right', fill: false, get: p => p.cpuPowerW });
      series.push({ key: 'gpuPowerW', label: 'GPU Power', unit: 'W', unitKey: 'W', color: '#eab308', axis: 'right', fill: false, get: p => p.gpuPowerW });
    }

    if ($('stressChartSub')) {
      let baseSub = `Live Stream (${pts.length} pts) • Hover to inspect`;
      if (running) {
        baseSub = `Live Test Stream (${pts.length}s) • Hover to inspect`;
      } else if (state.stressChartSource === 'run' && state.selectedBenchmarkMeta) {
        const bm = state.selectedBenchmarkMeta;
        baseSub = pts.length >= 2
          ? `Replay: ${fmtStressMode(bm.mode)} (${fmtDateTime(bm.ts)}) • Peak ${toDispTemp(bm.peakCpuTempC).toFixed(1)}${sym}`
          : `Replay: ${fmtStressMode(bm.mode)} — No samples recorded for this run`;
      }
      const rightLegends = series
        .filter(s => s.axis === 'right')
        .map(s => `<span style="color:${s.color}">● ${esc(s.label)}</span>`)
        .join(' ');
      $('stressChartSub').innerHTML = rightLegends ? `${esc(baseSub)} • ${rightLegends}` : esc(baseSub);
    }

    drawMultiSeriesChart('stressLiveCanvas', pts, series, [], state.sharedHoverTs);
  }

  function renderOverviewCards() {
    const c = state.current;
    if (!c) return;

    document.querySelectorAll('.unit-temp').forEach(el => { el.textContent = tempSym(); });

    if (state.identity) {
      $('ovCpuName').textContent = shortCpuName(state.identity.cpuName);
      $('ovGpuName').textContent = shortGpuName(state.identity.gpuName);
    }

    const hexPerim = 324.0; // Perimeter of 6-sided hexagon (6 * 54px)

    // Hex Module 1: CPU
    const id = state.identity;
    const cpuLoadClamped = Math.min(100, Math.max(0, c.cpuLoadPct));
    $('ovCpuTemp').textContent = toDispTemp(c.cpuTempC).toFixed(1);
    $('ovCpuClock').textContent = `${(c.cpuClockMhz / 1000).toFixed(2)} GHz`;
    const cpuLoadEl = $('ovCpuLoad');
    cpuLoadEl.textContent = `${cpuLoadClamped.toFixed(0)}%`;
    cpuLoadEl.title = 'CPU Total Utilization';
    cpuLoadEl.style.color = cpuLoadClamped >= 92 ? '#f43f5e' : cpuLoadClamped >= 78 ? '#f59e0b' : '#38bdf8';
    const pl2W = id?.cpuPl2Watts ? `/${id.cpuPl2Watts.toFixed(0)}W` : ' W';
    $('ovCpuPower').textContent = `${c.cpuPowerW.toFixed(1)}${pl2W}`;

    const cpuPct = Math.min(100, Math.max(0, c.cpuTempC));
    $('ovCpuBar').style.width = `${cpuPct.toFixed(1)}%`;
    const cpuArc = $('ovCpuHexArc');
    cpuArc.setAttribute('stroke-dasharray', `${((cpuPct / 100.0) * hexPerim).toFixed(1)} 360`);

    if ($('ovCpuUtilBarLbl')) $('ovCpuUtilBarLbl').textContent = `${cpuLoadClamped.toFixed(1)}%`;
    if ($('ovCpuUtilBar')) {
      $('ovCpuUtilBar').style.width = `${cpuLoadClamped.toFixed(1)}%`;
      $('ovCpuUtilBar').className = cpuLoadClamped >= 92 ? 'therm-bar-fill hot' : cpuLoadClamped >= 78 ? 'therm-bar-fill warm' : 'therm-bar-fill sys-fill';
    }

    const cpuBadge = $('ovCpuBadge');
    if (c.cpuTempC >= 93 || c.cpuThrottling) {
      cpuBadge.textContent = c.cpuThrottling ? 'THROTTLING' : 'HOT';
      cpuBadge.className = 'status-badge danger';
      $('ovCpuBar').className = 'therm-bar-fill hot';
      cpuArc.setAttribute('stroke', '#f43f5e');
    } else if (c.cpuTempC >= 85) {
      cpuBadge.textContent = 'WARM';
      cpuBadge.className = 'status-badge warn';
      $('ovCpuBar').className = 'therm-bar-fill warm';
      cpuArc.setAttribute('stroke', '#f59e0b');
    } else {
      cpuBadge.textContent = 'OPTIMAL';
      cpuBadge.className = 'status-badge good';
      $('ovCpuBar').className = 'therm-bar-fill cpu-cool';
      cpuArc.setAttribute('stroke', '#38bdf8');
    }

    if (isFinite(state.sessionCpuMin)) {
      const specCpu = id
        ? `${id.physicalCores || 8}C/${id.logicalCores}T • ${id.cpuTdpWatts.toFixed(0)}/${id.cpuPl2Watts.toFixed(0)}W • TjMax ${toDispTemp(id.cpuTjMaxC || 100).toFixed(0)}${tempSym()} • `
        : '';
      $('ovCpuMinMax').textContent = `${specCpu}Min ${toDispTemp(state.sessionCpuMin).toFixed(0)}°/Max ${toDispTemp(state.sessionCpuMax).toFixed(0)}°`;
    }
    const thTag = $('ovCpuThrottleTag');
    thTag.textContent = c.cpuThrottling ? 'Throttling' : 'Normal';
    thTag.className = c.cpuThrottling ? 'bad-text' : 'ok-text';

    // Hex Module 2: GPU (0, 1 iGPU, 1 dGPU, or Hybrid Dual-GPU)
    const hasDgpu = !id || !!id.hasDiscreteGpu;
    const hasIgpu = !!(id && id.hasIntegratedGpu);
    const hasDualGpu = !!(id && id.hasHybridDualGpu);
    const gpuCount = id ? (id.gpuCount ?? ((hasDgpu ? 1 : 0) + (hasIgpu ? 1 : 0))) : 1;
    const hasGpuTemp = !!(id && id.hasGpuTempSensor && c.gpuTempC > 1) || (!id && c.gpuTempC > 1);
    const dGpuLoad = Math.min(100, Math.max(0, hasDualGpu ? (c.discreteGpuLoadPct ?? c.gpuLoadPct) : (hasDgpu ? c.gpuLoadPct : 0)));
    const iGpuLoad = Math.min(100, Math.max(0, c.integratedGpuLoadPct ?? (hasIgpu && !hasDgpu ? c.gpuLoadPct : 0)));
    const gpuArc = $('ovGpuHexArc');
    const gpuBadge = $('ovGpuBadge');

    if (gpuCount === 0 || (!hasDgpu && !hasIgpu)) {
      if ($('ovGpuDeckTag')) $('ovGpuDeckTag').textContent = 'DISPLAY ADAPTER';
      if ($('ovGpuName')) $('ovGpuName').textContent = 'Basic Display Adapter';
      $('ovGpuTemp').textContent = '--';
      if ($('ovGpuTempUnit')) $('ovGpuTempUnit').textContent = '';
      $('ovGpuLoad').textContent = 'N/A';
      $('ovGpuLoad').style.color = 'var(--text-muted)';
      if ($('ovGpuStatsRow')) $('ovGpuStatsRow').classList.add('hidden');
      if ($('ovGpuTempBarWrap')) $('ovGpuTempBarWrap').classList.add('hidden');
      if ($('ovGpuUtilSubbarWrap')) $('ovGpuUtilSubbarWrap').classList.add('hidden');
      if ($('ovIgpuSubbarWrap')) $('ovIgpuSubbarWrap').classList.add('hidden');
      gpuArc.setAttribute('stroke-dasharray', `0 360`);
      gpuArc.setAttribute('stroke', '#64748b');
      gpuBadge.textContent = 'BASIC';
      gpuBadge.className = 'status-badge info';
      $('ovGpuVram').textContent = 'No hardware GPU telemetry detected';
    } else if (!hasDgpu && hasIgpu) {
      const cleanIgpuName = (id.integratedGpuName || 'Integrated Graphics').replace(/\(R\)|\(TM\)/gi, '').trim();
      const shortIgpu = cleanIgpuName.replace(/Graphics/gi, '').trim() || 'Integrated';
      const maxSharedGb = (id.integratedGpuMaxSharedGb || 8.0);
      const usedSharedGb = (c.integratedGpuMemMb || 0) / 1024.0;
      const iMemTxt = (c.integratedGpuMemMb || 0) > 0
        ? (c.integratedGpuMemMb >= 1000
            ? ` • ${usedSharedGb.toFixed(1)}/${maxSharedGb.toFixed(1)} GB Shared`
            : ` • ${c.integratedGpuMemMb.toFixed(0)} MB / ${maxSharedGb.toFixed(0)} GB Shared`)
        : '';

      if ($('ovGpuDeckTag')) $('ovGpuDeckTag').textContent = 'INTEGRATED GRAPHICS';
      if ($('ovGpuName')) $('ovGpuName').textContent = cleanIgpuName;
      if ($('ovGpuUtilSubbarWrap')) $('ovGpuUtilSubbarWrap').classList.add('hidden');
      if ($('ovIgpuSubbarWrap')) $('ovIgpuSubbarWrap').classList.remove('hidden');
      if ($('ovIgpuUtilTitle')) $('ovIgpuUtilTitle').textContent = `${shortIgpu.toUpperCase()} (iGPU)`;
      if ($('ovIgpuUtilBarLbl')) $('ovIgpuUtilBarLbl').textContent = `${iGpuLoad.toFixed(1)}%${iMemTxt}`;
      if ($('ovIgpuUtilBar')) $('ovIgpuUtilBar').style.width = `${iGpuLoad.toFixed(1)}%`;

      if (hasGpuTemp) {
        if ($('ovGpuTempBarWrap')) $('ovGpuTempBarWrap').classList.remove('hidden');
        $('ovGpuTemp').textContent = toDispTemp(c.gpuTempC).toFixed(1);
        if ($('ovGpuTempUnit')) $('ovGpuTempUnit').textContent = tempSym();
        $('ovGpuLoad').textContent = `${iGpuLoad.toFixed(0)}%`;
        const gPct = Math.min(100, Math.max(0, (c.gpuTempC / 95.0) * 100.0));
        $('ovGpuBar').style.width = `${gPct.toFixed(1)}%`;
        gpuArc.setAttribute('stroke-dasharray', `${((gPct / 100.0) * hexPerim).toFixed(1)} 360`);
      } else {
        if ($('ovGpuTempBarWrap')) $('ovGpuTempBarWrap').classList.add('hidden');
        $('ovGpuTemp').textContent = `${iGpuLoad.toFixed(0)}`;
        if ($('ovGpuTempUnit')) $('ovGpuTempUnit').textContent = '%';
        $('ovGpuLoad').textContent = 'iGPU';
        gpuArc.setAttribute('stroke-dasharray', `${((Math.max(4, iGpuLoad) / 100.0) * hexPerim).toFixed(1)} 360`);
      }
      $('ovGpuLoad').style.color = iGpuLoad >= 92 ? '#f43f5e' : iGpuLoad >= 78 ? '#f59e0b' : '#38bdf8';

      if ($('ovGpuStatsRow')) {
        if (c.gpuClockMhz > 0 || c.gpuPowerW > 0) {
          $('ovGpuStatsRow').classList.remove('hidden');
          $('ovGpuClock').textContent = c.gpuClockMhz > 0 ? `${c.gpuClockMhz.toFixed(0)} MHz` : 'WDDM iGPU';
          $('ovGpuPower').textContent = c.gpuPowerW > 0 ? `${c.gpuPowerW.toFixed(1)} W` : 'Shared RAM';
          $('ovGpuPstate').textContent = c.gpuPState || 'Active';
        } else {
          $('ovGpuStatsRow').classList.add('hidden');
        }
      }
      gpuBadge.textContent = iGpuLoad >= 92 ? 'HIGH LOAD' : 'OPTIMAL';
      gpuBadge.className = iGpuLoad >= 92 ? 'status-badge warn' : 'status-badge good';
      gpuArc.setAttribute('stroke', iGpuLoad >= 92 ? '#f59e0b' : '#38bdf8');
      $('ovGpuVram').textContent = `Shared Memory ${(c.integratedGpuMemMb || 0).toFixed(0)} MB • Max ${maxSharedGb.toFixed(1)} GB`;
    } else {
      if ($('ovGpuDeckTag')) $('ovGpuDeckTag').textContent = hasDualGpu ? 'GRAPHICS • DUAL GPU' : 'GRAPHICS • DISCRETE';
      if ($('ovGpuStatsRow')) $('ovGpuStatsRow').classList.remove('hidden');
      if ($('ovGpuUtilSubbarWrap')) $('ovGpuUtilSubbarWrap').classList.remove('hidden');

      const isD3Sleep = c.gpuPState === 'D3 Sleep';
      if (isD3Sleep) {
        if ($('ovGpuTempBarWrap')) $('ovGpuTempBarWrap').classList.add('hidden');
        if (hasDualGpu) {
          $('ovGpuTemp').textContent = `${iGpuLoad.toFixed(0)}`;
          if ($('ovGpuTempUnit')) $('ovGpuTempUnit').textContent = '%';
          $('ovGpuLoad').textContent = 'iGPU';
          $('ovGpuLoad').style.color = iGpuLoad >= 92 ? '#f43f5e' : iGpuLoad >= 78 ? '#f59e0b' : '#38bdf8';
          $('ovGpuClock').textContent = `3D ${(c.integratedGpu3DPct ?? 0).toFixed(0)}% · Vid ${(c.integratedGpuVideoPct ?? 0).toFixed(0)}%`;
          $('ovGpuPower').textContent = 'dGPU 0W (RTD3)';
          gpuArc.setAttribute('stroke-dasharray', `${((Math.max(4, iGpuLoad) / 100.0) * hexPerim).toFixed(1)} 360`);
          gpuArc.setAttribute('stroke', iGpuLoad >= 92 ? '#f59e0b' : '#38bdf8');
          gpuBadge.textContent = 'iGPU ACTIVE';
          gpuBadge.className = 'status-badge info';
        } else {
          $('ovGpuTemp').textContent = 'D3';
          if ($('ovGpuTempUnit')) $('ovGpuTempUnit').textContent = '';
          $('ovGpuLoad').textContent = 'SLEEP';
          $('ovGpuLoad').style.color = '#38bdf8';
          $('ovGpuClock').textContent = 'RTD3 Off';
          $('ovGpuPower').textContent = '0.0W (Sleep)';
          gpuArc.setAttribute('stroke-dasharray', '12 360');
          gpuArc.setAttribute('stroke', '#38bdf8');
          gpuBadge.textContent = 'SLEEPING';
          gpuBadge.className = 'status-badge info';
        }
      } else if (hasGpuTemp) {
        if ($('ovGpuTempBarWrap')) $('ovGpuTempBarWrap').classList.remove('hidden');
        $('ovGpuTemp').textContent = toDispTemp(c.gpuTempC).toFixed(1);
        if ($('ovGpuTempUnit')) $('ovGpuTempUnit').textContent = tempSym();
        $('ovGpuLoad').textContent = `${dGpuLoad.toFixed(0)}%`;
        const gpuPct = Math.min(100, Math.max(0, (c.gpuTempC / 95.0) * 100.0));
        $('ovGpuBar').style.width = `${gpuPct.toFixed(1)}%`;
        gpuArc.setAttribute('stroke-dasharray', `${((gpuPct / 100.0) * hexPerim).toFixed(1)} 360`);
      } else {
        if ($('ovGpuTempBarWrap')) $('ovGpuTempBarWrap').classList.add('hidden');
        $('ovGpuTemp').textContent = `${dGpuLoad.toFixed(0)}`;
        if ($('ovGpuTempUnit')) $('ovGpuTempUnit').textContent = '%';
        $('ovGpuLoad').textContent = 'LOAD';
        gpuArc.setAttribute('stroke-dasharray', `${((Math.max(4, dGpuLoad) / 100.0) * hexPerim).toFixed(1)} 360`);
      }

      if (!isD3Sleep) {
        $('ovGpuClock').textContent = c.gpuClockMhz > 0 ? `${c.gpuClockMhz.toFixed(0)} MHz` : 'Active';
        const gpuLoadEl = $('ovGpuLoad');
        gpuLoadEl.style.color = dGpuLoad >= 92 ? '#f43f5e' : dGpuLoad >= 78 ? '#f59e0b' : '#10b981';
        const ratedTgp = (c.gpuPowerLimitW || id?.gpuMaxPowerW || 0);
        $('ovGpuPower').textContent = c.gpuPowerW > 0
          ? (ratedTgp > 0 ? `${c.gpuPowerW.toFixed(1)}/${ratedTgp.toFixed(0)}W` : `${c.gpuPowerW.toFixed(1)}W`)
          : 'dGPU';
      }

      const dgpuVendorTag = /NVIDIA|GeForce|RTX|GTX|Quadro/i.test(id?.gpuName || '')
        ? (/RTX/i.test(id?.gpuName || '') ? ' (RTX)' : ' (NVIDIA)')
        : (/AMD|Radeon/i.test(id?.gpuName || '') ? ' (AMD)' : (/Arc/i.test(id?.gpuName || '') ? ' (Arc)' : ''));
      if ($('ovGpuUtilTitle')) $('ovGpuUtilTitle').textContent = hasDualGpu ? `dGPU${dgpuVendorTag} UTIL` : 'GPU UTILIZATION';
      if ($('ovGpuUtilBarLbl')) $('ovGpuUtilBarLbl').textContent = `${dGpuLoad.toFixed(1)}%`;
      if ($('ovGpuUtilBar')) {
        $('ovGpuUtilBar').style.width = `${dGpuLoad.toFixed(1)}%`;
        $('ovGpuUtilBar').className = dGpuLoad >= 92 ? 'therm-bar-fill hot' : dGpuLoad >= 78 ? 'therm-bar-fill warm' : 'therm-bar-fill gpu-fill';
      }

      if ($('ovIgpuSubbarWrap')) {
        $('ovIgpuSubbarWrap').classList.toggle('hidden', !hasDualGpu);
        if (hasDualGpu) {
          const shortIgpu = (id.integratedGpuName || 'iGPU').replace(/\(R\)|\(TM\)|Graphics/gi, '').trim() || 'iGPU';
          const maxSharedGb = (id?.integratedGpuMaxSharedGb || 8.0);
          const usedSharedGb = (c.integratedGpuMemMb || 0) / 1024.0;
          const iMemTxt = (c.integratedGpuMemMb || 0) > 0
            ? (c.integratedGpuMemMb >= 1000
                ? ` • ${usedSharedGb.toFixed(1)}/${maxSharedGb.toFixed(1)} GB Shared`
                : ` • ${c.integratedGpuMemMb.toFixed(0)} MB / ${maxSharedGb.toFixed(0)} GB Shared`)
            : '';
          if ($('ovIgpuUtilTitle')) $('ovIgpuUtilTitle').textContent = `${shortIgpu.toUpperCase()} (iGPU)`;
          if ($('ovIgpuUtilBarLbl')) $('ovIgpuUtilBarLbl').textContent = `${iGpuLoad.toFixed(1)}%${iMemTxt}`;
          if ($('ovIgpuUtilBar')) $('ovIgpuUtilBar').style.width = `${iGpuLoad.toFixed(1)}%`;
        }
      }

      if (isD3Sleep) {
        $('ovGpuBar').className = 'therm-bar-fill cpu-cool';
      } else if (hasGpuTemp && (c.gpuTempC >= 85 || c.gpuThrottling)) {
        gpuBadge.textContent = 'HOT';
        gpuBadge.className = 'status-badge danger';
        $('ovGpuBar').className = 'therm-bar-fill hot';
        gpuArc.setAttribute('stroke', '#f43f5e');
      } else if (hasGpuTemp && c.gpuTempC >= 78) {
        gpuBadge.textContent = 'HIGH LOAD';
        gpuBadge.className = 'status-badge warn';
        $('ovGpuBar').className = 'therm-bar-fill warm';
        gpuArc.setAttribute('stroke', '#f59e0b');
      } else {
        gpuBadge.textContent = 'OPTIMAL';
        gpuBadge.className = 'status-badge good';
        $('ovGpuBar').className = 'therm-bar-fill gpu-fill';
        gpuArc.setAttribute('stroke', '#10b981');
      }
      const vramTxt = c.gpuVramTotalMb > 0 ? `VRAM ${c.gpuVramUsedMb.toFixed(0)}/${c.gpuVramTotalMb.toFixed(0)} MB` : 'WDDM GPU';
      if (isD3Sleep && hasDualGpu) {
        const lastDgpuTxt = isFinite(state.sessionGpuMax)
          ? ` • Last dGPU ${toDispTemp(state.sessionGpuMin).toFixed(0)}°/${toDispTemp(state.sessionGpuMax).toFixed(0)}°`
          : '';
        $('ovGpuVram').textContent = `${vramTxt} (Sleep)${lastDgpuTxt}`;
        $('ovGpuPstate').textContent = 'iGPU Active';
        $('ovGpuPstate').title = 'dGPU in RTD3 D3 Sleep (0W) | iGPU handling display';
      } else {
        const gpuMinMax = (hasGpuTemp && !isD3Sleep && isFinite(state.sessionGpuMin))
          ? ` • Min ${toDispTemp(state.sessionGpuMin).toFixed(0)}° / Max ${toDispTemp(state.sessionGpuMax).toFixed(0)}°`
          : '';
        const limTxt = hasGpuTemp && id?.gpuThermalLimitC > 0 ? ` • Limit ${toDispTemp(id.gpuThermalLimitC).toFixed(0)}${tempSym()}` : '';
        $('ovGpuVram').textContent = `${vramTxt}${limTxt}${gpuMinMax}`;
        $('ovGpuPstate').textContent = c.gpuPState || 'P0';
        $('ovGpuPstate').title = `P-State ${c.gpuPState}`;
      }
    }

    // Module 3: Cooling Turbines (0 / 1 / 2+ fans or BIOS-Managed Fallback)
    const maxRatedRpm = id?.fanMaxRatedRpm || 5600;
    const hasFanRpm = !id || !!id.hasHardwareFanRpm;
    const fanCnt = id ? (id.detectedFanCount ?? (hasFanRpm ? 2 : 0)) : 2;
    const dbaBadge = $('ovNoiseDbaBadge');
    const setRotorSpin = (elId, rpm) => {
      const el = $(elId);
      if (!el) return;
      if (rpm < 200) {
        el.style.setProperty('--spin-dur', '0s');
      } else {
        const dur = Math.max(0.18, Math.min(2.6, 2600.0 / rpm));
        el.style.setProperty('--spin-dur', `${dur.toFixed(2)}s`);
      }
    };

    if (!hasFanRpm || fanCnt === 0) {
      if ($('ovDualTurbineStage')) $('ovDualTurbineStage').classList.add('hidden');
      if ($('ovNoFanStage')) $('ovNoFanStage').classList.remove('hidden');
      if ($('ovFanDeckTag')) $('ovFanDeckTag').textContent = 'COOLING SYSTEM';
      dbaBadge.textContent = id?.isElevatedAdmin ? 'BIOS AUTO' : 'STANDARD';
      dbaBadge.className = 'status-badge info';
      if ($('ovFanAcousticLbl')) $('ovFanAcousticLbl').textContent = c.fanNoiseLabel || 'BIOS Controlled';
      if ($('ovFanPkgW')) $('ovFanPkgW').textContent = `${(c.cpuPowerW + c.gpuPowerW).toFixed(1)} W Pkg`;
      if ($('ovFanGuardTag')) {
        $('ovFanGuardTag').textContent = 'BIOS';
        $('ovFanGuardTag').className = 'ok-text';
      }
      if ($('ovNoFanPolicyVal')) $('ovNoFanPolicyVal').textContent = c.windowsPowerPlan || 'BIOS Managed';
      if ($('ovNoFanSensorVal')) $('ovNoFanSensorVal').textContent = id?.isElevatedAdmin ? 'No EC RPM Sensor' : 'Admin Needed for RPM';
      if ($('ovNoFanHint')) {
        $('ovNoFanHint').textContent = id?.isElevatedAdmin
          ? 'Fan curve is regulated automatically by motherboard BIOS / firmware.'
          : 'Grant 1-time Admin access in Cooling or Settings to probe hardware RPM sensors.';
      }
      if ($('ovFanSubMeta')) $('ovFanSubMeta').textContent = id?.coolingCapabilitySummary || c.fanSource || 'BIOS / Power Plan Cooling';
      $('ovFanModeFoot').textContent = c.windowsPowerPlan || 'BIOS Thermal Control';
    } else {
      if ($('ovDualTurbineStage')) {
        $('ovDualTurbineStage').classList.remove('hidden');
        $('ovDualTurbineStage').classList.toggle('single-fan', fanCnt === 1);
      }
      if ($('ovNoFanStage')) $('ovNoFanStage').classList.add('hidden');
      if ($('ovFan2Pod')) $('ovFan2Pod').classList.toggle('hidden', fanCnt === 1);
      if ($('ovFanDeckTag')) $('ovFanDeckTag').textContent = fanCnt === 1 ? 'COOLING TURBINE' : 'DUAL COOLING TURBINES';
      if ($('ovFan1Label')) $('ovFan1Label').textContent = id?.fan1Label || 'FAN 1 • CPU';
      if ($('ovFan2Label')) $('ovFan2Label').textContent = id?.fan2Label || 'FAN 2 • GPU';

      dbaBadge.textContent = c.fanNoiseDba > 0 ? `${c.fanNoiseDba.toFixed(1)} dBA` : 'ACTIVE';
      dbaBadge.className = c.fanNoiseDba >= 49.5 ? 'status-badge warn' : c.fanNoiseDba < 36 ? 'status-badge good' : 'status-badge info';
      if ($('ovFanAcousticLbl')) $('ovFanAcousticLbl').textContent = c.fanNoiseLabel || 'Active Cooling';
      if ($('ovFanPkgW')) $('ovFanPkgW').textContent = `${(c.cpuPowerW + c.gpuPowerW).toFixed(1)} W Pkg`;
      if ($('ovFanGuardTag')) {
        const fMode = state.fanControl?.mode || 'auto';
        $('ovFanGuardTag').textContent = c.coolerBoostActive ? 'Max Boost'
          : !id?.canControlFans ? 'BIOS Tach'
          : fMode === 'manual' ? 'Manual'
          : fMode === 'custom' ? 'Custom'
          : 'Auto EC';
        $('ovFanGuardTag').className = c.coolerBoostActive ? 'warn-text' : 'ok-text';
      }
      $('ovFan1RpmBig').innerHTML = `${c.cpuFanRpm} <small>RPM</small>`;
      $('ovFan2RpmBig').innerHTML = `${c.gpuFanRpm} <small>RPM</small>`;
      $('ovFan1DutyTxt').textContent = `${c.cpuFanDutyPct}%`;
      $('ovFan2DutyTxt').textContent = c.gpuFanRpm > 0 ? `${c.gpuFanDutyPct}%` : 'Idle';
      if ($('ovFan1Bar')) {
        $('ovFan1Bar').style.width = `${Math.min(100, Math.max(0, c.cpuFanDutyPct))}%`;
        $('ovFan1Bar').className = c.cpuFanDutyPct >= 88 ? 'therm-bar-fill hot' : c.cpuFanDutyPct >= 72 ? 'therm-bar-fill warm' : 'therm-bar-fill cpu-cool';
      }
      if ($('ovFan2Bar')) {
        $('ovFan2Bar').style.width = `${Math.min(100, Math.max(0, c.gpuFanDutyPct))}%`;
        $('ovFan2Bar').className = c.gpuFanDutyPct >= 88 ? 'therm-bar-fill hot' : c.gpuFanDutyPct >= 72 ? 'therm-bar-fill warm' : 'therm-bar-fill gpu-fill';
      }
      if ($('ovFanSubMeta')) {
        $('ovFanSubMeta').textContent = `${id?.coolingSystemName || 'Active Cooling'} • Max ${maxRatedRpm} RPM • ${c.fanSource || 'Hardware Tachometer'}`;
      }
      setRotorSpin('svgFan1Rotor', c.cpuFanRpm);
      setRotorSpin('svgFan2Rotor', fanCnt >= 2 ? c.gpuFanRpm : 0);

      $('ovFanModeFoot').textContent = id?.canControlFans
        ? (state.fanControl?.modeLabel || 'Auto Thermal Control')
        : `${c.windowsPowerPlan || 'BIOS Controlled'} (${fanCnt === 1 ? 'Single Fan' : 'Dual Tach'})`;
    }

    // Subsystem Vitals Strip
    $('ovVitalRam').textContent = `${c.ramUsedGb.toFixed(1)} / ${c.ramTotalGb.toFixed(1)} GB (${c.ramLoadPct.toFixed(0)}%)`;
    $('ovVitalRamBar').style.width = `${Math.min(100, c.ramLoadPct)}%`;
    $('ovVitalRamBar').className = c.ramLoadPct >= 92 ? 'therm-bar-fill hot' : c.ramLoadPct >= 84 ? 'therm-bar-fill warm' : 'therm-bar-fill sys-fill';

    if ($('ovVitalSsdTemp')) {
      $('ovVitalSsdTemp').textContent = c.ssdTempC > 0 ? `${toDispTemp(c.ssdTempC).toFixed(0)}${tempSym()} • ${c.diskActivePct.toFixed(0)}%` : `${c.diskActivePct.toFixed(0)}%`;
      $('ovVitalSsdTemp').style.color = c.ssdTempC >= 70 ? '#f43f5e' : c.ssdTempC >= 60 ? '#f59e0b' : 'var(--text-muted)';
    }
    $('ovVitalDiskIo').innerHTML = `<span style="color:#38bdf8">R</span> ${c.diskReadMbps.toFixed(1)} • <span style="color:#10b981">W</span> ${c.diskWriteMbps.toFixed(1)} MB/s`;
    $('ovVitalDiskBar').style.width = `${Math.min(100, Math.max(3, c.diskActivePct))}%`;

    $('ovVitalNet').innerHTML = `<span style="color:#38bdf8">↓</span> ${fmtRateKbps(c.netRecvKbps)} • <span style="color:#10b981">↑</span> ${fmtRateKbps(c.netSentKbps)}`;
    const curNetMode = state.settings?.netUnit || 'mbps';
    if ($('ovNetCardTitle')) {
      $('ovNetCardTitle').textContent = (c.netAdapterName || 'NETWORK').toUpperCase();
    }
    if ($('btnSwapNetUnit')) {
      $('btnSwapNetUnit').textContent = curNetMode === 'mbps' ? 'Mbps ⇄' : 'MB/s ⇄';
    }
    const totalMbps = ((c.netRecvKbps + c.netSentKbps) * 1024.0 * 8.0) / 1_000_000.0;
    const netBarPct = Math.min(100, Math.max(3, Math.log10(1 + totalMbps * 10) * 33));
    $('ovVitalNetBar').style.width = `${netBarPct.toFixed(0)}%`;

    const totW = c.cpuPowerW + c.gpuPowerW;

    // Quick Hardware Controls Card (Display Hz, Brightness, Battery/Power, System Drive)
    renderDisplayHzButtons('ovHzGroup');
    if (state.displayInfo && state.displayInfo.width > 0 && $('ovDisplayResLabel')) {
      $('ovDisplayResLabel').textContent = `${state.displayInfo.width}×${state.displayInfo.height} @ ${state.displayInfo.currentHz}Hz`;
    }
    if ($('ovBrightnessWrap') && state.displayInfo) {
      const bSup = !!state.displayInfo.brightnessSupported && state.displayInfo.brightnessPct >= 0;
      $('ovBrightnessWrap').classList.toggle('hidden', !bSup);
      if (bSup) {
        const sl = $('ovBrightnessSlider');
        const activeDrag = document.hasFocus() && document.activeElement === sl;
        if (!activeDrag && sl) {
          sl.value = state.displayInfo.brightnessPct;
          if ($('ovBrightnessVal')) $('ovBrightnessVal').textContent = `${state.displayInfo.brightnessPct}%`;
        }
      }
    }
    if ($('btnOvQuickHud')) $('btnOvQuickHud').classList.toggle('active-hud', state.miniHudOpen);

    if ($('ovPwrSourceVal')) {
      if (state.identity && !state.identity.hasBattery) {
        $('ovPwrSourceLbl').textContent = 'System Power Draw';
        $('ovPwrSourceVal').textContent = `AC • ${totW.toFixed(1)} W`;
        const deskRatedW = Math.max(80, (state.identity?.cpuPl2Watts || 85) + (state.identity?.gpuMaxPowerW || 60));
        $('ovBatteryBar').style.width = `${Math.min(100, Math.max(8, (totW / deskRatedW) * 100)).toFixed(0)}%`;
      } else {
        $('ovPwrSourceLbl').textContent = c.acOnline ? 'AC Power Connected' : 'Battery Power';
        const rateStr = c.batteryRateW > 0.5 ? ` (${c.batteryRateW.toFixed(1)}W)` : '';
        $('ovPwrSourceVal').textContent = `${c.batteryPct.toFixed(0)}%${rateStr}`;
        $('ovBatteryBar').style.width = `${Math.min(100, Math.max(5, c.batteryPct)).toFixed(0)}%`;
      }
    }

    if (state.drives && state.drives.length > 0 && $('ovDrivePrimaryVal')) {
      const d0 = state.drives[0];
      $('ovDrivePrimaryLbl').textContent = `Drive ${d0.name} (${d0.freeGb.toFixed(0)} GB Free)`;
      $('ovDrivePrimaryVal').textContent = `${d0.usedGb.toFixed(0)} / ${d0.totalGb.toFixed(0)} GB`;
      $('ovDrivePrimaryBar').style.width = `${Math.min(100, Math.max(4, d0.usedPct)).toFixed(0)}%`;
      $('ovDrivePrimaryBar').className = d0.usedPct >= 92 ? 'therm-bar-fill hot' : d0.usedPct >= 84 ? 'therm-bar-fill warm' : 'therm-bar-fill sys-fill';
    }

    renderOverviewVerdictCard();
  }

  function renderDisplayHzButtons(containerId) {
    const box = $(containerId);
    const di = state.displayInfo;
    if (!box || !di || !di.supportedHz || di.supportedHz.length === 0) return;
    const sig = `${di.currentHz}:${di.supportedHz.join(',')}`;
    if (box.dataset.sig === sig) return;
    box.dataset.sig = sig;
    box.innerHTML = '';
    di.supportedHz.forEach(hz => {
      const btn = document.createElement('button');
      btn.className = `chip ${hz === di.currentHz ? 'active' : ''}`;
      btn.textContent = `${hz} Hz`;
      btn.addEventListener('click', async () => {
        const res = await postJson('/api/display/hz', { hz });
        if (res && res.ok === false) {
          flashMsg('settingsSaveMsg', `✕ ${res.message || 'Refresh rate declined by driver'}`);
        }
        if (res && res.displayInfo) {
          state.displayInfo = res.displayInfo;
          if ($('ovHzGroup')) $('ovHzGroup').dataset.sig = '';
          if ($('setHzGroup')) $('setHzGroup').dataset.sig = '';
          renderOverviewCards();
          populateSettingsForm();
        }
      });
      box.appendChild(btn);
    });
  }

  function renderPerCoreAndProcesses() {
    const c = state.current;
    if (!c) return;

    $('ovPeakClockInline').textContent = `${(c.cpuClockMhz / 1000).toFixed(2)} GHz`;
    const cores = c.coreLoads || [];
    if (cores.length > 0) {
      $('coreCountLabel').textContent = cores.length;
      const grid = $('perCoreGrid');
      grid.innerHTML = '';
      const isLight = document.documentElement.getAttribute('data-theme') === 'daylight';
      cores.forEach((ld, idx) => {
        const col = ld >= 85
          ? (isLight ? '#dc2626' : '#fb7185')
          : ld >= 50
            ? (isLight ? '#b45309' : '#fbbf24')
            : (isLight ? '#0284c7' : '#38bdf8');
        const div = document.createElement('div');
        div.className = 'core-cell';
        div.style.borderLeft = `2.5px solid ${col}`;
        div.innerHTML = `<span>T${idx}</span><strong style="color:${col}">${ld.toFixed(0)}%</strong>`;
        grid.appendChild(div);
      });
    }

    const pList = $('topProcessesList');
    pList.innerHTML = '';
    const procs = c.topProcesses || [];
    const availH = pList.clientHeight || 120;
    const maxRowsFit = Math.max(2, Math.floor((availH - 22) / 24));
    const visibleProcs = procs.slice(0, maxRowsFit);

    if (visibleProcs.length === 0) {
      pList.innerHTML = `<div class="proc-row"><span class="proc-name">System Idle</span><span class="proc-cpu">0.0%</span><span class="proc-gpu"></span><span class="proc-mem">—</span></div>`;
    } else {
      visibleProcs.forEach(pr => {
        const row = document.createElement('div');
        row.className = 'proc-row';
        const gpuCol = (pr.gpuPct || 0) >= 0.5 ? `${pr.gpuPct.toFixed(0)}%` : '—';
        row.innerHTML = `<span class="proc-name">${esc(pr.name)}</span><span class="proc-cpu">${pr.cpuPct.toFixed(1)}%</span><span class="proc-gpu">${gpuCol}</span><span class="proc-mem">${pr.memoryMb.toFixed(0)} MB</span>`;
        pList.appendChild(row);
      });

      const foot = document.createElement('div');
      foot.className = 'proc-foot-summary';
      const gpuFoot = state.identity?.hasHybridDualGpu
        ? `dGPU ${(c.discreteGpuLoadPct ?? 0).toFixed(0)}% • iGPU ${(c.integratedGpuLoadPct ?? 0).toFixed(0)}%`
        : `GPU ${c.gpuLoadPct.toFixed(0)}%`;
      foot.innerHTML = `<span>Showing top ${visibleProcs.length} active apps</span><span>CPU ${c.cpuLoadPct.toFixed(0)}% • ${gpuFoot}</span>`;
      pList.appendChild(foot);
    }
  }

  function renderOverviewVerdictCard() {
    const d = state.diagnostics;
    if (!d) return;
    if ($('ovHealthGrade')) {
      $('ovHealthGrade').textContent = d.healthGrade;
      $('ovHealthGrade').style.color = d.healthTone === 'good' ? '#10b981' : d.healthTone === 'warn' ? '#f59e0b' : '#f43f5e';
    }
    if ($('ovHealthScore')) $('ovHealthScore').textContent = d.thermalHealthScore;
    if ($('ovHealthBar')) {
      $('ovHealthBar').style.width = `${Math.min(100, d.thermalHealthScore)}%`;
      $('ovHealthBar').className = d.healthTone === 'good' ? 'therm-bar-fill gpu-fill' : d.healthTone === 'warn' ? 'therm-bar-fill warm' : 'therm-bar-fill hot';
    }
  }

  // ---------- Fan & Cooling Studio + Interactive Drag-Node Curve Canvas ----------
  function syncFanEditorFromSettings() {
    const s = state.settings;
    if (!s) return;
    if (!state.curveDirty) {
      state.editCpuTemps = (s.customCpuTemps || [40, 55, 64, 73, 80, 88]).slice();
      state.editCpuDuties = (s.customCpuDuties || [35, 44, 54, 65, 78, 92]).slice();
      state.editGpuTemps = (s.customGpuTemps || [40, 55, 61, 68, 75, 83]).slice();
      state.editGpuDuties = (s.customGpuDuties || [0, 42, 52, 64, 78, 92]).slice();
    }
    const mCpu = (s.manualCpuFanPct && s.manualCpuFanPct > 0) ? s.manualCpuFanPct : 55;
    const mGpu = (s.manualGpuFanPct && s.manualGpuFanPct > 0) ? s.manualGpuFanPct : 55;
    $('rngManualCpu').value = mCpu;
    $('lblManualCpuPct').textContent = `${mCpu}%`;
    $('rngManualGpu').value = mGpu;
    $('lblManualGpuPct').textContent = `${mGpu}%`;

    $('chkDndOverlay').checked = s.enableDndOverlayAlert !== false;
    $('chkLowFanWarn').checked = s.lowFanWarningEnabled !== false;
    $('inpLowFanCpuC').value = s.lowFanAlertCpuC ?? 82;
    $('inpLowFanGpuC').value = s.lowFanAlertGpuC ?? 76;
    $('chkAutoRestoreFan').checked = s.autoRestoreFanOnCriticalTemp !== false;
    $('chkSyncFanPlan').checked = s.syncFanWithPowerPlan !== false;
  }

  function renderFanStudioView() {
    const fc = state.fanControl;
    const c = state.current;
    const id = state.identity;
    const isAdm = !!(id?.isElevatedAdmin);
    const isMsi = !!(id?.isMsiHardware);
    const canCtrl = !id || !!id.canControlFans;
    const hasFanRpm = !id || !!id.hasHardwareFanRpm;
    const fanCnt = id ? (id.detectedFanCount ?? (hasFanRpm ? 2 : 0)) : 2;
    const hasGpuTemp = !!(id && id.hasGpuTempSensor && c && c.gpuTempC > 1) || (!id && c && c.gpuTempC > 1);

    $('fanAdminBanner').classList.toggle('hidden', isAdm || !isMsi);
    if ($('fanUniversalBanner')) {
      $('fanUniversalBanner').classList.toggle('hidden', canCtrl);
      if ($('btnElevateUniversalBanner')) $('btnElevateUniversalBanner').classList.toggle('hidden', isAdm);
      if ($('fanUniversalTitle') && $('fanUniversalDesc')) {
        if (!isAdm && !isMsi) {
          $('fanUniversalTitle').textContent = 'Standard User Mode — Power-Plan Cooling Active';
          $('fanUniversalDesc').textContent = 'Run once as Administrator to probe motherboard SuperIO / NVML fan RPM sensors, or switch Windows Power Plans below.';
        } else {
          $('fanUniversalTitle').textContent = 'BIOS / Firmware Managed Cooling (Read-Only Telemetry)';
          $('fanUniversalDesc').textContent = `Direct EC fan curve overrides are hardware-locked on this ${id?.vendorFamily || 'PC'} motherboard. Control cooling aggressiveness with Windows Power Plans:`;
        }
      }
    }

    ['fanModeCards', 'manualSlidersBox', 'btnApplyCustomCurve', 'btnCopyPresetToCustom', 'btnRestorePlanAuto', 'btnFanCoolerBoostToggle', 'fanCurveCanvas'].forEach(elId => {
      if ($(elId)) $(elId).classList.toggle('fan-controls-readonly', !canCtrl);
    });

    const mode = fc?.mode || state.settings?.fanMode || 'auto';
    document.querySelectorAll('#fanModeCards .fan-mode-card').forEach(card => {
      card.classList.toggle('active', card.dataset.fmode === mode);
    });

    if ($('btnChanFan1')) $('btnChanFan1').textContent = id?.fan1Label || 'Fan 1 • CPU';
    if ($('btnChanFan2')) {
      $('btnChanFan2').classList.toggle('hidden', fanCnt < 2);
      $('btnChanFan2').textContent = id?.fan2Label || 'Fan 2 • GPU';
    }
    if ($('fan1KpiLbl')) $('fan1KpiLbl').textContent = hasFanRpm ? (id?.fan1Label || 'CPU Fan 1') : 'Cooling Control';
    if ($('fan2KpiLbl')) $('fan2KpiLbl').textContent = id?.fan2Label || 'GPU Fan 2';
    if ($('fan2KpiBox')) $('fan2KpiBox').classList.toggle('hidden', !hasFanRpm || fanCnt < 2);

    if (c) {
      $('fnLiveFan1').textContent = hasFanRpm && fanCnt >= 1
        ? `${c.cpuFanRpm} RPM (${c.cpuFanDutyPct}%)`
        : (c.windowsPowerPlan || 'BIOS Auto');
      $('fnLiveFan2').textContent = hasFanRpm && fanCnt >= 2
        ? `${c.gpuFanRpm} RPM (${c.gpuFanDutyPct}%)`
        : 'N/A';
      $('fnLiveNoise').textContent = hasFanRpm && c.fanNoiseDba > 0
        ? `~${c.fanNoiseDba.toFixed(1)} dBA (${c.fanNoiseLabel})`
        : (c.fanNoiseLabel || 'BIOS Controlled');

      const tj = id?.cpuTjMaxC || 100.0;
      const gl = id?.gpuThermalLimitC || 87.0;
      const cpuMar = Math.max(0, tj - c.cpuTempC);
      const gpuMar = Math.max(0, gl - c.gpuTempC);
      const totPkgW = c.cpuPowerW + c.gpuPowerW;
      const fScale = state.settings?.tempUnit === 'F' ? 9 / 5 : 1;
      const totRatedW = Math.max(80, (id?.cpuPl2Watts || 85) + (id?.gpuMaxPowerW || 60));
      if ($('fnMarginCpu')) $('fnMarginCpu').textContent = `${(cpuMar * fScale).toFixed(1)} ${tempSym()}`;
      if ($('fnMarginGpu')) $('fnMarginGpu').textContent = hasGpuTemp ? `${(gpuMar * fScale).toFixed(1)} ${tempSym()}` : 'No Sensor';
      if ($('fnTotalPkgW')) $('fnTotalPkgW').textContent = `${totPkgW.toFixed(1)} W`;
      if ($('fnMarginCpuBarTxt')) $('fnMarginCpuBarTxt').textContent = `${toDispTemp(c.cpuTempC).toFixed(1)} / ${toDispTemp(tj).toFixed(0)} ${tempSym()}`;
      if ($('fnMarginCpuBar')) {
        $('fnMarginCpuBar').style.width = `${Math.min(100, Math.max(5, (c.cpuTempC / tj) * 100)).toFixed(0)}%`;
        $('fnMarginCpuBar').className = c.cpuTempC >= 93 ? 'therm-bar-fill hot' : c.cpuTempC >= 85 ? 'therm-bar-fill warm' : 'therm-bar-fill cpu-cool';
      }
      if ($('fnMarginGpuBarTxt')) {
        $('fnMarginGpuBarTxt').textContent = hasGpuTemp
          ? `${toDispTemp(c.gpuTempC).toFixed(1)} / ${toDispTemp(gl).toFixed(0)} ${tempSym()}`
          : `${(c.gpuLoadPct || 0).toFixed(0)}% Load`;
      }
      if ($('fnMarginGpuBar')) {
        const barPct = hasGpuTemp ? (c.gpuTempC / gl) * 100 : (c.gpuLoadPct || 0);
        $('fnMarginGpuBar').style.width = `${Math.min(100, Math.max(5, barPct)).toFixed(0)}%`;
        $('fnMarginGpuBar').className = hasGpuTemp
          ? (c.gpuTempC >= 85 ? 'therm-bar-fill hot' : c.gpuTempC >= 78 ? 'therm-bar-fill warm' : 'therm-bar-fill gpu-fill')
          : 'therm-bar-fill gpu-fill';
      }
      if ($('fnPkgLoadBarTxt')) $('fnPkgLoadBarTxt').textContent = `${totPkgW.toFixed(1)} / ${totRatedW.toFixed(0)} W`;
      if ($('fnPkgLoadBar')) $('fnPkgLoadBar').style.width = `${Math.min(100, Math.max(4, (totPkgW / totRatedW) * 100)).toFixed(0)}%`;
      if ($('fnBackendSource')) $('fnBackendSource').textContent = c.fanSource || 'Hardware EC';
    }
    if (fc) {
      $('fnLiveStatus').textContent = canCtrl ? fc.modeLabel : (c?.windowsPowerPlan || 'BIOS Managed');
      $('btnFanCoolerBoostToggle').classList.toggle('boost-active', !!fc.coolerBoostActive);
    }

    renderFanCurveCanvas();
  }

  function initFanCurveDragCanvas() {
    const canvas = $('fanCurveCanvas');
    if (!canvas) return;

    const getPlot = () => {
      const r = canvas.getBoundingClientRect();
      const pad = { top: 18, right: 26, bottom: 30, left: 48 };
      return { r, pad, pw: Math.max(60, r.width - pad.left - pad.right), ph: Math.max(60, r.height - pad.top - pad.bottom) };
    };

    canvas.addEventListener('mousedown', e => {
      if (!state.identity?.canControlFans) return;
      const { r, pad, pw, ph } = getPlot();
      const mx = e.clientX - r.left, my = e.clientY - r.top;
      const isCpu = state.editingCurveChannel === 'cpu';
      const fc = state.fanControl;
      const mode = fc?.mode || 'auto';
      const showEditable = mode === 'custom' || state.curveDirty;
      const dispTemps = showEditable
        ? (isCpu ? state.editCpuTemps : state.editGpuTemps)
        : (isCpu ? (fc?.cpuCurveTemps || state.editCpuTemps) : (fc?.gpuCurveTemps || state.editGpuTemps));
      const dispDuties = showEditable
        ? (isCpu ? state.editCpuDuties : state.editGpuDuties)
        : (isCpu ? (fc?.cpuCurveDuties || state.editCpuDuties) : (fc?.gpuCurveDuties || state.editGpuDuties));

      let bestIdx = -1, bestDist = 26;
      for (let i = 0; i < 6; i++) {
        const nx = pad.left + ((dispTemps[i] - 20) / 80.0) * pw;
        const ny = pad.top + ph - (dispDuties[i] / 100.0) * ph;
        const dist = Math.hypot(mx - nx, my - ny);
        if (dist < bestDist) { bestDist = dist; bestIdx = i; }
      }
      if (bestIdx >= 0 && !showEditable) {
        if (isCpu) {
          state.editCpuTemps = dispTemps.slice();
          state.editCpuDuties = dispDuties.slice();
        } else {
          state.editGpuTemps = dispTemps.slice();
          state.editGpuDuties = dispDuties.slice();
        }
      }
      state.draggingNodeIdx = bestIdx;
    });

    window.addEventListener('mousemove', e => {
      if (state.draggingNodeIdx < 0 || state.activeView !== 'fans') return;
      const canvasEl = $('fanCurveCanvas');
      if (!canvasEl) return;
      const { r, pad, ph } = getPlot();
      const my = e.clientY - r.top;
      const duty = Math.round(Math.min(100, Math.max(0, ((pad.top + ph - my) / ph) * 100)));

      const idx = state.draggingNodeIdx;
      const duties = state.editingCurveChannel === 'cpu' ? state.editCpuDuties : state.editGpuDuties;
      duties[idx] = duty;
      // Keep curve monotonic non-decreasing for smooth hardware control
      for (let j = idx + 1; j < 6; j++) { if (duties[j] < duty) duties[j] = duty; }
      for (let j = 0; j < idx; j++) { if (duties[j] > duty) duties[j] = duty; }
      state.curveDirty = true;
      renderFanCurveCanvas();
    });

    window.addEventListener('mouseup', () => {
      state.draggingNodeIdx = -1;
    });
  }

  function renderFanCurveCanvas() {
    const setup = setupHiDpiCanvas('fanCurveCanvas');
    if (!setup) return;
    const { ctx, w, h } = setup;

    const isLight = document.documentElement.getAttribute('data-theme') === 'daylight';
    const gridCol = isLight ? 'rgba(15, 23, 42, 0.09)' : 'rgba(148, 163, 184, 0.12)';
    const labelCol = isLight ? '#475569' : '#94a3b8';

    const pad = { top: 18, right: 26, bottom: 30, left: 48 };
    const pw = Math.max(60, w - pad.left - pad.right);
    const ph = Math.max(60, h - pad.top - pad.bottom);

    const isCpu = state.editingCurveChannel === 'cpu';
    const fc = state.fanControl;
    const mode = fc?.mode || 'auto';
    // Show editable custom nodes when in custom mode or dirty, otherwise show active curve!
    const showEditable = mode === 'custom' || state.curveDirty;
    const temps = showEditable
      ? (isCpu ? state.editCpuTemps : state.editGpuTemps)
      : (isCpu ? (fc?.cpuCurveTemps || state.editCpuTemps) : (fc?.gpuCurveTemps || state.editGpuTemps));
    const duties = showEditable
      ? (isCpu ? state.editCpuDuties : state.editGpuDuties)
      : (isCpu ? (fc?.cpuCurveDuties || state.editCpuDuties) : (fc?.gpuCurveDuties || state.editGpuDuties));

    const xOf = tC => pad.left + ((Math.min(100, Math.max(20, tC)) - 20) / 80.0) * pw;
    const yOf = pct => pad.top + ph - (Math.min(100, Math.max(0, pct)) / 100.0) * ph;

    // Grid: Y = 0, 25, 50, 75, 100% | X = 20, 40, 60, 80, 100°C
    ctx.strokeStyle = gridCol;
    ctx.lineWidth = 1;
    ctx.font = '11px "Segoe UI", sans-serif';
    for (let i = 0; i <= 4; i++) {
      const y = pad.top + (ph / 4) * i;
      ctx.beginPath(); ctx.moveTo(pad.left, y); ctx.lineTo(pad.left + pw, y); ctx.stroke();
      ctx.fillStyle = labelCol; ctx.textAlign = 'right';
      ctx.fillText(`${100 - i * 25}%`, pad.left - 8, y + 4);

      const x = pad.left + (pw / 4) * i;
      ctx.beginPath(); ctx.moveTo(x, pad.top); ctx.lineTo(x, pad.top + ph); ctx.stroke();
      ctx.textAlign = 'center';
      ctx.fillText(`${toDispTemp(20 + i * 20).toFixed(0)}${tempSym()}`, x, pad.top + ph + 19);
    }

    const lineCol = isCpu ? '#38bdf8' : '#10b981';

    // Area fill under curve
    const grad = ctx.createLinearGradient(0, pad.top, 0, pad.top + ph);
    grad.addColorStop(0, hexAlpha(lineCol, 0.25));
    grad.addColorStop(1, hexAlpha(lineCol, 0.02));
    ctx.beginPath();
    ctx.moveTo(xOf(20), yOf(duties[0]));
    for (let i = 0; i < 6; i++) ctx.lineTo(xOf(temps[i]), yOf(duties[i]));
    ctx.lineTo(xOf(100), yOf(Math.max(duties[5], 96)));
    ctx.lineTo(xOf(100), pad.top + ph);
    ctx.lineTo(xOf(20), pad.top + ph);
    ctx.closePath();
    ctx.fillStyle = grad;
    ctx.fill();

    // Curve stroke
    ctx.beginPath();
    ctx.moveTo(xOf(20), yOf(duties[0]));
    for (let i = 0; i < 6; i++) ctx.lineTo(xOf(temps[i]), yOf(duties[i]));
    ctx.lineTo(xOf(100), yOf(Math.max(duties[5], 96)));
    ctx.strokeStyle = lineCol;
    ctx.lineWidth = 2.5;
    ctx.stroke();

    // Live operating crosshair (current CPU or GPU temperature & duty %)
    if (state.current) {
      const liveTemp = isCpu ? state.current.cpuTempC : state.current.gpuTempC;
      const liveDuty = isCpu ? state.current.cpuFanDutyPct : state.current.gpuFanDutyPct;
      const hasLiveTemp = isCpu || liveTemp > 1;
      const lx = xOf(hasLiveTemp ? liveTemp : 20), ly = yOf(liveDuty);

      if (hasLiveTemp) {
        ctx.save();
        ctx.setLineDash([4, 4]);
        ctx.strokeStyle = 'rgba(245, 158, 11, 0.6)';
        ctx.beginPath(); ctx.moveTo(lx, pad.top); ctx.lineTo(lx, pad.top + ph); ctx.stroke();
        ctx.restore();
      }

      ctx.fillStyle = isLight ? '#d97706' : '#f59e0b';
      ctx.beginPath(); ctx.arc(lx, ly, 5.5, 0, Math.PI * 2); ctx.fill();
      ctx.fillStyle = isLight ? '#b45309' : '#fbbf24';
      ctx.font = 'bold 10.5px "Segoe UI", sans-serif';
      const labelTxt = hasLiveTemp
        ? `Live: ${toDispTemp(liveTemp).toFixed(0)}${tempSym()} → ${liveDuty}%`
        : `Live: ${state.current.gpuPState === 'D3 Sleep' ? 'D3 Sleep' : 'N/A'} → ${liveDuty}%`;
      const alignRight = hasLiveTemp && liveTemp > 78;
      ctx.textAlign = alignRight ? 'right' : 'left';
      ctx.fillText(labelTxt, alignRight ? lx - 9 : lx + 9, Math.max(pad.top + 12, ly - 6));
    }

    // Draggable 6 Curve Nodes
    for (let i = 0; i < 6; i++) {
      const nx = xOf(temps[i]), ny = yOf(duties[i]);
      ctx.fillStyle = '#0f172a';
      ctx.beginPath(); ctx.arc(nx, ny, 6.5, 0, Math.PI * 2); ctx.fill();
      ctx.lineWidth = 2.2;
      ctx.strokeStyle = lineCol;
      ctx.stroke();

      ctx.fillStyle = isLight ? '#0f172a' : '#f8fafc';
      ctx.font = '600 10px "Segoe UI", sans-serif';
      ctx.textAlign = 'center';
      ctx.fillText(`${duties[i]}%`, nx, ny - 10);
    }

    ctx.restore();
  }

  // ---------- Diagnostics, Stress Table & A/B Compare ----------
  function renderDiagnosticsView() {
    const d = state.diagnostics;
    if (!d) return;

    const hexPerim = 324.0;
    const col = d.healthTone === 'info' ? '#38bdf8' : d.healthTone === 'good' ? '#10b981' : d.healthTone === 'warn' ? '#f59e0b' : '#f43f5e';
    $('diagScoreArc').setAttribute('stroke', col);
    $('diagScoreArc').setAttribute('stroke-dasharray', `${((d.thermalHealthScore / 100) * hexPerim).toFixed(1)} 360`);
    $('diagScoreCircle').textContent = d.totalSamples > 0 ? d.thermalHealthScore : '--';
    if ($('diagGradeBadge')) {
      $('diagGradeBadge').textContent = d.healthGrade;
      $('diagGradeBadge').className = `status-badge ${d.healthTone === 'info' ? 'info' : d.healthTone === 'warn' ? 'warn' : d.healthTone === 'danger' ? 'danger' : 'good'}`;
    }
    $('diagTrackedSpanLabel').textContent = `${d.drift?.spanSummary || '0m'} • ${d.totalSamples.toLocaleString()} samples`;

    const fl = $('diagFindingsList');
    fl.innerHTML = '';
    (d.findings || []).forEach((txt, idx) => {
      const div = document.createElement('div');
      div.className = 'finding-chip';
      const icon = txt.startsWith('Active Profile') ? '⚡'
        : txt.includes('throttling') || txt.includes('limit time') ? '🛡'
        : txt.startsWith('Steady idle') ? '🌡'
        : '🔥';
      const borderCol = idx === 0 ? '#38bdf8'
        : (txt.includes('throttling') && !txt.startsWith('Zero')) ? '#f59e0b'
        : (txt.includes('Latest Stress') ? col : '#10b981');
      div.style.borderLeftColor = borderCol;
      div.textContent = `${icon} ${txt}`;
      fl.appendChild(div);
    });

    if (d.totalSamples > 0) {
      const gpuIdleTxt = d.idleGpuBaselineC > 1 ? `${toDispTemp(d.idleGpuBaselineC).toFixed(1)}${tempSym()}` : '--';
      $('diagIdleBase').textContent = `${toDispTemp(d.idleCpuBaselineC).toFixed(1)}${tempSym()} / ${gpuIdleTxt}`;
      $('diagLoadBase').textContent = `${toDispTemp(d.loadCpuBaselineC).toFixed(1)}${tempSym()} @ ${d.sustainedLoadClockGhz.toFixed(2)} GHz`;
    } else {
      $('diagIdleBase').textContent = '-- / --';
      $('diagLoadBase').textContent = '-- @ -- GHz';
    }
    $('diagOver92').textContent = `${d.cpuTimeOver92Pct.toFixed(2)}%`;
    $('diagThrottlePct').textContent = `${d.cpuThrottleTimePct.toFixed(2)}%`;

    if ($('hbIdleBar')) {
      $('hbIdleBar').style.width = d.totalSamples > 0 ? `${Math.min(100, d.idleCpuBaselineC)}%` : '0%';
      $('hbIdleBar').className = d.idleCpuBaselineC >= 72 ? 'therm-bar-fill hot' : d.idleCpuBaselineC >= 62 ? 'therm-bar-fill warm' : 'therm-bar-fill cpu-cool';
    }
    if ($('hbLoadBar')) $('hbLoadBar').style.width = d.totalSamples > 0 ? `${Math.min(100, d.loadCpuBaselineC)}%` : '0%';
    if ($('hbOver92Bar')) $('hbOver92Bar').style.width = `${Math.max(2, Math.min(100, d.cpuTimeOver92Pct))}%`;
    if ($('hbThrottleBar')) $('hbThrottleBar').style.width = `${Math.max(2, Math.min(100, d.cpuThrottleTimePct))}%`;

    const dr = d.drift || {};
    const drBadge = $('driftToneBadge');
    drBadge.textContent = !dr.hasEnoughSpan ? 'COLLECTING' : dr.verdictTone === 'good' ? 'STABLE' : 'DRIFT ALERT';
    drBadge.className = `status-badge ${dr.verdictTone === 'warn' ? 'warn' : dr.verdictTone === 'good' ? 'good' : 'info'}`;
    $('driftVerdictText').textContent = dr.verdict || '';

    if (dr.hasEnoughSpan) {
      const fScale = state.settings?.tempUnit === 'F' ? 9 / 5 : 1;
      $('driftCpuVals').textContent = `${toDispTemp(dr.earlyOverallCpuC).toFixed(1)} → ${toDispTemp(dr.recentOverallCpuC).toFixed(1)} ${tempSym()} (${fmtDelta(dr.cpuDeltaC * fScale)}${tempSym()})`;
      $('driftGpuVals').textContent = `${toDispTemp(dr.earlyOverallGpuC).toFixed(1)} → ${toDispTemp(dr.recentOverallGpuC).toFixed(1)} ${tempSym()} (${fmtDelta(dr.gpuDeltaC * fScale)}${tempSym()})`;
      $('driftCwVals').textContent  = `${dr.earlyCPerWatt.toFixed(2)} → ${dr.recentCPerWatt.toFixed(2)} °C/W`;
      if ($('driftWindowEarly')) $('driftWindowEarly').textContent = dr.earlyWindowLabel || '--';
      if ($('driftWindowRecent')) $('driftWindowRecent').textContent = dr.recentWindowLabel || '--';
      if ($('driftSpanTotal')) $('driftSpanTotal').textContent = dr.spanSummary || '--';
      if ($('driftCpuBar')) {
        $('driftCpuBar').style.width = `${Math.min(100, Math.max(8, dr.recentOverallCpuC))}%`;
        $('driftCpuBar').className = dr.recentOverallCpuC >= 88 ? 'therm-bar-fill hot' : dr.recentOverallCpuC >= 80 ? 'therm-bar-fill warm' : 'therm-bar-fill cpu-cool';
      }
      if ($('driftGpuBar')) $('driftGpuBar').style.width = `${Math.min(100, Math.max(8, dr.recentOverallGpuC))}%`;
      if ($('driftCwBar')) $('driftCwBar').style.width = `${Math.min(100, Math.max(4, (dr.recentCPerWatt || 0) * 38))}%`;
    } else {
      $('driftCpuVals').textContent = `-- → -- ${tempSym()}`;
      $('driftGpuVals').textContent = `-- → -- ${tempSym()}`;
      $('driftCwVals').textContent = `-- → -- °C/W`;
      if ($('driftCpuBar')) $('driftCpuBar').style.width = '0%';
      if ($('driftGpuBar')) $('driftGpuBar').style.width = '0%';
      if ($('driftCwBar')) $('driftCwBar').style.width = '0%';
    }

    const pmBody = $('planMatrixBody');
    pmBody.innerHTML = '';
    (d.planMatrix || []).forEach(row => {
      const tr = document.createElement('tr');
      tr.innerHTML = `
        <td><strong>${esc(row.winPlan)}</strong></td>
        <td><strong style="color:var(--amber)">${esc(row.msiPlan)}</strong></td>
        <td class="num">${row.durationMinutes.toFixed(1)} min</td>
        <td class="num">${toDispTemp(row.avgIdleCpuC).toFixed(1)} ${tempSym()}</td>
        <td class="num">${toDispTemp(row.avgLoadCpuC).toFixed(1)} ${tempSym()}</td>
        <td class="num">${toDispTemp(row.maxCpuC).toFixed(1)} ${tempSym()}</td>
        <td class="num">${row.maxGpuC > 1 ? `${toDispTemp(row.maxGpuC).toFixed(1)} ${tempSym()}` : '—'}</td>
        <td class="num">${(row.avgClockMhz / 1000).toFixed(2)} GHz</td>
      `;
      pmBody.appendChild(tr);
    });

    renderEventList('diagEventFeed', d.recentSpikesAndEvents || []);
  }

  function renderBenchmarkHistoryTable(benchmarks) {
    const bhBody = $('benchHistoryBody');
    if (!bhBody) return;
    bhBody.innerHTML = '';
    if (!benchmarks || benchmarks.length === 0) {
      bhBody.innerHTML = `<tr><td colspan="12" style="color:var(--text-dim)">No stress test runs recorded yet.</td></tr>`;
      return;
    }
    benchmarks.forEach(b => {
      const vrd = b.verdict || (b.peakCpuTempC >= 95.5 ? 'THROTTLED' : 'PASS');
      const scBadge = vrd === 'PASS' ? 'good' : vrd === 'WARM PASS' ? 'warn' : 'danger';
      const cpuW = (b.peakCpuPowerW && b.peakCpuPowerW > b.avgLoadCpuPowerW + 1)
        ? `${b.avgLoadCpuPowerW.toFixed(0)}/${b.peakCpuPowerW.toFixed(0)}W`
        : `${(b.avgLoadCpuPowerW || 0).toFixed(0)}W`;
      const gpuW = (b.peakGpuPowerW && b.peakGpuPowerW > b.avgGpuPowerW + 1)
        ? `${b.avgGpuPowerW.toFixed(0)}/${b.peakGpuPowerW.toFixed(0)}W`
        : `${(b.avgGpuPowerW || 0).toFixed(0)}W`;
      const durTxt = b.durationSec >= 60 ? `${Math.floor(b.durationSec / 60)}m${b.durationSec % 60 ? (b.durationSec % 60) + 's' : ''}` : `${b.durationSec}s`;
      const fanSub = b.peakFanRpm > 0 ? ` • ${b.peakFanRpm}rpm` : (b.fanProfileUsed && b.fanProfileUsed !== 'Auto' ? ` • ${b.fanProfileUsed}` : '');
      const gflCell = b.computeGflops > 0
        ? (b.computeGflops >= 1000 ? `${(b.computeGflops / 1000).toFixed(1)}TF` : `${b.computeGflops.toFixed(0)}GF`)
        : `${(b.avgLoadCpuClockMhz / 1000).toFixed(2)}GHz`;
      const throtHint = b.throttlePct > 0 ? ` (${b.throttlePct.toFixed(0)}% Throt)` : '';

      const tr = document.createElement('tr');
      tr.className = `stress-hist-row ${b.id === state.selectedBenchmarkId ? 'selected-run' : ''}`;
      tr.title = `Click to load thermal & wattage trace • ${b.notes || ''}`;
      tr.innerHTML = `
        <td>${fmtShortTime(b.ts)}</td>
        <td><strong>${esc(fmtStressMode(b.mode))}</strong></td>
        <td class="num">${durTxt}</td>
        <td><span style="color:var(--amber)">${esc(b.msiPlan || b.winPlan)}</span><small style="color:var(--text-dim)">${esc(fanSub)}</small></td>
        <td class="num"><strong>${toDispTemp(b.peakCpuTempC).toFixed(1)}${tempSym()}</strong></td>
        <td class="num">${cpuW}</td>
        <td class="num"><strong>${b.peakGpuTempC > 1 ? `${toDispTemp(b.peakGpuTempC).toFixed(1)}${tempSym()}` : '—'}</strong></td>
        <td class="num">${gpuW}</td>
        <td class="num">${gflCell}</td>
        <td class="num" style="color:#10b981">-${((b.cooldownDropC || 0) * (state.settings?.tempUnit === 'F' ? 9 / 5 : 1)).toFixed(1)}°</td>
        <td class="num"><span class="status-badge ${scBadge}" title="${esc(vrd + throtHint)}">${esc(vrd)} ${esc(b.score)}</span></td>
        <td class="num"><button class="row-del-btn" data-del-bench="${b.id}" title="Delete this run">✕</button></td>
      `;
      tr.addEventListener('click', e => {
        const delBtn = e.target.closest('[data-del-bench]');
        if (delBtn) {
          e.stopPropagation();
          postJson('/api/benchmarks/delete', { id: b.id }).then(() => refreshDiagnostics());
          return;
        }
        loadBenchmarkReplay(b, true);
      });
      bhBody.appendChild(tr);
    });
  }

  function fmtShortTime(ts) {
    return new Date(ts).toLocaleString('en-US', { month: 'short', day: '2-digit', hour: '2-digit', minute: '2-digit', hour12: false });
  }

  function fmtShortDurMin(mins) {
    if (!isFinite(mins) || mins <= 0) return '0m';
    if (mins < 60) return `${mins.toFixed(0)}m`;
    const hrs = mins / 60;
    if (hrs < 24) return `${hrs.toFixed(1)}h`;
    const days = Math.floor(hrs / 24);
    const remH = Math.round(hrs % 24);
    return `${days}d ${remH}h`;
  }

  function populateAbDropdowns() {
    const d = state.diagnostics;
    if (!d) return;
    const now = Date.now();
    const first = d.firstSampleTs || (now - 1800000);
    const mid = Math.floor((first + now) / 2);

    const options = [
      { label: 'Earliest Half of History', from: first, to: mid },
      { label: 'Recent Half of History', from: mid, to: now },
      { label: 'Last 15 Minutes', from: now - 900000, to: now },
      { label: 'Last 1 Hour', from: now - 3600000, to: now },
      { label: 'Previous 1 Hour', from: now - 7200000, to: now - 3600000 },
      { label: 'Last 24 Hours', from: now - 86400000, to: now },
      { label: 'Previous 24 Hours', from: now - 172800000, to: now - 86400000 }
    ];
    (d.sessions || []).forEach(s => {
      options.unshift({ label: `Session: ${s.name}`, from: s.startTs, to: s.endTs > 0 ? s.endTs : now });
    });

    const selA = $('abSelectA'), selB = $('abSelectB');
    selA.innerHTML = ''; selB.innerHTML = '';
    options.forEach((o, i) => {
      const val = JSON.stringify({ from: o.from, to: o.to, label: o.label });
      selA.add(new Option(o.label, val, i === 0, i === 0));
      selB.add(new Option(o.label, val, i === 1, i === 1));
    });
    runAbComparison();
  }

  async function runAbComparison(customOverride) {
    const seq = ++_abCompareSeq;
    let fA, tA, lA, fB, tB, lB;
    if (customOverride && customOverride.fromA) {
      ({ fromA: fA, toA: tA, labelA: lA, fromB: fB, toB: tB, labelB: lB } = customOverride);
    } else {
      const vA = $('abSelectA').value, vB = $('abSelectB').value;
      if (!vA || !vB) return;
      try {
        const pA = JSON.parse(vA);
        const pB = JSON.parse(vB);
        fA = pA.from; tA = pA.to; lA = pA.label;
        fB = pB.from; tB = pB.to; lB = pB.label;
      } catch {
        [fA, tA, lA] = vA.split('|');
        [fB, tB, lB] = vB.split('|');
      }
    }
    const res = await getJson(`/api/compare?fromA=${fA}&toA=${tA}&labelA=${encodeURIComponent(lA)}&fromB=${fB}&toB=${tB}&labelB=${encodeURIComponent(lB)}`);
    if (!res || seq !== _abCompareSeq) return;

    const a = res.winA, b = res.winB;
    $('abColA').textContent = `${a.label} (${fmtShortDurMin(a.durationMinutes)})`;
    $('abColB').textContent = `${b.label} (${fmtShortDurMin(b.durationMinutes)})`;

    const sym = tempSym();
    const isF = state.settings?.tempUnit === 'F';
    const cpuAvgDeltaC = b.avgCpuC - a.avgCpuC;
    if ($('abVerdictPill')) {
      const dispDelta = cpuAvgDeltaC * (isF ? 9 / 5 : 1);
      if (a.sampleCount === 0 || b.sampleCount === 0) {
        $('abVerdictPill').textContent = 'No Samples in Range';
        $('abVerdictPill').className = 'status-badge warn';
      } else if (cpuAvgDeltaC <= -0.8) {
        $('abVerdictPill').textContent = `B is ${dispDelta.toFixed(1)}${sym} Cooler`;
        $('abVerdictPill').className = 'status-badge good';
      } else if (cpuAvgDeltaC >= 1.5) {
        $('abVerdictPill').textContent = `B is +${dispDelta.toFixed(1)}${sym} Warmer`;
        $('abVerdictPill').className = 'status-badge danger';
      } else {
        $('abVerdictPill').textContent = 'Thermal Parity';
        $('abVerdictPill').className = 'status-badge info';
      }
    }

    const hasGpuCompare = a.avgGpuC > 1 || b.avgGpuC > 1;
    const rows = [
      { name: 'Average CPU Temperature', va: toDispTemp(a.avgCpuC), vb: toDispTemp(b.avgCpuC), u: sym, dec: 1, lowerBetter: true },
      { name: '95th Percentile (P95) CPU Temp', va: toDispTemp(a.p95CpuC), vb: toDispTemp(b.p95CpuC), u: sym, dec: 1, lowerBetter: true },
      { name: 'Peak CPU Temperature', va: toDispTemp(a.maxCpuC), vb: toDispTemp(b.maxCpuC), u: sym, dec: 1, lowerBetter: true },
      hasGpuCompare
        ? { name: 'Average GPU Temperature', va: a.avgGpuC > 1 ? toDispTemp(a.avgGpuC) : null, vb: b.avgGpuC > 1 ? toDispTemp(b.avgGpuC) : null, u: sym, dec: 1, lowerBetter: true }
        : { name: 'Average GPU Temperature', va: null, vb: null, u: sym, dec: 1, lowerBetter: true },
      { name: 'Sustained CPU Clock Speed', va: a.avgClockGhz, vb: b.avgClockGhz, u: 'GHz', dec: 2, lowerBetter: false },
      { name: 'Thermal Resistance', va: a.avgCpuCPerWatt > 0 ? a.avgCpuCPerWatt : null, vb: b.avgCpuCPerWatt > 0 ? b.avgCpuCPerWatt : null, u: '°C/W', dec: 2, lowerBetter: true },
      { name: 'Average Fan Speed', va: a.avgFanRpm || 0, vb: b.avgFanRpm || 0, u: 'RPM', dec: 0, lowerBetter: true },
      { name: `Time ≥ ${toDispTemp(85).toFixed(0)}${sym} Hot`, va: a.Over85Pct ?? a.over85Pct ?? 0, vb: b.Over85Pct ?? b.over85Pct ?? 0, u: '%', dec: 1, lowerBetter: true },
      { name: 'Average Combined Power', va: a.avgCpuPowerW + a.avgGpuPowerW, vb: b.avgCpuPowerW + b.avgGpuPowerW, u: 'W', dec: 1, lowerBetter: null }
    ];

    const tbody = $('abCompareBody');
    tbody.innerHTML = '';
    if (a.sampleCount === 0 || b.sampleCount === 0) {
      const emptyTr = document.createElement('tr');
      emptyTr.innerHTML = `<td colspan="4" style="text-align:center;color:var(--text-muted);padding:14px">No samples available in one or both selected windows.</td>`;
      tbody.appendChild(emptyTr);
    } else {
      rows.forEach(r => {
        const tr = document.createElement('tr');
        if (r.va == null || r.vb == null) {
          const vaTxt = r.va != null ? `${r.va.toFixed(r.dec)} ${r.u}` : '—';
          const vbTxt = r.vb != null ? `${r.vb.toFixed(r.dec)} ${r.u}` : '—';
          tr.innerHTML = `<td><strong>${r.name}</strong></td><td class="num">${vaTxt}</td><td class="num">${vbTxt}</td><td class="num"><strong style="color:var(--text-muted)">—</strong></td>`;
          tbody.appendChild(tr);
          return;
        }
        const diff = r.vb - r.va;
        const diffThresh = r.u === '°C/W' ? 0.08 : r.u === 'RPM' ? 120 : r.u === '%' ? 1.0 : (isF ? 0.9 : 0.5);
        const warmThresh = r.u === '°C/W' ? 0.15 : r.u === 'RPM' ? 250 : r.u === '%' ? 2.5 : (isF ? 2.7 : 1.5);
        let col = 'var(--text-main)';
        if (r.lowerBetter === true) col = diff <= -diffThresh ? '#10b981' : diff >= warmThresh ? '#f43f5e' : 'var(--text-main)';
        else if (r.lowerBetter === false) col = diff >= 0.05 ? '#10b981' : diff <= -0.1 ? '#f43f5e' : 'var(--text-main)';
        tr.innerHTML = `<td><strong>${r.name}</strong></td><td class="num">${r.va.toFixed(r.dec)} ${r.u}</td><td class="num">${r.vb.toFixed(r.dec)} ${r.u}</td><td class="num"><strong style="color:${col}">${diff > 0 ? '+' : ''}${diff.toFixed(r.dec)} ${r.u}</strong></td>`;
        tbody.appendChild(tr);
      });
    }

    if ($('abPlansFoot')) {
      $('abPlansFoot').textContent = `A: ${a.dominantPlans || '—'}  •  B: ${b.dominantPlans || '—'}`;
    }
  }

  // ---------- All Sensors & Settings Studio ----------
  function renderAllSensors() {
    const q = ($('sensorFilterInput').value || '').trim().toLowerCase();
    const catF = (state.sensorCatFilter || '').toLowerCase();
    const tbody = $('allSensorsBody');
    tbody.innerHTML = '';

    let lastCat = '';
    let shown = 0;
    state.sensors.forEach(s => {
      const catLow = (s.category || '').toLowerCase();
      if (catF) {
        if (catF === 'memory' && !catLow.includes('memory') && !catLow.includes('storage') && !catLow.includes('disk')) return;
        else if (catF === 'power' && (catLow.includes('fan') || catLow.includes('cool') || (!catLow.includes('power') && !catLow.includes('battery') && !catLow.includes('net')))) return;
        else if (catF === 'fan' && !catLow.includes('fan') && !catLow.includes('cool') && !catLow.includes('acoustic')) return;
        else if (catF === 'cpu' && !catLow.includes('cpu')) return;
        else if (catF === 'gpu' && !catLow.includes('gpu') && !catLow.includes('graphics')) return;
      }
      if (q && !s.name.toLowerCase().includes(q) && !catLow.includes(q) && !s.displayText.toLowerCase().includes(q)) return;
      shown++;
      if (s.category !== lastCat) {
        lastCat = s.category;
        const catTr = document.createElement('tr');
        catTr.className = 'cat-row';
        catTr.innerHTML = `<td colspan="7">${esc(lastCat)}</td>`;
        tbody.appendChild(catTr);
      }
      const hasRange = s.unit !== '';
      const dec = s.decimals ?? 1;
      const fmtCell = val => {
        if (!hasRange) return '—';
        if (s.unit === 'KB/s') return fmtRateKbps(val);
        if (s.unit === '°C') return `${toDispTemp(val).toFixed(dec)} ${tempSym()}`;
        return `${Number(val).toFixed(dec)} ${esc(s.unit)}`;
      };
      const curDisp = (s.unit === '°C' && state.settings?.tempUnit === 'F' && Number.isFinite(Number(s.current)))
        ? `${toDispTemp(Number(s.current)).toFixed(dec)} ${tempSym()}`
        : s.displayText;
      const badgeCls = s.status === 'hot' ? 'danger' : s.status === 'warm' ? 'warn' : s.status === 'info' ? 'info' : 'good';
      const tr = document.createElement('tr');
      tr.innerHTML = `
        <td>${esc(s.name)}</td>
        <td class="num"><strong>${esc(curDisp)}</strong></td>
        <td class="num">${fmtCell(s.min)}</td>
        <td class="num">${fmtCell(s.avg)}</td>
        <td class="num">${fmtCell(s.max)}</td>
        <td style="color:var(--text-muted)">${esc(s.source)}</td>
        <td><span class="status-badge ${badgeCls}">${esc(String(s.status || '').toUpperCase())}</span></td>
      `;
      tbody.appendChild(tr);
    });
    if ($('sensorCountSub')) {
      $('sensorCountSub').textContent = `Showing ${shown} of ${state.sensors.length} live hardware telemetry channels`;
    }
  }

  function populateSettingsForm() {
    const s = state.settings;
    if (!s) return;

    applyTheme(s.theme || 'obsidian');
    syncTempUnitLabels();

    document.querySelectorAll('#tempUnitGroup .chip').forEach(c => c.classList.toggle('active', c.dataset.tunit === (s.tempUnit || 'C')));
    document.querySelectorAll('#netUnitGroup .chip').forEach(c => c.classList.toggle('active', c.dataset.nunit === (s.netUnit || 'auto')));
    document.querySelectorAll('#trayModeGroup .chip').forEach(c => c.classList.toggle('active', c.dataset.tray === (s.trayBadgeMode || 'cpu')));

    const opPct = Math.round((s.miniHudOpacity || 0.92) * 100);
    $('inpHudOpacity').value = opPct;
    $('hudOpacityVal').textContent = `${opPct}%`;

    const stdInt = [500, 1000, 2000, 5000, 10000];
    const isCustomInt = !stdInt.includes(s.samplingIntervalMs);
    document.querySelectorAll('#intervalPresets .chip').forEach(c => {
      const v = parseInt(c.dataset.int, 10);
      c.classList.toggle('active', isCustomInt ? v === -1 : v === s.samplingIntervalMs);
    });
    $('customIntRow').classList.toggle('hidden', !isCustomInt);
    if (isCustomInt) $('customIntMsInput').value = s.samplingIntervalMs;

    const stdRet = [0, 30, 90, 365];
    const isCustomRet = !stdRet.includes(s.retentionDays);
    document.querySelectorAll('#retentionPresets .chip').forEach(c => {
      const v = parseInt(c.dataset.ret, 10);
      c.classList.toggle('active', isCustomRet ? v === -1 : v === s.retentionDays);
    });
    $('customRetRow').classList.toggle('hidden', !isCustomRet);
    if (isCustomRet) $('customRetDaysInput').value = s.retentionDays;

    $('chkEnableAlerts').checked = s.enableAlerts;
    $('inpCpuAlert').value = s.cpuAlertTempC;
    $('inpGpuAlert').value = s.gpuAlertTempC;
    $('chkAutoCoolDown').checked = !!s.autoCoolDownPlanOnCriticalTemp;
    $('inpAutoCoolTrigger').value = s.autoCoolDownTriggerC || 97;
    $('chkAutoBatBalanced').checked = !!s.autoBalancedOnBattery;
    $('chkMinToTray').checked = s.minimizeToTrayOnClose;
    $('chkStartWithWin').checked = s.startWithWindows;
    if ($('chkCheckUpdatesOnStartup')) $('chkCheckUpdatesOnStartup').checked = !!s.checkForUpdatesOnStartup;

    getJson('/api/version').then(v => {
      if (v && $('updateStatusLabel') && $('updateStatusLabel').textContent.includes('Offline')) {
        $('updateStatusLabel').textContent = `v${v.version || '1.0.0'} - Offline by default`;
      }
    });

    const hwDiv = $('sysHardwareSummary');
    if (hwDiv && state.identity) {
      const id = state.identity;
      const dgpuRow = id.hasDiscreteGpu
        ? `<div class="kv-line"><span>Discrete GPU</span><strong>${esc(shortGpuName(id.gpuName))}${id.gpuVramTotalMb > 0 ? ` (${(id.gpuVramTotalMb / 1024).toFixed(0)} GB VRAM` : ''}${id.gpuMaxPowerW > 0 ? ` • ${id.gpuMaxPowerW.toFixed(0)}W TGP)` : (id.gpuVramTotalMb > 0 ? ')' : '')}</strong></div>`
        : (!id.hasIntegratedGpu ? `<div class="kv-line"><span>Graphics</span><strong>Basic Display Adapter</strong></div>` : '');
      const igpuRow = id.hasIntegratedGpu && id.integratedGpuName
        ? `<div class="kv-line"><span>Integrated GPU</span><strong>${esc(id.integratedGpuName)} (Up to ${id.integratedGpuMaxSharedGb.toFixed(0)} GB Shared)</strong></div>`
        : '';
      const coolSummary = id.hasHardwareFanRpm
        ? `${id.detectedFanCount || id.fanCount} Fan(s) • Max ${id.fanMaxRatedRpm} RPM`
        : (id.coolingCapabilitySummary || 'BIOS Managed');
      const batRow = id.hasBattery && id.batteryDesignWh > 0
        ? `<div class="kv-line"><span>Battery Health</span><strong>${id.batteryFullChargeWh.toFixed(1)} / ${id.batteryDesignWh.toFixed(1)} Wh (${id.batteryHealthPct.toFixed(0)}%)</strong></div>`
        : '';
      hwDiv.innerHTML = `
        <div class="kv-line"><span>System &amp; Board</span><strong>${esc(id.laptopModel)} (${esc(id.boardModel || id.machineName)})</strong></div>
        <div class="kv-line"><span>BIOS / EC</span><strong>${esc(id.biosVersion || 'N/A')} / ${esc(id.ecVersion || 'N/A')}</strong></div>
        <div class="kv-line"><span>Processor</span><strong>${esc(shortCpuName(id.cpuName))} (${id.physicalCores || 8}C/${id.logicalCores}T • Max ${(id.cpuMaxBoostMhz / 1000).toFixed(2)} GHz • ${id.cpuTdpWatts.toFixed(0)}W/${id.cpuPl2Watts.toFixed(0)}W)</strong></div>
        ${dgpuRow}
        ${igpuRow}
        <div class="kv-line"><span>Cooling &amp; Memory</span><strong>${esc(coolSummary)} • ${esc(id.ramSpecSummary || `${id.totalRamGb.toFixed(0)} GB RAM`)}</strong></div>
        ${batRow}
      `;
    }

    renderDisplayHzButtons('setHzGroup');
    if (state.displayInfo && state.displayInfo.width > 0 && $('setDisplayModeLbl')) {
      $('setDisplayModeLbl').textContent = `${state.displayInfo.width}×${state.displayInfo.height} @ ${state.displayInfo.currentHz} Hz`;
    }

    const drBox = $('settingsDrivesList');
    if (drBox && state.drives) {
      drBox.innerHTML = state.drives.map(d => `
        <div class="drive-row-card">
          <div class="sys-bar-label">
            <span><strong>${esc(d.name)}</strong> ${esc(d.label)}</span>
            <strong>${d.usedGb.toFixed(1)} / ${d.totalGb.toFixed(1)} GB (${d.freeGb.toFixed(1)} GB Free)</strong>
          </div>
          <div class="therm-bar-track"><div class="therm-bar-fill sys-fill" style="width:${Math.min(100, d.usedPct)}%"></div></div>
        </div>
      `).join('');
    }
  }

  async function saveSettingsFromForm() {
    if (!state._loadedInitialSettings) return;
    const activeTheme = document.querySelector('#themeSwatches .theme-card.active')?.dataset.themePick || 'obsidian';
    const tempUnit = document.querySelector('#tempUnitGroup .chip.active')?.dataset.tunit || 'C';
    const netUnit = document.querySelector('#netUnitGroup .chip.active')?.dataset.nunit || 'auto';
    const trayMode = document.querySelector('#trayModeGroup .chip.active')?.dataset.tray || 'cpu';

    const activeInt = document.querySelector('#intervalPresets .chip.active');
    let intMs = activeInt ? safeFiniteNum(activeInt.dataset.int, 2000) : 2000;
    if (intMs === -1) intMs = Math.max(500, Math.round(safeFiniteNum($('customIntMsInput').value, 2000)));

    const activeRet = document.querySelector('#retentionPresets .chip.active');
    let retDays = activeRet ? safeFiniteNum(activeRet.dataset.ret, 0) : 0;
    if (retDays === -1) retDays = Math.max(1, Math.round(safeFiniteNum($('customRetDaysInput').value, 180)));

    const enableAl = $('chkEnableAlerts').checked;
    const payload = {
      ...state.settings,
      samplingIntervalMs: intMs,
      retentionDays: retDays,
      theme: activeTheme,
      tempUnit,
      netUnit,
      trayBadgeMode: trayMode,
      dynamicTrayTempIcon: trayMode !== 'logo',
      miniHudOpacity: safeFiniteNum($('inpHudOpacity').value, 90) / 100.0,
      enableAlerts: enableAl,
      enableDndOverlayAlert: state.settings.enableDndOverlayAlert,
      cpuAlertTempC: safeFiniteNum($('inpCpuAlert').value, state.settings.cpuAlertTempC ?? 92),
      gpuAlertTempC: safeFiniteNum($('inpGpuAlert').value, state.settings.gpuAlertTempC ?? 85),
      autoCoolDownPlanOnCriticalTemp: $('chkAutoCoolDown').checked,
      autoCoolDownTriggerC: safeFiniteNum($('inpAutoCoolTrigger').value, state.settings.autoCoolDownTriggerC ?? 97),
      autoBalancedOnBattery: $('chkAutoBatBalanced').checked,
      minimizeToTrayOnClose: $('chkMinToTray').checked,
      startWithWindows: $('chkStartWithWin').checked,
      checkForUpdatesOnStartup: !!($('chkCheckUpdatesOnStartup')?.checked)
    };

    _settingsSaveInFlight++;
    try {
      const saved = await postJson('/api/settings', payload);
      if (saved) {
        state.settings = saved;
        applyTheme(saved.theme);
        syncTempUnitLabels();
        flashMsg('settingsSaveMsg', '✓ Settings applied & saved');
        renderSidebarAndHeader(state.diagnostics?.databaseSizeMb || 0);
        if (state.current) renderOverviewCards();
      } else {
        flashMsg('settingsSaveMsg', '✕ Failed to save settings');
      }
    } finally {
      _settingsSaveInFlight--;
    }
  }

  // ---------- Overlay & Popups Customization Studio (Live Real-Time Sync!) ----------
  let _overlaySaveTimer = null;

  function scheduleOverlayLiveSave() {
    renderOverlayInPagePreview();
    syncOverlayTopButtons();
    if (!state._loadedInitialSettings) return;
    if (_overlaySaveTimer) clearTimeout(_overlaySaveTimer);
    _overlaySaveTimer = setTimeout(async () => {
      _overlaySaveTimer = null;
      if (!state.settings) return;
      _settingsSaveInFlight++;
      try {
        const saved = await postJson('/api/settings', state.settings);
        if (saved) {
          state.settings = saved;
          $('inpHudOpacity').value = Math.round((saved.miniHudOpacity || 0.90) * 100);
          $('hudOpacityVal').textContent = `${Math.round((saved.miniHudOpacity || 0.90) * 100)}%`;
          flashMsg('overlayLiveSaveToast', '✓ Synced to Live Overlay');
        }
      } finally {
        _settingsSaveInFlight--;
      }
    }, 300);
  }

  function syncOverlayTopButtons() {
    const toggleBtn = $('btnStudioToggleHud');
    if (toggleBtn) {
      toggleBtn.textContent = state.miniHudOpen ? '✕ Hide Live Overlay' : '⧉ Show Live Overlay';
    }
    const ghostBtn = $('btnStudioUnlockGhost');
    if (ghostBtn) {
      ghostBtn.classList.toggle('hidden', !state.settings?.hudClickThrough);
    }
    if ($('chkHudClickThrough')) {
      $('chkHudClickThrough').checked = !!state.settings?.hudClickThrough;
    }
  }

  function bindOverlayStudioEvents() {
    if (!$('hudLayoutCards')) return;

    $('btnStudioToggleHud').addEventListener('click', async () => {
      const r = await postJson('/api/minihud/toggle', {});
      if (r && typeof r.miniHudOpen === 'boolean') state.miniHudOpen = r.miniHudOpen;
      await pollLive();
      syncOverlayTopButtons();
    });

    $('btnStudioUnlockGhost').addEventListener('click', () => {
      if (!state.settings) return;
      state.settings.hudClickThrough = false;
      $('chkHudClickThrough').checked = false;
      scheduleOverlayLiveSave();
    });

    $('btnStudioResetPos').addEventListener('click', () => {
      if (!state.settings) return;
      state.settings.hudPosition = 'top_right';
      state.settings.hudCustomX = -1;
      state.settings.hudCustomY = -1;
      populateOverlayStudio();
      scheduleOverlayLiveSave();
    });

    $('btnStudioPreviewAlert').addEventListener('click', () => {
      postJson('/api/alerts/test', {});
    });

    document.querySelectorAll('#hudLayoutCards .hud-opt-card').forEach(btn => {
      btn.addEventListener('click', () => {
        if (!state.settings) return;
        state.settings.hudLayout = btn.dataset.hlayout;
        document.querySelectorAll('#hudLayoutCards .hud-opt-card').forEach(x => x.classList.toggle('active', x === btn));
        scheduleOverlayLiveSave();
      });
    });

    document.querySelectorAll('#hudSizePresets .chip').forEach(chip => {
      chip.addEventListener('click', () => {
        if (!state.settings) return;
        const sc = parseFloat(chip.dataset.hscale || '1.0');
        state.settings.hudScale = sc;
        $('rngHudScale').value = Math.round(sc * 100);
        $('lblHudScaleVal').textContent = `${Math.round(sc * 100)}%`;
        document.querySelectorAll('#hudSizePresets .chip').forEach(x => x.classList.toggle('active', x === chip));
        scheduleOverlayLiveSave();
      });
    });

    $('rngHudScale').addEventListener('input', e => {
      if (!state.settings) return;
      const pct = parseInt(e.target.value, 10);
      state.settings.hudScale = pct / 100.0;
      $('lblHudScaleVal').textContent = `${pct}%`;
      document.querySelectorAll('#hudSizePresets .chip').forEach(x => {
        x.classList.toggle('active', Math.abs(parseFloat(x.dataset.hscale) * 100 - pct) <= 2);
      });
      scheduleOverlayLiveSave();
    });

    document.querySelectorAll('#hudPosGroup .chip').forEach(chip => {
      chip.addEventListener('click', () => {
        if (!state.settings) return;
        state.settings.hudPosition = chip.dataset.hpos;
        document.querySelectorAll('#hudPosGroup .chip').forEach(x => x.classList.toggle('active', x === chip));
        scheduleOverlayLiveSave();
      });
    });

    document.querySelectorAll('#hudStyleCards .theme-card').forEach(card => {
      card.addEventListener('click', () => {
        if (!state.settings) return;
        state.settings.hudStyle = card.dataset.hstyle;
        document.querySelectorAll('#hudStyleCards .theme-card').forEach(x => x.classList.toggle('active', x === card));
        scheduleOverlayLiveSave();
      });
    });

    $('rngHudOpacityStudio').addEventListener('input', e => {
      if (!state.settings) return;
      const pct = parseInt(e.target.value, 10);
      state.settings.miniHudOpacity = pct / 100.0;
      $('lblHudOpacityStudio').textContent = `${pct}%`;
      scheduleOverlayLiveSave();
    });

    $('rngHudRadiusStudio').addEventListener('input', e => {
      if (!state.settings) return;
      const px = parseInt(e.target.value, 10);
      state.settings.hudCornerRadius = px;
      $('lblHudRadiusStudio').textContent = `${px} px`;
      scheduleOverlayLiveSave();
    });

    document.querySelectorAll('#hudSensorToggles input[data-hfield]').forEach(cb => {
      cb.addEventListener('change', () => {
        if (!state.settings) return;
        state.settings[cb.dataset.hfield] = cb.checked;
        scheduleOverlayLiveSave();
      });
    });

    const bindSw = (id, prop) => {
      const el = $(id);
      if (!el) return;
      el.addEventListener('change', () => {
        if (!state.settings) return;
        state.settings[prop] = el.checked;
        scheduleOverlayLiveSave();
      });
    };
    bindSw('chkHudSparkline', 'hudShowSparkline');
    bindSw('chkHudBars', 'hudShowProgressBars');
    bindSw('chkHudQuickBtns', 'hudShowQuickControls');
    bindSw('chkHudClickThrough', 'hudClickThrough');
    bindSw('chkHudAutoShow', 'hudAutoShowOnLoad');
    bindSw('chkAlertSound', 'alertSoundEnabled');

    $('selAlertPosition').addEventListener('change', e => {
      if (!state.settings) return;
      state.settings.alertPosition = e.target.value;
      scheduleOverlayLiveSave();
    });
    $('selAlertDismiss').addEventListener('change', e => {
      if (!state.settings) return;
      state.settings.alertAutoDismissSec = parseInt(e.target.value, 10) || 0;
      scheduleOverlayLiveSave();
    });
    $('rngAlertScale').addEventListener('input', e => {
      if (!state.settings) return;
      const pct = parseInt(e.target.value, 10);
      state.settings.alertScale = pct / 100.0;
      $('lblAlertScaleVal').textContent = `${pct}%`;
      scheduleOverlayLiveSave();
    });
  }

  function populateOverlayStudio() {
    const s = state.settings;
    if (!s || !$('hudLayoutCards')) return;

    document.querySelectorAll('#hudLayoutCards .hud-opt-card').forEach(b => b.classList.toggle('active', b.dataset.hlayout === (s.hudLayout || 'gauges')));
    const scPct = Math.round((s.hudScale || 1.0) * 100);
    $('rngHudScale').value = scPct;
    $('lblHudScaleVal').textContent = `${scPct}%`;
    document.querySelectorAll('#hudSizePresets .chip').forEach(x => x.classList.toggle('active', Math.abs(parseFloat(x.dataset.hscale) * 100 - scPct) <= 2));

    document.querySelectorAll('#hudPosGroup .chip').forEach(x => x.classList.toggle('active', x.dataset.hpos === (s.hudPosition || 'top_right')));
    document.querySelectorAll('#hudStyleCards .theme-card').forEach(x => x.classList.toggle('active', x.dataset.hstyle === (s.hudStyle || 'cyber_glass')));

    const opPct = Math.round((s.miniHudOpacity ?? 0.90) * 100);
    $('rngHudOpacityStudio').value = opPct;
    $('lblHudOpacityStudio').textContent = `${opPct}%`;

    const rad = s.hudCornerRadius ?? 14;
    $('rngHudRadiusStudio').value = rad;
    $('lblHudRadiusStudio').textContent = `${rad} px`;

    document.querySelectorAll('#hudSensorToggles input[data-hfield]').forEach(cb => {
      const k = cb.dataset.hfield;
      cb.checked = s[k] !== false;
    });

    $('chkHudSparkline').checked = s.hudShowSparkline !== false;
    $('chkHudBars').checked = s.hudShowProgressBars !== false;
    $('chkHudQuickBtns').checked = s.hudShowQuickControls !== false;
    $('chkHudClickThrough').checked = !!s.hudClickThrough;
    $('chkHudAutoShow').checked = !!s.hudAutoShowOnLoad;

    $('selAlertPosition').value = s.alertPosition || 'bottom_right';
    $('selAlertDismiss').value = String(s.alertAutoDismissSec || 0);
    const alPct = Math.round((s.alertScale || 1.0) * 100);
    $('rngAlertScale').value = alPct;
    $('lblAlertScaleVal').textContent = `${alPct}%`;
    $('chkAlertSound').checked = s.alertSoundEnabled !== false;

    syncOverlayTopButtons();
  }

  function renderOverlayInPagePreview() {
    const el = $('overlayMockupCard');
    const s = state.settings;
    if (!el || !s) return;

    const c = state.current || {
      cpuTempC: 67.4, cpuLoadPct: 44, cpuClockMhz: 3850, cpuPowerW: 32.5,
      gpuTempC: 52.0, gpuLoadPct: 48, gpuClockMhz: 1485, gpuPowerW: 24.0, gpuVramUsedMb: 1420,
      cpuFanRpm: 2450, gpuFanRpm: 2380, fanNoiseDba: 34.2,
      ramUsedGb: 11.4, ramTotalGb: 16.0, ramLoadPct: 71,
      diskReadMbps: 14, diskWriteMbps: 6, ssdTempC: 41,
      netRecvKbps: 10800, netSentKbps: 1200, acOnline: true, batteryPct: 100
    };

    const op = Math.max(0.25, Math.min(1.0, s.miniHudOpacity ?? 0.90));
    const st = s.hudStyle || 'cyber_glass';
    let bg = `rgba(11, 17, 31, ${op})`, border = '1px solid rgba(56, 189, 248, 0.55)', c1 = '#38bdf8', c2 = '#10b981';
    if (st === 'neon_pulse') { bg = `linear-gradient(135deg, rgba(10,14,28,${op}), rgba(20,12,36,${op}))`; border = '1.5px solid #a855f7'; c2 = '#c084fc'; }
    else if (st === 'oled_stealth') { bg = `rgba(0, 0, 0, ${op})`; border = '1px solid rgba(148,163,184,0.4)'; c1 = '#a855f7'; c2 = '#22d3ee'; }
    else if (st === 'esports_minimal') { bg = `rgba(6, 10, 18, ${op * 0.35})`; border = '1px solid rgba(255,255,255,0.16)'; }
    else if (st === 'crimson_tactical') { bg = `rgba(22, 10, 15, ${op})`; border = '1.4px solid rgba(244,63,94,0.75)'; c1 = '#fb7185'; c2 = '#fbbf24'; }
    else if (st === 'match_app') {
      const cs = getComputedStyle(document.documentElement);
      const acc = cs.getPropertyValue('--accent').trim() || '#38bdf8';
      const acc2 = cs.getPropertyValue('--accent-2').trim() || '#10b981';
      bg = cs.getPropertyValue('--bg-card').trim() || bg;
      border = `1.2px solid ${acc}`;
      c1 = acc;
      c2 = acc2;
    }

    const rad = s.hudCornerRadius ?? 14;
    const previewScale = Math.min(1.12, Math.max(0.75, (s.hudScale || 1.0) * 0.88));
    el.style.background = bg;
    el.style.border = border;
    el.style.borderRadius = `${rad}px`;
    el.style.padding = s.hudLayout === 'blade' ? '6px 12px' : '9px 12px';
    el.style.transform = `scale(${previewScale.toFixed(2)})`;
    el.style.color = '#f8fafc';
    el.style.fontSize = '11px';

    const dGpuL = (c.discreteGpuLoadPct > 0 || c.integratedGpuLoadPct > 0) ? c.discreteGpuLoadPct : (c.gpuLoadPct ?? 0);
    const cpuT = s.hudShowCpuTemp !== false ? `${toDispTemp(c.cpuTempC).toFixed(0)}${tempSym()}` : '';
    const cpuL = s.hudShowCpuLoad !== false ? `${c.cpuLoadPct.toFixed(0)}%` : '';
    const gpuT = s.hudShowGpuTemp !== false ? `${toDispTemp(c.gpuTempC).toFixed(0)}${tempSym()}` : '';
    const gpuL = s.hudShowGpuLoad !== false ? `${dGpuL.toFixed(0)}%` : '';

    if (s.hudLayout === 'blade') {
      const segs = [];
      if (cpuT || cpuL) segs.push(`<b style="color:${c1}">CPU ${cpuT} ${cpuL}</b>`);
      if (gpuT || gpuL) segs.push(`<b style="color:${c2}">GPU ${gpuT} ${gpuL}</b>`);
      if (s.hudShowFans !== false) segs.push(`<span>FAN ${c.cpuFanRpm} RPM</span>`);
      if (s.hudShowNetwork !== false) segs.push(`<span style="color:${c1}">↓${fmtRateKbps(c.netRecvKbps)}</span>`);
      el.innerHTML = `<div style="display:flex;gap:10px;align-items:center;white-space:nowrap">${segs.join(' • ')}</div>`;
      return;
    }

    const activePlanLbl = String(c.msiPowerPlan || c.windowsPowerPlan || 'Balanced').toUpperCase();
    const hdr = s.hudShowHeader !== false
      ? `<div style="display:flex;justify-content:space-between;font-size:9px;font-weight:800;color:${c1};margin-bottom:5px;letter-spacing:0.6px"><span>CROSSSPACE${s.hudShowProfileBadge !== false ? ` • ${esc(activePlanLbl)}` : ''}</span><span style="color:#94a3b8">⊞ ⤢ ⚙ ✕</span></div>`
      : '';
    const cpuBar = s.hudShowProgressBars !== false
      ? `<div style="height:3px;background:rgba(148,163,184,0.25);border-radius:2px;margin-top:3px"><div style="width:${Math.min(100, c.cpuTempC)}%;height:100%;background:${c1};border-radius:2px"></div></div>`
      : '';
    const gpuBar = s.hudShowProgressBars !== false
      ? `<div style="height:3px;background:rgba(148,163,184,0.25);border-radius:2px;margin-top:3px"><div style="width:${Math.min(100, (c.gpuTempC / 95) * 100)}%;height:100%;background:${c2};border-radius:2px"></div></div>`
      : '';
    const pills = [];
    if (s.hudShowFans !== false) pills.push(`FANS ${c.cpuFanRpm}/${c.gpuFanRpm}`);
    if (s.hudShowRam !== false) pills.push(`RAM ${c.ramLoadPct.toFixed(0)}%`);
    if (s.hudShowNetwork !== false) pills.push(`↓${fmtRateKbps(c.netRecvKbps)}`);
    const pillHtml = pills.length ? `<div style="display:flex;gap:5px;flex-wrap:wrap;margin-top:5px;font-size:9.5px;color:#cbd5e1">${pills.map(p => `<span style="background:rgba(0,0,0,0.35);padding:2px 6px;border-radius:4px">${p}</span>`).join('')}</div>` : '';
    const qBtns = (s.hudShowQuickControls !== false || s.hudLayout === 'expanded')
      ? `<div style="display:grid;grid-template-columns:repeat(5,1fr);gap:3px;margin-top:6px;font-size:9px;text-align:center"><span style="background:rgba(255,255,255,0.07);padding:2px;border-radius:3px">Quiet</span><span style="background:rgba(56,189,248,0.28);padding:2px;border-radius:3px">Auto</span><span style="background:rgba(255,255,255,0.07);padding:2px;border-radius:3px">Perf</span><span style="background:rgba(255,255,255,0.07);padding:2px;border-radius:3px">Boost</span><span style="background:rgba(16,185,129,0.2);padding:2px;border-radius:3px">⚡RAM</span></div>`
      : '';

    el.innerHTML = `
      <div style="min-width:230px">
        ${hdr}
        <div style="display:grid;grid-template-columns:1fr 1fr;gap:8px">
          <div style="background:rgba(0,0,0,0.32);padding:5px 7px;border-radius:6px;border-left:2.5px solid ${c1}">
            <div style="font-size:9px;color:#94a3b8">CPU</div>
            <strong style="font-size:13px">${cpuT || cpuL || '--'}</strong> <span style="font-size:10px;color:${c1}">${cpuT && cpuL ? cpuL : ''}</span>
            ${cpuBar}
          </div>
          <div style="background:rgba(0,0,0,0.32);padding:5px 7px;border-radius:6px;border-left:2.5px solid ${c2}">
            <div style="font-size:9px;color:#94a3b8">GPU</div>
            <strong style="font-size:13px">${gpuT || gpuL || '--'}</strong> <span style="font-size:10px;color:${c2}">${gpuT && gpuL ? gpuL : ''}</span>
            ${gpuBar}
          </div>
        </div>
        ${pillHtml}
        ${qBtns}
      </div>`;
  }

  function renderEventList(containerId, events) {
    const el = $(containerId);
    if (!el) return;
    el.innerHTML = '';
    if (!events || events.length === 0) {
      el.innerHTML = `<div class="ev-item"><div class="ev-detail">No thermal spikes or profile transitions logged yet.</div></div>`;
      return;
    }
    events.forEach(ev => {
      const div = document.createElement('div');
      div.className = `ev-item ${ev.severity || 'info'}`;
      div.innerHTML = `<div class="ev-top"><span>${esc(ev.title)}</span><span class="ev-time">${fmtDateTime(ev.ts)}</span></div><div class="ev-detail">${esc(ev.detail)}</div>`;
      el.appendChild(div);
    });
  }

  // ---------- History & Clean Physical-Scale Charting ----------
  async function fetchHistoryAndRender() {
    const seq = ++_histSeq;
    let fromTs = 0, toTs = Date.now();
    if (state.selectedPresetMs > 0) fromTs = toTs - state.selectedPresetMs;
    else if (state.selectedPresetMs === 0) fromTs = 0;
    else { fromTs = state.customFromTs; toTs = state.customToTs; }

    const res = await getJson(`/api/history?from=${fromTs}&to=${toTs}&maxPoints=900`);
    if (!res || seq !== _histSeq) return;

    state.historyPoints = res.points || [];
    state.historyEvents = res.events || [];
    state.historyResolution = res.resolution || 'raw';

    const resLabel = state.historyResolution === 'raw' ? 'High-Resolution Samples'
      : state.historyResolution === '1m_rollup' ? '1-Minute Peak-Preserving Rollup'
      : '1-Hour Historical Rollup';
    $('graphResolutionInfo').textContent = `${resLabel} • Drag across chart to zoom`;

    updateWindowSummaryStrip(state.historyPoints);
    renderGraphViewCharts();
  }

  function updateWindowSummaryStrip(pts) {
    if (!pts || pts.length === 0) {
      if ($('gsCpuAvgMax')) $('gsCpuAvgMax').textContent = '--';
      if ($('gsCpuP95')) $('gsCpuP95').textContent = '--';
      if ($('gsGpuAvgMax')) $('gsGpuAvgMax').textContent = '--';
      if ($('gsAvgClock')) $('gsAvgClock').textContent = '--';
      if ($('gsOver85')) $('gsOver85').textContent = '0.0%';
      if ($('gsSampleCount')) $('gsSampleCount').textContent = '0';
      return;
    }
    let cSum = 0, cMax = -Infinity, gSum = 0, gCount = 0, gMax = -Infinity, clkSum = 0, over85 = 0;
    const cpuTemps = [];
    for (const p of pts) {
      cSum += p.cpuTempC; if (p.cpuTempC > cMax) cMax = p.cpuTempC; cpuTemps.push(p.cpuTempC);
      if (p.gpuTempC > 1) {
        gSum += p.gpuTempC; gCount++; if (p.gpuTempC > gMax) gMax = p.gpuTempC;
      }
      clkSum += p.cpuClockMhz;
      if (p.cpuTempC >= 85) over85++;
    }
    cpuTemps.sort((a, b) => a - b);
    const p95 = cpuTemps[Math.min(cpuTemps.length - 1, Math.floor(cpuTemps.length * 0.95))];

    $('gsCpuAvgMax').textContent = `${toDispTemp(cSum / pts.length).toFixed(1)} / ${toDispTemp(cMax).toFixed(1)} ${tempSym()}`;
    $('gsCpuP95').textContent = `${toDispTemp(p95).toFixed(1)} ${tempSym()}`;
    $('gsGpuAvgMax').textContent = gCount > 0 ? `${toDispTemp(gSum / gCount).toFixed(1)} / ${toDispTemp(gMax).toFixed(1)} ${tempSym()}` : '-- / --';
    $('gsAvgClock').textContent = `${(clkSum / pts.length / 1000).toFixed(2)} GHz`;
    $('gsOver85').textContent = `${((over85 * 100) / pts.length).toFixed(1)}%`;
    $('gsSampleCount').textContent = pts.length.toLocaleString();
  }

  function getNiceAxisForUnit(unitKey, seriesArr, points) {
    if (unitKey === 'C') {
      if (state.settings?.tempUnit === 'F') {
        return { min: 60, max: 220, decimals: 0, suffix: '°F' };
      }
      return { min: 20, max: 100, decimals: 0, suffix: '°C' };
    }
    if (unitKey === '%') {
      return { min: 0, max: 100, decimals: 0, suffix: '%' };
    }
    if (unitKey === 'GHz') {
      let mn = 1.0, mx = 5.0;
      for (const s of seriesArr) {
        for (const p of points) {
          const v = s.get(p);
          if (v == null || !Number.isFinite(v)) continue;
          if (v > mx) mx = v;
          if (v > 0 && v < mn) mn = v;
        }
      }
      return { min: Math.max(0, Math.floor(mn * 2) / 2), max: Math.max(5.0, Math.ceil(mx * 2) / 2), decimals: 1, suffix: ' GHz' };
    }
    if (unitKey === 'RPM') {
      let mx = 6000;
      for (const s of seriesArr) {
        for (const p of points) { const v = s.get(p); if (v != null && Number.isFinite(v) && v > mx) mx = v; }
      }
      return { min: 0, max: Math.ceil(mx / 1000) * 1000, decimals: 0, suffix: ' RPM' };
    }
    if (unitKey === 'W') {
      let mx = 60;
      for (const s of seriesArr) {
        for (const p of points) { const v = s.get(p); if (v != null && Number.isFinite(v) && v > mx) mx = v; }
      }
      const niceMax = mx <= 80 ? 80 : mx <= 120 ? 120 : mx <= 160 ? 160 : Math.ceil(mx / 40) * 40;
      return { min: 0, max: niceMax, decimals: 0, suffix: ' W' };
    }
    return { min: 0, max: 100, decimals: 0, suffix: '' };
  }

  function getOverviewChartPoints() {
    return state.ovRangeMs > 0 ? state.ovHistoryPoints : state.liveBuffer;
  }

  function renderOverviewChart() {
    const pts = getOverviewChartPoints();
    const sym = tempSym();
    const series = [];

    const checkedTemps = Array.from(document.querySelectorAll('#ovTempToggles input:checked')).map(i => i.value);
    if (checkedTemps.includes('cpuTempC')) {
      series.push({ key: 'cpuTempC', label: 'CPU Temp', unit: sym, unitKey: 'C', color: '#38bdf8', axis: 'left', fill: true, get: p => toDispTemp(p.cpuTempC) });
    }
    if (checkedTemps.includes('gpuTempC')) {
      series.push({ key: 'gpuTempC', label: 'GPU Temp', unit: sym, unitKey: 'C', color: '#10b981', axis: 'left', fill: true, get: p => p.gpuTempC > 1 ? toDispTemp(p.gpuTempC) : null });
    }
    if (checkedTemps.includes('ssdTempC') && pts.some(p => p.ssdTempC > 1)) {
      series.push({ key: 'ssdTempC', label: 'SSD Temp', unit: sym, unitKey: 'C', color: '#fb7185', axis: 'left', fill: false, get: p => p.ssdTempC > 1 ? toDispTemp(p.ssdTempC) : null });
    }

    if (state.ovRightMetric === 'load') {
      series.push({ key: 'cpuLoad', label: 'CPU Load', unit: '%', unitKey: '%', color: '#f59e0b', axis: 'right', fill: false, get: p => p.cpuLoadPct });
      series.push({ key: 'gpuLoad', label: 'GPU Load', unit: '%', unitKey: '%', color: '#a78bfa', axis: 'right', fill: false, get: p => p.gpuLoadPct });
    } else if (state.ovRightMetric === 'power') {
      series.push({ key: 'cpuPwr', label: 'CPU Power', unit: 'W', unitKey: 'W', color: '#f59e0b', axis: 'right', fill: false, get: p => p.cpuPowerW });
      series.push({ key: 'gpuPwr', label: 'GPU Power', unit: 'W', unitKey: 'W', color: '#eab308', axis: 'right', fill: false, get: p => p.gpuPowerW });
    } else if (state.ovRightMetric === 'fan') {
      series.push({ key: 'fan1', label: 'Fan 1 RPM', unit: 'RPM', unitKey: 'RPM', color: '#f59e0b', axis: 'right', fill: false, get: p => p.cpuFanRpm || 0 });
      series.push({ key: 'fan2', label: 'Fan 2 RPM', unit: 'RPM', unitKey: 'RPM', color: '#a78bfa', axis: 'right', fill: false, get: p => p.gpuFanRpm || 0 });
    } else if (state.ovRightMetric === 'clock') {
      series.push({ key: 'clk', label: 'CPU Clock', unit: 'GHz', unitKey: 'GHz', color: '#a78bfa', axis: 'right', fill: false, get: p => +(p.cpuClockMhz / 1000).toFixed(2) });
    }

    const rangeTxt = state.ovRangeMs === 0 ? 'Live Buffer' : `${pts.length.toLocaleString()} samples`;
    const baseSub = `${state.ovChartFrozen ? 'Frozen • ' : ''}${rangeTxt} • Hover to inspect`;
    const rightLegends = series
      .filter(s => s.axis === 'right')
      .map(s => `<span style="color:${s.color}">● ${esc(s.label)}</span>`)
      .join(' ');
    $('ovChartSubLabel').innerHTML = rightLegends ? `${esc(baseSub)} • ${rightLegends}` : esc(baseSub);

    drawMultiSeriesChart('overviewLiveCanvas', pts, series, [], state.sharedHoverTs);
  }

  function renderGraphViewCharts() {
    const pts = state.historyPoints;
    const evs = state.historyEvents;
    const sym = tempSym();

    if (state.graphMode === 'combined') {
      const checked = Array.from(document.querySelectorAll('#combinedSeriesToggles input:checked')).map(i => i.value);
      const series = checked.map((k, idx) => {
        const m = SERIES_META[k];
        const isTemp = m.unitKey === 'C';
        return {
          key: k,
          label: m.label,
          unit: isTemp ? sym : m.unit,
          unitKey: m.unitKey,
          color: m.color,
          axis: m.axis,
          fill: idx < 2 && isTemp,
          get: p => {
            const raw = m.get(p);
            if (raw == null || !Number.isFinite(raw)) return null;
            return isTemp ? toDispTemp(raw) : raw;
          }
        };
      });
      drawMultiSeriesChart('historyCombinedCanvas', pts, series, evs, state.sharedHoverTs);
    } else if (state.graphMode === 'stacked') {
      const tempStackSeries = [
        { key: 'cpuTempC', label: 'CPU Temp', unit: sym, unitKey: 'C', color: '#38bdf8', axis: 'left', fill: true, get: p => toDispTemp(p.cpuTempC) },
        { key: 'gpuTempC', label: 'GPU Temp', unit: sym, unitKey: 'C', color: '#10b981', axis: 'left', fill: true, get: p => p.gpuTempC > 1 ? toDispTemp(p.gpuTempC) : null }
      ];
      if (pts.some(p => p.ssdTempC > 1)) {
        tempStackSeries.push({ key: 'ssdTempC', label: 'SSD Temp', unit: sym, unitKey: 'C', color: '#fb7185', axis: 'left', fill: false, get: p => p.ssdTempC > 1 ? toDispTemp(p.ssdTempC) : null });
      }
      drawMultiSeriesChart('stackTempCanvas', pts, tempStackSeries, evs, state.sharedHoverTs);

      drawMultiSeriesChart('stackPowerCanvas', pts, [
        { key: 'cpuPwr', label: 'CPU Power', unit: 'W',   unitKey: 'W',   color: '#f59e0b', axis: 'left',  fill: true,  get: p => p.cpuPowerW },
        { key: 'gpuPwr', label: 'GPU Power', unit: 'W',   unitKey: 'W',   color: '#eab308', axis: 'left',  fill: false, get: p => p.gpuPowerW },
        { key: 'fan1',   label: 'Fan 1 RPM', unit: 'RPM', unitKey: 'RPM', color: '#38bdf8', axis: 'right', fill: false, get: p => p.cpuFanRpm || 0 }
      ], evs, state.sharedHoverTs);

      drawMultiSeriesChart('stackLoadCanvas', pts, [
        { key: 'cpuLd',  label: 'CPU Load', unit: '%', unitKey: '%', color: '#f472b6', axis: 'left', fill: true,  get: p => p.cpuLoadPct },
        { key: 'gpuLd',  label: 'GPU Load', unit: '%', unitKey: '%', color: '#2dd4bf', axis: 'left', fill: false, get: p => p.gpuLoadPct },
        { key: 'ramLd',  label: 'RAM %',    unit: '%', unitKey: '%', color: '#94a3b8', axis: 'left', fill: false, get: p => p.ramLoadPct },
        { key: 'diskLd', label: 'Disk %',   unit: '%', unitKey: '%', color: '#60a5fa', axis: 'left', fill: false, get: p => p.diskActivePct || 0 }
      ], evs, state.sharedHoverTs);
    } else if (state.graphMode === 'scatter') {
      $('analyticsChartTitle').textContent = `Thermal Resistance Curve (Power Watts vs. Temperature ${sym})`;
      $('analyticsChartSub').textContent = `Plots every sample as Watts vs. ${sym} (${toDispTemp(20).toFixed(0)}–${toDispTemp(100).toFixed(0)}${sym}) with linear thermal slope (${sym}/W)`;
      drawScatterEfficiencyChart('analyticsCanvas', pts);
    } else if (state.graphMode === 'histogram') {
      $('analyticsChartTitle').textContent = 'Temperature Distribution Histogram (% of Time Spent per Thermal Band)';
      $('analyticsChartSub').textContent = 'Percentage of recorded samples spent in each thermal zone';
      drawTemperatureHistogram('analyticsCanvas', pts);
    }
  }

  function setupHiDpiCanvas(canvasId) {
    const canvas = $(canvasId);
    if (!canvas) return null;
    const rect = canvas.parentElement.getBoundingClientRect();
    const w = Math.max(160, Math.floor(rect.width));
    const h = Math.max(72, Math.floor(rect.height));
    const dpr = window.devicePixelRatio || 1;
    if (canvas.width !== Math.floor(w * dpr) || canvas.height !== Math.floor(h * dpr)) {
      canvas.width = Math.floor(w * dpr);
      canvas.height = Math.floor(h * dpr);
    }
    const ctx = canvas.getContext('2d');
    ctx.save();
    ctx.scale(dpr, dpr);
    ctx.clearRect(0, 0, w, h);
    return { canvas, ctx, w, h };
  }

  function drawMultiSeriesChart(canvasId, points, seriesList, events, hoverTs) {
    const setup = setupHiDpiCanvas(canvasId);
    if (!setup) return;
    const { canvas, ctx, w, h } = setup;

    const isLight = document.documentElement.getAttribute('data-theme') === 'daylight';
    const gridCol = isLight ? 'rgba(15, 23, 42, 0.09)' : 'rgba(148, 163, 184, 0.11)';
    const labelCol = isLight ? '#475569' : '#94a3b8';

    const pad = { top: 14, right: 68, bottom: 26, left: 50 };
    const pw = Math.max(40, w - pad.left - pad.right);
    const ph = Math.max(40, h - pad.top - pad.bottom);

    if (!points || points.length === 0 || seriesList.length === 0) {
      ctx.fillStyle = labelCol;
      ctx.font = '12px "Segoe UI", sans-serif';
      ctx.textAlign = 'center';
      ctx.fillText('Select at least one trace or wait for telemetry...', w / 2, h / 2);
      ctx.restore();
      return;
    }

    const minTs = points[0].ts;
    const maxTs = Math.max(minTs + 1000, points[points.length - 1].ts);
    const leftSeries = seriesList.filter(s => s.axis === 'left');
    const rightSeries = seriesList.filter(s => s.axis === 'right');

    const lAxis = leftSeries.length > 0 ? getNiceAxisForUnit(leftSeries[0].unitKey, leftSeries, points) : { min: 0, max: 100, decimals: 0, suffix: '' };
    const rAxis = rightSeries.length > 0 ? getNiceAxisForUnit(rightSeries[0].unitKey, rightSeries, points) : { min: 0, max: 100, decimals: 0, suffix: '' };

    const xOf = ts => pad.left + ((ts - minTs) / (maxTs - minTs)) * pw;
    const yLeft = v => pad.top + ph - ((Math.min(lAxis.max, Math.max(lAxis.min, v)) - lAxis.min) / (lAxis.max - lAxis.min)) * ph;
    const yRight = v => pad.top + ph - ((Math.min(rAxis.max, Math.max(rAxis.min, v)) - rAxis.min) / (rAxis.max - rAxis.min)) * ph;

    ctx.strokeStyle = gridCol;
    ctx.lineWidth = 1;
    ctx.font = '10.6px "Segoe UI", sans-serif';
    const steps = 4;
    for (let i = 0; i <= steps; i++) {
      const y = pad.top + (ph / steps) * i;
      ctx.beginPath();
      ctx.moveTo(pad.left, y);
      ctx.lineTo(pad.left + pw, y);
      ctx.stroke();

      if (leftSeries.length > 0) {
        const lv = lAxis.max - ((lAxis.max - lAxis.min) / steps) * i;
        ctx.fillStyle = labelCol;
        ctx.textAlign = 'right';
        ctx.fillText(`${lv.toFixed(lAxis.decimals)}${lAxis.suffix}`, pad.left - 7, y + 4);
      }
      if (rightSeries.length > 0) {
        const rv = rAxis.max - ((rAxis.max - rAxis.min) / steps) * i;
        ctx.fillStyle = labelCol;
        ctx.textAlign = 'left';
        ctx.fillText(`${rv.toFixed(rAxis.decimals)}${rAxis.suffix}`, pad.left + pw + 7, y + 4);
      }
    }

    const threshTemp = toDispTemp(85);
    if (leftSeries.some(s => s.unitKey === 'C') && lAxis.min < threshTemp && lAxis.max >= threshTemp) {
      const y85 = yLeft(threshTemp);
      ctx.save();
      ctx.setLineDash([5, 5]);
      ctx.strokeStyle = 'rgba(244, 63, 94, 0.45)';
      ctx.beginPath();
      ctx.moveTo(pad.left, y85);
      ctx.lineTo(pad.left + pw, y85);
      ctx.stroke();
      ctx.fillStyle = 'rgba(244, 63, 94, 0.85)';
      ctx.textAlign = 'left';
      ctx.font = '10px "Segoe UI", sans-serif';
      ctx.fillText(`${threshTemp.toFixed(0)}${tempSym()} Warm`, pad.left + 6, y85 - 4);
      ctx.restore();
    }

    const spanMs = maxTs - minTs;
    const xTicks = Math.min(6, Math.max(2, Math.floor(pw / 135)));
    ctx.fillStyle = labelCol;
    ctx.textAlign = 'center';
    for (let i = 0; i <= xTicks; i++) {
      const t = minTs + (spanMs / xTicks) * i;
      ctx.fillText(fmtAxisTime(t, spanMs), xOf(t), pad.top + ph + 18);
    }

    if (events && events.length > 0) {
      ctx.save();
      ctx.setLineDash([3, 3]);
      for (const ev of events) {
        if (ev.ts < minTs || ev.ts > maxTs) continue;
        if (ev.eventType !== 'plan_change' && ev.eventType !== 'benchmark' && ev.eventType !== 'throttle') continue;
        const ex = xOf(ev.ts);
        ctx.strokeStyle = ev.eventType === 'throttle' ? 'rgba(244,63,94,0.65)' : 'rgba(245,158,11,0.55)';
        ctx.beginPath();
        ctx.moveTo(ex, pad.top);
        ctx.lineTo(ex, pad.top + ph);
        ctx.stroke();
      }
      ctx.restore();
    }

    for (const s of seriesList) {
      const yFn = s.axis === 'left' ? yLeft : yRight;
      const segments = [];
      let seg = [];
      for (const p of points) {
        const v = s.get(p);
        if (v == null || !Number.isFinite(v)) {
          if (seg.length > 0) { segments.push(seg); seg = []; }
        } else {
          seg.push({ x: xOf(p.ts), y: yFn(v) });
        }
      }
      if (seg.length > 0) segments.push(seg);

      if (s.fill) {
        const grad = ctx.createLinearGradient(0, pad.top, 0, pad.top + ph);
        grad.addColorStop(0, hexAlpha(s.color, 0.22));
        grad.addColorStop(1, hexAlpha(s.color, 0.0));
        ctx.fillStyle = grad;
        for (const sg of segments) {
          if (sg.length < 2) continue;
          ctx.beginPath();
          ctx.moveTo(sg[0].x, pad.top + ph);
          for (const pt of sg) ctx.lineTo(pt.x, pt.y);
          ctx.lineTo(sg[sg.length - 1].x, pad.top + ph);
          ctx.closePath();
          ctx.fill();
        }
      }

      ctx.strokeStyle = s.color;
      ctx.lineWidth = 2;
      ctx.lineJoin = 'round';
      for (const sg of segments) {
        if (sg.length === 0) continue;
        if (sg.length === 1) {
          ctx.fillStyle = s.color;
          ctx.beginPath();
          ctx.arc(sg[0].x, sg[0].y, 2, 0, Math.PI * 2);
          ctx.fill();
          continue;
        }
        ctx.beginPath();
        ctx.moveTo(sg[0].x, sg[0].y);
        for (let i = 1; i < sg.length; i++) ctx.lineTo(sg[i].x, sg[i].y);
        ctx.stroke();
      }
    }

    if (state.dragZoom.active && state.dragZoom.canvasId === canvasId) {
      const x1 = Math.max(pad.left, Math.min(state.dragZoom.startX, state.dragZoom.curX));
      const x2 = Math.min(pad.left + pw, Math.max(state.dragZoom.startX, state.dragZoom.curX));
      ctx.fillStyle = 'rgba(56, 189, 248, 0.18)';
      ctx.fillRect(x1, pad.top, x2 - x1, ph);
      ctx.strokeStyle = '#38bdf8';
      ctx.strokeRect(x1, pad.top, x2 - x1, ph);
    }

    if (hoverTs != null && hoverTs >= minTs && hoverTs <= maxTs) {
      const nearest = findNearestPoint(points, hoverTs);
      if (nearest) {
        const hx = xOf(nearest.ts);
        ctx.strokeStyle = isLight ? 'rgba(15,23,42,0.4)' : 'rgba(226, 232, 240, 0.5)';
        ctx.lineWidth = 1;
        ctx.beginPath();
        ctx.moveTo(hx, pad.top);
        ctx.lineTo(hx, pad.top + ph);
        ctx.stroke();

        for (const s of seriesList) {
          const val = s.get(nearest);
          if (val == null || !Number.isFinite(val)) continue;
          const yFn = s.axis === 'left' ? yLeft : yRight;
          const hy = yFn(val);
          ctx.fillStyle = s.color;
          ctx.beginPath();
          ctx.arc(hx, hy, 4, 0, Math.PI * 2);
          ctx.fill();
        }
      }
    }

    canvas._chartGeom = { pad, pw, ph, minTs, maxTs, seriesList };
    ctx.restore();
  }

  function drawScatterEfficiencyChart(canvasId, pts) {
    const setup = setupHiDpiCanvas(canvasId);
    if (!setup) return;
    const { ctx, w, h } = setup;
    const pad = { top: 20, right: 32, bottom: 36, left: 52 };
    const pw = w - pad.left - pad.right;
    const ph = h - pad.top - pad.bottom;
    if (!pts || pts.length < 2) { ctx.restore(); return; }

    const isLight = document.documentElement.getAttribute('data-theme') === 'daylight';
    const labelCol = isLight ? '#475569' : '#94a3b8';
    const gridCol = isLight ? 'rgba(15, 23, 42, 0.10)' : 'rgba(148,163,184,0.12)';
    const isF = state.settings?.tempUnit === 'F';
    const sym = tempSym();
    const observedMaxW = pts.reduce((mx, p) => Math.max(mx, p.cpuPowerW || 0, p.gpuPowerW || 0), 60);
    const maxW = Math.max(80, Math.ceil(observedMaxW / 20) * 20);
    const minC = 20, maxC = 100;
    const xOf = watt => pad.left + (Math.min(maxW, Math.max(0, watt)) / maxW) * pw;
    const yOf = temp => pad.top + ph - ((Math.min(maxC, Math.max(minC, temp)) - minC) / (maxC - minC)) * ph;

    ctx.strokeStyle = gridCol;
    ctx.font = '11px "Segoe UI", sans-serif';
    for (let i = 0; i <= 4; i++) {
      const y = pad.top + (ph / 4) * i;
      const cVal = maxC - ((maxC - minC) / 4) * i;
      ctx.beginPath(); ctx.moveTo(pad.left, y); ctx.lineTo(pad.left + pw, y); ctx.stroke();
      ctx.fillStyle = labelCol; ctx.textAlign = 'right';
      ctx.fillText(`${toDispTemp(cVal).toFixed(0)}${sym}`, pad.left - 8, y + 4);

      const x = pad.left + (pw / 4) * i;
      const wVal = (maxW / 4) * i;
      ctx.textAlign = 'center';
      ctx.fillText(`${wVal.toFixed(0)} W`, x, pad.top + ph + 20);
    }

    for (const p of pts) {
      ctx.fillStyle = 'rgba(56, 189, 248, 0.45)';
      ctx.beginPath(); ctx.arc(xOf(p.cpuPowerW), yOf(p.cpuTempC), 3, 0, Math.PI * 2); ctx.fill();
      if (p.gpuPowerW > 2 && p.gpuTempC > 20) {
        ctx.fillStyle = 'rgba(16, 185, 129, 0.45)';
        ctx.beginPath(); ctx.arc(xOf(p.gpuPowerW), yOf(p.gpuTempC), 3, 0, Math.PI * 2); ctx.fill();
      }
    }

    const linReg = (arrX, arrY) => {
      const n = arrX.length;
      if (n < 3) return null;
      let sx = 0, sy = 0, sxy = 0, sxx = 0;
      for (let i = 0; i < n; i++) { sx += arrX[i]; sy += arrY[i]; sxy += arrX[i] * arrY[i]; sxx += arrX[i] * arrX[i]; }
      const denom = n * sxx - sx * sx;
      if (Math.abs(denom) < 1e-6) return null;
      const m = (n * sxy - sx * sy) / denom;
      return { m, b: (sy - m * sx) / n };
    };

    const slopeScale = isF ? 9 / 5 : 1;
    const cpuReg = linReg(pts.map(p => p.cpuPowerW), pts.map(p => p.cpuTempC));
    if (cpuReg) {
      const dispM = cpuReg.m * slopeScale;
      ctx.strokeStyle = '#38bdf8'; ctx.lineWidth = 2;
      ctx.beginPath(); ctx.moveTo(xOf(5), yOf(cpuReg.m * 5 + cpuReg.b)); ctx.lineTo(xOf(maxW), yOf(cpuReg.m * maxW + cpuReg.b)); ctx.stroke();
      ctx.fillStyle = isLight ? '#0284c7' : '#38bdf8'; ctx.textAlign = 'left';
      ctx.fillText(`● CPU Slope: ${dispM >= 0 ? '+' : ''}${dispM.toFixed(2)} ${sym}/W`, pad.left + 12, pad.top + 16);
    }

    const gpuPts = pts.filter(p => p.gpuPowerW > 3 && p.gpuTempC > 10);
    const gpuReg = linReg(gpuPts.map(p => p.gpuPowerW), gpuPts.map(p => p.gpuTempC));
    if (gpuReg) {
      const dispM = gpuReg.m * slopeScale;
      ctx.strokeStyle = '#10b981'; ctx.lineWidth = 2;
      ctx.beginPath(); ctx.moveTo(xOf(5), yOf(gpuReg.m * 5 + gpuReg.b)); ctx.lineTo(xOf(maxW), yOf(gpuReg.m * maxW + gpuReg.b)); ctx.stroke();
      ctx.fillStyle = isLight ? '#047857' : '#10b981'; ctx.textAlign = 'left';
      ctx.fillText(`● GPU Slope: ${dispM >= 0 ? '+' : ''}${dispM.toFixed(2)} ${sym}/W`, pad.left + 12, pad.top + 34);
    }
    ctx.restore();
  }

  function drawTemperatureHistogram(canvasId, pts) {
    const setup = setupHiDpiCanvas(canvasId);
    if (!setup) return;
    const { ctx, w, h } = setup;
    const pad = { top: 24, right: 24, bottom: 36, left: 48 };
    const pw = w - pad.left - pad.right, ph = h - pad.top - pad.bottom;
    if (!pts || pts.length === 0) { ctx.restore(); return; }

    const isLight = document.documentElement.getAttribute('data-theme') === 'daylight';
    const labelCol = isLight ? '#475569' : '#94a3b8';
    const gridCol = isLight ? 'rgba(15, 23, 42, 0.10)' : 'rgba(148,163,184,0.12)';
    const sym = tempSym();
    const isF = state.settings?.tempUnit === 'F';
    const bands = [
      { label: isF ? `<${toDispTemp(55).toFixed(0)}${sym}` : '<55°C', min: 0, max: 55 },
      { label: isF ? `${toDispTemp(55).toFixed(0)}–${toDispTemp(65).toFixed(0)}${sym}` : '55–65°C', min: 55, max: 65 },
      { label: isF ? `${toDispTemp(65).toFixed(0)}–${toDispTemp(75).toFixed(0)}${sym}` : '65–75°C', min: 65, max: 75 },
      { label: isF ? `${toDispTemp(75).toFixed(0)}–${toDispTemp(85).toFixed(0)}${sym}` : '75–85°C', min: 75, max: 85 },
      { label: isF ? `${toDispTemp(85).toFixed(0)}–${toDispTemp(92).toFixed(0)}${sym}` : '85–92°C', min: 85, max: 92 },
      { label: isF ? `${toDispTemp(92).toFixed(0)}${sym}+` : '92°C+', min: 92, max: 200 }
    ];
    const cpuCounts = bands.map(b => pts.filter(p => p.cpuTempC >= b.min && p.cpuTempC < b.max).length * 100 / pts.length);
    const validGpuPts = pts.filter(p => p.gpuTempC > 1);
    const gpuCounts = bands.map(b => validGpuPts.length > 0 ? validGpuPts.filter(p => p.gpuTempC >= b.min && p.gpuTempC < b.max).length * 100 / validGpuPts.length : 0);

    ctx.font = '11px "Segoe UI", sans-serif';
    ctx.strokeStyle = gridCol;
    for (let i = 0; i <= 4; i++) {
      const y = pad.top + (ph / 4) * i;
      ctx.beginPath(); ctx.moveTo(pad.left, y); ctx.lineTo(pad.left + pw, y); ctx.stroke();
      ctx.fillStyle = labelCol; ctx.textAlign = 'right';
      ctx.fillText(`${(100 - i * 25)}%`, pad.left - 8, y + 4);
    }

    const groupW = pw / bands.length, barW = Math.min(34, groupW * 0.32);
    bands.forEach((b, idx) => {
      const cx = pad.left + groupW * (idx + 0.5);
      const ch = (cpuCounts[idx] / 100) * ph, gh = (gpuCounts[idx] / 100) * ph;
      ctx.fillStyle = '#38bdf8'; ctx.fillRect(cx - barW - 3, pad.top + ph - ch, barW, ch);
      if (validGpuPts.length > 0) {
        ctx.fillStyle = '#10b981'; ctx.fillRect(cx + 3, pad.top + ph - gh, barW, gh);
      }
      ctx.fillStyle = labelCol; ctx.textAlign = 'center';
      ctx.fillText(b.label, cx, pad.top + ph + 20);
      if (cpuCounts[idx] >= 1) ctx.fillText(`${cpuCounts[idx].toFixed(0)}%`, cx - barW / 2 - 3, pad.top + ph - ch - 5);
      if (validGpuPts.length > 0 && gpuCounts[idx] >= 1) ctx.fillText(`${gpuCounts[idx].toFixed(0)}%`, cx + barW / 2 + 3, pad.top + ph - gh - 5);
    });
    ctx.restore();
  }

  function bindChartInteractions(canvasId, tooltipId, getPointsFn, allowDragZoom, syncStacked = false) {
    const canvas = $(canvasId), tip = $(tooltipId);
    if (!canvas || !tip) return;

    canvas.addEventListener('mousedown', e => {
      if (!allowDragZoom || !canvas._chartGeom) return;
      const r = canvas.getBoundingClientRect();
      state.dragZoom = { active: true, canvasId, startX: e.clientX - r.left, curX: e.clientX - r.left };
    });

    canvas.addEventListener('mousemove', e => {
      const geom = canvas._chartGeom, pts = getPointsFn();
      if (!geom || !pts || pts.length === 0) return;

      const r = canvas.getBoundingClientRect();
      const mx = e.clientX - r.left, my = e.clientY - r.top;

      if (state.dragZoom.active && state.dragZoom.canvasId === canvasId) {
        state.dragZoom.curX = mx;
        renderGraphViewCharts();
        return;
      }

      if (mx < geom.pad.left || mx > geom.pad.left + geom.pw) {
        state.sharedHoverTs = null;
        tip.classList.add('hidden');
        if (canvasId === 'overviewLiveCanvas') renderOverviewChart();
        else if (canvasId === 'stressLiveCanvas') renderStressLiveChart();
        else renderGraphViewCharts();
        return;
      }

      const targetTs = geom.minTs + ((mx - geom.pad.left) / geom.pw) * (geom.maxTs - geom.minTs);
      const nearest = findNearestPoint(pts, targetTs);
      if (!nearest) return;

      state.sharedHoverTs = nearest.ts;
      if (canvasId === 'overviewLiveCanvas') renderOverviewChart();
      else if (canvasId === 'stressLiveCanvas') renderStressLiveChart();
      else renderGraphViewCharts();

      let html = `<div style="font-weight:700;margin-bottom:4px">${fmtDateTime(nearest.ts)}</div>`;
      for (const s of geom.seriesList) {
        const val = s.get(nearest);
        if (val == null || !Number.isFinite(val)) {
          const naTxt = s.key === 'gpuTempC' ? (nearest.gpuPState === 'D3 Sleep' ? 'D3 Sleep' : 'N/A') : 'N/A';
          html += `<div style="display:flex;justify-content:space-between;gap:14px"><span style="color:${s.color}">● ${esc(s.label)}</span><strong>${naTxt}</strong></div>`;
          continue;
        }
        const fVal = s.unit === 'GHz' ? Number(val).toFixed(2) : s.unit === 'RPM' ? Number(val).toFixed(0) : Number(val).toFixed(1);
        html += `<div style="display:flex;justify-content:space-between;gap:14px"><span style="color:${s.color}">● ${esc(s.label)}</span><strong>${fVal} ${s.unit}</strong></div>`;
      }
      const msiPart = state.identity?.isMsiHardware && nearest.msiPowerPlan ? ` • MSI: <b>${esc(nearest.msiPowerPlan)}</b>` : '';
      html += `<div style="margin-top:5px;padding-top:4px;border-top:1px solid var(--border);color:var(--text-muted);font-size:11px">Plan: <b>${esc(nearest.windowsPowerPlan)}</b>${msiPart}<br/>Process: ${esc(nearest.topProcess || 'Idle')}</div>`;

      tip.innerHTML = html;
      tip.classList.remove('hidden');
      const leftPos = mx + 225 > r.width ? Math.max(8, mx - 215) : mx + 14;
      tip.style.left = `${leftPos}px`;
      tip.style.top = `${Math.max(8, Math.min(r.height - 130, my - 20))}px`;
    });

    const finishDrag = () => {
      if (state.dragZoom.active && state.dragZoom.canvasId === canvasId && canvas._chartGeom) {
        const g = canvas._chartGeom;
        const x1 = Math.max(g.pad.left, Math.min(state.dragZoom.startX, state.dragZoom.curX));
        const x2 = Math.min(g.pad.left + g.pw, Math.max(state.dragZoom.startX, state.dragZoom.curX));
        state.dragZoom.active = false;
        if (x2 - x1 > 18) {
          const fTs = Math.floor(g.minTs + ((x1 - g.pad.left) / g.pw) * (g.maxTs - g.minTs));
          const tTs = Math.ceil(g.minTs + ((x2 - g.pad.left) / g.pw) * (g.maxTs - g.minTs));
          if (tTs - fTs >= 4000) {
            state.selectedPresetMs = -1; state.customFromTs = fTs; state.customToTs = tTs;
            document.querySelectorAll('#rangePresets .chip').forEach(c => c.classList.remove('active'));
            $('btnResetZoom').classList.remove('hidden');
            fetchHistoryAndRender();
            return;
          }
        }
        renderGraphViewCharts();
      }
      state.sharedHoverTs = null;
      tip.classList.add('hidden');
      if (syncStacked) renderGraphViewCharts();
    };

    canvas.addEventListener('mouseup', finishDrag);
    canvas.addEventListener('mouseleave', () => {
      state.dragZoom.active = false; state.sharedHoverTs = null; tip.classList.add('hidden');
      if (canvasId === 'overviewLiveCanvas') renderOverviewChart();
      else if (canvasId === 'stressLiveCanvas') renderStressLiveChart();
      else renderGraphViewCharts();
    });
  }

  function findNearestPoint(pts, targetTs) {
    let lo = 0, hi = pts.length - 1;
    while (lo < hi) {
      const mid = (lo + hi) >> 1;
      if (pts[mid].ts < targetTs) lo = mid + 1; else hi = mid;
    }
    if (lo > 0 && Math.abs(pts[lo - 1].ts - targetTs) < Math.abs(pts[lo].ts - targetTs)) return pts[lo - 1];
    return pts[lo];
  }

  function fmtStressMode(m) {
    if (m === 'gpu_compute') return 'Discrete GPU Compute';
    if (m === 'igpu_compute') return 'Integrated GPU Compute';
    if (m === 'combined_soak') return 'Full System (CPU+dGPU)';
    if (m === 'cpu_single_ram') return 'DRAM & L3 Cache';
    if (m === 'total_torture') return 'Total Torture (All)';
    return 'CPU All-Core AVX2';
  }

  function renderSpecsModal() {
    const id = state.identity;
    const c = state.current;
    const grid = $('specsModalGrid');
    if (!id || !grid) return;

    if ($('specsModalTitle')) {
      $('specsModalTitle').textContent = `${id.laptopModel} — Manufacturer Hardware Specifications`;
    }

    const dgpuPod = id.hasDiscreteGpu
      ? `<div class="spec-pod">
           <h4>🔥 Discrete Graphics (dGPU) Rated Specs</h4>
           <div class="kv-line"><span>Graphics Processor</span><strong>${esc(id.gpuName)}</strong></div>
           <div class="kv-line"><span>Max Rated TGP / VRAM</span><strong>${id.gpuMaxPowerW > 0 ? `${id.gpuMaxPowerW.toFixed(0)} W TGP • ` : ''}${id.gpuVramTotalMb > 0 ? `${id.gpuVramTotalMb.toFixed(0)} MB VRAM` : 'Dedicated Adapter'}</strong></div>
           <div class="kv-line"><span>Max Boost / Memory</span><strong>${id.gpuMaxClockMhz > 0 ? `${id.gpuMaxClockMhz.toFixed(0)} MHz Core • ` : ''}${id.gpuMaxMemClockMhz > 0 ? `${id.gpuMaxMemClockMhz.toFixed(0)} MHz Mem` : 'WDDM Managed'}</strong></div>
           <div class="kv-line"><span>Thermal Limits &amp; Driver</span><strong>${id.hasGpuTempSensor ? `${toDispTemp(id.gpuThermalLimitC).toFixed(0)}${tempSym()} Target / ${toDispTemp(id.gpuSlowdownTempC).toFixed(0)}${tempSym()} Slowdown • ` : ''}Driver ${esc(id.gpuDriverVersion || 'N/A')}</strong></div>
         </div>`
      : (!id.hasIntegratedGpu
        ? `<div class="spec-pod">
             <h4>🖥 Display Adapter</h4>
             <div class="kv-line"><span>Adapter Mode</span><strong>Basic Display Adapter</strong></div>
             <div class="kv-line"><span>Hardware GPU Telemetry</span><strong>Not Detected</strong></div>
           </div>`
        : '');

    const igpuPod = id.hasIntegratedGpu && id.integratedGpuName
      ? `<div class="spec-pod">
           <h4>💠 Integrated Graphics (iGPU)</h4>
           <div class="kv-line"><span>Adapter Model</span><strong>${esc(id.integratedGpuName)}</strong></div>
           <div class="kv-line"><span>Driver Version</span><strong>${esc(id.integratedGpuDriverVersion || 'WDDM 3.1')}</strong></div>
           <div class="kv-line"><span>Max Shared Memory</span><strong>Up to ${id.integratedGpuMaxSharedGb.toFixed(1)} GB System RAM</strong></div>
           <div class="kv-line"><span>Live Activity</span><strong>${(c?.integratedGpuLoadPct ?? 0).toFixed(1)}% (${(c?.integratedGpuMemMb ?? 0).toFixed(0)} MB Active)</strong></div>
         </div>`
      : '';

    const batLine = id.hasBattery && id.batteryDesignWh > 0
      ? `<div class="kv-line"><span>Battery Capacity</span><strong>${id.batteryFullChargeWh.toFixed(1)} Wh Full / ${id.batteryDesignWh.toFixed(1)} Wh Design (${id.batteryHealthPct.toFixed(1)}% Health)</strong></div>`
      : `<div class="kv-line"><span>Power Supply</span><strong>Desktop AC Mains</strong></div>`;

    const fanSpecLine = id.hasHardwareFanRpm
      ? `<div class="kv-line"><span>Max Rated Fan Speed</span><strong>${id.fanMaxRatedRpm} RPM (${id.detectedFanCount || id.fanCount} Hardware Tachometer${(id.detectedFanCount || id.fanCount) === 1 ? '' : 's'})</strong></div>`
      : `<div class="kv-line"><span>Cooling Control</span><strong>${esc(id.coolingCapabilitySummary || 'BIOS / Power-Plan Managed')}</strong></div>`;

    const fanLiveLine = id.hasHardwareFanRpm
      ? ((id.detectedFanCount || id.fanCount) === 1
          ? `<strong>${esc(id.fan1Label || 'Fan 1')}: ${c?.cpuFanRpm ?? 0} RPM</strong>`
          : `<strong>Fan 1: ${c?.cpuFanRpm ?? 0} RPM • Fan 2: ${c?.gpuFanRpm ?? 0} RPM</strong>`)
      : `<strong>${esc(c?.windowsPowerPlan || 'BIOS Auto')} (No RPM Sensor)</strong>`;

    grid.innerHTML = `
      <div class="spec-pod">
        <h4>🖥 System, Chassis &amp; Firmware</h4>
        <div class="kv-line"><span>Manufacturer</span><strong>${esc(id.manufacturer || id.vendorFamily)}</strong></div>
        <div class="kv-line"><span>Model &amp; Board</span><strong>${esc(id.laptopModel)} (${esc(id.boardModel || 'OEM')})</strong></div>
        <div class="kv-line"><span>BIOS / EC Firmware</span><strong>${esc(id.biosVersion || 'N/A')} / ${esc(id.ecVersion || 'N/A')}</strong></div>
        <div class="kv-line"><span>Display Panel</span><strong>${esc(id.displaySpecSummary || 'Primary Display')}</strong></div>
      </div>

      <div class="spec-pod">
        <h4>🧮 Processor (CPU) Rated Specs</h4>
        <div class="kv-line"><span>Processor Model</span><strong>${esc(id.cpuName)}</strong></div>
        <div class="kv-line"><span>Core Topology</span><strong>${id.physicalCores} Physical Cores / ${id.logicalCores} Threads</strong></div>
        <div class="kv-line"><span>Base / Max Turbo</span><strong>${(id.cpuBaseMhz / 1000).toFixed(2)} GHz Base • ${(id.cpuMaxBoostMhz / 1000).toFixed(2)} GHz Max</strong></div>
        <div class="kv-line"><span>Power &amp; Cache</span><strong>${id.cpuTdpWatts.toFixed(0)}W PL1 / ${id.cpuPl2Watts.toFixed(0)}W PL2 • ${id.cpuL2CacheMb.toFixed(0)}MB L2 / ${id.cpuL3CacheMb.toFixed(0)}MB L3 • TjMax ${toDispTemp(id.cpuTjMaxC).toFixed(0)}${tempSym()}</strong></div>
      </div>

      ${dgpuPod}

      ${igpuPod}

      <div class="spec-pod">
        <h4>🌪 Cooling &amp; Fan Architecture</h4>
        <div class="kv-line"><span>Thermal Architecture</span><strong>${esc(id.coolingSystemName)}</strong></div>
        ${fanSpecLine}
        <div class="kv-line"><span>Live Rotor Telemetry</span>${fanLiveLine}</div>
        <div class="kv-line"><span>Sensor Source</span><strong>${esc(c?.fanSource || 'System Telemetry')}</strong></div>
      </div>

      <div class="spec-pod">
        <h4>⚡ Memory, Storage, Wireless &amp; Battery</h4>
        <div class="kv-line"><span>System Memory</span><strong>${esc(id.ramSpecSummary || `${id.totalRamGb.toFixed(1)} GB`)}</strong></div>
        <div class="kv-line"><span>NVMe Storage</span><strong>${esc(id.ssdName)}</strong></div>
        <div class="kv-line"><span>Wireless Adapter</span><strong>${esc(id.wifiAdapterName || 'Integrated NIC')}</strong></div>
        ${batLine}
      </div>
    `;
  }
  function shortCpuName(n) { return (n || '').replace(/\(R\)|\(TM\)|11th Gen |@.*$/gi, '').trim() || 'Processor'; }
  function shortGpuName(n) { return (n || '').replace(/NVIDIA GeForce /i, 'NVIDIA ').trim() || 'Graphics Adapter'; }
  function fmtDelta(v) { return v > 0 ? `+${v.toFixed(1)}` : v.toFixed(1); }
  function fmtDateTime(ts) { return new Date(ts).toLocaleString('en-US', { month: 'short', day: '2-digit', hour: '2-digit', minute: '2-digit', second: '2-digit', hour12: false }); }
  function fmtAxisTime(ts, spanMs) {
    const d = new Date(ts);
    if (spanMs > 86400000 * 2) return d.toLocaleString('en-US', { month: 'short', day: 'numeric', hour: '2-digit', minute: '2-digit', hour12: false });
    return d.toLocaleTimeString('en-US', { hour: '2-digit', minute: '2-digit', second: spanMs <= 900000 ? '2-digit' : undefined, hour12: false });
  }
  function hexAlpha(hex, alpha) {
    const r = parseInt(hex.slice(1, 3), 16), g = parseInt(hex.slice(3, 5), 16), b = parseInt(hex.slice(5, 7), 16);
    return `rgba(${r},${g},${b},${alpha})`;
  }
  function esc(str) { return String(str ?? '').replace(/[&<>"']/g, m => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[m])); }

  // ---------- Boot ----------
  initBindings();
  pollLive().then(() => refreshDiagnostics());
  setInterval(() => {
    if (!state.paused && !document.hidden) {
      state.uptimeSec++;
      renderTopBarTimer();
    }
  }, 1000);
  setInterval(() => {
    if (!document.hidden) pollLive();
  }, 1500);
  setInterval(() => {
    if (!document.hidden && (state.activeView === 'overview' || state.activeView === 'diagnostics' || state.activeView === 'stress')) {
      refreshDiagnostics();
    }
  }, 8000);
  document.addEventListener('visibilitychange', () => {
    if (!document.hidden) {
      pollLive();
      if (state.activeView === 'overview' || state.activeView === 'diagnostics' || state.activeView === 'stress') {
        refreshDiagnostics();
      }
    }
  });
})();
