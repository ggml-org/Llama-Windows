using Xunit;

namespace LlamaApp.TestSupport;

/// <summary>Case-insensitive path containment checks after <see cref="Path.GetFullPath"/>.</summary>
public static class TestPathIsolation
{
    public static string Normalize(string path)
    {
        var full = Path.GetFullPath(path);
        return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

  /// <summary>True when <paramref name="path"/> is <paramref name="root"/> or a subdirectory.</summary>
    public static bool IsPathUnderDirectory(string root, string path)
    {
        var normalizedRoot = Normalize(root);
        var normalizedPath = Normalize(path);
        if (normalizedPath.Equals(normalizedRoot, StringComparison.OrdinalIgnoreCase))
            return true;

        var prefix = normalizedRoot + Path.DirectorySeparatorChar;
        return normalizedPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    public static void AssertNotUnderProductionUserFolders(
        string path,
        string productionAppDataLlama,
        string productionUserLlama)
    {
        Assert.False(
            IsPathUnderDirectory(productionAppDataLlama, path),
            $"path must not be under production app data: {path}");
        Assert.False(
            IsPathUnderDirectory(productionUserLlama, path),
            $"path must not be under production .llama: {path}");
    }
}