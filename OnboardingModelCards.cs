using LlamaApp.HuggingFace;
using Microsoft.UI.Xaml.Media;

namespace LlamaApp;

/// <summary>
/// One curated starter-model card for first-run onboarding: the display
/// metadata a card shows plus the quant-qualified download identity. Flat on
/// purpose — the remote catalog (<see cref="ModelFamily"/>) stays the single
/// source of truth and <see cref="OnboardingModelCards"/> derives these cards
/// from it; nothing here carries a second catalog or hardcoded repos/sizes.
/// </summary>
public sealed record OnboardingModelCard
{
    /// <summary>Display name of the family's entry size, e.g. "Gemma 4 E4B".</summary>
    public required string Name { get; init; }

    /// <summary>Family display name, e.g. "Gemma 4".</summary>
    public required string FamilyName { get; init; }

    /// <summary>Human-readable parameter count of the entry size, e.g. "E4B".</summary>
    public required string Parameters { get; init; }

    /// <summary>Hugging Face repo id, e.g. "ggml-org/gemma-4-E4B-it-GGUF".</summary>
    public required string Repo { get; init; }

    /// <summary>Quantization label chosen by the ladder, e.g. "Q4_K_M" or "Q4_0".</summary>
    public required string Quant { get; init; }

    /// <summary>Human-readable download size from the catalog, e.g. "4.6 GB".</summary>
    public required string Size { get; init; }

    /// <summary>Raw download size in bytes (0 when the catalog omits it).</summary>
    public ulong SizeBytes { get; init; }

    /// <summary>One-line family description shown on the card.</summary>
    public required string Description { get; init; }

    /// <summary>Brand/publisher label, e.g. "Liquid AI" (drives the logo).</summary>
    public required string Brand { get; init; }

    /// <summary>Organization logo from the app's existing brand-asset resolver.</summary>
    public ImageSource? Logo { get; set; }

    /// <summary>License label from the catalog, e.g. "Apache 2.0".</summary>
    public required string License { get; init; }

    /// <summary>Declared inputs of the entry size, e.g. ["text", "image"].</summary>
    public IReadOnlyList<string> InputModalities { get; init; } = [];

    /// <summary>
    /// The quant-qualified id to pass to the download/load calls
    /// (<c>LlamaManager.DownloadModelAsync</c>/<c>LoadModelAsync</c>):
    /// <c>&lt;repo&gt;:&lt;quant&gt;</c> — the same form
    /// <see cref="Repository.ServerModelId"/> uses.
    /// </summary>
    public string ModelId => $"{Repo}:{Quant}";

    /// <summary>
    /// Accessible name of the card's download action ("Download &amp; load
    /// Gemma 4 E4B (Q4_0, 4.6 GB)"): it names the model and its quant pick, so
    /// the curated cards' identically labelled buttons stay tellable apart.
    /// </summary>
    public string DownloadButtonName => $"Download & load {Name} ({Quant}, {Size})";
}

/// <summary>
/// Curates the starter cards of first-run onboarding from the existing remote
/// catalog (<see cref="Catalog.FetchFamiliesAsync"/>): one card per curated
/// starter entry, in display order, built from that family's entry size and
/// the existing conservative quant ladder (Q4_K_M first, then Q4_0 — the
/// ladder <see cref="QuantSelection"/> prefers for its conservative pick).
///
/// <para>Pure and deterministic: <see cref="Select"/> takes the already
/// fetched families, so neither the UI nor the tests need the network. A
/// starter whose family, entry size, or conservative-ladder build is missing
/// from the catalog is skipped — the caller gets the available valid cards
/// and shows the retry/error UI when none are available. Repos, quant labels,
/// download sizes and display metadata always come from the catalog data.</para>
/// </summary>
public static class OnboardingModelCards
{
    /// <summary>
    /// The curated starter entries in display order, named exactly as the
    /// catalog names them: the display name of the family's entry size
    /// (<c>family.Name + " " + size.Params</c>, e.g. "Gemma 4 E4B").
    /// </summary>
    private static readonly string[] StarterEntries =
        ["LFM 3 Omni 2B", "Gemma 4 E4B", "LFM 2.5 24B-A2B", "Qwen 3.8 27B"];

    /// <summary>
    /// The conservative quant ladder, mirroring the private
    /// <see cref="QuantSelection"/> ladder: Q4_K_M (llama.cpp's default
    /// download tag) first, then Q4_0. An entry size shipping neither rung
    /// yields no card.
    /// </summary>
    private static readonly string[] ConservativeLadder =
        [QuantSelection.ConservativeQuant, "Q4_0"];

    /// <summary>
    /// Pure selection: up to four cards, one per curated starter entry in
    /// display order (independent of catalog order). Entries missing from
    /// <paramref name="families"/> — or lacking a conservative-ladder build —
    /// are skipped; an empty result means the UI should offer a retry/error.
    /// </summary>
    public static IReadOnlyList<OnboardingModelCard> Select(IReadOnlyList<ModelFamily> families)
    {
        var cards = new List<OnboardingModelCard>(StarterEntries.Length);
        foreach (var entry in StarterEntries)
        {
            if (ResolveEntry(families, entry) is { } resolved &&
                PickLadderBuild(resolved.Size) is { } build)
            {
                cards.Add(ToCard(resolved.Family, resolved.Size, build));
            }
        }
        return cards;
    }

    /// <summary>
    /// Adapter for the existing catalog fetch: loads the starter cards from
    /// <see cref="Catalog.FetchFamiliesAsync"/> in one call. Network/catalog
    /// failures propagate to the caller, which catches them and shows the
    /// onboarding retry/error UI; an empty result (the catalog currently
    /// ships none of the curated entries) calls for the same UI.
    /// </summary>
    public static async Task<IReadOnlyList<OnboardingModelCard>> LoadAsync(
        CancellationToken cancel = default)
        => Select(await Catalog.FetchFamiliesAsync(cancel));

    /// <summary>
    /// Resolves one curated entry onto a catalog (family, size) pair. The
    /// entry usually names the family's entry size directly, matched against
    /// the size's display name or <c>family.Name + " " + size.Params</c>;
    /// when it names only the family, the entry size is the family's first
    /// catalog size offering a conservative-ladder build. Null when the entry
    /// is missing from the catalog. First match in catalog order wins.
    /// </summary>
    private static (ModelFamily Family, ModelFamilySize Size)? ResolveEntry(
        IReadOnlyList<ModelFamily> families, string entry)
    {
        foreach (var family in families)
            foreach (var size in family.Sizes)
                if (IsEntrySizeName(family, size, entry))
                    return (family, size);

        foreach (var family in families)
            if (string.Equals(family.Name, entry, StringComparison.OrdinalIgnoreCase))
                foreach (var size in family.Sizes)
                    if (PickLadderBuild(size) is not null)
                        return (family, size);

        return null;
    }

    /// <summary>Whether the catalog names this (family, size) entry as <paramref name="entry"/>.</summary>
    private static bool IsEntrySizeName(ModelFamily family, ModelFamilySize size, string entry) =>
        string.Equals(size.Name, entry, StringComparison.OrdinalIgnoreCase) ||
        string.Equals($"{family.Name} {size.Params}".Trim(), entry, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The ladder pick for one entry size: the first conservative-ladder rung
    /// the size ships (Q4_K_M, then Q4_0 — labels normalized like
    /// <see cref="QuantSelection"/> does), largest build first with
    /// quant/repo tie-breaks so the pick is deterministic. Null when the size
    /// ships no conservative-ladder build.
    /// </summary>
    private static ModelFamilyBuild? PickLadderBuild(ModelFamilySize size)
    {
        foreach (var tag in ConservativeLadder)
        {
            var tagged = size.Builds
                .Where(build => string.Equals(
                    QuantSelection.ExtractQuantTag(build.Quant), tag,
                    StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(build => build.SizeBytes)
                .ThenBy(build => build.Quant, StringComparer.Ordinal)
                .ThenBy(build => build.Repo, StringComparer.Ordinal)
                .ToList();
            if (tagged.Count > 0) return tagged[0];
        }
        return null;
    }

    /// <summary>Projects one catalog entry onto its card — no data invented here.</summary>
    private static OnboardingModelCard ToCard(
        ModelFamily family, ModelFamilySize size, ModelFamilyBuild build) => new()
    {
        Name = size.Name,
        FamilyName = family.Name,
        Parameters = size.Params,
        Repo = build.Repo,
        Quant = build.Quant,
        Size = build.Size,
        SizeBytes = build.SizeBytes,
        Description = family.Description,
        Brand = family.Brand,
        License = family.License,
        InputModalities = size.InputModalities,
    };
}
