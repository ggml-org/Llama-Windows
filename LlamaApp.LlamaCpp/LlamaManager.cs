using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using LlamaApp.Common;

namespace LlamaApp.Llama;

/// <summary>
/// Manages the local <c>llama</c> (llama.cpp) executable: detects an existing
/// installation, and downloads + runs the official
/// <a href="https://llama.app/install.ps1">install.ps1</a> when none is found.
///
/// <para>Mirrors the macOS app's <c>LlamaInstallManager</c> + <c>LlamaBinaries</c>:
/// <c>install.ps1</c> puts <c>llama</c> on the user PATH (its install dir,
/// <c>%LOCALAPPDATA%\Microsoft\WindowsApps</c>, is there by default), so the app
/// never hardcodes the binary location — it resolves <c>llama.exe</c> with a
/// <c>which</c>-style PATH lookup (<see cref="FindOnPath(string)"/>). A hit under
/// the install dir is the app-managed installation (may be installed/emptied);
/// a hit anywhere else is the user's own external installation and is left alone.
/// The installation is silent (writes under the user profile, no elevation needed).</para>
///
/// <para>Call <see cref="EnsureLlamaOrDownloadAsync"/> at startup; it adopts a
/// running server, launches one, or downloads the binary on demand, and reports
/// progress/state via <see cref="StateChanged"/>. Once the server is reachable,
/// <see cref="GetModelsAsync"/> lists locally available models via the
/// <c>GET /models</c> REST endpoint.
/// </para>
///
/// <para>A server the app starts is <b>managed</b>: its PID is written to
/// <c>%LOCALAPPDATA%\Llama\.llama.pid</c> right after spawn, so that after
/// an app crash the next instance still recognizes the surviving server as its
/// own — and kills it on exit (<see cref="StopServer"/>). Servers started any
/// other way (manually, whatever the binary) have no PID file and are left
/// alone.</para>
/// </summary>
public sealed class LlamaManager
{
    private static LlamaManager? _shared;

    /// <summary>
    /// Shared singleton, matching the macOS app's <c>.shared</c>. Created by
    /// <see cref="Initialize"/> with the configured server port — the app calls
    /// it once at startup (App.OnLaunched) before anything else can touch the
    /// manager (the MainWindow constructor subscribes to its events).
    /// </summary>
    public static LlamaManager Shared =>
        _shared ?? throw new InvalidOperationException(
            "LlamaManager.Initialize(serverPort) must be called once at startup before first use.");

    /// <summary>
    /// Creates the <see cref="Shared"/> singleton bound to
    /// <paramref name="serverPort"/> and <paramref name="listenAddress"/>.
    /// Must be called once at startup, before the first
    /// <see cref="Shared"/> access: every health probe / launch argument /
    /// REST URL derives from the construction values. Later changes go
    /// through <see cref="ApplyLaunchSettings"/> (which rebinds the client
    /// and, via <see cref="RestartServerAsync"/>, relaunches the server).
    /// A null,
    /// blank, or unparseable address falls back to loopback. When
    /// <paramref name="apiKey"/> is non-empty it is sent as a Bearer token on
    /// every request and passed to the server via the <c>LLAMA_API_KEY</c>
    /// environment variable.
    /// </summary>
    public static LlamaManager Initialize(int serverPort, string? listenAddress = null, string? apiKey = null)
    {
        if (_shared is not null)
            throw new InvalidOperationException("LlamaManager is already initialized.");
        if (serverPort is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(serverPort), "Port must be in 1..65535.");
        if (!System.Net.IPAddress.TryParse(listenAddress, out var parsed))
            listenAddress = Common.ListenAddresses.Localhost;
        else if (parsed.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
            listenAddress = Common.ListenAddresses.Localhost; // IPv4 only — matches the server's bind.
        _shared = new LlamaManager(serverPort, listenAddress, apiKey);
        return _shared;
    }

    /// <summary>URL of the official Windows install script.</summary>
    private static readonly Uri InstallScriptUrl = new(InstallScriptIntegrity.ExpectedScriptUrl);

    /// <summary>
    /// The install dir <c>install.ps1</c> targets — on the user PATH by default,
    /// which is how the script makes <c>llama</c> resolvable. Never probed
    /// directly (the binary is discovered via <see cref="FindOnPath(string)"/>);
    /// used to classify a PATH hit as managed vs external
    /// (<see cref="IsManagedPath"/>) and to back the Settings "Installation
    /// Folder" card.
    /// </summary>
    private static string ManagedDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps");

    /// <summary>
    /// The install directory the app manages — surfaced read-only in Settings
    /// ("Installation Folder" card). External (PATH) installations are never
    /// managed: their location comes from <see cref="BinaryPath"/> instead.
    /// <b>Shared:</b> this is the WindowsApps folder that also holds every
    /// other packaged app's execution aliases (winget.exe, python.exe, …),
    /// so only the names in <see cref="ManagedInstallArtifacts"/> may ever
    /// be deleted from it.
    /// </summary>
    public static string ManagedInstallDir => ManagedDir;

    /// <summary>
    /// <c>%USERPROFILE%\.llama</c> — the one per-user location MSIX
    /// file-system virtualization does NOT redirect: the packaged app writes
    /// here and the out-of-package llama.exe reads the same bytes at the same
    /// path. Everything the server reads from disk — the models-preset INI,
    /// the API-key file, the managed models dir — must live under this root:
    /// a <c>%LOCALAPPDATA%</c> write lands in <c>Packages\…\LocalCache</c>
    /// where the server cannot open it, and it then refuses to start or
    /// silently sees no models (issue #107 is the API-key instance of this).
    /// </summary>
    private static string SharedLlamaDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".llama");

    /// <summary>
    /// The app's local-models directory, passed to the llama server as
    /// <c>--models-dir</c>: <c>%USERPROFILE%\.llama\models</c>. The router scans
    /// it on every <c>GET /models</c>, and a <c>.gguf</c> dropped directly in
    /// it becomes a loadable model named after its file — which is how
    /// "Open With → Llama" on a .gguf works: the file is linked in here
    /// (<see cref="LocalModelImport"/>), then loaded by that id.
    ///
    /// <para>Under <see cref="SharedLlamaDir"/> and not
    /// <c>%LOCALAPPDATA%\Llama</c>: the server scans this directory from OUTSIDE
    /// the package identity, and an MSIX-virtualized write would land where
    /// the server cannot see it — the exact trap issue #107 hit with the
    /// API-key file. Content of the pre-fix location migrates on first use
    /// (see <see cref="EnsureManagedModelsDir"/>).</para>
    /// </summary>
    public static string ManagedModelsDir =>
        Path.Combine(SharedLlamaDir, "models");

    /// <summary>The pre-fix models dir, under the MSIX-virtualized
    /// <c>%LOCALAPPDATA%\Llama</c>; found content is moved to
    /// <see cref="ManagedModelsDir"/> on first use.</summary>
    private static string LegacyManagedModelsDir =>
        Path.Combine(Common.AppData.Root, "models");

    /// <summary>
    /// Ensures <see cref="ManagedModelsDir"/> exists, migrating content from
    /// the pre-fix (virtualized) location first. Idempotent and best-effort;
    /// a partially migrated dir resumes on the next call.
    /// </summary>
    internal static void EnsureManagedModelsDir()
    {
        MigrateManagedModelsDir(LegacyManagedModelsDir, ManagedModelsDir);
        Directory.CreateDirectory(ManagedModelsDir);
    }

    /// <summary>
    /// Moves everything under <paramref name="legacyDir"/> into
    /// <paramref name="targetDir"/> — the pre-fix models dir lived under the
    /// MSIX-virtualized <c>%LOCALAPPDATA%\Llama</c>, invisible to the
    /// out-of-package llama server. Per-entry best effort and retry-safe: an
    /// entry whose target name already exists is skipped (a resumed migration
    /// completes only what is left), and one that cannot move is logged and
    /// left behind. Returns the number of entries moved.
    /// </summary>
    internal static int MigrateManagedModelsDir(string legacyDir, string targetDir)
    {
        var moved = 0;
        try
        {
            if (!Directory.Exists(legacyDir)) return 0;
            Directory.CreateDirectory(targetDir);
            foreach (var entry in Directory.EnumerateFileSystemEntries(legacyDir))
            {
                var dest = Path.Combine(targetDir, Path.GetFileName(entry));
                if (File.Exists(dest) || Directory.Exists(dest)) continue;
                try
                {
                    if (Directory.Exists(entry)) Directory.Move(entry, dest);
                    else File.Move(entry, dest);
                    moved++;
                }
                catch (Exception ex)
                {
                    Log.Warn(ex, $"model dir migration: '{entry}' could not move; left behind");
                }
            }
            if (moved > 0)
                Log.Info($"model dir migration: moved {moved} entr{(moved == 1 ? "y" : "ies")} to '{targetDir}'");
            try { Directory.Delete(legacyDir); } catch { /* still has left-behind entries */ }
        }
        catch (Exception ex)
        {
            Log.Warn(ex, "model dir migration failed; the legacy location is left as-is");
        }
        return moved;
    }

    /// <summary>
    /// Brings a model file into <see cref="ManagedModelsDir"/> for the
    /// router to load — the "Open With" step for a local .gguf. Returns the
    /// imported model's id (the file name without extension); see
    /// <see cref="LocalModelImport.Import"/> for link/copy/no-op semantics.
    /// </summary>
    public static LocalModelImportResult ImportLocalModel(string sourcePath)
    {
        EnsureManagedModelsDir();
        return LocalModelImport.Import(sourcePath, ManagedModelsDir);
    }

    /// <summary>
    /// File names <c>install.ps1</c> can leave in <see cref="ManagedInstallDir"/>.
    /// The current script moves only <c>llama.exe</c> there (everything else
    /// lives in the <see cref="InstallScratchDir"/> it wipes on exit); older
    /// generations decompressed and probed directly in the install dir and can
    /// have left any of the others. Because the folder is shared, "emptying"
    /// must delete exactly these names and nothing else.
    /// </summary>
    internal static readonly IReadOnlyList<string> ManagedInstallArtifacts = new[]
    {
        "llama.exe",       // the installed server binary
        "llama.exe.old",   // re-install backup, if an install died mid-move
        "unzstd.exe",      // .zst decompressor (older scripts dropped it here)
        "cuda-probe.exe",  // hardware probes (older scripts ran them in place)
        "rocm-probe.exe",
        "vulkan-probe.exe",
        "featcode.exe",
        "tmp.zst",         // interrupted .zst extraction
    };

    /// <summary>
    /// <c>install.ps1</c>'s scratch directory (<c>%LOCALAPPDATA%\llama-app</c>):
    /// downloads and probes land here during an install, and the script
    /// deletes it on the way out — anything left is debris from an
    /// interrupted install (the partial <c>tmp.zst</c> can be large).
    /// </summary>
    internal static string InstallScratchDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "llama-app");

    /// <summary>
    /// Deletes exactly the known llama install artifacts from
    /// <paramref name="directory"/> — never other files: the real install dir
    /// is the shared WindowsApps folder whose other entries belong to other
    /// apps (deleting "everything in the folder" used to wipe their execution
    /// aliases). Each artifact is attempted independently, so one locked file
    /// counts as failed instead of aborting the rest. Returns (deleted,
    /// failed) counts; directory parameter for tests.
    /// </summary>
    internal static (int Deleted, int Failed) EmptyManagedInstall(string directory)
    {
        var deleted = 0;
        var failed = 0;
        foreach (var name in ManagedInstallArtifacts)
        {
            try
            {
                var path = Path.Combine(directory, name);
                if (File.Exists(path))
                {
                    File.Delete(path);
                    deleted++;
                }
            }
            catch (Exception ex)
            {
                failed++;
                Log.Warn(ex, $"could not delete install artifact '{name}'");
            }
        }
        return (deleted, failed);
    }

    /// <summary>
    /// Removes an interrupted install's scratch directory, if any — the folder
    /// is created and destroyed by <c>install.ps1</c> itself, so anything
    /// present is download debris. Best-effort and logged, like the artifact
    /// deletion. Directory parameter for tests.
    /// </summary>
    internal static void DeleteInstallScratch(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
        catch (Exception ex)
        {
            Log.Warn(ex, $"could not delete install scratch dir '{directory}'");
        }
    }

    /// <summary>
    /// The Settings "Empty" action: stops the managed server (llama.exe is
    /// otherwise locked), removes the known llama artifacts from the shared
    /// install dir, and clears interrupted-install debris from the scratch
    /// dir. Other apps' files in the shared folder are never touched.
    /// </summary>
    public (int Deleted, int Failed) EmptyManagedInstall()
    {
        StopServer();
        var result = EmptyManagedInstall(ManagedInstallDir);
        DeleteInstallScratch(InstallScratchDir);
        return result;
    }

    /// <summary>
    /// Where the resolved binary comes from — surfaced in the flyout footer, so
    /// an external installation isn't mistaken for the app's own (and a stale
    /// version isn't mistaken for a bug).
    /// </summary>
    public enum Origin
    {
        /// <summary>Not yet resolved — no binary found and no install attempted.</summary>
        Unknown,
        /// <summary>App-managed binary found in <see cref="ManagedInstallDir"/> (what <c>install.ps1</c> produces).</summary>
        Managed,
        /// <summary>Pre-existing installation found on PATH (not modified by the app).</summary>
        External,
    }

    /// <summary>Install lifecycle state, surfaced in the UI.</summary>
    public enum InstallState
    {
        /// <summary>Ready — a usable binary is present (or we haven't needed to act).</summary>
        Idle,
        /// <summary>Downloading/installing the app-managed binary.</summary>
        Installing,
        /// <summary>The installation failed; retry via <see cref="EnsureLlamaOrDownloadAsync"/>.</summary>
        Failed,
    }

    /// <summary>Server lifecycle state surfaced in the UI.</summary>
    public enum ServerState
    {
        /// <summary>Not started (no binary yet, or stopped).</summary>
        Stopped,
        /// <summary>Launched; waiting for the port to respond.</summary>
        Starting,
        /// <summary>Listening and serving requests.</summary>
        Running,
        /// <summary>The process exited unexpectedly or failed to bind.</summary>
        Failed,
    }

    /// <summary>
    /// How (or whether) a server-listed model can be deleted. The router's
    /// <c>DELETE /models</c> removes only models whose reported
    /// <c>source</c> is the cache: the models-preset merge rewrites a cached
    /// model's source to <c>preset</c> (see
    /// <see cref="GetModelDeleteKind(ServerModel)"/>), and a preset reload
    /// alone never fixes the label — upstream re-derives <c>source</c> only
    /// for spawned entries and keeps the stale label on the rest. A
    /// preset-masked cache model is therefore deleted through the
    /// prune-and-restart flow (prune its preset sections, restart the
    /// app-managed server so its first load rebuilds the router's source map
    /// from the pruned INI, then <c>DELETE /models</c>) — or kept entirely.
    /// </summary>
    public enum ModelDeleteKind
    {
        /// <summary>Router-owned cache model — <c>DELETE /models</c> removes it.</summary>
        ServerCache,
        /// <summary>A cache model the preset merge relabeled <c>preset</c>:
        /// prune its preset sections and restart the app-managed server so the
        /// router's first load reclassifies it as plain cache — then
        /// <c>DELETE /models</c> removes it.</summary>
        CacheWithPreset,
        /// <summary>An app-managed import in <see cref="ManagedModelsDir"/>:
        /// delete the file directly.</summary>
        ManagedLocal,
        /// <summary>Not ours to delete (enrolled folder, user override
        /// section, or no file the app owns).</summary>
        NotDeletable,
    }

    /// <summary>
    /// Default port the local llama server listens on when the user hasn't
    /// configured one (mirrored by <c>Settings.ServerPort</c> in the app project).
    /// </summary>
    public const int DefaultServerPort = 9931;

    /// <summary>
    /// KV cache quantization types accepted as <c>--cache-type-k</c>/
    /// <c>--cache-type-v</c> values. Kept in one place so a hand-edited
    /// settings.json with an unrecognized value never reaches the server as an
    /// invalid flag.
    /// </summary>
    internal static readonly string[] SupportedKvCacheTypes =
    {
        "f32", "f16", "bf16", "q8_0", "q4_0", "q4_1", "iq4_nl", "q5_0", "q5_1",
    };

    /// <summary>
    /// Port the local llama server listens on (matches the flyout link). Set
    /// at construction via <see cref="Initialize"/> and re-applied by
    /// <see cref="ApplyLaunchSettings"/> when the setting changes — the
    /// supervisor loop, health probes, server launch arguments and every
    /// REST URL are built from it.
    /// </summary>
    public int ServerPort { get; private set; }

    /// <summary>
    /// IPv4 address the llama server binds to via <c>--host</c>: the loopback
    /// <c>127.0.0.1</c> (the default), <c>0.0.0.0</c> for every interface, or
    /// a specific interface's address. Set at construction via
    /// <see cref="Initialize"/>, like the port, and re-applied by
    /// <see cref="ApplyLaunchSettings"/> — the app's own REST client
    /// follows it (loopback when the server binds all interfaces, so the
    /// client and the bind address never disagree).
    /// </summary>
    public string ListenAddress { get; private set; }

    /// <summary>
    /// The address the app's own REST client and user-facing URLs connect to:
    /// the <see cref="ListenAddress"/> itself, except loopback when the
    /// server binds all interfaces (<c>0.0.0.0</c> is not a connectable
    /// destination). Kept separate from <see cref="ListenAddress"/> so the
    /// bind flag and the client never disagree.
    /// </summary>
    public string ConnectAddress { get; private set; }

    /// <summary>
    /// API key the app generated for a non-loopback bind, or null for the
    /// default loopback server (which needs none). Sent as a Bearer token on
    /// every REST request and handed to the server via the
    /// <c>LLAMA_API_KEY</c> environment variable (never an argv flag, which any
    /// local user could read via WMI, and never a file on disk), so a
    /// network-exposed server isn't an open control API.
    /// It must never appear in URLs (browser/WebView history, caches, server
    /// logs): the overlay injects it as a request header, the sample curl uses
    /// the Authorization header, and Settings shows it for copy if the
    /// server's WebUI ever asks for it.
    /// </summary>
    public string? ApiKey { get; private set; }

    /// <summary>
    /// The address the app's REST client connects to for a given bind address:
    /// loopback when the server binds all interfaces (<c>0.0.0.0</c> is not a
    /// connectable destination), the address itself otherwise. Pure so the
    /// mapping is unit-testable.
    /// </summary>
    internal static string ConnectAddressFor(string listenAddress)
        => listenAddress == Common.ListenAddresses.AllInterfaces
            ? Common.ListenAddresses.Localhost
            : listenAddress;

    /// <summary>
    /// Hugging Face cache directory passed to the server via
    /// <c>HF_HUB_CACHE</c> so it resolves downloaded models from the same
    /// location the app scans. Set by the caller (App.OnLaunched reads it from
    /// <c>Settings.Current.CacheDirectory</c>) — kept here rather than reading
    /// <c>Settings</c> directly to avoid a circular project dependency.
    /// </summary>
    public string? CacheDirectory { get; set; }

    /// <summary>
    /// Hugging Face access token passed to the server via <c>HF_TOKEN</c> so
    /// it can pull private/gated models on the user's behalf (llama.cpp reads
    /// the variable and sends it as a Bearer token on Hub requests). Set by
    /// the caller (App.OnLaunched reads it from
    /// <c>Settings.Current.HuggingFaceToken</c>) — kept here rather than
    /// reading <c>Settings</c> directly to avoid a circular project
    /// dependency. Only affects servers the app launches: an adopted
    /// already-running server keeps whatever environment it was started with.
    /// Never logged — presence only.
    /// </summary>
    public string? HuggingFaceToken { get; set; }

    /// <summary>
    /// Seconds of idleness after which the server unloads a model from memory,
    /// passed as <c>--sleep-idle-seconds</c> at launch; 300 (the default)
    /// frees an unused model after five minutes, and -1 disables it. An
    /// idled-out model reports <c>sleeping</c> — it stays the active model and
    /// wakes transparently on the next request. Set by the
    /// caller (App.OnLaunched reads it from
    /// <c>Settings.Current.IdleUnloadSeconds</c>) — kept here rather than
    /// reading <c>Settings</c> directly to avoid a circular project
    /// dependency. Only affects servers the app launches: an adopted
    /// already-running server keeps whatever arguments it was started with,
    /// and a changed value takes effect on the next server start.
    /// </summary>
    public int IdleUnloadSeconds { get; set; } = 300;

    /// <summary>
    /// Maximum number of models loaded in parallel in router mode, passed as
    /// <c>--models-max</c> at launch; 0 (the default) leaves the count
    /// unlimited — the router's own memory margin (see
    /// <see cref="ModelsMemoryMarginMb"/>) is the budget that decides when a
    /// load must wait. A positive value caps the number of simultaneously
    /// resident models; negative inputs clamp to 0. Set by
    /// the caller (App.OnLaunched reads it from
    /// <c>Settings.Current.MaxLoadedModels</c>) — kept here rather than reading
    /// <c>Settings</c> directly to avoid a circular project dependency. Only
    /// affects servers the app launches: an adopted already-running server
    /// keeps whatever arguments it was started with, and a changed value takes
    /// effect on the next server start.
    /// </summary>
    public int MaxLoadedModels { get; set; }

    /// <summary>
    /// Memory (MiB) the router reserves for the OS and decoder children before
    /// starting a model load, passed as <c>--models-memory-margin</c> at every
    /// launch. Fixed — not a user setting: the value is a safety margin, and a
    /// too-small one reproduces the memory-starvation launches this flag
    /// exists to prevent.
    /// </summary>
    internal const int ModelsMemoryMarginMb = 1024;

    /// <summary>
    /// KV cache quantization type for the key tensor, passed as
    /// <c>--cache-type-k</c> at launch; defaults to <c>f16</c>, llama.cpp's
    /// own default. Supported values are <c>f32</c>, <c>f16</c>, <c>bf16</c>,
    /// <c>q8_0</c>, <c>q4_0</c>, <c>q4_1</c>, <c>iq4_nl</c>, <c>q5_0</c>, and
    /// <c>q5_1</c>. Set by the caller (App.OnLaunched reads it from
    /// <c>Settings.Current.CacheTypeK</c>) — kept here rather than reading
    /// <c>Settings</c> directly to avoid a circular project dependency. Only
    /// affects servers the app launches: an adopted already-running server
    /// keeps whatever arguments it was started with, and a changed value takes
    /// effect on the next server start.
    /// </summary>
    public string CacheTypeK { get; set; } = "f16";

    /// <summary>
    /// KV cache quantization type for the value tensor, passed as
    /// <c>--cache-type-v</c> at launch. Same supported values and default as
    /// <see cref="CacheTypeK"/>; K and V may be quantized independently.
    /// </summary>
    public string CacheTypeV { get; set; } = "f16";

    /// <summary>
    /// Free-form extra <c>llama serve</c> arguments from the Settings page,
    /// tokenized at launch (<see cref="Common.ArgumentTokenizer.Tokenize"/>)
    /// and appended AFTER the built-in flags so they can override them.
    /// Set by the caller (App.OnLaunched reads it from
    /// <c>Settings.Current.CustomServeArguments</c>) — kept here rather than
    /// reading <c>Settings</c> directly to avoid a circular project dependency.
    /// Only affects servers the app launches: an adopted already-running
    /// server keeps whatever arguments it was started with, and a changed
    /// value takes effect on the next server start.
    /// </summary>
    public string? CustomServeArguments { get; set; }

    /// <summary>
    /// Whether the app launches the llama server with <c>--agent</c>,
    /// enabling llama.cpp's built-in agent tools and CORS proxy. Defaults to
    /// true. Set by the caller (App.OnLaunched reads it from
    /// <c>Settings.Current.AgentModeEnabled</c>) — kept here rather than
    /// reading <c>Settings</c> directly to avoid a circular project dependency.
    /// Only affects servers the app launches: an adopted already-running
    /// server keeps whatever arguments it was started with, and a changed
    /// value takes effect on the next server start.
    /// </summary>
    public bool AgentModeEnabled { get; set; } = true;

    /// <summary>
    /// Per-model context-length preferences (keyed by server model id,
    /// <c>repo:quant</c>), rendered into a llama.cpp <c>--models-preset</c> INI
    /// at server launch so the router spawns each child with its chosen
    /// <c>--ctx-size</c>. This INI is the only channel the router honors: its
    /// <c>/models/load</c> endpoint reads only the model name and silently
    /// ignores a ctx field in the request body (verified against the llama.cpp
    /// source and empirically). Set by the caller (App.OnLaunched shares
    /// <c>Settings.Current.ModelContextLengths</c> by reference, so later edits
    /// are visible here) — kept here rather than reading <c>Settings</c>
    /// directly to avoid a circular project dependency. Only affects servers
    /// the app launches; an adopted already-running server keeps whatever it
    /// was started with.
    /// </summary>
    public IReadOnlyDictionary<string, int>? ModelContextLengths { get; set; }

    /// <summary>
    /// Per-model speculative-decoding draft heads (keyed by server model id,
    /// <c>repo:quant</c>; the value is a llama.cpp <c>--spec-type</c> token
    /// like <c>draft-dflash</c>, or empty for "none shipped"), rendered into
    /// the same <c>--models-preset</c> INI as
    /// <see cref="ModelContextLengths"/>. With a spec type set, the server's
    /// child download plan for that model also fetches the matching draft
    /// sidecar (<c>mtp-/dflash-/dspark-….gguf</c>) from the repo and wires it
    /// in — speculative decoding, a free up-to-~2x generation speedup with
    /// identical output (issue #97). Set by the caller (App.OnLaunched shares
    /// <c>Settings.Current.ModelSpeculativeTypes</c> by reference, so later
    /// detections are visible here). Only affects servers the app launches.
    /// </summary>
    public IReadOnlyDictionary<string, string>? ModelSpeculativeTypes { get; set; }

    /// <summary>
    /// Folders enrolled for model discovery (Settings → General → Model
    /// folders), shared by reference from
    /// <c>Settings.Current.ModelFolders</c>: places the user already keeps
    /// GGUF models, scanned recursively (see <see cref="EnrolledFolderScanner"/>)
    /// and rendered as <c>model = path</c> sections in the <c>--models-preset</c>
    /// INI at every server start and preset reload — nothing is copied or
    /// moved. The HF cache (<see cref="CacheDirectory"/>) and the managed
    /// models dir are excluded from the scan: llama downloads to the cache,
    /// discovery is for what the user already has elsewhere.
    /// </summary>
    public IReadOnlyList<string>? ModelFolders { get; set; }

    private Process? _serverProcess;

    // The CURRENTLY running server's identity: its stderr tail (created with
    // the spawn, cleared when it is stopped or an external one is adopted —
    // always keyed to a real spawn, never stale across an adoption; the
    // preset-rejection latch is per-process — a "fresh tail per spawned
    // process" — so a restart's diagnostics can never be satisfied by the
    // previous attempt's output), the uses-presets flag (whether the server
    // was actually launched by this app WITH --models-preset — i.e. it reads
    // the generated model-context-presets.ini and can really apply the user's
    // models.user.ini overrides; false for an adopted server without the
    // preset-capability evidence), the managed PID that owns the identity
    // (the spawn's pid, or the pid adopted from the PID file — 0 when the
    // identity has no managed PID), and the identity REVISION (epoch). Guarded
    // by _tailGate; mutated ONLY through the identity transitions below (spawn
    // install, stop/teardown, adoption, confirmed process loss), which is what
    // keeps publication and invalidation mutually exclusive.
    private readonly object _tailGate = new();
    private ServerOutputTail? _serverTail;
    private bool _serverUsesModelPresets;
    private int _serverManagedPid;

    // The UserModelOverrides.Generation staged into the --models-preset file
    // by the last successful write — the exact override revision the server is
    // being asked to accept. Launch and reload recovery condition their
    // suspension on it (see UserModelOverrides.Suspend(string, long)): a
    // rejection about this revision may suspend it, but a user edit after the
    // rejection advances Generation and the corrected file must never be
    // suspended for a revision it no longer carries. Cross-thread: reads and
    // writes use Interlocked.Read/Interlocked.Exchange (a `volatile long` is
    // illegal in C# and plain access is not atomic on 32-bit).
    private long _writtenOverridesGeneration = -1;

    // The server-identity REVISION ("epoch"): advanced under _tailGate on
    // every TRUE identity change — a new spawn, a stop, an adoption — and
    // never on a transient connectivity failure. Every publication attempt
    // captures the revision together with the uses-presets flag BEFORE its
    // HTTP request and re-validates both atomically with the publish (see
    // PublishOverrides(long, long)): a response that comes back after the
    // server identity moved can only carry acceptance from a retired
    // configuration and must never republish its pins. Cross-thread: read and
    // written only under _tailGate, via the ServerIdentity transitions.
    private long _serverIdentityRevision;

    // Reloads retain their identity until rejection recovery has finished.
    // Supervisor loss is deferred for that epoch, never for its replacement.
    // Both fields are protected by _tailGate and reset on identity changes.
    private int _pendingPresetRecoveries;
    private long? _deferredRetirementRevision;
    private readonly UserModelOverrides _overrides;

    // Single-flight guard for EnsureLlamaOrDownloadAsync / StartServerAsync. Called
    // fire-and-forget from App.OnLaunched and re-entrant via StateChanged
    // handlers; without it, two concurrent callers can both pass the initial
    // "no server reachable" probe and both spawn a `llama serve --port 2276`,
    // leaking processes (one fails to bind and may linger; the second binds and eats
    // RAM). The gate serializes launches within one process; cross-instance
    // races are handled by the retrying adoption probe (see WaitForReachableAsync).
    private readonly SemaphoreSlim _ensureGate = new(1, 1);

    // Single-flight guard for the install script itself (InstallWithResultAsync,
    // including the attempts EnsureLlamaOrDownloadAsync runs from inside the
    // lifecycle above): two concurrent install.ps1 runs race over the same
    // install dir and scratch dir. Deliberately a SECOND gate — the ensure
    // lifecycle calls the installer while holding _ensureGate, so sharing it
    // would self-deadlock, while this one serializes every install attempt
    // whoever starts it.
    private readonly SemaphoreSlim _installGate = new(1, 1);

    // Single-flight guard for WriteContextPresetsIniAsync: a server start and
    // a concurrent reload (settings change racing a launch) both write the
    // shared --models-preset file, and the loser of File.WriteAllText's
    // truncate race used to fail the write and return null — the server then
    // launched WITHOUT --models-preset. Serializing the writes keeps every
    // call returning the path.
    private readonly System.Threading.SemaphoreSlim _presetWriteGate = new(1, 1);

    /// <summary>
    /// The single <see cref="HttpClient"/> for every llama-server REST call.
    /// <see cref="HttpClient.BaseAddress"/> carries the configured port and
    /// the selected listen address — loopback (<c>127.0.0.1</c>) whenever the
    /// server binds all interfaces, so the client always has an address that
    /// can actually be connected to. The handler bypasses the system proxy: a
    /// configured proxy/VPN must never intercept local traffic (the classic
    /// cause of "browser gets 200 OK, HttpClient fails"). The client-level
    /// timeout is infinite; each call bounds itself with a linked token
    /// (<see cref="WithTimeout"/>) so SSE streams can run unbounded while
    /// probes stay snappy. Not readonly: <see cref="ApplyLaunchSettings"/>
    /// swaps the client atomically when the endpoint changes — a
    /// <c>BaseAddress</c> can't be modified once requests have started, so a
    /// fresh client is the only way to rebind. Reads are bare field reads
    /// (reference reads are atomic); the replaced client is disposed, which
    /// faults any in-flight request exactly like the server restart that
    /// accompanies the swap.
    /// </summary>
    private HttpClient _http;

    /// <summary>Current installation state.</summary>
    public InstallState State
    {
        get;
        private set
        {
            if (field == value) return;
            field = value;
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
    } = InstallState.Idle;

    /// <summary>User-facing reason for the <see cref="ServerState.Failed"/> state, if any.</summary>
    public string? FailureMessage
    {
        get;
        private set
        {
            field = value;
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>
    /// Projection of <see cref="UserModelOverrides.SuspendedOption"/> for
    /// status/footer rendering: the preset option the server refused while the
    /// user's <c>models.user.ini</c> overrides are suspended, or
    /// <see langword="null"/> when overrides are live (or none are configured).
    /// The warning PERSISTS while suspended even though the overrides
    /// themselves are omitted from the generated preset file. Changes flow
    /// through <see cref="StateChanged"/>: a suspension is announced by the
    /// recovery, and a successful startup / accepted reload publishes the
    /// override state (see <see cref="PublishOverrides"/>), forwarding the
    /// unsuspend that a user edit of the file triggers.
    /// </summary>
    public string? UserOverridesWarning => _overrides.SuspendedOption;

    /// <summary>
    /// Whether the currently running server was actually launched by this app
    /// with <c>--models-preset</c> — so it reads the generated
    /// <c>model-context-presets.ini</c> and its <c>models.user.ini</c>
    /// overrides genuinely apply. False for an adopted external server (a
    /// manual launch never receives the app's preset file), where a reload is
    /// a plain rescan: the UI must not claim an override application, and the
    /// server is never restarted over its preset file.
    /// </summary>
    public bool ServerUsesModelPresets
    {
        get { lock (_tailGate) return _serverUsesModelPresets; }
    }

    /// <summary>
    /// Publishes the staged user-override state to the UI after the server has
    /// actually accepted it — an app-managed startup that reached Running with
    /// <c>--models-preset</c>, or an accepted (re)load on such a server.
    /// Publish is what makes <see cref="UserModelOverrides.OverriddenCtxSize"/>
    /// answer from the ACCEPTED configuration (see
    /// <see cref="UserModelOverrides.PublishOverrides(long)"/>); an adopted
    /// external server never publishes, because its reload applies none of the
    /// overrides. <paramref name="acceptedGeneration"/> is
    /// the generation the accepting transaction wrote (see
    /// <see cref="WriteContextPresetsIniCoreAsync"/>): the guarded publish
    /// refuses any other revision, so content a later write staged can never
    /// be claimed as accepted. <paramref name="identityRevision"/> is the
    /// server-identity revision captured together with the current
    /// preset-capability BEFORE the accepting request went out: the publish
    /// re-validates both atomically under <see cref="_tailGate"/> with the
    /// publication itself, so a response that straddles a stop/adoption or
    /// any other true identity change can never republish pins a retired
    /// server accepted (publication and invalidation are mutually
    /// exclusive). Raises <see cref="StateChanged"/> so open UI refreshes the
    /// override presentation; handler exceptions are swallowed
    /// (see <see cref="RaiseOverridesStateChanged"/>) and must not be mistaken
    /// for a failed startup/reload.
    /// </summary>
    internal void PublishOverrides(long acceptedGeneration, long identityRevision)
    {
        lock (_tailGate)
        {
            // Still the same server identity AND still the same
            // preset-capable configuration the acceptance was captured for —
            // otherwise the acceptance belongs to a retired server and the
            // invalidation that retired it already settled the pins.
            if (!PublicationAllowed(
                    identityRevision, _serverIdentityRevision, _serverUsesModelPresets))
                return;
            _overrides.PublishOverrides(acceptedGeneration);
        }
        RaiseOverridesStateChanged();
    }

    /// <summary>
    /// The identity validation of the guarded publish: an acceptance may only
    /// be claimed while the server identity its publication attempt captured
    /// (see <see cref="PublishOverrides(long, long)"/>) is still the current
    /// one AND that identity still consumes the app's preset file. Any true
    /// identity change — a spawn install, a stop, an adoption, a confirmed
    /// process loss — advances the revision, so a response that comes back
    /// after the identity moved can only carry acceptance from a retired
    /// server and must never republish its pins. Pure so the stale-publication
    /// rule is testable without a server.
    /// </summary>
    internal static bool PublicationAllowed(
        long capturedRevision, long currentRevision, bool serverUsesModelPresets)
        => capturedRevision == currentRevision && serverUsesModelPresets;

    /// <summary>
    /// Raises <see cref="StateChanged"/> for an override-state change. A
    /// throwing handler must not be mistaken for a failed startup/reload (or
    /// take down the supervisor), so handler exceptions are logged and
    /// swallowed — same rule as <see cref="ModelsChanged"/>.
    /// </summary>
    private void RaiseOverridesStateChanged()
    {
        try { StateChanged?.Invoke(this, EventArgs.Empty); }
        catch (Exception ex) { Log.Warn(ex, "StateChanged handler threw"); }
    }

    /// <summary>Path to the resolved <c>llama.exe</c>, or <c>null</c> if none.</summary>
    public string? BinaryPath
    {
        get;
        private set
        {
            field = value;
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>Version string reported by the resolved binary, or <c>null</c>.</summary>
    public string? Version
    {
        get;
        private set
        {
            field = value;
            // Keep LlamaRunner.Version in sync so the footer reads live.
            LlamaRunner.VersionCache = value;
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>Where the resolved binary comes from.</summary>
    public Origin CurrentOrigin
    {
        get;
        private set
        {
            field = value;
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
    } = Origin.Unknown;

    /// <summary>
    /// Current server state — derived from HTTP API polls by the always-on
    /// supervisor (see <see cref="DeriveServerStatus"/>), never from process
    /// handles: a spawned server's crash and an adopted server's crash look
    /// identical to the poll, and a server that appears is adopted the same
    /// way no matter who started it.
    /// </summary>
    public ServerState ServerStatus
    {
        get;
        private set
        {
            if (field == value) return;
            field = value;
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
    } = ServerState.Stopped;

    /// <summary>Raised whenever any observable property changes.</summary>
    public event EventHandler? StateChanged;

    /// <summary>
    /// Raised by <see cref="ApplyLaunchSettings"/> whenever the live launch
    /// settings change — the endpoint (port, listen address, API key) and/or
    /// the launch flags and launch environment. Subscribers that cache values
    /// derived from them (the chat overlay's WebView2 authorization filter)
    /// re-read the new snapshot on it. Handler throws are logged and swallowed
    /// (same rule as <see cref="ModelsChanged"/>): the apply must complete
    /// regardless.
    /// </summary>
    public event EventHandler? LaunchSettingsChanged;

    /// <summary>
    /// Raised by the supervisor loop (see <see cref="SupervisorLoopAsync"/>) on a
    /// background thread with a fresh <c>GET /models</c> snapshot while the server
    /// is <see cref="ServerState.Running"/>. Publishing is change-gated: the event
    /// fires when the observable snapshot (ids, load states, paths, …) actually
    /// changed, once on entering <see cref="ServerState.Running"/> even if the
    /// snapshot is unchanged, and as a slow heartbeat (see
    /// <see cref="PublishHeartbeat"/>) so subscribers with their own
    /// retry/backoff timers still wake up while nothing changes. Steady-state
    /// ticks do not fire — handlers are expected to be idempotent reconciles.
    /// Handlers should marshal to the UI thread before touching view models.
    /// </summary>
    public event EventHandler<IReadOnlyList<ServerModel>>? ModelsChanged;

    private LlamaManager(int serverPort, string listenAddress, string? apiKey)
        : this(serverPort, listenAddress, apiKey, UserModelOverrides.Shared, AppData.Root, startSupervisor: true)
    {
    }

    // Instance-scoped persistence and an optional supervisor let lifecycle
    // tests exercise the real transitions without processes or HTTP traffic.
    internal LlamaManager(
        int serverPort, string listenAddress, string? apiKey,
        UserModelOverrides overrides, string identityDirectory, bool startSupervisor)
    {
        _overrides = overrides;
        PidFilePath = Path.Combine(identityDirectory, ".llama.pid");
        PresetCapabilityPath = Path.Combine(identityDirectory, ".llama.presets");
        ServerPort = serverPort;
        ListenAddress = listenAddress;
        // The app's REST client follows the bind address, except that
        // 0.0.0.0 means "the server listens on every interface" — for the
        // client, pick loopback, the one address that is always among them.
        var connectAddress = ConnectAddressFor(listenAddress);
        ConnectAddress = connectAddress;
        ApiKey = string.IsNullOrWhiteSpace(apiKey) ? null : apiKey.Trim();
        _http = CreateServerClient(connectAddress, serverPort, ApiKey);

        // The supervisor is the ONLY source of truth for server status: it
        // polls the HTTP API for the app's whole lifetime and derives
        // ServerStatus from the answers — no process-handle assumptions.
        // Fire-and-forget: the loop is inert while Stopped and every tick is
        // guarded, so it can't fault the process.
        if (startSupervisor) _ = Task.Run(SupervisorLoopAsync);
    }

    /// <summary>
    /// Builds the REST client for a server endpoint: no system proxy (a
    /// proxy/VPN must never intercept local traffic), no client-level
    /// timeout (each call bounds itself, SSE streams run unbounded), and the
    /// API key as a Bearer header when a non-loopback bind requires one, so
    /// every probe, poll, SSE stream and chat request carries it.
    /// </summary>
    private static HttpClient CreateServerClient(string connectAddress, int serverPort, string? apiKey)
    {
        var http = new HttpClient(new SocketsHttpHandler { UseProxy = false })
        {
            BaseAddress = new Uri($"http://{connectAddress}:{serverPort}"),
            Timeout = Timeout.InfiniteTimeSpan,
        };
        // Same User-Agent as the internet-facing clients — the loopback
        // server logs then identify the caller consistently.
        http.DefaultRequestHeaders.UserAgent.ParseAdd(HttpUserAgent.Value);
        if (apiKey is not null)
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        return http;
    }

    /// <summary>
    /// Snapshot of the settings that shape the server process at launch: the
    /// endpoint (<see cref="ServerPort"/>, <see cref="ListenAddress"/>,
    /// <see cref="ApiKey"/>), the launch flags (idle unload, models-max, KV
    /// cache types, custom arguments, agent mode) and the launch environment (HF cache
    /// directory, HF token). <see cref="ApplyLaunchSettings"/> diffs a fresh
    /// snapshot against the live one. Not the preset-INI channel (context
    /// lengths, spec types, enrolled folders) — those reach a running server
    /// via <see cref="ReloadModelPresetsAsync"/> without a restart.
    /// </summary>
    public sealed record LaunchSettings(
        int ServerPort,
        string ListenAddress,
        string? ApiKey,
        string? CacheDirectory,
        string? HuggingFaceToken,
        int IdleUnloadSeconds,
        int MaxLoadedModels,
        string CacheTypeK,
        string CacheTypeV,
        string? CustomServeArguments,
        bool AgentModeEnabled);

    /// <summary>
    /// The endpoint part of a snapshot: a change here means the REST client
    /// must be rebuilt, not just the server relaunched.
    /// </summary>
    internal static bool EndpointDiffers(LaunchSettings a, LaunchSettings b)
        => a.ServerPort != b.ServerPort
           || a.ListenAddress != b.ListenAddress
           || a.ApiKey != b.ApiKey;

    /// <summary>
    /// True when any launch-affecting value differs between two snapshots —
    /// the server needs a relaunch to pick the change up.
    /// </summary>
    internal static bool LaunchDiffers(LaunchSettings a, LaunchSettings b)
        => EndpointDiffers(a, b)
           || a.CacheDirectory != b.CacheDirectory
           || a.HuggingFaceToken != b.HuggingFaceToken
           || a.IdleUnloadSeconds != b.IdleUnloadSeconds
           || a.MaxLoadedModels != b.MaxLoadedModels
           || a.CacheTypeK != b.CacheTypeK
           || a.CacheTypeV != b.CacheTypeV
           || a.CustomServeArguments != b.CustomServeArguments
           || a.AgentModeEnabled != b.AgentModeEnabled;

    /// <summary>The live values as a <see cref="LaunchSettings"/> snapshot.</summary>
    internal LaunchSettings CurrentLaunchSettings => new(
        ServerPort, ListenAddress, ApiKey, CacheDirectory, HuggingFaceToken,
        IdleUnloadSeconds, MaxLoadedModels, CacheTypeK, CacheTypeV, CustomServeArguments,
        AgentModeEnabled);

    /// <summary>
    /// Applies a fresh settings snapshot (the user saved Settings while the
    /// app is running). Launch-flag and environment values simply replace
    /// the live ones — the next <see cref="StartServerAsync"/> reads them.
    /// An endpoint change (port, listen address, API key) additionally
    /// rebuilds the REST client so probes, polls and model URLs follow the
    /// new bind. Returns true when anything launch-affecting changed — the
    /// caller typically follows up with <see cref="RestartServerAsync"/>;
    /// this method never restarts by itself, so a stopped server just picks
    /// the values up on its next start.
    /// </summary>
    public bool ApplyLaunchSettings(LaunchSettings next)
    {
        // Same defensive normalization as Initialize: a hand-edited
        // settings.json must not push the client to a foreign endpoint. An
        // out-of-range port keeps the current one (App range-checks too —
        // this is the backstop), a bad or IPv6 address falls back to
        // loopback, a blank API key reads as none.
        next = next with
        {
            ServerPort = next.ServerPort is < 1 or > 65535 ? ServerPort : next.ServerPort,
            ListenAddress =
                System.Net.IPAddress.TryParse(next.ListenAddress, out var parsed) &&
                parsed.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
                    ? next.ListenAddress
                    : Common.ListenAddresses.Localhost,
            ApiKey = string.IsNullOrWhiteSpace(next.ApiKey) ? null : next.ApiKey.Trim(),
        };

        var current = CurrentLaunchSettings;
        if (!LaunchDiffers(current, next)) return false;

        if (EndpointDiffers(current, next))
        {
            Log.Info($"server endpoint changing: {ConnectAddress}:{ServerPort} → " +
                     $"{ConnectAddressFor(next.ListenAddress)}:{next.ServerPort}" +
                     (next.ApiKey is null ? "" : " (API key required)"));
            ServerPort = next.ServerPort;
            ListenAddress = next.ListenAddress;
            ConnectAddress = ConnectAddressFor(next.ListenAddress);
            ApiKey = next.ApiKey;
            Interlocked.Exchange(ref _http, CreateServerClient(ConnectAddress, ServerPort, ApiKey)).Dispose();
        }

        CacheDirectory = next.CacheDirectory;
        HuggingFaceToken = next.HuggingFaceToken;
        IdleUnloadSeconds = next.IdleUnloadSeconds;
        MaxLoadedModels = next.MaxLoadedModels;
        CacheTypeK = next.CacheTypeK;
        CacheTypeV = next.CacheTypeV;
        CustomServeArguments = next.CustomServeArguments;
        AgentModeEnabled = next.AgentModeEnabled;
        try { LaunchSettingsChanged?.Invoke(this, EventArgs.Empty); }
        catch (Exception ex) { Log.Warn(ex, "LaunchSettingsChanged handler threw"); }
        return true;
    }

    /// <summary>
    /// Restarts the app-managed server so changed launch settings take
    /// effect: a deliberate <see cref="StopServer"/> (the supervisor treats
    /// it as intentional and stays out of the way) followed by a normal
    /// <see cref="StartServerAsync"/>. Only a server the app owns — this
    /// session's process handle, or the PID file of a crashed instance's
    /// server — is touched; an external server is left alone (its launch
    /// flags are the user's own). No-op when the server isn't running: a
    /// stopped or failed server picks the values up on its next start, and
    /// a mid-start server (<see cref="ServerState.Starting"/>) is left to
    /// finish — interrupting it could race the in-flight launch, so the
    /// change applies on the start after. Serialized through
    /// <see cref="_ensureGate"/> like every other launch path, so a
    /// concurrent <see cref="EnsureLlamaOrDownloadAsync"/> or a second
    /// restart queues instead of racing a duplicate spawn.
    /// </summary>
    public async Task<bool> RestartServerAsync(CancellationToken cancel = default)
    {
        if (ServerStatus is not ServerState.Running)
        {
            Log.Debug("server restart skipped: not running — settings apply on the next start");
            return false;
        }

        await _ensureGate.WaitAsync(cancel);
        try
        {
            // Re-check inside the gate: a concurrent ensure or restart may
            // have changed the picture while waiting.
            if (ServerStatus is not ServerState.Running)
            {
                Log.Debug("server restart skipped: no longer running (gate re-check)");
                return false;
            }
            if (_serverProcess is null && ReadLiveManagedPid(PidFilePath) is null)
            {
                Log.Info("server restart skipped: the running server was not launched by the app — settings apply when it is restarted");
                return false;
            }

            Log.Info("restarting the llama server to apply changed settings");
            StopServer();
            return await StartServerCoreAsync(allowPresetRecovery: true, ownsEnsureGate: true, cancel);
        }
        finally { _ensureGate.Release(); }
    }

    /// <summary>
    /// Ensures a llama server is reachable at
    /// <c><see cref="ConnectAddress"/>:<see cref="ServerPort"/></c> — the app's
    /// single point of contact for the model REST API. Resolution order:
    /// <list type="number">
    /// <item><b>Probe</b> <c>GET /health</c>. If a server is already running (a
    /// previous app instance, another tool, or a manual launch), adopt it as the
    /// client — no binary needed, no process launched.</item>
    /// <item>Otherwise <b>resolve</b> the <c>llama</c> binary (app-managed or on
    /// PATH) and <see cref="StartServerAsync">launch it</see>.</item>
    /// <item>If no binary is found, <b>download</b> it via the official
    /// <c>install.ps1</c> (see <see cref="InstallAsync"/>), then launch the server.</item>
    /// </list>
    /// Returns <c>true</c> once the server is reachable. The Available models list
    /// is then fetched via <see cref="GetModelsAsync"/>. Safe to await from the UI
    /// thread; installs run on a background process.
    /// </summary>
    public async Task<bool> EnsureLlamaOrDownloadAsync(CancellationToken cancel = default)
    {
        // Single-flight: a prior or concurrent caller may already be bringing
        // the server up (or about to). Waiting here means the second caller
        // finds Running after the first releases the gate — no duplicate spawn.
        await _ensureGate.WaitAsync(cancel);
        try
        {
            // Re-check after acquiring: a prior caller just brought the server up.
            if (ServerStatus == ServerState.Running)
            {
                Log.Info("llama server already running (gate re-check)");
                return true;
            }

            // 1. Adopt an already-running server (no binary/process needed).
            // Probe briefly (a few attempts over ~3s) rather than once: a sibling
            // app instance / a manual launch / a server that's just binding won't
            // answer the very first probe, and a single has misused to spawn a
            // SECOND `llama serve` on the same port here — leaving two processes eating
            // RAM (the loser fails to bind, but the app would also abandon timed-
            // out launches alive — see StartServerAsync). A short adoption window
            // catches the in-flight server and adopts it instead.
            if (await WaitForReachableAsync(TimeSpan.FromSeconds(3), cancel))
            {
                Log.Info("adopted an already-running llama server");
                ServerStatus = ServerState.Running;
                // Adopted — no spawn of ours owns a tail. The preset
                // capability is carried in only with positive evidence: live
                // managed PID ownership PLUS the sidecar written when a launch
                // actually received --models-preset (a managed PID alone is
                // unknown legacy capability — conservative). Without it the
                // tail AND the published pins are dropped.
                AdoptRunningServerFromEvidence();
                // Best-effort: resolve the binary so Version is populated for display,
                // but don't block the client on it.
                _ = ResolveAndReadVersionAsync(cancel);
                return true;
            }

            // 2/3. Resolve the binary; install if missing; then launch the server.
            var resolved = await ResolveAsync(cancel);
            Log.Info($"resolved llama binary: kind={resolved.Kind} path={resolved.Path ?? "<none>"}");
            switch (resolved.Kind)
            {
                case ResolutionKind.Managed:
                case ResolutionKind.External:
                    BinaryPath = resolved.Path;
                    CurrentOrigin = resolved.Kind == ResolutionKind.Managed ? Origin.Managed : Origin.External;
                    Version = resolved.Version;
                    // The pinned runtime floor is enforced on every
                    // binary the app launches, managed or not: below the pin —
                    // or with an unrecognizable version — the server would die
                    // on the app's launch flags (and leave no diagnosable
                    // failure behind), so repair through the installer first.
                    // ResolveAsync already fell back to a supported candidate
                    // where one existed, so this is the nothing-supported case.
                    // The pin is a floor, not a match: a binary newer than the
                    // pin launches as-is and is never downgraded.
                    if (!LlamaVersion.IsPinnedOrNewer(Version))
                    {
                        Log.Warn($"{(resolved.Kind == ResolutionKind.Managed ? "managed" : "external")} llama binary " +
                                 $"at '{resolved.Path}' is below the pinned runtime {LlamaVersion.LLAMA_VERSION} " +
                                 $"(version '{Version ?? "<unreadable>"}'); installing the pinned build instead");
                        if (await InstallAsync(cancel))
                            return await StartServerCoreAsync(allowPresetRecovery: true, ownsEnsureGate: true, cancel);
                        return false;
                    }
                    State = InstallState.Idle;
                    return await StartServerCoreAsync(allowPresetRecovery: true, ownsEnsureGate: true, cancel);

                default: // Missing — download then launch.
                    if (await InstallAsync(cancel))
                        return await StartServerCoreAsync(allowPresetRecovery: true, ownsEnsureGate: true, cancel);
                    return false;
            }
        }
        finally { _ensureGate.Release(); }
    }

    /// <summary>
    /// Probes <c>GET /health</c> on the server port once. Any HTTP response
    /// means a server is already listening (connection-refused means not). The
    /// atomic unit used by the retrying <see cref="WaitForReachableAsync"/> and
    /// by the last-chance re-probe in <see cref="StartServerAsync"/>.
    /// </summary>
    /// <summary>
    /// A linked token that cancels after <paramref name="timeout"/> — the
    /// per-call time budget replacing <see cref="HttpClient.Timeout"/> (the
    /// shared <see cref="_http"/> runs with an infinite timeout so SSE streams
    /// aren't cut).
    /// </summary>
    private static CancellationTokenSource WithTimeout(TimeSpan timeout, CancellationToken cancel)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        cts.CancelAfter(timeout);
        return cts;
    }

    private async Task<bool> ProbeHealthAsync(CancellationToken cancel)
    {
        try
        {
            // 5s per-call budget: a refused connection (no server) fails
            // instantly regardless — the budget only bounds a server that is
            // listening but slow to answer (busy loading a model). The old
            // per-call client with a 1s timeout and system-proxy defaults is
            // what made this return false while a browser got 200 OK.
            using var budget = WithTimeout(TimeSpan.FromSeconds(5), cancel);
            using var resp = await _http.GetAsync("/health", budget.Token);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Repeatedly probes <c>/health</c> for up to <paramref name="timeout"/>,
    /// returning <c>true</c> as soon as a server responds. Used to ADOPT an
    /// already-running server (a sibling app instance, a manual launch, or one
    /// that's mid-bind) rather than spawning a duplicate on the same port — the
    /// fix for several <c>llama serve</c> processes piling up and eating RAM. The window is short, so a genuinely absent server doesn't
    /// delay startup by much (each refusal is near-instant; the 250ms cadence
    /// is what bounds the worst case).
    /// </summary>
    private async Task<bool> WaitForReachableAsync(TimeSpan timeout, CancellationToken cancel)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            cancel.ThrowIfCancellationRequested();
            if (await ProbeHealthAsync(cancel)) return true;
            
            await Task.Delay(100, cancel);
        }
        return false;
    }

    /// <summary>
    /// Best-effort binary resolution and version read — populates
    /// <see cref="BinaryPath"/>, <see cref="CurrentOrigin"/> and
    /// <see cref="Version"/> without launching the server. Used for an
    /// adopted (external) server's display fields. Never throws.
    /// </summary>
    public async Task ResolveAndReadVersionAsync(CancellationToken cancel = default)
    {
        try
        {
            var resolved = await ResolveAsync(cancel);
            if (resolved.Path is { } p && File.Exists(p))
            {
                BinaryPath = p;
                CurrentOrigin = resolved.Kind == ResolutionKind.Managed ? Origin.Managed : Origin.External;
                Version = resolved.Version;
            }
        }
        catch (Exception ex) { Log.Warn(ex, "best-effort version resolve failed"); }
    }

    /// <summary>
    /// (Re)installs the app-managed binary by downloading and executing
    /// <see cref="InstallScriptUrl"/>. Also, the retry entry point.
    /// Cancellation abandons the attempt as if it never ran: the pre-install
    /// <see cref="State"/> is restored — leaving <see cref="InstallState.Installing"/>
    /// behind would strand the UI's update indicator — and the
    /// <see cref="OperationCanceledException"/> still reaches the caller. An
    /// install budget expiring (the script download's timeout) is NOT the
    /// caller's cancellation: it is a failed attempt and simply returns
    /// <see langword="false"/> (see <see cref="InstallWithResultAsync"/>).
    /// This is the behavior-compatible wrapper over
    /// <see cref="InstallWithResultAsync"/> for the app's normal (non-onboarding)
    /// flow: a plain attempt without <c>REQUIRE_RUNTIME</c>, success as a bool.
    /// </summary>
    public async Task<bool> InstallAsync(CancellationToken cancel = default)
        => (await InstallWithResultAsync(new InstallAttemptOptions(), progress: null, cancel)).Success;

    /// <summary>
    /// One installer attempt with full outcome reporting — the onboarding
    /// entry point: the first attempt passes
    /// <see cref="InstallAttemptOptions.RequireRuntime"/> (the install
    /// script's child environment then carries <c>REQUIRE_RUNTIME=1</c> and
    /// the script requires the GPU runtime), the retry omits it (the variable
    /// is removed from the child environment so the script's own fallback
    /// applies). Nothing is passed to the script beyond that environment, and
    /// no GPU is ever probed by the app.
    ///
    /// <para>The PowerShell child's stdout and stderr are streamed live as
    /// <see cref="InstallOutput"/> lines through <paramref name="progress"/>
    /// and retained in the returned <see cref="InstallRunResult"/> with the
    /// real exit code — CLIXML blocks are filtered out of both views (the raw
    /// streams stay in the debug log) and a nonzero code is never discarded
    /// (<see cref="InstallRunResult.ExitCode"/> is <c>-1</c> only when
    /// PowerShell never ran: download, integrity, or start failures).
    /// Success additionally requires the post-install binary/version proof
    /// below: exit code 0 alone is not an installation.</para>
    ///
    /// <para>Cancellation mirrors <see cref="InstallAsync"/>: the pre-install
    /// <see cref="State"/> is restored and the
    /// <see cref="OperationCanceledException"/> still reaches the caller (no
    /// result is fabricated). Only the caller's own token does this — a budget
    /// expiring (the script download's timeout) is a failed attempt, reported
    /// as a result with <see cref="InstallRunResult.ExitCode"/> <c>-1</c> and a
    /// <see cref="InstallRunResult.FailureMessage"/>, never a cancellation.
    /// Attempts are serialized with the rest of the install lifecycle so two
    /// direct calls can never run the script at once — and the serialization is
    /// acquired before any state is touched, so a queued (or cancelled while
    /// queued) attempt can never capture — and later "restore" — the
    /// <see cref="InstallState.Installing"/> of the attempt ahead of it.</para>
    /// </summary>
    public async Task<InstallRunResult> InstallWithResultAsync(
        InstallAttemptOptions options, IProgress<InstallOutput>? progress = null, CancellationToken cancel = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        return await RunInstallAttemptAsync(options, DownloadAndRunInstallerAsync, progress, cancel);
    }

    /// <summary>
    /// The install-attempt lifecycle behind <see cref="InstallWithResultAsync"/>
    /// with the process runner injected (<paramref name="runInstaller"/> is
    /// <c>DownloadAndRunInstallerAsync</c> in production), so the gate/state
    /// contract below is testable without downloading or spawning anything.
    /// </summary>
    internal async Task<InstallRunResult> RunInstallAttemptAsync(
        InstallAttemptOptions options,
        Func<InstallAttemptOptions, IProgress<InstallOutput>?, CancellationToken, Task<InstallerProcessRun>> runInstaller,
        IProgress<InstallOutput>? progress,
        CancellationToken cancel)
    {
        // Serialize with every install attempt — including the ones
        // EnsureLlamaOrDownloadAsync runs while holding its own lifecycle
        // gate: two install.ps1 runs at once race over the same install
        // and scratch dirs and double-report state. The gate is acquired
        // BEFORE any state is touched: a queued (or cancelled-while-queued)
        // attempt must never capture — and later "restore" — the Installing
        // state of the attempt ahead of it, and a cancelled wait leaves the
        // state machine completely untouched.
        await _installGate.WaitAsync(cancel);
        try
        {
            var priorState = State;
            State = InstallState.Installing;
            var exitCode = -1;
            var stdout = string.Empty;
            var stderr = string.Empty;
            try
            {
                var run = await runInstaller(options, progress, cancel);
                exitCode = run.ExitCode;
                stdout = run.Stdout;
                stderr = run.Stderr;
                if (run.ExitCode != 0)
                    throw new IOException($"install.ps1 exited with code {run.ExitCode}.\n{run.Stderr}");
                // Exit code 0 = success: the pinned build should now be installed. Pick the
                // active binary through the same rule as a normal resolve
                // (PreferManagedBinary): a supported external PATH hit still wins
                // — the install must not displace the user's own engine — while an
                // older or unreadable external hit earlier on PATH is never
                // reselected over the build that was just installed (that shadow
                // is exactly the fallback this rule exists for). FindOnPath reads
                // the registry user/machine PATH, which is what sees a PATH entry
                // the installer just added (a child process can't update our own
                // environment block).
                if (await SelectBinaryAsync(FindOnPath("llama.exe"), ExistingManagedBinary(), cancel) is not { } chosen)
                    throw new IOException("Install script succeeded but 'llama' was not found on PATH.");
                // Success is only reportable when the binary the app would launch
                // satisfies the pinned runtime: a script that silently delivered an
                // older build — or a result whose version cannot be read — must not
                // be counted as installed (the next ensure would immediately
                // reinstall). A newer external engine remains valid: the pin is a
                // floor, not a match.
                if (!LlamaVersion.IsPinnedOrNewer(chosen.Version))
                    throw new IOException(
                        $"Install script succeeded but the resolved 'llama' at '{chosen.Path}' is not " +
                        $"{LlamaVersion.LLAMA_VERSION} or newer (version '{chosen.Version ?? "<unreadable>"}').");
                BinaryPath = chosen.Path;
                CurrentOrigin = IsManagedPath(BinaryPath) ? Origin.Managed : Origin.External;
                Version = chosen.Version;

                State = InstallState.Idle;
                return new InstallRunResult(true, exitCode, stdout, stderr, options.RequireRuntime, null);
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested)
            {
                // A cancelled attempt never happened: restore exactly the state it
                // interrupted (a cancelled retry keeps its earlier Failed record)
                // — the setter raises StateChanged for the transition out of
                // Installing. A throwing handler must not replace the cancellation
                // the caller is owed (same rule as RaiseOverridesStateChanged).
                try { State = priorState; }
                catch (Exception ex) { Log.Warn(ex, "StateChanged handler threw"); }
                throw;
            }
            catch (OperationCanceledException ex)
            {
                // NOT the caller's token: a budget expiring (the script
                // download's timeout) is a failed attempt, never a cancellation
                // the caller is owed — it gets a result like any other failure.
                Log.Error(ex, "llama binary install aborted by its time budget");
                FailureMessage = ex.Message;
                State = InstallState.Failed;
                return new InstallRunResult(false, exitCode, stdout, stderr, options.RequireRuntime, ex.Message);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "llama binary install failed");
                FailureMessage = ex.Message;
                State = InstallState.Failed;
                return new InstallRunResult(false, exitCode, stdout, stderr, options.RequireRuntime, ex.Message);
            }
        }
        finally { _installGate.Release(); }
    }

    // ---- Server ----

    /// <summary>
    /// Builds the argv for a server the app launches. Kept as a pure function
    /// so the launch flag matrix (which flags are always passed, which are
    /// conditional on their value, and in what order) is unit-testable without
    /// spawning a process. The fixed prefix is <c>serve --host &lt;addr&gt;
    /// <c>--port &lt;port&gt; --jinja</c>; <c>--models-max</c> is always
    /// emitted with <paramref name="maxLoadedModels"/> clamped to a
    /// non-negative value (<c>0</c> = unlimited count) followed by the fixed
    /// <c>--models-memory-margin</c> budget; supported non-empty
    /// <paramref name="cacheTypeK"/>/<paramref name="cacheTypeV"/> values add
    /// <c>--cache-type-k</c>/<c>--cache-type-v</c>; a non-null
    /// <paramref name="contextPresetPath"/> adds <c>--models-preset</c>; a
    /// non-empty <paramref name="modelsDir"/> adds
    /// <c>--models-dir</c> (local models the "Open With" flow imports —
    /// see <see cref="ManagedModelsDir"/> and <see cref="LocalModelImport"/>);
    /// <paramref name="agentModeEnabled"/> adds <c>--agent</c> (llama.cpp's
    /// built-in agent tools and CORS proxy, enabled by default);
    /// <paramref name="customArguments"/> tokens are
    /// appended LAST so they can override the built-in flags (llama.cpp honors
    /// the last occurrence) — except the reserved bind/auth flags, which
    /// <see cref="ServeArgumentPolicy"/> refuses before this is reached.
    /// </summary>
    internal static List<string> BuildServeArguments(
        int serverPort,
        string listenAddress,
        int idleUnloadSeconds,
        int maxLoadedModels,
        string? cacheTypeK,
        string? cacheTypeV,
        string? contextPresetPath,
        IReadOnlyList<string>? customArguments,
        string? modelsDir = null,
        bool agentModeEnabled = true)
    {
        // `serve` is the unified subcommand (replaces the old llama-server).
        // Router mode hosts the webui and serves requests even with no model
        // loaded — models load on demand. --host pins the server to the
        // interface the user picked; --jinja enables chat templates.
        var args = new List<string>
        {
            "serve",
            "--host",
            listenAddress,
            "--port",
            serverPort.ToString(),
            "--jinja",
        };

        if (agentModeEnabled)
            args.Add("--agent");

        // The API key is deliberately neither a process argument (argv is
        // readable by any local user via WMI) nor a file on disk — it is handed
        // to the server via the LLAMA_API_KEY environment variable (see
        // StartServerAsync). Nothing to add here; ServeArgumentPolicy reserves
        // --api-key and --api-key-file so custom arguments cannot inject one.

        // Local models the "Open With" flow imports. The router scans this
        // dir on every GET /models, so a .gguf linked here becomes loadable
        // without restarting the server. App-owned and reserved — a custom
        // --models-dir would silently break the Open With flow.
        if (!string.IsNullOrWhiteSpace(modelsDir))
        {
            args.Add("--models-dir");
            args.Add(modelsDir);
        }

        // Idle model unload. Done server-side because the server is the only
        // place that sees ALL model traffic — the overlay's WebUI chats
        // straight with it, invisible to the app, so an app-side idle timer
        // could unload a model mid-conversation. The router propagates the
        // flag to each per-model child server.
        if (idleUnloadSeconds > 0)
        {
            args.Add("--sleep-idle-seconds");
            args.Add(idleUnloadSeconds.ToString());
        }

        // Max loaded models and the memory budget the router frees before
        // starting a load. Router mode loads each model in its own child
        // process; --models-max is always explicit (negative clamps to 0 =
        // unlimited count) and --models-memory-margin reserves free memory
        // for the OS/decoder children so a model load never starves them.
        // Always passed together as a pair: the margin is the budget that
        // decides when a load waits, whatever the count cap is.
        args.Add("--models-max");
        args.Add(Math.Max(0, maxLoadedModels).ToString());
        args.Add("--models-memory-margin");
        args.Add(ModelsMemoryMarginMb.ToString());

        // KV cache quantization. K and V are configured independently so a
        // user can, for example, keep keys in q8_0 while values stay f16 when
        // quality is more sensitive to one side. Only values the server
        // understands are forwarded; unrecognized hand-edited settings are
        // ignored rather than passed as an invalid flag.
        if (!string.IsNullOrWhiteSpace(cacheTypeK) &&
            SupportedKvCacheTypes.Contains(cacheTypeK, StringComparer.Ordinal))
        {
            args.Add("--cache-type-k");
            args.Add(cacheTypeK);
        }
        if (!string.IsNullOrWhiteSpace(cacheTypeV) &&
            SupportedKvCacheTypes.Contains(cacheTypeV, StringComparer.Ordinal))
        {
            args.Add("--cache-type-v");
            args.Add(cacheTypeV);
        }

        // Per-model context lengths (and spec-decoding types) are merged into
        // each model's child args via --models-preset (see BuildServeArguments).
        // Always present — even an empty INI — so mid-session preset reloads
        // reach the running router.
        if (contextPresetPath is not null)
        {
            args.Add("--models-preset");
            args.Add(contextPresetPath);
        }

        // Custom arguments go last so they win when llama.cpp keeps the
        // final occurrence of a repeated flag — the user's typed text is the
        // most specific intent.
        if (customArguments is { Count: > 0 })
            args.AddRange(customArguments);

        return args;
    }

    /// <summary>
    /// Formats the user-facing reason for a failed launch from the captured
    /// stderr tail. llama.cpp writes its INFO chatter to stderr too, so the
    /// last line that mentions an error wins; without one, the last non-blank
    /// line is the best available clue. Kept pure so the phrasing is
    /// unit-testable; the footer presentation sanitizes it further.
    /// </summary>
    internal static string FormatStartFailureMessage(string? stderrTail)
    {
        var chosen = SelectStartFailureLine(stderrTail);
        return chosen is null
            ? "The llama server failed to start."
            : $"The llama server failed to start: {chosen}";
    }

    /// <summary>
    /// Endpoint-aware failure formatting. A bind conflict gets an actionable
    /// message even when llama.cpp stays alive after logging it; a readiness
    /// timeout is explicit about the bounded health check rather than looking
    /// like an indefinite launch. The original stderr line remains as detail.
    /// </summary>
    internal static string FormatStartFailureMessage(
        string? stderrTail, int serverPort, string listenAddress, bool timedOut)
    {
        if (ServerLaunch.IsBindFailure(stderrTail))
            return ServerLaunch.PortInUseMessage(listenAddress, serverPort);

        if (timedOut)
        {
            var message = ServerLaunch.TimeoutMessage(
                listenAddress, serverPort, TimeSpan.FromSeconds(15));
            var detail = SelectStartFailureLine(stderrTail);
            return detail is null ? message : $"{message} Last server output: {detail}";
        }

        return FormatStartFailureMessage(stderrTail);
    }

    private static string? SelectStartFailureLine(string? stderrTail)
    {
        if (string.IsNullOrWhiteSpace(stderrTail)) return null;

        var lines = stderrTail
            .Split('\n')
            .Select(line => line.Trim().TrimEnd('\r'))
            .Where(line => line.Length > 0)
            .ToArray();
        if (lines.Length == 0) return null;

        var errorLine = lines.LastOrDefault(line =>
            line.Contains("error", StringComparison.OrdinalIgnoreCase));
        return errorLine ?? lines[^1];
    }

    /// <summary>
    /// Launches <c>llama serve --port 2276</c> as a background process and polls
    /// the port until it responds (or times out). Called automatically by
    /// <see cref="EnsureLlamaOrDownloadAsync"/> once a binary is available. No-op (returns
    /// true) if the server is already running.
    /// </summary>
    public async Task<bool> StartServerAsync(CancellationToken cancel = default)
        => await StartServerCoreAsync(allowPresetRecovery: true, ownsEnsureGate: false, cancel);

    /// <summary>
    /// <see cref="StartServerAsync"/>'s implementation, with the preset
    /// rejection recovery made explicit.
    /// <paramref name="allowPresetRecovery"/> is the recovery OWNER — only the
    /// ordinary attempt sets it, so the one-shot retry never cascades into a
    /// second retry. <paramref name="ownsEnsureGate"/> marks callers that
    /// already hold <see cref="_ensureGate"/> (the ensure/restart pipelines):
    /// the recovery must then not acquire the gate again — the retry runs
    /// under the caller's existing hold, never a recursive acquisition.
    /// </summary>
    private async Task<bool> StartServerCoreAsync(
        bool allowPresetRecovery, bool ownsEnsureGate, CancellationToken cancel)
    {
        if (ServerStatus == ServerState.Running) return true;
        if (BinaryPath is null || !File.Exists(BinaryPath))
        {
            FailureMessage = "The llama server binary is missing.";
            ServerStatus = ServerState.Failed;
            return false;
        }

        // Last-chance adoption: between EnsureLlamaOrDownloadAsync's probe and
        // now (esp. after a slow install.ps1 download), a sibling instance or a
        // manual launch may have brought up a server on our port. Adopting it
        // here avoids spawning a duplicate that would fail to bind and orphan
        // — the exact leak that left several servers eating RAM.
        if (await ProbeHealthAsync(cancel))
        {
            Log.Info("adopted an already-running llama server (pre-start re-probe)");
            FailureMessage = null;
            ServerStatus = ServerState.Running;
            // Adopted — no spawn of ours owns a tail. The preset capability is
            // carried in only with positive evidence (managed PID + sidecar),
            // exactly like the ensure path; without it the tail AND the
            // published pins are dropped.
            AdoptRunningServerFromEvidence();
            _ = ResolveAndReadVersionAsync(cancel);
            return true;
        }

        // A live MANAGED server (valid PID file) that isn't responding yet is
        // still ours — the app may have crashed and restarted while the server
        // was mid-startup. DON'T kill it: give it a grace window to come up and
        // adopt it. Only if it never responds (genuinely hung) do we reclaim
        // it below — it's ours, so killing is safe.
        if (ReadLiveManagedPid(PidFilePath) is { } managedPid)
        {
            Log.Info($"managed llama server (pid {managedPid}) is alive but not reachable yet; waiting for it");
            ServerStatus = ServerState.Starting;
            if (await WaitForReachableAsync(TimeSpan.FromSeconds(15), cancel))
            {
                Log.Info($"adopted the managed llama server (pid {managedPid})");
                FailureMessage = null;
                ServerStatus = ServerState.Running;
                // MANAGED adoption: the tail goes; the preset capability and
                // the published pins stay only when the sidecar positively
                // proves this server was handed --models-preset (a managed PID
                // alone is unknown legacy capability — conservative). With the
                // evidence the accepted overrides are still in effect and the
                // next accepted (re)load republishes them. The identity tracks
                // the very PID this path validated (one read feeds both
                // ownership and capability).
                AdoptRunningServerFromEvidence(managedPid: managedPid);
                _ = ResolveAndReadVersionAsync(cancel);
                // An adopted server already holds the key in memory (it was
                // started with LLAMA_API_KEY); sweep any plaintext file a
                // pre-env build left behind while we're here.
                RemoveLegacyApiKeyFile(SharedLlamaDir);
                RemoveLegacyApiKeyFile(Common.AppData.Root);
                return true;
            }
            Log.Warn($"managed llama server (pid {managedPid}) never became reachable; killing and relaunching");
        }

        StopServer(); // reclaim any prior instance / port

        // Tokenize the custom arguments BEFORE flipping to Starting: an open
        // quote is a settings error, not a launch attempt, and must fail fast
        // with the parser's message rather than a 15s port timeout.
        IReadOnlyList<string> customArguments;
        try
        {
            customArguments = Common.ArgumentTokenizer.Tokenize(CustomServeArguments);
        }
        catch (FormatException ex)
        {
            Log.Error(ex, "custom serve arguments failed to parse");
            FailureMessage = ex.Message;
            ServerStatus = ServerState.Failed;
            return false;
        }

        // Defense in depth: the Settings window also validates reserved flags,
        // but a hand-edited settings.json must not be able to silently override
        // --host/--port (exposing the server) or --api-key (disabling auth).
        if (Common.ServeArgumentPolicy.Validate(customArguments) is { } reservedError)
        {
            Log.Error($"custom serve arguments rejected: {reservedError}");
            FailureMessage = reservedError;
            ServerStatus = ServerState.Failed;
            return false;
        }

        // A healthy server was deliberately adopted above. If the endpoint is
        // instead held by something that cannot answer a health check, fail
        // before spawning a child that can only lose the bind. This snapshot
        // is advisory (the child's bind remains authoritative) and never
        // selects a different port: every app URL and health probe is bound to
        // the configured endpoint, so silently changing it would split the
        // client from the server.
        if (ServerLaunch.IsPortOccupied(ListenAddress, ServerPort))
        {
            FailureMessage = ServerLaunch.PortInUseMessage(ListenAddress, ServerPort);
            Log.Error(FailureMessage);
            ServerStatus = ServerState.Failed;
            return false;
        }

        // A fresh attempt invalidates whatever the previous launch failed
        // with; a new reason is set below if this one fails too.
        FailureMessage = null;
        ServerStatus = ServerState.Starting;

        long? ownedIdentityRevision = null;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = BinaryPath,
                // Pin the working directory to the binary's own folder so the
                // server never inherits (or resolves relative custom paths
                // against) an unpredictable app CWD.
                WorkingDirectory = Path.GetDirectoryName(BinaryPath),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            // A tray app keeps its old environment after an installer updates PATH.
            // Give the server and its decoder children the same search path as discovery.
            psi.Environment["PATH"] = EffectivePath();
            // Per-model context lengths are merged into each model's child args
            // via --models-preset (see BuildServeArguments). Written fresh every
            // launch from the current preferences. The override generation
            // these bytes carry is captured for the launch's recovery: only
            // that exact revision may be suspended if the server rejects it,
            // and only that revision may be published once it is accepted.
            var (contextPresetPath, writtenGeneration) = await WriteContextPresetsIniAsync();
            // The app-generated API key (non-loopback binds) reaches the server
            // via the LLAMA_API_KEY environment variable (set on the launch
            // below) — never argv (WMI-readable) and never a file on disk. The
            // only thing persisted is the DPAPI-protected form in settings.json
            // (see Settings.ProtectedServerApiKey), so there is no plaintext to
            // materialize here. As hygiene, drop any plaintext key file a
            // pre-env build left behind (earlier dev builds wrote one for
            // --api-key-file).
            RemoveLegacyApiKeyFile(SharedLlamaDir);
            RemoveLegacyApiKeyFile(Common.AppData.Root);

            // The local-models dir for the "Open With" flow: the router scans
            // it on every GET /models, and llama.cpp's scan throws (rather than
            // skipping) on a missing dir, so it must exist before the launch
            // (and content of the pre-fix virtualized location must be
            // migrated in first — see EnsureManagedModelsDir).
            EnsureManagedModelsDir();
            foreach (var arg in BuildServeArguments(
                         ServerPort, ListenAddress, IdleUnloadSeconds, MaxLoadedModels,
                         CacheTypeK, CacheTypeV, contextPresetPath, customArguments,
                         ManagedModelsDir, AgentModeEnabled))
                psi.ArgumentList.Add(arg);

            // Point the HF cache at the user-configured directory so the server
            // resolves downloaded models from the same place the app scans.
            if (!string.IsNullOrWhiteSpace(CacheDirectory))
            {
                // A not-yet-created custom path would be silently ignored (the
                // server then downloads into its default cache on C:), so
                // create it first — best-effort, a failure only warns.
                try { Directory.CreateDirectory(CacheDirectory); }
                catch (Exception ex) { Log.Warn(ex, "cache directory could not be created"); }

                // Both variables, never just HF_HUB_CACHE: llama.cpp's
                // common/hf-cache.cpp resolves LLAMA_CACHE before HF_HUB_CACHE,
                // so a machine-level LLAMA_CACHE would win over HF_HUB_CACHE
                // alone and split the cache across two directories.
                psi.EnvironmentVariables["LLAMA_CACHE"] = CacheDirectory;
                psi.EnvironmentVariables["HF_HUB_CACHE"] = CacheDirectory;
            }

            // Hand the server the app-generated API key (non-loopback binds) as
            // an environment variable — the same channel as HF_TOKEN below, and
            // for the same reason: llama.cpp reads LLAMA_API_KEY into
            // params.api_keys at startup and enforces it, while env keeps the
            // secret out of argv (WMI / process listings) and off disk
            // entirely. Log presence only, never the value.
            if (ApiKey is not null)
            {
                psi.EnvironmentVariables["LLAMA_API_KEY"] = ApiKey;
                Log.Info("API key configured; passing LLAMA_API_KEY to the llama server");
            }

            // Hand the server the user's HF access token (if any) so it can
            // download private/gated models. Passed as an environment variable
            // — llama.cpp has no token CLI flag, and an arg would be visible in
            // process listings. Log presence only, never the value.
            var hfToken = HuggingFaceToken?.Trim();
            if (!string.IsNullOrEmpty(hfToken))
            {
                psi.EnvironmentVariables["HF_TOKEN"] = hfToken;
                Log.Info("HF token configured; passing HF_TOKEN to the llama server");
            }

            var customArgsText = customArguments.Count == 0
                ? ""
                : " " + Common.ServeArgumentPolicy.RedactForLog(customArguments);
            Log.Info($"starting llama server: {BinaryPath} serve --host {ListenAddress} --port {ServerPort} --jinja" +
                (AgentModeEnabled ? " --agent" : "") +
                (ApiKey is not null ? " (LLAMA_API_KEY set)" : "") +
                (IdleUnloadSeconds > 0 ? $" --sleep-idle-seconds {IdleUnloadSeconds}" : "") +
                $" --models-max {Math.Max(0, MaxLoadedModels)} --models-memory-margin {ModelsMemoryMarginMb}" +
                (!string.IsNullOrWhiteSpace(CacheTypeK) ? $" --cache-type-k {CacheTypeK}" : "") +
                (!string.IsNullOrWhiteSpace(CacheTypeV) ? $" --cache-type-v {CacheTypeV}" : "") +
                customArgsText);

            var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
            proc.Exited += (_, _) =>
            {
                // Log-only: server STATUS is derived from API polls by the
                // supervisor (see SupervisorLoopAsync), never from process
                // handles — an adopted server has no handle to watch, and a
                // spawned one's death is detected just as fast via refused
                // connections on the next poll tick.
                Log.Info($"llama server process exited (code={proc.ExitCode})");
            };

            if (!proc.Start())
            {
                Log.Error("llama server process failed to start (proc.Start returned false)");
                FailureMessage = "The llama server process failed to start.";
                ServerStatus = ServerState.Failed;
                return false;
            }

            // The server's stdout/stderr are redirected; drain them or a chatty
            // server blocks once the pipe buffer fills. Draining also captures
            // server errors (e.g. a bad launch flag) into the app log — and, via
            // the stderr tail, into the user-facing failure reason below. A
            // fresh tail per spawned process carries the revisioned
            // preset-rejection latch; the current-tail reference lets the
            // reload path find this spawn's output.
            var stderrTail = new ServerOutputTail();
            // The uses-presets flag travels with the spawn: set here, BEFORE
            // the child can be observed Running, and cleared with the tail on
            // stop. The spawn was handed --models-preset iff the write landed —
            // it reads the generated preset file and genuinely applies the
            // user's overrides. The identity revision this spawn installs is
            // the token this launch's publication attempt validates later — a
            // stop/adoption while the startup is in flight moves the revision
            // and the publish below refuses to claim a retired server's
            // acceptance.
            var spawnIdentityRevision = SetServerTailIdentity(
                proc, stderrTail, contextPresetPath, proc.Id);
            ownedIdentityRevision = spawnIdentityRevision;
            var (stdoutTask, stderrTask) = DrainServerOutput(proc, stderrTail);

            // Wait for the port to respond — the server takes a moment to bind.
            // We pass `proc` so the wait fast-fails if the process exits before
            // becoming ready (e.g. it couldn't bind the port because a sibling
            // already did) instead of polling for the full 15s timeout.
            if (await WaitForPortAsync(proc, TimeSpan.FromSeconds(15), cancel, stderrTail))
            {
                Log.Info("llama server is reachable");
                FailureMessage = null;
                ServerStatus = ServerState.Running;
                // The child took the preset file it was launched with — when
                // the running server uses --models-preset, the user's overrides
                // are part of the accepted configuration now and the cached
                // override state (pinned ctx-size) becomes effective. Without
                // the flag there is nothing to publish: the server applies no
                // overrides. The guarded publish commits only the generation
                // this launch wrote AND only while the spawn's identity is
                // still current: a file the user edited mid-startup is never
                // claimed as accepted, and a stop/adoption racing the startup
                // never resurrects a retired server's pins.
                if (contextPresetPath is not null)
                    PublishOverrides(writtenGeneration, spawnIdentityRevision);
                return true;
            }

            // Timed out, reported a bind failure, or exited early. DON'T leave the spawned
            // process running: a prior timeout-then-abandon left the server
            // alive, and a later app start (or this same retry) spawned a
            // second on the same port → two servers eating RAM. Kill ours so
            // the port is free for the next attempt. StopServer sets Stopped
            // before killing (deliberate intent — the supervisor never leaves
            // Stopped on its own), then we surface the failure.
            Log.Error("llama server launch did not pass its health check; collecting server output");
            // The pipes close when the process exits, so the drain tasks finish
            // almost immediately in the died-at-startup case; the timeout only
            // matters for a genuinely hung server, where we surface whatever
            // stderr arrived before giving up.
            try { await Task.WhenAll(stdoutTask, stderrTask).WaitAsync(TimeSpan.FromMilliseconds(500)); }
            catch { /* snapshot whatever arrived */ }
            var output = stderrTail.Snapshot();
            var timedOut = !proc.HasExited && !stderrTail.HasBindFailure;

            // Recovery ownership: only the ordinary attempt (never its own
            // retry) may recover, and only on an exact preset rejection while
            // user overrides are active — the app's own keys are always
            // known-good and generic custom-CLI errors never match. The
            // recovery suspends the overrides, kills/reaps this child, and the
            // one retry relaunches with recovery disabled — no third spawn,
            // and no Failed status or toast for the retry window: the state
            // stays Starting until the outcome is known. Caller cancellation
            // and generic failures fall through to the ordinary failure below —
            // cancellation is checked BEFORE the recovery can suspend/retry, so
            // a cancelled attempt never mutates override state.
            // _ensureGate is never acquired recursively: a caller that already
            // holds it runs the retry under its hold; a caller that doesn't
            // acquires it here around teardown + retry.
            //
            // The rejected option comes from the tail's LATCH, never from
            // reparsing the bounded startup snapshot: the diagnostic's line may
            // already be evicted from the 20-line buffer, and the latch is what
            // outlives it. The latch is per-process, and this tail belongs to
            // the spawn that just failed — any rejection on it is this
            // launch's.
            var rejected = stderrTail.LatestRejection?.Option;
            if (ServerLaunch.ShouldRecoverFromLaunchRejection(
                    allowPresetRecovery, _overrides.HasActiveOverrides,
                    rejected, cancel.IsCancellationRequested))
            {
                if (ownsEnsureGate)
                {
                    if (RecoverFromPresetRejection(rejected!, stderrTail, writtenGeneration))
                        return await StartServerCoreAsync(
                            allowPresetRecovery: false, ownsEnsureGate: true, cancel);
                }
                else
                {
                    await _ensureGate.WaitAsync(cancel);
                    try
                    {
                        if (RecoverFromPresetRejection(rejected!, stderrTail, writtenGeneration))
                            return await StartServerCoreAsync(
                                allowPresetRecovery: false, ownsEnsureGate: true, cancel);
                    }
                    finally { _ensureGate.Release(); }
                }
            }

            FailureMessage = FormatStartFailureMessage(
                output, ServerPort, ListenAddress, timedOut);
            Log.Error(FailureMessage);
            StopServer(spawnIdentityRevision);
            ServerStatus = ServerState.Failed;
            return false;
        }
        catch (OperationCanceledException)
        {
            // WaitForPortAsync observes caller cancellation. Cancellation is
            // also a failed launch: never rethrow while leaving our child and
            // its listening socket behind for the next attempt to collide with.
            if (ownedIdentityRevision.HasValue) StopServer(ownedIdentityRevision.Value);
            throw;
        }
        catch (Exception ex)
        {
            // The same ownership rule applies to drain/setup/probe failures
            // after Process.Start: clean up only a process spawned by this
            // attempt, never an unrelated process using the configured port.
            if (ownedIdentityRevision.HasValue) StopServer(ownedIdentityRevision.Value);
            Log.Error(ex, "llama server start threw");
            FailureMessage = ex.Message;
            ServerStatus = ServerState.Failed;
            return false;
        }
    }

    /// <summary>
    /// Removes any plaintext API-key file that earlier builds materialized for
    /// <c>--api-key-file</c>. The current design delivers the key to the server
    /// via the <c>LLAMA_API_KEY</c> environment variable and never writes it to
    /// disk (DPAPI covers the persisted form in settings.json), so a lingering
    /// file is pure residue and is swept on every launch. Best-effort and total
    /// — a missing or locked file is a silent no-op.
    /// </summary>
    internal static void RemoveLegacyApiKeyFile(string dir)
    {
        try
        {
            var p = Path.Combine(dir, ".llama.apikey");
            if (File.Exists(p))
            {
                File.Delete(p);
                Log.Debug("removed legacy plaintext API-key file");
            }
        }
        catch (Exception ex)
        {
            Log.Debug($"legacy API-key file could not be removed: {ex.Message}");
        }
    }

    /// <summary>
    /// Called after the managed install folder was emptied (from Settings):
    /// drops the stale binary/version/origin so the UI stops advertising an
    /// installation that no longer exists. The next
    /// <see cref="EnsureLlamaOrDownloadAsync"/> re-resolves from scratch and
    /// reinstalls on demand. No-op for external installations — they are not
    /// the app's to remove.
    /// </summary>
    public void NotifyManagedInstallRemoved()
    {
        if (CurrentOrigin != Origin.Managed) return;
        BinaryPath = null;
        Version = null;
        CurrentOrigin = Origin.Unknown;
    }

    /// <summary>
    /// Stops the running <b>managed</b> server (if any). Safe to call repeatedly.
    /// Sets state to <see cref="ServerState.Stopped"/> before killing: Stopped
    /// marks the stop as deliberate app intent, and the supervisor never
    /// probes or transitions out of Stopped on its own (see
    /// <see cref="DeriveServerStatus"/>).
    ///
    /// <para>"Managed" = an app instance started the server: either this one
    /// (we hold the process handle) or a previous one that crashed — proven by
    /// the <c>.llama.pid</c> file (<see cref="ReadLiveManagedPid"/>). A server
    /// with no valid PID file (started manually by the user, whatever the
    /// binary) is not ours and is left running.</para>
    /// </summary>
    public void StopServer() => StopServer(expectedRevision: null);

    private void StopServer(long? expectedRevision)
    {
        Process? proc;
        int managedPid;
        bool droppedPins;
        lock (_tailGate)
        {
            if (expectedRevision.HasValue && expectedRevision.Value != _serverIdentityRevision)
                return;
            proc = _serverProcess;
            managedPid = _serverManagedPid;
            if (proc is null && managedPid == 0)
                managedPid = ReadLiveManagedPid(PidFilePath) ?? 0;
            if (managedPid != 0 && ReadPidFile(PidFilePath) == managedPid)
                DeletePidFile();
            droppedPins = RetireServerIdentityCore();
        }
        ServerStatus = ServerState.Stopped;
        if (droppedPins) RaiseOverridesStateChanged();

        if (proc is not null)
        {
            ServerLaunch.TerminateProcessTree(proc, TimeSpan.FromSeconds(2));
            return;
        }

        // Kill only the managed PID captured before retirement. A replacement
        // may already have rewritten the PID file by the time we get here.
        if (managedPid != 0)
        {
            try
            {
                Log.Info($"killing managed llama server by PID file (pid {managedPid})");
                using var adoptedProcess = Process.GetProcessById(managedPid);
                ServerLaunch.TerminateProcessTree(adoptedProcess, TimeSpan.FromSeconds(2));
            }
            catch (Exception ex) { Log.Warn(ex, $"best-effort managed server kill failed (pid {managedPid})"); }
        }
    }

    /// <summary>Retires the current server identity: drops its output tail and
    /// uses-presets flag (a retired server applies nothing, so no preset claim
    /// survives it) and advances the identity revision (a true identity
    /// change, so an acceptance still in flight can never publish against the
    /// retired server). Used for a deliberate stop AND a confirmed process
    /// loss (see <see cref="PollFailureRetiresIdentity"/>) — the identity is over
    /// either way. A preset-consuming server's published pins die with it (raw
    /// config and suspension survive — a successful restart republishes), so
    /// the UI never presents pins no running server is known to hold. The
    /// capability sidecar goes too. A poll may retire only the epoch whose
    /// liveness it checked; pending reload recovery defers that retirement
    /// until its last observer finishes.</summary>
    internal bool RetireServerIdentity(long expectedRevision)
    {
        bool droppedPins;
        lock (_tailGate)
        {
            if (expectedRevision != _serverIdentityRevision) return false;
            if (_pendingPresetRecoveries != 0)
            {
                _deferredRetirementRevision = expectedRevision;
                return false;
            }
            droppedPins = RetireServerIdentityCore();
        }
        if (droppedPins) RaiseOverridesStateChanged();
        return true;
    }

    // Caller holds _tailGate. Identity, published cache and persisted proof
    // change together; no notification may escape from this critical section.
    private bool RetireServerIdentityCore()
    {
        var droppedPins = _serverUsesModelPresets;
        if (_serverManagedPid != 0 && ReadPidFile(PidFilePath) == _serverManagedPid)
            DeletePidFile();
        _serverProcess = null;
        _serverTail = null;
        _serverUsesModelPresets = false;
        _serverManagedPid = 0;
        _serverIdentityRevision++;
        _pendingPresetRecoveries = 0;
        _deferredRetirementRevision = null;
        DeletePresetCapabilityFile(PresetCapabilityPath);
        if (droppedPins) _overrides.InvalidatePublishedOverrides();
        return droppedPins;
    }

    internal (ServerOutputTail? Tail, bool UsesPresets, long Revision, long Baseline) BeginPresetReload()
    {
        lock (_tailGate)
        {
            _pendingPresetRecoveries++;
            return (_serverTail, _serverUsesModelPresets, _serverIdentityRevision, _serverTail?.Revision ?? 0);
        }
    }

    internal void EndPresetReload(long identityRevision)
    {
        var droppedPins = false;
        lock (_tailGate)
        {
            // A recovery or explicit stop already consumed the old identity.
            // Its finally must never decrement or retire the replacement.
            if (identityRevision != _serverIdentityRevision) return;
            if (--_pendingPresetRecoveries == 0 && _deferredRetirementRevision == identityRevision)
                droppedPins = RetireServerIdentityCore();
        }
        if (droppedPins) RaiseOverridesStateChanged();
    }

    /// <summary>
    /// Installs a spawn's tail identity as soon as it is created (before the
    /// child can be observed Running), so the reload path can find this
    /// spawn's output while startup is still in flight. The spawn was handed
    /// <c>--models-preset</c> iff the write landed — it reads the generated
    /// preset file and genuinely applies the user's overrides. A spawn is a
    /// new server identity, so the revision advances here as well — along
    /// with the managed PID that now owns the identity (the liveness the loss
    /// rule checks — see <see cref="IdentityProcessAlive"/>). Returns
    /// the identity revision this spawn installed — the token every
    /// publication attempt that follows from this launch captures and
    /// re-validates (see <see cref="PublishOverrides(long, long)"/>).
    /// </summary>
    internal long SetServerTailIdentity(
        Process process, ServerOutputTail tail, string? presetPath, int managedPid)
    {
        long revision;
        bool droppedPins;
        lock (_tailGate)
        {
            droppedPins = _serverUsesModelPresets;
            if (droppedPins) _overrides.InvalidatePublishedOverrides();
            _serverProcess = process;
            _serverTail = tail;
            _serverUsesModelPresets = presetPath is not null;
            _serverManagedPid = managedPid;
            revision = ++_serverIdentityRevision;
            _pendingPresetRecoveries = 0;
            _deferredRetirementRevision = null;
            // A replacement's proof cannot be erased by an older retirement.
            RecordPresetCapability(PresetCapabilityPath, presetPath);
            WritePidFile(managedPid);
        }
        if (droppedPins) RaiseOverridesStateChanged();
        return revision;
    }

    /// <summary>
    /// Adopts an already-running server as the client: drops the previous
    /// spawn's tail and rejection latch (an adopted server runs no spawn of
    /// ours — recovery must never reason about a process that is gone), and
    /// carries the <c>--models-preset</c> capability in only when it is
    /// positively proven (see <see cref="TryAdoptPresetCapability"/>): live
    /// managed ownership PLUS the capability sidecar written at launch. A
    /// managed PID alone is unknown legacy capability and is treated
    /// conservatively — <see cref="ServerUsesModelPresets"/> stays false and
    /// the published pins are dropped, exactly like an external adoption (see
    /// <see cref="AdoptionUsesModelPresets"/>). A capability-less adoption
    /// cleans up any stale sidecar. Every adoption is a true identity change
    /// and advances the revision — and records the managed PID that now owns
    /// the identity (0 when none does); pins die with the capability (raw
    /// config and suspension survive — see
    /// <see cref="UserModelOverrides.InvalidatePublishedOverrides"/>). Pure policy:
    /// <see cref="AdoptionInvalidatesPublishedOverrides"/>.
    /// </summary>
    private bool AdoptRunningServer(int managedPid, bool hasPresetCapability)
    {
        // Caller holds _tailGate and has already ruled out pending recovery.
        var usesPresets = AdoptionUsesModelPresets(managedPid != 0, hasPresetCapability);
        _serverProcess = null;
        _serverTail = null;
        _serverUsesModelPresets = usesPresets;
        _serverManagedPid = managedPid;
        _serverIdentityRevision++;
        _pendingPresetRecoveries = 0;
        _deferredRetirementRevision = null;
        if (!usesPresets) DeletePresetCapabilityFile(PresetCapabilityPath);
        var droppedPins = AdoptionInvalidatesPublishedOverrides(usesPresets);
        if (droppedPins) _overrides.InvalidatePublishedOverrides();
        return droppedPins;
    }

    /// <summary>
    /// Adopts the running server from the CURRENT adoption evidence: one
    /// live-managed-PID read (ownership — see <see cref="ReadLiveManagedPid"/>)
    /// feeds both the identity's managed PID and the capability verdict (see
    /// <see cref="TryAdoptPresetCapability"/>), so a PID that goes stale
    /// between two reads can never be paired with capability proof that
    /// outlived it. Conservative when the ownership is unproven.
    /// </summary>
    internal bool AdoptRunningServerFromEvidence(long? expectedRevision = null, int? managedPid = null)
    {
        bool droppedPins;
        lock (_tailGate)
        {
            if ((expectedRevision.HasValue && expectedRevision.Value != _serverIdentityRevision) ||
                _pendingPresetRecoveries != 0)
                return false;
            var pid = managedPid ?? ReadLiveManagedPid(PidFilePath) ?? 0;
            droppedPins = AdoptRunningServer(
                pid, TryAdoptPresetCapability(pid != 0, PresetCapabilityPath));
        }
        if (droppedPins) RaiseOverridesStateChanged();
        return true;
    }

    // ---- Managed-server PID file ----

    /// <summary>
    /// Path of the PID file tracking the managed llama server:
    /// <c>%LOCALAPPDATA%\Llama\.llama.pid</c>. Written by
    /// <see cref="StartServerAsync"/> right after the server process is spawned;
    /// read back after an app crash/restart to recognize the surviving server
    /// as ours (managed) — and therefore safe to stop. Deleted when the managed
    /// server is stopped or found dead.
    /// </summary>
    private string PidFilePath { get; }

    /// <summary>
    /// Path of the crash-surviving <c>--models-preset</c> CAPABILITY sidecar:
    /// <c>%LOCALAPPDATA%\Llama\.llama.presets</c>. Unlike the PID file — which
    /// proves only that an app instance started the server — this file is
    /// written ONLY when a launch actually handed the process a non-null
    /// <c>--models-preset</c> path, and it stores that path. That is the
    /// positive evidence that the managed server reads the app's generated
    /// preset INI (a failed preset write launches WITHOUT the flag while the
    /// PID is still recorded, so the PID alone cannot prove the capability).
    /// It is deleted whenever the capability is definitively gone: a stop, a
    /// failed launch, or an adoption that does not carry it. A managed PID
    /// without this sidecar is UNKNOWN legacy capability and is treated
    /// conservatively (no preset claim); a live managed PID WITH the sidecar
    /// is a preset-consuming server whose accepted overrides survive.
    /// </summary>
    private string PresetCapabilityPath { get; }

    /// <summary>Records positive <c>--models-preset</c> capability evidence for
    /// a launch: writes the sidecar at <paramref name="capabilityPath"/>
    /// recording <paramref name="presetPath"/>. ONLY a launch that actually
    /// handed the process a preset path may persist proof — a null
    /// <paramref name="presetPath"/> (the preset write failed and the server
    /// runs without the flag) records nothing and clears any evidence an
    /// earlier launch left behind, so proof never outlives the process it
    /// describes. Best-effort — a failed write simply leaves the capability
    /// unproven. Internal for tests.</summary>
    internal static void RecordPresetCapability(string capabilityPath, string? presetPath)
    {
        if (presetPath is null)
        {
            DeletePresetCapabilityFile(capabilityPath);
            return;
        }
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(capabilityPath)!);
            File.WriteAllText(capabilityPath, presetPath);
        }
        catch (Exception ex) { Log.Warn(ex, "best-effort preset-capability file write failed"); }
    }

    /// <summary>The preset path the managed server was launched with, per the
    /// capability sidecar — or <see langword="null"/> when there is no positive
    /// evidence (missing/unreadable/empty sidecar). Internal for tests.</summary>
    internal static string? ReadPresetCapabilityFile(string capabilityPath)
    {
        try
        {
            if (!File.Exists(capabilityPath)) return null;
            var text = File.ReadAllText(capabilityPath).Trim();
            return text.Length == 0 ? null : text;
        }
        catch (Exception ex)
        {
            Log.Warn(ex, "preset-capability file read failed");
            return null;
        }
    }

    /// <summary>Deletes <paramref name="capabilityPath"/> if present. Best-effort.
    /// Internal for tests.</summary>
    internal static void DeletePresetCapabilityFile(string capabilityPath)
    {
        try { if (File.Exists(capabilityPath)) File.Delete(capabilityPath); }
        catch (Exception ex) { Log.Warn(ex, "best-effort preset-capability file delete failed"); }
    }

    /// <summary>
    /// The adoptable preset capability of a MANAGED server: positive only when
    /// a live managed PID (ownership — supplied by the caller from a single
    /// <see cref="ReadLiveManagedPid"/> read) is paired with the capability
    /// sidecar (proof the process was handed <c>--models-preset</c>). A
    /// managed PID without the sidecar — a legacy instance, or one whose
    /// preset write failed and launched without the flag — is unknown
    /// capability and stays conservative: no preset claim. External servers
    /// (no live managed PID) never carry the capability, and a stale sidecar
    /// from a server that is no longer ours is cleaned up. Internal for tests.
    /// </summary>
    internal static bool TryAdoptPresetCapability(
        bool hasLiveManagedPid, string capabilityPath)
    {
        if (!hasLiveManagedPid)
        {
            // Nothing managed is running: whatever the sidecar recorded is
            // stale evidence and must not outlive its server.
            DeletePresetCapabilityFile(capabilityPath);
            return false;
        }
        return ReadPresetCapabilityFile(capabilityPath) is not null;
    }

    /// <summary>
    /// Whether an adoption carries the <c>--models-preset</c> capability into
    /// the running-server identity: managed + positively proven. Unknown
    /// legacy capability (managed without evidence) is deliberately false —
    /// pins must not be kept on inference. Internal for tests.
    /// </summary>
    internal static bool AdoptionUsesModelPresets(bool isManaged, bool hasCapabilityEvidence)
        => isManaged && hasCapabilityEvidence;

    /// <summary>
    /// Path of the llama.cpp <c>--models-preset</c> INI the app generates from
    /// <see cref="ModelContextLengths"/> — one <c>[repo:quant]</c> section with
    /// <c>ctx-size = N</c> per model that has a custom context length. Rewritten
    /// on every server start and preference change.
    ///
    /// <para>Under <see cref="SharedLlamaDir"/> deliberately — the server
    /// reads this file from outside the package identity (see the
    /// virtualization note there).</para>
    /// </summary>
    private static string ContextPresetPath =>
        Path.Combine(SharedLlamaDir, "model-context-presets.ini");

    /// <summary>
    /// Renders the llama.cpp <c>--models-preset</c> INI: one
    /// <c>[id]</c> section per model, merging custom context lengths,
    /// speculative-decoding types, and enrolled model/sidecar paths.
    /// Repeated sections would discard earlier keys in llama.cpp's parser.
    /// Ids that can't head a section safely (brackets, control characters)
    /// and values that can't sit on a
    /// line safely are dropped rather than rendered — see
    /// <see cref="IsSafeSectionId"/>/<see cref="IsSafeIniValue"/>. Pure so the
    /// exact shape — the section spelling and key names the router's INI
    /// parser accepts (<c>rm_leading_dashes</c> of the CLI long options) — is
    /// unit-testable.
    /// </summary>
    internal static string RenderModelsPresetIni(
        IEnumerable<KeyValuePair<string, int>> contextLengths,
        IEnumerable<KeyValuePair<string, string>>? speculativeTypes = null,
        IEnumerable<EnrolledFolderModel>? enrolledModels = null)
    {
        var contexts = contextLengths.Where(kv => kv.Value > 0).ToDictionary();
        var spec = speculativeTypes?.Where(kv => IsSafeIniValue(kv.Value)).ToDictionary() ?? [];
        var enrolled = enrolledModels?.ToDictionary(model => model.Name) ?? [];

        var sb = new StringBuilder();
        foreach (var id in contexts.Keys.Concat(spec.Keys).Concat(enrolled.Keys).Distinct(StringComparer.Ordinal))
        {
            if (!IsSafeSectionId(id)) continue;
            sb.Append('[').Append(id).Append(']').Append('\n');
            if (contexts.TryGetValue(id, out var ctx))
                sb.Append("ctx-size = ").Append(ctx).Append('\n');
            if (spec.TryGetValue(id, out var specType))
                sb.Append("spec-type = ").Append(specType).Append('\n');
            if (enrolled.TryGetValue(id, out var model))
            {
                sb.Append("model = ").Append(model.ModelPath).Append('\n');
                if (model.MmprojPath is not null)
                    sb.Append("mmproj = ").Append(model.MmprojPath).Append('\n');
                if (model.DraftPath is not null)
                    sb.Append("spec-draft-model = ").Append(model.DraftPath).Append('\n');
            }
            sb.Append('\n');
        }
        return sb.ToString();
    }

    /// <summary>
    /// Whether a model id can head a preset INI section: non-empty, no
    /// <c>[</c>/<c>]</c> (either would end the section early — a filename may
    /// legally contain them, and <c>[x]junk]</c> silently misapplies the
    /// preset to the wrong model) and no control characters (CR/LF would
    /// inject whole lines). Shared with <c>EnrolledFolderScanner</c>, which
    /// now vets its folder-derived section names through this sink. Ids
    /// arrive from server-reported model lists, Open-With
    /// file stems and hand-edited settings, so the sink validates even though
    /// Windows filenames can't carry CR/LF.
    /// </summary>
    internal static bool IsSafeSectionId(string id)
        => !string.IsNullOrWhiteSpace(id)
           && id.All(c => c is not ('[' or ']') && !char.IsControl(c));

    /// <summary>
    /// Whether a value can follow a preset INI key: non-empty, no control
    /// characters (CR/LF would inject whole lines — a hand-edited settings
    /// entry must not be able to append arbitrary keys).
    /// </summary>
    internal static bool IsSafeIniValue(string value)
        => !string.IsNullOrWhiteSpace(value) && value.All(c => !char.IsControl(c));

    /// <summary>
    /// Writes the <c>--models-preset</c> INI from
    /// <see cref="ModelContextLengths"/> and
    /// <see cref="ModelSpeculativeTypes"/> and returns its path — always,
    /// even when empty: the server is launched with <c>--models-preset</c>
    /// unconditionally, so a later <see cref="ReloadModelPresetsAsync"/>
    /// (a settings entry added mid-session — a context length picked, a draft
    /// head detected, a folder enrolled) reaches the RUNNING router. Without
    /// the flag at launch, the reload endpoint re-reads nothing and the entry
    /// would only engage after an app restart. An empty INI parses to zero
    /// sections server-side. Null only when the write fails (the server then
    /// launches without the flag — best-effort). The user-owned overrides in
    /// <c>models.user.ini</c> (see <see cref="UserModelOverrides"/>) are merged
    /// into the rendered bytes before the write, so the file the server reads
    /// always carries the user's wins — staged here, published only after the
    /// server accepts them. Returns the path (null when the write failed) plus
    /// the <see cref="UserModelOverrides.Generation"/> the bytes now on disk
    /// carry: the exact revision a server acceptance of this file commits to,
    /// and the only generation the surrounding transaction may publish.
    /// </summary>
    private async Task<(string? Path, long Generation)> WriteContextPresetsIniAsync()
    {
        await _presetWriteGate.WaitAsync();
        try
        {
            return await WriteContextPresetsIniCoreAsync();
        }
        finally
        {
            _presetWriteGate.Release();
        }
    }

    /// <summary>
    /// <see cref="WriteContextPresetsIniAsync"/> without the gate: the reload
    /// transaction's own write, made while it already holds
    /// <see cref="_presetWriteGate"/> across write → request → publish. The
    /// caller MUST hold the gate; every other writer (including the recovery's
    /// restart) uses the gated wrapper and acquires it fresh — the transaction
    /// releases the gate before recovery runs, so the gate is never re-entered
    /// and cannot deadlock against itself.
    /// </summary>
    private async Task<(string? Path, long Generation)> WriteContextPresetsIniCoreAsync()
    {
        var contexts = ModelContextLengths;
            var specs = ModelSpeculativeTypes;

            // Snapshot the dictionaries under their locks before rendering: both
            // are the LIVE settings dictionaries (shared by reference), and the
            // draft-head detector mutates its dictionary from a poller thread —
            // an enumeration racing an Add would throw. (A null dictionary has
            // no entries and no writer.)
            var contextItems = new List<KeyValuePair<string, int>>();
            if (contexts is not null) lock (contexts) contextItems.AddRange(contexts);
            var specItems = new List<KeyValuePair<string, string>>();
            if (specs is not null) lock (specs) specItems.AddRange(specs);

            // Enrolled model folders (Settings → General → Model folders): a
            // recursive scan is disk I/O, so it runs off the caller's thread —
            // the write happens on server start (possibly the UI thread) and on
            // every preset reload, and a slow folder (network drive) must never
            // stall either. The list is snapshotted under its lock first (it is
            // the LIVE settings list, mutated in place by the settings UI). The
            // HF cache and the managed models dir are excluded: the server
            // already lists those, and enrolling a parent of the cache must not
            // duplicate every cached model.
            string[]? folders = null;
            if (ModelFolders is { Count: > 0 } enrolledFolders)
                lock (enrolledFolders) folders = [.. enrolledFolders];
            var enrolled = folders is { Length: > 0 }
                ? await Task.Run(() => EnrolledFolderScanner.Scan(
                      folders, [CacheDirectory, ManagedModelsDir]))
                : [];
            if (enrolled.Count > 0)
                Log.Info($"model folders: enrolled {enrolled.Count} model(s) from disk");
            // Keep the scan's id → path map: the rows' "reveal in Explorer"
            // resolves enrolled models through it (the server's /models does not
            // reliably report a path). Reference-swapped for readers.
            _enrolledModelPaths = enrolled.ToDictionary(
                m => m.Name, m => m.ModelPath, StringComparer.OrdinalIgnoreCase);
            // Delete eligibility derives from enrollment (an enrolled id is
            // never deletable) — bump the version rows re-classify against.
            Interlocked.Increment(ref _deleteEligibilityVersion);

            // Don't render preset sections for models whose files no longer exist:
            // a ctx / spec-type entry outlives its model (deleted in Explorer, a
            // folder un-enrolled while the app was off) and the router re-lists a
            // preset section as a loadable ghost — a row that can't even be
            // deleted, because there is nothing on disk left to delete.
            var listed = LastModelsSnapshot;
            bool IsBusy(string id) =>
                listed.Any(m => m.Id == id && (m.IsDownloading || m.IsLoading));
            bool Exists(string id) => FindModelFilePath(id) is not null;
            contextItems = FilterExistingModels(contextItems, IsBusy, Exists);
            specItems = FilterExistingModels(specItems, IsBusy, Exists);

            string? presetPath;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(ContextPresetPath)!);
                // User-owned overrides (models.user.ini) are merged in after the
                // ghost-filtered render, before the bytes the server reads are
                // written — the user file wins per key and is itself untouched.
                // ReloadAndApply only STAGES the override state (sections/raw
                // for the merge); it never publishes the ctx-size cache — that
                // happens on PublishOverrides once the server has accepted this
                // configuration (successful startup / accepted reload).
                var merged = _overrides.ReloadAndApply(
                    RenderModelsPresetIni(contextItems, specItems, enrolled));
                // The override revision these bytes carry, so a rejection of
                // THIS configuration can be suspended only if the user file is
                // still the same revision when the rejection arrives (see
                // RecoverFromPresetRejection).
                var mergedGeneration = _overrides.Generation;
                File.WriteAllText(ContextPresetPath, merged);
                Interlocked.Exchange(ref _writtenOverridesGeneration, mergedGeneration);
                // This write re-read the user's override file — a new or
                // dropped override section flips delete eligibility too.
                Interlocked.Increment(ref _deleteEligibilityVersion);
                presetPath = ContextPresetPath;
            }
            catch (Exception ex)
            {
                Log.Warn(ex, "failed to write model context preset file");
                presetPath = null;
            }

            // The staged revision this write recorded (the last one on a
            // failed write — nothing newer landed, so the on-disk file still
            // carries it).
            return (presetPath, Interlocked.Read(ref _writtenOverridesGeneration));
    }

    /// <summary>
    /// Re-renders the models-preset INI (context lengths, spec types, and the
    /// user's enrolled model folders — the folder scan runs fresh, so newly
    /// dropped files are picked up too) and asks the running server to
    /// re-read its presets (<c>GET /models?reload=1</c> re-runs the router's
    /// preset load, which re-reads the <c>--models-preset</c> file). Called
    /// when the user changes a model's context length, enrolls or removes a
    /// model folder, or when the draft-head detector records a spec type, so
    /// the next <c>/models/load</c> picks it up. Reloading does not disturb
    /// already-loaded models. Best-effort: a server the app didn't launch
    /// (no <c>--models-preset</c> flag) won't read the file — the preference
    /// then takes effect on the next app-launched start.
    /// </summary>
    /// <returns><see langword="true"/> for running success, or when the
    /// server is stopped and the regenerated file is simply deferred to its
    /// next start; <see langword="false"/> on write/reload failure. A
    /// rejection recovered by suspending the user's overrides and restarting
    /// the server counts as success. An adopted external server that accepts
    /// the reload counts as success too, but never publishes override state —
    /// it runs no <c>--models-preset</c> and applies none of the overrides.</returns>
    public async Task<bool> ReloadModelPresetsAsync(CancellationToken cancel = default)
    {
        string? presetPath;
        long stagedGeneration;
        bool serverRunning, accepted = false, recovered = false;
        ServerOutputTail? tail = null;
        var baseline = 0L;
        long? identityRevision = null;

        // Keep the captured identity alive from before the HTTP request until
        // recovery (including its restart) finishes. A rejection may kill the
        // process before the diagnostic arrives on the drain task.
        try
        {
            // Serialize write → request → publish. Release this gate before
            // recovery: its restart writes through the same gated wrapper.
            await _presetWriteGate.WaitAsync();
            try
            {
                (presetPath, stagedGeneration) = await WriteContextPresetsIniCoreAsync();
                serverRunning = ServerStatus == ServerState.Running;

                if (serverRunning)
                {
                    var captured = BeginPresetReload();
                    tail = captured.Tail;
                    baseline = captured.Baseline;
                    identityRevision = captured.Revision;

                    try
                    {
                        using var budget = WithTimeout(TimeSpan.FromSeconds(10), cancel);
                        using var resp = await _http.GetAsync("/models?reload=1", budget.Token);
                        accepted = resp.IsSuccessStatusCode;
                        Log.Info($"model context presets reloaded (HTTP {(int)resp.StatusCode})");
                    }
                    catch (OperationCanceledException) when (cancel.IsCancellationRequested)
                    {
                        throw; // caller cancellation: never a recovery trigger
                    }
                    catch (Exception ex)
                    {
                        Log.Debug("model context preset reload failed: " + ex.Message);
                    }

                    if (ServerLaunch.ShouldPublishOverrides(
                            presetPath is not null, accepted, captured.UsesPresets))
                    {
                        // Both the staged generation and accepting identity
                        // must still be current; neither guard replaces the other.
                        PublishOverrides(stagedGeneration, captured.Revision);
                    }
                }
            }
            finally
            {
                _presetWriteGate.Release();
            }

            // Never acquire _ensureGate or restart while holding the writer.
            // Cancellation cannot suspend overrides or trigger a retry.
            if (serverRunning && !accepted && !cancel.IsCancellationRequested)
                recovered = await TryRecoverFromReloadRejectionAsync(
                    tail, baseline, stagedGeneration, cancel);

            return ServerLaunch.ReloadSucceeded(
                presetPath is not null, serverRunning, accepted, recovered);
        }
        finally
        {
            if (identityRevision.HasValue) EndPresetReload(identityRevision.Value);
        }
    }

    /// <summary>
    /// The reload-side recovery: after a rejected/refused
    /// <c>GET /models?reload=1</c>, wait briefly for a preset-rejection
    /// diagnostic that is NEW on the observed spawn's tail (revision-latched,
    /// so it survives the tail's 20-line eviction and never matches output
    /// from before the reload), then suspend the user's overrides for the
    /// exact rejected revision, kill/reap the spawn and restart the server
    /// once. False — with no side effects — on anything less: no active user
    /// overrides (nothing to suspend), no current spawn, an old rejection, no
    /// new diagnostic within the wait, a caller cancellation, or an identity
    /// change under the gate. The rejected option comes from the latched
    /// <see cref="ServerOutputTail.LatestRejection"/>, never from re-parsing
    /// the bounded startup <see cref="ServerOutputTail.Snapshot"/> — the
    /// diagnostic's line may already be evicted, and a rejection that arrives
    /// while the wait is running must reach the recovery just the same.
    /// </summary>
    private async Task<bool> TryRecoverFromReloadRejectionAsync(
        ServerOutputTail? tail, long baselineRevision, long writtenGeneration,
        CancellationToken cancel)
    {
        // Never recover generic reload failures, and never without user
        // overrides actually in play — the app's own preset keys are always
        // known-good.
        if (tail is null || !_overrides.HasActiveOverrides) return false;

        try
        {
            if (!await tail.WaitForNewRejectionAsync(baselineRevision, TimeSpan.FromSeconds(2), cancel))
                return false;

            // Cancellation is never a recovery trigger: re-check before any
            // suspension/retry side effect — the wait above may have raced a
            // rejection in just as the caller gave up.
            if (cancel.IsCancellationRequested) return false;

            // The latched diagnostic, not the bounded snapshot: its line may
            // have been evicted by the wait's own chatter, and it carries the
            // revision that proved it is the NEW rejection we waited for.
            if (tail.LatestRejection is not { } rejection || rejection.Revision <= baselineRevision)
                return false;

            // Teardown + the single restart run under one _ensureGate
            // acquisition (never recursive): the reload path doesn't hold it
            // yet.
            await _ensureGate.WaitAsync(cancel);
            try
            {
                // Re-check after the wait for the gate: it may have raced the
                // caller's cancellation too.
                if (cancel.IsCancellationRequested) return false;

                if (!RecoverFromPresetRejection(
                        rejection.Option, tail, writtenGeneration))
                    return false;

                // One restart, strictly: the retry pass runs with recovery
                // disabled.
                return await StartServerCoreAsync(
                    allowPresetRecovery: false, ownsEnsureGate: true, cancel);
            }
            finally { _ensureGate.Release(); }
        }
        catch (OperationCanceledException)
        {
            // Caller cancellation never triggers a recovery (the waits above
            // return false on timeout / cancellation) and never escapes this
            // side path — callers of the fetch/reload see it as an ordinary
            // failure.
            return false;
        }
    }

    /// <summary>
    /// The one-shot preset-rejection recovery: suspends the user's
    /// <c>models.user.ini</c> overrides (the refused option is remembered for
    /// the warning row; the file's next edit re-enables them), then kills and
    /// reaps this app's spawned server so a clean relaunch is possible.
    /// The relaunch itself is the CALLER's job (one more
    /// <see cref="StartServerCoreAsync"/> pass with recovery disabled), keeping
    /// the retry strictly one-shot. Teardown marks the server Stopped before
    /// the retry starts; the supervisor cannot adopt the process being reaped
    /// or surface a Failed toast before the retry's outcome is known.
    ///
    /// <para>The caller MUST hold <see cref="_ensureGate"/> (this method never
    /// acquires it): the gate is taken exactly once around teardown + retry,
    /// never recursively.</para>
    ///
    /// <para>Returns <see langword="false"/> when the process/tail identity
    /// moved underneath the caller (a stop/adoption or a concurrent recovery
    /// already replaced the spawn): recovering a different process than the
    /// one that rejected is never safe — and also when the user file is no
    /// longer the revision the server rejected (see
    /// <paramref name="expectedGeneration"/>), where the corrected file must
    /// not be suspended for a revision it no longer carries.</para>
    /// </summary>
    /// <param name="expectedTail">The exact spawn's tail that observed the
    /// rejection, on either the reload or launch path.</param>
    /// <param name="expectedGeneration">The
    /// <see cref="UserModelOverrides.Generation"/> the rejected preset file
    /// carried (the revision last staged by
    /// <see cref="WriteContextPresetsIniAsync"/>). The suspension only lands
    /// if the user file is still that revision — a user edit after the
    /// rejection advances the generation, and that corrected file is left
    /// alone for a fresh attempt instead of being suspended.</param>
    private bool RecoverFromPresetRejection(
        string rejectedOption, ServerOutputTail expectedTail, long expectedGeneration)
    {
        var proc = PreparePresetRecovery(rejectedOption, expectedTail, expectedGeneration);
        if (proc is null) return false;

        // The process was detached under _tailGate. Never re-read the current
        // process or PID file here: an observer may already have installed a
        // replacement. Notifications and blocking teardown stay outside the lock.
        ServerLaunch.TerminateProcessTree(proc, TimeSpan.FromSeconds(2));
        return true;
    }

    internal Process? PreparePresetRecovery(
        string rejectedOption, ServerOutputTail expectedTail, long expectedGeneration)
    {
        Process proc;
        lock (_tailGate)
        {
            if (_serverProcess is null || !ReferenceEquals(_serverTail, expectedTail))
                return null;
            if (!_overrides.Suspend(rejectedOption, expectedGeneration))
                return null;

            Log.Warn($"llama server rejected preset option '{rejectedOption}'");
            Log.Warn("suspending user model overrides and relaunching without them");
            proc = _serverProcess;
            RetireServerIdentityCore();
        }
        ServerStatus = ServerState.Stopped;
        RaiseOverridesStateChanged();
        return proc;
    }

    /// <summary>Writes <paramref name="pid"/> to the PID file. Best-effort.</summary>
    private void WritePidFile(int pid)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(PidFilePath)!);
            File.WriteAllText(PidFilePath, pid.ToString());
        }
        catch (Exception ex) { Log.Warn(ex, "best-effort PID file write failed"); }
    }

    /// <summary>
    /// A bounded, thread-safe tail of the server's stderr. The drain task
    /// appends every line; a failed launch reads the tail back so the footer
    /// can say WHY the server died (llama.cpp prints its errors to stderr).
    /// Internal (and instantiable) for tests.
    ///
    /// <para>Besides the 20-line buffer, the tail LATCHES two diagnostics that
    /// must outlive the buffer: the bind failure and the preset rejection.
    /// The rejection latch is REVISIONED — every accepted line advances
    /// <see cref="Revision"/>, and a latched rejection remembers the revision
    /// its line arrived at — so a caller can tell "a rejection just appeared"
    /// from "the buffer still shows an old one" even after the line itself has
    /// been evicted (see <see cref="WaitForNewRejectionAsync"/>). One tail per
    /// spawned server process; the latch is per-process by construction.</para>
    /// </summary>
    internal sealed class ServerOutputTail
    {
        private const int Capacity = 20;
        private readonly object _gate = new();
        private readonly Queue<string> _lines = new();
        private bool _hasBindFailure;
        private long _revision;
        private (string Option, long Revision)? _rejection;

        public bool HasBindFailure
        {
            get { lock (_gate) return _hasBindFailure; }
        }

        /// <summary>Total lines ever accepted — monotonic, never rewound by
        /// buffer eviction. The revision a caller observed before an event is
        /// its "did anything new happen" baseline.</summary>
        public long Revision
        {
            get { lock (_gate) return _revision; }
        }

        /// <summary>The most recent preset rejection (option name verbatim,
        /// with the revision its line arrived at), or <see langword="null"/>
        /// when none was seen. Survives the 20-line eviction.</summary>
        public (string Option, long Revision)? LatestRejection
        {
            get { lock (_gate) return _rejection; }
        }

        public void Add(string line)
        {
            lock (_gate)
            {
                // Some llama.cpp builds report EADDRINUSE but remain alive.
                // Remember the diagnostic so startup can fail immediately
                // instead of waiting for a health check that can never pass.
                _hasBindFailure |= ServerLaunch.IsBindFailure(line);
                // Same for the preset rejection: latched per line, at that
                // line's revision, so eviction can't erase it and a caller can
                // wait for a NEW one (see WaitForNewRejectionAsync).
                if (ServerLaunch.TryGetPresetRejection(line, out var option))
                    _rejection = (option, _revision + 1);
                _revision++;
                _lines.Enqueue(line);
                while (_lines.Count > Capacity)
                    _lines.Dequeue();
            }
        }

        /// <summary>The captured lines joined with newlines, or null when none.</summary>
        public string? Snapshot()
        {
            lock (_gate)
            {
                return _lines.Count == 0 ? null : string.Join(Environment.NewLine, _lines);
            }
        }

        /// <summary>
        /// Waits (boundedly) until a preset rejection arrives with a revision
        /// greater than <paramref name="afterRevision"/> — i.e. one this
        /// caller has not seen yet, even if an OLDER rejection lingers in the
        /// snapshot or its line has already been evicted. Returns
        /// <see langword="false"/> on timeout without one. A rejection already
        /// latched beyond the baseline answers immediately; the polling step
        /// only bounds the wait, so tests need no real timing.
        /// </summary>
        public async Task<bool> WaitForNewRejectionAsync(
            long afterRevision, TimeSpan timeout, CancellationToken cancel)
        {
            var deadline = DateTime.UtcNow + timeout;
            while (true)
            {
                lock (_gate)
                {
                    if (_rejection is not null && _rejection.Value.Revision > afterRevision)
                        return true;
                }
                var remaining = deadline - DateTime.UtcNow;
                if (remaining <= TimeSpan.Zero) return false;
                await Task.Delay(remaining > PollInterval ? PollInterval : remaining, cancel);
            }
        }

        /// <summary>Upper bound on how long a rejection arriving mid-wait can
        /// go unnoticed; not a guarantee of anything.</summary>
        private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(50);
    }

    /// <summary>
    /// Drains a spawned server's redirected stdout/stderr on background threads.
    /// Redirecting without draining lets a chatty server block once the pipe
    /// buffer fills (a silent stall); draining also keeps server output available
    /// for diagnosing a failed launch. llama.cpp writes everything (INFO
    /// included) to stderr, so both streams log at Debug — anything higher would
    /// spam the app log with per-request noise. The returned tasks let a failed
    /// launch wait for the pipes to close before snapshotting the stderr tail.
    /// </summary>
    private static (Task Stdout, Task Stderr) DrainServerOutput(
        Process proc, ServerOutputTail? stderrTail = null)
    {
        Task Drain(StreamReader reader, string tag, ServerOutputTail? tail)
        {
            return Task.Run(() =>
            {
                try
                {
                    string? line;
                    while ((line = reader.ReadLine()) is not null)
                    {
                        Log.Debug($"[llama{tag}] {line}");
                        tail?.Add(line);
                    }
                }
                catch { /* stream closed when the server exits */ }
            });
        }

        return (Drain(proc.StandardOutput, "", null), Drain(proc.StandardError, " stderr", stderrTail));
    }

    private void DeletePidFile() => DeletePidFile(PidFilePath);

    /// <summary>Deletes the PID file if present. Best-effort.</summary>
    private static void DeletePidFile(string pidFilePath)
    {
        try { if (File.Exists(pidFilePath)) File.Delete(pidFilePath); }
        catch (Exception ex) { Log.Warn(ex, "best-effort PID file delete failed"); }
    }

    /// <summary>
    /// Raw PID-file parse: the stored PID, or <c>null</c> when the file is
    /// missing or unreadable. Garbage content is deleted rather than kept.
    /// </summary>
    private static int? ReadPidFile(string pidFilePath)
    {
        string text;
        try
        {
            if (!File.Exists(pidFilePath)) return null;
            text = File.ReadAllText(pidFilePath).Trim();
        }
        catch (Exception ex) { Log.Warn(ex, "PID file read failed"); return null; }

        if (int.TryParse(text, out var pid) && pid > 0) return pid;

        DeletePidFile(pidFilePath); // garbage — don't keep it around
        return null;
    }

    /// <summary>
    /// Crash-safe managed-server check: the PID from
    /// <paramref name="pidFilePath"/>, but only if that process is still alive
    /// AND is actually a llama server — guarding against PID reuse (the OS
    /// recycling our dead server's PID for an unrelated process): the process
    /// must be named <c>llama</c> and must have started before the PID file was
    /// written (we write right after <see cref="Process.Start"/>). A stale or
    /// mismatched file is deleted so the check stays cheap. Internal for tests.
    /// </summary>
    internal static int? ReadLiveManagedPid(string pidFilePath)
    {
        if (ReadPidFile(pidFilePath) is not { } pid) return null;

        try
        {
            using var proc = Process.GetProcessById(pid);
            var isLlama = string.Equals(proc.ProcessName, "llama", StringComparison.OrdinalIgnoreCase);
            var startedBeforeWrite =
                proc.StartTime.ToUniversalTime() <= File.GetLastWriteTimeUtc(pidFilePath) + TimeSpan.FromSeconds(5);
            if (isLlama && startedBeforeWrite) return pid;
        }
        catch (ArgumentException) { /* no such process — stale file */ }
        catch (Exception ex)
        {
            // Couldn't verify (e.g., access denied): don't kill what we can't
            // identify, but keep the file for a later re-check.
            Log.Warn(ex, $"managed-server PID check failed (pid {pid})");
            return null;
        }

        DeletePidFile(pidFilePath); // stale or PID reused — clean up
        return null;
    }

    /// <summary>
    /// Polls <c>GET /health</c> on the configured port until it responds or the timeout
    /// elapses (or the spawned <paramref name="proc"/> exits first). The llama
    /// server exposes a health endpoint once it's bound and ready; this confirms
    /// the port is actually serving rather than just waiting for a fixed delay.
    /// Checking <c>proc.HasExited</c> each iteration fast-fails when the process
    /// died right after launch (e.g., it couldn't bind the port because a
    /// sibling already did) so we don't sit out the full timeout before tearing
    /// down — and we don't keep around a dead-but-tracked process reference.
    /// A captured bind diagnostic also fast-fails llama.cpp builds that log the
    /// conflict but remain alive without ever printing a listening line.
    /// </summary>
    private async Task<bool> WaitForPortAsync(
        Process proc, TimeSpan timeout, CancellationToken cancel, ServerOutputTail stderrTail)
    {
        var deadline = DateTime.UtcNow + timeout;

        while (DateTime.UtcNow < deadline)
        {
            cancel.ThrowIfCancellationRequested();
            if (stderrTail.HasBindFailure)
            {
                Log.Warn($"llama server could not bind {ListenAddress}:{ServerPort}");
                return false;
            }
            if (proc.HasExited)
            {
                Log.Warn($"llama server process exited before becoming ready (code={proc.ExitCode})");
                return false;
            }
            try
            {
                // Any HTTP response (even an error code) means the server is
                // up and listening — a connection-refused means it's not yet.
                using var budget = WithTimeout(TimeSpan.FromSeconds(2), cancel);
                using var resp = await _http.GetAsync("/health", budget.Token);
                return true;
            }
            catch
            {
                await Task.Delay(250, cancel);
            }
        }
        return false;
    }

    // ---- Server-status supervisor ----

    /// <summary>
    /// Pure derivation of <see cref="ServerState"/> from a single API probe —
    /// the ONLY source of truth for server status. No process-handle
    /// assumptions: a spawned server's crash and an adopted server's crash
    /// look identical to the poll, and a server that reappears is adopted the
    /// same way no matter who (re)started it.
    /// </summary>
    /// <param name="current">The state observed before the probe.</param>
    /// <param name="apiReachable">Whether the HTTP API answered (any HTTP
    /// response counts; connection-refused/timeout counts as not).</param>
    public static ServerState DeriveServerStatus(ServerState current, bool apiReachable) =>
        (current, apiReachable) switch
        {
            (ServerState.Running, true) => ServerState.Running,
            // Was running, now unreachable → crashed (or the machine/network did).
            (ServerState.Running, false) => ServerState.Failed,
            // A launch is confirmed by the API answering, not by the process
            // having started.
            (ServerState.Starting, true) => ServerState.Running,
            // Still booting — StartServerAsync's own wait bounds the window.
            (ServerState.Starting, false) => ServerState.Starting,
            // Auto-recovery: a server (re)appeared — e.g. the user restarted
            // their own instance after a crash. Adopt it; no relaunch click
            // needed.
            (ServerState.Failed, true) => ServerState.Running,
            (ServerState.Failed, false) => ServerState.Failed,
            // Stopped is deliberate app intent (startup before the ensure
            // pipeline runs, the port-reclaim window inside StartServerAsync,
            // app exit). The supervisor never probes while Stopped and never
            // leaves it on its own — otherwise it could "adopt" a process
            // StopServer is in the middle of killing. Leaving Stopped is
            // always explicit: EnsureLlamaOrDownloadAsync / the relaunch button.
            (ServerState.Stopped, _) => ServerState.Stopped,
        };

    /// <summary>
    /// Whether adopting a running server must drop the published override
    /// pins (the <see cref="UserModelOverrides.InvalidatePublishedOverrides"/> step): only a
    /// preset-capable adoption — live managed ownership PLUS the
    /// <c>--models-preset</c> capability evidence (see
    /// <see cref="TryAdoptPresetCapability"/>) — keeps the pins, because that
    /// is the one adoption that still reads our preset file and holds the
    /// overrides it accepted. An adoption without the capability (external, or
    /// a managed server whose capability is unproven) runs no preset of ours:
    /// its pins are claims no running server holds and must be invalidated.
    /// Pure so the adoption outcome is testable without a process.
    /// </summary>
    internal static bool AdoptionInvalidatesPublishedOverrides(bool usesModelPresets) => !usesModelPresets;

    /// <summary>
    /// Applies a <see cref="DeriveServerStatus"/> result, with logging on the
    /// two transitions that matter operationally: declaring a crash
    /// (<see cref="ServerState.Failed"/>) and confirming/adopting a server
    /// (<see cref="ServerState.Running"/>). The loss rule is re-evaluated on
    /// EVERY failing tick, not just the transition (see
    /// <see cref="PollFailureRetiresIdentity"/>): a temporary
    /// <c>/models</c>+<c>/health</c> failure with the identity's managed
    /// process still live preserves the accepted pins and the identity epoch
    /// — nothing to republish, the state simply survives — and only a
    /// CONFIRMED process loss retires the identity, whose pins then die with
    /// it (see <see cref="RetireServerIdentity"/>). A re-appeared server is
    /// adopted through the same rule as the startup paths
    /// (see <see cref="AdoptRunningServer(int, bool)"/>).
    /// </summary>
    private void ApplyPolledStatus(ServerState derived)
    {
        var processAlive = IdentityProcessAlive(out var identityRevision);
        lock (_tailGate)
        {
            if (identityRevision != _serverIdentityRevision) return;
            if (_pendingPresetRecoveries != 0)
            {
                if (derived == ServerState.Failed && PollFailureRetiresIdentity(processAlive))
                    _deferredRetirementRevision = identityRevision;
                return;
            }
        }

        // The process check may straddle a replacement. Retirement and
        // adoption revalidate its epoch together with every side effect.
        if (derived == ServerState.Failed && PollFailureRetiresIdentity(processAlive) &&
            !RetireServerIdentity(identityRevision))
            return;

        if (derived == ServerStatus) return;
        if (derived == ServerState.Failed)
        {
            Log.Warn("llama server unreachable; declaring it failed (API-polled)");
            FailureMessage = "The llama server stopped responding.";
        }
        else if (derived == ServerState.Running)
        {
            if (ServerStatus == ServerState.Failed && PollRecoveryAdoptsServer(processAlive) &&
                !AdoptRunningServerFromEvidence(identityRevision))
                return;
            Log.Info($"llama server reachable; {ServerStatus} → Running (API-polled)");
        }
        ServerStatus = derived;
    }

    /// <summary>
    /// What a failing poll — a failed <c>GET /models</c> fetch confirmed by a
    /// failed <c>/health</c> probe — does to the server identity. A
    /// <b>transient</b> failure (the identity's managed process — the spawned
    /// child or the adopted managed PID — is still live) preserves everything:
    /// the accepted pins and the identity epoch survive untouched, so no poll
    /// republishes what never died. Only a <b>confirmed process loss</b>
    /// retires the identity (see <see cref="RetireServerIdentity"/>), which
    /// advances the epoch and drops the pins with it. Unknown liveness (an
    /// external adoption — nothing of ours to observe, or a process check that
    /// could not run) is never "confirmed", so it preserves too: the
    /// re-adoption on recovery is what settles a replaced server. Pure so the
    /// transient-versus-loss rule is testable without a process.
    /// </summary>
    internal static bool PollFailureRetiresIdentity(bool? identityProcessAlive)
        => identityProcessAlive == false;

    /// <summary>
    /// Whether a Failed → Running recovery adopts the answering server (see
    /// <see cref="AdoptRunningServerFromEvidence"/>): everything except a
    /// verifiably live identity process — a live spawn/managed PID means the
    /// SAME server is back after a transient failure, and its identity, pins
    /// and epoch simply survive; anything else (confirmed loss, an external
    /// identity, an unverifiable process) means the answer may come from a
    /// server this identity never tracked. Pure so the rule is testable
    /// without a process.
    /// </summary>
    internal static bool PollRecoveryAdoptsServer(bool? identityProcessAlive)
        => identityProcessAlive != true;

    /// <summary>
    /// Whether the current server identity's managed process is still alive —
    /// the spawned child's own handle (definitive), or the managed PID an
    /// adopted identity carries (see <see cref="ReadLiveManagedPid"/>). Null
    /// when there is nothing of ours to observe (an external adoption) or the
    /// process cannot be checked — never a confirmation of loss. The process
    /// and epoch are captured together under <see cref="_tailGate"/>. Callers
    /// must revalidate that epoch when acting on the liveness result, since
    /// the identity may change while the process check runs.
    /// </summary>
    private bool? IdentityProcessAlive(out long identityRevision)
    {
        Process? proc;
        int managedPid;
        lock (_tailGate)
        {
            proc = _serverProcess;
            managedPid = _serverManagedPid;
            identityRevision = _serverIdentityRevision;
        }

        // The spawned child's own handle answers definitively.
        if (proc is not null) return !proc.HasExited;

        // An adopted identity carries only its managed PID (validated as ours
        // at adoption): the process itself is the liveness signal. Gone is
        // confirmed; anything that prevents the check is unknown.
        if (managedPid == 0) return null;
        try
        {
            using var adopted = Process.GetProcessById(managedPid);
            return !adopted.HasExited;
        }
        catch (ArgumentException) { return false; } // no such process — confirmed loss
        catch (Exception ex)
        {
            Log.Warn(ex, $"managed-server liveness check failed (pid {managedPid})");
            return null;
        }
    }

    // ---- Supervisor poll pacing / change detection ----
    //
    // The poll is the app's always-on heartbeat, but almost every tick changes
    // nothing: without gating, a tray app idling with a static model list fires
    // ModelsChanged (→ UI dispatcher hop + reconcile) and builds a debug string
    // twice a second, forever. The GET /models fetch stays the liveness probe on
    // every tick; everything downstream of it is change-gated.

    /// <summary>Tick interval while <see cref="ServerState.Running"/> and a
    /// transition is fresh (a load/download state just flipped) — fast enough
    /// that the play → load-ring → open-glyph progression feels immediate.</summary>
    private const int RunningPollFastMs = 500;

    /// <summary>Tick interval while <see cref="ServerState.Running"/> with a
    /// static snapshot. The fetch still doubles as the liveness probe, so a dead
    /// server is still noticed within a couple of seconds.</summary>
    private const int RunningPollSteadyMs = 2000;

    /// <summary>How long after the last observable change the fast interval is
    /// kept before settling to <see cref="RunningPollSteadyMs"/>.</summary>
    private static readonly TimeSpan FastPollWindow = TimeSpan.FromSeconds(15);

    /// <summary>Upper bound between <see cref="ModelsChanged"/> publishes even
    /// when nothing changed, so subscribers with their own retry/backoff timers
    /// (e.g. <c>DraftHeadDetection</c>'s failure backoff) still get a wake-up.</summary>
    private static readonly TimeSpan PublishHeartbeat = TimeSpan.FromSeconds(60);

    private IReadOnlyList<ServerModel>? _lastPublishedModels;
    private DateTime _lastPublishAt = DateTime.MinValue;
    private DateTime _lastPollChangeAt = DateTime.MinValue;
    private ServerState _lastTickStatus = ServerState.Stopped;

    /// <summary>
    /// Change detection for poll publishing: compares the observable fields of
    /// two <c>GET /models</c> snapshots. Order-sensitive — a reorder at worst
    /// causes one redundant publish, never a missed change. Internal for tests.
    /// </summary>
    internal static bool SnapshotsEqual(IReadOnlyList<ServerModel>? a, IReadOnlyList<ServerModel> b)
    {
        if (a is null || a.Count != b.Count) return false;
        for (var i = 0; i < b.Count; i++)
        {
            var x = a[i];
            var y = b[i];
            if (!string.Equals(x.Id, y.Id, StringComparison.Ordinal) ||
                !string.Equals(x.Status, y.Status, StringComparison.Ordinal) ||
                !string.Equals(x.Path, y.Path, StringComparison.Ordinal) ||
                !string.Equals(x.Source, y.Source, StringComparison.Ordinal) ||
                x.CanRemove != y.CanRemove ||
                x.SupportsImage != y.SupportsImage ||
                !x.InputModalities.SequenceEqual(y.InputModalities, StringComparer.Ordinal) ||
                x.IsFailed != y.IsFailed ||
                x.LoadExitCode != y.LoadExitCode)
                return false;
        }
        return true;
    }

    /// <summary>
    /// The always-on supervisor loop — started once in the constructor and run
    /// for the app's whole lifetime. It is the single place that turns API
    /// answers into <see cref="ServerStatus"/> transitions:
    /// <list type="bullet">
    /// <item>While <see cref="ServerState.Running"/>: fetch <c>GET /models</c>
    /// every 500ms while transitions are fresh, settling to every 2s while the
    /// snapshot is static — the fetch doubles as the liveness probe AND publishes the
    /// snapshot via <see cref="ModelsChanged"/> (change-gated — see the event). A failed fetch is confirmed
    /// with a <c>/health</c> probe before declaring death, so a transient
    /// <c>/models</c> hiccup on a living server doesn't flip the state.</item>
    /// <item>While <see cref="ServerState.Starting"/> or
    /// <see cref="ServerState.Failed"/>: probe <c>/health</c> every second — a
    /// reachable API confirms a launch or adopts a (re)appeared server.</item>
    /// <item>While <see cref="ServerState.Stopped"/>: idle — see
    /// <see cref="DeriveServerStatus"/>.</item>
    /// </list>
    /// Every tick is guarded: one bad tick doesn't take down the supervisor.
    /// </summary>
    private async Task SupervisorLoopAsync()
    {
        while (true)
        {
            var status = ServerStatus;
            try
            {
                switch (status)
                {
                    case ServerState.Running:
                    {
                        // null = the fetch FAILED (request error, non-success
                        // status, or an unparseable body) — a real signal, now
                        // distinct from a valid-but-empty model list. A failed
                        // fetch is confirmed with a /health probe below before
                        // declaring death, so a transient /models hiccup on a
                        // living server doesn't flip the state.
                        IReadOnlyList<ServerModel>? snapshot = null;
                        try { snapshot = await FetchModelsAsync(reload: false, CancellationToken.None); }
                        catch (Exception ex) { Log.Debug($"model poll fetch failed: {ex.Message}"); /* confirmed via /health below */ }

                        if (snapshot is not null)
                        {
                            // Publish only when something observable changed — or on
                            // the first tick after entering Running (rows need a fresh
                            // look regardless of the fingerprint) — plus a slow
                            // heartbeat so backoff-based subscribers still wake up.
                            // Steady-state ticks (the vast majority) now cost one HTTP
                            // fetch and nothing else: no event, no dispatcher hop, no
                            // log-string building.
                            var now = DateTime.UtcNow;
                            var changed = !SnapshotsEqual(_lastPublishedModels, snapshot);
                            var entered = status != _lastTickStatus;
                            if (changed || entered || now - _lastPublishAt >= PublishHeartbeat)
                            {
                                _lastPublishedModels = snapshot;
                                _lastPublishAt = now;
                                try { _lastModelsSnapshot = snapshot; ModelsChanged?.Invoke(this, snapshot); }
                                catch (Exception ex) { Log.Warn(ex, "ModelsChanged handler threw"); /* a handler error doesn't take down the supervisor */ }
                            }
                            if (changed || entered) _lastPollChangeAt = now;

                            // Level-guarded so Release (Info) builds skip the
                            // interpolation entirely; Debug sessions keep the
                            // per-tick heartbeat line.
                            if (snapshot.Count > 0 && Log.Level <= LogLevel.Debug)
                                Log.Debug(
                                    $"poll: {snapshot.Count} model(s): {string.Join(", ", snapshot.Select(m => $"{m.Id}={(m.Status ?? "?")}"))}");
                        }
                        else
                        {
                            ApplyPolledStatus(DeriveServerStatus(status, await ProbeHealthAsync(CancellationToken.None)));
                        }
                        break;
                    }
                    case ServerState.Starting:
                    case ServerState.Failed:
                        ApplyPolledStatus(DeriveServerStatus(status, await ProbeHealthAsync(CancellationToken.None)));
                        break;
                    // Stopped: no probe, no transition — see DeriveServerStatus.
                }
            }
            catch (Exception ex) { Log.Warn(ex, "supervisor tick threw"); /* one bad tick doesn't take down the supervisor */ }

            _lastTickStatus = status;
            await Task.Delay(status == ServerState.Running
                ? (DateTime.UtcNow - _lastPollChangeAt < FastPollWindow ? RunningPollFastMs : RunningPollSteadyMs)
                : 1000);
        }
    }

    // ---- Device probing / model fit ----

    /// <summary>Cached device probe result + timestamp (see <see cref="ProbeDevicesAsync"/>).</summary>
    private (DateTime At, DeviceProbe? Probe) _devicesCache;

    /// <summary>
    /// Probes the compute devices available to llama.cpp by running
    /// <c>llama cli --list-devices</c> (see <see cref="DeviceQuery"/>). An
    /// empty list means no accelerator devices — callers fall back to system
    /// CPU/RAM (<see cref="SystemMemory"/>) for fit decisions. The result is
    /// cached for a short window: the probe spawns a process, preflight
    /// checks can come in bursts, and free-VRAM numbers don't need to be
    /// fresher than a minute. A failed probe returns an empty list — it
    /// must never throw or block (fail-open convention).
    /// </summary>
    public async Task<IReadOnlyList<LlamaDevice>> ListDevicesAsync(CancellationToken cancel = default)
        => (await ProbeDevicesAsync(cancel)).Devices;

    /// <summary>
    /// The full probe result, including whether the probe succeeded — see
    /// <see cref="DeviceProbe"/>. Callers that only budget memory can use
    /// <see cref="ListDevicesAsync"/> (fail-open list); the footer's device
    /// indicator needs the success flag to tell "CPU-only machine" apart
    /// from "probe failed / binary not resolved yet".
    /// </summary>
    public async Task<DeviceProbe> ProbeDevicesAsync(CancellationToken cancel = default)
    {
        const double CacheTtlSeconds = 60;

        var cache = _devicesCache;
        if (cache.Probe is not null &&
            (DateTime.UtcNow - cache.At).TotalSeconds < CacheTtlSeconds)
            return cache.Probe;

        var binary = BinaryPath;
        if (binary is null || !File.Exists(binary))
            binary = FindOnPath("llama.exe");
        if (binary is null)
        {
            Log.Debug("list-devices skipped: no llama binary resolved yet");
            return new DeviceProbe(false, []);
        }

        var probe = await DeviceQuery.ListDevicesAsync(binary, cancel);
        _devicesCache = (DateTime.UtcNow, probe);
        Log.Info(probe.Devices.Count == 0
            ? probe.Succeeded
                ? "list-devices: no accelerator devices (CPU/RAM fallback)"
                : "list-devices: probe failed (unreadable output)"
            : $"list-devices: {string.Join(", ", probe.Devices.Select(d => $"{d.Id} '{d.Name}' {d.FreeBytes / (1 << 20)} MiB free"))}");
        return probe;
    }

    /// <summary>
    /// Decides whether a model can run on this machine BEFORE it is
    /// downloaded or loaded — from the catalog metadata (parameter count,
    /// quant, GGUF file size) against a live device probe
    /// (<see cref="ListDevicesAsync"/>) and system RAM
    /// (<see cref="SystemMemory"/>). See <see cref="MemoryFit"/> for the
    /// decision rules. Never throws; unknown inputs fail open.
    /// </summary>
    /// <param name="parameterCount">Catalog params label, e.g. <c>"20B"</c>,
    /// <c>"26B-A4B"</c>, <c>"E4B"</c> — empty/null when unknown.</param>
    /// <param name="quant">Quant label, e.g. <c>"Q4_K_M"</c>, <c>"mxfp4"</c>.</param>
    /// <param name="fileSizeBytes">GGUF size in bytes (0 when unknown) — the
    /// best weight-size signal when present.</param>
    public async Task<MemoryFitResult> CheckModelFitAsync(
        string? parameterCount, string? quant, ulong fileSizeBytes,
        CancellationToken cancel = default)
    {
        var devices = await ListDevicesAsync(cancel);
        ulong? availableRam = SystemMemory.TryGet(out _, out var avail) ? avail : null;
        var estimate = ModelMemoryEstimator.Estimate(parameterCount, quant, fileSizeBytes);
        var result = MemoryFit.Check(estimate, devices, availableRam);
        Log.Info($"fit check: params={parameterCount ?? "<none>"} quant={quant ?? "<none>"} " +
            $"file={fileSizeBytes}B → fits={result.Fits} target={result.Target} ({result.Details})");
        return result;
    }

    /// <summary>
    /// The three-level counterpart of <see cref="CheckModelFitAsync"/>:
    /// classifies a model build as fit / might / no way (the green/yellow/red
    /// verdicts the variant picker shows) from the same catalog metadata,
    /// against the same live device + RAM probes. See
    /// <see cref="HardwareFitHeuristic"/> for the decision rules. Never
    /// throws; unknown inputs land on "might", never block.
    /// </summary>
    /// <param name="parameterCount">Catalog params label, e.g. <c>"20B"</c>,
    /// <c>"26B-A4B"</c>, <c>"E4B"</c> — empty/null when unknown.</param>
    /// <param name="quant">Quant label, e.g. <c>"Q4_K_M"</c>, <c>"mxfp4"</c>.</param>
    /// <param name="fileSizeBytes">GGUF size in bytes (0 when unknown) — the
    /// best weight-size signal when present.</param>
    public async Task<HardwareFitVerdict> CheckHardwareFitAsync(
        string? parameterCount, string? quant, ulong fileSizeBytes,
        CancellationToken cancel = default)
    {
        var probe = await ProbeDevicesAsync(cancel);
        ulong? availableRam = SystemMemory.TryGet(out _, out var avail) ? avail : null;
        var estimate = ModelMemoryEstimator.Estimate(parameterCount, quant, fileSizeBytes);
        var result = HardwareFitHeuristic.Classify(estimate, probe, availableRam);
        Log.Info($"hardware fit: params={parameterCount ?? "<none>"} quant={quant ?? "<none>"} " +
            $"file={fileSizeBytes}B → level={result.Level} " +
            $"(needs {result.RequiredBytes}B of {result.BudgetBytes}B: {result.Note})");
        return result;
    }

    /// <summary>
    /// Cached fit-params probe results + timestamps, keyed by (model path,
    /// context tokens) — see <see cref="QueryFitParamsAsync"/>.
    /// </summary>
    private readonly Dictionary<(string Path, int Ctx), (DateTime At, FitParamsEstimate? Estimate)> _fitParamsCache = new();

    /// <summary>
    /// Asks the CLI's <c>fit-params</c> tool for llama.cpp's own memory
    /// estimate of an on-disk model at a context length (see
    /// <see cref="FitParamsQuery"/>) — the accurate, GPU-aware counterpart
    /// of the catalog-metadata heuristic (<see cref="CheckModelFitAsync"/>)
    /// used once the GGUF is actually present. <c>null</c> means "no
    /// verdict" (no binary, CPU-era build without the tool, unreadable
    /// model) — callers keep their heuristic then, never block. Results are
    /// cached per (path, context) for a short window: the context-length
    /// picker probes a burst of options when it opens, and the estimate
    /// (unlike free VRAM) doesn't change between them.
    /// </summary>
    public async Task<FitParamsEstimate?> QueryFitParamsAsync(
        string modelPath, int contextTokens, CancellationToken cancel = default)
    {
        const double CacheTtlSeconds = 60;

        var key = (modelPath, contextTokens);
        lock (_fitParamsCache)
        {
            if (_fitParamsCache.TryGetValue(key, out var cached) &&
                (DateTime.UtcNow - cached.At).TotalSeconds < CacheTtlSeconds)
                return cached.Estimate;
        }

        var binary = BinaryPath;
        if (binary is null || !File.Exists(binary))
            binary = FindOnPath("llama.exe");
        if (binary is null)
        {
            Log.Debug("fit-params skipped: no llama binary resolved yet");
            return null;
        }

        var estimate = await FitParamsQuery.QueryAsync(binary, modelPath, contextTokens, cancel);
        lock (_fitParamsCache)
        {
            _fitParamsCache[key] = (DateTime.UtcNow, estimate);
        }
        Log.Debug(estimate is null
            ? $"fit-params: no verdict for {Path.GetFileName(modelPath)} at ctx {contextTokens}"
            : $"fit-params: {Path.GetFileName(modelPath)} at ctx {contextTokens} needs " +
              $"{MemoryFit.FormatBytes(estimate.TotalBytes)} ({estimate.Devices.Count} device(s) + host)");
        return estimate;
    }

    /// <summary>
    /// The memory budget a context-length option is compared against:
    /// the sum of free VRAM across all accelerator devices plus the usable
    /// share of free system RAM (<see cref="MemoryFit.CpuRamBudgetFraction"/>).
    /// The budgets are <b>added</b>, not tried one after the other as in
    /// <see cref="MemoryFit"/>, because a loaded model can split its layers
    /// across VRAM and RAM (partial offload) — so a context option fits when
    /// its total requirement fits the combined pool. Fails open exactly like
    /// the fit checks: no devices AND an unknown RAM probe returns
    /// <see cref="ulong.MaxValue"/> (gray nothing out on a measurement
    /// error); with devices but no RAM number, the VRAM sum alone stands.
    /// </summary>
    public async Task<ulong> ContextMemoryBudgetAsync(CancellationToken cancel = default)
    {
        var devices = await ListDevicesAsync(cancel);
        var vram = MemoryFit.SumFreeVram(devices);

        if (!SystemMemory.TryGet(out _, out var availableRam))
            return devices.Count > 0 ? vram : ulong.MaxValue;

        return vram + (ulong)(availableRam * MemoryFit.CpuRamBudgetFraction);
    }

    // ---- Model download ----

    /// <summary>
    /// Downloads a model by asking the running llama server to fetch it. The
    /// server (router mode) handles the actual Hugging Face transfer; this
    /// method just <b>POST</b>s <c>{"model": "&lt;name&gt;"}</c> to
    /// <c>/models</c> and tracks progress via the <c>/models/sse</c> stream —
    /// or, when that stream can't be opened, by polling the server's model
    /// list.
    /// <para>Flow:
    /// <list type="number">
    /// <item>Open an SSE connection to <c>/models/sse</c> and start parsing
    /// events. The open is bounded: when the stream can't be opened, the
    /// download is still started and tracked by polling the model list
    /// instead.</item>
    /// <item>POST the model name to <c>/models</c> — the server kicks off the
    /// download and emits <c>download_progress</c> SSE events.</item>
    /// <item>Sum the per-URL <c>done</c>/<c>total</c> bytes from each progress
    /// event and report them via <paramref name="progress"/>.</item>
    /// <item>Complete (return) when a <c>download_finished</c> or
    /// <c>download_failed</c> event arrives for the model — or, in the
    /// polling fallback, when the model list reports a terminal state.</item>
    /// </list></para>
    /// </summary>
    /// <param name="model">The model to download; <see cref="IModel.ServerModelId"/>
    /// is the Hugging Face repo id with its <c>:&lt;quant&gt;</c> suffix (e.g.
    /// <c>ggml-org/gpt-oss-20b-GGUF:Q4_0</c>). The quant suffix is what tells
    /// the server which GGUF variant to fetch — a bare repo id leaves the
    /// choice to the server's own default resolution, which can download a
    /// different (typically larger) quant than the one the user picked.</param>
    /// <param name="progress">Receives <see cref="ModelDownloadProgress"/> updates
    /// as the server streams them. May be <c>null</c>.</param>
    /// <param name="cancel">Cancels the download (closes the SSE stream and
    /// asks the server to stop via <c>POST /models/unload</c> — see
    /// <c>CancelServerDownloadAsync</c> for why not DELETE).</param>
    /// <returns><c>true</c> if the download finished successfully;
    /// <c>false</c> on failure or cancellation.</returns>
    public async Task<bool> DownloadModelAsync(IModel model, IProgress<ModelDownloadProgress>? progress = null, CancellationToken cancel = default)
    {
        Log.Info($"downloading model {model.Name}");
        if (ServerStatus != ServerState.Running)
        {
            progress?.Report(new ModelDownloadProgress(
                model.Name, 0, 0, Done: false, Failed: true, Message: "Server is not running"));
            return false;
        }

        // The canonical repo:quant id — the quant suffix pins the exact GGUF
        // variant the user picked; POSTing a bare repo id lets the server
        // resolve its own default quant (observed: Q4_0 requested, Q8_0 landed
        // in the cache).
        var modelName = model.ServerModelId;

        // Open the SSE stream first so we don't miss the earliest progress
        // events — through the bounded helper: the shared client runs with an
        // infinite timeout, so a stalled response-header wait must not block
        // the POST below forever (see SseOpenHeaderTimeout). HttpCompletion-
        // Option.ResponseHeadersRead lets us read the body as it arrives
        // rather than buffering the whole (infinite) stream.
        // `using` so the response (and its underlying connection / Content stream)
        // is released on EVERY exit path — the early returns from a POST failure
        // and the throw on cancellation used to skip the only Dispose() call,
        // leaking an HTTP connection per failed/canceled download.
        using var sseResponse = await TryOpenSseAsync(cancel);

        // The SSE reader — or null when the stream could not be opened. The
        // download is still started (below) and then tracked by polling the
        // server's model list instead.
        StreamReader? reader = null;
        if (sseResponse is not null)
        {
            // Read the SSE stream on a background task; it feeds events into a
            // channel we consume below. This decouples line-by-line parsing from
            // the POST + completion logic.
            var stream = await sseResponse.Content.ReadAsStreamAsync(cancel);
            reader = new StreamReader(stream);
        }
        else
        {
            Log.Warn($"SSE progress stream unavailable for {modelName}; download falls back to model-list polling");
        }

        using var sseCts = CancellationTokenSource.CreateLinkedTokenSource(cancel);

        // POST the model name to /models — the server starts the download.
        // The bounded POST reports every non-cancel failure itself (including
        // its own deadline — see TryPostDownloadAsync); only genuine caller
        // cancellation throws out of it.
        var payload = BuildModelRequestBody(modelName);
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        if (!await TryPostDownloadAsync(_http, modelName, content, DownloadPostTimeout, progress, cancel))
        {
            await sseCts.CancelAsync();
            return false;
        }

        // Without an SSE stream the download is running but unwatched: track
        // it by polling the server's model list until it reaches a terminal
        // state.
        if (reader is null)
            return await PollDownloadToCompletionAsync(modelName, progress, cancel);

        // Consume SSE events until the download finishes or fails for our model.
        // ParseSseStreamAsync is an async iterator that yields events as they
        // arrive from the stream — no Task.Run needed since IAsyncEnumerable is
        // inherently lazy/streaming.
        //
        // On completion, we `break` out of the loop rather than cancelling the
        // SSE stream in-place: cancelling sseCts mid-iteration would make the
        // next ReadLineAsync throw OperationCanceledException, and since that
        // exception comes from sseCts (not the user's `cancel` token) it would
        // escape the `when (cancel.IsCancellationRequested)` guard below and
        // propagate out of the method — masking a successful download as a
        // cancellation and skipping the post-download load. Breaking lets the final
        // block cancel + dispose the stream cleanly with no thrown exception.
        var success = false;
        var completed = false;
        var aggregateProgress = new ModelDownloadProgressAccumulator();
        try
        {
            await foreach (var (evt, modelId, data) in ParseSseStreamAsync(reader, sseCts.Token))
            {
                cancel.ThrowIfCancellationRequested();
                // The SSE "model" field may carry the bare repo or the
                // repo:quant form depending on the server build and how the
                // download was started — match on the repo part so neither
                // form is missed for this download.
                if (!SameDownloadModel(modelId, modelName))
                    continue; // another model's event

                switch (evt)
                {
                    case "download_progress":
                        progress?.Report(aggregateProgress.Observe(modelName, data));
                        break;

                    case "download_finished":
                        success = true;
                        progress?.Report(new ModelDownloadProgress(
                            modelName, 0, 0, Done: true, Failed: false, Message: "Download complete"));
                        completed = true;
                        break;

                    case "download_failed":
                        // Capture the server's real error payload (a string
                        // error/message field) instead of discarding it — the
                        // raw payload is logged verbatim and, when present,
                        // carried in Message for classification/diagnosis.
                        // llama.cpp master currently sends data:{} with no
                        // error field, so fall back to the existing literal.
                        var detail = ExtractFailureDetail(data);
                        var rawPayload = data.ValueKind == JsonValueKind.Undefined ? "" : data.GetRawText();
                        Log.Warn($"server reported download_failed for {modelName}; data: {rawPayload}");
                        progress?.Report(new ModelDownloadProgress(
                            modelName, 0, 0, Done: false, Failed: true,
                            Message: detail ?? "Download failed"));
                        completed = true;
                        break;
                }

                if (completed) break; // exit to await foreach; finally cleans up
            }
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            // User canceled — ask the server to stop the download.
            await CancelServerDownloadAsync(modelName);
            progress?.Report(new ModelDownloadProgress(
                modelName, 0, 0, Done: false, Failed: false, Message: "Cancelled"));
            throw;
        }
        finally
        {
            // sseResponse is disposed by its `using` at scope exit; only cancel
            // the linked token here so an in-flight ReadLineAsync unwinds.
            await sseCts.CancelAsync();
        }

        // The stream ended without a terminal event (server dropped the
        // connection mid-download): nothing was reported, so the caller's
        // failure path has no detail to show. Log it so the "check the app
        // log" guidance has substance. No new progress report — the return
        // contract and row-state ownership are unchanged.
        if (!completed && !success)
            Log.Warn($"SSE stream ended before a terminal download event for {modelName}");

        return success;
    }

    // Per-call time budget for the download-start POST (the shared client runs
    // with an infinite timeout — see WithTimeout).
    private static readonly TimeSpan DownloadPostTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Sends the bounded <c>POST /models</c> that starts a download and maps
    /// every outcome onto the caller's progress/result channels: a rejection
    /// reports its HTTP status and body, a fault its message/type, and an
    /// expired <paramref name="budget"/> an explicit failure naming the
    /// timeout. Internal for deterministic transport-timeout regression tests.
    ///
    /// <para>An expired budget is an internal deadline, NOT a user cancel: it
    /// must never surface as <see cref="OperationCanceledException"/>, or
    /// callers cannot tell a slow server from the user pressing Cancel. Only
    /// genuine caller cancellation (the token requested) still throws.</para>
    /// </summary>
    /// <returns><c>true</c> when the server accepted the request (2xx);
    /// <c>false</c> after the failure was reported through
    /// <paramref name="progress"/>.</returns>
    internal static async Task<bool> TryPostDownloadAsync(
        HttpClient http,
        string modelName,
        HttpContent content,
        TimeSpan budget,
        IProgress<ModelDownloadProgress>? progress,
        CancellationToken cancel)
    {
        try
        {
            using var timeout = WithTimeout(budget, cancel);
            using var resp = await http.PostAsync("/models", content, timeout.Token);
            if (resp.IsSuccessStatusCode) return true;

            var body = await resp.Content.ReadAsStringAsync(cancel);
            progress?.Report(new ModelDownloadProgress(
                modelName, 0, 0, Done: false, Failed: true,
                Message: $"Server rejected the request ({(int)resp.StatusCode}): {body}",
                HttpStatus: (int)resp.StatusCode));
            return false;
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
            // The POST budget expired with the caller's token still live —
            // an explicit failure naming the timeout, never an escaped OCE
            // that reads as "the user canceled".
            Log.Warn($"download POST for {modelName} timed out after {budget.TotalSeconds:0.#}s");
            progress?.Report(new ModelDownloadProgress(
                modelName, 0, 0, Done: false, Failed: true,
                Message: $"Timed out after {budget.TotalSeconds:0.#}s waiting for the server to accept the download"));
            return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Error(ex, "download POST threw");
            progress?.Report(new ModelDownloadProgress(
                modelName, 0, 0, Done: false, Failed: true, Message: ex.Message,
                ExceptionType: ex.GetType().Name));
            return false;
        }
    }

    /// <summary>
    /// Poll-based completion tracking for a download whose <c>/models/sse</c>
    /// stream could not be opened: the POST has already started the download,
    /// so poll the server's model list (<c>GET /models</c>) about once a second
    /// until it reports a terminal state — see
    /// <see cref="ClassifyDownloadPollStep"/>. Each fetch goes through
    /// <see cref="FetchModelsForPollAsync(CancellationToken)"/>, which keeps a failed fetch
    /// distinct from an authoritative empty list: a transient error during an
    /// accepted download backs off (bounded by
    /// <see cref="DownloadPollMaxFetchFailures"/>) instead of being read as
    /// "the model is gone". This is only the SSE path's degradation; when the
    /// stream opens, its event-driven completion semantics are unchanged.
    /// Cancellation mirrors the SSE path: the server-side download is stopped
    /// via <see cref="CancelServerDownloadAsync"/>, <c>Cancelled</c> is
    /// reported, and the cancellation propagates to the caller.
    /// </summary>
    private async Task<bool> PollDownloadToCompletionAsync(
        string modelName,
        IProgress<ModelDownloadProgress>? progress,
        CancellationToken cancel)
    {
        var everListed = false;
        var consecutiveFetchFailures = 0;
        var stopwatch = Stopwatch.StartNew();
        try
        {
            while (true)
            {
                cancel.ThrowIfCancellationRequested();
                var fetch = await FetchModelsForPollAsync(cancel);
                if (fetch.Ok) consecutiveFetchFailures = 0;
                else consecutiveFetchFailures++;

                var entry =
                    fetch.Models.FirstOrDefault(m => string.Equals(m.Id, modelName, StringComparison.OrdinalIgnoreCase))
                    ?? fetch.Models.FirstOrDefault(m => SameDownloadModel(m.Id, modelName));
                if (entry is not null) everListed = true;

                switch (ClassifyDownloadPollStep(
                    fetch.Ok, entry, everListed, consecutiveFetchFailures,
                    stopwatch.Elapsed, out var failureMessage))
                {
                    case DownloadPollStep.Succeeded:
                        progress?.Report(new ModelDownloadProgress(
                            modelName, 0, 0, Done: true, Failed: false, Message: "Download complete"));
                        return true;

                    case DownloadPollStep.Failed:
                        progress?.Report(new ModelDownloadProgress(
                            modelName, 0, 0, Done: false, Failed: true,
                            Message: failureMessage));
                        return false;

                    case DownloadPollStep.KeepWaiting:
                        // A successful fetch retries in 1s; a failed fetch
                        // retries in 1s the first time and backs off to 2s on
                        // the second consecutive failure (the third terminates).
                        var delaySeconds = fetch.Ok || consecutiveFetchFailures <= 1 ? 1 : 2;
                        await Task.Delay(TimeSpan.FromSeconds(delaySeconds), cancel);
                        break;
                }
            }
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            // User canceled — ask the server to stop the download, exactly as
            // the SSE-event path does.
            await CancelServerDownloadAsync(modelName);
            progress?.Report(new ModelDownloadProgress(
                modelName, 0, 0, Done: false, Failed: false, Message: "Cancelled"));
            throw;
        }
    }

    /// <summary>
    /// Terminal-state classification for one <c>GET /models</c> observation
    /// during the poll-based download tracking (the SSE-less fallback of
    /// <see cref="DownloadModelAsync"/>). Pure — unit-testable without a
    /// server.
    /// </summary>
    /// <param name="entry">The poll's entry for the download (matched via
    /// <see cref="SameDownloadModel"/>), or <c>null</c> when the model list
    /// does not list it.</param>
    /// <param name="success">On a terminal classification
    /// (returns <c>true</c>): whether the download completed successfully.
    /// Meaningless while the download is still in flight.</param>
    /// <returns><c>true</c> when the poll observed a terminal state — the
    /// entry listed and no longer downloading (success unless incomplete or
    /// failed), listed <c>incomplete</c>/<c>failed</c> (failure), or absent:
    /// the download never appears in the server's model list (failure).
    /// <c>false</c> while it is listed as still downloading — keep polling.</returns>
    internal static bool TryClassifyDownloadPoll(ServerModel? entry, out bool success)
    {
        if (entry is null)
        {
            success = false; // never listed — nothing to wait for
            return true;
        }
        if (entry.IsDownloading)
        {
            success = false;
            return false; // still in flight
        }
        success = !(entry.IsIncomplete || entry.IsFailed);
        return true;
    }

    /// <summary>
    /// The poll's verdict for one model-list observation during the SSE-less
    /// download tracking (see <see cref="PollDownloadToCompletionAsync"/>):
    /// keep waiting, or a terminal success/failure.
    /// </summary>
    internal enum DownloadPollStep { KeepWaiting, Succeeded, Failed }

    /// <summary>
    /// One poll fetch result: <c>Ok</c> keeps a failed fetch distinct from an
    /// authoritative (possibly empty) model list — the distinction
    /// <see cref="FetchModelsAsync"/> deliberately folds away and the reason
    /// the poll must not use it.
    /// </summary>
    internal readonly record struct ModelPollFetch(bool Ok, IReadOnlyList<ServerModel> Models);

    /// <summary>Consecutive failed model-list fetches the poll tolerates before
    /// concluding the server is lost.</summary>
    internal const int DownloadPollMaxFetchFailures = 3;

    /// <summary>How long the poll waits for the download to appear in the
    /// server's model list before concluding it never will.</summary>
    internal static readonly TimeSpan DownloadPollNeverListedWindow = TimeSpan.FromSeconds(120);

    /// <summary>
    /// Poll-local <c>GET /models</c> fetch for the download poll: unlike
    /// <see cref="FetchModelsAsync"/> it never folds a failed fetch into an
    /// empty list — <c>Ok = false</c> covers non-success status, transport
    /// errors and unparseable bodies — so one transient 503/timeout cannot
    /// end an accepted download. It also skips the request entirely when the
    /// server is not <see cref="ServerState.Running"/> (a failed fetch, not an
    /// empty answer) and performs none of the reload/preset machinery.
    ///
    /// <para>Caller cancellation propagates as
    /// <see cref="OperationCanceledException"/>; the per-call 10s budget (same
    /// pattern as <see cref="FetchModelsAsync"/>) expiring with the caller
    /// token still live is a failed fetch, never an escaped cancellation.</para>
    /// </summary>
    internal Task<ModelPollFetch> FetchModelsForPollAsync(CancellationToken cancel)
        => FetchModelsForPollAsync(TimeSpan.FromSeconds(10), cancel);

    /// <summary>
    /// <see cref="FetchModelsForPollAsync(CancellationToken)"/> with an
    /// explicit per-call budget instead of the fixed 10s, so tests can drive
    /// the expired-budget path without waiting it out.
    /// </summary>
    internal async Task<ModelPollFetch> FetchModelsForPollAsync(TimeSpan budget, CancellationToken cancel)
    {
        if (ServerStatus != ServerState.Running)
            return new ModelPollFetch(false, []);

        try
        {
            using var timeout = WithTimeout(budget, cancel);
            using var resp = await _http.GetAsync("/models", timeout.Token);
            if (resp.StatusCode != HttpStatusCode.OK)
            {
                // Only an authoritative 200 counts: a 202/206 (or any other
                // 2xx) with a parseable body is not a complete model list and
                // must not end a previously listed download.
                Log.Warn($"download-poll model fetch failed: HTTP {(int)resp.StatusCode}");
                return new ModelPollFetch(false, []);
            }
            await using var stream = await resp.Content.ReadAsStreamAsync(cancel);
            var models = await ParseModelsAsync(stream, cancel);
            return new ModelPollFetch(models is not null, models ?? []);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            throw; // caller cancellation stays authoritative
        }
        catch (Exception ex)
        {
            // Transport error, non-OK status, expired budget, or a read
            // failure — one failed observation, not the end of the download.
            Log.Warn($"download-poll model fetch failed: {ex.Message}");
            return new ModelPollFetch(false, []);
        }
    }

    /// <summary>
    /// Pure classification of one poll observation (see
    /// <see cref="PollDownloadToCompletionAsync"/>): combines the fetch outcome
    /// with the model-list entry so transient fetch failures keep the download
    /// alive while genuine terminal states end it. Terminal failure messages
    /// match the classifier's predecessors verbatim.
    /// </summary>
    /// <param name="fetchSucceeded">Whether this observation's
    /// <see cref="FetchModelsForPollAsync(CancellationToken)"/> got a valid answer.</param>
    /// <param name="entry">The poll's entry for the download (matched via
    /// <see cref="SameDownloadModel"/>), or <c>null</c> when not listed.</param>
    /// <param name="everListed">Whether any earlier observation listed it.</param>
    /// <param name="consecutiveFetchFailures">Consecutive failed fetches,
    /// including this one.</param>
    /// <param name="elapsed">Time since polling began.</param>
    /// <param name="failureMessage">On <see cref="DownloadPollStep.Failed"/>:
    /// the message to report; otherwise <c>null</c>.</param>
    internal static DownloadPollStep ClassifyDownloadPollStep(
        bool fetchSucceeded, ServerModel? entry, bool everListed,
        int consecutiveFetchFailures, TimeSpan elapsed, out string? failureMessage)
    {
        if (!fetchSucceeded)
        {
            if (consecutiveFetchFailures >= DownloadPollMaxFetchFailures)
            {
                failureMessage = "Lost contact with the server while tracking the download";
                return DownloadPollStep.Failed;
            }
            failureMessage = null;
            return DownloadPollStep.KeepWaiting;
        }

        if (entry is null)
        {
            if (everListed)
            {
                failureMessage = "The model left the server's model list before the download completed";
                return DownloadPollStep.Failed;
            }
            if (elapsed >= DownloadPollNeverListedWindow)
            {
                failureMessage = "The download never appeared in the server's model list";
                return DownloadPollStep.Failed;
            }
            failureMessage = null;
            return DownloadPollStep.KeepWaiting;
        }

        if (!TryClassifyDownloadPoll(entry, out var success))
        {
            failureMessage = null;
            return DownloadPollStep.KeepWaiting;
        }
        if (success)
        {
            failureMessage = null;
            return DownloadPollStep.Succeeded;
        }
        failureMessage = entry.IsIncomplete
            ? "The server reports the download as incomplete (partial files are kept — retry to resume)"
            : "The server reports the download as failed";
        return DownloadPollStep.Failed;
    }

    /// <summary>
    /// Watches a download the app did <b>not</b> start (e.g. triggered from the
    /// WebUI or the CLI) and reports its byte progress until it finishes. Unlike
    /// <see cref="DownloadModelAsync"/> nothing is POSTed — the download is
    /// already in flight — and cancellation only stops the watch; it never
    /// cancels the server-side download.
    /// <para>There is deliberately no idle timeout: the caller (the <c>/models</c>
    /// poller) owns the watch's lifetime and cancels it as soon as the model
    /// leaves the <c>downloading</c> state, so a quiet stream (a stalled but
    /// living download) is waited out rather than second-guessed.</para>
    /// </summary>
    /// <param name="repoName">The server model id of the download to watch —
    /// the Hugging Face repo id as the server keys it, bare
    /// (<c>ggml-org/gemma-3-4b-it-GGUF</c>) or with its quant suffix
    /// (<c>…GGUF:Q4_0</c>). Either form works: SSE events are matched on the
    /// repo part (see <see cref="SameDownloadModel"/>).</param>
    /// <param name="progress">Receives <see cref="ModelDownloadProgress"/> updates
    /// as the server streams them. May be <c>null</c>.</param>
    /// <param name="cancel">Stops the watch (does not affect the download).</param>
    /// <returns><c>true</c> if the download finished while watching;
    /// <c>false</c> if it failed, the stream ended, or the watch was canceled.</returns>
    public async Task<bool> WatchDownloadAsync(
        string repoName,
        IProgress<ModelDownloadProgress>? progress = null,
        CancellationToken cancel = default)
    {
        if (ServerStatus != ServerState.Running)
            return false;

        // Same pattern as DownloadModelAsync: the shared long-lived client, the
        // body read as it arrives, and `using` on the response so the connection
        // is released on every exit path. A dead stream degrades to "no
        // progress" — the poller keeps the row's state truthful regardless.
        try
        {
            using var sseResponse = await TryOpenSseAsync(cancel);
            if (sseResponse is null)
                return false;

            using var reader = new StreamReader(await sseResponse.Content.ReadAsStreamAsync(cancel));
            var aggregateProgress = new ModelDownloadProgressAccumulator();
            await foreach (var (evt, modelId, data) in ParseSseStreamAsync(reader, cancel))
            {
                // Match on the repo part: the SSE "model" field may or may not
                // carry the quant suffix depending on how (and by whom) the
                // download was started — an exact compare of the bare repo id
                // misses repo:quant events and leaves the row on an
                // indeterminate ring for the whole download.
                if (!SameDownloadModel(modelId, repoName))
                    continue; // another model's event ("*" broadcasts carry no progress)

                switch (evt)
                {
                    case "download_progress":
                        progress?.Report(aggregateProgress.Observe(repoName, data));
                        break;

                    case "download_finished":
                        progress?.Report(new ModelDownloadProgress(
                            repoName, 0, 0, Done: true, Failed: false, Message: "Download complete"));
                        return true;

                    case "download_failed":
                        // Same capture as DownloadModelAsync: keep the server's
                        // real error payload (logged verbatim) rather than
                        // discarding it. Row-state transitions stay with the
                        // poller — this only enriches the report.
                        var watchDetail = ExtractFailureDetail(data);
                        var watchRawPayload = data.ValueKind == JsonValueKind.Undefined ? "" : data.GetRawText();
                        Log.Warn($"server reported download_failed for {repoName}; data: {watchRawPayload}");
                        progress?.Report(new ModelDownloadProgress(
                            repoName, 0, 0, Done: false, Failed: true,
                            Message: watchDetail ?? "Download failed"));
                        return false;
                }
            }
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            // The poller canceled the watch (download completed, failed, or
            // vanished) — not an error, and the download itself is deliberately
            // left alone.
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or ObjectDisposedException)
        {
            // ObjectDisposedException covers the race where the poller cancels
            // and disposes the token source before the first GetAsync registers
            // the token.
            Log.Warn(ex, $"download watch for {repoName} ended early");
        }

        return false;
    }

    /// <summary>
    /// Asks the running llama server to load (launch) a model into memory via
    /// <c>POST /models/load</c>. In router mode, the server spawns a child
    /// process for the model.
    /// </summary>
    /// <param name="model">The model to load; <see cref="Common.IModel.ServerModelId"/>
    /// is the canonical id the server knows (the HF repo id with its
    /// <c>:&lt;quant&gt;</c> suffix, e.g. <c>ggml-org/gemma-3-4b-it-GGUF:Q4_K_M</c>) —
    /// <c>/models/load</c> requires the quant suffix, so the bare repo id won't do.</param>
    /// <param name="progress">Optional sink for the load fraction (0..1). When
    /// provided, the <c>/models/sse</c> stream is opened BEFORE the POST (a small
    /// model can finish loading in under a second — opening it after would miss
    /// the whole load) and <c>status_change</c> events are watched until the
    /// model reaches a terminal state, reporting each event's fraction. When
    /// <c>null</c>, the method is fire-and-forget: it returns as soon as the
    /// load request is accepted.</param>
    /// <param name="contextLengthTokens">Optional context size (<c>ctx_size</c>)
    /// for the spawned model process — the per-model preference chosen in the
    /// model details view. <c>null</c> lets the server use its own default. Unknown
    /// JSON fields are ignored by the server's body parser, so an older llama.cpp
    /// that predates per-model load options simply loads with its default.</param>
    /// <param name="cancel">Cancellation token.</param>
    /// <returns><c>false</c> only when the load definitely didn't happen — the
    /// POST was rejected, or the server rolled the model back to <c>unloaded</c>
    /// (a failed load). <c>true</c> means accepted; the <see cref="ModelsChanged"/>
    /// poller confirms the final <c>loaded</c> transition.</returns>
    public async Task<bool> LoadModelAsync(IModel model, IProgress<double>? progress = null, int? contextLengthTokens = null, CancellationToken cancel = default)
    {
        if (ServerStatus != ServerState.Running)
            return false;

        var modelId = model.ServerModelId;

        // Open the SSE stream before the POST when progress is wanted. If it
        // can't be opened (older server without /models/sse), degrade to
        // fire-and-forget — the /models poller still reconciles the state.
        using var sseResponse = progress is null ? null : await TryOpenSseAsync(cancel);
        using var reader = sseResponse is null
            ? null
            : new StreamReader(await sseResponse.Content.ReadAsStreamAsync(cancel));

        try
        {
            Log.Info($"loading model {modelId}" +
                (contextLengthTokens is { } ctx ? $" (ctx_size={ctx})" : ""));
            var payload = contextLengthTokens is { } ctxSize
                ? BuildModelRequestBody(modelId, ctxSize)
                : BuildModelRequestBody(modelId);
            using var content = new StringContent(payload, Encoding.UTF8, "application/json");
            using var budget = WithTimeout(TimeSpan.FromSeconds(30), cancel);
            using var resp = await _http.PostAsync("/models/load", content, budget.Token);
            if (!resp.IsSuccessStatusCode)
            {
                Log.Warn($"server rejected model load ({(int)resp.StatusCode})");
                return false;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Error(ex, "model load request threw");
            return false;
        }

        if (reader is null || progress is null)
            return true; // accepted; the poller takes it from here

        // Watch status_change events until the model reaches a terminal state.
        // The timeout only guards against a server that never sends one (a hung
        // child process): the request WAS accepted, so a timeout still returns
        // true and leaves the state to the poller.
        using var watchCts = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        watchCts.CancelAfter(LoadWatchTimeout);
        var watchState = new LoadWatchState();
        try
        {
            await foreach (var (evt, evtModel, data) in ParseSseStreamAsync(reader, watchCts.Token))
            {
                if (evt != "status_change" ||
                    !string.Equals(evtModel, modelId, StringComparison.OrdinalIgnoreCase))
                    continue; // another model's event

                var (status, fraction) = ParseStatusChange(data);
                switch (watchState.Observe(status))
                {
                    case LoadWatchAction.Loading:
                        progress.Report(fraction);
                        break;
                    case LoadWatchAction.Loaded:
                        progress.Report(1.0);
                        return true;
                    case LoadWatchAction.Failed:
                        // A rollback AFTER this attempt reported loading means
                        // the child died while mapping the weights. An unloaded
                        // notification already queued when the pre-POST SSE
                        // stream opened is not evidence about this attempt.
                        Log.Warn($"load of {modelId} rolled back to unloaded");
                        return false;
                    case LoadWatchAction.Ignore when status == "unloaded":
                        Log.Debug($"ignoring pre-load unloaded status for {modelId}");
                        break;
                }
            }
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
            Log.Warn($"timed out waiting for load events for {modelId}");
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or ObjectDisposedException)
        {
            // The server died mid-load: its SSE stream broke, so the load
            // definitely didn't complete — report failure so the caller drops
            // the row back to the play glyph instead of spinning forever.
            Log.Warn(ex, $"load watch for {modelId} broke (server died?)");
            return false;
        }

        return true;
    }

    // How long the load-progress SSE watch waits for a terminal status_change
    // before deferring to the /models poller. Generous because mapping a very
    // large model from a slow disk can take minutes.
    private static readonly TimeSpan LoadWatchTimeout = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Opens the <c>/models/sse</c> event stream for progress watching.
    /// Returns <c>null</c> (and logs) when the stream can't be opened — the
    /// caller then degrades to poller-only state tracking.
    /// </summary>
    private Task<HttpResponseMessage?> TryOpenSseAsync(CancellationToken cancel)
        => OpenSseWithHeaderTimeoutAsync(_http, SseOpenHeaderTimeout, cancel);

    // Only connection + response headers are bounded. Once headers arrive,
    // ResponseHeadersRead hands back an SSE stream whose lifetime is controlled
    // by the caller, not this timer (large model loads can legitimately run for
    // minutes). A stalled header wait must not prevent the load POST from ever
    // being sent: returning null selects the existing poller-only path.
    private static readonly TimeSpan SseOpenHeaderTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Opens an SSE response with a deadline that ends at response headers.
    /// Internal for deterministic transport-timeout regression tests.
    /// </summary>
    internal static async Task<HttpResponseMessage?> OpenSseWithHeaderTimeoutAsync(
        HttpClient http, TimeSpan headerTimeout, CancellationToken cancel)
    {
        using var budget = WithTimeout(headerTimeout, cancel);
        try
        {
            var resp = await http.GetAsync(
                "/models/sse", HttpCompletionOption.ResponseHeadersRead, budget.Token);
            if (resp.IsSuccessStatusCode) return resp;

            Log.Warn($"SSE stream rejected ({(int)resp.StatusCode}); progress falls back to the poller");
            resp.Dispose();
            return null;
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
            Log.Warn("SSE stream headers timed out; progress falls back to the poller");
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warn(ex, "SSE stream unavailable; progress falls back to the poller");
            return null;
        }
    }

    /// <summary>
    /// Asks the running llama server to unload a model from memory via
    /// <c>POST /models/unload</c>. In router mode, the server stops the model's
    /// child process; this returns once the unload request is accepted. Track
    /// the transition via the <see cref="ModelsChanged"/> poller, which reports the
    /// server's <see cref="ServerModel.Status"/> field flipping from <c>loaded</c>
    /// to <c>unloaded</c>.
    /// </summary>
    /// <param name="model">The model to unload; <see cref="Common.IModel.ServerModelId"/>
    /// is the canonical id the server knows.</param>
    /// <param name="cancel">Cancellation token.</param>
    /// <returns><c>true</c> if the server accepted the unload request.</returns>
    public async Task<bool> UnloadModelAsync(IModel model, CancellationToken cancel = default)
    {
        if (ServerStatus != ServerState.Running)
            return false;

        try
        {
            Log.Info($"unloading model {model.ServerModelId}");

            var payload = BuildModelRequestBody(model.ServerModelId);
            using var content = new StringContent(payload, Encoding.UTF8, "application/json");
            using var budget = WithTimeout(TimeSpan.FromSeconds(30), cancel);
            using var resp = await _http.PostAsync("/models/unload", content, budget.Token);
            if (!resp.IsSuccessStatusCode)
                Log.Warn($"server rejected model unload ({(int)resp.StatusCode})");
            
            return resp.IsSuccessStatusCode;
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
            // The 30s per-call budget expired while the caller's token stayed
            // live: an internal deadline, surfaced as this request's failure —
            // never as an OperationCanceledException a caller would read as
            // "the user canceled".
            Log.Warn($"model unload request timed out for {model.ServerModelId}");
            return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Error(ex, "model unload request threw");
            return false;
        }
    }

    // ---- Model listing (GET /models) ----

    /// <summary>
    /// Asks the running llama server to remove a model from its cache via
    /// <c>DELETE /models?model={name}</c> (the model name is passed as a query
    /// param, not in the path — only cached, non-preset models can be deleted).
    /// The server deletes the on-disk GGUF and drops it from the model list;
    /// the <see cref="ModelsChanged"/> poller will surface the removal on its
    /// next tick (the server also emits a <c>model_remove</c> SSE event).
    /// Returns <c>false</c> (without throwing) when the server isn't running or
    /// rejects the request.
    /// </summary>
    /// <param name="model">The model to delete; <see cref="Common.IModel.ServerModelId"/>
    /// is the canonical id the server knows.</param>
    /// <param name="cancel">Cancellation token.</param>
    /// <returns><c>true</c> if the server accepted the delete request.</returns>
    public async Task<bool> DeleteModelAsync(IModel model, CancellationToken cancel = default)
    {
        if (ServerStatus != ServerState.Running)
            return false;

        try
        {
            Log.Info($"deleting model {model.ServerModelId}");
            var url = $"/models?model={Uri.EscapeDataString(model.ServerModelId)}";
            using var budget = WithTimeout(TimeSpan.FromSeconds(30), cancel);
            using var resp = await _http.DeleteAsync(url, budget.Token);
            if (!resp.IsSuccessStatusCode)
            {
                // Best-effort: the refusal body names the reason (e.g. "not
                // removable (not from cache)") — carry it into the log.
                string? body = null;
                try { body = await resp.Content.ReadAsStringAsync(budget.Token); }
                catch { /* the status code alone still identifies the refusal */ }
                Log.Warn(string.IsNullOrWhiteSpace(body)
                    ? $"server rejected model delete ({(int)resp.StatusCode})"
                    : $"server rejected model delete ({(int)resp.StatusCode}): {body.Trim()}");
            }
            return resp.IsSuccessStatusCode;
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
            // The 30s per-call budget expired while the caller's token stayed
            // live: an internal deadline, surfaced as this request's failure —
            // never as an OperationCanceledException a caller would read as
            // "the user canceled".
            Log.Warn($"model delete request timed out for {model.ServerModelId}");
            return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Error(ex, "model delete request threw");
            return false;
        }
    }

    /// <summary>
    /// <see cref="DeleteModelAsync(IModel, CancellationToken)"/> bound to the
    /// server identity the delete flow verified against: the
    /// <see cref="ServerIdentityRevision"/> the verification captured. A
    /// stop, crash or replacement racing the verification advances the
    /// epoch, and the DELETE would otherwise land against a server that
    /// never confirmed the model as its own removable entry. A zero revision
    /// skips the binding (callers that verify nothing). Returns
    /// <c>false</c> without touching the server when the identity moved.
    /// </summary>
    public Task<bool> DeleteModelAsync(
        IModel model, long expectedIdentityRevision, CancellationToken cancel = default)
    {
        // The dispatch is bound to the identity that answered the
        // verification: the revision must still be the live one AND the
        // server still the app-managed one the verification confirmed — a
        // stop, crash or replacement in between means this DELETE would land
        // against a server that never confirmed the model as its own
        // removable entry.
        if (expectedIdentityRevision != 0 &&
            (ServerIdentityRevision != expectedIdentityRevision || !IsAppManagedServerRunning()))
        {
            Log.Warn("server identity changed before delete");
            return Task.FromResult(false);
        }
        return DeleteModelAsync(model, cancel);
    }

    /// <summary>
    /// The server-identity epoch: advanced on every stop, adoption and
    /// retirement of the managed server. A delete flow captures it when its
    /// verification succeeds and binds the DELETE to it (see
    /// <see cref="DeleteModelAsync(IModel, long, CancellationToken)"/>), so a
    /// server swapped under the flow cannot be DELETEd against.
    /// </summary>
    public long ServerIdentityRevision
    {
        get { lock (_tailGate) return _serverIdentityRevision; }
    }

    /// <summary>
    /// A model the running llama server knows about (router <c>/models</c> list):
    /// its canonical <see cref="Id"/> (<c>repo:quant</c>), on-disk <see cref="Path"/>,
    /// load <see cref="Status"/> (<c>loaded</c>/<c>unloaded</c>), and the
    /// <see cref="SupportsImage"/> flag derived from
    /// <c>architecture.input_modalities</c>.
    /// </summary>
    public sealed record ServerModel
    {
        /// <summary>Server model id, e.g. <c>ggml-org/gemma-3-4b-it-GGUF:Q4_K_M</c>.</summary>
        public string Id { get; init; } = "";
        /// <summary>Absolute path to the GGUF on disk, when known.</summary>
        public string? Path { get; init; }
        /// <summary>Load state reported by the server: <c>unloaded</c>, <c>downloading</c>, <c>incomplete</c>, <c>loading</c>, <c>loaded</c>, or <c>sleeping</c>.</summary>
        public string Status { get; init; } = "";
        /// <summary>True when <see cref="Status"/> is <c>loaded</c> (model resident in a child process)
        /// or <c>sleeping</c> (freed after the idle timeout but still the active model — it wakes
        /// transparently on the next request, so for every caller it counts as loaded).</summary>
        public bool IsLoaded =>
            string.Equals(Status, "loaded", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(Status, "sleeping", StringComparison.OrdinalIgnoreCase);
        /// <summary>True when <see cref="Status"/> is <c>sleeping</c>: the server freed the model's
        /// memory after <c>--sleep-idle-seconds</c> of idleness; the next request wakes it.</summary>
        public bool IsSleeping => string.Equals(Status, "sleeping", StringComparison.OrdinalIgnoreCase);
        /// <summary>True when <see cref="Status"/> is <c>loading</c> (load in progress: child process spawning / weights mmapping).</summary>
        public bool IsLoading => string.Equals(Status, "loading", StringComparison.OrdinalIgnoreCase);
        /// <summary>True when <see cref="Status"/> is <c>downloading</c> (the server is fetching the
        /// model's files; the model is id'd by its bare repo until the download completes and the
        /// quant is resolved).</summary>
        public bool IsDownloading => string.Equals(Status, "downloading", StringComparison.OrdinalIgnoreCase);
        /// <summary>True when an interrupted download has partial files but no
        /// runnable model. Posting the same id to <c>/models</c> resumes it;
        /// <c>POST /models/load</c> must not be offered for this state.</summary>
        public bool IsIncomplete => string.Equals(Status, "incomplete", StringComparison.OrdinalIgnoreCase);
        /// <summary>True when the server reports the last load attempt as failed —
        /// the model process crashed or refused the model. Distinct from
        /// <see cref="Status"/> (which is <c>unloaded</c> again): without this a
        /// failed load is indistinguishable from a never-started one.</summary>
        public bool IsFailed { get; init; }
        /// <summary>The failed child process's exit code, when the server reports
        /// one (see <see cref="IsFailed"/>).</summary>
        public long? LoadExitCode { get; init; }
        /// <summary>True when <c>architecture.input_modalities</c> contains <c>image</c>.</summary>
        public bool SupportsImage { get; init; }
        /// <summary>All declared input modalities (e.g. <c>text</c>, <c>image</c>).</summary>
        public IReadOnlyList<string> InputModalities { get; init; } = [];
        /// <summary>Where the server found the model, e.g. <c>cache</c>.</summary>
        public string? Source { get; init; }
        /// <summary>Whether the server allows removing this model.</summary>
        public bool CanRemove { get; init; }
    }

    /// <summary>
    /// Fetches the server's model list (<c>GET /models</c>) — the authoritative
    /// set of locally available (cached) models, with each model's load state and
    /// architecture (vision capability). Returns an empty list when the server
    /// isn't running or the request fails — see <see cref="FetchModelsAsync"/>
    /// for the failure-vs-empty distinction the supervisor's liveness logic
    /// needs but callers don't.
    /// </summary>
    public async Task<IReadOnlyList<ServerModel>> GetModelsAsync(CancellationToken cancel = default)
        => await FetchModelsAsync(reload: false, cancel) ?? [];

    /// <summary>
    /// <see cref="GetModelsAsync"/> with the failure-vs-empty distinction kept
    /// visible: <c>null</c> means no fresh answer exists — the server isn't
    /// running, the request failed, or the body was unparseable — and nothing
    /// may be concluded from it; a list, possibly empty, is a valid answer
    /// from a living server. Callers whose next step must not run on a failed
    /// discovery (the delete flow's restart gate) use this instead of the
    /// empty-list-on-anything contract.
    /// </summary>
    public async Task<IReadOnlyList<ServerModel>?> TryGetModelsAsync(CancellationToken cancel = default)
    {
        if (ServerStatus != ServerState.Running)
            return null;
        return await FetchModelsAsync(reload: false, cancel);
    }

    /// <summary>
    /// <see cref="GetModelsAsync"/>, but first tells the router to rescan its
    /// model sources — the HF cache and the <c>--models-dir</c> local-models
    /// folder. Older servers only rescan when asked (<c>GET /models?reload=1</c>);
    /// newer ones rescan on every fetch, where the parameter is simply ignored.
    /// This is what makes a freshly imported file (<see cref="ImportLocalModel"/>)
    /// loadable without restarting the server.
    /// </summary>
    public async Task<IReadOnlyList<ServerModel>> RefreshModelsAsync(CancellationToken cancel = default)
        => await FetchModelsAsync(reload: true, cancel) ?? [];

    /// <summary>
    /// One <c>GET /models</c> round-trip with the failure-vs-empty distinction
    /// the supervisor's death detection needs: <c>null</c> means the fetch
    /// FAILED (request error, non-success status, or an unparseable body — e.g.
    /// a proxy error page or a zombie listener), while a list — possibly empty —
    /// is a valid answer from a living server. Not running is not a failure:
    /// callers get a valid empty list. Public callers keep the non-throwing
    /// empty-list-on-anything contract via <see cref="GetModelsAsync"/>.
    ///
    /// <para>A failed <c>reload</c> fetch additionally gets the one-shot
    /// preset-rejection recovery (see
    /// <see cref="TryRecoverFromReloadRejectionAsync"/>): the reload endpoint
    /// is what re-reads the preset file, so its failure is where a rejected
    /// <c>models.user.ini</c> option surfaces. Its identity is retained until
    /// recovery finishes, so supervisor retirement cannot erase the evidence.
    /// Ordinary <c>reload: false</c> polling — the supervisor's liveness tick —
    /// neither retains an identity nor triggers recovery; caller cancellation
    /// never triggers recovery either.</para>
    ///
    /// <para>A SUCCESSFUL <c>reload</c> is an acceptance like any other: the
    /// router re-read the preset file and took it, so on a preset-consuming
    /// server the staged generation captured for this fetch is published —
    /// including after an earlier failed reload, whose staged revision is
    /// exactly what this fetch's re-read accepted. The guarded publish commits
    /// only the captured revision (see
    /// <see cref="PublishOverrides(long, long)"/>), never a newer one a racing write
    /// staged mid-request.</para>
    /// </summary>
    private async Task<IReadOnlyList<ServerModel>?> FetchModelsAsync(bool reload, CancellationToken cancel)
    {
        if (ServerStatus != ServerState.Running)
            return [];

        // Baseline before the request, so only a rejection THIS fetch provokes
        // can trigger recovery (same rule as ReloadModelPresetsAsync). The
        // staged override generation is captured for the same reason: a
        // recovery may only suspend the exact revision the on-disk preset
        // file carries — and an accepted reload publishes exactly that
        // revision. The identity revision and preset capability are captured
        // together, exactly like ReloadModelPresetsAsync: the guarded publish
        // refuses an acceptance that straddled a true identity change (see
        // PublishOverrides(long, long)).
        ServerOutputTail? tail = null;
        var baseline = 0L;
        var writtenGeneration = Interlocked.Read(ref _writtenOverridesGeneration);
        var usesPresets = false;
        var identityRevision = 0L;
        if (reload)
        {
            var captured = BeginPresetReload();
            tail = captured.Tail;
            usesPresets = captured.UsesPresets;
            identityRevision = captured.Revision;
            baseline = captured.Baseline;
        }

        try
        {
            using var budget = WithTimeout(TimeSpan.FromSeconds(10), cancel);
            using var resp = await _http.GetAsync(reload ? "/models?reload=1" : "/models", budget.Token);
            resp.EnsureSuccessStatusCode();
            await using var stream = await resp.Content.ReadAsStreamAsync(cancel);
            var models = await ParseModelsAsync(stream, cancel);
            if (reload && models is not null && usesPresets)
            {
                // The reload re-read the preset file and took it: the staged
                // revision becomes the accepted configuration — same rule as
                // ReloadModelPresetsAsync's publish (an adopted server and a
                // failed parse are deliberately excluded). The guarded publish
                // also refuses a stop/adoption/retirement that raced this
                // response — a retired identity's acceptance is never claimed.
                PublishOverrides(writtenGeneration, identityRevision);
            }
            return models;
        }
        catch
        {
            // Failed fetch — deliberately distinct from an empty model list.
            // Only an explicit reload may recover, and never on caller
            // cancellation.
            if (reload && !cancel.IsCancellationRequested)
                await TryRecoverFromReloadRejectionAsync(
                    tail, baseline, writtenGeneration, cancel);
            return null;
        }
        finally
        {
            if (reload) EndPresetReload(identityRevision);
        }
    }

    /// <summary>
    /// Parses a <c>GET /models</c> body into a snapshot. <c>null</c> means the
    /// body was not a valid models response (malformed JSON, or no
    /// <c>data</c> array) — an error, deliberately distinct from a valid
    /// response with an empty <c>data</c> array (genuinely no models). Internal
    /// for tests.
    /// </summary>
    internal static async Task<IReadOnlyList<ServerModel>?> ParseModelsAsync(Stream body, CancellationToken cancel = default)
    {
        try
        {
            var dto = await JsonSerializer.DeserializeAsync(body, LlamaJsonContext.Default.ModelsResponseDto, cancellationToken: cancel);
            return dto?.Data is { } data ? data.Select(Map).ToList() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static ServerModel Map(ServerModelDto d) => new()
    {
        Id = d.Id ?? "",
        Path = d.Path,
        Status = d.Status?.Value ?? "",
        IsFailed = d.Status?.Failed ?? false,
        LoadExitCode = d.Status?.ExitCode,
        SupportsImage = d.Architecture?.InputModalities != null
            && d.Architecture.InputModalities.Contains("image", StringComparer.OrdinalIgnoreCase),
        InputModalities = (IReadOnlyList<string>?)d.Architecture?.InputModalities ?? [],
        Source = d.Source,
        CanRemove = d.CanRemove,
    };

    // ---- Chat completion (POST /v1/chat/completions, SSE) ----

    /// <summary>
    /// The model the spotlight overlay should prompt: the first server-reported
    /// <c>loaded</c> model, or <c>null</c> when none is resident (the overlay
    /// shows its disabled hint in that case). Cached from the latest poller
    /// snapshot, so a hotkey press doesn't block on <c>GET /models</c>.
    /// </summary>
    private IReadOnlyList<ServerModel> _lastModelsSnapshot = [];

    /// <summary>Latest known loaded model id, or <c>null</c> when none is loaded.</summary>
    public string? LoadedModelId => (from m in _lastModelsSnapshot where m.IsLoaded select m.Id).FirstOrDefault();

    /// <summary>
    /// True when the loaded model accepts image input (per the poller's
    /// latest snapshot) — the gate for attaching a shared image in the chat.
    /// False while a text-only model is loaded; the share waits for the user
    /// to load an image-capable model.
    /// </summary>
    public bool LoadedModelSupportsImages =>
        (from m in _lastModelsSnapshot where m.IsLoaded select m.SupportsImage).FirstOrDefault();

    /// <summary>
    /// The most recent <c>GET /models</c> snapshot (refreshed by the 1s poller
    /// while the server runs). Lets detail views read per-model metadata (e.g.
    /// the on-disk <see cref="ServerModel.Path"/>) without an extra HTTP round
    /// trip; may be empty or one poll cycle stale.
    /// </summary>
    public IReadOnlyList<ServerModel> LastModelsSnapshot => _lastModelsSnapshot;

    /// <summary>Enrolled-folder scan's id → file map (the last
    /// <c>WriteContextPresetsIniAsync</c> run). See
    /// <see cref="FindModelFilePath(string)"/>.</summary>
    private volatile IReadOnlyDictionary<string, string> _enrolledModelPaths =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Best-effort "where is this model's file on disk" for the rows' reveal
    /// action. The server's <c>/models</c> <c>path</c> is not reliably
    /// populated, so this resolves locally, in order: the enrolled-folder scan
    /// map (that scan already walked the trees — and covers stem ids and
    /// shards the cache layouts don't), the cache/managed flat layouts
    /// <see cref="ModelFileLocator"/> probes — the configured
    /// <see cref="CacheDirectory"/> first, then the machine's default roots —
    /// and the managed models dir's direct <c>{id}.gguf</c> (Open-With
    /// imports). Null when nothing on disk matches — the row then simply
    /// hides its reveal button.
    /// </summary>
    public string? FindModelFilePath(string serverModelId)
    {
        // The configured cache directory is the authority for where downloads
        // land: probe it before the machine's default roots, deduplicated
        // case-insensitively (a custom cache often is one of the defaults).
        var roots = new List<string>();
        void Add(string? root)
        {
            if (!string.IsNullOrWhiteSpace(root) &&
                !roots.Contains(root, StringComparer.OrdinalIgnoreCase))
                roots.Add(root);
        }
        Add(CacheDirectory);
        foreach (var root in ModelFileLocator.DefaultCacheRoots()) Add(root);

        return FindModelFilePath(serverModelId, _enrolledModelPaths, roots, ManagedModelsDir);
    }

    /// <summary>
    /// <see cref="FindModelFilePath(string)"/> with its sources injectable —
    /// internal so tests can drive it against temp directories. Ids come from
    /// remote payloads, so every disk probe is containment-checked.
    /// </summary>
    internal static string? FindModelFilePath(
        string serverModelId,
        IReadOnlyDictionary<string, string> enrolledPaths,
        IReadOnlyList<string> cacheRoots,
        string managedDir)
    {
        if (string.IsNullOrWhiteSpace(serverModelId)) return null;

        // 1. Enrolled folders: the scanner's own id (stem) → path map.
        if (enrolledPaths.TryGetValue(serverModelId, out var enrolledPath) &&
            File.Exists(enrolledPath))
            return enrolledPath;

        // 2. HF-cache / managed flat layouts (owner/repo:quant ids).
        if (ModelFileLocator.TryFind(serverModelId, cacheRoots) is { PrimaryFilePath: { } located })
            return located;

        // 3. Open-With imports land as {id}.gguf in the managed models dir —
        //    or as a directory ({id}/model.gguf) for multi-file imports. The
        //    directory-style pick must carry real GGUF content (an import
        //    fixture's 2-byte "model.gguf" must not make a zombie
        //    resolvable) and the main file wins over sidecars.
        if (ModelFileLocator.IsSafeModelId(serverModelId))
        {
            var direct = Path.Combine(managedDir, serverModelId + ".gguf");
            if (ModelFileLocator.IsUnder(managedDir, direct) && File.Exists(direct))
                return direct;

            var folder = Path.Combine(managedDir, serverModelId);
            if (ModelFileLocator.IsUnder(managedDir, folder) && Directory.Exists(folder))
            {
                foreach (var file in Directory
                             .EnumerateFiles(folder, "*.gguf", SearchOption.AllDirectories)
                             .OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
                {
                    if (Common.GgufFile.HasGgufMagic(file) &&
                        !LocalModelImport.IsMmprojPath(file))
                        return file;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Decides how (or whether) a server-listed model can be deleted. Pure —
    /// the row's server truth plus local facts about where its file lives,
    /// injectable for tests. Order matters: the ownership vetoes first (an
    /// enrolled file or a user override section is the user's, whatever the
    /// server's <c>can_remove</c> says), then the server's own verdict, then
    /// the file's home — given by the server-reported <c>source</c> — picks
    /// the deletion path.
    /// </summary>
    /// <param name="canRemove">The server's <c>can_remove</c> verdict.</param>
    /// <param name="source">The server-reported source (<c>cache</c>,
    /// <c>preset</c>, <c>models_dir</c>, …).</param>
    /// <param name="resolvedPath">The model's on-disk file, when resolvable.</param>
    /// <param name="isEnrolled">Whether the id comes from an enrolled folder.</param>
    /// <param name="hasUserOverrideSection">Whether the user wrote an override
    /// section for this id.</param>
    /// <param name="cacheRoots">The cache roots a downloaded model may live under.</param>
    /// <param name="managedDir">The app-owned managed models dir.</param>
    /// <param name="appManagedServer">Whether the server the delete would run
    /// against is the app's own — the prune-and-restart flow restarts it, and
    /// the app never restarts a server it did not launch; and only an
    /// app-launched server's models-dir entries are the app's to remove
    /// directly.</param>
    internal static ModelDeleteKind ClassifyModelDelete(
        bool canRemove,
        string? source,
        string? resolvedPath,
        bool isEnrolled,
        bool hasUserOverrideSection,
        IReadOnlyList<string> cacheRoots,
        string managedDir,
        bool appManagedServer)
    {
        // Ownership vetoes first: an enrolled file or a user override section
        // is the user's — never deleted, even where the server would allow it.
        if (isEnrolled || hasUserOverrideSection) return ModelDeleteKind.NotDeletable;

        // The server's own verdict: DELETE /models removes exactly the models
        // it reports as cache-sourced. (can_remove with a non-cache source is
        // a spawned preset entry — its file is not the router's to delete.)
        if (canRemove && (string.IsNullOrEmpty(source) ||
            string.Equals(source, "cache", StringComparison.OrdinalIgnoreCase)))
            return ModelDeleteKind.ServerCache;

        if (string.IsNullOrWhiteSpace(resolvedPath)) return ModelDeleteKind.NotDeletable;

        // A models-dir import goes as a direct file delete — but only against
        // a server the app itself launched and only when the file really sits
        // in the app-owned managed dir: an adopted server's models-dir entries
        // are its own, whatever file the row happens to resolve to. Strict
        // ownership (see IsOwnedManagedEntry): the managed root itself and
        // anything reached through a junction are never the app's entries.
        if (string.Equals(source, "models_dir", StringComparison.OrdinalIgnoreCase))
            return appManagedServer && IsOwnedManagedEntry(managedDir, resolvedPath)
                ? ModelDeleteKind.ManagedLocal
                : ModelDeleteKind.NotDeletable;

        // A preset-masked cache entry (the merge relabeled a cached model):
        // deletable through the prune-and-restart flow only when the app owns
        // the server (that flow restarts it) and the file sits in a cache root
        // the app manages.
        if (string.Equals(source, "preset", StringComparison.OrdinalIgnoreCase))
        {
            if (!appManagedServer) return ModelDeleteKind.NotDeletable;
            return cacheRoots.Any(r => !string.IsNullOrWhiteSpace(r) &&
                    ModelFileLocator.IsUnder(r, resolvedPath))
                ? ModelDeleteKind.CacheWithPreset
                : ModelDeleteKind.NotDeletable;
        }

        return ModelDeleteKind.NotDeletable;
    }

    /// <summary>
    /// Classifies a server-listed model for the rows' delete affordance. The
    /// router reports <c>can_remove</c> only for cache-sourced models, but the
    /// models-preset merge overwrites a cached model's source to
    /// <c>preset</c> — so a model the router refuses to delete may still be a
    /// cache file this app owns and can delete through the prune-and-restart
    /// flow. Enrolled files and models with a user override section are never
    /// deleted.
    /// </summary>
    public ModelDeleteKind GetModelDeleteKind(ServerModel sm)
        => GetModelDeleteKind(sm.Id, sm.CanRemove, sm.Source, sm.Path);

    /// <summary>
    /// <see cref="GetModelDeleteKind(ServerModel)"/> with the row's server
    /// facts passed in — the delete flow re-classifies from the row's own
    /// <c>can_remove</c>/<c>source</c>, whose flags may have moved under the
    /// live row since it was built.
    /// </summary>
    public ModelDeleteKind GetModelDeleteKind(
        string serverModelId, bool canRemove, string? source, string? reportedPath)
    {
        if (string.IsNullOrWhiteSpace(serverModelId)) return ModelDeleteKind.NotDeletable;

        var isEnrolled = _enrolledModelPaths.ContainsKey(serverModelId);
        var hasUserOverride = _overrides.HasActiveSection(serverModelId);
        // A model we must not touch resolves to no path at all — the
        // classification then lands on NotDeletable whatever the roots say.
        var path = (isEnrolled || hasUserOverride) ? null : (reportedPath ?? FindModelFilePath(serverModelId));

        var roots = new List<string>();
        if (!string.IsNullOrWhiteSpace(CacheDirectory)) roots.Add(CacheDirectory);
        roots.AddRange(ModelFileLocator.DefaultCacheRoots());
        var appManagedServer = IsAppManagedServerRunning();
        var kind = ClassifyModelDelete(canRemove, source, path, isEnrolled, hasUserOverride,
            roots, ManagedModelsDir, appManagedServer);
        // The classification must agree with what the managed delete would
        // actually act on (see IsOwnedManagedModelPath): a models-dir report
        // naming no owned entry of this id's import unit — the {id} directory
        // itself, a stale path whose entry is gone while a sibling replacement
        // remains, an arbitrary existing file — is refused by
        // DeleteManagedModelFile, so the row must not offer a doomed Delete.
        if (kind == ModelDeleteKind.ManagedLocal &&
            !IsOwnedManagedModelPath(ManagedModelsDir, serverModelId, path!))
            kind = ModelDeleteKind.NotDeletable;
        // The pathless ghost's route: an import fixture whose files are no
        // real GGUF resolves to nothing (see FindModelFilePath) and so misses
        // the models-dir rule above entirely — yet its id-shaped artifact IS
        // the row's source, and removing it is the only way the row stops
        // coming back on every rescan. An id the ownership vetoes above made
        // pathless (enrolled / user override) keeps its veto here.
        if (kind == ModelDeleteKind.NotDeletable && string.IsNullOrWhiteSpace(path) &&
            !isEnrolled && !hasUserOverride &&
            string.Equals(source, "models_dir", StringComparison.OrdinalIgnoreCase) &&
            appManagedServer && HasManagedModelArtifact(serverModelId, ManagedModelsDir))
            kind = ModelDeleteKind.ManagedLocal;
        // The CacheWithPreset flow restarts the server to rebuild the router's
        // source map — a restart would unload every other loaded model and
        // orphan their downloads. While anything else is busy the row is
        // simply not deletable; it turns deletable again on a later sync.
        return kind == ModelDeleteKind.CacheWithPreset && IsServerBusyForDelete(serverModelId)
            ? ModelDeleteKind.NotDeletable
            : kind;
    }

    /// <summary>
    /// Whether the server currently has work the delete flows must not
    /// disturb: any model other than <paramref name="serverModelId"/> is
    /// loaded, loading or downloading in the latest snapshot. This is the
    /// gate on the <see cref="ModelDeleteKind.CacheWithPreset"/>
    /// prune-and-restart flow — its restart would unload the unrelated model
    /// and orphan its download.
    /// </summary>
    public bool IsServerBusyForDelete(string serverModelId) =>
        LastModelsSnapshot.Any(m =>
            !string.Equals(m.Id, serverModelId, StringComparison.OrdinalIgnoreCase) &&
            (m.IsLoaded || m.IsLoading || m.IsDownloading));

    /// <summary>
    /// The verdict <see cref="IsModelRemovableAsync"/> returns, with the
    /// server identity the verdict was observed under: the
    /// <see cref="ServerIdentityRevision"/> captured before the verification's
    /// first request. The delete dispatch binds to that revision (see
    /// <see cref="DeleteModelAsync(IModel, long, CancellationToken)"/>), so
    /// the DELETE is only ever sent to the server that answered the
    /// verification.
    /// </summary>
    public sealed record ModelRemovalCheck(bool Removable, long IdentityRevision);

    /// <summary>
    /// Re-verifies, against a fresh <c>GET /models</c>, that the router still
    /// reports <paramref name="serverModelId"/> as its own removable cache
    /// entry — the ownership/identity check a delete flow runs right before
    /// it sends <c>DELETE /models</c>. A restart in between can have adopted a
    /// replacement server (or any <c>/health</c> responder) whose verdict on
    /// the model differs from the one the flow planned against, so the
    /// restart's success alone proves nothing: only an entry the current
    /// app-managed server lists with <c>can_remove=true</c> — and only while
    /// it is idle: a loaded, loading or downloading model is never deleted
    /// under its driver's feet — may be DELETEd.
    /// </summary>
    public async Task<ModelRemovalCheck> IsModelRemovableAsync(string serverModelId, CancellationToken cancel = default)
    {
        // The identity is captured BEFORE the first request and carried with
        // the verdict: the DELETE dispatch binds to exactly the server whose
        // answers this verification read (see ModelRemovalCheck), so a
        // replacement arriving mid-verification can never lend its revision
        // to an old response.
        var revision = ServerIdentityRevision;

        // One GET is not enough right after a restart: the router may not
        // have discovered its models yet (the startup path itself retries an
        // empty /models), and "not listed yet" must never be mistaken for
        // "not removable". Poll for up to 5s under a TOTAL deadline — not a
        // per-request budget — so slow or failing requests cannot stretch the
        // verification past the limit the flow advertises. A failed fetch is
        // no answer at all (TryGetModelsAsync folds it to null): it neither
        // concludes "removable" nor "not removable" — only a fresh successful
        // list that still reports the target does.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        for (;;)
        {
            var models = await TryGetModelsAsync(deadline.Token);
            if (models is not null)
            {
                var found = models.FirstOrDefault(m =>
                    string.Equals(m.Id, serverModelId, StringComparison.OrdinalIgnoreCase));
                if (found is not null)
                    return new ModelRemovalCheck(
                        found is { CanRemove: true } &&
                        !found.IsLoaded && !found.IsLoading && !found.IsDownloading &&
                        IsAppManagedServerRunning() &&
                        ServerIdentityRevision == revision,
                        revision);
            }
            if (deadline.IsCancellationRequested) return new(false, revision);
            try { await Task.Delay(500, deadline.Token); }
            catch (OperationCanceledException) { return new(false, revision); }
        }
    }

    /// <summary>
    /// Whether the server the delete would run against is the app's own: the
    /// prune-and-restart flow (see <see cref="ModelDeleteKind.CacheWithPreset"/>)
    /// restarts it to rebuild the router's source map — only ever done to a
    /// server the app launched (an external server's launch flags are the
    /// user's own).
    /// </summary>
    public bool IsAppManagedServerRunning() =>
        IdentityProcessAlive(out _) == true || ReadLiveManagedPid(PidFilePath) is not null;

    /// <summary>
    /// Bumped whenever the local facts delete eligibility derives from move —
    /// a model folder enrolls or un-enrolls, or a user override section is
    /// added or dropped. Rows cache their classification and re-classify
    /// against this version (the row's SyncServerDeleteState).
    /// </summary>
    private long _deleteEligibilityVersion;

    /// <summary>See <see cref="_deleteEligibilityVersion"/>.</summary>
    public long DeleteEligibilityVersion => Interlocked.Read(ref _deleteEligibilityVersion);

    /// <summary>
    /// Removes a leftover artifact from the app-owned managed models dir:
    /// the zombie behind rows the server lists but that can never load — a
    /// directory-import fixture whose <c>{id}/model.gguf</c> files are not
    /// real GGUF, or a <c>.gguf</c>-named stub. The server's DELETE chokes on
    /// such entries and the row returns on every rescan, so the source
    /// artifact itself has to go. Refuses everything else: unsafe ids, paths
    /// outside the managed dir, and anything that still holds real GGUF
    /// content (a model, not an artifact — those resolve via
    /// <see cref="FindModelFilePath(string)"/> and never reach this).
    /// </summary>
    public bool RemoveManagedModelArtifact(string serverModelId)
        => RemoveManagedModelArtifact(serverModelId, ManagedModelsDir);

    /// <summary>
    /// <see cref="RemoveManagedModelArtifact(string)"/> with the managed dir
    /// injectable — internal so tests can drive it against temp directories.
    /// </summary>
    internal static bool RemoveManagedModelArtifact(string serverModelId, string managedDir)
    {
        // The id names an entry INSIDE the managed dir — never trust it into
        // a path (see IsSafeManagedEntryName: no separators, no traversal, no
        // wildcards/quotes/control).
        if (!IsSafeManagedEntryName(serverModelId))
            return false;

        // File-first, matching FindModelFilePath's pick: when both a direct
        // {id}.gguf and an {id}/ directory exist, the resolver names the file
        // — the cleanup must remove what the row resolves to.
        var direct = Path.Combine(managedDir, serverModelId + ".gguf");
        var folder = Path.Combine(managedDir, serverModelId);
        var target = File.Exists(direct) ? direct
            : Directory.Exists(folder) ? folder
            : null;
        // Ownership gate: strictly beneath the managed dir and reached
        // without crossing a reparse point (see IsOwnedManagedEntry) — a
        // junctioned managed root (or a junctioned {id} directory with user
        // files but no valid GGUF) would make the recursive delete remove
        // files this cleanup does not own.
        if (target is null || !IsOwnedManagedEntry(managedDir, target))
            return false;

        // Real GGUF content means it is a model, not an artifact — never
        // delete it here.
        IEnumerable<string> ggufs = Directory.Exists(target)
            ? Directory.EnumerateFiles(target, "*.gguf", SearchOption.AllDirectories)
            : [target];
        if (ggufs.Any(Common.GgufFile.HasGgufMagic))
            return false;

        try
        {
            if (Directory.Exists(target)) Directory.Delete(target, recursive: true);
            else File.Delete(target);
            Log.Info($"removed leftover model artifact: {target}");
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn(ex, "could not remove leftover model artifact: " + target);
            return false;
        }
    }

    /// <summary>
    /// Whether <paramref name="serverModelId"/> still has a leftover artifact
    /// in the app-owned managed models dir — exactly the entry
    /// <see cref="RemoveManagedModelArtifact(string)"/> would remove: the
    /// id-shaped file or directory exists and holds no real GGUF content (an
    /// import fixture or <c>.gguf</c>-named stub). Such a fixture resolves to
    /// no file at all (see <see cref="FindModelFilePath(string)"/>), so the
    /// artifact itself is the only proof the listed row is the app's to
    /// remove — the classification probe behind the pathless ghost row.
    /// </summary>
    internal static bool HasManagedModelArtifact(string serverModelId, string managedDir)
    {
        // Same gates as RemoveManagedModelArtifact: a true here must leave the
        // artifact removable by it afterwards.
        if (!IsSafeManagedEntryName(serverModelId))
            return false;

        // File-first, matching FindModelFilePath's pick: when both a direct
        // {id}.gguf and an {id}/ directory exist, the resolver names the file.
        var direct = Path.Combine(managedDir, serverModelId + ".gguf");
        var folder = Path.Combine(managedDir, serverModelId);
        var target = File.Exists(direct) ? direct
            : Directory.Exists(folder) ? folder
            : null;
        if (target is null || !IsOwnedManagedEntry(managedDir, target))
            return false;

        IEnumerable<string> ggufs = Directory.Exists(target)
            ? Directory.EnumerateFiles(target, "*.gguf", SearchOption.AllDirectories)
            : [target];
        return !ggufs.Any(Common.GgufFile.HasGgufMagic);
    }

    /// <summary>
    /// True when <paramref name="id"/> is safe to use as an entry name inside
    /// the managed models dir: non-blank, no traversal ("." / ".."), no path
    /// separators or Windows-reserved punctuation, no control characters.
    /// </summary>
    internal static bool IsSafeManagedEntryName(string? id) =>
        !string.IsNullOrWhiteSpace(id) &&
        id is not "." and not ".." &&
        id.IndexOfAny(['/', '\\', ':', '*', '?', '"', '<', '>', '|']) < 0 &&
        !id.Any(char.IsControl);

    /// <summary>
    /// True when <paramref name="resolvedPath"/> names a strictly-owned
    /// entry of the app-owned managed models dir: strictly beneath it (the
    /// managed dir itself is never an entry) and reached without crossing a
    /// reparse point — neither the managed dir (a junctioned managed root
    /// makes every "contained" path resolve outside) nor the target or
    /// anything between it and the managed dir (a junctioned <c>{id}</c>
    /// would make a delete follow the link and remove the ORIGINAL files).
    /// Lexical containment (see <see cref="ModelFileLocator.IsUnder"/>)
    /// accepts both the root and junction-traversed paths; this is the
    /// ownership gate the models-dir classification and the managed delete
    /// share. A path that does not exist (classification probes) is fine —
    /// only an actual reparse point, or an entry that cannot be inspected,
    /// vetoes.
    /// </summary>
    internal static bool IsOwnedManagedEntry(string managedDir, string resolvedPath)
    {
        if (string.IsNullOrWhiteSpace(managedDir) || string.IsNullOrWhiteSpace(resolvedPath))
            return false;

        string root, path;
        try
        {
            root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(managedDir));
            path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(resolvedPath));
        }
        catch
        {
            return false;
        }

        // Strictly beneath: the managed dir itself is never an entry.
        if (string.Equals(path, root, StringComparison.OrdinalIgnoreCase) ||
            !ModelFileLocator.IsUnder(root, path))
            return false;

        // The managed dir boundary is part of the check, then the target and
        // every ancestor up to — excluding — the managed dir. The walk must
        // terminate AT the managed dir — running past it means the path never
        // reached the boundary lexically.
        if (IsReparsePoint(root)) return false;
        string? current = path;
        while (current is not null &&
               !string.Equals(current, root, StringComparison.OrdinalIgnoreCase))
        {
            if (IsReparsePoint(current)) return false;
            current = Path.GetDirectoryName(current);
        }
        return current is not null;
    }

    /// <summary>
    /// Whether the entry at <paramref name="path"/> is a reparse point
    /// (junction/symlink). A missing entry is not one; anything that prevents
    /// the check is treated as one — never delete through something that
    /// cannot be verified.
    /// </summary>
    private static bool IsReparsePoint(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        catch { return true; }
    }

    /// <summary>
    /// Full-path, case-insensitive path equality (false when either path
    /// does not resolve).
    /// </summary>
    private static bool IsSamePath(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) return false;
        try
        {
            return string.Equals(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)),
                StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    /// <summary>
    /// Whether <paramref name="resolvedPath"/> is a path the managed delete
    /// (see <see cref="DeleteManagedModelFile(string, string?)"/>) would act
    /// on for this id: the direct <c>{id}.gguf</c> still on disk, or a live
    /// file inside the <c>{id}/</c> import unit (whose whole unit then goes).
    /// The classification-side counterpart of that selection — a report
    /// naming no owned entry (the <c>{id}</c> directory itself, a stale path
    /// whose entry is gone while a sibling replacement remains, an arbitrary
    /// existing file) is refused by the delete and must never classify as
    /// <see cref="ModelDeleteKind.ManagedLocal"/>.
    /// </summary>
    internal static bool IsOwnedManagedModelPath(string managedDir, string serverModelId, string resolvedPath)
    {
        if (!IsSafeManagedEntryName(serverModelId)) return false;
        var direct = Path.Combine(managedDir, serverModelId + ".gguf");
        var folder = Path.Combine(managedDir, serverModelId);
        if (IsSamePath(resolvedPath, direct) && File.Exists(direct))
            return IsOwnedManagedEntry(managedDir, direct);
        if (ModelFileLocator.IsUnder(folder, resolvedPath) && File.Exists(resolvedPath) &&
            Directory.Exists(folder))
            return IsOwnedManagedEntry(managedDir, folder);
        return false;
    }

    /// <summary>
    /// Deletes a model's file from the app-owned managed models dir — the
    /// local-delete path for app-managed imports the router's DELETE never
    /// accepts (<c>source=models_dir</c>). Only strictly-OWNED entries go:
    /// the direct <c>{id}.gguf</c> or the whole <c>{id}</c> directory of a
    /// multi-file import (the same order <see cref="FindModelFilePath(string)"/>
    /// resolves in). The server-reported path only SELECTS between those two
    /// when it names one of them — a report naming a live FILE inside the
    /// <c>{id}</c> directory (a shard, a sidecar) deletes the whole import
    /// unit; a report naming the directory ITSELF selects nothing and is
    /// refused. Nothing else: inside the managed dir a report that is stale
    /// (its entry gone while a sibling replacement remains) or names no owned
    /// entry is refused outright, never falling back to a different entry on
    /// its behalf. Refuses unsafe ids, the managed dir itself (a report
    /// naming it is refused outright), and any target reached through a
    /// reparse point (an <c>{id}</c> junction pointing outside would otherwise
    /// make the delete follow the link and remove the original files).
    /// </summary>
    public bool DeleteManagedModelFile(string serverModelId, string? reportedPath = null)
        => DeleteManagedModelFile(serverModelId, ManagedModelsDir, reportedPath);

    /// <summary>
    /// <see cref="DeleteManagedModelFile(string, string?)"/> with the managed
    /// dir injectable — internal so tests can drive it against temp
    /// directories.
    /// </summary>
    internal static bool DeleteManagedModelFile(
        string serverModelId, string managedDir, string? reportedPath = null)
    {
        // The id names an entry INSIDE the managed dir — never trust it into
        // a path (see IsSafeManagedEntryName: no separators, no traversal, no
        // wildcards/quotes/control).
        if (!IsSafeManagedEntryName(serverModelId))
            return false;

        // The only two entries this id owns. File-first, matching
        // FindModelFilePath's pick: when both a direct {id}.gguf and an {id}/
        // directory exist, the row resolves to the file — deleting the
        // directory instead would leave the model behind.
        var direct = Path.Combine(managedDir, serverModelId + ".gguf");
        var folder = Path.Combine(managedDir, serverModelId);

        // The reported path selects one of the two owned entries — nothing
        // else. The server may report anything: containment-checked first. A
        // path inside the {id}/ import unit is the unit as a whole going
        // away (multi-file imports keep their shards and sidecars together);
        // any other report is ignored and the id-shaped entries decide.
        string? target = null;
        if (!string.IsNullOrWhiteSpace(reportedPath))
        {
            // A report naming the managed dir itself is not an owned entry —
            // and it must never become the recursive delete of the whole
            // managed dir (the original containment bug, where IsUnder's
            // acceptance of equality let the root through). Refuse outright:
            // a report this broken does not get to pick another target
            // either.
            if (IsSamePath(reportedPath, managedDir))
            {
                Log.Warn("refusing to delete the managed dir itself: " + reportedPath);
                return false;
            }

            if (ModelFileLocator.IsUnder(managedDir, reportedPath))
            {
                // Inside the managed dir a report selects only the entry it
                // still names: the direct {id}.gguf, or — for a live FILE
                // inside the {id}/ import unit (a shard, a sidecar) — the
                // whole unit (multi-file imports keep their parts together).
                // A report naming the unit's directory itself selects
                // nothing. Never a fallback to a different entry on a
                // report's behalf: a STALE report (its entry gone while a
                // sibling replacement remains — model/old.gguf reported with
                // only model/new.gguf on disk) and an arbitrary existing path
                // that names no owned entry are both refused.
                if (IsSamePath(reportedPath, direct) && File.Exists(direct))
                    target = direct;
                else if (ModelFileLocator.IsUnder(folder, reportedPath) &&
                         File.Exists(reportedPath) && Directory.Exists(folder))
                    target = folder;
                else
                {
                    Log.Warn("ignoring managed delete report that names no live owned entry: " + reportedPath);
                    return false;
                }
            }
            // else: a report outside the managed dir names nothing this id
            // owns — the id-shaped artifacts decide below.
        }

        // No usable report? The id-shaped artifacts, file first.
        target ??= File.Exists(direct) ? direct
            : Directory.Exists(folder) ? folder
            : null;

        // Ownership gate: strictly beneath the managed dir and reached
        // without crossing a reparse point (see IsOwnedManagedEntry) — a {id}
        // junction (or any directory between it and the managed dir) pointing
        // outside would make Directory.Delete/File.Delete follow the link and
        // remove the ORIGINAL files.
        if (target is null) return false;
        if (!IsOwnedManagedEntry(managedDir, target))
        {
            Log.Warn("refusing to delete managed model outside the app-owned entries: " + target);
            return false;
        }

        try
        {
            if (Directory.Exists(target)) Directory.Delete(target, recursive: true);
            else File.Delete(target);
            Log.Info($"removed managed model file: {target}");
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn(ex, "could not remove managed model file: " + target);
            return false;
        }
    }

    /// <summary>
    /// Drops preset entries for models whose files no longer exist (the ghost
    /// guard behind <c>WriteContextPresetsIniAsync</c>), keeping entries for
    /// models that are merely busy (mid-download / mid-load — no file yet) or
    /// whose file exists. Deliberately non-destructive: the settings entries
    /// themselves are untouched, so a temporarily unavailable folder (an
    /// asleep network share) gets its preferences back when the file does.
    /// Internal for tests.
    /// </summary>
    internal static List<KeyValuePair<string, int>> FilterExistingModels(
        IEnumerable<KeyValuePair<string, int>> entries,
        Func<string, bool> isBusy,
        Func<string, bool> fileExists)
        => entries.Where(kv => isBusy(kv.Key) || fileExists(kv.Key)).ToList();

    /// <summary>
    /// The speculative-type counterpart of the context-length filter — same
    /// ghost guard.
    /// </summary>
    internal static List<KeyValuePair<string, string>> FilterExistingModels(
        IEnumerable<KeyValuePair<string, string>> entries,
        Func<string, bool> isBusy,
        Func<string, bool> fileExists)
        => entries.Where(kv => isBusy(kv.Key) || fileExists(kv.Key)).ToList();

    /// <summary>
    /// Streams an OpenAI-compatible chat completion for <paramref name="userMessage"/>
    /// against the currently loaded model, yielding <c>delta.content</c> chunks as
    /// they arrive from <c>POST /v1/chat/completions</c> (SSE). Throws if the
    /// server isn't running or no model is loaded. The caller cancels to abort.
    /// </summary>
    public async IAsyncEnumerable<string> StreamChatAsync(
        string userMessage,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancel)
    {
        if (ServerStatus != ServerState.Running)
            throw new InvalidOperationException("llama server is not running.");

        var model = LoadedModelId
            ?? throw new InvalidOperationException("No model is loaded. Load one from the flyout first.");

        var body = $$"""{"model":{{JsonString(model)}},"stream":true, "return_progress": true, "messages":[{"role":"user","content":{{JsonString(userMessage)}}}]}""";
        // SendAsync with ResponseHeadersRead returns as soon as the response
        // headers arrive, so we can read the SSE body incrementally below.
        // PostAsync (the default ResponseContentRead) would buffer the entire
        // response before completing — defeating streaming and making the
        // overlay hang until the whole generation finished.
        using var req = new HttpRequestMessage(HttpMethod.Post, new Uri("/v1/chat/completions", UriKind.Relative))
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        
        Log.Info($"chat completion → POST /v1/chat/completions (model={model}, prompt={userMessage.Length} chars)");
        
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancel);
        Log.Info($"chat completion ← HTTP {(int)resp.StatusCode} {resp.StatusCode}");
        resp.EnsureSuccessStatusCode();

        // Reuse the same SSE line framing as /models/sse: data: {json} lines,
        // terminated by a blank line / "data: [DONE]". We parse incrementally so
        // tokens surface as soon as the server flushes them.
        // The default buffer size matches the working /models/sse path.
        await using var stream = await resp.Content.ReadAsStreamAsync(cancel);
        using var reader = new StreamReader(stream);

        var yielded = 0;
        var loggedLines = 0;
        Log.Info("chat completion: reading SSE stream");
        while (await reader.ReadLineAsync(cancel) is { } line)
        {
            cancel.ThrowIfCancellationRequested();
            // Log the first few raw lines verbatim (truncated) so we can see
            // the exact framing the server uses — prefix, line breaks, JSON
            // shape. Capped to avoid spamming the log on long generations.
            if (loggedLines < 20)
            {
                var preview = line.Length > 200 ? string.Concat(line.AsSpan(0, 200), "…") : line;
                Log.Debug($"chat sse raw[{loggedLines}]: '{preview}'");
                loggedLines++;
            }
            if (line.Length == 0) continue;
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;

            var value = line[5..].TrimStart();
            if (value == "[DONE]")
            {
                Log.Info($"chat completion done: {yielded} chunk(s) yielded");
                yield break;
            }
            if (value.Length == 0) continue;

            using var doc = JsonDocument.Parse(value);
            var root = doc.RootElement;
            if (!root.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0)
                continue;
            
            var delta = choices[0].TryGetProperty("delta", out var d) ? d : default;
            if (delta.ValueKind != JsonValueKind.Object ||
                !delta.TryGetProperty("content", out var c) ||
                c.ValueKind != JsonValueKind.String) continue;
            
            var text = c.GetString();
            if (string.IsNullOrEmpty(text)) continue;
           
            yielded++;
            yield return text;
        }
        // ReadLineAsync returned null: the server closed the stream without
        // sending [DONE]. Log so we can tell a hang (no log) from a clean
        // close with zero parsed chunks (this line).
        Log.Info($"chat completion stream ended without [DONE]: {yielded} chunk(s) yielded");
    }

    /// <summary>
    /// Builds a <c>{"model":…}</c> request body (optionally with
    /// <c>ctx_size</c>), JSON-escaping the id. Model ids originate in remote
    /// payloads (Hub search, the catalog, an adopted server's <c>/models</c>),
    /// so they must never be piped raw into a hand-written JSON body — a quote
    /// or backslash would corrupt the request and could inject fields. Pure so
    /// the escaping is unit-testable.
    /// </summary>
    internal static string BuildModelRequestBody(string modelId, int? ctxSize = null)
        => ctxSize is { } ctx
            ? $$"""{"model":{{JsonString(modelId)}},"ctx_size":{{ctx}}}"""
            : $$"""{"model":{{JsonString(modelId)}}}""";

    /// <summary>Minimal JSON string escaper for embedding user text in a raw body.</summary>
    private static string JsonString(string s)
    {
        var sb = new StringBuilder(s.Length + 2);
        sb.Append('"');
        
        foreach (var ch in s)
        {
            switch (ch)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append(@"\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                default:
                    if (ch < 0x20) sb.Append($"\\u{(int)ch:X4}");
                    else sb.Append(ch);
                    break;
            }
        }
        sb.Append('"');
        return sb.ToString();
    }

    // ---- /models JSON DTOs ----

    internal sealed class ModelsResponseDto
    {
        [JsonPropertyName("data")] public List<ServerModelDto>? Data { get; init; }
    }

    internal sealed class ServerModelDto
    {
        [JsonPropertyName("id")] public string Id { get; set; } = "";
        [JsonPropertyName("path")] public string? Path { get; set; }
        [JsonPropertyName("status")] public ModelStatusDto? Status { get; set; }
        [JsonPropertyName("architecture")] public ArchitectureDto? Architecture { get; set; }
        [JsonPropertyName("source")] public string? Source { get; set; }
        [JsonPropertyName("can_remove")] public bool CanRemove { get; set; }
    }

    internal sealed class ModelStatusDto
    {
        [JsonPropertyName("value")] public string Value { get; set; } = "";
        /// <summary>The load failed (the child process crashed or refused the
        /// model) — set by the server after a load attempt; the row must
        /// surface it instead of spinning forever.</summary>
        [JsonPropertyName("failed")] public bool Failed { get; set; }
        /// <summary>The child process's exit code when it died — e.g.
        /// 0xC0000409 (fail-fast, often a GPU OOM abort in the CUDA backend).
        /// </summary>
        [JsonPropertyName("exit_code")] public long? ExitCode { get; set; }
    }

    internal sealed class ArchitectureDto
    {
        [JsonPropertyName("input_modalities")] public List<string>? InputModalities { get; set; }
        [JsonPropertyName("output_modalities")] public List<string>? OutputModalities { get; set; }
    }

    /// <summary>
    /// Parses an SSE stream line-by-line, yielding (<c>event</c>, <c>model</c>,
    /// <c>data</c> JSON) tuples. Standard SSE framing: <c>data:</c> lines carry
    /// the payload, a blank line dispatches the event.
    /// </summary>
    internal static async IAsyncEnumerable<(string Event, string Model, JsonElement Data)> ParseSseStreamAsync(
        StreamReader reader,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancel)
    {
        var pendingData = new StringBuilder();
        while (!cancel.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(cancel);
            if (line is null)
            {
                // Stream closed — flush any partially accumulated event.
                foreach (var tuple in FlushAsync())
                    yield return tuple;
                yield break;
            }

            if (line.Length == 0)
            {
                // Blank line = dispatch the accumulated event.
                foreach (var tuple in FlushAsync())
                    yield return tuple;
                continue;
            }

            // Accumulate data: lines (may span multiple for a single event).
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;

            var value = line[5..].TrimStart();
            if (pendingData.Length > 0) pendingData.Append('\n');
            pendingData.Append(value);
            // Ignore event:/id:/retry: lines — the server bundles the event
            // type inside the JSON data payload ("event" field).
        }

        yield break;

        // Dispatch whatever has been accumulated so far as a single event.
        // A well-formed SSE stream terminates every event with a blank line. However,
        //  we also flush on EOF so a trailing event without a final blank
        // line (e.g., a server that dropped the connection mid-event, or a test
        // fixture) is not silently dropped.
        IEnumerable<(string Event, string Model, JsonElement Data)> FlushAsync()
        {
            if (pendingData.Length == 0) yield break;

            var json = pendingData.ToString();
            pendingData.Clear();

            using var doc = System.Text.Json.JsonDocument.Parse(json);
            var root = doc.RootElement;
            var evt = root.TryGetProperty("event", out var e) ? e.GetString() ?? "" : "";
            var mdl = root.TryGetProperty("model", out var m) ? m.GetString() ?? "" : "";
            
            // Clone detaches the element from the JsonDocument so callers
            // can safely consume it after the enumerator is disposed.
            var data = root.TryGetProperty("data", out var d) ? d.Clone() : default;

            if (evt.Length > 0)
                yield return (evt, mdl, data);
        }
    }

    /// <summary>
    /// Sums <c>done</c>/<c>total</c> bytes across all URLs in a
    /// <c>download_progress</c> data payload (a repo can have multiple files).
    /// </summary>
    internal static (long downloaded, long total) SumProgress(JsonElement data)
    {
        long downloaded = 0, total = 0;
        if (data.ValueKind != JsonValueKind.Object) return (0, 0);

        if (!data.TryGetProperty("progress", out var progress) ||
            progress.ValueKind != JsonValueKind.Object) return (downloaded, total);
        
        foreach (var url in progress.EnumerateObject().Where(url => url.Value.ValueKind == JsonValueKind.Object))
        {
            // TryGetInt64 throws InvalidOperationException on a non-Number
            // element (e.g. a string) — it only returns false for numbers
            // that don't fit — so the ValueKind must be checked first.
            if (url.Value.TryGetProperty("done", out var done) &&
                done.ValueKind == JsonValueKind.Number &&
                done.TryGetInt64(out var d))
                downloaded += d;
            if (url.Value.TryGetProperty("total", out var tot) &&
                tot.ValueKind == JsonValueKind.Number &&
                tot.TryGetInt64(out var t))
                total += t;
        }

        return (downloaded, total);
    }

    /// <summary>
    /// Extracts the human-readable error text from a <c>download_failed</c> SSE
    /// event's <c>data</c> payload, tolerating every shape: a string
    /// <c>error</c> field, an <c>error</c> object with a string <c>message</c>,
    /// or a string <c>message</c> field. Returns <c>null</c> when no such field
    /// is present (llama.cpp master currently sends <c>data:{}</c>) — no text
    /// is fabricated. Total: malformed/absent payloads (including a default
    /// <see cref="JsonElement"/>, whose <c>ValueKind</c> is
    /// <c>Undefined</c>) yield <c>null</c> rather than throwing.
    /// </summary>
    internal static string? ExtractFailureDetail(JsonElement data)
    {
        try
        {
            // TryGetProperty throws on a non-Object element, and a default
            // JsonElement (no `data` field) is Undefined — guard on ValueKind
            // first, like SumProgress does.
            if (data.ValueKind != JsonValueKind.Object) return null;

            if (data.TryGetProperty("error", out var error))
            {
                if (error.ValueKind == JsonValueKind.String)
                {
                    var text = error.GetString();
                    if (!string.IsNullOrWhiteSpace(text)) return text;
                }
                else if (error.ValueKind == JsonValueKind.Object &&
                         error.TryGetProperty("message", out var nested) &&
                         nested.ValueKind == JsonValueKind.String)
                {
                    var text = nested.GetString();
                    if (!string.IsNullOrWhiteSpace(text)) return text;
                }
            }

            if (data.TryGetProperty("message", out var message) &&
                message.ValueKind == JsonValueKind.String)
            {
                var text = message.GetString();
                if (!string.IsNullOrWhiteSpace(text)) return text;
            }

            return null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>The action a load watcher takes for one server status.</summary>
    internal enum LoadWatchAction
    {
        Ignore,
        Loading,
        Loaded,
        Failed,
    }

    /// <summary>
    /// Attempt-aware load status reducer. The SSE stream is opened before the
    /// load POST, so an already queued unloaded notification can arrive first;
    /// only an unloaded status after this attempt has reported loading proves
    /// that its child failed. Kept separate from transport code so the event
    /// sequences are unit-testable.
    /// </summary>
    internal sealed class LoadWatchState
    {
        private bool _sawLoading;

        public LoadWatchAction Observe(string status) => status switch
        {
            "loading" => ObserveLoading(),
            "loaded" => LoadWatchAction.Loaded,
            "unloaded" => _sawLoading ? LoadWatchAction.Failed : LoadWatchAction.Ignore,
            _ => LoadWatchAction.Ignore,
        };

        private LoadWatchAction ObserveLoading()
        {
            _sawLoading = true;
            return LoadWatchAction.Loading;
        }
    }

    /// <summary>
    /// Parses a <c>status_change</c> data payload into the model's new
    /// <c>status</c> (<c>loading</c>/<c>loaded</c>/<c>unloaded</c>) and, for
    /// <c>loading</c>, an overall 0..1 fraction. The server's progress object
    /// carries the load <c>stages</c>, the <c>current</c> stage, and that
    /// stage's 0..1 <c>value</c>; the overall fraction weights the value by
    /// the current stage's position — <c>(stageIndex + value) / stageCount</c>,
    /// which reduces to <c>value</c> for the common single-stage load.
    /// </summary>
    internal static (string status, double fraction) ParseStatusChange(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object ||
            !data.TryGetProperty("status", out var s) ||
            s.ValueKind != JsonValueKind.String)
            return ("", 0);

        var status = s.GetString() ?? "";
        double fraction = 0;

        // TryGetDouble throws InvalidOperationException on a non-Number element
        // (same as TryGetInt64), so the ValueKind guard must come first.
        if (data.TryGetProperty("progress", out var progress) &&
            progress.ValueKind == JsonValueKind.Object &&
            progress.TryGetProperty("value", out var v) &&
            v.ValueKind == JsonValueKind.Number &&
            v.TryGetDouble(out var value))
        {
            fraction = value;

            // Multi-stage load (e.g. text_model + mmproj): weight the current
            // stage's value by how many stages are already behind it.
            if (progress.TryGetProperty("stages", out var stages) &&
                stages.ValueKind == JsonValueKind.Array &&
                stages.GetArrayLength() > 1 &&
                progress.TryGetProperty("current", out var cur) &&
                cur.ValueKind == JsonValueKind.String)
            {
                var current = cur.GetString();
                var index = -1;
                var i = 0;
                foreach (var stage in stages.EnumerateArray())
                {
                    if (stage.ValueKind == JsonValueKind.String &&
                        string.Equals(stage.GetString(), current, StringComparison.Ordinal))
                    {
                        index = i;
                        break;
                    }
                    i++;
                }
                if (index >= 0)
                    fraction = (index + value) / stages.GetArrayLength();
            }
        }

        return (status, Math.Clamp(fraction, 0, 1));
    }

    /// <summary>
    /// Whether an SSE event's <c>model</c> field belongs to the download
    /// identified by <paramref name="wantedId"/>: exact match, a <c>*</c>
    /// broadcast, or the same repo part — the server ids a model by its bare
    /// repo while the download is in flight (the quant resolves only on
    /// completion), while <paramref name="wantedId"/> is the repo:quant form
    /// the download was started with.
    /// <para>When <b>both</b> ids carry a quant suffix (the text after the
    /// last <c>:</c> following the repo's first <c>/</c>), the quants must
    /// also be equal, case-insensitively: matching on the repo alone would
    /// cross-terminate concurrent downloads of the same repo in different
    /// quants (e.g. Q4_0 and Q8_0), letting one download's terminal event
    /// complete — or fail — the other's watcher. An id without a quant suffix
    /// keeps the bare-repo matching above.</para>
    /// </summary>
    internal static bool SameDownloadModel(string eventId, string wantedId)
    {
        if (eventId == "*") return true;
        if (string.Equals(eventId, wantedId, StringComparison.OrdinalIgnoreCase)) return true;

        // Both ids pin a quant: the bare-repo match below is not enough — the
        // quants must agree for the event to belong to this download.
        var eventQuant = QuantSuffix(eventId);
        var wantedQuant = QuantSuffix(wantedId);
        if (eventQuant is not null && wantedQuant is not null &&
            !string.Equals(eventQuant, wantedQuant, StringComparison.OrdinalIgnoreCase))
            return false;

        var eventRepo = eventId.Split(':')[0];
        var wantedRepo = wantedId.Split(':')[0];
        return string.Equals(eventRepo, wantedRepo, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// A server model id's quant suffix — the text after the last <c>:</c>
    /// that follows the repo's first <c>/</c> (e.g. <c>Q4_0</c> in
    /// <c>ggml-org/gemma-3-4b-it-GGUF:Q4_0</c>) — or <c>null</c> when the id
    /// carries no quant suffix: the bare repo the server uses while a download
    /// is in flight.
    /// </summary>
    private static string? QuantSuffix(string id)
    {
        var slash = id.IndexOf('/');
        var colon = id.LastIndexOf(':');
        return slash >= 0 && colon > slash && colon + 1 < id.Length
            ? id[(colon + 1)..]
            : null;
    }

    /// <summary>
    /// Asks the server to cancel an in-flight download via
    /// <c>POST /models/unload</c>. Best-effort — the server may have already
    /// finished or the request may fail; either way the SSE stream is closed
    /// by the caller's cancellation.
    ///
    /// <para>Why unload, not DELETE: the router routes DELETE at
    /// <c>/models?model=…</c> (a path-form <c>DELETE /models/{name}</c> 404s
    /// and the download runs on), and its DELETE handler also removes the
    /// model entry and blocks until the download child exits — on current
    /// builds that wait can wedge the whole router (all <c>/models</c>
    /// requests stall). <c>/models/unload</c> aborts the download promptly
    /// without the remove-from-cache step, and answers as soon as the state
    /// flips. Current servers retain the partial bytes and list the interrupted
    /// download as <c>incomplete</c>, so posting the model again resumes it;
    /// <c>DELETE /models</c> is the operation that abandons those files.</para>
    /// </summary>
    public async Task CancelServerDownloadAsync(string modelName)
    {
        try
        {
            // Downloads are keyed by the id they were started with
            // (repo:quant), but the server may also know the entry by its
            // bare repo while the download is in flight — try the full id
            // first, then the bare repo when that misses.
            if (await TryUnloadAsync(modelName)) return;
            var repo = modelName.Split(':')[0];
            if (!string.Equals(repo, modelName, StringComparison.Ordinal))
                await TryUnloadAsync(repo);
        }
        catch { /* Best-effort — don't surface cancel cleanup failures. */ }

        async Task<bool> TryUnloadAsync(string id)
        {
            try
            {
                var payload = BuildModelRequestBody(id);
                using var content = new StringContent(payload, Encoding.UTF8, "application/json");
                using var budget = WithTimeout(TimeSpan.FromSeconds(10), CancellationToken.None);
                using var resp = await _http.PostAsync("/models/unload", content, budget.Token);
                return resp.IsSuccessStatusCode;
            }
            catch { return false; }
        }
    }

    // ---- Resolution ----

    private enum ResolutionKind { Missing, Managed, External }

    private record Resolution(ResolutionKind Kind, string? Path, string? Version);

    /// <summary>
    /// Resolves the active <c>llama</c> binary from a single <c>which</c>-style
    /// PATH lookup (<see cref="FindOnPath(string)"/>) plus the managed install
    /// (<see cref="ExistingManagedBinary"/>). A hit under the install dir is
    /// the app-managed installation; a hit anywhere else is the user's own
    /// external installation; no hit is <see cref="ResolutionKind.Missing"/>.
    /// When both exist, a supported external engine wins (see
    /// <see cref="PreferManagedBinary"/>) — PATH order must not let the binary
    /// the app installed shadow the user's own engine. Only an external engine
    /// below the pinned runtime (see <see cref="IsSupportedExternalEngine"/>),
    /// or one whose version cannot be read, falls back
    /// to the managed install. The chosen binary's version is read here (the
    /// same <c>--version</c> spawn the choice needs) so callers never re-spawn
    /// it.
    /// </summary>
    private static async Task<Resolution> ResolveAsync(CancellationToken cancel)
    {
        if (await SelectBinaryAsync(FindOnPath("llama.exe"), ExistingManagedBinary(), cancel) is { } chosen)
            return new Resolution(
                IsManagedPath(chosen.Path) ? ResolutionKind.Managed : ResolutionKind.External,
                chosen.Path, chosen.Version);

        return new Resolution(ResolutionKind.Missing, null, null);
    }

    /// <summary>The managed binary when the install actually produced it
    /// (its file exists on disk), else null.</summary>
    private static string? ExistingManagedBinary()
    {
        var candidate = Path.Combine(ManagedDir, "llama.exe");
        return File.Exists(candidate) ? candidate : null;
    }

    /// <summary>
    /// Applies <see cref="PreferManagedBinary"/> to a live PATH hit and the
    /// managed binary, returning the chosen binary with its version line so
    /// the choice and the callers' version display share one
    /// <c>--version</c> spawn per binary: the PATH hit's version both decides
    /// the choice and is reused when the PATH hit wins; only a managed
    /// fallback needs a second read. Null when neither candidate exists.
    /// </summary>
    private static async Task<(string Path, string? Version)?> SelectBinaryAsync(
        string? pathHit, string? managedHit, CancellationToken cancel)
    {
        if (pathHit is null && managedHit is null) return null;

        var pathHitVersion = pathHit is null ? null : await ReadVersionAsync(pathHit, cancel);
        var chosen = PreferManagedBinary(pathHit, managedHit, pathHitVersion)!;
        var version = pathHit is not null &&
                      string.Equals(chosen, pathHit, StringComparison.OrdinalIgnoreCase)
            ? pathHitVersion
            : await ReadVersionAsync(chosen, cancel);
        return (chosen, version);
    }

    /// <summary>
    /// Binary-selection rule, pure for tests: a PATH hit wins over the managed
    /// install only when it satisfies the pinned runtime contract — a build of
    /// at least <see cref="LlamaVersion.LLAMA_VERSION"/> (see
    /// <see cref="IsSupportedExternalEngine"/>) — because an older or
    /// unreadable external engine would die at launch on the app's launch
    /// flags. For those the managed install wins instead, and after an install
    /// an older external hit earlier on PATH is never reselected. When only one
    /// candidate exists it wins whatever its build: there is nothing to fall
    /// back to (the Ensure pin check still refuses to launch an unsupported
    /// engine and installs the pinned build instead). <paramref name="pathHitVersion"/> is the PATH hit's
    /// <c>--version</c> line; it only decides the outcome when both candidates
    /// exist.
    /// </summary>
    internal static string? PreferManagedBinary(string? pathHit, string? managedHit, string? pathHitVersion)
        => pathHit is not null && IsSupportedExternalEngine(pathHitVersion)
            ? pathHit
            : managedHit ?? pathHit;

    /// <summary>
    /// The launch floor for engines the app did not install, pure for tests:
    /// the app always passes its pinned flag set (see
    /// <see cref="BuildServeArguments"/>) and only builds at or above the
    /// pinned runtime <see cref="LlamaVersion.LLAMA_VERSION"/> accept it. Newer
    /// user-managed engines pass too — the pin is a floor, never a downgrade.
    /// An unreadable version — <see cref="LlamaVersion.ParseInstalledBuild"/>
    /// returns null — is rejected: it could be anything, including a build
    /// that dies on the flags with no diagnosable failure.
    /// </summary>
    internal static bool IsSupportedExternalEngine(string? versionLine)
        => LlamaVersion.IsPinnedOrNewer(versionLine);

    /// <summary>
    /// <c>which llama.exe</c>: resolves the absolute path of
    /// <paramref name="exeName"/> over the <b>effective</b> PATH — the process
    /// PATH plus the user and machine PATH read from the registry. The registry
    /// reads are what make a just-installed binary visible: <c>install.ps1</c>
    /// runs as a child process and cannot update our own environment block, so
    /// a PATH entry it adds only shows up in the registry (and in the process
    /// PATH of the next login shell).
    /// </summary>
    private static string? FindOnPath(string exeName) =>
        FindOnPath(
            exeName,
            Environment.GetEnvironmentVariable("PATH"),
            Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User),
            Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Machine));

    private static string EffectivePath() => EffectivePath(
        Environment.GetEnvironmentVariable("PATH"),
        Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User),
        Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Machine));

    internal static string EffectivePath(string? processPath, string? userPath, string? machinePath)
    {
        var directories = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pathEnv in new[] { processPath, userPath, machinePath })
        {
            if (string.IsNullOrEmpty(pathEnv)) continue;
            foreach (var rawDir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                var dir = rawDir.Trim().Trim('"');
                if (dir.Length > 0 && !dir.Contains('\0') && seen.Add(dir)) directories.Add(dir);
            }
        }
        return string.Join(Path.PathSeparator, directories);
    }

    /// <summary>
    /// Pure core of <see cref="FindOnPath(string)"/>: searches the three PATH
    /// lists in order (process, user, machine), first hit wins, directories
    /// deduped case-insensitively, quoted/whitespace-padded entries normalized,
    /// malformed entries skipped. Internal for tests.
    /// </summary>
    internal static string? FindOnPath(string exeName, string? processPath, string? userPath, string? machinePath)
    {
        foreach (var dir in EffectivePath(processPath, userPath, machinePath).Split(
                     Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(dir, exeName);
                if (File.Exists(candidate)) return candidate;
            }
            catch { /* Malformed PATH entry — skip. */ }
        }
        return null;
    }

    /// <summary>
    /// True when <paramref name="binaryPath"/> sits directly in the app-managed
    /// install dir (<see cref="ManagedInstallDir"/>) — i.e., it's the
    /// installation <c>install.ps1</c> produced, not the user's own.
    /// </summary>
    internal static bool IsManagedPath(string binaryPath) =>
        string.Equals(
            Path.GetFullPath(Path.GetDirectoryName(binaryPath)!),
            Path.GetFullPath(ManagedDir),
            StringComparison.OrdinalIgnoreCase);

    // ---- Install ----

    /// <summary>One install.ps1 run's outcome: the PowerShell exit code
    /// plus the complete stdout/stderr text as the user sees it (the streams
    /// the pumps reported line by line, with PowerShell's CLIXML blocks
    /// filtered out — the unfiltered text stays in the debug log). A non-zero
    /// exit code is data, not an exception.</summary>
    internal sealed record InstallerProcessRun(int ExitCode, string Stdout, string Stderr);

    /// <summary>One ceiling for the whole install-script download (headers
    /// AND body) — a hostile trickling endpoint must not stretch it.</summary>
    private const int ScriptDownloadTimeoutSeconds = 30;

    /// <summary>
    /// Absolute path of Windows PowerShell 5.1 — the interpreter the install
    /// script runs under. Internal so tests can pin the invariant.
    /// </summary>
    internal static string PowerShellExePath =>
        Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");

    /// <summary>
    /// Downloads <see cref="InstallScriptUrl"/> and runs it with PowerShell
    /// — <b>straight from memory</b>: the body is executed via
    /// <c>-EncodedCommand</c> and is never written to disk, and nothing is
    /// cached between runs, so every install is a fresh download over HTTPS
    /// (system certificate store validation, no custom cert callback). The
    /// download is pinned to the exact HTTPS URL and bounded in size (see
    /// <see cref="InstallScriptIntegrity"/>); redirects are refused rather
    /// body's SHA-256 is logged so an install is
    /// is auditable after the fact; it is deliberately not pinned to a
    /// build-time hash — install.ps1 is revised independently of the app, and
    /// a stale pin blocked runtime upgrades. The download budget expiring is a
    /// <see cref="TimeoutException"/> (a failed install, never a caller
    /// cancellation); a non-zero exit code is NOT an exception here — it is
    /// returned in <see cref="InstallerProcessRun.ExitCode"/> with the streamed
    /// output so the caller reports it verbatim. Once PowerShell has started,
    /// cancellation kills the whole process tree and drains the output pumps
    /// (boundedly) before this returns/throws — the run never leaves an orphan
    /// installer behind, and the exit code and captured output of a started run
    /// are always reported, never the pre-process sentinel.
    /// </summary>
    private static async Task<InstallerProcessRun> DownloadAndRunInstallerAsync(
        InstallAttemptOptions options, IProgress<InstallOutput>? progress, CancellationToken cancel)
    {
        byte[] scriptBytes;

        // Deliberately NOT the shared _http: this is an internet download
        // (llama.app), not a loopback call — the system proxy is welcome
        // here, and the BaseAddress wouldn't apply. Auto-redirect is off
        // so a 30x is surfaced (and refused) instead of silently followed
        // to another host.
        using (var handler = new SocketsHttpHandler { AllowAutoRedirect = false })
        using (var client = new HttpClient(handler))
        {
            client.Timeout = TimeSpan.FromSeconds(ScriptDownloadTimeoutSeconds);
            client.DefaultRequestHeaders.UserAgent.ParseAdd(HttpUserAgent.Value);

            // One budget across headers AND body: with
            // ResponseHeadersRead, the HttpClient timeout only covers the
            // headers, and a hostile trickling endpoint could otherwise
            // stretch the body read indefinitely (bytes are capped, time
            // wasn't).
            using var budget = WithTimeout(TimeSpan.FromSeconds(ScriptDownloadTimeoutSeconds), cancel);
            try
            {
                using var resp = await client.GetAsync(
                    InstallScriptUrl, HttpCompletionOption.ResponseHeadersRead, budget.Token);

                var responseVerdict = InstallScriptIntegrity.ValidateResponse(
                    (int)resp.StatusCode, resp.RequestMessage?.RequestUri, resp.Content.Headers.ContentLength);
                if (!InstallScriptIntegrity.IsOk(responseVerdict))
                    throw new IOException(
                        $"Refusing to run install.ps1: {InstallScriptIntegrity.Describe(responseVerdict)}.");

                await using var stream = await resp.Content.ReadAsStreamAsync(budget.Token);
                scriptBytes = await InstallScriptIntegrity.ReadBoundedAsync(stream, cancel: budget.Token);
            }
            catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
            {
                // The download budget (or the client timeout), NOT the caller's
                // token: a timed-out script download is a failed install — a
                // result carrying a FailureMessage — never a cancellation the
                // caller is owed. Say so instead of surfacing a bare
                // "The operation was canceled."
                throw new TimeoutException(
                    $"Downloading install.ps1 timed out after {ScriptDownloadTimeoutSeconds} seconds.");
            }
        }

        var sha256 = InstallScriptIntegrity.Sha256Hex(scriptBytes);
        // Logged so a failed install can be correlated with exactly what ran.
        // The script itself never touches the disk — see EncodeCommand.
        Log.Info($"install.ps1 downloaded from {InstallScriptUrl}: {scriptBytes.Length} bytes, sha256={sha256}, LLAMA_VERSION={LlamaVersion.LLAMA_VERSION}");

        // Fileless execution: base64(UTF-16LE) of the validated script for
        // PowerShell's -EncodedCommand. Nothing is written to disk — the
        // body travels from the (hash-logged) response through memory into
        // the interpreter. The payload is public script content, so its brief
        // visibility on the child's command line (WMI/process listings) leaks
        // nothing; the size guard keeps it inside the CreateProcess limit.
        var encodedScript = InstallScriptIntegrity.EncodeCommand(scriptBytes);

        var psi = new ProcessStartInfo
        {
            // Absolute path: with UseShellExecute=false a bare
            // "powershell.exe" resolves through the CreateProcess search
            // order (the app's directory and the CWD before %SystemRoot%),
            // so a planted executable in either would run the install
            // script regardless of every hash/URL/size check above.
            FileName = PowerShellExePath,
            WorkingDirectory = Path.GetTempPath(),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        // install.ps1 selects the release bucket to download from the
        // LLAMA_VERSION environment variable — inject the pinned tag into the
        // child's environment (never by editing the script bytes). Every
        // install funnels through here, so every install delivers the pin.
        // The onboarding REQUIRE_RUNTIME switch rides the same environment
        // (see ApplyInstallEnvironment).
        ApplyInstallEnvironment(psi.Environment, options);

        // -EncodedCommand runs the in-memory payload without a script
        // file. -ExecutionPolicy Bypass is kept for parity with the old
        // -File launch (and in case the script ever invokes nested
        // scripts); it never changes the machine/user policy. -NoProfile
        // keeps the user's PowerShell profile (which can run arbitrary
        // code) out of the install.
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-ExecutionPolicy");
        psi.ArgumentList.Add("Bypass");
        // Keep host/information/progress records as readable text instead of
        // the CLIXML PowerShell otherwise emits for redirected output.
        psi.ArgumentList.Add("-OutputFormat");
        psi.ArgumentList.Add("Text");
        psi.ArgumentList.Add("-EncodedCommand");
        psi.ArgumentList.Add(encodedScript);

        Log.Info($"running install.ps1 from {InstallScriptUrl} (LLAMA_VERSION={LlamaVersion.LLAMA_VERSION}, REQUIRE_RUNTIME={options.RequireRuntime})");
        using var proc = new Process();
        proc.StartInfo = psi;
        if (!proc.Start())
            throw new InvalidOperationException("Could not start the install script.");

        // Stream both pipes line by line as they arrive (the onboarding UI
        // shows the script's live output) while retaining the complete raw
        // text for diagnostics — the captures also filter PowerShell's CLIXML
        // blocks out of the line stream and the run text. The run's real exit
        // code travels with it — see InstallerProcessRun.
        // The captures live HERE, not inside the pumps: a pump that fails or
        // never finishes must not cost the result the output that already
        // arrived, or the real exit code (never the pre-process -1/empty
        // sentinel once PowerShell has run).
        var stdoutCapture = new InstallOutputCapture(isError: false);
        var stderrCapture = new InstallOutputCapture(isError: true);
        var stdoutTask = PumpOutputAsync(proc.StandardOutput, stdoutCapture, progress, cancel);
        var stderrTask = PumpOutputAsync(proc.StandardError, stderrCapture, progress, cancel);
        try
        {
            await proc.WaitForExitAsync(cancel);
        }
        catch
        {
            // Cancellation (or a failed wait) must never orphan the installer:
            // install.ps1 spawns children (downloads, extractors) that would
            // keep running — and keep racing the next attempt over the install
            // dir once the gate is released — so kill the whole tree and drain
            // the pumps (boundedly) before this unwinds and the gate frees.
            TryKillProcessTree(proc);
            await DrainPumpsAsync(stdoutTask, stderrTask, OutputDrainTimeout);
            throw;
        }

        // The process is gone: the pipes drain to EOF unless a grandchild
        // inherited the write handles — bound the wait so that can't hang the
        // install (and its gate) forever. Either way the captured text so far
        // is the result's.
        await DrainPumpsAsync(stdoutTask, stderrTask, OutputDrainTimeout);
        var stdout = stdoutCapture.Text;
        var stderr = stderrCapture.Text;

        Log.Debug($"install.ps1 exit code {proc.ExitCode}");
        // The debug log keeps the RAW streams (CLIXML included) — filtering is
        // for the user-visible output, never for the diagnostic record.
        if (stdoutCapture.RawText.Length > 0) Log.Debug($"install.ps1 stdout: {stdoutCapture.RawText.Trim()}");
        if (stderrCapture.RawText.Length > 0) Log.Debug($"install.ps1 stderr: {stderrCapture.RawText.Trim()}");
        return new InstallerProcessRun(proc.ExitCode, stdout, stderr);
    }

    /// <summary>
    /// The install attempt's child-environment mapping, pure for tests: the
    /// pinned <see cref="LlamaVersion.LLAMA_VERSION"/> is always injected (never
    /// by editing the script bytes); <c>REQUIRE_RUNTIME=1</c> is set only for
    /// the onboarding first attempt (<see cref="InstallAttemptOptions.RequireRuntime"/>),
    /// and every other attempt REMOVES it — the child inherits our environment
    /// block, so a leaked or user-set value must never silently keep the
    /// strict mode alive on the fallback retry.
    /// </summary>
    internal static void ApplyInstallEnvironment(
        IDictionary<string, string?> environment, InstallAttemptOptions options)
    {
        environment["LLAMA_VERSION"] = LlamaVersion.LLAMA_VERSION;
        if (options.RequireRuntime)
            environment["REQUIRE_RUNTIME"] = "1";
        else
            environment.Remove("REQUIRE_RUNTIME");
    }

    /// <summary>
    /// Copies one redirected installer pipe into <paramref name="capture"/>
    /// (see <see cref="InstallOutputCapture"/>), reporting each completed
    /// CLIXML-filtered line through <paramref name="progress"/> as it
    /// arrives. The capture is caller-owned, so the text already read survives
    /// a pump that fails or is abandoned — it is the run's output whatever
    /// happens to the pipe. A read that fails (the killed tree's broken pipe,
    /// a throwing progress sink)
    /// ends the pump quietly after the trailing partial line is flushed to
    /// <paramref name="progress"/>; the stream otherwise runs to EOF.
    /// Internal for tests.
    /// </summary>
    internal static async Task PumpOutputAsync(
        TextReader reader, InstallOutputCapture capture, IProgress<InstallOutput>? progress, CancellationToken cancel)
    {
        try
        {
            var buffer = new char[2048];
            int read;
            while ((read = await reader.ReadAsync(buffer.AsMemory(), cancel)) > 0)
            {
                foreach (var line in capture.Append(buffer.AsSpan(0, read)))
                    progress?.Report(line);
            }
        }
        catch (OperationCanceledException)
        {
            // The attempt is being cancelled and its tree killed elsewhere —
            // the capture keeps everything read so far.
        }
        catch (Exception ex)
        {
            Log.Warn(ex, "install output pump stopped early");
        }
        if (capture.Flush() is { } trailing) progress?.Report(trailing);
    }

    /// <summary>How long a finished (or killed) install waits for its output
    /// pumps before giving up on a grandchild that inherited the pipe
    /// handles.</summary>
    private static readonly TimeSpan OutputDrainTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Awaits the output pumps with a ceiling: a grandchild process that
    /// inherited the redirected pipe handles keeps them open after the install
    /// tree is gone, and an unbounded wait would hang the attempt — and its
    /// gate — forever. True when the pumps finished inside
    /// <paramref name="bound"/>. Internal for tests.
    /// </summary>
    internal static async Task<bool> DrainPumpsAsync(Task stdout, Task stderr, TimeSpan bound)
    {
        var both = Task.WhenAll(stdout, stderr);
        if (await Task.WhenAny(both, Task.Delay(bound)) != both) return false;
        try { await both; }
        catch (Exception ex) { Log.Warn(ex, "install output pump failed"); }
        return true;
    }

    /// <summary>
    /// Kills the install script's entire process tree — install.ps1 spawns
    /// downloader/extractor children that outlive a plain kill — and waits
    /// (boundedly) for the kill to land, so the install gate is never released
    /// while an orphaned installer can still touch the install and scratch
    /// dirs.
    /// </summary>
    private static void TryKillProcessTree(Process proc)
    {
        try
        {
            if (!proc.HasExited) proc.Kill(entireProcessTree: true);
            proc.WaitForExit((int)OutputDrainTimeout.TotalMilliseconds);
        }
        catch (Exception ex) { Log.Warn(ex, "failed to kill the install script process tree"); }
    }

    // ---- Version ----

    /// <summary>
    /// Reads the binary's version string by running <c>llama --version</c> and
    /// capturing the first non-empty line. Returns <c>null</c> if it can't be
    /// read (the server still runs with an unreadable version — fail open).
    /// </summary>
    private static async Task<string?> ReadVersionAsync(string binaryPath, CancellationToken cancel)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = binaryPath,
                Arguments = "--version",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };

            using var proc = new Process();
            proc.StartInfo = psi;
            if (!proc.Start())
                return null;

            var stdoutTask = proc.StandardOutput.ReadToEndAsync(cancel);
            await proc.WaitForExitAsync(cancel);
            var stdout = await stdoutTask;

            // llama.cpp prints e.g. "llama-server (llama) b9553 (...)
            // version header (build: 9553)". The first non-empty line is the tag line.
            return stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(
                line => line.Trim()).FirstOrDefault(trimmed => trimmed.Length > 0
            );
        }
        catch
        {
            return null;
        }
    }
}
