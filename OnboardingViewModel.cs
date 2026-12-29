using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using LlamaApp.Common;
using LlamaApp.HuggingFace;
using LlamaApp.Llama;

namespace LlamaApp.Views;

/// <summary>
/// Where the first-run onboarding flow stands. The two pages map to two
/// stage bands: server setup (install → runtime recovery → server start) and
/// starter model (catalog → download → load → done).
/// </summary>
public enum OnboardingStage
{
    /// <summary>Page 1 idle: the setup has not been started (or was cancelled before its first attempt finished).</summary>
    SetupIdle,

    /// <summary>An install attempt is running (live output + indeterminate progress).</summary>
    Installing,

    /// <summary>llama.cpp installed; the local server is being started.</summary>
    StartingServer,

    /// <summary>
    /// Installer output points to a missing GPU runtime. The user can
    /// install it or continue with the installer's normal fallback.
    /// </summary>
    RuntimeRecovery,

    /// <summary>A runtime installer is being downloaded/launched.</summary>
    DownloadingRuntime,

    /// <summary>
    /// A runtime installer was downloaded and launched, or its license (EULA)
    /// page was opened in the browser — the install itself is up to the user.
    /// </summary>
    AwaitingRuntimeInstall,

    /// <summary>The setup (install or server start) failed: visible error + retry.</summary>
    SetupFailed,

    /// <summary>Page 2: the starter cards are being loaded from the catalog.</summary>
    LoadingCards,

    /// <summary>The catalog failed or returned no starter cards: visible error + retry.</summary>
    CatalogFailed,

    /// <summary>Page 2: cards are shown, waiting for a selection.</summary>
    ChoosingModel,

    /// <summary>The selected model is downloading (overlay GIF + byte progress).</summary>
    DownloadingModel,

    /// <summary>The model download failed: visible error + retry.</summary>
    DownloadFailed,

    /// <summary>The downloaded model is being loaded into the server.</summary>
    LoadingModel,

    /// <summary>
    /// The model downloaded but the server did not load it — reported as a
    /// failure, never as success.
    /// </summary>
    LoadFailed,

    /// <summary>The model is downloaded and loaded — the finish state.</summary>
    Complete,

    /// <summary>
    /// The in-flight operation was cancelled (the window closed): paused,
    /// never presented as a failure.
    /// </summary>
    Cancelled,
}

/// <summary>
/// One runtime recovery choice ready for display: the underlying installer
/// option plus its vendor title and the guidance message to show.
/// </summary>
public sealed record OnboardingRuntimeChoice(
    RuntimeInstallerOption Option,
    string Title,
    string Message)
{
    /// <summary>
    /// False when this PC's architecture has no such installer
    /// (<see cref="RuntimeInstallerSource.Unsupported"/>): the download
    /// action binds disabled — <see cref="Message"/> says why — never as an
    /// active button that could only fail. A direct download or a vendor
    /// EULA page is a download the user can start.
    /// </summary>
    public bool IsDownloadEnabled => Option.Source != RuntimeInstallerSource.Unsupported;

    /// <summary>
    /// Accessible name of the choice's download action ("Download &amp; run
    /// the NVIDIA CUDA installer"): it names the vendor, so the list's
    /// identically labelled buttons stay tellable apart.
    /// </summary>
    public string DownloadButtonName => $"Download & run the {Title} installer";

    /// <summary>
    /// Accessible name of the choice's download-page action ("Open NVIDIA
    /// CUDA download page"): it names the vendor, so the list's identically
    /// labelled buttons stay tellable apart. This action stays enabled even
    /// where <see cref="IsDownloadEnabled"/> is false — the vendor's download
    /// page is openable even when this PC's architecture has no installer.
    /// </summary>
    public string DownloadPageButtonName => $"Open {Title} download page";
}

/// <summary>
/// One live installer line for the setup log — stdout and stderr both flow
/// through here, flagged so the UI can tell them apart.
/// </summary>
public sealed record OnboardingLogLine(string Text, bool IsError)
{
    /// <summary>True for stdout lines (the complement of <see cref="IsError"/>).</summary>
    public bool IsStandard => !IsError;
}

/// <summary>
/// The non-visual core of the first-run onboarding window: the whole two-page
/// flow — llama.cpp install (strict <c>REQUIRE_RUNTIME</c> first attempt,
/// output-derived runtime choices, optional fallback, server start) and
/// the starter model (catalog, quant-qualified download with progress, load,
/// completion) — behind <see cref="IOnboardingHost"/> so every branch is
/// unit-testable without WinUI, a process, or the network.
///
/// <para>Threading: every UI-visible mutation (property change or bound
/// collection change) runs through the injected <c>dispatch</c> (the window
/// passes a UI-thread marshal; tests pass nothing and run inline, keeping
/// them deterministic). Busy-guarded commands refuse double-taps at entry,
/// and the guard is released only after the attempt's queued UI updates have
/// applied — a command arriving in the dispatch gap never runs against a
/// stale stage. Cancellation — a closed window — is a paused state, never an
/// error.</para>
/// </summary>
public sealed class OnboardingViewModel : INotifyPropertyChanged
{
    private readonly IOnboardingHost _host;
    private readonly Action<Action> _dispatch;

    // Per-attempt cancellation: every operation gets its own source, so
    // cancelling one attempt (the window closing) never poisons the next —
    // the documented retry/resume path keeps working. Cancel() targets the
    // active attempt only; the field is guarded because Cancel() can arrive
    // from any thread while an attempt starts or ends.
    private readonly object _cancelGate = new();
    private CancellationTokenSource? _attemptCancellation;

    // Allocated only if the window closes during work and the app needs to
    // wait for cancellation before handing the server to another request.
    private TaskCompletionSource? _idle;

    // Only continuing from runtime recovery opts into installer fallback.
    // Once installation succeeds, a retry starts the server directly.
    private bool _allowRuntimeFallback;
    private bool _installed;
    private OnboardingModelCard? _selectedCard;
    private Repository? _selectedModel;
    private DownloadFailure? _lastDownloadFailure;

    // The runtime-recovery attempt's raw stdout+stderr, retained on entry:
    // the vendor download page is decided from exactly this text (with the
    // clicked choice's vendor) — see OpenDownloadPage.
    private string _runtimeRecoveryOutput = "";

    private OnboardingStage _stage = OnboardingStage.SetupIdle;
    private bool _onModelPage;
    private string _statusText = "Set up llama.cpp";
    private string _detailText =
        "llama.cpp is the open-source engine that runs models privately on this PC. " +
        "The setup installs it and starts the local server.";
    private string _primaryActionText = "Install llama.cpp & start server";
    private string _errorTitle = "";
    private string _errorText = "";
    private bool _showInstallLog;
    private bool _showInstallProgress;
    private IReadOnlyList<OnboardingRuntimeChoice> _runtimeChoices = [];
    private bool _showRuntimeChoices;
    private bool _showRecoveryStatus;
    private string _recoveryStatusText = "";
    private bool _showRuntimeProgress;
    private string _runtimeProgressText = "";
    // Whether the runtime download reported any bytes: the awaiting state
    // keeps the progress record visible and must not leave a stale
    // "Starting…" line when nothing was ever reported.
    private bool _runtimeProgressReported;
    private double _runtimeProgressPercent;
    private bool _runtimeProgressIndeterminate;
    private IReadOnlyList<OnboardingModelCard> _cards = [];
    private bool _showCards;
    private bool _showOverlay;
    private bool _showModelProgress;
    private double _modelProgressFraction;
    private string _modelProgressText = "";
    private bool _modelProgressIndeterminate;

    public OnboardingViewModel(IOnboardingHost host, Action<Action>? dispatch = null)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _dispatch = dispatch ?? (action => action());
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    // ---- Observable state ----

    /// <summary>Where the flow stands right now.</summary>
    public OnboardingStage Stage
    {
        get => _stage;
        private set
        {
            if (_stage == value) return;
            _stage = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanSelectModel));
            OnPropertyChanged(nameof(ShowCompletion));
            OnPropertyChanged(nameof(ShowLoadingCards));
            OnPropertyChanged(nameof(ShowSkipModel));
            OnPropertyChanged(nameof(ShowModelRetry));
            OnPropertyChanged(nameof(ShowChooseDifferentModel));
        }
    }

    /// <summary>True while an operation is in flight (every command refuses to overlap).</summary>
    public bool IsBusy => Volatile.Read(ref _attemptCancellation) is not null;

    /// <summary>The page-1 primary button enables exactly when no operation is running.</summary>
    public bool CanRunPrimaryAction => !IsBusy;

    /// <summary>True once the flow advanced past a working server to the model page.</summary>
    public bool OnModelPage
    {
        get => _onModelPage;
        private set
        {
            if (_onModelPage == value) return;
            _onModelPage = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ShowServerPage));
            OnPropertyChanged(nameof(ShowModelPage));
            OnPropertyChanged(nameof(ShowPrimaryAction));
            OnPropertyChanged(nameof(ShowSkipModel));
            OnPropertyChanged(nameof(ShowModelRetry));
            OnPropertyChanged(nameof(ShowChooseDifferentModel));
        }
    }

    public bool ShowServerPage => !OnModelPage;
    public bool ShowModelPage => OnModelPage;

    /// <summary>The page-1 primary action (install, continue or retry).</summary>
    public bool ShowPrimaryAction => !OnModelPage;

    public string PrimaryActionText
    {
        get => _primaryActionText;
        private set => Set(ref _primaryActionText, value);
    }

    /// <summary>Headline status of the current step.</summary>
    public string StatusText
    {
        get => _statusText;
        private set => Set(ref _statusText, value);
    }

    /// <summary>Supporting copy under <see cref="StatusText"/>.</summary>
    public string DetailText
    {
        get => _detailText;
        private set => Set(ref _detailText, value);
    }

    /// <summary>True while a failure is being shown (title + details below).</summary>
    public bool HasError => _errorTitle.Length > 0 || _errorText.Length > 0;

    /// <summary>
    /// Short failure headline. Install failures name the real exit code
    /// ("The llama.cpp setup exited with code N"); a pre-process failure,
    /// where no exit code exists, says the installer never ran; a zero-exit
    /// failure (the post-install binary/version proof failed) says the
    /// install could not be verified. Optional runtime choices alone are
    /// not an error.
    /// </summary>
    public string ErrorTitle
    {
        get => _errorTitle;
        private set
        {
            if (_errorTitle == value) return;
            _errorTitle = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasError));
        }
    }

    /// <summary>The failure details retained from the attempt (message, streams, exit code).</summary>
    public string ErrorText
    {
        get => _errorText;
        private set
        {
            if (_errorText == value) return;
            _errorText = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasError));
        }
    }

    /// <summary>Live installer output, stdout and stderr lines in arrival order.</summary>
    public ObservableCollection<OnboardingLogLine> InstallLog { get; } = [];

    public bool ShowInstallLog
    {
        get => _showInstallLog;
        private set => Set(ref _showInstallLog, value);
    }

    /// <summary>Indeterminate progress while the installer runs (it reports lines, not bytes).</summary>
    public bool ShowInstallProgress
    {
        get => _showInstallProgress;
        private set => Set(ref _showInstallProgress, value);
    }

    /// <summary>
    /// The runtime recovery choices derived from the first attempt's
    /// stdout/stderr — one per hinted vendor, both when the output is unknown.
    /// </summary>
    public IReadOnlyList<OnboardingRuntimeChoice> RuntimeChoices
    {
        get => _runtimeChoices;
        private set => Set(ref _runtimeChoices, value);
    }

    /// <summary>True while the runtime recovery choices list itself is on screen.</summary>
    public bool ShowRuntimeChoices
    {
        get => _showRuntimeChoices;
        private set => SetRuntimePanelFlag(ref _showRuntimeChoices, value);
    }

    /// <summary>
    /// True whenever anything on the runtime recovery surface should be on
    /// screen — the choices, the runtime download progress, or the recovery
    /// status — so the panel around them stays visible across the whole
    /// recovery, including <see cref="OnboardingStage.AwaitingRuntimeInstall"/>
    /// where the choices hide but the status must remain. Each part still
    /// shows and hides on its own flag (<see cref="ShowRuntimeChoices"/>,
    /// <see cref="ShowRuntimeProgress"/>, <see cref="ShowRecoveryStatus"/>).
    /// </summary>
    public bool ShowRuntimePanel =>
        ShowRuntimeChoices || ShowRuntimeProgress || ShowRecoveryStatus;

    /// <summary>
    /// The honest next-step text for the recovery: what the runtime download
    /// did — including "the EULA page is open in your browser, the rest is
    /// yours" — never a claim that the runtime is installed.
    /// </summary>
    public bool ShowRecoveryStatus
    {
        get => _showRecoveryStatus;
        private set => SetRuntimePanelFlag(ref _showRecoveryStatus, value);
    }

    public string RecoveryStatusText
    {
        get => _recoveryStatusText;
        private set => Set(ref _recoveryStatusText, value);
    }

    /// <summary>Byte-based progress while a runtime installer downloads.</summary>
    public bool ShowRuntimeProgress
    {
        get => _showRuntimeProgress;
        private set => SetRuntimePanelFlag(ref _showRuntimeProgress, value);
    }

    public string RuntimeProgressText
    {
        get => _runtimeProgressText;
        private set => Set(ref _runtimeProgressText, value);
    }

    /// <summary>The runtime download fraction as 0..100 for the progress bar.</summary>
    public double RuntimeProgressPercent
    {
        get => _runtimeProgressPercent;
        private set => Set(ref _runtimeProgressPercent, value);
    }

    /// <summary>True while the runtime download reports bytes but no total yet.</summary>
    public bool RuntimeProgressIndeterminate
    {
        get => _runtimeProgressIndeterminate;
        private set => Set(ref _runtimeProgressIndeterminate, value);
    }

    /// <summary>The starter cards from the catalog (never a second, hardcoded catalog).</summary>
    public IReadOnlyList<OnboardingModelCard> Cards
    {
        get => _cards;
        private set
        {
            Set(ref _cards, value);
            OnPropertyChanged(nameof(Card0));
            OnPropertyChanged(nameof(Card1));
            OnPropertyChanged(nameof(Card2));
            OnPropertyChanged(nameof(Card3));
            OnPropertyChanged(nameof(HasCard0));
            OnPropertyChanged(nameof(HasCard1));
            OnPropertyChanged(nameof(HasCard2));
            OnPropertyChanged(nameof(HasCard3));
        }
    }

    public OnboardingModelCard? Card0 => GetCard(0);
    public OnboardingModelCard? Card1 => GetCard(1);
    public OnboardingModelCard? Card2 => GetCard(2);
    public OnboardingModelCard? Card3 => GetCard(3);
    public bool HasCard0 => Card0 is not null;
    public bool HasCard1 => Card1 is not null;
    public bool HasCard2 => Card2 is not null;
    public bool HasCard3 => Card3 is not null;

    private OnboardingModelCard? GetCard(int index) => _cards.Count > index ? _cards[index] : null;

    public bool ShowCards
    {
        get => _showCards;
        private set => Set(ref _showCards, value);
    }

    /// <summary>Show the chat shortcut during transfer and at completion.</summary>
    public bool ShowOverlay
    {
        get => _showOverlay;
        private set => Set(ref _showOverlay, value);
    }

    public bool ShowModelProgress
    {
        get => _showModelProgress;
        private set => Set(ref _showModelProgress, value);
    }

    /// <summary>Model download/load fraction (0..1) from <see cref="ModelDownloadProgress"/>.</summary>
    public double ModelProgressFraction
    {
        get => _modelProgressFraction;
        private set
        {
            if (_modelProgressFraction == value) return;
            _modelProgressFraction = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ModelProgressPercent));
        }
    }

    /// <summary><see cref="ModelProgressFraction"/> as 0..100 for the progress bar.</summary>
    public double ModelProgressPercent => _modelProgressFraction * 100;

    /// <summary>Byte counts of the model download so far, e.g. "2.5 GB / 4.6 GB".</summary>
    public string ModelProgressText
    {
        get => _modelProgressText;
        private set => Set(ref _modelProgressText, value);
    }

    /// <summary>True while the model download reports bytes but no total yet.</summary>
    public bool ModelProgressIndeterminate
    {
        get => _modelProgressIndeterminate;
        private set => Set(ref _modelProgressIndeterminate, value);
    }

    /// <summary>The finish state: the model is downloaded and loaded.</summary>
    public bool ShowCompletion => Stage == OnboardingStage.Complete;

    public bool ShowLoadingCards => Stage == OnboardingStage.LoadingCards;

    /// <summary>Model setup is optional, but never skip an active operation.</summary>
    public bool ShowSkipModel => !IsBusy && OnModelPage &&
        (Stage == OnboardingStage.ChoosingModel || ShowModelRetry);

    /// <summary>True while a model-page failure offers its retry.</summary>
    public bool ShowModelRetry => OnModelPage &&
        Stage is OnboardingStage.CatalogFailed
            or OnboardingStage.DownloadFailed
            or OnboardingStage.LoadFailed;

    /// <summary>
    /// True while a download/load failure offers the way back to the card
    /// choice ("Choose a different model") beside the retry.
    /// </summary>
    public bool ShowChooseDifferentModel => OnModelPage &&
        Stage is OnboardingStage.DownloadFailed
            or OnboardingStage.LoadFailed;

    /// <summary>Card selection is offered exactly while the choice is open and nothing is running.</summary>
    public bool CanSelectModel => Stage == OnboardingStage.ChoosingModel && !IsBusy;

    // ---- Commands (thin; every branch ends in visible state, and the ones
    //      that run work are busy-guarded) ----

    /// <summary>
    /// Start setup or retry the failed step. Only the runtime recovery's
    /// Continue action permits installation without REQUIRE_RUNTIME.
    /// </summary>
    public async Task RunPrimaryActionAsync()
    {
        if (OnModelPage || Stage is not (OnboardingStage.SetupIdle or OnboardingStage.Cancelled
            or OnboardingStage.RuntimeRecovery or OnboardingStage.AwaitingRuntimeInstall
            or OnboardingStage.SetupFailed) || !TryBeginBusy()) return;

        try
        {
            if (Stage is OnboardingStage.RuntimeRecovery or OnboardingStage.AwaitingRuntimeInstall)
                _allowRuntimeFallback = true;

            if (_installed) await StartServerThenAdvanceAsync();
            else await AttemptInstallAsync();
        }
        finally { EndBusy(); }
    }

    /// <summary>Start the initial strict install, never restart an existing setup.</summary>
    public Task StartSetupAsync() => Stage == OnboardingStage.SetupIdle
        ? RunPrimaryActionAsync() : Task.CompletedTask;

    /// <summary>Continue or retry setup once the initial attempt has run.</summary>
    public Task RetrySetupAsync() => Stage == OnboardingStage.SetupIdle
        ? Task.CompletedTask : RunPrimaryActionAsync();

    /// <summary>
    /// Downloads and launches one runtime installer from the recovery choices
    /// and reports exactly what happened — including
    /// <see cref="RuntimeInstallOutcome.OpenedEulaInBrowser"/> as an
    /// awaiting-the-user state, not a success and not a failure. A no-op
    /// outside the runtime-recovery stages: a stale button click starts no
    /// download.
    /// </summary>
    public async Task InstallRuntimeAsync(RuntimeInstallerOption option)
    {
        ArgumentNullException.ThrowIfNull(option);
        // Records from a previous recovery can be value-equal to today's.
        if (Stage != OnboardingStage.RuntimeRecovery || !ShowRuntimeChoices ||
            !RuntimeChoices.Any(c => ReferenceEquals(c.Option, option) && c.IsDownloadEnabled) ||
            !TryBeginBusy()) return;
        try
        {
            Dispatch(() =>
            {
                Stage = OnboardingStage.DownloadingRuntime;
                StatusText = "Downloading the runtime installer…";
                DetailText = option.Message;
                ErrorTitle = "";
                ErrorText = "";
                ShowRuntimeChoices = false;
                ShowRuntimeProgress = true;
                RuntimeProgressText = "Starting…";
                RuntimeProgressIndeterminate = true;
                PrimaryActionText = "Downloading runtime…";
            });

            RuntimeInstallResult result;
            var cancel = AttemptToken;
            try
            {
                cancel.ThrowIfCancellationRequested();
                result = await _host.DownloadRuntimeAsync(option,
                    ProgressFor<RuntimeDownloadProgress>(OnboardingStage.DownloadingRuntime, ApplyRuntimeProgress), cancel);
                cancel.ThrowIfCancellationRequested();
            }
            catch (Exception ex)
            {
                ApplySetupException("The runtime installer could not be downloaded", ex);
                return;
            }

            switch (result.Outcome)
            {
                case RuntimeInstallOutcome.Launched:
                    ApplyAwaitingRuntime("The installer has opened. Follow its steps to enable acceleration.");
                    break;

                case RuntimeInstallOutcome.Downloaded:
                    ApplyAwaitingRuntime(
                        "The runtime installer was downloaded" +
                        (result.InstallerPath is { Length: > 0 } path ? $" to {path}" : "") +
                        ". Run it to enable acceleration.");
                    break;

                case RuntimeInstallOutcome.OpenedEulaInBrowser:
                    // Honest awaiting-user state: a license page was opened,
                    // nothing was downloaded or run — the install is the
                    // user's to finish in the browser.
                    ApplyAwaitingRuntime(
                        "The license page is open in your browser. Accept the license there to download the installer.");
                    break;

                default:
                    var detail = result.FailureMessage ?? "Try again or open the vendor’s download page.";
                    if (!string.IsNullOrWhiteSpace(result.InstallerPath))
                        detail += $"\nInstaller location: {result.InstallerPath}";
                    ApplySetupError("Could not get the runtime installer", detail);
                    break;
            }
        }
        finally { EndBusy(); }
    }

    /// <summary>
    /// Opens the chosen vendor's runtime download page in the user's browser
    /// — the manual alternative to downloading the installer here. The page
    /// comes from the guidance
    /// (<see cref="InstallRuntimeGuidance.DownloadPageFor"/>) for the
    /// choice's vendor and the retained install output — never hardcoded.
    /// A no-op outside the runtime-recovery stages: a stale button click
    /// opens nothing. A page the host could not open becomes a visible
    /// error; a successful open leaves no stale error behind.
    /// </summary>
    public void OpenDownloadPage(OnboardingRuntimeChoice choice)
    {
        ArgumentNullException.ThrowIfNull(choice);
        if (IsBusy || Stage != OnboardingStage.RuntimeRecovery || !ShowRuntimeChoices ||
            !RuntimeChoices.Any(c => ReferenceEquals(c, choice))) return;

        var page = InstallRuntimeGuidance.DownloadPageFor(choice.Option.Vendor, _runtimeRecoveryOutput);
        Dispatch(() =>
        {
            ErrorTitle = "";
            ErrorText = "";
        });
        if (_host.OpenRuntimeDownloadPage(page)) return;
        Dispatch(() =>
        {
            ErrorTitle = "The download page could not be opened";
            ErrorText =
                $"Open the {choice.Title} download page in your browser: {page.AbsoluteUri}";
        });
    }

    /// <summary>
    /// Loads (or reloads) the starter cards from the catalog — also the
    /// catalog retry. An error or an empty catalog lands in a visible retry
    /// state, never a blank page.
    /// </summary>
    public async Task LoadCardsAsync()
    {
        if (Stage != OnboardingStage.CatalogFailed || !TryBeginBusy()) return;
        try { await LoadCardsCoreAsync(); }
        finally { EndBusy(); }
    }

    /// <summary>
    /// Selects a starter card: adapts it to the existing
    /// <see cref="Repository"/>/<see cref="IModel"/> contract and downloads it
    /// by its quant-qualified id (<see cref="OnboardingModelCard.ModelId"/>),
    /// showing byte progress and the overlay guidance, then loads it into the
    /// server and lands in the completion state.
    /// </summary>
    public async Task SelectCardAsync(OnboardingModelCard card)
    {
        ArgumentNullException.ThrowIfNull(card);
        if (!CanSelectModel || !_cards.Contains(card)) return;
        if (!TryBeginBusy()) return;
        try { await DownloadAndLoadCoreAsync(card); }
        finally { EndBusy(); }
    }

    /// <summary>Retries the model download for the last selected card.</summary>
    public async Task RetryDownloadAsync()
    {
        if (Stage != OnboardingStage.DownloadFailed || _selectedCard is not { } card) return;
        if (!TryBeginBusy()) return;
        try { await DownloadAndLoadCoreAsync(card); }
        finally { EndBusy(); }
    }

    /// <summary>Retries loading the already-downloaded selected model.</summary>
    public async Task RetryLoadAsync()
    {
        if (Stage != OnboardingStage.LoadFailed || _selectedModel is not { } model) return;
        if (!TryBeginBusy()) return;
        try { await LoadSelectedModelCoreAsync(model); }
        finally { EndBusy(); }
    }

    /// <summary>The model-page "try again", routed by which step failed.</summary>
    public Task RetryModelAsync() => Stage switch
    {
        OnboardingStage.CatalogFailed => LoadCardsAsync(),
        OnboardingStage.DownloadFailed => RetryDownloadAsync(),
        OnboardingStage.LoadFailed => RetryLoadAsync(),
        _ => Task.CompletedTask,
    };

    /// <summary>
    /// The model-page "choose a different model": the way out of
    /// <see cref="OnboardingStage.DownloadFailed"/>/<see cref="OnboardingStage.LoadFailed"/>
    /// back to the card choice — with the already-loaded cards (re-fetched
    /// only when the card list is gone). A selection, never a completion:
    /// nothing here ends the onboarding, and the retry beside it keeps
    /// repeating the failed card. A no-op outside the two failure stages, and
    /// busy-guarded like every command that runs work (also refusing a click
    /// that races a retry already in flight). The guard outlives the queued
    /// chooser transition (<see cref="EndBusy"/>): it releases only once the
    /// transition has applied, so neither a retry nor a selection runs against
    /// the stale failure stage in the dispatch gap.
    /// </summary>
    public async Task ChooseDifferentModelAsync()
    {
        if (Stage is not (OnboardingStage.DownloadFailed or OnboardingStage.LoadFailed)) return;
        if (!TryBeginBusy()) return;
        try
        {
            _selectedCard = null;
            _selectedModel = null;
            if (_cards.Count == 0)
            {
                // The card list is gone: the choice needs cards — fetch them
                // again through the catalog's own path (visible error + retry
                // if the catalog fails now).
                await LoadCardsCoreAsync();
                return;
            }
            Dispatch(() =>
            {
                Stage = OnboardingStage.ChoosingModel;
                ShowCards = true;
                ShowOverlay = false;
                ShowModelProgress = false;
                ErrorTitle = "";
                ErrorText = "";
                StatusText = ChoosingModelStatus;
                DetailText = ChoosingModelDetail;
            });
        }
        finally { EndBusy(); }
    }

    /// <summary>
    /// Cancels whatever is in flight (the window closing): the in-flight
    /// operation lands in <see cref="OnboardingStage.Cancelled"/> — paused,
    /// never presented as a failure. Only the active attempt is cancelled;
    /// every later attempt runs on its own fresh token, so an explicit
    /// retry/resume is never poisoned by this call.
    /// </summary>
    public void Cancel()
    {
        lock (_cancelGate) _attemptCancellation?.Cancel();
    }

    // ---- Flow core ----

    private async Task AttemptInstallAsync()
    {
        // Check once per window. An explicit runtime recovery retry must
        // still run the installer with the user's selected fallback policy.
        var checkExisting = Stage == OnboardingStage.SetupIdle;
        Dispatch(() =>
        {
            Stage = OnboardingStage.Installing;
            StatusText = checkExisting ? "Checking for llama.cpp…" : "Installing llama.cpp…";
            DetailText = "This can take a few minutes.";
            ErrorTitle = "";
            ErrorText = "";
            InstallLog.Clear();
            ShowInstallLog = true;
            ShowInstallProgress = true;
            _runtimeRecoveryOutput = "";
            RuntimeChoices = [];
            ShowRuntimeChoices = false;
            ResetRuntimeProgress();
            PrimaryActionText = checkExisting ? "Checking…" : "Installing…";
        });

        InstallRunResult result;
        var cancel = AttemptToken;
        try
        {
            if (checkExisting)
            {
                _installed = await _host.TryUseInstalledRuntimeAsync(cancel);
                cancel.ThrowIfCancellationRequested();
                if (_installed)
                {
                    await StartServerThenAdvanceAsync();
                    return;
                }
                Dispatch(() =>
                {
                    StatusText = "Installing llama.cpp…";
                    PrimaryActionText = "Installing…";
                });
            }
            cancel.ThrowIfCancellationRequested();
            result = await _host.InstallAsync(
                new InstallAttemptOptions(RequireRuntime: !_allowRuntimeFallback),
                ProgressFor<InstallOutput>(OnboardingStage.Installing, AppendInstallLine), cancel);
            cancel.ThrowIfCancellationRequested();

            // -1 means no process exit; 0 with Success=false failed post-install verification.
            if (!result.Success && result.ExitCode is not (0 or -1))
            {
                var output = RetainedOutput(result);
                if (InstallRuntimeGuidance.ClassifyRuntimeFailure(output) is { } vendor)
                {
                    var options = await ResolveRuntimeOptionsAsync(vendor, cancel);
                    cancel.ThrowIfCancellationRequested();
                    Dispatch(() =>
                    {
                        _runtimeRecoveryOutput = output;
                        RuntimeChoices = options.Select(ToChoice).ToList();
                        ShowRuntimeRecovery();
                    });
                    return;
                }
            }
        }
        catch (Exception ex)
        {
            ApplySetupException("The llama.cpp setup failed", ex);
            return;
        }

        if (!result.Success)
        {
            ApplySetupError(FailureTitle(result), FailureDetail(result));
            return;
        }

        _installed = true;
        await StartServerThenAdvanceAsync();
    }

    private async Task<IReadOnlyList<RuntimeInstallerOption>> ResolveRuntimeOptionsAsync(
        RuntimeVendor vendor, CancellationToken cancel)
    {
        try
        {
            cancel.ThrowIfCancellationRequested();
            return await _host.RuntimeOptionsAsync(vendor, cancel);
        }
        catch (Exception ex) when (!cancel.IsCancellationRequested)
        {
            Log.Warn(ex, "runtime installer lookup failed; using the bundled download options");
            return _host.RuntimeOptions(vendor);
        }
    }

    private void ResetRuntimeProgress()
    {
        ShowRuntimeProgress = false;
        _runtimeProgressReported = false;
        RuntimeProgressIndeterminate = false;
        RuntimeProgressPercent = 0;
        RuntimeProgressText = "";
        ShowRecoveryStatus = false;
        RecoveryStatusText = "";
    }

    private void ShowRuntimeRecovery()
    {
        Stage = OnboardingStage.RuntimeRecovery;
        StatusText = "Graphics acceleration is optional";
        DetailText = "For faster responses, install the software for your graphics card. " +
            "Or continue now and Llama will use what’s available on this PC.";
        ShowInstallProgress = false;
        ResetRuntimeProgress();
        ShowRuntimeChoices = true;
        PrimaryActionText = "Continue setup";
    }

    private async Task StartServerThenAdvanceAsync()
    {
        Dispatch(() =>
        {
            if (Stage != OnboardingStage.Installing) InstallLog.Clear();
            Stage = OnboardingStage.StartingServer;
            StatusText = "Starting the local server…";
            DetailText = "llama.cpp is installed. The server will run your models on this PC.";
            ErrorTitle = "";
            ErrorText = "";
            ShowInstallLog = false;
            ShowInstallProgress = false;
            PrimaryActionText = "Starting server…";
        });

        var cancel = AttemptToken;
        try
        {
            cancel.ThrowIfCancellationRequested();
            var (started, failure) = await _host.StartServerAsync(cancel);
            cancel.ThrowIfCancellationRequested();
            if (!started)
            {
                ApplySetupError("The server failed to start", string.IsNullOrWhiteSpace(failure)
                    ? "The local server didn’t respond. Try starting it again." : failure);
                return;
            }
        }
        catch (Exception ex)
        {
            ApplySetupException("The server failed to start", ex);
            return;
        }

        await LoadCardsCoreAsync();
    }

    private const string ChoosingModelStatus = "Choose your first model";
    private const string ChoosingModelDetail =
        "Choose a model to run on this PC. You can also download one later from the system tray.";

    private async Task LoadCardsCoreAsync()
    {
        Dispatch(() =>
        {
            OnModelPage = true;
            Stage = OnboardingStage.LoadingCards;
            StatusText = "Loading starter models…";
            DetailText = "The local server is ready. Finding starter models…";
            ErrorTitle = "";
            ErrorText = "";
            ShowInstallProgress = false;
            ShowCards = false;
            ShowOverlay = false;
            ShowModelProgress = false;
        });

        IReadOnlyList<OnboardingModelCard> cards;
        try
        {
            cards = await _host.LoadModelCardsAsync(AttemptToken);
            AttemptToken.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (AttemptToken.IsCancellationRequested)
        {
            ApplyCancelled();
            return;
        }
        catch (Exception ex)
        {
            ApplyCatalogError(RequestError(ex));
            return;
        }

        if (cards.Count == 0)
        {
            ApplyCatalogError(null);
            return;
        }

        Dispatch(() =>
        {
            Stage = OnboardingStage.ChoosingModel;
            Cards = cards;
            ShowCards = true;
            StatusText = ChoosingModelStatus;
            DetailText = ChoosingModelDetail;
        });
    }

    private async Task DownloadAndLoadCoreAsync(OnboardingModelCard card)
    {
        // Adapt the flat card onto the existing Repository/IModel contract —
        // the quant-qualified ServerModelId is what the server downloads.
        var model = ToModel(card);
        _selectedCard = card;
        _selectedModel = model;
        var cancel = AttemptToken;

        Dispatch(() =>
        {
            _lastDownloadFailure = null;
            Stage = OnboardingStage.DownloadingModel;
            StatusText = $"Preparing {card.Name}…";
            DetailText = $"{card.Quant} · {card.Size}";
            ErrorTitle = "";
            ErrorText = "";
            ShowCards = false;
            ShowOverlay = true;
            ShowModelProgress = true;
            ModelProgressFraction = 0;
            ModelProgressIndeterminate = true;
            ModelProgressText = "Checking this PC…";
        });

        try
        {
            // A previous attempt may have finished the download before the
            // window closed. Never charge for a second copy, or POST another
            // download, for the exact build the server already has.
            var existing = await _host.FindModelAsync(model, cancel);
            cancel.ThrowIfCancellationRequested();
            if (existing?.IsLoaded == true)
            {
                ApplyComplete(card.Name);
                return;
            }
            if (existing?.IsLoading == true)
            {
                await LoadSelectedModelCoreAsync(model, alreadyLoading: true);
                return;
            }
            if (existing?.IsDownloading == true)
            {
                ApplyDownloadError("This download is already running. Check its progress in the system tray, then try again.");
                return;
            }

            if (string.Equals(existing?.Status, "unloaded", StringComparison.OrdinalIgnoreCase))
            {
                await LoadSelectedModelCoreAsync(model);
                return;
            }

            // The server retains partial bytes but doesn't report their size.
            // Charging for the full file again can make a resume impossible.
            if (existing?.IsIncomplete != true && card.SizeBytes > 0 &&
                !_host.HasEnoughDiskSpace(card.SizeBytes, out var freeBytes))
            {
                ApplyDownloadError(
                    $"This download needs {DownloadProgressPresentation.FormatBytes(card.SizeBytes)}, " +
                    $"but only {DownloadProgressPresentation.FormatBytes(freeBytes)} is free on the model cache drive. " +
                    "Free up space or choose a smaller model.", "Not enough disk space");
                return;
            }

            ModelFitCheck? fit = null;
            try
            {
                fit = await _host.CheckModelFitAsync(card.Parameters, card.Quant, card.SizeBytes, cancel);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.Warn(ex, "model fit unknown; allowing the download");
            }
            cancel.ThrowIfCancellationRequested();
            if (fit is { Fits: false })
            {
                ApplyDownloadError(fit.Details, "Not enough memory for this model");
                return;
            }

            Dispatch(() =>
            {
                StatusText = $"Downloading {card.Name}…";
                ModelProgressText = "Starting download…";
            });
            var downloaded = await _host.DownloadModelAsync(model,
                ProgressFor<ModelDownloadProgress>(OnboardingStage.DownloadingModel, ApplyDownloadProgress), cancel);
            cancel.ThrowIfCancellationRequested();
            if (!downloaded)
            {
                ApplyDownloadError(null);
                return;
            }
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            ApplyCancelled();
            return;
        }
        catch (Exception ex)
        {
            ApplyDownloadError(RequestError(ex));
            return;
        }

        await LoadSelectedModelCoreAsync(model);
    }

    private async Task LoadSelectedModelCoreAsync(Repository model, bool alreadyLoading = false)
    {
        var name = _selectedCard?.Name ?? "The model";
        Dispatch(() =>
        {
            Stage = OnboardingStage.LoadingModel;
            StatusText = $"Loading {name}…";
            DetailText = "Waiting for the local server to finish loading the model.";
            ErrorTitle = "";
            ErrorText = "";
            // The load presents itself alone: the card grid is hidden and the
            // overlay guidance on — a load retry must never leave the
            // chooser's cards on screen beside the load or the completion
            // that follows it.
            ShowCards = false;
            ShowOverlay = true;
            ShowModelProgress = true;
            ModelProgressFraction = 0;
            ModelProgressIndeterminate = true;
            ModelProgressText = "Loading…";
        });

        var cancel = AttemptToken;
        try
        {
            cancel.ThrowIfCancellationRequested();
            var accepted = alreadyLoading || await _host.LoadModelAsync(model,
                ProgressFor<double>(OnboardingStage.LoadingModel, ApplyLoadProgress), cancel);
            cancel.ThrowIfCancellationRequested();
            if (!accepted)
            {
                ApplyLoadError(null);
                return;
            }

            // The POST accepts the request, not the result. A broken or
            // unavailable progress stream is not evidence of residency.
            var resident = await _host.WaitForModelLoadedAsync(model, TimeSpan.FromMinutes(3), cancel);
            cancel.ThrowIfCancellationRequested();
            if (!resident)
            {
                ApplyLoadError("The server accepted the request but didn't finish loading the model. " +
                    "The files are still on this PC. Retry the load or choose a smaller model.");
                return;
            }
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            ApplyCancelled();
            return;
        }
        catch (Exception ex)
        {
            ApplyLoadError(RequestError(ex));
            return;
        }

        ApplyComplete(name);
    }

    private void ApplyComplete(string name) => Dispatch(() =>
    {
        Stage = OnboardingStage.Complete;
        StatusText = "You're all set";
        DetailText = $"{name} is ready. Llama will keep running in the system tray when you close this window.";
        ShowOverlay = true;
        ShowModelProgress = false;
    });

    // ---- Outcome application (all dispatched) ----

    private void ApplyCancelled() => Dispatch(() =>
    {
        // Cancellation (the window closing) is a pause, not a failure: no
        // error, no fake result — the next attempt can simply run again.
        Stage = OnboardingStage.Cancelled;
        StatusText = "Setup paused";
        DetailText = "Nothing failed — continue whenever you like.";
        ShowInstallProgress = false;
        ShowRuntimeProgress = false;
        ShowModelProgress = false;
        ShowOverlay = false;
        ErrorTitle = "";
        ErrorText = "";
        PrimaryActionText = "Continue setup";
    });

    private void ApplySetupException(string title, Exception ex)
    {
        if (AttemptToken.IsCancellationRequested) ApplyCancelled();
        else ApplySetupError(title, ex is OperationCanceledException timeout ? TimeoutDetail(timeout) : ex.Message);
    }

    private void ApplySetupError(string title, string detail) => Dispatch(() =>
    {
        if (Stage == OnboardingStage.DownloadingRuntime)
        {
            // Keep the original choices and vendor links available for a manual download.
            ShowRuntimeRecovery();
        }
        else
        {
            Stage = OnboardingStage.SetupFailed;
            StatusText = _installed ? "llama.cpp is installed" : "Setup couldn’t finish";
            DetailText = _installed
                ? "You can retry starting the local server without reinstalling llama.cpp."
                : "Check the details below and try again.";
            ShowInstallProgress = false;
            PrimaryActionText = _installed ? "Retry server start" : "Try again";
        }
        ErrorTitle = title;
        ErrorText = string.IsNullOrWhiteSpace(detail)
            ? "No further detail was reported. Retry the setup."
            : detail.Trim();
    });

    private void ApplyAwaitingRuntime(string message) => Dispatch(() =>
    {
        Stage = OnboardingStage.AwaitingRuntimeInstall;
        StatusText = "Continue when you’re ready";
        DetailText = "Finish the installation first for faster responses, or continue without it.";
        // Hides ONLY the choices list: the panel, the recovery status and the
        // download's progress record stay on screen (ShowRuntimePanel) — this
        // state is exactly when the user reads what actually happened. The
        // download is over, so the bar stops animating; when nothing was ever
        // reported, the line says so instead of keeping a stale "Starting…".
        ShowRuntimeChoices = false;
        RuntimeProgressIndeterminate = false;
        if (!_runtimeProgressReported)
        {
            RuntimeProgressPercent = 0;
            RuntimeProgressText = "No download progress was reported.";
        }
        RecoveryStatusText = message;
        ShowRecoveryStatus = true;
        PrimaryActionText = "Continue setup";
    });

    private void ApplyCatalogError(string? detail) => Dispatch(() =>
    {
        Stage = OnboardingStage.CatalogFailed;
        StatusText = "Starter models aren't available";
        DetailText = "Your server is ready. Try again or choose a model later from the system tray.";
        ErrorTitle = "Model catalog";
        ErrorText = string.IsNullOrWhiteSpace(detail)
            ? "No suitable models were found. Check your connection and try again."
            : detail.Trim();
        ShowCards = false;
    });

    private void ApplyDownloadError(string? detail, string status = "The model couldn't be downloaded") => Dispatch(() =>
    {
        Stage = OnboardingStage.DownloadFailed;
        StatusText = status;
        DetailText = "Try again, choose another model, or finish setup without a model.";
        ErrorTitle = _selectedCard?.Name ?? "Download failed";
        // Progress and outcome are both queued. Read the report here, not
        // on the worker before the dispatcher has applied the final message.
        if (detail is null && _lastDownloadFailure is { } failure)
            detail = failure.Kind == DownloadFailureKind.Unknown
                ? failure.RawDetail : $"{failure.Headline} {failure.Guidance}";
        ErrorText = string.IsNullOrWhiteSpace(detail)
            ? "The download stopped before it finished. Check your connection and try again."
            : detail.Trim();
        ShowModelProgress = false;
        ShowOverlay = false;
    });

    private void ApplyLoadError(string? detail) => Dispatch(() =>
    {
        Stage = OnboardingStage.LoadFailed;
        StatusText = "The model couldn't be loaded";
        DetailText = "You can retry without downloading the model again.";
        ErrorTitle = _selectedCard?.Name ?? "Load failed";
        ErrorText = string.IsNullOrWhiteSpace(detail)
            ? "The server did not load the model. The downloaded files are kept — retry the load."
            : detail.Trim();
        ShowModelProgress = false;
        ShowOverlay = false;
    });

    // ---- Progress sinks (each report is marshalled as one UI update) ----

    private IProgress<T> ProgressFor<T>(OnboardingStage stage, Action<T> apply)
    {
        var attempt = AttemptToken;
        return new Sink<T>(Dispatch, value =>
        {
            if (Stage == stage && !attempt.IsCancellationRequested && AttemptToken == attempt)
                apply(value);
        });
    }

    private void AppendInstallLine(InstallOutput line)
    {
        // Both streams stream through here; the flag keeps them tellable apart.
        InstallLog.Add(new OnboardingLogLine(line.Text, line.IsError));
        while (InstallLog.Count > 400)
            InstallLog.RemoveAt(0);
    }

    private void ApplyRuntimeProgress(RuntimeDownloadProgress progress)
    {
        _runtimeProgressReported = true;
        if (progress.TotalBytes is { } total && total > 0)
        {
            RuntimeProgressIndeterminate = false;
            RuntimeProgressPercent = Math.Clamp(100.0 * progress.BytesReceived / total, 0, 100);
            RuntimeProgressText =
                $"{DownloadProgressPresentation.FormatBytes(progress.BytesReceived)} / {DownloadProgressPresentation.FormatBytes(total)}";
        }
        else
        {
            RuntimeProgressIndeterminate = true;
            RuntimeProgressPercent = 0;
            RuntimeProgressText = $"{DownloadProgressPresentation.FormatBytes(progress.BytesReceived)} downloaded";
        }
    }

    private void ApplyDownloadProgress(ModelDownloadProgress progress)
    {
        if (progress.Failed)
        {
            _lastDownloadFailure = DownloadFailurePresentation.ClassifyReport(progress);
            return;
        }
        if (progress.Done)
        {
            ModelProgressFraction = 1;
            ModelProgressIndeterminate = false;
            ModelProgressText = "Download complete";
            return;
        }
        ModelProgressFraction = progress.Fraction;
        ModelProgressIndeterminate = progress.TotalBytes <= 0;
        ModelProgressText = progress.TotalBytes > 0
            ? $"{DownloadProgressPresentation.FormatBytes(progress.DownloadedBytes)} / {DownloadProgressPresentation.FormatBytes(progress.TotalBytes)}"
            : progress.Message ?? $"{DownloadProgressPresentation.FormatBytes(progress.DownloadedBytes)} downloaded";
    }

    private void ApplyLoadProgress(double fraction)
    {
        if (!double.IsFinite(fraction)) return;
        ModelProgressIndeterminate = false;
        ModelProgressFraction = Math.Clamp(fraction, 0, 1);
        ModelProgressText = $"{Math.Round(ModelProgressFraction * 100)}% loaded";
    }

    // ---- Pure helpers ----

    /// <summary>
    /// The attempt's raw stdout+stderr — the only text the runtime guidance
    /// ever sees (classification and the vendor download page), never the
    /// failure message and never anything device-derived.
    /// </summary>
    private static string RetainedOutput(InstallRunResult result) => result.Stdout + "\n" + result.Stderr;

    /// <summary>The card adapted onto the existing model contract.</summary>
    private static Repository ToModel(OnboardingModelCard card) => new()
    {
        Name = card.Repo,
        Quant = card.Quant,
        Description = card.Description,
        License = card.License,
        Parameters = card.Parameters,
        Size = card.Size,
        DisplayName = card.Name,
        Brand = card.Brand,
        InputModalities = card.InputModalities,
        SizeBytes = card.SizeBytes,
    };

    private static OnboardingRuntimeChoice ToChoice(RuntimeInstallerOption option) => new(
        option,
        option.Vendor switch
        {
            RuntimeVendor.Nvidia => "NVIDIA CUDA",
            RuntimeVendor.Amd => "AMD HIP / ROCm",
            _ => option.Vendor.ToString(),
        },
        option.Message);

    /// <summary>
    /// The failure headline — the real exit code when the script ran and
    /// exited nonzero; an honest "before the installer ran" when no exit code
    /// exists (the <c>-1</c> sentinel); and, for a zero exit whose
    /// post-install binary/version proof failed, a verification-failure
    /// headline — "exited with code 0" would read like success.
    /// </summary>
    private static string FailureTitle(InstallRunResult result) => result.ExitCode switch
    {
        -1 => "The llama.cpp setup failed before the installer ran",
        0 => "The llama.cpp setup finished, but llama.cpp could not be verified",
        _ => $"The llama.cpp setup exited with code {result.ExitCode}",
    };

    /// <summary>The retained failure details: the result's message, else its streams.</summary>
    private static string FailureDetail(InstallRunResult result)
    {
        var detail = result.FailureMessage;
        if (string.IsNullOrWhiteSpace(detail))
            detail = string.IsNullOrWhiteSpace(result.Stderr) ? result.Stdout : result.Stderr;
        return string.IsNullOrWhiteSpace(detail)
            ? "No further detail was reported."
            : detail.Trim();
    }

    /// <summary>
    /// The retryable-failure detail for a request timeout: a timeout surfaces
    /// as <see cref="OperationCanceledException"/> exactly like a user
    /// cancel, but its story is "the request timed out" — plus whatever the
    /// exception itself carries.
    /// </summary>
    private static string TimeoutDetail(OperationCanceledException ex)
        => string.IsNullOrWhiteSpace(ex.Message)
            ? "The request timed out."
            : $"The request timed out. {ex.Message.Trim()}";

    private static string RequestError(Exception ex)
        => ex is OperationCanceledException timeout ? TimeoutDetail(timeout) : ex.Message;

    // ---- Plumbing ----

    public Task WhenIdleAsync()
    {
        lock (_cancelGate)
        {
            if (_attemptCancellation is null) return Task.CompletedTask;
            return (_idle ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }
    }

    private void NotifyBusyChanged()
    {
        OnPropertyChanged(nameof(IsBusy));
        OnPropertyChanged(nameof(CanRunPrimaryAction));
        OnPropertyChanged(nameof(CanSelectModel));
        OnPropertyChanged(nameof(ShowSkipModel));
    }

    private bool TryBeginBusy()
    {
        lock (_cancelGate)
        {
            if (_attemptCancellation is not null) return false;
            _attemptCancellation = new();
        }
        Dispatch(NotifyBusyChanged);
        return true;
    }

    /// <summary>
    /// Ends the attempt and releases the busy guard — but only after the
    /// attempt's own UI updates have applied. The release runs as one more
    /// dispatched action, queued behind every transition the attempt
    /// dispatched (the dispatch is FIFO), so <see cref="Stage"/> is already
    /// final when the next command can pass the guard again. The production
    /// marshal queues even from the UI thread (the window dispatches through
    /// <c>DispatcherQueue.TryEnqueue</c>): released eagerly, the guard would
    /// be free for a whole dispatcher hop while the stage still showed the
    /// old failure — a retry or selection in that gap would start work on the
    /// stale model. With the default inline dispatch the release is
    /// immediate, so tests stay synchronous.
    /// </summary>
    private void EndBusy()
    {
        Dispatch(() =>
        {
            lock (_cancelGate)
            {
                _attemptCancellation?.Dispose();
                _attemptCancellation = null;
                _idle?.TrySetResult();
                _idle = null;
            }
            NotifyBusyChanged();
        });
    }

    /// <summary>The token of the attempt currently holding the busy guard.</summary>
    private CancellationToken AttemptToken
    {
        get { lock (_cancelGate) return _attemptCancellation?.Token ?? CancellationToken.None; }
    }

    private void Dispatch(Action update) => _dispatch(update);

    /// <summary>
    /// Sets one runtime-panel flag and raises both it and the computed
    /// <see cref="ShowRuntimePanel"/> — the panel follows the three flags, so
    /// its bindings must hear about every flip.
    /// </summary>
    private void SetRuntimePanelFlag(ref bool field, bool value, [CallerMemberName] string? name = null)
    {
        if (field == value) return;
        field = value;
        OnPropertyChanged(name);
        OnPropertyChanged(nameof(ShowRuntimePanel));
    }

    private void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        OnPropertyChanged(name);
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    /// <summary>
    /// One <see cref="IProgress{T}"/> whose reports become single UI-thread
    /// updates — host work reports from its own threads; state changes stay
    /// on the UI thread (or inline under the tests' default dispatch).
    /// </summary>
    private sealed class Sink<T> : IProgress<T>
    {
        private readonly Action<Action> _dispatch;
        private readonly Action<T> _apply;

        public Sink(Action<Action> dispatch, Action<T> apply)
        {
            _dispatch = dispatch;
            _apply = apply;
        }

        public void Report(T value) => _dispatch(() => _apply(value));
    }
}
