using System.Diagnostics;
using System.Reflection;
using LlamaApp.Llama;
using Xunit;

namespace LlamaApp.LlamaCpp.Tests;

/// <summary>
/// Auto-restart wiring on <see cref="LlamaManager"/>: unexpected-exit handling,
/// delayed restart worker, and poll application — with test doubles for delay
/// and start so Linux agents cover every branch without a llama binary.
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
        mgr.AutoRestartTestDelayAsync = (_, _) => Task.CompletedTask;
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

        Assert.False(InvokeHandleUnexpectedExit(mgr, requireOwnership: true));
        Assert.False(mgr.AutoRestartPending);
    }

    [Fact]
    public void HandleUnexpectedExit_WithoutManagedOwnership_SkipsWhenRequired()
    {
        var mgr = NewManager();
        mgr.AutoRestartOnUnexpectedExit = true;

        Assert.False(InvokeHandleUnexpectedExit(mgr, requireOwnership: true));
        Assert.False(mgr.AutoRestartPending);
    }

    [Fact]
    public void HandleUnexpectedExit_CancelledAfterRecord_UndoHistoryAndPending()
    {
        var mgr = NewManager();
        mgr.AutoRestartOnUnexpectedExit = true;
        mgr.TestDeliberateStopAfterRecording = true;
        File.WriteAllText(Path.Combine(_dir, ".llama.pid"), "4242");

        Assert.True(InvokeHandleUnexpectedExit(mgr, requireOwnership: true));
        Assert.False(mgr.AutoRestartPending);

        var history = GetUnexpectedExitHistory(mgr);
        Assert.Empty(history);
    }

    [Fact]
    public void DisablingAutoRestart_CancelsPendingRestart()
    {
        var mgr = NewManager();
        mgr.AutoRestartOnUnexpectedExit = true;
        mgr.AutoRestartTestDelayAsync = (_, _) => Task.CompletedTask;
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

        var history = GetUnexpectedExitHistory(mgr);
        var now = DateTime.UtcNow;
        for (var i = 0; i < ServerRestartPolicy.MaxRestarts; i++)
            history.Add(now.AddSeconds(-i));

        Assert.True(InvokeHandleUnexpectedExit(mgr, requireOwnership: true));
        Assert.False(mgr.AutoRestartPending);
        Assert.Equal(LlamaManager.ServerState.Failed, mgr.ServerStatus);
        Assert.Contains("repeatedly", mgr.FailureMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AutoRestartAfterDelayAsync_WhenCancelled_DoesNotLeavePending()
    {
        var mgr = NewManager();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await mgr.AutoRestartAfterDelayAsync(TimeSpan.FromMinutes(1), 1, cts.Token);

        Assert.False(mgr.AutoRestartPending);
    }

    [Fact]
    public async Task AutoRestartAfterDelayAsync_WhenStartSucceeds_ClearsPending()
    {
        var mgr = NewManager();
        mgr.AutoRestartOnUnexpectedExit = true;
        mgr.AutoRestartTestDelayAsync = (_, _) => Task.CompletedTask;
        mgr.AutoRestartTestStartServerAsync = _ => Task.FromResult(true);
        SetServerStatus(mgr, LlamaManager.ServerState.Failed);

        await mgr.AutoRestartAfterDelayAsync(TimeSpan.Zero, 1, CancellationToken.None);

        Assert.False(mgr.AutoRestartPending);
    }

    [Fact]
    public async Task AutoRestartAfterDelayAsync_WhenServerAlreadyRunning_SkipsStart()
    {
        var mgr = NewManager();
        mgr.AutoRestartOnUnexpectedExit = true;
        mgr.AutoRestartTestDelayAsync = (_, _) => Task.CompletedTask;
        mgr.AutoRestartTestStartServerAsync = _ =>
            throw new InvalidOperationException("start must not run");
        SetServerStatus(mgr, LlamaManager.ServerState.Running);

        await mgr.AutoRestartAfterDelayAsync(TimeSpan.Zero, 1, CancellationToken.None);

        Assert.False(mgr.AutoRestartPending);
    }

    [Fact]
    public async Task AutoRestartAfterDelayAsync_WhenDisabledDuringDelay_ClearsPending()
    {
        var mgr = NewManager();
        mgr.AutoRestartOnUnexpectedExit = true;
        mgr.AutoRestartTestDelayAsync = async (_, _) =>
        {
            mgr.AutoRestartOnUnexpectedExit = false;
            await Task.CompletedTask;
        };
        SetServerStatus(mgr, LlamaManager.ServerState.Failed);

        await mgr.AutoRestartAfterDelayAsync(TimeSpan.Zero, 1, CancellationToken.None);

        Assert.False(mgr.AutoRestartPending);
    }

    [Fact]
    public async Task AutoRestartAfterDelayAsync_WhenDeliberateStopDuringDelay_ClearsPending()
    {
        var mgr = NewManager();
        mgr.AutoRestartOnUnexpectedExit = true;
        mgr.AutoRestartTestDelayAsync = async (_, _) =>
        {
            InvokeDeliberateStop(mgr);
            await Task.CompletedTask;
        };
        SetServerStatus(mgr, LlamaManager.ServerState.Failed);

        await mgr.AutoRestartAfterDelayAsync(TimeSpan.Zero, 1, CancellationToken.None);

        Assert.False(mgr.AutoRestartPending);
    }

    [Fact]
    public async Task AutoRestartAfterDelayAsync_WhenStartFails_RetriesViaHandler()
    {
        var mgr = NewManager();
        mgr.AutoRestartOnUnexpectedExit = true;
        mgr.AutoRestartTestDelayAsync = (_, _) => Task.CompletedTask;
        mgr.AutoRestartTestStartServerAsync = _ => Task.FromResult(false);
        File.WriteAllText(Path.Combine(_dir, ".llama.pid"), "4242");
        SetServerStatus(mgr, LlamaManager.ServerState.Failed);

        await mgr.AutoRestartAfterDelayAsync(TimeSpan.Zero, 1, CancellationToken.None);

        Assert.True(mgr.AutoRestartPending);
    }

    [Fact]
    public async Task AutoRestartAfterDelayAsync_WhenStartThrows_ClearsPending()
    {
        var mgr = NewManager();
        mgr.AutoRestartOnUnexpectedExit = true;
        mgr.AutoRestartTestDelayAsync = (_, _) => Task.CompletedTask;
        mgr.AutoRestartTestStartServerAsync = _ => throw new InvalidOperationException("boom");
        SetServerStatus(mgr, LlamaManager.ServerState.Failed);

        await mgr.AutoRestartAfterDelayAsync(TimeSpan.Zero, 1, CancellationToken.None);

        Assert.False(mgr.AutoRestartPending);
    }

    [Fact]
    public async Task AutoRestartAfterDelayAsync_WhenDisabledUnderEnsureGate_ClearsPending()
    {
        var mgr = NewManager();
        mgr.AutoRestartOnUnexpectedExit = true;
        mgr.AutoRestartTestDelayAsync = (_, _) => Task.CompletedTask;
        mgr.AutoRestartTestStartServerAsync = async _ =>
        {
            mgr.AutoRestartOnUnexpectedExit = false;
            return await Task.FromResult(false);
        };
        SetServerStatus(mgr, LlamaManager.ServerState.Failed);

        await mgr.AutoRestartAfterDelayAsync(TimeSpan.Zero, 1, CancellationToken.None);

        Assert.False(mgr.AutoRestartPending);
    }

    [Fact]
    public async Task ApplyPolledStatus_WhenRunningToFailed_InvokesAutoRestart()
    {
        const int managedPid = 9_999_991;
        var mgr = NewManager();
        mgr.AutoRestartOnUnexpectedExit = true;
        var harness = new PollAutoRestartTestHarness();
        harness.Wire(mgr);
        File.WriteAllText(Path.Combine(_dir, ".llama.pid"), managedPid.ToString());
        SetServerStatus(mgr, LlamaManager.ServerState.Running);
        SetManagedPid(mgr, managedPid);

        InvokeApplyPolledStatus(mgr, LlamaManager.ServerState.Failed);

        await harness.WaitUntilDelayWorkerEnteredAsync(TimeSpan.FromSeconds(10));
        Assert.True(mgr.AutoRestartPending);
        Assert.False(File.Exists(Path.Combine(_dir, ".llama.pid")));
        harness.ReleaseDelay();
        await Task.Delay(200);
        Assert.True(harness.StartCalls >= 1);
    }

    [Fact]
    public async Task ApplyPolledStatus_WhenRunningToFailed_WithExitedSpawnHandle_InvokesAutoRestart()
    {
        using var exited = TestProcessHelpers.StartExitedChild();
        Assert.True(exited.HasExited);

        var mgr = NewManager();
        mgr.AutoRestartOnUnexpectedExit = true;
        var harness = new PollAutoRestartTestHarness();
        harness.Wire(mgr);
        File.WriteAllText(Path.Combine(_dir, ".llama.pid"), exited.Id.ToString());
        SetServerStatus(mgr, LlamaManager.ServerState.Running);
        SetManagedPid(mgr, exited.Id);
        SetServerProcess(mgr, exited);

        InvokeApplyPolledStatus(mgr, LlamaManager.ServerState.Failed);

        await harness.WaitUntilDelayWorkerEnteredAsync(TimeSpan.FromSeconds(10));
        Assert.True(mgr.AutoRestartPending);
        Assert.False(File.Exists(Path.Combine(_dir, ".llama.pid")));
        harness.ReleaseDelay();
        await Task.Delay(200);
        Assert.True(harness.StartCalls >= 1);
    }

    [Fact]
    public void ApplyPolledStatus_WhenAutoRestartOff_SetsGenericFailureMessage()
    {
        var mgr = NewManager();
        mgr.AutoRestartOnUnexpectedExit = false;
        SetServerStatus(mgr, LlamaManager.ServerState.Running);
        SetManagedPid(mgr, 9_999_992);

        InvokeApplyPolledStatus(mgr, LlamaManager.ServerState.Failed);

        Assert.Equal(LlamaManager.ServerState.Failed, mgr.ServerStatus);
        Assert.Contains("stopped responding", mgr.FailureMessage, StringComparison.OrdinalIgnoreCase);
        Assert.False(mgr.AutoRestartPending);
    }

    [Fact]
    public async Task ApplyPolledStatus_WhenFailedToRunning_CancelsScheduledRestart()
    {
        var mgr = NewManager();
        mgr.AutoRestartOnUnexpectedExit = true;
        var harness = new PollAutoRestartTestHarness();
        harness.Wire(mgr);
        File.WriteAllText(Path.Combine(_dir, ".llama.pid"), "4242");
        SetServerStatus(mgr, LlamaManager.ServerState.Running);
        SetManagedPid(mgr, 9_999_993);
        InvokeApplyPolledStatus(mgr, LlamaManager.ServerState.Failed);
        await harness.WaitUntilDelayWorkerEnteredAsync(TimeSpan.FromSeconds(10));
        Assert.True(mgr.AutoRestartPending);

        SetServerStatus(mgr, LlamaManager.ServerState.Failed);
        SetManagedPid(mgr, 0);
        InvokeApplyPolledStatus(mgr, LlamaManager.ServerState.Running);

        Assert.False(mgr.AutoRestartPending);
    }

    [Fact]
    public void ApplyUnexpectedExitPlan_Scheduled_WhenAlreadyFailed_DoesNotDoubleSetStatus()
    {
        var mgr = NewManager();
        mgr.AutoRestartTestDelayAsync = (_, _) => Task.CompletedTask;
        SetServerStatus(mgr, LlamaManager.ServerState.Failed);
        var decision = ServerRestartPolicy.Decide(true, ServerExitKind.Unexpected, [], DateTime.UtcNow);
        var plan = new AutoRestartHandling.UnexpectedExitPlan(
            AutoRestartHandling.UnexpectedExitOutcome.Scheduled,
            decision);

        Assert.True(mgr.ApplyUnexpectedExitPlan(plan, DateTime.UtcNow));
        Assert.True(mgr.AutoRestartPending);
        Assert.Equal(LlamaManager.ServerState.Failed, mgr.ServerStatus);
    }

    [Fact]
    public void ApplyUnexpectedExitPlan_Exhausted_WhenAlreadyFailed_KeepsFailed()
    {
        var mgr = NewManager();
        SetServerStatus(mgr, LlamaManager.ServerState.Failed);
        var plan = new AutoRestartHandling.UnexpectedExitPlan(
            AutoRestartHandling.UnexpectedExitOutcome.Exhausted,
            new ServerRestartPolicy.Decision(false, TimeSpan.Zero, true, ServerRestartPolicy.FailureLimit));

        Assert.True(mgr.ApplyUnexpectedExitPlan(plan, DateTime.UtcNow));
        Assert.Equal(LlamaManager.ServerState.Failed, mgr.ServerStatus);
    }

    [Fact]
    public void ApplyUnexpectedExitPlan_IgnoredNotRestarting_ClearsPending()
    {
        var mgr = NewManager();
        var plan = new AutoRestartHandling.UnexpectedExitPlan(
            AutoRestartHandling.UnexpectedExitOutcome.IgnoredNotRestarting,
            default);
        Assert.False(mgr.ApplyUnexpectedExitPlan(plan, DateTime.UtcNow));
        Assert.False(mgr.AutoRestartPending);
    }

    [Fact]
    public void SecondUnexpectedExit_ReplacesScheduledRestart()
    {
        var mgr = NewManager();
        mgr.AutoRestartOnUnexpectedExit = true;
        mgr.AutoRestartTestDelayAsync = (_, _) => Task.Delay(60_000);
        File.WriteAllText(Path.Combine(_dir, ".llama.pid"), "4242");
        Assert.True(InvokeHandleUnexpectedExit(mgr, requireOwnership: true));
        Assert.True(InvokeHandleUnexpectedExit(mgr, requireOwnership: true));
        Assert.True(mgr.AutoRestartPending);
    }

    [Fact]
    public async Task DefaultAutoRestartDelayAsync_CompletesForZeroDelay()
    {
        await LlamaManager.DefaultAutoRestartDelayAsync(TimeSpan.Zero, CancellationToken.None);
    }

    [Fact]
    public void ApplyUnexpectedExitPlan_UnknownOutcome_Throws()
    {
        var mgr = NewManager();
        var plan = new AutoRestartHandling.UnexpectedExitPlan(
            (AutoRestartHandling.UnexpectedExitOutcome)99,
            default);
        Assert.Throws<InvalidOperationException>(() => mgr.ApplyUnexpectedExitPlan(plan, DateTime.UtcNow));
    }

    [Fact]
    public void ApplyPolledStatus_WhenRetireRejected_LeavesStateUnchanged()
    {
        var mgr = NewManager();
        mgr.TestBumpIdentityRevisionBeforeRetire = true;
        SetServerStatus(mgr, LlamaManager.ServerState.Running);
        SetManagedPid(mgr, 9_999_995);
        var before = mgr.ServerStatus;

        InvokeApplyPolledStatus(mgr, LlamaManager.ServerState.Failed);

        Assert.Equal(before, mgr.ServerStatus);
    }

    [Fact]
    public void ApplyPolledStatus_WhenAdoptionRejected_ReturnsEarly()
    {
        var mgr = NewManager();
        mgr.TestForceAdoptRunningServerFailure = true;
        SetServerStatus(mgr, LlamaManager.ServerState.Failed);
        SetManagedPid(mgr, 0);

        InvokeApplyPolledStatus(mgr, LlamaManager.ServerState.Running);

        Assert.Equal(LlamaManager.ServerState.Failed, mgr.ServerStatus);
    }

    [Fact]
    public async Task AutoRestartAfterDelayAsync_WhenDisabledBetweenAbortChecks_ClearsPending()
    {
        var mgr = NewManager();
        mgr.AutoRestartOnUnexpectedExit = true;
        mgr.AutoRestartTestDelayAsync = (_, _) => Task.CompletedTask;
        mgr.AutoRestartTestAfterFirstAbortCheck = () => mgr.AutoRestartOnUnexpectedExit = false;
        mgr.AutoRestartTestStartServerAsync = _ =>
            throw new InvalidOperationException("start must not run");
        SetServerStatus(mgr, LlamaManager.ServerState.Failed);

        await mgr.AutoRestartAfterDelayAsync(TimeSpan.Zero, 1, CancellationToken.None);

        Assert.False(mgr.AutoRestartPending);
    }

    [Fact]
    public void ApplyPolledStatus_DeferredWhilePresetRecoveryPending()
    {
        var mgr = NewManager();
        Manager.GetField(
            "_pendingPresetRecoveries",
            BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(mgr, 1);
        SetServerStatus(mgr, LlamaManager.ServerState.Running);
        SetManagedPid(mgr, 9_999_994);

        InvokeApplyPolledStatus(mgr, LlamaManager.ServerState.Failed);

        var deferred = Manager.GetField(
            "_deferredRetirementRevision",
            BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(mgr);
        Assert.NotNull(deferred);
    }

    [Fact]
    public async Task AutoRestartAfterDelayAsync_WithoutTestHooks_UsesZeroDelay()
    {
        var mgr = NewManager();
        mgr.AutoRestartOnUnexpectedExit = true;
        mgr.AutoRestartTestStartServerAsync = _ => Task.FromResult(true);
        SetServerStatus(mgr, LlamaManager.ServerState.Failed);

        await mgr.AutoRestartAfterDelayAsync(TimeSpan.Zero, 1, CancellationToken.None);

        Assert.False(mgr.AutoRestartPending);
    }

    [Fact]
    public void ApplyPolledStatus_WhenDeliberateStop_IgnoresFailedPoll()
    {
        var mgr = NewManager();
        mgr.AutoRestartOnUnexpectedExit = true;
        InvokeDeliberateStop(mgr);
        SetServerStatus(mgr, LlamaManager.ServerState.Stopped);
        var before = mgr.ServerStatus;

        InvokeApplyPolledStatus(mgr, LlamaManager.ServerState.Failed);

        Assert.Equal(before, mgr.ServerStatus);
        Assert.False(mgr.AutoRestartPending);
    }

  private static readonly Type Manager = typeof(LlamaManager);

  private LlamaManager NewManager()
      => new(
          2276,
          "127.0.0.1",
          null,
          new UserModelOverrides(Path.Combine(_dir, UserModelOverrides.FileName)),
          _dir,
          startSupervisor: false);

  private static bool InvokeHandleUnexpectedExit(LlamaManager mgr, bool requireOwnership)
  {
      var method = Manager.GetMethod(
          "HandleUnexpectedExit",
          BindingFlags.Instance | BindingFlags.NonPublic)!;
      return (bool)method.Invoke(mgr, [requireOwnership])!;
  }

  private static void InvokeApplyPolledStatus(LlamaManager mgr, LlamaManager.ServerState derived)
  {
      var method = Manager.GetMethod(
          "ApplyPolledStatus",
          BindingFlags.Instance | BindingFlags.NonPublic)!;
      method.Invoke(mgr, [derived]);
  }

  private static List<DateTime> GetUnexpectedExitHistory(LlamaManager mgr)
      => (List<DateTime>)Manager.GetField(
          "_unexpectedExits",
          BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(mgr)!;

  private static void SetServerStatus(LlamaManager mgr, LlamaManager.ServerState status)
      => Manager.GetProperty(nameof(LlamaManager.ServerStatus))!.SetValue(mgr, status);

  private static void SetManagedPid(LlamaManager mgr, int pid)
  {
      var tailGate = Manager.GetField("_tailGate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(mgr);
      lock (tailGate!)
      {
          Manager.GetField(
              "_serverManagedPid",
              BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(mgr, pid);
      }
  }

  private static void SetServerProcess(LlamaManager mgr, Process process)
  {
      var tailGate = Manager.GetField("_tailGate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(mgr);
      lock (tailGate!)
          Manager.GetField(
              "_serverProcess",
              BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(mgr, process);
  }

  private static void InvokeDeliberateStop(LlamaManager mgr)
      => Manager.GetField(
          "_deliberateStop",
          BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(mgr, true);
}