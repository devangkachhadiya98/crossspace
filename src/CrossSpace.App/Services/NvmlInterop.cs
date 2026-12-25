using System.Runtime.InteropServices;
using System.Text;

namespace CrossSpace.App.Services;

public sealed class NvmlGpuSnapshot
{
    public bool Available
    {
        get; set;
    }
    public string Name { get; set; } = "NVIDIA Discrete GPU";
    public double TempC
    {
        get; set;
    }
    public double LoadPct
    {
        get; set;
    }
    public double MemCtrlPct
    {
        get; set;
    }
    public double CoreClockMhz
    {
        get; set;
    }
    public double MemClockMhz
    {
        get; set;
    }
    public double PowerW
    {
        get; set;
    }
    public double PowerLimitW
    {
        get; set;
    }
    public double VramUsedMb
    {
        get; set;
    }
    public double VramTotalMb
    {
        get; set;
    }
    public int FanPct
    {
        get; set;
    }
    public string PState { get; set; } = "P8";
    public bool IsThermalThrottling
    {
        get; set;
    }
    public string ThrottleReason { get; set; } = "None";
}

public sealed class NvmlInterop : IDisposable
{
    private bool _initialized;
    private IntPtr _device;
    private string _gpuName = "NVIDIA Discrete GPU";

    [StructLayout(LayoutKind.Sequential)]
    private struct NvmlUtilization
    {
        public uint gpu;
        public uint memory;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NvmlMemory
    {
        public ulong total;
        public ulong free;
        public ulong used;
    }

    [DllImport("nvml.dll", EntryPoint = "nvmlInit_v2", ExactSpelling = true)]
    private static extern int NvmlInit();

    [DllImport("nvml.dll", EntryPoint = "nvmlShutdown", ExactSpelling = true)]
    private static extern int NvmlShutdown();

    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetHandleByIndex_v2", ExactSpelling = true)]
    private static extern int NvmlDeviceGetHandleByIndex(uint index, out IntPtr device);

    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetName", CharSet = CharSet.Ansi, ExactSpelling = true)]
    private static extern int NvmlDeviceGetName(IntPtr device, StringBuilder name, uint length);

    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetTemperature", ExactSpelling = true)]
    private static extern int NvmlDeviceGetTemperature(IntPtr device, uint sensorType, out uint temp);

    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetUtilizationRates", ExactSpelling = true)]
    private static extern int NvmlDeviceGetUtilizationRates(IntPtr device, out NvmlUtilization utilization);

    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetClockInfo", ExactSpelling = true)]
    private static extern int NvmlDeviceGetClockInfo(IntPtr device, uint clockType, out uint clock);

    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetMaxClockInfo", ExactSpelling = true)]
    private static extern int NvmlDeviceGetMaxClockInfo(IntPtr device, uint clockType, out uint clock);

    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetPowerUsage", ExactSpelling = true)]
    private static extern int NvmlDeviceGetPowerUsage(IntPtr device, out uint powerMilliwatts);

    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetEnforcedPowerLimit", ExactSpelling = true)]
    private static extern int NvmlDeviceGetEnforcedPowerLimit(IntPtr device, out uint limitMilliwatts);

    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetPowerManagementLimitConstraints", ExactSpelling = true)]
    private static extern int NvmlDeviceGetPowerManagementLimitConstraints(IntPtr device, out uint minLimitMw, out uint maxLimitMw);

    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetPowerManagementDefaultLimit", ExactSpelling = true)]
    private static extern int NvmlDeviceGetPowerManagementDefaultLimit(IntPtr device, out uint defaultLimitMw);

    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetTemperatureThreshold", ExactSpelling = true)]
    private static extern int NvmlDeviceGetTemperatureThreshold(IntPtr device, uint thresholdType, out uint tempC);

    [DllImport("nvml.dll", EntryPoint = "nvmlSystemGetDriverVersion", CharSet = CharSet.Ansi, ExactSpelling = true)]
    private static extern int NvmlSystemGetDriverVersion(StringBuilder version, uint length);

    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetMemoryInfo", ExactSpelling = true)]
    private static extern int NvmlDeviceGetMemoryInfo(IntPtr device, out NvmlMemory memory);

    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetFanSpeed", ExactSpelling = true)]
    private static extern int NvmlDeviceGetFanSpeed(IntPtr device, out uint speed);

    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetPerformanceState", ExactSpelling = true)]
    private static extern int NvmlDeviceGetPerformanceState(IntPtr device, out int pState);

    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetCurrentClocksThrottleReasons", ExactSpelling = true)]
    private static extern int NvmlDeviceGetCurrentClocksThrottleReasons(IntPtr device, out ulong reasons);

    private const ulong ThrottleSwPowerCap = 0x0000000000000004UL;
    private const ulong ThrottleHwSlowdown = 0x0000000000000008UL;
    private const ulong ThrottleSwThermalSlowdown = 0x0000000000000020UL;
    private const ulong ThrottleHwThermalSlowdown = 0x0000000000000040UL;
    private const ulong ThrottleHwPowerBrakeSlowdown = 0x0000000000000080UL;
    private const int NvmlErrorUninitialized = 1;
    private const int NvmlErrorGpuIsLost = 15;

    private readonly object _lock = new();
    private bool _disposed;
    private int _consecutiveFailures;
    private double _lastValidPowerW;

    public string GpuName => _gpuName;
    public bool IsAvailable
    {
        get
        {
            lock (_lock)
            {
                return _initialized;
            }
        }
    }
    public string DriverVersion { get; private set; } = "";
    public double MaxGraphicsClockMhz
    {
        get; private set;
    }
    public double MaxMemoryClockMhz
    {
        get; private set;
    }
    public double MaxRatedPowerW
    {
        get; private set;
    }
    public double SlowdownTempC { get; private set; } = 97.0;
    public double ShutdownTempC { get; private set; } = 100.0;
    public double TotalVramMb
    {
        get; private set;
    }

    public NvmlInterop()
    {
        lock (_lock)
        {
            TryInitLocked();
        }
    }

    private void TryInitLocked()
    {
        if (_disposed)
            return;

        bool nvmlInited = false;
        try
        {
            if (NvmlInit() == 0)
            {
                nvmlInited = true;
                if (NvmlDeviceGetHandleByIndex(0, out _device) == 0)
                {
                    var sb = new StringBuilder(128);
                    if (NvmlDeviceGetName(_device, sb, 128) == 0 && sb.Length > 0)
                    {
                        _gpuName = sb.ToString();
                    }

                    try
                    {
                        var drvSb = new StringBuilder(64);
                        if (NvmlSystemGetDriverVersion(drvSb, 64) == 0 && drvSb.Length > 0)
                        {
                            DriverVersion = drvSb.ToString();
                        }
                    }
                    catch { }

                    try
                    {
                        if (NvmlDeviceGetMaxClockInfo(_device, 0, out uint maxGfx) == 0 && maxGfx > 100)
                            MaxGraphicsClockMhz = maxGfx;
                        if (NvmlDeviceGetMaxClockInfo(_device, 2, out uint maxMem) == 0 && maxMem > 100)
                            MaxMemoryClockMhz = maxMem;
                    }
                    catch { }

                    try
                    {
                        if (NvmlDeviceGetPowerManagementLimitConstraints(_device, out _, out uint maxMw) == 0 && maxMw > 1000 && maxMw <= 1_000_000)
                            MaxRatedPowerW = Math.Round(maxMw / 1000.0, 1);
                        else if (NvmlDeviceGetPowerManagementDefaultLimit(_device, out uint defMw) == 0 && defMw > 1000 && defMw <= 1_000_000)
                            MaxRatedPowerW = Math.Round(defMw / 1000.0, 1);
                        else if (NvmlDeviceGetEnforcedPowerLimit(_device, out uint enfMw) == 0 && enfMw > 1000 && enfMw <= 1_000_000)
                            MaxRatedPowerW = Math.Round(enfMw / 1000.0, 1);
                    }
                    catch { }

                    try
                    {
                        if (NvmlDeviceGetTemperatureThreshold(_device, 0, out uint tShut) == 0 && tShut > 50 && tShut < 130)
                            ShutdownTempC = tShut;
                        if (NvmlDeviceGetTemperatureThreshold(_device, 1, out uint tSlow) == 0 && tSlow > 50 && tSlow < 125)
                            SlowdownTempC = tSlow;
                    }
                    catch { }

                    try
                    {
                        if (NvmlDeviceGetMemoryInfo(_device, out var mem) == 0 && mem.total > 0)
                        {
                            TotalVramMb = Math.Round(mem.total / (1024.0 * 1024.0), 0);
                        }
                    }
                    catch { }

                    _consecutiveFailures = 0;
                    _initialized = true;
                    return;
                }
            }
        }
        catch
        {
            _initialized = false;
        }

        if (nvmlInited)
        {
            try
            {
                _ = NvmlShutdown();
            }
            catch { }
        }
        _device = IntPtr.Zero;
        _initialized = false;
    }

    private void ShutdownLocked()
    {
        if (_initialized)
        {
            try
            {
                _ = NvmlShutdown();
            }
            catch { }
            _initialized = false;
        }
        _device = IntPtr.Zero;
        _consecutiveFailures = 0;
    }

    public NvmlGpuSnapshot Read()
    {
        lock (_lock)
        {
            var snap = new NvmlGpuSnapshot { Name = _gpuName };
            if (_disposed)
                return snap;

            if (!_initialized)
            {
                TryInitLocked();
                if (!_initialized)
                    return snap;
            }

            bool anyOk = false;
            bool gpuLost = false;

            try
            {
                int rcTemp = NvmlDeviceGetTemperature(_device, 0, out uint temp);
                if (rcTemp == 0 && temp > 0 && temp < 125)
                {
                    snap.TempC = temp;
                    anyOk = true;
                }
                else if (rcTemp is NvmlErrorGpuIsLost or NvmlErrorUninitialized)
                {
                    gpuLost = true;
                }

                int rcUtil = NvmlDeviceGetUtilizationRates(_device, out var util);
                if (rcUtil == 0 && util.gpu <= 100 && util.memory <= 100)
                {
                    snap.LoadPct = util.gpu;
                    snap.MemCtrlPct = util.memory;
                    anyOk = true;
                }
                else if (rcUtil is NvmlErrorGpuIsLost or NvmlErrorUninitialized)
                {
                    gpuLost = true;
                }

                int rcClk = NvmlDeviceGetClockInfo(_device, 0, out uint gfxClk);
                if (rcClk == 0 && gfxClk < 4500)
                {
                    snap.CoreClockMhz = gfxClk;
                    anyOk = true;
                }
                else if (rcClk is NvmlErrorGpuIsLost or NvmlErrorUninitialized)
                {
                    gpuLost = true;
                }

                if (NvmlDeviceGetClockInfo(_device, 2, out uint memClk) == 0 && memClk < 25000)
                {
                    snap.MemClockMhz = memClk;
                }

                // Query power limit before usage so we can reject bogus wake/AC-transition power spikes (e.g. 752.7W on a 60W laptop GPU).
                if (NvmlDeviceGetEnforcedPowerLimit(_device, out uint limitMw) == 0 && limitMw >= 5_000 && limitMw <= 1_000_000)
                {
                    snap.PowerLimitW = Math.Round(limitMw / 1000.0, 1);
                }

                if (NvmlDeviceGetPowerUsage(_device, out uint mw) == 0)
                {
                    double refLimitW = snap.PowerLimitW > 10 ? snap.PowerLimitW : (MaxRatedPowerW > 10 ? MaxRatedPowerW : 0);
                    double maxSaneW = refLimitW > 10 ? Math.Max(refLimitW * 2.5, 250.0) : 650.0;
                    double rawW = Math.Round(mw / 1000.0, 2);
                    if (rawW >= 0 && rawW <= maxSaneW)
                    {
                        snap.PowerW = rawW;
                        _lastValidPowerW = rawW;
                    }
                    else
                    {
                        snap.PowerW = _lastValidPowerW <= maxSaneW ? _lastValidPowerW : 0;
                    }
                }

                if (NvmlDeviceGetMemoryInfo(_device, out var mem) == 0)
                {
                    snap.VramUsedMb = Math.Round(mem.used / (1024.0 * 1024.0), 0);
                    snap.VramTotalMb = Math.Round(mem.total / (1024.0 * 1024.0), 0);
                }

                if (NvmlDeviceGetFanSpeed(_device, out uint fan) == 0 && fan <= 100)
                    snap.FanPct = (int)fan;
                if (NvmlDeviceGetPerformanceState(_device, out int pState) == 0 && pState >= 0 && pState <= 15)
                    snap.PState = $"P{pState}";

                if (NvmlDeviceGetCurrentClocksThrottleReasons(_device, out ulong reasons) == 0)
                {
                    bool hwTherm = (reasons & ThrottleHwThermalSlowdown) != 0;
                    bool swTherm = (reasons & ThrottleSwThermalSlowdown) != 0;
                    bool hwSlow = (reasons & ThrottleHwSlowdown) != 0;
                    bool pwrBrake = (reasons & ThrottleHwPowerBrakeSlowdown) != 0;
                    bool swPwr = (reasons & ThrottleSwPowerCap) != 0;

                    snap.IsThermalThrottling = hwTherm || swTherm;
                    if (hwTherm)
                        snap.ThrottleReason = "HW Thermal Slowdown";
                    else if (swTherm)
                        snap.ThrottleReason = "SW Thermal Target";
                    else if (pwrBrake)
                        snap.ThrottleReason = "HW Power Brake";
                    else if (hwSlow)
                        snap.ThrottleReason = "HW Slowdown";
                    else if (swPwr && snap.LoadPct > 50)
                        snap.ThrottleReason = "TGP Power Limit Cap";
                    else
                        snap.ThrottleReason = "None";
                }
            }
            catch
            {
                anyOk = false;
            }

            snap.Available = anyOk;
            if (!anyOk || gpuLost)
            {
                _consecutiveFailures++;
                if (gpuLost || _consecutiveFailures >= 3)
                {
                    ShutdownLocked();
                }
            }
            else
            {
                _consecutiveFailures = 0;
            }

            return snap;
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            ShutdownLocked();
        }
    }
}
