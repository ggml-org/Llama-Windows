using System.Text;

namespace LlamaApp.Llama;

/// <summary>
/// How one <c>install.ps1</c> attempt is configured. The onboarding flow's
/// first attempt passes <see cref="RequireRuntime"/> — the install script's
/// child environment then carries <c>REQUIRE_RUNTIME=1</c> and the script
/// requires the GPU runtime (no fallback). The retry (and every non-onboarding
/// install, via <see cref="LlamaManager.InstallAsync"/>) leaves it at its
/// default and the variable is removed from the child environment entirely.
/// </summary>
public sealed record InstallAttemptOptions(bool RequireRuntime = false);

/// <summary>
/// One live line of installer output — a completed stdout line
/// (<see cref="IsError"/> false) or stderr line (<see cref="IsError"/> true)
/// as it arrives, for the progress UI. <see cref="Text"/> excludes the line
/// terminator.
/// </summary>
public sealed record InstallOutput(string Text, bool IsError);

/// <summary>
/// The complete outcome of one install attempt.
/// <list type="bullet">
/// <item><see cref="Success"/> additionally requires the post-install
/// binary/version proof — exit code 0 alone is not an installation.</item>
/// <item><see cref="ExitCode"/> is the real PowerShell exit code whenever the
/// script ran; <c>-1</c> marks the pre-process failures (download, integrity,
/// start) where no exit code exists. A nonzero code is never discarded.</item>
/// <item><see cref="Stdout"/>/<see cref="Stderr"/> retain the streams in full
/// (the same content <see cref="InstallOutput"/> reported line by line).</item>
/// <item><see cref="RequireRuntime"/> echoes the environment the attempt ran
/// with, so the strict first run and the fallback retry stay distinguishable
/// in logs and UI.</item>
/// </list>
/// Cancellation is not a result: the caller's own cancellation throws
/// <see cref="OperationCanceledException"/> after restoring the pre-install
/// <see cref="LlamaManager.State"/>, exactly like
/// <see cref="LlamaManager.InstallAsync"/>. A budget expiring on its own (the
/// script download's timeout) is NOT cancellation: it produces a failure
/// result here (<see cref="ExitCode"/> <c>-1</c> with a
/// <see cref="FailureMessage"/>), never a throw.
/// </summary>
public sealed record InstallRunResult(
    bool Success,
    int ExitCode,
    string Stdout,
    string Stderr,
    bool RequireRuntime,
    string? FailureMessage);

/// <summary>
/// Accumulates one redirected installer pipe: retains the complete text
/// unchanged and cuts it into <see cref="InstallOutput"/> lines as they
/// complete — that line stream is the UI's live view, the raw text is what
/// <see cref="InstallRunResult"/> keeps. Pure (no I/O), so the line semantics
/// are unit-testable without spawning a process.
/// </summary>
internal sealed class InstallOutputCapture
{
    private readonly bool _isError;
    private readonly StringBuilder _full = new();
    private readonly StringBuilder _line = new();

    public InstallOutputCapture(bool isError) => _isError = isError;

    /// <summary>The complete captured text so far, original line endings included.</summary>
    public string Text => _full.ToString();

    /// <summary>
    /// Consumes the next chunk of pipe characters and returns the lines it
    /// completed. A <c>\r\n</c> or <c>\n</c> terminator is stripped from the
    /// reported <see cref="InstallOutput.Text"/>; every other character is
    /// retained verbatim in <see cref="Text"/>. Empty lines are reported like
    /// any other.
    /// </summary>
    public List<InstallOutput> Append(ReadOnlySpan<char> chunk)
    {
        var lines = new List<InstallOutput>();
        _full.Append(chunk);
        for (var i = 0; i < chunk.Length; i++)
        {
            var c = chunk[i];
            if (c != '\n')
            {
                _line.Append(c);
                continue;
            }
            var text = _line.ToString();
            if (text.EndsWith('\r')) text = text[..^1];
            lines.Add(new InstallOutput(text, _isError));
            _line.Clear();
        }
        return lines;
    }

    /// <summary>
    /// The trailing partial line when the stream ended without a terminator —
    /// <see cref="Text"/> already retains it either way. Null when the stream
    /// ended on a line boundary (or was empty); a second call is also null.
    /// A terminal <c>\r</c> is trimmed exactly as <see cref="Append"/> trims it
    /// before a <c>\n</c>: a stream cut inside its final CRLF is reported like
    /// any other complete line.
    /// </summary>
    public InstallOutput? Flush()
    {
        if (_line.Length == 0) return null;
        var text = _line.ToString();
        _line.Clear();
        if (text.EndsWith('\r')) text = text[..^1];
        return new InstallOutput(text, _isError);
    }
}
