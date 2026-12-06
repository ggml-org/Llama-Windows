using System.Runtime.CompilerServices;
using LlamaApp.TestSupport;

namespace LlamaApp.Tests;

internal static class TestAssemblyAppDataModule
{
    [ModuleInitializer]
    internal static void RedirectAppDataAndLog()
        => TestAppDataEnvironment.EnsureInitialized();
}