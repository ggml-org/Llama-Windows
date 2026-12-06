using LlamaApp.Common;
using LlamaApp.TestSupport;
using Xunit;

namespace LlamaApp.LlamaCpp.Tests;

public sealed class TestAppDataPathIsolationTests
{
    [Fact]
    public void ScopedDirectory_IsUnderAssemblyRoot_NotProductionPaths()
    {
        var productionAppData = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Llama");
        var productionLlama = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".llama");

        var assemblyRoot = TestAppDataEnvironment.EnsureInitialized();
        var scopeDir = TestAppDataEnvironment.CreateScopedDirectory("path-isolation");
        AppData.SetRootOverrideForTests(scopeDir);
        try
        {
            Assert.Equal(TestPathIsolation.Normalize(scopeDir), TestPathIsolation.Normalize(AppData.Root));
            Assert.True(TestPathIsolation.IsPathUnderDirectory(assemblyRoot, AppData.Root));
            TestPathIsolation.AssertNotUnderProductionUserFolders(
                AppData.Root, productionAppData, productionLlama);

            var logDir = TestPathIsolation.Normalize(Log.LogDirectory);
            Assert.True(TestPathIsolation.IsPathUnderDirectory(scopeDir, logDir));
            TestPathIsolation.AssertNotUnderProductionUserFolders(
                logDir, productionAppData, productionLlama);
        }
        finally
        {
            AppData.SetRootOverrideForTests(null);
        }
    }
}