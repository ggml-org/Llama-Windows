using LlamaApp.Llama;
using Xunit;

namespace LlamaApp.LlamaCpp.Tests;

/// <summary>
/// Pure auto-restart planning and gating in <see cref="AutoRestartHandling"/>.
/// </summary>
public sealed class AutoRestartHandlingTests
{
    private static readonly DateTime Now = new(2026, 12, 6, 22, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void PlanUnexpectedExit_NotEligible_WhenDisabled()
    {
        var plan = AutoRestartHandling.PlanUnexpectedExit(
            deliberateStopBefore: false,
            deliberateStopAfter: false,
            autoRestartEnabled: false,
            requireOwnership: true,
            ownsManagedServer: true,
            [],
            Now);

        Assert.Equal(AutoRestartHandling.UnexpectedExitOutcome.NotEligible, plan.Outcome);
    }

    [Fact]
    public void PlanUnexpectedExit_Scheduled_WhenEligible()
    {
        var plan = AutoRestartHandling.PlanUnexpectedExit(
            false, false, true, true, true, [], Now);

        Assert.Equal(AutoRestartHandling.UnexpectedExitOutcome.Scheduled, plan.Outcome);
        Assert.True(plan.Decision.ShouldRestart);
    }

    [Fact]
    public void PlanUnexpectedExit_CancelledAfterRecord_WhenStopRacesIn()
    {
        var plan = AutoRestartHandling.PlanUnexpectedExit(
            deliberateStopBefore: false,
            deliberateStopAfter: true,
            autoRestartEnabled: true,
            requireOwnership: true,
            ownsManagedServer: true,
            [],
            Now);

        Assert.Equal(AutoRestartHandling.UnexpectedExitOutcome.CancelledAfterRecord, plan.Outcome);
    }

    [Fact]
    public void PlanUnexpectedExit_Exhausted_WhenWindowIsFull()
    {
        var earlier = Enumerable.Range(0, ServerRestartPolicy.MaxRestarts)
            .Select(i => Now.AddSeconds(-i))
            .ToArray();

        var plan = AutoRestartHandling.PlanUnexpectedExit(
            false, false, true, true, true, earlier, Now);

        Assert.Equal(AutoRestartHandling.UnexpectedExitOutcome.Exhausted, plan.Outcome);
        Assert.True(plan.Decision.Exhausted);
    }

    [Fact]
    public void PlanUnexpectedExit_InternalOverload_NotEligible_WhenDisabled()
    {
        var plan = AutoRestartHandling.PlanUnexpectedExit(
            false, false, false, true, true, [], Now,
            (_, kind, exits, now) => ServerRestartPolicy.Decide(true, kind, exits, now));

        Assert.Equal(AutoRestartHandling.UnexpectedExitOutcome.NotEligible, plan.Outcome);
    }

    [Fact]
    public void PlanUnexpectedExit_InternalOverload_CancelledAfterRecord()
    {
        var plan = AutoRestartHandling.PlanUnexpectedExit(
            false, true, true, true, true, [], Now,
            (_, kind, exits, now) => ServerRestartPolicy.Decide(true, kind, exits, now));

        Assert.Equal(AutoRestartHandling.UnexpectedExitOutcome.CancelledAfterRecord, plan.Outcome);
    }

    [Fact]
    public void PlanUnexpectedExit_InjectedDecide_MatchesPublicOverload()
    {
        var plan = AutoRestartHandling.PlanUnexpectedExit(
            false,
            false,
            true,
            true,
            true,
            [],
            Now,
            (_, kind, exits, now) => ServerRestartPolicy.Decide(true, kind, exits, now));

        Assert.Equal(AutoRestartHandling.UnexpectedExitOutcome.Scheduled, plan.Outcome);
    }

    [Fact]
    public void PlanUnexpectedExit_IgnoredNotRestarting_WhenDecideDeclinesWithoutExhausting()
    {
        var plan = AutoRestartHandling.PlanUnexpectedExit(
            false,
            false,
            true,
            true,
            true,
            [],
            Now,
            decide: (_, _, _, _) => new ServerRestartPolicy.Decision(
                ShouldRestart: false,
                Delay: TimeSpan.Zero,
                Exhausted: false,
                FailuresInWindow: 0));

        Assert.Equal(AutoRestartHandling.UnexpectedExitOutcome.IgnoredNotRestarting, plan.Outcome);
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    public void ShouldAbortDelayedRestartBeforeStart(bool deliberateStop, bool enabled, bool expected)
    {
        Assert.Equal(
            expected,
            AutoRestartHandling.ShouldAbortDelayedRestartBeforeStart(deliberateStop, enabled));
    }

    [Theory]
    [InlineData(LlamaManager.ServerState.Running, true)]
    [InlineData(LlamaManager.ServerState.Starting, true)]
    [InlineData(LlamaManager.ServerState.Stopped, true)]
    [InlineData(LlamaManager.ServerState.Failed, false)]
    public void ShouldSkipDelayedRestartBecauseServerMoved(LlamaManager.ServerState status, bool skip)
    {
        Assert.Equal(skip, AutoRestartHandling.ShouldSkipDelayedRestartBecauseServerMoved(status));
    }

    [Theory]
    [InlineData(true, LlamaManager.ServerState.Failed, true)]
    [InlineData(false, LlamaManager.ServerState.Running, true)]
    [InlineData(false, LlamaManager.ServerState.Starting, true)]
    [InlineData(false, LlamaManager.ServerState.Failed, false)]
    public void ShouldClearPendingAfterStartAttempt(bool started, LlamaManager.ServerState status, bool clear)
    {
        Assert.Equal(clear, AutoRestartHandling.ShouldClearPendingAfterStartAttempt(started, status));
    }

    [Theory]
    [InlineData(LlamaManager.ServerState.Failed, LlamaManager.ServerState.Running, false, true)]
    [InlineData(LlamaManager.ServerState.Failed, LlamaManager.ServerState.Running, true, false)]
    [InlineData(LlamaManager.ServerState.Running, LlamaManager.ServerState.Running, false, false)]
    public void ShouldInvokeAutoRestartOnPollFailure(
        LlamaManager.ServerState derived,
        LlamaManager.ServerState observed,
        bool? processAlive,
        bool invoke)
    {
        Assert.Equal(
            invoke,
            AutoRestartHandling.ShouldInvokeAutoRestartOnPollFailure(derived, observed, processAlive));
    }
}