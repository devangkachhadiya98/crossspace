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

    private static readonly JsonSerializerOptions IndentedJsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    private static (int StatusCode, string Json) MethodNotAllowed()
        => (405, "{\"error\":\"Method not allowed\"}");

    private static bool FanSettingsChanged(AppSettings a, AppSettings b)
        => !string.Equals(a.FanMode, b.FanMode, StringComparison.OrdinalIgnoreCase)
           || a.MsiScenarioMode != b.MsiScenarioMode
           || a.ManualCpuFanPct != b.ManualCpuFanPct
           || a.ManualGpuFanPct != b.ManualGpuFanPct
           || a.SyncFanWithPowerPlan != b.SyncFanWithPowerPlan
           || !a.CustomCpuTemps.SequenceEqual(b.CustomCpuTemps)
           || !a.CustomCpuDuties.SequenceEqual(b.CustomCpuDuties)
           || !a.CustomGpuTemps.SequenceEqual(b.CustomGpuTemps)
           || !a.CustomGpuDuties.SequenceEqual(b.CustomGpuDuties);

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
                    if (method != "POST")
                        return MethodNotAllowed();
                    var res = UpdateChecker.CheckLatestAsync(GetAppVersionString(), UpdateChecker.DefaultRepoSlug)
                        .GetAwaiter().GetResult();
                    return (200, JsonSerializer.Serialize(res, JsonOpts));
                }

            case "/api/updates/open":
                {
                    if (method != "POST")
                        return MethodNotAllowed();
                    string releaseUrl = "";
                    if (!string.IsNullOrWhiteSpace(body))
                    {
                        using var doc = JsonDocument.Parse(body);
                        if (doc.RootElement.TryGetProperty("url", out var uProp) && uProp.ValueKind == JsonValueKind.String)
                        {
                            releaseUrl = uProp.GetString() ?? "";
                        }
                    }

                    if (!UpdateChecker.IsAllowedReleaseUrl(releaseUrl, UpdateChecker.DefaultRepoSlug))
                    {
                        return (400, JsonSerializer.Serialize(new
                        {
                            ok = false,
                            error = "Disallowed release URL"
                        }, JsonOpts));
                    }

                    try
                    {
                        var safeUri = new Uri(releaseUrl.Trim(), UriKind.Absolute);
                        using var _ = Process.Start(new ProcessStartInfo { FileName = safeUri.AbsoluteUri, UseShellExecute = true });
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
                    var settingsSnap = _settings.GetSnapshot();
                    var sessions = _db.GetSessions(10);
                    long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    var fanState = _collector.FanController.BuildStateSnapshot(
                        cur.CpuTempC,
                        cur.GpuTempC,
                        cur.WindowsPowerPlan,
                        cur.MsiPowerPlan,
                        settingsSnap.SyncFanWithPowerPlan);

                    var payload = new
                    {
                        paused = _getPaused(),
                        uptimeSec = Math.Max(0, (int)((nowMs - _processStartUnixMs) / 1000L)),
                        sessionSamples = _getSessionSamplesRecorded(),
                        miniHudOpen = _isMiniHudOpen(),
                        identity = _collector.Identity,
                        settings = settingsSnap,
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
                    if (method != "POST")
                        return MethodNotAllowed();
                    int hz = 60;
                    if (!string.IsNullOrWhiteSpace(body))
                    {
                        using var doc = JsonDocument.Parse(body);
                        if (doc.RootElement.TryGetProperty("hz", out var hzP) && hzP.ValueKind == JsonValueKind.Number)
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
                    if (method != "POST")
                        return MethodNotAllowed();
                    int pct = 70;
                    if (!string.IsNullOrWhiteSpace(body))
                    {
                        using var doc = JsonDocument.Parse(body);
                        if (doc.RootElement.TryGetProperty("pct", out var pProp) && pProp.ValueKind == JsonValueKind.Number)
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
                    if (method != "POST")
                        return MethodNotAllowed();
                    string tool = "";
                    if (!string.IsNullOrWhiteSpace(body))
                    {
                        using var doc = JsonDocument.Parse(body);
                        if (doc.RootElement.TryGetProperty("tool", out var tP) && tP.ValueKind == JsonValueKind.String)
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
                    if (method != "POST")
                        return MethodNotAllowed();
                    int scenarioId = 2;
                    if (!string.IsNullOrWhiteSpace(body))
                    {
                        using var doc = JsonDocument.Parse(body);
                        if (doc.RootElement.TryGetProperty("id", out var idP) && idP.ValueKind == JsonValueKind.Number)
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

                    bool keepExplicitCustom = false;
                    var saved = _settings.Update(cfg =>
                    {
                        cfg.MsiScenarioMode = livePlans.MsiScenarioId;
                        keepExplicitCustom = scenarioId == 5 && cfg.FanMode is "manual" or "custom";
                        if (!keepExplicitCustom)
                        {
                            cfg.FanMode = (gotEc && ecBoostNow) ? "cooler_boost" : "auto";
                        }
                    });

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
                    if (method != "POST")
                        return MethodNotAllowed();
                    var cur = _collector.LatestSample ?? _collector.Collect();
                    FanControlRequest? req = null;
                    if (!string.IsNullOrWhiteSpace(body))
                    {
                        req = JsonSerializer.Deserialize<FanControlRequest>(body, CaseInsensitiveOpts);
                    }

                    bool syncScenario = req?.SyncScenario ?? false;
                    var preCfg = _settings.GetSnapshot();
                    if (req != null)
                    {
                        if (!string.IsNullOrWhiteSpace(req.Mode))
                            preCfg.FanMode = req.Mode;
                        if (req.ManualCpuPct.HasValue)
                            preCfg.ManualCpuFanPct = req.ManualCpuPct.Value;
                        if (req.ManualGpuPct.HasValue)
                            preCfg.ManualGpuFanPct = req.ManualGpuPct.Value;
                        if (req.CustomCpuDuties is { Length: 6 })
                            preCfg.CustomCpuDuties = req.CustomCpuDuties;
                        if (req.CustomGpuDuties is { Length: 6 })
                            preCfg.CustomGpuDuties = req.CustomGpuDuties;
                        if (req.CustomCpuTemps is { Length: 6 })
                            preCfg.CustomCpuTemps = req.CustomCpuTemps;
                        if (req.CustomGpuTemps is { Length: 6 })
                            preCfg.CustomGpuTemps = req.CustomGpuTemps;
                    }

                    string targetMode = (preCfg.FanMode ?? "auto").ToLowerInvariant();

                    if (syncScenario && isMsi && preCfg.SyncFanWithPowerPlan &&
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
                        var savedRibbon = _settings.Update(cfg =>
                        {
                            cfg.MsiScenarioMode = livePlans.MsiScenarioId;
                            cfg.FanMode = "auto";
                        });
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

                    var saved = _settings.Update(preCfg);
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
                    if (method != "POST")
                        return MethodNotAllowed();
                    var cur = _collector.LatestSample ?? _collector.Collect();
                    var saved = _settings.Update(cfg => cfg.FanMode = "auto");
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
                    if (method != "POST")
                        return MethodNotAllowed();
                    var cur = _collector.LatestSample ?? _collector.Collect();
                    bool enableBoost = false;
                    var saved = _settings.Update(cfg =>
                    {
                        enableBoost = cfg.FanMode != "cooler_boost" && !cur.CoolerBoostActive;
                        cfg.FanMode = enableBoost ? "cooler_boost" : "auto";
                    });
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
                    if (method != "POST")
                        return MethodNotAllowed();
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
                    var rep = _diagnostics.BuildReport(_settings.GetSnapshot().SamplingIntervalMs);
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
                    if (method != "POST")
                        return MethodNotAllowed();
                    _collector.ResetMinMax();
                    return (200, JsonSerializer.Serialize(new
                    {
                        ok = true
                    }, JsonOpts));
                }

            case "/api/ram/optimize":
                {
                    if (method != "POST")
                        return MethodNotAllowed();
                    var res = MemoryOptimizer.OptimizeNow();
                    return (200, JsonSerializer.Serialize(res, JsonOpts));
                }

            case "/api/db/vacuum":
                {
                    if (method != "POST")
                        return MethodNotAllowed();
                    _db.VacuumDatabase();
                    return (200, JsonSerializer.Serialize(new
                    {
                        ok = true,
                        dbSizeMb = _db.GetDatabaseSizeMb()
                    }, JsonOpts));
                }

            case "/api/db/clear-events":
                {
                    if (method != "POST")
                        return MethodNotAllowed();
                    _db.ClearEvents();
                    return (200, JsonSerializer.Serialize(new
                    {
                        ok = true
                    }, JsonOpts));
                }

            case "/api/benchmarks/delete":
                {
                    if (method != "POST")
                        return MethodNotAllowed();
                    long id = 0;
                    if (!string.IsNullOrWhiteSpace(body))
                    {
                        using var doc = JsonDocument.Parse(body);
                        if (doc.RootElement.TryGetProperty("id", out var idP) && idP.ValueKind == JsonValueKind.Number)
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
                    if (method != "POST")
                        return MethodNotAllowed();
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
                    if (method != "POST")
                        return MethodNotAllowed();
                    bool next = !_getPaused();
                    if (!string.IsNullOrWhiteSpace(body))
                    {
                        using var doc = JsonDocument.Parse(body);
                        if (doc.RootElement.TryGetProperty("paused", out var pProp) && pProp.ValueKind is JsonValueKind.True or JsonValueKind.False)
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
                    if (method != "POST")
                        return MethodNotAllowed();
                    var req = new StressStartRequest();
                    if (!string.IsNullOrWhiteSpace(body))
                    {
                        try
                        {
                            var parsed = JsonSerializer.Deserialize<StressStartRequest>(body, CaseInsensitiveOpts);
                            if (parsed == null)
                                return (400, "{\"error\":\"Invalid stress request payload\"}");
                            req = parsed;
                        }
                        catch (JsonException ex)
                        {
                            return (400, JsonSerializer.Serialize(new
                            {
                                error = $"Invalid stress request JSON: {ex.Message}"
                            }, JsonOpts));
                        }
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
                    if (method != "POST")
                        return MethodNotAllowed();
                    _benchmark.Cancel();
                    return (200, JsonSerializer.Serialize(new
                    {
                        ok = true
                    }, JsonOpts));
                }

            case "/api/power/activate":
                {
                    if (method != "POST")
                        return MethodNotAllowed();
                    if (!string.IsNullOrWhiteSpace(body))
                    {
                        using var doc = JsonDocument.Parse(body);
                        if (doc.RootElement.TryGetProperty("guid", out var gProp) && gProp.ValueKind == JsonValueKind.String)
                        {
                            bool ok = PowerPlanTracker.ActivateWindowsScheme(gProp.GetString() ?? "");
                            var plans = PowerPlanTracker.ReadCurrent(_collector.FanController.LastEcShiftByte, isMsi);
                            _collector.AcknowledgeLocalPowerOrFanChange(winPlan: plans.WindowsPlan);
                            var cur = _collector.Collect();
                            var settingsSnap = _settings.GetSnapshot();
                            if (settingsSnap.FanMode == "auto")
                            {
                                _collector.FanController.SyncPassiveFromExternalChange(
                                    "auto",
                                    cur.CoolerBoostActive,
                                    cur.WindowsPowerPlan,
                                    cur.MsiPowerPlan,
                                    settingsSnap.SyncFanWithPowerPlan,
                                    $"Windows Power | {cur.WindowsPowerPlan}");
                            }
                            return (200, JsonSerializer.Serialize(new
                            {
                                ok,
                                windowsSchemes = PowerPlanTracker.ListWindowsSchemes(),
                                msiScenarios = PowerPlanTracker.ListMsiScenarios(_collector.FanController.LastEcShiftByte, isMsi),
                                fanControl = _collector.FanController.BuildStateSnapshot(
                                    cur.CpuTempC, cur.GpuTempC, cur.WindowsPowerPlan, cur.MsiPowerPlan, settingsSnap.SyncFanWithPowerPlan),
                                current = cur
                            }, JsonOpts));
                        }
                    }
                    return (400, "{\"error\":\"Missing guid\"}");
                }

            case "/api/minihud/toggle":
                {
                    if (method != "POST")
                        return MethodNotAllowed();
                    _toggleMiniHudAction();
                    return (200, JsonSerializer.Serialize(new
                    {
                        ok = true,
                        miniHudOpen = _isMiniHudOpen()
                    }, JsonOpts));
                }

            case "/api/sessions/start":
                {
                    if (method != "POST")
                        return MethodNotAllowed();
                    string name = "";
                    string notes = "";
                    if (!string.IsNullOrWhiteSpace(body))
                    {
                        using var doc = JsonDocument.Parse(body);
                        if (doc.RootElement.TryGetProperty("name", out var nP) && nP.ValueKind == JsonValueKind.String)
                            name = nP.GetString() ?? "";
                        if (doc.RootElement.TryGetProperty("notes", out var ntP) && ntP.ValueKind == JsonValueKind.String)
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
                    if (method != "POST")
                        return MethodNotAllowed();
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

                    int iv = _settings.GetSnapshot().SamplingIntervalMs;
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
                    if (method == "POST")
                    {
                        if (!string.IsNullOrWhiteSpace(body))
                        {
                            var prev = _settings.GetSnapshot();
                            var incoming = JsonSerializer.Deserialize<AppSettings>(body, CaseInsensitiveOpts);
                            if (incoming != null)
                            {
                                var saved = _settings.Update(incoming);
                                if (FanSettingsChanged(prev, saved))
                                {
                                    var cur = _collector.LatestSample ?? _collector.Collect();
                                    _ = _collector.FanController.ApplyFromSettings(saved, cur.WindowsPowerPlan, cur.MsiPowerPlan, writeToEc: isMsi);
                                }
                                return (200, JsonSerializer.Serialize(saved, JsonOpts));
                            }
                        }
                        return (400, "{\"error\":\"Invalid settings payload\"}");
                    }
                    return (200, JsonSerializer.Serialize(_settings.GetSnapshot(), JsonOpts));
                }

            case "/api/export":
                {
                    if (method != "POST")
                        return MethodNotAllowed();
                    long fromTs = q.TryGetValue("from", out var fStr) && long.TryParse(fStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var f) ? f : 0;
                    long toTs = q.TryGetValue("to", out var tStr) && long.TryParse(tStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var t) ? t : 0;
                    bool openExplorer = !q.TryGetValue("open", out var oStr) || oStr != "0";

                    _paths.EnsureDirectories();
                    string csvPath = _db.ExportCsv(fromTs, toTs, _paths.ExportsDir);
                    var diag = _diagnostics.BuildReport(_settings.GetSnapshot().SamplingIntervalMs);
                    string jsonReportPath = Path.ChangeExtension(csvPath, ".diagnostics.json");
                    File.WriteAllText(jsonReportPath, JsonSerializer.Serialize(diag, IndentedJsonOpts));
                    string htmlReportPath = TelemetryDatabase.ExportHtmlReport(csvPath, _collector.Identity, diag);

                    if (openExplorer)
                    {
                        try
                        {
                            using var _ = Process.Start("explorer.exe", $"/select,\"{htmlReportPath}\"");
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
                    if (method != "POST")
                        return MethodNotAllowed();
                    _paths.EnsureDirectories();
                    try
                    {
                        using var _ = Process.Start("explorer.exe", $"\"{_paths.RootDir}\"");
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
                    if (method != "POST")
                        return MethodNotAllowed();
                    _ = _settings.Update(cfg => cfg.AdminElevationDeclined = false);
                    _restartElevatedAction();
                    return (200, JsonSerializer.Serialize(new
                    {
                        ok = true
                    }, JsonOpts));
                }

            case "/api/setup/complete":
                {
                    if (method != "POST")
                        return MethodNotAllowed();
                    string? tempUnit = null;
                    string? netUnit = null;
                    bool? startWithWin = null;
                    bool? enableAlerts = null;
                    bool grantAdmin = false;
                    if (!string.IsNullOrWhiteSpace(body))
                    {
                        using var doc = JsonDocument.Parse(body);
                        var r = doc.RootElement;
                        if (r.TryGetProperty("tempUnit", out var tu) && tu.ValueKind == JsonValueKind.String)
                            tempUnit = tu.GetString();
                        if (r.TryGetProperty("netUnit", out var nu) && nu.ValueKind == JsonValueKind.String)
                            netUnit = nu.GetString();
                        if (r.TryGetProperty("startWithWindows", out var sw) && sw.ValueKind is JsonValueKind.True or JsonValueKind.False)
                            startWithWin = sw.GetBoolean();
                        if (r.TryGetProperty("enableAlerts", out var ea) && ea.ValueKind is JsonValueKind.True or JsonValueKind.False)
                            enableAlerts = ea.GetBoolean();
                        if (r.TryGetProperty("grantAdmin", out var ga) && ga.ValueKind is JsonValueKind.True or JsonValueKind.False)
                            grantAdmin = ga.GetBoolean();
                    }

                    bool isAdminNow = AdminTaskScheduler.IsProcessElevated();
                    var saved = _settings.Update(cfg =>
                    {
                        if (tempUnit != null)
                            cfg.TempUnit = tempUnit;
                        if (netUnit != null)
                            cfg.NetUnit = netUnit;
                        if (startWithWin.HasValue)
                            cfg.StartWithWindows = startWithWin.Value;
                        if (enableAlerts.HasValue)
                            cfg.EnableAlerts = enableAlerts.Value;
                        cfg.FirstRunSetupCompleted = true;
                        cfg.AdminElevationDeclined = !grantAdmin && !isAdminNow;
                    });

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
                    if (method != "POST")
                        return MethodNotAllowed();
                    _showWindowAction();
                    return (200, JsonSerializer.Serialize(new
                    {
                        ok = true
                    }, JsonOpts));
                }

            case "/api/shutdown":
                {
                    if (method != "POST")
                        return MethodNotAllowed();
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
