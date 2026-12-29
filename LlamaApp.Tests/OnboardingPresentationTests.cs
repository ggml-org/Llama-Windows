using System.Text.Json;
using LlamaApp.Views;
using Xunit;

namespace LlamaApp.Tests;

/// <summary>
/// Unit tests for the first-run onboarding decision — the pure gate
/// (<see cref="OnboardingPresentation.ShouldShowOnboarding"/>) and the
/// settings migration/default rules behind it
/// (<see cref="Settings.ResolveOnboardingState"/>,
/// <see cref="Settings.OnboardingFlagInFile"/>). The rules that matter: the
/// resolved completion state is authoritative — onboarding is owed exactly
/// until it records completion, so a first run whose settings.json was saved
/// before its window closed (the flag explicitly false) RESUMES onboarding;
/// a launch into a task ("Open With" a .gguf, a share, a llama:// deep link —
/// including a pending second-instance handoff consumed at startup) never
/// shows it; and an existing settings file — including a corrupt one —
/// belongs to an upgrade and must never trigger onboarding. The
/// fresh-install marker is load-local and never written to settings.json.
/// No WinUI, file system, or process state is involved.
/// </summary>
public class OnboardingPresentationTests
{
    // ---- The pure gate ----

    [Fact]
    public void FreshInstall_WithoutHandoff_ShowsOnboarding()
    {
        Assert.True(OnboardingPresentation.ShouldShowOnboarding(
            isFreshInstall: true, onboardingCompleted: false, hasStartupHandoff: false));
    }

    [Fact]
    public void AlreadyCompleted_DoesNotShowOnboarding()
    {
        // The persisted completion flag alone suppresses the window.
        Assert.False(OnboardingPresentation.ShouldShowOnboarding(
            isFreshInstall: true, onboardingCompleted: true, hasStartupHandoff: false));
    }

    [Fact]
    public void StartupHandoff_DoesNotShowOnboarding()
    {
        // "Open With", a share, or a llama:// deep link keeps the existing
        // launch behavior even on a fresh install.
        Assert.False(OnboardingPresentation.ShouldShowOnboarding(
            isFreshInstall: true, onboardingCompleted: false, hasStartupHandoff: true));
    }

    [Fact]
    public void IncompleteOnboarding_WithoutHandoff_ResumesOnboarding()
    {
        // The crash-resume case: settings.json was saved mid-first-run (the
        // server API key, the tray hint), so the file exists — the
        // fresh-install marker is false — yet the resolved completion state
        // still owes onboarding. The completion state is authoritative, or
        // onboarding would be skipped forever after the first save.
        Assert.True(OnboardingPresentation.ShouldShowOnboarding(
            isFreshInstall: false, onboardingCompleted: false, hasStartupHandoff: false));
    }

    [Fact]
    public void ForceFlag_ShowsOnboarding_EvenAfterCompletionOrWithHandoff()
    {
        Assert.True(OnboardingPresentation.ShouldShowOnboarding(
            isFreshInstall: false, onboardingCompleted: true, hasStartupHandoff: true,
            forceOnboarding: true));
    }

    [Fact]
    public void PendingStartupHandoff_SuppressesOnboarding()
    {
        // A pending second-instance request (Open With/share/deep link left
        // before this instance's listener was up) counts as a startup
        // handoff even when the activation itself carried nothing: the
        // launch goes straight to the request, so onboarding and a
        // handoff-driven ensure/install can never start together.
        Assert.False(OnboardingPresentation.ShouldShowOnboarding(
            isFreshInstall: false, onboardingCompleted: false, hasStartupHandoff: true));
    }

    [Fact]
    public void UpgradeOrCorruptSettings_DoesNotShowOnboarding()
    {
        // An existing settings file — including one too corrupt to parse —
        // carries no readable flag and resolves to a completed, non-fresh
        // upgrade (see ExistingFile_WithoutFlag_IsAnUpgrade_PastOnboarding);
        // the gate never opens onboarding for it.
        var corrupt = Settings.ResolveOnboardingState(
            settingsFileExisted: true, onboardingFlagInFile: null);
        Assert.False(OnboardingPresentation.ShouldShowOnboarding(
            corrupt.FreshInstall, corrupt.OnboardingCompleted, hasStartupHandoff: false));
    }

    // ---- Settings migration/default decisions ----

    [Fact]
    public void NoSettingsFile_IsAFreshInstall_OwingOnboarding()
    {
        var state = Settings.ResolveOnboardingState(
            settingsFileExisted: false, onboardingFlagInFile: null);

        Assert.True(state.FreshInstall);
        Assert.False(state.OnboardingCompleted);
        Assert.True(OnboardingPresentation.ShouldShowOnboarding(
            state.FreshInstall, state.OnboardingCompleted, hasStartupHandoff: false));
    }

    [Fact]
    public void ExistingFile_WithoutFlag_IsAnUpgrade_PastOnboarding()
    {
        // Every file written before the flag existed — and a corrupt one is
        // exactly that too (it carries no readable flag).
        var state = Settings.ResolveOnboardingState(
            settingsFileExisted: true, onboardingFlagInFile: null);

        Assert.False(state.FreshInstall);
        Assert.True(state.OnboardingCompleted);
        Assert.False(OnboardingPresentation.ShouldShowOnboarding(
            state.FreshInstall, state.OnboardingCompleted, hasStartupHandoff: false));
    }

    [Fact]
    public void ExistingFile_WithFlagFalse_IsHonored()
    {
        // A fresh install whose settings were saved (e.g. the server API key)
        // before its onboarding window closed: the file exists, but the flag
        // says onboarding is still owed.
        var state = Settings.ResolveOnboardingState(
            settingsFileExisted: true, onboardingFlagInFile: false);

        Assert.False(state.FreshInstall);
        Assert.False(state.OnboardingCompleted);
    }

    [Theory]
    [InlineData("""{"CustomServeArguments":"--no-agent"}""", true)]
    [InlineData("""{"CustomServeArguments":"--no-agent","OnboardingCompleted":false}""", false)]
    public void LoadingSavedSettings_MigratesAgentModeAndPreservesOnboarding(string json, bool completed)
    {
        var settings = Settings.Deserialize(Parsed(json))!;

        Assert.Equal(completed, settings.OnboardingCompleted);
        Assert.False(settings.AgentModeEnabled);
        Assert.Empty(settings.CustomServeArguments);
    }

    [Fact]
    public void SavedBeforeOnboardingClosed_ExplicitFalse_ResumesOnboarding()
    {
        // The end-to-end regression for the crash scenario: what Save writes
        // mid-first-run explicitly records OnboardingCompleted=false, and the
        // next load must read that back, resolve incomplete, and resume
        // onboarding — the file's mere existence must not read as "past
        // onboarding".
        var saved = JsonSerializer.Serialize(
            new Settings { OnboardingCompleted = false },
            SettingsJsonContext.Default.Settings);

        var state = Settings.ResolveOnboardingState(
            settingsFileExisted: true,
            onboardingFlagInFile: Settings.OnboardingFlagInFile(Parsed(saved)));

        Assert.False(state.FreshInstall);
        Assert.False(state.OnboardingCompleted);
        Assert.True(OnboardingPresentation.ShouldShowOnboarding(
            state.FreshInstall, state.OnboardingCompleted, hasStartupHandoff: false));
    }

    [Fact]
    public void ExistingFile_WithFlagTrue_IsHonored()
    {
        var state = Settings.ResolveOnboardingState(
            settingsFileExisted: true, onboardingFlagInFile: true);

        Assert.False(state.FreshInstall);
        Assert.True(state.OnboardingCompleted);
    }

    // ---- The flag as found in a settings file ----

    [Fact]
    public void OnboardingFlagInFile_ReadsPresenceAndValue()
    {
        Assert.Null(Settings.OnboardingFlagInFile(Parsed("{}")));
        Assert.Null(Settings.OnboardingFlagInFile(Parsed("""{"OnboardingCompleted":"yes"}""")));
        Assert.Null(Settings.OnboardingFlagInFile(Parsed("null")));
        Assert.True(Settings.OnboardingFlagInFile(Parsed("""{"OnboardingCompleted":true}""")));
        Assert.False(Settings.OnboardingFlagInFile(Parsed("""{"OnboardingCompleted":false}""")));
    }

    [Fact]
    public void CompletionFlag_Persists_FreshInstallMarkerDoesNot()
    {
        // settings.json is the only durable state: completion must survive a
        // relaunch, the load-local fresh-install marker must not leak into it.
        var saved = new Settings { OnboardingCompleted = true };
        var json = JsonSerializer.Serialize(saved, SettingsJsonContext.Default.Settings);

        Assert.Contains(nameof(Settings.OnboardingCompleted), json);
        Assert.DoesNotContain(nameof(Settings.FreshInstall), json);

        var reloaded = JsonSerializer.Deserialize(json, SettingsJsonContext.Default.Settings)!;
        Assert.True(reloaded.OnboardingCompleted);
        Assert.False(reloaded.FreshInstall);
    }

    private static JsonElement Parsed(string json) => JsonDocument.Parse(json).RootElement;
}
