using LlamaApp.Views;
using Xunit;

namespace LlamaApp.Tests;

/// <summary>
/// Tests for the overlay WebView2's authorization filter state: the filter
/// pattern, the per-request credential decision (a request queued against a
/// superseded origin — or delivered while its settings change is still in
/// flight — must never receive a stale key), the filter replacement ordering
/// (a removal failure must not retain stale authorization), and the
/// settings-change refresh dispatch (synchronous on the UI thread, queued off
/// it). The API key is a credential — every rule here is what keeps it inside
/// the current server endpoint.
/// </summary>
public sealed class OverlayWebUiAuthTests
{
    [Fact]
    public void BuildFilterUri_UsesTheCanonicalAuthority()
    {
        // The default HTTP port is omitted: WebView2 normalizes request URLs
        // the same way, so a literal ":80" pattern would match none of them.
        Assert.Equal("http://127.0.0.1/*", OverlayWebUiAuthState.BuildFilterUri("127.0.0.1", 80));
        Assert.Equal("http://127.0.0.1:9931/*", OverlayWebUiAuthState.BuildFilterUri("127.0.0.1", 9931));
    }

    [Fact]
    public void AuthorizationFor_ReturnsTheBearerHeaderForTheArmedEndpoint()
    {
        var state = new OverlayWebUiAuthState();
        state.Refresh("127.0.0.1", 9931, "k1", _ => { }, _ => { });

        Assert.True(state.IsArmed);
        Assert.Equal("Bearer k1", state.AuthorizationFor("http://127.0.0.1:9931/?model=a"));
    }

    [Fact]
    public void AuthorizationFor_RejectsRequestsFromASupersededOrigin()
    {
        // The settings moved the server to another port; a request queued
        // against the old endpoint must never receive the new key.
        var state = new OverlayWebUiAuthState();
        state.Refresh("127.0.0.1", 9931, "k1", _ => { }, _ => { });
        state.Refresh("127.0.0.1", 9932, "k2", _ => { }, _ => { });

        Assert.Null(state.AuthorizationFor("http://127.0.0.1:9931/"));
        Assert.Equal("Bearer k2", state.AuthorizationFor("http://127.0.0.1:9932/"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not a uri")]
    [InlineData("http://evil.example:9932/")]
    [InlineData("http://127.0.0.1.evil.example:9932/")]
    [InlineData("https://127.0.0.1:9932/")]
    [InlineData("file:///C:/Windows/notepad.exe")]
    public void AuthorizationFor_RefusesAnythingButTheArmedOrigin(string? requestUri)
    {
        var state = new OverlayWebUiAuthState();
        state.Refresh("127.0.0.1", 9932, "k2", _ => { }, _ => { });

        Assert.Null(state.AuthorizationFor(requestUri));
    }

    [Fact]
    public void Refresh_ReplacesTheFilter_OldRemovedBeforeNewAdded()
    {
        var ops = new List<string>();
        var state = new OverlayWebUiAuthState();

        Assert.True(state.Refresh("127.0.0.1", 80, "k1", f => ops.Add($"+{f}"), f => ops.Add($"-{f}")));
        Assert.True(state.Refresh("127.0.0.1", 9931, "k2", f => ops.Add($"+{f}"), f => ops.Add($"-{f}")));

        // Exactly one filter is ever armed: the previous one is removed
        // before its replacement is added — never a stack of filters.
        Assert.Equal(
            new[] { "+http://127.0.0.1/*", "-http://127.0.0.1/*", "+http://127.0.0.1:9931/*" },
            ops);
        Assert.Equal("Bearer k2", state.AuthorizationFor("http://127.0.0.1:9931/"));
    }

    [Fact]
    public void RemovalFailure_DoesNotRetainTheStaleAuthorization()
    {
        var state = new OverlayWebUiAuthState();
        state.Refresh("127.0.0.1", 9931, "k1", _ => { }, _ => { });

        // Removing the old filter fails — and yet the stale key must be gone
        // by then: nothing authenticates with it, whatever the WebView2 does
        // with the half-removed filter.
        Assert.False(state.Refresh(
            "127.0.0.1", 9931, null, _ => { },
            _ => throw new InvalidOperationException("removal failed")));

        Assert.False(state.IsArmed);
        Assert.Null(state.AuthorizationFor("http://127.0.0.1:9931/"));
    }

    [Fact]
    public void RemovalFailure_StillArmsTheReplacementKey()
    {
        var state = new OverlayWebUiAuthState();
        state.Refresh("127.0.0.1", 9931, "k1", _ => { }, _ => { });

        Assert.False(state.Refresh(
            "127.0.0.1", 9932, "k2", _ => { },
            _ => throw new InvalidOperationException("removal failed")));

        Assert.Null(state.AuthorizationFor("http://127.0.0.1:9931/"));
        Assert.Equal("Bearer k2", state.AuthorizationFor("http://127.0.0.1:9932/"));
    }

    [Fact]
    public void RefreshWithNoKey_DisarmsForTheLoopbackBind()
    {
        var removed = new List<string>();
        var state = new OverlayWebUiAuthState();
        state.Refresh("127.0.0.1", 9931, "k1", _ => { }, removed.Add);

        Assert.True(state.Refresh(
            "127.0.0.1", 9931, null,
            _ => Assert.Fail("the loopback bind installs no filter"),
            removed.Add));

        Assert.Equal(new[] { "http://127.0.0.1:9931/*" }, removed);
        Assert.False(state.IsArmed);
        Assert.Null(state.AuthorizationFor("http://127.0.0.1:9931/"));
    }

    [Fact]
    public void AuthorizationFor_RejectsAnArmedCredentialTheLiveSettingsSuperseded()
    {
        // The settings changed while the refresh has not landed yet: at
        // injection time the armed key no longer matches the live one, and the
        // request must go out UNAUTHENTICATED (the WebUI's key dialog) rather
        // than carry the superseded credential.
        var state = new OverlayWebUiAuthState();
        state.Refresh("127.0.0.1", 9931, "k1", _ => { }, _ => { });

        Assert.Equal(
            "Bearer k1",
            state.AuthorizationFor("http://127.0.0.1:9931/", "127.0.0.1", 9931, "k1"));
        Assert.Null(state.AuthorizationFor("http://127.0.0.1:9931/", "127.0.0.1", 9931, "k2"));   // key rotated
        Assert.Null(state.AuthorizationFor("http://127.0.0.1:9931/", "127.0.0.1", 9932, "k1"));   // port moved
        Assert.Null(state.AuthorizationFor("http://127.0.0.1:9931/", "127.0.0.2", 9931, "k1"));   // bind moved
        Assert.Null(state.AuthorizationFor("http://127.0.0.1:9931/", "127.0.0.1", 9931, null));   // loopback now
    }

    [Fact]
    public void AuthorizationFor_LiveSettingsMatch_StillRefusesForeignOrigins()
    {
        // Matching the live settings must not bypass the origin rule: the key
        // only ever rides along to the armed endpoint.
        var state = new OverlayWebUiAuthState();
        state.Refresh("127.0.0.1", 9931, "k1", _ => { }, _ => { });

        Assert.Null(state.AuthorizationFor("http://127.0.0.1:9932/", "127.0.0.1", 9931, "k1"));
    }

    [Fact]
    public void RefreshOnUiThread_RunsSynchronouslyWhenTheChangeIsAppliedOnTheUiThread()
    {
        // A settings save is applied on the UI thread: the refresh must land
        // BEFORE the settings change returns — queueing it would keep serving
        // requests with the old filter and key until the queue drains.
        var order = new List<string>();
        OverlayWebUiAuthState.RefreshOnUiThread(
            hasThreadAccess: true,
            refresh: () => order.Add("refreshed"),
            enqueue: _ => order.Add("queued"));

        Assert.Equal(new[] { "refreshed" }, order);
    }

    [Fact]
    public void RefreshOnUiThread_QueuesTheRefreshWhenTheChangeArrivesOffTheUiThread()
    {
        // WebView2 filter calls must run on the UI thread: off-thread the
        // refresh is handed to it — never run where it was raised — and the
        // live-settings check covers the requests in between.
        Action? queued = null;
        var refreshed = false;
        OverlayWebUiAuthState.RefreshOnUiThread(
            hasThreadAccess: false,
            refresh: () => refreshed = true,
            enqueue: action => queued = action);

        Assert.False(refreshed);
        Assert.NotNull(queued);
        queued!();
        Assert.True(refreshed);
    }
}
