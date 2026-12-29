namespace LlamaApp.Views;

/// <summary>
/// Non-visual core of the first-run onboarding: the pure decision about
/// whether a launch opens the onboarding window. Kept out of
/// <see cref="App"/> so the rule is unit-testable without WinUI — the gate
/// takes plain state (the completion flag settled by
/// <see cref="Settings.Load"/>, the load-local fresh-install marker, and
/// whether this launch carries a startup handoff) and returns a plain bool.
/// </summary>
public static class OnboardingPresentation
{
    /// <summary>
    /// Whether this launch shows the onboarding window. The resolved
    /// completion state (<see cref="Settings.OnboardingCompleted"/> as
    /// settled by <see cref="Settings.ResolveOnboardingState"/>) is
    /// authoritative: onboarding is owed exactly until that flag records
    /// completion. The fresh-install marker does NOT gate — a first run can
    /// save settings.json (the server API key, the tray hint) before its
    /// onboarding window closes, so the next launch finds an existing file
    /// with the flag explicitly false and must RESUME onboarding rather than
    /// skip it forever.
    ///
    /// <para>The resolved flag already separates the other cases: an
    /// existing settings file without the property resolves to completed —
    /// every file written before the flag existed is an upgrade, including
    /// one too corrupt to parse — so upgrades (their settings file, even a
    /// corrupt one, predates onboarding) and completed installs never see
    /// the window. A launch into a task ("Open With" a .gguf — command line
    /// included — a share, or a <c>llama://</c> deep link, including a
    /// pending second-instance handoff consumed at startup) also skips
    /// onboarding: <paramref name="hasStartupHandoff"/> keeps onboarding and
    /// a handoff-driven ensure/install from ever starting together.</para>
    ///
    /// <para><paramref name="isFreshInstall"/> is load-local diagnostics
    /// only (<see cref="Settings.FreshInstall"/>, captured by
    /// <see cref="Settings.Load"/>); it stays in the signature for API
    /// compatibility and no longer decides.</para>
    /// </summary>
    public static bool ShouldShowOnboarding(
        bool isFreshInstall, bool onboardingCompleted, bool hasStartupHandoff,
        bool forceOnboarding = false)
        => forceOnboarding || (!onboardingCompleted && !hasStartupHandoff);
}
