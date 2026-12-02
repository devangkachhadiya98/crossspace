using CrossSpace.Core.Models;
using CrossSpace.Core.Persistence;
using Xunit;

namespace CrossSpace.Tests;

public sealed class TelemetryDatabaseTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"cs-db-{Guid.NewGuid():N}");
    private readonly TelemetryDatabase _db;

    public TelemetryDatabaseTests()
    {
        _db = new TelemetryDatabase(_tempDir);
    }

    [Fact]
    public void FreshDatabaseStartsCleanWithZeroFabricatedSamplesOrBenchmarks()
    {
        var (resolution, points, events) = _db.QueryHistory(0, 0);
        Assert.Equal("raw", resolution);
        Assert.Empty(points);
        Assert.Empty(events);
        Assert.Empty(_db.GetBenchmarks());
        Assert.Empty(_db.GetSessions());
    }

    [Fact]
    public void InsertsAndQueriesRawHistoryAndPreservesPeaksWhenDownsampling()
    {
        long t0 = 1_700_000_000_000L;
        for (int i = 0; i < 120; i++)
        {
            double temp = i == 60 ? 96.5 : 52.0 + (i % 8);
            _db.InsertSample(new TelemetrySample
            {
                Ts = t0 + (i * 2000L),
                CpuTempC = temp,
                CpuLoadPct = i == 60 ? 99 : 25,
                CpuClockMhz = 3800,
                CpuPowerW = 35,
                CpuThrottling = i == 60,
                GpuTempC = 48,
                GpuLoadPct = 20,
                WindowsPowerPlan = "Balanced",
                MsiPowerPlan = "Balanced",
                TopProcess = "dotnet"
            }, retentionDays: 0);
        }

        var (res, pts, _) = _db.QueryHistory(t0, t0 + 120 * 2000L, maxPoints: 30);
        Assert.Equal("raw", res);
        Assert.True(pts.Count <= 34);
        Assert.Contains(pts, p => p.CpuTempC >= 96.0);
    }

    [Fact]
    public void UsesOneMinuteRollupForMultiDaySpansAndOneHourForMultiMonthSpans()
    {
        long t0 = 1_700_000_000_000L;
        long threeDaysLater = t0 + 3L * 86_400_000L;
        long sixtyDaysLater = t0 + 60L * 86_400_000L;

        _db.InsertSample(new TelemetrySample { Ts = t0, CpuTempC = 55, WindowsPowerPlan = "Balanced" }, 0);
        _db.InsertSample(new TelemetrySample { Ts = threeDaysLater, CpuTempC = 65, WindowsPowerPlan = "Balanced" }, 0);
        _db.InsertSample(new TelemetrySample { Ts = sixtyDaysLater, CpuTempC = 70, WindowsPowerPlan = "Balanced" }, 0);

        var (res1m, pts1m, _) = _db.QueryHistory(t0, threeDaysLater, 500);
        Assert.Equal("1m_rollup", res1m);
        Assert.True(pts1m.Count >= 2);

        var (res1h, pts1h, _) = _db.QueryHistory(t0, sixtyDaysLater, 500);
        Assert.Equal("1h_rollup", res1h);
        Assert.True(pts1h.Count >= 2);
    }

    [Fact]
    public void PruneOlderThanDaysRemovesExpiredSamples()
    {
        long now = 1_700_500_000_000L;
        long oldTs = now - 15L * 86_400_000L;
        _db.InsertSample(new TelemetrySample { Ts = oldTs, CpuTempC = 50, WindowsPowerPlan = "Balanced" }, 0);
        _db.InsertSample(new TelemetrySample { Ts = now - 1000L, CpuTempC = 60, WindowsPowerPlan = "Balanced" }, 0);

        int deleted = _db.PruneOlderThanDays(7, now);
        Assert.True(deleted >= 1);

        var (_, pts, _) = _db.QueryHistory(0, now);
        Assert.Single(pts);
        Assert.Equal(60, pts[0].CpuTempC);
    }

    [Fact]
    public void ManagesBenchmarksAndTaggedSessions()
    {
        var sess = _db.StartSession("Gaming Session", "High Performance", "Balanced", "Test");
        Assert.True(sess.Id > 0);
        Assert.True(sess.Active);
        _db.StopActiveSession();
        var sessions = _db.GetSessions();
        Assert.Single(sessions);
        Assert.False(sessions[0].Active);

        _db.InsertBenchmark(new BenchmarkRunRecord
        {
            StartTs = 1_700_000_000_000L,
            Ts = 1_700_000_060_000L,
            Mode = "cpu_multi",
            DurationSec = 60,
            WinPlan = "High Performance",
            MsiPlan = "Balanced",
            PeakCpuTempC = 86.2,
            CooldownDropC = 18.4,
            Score = 93,
            Verdict = "PASS",
            Notes = "Clean run"
        });

        var benches = _db.GetBenchmarks();
        Assert.Single(benches);
        Assert.Equal(93, benches[0].Score);

        _db.DeleteBenchmark(benches[0].Id);
        Assert.Empty(_db.GetBenchmarks());
    }

    [Fact]
    public void ComputeWindowSummaryComputesMetricsAcrossWindow()
    {
        long t0 = 1_700_000_000_000L;
        _db.InsertSample(new TelemetrySample { Ts = t0, CpuTempC = 50, GpuTempC = 42, CpuPowerW = 20, CpuClockMhz = 3000, WindowsPowerPlan = "Balanced", MsiPowerPlan = "Balanced" }, 0);
        _db.InsertSample(new TelemetrySample { Ts = t0 + 2000, CpuTempC = 80, GpuTempC = 64, CpuPowerW = 50, CpuClockMhz = 4200, WindowsPowerPlan = "Balanced", MsiPowerPlan = "Balanced" }, 0);

        var summary = _db.ComputeWindowSummary(t0, t0 + 3000, "Test Window", 2000);
        Assert.Equal(2, summary.SampleCount);
        Assert.Equal(65.0, summary.AvgCpuC);
        Assert.Equal(80.0, summary.MaxCpuC);
        Assert.Equal(53.0, summary.AvgGpuC);
    }

    [Fact]
    public void ExportCsvNeutralizesFormulaInjectionAndEscapesRfc4180()
    {
        long t0 = 1_700_000_000_000L;
        _db.InsertSample(new TelemetrySample
        {
            Ts = t0,
            CpuTempC = 55,
            WindowsPowerPlan = "=CMD|' /C calc'!A0",
            WindowsPowerMode = "Balanced",
            MsiPowerPlan = "+SUM(1,2)",
            TopProcess = "app,\"quoted\",name"
        }, 0);

        string exportDir = Path.Combine(_tempDir, "exports");
        string csvPath = _db.ExportCsv(t0 - 1000, t0 + 1000, exportDir);
        string csvContent = File.ReadAllText(csvPath);

        Assert.Contains("'=CMD|' /C calc'!A0", csvContent, StringComparison.Ordinal);
        Assert.Contains("'+SUM(1,2)", csvContent, StringComparison.Ordinal);
        Assert.Contains("\"app,\"\"quoted\"\",name\"", csvContent, StringComparison.Ordinal);
    }

    [Fact]
    public void ExportHtmlReportEncodesAllInterpolatedStringsAgainstXss()
    {
        string baseCsv = Path.Combine(_tempDir, "exports", "CrossSpace_Telemetry_test.csv");
        Directory.CreateDirectory(Path.GetDirectoryName(baseCsv)!);

        var id = new HardwareIdentity
        {
            LaptopModel = "<script>alert(1)</script>",
            CpuName = "CPU <img src=x onerror=alert(2)>",
            GpuName = "GPU & \"Test\""
        };
        var diag = new DiagnosticsReport
        {
            ThermalHealthScore = 91,
            HealthGrade = "Optimal <b/>",
            Findings = new List<string> { "Finding <b>raw</b>" },
            PlanMatrix = new List<PlanComparisonRow>
            {
                new() { WinPlan = "<svg onload=alert(3)>", MsiPlan = "Balanced" }
            },
            Benchmarks = new List<BenchmarkRunRecord>
            {
                new() { Mode = "<script>", WinPlan = "A", MsiPlan = "B", Score = 90 }
            }
        };

        string htmlPath = TelemetryDatabase.ExportHtmlReport(baseCsv, id, diag);
        string html = File.ReadAllText(htmlPath);

        Assert.DoesNotContain("<script>alert(1)</script>", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<img src=x", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<svg onload=alert(3)>", html, StringComparison.Ordinal);
        Assert.Contains("&lt;script&gt;alert(1)&lt;/script&gt;", html, StringComparison.Ordinal);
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
