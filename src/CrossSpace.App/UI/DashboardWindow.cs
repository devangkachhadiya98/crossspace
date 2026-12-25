using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shell;
using CrossSpace.App.Services;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace CrossSpace.App.UI;

/// <summary>
/// Frameless desktop window hosting the CrossSpace WebView2 dashboard on virtual host
/// https://crossspace.local with zero open TCP/UDP ports.
/// </summary>
public sealed class DashboardWindow : Window
{
    private const string VirtualHost = "crossspace.local";
    private readonly WebView2 _webView;
    private readonly LocalApiServer _apiRouter;
    private readonly string _appBaseDir;
    private readonly string _uiDir;
    private readonly string _uiDirWithSep;
    private readonly string _webViewCacheDir;
    private readonly Func<bool> _shouldMinimizeToTray;
    private readonly Action _onMinimizedToTray;
    private readonly Action<bool>? _onVisibilityChanged;

    private readonly MemoryStream?[] _pinnedStreams = new MemoryStream?[12];
    private int _pinCursor;
    private readonly object _pinLock = new();
    private bool _isClosing;
    private bool _suspendIntended;

    public bool AllowTrueClose
    {
        get; set;
    }
    public bool IsWebViewReady
    {
        get; private set;
    }
    public string? WebViewInitError
    {
        get; private set;
    }

    private const int WM_GETMINMAXINFO = 0x0024;
    private const int WM_NCHITTEST = 0x0084;
    private const uint WM_SYSCOMMAND = 0x0112;
    private const uint MONITOR_DEFAULTTONEAREST = 0x00000002;

    private const int HTLEFT = 10, HTRIGHT = 11, HTTOP = 12, HTTOPLEFT = 13, HTTOPRIGHT = 14, HTBOTTOM = 15, HTBOTTOMLEFT = 16, HTBOTTOMRIGHT = 17;
    private const int SC_SIZE = 0xF000;
    private const int WMSZ_LEFT = 1, WMSZ_RIGHT = 2, WMSZ_TOP = 3, WMSZ_TOPLEFT = 4, WMSZ_TOPRIGHT = 5, WMSZ_BOTTOM = 6, WMSZ_BOTTOMLEFT = 7, WMSZ_BOTTOMRIGHT = 8;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X; public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left; public int Top; public int Right; public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MINMAXINFO
    {
        public POINT ptReserved;
        public POINT ptMaxSize;
        public POINT ptMaxPosition;
        public POINT ptMinTrackSize;
        public POINT ptMaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    private readonly WindowChrome _windowChrome;
    private readonly System.Windows.Controls.Border _resizeHostBorder;

    public DashboardWindow(
        LocalApiServer apiRouter,
        string appBaseDir,
        CrossSpacePaths paths,
        Func<bool> shouldMinimizeToTray,
        Action onMinimizedToTray,
        Action<bool>? onVisibilityChanged = null)
    {
        _apiRouter = apiRouter;
        _appBaseDir = appBaseDir;
        _uiDir = Path.Combine(appBaseDir, "WebUI");
        string fullUiDir = Path.GetFullPath(_uiDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        _uiDirWithSep = fullUiDir + Path.DirectorySeparatorChar;
        _webViewCacheDir = paths.WebView2CacheDir;
        _shouldMinimizeToTray = shouldMinimizeToTray;
        _onMinimizedToTray = onMinimizedToTray;
        _onVisibilityChanged = onVisibilityChanged;

        Title = "CrossSpace";
        Width = 1420;
        Height = 860;
        MinWidth = 1080;
        MinHeight = 710;
        ShowInTaskbar = true;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.CanResize;
        WindowState = WindowState.Normal;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(8, 11, 18));

        _windowChrome = new WindowChrome
        {
            CaptionHeight = 0,
            ResizeBorderThickness = new Thickness(7),
            GlassFrameThickness = new Thickness(0, 0, 0, 1),
            CornerRadius = new CornerRadius(14),
            UseAeroCaptionButtons = false
        };

        string icoPath = ResolveIconPath(appBaseDir);
        if (File.Exists(icoPath))
        {
            try
            {
                var bi = new BitmapImage();
                bi.BeginInit();
                bi.CacheOption = BitmapCacheOption.OnLoad;
                bi.UriSource = new Uri(icoPath, UriKind.Absolute);
                bi.EndInit();
                Icon = bi;
            }
            catch { }
        }

        _webView = new WebView2
        {
            DefaultBackgroundColor = System.Drawing.Color.FromArgb(255, 8, 11, 18)
        };

        _resizeHostBorder = new System.Windows.Controls.Border
        {
            Padding = new Thickness(1),
            Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(30, 41, 59)),
            Child = _webView
        };
        Content = _resizeHostBorder;

        SourceInitialized += OnSourceInitialized;
        StateChanged += OnWindowStateChanged;
        Loaded += OnLoadedAsync;
        Closing += OnWindowClosing;
    }

    public static string ResolveIconPath(string appBaseDir)
    {
        string assetIco = Path.Combine(appBaseDir, "Assets", "crossspace.ico");
        if (File.Exists(assetIco))
            return assetIco;
        return Path.Combine(appBaseDir, "crossspace.ico");
    }

    public async Task<string> ExecuteScriptSafeAsync(string script)
    {
        if (!IsWebViewReady || _webView.CoreWebView2 == null)
            return "";
        return await _webView.CoreWebView2.ExecuteScriptAsync(script).ConfigureAwait(true);
    }

    public async Task CapturePngAsync(string outputPath)
    {
        if (!IsWebViewReady || _webView.CoreWebView2 == null)
        {
            throw new InvalidOperationException("WebView2 is not ready for screenshot capture.");
        }

        string? parent = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrWhiteSpace(parent))
        {
            Directory.CreateDirectory(parent);
        }

        await using var fs = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None);
        await _webView.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, fs).ConfigureAwait(true);
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            HwndSource.FromHwnd(hwnd)?.AddHook(WndProc);
            WindowChrome.SetWindowChrome(this, _windowChrome);

            int dark = 1;
            _ = DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int));
            int roundPref = 2;
            _ = DwmSetWindowAttribute(hwnd, 33, ref roundPref, sizeof(int));
        }
        catch { }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_GETMINMAXINFO)
        {
            WmGetMinMaxInfo(hwnd, lParam);
            handled = true;
            return IntPtr.Zero;
        }

        if (msg == WM_NCHITTEST && WindowState == WindowState.Normal)
        {
            int ht = HitTestResizeBorder(hwnd, lParam);
            if (ht != 0)
            {
                handled = true;
                return new IntPtr(ht);
            }
        }
        return IntPtr.Zero;
    }

    private int HitTestResizeBorder(IntPtr hwnd, IntPtr lParam)
    {
        if (!GetWindowRect(hwnd, out RECT rc))
            return 0;
        long lp = lParam.ToInt64();
        int x = (short)(lp & 0xFFFF);
        int y = (short)((lp >> 16) & 0xFFFF);

        var dpi = VisualTreeHelper.GetDpi(this);
        int edge = (int)Math.Round(8 * dpi.DpiScaleX);
        int corner = (int)Math.Round(16 * dpi.DpiScaleX);

        bool left = x >= rc.Left && x < rc.Left + edge;
        bool right = x <= rc.Right && x > rc.Right - edge;
        bool top = y >= rc.Top && y < rc.Top + edge;
        bool bottom = y <= rc.Bottom && y > rc.Bottom - edge;

        bool cLeft = x >= rc.Left && x < rc.Left + corner;
        bool cRight = x <= rc.Right && x > rc.Right - corner;
        bool cTop = y >= rc.Top && y < rc.Top + corner;
        bool cBottom = y <= rc.Bottom && y > rc.Bottom - corner;

        if ((top && cLeft) || (left && cTop))
            return HTTOPLEFT;
        if ((top && cRight) || (right && cTop))
            return HTTOPRIGHT;
        if ((bottom && cLeft) || (left && cBottom))
            return HTBOTTOMLEFT;
        if ((bottom && cRight) || (right && cBottom))
            return HTBOTTOMRIGHT;
        if (left)
            return HTLEFT;
        if (right)
            return HTRIGHT;
        if (top)
            return HTTOP;
        if (bottom)
            return HTBOTTOM;
        return 0;
    }

    private void WmGetMinMaxInfo(IntPtr hwnd, IntPtr lParam)
    {
        var mmi = Marshal.PtrToStructure<MINMAXINFO>(lParam);
        IntPtr monitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
        if (monitor != IntPtr.Zero)
        {
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (GetMonitorInfo(monitor, ref mi))
            {
                RECT work = mi.rcWork;
                RECT mon = mi.rcMonitor;
                mmi.ptMaxPosition.X = Math.Abs(work.Left - mon.Left);
                mmi.ptMaxPosition.Y = Math.Abs(work.Top - mon.Top);
                mmi.ptMaxSize.X = Math.Abs(work.Right - work.Left);
                mmi.ptMaxSize.Y = Math.Abs(work.Bottom - work.Top);

                if (work.Left == mon.Left && work.Top == mon.Top && work.Right == mon.Right && work.Bottom == mon.Bottom)
                {
                    mmi.ptMaxSize.Y -= 1;
                }

                mmi.ptMaxTrackSize.X = mmi.ptMaxSize.X;
                mmi.ptMaxTrackSize.Y = mmi.ptMaxSize.Y;
            }
        }

        var dpi = VisualTreeHelper.GetDpi(this);
        mmi.ptMinTrackSize.X = (int)Math.Round(MinWidth * dpi.DpiScaleX);
        mmi.ptMinTrackSize.Y = (int)Math.Round(MinHeight * dpi.DpiScaleY);
        Marshal.StructureToPtr(mmi, lParam, true);
    }

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        bool isMax = WindowState == WindowState.Maximized;
        _windowChrome.ResizeBorderThickness = isMax ? new Thickness(0) : new Thickness(7);
        _windowChrome.CornerRadius = isMax ? new CornerRadius(0) : new CornerRadius(14);
        _resizeHostBorder.Padding = isMax ? new Thickness(0) : new Thickness(1);

        if (WindowState == WindowState.Minimized)
        {
            _onVisibilityChanged?.Invoke(false);
            SuspendForBackground(suspendRenderer: false);
        }
        else
        {
            _onVisibilityChanged?.Invoke(true);
            ResumeFromBackground();
        }

        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero)
            {
                int cornerPref = isMax ? 1 : 2;
                _ = DwmSetWindowAttribute(hwnd, 33, ref cornerPref, sizeof(int));
            }
        }
        catch { }

        if (IsWebViewReady && _webView.CoreWebView2 != null)
        {
            string icon = isMax ? "❐" : "▢";
            string maxJs = isMax ? "true" : "false";
            _ = _webView.CoreWebView2.ExecuteScriptAsync($"(() => {{ window.__winIsMaximized = {maxJs}; const b = document.getElementById('btnWinMax'); if (b) b.textContent = '{icon}'; }})()");
        }
    }

    private async void OnLoadedAsync(object sender, RoutedEventArgs e)
    {
        if (IsWebViewReady)
            return;
        try
        {
            Activate();
            Focus();
            Directory.CreateDirectory(_webViewCacheDir);
            var opts = new CoreWebView2EnvironmentOptions("--disable-background-networking --no-pings --disable-sync --disable-component-update --disable-features=Translate,msEdgeAccountConsistency");
            var env = await CoreWebView2Environment.CreateAsync(null, _webViewCacheDir, opts).ConfigureAwait(true);
            if (_isClosing)
                return;
            await _webView.EnsureCoreWebView2Async(env).ConfigureAwait(true);
            if (_isClosing)
                return;

            var core = _webView.CoreWebView2;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsWebMessageEnabled = true;

            core.WebMessageReceived += OnWebMessageReceived;
            core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += OnWebResourceRequested;
            core.NewWindowRequested += (_, nwArgs) => nwArgs.Handled = true;
            core.NavigationStarting += (_, navArgs) =>
            {
                if (!Uri.TryCreate(navArgs.Uri, UriKind.Absolute, out var u) ||
                    !u.Host.Equals(VirtualHost, StringComparison.OrdinalIgnoreCase))
                {
                    navArgs.Cancel = true;
                }
            };
            core.NavigationCompleted += (_, _) => IsWebViewReady = true;

            core.Navigate($"https://{VirtualHost}/index.html");
        }
        catch (WebView2RuntimeNotFoundException ex)
        {
            WebViewInitError = ex.Message;
            ShowWebViewFallbackPanel("Microsoft Edge WebView2 Runtime is required to render the CrossSpace dashboard. Built into Windows 11; install Evergreen WebView2 Runtime on Windows 10 if missing.");
        }
        catch (Exception ex)
        {
            WebViewInitError = ex.Message;
            ShowWebViewFallbackPanel($"UI initialization failed: {ex.Message}");
        }
    }

    private void ShowWebViewFallbackPanel(string message)
    {
        var panel = new System.Windows.Controls.StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            MaxWidth = 560,
            Margin = new Thickness(32)
        };
        panel.Children.Add(new System.Windows.Controls.TextBlock
        {
            Text = "CrossSpace",
            FontSize = 24,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(56, 189, 248)),
            Margin = new Thickness(0, 0, 0, 10)
        });
        panel.Children.Add(new System.Windows.Controls.TextBlock
        {
            Text = message,
            FontSize = 14,
            Foreground = System.Windows.Media.Brushes.White,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 18)
        });
        var closeBtn = new System.Windows.Controls.Button
        {
            Content = "Close Window",
            Padding = new Thickness(16, 8, 16, 8),
            HorizontalAlignment = System.Windows.HorizontalAlignment.Left
        };
        closeBtn.Click += (_, _) => Close();
        panel.Children.Add(closeBtn);
        _resizeHostBorder.Child = panel;
    }

    private void HandleNativeWindowCommand(string cmd)
    {
        switch (cmd)
        {
            case "drag":
                try
                {
                    var hwnd = new WindowInteropHelper(this).Handle;
                    _ = ReleaseCapture();
                    _ = SendMessage(hwnd, 0x00A1, new IntPtr(2), IntPtr.Zero);
                }
                catch { }
                break;

            case "min":
                WindowState = WindowState.Minimized;
                break;

            case "max":
                WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
                break;

            case "close":
                Close();
                break;

            default:
                if (cmd.StartsWith("resize_", StringComparison.Ordinal) && WindowState == WindowState.Normal)
                {
                    int wmsz = cmd switch
                    {
                        "resize_l" => WMSZ_LEFT,
                        "resize_r" => WMSZ_RIGHT,
                        "resize_t" => WMSZ_TOP,
                        "resize_b" => WMSZ_BOTTOM,
                        "resize_tl" => WMSZ_TOPLEFT,
                        "resize_tr" => WMSZ_TOPRIGHT,
                        "resize_bl" => WMSZ_BOTTOMLEFT,
                        "resize_br" => WMSZ_BOTTOMRIGHT,
                        _ => 0
                    };
                    if (wmsz > 0)
                    {
                        try
                        {
                            var hwnd = new WindowInteropHelper(this).Handle;
                            _ = ReleaseCapture();
                            _ = SendMessage(hwnd, WM_SYSCOMMAND, new IntPtr(SC_SIZE + wmsz), IntPtr.Zero);
                        }
                        catch { }
                    }
                }
                break;
        }
    }

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        string rawMsg;
        try
        {
            rawMsg = e.TryGetWebMessageAsString();
        }
        catch { return; }
        if (string.IsNullOrWhiteSpace(rawMsg))
            return;

        if (rawMsg.Contains("\"winCmd\"", StringComparison.Ordinal))
        {
            try
            {
                using var wDoc = JsonDocument.Parse(rawMsg);
                if (wDoc.RootElement.TryGetProperty("winCmd", out var wcProp))
                {
                    HandleNativeWindowCommand(wcProp.GetString() ?? "");
                    return;
                }
            }
            catch { }
        }

        _ = Task.Run(() =>
        {
            long reqId = 0;
            try
            {
                using var doc = JsonDocument.Parse(rawMsg);
                var root = doc.RootElement;
                if (root.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.Number && idProp.TryGetInt64(out var parsedId))
                    reqId = parsedId;
                string method = root.TryGetProperty("method", out var mProp) ? (mProp.GetString() ?? "GET") : "GET";
                string url = root.TryGetProperty("url", out var uProp) ? (uProp.GetString() ?? "/api/live") : "/api/live";
                string body = root.TryGetProperty("body", out var bProp) ? (bProp.GetString() ?? "") : "";

                var (status, json) = _apiRouter.HandleInMemoryApi(method, url, body);
                string reply = $"{{\"id\":{reqId},\"status\":{status},\"payload\":{(string.IsNullOrWhiteSpace(json) ? "null" : json)}}}";

                _ = Dispatcher.BeginInvoke(() =>
                {
                    try
                    {
                        _webView.CoreWebView2?.PostWebMessageAsString(reply);
                    }
                    catch { }
                });
            }
            catch (Exception ex)
            {
                string errJson = JsonSerializer.Serialize(ex.Message);
                string reply = $"{{\"id\":{reqId},\"status\":500,\"error\":{errJson}}}";
                _ = Dispatcher.BeginInvoke(() =>
                {
                    try
                    {
                        _webView.CoreWebView2?.PostWebMessageAsString(reply);
                    }
                    catch { }
                });
            }
        });
    }

    public void SuspendForBackground(bool suspendRenderer)
    {
        _suspendIntended = suspendRenderer;
        ClearPinnedStreams();
        if (!IsWebViewReady || _webView.CoreWebView2 == null)
            return;

        try
        {
            _webView.CoreWebView2.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Low;
        }
        catch { }

        if (suspendRenderer)
        {
            _ = TrySuspendSafeAsync();
        }
    }

    public void ResumeFromBackground()
    {
        _suspendIntended = false;
        _onVisibilityChanged?.Invoke(true);
        if (!IsWebViewReady || _webView.CoreWebView2 == null)
            return;

        try
        {
            _webView.CoreWebView2.Resume();
        }
        catch { }

        try
        {
            _webView.CoreWebView2.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Normal;
        }
        catch { }
    }

    private async Task TrySuspendSafeAsync()
    {
        try
        {
            var core = _webView.CoreWebView2;
            if (core != null)
            {
                await core.TrySuspendAsync().ConfigureAwait(true);
                if (!_suspendIntended && !_isClosing)
                {
                    core.Resume();
                }
            }
        }
        catch { }
    }

    private void ClearPinnedStreams()
    {
        lock (_pinLock)
        {
            for (int i = 0; i < _pinnedStreams.Length; i++)
            {
                _pinnedStreams[i]?.Dispose();
                _pinnedStreams[i] = null;
            }
            _pinCursor = 0;
        }
    }

    private MemoryStream CreatePinnedStream(byte[] bytes)
    {
        var ms = new MemoryStream(bytes, writable: false);
        lock (_pinLock)
        {
            int idx = _pinCursor++ % _pinnedStreams.Length;
            _pinnedStreams[idx]?.Dispose();
            _pinnedStreams[idx] = ms;
        }
        return ms;
    }

    private void OnWebResourceRequested(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        var env = _webView.CoreWebView2.Environment;
        if (!Uri.TryCreate(e.Request.Uri, UriKind.Absolute, out var uri) ||
            !uri.Host.Equals(VirtualHost, StringComparison.OrdinalIgnoreCase))
        {
            e.Response = env.CreateWebResourceResponse(Stream.Null, 403, "Blocked", "Content-Type: text/plain");
            return;
        }

        string path = uri.AbsolutePath;
        if (string.IsNullOrEmpty(path) || path == "/")
            path = "/index.html";

        if (path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase))
        {
            string method = e.Request.Method;
            string pathAndQuery = uri.PathAndQuery;
            string body = "";
            if (e.Request.Content != null)
            {
                using var sr = new StreamReader(e.Request.Content, Encoding.UTF8, leaveOpen: true);
                body = sr.ReadToEnd();
            }

            var deferral = e.GetDeferral();
            _ = Task.Run(() =>
            {
                int statusCode = 500;
                string json = "{\"error\":\"Internal error\"}";
                try
                {
                    (statusCode, json) = _apiRouter.HandleInMemoryApi(method, pathAndQuery, body);
                }
                catch (Exception ex)
                {
                    json = JsonSerializer.Serialize(new
                    {
                        error = ex.Message
                    });
                }

                _ = Dispatcher.BeginInvoke(() =>
                {
                    try
                    {
                        if (!_isClosing)
                        {
                            var respBytes = Encoding.UTF8.GetBytes(json);
                            e.Response = env.CreateWebResourceResponse(
                                CreatePinnedStream(respBytes),
                                statusCode,
                                statusCode == 200 ? "OK" : "Error",
                                "Content-Type: application/json; charset=utf-8\r\nCache-Control: no-store");
                        }
                    }
                    catch { }
                    finally
                    {
                        deferral.Complete();
                    }
                });
            });
            return;
        }

        string? filePath = null;
        string contentType = "application/octet-stream";

        if (path.Equals("/app.ico", StringComparison.OrdinalIgnoreCase))
        {
            filePath = ResolveIconPath(_appBaseDir);
            contentType = "image/x-icon";
        }
        else
        {
            string rel = path.TrimStart('/').Replace('/', Path.DirectorySeparatorChar);
            string candidate = Path.GetFullPath(Path.Combine(_uiDir, rel));
            if (candidate.StartsWith(_uiDirWithSep, StringComparison.OrdinalIgnoreCase))
            {
                filePath = candidate;
                contentType = Path.GetExtension(candidate).ToLowerInvariant() switch
                {
                    ".html" => "text/html; charset=utf-8",
                    ".css" => "text/css; charset=utf-8",
                    ".js" => "application/javascript; charset=utf-8",
                    ".svg" => "image/svg+xml",
                    ".png" => "image/png",
                    ".ico" => "image/x-icon",
                    _ => "application/octet-stream"
                };
            }
        }

        if (filePath != null && File.Exists(filePath))
        {
            var bytes = File.ReadAllBytes(filePath);
            string headers = $"Content-Type: {contentType}\r\nCache-Control: no-store";
            if (contentType.StartsWith("text/html", StringComparison.Ordinal))
            {
                headers += "\r\nContent-Security-Policy: default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; connect-src 'self'; font-src 'self'; object-src 'none'; base-uri 'self'";
            }
            e.Response = env.CreateWebResourceResponse(
                CreatePinnedStream(bytes),
                200,
                "OK",
                headers);
        }
        else
        {
            e.Response = env.CreateWebResourceResponse(Stream.Null, 404, "Not Found", "Content-Type: text/plain");
        }
    }

    private void OnWindowClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        bool minimizeOnly = _shouldMinimizeToTray() && !AllowTrueClose;
        if (minimizeOnly)
        {
            e.Cancel = true;
            ShowInTaskbar = false;
            Hide();
            _onVisibilityChanged?.Invoke(false);
            SuspendForBackground(suspendRenderer: true);
            _onMinimizedToTray();
            return;
        }

        _isClosing = true;
        try
        {
            if (_webView.CoreWebView2 != null)
            {
                _webView.CoreWebView2.WebMessageReceived -= OnWebMessageReceived;
                _webView.CoreWebView2.WebResourceRequested -= OnWebResourceRequested;
            }
        }
        catch { }
        ClearPinnedStreams();
        try
        {
            _webView.Dispose();
        }
        catch { }
        if (!AllowTrueClose)
        {
            System.Windows.Application.Current?.Shutdown();
        }
    }
}
