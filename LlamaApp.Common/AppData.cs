namespace LlamaApp.Common;

/// <summary>
/// The app's per-user data root: <c>%LOCALAPPDATA%\Llama</c>. Settings, logs,
/// and the managed-server PID file all live under it. Builds from before the
/// "LlamaApp" → "Llama" rename used <c>%LOCALAPPDATA%\LlamaApp</c>;
/// <see cref="MigrateLegacyFolder"/> moves that folder over on first launch
/// so existing settings and logs survive the rename.
/// </summary>
public static class AppData
{
    private static string? _assemblyRootForTests;
    private static string? _rootOverrideForTests;

    private static readonly string ProductionRoot = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Llama");

    /// <summary>Root folder for all per-user app data (<c>%LOCALAPPDATA%\Llama</c>).</summary>
    public static string Root => _rootOverrideForTests ?? _assemblyRootForTests ?? ProductionRoot;

    /// <summary>Baseline per-run test root; nested scopes override on top.</summary>
    internal static void SetAssemblyRootForTests(string? root) => _assemblyRootForTests = root;

    /// <summary>Directs app data reads/writes to an isolated folder in tests.</summary>
    internal static void SetRootOverrideForTests(string? root)
    {
        _rootOverrideForTests = root;
        if (_assemblyRootForTests is not null)
            Log.RelocateToAppDataRootForTests();
    }

    private static readonly string LegacyRoot = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "LlamaApp");

    /// <summary>
    /// Moves the pre-rename <c>LlamaApp</c> data folder to <see cref="Root"/>
    /// when the new folder doesn't exist yet. Best-effort and idempotent —
    /// call once at startup, before anything touches settings or logs.
    /// </summary>
    public static void MigrateLegacyFolder()
    {
        try
        {
            if (!Directory.Exists(Root) && Directory.Exists(LegacyRoot))
                Directory.Move(LegacyRoot, Root);
        }
        catch { /* best-effort — worst case the app starts with fresh settings */ }
    }
}
