using System.Diagnostics;
using System.Security;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;

namespace CrossSpace.App.Services;

/// <summary>
/// Manages Windows Task Scheduler entries (RunLevel = HighestAvailable, InteractiveToken)
/// so CrossSpace can optionally start at Windows sign-in and relaunch cleanly without repeated UAC prompts
/// once the user explicitly grants elevation.
/// </summary>
public static class AdminTaskScheduler
{
    public const string AutostartTaskName = "CrossSpace_Autostart";
    public const string LauncherTaskName = "CrossSpace_Launcher";

    private const string RunRegistryKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public static bool IsProcessElevated()
    {
        try
        {
            using var wi = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(wi).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    public static bool IsAutostartRegistered() => IsTaskRegistered(AutostartTaskName);

    public static bool IsLauncherRegisteredForPath(string exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath))
            return false;
        try
        {
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = "schtasks.exe",
                Arguments = $"/Query /TN \"{LauncherTaskName}\" /XML",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            if (p == null)
                return false;
            string xml = p.StandardOutput.ReadToEnd();
            p.WaitForExit(3500);
            if (p.ExitCode != 0 || string.IsNullOrWhiteSpace(xml))
                return false;
            string escaped = SecurityElement.Escape(exePath.Trim()) ?? exePath.Trim();
            return xml.Contains(escaped, StringComparison.OrdinalIgnoreCase)
                || xml.Contains(exePath.Trim(), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public static bool IsTaskRegistered(string taskName)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = "schtasks.exe",
                Arguments = $"/Query /TN \"{taskName}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            if (p == null)
                return false;
            p.WaitForExit(3500);
            return p.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    public static bool TryLaunchViaScheduledTask()
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = "schtasks.exe",
                Arguments = $"/Run /TN \"{LauncherTaskName}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            if (p == null)
                return false;
            p.WaitForExit(4000);
            return p.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    public static void RemoveRunRegistryValue()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunRegistryKey, true);
            key?.DeleteValue("CrossSpace", false);
        }
        catch { }
    }

    public static bool EnsureTasksInstalledWhenAdmin(string exePath, string workingDir, bool enableAutostart)
    {
        if (!IsProcessElevated() || string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
        {
            return false;
        }

        RemoveRunRegistryValue();

        string userSid = "";
        try
        {
            using var wi = WindowsIdentity.GetCurrent();
            userSid = wi.User?.Value ?? "";
        }
        catch { }

        if (string.IsNullOrWhiteSpace(userSid))
        {
            userSid = $"{Environment.UserDomainName}\\{Environment.UserName}";
        }

        bool launcherOk = RegisterXmlTask(
            LauncherTaskName,
            BuildTaskXml(userSid, exePath, "--from-task", workingDir, logonTrigger: false));

        bool autostartOk = true;
        if (enableAutostart)
        {
            autostartOk = RegisterXmlTask(
                AutostartTaskName,
                BuildTaskXml(userSid, exePath, "--minimized --from-task", workingDir, logonTrigger: true));
        }
        else
        {
            DeleteTask(AutostartTaskName);
        }

        return launcherOk && autostartOk;
    }

    public static void DeleteTask(string taskName)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = "schtasks.exe",
                Arguments = $"/Delete /TN \"{taskName}\" /F",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            p?.WaitForExit(3500);
        }
        catch { }
    }

    private static bool RegisterXmlTask(string taskName, string xmlContent)
    {
        string tmpXml = Path.Combine(Path.GetTempPath(), $"{taskName}_{Guid.NewGuid():N}.xml");
        try
        {
            File.WriteAllText(tmpXml, xmlContent, Encoding.Unicode);
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = "schtasks.exe",
                Arguments = $"/Create /TN \"{taskName}\" /XML \"{tmpXml}\" /F",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            if (p == null)
                return false;
            p.WaitForExit(5000);
            return p.ExitCode == 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            try
            {
                if (File.Exists(tmpXml))
                    File.Delete(tmpXml);
            }
            catch { }
        }
    }

    private static string BuildTaskXml(string userSidOrName, string exePath, string arguments, string workingDir, bool logonTrigger)
    {
        string escUser = SecurityElement.Escape(userSidOrName) ?? "";
        string escExe = SecurityElement.Escape(exePath) ?? "";
        string escArgs = SecurityElement.Escape(arguments) ?? "";
        string escDir = SecurityElement.Escape(workingDir) ?? "";
        string multiPolicy = logonTrigger ? "IgnoreNew" : "Parallel";

        string triggersXml = logonTrigger
            ? $"""
              <Triggers>
                <LogonTrigger>
                  <Enabled>true</Enabled>
                  <UserId>{escUser}</UserId>
                  <Delay>PT2S</Delay>
                </LogonTrigger>
              </Triggers>
              """
            : "<Triggers />";

        return $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo>
                <Description>CrossSpace Hardware Telemetry &amp; Thermal Suite</Description>
              </RegistrationInfo>
              {triggersXml}
              <Principals>
                <Principal id="Author">
                  <UserId>{escUser}</UserId>
                  <LogonType>InteractiveToken</LogonType>
                  <RunLevel>HighestAvailable</RunLevel>
                </Principal>
              </Principals>
              <Settings>
                <MultipleInstancesPolicy>{multiPolicy}</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <AllowHardTerminate>true</AllowHardTerminate>
                <StartWhenAvailable>true</StartWhenAvailable>
                <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
                <IdleSettings>
                  <StopOnIdleEnd>false</StopOnIdleEnd>
                  <RestartOnIdle>false</RestartOnIdle>
                </IdleSettings>
                <AllowStartOnDemand>true</AllowStartOnDemand>
                <Enabled>true</Enabled>
                <Hidden>false</Hidden>
                <RunOnlyIfIdle>false</RunOnlyIfIdle>
                <WakeToRun>false</WakeToRun>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                <Priority>4</Priority>
              </Settings>
              <Actions Context="Author">
                <Exec>
                  <Command>{escExe}</Command>
                  <Arguments>{escArgs}</Arguments>
                  <WorkingDirectory>{escDir}</WorkingDirectory>
                </Exec>
              </Actions>
            </Task>
            """;
    }
}
