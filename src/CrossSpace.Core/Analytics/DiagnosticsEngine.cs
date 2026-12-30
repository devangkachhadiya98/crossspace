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
    private const double AmbientRefC = 25.0;
    private const double MinThermalPowerW = 12.0;

    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private readonly TelemetryDatabase _db;
    private readonly Func<HardwareIdentity> _getIdentity;
    private readonly Func<TelemetrySample?> _getLatestSample;

    private sealed class PlanBucketAccumulator
    {
        public long Count;
        public double SumCpuT;
        public double MinCpuT = double.MaxValue;
        public double MaxCpuT = double.MinValue;
        public double IdleCpuSum;
        public long IdleCount;
        public double LoadCpuSum;
        public long LoadCount;
        public double GpuSum;
        public long GpuCount;
        public double MaxGpuT;
        public double SumClk;
        public long ThrottleCount;
    }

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
        using var tx = conn.BeginTransaction();

        var benchWindows = LoadMergedBenchmarkWindows(conn, tx);
        long normalCnt = 0;

        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = @"
                SELECT ts, cpu_temp, cpu_load, cpu_clock, cpu_power, cpu_throttle,
                       gpu_temp, gpu_load, gpu_power, gpu_throttle, win_plan, msi_plan
                FROM samples
                ORDER BY ts ASC;";

            long cnt = 0, firstTs = 0, lastTs = 0;
            long c85 = 0, c92 = 0, g80 = 0, cThrot = 0, gThrot = 0;
            double normalCpuSum = 0;
            double minNormalCpu = double.MaxValue;
            double idleCpuSum = 0;
            long idleCpuN = 0;
            double loadCpuSum = 0;
            long loadCpuN = 0;
            double idleGpuSum = 0;
            long idleGpuN = 0;
            double loadClkSum = 0;
            long loadClkN = 0;
            double cpuDeltaTSum = 0;
            double cpuPwrSum = 0;
            double gpuDeltaTSum = 0;
            double gpuPwrSum = 0;

            long lastHeavyLoadTs = 0;
            int benchIdx = 0;
            var planBuckets = new Dictionary<(string Win, string Msi), PlanBucketAccumulator>();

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

                while (benchIdx < benchWindows.Count && benchWindows[benchIdx].End < ts)
                {
                    benchIdx++;
                }
                bool inSyntheticBench = benchIdx < benchWindows.Count && ts >= benchWindows[benchIdx].Start;

                bool isActiveLoad = cl >= 24.0 || gl >= 20.0 || cp >= 28.0;
                if (isActiveLoad)
                    lastHeavyLoadTs = ts;

                bool isSteadyIdle = !isActiveLoad && cl < 16.0 && gl < 12.0 && (ts - lastHeavyLoadTs > 20_000L);

                if (inSyntheticBench)
                {
                    continue;
                }

                normalCnt++;
                normalCpuSum += ct;
                if (ct < minNormalCpu)
                    minNormalCpu = ct;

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
                if (cp >= MinThermalPowerW)
                {
                    cpuDeltaTSum += Math.Max(0.0, ct - AmbientRefC);
                    cpuPwrSum += cp;
                }
                if (gp >= MinThermalPowerW && gt > 10)
                {
                    gpuDeltaTSum += Math.Max(0.0, gt - AmbientRefC);
                    gpuPwrSum += gp;
                }

                var key = (wp, mp);
                if (!planBuckets.TryGetValue(key, out var acc))
                {
                    acc = new PlanBucketAccumulator();
                    planBuckets[key] = acc;
                }
                acc.Count++;
                acc.SumCpuT += ct;
                if (ct < acc.MinCpuT)
                    acc.MinCpuT = ct;
                if (ct > acc.MaxCpuT)
                    acc.MaxCpuT = ct;
                if (isSteadyIdle)
                {
                    acc.IdleCpuSum += ct;
                    acc.IdleCount++;
                }
                if (isActiveLoad)
                {
                    acc.LoadCpuSum += ct;
                    acc.LoadCount++;
                }
                if (gt > 10)
                {
                    acc.GpuSum += gt;
                    acc.GpuCount++;
                }
                if (gt > acc.MaxGpuT)
                    acc.MaxGpuT = gt;
                acc.SumClk += cc;
                if (cth || gth)
                    acc.ThrottleCount++;
            }

            report.TotalSamples = cnt;
            report.FirstSampleTs = firstTs;
            report.LastSampleTs = lastTs;
            if (firstTs > 0 && lastTs >= firstTs)
            {
                report.TotalTrackedHours = Math.Round((lastTs - firstTs) / 3_600_000.0, 2);
            }

            if (normalCnt == 0)
            {
                report.IdleCpuBaselineC = 0;
                report.LoadCpuBaselineC = 0;
                report.IdleGpuBaselineC = 0;
                report.SustainedLoadClockGhz = 0;
                report.AvgCpuCPerWatt = 0;
                report.AvgGpuCPerWatt = 0;
            }
            else
            {
                report.CpuTimeOver85Pct = Math.Round(c85 * 100.0 / normalCnt, 2);
                report.CpuTimeOver92Pct = Math.Round(c92 * 100.0 / normalCnt, 2);
                report.GpuTimeOver80Pct = Math.Round(g80 * 100.0 / normalCnt, 2);
                report.CpuThrottleTimePct = Math.Round(cThrot * 100.0 / normalCnt, 2);
                report.GpuThrottleTimePct = Math.Round(gThrot * 100.0 / normalCnt, 2);

                double allAvgCpu = normalCpuSum / normalCnt;
                report.IdleCpuBaselineC = Math.Round(idleCpuN >= 3 ? idleCpuSum / idleCpuN : Math.Min(allAvgCpu, minNormalCpu + 3.0), 1);
                report.LoadCpuBaselineC = Math.Round(loadCpuN >= 3 ? Math.Max(report.IdleCpuBaselineC, loadCpuSum / loadCpuN) : Math.Max(report.IdleCpuBaselineC, allAvgCpu), 1);
                report.IdleGpuBaselineC = Math.Round(idleGpuN > 0 ? idleGpuSum / idleGpuN : 0, 1);
                report.SustainedLoadClockGhz = Math.Round((loadClkN > 0 ? loadClkSum / loadClkN : 0) / 1000.0, 2);
                report.AvgCpuCPerWatt = Math.Round(cpuPwrSum > 0 ? cpuDeltaTSum / cpuPwrSum : 0, 2);
                report.AvgGpuCPerWatt = Math.Round(gpuPwrSum > 0 ? gpuDeltaTSum / gpuPwrSum : 0, 2);
            }

            double secPerSample = Math.Max(0.5, samplingIntervalMs / 1000.0);
            foreach (var kv in planBuckets.OrderByDescending(k => k.Value.Count))
            {
                var acc = kv.Value;
                double pAvg = acc.SumCpuT / acc.Count;
                double pMin = acc.MinCpuT;
                double pIdle = acc.IdleCount >= 2 ? acc.IdleCpuSum / acc.IdleCount : Math.Min(pAvg, pMin + 2.5);
                double pLoad = acc.LoadCount >= 2 ? acc.LoadCpuSum / acc.LoadCount : Math.Max(pIdle, pAvg);
                if (pIdle > pLoad)
                    pIdle = Math.Min(pLoad, pMin + 2.0);

                report.PlanMatrix.Add(new PlanComparisonRow
                {
                    WinPlan = kv.Key.Win,
                    MsiPlan = kv.Key.Msi,
                    SampleCount = acc.Count,
                    DurationMinutes = Math.Round((acc.Count * secPerSample) / 60.0, 1),
                    AvgIdleCpuC = Math.Round(pIdle, 1),
                    AvgLoadCpuC = Math.Round(pLoad, 1),
                    MaxCpuC = Math.Round(acc.MaxCpuT, 1),
                    AvgGpuC = Math.Round(acc.GpuCount > 0 ? acc.GpuSum / acc.GpuCount : 0, 1),
                    MaxGpuC = Math.Round(acc.MaxGpuT, 1),
                    AvgClockMhz = Math.Round(acc.SumClk / acc.Count, 0),
                    ThrottlePct = Math.Round(acc.ThrottleCount * 100.0 / acc.Count, 2)
                });
            }
        }

        ComputeDriftAnalysis(conn, tx, benchWindows, report);
        ComputeScoreAndFindings(report, normalCnt);
        return report;
    }

    private static List<(long Start, long End)> LoadMergedBenchmarkWindows(SqliteConnection conn, SqliteTransaction tx)
    {
        var raw = new List<(long Start, long End)>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT start_ts, ts, duration_sec FROM benchmarks;";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                long startTs = r.IsDBNull(0) ? 0 : r.GetInt64(0);
                long endTs = r.IsDBNull(1) ? 0 : r.GetInt64(1);
                int durSec = r.IsDBNull(2) ? 0 : Math.Max(0, r.GetInt32(2));
                if (endTs <= 0)
                    continue;
                long start = startTs > 0 ? startTs - 5_000L : endTs - (durSec + 20) * 1000L;
                long end = endTs + 15_000L;
                raw.Add((start, end));
            }
        }

        if (raw.Count <= 1)
            return raw;

        raw.Sort((a, b) => a.Start.CompareTo(b.Start));
        var merged = new List<(long Start, long End)>(raw.Count) { raw[0] };
        for (int i = 1; i < raw.Count; i++)
        {
            var prev = merged[^1];
            if (raw[i].Start <= prev.End)
            {
                merged[^1] = (prev.Start, Math.Max(prev.End, raw[i].End));
            }
            else
            {
                merged.Add(raw[i]);
            }
        }
        return merged;
    }

    private static void ComputeDriftAnalysis(
        SqliteConnection conn,
        SqliteTransaction tx,
        List<(long Start, long End)> benchWindows,
        DiagnosticsReport report)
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

        long earlyEnd = report.FirstSampleTs + (long)(spanMs * 0.30);
        long recentStart = report.LastSampleTs - (long)(spanMs * 0.30);

        drift.EarlyWindowLabel = $"{FormatLocalShort(report.FirstSampleTs)} -> {FormatLocalShort(earlyEnd)}";
        drift.RecentWindowLabel = $"{FormatLocalShort(recentStart)} -> {FormatLocalShort(report.LastSampleTs)}";

        var early = QueryWindowAveragesFiltered(conn, tx, benchWindows, report.FirstSampleTs, earlyEnd);
        var recent = QueryWindowAveragesFiltered(conn, tx, benchWindows, recentStart, report.LastSampleTs);

        if (early.Count < 5 || recent.Count < 5)
        {
            drift.HasEnoughSpan = false;
            drift.Verdict = "Collecting initial non-synthetic thermal baseline across time windows.";
            drift.VerdictTone = "info";
            report.Drift = drift;
            return;
        }

        drift.HasEnoughSpan = true;
        drift.EarlyOverallCpuC = Math.Round(early.CpuAvg, 1);
        drift.RecentOverallCpuC = Math.Round(recent.CpuAvg, 1);
        drift.CpuDeltaC = Math.Round(recent.CpuAvg - early.CpuAvg, 1);

        drift.EarlyOverallGpuC = Math.Round(early.GpuAvg, 1);
        drift.RecentOverallGpuC = Math.Round(recent.GpuAvg, 1);
        drift.GpuDeltaC = early.GpuCount > 0 && recent.GpuCount > 0
            ? Math.Round(recent.GpuAvg - early.GpuAvg, 1)
            : 0;

        drift.EarlyCPerWatt = Math.Round(early.CwAvg, 2);
        drift.RecentCPerWatt = Math.Round(recent.CwAvg, 2);

        bool hasPowerBoth = early.CwCount >= 5 && recent.CwCount >= 5;
        bool upwardDrift = hasPowerBoth
            ? (drift.CpuDeltaC >= 4.5 && drift.RecentCPerWatt > drift.EarlyCPerWatt + 0.25)
            : (drift.CpuDeltaC >= 6.0);

        if (upwardDrift)
        {
            drift.Verdict = hasPowerBoth
                ? string.Create(Inv, $"Upward thermal drift (+{drift.CpuDeltaC:F1}°C CPU, higher °C/W) between baseline and recent window - inspect airflow vents, fan curves, or heatsink dust buildup.")
                : string.Create(Inv, $"Upward thermal drift (+{drift.CpuDeltaC:F1}°C CPU) between baseline and recent window - inspect airflow vents, fan curves, or heatsink dust buildup.");
            drift.VerdictTone = "warn";
        }
        else if (drift.CpuDeltaC <= -1.5)
        {
            drift.Verdict = string.Create(Inv, $"Temperatures improved ({drift.CpuDeltaC:F1}°C CPU, {drift.GpuDeltaC:F1}°C GPU) relative to initial baseline - stronger heatsink dissipation efficiency.");
            drift.VerdictTone = "good";
        }
        else
        {
            drift.Verdict = hasPowerBoth
                ? string.Create(Inv, $"Stable thermal transfer (CPU Δ {drift.CpuDeltaC:+0.0;-0.0;0.0}°C | GPU Δ {drift.GpuDeltaC:+0.0;-0.0;0.0}°C | {drift.RecentCPerWatt:F2} °C/W) - consistent cooling efficiency with zero thermal degradation.")
                : string.Create(Inv, $"Stable thermal transfer (CPU Δ {drift.CpuDeltaC:+0.0;-0.0;0.0}°C | GPU Δ {drift.GpuDeltaC:+0.0;-0.0;0.0}°C) - consistent cooling efficiency.");
            drift.VerdictTone = "good";
        }

        report.Drift = drift;
    }

    private static (long Count, double CpuAvg, double GpuAvg, long GpuCount, double CwAvg, long CwCount) QueryWindowAveragesFiltered(
        SqliteConnection conn,
        SqliteTransaction tx,
        List<(long Start, long End)> benchWindows,
        long fromTs,
        long toTs)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = @"
            SELECT ts, cpu_temp, gpu_temp, cpu_power
            FROM samples
            WHERE ts >= $f AND ts <= $t
            ORDER BY ts ASC;";
        cmd.Parameters.AddWithValue("$f", fromTs);
        cmd.Parameters.AddWithValue("$t", toTs);

        long cnt = 0, gpuCnt = 0, cwCnt = 0;
        double cpuSum = 0, gpuSum = 0, cwDeltaTSum = 0, cwPowerSum = 0;
        int benchIdx = 0;

        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            long ts = r.GetInt64(0);
            while (benchIdx < benchWindows.Count && benchWindows[benchIdx].End < ts)
            {
                benchIdx++;
            }
            if (benchIdx < benchWindows.Count && ts >= benchWindows[benchIdx].Start)
            {
                continue;
            }

            double ct = r.GetDouble(1);
            double gt = r.GetDouble(2);
            double cp = r.GetDouble(3);
            cpuSum += ct;
            cnt++;
            if (gt > 10)
            {
                gpuSum += gt;
                gpuCnt++;
            }
            if (cp >= MinThermalPowerW)
            {
                cwDeltaTSum += Math.Max(0.0, ct - AmbientRefC);
                cwPowerSum += cp;
                cwCnt++;
            }
        }

        return (
            cnt,
            cnt > 0 ? cpuSum / cnt : 0,
            gpuCnt > 0 ? gpuSum / gpuCnt : 0,
            gpuCnt,
            cwPowerSum > 0 ? cwDeltaTSum / cwPowerSum : 0,
            cwCnt);
    }

    private void ComputeScoreAndFindings(DiagnosticsReport report, long normalCnt)
    {
        if (normalCnt == 0)
        {
            report.ThermalHealthScore = 100;
            report.HealthGrade = "Collecting Baseline";
            report.HealthTone = "info";
            report.Findings.Add("Collecting initial telemetry baseline - leave CrossSpace running briefly to compute thermal diagnostics.");
            return;
        }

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

        if (report.Drift.HasEnoughSpan && report.Drift.VerdictTone == "warn")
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
            string cdTxt = b.CooldownDropC >= 0
                ? string.Create(Inv, $"-{b.CooldownDropC:F1}°C")
                : string.Create(Inv, $"+{Math.Abs(b.CooldownDropC):F1}°C");
            report.Findings.Add(string.Create(Inv, $"Latest Stress ({modeLbl}): Peak {b.PeakCpuTempC:F1}°C CPU / {b.PeakGpuTempC:F1}°C GPU, 15s cooldown {cdTxt} (Score {b.Score}/100)."));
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
        if (ts.TotalMinutes >= 1)
            return string.Create(Inv, $"{(int)ts.TotalMinutes}m {ts.Seconds}s");
        return string.Create(Inv, $"{Math.Max(1, ts.Seconds)}s");
    }

    private static string FormatLocalShort(long ts)
        => DateTimeOffset.FromUnixTimeMilliseconds(ts).ToLocalTime().ToString("MMM dd HH:mm", Inv);
}
