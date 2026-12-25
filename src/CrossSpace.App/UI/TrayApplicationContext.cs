using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Text.Json;
using System.Windows.Forms;
using CrossSpace.App.Services;

namespace CrossSpace.App.UI;

public sealed class TrayApplicationContext : IDisposable
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private readonly CrossSpacePaths _paths;
    private readonly string _appBaseDir;
    private readonly string _exePath;
    private readonly SettingsService _settings;
    private readonly HardwareCollector _collector;
    private readonly TelemetryDatabase _db;
    private readonly DiagnosticsEngine _diagnostics;
    private readonly BenchmarkRunner _benchmark;
    private readonly LocalApiServer _apiRouter;
    private readonly NotifyIcon _trayIcon;
    private readonly ContextMenuStrip _trayMenu;
    private readonly Font _openItemFont;
    private readonly Icon _staticAppIcon;
    private Icon? _dynamicTempIcon;
    private int _lastRenderedTrayTemp = -999;

    private readonly ToolStripMenuItem _pauseMenuItem;
    private readonly ToolStripMenuItem _hudMenuItem;

    private readonly object _bufferLock = new();
    private readonly object _timerLock = new();
    private int _currentSamplingIntervalMs;
    private readonly List<TelemetrySample> _liveBuffer = new(200);
    private long _sessionSamplesRecorded;

    private System.Threading.Timer? _sampleTimer;
    private DashboardWindow? _window;
    private MiniHudWindow? _miniHud;
    private ThermalAlertBannerWindow? _alertBanner;
    private bool _paused;
    private bool _shownTrayHintOnce;
    private int _consecutiveHighTempCount;
    private int _consecutiveLowFanHeatCount;
    private DateTime _lastAlertUtc = DateTime.MinValue;
    private DateTime _alertSnoozeUntilUtc = DateTime.MinValue;
    private int _isSampling;
    private bool _disposed;

    public LocalApiServer ApiRouter => _apiRouter;
    public DashboardWindow? ActiveWindow => _window;
    public ThermalAlertBannerWindow? ActiveAlertBanner => _alertBanner;
    public SettingsService Settings => _settings;

    public TrayApplicationContext(
        CrossSpacePaths paths,
        string appBaseDir,
        string exePath,
        string desktopName,
        bool startMinimized)
    {
        _paths = paths;
        _appBaseDir = appBaseDir;
        _exePath = exePath;
        _paths.EnsureDirectories();

        try
        {
            File.WriteAllText(
                Path.Combine(_paths.DataDir, "active_instance.json"),
                JsonSerializer.Serialize(new
                {
                    pid = Environment.ProcessId,
                    desktop = desktopName,
                    isAdmin = AdminTaskScheduler.IsProcessElevated()
                }));
        }
        catch { }

        _settings = new SettingsService(_paths, exePath);
        _db = new TelemetryDatabase(_paths.DataDir);
        _collector = new HardwareCollector
        {
            SettingsAccessor = () => _settings.GetSnapshot(),
            SettingsMutator = mut => _ = _settings.Update(mut)
        };
        _diagnostics = new DiagnosticsEngine(_db, () => _collector.Identity, () => _collector.LatestSample);
        _benchmark = new BenchmarkRunner(_collector, _db, _paths.LogsDir)
        {
            OnStressSample = s =>
            {
                try
                {
                    _db.InsertSample(s, _settings.GetSnapshot().RetentionDays, _collector.Identity.IsMsiHardware);
                    Interlocked.Increment(ref _sessionSamplesRecorded);
                    lock (_bufferLock)
                    {
                        _liveBuffer.Add(s);
                        if (_liveBuffer.Count > 180)
                            _liveBuffer.RemoveAt(0);
                    }
                    UpdateTrayAndHud(s);
                }
                catch { }
            },
            OnAutoCoolerBoostToggle = enable =>
            {
                try
                {
                    var cur = _collector.LatestSample ?? _collector.Collect();
                    var saved = _settings.Update(cfg => cfg.FanMode = enable ? "cooler_boost" : "auto");
                    _collector.AcknowledgeLocalPowerOrFanChange(coolerBoost: enable);
                    _ = _collector.FanController.ApplyFromSettings(saved, cur.WindowsPowerPlan, cur.MsiPowerPlan, writeToEc: _collector.Identity.IsMsiHardware);
                }
                catch { }
            }
        };

        _apiRouter = new LocalApiServer(
            _paths,
            _collector,
            _db,
            _diagnostics,
            _benchmark,
            _settings,
            GetLiveBufferSnapshot,
            () => Interlocked.Read(ref _sessionSamplesRecorded),
            () => _paused,
            SetPaused,
            () => _miniHud != null,
            ToggleMiniHudOnUiThread,
            ShowDashboardOnUiThread,
            RestartAsAdministrator,
            ExitApplication,
            ShowDndThermalAlertOnUiThread);

        string icoPath = DashboardWindow.ResolveIconPath(appBaseDir);
        _staticAppIcon = File.Exists(icoPath) ? new Icon(icoPath) : (Icon)SystemIcons.Application.Clone();

        var menu = new ContextMenuStrip
        {
            Renderer = new ToolStripProfessionalRenderer(new CrossSpaceDarkMenuColorTable()),
            ForeColor = Color.FromArgb(241, 245, 249),
            BackColor = Color.FromArgb(13, 19, 34),
            ShowImageMargin = false
        };
        _trayMenu = menu;
        _openItemFont = new Font(menu.Font, FontStyle.Bold);
        var openItem = new ToolStripMenuItem("  Open CrossSpace", null, (_, _) => ShowDashboardOnUiThread())
        {
            Font = _openItemFont,
            ForeColor = Color.FromArgb(56, 189, 248)
        };

        _hudMenuItem = new ToolStripMenuItem("  Toggle Floating Overlay", null, (_, _) => ToggleMiniHudOnUiThread());
        var hudStudioItem = new ToolStripMenuItem("  Customize Overlay & Popups...", null, (_, _) => OpenDashboardToView("overlay"));
        var hudUnlockItem = new ToolStripMenuItem("  Unlock Overlay Click-Through", null, (_, _) =>
        {
            _ = _settings.Update(cfg => cfg.HudClickThrough = false);
        });
        _pauseMenuItem = new ToolStripMenuItem("  Pause Telemetry Logging", null, (_, _) => SetPaused(!_paused));
        var gpuStressItem = new ToolStripMenuItem("  Run 60s GPU Stress Test", null, (_, _) =>
        {
            _ = _benchmark.StartStress(new StressStartRequest { Mode = "gpu_compute", DurationSec = 60, IntensityPct = 100 });
            ShowDashboardOnUiThread();
        });
        var combinedStressItem = new ToolStripMenuItem("  Run 60s Combined Stress Test", null, (_, _) =>
        {
            _ = _benchmark.StartStress(new StressStartRequest { Mode = "combined_soak", DurationSec = 60, IntensityPct = 100 });
            ShowDashboardOnUiThread();
        });
        var exportItem = new ToolStripMenuItem("  Export Diagnostic Report", null, (_, _) =>
        {
            _ = Task.Run(() =>
            {
                try
                {
                    _paths.EnsureDirectories();
                    string csv = _db.ExportCsv(0, 0, _paths.ExportsDir);
                    var diag = _diagnostics.BuildReport(_settings.GetSnapshot().SamplingIntervalMs);
                    string html = TelemetryDatabase.ExportHtmlReport(csv, _collector.Identity, diag);
                    using var _ = Process.Start("explorer.exe", $"/select,\"{html}\"");
                }
                catch { }
            });
        });
        var folderItem = new ToolStripMenuItem("  Open Data Folder", null, (_, _) =>
        {
            _paths.EnsureDirectories();
            try
            {
                using var _ = Process.Start("explorer.exe", $"\"{_paths.RootDir}\"");
            }
            catch { }
        });

        menu.Items.Add(openItem);
        if (_collector.Identity.CanControlFans)
        {
            var fanSubMenu = new ToolStripMenuItem("  Fan & Cooling Mode") { ForeColor = Color.FromArgb(241, 245, 249) };
            fanSubMenu.DropDown.BackColor = Color.FromArgb(13, 19, 34);
            fanSubMenu.DropDown.ForeColor = Color.FromArgb(241, 245, 249);
            fanSubMenu.DropDownItems.Add(new ToolStripMenuItem("Auto (Plan Default)", null, (_, _) => ApplyQuickFanMode("auto")));
            fanSubMenu.DropDownItems.Add(new ToolStripMenuItem("Quiet Curve", null, (_, _) => ApplyQuickFanMode("silent")));
            fanSubMenu.DropDownItems.Add(new ToolStripMenuItem("Balanced Curve", null, (_, _) => ApplyQuickFanMode("balanced")));
            fanSubMenu.DropDownItems.Add(new ToolStripMenuItem("Performance Curve", null, (_, _) => ApplyQuickFanMode("performance")));
            fanSubMenu.DropDownItems.Add(new ToolStripSeparator());
            fanSubMenu.DropDownItems.Add(new ToolStripMenuItem("Max Boost (100%)", null, (_, _) => ApplyQuickFanMode("cooler_boost")));
            menu.Items.Add(fanSubMenu);
        }
        else
        {
            var powerSubMenu = new ToolStripMenuItem("  Windows Power Plan") { ForeColor = Color.FromArgb(241, 245, 249) };
            powerSubMenu.DropDown.BackColor = Color.FromArgb(13, 19, 34);
            powerSubMenu.DropDown.ForeColor = Color.FromArgb(241, 245, 249);
            powerSubMenu.DropDownItems.Add(new ToolStripMenuItem("Power Saver", null, (_, _) => ApplyQuickWindowsPlan("a1841308-3541-4fab-bc81-f71556f20b4a")));
            powerSubMenu.DropDownItems.Add(new ToolStripMenuItem("Balanced", null, (_, _) => ApplyQuickWindowsPlan("381b4222-f694-41f0-9685-ff5bb260df2e")));
            powerSubMenu.DropDownItems.Add(new ToolStripMenuItem("High Performance", null, (_, _) => ApplyQuickWindowsPlan("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c")));
            menu.Items.Add(powerSubMenu);
        }

        menu.Items.Add(_hudMenuItem);
        menu.Items.Add(hudStudioItem);
        menu.Items.Add(hudUnlockItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_pauseMenuItem);
        menu.Items.Add(gpuStressItem);
        menu.Items.Add(combinedStressItem);
        menu.Items.Add(exportItem);
        menu.Items.Add(folderItem);

        if (!_collector.Identity.IsElevatedAdmin)
        {
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(new ToolStripMenuItem("Restart as Administrator (Full Hardware Sensors)", null, (_, _) => RestartAsAdministrator()));
        }

        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("Exit", null, (_, _) => ExitApplication()));

        _trayIcon = new NotifyIcon
        {
            Icon = _staticAppIcon,
            Visible = true,
            Text = "CrossSpace",
            ContextMenuStrip = menu
        };
        _trayIcon.DoubleClick += (_, _) => ShowDashboardOnUiThread();
        _trayIcon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
                ShowDashboardOnUiThread();
        };

        _settings.SettingsChanged += OnSettingsChanged;

        try
        {
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var (_, recentPts, _) = _db.QueryHistory(nowMs - 360_000L, nowMs, 150);
            if (recentPts.Count > 0)
            {
                lock (_bufferLock)
                {
                    _liveBuffer.AddRange(recentPts.TakeLast(150));
                }
            }
        }
        catch { }

        SampleTick();
        var initSample = _collector.LatestSample;
        if (initSample != null && _collector.Identity.IsMsiHardware)
        {
            string initMode = (_settings.Current.FanMode ?? "auto").ToLowerInvariant();
            bool writeInitToEc = initMode is "manual" or "custom" or "silent" or "balanced" or "performance";
            if (writeInitToEc)
            {
                _ = _collector.FanController.ApplyFromSettings(_settings.Current, initSample.WindowsPowerPlan, initSample.MsiPowerPlan, writeToEc: true);
            }
        }

        if (!startMinimized)
        {
            ShowDashboardOnUiThread();
        }
        else
        {
            _collector.IsDashboardVisible = false;
        }

        var initSettings = _settings.GetSnapshot();
        _currentSamplingIntervalMs = initSettings.SamplingIntervalMs;
        lock (_timerLock)
        {
            _sampleTimer = new System.Threading.Timer(_ => SampleTick(), null, _currentSamplingIntervalMs, _currentSamplingIntervalMs);
        }

        if (initSettings.CheckForUpdatesOnStartup && !_paths.IsPortableMode)
        {
            _ = Task.Run(async () =>
            {
                var upd = await UpdateChecker.CheckLatestAsync(LocalApiServer.GetAppVersionString(), UpdateChecker.DefaultRepoSlug).ConfigureAwait(false);
                if (upd.UpdateAvailable && !_disposed)
                {
                    RunOnUiThread(() =>
                    {
                        if (!_disposed)
                        {
                            _trayIcon.ShowBalloonTip(5000, "CrossSpace Update Available", upd.Message, ToolTipIcon.Info);
                        }
                    });
                }
            });
        }
    }

    private static void RunOnUiThread(Action action)
    {
        var app = System.Windows.Application.Current;
        if (app == null)
            return;
        if (app.Dispatcher.CheckAccess())
        {
            action();
        }
        else
        {
            _ = app.Dispatcher.BeginInvoke(action);
        }
    }

    public void ApplyQuickWindowsPlan(string guid)
    {
        _ = Task.Run(() =>
        {
            _ = PowerPlanTracker.ActivateWindowsScheme(guid);
            SampleTick();
        });
    }

    public void ApplyQuickFanMode(string mode)
    {
        _ = Task.Run(() =>
        {
            var cur = _collector.LatestSample ?? _collector.Collect();
            var cfg = _settings.GetSnapshot();
            string targetMode = (mode ?? "auto").ToLowerInvariant();

            if (!_collector.Identity.CanControlFans)
            {
                _ = PowerPlanTracker.ActivateWindowsScheme("381b4222-f694-41f0-9685-ff5bb260df2e");
                SampleTick();
                return;
            }

            if (_collector.Identity.IsMsiHardware && cfg.SyncFanWithPowerPlan &&
                targetMode is "silent" or "auto" or "balanced" or "performance")
            {
                int mappedScenario = targetMode switch
                {
                    "performance" => 1,
                    "silent" => 3,
                    _ => 2
                };
                _ = PowerPlanTracker.ApplyMsiScenarioBidirectional(mappedScenario, _collector.FanController);
                _ = _collector.FanController.TryReadHardwareEcStatus(out _, out _, out _, out _, out byte ecShift);
                var livePlans = PowerPlanTracker.ReadCurrent(ecShift, isMsiHardware: true);
                var savedRibbon = _settings.Update(s =>
                {
                    s.MsiScenarioMode = livePlans.MsiScenarioId;
                    s.FanMode = "auto";
                });
                _collector.AcknowledgeLocalPowerOrFanChange(livePlans.MsiScenarioId, false, livePlans.WindowsPlan);
                _collector.FanController.SyncPassiveFromExternalChange(
                    "auto",
                    false,
                    livePlans.WindowsPlan,
                    livePlans.MsiScenario,
                    savedRibbon.SyncFanWithPowerPlan,
                    $"CrossSpace <-> MSI Center | {livePlans.MsiScenario}");
                SampleTick();
                return;
            }

            var saved = _settings.Update(s => s.FanMode = targetMode);
            _collector.AcknowledgeLocalPowerOrFanChange(coolerBoost: targetMode == "cooler_boost");
            _ = _collector.FanController.ApplyFromSettings(saved, cur.WindowsPowerPlan, cur.MsiPowerPlan, writeToEc: _collector.Identity.IsMsiHardware);
            SampleTick();
        });
    }

    private void OnSettingsChanged(AppSettings s)
    {
        lock (_timerLock)
        {
            if (_disposed)
                return;
            if (s.SamplingIntervalMs != _currentSamplingIntervalMs)
            {
                _currentSamplingIntervalMs = s.SamplingIntervalMs;
                _sampleTimer?.Change(_currentSamplingIntervalMs, _currentSamplingIntervalMs);
            }
        }

        RunOnUiThread(() =>
        {
            if (_disposed)
                return;
            if (!s.DynamicTrayTempIcon || s.TrayBadgeMode == "logo")
            {
                _lastRenderedTrayTemp = -999;
                _trayIcon.Icon = _staticAppIcon;
            }
            _miniHud?.ApplyConfiguration(s);
        });
    }

    private void SampleTick()
    {
        if (_paused || _disposed)
            return;
        if (_benchmark.Status.Running)
            return;
        if (Interlocked.Exchange(ref _isSampling, 1) == 1)
            return;

        try
        {
            var s = _collector.Collect();
            _db.InsertSample(s, _settings.GetSnapshot().RetentionDays, _collector.Identity.IsMsiHardware);
            Interlocked.Increment(ref _sessionSamplesRecorded);

            lock (_bufferLock)
            {
                _liveBuffer.Add(s);
                if (_liveBuffer.Count > 180)
                    _liveBuffer.RemoveAt(0);
            }

            UpdateTrayAndHud(s);
            CheckThermalAlertsAndAutomation(s);
        }
        catch (Exception ex)
        {
            try
            {
                File.AppendAllText(
                    Path.Combine(_paths.LogsDir, "collector.log"),
                    string.Create(Inv, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} [WARN] {ex.Message}{Environment.NewLine}"));
            }
            catch { }
        }
        finally
        {
            Interlocked.Exchange(ref _isSampling, 0);
        }
    }

    private void UpdateTrayAndHud(TelemetrySample s)
    {
        RunOnUiThread(() =>
        {
            if (_disposed)
                return;
            var cfg = _settings.GetSnapshot();
            try
            {
                _trayIcon.Text = FormatTrayTooltip(s);
                string mode = cfg.TrayBadgeMode ?? "cpu";
                if (cfg.DynamicTrayTempIcon && mode != "logo")
                {
                    double val = (mode == "gpu" && s.GpuTempC > 1) ? s.GpuTempC : s.CpuTempC;
                    int rounded = (int)Math.Round(val);
                    int key = (mode == "gpu" ? 1000 : 0) + rounded;
                    if (key != _lastRenderedTrayTemp)
                    {
                        _lastRenderedTrayTemp = key;
                        var nextIcon = DynamicTrayIconRenderer.CreateTempIcon(val);
                        var prev = _dynamicTempIcon;
                        _dynamicTempIcon = nextIcon;
                        _trayIcon.Icon = nextIcon;
                        prev?.Dispose();
                    }
                }
                else if (_lastRenderedTrayTemp != -999)
                {
                    _lastRenderedTrayTemp = -999;
                    _trayIcon.Icon = _staticAppIcon;
                }
            }
            catch { }

            if (_miniHud == null && cfg.HudAutoShowOnLoad &&
                (s.CpuTempC >= 85.0 || s.GpuTempC >= 78.0 || _benchmark.Status.Running))
            {
                EnsureMiniHudOpen();
            }

            _miniHud?.UpdateSample(s);
            if (_alertBanner != null)
            {
                var fanState = _collector.FanController.BuildStateSnapshot(
                    s.CpuTempC, s.GpuTempC, s.WindowsPowerPlan, s.MsiPowerPlan, cfg.SyncFanWithPowerPlan);
                _alertBanner.UpdateAlertContent(
                    cfg,
                    fanState.IsRestrictedLowFan ? "High Temperature | Restricted Fan Speed" : "Sustained High Temperature Alert",
                    _collector.Identity.CanControlFans
                        ? $"Click Auto to restore normal {s.WindowsPowerPlan} cooling."
                        : "Temperatures remain elevated under sustained load.",
                    s,
                    fanState,
                    playChime: false);
            }
        });
    }

    private void CheckThermalAlertsAndAutomation(TelemetrySample s)
    {
        var cfg = _settings.GetSnapshot();
        var fanState = _collector.FanController.BuildStateSnapshot(
            s.CpuTempC, s.GpuTempC, s.WindowsPowerPlan, s.MsiPowerPlan, cfg.SyncFanWithPowerPlan);

        if (cfg.AutoBalancedOnBattery && !s.AcOnline &&
            !s.WindowsPowerPlan.Equals("Balanced", StringComparison.OrdinalIgnoreCase) &&
            !s.WindowsPowerPlan.Equals("Power Saver", StringComparison.OrdinalIgnoreCase))
        {
            _ = PowerPlanTracker.ActivateWindowsScheme("381b4222-f694-41f0-9685-ff5bb260df2e");
        }

        if (cfg.AutoCoolDownPlanOnCriticalTemp && s.CpuTempC >= cfg.AutoCoolDownTriggerC &&
            !s.WindowsPowerPlan.Equals("Balanced", StringComparison.OrdinalIgnoreCase) &&
            !s.WindowsPowerPlan.Equals("Power Saver", StringComparison.OrdinalIgnoreCase))
        {
            _ = PowerPlanTracker.ActivateWindowsScheme("381b4222-f694-41f0-9685-ff5bb260df2e");
        }

        if (_collector.Identity.CanControlFans && cfg.AutoRestoreFanOnCriticalTemp &&
            fanState.IsRestrictedLowFan && (s.CpuTempC >= 96.0 || (s.GpuTempC > 1 && s.GpuTempC >= 88.0)))
        {
            ApplyQuickFanMode("auto");
            ShowDndThermalAlertOnUiThread(
                "Safety Override Engaged | Restored Auto Fans",
                string.Create(Inv, $"Temperature reached {s.CpuTempC:F1}°C CPU / {s.GpuTempC:F1}°C GPU while fans were restricted. Switched back to {s.WindowsPowerPlan} Auto."),
                playChime: true);
            return;
        }

        if (!cfg.EnableAlerts || DateTime.UtcNow < _alertSnoozeUntilUtc)
            return;

        // Only alert on low fan duty when this hardware actually reports & controls fan RPM
        bool canEvaluateLowFan = _collector.Identity.HasHardwareFanRpm && _collector.Identity.CanControlFans;
        bool lowFanHot = canEvaluateLowFan &&
                         cfg.LowFanWarningEnabled &&
                         (fanState.IsRestrictedLowFan || s.CpuFanDutyPct < 46) &&
                         (s.CpuTempC >= cfg.LowFanAlertCpuC || (s.GpuTempC > 1 && s.GpuTempC >= cfg.LowFanAlertGpuC));

        if (lowFanHot)
        {
            _consecutiveLowFanHeatCount++;
            if (_consecutiveLowFanHeatCount >= 3 && (DateTime.UtcNow - _lastAlertUtc).TotalSeconds >= 90)
            {
                _lastAlertUtc = DateTime.UtcNow;
                string headline = "Getting Hot | Fan Speed Set Too Low";
                string detail = string.Create(
                    Inv,
                    $"Fans are restricted ({fanState.ModeLabel} at {s.CpuFanRpm}/{s.GpuFanRpm} RPM) while temps rose to {s.CpuTempC:F1}°C. Switch directly to {s.WindowsPowerPlan} Auto below.");
                if (cfg.EnableDndOverlayAlert)
                {
                    ShowDndThermalAlertOnUiThread(headline, detail, playChime: true);
                }
                else
                {
                    RunOnUiThread(() =>
                    {
                        if (!_disposed)
                            _trayIcon.ShowBalloonTip(5000, headline, detail, ToolTipIcon.Warning);
                    });
                }
            }
        }
        else
        {
            _consecutiveLowFanHeatCount = 0;
        }

        bool overCritical = s.CpuTempC >= cfg.CpuAlertTempC || (s.GpuTempC > 1 && s.GpuTempC >= cfg.GpuAlertTempC);
        if (overCritical)
        {
            _consecutiveHighTempCount++;
            if (_consecutiveHighTempCount >= 5 && (DateTime.UtcNow - _lastAlertUtc).TotalMinutes >= 3)
            {
                _lastAlertUtc = DateTime.UtcNow;
                string headline = "Sustained High Temperature Warning";
                string detail = _collector.Identity.CanControlFans
                    ? string.Create(Inv, $"CPU {s.CpuTempC:F1}°C | GPU {s.GpuTempC:F1}°C ({s.TopProcess}). Engage Cooler Boost or Auto curve below.")
                    : string.Create(Inv, $"CPU {s.CpuTempC:F1}°C ({s.TopProcess}). Switch Windows to Balanced or inspect airflow.");
                if (cfg.EnableDndOverlayAlert)
                {
                    ShowDndThermalAlertOnUiThread(headline, detail, playChime: true);
                }
                else
                {
                    RunOnUiThread(() =>
                    {
                        if (!_disposed)
                            _trayIcon.ShowBalloonTip(5000, headline, detail, ToolTipIcon.Warning);
                    });
                }
            }
        }
        else
        {
            _consecutiveHighTempCount = 0;
        }
    }

    public void ShowDndThermalAlertOnUiThread(string headline, string detail, bool playChime)
    {
        var app = System.Windows.Application.Current;
        if (app == null)
            return;

        _ = app.Dispatcher.BeginInvoke(() =>
        {
            var cfg = _settings.GetSnapshot();
            var s = _collector.LatestSample ?? _collector.Collect();
            var fanState = _collector.FanController.BuildStateSnapshot(
                s.CpuTempC, s.GpuTempC, s.WindowsPowerPlan, s.MsiPowerPlan, cfg.SyncFanWithPowerPlan);

            if (_alertBanner == null)
            {
                _alertBanner = new ThermalAlertBannerWindow(
                    cfg,
                    _collector.Identity.CanControlFans,
                    onSwitchToPlanAuto: () => ApplyQuickFanMode("auto"),
                    onEngageCoolerBoost: () => ApplyQuickFanMode("cooler_boost"),
                    onSnoozeTenMinutes: () => { _alertSnoozeUntilUtc = DateTime.UtcNow.AddMinutes(10); },
                    onOpenFanStudio: () => OpenDashboardToView("fans"));
                _alertBanner.Closed += (_, _) => _alertBanner = null;
                _alertBanner.UpdateAlertContent(cfg, headline, detail, s, fanState, playChime);
                _alertBanner.Show();
            }
            else
            {
                _alertBanner.UpdateAlertContent(cfg, headline, detail, s, fanState, playChime);
            }
        });
    }

    public void CloseAlertBannerOnUiThread()
    {
        var app = System.Windows.Application.Current;
        if (app == null)
            return;

        if (app.Dispatcher.CheckAccess())
        {
            _alertBanner?.Close();
            _alertBanner = null;
        }
        else
        {
            app.Dispatcher.Invoke(() =>
            {
                _alertBanner?.Close();
                _alertBanner = null;
            });
        }
    }

    public void OpenDashboardToView(string viewName)
    {
        ShowDashboardOnUiThread();
        var app = System.Windows.Application.Current;
        if (app == null)
            return;
        _ = Task.Run(async () =>
        {
            await Task.Delay(350).ConfigureAwait(false);
            await await app.Dispatcher.InvokeAsync(async () =>
            {
                if (_window != null)
                {
                    string safeView = JsonSerializer.Serialize(viewName ?? "overview");
                    _ = await _window.ExecuteScriptSafeAsync($"if(window.__switchAppView) window.__switchAppView({safeView});").ConfigureAwait(true);
                }
            });
        });
    }

    private static string FormatTrayTooltip(TelemetrySample s)
    {
        var parts = new List<string>
        {
            "CrossSpace",
            string.Create(Inv, $"CPU {s.CpuTempC:F0}°C")
        };
        if (s.GpuTempC > 1)
        {
            parts.Add(string.Create(Inv, $"GPU {s.GpuTempC:F0}°C"));
        }
        else if (string.Equals(s.GpuPState, "D3 Sleep", StringComparison.OrdinalIgnoreCase))
        {
            parts.Add("GPU D3");
        }
        if (s.CpuFanRpm > 0)
        {
            parts.Add(string.Create(Inv, $"{s.CpuFanRpm} RPM"));
        }

        string txt = string.Join(" | ", parts);
        return txt.Length > 63 ? txt[..63] : txt;
    }

    private List<TelemetrySample> GetLiveBufferSnapshot()
    {
        lock (_bufferLock)
        {
            return _liveBuffer.ToList();
        }
    }

    private void SetPaused(bool paused)
    {
        _paused = paused;
        if (System.Windows.Application.Current != null)
        {
            _ = System.Windows.Application.Current.Dispatcher.BeginInvoke(() =>
            {
                _pauseMenuItem.Text = _paused ? "  Resume Telemetry Logging" : "  Pause Telemetry Logging";
            });
        }
    }

    public void EnsureMiniHudOpen()
    {
        if (_miniHud != null)
        {
            _miniHud.Show();
            _miniHud.ApplyPosition();
            _miniHud.EnsureTopmost();
            return;
        }
        _miniHud = new MiniHudWindow(
            _settings.GetSnapshot(),
            _collector.Identity.CanControlFans,
            onQuickFanMode: ApplyQuickFanMode,
            onQuickPowerPlan: ApplyQuickWindowsPlan,
            onPurgeRam: () => _ = Task.Run(() => { _ = MemoryOptimizer.OptimizeNow(); SampleTick(); }),
            onOpenStudio: () => OpenDashboardToView("overlay"),
            mutateAndSaveSettings: mut =>
            {
                _ = _settings.Update(mut);
            });
        _miniHud.Closed += (_, _) => _miniHud = null;
        if (_collector.LatestSample != null)
        {
            _miniHud.UpdateSample(_collector.LatestSample);
        }
        _miniHud.Show();
        _miniHud.ApplyPosition();
        _miniHud.EnsureTopmost();
    }

    public void ToggleMiniHudOnUiThread()
    {
        var app = System.Windows.Application.Current;
        if (app == null)
            return;

        if (app.Dispatcher.CheckAccess())
            ToggleMiniHudCore();
        else
            app.Dispatcher.Invoke(ToggleMiniHudCore);
    }

    private void ToggleMiniHudCore()
    {
        if (_miniHud == null)
        {
            EnsureMiniHudOpen();
        }
        else
        {
            _miniHud.Close();
            _miniHud = null;
        }
    }

    public void ShowDashboardOnUiThread()
    {
        var app = System.Windows.Application.Current;
        if (app == null)
            return;

        _ = app.Dispatcher.BeginInvoke(() =>
        {
            if (_window == null)
            {
                _window = new DashboardWindow(
                    _apiRouter,
                    _appBaseDir,
                    _paths,
                    () => _settings.GetSnapshot().MinimizeToTrayOnClose,
                    OnMinimizedToTray,
                    visible => _collector.IsDashboardVisible = visible);
                _collector.IsDashboardVisible = true;
                _window.Closed += (_, _) =>
                {
                    _window = null;
                    _collector.IsDashboardVisible = false;
                };
                app.MainWindow = _window;
                _window.ShowInTaskbar = true;
                _window.Show();
                _ = _window.Activate();
            }
            else
            {
                _window.ResumeFromBackground();
                _collector.IsDashboardVisible = true;
                _window.ShowInTaskbar = true;
                _window.Show();
                if (_window.WindowState == System.Windows.WindowState.Minimized)
                {
                    _window.WindowState = System.Windows.WindowState.Normal;
                }
                _ = _window.Activate();
                _window.Topmost = true;
                _window.Topmost = false;
                _ = _window.Focus();
            }
        });
    }

    private void OnMinimizedToTray()
    {
        if (!_shownTrayHintOnce && !_paths.IsPortableMode)
        {
            _shownTrayHintOnce = true;
            _trayIcon.ShowBalloonTip(
                2200,
                "CrossSpace Running in System Tray",
                "Continuous hardware logging and priority thermal protection remain active.",
                ToolTipIcon.Info);
        }
    }

    private void RestartAsAdministrator()
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = _exePath,
                Arguments = "--restarting",
                UseShellExecute = true,
                Verb = "runas",
                WorkingDirectory = Path.GetDirectoryName(_exePath) ?? _appBaseDir
            };
            var started = Process.Start(psi);
            if (started != null)
            {
                ExitApplication();
            }
        }
        catch { }
    }

    public void ExitApplication()
    {
        _benchmark.Cancel();
        var app = System.Windows.Application.Current;
        if (app == null)
        {
            Dispose();
            Environment.Exit(0);
            return;
        }

        _ = app.Dispatcher.BeginInvoke(() =>
        {
            _alertBanner?.Close();
            _miniHud?.Close();
            if (_window != null)
            {
                _window.AllowTrueClose = true;
                _window.Close();
            }
            Dispose();
            app.Shutdown();
        });
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _settings.SettingsChanged -= OnSettingsChanged;
        _benchmark.Cancel();

        lock (_timerLock)
        {
            _sampleTimer?.Dispose();
            _sampleTimer = null;
        }

        var waitSw = Stopwatch.StartNew();
        while (Volatile.Read(ref _isSampling) != 0 && waitSw.ElapsedMilliseconds < 500)
        {
            Thread.Sleep(15);
        }

        _benchmark.Dispose();
        try
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
        }
        catch { }
        try
        {
            _trayMenu.Dispose();
            _openItemFont.Dispose();
        }
        catch { }
        _dynamicTempIcon?.Dispose();
        _staticAppIcon.Dispose();
        _apiRouter.Dispose();
        _collector.Dispose();
        _db.Dispose();
        try
        {
            string instFile = Path.Combine(_paths.DataDir, "active_instance.json");
            if (File.Exists(instFile))
                File.Delete(instFile);
        }
        catch { }
    }

    private sealed class CrossSpaceDarkMenuColorTable : ProfessionalColorTable
    {
        public override Color MenuBorder => Color.FromArgb(40, 56, 189, 248);
        public override Color MenuItemBorder => Color.FromArgb(80, 56, 189, 248);
        public override Color MenuItemSelected => Color.FromArgb(26, 40, 68);
        public override Color MenuStripGradientBegin => Color.FromArgb(13, 19, 34);
        public override Color MenuStripGradientEnd => Color.FromArgb(13, 19, 34);
        public override Color ToolStripDropDownBackground => Color.FromArgb(13, 19, 34);
        public override Color SeparatorDark => Color.FromArgb(30, 41, 59);
    }
}
