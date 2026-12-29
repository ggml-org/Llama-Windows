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
        var directory = Directory.CreateTempSubdirectory("llama-probe-");
        using var cancel = new CancellationTokenSource();
        Process? child = null;
        try
        {
            Task<string?> run;
            if (OperatingSystem.IsWindows())
            {
                // Both probes start the process before their first await. Use
                // a unique executable name to observe that exact child without
                // waiting for cold PowerShell startup to publish a PID file.
                var name = Guid.NewGuid().ToString("N");
                var binary = Path.Combine(directory.FullName, name + ".exe");
                File.Copy(Path.Combine(Environment.SystemDirectory, "ping.exe"), binary);
                run = RunProbe(probe, binary, ["-n", "60", "127.0.0.1"], cancel.Token);
                if (run.IsCompleted) await run;
                child = Assert.Single(Process.GetProcessesByName(name));
            }
            else
            {
                var pidFile = Path.Combine(directory.FullName, "pid");
                run = RunProbe(probe, "/bin/sh",
                    ["-c", "echo $$ > \"$1.tmp\"; mv \"$1.tmp\" \"$1\"; exec sleep 60", "probe", pidFile],
                    cancel.Token);
                using var started = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                while (!File.Exists(pidFile))
                {
                    if (run.IsCompleted) await run;
                    await Task.Delay(10, started.Token);
                }
                child = Process.GetProcessById(int.Parse((await File.ReadAllTextAsync(pidFile)).Trim()));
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

    [Theory]
    [InlineData(typeof(FitParamsQuery))]
    [InlineData(typeof(DeviceQuery))]
    public async Task A_Completed_Probe_Still_Returns_Both_Output_Streams(Type probe)
    {
        var (binary, args) = OperatingSystem.IsWindows()
            ? (Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                new[] { "/d", "/c", "echo probe-output & echo probe-error >&2" })
            : ("/bin/sh", new[] { "-c", "echo probe-output; echo probe-error >&2" });

        var output = await RunProbe(probe, binary, args, CancellationToken.None);

        Assert.Contains("probe-output", output);
        Assert.Contains("probe-error", output);
    }

    private static Task<string?> RunProbe(Type probe, string binary, string[] args, CancellationToken cancel)
        => (Task<string?>)probe.GetMethod("RunAsync", BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, [binary, args, cancel])!;
}
