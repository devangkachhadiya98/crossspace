using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Windows;
using CrossSpace.App.Services;
using CrossSpace.App.UI;

namespace CrossSpace.App;

public static class Program
{
    private const string MutexName = @"Local\CrossSpace_SingleInstance_v1";
    private const string ShowEventName = @"Local\CrossSpace_ShowEvent_v1";
    private const string StopEventName = @"Local\CrossSpace_StopEvent_v1";

    [DllImport("user32.dll")]
    private static extern IntPtr GetThreadDesktop(uint dwThreadId);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetUserObjectInformation(IntPtr hObj, int nIndex, StringBuilder pvInfo, int nLength, out int lpnLengthNeeded);

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_POWER_THROTTLING_STATE
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessInformation(IntPtr hProcess, int ProcessInformationClass, ref PROCESS_POWER_THROTTLING_STATE ProcessInformation, int ProcessInformationSize);

    private static void DisableWindowsBackgroundEcoThrottling()
    {
        try
        {
            var state = new PROCESS_POWER_THROTTLING_STATE
            {
                Version = 1,
                ControlMask = 0x1 | 0x4,
                StateMask = 0
            };
            _ = SetProcessInformation(Process.GetCurrentProcess().Handle, 4, ref state, Marshal.SizeOf<PROCESS_POWER_THROTTLING_STATE>());
        }
        catch { }
    }

    public static string GetCurrentDesktopName()
    {
        try
        {
            IntPtr hDesk = GetThreadDesktop(GetCurrentThreadId());
            var sb = new StringBuilder(256);
            if (GetUserObjectInformation(hDesk, 2, sb, 256, out _) && sb.Length > 0)
            {
                return sb.ToString();
            }
        }
        catch { }
        return "Default";
    }

    [STAThread]
    public static int Main(string[] args)
    {
        string exePath = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName ?? "";
        string baseDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        string appBaseDir = baseDir;
        string? probe = baseDir;
        for (int depth = 0; depth < 6 && !string.IsNullOrEmpty(probe); depth++)
        {
            if (Directory.Exists(Path.Combine(probe, "WebUI")))
            {
                appBaseDir = probe;
                break;
            }
            probe = Directory.GetParent(probe)?.FullName;
        }

        string? cliDataDir = ReadArgValue(args, "--data-dir=");
        string? captureDir = ReadArgValue(args, "--capture-dir=");
        bool smokeTest = args.Any(a => a.Equals("--smoke-test", StringComparison.OrdinalIgnoreCase));
        bool startMinimized = args.Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase) || a.Equals("--silent-tray", StringComparison.OrdinalIgnoreCase));
        bool requestStop = args.Any(a => a.Equals("--stop", StringComparison.OrdinalIgnoreCase));
        bool isRestarting = args.Any(a => a.Equals("--restarting", StringComparison.OrdinalIgnoreCase));
        bool fromTask = args.Any(a => a.Equals("--from-task", StringComparison.OrdinalIgnoreCase));
        bool installAdmin = args.Any(a => a.Equals("--install-admin", StringComparison.OrdinalIgnoreCase));
        bool noAutoElevate = args.Any(a => a.Equals("--no-auto-elevate", StringComparison.OrdinalIgnoreCase));

        bool isAutomatedMode = smokeTest || !string.IsNullOrWhiteSpace(captureDir);
        string? tempSmokeRoot = null;
        if (smokeTest && string.IsNullOrWhiteSpace(cliDataDir))
        {
            tempSmokeRoot = Path.Combine(Path.GetTempPath(), $"crossspace-smoke-{Guid.NewGuid():N}");
            cliDataDir = tempSmokeRoot;
        }

        var paths = CrossSpacePaths.Resolve(appBaseDir, cliDataDir);
        paths.EnsureDirectories();

        if (args.Any(a => a.Equals("--build-icon", StringComparison.OrdinalIgnoreCase)))
        {
            CrossSpaceIconBuilder.GenerateMultiSizeIcon(Path.Combine(appBaseDir, "Assets", "crossspace.ico"));
            CrossSpaceIconBuilder.RefreshWindowsShellIconCache();
            return 0;
        }

        if (requestStop)
        {
            SignalKernelEvent(StopEventName);
            return 0;
        }

        DisableWindowsBackgroundEcoThrottling();

        AppDomain.CurrentDomain.UnhandledException += (_, e) => LogFatal(paths.LogsDir, "AppDomain", e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            LogFatal(paths.LogsDir, "UnobservedTask", e.Exception);
            e.SetObserved();
        };

        string currentDesktop = GetCurrentDesktopName();
        bool isAdminNow = AdminTaskScheduler.IsProcessElevated();

        if (!isAdminNow && !isAutomatedMode && !noAutoElevate)
        {
            if (!fromTask && AdminTaskScheduler.IsLauncherRegisteredForPath(exePath) && AdminTaskScheduler.TryLaunchViaScheduledTask())
            {
                return 0;
            }

            if (installAdmin)
            {
                try
                {
                    string passArgs = startMinimized ? "--install-admin --restarting --minimized" : "--install-admin --restarting";
                    using var started = Process.Start(new ProcessStartInfo
                    {
                        FileName = exePath,
                        Arguments = passArgs,
                        UseShellExecute = true,
                        Verb = "runas",
                        WorkingDirectory = Path.GetDirectoryName(exePath) ?? appBaseDir
                    });
                    if (started != null)
                        return 0;
                }
                catch { }
            }
        }

        if (isAdminNow && !isAutomatedMode && !paths.IsPortableMode)
        {
            bool enableAutostart = false;
            if (File.Exists(paths.SettingsPath))
            {
                try
                {
                    using var sDoc = JsonDocument.Parse(File.ReadAllText(paths.SettingsPath));
                    if (sDoc.RootElement.TryGetProperty("StartWithWindows", out var swProp)
                        && swProp.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    {
                        enableAutostart = swProp.GetBoolean();
                    }
                }
                catch { }
            }
            _ = AdminTaskScheduler.EnsureTasksInstalledWhenAdmin(exePath, Path.GetDirectoryName(exePath) ?? appBaseDir, enableAutostart);
        }

        string effectiveMutex = isAutomatedMode ? $@"Local\CrossSpace_Test_{Guid.NewGuid():N}" : MutexName;
        using var mutex = CreateCrossIntegrityMutex(effectiveMutex, out bool ownsMutex);
        if (!isAutomatedMode && !ownsMutex)
        {
            var (existingDesktop, existingIsAdmin) = ReadExistingInstanceInfo(paths.DataDir);
            if (isRestarting || (isAdminNow && !existingIsAdmin) || !string.Equals(existingDesktop, currentDesktop, StringComparison.OrdinalIgnoreCase))
            {
                SignalKernelEvent(StopEventName);
                try
                {
                    ownsMutex = mutex.WaitOne(TimeSpan.FromSeconds(8));
                }
                catch (AbandonedMutexException) { ownsMutex = true; }
            }

            if (!ownsMutex)
            {
                SignalKernelEvent(ShowEventName);
                return 0;
            }
        }

        using var showEvent = CreateCrossIntegrityEvent(isAutomatedMode ? $@"Local\CrossSpace_Show_{Guid.NewGuid():N}" : ShowEventName);
        using var stopEvent = CreateCrossIntegrityEvent(isAutomatedMode ? $@"Local\CrossSpace_Stop_{Guid.NewGuid():N}" : StopEventName);
        using var ipcCts = new CancellationTokenSource();

        int exitCode = 0;
        Task? ipcTask = null;

        try
        {
            System.Windows.Forms.Application.EnableVisualStyles();
            System.Windows.Forms.Application.SetCompatibleTextRenderingDefault(false);

            var wpfApp = new System.Windows.Application
            {
                ShutdownMode = ShutdownMode.OnExplicitShutdown
            };
            wpfApp.DispatcherUnhandledException += (_, e) =>
            {
                LogFatal(paths.LogsDir, "Dispatcher", e.Exception);
                e.Handled = true;
            };

            using var trayCtx = new TrayApplicationContext(paths, appBaseDir, exePath, currentDesktop, startMinimized);

            if (smokeTest)
            {
                _ = Task.Run(async () =>
                {
                    Volatile.Write(ref exitCode, await RunSmokeVerificationAsync(wpfApp, trayCtx, paths).ConfigureAwait(false));
                    trayCtx.ExitApplication();
                });
            }
            else if (!string.IsNullOrWhiteSpace(captureDir))
            {
                _ = Task.Run(async () =>
                {
                    Volatile.Write(ref exitCode, await RunScreenshotCaptureAsync(wpfApp, trayCtx, captureDir!).ConfigureAwait(false));
                    trayCtx.ExitApplication();
                });
            }

            ipcTask = Task.Run(() =>
            {
                WaitHandle[] handles = { showEvent, stopEvent, ipcCts.Token.WaitHandle };
                while (!ipcCts.IsCancellationRequested)
                {
                    int idx = WaitHandle.WaitAny(handles);
                    if (idx == 0)
                        trayCtx.ShowDashboardOnUiThread();
                    else if (idx == 1)
                    {
                        trayCtx.ExitApplication();
                        break;
                    }
                    else
                        break;
                }
            });

            _ = wpfApp.Run();
        }
        finally
        {
            ipcCts.Cancel();
            if (ipcTask != null)
            {
                try
                {
                    ipcTask.Wait(1500);
                }
                catch { }
            }
            if (ownsMutex)
            {
                try
                {
                    mutex.ReleaseMutex();
                }
                catch { }
            }
            if (!string.IsNullOrWhiteSpace(tempSmokeRoot) && Directory.Exists(tempSmokeRoot))
            {
                try
                {
                    Directory.Delete(tempSmokeRoot, true);
                }
                catch { }
            }
        }

        return Volatile.Read(ref exitCode);
    }

    private static async Task<int> RunSmokeVerificationAsync(
        System.Windows.Application wpfApp,
        TrayApplicationContext trayCtx,
        CrossSpacePaths paths)
    {
        string smokeErrorFile = Path.Combine(Path.GetTempPath(), "CrossSpace_LastSmokeError.txt");
        static JsonDocument ExpectStatus(TrayApplicationContext ctx, string method, string endpoint, string body, int expectedStatus)
        {
            var (st, json) = ctx.ApiRouter.HandleInMemoryApi(method, endpoint, body);
            if (st != expectedStatus)
                throw new InvalidOperationException($"{method} {endpoint} returned {st} (expected {expectedStatus}): {json}");
            return JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
        }

        try
        {
            for (int i = 0; i < 60; i++)
            {
                await Task.Delay(200).ConfigureAwait(false);
                if (trayCtx.ActiveWindow?.IsWebViewReady == true)
                    break;
                if (!string.IsNullOrEmpty(trayCtx.ActiveWindow?.WebViewInitError))
                {
                    LogFatal(paths.LogsDir, "SmokeTest", new InvalidOperationException(trayCtx.ActiveWindow.WebViewInitError));
                    File.WriteAllText(smokeErrorFile, $"WebViewInitError: {trayCtx.ActiveWindow.WebViewInitError}");
                    return 2;
                }
            }

            if (trayCtx.ActiveWindow?.IsWebViewReady != true)
            {
                LogFatal(paths.LogsDir, "SmokeTest", new TimeoutException("WebView2 failed to initialize within timeout."));
                File.WriteAllText(smokeErrorFile, "WebView2 failed to initialize within timeout.");
                return 3;
            }

            await Task.Delay(1500).ConfigureAwait(false);

            // 1. Verify GET API endpoints (200) and live telemetry sanity
            using (var verDoc = ExpectStatus(trayCtx, "GET", "/api/version", "", 200))
            {
                var verStr = verDoc.RootElement.GetProperty("version").GetString();
                if (string.IsNullOrWhiteSpace(verStr))
                    throw new InvalidOperationException("/api/version returned empty version.");
                if (!verDoc.RootElement.GetProperty("offlineByDefault").GetBoolean())
                    throw new InvalidOperationException("/api/version offlineByDefault should be true.");
            }

            using (var liveDoc = ExpectStatus(trayCtx, "GET", "/api/live", "", 200))
            {
                var root = liveDoc.RootElement;
                string? cpuName = root.GetProperty("identity").GetProperty("cpuName").GetString();
                if (string.IsNullOrWhiteSpace(cpuName))
                    throw new InvalidOperationException("/api/live identity.cpuName is empty.");

                var cur = root.GetProperty("current");
                double cpuTemp = cur.GetProperty("cpuTempC").GetDouble();
                double ramTotal = cur.GetProperty("ramTotalGb").GetDouble();
                double gpuPower = cur.GetProperty("gpuPowerW").GetDouble();
                if (cpuTemp <= 5 || cpuTemp >= 115)
                    throw new InvalidOperationException($"/api/live cpuTempC out of range: {cpuTemp}");
                if (ramTotal <= 0)
                    throw new InvalidOperationException($"/api/live ramTotalGb invalid: {ramTotal}");
                if (gpuPower < 0 || gpuPower >= 500)
                    throw new InvalidOperationException($"/api/live gpuPowerW out of range: {gpuPower}");
                if (root.GetProperty("windowsSchemes").GetArrayLength() == 0)
                    throw new InvalidOperationException("/api/live windowsSchemes is empty.");
            }

            using (ExpectStatus(trayCtx, "GET", "/api/diagnostics", "", 200))
            {
            }
            using (var sensDoc = ExpectStatus(trayCtx, "GET", "/api/sensors", "", 200))
            {
                if (sensDoc.RootElement.GetProperty("sensors").GetArrayLength() < 8)
                    throw new InvalidOperationException("/api/sensors returned fewer than 8 sensors.");
            }
            using (ExpectStatus(trayCtx, "GET", "/api/history", "", 200))
            {
            }
            using (ExpectStatus(trayCtx, "GET", "/api/settings", "", 200))
            {
            }
            using (ExpectStatus(trayCtx, "GET", "/api/compare?fromA=0&toA=1000&labelA=A&fromB=1000&toB=2000&labelB=B", "", 200))
            {
            }

            // 2. Verify HTTP method enforcement (405), validation (400), and 404
            foreach (string mutPath in new[] { "/api/shutdown", "/api/db/clear-events", "/api/export", "/api/stress/start", "/api/updates/open" })
            {
                using (ExpectStatus(trayCtx, "GET", mutPath, "", 405))
                {
                }
            }
            using (ExpectStatus(trayCtx, "POST", "/api/stress/start", "{bad", 400))
            {
            }
            using (ExpectStatus(trayCtx, "POST", "/api/updates/open", "{\"url\":\"https://evil.example/x\"}", 400))
            {
            }
            using (ExpectStatus(trayCtx, "POST", "/api/settings", "", 400))
            {
            }
            using (ExpectStatus(trayCtx, "GET", "/api/nonexistent", "", 404))
            {
            }

            // 3. Verify mutating POST endpoints round-trip cleanly inside isolated temp dir
            var settingsSnap = trayCtx.Settings.GetSnapshot();
            string origUnit = settingsSnap.TempUnit;
            string toggleBody = JsonSerializer.Serialize(settingsSnap, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
            using (var setFNode = JsonDocument.Parse(toggleBody))
            {
                var dictF = JsonSerializer.Deserialize<Dictionary<string, object?>>(toggleBody)!;
                dictF["tempUnit"] = "F";
                using (var resF = ExpectStatus(trayCtx, "POST", "/api/settings", JsonSerializer.Serialize(dictF), 200))
                {
                    if (resF.RootElement.GetProperty("tempUnit").GetString() != "F")
                        throw new InvalidOperationException("POST /api/settings did not persist tempUnit=F.");
                }
                dictF["tempUnit"] = origUnit;
                using (var resC = ExpectStatus(trayCtx, "POST", "/api/settings", JsonSerializer.Serialize(dictF), 200))
                {
                    if (resC.RootElement.GetProperty("tempUnit").GetString() != origUnit)
                        throw new InvalidOperationException("POST /api/settings did not restore tempUnit.");
                }
            }

            using (var p1 = ExpectStatus(trayCtx, "POST", "/api/pause", "{\"paused\":true}", 200))
            {
                if (!p1.RootElement.GetProperty("paused").GetBoolean())
                    throw new InvalidOperationException("POST /api/pause true failed.");
            }
            using (var p2 = ExpectStatus(trayCtx, "POST", "/api/pause", "{\"paused\":false}", 200))
            {
                if (p2.RootElement.GetProperty("paused").GetBoolean())
                    throw new InvalidOperationException("POST /api/pause false failed.");
            }

            using (var sr = ExpectStatus(trayCtx, "POST", "/api/sensors/reset", "{}", 200))
            {
                if (!sr.RootElement.GetProperty("ok").GetBoolean())
                    throw new InvalidOperationException("POST /api/sensors/reset failed.");
            }

            using (ExpectStatus(trayCtx, "POST", "/api/sessions/start", "{\"name\":\"SmokeSession\",\"notes\":\"verify\"}", 200))
            {
            }
            using (ExpectStatus(trayCtx, "POST", "/api/sessions/stop", "{}", 200))
            {
            }
            using (ExpectStatus(trayCtx, "POST", "/api/db/vacuum", "{}", 200))
            {
            }
            using (ExpectStatus(trayCtx, "POST", "/api/db/clear-events", "{}", 200))
            {
            }

            using (var expDoc = ExpectStatus(trayCtx, "POST", "/api/export?open=0", "{}", 200))
            {
                foreach (string prop in new[] { "csvPath", "jsonReportPath", "htmlReportPath" })
                {
                    string? fPath = expDoc.RootElement.GetProperty(prop).GetString();
                    if (string.IsNullOrWhiteSpace(fPath) || !File.Exists(fPath) || new FileInfo(fPath).Length == 0)
                        throw new InvalidOperationException($"Export file {prop} missing or empty: {fPath}");
                }
            }

            using (ExpectStatus(trayCtx, "POST", "/api/alerts/test", "{}", 200))
            {
            }
            await Task.Delay(350).ConfigureAwait(false);
            bool alertOpened = await wpfApp.Dispatcher.InvokeAsync(() => trayCtx.ActiveAlertBanner != null);
            if (!alertOpened)
                throw new InvalidOperationException("ThermalAlertBannerWindow failed to open on /api/alerts/test.");
            trayCtx.CloseAlertBannerOnUiThread();
            await Task.Delay(120).ConfigureAwait(false);
            bool alertClosed = await wpfApp.Dispatcher.InvokeAsync(() => trayCtx.ActiveAlertBanner == null);
            if (!alertClosed)
                throw new InvalidOperationException("ThermalAlertBannerWindow failed to close cleanly.");

            using (var stStart = ExpectStatus(trayCtx, "POST", "/api/stress/start", "{\"mode\":\"cpu_single_ram\",\"durationSec\":5,\"intensityPct\":50,\"autoCoolerBoost\":false}", 200))
            {
                if (!stStart.RootElement.GetProperty("started").GetBoolean())
                    throw new InvalidOperationException("POST /api/stress/start did not start.");
            }
            await Task.Delay(1000).ConfigureAwait(false);
            using (ExpectStatus(trayCtx, "POST", "/api/stress/cancel", "{}", 200))
            {
            }
            bool stressStopped = false;
            for (int i = 0; i < 40; i++)
            {
                await Task.Delay(100).ConfigureAwait(false);
                using var checkLive = ExpectStatus(trayCtx, "GET", "/api/live", "", 200);
                if (!checkLive.RootElement.GetProperty("benchmark").GetProperty("running").GetBoolean())
                {
                    stressStopped = true;
                    break;
                }
            }
            if (!stressStopped)
                throw new InvalidOperationException("Stress test did not stop within 4s after cancel.");

            // 4. Verify WebView2 frontend DOM across all 8 views, themes, specs modal, and zero JS errors
            async Task EvalJsAsync(string js)
            {
                _ = await await wpfApp.Dispatcher.InvokeAsync(() => trayCtx.ActiveWindow!.ExecuteScriptSafeAsync(js));
            }

            await EvalJsAsync("(() => { const w = document.getElementById('setupWizardModal'); if (w) w.classList.add('hidden'); })()").ConfigureAwait(false);
            foreach (string view in new[] { "overview", "fans", "graphs", "stress", "diagnostics", "sensors", "overlay", "settings" })
            {
                await EvalJsAsync($"if (window.__switchAppView) window.__switchAppView('{view}');").ConfigureAwait(false);
                await Task.Delay(220).ConfigureAwait(false);
            }

            // Verify theme switching (daylight -> obsidian)
            await EvalJsAsync("document.querySelector('#themeSwatches .theme-card[data-theme-pick=\"daylight\"]')?.click();").ConfigureAwait(false);
            await Task.Delay(150).ConfigureAwait(false);
            await EvalJsAsync("document.querySelector('#themeSwatches .theme-card[data-theme-pick=\"obsidian\"]')?.click();").ConfigureAwait(false);
            await Task.Delay(150).ConfigureAwait(false);

            // Verify specs modal opens and populates, then closes
            await EvalJsAsync("document.getElementById('btnOpenSpecsModal')?.click();").ConfigureAwait(false);
            await Task.Delay(120).ConfigureAwait(false);
            string specsCountRaw = await await wpfApp.Dispatcher.InvokeAsync(() =>
                trayCtx.ActiveWindow!.ExecuteScriptSafeAsync("document.querySelectorAll('#specsModalGrid .spec-pod').length"));
            int specsCount = int.TryParse(specsCountRaw, out var sc) ? sc : 0;
            if (specsCount < 3)
                throw new InvalidOperationException($"Specs modal populated too few pods: {specsCountRaw}");
            await EvalJsAsync("document.getElementById('btnCloseSpecsModal')?.click();").ConfigureAwait(false);

            await EvalJsAsync("if (window.__switchAppView) window.__switchAppView('overview');").ConfigureAwait(false);
            await Task.Delay(180).ConfigureAwait(false);

            string domReport = await await wpfApp.Dispatcher.InvokeAsync(async () =>
            {
                var win = trayCtx.ActiveWindow!;
                return await win.ExecuteScriptSafeAsync(@"
                    (() => {
                        const errs = Array.from(new Set((window.__jsErrors || []).concat(window.__crossspaceErrors || [])));
                        return JSON.stringify({
                            title: document.title,
                            cpuText: document.getElementById('ovCpuTemp')?.textContent?.trim() || '',
                            sensorRows: document.querySelectorAll('#allSensorsBody tr').length,
                            jsErrors: errs
                        });
                    })()").ConfigureAwait(true);
            });

            string unescaped = JsonSerializer.Deserialize<string>(domReport) ?? "{}";
            using var doc = JsonDocument.Parse(unescaped);
            if (!string.Equals(doc.RootElement.GetProperty("title").GetString(), "CrossSpace", StringComparison.Ordinal))
                throw new InvalidOperationException($"Unexpected document title: {unescaped}");
            if (doc.RootElement.GetProperty("sensorRows").GetInt32() <= 5)
                throw new InvalidOperationException($"Too few sensor rows rendered: {unescaped}");
            if (doc.RootElement.GetProperty("jsErrors").GetArrayLength() > 0)
                throw new InvalidOperationException($"Frontend JS errors detected: {unescaped}");

            // 5. Verify MiniHud across all 4 layouts
            await wpfApp.Dispatcher.InvokeAsync(() => trayCtx.ToggleMiniHudOnUiThread());
            await Task.Delay(250).ConfigureAwait(false);
            foreach (string layout in new[] { "hex", "compact", "blade", "expanded" })
            {
                _ = trayCtx.Settings.Update(s => s.HudLayout = layout);
                await Task.Delay(120).ConfigureAwait(false);
            }
            await wpfApp.Dispatcher.InvokeAsync(() => trayCtx.ToggleMiniHudOnUiThread());

            // 6. Verify zero logged errors in fatal.log / collector.log
            foreach (string logName in new[] { "fatal.log", "collector.log" })
            {
                string logPath = Path.Combine(paths.LogsDir, logName);
                if (File.Exists(logPath) && new FileInfo(logPath).Length > 0)
                    throw new InvalidOperationException($"Non-empty {logName}: {File.ReadAllText(logPath)}");
            }

            if (File.Exists(smokeErrorFile))
            {
                try
                {
                    File.Delete(smokeErrorFile);
                }
                catch { }
            }
            return 0;
        }
        catch (Exception ex)
        {
            LogFatal(paths.LogsDir, "SmokeTest", ex);
            try
            {
                File.WriteAllText(smokeErrorFile, ex.ToString());
            }
            catch { }
            return 1;
        }
    }

    private static async Task<int> RunScreenshotCaptureAsync(
        System.Windows.Application wpfApp,
        TrayApplicationContext trayCtx,
        string captureDir)
    {
        try
        {
            for (int i = 0; i < 60; i++)
            {
                await Task.Delay(200).ConfigureAwait(false);
                if (trayCtx.ActiveWindow?.IsWebViewReady == true)
                    break;
            }

            if (trayCtx.ActiveWindow?.IsWebViewReady != true)
            {
                return 3;
            }

            Directory.CreateDirectory(captureDir);
            await Task.Delay(2000).ConfigureAwait(false);

            async Task CaptureStepAsync(string jsPrep, int waitMs, string filename)
            {
                await await wpfApp.Dispatcher.InvokeAsync(async () =>
                {
                    var win = trayCtx.ActiveWindow!;
                    _ = await win.ExecuteScriptSafeAsync(jsPrep).ConfigureAwait(true);
                });
                await Task.Delay(waitMs).ConfigureAwait(false);
                await await wpfApp.Dispatcher.InvokeAsync(async () =>
                {
                    await trayCtx.ActiveWindow!.CapturePngAsync(Path.Combine(captureDir, filename)).ConfigureAwait(true);
                });
            }

            const string hideWizard = "document.getElementById('setupWizardModal')?.classList.add('hidden');";

            await CaptureStepAsync($"{hideWizard} window.__switchAppView('overview'); document.querySelector('[data-ovrange=\"3600000\"]')?.click();", 900, "hero-showcase.png");
            await CaptureStepAsync("window.__switchAppView('fans');", 700, "cooling-studio.png");
            await CaptureStepAsync("window.__switchAppView('graphs'); document.querySelector('#rangePresets [data-range=\"3600000\"]')?.click();", 1100, "graphs.png");
            await CaptureStepAsync("window.__switchAppView('stress');", 700, "stress-lab.png");
            await CaptureStepAsync("window.__switchAppView('diagnostics');", 800, "diagnostics.png");
            await CaptureStepAsync("window.__switchAppView('overview'); document.documentElement.setAttribute('data-theme','daylight');", 800, "home-light.png");

            return 0;
        }
        catch
        {
            return 1;
        }
    }

    private static string? ReadArgValue(string[] args, string prefix)
    {
        foreach (string a in args)
        {
            if (a.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return a[prefix.Length..].Trim().Trim('"');
            }
        }
        return null;
    }

    private static Mutex CreateCrossIntegrityMutex(string name, out bool createdNew)
    {
        try
        {
            var sec = new MutexSecurity();
            var authUsers = new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null);
            sec.AddAccessRule(new MutexAccessRule(authUsers, MutexRights.FullControl, AccessControlType.Allow));
            return MutexAcl.Create(true, name, out createdNew, sec);
        }
        catch
        {
            return new Mutex(true, name, out createdNew);
        }
    }

    private static EventWaitHandle CreateCrossIntegrityEvent(string name)
    {
        try
        {
            var sec = new EventWaitHandleSecurity();
            var authUsers = new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null);
            sec.AddAccessRule(new EventWaitHandleAccessRule(authUsers, EventWaitHandleRights.FullControl, AccessControlType.Allow));
            return EventWaitHandleAcl.Create(false, EventResetMode.AutoReset, name, out _, sec);
        }
        catch
        {
            return new EventWaitHandle(false, EventResetMode.AutoReset, name);
        }
    }

    private static void SignalKernelEvent(string eventName)
    {
        try
        {
            using var ev = EventWaitHandle.OpenExisting(eventName);
            _ = ev.Set();
        }
        catch { }
    }

    private static (string Desktop, bool IsAdmin) ReadExistingInstanceInfo(string dataDir)
    {
        try
        {
            string instFile = Path.Combine(dataDir, "active_instance.json");
            if (File.Exists(instFile))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(instFile));
                string desk = doc.RootElement.TryGetProperty("desktop", out var dProp) ? (dProp.GetString() ?? "") : "";
                bool adm = doc.RootElement.TryGetProperty("isAdmin", out var aProp) && aProp.GetBoolean();
                return (desk, adm);
            }
        }
        catch { }
        return ("", false);
    }

    private static void LogFatal(string logsDir, string src, Exception? ex)
    {
        try
        {
            Directory.CreateDirectory(logsDir);
            File.AppendAllText(
                Path.Combine(logsDir, "app_error.log"),
                string.Create(CultureInfo.InvariantCulture, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} [{src}] {ex}{Environment.NewLine}"));
        }
        catch { }
    }
}
