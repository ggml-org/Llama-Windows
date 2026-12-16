using LlamaApp.Views;
using Xunit;

namespace LlamaApp.Tests;

/// <summary>
/// Unit tests for <see cref="MainWindow.DeleteWithPresetPruneAsync"/> — the
/// prune → save → restart → verify → delete → rollback choreography behind
/// the preset-masked cache row's delete. The settings prune is only safe when
/// the DELETE lands and the app-managed server re-reads the pruned preset:
/// the flow restarts before the DELETE (a stale preset with no app settings
/// still needs the server to drop it), verifies the restart really produced
/// a fresh removable model, and never DELETEs after a failed restart or
/// verification. Every outcome that does not land the DELETE puts the pruned
/// settings back — and restarts again while that is still possible, so the
/// server re-reads them. Every collaborator is a fake delegate that records
/// its calls — no server, no disk, no settings file.
/// </summary>
public sealed class ModelDeleteFlowTests
{
    private const string ModelId = "org/repo:Q4_K_M";

    private static readonly (int? Context, string? SpecType) SavedSettings = (1024, "mtp");

    /// <summary>
    /// Drives one choreography over counting fakes and records the call
    /// order, so a test can pin both how often each step ran and where the
    /// rollback happened. <c>save</c> reports whether persisting the pruned
    /// settings succeeded; <c>CanRestartVerdicts</c> scripts successive
    /// availability checks in order (default verdict: true), so a test can
    /// close the rollback restart while the initial check passes.
    /// </summary>
    private sealed class Recorder
    {
        public int Saves, Restores, CanRestarts, Restarts, Verifies, Deletes;
        public string? RestoredId;
        public (int? Context, string? SpecType)? Restored;
        public List<string> Events { get; } = [];
        public Queue<bool> CanRestartVerdicts { get; } = new();

        public Task<bool> RunAsync(
            bool prune = true, bool save = true, bool restart = true,
            bool verify = true, bool delete = true) =>
            MainWindow.DeleteWithPresetPruneAsync(
                ModelId,
                id => { Events.Add("snapshot"); return SavedSettings; },
                id => { Events.Add("prune"); return prune; },
                () => { Events.Add("save"); Saves++; return save; },
                (id, saved) => { Events.Add("restore"); RestoredId = id; Restored = saved; Restores++; },
                () =>
                {
                    Events.Add("can_restart");
                    CanRestarts++;
                    return Task.FromResult(
                        CanRestartVerdicts.Count > 0 ? CanRestartVerdicts.Dequeue() : true);
                },
                () => { Events.Add("restart"); Restarts++; return Task.FromResult(restart); },
                () => { Events.Add("verify"); Verifies++; return Task.FromResult(verify); },
                () => { Events.Add("delete"); Deletes++; return Task.FromResult(delete); });
    }

    [Fact]
    public async Task PruneRestartVerifyDelete_All_Land_The_Settings_Are_Saved_Once_And_Kept()
    {
        var rec = new Recorder();

        Assert.True(await rec.RunAsync());

        Assert.Equal(1, rec.Saves);
        Assert.Equal(0, rec.Restores);
        Assert.Equal(1, rec.CanRestarts);
        Assert.Equal(1, rec.Restarts);
        Assert.Equal(1, rec.Verifies);
        Assert.Equal(1, rec.Deletes);
        Assert.Equal(new[] { "snapshot", "prune", "save", "can_restart", "restart", "verify", "delete" }, rec.Events);
    }

    [Fact]
    public async Task A_Delete_Failure_After_A_Verified_Restart_Rolls_The_Prune_Back()
    {
        var rec = new Recorder();

        Assert.False(await rec.RunAsync(delete: false));

        Assert.Equal(2, rec.Saves);
        Assert.Equal(1, rec.Restores);
        // The rollback goes through the server again (still available), so it
        // re-reads the restored preset.
        Assert.Equal(2, rec.CanRestarts);
        Assert.Equal(2, rec.Restarts);
        Assert.Equal(1, rec.Verifies);
        Assert.Equal(1, rec.Deletes);
        // The rollback restores the snapshot of this very model's settings.
        Assert.Equal(ModelId, rec.RestoredId);
        Assert.Equal(SavedSettings, rec.Restored!.Value);
        Assert.Equal(new[] { "snapshot", "prune", "save", "can_restart", "restart", "verify", "delete", "restore", "save", "can_restart", "restart" },
            rec.Events);
    }

    [Fact]
    public async Task A_Restart_Failure_Rolls_The_Prune_Back_And_Skips_Verify_And_Delete()
    {
        // The DELETE is never attempted once the restart fails: it could
        // land against a replacement server that knows nothing of the prune.
        var rec = new Recorder();

        Assert.False(await rec.RunAsync(restart: false));

        Assert.Equal(2, rec.Saves);
        Assert.Equal(1, rec.Restores);
        Assert.Equal(1, rec.Restarts);
        Assert.Equal(0, rec.Verifies);
        Assert.Equal(0, rec.Deletes);
        Assert.Equal(ModelId, rec.RestoredId);
        Assert.Equal(SavedSettings, rec.Restored!.Value);
        Assert.Equal(new[] { "snapshot", "prune", "save", "can_restart", "restart", "restore", "save" }, rec.Events);
    }

    [Fact]
    public async Task A_Failed_Verification_Rolls_The_Prune_Back_And_Skips_The_Delete()
    {
        // A restart that returned true is not proof of a fresh managed
        // router: the DELETE waits for the verification that the pruned
        // model really is removable now, and aborts (settings restored)
        // otherwise. The rollback matches the delete-failure one: the server
        // is still running the pruned preset, so it is restarted once more
        // (while the restart is still ours to make) to re-read the restored
        // settings.
        var rec = new Recorder();

        Assert.False(await rec.RunAsync(verify: false));

        Assert.Equal(2, rec.Saves);
        Assert.Equal(1, rec.Restores);
        Assert.Equal(2, rec.CanRestarts);
        Assert.Equal(2, rec.Restarts);
        Assert.Equal(1, rec.Verifies);
        Assert.Equal(0, rec.Deletes);
        Assert.Equal(ModelId, rec.RestoredId);
        Assert.Equal(SavedSettings, rec.Restored!.Value);
        Assert.Equal(new[] { "snapshot", "prune", "save", "can_restart", "restart", "verify", "restore", "save", "can_restart", "restart" }, rec.Events);
    }

    [Fact]
    public async Task A_Failed_Verification_Without_A_Rollback_Restart_Available_Restarts_Only_Once()
    {
        // The verify-failure rollback restart is gated like the delete-failure
        // one: once another model has gone busy the settings are still
        // restored and saved, but no second restart is attempted — it would
        // unload the busy model and orphan its download.
        var rec = new Recorder();
        rec.CanRestartVerdicts.Enqueue(true);
        rec.CanRestartVerdicts.Enqueue(false);

        Assert.False(await rec.RunAsync(verify: false));

        Assert.Equal(2, rec.Saves);
        Assert.Equal(1, rec.Restores);
        Assert.Equal(2, rec.CanRestarts);
        Assert.Equal(1, rec.Restarts);
        Assert.Equal(1, rec.Verifies);
        Assert.Equal(0, rec.Deletes);
        Assert.Equal(ModelId, rec.RestoredId);
        Assert.Equal(SavedSettings, rec.Restored!.Value);
        Assert.Equal(new[] { "snapshot", "prune", "save", "can_restart", "restart", "verify", "restore", "save", "can_restart" }, rec.Events);
    }

    [Fact]
    public async Task Without_A_Restart_Available_The_Prune_Rolls_Back_Before_Any_Server_Work()
    {
        // Nothing to restart against: the pruned settings could never be
        // handed to a router, so they go back before any restart or DELETE.
        var rec = new Recorder();
        rec.CanRestartVerdicts.Enqueue(false);

        Assert.False(await rec.RunAsync());

        Assert.Equal(2, rec.Saves);
        Assert.Equal(1, rec.Restores);
        Assert.Equal(1, rec.CanRestarts);
        Assert.Equal(0, rec.Restarts);
        Assert.Equal(0, rec.Verifies);
        Assert.Equal(0, rec.Deletes);
        Assert.Equal(ModelId, rec.RestoredId);
        Assert.Equal(SavedSettings, rec.Restored!.Value);
        Assert.Equal(new[] { "snapshot", "prune", "save", "can_restart", "restore", "save" }, rec.Events);
    }

    [Fact]
    public async Task Without_A_Prune_A_Landing_Delete_Restarts_Once_And_Touches_No_Settings()
    {
        var rec = new Recorder();

        Assert.True(await rec.RunAsync(prune: false));

        Assert.Equal(0, rec.Saves);
        Assert.Equal(0, rec.Restores);
        // Even with nothing to prune the restart is not skippable — a stale
        // preset with no app settings still needs the server to drop it.
        Assert.Equal(1, rec.CanRestarts);
        Assert.Equal(1, rec.Restarts);
        Assert.Equal(1, rec.Verifies);
        Assert.Equal(1, rec.Deletes);
        Assert.Equal(new[] { "snapshot", "prune", "can_restart", "restart", "verify", "delete" }, rec.Events);
    }

    [Fact]
    public async Task Without_A_Prune_A_Restart_Failure_Skips_The_Delete()
    {
        var rec = new Recorder();

        Assert.False(await rec.RunAsync(prune: false, restart: false));

        Assert.Equal(0, rec.Saves);
        Assert.Equal(0, rec.Restores);
        Assert.Equal(1, rec.Restarts);
        Assert.Equal(0, rec.Verifies);
        Assert.Equal(0, rec.Deletes);
        Assert.Equal(new[] { "snapshot", "prune", "can_restart", "restart" }, rec.Events);
    }

    [Fact]
    public async Task A_Failed_Save_Rolls_The_Prune_Back_And_Aborts_Before_The_Restart()
    {
        var rec = new Recorder();

        Assert.False(await rec.RunAsync(save: false));

        // The failing save plus the rollback save.
        Assert.Equal(2, rec.Saves);
        Assert.Equal(1, rec.Restores);
        Assert.Equal(0, rec.CanRestarts);
        Assert.Equal(0, rec.Restarts);
        Assert.Equal(0, rec.Verifies);
        Assert.Equal(0, rec.Deletes);
        Assert.Equal(ModelId, rec.RestoredId);
        Assert.Equal(SavedSettings, rec.Restored!.Value);
        Assert.Equal(new[] { "snapshot", "prune", "save", "restore", "save" }, rec.Events);
    }

    [Fact]
    public async Task A_Delete_Failure_Without_A_Rollback_Restart_Available_Restarts_Only_Once()
    {
        // The rollback restart is best-effort: when the server is no longer
        // available by then (or another model took over), the settings are
        // still restored but no second restart is attempted.
        var rec = new Recorder();
        rec.CanRestartVerdicts.Enqueue(true);
        rec.CanRestartVerdicts.Enqueue(false);

        Assert.False(await rec.RunAsync(delete: false));

        Assert.Equal(2, rec.Saves);
        Assert.Equal(1, rec.Restores);
        Assert.Equal(2, rec.CanRestarts);
        Assert.Equal(1, rec.Restarts);
        Assert.Equal(1, rec.Verifies);
        Assert.Equal(1, rec.Deletes);
        Assert.Equal(new[] { "snapshot", "prune", "save", "can_restart", "restart", "verify", "delete", "restore", "save", "can_restart" },
            rec.Events);
    }
}
