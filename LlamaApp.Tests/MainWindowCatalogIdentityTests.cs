using LlamaApp.HuggingFace;
using LlamaApp.Views;
using Xunit;

namespace LlamaApp.Tests;

/// <summary>
/// The tray model list's catalog-identity rules in
/// <see cref="MainWindow"/>: a server-reported model enriches with the catalog
/// build of ITS OWN quant (never the repo's first build), and a row is only
/// adopted/re-keyed for a server id whose quant can actually be that row's
/// build — downloading Q8_0 must never steal the Q4_0 row.
/// </summary>
public sealed class MainWindowCatalogIdentityTests
{
    private static Repository Build(string? quant, string size) => new()
    {
        Name = "org/repo",
        Quant = quant,
        Description = "",
        License = "",
        Parameters = "7B",
        Size = size,
    };

    // ----- SelectCatalogBuild: per-quant catalog enrichment -----------------

    [Theory]
    [InlineData("Q8_0")]
    [InlineData("q8_0")]
    public void SelectCatalogBuild_Exact_Quant_Wins(string quant)
    {
        var first = Build("Q4_0", "4 GB");
        var wanted = Build("Q8_0", "8 GB");

        Assert.Same(wanted, MainWindow.SelectCatalogBuild([first, wanted], quant));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void SelectCatalogBuild_Bare_Id_Falls_Back_To_First(string? quant)
    {
        var first = Build("Q4_0", "4 GB");
        var second = Build("Q8_0", "8 GB");

        Assert.Same(first, MainWindow.SelectCatalogBuild([first, second], quant));
    }

    [Fact]
    public void SelectCatalogBuild_Unknown_Quant_Falls_Back_To_First()
    {
        var first = Build("Q4_0", "4 GB");
        var second = Build("Q8_0", "8 GB");

        Assert.Same(first, MainWindow.SelectCatalogBuild([first, second], "Q2_K"));
    }

    // ----- CanAdoptServerId: cross-quant row adoption guard -----------------

    [Fact]
    public void CanAdoptServerId_Different_Quant_Does_Not_Adopt()
    {
        Assert.False(MainWindow.CanAdoptServerId("org/repo:Q8_0", "Q4_0", rowIsDownloading: false));
    }

    [Theory]
    [InlineData("org/repo:Q8_0", "Q8_0")]
    [InlineData("org/repo:q8_0", "Q8_0")]
    public void CanAdoptServerId_Same_Quant_Adopts(string serverId, string rowQuant)
    {
        Assert.True(MainWindow.CanAdoptServerId(serverId, rowQuant, rowIsDownloading: false));
    }

    [Fact]
    public void CanAdoptServerId_Bare_Id_Adopts_A_Downloading_Row()
    {
        Assert.True(MainWindow.CanAdoptServerId("org/repo", "Q4_0", rowIsDownloading: true));
    }

    [Fact]
    public void CanAdoptServerId_MidDownload_Row_Adopts_The_Server_Resolved_Quant()
    {
        Assert.True(MainWindow.CanAdoptServerId("org/repo:Q8_0", "Q4_0", rowIsDownloading: true));
    }
}
