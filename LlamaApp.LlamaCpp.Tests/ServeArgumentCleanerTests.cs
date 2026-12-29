using LlamaApp.Common;
using Xunit;

namespace LlamaApp.LlamaCpp.Tests;

/// <summary>
/// Tests for extracting one option family from the raw custom serve-arguments
/// text. The cleaner removes only exact aliases in option positions and keeps
/// the remaining text verbatim so quoting, paths and line breaks survive.
/// </summary>
public sealed class ServeArgumentCleanerTests
{
    private static void AssertExtracted(
        (string Arguments, string Flag, string? Value)? result,
        string expectedArguments,
        string expectedFlag,
        string? expectedValue)
    {
        Assert.NotNull(result);
        Assert.Equal(expectedArguments, result.Value.Arguments);
        Assert.Equal(expectedFlag, result.Value.Flag);
        Assert.Equal(expectedValue, result.Value.Value);
    }

    [Theory]
    [InlineData("--threads 8", "", "--threads", "8")]
    [InlineData("--threads=8", "", "--threads", "8")]
    [InlineData("-t 8", "", "-t", "8")]
    [InlineData("--threads -1", "", "--threads", "-1")]
    public void Extract_ValuedOption_ReturnsDecodedValue(
        string text, string expectedArguments, string expectedFlag, string? expectedValue)
    {
        AssertExtracted(
            ServeArgumentCleaner.Extract(text, ["--threads", "-t"], takesValue: true),
            expectedArguments, expectedFlag, expectedValue);
    }

    [Theory]
    [InlineData("--threads 4 --verbose -t 8", "--verbose", "-t", "8")]
    [InlineData("-t 4 --threads=8 --verbose", "--verbose", "--threads", "8")]
    [InlineData("--threads 4 --threads 8", "", "--threads", "8")]
    public void Extract_ValuedOption_LastOccurrenceWinsAcrossAliases(
        string text, string expectedArguments, string expectedFlag, string? expectedValue)
    {
        AssertExtracted(
            ServeArgumentCleaner.Extract(text, ["--threads", "-t"], takesValue: true),
            expectedArguments, expectedFlag, expectedValue);
    }

    [Fact]
    public void Extract_ValuedOption_PreservesQuotingPathsAndSpacing()
    {
        AssertExtracted(
            ServeArgumentCleaner.Extract(
                "  --verbose   --model \"C:\\My Models\\m.gguf\" --alias \"My Fine Model\"  ",
                ["--alias", "-a"],
                takesValue: true),
            "--verbose   --model \"C:\\My Models\\m.gguf\"",
            "--alias",
            "My Fine Model");
    }

    [Fact]
    public void Extract_ValuedOption_PreservesNewlinesBetweenRemainingArguments()
    {
        AssertExtracted(
            ServeArgumentCleaner.Extract(
                "--verbose\r\n--model \"C:\\My Models\\m.gguf\" --threads 4",
                ["--threads", "-t"],
                takesValue: true),
            "--verbose\r\n--model \"C:\\My Models\\m.gguf\"",
            "--threads",
            "4");
    }

    [Theory]
    [InlineData("--verbose --jinja --model \"C:\\My Models\\m.gguf\"", "--jinja", "--verbose --model \"C:\\My Models\\m.gguf\"")]
    [InlineData("--no-jinja --verbose", "--no-jinja", "--verbose")]
    public void Extract_PresenceOnlySwitch_RemovesSwitchAndReturnsNullValue(
        string text, string flag, string expectedArguments)
    {
        AssertExtracted(
            ServeArgumentCleaner.Extract(text, [flag], takesValue: false),
            expectedArguments, flag, null);
    }

    [Theory]
    [InlineData("--jinja=1")]
    [InlineData("--jinja-extra")]
    [InlineData("--no-jinja")]
    [InlineData("my--jinja")]
    public void Extract_PresenceOnlySwitch_MatchesOnlyExactName(string text)
    {
        Assert.Null(ServeArgumentCleaner.Extract(text, ["--jinja"], takesValue: false));
    }

    [Theory]
    [InlineData("--threads")]
    [InlineData("--threads --jinja")]
    [InlineData("-t --verbose")]
    [InlineData("--threads --alias --jinja")]
    public void Extract_ValuedOption_MissingOperand_Throws(string text)
    {
        Assert.Throws<FormatException>(
            () => ServeArgumentCleaner.Extract(text, ["--threads", "-t"], takesValue: true));
    }

    [Theory]
    [InlineData("--alias --jinja --verbose", "--verbose", "--alias", "--jinja")]
    [InlineData("-a --no-jinja", "", "-a", "--no-jinja")]
    [InlineData("--alias --alias --verbose", "--verbose", "--alias", "--alias")]
    public void Extract_TextOption_AllowsSwitchLikeValue(
        string text, string expectedArguments, string expectedFlag, string? expectedValue)
    {
        AssertExtracted(
            ServeArgumentCleaner.Extract(text, ["--alias", "-a"], takesValue: true),
            expectedArguments, expectedFlag, expectedValue);
    }

    [Theory]
    [InlineData("--alias --jinja", "--jinja", false)]
    [InlineData("--alias --no-jinja", "--no-jinja", false)]
    [InlineData("--reverse-prompt --no-jinja", "--no-jinja", false)]
    [InlineData("--alias --threads", "--threads", true)]
    public void Extract_SwitchConsumedByTextOption_IsNotRemoved(
        string text, string flag, bool takesValue)
    {
        Assert.Null(ServeArgumentCleaner.Extract(text, [flag], takesValue));
    }

    [Theory]
    [InlineData("--alias \"My Model")]
    [InlineData("--verbose --threads 4 'oops")]
    public void Extract_MalformedQuote_Throws(string text)
    {
        Assert.Throws<FormatException>(
            () => ServeArgumentCleaner.Extract(text, ["--alias", "-a"], takesValue: true));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("--verbose")]
    [InlineData("--threads-extra 4")]
    public void Extract_AbsentOrLookalike_ReturnsNull(string? text)
    {
        Assert.Null(ServeArgumentCleaner.Extract(text, ["--threads", "-t"], takesValue: true));
    }
}
