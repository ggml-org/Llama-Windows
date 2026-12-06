using System.Diagnostics;

namespace LlamaApp.LlamaCpp.Tests;

/// <summary>
/// Cross-platform child processes for tests — mirrors
/// <see cref="ServerLaunchTests"/> / <see cref="LlamaManagerPidFileTests"/>.
/// </summary>
internal static class TestProcessHelpers
{
    /// <summary>Starts a child that has already exited; caller must dispose.</summary>
    public static Process StartExitedChild()
    {
        var psi = OperatingSystem.IsWindows()
            ? new ProcessStartInfo("cmd.exe", "/c exit 0")
            : new ProcessStartInfo("/bin/sh", "-c exit 0");
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        var process = Process.Start(psi)!;
        process.WaitForExit();
        return process;
    }

    /// <summary>Starts a long-running child; kill via <see cref="KillIfRunning"/>.</summary>
    public static Process StartLongRunningChild()
    {
        ProcessStartInfo psi;
        if (OperatingSystem.IsWindows())
        {
            psi = new ProcessStartInfo("ping.exe");
            psi.ArgumentList.Add("127.0.0.1");
            psi.ArgumentList.Add("-n");
            psi.ArgumentList.Add("30");
        }
        else
        {
            psi = new ProcessStartInfo("/bin/sleep");
            psi.ArgumentList.Add("30");
        }

        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        return Process.Start(psi)!;
    }

    public static void KillIfRunning(Process? process)
    {
        if (process is null) return;
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch { /* best-effort */ }
        process.Dispose();
    }
}