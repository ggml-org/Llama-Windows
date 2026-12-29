using LlamaApp.Llama;
using Xunit;

namespace LlamaApp.LlamaCpp.Tests;

/// <summary>
/// Tests for the enrolled model-folder scan (Settings → General → Model
/// folders): users point the app at folders of GGUF models they already
/// have; the scan finds them recursively and the renderer turns each into a
/// <c>model = path</c> section of the <c>--models-preset</c> INI the server
/// always launches with. The classification must mirror llama.cpp's own
/// models-dir scan (mmproj/draft sidecars, one shard set per model, several
/// quants per folder are several models), the scan must exclude the HF
/// cache (the server already lists it) and survive missing/odd folders, and
/// duplicate stems must disambiguate deterministically.
/// </summary>
public sealed class EnrolledFolderScannerTests : IDisposable
{
    private readonly string _root;

    public EnrolledFolderScannerTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "llama-modelfolders-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    private string WriteGguf(params string[] relativePath)
    {
        var path = Path.Combine(new[] { _root }.Concat(relativePath).ToArray());
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[64]);
        return path;
    }

    /// <summary>A GGUF header with just the architecture, one uint32 key and,
    /// when given, the deepstack layers the way Qwen3-VL files store them.</summary>
    private string WriteHeader(string name, string arch, string key, uint value, uint? deepstackLayers = null)
    {
        var path = Path.Combine(_root, name);
        using var w = new BinaryWriter(File.Create(path));
        void Text(string s) { w.Write((ulong)s.Length); w.Write(s.ToCharArray()); }
        w.Write(0x46554747u); // "GGUF"
        w.Write(3u);          // version
        w.Write(0ul);         // tensor_count
        w.Write(deepstackLayers is null ? 2ul : 3ul); // metadata_kv_count
        Text("general.architecture"); w.Write(8u); Text(arch);
        Text(key); w.Write(4u); w.Write(value);
        if (deepstackLayers is { } layers && arch == "clip")
        {
            // bool array with one entry per vision layer
            Text("clip.vision.is_deepstack_layers"); w.Write(9u); w.Write(7u); w.Write(27ul);
            for (var i = 0; i < 27; i++) w.Write(i < layers);
        }
        else if (deepstackLayers is { } count)
        {
            Text(arch + ".n_deepstack_layers"); w.Write(4u); w.Write(count);
        }
        return path;
    }

    // ---- discovery ----

    [Fact]
    public void Scan_FindsModelsRecursively_WithSidecarsAndShards()
    {
        // Two levels deep, mixed content:
        //  root/fam/model-Q4_0.gguf            (main)
        //  root/fam/model-Q8_0.gguf            (another quant = another model)
        //  root/fam/mmproj-model-Q4_0.gguf     (vision sidecar, quant-matched)
        //  root/fam/mtp-model.gguf             (draft sidecar)
        //  root/deep/nested/big-00001-of-00002.gguf, big-00002-of-00002.gguf
        var mainQ4 = WriteGguf("fam", "model-Q4_0.gguf");
        var mainQ8 = WriteGguf("fam", "model-Q8_0.gguf");
        var mmproj = WriteGguf("fam", "mmproj-model-Q4_0.gguf");
        var draft = WriteGguf("fam", "mtp-model.gguf");
        var shard1 = WriteGguf("deep", "nested", "big-00001-of-00002.gguf");
        WriteGguf("deep", "nested", "big-00002-of-00002.gguf");

        var models = EnrolledFolderScanner.Scan([_root]);

        Assert.Equal(3, models.Count);

        var q4 = Assert.Single(models, m => m.Name == "model-Q4_0");
        Assert.Equal(mainQ4, q4.ModelPath);
        Assert.Equal(mmproj, q4.MmprojPath);
        Assert.Equal(draft, q4.DraftPath);

        var q8 = Assert.Single(models, m => m.Name == "model-Q8_0");
        Assert.Equal(mainQ8, q8.ModelPath);
        // The only mmproj in the dir pairs with both quants (llama.cpp keeps
        // one per dir); the draft sidecar pairs with both too.
        Assert.Equal(mmproj, q8.MmprojPath);
        Assert.Equal(draft, q8.DraftPath);

        var shardModel = Assert.Single(models, m => m.Name == "big");
        Assert.Equal(shard1, shardModel.ModelPath);   // the FIRST shard stands for the set
        Assert.Null(shardModel.MmprojPath);
    }

    [Theory]
    [InlineData("mmproj-gemma-4-12B-it-F16.gguf")]
    [InlineData("gemma-4-12B-it.mmproj-Q8_0.gguf")]
    public void Scan_FlatFolder_PairsNamedSidecarsWithTheirOwnModel(string mmprojName)
    {
        WriteGguf("gemma-4-12B-it-qat-UD-Q4_K_XL.gguf");
        WriteGguf("qwen2.5-coder-14b-instruct-q4_k_m.gguf");
        var mmproj = WriteGguf(mmprojName);
        var draft = WriteGguf("mtp-gemma-4-12B-it.gguf");

        var models = EnrolledFolderScanner.Scan([_root]);

        var gemma = Assert.Single(models, m => m.Name.StartsWith("gemma"));
        Assert.Equal(mmproj, gemma.MmprojPath);
        Assert.Equal(draft, gemma.DraftPath);
        var qwen = Assert.Single(models, m => m.Name.StartsWith("qwen"));
        Assert.Null(qwen.MmprojPath);
        Assert.Null(qwen.DraftPath);
    }

    [Fact]
    public void Scan_FlatFolder_PairsUnnamedProjectorsByWidth()
    {
        // Many repos ship plain "mmproj-F16.gguf": only the header tells
        // which model it was made for.
        WriteHeader("gemma-4-12B-it-Q4_0.gguf", "gemma4", "gemma4.embedding_length", 3840);
        WriteHeader("Qwen3-VL-8B-Instruct-Q4_0.gguf", "qwen3vl", "qwen3vl.embedding_length", 4096);
        WriteHeader("qwen2.5-coder-14b-instruct-q4_k_m.gguf", "qwen2", "qwen2.embedding_length", 5120);
        var gemmaProj = WriteHeader("mmproj-F16.gguf", "clip", "clip.vision.projection_dim", 3840);
        var qwenProj = WriteHeader("mmproj-F16 (1).gguf", "clip", "clip.vision.projection_dim", 4096);

        var models = EnrolledFolderScanner.Scan([_root]);

        Assert.Equal(gemmaProj, Assert.Single(models, m => m.Name.StartsWith("gemma")).MmprojPath);
        Assert.Equal(qwenProj, Assert.Single(models, m => m.Name.StartsWith("Qwen3-VL")).MmprojPath);
        Assert.Null(Assert.Single(models, m => m.Name.StartsWith("qwen2.5-coder")).MmprojPath);
    }

    [Fact]
    public void Scan_FlatFolder_SharesAProjectorBetweenVariantsOfTheSameWidth()
    {
        WriteHeader("gemma-4-12B-it-Q4_0.gguf", "gemma4", "gemma4.embedding_length", 3840);
        WriteHeader("gemma-4-12B-it-qat-Q4_0.gguf", "gemma4", "gemma4.embedding_length", 3840);
        var mmproj = WriteHeader("mmproj-gemma-4-12B-it-qat-F16.gguf", "clip", "clip.vision.projection_dim", 3840);

        Assert.All(EnrolledFolderScanner.Scan([_root]), m => Assert.Equal(mmproj, m.MmprojPath));
    }

    [Theory]
    [InlineData("mmproj-Qwen3-VL-8B-Instruct-F16.gguf", null)]
    [InlineData("mmproj-F16.gguf", 3u)]
    public void Scan_FlatFolder_KeepsAProjectorFromATextModelOfTheSameEmbeddingLength(
        string mmprojName, uint? deepstackLayers)
    {
        // Both models are 4096 wide, but Qwen3-VL also takes the output of
        // its deepstack layers, so llama.cpp rejects the pair with Qwen3-8B.
        WriteHeader("Qwen3-8B-Q4_K_M.gguf", "qwen3", "qwen3.embedding_length", 4096);
        WriteHeader("Qwen3-VL-8B-Instruct-Q4_K_M.gguf", "qwen3vl", "qwen3vl.embedding_length", 4096, deepstackLayers);
        var mmproj = WriteHeader(mmprojName, "clip", "clip.vision.projection_dim", 4096, deepstackLayers);

        var models = EnrolledFolderScanner.Scan([_root]);

        Assert.Null(Assert.Single(models, m => m.Name.StartsWith("Qwen3-8B")).MmprojPath);
        Assert.Equal(mmproj, Assert.Single(models, m => m.Name.StartsWith("Qwen3-VL")).MmprojPath);
    }

    [Fact]
    public void Scan_FlatFolder_PairsNamedProjectorsOfTheSameWidthWithTheirOwnModel()
    {
        WriteHeader("gemma-3-12b-it-Q4_K_M.gguf", "gemma3", "gemma3.embedding_length", 3840);
        WriteHeader("gemma-4-12B-it-Q4_K_M.gguf", "gemma4", "gemma4.embedding_length", 3840);
        var gemma3Proj = WriteHeader("mmproj-gemma-3-12b-it-F16.gguf", "clip", "clip.vision.projection_dim", 3840);
        var gemma4Proj = WriteHeader("mmproj-gemma-4-12B-it-F16.gguf", "clip", "clip.vision.projection_dim", 3840);

        var models = EnrolledFolderScanner.Scan([_root]);

        Assert.Equal(gemma3Proj, Assert.Single(models, m => m.Name.StartsWith("gemma-3")).MmprojPath);
        Assert.Equal(gemma4Proj, Assert.Single(models, m => m.Name.StartsWith("gemma-4")).MmprojPath);
    }

    [Fact]
    public void Scan_FlatFolder_PrefersSidecarsNamedAfterTheModel()
    {
        // The generic names sort first, and the projector's quant tag matches.
        WriteGguf("gemma-4-12B-it-Q4_K_M.gguf");
        WriteGguf("mmproj-Q4_K_M.gguf");
        WriteGguf("mtp-Q8_0.gguf");
        var mmproj = WriteGguf("mmproj-gemma-4-12B-it-F16.gguf");
        var draft = WriteGguf("mtp-gemma-4-12B-it.gguf");

        var model = Assert.Single(EnrolledFolderScanner.Scan([_root]));

        Assert.Equal(mmproj, model.MmprojPath);
        Assert.Equal(draft, model.DraftPath);
    }

    [Fact]
    public void Scan_KeepsAProjectorThatMatchesNoModelInTheFolder()
    {
        // LLaVA 1.5 projectors store CLIP's own 768 here, not the model width.
        WriteHeader("llava-v1.5-7b-Q4_K.gguf", "llama", "llama.embedding_length", 4096);
        var mmproj = WriteHeader("mmproj-model-f16.gguf", "clip", "clip.vision.projection_dim", 768);

        Assert.Equal(mmproj, Assert.Single(EnrolledFolderScanner.Scan([_root])).MmprojPath);
    }

    [Fact]
    public void Scan_SkipsMmprojAndDraftsAsModels()
    {
        WriteGguf("proj", "mmproj-model.gguf");
        WriteGguf("proj", "dflash-model.gguf");
        WriteGguf("proj", "dspark-model.gguf");

        var models = EnrolledFolderScanner.Scan([_root]);

        Assert.Empty(models); // sidecars alone are no model — nothing to load
    }

    [Fact]
    public void Scan_ClassifiesUppercaseSidecarNames_CaseInsensitively()
    {
        // llama.cpp's C++ name checks are case-insensitive; ours must be too:
        // "MMPROJ-MODEL-F16.GGUF" is a projector (not a model) and
        // "MTP-model.gguf" is a draft head.
        var main = WriteGguf("fam", "model.gguf");
        var mmproj = WriteGguf("fam", "MMPROJ-MODEL-F16.GGUF");
        var draft = WriteGguf("fam", "MTP-model.gguf");

        var models = EnrolledFolderScanner.Scan([_root]);

        var model = Assert.Single(models);
        Assert.Equal(main, model.ModelPath);
        Assert.Equal(mmproj, model.MmprojPath);
        Assert.Equal(draft, model.DraftPath);
    }

    [Fact]
    public void Scan_SkipsNonFirstShards()
    {
        // A set missing its first shard cannot load — don't list it.
        WriteGguf("s", "mid-00002-of-00003.gguf");
        WriteGguf("s", "mid-00003-of-00003.gguf");

        var models = EnrolledFolderScanner.Scan([_root]);

        Assert.Empty(models);
    }

    [Fact]
    public void Scan_ExcludesTheCacheAndManagedDirs()
    {
        var cache = Path.Combine(_root, "cache");
        var managed = Path.Combine(_root, "managed");
        WriteGguf("cache", "cached-model-Q4_0.gguf");
        WriteGguf("managed", "imported-model-Q4_0.gguf");
        var mine = WriteGguf("mine", "my-model-Q4_0.gguf");

        var models = EnrolledFolderScanner.Scan([_root], [cache, managed]);

        var model = Assert.Single(models);
        Assert.Equal("my-model-Q4_0", model.Name);
        Assert.Equal(mine, model.ModelPath);
    }

    [Fact]
    public void Scan_MissingFolder_IsSkippedQuietly()
    {
        var missing = Path.Combine(_root, "does-not-exist");
        var mine = WriteGguf("mine", "my-model.gguf");

        var models = EnrolledFolderScanner.Scan([missing, _root]);

        var model = Assert.Single(models);
        Assert.Equal(mine, model.ModelPath);
    }

    [Fact]
    public void Scan_DedupesAcrossOverlappingFolders()
    {
        var model = WriteGguf("fam", "model-Q4_0.gguf");
        var parent = _root; // contains fam/ — enrolled twice via nested roots

        var models = EnrolledFolderScanner.Scan([parent, Path.Combine(parent, "fam")]);

        var found = Assert.Single(models);
        Assert.Equal(model, found.ModelPath);
    }

    // ---- naming ----

    [Fact]
    public void DuplicateStems_GetParentPrefixedNames()
    {
        // Same file name in two enrolled folders: both are listed, both
        // loadable, deterministic names — parent prefix breaks the tie.
        var a = WriteGguf("alpha", "twin-Q4_0.gguf");
        var b = WriteGguf("beta", "twin-Q4_0.gguf");

        var models = EnrolledFolderScanner.Scan([Path.Combine(_root, "alpha"), Path.Combine(_root, "beta")]);

        Assert.Equal(2, models.Count);
        Assert.Equal(
            new[] { "alpha-twin-Q4_0", "beta-twin-Q4_0" },
            models.Select(m => m.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray());
        Assert.Equal(
            new[] { a, b }.OrderBy(p => p, StringComparer.OrdinalIgnoreCase),
            models.Select(m => m.ModelPath).OrderBy(p => p, StringComparer.OrdinalIgnoreCase));
    }

    [Fact]
    public void DuplicateStems_UnderABracketedParent_AreDroppedNotRendered()
    {
        // A parent folder named with ']' would end the INI section early
        // ([bad]dir-stem] parses as [bad]) and misapply the preset. The unsafe
        // twin is dropped, the safe twin kept, and no rendered section name
        // carries a bracket.
        var safe = WriteGguf("good", "stem.gguf");
        WriteGguf("bad]dir", "stem.gguf");

        var models = EnrolledFolderScanner.Scan([_root]);

        var model = Assert.Single(models);
        Assert.Equal(safe, model.ModelPath);
        Assert.Equal("good-stem", model.Name);
        Assert.DoesNotContain(']', model.Name);
        Assert.DoesNotContain('[', model.Name);

        var ini = EnrolledFolderScanner.RenderSections(models);
        Assert.Equal($"[good-stem]\nmodel = {safe}\n\n", ini);
        Assert.All(
            ini.Split('\n').Where(l => l.StartsWith('[')),
            line => Assert.DoesNotContain(']', line[..^1]));
    }

    [Fact]
    public void SharedStems_PrefixOneAncestorPerCollision_NeverRepeatTheParent()
    {
        // root/fam/stem.gguf + root/other/stem.gguf share a stem and root/fam-stem.gguf
        // (unique stem) claims "fam-stem" first. The fam twin must climb to
        // its GRANDPARENT ("…-fam-stem"), never re-prepend its own parent
        // ("fam-fam-stem" — the pre-fix bug).
        var fam = WriteGguf("fam", "stem.gguf");
        WriteGguf("other", "stem.gguf");
        var claimed = WriteGguf("fam-stem.gguf");

        var models = EnrolledFolderScanner.Scan([_root]);

        Assert.Equal(3, models.Count);
        Assert.All(models, m => Assert.DoesNotContain("fam-fam", m.Name));
        var famModel = Assert.Single(models, m => m.ModelPath == fam);
        Assert.Equal(Path.GetFileName(_root) + "-fam-stem", famModel.Name);
        Assert.Equal("fam-stem", Assert.Single(models, m => m.ModelPath == claimed).Name);
        Assert.Single(models, m => m.Name == "other-stem");
    }

    // ---- rendering ----

    [Fact]
    public void RenderSections_PinsTheExactIniShape()
    {
        // The INI grammar (llama.cpp preset.cpp): keys are ident-shaped
        // ("model", "mmproj", "spec-draft-model"), values run to end of line,
        // sections accept anything but ']'. Paths are absolute.
        var models = new[]
        {
            new EnrolledFolderModel("fam-model-Q4_0",
                @"D:\models\fam\model-Q4_0.gguf",
                @"D:\models\fam\mmproj-model-Q4_0.gguf",
                @"D:\models\fam\mtp-model.gguf"),
            new EnrolledFolderModel("plain", @"E:\solo.gguf", null, null),
        };

        Assert.Equal(
            "[fam-model-Q4_0]\n" +
            "model = D:\\models\\fam\\model-Q4_0.gguf\n" +
            "mmproj = D:\\models\\fam\\mmproj-model-Q4_0.gguf\n" +
            "spec-draft-model = D:\\models\\fam\\mtp-model.gguf\n" +
            "\n" +
            "[plain]\n" +
            "model = E:\\solo.gguf\n" +
            "\n",
            EnrolledFolderScanner.RenderSections(models));
    }

    [Fact]
    public void RenderSections_EmptyForNoModels()
    {
        Assert.Equal("", EnrolledFolderScanner.RenderSections([]));
    }

    [Fact]
    public void ScanToRender_EndToEnd_MatchesAServeablePreset()
    {
        // The whole chain the server consumes: files on disk → INI text a
        // llama-server would parse (section, model key, sidecar keys).
        var main = WriteGguf("fam", "model-Q8_0.gguf");
        var mmproj = WriteGguf("fam", "mmproj-model-Q8_0.gguf");

        var ini = EnrolledFolderScanner.RenderSections(
            EnrolledFolderScanner.Scan([Path.Combine(_root, "fam")]));

        Assert.Equal(
            "[model-Q8_0]\n" +
            $"model = {main}\n" +
            $"mmproj = {mmproj}\n\n",
            ini);
    }
}
