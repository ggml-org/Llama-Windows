using System.Runtime.InteropServices;
using LlamaApp.Llama;
using Xunit;

namespace LlamaApp.LlamaCpp.Tests;

/// <summary>
/// Tests for the "Open With" importer. The llama router only loads models in
/// its registry (HF-cache repos or <c>--models-dir</c> files — an arbitrary
/// path answers 404 File Not Found), so an opened .gguf must first land in the
/// app-managed models dir. The import must be cheap on re-open (hard link, no
/// 40 GB copy), tolerate upper-case extensions, and replace stale imports —
/// without ever destroying the old import before the replacement has landed.
/// </summary>
public sealed class LocalModelImportTests : IDisposable
{
    private readonly string _root;

    public LocalModelImportTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "llama-openwith-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    private string WriteSource(string name, int size = 512, DateTime? lastWrite = null)
    {
        var path = Path.Combine(_root, "src", name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[size]);
        if (lastWrite is { } t)
            File.SetLastWriteTimeUtc(path, t);
        return path;
    }

    // ---- DeriveModelId: mirrors llama.cpp's models-dir scan ----

    [Theory]
    [InlineData("llama-8b.gguf", "llama-8b")]
    [InlineData("MyModel-Q4_0.gguf", "MyModel-Q4_0")]  // no repo:quant split for local files
    [InlineData("deep.name.v2.gguf", "deep.name.v2")]
    [InlineData("MODEL.GGUF", "MODEL")]                // upper-case stem survives
    public void DeriveModelId_IsTheFileNameStem(string fileName, string expected)
    {
        Assert.Equal(expected, LocalModelImport.DeriveModelId(Path.Combine(_root, "x", fileName)));
    }

    [Fact]
    public void DeriveModelId_RejectsANamelessFile()
    {
        // A file literally named ".gguf" has no stem — no id to load by.
        Assert.Throws<ArgumentException>(() =>
            LocalModelImport.DeriveModelId(Path.Combine(_root, "x", ".gguf")));
    }

    // ---- Import ----

    [Fact]
    public void Import_HardLinksOnTheSameVolume_AndNormalizesTheExtension()
    {
        // Upper-case .GGUF: llama.cpp's scan is case-sensitive, so the landed
        // name must end in lower-case .gguf.
        var source = WriteSource("SOLVED.GGUF");
        var dir = Path.Combine(_root, "models");

        var result = LocalModelImport.Import(source, dir);

        Assert.Equal(LocalModelImportOutcome.Linked, result.Outcome);
        Assert.Equal("SOLVED", result.ModelId);
        Assert.Equal(Path.Combine(dir, "SOLVED.gguf"), result.TargetPath);
        Assert.True(File.Exists(result.TargetPath));
        Assert.False(result.ReplacedExisting);
        // A hard link shares content: read it back through the target.
        var viaTarget = File.ReadAllBytes(result.TargetPath);
        Assert.Equal(512, viaTarget.Length);
        Assert.Equal(new byte[512], viaTarget);
    }

    [Fact]
    public void Import_ReopenOfTheSameFile_IsANoOp()
    {
        var source = WriteSource("model.gguf");
        var dir = Path.Combine(_root, "models");
        LocalModelImport.Import(source, dir);

        var second = LocalModelImport.Import(source, dir);

        Assert.Equal(LocalModelImportOutcome.AlreadyPresent, second.Outcome);
        Assert.False(second.ReplacedExisting);
    }

    [Fact]
    public void Import_ReplacesAStaleTargetWithTheSameName()
    {
        var source = WriteSource("model.gguf", size: 512);
        var dir = Path.Combine(_root, "models");

        // A stale import with the same name from an older/other file (e.g. a
        // cross-volume copy whose source has since been replaced).
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, "model.gguf"), new byte[16]);
        File.SetLastWriteTimeUtc(Path.Combine(dir, "model.gguf"), DateTime.UtcNow.AddDays(-3));

        var result = LocalModelImport.Import(source, dir);

        Assert.True(result.ReplacedExisting);
        Assert.Equal(512, new FileInfo(result.TargetPath).Length);
    }

    // ---- A failed replacement must leave the previous import in place ----

    [Fact]
    public void Import_ReplacementWhoseCopyFails_KeepsTheOldImport()
    {
        var oldSource = WriteSource("model.gguf", size: 512);
        var dir = Path.Combine(_root, "models");
        var first = LocalModelImport.Import(oldSource, dir);

        // A same-named replacement whose staging step must fail the way a copy
        // fails half-way (full drive, locked file). Windows happily hard-links
        // a file that is held open, so the FileShare.None lock alone cannot
        // fail the link step: the new source additionally carries the file
        // system's full hard-link budget, which forces the copy fallback —
        // and File.Copy throws IOException on a locked source.
        var newSource = Path.Combine(_root, "src2", "model.gguf");
        Directory.CreateDirectory(Path.GetDirectoryName(newSource)!);
        File.WriteAllBytes(newSource, new byte[256]);

        using (ExhaustHardLinkBudget(newSource))
        using (File.Open(newSource, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Throws<IOException>(() => LocalModelImport.Import(newSource, dir));
        }

        // The previous import survives, byte for byte ...
        Assert.Equal(new byte[512], File.ReadAllBytes(first.TargetPath));

        // ... and the same replacement succeeds once the failure clears.
        var second = LocalModelImport.Import(newSource, dir);
        Assert.True(second.ReplacedExisting);
        Assert.Equal(256, new FileInfo(second.TargetPath).Length);
    }

    [Fact]
    public void Import_DirectoryReplacementWhoseCopyFails_KeepsTheOldImport()
    {
        var main = WriteSource("Vision-8B-Q4_K_M.gguf", size: 512);
        Sidecar("mmproj-Vision-8B-F16.gguf");
        var dir = Path.Combine(_root, "models");
        LocalModelImport.Import(main, dir);
        var modelDir = Path.Combine(dir, "Vision-8B-Q4_K_M");

        // A same-named replacement set failing the same way as above: the new
        // main can be neither linked (its hard-link budget is full) nor copied
        // (it is held with FileShare.None) — staging fails on the very first
        // file.
        var newMain = Path.Combine(_root, "src2", "Vision-8B-Q4_K_M.gguf");
        var newMmproj = Path.Combine(_root, "src2", "mmproj-Vision-8B-F16.gguf");
        Directory.CreateDirectory(Path.GetDirectoryName(newMain)!);
        File.WriteAllBytes(newMain, new byte[256]);
        File.WriteAllBytes(newMmproj, new byte[64]);

        using (ExhaustHardLinkBudget(newMain))
        using (File.Open(newMain, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Throws<IOException>(() => LocalModelImport.Import(newMain, dir));
        }

        // Both files of the previous import survive ...
        Assert.Equal(new byte[512], File.ReadAllBytes(Path.Combine(modelDir, "Vision-8B-Q4_K_M.gguf")));
        Assert.Equal(128, new FileInfo(Path.Combine(modelDir, "mmproj-Vision-8B-F16.gguf")).Length);

        // ... and the same replacement succeeds once the failure clears.
        var second = LocalModelImport.Import(newMain, dir);
        Assert.True(second.ReplacedExisting);
        Assert.Equal(2, second.FileCount);
        Assert.Equal(256, new FileInfo(Path.Combine(modelDir, "Vision-8B-Q4_K_M.gguf")).Length);
        Assert.Equal(64, new FileInfo(Path.Combine(modelDir, "mmproj-Vision-8B-F16.gguf")).Length);
    }

    [Fact]
    public void Import_DirectoryReplacementWhoseSecondFileFailsAfterStaging_KeepsTheOldImport()
    {
        // The old import: main + mmproj with distinguishable contents.
        var srcDir = Path.Combine(_root, "src");
        Directory.CreateDirectory(srcDir);
        var oldMain = Pattern(512, 11);
        var oldMmproj = Pattern(128, 41);
        File.WriteAllBytes(Path.Combine(srcDir, "Vision-8B-Q4_K_M.gguf"), oldMain);
        File.WriteAllBytes(Path.Combine(srcDir, "mmproj-Vision-8B-F16.gguf"), oldMmproj);
        var dir = Path.Combine(_root, "models");
        LocalModelImport.Import(Path.Combine(srcDir, "Vision-8B-Q4_K_M.gguf"), dir);
        var modelDir = Path.Combine(dir, "Vision-8B-Q4_K_M");

        // A same-named replacement set where staging fails only LATER: the
        // main file stages fine, while the projector after it can be neither
        // linked (its hard-link budget is full) nor copied (it is held with
        // FileShare.None) — so the failure strikes with a file already staged.
        var newMain = Path.Combine(_root, "src2", "Vision-8B-Q4_K_M.gguf");
        var newMmproj = Path.Combine(_root, "src2", "mmproj-Vision-8B-F16.gguf");
        Directory.CreateDirectory(Path.GetDirectoryName(newMain)!);
        File.WriteAllBytes(newMain, new byte[256]);
        File.WriteAllBytes(newMmproj, new byte[64]);

        using (ExhaustHardLinkBudget(newMmproj))
        using (File.Open(newMmproj, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Throws<IOException>(() => LocalModelImport.Import(newMain, dir));
        }

        // The old import survives byte for byte ...
        Assert.Equal(oldMain, File.ReadAllBytes(Path.Combine(modelDir, "Vision-8B-Q4_K_M.gguf")));
        Assert.Equal(oldMmproj, File.ReadAllBytes(Path.Combine(modelDir, "mmproj-Vision-8B-F16.gguf")));

        // ... the half-filled staging directory this operation created is
        // gone — nothing that looks like staging is left behind ...
        Assert.Equal(new[] { modelDir }, Directory.GetFileSystemEntries(dir));

        // ... and a clean re-import replaces.
        var second = LocalModelImport.Import(newMain, dir);
        Assert.True(second.ReplacedExisting);
        Assert.Equal(2, second.FileCount);
        Assert.Equal(256, new FileInfo(Path.Combine(modelDir, "Vision-8B-Q4_K_M.gguf")).Length);
        Assert.Equal(64, new FileInfo(Path.Combine(modelDir, "mmproj-Vision-8B-F16.gguf")).Length);
    }

    [Fact]
    public void Import_LeavesStagingPathsItDidNotCreateAlone()
    {
        // Staging names are unique per operation and only the exact paths an
        // operation created are ever cleaned up. Foreign entries that merely
        // match the staging name pattern must survive an import untouched —
        // above all a DIRECTORY replacement, whose backup-rename / publish /
        // backup-delete swap is the code most likely to sweep a look-alike.
        // The foreign directory is a valid import of a DIFFERENT model (its
        // own id, a real .gguf inside) whose name matches the pattern.
        var dir = Path.Combine(_root, "models");
        Directory.CreateDirectory(dir);
        var foreignFile = Path.Combine(dir, ".import-staging-cafebabe");
        File.WriteAllBytes(foreignFile, new byte[7]);
        var foreignDir = Path.Combine(dir, ".import-staging-deadbeef");
        Directory.CreateDirectory(foreignDir);
        File.WriteAllBytes(Path.Combine(foreignDir, "Other-Model-Q4_0.gguf"), new byte[3]);

        // A stale import of the model being replaced, under the directory
        // layout — so the import below runs the whole replacement swap.
        var main = WriteSource("Vision-8B-Q4_K_M.gguf", size: 512);
        Sidecar("mmproj-Vision-8B-F16.gguf");
        var modelDir = Path.Combine(dir, "Vision-8B-Q4_K_M");
        Directory.CreateDirectory(modelDir);
        File.WriteAllBytes(Path.Combine(modelDir, "Vision-8B-Q4_K_M.gguf"), new byte[16]);

        var result = LocalModelImport.Import(main, dir);

        Assert.True(result.ReplacedExisting);
        Assert.Equal(2, result.FileCount);
        Assert.Equal(new byte[7], File.ReadAllBytes(foreignFile));
        Assert.Equal(new byte[3], File.ReadAllBytes(Path.Combine(foreignDir, "Other-Model-Q4_0.gguf")));
        Assert.Equal(512, new FileInfo(Path.Combine(modelDir, "Vision-8B-Q4_K_M.gguf")).Length);
        // The replacement landed and nothing else was left behind: no
        // staging, no backup, no half-deleted old import.
        Assert.Equal(
            new[] { foreignDir, foreignFile, modelDir }.OrderBy(p => p, StringComparer.Ordinal).ToArray(),
            Directory.GetFileSystemEntries(dir).OrderBy(p => p, StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public void Import_LongFileNames_StageUnderShortSiblingNames()
    {
        // NTFS caps a filename component at 255 characters: a valid model
        // name of 208+ characters leaves no room for a staging SUFFIX on the
        // target's name — staging must use a short sibling name instead.
        // Both layouts stage the same way: a lone file and a sidecar folder.
        var dir = Path.Combine(_root, "models");
        var stem = new string('n', 210);
        var single = LocalModelImport.Import(WriteSource(stem + ".gguf", size: 512), dir);

        Assert.Equal(Path.Combine(dir, stem + ".gguf"), single.TargetPath);
        Assert.Equal(512, new FileInfo(single.TargetPath).Length);

        var folderStem = new string('d', 210);
        var src2 = Path.Combine(_root, "src2");
        Directory.CreateDirectory(src2);
        var main = Path.Combine(src2, folderStem + "-Q4_K_M.gguf");
        File.WriteAllBytes(main, new byte[256]);
        File.WriteAllBytes(Path.Combine(src2, "mmproj-" + folderStem + "-F16.gguf"), new byte[64]);

        var folder = LocalModelImport.Import(main, dir);

        Assert.Equal(folderStem + "-Q4_K_M", folder.ModelId);
        Assert.Equal(2, folder.FileCount);
        Assert.True(File.Exists(Path.Combine(dir, folder.ModelId, folderStem + "-Q4_K_M.gguf")));
    }

    // ---- Failure injection ----

    private static byte[] Pattern(int size, int seed) =>
        Enumerable.Range(0, size).Select(i => (byte)(seed + i)).ToArray();

    /// <summary>ERROR_TOO_MANY_LINKS: the file system's per-file hard-link budget is full.</summary>
    private const int ErrorTooManyLinks = 1142;

    /// <summary>
    /// Makes <paramref name="sourcePath"/> impossible to hard-link: fills the
    /// file system's per-file hard-link budget (NTFS: 1023 extra links) with
    /// throw-away links. Windows hard-links even exclusively-locked files, so
    /// a lock alone cannot fail an import's link step — with the budget full,
    /// <c>LinkOrCopy</c> falls back to <c>File.Copy</c>, which the caller can
    /// then fail with a <see cref="FileShare.None"/> lock. The exhaustion is
    /// confirmed explicitly: the link after the last success must fail with
    /// ERROR_TOO_MANY_LINKS — any other outcome means the source is NOT
    /// link-budget-exhausted and this helper fails loudly, because the tests
    /// would otherwise exercise the link path instead of the copy failure.
    /// Dispose releases the budget again.
    /// </summary>
    private static IDisposable ExhaustHardLinkBudget(string sourcePath)
    {
        var dir = Path.Combine(Path.GetDirectoryName(sourcePath)!, "linkbudget-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var links = 0;
        while (links < 4096 && CreateHardLinkW(Path.Combine(dir, links + ".lnk"), sourcePath, IntPtr.Zero))
            links++;

        // The loop stopped on a failed link (or hit the safety cap): confirm
        // the failure really is the link budget before declaring exhaustion.
        var probeSucceeded = CreateHardLinkW(Path.Combine(dir, "budget-probe.lnk"), sourcePath, IntPtr.Zero);
        var probeError = Marshal.GetLastWin32Error();
        if (!probeSucceeded && probeError == ErrorTooManyLinks)
            return new LinkBudget(dir);

        Directory.Delete(dir, recursive: true);
        throw new InvalidOperationException(
            $"Could not exhaust the hard-link budget of '{Path.GetFileName(sourcePath)}' " +
            $"({links} links created): the next hard link " +
            (probeSucceeded
                ? "succeeded — the budget is not full."
                : $"failed with error {probeError}, not ERROR_TOO_MANY_LINKS."));
    }

    private sealed class LinkBudget(string dir) : IDisposable
    {
        public void Dispose()
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(
        string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

    [Fact]
    public void Import_HardLinkSharesContent_EditsThroughEitherNameAreVisible()
    {
        // A hard link IS the opened file — not a snapshot. Later edits to the
        // source are automatically the import's content (and re-open needs no
        // re-import: size + last-write time agree through both names).
        var source = WriteSource("model.gguf");
        var dir = Path.Combine(_root, "models");
        var first = LocalModelImport.Import(source, dir);
        Assert.Equal(LocalModelImportOutcome.Linked, first.Outcome);

        File.WriteAllBytes(source, new byte[77]);

        Assert.Equal(77, new FileInfo(first.TargetPath).Length);
        Assert.Equal(LocalModelImportOutcome.AlreadyPresent, LocalModelImport.Import(source, dir).Outcome);
    }

    [Fact]
    public void Import_OfAFileAlreadyInTheModelsDir_IsANoOp()
    {
        var dir = Path.Combine(_root, "models");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "already-here.gguf");
        File.WriteAllBytes(path, new byte[64]);

        var result = LocalModelImport.Import(path, dir);

        Assert.Equal(LocalModelImportOutcome.AlreadyPresent, result.Outcome);
        Assert.Equal("already-here", result.ModelId);
    }

    [Fact]
    public void Import_CreatesTheModelsDir_WhenMissing()
    {
        var source = WriteSource("model.gguf");
        var dir = Path.Combine(_root, "fresh-models");

        var result = LocalModelImport.Import(source, dir);

        Assert.True(Directory.Exists(dir));
        Assert.True(File.Exists(result.TargetPath));
    }

    [Fact]
    public void Import_MissingSource_Throws()
    {
        Assert.Throws<FileNotFoundException>(() =>
            LocalModelImport.Import(Path.Combine(_root, "nope.gguf"), Path.Combine(_root, "models")));
    }

    [Fact]
    public void ManagedModelsDir_IsWhereTheOutOfPackageServerSeesIt()
    {
        // NOT %LOCALAPPDATA%\Llama: MSIX virtualization redirects the app's
        // writes there, while the server (outside the package identity)
        // scans the real path — the API-key-file instance of this trap
        // is issue #107. The user profile is never virtualized.
        Assert.Equal(
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".llama", "models"),
            LlamaManager.ManagedModelsDir);
        Assert.DoesNotContain("LocalAppData", LlamaManager.ManagedModelsDir);
    }

    // ---- Sidecars: mmproj / draft / shards (llama.cpp models-dir rules) ----

    private string Sidecar(string name, int size = 128)
    {
        var dir = Path.Combine(_root, "src");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, name);
        File.WriteAllBytes(path, new byte[size]);
        return path;
    }

    [Fact]
    public void CollectModelFiles_PicksUpTheMmprojSidecar()
    {
        var main = WriteSource("Vision-8B-Q4_K_M.gguf");
        var mmproj = Sidecar("mmproj-Vision-8B-F16.gguf");

        var files = LocalModelImport.CollectModelFiles(main);

        Assert.Contains(main, files);
        Assert.Contains(mmproj, files);
        Assert.Equal(2, files.Count);
    }

    [Fact]
    public void CollectModelFiles_PrefersTheQuantMatchingMmproj()
    {
        var main = WriteSource("Vision-8B-Q4_K_M.gguf");
        var mismatched = Sidecar("mmproj-Vision-8B-Q8_0.gguf");
        var matched = Sidecar("mmproj-Vision-8B-Q4_K_M.gguf");

        var files = LocalModelImport.CollectModelFiles(main);

        Assert.Contains(matched, files);
        Assert.DoesNotContain(mismatched, files);
    }

    [Fact]
    public void CollectModelFiles_KeepsOneDraftSidecar()
    {
        var main = WriteSource("model.gguf");
        var draft = Sidecar("mtp-model.gguf");

        var files = LocalModelImport.CollectModelFiles(main);

        Assert.Equal(new[] { main, draft }, files);
    }

    [Fact]
    public void CollectModelFiles_CollectsShardSiblings()
    {
        var shard1 = WriteSource("Big-00001-of-00002.gguf");
        var shard2 = Sidecar("Big-00002-of-00002.gguf");
        Sidecar("unrelated.gguf");

        var files = LocalModelImport.CollectModelFiles(shard1);

        Assert.Contains(shard1, files);
        Assert.Contains(shard2, files);
        Assert.Equal(2, files.Count);
    }

    [Fact]
    public void CollectModelFiles_CollectsShardSiblings_AcrossCase()
    {
        // NTFS is case-preserving: "Big-00001-..." + "BIG-00002-..." is one
        // legal shard set. Matching the set base case-sensitively would drop
        // the sibling and load the model truncated.
        var shard1 = WriteSource("Big-00001-of-00002.gguf");
        var shard2 = Sidecar("BIG-00002-of-00002.gguf");
        Sidecar("unrelated.gguf");

        var files = LocalModelImport.CollectModelFiles(shard1);

        Assert.Contains(shard1, files);
        Assert.Contains(shard2, files);
        Assert.Equal(2, files.Count);
    }

    [Fact]
    public void CollectModelFiles_AloneModel_ImportsJustItself()
    {
        var main = WriteSource("lonewolf.gguf");

        Assert.Equal(new[] { main }, LocalModelImport.CollectModelFiles(main));
    }

    [Fact]
    public void CollectModelFiles_MatchesMmprojAndDraftNames_CaseInsensitively()
    {
        // llama.cpp's C++ name checks are case-insensitive: whatever the case,
        // MMPROJ-MODEL-F16.GGUF is a projector and MTP-model.gguf a draft.
        var main = WriteSource("model.gguf");
        var draft = Sidecar("MTP-model.gguf");
        var mmproj = Sidecar("MMPROJ-MODEL-F16.GGUF");

        var files = LocalModelImport.CollectModelFiles(main);

        Assert.Equal(new[] { main, draft, mmproj }, files);
        Assert.True(LocalModelImport.IsMmprojPath(mmproj));
        Assert.False(LocalModelImport.IsMmprojPath(main));
    }

    [Fact]
    public void CollectModelFiles_ShardQuantMatching_UsesTheSetBaseNotTheShardStem()
    {
        // The stem of "big-00001-of-00002.gguf" must NOT offer the quant tag
        // "00002": a projector whose name merely mentions 00002 must not
        // displace the deterministic first mmproj.
        var shard1 = WriteSource("big-00001-of-00002.gguf");
        Sidecar("big-00002-of-00002.gguf");
        var firstMmproj = Sidecar("mmproj-aa-F16.gguf");
        Sidecar("mmproj-zz-00002.gguf");

        var files = LocalModelImport.CollectModelFiles(shard1);

        Assert.Equal(3, files.Count);
        Assert.Equal(firstMmproj, files[^1]);
    }

    [Fact]
    public void Import_WithSidecars_UsesTheDirectoryLayout()
    {
        var main = WriteSource("Vision-8B-Q4_K_M.gguf");
        var mmproj = Sidecar("mmproj-Vision-8B-F16.gguf");
        var dir = Path.Combine(_root, "models");

        var result = LocalModelImport.Import(main, dir);

        Assert.Equal("Vision-8B-Q4_K_M", result.ModelId);
        Assert.Equal(2, result.FileCount);
        var modelDir = Path.Combine(dir, "Vision-8B-Q4_K_M");
        Assert.True(File.Exists(Path.Combine(modelDir, "Vision-8B-Q4_K_M.gguf")));
        Assert.True(File.Exists(Path.Combine(modelDir, "mmproj-Vision-8B-F16.gguf")));
        // Top level stays clean — a directory import must not also drop a file.
        Assert.False(File.Exists(Path.Combine(dir, "Vision-8B-Q4_K_M.gguf")));
    }

    [Fact]
    public void Import_WithSidecars_ReopenIsANoOp()
    {
        var main = WriteSource("Vision-8B-Q4_K_M.gguf");
        Sidecar("mmproj-Vision-8B-F16.gguf");
        var dir = Path.Combine(_root, "models");
        LocalModelImport.Import(main, dir);

        var second = LocalModelImport.Import(main, dir);

        Assert.Equal(LocalModelImportOutcome.AlreadyPresent, second.Outcome);
        Assert.Equal(2, second.FileCount);
    }

    [Fact]
    public void Import_MmprojOpenedDirectly_ResolvesToTheSiblingModel()
    {
        WriteSource("Vision-8B-Q4_K_M.gguf");
        var mmproj = Sidecar("mmproj-Vision-8B-F16.gguf");
        var dir = Path.Combine(_root, "models");

        var result = LocalModelImport.Import(mmproj, dir);

        Assert.Equal("Vision-8B-Q4_K_M", result.ModelId);
        Assert.Equal(2, result.FileCount);
    }

    [Fact]
    public void Import_MmprojWithNoSiblingModel_FailsWithAGuidingMessage()
    {
        var mmproj = Sidecar("mmproj-lonely-F16.gguf");

        var ex = Assert.Throws<IOException>(() =>
            LocalModelImport.Import(mmproj, Path.Combine(_root, "models")));

        Assert.Contains("projector sidecar", ex.Message);
        Assert.Contains("Open the model file", ex.Message);
    }

    [Theory]
    [InlineData("Big-00001-of-00002.gguf", "Big")]
    [InlineData("Big-00007-of-00003.gguf", "Big")]
    [InlineData("plain.gguf", "plain")]
    [InlineData("Qwen-Coder-00001-of-00004.gguf", "Qwen-Coder")]
    public void DeriveModelId_StripsShardSuffixes(string fileName, string expected)
    {
        Assert.Equal(expected, LocalModelImport.DeriveModelId(Path.Combine(_root, "x", fileName)));
    }

    [Theory]
    [InlineData("Vision-8B-Q4_K_M", "Q4_K_M")]
    [InlineData("Vision-8B-BF16", "BF16")]
    [InlineData("model-Q8_0", "Q8_0")]
    [InlineData("Vision-8B-Instruct", null)]  // not a quant tag
    [InlineData("model", null)]
    [InlineData("a-IQ4_NL", "IQ4_NL")]
    public void ExtractQuantTag_PicksTheTrailingQuant(string stem, string? expected)
    {
        Assert.Equal(expected, LocalModelImport.ExtractQuantTag(stem));
    }
}
