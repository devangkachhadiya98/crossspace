using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text.Json;

namespace CrossSpace.App.Services;

/// <summary>
/// In-Process Hardware Telemetry, Fan Control &amp; Analytics API Router (zero TCP/UDP ports).
/// </summary>
public sealed class LocalApiServer : IDisposable
{
    private readonly CrossSpacePaths _paths;
    private readonly long _processStartUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private readonly HardwareCollector _collector;
    private readonly TelemetryDatabase _db;
    private readonly DiagnosticsEngine _diagnostics;
    private readonly BenchmarkRunner _benchmark;
    private readonly SettingsService _settings;
    private readonly Func<List<TelemetrySample>> _getLiveBuffer;
    private readonly Func<long> _getSessionSamplesRecorded;
    private readonly Func<bool> _getPaused;
    private readonly Action<bool> _setPaused;
    private readonly Func<bool> _isMiniHudOpen;
    private readonly Action _toggleMiniHudAction;
    private readonly Action _showWindowAction;
    private readonly Action _restartElevatedAction;
    private readonly Action _shutdownAction;
    private readonly Action<string, string, bool> _triggerAlertBannerAction;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    private static readonly JsonSerializerOptions CaseInsensitiveOpts = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public string RootDir => _paths.RootDir;

    public LocalApiServer(
        CrossSpacePaths paths,
        HardwareCollector collector,
        TelemetryDatabase db,
        DiagnosticsEngine diagnostics,
        BenchmarkRunner benchmark,
        SettingsService settings,
        Func<List<TelemetrySample>> getLiveBuffer,
        Func<long> getSessionSamplesRecorded,
        Func<bool> getPaused,
        Action<bool> setPaused,
        Func<bool> isMiniHudOpen,
        Action toggleMiniHudAction,
        Action showWindowAction,
        Action restartElevatedAction,
        Action shutdownAction,
        Action<string, string, bool> triggerAlertBannerAction)
    {
        _paths = paths;
        _collector = collector;
        _db = db;
        _diagnostics = diagnostics;
        _benchmark = benchmark;
        _settings = settings;
        _getLiveBuffer = getLiveBuffer;
        _getSessionSamplesRecorded = getSessionSamplesRecorded;
        _getPaused = getPaused;
        _setPaused = setPaused;
        _isMiniHudOpen = isMiniHudOpen;
        _toggleMiniHudAction = toggleMiniHudAction;
        _showWindowAction = showWindowAction;
        _restartElevatedAction = restartElevatedAction;
        _shutdownAction = shutdownAction;
        _triggerAlertBannerAction = triggerAlertBannerAction;
    }

    public static string GetAppVersionString()
    {
        var ver = Assembly.GetExecutingAssembly().GetName().Version;
        return ver != null ? $"{ver.Major}.{ver.Minor}.{ver.Build}" : "1.0.0";
    }

    public (int StatusCode, string Json) HandleInMemoryApi(string method, string rawPathAndQuery, string body)
    {
        string path = rawPathAndQuery;
        string query = "";
        int qIdx = rawPathAndQuery.IndexOf('?');
        if (qIdx >= 0)
        {
            path = rawPathAndQuery[..qIdx];
            query = rawPathAndQuery[(qIdx + 1)..];
        }

        try
        {
            return RouteApi(method.ToUpperInvariant(), path, ParseQuery(query), body);
        }
        catch (Exception ex)
        {
            return (500, JsonSerializer.Serialize(new
            {
                error = ex.Message
            }, JsonOpts));
        }
    }

    private (int StatusCode, string Json) RouteApi(string method, string path, Dictionary<string, string> q, string body)
    {
        bool isMsi = _collector.Identity.IsMsiHardware;
        switch (path.ToLowerInvariant())
        {
            case "/api/version":
                {
                    return (200, JsonSerializer.Serialize(new
                    {
                        version = GetAppVersionString(),
                        repoSlug = UpdateChecker.DefaultRepoSlug,
                        repoConfigured = UpdateChecker.IsRepoSlugConfigured(UpdateChecker.DefaultRepoSlug),
                        offlineByDefault = true,
                        dataRootDir = _paths.RootDir
                    }, JsonOpts));
                }

            case "/api/updates/check":
                {
                    var res = UpdateChecker.CheckLatestAsync(GetAppVersionString(), UpdateChecker.DefaultRepoSlug)
                        .GetAwaiter().GetResult();
                    return (200, JsonSerializer.Serialize(res, JsonOpts));
                }

            case "/api/updates/open":
                {
                    string releaseUrl = "";
                    if (!string.IsNullOrWhiteSpace(body))
                    {
                        using var doc = JsonDocument.Parse(body);
                        if (doc.RootElement.TryGetProperty("url", out var uProp))
                        {
                            releaseUrl = uProp.GetString() ?? "";
                        }
                    }

                    if (!UpdateChecker.IsAllowedReleaseUrl(releaseUrl))
                    {
                        return (400, JsonSerializer.Serialize(new
                        {
                            ok = false,
                            error = "Disallowed release URL"
                        }, JsonOpts));
                    }

                    try
                    {
                        Process.Start(new ProcessStartInfo { FileName = releaseUrl, UseShellExecute = true });
                        return (200, JsonSerializer.Serialize(new
                        {
                            ok = true
                        }, JsonOpts));
                    }
                    catch (Exception ex)
                    {
                        return (500, JsonSerializer.Serialize(new
                        {
                            ok = false,
                            error = ex.Message
                        }, JsonOpts));
                    }
                }

            case "/api/live":
                {
                    _ = _collector.RefreshLiveNetworkThroughput();
                    _collector.PollExternalPowerAndFanSync();
                    var cur = _collector.LatestSample ?? _collector.Collect();
                    var sessions = _db.GetSessions(10);
                    long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    var fanState = _collector.FanController.BuildStateSnapshot(
                        cur.CpuTempC,
                        cur.GpuTempC,
                        cur.WindowsPowerPlan,
                        cur.MsiPowerPlan,
                        _settings.Current.SyncFanWithPowerPlan);

                    var payload = new
                    {
                        paused = _getPaused(),
                        uptimeSec = Math.Max(0, (int)((nowMs - _processStartUnixMs) / 1000L)),
                        sessionSamples = _getSessionSamplesRecorded(),
                        miniHudOpen = _isMiniHudOpen(),
                        identity = _collector.Identity,
                        settings = _settings.Current,
                        fanControl = fanState,
                        current = cur,
                        liveBuffer = _getLiveBuffer(),
                        benchmark = _benchmark.Status,
                        dbSizeMb = _db.GetDatabaseSizeMb(),
                        recentEvents = _db.GetRecentEvents(15),
                        windowsSchemes = PowerPlanTracker.ListWindowsSchemes(),
                        msiScenarios = PowerPlanTracker.ListMsiScenarios(_collector.FanController.LastEcShiftByte, isMsi),
                        displayInfo = SystemQuickControls.GetDisplayRefreshInfo(),
                        drives = SystemQuickControls.GetDriveVolumes(),
                        activeSession = sessions.FirstOrDefault(s => s.Active),
                        sessions
                    };
                    return (200, JsonSerializer.Serialize(payload, JsonOpts));
                }

            case "/api/display/hz":
                {
                    int hz = 60;
                    if (!string.IsNullOrWhiteSpace(body))
                    {
                        using var doc = JsonDocument.Parse(body);
                        if (doc.RootElement.TryGetProperty("hz", out var hzP))
                            hz = hzP.GetInt32();
                    }
                    var (ok, msg, info) = SystemQuickControls.SetDisplayRefreshRate(hz);
                    return (200, JsonSerializer.Serialize(new
                    {
                        ok,
                        message = msg,
                        displayInfo = info
                    }, JsonOpts));
                }

            case "/api/display/brightness":
                {
                    int pct = 70;
                    if (!string.IsNullOrWhiteSpace(body))
                    {
                        using var doc = JsonDocument.Parse(body);
                        if (doc.RootElement.TryGetProperty("pct", out var pProp))
                            pct = pProp.GetInt32();
                    }
                    var (ok, curPct) = SystemQuickControls.SetPanelBrightness(pct);
                    return (200, JsonSerializer.Serialize(new
                    {
                        ok,
                        brightnessPct = curPct,
                        displayInfo = SystemQuickControls.GetDisplayRefreshInfo(true)
                    }, JsonOpts));
                }

            case "/api/system/tool":
                {
                    string tool = "";
                    if (!string.IsNullOrWhiteSpace(body))
                    {
                        using var doc = JsonDocument.Parse(body);
                        if (doc.RootElement.TryGetProperty("tool", out var tP))
                            tool = tP.GetString() ?? "";
                    }
                    bool ok = SystemQuickControls.LaunchSystemTool(tool);
                    return (200, JsonSerializer.Serialize(new
                    {
                        ok
                    }, JsonOpts));
                }

            case "/api/msi/scenario":
                {
                    int scenarioId = 2;
                    if (!string.IsNullOrWhiteSpace(body))
                    {
                        using var doc = JsonDocument.Parse(body);
                        if (doc.RootElement.TryGetProperty("id", out var idP))
                            scenarioId = idP.GetInt32();
                    }

                    scenarioId = Math.Clamp(scenarioId, 0, 5);
                    if (isMsi)
                    {
                        _ = PowerPlanTracker.ApplyMsiScenarioBidirectional(scenarioId, _collector.FanController);
                    }

                    bool ecBoostNow = false;
                    byte ecShiftNow = 0;
                    bool gotEc = isMsi && _collector.FanController.TryReadHardwareEcStatus(
                        out _, out _, out ecBoostNow, out _, out ecShiftNow);
                    var livePlans = PowerPlanTracker.ReadCurrent(gotEc ? ecShiftNow : (byte)0, isMsi);

                    var cfg = _settings.Current;
                    cfg.MsiScenarioMode = livePlans.MsiScenarioId;
                    bool keepExplicitCustom = cfg.FanMode is "manual" or "custom";
                    if (!keepExplicitCustom)
                    {
                        cfg.FanMode = (gotEc && ecBoostNow) ? "cooler_boost" : "auto";
                    }
                    var saved = _settings.Update(cfg);

                    _collector.AcknowledgeLocalPowerOrFanChange(
                        livePlans.MsiScenarioId,
                        gotEc ? ecBoostNow : (saved.FanMode == "cooler_boost"),
                        livePlans.WindowsPlan);

                    if (keepExplicitCustom)
                    {
                        _ = _collector.FanController.ApplyFromSettings(saved, livePlans.WindowsPlan, livePlans.MsiScenario, writeToEc: isMsi);
                    }
                    else
                    {
                        _collector.FanController.SyncPassiveFromExternalChange(
                            saved.FanMode,
                            gotEc && ecBoostNow,
                            livePlans.WindowsPlan,
                            livePlans.MsiScenario,
                            saved.SyncFanWithPowerPlan,
                            $"CrossSpace <-> MSI Center | {livePlans.MsiScenario}");
                    }

                    var fresh = _collector.Collect();

                    return (200, JsonSerializer.Serialize(new
                    {
                        ok = true,
                        msiScenarios = PowerPlanTracker.ListMsiScenarios(_collector.FanController.LastEcShiftByte, isMsi),
                        windowsSchemes = PowerPlanTracker.ListWindowsSchemes(),
                        fanControl = _collector.FanController.BuildStateSnapshot(
                            fresh.CpuTempC, fresh.GpuTempC, fresh.WindowsPowerPlan, fresh.MsiPowerPlan, saved.SyncFanWithPowerPlan),
                        settings = saved,
                        current = fresh
                    }, JsonOpts));
                }

            case "/api/fans/apply":
                {
                    var cur = _collector.LatestSample ?? _collector.Collect();
                    var cfg = _settings.Current;
                    bool syncScenario = false;
                    if (!string.IsNullOrWhiteSpace(body))
                    {
                        var req = JsonSerializer.Deserialize<FanControlRequest>(body, CaseInsensitiveOpts);
                        if (req != null)
                        {
                            syncScenario = req.SyncScenario;
                            if (!string.IsNullOrWhiteSpace(req.Mode))
                                cfg.FanMode = req.Mode;
                            if (req.ManualCpuPct.HasValue)
                                cfg.ManualCpuFanPct = req.ManualCpuPct.Value;
                            if (req.ManualGpuPct.HasValue)
                                cfg.ManualGpuFanPct = req.ManualGpuPct.Value;
                            if (req.CustomCpuDuties is { Length: 6 })
                                cfg.CustomCpuDuties = req.CustomCpuDuties;
                            if (req.CustomGpuDuties is { Length: 6 })
                                cfg.CustomGpuDuties = req.CustomGpuDuties;
                            if (req.CustomCpuTemps is { Length: 6 })
                                cfg.CustomCpuTemps = req.CustomCpuTemps;
                            if (req.CustomGpuTemps is { Length: 6 })
                                cfg.CustomGpuTemps = req.CustomGpuTemps;
                        }
                    }

                    string targetMode = (cfg.FanMode ?? "auto").ToLowerInvariant();

                    if (syncScenario && isMsi && cfg.SyncFanWithPowerPlan &&
                        targetMode is "silent" or "auto" or "balanced" or "performance")
                    {
                        int mappedScenario = targetMode switch
                        {
                            "performance" => 1,
                            "silent" => 3,
                            _ => 2
                        };
                        _ = PowerPlanTracker.ApplyMsiScenarioBidirectional(mappedScenario, _collector.FanController);
                        _ = _collector.FanController.TryReadHardwareEcStatus(out _, out _, out _, out _, out byte ecShift);
                        var livePlans = PowerPlanTracker.ReadCurrent(ecShift, isMsiHardware: true);
                        cfg.MsiScenarioMode = livePlans.MsiScenarioId;
                        cfg.FanMode = "auto";
                        var savedRibbon = _settings.Update(cfg);
                        _collector.AcknowledgeLocalPowerOrFanChange(livePlans.MsiScenarioId, false, livePlans.WindowsPlan);
                        _collector.FanController.SyncPassiveFromExternalChange(
                            "auto",
                            false,
                            livePlans.WindowsPlan,
                            livePlans.MsiScenario,
                            savedRibbon.SyncFanWithPowerPlan,
                            $"CrossSpace <-> MSI Center | {livePlans.MsiScenario}");
                        var freshRibbon = _collector.Collect();
                        return (200, JsonSerializer.Serialize(new
                        {
                            ok = true,
                            msiScenarios = PowerPlanTracker.ListMsiScenarios(_collector.FanController.LastEcShiftByte, isMsi),
                            windowsSchemes = PowerPlanTracker.ListWindowsSchemes(),
                            fanControl = _collector.FanController.BuildStateSnapshot(
                                freshRibbon.CpuTempC, freshRibbon.GpuTempC, freshRibbon.WindowsPowerPlan, freshRibbon.MsiPowerPlan, savedRibbon.SyncFanWithPowerPlan),
                            settings = savedRibbon,
                            current = freshRibbon
                        }, JsonOpts));
                    }

                    var saved = _settings.Update(cfg);
                    _collector.AcknowledgeLocalPowerOrFanChange(coolerBoost: targetMode == "cooler_boost");
                    _ = _collector.FanController.ApplyFromSettings(saved, cur.WindowsPowerPlan, cur.MsiPowerPlan, writeToEc: isMsi);
                    var fresh = _collector.Collect();
                    return (200, JsonSerializer.Serialize(new
                    {
                        ok = true,
                        msiScenarios = PowerPlanTracker.ListMsiScenarios(_collector.FanController.LastEcShiftByte, isMsi),
                        windowsSchemes = PowerPlanTracker.ListWindowsSchemes(),
                        fanControl = _collector.FanController.BuildStateSnapshot(
                            fresh.CpuTempC, fresh.GpuTempC, fresh.WindowsPowerPlan, fresh.MsiPowerPlan, saved.SyncFanWithPowerPlan),
                        settings = saved,
                        current = fresh
                    }, JsonOpts));
                }

            case "/api/fans/auto":
                {
                    var cur = _collector.LatestSample ?? _collector.Collect();
                    var cfg = _settings.Current;
                    cfg.FanMode = "auto";
                    var saved = _settings.Update(cfg);
                    _collector.AcknowledgeLocalPowerOrFanChange(coolerBoost: false);
                    _ = _collector.FanController.ApplyFromSettings(saved, cur.WindowsPowerPlan, cur.MsiPowerPlan, writeToEc: isMsi);
                    var fresh = _collector.Collect();
                    return (200, JsonSerializer.Serialize(new
                    {
                        ok = true,
                        msiScenarios = PowerPlanTracker.ListMsiScenarios(_collector.FanController.LastEcShiftByte, isMsi),
                        windowsSchemes = PowerPlanTracker.ListWindowsSchemes(),
                        fanControl = _collector.FanController.BuildStateSnapshot(
                            fresh.CpuTempC, fresh.GpuTempC, fresh.WindowsPowerPlan, fresh.MsiPowerPlan, saved.SyncFanWithPowerPlan),
                        settings = saved,
                        current = fresh
                    }, JsonOpts));
                }

            case "/api/fans/coolerboost":
                {
                    var cur = _collector.LatestSample ?? _collector.Collect();
                    var cfg = _settings.Current;
                    bool enableBoost = cfg.FanMode != "cooler_boost" && !cur.CoolerBoostActive;
                    cfg.FanMode = enableBoost ? "cooler_boost" : "auto";
                    var saved = _settings.Update(cfg);
                    _collector.AcknowledgeLocalPowerOrFanChange(coolerBoost: enableBoost);
                    _ = _collector.FanController.ApplyFromSettings(saved, cur.WindowsPowerPlan, cur.MsiPowerPlan, writeToEc: isMsi);
                    var fresh = _collector.Collect();
                    return (200, JsonSerializer.Serialize(new
                    {
                        ok = true,
                        msiScenarios = PowerPlanTracker.ListMsiScenarios(_collector.FanController.LastEcShiftByte, isMsi),
                        windowsSchemes = PowerPlanTracker.ListWindowsSchemes(),
                        fanControl = _collector.FanController.BuildStateSnapshot(
                            fresh.CpuTempC, fresh.GpuTempC, fresh.WindowsPowerPlan, fresh.MsiPowerPlan, saved.SyncFanWithPowerPlan),
                        settings = saved,
                        current = fresh
                    }, JsonOpts));
                }

            case "/api/alerts/test":
                {
                    var cur = _collector.LatestSample ?? _collector.Collect();
                    _triggerAlertBannerAction(
                        "High Temperature Thermal Alert (Preview)",
                        $"Priority overlay bypasses Windows Do Not Disturb. Click Auto to restore {cur.WindowsPowerPlan} balanced cooling.",
                        true);
                    return (200, JsonSerializer.Serialize(new
                    {
                        ok = true
                    }, JsonOpts));
                }

            case "/api/history":
                {
                    long fromTs = q.TryGetValue("from", out var fStr) && long.TryParse(fStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var f) ? f : 0;
                    long toTs = q.TryGetValue("to", out var tStr) && long.TryParse(tStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var t) ? t : 0;
                    int maxPts = q.TryGetValue("maxpoints", out var mpStr) && int.TryParse(mpStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var mp) ? Math.Clamp(mp, 50, 2500) : 900;
                    var (res, pts, evs) = _db.QueryHistory(fromTs, toTs, maxPts);
                    var payload = new
                    {
                        resolution = res,
                        fromTs,
                        toTs,
                        points = pts,
                        events = evs
                    };
                    return (200, JsonSerializer.Serialize(payload, JsonOpts));
                }

            case "/api/diagnostics":
                {
                    var rep = _diagnostics.BuildReport(_settings.Current.SamplingIntervalMs);
                    return (200, JsonSerializer.Serialize(rep, JsonOpts));
                }

            case "/api/sensors":
                {
                    var sensors = _collector.GetDetailedSensorTable();
                    return (200, JsonSerializer.Serialize(new
                    {
                        sensors,
                        identity = _collector.Identity
                    }, JsonOpts));
                }

            case "/api/sensors/reset":
                {
                    _collector.ResetMinMax();
                    return (200, JsonSerializer.Serialize(new
                    {
                        ok = true
                    }, JsonOpts));
                }

            case "/api/ram/optimize":
                {
                    var res = MemoryOptimizer.OptimizeNow();
                    return (200, JsonSerializer.Serialize(res, JsonOpts));
                }

            case "/api/db/vacuum":
                {
                    _db.VacuumDatabase();
                    return (200, JsonSerializer.Serialize(new
                    {
                        ok = true,
                        dbSizeMb = _db.GetDatabaseSizeMb()
                    }, JsonOpts));
                }

            case "/api/db/clear-events":
                {
                    _db.ClearEvents();
                    return (200, JsonSerializer.Serialize(new
                    {
                        ok = true
                    }, JsonOpts));
                }

            case "/api/benchmarks/delete":
                {
                    long id = 0;
                    if (!string.IsNullOrWhiteSpace(body))
                    {
                        using var doc = JsonDocument.Parse(body);
                        if (doc.RootElement.TryGetProperty("id", out var idP))
                            id = idP.GetInt64();
                    }
                    if (id > 0)
                        _db.DeleteBenchmark(id);
                    _benchmark.RefreshLastResult();
                    return (200, JsonSerializer.Serialize(new
                    {
                        ok = true,
                        benchmarks = _db.GetBenchmarks(20)
                    }, JsonOpts));
                }

            case "/api/benchmarks/clear":
                {
                    _db.ClearBenchmarks();
                    _benchmark.RefreshLastResult();
                    return (200, JsonSerializer.Serialize(new
                    {
                        ok = true,
                        benchmarks = Array.Empty<BenchmarkRunRecord>()
                    }, JsonOpts));
                }

            case "/api/pause":
                {
                    bool next = !_getPaused();
                    if (!string.IsNullOrWhiteSpace(body))
                    {
                        using var doc = JsonDocument.Parse(body);
                        if (doc.RootElement.TryGetProperty("paused", out var pProp))
                            next = pProp.GetBoolean();
                    }
                    _setPaused(next);
                    return (200, JsonSerializer.Serialize(new
                    {
                        ok = true,
                        paused = next
                    }, JsonOpts));
                }

            case "/api/stress/start":
            case "/api/benchmark/start":
                {
                    var req = new StressStartRequest();
                    if (!string.IsNullOrWhiteSpace(body))
                    {
                        try
                        {
                            var parsed = JsonSerializer.Deserialize<StressStartRequest>(body, CaseInsensitiveOpts);
                            if (parsed != null)
                                req = parsed;
                        }
                        catch { }
                    }
                    bool started = _benchmark.StartStress(req);
                    return (200, JsonSerializer.Serialize(new
                    {
                        started,
                        status = _benchmark.Status
                    }, JsonOpts));
                }

            case "/api/stress/cancel":
            case "/api/benchmark/cancel":
                {
                    _benchmark.Cancel();
                    return (200, JsonSerializer.Serialize(new
                    {
                        ok = true
                    }, JsonOpts));
                }

            case "/api/power/activate":
                {
                    if (!string.IsNullOrWhiteSpace(body))
                    {
                        using var doc = JsonDocument.Parse(body);
                        if (doc.RootElement.TryGetProperty("guid", out var gProp))
                        {
                            bool ok = PowerPlanTracker.ActivateWindowsScheme(gProp.GetString() ?? "");
                            var plans = PowerPlanTracker.ReadCurrent(_collector.FanController.LastEcShiftByte, isMsi);
                            _collector.AcknowledgeLocalPowerOrFanChange(winPlan: plans.WindowsPlan);
                            var cur = _collector.Collect();
                            if (_settings.Current.FanMode == "auto")
                            {
                                _collector.FanController.SyncPassiveFromExternalChange(
                                    "auto",
                                    cur.CoolerBoostActive,
                                    cur.WindowsPowerPlan,
                                    cur.MsiPowerPlan,
                                    _settings.Current.SyncFanWithPowerPlan,
                                    $"Windows Power | {cur.WindowsPowerPlan}");
                            }
                            return (200, JsonSerializer.Serialize(new
                            {
                                ok,
                                windowsSchemes = PowerPlanTracker.ListWindowsSchemes(),
                                msiScenarios = PowerPlanTracker.ListMsiScenarios(_collector.FanController.LastEcShiftByte, isMsi),
                                fanControl = _collector.FanController.BuildStateSnapshot(
                                    cur.CpuTempC, cur.GpuTempC, cur.WindowsPowerPlan, cur.MsiPowerPlan, _settings.Current.SyncFanWithPowerPlan),
                                current = cur
                            }, JsonOpts));
                        }
                    }
                    return (400, "{\"error\":\"Missing guid\"}");
                }

            case "/api/minihud/toggle":
                {
                    _toggleMiniHudAction();
                    return (200, JsonSerializer.Serialize(new
                    {
                        ok = true,
                        miniHudOpen = _isMiniHudOpen()
                    }, JsonOpts));
                }

            case "/api/sessions/start":
                {
                    string name = "";
                    string notes = "";
                    if (!string.IsNullOrWhiteSpace(body))
                    {
                        using var doc = JsonDocument.Parse(body);
                        if (doc.RootElement.TryGetProperty("name", out var nP))
                            name = nP.GetString() ?? "";
                        if (doc.RootElement.TryGetProperty("notes", out var ntP))
                            notes = ntP.GetString() ?? "";
                    }
                    var cur = _collector.LatestSample ?? _collector.Collect();
                    var sess = _db.StartSession(name, cur.WindowsPowerPlan, cur.MsiPowerPlan, notes);
                    return (200, JsonSerializer.Serialize(new
                    {
                        ok = true,
                        session = sess,
                        sessions = _db.GetSessions(20)
                    }, JsonOpts));
                }

            case "/api/sessions/stop":
                {
                    _db.StopActiveSession();
                    return (200, JsonSerializer.Serialize(new
                    {
                        ok = true,
                        sessions = _db.GetSessions(20)
                    }, JsonOpts));
                }

            case "/api/compare":
                {
                    long fA = q.TryGetValue("froma", out var faS) && long.TryParse(faS, NumberStyles.Integer, CultureInfo.InvariantCulture, out var fa) ? fa : 0;
                    long tA = q.TryGetValue("toa", out var taS) && long.TryParse(taS, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ta) ? ta : 0;
                    string lA = q.GetValueOrDefault("labela", "Window A");

                    long fB = q.TryGetValue("fromb", out var fbS) && long.TryParse(fbS, NumberStyles.Integer, CultureInfo.InvariantCulture, out var fb) ? fb : 0;
                    long tB = q.TryGetValue("tob", out var tbS) && long.TryParse(tbS, NumberStyles.Integer, CultureInfo.InvariantCulture, out var tb) ? tb : 0;
                    string lB = q.GetValueOrDefault("labelb", "Window B");

                    int iv = _settings.Current.SamplingIntervalMs;
                    var winA = _db.ComputeWindowSummary(fA, tA, lA, iv);
                    var winB = _db.ComputeWindowSummary(fB, tB, lB, iv);
                    return (200, JsonSerializer.Serialize(new
                    {
                        winA,
                        winB
                    }, JsonOpts));
                }

            case "/api/settings":
                {
                    if (method == "POST" && !string.IsNullOrWhiteSpace(body))
                    {
                        var incoming = JsonSerializer.Deserialize<AppSettings>(body, CaseInsensitiveOpts);
                        if (incoming != null)
                        {
                            var saved = _settings.Update(incoming);
                            var cur = _collector.LatestSample ?? _collector.Collect();
                            _ = _collector.FanController.ApplyFromSettings(saved, cur.WindowsPowerPlan, cur.MsiPowerPlan, writeToEc: isMsi);
                            return (200, JsonSerializer.Serialize(saved, JsonOpts));
                        }
                    }
                    return (200, JsonSerializer.Serialize(_settings.Current, JsonOpts));
                }

            case "/api/export":
                {
                    long fromTs = q.TryGetValue("from", out var fStr) && long.TryParse(fStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var f) ? f : 0;
                    long toTs = q.TryGetValue("to", out var tStr) && long.TryParse(tStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var t) ? t : 0;
                    bool openExplorer = !q.TryGetValue("open", out var oStr) || oStr != "0";

                    _paths.EnsureDirectories();
                    string csvPath = _db.ExportCsv(fromTs, toTs, _paths.ExportsDir);
                    var diag = _diagnostics.BuildReport(_settings.Current.SamplingIntervalMs);
                    string jsonReportPath = Path.ChangeExtension(csvPath, ".diagnostics.json");
                    File.WriteAllText(jsonReportPath, JsonSerializer.Serialize(diag, new JsonSerializerOptions
                    {
                        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                        WriteIndented = true
                    }));
                    string htmlReportPath = TelemetryDatabase.ExportHtmlReport(csvPath, _collector.Identity, diag);

                    if (openExplorer)
                    {
                        try
                        {
                            Process.Start("explorer.exe", $"/select,\"{htmlReportPath}\"");
                        }
                        catch { }
                    }

                    return (200, JsonSerializer.Serialize(new
                    {
                        ok = true,
                        csvPath,
                        jsonReportPath,
                        htmlReportPath
                    }, JsonOpts));
                }

            case "/api/open-folder":
                {
                    _paths.EnsureDirectories();
                    try
                    {
                        Process.Start("explorer.exe", $"\"{_paths.RootDir}\"");
                    }
                    catch { }
                    return (200, JsonSerializer.Serialize(new
                    {
                        ok = true,
                        folder = _paths.RootDir
                    }, JsonOpts));
                }

            case "/api/elevate":
                {
                    var cfg = _settings.Current;
                    if (cfg.AdminElevationDeclined)
                    {
                        cfg.AdminElevationDeclined = false;
                        _ = _settings.Update(cfg);
                    }
                    _restartElevatedAction();
                    return (200, JsonSerializer.Serialize(new
                    {
                        ok = true
                    }, JsonOpts));
                }

            case "/api/setup/complete":
                {
                    var cfg = _settings.Current;
                    bool grantAdmin = false;
                    if (!string.IsNullOrWhiteSpace(body))
                    {
                        using var doc = JsonDocument.Parse(body);
                        var r = doc.RootElement;
                        if (r.TryGetProperty("tempUnit", out var tu) && tu.ValueKind == JsonValueKind.String)
                            cfg.TempUnit = tu.GetString() ?? cfg.TempUnit;
                        if (r.TryGetProperty("netUnit", out var nu) && nu.ValueKind == JsonValueKind.String)
                            cfg.NetUnit = nu.GetString() ?? cfg.NetUnit;
                        if (r.TryGetProperty("startWithWindows", out var sw) && sw.ValueKind is JsonValueKind.True or JsonValueKind.False)
                            cfg.StartWithWindows = sw.GetBoolean();
                        if (r.TryGetProperty("enableAlerts", out var ea) && ea.ValueKind is JsonValueKind.True or JsonValueKind.False)
                            cfg.EnableAlerts = ea.GetBoolean();
                        if (r.TryGetProperty("grantAdmin", out var ga) && ga.ValueKind is JsonValueKind.True or JsonValueKind.False)
                            grantAdmin = ga.GetBoolean();
                    }

                    bool isAdminNow = AdminTaskScheduler.IsProcessElevated();
                    cfg.FirstRunSetupCompleted = true;
                    cfg.AdminElevationDeclined = !grantAdmin && !isAdminNow;
                    var saved = _settings.Update(cfg);

                    bool willElevate = grantAdmin && !isAdminNow;
                    if (willElevate)
                    {
                        _restartElevatedAction();
                    }

                    return (200, JsonSerializer.Serialize(new
                    {
                        ok = true,
                        settings = saved,
                        elevating = willElevate
                    }, JsonOpts));
                }

            case "/api/window/show":
                {
                    _showWindowAction();
                    return (200, JsonSerializer.Serialize(new
                    {
                        ok = true
                    }, JsonOpts));
                }

            case "/api/shutdown":
                {
                    _ = Task.Run(async () =>
                    {
                        await Task.Delay(100).ConfigureAwait(false);
                        _shutdownAction();
                    });
                    return (200, JsonSerializer.Serialize(new
                    {
                        ok = true
                    }, JsonOpts));
                }

            default:
                return (404, "{\"error\":\"Endpoint not found\"}");
        }
    }

    private static Dictionary<string, string> ParseQuery(string q)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(q))
            return dict;
        foreach (var part in q.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = part.IndexOf('=');
            if (eq > 0)
                dict[Uri.UnescapeDataString(part[..eq])] = Uri.UnescapeDataString(part[(eq + 1)..]);
            else
                dict[Uri.UnescapeDataString(part)] = "";
        }
        return dict;
    }

    public void Dispose()
    {
    }
}
