using System.Globalization;
using CrossSpace.Core.Models;
using CrossSpace.Core.Persistence;
using Microsoft.Data.Sqlite;

namespace CrossSpace.Core.Analytics;

/// <summary>
/// Analyzes SQLite telemetry history to compute idle vs. load thermal baselines,
/// cross-window drift verdicts, throttling statistics, power-plan matrices, and health scores.
/// </summary>
public sealed class DiagnosticsEngine
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private readonly TelemetryDatabase _db;
    private readonly Func<HardwareIdentity> _getIdentity;
    private readonly Func<TelemetrySample?> _getLatestSample;

    public DiagnosticsEngine(
        TelemetryDatabase db,
        Func<HardwareIdentity> getIdentity,
        Func<TelemetrySample?> getLatestSample)
    {
        _db = db;
        _getIdentity = getIdentity;
        _getLatestSample = getLatestSample;
    }

    public DiagnosticsReport BuildReport(int samplingIntervalMs)
    {
        var report = new DiagnosticsReport
        {
            DatabaseSizeMb = _db.GetDatabaseSizeMb(),
            RecentSpikesAndEvents = _db.GetRecentEvents(35),
            Benchmarks = _db.GetBenchmarks(20),
            Sessions = _db.GetSessions(20)
        };

        using var conn = _db.OpenReadConnection();

        var benchWindows = report.Benchmarks
            .Select(b => (
                Start: b.StartTs > 0 ? b.StartTs - 5_000L : b.Ts - (b.DurationSec + 10) * 1000L,
                End: b.Ts + 15_000L))
            .ToList();

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"
                SELECT ts, cpu_temp, cpu_load, cpu_clock, cpu_power, cpu_throttle,
                       gpu_temp, gpu_load, gpu_power, gpu_throttle, win_plan, msi_plan
                FROM samples
                ORDER BY ts ASC;";

            long cnt = 0, firstTs = 0, lastTs = 0;
            long normalCnt = 0, c85 = 0, c92 = 0, g80 = 0, cThrot = 0, gThrot = 0;
            double idleCpuSum = 0;
            int idleCpuN = 0;
            double loadCpuSum = 0;
            int loadCpuN = 0;
            double idleGpuSum = 0;
            int idleGpuN = 0;
            double loadClkSum = 0;
            int loadClkN = 0;
            double cpuCwSum = 0;
            int cpuCwN = 0;
            double gpuCwSum = 0;
            int gpuCwN = 0;

            long lastHeavyLoadTs = 0;
            var planBuckets = new Dictionary<(string Win, string Msi), List<(double CpuT, double GpuT, double CpuLd, double GpuLd, double Clk, bool Throt, bool SteadyIdle)>>();

            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                long ts = r.GetInt64(0);
                double ct = r.GetDouble(1);
                double cl = r.GetDouble(2);
                double cc = r.GetDouble(3);
                double cp = r.GetDouble(4);
                bool cth = r.GetInt32(5) != 0;
                double gt = r.GetDouble(6);
                double gl = r.GetDouble(7);
                double gp = r.GetDouble(8);
                bool gth = r.GetInt32(9) != 0;
                string wp = r.GetString(10);
                string mp = r.GetString(11);

                if (cnt == 0)
                    firstTs = ts;
                lastTs = ts;
                cnt++;

                bool inSyntheticBench = benchWindows.Any(w => ts >= w.Start && ts <= w.End);
                bool isActiveLoad = cl >= 24.0 || gl >= 20.0 || cp >= 28.0;
                if (isActiveLoad)
                    lastHeavyLoadTs = ts;

                bool isSteadyIdle = !isActiveLoad && cl < 16.0 && gl < 12.0 && (ts - lastHeavyLoadTs > 20_000L);

                if (!inSyntheticBench)
                {
                    normalCnt++;
                    if (ct >= 85)
                        c85++;
                    if (ct >= 92)
                        c92++;
                    if (gt >= 80)
                        g80++;
                    if (cth)
                        cThrot++;
                    if (gth)
                        gThrot++;

                    if (isSteadyIdle)
                    {
                        idleCpuSum += ct;
                        idleCpuN++;
                    }
                    if (isActiveLoad)
                    {
                        loadCpuSum += ct;
                        loadCpuN++;
                        loadClkSum += cc;
                        loadClkN++;
                    }
                    if (gl < 12.0 && gt > 10)
                    {
                        idleGpuSum += gt;
                        idleGpuN++;
                    }
                    if (cp > 8.0)
                    {
                        cpuCwSum += ct / cp;
                        cpuCwN++;
                    }
                    if (gp > 12.0 && gt > 10)
                    {
                        gpuCwSum += gt / gp;
                        gpuCwN++;
                    }
                }

                var key = (wp, mp);
                if (!planBuckets.TryGetValue(key, out var bList))
                {
                    bList = new();
                    planBuckets[key] = bList;
                }
                bList.Add((ct, gt, cl, gl, cc, cth && !inSyntheticBench, isSteadyIdle));
            }

            report.TotalSamples = cnt;
            report.FirstSampleTs = firstTs;
            report.LastSampleTs = lastTs;
            if (firstTs > 0 && lastTs >= firstTs)
            {
                report.TotalTrackedHours = Math.Round((lastTs - firstTs) / 3_600_000.0, 2);
            }

            long denom = Math.Max(1, normalCnt);
            report.CpuTimeOver85Pct = Math.Round(c85 * 100.0 / denom, 2);
            report.CpuTimeOver92Pct = Math.Round(c92 * 100.0 / denom, 2);
            report.GpuTimeOver80Pct = Math.Round(g80 * 100.0 / denom, 2);
            report.CpuThrottleTimePct = Math.Round(cThrot * 100.0 / denom, 2);
            report.GpuThrottleTimePct = Math.Round(gThrot * 100.0 / denom, 2);

            var cur = _getLatestSample();
            double allAvgCpu = cnt > 0 ? planBuckets.Values.SelectMany(x => x).Average(x => x.CpuT) : (cur?.CpuTempC ?? 60);
            double minNormalCpu = cnt > 0 ? planBuckets.Values.SelectMany(x => x).Min(x => x.CpuT) : (cur?.CpuTempC ?? 55);

            report.IdleCpuBaselineC = Math.Round(idleCpuN >= 3 ? idleCpuSum / idleCpuN : Math.Min(allAvgCpu, minNormalCpu + 3.0), 1);
            report.LoadCpuBaselineC = Math.Round(loadCpuN >= 3 ? Math.Max(report.IdleCpuBaselineC, loadCpuSum / loadCpuN) : Math.Max(report.IdleCpuBaselineC, allAvgCpu), 1);
            report.IdleGpuBaselineC = Math.Round(idleGpuN > 0 ? idleGpuSum / idleGpuN : (cur?.GpuTempC ?? 50), 1);
            report.SustainedLoadClockGhz = Math.Round((loadClkN > 0 ? loadClkSum / loadClkN : (cur?.CpuClockMhz ?? 3200)) / 1000.0, 2);
            report.AvgCpuCPerWatt = Math.Round(cpuCwN > 0 ? cpuCwSum / cpuCwN : 0, 2);
            report.AvgGpuCPerWatt = Math.Round(gpuCwN > 0 ? gpuCwSum / gpuCwN : 0, 2);

            double secPerSample = Math.Max(1.0, samplingIntervalMs / 1000.0);
            foreach (var kv in planBuckets.OrderByDescending(k => k.Value.Count))
            {
                var rows = kv.Value;
                var idlePts = rows.Where(x => x.SteadyIdle).ToList();
                var loadPts = rows.Where(x => x.CpuLd >= 24.0 || x.GpuLd >= 20.0).ToList();

                double pMin = rows.Min(x => x.CpuT);
                double pAvg = rows.Average(x => x.CpuT);
                double pIdle = idlePts.Count >= 2 ? idlePts.Average(x => x.CpuT) : Math.Min(pAvg, pMin + 2.5);
                double pLoad = loadPts.Count >= 2 ? loadPts.Average(x => x.CpuT) : Math.Max(pIdle, pAvg);
                if (pIdle > pLoad)
                    pIdle = Math.Min(pLoad, pMin + 2.0);

                report.PlanMatrix.Add(new PlanComparisonRow
                {
                    WinPlan = kv.Key.Win,
                    MsiPlan = kv.Key.Msi,
                    SampleCount = rows.Count,
                    DurationMinutes = Math.Round((rows.Count * secPerSample) / 60.0, 1),
                    AvgIdleCpuC = Math.Round(pIdle, 1),
                    AvgLoadCpuC = Math.Round(pLoad, 1),
                    MaxCpuC = Math.Round(rows.Max(x => x.CpuT), 1),
                    AvgGpuC = Math.Round(rows.Average(x => x.GpuT), 1),
                    MaxGpuC = Math.Round(rows.Max(x => x.GpuT), 1),
                    AvgClockMhz = Math.Round(rows.Average(x => x.Clk), 0),
                    ThrottlePct = Math.Round(rows.Count(x => x.Throt) * 100.0 / rows.Count, 2)
                });
            }
        }

        ComputeDriftAnalysis(conn, report);
        ComputeScoreAndFindings(report);
        return report;
    }

    private static void ComputeDriftAnalysis(SqliteConnection conn, DiagnosticsReport report)
    {
        var drift = new DriftComparison();
        long spanMs = report.LastSampleTs - report.FirstSampleTs;
        drift.SpanSummary = FormatSpan(spanMs);

        if (report.TotalSamples < 30 || spanMs < 120_000L)
        {
            drift.HasEnoughSpan = false;
            drift.Verdict = "Collecting initial thermal baseline - keep running in the background to track long-term cooling efficiency across workloads.";
            drift.VerdictTone = "info";
            report.Drift = drift;
            return;
        }

        drift.HasEnoughSpan = true;
        long earlyEnd = report.FirstSampleTs + (long)(spanMs * 0.30);
        long recentStart = report.LastSampleTs - (long)(spanMs * 0.30);

        drift.EarlyWindowLabel = $"{FormatLocalShort(report.FirstSampleTs)} -> {FormatLocalShort(earlyEnd)}";
        drift.RecentWindowLabel = $"{FormatLocalShort(recentStart)} -> {FormatLocalShort(report.LastSampleTs)}";

        var (eCpu, eGpu, eCw) = QueryWindowAverages(conn, report.FirstSampleTs, earlyEnd);
        var (rCpu, rGpu, rCw) = QueryWindowAverages(conn, recentStart, report.LastSampleTs);

        drift.EarlyOverallCpuC = Math.Round(eCpu, 1);
        drift.RecentOverallCpuC = Math.Round(rCpu, 1);
        drift.CpuDeltaC = Math.Round(rCpu - eCpu, 1);

        drift.EarlyOverallGpuC = Math.Round(eGpu, 1);
        drift.RecentOverallGpuC = Math.Round(rGpu, 1);
        drift.GpuDeltaC = Math.Round(rGpu - eGpu, 1);

        drift.EarlyCPerWatt = Math.Round(eCw, 2);
        drift.RecentCPerWatt = Math.Round(rCw, 2);

        if (drift.CpuDeltaC >= 4.5 && drift.RecentCPerWatt > drift.EarlyCPerWatt + 0.25)
        {
            drift.Verdict = string.Create(Inv, $"Upward thermal drift (+{drift.CpuDeltaC:F1}°C CPU, higher °C/W) between baseline and recent window - inspect airflow vents, fan curves, or heatsink dust buildup.");
            drift.VerdictTone = "warn";
        }
        else if (drift.CpuDeltaC <= -1.5)
        {
            drift.Verdict = string.Create(Inv, $"Temperatures improved ({drift.CpuDeltaC:F1}°C CPU, {drift.GpuDeltaC:F1}°C GPU) relative to initial baseline - stronger heatsink dissipation efficiency.");
            drift.VerdictTone = "good";
        }
        else
        {
            drift.Verdict = string.Create(Inv, $"Stable thermal transfer (CPU Δ {drift.CpuDeltaC:+0.0;-0.0;0.0}°C | GPU Δ {drift.GpuDeltaC:+0.0;-0.0;0.0}°C | {drift.RecentCPerWatt:F2} °C/W) - consistent cooling efficiency with zero thermal degradation.");
            drift.VerdictTone = "good";
        }

        report.Drift = drift;
    }

    private static (double CpuAvg, double GpuAvg, double CPerW) QueryWindowAverages(SqliteConnection conn, long fromTs, long toTs)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT COALESCE(AVG(cpu_temp), 0),
                   COALESCE(AVG(gpu_temp), 0),
                   COALESCE(AVG(CASE WHEN cpu_power > 8 THEN cpu_temp / cpu_power END), 0)
            FROM samples WHERE ts >= $f AND ts <= $t;";
        cmd.Parameters.AddWithValue("$f", fromTs);
        cmd.Parameters.AddWithValue("$t", toTs);
        using var r = cmd.ExecuteReader();
        if (r.Read())
        {
            return (r.GetDouble(0), r.GetDouble(1), r.GetDouble(2));
        }

        return (0, 0, 0);
    }

    private void ComputeScoreAndFindings(DiagnosticsReport report)
    {
        int score = 96;

        if (report.IdleCpuBaselineC > 68)
        {
            score -= (int)Math.Min(12, (report.IdleCpuBaselineC - 68) * 0.8);
        }

        if (report.CpuTimeOver92Pct > 2.0)
        {
            score -= (int)Math.Min(18, report.CpuTimeOver92Pct * 1.2);
        }

        if (report.CpuThrottleTimePct > 0.5)
        {
            score -= (int)Math.Min(22, 4 + report.CpuThrottleTimePct * 2.0);
        }

        if (report.GpuThrottleTimePct > 0.5)
        {
            score -= (int)Math.Min(15, 4 + report.GpuThrottleTimePct * 2.0);
        }

        if (report.Drift.HasEnoughSpan && report.Drift.CpuDeltaC >= 4.5 && report.Drift.RecentCPerWatt > report.Drift.EarlyCPerWatt + 0.25)
        {
            score -= 8;
        }

        score = Math.Clamp(score, 35, 100);
        report.ThermalHealthScore = score;

        if (score >= 88)
        {
            report.HealthGrade = "Optimal Cooling";
            report.HealthTone = "good";
        }
        else if (score >= 76)
        {
            report.HealthGrade = "Healthy Cooling";
            report.HealthTone = "good";
        }
        else if (score >= 62)
        {
            report.HealthGrade = "Warm Under Load";
            report.HealthTone = "warn";
        }
        else
        {
            report.HealthGrade = "Check Cooling System";
            report.HealthTone = "danger";
        }

        var id = _getIdentity();
        var cur = _getLatestSample();
        if (cur != null)
        {
            string profileLine = id.IsMsiHardware && !string.IsNullOrWhiteSpace(cur.MsiPowerPlan)
                ? $"Active Profiles: Windows '{cur.WindowsPowerPlan}' ({cur.WindowsPowerMode}) + MSI '{cur.MsiPowerPlan}'."
                : $"Active Profile: Windows '{cur.WindowsPowerPlan}' ({cur.WindowsPowerMode}).";
            report.Findings.Add(profileLine);
        }

        if (report.CpuThrottleTimePct == 0 && report.GpuThrottleTimePct == 0)
        {
            report.Findings.Add("Zero normal-workload thermal throttling detected across tracked CPU & GPU history.");
        }
        else
        {
            report.Findings.Add(string.Create(Inv, $"Normal-work thermal limit time: {report.CpuThrottleTimePct:F2}% CPU / {report.GpuThrottleTimePct:F2}% GPU."));
        }

        report.Findings.Add(string.Create(Inv, $"Steady idle baseline: {report.IdleCpuBaselineC:F1}°C CPU / {report.IdleGpuBaselineC:F1}°C GPU | Active work average: {report.LoadCpuBaselineC:F1}°C @ {report.SustainedLoadClockGhz:F2} GHz."));

        if (report.Benchmarks.Count > 0)
        {
            var b = report.Benchmarks[0];
            string modeLbl = b.Mode switch
            {
                "combined_soak" => "Full System",
                "cpu_multi" => "CPU AVX2",
                "gpu_compute" => "dGPU Compute",
                "igpu_compute" => "iGPU Compute",
                "cpu_single_ram" => "DRAM & L3",
                "total_torture" => "Total Torture",
                _ => b.Mode
            };
            report.Findings.Add(string.Create(Inv, $"Latest Stress ({modeLbl}): Peak {b.PeakCpuTempC:F1}°C CPU / {b.PeakGpuTempC:F1}°C GPU, 15s cooldown -{b.CooldownDropC:F1}°C (Score {b.Score}/100)."));
        }
        else
        {
            report.Findings.Add("Use the Stress & Benchmark Lab to test GPU, CPU, or Combined thermal headroom on demand.");
        }
    }

    private static string FormatSpan(long ms)
    {
        if (ms <= 0)
            return "Just started";
        var ts = TimeSpan.FromMilliseconds(ms);
        if (ts.TotalDays >= 1)
            return string.Create(Inv, $"{(int)ts.TotalDays}d {ts.Hours}h {ts.Minutes}m");
        if (ts.TotalHours >= 1)
            return string.Create(Inv, $"{(int)ts.TotalHours}h {ts.Minutes}m");
        return string.Create(Inv, $"{Math.Max(1, (int)ts.TotalMinutes)}m {ts.Seconds}s");
    }

    private static string FormatLocalShort(long ts)
        => DateTimeOffset.FromUnixTimeMilliseconds(ts).ToLocalTime().ToString("MMM dd HH:mm", Inv);
}
