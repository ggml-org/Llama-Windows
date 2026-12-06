using System.Runtime.CompilerServices;
using LlamaApp.Common;

namespace LlamaApp.LlamaCpp.Tests;

internal static class TestAssemblyAppDataModule
{
    [ModuleInitializer]
    internal static void RedirectAppDataAndLog()
        => TestAppDataEnvironment.EnsureInitialized();
}