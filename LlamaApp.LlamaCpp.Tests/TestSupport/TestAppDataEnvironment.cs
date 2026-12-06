using LlamaApp.Common;

namespace LlamaApp.TestSupport;

/// <summary>
/// Redirects <see cref="AppData.Root"/> and logs for a test-host process.
/// Activated from each test assembly's module initializer.
/// </summary>
public static class TestAppDataEnvironment
{
    private static int _initialized;

    public static bool IsActive => Volatile.Read(ref _initialized) != 0;

    public static string? AssemblyRoot { get; private set; }

    /// <summary>Idempotent; returns the per-run assembly root directory.</summary>
    public static string EnsureInitialized()
    {
        if (Volatile.Read(ref _initialized) != 0 && AssemblyRoot is not null)
            return AssemblyRoot;

        if (Interlocked.CompareExchange(ref _initialized, 1, 0) != 0)
            return AssemblyRoot ?? throw new InvalidOperationException("test app data not ready");

        AssemblyRoot = Path.Combine(
            Path.GetTempPath(),
            "llama-test-run-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(AssemblyRoot);
        AppData.SetAssemblyRootForTests(AssemblyRoot);
        Log.RelocateToAppDataRootForTests();

        AppDomain.CurrentDomain.ProcessExit += static (_, _) => Shutdown();
        return AssemblyRoot;
    }

    public static string CreateScopedDirectory(string category)
    {
        var root = EnsureInitialized();
        var dir = Path.Combine(root, category, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    public static void Shutdown()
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