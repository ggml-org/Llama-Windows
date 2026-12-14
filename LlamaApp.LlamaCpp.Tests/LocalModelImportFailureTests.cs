using LlamaApp.Llama;
using Xunit;

namespace LlamaApp.LlamaCpp.Tests;

public sealed class LocalModelImportFailureTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "llama-import-failure-" + Guid.NewGuid().ToString("N"));

    public LocalModelImportFailureTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string Write(string relative, byte value, int length = 32)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, Enumerable.Repeat(value, length).ToArray());
        return path;
    }

    private void AssertNoStaging(string models)
        => Assert.Empty(Directory.EnumerateDirectories(models, ".import-*"));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BrokenSource_PreservesThePreviousSingleFile(bool existing)
    {
        var models = Path.Combine(_root, "models");
        Directory.CreateDirectory(models);
        var target = Path.Combine(models, "model.gguf");
        if (existing) Write("models/model.gguf", 2);
        var source = Path.Combine(_root, "model.gguf");
        File.CreateSymbolicLink(source, Path.Combine(_root, "missing.gguf"));

        Assert.ThrowsAny<IOException>(() => LocalModelImport.Import(source, models));

        Assert.Equal(existing, File.Exists(target));
        if (existing) Assert.Equal(Enumerable.Repeat((byte)2, 32), File.ReadAllBytes(target));
        AssertNoStaging(models);
    }

    [Theory]
    [InlineData("mmproj-model.gguf", false)]
    [InlineData("mmproj-model.gguf", true)]
    [InlineData("mtp-model.gguf", false)]
    [InlineData("mtp-model.gguf", true)]
    public void FailedCompanion_PreservesThePreviousInstall(string companion, bool existing)
    {
        var source = Write("source/model.gguf", 1, 512);
        var models = Path.Combine(_root, "models");
        var target = Path.Combine(models, "model");
        if (existing)
        {
            Write("models/model/model.gguf", 2);
            Write("models/model/old-sidecar.gguf", 3);
        }
        var broken = Path.Combine(_root, "source", companion);
        File.CreateSymbolicLink(broken, Path.Combine(_root, "missing.gguf"));

        Assert.ThrowsAny<IOException>(() => LocalModelImport.Import(source, models));

        Assert.Equal(existing, Directory.Exists(target));
        if (existing)
        {
            Assert.Equal(Enumerable.Repeat((byte)2, 32), File.ReadAllBytes(Path.Combine(target, "model.gguf")));
            Assert.Equal(Enumerable.Repeat((byte)3, 32), File.ReadAllBytes(Path.Combine(target, "old-sidecar.gguf")));
        }
        AssertNoStaging(models);

        // Repairing the source permits a clean retry, without keeping stale sidecars.
        File.Delete(broken);
        File.WriteAllBytes(broken, new byte[64]);
        var result = LocalModelImport.Import(source, models);
        Assert.Equal(existing, result.ReplacedExisting);
        Assert.Equal(2, result.FileCount);
        Assert.Equal(File.ReadAllBytes(source), File.ReadAllBytes(result.TargetPath));
        Assert.True(File.Exists(Path.Combine(target, companion)));
        Assert.False(File.Exists(Path.Combine(target, "old-sidecar.gguf")));
        AssertNoStaging(models);
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(false, 513)]
    [InlineData(false, 2048)]
    [InlineData(true, 1)]
    [InlineData(true, 513)]
    [InlineData(true, 2048)]
    public void SuccessfulReplacement_PublishesTheCompleteModel(bool companion, int length)
    {
        var source = Write("source/model.gguf", 4, length);
        var models = Path.Combine(_root, "models");
        var target = companion ? "models/model/model.gguf" : "models/model.gguf";
        Write(target, 5, length + 1);
        if (companion)
        {
            Write("source/mmproj-model.gguf", 6, 123);
            Write("models/model/stale.gguf", 7);
        }

        var result = LocalModelImport.Import(source, models);

        Assert.True(result.ReplacedExisting);
        Assert.Equal(companion ? 2 : 1, result.FileCount);
        Assert.Equal(File.ReadAllBytes(source), File.ReadAllBytes(result.TargetPath));
        if (companion)
        {
            Assert.Equal(File.ReadAllBytes(Path.Combine(_root, "source/mmproj-model.gguf")),
                File.ReadAllBytes(Path.Combine(models, "model/mmproj-model.gguf")));
            Assert.False(File.Exists(Path.Combine(models, "model/stale.gguf")));
        }
        AssertNoStaging(models);
        Assert.Equal(LocalModelImportOutcome.AlreadyPresent, LocalModelImport.Import(source, models).Outcome);
        AssertNoStaging(models);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LockedSource_EitherImportsOrPreservesThePreviousModel(bool companion)
    {
        var source = Write("source/model.gguf", 6, 512);
        var models = Path.Combine(_root, "models");
        var target = companion ? "models/model/model.gguf" : "models/model.gguf";
        var previous = Write(target, 7);
        var lockedPath = source;
        if (companion) lockedPath = Write("source/mmproj-model.gguf", 8, 128);

        LocalModelImportResult? result = null;
        using (var held = new FileStream(lockedPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            try { result = LocalModelImport.Import(source, models); }
            catch (IOException)
            {
                Assert.Equal(Enumerable.Repeat((byte)7, 32), File.ReadAllBytes(previous));
            }
        }
        if (result is not null) Assert.Equal(File.ReadAllBytes(source), File.ReadAllBytes(result.TargetPath));
        AssertNoStaging(models);
    }

    [Fact]
    public void WindowsLockedTarget_PreservesThePreviousSingleFile()
    {
        if (!OperatingSystem.IsWindows()) return;

        var source = Write("source/model.gguf", 8, 512);
        var target = Write("models/model.gguf", 9);
        var models = Path.Combine(_root, "models");
        using (var held = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.Throws<UnauthorizedAccessException>(() => LocalModelImport.Import(source, models));
            Assert.Equal(Enumerable.Repeat((byte)9, 32), File.ReadAllBytes(target));
            AssertNoStaging(models);
        }
        Assert.True(LocalModelImport.Import(source, models).ReplacedExisting);
        AssertNoStaging(models);
    }

    [Fact]
    public void WindowsReplacement_StillUsesHardLinks()
    {
        if (!OperatingSystem.IsWindows()) return;

        var source = Write("source/model.gguf", 10, 512);
        Write("models/model.gguf", 11);
        var models = Path.Combine(_root, "models");

        var result = LocalModelImport.Import(source, models);

        Assert.Equal(LocalModelImportOutcome.Linked, result.Outcome);
        File.WriteAllBytes(source, new byte[] { 12, 13 });
        Assert.Equal(new byte[] { 12, 13 }, File.ReadAllBytes(result.TargetPath));
        AssertNoStaging(models);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LayoutSwitch_ReplacesTheOtherInstallation(bool directoryLayout)
    {
        var oldSource = Write("old/model.gguf", 21);
        if (!directoryLayout) Write("old/mmproj-model.gguf", 22);
        var models = Path.Combine(_root, "models");
        LocalModelImport.Import(oldSource, models);

        var source = Write("new/model.gguf", 23, 64);
        if (directoryLayout) Write("new/mmproj-model.gguf", 24);

        var result = LocalModelImport.Import(source, models);

        Assert.True(result.ReplacedExisting);
        Assert.Equal(directoryLayout, Directory.Exists(Path.Combine(models, "model")));
        Assert.Equal(!directoryLayout, File.Exists(Path.Combine(models, "model.gguf")));
        Assert.Equal(File.ReadAllBytes(source), File.ReadAllBytes(result.TargetPath));
        Assert.Equal(Enumerable.Repeat((byte)21, 32), File.ReadAllBytes(oldSource));
        AssertNoStaging(models);
        Assert.Equal(LocalModelImportOutcome.AlreadyPresent, LocalModelImport.Import(source, models).Outcome);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void LayoutCollision_KeepsOnlyTheRequestedInstallation(bool directoryLayout, bool identical)
    {
        var source = Write("source/model.gguf", 31, 64);
        if (directoryLayout) Write("source/mmproj-model.gguf", 32);
        var models = Path.Combine(_root, "models");
        Write("models/model.gguf", 33);
        Write("models/model/model.gguf", 34);
        Write("models/model/mmproj-model.gguf", 35);
        var target = directoryLayout ? Path.Combine(models, "model/model.gguf") : Path.Combine(models, "model.gguf");
        if (identical)
        {
            File.Copy(source, target, overwrite: true);
            File.SetLastWriteTimeUtc(target, File.GetLastWriteTimeUtc(source));
            if (directoryLayout)
            {
                var companion = Path.Combine(_root, "source/mmproj-model.gguf");
                var targetCompanion = Path.Combine(models, "model/mmproj-model.gguf");
                File.Copy(companion, targetCompanion, overwrite: true);
                File.SetLastWriteTimeUtc(targetCompanion, File.GetLastWriteTimeUtc(companion));
            }
        }

        var result = LocalModelImport.Import(source, models);

        Assert.True(result.ReplacedExisting);
        Assert.Equal(directoryLayout, Directory.Exists(Path.Combine(models, "model")));
        Assert.Equal(!directoryLayout, File.Exists(Path.Combine(models, "model.gguf")));
        Assert.Equal(File.ReadAllBytes(source), File.ReadAllBytes(result.TargetPath));
        AssertNoStaging(models);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LayoutReopen_RemovesTheOtherInstallationWithoutCopying(bool directoryLayout)
    {
        var file = Write("models/model.gguf", 41);
        var directoryFile = Write("models/model/model.gguf", 42);
        Write("models/model/mmproj-model.gguf", 43);
        var source = directoryLayout ? directoryFile : file;
        var models = Path.Combine(_root, "models");
        var bytes = File.ReadAllBytes(source);

        var result = LocalModelImport.Import(source, models);

        Assert.Equal(LocalModelImportOutcome.AlreadyPresent, result.Outcome);
        Assert.True(result.ReplacedExisting);
        Assert.Equal(bytes, File.ReadAllBytes(result.TargetPath));
        Assert.Equal(directoryLayout, Directory.Exists(Path.Combine(models, "model")));
        Assert.Equal(!directoryLayout, File.Exists(Path.Combine(models, "model.gguf")));
        AssertNoStaging(models);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LayoutFailure_PreservesTheOtherInstallation(bool directoryLayout)
    {
        var models = Path.Combine(_root, "models");
        var previous = Write(directoryLayout ? "models/model.gguf" : "models/model/model.gguf", 51);
        var source = Write("source/model.gguf", 52, 64);
        var broken = directoryLayout ? Path.Combine(_root, "source/mmproj-model.gguf") : source;
        if (!directoryLayout) File.Delete(source);
        File.CreateSymbolicLink(broken, Path.Combine(_root, "missing.gguf"));

        Assert.ThrowsAny<IOException>(() => LocalModelImport.Import(source, models));

        Assert.Equal(Enumerable.Repeat((byte)51, 32), File.ReadAllBytes(previous));
        Assert.Equal(!directoryLayout, Directory.Exists(Path.Combine(models, "model")));
        Assert.Equal(directoryLayout, File.Exists(Path.Combine(models, "model.gguf")));
        AssertNoStaging(models);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WindowsLayoutSecondBackupFailure_RestoresTheFirstBackup(bool directoryLayout)
    {
        if (!OperatingSystem.IsWindows()) return;

        var models = Path.Combine(_root, "models");
        var previousFile = Write("models/model.gguf", 61);
        var previousDirectoryFile = Write("models/model/model.gguf", 62);
        var source = Write("source/model.gguf", 63, 64);
        if (directoryLayout) Write("source/mmproj-model.gguf", 64);
        using (var held = new FileStream(previousDirectoryFile, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.ThrowsAny<IOException>(() => LocalModelImport.Import(source, models));
            Assert.Equal(Enumerable.Repeat((byte)61, 32), File.ReadAllBytes(previousFile));
            Assert.Equal(Enumerable.Repeat((byte)62, 32), File.ReadAllBytes(previousDirectoryFile));
            AssertNoStaging(models);
        }
    }
}
