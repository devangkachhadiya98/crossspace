using System.Diagnostics;
using System.Globalization;
using System.Management;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Security.Principal;
using LibreHardwareMonitor.Hardware;

namespace CrossSpace.App.Services;

public sealed class HardwareCollector : IDisposable
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    private readonly NvmlInterop _nvml = new();
    private readonly WddmGpuEngineTracker _wddmGpu = new();
    public PowerPlanTracker PowerTracker { get; } = new();
    public MsiEcFanController FanController { get; } = new();
    public Func<AppSettings>? SettingsAccessor
    {
        get; set;
    }
    public Action<Action<AppSettings>>? SettingsMutator
    {
        get; set;
    }
    private readonly object _statsLock = new();
    private readonly object _collectLock = new();

    private int _lastObservedMsiScenarioId = -1;
    private bool? _lastObservedEcCoolerBoost;
    private string? _lastObservedWinPlan;

    private Computer? _lhmComputer;
    private bool _lhmEnabled;

    private PerformanceCounter? _cpuUtilCounter;
    private PerformanceCounter? _cpuRawTimeCounter;
    private PerformanceCounter? _cpuPerfCounter;
    private PerformanceCounter? _cpuFreqCounter;
    private PerformanceCounter? _diskIdleCounter;
    private PerformanceCounter? _diskReadCounter;
    private PerformanceCounter? _diskWriteCounter;
    private readonly List<PerformanceCounter> _perCoreCounters = new();

    private readonly object _netLock = new();
    private long _lastNetBytesRecv;
    private long _lastNetBytesSent;
    private long _lastNetSwTicks;
    private double _cachedNetRecvKbps;
    private double _cachedNetSentKbps;
    private string _cachedNetAdapterName = "Network";

    private Dictionary<int, (TimeSpan CpuTime, string Name)> _prevProcTimes = new();
    private DateTime _lastProcCheckUtc = DateTime.MinValue;
    private string _cachedTopProcess = "System Idle (<1%)";
    private List<ProcessUsageItem> _cachedTopList = new();

    private double _cachedSsdTempC;
    private double _cachedAcpiTempC;
    private DateTime _lastAcpiCheckUtc = DateTime.MinValue;
    private DateTime _lastSlowWmiCheckUtc = DateTime.MinValue;
    private double _cachedBatteryPct = 100;
    private bool _cachedAcOnline = true;
    private double _cachedBatteryRateW;

    public volatile bool IsDashboardVisible = true;

    private double _smoothedCpuPowerW = 14.0;
    private double _dxgiTotalVramMb;
    private uint _dGpuDevInst;
    private DateTime _lastNvmlPollUtc = DateTime.MinValue;
    private NvmlGpuSnapshot? _lastNvmlSnap;
    private DateTime _lastD3SeenUtc = DateTime.MinValue;
    private bool _inD3SleepState;
    private double _smoothedCpuTempC;

    private long _lastCounterSwTicks;
    private double _cachedCpuUtilPct;
    private double _cachedCpuRawTimePct;
    private double _cachedCpuPerfPct = 100.0;
    private double _cachedCpuBaseFreqMhz;
    private double[] _cachedCoreLoads = Array.Empty<double>();
    private WddmGpuSnapshot _cachedWddmSnap = new();

    private sealed class RunningStat
    {
        public double Current;
        public double Min = double.MaxValue;
        public double Max = double.MinValue;
        public double Sum;
        public long Count;

        public void Push(double val)
        {
            Current = val;
            if (val < Min)
                Min = val;
            if (val > Max)
                Max = val;
            Sum += val;
            Count++;
        }

        public double Avg => Count > 0 ? Sum / Count : Current;
    }

    private readonly Dictionary<string, RunningStat> _runningStats = new();
    public HardwareIdentity Identity { get; } = new();
    public TelemetrySample? LatestSample
    {
        get; private set;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private sealed class MEMORYSTATUSEX
    {
        public uint dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>();
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DEVPROPKEY
    {
        public Guid fmtid;
        public uint pid;
    }

    private static readonly DEVPROPKEY DEVPKEY_Device_PowerData = new()
    {
        fmtid = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"),
        pid = 32
    };

    private const uint CM_GETIDLIST_FILTER_CLASS = 0x00000200;
    private const uint CM_GETIDLIST_FILTER_PRESENT = 0x00000100;

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern uint CM_Get_Device_ID_List_SizeW(out uint pulLen, string? pszFilter, uint ulFlags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern uint CM_Get_Device_ID_ListW(string? pszFilter, [Out] char[] buffer, uint bufferLen, uint ulFlags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern uint CM_Locate_DevNodeW(out uint pdnDevInst, string pDeviceID, uint ulFlags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern uint CM_Get_DevNode_PropertyW(
        uint dnDevInst,
        ref DEVPROPKEY propertyKey,
        out uint propertyType,
        byte[]? propertyBuffer,
        ref uint propertyBufferSize,
        uint ulFlags);

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx([In, Out] MEMORYSTATUSEX lpBuffer);

    public HardwareCollector()
    {
        InitializePerformanceCounters();
        InitializeIdentity();
        if (Identity.HasHybridDualGpu)
        {
            _dGpuDevInst = TryFindDiscreteGpuDevInst();
        }
        if (Identity.IsMsiHardware)
        {
            FanController.EnableMsiHardwareSupport();
        }
        InitializeLibreHardwareMonitor();
        PrimeNetworkCounters();
    }

    private static uint TryFindDiscreteGpuDevInst()
    {
        try
        {
            const string displayClassGuid = "{4d36e968-e325-11ce-bfc1-08002be10318}";
            uint flags = CM_GETIDLIST_FILTER_CLASS | CM_GETIDLIST_FILTER_PRESENT;
            if (CM_Get_Device_ID_List_SizeW(out uint len, displayClassGuid, flags) != 0 || len == 0 || len > 65536)
                return 0;

            var buf = new char[len];
            if (CM_Get_Device_ID_ListW(displayClassGuid, buf, len, flags) != 0)
                return 0;

            string multi = new(buf);
            uint fallbackAmd = 0;
            foreach (var instId in multi.Split('\0', StringSplitOptions.RemoveEmptyEntries))
            {
                if (instId.StartsWith(@"PCI\VEN_10DE", StringComparison.OrdinalIgnoreCase))
                {
                    if (CM_Locate_DevNodeW(out uint devInst, instId, 0) == 0)
                        return devInst;
                }
                else if (fallbackAmd == 0 && instId.StartsWith(@"PCI\VEN_1002", StringComparison.OrdinalIgnoreCase))
                {
                    if (CM_Locate_DevNodeW(out uint devInst, instId, 0) == 0)
                        fallbackAmd = devInst;
                }
            }
            return fallbackAmd;
        }
        catch
        {
            return 0;
        }
    }

    private bool IsDiscreteGpuInD3()
    {
        if (_dGpuDevInst == 0)
            return false;

        try
        {
            var key = DEVPKEY_Device_PowerData;
            byte[] data = new byte[64];
            uint size = (uint)data.Length;
            if (CM_Get_DevNode_PropertyW(_dGpuDevInst, ref key, out _, data, ref size, 0) == 0 && size >= 8)
            {
                uint curPowerState = BitConverter.ToUInt32(data, 4);
                return curPowerState >= 4;
            }
        }
        catch { }

        return false;
    }

    private void InitializeIdentity()
    {
        try
        {
            using var wi = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(wi);
            Identity.IsElevatedAdmin = principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch { }

        PowerPlanTracker.PopulateUniversalSystemIdentity(Identity);
        Identity.GpuName = _nvml.GpuName;
        if (_nvml.IsAvailable)
        {
            Identity.HasDiscreteGpu = true;
            Identity.HasGpuTempSensor = true;
            Identity.GpuDriverVersion = _nvml.DriverVersion;
            if (_nvml.MaxGraphicsClockMhz > 100)
                Identity.GpuMaxClockMhz = _nvml.MaxGraphicsClockMhz;
            if (_nvml.MaxMemoryClockMhz > 100)
                Identity.GpuMaxMemClockMhz = _nvml.MaxMemoryClockMhz;
            if (_nvml.MaxRatedPowerW > 5)
                Identity.GpuMaxPowerW = _nvml.MaxRatedPowerW;
            if (_nvml.TotalVramMb > 0)
                Identity.GpuVramTotalMb = _nvml.TotalVramMb;
            if (_nvml.SlowdownTempC > 50)
                Identity.GpuSlowdownTempC = _nvml.SlowdownTempC;
            if (_nvml.ShutdownTempC > 50)
                Identity.GpuShutdownTempC = _nvml.ShutdownTempC;
        }
        else if (_wddmGpu.HasDiscreteGpu && !string.IsNullOrWhiteSpace(_wddmGpu.DiscreteGpuName))
        {
            Identity.HasDiscreteGpu = true;
            Identity.GpuName = _wddmGpu.DiscreteGpuName;
            _dxgiTotalVramMb = _wddmGpu.DiscreteVramMb;
            if (_dxgiTotalVramMb > 0)
                Identity.GpuVramTotalMb = _dxgiTotalVramMb;
        }
        else
        {
            Identity.HasDiscreteGpu = false;
            Identity.GpuName = "";
            Identity.GpuVramTotalMb = 0;
            Identity.GpuMaxPowerW = 0;
            Identity.GpuMaxClockMhz = 0;
            Identity.GpuMaxMemClockMhz = 0;
            if (!_wddmGpu.HasIntegratedGpu)
            {
                TryPopulateDxgiGpuIdentity();
            }
        }

        Identity.HasIntegratedGpu = _wddmGpu.HasIntegratedGpu;
        Identity.IntegratedGpuName = _wddmGpu.IntegratedGpuName;
        Identity.HasHybridDualGpu = Identity.HasDiscreteGpu && Identity.HasIntegratedGpu;
        Identity.GpuCount = (Identity.HasDiscreteGpu ? 1 : 0) + (Identity.HasIntegratedGpu ? 1 : 0);
        if (_wddmGpu.IntegratedSharedMemTotalMb > 0)
        {
            Identity.IntegratedGpuMaxSharedGb = Math.Round(_wddmGpu.IntegratedSharedMemTotalMb / 1024.0, 1);
        }
        Identity.LogicalCores = Environment.ProcessorCount;
        Identity.CoolingSystemName = Identity.IsMsiHardware ? "MSI EC Thermal Control" : "BIOS-Managed Thermal System";
        Identity.FanCount = Identity.IsMsiHardware ? 2 : 0;
        Identity.DetectedFanCount = Identity.FanCount;
        Identity.Fan1Label = Identity.IsMsiHardware ? "FAN 1 | CPU" : "Fan 1";
        Identity.Fan2Label = Identity.IsMsiHardware ? "FAN 2 | GPU" : "Fan 2";
        Identity.HasHardwareFanRpm = Identity.IsMsiHardware;
        Identity.CanControlFans = Identity.IsMsiHardware && Identity.IsElevatedAdmin;
        Identity.CoolingCapabilitySummary = Identity.CanControlFans
            ? "MSI EC Tachometer & Full Fan Control"
            : Identity.IsElevatedAdmin ? "Probing Hardware Thermal Sensors" : "Power Plan Cooling (Admin Needed for Hardware RPM)";
        Identity.FanMaxRatedRpm = Identity.IsMsiHardware ? 5600 : 5000;

        try
        {
            using var searcher = new ManagementObjectSearcher("SELECT Name, NumberOfCores, NumberOfLogicalProcessors, MaxClockSpeed, L2CacheSize, L3CacheSize FROM Win32_Processor");
            using var col = searcher.Get();
            foreach (ManagementObject obj in col)
            {
                using (obj)
                {
                    Identity.CpuName = (obj["Name"]?.ToString() ?? Identity.CpuName).Trim();
                    if (obj["NumberOfCores"] != null && int.TryParse(obj["NumberOfCores"].ToString(), NumberStyles.Any, Inv, out int pCores) && pCores > 0)
                        Identity.PhysicalCores = pCores;
                    if (obj["NumberOfLogicalProcessors"] != null && int.TryParse(obj["NumberOfLogicalProcessors"].ToString(), NumberStyles.Any, Inv, out int lCores) && lCores > 0)
                        Identity.LogicalCores = lCores;
                    if (obj["MaxClockSpeed"] != null && double.TryParse(obj["MaxClockSpeed"].ToString(), NumberStyles.Any, Inv, out double mhz) && mhz > 400)
                        Identity.CpuBaseMhz = mhz;
                    if (obj["L2CacheSize"] != null && double.TryParse(obj["L2CacheSize"].ToString(), NumberStyles.Any, Inv, out double l2Kb) && l2Kb > 0)
                        Identity.CpuL2CacheMb = Math.Round(l2Kb / 1024.0, 1);
                    if (obj["L3CacheSize"] != null && double.TryParse(obj["L3CacheSize"].ToString(), NumberStyles.Any, Inv, out double l3Kb) && l3Kb > 0)
                        Identity.CpuL3CacheMb = Math.Round(l3Kb / 1024.0, 1);
                    break;
                }
            }
        }
        catch { }

        PopulateCpuRatedSpecs(Identity);

        try
        {
            using var vcSearcher = new ManagementObjectSearcher("SELECT Name, DriverVersion FROM Win32_VideoController");
            using var col = vcSearcher.Get();
            foreach (ManagementObject obj in col)
            {
                using (obj)
                {
                    string vn = (obj["Name"]?.ToString() ?? "").Trim();
                    string drv = (obj["DriverVersion"]?.ToString() ?? "").Trim();
                    if (string.IsNullOrEmpty(vn))
                        continue;
                    bool isIgpuController =
                        (!string.IsNullOrEmpty(Identity.IntegratedGpuName) && vn.Equals(Identity.IntegratedGpuName, StringComparison.OrdinalIgnoreCase))
                        || (vn.Contains("Intel", StringComparison.OrdinalIgnoreCase) && !vn.Contains("Arc", StringComparison.OrdinalIgnoreCase))
                        || vn.Contains("UHD", StringComparison.OrdinalIgnoreCase)
                        || vn.Contains("Iris", StringComparison.OrdinalIgnoreCase)
                        || vn.Contains("Radeon(TM) Graphics", StringComparison.OrdinalIgnoreCase)
                        || vn.Contains("Vega", StringComparison.OrdinalIgnoreCase);
                    if (isIgpuController)
                    {
                        if (string.IsNullOrEmpty(Identity.IntegratedGpuName))
                            Identity.IntegratedGpuName = vn;
                        Identity.IntegratedGpuDriverVersion = drv;
                    }
                    else if (string.IsNullOrEmpty(Identity.GpuDriverVersion) && !string.IsNullOrEmpty(drv))
                    {
                        Identity.GpuDriverVersion = drv;
                    }
                }
            }
        }
        catch { }

        try
        {
            using var diskSearcher = new ManagementObjectSearcher("SELECT Model, Size FROM Win32_DiskDrive");
            using var col = diskSearcher.Get();
            foreach (ManagementObject obj in col)
            {
                using (obj)
                {
                    var dm = obj["Model"]?.ToString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(dm))
                    {
                        if (obj["Size"] != null && double.TryParse(obj["Size"].ToString(), NumberStyles.Any, Inv, out double szBytes) && szBytes > 1e9)
                            Identity.SsdName = string.Create(Inv, $"{dm} ({Math.Round(szBytes / 1_000_000_000.0, 0):F0} GB)");
                        else
                            Identity.SsdName = dm;
                        break;
                    }
                }
            }
        }
        catch { }

        var mem = new MEMORYSTATUSEX();
        if (GlobalMemoryStatusEx(mem))
        {
            Identity.TotalRamGb = Math.Round(mem.ullTotalPhys / (1024.0 * 1024.0 * 1024.0), 1);
            if (Identity.IntegratedGpuMaxSharedGb <= 0)
            {
                Identity.IntegratedGpuMaxSharedGb = Math.Round(Identity.TotalRamGb / 2.0, 1);
            }
        }

        try
        {
            using var ramSearcher = new ManagementObjectSearcher("SELECT Manufacturer, Capacity, ConfiguredClockSpeed, Speed FROM Win32_PhysicalMemory");
            using var col = ramSearcher.Get();
            int dimmCount = 0;
            double perDimmGb = 0;
            int mtSpeed = 0;
            string ramVendor = "";
            foreach (ManagementObject obj in col)
            {
                using (obj)
                {
                    dimmCount++;
                    if (obj["Capacity"] != null && double.TryParse(obj["Capacity"].ToString(), NumberStyles.Any, Inv, out double capB) && capB > 0)
                        perDimmGb = Math.Round(capB / (1024.0 * 1024.0 * 1024.0), 0);
                    if (obj["ConfiguredClockSpeed"] != null && int.TryParse(obj["ConfiguredClockSpeed"].ToString(), NumberStyles.Any, Inv, out int cfgSpd) && cfgSpd > mtSpeed)
                        mtSpeed = cfgSpd;
                    else if (obj["Speed"] != null && int.TryParse(obj["Speed"].ToString(), NumberStyles.Any, Inv, out int spd) && spd > mtSpeed)
                        mtSpeed = spd;
                    string mfg = (obj["Manufacturer"]?.ToString() ?? "").Trim();
                    if (!string.IsNullOrEmpty(mfg) && string.IsNullOrEmpty(ramVendor))
                        ramVendor = mfg;
                }
            }
            if (dimmCount > 0)
            {
                string ddrGen = mtSpeed >= 4400 ? "DDR5" : "DDR4";
                string chTxt = dimmCount >= 2 ? "Dual-Channel" : "Single-Channel";
                string vndTxt = !string.IsNullOrEmpty(ramVendor) ? $" {ramVendor}" : "";
                Identity.RamSpecSummary = mtSpeed > 0
                    ? string.Create(Inv, $"{Math.Round(dimmCount * perDimmGb, 0):F0} GB {ddrGen}-{mtSpeed} MT/s ({dimmCount}x{perDimmGb:F0} GB {chTxt}{vndTxt})")
                    : string.Create(Inv, $"{Identity.TotalRamGb:F0} GB ({dimmCount} DIMM)");
            }
        }
        catch { }

        try
        {
            var disp = SystemQuickControls.GetDisplayRefreshInfo();
            if (disp.Width > 0)
            {
                int maxHz = disp.SupportedHz.Count > 0 ? disp.SupportedHz.Max() : disp.CurrentHz;
                Identity.DisplaySpecSummary = string.Create(Inv, $"{disp.Width}x{disp.Height} @ {maxHz} Hz Max");
            }
        }
        catch { }

        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 && !IsVirtualOrFilterAdapter(nic))
                {
                    Identity.WifiAdapterName = nic.Description.Trim();
                    break;
                }
            }
        }
        catch { }

        try
        {
            double designMwh = 0, fullMwh = 0;
            using (var bs = new ManagementObjectSearcher(@"root\WMI", "SELECT DesignedCapacity FROM BatteryStaticData"))
            using (var col = bs.Get())
            {
                foreach (ManagementObject o in col)
                {
                    using (o)
                    {
                        if (o["DesignedCapacity"] != null)
                            designMwh = Convert.ToDouble(o["DesignedCapacity"], Inv);
                        break;
                    }
                }
            }
            using (var bf = new ManagementObjectSearcher(@"root\WMI", "SELECT FullChargedCapacity FROM BatteryFullChargedCapacity"))
            using (var col = bf.Get())
            {
                foreach (ManagementObject o in col)
                {
                    using (o)
                    {
                        if (o["FullChargedCapacity"] != null)
                            fullMwh = Convert.ToDouble(o["FullChargedCapacity"], Inv);
                        break;
                    }
                }
            }
            if (designMwh > 1000)
            {
                Identity.BatteryDesignWh = Math.Round(designMwh / 1000.0, 1);
                Identity.BatteryFullChargeWh = Math.Round((fullMwh > 500 ? fullMwh : designMwh) / 1000.0, 1);
                Identity.BatteryHealthPct = Math.Round(Math.Clamp((Identity.BatteryFullChargeWh / Identity.BatteryDesignWh) * 100.0, 10.0, 100.0), 1);
            }
        }
        catch { }
    }

    private static void PopulateCpuRatedSpecs(HardwareIdentity id)
    {
        string n = id.CpuName.ToUpperInvariant();
        if (n.Contains("HX", StringComparison.Ordinal))
        {
            id.CpuMaxBoostMhz = Math.Max(4800, Math.Round(id.CpuBaseMhz * 2.0, 0));
            id.CpuTdpWatts = 55;
            id.CpuPl2Watts = 135;
            id.CpuTjMaxC = 100;
        }
        else if (n.Contains("H ", StringComparison.Ordinal) || n.EndsWith('H') || n.Contains("HS", StringComparison.Ordinal))
        {
            id.CpuMaxBoostMhz = Math.Max(4400, Math.Round(id.CpuBaseMhz * 1.9, 0));
            id.CpuTdpWatts = 45;
            id.CpuPl2Watts = 85;
            id.CpuTjMaxC = n.Contains("RYZEN", StringComparison.Ordinal) ? 95 : 100;
        }
        else if (!id.HasBattery)
        {
            id.CpuMaxBoostMhz = Math.Max(4600, Math.Round(id.CpuBaseMhz * 1.55, 0));
            id.CpuTdpWatts = 65;
            id.CpuPl2Watts = 140;
            id.CpuTjMaxC = 100;
        }
        else
        {
            id.CpuMaxBoostMhz = Math.Max(4200, Math.Round(id.CpuBaseMhz * 1.85, 0));
            id.CpuTdpWatts = 28;
            id.CpuPl2Watts = 55;
            id.CpuTjMaxC = 100;
        }
    }

    private void InitializePerformanceCounters()
    {
        TryInitCounter(ref _cpuUtilCounter, "Processor Information", "% Processor Utility", "_Total");
        TryInitCounter(ref _cpuRawTimeCounter, "Processor", "% Processor Time", "_Total");
        _cpuUtilCounter ??= _cpuRawTimeCounter;

        TryInitCounter(ref _cpuPerfCounter, "Processor Information", "% Processor Performance", "_Total");
        TryInitCounter(ref _cpuFreqCounter, "Processor Information", "Processor Frequency", "_Total");
        TryInitCounter(ref _diskIdleCounter, "PhysicalDisk", "% Idle Time", "_Total");
        TryInitCounter(ref _diskReadCounter, "PhysicalDisk", "Disk Read Bytes/sec", "_Total");
        TryInitCounter(ref _diskWriteCounter, "PhysicalDisk", "Disk Write Bytes/sec", "_Total");

        try
        {
            var cat = new PerformanceCounterCategory("Processor Information");
            var instances = cat.GetInstanceNames()
                .Where(n => !n.Contains("_Total", StringComparison.OrdinalIgnoreCase))
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                .ToList();

            foreach (var inst in instances)
            {
                try
                {
                    var pc = new PerformanceCounter("Processor Information", "% Processor Utility", inst, true);
                    _ = pc.NextValue();
                    _perCoreCounters.Add(pc);
                }
                catch { }
            }
        }
        catch { }
    }

    private static void TryInitCounter(ref PerformanceCounter? field, string cat, string name, string inst)
    {
        try
        {
            field = new PerformanceCounter(cat, name, inst, true);
            _ = field.NextValue();
        }
        catch { field = null; }
    }

    private void TryPopulateDxgiGpuIdentity()
    {
        try
        {
            using var factory = Vortice.DXGI.DXGI.CreateDXGIFactory1<Vortice.DXGI.IDXGIFactory1>();
            nuint bestMem = 0;
            for (uint i = 0; factory.EnumAdapters1(i, out var adp).Success; i++)
            {
                using (adp)
                {
                    var d = adp.Description1;
                    if ((d.Flags & Vortice.DXGI.AdapterFlags.Software) != 0)
                        continue;
                    if (d.DedicatedVideoMemory >= bestMem)
                    {
                        bestMem = d.DedicatedVideoMemory;
                        Identity.GpuName = d.Description.Trim('\0', ' ');
                        _dxgiTotalVramMb = Math.Round(bestMem / (1024.0 * 1024.0), 0);
                    }
                }
            }
        }
        catch { }
    }

    private void InitializeLibreHardwareMonitor()
    {
        bool needUserModeGpu = !_nvml.IsAvailable;
        if (!Identity.IsElevatedAdmin && !needUserModeGpu)
        {
            _lhmEnabled = false;
            return;
        }

        try
        {
            bool skipLhmSuperIo = Identity.IsMsiHardware && FanController.IsHardwareEcConnected;
            _lhmComputer = new Computer
            {
                IsCpuEnabled = Identity.IsElevatedAdmin,
                IsMotherboardEnabled = Identity.IsElevatedAdmin && !skipLhmSuperIo,
                IsStorageEnabled = Identity.IsElevatedAdmin,
                IsControllerEnabled = Identity.IsElevatedAdmin && !skipLhmSuperIo,
                IsGpuEnabled = needUserModeGpu
            };
            _lhmComputer.Open();
            _lhmEnabled = true;
        }
        catch
        {
            _lhmEnabled = false;
            _lhmComputer = null;
        }
    }

    private void PrimeNetworkCounters()
    {
        var (rx, tx, nicName) = ReadPhysicalNetworkBytes();
        lock (_netLock)
        {
            _lastNetBytesRecv = rx;
            _lastNetBytesSent = tx;
            _lastNetSwTicks = Stopwatch.GetTimestamp();
            _cachedNetAdapterName = nicName;
        }
    }

    private static bool IsVirtualOrFilterAdapter(NetworkInterface nic)
    {
        if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel or NetworkInterfaceType.Ppp)
        {
            return true;
        }

        string d = $"{nic.Description} | {nic.Name}";
        ReadOnlySpan<string> excludedTokens =
        [
            "-000", "Packet Scheduler", "LightWeight Filter", "Filter", "NDIS Capture", "Bridge",
            "Virtual", "Hyper-V", "vEthernet", "WSL", "VMware", "VirtualBox", "VBox",
            "Miniport", "Loopback", "Kernel Debug", "Bluetooth",
            "WireGuard", "Wintun", "TAP-", "Tailscale", "ZeroTier", "Teredo", "6to4", "IP-HTTPS"
        ];
        foreach (var tok in excludedTokens)
        {
            if (d.Contains(tok, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static (long Rx, long Tx, string AdapterName) ReadPhysicalNetworkBytes()
    {
        long gatewayRx = 0, gatewayTx = 0;
        int gatewayCount = 0;
        string gatewayName = "Network";
        long gatewayBest = -1;

        long physRx = 0, physTx = 0;
        int physCount = 0;
        string physName = "Network";
        long physBest = -1;

        var seenMacs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up)
                    continue;
                if (IsVirtualOrFilterAdapter(nic))
                    continue;

                IPInterfaceProperties ipProps;
                try
                {
                    ipProps = nic.GetIPProperties();
                }
                catch { continue; }
                if (ipProps.UnicastAddresses.Count == 0)
                    continue;

                string mac = "";
                try
                {
                    mac = nic.GetPhysicalAddress().ToString();
                }
                catch { }
                if (!string.IsNullOrEmpty(mac) && mac != "000000000000" && !seenMacs.Add(mac))
                    continue;

                IPInterfaceStatistics stats;
                try
                {
                    stats = nic.GetIPStatistics();
                }
                catch { continue; }

                long r = stats.BytesReceived;
                long t = stats.BytesSent;

                bool hasDefaultGateway = false;
                foreach (var gw in ipProps.GatewayAddresses)
                {
                    if (gw?.Address != null &&
                        !gw.Address.Equals(System.Net.IPAddress.Any) &&
                        !gw.Address.Equals(System.Net.IPAddress.IPv6Any))
                    {
                        hasDefaultGateway = true;
                        break;
                    }
                }

                if (hasDefaultGateway)
                {
                    gatewayRx += r;
                    gatewayTx += t;
                    gatewayCount++;
                    if (r + t > gatewayBest)
                    {
                        gatewayBest = r + t;
                        gatewayName = nic.Name;
                    }
                }

                physRx += r;
                physTx += t;
                physCount++;
                if (r + t > physBest)
                {
                    physBest = r + t;
                    physName = nic.Name;
                }
            }
        }
        catch { }

        if (gatewayCount > 0)
            return (gatewayRx, gatewayTx, gatewayName);
        return physCount > 0 ? (physRx, physTx, physName) : (0, 0, "Offline");
    }

    public (double RecvKbps, double SentKbps, string AdapterName) RefreshLiveNetworkThroughput()
    {
        lock (_netLock)
        {
            double elapsedCheck = (Stopwatch.GetTimestamp() - _lastNetSwTicks) / (double)Stopwatch.Frequency;
            if (elapsedCheck >= 0.85)
            {
                var (rxNow, txNow, nicName) = ReadPhysicalNetworkBytes();
                long sampleTicks = Stopwatch.GetTimestamp();
                double dtSec = (sampleTicks - _lastNetSwTicks) / (double)Stopwatch.Frequency;

                if (_lastNetSwTicks > 0 && dtSec >= 0.25 && rxNow >= _lastNetBytesRecv && txNow >= _lastNetBytesSent)
                {
                    _cachedNetRecvKbps = Math.Round((rxNow - _lastNetBytesRecv) / 1024.0 / dtSec, 1);
                    _cachedNetSentKbps = Math.Round((txNow - _lastNetBytesSent) / 1024.0 / dtSec, 1);
                }
                _lastNetBytesRecv = rxNow;
                _lastNetBytesSent = txNow;
                _lastNetSwTicks = sampleTicks;
                _cachedNetAdapterName = nicName;

                if (LatestSample != null)
                {
                    LatestSample.NetRecvKbps = _cachedNetRecvKbps;
                    LatestSample.NetSentKbps = _cachedNetSentKbps;
                    LatestSample.NetAdapterName = _cachedNetAdapterName;
                }
            }
            return (_cachedNetRecvKbps, _cachedNetSentKbps, _cachedNetAdapterName);
        }
    }

    public void AcknowledgeLocalPowerOrFanChange(int? msiScenarioId = null, bool? coolerBoost = null, string? winPlan = null)
    {
        lock (_collectLock)
        {
            if (msiScenarioId.HasValue)
                _lastObservedMsiScenarioId = msiScenarioId.Value;
            if (coolerBoost.HasValue)
                _lastObservedEcCoolerBoost = coolerBoost.Value;
            if (!string.IsNullOrWhiteSpace(winPlan))
                _lastObservedWinPlan = winPlan;
        }
    }

    public void PollExternalPowerAndFanSync()
    {
        lock (_collectLock)
        {
            int ecCpu = 0, ecGpu = 0;
            bool ecBoost = false;
            byte ecShift = 0;
            bool gotEc = Identity.IsMsiHardware && FanController.TryReadHardwareEcStatus(out ecCpu, out ecGpu, out ecBoost, out _, out ecShift);
            var plans = PowerPlanTracker.ReadCurrent(gotEc ? ecShift : (byte)0, Identity.IsMsiHardware);
            DetectAndSyncExternalChanges(plans, gotEc, ecBoost);

            if (LatestSample != null)
            {
                var cfg = SettingsAccessor?.Invoke();
                LatestSample.WindowsPowerPlan = plans.WindowsPlan;
                LatestSample.WindowsPowerMode = plans.WindowsOverlayMode;
                LatestSample.MsiPowerPlan = plans.MsiScenario;
                LatestSample.MsiScenarioId = plans.MsiScenarioId;
                LatestSample.FanMode = cfg?.FanMode ?? LatestSample.FanMode;
                LatestSample.CoolerBoostActive = Identity.IsMsiHardware && ((cfg?.FanMode == "cooler_boost") || (gotEc && ecBoost));
                if (gotEc && (ecCpu > 100 || ecGpu > 100 || (LatestSample.CpuTempC < 52 && LatestSample.GpuTempC < 52)))
                {
                    double maxFanRpm = Math.Max(3000.0, Identity.FanMaxRatedRpm);
                    LatestSample.CpuFanRpm = ecCpu;
                    LatestSample.GpuFanRpm = ecGpu;
                    LatestSample.CpuFanDutyPct = (int)Math.Clamp(Math.Round(ecCpu * 100.0 / maxFanRpm), 0, 100);
                    LatestSample.GpuFanDutyPct = (int)Math.Clamp(Math.Round(ecGpu * 100.0 / maxFanRpm), 0, 100);
                }
            }
        }
    }

    private void DetectAndSyncExternalChanges(PowerPlanSnapshot plans, bool gotEc, bool ecBoost)
    {
        var cfg = SettingsAccessor?.Invoke();
        bool syncWithPlan = cfg?.SyncFanWithPowerPlan ?? true;

        if (_lastObservedMsiScenarioId == -1)
        {
            _lastObservedMsiScenarioId = plans.MsiScenarioId;
            _lastObservedEcCoolerBoost = gotEc ? ecBoost : null;
            _lastObservedWinPlan = plans.WindowsPlan;

            if (Identity.IsMsiHardware && cfg != null)
            {
                string curMode = (cfg.FanMode ?? "auto").ToLowerInvariant();
                bool isExplicitCustom = curMode is "manual" or "custom";
                if (!isExplicitCustom)
                {
                    string startupMode = (gotEc && ecBoost) ? "cooler_boost" : (curMode == "cooler_boost" && gotEc && !ecBoost ? "auto" : curMode);
                    if (startupMode is "auto" or "cooler_boost")
                    {
                        FanController.SyncPassiveFromExternalChange(
                            startupMode,
                            gotEc && ecBoost,
                            plans.WindowsPlan,
                            plans.MsiScenario,
                            syncWithPlan,
                            $"MSI Center | {plans.MsiScenario}");
                    }

                    if (cfg.MsiScenarioMode != plans.MsiScenarioId || cfg.FanMode != startupMode)
                    {
                        int initScenario = plans.MsiScenarioId;
                        string initFan = startupMode;
                        SettingsMutator?.Invoke(s =>
                        {
                            s.MsiScenarioMode = initScenario;
                            s.FanMode = initFan;
                        });
                    }
                }
            }
            return;
        }

        if (Identity.IsMsiHardware && plans.MsiScenarioId != _lastObservedMsiScenarioId)
        {
            _lastObservedMsiScenarioId = plans.MsiScenarioId;
            if (gotEc)
                _lastObservedEcCoolerBoost = ecBoost;

            string nextFanMode = (gotEc && ecBoost) ? "cooler_boost" : "auto";
            FanController.SyncPassiveFromExternalChange(
                nextFanMode,
                gotEc && ecBoost,
                plans.WindowsPlan,
                plans.MsiScenario,
                syncWithPlan,
                $"MSI Center | {plans.MsiScenario}");

            int targetId = plans.MsiScenarioId;
            SettingsMutator?.Invoke(s =>
            {
                s.MsiScenarioMode = targetId;
                s.FanMode = nextFanMode;
            });
            return;
        }

        if (Identity.IsMsiHardware && gotEc)
        {
            if (!_lastObservedEcCoolerBoost.HasValue)
            {
                _lastObservedEcCoolerBoost = ecBoost;
            }
            else if (ecBoost != _lastObservedEcCoolerBoost.Value)
            {
                _lastObservedEcCoolerBoost = ecBoost;
                string nextFanMode = ecBoost ? "cooler_boost" : "auto";
                FanController.SyncPassiveFromExternalChange(
                    nextFanMode,
                    ecBoost,
                    plans.WindowsPlan,
                    plans.MsiScenario,
                    syncWithPlan,
                    "Hardware Cooler Boost Key");

                SettingsMutator?.Invoke(s => { s.FanMode = nextFanMode; });
                return;
            }
        }

        if (_lastObservedWinPlan != null && !string.Equals(_lastObservedWinPlan, plans.WindowsPlan, StringComparison.OrdinalIgnoreCase))
        {
            _lastObservedWinPlan = plans.WindowsPlan;
            if ((cfg?.FanMode ?? "auto") == "auto")
            {
                FanController.SyncPassiveFromExternalChange(
                    "auto",
                    gotEc && ecBoost,
                    plans.WindowsPlan,
                    plans.MsiScenario,
                    syncWithPlan,
                    $"Windows Power | {plans.WindowsPlan}");
            }
        }
    }

    public TelemetrySample Collect()
    {
        lock (_collectLock)
        {
            return CollectCore();
        }
    }

    private TelemetrySample CollectCore()
    {
        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var s = new TelemetrySample { Ts = nowMs };

        bool earlyEcBoost = false;
        byte earlyEcShift = 0;
        bool gotEcEarly = Identity.IsMsiHardware && FanController.TryReadHardwareEcStatus(
            out _, out _, out earlyEcBoost, out _, out earlyEcShift);
        var plans = PowerPlanTracker.ReadCurrent(gotEcEarly ? earlyEcShift : (byte)0, Identity.IsMsiHardware);
        DetectAndSyncExternalChanges(plans, gotEcEarly, earlyEcBoost);

        s.WindowsPowerPlan = plans.WindowsPlan;
        s.WindowsPowerMode = plans.WindowsOverlayMode;
        s.MsiPowerPlan = plans.MsiScenario;
        s.MsiScenarioId = plans.MsiScenarioId;

        long nowSwTicks = Stopwatch.GetTimestamp();
        double counterDtSec = _lastCounterSwTicks > 0 ? (nowSwTicks - _lastCounterSwTicks) / (double)Stopwatch.Frequency : 999.0;
        bool refreshRateCounters = counterDtSec >= 0.42 || _cachedCoreLoads.Length == 0;

        if (refreshRateCounters)
        {
            _lastCounterSwTicks = nowSwTicks;
            _cachedCpuUtilPct = SafeNext(_cpuUtilCounter);
            _cachedCpuRawTimePct = SafeNext(_cpuRawTimeCounter);
            _cachedCpuPerfPct = SafeNext(_cpuPerfCounter);
            _cachedCpuBaseFreqMhz = SafeNext(_cpuFreqCounter);

            if (_perCoreCounters.Count > 0)
            {
                var cores = new double[_perCoreCounters.Count];
                for (int i = 0; i < _perCoreCounters.Count; i++)
                {
                    cores[i] = Math.Round(Math.Clamp(SafeNext(_perCoreCounters[i]), 0.0, 100.0), 1);
                }
                _cachedCoreLoads = cores;
            }

            _cachedWddmSnap = _wddmGpu.Sample();
        }

        double rawUtil = _cachedCpuUtilPct;
        double rawTimePct = _cachedCpuRawTimePct;
        double perfPct = _cachedCpuPerfPct;
        double baseFreq = _cachedCpuBaseFreqMhz;
        if (baseFreq < 400)
            baseFreq = Identity.CpuBaseMhz;

        s.CpuLoadPct = Math.Round(Math.Clamp(Math.Max(rawUtil, rawTimePct), 0.0, 100.0), 1);
        double cpuUtilityScale = rawTimePct > 1.0 ? Math.Clamp(s.CpuLoadPct / rawTimePct, 0.75, 2.3) : 1.0;
        double effectiveMhz = perfPct > 5.0 ? baseFreq * (perfPct / 100.0) : baseFreq;
        s.CpuClockMhz = Math.Round(Math.Clamp(effectiveMhz, 400.0, 6200.0), 0);
        if (s.CpuClockMhz > Identity.CpuMaxBoostMhz)
            Identity.CpuMaxBoostMhz = s.CpuClockMhz;
        s.CoreLoads = _cachedCoreLoads;

        double lhmCpuPackageTemp = 0, lhmCpuAvgTemp = 0, lhmCpuFallbackTemp = 0, lhmCpuPower = 0, lhmSsdTemp = 0;
        double lhmGpuTemp = 0, lhmGpuLoad = 0, lhmGpuClock = 0, lhmGpuPower = 0, lhmGpuVramUsed = 0;
        bool hasDiscreteLhmGpu = false;
        var lhmFans = new List<(string Name, int Rpm)>();
        bool lhmThrottling = false;

        if (_lhmEnabled && _lhmComputer != null)
        {
            try
            {
                foreach (var hw in _lhmComputer.Hardware)
                {
                    hw.Update();
                    InspectHardwareNode(hw, Identity.HasDiscreteGpu, ref hasDiscreteLhmGpu,
                        ref lhmCpuPackageTemp, ref lhmCpuAvgTemp, ref lhmCpuFallbackTemp, ref lhmCpuPower, ref lhmSsdTemp, lhmFans, ref lhmThrottling,
                        ref lhmGpuTemp, ref lhmGpuLoad, ref lhmGpuClock, ref lhmGpuPower, ref lhmGpuVramUsed);
                    foreach (var sub in hw.SubHardware)
                    {
                        sub.Update();
                        InspectHardwareNode(sub, Identity.HasDiscreteGpu, ref hasDiscreteLhmGpu,
                            ref lhmCpuPackageTemp, ref lhmCpuAvgTemp, ref lhmCpuFallbackTemp, ref lhmCpuPower, ref lhmSsdTemp, lhmFans, ref lhmThrottling,
                            ref lhmGpuTemp, ref lhmGpuLoad, ref lhmGpuClock, ref lhmGpuPower, ref lhmGpuVramUsed);
                    }
                }
            }
            catch { }
        }

        double lhmCpuTemp = lhmCpuPackageTemp > 15
            ? lhmCpuPackageTemp
            : (lhmCpuAvgTemp > 15 ? lhmCpuAvgTemp : lhmCpuFallbackTemp);

        double rawCpuTempC;
        if (lhmCpuTemp > 15 && lhmCpuTemp < 115)
        {
            if ((DateTime.UtcNow - _lastAcpiCheckUtc).TotalSeconds >= 10)
            {
                _lastAcpiCheckUtc = DateTime.UtcNow;
                _cachedAcpiTempC = ReadAcpiThermalZoneTempC();
            }
            s.ChassisTempC = _cachedAcpiTempC;
            rawCpuTempC = lhmCpuTemp;
            s.CpuTempSource = "CPU Die / Package";
        }
        else
        {
            _lastAcpiCheckUtc = DateTime.UtcNow;
            double acpiTempC = ReadAcpiThermalZoneTempC();
            _cachedAcpiTempC = acpiTempC;
            s.ChassisTempC = acpiTempC;
            rawCpuTempC = acpiTempC;
            s.CpuTempSource = "ACPI ThermalZone";

            if (rawCpuTempC <= 5)
            {
                rawCpuTempC = 38.0 + s.CpuLoadPct * 0.38;
                s.CpuTempSource = "Estimated Thermal Model";
            }
        }
        s.CpuTempC = SmoothCpuTemp(rawCpuTempC);

        if (lhmCpuPower > 0.5 && lhmCpuPower < 350)
        {
            _smoothedCpuPowerW = lhmCpuPower;
            s.CpuPowerW = Math.Round(lhmCpuPower, 1);
            s.CpuPowerEstimated = false;
        }
        else
        {
            double activeCoreFrac = rawTimePct > 0.2
                ? Math.Clamp(rawTimePct / 100.0, 0.0, 1.0)
                : Math.Clamp(s.CpuLoadPct / Math.Max(100.0, perfPct), 0.0, 1.0);

            if (s.CoreLoads.Length > 0)
            {
                double avgCoreUtil = s.CoreLoads.Average() / 100.0;
                if (avgCoreUtil >= 0.90)
                {
                    activeCoreFrac = Math.Max(activeCoreFrac, Math.Clamp(avgCoreUtil, 0.0, 1.0));
                }
            }

            double refAllCoreMhz = Math.Max(2200.0, Identity.CpuBaseMhz * 1.40);
            double vfScale = Math.Pow(Math.Clamp(s.CpuClockMhz / refAllCoreMhz, 0.45, 1.48), 1.45);
            double avx2Boost = activeCoreFrac >= 0.90 ? 1.18 : 1.0;
            double pkgIdleW = 5.2;
            double fullCoreRefW = Math.Max(38.0, Identity.CpuPl2Watts * 0.86);
            double leakageW = Math.Max(0.0, (s.CpuTempC - 58.0) * 0.16) * (0.35 + 0.65 * activeCoreFrac);

            double scenarioPlMax = s.MsiScenarioId switch
            {
                4 => Math.Min(35.0, Identity.CpuTdpWatts * 0.78),
                3 => Math.Min(45.0, Identity.CpuTdpWatts * 0.95),
                2 => Math.Max(65.0, Identity.CpuPl2Watts * 0.85),
                _ => Identity.CpuPl2Watts
            };

            double rawEstW = pkgIdleW + (activeCoreFrac * fullCoreRefW * vfScale * avx2Boost) + leakageW;
            rawEstW = Math.Clamp(rawEstW, 4.2, scenarioPlMax);

            _smoothedCpuPowerW = _smoothedCpuPowerW * 0.30 + rawEstW * 0.70;
            s.CpuPowerW = Math.Round(_smoothedCpuPowerW, 1);
            s.CpuPowerEstimated = true;
        }

        s.CpuThrottling = lhmThrottling || rawCpuTempC >= 94.0;

        var wddmSnap = _cachedWddmSnap;
        bool dGpuInD3 = false;
        NvmlGpuSnapshot gpu;
        if (Identity.HasHybridDualGpu && _nvml.IsAvailable)
        {
            bool dGpuBusy = wddmSnap.DiscreteWddmPct >= 1.0 || wddmSnap.DiscreteDedicatedMemMb >= 256.0;
            var nowUtc = DateTime.UtcNow;
            if (dGpuBusy)
            {
                _inD3SleepState = false;
                gpu = _nvml.Read();
                _lastNvmlPollUtc = nowUtc;
                _lastNvmlSnap = gpu.Available ? gpu : null;
            }
            else if (IsDiscreteGpuInD3())
            {
                _lastD3SeenUtc = nowUtc;
                _inD3SleepState = true;
                dGpuInD3 = true;
                gpu = new NvmlGpuSnapshot { Name = _nvml.GpuName };
            }
            else if (_inD3SleepState || (_lastD3SeenUtc != DateTime.MinValue && (nowUtc - _lastD3SeenUtc).TotalSeconds < 15.0))
            {
                // Ignore brief external D0 pokes (e.g. MSI Center / driver telemetry) while idle in RTD3 sleep.
                _inD3SleepState = true;
                dGpuInD3 = true;
                gpu = new NvmlGpuSnapshot { Name = _nvml.GpuName };
            }
            else if (_lastNvmlSnap != null && (nowUtc - _lastNvmlPollUtc).TotalSeconds < 20.0)
            {
                gpu = _lastNvmlSnap;
            }
            else
            {
                gpu = _nvml.Read();
                _lastNvmlPollUtc = nowUtc;
                _lastNvmlSnap = gpu.Available ? gpu : null;
            }
        }
        else
        {
            gpu = _nvml.Read();
        }

        if (dGpuInD3)
        {
            double iGpuPct = Math.Round(Math.Clamp(wddmSnap.IntegratedWddmPct, 0, 100), 1);
            Identity.HasDiscreteGpu = true;
            Identity.HasGpuTempSensor = true;
            s.GpuTempC = 0;
            s.DiscreteGpuLoadPct = 0;
            s.IntegratedGpuLoadPct = iGpuPct;
            s.IntegratedGpu3DPct = wddmSnap.Integrated3DPct;
            s.IntegratedGpuVideoPct = wddmSnap.IntegratedVideoPct;
            s.IntegratedGpuMemMb = wddmSnap.IntegratedMemUsedMb;
            s.GpuLoadPct = iGpuPct;
            s.GpuClockMhz = 0;
            s.GpuMemClockMhz = 0;
            s.GpuPowerW = 0;
            s.GpuPowerLimitW = Identity.GpuMaxPowerW;
            s.GpuVramUsedMb = 0;
            s.GpuVramTotalMb = Identity.GpuVramTotalMb;
            s.GpuPState = "D3 Sleep";
            s.GpuThrottling = false;
            s.GpuThrottleReason = "Suspended (RTD3)";
        }
        else if (gpu.Available)
        {
            Identity.HasDiscreteGpu = true;
            Identity.HasGpuTempSensor = true;
            double dGpuPct = Math.Max(gpu.LoadPct, wddmSnap.DiscreteWddmPct);
            double iGpuPct = wddmSnap.IntegratedWddmPct;
            double sysGpuPct = Math.Max(dGpuPct, wddmSnap.TotalTaskManagerGpuPct);

            s.GpuTempC = Math.Round(gpu.TempC, 1);
            s.DiscreteGpuLoadPct = Math.Round(Math.Clamp(dGpuPct, 0, 100), 1);
            s.IntegratedGpuLoadPct = Math.Round(Math.Clamp(iGpuPct, 0, 100), 1);
            s.IntegratedGpu3DPct = wddmSnap.Integrated3DPct;
            s.IntegratedGpuVideoPct = wddmSnap.IntegratedVideoPct;
            s.IntegratedGpuMemMb = wddmSnap.IntegratedMemUsedMb;
            s.GpuLoadPct = Math.Round(Math.Clamp(sysGpuPct, 0, 100), 1);
            s.GpuMemCtrlPct = Math.Round(gpu.MemCtrlPct, 1);
            s.GpuClockMhz = gpu.CoreClockMhz;
            s.GpuMemClockMhz = gpu.MemClockMhz;
            s.GpuPowerW = Math.Round(gpu.PowerW, 1);
            s.GpuPowerLimitW = gpu.PowerLimitW > 0 ? Math.Round(gpu.PowerLimitW, 0) : Identity.GpuMaxPowerW;
            s.GpuVramUsedMb = gpu.VramUsedMb;
            s.GpuVramTotalMb = gpu.VramTotalMb > 0 ? gpu.VramTotalMb : Identity.GpuVramTotalMb;
            s.GpuFanPct = gpu.FanPct;
            s.GpuPState = gpu.PState;
            s.GpuThrottling = gpu.IsThermalThrottling;
            s.GpuThrottleReason = gpu.ThrottleReason;
        }
        else
        {
            double dGpuPct = Identity.HasDiscreteGpu ? Math.Max(lhmGpuLoad, wddmSnap.DiscreteWddmPct) : 0;
            double iGpuPct = wddmSnap.IntegratedWddmPct;
            double sysGpuPct = Identity.HasDiscreteGpu
                ? Math.Max(dGpuPct, wddmSnap.TotalTaskManagerGpuPct)
                : Math.Max(lhmGpuLoad, Math.Max(iGpuPct, wddmSnap.TotalTaskManagerGpuPct));

            bool hasSensor = lhmGpuTemp > 10 && lhmGpuTemp < 115;
            Identity.HasGpuTempSensor = hasSensor;
            s.GpuTempC = hasSensor ? Math.Round(lhmGpuTemp, 1) : 0;
            s.DiscreteGpuLoadPct = Math.Round(Math.Clamp(dGpuPct, 0, 100), 1);
            s.IntegratedGpuLoadPct = Math.Round(Math.Clamp(iGpuPct, 0, 100), 1);
            s.IntegratedGpu3DPct = wddmSnap.Integrated3DPct;
            s.IntegratedGpuVideoPct = wddmSnap.IntegratedVideoPct;
            s.IntegratedGpuMemMb = wddmSnap.IntegratedMemUsedMb;
            s.GpuLoadPct = Math.Round(Math.Clamp(sysGpuPct, 0, 100), 1);
            s.GpuClockMhz = Math.Round(lhmGpuClock, 0);
            s.GpuPowerW = Math.Round(lhmGpuPower, 1);
            s.GpuPowerLimitW = Identity.HasDiscreteGpu ? Identity.GpuMaxPowerW : 0;
            s.GpuVramUsedMb = Identity.HasDiscreteGpu ? Math.Round(lhmGpuVramUsed, 0) : 0;
            s.GpuVramTotalMb = Identity.HasDiscreteGpu ? (_dxgiTotalVramMb > 0 ? _dxgiTotalVramMb : Identity.GpuVramTotalMb) : 0;
            s.GpuPState = s.GpuLoadPct > 25 ? "P0" : "Idle";
            s.GpuThrottleReason = "None";
        }

        ComputeDualFansAndAcoustics(s, lhmFans);

        var mem = new MEMORYSTATUSEX();
        if (GlobalMemoryStatusEx(mem) && mem.ullTotalPhys > 0)
        {
            s.RamTotalGb = Math.Round(mem.ullTotalPhys / (1024.0 * 1024.0 * 1024.0), 2);
            double availGb = mem.ullAvailPhys / (1024.0 * 1024.0 * 1024.0);
            s.RamUsedGb = Math.Round(Math.Max(0, s.RamTotalGb - availGb), 2);
            s.RamLoadPct = Math.Round((s.RamUsedGb / s.RamTotalGb) * 100.0, 1);
        }

        double diskIdle = SafeNext(_diskIdleCounter);
        s.DiskActivePct = Math.Round(Math.Clamp(100.0 - diskIdle, 0.0, 100.0), 1);
        s.DiskReadMbps = Math.Round(SafeNext(_diskReadCounter) / (1024.0 * 1024.0), 2);
        s.DiskWriteMbps = Math.Round(SafeNext(_diskWriteCounter) / (1024.0 * 1024.0), 2);

        if ((DateTime.UtcNow - _lastSlowWmiCheckUtc).TotalSeconds >= 8)
        {
            _lastSlowWmiCheckUtc = DateTime.UtcNow;
            UpdateBatteryAndSsdSlowSensors(lhmSsdTemp);
        }
        else if (lhmSsdTemp > 5 && lhmSsdTemp < 110)
        {
            _cachedSsdTempC = Math.Round(lhmSsdTemp, 1);
        }

        s.SsdTempC = _cachedSsdTempC;
        s.BatteryPct = _cachedBatteryPct;
        s.AcOnline = _cachedAcOnline;
        s.BatteryRateW = _cachedBatteryRateW;

        var (netRxKbps, netTxKbps, netNicName) = RefreshLiveNetworkThroughput();
        s.NetRecvKbps = netRxKbps;
        s.NetSentKbps = netTxKbps;
        s.NetAdapterName = netNicName;

        int procIntervalSec = IsDashboardVisible ? 3 : 10;
        if ((DateTime.UtcNow - _lastProcCheckUtc).TotalSeconds >= procIntervalSec)
        {
            SampleTopProcesses(cpuUtilityScale, wddmSnap.PerPidGpuPct);
        }
        s.TopProcess = _cachedTopProcess;
        s.TopProcesses = _cachedTopList;

        UpdateRunningSensorStats(s);
        LatestSample = s;
        return s;
    }

    private static string FormatGenericFanLabel(string rawName, string fallback)
    {
        if (string.IsNullOrWhiteSpace(rawName))
            return fallback;
        string n = rawName.Trim();
        if (n.Contains("CPU", StringComparison.OrdinalIgnoreCase))
            return "FAN 1 | CPU";
        if (n.Contains("GPU", StringComparison.OrdinalIgnoreCase))
            return "FAN 2 | GPU";
        if (n.Length > 20)
            n = n[..20];
        return n.ToUpperInvariant();
    }

    private void ComputeDualFansAndAcoustics(TelemetrySample s, List<(string Name, int Rpm)> lhmFans)
    {
        double maxFanRpm = Math.Max(3000.0, Identity.FanMaxRatedRpm);
        var cfg = SettingsAccessor?.Invoke();
        bool syncPlan = cfg?.SyncFanWithPowerPlan ?? true;
        string cfgMode = cfg?.FanMode ?? "auto";

        if (Identity.IsMsiHardware)
        {
            _ = FanController.EvaluateTargetDuty(
                s.CpuTempC, s.GpuTempC, s.WindowsPowerPlan, s.MsiPowerPlan, syncPlan);
        }

        int ecCpuRpm = 0, ecGpuRpm = 0;
        bool ecBoost = false;
        bool gotEcTach = Identity.IsMsiHardware && FanController.TryReadHardwareTachometer(out ecCpuRpm, out ecGpuRpm, out ecBoost);
        s.FanMode = Identity.IsMsiHardware ? cfgMode : "auto";
        s.CoolerBoostActive = Identity.IsMsiHardware && (cfgMode == "cooler_boost" || ecBoost);
        Identity.CanControlFans = Identity.IsMsiHardware && FanController.IsHardwareEcConnected;

        if (gotEcTach && (ecCpuRpm > 100 || ecGpuRpm > 100 || (s.CpuTempC < 52 && s.GpuTempC < 52)))
        {
            Identity.HasHardwareFanRpm = true;
            Identity.DetectedFanCount = 2;
            Identity.FanCount = 2;
            Identity.Fan1Label = "FAN 1 | CPU";
            Identity.Fan2Label = "FAN 2 | GPU";
            Identity.CoolingSystemName = "MSI EC Dual-Fan Thermal System";
            Identity.CoolingCapabilitySummary = Identity.CanControlFans
                ? "MSI EC Tachometer & Full Fan Control"
                : "MSI EC Tachometer (Read-Only)";

            s.CpuFanRpm = ecCpuRpm;
            s.GpuFanRpm = ecGpuRpm;
            s.CpuFanDutyPct = (int)Math.Clamp(Math.Round(ecCpuRpm * 100.0 / maxFanRpm), 0, 100);
            s.GpuFanDutyPct = (int)Math.Clamp(Math.Round(ecGpuRpm * 100.0 / maxFanRpm), 0, 100);
            s.FanSource = "MSI EC Tachometer";
        }
        else if (lhmFans.Count > 0)
        {
            Identity.HasHardwareFanRpm = true;
            Identity.DetectedFanCount = Math.Min(lhmFans.Count, 2);
            Identity.FanCount = Identity.DetectedFanCount;

            if (lhmFans.Count == 1)
            {
                var f1 = lhmFans[0];
                Identity.Fan1Label = FormatGenericFanLabel(f1.Name, "SYSTEM FAN");
                Identity.Fan2Label = "";
                Identity.CoolingSystemName = "Single-Fan Thermal System";
                s.CpuFanRpm = f1.Rpm;
                s.GpuFanRpm = 0;
                s.CpuFanDutyPct = (int)Math.Clamp(Math.Round(f1.Rpm * 100.0 / maxFanRpm), 0, 100);
                s.GpuFanDutyPct = 0;
            }
            else
            {
                int f1Idx = lhmFans.FindIndex(f => f.Name.Contains("CPU", StringComparison.OrdinalIgnoreCase));
                if (f1Idx < 0)
                    f1Idx = 0;
                int f2Idx = lhmFans.FindIndex(f =>
                    f.Name.Contains("GPU", StringComparison.OrdinalIgnoreCase) || f.Name.Contains("VGA", StringComparison.OrdinalIgnoreCase));
                if (f2Idx < 0 || f2Idx == f1Idx)
                {
                    f2Idx = f1Idx == 0 ? 1 : 0;
                }
                var f1 = lhmFans[f1Idx];
                var f2 = lhmFans[f2Idx];

                Identity.Fan1Label = FormatGenericFanLabel(f1.Name, "FAN 1 | CPU");
                Identity.Fan2Label = FormatGenericFanLabel(f2.Name, Identity.HasDiscreteGpu ? "FAN 2 | GPU" : "FAN 2 | CHASSIS");
                Identity.CoolingSystemName = $"{Identity.DetectedFanCount}-Fan Thermal System";
                s.CpuFanRpm = f1.Rpm;
                s.GpuFanRpm = f2.Rpm;
                s.CpuFanDutyPct = (int)Math.Clamp(Math.Round(f1.Rpm * 100.0 / maxFanRpm), 0, 100);
                s.GpuFanDutyPct = (int)Math.Clamp(Math.Round(f2.Rpm * 100.0 / maxFanRpm), 0, 100);
            }

            Identity.CoolingCapabilitySummary = Identity.CanControlFans
                ? $"{Identity.DetectedFanCount}-Fan Hardware Telemetry & Control"
                : $"{Identity.DetectedFanCount}-Fan Hardware Telemetry (BIOS Controlled)";
            s.FanSource = "Hardware Tachometer";
        }
        else
        {
            Identity.HasHardwareFanRpm = false;
            Identity.DetectedFanCount = 0;
            Identity.FanCount = 0;
            Identity.Fan1Label = "BIOS Managed";
            Identity.Fan2Label = "";
            Identity.CoolingSystemName = "BIOS-Managed Thermal System";
            Identity.CoolingCapabilitySummary = !Identity.IsElevatedAdmin
                ? "Power Plan Cooling (Admin Needed for Hardware RPM)"
                : "BIOS / Firmware Managed Cooling (No EC RPM Sensor)";

            s.CpuFanRpm = 0;
            s.GpuFanRpm = 0;
            s.CpuFanDutyPct = 0;
            s.GpuFanDutyPct = 0;
            s.FanNoiseDba = 0;
            s.FanNoiseLabel = !Identity.IsElevatedAdmin ? "Admin Needed / BIOS" : "BIOS Controlled";
            s.FanSource = !Identity.IsElevatedAdmin ? "Admin Needed for RPM" : "BIOS / No RPM Sensor";
            return;
        }

        var (dba, acousticLbl) = FanCurveMath.EstimateAcousticDba(s.CpuFanRpm, s.GpuFanRpm);
        s.FanNoiseDba = dba;
        s.FanNoiseLabel = acousticLbl;
    }

    private double SmoothCpuTemp(double rawTempC)
    {
        if (double.IsNaN(rawTempC) || double.IsInfinity(rawTempC))
            return Math.Round(_smoothedCpuTempC, 1);

        if (_smoothedCpuTempC <= 5.0 || double.IsNaN(_smoothedCpuTempC))
        {
            _smoothedCpuTempC = rawTempC;
        }
        else
        {
            double alpha = rawTempC >= 92.0 ? 0.75 : 0.35;
            _smoothedCpuTempC = _smoothedCpuTempC * (1.0 - alpha) + rawTempC * alpha;
        }
        return Math.Round(_smoothedCpuTempC, 1);
    }

    private static void InspectHardwareNode(
        IHardware hw,
        bool preferDiscreteGpu,
        ref bool hasDiscreteLhmGpu,
        ref double cpuPackageTemp,
        ref double cpuAvgTemp,
        ref double cpuFallbackTemp,
        ref double cpuPower,
        ref double ssdTemp,
        List<(string Name, int Rpm)> lhmFans,
        ref bool cpuThrottling,
        ref double gpuTemp,
        ref double gpuLoad,
        ref double gpuClock,
        ref double gpuPower,
        ref double gpuVramUsed)
    {
        bool isDiscreteNode = hw.HardwareType is HardwareType.GpuNvidia or HardwareType.GpuAmd;
        bool isIntelNode = hw.HardwareType == HardwareType.GpuIntel;
        if (isDiscreteNode && !hasDiscreteLhmGpu && preferDiscreteGpu)
        {
            hasDiscreteLhmGpu = true;
            gpuTemp = 0;
            gpuLoad = 0;
            gpuClock = 0;
            gpuPower = 0;
            gpuVramUsed = 0;
        }
        bool skipGpuMetrics = isIntelNode && preferDiscreteGpu && hasDiscreteLhmGpu;

        foreach (var sensor in hw.Sensors)
        {
            if (sensor.Value == null)
                continue;
            float v = sensor.Value.Value;
            if (float.IsNaN(v) || float.IsInfinity(v))
                continue;

            if (hw.HardwareType == HardwareType.Cpu)
            {
                if (sensor.SensorType == SensorType.Temperature && v > 5 && v < 115)
                {
                    if (sensor.Name.Contains("Package", StringComparison.OrdinalIgnoreCase) ||
                        sensor.Name.Contains("Tctl", StringComparison.OrdinalIgnoreCase) ||
                        sensor.Name.Contains("Tdie", StringComparison.OrdinalIgnoreCase))
                    {
                        if (v > cpuPackageTemp)
                            cpuPackageTemp = v;
                    }
                    else if (sensor.Name.Contains("Core Average", StringComparison.OrdinalIgnoreCase) ||
                             sensor.Name.Contains("Average", StringComparison.OrdinalIgnoreCase))
                    {
                        if (v > cpuAvgTemp)
                            cpuAvgTemp = v;
                    }
                    else if (cpuFallbackTemp <= 0 || sensor.Name.Contains("Core Max", StringComparison.OrdinalIgnoreCase))
                    {
                        if (v > cpuFallbackTemp)
                            cpuFallbackTemp = v;
                    }
                }
                else if (sensor.SensorType == SensorType.Power &&
                         (sensor.Name.Contains("Package", StringComparison.OrdinalIgnoreCase) ||
                          sensor.Name.Contains("Cores", StringComparison.OrdinalIgnoreCase)))
                {
                    if (v > cpuPower && v < 350f)
                        cpuPower = v;
                }
                else if (sensor.Name.Contains("Thermal Throttling", StringComparison.OrdinalIgnoreCase) && v > 0.5f)
                {
                    cpuThrottling = true;
                }
            }
            else if (hw.HardwareType is HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel)
            {
                if (sensor.SensorType == SensorType.Fan && v > 50 && v < 9000)
                {
                    lhmFans.Add((string.IsNullOrWhiteSpace(sensor.Name) ? "GPU Fan" : sensor.Name.Trim(), (int)Math.Round(v)));
                }
                else if (skipGpuMetrics)
                {
                    continue;
                }
                else if (sensor.SensorType == SensorType.Temperature && (sensor.Name.Contains("Core", StringComparison.OrdinalIgnoreCase) || gpuTemp <= 0))
                {
                    if (v > 5 && v < 115)
                        gpuTemp = v;
                }
                else if (sensor.SensorType == SensorType.Load && sensor.Name.Contains("Core", StringComparison.OrdinalIgnoreCase))
                {
                    if (v >= 0 && v <= 100)
                        gpuLoad = v;
                }
                else if (sensor.SensorType == SensorType.Clock && sensor.Name.Contains("Core", StringComparison.OrdinalIgnoreCase))
                {
                    if (v > gpuClock)
                        gpuClock = v;
                }
                else if (sensor.SensorType == SensorType.Power)
                {
                    if (v > gpuPower && v < 600)
                        gpuPower = v;
                }
                else if (sensor.SensorType == SensorType.SmallData && sensor.Name.Contains("Memory Used", StringComparison.OrdinalIgnoreCase))
                {
                    gpuVramUsed = v;
                }
            }
            else if (hw.HardwareType == HardwareType.Storage && sensor.SensorType == SensorType.Temperature)
            {
                if (v > 5 && v < 105 && ssdTemp <= 0)
                    ssdTemp = v;
            }
            else if (sensor.SensorType == SensorType.Fan && v > 50 && v < 9000)
            {
                string fname = string.IsNullOrWhiteSpace(sensor.Name) ? $"Fan #{lhmFans.Count + 1}" : sensor.Name.Trim();
                lhmFans.Add((fname, (int)Math.Round(v)));
            }
        }
    }

    private static double ReadAcpiThermalZoneTempC()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(
                @"root\CIMV2",
                "SELECT HighPrecisionTemperature, Temperature FROM Win32_PerfFormattedData_Counters_ThermalZoneInformation");
            double maxC = 0;
            using var col = searcher.Get();
            foreach (ManagementObject obj in col)
            {
                using (obj)
                {
                    if (obj["HighPrecisionTemperature"] != null &&
                        double.TryParse(obj["HighPrecisionTemperature"].ToString(), NumberStyles.Any, Inv, out double hp) && hp > 2732)
                    {
                        double c = (hp / 10.0) - 273.15;
                        if (c > maxC && c < 118)
                            maxC = c;
                    }
                    else if (obj["Temperature"] != null &&
                             double.TryParse(obj["Temperature"].ToString(), NumberStyles.Any, Inv, out double k) && k > 273)
                    {
                        double c = k - 273.15;
                        if (c > maxC && c < 118)
                            maxC = c;
                    }
                }
            }
            if (maxC > 10)
                return Math.Round(maxC, 1);
        }
        catch { }

        return 0;
    }

    private void UpdateBatteryAndSsdSlowSensors(double lhmSsdTemp)
    {
        if (Identity.HasBattery)
        {
            try
            {
                using var batSearcher = new ManagementObjectSearcher(@"root\WMI", "SELECT PowerOnline, ChargeRate, DischargeRate FROM BatteryStatus");
                using var batCol = batSearcher.Get();
                foreach (ManagementObject obj in batCol)
                {
                    using (obj)
                    {
                        _cachedAcOnline = obj["PowerOnline"] is bool b && b;
                        double chg = obj["ChargeRate"] != null ? Convert.ToDouble(obj["ChargeRate"], Inv) : 0;
                        double dis = obj["DischargeRate"] != null ? Convert.ToDouble(obj["DischargeRate"], Inv) : 0;
                        // Filter ACPI 0xFFFFFFFF unknown sentinel values and bogus >500W readings.
                        if (chg >= 0x80000000 || chg < 0 || chg > 500_000)
                            chg = 0;
                        if (dis >= 0x80000000 || dis < 0 || dis > 500_000)
                            dis = 0;
                        _cachedBatteryRateW = Math.Round((chg > 0 ? chg : -dis) / 1000.0, 2);
                        break;
                    }
                }

                using var pctSearcher = new ManagementObjectSearcher("SELECT EstimatedChargeRemaining FROM Win32_Battery");
                using var pctCol = pctSearcher.Get();
                foreach (ManagementObject obj in pctCol)
                {
                    using (obj)
                    {
                        if (obj["EstimatedChargeRemaining"] != null)
                        {
                            _cachedBatteryPct = Convert.ToDouble(obj["EstimatedChargeRemaining"], Inv);
                        }
                        break;
                    }
                }
            }
            catch { }
        }

        if (lhmSsdTemp > 5 && lhmSsdTemp < 110)
        {
            _cachedSsdTempC = Math.Round(lhmSsdTemp, 1);
            return;
        }

        try
        {
            using var storageSearcher = new ManagementObjectSearcher(
                @"root\Microsoft\Windows\Storage",
                "SELECT Temperature FROM MSFT_StorageReliabilityCounter");
            using var storageCol = storageSearcher.Get();
            foreach (ManagementObject obj in storageCol)
            {
                using (obj)
                {
                    if (obj["Temperature"] != null && double.TryParse(obj["Temperature"].ToString(), NumberStyles.Any, Inv, out double st) && st > 5 && st < 110)
                    {
                        _cachedSsdTempC = st;
                        break;
                    }
                }
            }
        }
        catch { }
    }

    private void SampleTopProcesses(double cpuUtilityScale, Dictionary<int, double> perPidGpu)
    {
        var now = DateTime.UtcNow;
        double elapsedMs = (now - _lastProcCheckUtc).TotalMilliseconds;
        _lastProcCheckUtc = now;

        var currentMap = new Dictionary<int, (TimeSpan CpuTime, string Name)>();
        var items = new Dictionary<string, (double CpuPct, double GpuPct, double MemMb)>(StringComparer.OrdinalIgnoreCase);
        int cores = Math.Max(1, Environment.ProcessorCount);

        try
        {
            foreach (var p in Process.GetProcesses())
            {
                try
                {
                    int pid = p.Id;
                    if (pid <= 4)
                        continue;
                    string pName = p.ProcessName;
                    if (string.Equals(pName, "Idle", StringComparison.OrdinalIgnoreCase))
                        continue;

                    var cpu = p.TotalProcessorTime;
                    long ws = p.WorkingSet64;
                    long priv = p.PrivateMemorySize64;
                    double memMb = (priv > 0 && priv < ws ? priv : ws) / (1024.0 * 1024.0);
                    currentMap[pid] = (cpu, pName);

                    double pct = 0;
                    if (elapsedMs > 500 && elapsedMs < 30000 && _prevProcTimes.TryGetValue(pid, out var prev))
                    {
                        double deltaMs = (cpu - prev.CpuTime).TotalMilliseconds;
                        pct = Math.Max(0, (deltaMs / (elapsedMs * cores)) * 100.0 * cpuUtilityScale);
                    }

                    _ = perPidGpu.TryGetValue(pid, out double gPct);

                    if (items.TryGetValue(pName, out var existing))
                        items[pName] = (existing.CpuPct + pct, Math.Min(100.0, existing.GpuPct + gPct), existing.MemMb + memMb);
                    else
                        items[pName] = (pct, gPct, memMb);
                }
                catch { }
                finally
                {
                    p.Dispose();
                }
            }
        }
        catch { }

        _prevProcTimes = currentMap;

        var topList = items
            .Where(kv => !kv.Key.Equals("CrossSpace", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(kv => kv.Value.CpuPct + kv.Value.GpuPct * 0.55)
            .ThenByDescending(kv => kv.Value.MemMb)
            .Take(16)
            .Select(kv => new ProcessUsageItem
            {
                Name = kv.Key,
                CpuPct = Math.Round(Math.Min(100.0, kv.Value.CpuPct), 1),
                GpuPct = Math.Round(Math.Min(100.0, kv.Value.GpuPct), 1),
                MemoryMb = Math.Round(kv.Value.MemMb, 0)
            })
            .ToList();

        _cachedTopList = topList;
        if (topList.Count == 0 || (topList[0].CpuPct < 0.8 && topList[0].GpuPct < 1.0))
            _cachedTopProcess = "System Idle (<1%)";
        else if (topList[0].GpuPct > topList[0].CpuPct)
            _cachedTopProcess = string.Create(Inv, $"{topList[0].Name} (GPU {topList[0].GpuPct:F0}%)");
        else
            _cachedTopProcess = string.Create(Inv, $"{topList[0].Name} ({topList[0].CpuPct:F1}%)");
    }

    private static double SafeNext(PerformanceCounter? c)
    {
        if (c == null)
            return 0;
        try
        {
            return c.NextValue();
        }
        catch { return 0; }
    }

    private void UpdateRunningSensorStats(TelemetrySample s)
    {
        lock (_statsLock)
        {
            Push("cpu_temp", s.CpuTempC);
            Push("cpu_load", s.CpuLoadPct);
            Push("cpu_clock", s.CpuClockMhz);
            Push("cpu_power", s.CpuPowerW);

            if (s.GpuTempC > 1)
                Push("gpu_temp", s.GpuTempC);
            Push("gpu_load", s.GpuLoadPct);
            Push("dgpu_load", s.DiscreteGpuLoadPct);
            Push("igpu_load", s.IntegratedGpuLoadPct);
            Push("igpu_3d", s.IntegratedGpu3DPct);
            Push("igpu_vid", s.IntegratedGpuVideoPct);
            Push("igpu_mem", s.IntegratedGpuMemMb);
            Push("gpu_mem_ctrl", s.GpuMemCtrlPct);
            Push("gpu_clock", s.GpuClockMhz);
            Push("gpu_mem_clock", s.GpuMemClockMhz);
            Push("gpu_power", s.GpuPowerW);
            Push("gpu_vram", s.GpuVramUsedMb);

            Push("chassis_temp", s.ChassisTempC);
            if (s.SsdTempC > 0)
                Push("ssd_temp", s.SsdTempC);
            Push("cpu_fan", s.CpuFanRpm);
            Push("gpu_fan", s.GpuFanRpm);
            Push("fan_noise", s.FanNoiseDba);

            Push("ram_used", s.RamUsedGb);
            Push("ram_pct", s.RamLoadPct);
            Push("disk_active", s.DiskActivePct);
            Push("disk_read", s.DiskReadMbps);
            Push("disk_write", s.DiskWriteMbps);
            Push("bat_pct", s.BatteryPct);
            Push("net_rx", s.NetRecvKbps);
            Push("net_tx", s.NetSentKbps);
        }
    }

    private void Push(string id, double val)
    {
        if (!_runningStats.TryGetValue(id, out var st))
        {
            st = new RunningStat();
            _runningStats[id] = st;
        }
        st.Push(val);
    }

    public void ResetMinMax()
    {
        lock (_statsLock)
        {
            _runningStats.Clear();
        }
        if (LatestSample != null)
        {
            UpdateRunningSensorStats(LatestSample);
        }
    }

    private static string FmtNet(double kibPerSec)
    {
        double bytesPerSec = kibPerSec * 1024.0;
        double mbps = (bytesPerSec * 8.0) / 1_000_000.0;
        string bytePart = kibPerSec >= 1024.0
            ? string.Create(Inv, $"{kibPerSec / 1024.0:F2} MB/s")
            : string.Create(Inv, $"{kibPerSec:F1} KB/s");
        string bitPart = mbps >= 1.0
            ? string.Create(Inv, $"{mbps:F2} Mbps")
            : string.Create(Inv, $"{(bytesPerSec * 8.0) / 1000.0:F0} Kbps");
        return $"{bitPart} ({bytePart})";
    }

    public List<SensorDetailItem> GetDetailedSensorTable()
    {
        var s = LatestSample ?? Collect();
        var list = new List<SensorDetailItem>();

        lock (_statsLock)
        {
            SensorDetailItem Make(string cat, string id, string name, double cur, string unit, int dec, string status, string src, string? disp = null)
            {
                _ = _runningStats.TryGetValue(id, out var st);
                string fmt = $"F{dec}";
                return new SensorDetailItem
                {
                    Category = cat,
                    Id = id,
                    Name = name,
                    Current = Math.Round(cur, dec),
                    Min = Math.Round(st != null && st.Min < double.MaxValue ? st.Min : cur, dec),
                    Avg = Math.Round(st != null ? st.Avg : cur, dec),
                    Max = Math.Round(st != null && st.Max > double.MinValue ? st.Max : cur, dec),
                    Unit = unit,
                    Decimals = dec,
                    Status = status,
                    Source = src,
                    DisplayText = disp ?? $"{cur.ToString(fmt, Inv)} {unit}".Trim()
                };
            }

            string cpuCat = string.Create(Inv, $"CPU - {Identity.CpuName} ({Identity.PhysicalCores}C/{Identity.LogicalCores}T | Max {Identity.CpuMaxBoostMhz / 1000.0:F2} GHz | {Identity.CpuTdpWatts:F0}W/{Identity.CpuPl2Watts:F0}W TDP)");
            list.Add(Make(cpuCat, "cpu_temp", "CPU Temperature", s.CpuTempC, "°C", 1,
                s.CpuTempC >= 93 ? "hot" : s.CpuTempC >= 85 ? "warm" : "optimal", s.CpuTempSource,
                string.Create(Inv, $"{s.CpuTempC:F1} °C (TjMax {Identity.CpuTjMaxC:F0}°C)")));
            list.Add(Make(cpuCat, "cpu_load", "CPU Total Utility", s.CpuLoadPct, "%", 1,
                s.CpuLoadPct >= 90 ? "warm" : "optimal", "Windows PerfCounter"));
            list.Add(Make(cpuCat, "cpu_clock", "Effective Boost Clock", s.CpuClockMhz, "MHz", 0,
                "optimal", "Processor Performance",
                string.Create(Inv, $"{s.CpuClockMhz / 1000.0:F2} GHz (Max {Identity.CpuMaxBoostMhz / 1000.0:F2} GHz)")));
            list.Add(Make(cpuCat, "cpu_power", s.CpuPowerEstimated ? "CPU Package Power" : "CPU Package Power (RAPL)", s.CpuPowerW, "W", 1,
                "optimal", s.CpuPowerEstimated ? "CMOS VF Model" : "RAPL MSR",
                string.Create(Inv, $"{s.CpuPowerW:F1} W (PL1 {Identity.CpuTdpWatts:F0}W / PL2 {Identity.CpuPl2Watts:F0}W)")));
            list.Add(new SensorDetailItem
            {
                Category = cpuCat,
                Id = "cpu_throttle",
                Name = "CPU Thermal Throttling",
                Unit = "",
                Decimals = 0,
                Status = s.CpuThrottling ? "hot" : "optimal",
                Source = "Thermal Guard",
                DisplayText = s.CpuThrottling ? "THROTTLING (>=94.0°C)" : "No (0% Throttling)"
            });

            string gpuCat = Identity.HasDiscreteGpu
                ? string.Create(Inv, $"Discrete GPU - {Identity.GpuName} (Max {Identity.GpuMaxPowerW:F0}W TGP | V/F Ceiling {Identity.GpuMaxClockMhz:F0} MHz)")
                : Identity.HasIntegratedGpu
                    ? $"Graphics Subsystem - {Identity.IntegratedGpuName}"
                    : "Graphics Subsystem";
            bool isGpuD3 = Identity.HasDiscreteGpu && string.Equals(s.GpuPState, "D3 Sleep", StringComparison.OrdinalIgnoreCase);
            if (Identity.HasGpuTempSensor && s.GpuTempC > 0)
            {
                list.Add(Make(gpuCat, "gpu_temp", Identity.HasDiscreteGpu ? "Discrete GPU Temperature" : "GPU Core Temperature", s.GpuTempC, "°C", 1,
                    s.GpuTempC >= 85 ? "hot" : s.GpuTempC >= 78 ? "warm" : "optimal", _nvml.IsAvailable ? "NVIDIA NVML" : "Hardware Sensor",
                    string.Create(Inv, $"{s.GpuTempC:F1} °C (Limit {Identity.GpuThermalLimitC:F0}°C / Slowdown {Identity.GpuSlowdownTempC:F0}°C)")));
            }
            else if (isGpuD3)
            {
                list.Add(new SensorDetailItem
                {
                    Category = gpuCat,
                    Id = "gpu_temp",
                    Name = "Discrete GPU Temperature",
                    Unit = "",
                    Decimals = 0,
                    Status = "info",
                    Source = "Optimus RTD3",
                    DisplayText = "D3 Sleep (Powered Off)"
                });
            }
            if (Identity.GpuCount > 0)
            {
                list.Add(Make(gpuCat, "gpu_load", "Active System GPU Utilization (Task Manager)", s.GpuLoadPct, "%", 1,
                    s.GpuLoadPct >= 95 ? "warm" : "optimal", _nvml.IsAvailable ? "WDDM GPU Engine + NVML" : "WDDM GPU Engine"));
            }
            if (Identity.HasDiscreteGpu)
            {
                list.Add(Make(gpuCat, "dgpu_load", $"Discrete GPU Core Load ({Identity.GpuName})", s.DiscreteGpuLoadPct, "%", 1,
                    s.DiscreteGpuLoadPct >= 95 ? "warm" : "optimal", _nvml.IsAvailable ? "NVML + WDDM dGPU" : "WDDM dGPU"));
                list.Add(new SensorDetailItem
                {
                    Category = gpuCat,
                    Id = "gpu_pstate",
                    Name = "GPU Power State",
                    Unit = "",
                    Decimals = 0,
                    Status = isGpuD3 ? "info" : "optimal",
                    Source = isGpuD3 ? "Optimus RTD3" : (_nvml.IsAvailable ? "NVIDIA NVML" : "WDDM"),
                    DisplayText = isGpuD3
                        ? "D3 Sleep (Suspended — 0W)"
                        : (string.IsNullOrWhiteSpace(s.GpuPState) ? "Active" : s.GpuPState)
                });
                if (_nvml.IsAvailable)
                    list.Add(Make(gpuCat, "gpu_mem_ctrl", "GPU Memory Controller", s.GpuMemCtrlPct, "%", 1, "optimal", "NVIDIA NVML"));
                if (s.GpuPowerW > 0 || _nvml.IsAvailable)
                {
                    list.Add(Make(gpuCat, "gpu_power", "GPU Board Power Draw", s.GpuPowerW, "W", 1,
                        "optimal", _nvml.IsAvailable ? "NVIDIA NVML" : "Hardware Sensor",
                        s.GpuPowerLimitW > 0 ? string.Create(Inv, $"{s.GpuPowerW:F1} W / {s.GpuPowerLimitW:F0} W TGP") : string.Create(Inv, $"{s.GpuPowerW:F1} W")));
                }
                if (s.GpuClockMhz > 0 || _nvml.IsAvailable)
                {
                    list.Add(Make(gpuCat, "gpu_clock", "GPU Graphics Clock", s.GpuClockMhz, "MHz", 0, "optimal", _nvml.IsAvailable ? "NVIDIA NVML" : "Hardware Sensor",
                        Identity.GpuMaxClockMhz > 0 ? string.Create(Inv, $"{s.GpuClockMhz:F0} MHz (V/F Ceiling {Identity.GpuMaxClockMhz:F0} MHz)") : string.Create(Inv, $"{s.GpuClockMhz:F0} MHz")));
                }
                if (_nvml.IsAvailable)
                {
                    list.Add(Make(gpuCat, "gpu_mem_clock", "GPU Memory Clock", s.GpuMemClockMhz, "MHz", 0, "optimal", "NVIDIA NVML",
                        string.Create(Inv, $"{s.GpuMemClockMhz:F0} MHz (Max {Identity.GpuMaxMemClockMhz:F0} MHz)")));
                }
                if (s.GpuVramTotalMb > 0)
                {
                    list.Add(Make(gpuCat, "gpu_vram", "GPU Dedicated VRAM Used", s.GpuVramUsedMb, "MB", 0,
                        "optimal", _nvml.IsAvailable ? "NVIDIA NVML" : "DXGI Adapter", string.Create(Inv, $"{s.GpuVramUsedMb:F0} / {s.GpuVramTotalMb:F0} MB")));
                }
            }

            if (Identity.HasIntegratedGpu && !string.IsNullOrWhiteSpace(Identity.IntegratedGpuName))
            {
                string igpuCat = string.Create(Inv, $"Integrated GPU - {Identity.IntegratedGpuName} (Shared up to {Identity.IntegratedGpuMaxSharedGb:F1} GB)");
                list.Add(Make(igpuCat, "igpu_load", "Integrated GPU Total Utilization", s.IntegratedGpuLoadPct, "%", 1,
                    s.IntegratedGpuLoadPct >= 95 ? "warm" : "optimal", "WDDM iGPU Engine"));
                list.Add(Make(igpuCat, "igpu_3d", "iGPU 3D & Compute Engine", s.IntegratedGpu3DPct, "%", 1,
                    "optimal", "WDDM 3D/Compute"));
                list.Add(Make(igpuCat, "igpu_vid", "iGPU Media / Video Decode Engine", s.IntegratedGpuVideoPct, "%", 1,
                    "optimal", "WDDM Video Engine"));
                list.Add(Make(igpuCat, "igpu_mem", "iGPU Shared Graphics Memory Used", s.IntegratedGpuMemMb, "MB", 0,
                    "optimal", "WDDM Adapter Memory",
                    string.Create(Inv, $"{s.IntegratedGpuMemMb:F0} MB / {Identity.IntegratedGpuMaxSharedGb * 1024.0:F0} MB Max")));
            }

            string coolCat = Identity.HasHardwareFanRpm
                ? string.Create(Inv, $"Cooling Fans, Acoustics & Power ({Identity.CoolingSystemName} | Max {Identity.FanMaxRatedRpm} RPM)")
                : $"Cooling & Power ({Identity.CoolingSystemName})";
            if (Identity.HasHardwareFanRpm && Identity.DetectedFanCount >= 1)
            {
                list.Add(Make(coolCat, "cpu_fan", Identity.Fan1Label, s.CpuFanRpm, "RPM", 0,
                    s.CpuFanRpm >= 4600 ? "warm" : "optimal", s.FanSource,
                    string.Create(Inv, $"{s.CpuFanRpm} RPM ({s.CpuFanDutyPct}%)")));
            }
            if (Identity.HasHardwareFanRpm && Identity.DetectedFanCount >= 2)
            {
                list.Add(Make(coolCat, "gpu_fan", Identity.Fan2Label, s.GpuFanRpm, "RPM", 0,
                    s.GpuFanRpm >= 4600 ? "warm" : "optimal", s.FanSource,
                    s.GpuFanRpm == 0 ? "0 RPM (Zero-RPM Idle)" : string.Create(Inv, $"{s.GpuFanRpm} RPM ({s.GpuFanDutyPct}%)")));
            }
            if (Identity.HasHardwareFanRpm && s.FanNoiseDba > 0)
            {
                list.Add(Make(coolCat, "fan_noise", "Estimated Fan Acoustic Noise", s.FanNoiseDba, "dBA", 1,
                    s.FanNoiseDba >= 47 ? "warm" : "optimal", "Fan Affinity Law",
                    string.Create(Inv, $"{s.FanNoiseDba:F1} dBA ({s.FanNoiseLabel})")));
            }
            if (!Identity.HasHardwareFanRpm)
            {
                list.Add(new SensorDetailItem
                {
                    Category = coolCat,
                    Id = "fan_status",
                    Name = "Fan Telemetry Status",
                    Unit = "",
                    Decimals = 0,
                    Status = "info",
                    Source = s.FanSource,
                    DisplayText = Identity.CoolingCapabilitySummary
                });
            }
            list.Add(new SensorDetailItem
            {
                Category = coolCat,
                Id = "win_plan",
                Name = "Windows Power Plan",
                Unit = "",
                Decimals = 0,
                Status = "info",
                Source = "powrprof.dll",
                DisplayText = $"{s.WindowsPowerPlan} (Mode: {s.WindowsPowerMode})"
            });
            if (Identity.IsMsiHardware)
            {
                list.Add(new SensorDetailItem
                {
                    Category = coolCat,
                    Id = "msi_plan",
                    Name = "MSI Center User Scenario",
                    Unit = "",
                    Decimals = 0,
                    Status = "info",
                    Source = "MSI Registry / EC",
                    DisplayText = s.MsiPowerPlan
                });
            }

            string memDiskCat = $"Memory & Storage - {Identity.SsdName}";
            list.Add(Make(memDiskCat, "ram_used", "Physical Memory Used", s.RamUsedGb, "GB", 2,
                s.RamLoadPct >= 90 ? "warm" : "optimal", "GlobalMemoryStatusEx",
                string.Create(Inv, $"{s.RamUsedGb:F2} / {s.RamTotalGb:F1} GB ({s.RamLoadPct:F1}%)")));
            if (s.SsdTempC > 0)
            {
                list.Add(Make(memDiskCat, "ssd_temp", "NVMe SSD Temperature", s.SsdTempC, "°C", 1,
                    s.SsdTempC >= 70 ? "hot" : s.SsdTempC >= 60 ? "warm" : "optimal", "Storage SMART"));
            }
            list.Add(Make(memDiskCat, "disk_active", "Disk Active Time", s.DiskActivePct, "%", 1, "optimal", "PhysicalDisk"));
            list.Add(Make(memDiskCat, "disk_read", "Disk Read Speed", s.DiskReadMbps, "MB/s", 2, "optimal", "PhysicalDisk"));
            list.Add(Make(memDiskCat, "disk_write", "Disk Write Speed", s.DiskWriteMbps, "MB/s", 2, "optimal", "PhysicalDisk"));

            const string sysCat = "Network & Power Supply";
            list.Add(Make(sysCat, "net_rx", "Adapter Download Throughput", s.NetRecvKbps, "KB/s", 1, "optimal", "NIC Counter", FmtNet(s.NetRecvKbps)));
            list.Add(Make(sysCat, "net_tx", "Adapter Upload Throughput", s.NetSentKbps, "KB/s", 1, "optimal", "NIC Counter", FmtNet(s.NetSentKbps)));
            if (Identity.HasBattery)
            {
                list.Add(Make(sysCat, "bat_pct", "Battery Charge Level", s.BatteryPct, "%", 0, "optimal", "ACPI Battery",
                    string.Create(Inv, $"{s.BatteryPct:F0}% ({(s.AcOnline ? "AC Connected" : $"Discharging {s.BatteryRateW:F1} W")})")));
            }
        }

        return list;
    }

    public void Dispose()
    {
        try
        {
            _lhmComputer?.Close();
        }
        catch { }
        FanController.Dispose();
        _wddmGpu.Dispose();
        _nvml.Dispose();
        _cpuUtilCounter?.Dispose();
        _cpuRawTimeCounter?.Dispose();
        _cpuPerfCounter?.Dispose();
        _cpuFreqCounter?.Dispose();
        _diskIdleCounter?.Dispose();
        _diskReadCounter?.Dispose();
        _diskWriteCounter?.Dispose();
        foreach (var pc in _perCoreCounters)
        {
            try
            {
                pc.Dispose();
            }
            catch { }
        }
    }
}
