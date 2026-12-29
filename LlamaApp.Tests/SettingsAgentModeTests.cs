using System.Text.Json;
using Xunit;

namespace LlamaApp.Tests;

/// <summary>
/// Tests for the persisted <c>Settings.AgentModeEnabled</c> value: agent mode
/// is on by default so the app launches the server with <c>--agent</c>, while
/// an explicit opt-out round-trips and older settings files inherit the
/// default.
/// </summary>
public sealed class SettingsAgentModeTests
{
    [Fact]
    public void AgentMode_DefaultsToEnabled()
    {
        var settings = new Settings();

        Assert.True(settings.AgentModeEnabled);
    }

    [Fact]
    public void AgentMode_MissingFromSavedJson_DefaultsToEnabled()
    {
        // A settings.json written before this field shipped has no
        // AgentModeEnabled property. Deserialization must apply the default
        // (enabled) rather than requiring the field.
        const string json = """{"ServerPort":9931,"IdleUnloadSeconds":-1}""";

        var settings = JsonSerializer.Deserialize<Settings>(json);

        Assert.NotNull(settings);
        Assert.True(settings.AgentModeEnabled);
    }

    [Fact]
    public void ProductionDeserializer_DefaultsAgentModeToEnabled_WhenMissing()
    {
        const string json = """{"ServerPort":9931}""";

        var settings = JsonSerializer.Deserialize(
            json, SettingsJsonContext.Default.Settings);

        Assert.NotNull(settings);
        Assert.True(settings.AgentModeEnabled);
    }

    [Theory]
    [InlineData("--agent", true)]
    [InlineData("-ag", true)]
    [InlineData("--no-agent", false)]
    [InlineData("--no_agent", false)]
    [InlineData("-no-ag", false)]
    [InlineData("--agent '-no-ag'", false)]
    [InlineData("--no-agent --agent", true)]
    public void LegacySwitches_MoveToCheckbox_WithoutRewritingOtherArguments(string flags, bool expected)
    {
        const string args = """--alias "my --agent model" --path 'C:\my files' --empty "" """;
        var json = JsonSerializer.SerializeToElement(new { CustomServeArguments = args + flags });

        var settings = Settings.Deserialize(json)!;

        Assert.Equal(expected, settings.AgentModeEnabled);
        Assert.Equal(args.TrimEnd(), settings.CustomServeArguments);
        Assert.Null(Common.ServeArgumentPolicy.Validate(Common.ArgumentTokenizer.Tokenize(settings.CustomServeArguments)));
    }

    [Fact]
    public void MalformedLegacyArguments_DoNotDiscardOtherSettings()
    {
        const string args = "--no-agent --alias 'broken";
        var json = JsonSerializer.SerializeToElement(new { CustomServeArguments = args, ServerPort = 9999 });

        var settings = Settings.Deserialize(json)!;

        Assert.Equal(9999, settings.ServerPort);
        Assert.Equal(args, settings.CustomServeArguments);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void RepairingLegacyQuote_RetriesMigrationEvenAfterUnrelatedSave(bool? choice, bool expected)
    {
        const string broken = "--no-agent --alias 'broken";
        var legacy = Settings.Deserialize(JsonSerializer.SerializeToElement(new { CustomServeArguments = broken }))!;
        var saved = JsonSerializer.SerializeToElement(legacy, SettingsJsonContext.Default.Settings);
        Assert.False(saved.TryGetProperty("AgentModeEnabled", out _));
        var settings = Settings.Deserialize(saved)!;
        Assert.Throws<FormatException>(() => settings.ValidateServeSettings(broken, choice));
        Assert.Throws<FormatException>(() => settings.ValidateServeSettings(broken + "' --port 9999", choice));

        var result = settings.ValidateServeSettings(broken + "'", choice);
        Assert.Equal("--alias 'broken'", result.Arguments);
        Assert.Equal(expected, result.Enabled);
        Assert.Equal(broken, settings.CustomServeArguments);

        (settings.CustomServeArguments, settings.AgentModeEnabled) = result;
        var reloaded = Settings.Deserialize(JsonSerializer.SerializeToElement(settings, SettingsJsonContext.Default.Settings))!;
        Assert.Equal(expected, reloaded.AgentModeEnabled);
        Assert.Throws<FormatException>(() => reloaded.ValidateServeSettings("--agent", expected));
    }

    [Theory]
    [InlineData(false, "--agent")]
    [InlineData(true, "--agent")]
    [InlineData(true, "--no-agent")]
    public void ExplicitMode_CannotBeOverriddenByCustomArguments(bool enabled, string arguments)
    {
        var json = JsonSerializer.SerializeToElement(new { AgentModeEnabled = enabled, CustomServeArguments = arguments });
        var settings = Settings.Deserialize(json)!;

        Assert.Equal(enabled, settings.AgentModeEnabled);
        Assert.Equal(arguments, settings.CustomServeArguments);
        Assert.Throws<FormatException>(() => settings.ValidateServeSettings(arguments, enabled));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AgentMode_RoundTripsThroughJson(bool value)
    {
        var settings = new Settings { AgentModeEnabled = value };

        var json = JsonSerializer.SerializeToElement(settings, SettingsJsonContext.Default.Settings);
        var loaded = Settings.Deserialize(json);

        Assert.NotNull(loaded);
        Assert.Equal(value, loaded.AgentModeEnabled);
        Assert.Equal(value, json.GetProperty("AgentModeEnabled").GetBoolean());
    }
}
