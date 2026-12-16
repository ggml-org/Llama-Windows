using System.Runtime.InteropServices;
using LlamaApp.Common;

namespace LlamaApp.Llama;

/// <summary>How <see cref="LocalModelImport.Import"/> materialized the model.</summary>
public enum LocalModelImportOutcome
{
    /// <summary>New hard links were created in the models folder.</summary>
    Linked,

    /// <summary>The files were copied (hard link impossible — cross-volume, or a
    /// file system without link support).</summary>
    Copied,

    /// <summary>Nothing to do — an identical import is already present.</summary>
    AlreadyPresent,
}

/// <summary>The result of importing one opened model file.</summary>
/// <param name="FileCount">How many files the import links/copies (main model + sidecars).</param>
public sealed record LocalModelImportResult(
    LocalModelImportOutcome Outcome,
    string ModelId,
    string TargetPath,
    bool ReplacedExisting,
    int FileCount = 1);

/// <summary>
/// Brings a model file the user "opened with" Llama into the llama server's
/// <c>--models-dir</c>, where the router discovers it as a loadable model.
///
/// <para><b>Why import at all:</b> the router's <c>POST /models/load</c> only
/// resolves ids in its model registry (HF-cache repos or files under
/// <c>--models-dir</c>) — an arbitrary filesystem path answers
/// <c>404 File Not Found</c>. A <c>.gguf</c> directly in the models dir gets the
/// id <c><filename-without-.gguf></c> (llama.cpp's
/// <c>load_from_models_dir</c>), and the registry rescans on
/// <c>GET /models?reload=1</c> — so link-then-refresh needs no server
/// restart.</para>
///
/// <para><b>Sidecars:</b> llama.cpp scans a <i>subdirectory</i> of the models
/// dir as ONE model (id = directory name) and auto-matches the
/// <c>mmproj</c> multimodal projector, speculative-decoding draft and
/// multi-shard siblings it finds inside
/// (common/preset.cpp: <c>is_mmproj_file</c> = name contains "mmproj",
/// <c>is_draft_file</c> = name starts with "mtp-"/"dspark-"/"dflash-", shard
/// sets = "-00001-of-"). So when the opened model has sidecars next to it
/// on disk, the import switches to that directory layout and vision /
/// speculative decoding / sharding all keep working. Opening an
/// <c>mmproj</c> directly resolves to the (unambiguous) main model file
/// next to it instead.</para>
///
/// <para><b>Hard link first:</b> opening a 40 GB model must not duplicate 40 GB
/// of disk. <see cref="File.CreateHardLink"/> needs no elevation and is free on
/// the same volume (Downloads → models dir is the common case); the copy
/// fallback covers other volumes.</para>
/// </summary>
public static class LocalModelImport
{
    // llama.cpp's speculative-decoding draft prefixes (common/preset.cpp).
    private static readonly string[] DraftPrefixes = ["mtp-", "dspark-", "dflash-"];

    // "-00001-of-00002" style shard markers.
    /// <summary>llama.cpp's multi-shard marker: <c>base-00001-of-00002.gguf</c> sets carry
    /// <c>-of-</c> with digit runs on both sides (see <see cref="ShardSetBase"/>).</summary>
    internal const string ShardMarker = "-of-";

    /// <summary>
    /// Links (or, failing that, copies) the opened model into
    /// <paramref name="modelsDir"/> under a shape the router scans: a lone
    /// <c>.gguf</c> at the top level (id = file stem), or — when the model has
    /// sidecars on disk — a subdirectory (id = stem) holding the model plus
    /// its <c>mmproj</c>/draft/shard companions. Re-importing an identical
    /// set is a no-op — a hard link IS the opened file, so later edits to it
    /// are automatically the import's content. A <i>stale</i> import with the
    /// same name is replaced by the new one — staged first, so a failed
    /// replacement keeps the old import.
    /// </summary>
    public static LocalModelImportResult Import(string sourcePath, string modelsDir)
    {
        if (!File.Exists(sourcePath))
            throw new FileNotFoundException("Model file not found.", sourcePath);

        // An mmproj sidecar opened directly: it's a projector, not a model —
        // resolve to the main model file sitting next to it.
        if (IsMmprojPath(sourcePath))
            sourcePath = ResolveMainModelForSidecar(sourcePath);

        var files = CollectModelFiles(sourcePath);
        var modelId = DeriveModelId(sourcePath);
        Directory.CreateDirectory(modelsDir);

        if (files.Count == 1)
            return ImportSingleFile(sourcePath, modelId, modelsDir);

        return ImportModelDirectory(files, modelId, modelsDir);
    }

    /// <summary>
    /// The <c>.gguf</c> files that make up the opened model: the main file,
    /// plus the sidecars llama.cpp would auto-match in a models-dir
    /// subdirectory — at most one <c>mmproj</c> (preferring one whose name
    /// carries the model's quant tag, llama.cpp keeps exactly one), at most
    /// one draft companion, and every shard of a multi-shard set. Names keep
    /// their original forms — the scanner's mmproj/draft/shard rules match
    /// on names.
    /// </summary>
    internal static IReadOnlyList<string> CollectModelFiles(string mainFile)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(mainFile))!;
        // Quant matching uses the SHARD SET's base, never the raw file stem:
        // the stem of "big-00001-of-00002.gguf" would yield the bogus quant
        // tag "00002".
        var shardBase = ShardSetBase(mainFile);
        var quantStem = shardBase ?? Path.GetFileNameWithoutExtension(mainFile);

        var result = new List<string> { mainFile };
        string? mmproj = null;
        string? draft = null;
        var shards = new List<string>();

        // Deterministic order: directory enumeration order is filesystem-
        // dependent, and the "first wins" tie-breaks must not be.
        foreach (var file in Directory.EnumerateFiles(dir, "*.gguf")
                     .OrderBy(Path.GetFileName, StringComparer.Ordinal))
        {
            var name = Path.GetFileName(file);
            if (string.Equals(name, Path.GetFileName(mainFile), StringComparison.OrdinalIgnoreCase))
                continue;

            if (IsMmprojName(name))
            {
                // One mmproj per import — llama.cpp's scanner keeps exactly
                // one. The first wins, but a quant-matching one (same
                // -Q4_K_M-style tag as the model) displaces a non-matching
                // incumbent, so the right projector pairs with the right
                // model when a folder holds several quants of one family.
                if (mmproj is null ||
                    (QuantTagMatches(name, quantStem) && !QuantTagMatches(mmproj, quantStem)))
                {
                    mmproj = file;
                }
                continue;
            }

            if (DraftPrefixes.Any(p => name.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
            {
                // The scanner keeps the first draft sidecar found; order by
                // name for determinism.
                if (draft is null || string.CompareOrdinal(name, Path.GetFileName(draft)) < 0)
                    draft = file;
                continue;
            }

            if (shardBase is not null && IsShardOf(name, shardBase))
                shards.Add(file);
        }

        if (shards.Count > 0) result.AddRange(shards);
        if (draft is not null) result.Add(draft);
        if (mmproj is not null) result.Add(mmproj);
        return result;
    }

    /// <summary>True when the file name contains "mmproj" (llama.cpp's
    /// <c>is_mmproj_file</c>); case-insensitive like llama.cpp's C++ scan.</summary>
    internal static bool IsMmprojPath(string path)
        => Path.GetFileName(path).Contains("mmproj", StringComparison.OrdinalIgnoreCase);

    private static bool IsMmprojName(string fileName)
        => fileName.Contains("mmproj", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// For a shard member (<c>base-00001-of-00002.gguf</c>), the set's base
    /// name; null for single-file models.
    /// </summary>
    internal static string? ShardSetBase(string path)
    {
        var stem = Path.GetFileNameWithoutExtension(path);
        var marker = stem.IndexOf(ShardMarker, StringComparison.OrdinalIgnoreCase);
        if (marker < 0) return null;
        var head = stem[..marker];
        var tail = stem[(marker + ShardMarker.Length)..];
        // "-00001-of-00002" — both sides must be digits for a shard marker.
        var dash = head.LastIndexOf('-');
        if (dash < 0) return null;
        var index = head[(dash + 1)..];
        return index.Length > 0 && index.All(char.IsDigit) && tail.Length > 0 && tail.All(char.IsDigit)
            ? head[..dash]
            : null;
    }

    /// <summary>Whether a file name belongs to the shard set whose base is
    /// <paramref name="shardBase"/>. Case-insensitive like every other name
    /// rule: NTFS is case-preserving, so "Big-00001-..." and "BIG-00002-..."
    /// are one legal set, and dropping a case-twin would load the model
    /// truncated.</summary>
    private static bool IsShardOf(string fileName, string shardBase)
        => ShardSetBase(fileName)?.Equals(shardBase, StringComparison.OrdinalIgnoreCase) ?? false;

    /// <summary>
    /// llama.cpp keeps one mmproj per model directory; prefer one whose name
    /// mentions the model's quant (e.g. "-Q4_K_M" appears in both) so the
    /// right projector pairs with the right model when a folder holds
    /// several quants of the same family.
    /// </summary>
    private static bool QuantTagMatches(string mmprojName, string modelStem)
    {
        var tag = ExtractQuantTag(modelStem);
        return tag is not null && mmprojName.Contains(tag, StringComparison.Ordinal);
    }

    /// <summary>The trailing "-Q4_K_M" style quant tag of a model stem, if any.</summary>
    internal static string? ExtractQuantTag(string modelStem)
    {
        var dash = modelStem.LastIndexOf('-');
        if (dash < 0 || dash + 1 >= modelStem.Length) return null;
        var tag = modelStem[(dash + 1)..];
        // Quant tags: Q4_0, Q8_0, IQ4_NL, BF16, F16 … — at least one digit or
        // letter after a last dash; reject plain-English words like "-Instruct".
        return tag.Length is >= 2 and <= 6 &&
               tag.Any(char.IsDigit) &&
               tag.All(c => char.IsAsciiLetterOrDigit(c) || c is '_')
            ? tag
            : null;
    }

    /// <summary>
    /// An mmproj opened directly: the main model file is the unambiguous
    /// non-sidecar <c>.gguf</c> in the same directory. Zero or several → a
    /// clear error naming the thing to open instead.
    /// </summary>
    private static string ResolveMainModelForSidecar(string sidecarPath)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(sidecarPath))!;
        var candidates = Directory.EnumerateFiles(dir, "*.gguf")
            .Where(f =>
            {
                var name = Path.GetFileName(f);
                return !IsMmprojName(name) &&
                       !DraftPrefixes.Any(p => name.StartsWith(p, StringComparison.OrdinalIgnoreCase)) &&
                       !name.Contains(ShardMarker, StringComparison.OrdinalIgnoreCase);
            })
            .ToList();

        if (candidates.Count == 1)
            return candidates[0];

        throw new IOException(
            $"'{Path.GetFileName(sidecarPath)}' is a multimodal projector sidecar, not a model. " +
            "Open the model file it belongs to (the other .gguf in the same folder) instead.");
    }

    private static LocalModelImportResult ImportSingleFile(
        string sourcePath, string modelId, string modelsDir)
    {
        var targetPath = Path.Combine(modelsDir, modelId + ".gguf");
        var normalizedSource = Path.GetFullPath(sourcePath);
        var normalizedTarget = Path.GetFullPath(targetPath);

        // Opening a file that already lives in the models dir (a re-open of an
        // imported model) — it IS the import.
        if (string.Equals(normalizedSource, normalizedTarget, StringComparison.OrdinalIgnoreCase))
            return new LocalModelImportResult(
                LocalModelImportOutcome.AlreadyPresent, modelId, targetPath, ReplacedExisting: false);

        var replacedExisting = File.Exists(targetPath);
        if (replacedExisting && IsSameContent(sourcePath, targetPath))
            return new LocalModelImportResult(
                LocalModelImportOutcome.AlreadyPresent, modelId, targetPath, ReplacedExisting: false);

        // Stage beside the target and swap in only once the staged file is
        // complete: a link/copy that fails (locked source, full drive) must
        // leave the previous import in place — deleting it first would strand
        // the user with neither model. The swap is one overwrite-rename of the
        // staged file; the old target is never deleted beforehand.
        var stagingPath = NewOwnedSiblingPath(modelsDir, StagingPrefix);
        try
        {
            var linked = LinkOrCopy(sourcePath, stagingPath, modelsDir);
            File.Move(stagingPath, targetPath, overwrite: true);
            return new LocalModelImportResult(
                linked ? LocalModelImportOutcome.Linked : LocalModelImportOutcome.Copied,
                modelId, targetPath, replacedExisting);
        }
        catch
        {
            // Only the staging file this call created.
            TryDeleteFile(stagingPath);
            throw;
        }
    }

    /// <summary>
    /// The directory layout: <c>&lt;modelsDir&gt;/&lt;id&gt;/</c> holding the main
    /// model plus its sidecars, each under its original name — the shape
    /// llama.cpp's scanner auto-matches companions in. The whole directory is
    /// the unit: an identical re-open is a no-op, a stale one is rebuilt from
    /// a staging copy.
    /// </summary>
    private static LocalModelImportResult ImportModelDirectory(
        IReadOnlyList<string> files, string modelId, string modelsDir)
    {
        var targetDir = Path.Combine(modelsDir, modelId);
        var replacedExisting = false;

        if (Directory.Exists(targetDir))
        {
            if (files.All(f => DirectoryHasFile(targetDir, f)))
                return new LocalModelImportResult(
                    LocalModelImportOutcome.AlreadyPresent, modelId,
                    Path.Combine(targetDir, Path.GetFileName(files[0])),
                    ReplacedExisting: false, FileCount: files.Count);

            replacedExisting = true;
        }

        // Stage the whole set beside the target and swap the directory in only
        // once every file has landed: a link/copy that fails part-way must
        // leave the previous import intact, not a half-rebuilt directory.
        var stagingDir = NewOwnedSiblingPath(modelsDir, StagingPrefix);
        try
        {
            Directory.CreateDirectory(stagingDir);
            var anyCopied = false;
            foreach (var file in files)
            {
                var target = Path.Combine(stagingDir, Path.GetFileName(file));
                anyCopied |= !LinkOrCopy(file, target, stagingDir);
            }

            if (replacedExisting)
            {
                // Take the old import's name away by RENAMING it to a backup
                // sibling first — never by deleting it: a recursive delete of
                // a directory holding a locked file destroys the old import
                // part-way, and a rename failure after that would leave the
                // user with nothing at all. A rename either fully succeeds or
                // fully fails.
                var backupDir = NewOwnedSiblingPath(modelsDir, BackupPrefix);
                Directory.Move(targetDir, backupDir);
                try
                {
                    Directory.Move(stagingDir, targetDir);
                }
                catch
                {
                    // The replacement never landed: put the old import back
                    // under its name before rethrowing.
                    Directory.Move(backupDir, targetDir);
                    throw;
                }
                // The replacement is live — only now is the old import dead
                // weight (best effort: a locked leftover is just that).
                TryDeleteDirectory(backupDir);
            }
            else
            {
                Directory.Move(stagingDir, targetDir);
            }

            return new LocalModelImportResult(
                anyCopied ? LocalModelImportOutcome.Copied : LocalModelImportOutcome.Linked,
                modelId, Path.Combine(targetDir, Path.GetFileName(files[0])),
                replacedExisting, FileCount: files.Count);
        }
        catch
        {
            // Only the staging directory this call created — never another
            // operation's staging, never an import that merely looks like one.
            TryDeleteDirectory(stagingDir);
            throw;
        }
    }

    private static bool DirectoryHasFile(string targetDir, string sourcePath)
    {
        var target = Path.Combine(targetDir, Path.GetFileName(sourcePath));
        return File.Exists(target) && IsSameContent(sourcePath, target);
    }

    /// <summary>
    /// The prefix of the short sibling name an import stages itself under
    /// before taking the old import's place — beside the target, so the swap
    /// is a same-volume rename and any failure up to it leaves the old import
    /// untouched. SHORT and never the target name plus a suffix: a valid NTFS
    /// filename of 208-255 characters has no room left for a staging suffix,
    /// and exceeding the 255-character component limit would make staging
    /// itself fail.
    /// </summary>
    private const string StagingPrefix = ".import-staging-";

    /// <summary>
    /// The prefix of the sibling name an old directory import is renamed to
    /// while its replacement is published; deleted only after the publish
    /// succeeded.
    /// </summary>
    private const string BackupPrefix = ".import-backup-";

    /// <summary>
    /// A staging (or backup) path this operation owns: a short sibling under
    /// <paramref name="modelsDir"/> (<c>.import-staging-&lt;8 random hex&gt;</c>
    /// / <c>.import-backup-&lt;8 random hex&gt;</c>) that nothing else holds.
    /// Two concurrent imports can never share (or delete) each other's
    /// staging, and — since the operation cleans up only the exact path it
    /// created — a leftover from an aborted run or a model id that merely
    /// looks like staging is never touched.
    /// </summary>
    private static string NewOwnedSiblingPath(string modelsDir, string prefix)
    {
        while (true)
        {
            var path = Path.Combine(modelsDir, prefix + Guid.NewGuid().ToString("N")[..8]);
            if (!File.Exists(path) && !Directory.Exists(path))
                return path;
        }
    }

    private static void TryDeleteFile(string path)
    {
        try { File.Delete(path); } catch { /* best effort: this operation's own staging */ }
    }

    private static void TryDeleteDirectory(string path)
    {
        try { Directory.Delete(path, recursive: true); } catch { /* best effort: this operation's own staging */ }
    }

    /// <summary>
    /// Hard-link <paramref name="sourcePath"/> to
    /// <paramref name="targetPath"/>; on failure (cross-volume, or a
    /// link-hostile file system) copy instead — refusing up front when the
    /// models drive doesn't have the space. True when linked, false when
    /// copied.
    ///
    /// <para>The HF cache stores snapshot files as SYMLINKS into
    /// <c>blobs/</c>. Hard-linking a symlink aliases the link itself: the
    /// import becomes another symlink whose RELATIVE target (e.g.
    /// <c>../../blobs/…</c>) now resolves against the models dir — a broken
    /// 0-byte entry the router's <c>is_regular_file</c> scan skips. So the
    /// source's ultimate link target is resolved first and the REAL file is
    /// what gets linked (also free: the link shares the cache blob's data
    /// rather than duplicating it).</para>
    /// </summary>
    private static bool LinkOrCopy(string sourcePath, string targetPath, string volumeHintDir)
    {
        if (TryCreateHardLink(targetPath, ResolveLinkTarget(sourcePath)))
            return true;

        var needed = new FileInfo(sourcePath).Length;
        if (!DiskSpace.HasEnoughSpace(volumeHintDir, (ulong)needed, out var freeBytes))
            throw new IOException(
                $"Not enough space on the models drive " +
                $"({freeBytes / 1_073_741_824.0:F1} GiB free, {needed / 1_073_741_824.0:F1} GiB needed)");
        // Never overwrite: the target is this operation's own fresh staging
        // path, and clobbering anything already there would destroy another
        // operation's staging.
        File.Copy(sourcePath, targetPath, overwrite: false);
        return false;
    }

    /// <summary>
    /// The ultimate target when <paramref name="path"/> is a symbolic link
    /// (HF-cache snapshots), the path itself otherwise. Broken links resolve
    /// to the original path — the hard link attempt then fails and the copy
    /// fallback takes over.
    /// </summary>
    internal static string ResolveLinkTarget(string path)
    {
        try
        {
            return File.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName ?? path;
        }
        catch
        {
            return path;
        }
    }

    /// <summary>
    /// The model id the router derives from an import: the file name without
    /// its extension (<c>MyModel-Q4_0.gguf</c> → <c>MyModel-Q4_0</c> — unlike
    /// cache models there is no repo:quant split), with a multi-shard set's
    /// <c>-00001-of-00002</c> suffix stripped
    /// (<c>MyModel-00001-of-00002.gguf</c> → <c>MyModel</c>).
    /// </summary>
    internal static string DeriveModelId(string sourcePath)
    {
        var stem = Path.GetFileNameWithoutExtension(sourcePath);
        if (ShardSetBase(sourcePath) is { } shardBase)
            stem = shardBase;
        if (string.IsNullOrWhiteSpace(stem))
            throw new ArgumentException(
                $"The file '{Path.GetFileName(sourcePath)}' has no usable name.", nameof(sourcePath));
        return stem;
    }

    /// <summary>
    /// Same-content heuristic for skipping re-imports: a hard link shares the
    /// source's size and last-write time, and so does a copy made from the same
    /// revision — a changed file differs on either.
    /// </summary>
    internal static bool IsSameContent(string sourcePath, string targetPath)
    {
        var source = new FileInfo(sourcePath);
        var target = new FileInfo(targetPath);
        return source.Length == target.Length &&
               source.LastWriteTimeUtc == target.LastWriteTimeUtc;
    }

    /// <summary>CreateHardLinkW, best-effort: false (no throw) on cross-volume etc.</summary>
    private static bool TryCreateHardLink(string targetPath, string sourcePath)
    {
        try
        {
            return CreateHardLinkW(targetPath, sourcePath, IntPtr.Zero);
        }
        catch
        {
            return false;
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(
        string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);
}
