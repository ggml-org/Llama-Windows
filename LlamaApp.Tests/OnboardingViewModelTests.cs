using System.Runtime.InteropServices;
using LlamaApp.Common;
using LlamaApp.Llama;
using LlamaApp.Views;
using Xunit;

namespace LlamaApp.Tests;

/// <summary>
/// Unit tests for the first-run onboarding ViewModel
/// (<see cref="OnboardingViewModel"/>) against a fake
/// <see cref="IOnboardingHost"/> — no WinUI, process, or network. The
/// contracts that matter: installation stays strict until the user continues
/// from runtime recovery. Only retained stdout/stderr can suggest a missing
/// runtime; if the vendor is ambiguous, both choices are offered. Server
/// retries never reinstall. A runtime
/// download that opened a EULA page is an awaiting-user state, not a
/// success and not a failure; a retry whose output again points at a
/// missing runtime re-enters the recovery instead of stranding the user;
/// the model page downloads the card's
/// quant-qualified id with byte progress, loads it, and reports download/load
/// failures honestly; each download is preflighted for disk space and model
/// fit (an unknown size or a failed probe never blocks); a genuine
/// cancellation is a pause, never a failure,
/// while a request timeout is a retryable failure — never a fake
/// cancellation that dead-ends the page; completion is claimed only once the
/// server reports the model resident; "choose a different model" restores the
/// card choice from either failure stage without completing and holds the
/// busy guard until its queued transition applies, so a retry in the dispatch
/// gap never starts work on the old model; double-taps
/// are refused; and the "Open download page" action opens the guidance's
/// vendor page for the clicked choice from the retained streams, refusing
/// every state but the runtime recovery.
/// </summary>
public sealed class OnboardingViewModelTests
{
    private static readonly OnboardingModelCard CardA = NewCard(
        "LFM 3 Omni 2B", "ggml-org/lfm-3-omni-2b-GGUF", "Q4_K_M");
    private static readonly OnboardingModelCard CardB = NewCard(
        "Gemma 4 E4B", "ggml-org/gemma-4-E4B-it-GGUF", "Q4_0");

    /// <summary>A card with a known multi-GB size — the preflight subject.</summary>
    private static readonly OnboardingModelCard BigCard = NewCard(
        "Big Model", "ggml-org/big-model-GGUF", "Q4_K_M", sizeBytes: 5_000_000_000);

    private static OnboardingModelCard NewCard(
        string name, string repo, string quant, ulong sizeBytes = 0) => new()
    {
        Name = name,
        FamilyName = name,
        Parameters = "2B",
        Repo = repo,
        Quant = quant,
        Size = "1.4 GB",
        SizeBytes = sizeBytes,
        Description = "A small starter model.",
        Brand = "Test Brand",
        License = "Apache 2.0",
    };

    private static InstallRunResult InstallSuccess(InstallAttemptOptions options)
        => new(true, 0, "llama installed", "", options.RequireRuntime, null);

    private static InstallRunResult InstallExit(
        InstallAttemptOptions options, int exitCode, string stdout, string stderr, string? failure = null)
        => new(false, exitCode, stdout, stderr, options.RequireRuntime,
               failure ?? $"install.ps1 exited with code {exitCode}.\n{stderr}");

    /// <summary>
    /// An ordinary process failure reports the real code independently of
    /// the failure message. Runtime recovery is not a failure screen.
    /// </summary>
    private static void AssertExitCodeShown(OnboardingViewModel vm, int exitCode)
        => Assert.Matches(
            $@"(?<!\d){exitCode}(?!\d)",
            vm.ErrorTitle + "\n" + vm.StatusText);

    /// <summary>Runs the queued UI updates in order, as the production dispatcher would.</summary>
    private static void Drain(List<Action> queued)
    {
        while (queued.Count > 0)
        {
            var batch = queued.ToArray();
            queued.Clear();
            foreach (var update in batch) update();
        }
    }

    // ---- Page 1: install environment selection and recovery ----

    [Fact]
    public async Task NewWindow_WithCompatibleBinary_ReachesOfflineCatalogRecoveryWithoutReinstalling()
    {
        var host = new FakeHost
        {
            Installed = true,
            Cards = () => throw new IOException("Offline"),
        };
        var vm = new OnboardingViewModel(host);

        await vm.StartSetupAsync();

        Assert.Empty(host.Installs);
        Assert.Single(host.ServerStarts);
        Assert.Equal(OnboardingStage.CatalogFailed, vm.Stage);
        Assert.True(vm.ShowSkipModel);
        host.Cards = () => [CardA];
        await vm.RetryModelAsync();
        Assert.True(vm.CanSelectModel);
        Assert.Empty(host.Installs);
    }

    [Fact]
    public async Task FirstAttempt_RequiresRuntime_Retry_RemovesTheVariable()
    {
        var host = new FakeHost
        {
            // The strict first attempt exits nonzero → recovery; the retry
            // succeeds → server → page 2.
            Install = (options, _) => Task.FromResult(options.RequireRuntime
                ? InstallExit(options, 7, "", "no GPU runtime found")
                : InstallSuccess(options)),
        };
        var vm = new OnboardingViewModel(host);

        await vm.StartSetupAsync();

        Assert.True(Assert.Single(host.Installs).RequireRuntime);
        Assert.Equal(OnboardingStage.RuntimeRecovery, vm.Stage);
        Assert.False(vm.OnModelPage);

        await vm.RetrySetupAsync();

        // The retry runs WITHOUT the environment variable and advances only
        // after the server started.
        Assert.False(host.Installs[1].RequireRuntime);
        Assert.True(vm.OnModelPage);
        Assert.Equal(OnboardingStage.ChoosingModel, vm.Stage);
        Assert.Single(host.ServerStarts);
    }

    [Fact]
    public async Task StrictRuntimeExit_WithoutVendorEvidence_OffersBothChoicesWithoutAnError()
    {
        var host = new FakeHost
        {
            // Neither the probe nor the failure message identifies a vendor.
            Install = (options, _) => Task.FromResult(InstallExit(
                options, 111, "Probing CUDA...", "REQUIRE_RUNTIME is set, not falling back to another backend.",
                failure: "install.ps1 exited with code 111. cuda toolkit missing")),
        };
        var vm = new OnboardingViewModel(host);

        await vm.StartSetupAsync();

        Assert.Equal(RuntimeVendor.Unknown, Assert.Single(host.RequestedVendors));
        Assert.Equal(2, vm.RuntimeChoices.Count);
        Assert.Equal(OnboardingStage.RuntimeRecovery, vm.Stage);
        Assert.True(vm.ShowRuntimeChoices);
        Assert.False(vm.HasError);
        Assert.DoesNotContain("111", vm.StatusText);
        Assert.Contains("continue", vm.PrimaryActionText, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(111, "Probing CUDA...\nDownloading cuda-probe.exe...", "Failed to download")]
    [InlineData(111, "", "Arch not supported")]
    [InlineData(3, "plain output", "plain failure")]
    public async Task OrdinaryExit_DoesNotOfferRuntimeOrBypassStrictInstallOnRetry(
        int exitCode, string stdout, string stderr)
    {
        var host = new FakeHost
        {
            Install = (options, progress) =>
            {
                progress?.Report(new InstallOutput(stderr, IsError: true));
                return Task.FromResult(InstallExit(options, exitCode, stdout, stderr,
                    failure: "CUDA toolkit missing"));
            },
        };
        var vm = new OnboardingViewModel(host);
        await vm.StartSetupAsync();

        Assert.Equal(OnboardingStage.SetupFailed, vm.Stage);
        AssertExitCodeShown(vm, exitCode);
        Assert.Empty(host.RequestedVendors);
        Assert.False(vm.ShowRuntimePanel);

        var gate = new TaskCompletionSource<InstallRunResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Install = (_, _) => gate.Task;
        var retry = vm.RunPrimaryActionAsync();
        Assert.True(host.Installs[1].RequireRuntime);
        Assert.Empty(vm.InstallLog);
        Assert.False(vm.HasError);
        gate.SetResult(InstallSuccess(host.Installs[1]));
        await retry;
        Assert.Equal(OnboardingStage.ChoosingModel, vm.Stage);
    }

    [Fact]
    public async Task NvidiaOutput_OffersTheCudaChoice_AmdOutput_OffersTheHipChoice()
    {
        var nvidiaHost = new FakeHost
        {
            Install = (options, _) => Task.FromResult(InstallExit(
                options, 1, "", "ggml_cuda_init: CUDA driver missing")),
        };
        var nvidiaVm = new OnboardingViewModel(nvidiaHost);
        await nvidiaVm.StartSetupAsync();
        Assert.Equal(RuntimeVendor.Nvidia, Assert.Single(nvidiaHost.RequestedVendors));
        var cuda = Assert.Single(nvidiaVm.RuntimeChoices);
        Assert.Equal("NVIDIA CUDA", cuda.Title);
        Assert.Equal(RuntimeVendor.Nvidia, cuda.Option.Vendor);

        var amdHost = new FakeHost
        {
            Install = (options, _) => Task.FromResult(InstallExit(
                options, 1, "hipErrorNoBinaryForGpu: no HIP runtime", "")),
        };
        var amdVm = new OnboardingViewModel(amdHost);
        await amdVm.StartSetupAsync();
        Assert.Equal(RuntimeVendor.Amd, Assert.Single(amdHost.RequestedVendors));
        var hip = Assert.Single(amdVm.RuntimeChoices);
        Assert.Equal("AMD HIP / ROCm", hip.Title);
        Assert.Equal(RuntimeVendor.Amd, hip.Option.Vendor);
    }

    [Fact]
    public async Task RetryAction_ReinstallsWithoutRuntime_ThenStartsServer_AndAdvancesOnlyOnSuccess()
    {
        var host = new FakeHost
        {
            // The strict first attempt exits nonzero; every retry succeeds —
            // except the server refuses to start at first.
            Install = (options, _) => Task.FromResult(options.RequireRuntime
                ? InstallExit(options, 111, "AMD GPU detected, but the HIP SDK is not installed.", "")
                : InstallSuccess(options)),
            StartServer = () => Task.FromResult(false),
            ServerFailure = "Port 9931 is already in use.",
        };
        var vm = new OnboardingViewModel(host);

        await vm.StartSetupAsync();
        Assert.Equal(OnboardingStage.RuntimeRecovery, vm.Stage);

        // Continuing allows fallback, but the server must start before page 2.
        await vm.RunPrimaryActionAsync();
        Assert.False(host.Installs[1].RequireRuntime);
        Assert.Equal(OnboardingStage.SetupFailed, vm.Stage);
        Assert.True(vm.HasError);
        Assert.Equal(host.ServerFailure, vm.ErrorText);
        Assert.False(vm.OnModelPage);

        // Retrying starts only the server. Stale page-one commands do nothing.
        host.StartServer = () => Task.FromResult(true);
        await vm.RunPrimaryActionAsync();
        Assert.Equal(OnboardingStage.ChoosingModel, vm.Stage);
        Assert.True(vm.OnModelPage);
        await vm.StartSetupAsync();
        await vm.RetrySetupAsync();
        Assert.Equal(2, host.Installs.Count);
        Assert.Equal(2, host.ServerStarts.Count);
    }

    [Fact]
    public async Task ServerTimeout_CanRetryOnlyTheServer_WithoutStaleErrors()
    {
        var host = new FakeHost { StartServer = () => throw new OperationCanceledException() };
        var vm = new OnboardingViewModel(host);
        await vm.StartSetupAsync();

        Assert.Equal(OnboardingStage.SetupFailed, vm.Stage);
        Assert.Contains("timed out", vm.ErrorText);

        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.StartServer = () => gate.Task;
        var retry = vm.RetrySetupAsync();
        Assert.Equal(OnboardingStage.StartingServer, vm.Stage);
        Assert.False(vm.HasError);
        Assert.Single(host.Installs);
        gate.SetResult(true);
        await retry;
        Assert.Equal(OnboardingStage.ChoosingModel, vm.Stage);
    }

    [Fact]
    public async Task RetryInstallFailure_ShowsError_WithRetryPath_NotAnAutomaticLoop()
    {
        var attempts = 0;
        var host = new FakeHost
        {
            Install = (options, _) =>
            {
                attempts++;
                return Task.FromResult(InstallExit(options, 5, "", "still broken"));
            },
        };
        var vm = new OnboardingViewModel(host);

        await vm.StartSetupAsync();
        await vm.RetrySetupAsync();

        // Exactly one install per user action — nothing loops on its own.
        Assert.Equal(2, attempts);
        Assert.Equal(OnboardingStage.SetupFailed, vm.Stage);
        AssertExitCodeShown(vm, 5);
        Assert.True(vm.HasError);

        await vm.RetrySetupAsync();
        Assert.Equal(3, attempts);
    }

    [Fact]
    public async Task InstallLines_Stream_Live_StdoutAndStderr()
    {
        var host = new FakeHost
        {
            Install = (options, progress) =>
            {
                progress?.Report(new InstallOutput("downloading llama.cpp", IsError: false));
                progress?.Report(new InstallOutput("warning: no GPU detected", IsError: true));
                return Task.FromResult(InstallSuccess(options));
            },
        };
        var vm = new OnboardingViewModel(host);

        await vm.StartSetupAsync();

        Assert.Equal(2, vm.InstallLog.Count);
        Assert.Equal("downloading llama.cpp", vm.InstallLog[0].Text);
        Assert.True(vm.InstallLog[0].IsStandard);
        Assert.Equal("warning: no GPU detected", vm.InstallLog[1].Text);
        Assert.True(vm.InstallLog[1].IsError);
    }

    [Fact]
    public async Task PreProcessFailure_IsAnOrdinarySetupFailure_NeverARuntimeExit()
    {
        var host = new FakeHost
        {
            // ExitCode -1 is the contract's "no exit code exists" sentinel:
            // PowerShell never ran (the script download failed), so there is
            // no exit code to report and no runtime story to tell.
            Install = (options, _) => Task.FromResult(new InstallRunResult(
                false, -1, "", "", options.RequireRuntime,
                "The install script download failed (HTTP 404 Not Found).")),
        };
        var vm = new OnboardingViewModel(host);

        await vm.StartSetupAsync();

        Assert.Equal(OnboardingStage.SetupFailed, vm.Stage);
        Assert.Equal("The llama.cpp setup failed before the installer ran", vm.ErrorTitle);
        Assert.DoesNotContain("exited with code", vm.ErrorTitle + vm.StatusText);
        Assert.Contains("HTTP 404", vm.ErrorText);
        // No process exit → no runtime recovery: nothing is classified and no
        // vendor choices are offered.
        Assert.Empty(host.RequestedVendors);
        Assert.Empty(vm.RuntimeChoices);
        Assert.False(vm.ShowRuntimeChoices);
    }

    [Fact]
    public async Task ZeroExitVerificationFailure_SaysUnverified_NotExitedWithCodeZero()
    {
        var host = new FakeHost
        {
            // The script exited 0 but the post-install binary/version proof
            // failed: "exited with code 0" would read like success.
            Install = (options, _) => Task.FromResult(new InstallRunResult(
                false, 0, "install script ok", "", options.RequireRuntime,
                "Install script succeeded but 'llama' was not found on PATH.")),
        };
        var vm = new OnboardingViewModel(host);

        await vm.StartSetupAsync();

        Assert.Equal(OnboardingStage.SetupFailed, vm.Stage);
        Assert.Contains("could not be verified", vm.ErrorTitle);
        Assert.DoesNotContain("exited with code", vm.ErrorTitle + vm.StatusText);
        Assert.Contains("not found on PATH", vm.ErrorText);
        // A zero exit is not a runtime-recovery exit either.
        Assert.Empty(host.RequestedVendors);
        Assert.False(vm.ShowRuntimeChoices);
    }

    // ---- Runtime recovery ----

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RuntimeLookupFailure_UsesBundledOptionsUnlessCallerCancelled(bool timeout)
    {
        var host = new FakeHost
        {
            Install = (options, _) => Task.FromResult(InstallExit(options, 111, "", "CUDA runtime missing")),
            ResolveOptions = _ =>
            {
                if (timeout) throw new OperationCanceledException();
                throw new IOException();
            },
        };
        var vm = new OnboardingViewModel(host);
        await vm.StartSetupAsync();

        Assert.Equal(OnboardingStage.RuntimeRecovery, vm.Stage);
        Assert.Equal(RuntimeVendor.Nvidia, Assert.Single(vm.RuntimeChoices).Option.Vendor);
        Assert.False(vm.HasError);
    }

    [Fact]
    public async Task RuntimeLookupAndBundledOptionsFail_LeavesAnActionableStrictRetry()
    {
        var host = new FakeHost
        {
            Install = (options, _) => Task.FromResult(InstallExit(options, 111, "", "CUDA runtime missing")),
            ResolveOptions = _ => throw new IOException(),
            Options = _ => throw new InvalidOperationException("No installer available"),
        };
        var vm = new OnboardingViewModel(host);
        await vm.StartSetupAsync();

        Assert.Equal(OnboardingStage.SetupFailed, vm.Stage);
        Assert.Contains("No installer available", vm.ErrorText);
        host.Install = (options, _) => Task.FromResult(InstallSuccess(options));
        await vm.RetrySetupAsync();
        Assert.True(host.Installs[1].RequireRuntime);
        Assert.Equal(OnboardingStage.ChoosingModel, vm.Stage);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancelDuringRuntimeLookup_DiscardsResultsAndSkipsBundledOptions(bool throws)
    {
        var host = new FakeHost
        {
            Install = (options, _) => Task.FromResult(InstallExit(options, 111, "", "CUDA runtime missing")),
        };
        var vm = new OnboardingViewModel(host);
        host.ResolveOptions = vendor =>
        {
            vm.Cancel();
            if (throws) throw new OperationCanceledException();
            return InstallRuntimeGuidance.Options(vendor, Architecture.X64);
        };
        await vm.StartSetupAsync();

        Assert.Equal(OnboardingStage.Cancelled, vm.Stage);
        Assert.False(vm.HasError);
        Assert.Empty(vm.RuntimeChoices);
        Assert.Single(host.RequestedVendors);
    }

    [Fact]
    public async Task RuntimeDownload_Launched_IsAnAwaitingUserState_ThenRetryCompletes()
    {
        var host = new FakeHost
        {
            Install = (options, _) => Task.FromResult(options.RequireRuntime
                ? InstallExit(options, 4, "", "cuda runtime missing")
                : InstallSuccess(options)),
        };
        var vm = new OnboardingViewModel(host);
        await vm.StartSetupAsync();

        var choice = Assert.Single(vm.RuntimeChoices);
        await vm.InstallRuntimeAsync(choice.Option);

        Assert.Same(choice.Option, Assert.Single(host.RuntimeDownloads));
        Assert.Equal(OnboardingStage.AwaitingRuntimeInstall, vm.Stage);
        Assert.True(vm.ShowRecoveryStatus);
        Assert.False(vm.HasError);

        // Continue allows fallback whether or not the user ran the installer.
        await vm.RunPrimaryActionAsync();
        Assert.False(host.Installs[1].RequireRuntime);
        Assert.Equal(OnboardingStage.ChoosingModel, vm.Stage);
    }

    [Fact]
    public async Task RuntimeDownload_EulaPage_IsHonestAwaitingUser_NotAFailure()
    {
        var host = new FakeHost
        {
            Install = (options, _) => Task.FromResult(InstallExit(options, 4, "", "hip runtime missing")),
            Runtime = (_, _) => Task.FromResult(new RuntimeInstallResult(
                false, RuntimeInstallOutcome.OpenedEulaInBrowser, null,
                new Uri("https://www.amd.com/eula"),
                "The download is a license (EULA) page, not an installer: it has been opened in your browser — " +
                "the runtime installer downloads from there after you accept the license.")),
        };
        var vm = new OnboardingViewModel(host);
        await vm.StartSetupAsync();

        await vm.InstallRuntimeAsync(Assert.Single(vm.RuntimeChoices).Option);

        Assert.Equal(OnboardingStage.AwaitingRuntimeInstall, vm.Stage);
        Assert.False(vm.HasError);
        Assert.Contains("browser", vm.RecoveryStatusText);
    }

    [Fact]
    public async Task FailedRuntimeLaunch_ShowsTheSavedInstallerPath()
    {
        const string path = @"C:\Temp\cuda-installer.exe";
        var host = new FakeHost
        {
            Install = (options, _) => Task.FromResult(InstallExit(options, 111, "", "CUDA runtime missing")),
            Runtime = (_, _) => Task.FromResult(new RuntimeInstallResult(
                false, RuntimeInstallOutcome.Failed, path, null, "Launch cancelled")),
        };
        var vm = new OnboardingViewModel(host);
        await vm.StartSetupAsync();
        await vm.InstallRuntimeAsync(Assert.Single(vm.RuntimeChoices).Option);

        Assert.Contains(path, vm.ErrorText);
        Assert.Contains("Launch cancelled", vm.ErrorText);
        Assert.True(vm.ShowRuntimeChoices);
    }

    [Fact]
    public async Task RuntimeDownloadFailure_KeepsManualLinkAndAllowsACleanRetry()
    {
        var host = new FakeHost
        {
            Install = (options, _) => Task.FromResult(InstallExit(
                options, 4, "https://developer.nvidia.com/cuda-12-9-download", "cuda runtime missing")),
            Runtime = (_, progress) =>
            {
                progress?.Report(new RuntimeDownloadProgress(250, 1_000));
                return Task.FromResult(new RuntimeInstallResult(
                    false, RuntimeInstallOutcome.Failed, null, null, "HTTP 404 Not Found"));
            },
        };
        var vm = new OnboardingViewModel(host);
        await vm.StartSetupAsync();
        var choice = Assert.Single(vm.RuntimeChoices);
        await vm.InstallRuntimeAsync(choice.Option);

        Assert.Equal(OnboardingStage.RuntimeRecovery, vm.Stage);
        Assert.True(vm.ShowRuntimeChoices);
        Assert.False(vm.ShowRuntimeProgress);
        Assert.Contains("HTTP 404", vm.ErrorText);
        vm.OpenDownloadPage(choice);
        Assert.Equal(new Uri("https://developer.nvidia.com/cuda-12-9-download"),
            Assert.Single(host.OpenedDownloadPages));
        Assert.False(vm.HasError);

        host.Runtime = (_, _) => throw new OperationCanceledException();
        await vm.InstallRuntimeAsync(choice.Option);
        Assert.Equal(OnboardingStage.RuntimeRecovery, vm.Stage);
        Assert.Contains("timed out", vm.ErrorText);

        var gate = new TaskCompletionSource<RuntimeInstallResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Runtime = (_, _) => gate.Task;
        var retry = vm.InstallRuntimeAsync(choice.Option);
        Assert.False(vm.HasError);
        Assert.False(vm.ShowRuntimeChoices);
        Assert.True(vm.RuntimeProgressIndeterminate);
        Assert.Equal(0, vm.RuntimeProgressPercent);
        gate.SetResult(new RuntimeInstallResult(true, RuntimeInstallOutcome.Launched, "runtime.exe", null, null));
        await retry;
        Assert.Equal(OnboardingStage.AwaitingRuntimeInstall, vm.Stage);

        host.Install = (options, _) => Task.FromResult(InstallSuccess(options));
        await vm.RunPrimaryActionAsync();
        Assert.False(vm.ShowRuntimePanel);
        Assert.Empty(vm.RuntimeChoices);
        Assert.Empty(vm.RecoveryStatusText);
        Assert.Empty(vm.RuntimeProgressText);
    }

    [Fact]
    public async Task UnsupportedRuntime_DownloadIsInertButManualPageStillWorks()
    {
        var host = new FakeHost
        {
            Install = (options, _) => Task.FromResult(InstallExit(options, 111, "", "HIP runtime missing")),
            Options = vendor => InstallRuntimeGuidance.Options(vendor, Architecture.Arm64),
        };
        var vm = new OnboardingViewModel(host);
        await vm.StartSetupAsync();
        var choice = Assert.Single(vm.RuntimeChoices);
        await vm.InstallRuntimeAsync(choice.Option);
        Assert.Empty(host.RuntimeDownloads);
        Assert.Equal(OnboardingStage.RuntimeRecovery, vm.Stage);
        vm.OpenDownloadPage(choice);
        Assert.Equal(new Uri(InstallRuntimeGuidance.AmdHipEulaUrl), Assert.Single(host.OpenedDownloadPages));
    }

    [Fact]
    public async Task StaleRuntimeChoices_HideWithTheFlow_AndCannotStartDownloads()
    {
        var host = new FakeHost
        {
            Install = (options, _) => Task.FromResult(InstallExit(options, 4, "", "cuda runtime missing")),
        };
        var vm = new OnboardingViewModel(host);
        await vm.StartSetupAsync();

        Assert.Equal(OnboardingStage.RuntimeRecovery, vm.Stage);
        Assert.True(vm.ShowRuntimeChoices);
        var option = Assert.Single(vm.RuntimeChoices).Option;

        // A new attempt is a new state: the choices are stale before the
        // installer even runs.
        var gate = new TaskCompletionSource<InstallRunResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        host.Install = (_, _) => gate.Task;
        var retry = vm.RetrySetupAsync();
        Assert.Equal(OnboardingStage.Installing, vm.Stage);
        Assert.False(vm.ShowRuntimeChoices);
        gate.SetResult(InstallExit(new InstallAttemptOptions(RequireRuntime: false), 6, "", "still broken"));
        await retry;

        // The error state is not a recovery state: a stale button click
        // starts no download and moves nothing.
        Assert.Equal(OnboardingStage.SetupFailed, vm.Stage);
        Assert.False(vm.ShowRuntimeChoices);
        await vm.InstallRuntimeAsync(option);
        Assert.Empty(host.RuntimeDownloads);
        Assert.Equal(OnboardingStage.SetupFailed, vm.Stage);

        // Neither does one from the model page.
        host.Install = (options, _) => Task.FromResult(InstallSuccess(options));
        await vm.RetrySetupAsync();
        Assert.Equal(OnboardingStage.ChoosingModel, vm.Stage);
        await vm.InstallRuntimeAsync(option);
        Assert.Empty(host.RuntimeDownloads);
        Assert.Equal(OnboardingStage.ChoosingModel, vm.Stage);
    }

    [Fact]
    public async Task AwaitingRuntimeInstall_HidesTheStaleChoices()
    {
        var host = new FakeHost
        {
            Install = (options, _) => Task.FromResult(InstallExit(options, 4, "", "cuda runtime missing")),
        };
        var vm = new OnboardingViewModel(host);
        await vm.StartSetupAsync();
        Assert.True(vm.ShowRuntimeChoices);

        await vm.InstallRuntimeAsync(Assert.Single(vm.RuntimeChoices).Option);

        Assert.Equal(OnboardingStage.AwaitingRuntimeInstall, vm.Stage);
        Assert.False(vm.ShowRuntimeChoices);
    }

    [Fact]
    public async Task EulaAwaitingState_ShowsThePanelAndStatus_WhileHidingOnlyTheChoices()
    {
        var host = new FakeHost
        {
            Install = (options, _) => Task.FromResult(InstallExit(options, 4, "", "hip runtime missing")),
            Runtime = (_, progress) =>
            {
                progress?.Report(new RuntimeDownloadProgress(250, 1_000));
                return Task.FromResult(new RuntimeInstallResult(
                    false, RuntimeInstallOutcome.OpenedEulaInBrowser, null,
                    new Uri("https://www.amd.com/eula"),
                    "The download is a license (EULA) page, not an installer."));
            },
        };
        var vm = new OnboardingViewModel(host);
        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        await vm.StartSetupAsync();
        await vm.InstallRuntimeAsync(Assert.Single(vm.RuntimeChoices).Option);

        // The regression contract: the awaiting state hides ONLY the choices
        // list — the recovery panel and its status (plus the download's
        // progress record) stay on screen for the user to read.
        Assert.Equal(OnboardingStage.AwaitingRuntimeInstall, vm.Stage);
        Assert.True(vm.ShowRuntimePanel);
        Assert.True(vm.ShowRecoveryStatus);
        Assert.False(vm.ShowRuntimeChoices);
        Assert.True(vm.ShowRuntimeProgress);
        Assert.Equal("250 B / 1 KB", vm.RuntimeProgressText);
        Assert.False(vm.RuntimeProgressIndeterminate);
        // The panel is a real binding surface: it notifies on every flag flip.
        Assert.Contains(nameof(OnboardingViewModel.ShowRuntimePanel), changed);
    }

    [Fact]
    public async Task AwaitingRuntimeInstall_WithoutReportedProgress_SaysSo_NotStarting()
    {
        var host = new FakeHost
        {
            Install = (options, _) => Task.FromResult(InstallExit(options, 4, "", "cuda runtime missing")),
        };
        var vm = new OnboardingViewModel(host);
        await vm.StartSetupAsync();

        // The default runtime result reports no bytes: the kept progress line
        // must say that instead of a stale "Starting…".
        await vm.InstallRuntimeAsync(Assert.Single(vm.RuntimeChoices).Option);

        Assert.Equal(OnboardingStage.AwaitingRuntimeInstall, vm.Stage);
        Assert.True(vm.ShowRuntimePanel);
        Assert.True(vm.ShowRuntimeProgress);
        Assert.Equal("No download progress was reported.", vm.RuntimeProgressText);
    }

    [Fact]
    public async Task Retry_WithARealNonzeroRuntimeExit_ShowsTheRuntimeGuidanceAgain()
    {
        var host = new FakeHost
        {
            Install = (options, _) => Task.FromResult(InstallExit(
                options, 4, "", "cuda runtime missing")),
        };
        var vm = new OnboardingViewModel(host);

        await vm.StartSetupAsync();
        Assert.Equal(OnboardingStage.RuntimeRecovery, vm.Stage);
        Assert.True(vm.ShowRuntimePanel);

        // The new recovery replaces the old choices, even for the same vendor.
        var stale = Assert.Single(vm.RuntimeChoices);
        await vm.RunPrimaryActionAsync();
        await vm.InstallRuntimeAsync(stale.Option);
        vm.OpenDownloadPage(stale);
        Assert.Empty(host.RuntimeDownloads);
        Assert.Empty(host.OpenedDownloadPages);

        Assert.False(host.Installs[1].RequireRuntime);
        Assert.Equal(OnboardingStage.RuntimeRecovery, vm.Stage);
        Assert.True(vm.ShowRuntimeChoices);
        Assert.True(vm.ShowRuntimePanel);
        Assert.Equal("NVIDIA CUDA", Assert.Single(vm.RuntimeChoices).Title);
        Assert.False(vm.HasError);

        // Still exactly one install per user action — no automatic loop — and
        // the next retry can finish the flow.
        Assert.Equal(2, host.Installs.Count);
        host.Install = (options, _) => Task.FromResult(InstallSuccess(options));
        await vm.RunPrimaryActionAsync();
        Assert.Equal(3, host.Installs.Count);
        Assert.Equal(OnboardingStage.ChoosingModel, vm.Stage);
        Assert.False(vm.ShowRuntimePanel);
    }

    [Fact]
    public async Task Retry_WithANonRuntimeFailure_KeepsTheGenericError()
    {
        var host = new FakeHost
        {
            Install = (options, _) => Task.FromResult(options.RequireRuntime
                ? InstallExit(options, 4, "", "cuda runtime missing")
                : InstallExit(options, 9, "", "disk full")),
        };
        var vm = new OnboardingViewModel(host);
        await vm.StartSetupAsync();
        Assert.Equal(OnboardingStage.RuntimeRecovery, vm.Stage);

        await vm.RunPrimaryActionAsync();

        // The retry's output points at no runtime: the honest surface is the
        // generic failure with the real exit code — no vendor choices are
        // invented from an ordinary failure (and none are fetched for it).
        Assert.Equal(OnboardingStage.SetupFailed, vm.Stage);
        AssertExitCodeShown(vm, 9);
        Assert.False(vm.ShowRuntimeChoices);
        Assert.False(vm.ShowRuntimePanel);
        Assert.Single(host.RequestedVendors);
    }

    // ---- Recovery choice metadata (what the action buttons bind) ----

    [Fact]
    public void RuntimeChoice_ActionName_And_Download_Enablement_Come_From_The_Option()
    {
        var supported = new OnboardingRuntimeChoice(
            new RuntimeInstallerOption(RuntimeVendor.Nvidia, Architecture.X64,
                RuntimeInstallerSource.DirectDownload,
                new Uri("https://example.com/cuda.exe"),
                "Download NVIDIA's CUDA installer."),
            "NVIDIA CUDA", "Download NVIDIA's CUDA installer.");
        var eulaPage = new OnboardingRuntimeChoice(
            new RuntimeInstallerOption(RuntimeVendor.Amd, Architecture.X64,
                RuntimeInstallerSource.EulaPage,
                new Uri("https://example.com/hip-eula"),
                "AMD's HIP installer downloads from AMD's EULA page."),
            "AMD HIP / ROCm", "AMD's HIP installer downloads from AMD's EULA page.");
        var unsupported = new OnboardingRuntimeChoice(
            new RuntimeInstallerOption(RuntimeVendor.Amd, Architecture.Arm64,
                RuntimeInstallerSource.Unsupported, null,
                "AMD's HIP runtime is available for Windows x64 only."),
            "AMD HIP / ROCm", "AMD's HIP runtime is available for Windows x64 only.");

        Assert.True(supported.IsDownloadEnabled);
        Assert.Equal("Download & run the NVIDIA CUDA installer", supported.DownloadButtonName);
        // A vendor EULA page is still a download the user can start.
        Assert.True(eulaPage.IsDownloadEnabled);
        Assert.Equal("Download & run the AMD HIP / ROCm installer", eulaPage.DownloadButtonName);
        // Unsupported architecture: the action name stays, but the button
        // binds disabled — never an active download that could only fail.
        Assert.False(unsupported.IsDownloadEnabled);
        Assert.Equal("Download & run the AMD HIP / ROCm installer", unsupported.DownloadButtonName);
    }

    // ---- Page 2: starter model selection, download, load ----

    [Fact]
    public async Task ModelSelection_DownloadsQuantQualifiedId_ReportsProgress_ThenLoadsAndCompletes()
    {
        var host = new FakeHost();
        var vm = new OnboardingViewModel(host);
        await vm.StartSetupAsync();
        Assert.Equal(OnboardingStage.ChoosingModel, vm.Stage);
        Assert.Equal(2, vm.Cards.Count);

        var observedProgress = new List<(double Fraction, string Text)>();
        host.Download = (model, progress) =>
        {
            progress?.Report(new ModelDownloadProgress(model.ServerModelId, 250, 1000, Done: false, Failed: false));
            observedProgress.Add((vm.ModelProgressFraction, vm.ModelProgressText));
            return Task.FromResult(true);
        };
        host.Load = (model, progress) =>
        {
            progress?.Report(0.5);
            return Task.FromResult(true);
        };

        await vm.SelectCardAsync(vm.Cards[0]);

        // The card is adapted to the existing Repository/IModel contract and
        // downloaded by its quant-qualified id.
        var model = Assert.Single(host.Downloaded);
        Assert.Equal(CardA.ModelId, model.ServerModelId);
        Assert.Equal($"{CardA.Repo}:{CardA.Quant}", model.ServerModelId);
        Assert.Same(model, Assert.Single(host.Loaded));

        // Fraction and byte counts surfaced mid-download…
        var (fraction, text) = Assert.Single(observedProgress);
        Assert.Equal(0.25, fraction);
        Assert.Equal("250 B / 1 KB", text);

        // …and an honest completion state after the load.
        Assert.Equal(OnboardingStage.Complete, vm.Stage);
        Assert.True(vm.ShowCompletion);
        Assert.False(vm.ShowModelProgress);
        Assert.True(vm.ShowOverlay);
    }

    [Fact]
    public async Task DownloadFailure_ShowsError_NeverLoadsNeverCompletes()
    {
        var host = new FakeHost
        {
            Download = (model, progress) =>
            {
                progress?.Report(new ModelDownloadProgress(
                    model.ServerModelId, 0, 0, Done: false, Failed: true,
                    Message: "insufficient disk space"));
                return Task.FromResult(false);
            },
        };
        var vm = new OnboardingViewModel(host);
        await vm.StartSetupAsync();

        await vm.SelectCardAsync(vm.Cards[0]);

        Assert.Equal(OnboardingStage.DownloadFailed, vm.Stage);
        Assert.True(vm.HasError);
        Assert.Contains("insufficient disk space", vm.ErrorText);
        Assert.Empty(host.Loaded);
        Assert.False(vm.ShowCompletion);
    }

    [Fact]
    public async Task QueuedFailure_ShowsGuidanceForTheActualRejection_AndIgnoresLateProgress()
    {
        var queued = new List<Action>();
        IProgress<ModelDownloadProgress>? oldProgress = null;
        var host = new FakeHost
        {
            Download = (model, progress) =>
            {
                oldProgress = progress;
                progress!.Report(new ModelDownloadProgress(model.ServerModelId, 0, 0,
                    Done: false, Failed: true, Message: "Access denied", HttpStatus: 403));
                return Task.FromResult(false);
            }
        };
        var vm = new OnboardingViewModel(host, queued.Add);
        await vm.StartSetupAsync();
        Drain(queued);
        await vm.SelectCardAsync(CardA);
        Drain(queued);

        Assert.Contains("access token", vm.ErrorText);
        Assert.True(vm.ShowSkipModel);
        Assert.False(vm.ShowOverlay);

        // A late report from the first transfer cannot corrupt even the
        // same stage on a subsequent attempt.
        var transfer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Download = (model, progress) =>
        {
            progress!.Report(new ModelDownloadProgress(model.ServerModelId, 50, 100, false, false));
            return transfer.Task;
        };
        var retry = vm.RetryModelAsync();
        oldProgress!.Report(new ModelDownloadProgress(CardA.ModelId, 95, 100, false, false));
        Drain(queued);
        Assert.Equal(0.5, vm.ModelProgressFraction);
        Assert.False(vm.ShowSkipModel);
        transfer.SetResult(true);
        await retry;
        Drain(queued);
        Assert.True(vm.ShowCompletion);
        Assert.False(vm.ShowSkipModel);
    }

    [Theory]
    [InlineData("unloaded", true)]
    [InlineData("loaded", false)]
    [InlineData("sleeping", false)]
    [InlineData("loading", false)]
    public async Task ResumedSetup_ReusesTheExactCachedBuild_EvenWithoutSpaceForAnotherCopy(
        string status, bool loadNeeded)
    {
        var host = new FakeHost
        {
            Cards = () => [BigCard],
            Disk = _ => (false, 0),
            Fit = (_, _, _) => new ModelFitCheck(false, "not enough memory for a new download"),
            Models = [new() { Id = BigCard.ModelId, Status = status }]
        };
        var vm = new OnboardingViewModel(host);
        await vm.StartSetupAsync();
        await vm.SelectCardAsync(BigCard);

        Assert.True(vm.ShowCompletion);
        Assert.Empty(host.Downloaded);
        Assert.Empty(host.DiskChecks);
        Assert.Equal(loadNeeded ? 1 : 0, host.Loaded.Count);
    }

    [Fact]
    public async Task PartialModel_ResumesTheSelectedQuant_NotAnAlreadyLoadedVariant()
    {
        var host = new FakeHost
        {
            Models = [
                new() { Id = $"{CardA.Repo}:Q8_0", Status = "loaded" },
                new() { Id = CardA.Repo, Status = "unloaded" },
                new() { Id = CardA.ModelId, Status = "incomplete" }
            ]
        };
        var vm = new OnboardingViewModel(host);
        await vm.StartSetupAsync();
        await vm.SelectCardAsync(CardA);

        Assert.Equal(CardA.ModelId, Assert.Single(host.Downloaded).ServerModelId);
        Assert.Equal(CardA.ModelId, Assert.Single(host.Loaded).ServerModelId);
        Assert.True(vm.ShowCompletion);
    }

    [Fact]
    public async Task PartialModel_DoesNotRequireSpaceForASecondFullCopy()
    {
        var host = new FakeHost
        {
            Cards = () => [BigCard],
            Disk = _ => (false, 1_000_000_000),
            Models = [new() { Id = BigCard.ModelId, Status = "incomplete" }]
        };
        var vm = new OnboardingViewModel(host);
        await vm.StartSetupAsync();
        await vm.SelectCardAsync(BigCard);

        Assert.Equal(BigCard.ModelId, Assert.Single(host.Downloaded).ServerModelId);
        Assert.True(vm.ShowCompletion);
    }

    [Fact]
    public async Task LostProgressStream_ReplacesTheStalePercentageWithAStatus()
    {
        var host = new FakeHost();
        var vm = new OnboardingViewModel(host);
        await vm.StartSetupAsync();
        var resumed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Download = (model, progress) =>
        {
            progress!.Report(new(model.ServerModelId, 500, 1000, false, false));
            progress.Report(new(model.ServerModelId, 0, 0, false, false, "Waiting for confirmation"));
            return resumed.Task;
        };

        var download = vm.SelectCardAsync(CardA);
        Assert.True(vm.ModelProgressIndeterminate);
        Assert.Equal("Waiting for confirmation", vm.ModelProgressText);
        resumed.SetResult(true);
        await download;
        Assert.True(vm.ShowCompletion);
    }

    [Fact]
    public async Task ActiveBareRepoTransfer_IsNotDuplicated_AndRetryRefreshesTheListing()
    {
        var host = new FakeHost { Models = [new() { Id = CardA.Repo, Status = "downloading" }] };
        var vm = new OnboardingViewModel(host);
        await vm.StartSetupAsync();
        await vm.SelectCardAsync(CardA);

        Assert.True(vm.ShowModelRetry);
        Assert.Empty(host.Downloaded);
        Assert.Empty(host.Loaded);

        host.Models = [new() { Id = CardA.ModelId, Status = "unloaded" }];
        await vm.RetryModelAsync();

        Assert.True(vm.ShowCompletion);
        Assert.Empty(host.Downloaded);
        Assert.Single(host.Loaded);
    }

    [Fact]
    public async Task InsufficientDiskSpace_BlocksTheDownloadBeforeItStarts_NamingTheFreeSpace()
    {
        var host = new FakeHost
        {
            Cards = () => [BigCard],
            Disk = _ => (false, 1234),
        };
        var vm = new OnboardingViewModel(host);
        await vm.StartSetupAsync();

        await vm.SelectCardAsync(vm.Cards[0]);

        // Blocked before the download starts — the host never sees it — and
        // the error names the needed and free byte counts.
        Assert.Equal(OnboardingStage.DownloadFailed, vm.Stage);
        Assert.True(vm.HasError);
        Assert.Empty(host.Downloaded);
        Assert.Empty(host.Loaded);
        Assert.Contains("free", vm.ErrorText);
        Assert.Contains("1 KB", vm.ErrorText);
        Assert.Contains("5 GB", vm.ErrorText);
        Assert.False(vm.ShowCompletion);
    }

    [Fact]
    public async Task ModelThatDoesNotFit_BlocksTheDownloadBeforeItStarts_WithTheFitDetails()
    {
        var host = new FakeHost
        {
            Cards = () => [BigCard],
            Fit = (_, _, _) => new ModelFitCheck(false, "needs 30 GB; only 8 GB free"),
        };
        var vm = new OnboardingViewModel(host);
        await vm.StartSetupAsync();

        await vm.SelectCardAsync(vm.Cards[0]);

        Assert.Equal(OnboardingStage.DownloadFailed, vm.Stage);
        Assert.True(vm.HasError);
        Assert.Empty(host.Downloaded);
        Assert.Empty(host.Loaded);
        Assert.Contains("needs 30 GB; only 8 GB free", vm.ErrorText);
        Assert.False(vm.ShowCompletion);
    }

    [Fact]
    public async Task PreflightsPass_TheDownloadProceeds_AndCompletes()
    {
        var host = new FakeHost { Cards = () => [BigCard] };
        var vm = new OnboardingViewModel(host);
        await vm.StartSetupAsync();

        await vm.SelectCardAsync(vm.Cards[0]);

        // Both preflights ran against the card's real size and passed…
        Assert.Equal(BigCard.SizeBytes, Assert.Single(host.DiskChecks));
        // …and the download ran to completion.
        Assert.Single(host.Downloaded);
        Assert.Single(host.Loaded);
        Assert.Equal(OnboardingStage.Complete, vm.Stage);
        Assert.True(vm.ShowCompletion);
    }

    [Fact]
    public async Task UnknownSize_SkipsTheDiskCheck_NeverBlocks()
    {
        // The default cards carry no size — and a disk probe that would block
        // anything it saw must never run for them.
        var host = new FakeHost { Disk = _ => (false, 0) };
        var vm = new OnboardingViewModel(host);
        await vm.StartSetupAsync();

        await vm.SelectCardAsync(vm.Cards[0]);

        Assert.Empty(host.DiskChecks);
        Assert.Single(host.Downloaded);
        Assert.Equal(OnboardingStage.Complete, vm.Stage);
    }

    [Fact]
    public async Task LoadFailure_IsNotCompletion_AndRetryLoadsWithoutRedownloading()
    {
        var host = new FakeHost
        {
            Load = (_, _) => Task.FromResult(false),
        };
        var vm = new OnboardingViewModel(host);
        await vm.StartSetupAsync();

        await vm.SelectCardAsync(vm.Cards[0]);

        Assert.Equal(OnboardingStage.LoadFailed, vm.Stage);
        Assert.False(vm.ShowCompletion);
        Assert.Contains(CardA.Name, vm.ErrorTitle);
        Assert.Contains("without downloading", vm.DetailText);
        Assert.Single(host.Downloaded);

        // The retry reloads the already-downloaded model — no second download.
        host.Load = (_, _) => Task.FromResult(true);
        await vm.RetryModelAsync();

        Assert.Single(host.Downloaded);
        Assert.Equal(2, host.Loaded.Count);
        Assert.Equal(OnboardingStage.Complete, vm.Stage);
        Assert.True(vm.ShowCompletion);
    }

    [Fact]
    public async Task CatalogFailure_ShowsRetry_ThenLoadsTheCards()
    {
        var host = new FakeHost
        {
            Cards = () => throw new InvalidOperationException("catalog unreachable"),
        };
        var vm = new OnboardingViewModel(host);
        await vm.StartSetupAsync();

        Assert.Equal(OnboardingStage.CatalogFailed, vm.Stage);
        Assert.True(vm.HasError);
        Assert.True(vm.OnModelPage);

        host.Cards = () => [CardA];
        await vm.RetryModelAsync();

        Assert.Equal(OnboardingStage.ChoosingModel, vm.Stage);
        Assert.Equal(CardA, Assert.Single(vm.Cards));
    }

    [Fact]
    public async Task EmptyCatalog_IsARetryState_NotABlankPage()
    {
        var host = new FakeHost { Cards = () => [] };
        var vm = new OnboardingViewModel(host);

        await vm.StartSetupAsync();

        Assert.Equal(OnboardingStage.CatalogFailed, vm.Stage);
        Assert.True(vm.HasError);
        Assert.True(vm.ShowModelRetry);
    }

    [Fact]
    public async Task LoadingModel_IsIndeterminateUntilItsOwnProgressArrives()
    {
        var host = new FakeHost();
        var vm = new OnboardingViewModel(host);
        await vm.StartSetupAsync();

        var downloadEndedIndeterminate = false;
        var loadStartedIndeterminate = true;
        host.Download = (model, progress) =>
        {
            // A total-less download leaves the bar indeterminate when it ends.
            progress?.Report(new ModelDownloadProgress(model.ServerModelId, 100, 0, Done: false, Failed: false));
            downloadEndedIndeterminate = vm.ModelProgressIndeterminate;
            return Task.FromResult(true);
        };
        host.Load = (_, progress) =>
        {
            loadStartedIndeterminate = vm.ModelProgressIndeterminate;
            progress?.Report(0.5);
            return Task.FromResult(true);
        };

        await vm.SelectCardAsync(vm.Cards[0]);

        Assert.True(downloadEndedIndeterminate);
        Assert.True(loadStartedIndeterminate);
        Assert.False(vm.ModelProgressIndeterminate);
        Assert.Equal("50% loaded", vm.ModelProgressText);
        Assert.Equal(OnboardingStage.Complete, vm.Stage);
    }

    [Fact]
    public async Task CatalogTimeout_IsARetryableFailure_NeverAFakeCancellation()
    {
        // The catalog request timed out — the attempt token never fired, so
        // this is the stage's retryable failure, not a window-close pause.
        var host = new FakeHost
        {
            Cards = () => throw new OperationCanceledException(),
        };
        var vm = new OnboardingViewModel(host);
        await vm.StartSetupAsync();

        Assert.Equal(OnboardingStage.CatalogFailed, vm.Stage);
        Assert.True(vm.HasError);
        Assert.Contains("timed out", vm.ErrorText);

        host.Cards = () => [CardA];
        await vm.RetryModelAsync();

        Assert.Equal(OnboardingStage.ChoosingModel, vm.Stage);
    }

    [Fact]
    public async Task DownloadTimeout_IsARetryableFailure_AndTheRetrySucceeds()
    {
        var host = new FakeHost();
        var vm = new OnboardingViewModel(host);
        await vm.StartSetupAsync();

        host.Download = (_, _) => throw new OperationCanceledException();
        await vm.SelectCardAsync(vm.Cards[0]);

        // Retryable download failure — the model page keeps a retry, unlike
        // the dead-end "Cancelled" stage.
        Assert.Equal(OnboardingStage.DownloadFailed, vm.Stage);
        Assert.True(vm.HasError);
        Assert.True(vm.ShowModelRetry);
        Assert.Contains("timed out", vm.ErrorText);
        Assert.False(vm.ShowCompletion);

        host.Download = (model, progress) =>
        {
            progress?.Report(new ModelDownloadProgress(
                model.ServerModelId, 100, 100, Done: true, Failed: false, Message: "Download complete"));
            return Task.FromResult(true);
        };
        await vm.RetryModelAsync();

        Assert.Equal(OnboardingStage.Complete, vm.Stage);
        Assert.True(vm.ShowCompletion);
    }

    [Fact]
    public async Task LoadTimeout_IsARetryableFailure_AndTheRetryCompletes()
    {
        var host = new FakeHost();
        var vm = new OnboardingViewModel(host);
        await vm.StartSetupAsync();

        host.Load = (_, _) => throw new OperationCanceledException();
        await vm.SelectCardAsync(vm.Cards[0]);

        Assert.Equal(OnboardingStage.LoadFailed, vm.Stage);
        Assert.True(vm.HasError);
        Assert.Contains("timed out", vm.ErrorText);
        Assert.False(vm.ShowCompletion);

        host.Load = (_, _) => Task.FromResult(true);
        await vm.RetryModelAsync();

        Assert.Single(host.Downloaded); // the retry reloads, never redownloads
        Assert.Equal(OnboardingStage.Complete, vm.Stage);
    }

    [Fact]
    public async Task LoadAccepted_ButNeverResident_IsAFailure_NeverCompletion()
    {
        // The load request was accepted, but the model never became resident:
        // "downloaded and loaded" must not be claimed.
        var host = new FakeHost { WaitForLoaded = false };
        var vm = new OnboardingViewModel(host);
        await vm.StartSetupAsync();

        await vm.SelectCardAsync(vm.Cards[0]);

        Assert.Equal(OnboardingStage.LoadFailed, vm.Stage);
        Assert.False(vm.ShowCompletion);
        Assert.Contains("didn't finish loading", vm.ErrorText);

        host.WaitForLoaded = true;
        await vm.RetryModelAsync();

        Assert.Single(host.Downloaded); // the retry reloads the downloaded model
        Assert.Equal(OnboardingStage.Complete, vm.Stage);
        Assert.True(vm.ShowCompletion);
    }

    // ---- "Choose a different model": back to the cards, never a completion ----

    [Fact]
    public async Task ChooseDifferentModel_RestoresTheSelection_FromBothFailureStages_WithoutCompleting()
    {
        await AssertRestoresSelection(failDownload: true);
        await AssertRestoresSelection(failDownload: false);

        async Task AssertRestoresSelection(bool failDownload)
        {
            var host = new FakeHost();
            if (failDownload) host.Download = (_, _) => Task.FromResult(false);
            else host.Load = (_, _) => Task.FromResult(false);
            var vm = new OnboardingViewModel(host);
            await vm.StartSetupAsync();
            await vm.SelectCardAsync(vm.Cards[0]);

            Assert.Equal(
                failDownload ? OnboardingStage.DownloadFailed : OnboardingStage.LoadFailed,
                vm.Stage);
            Assert.True(vm.ShowChooseDifferentModel);

            await vm.ChooseDifferentModelAsync();

            // The card choice is back — failure surface cleared, nothing
            // running — and this is a selection, never a completion.
            Assert.Equal(OnboardingStage.ChoosingModel, vm.Stage);
            Assert.True(vm.ShowCards);
            Assert.True(vm.CanSelectModel);
            Assert.False(vm.ShowCompletion);
            Assert.False(vm.HasError);
            Assert.False(vm.ShowOverlay);
            Assert.False(vm.ShowModelProgress);
            // The choose action itself started no work on the failed card.
            Assert.Single(host.Downloaded);
            Assert.Equal(failDownload ? 0 : 1, host.Loaded.Count);

            // Selection works again and completes through the ordinary path.
            host.Download = (_, _) => Task.FromResult(true);
            host.Load = (_, _) => Task.FromResult(true);
            await vm.SelectCardAsync(vm.Cards[1]);

            Assert.Equal(OnboardingStage.Complete, vm.Stage);
            Assert.Equal(CardB.ModelId, host.Loaded.Last().ServerModelId);
        }
    }

    [Fact]
    public async Task ChooseDifferentModel_QueuedTransition_ARetryInTheDispatchGap_StartsNoWorkOnTheOldModel()
    {
        // Production marshals every UI update through the dispatch, which
        // queues even from the UI thread: the ChoosingModel transition lands a
        // dispatcher hop after ChooseDifferentModelAsync returns. In that gap
        // the stage still reads the failure — a retry or a selection there
        // must start no work on the old model.
        var queued = new List<Action>();
        var host = new FakeHost { Load = (_, _) => Task.FromResult(false) };
        var vm = new OnboardingViewModel(host, queued.Add);

        await vm.StartSetupAsync();
        Drain(queued);
        await vm.SelectCardAsync(vm.Cards[0]); // downloads CardA, its load fails
        Drain(queued);
        Assert.Equal(OnboardingStage.LoadFailed, vm.Stage);

        await vm.ChooseDifferentModelAsync(); // transition queued, not applied yet
        Assert.Equal(OnboardingStage.LoadFailed, vm.Stage); // the gap is real

        await vm.RetryModelAsync();
        await vm.SelectCardAsync(vm.Cards[0]);
        Assert.Single(host.Downloaded);
        Assert.Single(host.Loaded); // only the original failed load — no stale work

        Drain(queued);

        // With the transition applied the selection is restored — without
        // completing — and the retry is the chooser's own no-op.
        Assert.Equal(OnboardingStage.ChoosingModel, vm.Stage);
        Assert.True(vm.ShowCards);
        Assert.False(vm.ShowCompletion);
        Assert.False(vm.IsBusy);

        await vm.RetryModelAsync();
        Assert.Single(host.Loaded);

        // A fresh selection completes through the ordinary path — for the new
        // card, never the failed one.
        host.Load = (_, _) => Task.FromResult(true);
        await vm.SelectCardAsync(vm.Cards[1]);
        Drain(queued);

        Assert.Equal(OnboardingStage.Complete, vm.Stage);
        Assert.False(vm.ShowCards); // never cards beside the completion
        Assert.Equal(CardB.ModelId, host.Loaded.Last().ServerModelId);
    }

    [Fact]
    public async Task StaleActions_CannotRestartWorkOnADiscardedChoice()
    {
        var host = new FakeHost { Load = (_, _) => Task.FromResult(false) };
        var vm = new OnboardingViewModel(host);
        await vm.StartSetupAsync();
        await vm.SelectCardAsync(CardA);
        await vm.ChooseDifferentModelAsync();

        await vm.RetryLoadAsync();
        await vm.RetryDownloadAsync();
        await vm.SelectCardAsync(BigCard); // not in the displayed catalog

        Assert.True(vm.CanSelectModel);
        Assert.True(vm.ShowSkipModel);
        Assert.Single(host.Loaded);
        Assert.Single(host.Downloaded);
    }

    [Fact]
    public async Task CloseDuringPreflight_CannotStartDownloadEvenIfTheProbeReturnsSuccess()
    {
        var host = new FakeHost();
        var vm = new OnboardingViewModel(host);
        await vm.StartSetupAsync();
        host.Fit = (_, _, _) =>
        {
            vm.Cancel();
            return new ModelFitCheck(true, "");
        };

        await vm.SelectCardAsync(CardA);

        Assert.Equal(OnboardingStage.Cancelled, vm.Stage);
        Assert.False(vm.HasError);
        Assert.Empty(host.Downloaded);
        Assert.Empty(host.Loaded);
    }

    [Fact]
    public async Task CloseDuringLoad_DefersHandoffThroughFinalDispatch_AndRejectsLateSuccess()
    {
        var queued = new List<Action>();
        var loaded = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = new FakeHost { Load = (_, _) => loaded.Task };
        var vm = new OnboardingViewModel(host, queued.Add);
        await vm.StartSetupAsync();
        Drain(queued);
        var selecting = vm.SelectCardAsync(CardA);
        Drain(queued);
        Assert.Equal(OnboardingStage.LoadingModel, vm.Stage);
        vm.Cancel();
        var handoff = vm.WhenIdleAsync();
        Assert.False(handoff.IsCompleted);

        loaded.SetResult(true); // the server didn't observe our cancellation
        await selecting;
        Assert.False(handoff.IsCompleted);
        Drain(queued);
        await handoff.WaitAsync(TimeSpan.FromSeconds(1));

        Assert.False(vm.ShowCompletion);
        Assert.Equal(OnboardingStage.Cancelled, vm.Stage);
        Assert.False(vm.HasError);
        Assert.False(vm.IsBusy);
    }

    // ---- Cancellation and double-taps ----

    [Fact]
    public async Task InstallTimeout_IsNotCallerCancellation_RetryStaysStrict()
    {
        var host = new FakeHost
        {
            Install = (_, _) => throw new OperationCanceledException(),
        };
        var vm = new OnboardingViewModel(host);

        await vm.StartSetupAsync();

        Assert.Equal(OnboardingStage.SetupFailed, vm.Stage);
        Assert.Contains("timed out", vm.ErrorText);
        host.Install = (options, _) => Task.FromResult(InstallSuccess(options));
        await vm.RetrySetupAsync();
        Assert.True(host.Installs[1].RequireRuntime);
        Assert.Equal(OnboardingStage.ChoosingModel, vm.Stage);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancelDuringInstall_IgnoresCompletedHostResult(bool success)
    {
        var host = new FakeHost();
        var vm = new OnboardingViewModel(host);
        host.Install = (options, _) =>
        {
            vm.Cancel();
            return Task.FromResult(success
                ? InstallSuccess(options) : InstallExit(options, 111, "", "CUDA runtime missing"));
        };
        await vm.StartSetupAsync();

        Assert.Equal(OnboardingStage.Cancelled, vm.Stage);
        Assert.False(vm.HasError);
        Assert.Empty(host.RequestedVendors);
        Assert.Empty(host.ServerStarts);
    }

    [Fact]
    public async Task CancelDuringServerStart_DoesNotFetchCatalog_ResumeSkipsInstall()
    {
        var requested = false;
        var host = new FakeHost { Cards = () => { requested = true; return [CardA]; } };
        var vm = new OnboardingViewModel(host);
        host.StartServer = () => { vm.Cancel(); return Task.FromResult(true); };
        await vm.StartSetupAsync();

        Assert.Equal(OnboardingStage.Cancelled, vm.Stage);
        Assert.False(requested);
        Assert.False(vm.OnModelPage);
        host.StartServer = () => Task.FromResult(true);
        await vm.RunPrimaryActionAsync();
        Assert.Single(host.Installs);
        Assert.Equal(OnboardingStage.ChoosingModel, vm.Stage);
    }

    [Fact]
    public async Task CancelDuringRuntimeDownload_DoesNotClaimTheInstallerOpened()
    {
        var host = new FakeHost
        {
            Install = (options, _) => Task.FromResult(InstallExit(options, 111, "", "CUDA runtime missing")),
        };
        var vm = new OnboardingViewModel(host);
        await vm.StartSetupAsync();
        host.Runtime = (_, _) =>
        {
            vm.Cancel();
            return Task.FromResult(new RuntimeInstallResult(true, RuntimeInstallOutcome.Launched, "runtime.exe", null, null));
        };
        await vm.InstallRuntimeAsync(Assert.Single(vm.RuntimeChoices).Option);

        Assert.Equal(OnboardingStage.Cancelled, vm.Stage);
        Assert.False(vm.HasError);
        Assert.False(vm.ShowRuntimePanel);
    }

    [Fact]
    public async Task Cancel_StopsTheActiveAttempt_ButAnExplicitRetryRunsFresh()
    {
        var gate = new TaskCompletionSource<InstallRunResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        var host = new FakeHost();
        host.Install = (options, _) =>
        {
            attempts++;
            return attempts switch
            {
                1 => Task.FromResult(InstallExit(options, 4, "", "cuda runtime missing")),
                2 => gate.Task, // stays in flight until cancelled
                _ => Task.FromResult(InstallSuccess(options)),
            };
        };
        var vm = new OnboardingViewModel(host);

        await vm.StartSetupAsync(); // attempt 1 → runtime recovery
        Assert.Equal(OnboardingStage.RuntimeRecovery, vm.Stage);

        // The real cancel entry point (a closing window), not a faked host
        // exception: the in-flight attempt is cancelled for real…
        var retry = vm.RetrySetupAsync();
        vm.Cancel();
        await retry;

        Assert.Equal(OnboardingStage.Cancelled, vm.Stage);
        Assert.False(vm.HasError);
        Assert.True(host.InstallTokens[1].IsCancellationRequested);

        // …and the documented resume path still runs: the explicit retry gets
        // a fresh token, not the cancelled one.
        await vm.RunPrimaryActionAsync();

        Assert.Equal(3, attempts);
        Assert.False(host.Installs[2].RequireRuntime);
        Assert.False(host.InstallTokens[2].IsCancellationRequested);
        Assert.Equal(OnboardingStage.ChoosingModel, vm.Stage);
    }

    [Fact]
    public async Task CancelledDuringModelDownload_IsPaused_NeverShownAsFailure()
    {
        var host = new FakeHost();
        var vm = new OnboardingViewModel(host);
        await vm.StartSetupAsync();

        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Download = (_, _) => gate.Task;
        var selecting = vm.SelectCardAsync(vm.Cards[0]);

        // The real cancel entry point (a closing window) mid-download: the
        // attempt token fires — a pause, never a failure.
        vm.Cancel();
        await selecting;

        Assert.Equal(OnboardingStage.Cancelled, vm.Stage);
        Assert.False(vm.HasError);
    }

    [Fact]
    public async Task DoubleTap_IsRefused_WhileAnOperationIsRunning()
    {
        var host = new FakeHost();
        var vm = new OnboardingViewModel(host);
        await vm.StartSetupAsync(); // reach page 2

        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Download = (_, _) => gate.Task;

        var first = vm.SelectCardAsync(vm.Cards[0]);
        await vm.SelectCardAsync(vm.Cards[0]); // refused — one download at a time

        Assert.Single(host.Downloaded);
        Assert.Equal(OnboardingStage.DownloadingModel, vm.Stage);

        gate.SetResult(true);
        await first;
        Assert.Equal(OnboardingStage.Complete, vm.Stage);
    }

    [Fact]
    public async Task DoubleTap_OnSetup_IsRefused_WhileInstalling()
    {
        var host = new FakeHost();
        var gate = new TaskCompletionSource<InstallRunResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Install = (_, _) => gate.Task;
        var vm = new OnboardingViewModel(host);

        var first = vm.StartSetupAsync();
        await vm.StartSetupAsync(); // refused — the install is in flight

        Assert.Single(host.Installs);

        gate.SetResult(InstallSuccess(new InstallAttemptOptions(RequireRuntime: true)));
        await first;
        Assert.Equal(OnboardingStage.ChoosingModel, vm.Stage);
    }

    // ---- Runtime recovery: the "Open download page" action ----

    [Fact]
    public async Task OpenDownloadPage_OpensTheVendorUrlNamedInTheRetainedStreams()
    {
        var host = new FakeHost
        {
            // The vendor's download URL is named in STDERR only, and the
            // failure message (which the guidance must never see) names no
            // page: the page is chosen from the retained stdout+stderr.
            Install = (options, _) => Task.FromResult(InstallExit(
                options, 4,
                "ggml_cuda_init: CUDA driver missing",
                "get the CUDA runtime from\nhttps://developer.nvidia.com/cuda-12-9-download",
                failure: "install.ps1 exited with code 4")),
        };
        var vm = new OnboardingViewModel(host);
        await vm.StartSetupAsync();

        var choice = Assert.Single(vm.RuntimeChoices);
        vm.OpenDownloadPage(choice);

        Assert.Equal(new Uri("https://developer.nvidia.com/cuda-12-9-download"),
            Assert.Single(host.OpenedDownloadPages));
    }

    [Fact]
    public async Task OpenDownloadPage_TakesTheVendorFromTheClickedChoice()
    {
        var host = new FakeHost
        {
            // An unambiguous runtime issue with no vendor hint offers both vendors.
            Install = (options, _) => Task.FromResult(InstallExit(options, 3, "", "no GPU runtime found")),
        };
        var vm = new OnboardingViewModel(host);
        await vm.StartSetupAsync();

        vm.OpenDownloadPage(vm.RuntimeChoices.Single(c => c.Option.Vendor == RuntimeVendor.Nvidia));
        vm.OpenDownloadPage(vm.RuntimeChoices.Single(c => c.Option.Vendor == RuntimeVendor.Amd));

        Assert.Equal(2, host.OpenedDownloadPages.Count);
        Assert.Equal(new Uri(InstallRuntimeGuidance.NvidiaDownloadPageUrl), host.OpenedDownloadPages[0]);
        Assert.Equal(new Uri(InstallRuntimeGuidance.AmdHipEulaUrl), host.OpenedDownloadPages[1]);
    }

    [Fact]
    public async Task OpenDownloadPage_HostFailure_IsAVisibleError_NamingThePage()
    {
        var host = new FakeHost
        {
            Install = (options, _) => Task.FromResult(InstallExit(options, 4, "", "cuda runtime missing")),
            OpenDownloadPageResult = false,
        };
        var vm = new OnboardingViewModel(host);
        await vm.StartSetupAsync();

        vm.OpenDownloadPage(Assert.Single(vm.RuntimeChoices));

        // The host was asked (and refused) and the failure is visible — with
        // the page named so the user can open it themselves. Nothing moves.
        Assert.Single(host.OpenedDownloadPages);
        Assert.True(vm.HasError);
        Assert.Contains("download page", vm.ErrorTitle);
        Assert.Contains(InstallRuntimeGuidance.NvidiaDownloadPageUrl, vm.ErrorText);
        Assert.Equal(OnboardingStage.RuntimeRecovery, vm.Stage);
    }

    [Fact]
    public async Task OpenDownloadPage_ReadsStdout_ButRefusesHiddenActionsAfterLaunch()
    {
        var host = new FakeHost
        {
            // The URL is in STDOUT this time — both streams are retained,
            // and again nothing but the streams.
            Install = (options, _) => Task.FromResult(InstallExit(
                options, 4,
                "first download https://developer.nvidia.com/cuda-12-9-download",
                "cuda runtime missing",
                failure: "install.ps1 exited with code 4")),
        };
        var vm = new OnboardingViewModel(host);
        await vm.StartSetupAsync();
        var choice = Assert.Single(vm.RuntimeChoices);
        vm.OpenDownloadPage(choice);
        await vm.InstallRuntimeAsync(choice.Option);
        Assert.Equal(OnboardingStage.AwaitingRuntimeInstall, vm.Stage);

        vm.OpenDownloadPage(choice);
        await vm.InstallRuntimeAsync(choice.Option);

        Assert.Single(host.RuntimeDownloads);
        Assert.Equal(new Uri("https://developer.nvidia.com/cuda-12-9-download"),
            Assert.Single(host.OpenedDownloadPages));
    }

    [Fact]
    public async Task OpenDownloadPage_IsRefusedWhileARuntimeDownloadRuns()
    {
        var host = new FakeHost
        {
            Install = (options, _) => Task.FromResult(InstallExit(options, 4, "", "cuda runtime missing")),
        };
        var vm = new OnboardingViewModel(host);
        await vm.StartSetupAsync();
        var choice = Assert.Single(vm.RuntimeChoices);

        var gate = new TaskCompletionSource<RuntimeInstallResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        host.Runtime = (_, _) => gate.Task;
        var download = vm.InstallRuntimeAsync(choice.Option);
        Assert.Equal(OnboardingStage.DownloadingRuntime, vm.Stage);

        vm.OpenDownloadPage(choice);
        Assert.Empty(host.OpenedDownloadPages);

        gate.SetResult(new RuntimeInstallResult(
            true, RuntimeInstallOutcome.Launched, @"C:\temp\runtime.exe", null, null));
        await download;
        Assert.Equal(OnboardingStage.AwaitingRuntimeInstall, vm.Stage);
    }

    [Fact]
    public async Task OpenDownloadPage_IsRefusedOutsideTheRecovery_StaleClickOpensNothing()
    {
        var host = new FakeHost
        {
            Install = (options, _) => Task.FromResult(options.RequireRuntime
                ? InstallExit(options, 4, "", "cuda runtime missing")
                : InstallSuccess(options)),
        };
        var vm = new OnboardingViewModel(host);
        await vm.StartSetupAsync();
        var choice = Assert.Single(vm.RuntimeChoices);

        // Continuing setup succeeds and moves to page 2.
        await vm.RunPrimaryActionAsync();
        Assert.Equal(OnboardingStage.ChoosingModel, vm.Stage);

        vm.OpenDownloadPage(choice);

        Assert.Empty(host.OpenedDownloadPages);
        Assert.False(vm.HasError);
        Assert.Equal(OnboardingStage.ChoosingModel, vm.Stage);
    }

    // ---- The fake host ----

    private sealed class FakeHost : IOnboardingHost
    {
        public List<InstallAttemptOptions> Installs { get; } = [];
        public List<CancellationToken> InstallTokens { get; } = [];
        public List<RuntimeVendor> RequestedVendors { get; } = [];
        public List<RuntimeInstallerOption> RuntimeDownloads { get; } = [];
        public List<Uri> OpenedDownloadPages { get; } = [];
        public List<IModel> Downloaded { get; } = [];
        public List<IModel> Loaded { get; } = [];
        public List<string> ServerStarts { get; } = [];
        public List<ulong> DiskChecks { get; } = [];

        public Func<InstallAttemptOptions, IProgress<InstallOutput>?, Task<InstallRunResult>> Install
            = (options, _) => Task.FromResult(InstallSuccess(options));
        public Func<RuntimeVendor, IReadOnlyList<RuntimeInstallerOption>> Options
            = vendor => InstallRuntimeGuidance.Options(vendor, Architecture.X64);
        public Func<RuntimeVendor, IReadOnlyList<RuntimeInstallerOption>>? ResolveOptions;
        public Func<RuntimeInstallerOption, IProgress<RuntimeDownloadProgress>?, Task<RuntimeInstallResult>> Runtime
            = (_, _) => Task.FromResult(new RuntimeInstallResult(
                true, RuntimeInstallOutcome.Launched, @"C:\temp\runtime.exe", null, null));
        public Func<OnboardingModelCard[]> Cards = () => [CardA, CardB];
        public bool Installed;
        public string? ServerFailure;
        public Func<Task<bool>> StartServer = () => Task.FromResult(true);
        public bool OpenDownloadPageResult = true;
        public Func<ulong, (bool Enough, long FreeBytes)> Disk = _ => (true, 500_000_000_000);
        public Func<string, string?, ulong, ModelFitCheck> Fit = (_, _, _) => new ModelFitCheck(true, "");
        public Func<IModel, IProgress<ModelDownloadProgress>?, Task<bool>> Download = (model, progress) =>
        {
            progress?.Report(new ModelDownloadProgress(
                model.ServerModelId, 100, 100, Done: true, Failed: false, Message: "Download complete"));
            return Task.FromResult(true);
        };
        public Func<IModel, IProgress<double>?, Task<bool>> Load = (_, _) => Task.FromResult(true);
        public bool WaitForLoaded = true;
        public LlamaManager.ServerModel[] Models = [];

        public async Task<InstallRunResult> InstallAsync(
            InstallAttemptOptions options, IProgress<InstallOutput>? progress, CancellationToken cancel)
        {
            Installs.Add(options);
            InstallTokens.Add(cancel);
            return await StoppableAsync(cancel, () => Install(options, progress));
        }

        // A pending attempt honors its token like the real host: an
        // already-cancelled token never starts the work, and an in-flight
        // attempt stops when the token fires.
        private static async Task<T> StoppableAsync<T>(CancellationToken cancel, Func<Task<T>> start)
        {
            cancel.ThrowIfCancellationRequested();
            var attempt = start();
            if (attempt.IsCompleted) return await attempt;
            var stopped = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = cancel.Register(() => stopped.TrySetCanceled(cancel));
            return await await Task.WhenAny(attempt, stopped.Task);
        }

        public Task<bool> TryUseInstalledRuntimeAsync(CancellationToken cancel) => Task.FromResult(Installed);

        public async Task<(bool Started, string? Failure)> StartServerAsync(CancellationToken cancel)
        {
            ServerStarts.Add("start");
            return (await StartServer(), ServerFailure);
        }

        public IReadOnlyList<RuntimeInstallerOption> RuntimeOptions(RuntimeVendor vendor)
        {
            RequestedVendors.Add(vendor);
            return Options(vendor);
        }

        public Task<IReadOnlyList<RuntimeInstallerOption>> RuntimeOptionsAsync(
            RuntimeVendor vendor, CancellationToken cancel)
        {
            RequestedVendors.Add(vendor);
            return Task.FromResult((ResolveOptions ?? Options)(vendor));
        }

        public Task<RuntimeInstallResult> DownloadRuntimeAsync(
            RuntimeInstallerOption option, IProgress<RuntimeDownloadProgress>? progress, CancellationToken cancel)
        {
            RuntimeDownloads.Add(option);
            return Runtime(option, progress);
        }

        public bool OpenRuntimeDownloadPage(Uri url)
        {
            OpenedDownloadPages.Add(url);
            return OpenDownloadPageResult;
        }

        public Task<IReadOnlyList<OnboardingModelCard>> LoadModelCardsAsync(CancellationToken cancel)
            => Task.FromResult<IReadOnlyList<OnboardingModelCard>>(Cards());

        public bool HasEnoughDiskSpace(ulong sizeBytes, out long freeBytes)
        {
            DiskChecks.Add(sizeBytes);
            var (enough, free) = Disk(sizeBytes);
            freeBytes = free;
            return enough;
        }

        public Task<ModelFitCheck> CheckModelFitAsync(
            string parameters, string? quant, ulong sizeBytes, CancellationToken cancel)
            => Task.FromResult(Fit(parameters, quant, sizeBytes));

        public Task<LlamaManager.ServerModel?> FindModelAsync(IModel model, CancellationToken cancel)
            => Task.FromResult(OnboardingHost.FindModel(Models, model.ServerModelId));

        public Task<bool> DownloadModelAsync(
            IModel model, IProgress<ModelDownloadProgress>? progress, CancellationToken cancel)
        {
            Downloaded.Add(model);
            return StoppableAsync(cancel, () => Download(model, progress));
        }

        public Task<bool> LoadModelAsync(IModel model, IProgress<double>? progress, CancellationToken cancel)
        {
            Loaded.Add(model);
            return Load(model, progress);
        }

        public Task<bool> WaitForModelLoadedAsync(IModel model, TimeSpan timeout, CancellationToken cancel)
            => Task.FromResult(WaitForLoaded);
    }
}
