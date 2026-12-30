using System.Globalization;
using System.Net;
using System.Text;
using CrossSpace.Core.Models;
using Microsoft.Data.Sqlite;

namespace CrossSpace.Core.Persistence;

/// <summary>
/// Thread-safe WAL-backed SQLite store for raw telemetry samples, 1-minute and 1-hour rollups,
/// thermal events, stress benchmarks, tagged sessions, and sanitized CSV/HTML exports.
/// </summary>
public sealed class TelemetryDatabase : IDisposable
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private readonly string _dbPath;
    private readonly string _connString;
    private readonly object _writeLock = new();

    private string _lastWinPlan = "";
    private string _lastMsiPlan = "";
    private long _lastSpikeEventMs;
    private long _lastThrottleEventMs;
    private long _lastPruneCheckMs;
    private bool _disposed;

    public string DatabasePath => _dbPath;

    public TelemetryDatabase(string dataDir)
    {
        Directory.CreateDirectory(dataDir);
        _dbPath = Path.Combine(dataDir, "telemetry.db");
        _connString = new SqliteConnectionStringBuilder
        {
            DataSource = _dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = true
        }.ToString();

        InitializeSchema();
    }

    private SqliteConnection OpenConnection(bool readOnly = false)
    {
        var conn = new SqliteConnection(_connString);
        conn.Open();
        using var pragma = conn.CreateCommand();
        pragma.CommandText = readOnly
            ? "PRAGMA busy_timeout = 5000; PRAGMA temp_store = MEMORY; PRAGMA cache_size = -2000;"
            : "PRAGMA busy_timeout = 5000; PRAGMA synchronous = NORMAL; PRAGMA temp_store = MEMORY; PRAGMA cache_size = -2000; PRAGMA wal_autocheckpoint = 500;";
        pragma.ExecuteNonQuery();
        return conn;
    }

    private void InitializeSchema()
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                PRAGMA journal_mode = WAL;

                CREATE TABLE IF NOT EXISTS samples (
                    ts INTEGER PRIMARY KEY,
                    cpu_temp REAL NOT NULL,
                    cpu_load REAL NOT NULL,
                    cpu_clock REAL NOT NULL,
                    cpu_power REAL NOT NULL,
                    cpu_throttle INTEGER NOT NULL,
                    gpu_temp REAL NOT NULL,
                    gpu_load REAL NOT NULL,
                    gpu_clock REAL NOT NULL,
                    gpu_power REAL NOT NULL,
                    gpu_vram REAL NOT NULL,
                    gpu_throttle INTEGER NOT NULL,
                    chassis_temp REAL NOT NULL,
                    ssd_temp REAL NOT NULL,
                    ram_used REAL NOT NULL,
                    ram_pct REAL NOT NULL,
                    disk_active REAL NOT NULL,
                    bat_pct REAL NOT NULL,
                    ac_online INTEGER NOT NULL,
                    win_plan TEXT NOT NULL,
                    win_mode TEXT NOT NULL,
                    msi_plan TEXT NOT NULL,
                    top_proc TEXT NOT NULL,
                    cpu_fan_rpm INTEGER NOT NULL DEFAULT 0,
                    gpu_fan_rpm INTEGER NOT NULL DEFAULT 0
                );

                CREATE TABLE IF NOT EXISTS samples_1m (
                    bucket_ts INTEGER PRIMARY KEY,
                    cnt INTEGER NOT NULL,
                    cpu_temp_avg REAL NOT NULL,
                    cpu_temp_max REAL NOT NULL,
                    cpu_temp_min REAL NOT NULL,
                    cpu_load_avg REAL NOT NULL,
                    cpu_clock_avg REAL NOT NULL,
                    cpu_power_avg REAL NOT NULL,
                    cpu_throttle_cnt INTEGER NOT NULL,
                    gpu_temp_avg REAL NOT NULL,
                    gpu_temp_max REAL NOT NULL,
                    gpu_load_avg REAL NOT NULL,
                    gpu_clock_avg REAL NOT NULL,
                    gpu_power_avg REAL NOT NULL,
                    gpu_throttle_cnt INTEGER NOT NULL,
                    chassis_temp_avg REAL NOT NULL,
                    ssd_temp_avg REAL NOT NULL,
                    ram_pct_avg REAL NOT NULL,
                    disk_active_avg REAL NOT NULL,
                    win_plan TEXT NOT NULL,
                    msi_plan TEXT NOT NULL,
                    top_proc TEXT NOT NULL,
                    cpu_fan_avg REAL NOT NULL DEFAULT 0,
                    gpu_fan_avg REAL NOT NULL DEFAULT 0
                );

                CREATE TABLE IF NOT EXISTS samples_1h (
                    bucket_ts INTEGER PRIMARY KEY,
                    cnt INTEGER NOT NULL,
                    cpu_temp_avg REAL NOT NULL,
                    cpu_temp_max REAL NOT NULL,
                    cpu_temp_min REAL NOT NULL,
                    cpu_load_avg REAL NOT NULL,
                    cpu_clock_avg REAL NOT NULL,
                    cpu_power_avg REAL NOT NULL,
                    cpu_throttle_cnt INTEGER NOT NULL,
                    gpu_temp_avg REAL NOT NULL,
                    gpu_temp_max REAL NOT NULL,
                    gpu_load_avg REAL NOT NULL,
                    gpu_clock_avg REAL NOT NULL,
                    gpu_power_avg REAL NOT NULL,
                    gpu_throttle_cnt INTEGER NOT NULL,
                    chassis_temp_avg REAL NOT NULL,
                    ssd_temp_avg REAL NOT NULL,
                    ram_pct_avg REAL NOT NULL,
                    disk_active_avg REAL NOT NULL,
                    win_plan TEXT NOT NULL,
                    msi_plan TEXT NOT NULL,
                    top_proc TEXT NOT NULL,
                    cpu_fan_avg REAL NOT NULL DEFAULT 0,
                    gpu_fan_avg REAL NOT NULL DEFAULT 0
                );

                CREATE TABLE IF NOT EXISTS events (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    ts INTEGER NOT NULL,
                    event_type TEXT NOT NULL,
                    severity TEXT NOT NULL,
                    title TEXT NOT NULL,
                    detail TEXT NOT NULL,
                    win_plan TEXT NOT NULL,
                    msi_plan TEXT NOT NULL,
                    top_proc TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS idx_events_ts ON events(ts DESC);

                CREATE TABLE IF NOT EXISTS benchmarks (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    ts INTEGER NOT NULL,
                    start_ts INTEGER NOT NULL DEFAULT 0,
                    mode TEXT NOT NULL DEFAULT 'cpu_multi',
                    duration_sec INTEGER NOT NULL,
                    win_plan TEXT NOT NULL,
                    msi_plan TEXT NOT NULL,
                    fan_profile TEXT NOT NULL DEFAULT 'Auto',
                    peak_fan_rpm INTEGER NOT NULL DEFAULT 0,
                    start_cpu_c REAL NOT NULL,
                    peak_cpu_c REAL NOT NULL,
                    avg_cpu_c REAL NOT NULL,
                    avg_clock_mhz REAL NOT NULL,
                    avg_power_w REAL NOT NULL,
                    peak_cpu_power_w REAL NOT NULL DEFAULT 0,
                    cooldown_cpu_c REAL NOT NULL,
                    cooldown_drop_c REAL NOT NULL,
                    start_gpu_c REAL NOT NULL DEFAULT 0,
                    peak_gpu_c REAL NOT NULL,
                    avg_gpu_power_w REAL NOT NULL DEFAULT 0,
                    peak_gpu_power_w REAL NOT NULL DEFAULT 0,
                    peak_combined_w REAL NOT NULL DEFAULT 0,
                    avg_gpu_clock_mhz REAL NOT NULL DEFAULT 0,
                    cooldown_gpu_c REAL NOT NULL DEFAULT 0,
                    throttle_pct REAL NOT NULL DEFAULT 0,
                    compute_gflops REAL NOT NULL DEFAULT 0,
                    verdict TEXT NOT NULL DEFAULT 'PASS',
                    score INTEGER NOT NULL,
                    notes TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS idx_benchmarks_ts ON benchmarks(ts DESC);

                CREATE TABLE IF NOT EXISTS sessions (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    name TEXT NOT NULL,
                    start_ts INTEGER NOT NULL,
                    end_ts INTEGER NOT NULL DEFAULT 0,
                    win_plan TEXT NOT NULL DEFAULT '',
                    msi_plan TEXT NOT NULL DEFAULT '',
                    notes TEXT NOT NULL DEFAULT ''
                );
            ";
            cmd.ExecuteNonQuery();

            MigrateSchema(conn);
        }
    }

    private static void MigrateSchema(SqliteConnection conn)
    {
        var existingCols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var infoCmd = conn.CreateCommand())
        {
            infoCmd.CommandText = "PRAGMA table_info(benchmarks);";
            using var r = infoCmd.ExecuteReader();
            while (r.Read())
            {
                existingCols.Add(r.GetString(1));
            }
        }

        (string Name, string Ddl)[] benchmarkCols =
        {
            ("start_ts", "INTEGER NOT NULL DEFAULT 0"),
            ("fan_profile", "TEXT NOT NULL DEFAULT 'Auto'"),
            ("peak_fan_rpm", "INTEGER NOT NULL DEFAULT 0"),
            ("peak_cpu_power_w", "REAL NOT NULL DEFAULT 0"),
            ("peak_gpu_power_w", "REAL NOT NULL DEFAULT 0"),
            ("peak_combined_w", "REAL NOT NULL DEFAULT 0"),
            ("throttle_pct", "REAL NOT NULL DEFAULT 0"),
            ("compute_gflops", "REAL NOT NULL DEFAULT 0"),
            ("verdict", "TEXT NOT NULL DEFAULT 'PASS'")
        };

        foreach (var (name, ddl) in benchmarkCols)
        {
            if (!existingCols.Contains(name))
            {
                using var alter = conn.CreateCommand();
                alter.CommandText = $"ALTER TABLE benchmarks ADD COLUMN {name} {ddl};";
                alter.ExecuteNonQuery();
            }
        }

        using var verCmd = conn.CreateCommand();
        verCmd.CommandText = "PRAGMA user_version = 2;";
        verCmd.ExecuteNonQuery();
    }

    public void InsertSample(TelemetrySample s, int retentionDays, bool isMsiHardware = false)
    {
        string winPlan = s.WindowsPowerPlan ?? "";
        string winMode = s.WindowsPowerMode ?? "";
        string msiPlan = s.MsiPowerPlan ?? "";
        string topProc = s.TopProcess ?? "";

        lock (_writeLock)
        {
            if (_disposed)
            {
                return;
            }

            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();

            int rowsInserted;
            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = @"
                    INSERT OR IGNORE INTO samples (
                        ts, cpu_temp, cpu_load, cpu_clock, cpu_power, cpu_throttle,
                        gpu_temp, gpu_load, gpu_clock, gpu_power, gpu_vram, gpu_throttle,
                        chassis_temp, ssd_temp, ram_used, ram_pct, disk_active,
                        bat_pct, ac_online, win_plan, win_mode, msi_plan, top_proc,
                        cpu_fan_rpm, gpu_fan_rpm
                    ) VALUES (
                        $ts, $ct, $cl, $cc, $cp, $cth,
                        $gt, $gl, $gc, $gp, $gv, $gth,
                        $cht, $st, $ru, $rp, $da,
                        $bp, $ac, $wp, $wm, $mp, $tp,
                        $cf, $gf
                    );";
                cmd.Parameters.AddWithValue("$ts", s.Ts);
                cmd.Parameters.AddWithValue("$ct", s.CpuTempC);
                cmd.Parameters.AddWithValue("$cl", s.CpuLoadPct);
                cmd.Parameters.AddWithValue("$cc", s.CpuClockMhz);
                cmd.Parameters.AddWithValue("$cp", s.CpuPowerW);
                cmd.Parameters.AddWithValue("$cth", s.CpuThrottling ? 1 : 0);
                cmd.Parameters.AddWithValue("$gt", s.GpuTempC);
                cmd.Parameters.AddWithValue("$gl", s.GpuLoadPct);
                cmd.Parameters.AddWithValue("$gc", s.GpuClockMhz);
                cmd.Parameters.AddWithValue("$gp", s.GpuPowerW);
                cmd.Parameters.AddWithValue("$gv", s.GpuVramUsedMb);
                cmd.Parameters.AddWithValue("$gth", s.GpuThrottling ? 1 : 0);
                cmd.Parameters.AddWithValue("$cht", s.ChassisTempC);
                cmd.Parameters.AddWithValue("$st", s.SsdTempC);
                cmd.Parameters.AddWithValue("$ru", s.RamUsedGb);
                cmd.Parameters.AddWithValue("$rp", s.RamLoadPct);
                cmd.Parameters.AddWithValue("$da", s.DiskActivePct);
                cmd.Parameters.AddWithValue("$bp", s.BatteryPct);
                cmd.Parameters.AddWithValue("$ac", s.AcOnline ? 1 : 0);
                cmd.Parameters.AddWithValue("$wp", winPlan);
                cmd.Parameters.AddWithValue("$wm", winMode);
                cmd.Parameters.AddWithValue("$mp", msiPlan);
                cmd.Parameters.AddWithValue("$tp", topProc);
                cmd.Parameters.AddWithValue("$cf", s.CpuFanRpm);
                cmd.Parameters.AddWithValue("$gf", s.GpuFanRpm);
                rowsInserted = cmd.ExecuteNonQuery();
            }

            if (rowsInserted > 0)
            {
                UpsertRollup(conn, tx, "samples_1m", (s.Ts / 60_000L) * 60_000L, s, winPlan, msiPlan, topProc);
                UpsertRollup(conn, tx, "samples_1h", (s.Ts / 3_600_000L) * 3_600_000L, s, winPlan, msiPlan, topProc);
            }

            string nextWinPlan = _lastWinPlan;
            string nextMsiPlan = _lastMsiPlan;
            long nextSpikeMs = _lastSpikeEventMs;
            long nextThrottleMs = _lastThrottleEventMs;
            long nextPruneMs = _lastPruneCheckMs;

            bool trackMsi = isMsiHardware || s.MsiScenarioId > 0;
            if (!string.IsNullOrEmpty(_lastWinPlan))
            {
                bool winChanged = !string.Equals(_lastWinPlan, winPlan, StringComparison.Ordinal);
                bool msiChanged = trackMsi && !string.Equals(_lastMsiPlan, msiPlan, StringComparison.Ordinal);
                if (winChanged || msiChanged)
                {
                    string changeMsg = trackMsi
                        ? (winChanged && msiChanged
                            ? $"Windows: {_lastWinPlan} -> {winPlan} | Scenario: {_lastMsiPlan} -> {msiPlan}"
                            : winChanged
                                ? $"Windows Plan: {_lastWinPlan} -> {winPlan} (Scenario: {msiPlan})"
                                : $"Thermal Profile: {_lastMsiPlan} -> {msiPlan} (Windows: {winPlan})")
                        : $"Windows Plan: {_lastWinPlan} -> {winPlan}";

                    InsertEventInternal(conn, tx, s.Ts, "plan_change", "info",
                        "Power Profile Switched", changeMsg,
                        winPlan, msiPlan, topProc);
                }
            }
            nextWinPlan = winPlan;
            nextMsiPlan = msiPlan;

            if ((s.CpuTempC >= 86.0 || s.GpuTempC >= 82.0) && (s.Ts - _lastSpikeEventMs > 60_000L))
            {
                nextSpikeMs = s.Ts;
                InsertEventInternal(conn, tx, s.Ts, "thermal_spike",
                    s.CpuTempC >= 93.0 || s.GpuTempC >= 86.0 ? "danger" : "warn",
                    string.Create(Inv, $"Thermal Peak: CPU {s.CpuTempC:F1}°C / GPU {s.GpuTempC:F1}°C"),
                    string.Create(Inv, $"Clock {s.CpuClockMhz / 1000.0:F2} GHz | Power {s.CpuPowerW:F0}W CPU + {s.GpuPowerW:F0}W GPU | App: {topProc}"),
                    winPlan, msiPlan, topProc);
            }

            if ((s.CpuThrottling || s.GpuThrottling) && (s.Ts - _lastThrottleEventMs > 45_000L))
            {
                nextThrottleMs = s.Ts;
                string target = s.CpuThrottling && s.GpuThrottling ? "CPU & GPU" : s.CpuThrottling ? "CPU" : "GPU";
                InsertEventInternal(conn, tx, s.Ts, "throttle", "danger",
                    $"{target} Thermal Limit Reached",
                    string.Create(Inv, $"CPU {s.CpuTempC:F1}°C ({s.CpuClockMhz:F0} MHz) | GPU {s.GpuTempC:F1}°C ({s.GpuThrottleReason}) | App: {topProc}"),
                    winPlan, msiPlan, topProc);
            }

            if (retentionDays > 0 && (s.Ts - _lastPruneCheckMs > 3_600_000L))
            {
                nextPruneMs = s.Ts;
                long cutoffMs = s.Ts - (retentionDays * 86_400_000L);
                using var pruneCmd = conn.CreateCommand();
                pruneCmd.Transaction = tx;
                pruneCmd.CommandText = "DELETE FROM samples WHERE ts < $cut; DELETE FROM samples_1m WHERE bucket_ts < $cut; DELETE FROM samples_1h WHERE bucket_ts < $cut; DELETE FROM events WHERE ts < $cut;";
                pruneCmd.Parameters.AddWithValue("$cut", cutoffMs);
                pruneCmd.ExecuteNonQuery();
            }

            tx.Commit();

            _lastWinPlan = nextWinPlan;
            _lastMsiPlan = nextMsiPlan;
            _lastSpikeEventMs = nextSpikeMs;
            _lastThrottleEventMs = nextThrottleMs;
            _lastPruneCheckMs = nextPruneMs;
        }
    }

    public int PruneOlderThanDays(int retentionDays, long? referenceNowMs = null)
    {
        if (retentionDays <= 0)
        {
            return 0;
        }

        long now = referenceNowMs ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        long cutoffMs = now - (retentionDays * 86_400_000L);

        lock (_writeLock)
        {
            if (_disposed)
            {
                return 0;
            }

            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM samples WHERE ts < $cut; DELETE FROM samples_1m WHERE bucket_ts < $cut; DELETE FROM samples_1h WHERE bucket_ts < $cut; DELETE FROM events WHERE ts < $cut;";
            cmd.Parameters.AddWithValue("$cut", cutoffMs);
            int affected = cmd.ExecuteNonQuery();
            tx.Commit();
            return affected;
        }
    }

    private static void UpsertRollup(SqliteConnection conn, SqliteTransaction tx, string table, long bucketTs, TelemetrySample s, string winPlan, string msiPlan, string topProc)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $@"
            INSERT INTO {table} (
                bucket_ts, cnt, cpu_temp_avg, cpu_temp_max, cpu_temp_min,
                cpu_load_avg, cpu_clock_avg, cpu_power_avg, cpu_throttle_cnt,
                gpu_temp_avg, gpu_temp_max, gpu_load_avg, gpu_clock_avg, gpu_power_avg, gpu_throttle_cnt,
                chassis_temp_avg, ssd_temp_avg, ram_pct_avg, disk_active_avg,
                win_plan, msi_plan, top_proc, cpu_fan_avg, gpu_fan_avg
            ) VALUES (
                $b, 1, $ct, $ct, $ct,
                $cl, $cc, $cp, $cth,
                $gt, $gt, $gl, $gc, $gp, $gth,
                $cht, $st, $rp, $da,
                $wp, $mp, $tp, $cf, $gf
            )
            ON CONFLICT(bucket_ts) DO UPDATE SET
                cpu_temp_avg = (cpu_temp_avg * cnt + $ct) / (cnt + 1),
                cpu_temp_max = MAX(cpu_temp_max, $ct),
                cpu_temp_min = MIN(cpu_temp_min, $ct),
                cpu_load_avg = (cpu_load_avg * cnt + $cl) / (cnt + 1),
                cpu_clock_avg = (cpu_clock_avg * cnt + $cc) / (cnt + 1),
                cpu_power_avg = (cpu_power_avg * cnt + $cp) / (cnt + 1),
                cpu_throttle_cnt = cpu_throttle_cnt + $cth,
                gpu_temp_avg = CASE
                    WHEN $gt <= 10.0 THEN gpu_temp_avg
                    WHEN gpu_temp_avg <= 10.0 THEN $gt
                    ELSE (gpu_temp_avg * cnt + $gt) / (cnt + 1)
                END,
                gpu_temp_max = MAX(gpu_temp_max, $gt),
                gpu_load_avg = (gpu_load_avg * cnt + $gl) / (cnt + 1),
                gpu_clock_avg = (gpu_clock_avg * cnt + $gc) / (cnt + 1),
                gpu_power_avg = (gpu_power_avg * cnt + $gp) / (cnt + 1),
                gpu_throttle_cnt = gpu_throttle_cnt + $gth,
                chassis_temp_avg = (chassis_temp_avg * cnt + $cht) / (cnt + 1),
                ssd_temp_avg = (ssd_temp_avg * cnt + $st) / (cnt + 1),
                ram_pct_avg = (ram_pct_avg * cnt + $rp) / (cnt + 1),
                disk_active_avg = (disk_active_avg * cnt + $da) / (cnt + 1),
                cpu_fan_avg = (cpu_fan_avg * cnt + $cf) / (cnt + 1),
                gpu_fan_avg = (gpu_fan_avg * cnt + $gf) / (cnt + 1),
                cnt = cnt + 1,
                win_plan = $wp,
                msi_plan = $mp,
                top_proc = CASE WHEN $ct >= cpu_temp_max THEN $tp ELSE top_proc END;";

        cmd.Parameters.AddWithValue("$b", bucketTs);
        cmd.Parameters.AddWithValue("$ct", s.CpuTempC);
        cmd.Parameters.AddWithValue("$cl", s.CpuLoadPct);
        cmd.Parameters.AddWithValue("$cc", s.CpuClockMhz);
        cmd.Parameters.AddWithValue("$cp", s.CpuPowerW);
        cmd.Parameters.AddWithValue("$cth", s.CpuThrottling ? 1 : 0);
        cmd.Parameters.AddWithValue("$gt", s.GpuTempC);
        cmd.Parameters.AddWithValue("$gl", s.GpuLoadPct);
        cmd.Parameters.AddWithValue("$gc", s.GpuClockMhz);
        cmd.Parameters.AddWithValue("$gp", s.GpuPowerW);
        cmd.Parameters.AddWithValue("$gth", s.GpuThrottling ? 1 : 0);
        cmd.Parameters.AddWithValue("$cht", s.ChassisTempC);
        cmd.Parameters.AddWithValue("$st", s.SsdTempC);
        cmd.Parameters.AddWithValue("$rp", s.RamLoadPct);
        cmd.Parameters.AddWithValue("$da", s.DiskActivePct);
        cmd.Parameters.AddWithValue("$wp", winPlan);
        cmd.Parameters.AddWithValue("$mp", msiPlan);
        cmd.Parameters.AddWithValue("$tp", topProc);
        cmd.Parameters.AddWithValue("$cf", s.CpuFanRpm);
        cmd.Parameters.AddWithValue("$gf", s.GpuFanRpm);
        cmd.ExecuteNonQuery();
    }

    public void InsertEvent(long ts, string eventType, string severity, string title, string detail, string winPlan, string msiPlan, string topProc)
    {
        lock (_writeLock)
        {
            if (_disposed)
            {
                return;
            }

            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();
            InsertEventInternal(conn, tx, ts, eventType, severity, title, detail, winPlan, msiPlan, topProc);
            tx.Commit();
        }
    }

    private static void InsertEventInternal(
        SqliteConnection conn, SqliteTransaction tx, long ts,
        string eventType, string severity, string title, string detail,
        string winPlan, string msiPlan, string topProc)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = @"
            INSERT INTO events (ts, event_type, severity, title, detail, win_plan, msi_plan, top_proc)
            VALUES ($ts, $et, $sev, $ti, $de, $wp, $mp, $tp);";
        cmd.Parameters.AddWithValue("$ts", ts);
        cmd.Parameters.AddWithValue("$et", eventType ?? "");
        cmd.Parameters.AddWithValue("$sev", severity ?? "");
        cmd.Parameters.AddWithValue("$ti", title ?? "");
        cmd.Parameters.AddWithValue("$de", detail ?? "");
        cmd.Parameters.AddWithValue("$wp", winPlan ?? "");
        cmd.Parameters.AddWithValue("$mp", msiPlan ?? "");
        cmd.Parameters.AddWithValue("$tp", topProc ?? "");
        cmd.ExecuteNonQuery();
    }

    public void InsertBenchmark(BenchmarkRunRecord b)
    {
        string mode = b.Mode ?? "cpu_multi";
        string winPlan = b.WinPlan ?? "";
        string msiPlan = b.MsiPlan ?? "";
        string notes = b.Notes ?? "";
        double effPkCpuW = b.PeakCpuPowerW > 0 ? b.PeakCpuPowerW : b.AvgLoadCpuPowerW;
        double effPkGpuW = b.PeakGpuPowerW > 0 ? b.PeakGpuPowerW : b.AvgGpuPowerW;
        double effPkCombW = b.PeakCombinedW > 0 ? b.PeakCombinedW : Math.Round(effPkCpuW + effPkGpuW, 1);
        string cooldownTxt = b.CooldownDropC >= 0
            ? string.Create(Inv, $"-{b.CooldownDropC:F1}°C")
            : string.Create(Inv, $"+{Math.Abs(b.CooldownDropC):F1}°C");

        lock (_writeLock)
        {
            if (_disposed)
            {
                return;
            }

            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = @"
                INSERT INTO benchmarks (
                    ts, start_ts, mode, duration_sec, win_plan, msi_plan, fan_profile, peak_fan_rpm,
                    start_cpu_c, peak_cpu_c, avg_cpu_c, avg_clock_mhz, avg_power_w, peak_cpu_power_w,
                    cooldown_cpu_c, cooldown_drop_c,
                    start_gpu_c, peak_gpu_c, avg_gpu_power_w, peak_gpu_power_w, peak_combined_w,
                    avg_gpu_clock_mhz, cooldown_gpu_c, throttle_pct, compute_gflops, verdict,
                    score, notes
                ) VALUES (
                    $ts, $sts, $md, $dur, $wp, $mp, $fp, $pfr,
                    $sc, $pc, $ac, $clk, $pwr, $pcpwr,
                    $cdc, $cdd,
                    $sgc, $pgc, $agp, $pgp, $pcomb,
                    $agc, $cdg, $thp, $gfl, $vrd,
                    $scr, $nt
                );";
            cmd.Parameters.AddWithValue("$ts", b.Ts);
            cmd.Parameters.AddWithValue("$sts", b.StartTs > 0 ? b.StartTs : (b.Ts - b.DurationSec * 1000L));
            cmd.Parameters.AddWithValue("$md", mode);
            cmd.Parameters.AddWithValue("$dur", b.DurationSec);
            cmd.Parameters.AddWithValue("$wp", winPlan);
            cmd.Parameters.AddWithValue("$mp", msiPlan);
            cmd.Parameters.AddWithValue("$fp", string.IsNullOrWhiteSpace(b.FanProfileUsed) ? "Auto" : b.FanProfileUsed);
            cmd.Parameters.AddWithValue("$pfr", b.PeakFanRpm);
            cmd.Parameters.AddWithValue("$sc", b.StartCpuTempC);
            cmd.Parameters.AddWithValue("$pc", b.PeakCpuTempC);
            cmd.Parameters.AddWithValue("$ac", b.AvgLoadCpuTempC);
            cmd.Parameters.AddWithValue("$clk", b.AvgLoadCpuClockMhz);
            cmd.Parameters.AddWithValue("$pwr", b.AvgLoadCpuPowerW);
            cmd.Parameters.AddWithValue("$pcpwr", effPkCpuW);
            cmd.Parameters.AddWithValue("$cdc", b.Cooldown15sCpuTempC);
            cmd.Parameters.AddWithValue("$cdd", b.CooldownDropC);
            cmd.Parameters.AddWithValue("$sgc", b.StartGpuTempC);
            cmd.Parameters.AddWithValue("$pgc", b.PeakGpuTempC);
            cmd.Parameters.AddWithValue("$agp", b.AvgGpuPowerW);
            cmd.Parameters.AddWithValue("$pgp", effPkGpuW);
            cmd.Parameters.AddWithValue("$pcomb", effPkCombW);
            cmd.Parameters.AddWithValue("$agc", b.AvgGpuClockMhz);
            cmd.Parameters.AddWithValue("$cdg", b.Cooldown15sGpuTempC);
            cmd.Parameters.AddWithValue("$thp", b.ThrottlePct);
            cmd.Parameters.AddWithValue("$gfl", b.ComputeGflops);
            cmd.Parameters.AddWithValue("$vrd", string.IsNullOrWhiteSpace(b.Verdict) ? "PASS" : b.Verdict);
            cmd.Parameters.AddWithValue("$scr", b.Score);
            cmd.Parameters.AddWithValue("$nt", notes);
            cmd.ExecuteNonQuery();

            InsertEventInternal(conn, tx, b.Ts, "benchmark", "info",
                string.Create(Inv, $"Stress Test ({mode}) Finished - Score {b.Score}/100"),
                string.Create(Inv, $"Peak CPU {b.PeakCpuTempC:F1}°C | Peak GPU {b.PeakGpuTempC:F1}°C ({b.AvgGpuPowerW:F0}W) | 15s Cooldown {cooldownTxt}"),
                winPlan, msiPlan, "Stress Lab");
            tx.Commit();
        }
    }

    public RecordingSession StartSession(string name, string winPlan, string msiPlan, string notes = "")
    {
        string safeWinPlan = winPlan ?? "";
        string safeMsiPlan = msiPlan ?? "";
        string safeNotes = notes ?? "";

        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            using (var closeCmd = conn.CreateCommand())
            {
                closeCmd.Transaction = tx;
                closeCmd.CommandText = "UPDATE sessions SET end_ts = $now WHERE end_ts = 0;";
                closeCmd.Parameters.AddWithValue("$now", now);
                closeCmd.ExecuteNonQuery();
            }

            string cleanName = string.IsNullOrWhiteSpace(name)
                ? $"Session {DateTime.Now.ToString("MMM dd HH:mm", Inv)}"
                : name.Trim();

            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = @"
                INSERT INTO sessions (name, start_ts, end_ts, win_plan, msi_plan, notes)
                VALUES ($n, $st, 0, $wp, $mp, $nt);
                SELECT last_insert_rowid();";
            cmd.Parameters.AddWithValue("$n", cleanName);
            cmd.Parameters.AddWithValue("$st", now);
            cmd.Parameters.AddWithValue("$wp", safeWinPlan);
            cmd.Parameters.AddWithValue("$mp", safeMsiPlan);
            cmd.Parameters.AddWithValue("$nt", safeNotes);
            long id = Convert.ToInt64(cmd.ExecuteScalar() ?? 0L, Inv);
            tx.Commit();

            return new RecordingSession
            {
                Id = id,
                Name = cleanName,
                StartTs = now,
                EndTs = 0,
                WinPlan = safeWinPlan,
                MsiPlan = safeMsiPlan,
                Notes = safeNotes
            };
        }
    }

    public void StopActiveSession()
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE sessions SET end_ts = $now WHERE end_ts = 0;";
            cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            cmd.ExecuteNonQuery();
        }
    }

    public List<RecordingSession> GetSessions(int limit = 30)
    {
        var list = new List<RecordingSession>();
        using var conn = OpenConnection(readOnly: true);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, name, start_ts, end_ts, win_plan, msi_plan, notes FROM sessions ORDER BY start_ts DESC LIMIT $lim;";
        cmd.Parameters.AddWithValue("$lim", limit);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add(new RecordingSession
            {
                Id = r.GetInt64(0),
                Name = r.GetString(1),
                StartTs = r.GetInt64(2),
                EndTs = r.GetInt64(3),
                WinPlan = r.GetString(4),
                MsiPlan = r.GetString(5),
                Notes = r.GetString(6)
            });
        }
        return list;
    }

    public WindowMetricsSummary ComputeWindowSummary(long fromTs, long toTs, string label, int intervalMs)
    {
        if (toTs <= 0)
        {
            toTs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        }

        var sum = new WindowMetricsSummary { Label = label, FromTs = fromTs, ToTs = toTs };

        using var conn = OpenConnection(readOnly: true);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT cpu_temp, gpu_temp, cpu_clock, cpu_power, gpu_power, win_plan, msi_plan, cpu_fan_rpm, gpu_fan_rpm
            FROM samples WHERE ts >= $f AND ts <= $t ORDER BY ts ASC;";
        cmd.Parameters.AddWithValue("$f", fromTs);
        cmd.Parameters.AddWithValue("$t", toTs);

        const double AmbientRefC = 25.0;
        const double MinPowerW = 12.0;

        var cpuTemps = new List<double>();
        var gpuTemps = new List<double>();
        double cSum = 0, gSum = 0, clkSum = 0, cpSum = 0, gpSum = 0, cwDeltaTSum = 0, cwPowerSum = 0;
        int over85Cnt = 0;
        long fanSum = 0;
        int fanCnt = 0;
        var planCounts = new Dictionary<string, int>(StringComparer.Ordinal);

        using (var r = cmd.ExecuteReader())
        {
            while (r.Read())
            {
                double ct = r.GetDouble(0), gt = r.GetDouble(1);
                double cp = r.GetDouble(3);
                cpuTemps.Add(ct);
                cSum += ct;
                if (gt > 10.0)
                {
                    gpuTemps.Add(gt);
                    gSum += gt;
                }
                clkSum += r.GetDouble(2);
                cpSum += cp;
                gpSum += r.GetDouble(4);
                if (cp >= MinPowerW)
                {
                    cwDeltaTSum += Math.Max(0.0, ct - AmbientRefC);
                    cwPowerSum += cp;
                }
                if (ct >= 85.0)
                    over85Cnt++;
                int cFan = r.IsDBNull(7) ? 0 : r.GetInt32(7);
                int gFan = r.IsDBNull(8) ? 0 : r.GetInt32(8);
                int maxFan = Math.Max(cFan, gFan);
                if (maxFan > 0)
                {
                    fanSum += maxFan;
                    fanCnt++;
                }
                string wp = r.GetString(5);
                string mp = r.GetString(6);
                string pk = string.IsNullOrWhiteSpace(mp) || mp == wp ? wp : $"{wp} / {mp}";
                planCounts[pk] = planCounts.GetValueOrDefault(pk) + 1;
            }
        }

        int n = cpuTemps.Count;
        if (n == 0)
        {
            string rollupTable = (toTs - fromTs) <= 86_400_000L * 45 ? "samples_1m" : "samples_1h";
            using var rCmd = conn.CreateCommand();
            rCmd.CommandText = $@"
                SELECT cpu_temp_avg, gpu_temp_avg, cpu_clock_avg, cpu_power_avg, gpu_power_avg, win_plan, msi_plan, cpu_fan_avg, gpu_fan_avg, cpu_temp_max, gpu_temp_max, cnt
                FROM {rollupTable}
                WHERE bucket_ts >= $f AND bucket_ts <= $t
                ORDER BY bucket_ts ASC;";
            rCmd.Parameters.AddWithValue("$f", fromTs);
            rCmd.Parameters.AddWithValue("$t", toTs);
            double rMaxCpu = 0, rMaxGpu = 0;
            long totalWeight = 0;
            long gpuWeight = 0;
            using var rr = rCmd.ExecuteReader();
            while (rr.Read())
            {
                int w = Math.Max(1, rr.GetInt32(11));
                double ct = rr.GetDouble(0), gt = rr.GetDouble(1);
                double cp = rr.GetDouble(3);
                cpuTemps.Add(ct);
                cSum += ct * w;
                if (gt > 10.0)
                {
                    gpuTemps.Add(gt);
                    gSum += gt * w;
                    gpuWeight += w;
                }
                clkSum += rr.GetDouble(2) * w;
                cpSum += cp * w;
                gpSum += rr.GetDouble(4) * w;
                if (cp >= MinPowerW)
                {
                    cwDeltaTSum += Math.Max(0.0, ct - AmbientRefC) * w;
                    cwPowerSum += cp * w;
                }
                if (ct >= 85.0)
                    over85Cnt += w;
                double maxFan = Math.Max(rr.IsDBNull(7) ? 0 : rr.GetDouble(7), rr.IsDBNull(8) ? 0 : rr.GetDouble(8));
                if (maxFan > 0)
                {
                    fanSum += (long)Math.Round(maxFan * w);
                    fanCnt += w;
                }
                if (rr.GetDouble(9) > rMaxCpu)
                    rMaxCpu = rr.GetDouble(9);
                if (rr.GetDouble(10) > rMaxGpu)
                    rMaxGpu = rr.GetDouble(10);
                string wp = rr.GetString(5);
                string mp = rr.GetString(6);
                string pk = string.IsNullOrWhiteSpace(mp) || mp == wp ? wp : $"{wp} / {mp}";
                planCounts[pk] = planCounts.GetValueOrDefault(pk) + w;
                totalWeight += w;
            }

            if (totalWeight > 0)
            {
                cpuTemps.Sort();
                gpuTemps.Sort();
                int rn = cpuTemps.Count;
                int rp95 = Math.Clamp((int)Math.Ceiling(rn * 0.95) - 1, 0, rn - 1);
                sum.SampleCount = totalWeight;
                sum.DurationMinutes = Math.Round((totalWeight * Math.Max(0.5, intervalMs / 1000.0)) / 60.0, 1);
                sum.AvgCpuC = Math.Round(cSum / totalWeight, 1);
                sum.P95CpuC = Math.Round(cpuTemps[rp95], 1);
                sum.MaxCpuC = Math.Round(Math.Max(cpuTemps[^1], rMaxCpu), 1);
                if (gpuWeight > 0 && gpuTemps.Count > 0)
                {
                    int rgn = gpuTemps.Count;
                    int rgp95 = Math.Clamp((int)Math.Ceiling(rgn * 0.95) - 1, 0, rgn - 1);
                    sum.AvgGpuC = Math.Round(gSum / gpuWeight, 1);
                    sum.P95GpuC = Math.Round(gpuTemps[rgp95], 1);
                    sum.MaxGpuC = Math.Round(Math.Max(gpuTemps[^1], rMaxGpu), 1);
                }
                else
                {
                    sum.AvgGpuC = 0;
                    sum.P95GpuC = 0;
                    sum.MaxGpuC = Math.Round(rMaxGpu, 1);
                }
                sum.AvgClockGhz = Math.Round((clkSum / totalWeight) / 1000.0, 2);
                sum.AvgCpuPowerW = Math.Round(cpSum / totalWeight, 1);
                sum.AvgGpuPowerW = Math.Round(gpSum / totalWeight, 1);
                sum.AvgCpuCPerWatt = Math.Round(cwPowerSum > 0 ? cwDeltaTSum / cwPowerSum : 0, 2);
                sum.AvgFanRpm = fanCnt > 0 ? (int)Math.Round(fanSum / (double)fanCnt) : 0;
                sum.Over85Pct = Math.Round(over85Cnt * 100.0 / totalWeight, 1);
                sum.DominantPlans = planCounts.OrderByDescending(kv => kv.Value).First().Key;
            }
            return sum;
        }

        sum.SampleCount = n;
        cpuTemps.Sort();
        gpuTemps.Sort();
        int p95Idx = Math.Clamp((int)Math.Ceiling(n * 0.95) - 1, 0, n - 1);
        sum.DurationMinutes = Math.Round((n * Math.Max(0.5, intervalMs / 1000.0)) / 60.0, 1);
        sum.AvgCpuC = Math.Round(cSum / n, 1);
        sum.P95CpuC = Math.Round(cpuTemps[p95Idx], 1);
        sum.MaxCpuC = Math.Round(cpuTemps[^1], 1);
        if (gpuTemps.Count > 0)
        {
            int gP95Idx = Math.Clamp((int)Math.Ceiling(gpuTemps.Count * 0.95) - 1, 0, gpuTemps.Count - 1);
            sum.AvgGpuC = Math.Round(gSum / gpuTemps.Count, 1);
            sum.P95GpuC = Math.Round(gpuTemps[gP95Idx], 1);
            sum.MaxGpuC = Math.Round(gpuTemps[^1], 1);
        }
        else
        {
            sum.AvgGpuC = 0;
            sum.P95GpuC = 0;
            sum.MaxGpuC = 0;
        }
        sum.AvgClockGhz = Math.Round((clkSum / n) / 1000.0, 2);
        sum.AvgCpuPowerW = Math.Round(cpSum / n, 1);
        sum.AvgGpuPowerW = Math.Round(gpSum / n, 1);
        sum.AvgCpuCPerWatt = Math.Round(cwPowerSum > 0 ? cwDeltaTSum / cwPowerSum : 0, 2);
        sum.AvgFanRpm = fanCnt > 0 ? (int)Math.Round(fanSum / (double)fanCnt) : 0;
        sum.Over85Pct = Math.Round(over85Cnt * 100.0 / n, 1);
        sum.DominantPlans = planCounts.OrderByDescending(kv => kv.Value).First().Key;
        return sum;
    }

    public (string Resolution, List<TelemetrySample> Points, List<ThermalEventItem> Events) QueryHistory(long fromTs, long toTs, int maxPoints = 850)
    {
        using var conn = OpenConnection(readOnly: true);

        long evFromTs = fromTs;
        if (toTs <= 0)
        {
            toTs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        }
        if (fromTs <= 0)
        {
            using var minCmd = conn.CreateCommand();
            minCmd.CommandText = @"
                SELECT COALESCE(MIN(t), 0) FROM (
                    SELECT MIN(ts) AS t FROM samples
                    UNION ALL
                    SELECT MIN(bucket_ts) AS t FROM samples_1h
                ) WHERE t IS NOT NULL AND t > 0;";
            long minTs = Convert.ToInt64(minCmd.ExecuteScalar() ?? 0L, Inv);
            fromTs = minTs > 0 ? minTs : Math.Max(1L, toTs - 60_000L);
            evFromTs = minTs > 0 ? minTs : 0L;
        }

        long spanMs = Math.Max(1000L, toTs - fromTs);
        string resolution;
        var raw = new List<TelemetrySample>();

        if (spanMs <= 3_600_000L * 6)
        {
            resolution = "raw";
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                SELECT ts, cpu_temp, cpu_load, cpu_clock, cpu_power, cpu_throttle,
                       gpu_temp, gpu_load, gpu_clock, gpu_power, gpu_vram, gpu_throttle,
                       chassis_temp, ssd_temp, ram_used, ram_pct, disk_active,
                       bat_pct, ac_online, win_plan, win_mode, msi_plan, top_proc,
                       cpu_fan_rpm, gpu_fan_rpm
                FROM samples
                WHERE ts >= $from AND ts <= $to
                ORDER BY ts ASC;";
            cmd.Parameters.AddWithValue("$from", fromTs);
            cmd.Parameters.AddWithValue("$to", toTs);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                raw.Add(new TelemetrySample
                {
                    Ts = r.GetInt64(0),
                    CpuTempC = r.GetDouble(1),
                    CpuLoadPct = r.GetDouble(2),
                    CpuClockMhz = r.GetDouble(3),
                    CpuPowerW = r.GetDouble(4),
                    CpuThrottling = r.GetInt32(5) != 0,
                    GpuTempC = r.GetDouble(6),
                    GpuLoadPct = r.GetDouble(7),
                    GpuClockMhz = r.GetDouble(8),
                    GpuPowerW = r.GetDouble(9),
                    GpuVramUsedMb = r.GetDouble(10),
                    GpuThrottling = r.GetInt32(11) != 0,
                    ChassisTempC = r.GetDouble(12),
                    SsdTempC = r.GetDouble(13),
                    RamUsedGb = r.GetDouble(14),
                    RamLoadPct = r.GetDouble(15),
                    DiskActivePct = r.GetDouble(16),
                    BatteryPct = r.GetDouble(17),
                    AcOnline = r.GetInt32(18) != 0,
                    WindowsPowerPlan = r.GetString(19),
                    WindowsPowerMode = r.GetString(20),
                    MsiPowerPlan = r.GetString(21),
                    TopProcess = r.GetString(22),
                    CpuFanRpm = r.GetInt32(23),
                    GpuFanRpm = r.GetInt32(24)
                });
            }
        }
        else
        {
            string table = spanMs <= 86_400_000L * 45 ? "samples_1m" : "samples_1h";
            resolution = table == "samples_1m" ? "1m_rollup" : "1h_rollup";
            long bucketMs = table == "samples_1m" ? 60_000L : 3_600_000L;
            long alignedFrom = (fromTs / bucketMs) * bucketMs;
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $@"
                SELECT bucket_ts, cpu_temp_avg, cpu_temp_max, cpu_load_avg, cpu_clock_avg, cpu_power_avg, cpu_throttle_cnt,
                       gpu_temp_avg, gpu_temp_max, gpu_load_avg, gpu_clock_avg, gpu_power_avg, gpu_throttle_cnt,
                       chassis_temp_avg, ssd_temp_avg, ram_pct_avg, disk_active_avg,
                       win_plan, msi_plan, top_proc, cpu_fan_avg, gpu_fan_avg
                FROM {table}
                WHERE bucket_ts >= $from AND bucket_ts <= $to
                ORDER BY bucket_ts ASC;";
            cmd.Parameters.AddWithValue("$from", alignedFrom);
            cmd.Parameters.AddWithValue("$to", toTs);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                raw.Add(new TelemetrySample
                {
                    Ts = r.GetInt64(0),
                    CpuTempC = Math.Round(r.GetDouble(1), 1),
                    CpuLoadPct = Math.Round(r.GetDouble(3), 1),
                    CpuClockMhz = Math.Round(r.GetDouble(4), 0),
                    CpuPowerW = Math.Round(r.GetDouble(5), 1),
                    CpuThrottling = r.GetInt32(6) > 0,
                    GpuTempC = Math.Round(r.GetDouble(7), 1),
                    GpuLoadPct = Math.Round(r.GetDouble(9), 1),
                    GpuClockMhz = Math.Round(r.GetDouble(10), 0),
                    GpuPowerW = Math.Round(r.GetDouble(11), 1),
                    GpuThrottling = r.GetInt32(12) > 0,
                    ChassisTempC = Math.Round(r.GetDouble(13), 1),
                    SsdTempC = Math.Round(r.GetDouble(14), 1),
                    RamLoadPct = Math.Round(r.GetDouble(15), 1),
                    DiskActivePct = Math.Round(r.GetDouble(16), 1),
                    WindowsPowerPlan = r.GetString(17),
                    MsiPowerPlan = r.GetString(18),
                    TopProcess = r.GetString(19),
                    CpuFanRpm = (int)Math.Round(r.GetDouble(20)),
                    GpuFanRpm = (int)Math.Round(r.GetDouble(21))
                });
            }
        }

        var downsampled = DownsamplePreservingPeaks(raw, maxPoints);

        var events = new List<ThermalEventItem>();
        using (var evCmd = conn.CreateCommand())
        {
            evCmd.CommandText = @"
                SELECT id, ts, event_type, severity, title, detail, win_plan, msi_plan, top_proc
                FROM events
                WHERE ts >= $from AND ts <= $to
                ORDER BY ts DESC
                LIMIT 120;";
            evCmd.Parameters.AddWithValue("$from", evFromTs);
            evCmd.Parameters.AddWithValue("$to", toTs);
            using var er = evCmd.ExecuteReader();
            while (er.Read())
            {
                events.Add(new ThermalEventItem
                {
                    Id = er.GetInt64(0),
                    Ts = er.GetInt64(1),
                    EventType = er.GetString(2),
                    Severity = er.GetString(3),
                    Title = er.GetString(4),
                    Detail = er.GetString(5),
                    WinPlan = er.GetString(6),
                    MsiPlan = er.GetString(7),
                    TopProcess = er.GetString(8)
                });
            }
        }

        return (resolution, downsampled, events);
    }

    private static List<TelemetrySample> DownsamplePreservingPeaks(List<TelemetrySample> src, int maxPoints)
    {
        int limit = Math.Max(2, maxPoints);
        if (src.Count <= limit)
        {
            return src;
        }

        int numBuckets = Math.Max(1, limit / 2);
        var result = new List<TelemetrySample>(limit);

        for (int b = 0; b < numBuckets; b++)
        {
            int start = (int)((long)b * src.Count / numBuckets);
            int end = (int)((long)(b + 1) * src.Count / numBuckets);
            if (end <= start)
            {
                continue;
            }

            TelemetrySample firstSample = src[start];
            TelemetrySample peakSample = src[start];
            double maxHeat = firstSample.CpuTempC + firstSample.GpuTempC * 0.7;

            TelemetrySample? throttleSample = (firstSample.CpuThrottling || firstSample.GpuThrottling) ? firstSample : null;
            double maxThrottleHeat = throttleSample != null ? maxHeat : double.MinValue;

            for (int i = start + 1; i < end; i++)
            {
                var cur = src[i];
                double h = cur.CpuTempC + cur.GpuTempC * 0.7;
                if (h > maxHeat)
                {
                    maxHeat = h;
                    peakSample = cur;
                }
                if ((cur.CpuThrottling || cur.GpuThrottling) && h > maxThrottleHeat)
                {
                    maxThrottleHeat = h;
                    throttleSample = cur;
                }
            }

            if (throttleSample != null && !ReferenceEquals(throttleSample, peakSample) && throttleSample.Ts != peakSample.Ts)
            {
                result.Add(peakSample);
                result.Add(throttleSample);
            }
            else
            {
                result.Add(firstSample);
                if (!ReferenceEquals(firstSample, peakSample) && peakSample.Ts != firstSample.Ts)
                {
                    result.Add(peakSample);
                }
            }
        }

        result.Sort((a, b) => a.Ts.CompareTo(b.Ts));
        return result;
    }

    public List<ThermalEventItem> GetRecentEvents(int limit = 30)
    {
        var list = new List<ThermalEventItem>();
        using var conn = OpenConnection(readOnly: true);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT id, ts, event_type, severity, title, detail, win_plan, msi_plan, top_proc
            FROM events ORDER BY ts DESC LIMIT $lim;";
        cmd.Parameters.AddWithValue("$lim", limit);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add(new ThermalEventItem
            {
                Id = r.GetInt64(0),
                Ts = r.GetInt64(1),
                EventType = r.GetString(2),
                Severity = r.GetString(3),
                Title = r.GetString(4),
                Detail = r.GetString(5),
                WinPlan = r.GetString(6),
                MsiPlan = r.GetString(7),
                TopProcess = r.GetString(8)
            });
        }
        return list;
    }

    public List<BenchmarkRunRecord> GetBenchmarks(int limit = 25)
    {
        var list = new List<BenchmarkRunRecord>();
        using var conn = OpenConnection(readOnly: true);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT id, ts, mode, duration_sec, win_plan, msi_plan,
                   start_cpu_c, peak_cpu_c, avg_cpu_c, avg_clock_mhz, avg_power_w,
                   cooldown_cpu_c, cooldown_drop_c,
                   start_gpu_c, peak_gpu_c, avg_gpu_power_w, avg_gpu_clock_mhz, cooldown_gpu_c,
                   score, notes, peak_cpu_power_w, peak_gpu_power_w,
                   start_ts, peak_combined_w, throttle_pct, peak_fan_rpm, fan_profile, compute_gflops, verdict
            FROM benchmarks ORDER BY ts DESC LIMIT $lim;";
        cmd.Parameters.AddWithValue("$lim", limit);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            long endTs = r.GetInt64(1);
            int durSec = r.GetInt32(3);
            double avgCpuW = r.GetDouble(10);
            double avgGpuW = r.GetDouble(15);
            double pkCpuW = r.IsDBNull(20) ? 0 : r.GetDouble(20);
            double pkGpuW = r.IsDBNull(21) ? 0 : r.GetDouble(21);
            long stTs = r.IsDBNull(22) ? 0 : r.GetInt64(22);
            double pkCombW = r.IsDBNull(23) ? 0 : r.GetDouble(23);
            double thPct = r.IsDBNull(24) ? 0 : r.GetDouble(24);
            int pkFan = r.IsDBNull(25) ? 0 : r.GetInt32(25);
            string fanProf = r.IsDBNull(26) ? "Auto" : r.GetString(26);
            double gflops = r.IsDBNull(27) ? 0 : r.GetDouble(27);
            string vrd = r.IsDBNull(28) ? "" : r.GetString(28);

            double effPkCpuW = pkCpuW > 0 ? pkCpuW : avgCpuW;
            double effPkGpuW = pkGpuW > 0 ? pkGpuW : avgGpuW;
            list.Add(new BenchmarkRunRecord
            {
                Id = r.GetInt64(0),
                Ts = endTs,
                StartTs = stTs > 0 ? stTs : (endTs - durSec * 1000L),
                Mode = r.GetString(2),
                DurationSec = durSec,
                WinPlan = r.GetString(4),
                MsiPlan = r.GetString(5),
                FanProfileUsed = string.IsNullOrWhiteSpace(fanProf) ? "Auto" : fanProf,
                PeakFanRpm = pkFan,
                StartCpuTempC = r.GetDouble(6),
                PeakCpuTempC = r.GetDouble(7),
                AvgLoadCpuTempC = r.GetDouble(8),
                AvgLoadCpuClockMhz = r.GetDouble(9),
                AvgLoadCpuPowerW = avgCpuW,
                PeakCpuPowerW = effPkCpuW,
                Cooldown15sCpuTempC = r.GetDouble(11),
                CooldownDropC = r.GetDouble(12),
                StartGpuTempC = r.GetDouble(13),
                PeakGpuTempC = r.GetDouble(14),
                AvgGpuPowerW = avgGpuW,
                PeakGpuPowerW = effPkGpuW,
                PeakCombinedW = pkCombW > 0 ? pkCombW : Math.Round(effPkCpuW + effPkGpuW, 1),
                AvgGpuClockMhz = r.GetDouble(16),
                Cooldown15sGpuTempC = r.GetDouble(17),
                ThrottlePct = thPct,
                ComputeGflops = gflops,
                Verdict = string.IsNullOrWhiteSpace(vrd) ? "PASS" : vrd,
                Score = r.GetInt32(18),
                Notes = r.GetString(19)
            });
        }
        return list;
    }

    public SqliteConnection OpenReadConnection() => OpenConnection(readOnly: true);

    public double GetDatabaseSizeMb()
    {
        long bytes = 0;
        try
        {
            if (File.Exists(_dbPath))
                bytes += new FileInfo(_dbPath).Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }

        try
        {
            string walPath = _dbPath + "-wal";
            if (File.Exists(walPath))
                bytes += new FileInfo(walPath).Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }

        return Math.Round(bytes / (1024.0 * 1024.0), 2);
    }

    public string ExportCsv(long fromTs, long toTs, string exportDir)
    {
        Directory.CreateDirectory(exportDir);
        string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss_fff", Inv);
        string filePath = Path.Combine(exportDir, $"CrossSpace_Telemetry_{stamp}.csv");
        int suffix = 1;
        while (File.Exists(filePath))
        {
            filePath = Path.Combine(exportDir, $"CrossSpace_Telemetry_{stamp}_{suffix++}.csv");
        }

        using var conn = OpenConnection(readOnly: true);
        if (fromTs <= 0)
            fromTs = 0;
        if (toTs <= 0)
            toTs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT ts, cpu_temp, cpu_load, cpu_clock, cpu_power, cpu_throttle,
                   gpu_temp, gpu_load, gpu_clock, gpu_power, gpu_vram, gpu_throttle,
                   chassis_temp, ssd_temp, ram_used, ram_pct, disk_active,
                   bat_pct, ac_online, win_plan, win_mode, msi_plan, top_proc,
                   cpu_fan_rpm, gpu_fan_rpm
            FROM samples
            WHERE ts >= $from AND ts <= $to
            ORDER BY ts ASC;";
        cmd.Parameters.AddWithValue("$from", fromTs);
        cmd.Parameters.AddWithValue("$to", toTs);

        using var sw = new StreamWriter(filePath, false, Encoding.UTF8);
        sw.WriteLine("TimestampISO,CpuTempC,CpuLoadPct,CpuClockMhz,CpuPowerW,CpuThrottling,GpuTempC,GpuLoadPct,GpuClockMhz,GpuPowerW,GpuVramMb,GpuThrottling,ChassisTempC,SsdTempC,RamUsedGb,RamPct,DiskActivePct,BatteryPct,AcOnline,CpuFanRpm,GpuFanRpm,WindowsPowerPlan,WindowsPowerMode,SystemProfile,TopProcess");

        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            string iso = DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(0)).ToLocalTime().ToString("yyyy-MM-ddTHH:mm:sszzz", Inv);
            sw.WriteLine(string.Join(",",
                iso,
                r.GetDouble(1).ToString("F1", Inv),
                r.GetDouble(2).ToString("F1", Inv),
                r.GetDouble(3).ToString("F0", Inv),
                r.GetDouble(4).ToString("F1", Inv),
                r.GetInt32(5),
                r.GetDouble(6).ToString("F1", Inv),
                r.GetDouble(7).ToString("F1", Inv),
                r.GetDouble(8).ToString("F0", Inv),
                r.GetDouble(9).ToString("F1", Inv),
                r.GetDouble(10).ToString("F0", Inv),
                r.GetInt32(11),
                r.GetDouble(12).ToString("F1", Inv),
                r.GetDouble(13).ToString("F1", Inv),
                r.GetDouble(14).ToString("F2", Inv),
                r.GetDouble(15).ToString("F1", Inv),
                r.GetDouble(16).ToString("F1", Inv),
                r.GetDouble(17).ToString("F0", Inv),
                r.GetInt32(18),
                r.GetInt32(23),
                r.GetInt32(24),
                EscapeCsvField(r.GetString(19)),
                EscapeCsvField(r.GetString(20)),
                EscapeCsvField(r.GetString(21)),
                EscapeCsvField(r.GetString(22))
            ));
        }

        return filePath;
    }

    public static string ExportHtmlReport(string baseCsvPath, HardwareIdentity id, DiagnosticsReport diag)
    {
        string htmlPath = Path.ChangeExtension(baseCsvPath, ".report.html");
        string enc(string? v) => WebUtility.HtmlEncode(v ?? "");

        var sb = new StringBuilder();
        sb.AppendLine("<!DOCTYPE html><html lang='en'><head><meta charset='UTF-8'/><title>CrossSpace Thermal &amp; System Report</title>");
        sb.AppendLine("<style>body{font-family:'Segoe UI',sans-serif;background:#0b0f17;color:#f1f5f9;max-width:1040px;margin:32px auto;padding:0 20px;}");
        sb.AppendLine(".card{background:#131b2b;border:1px solid rgba(148,163,184,0.18);border-radius:12px;padding:20px;margin-bottom:18px;}");
        sb.AppendLine("h1{font-size:22px;margin:0 0 6px;} h2{font-size:16px;color:#38bdf8;margin:0 0 12px;}");
        sb.AppendLine(".kpis{display:grid;grid-template-columns:repeat(4,1fr);gap:12px;} .kpi{background:#0e1420;padding:12px;border-radius:8px;}");
        sb.AppendLine(".kpi span{display:block;font-size:11px;color:#94a3b8;} .kpi strong{font-size:18px;}");
        sb.AppendLine("table{width:100%;border-collapse:collapse;font-size:13px;} th,td{padding:8px 10px;border-bottom:1px solid rgba(148,163,184,0.12);text-align:left;} th{color:#94a3b8;}</style></head><body>");
        sb.AppendLine(string.Create(Inv, $"<div class='card'><h1>CrossSpace - Hardware &amp; Thermal Diagnostic Report</h1><div style='color:#94a3b8;font-size:13px'>Generated {DateTime.Now:yyyy-MM-dd HH:mm:ss} | {enc(id.LaptopModel)} | {enc(id.CpuName)} | {enc(id.GpuName)}</div></div>"));
        sb.AppendLine(string.Create(Inv, $"<div class='card'><h2>Thermal Health Score: {diag.ThermalHealthScore}/100 ({enc(diag.HealthGrade)})</h2><div class='kpis'>"));
        sb.AppendLine(string.Create(Inv, $"<div class='kpi'><span>Steady Idle CPU</span><strong>{diag.IdleCpuBaselineC:F1} °C</strong></div>"));
        sb.AppendLine(string.Create(Inv, $"<div class='kpi'><span>Active Load CPU</span><strong>{diag.LoadCpuBaselineC:F1} °C</strong></div>"));
        sb.AppendLine(string.Create(Inv, $"<div class='kpi'><span>Sustained Boost</span><strong>{diag.SustainedLoadClockGhz:F2} GHz</strong></div>"));
        sb.AppendLine(string.Create(Inv, $"<div class='kpi'><span>Thermal Throttling</span><strong>{diag.CpuThrottleTimePct:F2}%</strong></div></div><ul>"));
        foreach (var f in diag.Findings)
        {
            sb.AppendLine($"<li style='margin-top:6px'>{enc(f)}</li>");
        }
        sb.AppendLine("</ul></div>");

        sb.AppendLine("<div class='card'><h2>Power Profile Matrix</h2><table><thead><tr><th>Windows Plan</th><th>System Profile</th><th>Duration</th><th>Idle CPU</th><th>Load CPU</th><th>Peak CPU</th><th>Peak GPU</th><th>Avg Clock</th></tr></thead><tbody>");
        foreach (var p in diag.PlanMatrix)
        {
            sb.AppendLine(string.Create(Inv, $"<tr><td>{enc(p.WinPlan)}</td><td>{enc(p.MsiPlan)}</td><td>{p.DurationMinutes:F1} min</td><td>{p.AvgIdleCpuC:F1} °C</td><td>{p.AvgLoadCpuC:F1} °C</td><td>{p.MaxCpuC:F1} °C</td><td>{p.MaxGpuC:F1} °C</td><td>{p.AvgClockMhz / 1000.0:F2} GHz</td></tr>"));
        }
        sb.AppendLine("</tbody></table></div>");

        if (diag.Benchmarks.Count > 0)
        {
            sb.AppendLine("<div class='card'><h2>Stress &amp; Baseline Benchmark Runs</h2><table><thead><tr><th>Mode</th><th>Profiles</th><th>Peak CPU</th><th>Peak GPU</th><th>Sustained Clock</th><th>15s Cooldown</th><th>Score</th></tr></thead><tbody>");
            foreach (var b in diag.Benchmarks)
            {
                string cdTxt = b.CooldownDropC >= 0
                    ? string.Create(Inv, $"-{b.CooldownDropC:F1} °C")
                    : string.Create(Inv, $"+{Math.Abs(b.CooldownDropC):F1} °C");
                sb.AppendLine(string.Create(Inv, $"<tr><td>{enc(b.Mode)}</td><td>{enc(b.WinPlan)} / {enc(b.MsiPlan)}</td><td>{b.PeakCpuTempC:F1} °C</td><td>{b.PeakGpuTempC:F1} °C ({b.AvgGpuPowerW:F0} W)</td><td>{b.AvgLoadCpuClockMhz / 1000.0:F2} GHz</td><td>{cdTxt}</td><td>{b.Score}/100</td></tr>"));
            }
            sb.AppendLine("</tbody></table></div>");
        }

        sb.AppendLine("</body></html>");
        File.WriteAllText(htmlPath, sb.ToString(), Encoding.UTF8);
        return htmlPath;
    }

    /// <summary>
    /// Sanitizes string cells against CSV formula injection (=, +, -, @, tab, CR, LF, leading whitespace) and quotes RFC 4180 delimiters.
    /// </summary>
    public static string EscapeCsvField(string? value)
    {
        string s = value ?? "";
        if (s.Length > 0 && (s[0] is '=' or '+' or '-' or '@' or '\t' or '\r' or '\n'
            || (s.TrimStart() is { Length: > 0 } trimmed && trimmed[0] is '=' or '+' or '-' or '@')))
        {
            s = "'" + s;
        }

        if (s.IndexOfAny(new[] { ',', '"', '\r', '\n' }) >= 0)
        {
            return $"\"{s.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
        }

        return s;
    }

    public void VacuumDatabase()
    {
        lock (_writeLock)
        {
            if (_disposed)
            {
                return;
            }

            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE); VACUUM;";
            cmd.ExecuteNonQuery();
        }
    }

    public void ClearEvents()
    {
        lock (_writeLock)
        {
            if (_disposed)
            {
                return;
            }

            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM events;";
            cmd.ExecuteNonQuery();
        }
    }

    public void DeleteBenchmark(long id)
    {
        lock (_writeLock)
        {
            if (_disposed)
            {
                return;
            }

            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM benchmarks WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
        }
    }

    public void ClearBenchmarks()
    {
        lock (_writeLock)
        {
            if (_disposed)
            {
                return;
            }

            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM benchmarks;";
            cmd.ExecuteNonQuery();
        }
    }

    public void Dispose()
    {
        lock (_writeLock)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;

            try
            {
                using var conn = new SqliteConnection(_connString);
                conn.Open();
                try
                {
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                    cmd.ExecuteNonQuery();
                }
                catch { }
                SqliteConnection.ClearPool(conn);
            }
            catch { }
        }
    }
}
