namespace LlamaApp.Llama;

/// <summary>
/// Pure decisions for the managed-server auto-restart path — kept separate from
/// <see cref="LlamaManager"/> process and async I/O so Linux unit tests can
/// cover every branch without a supervisor or <c>llama-server</c> binary.
/// </summary>
public static class AutoRestartHandling
{
    /// <summary>Outcome of planning one unexpected exit.</summary>
    public enum UnexpectedExitOutcome
    {
        /// <summary>Eligibility gates failed — no history mutation.</summary>
        NotEligible,

        /// <summary><see cref="ServerRestartPolicy.Decide"/> declined without exhausting.</summary>
        IgnoredNotRestarting,

        /// <summary>Failure window exhausted — stay <see cref="LlamaManager.ServerState.Failed"/>.</summary>
        Exhausted,

        /// <summary>Schedule a delayed restart with backoff.</summary>
        Scheduled,

        /// <summary>User stop landed after the exit was recorded — undo and abort.</summary>
        CancelledAfterRecord,
    }

    /// <summary>
    /// Pure plan for <see cref="LlamaManager"/> to apply. Recording the exit
    /// into history happens in the manager when the outcome is not
    /// <see cref="UnexpectedExitOutcome.NotEligible"/>.
    /// </summary>
    public readonly record struct UnexpectedExitPlan(
        UnexpectedExitOutcome Outcome,
        ServerRestartPolicy.Decision Decision);

    /// <summary>
    /// Plans the next step after an unexpected managed-server loss.
    /// <paramref name="deliberateStopBefore"/> is read before history mutation;
    /// <paramref name="deliberateStopAfter"/> models a stop that races in after
    /// the exit is recorded (user hit Stop while the poll handler ran).
    /// </summary>
    public static UnexpectedExitPlan PlanUnexpectedExit(
        bool deliberateStopBefore,
        bool deliberateStopAfter,
        bool autoRestartEnabled,
        bool requireOwnership,
        bool ownsManagedServer,
        IReadOnlyCollection<DateTime> earlierExits,
        DateTime now)
    {
        if (!LlamaManager.AutoRestartMaySchedule(
                deliberateStopBefore, autoRestartEnabled, requireOwnership, ownsManagedServer))
            return new(UnexpectedExitOutcome.NotEligible, default);

        var decision = ServerRestartPolicy.Decide(
            enabled: true, ServerExitKind.Unexpected, earlierExits, now);

        if (deliberateStopAfter)
            return new(UnexpectedExitOutcome.CancelledAfterRecord, decision);

        if (!decision.ShouldRestart)
        {
            return decision.Exhausted
                ? new(UnexpectedExitOutcome.Exhausted, decision)
                : new(UnexpectedExitOutcome.IgnoredNotRestarting, decision);
        }

        return new(UnexpectedExitOutcome.Scheduled, decision);
    }

    /// <summary>Overload for tests that inject a custom <see cref="ServerRestartPolicy.Decide"/>.</summary>
    internal static UnexpectedExitPlan PlanUnexpectedExit(
        bool deliberateStopBefore,
        bool deliberateStopAfter,
        bool autoRestartEnabled,
        bool requireOwnership,
        bool ownsManagedServer,
        IReadOnlyCollection<DateTime> earlierExits,
        DateTime now,
        Func<bool, ServerExitKind, IReadOnlyCollection<DateTime>, DateTime, ServerRestartPolicy.Decision> decide)
    {
        if (!LlamaManager.AutoRestartMaySchedule(
                deliberateStopBefore, autoRestartEnabled, requireOwnership, ownsManagedServer))
            return new(UnexpectedExitOutcome.NotEligible, default);

        var decision = decide(true, ServerExitKind.Unexpected, earlierExits, now);

        if (deliberateStopAfter)
            return new(UnexpectedExitOutcome.CancelledAfterRecord, decision);

        if (!decision.ShouldRestart)
        {
            return decision.Exhausted
                ? new(UnexpectedExitOutcome.Exhausted, decision)
                : new(UnexpectedExitOutcome.IgnoredNotRestarting, decision);
        }

        return new(UnexpectedExitOutcome.Scheduled, decision);
    }

    /// <summary>
    /// Whether the delayed worker should exit before acquiring the ensure gate.
    /// </summary>
    public static bool ShouldAbortDelayedRestartBeforeStart(
        bool deliberateStop,
        bool autoRestartEnabled)
        => deliberateStop || !autoRestartEnabled;

    /// <summary>
    /// Whether the server left the Failed state while the delay ran — restart
    /// would fight user or supervisor intent.
    /// </summary>
    public static bool ShouldSkipDelayedRestartBecauseServerMoved(LlamaManager.ServerState status)
        => status is LlamaManager.ServerState.Running
            or LlamaManager.ServerState.Starting
            or LlamaManager.ServerState.Stopped;

    /// <summary>
    /// Whether a start attempt finished successfully enough to clear
    /// <see cref="LlamaManager.AutoRestartPending"/>.
    /// </summary>
    public static bool ShouldClearPendingAfterStartAttempt(
        bool started,
        LlamaManager.ServerState statusAfter)
        => started
           || statusAfter is LlamaManager.ServerState.Running
               or LlamaManager.ServerState.Starting;

    /// <summary>
    /// Poll transition that routes a confirmed managed loss into the unexpected-exit
    /// handler instead of the generic failure message.
    /// </summary>
    public static bool ShouldInvokeAutoRestartOnPollFailure(
        LlamaManager.ServerState derived,
        LlamaManager.ServerState observed,
        bool? identityProcessAlive)
        => derived == LlamaManager.ServerState.Failed
           && observed == LlamaManager.ServerState.Running
           && LlamaManager.PollFailureRetiresIdentity(identityProcessAlive);
}