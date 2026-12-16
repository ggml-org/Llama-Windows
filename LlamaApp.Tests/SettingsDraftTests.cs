using Xunit;

namespace LlamaApp.Tests;

/// <summary>
/// Tests for the settings window's Save draft: the draft-validation helper
/// (the gate a save must pass before anything is committed) and the commit
/// itself, <see cref="Settings.ApplyEditableFrom"/> — which must copy exactly
/// the fields the settings window edits and nothing else, so a rejected or
/// cancelled save can never leave half-applied values behind for an unrelated
/// later save (e.g. a per-model context-length change) to persist.
/// </summary>
public sealed class SettingsDraftTests
{
    // ---- draft validation ----

    [Theory]
    [InlineData("")]
    [InlineData("--threads 4 --flash-attn")]
    [InlineData("--alias \"My Fine Model\"\r\n--verbose")]
    public void Validate_AcceptsUsableServeArguments(string customServeArguments)
    {
        var draft = new Settings { CustomServeArguments = customServeArguments };

        Assert.Null(SettingsDraftValidation.Validate(draft));
    }

    [Theory]
    [InlineData("--host 0.0.0.0")]          // reserved: the app owns the bind address
    [InlineData("--threads 4 --port 1234")] // reserved: the app owns the endpoint
    [InlineData("--api-key secret")]        // reserved: the app owns the key
    public void Validate_RejectsReservedServeFlags(string customServeArguments)
    {
        var draft = new Settings { CustomServeArguments = customServeArguments };

        Assert.NotNull(SettingsDraftValidation.Validate(draft));
    }

    [Fact]
    public void Validate_RejectsUnterminatedQuote()
    {
        var draft = new Settings { CustomServeArguments = "--alias \"oops" };

        Assert.NotNull(SettingsDraftValidation.Validate(draft));
    }

    // ---- draft commit ----

    [Fact]
    public void ApplyEditableFrom_CopiesTheEditedFieldsAndNothingElse()
    {
        var current = new Settings
        {
            OnboardingCompleted = true,
            TrayHintShown = true,
        };
        current.ModelContextLengths["repo:q4"] = 4096;

        var draft = new Settings
        {
            HuggingFaceToken = "hf_draft",
            CacheDirectory = @"D:\models",
            ServerPort = 1234,
            ListenAddress = "0.0.0.0",
            RequireServerApiKey = true,
            ServerApiKey = "draft-key",
            IdleUnloadSeconds = -1,
            MaxLoadedModels = 2,
            CacheTypeK = "q8_0",
            CacheTypeV = "q4_0",
            CustomServeArguments = "--threads 4",
            AgentModeEnabled = false,
            LaunchAtStartup = true,
        };

        current.ApplyEditableFrom(draft);

        Assert.Equal("hf_draft", current.HuggingFaceToken);
        Assert.Equal(@"D:\models", current.CacheDirectory);
        Assert.Equal(1234, current.ServerPort);
        Assert.Equal("0.0.0.0", current.ListenAddress);
        Assert.True(current.RequireServerApiKey);
        Assert.Equal("draft-key", current.ServerApiKey);
        Assert.Equal(-1, current.IdleUnloadSeconds);
        Assert.Equal(2, current.MaxLoadedModels);
        Assert.Equal("q8_0", current.CacheTypeK);
        Assert.Equal("q4_0", current.CacheTypeV);
        Assert.Equal("--threads 4", current.CustomServeArguments);
        Assert.False(current.AgentModeEnabled);
        Assert.True(current.LaunchAtStartup);

        // The window never edits these — a commit must leave them alone.
        Assert.True(current.OnboardingCompleted);
        Assert.True(current.TrayHintShown);
        Assert.Equal(4096, current.ModelContextLengths["repo:q4"]);
    }

    [Fact]
    public void ApplyEditableFrom_ReplacesModelFoldersInPlace()
    {
        // The folder list is handed to LlamaManager BY REFERENCE — a commit
        // must swap its contents, never the list itself.
        var current = new Settings();
        var shared = current.ModelFolders;
        current.ModelFolders.Add(@"C:\old");

        var draft = new Settings();
        draft.ModelFolders.Add(@"E:\new");
        draft.ModelFolders.Add(@"F:\stash");

        current.ApplyEditableFrom(draft);

        Assert.Same(shared, current.ModelFolders);
        Assert.Equal(new[] { @"E:\new", @"F:\stash" }, current.ModelFolders);
    }
}
