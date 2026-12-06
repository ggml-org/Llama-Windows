using LlamaApp.Common;
using Xunit;

namespace LlamaApp.Tests;

/// <summary>
/// One isolated app-data root for the whole collection so <see cref="Settings"/>
/// never reads or writes the real per-user folders during these tests.
/// </summary>
public sealed class SettingsTestIsolation : IDisposable
{
    public string AppDataDir { get; }

    private readonly string _realAppDataDir;
    private readonly string _realLlamaDir;
    private readonly string? _realAppDataMarker;
    private readonly string? _realLlamaMarker;

    public SettingsTestIsolation()
    {
        AppDataDir = Path.Combine(Path.GetTempPath(), "llama-settings-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(AppDataDir);
        AppData.SetRootOverrideForTests(AppDataDir);
        Settings.ResetCurrentForTests();

        _realAppDataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Llama");
        _realLlamaDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".llama");
        _realAppDataMarker = TouchMarkerIfParentExists(_realAppDataDir);
        _realLlamaMarker = TouchMarkerIfParentExists(_realLlamaDir);
    }

    public void Dispose()
    {
        AppData.SetRootOverrideForTests(null);
        Settings.ResetCurrentForTests();
        try { Directory.Delete(AppDataDir, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public void AssertRealAppDataUntouched() => AssertMarkerUnchanged(_realAppDataDir, _realAppDataMarker);

    public void AssertRealLlamaUntouched() => AssertMarkerUnchanged(_realLlamaDir, _realLlamaMarker);

    private static string? TouchMarkerIfParentExists(string dir)
    {
        var parent = Path.GetDirectoryName(dir);
        if (parent is null || !Directory.Exists(parent)) return null;
        Directory.CreateDirectory(dir);
        var marker = Path.Combine(dir, ".cursor-agent-settings-test-marker");
        File.WriteAllText(marker, DateTime.UtcNow.Ticks.ToString());
        return marker;
    }

    private static void AssertMarkerUnchanged(string dir, string? markerPath)
    {
        if (markerPath is null) return;
        Assert.True(File.Exists(markerPath), $"expected marker under {dir}");
    }
}

[CollectionDefinition(nameof(SettingsTestCollection))]
public sealed class SettingsTestCollection : ICollectionFixture<SettingsTestIsolation>;

/// <summary>
/// Proves settings load/save never touch the real per-user folders when tests
/// run with an isolated <see cref="AppData.Root"/>.
/// </summary>
[Collection(nameof(SettingsTestCollection))]
public sealed class SettingsStorageIsolationTests(SettingsTestIsolation isolation)
{
    private readonly SettingsTestIsolation _isolation = isolation;

    [Fact]
    public void NewSettings_DoesNotTouchCurrentSingletonOrRealAppData()
    {
        Settings.ResetCurrentForTests();
        var singletonBefore = GetSettingsCurrentField();

        var instance = new Settings { ServerPort = 12_345 };

        Assert.Same(singletonBefore, GetSettingsCurrentField());
        Assert.Equal(12_345, instance.ServerPort);
        Assert.False(File.Exists(Path.Combine(_isolation.AppDataDir, "settings.json")));
        _isolation.AssertRealAppDataUntouched();
        _isolation.AssertRealLlamaUntouched();
    }

    [Fact]
    public void Current_LoadsFromIsolatedAppDataRoot()
    {
        var settingsPath = Path.Combine(_isolation.AppDataDir, "settings.json");
        File.WriteAllText(settingsPath, """{"ServerPort":7711,"AutoRestartServer":true}""");
        Settings.ResetCurrentForTests();

        var loaded = Settings.Current;

        Assert.Equal(7711, loaded.ServerPort);
        Assert.True(loaded.AutoRestartServer);
        _isolation.AssertRealAppDataUntouched();
    }

    [Fact]
    public void Save_WritesOnlyUnderIsolatedAppDataRoot()
    {
        var s = new Settings { ServerPort = 8811 };
        Assert.True(s.Save());

        Assert.True(File.Exists(Path.Combine(_isolation.AppDataDir, "settings.json")));
        _isolation.AssertRealAppDataUntouched();
        _isolation.AssertRealLlamaUntouched();
    }

    private static Settings? GetSettingsCurrentField()
    {
        var field = typeof(Settings).GetField(
            "_current",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
        return (Settings?)field?.GetValue(null);
    }
}