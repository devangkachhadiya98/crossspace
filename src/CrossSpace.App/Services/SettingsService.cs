using System.Text.Json;
using Microsoft.Win32;

namespace CrossSpace.App.Services;

public sealed class SettingsService
{
    private readonly CrossSpacePaths _paths;
    private readonly string _exePath;
    private readonly object _lock = new();
    private const string RunRegistryKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "CrossSpace";

    public AppSettings Current { get; private set; } = new();
    public event Action<AppSettings>? SettingsChanged;

    public SettingsService(CrossSpacePaths paths, string exePath)
    {
        _paths = paths;
        _paths.EnsureDirectories();
        _exePath = exePath;
        Load();
    }

    public void Load()
    {
        lock (_lock)
        {
            try
            {
                if (File.Exists(_paths.SettingsPath))
                {
                    var json = File.ReadAllText(_paths.SettingsPath);
                    var parsed = JsonSerializer.Deserialize<AppSettings>(json, new JsonSerializerOptions
                    {
                        PropertyNameCaseInsensitive = true
                    });
                    Current = SettingsNormalizer.Normalize(parsed);
                }
                else
                {
                    Current = SettingsNormalizer.Normalize(new AppSettings());
                    SaveInternal();
                }

                if (!_paths.IsPortableMode)
                {
                    Current.StartWithWindows = IsRegisteredInStartup();
                }
            }
            catch
            {
                Current = new AppSettings();
            }
        }
    }

    public AppSettings Update(AppSettings updated)
    {
        lock (_lock)
        {
            Current = SettingsNormalizer.Normalize(updated);
            if (!_paths.IsPortableMode)
            {
                ApplyStartupRegistration(Current.StartWithWindows);
                Current.StartWithWindows = IsRegisteredInStartup();
            }
            SaveInternal();
        }
        SettingsChanged?.Invoke(Current);
        return Current;
    }

    private void SaveInternal()
    {
        var tmp = _paths.SettingsPath + ".tmp";
        var json = JsonSerializer.Serialize(Current, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(tmp, json);
        File.Move(tmp, _paths.SettingsPath, true);
    }

    private static bool IsRegisteredInStartup()
    {
        if (AdminTaskScheduler.IsAutostartRegistered())
        {
            return true;
        }

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunRegistryKey, false);
            var val = key?.GetValue(RunValueName) as string;
            return !string.IsNullOrWhiteSpace(val);
        }
        catch
        {
            return false;
        }
    }

    private void ApplyStartupRegistration(bool enable)
    {
        string workDir = Path.GetDirectoryName(_exePath) ?? AppContext.BaseDirectory;
        if (AdminTaskScheduler.IsProcessElevated())
        {
            AdminTaskScheduler.EnsureTasksInstalledWhenAdmin(_exePath, workDir, enable);
            return;
        }

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunRegistryKey, true);
            if (key == null)
                return;

            if (enable)
            {
                key.SetValue(RunValueName, $"\"{_exePath}\" --minimized");
            }
            else
            {
                key.DeleteValue(RunValueName, false);
            }
        }
        catch { }
    }
}
