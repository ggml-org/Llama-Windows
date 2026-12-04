using System.Reflection;
using LlamaApp.Llama;
using Xunit;

namespace LlamaApp.LlamaCpp.Tests;

/// <summary>
/// Cancellation contract of <see cref="LlamaManager.InstallAsync"/>: a
/// cancelled install must exit <see cref="LlamaManager.InstallState.Installing"/>
/// (the update indicator pulses only while that state is active) by restoring
/// the state the attempt interrupted, raising
/// <see cref="LlamaManager.StateChanged"/> for the transition, and still
/// propagating the <see cref="OperationCanceledException"/>. Driven with an
/// already-cancelled token, so no installer runs and no request is sent —
/// cancellation surfaces before any I/O. Success/failure paths are untouched
/// and are not exercised here (they need a real install run).
/// </summary>
public sealed class LlamaManagerInstallStateTests : IDisposable
{
    private readonly string _dir;

    public LlamaManagerInstallStateTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "llama-install-state-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private LlamaManager NewManager()
        => new(2276, "127.0.0.1", null,
            new UserModelOverrides(Path.Combine(_dir, UserModelOverrides.FileName)),
            _dir, startSupervisor: false);

    [Fact]
    public async Task CancelledInstall_LeavesInstalling_RestoresIdle_AndRaisesStateChanged()
    {
        var mgr = NewManager();
        var transitions = new List<LlamaManager.InstallState>();
        mgr.StateChanged += (_, _) => transitions.Add(mgr.State);

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => mgr.InstallAsync(cts.Token));

        // The active install state is gone (the pulse stops) and the event
        // fired for both edges: entering and leaving Installing.
        Assert.Equal(LlamaManager.InstallState.Idle, mgr.State);
        Assert.Equal(
            new[] { LlamaManager.InstallState.Installing, LlamaManager.InstallState.Idle },
            transitions);
    }

    [Fact]
    public async Task CancelledInstall_RestoresTheInterruptedState()
    {
        var mgr = NewManager();
        // A retry of a failed install: the attempt interrupts Failed, and a
        // cancelled retry must not erase that record (nor claim Idle).
        typeof(LlamaManager).GetProperty(nameof(LlamaManager.State))!
            .SetValue(mgr, LlamaManager.InstallState.Failed);

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => mgr.InstallAsync(cts.Token));

        Assert.Equal(LlamaManager.InstallState.Failed, mgr.State);
    }
}
