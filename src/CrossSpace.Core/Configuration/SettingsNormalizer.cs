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
        s.TempUnit = string.Equals(s.TempUnit, "F", StringComparison.OrdinalIgnoreCase) ? "F" : "C";
        s.NetUnit = string.Equals(s.NetUnit, "auto", StringComparison.OrdinalIgnoreCase) ? "auto" : "mbps";

        string tray = (s.TrayBadgeMode ?? "cpu").ToLowerInvariant();
        s.TrayBadgeMode = tray is "gpu" or "logo" ? tray : "cpu";

        string fanMode = (s.FanMode ?? "auto").ToLowerInvariant();
        s.FanMode = fanMode is "silent" or "balanced" or "performance" or "cooler_boost" or "manual" or "custom" ? fanMode : "auto";
        s.MsiScenarioMode = Math.Clamp(s.MsiScenarioMode, 0, 5);
        s.ManualCpuFanPct = Math.Clamp(s.ManualCpuFanPct, 20, 100);
        s.ManualGpuFanPct = Math.Clamp(s.ManualGpuFanPct, 20, 100);

        s.CustomCpuTemps = NormalizeTempCurve(s.CustomCpuTemps, new[] { 40, 55, 64, 73, 80, 88 });
        s.CustomCpuDuties = NormalizeDutyCurve(s.CustomCpuDuties, new[] { 35, 44, 54, 65, 78, 92 });
        s.CustomGpuTemps = NormalizeTempCurve(s.CustomGpuTemps, new[] { 40, 55, 61, 68, 75, 83 });
        s.CustomGpuDuties = NormalizeDutyCurve(s.CustomGpuDuties, new[] { 0, 42, 52, 64, 78, 92 });

        s.LowFanAlertCpuC = Math.Clamp(s.LowFanAlertCpuC, 65.0, 98.0);
        s.LowFanAlertGpuC = Math.Clamp(s.LowFanAlertGpuC, 60.0, 95.0);
        s.CpuAlertTempC = Math.Clamp(s.CpuAlertTempC, 70.0, 102.0);
        s.GpuAlertTempC = Math.Clamp(s.GpuAlertTempC, 65.0, 95.0);
        s.AutoCoolDownTriggerC = Math.Clamp(s.AutoCoolDownTriggerC, 85.0, 102.0);

        s.MiniHudOpacity = Math.Round(Math.Clamp(s.MiniHudOpacity, 0.25, 1.0), 2);
        s.HudScale = Math.Round(Math.Clamp(s.HudScale, 0.70, 1.60), 2);
        s.HudCornerRadius = Math.Clamp(s.HudCornerRadius, 0, 28);

        string hLayout = (s.HudLayout ?? "gauges").ToLowerInvariant();
        s.HudLayout = ValidHudLayouts.Contains(hLayout) ? hLayout : "gauges";

        s.HudStyle = NormalizeHudStyle(s.HudStyle);

        string hPos = (s.HudPosition ?? "top_right").ToLowerInvariant();
        s.HudPosition = ValidHudPositions.Contains(hPos) ? hPos : "top_right";

        string aPos = (s.AlertPosition ?? "bottom_right").ToLowerInvariant();
        s.AlertPosition = ValidAlertPositions.Contains(aPos) ? aPos : "bottom_right";

        s.AlertScale = Math.Round(Math.Clamp(s.AlertScale, 0.75, 1.40), 2);
        s.AlertAutoDismissSec = Math.Clamp(s.AlertAutoDismissSec, 0, 300);

        return s;
    }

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
