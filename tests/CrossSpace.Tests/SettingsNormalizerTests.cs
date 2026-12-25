using CrossSpace.Core.Configuration;
using CrossSpace.Core.Models;
using Xunit;

namespace CrossSpace.Tests;

public sealed class SettingsNormalizerTests
{
    [Fact]
    public void DefaultsMatchPoliteOfflineBehavior()
    {
        var s = SettingsNormalizer.Normalize(null);

        Assert.False(s.StartWithWindows);
        Assert.False(s.CheckForUpdatesOnStartup);
        Assert.Equal("obsidian", s.Theme);
        Assert.Equal("cyber_glass", s.HudStyle);
        Assert.Equal("gauges", s.HudLayout);
        Assert.Equal("top_right", s.HudPosition);
        Assert.Equal("C", s.TempUnit);
        Assert.Equal("mbps", s.NetUnit);
        Assert.Equal(2000, s.SamplingIntervalMs);
    }

    [Theory]
    [InlineData(10, 500)]
    [InlineData(999999, 60000)]
    [InlineData(2500, 2500)]
    public void ClampsSamplingInterval(int input, int expected)
    {
        var s = SettingsNormalizer.Normalize(new AppSettings { SamplingIntervalMs = input });
        Assert.Equal(expected, s.SamplingIntervalMs);
    }

    [Theory]
    [InlineData("emerald", "aurora")]
    [InlineData("CRYSTAL_UNKNOWN", "obsidian")]
    [InlineData("DAYLIGHT", "daylight")]
    [InlineData("crimson", "crimson")]
    public void NormalizesThemesSafely(string raw, string expected)
    {
        var s = SettingsNormalizer.Normalize(new AppSettings { Theme = raw });
        Assert.Equal(expected, s.Theme);
    }

    [Theory]
    [InlineData("neon_pulse", "neon_pulse")]
    [InlineData("unknown_skin", "cyber_glass")]
    [InlineData("oled_stealth", "oled_stealth")]
    public void NormalizesHudStylesSafely(string raw, string expected)
    {
        var s = SettingsNormalizer.Normalize(new AppSettings { HudStyle = raw });
        Assert.Equal(expected, s.HudStyle);
    }

    [Fact]
    public void ClampsOverlayAndAlertGeometry()
    {
        var s = SettingsNormalizer.Normalize(new AppSettings
        {
            MiniHudOpacity = 0.05,
            HudScale = 3.0,
            HudCornerRadius = 99,
            AlertScale = 0.1,
            AlertAutoDismissSec = 500,
            CpuAlertTempC = 40,
            GpuAlertTempC = 140
        });

        Assert.Equal(0.25, s.MiniHudOpacity);
        Assert.Equal(1.60, s.HudScale);
        Assert.Equal(28, s.HudCornerRadius);
        Assert.Equal(0.75, s.AlertScale);
        Assert.Equal(300, s.AlertAutoDismissSec);
        Assert.Equal(70.0, s.CpuAlertTempC);
        Assert.Equal(95.0, s.GpuAlertTempC);
    }

    [Fact]
    public void NormalizesOutOfOrderFanCurvesMonotonically()
    {
        var s = SettingsNormalizer.Normalize(new AppSettings
        {
            CustomCpuTemps = new[] { 60, 50, 55, 70, 65, 110 },
            CustomCpuDuties = new[] { 40, 30, 50, 45, 90, 120 }
        });

        Assert.Equal(6, s.CustomCpuTemps.Length);
        Assert.Equal(new[] { 60, 60, 60, 70, 70, 100 }, s.CustomCpuTemps);
        Assert.Equal(new[] { 40, 40, 50, 50, 90, 100 }, s.CustomCpuDuties);
    }

    [Fact]
    public void ReplacesShortOrNullCurvesWithSixPointDefaults()
    {
        var s = SettingsNormalizer.Normalize(new AppSettings
        {
            CustomGpuTemps = new[] { 40, 60 },
            CustomGpuDuties = null!
        });

        Assert.Equal(6, s.CustomGpuTemps.Length);
        Assert.Equal(6, s.CustomGpuDuties.Length);
    }

    [Fact]
    public void SanitizesNonFiniteValuesTrimsStringsAndClonesIndependently()
    {
        var s = SettingsNormalizer.Normalize(new AppSettings
        {
            LowFanAlertCpuC = double.NaN,
            CpuAlertTempC = double.PositiveInfinity,
            MiniHudOpacity = double.NaN,
            HudScale = double.NegativeInfinity,
            HudCustomX = double.NaN,
            HudCustomY = -420.5,
            TempUnit = " F ",
            HudLayout = " blade ",
            HudPosition = " custom "
        });

        Assert.Equal(86.0, s.LowFanAlertCpuC);
        Assert.Equal(92.0, s.CpuAlertTempC);
        Assert.Equal(0.90, s.MiniHudOpacity);
        Assert.Equal(1.0, s.HudScale);
        Assert.Equal(-1, s.HudCustomX);
        Assert.Equal(-420.5, s.HudCustomY);
        Assert.Equal("F", s.TempUnit);
        Assert.Equal("blade", s.HudLayout);
        Assert.Equal("custom", s.HudPosition);

        var copy = SettingsNormalizer.Clone(s);
        copy.CustomCpuTemps[0] = 55;
        copy.Theme = "crimson";
        Assert.NotEqual(copy.CustomCpuTemps[0], s.CustomCpuTemps[0]);
        Assert.NotEqual(copy.Theme, s.Theme);
    }
}
