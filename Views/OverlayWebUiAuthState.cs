namespace LlamaApp.Views;

/// <summary>
/// The overlay WebView2's authorization filter for an authenticated
/// (non-loopback) server: which resource-filter URI is installed, and the API
/// key it authenticates with. Owns the filter-replacement choreography and the
/// per-request credential decision as pure state plus injected filter
/// operations, so the security-relevant rules are unit-testable without a
/// WebView2:
///
/// <list type="bullet">
/// <item>the filter URI is built from the canonical URI authority (the default
/// HTTP port is omitted), so it matches the normalized URLs WebView2 compares
/// requests against;</item>
/// <item>the stale credential is dropped BEFORE the old filter is removed — a
/// removal failure can never retain stale authorization;</item>
/// <item>every delivered request is re-validated against the armed endpoint —
/// a request queued against a superseded origin never receives the current
/// key;</item>
/// <item>at injection time the armed credential is checked against the LIVE
/// settings — a request delivered while a settings change is still in flight
/// gets no header at all rather than the superseded key;</item>
/// <item>a settings change applied on the UI thread re-arms before it returns
/// (see <see cref="RefreshOnUiThread"/>), so that window is only ever entered
/// by a change raised off the UI thread.</item>
/// </list>
/// </summary>
public sealed class OverlayWebUiAuthState
{
    // The filter currently installed and the endpoint+key it authenticates
    // (all null when none is installed — the default loopback bind needs no
    // auth). The endpoint is captured with the key: the credential is only
    // ever applied to requests of the endpoint it was minted for.
    private string? _filterUri;
    private string? _key;
    private string? _host;
    private int _port;

    /// <summary>True when a credential is armed (the WebUI needs the key dialog otherwise).</summary>
    public bool IsArmed => _key is not null;

    /// <summary>
    /// The WebView2 resource-filter URI for the server endpoint: the canonical
    /// URI authority followed by <c>/*</c>. Uri drops the scheme's default
    /// port — for http, <c>:80</c> — so the pattern matches exactly the
    /// normalized request URLs (a literal <c>:80</c> pattern never does).
    /// </summary>
    public static string BuildFilterUri(string host, int port)
    {
        var authority = new UriBuilder("http", host, port).Uri.GetLeftPart(UriPartial.Authority);
        return authority + "/*";
    }

    /// <summary>
    /// The <c>Authorization</c> header value for a delivered request against
    /// the armed state alone, or null when the request must NOT be
    /// authenticated: no credential armed, or the request is not on the armed
    /// endpoint (see <see cref="Common.WebOriginPolicy.IsServerOrigin"/>). A
    /// request queued against a previous origin — the settings moved the
    /// endpoint while it was in flight — therefore never receives the current
    /// key. The injection path uses the live-settings overload below, which
    /// additionally rejects an armed credential the settings have superseded.
    /// </summary>
    public string? AuthorizationFor(string? requestUri)
    {
        if (_key is not { } key || _host is not { } host) return null;
        if (!Uri.TryCreate(requestUri, UriKind.Absolute, out var target)) return null;
        return Common.WebOriginPolicy.IsServerOrigin(target, host, _port)
            ? $"Bearer {key}"
            : null;
    }

    /// <summary>
    /// The <c>Authorization</c> header value for a delivered request when the
    /// armed credential is still the CURRENT live one —
    /// <paramref name="host"/>/<paramref name="port"/>/<paramref name="key"/>
    /// read at injection time — or null when it must NOT be authenticated. An
    /// armed credential that no longer matches the live settings (the change
    /// landed while its refresh was still queued on another thread's schedule)
    /// is rejected outright: the request goes out unauthenticated rather than
    /// carrying a superseded key, and matches otherwise delegate to
    /// <see cref="AuthorizationFor(string?)"/>.
    /// </summary>
    public string? AuthorizationFor(string? requestUri, string host, int port, string? key)
    {
        if (_key is not { } armed
            || armed != key
            || _host is not { } armedHost || armedHost != host
            || _port != port)
        {
            return null;
        }

        return AuthorizationFor(requestUri);
    }

    /// <summary>
    /// Runs a settings-change refresh on the UI thread: synchronously when the
    /// change is already being applied there — so the filter and its
    /// credential are replaced BEFORE the settings change returns, and no
    /// request delivered afterwards can observe the superseded key — and
    /// queued to it otherwise (WebView2 filter calls must run on the UI
    /// thread). Until a queued refresh runs, the live-settings check of
    /// <see cref="AuthorizationFor(string?, string, int, string?)"/> keeps
    /// stale credentials out of delivered requests.
    /// </summary>
    public static void RefreshOnUiThread(bool hasThreadAccess, Action refresh, Action<Action> enqueue)
    {
        if (hasThreadAccess) refresh();
        else enqueue(refresh);
    }

    /// <summary>
    /// Replaces the armed filter with one for
    /// <paramref name="host"/>:<paramref name="port"/> and
    /// <paramref name="key"/> (a null key = loopback bind: filter removed,
    /// nothing re-armed), invoking <paramref name="removeFilter"/> /
    /// <paramref name="addFilter"/> for the WebView2 filter operations. The
    /// stale credential is dropped before the old filter is removed, so a
    /// removal failure cannot retain stale authorization; the replacement is
    /// armed regardless (delivered requests are validated against the armed
    /// endpoint either way). Returns false when removing the previous filter
    /// threw — for the caller to log.
    /// </summary>
    public bool Refresh(
        string host,
        int port,
        string? key,
        Action<string> addFilter,
        Action<string> removeFilter)
    {
        // Disarm FIRST: everything below may throw, and at no point may a
        // stale key survive the failure.
        var staleFilterUri = _filterUri;
        _filterUri = null;
        _key = null;
        _host = null;
        _port = 0;

        var staleRemoved = true;
        if (staleFilterUri is not null)
        {
            try { removeFilter(staleFilterUri); }
            catch { staleRemoved = false; }
        }

        if (key is not null)
        {
            var filterUri = BuildFilterUri(host, port);
            addFilter(filterUri);
            _filterUri = filterUri;
            _key = key;
            _host = host;
            _port = port;
        }

        return staleRemoved;
    }
}
