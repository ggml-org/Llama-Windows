using System.Diagnostics;
using System.Runtime.InteropServices;
using LlamaApp.Common;
using LlamaApp.Llama;
using Xunit;

namespace LlamaApp.LlamaCpp.Tests;

/// <summary>
/// Tests for the model-delete pipeline behind the row's delete affordance:
/// the <see cref="LlamaManager.ModelDeleteKind"/> classification (which rows
/// may be deleted and by which flow), the managed-dir file removal the
/// managed-local flow performs, the entry-name safety gate it shares with
/// <see cref="LlamaManager.RemoveManagedModelArtifact(string, string)"/>, the
/// id-owned path and ghost-artifact predicates the classification and the
/// cleanup share (<see cref="LlamaManager.IsOwnedManagedModelPath"/>,
/// <see cref="LlamaManager.HasManagedModelArtifact"/>), and
/// <see cref="UserModelOverrides.HasActiveSection"/> — the user-override veto
/// on deletion. Every test runs against its own temp tree; no user paths.
/// </summary>
public sealed class ModelDeleteTests : IDisposable
{
    private readonly string _root;
    private readonly string _managed;
    private readonly string _cache;
    private readonly LogLevel _previousLogLevel;

    public ModelDeleteTests()
    {
        // The managed-file helpers log refusals and successes; a single
        // emitted line would initialize the logger and sweep the USER's real
        // log directory. None short-circuits the write path before any of
        // that; restored below.
        _previousLogLevel = Log.Level;
        Log.Level = LogLevel.None;
        _root = Path.Combine(Path.GetTempPath(), "llama-modeldelete-" + Guid.NewGuid().ToString("N"));
        _managed = Path.Combine(_root, "managed");
        _cache = Path.Combine(_root, "cache");
        Directory.CreateDirectory(_managed);
        Directory.CreateDirectory(_cache);
    }

    public void Dispose()
    {
        Log.Level = _previousLogLevel;
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    // ---- ClassifyModelDelete ----

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("cache")]
    [InlineData("Cache")]
    public void Classify_RemovableCacheEntry_IsServerCache(string? source)
    {
        // The server's own verdict for a cache entry wins outright — no path
        // rules apply, the router's DELETE handles it. Matches the two shapes
        // the router reports: source "cache" and the empty/absent source.
        var path = Path.Combine(_cache, "model.gguf");

        Assert.Equal(LlamaManager.ModelDeleteKind.ServerCache,
            LlamaManager.ClassifyModelDelete(
                canRemove: true, source: source, resolvedPath: path,
                isEnrolled: false, hasUserOverrideSection: false,
                [_cache], _managed, appManagedServer: true));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Classify_SpawnedEntry_IsNotDeletable(bool canRemove)
    {
        // An entry adopted from an already-running (spawned/external) server
        // is never the app's to delete — not even when the server marks it
        // removable and the file resolves inside a cache root.
        var path = Path.Combine(_cache, "model.gguf");

        Assert.Equal(LlamaManager.ModelDeleteKind.NotDeletable,
            LlamaManager.ClassifyModelDelete(
                canRemove: canRemove, source: "spawned", resolvedPath: path,
                isEnrolled: false, hasUserOverrideSection: false,
                [_cache], _managed, appManagedServer: true));
    }

    [Fact]
    public void Classify_EnrolledModel_IsNotDeletable_EvenWhenTheServerSaysRemovable()
    {
        // The user's own folder content: the app never removes it, even when
        // the file happens to resolve inside the managed dir and the server
        // claims it can remove the entry.
        var path = Path.Combine(_managed, "model.gguf");

        Assert.Equal(LlamaManager.ModelDeleteKind.NotDeletable,
            LlamaManager.ClassifyModelDelete(
                canRemove: true, source: "cache", resolvedPath: path,
                isEnrolled: true, hasUserOverrideSection: false,
                [_cache], _managed, appManagedServer: true));
    }

    [Fact]
    public void Classify_UserOverrideModel_IsNotDeletable_EvenWhenTheServerSaysRemovable()
    {
        // The file sits in a cache root and the server says removable, but
        // the user pinned settings for the id in models.user.ini — deletion
        // is vetoed before any verdict or path rule applies.
        var path = Path.Combine(_cache, "model.gguf");

        Assert.Equal(LlamaManager.ModelDeleteKind.NotDeletable,
            LlamaManager.ClassifyModelDelete(
                canRemove: true, source: "cache", resolvedPath: path,
                isEnrolled: false, hasUserOverrideSection: true,
                [_cache], _managed, appManagedServer: true));
    }

    [Fact]
    public void Classify_ModelsDirFile_InTheManagedDir_IsManagedLocal()
    {
        // A real file the ownership walk can inspect on disk.
        var path = Path.Combine(_managed, "model.gguf");
        File.WriteAllBytes(path, [1, 2, 3]);

        Assert.Equal(LlamaManager.ModelDeleteKind.ManagedLocal,
            LlamaManager.ClassifyModelDelete(
                canRemove: false, source: "models_dir", resolvedPath: path,
                isEnrolled: false, hasUserOverrideSection: false,
                [_cache], _managed, appManagedServer: true));
    }

    [Fact]
    public void Classify_ModelsDirFile_InTheManagedDir_IsNotDeletable_WithoutTheAppManagedServer()
    {
        // The managed-local delete removes files the app itself planted under
        // its managed dir; against an adopted/external server that dir is not
        // the app's to manage, so the row stays undeletable even though the
        // file resolves inside the managed dir.
        var path = Path.Combine(_managed, "model.gguf");

        Assert.Equal(LlamaManager.ModelDeleteKind.NotDeletable,
            LlamaManager.ClassifyModelDelete(
                canRemove: false, source: "models_dir", resolvedPath: path,
                isEnrolled: false, hasUserOverrideSection: false,
                [_cache], _managed, appManagedServer: false));
    }

    [Fact]
    public void Classify_ModelsDirFile_OutsideTheManagedDir_IsNotDeletable()
    {
        // A models-dir entry whose file is not app-owned (here: a cache
        // root) — not the managed-delete flow's business.
        var path = Path.Combine(_cache, "model.gguf");
        File.WriteAllBytes(path, [1, 2, 3]);

        Assert.Equal(LlamaManager.ModelDeleteKind.NotDeletable,
            LlamaManager.ClassifyModelDelete(
                canRemove: false, source: "models_dir", resolvedPath: path,
                isEnrolled: false, hasUserOverrideSection: false,
                [_cache], _managed, appManagedServer: true));
    }

    [Fact]
    public void Classify_ModelsDirFile_TheManagedDirItself_IsNotDeletable()
    {
        // The managed ROOT is not an owned entry — the ownership check is
        // strict-beneath: a models-dir report resolving to the root itself
        // must never classify as ManagedLocal (lexical containment accepted
        // it, and the delete would take the whole managed dir).
        Assert.Equal(LlamaManager.ModelDeleteKind.NotDeletable,
            LlamaManager.ClassifyModelDelete(
                canRemove: false, source: "models_dir", resolvedPath: _managed,
                isEnrolled: false, hasUserOverrideSection: false,
                [_cache], _managed, appManagedServer: true));
    }

    [Fact]
    public void Classify_PresetMaskedCacheFile_IsCacheWithPreset()
    {
        // The preset-masked cache entry (can_remove=false although the file
        // lives in the cache): the app's own prune + restart + DELETE flow
        // has to handle it.
        var path = Path.Combine(_cache, "model.gguf");

        Assert.Equal(LlamaManager.ModelDeleteKind.CacheWithPreset,
            LlamaManager.ClassifyModelDelete(
                canRemove: false, source: "preset", resolvedPath: path,
                isEnrolled: false, hasUserOverrideSection: false,
                [_cache], _managed, appManagedServer: true));
    }

    [Fact]
    public void Classify_PresetMaskedCacheFile_IsNotDeletable_WithoutTheAppManagedServer()
    {
        // The prune/restart/DELETE flow needs the app's own server to pick
        // the pruned preset up; against an external server the masked entry
        // is left alone.
        var path = Path.Combine(_cache, "model.gguf");

        Assert.Equal(LlamaManager.ModelDeleteKind.NotDeletable,
            LlamaManager.ClassifyModelDelete(
                canRemove: false, source: "preset", resolvedPath: path,
                isEnrolled: false, hasUserOverrideSection: false,
                [_cache], _managed, appManagedServer: false));
    }

    [Fact]
    public void Classify_PresetFile_OutsideTheCacheRoots_IsNotDeletable()
    {
        // Preset-sourced covers only cache-owned files; a preset entry whose
        // file resolves outside every cache root is not the app's to delete.
        var path = Path.Combine(_root, "elsewhere", "model.gguf");

        Assert.Equal(LlamaManager.ModelDeleteKind.NotDeletable,
            LlamaManager.ClassifyModelDelete(
                canRemove: false, source: "preset", resolvedPath: path,
                isEnrolled: false, hasUserOverrideSection: false,
                [_cache], _managed, appManagedServer: true));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Classify_NoResolvedPath_IsNotDeletable(string? path)
    {
        // Nothing on disk to delete — whatever the server claims.
        Assert.Equal(LlamaManager.ModelDeleteKind.NotDeletable,
            LlamaManager.ClassifyModelDelete(
                canRemove: false, source: "cache", resolvedPath: path,
                isEnrolled: false, hasUserOverrideSection: false,
                [_cache], _managed, appManagedServer: true));
    }

    // ---- DeleteManagedModelFile ----

    [Fact]
    public void DeleteManaged_GgufFile_IsDeleted()
    {
        var file = Path.Combine(_managed, "model.gguf");
        File.WriteAllBytes(file, [1, 2, 3]);

        Assert.True(LlamaManager.DeleteManagedModelFile("model", _managed));
        Assert.False(File.Exists(file));
    }

    [Fact]
    public void DeleteManaged_Directory_IsDeleted_Recursively()
    {
        var dir = Path.Combine(_managed, "model");
        Directory.CreateDirectory(Path.Combine(dir, "sub"));
        File.WriteAllBytes(Path.Combine(dir, "model.gguf"), [1, 2, 3]);
        File.WriteAllBytes(Path.Combine(dir, "sub", "extra.gguf"), [4]);

        Assert.True(LlamaManager.DeleteManagedModelFile("model", _managed));
        Assert.False(Directory.Exists(dir));
    }

    [Fact]
    public void DeleteManaged_FileAndDirectoryConflict_PrefersTheFile()
    {
        // Conflicting managed artifacts for one id: the direct {id}.gguf
        // (FindModelFilePath's primary pick) AND a same-named {id}/ directory
        // (a multi-file import). The delete has to follow the resolver —
        // remove the file it resolves to first, leave the directory alone.
        var file = Path.Combine(_managed, "model.gguf");
        File.WriteAllBytes(file, [1, 2, 3]);
        var dir = Path.Combine(_managed, "model");
        Directory.CreateDirectory(Path.Combine(dir, "sub"));
        File.WriteAllBytes(Path.Combine(dir, "model.gguf"), [4, 5, 6]);

        Assert.True(LlamaManager.DeleteManagedModelFile("model", _managed));

        Assert.False(File.Exists(file));
        Assert.True(Directory.Exists(dir));
        Assert.True(File.Exists(Path.Combine(dir, "model.gguf")));
    }

    [Fact]
    public void DeleteManaged_ReportedPathIsTheGguf_DeletesTheFile()
    {
        // The reported path is exactly the direct {id}.gguf — the owned
        // entry itself: that file goes, the {id}/ import unit beside it
        // survives.
        var file = Path.Combine(_managed, "model.gguf");
        File.WriteAllBytes(file, [1, 2, 3]);
        var dir = Path.Combine(_managed, "model");
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, "model.gguf"), [7]);

        Assert.True(LlamaManager.DeleteManagedModelFile("model", _managed, file));

        Assert.False(File.Exists(file));
        Assert.True(Directory.Exists(dir));
    }

    [Fact]
    public void DeleteManaged_ReportedFileInsideTheImportUnit_DeletesTheWholeDirectory()
    {
        // A reported file inside the {id}/ directory (a resolver-derived
        // shard or sidecar) names the import unit, not the single file: the
        // whole {id}/ directory goes — deleting one shard would leave a
        // broken import behind. A conflicting {id}.gguf is a separate
        // artifact and survives.
        var dir = Path.Combine(_managed, "model");
        Directory.CreateDirectory(Path.Combine(dir, "sub"));
        File.WriteAllBytes(Path.Combine(dir, "model.gguf"), [1, 2, 3]);
        File.WriteAllBytes(Path.Combine(dir, "sub", "extra.gguf"), [4]);
        File.WriteAllBytes(Path.Combine(_managed, "model.gguf"), [5, 6]);

        Assert.True(LlamaManager.DeleteManagedModelFile("model", _managed, Path.Combine(dir, "model.gguf")));

        Assert.False(Directory.Exists(dir));
        Assert.True(File.Exists(Path.Combine(_managed, "model.gguf")));
    }

    [Fact]
    public void DeleteManaged_ArbitraryExistingReport_IsRefused_NoFallback()
    {
        // Only the id-shaped entries are owned ({id}.gguf or the {id}/ import
        // unit): a server-reported file that matches neither never selects a
        // target. Refused outright — a report this broken must not fall back
        // to deleting a DIFFERENT entry on its behalf — and every artifact,
        // the reported one included, survives.
        var reported = Path.Combine(_managed, "model-Q4_K_M.gguf");
        File.WriteAllBytes(reported, [1, 2, 3]);
        File.WriteAllBytes(Path.Combine(_managed, "model.gguf"), [4, 5, 6]);
        var dir = Path.Combine(_managed, "model");
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, "model.gguf"), [7]);

        Assert.False(LlamaManager.DeleteManagedModelFile("model", _managed, reported));

        Assert.True(File.Exists(reported));
        Assert.True(File.Exists(Path.Combine(_managed, "model.gguf")));
        Assert.True(Directory.Exists(dir));
    }

    [Fact]
    public void DeleteManaged_ReportedDirectoryItself_IsRefused_NoFallback()
    {
        // The report names the {id}/ import unit's DIRECTORY itself. The
        // report only ever SELECTS the direct {id}.gguf or an existing child
        // inside the {id}/ unit — a directory report is neither, so the call
        // refuses outright (no fallback) and every artifact survives.
        var dir = Path.Combine(_managed, "model");
        Directory.CreateDirectory(Path.Combine(dir, "sub"));
        File.WriteAllBytes(Path.Combine(dir, "model.gguf"), [1, 2, 3]);
        File.WriteAllBytes(Path.Combine(dir, "sub", "extra.gguf"), [4]);
        File.WriteAllBytes(Path.Combine(_managed, "model.gguf"), [5, 6]);

        Assert.False(LlamaManager.DeleteManagedModelFile("model", _managed, dir));

        Assert.True(Directory.Exists(dir));
        Assert.True(File.Exists(Path.Combine(dir, "model.gguf")));
        Assert.True(File.Exists(Path.Combine(_managed, "model.gguf")));
    }

    [Fact]
    public void DeleteManaged_ReportedPathOutsideManagedDir_IsIgnored_FallsBackToFileFirst()
    {
        // A reported path outside the app's managed dir is never the delete's
        // target (the server may report anything) — the flow falls back to
        // the id-shaped artifacts and touches nothing outside the managed
        // dir.
        var outside = Path.Combine(_root, "outside.gguf");
        File.WriteAllBytes(outside, [1, 2, 3]);
        var file = Path.Combine(_managed, "model.gguf");
        File.WriteAllBytes(file, [4, 5, 6]);
        var dir = Path.Combine(_managed, "model");
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, "model.gguf"), [7]);

        Assert.True(LlamaManager.DeleteManagedModelFile("model", _managed, outside));

        Assert.True(File.Exists(outside));
        Assert.False(File.Exists(file));
        Assert.True(Directory.Exists(dir));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void DeleteManaged_NullOrEmptyReport_FallsBackToTheIdShapedArtifacts(string? reported)
    {
        // No usable report to select with: the id-shaped artifacts decide,
        // file first (the resolver's pick) — the {id}/ import unit survives
        // the file's deletion.
        var file = Path.Combine(_managed, "model.gguf");
        File.WriteAllBytes(file, [1, 2, 3]);
        var dir = Path.Combine(_managed, "model");
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, "model.gguf"), [7]);

        Assert.True(LlamaManager.DeleteManagedModelFile("model", _managed, reported));

        Assert.False(File.Exists(file));
        Assert.True(Directory.Exists(dir));
    }

    [Fact]
    public void DeleteManaged_ReportedPathIsTheManagedDirItself_IsRefused()
    {
        // The managed root is not an owned entry: a report naming it must
        // never trigger the recursive delete of the whole managed dir (the
        // original containment bug). The call refuses outright and nothing
        // on disk moves.
        File.WriteAllBytes(Path.Combine(_managed, "model.gguf"), [1, 2, 3]);
        var dir = Path.Combine(_managed, "model");
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, "model.gguf"), [7]);

        Assert.False(LlamaManager.DeleteManagedModelFile("model", _managed, _managed));

        Assert.True(Directory.Exists(_managed));
        Assert.True(File.Exists(Path.Combine(_managed, "model.gguf")));
        Assert.True(Directory.Exists(dir));
    }

    [Fact]
    public void DeleteManaged_MissingReportedPath_IsRefused_And_Nothing_Else_Goes()
    {
        // The reported target is gone already (a half-finished earlier
        // attempt) — a STALE report naming no owned entry anymore: the
        // delete refuses instead of falling back to a different artifact
        // (the file-first fallback would take an unrelated entry down on a
        // report that named something else entirely).
        var file = Path.Combine(_managed, "model.gguf");
        File.WriteAllBytes(file, [1, 2, 3]);
        var dir = Path.Combine(_managed, "model");
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, "model.gguf"), [7]);

        // A missing report matching no owned entry → refused; both id-shaped
        // artifacts survive.
        Assert.False(LlamaManager.DeleteManagedModelFile("model", _managed, Path.Combine(_managed, "gone.gguf")));
        Assert.True(File.Exists(file));
        Assert.True(Directory.Exists(dir));

        // A stale {id}.gguf report must not take the separate {id}/ import
        // unit down either — it named the file, not the directory.
        File.Delete(file);
        Assert.False(LlamaManager.DeleteManagedModelFile("model", _managed, file));
        Assert.True(Directory.Exists(dir));
        Assert.True(File.Exists(Path.Combine(dir, "model.gguf")));
    }

    [Fact]
    public void DeleteManaged_StaleNestedReport_IsRefused_And_The_ImportUnitSurvives()
    {
        // The report names a shard of the {id}/ import unit that is already
        // gone (model/old.gguf) while the unit now holds a REPLACEMENT
        // (model/new.gguf). The unit may only be selected while the reported
        // child still exists — a stale nested report must never take the
        // surviving import down with it.
        var dir = Path.Combine(_managed, "model");
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, "new.gguf"), [1, 2, 3]);

        Assert.False(LlamaManager.DeleteManagedModelFile("model", _managed, Path.Combine(dir, "old.gguf")));

        Assert.True(Directory.Exists(dir));
        Assert.True(File.Exists(Path.Combine(dir, "new.gguf")));
    }

    [Theory]
    [InlineData("../x")]
    [InlineData("a/b")]
    [InlineData("a:b")]
    [InlineData("a*b")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("a\\b")]
    public void DeleteManaged_UnsafeIds_AreRefused_And_DeleteNothing(string id)
    {
        // Planted targets the unsafe ids could have resolved to.
        var traversal = Path.Combine(_root, "x");
        Directory.CreateDirectory(traversal);
        File.WriteAllBytes(Path.Combine(traversal, "model.gguf"), [1]);
        var nested = Path.Combine(_managed, "a");
        Directory.CreateDirectory(nested);
        File.WriteAllBytes(Path.Combine(nested, "b.gguf"), [1]);

        Assert.False(LlamaManager.DeleteManagedModelFile(id, _managed));

        Assert.True(File.Exists(Path.Combine(traversal, "model.gguf")));
        Assert.True(File.Exists(Path.Combine(nested, "b.gguf")));
    }

    [Fact]
    public void DeleteManaged_UnknownId_ReturnsFalse()
    {
        Assert.False(LlamaManager.DeleteManagedModelFile("nope", _managed));
    }

    [Fact]
    public void DeleteManaged_FileOutsideManagedDir_IsNeverTouched()
    {
        // The traversal id would resolve to this file — one level above the
        // managed dir. It must survive the attempt untouched.
        var outside = Path.Combine(_root, "x.gguf");
        File.WriteAllBytes(outside, [1, 2, 3]);

        Assert.False(LlamaManager.DeleteManagedModelFile("../x", _managed));
        Assert.True(File.Exists(outside));
    }

    [Fact]
    public void DeleteManaged_HardLink_RemovesOnlyTheManagedLink()
    {
        // The managed entry may be a hard link into another folder's file
        // (the import layout): deleting the link must not destroy the content
        // the original path still names.
        var original = Path.Combine(_root, "original.gguf");
        File.WriteAllBytes(original, [1, 2, 3, 4]);
        var link = Path.Combine(_managed, "linked.gguf");
        Assert.True(TryCreateHardLink(link, original));

        Assert.True(LlamaManager.DeleteManagedModelFile("linked", _managed));

        Assert.False(File.Exists(link));
        Assert.True(File.Exists(original));
        Assert.Equal(4, new FileInfo(original).Length);
    }

    [Fact]
    public void DeleteManaged_JunctionedImportUnit_IsRefused_And_TheLinkTargetSurvives()
    {
        // Lexical containment is meaningless across a junction: an {id}/
        // pointing outside the managed dir would make the recursive delete
        // wipe the link's target wherever it lives. The reparse-point guard
        // refuses the delete outright and the outside content survives.
        var outside = Path.Combine(_root, "outside");
        Directory.CreateDirectory(outside);
        File.WriteAllBytes(Path.Combine(outside, "model.gguf"), [1, 2, 3]);
        var dir = Path.Combine(_managed, "model");
        if (!TryCreateJunction(dir, outside))
            return; // this environment cannot create junctions — skip gracefully

        Assert.False(LlamaManager.DeleteManagedModelFile("model", _managed));
        Assert.True(File.Exists(Path.Combine(outside, "model.gguf")));
        Assert.True(Directory.Exists(dir));

        // A reported path inside the junction is guarded the same way — its
        // ancestor is the reparse point.
        Assert.False(LlamaManager.DeleteManagedModelFile("model", _managed, Path.Combine(dir, "model.gguf")));
        Assert.True(File.Exists(Path.Combine(outside, "model.gguf")));
    }

    [Fact]
    public void DeleteManaged_ManagedDirIsAJunction_IsRefused_And_TheLinkTargetSurvives()
    {
        // Ownership ends at the managed root: when the root ITSELF is a
        // reparse point, every entry beneath it is reached through the link —
        // the delete refuses outright and the link target's files survive.
        var outside = Path.Combine(_root, "outside-root");
        Directory.CreateDirectory(outside);
        File.WriteAllBytes(Path.Combine(outside, "model.gguf"), [1, 2, 3]);
        var managed = Path.Combine(_root, "junctioned-managed");
        if (!TryCreateJunction(managed, outside))
            return; // this environment cannot create junctions — skip gracefully

        Assert.False(LlamaManager.DeleteManagedModelFile("model", managed));

        Assert.True(Directory.Exists(managed));
        Assert.True(File.Exists(Path.Combine(outside, "model.gguf")));
    }

    // ---- RemoveManagedModelArtifact ----

    [Fact]
    public void RemoveArtifact_NonGgufImport_IsRemoved()
    {
        // The zombie the cleanup exists for: a managed directory import whose
        // .gguf-named files hold no real GGUF — the server can never load it
        // and its DELETE chokes on the entry, so the source artifact itself
        // has to go.
        var dir = Path.Combine(_managed, "model");
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, "model.gguf"), [1, 2, 3]);
        File.WriteAllBytes(Path.Combine(dir, "extra.bin"), [4]);

        Assert.True(LlamaManager.RemoveManagedModelArtifact("model", _managed));
        Assert.False(Directory.Exists(dir));
    }

    [Fact]
    public void RemoveArtifact_JunctionedManagedRoot_IsRefused_And_TheLinkTargetSurvives()
    {
        // Ownership ends at the managed root: reached through a junction, no
        // entry beneath it is the app's to delete — the cleanup refuses and
        // the link target's files survive, even though their bytes are no
        // GGUF and only the artifact rule could have wanted them gone.
        var outside = Path.Combine(_root, "outside-artifact-root");
        Directory.CreateDirectory(outside);
        File.WriteAllBytes(Path.Combine(outside, "model.gguf"), [1, 2, 3]);
        var managed = Path.Combine(_root, "junctioned-artifact-managed");
        if (!TryCreateJunction(managed, outside))
            return; // this environment cannot create junctions — skip gracefully

        Assert.False(LlamaManager.RemoveManagedModelArtifact("model", managed));
        Assert.True(File.Exists(Path.Combine(outside, "model.gguf")));
    }

    [Fact]
    public void RemoveArtifact_JunctionedEntry_IsRefused_And_TheLinkTargetSurvives()
    {
        // A {id}/ junction pointing outside the managed dir: the recursive
        // artifact cleanup would follow the link and wipe the ORIGINAL
        // directory. The ownership guard refuses the entry outright and the
        // outside content survives.
        var outside = Path.Combine(_root, "outside-artifact");
        Directory.CreateDirectory(outside);
        File.WriteAllBytes(Path.Combine(outside, "model.gguf"), [1, 2, 3]);
        var dir = Path.Combine(_managed, "model");
        if (!TryCreateJunction(dir, outside))
            return; // this environment cannot create junctions — skip gracefully

        Assert.False(LlamaManager.RemoveManagedModelArtifact("model", _managed));
        Assert.True(File.Exists(Path.Combine(outside, "model.gguf")));
    }

    // ---- IsOwnedManagedModelPath ----

    [Fact]
    public void OwnedPath_TheDirectGgufFile_IsOwned()
    {
        // The resolver's primary pick: the direct {id}.gguf inside the
        // managed dir is this id's own entry.
        var file = Path.Combine(_managed, "model.gguf");
        File.WriteAllBytes(file, [1, 2, 3]);

        Assert.True(LlamaManager.IsOwnedManagedModelPath(_managed, "model", file));
    }

    [Fact]
    public void OwnedPath_AFileInsideTheImportUnit_IsOwned()
    {
        // A shard or sidecar inside the {id}/ import unit names the unit —
        // the entry the managed delete removes as a whole.
        var dir = Path.Combine(_managed, "model");
        Directory.CreateDirectory(Path.Combine(dir, "sub"));
        File.WriteAllBytes(Path.Combine(dir, "model.gguf"), [1, 2, 3]);
        File.WriteAllBytes(Path.Combine(dir, "sub", "extra.bin"), [4]);

        Assert.True(LlamaManager.IsOwnedManagedModelPath(_managed, "model", Path.Combine(dir, "model.gguf")));
        Assert.True(LlamaManager.IsOwnedManagedModelPath(_managed, "model", Path.Combine(dir, "sub", "extra.bin")));
    }

    [Fact]
    public void OwnedPath_AnArbitraryExistingFile_IsNotOwned()
    {
        // Strictly contained and existing is NOT enough: a report naming no
        // owned entry (here the resolver-derived sibling model-Q4_K_M.gguf)
        // must classify as NOT managed — the classification and the delete
        // refusal have to agree, or the row offers a doomed Delete.
        var reported = Path.Combine(_managed, "model-Q4_K_M.gguf");
        File.WriteAllBytes(reported, [1, 2, 3]);
        File.WriteAllBytes(Path.Combine(_managed, "model.gguf"), [4, 5, 6]);

        Assert.False(LlamaManager.IsOwnedManagedModelPath(_managed, "model", reported));
    }

    [Fact]
    public void OwnedPath_TheImportUnitDirectoryItself_IsNotOwned()
    {
        // The report names the {id}/ DIRECTORY itself: it only ever selects
        // a live FILE inside the unit (or the direct {id}.gguf), never the
        // directory — exactly what DeleteManaged_ReportedDirectoryItself_
        // IsRefused_NoFallback enforces at delete time.
        var dir = Path.Combine(_managed, "model");
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, "model.gguf"), [1, 2, 3]);

        Assert.False(LlamaManager.IsOwnedManagedModelPath(_managed, "model", dir));
    }

    [Fact]
    public void OwnedPath_TheManagedDirRoot_IsNotOwned()
    {
        // Strictly-beneath: the managed root itself is never an entry.
        Assert.False(LlamaManager.IsOwnedManagedModelPath(_managed, "model", _managed));
    }

    [Fact]
    public void OwnedPath_AMissingReport_IsNotOwned()
    {
        // Nothing on disk names a live entry the report could own.
        Assert.False(LlamaManager.IsOwnedManagedModelPath(_managed, "model", Path.Combine(_managed, "gone.gguf")));

        // The stale-report shape: model/old.gguf is gone while the import
        // unit holds a replacement — the report names no live file, so the
        // surviving import is NOT the id's owned path (the protection
        // DeleteManaged_StaleNestedReport_IsRefused_... pins at delete time).
        var dir = Path.Combine(_managed, "model");
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, "new.gguf"), [1, 2, 3]);

        Assert.False(LlamaManager.IsOwnedManagedModelPath(_managed, "model", Path.Combine(dir, "old.gguf")));
    }

    [Theory]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    public void OwnedPath_UnsafeIds_AreNeverOwned(string id)
    {
        // The planted file the unsafe id's path computation resolves to —
        // only the entry-name gate stands between it and a delete.
        var nested = Path.Combine(_managed, "a");
        Directory.CreateDirectory(nested);
        File.WriteAllBytes(Path.Combine(nested, "b.gguf"), [1]);

        Assert.False(LlamaManager.IsOwnedManagedModelPath(_managed, id, Path.Combine(nested, "b.gguf")));
    }

    // ---- HasManagedModelArtifact ----

    [Fact]
    public void HasArtifact_NonGgufImport_IsTrue()
    {
        // The zombie the ghost cleanup hunts: a managed import whose
        // .gguf-named files hold no real GGUF.
        var dir = Path.Combine(_managed, "model");
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, "model.gguf"), [1, 2]);

        Assert.True(LlamaManager.HasManagedModelArtifact("model", _managed));
    }

    [Fact]
    public void HasArtifact_RealGgufContent_IsFalse()
    {
        // Real GGUF magic means it is a model, not a leftover artifact.
        var dir = Path.Combine(_managed, "model");
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, "model.gguf"), [(byte)'G', (byte)'G', (byte)'U', (byte)'F', 3, 0, 0, 0]);

        Assert.False(LlamaManager.HasManagedModelArtifact("model", _managed));
    }

    [Fact]
    public void HasArtifact_Missing_IsFalse()
    {
        // No id-shaped entry in the managed dir at all.
        Assert.False(LlamaManager.HasManagedModelArtifact("model", _managed));
    }

    // ---- IsSafeManagedEntryName ----

    [Theory]
    [InlineData("model")]
    [InlineData("a")]
    [InlineData("owner_repo-Q4_K_M")]
    [InlineData("file.name_2")]
    public void SafeEntryNames_AreAccepted(string id)
    {
        Assert.True(LlamaManager.IsSafeManagedEntryName(id));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("../x")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("a:b")]
    [InlineData("a*b")]
    [InlineData("a?b")]
    [InlineData("a\"b")]
    [InlineData("a<b")]
    [InlineData("a>b")]
    [InlineData("a|b")]
    [InlineData("a\u0000b")]
    [InlineData("a\u0001b")]
    public void UnsafeEntryNames_AreRejected(string? id)
    {
        Assert.False(LlamaManager.IsSafeManagedEntryName(id));
    }

    // ---- UserModelOverrides.HasActiveSection ----

    [Fact]
    public void HasActiveSection_True_ForASectionWithPairs()
    {
        var path = Path.Combine(_root, UserModelOverrides.FileName);
        File.WriteAllText(path, "[m:Q4_0]\ntemp = 0.5\n");
        var overrides = new UserModelOverrides(path);
        overrides.ReloadAndApply("");

        Assert.True(overrides.HasActiveSection("m:Q4_0"));
    }

    [Fact]
    public void HasActiveSection_False_ForAnEmptyScaffoldSection()
    {
        // The exact shape EnsureSection leaves for an unedited scaffold: it
        // merges as a no-op and must not veto a delete.
        var path = Path.Combine(_root, UserModelOverrides.FileName);
        File.WriteAllText(path, "[scaffold:Q4_0]\n\n[m:Q4_0]\ntemp = 0.5\n");
        var overrides = new UserModelOverrides(path);
        overrides.ReloadAndApply("");

        Assert.False(overrides.HasActiveSection("scaffold:Q4_0"));
    }

    [Fact]
    public void HasActiveSection_False_ForAMissingModel()
    {
        var path = Path.Combine(_root, UserModelOverrides.FileName);
        File.WriteAllText(path, "[m:Q4_0]\ntemp = 0.5\n");
        var overrides = new UserModelOverrides(path);
        overrides.ReloadAndApply("");

        Assert.False(overrides.HasActiveSection("other:Q8_0"));
    }

    [Fact]
    public void HasActiveSection_False_WhileSuspended()
    {
        var path = Path.Combine(_root, UserModelOverrides.FileName);
        File.WriteAllText(path, "[m:Q4_0]\ntemp = 0.5\n");
        var overrides = new UserModelOverrides(path);
        overrides.ReloadAndApply("");
        Assert.True(overrides.HasActiveSection("m:Q4_0"));

        overrides.Suspend("temp");

        Assert.False(overrides.HasActiveSection("m:Q4_0"));
    }

    /// <summary>
    /// Creates an NTFS junction (no elevation required) via
    /// <c>mklink /J</c>; false (no throw) when the environment cannot.
    /// </summary>
    private static bool TryCreateJunction(string linkPath, string targetPath)
    {
        try
        {
            var psi = new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{linkPath}\" \"{targetPath}\"")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var proc = Process.Start(psi);
            if (proc is null) return false;
            if (!proc.WaitForExit(10_000))
            {
                try { proc.Kill(); } catch { /* best effort */ }
                return false;
            }
            return proc.ExitCode == 0 && Directory.Exists(linkPath);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>CreateHardLinkW, best-effort: false (no throw) when unavailable.</summary>
    private static bool TryCreateHardLink(string linkPath, string existingPath)
    {
        try
        {
            return CreateHardLinkW(linkPath, existingPath, IntPtr.Zero);
        }
        catch
        {
            return false;
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLinkW(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);
}
