using CrossSpace.Core.Configuration;
using Xunit;

namespace CrossSpace.Tests;

public sealed class CrossSpacePathsTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"cs-paths-{Guid.NewGuid():N}");

    [Fact]
    public void UsesExplicitCliDataDirWhenProvided()
    {
        string cliDir = Path.Combine(_tempRoot, "custom-cli");
        var paths = CrossSpacePaths.Resolve(_tempRoot, cliDataDir: cliDir);

        Assert.True(paths.IsPortableMode);
        Assert.Equal(Path.GetFullPath(cliDir), paths.RootDir);
        Assert.Equal(Path.Combine(Path.GetFullPath(cliDir), "data", "telemetry.db"), paths.DatabasePath);
        Assert.Equal(Path.Combine(Path.GetFullPath(cliDir), "exports"), paths.ExportsDir);
    }

    [Fact]
    public void UsesPortableSubdirWhenPortableFlagExists()
    {
        string appDir = Path.Combine(_tempRoot, "app");
        Directory.CreateDirectory(appDir);
        File.WriteAllText(Path.Combine(appDir, "portable.flag"), "");

        var paths = CrossSpacePaths.Resolve(appDir, cliDataDir: null, localAppDataOverride: Path.Combine(_tempRoot, "local"));

        Assert.True(paths.IsPortableMode);
        Assert.Equal(Path.Combine(appDir, "portable-data"), paths.RootDir);
    }

    [Fact]
    public void DefaultsToLocalAppDataCrossSpaceFolder()
    {
        string appDir = Path.Combine(_tempRoot, "program-files");
        string localApp = Path.Combine(_tempRoot, "local-app-data");
        Directory.CreateDirectory(appDir);

        var paths = CrossSpacePaths.Resolve(appDir, cliDataDir: null, localAppDataOverride: localApp);

        Assert.False(paths.IsPortableMode);
        Assert.Equal(Path.Combine(localApp, "CrossSpace"), paths.RootDir);
        paths.EnsureDirectories();
        Assert.True(Directory.Exists(paths.DataDir));
        Assert.True(Directory.Exists(paths.LogsDir));
        Assert.True(Directory.Exists(paths.ExportsDir));
        Assert.True(Directory.Exists(paths.WebView2CacheDir));
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, true);
        }
        catch { }
    }
}
