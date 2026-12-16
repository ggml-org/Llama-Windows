using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LlamaApp;

/// <summary>
/// User-configured application settings, persisted as JSON in the app's
/// per-user local data folder. Holds the Hugging Face access token (for
/// authenticated downloads / private repos) and the local models cache
/// directory (where GGUF files live, shared with the HF cache layout).
/// </summary>
public sealed class Settings
{
    // Declared BEFORE <c>Current</c> so its static field initializer runs first.
    // Static field initializers run in textual order, and <c>Current</c>'s
    // initializer calls <see cref="Load"/> — if SettingsPath were declared
    // below it, Load would see <c>SettingsPath == null</c> (still its default),
    // <see cref="File.Exists"/> would return false, and every saved setting
    // (HuggingFace token, cache directory, startup hint) would be silently
    // discarded on every launch. Keep this above any member that calls Load.
    private static readonly string SettingsPath = Path.Combine(
        Common.AppData.Root, "settings.json");

    /// <summary>Singleton instance; loaded lazily on first access and cached.</summary>
    public static Settings Current { get; } = Load();

    static Settings()
    {
        // Make sure the directory exists so Save() never throws on a missing dir.
        try { Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!); }
        catch { /* best-effort */ }
    }

    /// <summary>
    /// Hugging Face access token (hf_…). Optional — only needed for downloading
    /// private/gated repos. Never serialized: <see cref="Save"/> writes it to
    /// <see cref="ProtectedHuggingFaceToken"/> through DPAPI (bound to this
    /// user on this machine), so the settings file carries no working
    /// credential if it is copied or stolen. Leave empty for anonymous access
    /// to public repos.
    /// </summary>
    [JsonIgnore]
    public string HuggingFaceToken { get; set; } = "";

    /// <summary>
    /// DPAPI-protected form of <see cref="HuggingFaceToken"/> — the only
    /// representation ever written to settings.json. Written by
    /// <see cref="Save"/>; restored (best-effort, empty on any failure) by
    /// <see cref="Load"/>. Not for direct use.
    /// </summary>
    [JsonPropertyName("ProtectedHuggingFaceToken")]
    public string ProtectedHuggingFaceToken { get; set; } = "";

    /// <summary>
    /// Local directory where downloaded GGUF models are cached. Defaults to the
    /// standard Hugging Face cache (<c>%USERPROFILE%\.cache\huggingface\hub</c>)
    /// so models are shared with <c>llama.cpp</c> and other HF-aware tools.
    /// </summary>
    public string CacheDirectory { get; set; } =
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".cache", "huggingface", "hub");

    /// <summary>
    /// Port the local llama server listens on (default 9931). Read once at
    /// startup when the <see cref="Llama.LlamaManager"/> singleton is created
    /// (App.OnLaunched), so a changed value takes effect on the next app
    /// launch. Valid range: 1–65535; out-of-range values fall back to the
    /// default at startup.
    /// </summary>
    public int ServerPort { get; set; } = Llama.LlamaManager.DefaultServerPort;

    /// <summary>
    /// IPv4 address the llama server binds to (<c>--host</c>): the loopback
    /// <c>127.0.0.1</c> (the default, reachable only from this machine),
    /// <c>0.0.0.0</c> for every interface, or a specific interface's address
    /// from Settings → Llama. Read once at startup when the
    /// <see cref="Llama.LlamaManager"/> singleton is created, so a changed
    /// value takes effect on the next app launch — the app's own REST client
    /// follows the same address (loopback when the server binds all
    /// interfaces).
    /// </summary>
    public string ListenAddress { get; set; } = LlamaApp.Common.ListenAddresses.Localhost;

    /// <summary>
    /// User opt-in to require the server API key even on a loopback bind (the
    /// Settings → Llama checkbox; defense in depth so other local processes
    /// can't drive the server). A non-loopback <see cref="ListenAddress"/>
    /// always requires the key regardless of this flag — see
    /// <see cref="Common.ServerAuth.IsApiKeyRequired"/>. Applied on save: a
    /// running app-managed server is restarted with the new requirement (see
    /// <c>App.ApplyLlamaSettingsAsync</c> and
    /// <c>App.ResolveServerConfiguration</c>); otherwise it takes effect the
    /// next time the server starts. The flyout footer's lock glyph mirrors
    /// this state and copies the key.
    /// </summary>
    public bool RequireServerApiKey { get; set; }

    /// <summary>
    /// Key the app generates and hands to the llama server via the
    /// <c>LLAMA_API_KEY</c> environment variable
    /// when <see cref="ListenAddress"/> is not loopback, so a network-exposed
    /// server isn't an open control API. Reused across restarts (and across the
    /// switch back to a non-loopback bind) so an adopted server stays
    /// reachable. Empty for the default loopback bind, which needs no key.
    ///
    /// <para>Like <see cref="HuggingFaceToken"/>, never serialized:
    /// <see cref="Save"/> writes it to <see cref="ProtectedServerApiKey"/>
    /// through DPAPI (bound to this user on this machine), so a copied or
    /// stolen settings file carries no working credential. The server reads a
    /// materialized copy at launch (see <c>LlamaManager.StartServerAsync</c>);
    /// the key is a LAN access token for the model server — not a user
    /// identity credential — but it belongs behind the same door as the HF
    /// token.</para>
    /// </summary>
    [JsonIgnore]
    public string ServerApiKey { get; set; } = "";

    /// <summary>
    /// DPAPI-protected form of <see cref="ServerApiKey"/> — the only
    /// representation ever written to settings.json. Written by
    /// <see cref="Save"/>; restored (best-effort, empty on any failure) by
    /// <see cref="RestoreSecrets"/>. Not for direct use.
    /// </summary>
    [JsonPropertyName("ProtectedServerApiKey")]
    public string ProtectedServerApiKey { get; set; } = "";

    /// <summary>
    /// Seconds of idleness after which the llama server unloads the model from
    /// memory: 300 (5 min, the default), 900 (15 min), 3600 (1 hour), or -1
    /// (never). Five minutes is conservative by default so trying several
    /// models does not leave their GPU memory reserved indefinitely. Handed to
    /// the server as <c>--sleep-idle-seconds</c> at launch
    /// (see <see cref="Llama.LlamaManager.IdleUnloadSeconds"/>), so a changed
    /// value takes effect on the next server start. An idled-out model stays
    /// listed and wakes transparently on the next request.
    /// </summary>
    public int IdleUnloadSeconds { get; set; } = 300;

    /// <summary>
    /// Maximum number of models the llama server loads simultaneously in
    /// router mode. 0 (the default) bounds residency by memory instead of by
    /// count: the router keeps models loaded while their combined memory fits,
    /// always reserving a 1024 MiB margin — it does not mean unbounded memory
    /// use. Any positive value is an explicit cap on the number of models
    /// loaded at once. Handed to the server as <c>--models-max</c> at launch
    /// (see <see cref="Llama.LlamaManager.MaxLoadedModels"/>), so a changed
    /// value takes effect on the next server start.
    /// </summary>
    public int MaxLoadedModels { get; set; } = 0;

    /// <summary>
    /// KV cache quantization type for the key tensor, handed to the server as
    /// <c>--cache-type-k</c> at launch. One of <c>f32</c>, <c>f16</c>,
    /// <c>bf16</c>, <c>q8_0</c>, <c>q4_0</c>, <c>q4_1</c>, <c>iq4_nl</c>,
    /// <c>q5_0</c>, or <c>q5_1</c>. Defaults to <c>f16</c>, llama.cpp's own
    /// default; lower-precision types shrink the KV cache so a larger context
    /// fits in GPU memory. A changed value takes effect on the next server
    /// start.
    /// </summary>
    public string CacheTypeK { get; set; } = "f16";

    /// <summary>
    /// KV cache quantization type for the value tensor, handed to the server
    /// as <c>--cache-type-v</c> at launch. Same value set and default as
    /// <see cref="CacheTypeK"/>. K and V can be quantized independently.
    /// </summary>
    public string CacheTypeV { get; set; } = "f16";

    /// <summary>
    /// Free-form extra <c>llama serve</c> arguments, appended after the
    /// built-in flags so they can override them (llama.cpp honors the last
    /// occurrence). Stored exactly as typed — including newlines, which the
    /// tokenizer treats as whitespace — and split into argv tokens at launch
    /// (see <see cref="Common.ArgumentTokenizer.Tokenize"/>). Applies the
    /// next time the llama server starts; a bad flag makes the server exit
    /// with an error, which the app surfaces as the failure reason.
    /// </summary>
    public string CustomServeArguments { get; set; } = "";

    /// <summary>
    /// Whether the app launches the llama server with <c>--agent</c>,
    /// enabling llama.cpp's built-in agent tools and CORS proxy. Defaults to
    /// true. Set by the caller (App.OnLaunched reads it from
    /// <c>Settings.Current.AgentModeEnabled</c>) and applied live via the
    /// post-save server restart. Only affects servers the app launches: an
    /// adopted already-running server keeps whatever arguments it was started
    /// with.
    /// </summary>
    public bool AgentModeEnabled { get; set; } = true;

    /// <summary>
    /// Whether Llama should launch automatically when the user signs in to
    /// Windows. The authoritative state is the presence of the startup
    /// shortcut managed by <see cref="StartupHelper"/> (in the user's Startup
    /// folder); this value is a persisted hint so the Settings checkbox can
    /// reflect intent on first open before re-reading the OS state.
    /// </summary>
    public bool LaunchAtStartup { get; set; } = false;

    /// <summary>
    /// Whether the one-time first-run hint ("Llama lives in the system
    /// tray; Alt+Space opens the chat overlay") has been shown. Persisted so
    /// the toast fires exactly once, on the first launch.
    /// </summary>
    public bool TrayHintShown { get; set; } = false;

    /// <summary>
    /// Whether the first-run onboarding is behind this install: set (and
    /// saved) when the onboarding window finishes or is closed, so a first
    /// run is taken through setup exactly once. The resolved state is
    /// authoritative for the onboarding gate (see
    /// <see cref="Views.OnboardingPresentation.ShouldShowOnboarding"/>):
    /// <c>false</c> in a file saved before the window closed resumes
    /// onboarding on the next launch. A settings file written before this
    /// flag existed counts as completed — see
    /// <see cref="ResolveOnboardingState"/>.
    /// </summary>
    public bool OnboardingCompleted { get; set; } = false;

    /// <summary>
    /// Whether this run started from a genuinely fresh install — no
    /// settings.json existed when <see cref="Load"/> ran, captured before any
    /// startup code could save one (the server API key and the tray hint both
    /// write the file during a first run; a marker read later would misread
    /// that fresh install as an upgrade and silently skip onboarding). Never
    /// serialized: it describes this load, not the install's durable state —
    /// <see cref="OnboardingCompleted"/> is the persisted form. Settled by
    /// <see cref="ResolveOnboardingState"/>.
    /// </summary>
    [JsonIgnore]
    public bool FreshInstall { get; private set; }

    /// <summary>
    /// Per-model context-length preferences chosen in the model details view,
    /// keyed by the server model id (<c>repo:quant</c>) — context length is a
    /// per-model choice, not a global one (a 1B model and a 70B model want very
    /// different defaults). Applied as <c>ctx_size</c> on the next
    /// <c>/models/load</c> (see <see cref="Llama.LlamaManager.LoadModelAsync"/>).
    /// </summary>
    public Dictionary<string, int> ModelContextLengths { get; set; } = new();

    /// <summary>
    /// Per-model speculative-decoding draft heads, keyed by the server model
    /// id (<c>repo:quant</c>): the value is the llama.cpp <c>--spec-type</c>
    /// token (<c>draft-dflash</c>, <c>draft-dspark</c>, <c>draft-mtp</c>), or
    /// an empty string for "checked, the repo ships none" (a negative cache
    /// so the Hub isn't re-queried on every session). Detected from the
    /// repo's file listing (see <see cref="Common.DraftHeads"/>) when the
    /// model is downloaded and for cached models at startup; rendered into
    /// the <c>--models-preset</c> INI so the server downloads and wires the
    /// sidecar at the model's next load. Models that ship no head carry no
    /// spec decoding — the setting is not user-editable.
    /// </summary>
    public Dictionary<string, string> ModelSpeculativeTypes { get; set; } = new();

    /// <summary>
    /// Folders enrolled for model discovery (Settings → General → Model
    /// folders): places the user already keeps GGUF models — another drive,
    /// a private stash — scanned recursively and surfaced as loadable models
    /// without copying or moving anything (each discovery becomes a
    /// <c>model = path</c> section in the llama server's <c>--models-preset</c>
    /// INI). Kept strictly separate from <see cref="CacheDirectory"/> — that
    /// stays where llama downloads its models, and cache contents are never
    /// scanned from here (enrolling %LOCALAPPDATA% must not duplicate the
    /// cache). Paths as given by the folder picker; missing folders are
    /// skipped at scan time. Takes effect at the next server start, and
    /// immediately (preset reload) when changed while the server runs.
    /// </summary>
    public List<string> ModelFolders { get; set; } = [];

    private static Settings Load()
    {
        // Captured BEFORE anything can save: startup code (the server API
        // key, the tray hint) writes settings.json during a first run, so a
        // marker read later would misread that fresh install as an upgrade
        // and silently skip onboarding.
        var settingsFileExisted = File.Exists(SettingsPath);
        try
        {
            if (settingsFileExisted)
            {
                var json = File.ReadAllText(SettingsPath);
                // One parse: deserialization and the legacy-secret migration
                // read from the same JsonDocument.
                using var doc = JsonDocument.Parse(json);
                var s = doc.RootElement.Deserialize(SettingsJsonContext.Default.Settings);
                if (s != null)
                {
                    RestoreSecrets(s, doc.RootElement);
                    var state = ResolveOnboardingState(
                        settingsFileExisted, OnboardingFlagInFile(doc.RootElement));
                    s.FreshInstall = state.FreshInstall;
                    s.OnboardingCompleted = state.OnboardingCompleted;
                    return s;
                }
            }
        }
        catch (Exception ex)
        {
            // Corrupt or unreadable settings — fall back to defaults rather than
            // crashing the app. The user can re-enter values in the Settings UI.
            Common.Log.Warn(ex, "settings load failed; using defaults");
        }
        // Defaults — but not for the onboarding state: an existing — even
        // corrupt — file belongs to an upgrade, whose user must never be
        // taken through onboarding (such a file has no readable flag, hence
        // the null).
        var defaults = new Settings();
        var fallback = ResolveOnboardingState(settingsFileExisted, onboardingFlagInFile: null);
        defaults.FreshInstall = fallback.FreshInstall;
        defaults.OnboardingCompleted = fallback.OnboardingCompleted;
        return defaults;
    }

    /// <summary>
    /// Pure onboarding-state decision behind <see cref="FreshInstall"/> and
    /// <see cref="OnboardingCompleted"/>, kept free of the file system so the
    /// migration/default rules are unit-testable.
    /// <paramref name="onboardingFlagInFile"/> is the completion flag as
    /// found in settings.json, or null when the file carries no such property
    /// — every file written before the flag existed, including one too
    /// corrupt to parse.
    ///
    /// <para>Rules: no settings file at all means a fresh install still owing
    /// onboarding; an existing file without the flag is an upgrade whose user
    /// is past first run; an explicit flag is honored as-is (<c>false</c> is a
    /// first run whose settings were saved before its onboarding window
    /// closed — onboarding then resumes on the next launch).</para>
    /// </summary>
    internal static (bool FreshInstall, bool OnboardingCompleted) ResolveOnboardingState(
        bool settingsFileExisted, bool? onboardingFlagInFile)
        => (FreshInstall: !settingsFileExisted,
            OnboardingCompleted: onboardingFlagInFile ?? settingsFileExisted);

    /// <summary>
    /// The <see cref="OnboardingCompleted"/> flag as written in a settings
    /// file, or null when the file has no such property (or holds a non-bool
    /// there). Internal for tests.
    /// </summary>
    internal static bool? OnboardingFlagInFile(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty(nameof(OnboardingCompleted), out var flag))
            return null;
        return flag.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null,
        };
    }

    /// <summary>
    /// Moves the token from the raw JSON into <see cref="HuggingFaceToken"/>:
    /// the DPAPI blob wins; a file written before the token was protected
    /// still carries the plaintext field and is migrated (and will be
    /// rewritten protected on the next <see cref="Save"/>). Best-effort — a
    /// blob that can't be decrypted (another machine/user, corruption) reads
    /// back as empty and the token is simply unset. Internal for tests.
    /// </summary>
    internal static void RestoreSecrets(Settings s, string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            RestoreSecrets(s, doc.RootElement);
        }
        catch (JsonException)
        {
            // Handled by Load's caller path — keep whatever deserialized.
        }
    }

    /// <summary>
    /// <see cref="RestoreSecrets(Settings, string)"/> against an already
    /// parsed document, so the settings load parses settings.json once.
    /// </summary>
    internal static void RestoreSecrets(Settings s, JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return;

        if (root.TryGetProperty("HuggingFaceToken", out var legacy) &&
                legacy.ValueKind == JsonValueKind.String)
            {
                var plaintext = legacy.GetString() ?? "";
                if (plaintext.Length > 0 && string.IsNullOrWhiteSpace(s.ProtectedHuggingFaceToken))
                    s.HuggingFaceToken = plaintext;
            }

            if (root.TryGetProperty("ProtectedHuggingFaceToken", out var blob) &&
                blob.ValueKind == JsonValueKind.String)
            {
                var plaintext = Common.SecretProtector.Unprotect(blob.GetString());
                if (plaintext.Length > 0)
                    s.HuggingFaceToken = plaintext;
            }

            // The server API key: same legacy-plaintext-then-blob order as the
            // token above. The plaintext "ServerApiKey" property predates
            // DPAPI protection; it is adopted only when no protected form
            // exists, and disappears from the file on the next Save (the
            // property is [JsonIgnore]).
            if (root.TryGetProperty("ServerApiKey", out var legacyKey) &&
                legacyKey.ValueKind == JsonValueKind.String)
            {
                var plaintext = legacyKey.GetString() ?? "";
                if (plaintext.Length > 0 && string.IsNullOrWhiteSpace(s.ProtectedServerApiKey))
                    s.ServerApiKey = plaintext;
            }

            if (root.TryGetProperty("ProtectedServerApiKey", out var keyBlob) &&
                keyBlob.ValueKind == JsonValueKind.String)
            {
                var plaintext = Common.SecretProtector.Unprotect(keyBlob.GetString());
                if (plaintext.Length > 0)
                    s.ServerApiKey = plaintext;
            }
    }

    /// <summary>
    /// Commits a validated settings-window draft: copies every field the
    /// settings window edits (token, cache directory, port, listen address,
    /// API-key requirement and key, idle unload, model cap, KV cache types,
    /// serve arguments, agent mode, startup hint, model folders) from
    /// <paramref name="draft"/> into this instance — and nothing else. State
    /// the window never touches (onboarding / tray-hint flags, per-model
    /// context lengths and speculative types, the DPAPI blobs
    /// <see cref="Save"/> maintains) keeps its current value. The window
    /// stages its controls into the draft and validates it BEFORE calling
    /// this, so a rejected or cancelled save never reaches the singleton —
    /// without this staging a failed save left half-applied values here that
    /// an unrelated later <see cref="Save"/> (e.g. a per-model context-length
    /// change) would persist as if the user had confirmed them.
    ///
    /// <para><see cref="ModelFolders"/> is replaced IN PLACE under its lock:
    /// the list is shared by reference with <see cref="Llama.LlamaManager"/>
    /// and scanned from background threads, so its identity must not change
    /// and a racing scan must not observe a half-written list.</para>
    /// </summary>
    internal void ApplyEditableFrom(Settings draft)
    {
        HuggingFaceToken = draft.HuggingFaceToken;
        CacheDirectory = draft.CacheDirectory;
        ServerPort = draft.ServerPort;
        ListenAddress = draft.ListenAddress;
        RequireServerApiKey = draft.RequireServerApiKey;
        ServerApiKey = draft.ServerApiKey;
        IdleUnloadSeconds = draft.IdleUnloadSeconds;
        MaxLoadedModels = draft.MaxLoadedModels;
        CacheTypeK = draft.CacheTypeK;
        CacheTypeV = draft.CacheTypeV;
        CustomServeArguments = draft.CustomServeArguments;
        AgentModeEnabled = draft.AgentModeEnabled;
        LaunchAtStartup = draft.LaunchAtStartup;
        lock (ModelFolders)
        {
            ModelFolders.Clear();
            ModelFolders.AddRange(draft.ModelFolders);
        }
    }

    /// <summary>
    /// Persists the current values to <c>settings.json</c> with the Hugging
    /// Face token and the server API key DPAPI-protected. Best-effort: a
    /// failure (e.g. disk full) is swallowed and returns false rather than
    /// surfacing in the UI flow.
    /// </summary>
    public bool Save()
    {
        try
        {
            ProtectedHuggingFaceToken = Common.SecretProtector.Protect(HuggingFaceToken);
            ProtectedServerApiKey = Common.SecretProtector.Protect(ServerApiKey);
            // The three collections below are shared BY REFERENCE with
            // background readers/writers (LlamaManager's INI renderer and
            // folder scan, the draft-head poller — see
            // DraftHeadDetection.Apply's lock note), and the serializer
            // traverses them. Save takes the same per-collection locks those
            // sites use, in declaration order (no lock holder ever acquires
            // another, so nesting here is deadlock-free). Without this, a
            // mutation racing the serialization failed the whole save to a
            // caught "collection was modified".
            string json;
            lock (ModelContextLengths)
            lock (ModelSpeculativeTypes)
            lock (ModelFolders)
                json = JsonSerializer.Serialize(this, SettingsJsonContext.Default.Settings);
            File.WriteAllText(SettingsPath, json);
            return true;
        }
        catch (Exception ex)
        {
            Common.Log.Warn(ex, "settings save failed");
            return false;
        }
    }
}