using LlamaApp.Common;
using LlamaApp.HuggingFace;

namespace LlamaApp;

/// <summary>
/// Detects the speculative-decoding draft heads models ship and wires them
/// into the llama server (issue #97, matching the Mac app).
///
/// <para><b>Why it matters:</b> a small draft head guesses several tokens
/// ahead and the main model verifies them in a single pass — generation gets
/// up to ~2x faster with identical output. Repos like
/// <c>ggml-org/Qwen3.8-27B-GGUF</c> ship <c>mtp-</c> and <c>dflash-</c>
/// sidecar GGUFs, but the server's on-demand download path only fetches the
/// main quant: draft sidecars are downloaded only when the child is given a
/// matching <c>--spec-type</c> (verified against llama.cpp's
/// <c>arg.cpp</c>/<c>download.cpp</c>). The app therefore detects the heads
/// itself — from the Hub repo's file listing — and records the matching
/// <c>spec-type</c> per model in <c>Settings.Current.ModelSpeculativeTypes</c>,
/// which the <c>--models-preset</c> INI renders for the router. At the
/// model's next load the child fetches the sidecar and drafts with it.</para>
///
/// <para><b>When it runs:</b> continuously — <see cref="StartWatching"/>
/// subscribes to the server's models poller, so any model that appears in
/// the server's list and hasn't been checked yet is detected within a poll
/// cycle. That covers app-initiated downloads (checked again below), models
/// downloaded from the WebUI in a browser, models cached before the feature
/// existed, and models adopted from an already-running server — no restart
/// needed. At an app-initiated download, the Hub query runs in parallel
/// with the download and the result is applied only on success (a spec entry
/// for a model that isn't in the HF cache would list a ghost model the
/// router can't load). Empty-string entries are a negative cache ("checked,
/// none shipped") so the Hub is not re-queried; a re-download re-checks.
/// Sidecars beside imported local models need no help: the server's
/// <c>--models-dir</c> scan wires them itself (<c>LLAMA_ARG_SPEC_DRAFT_MODEL</c>
/// in <c>preset.cpp:load_from_models_dir</c>).</para>
///
/// <para>A head detected for a model that is <i>already loaded</i> missed
/// its load — the user is offered a one-click reload (unload + load) that
/// engages it immediately, instead of silently waiting for the next
/// load.</para>
///
/// <para>All failures are best-effort and logged: detection must never block
/// or fault the poller, a download, a load, or startup.</para>
/// </summary>
internal static class DraftHeadDetection
{
    /// <summary>Serializes Hub queries so a burst of unknown models (an
    /// adopted server with a large cache) doesn't stampede the Hub.</summary>
    private static readonly SemaphoreSlim Gate = new(1, 1);

    /// <summary>Model ids with a detection in flight (avoid duplicate
    /// queries when the poller re-fires mid-detection).</summary>
    private static readonly HashSet<string> InFlight = [];

    /// <summary>Ids whose last detection FAILED (no answer recorded) and
    /// when — the watcher backs off instead of re-querying the Hub on every
    /// poll tick while it's unreachable. A success clears the entry.</summary>
    private static readonly Dictionary<string, DateTimeOffset> FailedAt = [];
    private static readonly TimeSpan FailureBackoff = TimeSpan.FromMinutes(10);
    private static readonly Lock InFlightLock = new();

    /// <summary>Ids a delete flow currently OWNS (mid-choreography), with the
    /// number of flows holding each: while an id has a holder the watcher
    /// skips it and <see cref="Apply"/> refuses to write — a detection racing
    /// a delete would repopulate the settings entry the delete just pruned
    /// and reload the presets it is draining. Reference-counted, so
    /// overlapping flows release correctly (two Suppress calls take two
    /// releases). Holds live exactly as long as their flow: only their own
    /// release — <see cref="Unsuppress"/> on abort, <see cref="MarkDeleted"/>
    /// on a landed delete — releases them; no snapshot, however partial, may
    /// erase a live hold. Guarded by <see cref="SuppressLock"/> (taken
    /// under <see cref="InFlightLock"/> by the watcher and under the settings
    /// dictionaries' locks by <see cref="ApplyCore"/>, never the other way
    /// round).</summary>
    private static readonly Dictionary<string, int> Active = new(StringComparer.Ordinal);

    /// <summary>Ids whose delete LANDED, and when (see
    /// <see cref="MarkDeleted"/>): the finished flow's time-bounded successor
    /// to its <see cref="Active"/> hold — a detection still in flight when
    /// the DELETE landed must not repopulate the pruned settings entry. A
    /// hold is released by expiry (the bounded leak: a delete that leaves the
    /// server's list EMPTY can never be confirmed by a snapshot, and a
    /// re-download must not stay suppressed forever) or by a non-empty
    /// snapshot that OMITS the id (that delete is confirmed gone). A snapshot
    /// that still lists it keeps the hold — the snapshot may predate the
    /// delete, and a re-download of the same id rides out the remaining
    /// seconds. Same guard as <see cref="Active"/>.</summary>
    private static readonly Dictionary<string, DateTime> Completed = new(StringComparer.Ordinal);

    /// <summary>How long a <see cref="MarkDeleted"/> hold survives without a
    /// snapshot settling it (see <see cref="Completed"/>).</summary>
    private static readonly TimeSpan CompletedHold = TimeSpan.FromSeconds(60);

    private static readonly object SuppressLock = new();

    /// <summary>
    /// Per-id invalidation counters for in-flight detections: a detection
    /// captures its id's generation before querying the Hub and applies with
    /// it (see <see cref="Generation(string)"/>), and any bump
    /// (<see cref="Suppress"/>, <see cref="MarkDeleted"/>) between capture and
    /// apply makes that answer stale — it may describe a model a delete flow
    /// has since taken — and <see cref="ApplyCore"/> refuses the write. This
    /// closes the window no hold can: a Hub query queued BEFORE a delete can
    /// outlive every <see cref="Active"/>/<see cref="Completed"/> hold, and a
    /// snapshot that settles a hold says nothing about what that query saw.
    /// Guarded by <see cref="SuppressLock"/>.</summary>
    private static readonly Dictionary<string, long> Generations = new(StringComparer.Ordinal);

    private static bool _watching;

    /// <summary>
    /// Takes one hold on a model id for a delete flow (see
    /// <see cref="Active"/>) and bumps the id's
    /// <see cref="Generation(string)"/>, invalidating every detection already
    /// in flight for it. The caller MUST pair it with exactly one release:
    /// <see cref="Unsuppress"/> when the flow ends without deleting, or
    /// <see cref="MarkDeleted"/> when the delete lands (which carries the
    /// gate on, time-bounded).
    /// </summary>
    public static void Suppress(string modelId)
    {
        lock (SuppressLock)
        {
            BumpGeneration(modelId);
            Active[modelId] = Active.TryGetValue(modelId, out var holders)
                ? holders + 1
                : 1;
        }
    }

    /// <summary>Releases one <see cref="Suppress"/> hold; the id resumes only
    /// once its last holder lets go.</summary>
    public static void Unsuppress(string modelId)
    {
        lock (SuppressLock)
        {
            if (!Active.TryGetValue(modelId, out var holders)) return;
            if (holders <= 1) Active.Remove(modelId);
            else Active[modelId] = holders - 1;
        }
    }

    /// <summary>
    /// Records a LANDED delete and hands the flow's hold over to the
    /// time-bounded <see cref="Completed"/> one: the active hold is released
    /// HERE — the either/or counterpart of <see cref="Unsuppress"/> (a flow
    /// calls exactly one of the two, so the id is never uncovered in
    /// between) — but a detection still in flight (or one a racing poll
    /// re-queues) must not repopulate the settings entry the delete just
    /// pruned: the id stays suppressed until a snapshot settles it (see
    /// <see cref="Completed"/>). Bumps the id's
    /// <see cref="Generation(string)"/> too, so a detection that predates the
    /// delete can never land, however the timings work out.
    /// </summary>
    public static void MarkDeleted(string modelId)
    {
        lock (SuppressLock)
        {
            if (Active.TryGetValue(modelId, out var holders))
            {
                if (holders <= 1) Active.Remove(modelId);
                else Active[modelId] = holders - 1;
            }
            Completed[modelId] = DateTime.UtcNow;
            BumpGeneration(modelId);
        }
    }

    /// <summary>
    /// The current invalidation generation of a model id (see
    /// <see cref="Generations"/>). A detection captures it before its Hub
    /// query and passes it to the apply — a generation that has moved means a
    /// delete flow took the id (<see cref="Suppress"/>) or landed on it
    /// (<see cref="MarkDeleted"/>) since, and the answer must not be
    /// persisted.
    /// </summary>
    internal static long Generation(string modelId)
    {
        lock (SuppressLock)
            return Generations.TryGetValue(modelId, out var gen) ? gen : 0;
    }

    /// <summary>Advances the id's <see cref="Generation(string)"/>. Caller
    /// holds <see cref="SuppressLock"/>.</summary>
    private static void BumpGeneration(string modelId)
    {
        var gen = Generations.TryGetValue(modelId, out var current) ? current + 1 : 1;
        Generations[modelId] = gen;
    }

    /// <summary>Whether a delete flow owns <paramref name="modelId"/> —
    /// live (<see cref="Active"/>) or recently landed
    /// (<see cref="Completed"/>).</summary>
    internal static bool IsSuppressed(string modelId)
    {
        lock (SuppressLock)
        {
            if (Active.TryGetValue(modelId, out var holders) && holders > 0) return true;
            return Completed.TryGetValue(modelId, out var at) &&
                DateTime.UtcNow - at < CompletedHold;
        }
    }

    /// <summary>
    /// Subscribes to the server's models poller: every published snapshot
    /// (change-gated: the event fires when the model list or a load state
    /// changes, plus a slow heartbeat) that carries
    /// a not-yet-checked model id (an owner/repo shape with no entry in the
    /// settings — including the empty negative cache) triggers one detection
    /// for it. Safe to call once per app session; later calls are no-ops.
    /// The poller fires from a background thread, so the handler must never
    /// touch UI state directly (the nudge toast is post-safe).
    /// </summary>
    public static void StartWatching()
    {
        if (_watching) return;
        _watching = true;
        Llama.LlamaManager.Shared.ModelsChanged += OnModelsChanged;
    }

    private static async void OnModelsChanged(
        object? sender, IReadOnlyList<Llama.LlamaManager.ServerModel> snapshot)
    {
        try
        {
            var unknown = new List<(string Id, bool IsLoaded, long Gen)>();
            lock (InFlightLock)
            {
                lock (SuppressLock)
                {
                    // Release the FINISHED flows' holds (never the live
                    // ones). Expired holds are dead weight. A NON-empty
                    // snapshot settles the rest only for ids it OMITS — those
                    // are confirmed gone. An id it still lists keeps its hold:
                    // the snapshot may predate the delete (a poll begun before
                    // the DELETE, delivered after) or the same id may be a
                    // fresh re-download — either way the hold rides out to its
                    // expiry. An empty snapshot — the transient view while the
                    // server restarts — keeps them too.
                    var now = DateTime.UtcNow;
                    foreach (var id in Completed.Where(kv => now - kv.Value >= CompletedHold)
                                 .Select(kv => kv.Key).ToList())
                        Completed.Remove(id);
                    if (snapshot.Count > 0)
                    {
                        foreach (var id in Completed.Keys
                                     .Where(key => !snapshot.Any(m => m.Id == key)).ToList())
                            Completed.Remove(id);
                    }
                }
                foreach (var model in snapshot)
                {
                    if (IsSuppressed(model.Id)) continue;        // a delete flow owns it — nothing may repopulate its settings
                    if (!model.Id.Contains('/')) continue;       // a models-dir import: sidecars wire themselves
                    if (model.IsDownloading || model.IsIncomplete) continue;  // owned by the download path (an incomplete entry is just its retained partial) — it persists the entry only on success (a canceled download must leave no ghost INI section)
                    // Checked under the dictionary's own lock: the shared
                    // settings dictionary is mutated from the UI import/delete
                    // paths as well as Apply, and a read racing a write is
                    // undefined for Dictionary (see Apply's lock note).
                    bool alreadyKnown;
                    var specTypes = Settings.Current.ModelSpeculativeTypes;
                    lock (specTypes) alreadyKnown = specTypes.ContainsKey(model.Id);
                    if (alreadyKnown) continue;
                    if (InFlight.Contains(model.Id)) continue;
                    if (FailedAt.TryGetValue(model.Id, out var failedAt) &&
                        DateTimeOffset.UtcNow - failedAt < FailureBackoff) continue;
                    InFlight.Add(model.Id);
                    // The generation is captured at ENQUEUE time: a detection
                    // queued behind another's must not outlive the delete that
                    // invalidated it while it waited its turn — capturing when
                    // the query starts would read the post-delete generation
                    // and let a stale answer through (see Generations).
                    unknown.Add((model.Id, model.IsLoaded, Generation(model.Id)));
                }
            }
            if (unknown.Count == 0) return;

            foreach (var (id, _, gen) in unknown)
            {
                try
                {
                    var specType = await DetectAsync(id);
                    lock (InFlightLock)
                    {
                        if (specType is null)
                            FailedAt[id] = DateTimeOffset.UtcNow; // retry after the backoff, not the next tick
                        else
                            FailedAt.Remove(id);
                    }

                    // Apply (persist + preset reload) even when the detection
                    // predates the model's download completing: the model IS
                    // in the server's list by now (the poller said so), so
                    // the INI entry can't be a ghost.
                    if (specType is not null && Apply(id, specType, gen))
                        await Llama.LlamaManager.Shared.ReloadModelPresetsAsync();

                    // A model that is loaded — or still LOADING, its child
                    // already spawned without the spec-type — missed the
                    // head; offer the one-click reload. Re-read the freshest
                    // snapshot: the detection (a serial Hub query) may have
                    // taken seconds and the enqueued status is stale.
                    if (specType is { Length: > 0 } &&
                        Llama.LlamaManager.Shared.LastModelsSnapshot
                            .FirstOrDefault(m => m.Id == id) is { } current &&
                        (current.IsLoaded || current.IsLoading))
                        NotifyLoadedMissed(id);
                }
                finally
                {
                    lock (InFlightLock) InFlight.Remove(id);
                }
            }
        }
        catch (Exception ex)
        {
            Common.Log.Warn(ex, "draft-head watcher iteration failed");
        }
    }

    /// <summary>
    /// The one-click reload a "draft head found on a loaded model" nudge
    /// offers (and that the toast activation routes back to): unloads the
    /// model and loads it again, so the child respawns with the recorded
    /// spec-type and the sidecar. A generation in flight is served to
    /// completion by the server's graceful unload; a reload that fails (the
    /// server went down mid-way) is logged — the head still engages at the
    /// model's next ordinary load.
    /// </summary>
    public static async Task ReloadForDraftHeadsAsync(string modelId)
    {
        try
        {
            var mgr = Llama.LlamaManager.Shared;
            var item = new Views.ModelItem { Name = modelId, RepoName = modelId };
            Common.Log.Info($"draft heads: reloading '{modelId}' to engage its draft head");
            await mgr.UnloadModelAsync(item);

            // The router's unload is asynchronous — the child (and its status)
            // take a moment to go down, and a load issued too soon is rejected
            // with "model is already running" (verified live). Wait for the
            // poller to see the model neither loaded nor loading, bounded —
            // on a timeout the head still engages at the next ordinary load.
            for (var i = 0; i < 60; i++)
            {
                var current = mgr.LastModelsSnapshot.FirstOrDefault(m => m.Id == modelId);
                if (current is null || !(current.IsLoaded || current.IsLoading))
                    break;
                await Task.Delay(TimeSpan.FromMilliseconds(500));
            }

            if (!await mgr.LoadModelAsync(item))
                Common.Log.Warn($"draft heads: reload of '{modelId}' was rejected — the head engages at the model's next load");
        }
        catch (Exception ex)
        {
            Common.Log.Warn(ex, $"draft-head reload failed for '{modelId}'");
        }
    }

    /// <summary>
    /// Queries the repo's file listing and classifies its draft heads.
    /// Returns the spec-type token (<c>draft-dflash</c>, …), or the empty
    /// string when the repo ships none (the negative cache), or
    /// <c>null</c> when the listing failed (nothing is recorded — the next
    /// poller pass or session retries). Does NOT record anything — callers
    /// combine it with an apply decision, so a detection that races a failed
    /// or canceled download is never persisted.
    /// </summary>
    public static async Task<string?> DetectAsync(string modelId)
    {
        await Gate.WaitAsync();
        try
        {
            var repo = Common.DraftHeads.RepoFromModelId(modelId);
            var client = new HubClient(Settings.Current.HuggingFaceToken);
            var files = await client.ListRepoFilesAsync(repo);
            if (files.Count == 0)
                return null; // missing/gated repo or network failure — retry later

            var kind = Common.DraftHeads.DetectSidecar(files);
            if (kind is null)
            {
                Common.Log.Debug($"draft heads: '{repo}' ships none");
                return "";
            }

            var specType = Common.DraftHeads.SpecType(kind.Value);
            Common.Log.Info($"draft heads: '{repo}' ships a {kind.Value} head (spec-type={specType}) — " +
                            "speculative decoding will engage on the model's next load");
            return specType;
        }
        catch (Exception ex)
        {
            Common.Log.Warn(ex, $"draft-head detection failed for '{modelId}'");
            return null;
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>
    /// Persists a completed detection and reloads the server's model presets,
    /// so the model's next load drafts with the head. Awaiting the
    /// <paramref name="detection"/> task is safe even if it is still in
    /// flight — the Hub query bounds itself. The apply is generation-bound:
    /// a delete that lands while the query runs invalidates the answer (see
    /// <see cref="Generation(string)"/>). Fire-and-forget safe.
    /// </summary>
    public static Task ApplyDetectedAsync(string modelId, Task<string?> detection)
    {
        var gen = Generation(modelId); // captured at entry, before the await
        return ApplyDetectedAsync(modelId, detection, gen);
    }

    /// <summary>
    /// The two-argument <c>ApplyDetectedAsync</c> with the generation
    /// captured before the detection began — so a caller that starts the
    /// query itself (<see cref="DetectAndApplyAsync"/>) binds the apply to
    /// the moment BEFORE the query, not to the apply's own entry. A moved
    /// generation is decided BEFORE anything reads the settings, so a stale
    /// answer is discarded without touching them at all.
    /// </summary>
    internal static Task ApplyDetectedAsync(
        string modelId, Task<string?> detection, long expectedGeneration)
        => ApplyDetectedCoreAsync(
            () => Settings.Current.ModelSpeculativeTypes,
            () => Settings.Current.Save(),
            () => Llama.LlamaManager.Shared.ReloadModelPresetsAsync(),
            modelId, detection, expectedGeneration);

    /// <summary>
    /// <see cref="ApplyDetectedAsync(string, Task{string?}, long)"/> over
    /// injectable settings, saver and preset reload — internal so tests can
    /// drive the whole apply without writing the per-user settings (the same
    /// seam as <see cref="ApplyCore"/>). The suppliers are LAZY and resolved
    /// only after the null/stale pre-checks, so a stale answer never touches
    /// the settings at all. Fire-and-forget safe.
    /// </summary>
    internal static async Task ApplyDetectedCoreAsync(
        Func<Dictionary<string, string>> settings, Action save, Func<Task> reload,
        string modelId, Task<string?> detection, long expectedGeneration)
    {
        try
        {
            var specType = await detection;
            if (specType is null) return;
            if (expectedGeneration >= 0 && Generation(modelId) != expectedGeneration) return;
            if (ApplyCore(settings(), modelId, specType, save, expectedGeneration))
                await reload();
        }
        catch (Exception ex)
        {
            Common.Log.Warn(ex, $"draft-head apply failed for '{modelId}'");
        }
    }

    /// <summary>
    /// Detects the draft heads of one model and applies the result: the spec
    /// type is recorded in the settings (persisted) and the server's model
    /// presets are reloaded so the model's next load drafts with the head.
    /// Re-detects even when a cached answer exists — a re-download may have
    /// brought new sidecars. Fire-and-forget safe.
    /// </summary>
    public static Task DetectAndApplyAsync(string modelId)
    {
        var gen = Generation(modelId); // captured BEFORE the query starts
        return ApplyDetectedAsync(modelId, DetectAsync(modelId), gen);
    }

    /// <summary>
    /// Records the spec type, persisting the settings when it changed.
    /// Returns true when the value is new (the caller reloads the presets).
    /// </summary>
    internal static bool Apply(string modelId, string specType)
        => Apply(modelId, specType, expectedGeneration: -1);

    /// <summary>
    /// <see cref="Apply(string, string)"/> bound to the
    /// <see cref="Generation(string)"/> the detection captured before its Hub
    /// query: a generation that has moved (a delete flow took the id or
    /// landed on it since) makes the answer stale — it is discarded unpersisted.
    /// </summary>
    internal static bool Apply(string modelId, string specType, long expectedGeneration)
        => ApplyCore(Settings.Current.ModelSpeculativeTypes, modelId, specType,
            () => Settings.Current.Save(), expectedGeneration);

    /// <summary>
    /// <see cref="Apply(string, string)"/> over an injectable settings
    /// dictionary and saver — internal so tests can drive it without writing
    /// the per-user settings. The suppression check runs INSIDE the
    /// dictionary's lock: a delete's prune takes the same lock, so a check
    /// outside it could pass and then write the very entry the prune removed.
    /// An id a delete suppresses (see <see cref="Active"/> /
    /// <see cref="Completed"/>) is left untouched — as is an answer whose
    /// <paramref name="expectedGeneration"/> has moved (a delete intervened
    /// since the detection began; see <see cref="Generation(string)"/>, a
    /// negative generation disables that check). There is deliberately NO
    /// "still listed" gate: a first download is detected before the server
    /// lists it, and a snapshot is never proof a model is gone (or present).
    /// The settings dictionary is the same reference the server-launch path
    /// renders the INI from, so mutations take the dictionary's lock —
    /// LlamaManager's renderer snapshots under the same lock.
    /// </summary>
    internal static bool ApplyCore(
        Dictionary<string, string> dict, string modelId, string specType, Action save,
        long expectedGeneration = -1)
    {
        lock (dict)
        {
            if (IsSuppressed(modelId)) return false;
            if (expectedGeneration >= 0 && Generation(modelId) != expectedGeneration)
                return false;
            if (dict.TryGetValue(modelId, out var existing) && existing == specType)
                return false;
            dict[modelId] = specType;
        }
        save();
        return true;
    }

    /// <summary>
    /// Tells the user a loaded model's freshly detected draft head needs a
    /// reload to engage. Toasts are unavailable in some dev registrations —
    /// the log line carries the same information there.
    /// </summary>
    private static void NotifyLoadedMissed(string modelId)
    {
        Common.Log.Info($"draft heads: '{modelId}' is loaded without its draft head — a reload engages it");
        Notifications.Show("Faster drafting available",
            $"'{modelId}' supports speculative decoding — reload it and generation gets up to ~2x faster.",
            new ToastAction("Reload now",
                ("action", "reloadDraftHead"),
                ("id", modelId)));
    }
}
