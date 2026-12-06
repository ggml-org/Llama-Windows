using System.Text.Json;
using LlamaApp.Common;
using Xunit;

namespace LlamaApp.Tests;

internal sealed class RealFolderSnapshot
{
    private readonly bool _existed;
    private readonly Dictionary<string, DateTime> _writeUtc;

    private RealFolderSnapshot(bool existed, Dictionary<string, DateTime> writeUtc)
    {
        _existed = existed;
        _writeUtc = writeUtc;
    }

    public static RealFolderSnapshot Capture(string dir)
    {
        if (!Directory.Exists(dir))
            return new RealFolderSnapshot(false, new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase));

        var map = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            map[file] = File.GetLastWriteTimeUtc(file);
        return new RealFolderSnapshot(true, map);
    }

    public void AssertUnchanged(string dir)
    {
        if (!_existed)
        {
            Assert.False(Directory.Exists(dir));
            return;
        }

        Assert.True(Directory.Exists(dir));
        var now = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            now[file] = File.GetLastWriteTimeUtc(file);

        Assert.Equal(
            _writeUtc.Keys.OrderBy(static x => x, StringComparer.OrdinalIgnoreCase).ToArray(),
            now.Keys.OrderBy(static x => x, StringComparer.OrdinalIgnoreCase).ToArray());
        foreach (var (path, wasUtc) in _writeUtc)
            Assert.Equal(wasUtc, now[path]);
    }
}

internal sealed class IsolatedSettingsScope : IDisposable
{
    private readonly RealFolderSnapshot _realAppDataSnapshot;
    private readonly RealFolderSnapshot _realLlamaSnapshot;
    private readonly string _realAppDataDir;
    private readonly string _realLlamaDir;

    public string AppDataDir { get; }

    public string? MigrationOverridesPath { get; }

    private IsolatedSettingsScope(bool enableMigrationTarget)
    {
        _realAppDataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Llama");
        _realLlamaDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".llama");
        _realAppDataSnapshot = RealFolderSnapshot.Capture(_realAppDataDir);
        _realLlamaSnapshot = RealFolderSnapshot.Capture(_realLlamaDir);

        AppDataDir = Path.Combine(Path.GetTempPath(), "llama-settings-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(AppDataDir);
        AppData.SetRootOverrideForTests(AppDataDir);
        Settings.ResetCurrentForTests();

        if (enableMigrationTarget)
        {
            var llamaDir = Path.Combine(AppDataDir, ".llama");
            Directory.CreateDirectory(llamaDir);
            MigrationOverridesPath = Path.Combine(llamaDir, Llama.UserModelOverrides.FileName);
            Settings.MigrationOverridesTargetForTests = new Llama.UserModelOverrides(MigrationOverridesPath);
        }
    }

    public static IsolatedSettingsScope Enter() => new(enableMigrationTarget: false);

    public static IsolatedSettingsScope EnterWithMigrationTarget() => new(enableMigrationTarget: true);

    public void AssertRootIsIsolated()
    {
        Assert.Equal(AppDataDir, AppData.Root);
        var expectedSettings = Path.Combine(AppDataDir, "settings.json");
        Assert.Equal(expectedSettings, Path.Combine(AppData.Root, "settings.json"));
    }

    public void AssertRealUserPathsUnchanged()
    {
        _realAppDataSnapshot.AssertUnchanged(_realAppDataDir);
        _realLlamaSnapshot.AssertUnchanged(_realLlamaDir);
    }

    public void Dispose()
    {
        Settings.MigrationOverridesTargetForTests = null;
        AppData.SetRootOverrideForTests(null);
        Settings.ResetCurrentForTests();
        try { Directory.Delete(AppDataDir, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        AssertRealUserPathsUnchanged();
    }
}

public sealed class SettingsStorageIsolationTests
{
    [Fact]
    public void NewSettings_DoesNotLoadSingletonOrTouchRealUserPaths()
    {
        using var scope = IsolatedSettingsScope.Enter();
        Settings.ResetCurrentForTests();
        var singletonBefore = GetSettingsCurrentField();

        var instance = new Settings { ServerPort = 12_345 };

        Assert.Same(singletonBefore, GetSettingsCurrentField());
        Assert.Equal(12_345, instance.ServerPort);
        scope.AssertRootIsIsolated();
        scope.AssertRealUserPathsUnchanged();
    }

    [Fact]
    public void Current_LoadsFromIsolatedAppDataRoot()
    {
        using var scope = IsolatedSettingsScope.Enter();
        var settingsPath = Path.Combine(scope.AppDataDir, "settings.json");
        File.WriteAllText(settingsPath, """{"ServerPort":7711,"AutoRestartServer":true}""");
        Settings.ResetCurrentForTests();

        var loaded = Settings.Current;

        Assert.Equal(7711, loaded.ServerPort);
        Assert.True(loaded.AutoRestartServer);
        scope.AssertRootIsIsolated();
        scope.AssertRealUserPathsUnchanged();
    }

    [Fact]
    public void Save_WritesOnlyUnderIsolatedAppDataRoot()
    {
        using var scope = IsolatedSettingsScope.Enter();
        var s = new Settings { ServerPort = 8811 };
        Assert.True(s.Save());

        Assert.True(File.Exists(Path.Combine(scope.AppDataDir, "settings.json")));
        scope.AssertRootIsIsolated();
        scope.AssertRealUserPathsUnchanged();
    }

    private static Settings? GetSettingsCurrentField()
    {
        var field = typeof(Settings).GetField(
            "_current",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
        return (Settings?)field?.GetValue(null);
    }
}