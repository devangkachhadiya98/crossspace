using System.Globalization;
using System.Media;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Threading;

namespace CrossSpace.App.UI;

/// <summary>
/// Non-Activating Topmost Thermal &amp; Cooling Alert Popup.
/// Bypasses Windows Do Not Disturb with customizable screen corner, vector scaling,
/// sound toggle, auto-dismiss countdown bar, and quick recovery actions.
/// </summary>
public sealed class ThermalAlertBannerWindow : Window
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TOPMOST = 0x00000008;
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

    private readonly ScaleTransform _scaleTransform;
    private readonly TextBlock _headlineText;
    private readonly TextBlock _cpuValText;
    private readonly TextBlock _gpuValText;
    private readonly TextBlock _fanValText;
    private readonly Border _cpuBarFill;
    private readonly Border _gpuBarFill;
    private readonly TextBlock _subDetailText;
    private readonly System.Windows.Controls.Button _btnAutoPlan;
    private readonly System.Windows.Controls.Button _btnBoost;
    private readonly Border _countdownFill;
    private readonly Grid _countdownTrack;

    private DispatcherTimer? _dismissTimer;
    private double _dismissRemainingSec;
    private double _dismissTotalSec;
    private bool _dismissInitialized;
    private int _dismissConfiguredSec = -1;
    private AppSettings _cfg;
    private readonly bool _canControlFans;

    public ThermalAlertBannerWindow(
        AppSettings settings,
        bool canControlFans,
        Action onSwitchToPlanAuto,
        Action onEngageCoolerBoost,
        Action onSnoozeTenMinutes,
        Action onOpenFanStudio)
    {
        _cfg = settings;
        _canControlFans = canControlFans;
        Title = "CrossSpace Priority Thermal Alert";
        SizeToContent = SizeToContent.WidthAndHeight;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = System.Windows.Media.Brushes.Transparent;
        Topmost = true;
        ShowActivated = false;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;

        _scaleTransform = new ScaleTransform(_cfg.AlertScale, _cfg.AlertScale);

        var cardBorder = new Border
        {
            Width = 430,
            Margin = new Thickness(10),
            LayoutTransform = _scaleTransform,
            CornerRadius = new CornerRadius(Math.Max(6, _cfg.HudCornerRadius)),
            Background = new LinearGradientBrush(
                System.Windows.Media.Color.FromArgb(250, 18, 14, 28),
                System.Windows.Media.Color.FromArgb(250, 10, 14, 24),
                50),
            BorderBrush = new LinearGradientBrush(
                System.Windows.Media.Color.FromRgb(244, 63, 94),
                System.Windows.Media.Color.FromRgb(245, 158, 11),
                20),
            BorderThickness = new Thickness(1.6),
            Padding = new Thickness(16, 13, 16, 13),
            Effect = new DropShadowEffect
            {
                Color = Colors.Black,
                BlurRadius = 20,
                ShadowDepth = 4,
                Opacity = 0.72
            }
        };

        var rootStack = new StackPanel();

        var topRow = new DockPanel { Margin = new Thickness(0, 0, 0, 7) };
        var dismissBtn = BuildActionButton("✕", System.Windows.Media.Color.FromArgb(0, 0, 0, 0), System.Windows.Media.Color.FromRgb(148, 163, 184), false, 6, 2);
        dismissBtn.Click += (_, _) => Close();
        DockPanel.SetDock(dismissBtn, Dock.Right);

        var badgeBorder = new Border
        {
            CornerRadius = new CornerRadius(6),
            Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(52, 244, 63, 94)),
            BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(90, 244, 63, 94)),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(8, 2.5, 8, 2.5),
            HorizontalAlignment = System.Windows.HorizontalAlignment.Left
        };
        badgeBorder.Child = new TextBlock
        {
            Text = "⚡ CROSSSPACE THERMAL GUARD | DND PRIORITY",
            Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(253, 164, 175)),
            FontFamily = new System.Windows.Media.FontFamily("Segoe UI Semibold"),
            FontSize = 10.2
        };
        topRow.Children.Add(dismissBtn);
        topRow.Children.Add(badgeBorder);

        _headlineText = new TextBlock
        {
            Text = "High Temperature Detected",
            Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(248, 250, 252)),
            FontFamily = new System.Windows.Media.FontFamily("Segoe UI Semibold"),
            FontSize = 14.2,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8)
        };

        var kpiGrid = new UniformGrid { Columns = 3, Margin = new Thickness(0, 0, 0, 9) };
        kpiGrid.Children.Add(MakeMetricPod("CPU TEMP", out _cpuValText, out _cpuBarFill, System.Windows.Media.Color.FromRgb(251, 113, 133)));
        kpiGrid.Children.Add(MakeMetricPod("GPU TEMP", out _gpuValText, out _gpuBarFill, System.Windows.Media.Color.FromRgb(251, 191, 36)));
        kpiGrid.Children.Add(MakeMetricPod("FAN SPEED", out _fanValText, out _, System.Windows.Media.Color.FromRgb(56, 189, 248)));

        _subDetailText = new TextBlock
        {
            Text = "System temperatures have exceeded the configured threshold.",
            Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(165, 180, 203)),
            FontFamily = new System.Windows.Media.FontFamily("Segoe UI"),
            FontSize = 11.4,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 11)
        };

        var actionsPanel = new WrapPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };

        _btnAutoPlan = BuildActionButton(
            canControlFans ? "↻ Restore Auto" : "↻ Balanced Plan",
            System.Windows.Media.Color.FromRgb(2, 132, 199),
            Colors.White,
            bold: true);
        _btnAutoPlan.Click += (_, _) => { onSwitchToPlanAuto(); Close(); };

        _btnBoost = BuildActionButton(
            "🌪 Max Boost",
            System.Windows.Media.Color.FromArgb(55, 245, 158, 11),
            System.Windows.Media.Color.FromRgb(253, 224, 71),
            bold: true);
        _btnBoost.Click += (_, _) => { onEngageCoolerBoost(); Close(); };
        if (!canControlFans)
            _btnBoost.Visibility = Visibility.Collapsed;

        var btnSnooze = BuildActionButton(
            "⏱ Snooze 10m",
            System.Windows.Media.Color.FromArgb(35, 148, 163, 184),
            System.Windows.Media.Color.FromRgb(203, 213, 225),
            bold: false);
        btnSnooze.Click += (_, _) => { onSnoozeTenMinutes(); Close(); };

        var btnOpen = BuildActionButton(
            "⚙ Cooling",
            System.Windows.Media.Color.FromArgb(35, 148, 163, 184),
            System.Windows.Media.Color.FromRgb(203, 213, 225),
            bold: false);
        btnOpen.Click += (_, _) => { onOpenFanStudio(); Close(); };

        actionsPanel.Children.Add(_btnAutoPlan);
        actionsPanel.Children.Add(_btnBoost);
        actionsPanel.Children.Add(btnSnooze);
        actionsPanel.Children.Add(btnOpen);

        _countdownTrack = new Grid
        {
            Height = 3.5,
            Margin = new Thickness(0, 8, 0, 0),
            Visibility = Visibility.Collapsed
        };
        _countdownTrack.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(2),
            Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(50, 148, 163, 184))
        });
        _countdownFill = new Border
        {
            CornerRadius = new CornerRadius(2),
            Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(56, 189, 248)),
            HorizontalAlignment = System.Windows.HorizontalAlignment.Left,
            Width = 394
        };
        _countdownTrack.Children.Add(_countdownFill);

        rootStack.Children.Add(topRow);
        rootStack.Children.Add(_headlineText);
        rootStack.Children.Add(kpiGrid);
        rootStack.Children.Add(_subDetailText);
        rootStack.Children.Add(actionsPanel);
        rootStack.Children.Add(_countdownTrack);

        cardBorder.Child = rootStack;
        Content = cardBorder;

        MouseLeftButtonDown += (_, e) =>
        {
            if (e.OriginalSource is DependencyObject dep && IsInsideInteractiveButton(dep))
                return;
            if (e.ButtonState == MouseButtonState.Pressed)
            {
                try
                {
                    DragMove();
                }
                catch { }
            }
        };

        Loaded += (_, _) => EnsureTopmostAndPositioned();
        SourceInitialized += OnSourceInitialized;
        SizeChanged += (_, _) => ApplyAlertPosition();
        Closed += (_, _) => _dismissTimer?.Stop();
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

    private void EnsureTopmostAndPositioned()
    {
        ApplyAlertPosition();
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

    private static Border MakeMetricPod(string label, out TextBlock valBlock, out Border barFill, System.Windows.Media.Color col)
    {
        var pod = new Border
        {
            Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(145, 8, 12, 22)),
            BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(35, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(8, 6, 8, 6),
            Margin = new Thickness(2)
        };
        var sp = new StackPanel();
        sp.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 9.2,
            Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(148, 163, 184)),
            FontFamily = new System.Windows.Media.FontFamily("Segoe UI Semibold")
        });
        valBlock = new TextBlock
        {
            Text = "--",
            FontSize = 13.5,
            Foreground = new SolidColorBrush(col),
            FontFamily = new System.Windows.Media.FontFamily("Segoe UI Semibold"),
            Margin = new Thickness(0, 1, 0, 4)
        };
        sp.Children.Add(valBlock);

        var track = new Grid { Height = 3.5 };
        track.Children.Add(new Border { CornerRadius = new CornerRadius(2), Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(55, 100, 116, 139)) });
        barFill = new Border { CornerRadius = new CornerRadius(2), Background = new SolidColorBrush(col), HorizontalAlignment = System.Windows.HorizontalAlignment.Left, Width = 60 };
        track.Children.Add(barFill);
        sp.Children.Add(track);

        pod.Child = sp;
        return pod;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            int exStyle = GetWindowLong(hwnd, GWL_EXSTYLE);
            _ = SetWindowLong(hwnd, GWL_EXSTYLE, exStyle | WS_EX_TOPMOST | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW);
            _ = SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);
            ApplyAlertPosition();
        }
        catch { }
    }

    public void ApplyAlertPosition()
    {
        var work = SystemParameters.WorkArea;
        double w = ActualWidth > 40 ? ActualWidth : 450 * _cfg.AlertScale;
        double h = ActualHeight > 40 ? ActualHeight : 230 * _cfg.AlertScale;

        switch (_cfg.AlertPosition)
        {
            case "top_right":
                Left = Math.Max(work.Left + 12, work.Right - w - 16);
                Top = work.Top + 16;
                break;
            case "top_center":
                Left = work.Left + Math.Max(12, (work.Width - w) / 2.0);
                Top = work.Top + 14;
                break;
            case "bottom_left":
                Left = work.Left + 16;
                Top = Math.Max(work.Top + 12, work.Bottom - h - 16);
                break;
            default:
                Left = Math.Max(work.Left + 12, work.Right - w - 16);
                Top = Math.Max(work.Top + 12, work.Bottom - h - 16);
                break;
        }
    }

    public void UpdateAlertContent(AppSettings cfg, string headline, string detail, TelemetrySample s, FanControlState fanState, bool playChime)
    {
        _cfg = cfg;
        _scaleTransform.ScaleX = _cfg.AlertScale;
        _scaleTransform.ScaleY = _cfg.AlertScale;

        bool useF = _cfg.TempUnit == "F";
        double cpuDisp = useF ? (s.CpuTempC * 9 / 5 + 32) : s.CpuTempC;
        double gpuDisp = useF ? (s.GpuTempC * 9 / 5 + 32) : s.GpuTempC;
        string sym = useF ? "°F" : "°C";

        _headlineText.Text = headline;
        _cpuValText.Text = string.Create(Inv, $"{cpuDisp:F1} {sym}");
        _gpuValText.Text = s.GpuTempC > 1 ? string.Create(Inv, $"{gpuDisp:F1} {sym}") : "N/A";
        _fanValText.Text = (s.CpuFanRpm > 0 || s.GpuFanRpm > 0)
            ? string.Create(Inv, $"{s.CpuFanRpm}/{s.GpuFanRpm}")
            : "BIOS Auto";

        _cpuBarFill.Width = Math.Clamp(s.CpuTempC / 100.0, 0.08, 1.0) * 112.0;
        _gpuBarFill.Width = s.GpuTempC > 1 ? Math.Clamp(s.GpuTempC / 90.0, 0.08, 1.0) * 112.0 : 8.0;

        _subDetailText.Text = _canControlFans
            ? $"{detail}  |  Active: {fanState.ModeLabel}"
            : $"{detail}  |  Plan: {s.WindowsPowerPlan}";
        _btnAutoPlan.Content = _canControlFans
            ? $"↻ Auto ({s.WindowsPowerPlan})"
            : "↻ Balanced Plan";

        if (!_dismissInitialized || playChime || _dismissConfiguredSec != _cfg.AlertAutoDismissSec)
        {
            ConfigureAutoDismiss(_cfg.AlertAutoDismissSec);
            _dismissInitialized = true;
            _dismissConfiguredSec = _cfg.AlertAutoDismissSec;
        }
        ApplyAlertPosition();

        if (playChime && _cfg.AlertSoundEnabled)
        {
            try
            {
                SystemSounds.Exclamation.Play();
            }
            catch { }
        }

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

    private void ConfigureAutoDismiss(int seconds)
    {
        _dismissTimer?.Stop();
        if (seconds <= 0)
        {
            _countdownTrack.Visibility = Visibility.Collapsed;
            return;
        }

        _dismissTotalSec = seconds;
        _dismissRemainingSec = seconds;
        _countdownFill.Width = 394;
        _countdownTrack.Visibility = Visibility.Visible;

        _dismissTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _dismissTimer.Tick += (_, _) =>
        {
            _dismissRemainingSec -= 0.2;
            if (_dismissRemainingSec <= 0)
            {
                _dismissTimer.Stop();
                Close();
                return;
            }
            _countdownFill.Width = Math.Max(4, (_dismissRemainingSec / _dismissTotalSec) * 394.0);
        };
        _dismissTimer.Start();
    }

    protected override void OnClosed(EventArgs e)
    {
        _dismissTimer?.Stop();
        _dismissTimer = null;
        base.OnClosed(e);
    }

    private static System.Windows.Controls.Button BuildActionButton(
        string text,
        System.Windows.Media.Color bg,
        System.Windows.Media.Color fg,
        bool bold,
        double padH = 10,
        double padV = 6)
    {
        var borderFactory = new FrameworkElementFactory(typeof(Border));
        borderFactory.SetValue(Border.CornerRadiusProperty, new CornerRadius(7));
        borderFactory.SetValue(Border.BackgroundProperty, new SolidColorBrush(bg));
        borderFactory.SetValue(Border.BorderBrushProperty, new SolidColorBrush(System.Windows.Media.Color.FromArgb(bg.A > 0 ? (byte)75 : (byte)0, 255, 255, 255)));
        borderFactory.SetValue(Border.BorderThicknessProperty, new Thickness(bg.A > 0 ? 1 : 0));
        borderFactory.SetValue(Border.PaddingProperty, new Thickness(padH, padV, padH, padV));

        var cpFactory = new FrameworkElementFactory(typeof(ContentPresenter));
        cpFactory.SetValue(HorizontalAlignmentProperty, System.Windows.HorizontalAlignment.Center);
        cpFactory.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        borderFactory.AppendChild(cpFactory);

        return new System.Windows.Controls.Button
        {
            Content = text,
            Template = new ControlTemplate(typeof(System.Windows.Controls.Button)) { VisualTree = borderFactory },
            Foreground = new SolidColorBrush(fg),
            FontFamily = new System.Windows.Media.FontFamily(bold ? "Segoe UI Semibold" : "Segoe UI"),
            FontSize = 11.4,
            Margin = new Thickness(0, 0, 6, 4),
            Cursor = System.Windows.Input.Cursors.Hand
        };
    }
}
