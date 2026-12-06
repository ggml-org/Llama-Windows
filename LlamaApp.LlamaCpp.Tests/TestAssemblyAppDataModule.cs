using System.Runtime.CompilerServices;
using LlamaApp.TestSupport;

namespace LlamaApp.LlamaCpp.Tests;

internal static class TestAssemblyAppDataModule
{
    [ModuleInitializer]
    internal static void RedirectAppDataAndLog()
        => TestAppDataEnvironment.EnsureInitialized();
}