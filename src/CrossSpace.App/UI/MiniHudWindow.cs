using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;

namespace CrossSpace.App.UI;

/// <summary>
/// Customizable Multi-Layout Vector-Scaled Floating Hardware Overlay (Mini-HUD).
/// Supports 4 layouts, 6 visual styles, 70%-160% scaling, live sparklines, and Click-Through Ghost Mode.
/// </summary>
public sealed class MiniHudWindow : Window
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TOPMOST = 0x00000008;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private static readonly IntPtr HWND_TOPMOST = new(-1);
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_SHOWWINDOW = 0x0040;

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    private AppSettings _cfg;
    private TelemetrySample? _lastSample;
    private readonly List<(double CpuT, double GpuT)> _sparkHistory = new(64);
    private readonly bool _canControlFans;

    private readonly Action<string> _onQuickFanMode;
    private readonly Action<string> _onQuickPowerPlan;
    private readonly Action _onPurgeRam;
    private readonly Action _onOpenStudio;
    private readonly Action<Action<AppSettings>> _mutateAndSaveSettings;

    private readonly Border _outerCard;
    private readonly ScaleTransform _scaleTransform;
    private readonly Grid _bodyHost;
    private bool _isDragging;
    private DateTime _lastHoverRebuildUtc = DateTime.MinValue;

    public MiniHudWindow(
        AppSettings initialSettings,
        bool canControlFans,
        Action<string> onQuickFanMode,
        Action<string> onQuickPowerPlan,
        Action onPurgeRam,
        Action onOpenStudio,
        Action<Action<AppSettings>> mutateAndSaveSettings)
    {
        _cfg = initialSettings;
        _canControlFans = canControlFans;
        _onQuickFanMode = onQuickFanMode;
        _onQuickPowerPlan = onQuickPowerPlan;
        _onPurgeRam = onPurgeRam;
        _onOpenStudio = onOpenStudio;
        _mutateAndSaveSettings = mutateAndSaveSettings;

        Title = "CrossSpace Overlay";
        SizeToContent = SizeToContent.WidthAndHeight;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = System.Windows.Media.Brushes.Transparent;
        Topmost = true;
        ShowActivated = false;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;

        _scaleTransform = new ScaleTransform(_cfg.HudScale, _cfg.HudScale);
        _bodyHost = new Grid();

        _outerCard = new Border
        {
            Margin = new Thickness(10),
            LayoutTransform = _scaleTransform,
            Child = _bodyHost,
            Cursor = System.Windows.Input.Cursors.SizeAll
        };

        Content = _outerCard;

        SourceInitialized += (_, _) =>
        {
            ApplyWin32ExStyle();
            ApplyPosition();
            EnsureTopmost();
        };

        Loaded += (_, _) =>
        {
            ApplyPosition();
            EnsureTopmost();
        };

        SizeChanged += (_, _) =>
        {
            if (!_isDragging)
                ApplyPosition();
        };

        MouseLeftButtonDown += OnCardMouseLeftButtonDown;

        RebuildVisualTree();
    }

    private void OnCardMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_cfg.HudClickThrough)
            return;
        if (e.OriginalSource is DependencyObject dep && IsInsideInteractiveButton(dep))
            return;

        if (e.ButtonState == MouseButtonState.Pressed)
        {
            try
            {
                _isDragging = true;
                double startL = Left, startT = Top;
                DragMove();
                _isDragging = false;
                if (Math.Abs(Left - startL) > 3 || Math.Abs(Top - startT) > 3)
                {
                    double newX = Left, newY = Top;
                    _mutateAndSaveSettings(s =>
                    {
                        s.HudPosition = "custom";
                        s.HudCustomX = Math.Round(newX, 0);
                        s.HudCustomY = Math.Round(newY, 0);
                    });
                }
            }
            catch
            {
                _isDragging = false;
            }
        }
    }

    private static bool IsInsideInteractiveButton(DependencyObject? d)
    {
        while (d != null)
        {
            if (d is System.Windows.Controls.Primitives.ButtonBase)
                return true;
            d = VisualTreeHelper.GetParent(d);
        }
        return false;
    }

    public void ApplyConfiguration(AppSettings updated)
    {
        _cfg = updated;
        _scaleTransform.ScaleX = _cfg.HudScale;
        _scaleTransform.ScaleY = _cfg.HudScale;

        ApplyWin32ExStyle();
        RebuildVisualTree();
        ApplyPosition();
        EnsureTopmost();
    }

    public void EnsureTopmost()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero)
            {
                _ = SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);
            }
        }
        catch { }
    }

    private void ApplyWin32ExStyle()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero)
                return;
            int ex = GetWindowLong(hwnd, GWL_EXSTYLE);
            ex |= WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
            if (_cfg.HudClickThrough)
                ex |= WS_EX_TRANSPARENT;
            else
                ex &= ~WS_EX_TRANSPARENT;
            _ = SetWindowLong(hwnd, GWL_EXSTYLE, ex);
        }
        catch { }
    }

    public void ApplyPosition()
    {
        var work = SystemParameters.WorkArea;
        double w = ActualWidth > 20 ? ActualWidth : 340 * _cfg.HudScale;
        double h = ActualHeight > 20 ? ActualHeight : 120 * _cfg.HudScale;

        double targetLeft, targetTop;
        switch (_cfg.HudPosition)
        {
            case "top_left":
                targetLeft = work.Left + 14;
                targetTop = work.Top + 14;
                break;
            case "top_center":
                targetLeft = work.Left + Math.Max(10, (work.Width - w) / 2.0);
                targetTop = work.Top + 10;
                break;
            case "bottom_left":
                targetLeft = work.Left + 14;
                targetTop = Math.Max(work.Top + 10, work.Bottom - h - 14);
                break;
            case "bottom_right":
                targetLeft = Math.Max(work.Left + 10, work.Right - w - 14);
                targetTop = Math.Max(work.Top + 10, work.Bottom - h - 14);
                break;
            case "custom":
                if (_cfg.HudCustomX != -1 && _cfg.HudCustomY != -1)
                {
                    targetLeft = _cfg.HudCustomX;
                    targetTop = _cfg.HudCustomY;
                    double vsLeft = SystemParameters.VirtualScreenLeft;
                    double vsTop = SystemParameters.VirtualScreenTop;
                    double vsRight = vsLeft + SystemParameters.VirtualScreenWidth;
                    double vsBottom = vsTop + SystemParameters.VirtualScreenHeight;
                    double vMaxLeft = Math.Max(vsLeft + 4, vsRight - w - 4);
                    double vMaxTop = Math.Max(vsTop + 4, vsBottom - h - 4);
                    Left = Math.Clamp(targetLeft, vsLeft + 4, vMaxLeft);
                    Top = Math.Clamp(targetTop, vsTop + 4, vMaxTop);
                    return;
                }
                else
                {
                    targetLeft = Math.Max(work.Left + 10, work.Right - w - 16);
                    targetTop = work.Top + 16;
                }
                break;
            default:
                targetLeft = Math.Max(work.Left + 10, work.Right - w - 16);
                targetTop = work.Top + 16;
                break;
        }

        double maxLeft = Math.Max(work.Left + 4, work.Right - w - 4);
        double maxTop = Math.Max(work.Top + 4, work.Bottom - h - 4);
        Left = Math.Clamp(targetLeft, work.Left + 4, maxLeft);
        Top = Math.Clamp(targetTop, work.Top + 4, maxTop);
    }

    public void UpdateSample(TelemetrySample s)
    {
        _lastSample = s;
        _sparkHistory.Add((s.CpuTempC, s.GpuTempC));
        if (_sparkHistory.Count > 60)
            _sparkHistory.RemoveAt(0);

        if (_isDragging || (IsMouseOver && Mouse.LeftButton == MouseButtonState.Pressed))
            return;
        if (IsMouseOver && (DateTime.UtcNow - _lastHoverRebuildUtc).TotalSeconds < 3.5)
            return;
        _lastHoverRebuildUtc = DateTime.UtcNow;

        RebuildVisualTree();
        EnsureTopmost();
    }

    private sealed record HudPalette(
        System.Windows.Media.Brush CardBg,
        System.Windows.Media.Brush BorderBrush,
        Thickness BorderThickness,
        System.Windows.Media.Color AccentCpu,
        System.Windows.Media.Color AccentGpu,
        System.Windows.Media.Color TextMain,
        System.Windows.Media.Color TextMuted,
        System.Windows.Media.Color InsetBg,
        bool DropShadowText);

    private HudPalette ResolvePalette()
    {
        string style = _cfg.HudStyle;
        if (style == "match_app")
        {
            style = _cfg.Theme switch
            {
                "crimson" => "crimson_tactical",
                "oled" or "sakura" => "oled_stealth",
                "cyberpunk" => "neon_pulse",
                _ => "cyber_glass"
            };
        }

        byte bgAlpha = (byte)Math.Clamp(Math.Round(_cfg.MiniHudOpacity * 255.0), 55, 255);

        var pal = style switch
        {
            "neon_pulse" => new HudPalette(
                new LinearGradientBrush(
                    System.Windows.Media.Color.FromArgb(bgAlpha, 10, 14, 28),
                    System.Windows.Media.Color.FromArgb(bgAlpha, 16, 12, 32),
                    45),
                new LinearGradientBrush(
                    new GradientStopCollection
                    {
                        new(System.Windows.Media.Color.FromRgb(56, 189, 248), 0.0),
                        new(System.Windows.Media.Color.FromRgb(168, 85, 247), 0.5),
                        new(System.Windows.Media.Color.FromRgb(16, 185, 129), 1.0)
                    }, 25),
                new Thickness(1.6),
                System.Windows.Media.Color.FromRgb(56, 189, 248),
                System.Windows.Media.Color.FromRgb(192, 132, 252),
                System.Windows.Media.Color.FromRgb(248, 250, 252),
                System.Windows.Media.Color.FromRgb(165, 180, 205),
                System.Windows.Media.Color.FromArgb(145, 7, 10, 20),
                false),

            "oled_stealth" => new HudPalette(
                new SolidColorBrush(System.Windows.Media.Color.FromArgb(bgAlpha, 0, 0, 0)),
                new SolidColorBrush(System.Windows.Media.Color.FromArgb(110, 148, 163, 184)),
                new Thickness(1.0),
                System.Windows.Media.Color.FromRgb(168, 85, 247),
                System.Windows.Media.Color.FromRgb(34, 211, 238),
                System.Windows.Media.Color.FromRgb(255, 255, 255),
                System.Windows.Media.Color.FromRgb(148, 163, 184),
                System.Windows.Media.Color.FromArgb(180, 12, 12, 16),
                false),

            "esports_minimal" => new HudPalette(
                new SolidColorBrush(System.Windows.Media.Color.FromArgb((byte)(bgAlpha * 0.35), 6, 10, 18)),
                new SolidColorBrush(System.Windows.Media.Color.FromArgb(40, 255, 255, 255)),
                new Thickness(0.8),
                System.Windows.Media.Color.FromRgb(56, 189, 248),
                System.Windows.Media.Color.FromRgb(52, 211, 153),
                System.Windows.Media.Color.FromRgb(255, 255, 255),
                System.Windows.Media.Color.FromRgb(203, 213, 225),
                System.Windows.Media.Color.FromArgb(75, 10, 15, 28),
                true),

            "crimson_tactical" => new HudPalette(
                new LinearGradientBrush(
                    System.Windows.Media.Color.FromArgb(bgAlpha, 22, 10, 15),
                    System.Windows.Media.Color.FromArgb(bgAlpha, 12, 8, 12),
                    45),
                new SolidColorBrush(System.Windows.Media.Color.FromArgb(185, 244, 63, 94)),
                new Thickness(1.4),
                System.Windows.Media.Color.FromRgb(251, 113, 133),
                System.Windows.Media.Color.FromRgb(251, 191, 36),
                System.Windows.Media.Color.FromRgb(254, 242, 242),
                System.Windows.Media.Color.FromRgb(203, 166, 178),
                System.Windows.Media.Color.FromArgb(150, 14, 6, 9),
                false),

            _ => new HudPalette(
                new LinearGradientBrush(
                    System.Windows.Media.Color.FromArgb(bgAlpha, 13, 19, 34),
                    System.Windows.Media.Color.FromArgb(bgAlpha, 8, 12, 22),
                    60),
                new SolidColorBrush(System.Windows.Media.Color.FromArgb(145, 56, 189, 248)),
                new Thickness(1.2),
                System.Windows.Media.Color.FromRgb(56, 189, 248),
                System.Windows.Media.Color.FromRgb(16, 185, 129),
                System.Windows.Media.Color.FromRgb(241, 245, 249),
                System.Windows.Media.Color.FromRgb(148, 163, 184),
                System.Windows.Media.Color.FromArgb(145, 7, 11, 20),
                false)
        };
        if (pal.CardBg.CanFreeze)
            pal.CardBg.Freeze();
        if (pal.BorderBrush.CanFreeze)
            pal.BorderBrush.Freeze();
        return pal;
    }

    private double ToUnitTemp(double c) => _cfg.TempUnit == "F" ? (c * 9.0 / 5.0 + 32.0) : c;
    private string TempUnitStr => _cfg.TempUnit == "F" ? "°F" : "°C";

    private string FormatNetShort(double kibPerSec)
    {
        double bytes = kibPerSec * 1024.0;
        if (_cfg.NetUnit != "auto")
        {
            double kbps = (bytes * 8.0) / 1000.0;
            return kbps >= 1000.0
                ? string.Create(Inv, $"{kbps / 1000.0:F1} Mbps")
                : string.Create(Inv, $"{kbps:F0} Kbps");
        }
        return kibPerSec >= 1024.0
            ? string.Create(Inv, $"{kibPerSec / 1024.0:F1} MB/s")
            : string.Create(Inv, $"{kibPerSec:F0} KB/s");
    }

    private void RebuildVisualTree()
    {
        var pal = ResolvePalette();
        _outerCard.CornerRadius = new CornerRadius(_cfg.HudCornerRadius);
        _outerCard.Background = pal.CardBg;
        _outerCard.BorderBrush = pal.BorderBrush;
        _outerCard.BorderThickness = pal.BorderThickness;
        _outerCard.Padding = _cfg.HudLayout == "blade" ? new Thickness(12, 6, 10, 6) : new Thickness(13, 10, 13, 11);
        _outerCard.Effect = new DropShadowEffect
        {
            Color = Colors.Black,
            BlurRadius = pal.DropShadowText ? 8 : 16,
            ShadowDepth = 3,
            Opacity = pal.DropShadowText ? 0.35 : 0.62
        };

        _bodyHost.Children.Clear();
        var s = _lastSample ?? new TelemetrySample();

        UIElement content = _cfg.HudLayout switch
        {
            "blade" => BuildBladeLayout(s, pal),
            "compact" => BuildCompactLayout(s, pal),
            "expanded" => BuildHexAndCommandLayout(s, pal, expandedMode: true),
            _ => BuildHexAndCommandLayout(s, pal, expandedMode: false)
        };

        _bodyHost.Children.Add(content);
    }

    private UIElement BuildBladeLayout(TelemetrySample s, HudPalette pal)
    {
        var row = new StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };

        row.Children.Add(new Ellipse
        {
            Width = 8,
            Height = 8,
            Fill = new SolidColorBrush(pal.AccentCpu),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0)
        });

        void AddSeg(string tag, string val, System.Windows.Media.Color accent)
        {
            var sp = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, Margin = new Thickness(0, 0, 11, 0), VerticalAlignment = VerticalAlignment.Center };
            sp.Children.Add(MakeTxt(tag + " ", 10.5, pal.TextMuted, bold: true, pal.DropShadowText));
            sp.Children.Add(MakeTxt(val, 12.2, accent, bold: true, pal.DropShadowText));
            row.Children.Add(sp);
        }

        var cpuParts = new List<string>();
        if (_cfg.HudShowCpuTemp)
            cpuParts.Add(string.Create(Inv, $"{ToUnitTemp(s.CpuTempC):F0}{TempUnitStr}"));
        if (_cfg.HudShowCpuLoad)
            cpuParts.Add(string.Create(Inv, $"{s.CpuLoadPct:F0}%"));
        if (_cfg.HudShowCpuClock)
            cpuParts.Add(string.Create(Inv, $"{s.CpuClockMhz / 1000.0:F2}GHz"));
        if (_cfg.HudShowCpuPower)
            cpuParts.Add(string.Create(Inv, $"{s.CpuPowerW:F0}W"));
        if (cpuParts.Count > 0)
            AddSeg("CPU", string.Join(" | ", cpuParts), TempColor(s.CpuTempC, 83, 92, pal.AccentCpu));

        var gpuParts = new List<string>();
        bool isGpuD3 = string.Equals(s.GpuPState, "D3 Sleep", StringComparison.OrdinalIgnoreCase);
        double dGpuPct = ResolveDiscreteGpuLoad(s);
        bool hasGpuTemp = _cfg.HudShowGpuTemp && s.GpuTempC > 1;
        bool hasFanRpm = s.CpuFanRpm > 0 || s.GpuFanRpm > 0;
        bool hasIgpuLive = s.IntegratedGpuLoadPct > 0 || s.IntegratedGpuMemMb > 0;
        if (isGpuD3 && hasIgpuLive)
        {
            gpuParts.Add(string.Create(Inv, $"iGPU {s.IntegratedGpuLoadPct:F0}% (dGPU 0W)"));
        }
        else if (isGpuD3)
        {
            gpuParts.Add("D3 Sleep");
        }
        else
        {
            if (hasGpuTemp)
                gpuParts.Add(string.Create(Inv, $"{ToUnitTemp(s.GpuTempC):F0}{TempUnitStr}"));
            if (_cfg.HudShowGpuLoad)
                gpuParts.Add(string.Create(Inv, $"{dGpuPct:F0}%"));
            if (_cfg.HudShowGpuClock && s.GpuClockMhz > 0)
                gpuParts.Add(string.Create(Inv, $"{s.GpuClockMhz:F0}MHz"));
            if (_cfg.HudShowGpuPower && s.GpuPowerW > 0)
                gpuParts.Add(string.Create(Inv, $"{s.GpuPowerW:F0}W"));
            if (_cfg.HudShowGpuVram && s.GpuVramTotalMb > 0)
                gpuParts.Add(string.Create(Inv, $"{s.GpuVramUsedMb / 1024.0:F1}G"));
        }
        if (gpuParts.Count > 0)
            AddSeg("GPU", string.Join(" | ", gpuParts), isGpuD3 ? (hasIgpuLive ? pal.AccentCpu : pal.TextMuted) : (hasGpuTemp ? TempColor(s.GpuTempC, 76, 84, pal.AccentGpu) : pal.AccentGpu));

        if (_cfg.HudShowFans && hasFanRpm)
        {
            string rpmOnly = FormatHudFanText(s);
            string fanTxt = (_cfg.HudShowNoiseDba && s.FanNoiseDba > 0)
                ? string.Create(Inv, $"{rpmOnly} ({s.FanNoiseDba:F0}dBA)")
                : rpmOnly;
            AddSeg("FAN", fanTxt, pal.TextMain);
        }

        if (_cfg.HudShowRam)
            AddSeg("RAM", string.Create(Inv, $"{s.RamUsedGb:F1}GB ({s.RamLoadPct:F0}%)"), pal.TextMain);
        if (_cfg.HudShowNetwork)
            AddSeg("NET", $"↓{FormatNetShort(s.NetRecvKbps)}", pal.AccentCpu);
        if (_cfg.HudShowBatteryPower)
            AddSeg("PWR", string.Create(Inv, $"{s.CpuPowerW + s.GpuPowerW:F0}W"), System.Windows.Media.Color.FromRgb(251, 191, 36));
        if (!_cfg.HudClickThrough)
            row.Children.Add(BuildMicroToolbar(pal));

        return row;
    }

    private UIElement BuildCompactLayout(TelemetrySample s, HudPalette pal)
    {
        var root = new StackPanel { MinWidth = 278 };

        if (_cfg.HudShowHeader || !_cfg.HudClickThrough)
            root.Children.Add(BuildHeaderRow(s, pal));

        void AddMetricRow(string label, string primary, string secondary, double barPct, System.Windows.Media.Color accent)
        {
            var wrap = new StackPanel { Margin = new Thickness(0, 3, 0, 3) };
            var dock = new DockPanel();
            var left = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
            left.Children.Add(MakeTxt(label, 10.5, pal.TextMuted, bold: true, pal.DropShadowText, width: 38));
            left.Children.Add(MakeTxt(primary, 13.0, accent, bold: true, pal.DropShadowText));

            var right = MakeTxt(secondary, 11.2, pal.TextMuted, bold: false, pal.DropShadowText);
            DockPanel.SetDock(right, Dock.Right);
            dock.Children.Add(right);
            dock.Children.Add(left);
            wrap.Children.Add(dock);

            if (_cfg.HudShowProgressBars && barPct >= 0)
                wrap.Children.Add(BuildMiniBar(barPct, accent));
            root.Children.Add(wrap);
        }

        if (_cfg.HudShowCpuTemp || _cfg.HudShowCpuLoad || _cfg.HudShowCpuClock || _cfg.HudShowCpuPower)
        {
            string pri = _cfg.HudShowCpuTemp ? string.Create(Inv, $"{ToUnitTemp(s.CpuTempC):F1}{TempUnitStr}") : string.Create(Inv, $"{s.CpuLoadPct:F0}%");
            var sec = new List<string>();
            if (_cfg.HudShowCpuLoad && _cfg.HudShowCpuTemp)
                sec.Add(string.Create(Inv, $"{s.CpuLoadPct:F0}%"));
            if (_cfg.HudShowCpuClock)
                sec.Add(string.Create(Inv, $"{s.CpuClockMhz / 1000.0:F2} GHz"));
            if (_cfg.HudShowCpuPower)
                sec.Add(string.Create(Inv, $"{s.CpuPowerW:F0}W"));
            AddMetricRow("CPU", pri, string.Join(" | ", sec), s.CpuTempC, TempColor(s.CpuTempC, 83, 92, pal.AccentCpu));
        }

        bool isGpuD3Compact = string.Equals(s.GpuPState, "D3 Sleep", StringComparison.OrdinalIgnoreCase);
        if (isGpuD3Compact || (_cfg.HudShowGpuTemp && s.GpuTempC > 1) || _cfg.HudShowGpuLoad || (_cfg.HudShowGpuClock && s.GpuClockMhz > 0) || (_cfg.HudShowGpuPower && s.GpuPowerW > 0))
        {
            if (isGpuD3Compact && (s.IntegratedGpuLoadPct > 0 || s.IntegratedGpuMemMb > 0))
            {
                AddMetricRow("GPU", string.Create(Inv, $"iGPU {s.IntegratedGpuLoadPct:F0}%"), string.Create(Inv, $"3D {s.IntegratedGpu3DPct:F0}% | {s.IntegratedGpuMemMb:F0}MB | dGPU 0W"), s.IntegratedGpuLoadPct, pal.AccentCpu);
            }
            else if (isGpuD3Compact)
            {
                AddMetricRow("GPU", "D3 Sleep", "RTD3 0W", 0, pal.TextMuted);
            }
            else
            {
                double dGpuPct = ResolveDiscreteGpuLoad(s);
                bool hasGpuTemp = _cfg.HudShowGpuTemp && s.GpuTempC > 1;
                string pri = hasGpuTemp ? string.Create(Inv, $"{ToUnitTemp(s.GpuTempC):F1}{TempUnitStr}") : string.Create(Inv, $"{dGpuPct:F0}%");
                var sec = new List<string>();
                if (_cfg.HudShowGpuLoad && hasGpuTemp)
                    sec.Add(string.Create(Inv, $"{dGpuPct:F0}%"));
                if (_cfg.HudShowGpuClock && s.GpuClockMhz > 0)
                    sec.Add(string.Create(Inv, $"{s.GpuClockMhz:F0} MHz"));
                if (_cfg.HudShowGpuPower && s.GpuPowerW > 0)
                    sec.Add(string.Create(Inv, $"{s.GpuPowerW:F1}W"));
                if (_cfg.HudShowGpuVram && s.GpuVramTotalMb > 0)
                    sec.Add(string.Create(Inv, $"{s.GpuVramUsedMb / 1024.0:F1}GB"));
                double barPct = hasGpuTemp ? (s.GpuTempC / 90.0) * 100.0 : dGpuPct;
                var barColor = hasGpuTemp ? TempColor(s.GpuTempC, 76, 84, pal.AccentGpu) : pal.AccentGpu;
                AddMetricRow("GPU", pri, string.Join(" | ", sec), barPct, barColor);
            }
        }

        AppendExtraTelemetryRows(root, s, pal);
        if (_cfg.HudShowSparkline)
            root.Children.Add(BuildSparklineBox(pal, 272, 34));
        if (_cfg.HudShowQuickControls && !_cfg.HudClickThrough)
            root.Children.Add(BuildQuickActionStrip(s, pal));
        return root;
    }

    private UIElement BuildHexAndCommandLayout(TelemetrySample s, HudPalette pal, bool expandedMode)
    {
        double cardWidth = expandedMode ? 356 : 318;
        var root = new StackPanel { Width = cardWidth };

        if (_cfg.HudShowHeader || !_cfg.HudClickThrough)
            root.Children.Add(BuildHeaderRow(s, pal));

        bool showCpuTile = _cfg.HudShowCpuTemp || _cfg.HudShowCpuLoad || _cfg.HudShowCpuClock || _cfg.HudShowCpuPower;
        bool showGpuTile = _cfg.HudShowGpuTemp || _cfg.HudShowGpuLoad || _cfg.HudShowGpuClock || _cfg.HudShowGpuPower;

        if (showCpuTile || showGpuTile)
        {
            var hexGrid = new UniformGrid
            {
                Columns = (showCpuTile && showGpuTile) ? 2 : 1,
                Margin = new Thickness(0, 2, 0, 5)
            };

            if (showCpuTile)
            {
                var cpuColor = TempColor(s.CpuTempC, 83, 92, pal.AccentCpu);
                string mainVal = _cfg.HudShowCpuTemp ? string.Create(Inv, $"{ToUnitTemp(s.CpuTempC):F0}°") : string.Create(Inv, $"{s.CpuLoadPct:F0}%");
                string subVal = _cfg.HudShowCpuLoad && _cfg.HudShowCpuTemp
                    ? string.Create(Inv, $"{s.CpuLoadPct:F0}%")
                    : (_cfg.HudShowCpuClock ? string.Create(Inv, $"{s.CpuClockMhz / 1000.0:F1}G") : "CPU");

                var metaLines = new List<string>();
                if (_cfg.HudShowCpuClock)
                    metaLines.Add(string.Create(Inv, $"{s.CpuClockMhz / 1000.0:F2} GHz"));
                if (_cfg.HudShowCpuPower)
                    metaLines.Add(string.Create(Inv, $"{s.CpuPowerW:F1} W"));

                hexGrid.Children.Add(BuildHexGaugeTile("CPU", mainVal, subVal, metaLines, s.CpuTempC, cpuColor, pal, expandedMode));
            }

            if (showGpuTile)
            {
                bool isGpuD3Hex = string.Equals(s.GpuPState, "D3 Sleep", StringComparison.OrdinalIgnoreCase);
                if (isGpuD3Hex && (s.IntegratedGpuLoadPct > 0 || s.IntegratedGpuMemMb > 0))
                {
                    var igpuMeta = new List<string> { "dGPU Sleep 0W", string.Create(Inv, $"{s.IntegratedGpuMemMb:F0} MB Shared") };
                    hexGrid.Children.Add(BuildHexGaugeTile("GPU", string.Create(Inv, $"{s.IntegratedGpuLoadPct:F0}%"), "iGPU", igpuMeta, s.IntegratedGpuLoadPct, pal.AccentCpu, pal, expandedMode));
                }
                else if (isGpuD3Hex)
                {
                    var d3Meta = new List<string> { "RTD3 0W", "Suspended" };
                    hexGrid.Children.Add(BuildHexGaugeTile("GPU", "D3", "SLEEP", d3Meta, 0, pal.TextMuted, pal, expandedMode));
                }
                else
                {
                    bool hasGpuTemp = _cfg.HudShowGpuTemp && s.GpuTempC > 1;
                    var gpuColor = hasGpuTemp ? TempColor(s.GpuTempC, 76, 84, pal.AccentGpu) : pal.AccentGpu;
                    double dGpuPct = ResolveDiscreteGpuLoad(s);
                    string mainVal = hasGpuTemp ? string.Create(Inv, $"{ToUnitTemp(s.GpuTempC):F0}°") : string.Create(Inv, $"{dGpuPct:F0}%");
                    string subVal = (_cfg.HudShowGpuLoad && hasGpuTemp)
                        ? string.Create(Inv, $"{dGpuPct:F0}%")
                        : (_cfg.HudShowGpuPower && s.GpuPowerW > 0 ? string.Create(Inv, $"{s.GpuPowerW:F0}W") : (hasGpuTemp ? "GPU" : "LOAD"));

                    var metaLines = new List<string>();
                    if (_cfg.HudShowGpuPower && s.GpuPowerW > 0)
                        metaLines.Add(string.Create(Inv, $"{s.GpuPowerW:F1} W"));
                    if (_cfg.HudShowGpuClock && s.GpuClockMhz > 0)
                        metaLines.Add(string.Create(Inv, $"{s.GpuClockMhz:F0} MHz"));
                    else if (_cfg.HudShowGpuVram && s.GpuVramTotalMb > 0)
                        metaLines.Add(string.Create(Inv, $"{s.GpuVramUsedMb:F0} MB"));
                    else if (s.GpuVramTotalMb > 0)
                        metaLines.Add(s.GpuPState);

                    double hexPct = hasGpuTemp ? (s.GpuTempC / 90.0) * 100.0 : dGpuPct;
                    hexGrid.Children.Add(BuildHexGaugeTile("GPU", mainVal, subVal, metaLines, hexPct, gpuColor, pal, expandedMode));
                }
            }

            root.Children.Add(hexGrid);
        }

        AppendExtraTelemetryRows(root, s, pal);
        if (_cfg.HudShowSparkline)
            root.Children.Add(BuildSparklineBox(pal, cardWidth - 4, expandedMode ? 48 : 34));
        if ((_cfg.HudShowQuickControls || expandedMode) && !_cfg.HudClickThrough)
            root.Children.Add(BuildQuickActionStrip(s, pal));
        return root;
    }

    private UIElement BuildHexGaugeTile(
        string title,
        string centerTop,
        string centerSub,
        List<string> metaLines,
        double pct0To100,
        System.Windows.Media.Color accent,
        HudPalette pal,
        bool expanded)
    {
        var box = new Border
        {
            Background = new SolidColorBrush(pal.InsetBg),
            BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(42, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(Math.Max(0, _cfg.HudCornerRadius - 4)),
            Padding = new Thickness(8, 7, 8, 7),
            Margin = new Thickness(2.5)
        };

        var outer = new StackPanel();
        var row = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

        double sz = expanded ? 62 : 54;
        var gaugeGrid = new Grid { Width = sz, Height = sz, Margin = new Thickness(0, 0, 8, 0) };
        var hexPts = new PointCollection
        {
            new(sz * 0.50, sz * 0.06),
            new(sz * 0.90, sz * 0.28),
            new(sz * 0.90, sz * 0.72),
            new(sz * 0.50, sz * 0.94),
            new(sz * 0.10, sz * 0.72),
            new(sz * 0.10, sz * 0.28)
        };
        var trackPoly = new Polygon
        {
            Points = hexPts,
            Stroke = new SolidColorBrush(System.Windows.Media.Color.FromArgb(48, 148, 163, 184)),
            StrokeThickness = 4.2,
            StrokeLineJoin = PenLineJoin.Round
        };
        double perimUnits = (sz * 2.7) / 4.2;
        double filled = Math.Clamp(pct0To100 / 100.0, 0.04, 1.0) * perimUnits;
        var arcPoly = new Polygon
        {
            Points = hexPts,
            Stroke = new SolidColorBrush(accent),
            StrokeThickness = 4.2,
            StrokeLineJoin = PenLineJoin.Round,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeDashArray = new DoubleCollection { filled, 200 }
        };

        var centerStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = System.Windows.HorizontalAlignment.Center };
        centerStack.Children.Add(MakeTxt(centerTop, expanded ? 14.5 : 13.5, pal.TextMain, bold: true, pal.DropShadowText, center: true));
        centerStack.Children.Add(MakeTxt(centerSub, 9.6, accent, bold: true, pal.DropShadowText, center: true));

        gaugeGrid.Children.Add(trackPoly);
        gaugeGrid.Children.Add(arcPoly);
        gaugeGrid.Children.Add(centerStack);

        var metaStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        metaStack.Children.Add(MakeTxt(title, 9.8, pal.TextMuted, bold: true, pal.DropShadowText));
        foreach (var line in metaLines.Take(2))
        {
            metaStack.Children.Add(MakeTxt(line, 11.2, pal.TextMain, bold: true, pal.DropShadowText));
        }

        row.Children.Add(gaugeGrid);
        row.Children.Add(metaStack);
        outer.Children.Add(row);

        if (_cfg.HudShowProgressBars)
        {
            var bar = BuildMiniBar(pct0To100, accent);
            bar.Margin = new Thickness(0, 6, 0, 0);
            outer.Children.Add(bar);
        }

        box.Child = outer;
        return box;
    }

    private void AppendExtraTelemetryRows(StackPanel root, TelemetrySample s, HudPalette pal)
    {
        var chips = new WrapPanel { Margin = new Thickness(0, 2, 0, 2) };

        void AddPill(string k, string v, System.Windows.Media.Color valCol)
        {
            var b = new Border
            {
                Background = new SolidColorBrush(pal.InsetBg),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(7, 3.5, 7, 3.5),
                Margin = new Thickness(2)
            };
            var sp = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
            sp.Children.Add(MakeTxt(k + " ", 9.8, pal.TextMuted, bold: true, pal.DropShadowText));
            sp.Children.Add(MakeTxt(v, 10.8, valCol, bold: true, pal.DropShadowText));
            b.Child = sp;
            chips.Children.Add(b);
        }

        bool hasFanRpm = s.CpuFanRpm > 0 || s.GpuFanRpm > 0;
        if (_cfg.HudShowFans && hasFanRpm)
        {
            string rpmText = FormatHudFanText(s);
            string f = (_cfg.HudShowNoiseDba && s.FanNoiseDba > 0)
                ? string.Create(Inv, $"{rpmText} | {s.FanNoiseDba:F0}dBA")
                : rpmText;
            AddPill("FANS", f, pal.AccentCpu);
        }
        else if (_cfg.HudShowNoiseDba && s.FanNoiseDba > 0)
        {
            AddPill("NOISE", string.Create(Inv, $"{s.FanNoiseDba:F1} dBA"), pal.TextMain);
        }

        if (_cfg.HudShowIgpuLoad && (s.IntegratedGpuLoadPct > 0 || s.IntegratedGpuMemMb > 0))
        {
            string igpuStr = s.IntegratedGpuMemMb > 0
                ? string.Create(Inv, $"{s.IntegratedGpuLoadPct:F0}% | {s.IntegratedGpuMemMb:F0}MB")
                : string.Create(Inv, $"{s.IntegratedGpuLoadPct:F0}%");
            AddPill("iGPU", igpuStr, System.Windows.Media.Color.FromRgb(56, 189, 248));
        }

        if (_cfg.HudShowRam)
            AddPill("RAM", string.Create(Inv, $"{s.RamUsedGb:F1}/{s.RamTotalGb:F0}G ({s.RamLoadPct:F0}%)"), pal.TextMain);

        if (_cfg.HudShowDiskIo)
        {
            string ssd = s.SsdTempC > 0 ? string.Create(Inv, $"{ToUnitTemp(s.SsdTempC):F0}° ") : "";
            AddPill("NVME", string.Create(Inv, $"{ssd}R{s.DiskReadMbps:F0}/W{s.DiskWriteMbps:F0}M"), pal.AccentGpu);
        }

        if (_cfg.HudShowNetwork)
            AddPill("NET", $"↓{FormatNetShort(s.NetRecvKbps)} ↑{FormatNetShort(s.NetSentKbps)}", pal.AccentCpu);

        if (_cfg.HudShowBatteryPower)
        {
            string pwr = string.Create(Inv, $"{s.CpuPowerW + s.GpuPowerW:F0}W Pkg | {(s.AcOnline ? "AC" : $"{s.BatteryPct:F0}%")}");
            AddPill("PWR", pwr, System.Windows.Media.Color.FromRgb(251, 191, 36));
        }

        if (chips.Children.Count > 0)
            root.Children.Add(chips);
    }

    private UIElement BuildSparklineBox(HudPalette pal, double width, double height)
    {
        var border = new Border
        {
            Background = new SolidColorBrush(pal.InsetBg),
            BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(35, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(7),
            Height = height,
            Margin = new Thickness(2, 4, 2, 2),
            ClipToBounds = true
        };

        var canvas = new Canvas { Width = width - 8, Height = height - 4 };
        if (_sparkHistory.Count >= 2)
        {
            double w = canvas.Width;
            double h = canvas.Height;
            var cpuPts = new PointCollection();
            var gpuStroke = new SolidColorBrush(pal.AccentGpu);
            gpuStroke.Freeze();
            var gpuRun = new PointCollection();
            int n = _sparkHistory.Count;
            void FlushGpuRun()
            {
                if (gpuRun.Count >= 2)
                {
                    canvas.Children.Add(new Polyline
                    {
                        Points = gpuRun,
                        Stroke = gpuStroke,
                        StrokeThickness = 1.5,
                        Opacity = 0.85
                    });
                }
                gpuRun = new PointCollection();
            }
            for (int i = 0; i < n; i++)
            {
                double x = (i / (double)Math.Max(1, n - 1)) * w;
                double cy = h - Math.Clamp((_sparkHistory[i].CpuT - 30.0) / 70.0, 0.05, 0.96) * h;
                cpuPts.Add(new System.Windows.Point(x, cy));
                if (_sparkHistory[i].GpuT > 1)
                {
                    double gy = h - Math.Clamp((_sparkHistory[i].GpuT - 25.0) / 70.0, 0.05, 0.96) * h;
                    gpuRun.Add(new System.Windows.Point(x, gy));
                }
                else
                {
                    FlushGpuRun();
                }
            }
            FlushGpuRun();
            var cpuStroke = new SolidColorBrush(pal.AccentCpu);
            cpuStroke.Freeze();
            canvas.Children.Add(new Polyline
            {
                Points = cpuPts,
                Stroke = cpuStroke,
                StrokeThickness = 1.8
            });
        }
        border.Child = canvas;
        return border;
    }

    private UIElement BuildQuickActionStrip(TelemetrySample s, HudPalette pal)
    {
        if (!_canControlFans)
        {
            var univGrid = new UniformGrid { Columns = 4, Margin = new Thickness(1, 5, 1, 0) };
            string winLow = (s.WindowsPowerPlan ?? "Balanced").ToLowerInvariant();
            bool isSaver = winLow.Contains("saver", StringComparison.Ordinal);
            bool isHigh = winLow.Contains("high", StringComparison.Ordinal) || winLow.Contains("ultimate", StringComparison.Ordinal);
            bool isBal = !isSaver && !isHigh;

            System.Windows.Controls.Button MakePlanBtn(string label, string guid, bool active)
            {
                var btn = BuildPillButton(
                    label,
                    active ? System.Windows.Media.Color.FromArgb(85, pal.AccentCpu.R, pal.AccentCpu.G, pal.AccentCpu.B) : pal.InsetBg,
                    active ? Colors.White : pal.TextMuted);
                btn.Click += (_, _) => _onQuickPowerPlan(guid);
                return btn;
            }

            univGrid.Children.Add(MakePlanBtn("Saver", "a1841308-3541-4fab-bc81-f71556f20b4a", isSaver));
            univGrid.Children.Add(MakePlanBtn("Balanced", "381b4222-f694-41f0-9685-ff5bb260df2e", isBal));
            univGrid.Children.Add(MakePlanBtn("High Perf", "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c", isHigh));
            var univRam = BuildPillButton("⚡ RAM", pal.InsetBg, pal.AccentGpu);
            univRam.ToolTip = "Purge Standby & Working Set Memory";
            univRam.Click += (_, _) => _onPurgeRam();
            univGrid.Children.Add(univRam);
            return univGrid;
        }

        var grid = new UniformGrid
        {
            Columns = 5,
            Margin = new Thickness(1, 5, 1, 0)
        };

        string curMode = (s.FanMode ?? "auto").ToLowerInvariant();
        bool isBoost = s.CoolerBoostActive || curMode == "cooler_boost";
        bool isPerf = !isBoost && (curMode == "performance" || (curMode == "auto" && (s.MsiScenarioId == 1 || s.MsiScenarioId == 5)));
        bool isQuiet = !isBoost && (curMode == "silent" || (curMode == "auto" && (s.MsiScenarioId == 3 || s.MsiScenarioId == 4)));
        bool isBalMode = !isBoost && !isPerf && !isQuiet && (curMode is "auto" or "balanced");

        System.Windows.Controls.Button MakeModeBtn(string label, string modeKey, bool active)
        {
            var btn = BuildPillButton(
                label,
                active ? System.Windows.Media.Color.FromArgb(85, pal.AccentCpu.R, pal.AccentCpu.G, pal.AccentCpu.B) : pal.InsetBg,
                active ? Colors.White : pal.TextMuted);
            btn.Click += (_, _) => _onQuickFanMode(modeKey);
            return btn;
        }

        grid.Children.Add(MakeModeBtn("Quiet", "silent", isQuiet));
        grid.Children.Add(MakeModeBtn("Balanced", "auto", isBalMode));
        grid.Children.Add(MakeModeBtn("Extreme", "performance", isPerf));
        grid.Children.Add(MakeModeBtn("Boost", "cooler_boost", isBoost));

        var ramBtn = BuildPillButton("⚡ RAM", pal.InsetBg, pal.AccentGpu);
        ramBtn.ToolTip = "Purge Standby & Working Set Memory";
        ramBtn.Click += (_, _) => _onPurgeRam();
        grid.Children.Add(ramBtn);

        return grid;
    }

    private UIElement BuildHeaderRow(TelemetrySample s, HudPalette pal)
    {
        var dock = new DockPanel { Margin = new Thickness(2, 0, 0, 5) };

        if (!_cfg.HudClickThrough)
        {
            var tb = BuildMicroToolbar(pal);
            DockPanel.SetDock(tb, Dock.Right);
            dock.Children.Add(tb);
        }

        var left = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (_cfg.HudShowHeader)
        {
            left.Children.Add(MakeTxt("CROSSSPACE", 9.6, pal.AccentCpu, bold: true, pal.DropShadowText));
            if (_cfg.HudShowProfileBadge)
            {
                string prof = s.CoolerBoostActive
                    ? "MAX BOOST"
                    : (!string.IsNullOrWhiteSpace(s.MsiPowerPlan) && !string.Equals(s.MsiPowerPlan, s.WindowsPowerPlan, StringComparison.OrdinalIgnoreCase)
                        ? s.MsiPowerPlan.ToUpperInvariant()
                        : s.WindowsPowerPlan.ToUpperInvariant());
                left.Children.Add(MakeTxt($"  |  {prof}", 9.4, pal.TextMuted, bold: true, pal.DropShadowText));
            }
        }
        dock.Children.Add(left);
        return dock;
    }

    private UIElement BuildMicroToolbar(HudPalette pal)
    {
        var sp = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

        var btnLayout = MakeIconBtn("⊞", "Cycle Layout (Blade / Compact / Hex Gauges / Pro Widget)", pal.TextMuted);
        btnLayout.Click += (_, _) =>
        {
            string[] order = { "blade", "compact", "gauges", "expanded" };
            int idx = Array.IndexOf(order, _cfg.HudLayout);
            string next = order[(idx + 1) % order.Length];
            _mutateAndSaveSettings(x => x.HudLayout = next);
        };

        var btnScale = MakeIconBtn("⤢", "Cycle Overlay Size (S / M / L / XL)", pal.TextMuted);
        btnScale.Click += (_, _) =>
        {
            double next = _cfg.HudScale < 0.95 ? 1.00 : _cfg.HudScale < 1.12 ? 1.18 : _cfg.HudScale < 1.30 ? 1.36 : 0.85;
            _mutateAndSaveSettings(x => x.HudScale = next);
        };

        var btnOp = MakeIconBtn("◐", "Cycle Background Opacity", pal.TextMuted);
        btnOp.Click += (_, _) =>
        {
            double next = _cfg.MiniHudOpacity > 0.82 ? 0.62 : _cfg.MiniHudOpacity > 0.50 ? 0.36 : 0.92;
            _mutateAndSaveSettings(x => x.MiniHudOpacity = next);
        };

        var btnCfg = MakeIconBtn("⚙", "Customize Overlay & Popups in CrossSpace", pal.AccentCpu);
        btnCfg.Click += (_, _) => _onOpenStudio();

        var btnClose = MakeIconBtn("✕", "Hide Overlay", pal.TextMuted);
        btnClose.Click += (_, _) => Close();

        sp.Children.Add(btnLayout);
        sp.Children.Add(btnScale);
        sp.Children.Add(btnOp);
        sp.Children.Add(btnCfg);
        sp.Children.Add(btnClose);
        return sp;
    }

    private static Grid BuildMiniBar(double pct, System.Windows.Media.Color col)
    {
        var track = new Grid
        {
            Height = 4.5,
            Margin = new Thickness(0, 2, 0, 0),
            ClipToBounds = true
        };
        track.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(3),
            Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(65, 100, 116, 139))
        });
        var fill = new Border
        {
            CornerRadius = new CornerRadius(3),
            Background = new SolidColorBrush(col),
            HorizontalAlignment = System.Windows.HorizontalAlignment.Left
        };
        track.SizeChanged += (_, e) =>
        {
            fill.Width = Math.Max(4, e.NewSize.Width * Math.Clamp(pct / 100.0, 0.03, 1.0));
        };
        track.Children.Add(fill);
        return track;
    }

    private static string FormatHudFanText(TelemetrySample s)
        => s.GpuFanRpm == 0
            ? string.Create(Inv, $"{s.CpuFanRpm} RPM")
            : string.Create(Inv, $"{s.CpuFanRpm}/{s.GpuFanRpm} RPM");

    private static double ResolveDiscreteGpuLoad(TelemetrySample s)
        => s.GpuVramTotalMb > 0 && (s.DiscreteGpuLoadPct > 0 || s.IntegratedGpuLoadPct > 0)
            ? s.DiscreteGpuLoadPct
            : s.GpuLoadPct;

    private static System.Windows.Media.Color TempColor(double c, double warn, double hot, System.Windows.Media.Color normal)
        => c >= hot ? System.Windows.Media.Color.FromRgb(251, 113, 133)
         : c >= warn ? System.Windows.Media.Color.FromRgb(251, 191, 36)
         : normal;

    private static TextBlock MakeTxt(string text, double size, System.Windows.Media.Color fg, bool bold, bool shadow, double width = double.NaN, bool center = false)
    {
        var tb = new TextBlock
        {
            Text = text,
            FontSize = size,
            Foreground = new SolidColorBrush(fg),
            FontFamily = new System.Windows.Media.FontFamily(bold ? "Segoe UI Semibold" : "Segoe UI"),
            VerticalAlignment = VerticalAlignment.Center,
            TextAlignment = center ? TextAlignment.Center : TextAlignment.Left
        };
        if (!double.IsNaN(width))
            tb.Width = width;
        if (shadow)
        {
            tb.Effect = new DropShadowEffect { Color = Colors.Black, BlurRadius = 4, ShadowDepth = 1, Opacity = 0.95 };
        }
        return tb;
    }

    private static System.Windows.Controls.Button MakeIconBtn(string icon, string tip, System.Windows.Media.Color fg)
    {
        var b = BuildPillButton(icon, System.Windows.Media.Color.FromArgb(0, 0, 0, 0), fg, padH: 5, padV: 2);
        b.ToolTip = tip;
        b.FontSize = 10.8;
        b.Margin = new Thickness(1, 0, 0, 0);
        return b;
    }

    private static System.Windows.Controls.Button BuildPillButton(
        string text,
        System.Windows.Media.Color bg,
        System.Windows.Media.Color fg,
        double padH = 4,
        double padV = 3)
    {
        var bf = new FrameworkElementFactory(typeof(Border));
        bf.SetValue(Border.CornerRadiusProperty, new CornerRadius(5));
        bf.SetValue(Border.BackgroundProperty, new SolidColorBrush(bg));
        bf.SetValue(Border.PaddingProperty, new Thickness(padH, padV, padH, padV));

        var cp = new FrameworkElementFactory(typeof(ContentPresenter));
        cp.SetValue(HorizontalAlignmentProperty, System.Windows.HorizontalAlignment.Center);
        cp.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        bf.AppendChild(cp);

        return new System.Windows.Controls.Button
        {
            Content = text,
            Template = new ControlTemplate(typeof(System.Windows.Controls.Button)) { VisualTree = bf },
            Foreground = new SolidColorBrush(fg),
            FontFamily = new System.Windows.Media.FontFamily("Segoe UI Semibold"),
            FontSize = 9.5,
            Margin = new Thickness(1.5, 0, 1.5, 0),
            Cursor = System.Windows.Input.Cursors.Hand
        };
    }
}
