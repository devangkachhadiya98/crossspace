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
        Assert.True(pts.Count <= 30, $"Expected <= 30 points, got {pts.Count}.");
        Assert.Contains(pts, p => p.CpuTempC >= 96.0);
    }

    [Fact]
    public void DownsamplingPreservesBothHighHeatPeakAndLowerHeatThrottleSample()
    {
        long t0 = 1_700_000_000_000L;
        for (int i = 0; i < 40; i++)
        {
            _db.InsertSample(new TelemetrySample
            {
                Ts = t0 + (i * 1000L),
                CpuTempC = i == 5 ? 99.0 : (i == 12 ? 80.0 : 50.0),
                GpuTempC = 45.0,
                CpuThrottling = i == 12,
                WindowsPowerPlan = "Balanced"
            }, 0);
        }

        var (_, pts, _) = _db.QueryHistory(t0, t0 + 40_000L, maxPoints: 4);
        Assert.True(pts.Count <= 4);
        Assert.Contains(pts, p => p.CpuTempC >= 98.5);
        Assert.Contains(pts, p => p.CpuThrottling);
    }

    [Fact]
    public void RollupQueryDoesNotLeakPriorBucketsBeforeFromTs()
    {
        long baseMinute = (1_700_000_000_000L / 60_000L) * 60_000L;
        long beforeWindow = baseMinute - 10L * 60_000L;
        long endWindow = baseMinute + 2L * 86_400_000L;

        _db.InsertSample(new TelemetrySample { Ts = beforeWindow, CpuTempC = 99, WindowsPowerPlan = "Balanced" }, 0);
        _db.InsertSample(new TelemetrySample { Ts = baseMinute, CpuTempC = 55, WindowsPowerPlan = "Balanced" }, 0);
        _db.InsertSample(new TelemetrySample { Ts = endWindow, CpuTempC = 65, WindowsPowerPlan = "Balanced" }, 0);

        var (res, pts, _) = _db.QueryHistory(baseMinute, endWindow, 500);
        Assert.Equal("1m_rollup", res);
        Assert.DoesNotContain(pts, p => p.Ts < baseMinute);
    }

    [Fact]
    public void DuplicateTimestampDoesNotInflateRollupAverageOrCount()
    {
        long t0 = 1_700_000_000_000L;
        _db.InsertSample(new TelemetrySample { Ts = t0, CpuTempC = 50, WindowsPowerPlan = "Balanced" }, 0);
        _db.InsertSample(new TelemetrySample { Ts = t0, CpuTempC = 90, WindowsPowerPlan = "Balanced" }, 0);
        _db.InsertSample(new TelemetrySample { Ts = t0 + 2000, CpuTempC = 70, WindowsPowerPlan = "Balanced" }, 0);

        var sum = _db.ComputeWindowSummary(t0, t0 + 3000, "Dup Test", 2000);
        Assert.Equal(2, sum.SampleCount);
        Assert.Equal(60.0, sum.AvgCpuC);
    }

    [Fact]
    public void ComputeWindowSummaryUsesNearestRankP95AndHalfSecondInterval()
    {
        long t0 = 1_700_000_000_000L;
        for (int i = 1; i <= 20; i++)
        {
            _db.InsertSample(new TelemetrySample
            {
                Ts = t0 + i * 500L,
                CpuTempC = 40.0 + i,
                GpuTempC = 40.0,
                WindowsPowerPlan = "Balanced"
            }, 0);
        }

        var sum = _db.ComputeWindowSummary(t0, t0 + 25_000L, "P95 Test", 500);
        Assert.Equal(20, sum.SampleCount);
        // Nearest-rank P95 for n=20 is the 19th sorted element (59.0), not Max (60.0).
        Assert.Equal(59.0, sum.P95CpuC);
        Assert.Equal(60.0, sum.MaxCpuC);
        Assert.Equal(0.2, sum.DurationMinutes);
    }

    [Fact]
    public void EscapeCsvFieldNeutralizesNewlineAndLeadingWhitespaceFormulas()
    {
        Assert.StartsWith("'", TelemetryDatabase.EscapeCsvField("\n=CMD|' /C calc'!A0").TrimStart('"'));
        Assert.StartsWith("'", TelemetryDatabase.EscapeCsvField(" =1+1"));
    }

    [Fact]
    public void DisposingOneDatabaseDoesNotDisruptPeerDatabase()
    {
        string peerDir = Path.Combine(Path.GetTempPath(), $"cs-db-peer-{Guid.NewGuid():N}");
        try
        {
            using var peer = new TelemetryDatabase(peerDir);
            peer.InsertSample(new TelemetrySample { Ts = 1_700_000_000_000L, CpuTempC = 61, WindowsPowerPlan = "Balanced" }, 0);

            string temp2Dir = Path.Combine(Path.GetTempPath(), $"cs-db-tmp-{Guid.NewGuid():N}");
            using (var temp2 = new TelemetryDatabase(temp2Dir))
            {
                temp2.InsertSample(new TelemetrySample { Ts = 1_700_000_000_000L, CpuTempC = 55, WindowsPowerPlan = "Balanced" }, 0);
            }
            try
            {
                Directory.Delete(temp2Dir, true);
            }
            catch { }

            var (_, pts, _) = peer.QueryHistory(0, 1_700_000_010_000L);
            Assert.Single(pts);
            Assert.Equal(61, pts[0].CpuTempC);
        }
        finally
        {
            try
            {
                if (Directory.Exists(peerDir))
                    Directory.Delete(peerDir, true);
            }
            catch { }
        }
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
    public void ComputeWindowSummaryExcludesD3SleepZeroGpuReadings()
    {
        long t0 = 1_700_000_000_000L;
        _db.InsertSample(new TelemetrySample { Ts = t0, CpuTempC = 60, GpuTempC = 50, WindowsPowerPlan = "Balanced" }, 0);
        _db.InsertSample(new TelemetrySample { Ts = t0 + 2000, CpuTempC = 55, GpuTempC = 0, WindowsPowerPlan = "Balanced" }, 0);
        _db.InsertSample(new TelemetrySample { Ts = t0 + 4000, CpuTempC = 62, GpuTempC = 54, WindowsPowerPlan = "Balanced" }, 0);
        _db.InsertSample(new TelemetrySample { Ts = t0 + 6000, CpuTempC = 54, GpuTempC = 0, WindowsPowerPlan = "Balanced" }, 0);

        var mixed = _db.ComputeWindowSummary(t0, t0 + 7000, "Mixed D3", 2000);
        Assert.Equal(4, mixed.SampleCount);
        Assert.Equal(52.0, mixed.AvgGpuC);
        Assert.Equal(54.0, mixed.MaxGpuC);

        long tSleep = t0 + 60_000L;
        _db.InsertSample(new TelemetrySample { Ts = tSleep, CpuTempC = 50, GpuTempC = 0, WindowsPowerPlan = "Balanced" }, 0);
        _db.InsertSample(new TelemetrySample { Ts = tSleep + 2000, CpuTempC = 48, GpuTempC = 0, WindowsPowerPlan = "Balanced" }, 0);

        var sleepOnly = _db.ComputeWindowSummary(tSleep, tSleep + 3000, "Sleep Only", 2000);
        Assert.Equal(0.0, sleepOnly.AvgGpuC);
    }

    [Fact]
    public void ComputeWindowSummaryThermalResistanceUsesAmbientDeltaOverPower()
    {
        long t0 = 1_700_000_000_000L;
        _db.InsertSample(new TelemetrySample { Ts = t0, CpuTempC = 55.0, CpuPowerW = 20.0, WindowsPowerPlan = "Balanced" }, 0);
        var winA = _db.ComputeWindowSummary(t0, t0 + 1000, "Light Load", 2000);

        long t1 = t0 + 60_000L;
        _db.InsertSample(new TelemetrySample { Ts = t1, CpuTempC = 92.5, CpuPowerW = 45.0, WindowsPowerPlan = "High Performance" }, 0);
        var winB = _db.ComputeWindowSummary(t1, t1 + 1000, "Heavy Load", 2000);

        Assert.Equal(1.50, winA.AvgCpuCPerWatt);
        Assert.Equal(1.50, winB.AvgCpuCPerWatt);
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
