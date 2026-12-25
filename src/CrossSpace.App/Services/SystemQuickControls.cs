using System.Diagnostics;
using System.Globalization;
using System.Management;
using System.Runtime.InteropServices;

namespace CrossSpace.App.Services;

public sealed class DisplayRefreshInfo
{
    public int Width
    {
        get; set;
    }
    public int Height
    {
        get; set;
    }
    public int CurrentHz
    {
        get; set;
    }
    public List<int> SupportedHz { get; set; } = new();
    public bool BrightnessSupported
    {
        get; set;
    }
    public int BrightnessPct { get; set; } = -1;
}

public sealed class DriveVolumeInfo
{
    public string Name { get; set; } = "";
    public string Label { get; set; } = "";
    public double TotalGb
    {
        get; set;
    }
    public double UsedGb
    {
        get; set;
    }
    public double FreeGb
    {
        get; set;
    }
    public double UsedPct
    {
        get; set;
    }
}

public static class SystemQuickControls
{
    private const int ENUM_CURRENT_SETTINGS = -1;
    private const int DM_PELSWIDTH = 0x00080000;
    private const int DM_PELSHEIGHT = 0x00100000;
    private const int DM_DISPLAYFREQUENCY = 0x00400000;
    private const int CDS_UPDATEREGISTRY = 0x00000001;
    private const int DISP_CHANGE_SUCCESSFUL = 0;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DEVMODEW
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmDeviceName;
        public ushort dmSpecVersion;
        public ushort dmDriverVersion;
        public ushort dmSize;
        public ushort dmDriverExtra;
        public uint dmFields;
        public int dmPositionX;
        public int dmPositionY;
        public uint dmDisplayOrientation;
        public uint dmDisplayFixedOutput;
        public short dmColor;
        public short dmDuplex;
        public short dmYResolution;
        public short dmTTOption;
        public short dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmFormName;
        public ushort dmLogPixels;
        public uint dmBitsPerPel;
        public uint dmPelsWidth;
        public uint dmPelsHeight;
        public uint dmDisplayFlags;
        public uint dmDisplayFrequency;
        public uint dmICMMethod;
        public uint dmICMIntent;
        public uint dmMediaType;
        public uint dmDitherType;
        public uint dmReserved1;
        public uint dmReserved2;
        public uint dmPanningWidth;
        public uint dmPanningHeight;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettingsW(string? lpszDeviceName, int iModeNum, ref DEVMODEW lpDevMode);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int ChangeDisplaySettingsExW(string? lpszDeviceName, ref DEVMODEW lpDevMode, IntPtr hwnd, uint dwflags, IntPtr lParam);

    private static DateTime _lastDisplayCheckUtc = DateTime.MinValue;
    private static DisplayRefreshInfo _cachedDisplay = new();
    private static DateTime _lastDriveCheckUtc = DateTime.MinValue;
    private static List<DriveVolumeInfo> _cachedDrives = new();
    private static readonly object _sync = new();

    public static DisplayRefreshInfo GetDisplayRefreshInfo(bool force = false)
    {
        lock (_sync)
        {
            if (!force && (DateTime.UtcNow - _lastDisplayCheckUtc).TotalSeconds < 6 && _cachedDisplay.CurrentHz > 0)
            {
                return _cachedDisplay;
            }

            var info = new DisplayRefreshInfo();
            try
            {
                var cur = new DEVMODEW { dmSize = (ushort)Marshal.SizeOf<DEVMODEW>() };
                if (EnumDisplaySettingsW(null, ENUM_CURRENT_SETTINGS, ref cur))
                {
                    info.Width = (int)cur.dmPelsWidth;
                    info.Height = (int)cur.dmPelsHeight;
                    info.CurrentHz = (int)cur.dmDisplayFrequency;

                    var rates = new SortedSet<int> { info.CurrentHz };
                    var mode = new DEVMODEW { dmSize = (ushort)Marshal.SizeOf<DEVMODEW>() };
                    int idx = 0;
                    while (EnumDisplaySettingsW(null, idx++, ref mode))
                    {
                        if (mode.dmPelsWidth == cur.dmPelsWidth &&
                            mode.dmPelsHeight == cur.dmPelsHeight &&
                            mode.dmBitsPerPel == cur.dmBitsPerPel &&
                            mode.dmDisplayFrequency >= 48)
                        {
                            rates.Add((int)mode.dmDisplayFrequency);
                        }
                    }
                    info.SupportedHz = rates.ToList();
                }
            }
            catch { }

            if (TryReadPanelBrightness(out int curBright))
            {
                info.BrightnessSupported = true;
                info.BrightnessPct = curBright;
            }

            _cachedDisplay = info;
            _lastDisplayCheckUtc = DateTime.UtcNow;
            return info;
        }
    }

    private static bool TryReadPanelBrightness(out int pct)
    {
        pct = -1;
        try
        {
            using var searcher = new ManagementObjectSearcher(@"\\.\root\WMI", "SELECT CurrentBrightness FROM WmiMonitorBrightness");
            using var col = searcher.Get();
            foreach (ManagementObject obj in col)
            {
                using (obj)
                {
                    if (obj["CurrentBrightness"] != null)
                    {
                        pct = Math.Clamp(Convert.ToInt32(obj["CurrentBrightness"], CultureInfo.InvariantCulture), 0, 100);
                        return true;
                    }
                }
            }
        }
        catch { }
        return false;
    }

    public static (bool Ok, int BrightnessPct) SetPanelBrightness(int pct)
    {
        int clamped = Math.Clamp(pct, 0, 100);
        try
        {
            using var searcher = new ManagementObjectSearcher(@"\\.\root\WMI", "SELECT InstanceName FROM WmiMonitorBrightnessMethods");
            using var col = searcher.Get();
            foreach (ManagementObject obj in col)
            {
                using (obj)
                {
                    obj.InvokeMethod("WmiSetBrightness", new object[] { 1u, (byte)clamped });
                    lock (_sync)
                    {
                        _cachedDisplay.BrightnessSupported = true;
                        _cachedDisplay.BrightnessPct = clamped;
                    }
                    return (true, clamped);
                }
            }
        }
        catch { }
        return (false, clamped);
    }

    public static (bool Ok, string Message, DisplayRefreshInfo Info) SetDisplayRefreshRate(int targetHz)
    {
        try
        {
            var dm = new DEVMODEW { dmSize = (ushort)Marshal.SizeOf<DEVMODEW>() };
            if (!EnumDisplaySettingsW(null, ENUM_CURRENT_SETTINGS, ref dm))
            {
                return (false, "Unable to read active display mode.", GetDisplayRefreshInfo(true));
            }

            dm.dmDisplayFrequency = (uint)Math.Clamp(targetHz, 48, 500);
            dm.dmFields = DM_DISPLAYFREQUENCY | DM_PELSWIDTH | DM_PELSHEIGHT;

            int res = ChangeDisplaySettingsExW(null, ref dm, IntPtr.Zero, CDS_UPDATEREGISTRY, IntPtr.Zero);
            var updated = GetDisplayRefreshInfo(true);
            if (res == DISP_CHANGE_SUCCESSFUL)
            {
                return (true, $"Switched display to {updated.CurrentHz} Hz", updated);
            }

            return (false, $"Display driver declined {targetHz} Hz (code {res})", updated);
        }
        catch (Exception ex)
        {
            return (false, ex.Message, GetDisplayRefreshInfo(true));
        }
    }

    public static List<DriveVolumeInfo> GetDriveVolumes(bool force = false)
    {
        lock (_sync)
        {
            if (!force && (DateTime.UtcNow - _lastDriveCheckUtc).TotalSeconds < 12 && _cachedDrives.Count > 0)
            {
                return _cachedDrives;
            }

            var list = new List<DriveVolumeInfo>();
            try
            {
                foreach (var d in DriveInfo.GetDrives())
                {
                    if (!d.IsReady || d.DriveType != DriveType.Fixed)
                        continue;
                    double totalGb = Math.Round(d.TotalSize / 1_073_741_824.0, 1);
                    double freeGb = Math.Round(d.AvailableFreeSpace / 1_073_741_824.0, 1);
                    double usedGb = Math.Max(0, Math.Round(totalGb - freeGb, 1));
                    double pct = totalGb > 0 ? Math.Round((usedGb / totalGb) * 100.0, 1) : 0;
                    list.Add(new DriveVolumeInfo
                    {
                        Name = d.Name.TrimEnd('\\'),
                        Label = string.IsNullOrWhiteSpace(d.VolumeLabel) ? "Local Disk" : d.VolumeLabel,
                        TotalGb = totalGb,
                        UsedGb = usedGb,
                        FreeGb = freeGb,
                        UsedPct = pct
                    });
                }
            }
            catch { }

            _cachedDrives = list;
            _lastDriveCheckUtc = DateTime.UtcNow;
            return list;
        }
    }

    public static bool LaunchSystemTool(string tool)
    {
        string? target = tool.ToLowerInvariant() switch
        {
            "taskmgr" => "taskmgr.exe",
            "display" => "ms-settings:display",
            "graphics" => "ms-settings:display-advancedgraphics",
            "power" => "ms-settings:powersleep",
            "sound" => "ms-settings:sound",
            "storage" => "ms-settings:storagesense",
            "network" => "ms-settings:network",
            "explorer" => "explorer.exe",
            _ => null
        };
        if (target == null)
            return false;

        try
        {
            using var _ = Process.Start(new ProcessStartInfo
            {
                FileName = target,
                UseShellExecute = true
            });
            return true;
        }
        catch
        {
            return false;
        }
    }
}
