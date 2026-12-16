using System.ComponentModel;
using System.Runtime.CompilerServices;
using LlamaApp.Common;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace LlamaApp.Views;

/// <summary>
/// Lightweight view-model item for a model row. Represents either a locally
/// downloaded GGUF model or a Hugging Face Hub model available for download.
/// Implements <see cref="INotifyPropertyChanged"/> so the UI can react to
/// download-progress updates in real time.
/// </summary>
public sealed class ModelItem : IModel, INotifyPropertyChanged
{
    private bool _isDownloading;
    private double _downloadFraction;
    private long _downloadedBytes;
    private long _downloadTotalBytes;
    private double _downloadBytesPerSecond;
    private bool _downloadFailed;
    private DownloadFailure? _downloadFailureInfo;
    private bool _downloadPaused;
    private bool _pendingFirstDownload;
    private CancellationTokenSource? _downloadCancellation;
    private bool _isLoading;
    private double _loadFraction;
    private bool _isLoaded;
    private bool _loadFailed;
    private ImageSource? _logo;
    private bool _canRemove = true;
    private string? _source;
    private bool _deleteAvailable = true;

    /// <summary>Display label (e.g. "GPT-OSS 20B (mxfp4)").</summary>
    public string Name { get; set; } = "";

    /// <summary>
    /// The actual Hugging Face repo id (e.g. "ggml-org/gpt-oss-20b-GGUF") used
    /// for server API calls. Separated from <see cref="Name"/> (the display
    /// label) so the UI shows a friendly name while the server gets the repo id.
    /// </summary>
    public string? RepoName { get; set; }

    // ---- IModel (explicit Name so IModel.Name returns the repo id) ----

    string IModel.Name => RepoName ?? Name;

    /// <summary>
    /// Server model id = <c>&lt;repo&gt;:&lt;quant&gt;</c> (or just <c>&lt;repo&gt;</c>
    /// when <see cref="Quant"/> is empty) — the form the llama server's
    /// <c>/models/load</c> requires. See <see cref="IModel.ServerModelId"/>.
    /// </summary>
    string IModel.ServerModelId => string.IsNullOrEmpty(Quant)
        ? (RepoName ?? Name)
        : $"{RepoName ?? Name}:{Quant}";

    public string Description { get; set; } = "";

    /// <summary>Short display name: the part of <see cref="Name"/> after the last '/'.</summary>
    public string DisplayName => Name.Split('/', StringSplitOptions.RemoveEmptyEntries).Last().Trim();

    /// <summary>
    /// <see cref="DisplayName"/> without the tag-carried parts: the trailing
    /// "(quant)" suffix and the standalone parameter-count token. Rows (and
    /// the details header) show this clean name — the quant rides in the
    /// chip next to it, the params in the subtitle/chip — so multi-quant
    /// repos stay distinguishable without stuffing everything into the name.
    /// </summary>
    public string RowDisplayName
    {
        get
        {
            var name = DisplayName;
            if (!string.IsNullOrEmpty(Quant) &&
                name.EndsWith("(" + Quant + ")", StringComparison.OrdinalIgnoreCase))
            {
                name = name[..^(Quant.Length + 2)].TrimEnd();
            }
            if (!string.IsNullOrWhiteSpace(Parameters))
            {
                // The params phrase is stripped only at a space boundary
                // ("Gemma 3 1B" → "Gemma 3", "Ministral 3 3B Reasoning" →
                // "Ministral 3"); inside a hyphenated slug
                // ("Ministral-3-3B-Reasoning") it is part of the name and stays.
                var idx = name.IndexOf(Parameters, StringComparison.OrdinalIgnoreCase);
                while (idx >= 0)
                {
                    var startOk = idx == 0 || name[idx - 1] == ' ';
                    var end = idx + Parameters.Length;
                    var endOk = end == name.Length || name[end] == ' ';
                    if (startOk && endOk)
                    {
                        var stripped = string.Join(' ',
                            name.Remove(idx, Parameters.Length)
                                .Split(' ', StringSplitOptions.RemoveEmptyEntries));
                        if (stripped.Length > 0) name = stripped;
                        break;
                    }
                    idx = name.IndexOf(Parameters, idx + 1, StringComparison.OrdinalIgnoreCase);
                }
            }
            return name;
        }
    }

    /// <summary>True when a quant label exists — drives the row's quant chip.</summary>
    public bool HasQuant => !string.IsNullOrWhiteSpace(Quant);

    /// <summary>True when a parameter count exists — drives the row's params chip.</summary>
    public bool HasParameters => !string.IsNullOrWhiteSpace(Parameters);

    private string? _filePath;

    /// <summary>
    /// The model's file on disk (the server's <c>path</c> — an enrolled-folder,
    /// imported or cached <c>.gguf</c>). Empty for rows whose file isn't known
    /// yet (a mid-download row until the server reports one). Drives the
    /// row's "reveal in Explorer" button; filled in late (the reconcile
    /// back-fills it for app-downloaded rows), hence the notifying setter.
    /// </summary>
    public string? FilePath
    {
        get => _filePath;
        set
        {
            if (_filePath == value) return;
            _filePath = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasFilePath));
        }
    }

    /// <summary>True when the model's file location is known — drives the
    /// row's "reveal in Explorer" button. Constant per row once set, so the
    /// action cell never shifts as the row flips load states.</summary>
    public bool HasFilePath => !string.IsNullOrWhiteSpace(_filePath);

    /// <summary>
    /// The row's tooltip: the full (possibly ellipsized) name, the catalog's
    /// one-line <see cref="Description"/> on a second line when known — so
    /// you can tell what a model is before downloading it — and the
    /// <see cref="FitNote"/> on a last line when the fit evaluation flagged
    /// the row as too big for this machine. Notifies (via
    /// <see cref="FitsOnDevice"/>/<see cref="FitNote"/>) because the fit
    /// evaluation lands after the rows are rendered.
    /// </summary>
    public string RowToolTip
    {
        get
        {
            var head = string.IsNullOrWhiteSpace(Description)
                ? Name
                : $"{Name}\n{Description}";
            return string.IsNullOrWhiteSpace(FitNote)
                ? head
                : $"{head}\n{FitNote}";
        }
    }

    public string Parameters { get; set; } = "";
    public string Size { get; set; } = "";

    /// <summary>
    /// Raw download size in bytes from the catalog (0 when unknown) — used by
    /// the disk-space preflight before a Recommended-row download starts.
    /// </summary>
    public ulong SizeBytes { get; set; }
    public string License { get; set; } = "";
    private bool _vision;
    public bool Vision
    {
        get => _vision;
        set
        {
            if (_vision == value) return;
            _vision = value;
            OnPropertyChanged();
        }
    }

    public bool Audio { get; private set; }
    public bool Video { get; private set; }

    /// <summary>Refreshes the same row from the server's declared inputs, including removals.</summary>
    public void ApplyInputModalities(IReadOnlyList<string> modalities)
    {
        Vision = modalities.Contains("image", StringComparer.OrdinalIgnoreCase);
        var audio = modalities.Contains("audio", StringComparer.OrdinalIgnoreCase);
        var video = modalities.Contains("video", StringComparer.OrdinalIgnoreCase);
        if (Audio != audio)
        {
            Audio = audio;
            OnPropertyChanged(nameof(Audio));
        }
        if (Video != video)
        {
            Video = video;
            OnPropertyChanged(nameof(Video));
        }
    }

    /// <summary>Quantization label, e.g. "Q4_0", "mxfp4" (used for ServerModelId).</summary>
    public string? Quant { get; set; } = null;

    // ---- Device-fit state (dims Recommended rows the machine can't run) ----

    private bool _fitsOnDevice = true;
    private string? _fitNote;

    /// <summary>
    /// Whether this machine can run the model — set by the fit evaluation
    /// (MainWindow.EvaluateRecommendedFitsAsync) from the
    /// <c>llama --list-devices</c> probe plus system RAM, after the rows are
    /// rendered. Defaults to <c>true</c>: an unknown machine size must never
    /// dim a row (fail open, same as the download preflight). A
    /// <c>false</c> row renders dimmed (<see cref="RowOpacity"/>) but stays
    /// clickable — the preflight still has the final say on click.
    /// </summary>
    public bool FitsOnDevice
    {
        get => _fitsOnDevice;
        set
        {
            if (_fitsOnDevice == value) return;

            _fitsOnDevice = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(RowOpacity));
            OnPropertyChanged(nameof(RowToolTip));
        }
    }

    /// <summary>
    /// Short reason the model doesn't fit (e.g. "May not fit: needs about
    /// 14.2 GB…"), surfaced as the tooltip's last line; <c>null</c> while it
    /// fits or the evaluation hasn't run.
    /// </summary>
    public string? FitNote
    {
        get => _fitNote;
        set
        {
            if (_fitNote == value) return;

            _fitNote = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(RowToolTip));
        }
    }

    /// <summary>
    /// Row opacity: a Recommended row the fit evaluation says the machine
    /// can't run renders dimmed instead of full-strength.
    /// </summary>
    public double RowOpacity => FitsOnDevice ? 1.0 : 0.4;
    /// <summary>
    /// The resolved brand logo (theme-dependent — see <see cref="ResolveLogo"/>).
    /// Notifies so the shell can re-resolve logos on a theme change.
    /// </summary>
    public ImageSource? Logo
    {
        get => _logo;
        set
        {
            if (ReferenceEquals(_logo, value)) return;
            _logo = value;
            OnPropertyChanged();
        }
    }
    /// <summary>True for Hub models that can be downloaded; false for locally available models (run/play).</summary>
    public bool Downloadable { get; set; }
    public string? Brand { get; set; }

    /// <summary>
    /// The server's <c>can_remove</c> verdict — true only for cache-sourced
    /// models <c>DELETE /models</c> accepts. The router's preset merge
    /// relabels cached models as <c>preset</c> (where the delete must go
    /// through the prune-and-restart flow instead), so this can flip under a
    /// live row.
    /// </summary>
    public bool CanRemove
    {
        get => _canRemove;
        set
        {
            if (_canRemove == value) return;
            _canRemove = value;
            OnPropertyChanged();
        }
    }

    /// <summary>Where the server found the model (e.g. <c>cache</c>, <c>preset</c>).</summary>
    public string? Source
    {
        get => _source;
        set
        {
            if (_source == value) return;
            _source = value;
            OnPropertyChanged();
        }
    }

    /// <summary>
    /// Whether the row may offer deletion at all — false for models the app
    /// must keep (enrolled folders, user override sections). Recomputed from
    /// the manager's delete classification whenever <see cref="CanRemove"/> /
    /// <see cref="Source"/> move or the delete-eligibility version bumps.
    /// </summary>
    public bool DeleteAvailable
    {
        get => _deleteAvailable;
        set
        {
            if (_deleteAvailable == value) return;
            _deleteAvailable = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(DeleteVisible));
        }
    }

    /// <summary>
    /// The manager's delete-eligibility version (LlamaManager.DeleteEligibilityVersion)
    /// this row's <see cref="DeleteAvailable"/> was last computed against.
    /// Classification also depends on local facts (folder enrollment, user
    /// override sections) that move without the server flags — the sync
    /// re-classifies when this version lags. Plain bookkeeping: never notifies.
    /// </summary>
    internal long DeleteEligibilityVersion { get; set; } = -1;

    /// <summary>
    /// Whether the manager withheld this row's delete because the server is
    /// busy with other models (LlamaManager.IsServerBusyForDelete): the
    /// preset-masked delete restarts the server and would unload them. The
    /// sync re-classifies when this flips. Plain bookkeeping: never notifies.
    /// </summary>
    internal bool DeleteBlockedByBusyServer { get; set; }
    /// <summary>
    /// The <see cref="FilePath"/> this row's delete classification was last
    /// computed against: the classification follows the file, so a path that
    /// moves under the row (the server reports a new one, the local
    /// resolution fills in) re-classifies on the next sync. Plain
    /// bookkeeping: never notifies.
    /// </summary>
    internal string? DeleteClassifiedPath { get; set; }

    /// <summary>
    /// Whether the app-managed server owned this row's delete classification
    /// (LlamaManager.IsAppManagedServerRunning): the classification changes
    /// with the server's ownership (adopted vs managed), so the sync
    /// re-classifies when this flips. Plain bookkeeping: never notifies.
    /// </summary>
    internal bool DeleteAppManaged { get; set; }

    // ---- Download progress state (drives the progress ring) ----

    /// <summary>True while a download is in flight; the row shows a progress ring.</summary>
    public bool IsDownloading
    {
        get => _isDownloading;
        set
        {
            if (_isDownloading == value) return;
                
            _isDownloading = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(PlayGlyphVisible));
            OnPropertyChanged(nameof(DeleteVisible));
            OnPropertyChanged(nameof(ProgressRingVisible));
            OnPropertyChanged(nameof(LoadingRingVisible));
            OnPropertyChanged(nameof(OpenGlyphVisible));
            OnPropertyChanged(nameof(IsIndeterminateDownload));
            OnPropertyChanged(nameof(DownloadPercentTextVisible));
            OnPropertyChanged(nameof(CancelDownloadVisible));
            OnPropertyChanged(nameof(CanPauseDownload));
            OnPropertyChanged(nameof(ResumeDownloadVisible));
            OnPropertyChanged(nameof(PausedPercentTextVisible));
            OnPropertyChanged(nameof(SubtitleText));
            NotifyAccessibleNameChanged();
        }
    }

    /// <summary>Download completion fraction (0..1); bound to the progress ring.</summary>
    public double DownloadFraction
    {
        get => _downloadFraction;
        set
        {
            if (!(Math.Abs(_downloadFraction - value) > 0.001)) return;
            
            _downloadFraction = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(DownloadProgressPercent));
            OnPropertyChanged(nameof(DownloadProgressText));
            OnPropertyChanged(nameof(DownloadPercentTextVisible));
            OnPropertyChanged(nameof(PausedPercentTextVisible));
            OnPropertyChanged(nameof(IsIndeterminateDownload));
            NotifyAccessibleNameChanged(); // the accessible name carries the percent
        }
    }

    /// <summary>
    /// Cancels an in-flight download. Created by the download driver
    /// (MainWindow.DownloadAndLaunchAsync) when the download starts and cleared
    /// when it ends; the row's cancel button calls
    /// <see cref="CancellationTokenSource.Cancel"/> on it. Stays null for
    /// downloads the app didn't start (WebUI / CLI) — those can't be canceled
    /// from the row, so the setter notifies <see cref="CancelDownloadVisible"/>
    /// to keep the cancel button in sync.
    /// </summary>
    public CancellationTokenSource? DownloadCancellation
    {
        get => _downloadCancellation;
        set
        {
            if (ReferenceEquals(_downloadCancellation, value)) return;
            _downloadCancellation = value;
            OnPropertyChanged(nameof(CancelDownloadVisible));
            OnPropertyChanged(nameof(CanPauseDownload));
        }
    }

    /// <summary>
    /// True when the user paused the download by clicking the progress ring.
    /// The server-side download is already aborted (pause reuses the cancel
    /// path — current servers retain the partial bytes for resume), so the
    /// row swaps the ring for a resume
    /// glyph in the same slot; clicking it restarts the download. Set by the
    /// row's pause button before the cancellation unwinds; cleared by the
    /// download driver on (re)start, completion, or failure.
    /// </summary>
    public bool DownloadPaused
    {
        get => _downloadPaused;
        set
        {
            if (_downloadPaused == value) return;
            _downloadPaused = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(PlayGlyphVisible));
            OnPropertyChanged(nameof(DeleteVisible));
            OnPropertyChanged(nameof(ResumeDownloadVisible));
            OnPropertyChanged(nameof(CancelDownloadVisible));
            OnPropertyChanged(nameof(PausedPercentTextVisible));
            OnPropertyChanged(nameof(SubtitleText));
            NotifyAccessibleNameChanged();
        }
    }

    /// <summary>
    /// True while the row's first download has never completed — set when a
    /// catalog row moves into the installed list to be downloaded (or when
    /// the poller first sees an externally-triggered download), cleared once
    /// a download finishes or the server lists the model as an actual cached
    /// model. Such a row has no file on disk, so when its download is
    /// canceled/abandoned the installed-list row is removed entirely —
    /// leaving it would show a "playable" model whose load attempt can only
    /// fail. Not bindable — bookkeeping for the row lifecycle.
    /// </summary>
    public bool PendingFirstDownload
    {
        get => _pendingFirstDownload;
        set
        {
            if (_pendingFirstDownload == value) return;
            _pendingFirstDownload = value;
            OnPropertyChanged();
        }
    }

    /// <summary>
    /// Bytes fetched so far, fed by the download driver (and the external-
    /// download watch) from the server's SSE progress events. Drives the
    /// detail line that replaces the subtitle while downloading.
    /// </summary>
    public long DownloadedBytes
    {
        get => _downloadedBytes;
        set
        {
            if (_downloadedBytes == value) return;
            _downloadedBytes = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(DownloadDetailText));
            OnPropertyChanged(nameof(SubtitleText));
            NotifyAccessibleNameChanged(); // the accessible name carries the percent
        }
    }

    /// <summary>Total bytes to fetch; 0 until the server reports a size.</summary>
    public long DownloadTotalBytes
    {
        get => _downloadTotalBytes;
        set
        {
            if (_downloadTotalBytes == value) return;
            _downloadTotalBytes = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(DownloadDetailText));
            OnPropertyChanged(nameof(SubtitleText));
            // A known total, not a non-zero byte count, makes the download
            // determinate. This also covers the first 0/total SSE event.
            OnPropertyChanged(nameof(HasDeterminateDownload));
            OnPropertyChanged(nameof(IsIndeterminateDownload));
            OnPropertyChanged(nameof(DownloadPercentTextVisible));
            NotifyAccessibleNameChanged();
        }
    }

    /// <summary>
    /// Smoothed download rate in bytes/sec, estimated by the download driver
    /// between throttled progress samples; 0 until the first estimate.
    /// </summary>
    public double DownloadBytesPerSecond
    {
        get => _downloadBytesPerSecond;
        set
        {
            if (Math.Abs(_downloadBytesPerSecond - value) < 1.0) return;
            _downloadBytesPerSecond = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(DownloadDetailText));
            OnPropertyChanged(nameof(SubtitleText));
        }
    }

    /// <summary>True if the download failed; the row shows an error indicator.</summary>
    public bool DownloadFailed
    {
        get => _downloadFailed;
        set
        {
            if (_downloadFailed == value) return;
            _downloadFailed = value;
            OnPropertyChanged();
            // A failed row swaps the play glyph for the warning + retry affordance.
            OnPropertyChanged(nameof(PlayGlyphVisible));
            OnPropertyChanged(nameof(DeleteVisible));
            // The subtitle (headline vs. size) and the warning-dot tooltip both
            // depend on this flag.
            OnPropertyChanged(nameof(SubtitleText));
            OnPropertyChanged(nameof(DownloadFailureTooltip));
            if (!value && _downloadFailureInfo is not null)
            {
                // Clear the classified detail alongside the flag at every
                // clear site (retry, resume, row removal) — a stale detail must
                // not linger on a row that's no longer failed.
                _downloadFailureInfo = null;
                OnPropertyChanged(nameof(DownloadFailureInfo));
            }
            NotifyAccessibleNameChanged();
        }
    }

    /// <summary>
    /// The classified download failure (headline + actionable guidance, plus
    /// the original technical detail), set by the download driver when a
    /// download fails. Null when the row isn't failed (or when classification
    /// wasn't available) — the row falls back to a plain "Download failed"
    /// label. Cleared automatically when <see cref="DownloadFailed"/> goes false.
    /// </summary>
    public DownloadFailure? DownloadFailureInfo
    {
        get => _downloadFailureInfo;
        set
        {
            if (ReferenceEquals(_downloadFailureInfo, value)) return;
            _downloadFailureInfo = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(SubtitleText));
            OnPropertyChanged(nameof(DownloadFailureTooltip));
        }
    }

    /// <summary>
    /// True when the last load request was rejected by the server (OOM, corrupt
    /// GGUF, …) or never confirmed — the row shows a warning + retry affordance
    /// instead of the play glyph, mirroring <see cref="DownloadFailed"/>. Set by
    /// the load driver (MainWindow.LoadAndWatchAsync); cleared when a load is
    /// (re)attempted and when the server reports the model loaded.
    /// </summary>
    public bool LoadFailed
    {
        get => _loadFailed;
        set
        {
            if (_loadFailed == value) return;
            _loadFailed = value;
            OnPropertyChanged();
            // A failed row swaps the play glyph for the warning + retry affordance.
            OnPropertyChanged(nameof(PlayGlyphVisible));
            OnPropertyChanged(nameof(DeleteVisible));
            NotifyAccessibleNameChanged();
        }
    }

    // ---- Model load state (drives the Available-row action cell) ----
    // The lifecycle of a local model row, left to right:
    //   unloaded --(play click)--> loading --(server reports loaded)--> loaded
    // A row that's mid-download shows the download ring first, then transitions
    // to loading once the download finishes and the load request is sent.

    /// <summary>
    /// True while a load request is in flight — the row shows a load ring
    /// (indeterminate until the server's <c>status_change</c> events report a
    /// fraction via <see cref="LoadFraction"/>). Set optimistically by the
    /// play-click handler; cleared by the model-state poller once the server
    /// reports the model as <c>loaded</c> (or by the load caller on rejection).
    /// </summary>
    public bool IsLoading
    {
        get => _isLoading;
        set
        {
            if (_isLoading == value) return;
            
            _isLoading = value;
            if (value) LoadingSinceUtc = DateTime.UtcNow;
            OnPropertyChanged();
            OnPropertyChanged(nameof(PlayGlyphVisible));
            OnPropertyChanged(nameof(DeleteVisible));
            OnPropertyChanged(nameof(LoadingRingVisible));
            OnPropertyChanged(nameof(OpenGlyphVisible));
            OnPropertyChanged(nameof(IsIndeterminateLoad));
            OnPropertyChanged(nameof(LoadPercentTextVisible));
            NotifyAccessibleNameChanged();
        }
    }

    /// <summary>When <see cref="IsLoading"/> last turned on — the poller uses
    /// it to time out an optimistic load the server never picked up (a lost
    /// request leaves the ring spinning forever otherwise).</summary>
    public DateTime LoadingSinceUtc { get; private set; }

    private string _loadFailureTooltip = "Couldn't load the model.";

    /// <summary>Why the load failed — shown on the failure dot. Fed by the
    /// model-state poller from the server's failed/exit-code report (see
    /// <see cref="Views.LoadFailurePresentation"/>).</summary>
    public string LoadFailureTooltip
    {
        get => _loadFailureTooltip;
        set
        {
            if (_loadFailureTooltip == value) return;
            _loadFailureTooltip = value;
            OnPropertyChanged();
        }
    }

    /// <summary>
    /// Load completion fraction (0..1), fed by the server's <c>status_change</c>
    /// SSE events while the model loads; 0 until the first event arrives (the
    /// load ring spins indeterminately until then — also the steady state for
    /// externally-triggered loads, which only the poller observes).
    /// </summary>
    public double LoadFraction
    {
        get => _loadFraction;
        set
        {
            if (!(Math.Abs(_loadFraction - value) > 0.001)) return;
            
            _loadFraction = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(LoadProgressPercent));
            OnPropertyChanged(nameof(LoadProgressText));
            OnPropertyChanged(nameof(LoadPercentTextVisible));
            OnPropertyChanged(nameof(IsIndeterminateLoad));
        }
    }

    /// <summary>
    /// True when the server reports the model as <c>loaded</c> — the row shows
    /// the OpenInNewWindow glyph (click to open the WebUI). Updated by the
    /// model-state poller.
    /// </summary>
    public bool IsLoaded
    {
        get => _isLoaded;
        set
        {
            if (_isLoaded == value) return;
            
            _isLoaded = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(PlayGlyphVisible));
            OnPropertyChanged(nameof(DeleteVisible));
            OnPropertyChanged(nameof(LoadingRingVisible));
            OnPropertyChanged(nameof(OpenGlyphVisible));
            NotifyAccessibleNameChanged();
        }
    }

    // ---- Derived UI state (avoids needing XAML value converters) ----

    // The Available-row action cell shows exactly one of: play (unloaded),
    // download ring (downloading from the Hub), load ring (load request
    // sent), or OpenInNewWindow (loaded). Download takes
    // priority over a load (a row can't load until it's downloaded).

    /// <summary>
    /// True when the play glyph should be visible (unloaded, idle). A failed
    /// download shows the warning + retry affordance instead of play — the
    /// model isn't (fully) cached, so loading it would just be rejected. A
    /// failed load shows the same affordance so the rejection isn't silent.
    /// </summary>
    public bool PlayGlyphVisible => !IsDownloading && !IsLoading && !IsLoaded && !DownloadFailed && !LoadFailed && !DownloadPaused;

    /// <summary>
    /// True when the row's delete affordance should be visible: the row is
    /// idle (the play-glyph state — never mid-use) AND the model is one the
    /// app can actually delete.
    /// </summary>
    public bool DeleteVisible => PlayGlyphVisible && DeleteAvailable;

    /// <summary>True when the download progress ring should be visible.</summary>
    public bool ProgressRingVisible => IsDownloading;

    /// <summary>
    /// True when the row's resume-download affordance should be visible — the
    /// paused state, occupying the progress ring's slot so pause/resume
    /// toggles in place. Excludes the transitional states a racing completion
    /// could otherwise leave behind (load ring up, or the failure pair).
    /// </summary>
    public bool ResumeDownloadVisible =>
        DownloadPaused && !IsDownloading && !IsLoading && !IsLoaded && !DownloadFailed;

    /// <summary>
    /// True when the progress ring's pause click can act — an app-driven
    /// download is in flight. Externally-triggered downloads (WebUI / CLI)
    /// have no <see cref="DownloadCancellation"/> source, so the ring's pause
    /// button disables rather than offering a no-op pause (same rule as the
    /// cancel button).
    /// </summary>
    public bool CanPauseDownload => IsDownloading && DownloadCancellation is not null;

    /// <summary>
    /// True when the row's cancel-download button should be visible — while an
    /// app-driven download is in flight, or while paused (there it abandons
    /// the partial download and returns the row to the play glyph).
    /// Externally-triggered downloads (WebUI / CLI) have no
    /// <see cref="DownloadCancellation"/> source, so the button hides rather
    /// than offering a no-op cancel.
    /// </summary>
    public bool CancelDownloadVisible =>
        (IsDownloading && DownloadCancellation is not null) ||
        (DownloadPaused && !IsDownloading);

    /// <summary>True when the load ring should be visible.</summary>
    public bool LoadingRingVisible => IsLoading && !IsDownloading;

    /// <summary>True when the OpenInNewWindow glyph should be visible (loaded).</summary>
    public bool OpenGlyphVisible => IsLoaded && !IsDownloading && !IsLoading;

    /// <summary>True once the server has supplied a total size, including at 0 bytes.</summary>
    public bool HasDeterminateDownload => DownloadTotalBytes > 0;

    /// <summary>True only while the server hasn't supplied a total size.</summary>
    public bool IsIndeterminateDownload => IsDownloading && !HasDeterminateDownload;

    /// <summary>Download completion as a percentage (0..100) for ProgressRing.Value.</summary>
    public double DownloadProgressPercent => DownloadFraction * 100;

    /// <summary>Download completion as a short label (e.g. "42%") shown under the ring.</summary>
    public string DownloadProgressText => $"{DownloadProgressPercent:0}%";

    /// <summary>
    /// True when the percent caption should be visible — while downloading with
    /// a known byte count (an indeterminate ring shows no caption).
    /// </summary>
    public bool DownloadPercentTextVisible => IsDownloading && HasDeterminateDownload;

    /// <summary>
    /// True when the frozen percent caption should show under the paused
    /// row's resume glyph — the download's last known completion, kept so the
    /// paused slot keeps the ring's shape.
    /// </summary>
    public bool PausedPercentTextVisible => DownloadPaused && !IsDownloading && DownloadFraction > 0;

    /// <summary>True when the load ring should spin indeterminately (no progress reported yet).</summary>
    public bool IsIndeterminateLoad => IsLoading && LoadFraction <= 0;

    /// <summary>Load completion as a percentage (0..100) for ProgressRing.Value.</summary>
    public double LoadProgressPercent => LoadFraction * 100;

    /// <summary>Load completion as a short label (e.g. "42%") shown under the load ring.</summary>
    public string LoadProgressText => $"{LoadProgressPercent:0}%";

    /// <summary>
    /// True when the load percent caption should be visible — while the load
    /// ring is up and a progress fraction has been reported.
    /// </summary>
    public bool LoadPercentTextVisible => LoadingRingVisible && LoadFraction > 0;

    /// <summary>
    /// The download detail line, e.g. "45 MB/s · ~4 min left" — speed and
    /// ETA only; the byte counts are conveyed by the progress ring
    /// (formatting rules live in <see cref="DownloadProgressPresentation"/>).
    /// </summary>
    public string DownloadDetailText => DownloadProgressPresentation.FormatDetail(
        DownloadedBytes, DownloadTotalBytes, DownloadBytesPerSecond);

    /// <summary>
    /// The row's subtitle line: on a failed row, the failure headline
    /// (<see cref="DownloadFailureInfo"/>); while a download with a known size
    /// runs, the live progress detail (<see cref="DownloadDetailText"/>); while
    /// paused, a "Paused" marker; otherwise the model's file <see cref="Size"/> alone
    /// — the parameter count rides in the chip ahead of it (same tag as the
    /// details view's parameter badge), so it isn't repeated here.
    /// </summary>
    public string SubtitleText => DownloadFailed && DownloadFailureInfo is { } failure
        ? failure.Headline
        : IsDownloading && DownloadTotalBytes > 0
            ? DownloadDetailText
            : DownloadPaused && DownloadTotalBytes > 0
                ? DownloadProgressPresentation.FormatPausedDetail()
                : Size;

    /// <summary>
    /// Tooltip for the row's download-failure warning dot: the classified
    /// headline + guidance, plus the original technical detail verbatim (no
    /// truncation). Falls back to the plain "Download failed" label when no
    /// classification is available.
    /// </summary>
    public string DownloadFailureTooltip => DownloadFailed && DownloadFailureInfo is { } failure
        ? string.IsNullOrWhiteSpace(failure.RawDetail)
            ? $"{failure.Headline} {failure.Guidance}"
            : $"{failure.Headline} {failure.Guidance}\n{failure.RawDetail}"
        : "Download failed";

    // ---- Row state signals ----
    // The running state is a green badge pinned to the logo tile; every other
    // state already has its own affordance (load ring, warning dot + retry,
    // progress ring). Screen readers get the state from the row's accessible
    // name, so no state is color-only.

    /// <summary>
    /// The row's accessible name, e.g. "Gemma 3, ready" / "Gemma 3, running"
    /// / "Gemma 3, downloading 42%".
    /// </summary>
    public string RowAccessibleName => $"{RowDisplayName}, {AccessibleStatusText}";

    private string AccessibleStatusText =>
        IsDownloading ? (HasDeterminateDownload ? $"downloading {DownloadProgressPercent:0}%" : "downloading")
        : DownloadPaused ? "download paused"
        : DownloadFailed || LoadFailed ? "error"
        : IsLoaded ? "running"
        : IsLoading ? "starting"
        : "ready";

    /// <summary>Re-notifies the row's accessible name (called from the state setters).</summary>
    private void NotifyAccessibleNameChanged()
        => OnPropertyChanged(nameof(RowAccessibleName));

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? prop = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));

    // Resolved-logo cache: parsing an SVG into an SvgImageSource isn't free,
    // and the same few brands repeat across every row — the Recommended list
    // alone can hold dozens of rows sharing ~6 brands, and the Available list
    // is rebuilt from scratch on every full populate. ImageSources are
    // shareable across Image elements, so one instance per brand serves all
    // rows. Callers are on the UI thread; the lock is belt-and-suspenders.
    private static readonly object LogoCacheLock = new();
    private static readonly Dictionary<string, ImageSource?> LogoCache = new(StringComparer.Ordinal);

    /// <summary>
    /// Set by the shell (MainWindow) from the effective theme: true while the
    /// dark theme is active → <see cref="ResolveLogo"/> picks the white
    /// &quot;.light&quot; SVG variants. Read/written on the UI thread, like the cache.
    /// </summary>
    public static bool UseLightLogos;

    /// <summary>
    /// Clears the resolved-logo cache. Called by the shell on a theme change,
    /// before re-resolving every row's <see cref="Logo"/>.
    /// </summary>
    public static void ClearLogoCache()
    {
        lock (LogoCacheLock) LogoCache.Clear();
    }

    /// <summary>
    /// Resolves a <see cref="Brand"/> to a bundled brand-logo ImageSource
    /// (Assets/Logos/&lt;logo&gt;.svg), using the brand→logo mapping. Returns
    /// null when the brand is unknown — the caller's fallback chain then runs
    /// (family-name match → author avatar → <see cref="GenericLogo"/>) so a
    /// row's tile is never empty. Instances are cached per brand (see
    /// <see cref="LogoCache"/>).
    ///
    /// <para>The bundled SVGs fill with <c>currentColor</c>, which
    /// <see cref="SvgImageSource"/> renders as black — invisible on the dark
    /// theme's Mica surface. When <see cref="UseLightLogos"/> is set, the
    /// white-filled &lt;logo&gt;.light.svg variant is used instead.</para>
    /// </summary>
    public static ImageSource? ResolveLogo(string? brand)
    {
        var logo = BrandToLogo(brand);
        // Dark theme → white artwork (the base variants rasterize black).
        // The theme variant becomes part of the cache key, so both themes'
        // instances coexist — same rule as GenericLogo below.
        return logo is null ? null : ResolveLogoFile(logo + (UseLightLogos ? ".light" : ""));
    }

    /// <summary>True when the brand has a bundled logo mark (see <see cref="ResolveLogo"/>).</summary>
    public static bool HasBrandLogo(string? brand) => BrandToLogo(brand) is not null;

    /// <summary>
    /// The brand logo, or the generic model icon when the brand has no
    /// bundled mark — the never-empty resolver for surfaces without an
    /// avatar fallback chain of their own.
    /// </summary>
    public static ImageSource ResolveLogoOrGeneric(string? brand) =>
        ResolveLogo(brand) ?? GenericLogo;

    /// <summary>
    /// The generic model icon (a chip glyph, <c>Assets/Logos/gguf.svg</c>): the
    /// fallback every logo path bottoms out at, so a row's tile is never
    /// empty. Theme-aware and cached like a brand logo — a local model with
    /// no catalog entry, no recognizable family name, and no author avatar
    /// still shows it. Never null.
    /// </summary>
    public static ImageSource GenericLogo =>
        ResolveLogoFile("gguf" + (UseLightLogos ? ".light" : ""));

    /// <summary>
    /// The shared rasterization/cache core of <see cref="ResolveLogo"/> and
    /// <see cref="GenericLogo"/>: loads <paramref name="logoFile"/> from
    /// Assets/Logos at a bounded 64px width, caching per file (the theme
    /// variant is part of the key, so both themes' instances coexist).
    /// </summary>
    private static ImageSource ResolveLogoFile(string logoFile)
    {
        lock (LogoCacheLock)
        {
            if (LogoCache.TryGetValue(logoFile, out var cached))
                return cached;

            // Rasterize at a bounded 64px width rather than the SVG's natural
            // size: the tile renders the logo at 24px logical (48px physical at
            // 200% scale), so a small raster keeps per-image memory down while
            // staying crisp on high-DPI displays. Setting only the width
            // preserves the aspect ratio.
            var source = new SvgImageSource(new Uri($"ms-appx:///Assets/Logos/{logoFile}.svg"))
            {
                RasterizePixelWidth = 64,
            };
            LogoCache[logoFile] = source;
            return source;
        }
    }

    /// <summary>
    /// Derives a brand for a local model from its file/repo NAME when the
    /// catalog has no entry for it — delegates to
    /// <see cref="Common.ModelBrandNames.BrandFromName"/> (the pure mapping).
    /// Returns null for names that match no known family; the caller then
    /// falls back to the author avatar / <see cref="GenericLogo"/>.
    /// </summary>
    public static string? LocalBrandFromName(string? name) =>
        Common.ModelBrandNames.BrandFromName(name);

    /// <summary>
    /// Brand → logo filename mapping (case-insensitive prefix match). Mirrors
    /// the macOS app's brandLogoAsset table. Returns null for unknown brands.
    /// </summary>
    private static string? BrandToLogo(string? brand)
    {
        if (string.IsNullOrWhiteSpace(brand)) return null;
        var b = brand.Trim();

        if (Has("qwen")) return "qwen";
        if (Has("gemma")) return "gemma";
        if (Has("openai")) return "gpt";
        if (Has("gpt")) return "gpt";
        if (Has("mistral")) return "mistral";
        if (Has("ministral")) return "mistral";
        if (Has("devstral")) return "mistral";
        if (Has("magistral")) return "mistral";
        if (Has("glm")) return "z";
        if (Has("nemotron")) return "nvidia";
        if (Has("nvidia")) return "nvidia";
        // Laguna is Poolside's; Clef is Cloudflare's; LFM is Liquid AI's;
        // Muse is Meta's; Inkling is Thinking Machines'.
        if (Has("laguna")) return "poolside";
        if (Has("poolside")) return "poolside";
        if (Has("deepseek")) return "deepseek";
        if (Has("clef")) return "cloudflare";
        if (Has("cloudflare")) return "cloudflare";
        if (Has("lfm")) return "liquid";
        if (Has("liquid")) return "liquid";
        if (Has("muse")) return "meta";
        if (Has("meta")) return "meta";
        if (Has("inkling")) return "inkling";
        if (Has("thinking machines")) return "inkling";

        return null;

        bool Has(string key) => b.StartsWith(key, StringComparison.OrdinalIgnoreCase);
    }
}
