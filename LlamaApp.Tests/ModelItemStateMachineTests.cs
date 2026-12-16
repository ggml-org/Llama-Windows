using LlamaApp.Common;
using LlamaApp.Llama;
using LlamaApp.Views;
using Xunit;

namespace LlamaApp.Tests;

/// <summary>
/// Unit tests for the <see cref="ModelItem"/> row state machine — the derived
/// glyph-visibility properties that drive the Available-row action cell
/// (play / download ring / load ring / open / pause-resume / failure
/// affordance), the download-progress captions, the change notifications,
/// and the display-name / server-id helpers.
///
/// These only touch pure managed logic: no XAML objects (SvgImageSource etc.)
/// are instantiated, so they run in a plain test host.
/// </summary>
public class ModelItemStateMachineTests
{
    // ----- Glyph visibility state machine ----------------------------------

    [Fact]
    public void Default_State_Shows_Play_Glyph()
    {
        var item = new ModelItem();

        Assert.True(item.PlayGlyphVisible);
        Assert.False(item.ProgressRingVisible);
        Assert.False(item.LoadingRingVisible);
        Assert.False(item.OpenGlyphVisible);
    }

    [Fact]
    public void Downloading_Shows_Progress_Ring_And_Hides_Play()
    {
        var item = new ModelItem { IsDownloading = true };

        Assert.True(item.ProgressRingVisible);
        Assert.False(item.PlayGlyphVisible);
        Assert.False(item.LoadingRingVisible);
        Assert.False(item.OpenGlyphVisible);
    }

    [Fact]
    public void Loading_Shows_Loading_Ring()
    {
        var item = new ModelItem { IsLoading = true };

        Assert.True(item.LoadingRingVisible);
        Assert.False(item.PlayGlyphVisible);
        Assert.False(item.ProgressRingVisible);
        Assert.False(item.OpenGlyphVisible);
    }

    [Fact]
    public void Download_Takes_Priority_Over_Load()
    {
        // A row that's mid-download shows the download ring even if a load
        // request is also in flight (a model can't load before it's cached).
        var item = new ModelItem { IsDownloading = true, IsLoading = true };

        Assert.True(item.ProgressRingVisible);
        Assert.False(item.LoadingRingVisible);
    }

    [Fact]
    public void Loaded_Shows_Open_Glyph()
    {
        var item = new ModelItem { IsLoaded = true };

        Assert.True(item.OpenGlyphVisible);
        Assert.False(item.PlayGlyphVisible);
        Assert.False(item.ProgressRingVisible);
        Assert.False(item.LoadingRingVisible);
    }

    [Fact]
    public void Failed_Download_Hides_Play_Glyph()
    {
        // Regression: a failed row must show the warning + retry affordance,
        // not the play glyph — the model isn't fully cached, so loading it
        // would just be rejected by the server.
        var item = new ModelItem { DownloadFailed = true };

        Assert.False(item.PlayGlyphVisible);

        item.DownloadFailed = false;
        Assert.True(item.PlayGlyphVisible);
    }

    // ----- Cancel-download button visibility -------------------------------

    [Fact]
    public void Cancel_Button_Hidden_When_Idle()
    {
        var item = new ModelItem();
        Assert.False(item.CancelDownloadVisible);
    }

    [Fact]
    public void Cancel_Button_Shown_Only_For_App_Driven_Downloads()
    {
        // An externally-triggered download (WebUI / CLI) has no cancellation
        // source — the button must hide rather than offer a no-op cancel.
        var item = new ModelItem { IsDownloading = true };
        Assert.False(item.CancelDownloadVisible);

        // The driver assigns the source when the download starts...
        item.DownloadCancellation = new CancellationTokenSource();
        Assert.True(item.CancelDownloadVisible);

        // ...and clears it when the download ends (before IsDownloading flips).
        item.DownloadCancellation = null;
        Assert.False(item.CancelDownloadVisible);
    }

    [Fact]
    public void Cancel_Button_Hides_When_Download_Ends()
    {
        var item = new ModelItem
        {
            IsDownloading = true,
            DownloadCancellation = new CancellationTokenSource(),
        };
        Assert.True(item.CancelDownloadVisible);

        item.IsDownloading = false;
        Assert.False(item.CancelDownloadVisible);
    }

    [Fact]
    public void DownloadCancellation_Raises_Cancel_Visibility_Notification()
    {
        var item = new ModelItem { IsDownloading = true };
        var raised = new List<string?>();
        item.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        item.DownloadCancellation = new CancellationTokenSource();
        Assert.Contains(nameof(ModelItem.CancelDownloadVisible), raised);

        raised.Clear();
        item.DownloadCancellation = null;
        Assert.Contains(nameof(ModelItem.CancelDownloadVisible), raised);
    }

    [Fact]
    public void IsDownloading_Raises_Cancel_Visibility_Notification()
    {
        var item = new ModelItem();
        var raised = new List<string?>();
        item.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        item.IsDownloading = true;
        Assert.Contains(nameof(ModelItem.CancelDownloadVisible), raised);
    }

    // ----- Pause / resume state machine ------------------------------------

    [Fact]
    public void Pausing_A_Download_Swaps_The_Ring_For_The_Resume_Glyph()
    {
        // The pause click sets DownloadPaused and cancels; the driver's
        // cancellation unwind then clears IsDownloading (see
        // MainWindow.LocalModelPauseDownload_Click / DownloadAndLaunchAsync).
        var item = new ModelItem
        {
            IsDownloading = true,
            DownloadCancellation = new CancellationTokenSource(),
        };

        item.DownloadPaused = true;       // pause click
        item.IsDownloading = false;       // cancellation unwound
        item.DownloadCancellation = null; // driver's finally

        Assert.True(item.ResumeDownloadVisible);
        Assert.False(item.ProgressRingVisible);
        Assert.False(item.PlayGlyphVisible);
        Assert.True(item.CancelDownloadVisible); // abandon affordance stays
    }

    [Fact]
    public void Restarted_Incomplete_Download_Shows_Resume_Not_Run()
    {
        var item = new ModelItem();
        var serverModel = new LlamaManager.ServerModel
        {
            Id = "org/repo:Q4_K_M",
            Status = "incomplete",
        };

        MainWindow.SeedServerState(item, serverModel);

        Assert.True(item.PendingFirstDownload);
        Assert.True(item.DownloadPaused);
        Assert.True(item.ResumeDownloadVisible);
        Assert.True(item.CancelDownloadVisible); // abandoning deletes the partial
        Assert.False(item.PlayGlyphVisible);     // a partial GGUF cannot be loaded
        Assert.False(item.IsDownloading);
        Assert.False(item.IsLoaded);
    }

    [Fact]
    public void Restarted_Complete_Model_Remains_Runnable()
    {
        var item = new ModelItem();
        MainWindow.SeedServerState(item, new LlamaManager.ServerModel
        {
            Id = "org/repo:Q4_K_M",
            Status = "unloaded",
        });

        Assert.False(item.PendingFirstDownload);
        Assert.False(item.DownloadPaused);
        Assert.True(item.PlayGlyphVisible);
        Assert.False(item.ResumeDownloadVisible);
    }

    // ----- Delete affordance ------------------------------------------------

    [Fact]
    public void SeedServerState_Copies_Source_And_CanRemove()
    {
        var item = new ModelItem();
        MainWindow.SeedServerState(item, new LlamaManager.ServerModel
        {
            Id = "org/repo:Q4_K_M",
            Status = "unloaded",
            Source = "cache",
            CanRemove = true,
        });

        Assert.Equal("cache", item.Source);
        Assert.True(item.CanRemove);

        var presetItem = new ModelItem();
        MainWindow.SeedServerState(presetItem, new LlamaManager.ServerModel
        {
            Id = "org/repo:Q8_0",
            Status = "unloaded",
            Source = "preset",
            CanRemove = false,
        });

        Assert.Equal("preset", presetItem.Source);
        Assert.False(presetItem.CanRemove);
    }

    [Fact]
    public void SeedServerState_Copies_IsLoading()
    {
        // The row's own flags gate the delete affordance and the delete
        // flow's idle re-check — a model the server is still loading must not
        // arrive on a row that looks idle.
        var loading = new ModelItem();
        MainWindow.SeedServerState(loading, new LlamaManager.ServerModel
        {
            Id = "org/repo:Q4_K_M",
            Status = "loading",
        });

        Assert.True(loading.IsLoading);

        var idle = new ModelItem();
        MainWindow.SeedServerState(idle, new LlamaManager.ServerModel
        {
            Id = "org/repo:Q8_0",
            Status = "unloaded",
        });

        Assert.False(idle.IsLoading);
    }

    [Fact]
    public void DeleteVisible_By_Default()
    {
        var item = new ModelItem();

        Assert.True(item.DeleteAvailable);
        Assert.True(item.DeleteVisible);
    }

    [Fact]
    public void DeleteVisible_Hidden_When_Delete_Is_Not_Available()
    {
        var item = new ModelItem { DeleteAvailable = false };

        Assert.False(item.DeleteVisible);
    }

    [Fact]
    public void DeleteVisible_Hidden_While_The_Model_Is_Loaded()
    {
        // Delete shares the play glyph's slot conditions: a loaded row shows
        // the open glyph instead, so its action cell must not offer delete.
        var item = new ModelItem { IsLoaded = true };

        Assert.False(item.PlayGlyphVisible);
        Assert.False(item.DeleteVisible);
    }

    [Fact]
    public void DeleteAvailable_Raises_DeleteVisible_Notification()
    {
        var item = new ModelItem();
        var raised = new List<string?>();
        item.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        item.DeleteAvailable = false;

        Assert.Contains(nameof(ModelItem.DeleteVisible), raised);
    }

    // ----- Draft-head suppression during delete -----------------------------

    [Fact]
    public void DraftHeadDetection_Suppression_Is_Reference_Counted()
    {
        // A delete flow Suppresses the model id for its whole choreography,
        // and nested flows must not release that gate early — suppression is
        // reference-counted: two Suppress calls take two Unsuppress calls
        // before the id is free again. Pure gate state: no settings are read
        // or written.
        var id = "draft-suppress-" + Guid.NewGuid().ToString("N");

        DraftHeadDetection.Suppress(id);
        DraftHeadDetection.Suppress(id);
        Assert.True(DraftHeadDetection.IsSuppressed(id));

        DraftHeadDetection.Unsuppress(id);
        Assert.True(DraftHeadDetection.IsSuppressed(id)); // one Suppress still holds it

        DraftHeadDetection.Unsuppress(id);
        Assert.False(DraftHeadDetection.IsSuppressed(id));
    }

    [Fact]
    public void DraftHeadDetection_MarkDeleted_Keeps_The_Id_Suppressed_After_Release()
    {
        // A landed delete releases the flow's hold (Unsuppress) but keeps the
        // gate up for the router's lag: the file is gone while the poller may
        // still re-report the model briefly. MarkDeleted records the
        // completion — the id stays suppressed after the release, so a racing
        // detection cannot repopulate the settings the delete just pruned.
        // Pure gate state: no settings are read or written.
        var id = "draft-deleted-" + Guid.NewGuid().ToString("N");

        DraftHeadDetection.Suppress(id);   // the delete flow takes the hold
        DraftHeadDetection.Unsuppress(id); // ... and releases it when done
        Assert.False(DraftHeadDetection.IsSuppressed(id));

        DraftHeadDetection.MarkDeleted(id); // the landed delete keeps the gate
        Assert.True(DraftHeadDetection.IsSuppressed(id));

        // Through the completion window ApplyCore stays a no-op: neither the
        // temp dictionary nor the save callback moves.
        var dict = new Dictionary<string, string>();
        var saves = 0;
        Assert.False(DraftHeadDetection.ApplyCore(dict, id, "mtp", () => saves++));
        Assert.Empty(dict);
        Assert.Equal(0, saves);
    }

    [Fact]
    public void DraftHeadDetection_ApplyCore_Is_A_No_Op_While_Suppressed()
    {
        // A delete prunes the model's preset entry while it runs, so the
        // draft-head poller must not repopulate the spec entry mid-delete.
        // With the dictionary injected (a temp one — no real Settings here)
        // the write is refused: neither the dict nor the save callback moves.
        var id = "draft-apply-" + Guid.NewGuid().ToString("N");
        var dict = new Dictionary<string, string>();
        var saves = 0;

        DraftHeadDetection.Suppress(id);
        try
        {
            Assert.False(DraftHeadDetection.ApplyCore(dict, id, "mtp", () => saves++));
            Assert.Empty(dict);
            Assert.Equal(0, saves);
        }
        finally
        {
            DraftHeadDetection.Unsuppress(id);
        }
    }

    [Fact]
    public void DraftHeadDetection_ApplyCore_Records_The_SpecType_When_Free()
    {
        // Once no delete flow holds the id, the detection is recorded in the
        // the injected dictionary and the save runs exactly once.
        var id = "draft-apply-" + Guid.NewGuid().ToString("N");
        var dict = new Dictionary<string, string>();
        var saves = 0;

        Assert.True(DraftHeadDetection.ApplyCore(dict, id, "mtp", () => saves++));
        Assert.Equal("mtp", dict[id]);
        Assert.Equal(1, saves);
    }

    [Fact]
    public void DraftHeadDetection_Generation_Is_Per_Id_And_Moves_With_Suppress()
    {
        // A detection captures the id's generation before it starts and hands
        // it back at apply time; a delete flow that runs in between moves the
        // generation on (its Suppress is the first step), so the two can be
        // told apart. The counter is per id: one flow never invalidates
        // another model's in-flight detection. Pure gate state: no settings
        // are read or written.
        var id = "draft-gen-" + Guid.NewGuid().ToString("N");
        var other = "draft-gen-other-" + Guid.NewGuid().ToString("N");
        var captured = DraftHeadDetection.Generation(id);
        var otherCaptured = DraftHeadDetection.Generation(other);
        Assert.Equal(captured, DraftHeadDetection.Generation(id)); // stable while nothing happens

        DraftHeadDetection.Suppress(id);

        Assert.True(DraftHeadDetection.Generation(id) > captured);      // moved on
        Assert.Equal(otherCaptured, DraftHeadDetection.Generation(other)); // per id

        DraftHeadDetection.Unsuppress(id);
    }

    [Fact]
    public void DraftHeadDetection_ApplyCore_Refuses_A_Detection_Queued_Before_The_Delete()
    {
        // The racing-query shape: a Hub query captured the generation before
        // a delete ran; the delete moved the generation on and its hold is
        // gone again (the suppression window can lapse while the query is
        // still queued behind another one). The apply must answer for the
        // world it was queued in — refused, the injected dictionary untouched
        // — even though nothing suppresses the id anymore. Pure gate state:
        // no real Settings here.
        var id = "draft-stale-gen-" + Guid.NewGuid().ToString("N");
        var dict = new Dictionary<string, string>();
        var saves = 0;

        var queued = DraftHeadDetection.Generation(id); // captured when the detection started
        DraftHeadDetection.Suppress(id);               // the delete flow runs ...
        DraftHeadDetection.Unsuppress(id);             // ... and releases its hold again
        Assert.False(DraftHeadDetection.IsSuppressed(id)); // suppression is NOT what refuses this

        Assert.False(DraftHeadDetection.ApplyCore(dict, id, "mtp", () => saves++, queued));
        Assert.Empty(dict);
        Assert.Equal(0, saves);

        // A detection that captured the CURRENT generation still lands.
        Assert.True(DraftHeadDetection.ApplyCore(
            dict, id, "mtp", () => saves++, DraftHeadDetection.Generation(id)));
        Assert.Equal("mtp", dict[id]);
        Assert.Equal(1, saves);
    }

    [Fact]
    public async Task DraftHeadDetection_ApplyDetectedAsync_Refuses_A_Detection_Queued_Before_The_Delete()
    {
        // The three-argument overload binds the apply to the generation the
        // caller captured when its detection QUEUED (the download path passes
        // that one through), not to the apply's own entry: a delete running
        // in between moves the generation and must invalidate the answer
        // even though its hold is long released again. Driven over the
        // apply's injectable core — the one ApplyDetectedAsync delegates to
        // — with the settings write path swapped for injected stand-ins: a
        // temp dictionary, a counting save, a counting reload, and a LAZY
        // settings supplier standing in for Settings.Current itself (no real
        // Settings here). Resolving that supplier IS reaching the write
        // path, so the stale answer must not even resolve it: the pre-check
        // returns before Apply.
        var id = "draft-detected-" + Guid.NewGuid().ToString("N");

        var queued = DraftHeadDetection.Generation(id); // captured when the detection started
        DraftHeadDetection.Suppress(id);               // the delete flow runs ...
        DraftHeadDetection.Unsuppress(id);             // ... and releases its hold again
        Assert.False(DraftHeadDetection.IsSuppressed(id)); // suppression is NOT what refuses this

        var dict = new Dictionary<string, string>();
        var resolves = 0;
        var saves = 0;
        var reloads = 0;

        await DraftHeadDetection.ApplyDetectedCoreAsync(
            () => { resolves++; return dict; },
            () => saves++,
            () => { reloads++; return Task.CompletedTask; },
            id, Task.FromResult<string?>("mtp"), queued);

        // No Settings write path is reached: the settings supplier is never
        // resolved (the pre-check returns before Apply touches them), so
        // nothing is recorded, persisted or reloaded.
        Assert.Equal(0, resolves);
        Assert.Empty(dict);
        Assert.Equal(0, saves);
        Assert.Equal(0, reloads);

        // Control: the same call bound to the CURRENT generation does reach
        // the write path — the zeros above are the stale refusal, not a dead
        // harness.
        await DraftHeadDetection.ApplyDetectedCoreAsync(
            () => { resolves++; return dict; },
            () => saves++,
            () => { reloads++; return Task.CompletedTask; },
            id, Task.FromResult<string?>("mtp"), DraftHeadDetection.Generation(id));

        Assert.Equal("mtp", dict[id]);
        Assert.Equal(1, resolves);
        Assert.Equal(1, saves);
        Assert.Equal(1, reloads);
    }

    [Fact]
    public void DraftHeadDetection_MarkDeleted_Hands_The_Hold_Over_And_Moves_The_Generation()
    {
        // A LANDED delete: MarkDeleted releases the flow's active hold and
        // leaves the time-bounded completed hold instead (the router may
        // still re-report the model briefly), and the generation moves on
        // again — detections queued before the delete can never land after
        // it. Pure gate state: no settings are read or written.
        var id = "draft-gen-deleted-" + Guid.NewGuid().ToString("N");

        DraftHeadDetection.Suppress(id);  // the flow's live hold
        var midFlow = DraftHeadDetection.Generation(id);

        DraftHeadDetection.MarkDeleted(id); // ... handed over to the completed hold

        Assert.True(DraftHeadDetection.IsSuppressed(id)); // the completed hold is up
        Assert.True(DraftHeadDetection.Generation(id) > midFlow);

        // The completed hold survives the flow's paired release: a belt-and-
        // braces Unsuppress after the handover must not clear the gate the
        // landed delete set.
        DraftHeadDetection.Unsuppress(id);
        Assert.True(DraftHeadDetection.IsSuppressed(id));
    }

    [Fact]
    public void DraftHeadDetection_Unsuppress_Releases_The_Active_Hold()
    {
        // The delete flow's finally releases exactly the hold it took: when
        // nothing landed (no MarkDeleted carries the gate on), the id is
        // free again the moment the flow lets go.
        var id = "draft-release-" + Guid.NewGuid().ToString("N");

        DraftHeadDetection.Suppress(id);
        Assert.True(DraftHeadDetection.IsSuppressed(id));

        DraftHeadDetection.Unsuppress(id);
        Assert.False(DraftHeadDetection.IsSuppressed(id));
    }

    [Fact]
    public void Resume_Glyph_Hidden_When_Idle()
    {
        var item = new ModelItem();
        Assert.False(item.ResumeDownloadVisible);
    }

    [Fact]
    public void Resume_Glyph_Hides_While_The_Pause_Is_Racing_The_Download()
    {
        // Transitional state: the pause click set DownloadPaused but the
        // cancellation hasn't unwound yet — the ring is still up, so the
        // resume glyph must not double up in the same slot.
        var item = new ModelItem
        {
            IsDownloading = true,
            DownloadCancellation = new CancellationTokenSource(),
            DownloadPaused = true,
        };

        Assert.False(item.ResumeDownloadVisible);
        Assert.True(item.ProgressRingVisible);
    }

    [Theory]
    [InlineData(true, false, false)]  // load ring up
    [InlineData(false, true, false)]  // model loaded
    [InlineData(false, false, true)]  // failure affordance up
    public void Resume_Glyph_Hides_During_Transitional_States(bool isLoading, bool isLoaded, bool downloadFailed)
    {
        // A completion racing the pause could otherwise leave the resume
        // glyph up next to the load ring or the failure pair.
        var item = new ModelItem
        {
            DownloadPaused = true,
            IsLoading = isLoading,
            IsLoaded = isLoaded,
            DownloadFailed = downloadFailed,
        };

        Assert.False(item.ResumeDownloadVisible);
    }

    [Fact]
    public void Pause_Requires_An_App_Driven_Download_In_Flight()
    {
        var item = new ModelItem();
        Assert.False(item.CanPauseDownload); // idle

        // An externally-triggered download (WebUI / CLI) has no cancellation
        // source — the ring's pause button disables rather than offering a
        // no-op pause (same rule as the cancel button).
        item.IsDownloading = true;
        Assert.False(item.CanPauseDownload);

        item.DownloadCancellation = new CancellationTokenSource();
        Assert.True(item.CanPauseDownload);

        item.IsDownloading = false;
        Assert.False(item.CanPauseDownload);
    }

    [Fact]
    public void CanPauseDownload_Raises_Notifications_On_Both_Inputs()
    {
        var item = new ModelItem();
        var raised = new List<string?>();
        item.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        item.IsDownloading = true;
        Assert.Contains(nameof(ModelItem.CanPauseDownload), raised);

        raised.Clear();
        item.DownloadCancellation = new CancellationTokenSource();
        Assert.Contains(nameof(ModelItem.CanPauseDownload), raised);
    }

    [Fact]
    public void Cancel_Button_Stays_Visible_While_Paused()
    {
        // Paused: the cancel button abandons the partial download (the server
        // side is already stopped), so it must not hide with the ring.
        var item = new ModelItem
        {
            IsDownloading = true,
            DownloadCancellation = new CancellationTokenSource(),
        };

        item.DownloadPaused = true;
        item.IsDownloading = false;
        item.DownloadCancellation = null;

        Assert.True(item.CancelDownloadVisible);

        // Abandoning the partial returns the row to idle — the button hides.
        item.DownloadPaused = false;
        Assert.False(item.CancelDownloadVisible);
    }

    [Fact]
    public void Paused_Percent_Caption_Shows_The_Frozen_Completion()
    {
        var item = new ModelItem
        {
            IsDownloading = true,
            DownloadFraction = 0.42,
        };

        item.DownloadPaused = true;
        item.IsDownloading = false;

        Assert.True(item.PausedPercentTextVisible);
        Assert.Equal("42%", item.DownloadProgressText);
        // The ring's live caption hides with the ring.
        Assert.False(item.DownloadPercentTextVisible);
    }

    [Fact]
    public void Paused_Percent_Caption_Hides_Without_Known_Progress()
    {
        // Paused before the first byte count arrived — no "0%" caption.
        var item = new ModelItem { DownloadPaused = true };
        Assert.False(item.PausedPercentTextVisible);
    }

    [Fact]
    public void Paused_Subtitle_Shows_The_Paused_Marker()
    {
        var item = new ModelItem
        {
            Parameters = "20B",
            Size = "12.1 GB",
            IsDownloading = true,
            DownloadedBytes = 3_200_000_000,
            DownloadTotalBytes = 12_100_000_000,
        };

        item.DownloadPaused = true;
        item.IsDownloading = false;

        Assert.Equal("Paused", item.SubtitleText);
    }

    [Fact]
    public void Paused_Subtitle_Falls_Back_To_Size_When_Size_Unknown()
    {
        // Paused before the server reported a size — no bare "Paused" marker.
        var item = new ModelItem
        {
            Parameters = "20B",
            Size = "12.1 GB",
            DownloadPaused = true,
        };

        Assert.Equal("12.1 GB", item.SubtitleText);
    }

    [Fact]
    public void DownloadPaused_Raises_Derived_Property_Notifications()
    {
        var item = new ModelItem();
        var raised = new List<string?>();
        item.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        item.DownloadPaused = true;

        Assert.Contains(nameof(ModelItem.DownloadPaused), raised);
        Assert.Contains(nameof(ModelItem.PlayGlyphVisible), raised);
        Assert.Contains(nameof(ModelItem.ResumeDownloadVisible), raised);
        Assert.Contains(nameof(ModelItem.CancelDownloadVisible), raised);
        Assert.Contains(nameof(ModelItem.PausedPercentTextVisible), raised);
        Assert.Contains(nameof(ModelItem.SubtitleText), raised);
    }

    [Fact]
    public void Resuming_Restarts_The_Download_Ring()
    {
        // The resume click clears DownloadPaused and re-enters the download
        // driver, which reassigns the cancellation source (see
        // MainWindow.LocalModelResumeDownload_Click / DownloadAndLaunchAsync).
        var item = new ModelItem
        {
            DownloadPaused = true,
            DownloadFraction = 0.42,
            DownloadedBytes = 3_200_000_000,
            DownloadTotalBytes = 12_100_000_000,
        };

        item.DownloadPaused = false;
        item.IsDownloading = true;
        item.DownloadCancellation = new CancellationTokenSource();

        Assert.True(item.ProgressRingVisible);
        Assert.False(item.ResumeDownloadVisible);
        Assert.True(item.CanPauseDownload);
        Assert.False(item.PlayGlyphVisible);
    }

    [Fact]
    public void Abandoning_A_Paused_Download_Returns_The_Row_To_Play()
    {
        // Cancel while paused (see MainWindow.LocalModelCancelDownload_Click):
        // the partial is abandoned and every download counter resets.
        var item = new ModelItem
        {
            Parameters = "20B",
            Size = "12.1 GB",
            DownloadPaused = true,
            DownloadFraction = 0.42,
            DownloadedBytes = 3_200_000_000,
            DownloadTotalBytes = 12_100_000_000,
            DownloadBytesPerSecond = 45_000_000,
        };

        item.DownloadPaused = false;
        item.DownloadFraction = 0;
        item.DownloadedBytes = 0;
        item.DownloadTotalBytes = 0;
        item.DownloadBytesPerSecond = 0;

        Assert.True(item.PlayGlyphVisible);
        Assert.False(item.ResumeDownloadVisible);
        Assert.False(item.CancelDownloadVisible);
        Assert.False(item.PausedPercentTextVisible);
        Assert.Equal("12.1 GB", item.SubtitleText);
    }

    [Fact]
    public void Completion_Discards_A_Racing_Pause()
    {
        // The pause click landed just as the download finished — the driver's
        // completion path clears DownloadPaused (nothing left to resume) and
        // moves on to loading.
        var item = new ModelItem
        {
            IsDownloading = true,
            DownloadCancellation = new CancellationTokenSource(),
            DownloadPaused = true,
        };

        item.IsDownloading = false;
        item.DownloadPaused = false;
        item.IsLoading = true;

        Assert.False(item.ResumeDownloadVisible);
        Assert.True(item.LoadingRingVisible);
    }

    // ----- Load failure affordance -----------------------------------------

    [Fact]
    public void Failed_Load_Hides_Play_Glyph()
    {
        // A rejected load must show the warning + retry affordance, not the
        // play glyph — otherwise the failure is silent (the ring just vanishes).
        var item = new ModelItem { LoadFailed = true };

        Assert.False(item.PlayGlyphVisible);
        Assert.False(item.LoadingRingVisible);
        Assert.False(item.OpenGlyphVisible);

        item.LoadFailed = false;
        Assert.True(item.PlayGlyphVisible);
    }

    [Fact]
    public void LoadFailed_Raises_Play_Glyph_Notification()
    {
        var item = new ModelItem();
        var raised = new List<string?>();
        item.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        item.LoadFailed = true;

        // The UI swaps play ↔ warning+retry on this transition.
        Assert.Contains(nameof(ModelItem.LoadFailed), raised);
        Assert.Contains(nameof(ModelItem.PlayGlyphVisible), raised);
    }

    [Fact]
    public void Loading_Again_After_Failure_Shows_Ring_Not_Affordance()
    {
        // The retry path clears LoadFailed and sets IsLoading: the load ring
        // shows and the play glyph stays hidden.
        var item = new ModelItem { LoadFailed = true };

        item.LoadFailed = false;
        item.IsLoading = true;

        Assert.True(item.LoadingRingVisible);
        Assert.False(item.PlayGlyphVisible);
    }

    // ----- Download progress captions --------------------------------------

    [Fact]
    public void Deep_Link_Download_Is_Determinate_As_Soon_As_Total_Is_Known()
    {
        // Deep-link rows are populated by the external SSE watcher. Its first
        // useful report can be 0/total: that is determinate 0%, not a spinner.
        var item = new ModelItem { Name = "a/b", IsDownloading = true };

        Assert.True(item.IsIndeterminateDownload);
        Assert.False(item.DownloadPercentTextVisible);

        item.DownloadTotalBytes = 12_100_000_000;

        Assert.True(item.HasDeterminateDownload);
        Assert.False(item.IsIndeterminateDownload);
        Assert.True(item.DownloadPercentTextVisible);
        Assert.Equal("0%", item.DownloadProgressText);
        Assert.Contains("downloading 0%", item.RowAccessibleName);

        item.DownloadFraction = 0.5;

        Assert.False(item.IsIndeterminateDownload);
        Assert.True(item.DownloadPercentTextVisible);
    }

    [Fact]
    public void Progress_Percent_And_Text_Are_Derived_From_Fraction()
    {
        var item = new ModelItem { DownloadFraction = 0.423 };

        Assert.Equal(42.3, item.DownloadProgressPercent, precision: 3);
        Assert.Equal("42%", item.DownloadProgressText);
    }

    [Fact]
    public void Percent_Caption_Hides_When_Not_Downloading()
    {
        var item = new ModelItem { DownloadFraction = 0.5 };

        Assert.False(item.DownloadPercentTextVisible); // not downloading
    }

    // ----- Download detail line / subtitle ---------------------------------

    [Fact]
    public void Subtitle_Is_The_Size_At_Rest()
    {
        // The params ride in the row's chip, not in the subtitle.
        var item = new ModelItem { Parameters = "20B", Size = "12.1 GB" };
        Assert.Equal("12.1 GB", item.SubtitleText);
    }

    [Fact]
    public void Subtitle_Is_Empty_When_The_Size_Is_Unknown()
    {
        // An uncataloged model can lack a size — an empty subtitle, no
        // dangling separator.
        var item = new ModelItem { Parameters = "20B", Size = "" };
        Assert.Equal(string.Empty, item.SubtitleText);
    }

    [Fact]
    public void Subtitle_Shows_Download_Detail_While_Downloading()
    {
        var item = new ModelItem
        {
            Parameters = "20B",
            Size = "12.1 GB",
            IsDownloading = true,
            DownloadedBytes = 3_200_000_000,
            DownloadTotalBytes = 12_100_000_000,
            DownloadBytesPerSecond = 45_000_000,
        };

        // Speed + ETA only — the byte counts live in the progress ring.
        Assert.StartsWith("45 MB/s · ", item.SubtitleText);
        Assert.EndsWith("left", item.SubtitleText);

        // No speed estimate yet → an empty detail line (the ring alone
        // carries the progress).
        var noSpeed = new ModelItem
        {
            Parameters = "20B",
            Size = "12.1 GB",
            IsDownloading = true,
            DownloadTotalBytes = 12_100_000_000,
        };
        Assert.Equal(string.Empty, noSpeed.SubtitleText);

        // Size unknown yet → the rest subtitle stays (no "0 B of 0 B").
        var early = new ModelItem { Parameters = "20B", Size = "12.1 GB", IsDownloading = true };
        Assert.Equal("12.1 GB", early.SubtitleText);
    }

    [Fact]
    public void Subtitle_Returns_To_Size_When_Download_Ends()
    {
        var item = new ModelItem
        {
            Parameters = "20B",
            Size = "12.1 GB",
            IsDownloading = true,
            DownloadedBytes = 3_200_000_000,
            DownloadTotalBytes = 12_100_000_000,
        };

        item.IsDownloading = false;
        Assert.Equal("12.1 GB", item.SubtitleText);
    }

    [Fact]
    public void Byte_Updates_Raise_Subtitle_Notifications()
    {
        var item = new ModelItem { IsDownloading = true };
        var raised = new List<string?>();
        item.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        item.DownloadTotalBytes = 12_100_000_000;
        item.DownloadedBytes = 3_200_000_000;
        item.DownloadBytesPerSecond = 45_000_000;

        Assert.Contains(nameof(ModelItem.SubtitleText), raised);
        Assert.Contains(nameof(ModelItem.DownloadDetailText), raised);
    }

    // ----- Load progress captions -------------------------------------------

    [Fact]
    public void Load_Is_Indeterminate_Until_First_Progress_Event()
    {
        var item = new ModelItem { IsLoading = true };

        Assert.True(item.IsIndeterminateLoad);
        Assert.False(item.LoadPercentTextVisible);

        item.LoadFraction = 0.5;

        Assert.False(item.IsIndeterminateLoad);
        Assert.True(item.LoadPercentTextVisible);
    }

    [Fact]
    public void Load_Percent_And_Text_Are_Derived_From_Fraction()
    {
        var item = new ModelItem { LoadFraction = 0.423 };

        Assert.Equal(42.3, item.LoadProgressPercent, precision: 3);
        Assert.Equal("42%", item.LoadProgressText);
    }

    [Fact]
    public void Load_Percent_Caption_Hides_When_Not_Loading()
    {
        var item = new ModelItem { LoadFraction = 0.5 };

        Assert.False(item.LoadPercentTextVisible); // not loading
    }

    [Fact]
    public void IsLoading_Raises_Load_Progress_Notifications()
    {
        var item = new ModelItem();
        var raised = new List<string?>();
        item.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        item.IsLoading = true;

        // The ring swaps indeterminate ↔ determinate on this transition.
        Assert.Contains(nameof(ModelItem.IsIndeterminateLoad), raised);
        Assert.Contains(nameof(ModelItem.LoadPercentTextVisible), raised);
    }

    // ----- Change notifications --------------------------------------------

    [Fact]
    public void State_Changes_Raise_Derived_Property_Notifications()
    {
        var item = new ModelItem();
        var raised = new List<string?>();
        item.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        item.IsDownloading = true;

        Assert.Contains(nameof(ModelItem.IsDownloading), raised);
        Assert.Contains(nameof(ModelItem.PlayGlyphVisible), raised);
        Assert.Contains(nameof(ModelItem.ProgressRingVisible), raised);
        Assert.Contains(nameof(ModelItem.LoadingRingVisible), raised);
        Assert.Contains(nameof(ModelItem.OpenGlyphVisible), raised);
        Assert.Contains(nameof(ModelItem.IsIndeterminateDownload), raised);
        Assert.Contains(nameof(ModelItem.DownloadPercentTextVisible), raised);
    }

    [Fact]
    public void DownloadFailed_Raises_Play_Glyph_Notification()
    {
        var item = new ModelItem();
        var raised = new List<string?>();
        item.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        item.DownloadFailed = true;

        // The UI swaps play ↔ warning+retry on this transition.
        Assert.Contains(nameof(ModelItem.PlayGlyphVisible), raised);
        // The subtitle (headline vs. size) and the warning-dot tooltip track it too.
        Assert.Contains(nameof(ModelItem.SubtitleText), raised);
        Assert.Contains(nameof(ModelItem.DownloadFailureTooltip), raised);
    }

    // ----- Download-failure classification surfacing -----------------------

    [Fact]
    public void Failed_Row_With_Classified_Detail_Shows_Headline_And_Guidance_Tooltip()
    {
        var failure = DownloadFailureClassifier.Classify(401, null, null);
        var item = new ModelItem
        {
            Parameters = "20B",
            Size = "12.1 GB",
            DownloadFailureInfo = failure,
        };
        item.DownloadFailed = true;

        Assert.Equal(failure.Headline, item.SubtitleText);
        Assert.Contains(failure.Headline, item.DownloadFailureTooltip);
        Assert.Contains(failure.Guidance, item.DownloadFailureTooltip);
    }

    [Fact]
    public void Failed_Row_Tooltip_Includes_The_Raw_Detail_Verbatim()
    {
        const string detail = "GET failed (401): {\"error\":\"Repository Gated\"}";
        var failure = DownloadFailureClassifier.Classify(401, detail, null);
        var item = new ModelItem { DownloadFailureInfo = failure };
        item.DownloadFailed = true;

        Assert.Contains(detail, item.DownloadFailureTooltip);
    }

    [Fact]
    public void Clearing_DownloadFailed_Also_Clears_The_Classified_Detail()
    {
        var item = new ModelItem
        {
            Size = "12.1 GB",
            DownloadFailureInfo = DownloadFailureClassifier.Classify(404, null, null),
        };
        item.DownloadFailed = true;

        var raised = new List<string?>();
        item.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        item.DownloadFailed = false;

        Assert.Null(item.DownloadFailureInfo);
        Assert.Equal("12.1 GB", item.SubtitleText);
        Assert.Equal("Download failed", item.DownloadFailureTooltip);
        Assert.Contains(nameof(ModelItem.DownloadFailureInfo), raised);
        Assert.Contains(nameof(ModelItem.SubtitleText), raised);
        Assert.Contains(nameof(ModelItem.DownloadFailureTooltip), raised);
    }

    [Fact]
    public void Failed_Row_Without_Classification_Keeps_The_Plain_Tooltip_Label()
    {
        var item = new ModelItem();
        item.DownloadFailed = true;

        Assert.Equal("Download failed", item.DownloadFailureTooltip);
    }

    [Fact]
    public void Failed_Row_Without_Classification_Subtitle_Falls_Back_To_Size()
    {
        var item = new ModelItem { Size = "12.1 GB" };
        item.DownloadFailed = true;

        Assert.Equal("12.1 GB", item.SubtitleText);
    }

    [Fact]
    public void No_Op_Assignments_Do_Not_Raise()
    {
        var item = new ModelItem();
        var raised = new List<string?>();
        item.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        item.IsLoaded = false;      // already false
        item.IsDownloading = false; // already false

        Assert.Empty(raised);
    }

    [Fact]
    public void Fraction_Noise_Below_Granularity_Does_Not_Raise()
    {
        // The setter guards at 0.001 granularity so a high-frequency progress
        // stream doesn't flood the UI with no-op updates.
        var item = new ModelItem { DownloadFraction = 0.5 };
        var raised = new List<string?>();
        item.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        item.DownloadFraction = 0.5005; // below the 0.001 guard
        Assert.Empty(raised);

        item.DownloadFraction = 0.502; // above it
        Assert.Contains(nameof(ModelItem.DownloadProgressPercent), raised);
        Assert.Contains(nameof(ModelItem.DownloadProgressText), raised);
    }

    // ----- Display name / server id helpers --------------------------------

    [Theory]
    [InlineData("ggml-org/gpt-oss-20b-GGUF", "gpt-oss-20b-GGUF")]
    [InlineData("GPT-OSS 20B (mxfp4)", "GPT-OSS 20B (mxfp4)")]
    [InlineData("a/b/c", "c")]
    public void DisplayName_Takes_Last_Path_Segment(string name, string expected)
    {
        var item = new ModelItem { Name = name };
        Assert.Equal(expected, item.DisplayName);
    }

    [Fact]
    public void IModel_Name_Prefers_Repo_Name_Over_Display_Name()
    {
        var item = new ModelItem { Name = "GPT-OSS 20B (mxfp4)", RepoName = "ggml-org/gpt-oss-20b-GGUF" };
        Assert.Equal("ggml-org/gpt-oss-20b-GGUF", ((IModel)item).Name);

        var fallback = new ModelItem { Name = "some/name" };
        Assert.Equal("some/name", ((IModel)fallback).Name);
    }

    [Fact]
    public void Server_Model_Id_Appends_Quant_When_Present()
    {
        var withQuant = new ModelItem { RepoName = "ggml-org/gpt-oss-20b-GGUF", Quant = "mxfp4" };
        Assert.Equal("ggml-org/gpt-oss-20b-GGUF:mxfp4", ((IModel)withQuant).ServerModelId);

        var withoutQuant = new ModelItem { RepoName = "ggml-org/gpt-oss-20b-GGUF" };
        Assert.Equal("ggml-org/gpt-oss-20b-GGUF", ((IModel)withoutQuant).ServerModelId);
    }

    // ----- Row tooltip (name + description) --------------------------------

    [Fact]
    public void RowToolTip_Is_The_Name_When_No_Description()
    {
        var item = new ModelItem { Name = "GPT-OSS 20B (mxfp4)" };
        Assert.Equal("GPT-OSS 20B (mxfp4)", item.RowToolTip);
    }

    [Fact]
    public void RowToolTip_Appends_The_Description_On_A_Second_Line()
    {
        // The catalog's description was populated but bound nowhere — the
        // tooltip is how you tell what a model is before downloading it.
        var item = new ModelItem
        {
            Name = "GPT-OSS 20B (mxfp4)",
            Description = "OpenAI's open-weight reasoning model",
        };
        Assert.Equal("GPT-OSS 20B (mxfp4)\nOpenAI's open-weight reasoning model", item.RowToolTip);
    }

    // ----- Logo resolution (null paths only — no SvgImageSource created) ----

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("unknown-brand")]
    public void ResolveLogo_Returns_Null_For_Null_Or_Unknown_Brand(string? brand)
    {
        Assert.Null(ModelItem.ResolveLogo(brand));
    }
}
