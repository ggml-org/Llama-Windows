using System.Diagnostics;
using System.Reflection;
using LlamaApp.Llama;
using Xunit;

namespace LlamaApp.LlamaCpp.Tests;

public sealed class LlamaManagerProcessCancellationTests
{
    [Fact]
    public async Task Cancelling_ReadVersionAsync_Stops_Spawned_Process()
    {
        var directory = Directory.CreateTempSubdirectory("llama-ver-");
        using var cancel = new CancellationTokenSource();
        Process? child = null;
        try
        {
            Task<string?> run;
            if (OperatingSystem.IsWindows())
            {
                var name = Guid.NewGuid().ToString("N");
                var binary = Path.Combine(directory.FullName, name + ".exe");
                File.Copy(Path.Combine(Environment.SystemDirectory, "ping.exe"), binary);
                var scriptPath = Path.Combine(directory.FullName, "sleep-ver.cmd");
                File.WriteAllText(scriptPath, $"@echo off\r\n\"{binary}\" -n 60 127.0.0.1 >nul\r\n");

                run = InvokeReadVersionAsync(scriptPath, cancel.Token);
                child = await WaitForProcessByNameAsync(name, run);
            }
            else
            {
                var pidFile = Path.Combine(directory.FullName, "pid");
                var scriptPath = Path.Combine(directory.FullName, "sleep-ver.sh");
                File.WriteAllText(scriptPath, $"#!/bin/sh\necho $$ > \"{pidFile}.tmp\"\nmv \"{pidFile}.tmp\" \"{pidFile}\"\nexec sleep 60\n");
                File.SetUnixFileMode(scriptPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

                run = InvokeReadVersionAsync(scriptPath, cancel.Token);
                child = await WaitForPidFileAsync(pidFile, run);
            }

            Assert.False(child.HasExited);
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            cancel.Cancel();
            if (child is not null)
            {
                using (child)
                {
                    if (!child.HasExited) child.Kill(entireProcessTree: true);
                    await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                }
            }
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ReadVersionAsync_Returns_First_NonEmpty_Line_And_Null_On_Empty()
    {
        var directory = Directory.CreateTempSubdirectory("llama-ver-ok-");
        try
        {
            var versionScript = CreateOutputExecutable(directory.FullName, "ver", "llama-server (llama) b9553");
            var version = await InvokeReadVersionAsync(versionScript, CancellationToken.None);
            Assert.Equal("llama-server (llama) b9553", version);

            var emptyScript = CreateOutputExecutable(directory.FullName, "empty", "");
            var empty = await InvokeReadVersionAsync(emptyScript, CancellationToken.None);
            Assert.Null(empty);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Cancelling_RunInstallerProcessAsync_Stops_Spawned_Process()
    {
        var directory = Directory.CreateTempSubdirectory("llama-inst-");
        using var cancel = new CancellationTokenSource();
        Process? child = null;
        try
        {
            Task run;
            if (OperatingSystem.IsWindows())
            {
                // RunInstallerProcessAsync starts the process before its first await.
                // Use a unique executable name to observe that exact child without
                // waiting for cold PowerShell startup to publish a PID file.
                var name = Guid.NewGuid().ToString("N");
                var binary = Path.Combine(directory.FullName, name + ".exe");
                File.Copy(Path.Combine(Environment.SystemDirectory, "ping.exe"), binary);
                var psi = new ProcessStartInfo
                {
                    FileName = binary,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                psi.ArgumentList.Add("-n");
                psi.ArgumentList.Add("60");
                psi.ArgumentList.Add("127.0.0.1");

                run = InvokeRunInstallerProcessAsync(psi, cancel.Token);
                if (run.IsCompleted) await run;
                child = Assert.Single(Process.GetProcessesByName(name));
            }
            else
            {
                var pidFile = Path.Combine(directory.FullName, "pid");
                var psi = new ProcessStartInfo
                {
                    FileName = "/bin/sh",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                psi.ArgumentList.Add("-c");
                psi.ArgumentList.Add("echo $$ > \"$1.tmp\"; mv \"$1.tmp\" \"$1\"; exec sleep 60");
                psi.ArgumentList.Add("installer");
                psi.ArgumentList.Add(pidFile);

                run = InvokeRunInstallerProcessAsync(psi, cancel.Token);
                child = await WaitForPidFileAsync(pidFile, run);
            }

            Assert.False(child.HasExited);
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            cancel.Cancel();
            if (child is not null)
            {
                using (child)
                {
                    if (!child.HasExited) child.Kill(entireProcessTree: true);
                    await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                }
            }
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task RunInstallerProcessAsync_Succeeds_On_Zero_Exit_And_Throws_On_NonZero()
    {
        var okPsi = CreateExitStartInfo(0);
        await InvokeRunInstallerProcessAsync(okPsi, CancellationToken.None);

        var failPsi = CreateExitStartInfo(1);
        await Assert.ThrowsAsync<IOException>(() => InvokeRunInstallerProcessAsync(failPsi, CancellationToken.None));
    }

    private static async Task<Process> WaitForProcessByNameAsync(string name, Task run)
    {
        using var started = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (true)
        {
            var matches = Process.GetProcessesByName(name);
            if (matches.Length == 1)
                return matches[0];
            foreach (var match in matches)
                match.Dispose();
            if (run.IsCompleted) await run;
            await Task.Delay(10, started.Token);
        }
    }

    private static async Task<Process> WaitForPidFileAsync(string pidFile, Task run)
    {
        using var started = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!File.Exists(pidFile))
        {
            if (run.IsCompleted) await run;
            await Task.Delay(10, started.Token);
        }
        return Process.GetProcessById(int.Parse((await File.ReadAllTextAsync(pidFile)).Trim()));
    }

    private static Task<string?> InvokeReadVersionAsync(string binaryPath, CancellationToken cancel)
    {
        var method = typeof(LlamaManager).GetMethod("ReadVersionAsync", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);
        return (Task<string?>)method.Invoke(null, [binaryPath, cancel])!;
    }

    private static Task InvokeRunInstallerProcessAsync(ProcessStartInfo psi, CancellationToken cancel)
    {
        var method = typeof(LlamaManager).GetMethod("RunInstallerProcessAsync", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);
        return (Task)method.Invoke(null, [psi, cancel])!;
    }

    private static string CreateOutputExecutable(string directory, string name, string output)
    {
        if (OperatingSystem.IsWindows())
        {
            var scriptPath = Path.Combine(directory, $"{name}.cmd");
            File.WriteAllText(scriptPath, string.IsNullOrEmpty(output) ? "@echo off\r\n" : $"@echo off\r\necho {output}\r\n");
            return scriptPath;
        }

        var path = Path.Combine(directory, $"{name}.sh");
        File.WriteAllText(path, string.IsNullOrEmpty(output) ? "#!/bin/sh\n" : $"#!/bin/sh\nprintf '%s\\n' '{output}'\n");
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    private static ProcessStartInfo CreateExitStartInfo(int exitCode)
    {
        var psi = new ProcessStartInfo
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        if (OperatingSystem.IsWindows())
        {
            psi.FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            psi.ArgumentList.Add("/d");
            psi.ArgumentList.Add("/c");
            psi.ArgumentList.Add($"exit {exitCode}");
        }
        else
        {
            psi.FileName = "/bin/sh";
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add($"exit {exitCode}");
        }
        return psi;
    }
}
