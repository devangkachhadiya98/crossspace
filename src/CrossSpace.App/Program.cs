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
                    var started = Process.Start(new ProcessStartInfo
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

        if (isAdminNow && !isAutomatedMode)
        {
            bool enableAutostart = false;
            if (File.Exists(paths.SettingsPath))
            {
                try
                {
                    using var sDoc = JsonDocument.Parse(File.ReadAllText(paths.SettingsPath));
                    if (sDoc.RootElement.TryGetProperty("StartWithWindows", out var swProp))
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
                    exitCode = await RunSmokeVerificationAsync(wpfApp, trayCtx, paths).ConfigureAwait(false);
                    trayCtx.ExitApplication();
                });
            }
            else if (!string.IsNullOrWhiteSpace(captureDir))
            {
                _ = Task.Run(async () =>
                {
                    exitCode = await RunScreenshotCaptureAsync(wpfApp, trayCtx, captureDir!).ConfigureAwait(false);
                    trayCtx.ExitApplication();
                });
            }

            _ = Task.Run(() =>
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

        return exitCode;
    }

    private static async Task<int> RunSmokeVerificationAsync(
        System.Windows.Application wpfApp,
        TrayApplicationContext trayCtx,
        CrossSpacePaths paths)
    {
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
                    return 2;
                }
            }

            if (trayCtx.ActiveWindow?.IsWebViewReady != true)
            {
                LogFatal(paths.LogsDir, "SmokeTest", new TimeoutException("WebView2 failed to initialize within timeout."));
                return 3;
            }

            await Task.Delay(1200).ConfigureAwait(false);

            // Verify API endpoints respond with HTTP 200
            foreach (string endpoint in new[] { "/api/version", "/api/live", "/api/diagnostics", "/api/sensors", "/api/history" })
            {
                var (st, json) = trayCtx.ApiRouter.HandleInMemoryApi("GET", endpoint, "");
                if (st != 200 || string.IsNullOrWhiteSpace(json))
                {
                    throw new InvalidOperationException($"Endpoint {endpoint} failed with status {st}.");
                }
            }

            // Dismiss first-run wizard if visible, cycle every view, and check zero JS runtime errors
            string domReport = await await wpfApp.Dispatcher.InvokeAsync(async () =>
            {
                var win = trayCtx.ActiveWindow!;
                return await win.ExecuteScriptSafeAsync(@"
                    (() => {
                        const wiz = document.getElementById('setupWizardModal');
                        if (wiz && !wiz.classList.contains('hidden')) wiz.classList.add('hidden');

                        const views = ['overview', 'fans', 'graphs', 'stress', 'diagnostics', 'sensors', 'overlay', 'settings'];
                        for (const v of views) {
                            if (window.__switchAppView) window.__switchAppView(v);
                        }
                        if (window.__switchAppView) window.__switchAppView('overview');

                        return JSON.stringify({
                            title: document.title,
                            brandPrefix: document.querySelector('.brand-prefix')?.textContent?.trim(),
                            jsErrors: window.__crossspaceErrors || []
                        });
                    })()").ConfigureAwait(true);
            });

            string unescaped = JsonSerializer.Deserialize<string>(domReport) ?? "{}";
            using var doc = JsonDocument.Parse(unescaped);
            if (!string.Equals(doc.RootElement.GetProperty("title").GetString(), "CrossSpace", StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"Unexpected document title: {unescaped}");
            }

            if (doc.RootElement.GetProperty("jsErrors").GetArrayLength() > 0)
            {
                throw new InvalidOperationException($"Frontend JS errors detected: {unescaped}");
            }

            // Verify MiniHud overlay toggles & renders cleanly without throwing
            await wpfApp.Dispatcher.InvokeAsync(() =>
            {
                trayCtx.ToggleMiniHudOnUiThread();
            });
            await Task.Delay(350).ConfigureAwait(false);
            await wpfApp.Dispatcher.InvokeAsync(() =>
            {
                trayCtx.ToggleMiniHudOnUiThread();
            });

            return 0;
        }
        catch (Exception ex)
        {
            LogFatal(paths.LogsDir, "SmokeTest", ex);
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
