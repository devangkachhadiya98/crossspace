using System.Diagnostics;
using System.Globalization;
using System.Management;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace CrossSpace.App.Services;

public sealed class PowerPlanSnapshot
{
    public string WindowsPlan { get; set; } = "Balanced";
    public string WindowsOverlayMode { get; set; } = "Balanced";
    public string MsiScenario { get; set; } = "Balanced";
    public int MsiScenarioId { get; set; } = 2;
    public bool MsiIntelligentAuto
    {
        get; set;
    }
}

public sealed class PowerPlanTracker
{
    private const string MsiUserScenarioKeyPath = @"SOFTWARE\WOW6432Node\MSI\MSI Center\Component\Base Module\User Scenario";
    private const string MsiGeneralSettingKeyPath = @"SOFTWARE\WOW6432Node\MSI\MSI Center\Component\Base Module\GeneralSetting";
    private const string MsiAiEngineKeyPath = @"SOFTWARE\WOW6432Node\MSI\MSI Center\Component\AI Engine";

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);

    [DllImport("powrprof.dll")]
    private static extern uint PowerGetActiveScheme(IntPtr UserRootPowerKey, out IntPtr ActivePolicyGuid);

    [DllImport("powrprof.dll")]
    private static extern uint PowerSetActiveScheme(IntPtr UserRootPowerKey, ref Guid SchemeGuid);

    [DllImport("powrprof.dll")]
    private static extern uint PowerEnumerate(
        IntPtr RootPowerKey,
        IntPtr SchemeGuid,
        IntPtr SubGroupOfPowerSettingsGuid,
        uint AccessFlags,
        uint Index,
        ref Guid Buffer,
        ref uint BufferSize);

    [DllImport("powrprof.dll")]
    private static extern uint PowerReadFriendlyName(
        IntPtr RootPowerKey,
        ref Guid SchemeGuid,
        IntPtr SubGroupOfPowerSettingsGuid,
        IntPtr PowerSettingGuid,
        IntPtr Buffer,
        ref uint BufferSize);

    [DllImport("powrprof.dll")]
    private static extern uint PowerGetEffectiveOverlayScheme(out Guid EffectiveOverlayPolicyGuid);

    [DllImport("powrprof.dll")]
    private static extern uint PowerSetActiveOverlayScheme(Guid OverlaySchemeGuid);

    private static readonly Guid GuidBestEfficiency = new("961cc777-2547-4f9d-8174-7d86181b8a7a");
    private static readonly Guid GuidBalancedOverlay = Guid.Empty;
    private static readonly Guid GuidBetterPerformance = new("3af9b8d9-7c97-431d-ad78-34a8bfaa439f");
    private static readonly Guid GuidBestPerformance = new("ded574b5-45a0-4f42-8737-46345c09c238");

    private static readonly Dictionary<Guid, string> KnownSchemes = new()
    {
        [new Guid("381b4222-f694-41f0-9685-ff5bb260df2e")] = "Balanced",
        [new Guid("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c")] = "High Performance",
        [new Guid("a1841308-3541-4fab-bc81-f71556f20b4a")] = "Power Saver",
        [new Guid("e9a42b02-d5df-448d-aa00-03f14749eb61")] = "Ultimate Performance"
    };

    public static PowerPlanSnapshot ReadCurrent(byte ecShiftByte = 0, bool isMsiHardware = false)
    {
        string winPlan = ReadWindowsSchemeName(out _);
        string winOverlay = ReadWindowsOverlayMode();
        if (!isMsiHardware)
        {
            return new PowerPlanSnapshot
            {
                WindowsPlan = winPlan,
                WindowsOverlayMode = winOverlay,
                MsiScenario = winPlan,
                MsiScenarioId = 0,
                MsiIntelligentAuto = false
            };
        }

        var (msiName, msiId, intelligent) = ReadMsiCenterScenarioLive(ecShiftByte);
        return new PowerPlanSnapshot
        {
            WindowsPlan = winPlan,
            WindowsOverlayMode = winOverlay,
            MsiScenario = msiName,
            MsiScenarioId = msiId,
            MsiIntelligentAuto = intelligent
        };
    }

    public static List<MsiScenarioOption> ListMsiScenarios(byte ecShiftByte = 0, bool isMsiHardware = false)
    {
        if (!isMsiHardware)
        {
            return new List<MsiScenarioOption>();
        }

        var (_, activeId, intelligent) = ReadMsiCenterScenarioLive(ecShiftByte);
        bool showAiEngine = intelligent || IsMsiAiEngineInstalled();

        var list = new List<MsiScenarioOption>();
        if (showAiEngine)
        {
            list.Add(new MsiScenarioOption { Id = 0, Name = "MSI AI Engine", Active = activeId == 0 });
        }

        list.Add(new MsiScenarioOption { Id = 1, Name = "Extreme Performance", Active = activeId == 1 });
        list.Add(new MsiScenarioOption
        {
            Id = 2,
            Name = "Balanced",
            Active = activeId == 2 || (!showAiEngine && activeId == 0) || (activeId < 0 || activeId > 5)
        });
        list.Add(new MsiScenarioOption { Id = 3, Name = "Silent", Active = activeId == 3 });
        list.Add(new MsiScenarioOption { Id = 4, Name = "Super Battery", Active = activeId == 4 });
        list.Add(new MsiScenarioOption { Id = 5, Name = "User Custom", Active = activeId == 5 });
        return list;
    }

    public static bool ApplyMsiScenarioBidirectional(int scenarioId, MsiEcFanController fanController)
    {
        scenarioId = Math.Clamp(scenarioId, 0, 5);
        int owCode = scenarioId == 0 ? 61 : scenarioId;

        bool centralServerRunning = IsProcessRunning("MSI.CentralServer");

        if (centralServerRunning)
        {
            try
            {
                using var genKey = Registry.LocalMachine.OpenSubKey(MsiGeneralSettingKeyPath, writable: true);
                if (genKey != null)
                {
                    int prevOw = ReadRegistryInt(genKey, "OverWolf", 0);
                    if (prevOw == owCode)
                    {
                        genKey.SetValue("OverWolf", 0, RegistryValueKind.DWord);
                        genKey.Flush();
                        Thread.Sleep(30);
                    }

                    genKey.SetValue("OverWolf", owCode, RegistryValueKind.DWord);
                    genKey.Flush();

                    int capturedId = scenarioId;
                    int capturedOw = owCode;
                    _ = Task.Run(async () =>
                    {
                        await Task.Delay(2600).ConfigureAwait(false);
                        try
                        {
                            using var checkGen = Registry.LocalMachine.OpenSubKey(MsiGeneralSettingKeyPath, false);
                            int afterOw = checkGen != null ? ReadRegistryInt(checkGen, "OverWolf", 0) : 0;
                            using var checkSc = Registry.LocalMachine.OpenSubKey(MsiUserScenarioKeyPath, false);
                            int afterMode = checkSc != null ? ReadRegistryInt(checkSc, "Mode", -1) : -1;
                            int afterInt = checkSc != null ? ReadRegistryInt(checkSc, "Intelligent", 0) : 0;

                            bool committed = capturedId == 0 ? afterInt > 0 : (afterInt == 0 && afterMode == capturedId);
                            if (!committed && afterOw == capturedOw)
                            {
                                TryWriteMsiScenarioRegistryDirect(capturedId);
                                int hw = capturedId == 0 ? 2 : capturedId;
                                fanController.ApplyMsiHardwareScenario(hw);
                                TryApplyWindowsPowerOverlayForScenario(hw);
                            }
                        }
                        catch { }
                    });

                    return true;
                }
            }
            catch { }
        }

        TryWriteMsiScenarioRegistryDirect(scenarioId);
        int hwScenario = scenarioId == 0 ? 2 : scenarioId;
        fanController.ApplyMsiHardwareScenario(hwScenario);
        TryApplyWindowsPowerOverlayForScenario(hwScenario);
        return true;
    }

    public static void NotifyMsiCenterCoolerBoost(bool enable)
    {
        try
        {
            using var sc1 = Registry.LocalMachine.OpenSubKey(
                @"SOFTWARE\WOW6432Node\MSI\MSI Center\Component\Base Module\1_Scenario", writable: true);
            if (sc1 != null)
            {
                int curFan = ReadRegistryInt(sc1, "Fan", 0);
                if (enable && curFan != 2)
                {
                    sc1.SetValue("Fan", 2, RegistryValueKind.DWord);
                }
                else if (!enable && curFan == 2)
                {
                    sc1.SetValue("Fan", 0, RegistryValueKind.DWord);
                }
            }

            var (_, activeId, _) = ReadMsiCenterScenarioLive(0);
            if ((activeId == 1 || activeId == 5) && IsProcessRunning("MSI.CentralServer"))
            {
                using var genKey = Registry.LocalMachine.OpenSubKey(MsiGeneralSettingKeyPath, writable: true);
                if (genKey != null)
                {
                    genKey.SetValue("OverWolf", 0, RegistryValueKind.DWord);
                    genKey.Flush();
                    Thread.Sleep(25);
                    genKey.SetValue("OverWolf", enable ? 102 : 103, RegistryValueKind.DWord);
                    genKey.Flush();
                }
            }
        }
        catch { }
    }

    public static bool TryWriteMsiScenarioRegistryDirect(int scenarioId)
    {
        scenarioId = Math.Clamp(scenarioId, 0, 5);
        int effectiveMode = scenarioId == 0 ? 2 : scenarioId;
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(MsiUserScenarioKeyPath, writable: true);
            if (key != null)
            {
                key.SetValue("Intelligent", scenarioId == 0 ? 1 : 0, RegistryValueKind.DWord);
                key.SetValue("Mode", effectiveMode, RegistryValueKind.DWord);
                key.SetValue("ModeCH", 1, RegistryValueKind.DWord);
                key.SetValue("OSD", 5, RegistryValueKind.DWord);
            }

            using var genKey = Registry.LocalMachine.OpenSubKey(MsiGeneralSettingKeyPath, writable: true);
            if (genKey != null)
            {
                genKey.SetValue("ONEMSI", effectiveMode.ToString(CultureInfo.InvariantCulture), RegistryValueKind.String);
                genKey.SetValue("OverWolf", 0, RegistryValueKind.DWord);
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void TryApplyWindowsPowerOverlayForScenario(int scenarioId)
    {
        try
        {
            Guid targetOverlay = scenarioId switch
            {
                1 => GuidBestPerformance,
                4 => GuidBestEfficiency,
                _ => GuidBalancedOverlay
            };
            _ = PowerSetActiveOverlayScheme(targetOverlay);
        }
        catch { }
    }

    public static List<WindowsPowerSchemeOption> ListWindowsSchemes()
    {
        ReadWindowsSchemeName(out Guid activeGuid);
        var list = new List<WindowsPowerSchemeOption>();
        uint idx = 0;

        while (idx < 32)
        {
            Guid g = Guid.Empty;
            uint size = (uint)Marshal.SizeOf<Guid>();
            uint res = PowerEnumerate(IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 16, idx, ref g, ref size);
            if (res != 0)
                break;

            string name = ResolveSchemeFriendlyName(g);
            list.Add(new WindowsPowerSchemeOption
            {
                Guid = g.ToString(),
                Name = name,
                Active = g == activeGuid
            });
            idx++;
        }

        if (list.Count == 0)
        {
            list.Add(new WindowsPowerSchemeOption
            {
                Guid = "381b4222-f694-41f0-9685-ff5bb260df2e",
                Name = "Balanced",
                Active = true
            });
        }

        return list;
    }

    public static bool ActivateWindowsScheme(string guidStr)
    {
        if (!Guid.TryParse(guidStr, out Guid g))
            return false;
        try
        {
            return PowerSetActiveScheme(IntPtr.Zero, ref g) == 0;
        }
        catch
        {
            return false;
        }
    }

    private static string ResolveSchemeFriendlyName(Guid scheme)
    {
        if (KnownSchemes.TryGetValue(scheme, out var cleanEnglish))
        {
            return cleanEnglish;
        }

        uint size = 0;
        _ = PowerReadFriendlyName(IntPtr.Zero, ref scheme, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, ref size);
        if (size > 0 && size < 1024)
        {
            IntPtr buf = Marshal.AllocHGlobal((int)size);
            try
            {
                if (PowerReadFriendlyName(IntPtr.Zero, ref scheme, IntPtr.Zero, IntPtr.Zero, buf, ref size) == 0)
                {
                    var name = Marshal.PtrToStringUni(buf)?.Trim();
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        return name;
                    }
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buf);
            }
        }
        return scheme.ToString()[..8];
    }

    private static string ReadWindowsSchemeName(out Guid activeGuid)
    {
        activeGuid = Guid.Empty;
        IntPtr guidPtr = IntPtr.Zero;
        try
        {
            if (PowerGetActiveScheme(IntPtr.Zero, out guidPtr) == 0 && guidPtr != IntPtr.Zero)
            {
                activeGuid = Marshal.PtrToStructure<Guid>(guidPtr);
                return ResolveSchemeFriendlyName(activeGuid);
            }
        }
        catch { }
        finally
        {
            if (guidPtr != IntPtr.Zero)
            {
                _ = LocalFree(guidPtr);
            }
        }
        return "Balanced";
    }

    private static string ReadWindowsOverlayMode()
    {
        try
        {
            if (PowerGetEffectiveOverlayScheme(out Guid overlay) == 0)
            {
                if (overlay == Guid.Empty)
                    return "Balanced";
                if (overlay == GuidBestEfficiency)
                    return "Best Power Efficiency";
                if (overlay == GuidBestPerformance)
                    return "Best Performance";
                if (overlay == GuidBetterPerformance)
                    return "Better Performance";
            }
        }
        catch { }
        return "Balanced";
    }

    private static bool IsMsiAiEngineInstalled()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(MsiAiEngineKeyPath, false);
            var ver = key?.GetValue("Version")?.ToString();
            return !string.IsNullOrWhiteSpace(ver);
        }
        catch
        {
            return false;
        }
    }

    private static int ReadRegistryInt(RegistryKey key, string valueName, int fallback)
    {
        try
        {
            object? raw = key.GetValue(valueName);
            if (raw is int i)
                return i;
            if (raw != null && int.TryParse(raw.ToString()?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
            {
                return parsed;
            }
        }
        catch { }
        return fallback;
    }

    private static (string Name, int Id, bool Intelligent) ReadMsiCenterScenarioLive(byte ecShiftByte)
    {
        try
        {
            using (var genKey = Registry.LocalMachine.OpenSubKey(MsiGeneralSettingKeyPath, false))
            {
                if (genKey != null)
                {
                    int ow = ReadRegistryInt(genKey, "OverWolf", 0);
                    if (ow >= 1 && ow <= 5)
                        return (ScenarioIdToName(ow), ow, false);
                    if (ow == 61)
                        return (ScenarioIdToName(0), 0, true);
                }
            }

            string[] basePaths =
            {
                MsiUserScenarioKeyPath,
                @"SOFTWARE\MSI\MSI Center\Component\Base Module\User Scenario",
                @"SOFTWARE\WOW6432Node\MSI\One Dragon Center\Component\Base Module\User Scenario"
            };

            foreach (var subKeyPath in basePaths)
            {
                using var key = Registry.LocalMachine.OpenSubKey(subKeyPath, false);
                if (key == null)
                    continue;

                int intelligent = ReadRegistryInt(key, "Intelligent", 0);
                int mode = ReadRegistryInt(key, "Mode", -1);

                if (intelligent > 0)
                {
                    string subName = mode >= 1 && mode <= 5 ? ScenarioIdToName(mode) : "Auto";
                    return ($"MSI AI ({subName})", 0, true);
                }

                if (mode >= 1 && mode <= 5)
                {
                    return (ScenarioIdToName(mode), mode, false);
                }
            }
        }
        catch { }

        if (ecShiftByte != 0)
        {
            int ecId = ecShiftByte switch
            {
                0xC0 => 1,
                0xC1 => 2,
                0xC2 => 3,
                0xC4 => 4,
                _ => 2
            };
            return (ScenarioIdToName(ecId), ecId, false);
        }

        return ("Balanced", 2, false);
    }

    public static string ScenarioIdToName(int mode) => mode switch
    {
        0 => "MSI AI Engine",
        1 => "Extreme Performance",
        2 => "Balanced",
        3 => "Silent",
        4 => "Super Battery",
        5 => "User Custom",
        _ => "Balanced"
    };

    private static bool IsProcessRunning(string processName)
    {
        try
        {
            var procs = Process.GetProcessesByName(processName);
            bool found = procs.Length > 0;
            foreach (var p in procs)
            {
                p.Dispose();
            }
            return found;
        }
        catch
        {
            return false;
        }
    }

    public static void PopulateUniversalSystemIdentity(HardwareIdentity id)
    {
        string mfg = "";
        string model = "";
        string boardMfg = "";
        string boardProd = "";
        string biosVer = "";

        try
        {
            using var csSearcher = new ManagementObjectSearcher("SELECT Manufacturer, Model FROM Win32_ComputerSystem");
            using var col = csSearcher.Get();
            foreach (ManagementObject obj in col)
            {
                using (obj)
                {
                    mfg = (obj["Manufacturer"]?.ToString() ?? "").Trim();
                    model = (obj["Model"]?.ToString() ?? "").Trim();
                    break;
                }
            }
        }
        catch { }

        try
        {
            using var bbSearcher = new ManagementObjectSearcher("SELECT Manufacturer, Product FROM Win32_BaseBoard");
            using var col = bbSearcher.Get();
            foreach (ManagementObject obj in col)
            {
                using (obj)
                {
                    boardMfg = (obj["Manufacturer"]?.ToString() ?? "").Trim();
                    boardProd = (obj["Product"]?.ToString() ?? "").Trim();
                    break;
                }
            }
        }
        catch { }

        try
        {
            using var biosSearcher = new ManagementObjectSearcher("SELECT SMBIOSBIOSVersion FROM Win32_BIOS");
            using var col = biosSearcher.Get();
            foreach (ManagementObject obj in col)
            {
                using (obj)
                {
                    biosVer = (obj["SMBIOSBIOSVersion"]?.ToString() ?? "").Trim();
                    break;
                }
            }
        }
        catch { }

        try
        {
            using var batSearcher = new ManagementObjectSearcher("SELECT Availability FROM Win32_Battery");
            using var col = batSearcher.Get();
            int batCnt = 0;
            foreach (ManagementObject obj in col)
            {
                using (obj)
                {
                    batCnt++;
                }
            }
            id.HasBattery = batCnt > 0;
        }
        catch
        {
            id.HasBattery = false;
        }

        string combinedMfg = $"{mfg} {boardMfg}".ToUpperInvariant();
        if (combinedMfg.Contains("MICRO-STAR", StringComparison.Ordinal) || combinedMfg.Contains("MSI", StringComparison.Ordinal))
            id.VendorFamily = "MSI";
        else if (combinedMfg.Contains("LENOVO", StringComparison.Ordinal))
            id.VendorFamily = "Lenovo";
        else if (combinedMfg.Contains("ASUS", StringComparison.Ordinal))
            id.VendorFamily = "ASUS";
        else if (combinedMfg.Contains("DELL", StringComparison.Ordinal) || combinedMfg.Contains("ALIENWARE", StringComparison.Ordinal))
            id.VendorFamily = "Dell";
        else if (combinedMfg.Contains("HP", StringComparison.Ordinal) || combinedMfg.Contains("HEWLETT", StringComparison.Ordinal))
            id.VendorFamily = "HP";
        else
            id.VendorFamily = "Generic";

        id.Manufacturer = mfg;
        id.BoardModel = boardProd;
        id.BiosVersion = biosVer;
        id.IsMsiHardware = id.VendorFamily == "MSI";

        bool genericModel = string.IsNullOrWhiteSpace(model) ||
                            model.Contains("System Product Name", StringComparison.OrdinalIgnoreCase) ||
                            model.Contains("To Be Filled", StringComparison.OrdinalIgnoreCase) ||
                            model.Equals("Default string", StringComparison.OrdinalIgnoreCase);

        string displayModel = genericModel ? boardProd : model;
        if (string.IsNullOrWhiteSpace(displayModel))
        {
            displayModel = Environment.MachineName;
        }

        if (id.VendorFamily != "Generic" &&
            !displayModel.StartsWith(id.VendorFamily, StringComparison.OrdinalIgnoreCase))
        {
            displayModel = $"{id.VendorFamily} {displayModel}";
        }

        id.LaptopModel = displayModel;

        if (id.IsMsiHardware)
        {
            try
            {
                using var scenarioKey = Registry.LocalMachine.OpenSubKey(
                    @"SOFTWARE\WOW6432Node\MSI\MSI Center\Component\Base Module\Scenario", false);
                var ecRaw = scenarioKey?.GetValue("ECversion") as string ?? "";
                if (!string.IsNullOrWhiteSpace(ecRaw))
                {
                    id.EcVersion = ecRaw.Length >= 12 ? ecRaw[..12] : ecRaw;
                }
            }
            catch { }
        }
    }
}
