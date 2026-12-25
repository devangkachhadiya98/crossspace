using System.Globalization;
using System.Runtime.InteropServices;

namespace CrossSpace.App.Services;

public sealed class WddmGpuSnapshot
{
    public double DiscreteWddmPct
    {
        get; set;
    }
    public double IntegratedWddmPct
    {
        get; set;
    }
    public double Integrated3DPct
    {
        get; set;
    }
    public double IntegratedVideoPct
    {
        get; set;
    }
    public double IntegratedMemUsedMb
    {
        get; set;
    }
    public double DiscreteSharedMemMb
    {
        get; set;
    }
    public double DiscreteDedicatedMemMb
    {
        get; set;
    }
    public double TotalTaskManagerGpuPct
    {
        get; set;
    }
    public Dictionary<int, double> PerPidGpuPct { get; set; } = new();
}

/// <summary>
/// Queries Windows WDDM GPU engine counters via native pdh.dll and maps DXGI adapter LUIDs
/// so utilization matches Windows Task Manager across discrete and integrated GPUs.
/// </summary>
public sealed class WddmGpuEngineTracker : IDisposable
{
    private const uint PDH_FMT_DOUBLE = 0x00000200;
    private const uint PDH_MORE_DATA = 0x800007D2;

    [StructLayout(LayoutKind.Sequential)]
    private struct PDH_FMT_COUNTERVALUE_DOUBLE
    {
        public uint CStatus;
        public double doubleValue;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PDH_FMT_COUNTERVALUE_ITEM_W
    {
        public IntPtr szName;
        public PDH_FMT_COUNTERVALUE_DOUBLE FmtValue;
    }

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhOpenQueryW(string? szDataSource, IntPtr dwUserData, out IntPtr phQuery);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhAddEnglishCounterW(IntPtr hQuery, string szFullCounterPath, IntPtr dwUserData, out IntPtr phCounter);

    [DllImport("pdh.dll")]
    private static extern uint PdhCollectQueryData(IntPtr hQuery);

    [DllImport("pdh.dll")]
    private static extern uint PdhGetFormattedCounterArrayW(
        IntPtr hCounter,
        uint dwFormat,
        ref uint lpdwBufferSize,
        out uint lpdwItemCount,
        IntPtr ItemBuffer);

    [DllImport("pdh.dll")]
    private static extern uint PdhCloseQuery(IntPtr hQuery);

    private IntPtr _query;
    private IntPtr _gpuCounter;
    private IntPtr _gpuSharedMemCounter;
    private IntPtr _gpuDedicatedMemCounter;
    private IntPtr _buffer = IntPtr.Zero;
    private uint _bufferCap;
    private bool _ready;
    private readonly object _lock = new();

    public int GpuCount
    {
        get; private set;
    }
    public bool HasDiscreteGpu
    {
        get; private set;
    }
    public bool HasIntegratedGpu
    {
        get; private set;
    }
    public string DiscreteLuidToken { get; private set; } = "";
    public string IntegratedLuidToken { get; private set; } = "";
    public string DiscreteGpuName { get; private set; } = "";
    public string IntegratedGpuName { get; private set; } = "";
    public double DiscreteVramMb
    {
        get; private set;
    }
    public double IntegratedSharedMemTotalMb
    {
        get; private set;
    }
    public bool HasHybridDualGpu
    {
        get; private set;
    }

    public WddmGpuEngineTracker()
    {
        DiscoverDxgiAdapterLuids();
        InitializePdh();
    }

    private void DiscoverDxgiAdapterLuids()
    {
        try
        {
            using var factory = Vortice.DXGI.DXGI.CreateDXGIFactory1<Vortice.DXGI.IDXGIFactory1>();
            var hwAdapters = new List<(string Name, ulong Vram, ulong SharedMem, uint VendorId, string LuidTok)>();

            for (uint i = 0; factory.EnumAdapters1(i, out var adp).Success; i++)
            {
                using (adp)
                {
                    var d = adp.Description1;
                    if ((d.Flags & Vortice.DXGI.AdapterFlags.Software) != 0)
                        continue;
                    string name = d.Description.Trim('\0', ' ');
                    if (name.Contains("Basic Render", StringComparison.OrdinalIgnoreCase))
                        continue;

                    string tok = string.Create(
                        CultureInfo.InvariantCulture,
                        $"luid_0x{d.Luid.HighPart:x8}_0x{(uint)d.Luid.LowPart:x8}");

                    if (hwAdapters.Any(x => x.LuidTok.Equals(tok, StringComparison.OrdinalIgnoreCase)))
                        continue;
                    hwAdapters.Add((name, d.DedicatedVideoMemory, d.SharedSystemMemory, d.VendorId, tok));
                }
            }

            if (hwAdapters.Count == 0)
                return;

            static bool IsDiscreteAdapter((string Name, ulong Vram, ulong SharedMem, uint VendorId, string LuidTok) a)
            {
                if (a.VendorId == 0x10DE)
                    return true;
                if (a.VendorId == 0x8086)
                {
                    return a.Name.Contains("Arc", StringComparison.OrdinalIgnoreCase) && a.Vram >= 2UL * 1024 * 1024 * 1024;
                }
                if (a.VendorId == 0x1002)
                {
                    if (a.Name.Contains("RX ", StringComparison.OrdinalIgnoreCase)
                        || a.Name.Contains("Radeon Pro", StringComparison.OrdinalIgnoreCase)
                        || a.Name.Contains("FirePro", StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                    return a.Vram >= 3UL * 1024 * 1024 * 1024;
                }
                return a.Vram >= 1536UL * 1024 * 1024;
            }

            if (hwAdapters.Count == 1)
            {
                var only = hwAdapters[0];
                GpuCount = 1;
                if (IsDiscreteAdapter(only))
                {
                    HasDiscreteGpu = true;
                    DiscreteLuidToken = only.LuidTok;
                    DiscreteGpuName = only.Name;
                    DiscreteVramMb = Math.Round(only.Vram / (1024.0 * 1024.0), 0);
                }
                else
                {
                    HasIntegratedGpu = true;
                    IntegratedLuidToken = only.LuidTok;
                    IntegratedGpuName = only.Name;
                    IntegratedSharedMemTotalMb = Math.Round(only.SharedMem / (1024.0 * 1024.0), 0);
                }
                HasHybridDualGpu = false;
                return;
            }

            var discrete = hwAdapters
                .OrderByDescending(a => IsDiscreteAdapter(a) ? 1 : 0)
                .ThenByDescending(a => a.VendorId == 0x10DE ? 1 : 0)
                .ThenByDescending(a => a.Vram)
                .First();

            HasDiscreteGpu = true;
            DiscreteLuidToken = discrete.LuidTok;
            DiscreteGpuName = discrete.Name;
            DiscreteVramMb = Math.Round(discrete.Vram / (1024.0 * 1024.0), 0);

            var integrated = hwAdapters.FirstOrDefault(a => !a.LuidTok.Equals(discrete.LuidTok, StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrEmpty(integrated.LuidTok))
            {
                HasIntegratedGpu = true;
                IntegratedLuidToken = integrated.LuidTok;
                IntegratedGpuName = integrated.Name;
                IntegratedSharedMemTotalMb = Math.Round(integrated.SharedMem / (1024.0 * 1024.0), 0);
                HasHybridDualGpu = true;
            }

            GpuCount = (HasDiscreteGpu ? 1 : 0) + (HasIntegratedGpu ? 1 : 0);
        }
        catch { }
    }

    private void InitializePdh()
    {
        try
        {
            if (PdhOpenQueryW(null, IntPtr.Zero, out _query) == 0 &&
                PdhAddEnglishCounterW(_query, @"\GPU Engine(*)\Utilization Percentage", IntPtr.Zero, out _gpuCounter) == 0)
            {
                _ = PdhAddEnglishCounterW(_query, @"\GPU Adapter Memory(*)\Shared Usage", IntPtr.Zero, out _gpuSharedMemCounter);
                _ = PdhAddEnglishCounterW(_query, @"\GPU Adapter Memory(*)\Dedicated Usage", IntPtr.Zero, out _gpuDedicatedMemCounter);
                _ = PdhCollectQueryData(_query);
                _ready = true;
            }
        }
        catch
        {
            _ready = false;
        }
    }

    public WddmGpuSnapshot Sample()
    {
        var snap = new WddmGpuSnapshot();
        if (!_ready || _query == IntPtr.Zero || _gpuCounter == IntPtr.Zero)
            return snap;

        lock (_lock)
        {
            try
            {
                if (PdhCollectQueryData(_query) != 0)
                    return snap;

                uint needed = _bufferCap;
                uint status = PdhGetFormattedCounterArrayW(_gpuCounter, PDH_FMT_DOUBLE, ref needed, out uint itemCount, _buffer);
                if (status == PDH_MORE_DATA && needed > 0)
                {
                    EnsureBufferCapacity(needed);
                    needed = _bufferCap;
                    status = PdhGetFormattedCounterArrayW(_gpuCounter, PDH_FMT_DOUBLE, ref needed, out itemCount, _buffer);
                }

                if (status != 0 || itemCount == 0 || _buffer == IntPtr.Zero)
                    return snap;

                var adapterEngineSums = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                var pidEngineSums = new Dictionary<(int Pid, string Eng), double>();

                int stride = Marshal.SizeOf<PDH_FMT_COUNTERVALUE_ITEM_W>();
                for (uint i = 0; i < itemCount; i++)
                {
                    var item = Marshal.PtrToStructure<PDH_FMT_COUNTERVALUE_ITEM_W>(_buffer + (nint)(i * (uint)stride));
                    if (item.FmtValue.CStatus != 0)
                        continue;
                    double val = item.FmtValue.doubleValue;
                    if (val <= 0.02 || double.IsNaN(val) || double.IsInfinity(val))
                        continue;

                    string? name = Marshal.PtrToStringUni(item.szName);
                    if (string.IsNullOrEmpty(name))
                        continue;

                    int luidIdx = name.IndexOf("luid_", StringComparison.OrdinalIgnoreCase);
                    int physIdx = name.IndexOf("_phys_", StringComparison.OrdinalIgnoreCase);
                    int engTypeIdx = name.IndexOf("_engtype_", StringComparison.OrdinalIgnoreCase);
                    if (luidIdx < 0 || physIdx <= luidIdx || engTypeIdx < 0)
                        continue;

                    string luid = name[luidIdx..physIdx];
                    string engType = name[(engTypeIdx + 9)..];
                    string key = $"{luid}|{engType}";

                    adapterEngineSums[key] = adapterEngineSums.GetValueOrDefault(key) + val;

                    if (name.StartsWith("pid_", StringComparison.OrdinalIgnoreCase))
                    {
                        int us = name.IndexOf('_', 4);
                        if (us > 4 && int.TryParse(name.AsSpan(4, us - 4), NumberStyles.Integer, CultureInfo.InvariantCulture, out int pid) && pid > 4)
                        {
                            var pk = (pid, engType);
                            pidEngineSums[pk] = pidEngineSums.GetValueOrDefault(pk) + val;
                        }
                    }
                }

                double dMax = 0, iMax = 0, i3D = 0, iVideo = 0, anyMax = 0;
                foreach (var kv in adapterEngineSums)
                {
                    double clamped = Math.Clamp(kv.Value, 0.0, 100.0);
                    if (clamped > anyMax)
                        anyMax = clamped;

                    int sep = kv.Key.IndexOf('|');
                    string luid = sep > 0 ? kv.Key[..sep] : kv.Key;
                    string eng = sep > 0 ? kv.Key[(sep + 1)..] : "";
                    if (!string.IsNullOrEmpty(DiscreteLuidToken) && luid.Equals(DiscreteLuidToken, StringComparison.OrdinalIgnoreCase))
                    {
                        if (clamped > dMax)
                            dMax = clamped;
                    }
                    else if (!string.IsNullOrEmpty(IntegratedLuidToken) && luid.Equals(IntegratedLuidToken, StringComparison.OrdinalIgnoreCase))
                    {
                        if (clamped > iMax)
                            iMax = clamped;
                        if ((eng.Equals("3D", StringComparison.OrdinalIgnoreCase) || eng.Contains("Compute", StringComparison.OrdinalIgnoreCase)) && clamped > i3D)
                        {
                            i3D = clamped;
                        }
                        if (eng.Contains("Video", StringComparison.OrdinalIgnoreCase) && clamped > iVideo)
                        {
                            iVideo = clamped;
                        }
                    }
                }

                foreach (var kv in pidEngineSums)
                {
                    int pid = kv.Key.Pid;
                    double v = Math.Clamp(kv.Value, 0.0, 100.0);
                    if (!snap.PerPidGpuPct.TryGetValue(pid, out double cur) || v > cur)
                    {
                        snap.PerPidGpuPct[pid] = v;
                    }
                }

                double iMemBytes = !string.IsNullOrEmpty(IntegratedLuidToken)
                    ? ReadAdapterMemoryCounterBytes(_gpuSharedMemCounter, IntegratedLuidToken)
                      + ReadAdapterMemoryCounterBytes(_gpuDedicatedMemCounter, IntegratedLuidToken)
                    : 0;
                double dSharedBytes = !string.IsNullOrEmpty(DiscreteLuidToken)
                    ? ReadAdapterMemoryCounterBytes(_gpuSharedMemCounter, DiscreteLuidToken)
                    : 0;
                double dDedBytes = !string.IsNullOrEmpty(DiscreteLuidToken)
                    ? ReadAdapterMemoryCounterBytes(_gpuDedicatedMemCounter, DiscreteLuidToken)
                    : 0;

                snap.DiscreteWddmPct = Math.Round(dMax, 1);
                snap.IntegratedWddmPct = Math.Round(iMax, 1);
                snap.Integrated3DPct = Math.Round(i3D, 1);
                snap.IntegratedVideoPct = Math.Round(iVideo, 1);
                snap.IntegratedMemUsedMb = Math.Round(iMemBytes / (1024.0 * 1024.0), 0);
                snap.DiscreteSharedMemMb = Math.Round(dSharedBytes / (1024.0 * 1024.0), 0);
                snap.DiscreteDedicatedMemMb = Math.Round(dDedBytes / (1024.0 * 1024.0), 0);
                snap.TotalTaskManagerGpuPct = Math.Round(anyMax, 1);
            }
            catch { }
        }

        return snap;
    }

    private void EnsureBufferCapacity(uint needed)
    {
        if (_buffer != IntPtr.Zero)
        {
            Marshal.FreeHGlobal(_buffer);
            _buffer = IntPtr.Zero;
            _bufferCap = 0;
        }
        uint nextCap = checked(needed + 16384u);
        _buffer = Marshal.AllocHGlobal((nint)nextCap);
        _bufferCap = nextCap;
    }

    private double ReadAdapterMemoryCounterBytes(IntPtr counter, string targetLuid)
    {
        if (counter == IntPtr.Zero || string.IsNullOrEmpty(targetLuid))
            return 0;
        uint needed = _bufferCap;
        uint st = PdhGetFormattedCounterArrayW(counter, PDH_FMT_DOUBLE, ref needed, out uint cnt, _buffer);
        if (st == PDH_MORE_DATA && needed > 0)
        {
            EnsureBufferCapacity(needed);
            needed = _bufferCap;
            st = PdhGetFormattedCounterArrayW(counter, PDH_FMT_DOUBLE, ref needed, out cnt, _buffer);
        }
        if (st != 0 || cnt == 0 || _buffer == IntPtr.Zero)
            return 0;

        int stride = Marshal.SizeOf<PDH_FMT_COUNTERVALUE_ITEM_W>();
        double total = 0;
        for (uint i = 0; i < cnt; i++)
        {
            var item = Marshal.PtrToStructure<PDH_FMT_COUNTERVALUE_ITEM_W>(_buffer + (nint)(i * (uint)stride));
            if (item.FmtValue.CStatus != 0)
                continue;
            string? nm = Marshal.PtrToStringUni(item.szName);
            if (nm != null && nm.Contains(targetLuid, StringComparison.OrdinalIgnoreCase) && item.FmtValue.doubleValue > 0)
            {
                total += item.FmtValue.doubleValue;
            }
        }
        return total;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_query != IntPtr.Zero)
            {
                try
                {
                    _ = PdhCloseQuery(_query);
                }
                catch { }
                _query = IntPtr.Zero;
                _gpuCounter = IntPtr.Zero;
                _gpuSharedMemCounter = IntPtr.Zero;
                _gpuDedicatedMemCounter = IntPtr.Zero;
            }
            if (_buffer != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(_buffer);
                _buffer = IntPtr.Zero;
                _bufferCap = 0;
            }
            _ready = false;
        }
    }
}
