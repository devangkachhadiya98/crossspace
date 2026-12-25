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

        Assert.InRange(report.ThermalHealthScore, 80, 100);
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
        Assert.True(report.ThermalHealthScore <= 88, $"Expected score <= 88 with -8 drift penalty, got {report.ThermalHealthScore}.");
    }

    [Fact]
    public void EmptyDatabaseReturnsZeroBaselinesAndInfoTone()
    {
        var engine = new DiagnosticsEngine(_db, () => new HardwareIdentity(), () => null);
        var report = engine.BuildReport(2000);

        Assert.Equal(0, report.TotalSamples);
        Assert.Equal(0, report.IdleCpuBaselineC);
        Assert.Equal(0, report.LoadCpuBaselineC);
        Assert.Equal(0, report.SustainedLoadClockGhz);
        Assert.Equal("info", report.HealthTone);
        Assert.Equal("Collecting Baseline", report.HealthGrade);
    }

    [Fact]
    public void ExcludesSyntheticBenchmarksFromPlanMatrixDriftAndBeyondTwentyRuns()
    {
        long t0 = 1_700_000_000_000L;
        for (int i = 0; i < 40; i++)
        {
            _db.InsertSample(new TelemetrySample
            {
                Ts = t0 + i * 10_000L,
                CpuTempC = 50.0,
                CpuLoadPct = 10.0,
                CpuPowerW = 15.0,
                GpuTempC = 42.0,
                WindowsPowerPlan = "Balanced"
            }, 0);
        }

        // Insert 22 benchmark runs; run #0 is older and sits inside the recent window.
        long oldBenchStart = t0 + 300_000L;
        for (int i = 0; i < 10; i++)
        {
            _db.InsertSample(new TelemetrySample
            {
                Ts = oldBenchStart + i * 1000L,
                CpuTempC = 97.0,
                CpuLoadPct = 100.0,
                CpuPowerW = 65.0,
                CpuThrottling = true,
                WindowsPowerPlan = "Balanced"
            }, 0);
        }

        _db.InsertBenchmark(new BenchmarkRunRecord
        {
            StartTs = oldBenchStart,
            Ts = oldBenchStart + 10_000L,
            DurationSec = 10,
            Mode = "cpu_multi",
            WinPlan = "Balanced",
            PeakCpuTempC = 97.0,
            Score = 80
        });

        for (int b = 1; b <= 21; b++)
        {
            long bs = oldBenchStart + 50_000L + b * 20_000L;
            _db.InsertBenchmark(new BenchmarkRunRecord
            {
                StartTs = bs,
                Ts = bs + 5_000L,
                DurationSec = 5,
                Mode = "cpu_multi",
                WinPlan = "Balanced",
                PeakCpuTempC = 90.0,
                Score = 85
            });
        }

        var engine = new DiagnosticsEngine(_db, () => new HardwareIdentity(), () => null);
        var report = engine.BuildReport(2000);

        Assert.Equal(0.0, report.CpuThrottleTimePct);
        Assert.Equal(50.0, report.PlanMatrix[0].MaxCpuC);
        Assert.Equal("good", report.Drift.VerdictTone);
    }

    [Fact]
    public void DetectsUpwardThermalDriftWhenCpuPowerUnavailable()
    {
        long t0 = 1_700_000_000_000L;
        for (int i = 0; i < 50; i++)
        {
            bool late = i >= 25;
            _db.InsertSample(new TelemetrySample
            {
                Ts = t0 + i * 10_000L,
                CpuTempC = late ? 70.0 : 50.0,
                CpuPowerW = 0.0,
                CpuLoadPct = 30.0,
                WindowsPowerPlan = "Balanced"
            }, 0);
        }

        var engine = new DiagnosticsEngine(_db, () => new HardwareIdentity(), () => null);
        var report = engine.BuildReport(2000);

        Assert.True(report.Drift.HasEnoughSpan);
        Assert.Equal("warn", report.Drift.VerdictTone);
    }

    [Fact]
    public void FormatsSubMinuteSpanAndSubSecondSamplingDurationAccurately()
    {
        long t0 = 1_700_000_000_000L;
        for (int i = 0; i < 12; i++)
        {
            _db.InsertSample(new TelemetrySample
            {
                Ts = t0 + i * 1000L,
                CpuTempC = 50,
                WindowsPowerPlan = "Balanced"
            }, 0);
        }

        var engine = new DiagnosticsEngine(_db, () => new HardwareIdentity(), () => null);
        var report = engine.BuildReport(500);

        Assert.Equal("11s", report.Drift.SpanSummary);
        Assert.Equal(0.1, report.PlanMatrix[0].DurationMinutes);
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
