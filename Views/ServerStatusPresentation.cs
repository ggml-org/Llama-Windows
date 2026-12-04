using LlamaApp.Llama;

namespace LlamaApp.Views
{
    /// <summary>
    /// Pure mapping from the llama server's state to the footer's status
    /// indicator — the dot color, its tooltip, whether the dot gently pulses,
    /// and whether the relaunch button is shown. Kept separate from
    /// <see cref="MainWindow"/> so the rules are unit-testable (no XAML
    /// objects involved: <see cref="Windows.UI.Color"/> is a plain struct).
    /// </summary>
    public static class ServerStatusPresentation
    {
        /// <summary>The rendered footer status: dot color, dot tooltip,
        /// relaunch-button visibility, and whether the dot gently pulses —
        /// only an active in-place llama.cpp runtime update pulses.</summary>
        public readonly record struct Description(
            Windows.UI.Color Dot, string ToolTip, bool CanRelaunch, bool ShouldPulse);

        // GitHub-style palette; the red matches the delete flyout's #F85149.
        // The struct is initialized field-by-field rather than via
        // Microsoft.UI.ColorHelper.FromArgb on purpose: ColorHelper is a WinRT
        // projected class that needs the Windows App SDK runtime, which the
        // plain unit-test host doesn't have ("class not registered") — the
        // Color struct itself is pure managed data.
        private static readonly Windows.UI.Color Green =
            new() { A = 255, R = 0x3F, G = 0xB9, B = 0x50 };
        private static readonly Windows.UI.Color Amber =
            new() { A = 255, R = 0xD2, G = 0x99, B = 0x22 };
        // Warm yellow-orange (#FFB020) for the in-place runtime-update pulse,
        // deliberately distinct from Amber so it never reads as "starting" or
        // "installing".
        private static readonly Windows.UI.Color UpdateOrange =
            new() { A = 255, R = 0xFF, G = 0xB0, B = 0x20 };
        private static readonly Windows.UI.Color Red =
            new() { A = 255, R = 0xF8, G = 0x51, B = 0x49 };
        private static readonly Windows.UI.Color Gray =
            new() { A = 255, R = 0x8B, G = 0x94, B = 0x9E };

        /// <summary>
        /// Maps <paramref name="status"/> (plus <paramref name="installState"/>
        /// for the two cases the server state alone can't express — an active
        /// in-place llama.cpp runtime update, and a failed first-run install)
        /// to the footer rendering.
        /// <para>An active runtime update — <c>installState == Installing</c>
        /// with <paramref name="runtimeAlreadyInstalled"/> — outranks every
        /// server state: mid-update the snapshot is stale (still Failed from
        /// the crash the update replaces, or still Running from the old
        /// binary), and the update is what the user must see. It renders the
        /// warm yellow-orange dot, gently pulses it
        /// (<see cref="Description.ShouldPulse"/> — the only pulsing case),
        /// keeps the "updating llama.cpp" tooltip with its warning suffix,
        /// and hides the relaunch button.</para>
        /// <para>Every other state keeps the steady dot. The relaunch button
        /// shows only when the server is down through no transient cause:
        /// crashed (<see cref="LlamaManager.ServerState.Failed"/>) or a failed
        /// install. It never shows during the startup
        /// Stopped → Starting → Running sequence, so it doesn't flash at
        /// launch.</para>
        /// <para><paramref name="failureMessage"/> is
        /// <see cref="LlamaManager.FailureMessage"/> — the user-facing reason
        /// behind a Failed state. It was set by the manager but never read
        /// anywhere; the dot's tooltip is the one place a user goes to ask
        /// "why is it red?", so the reason is included there.</para>
        /// <para><paramref name="suspendedPresetOption"/> is
        /// <see cref="UserModelOverrides.SuspendedOption"/> — the option the
        /// server refused, which suspended the per-model preset overrides. It
        /// is a warning, kept separate from <paramref name="failureMessage"/>:
        /// when the server is running it turns the dot amber and the tooltip
        /// says the server is running as-is (no relaunch); when the server is
        /// down the failure rendering stands unchanged and the warning is
        /// appended beside the failure reason.</para>
        /// </summary>
        public static Description Describe(
            LlamaManager.ServerState status,
            LlamaManager.InstallState installState,
            string? failureMessage = null,
            bool runtimeAlreadyInstalled = false,
            string? suspendedPresetOption = null)
        {
            var detail = Sanitize(failureMessage);
            // The suspended option is a CLI option name, not a message — trim
            // and truncate only (Sanitize would sentence-case it with a period).
            var warning = suspendedPresetOption?.Trim();
            if (string.IsNullOrEmpty(warning)) warning = null;
            else if (warning.Length > 120) warning = warning[..120] + "…";
            // An in-place runtime update outranks the server snapshot (see the
            // summary): the snapshot stays stale until the update settles into
            // its outcome, so the update — pulsing — is what shows.
            if (installState == LlamaManager.InstallState.Installing && runtimeAlreadyInstalled)
                return new(UpdateOrange, "llama server: updating llama.cpp…" + WarningSuffix(warning), false, true);
            return status switch
            {
                LlamaManager.ServerState.Running =>
                    warning is null
                        ? new(Green, "llama server: running", false, false)
                        : new(Amber,
                            $"llama server: running — model overrides are ignored because {warning} is not a known option in {UserModelOverrides.FileName}. Fix it in Settings → Llama; the server keeps running without a relaunch.",
                            false, false),
                LlamaManager.ServerState.Starting =>
                    new(Amber, "llama server: starting…" + WarningSuffix(warning), false, false),
                LlamaManager.ServerState.Failed =>
                    new(Red,
                        (detail is null
                            ? "llama server: not running (crashed or failed to start) — use the relaunch button"
                            : $"llama server: not running — {detail} Use the relaunch button.")
                        + WarningSuffix(warning),
                        true, false),
                _ => installState switch
                {
                    // First-run binary install: amber, and say what's happening —
                    // the download can be hundreds of MB and otherwise has no
                    // progress indication anywhere in the app. Steady dot: a
                    // fresh install is not an update.
                    LlamaManager.InstallState.Installing =>
                        new(Amber, "llama server: installing llama.cpp — the first run can take a few minutes…" + WarningSuffix(warning), false, false),
                    LlamaManager.InstallState.Failed =>
                        new(Gray,
                            (detail is null
                                ? "llama server: stopped (install failed) — use the relaunch button"
                                : $"llama server: stopped — install failed: {detail} Use the relaunch button.")
                            + WarningSuffix(warning),
                            true, false),
                    _ => new(Gray, "llama server: stopped" + WarningSuffix(warning), false, false),
                },
            };
        }

        /// <summary>
        /// The tooltip fragment naming the suspended preset override warning,
        /// appended to tooltips that have nothing to say about it. Empty when
        /// there is no warning, keeping the no-warning tooltips byte-for-byte
        /// identical to the warning-free rendering.
        /// </summary>
        private static string WarningSuffix(string? warning) =>
            warning is null
                ? ""
                : $" Note: model overrides are ignored because {warning} is not a known option in {UserModelOverrides.FileName}.";

        /// <summary>
        /// Prepares a raw failure message for a tooltip: first line only
        /// (an install exception can span several), truncated, and guaranteed
        /// to end with a period so the "Use the relaunch button." follow-up
        /// reads as a separate sentence. Null/blank → null (no detail).
        /// </summary>
        private static string? Sanitize(string? message)
        {
            if (string.IsNullOrWhiteSpace(message)) return null;
            var firstLine = message.Split('\n')[0].Trim().TrimEnd('\r');
            const int Max = 120;
            if (firstLine.Length > Max)
                firstLine = firstLine[..Max] + "…";
            return firstLine.EndsWith('.') || firstLine.EndsWith('…')
                ? firstLine
                : firstLine + ".";
        }
    }
}
