using System.Text.Json;
using Microsoft.Win32;

namespace CrossSpace.App.Services;

public sealed class SettingsService
{
    private static readonly JsonSerializerOptions ReadOpts = new() { PropertyNameCaseInsensitive = true };
    private static readonly JsonSerializerOptions WriteOpts = new() { WriteIndented = true };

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

    public AppSettings GetSnapshot()
    {
        lock (_lock)
        {
            return SettingsNormalizer.Clone(Current);
        }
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
                    var parsed = JsonSerializer.Deserialize<AppSettings>(json, ReadOpts);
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

    public AppSettings Update(Action<AppSettings> mutate)
    {
        AppSettings snapshot;
        lock (_lock)
        {
            var copy = SettingsNormalizer.Clone(Current);
            mutate(copy);
            snapshot = ApplyNormalizedUpdateLocked(copy);
        }
        SettingsChanged?.Invoke(SettingsNormalizer.Clone(snapshot));
        return snapshot;
    }

    public AppSettings Update(AppSettings updated)
    {
        AppSettings snapshot;
        lock (_lock)
        {
            snapshot = ApplyNormalizedUpdateLocked(SettingsNormalizer.Clone(updated));
        }
        SettingsChanged?.Invoke(SettingsNormalizer.Clone(snapshot));
        return snapshot;
    }

    private AppSettings ApplyNormalizedUpdateLocked(AppSettings candidate)
    {
        bool prevStartWithWin = Current.StartWithWindows;
        Current = SettingsNormalizer.Normalize(candidate);
        if (!_paths.IsPortableMode && Current.StartWithWindows != prevStartWithWin)
        {
            ApplyStartupRegistration(Current.StartWithWindows);
            Current.StartWithWindows = IsRegisteredInStartup();
        }
        SaveInternal();
        return SettingsNormalizer.Clone(Current);
    }

    private void SaveInternal()
    {
        var tmp = _paths.SettingsPath + ".tmp";
        var json = JsonSerializer.Serialize(Current, WriteOpts);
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
