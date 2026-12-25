namespace CrossSpace.Core.Configuration;

/// <summary>
/// Resolves writable user-data, database, logs, exports, and WebView2 cache paths.
/// Defaults to %LOCALAPPDATA%\CrossSpace so per-machine Program Files installs remain standard-user safe.
/// </summary>
public sealed class CrossSpacePaths
{
    public string RootDir
    {
        get;
    }
    public string DataDir
    {
        get;
    }
    public string DatabasePath
    {
        get;
    }
    public string SettingsPath
    {
        get;
    }
    public string LogsDir
    {
        get;
    }
    public string ExportsDir
    {
        get;
    }
    public string WebView2CacheDir
    {
        get;
    }
    public bool IsPortableMode
    {
        get;
    }

    private CrossSpacePaths(string rootDir, bool isPortable)
    {
        RootDir = Path.GetFullPath(rootDir);
        IsPortableMode = isPortable;
        DataDir = Path.Combine(RootDir, "data");
        DatabasePath = Path.Combine(DataDir, "telemetry.db");
        SettingsPath = Path.Combine(DataDir, "settings.json");
        LogsDir = Path.Combine(RootDir, "logs");
        ExportsDir = Path.Combine(RootDir, "exports");
        WebView2CacheDir = Path.Combine(DataDir, "webview2_cache");
    }

    public static CrossSpacePaths Resolve(
        string appBaseDir,
        string? cliDataDir = null,
        string? localAppDataOverride = null)
    {
        if (!string.IsNullOrWhiteSpace(cliDataDir))
        {
            return new CrossSpacePaths(cliDataDir.Trim(), isPortable: true);
        }

        string normalizedBase = string.IsNullOrWhiteSpace(appBaseDir)
            ? AppContext.BaseDirectory
            : Path.GetFullPath(appBaseDir.Trim());

        if (File.Exists(Path.Combine(normalizedBase, "portable.flag")))
        {
            return new CrossSpacePaths(Path.Combine(normalizedBase, "portable-data"), isPortable: true);
        }

        string localAppData = !string.IsNullOrWhiteSpace(localAppDataOverride)
            ? localAppDataOverride.Trim()
            : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        if (string.IsNullOrWhiteSpace(localAppData))
        {
            string rawUser = Environment.UserName ?? "user";
            string safeUser = string.Concat(rawUser.Where(c => char.IsLetterOrDigit(c) || c is '_' or '-'));
            if (string.IsNullOrEmpty(safeUser))
            {
                safeUser = "user";
            }

            return new CrossSpacePaths(Path.Combine(Path.GetTempPath(), $"CrossSpace-{safeUser}"), isPortable: false);
        }

        return new CrossSpacePaths(Path.Combine(localAppData, "CrossSpace"), isPortable: false);
    }

    public void EnsureDirectories()
    {
        Directory.CreateDirectory(RootDir);
        Directory.CreateDirectory(DataDir);
        Directory.CreateDirectory(LogsDir);
        Directory.CreateDirectory(ExportsDir);
        Directory.CreateDirectory(WebView2CacheDir);
    }
}
