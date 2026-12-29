using LlamaApp.Common;
using Xunit;

namespace LlamaApp.LlamaCpp.Tests;

/// <summary>
/// Tests for the custom serve-arguments policy. llama.cpp honors the last
/// occurrence of a repeated flag and the custom tokens are appended after the
/// app's own, so a pasted <c>--host 0.0.0.0</c> would silently re-bind the
/// server while the Settings UI still claims localhost. The policy reserves the
/// flags the app owns and redacts secret values for the launch log.
/// </summary>
public sealed class ServeArgumentPolicyTests
{
    private static IReadOnlyList<string> Tokens(params string[] tokens) => tokens;

    // ---- Validation / reserved flags ----

    [Fact]
    public void OrdinaryArguments_Pass()
    {
        Assert.Null(ServeArgumentPolicy.Validate(Tokens("--threads", "4", "--flash-attn")));
        Assert.Null(ServeArgumentPolicy.Validate([]));
    }

    [Theory]
    [InlineData("--host")]
    [InlineData("--port")]
    [InlineData("--api-key")]
    [InlineData("--api-key-file")]
    [InlineData("--models-preset")]
    [InlineData("--models-dir")]
    [InlineData("--agent")]
    [InlineData("--no-agent")]
    [InlineData("--no_agent")]
    [InlineData("-ag")]
    [InlineData("-no-ag")]
    [InlineData("--ssl")]
    [InlineData("--ssl-key-file")]
    [InlineData("--ssl-cert-file")]
    // Secret-bearing: custom args become argv, where values leak into
    // command-line auditing (Event 4688), EDR telemetry and crash dumps.
    // The app's own protected channels cover these (HF_TOKEN env for the
    // token, --api-key-file for the key).
    [InlineData("--hf-token")]
    [InlineData("--ssl-key-pass")]
    public void ReservedFlag_IsRejected(string flag)
    {
        var error = ServeArgumentPolicy.Validate(Tokens("--threads", "4", flag, "value"));

        Assert.NotNull(error);
        Assert.Contains(flag, error);
    }

    [Theory]
    [InlineData("--HOST")]
    [InlineData("--Port=1234")]
    [InlineData("--api-key=secret")]
    [InlineData("--API-KEY")]
    public void ReservedFlag_Matched_CaseInsensitively_AndInEqualsForm(string flag)
    {
        Assert.NotNull(ServeArgumentPolicy.Validate(Tokens(flag)));
    }

    [Fact]
    public void ReservedFlag_IsReported_EvenWithoutAValue()
    {
        // "--host" with nothing after it still can't be allowed — the server
        // would read the NEXT custom token (or none) as its value.
        Assert.NotNull(ServeArgumentPolicy.Validate(Tokens("--host")));
    }

    [Theory]
    [InlineData("--threads")]
    [InlineData("--hostile")]          // prefix, not the reserved flag
    [InlineData("--ports")]
    [InlineData("my--host")]
    [InlineData("--api-keys")]
    [InlineData("--hostfile")]
    [InlineData("--agentic")]
    public void LookalikeTokens_AreNotRejected(string token)
    {
        Assert.Null(ServeArgumentPolicy.Validate(Tokens(token, "value")));
    }

    [Theory]
    [InlineData("--alias --agent")]
    [InlineData("-a '-no-ag'")]
    [InlineData("--reverse-prompt \"--no-agent\"")]
    [InlineData("--chat_template --no_agent")]
    [InlineData("--path -ag")]
    public void FlagShapedTextValues_AreNeitherMigratedNorRejected(string text)
    {
        Assert.Null(ServeArgumentPolicy.ExtractAgentMode(text));
        Assert.Null(ServeArgumentPolicy.Validate(ArgumentTokenizer.Tokenize(text)));
    }

    [Theory]
    [InlineData("--threads 4 --agent --flash-attn", "--threads 4 --flash-attn", true)]
    [InlineData("--threads 4 --no-agent\r\n--verbose", "--threads 4\r\n--verbose", false)]
    [InlineData("--threads 4\n--agent\n--verbose", "--threads 4\n--verbose", true)]
    [InlineData("--alias --agent --no-agent --verbose", "--alias --agent --verbose", false)]
    [InlineData("--alias --no-agent --agent", "--alias --no-agent", true)]
    [InlineData("--alias --alias --no-agent", "--alias --alias", false)]
    [InlineData("--verbose --agent -no-ag --jinja", "--verbose --jinja", false)]
    public void AgentSwitches_AreDistinctFromOptionValues(string text, string expected, bool enabled)
    {
        Assert.NotNull(ServeArgumentPolicy.Validate(ArgumentTokenizer.Tokenize(text)));
        var mode = ServeArgumentPolicy.ExtractAgentMode(text);
        Assert.NotNull(mode);
        Assert.Equal(expected, mode.Value.Arguments);
        Assert.Equal(enabled, mode.Value.Enabled);
        Assert.Null(ServeArgumentPolicy.Validate(ArgumentTokenizer.Tokenize(mode.Value.Arguments)));
    }

    [Theory]
    [InlineData("--host")]
    [InlineData("--api-key")]
    [InlineData("--models-dir")]
    public void TextValues_DoNotRelaxOtherReservedFlags(string reserved)
    {
        Assert.Equal(reserved, ServeArgumentPolicy.FindReservedFlag(Tokens("--alias", reserved)));
    }

    [Fact]
    public void Validate_ReportsTheFirstReservedFlag()
    {
        var error = ServeArgumentPolicy.Validate(Tokens("--port", "1", "--host", "0.0.0.0"));

        Assert.NotNull(error);
        Assert.Contains("--port", error);
    }

    // ---- Log redaction ----

    [Fact]
    public void RedactForLog_MasksSeparateValue()
    {
        Assert.Equal(
            "--api-key *** --threads 4",
            ServeArgumentPolicy.RedactForLog(Tokens("--api-key", "s3cret", "--threads", "4")));
    }

    [Fact]
    public void RedactForLog_MasksEqualsForm()
    {
        Assert.Equal(
            "--api-key=*** --threads 4",
            ServeArgumentPolicy.RedactForLog(Tokens("--api-key=s3cret", "--threads", "4")));
    }

    [Fact]
    public void RedactForLog_MasksAllKnownSecretFlags()
    {
        var redacted = ServeArgumentPolicy.RedactForLog(Tokens(
            "--api-key", "a", "--api-key-file", "b", "--hf-token", "c",
            "--ssl-key-file", "d", "--ssl-key-pass", "e"));

        Assert.Equal(
            "--api-key *** --api-key-file *** --hf-token *** --ssl-key-file *** --ssl-key-pass ***",
            redacted);
    }

    [Fact]
    public void RedactForLog_LeavesOrdinaryTokensAlone()
    {
        Assert.Equal(
            "--threads 4 --flash-attn",
            ServeArgumentPolicy.RedactForLog(Tokens("--threads", "4", "--flash-attn")));
    }

    [Fact]
    public void RedactForLog_TrailingSecretFlagWithoutValue_IsNotCorrupted()
    {
        Assert.Equal("--api-key", ServeArgumentPolicy.RedactForLog(Tokens("--api-key")));
    }
}
