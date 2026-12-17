using System.Diagnostics;
using System.Reflection;
using LlamaApp.Llama;
using Xunit;

namespace LlamaApp.LlamaCpp.Tests;

public sealed class ProbeProcessCancellationTests
{
    [Theory]
    [InlineData(typeof(FitParamsQuery))]
    [InlineData(typeof(DeviceQuery))]
    public async Task Cancelling_An_Active_Probe_Stops_Its_Process(Type probe)
    {
        var directory = Path.Combine(Path.GetTempPath(), "llama-probe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var pidFile = Path.Combine(directory, "pid");
        using var cancel = new CancellationTokenSource();
        Process? child = null;
        try
        {
            var quotedPidFile = pidFile.Replace("'", "''");
            var script = $"$PID | Set-Content -LiteralPath '{quotedPidFile}.tmp'; " +
                $"Move-Item -LiteralPath '{quotedPidFile}.tmp' -Destination '{quotedPidFile}'; " +
                "Start-Sleep -Seconds 60";
            var (binary, args) = OperatingSystem.IsWindows()
                ? (PowerShellPath, new[] { "-NoProfile", "-NonInteractive", "-Command", script })
                : ("/bin/sh", new[] { "-c", "echo $$ > \"$1.tmp\"; mv \"$1.tmp\" \"$1\"; exec sleep 60", "probe", pidFile });
            var run = RunProbe(probe, binary, args, cancel.Token);

            // The marker comes from the child, so cancellation always races a
            // running probe rather than an arbitrary startup delay.
            using var started = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (!File.Exists(pidFile))
            {
                if (run.IsCompleted) await run;
                await Task.Delay(10, started.Token);
            }
            child = Process.GetProcessById(int.Parse((await File.ReadAllTextAsync(pidFile)).Trim()));
            Assert.False(child.HasExited);

            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            if (child is not null)
            {
                if (!child.HasExited) child.Kill(entireProcessTree: true);
                await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                child.Dispose();
            }
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData(typeof(FitParamsQuery))]
    [InlineData(typeof(DeviceQuery))]
    public async Task A_Completed_Probe_Still_Returns_Both_Output_Streams(Type probe)
    {
        var (binary, args) = OperatingSystem.IsWindows()
            ? (PowerShellPath, new[] { "-NoProfile", "-NonInteractive", "-Command",
                "[Console]::Out.WriteLine('probe-output'); [Console]::Error.WriteLine('probe-error')" })
            : ("/bin/sh", new[] { "-c", "echo probe-output; echo probe-error >&2" });

        var output = await RunProbe(probe, binary, args, CancellationToken.None);

        Assert.Contains("probe-output", output);
        Assert.Contains("probe-error", output);
    }

    private static string PowerShellPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.System),
        "WindowsPowerShell", "v1.0", "powershell.exe");

    private static Task<string?> RunProbe(Type probe, string binary, string[] args, CancellationToken cancel)
        => (Task<string?>)probe.GetMethod("RunAsync", BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, [binary, args, cancel])!;
}
