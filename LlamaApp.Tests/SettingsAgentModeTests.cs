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
    [InlineData(true)]
    [InlineData(false)]
    public void AgentMode_RoundTripsThroughJson(bool value)
    {
        var settings = new Settings { AgentModeEnabled = value };

        var json = JsonSerializer.Serialize(settings);
        var loaded = JsonSerializer.Deserialize<Settings>(json);

        Assert.NotNull(loaded);
        Assert.Equal(value, loaded.AgentModeEnabled);
        Assert.Contains("\"AgentModeEnabled\"", json);
    }
}
