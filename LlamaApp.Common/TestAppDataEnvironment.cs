namespace LlamaApp.Common;

/// <summary>
/// Redirects <see cref="AppData.Root"/> and <see cref="Log.LogDirectory"/> away
/// from the real per-user folder for the duration of a test-host process.
/// Activated from each test assembly's module initializer.
/// </summary>
internal static class TestAppDataEnvironment
{
    private static int _initialized;

    internal static bool IsActive => Volatile.Read(ref _initialized) != 0;

    internal static string? AssemblyRoot { get; private set; }

    internal static void EnsureInitialized()
    {
        if (Interlocked.CompareExchange(ref _initialized, 1, 0) != 0)
            return;

        AssemblyRoot = Path.Combine(
            Path.GetTempPath(),
            "llama-test-run-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(AssemblyRoot);
        AppData.SetAssemblyRootForTests(AssemblyRoot);
        Log.RelocateToAppDataRootForTests();

        AppDomain.CurrentDomain.ProcessExit += static (_, _) => Shutdown();
    }

    internal static void Shutdown()
    {
        if (Interlocked.Exchange(ref _initialized, 0) == 0)
            return;

        AppData.SetAssemblyRootForTests(null);
        AppData.SetRootOverrideForTests(null);
        Log.ResetDirectoryForTests();
        var root = AssemblyRoot;
        AssemblyRoot = null;
        if (root is null) return;
        try { Directory.Delete(root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}