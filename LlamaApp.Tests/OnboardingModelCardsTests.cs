using System.Text.Json;
using LlamaApp.HuggingFace;
using Xunit;

namespace LlamaApp.Tests;

/// <summary>
/// Unit tests for the onboarding starter-card selection
/// (<see cref="OnboardingModelCards.Select"/>): the curated four-card set in
/// display order, the conservative quant ladder (Q4_K_M then Q4_0), the
/// catalog metadata a card preserves, and fallback after a catalog rotation.
/// All catalog data is in memory with fake repos — no network.
/// </summary>
public class OnboardingModelCardsTests
{
    // ----- Select(IReadOnlyList<ModelFamily>) --------------------------------

    [Fact]
    public void Select_Returns_The_Four_Curated_Cards_In_Display_Order()
    {
        // Scrambled catalog order plus an unrelated featured family: the
        // result is exactly the curated entries, in curated order.
        var families = new[] { Qwen38(), Decoy(), Gemma4(), Lfm3Omni(), Lfm25() };

        var cards = OnboardingModelCards.Select(families);

        Assert.Equal(
            new[] { "LFM 3 Omni 2B", "Gemma 4 E4B", "LFM 2.5 24B-A2B", "Qwen 3.8 27B" },
            cards.Select(c => c.Name));
        Assert.Equal(
            new[]
            {
                "test/lfm3-omni-2b:Q4_K_M",
                "test/gemma-4-e4b:Q4_0",
                "test/lfm2.5-24b-a2b:Q4_K_M",
                "test/qwen3.8-27b:Q4_K_M",
            },
            cards.Select(c => c.ModelId));
    }

    [Fact]
    public void Card_Preserves_The_Catalog_Display_Metadata()
    {
        var card = Assert.Single(OnboardingModelCards.Select(new[] { Gemma4() }));

        Assert.Equal("Gemma 4 E4B", card.Name);
        Assert.Equal("Gemma 4", card.FamilyName);
        Assert.Equal("E4B", card.Parameters);
        Assert.Equal("test/gemma-4-e4b", card.Repo);
        Assert.Equal("Q4_0", card.Quant);
        Assert.Equal("4.6 GB", card.Size);
        Assert.Equal(4_600_000_000UL, card.SizeBytes);
        Assert.Equal("Gemma 4 description", card.Description);
        Assert.Equal("Gemma 4 brand", card.Brand);
        Assert.Equal("Apache-2.0", card.License);
        Assert.Equal(new[] { "text", "image" }, card.InputModalities);
        Assert.Equal("test/gemma-4-e4b:Q4_0", card.ModelId);
    }

    [Fact]
    public void Card_Offers_A_Model_Specific_Accessible_Action_Name()
    {
        // Every card's action button carries the same visible label, so the
        // accessible name must name the model (and its quant pick) to stay
        // tellable apart across the curated set.
        var card = Assert.Single(OnboardingModelCards.Select(new[] { Gemma4() }));

        Assert.Equal("Download & load Gemma 4 E4B (Q4_0, 4.6 GB)", card.DownloadButtonName);
    }

    // ----- conservative quant ladder -----------------------------------------

    [Fact]
    public void Select_Prefers_Q4_K_M_Even_When_A_Fidelity_Quant_Is_Larger()
    {
        var family = Family("LFM 2.5",
            Size("LFM 2.5 24B-A2B", "24B-A2B",
                Build("Q8_0", "25.5 GB", 25_493_733_408, "test/lfm2.5-24b-a2b"),
                Build("Q6_K", "19.0 GB", 19_000_000_000, "test/lfm2.5-24b-a2b"),
                Build("Q4_K_M", "14.5 GB", 14_526_259_232, "test/lfm2.5-24b-a2b"),
                Build("Q4_0", "12.0 GB", 12_000_000_000, "test/lfm2.5-24b-a2b")));

        var card = Assert.Single(OnboardingModelCards.Select(new[] { family }));

        Assert.Equal("Q4_K_M", card.Quant);
        Assert.Equal("test/lfm2.5-24b-a2b:Q4_K_M", card.ModelId);
    }

    [Fact]
    public void Select_Falls_Back_To_Q4_0_When_Q4_K_M_Is_Missing()
    {
        // The Gemma 4 shape above ships only Q8_0 and Q4_0: the ladder falls
        // to Q4_0 — never to the larger Q8_0.
        var card = Assert.Single(OnboardingModelCards.Select(new[] { Gemma4() }));

        Assert.Equal("Q4_0", card.Quant);
    }

    [Theory]
    [InlineData(null, "Q4_K_M")]
    [InlineData("   ", "Q4_K_M")]
    [InlineData("test/..", "Q4_K_M")]
    [InlineData("test/model:Q8_0", "Q4_K_M")]
    [InlineData("test/repo/file", "Q4_K_M")]
    [InlineData("test/model", null)]
    [InlineData("test/model", " ")]
    [InlineData("test/model", "Q4_K_M:Q8_0")]
    [InlineData("test/model", "path/Q4_K_M")]
    [InlineData("test/model", "Q4_K_M.gguf")]
    [InlineData("test/model", "Q4_0_4_4")]
    public void Select_Rejects_Malformed_Downloads_Before_Ranking(string? repo, string? quant)
    {
        var family = Family("Gemma 4", Size("Gemma 4 E4B", "E4B",
            Build(quant!, "5 GB", 5_000_000_000, repo!),
            Build("Q4_0", "4 GB", 4_000_000_000, "test/usable")));

        var card = Assert.Single(OnboardingModelCards.Select(new[] { family }));

        Assert.Equal("test/usable:Q4_0", card.ModelId);
    }

    [Fact]
    public void Select_Keeps_The_Exact_Repository_Quant_When_Ranking_A_Prefixed_Build()
    {
        var family = Family("Gemma 4", Size("Gemma 4 E4B", "E4B",
            Build("Q4_0", "4 GB", 4_000_000_000, "test/other"),
            Build("ud-q4_K_M", "5 GB", 5_000_000_000, "Orgless-GGUF")));

        var card = Assert.Single(OnboardingModelCards.Select(new[] { family }));

        Assert.Equal(Catalog.Flatten(new[] { family })[1].ServerModelId, card.ModelId);
        Assert.Equal("Download & load Gemma 4 E4B (ud-q4_K_M, 5 GB)", card.DownloadButtonName);
    }

    // ----- missing families, sizes and builds --------------------------------

    [Fact]
    public void Select_Skips_Missing_Families_Sizes_And_Ladder_Builds()
    {
        // "Gemma 4 E4B" exists but ships no conservative-ladder build;
        // "LFM 2.5 24B-A2B" exists but has no builds at all; "Qwen 3.8 27B" is
        // missing from the catalog entirely. Only "LFM 3 Omni 2B" yields a
        // valid card.
        var noLadderBuild = Family("Gemma 4",
            Size("Gemma 4 E2B", "E2B",
                Build("Q8_0", "5.5 GB", 5_500_000_000, "test/gemma-4-e2b")),
            Size("Gemma 4 E4B", "E4B",
                Build("Q8_0", "8.6 GB", 8_600_000_000, "test/gemma-4-e4b")));
        var noBuilds = Family("LFM 2.5", Size("LFM 2.5 24B-A2B", "24B-A2B"));

        var cards = OnboardingModelCards.Select(
            new[] { Lfm3Omni(), noLadderBuild, noBuilds });

        Assert.Equal(new[] { "LFM 3 Omni 2B" }, cards.Select(c => c.Name));
    }

    [Fact]
    public void Select_Of_An_Empty_Catalog_Returns_No_Cards()
    {
        Assert.Empty(OnboardingModelCards.Select(Array.Empty<ModelFamily>()));
    }

    [Fact]
    public void Select_Skips_Bad_And_Duplicate_Matches_Without_Filling_Holes_With_Featured_Models()
    {
        var broken = Family("Gemma 4", Size("Gemma 4 E4B", "E4B"));
        var alias = Family("Gemma 4", Size("Gemma 4 E4B", "E4B",
            Build("q4_k_m", "1.1 GB", 1_099_630_048, "TEST/LFM3-OMNI-2B")));

        var cards = OnboardingModelCards.Select(new[] { broken, alias, Decoy(), Gemma4(), Lfm3Omni() });

        Assert.Equal(new[] { "test/lfm3-omni-2b:Q4_K_M", "test/gemma-4-e4b:Q4_0" },
            cards.Select(card => card.ModelId));
    }

    [Fact]
    public void Select_After_Rotation_Ranks_One_Ladder_Pick_Per_Featured_Text_Family()
    {
        var first = Family("New",
            Size("New Large", "8B", Build("Q4_0", "4 GB", 4_000_000_000, "test/large")),
            Size("New Small", "1B",
                Build("Q4_0", "400 MB", 400_000_000, "test/small"),
                Build("Q4_K_M", "600 MB", 600_000_000, "test/small")));
        var duplicate = Family("NEW", Size("New Medium", "2B",
            Build("Q4_0", "1 GB", 1_000_000_000, "test/medium")));
        var alias = Family("Alias", Size("Other", "1B",
            Build("q4_k_m", "600 MB", 600_000_000, "TEST/SMALL")));
        var unknown = Family("Unknown", Size("Unknown 1B", "1B",
            Build("Q4_K_M", "1 GB", 0, "test/unknown")));

        var cards = OnboardingModelCards.Select(new[] { unknown, duplicate, first, alias, Decoy() });

        Assert.Equal(new[] { "test/qwen3.5-small:Q4_0", "test/small:Q4_K_M", "test/unknown:Q4_K_M" },
            cards.Select(card => card.ModelId));
        Assert.Equal("New Small", cards[1].Name);
        Assert.Equal("New brand", cards[1].Brand);
        Assert.Equal("600 MB", cards[1].Size);
    }

    [Fact]
    public void Select_After_Rotation_Limits_The_Result_To_The_Four_Smallest_Known_Downloads()
    {
        var families = new[] { 0, 5, 3, 1, 4, 2 }.Select(n => Family($"Next {n}",
            Size($"Next {n} 1B", "1B", Build("Q4_0", $"{n} GB", (ulong)n * 1_000_000_000, $"test/{n}"))));

        var cards = OnboardingModelCards.Select(families.ToArray());

        Assert.Equal(new[] { "test/1", "test/2", "test/3", "test/4" }, cards.Select(card => card.Repo));
    }

    [Fact]
    public void Select_After_Rotation_Requires_A_Named_Featured_Text_Model_With_A_Usable_Build()
    {
        var build = Build("Q4_0", "1 GB", 1_000_000_000, "test/model");
        var unfeatured = new ModelFamily { Name = "Other", Sizes = new[] { Size("Other 1B", "1B", build) } };
        var nonText = Family("Image", new ModelFamilySize
        {
            Name = "Image 1B", InputModalities = new[] { "image" }, Builds = new[] { build },
        });
        var blank = Family("Blank", Size(" ", "1B", build));
        var unsupported = Family("Gemma 4", Size("Gemma 4 E4B", "E4B",
            Build("Q8_0", "8 GB", 8_000_000_000, "test/gemma")));

        Assert.Empty(OnboardingModelCards.Select(new[] { unfeatured, nonText, blank, unsupported }));
    }

    [Fact]
    public void Select_After_Rotation_Excludes_Featured_Embedding_Models_Even_With_Text_Input()
    {
        const string json = """
            [
              {"name":"Encoder","featured":true,"embedding":true,"sizes":[
                {"name":"Encoder 1B","inputModalities":["text"],"builds":[
                  {"repo":"test/encoder","quant":"Q4_0","size":"1 GB","sizeBytes":1000000000}]}]},
              {"name":"Chat","featured":true,"sizes":[
                {"name":"Chat 2B","vision":true,"builds":[
                  {"repo":"test/chat","quant":"Q4_K_M","size":"2 GB","sizeBytes":2000000000}]}]}
            ]
            """;
        var catalog = JsonSerializer.Deserialize(json, HubJsonContext.Default.CatalogFamilyArray)!;

        var card = Assert.Single(OnboardingModelCards.Select(catalog.Select(Catalog.ToModelFamily).ToArray()));

        Assert.Equal("test/chat:Q4_K_M", card.ModelId);
        Assert.Equal(new[] { "text", "image" }, card.InputModalities);
    }

    [Fact]
    public void CuratedName_CannotOverrideAnExplicitNonChatModality()
    {
        var imageOnly = Family("Gemma 4", new ModelFamilySize
        {
            Name = "Gemma 4 E4B", Params = "E4B", InputModalities = new[] { "image" },
            Builds = new[] { Build("Q4_0", "4 GB", 4_000_000_000, "test/image-only") },
        });

        var card = Assert.Single(OnboardingModelCards.Select(new[] { imageOnly, Decoy() }));

        Assert.Equal("test/qwen3.5-small:Q4_0", card.ModelId);
    }

    // ----- entry-size resolution ---------------------------------------------

    [Fact]
    public void Select_Uses_The_Family_Entry_Size_When_The_Entry_Names_The_Family()
    {
        // The curated name matches the family alone ("Gemma 4 E4B" as a
        // family name): the card uses the family's entry size — the first
        // catalog size offering a ladder build — not the Q8_0-only size
        // listed first.
        var family = Family("Gemma 4 E4B",
            Size("E2B", "E2B", Build("Q8_0", "5.5 GB", 5_500_000_000, "test/gemma-4-e2b")),
            Size("E4B", "E4B", Build("Q4_0", "4.6 GB", 4_600_000_000, "test/gemma-4-e4b")));

        var card = Assert.Single(OnboardingModelCards.Select(new[] { family }));

        Assert.Equal("E4B", card.Name);
        Assert.Equal("E4B", card.Parameters);
        Assert.Equal("test/gemma-4-e4b:Q4_0", card.ModelId);
    }

    [Fact]
    public void Select_Matches_The_Entry_By_Family_Name_Plus_Params()
    {
        // Sizes whose display names omit the family prefix still resolve
        // through family.Name + " " + size.Params ("Gemma 4" + " " + "E4B"),
        // so the entry size named by the curated entry wins over E2B.
        var family = Family("Gemma 4",
            Size("E2B", "E2B", Build("Q8_0", "5.5 GB", 5_500_000_000, "test/gemma-4-e2b")),
            Size("E4B", "E4B", Build("Q4_0", "4.6 GB", 4_600_000_000, "test/gemma-4-e4b")));

        var card = Assert.Single(OnboardingModelCards.Select(new[] { family }));

        Assert.Equal("E4B", card.Name);
        Assert.Equal("Gemma 4", card.FamilyName);
        Assert.Equal("test/gemma-4-e4b:Q4_0", card.ModelId);
    }

    // ----- In-memory catalog shapes (fake repos; display metadata is real) ---

    private static ModelFamily Lfm3Omni() => Family("LFM 3 Omni",
        Size("LFM 3 Omni 2B", "2B",
            Build("Q8_0", "1.8 GB", 1_846_240_736, "test/lfm3-omni-2b"),
            Build("Q4_K_M", "1.1 GB", 1_099_630_048, "test/lfm3-omni-2b")));

    private static ModelFamily Gemma4() => Family("Gemma 4",
        Size("Gemma 4 E2B", "E2B",
            Build("Q8_0", "5.5 GB", 5_500_000_000, "test/gemma-4-e2b")),
        Size("Gemma 4 E4B", "E4B",
            Build("Q8_0", "8.6 GB", 8_600_000_000, "test/gemma-4-e4b"),
            Build("Q4_0", "4.6 GB", 4_600_000_000, "test/gemma-4-e4b")));

    private static ModelFamily Lfm25() => Family("LFM 2.5",
        Size("LFM 2.5 24B-A2B", "24B-A2B",
            Build("Q8_0", "25.5 GB", 25_493_733_408, "test/lfm2.5-24b-a2b"),
            Build("Q4_K_M", "14.5 GB", 14_526_259_232, "test/lfm2.5-24b-a2b")));

    private static ModelFamily Qwen38() => Family("Qwen 3.8",
        Size("Qwen 3.8 27B", "27B",
            Build("Q8_0", "28.6 GB", 28_595_763_552, "test/qwen3.8-27b"),
            Build("Q4_K_M", "19.0 GB", 18_973_870_432, "test/qwen3.8-27b")));

    /// <summary>An unrelated featured family eligible only after a catalog rotation.</summary>
    private static ModelFamily Decoy() => Family("Qwen 3.5 Small",
        Size("Qwen 3.5 Small 0.8B", "0.8B",
            Build("Q8_0", "812 MB", 812_000_000, "test/qwen3.5-small"),
            Build("Q4_0", "563 MB", 563_000_000, "test/qwen3.5-small")));

    private static ModelFamily Family(string name, params ModelFamilySize[] sizes) => new()
    {
        Name = name,
        Brand = name + " brand",
        Description = name + " description",
        License = "Apache-2.0",
        Featured = true,
        Sizes = sizes,
    };

    private static ModelFamilySize Size(
        string name, string parameters, params ModelFamilyBuild[] builds) => new()
    {
        Name = name,
        Params = parameters,
        InputModalities = ["text", "image"],
        Builds = builds,
    };

    private static ModelFamilyBuild Build(
        string quant, string size, ulong sizeBytes, string repo) => new()
    {
        Quant = quant,
        Size = size,
        SizeBytes = sizeBytes,
        Repo = repo,
    };
}
