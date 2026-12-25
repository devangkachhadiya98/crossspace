using System.Globalization;
using System.Management;
using System.Security.Principal;
using Microsoft.Win32;

namespace CrossSpace.App.Services;

/// <summary>
/// Hardware Embedded Controller (EC) Fan &amp; Thermal Controller for MSI WMI-EC v2 notebooks.
/// Only probes MSI ACPI WMI when MSI hardware is detected, leaving non-MSI PCs untouched.
/// </summary>
public sealed class MsiEcFanController : IDisposable
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private readonly object _ecLock = new();
    private ManagementObject? _msiAcpi;
    private ManagementClass? _package32Class;
    private bool _ecAvailable;
    private readonly bool _isAdmin;
    private bool _msiProbeEnabled;

    private readonly int[] _factoryCpuTemps = { 40, 55, 64, 73, 76, 82 };
    private readonly int[] _factoryCpuDuties = { 38, 43, 48, 54, 60, 70 };
    private readonly int[] _factoryGpuTemps = { 40, 55, 61, 67, 73, 79 };
    private readonly int[] _factoryGpuDuties = { 0, 43, 48, 54, 60, 70 };

    private static readonly int[] SilentCpuDuties = { 24, 30, 36, 42, 50, 60 };
    private static readonly int[] SilentGpuDuties = { 0, 28, 34, 40, 48, 58 };

    private static readonly int[] BalancedCpuDuties = { 36, 43, 50, 58, 68, 80 };
    private static readonly int[] BalancedGpuDuties = { 0, 40, 48, 56, 66, 78 };

    private static readonly int[] PerformanceCpuDuties = { 45, 55, 66, 76, 88, 98 };
    private static readonly int[] PerformanceGpuDuties = { 35, 50, 62, 74, 88, 98 };

    private string _activeMode = "auto";
    private bool _coolerBoostActive;
    private byte _lastEcShiftByte;
    private bool _lastEcAdvFanActive;
    private int _manualCpuPct = 55;
    private int _manualGpuPct = 55;
    private int[] _activeCpuTemps = { 40, 55, 64, 73, 76, 82 };
    private int[] _activeCpuDuties = { 38, 43, 48, 54, 60, 70 };
    private int[] _activeGpuTemps = { 40, 55, 61, 67, 73, 79 };
    private int[] _activeGpuDuties = { 0, 43, 48, 54, 60, 70 };
    private string _lastStatusMessage = "Automatic Cooling Curve Active";

    public bool IsElevatedAdmin => _isAdmin;
    public bool IsHardwareEcConnected => _ecAvailable;
    public byte LastEcShiftByte => _lastEcShiftByte;
    public bool LastEcCoolerBoost => _coolerBoostActive;
    public bool LastEcAdvancedFan => _lastEcAdvFanActive;

    public MsiEcFanController()
    {
        try
        {
            using var wi = WindowsIdentity.GetCurrent();
            _isAdmin = new WindowsPrincipal(wi).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch { }

        _activeCpuTemps = (int[])_factoryCpuTemps.Clone();
        _activeCpuDuties = (int[])_factoryCpuDuties.Clone();
        _activeGpuTemps = (int[])_factoryGpuTemps.Clone();
        _activeGpuDuties = (int[])_factoryGpuDuties.Clone();
    }

    public void EnableMsiHardwareSupport()
    {
        if (_msiProbeEnabled)
            return;
        _msiProbeEnabled = true;
        LoadFactoryCurvesFromRegistry();
        _activeCpuTemps = (int[])_factoryCpuTemps.Clone();
        _activeCpuDuties = (int[])_factoryCpuDuties.Clone();
        _activeGpuTemps = (int[])_factoryGpuTemps.Clone();
        _activeGpuDuties = (int[])_factoryGpuDuties.Clone();
        TryConnectMsiAcpi();
    }

    private void LoadFactoryCurvesFromRegistry()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(
                @"SOFTWARE\WOW6432Node\MSI\MSI Center\Component\Base Module\Scenario", false);
            if (key == null)
                return;

            var tRaw = (key.GetValue("Default_Temp") as string)?.Split(';');
            var fRaw = (key.GetValue("Default_Fan") as string)?.Split(';');
            if (tRaw is { Length: >= 12 } && fRaw is { Length: >= 12 })
            {
                for (int i = 0; i < 6; i++)
                {
                    if (int.TryParse(tRaw[i], NumberStyles.Any, Inv, out int ct))
                        _factoryCpuTemps[i] = ct == 0 ? 40 : ct;
                    if (int.TryParse(fRaw[i], NumberStyles.Any, Inv, out int cf))
                        _factoryCpuDuties[i] = Math.Clamp(cf, 0, 100);
                    if (int.TryParse(tRaw[i + 6], NumberStyles.Any, Inv, out int gt))
                        _factoryGpuTemps[i] = gt == 0 ? 40 : gt;
                    if (int.TryParse(fRaw[i + 6], NumberStyles.Any, Inv, out int gf))
                        _factoryGpuDuties[i] = Math.Clamp(gf, 0, 100);
                }
            }
        }
        catch { }
    }

    private void TryConnectMsiAcpi()
    {
        if (!_isAdmin || !_msiProbeEnabled)
            return;
        lock (_ecLock)
        {
            try
            {
                _msiAcpi?.Dispose();
                _msiAcpi = null;
                _package32Class?.Dispose();
                _package32Class = null;

                try
                {
                    using var searcher = new ManagementObjectSearcher(@"root\WMI", "SELECT * FROM MSI_ACPI");
                    using var col = searcher.Get();
                    foreach (ManagementObject obj in col)
                    {
                        if (_msiAcpi == null)
                        {
                            _msiAcpi = obj;
                        }
                        else
                        {
                            obj.Dispose();
                        }
                    }
                }
                catch { }

                if (_msiAcpi == null)
                {
                    _msiAcpi = new ManagementObject(@"root\WMI", @"MSI_ACPI.InstanceName='ACPI\PNP0C14\0_0'", null);
                }

                _package32Class = new ManagementClass(@"root\WMI", "Package_32", null);
                var test = WmiGet("Get_Fan", 0);
                _ecAvailable = test != null && test.Length >= 4;
                if (_ecAvailable)
                {
                    var ap0 = WmiGet("Get_AP", 0);
                    if (ap0 is { Length: >= 3 })
                        _lastEcShiftByte = ap0[2];
                }
                else
                {
                    _msiAcpi?.Dispose();
                    _msiAcpi = null;
                    _package32Class?.Dispose();
                    _package32Class = null;
                }
            }
            catch
            {
                _msiAcpi?.Dispose();
                _msiAcpi = null;
                _package32Class?.Dispose();
                _package32Class = null;
                _ecAvailable = false;
            }
        }
    }

    public bool TryReadHardwareTachometer(out int cpuRpm, out int gpuRpm, out bool ecCoolerBoost)
        => TryReadHardwareEcStatus(out cpuRpm, out gpuRpm, out ecCoolerBoost, out _, out _);

    public bool TryReadHardwareEcStatus(
        out int cpuRpm,
        out int gpuRpm,
        out bool ecCoolerBoost,
        out bool ecAdvFan,
        out byte ecShiftByte)
    {
        cpuRpm = 0;
        gpuRpm = 0;
        ecCoolerBoost = _coolerBoostActive;
        ecAdvFan = _lastEcAdvFanActive;
        ecShiftByte = _lastEcShiftByte;

        if (!_ecAvailable || _msiAcpi == null)
            return false;

        lock (_ecLock)
        {
            try
            {
                var fanBytes = WmiGet("Get_Fan", 0);
                if (fanBytes == null || fanBytes.Length < 4)
                    return false;

                int rawCpu = (fanBytes[0] << 8) | fanBytes[1];
                int rawGpu = (fanBytes[2] << 8) | fanBytes[3];

                if (rawCpu > 55 && rawCpu < 16000)
                    cpuRpm = Math.Clamp((int)Math.Round(480_000.0 / rawCpu), 0, 7200);
                if (rawGpu > 55 && rawGpu < 16000)
                    gpuRpm = Math.Clamp((int)Math.Round(480_000.0 / rawGpu), 0, 7200);

                var thermBytes = WmiGet("Get_Thermal", 3) ?? WmiGet("Get_Thermal", 0);
                if (thermBytes is { Length: >= 1 })
                {
                    ecCoolerBoost = (thermBytes[0] & 0x80) != 0;
                }

                var ap0 = WmiGet("Get_AP", 0);
                if (ap0 is { Length: >= 3 })
                {
                    ecShiftByte = ap0[2];
                    _lastEcShiftByte = ecShiftByte;
                }

                var ap1 = WmiGet("Get_AP", 1);
                if (ap1 is { Length: >= 1 })
                {
                    ecAdvFan = (ap1[0] & 0x80) != 0;
                    _lastEcAdvFanActive = ecAdvFan;
                }

                return true;
            }
            catch
            {
                return false;
            }
        }
    }

    public void SyncPassiveFromExternalChange(string mode, bool coolerBoost, string winPlan, string msiPlan, bool syncWithPlan, string sourceNote)
    {
        _activeMode = mode;
        _coolerBoostActive = coolerBoost;
        _activeCpuTemps = (int[])_factoryCpuTemps.Clone();
        _activeGpuTemps = (int[])_factoryGpuTemps.Clone();

        if (coolerBoost || mode == "cooler_boost")
        {
            _activeMode = "cooler_boost";
            _coolerBoostActive = true;
            _activeCpuDuties = new[] { 100, 100, 100, 100, 100, 100 };
            _activeGpuDuties = new[] { 100, 100, 100, 100, 100, 100 };
            _lastStatusMessage = $"Synced with {sourceNote} - Cooler Boost Active (100%)";
            return;
        }

        ResolvePlanAutoCurve(winPlan, msiPlan, syncWithPlan, out _activeCpuDuties, out _activeGpuDuties, out string planLbl);

        if (_ecAvailable && _msiAcpi != null)
        {
            lock (_ecLock)
            {
                try
                {
                    var f1 = WmiGet("Get_Fan", 1);
                    var f2 = WmiGet("Get_Fan", 2);
                    if (f1 is { Length: >= 7 } && f2 is { Length: >= 7 })
                    {
                        bool anyNonZero = false;
                        for (int i = 0; i < 6; i++)
                        {
                            if (f1[i + 1] > 0)
                                anyNonZero = true;
                        }
                        if (anyNonZero)
                        {
                            for (int i = 0; i < 6; i++)
                            {
                                _activeCpuDuties[i] = Math.Clamp((int)f1[i + 1], 0, 100);
                                _activeGpuDuties[i] = Math.Clamp((int)f2[i + 1], 0, 100);
                            }
                        }
                    }
                }
                catch { }
            }
        }

        _lastStatusMessage = $"Synced with {sourceNote} ({planLbl})";
    }

    public FanControlState ApplyFromSettings(AppSettings s, string winPlan, string msiPlan, bool writeToEc = true)
    {
        string mode = (s.FanMode ?? "auto").ToLowerInvariant();
        _manualCpuPct = Math.Clamp(s.ManualCpuFanPct, 0, 100);
        _manualGpuPct = Math.Clamp(s.ManualGpuFanPct, 0, 100);

        switch (mode)
        {
            case "cooler_boost":
                _activeMode = "cooler_boost";
                _coolerBoostActive = true;
                _activeCpuTemps = (int[])_factoryCpuTemps.Clone();
                _activeGpuTemps = (int[])_factoryGpuTemps.Clone();
                _activeCpuDuties = new[] { 100, 100, 100, 100, 100, 100 };
                _activeGpuDuties = new[] { 100, 100, 100, 100, 100, 100 };
                if (writeToEc && _msiProbeEnabled)
                {
                    WriteHardwareCoolerBoost(true);
                    PowerPlanTracker.NotifyMsiCenterCoolerBoost(true);
                }
                _lastStatusMessage = _ecAvailable
                    ? "Cooler Boost engaged on EC (100% Max Airflow)"
                    : "Cooler Boost profile selected (Run as Administrator on supported MSI EC for direct boost)";
                break;

            case "silent":
                _activeMode = "silent";
                _coolerBoostActive = false;
                _activeCpuTemps = (int[])_factoryCpuTemps.Clone();
                _activeGpuTemps = (int[])_factoryGpuTemps.Clone();
                _activeCpuDuties = (int[])SilentCpuDuties.Clone();
                _activeGpuDuties = (int[])SilentGpuDuties.Clone();
                if (writeToEc && _msiProbeEnabled)
                {
                    PowerPlanTracker.NotifyMsiCenterCoolerBoost(false);
                    WriteHardwareCurve(_activeCpuDuties, _activeGpuDuties);
                }
                _lastStatusMessage = "Silent acoustic curve active";
                break;

            case "balanced":
                _activeMode = "balanced";
                _coolerBoostActive = false;
                _activeCpuTemps = (int[])_factoryCpuTemps.Clone();
                _activeGpuTemps = (int[])_factoryGpuTemps.Clone();
                _activeCpuDuties = (int[])BalancedCpuDuties.Clone();
                _activeGpuDuties = (int[])BalancedGpuDuties.Clone();
                if (writeToEc && _msiProbeEnabled)
                {
                    PowerPlanTracker.NotifyMsiCenterCoolerBoost(false);
                    WriteHardwareCurve(_activeCpuDuties, _activeGpuDuties);
                }
                _lastStatusMessage = "Balanced cooling curve active";
                break;

            case "performance":
                _activeMode = "performance";
                _coolerBoostActive = false;
                _activeCpuTemps = (int[])_factoryCpuTemps.Clone();
                _activeGpuTemps = (int[])_factoryGpuTemps.Clone();
                _activeCpuDuties = (int[])PerformanceCpuDuties.Clone();
                _activeGpuDuties = (int[])PerformanceGpuDuties.Clone();
                if (writeToEc && _msiProbeEnabled)
                {
                    PowerPlanTracker.NotifyMsiCenterCoolerBoost(false);
                    WriteHardwareCurve(_activeCpuDuties, _activeGpuDuties);
                }
                _lastStatusMessage = "High-airflow performance curve active";
                break;

            case "manual":
                _activeMode = "manual";
                _coolerBoostActive = false;
                _activeCpuTemps = (int[])_factoryCpuTemps.Clone();
                _activeGpuTemps = (int[])_factoryGpuTemps.Clone();
                _activeCpuDuties = Enumerable.Repeat(_manualCpuPct, 6).ToArray();
                _activeGpuDuties = Enumerable.Repeat(_manualGpuPct, 6).ToArray();
                if (writeToEc && _msiProbeEnabled)
                {
                    PowerPlanTracker.NotifyMsiCenterCoolerBoost(false);
                    WriteHardwareCurve(_activeCpuDuties, _activeGpuDuties);
                }
                _lastStatusMessage = string.Create(Inv, $"Manual fixed fan speed set ({_manualCpuPct}% CPU / {_manualGpuPct}% GPU)");
                break;

            case "custom":
                _activeMode = "custom";
                _coolerBoostActive = false;
                _activeCpuTemps = (int[])s.CustomCpuTemps.Clone();
                _activeCpuDuties = (int[])s.CustomCpuDuties.Clone();
                _activeGpuTemps = (int[])s.CustomGpuTemps.Clone();
                _activeGpuDuties = (int[])s.CustomGpuDuties.Clone();
                if (writeToEc && _msiProbeEnabled)
                {
                    PowerPlanTracker.NotifyMsiCenterCoolerBoost(false);
                    WriteHardwareCurve(_activeCpuDuties, _activeGpuDuties);
                }
                _lastStatusMessage = "Custom 6-point CPU & GPU fan curve applied";
                break;

            default:
                _activeMode = "auto";
                _coolerBoostActive = false;
                ResolvePlanAutoCurve(winPlan, msiPlan, s.SyncFanWithPowerPlan, out _activeCpuDuties, out _activeGpuDuties, out string planLbl);
                _activeCpuTemps = (int[])_factoryCpuTemps.Clone();
                _activeGpuTemps = (int[])_factoryGpuTemps.Clone();
                if (writeToEc && _msiProbeEnabled)
                {
                    PowerPlanTracker.NotifyMsiCenterCoolerBoost(false);
                    WriteHardwareAutoMode();
                }
                _lastStatusMessage = $"Automatic cooling control active ({planLbl})";
                break;
        }

        return BuildStateSnapshot(55, 45, winPlan, msiPlan, s.SyncFanWithPowerPlan);
    }

    public (double CpuDuty, double GpuDuty) EvaluateTargetDuty(double cpuTempC, double gpuTempC, string winPlan, string msiPlan, bool syncPlan)
    {
        if (_activeMode == "cooler_boost" || _coolerBoostActive)
            return (100.0, 100.0);
        if (_activeMode == "manual")
            return (_manualCpuPct, _manualGpuPct);

        int[] cpuD = _activeCpuDuties;
        int[] gpuD = _activeGpuDuties;
        if (_activeMode == "auto")
        {
            ResolvePlanAutoCurve(winPlan, msiPlan, syncPlan, out cpuD, out gpuD, out _);
        }

        int cd = FanCurveMath.InterpolateDutyPercent(cpuTempC, _activeCpuTemps, cpuD);
        int gd = FanCurveMath.InterpolateDutyPercent(gpuTempC, _activeGpuTemps, gpuD);
        return (Math.Clamp(cd, 0, 100), Math.Clamp(gd, 0, 100));
    }

    public FanControlState BuildStateSnapshot(double cpuTempC, double gpuTempC, string winPlan, string msiPlan, bool syncPlan = true)
    {
        ResolvePlanAutoCurve(winPlan, msiPlan, syncPlan, out _, out _, out string normalPlanLbl);
        var (tCpu, tGpu) = EvaluateTargetDuty(cpuTempC, gpuTempC, winPlan, msiPlan, syncPlan);

        bool hasDistinctProfile = !string.IsNullOrWhiteSpace(msiPlan) && !string.Equals(msiPlan, winPlan, StringComparison.OrdinalIgnoreCase);
        string modeLbl = _activeMode switch
        {
            "cooler_boost" => hasDistinctProfile ? $"Cooler Boost | {msiPlan}" : "Cooler Boost (100%)",
            "silent" => "Silent Curve",
            "balanced" => "Balanced Curve",
            "performance" => "Performance Curve",
            "manual" => string.Create(Inv, $"Manual ({_manualCpuPct}% / {_manualGpuPct}%)"),
            "custom" => "Custom 6-Pt Curve",
            _ => hasDistinctProfile ? $"{msiPlan} (Auto)" : $"Auto ({normalPlanLbl})"
        };

        bool restrictedLow = _ecAvailable && (
            _activeMode == "silent" ||
            (_activeMode == "manual" && (_manualCpuPct < 52 || _manualGpuPct < 48)) ||
            (_activeMode == "custom" && (_activeCpuDuties[4] < 55 || _activeCpuDuties[5] < 62)));

        return new FanControlState
        {
            Mode = _activeMode,
            ModeLabel = modeLbl,
            CoolerBoostActive = _coolerBoostActive,
            HardwareEcConnected = _ecAvailable,
            IsElevatedAdmin = _isAdmin,
            IsRestrictedLowFan = restrictedLow,
            ManualCpuPct = _manualCpuPct,
            ManualGpuPct = _manualGpuPct,
            TargetCpuDutyPct = (int)Math.Round(tCpu),
            TargetGpuDutyPct = (int)Math.Round(tGpu),
            CpuCurveTemps = (int[])_activeCpuTemps.Clone(),
            CpuCurveDuties = (int[])_activeCpuDuties.Clone(),
            GpuCurveTemps = (int[])_activeGpuTemps.Clone(),
            GpuCurveDuties = (int[])_activeGpuDuties.Clone(),
            ActivePlanNormalLabel = normalPlanLbl,
            LastStatusMessage = _lastStatusMessage
        };
    }

    private void ResolvePlanAutoCurve(string winPlan, string msiPlan, bool syncWithPlan, out int[] cpuDuties, out int[] gpuDuties, out string label)
    {
        bool hasMsi = _msiProbeEnabled && !string.IsNullOrWhiteSpace(msiPlan);
        string primaryLabel = hasMsi ? msiPlan : winPlan;

        if (syncWithPlan && hasMsi)
        {
            if (msiPlan.Contains("Silent", StringComparison.OrdinalIgnoreCase) ||
                msiPlan.Contains("Battery", StringComparison.OrdinalIgnoreCase))
            {
                cpuDuties = (int[])SilentCpuDuties.Clone();
                gpuDuties = (int[])SilentGpuDuties.Clone();
                label = $"{msiPlan} | Quiet";
                return;
            }
            if (msiPlan.Contains("Extreme", StringComparison.OrdinalIgnoreCase) ||
                msiPlan.Contains("Turbo", StringComparison.OrdinalIgnoreCase))
            {
                cpuDuties = (int[])PerformanceCpuDuties.Clone();
                gpuDuties = (int[])PerformanceGpuDuties.Clone();
                label = $"{msiPlan} | High Airflow";
                return;
            }
            if (msiPlan.Contains("Balanced", StringComparison.OrdinalIgnoreCase) ||
                msiPlan.Contains("AI", StringComparison.OrdinalIgnoreCase))
            {
                cpuDuties = (int[])_factoryCpuDuties.Clone();
                gpuDuties = (int[])_factoryGpuDuties.Clone();
                label = msiPlan;
                return;
            }
        }

        string combined = $"{winPlan} {msiPlan}";
        if (syncWithPlan && (combined.Contains("Saver", StringComparison.OrdinalIgnoreCase) ||
                             combined.Contains("Silent", StringComparison.OrdinalIgnoreCase) ||
                             combined.Contains("Battery", StringComparison.OrdinalIgnoreCase)))
        {
            cpuDuties = (int[])SilentCpuDuties.Clone();
            gpuDuties = (int[])SilentGpuDuties.Clone();
            label = $"{primaryLabel} | Quiet";
        }
        else if (syncWithPlan && (combined.Contains("High", StringComparison.OrdinalIgnoreCase) ||
                                  combined.Contains("Ultimate", StringComparison.OrdinalIgnoreCase) ||
                                  combined.Contains("Extreme", StringComparison.OrdinalIgnoreCase) ||
                                  combined.Contains("Turbo", StringComparison.OrdinalIgnoreCase)))
        {
            cpuDuties = (int[])PerformanceCpuDuties.Clone();
            gpuDuties = (int[])PerformanceGpuDuties.Clone();
            label = $"{primaryLabel} | Performance";
        }
        else
        {
            cpuDuties = (int[])_factoryCpuDuties.Clone();
            gpuDuties = (int[])_factoryGpuDuties.Clone();
            label = primaryLabel;
        }
    }

    private void WriteHardwareCoolerBoost(bool enable)
    {
        if (!_ecAvailable || _msiAcpi == null)
            return;
        lock (_ecLock)
        {
            try
            {
                var therm = WmiGet("Get_Thermal", 3) ?? WmiGet("Get_Thermal", 0);
                byte b = therm is { Length: > 0 } ? therm[0] : (byte)0x0D;
                b = enable ? (byte)(b | 0x80) : (byte)(b & 0x7F);
                WmiSet("Set_Data", 0x98, new[] { b });
            }
            catch { }
        }
    }

    private void WriteHardwareAutoMode()
    {
        if (!_ecAvailable || _msiAcpi == null)
            return;
        lock (_ecLock)
        {
            try
            {
                var therm = WmiGet("Get_Thermal", 3) ?? WmiGet("Get_Thermal", 0);
                if (therm is { Length: > 0 })
                {
                    WmiSet("Set_Data", 0x98, new[] { (byte)(therm[0] & 0x7F) });
                }

                var ap = WmiGet("Get_AP", 1);
                byte apByte = ap is { Length: > 0 } ? ap[0] : (byte)0x01;
                apByte = (byte)(apByte & 0x7F);
                WmiSet("Set_Data", 0xD4, new[] { apByte });
            }
            catch { }
        }
    }

    private void WriteHardwareCurve(int[] cpu6, int[] gpu6)
    {
        if (!_ecAvailable || _msiAcpi == null)
            return;
        lock (_ecLock)
        {
            try
            {
                var therm = WmiGet("Get_Thermal", 3) ?? WmiGet("Get_Thermal", 0);
                if (therm is { Length: > 0 })
                {
                    WmiSet("Set_Data", 0x98, new[] { (byte)(therm[0] & 0x7F) });
                }

                var curCpu = WmiGet("Get_Fan", 1) ?? new byte[8];
                if (curCpu.Length < 8)
                    Array.Resize(ref curCpu, 8);
                for (int i = 0; i < 6; i++)
                    curCpu[i + 1] = (byte)Math.Clamp(cpu6[i], 0, 100);
                WmiSet("Set_Fan", 1, curCpu);

                var curGpu = WmiGet("Get_Fan", 2) ?? new byte[8];
                if (curGpu.Length < 8)
                    Array.Resize(ref curGpu, 8);
                for (int i = 0; i < 6; i++)
                    curGpu[i + 1] = (byte)Math.Clamp(gpu6[i], 0, 100);
                WmiSet("Set_Fan", 2, curGpu);

                var ap = WmiGet("Get_AP", 1);
                byte apByte = ap is { Length: > 0 } ? ap[0] : (byte)0x01;
                apByte = (byte)(apByte | 0x80);
                WmiSet("Set_Data", 0xD4, new[] { apByte });
            }
            catch { }
        }
    }

    private byte[]? WmiGet(string methodName, byte paramByte)
    {
        if (_msiAcpi == null || _package32Class == null)
            return null;
        using var inParams = _msiAcpi.GetMethodParameters(methodName);
        using var pkg = _package32Class.CreateInstance();
        var buf = new byte[32];
        buf[0] = paramByte;
        pkg["Bytes"] = buf;
        inParams["Data"] = pkg;

        using var outParams = _msiAcpi.InvokeMethod(methodName, inParams, null);
        using var dataObj = outParams?["Data"] as ManagementBaseObject;
        if (dataObj != null && dataObj["Bytes"] is byte[] raw && raw.Length >= 2)
        {
            if (raw[0] == 0)
                return null;
            var payload = new byte[raw.Length - 1];
            Array.Copy(raw, 1, payload, 0, payload.Length);
            return payload;
        }
        return null;
    }

    private void WmiSet(string methodName, byte paramByte, byte[] payload)
    {
        if (_msiAcpi == null || _package32Class == null)
            return;
        using var inParams = _msiAcpi.GetMethodParameters(methodName);
        using var pkg = _package32Class.CreateInstance();
        var buf = new byte[32];
        buf[0] = paramByte;
        for (int i = 0; i < payload.Length && (i + 1) < buf.Length; i++)
        {
            buf[i + 1] = payload[i];
        }
        pkg["Bytes"] = buf;
        inParams["Data"] = pkg;

        using var _ = _msiAcpi.InvokeMethod(methodName, inParams, null);
    }

    public bool ApplyMsiHardwareScenario(int scenarioId)
    {
        if (!_ecAvailable || _msiAcpi == null)
            return false;
        byte shiftByte = scenarioId switch
        {
            1 => 0xC0,
            2 => 0xC1,
            3 => 0xC2,
            4 => 0xC4,
            5 => 0xC0,
            _ => 0xC1
        };

        lock (_ecLock)
        {
            try
            {
                WmiSet("Set_Data", 0xD2, new[] { shiftByte });
                _lastEcShiftByte = shiftByte;
                return true;
            }
            catch
            {
                return false;
            }
        }
    }

    public void Dispose()
    {
        lock (_ecLock)
        {
            _msiAcpi?.Dispose();
            _msiAcpi = null;
            _package32Class?.Dispose();
            _package32Class = null;
        }
    }
}
