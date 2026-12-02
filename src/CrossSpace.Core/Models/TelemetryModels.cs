namespace CrossSpace.Core.Models;

/// <summary>
/// Persisted application preferences for telemetry collection, cooling presets,
/// overlay customization, thermal alerts, and optional startup update checks.
/// </summary>
public sealed class AppSettings
{
    public int SamplingIntervalMs { get; set; } = 2000;

    /// <summary>0 = Indefinite (Keep Forever). Positive integer = prune raw data older than N days.</summary>
    public int RetentionDays
    {
        get; set;
    }

    public string Theme { get; set; } = "obsidian"; // obsidian, crimson, oled, cyberpunk, aurora, titanium, sakura, daylight
    public string TempUnit { get; set; } = "C";     // C or F
    public string NetUnit { get; set; } = "mbps";   // mbps (Kbps & Mbps) or auto (KB/s & MB/s)
    public string TrayBadgeMode { get; set; } = "cpu"; // cpu, gpu, logo
    public bool DynamicTrayTempIcon { get; set; } = true;

    // Fan & Cooling Studio Configuration
    public string FanMode { get; set; } = "auto"; // auto, silent, balanced, performance, cooler_boost, manual, custom
    public int MsiScenarioMode
    {
        get; set;
    } // 0 = read from system, 1..5 MSI User Scenarios
    public int ManualCpuFanPct { get; set; } = 55;
    public int ManualGpuFanPct { get; set; } = 55;
    public int[] CustomCpuTemps { get; set; } = { 40, 55, 64, 73, 80, 88 };
    public int[] CustomCpuDuties { get; set; } = { 35, 44, 54, 65, 78, 92 };
    public int[] CustomGpuTemps { get; set; } = { 40, 55, 61, 68, 75, 83 };
    public int[] CustomGpuDuties { get; set; } = { 0, 42, 52, 64, 78, 92 };
    public bool SyncFanWithPowerPlan { get; set; } = true;

    // DND-Piercing Thermal & Low-Fan Guard
    public bool EnableAlerts { get; set; } = true;
    public bool EnableDndOverlayAlert { get; set; } = true;
    public bool LowFanWarningEnabled { get; set; } = true;
    public double LowFanAlertCpuC { get; set; } = 82.0;
    public double LowFanAlertGpuC { get; set; } = 76.0;
    public double CpuAlertTempC { get; set; } = 92.0;
    public double GpuAlertTempC { get; set; } = 85.0;
    public bool AutoRestoreFanOnCriticalTemp { get; set; } = true;

    public bool MinimizeToTrayOnClose { get; set; } = true;
    public bool StartWithWindows
    {
        get; set;
    }
    public bool CheckForUpdatesOnStartup
    {
        get; set;
    }
    public bool FirstRunSetupCompleted
    {
        get; set;
    }
    public bool AdminElevationDeclined
    {
        get; set;
    }
    public double MiniHudOpacity { get; set; } = 0.90;
    public bool AutoCoolDownPlanOnCriticalTemp
    {
        get; set;
    }
    public double AutoCoolDownTriggerC { get; set; } = 97.0;
    public bool AutoBalancedOnBattery
    {
        get; set;
    }

    // Floating Overlay (Mini-HUD) Full Customization
    public string HudLayout { get; set; } = "gauges";        // blade, compact, gauges, expanded
    public string HudStyle { get; set; } = "cyber_glass";    // cyber_glass, neon_pulse, oled_stealth, esports_minimal, crimson_tactical, match_app
    public double HudScale { get; set; } = 1.00;             // 0.70 .. 1.60
    public int HudCornerRadius { get; set; } = 14;           // 0 .. 28
    public string HudPosition { get; set; } = "top_right";   // top_left, top_center, top_right, bottom_left, bottom_right, custom
    public double HudCustomX { get; set; } = -1;
    public double HudCustomY { get; set; } = -1;
    public bool HudClickThrough
    {
        get; set;
    }
    public bool HudAutoShowOnLoad
    {
        get; set;
    }

    public bool HudShowHeader { get; set; } = true;
    public bool HudShowCpuTemp { get; set; } = true;
    public bool HudShowCpuLoad { get; set; } = true;
    public bool HudShowCpuClock { get; set; } = true;
    public bool HudShowCpuPower { get; set; } = true;
    public bool HudShowGpuTemp { get; set; } = true;
    public bool HudShowGpuLoad { get; set; } = true;
    public bool HudShowIgpuLoad { get; set; } = true;
    public bool HudShowGpuClock
    {
        get; set;
    }
    public bool HudShowGpuPower { get; set; } = true;
    public bool HudShowGpuVram
    {
        get; set;
    }
    public bool HudShowFans { get; set; } = true;
    public bool HudShowNoiseDba { get; set; } = true;
    public bool HudShowRam { get; set; } = true;
    public bool HudShowDiskIo
    {
        get; set;
    }
    public bool HudShowNetwork { get; set; } = true;
    public bool HudShowBatteryPower
    {
        get; set;
    }
    public bool HudShowProfileBadge { get; set; } = true;
    public bool HudShowProgressBars { get; set; } = true;
    public bool HudShowSparkline { get; set; } = true;
    public bool HudShowQuickControls { get; set; } = true;

    // Priority Thermal Alert Popup Customization
    public string AlertPosition { get; set; } = "bottom_right"; // bottom_right, top_right, top_center, bottom_left
    public double AlertScale { get; set; } = 1.00;              // 0.75 .. 1.40
    public int AlertAutoDismissSec
    {
        get; set;
    }                // 0 = manual, or 10..300s
    public bool AlertSoundEnabled { get; set; } = true;
}

public sealed class FanControlRequest
{
    public string Mode { get; set; } = "auto";
    public bool SyncScenario
    {
        get; set;
    }
    public int? ManualCpuPct
    {
        get; set;
    }
    public int? ManualGpuPct
    {
        get; set;
    }
    public int[]? CustomCpuDuties
    {
        get; set;
    }
    public int[]? CustomGpuDuties
    {
        get; set;
    }
    public int[]? CustomCpuTemps
    {
        get; set;
    }
    public int[]? CustomGpuTemps
    {
        get; set;
    }
}

public sealed class FanControlState
{
    public string Mode { get; set; } = "auto";
    public string ModeLabel { get; set; } = "Auto (Plan Default)";
    public bool CoolerBoostActive
    {
        get; set;
    }
    public bool HardwareEcConnected
    {
        get; set;
    }
    public bool IsElevatedAdmin
    {
        get; set;
    }
    public bool IsRestrictedLowFan
    {
        get; set;
    }
    public int ManualCpuPct { get; set; } = 55;
    public int ManualGpuPct { get; set; } = 55;
    public int TargetCpuDutyPct
    {
        get; set;
    }
    public int TargetGpuDutyPct
    {
        get; set;
    }
    public int[] CpuCurveTemps { get; set; } = { 40, 55, 64, 73, 80, 88 };
    public int[] CpuCurveDuties { get; set; } = { 38, 43, 48, 54, 60, 70 };
    public int[] GpuCurveTemps { get; set; } = { 40, 55, 61, 68, 75, 83 };
    public int[] GpuCurveDuties { get; set; } = { 0, 43, 48, 54, 60, 70 };
    public string ActivePlanNormalLabel { get; set; } = "Balanced Auto";
    public string LastStatusMessage { get; set; } = "";
}

public sealed class HardwareIdentity
{
    public string MachineName { get; set; } = Environment.MachineName;
    public string Manufacturer { get; set; } = "";
    public string VendorFamily { get; set; } = "Generic"; // MSI, Lenovo, ASUS, Dell, HP, Generic
    public string LaptopModel { get; set; } = "Windows PC";
    public string BoardModel { get; set; } = "";
    public string BiosVersion { get; set; } = "";
    public string EcVersion { get; set; } = "";

    // Processor Manufacturer Specs
    public string CpuName { get; set; } = "Processor";
    public int PhysicalCores { get; set; } = Math.Max(1, Environment.ProcessorCount / 2);
    public int LogicalCores { get; set; } = Environment.ProcessorCount;
    public double CpuTjMaxC { get; set; } = 100.0;
    public double CpuBaseMhz { get; set; } = 2300.0;
    public double CpuMaxBoostMhz { get; set; } = 4600.0;
    public double CpuTdpWatts { get; set; } = 45.0;
    public double CpuPl2Watts { get; set; } = 75.0;
    public double CpuL2CacheMb { get; set; } = 10.0;
    public double CpuL3CacheMb { get; set; } = 24.0;

    // Discrete GPU Manufacturer Specs
    public string GpuName { get; set; } = "Graphics Adapter";
    public string GpuDriverVersion { get; set; } = "";
    public double GpuMaxClockMhz { get; set; } = 2100.0;
    public double GpuMaxMemClockMhz { get; set; } = 6001.0;
    public double GpuMaxPowerW { get; set; } = 60.0;
    public double GpuVramTotalMb { get; set; } = 4096.0;
    public double GpuThermalLimitC { get; set; } = 87.0;
    public double GpuSlowdownTempC { get; set; } = 97.0;
    public double GpuShutdownTempC { get; set; } = 100.0;

    // Integrated GPU Manufacturer Specs
    public string IntegratedGpuName { get; set; } = "";
    public string IntegratedGpuDriverVersion { get; set; } = "";
    public double IntegratedGpuMaxSharedGb { get; set; } = 8.0;
    public bool HasHybridDualGpu
    {
        get; set;
    }

    // GPU Capability Summary
    public int GpuCount
    {
        get; set;
    }
    public bool HasDiscreteGpu
    {
        get; set;
    }
    public bool HasIntegratedGpu
    {
        get; set;
    }
    public bool HasGpuTempSensor
    {
        get; set;
    }

    // Cooling, Memory, Storage, Display & Battery Manufacturer Specs
    public string CoolingSystemName { get; set; } = "System Cooling";
    public string CoolingCapabilitySummary { get; set; } = "";
    public int FanCount { get; set; } = 2;
    public int DetectedFanCount
    {
        get; set;
    }
    public bool HasHardwareFanRpm
    {
        get; set;
    }
    public bool CanControlFans
    {
        get; set;
    }
    public string Fan1Label { get; set; } = "Fan 1";
    public string Fan2Label { get; set; } = "Fan 2";
    public int FanMaxRatedRpm { get; set; } = 5600;
    public string RamSpecSummary { get; set; } = "";
    public string DisplaySpecSummary { get; set; } = "";
    public string SsdName { get; set; } = "NVMe Storage";
    public string WifiAdapterName { get; set; } = "";
    public double TotalRamGb { get; set; } = 16.0;
    public double BatteryDesignWh
    {
        get; set;
    }
    public double BatteryFullChargeWh
    {
        get; set;
    }
    public double BatteryHealthPct
    {
        get; set;
    }
    public bool IsMsiHardware
    {
        get; set;
    }
    public bool HasBattery { get; set; } = true;
    public bool IsElevatedAdmin
    {
        get; set;
    }
}

public sealed class MsiScenarioOption
{
    public int Id
    {
        get; set;
    }
    public string Name { get; set; } = "";
    public bool Active
    {
        get; set;
    }
}

public sealed class ProcessUsageItem
{
    public string Name { get; set; } = "";
    public double CpuPct
    {
        get; set;
    }
    public double GpuPct
    {
        get; set;
    }
    public double MemoryMb
    {
        get; set;
    }
}

public sealed class TelemetrySample
{
    public long Ts
    {
        get; set;
    }
    public double CpuTempC
    {
        get; set;
    }
    public string CpuTempSource { get; set; } = "ThermalZone";
    public double CpuLoadPct
    {
        get; set;
    }
    public double CpuClockMhz
    {
        get; set;
    }
    public double CpuPowerW
    {
        get; set;
    }
    public bool CpuPowerEstimated
    {
        get; set;
    }
    public bool CpuThrottling
    {
        get; set;
    }

    public double GpuTempC
    {
        get; set;
    }
    public double GpuLoadPct
    {
        get; set;
    }
    public double DiscreteGpuLoadPct
    {
        get; set;
    }
    public double IntegratedGpuLoadPct
    {
        get; set;
    }
    public double IntegratedGpu3DPct
    {
        get; set;
    }
    public double IntegratedGpuVideoPct
    {
        get; set;
    }
    public double IntegratedGpuMemMb
    {
        get; set;
    }
    public double GpuMemCtrlPct
    {
        get; set;
    }
    public double GpuClockMhz
    {
        get; set;
    }
    public double GpuMemClockMhz
    {
        get; set;
    }
    public double GpuPowerW
    {
        get; set;
    }
    public double GpuPowerLimitW
    {
        get; set;
    }
    public double GpuVramUsedMb
    {
        get; set;
    }
    public double GpuVramTotalMb
    {
        get; set;
    }
    public int GpuFanPct
    {
        get; set;
    }
    public string GpuPState { get; set; } = "P8";
    public bool GpuThrottling
    {
        get; set;
    }
    public string GpuThrottleReason { get; set; } = "None";

    public double ChassisTempC
    {
        get; set;
    }
    public double SsdTempC
    {
        get; set;
    }
    public double DiskActivePct
    {
        get; set;
    }
    public double DiskReadMbps
    {
        get; set;
    }
    public double DiskWriteMbps
    {
        get; set;
    }

    public double RamUsedGb
    {
        get; set;
    }
    public double RamTotalGb
    {
        get; set;
    }
    public double RamLoadPct
    {
        get; set;
    }

    public double BatteryPct
    {
        get; set;
    }
    public bool AcOnline { get; set; } = true;
    public double BatteryRateW
    {
        get; set;
    }

    public double NetRecvKbps
    {
        get; set;
    }
    public double NetSentKbps
    {
        get; set;
    }
    public string NetAdapterName { get; set; } = "Network";

    // Fans + Acoustic Noise + Active Fan Control Mode
    public int CpuFanRpm
    {
        get; set;
    }
    public int GpuFanRpm
    {
        get; set;
    }
    public int CpuFanDutyPct
    {
        get; set;
    }
    public int GpuFanDutyPct
    {
        get; set;
    }
    public string FanMode { get; set; } = "auto";
    public bool CoolerBoostActive
    {
        get; set;
    }
    public string FanSource { get; set; } = "System";
    public double FanNoiseDba
    {
        get; set;
    }
    public string FanNoiseLabel { get; set; } = "Quiet";

    public string WindowsPowerPlan { get; set; } = "Balanced";
    public string WindowsPowerMode { get; set; } = "Balanced";
    public string MsiPowerPlan { get; set; } = "Balanced";
    public int MsiScenarioId
    {
        get; set;
    }
    public string TopProcess { get; set; } = "Idle";

    public double[] CoreLoads { get; set; } = Array.Empty<double>();
    public List<ProcessUsageItem> TopProcesses { get; set; } = new();
}

public sealed class RamOptimizeResult
{
    public bool Ok
    {
        get; set;
    }
    public double BeforeUsedGb
    {
        get; set;
    }
    public double AfterUsedGb
    {
        get; set;
    }
    public double FreedMb
    {
        get; set;
    }
    public int TrimmedProcesses
    {
        get; set;
    }
    public bool StandbyPurged
    {
        get; set;
    }
    public string Message { get; set; } = "";
}

public sealed class SensorDetailItem
{
    public string Category { get; set; } = "";
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public double Current
    {
        get; set;
    }
    public double Min
    {
        get; set;
    }
    public double Avg
    {
        get; set;
    }
    public double Max
    {
        get; set;
    }
    public string Unit { get; set; } = "";
    public int Decimals { get; set; } = 1;
    public string Status { get; set; } = "optimal";
    public string Source { get; set; } = "";
    public string DisplayText { get; set; } = "";
}

public sealed class ThermalEventItem
{
    public long Id
    {
        get; set;
    }
    public long Ts
    {
        get; set;
    }
    public string EventType { get; set; } = "";
    public string Severity { get; set; } = "info";
    public string Title { get; set; } = "";
    public string Detail { get; set; } = "";
    public string WinPlan { get; set; } = "";
    public string MsiPlan { get; set; } = "";
    public string TopProcess { get; set; } = "";
}

public sealed class StressStartRequest
{
    public string Mode { get; set; } = "combined_soak";

    /// <summary>0 = Continuous Endurance Burn-In Loop until stopped; otherwise 10..3600s.</summary>
    public int DurationSec { get; set; } = 60;

    public int IntensityPct { get; set; } = 100;
    public bool AutoCoolerBoost
    {
        get; set;
    }
}

public sealed class BenchmarkRunRecord
{
    public long Id
    {
        get; set;
    }
    public long StartTs
    {
        get; set;
    }
    public long Ts
    {
        get; set;
    }
    public string Mode { get; set; } = "combined_soak";
    public int DurationSec
    {
        get; set;
    }
    public string WinPlan { get; set; } = "";
    public string MsiPlan { get; set; } = "";
    public string FanProfileUsed { get; set; } = "Auto";
    public int PeakFanRpm
    {
        get; set;
    }
    public double StartCpuTempC
    {
        get; set;
    }
    public double PeakCpuTempC
    {
        get; set;
    }
    public double AvgLoadCpuTempC
    {
        get; set;
    }
    public double AvgLoadCpuClockMhz
    {
        get; set;
    }
    public double AvgLoadCpuPowerW
    {
        get; set;
    }
    public double PeakCpuPowerW
    {
        get; set;
    }
    public double Cooldown15sCpuTempC
    {
        get; set;
    }
    public double CooldownDropC
    {
        get; set;
    }
    public double StartGpuTempC
    {
        get; set;
    }
    public double PeakGpuTempC
    {
        get; set;
    }
    public double AvgGpuPowerW
    {
        get; set;
    }
    public double PeakGpuPowerW
    {
        get; set;
    }
    public double PeakCombinedW
    {
        get; set;
    }
    public double AvgGpuClockMhz
    {
        get; set;
    }
    public double Cooldown15sGpuTempC
    {
        get; set;
    }
    public double ThrottlePct
    {
        get; set;
    }
    public double ComputeGflops
    {
        get; set;
    }
    public string Verdict { get; set; } = "PASS";
    public int Score
    {
        get; set;
    }
    public string Notes { get; set; } = "";
}

public sealed class BenchmarkLiveStatus
{
    public bool Running
    {
        get; set;
    }
    public bool EndlessLoop
    {
        get; set;
    }
    public long RunStartTs
    {
        get; set;
    }
    public string Mode { get; set; } = "Idle";
    public string Phase { get; set; } = "Idle";
    public int ElapsedSec
    {
        get; set;
    }
    public int TotalSec
    {
        get; set;
    }
    public double ProgressPct
    {
        get; set;
    }
    public string GpuAdapterActive { get; set; } = "";
    public double LivePeakCpuC
    {
        get; set;
    }
    public double LivePeakGpuC
    {
        get; set;
    }
    public double LivePeakCpuW
    {
        get; set;
    }
    public double LivePeakGpuW
    {
        get; set;
    }
    public double LivePeakCombinedW
    {
        get; set;
    }
    public int LivePeakFanRpm
    {
        get; set;
    }
    public double LiveThrottlePct
    {
        get; set;
    }
    public double LiveGflops
    {
        get; set;
    }
    public string Verdict { get; set; } = "READY";
    public string StatusMessage { get; set; } = "Ready";
    public BenchmarkRunRecord? LastResult
    {
        get; set;
    }
}

public sealed class RecordingSession
{
    public long Id
    {
        get; set;
    }
    public string Name { get; set; } = "";
    public long StartTs
    {
        get; set;
    }
    public long EndTs
    {
        get; set;
    }
    public string WinPlan { get; set; } = "";
    public string MsiPlan { get; set; } = "";
    public string Notes { get; set; } = "";
    public bool Active => EndTs == 0;
}

public sealed class WindowMetricsSummary
{
    public string Label { get; set; } = "";
    public long FromTs
    {
        get; set;
    }
    public long ToTs
    {
        get; set;
    }
    public long SampleCount
    {
        get; set;
    }
    public double DurationMinutes
    {
        get; set;
    }
    public double AvgCpuC
    {
        get; set;
    }
    public double P95CpuC
    {
        get; set;
    }
    public double MaxCpuC
    {
        get; set;
    }
    public double AvgGpuC
    {
        get; set;
    }
    public double P95GpuC
    {
        get; set;
    }
    public double MaxGpuC
    {
        get; set;
    }
    public double AvgClockGhz
    {
        get; set;
    }
    public double AvgCpuPowerW
    {
        get; set;
    }
    public double AvgGpuPowerW
    {
        get; set;
    }
    public double AvgCpuCPerWatt
    {
        get; set;
    }
    public int AvgFanRpm
    {
        get; set;
    }
    public double Over85Pct
    {
        get; set;
    }
    public string DominantPlans { get; set; } = "";
}

public sealed class PlanComparisonRow
{
    public string WinPlan { get; set; } = "";
    public string MsiPlan { get; set; } = "";
    public long SampleCount
    {
        get; set;
    }
    public double DurationMinutes
    {
        get; set;
    }
    public double AvgIdleCpuC
    {
        get; set;
    }
    public double AvgLoadCpuC
    {
        get; set;
    }
    public double MaxCpuC
    {
        get; set;
    }
    public double AvgGpuC
    {
        get; set;
    }
    public double MaxGpuC
    {
        get; set;
    }
    public double AvgClockMhz
    {
        get; set;
    }
    public double ThrottlePct
    {
        get; set;
    }
}

public sealed class DriftComparison
{
    public bool HasEnoughSpan
    {
        get; set;
    }
    public string SpanSummary { get; set; } = "";
    public string EarlyWindowLabel { get; set; } = "";
    public string RecentWindowLabel { get; set; } = "";
    public double EarlyOverallCpuC
    {
        get; set;
    }
    public double RecentOverallCpuC
    {
        get; set;
    }
    public double CpuDeltaC
    {
        get; set;
    }
    public double EarlyOverallGpuC
    {
        get; set;
    }
    public double RecentOverallGpuC
    {
        get; set;
    }
    public double GpuDeltaC
    {
        get; set;
    }
    public double EarlyCPerWatt
    {
        get; set;
    }
    public double RecentCPerWatt
    {
        get; set;
    }
    public string Verdict { get; set; } = "";
    public string VerdictTone { get; set; } = "good";
}

public sealed class WindowsPowerSchemeOption
{
    public string Guid { get; set; } = "";
    public string Name { get; set; } = "";
    public bool Active
    {
        get; set;
    }
}

public sealed class DiagnosticsReport
{
    public int ThermalHealthScore { get; set; } = 92;
    public string HealthGrade { get; set; } = "Healthy";
    public string HealthTone { get; set; } = "good";
    public List<string> Findings { get; set; } = new();
    public long TotalSamples
    {
        get; set;
    }
    public long FirstSampleTs
    {
        get; set;
    }
    public long LastSampleTs
    {
        get; set;
    }
    public double TotalTrackedHours
    {
        get; set;
    }
    public double DatabaseSizeMb
    {
        get; set;
    }

    public double CpuTimeOver85Pct
    {
        get; set;
    }
    public double CpuTimeOver92Pct
    {
        get; set;
    }
    public double GpuTimeOver80Pct
    {
        get; set;
    }
    public double CpuThrottleTimePct
    {
        get; set;
    }
    public double GpuThrottleTimePct
    {
        get; set;
    }

    public double AvgCpuCPerWatt
    {
        get; set;
    }
    public double AvgGpuCPerWatt
    {
        get; set;
    }
    public double SustainedLoadClockGhz
    {
        get; set;
    }
    public double IdleCpuBaselineC
    {
        get; set;
    }
    public double LoadCpuBaselineC
    {
        get; set;
    }
    public double IdleGpuBaselineC
    {
        get; set;
    }

    public DriftComparison Drift { get; set; } = new();
    public List<PlanComparisonRow> PlanMatrix { get; set; } = new();
    public List<ThermalEventItem> RecentSpikesAndEvents { get; set; } = new();
    public List<BenchmarkRunRecord> Benchmarks { get; set; } = new();
    public List<RecordingSession> Sessions { get; set; } = new();
}

/// <summary>
/// Result returned by an explicit opt-in GitHub Releases version check.
/// </summary>
public sealed class UpdateCheckResult
{
    public bool Checked
    {
        get; set;
    }
    public bool IsConfigured
    {
        get; set;
    }
    public bool UpdateAvailable
    {
        get; set;
    }
    public string CurrentVersion { get; set; } = "1.0.0";
    public string LatestVersion { get; set; } = "";
    public string ReleaseUrl { get; set; } = "";
    public string Message { get; set; } = "";
}
