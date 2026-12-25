using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace CrossSpace.App.Services;

/// <summary>
/// Trims idle working sets across user processes via psapi!EmptyWorkingSet and,
/// when elevated, purges the Windows Standby List via NtSetSystemInformation.
/// </summary>
public static class MemoryOptimizer
{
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

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx([In, Out] MEMORYSTATUSEX lpBuffer);

    [DllImport("psapi.dll", SetLastError = true)]
    private static extern bool EmptyWorkingSet(IntPtr hProcess);

    [DllImport("ntdll.dll")]
    private static extern int NtSetSystemInformation(int SystemInformationClass, ref int SystemInfo, int SystemInfoLength);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr ProcessHandle, uint DesiredAccess, out IntPtr TokenHandle);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool LookupPrivilegeValue(string? lpSystemName, string lpName, out long lpLuid);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool AdjustTokenPrivileges(IntPtr TokenHandle, bool DisableAllPrivileges, ref TOKEN_PRIVILEGES NewState, int BufferLength, IntPtr PreviousState, IntPtr ReturnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct TOKEN_PRIVILEGES
    {
        public int PrivilegeCount;
        public long Luid;
        public int Attributes;
    }

    private static double ReadUsedGb()
    {
        var m = new MEMORYSTATUSEX();
        if (!GlobalMemoryStatusEx(m) || m.ullTotalPhys == 0)
            return 0;
        return (m.ullTotalPhys - m.ullAvailPhys) / (1024.0 * 1024.0 * 1024.0);
    }

    public static RamOptimizeResult OptimizeNow()
    {
        double beforeGb = ReadUsedGb();
        int trimmed = 0;
        int myPid = Environment.ProcessId;

        GC.Collect();
        GC.WaitForPendingFinalizers();

        foreach (var proc in Process.GetProcesses())
        {
            try
            {
                if (proc.Id <= 4 || proc.Id == myPid)
                    continue;
                if (EmptyWorkingSet(proc.Handle))
                {
                    trimmed++;
                }
            }
            catch { }
            finally
            {
                proc.Dispose();
            }
        }

        bool standbyPurged = TryPurgeStandbyList();
        Thread.Sleep(120);

        double afterGb = ReadUsedGb();
        double freedMb = Math.Max(0, Math.Round((beforeGb - afterGb) * 1024.0, 0));
        var inv = CultureInfo.InvariantCulture;

        return new RamOptimizeResult
        {
            Ok = true,
            BeforeUsedGb = Math.Round(beforeGb, 2),
            AfterUsedGb = Math.Round(afterGb, 2),
            FreedMb = freedMb,
            TrimmedProcesses = trimmed,
            StandbyPurged = standbyPurged,
            Message = freedMb >= 10
                ? string.Create(inv, $"Freed {freedMb:F0} MB ({beforeGb:F2} GB -> {afterGb:F2} GB across {trimmed} processes)")
                : string.Create(inv, $"Memory already optimal ({afterGb:F2} GB in use, {trimmed} working sets checked)")
        };
    }

    private static bool TryPurgeStandbyList()
    {
        IntPtr hToken = IntPtr.Zero;
        try
        {
            using var curProc = Process.GetCurrentProcess();
            if (!OpenProcessToken(curProc.Handle, 0x0020 | 0x0008, out hToken))
                return false;
            if (!LookupPrivilegeValue(null, "SeProfileSingleProcessPrivilege", out long luid))
                return false;

            var tp = new TOKEN_PRIVILEGES
            {
                PrivilegeCount = 1,
                Luid = luid,
                Attributes = 0x00000002
            };
            AdjustTokenPrivileges(hToken, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero);

            int cmdPurgeStandby = 4;
            int status = NtSetSystemInformation(80, ref cmdPurgeStandby, sizeof(int));
            return status == 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (hToken != IntPtr.Zero)
                CloseHandle(hToken);
        }
    }
}
