using CrossSpace.Core.Analytics;
using CrossSpace.Core.Models;
using CrossSpace.Core.Persistence;
using Xunit;

namespace CrossSpace.Tests;

public sealed class DiagnosticsEngineTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"cs-diag-{Guid.NewGuid():N}");
    private readonly TelemetryDatabase _db;

    public DiagnosticsEngineTests()
    {
        _db = new TelemetryDatabase(_tempDir);
    }

    [Fact]
    public void NonMsiSystemFindingsContainNoMsiBrandingAndComputeHealthScore()
    {
        long t0 = 1_700_000_000_000L;
        for (int i = 0; i < 40; i++)
        {
            bool active = i >= 15 && i <= 25;
            _db.InsertSample(new TelemetrySample
            {
                Ts = t0 + i * 5000L,
                CpuTempC = active ? 76.0 : 44.0,
                CpuLoadPct = active ? 62.0 : 4.0,
                CpuClockMhz = active ? 4100 : 2100,
                CpuPowerW = active ? 48.0 : 9.0,
                GpuTempC = active ? 64.0 : 39.0,
                GpuLoadPct = active ? 50.0 : 2.0,
                WindowsPowerPlan = "Balanced",
                MsiPowerPlan = "Balanced"
            }, 0);
        }

        var engine = new DiagnosticsEngine(
            _db,
            () => new HardwareIdentity { IsMsiHardware = false, LaptopModel = "Custom Workstation" },
            () => new TelemetrySample { CpuTempC = 44, WindowsPowerPlan = "Balanced", WindowsPowerMode = "Balanced" });

        var report = engine.BuildReport(2000);

        Assert.InRange(report.ThermalHealthScore, 35, 100);
        Assert.True(report.Drift.HasEnoughSpan);
        Assert.True(report.IdleCpuBaselineC <= report.LoadCpuBaselineC);
        Assert.DoesNotContain(report.Findings, f => f.Contains("MSI", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ExcludesSyntheticStressWindowFromNormalWorkloadThrottlingStats()
    {
        long t0 = 1_700_000_000_000L;
        for (int i = 0; i < 20; i++)
        {
            _db.InsertSample(new TelemetrySample
            {
                Ts = t0 + i * 2000L,
                CpuTempC = 46,
                CpuLoadPct = 5,
                CpuThrottling = false,
                WindowsPowerPlan = "Balanced"
            }, 0);
        }

        long benchStart = t0 + 50_000L;
        for (int i = 0; i < 15; i++)
        {
            _db.InsertSample(new TelemetrySample
            {
                Ts = benchStart + i * 1000L,
                CpuTempC = 96.5,
                CpuLoadPct = 100,
                CpuThrottling = true,
                WindowsPowerPlan = "High Performance"
            }, 0);
        }

        _db.InsertBenchmark(new BenchmarkRunRecord
        {
            StartTs = benchStart,
            Ts = benchStart + 15_000L,
            DurationSec = 15,
            Mode = "cpu_multi",
            WinPlan = "High Performance",
            PeakCpuTempC = 96.5,
            Score = 82
        });

        var engine = new DiagnosticsEngine(
            _db,
            () => new HardwareIdentity { IsMsiHardware = false },
            () => null);

        var report = engine.BuildReport(2000);
        Assert.Equal(0.0, report.CpuThrottleTimePct);
    }

    [Fact]
    public void PenalizesScoreWhenUpwardThermalDriftOccurs()
    {
        long t0 = 1_700_000_000_000L;
        for (int i = 0; i < 50; i++)
        {
            bool late = i >= 25;
            _db.InsertSample(new TelemetrySample
            {
                Ts = t0 + i * 10_000L,
                CpuTempC = late ? 78.0 : 52.0,
                CpuPowerW = 20.0,
                CpuLoadPct = 35.0,
                GpuTempC = late ? 68.0 : 48.0,
                WindowsPowerPlan = "Balanced"
            }, 0);
        }

        var engine = new DiagnosticsEngine(_db, () => new HardwareIdentity(), () => null);
        var report = engine.BuildReport(2000);

        Assert.True(report.Drift.HasEnoughSpan);
        Assert.Equal("warn", report.Drift.VerdictTone);
        Assert.Contains("Upward thermal drift", report.Drift.Verdict, StringComparison.OrdinalIgnoreCase);
    }

    public void Dispose()
    {
        _db.Dispose();
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, true);
        }
        catch { }
    }
}
