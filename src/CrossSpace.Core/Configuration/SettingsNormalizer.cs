using CrossSpace.Core.Models;

namespace CrossSpace.Core.Configuration;

/// <summary>
/// Normalizes and clamps <see cref="AppSettings"/> values read from disk or UI forms.
/// </summary>
public static class SettingsNormalizer
{
    public static readonly IReadOnlySet<string> ValidThemes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "obsidian", "crimson", "oled", "cyberpunk", "aurora", "titanium", "sakura", "daylight"
    };

    public static readonly IReadOnlySet<string> ValidHudStyles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "cyber_glass", "neon_pulse", "oled_stealth", "esports_minimal", "crimson_tactical", "match_app"
    };

    public static readonly IReadOnlySet<string> ValidHudLayouts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "blade", "compact", "gauges", "expanded"
    };

    public static readonly IReadOnlySet<string> ValidHudPositions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "top_left", "top_center", "top_right", "bottom_left", "bottom_right", "custom"
    };

    public static readonly IReadOnlySet<string> ValidAlertPositions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "bottom_right", "top_right", "top_center", "bottom_left"
    };

    public static AppSettings Normalize(AppSettings? raw)
    {
        var s = raw ?? new AppSettings();

        s.SamplingIntervalMs = Math.Clamp(s.SamplingIntervalMs, 500, 60_000);
        s.RetentionDays = Math.Clamp(s.RetentionDays, 0, 3650);
        s.Theme = NormalizeTheme(s.Theme);
        s.TempUnit = string.Equals((s.TempUnit ?? "C").Trim(), "F", StringComparison.OrdinalIgnoreCase) ? "F" : "C";
        s.NetUnit = string.Equals((s.NetUnit ?? "mbps").Trim(), "auto", StringComparison.OrdinalIgnoreCase) ? "auto" : "mbps";

        string tray = (s.TrayBadgeMode ?? "cpu").Trim().ToLowerInvariant();
        s.TrayBadgeMode = tray is "gpu" or "logo" ? tray : "cpu";

        string fanMode = (s.FanMode ?? "auto").Trim().ToLowerInvariant();
        s.FanMode = fanMode is "silent" or "balanced" or "performance" or "cooler_boost" or "manual" or "custom" ? fanMode : "auto";
        s.MsiScenarioMode = Math.Clamp(s.MsiScenarioMode, 0, 5);
        s.ManualCpuFanPct = Math.Clamp(s.ManualCpuFanPct, 20, 100);
        s.ManualGpuFanPct = Math.Clamp(s.ManualGpuFanPct, 20, 100);

        s.CustomCpuTemps = NormalizeTempCurve(s.CustomCpuTemps, new[] { 40, 55, 64, 73, 80, 88 });
        s.CustomCpuDuties = NormalizeDutyCurve(s.CustomCpuDuties, new[] { 35, 44, 54, 65, 78, 92 });
        s.CustomGpuTemps = NormalizeTempCurve(s.CustomGpuTemps, new[] { 40, 55, 61, 68, 75, 83 });
        s.CustomGpuDuties = NormalizeDutyCurve(s.CustomGpuDuties, new[] { 0, 42, 52, 64, 78, 92 });

        s.LowFanAlertCpuC = ClampFinite(s.LowFanAlertCpuC, 65.0, 98.0, 86.0);
        s.LowFanAlertGpuC = ClampFinite(s.LowFanAlertGpuC, 60.0, 95.0, 82.0);
        s.CpuAlertTempC = ClampFinite(s.CpuAlertTempC, 70.0, 102.0, 92.0);
        s.GpuAlertTempC = ClampFinite(s.GpuAlertTempC, 65.0, 95.0, 85.0);
        s.AutoCoolDownTriggerC = ClampFinite(s.AutoCoolDownTriggerC, 85.0, 102.0, 97.0);

        s.MiniHudOpacity = Math.Round(ClampFinite(s.MiniHudOpacity, 0.25, 1.0, 0.90), 2);
        s.HudScale = Math.Round(ClampFinite(s.HudScale, 0.70, 1.60, 1.0), 2);
        s.HudCornerRadius = Math.Clamp(s.HudCornerRadius, 0, 28);

        if (!double.IsFinite(s.HudCustomX))
        {
            s.HudCustomX = -1;
        }
        else if (s.HudCustomX != -1)
        {
            s.HudCustomX = Math.Round(Math.Clamp(s.HudCustomX, -10_000.0, 10_000.0), 1);
        }

        if (!double.IsFinite(s.HudCustomY))
        {
            s.HudCustomY = -1;
        }
        else if (s.HudCustomY != -1)
        {
            s.HudCustomY = Math.Round(Math.Clamp(s.HudCustomY, -10_000.0, 10_000.0), 1);
        }

        string hLayout = (s.HudLayout ?? "gauges").Trim().ToLowerInvariant();
        s.HudLayout = ValidHudLayouts.Contains(hLayout) ? hLayout : "gauges";

        s.HudStyle = NormalizeHudStyle(s.HudStyle);

        string hPos = (s.HudPosition ?? "top_right").Trim().ToLowerInvariant();
        s.HudPosition = ValidHudPositions.Contains(hPos) ? hPos : "top_right";

        string aPos = (s.AlertPosition ?? "bottom_right").Trim().ToLowerInvariant();
        s.AlertPosition = ValidAlertPositions.Contains(aPos) ? aPos : "bottom_right";

        s.AlertScale = Math.Round(ClampFinite(s.AlertScale, 0.75, 1.40, 1.0), 2);
        s.AlertAutoDismissSec = Math.Clamp(s.AlertAutoDismissSec, 0, 300);

        return s;
    }

    public static AppSettings Clone(AppSettings? src)
    {
        if (src == null)
        {
            return new AppSettings();
        }

        return new AppSettings
        {
            SamplingIntervalMs = src.SamplingIntervalMs,
            RetentionDays = src.RetentionDays,
            Theme = src.Theme,
            TempUnit = src.TempUnit,
            NetUnit = src.NetUnit,
            TrayBadgeMode = src.TrayBadgeMode,
            DynamicTrayTempIcon = src.DynamicTrayTempIcon,
            FanMode = src.FanMode,
            MsiScenarioMode = src.MsiScenarioMode,
            ManualCpuFanPct = src.ManualCpuFanPct,
            ManualGpuFanPct = src.ManualGpuFanPct,
            CustomCpuTemps = src.CustomCpuTemps != null ? (int[])src.CustomCpuTemps.Clone() : new[] { 40, 55, 64, 73, 80, 88 },
            CustomCpuDuties = src.CustomCpuDuties != null ? (int[])src.CustomCpuDuties.Clone() : new[] { 35, 44, 54, 65, 78, 92 },
            CustomGpuTemps = src.CustomGpuTemps != null ? (int[])src.CustomGpuTemps.Clone() : new[] { 40, 55, 61, 68, 75, 83 },
            CustomGpuDuties = src.CustomGpuDuties != null ? (int[])src.CustomGpuDuties.Clone() : new[] { 0, 42, 52, 64, 78, 92 },
            SyncFanWithPowerPlan = src.SyncFanWithPowerPlan,
            EnableAlerts = src.EnableAlerts,
            EnableDndOverlayAlert = src.EnableDndOverlayAlert,
            LowFanWarningEnabled = src.LowFanWarningEnabled,
            LowFanAlertCpuC = src.LowFanAlertCpuC,
            LowFanAlertGpuC = src.LowFanAlertGpuC,
            CpuAlertTempC = src.CpuAlertTempC,
            GpuAlertTempC = src.GpuAlertTempC,
            AutoRestoreFanOnCriticalTemp = src.AutoRestoreFanOnCriticalTemp,
            MinimizeToTrayOnClose = src.MinimizeToTrayOnClose,
            StartWithWindows = src.StartWithWindows,
            CheckForUpdatesOnStartup = src.CheckForUpdatesOnStartup,
            FirstRunSetupCompleted = src.FirstRunSetupCompleted,
            AdminElevationDeclined = src.AdminElevationDeclined,
            MiniHudOpacity = src.MiniHudOpacity,
            AutoCoolDownPlanOnCriticalTemp = src.AutoCoolDownPlanOnCriticalTemp,
            AutoCoolDownTriggerC = src.AutoCoolDownTriggerC,
            AutoBalancedOnBattery = src.AutoBalancedOnBattery,
            HudLayout = src.HudLayout,
            HudStyle = src.HudStyle,
            HudScale = src.HudScale,
            HudCornerRadius = src.HudCornerRadius,
            HudPosition = src.HudPosition,
            HudCustomX = src.HudCustomX,
            HudCustomY = src.HudCustomY,
            HudClickThrough = src.HudClickThrough,
            HudAutoShowOnLoad = src.HudAutoShowOnLoad,
            HudShowHeader = src.HudShowHeader,
            HudShowCpuTemp = src.HudShowCpuTemp,
            HudShowCpuLoad = src.HudShowCpuLoad,
            HudShowCpuClock = src.HudShowCpuClock,
            HudShowCpuPower = src.HudShowCpuPower,
            HudShowGpuTemp = src.HudShowGpuTemp,
            HudShowGpuLoad = src.HudShowGpuLoad,
            HudShowIgpuLoad = src.HudShowIgpuLoad,
            HudShowGpuClock = src.HudShowGpuClock,
            HudShowGpuPower = src.HudShowGpuPower,
            HudShowGpuVram = src.HudShowGpuVram,
            HudShowFans = src.HudShowFans,
            HudShowNoiseDba = src.HudShowNoiseDba,
            HudShowRam = src.HudShowRam,
            HudShowDiskIo = src.HudShowDiskIo,
            HudShowNetwork = src.HudShowNetwork,
            HudShowBatteryPower = src.HudShowBatteryPower,
            HudShowProfileBadge = src.HudShowProfileBadge,
            HudShowProgressBars = src.HudShowProgressBars,
            HudShowSparkline = src.HudShowSparkline,
            HudShowQuickControls = src.HudShowQuickControls,
            AlertPosition = src.AlertPosition,
            AlertScale = src.AlertScale,
            AlertAutoDismissSec = src.AlertAutoDismissSec,
            AlertSoundEnabled = src.AlertSoundEnabled
        };
    }

    private static double ClampFinite(double value, double min, double max, double fallback)
        => double.IsFinite(value) ? Math.Clamp(value, min, max) : fallback;

    public static string NormalizeTheme(string? theme)
    {
        if (string.IsNullOrWhiteSpace(theme))
        {
            return "obsidian";
        }

        string lower = theme.Trim().ToLowerInvariant();
        if (lower == "emerald")
        {
            return "aurora";
        }

        return ValidThemes.Contains(lower) ? lower : "obsidian";
    }

    public static string NormalizeHudStyle(string? style)
    {
        if (string.IsNullOrWhiteSpace(style))
        {
            return "cyber_glass";
        }

        string lower = style.Trim().ToLowerInvariant();
        return ValidHudStyles.Contains(lower) ? lower : "cyber_glass";
    }

    private static int[] NormalizeTempCurve(int[]? input, int[] fallback)
    {
        if (input == null || input.Length != 6)
        {
            return (int[])fallback.Clone();
        }

        var result = new int[6];
        for (int i = 0; i < 6; i++)
        {
            int clamped = Math.Clamp(input[i], 25, 100);
            if (i > 0 && clamped < result[i - 1])
            {
                clamped = result[i - 1];
            }

            result[i] = clamped;
        }

        return result;
    }

    private static int[] NormalizeDutyCurve(int[]? input, int[] fallback)
    {
        if (input == null || input.Length != 6)
        {
            return (int[])fallback.Clone();
        }

        var result = new int[6];
        for (int i = 0; i < 6; i++)
        {
            int clamped = Math.Clamp(input[i], 0, 100);
            if (i > 0 && clamped < result[i - 1])
            {
                clamped = result[i - 1];
            }

            result[i] = clamped;
        }

        return result;
    }
}
