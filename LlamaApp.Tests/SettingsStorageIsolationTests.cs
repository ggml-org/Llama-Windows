using LlamaApp.Common;
using LlamaApp.TestSupport;
using Xunit;

namespace LlamaApp.Tests;

/// <summary>Serializes tests that swap the process-wide <see cref="AppData"/> override.</summary>
public sealed class SettingsStorageIsolationGate;

[CollectionDefinition(nameof(SettingsStorageIsolationCollection), DisableParallelization = true)]
public sealed class SettingsStorageIsolationCollection : ICollectionFixture<SettingsStorageIsolationGate>;

internal sealed class RealUserDataSnapshot
{
    private readonly bool _appDataExisted;
    private readonly bool _llamaExisted;
    private readonly Dictionary<string, DateTime> _writeUtc;

    private RealUserDataSnapshot(
        bool appDataExisted,
        bool llamaExisted,
        Dictionary<string, DateTime> writeUtc)
    {
        _appDataExisted = appDataExisted;
        _llamaExisted = llamaExisted;
        _writeUtc = writeUtc;
    }

    public static RealUserDataSnapshot Capture(string appDataDir, string llamaDir)
    {
        var map = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        TrackTree(appDataDir, map, excludeLogsDirectory: true);
        TrackTree(llamaDir, map, excludeLogsDirectory: false);
        return new RealUserDataSnapshot(
            Directory.Exists(appDataDir),
            Directory.Exists(llamaDir),
            map);
    }

    private static void TrackTree(
        string dir,
        Dictionary<string, DateTime> map,
        bool excludeLogsDirectory)
    {
        if (!Directory.Exists(dir)) return;
        foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
        {
            if (excludeLogsDirectory && IsUnderSubdir(file, dir, "logs")) continue;
            map[file] = File.GetLastWriteTimeUtc(file);
        }
    }

    private static bool IsUnderSubdir(string file, string root, string subdirName)
    {
        var sub = Path.Combine(root, subdirName);
        return file.StartsWith(sub + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
               || file.StartsWith(sub + Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    public void AssertUnchanged(string appDataDir, string llamaDir)
    {
        if (!_appDataExisted)
            Assert.False(Directory.Exists(appDataDir));
        if (!_llamaExisted)
            Assert.False(Directory.Exists(llamaDir));

        var now = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        if (Directory.Exists(appDataDir))
            TrackTree(appDataDir, now, excludeLogsDirectory: true);
        if (Directory.Exists(llamaDir))
            TrackTree(llamaDir, now, excludeLogsDirectory: false);

        Assert.Equal(
            _writeUtc.Keys.OrderBy(static x => x, StringComparer.OrdinalIgnoreCase).ToArray(),
            now.Keys.OrderBy(static x => x, StringComparer.OrdinalIgnoreCase).ToArray());
        foreach (var (path, wasUtc) in _writeUtc)
            Assert.Equal(wasUtc, now[path]);
    }
}

internal sealed class IsolatedSettingsScope : IDisposable
{
    private readonly RealUserDataSnapshot _realSnapshot;
    private readonly string _realAppDataDir;
    private readonly string _realLlamaDir;
    private readonly long _scopedLogLengthBefore;

    public string AppDataDir { get; }

    public IsolatedSettingsScope()
    {
        TestAppDataEnvironment.EnsureInitialized();
        _realAppDataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Llama");
        _realLlamaDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".llama");
        _realSnapshot = RealUserDataSnapshot.Capture(_realAppDataDir, _realLlamaDir);

        AppDataDir = TestAppDataEnvironment.CreateScopedDirectory("settings-scopes");
        AppData.SetRootOverrideForTests(AppDataDir);
        Settings.ResetCurrentForTests();

        var scopedLog = TodayLogPath(Log.LogDirectory);
        _scopedLogLengthBefore = File.Exists(scopedLog) ? new FileInfo(scopedLog).Length : 0;
    }

    public void AssertRootIsIsolated()
    {
        Assert.Equal(TestPathIsolation.Normalize(AppDataDir), TestPathIsolation.Normalize(AppData.Root));
        Assert.Equal(
            TestPathIsolation.Normalize(Path.Combine(AppDataDir, "settings.json")),
            TestPathIsolation.Normalize(Path.Combine(AppData.Root, "settings.json")));
        Assert.True(TestPathIsolation.IsPathUnderDirectory(TestAppDataEnvironment.AssemblyRoot!, AppDataDir));
        TestPathIsolation.AssertNotUnderProductionUserFolders(AppDataDir, _realAppDataDir, _realLlamaDir);
    }

    public void AssertRealUserPathsUnchanged() =>
        _realSnapshot.AssertUnchanged(_realAppDataDir, _realLlamaDir);

    public void AssertLoggingUsedScopedDirectory()
    {
        Log.Info("settings storage isolation probe");
        var scopedLog = TodayLogPath(Log.LogDirectory);
        Assert.True(TestPathIsolation.IsPathUnderDirectory(AppDataDir, Log.LogDirectory));
        Assert.True(File.Exists(scopedLog));
        Assert.True(new FileInfo(scopedLog).Length > _scopedLogLengthBefore);
    }

    private static string TodayLogPath(string logDir)
        => Path.Combine(logDir, $"Llama-{DateTime.Now:yyyyMMdd}.log");

    public void Dispose()
    {
        AppData.SetRootOverrideForTests(null);
        Settings.ResetCurrentForTests();
        try { Directory.Delete(AppDataDir, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        AssertRealUserPathsUnchanged();
    }
}

[Collection(nameof(SettingsStorageIsolationCollection))]
public sealed class SettingsStorageIsolationTests
{
    [Fact]
    public void NewSettings_DoesNotLoadSingletonOrTouchRealUserPaths()
    {
        using var scope = new IsolatedSettingsScope();
        Settings.ResetCurrentForTests();
        var singletonBefore = GetSettingsCurrentField();

        var instance = new Settings { ServerPort = 12_345 };

        Assert.Same(singletonBefore, GetSettingsCurrentField());
        Assert.Equal(12_345, instance.ServerPort);
        scope.AssertRootIsIsolated();
        scope.AssertLoggingUsedScopedDirectory();
        scope.AssertRealUserPathsUnchanged();
    }

    [Fact]
    public void Current_LoadsFromIsolatedAppDataRoot()
    {
        using var scope = new IsolatedSettingsScope();
        var settingsPath = Path.Combine(scope.AppDataDir, "settings.json");
        File.WriteAllText(settingsPath, """{"ServerPort":7711,"AutoRestartServer":true}""");
        Settings.ResetCurrentForTests();

        var loaded = Settings.Current;

        Assert.Equal(7711, loaded.ServerPort);
        Assert.True(loaded.AutoRestartServer);
        scope.AssertRootIsIsolated();
        scope.AssertLoggingUsedScopedDirectory();
        scope.AssertRealUserPathsUnchanged();
    }

    [Fact]
    public void Save_WritesOnlyUnderIsolatedAppDataRoot()
    {
        using var scope = new IsolatedSettingsScope();
        var s = new Settings { ServerPort = 8811 };
        Assert.True(s.Save());

        Assert.True(File.Exists(Path.Combine(scope.AppDataDir, "settings.json")));
        scope.AssertRootIsIsolated();
        scope.AssertLoggingUsedScopedDirectory();
        scope.AssertRealUserPathsUnchanged();
    }

<<<<<<< HEAD
=======
    [Fact]
    public void Load_MigratesLegacyServeArguments_OnlyToIsolatedOverridesFile()
    {
        using var scope = IsolatedSettingsScope.EnterWithMigrationTarget();
        var modelId = "org/repo-Q4_K_M.gguf";
        var settingsPath = Path.Combine(scope.AppDataDir, "settings.json");
        var legacyJson = JsonSerializer.Serialize(new
        {
            ModelServeArguments = new Dictionary<string, string> { [modelId] = "--jinja" },
        });
        File.WriteAllText(settingsPath, legacyJson);
        Settings.ResetCurrentForTests();

        _ = Settings.Current;

        Assert.NotNull(scope.MigrationOverridesPath);
        Assert.True(File.Exists(scope.MigrationOverridesPath));
        var ini = File.ReadAllText(scope.MigrationOverridesPath);
        Assert.Contains("jinja", ini, StringComparison.Ordinal);
        scope.AssertRootIsIsolated();
        scope.AssertLoggingUsedScopedDirectory();
        scope.AssertRealUserPathsUnchanged();
    }

>>>>>>> 0458d52 (Nest settings test scopes under assembly root; move test env to TestSupport)
    private static Settings? GetSettingsCurrentField()
    {
        var field = typeof(Settings).GetField(
            "_current",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
        return (Settings?)field?.GetValue(null);
    }
}