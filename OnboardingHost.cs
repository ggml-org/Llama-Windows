using System.Diagnostics;
using LlamaApp.Common;
using LlamaApp.Llama;

namespace LlamaApp.Views;

/// <summary>
/// The verdict of the model-fit preflight: whether the model's estimated
/// footprint fits this machine (<see cref="MemoryFitResult.Fits"/>) and the
/// one-line detail behind the decision (<see cref="MemoryFitResult.Details"/>)
/// — shown verbatim when the check blocks a download.
/// </summary>
public sealed record ModelFitCheck(bool Fits, string Details);

/// <summary>
/// The operations the first-run onboarding needs from the app around it:
/// one llama.cpp install attempt with full outcome reporting, starting the
/// local server, the runtime-recovery download/launch and vendor download
/// page, loading the curated starter cards, the disk-space and memory
/// preflights for one model download, and downloading/loading one
/// model. This is the seam that
/// keeps <see cref="OnboardingViewModel"/> testable without WinUI, a process,
/// or the network: the window plugs in <see cref="OnboardingHost"/> (the real
/// APIs), tests plug in a fake.
/// </summary>
public interface IOnboardingHost
{
    /// <summary>Reuse an installed binary only if it meets the launch version floor.</summary>
    Task<bool> TryUseInstalledRuntimeAsync(CancellationToken cancel);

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

    /// <summary>Starts or adopts the server, preserving its diagnostic on failure.</summary>
    Task<(bool Started, string? Failure)> StartServerAsync(CancellationToken cancel);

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

    /// <summary>
    /// Disk-space preflight for one model download (see
    /// <see cref="DiskSpace.HasEnoughSpace"/>): false only when the cache
    /// drive is known to be too small for <paramref name="sizeBytes"/>.
    /// <paramref name="freeBytes"/> receives the probe result for messaging;
    /// an unknown size (0) or a failed probe never blocks.
    /// </summary>
    bool HasEnoughDiskSpace(ulong sizeBytes, out long freeBytes);

    /// <summary>
    /// Memory preflight for one model download (see
    /// <see cref="LlamaManager.CheckModelFitAsync"/>): whether the model's
    /// estimated footprint fits this machine, with the one-line detail
    /// behind the verdict. Unknown inputs fail open, never block.
    /// </summary>
    Task<ModelFitCheck> CheckModelFitAsync(
        string parameters, string? quant, ulong sizeBytes, CancellationToken cancel);

    /// <summary>Fresh server state for the requested build, if known.</summary>
    Task<LlamaManager.ServerModel?> FindModelAsync(IModel model, CancellationToken cancel);

    /// <summary>Downloads one model through the running server.</summary>
    Task<bool> DownloadModelAsync(
        IModel model,
        IProgress<ModelDownloadProgress>? progress,
        CancellationToken cancel);

    /// <summary>Loads one downloaded model into the running server.</summary>
    Task<bool> LoadModelAsync(IModel model, IProgress<double>? progress, CancellationToken cancel);

    /// <summary>
    /// Confirms that a load the server ACCEPTED actually happened: waits
    /// until the running server's model list reports
    /// <paramref name="model"/>'s exact <see cref="IModel.ServerModelId"/> as
    /// loaded (or sleeping — it wakes transparently), polling about every
    /// 500ms. False when the model is still not resident once
    /// <paramref name="timeout"/> expires or <paramref name="cancel"/> fires.
    /// </summary>
    Task<bool> WaitForModelLoadedAsync(IModel model, TimeSpan timeout, CancellationToken cancel);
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
    public Task<bool> TryUseInstalledRuntimeAsync(CancellationToken cancel)
        => LlamaManager.Shared.TryUseInstalledRuntimeAsync(cancel);

    public Task<InstallRunResult> InstallAsync(
        InstallAttemptOptions options,
        IProgress<InstallOutput>? progress,
        CancellationToken cancel)
        => LlamaManager.Shared.InstallWithResultAsync(options, progress, cancel);

    public async Task<(bool Started, string? Failure)> StartServerAsync(CancellationToken cancel)
    {
        var manager = LlamaManager.Shared;
        var started = await manager.StartServerAsync(cancel);
        return (started, started ? null : manager.FailureMessage);
    }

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

    public bool HasEnoughDiskSpace(ulong sizeBytes, out long freeBytes)
        => DiskSpace.HasEnoughSpace(Settings.Current.CacheDirectory, sizeBytes, out freeBytes);

    public async Task<ModelFitCheck> CheckModelFitAsync(
        string parameters, string? quant, ulong sizeBytes, CancellationToken cancel)
    {
        var fit = await LlamaManager.Shared.CheckModelFitAsync(parameters, quant, sizeBytes, cancel);
        return new ModelFitCheck(fit.Fits, fit.Details);
    }

    public async Task<LlamaManager.ServerModel?> FindModelAsync(IModel model, CancellationToken cancel)
        => FindModel(await LlamaManager.Shared.GetModelsForDownloadAsync(cancel), model.ServerModelId);

    internal static LlamaManager.ServerModel? FindModel(
        IReadOnlyList<LlamaManager.ServerModel> models, string id)
    {
        // Only a download in flight may have a bare repo id. Never mistake
        // a different quant or an unqualified local alias for this build.
        var separator = id.LastIndexOf(':');
        LlamaManager.ServerModel? pending = null;
        foreach (var candidate in models)
        {
            if (string.Equals(candidate.Id, id, StringComparison.OrdinalIgnoreCase)) return candidate;
            if (candidate.IsDownloading && separator > 0 &&
                id.AsSpan(0, separator).Equals(candidate.Id, StringComparison.OrdinalIgnoreCase))
                pending = candidate;
        }
        return pending;
    }

    public Task<bool> DownloadModelAsync(
        IModel model,
        IProgress<ModelDownloadProgress>? progress,
        CancellationToken cancel)
        => LlamaManager.Shared.DownloadModelAsync(model, progress, cancel);

    public Task<bool> LoadModelAsync(IModel model, IProgress<double>? progress, CancellationToken cancel)
        => LlamaManager.Shared.LoadModelAsync(model, progress, contextLengthTokens: null, cancel);

    public async Task<bool> WaitForModelLoadedAsync(IModel model, TimeSpan timeout, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(model);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        budget.CancelAfter(timeout);
        try
        {
            while (!budget.IsCancellationRequested)
            {
                // A snapshot from before this load (or a previous server)
                // cannot confirm the accepted request. Bound the fetch too.
                // Unlike a preflight, this read cannot start a second transfer.
                // A failed observation can simply be retried within the budget.
                var current = FindModel(await LlamaManager.Shared.GetModelsAsync(budget.Token), model.ServerModelId);
                if (budget.IsCancellationRequested || current?.IsFailed == true) return false;
                if (current?.IsLoaded == true) return true;
                await Task.Delay(500, budget.Token);
            }
        }
        catch (OperationCanceledException) when (budget.IsCancellationRequested)
        {
            return false;
        }
        return false;
    }
}
