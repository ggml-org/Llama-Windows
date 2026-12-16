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
    /// An install exit that is a runtime story — the strict first attempt
    /// exited nonzero, or a retry's output again pointed at a missing runtime:
    /// recovery choices are shown.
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
/// honest nonzero-exit recovery with output-derived runtime choices, the
/// "I installed it / retry" reinstall without the variable, server start) and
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

    // Synchronous double-tap guard: flips immediately (independent of when the
    // dispatch runs), so a second click while one operation is queued/running
    // is refused before any host call happens. The release waits for the
    // attempt's queued UI updates instead (see EndBusy).
    private int _busy;

    private bool _firstAttemptCompleted;
    private OnboardingModelCard? _selectedCard;
    private Repository? _selectedModel;
    private string? _lastDownloadFailure;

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
            OnPropertyChanged(nameof(ShowModelRetry));
            OnPropertyChanged(nameof(ShowChooseDifferentModel));
        }
    }

    /// <summary>True while an operation is in flight (every command refuses to overlap).</summary>
    public bool IsBusy => Volatile.Read(ref _busy) == 1;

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
            OnPropertyChanged(nameof(ShowModelRetry));
            OnPropertyChanged(nameof(ShowChooseDifferentModel));
        }
    }

    public bool ShowServerPage => !OnModelPage;
    public bool ShowModelPage => OnModelPage;

    /// <summary>The page-1 primary action ("install" / "I installed it — retry" / "try again").</summary>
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
    /// install could not be verified. In
    /// <see cref="OnboardingStage.RuntimeRecovery"/> the code is presented in
    /// <see cref="StatusText"/> instead and this reads "Setup details" — the
    /// numeric code is always shown, on one surface or the other.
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

    /// <summary>True while the overlay GIF + Alt+Space/Esc guidance belong on screen (download/load).</summary>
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
    /// The page-1 primary action, routed by stage: start the first strict
    /// attempt, or run the "I installed it / retry" recovery
    /// (<see cref="RetrySetupAsync"/>). A no-op while an operation is running
    /// (double-tap guard).
    /// </summary>
    public Task RunPrimaryActionAsync() => Stage switch
    {
        OnboardingStage.SetupIdle => StartSetupAsync(),
        OnboardingStage.Cancelled => _firstAttemptCompleted ? RetrySetupAsync() : StartSetupAsync(),
        OnboardingStage.RuntimeRecovery or OnboardingStage.AwaitingRuntimeInstall or OnboardingStage.SetupFailed
            => RetrySetupAsync(),
        _ => Task.CompletedTask,
    };

    /// <summary>
    /// The first install attempt: <see cref="InstallAttemptOptions.RequireRuntime"/>
    /// set (the install script's child environment gets <c>REQUIRE_RUNTIME=1</c>).
    /// A nonzero exit opens the runtime recovery; success starts the server
    /// and advances — only on success.
    /// </summary>
    public async Task StartSetupAsync()
    {
        if (!TryBeginBusy()) return;
        try { await AttemptInstallAsync(firstAttempt: true); }
        finally { EndBusy(); }
    }

    /// <summary>
    /// The explicit "I installed it / retry" action: a plain reinstall —
    /// <see cref="InstallAttemptOptions.RequireRuntime"/> off, so the variable
    /// is removed from the child environment — then the server, then page 2.
    /// Advances only on success. A nonzero exit whose retained output again
    /// points at a missing GPU runtime re-enters the runtime recovery (the
    /// guidance reappears instead of stranding the user without it); every
    /// other outcome is a visible error with this same retry, never an
    /// automatic loop.
    /// </summary>
    public async Task RetrySetupAsync()
    {
        if (!TryBeginBusy()) return;
        try { await AttemptInstallAsync(firstAttempt: false); }
        finally { EndBusy(); }
    }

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
        // A stale button can outlive its recovery UI (a click queued just as
        // the flow moved on): a runtime download starts only while the runtime
        // recovery is actually in play — the recovery stage or its
        // awaiting-the-user follow-up — never from a stale state.
        if (Stage is not (OnboardingStage.RuntimeRecovery or OnboardingStage.AwaitingRuntimeInstall)) return;
        if (!TryBeginBusy()) return;
        try
        {
            Dispatch(() =>
            {
                Stage = OnboardingStage.DownloadingRuntime;
                StatusText = "Downloading the runtime installer…";
                DetailText = option.Message;
                ErrorTitle = "";
                ErrorText = "";
                ShowRuntimeProgress = true;
                RuntimeProgressText = "Starting…";
                _runtimeProgressReported = false;
                ShowRecoveryStatus = false;
                PrimaryActionText = "Downloading runtime…";
            });

            RuntimeInstallResult result;
            try
            {
                result = await _host.DownloadRuntimeAsync(
                    option, new Sink<RuntimeDownloadProgress>(Dispatch, ApplyRuntimeProgress), AttemptToken);
            }
            catch (OperationCanceledException)
            {
                ApplyCancelled();
                return;
            }
            catch (Exception ex)
            {
                ApplySetupError("The runtime installer could not be downloaded", ex.Message);
                return;
            }

            switch (result.Outcome)
            {
                case RuntimeInstallOutcome.Launched:
                    ApplyAwaitingRuntime(
                        "The runtime installer was downloaded and started. Follow its steps to install the runtime, " +
                        "then retry the llama.cpp setup.");
                    break;

                case RuntimeInstallOutcome.Downloaded:
                    ApplyAwaitingRuntime(
                        "The runtime installer was downloaded" +
                        (result.InstallerPath is { Length: > 0 } path ? $" to {path}" : "") +
                        ". Run it to install the runtime, then retry the llama.cpp setup.");
                    break;

                case RuntimeInstallOutcome.OpenedEulaInBrowser:
                    // Honest awaiting-user state: a license page was opened,
                    // nothing was downloaded or run — the install is the
                    // user's to finish in the browser.
                    ApplyAwaitingRuntime(
                        (result.FailureMessage ?? "The download is a license (EULA) page, not an installer.") +
                        (result.OpenedPage is { } page ? $"\nLicense page: {page}" : ""));
                    break;

                default:
                    ApplySetupError(
                        "The runtime installer could not be downloaded",
                        result.FailureMessage ?? "The runtime download failed; nothing was saved or run.");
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
        // The same stale-state guard as InstallRuntimeAsync: the action lives
        // only in the runtime recovery and its awaiting-the-user follow-up.
        if (Stage is not (OnboardingStage.RuntimeRecovery or OnboardingStage.AwaitingRuntimeInstall)) return;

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
                $"Your browser did not open the {choice.Title} download page ({page.AbsoluteUri}). " +
                "Open the vendor's site yourself, or use \"Download & run installer\".";
        });
    }

    /// <summary>
    /// Loads (or reloads) the starter cards from the catalog — also the
    /// catalog retry. An error or an empty catalog lands in a visible retry
    /// state, never a blank page.
    /// </summary>
    public async Task LoadCardsAsync()
    {
        if (!TryBeginBusy()) return;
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
        if (Stage != OnboardingStage.ChoosingModel) return;
        if (!TryBeginBusy()) return;
        try { await DownloadAndLoadCoreAsync(card); }
        finally { EndBusy(); }
    }

    /// <summary>Retries the model download for the last selected card.</summary>
    public async Task RetryDownloadAsync()
    {
        if (_selectedCard is not { } card) return;
        if (!TryBeginBusy()) return;
        try { await DownloadAndLoadCoreAsync(card); }
        finally { EndBusy(); }
    }

    /// <summary>Retries loading the already-downloaded selected model.</summary>
    public async Task RetryLoadAsync()
    {
        if (_selectedModel is not { } model) return;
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

    private async Task AttemptInstallAsync(bool firstAttempt)
    {
        Dispatch(() =>
        {
            Stage = OnboardingStage.Installing;
            StatusText = firstAttempt ? "Installing llama.cpp…" : "Retrying the llama.cpp setup…";
            DetailText = "The installer streams its output below. This can take a few minutes.";
            ErrorTitle = "";
            ErrorText = "";
            ShowInstallLog = true;
            ShowInstallProgress = true;
            ShowRuntimeProgress = false;
            ShowRecoveryStatus = false;
            ShowRuntimeChoices = false;
            PrimaryActionText = firstAttempt ? "Installing…" : "Retrying…";
        });

        InstallRunResult result;
        try
        {
            // The environment choice of the flow: the strict first attempt
            // requires the GPU runtime (REQUIRE_RUNTIME=1 in the script's
            // child environment); the retry passes no flag, so the variable
            // is removed and the script's own fallback applies.
            result = await _host.InstallAsync(
                new InstallAttemptOptions(RequireRuntime: firstAttempt),
                new Sink<InstallOutput>(Dispatch, AppendInstallLine),
                AttemptToken);
        }
        catch (OperationCanceledException)
        {
            ApplyCancelled();
            return;
        }
        catch (Exception ex)
        {
            ApplySetupError("The llama.cpp setup failed", ex.Message);
            return;
        }
        _firstAttemptCompleted = true;

        if (result.Success)
        {
            await StartServerThenAdvanceAsync();
            return;
        }

        // A real nonzero process exit can be the runtime story. The strict
        // first attempt requires the GPU runtime (REQUIRE_RUNTIME=1), so every
        // real exit code is that story and offers the choices; the retry runs
        // without the requirement, and its nonzero exit is an ordinary failure
        // UNLESS the retained output again points at a missing runtime — then
        // the guidance must reappear instead of stranding the user with a
        // dead-end generic error. Classify ONLY the retained stdout/stderr
        // (never the failure message, never devices — no GPU probing); unknown
        // wording yields both vendors' choices on the strict attempt and the
        // ordinary failure on a retry (nothing in its output supports a
        // runtime story). ExitCode -1 is the contract's "no exit code exists"
        // sentinel (PowerShell never ran) and a zero exit here is a failed
        // post-install binary/version proof: neither is a process-exit runtime
        // story, so both fall through to the ordinary setup error below.
        if (result.ExitCode is not (0 or -1))
        {
            var vendor = InstallRuntimeGuidance.ClassifyOutput(RetainedOutput(result));
            if (firstAttempt || vendor is not RuntimeVendor.Unknown)
            {
                var options = await _host.RuntimeOptionsAsync(vendor, AttemptToken);
                ApplyRuntimeRecovery(result, options.Select(ToChoice).ToList());
                return;
            }
        }

        ApplySetupError(FailureTitle(result), FailureDetail(result));
    }

    /// <summary>
    /// The runtime-recovery state for a process-exit runtime story: the real
    /// exit code on show, the output-derived choices offered, the retained
    /// failure details one heading below — and the "I installed it — retry"
    /// action back to the plain reinstall.
    /// </summary>
    private void ApplyRuntimeRecovery(
        InstallRunResult result, IReadOnlyList<OnboardingRuntimeChoice> choices)
    {
        // Retain the attempt's raw stdout+stderr here: the vendor download
        // page is decided from exactly this text later (see OpenDownloadPage).
        _runtimeRecoveryOutput = RetainedOutput(result);
        Dispatch(() =>
        {
            Stage = OnboardingStage.RuntimeRecovery;
            StatusText = $"The llama.cpp setup exited with code {result.ExitCode}";
            DetailText =
                "The installer needs a GPU runtime to finish. Choose one below to download and run " +
                "its official installer, then retry the llama.cpp setup. " +
                "(These choices come from the installer output above — your GPU is never probed.)";
            RuntimeChoices = choices;
            ShowRuntimeChoices = true;
            ShowInstallProgress = false;
            ErrorTitle = "Setup details";
            ErrorText = FailureDetail(result);
            PrimaryActionText = "I installed it — retry";
        });
    }

    private async Task StartServerThenAdvanceAsync()
    {
        Dispatch(() =>
        {
            Stage = OnboardingStage.StartingServer;
            StatusText = "llama.cpp is installed. Starting the local server…";
            DetailText = "The local server runs your models; the starter model downloads through it.";
            ShowInstallProgress = false;
            PrimaryActionText = "Starting server…";
        });

        bool started;
        try
        {
            started = await _host.StartServerAsync(AttemptToken);
        }
        catch (OperationCanceledException)
        {
            ApplyCancelled();
            return;
        }
        catch (Exception ex)
        {
            ApplySetupError("The server failed to start", ex.Message);
            return;
        }

        if (!started)
        {
            ApplySetupError(
                "The server failed to start",
                "llama.cpp is installed, but the local server did not come up. " +
                "Retrying runs the llama.cpp setup again and then starts the server.");
            return;
        }

        await LoadCardsCoreAsync();
    }

    private const string ChoosingModelStatus = "Choose your first model";
    private const string ChoosingModelDetail =
        "It downloads to this PC and loads into the local server — you can swap models later.";

    private async Task LoadCardsCoreAsync()
    {
        Dispatch(() =>
        {
            OnModelPage = true;
            Stage = OnboardingStage.LoadingCards;
            StatusText = "Loading starter models…";
            DetailText = "Small, well-supported models curated from the model catalog.";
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
        }
        catch (OperationCanceledException ex)
        {
            // Only a cancelled attempt token is the window closing (a pause);
            // the catalog's request timeout throws the same exception type
            // and is the stage's retryable failure — never a dead-end
            // "Cancelled" the model page cannot escape.
            if (AttemptToken.IsCancellationRequested)
            {
                ApplyCancelled();
                return;
            }
            ApplyCatalogError(TimeoutDetail(ex));
            return;
        }
        catch (Exception ex)
        {
            ApplyCatalogError(ex.Message);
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
        _lastDownloadFailure = null;

        Dispatch(() =>
        {
            Stage = OnboardingStage.DownloadingModel;
            StatusText = $"Downloading {card.Name}…";
            DetailText = $"{card.Quant} · {card.Size} — the download runs through the local server.";
            ErrorTitle = "";
            ErrorText = "";
            ShowCards = false;
            ShowOverlay = true;
            ShowModelProgress = true;
            ModelProgressFraction = 0;
            ModelProgressIndeterminate = true;
            ModelProgressText = "Starting…";
        });

        // Preflights before a multi-GB download starts — the same guards the
        // tray's one-tap path applies (Views/MainWindow.xaml.cs
        // StartRecommendedDownloadAsync): disk space first (an unknown size
        // never blocks), then whether the model fits this machine. A failed
        // probe fails open — a guess we don't have must never block a
        // download.
        try
        {
            if (card.SizeBytes > 0 &&
                !_host.HasEnoughDiskSpace(card.SizeBytes, out var freeBytes))
            {
                ApplyDownloadError(
                    $"Not enough free disk space: the download needs {card.SizeBytes} bytes " +
                    $"but only {freeBytes} bytes are free. Free up some space and try again.");
                return;
            }

            var fit = await _host.CheckModelFitAsync(
                card.Parameters, card.Quant, card.SizeBytes, AttemptToken);
            if (!fit.Fits)
            {
                ApplyDownloadError(fit.Details);
                return;
            }
        }
        catch (OperationCanceledException ex)
        {
            // Same cancellation contract as the download below: only a
            // cancelled attempt token is the window closing (a pause); the
            // probe's request timeout is the stage's retryable failure.
            if (AttemptToken.IsCancellationRequested)
            {
                ApplyCancelled();
                return;
            }
            ApplyDownloadError(TimeoutDetail(ex));
            return;
        }
        catch (Exception ex)
        {
            Log.Warn(ex, "download preflight failed; allowing the download");
        }

        bool downloaded;
        try
        {
            downloaded = await _host.DownloadModelAsync(
                model, new Sink<ModelDownloadProgress>(Dispatch, ApplyDownloadProgress), AttemptToken);
        }
        catch (OperationCanceledException ex)
        {
            // Only a cancelled attempt token is the window closing (a pause);
            // the download's request timeout throws the same exception type
            // and is the stage's retryable failure.
            if (AttemptToken.IsCancellationRequested)
            {
                ApplyCancelled();
                return;
            }
            ApplyDownloadError(TimeoutDetail(ex));
            return;
        }
        catch (Exception ex)
        {
            ApplyDownloadError(ex.Message);
            return;
        }

        if (!downloaded)
        {
            ApplyDownloadError(_lastDownloadFailure);
            return;
        }

        await LoadSelectedModelCoreAsync(model);
    }

    private async Task LoadSelectedModelCoreAsync(Repository model)
    {
        var name = _selectedCard?.Name ?? "The model";
        Dispatch(() =>
        {
            Stage = OnboardingStage.LoadingModel;
            StatusText = $"Loading {name}…";
            DetailText = "Handing the model to the local server.";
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
            // Loading reports a fraction of its own — the download's
            // indeterminate flag must not leak into this state.
            ModelProgressIndeterminate = false;
            ModelProgressText = "Loading…";
        });

        bool loaded = false;
        var resident = false;
        try
        {
            loaded = await _host.LoadModelAsync(
                model, new Sink<double>(Dispatch, ApplyLoadProgress), AttemptToken);
            if (loaded)
            {
                // The load POST merely ACCEPTS the request (its stream can
                // break, the model process can take minutes to spawn): the
                // success claim below waits until the server actually lists
                // the model as resident.
                resident = await _host.WaitForModelLoadedAsync(
                    model, TimeSpan.FromMinutes(3), AttemptToken);
            }
        }
        catch (OperationCanceledException ex)
        {
            // Only a cancelled attempt token is the window closing (a pause);
            // the load's request timeout throws the same exception type and
            // is the stage's retryable failure.
            if (AttemptToken.IsCancellationRequested)
            {
                ApplyCancelled();
                return;
            }
            ApplyLoadError(TimeoutDetail(ex));
            return;
        }
        catch (Exception ex)
        {
            ApplyLoadError(ex.Message);
            return;
        }

        if (!loaded)
        {
            // Downloaded but not loaded: a failure, never claimed as success.
            ApplyLoadError(null);
            return;
        }

        if (!resident)
        {
            if (AttemptToken.IsCancellationRequested)
            {
                // The window closed while waiting for residency: still a
                // pause, never presented as a failure.
                ApplyCancelled();
                return;
            }
            // Accepted is not resident: without the confirmation the model
            // page would claim "downloaded and loaded" for a model the
            // server never made resident.
            ApplyLoadError(
                "The server accepted the load, but the model did not become resident in time. " +
                "The downloaded files are kept — retry the load.");
            return;
        }

        Dispatch(() =>
        {
            Stage = OnboardingStage.Complete;
            StatusText = "You're all set";
            DetailText =
                $"{name} is downloaded and loaded. Find Llama in the system tray — " +
                "and press Alt+Space anywhere to chat with it.";
            ShowOverlay = false;
            ShowModelProgress = false;
        });
    }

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

    private void ApplySetupError(string title, string detail) => Dispatch(() =>
    {
        Stage = OnboardingStage.SetupFailed;
        StatusText = "The setup needs another try";
        ErrorTitle = title;
        ErrorText = string.IsNullOrWhiteSpace(detail)
            ? "No further detail was reported. Retry the setup."
            : detail.Trim();
        ShowInstallProgress = false;
        ShowRuntimeProgress = false;
        ShowRecoveryStatus = false;
        ShowRuntimeChoices = false;
        PrimaryActionText = "Try again";
    });

    private void ApplyAwaitingRuntime(string message) => Dispatch(() =>
    {
        Stage = OnboardingStage.AwaitingRuntimeInstall;
        StatusText = "Finish the runtime install, then retry";
        DetailText = "The vendor's own installer (or its license page) is doing the work now.";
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
        PrimaryActionText = "I installed it — retry";
    });

    private void ApplyCatalogError(string? detail) => Dispatch(() =>
    {
        Stage = OnboardingStage.CatalogFailed;
        StatusText = "The starter models couldn't be loaded";
        ErrorTitle = "The model catalog didn't respond";
        ErrorText = string.IsNullOrWhiteSpace(detail)
            ? "No starter models are available right now. Check your connection and try again."
            : detail.Trim();
        ShowCards = false;
    });

    private void ApplyDownloadError(string? detail) => Dispatch(() =>
    {
        Stage = OnboardingStage.DownloadFailed;
        StatusText = "The download needs another try";
        ErrorTitle = $"{_selectedCard?.Name ?? "The model"} could not be downloaded";
        ErrorText = string.IsNullOrWhiteSpace(detail)
            ? "The model download did not finish. Retry to fetch it again."
            : detail.Trim();
        ShowModelProgress = false;
        ShowOverlay = true;
    });

    private void ApplyLoadError(string? detail) => Dispatch(() =>
    {
        Stage = OnboardingStage.LoadFailed;
        StatusText = "Loading needs another try";
        ErrorTitle = $"{_selectedCard?.Name ?? "The model"} was downloaded but did not load";
        ErrorText = string.IsNullOrWhiteSpace(detail)
            ? "The server did not load the model. The downloaded files are kept — retry the load."
            : detail.Trim();
        ShowModelProgress = false;
        ShowOverlay = true;
    });

    // ---- Progress sinks (each report is marshalled as one UI update) ----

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
            // Terminal failure reports carry the server's raw detail — keep it
            // for the visible error if the call itself also returns false.
            _lastDownloadFailure = progress.Message;
            return;
        }
        ModelProgressFraction = progress.Fraction;
        ModelProgressIndeterminate = progress.TotalBytes <= 0 && !progress.Done;
        ModelProgressText = progress.TotalBytes > 0
            ? $"{DownloadProgressPresentation.FormatBytes(progress.DownloadedBytes)} / {DownloadProgressPresentation.FormatBytes(progress.TotalBytes)}"
            : $"{DownloadProgressPresentation.FormatBytes(progress.DownloadedBytes)} downloaded";
    }

    private void ApplyLoadProgress(double fraction)
    {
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

    // ---- Plumbing ----

    private bool TryBeginBusy()
    {
        if (Interlocked.Exchange(ref _busy, 1) == 1) return false;
        var cancellation = new CancellationTokenSource();
        lock (_cancelGate) _attemptCancellation = cancellation;
        Dispatch(() =>
        {
            OnPropertyChanged(nameof(IsBusy));
            OnPropertyChanged(nameof(CanRunPrimaryAction));
            OnPropertyChanged(nameof(CanSelectModel));
        });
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
            Interlocked.Exchange(ref _busy, 0);
            lock (_cancelGate)
            {
                _attemptCancellation?.Dispose();
                _attemptCancellation = null;
            }
            OnPropertyChanged(nameof(IsBusy));
            OnPropertyChanged(nameof(CanRunPrimaryAction));
            OnPropertyChanged(nameof(CanSelectModel));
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
