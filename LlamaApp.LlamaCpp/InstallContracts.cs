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
/// terminator. PowerShell's CLIXML blocks (see
/// <see cref="InstallOutputCapture"/>) are never reported.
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
/// <item><see cref="Stdout"/>/<see cref="Stderr"/> retain the streams as the
/// user sees them (the same content <see cref="InstallOutput"/> reported line
/// by line) — PowerShell's CLIXML blocks are filtered out of both, while the
/// unfiltered streams stay in the debug log for diagnostics.</item>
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

/// <summary>The immutable text of one installer pipe at the moment its capture
/// was frozen (see <see cref="InstallOutputCapture.Freeze"/>).</summary>
internal sealed record InstallOutputSnapshot(string Text, string RawText);

/// <summary>
/// Accumulates one redirected installer pipe: retains the complete raw text
/// unchanged (<see cref="RawText"/>) and cuts the CLIXML-free stream
/// (<see cref="Text"/>) into <see cref="InstallOutput"/> lines as they
/// complete — that line stream is the UI's live view and what
/// <see cref="InstallRunResult"/> keeps, the raw text is what diagnostics
/// keep. Pure (no I/O), so the filtering and line semantics are unit-testable
/// without spawning a process.
///
/// <para>PowerShell wraps error/progress records in CLIXML even for
/// redirected output: a <c>#&lt; CLIXML</c> marker line and one or more
/// <c>&lt;Objs …&gt;…&lt;/Objs&gt;</c> elements. Those blocks — delimiters
/// included — are skipped in <see cref="Text"/> and the line stream, wherever
/// their boundaries fall relative to the chunks handed to
/// <see cref="Append"/>. Every other character is retained verbatim: line
/// endings, empty lines, trailing partial lines, and text that merely looks
/// similar (<c>&lt;Objects&gt;</c>, <c>&lt;Obj …&gt;</c>, a stray
/// <c>&lt;/Objs&gt;</c>, <c>#&lt; CLIXML-ish</c>) is ordinary output. An
/// <c>&lt;Objs</c> block that never closes is dropped up to the end of the
/// stream (a truncated CLIXML payload is not a message), and so is a complete
/// marker or <c>&lt;Objs</c> delimiter with no terminator/boundary before the
/// stream ends. Only a partial prefix — shorter than the full marker or
/// <c>&lt;Objs</c> delimiter — that never completed is ordinary text. Whatever
/// is dropped from <see cref="Text"/> remains in <see cref="RawText"/>
/// character for character. A block that stood alone on its line takes that
/// line's terminator with it, so no blank line is left where the CLIXML was.</para>
///
/// <para>Instances are safe to snapshot while a pump is still running:
/// <see cref="Freeze"/> atomically stops accepting further writes and returns
/// the text accumulated so far, <see cref="Append"/> and <see cref="Flush"/>
/// become no-ops afterwards, and <see cref="TryReport"/> shares the same gate
/// so a pump cannot report a line after the capture was frozen.</para>
/// </summary>
internal sealed class InstallOutputCapture
{
    private const string ClixmlMarker = "#< CLIXML";
    private const string ObjsStart = "<Objs";
    private const string ObjsClose = "</Objs>";

    private readonly bool _isError;
    private readonly object _gate = new();
    private readonly StringBuilder _raw = new();
    private readonly StringBuilder _text = new();
    private readonly StringBuilder _line = new();
    private bool _frozen;

    // The scanner sees the stream one character at a time (Append feeds each
    // chunk through _hold): the head of _hold is either ordinary text not yet
    // emitted or the start of a CLIXML delimiter still being decided — a
    // delimiter's worth of characters at most, so Process drains everything
    // already decidable after every character.
    private readonly List<char> _hold = new();
    private Scan _scan = Scan.Text;
    private bool _lineStart = true;  // nothing of the current filtered line emitted yet
    private bool _blockLineStart;    // the block being skipped began on a line of its own
    private char _tagPrev;           // previous char of the block's start tag ("&lt;Objs …/&gt;" detection)

    /// <summary>Where the scanner sits: outside any block, at the tail of a
    /// matched delimiter awaiting its deciding character, or inside a block.</summary>
    private enum Scan { Text, MarkerEnd, ObjsBoundary, BlockTag, BlockBody, BlockTerm }

    private enum Match { No, Pending, Full }

    public InstallOutputCapture(bool isError) => _isError = isError;

    /// <summary>The complete raw text so far — every character the pipe
    /// delivered, CLIXML included, original line endings and all.</summary>
    public string RawText
    {
        get { lock (_gate) return _raw.ToString(); }
    }

    /// <summary>The complete filtered text so far, original line endings
    /// included: every character except the CLIXML blocks described on the
    /// class. Only a delimiter still being decided (at most a delimiter's
    /// worth of trailing characters) joins with the next <see cref="Append"/>
    /// or <see cref="Flush"/>.</summary>
    public string Text
    {
        get { lock (_gate) return _text.ToString(); }
    }

    /// <summary>True once <see cref="Freeze"/> has stopped further writes.</summary>
    public bool IsFrozen
    {
        get { lock (_gate) return _frozen; }
    }

    /// <summary>Atomically stops accepting writes and returns the text
    /// accumulated so far. Idempotent; later <see cref="Append"/> calls return
    /// no lines and <see cref="Flush"/> returns null.</summary>
    public InstallOutputSnapshot Freeze()
    {
        lock (_gate)
        {
            _frozen = true;
            return new InstallOutputSnapshot(_text.ToString(), _raw.ToString());
        }
    }

    /// <summary>Reports one line through <paramref name="progress"/> only if
    /// the capture has not been frozen, under the same gate as
    /// <see cref="Freeze"/> — so a pump cannot emit a late report after the
    /// drain deadline froze the capture. Returns false when frozen.</summary>
    public bool TryReport(InstallOutput line, IProgress<InstallOutput>? progress)
    {
        lock (_gate)
        {
            if (_frozen) return false;
            progress?.Report(line);
            return true;
        }
    }

    /// <summary>
    /// Consumes the next chunk of pipe characters and returns the lines it
    /// completed. A <c>\r\n</c> or <c>\n</c> terminator is stripped from the
    /// reported <see cref="InstallOutput.Text"/>; every other character is
    /// retained verbatim in <see cref="Text"/> (CLIXML blocks excepted). Empty
    /// lines are reported like any other. The chunk boundaries carry no
    /// meaning: the same stream split anywhere yields the same lines and the
    /// same <see cref="Text"/>.
    /// </summary>
    public List<InstallOutput> Append(ReadOnlySpan<char> chunk)
    {
        lock (_gate)
        {
            if (_frozen) return new List<InstallOutput>();
            var lines = new List<InstallOutput>();
            _raw.Append(chunk);
            foreach (var c in chunk)
            {
                _hold.Add(c);
                Process(lines);
            }
            return lines;
        }
    }

    /// <summary>
    /// The trailing partial line when the stream ended without a terminator —
    /// <see cref="Text"/> already retains it either way. Null when the stream
    /// ended on a line boundary (or was empty); a second call is also null.
    /// A terminal <c>\r</c> is trimmed exactly as <see cref="Append"/> trims it
    /// before a <c>\n</c>: a stream cut inside its final CRLF is reported like
    /// any other complete line. Also closes the CLIXML scanner: a partial
    /// delimiter prefix still being decided is ordinary text (so it rides the
    /// trailing partial line), while a complete marker or <c>&lt;Objs</c>
    /// delimiter with no terminator/boundary, or a block cut mid-flight, is
    /// dropped — both stay in <see cref="RawText"/>.
    /// </summary>
    public InstallOutput? Flush()
    {
        lock (_gate)
        {
            if (_frozen) return null;
            ResolveEndOfStream();
            // The trailing partial line is consumed below (or was already empty):
            // whatever arrives next starts a fresh line.
            _lineStart = true;
            if (_line.Length == 0) return null;
            var text = _line.ToString();
            _line.Clear();
            if (text.EndsWith('\r')) text = text[..^1];
            return new InstallOutput(text, _isError);
        }
    }

    /// <summary>Advances the scanner over <see cref="_hold"/> as far as the
    /// characters already seen decide, emitting the resolved ones.</summary>
    private void Process(List<InstallOutput>? lines)
    {
        while (true)
        {
            switch (_scan)
            {
                case Scan.Text:
                {
                    if (_hold.Count == 0) return;
                    if (_hold[0] == '<')
                    {
                        var m = MatchPrefix(ObjsStart);
                        if (m == Match.Pending) return;
                        if (m == Match.Full) { _scan = Scan.ObjsBoundary; continue; }
                    }
                    else if (_hold[0] == '#' && _lineStart)
                    {
                        var m = MatchPrefix(ClixmlMarker);
                        if (m == Match.Pending) return;
                        if (m == Match.Full) { _scan = Scan.MarkerEnd; continue; }
                    }
                    Emit(_hold[0], lines);
                    _hold.RemoveAt(0);
                    continue;
                }

                case Scan.MarkerEnd:
                {
                    // "#< CLIXML" is PowerShell's marker only on a line of its
                    // own (its terminator goes with it); anything else after
                    // the marker makes the text ordinary output after all.
                    if (_hold.Count == ClixmlMarker.Length) return;
                    var follower = _hold[ClixmlMarker.Length];
                    if (follower == '\n')
                    {
                        Drop(ClixmlMarker.Length + 1);
                        _scan = Scan.Text;
                        continue;
                    }
                    if (follower == '\r')
                    {
                        if (_hold.Count == ClixmlMarker.Length + 1) return;
                        if (_hold[ClixmlMarker.Length + 1] == '\n')
                        {
                            Drop(ClixmlMarker.Length + 2);
                            _scan = Scan.Text;
                            continue;
                        }
                    }
                    Emit(_hold[0], lines);
                    _hold.RemoveAt(0);
                    _scan = Scan.Text;
                    continue;
                }

                case Scan.ObjsBoundary:
                {
                    // "<Objs" must be the whole element name — "<Objects>"
                    // and "<Obj …>" are ordinary text.
                    if (_hold.Count == ObjsStart.Length) return;
                    if (IsNameChar(_hold[ObjsStart.Length]))
                    {
                        Emit(_hold[0], lines);
                        _hold.RemoveAt(0);
                        _scan = Scan.Text;
                        continue;
                    }
                    _blockLineStart = _lineStart;
                    Drop(ObjsStart.Length);
                    _tagPrev = 's'; // last character of the name just dropped
                    _scan = Scan.BlockTag;
                    continue;
                }

                case Scan.BlockTag:
                {
                    // Inside the block, scanning its start tag: ">" ends the
                    // tag (and the whole block when it closed a self-closing
                    // root, "<Objs …/>", which never gets a "</Objs>").
                    if (_hold.Count == 0) return;
                    var tagChar = _hold[0];
                    _hold.RemoveAt(0);
                    var prev = _tagPrev;
                    _tagPrev = tagChar;
                    if (tagChar != '>') continue;
                    if (prev == '/') CompleteBlock();
                    else _scan = Scan.BlockBody;
                    continue;
                }

                case Scan.BlockBody:
                {
                    var close = IndexOf(ObjsClose);
                    if (close < 0)
                    {
                        // Keep only a tail that could still grow into
                        // "</Objs>"; everything before it is in the block.
                        KeepSuffix(ObjsClose.Length - 1);
                        return;
                    }
                    Drop(close + ObjsClose.Length);
                    CompleteBlock();
                    continue;
                }

                case Scan.BlockTerm:
                {
                    // The block stood alone on its line: the line's terminator
                    // goes with it, so the CLIXML leaves no blank line behind.
                    if (_hold.Count == 0) return;
                    if (_hold[0] == '\n')
                    {
                        Drop(1);
                        _scan = Scan.Text;
                        continue;
                    }
                    if (_hold[0] == '\r')
                    {
                        if (_hold.Count == 1) return;
                        if (_hold[1] == '\n')
                        {
                            Drop(2);
                            _scan = Scan.Text;
                            continue;
                        }
                    }
                    _scan = Scan.Text; // no terminator followed — nothing more to drop
                    continue;
                }

                default:
                    return;
            }
        }
    }

    private void ResolveEndOfStream()
    {
        switch (_scan)
        {
            case Scan.Text:
                // Only a delimiter that never completed can be held here, and
                // a prefix of "#< CLIXML"/"<Objs" contains no line terminator
                // — it is ordinary text after all, riding the trailing line.
                while (_hold.Count > 0)
                {
                    Emit(_hold[0], null);
                    _hold.RemoveAt(0);
                }
                break;
            // A marker with no terminator, an "<Objs" that never got its
            // boundary, and a block cut mid-flight are all CLIXML: dropped
            // here, kept in RawText. A held "\r" is a CRLF cut after its first
            // character — the block's line terminator, going with the line.
            case Scan.MarkerEnd:
            case Scan.ObjsBoundary:
            case Scan.BlockTag:
            case Scan.BlockBody:
            case Scan.BlockTerm:
                _hold.Clear();
                break;
        }
        _scan = Scan.Text;
    }

    /// <summary>Resolves <paramref name="pattern"/> against the head of the
    /// hold: <c>No</c> on the first differing character (emitting one held
    /// character and retrying finds any delimiter starting later),
    /// <c>Pending</c> while the hold is still just a prefix of
    /// <paramref name="pattern"/>, <c>Full</c> on a complete match.</summary>
    private Match MatchPrefix(string pattern)
    {
        var n = Math.Min(_hold.Count, pattern.Length);
        for (var i = 0; i < n; i++)
            if (_hold[i] != pattern[i]) return Match.No;
        return _hold.Count < pattern.Length ? Match.Pending : Match.Full;
    }

    /// <summary>Index of the first occurrence of <paramref name="value"/> in
    /// the hold, or -1.</summary>
    private int IndexOf(string value)
    {
        for (var i = 0; i + value.Length <= _hold.Count; i++)
        {
            var j = 0;
            while (j < value.Length && _hold[i + j] == value[j]) j++;
            if (j == value.Length) return i;
        }
        return -1;
    }

    private void Drop(int count) => _hold.RemoveRange(0, count);

    private void KeepSuffix(int max)
    {
        if (_hold.Count > max) _hold.RemoveRange(0, _hold.Count - max);
    }

    /// <summary>XML name characters — anything else ends the element name of
    /// a candidate "&lt;Objs".</summary>
    private static bool IsNameChar(char c) => char.IsLetterOrDigit(c) || c is '_' or '-' or ':' or '.';

    private void CompleteBlock()
        => _scan = _blockLineStart ? Scan.BlockTerm : Scan.Text;

    private void Emit(char c, List<InstallOutput>? lines)
    {
        _text.Append(c);
        _lineStart = c == '\n';
        if (c != '\n')
        {
            _line.Append(c);
            return;
        }
        var text = _line.ToString();
        _line.Clear();
        if (text.EndsWith('\r')) text = text[..^1];
        lines?.Add(new InstallOutput(text, _isError));
    }
}
