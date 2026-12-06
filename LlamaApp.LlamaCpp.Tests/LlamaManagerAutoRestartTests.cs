using System.Reflection;
using LlamaApp.Llama;
using Xunit;

namespace LlamaApp.LlamaCpp.Tests;

/// <summary>
/// Auto-restart after an unexpected managed-server exit: pure eligibility
/// gates (<see cref="LlamaManager.AutoRestartMaySchedule"/>), deliberate-stop
/// suppression, and the private <see cref="LlamaManager"/> handler that arms
/// backoff and exposes <see cref="LlamaManager.AutoRestartPending"/>.
/// </summary>
public sealed class LlamaManagerAutoRestartTests : IDisposable
{
    private readonly string _dir;

    public LlamaManagerAutoRestartTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "llama-auto-restart-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [Theory]
    [InlineData(true, LlamaManager.ServerState.Failed, true)]
    [InlineData(true, LlamaManager.ServerState.Running, false)]
    [InlineData(false, LlamaManager.ServerState.Failed, false)]
    public void PollDerivedFailure_IgnoredDuringDeliberateStop(
        bool deliberateStop, LlamaManager.ServerState derived, bool ignored)
    {
        Assert.Equal(
            ignored,
            LlamaManager.PollDerivedFailureIgnoredDuringDeliberateStop(deliberateStop, derived));
    }

    [Theory]
    [InlineData(false, true, true, true, true)]
    [InlineData(false, true, true, false, false)]
    [InlineData(false, false, true, true, false)]
    [InlineData(true, true, true, true, false)]
    [InlineData(false, true, false, false, true)]
    public void AutoRestartMaySchedule_RequiresEnabledOwnershipWhenAsked(
        bool deliberateStop,
        bool enabled,
        bool requireOwnership,
        bool ownsManaged,
        bool expected)
    {
        Assert.Equal(
            expected,
            LlamaManager.AutoRestartMaySchedule(
                deliberateStop, enabled, requireOwnership, ownsManaged));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void FailureToast_SuppressedWhileRestartIsPending(bool pending, bool surface)
    {
        Assert.Equal(surface, LlamaManager.ShouldSurfacePollFailureToast(pending));
    }

    [Fact]
    public void HandleUnexpectedExit_WhenEnabled_SchedulesRestartAndSetsMessages()
    {
        var mgr = NewManager();
        mgr.AutoRestartOnUnexpectedExit = true;
        File.WriteAllText(Path.Combine(_dir, ".llama.pid"), "4242");

        var handled = InvokeHandleUnexpectedExit(mgr, requireOwnership: true);

        Assert.True(handled);
        Assert.True(mgr.AutoRestartPending);
        Assert.Equal(LlamaManager.ServerState.Failed, mgr.ServerStatus);
        Assert.Contains("restart", mgr.FailureMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void HandleUnexpectedExit_WhenDisabled_DoesNotSchedule()
    {
        var mgr = NewManager();
        mgr.AutoRestartOnUnexpectedExit = false;
        File.WriteAllText(Path.Combine(_dir, ".llama.pid"), "4242");

        var handled = InvokeHandleUnexpectedExit(mgr, requireOwnership: true);

        Assert.False(handled);
        Assert.False(mgr.AutoRestartPending);
    }

    [Fact]
    public void HandleUnexpectedExit_WithoutManagedOwnership_SkipsWhenRequired()
    {
        var mgr = NewManager();
        mgr.AutoRestartOnUnexpectedExit = true;

        var handled = InvokeHandleUnexpectedExit(mgr, requireOwnership: true);

        Assert.False(handled);
        Assert.False(mgr.AutoRestartPending);
    }

    [Fact]
    public async Task AutoRestartAfterDelayAsync_WhenCancelled_DoesNotLeavePending()
    {
        var mgr = NewManager();
        mgr.AutoRestartOnUnexpectedExit = true;
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var method = typeof(LlamaManager).GetMethod(
            "AutoRestartAfterDelayAsync",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        await (Task)method.Invoke(
            mgr,
            [TimeSpan.FromMinutes(1), 1, cts.Token])!;

        Assert.False(mgr.AutoRestartPending);
    }

    [Fact]
    public void DisablingAutoRestart_CancelsPendingRestart()
    {
        var mgr = NewManager();
        mgr.AutoRestartOnUnexpectedExit = true;
        File.WriteAllText(Path.Combine(_dir, ".llama.pid"), "4242");
        Assert.True(InvokeHandleUnexpectedExit(mgr, requireOwnership: true));
        Assert.True(mgr.AutoRestartPending);

        mgr.AutoRestartOnUnexpectedExit = false;

        Assert.False(mgr.AutoRestartPending);
    }

    [Fact]
    public void HandleUnexpectedExit_WhenExhausted_LeavesFailedWithPausedMessage()
    {
        var mgr = NewManager();
        mgr.AutoRestartOnUnexpectedExit = true;
        File.WriteAllText(Path.Combine(_dir, ".llama.pid"), "4242");

        var nowField = typeof(LlamaManager).GetField(
            "_unexpectedExits", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var history = (List<DateTime>)nowField.GetValue(mgr)!;
        var now = DateTime.UtcNow;
        for (var i = 0; i < ServerRestartPolicy.MaxRestarts; i++)
            history.Add(now.AddSeconds(-i));

        var handled = InvokeHandleUnexpectedExit(mgr, requireOwnership: true);

        Assert.True(handled);
        Assert.False(mgr.AutoRestartPending);
        Assert.Equal(LlamaManager.ServerState.Failed, mgr.ServerStatus);
        Assert.Contains("repeatedly", mgr.FailureMessage, StringComparison.OrdinalIgnoreCase);
    }

    private LlamaManager NewManager()
        => new(2276, "127.0.0.1", null,
            new UserModelOverrides(Path.Combine(_dir, UserModelOverrides.FileName)),
            _dir, startSupervisor: false);

    private static bool InvokeHandleUnexpectedExit(LlamaManager mgr, bool requireOwnership)
    {
        var method = typeof(LlamaManager).GetMethod(
            "HandleUnexpectedExit",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        return (bool)method.Invoke(mgr, [requireOwnership])!;
    }
}