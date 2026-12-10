using System.Diagnostics;
using LlamaApp.Common;
using LlamaApp.Llama;

namespace LlamaApp.Views;

/// <summary>
/// The operations the first-run onboarding needs from the app around it:
/// one llama.cpp install attempt with full outcome reporting, starting the
/// local server, the runtime-recovery download/launch and vendor download
/// page, loading the curated starter cards, and downloading/loading one
/// model. This is the seam that
/// keeps <see cref="OnboardingViewModel"/> testable without WinUI, a process,
/// or the network: the window plugs in <see cref="OnboardingHost"/> (the real
/// APIs), tests plug in a fake.
/// </summary>
public interface IOnboardingHost
{
    /// <summary>
    /// One <c>install.ps1</c> attempt (see
    /// <see cref="LlamaManager.InstallWithResultAsync"/>): the first
    /// onboarding attempt passes <see cref="InstallAttemptOptions.RequireRuntime"/>,
    /// the retry leaves it off (the variable is removed from the child
    /// environment). Live lines arrive through <paramref name="progress"/>;
    /// the returned result keeps the real exit code and both streams.
    /// </summary>
    Task<InstallRunResult> InstallAsync(
        InstallAttemptOptions options,
        IProgress<InstallOutput>? progress,
        CancellationToken cancel);

    /// <summary>Starts (or adopts) the local llama server.</summary>
    Task<bool> StartServerAsync(CancellationToken cancel);

    /// <summary>
    /// The runtime installer choices for an output classification
    /// (<see cref="InstallRuntimeGuidance.Options(RuntimeVendor)"/> on the
    /// running machine's architecture).
    /// </summary>
    IReadOnlyList<RuntimeInstallerOption> RuntimeOptions(RuntimeVendor vendor);

    /// <summary>
    /// Resolves runtime choices asynchronously, including NVIDIA's latest
    /// official Windows network-installer metadata when available.
    /// </summary>
    Task<IReadOnlyList<RuntimeInstallerOption>> RuntimeOptionsAsync(
        RuntimeVendor vendor, CancellationToken cancel);

    /// <summary>
    /// Downloads and launches one runtime installer
    /// (<see cref="RuntimeInstaller.DownloadAndLaunchAsync"/>). A result of
    /// <see cref="RuntimeInstallOutcome.OpenedEulaInBrowser"/> means the
    /// "download" was a license page: it was opened in the browser and the
    /// rest is up to the user.
    /// </summary>
    Task<RuntimeInstallResult> DownloadRuntimeAsync(
        RuntimeInstallerOption option,
        IProgress<RuntimeDownloadProgress>? progress,
        CancellationToken cancel);

    /// <summary>
    /// Opens the vendor's runtime download page in the user's default
    /// browser — the recovery's manual alternative to downloading and
    /// launching the installer here. False when the page could not be
    /// opened.
    /// </summary>
    bool OpenRuntimeDownloadPage(Uri url);

    /// <summary>The curated starter cards from the remote catalog.</summary>
    Task<IReadOnlyList<OnboardingModelCard>> LoadModelCardsAsync(CancellationToken cancel);

    /// <summary>Downloads one model through the running server.</summary>
    Task<bool> DownloadModelAsync(
        IModel model,
        IProgress<ModelDownloadProgress>? progress,
        CancellationToken cancel);

    /// <summary>Loads one downloaded model into the running server.</summary>
    Task<bool> LoadModelAsync(IModel model, IProgress<double>? progress, CancellationToken cancel);
}

/// <summary>
/// The real <see cref="IOnboardingHost"/>: a thin adapter over the app's
/// existing APIs (<see cref="LlamaManager.Shared"/>,
/// <see cref="InstallRuntimeGuidance"/>, <see cref="RuntimeInstaller"/>,
/// <see cref="OnboardingModelCards"/>) — no second install path, no second
/// catalog, no device probing.
/// </summary>
public sealed class OnboardingHost : IOnboardingHost
{
    public Task<InstallRunResult> InstallAsync(
        InstallAttemptOptions options,
        IProgress<InstallOutput>? progress,
        CancellationToken cancel)
        => LlamaManager.Shared.InstallWithResultAsync(options, progress, cancel);

    public Task<bool> StartServerAsync(CancellationToken cancel)
        => LlamaManager.Shared.StartServerAsync(cancel);

    public IReadOnlyList<RuntimeInstallerOption> RuntimeOptions(RuntimeVendor vendor)
        => InstallRuntimeGuidance.Options(vendor);

    public Task<IReadOnlyList<RuntimeInstallerOption>> RuntimeOptionsAsync(
        RuntimeVendor vendor, CancellationToken cancel)
        => InstallRuntimeGuidance.OptionsAsync(vendor, cancel);

    public Task<RuntimeInstallResult> DownloadRuntimeAsync(
        RuntimeInstallerOption option,
        IProgress<RuntimeDownloadProgress>? progress,
        CancellationToken cancel)
        => RuntimeInstaller.DownloadAndLaunchAsync(option, progress, cancel);

    public bool OpenRuntimeDownloadPage(Uri url)
    {
        ArgumentNullException.ThrowIfNull(url);
        try
        {
            // Shell-execute the URL: the user's default browser opens the
            // vendor's page — the app neither renders nor downloads it.
            Process.Start(new ProcessStartInfo(url.AbsoluteUri) { UseShellExecute = true });
            return true;
        }
        catch
        {
            return false;
        }
    }

    public Task<IReadOnlyList<OnboardingModelCard>> LoadModelCardsAsync(CancellationToken cancel)
        => OnboardingModelCards.LoadAsync(cancel);

    public Task<bool> DownloadModelAsync(
        IModel model,
        IProgress<ModelDownloadProgress>? progress,
        CancellationToken cancel)
        => LlamaManager.Shared.DownloadModelAsync(model, progress, cancel);

    public Task<bool> LoadModelAsync(IModel model, IProgress<double>? progress, CancellationToken cancel)
        => LlamaManager.Shared.LoadModelAsync(model, progress, contextLengthTokens: null, cancel);
}
