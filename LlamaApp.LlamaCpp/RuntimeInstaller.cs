using System.Diagnostics;
using System.Net;
using System.Text;
using LlamaApp.Common;

namespace LlamaApp.Llama;

/// <summary>What <see cref="RuntimeInstaller"/> actually did.</summary>
public enum RuntimeInstallOutcome
{
    /// <summary>A verified installer was saved under <see cref="RuntimeInstaller.DownloadDirectory"/>.</summary>
    Downloaded,
    /// <summary>A verified installer was saved and handed to the shell to run.</summary>
    Launched,
    /// <summary>
    /// The download was a license (EULA) page, not an executable: nothing was
    /// saved and nothing was run — the page was opened in the default browser
    /// so the user can accept the license and download the installer there.
    /// </summary>
    OpenedEulaInBrowser,
    /// <summary>Nothing was saved and nothing was run; see the failure message.</summary>
    Failed,
}

/// <summary>Live download progress for a runtime installer fetch.</summary>
public sealed record RuntimeDownloadProgress(long BytesReceived, long? TotalBytes);

/// <summary>
/// The outcome of a runtime installer download/launch.
/// <see cref="Success"/> is true only when a verified installer was saved
/// (<see cref="RuntimeInstallOutcome.Downloaded"/>) or launched
/// (<see cref="RuntimeInstallOutcome.Launched"/>); opening the EULA page
/// leaves the rest to the user and reports false with its own outcome.
/// <see cref="InstallerPath"/> names the saved installer, <see cref="OpenedPage"/>
/// the page that was opened, <see cref="FailureMessage"/> what went wrong (or,
/// for <see cref="RuntimeInstallOutcome.OpenedEulaInBrowser"/>-style fallbacks,
/// what the user must do next).
/// </summary>
public sealed record RuntimeInstallResult(
    bool Success,
    RuntimeInstallOutcome Outcome,
    string? InstallerPath,
    Uri? OpenedPage,
    string? FailureMessage);

/// <summary>
/// Downloads and launches a runtime installer selected from
/// <see cref="InstallRuntimeGuidance"/> (the CUDA/HIP recovery of the
/// onboarding flow). Small on purpose — no GPU detection, no install
/// automation: the vendor's own installer is fetched into a bounded directory
/// and handed to the shell.
///
/// <para>Honest about what a response actually is: the payload is sniffed
/// before anything becomes an <c>.exe</c>. A Windows executable image is
/// saved (and re-checked before it is ever launched); an HTML/EULA page —
/// AMD serves its HIP installer through one — is never saved or run as an
/// executable and is opened in the browser instead; anything else fails with
/// nothing kept.</para>
/// </summary>
public static class RuntimeInstaller
{
    /// <summary>
    /// Hard cap on one runtime installer download — the CUDA network
    /// installer is tens of MB and the AMD HIP installer well under this; a
    /// trickling/hostile endpoint is aborted instead of filling the disk.
    /// </summary>
    public const long MaxDownloadBytes = 4L * 1024 * 1024 * 1024;

    /// <summary>
    /// Where installers are downloaded — one bounded app-owned directory
    /// under the user's temp, never the current directory or an arbitrary
    /// path from the URL.
    /// </summary>
    public static string DownloadDirectory =>
        Path.Combine(Path.GetTempPath(), "llama-app", "runtime-installers");

    /// <summary>
    /// Downloads <paramref name="option"/>'s installer. Cancellation removes
    /// the partial file and throws
    /// <see cref="OperationCanceledException"/> (as the install API does);
    /// every other failure is a result with a useful message.
    /// </summary>
    public static Task<RuntimeInstallResult> DownloadAsync(
        RuntimeInstallerOption option,
        IProgress<RuntimeDownloadProgress>? progress = null,
        CancellationToken cancel = default)
        => DownloadCoreAsync(option, progress, cancel, TimeSpan.FromMinutes(1));

    internal static async Task<RuntimeInstallResult> DownloadCoreAsync(
        RuntimeInstallerOption option,
        IProgress<RuntimeDownloadProgress>? progress,
        CancellationToken cancel,
        TimeSpan idleTimeout,
        HttpMessageHandler? handler = null,
        string? directory = null)
    {
        ArgumentNullException.ThrowIfNull(option);
        cancel.ThrowIfCancellationRequested();
        if (option.Source == RuntimeInstallerSource.Unsupported || option.DownloadUrl is not { } url)
            return Failed(option.Message);

        string? partialPath = null;
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        var token = idle.Token;
        try
        {
            // Keep the system proxy and CDN redirects. Request identity but
            // still decompress if needed so the probe sees the actual payload.
            using var client = new HttpClient(handler ?? new SocketsHttpHandler
            {
                AutomaticDecompression = DecompressionMethods.All,
            });
            client.Timeout = Timeout.InfiniteTimeSpan;
            client.DefaultRequestHeaders.AcceptEncoding.ParseAdd("identity");
            client.DefaultRequestHeaders.UserAgent.ParseAdd(HttpUserAgent.Value);

            // Bound the wait for headers, then renew the same timer per read.
            // A large installer can take much longer than one idle interval.
            idle.CancelAfter(idleTimeout);
            using var resp = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token)
                .ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            // A partial response may start with a valid header but cannot
            // replace a complete installer or be handed to the shell.
            if (resp.StatusCode != HttpStatusCode.OK)
            {
                // For an EULA page a failed direct fetch just means the
                // executable is not served directly — the page is the way.
                return option.Source == RuntimeInstallerSource.EulaPage
                    ? OpenEulaPage(url, token)
                    : Failed($"The runtime installer download failed (HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}).");
            }

            var totalBytes = resp.Content.Headers.ContentLength;
            if (totalBytes > MaxDownloadBytes) return TooLarge();
            idle.CancelAfter(idleTimeout);
            await using var body = await resp.Content.ReadAsStreamAsync(token).ConfigureAwait(false);

            // Never create a partial for a license page or invalid content.
            const int probeSize = 512;
            var buffer = new byte[81920];
            var chunk = 0;
            while (chunk < probeSize)
            {
                idle.CancelAfter(idleTimeout);
                var read = await body.ReadAsync(buffer.AsMemory(chunk, probeSize - chunk), token).ConfigureAwait(false);
                if (read == 0) break;
                chunk += read;
            }
            // Don't charge local file I/O or shell interaction to the CDN.
            idle.CancelAfter(Timeout.InfiniteTimeSpan);
            token.ThrowIfCancellationRequested();
            var disposition = DispositionFor(option.Source, buffer.AsSpan(0, chunk));
            if (disposition != PayloadDisposition.SaveInstaller)
            {
                return disposition switch
                {
                    PayloadDisposition.OpenEulaPage => OpenEulaPage(url, token),
                    PayloadDisposition.RejectMarkup => Failed(
                        $"The download from {url.Host} is a web page, not a Windows installer; nothing was saved or run."),
                    PayloadDisposition.RejectEmpty => Failed(
                        "The runtime installer download returned an empty response; nothing was saved or run."),
                    _ => Failed(
                        $"The download from {url.Host} is not a Windows installer (unexpected content); nothing was saved or run."),
                };
            }

            directory ??= DownloadDirectory;
            Directory.CreateDirectory(directory);
            var finalPath = Path.Combine(directory, InstallerFileName(url));
            long received = 0, lastReported = 0, lastReportTime = 0;
            // Each attempt owns its partial, never a previous download or a retry's file.
            await using (var file = new FileStream(
                Path.Combine(directory, Path.GetRandomFileName() + ".partial"), FileMode.CreateNew,
                FileAccess.Write, FileShare.None, bufferSize: buffer.Length, useAsync: true))
            {
                partialPath = file.Name;
                do
                {
                    received += chunk;
                    if (received > MaxDownloadBytes) return TooLarge();
                    await file.WriteAsync(buffer.AsMemory(0, chunk), token).ConfigureAwait(false);
                    if (progress is not null &&
                        (lastReported == 0 || Stopwatch.GetElapsedTime(lastReportTime) >= TimeSpan.FromMilliseconds(200)))
                    {
                        progress.Report(new RuntimeDownloadProgress(received, totalBytes));
                        lastReported = received;
                        lastReportTime = Stopwatch.GetTimestamp();
                    }

                    idle.CancelAfter(idleTimeout);
                    chunk = await body.ReadAsync(buffer, token).ConfigureAwait(false);
                    idle.CancelAfter(Timeout.InfiniteTimeSpan);
                } while (chunk > 0);

                await file.FlushAsync(token).ConfigureAwait(false);
            }

            if (totalBytes is { } expected && received != expected)
                return Failed("The runtime installer download was incomplete. Try again.");
            if (received != lastReported)
                progress?.Report(new RuntimeDownloadProgress(received, totalBytes));
            token.ThrowIfCancellationRequested();
            File.Move(partialPath, finalPath, overwrite: true);
            partialPath = null;
            return new RuntimeInstallResult(true, RuntimeInstallOutcome.Downloaded, finalPath, null, null);
        }
        catch (Exception ex)
        {
            cancel.ThrowIfCancellationRequested();
            if (idle.IsCancellationRequested || ex is OperationCanceledException)
                return Failed("The runtime installer download timed out. Check your connection and try again, or use the vendor's download page.");
            return Failed($"The runtime installer download failed: {ex.Message}");
        }
        finally
        {
            TryDelete(partialPath);
        }
    }

    private static RuntimeInstallResult TooLarge() =>
        Failed($"The runtime installer exceeds the {MemoryFit.FormatBytes((ulong)MaxDownloadBytes)} download limit. Use the vendor's download page instead.");

    /// <summary>
    /// Hands a previously downloaded installer to the shell (the vendor's own
    /// installer runs interactively, elevating if it needs to). The file's
    /// header is re-checked first: a response that is not an actual Windows
    /// executable is never executed. A failure keeps
    /// <see cref="RuntimeInstallResult.InstallerPath"/> — the file is on disk
    /// and the user must be able to find (or delete) it when the shell launch
    /// is what failed.
    /// </summary>
    public static RuntimeInstallResult Launch(string installerPath) => LaunchCore(installerPath, CancellationToken.None);

    private static RuntimeInstallResult LaunchCore(string installerPath, CancellationToken cancel)
    {
        if (string.IsNullOrWhiteSpace(installerPath) || !File.Exists(installerPath))
            return Failed($"The runtime installer '{installerPath}' was not found.", installerPath);

        try
        {
            using var file = new FileStream(installerPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            Span<byte> header = stackalloc byte[2];
            if (!IsExecutablePayload(header[..file.Read(header)]))
                return Failed($"Refusing to run '{Path.GetFileName(installerPath)}': the downloaded file is not a Windows executable.", installerPath);

            cancel.ThrowIfCancellationRequested();
            using var installer = Process.Start(new ProcessStartInfo { FileName = installerPath, UseShellExecute = true });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Failed($"The runtime installer could not be started: {ex.Message}", installerPath);
        }
        return new RuntimeInstallResult(true, RuntimeInstallOutcome.Launched, installerPath, null, null);
    }

    /// <summary>
    /// Downloads and launches the selected runtime installer in one call —
    /// what the onboarding UI runs for a recovery choice. See
    /// <see cref="DownloadAsync"/> for the outcome semantics.
    /// </summary>
    public static async Task<RuntimeInstallResult> DownloadAndLaunchAsync(
        RuntimeInstallerOption option,
        IProgress<RuntimeDownloadProgress>? progress = null,
        CancellationToken cancel = default)
    {
        var download = await DownloadAsync(option, progress, cancel);
        if (download.Outcome != RuntimeInstallOutcome.Downloaded) return download;
        cancel.ThrowIfCancellationRequested();
        return LaunchCore(download.InstallerPath!, cancel);
    }

    /// <summary>
    /// File name a download URL maps to: AMD's EULA URL carries its installer
    /// name in a <c>filename=</c> query hint, plain CDN URLs end in the file
    /// name. Sanitized to a bare file name so a hostile URL can never steer
    /// the save outside <see cref="DownloadDirectory"/>. Internal for tests.
    /// </summary>
    internal static string InstallerFileName(Uri downloadUrl)
    {
        foreach (var pair in downloadUrl.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var kv = pair.Split('=', 2);
            if (kv.Length == 2 &&
                string.Equals(Uri.UnescapeDataString(kv[0]), "filename", StringComparison.OrdinalIgnoreCase) &&
                SanitizeFileName(Uri.UnescapeDataString(kv[1])) is { Length: > 0 } hinted)
            {
                return hinted;
            }
        }
        return SanitizeFileName(Path.GetFileName(downloadUrl.AbsolutePath)) is { Length: > 0 } file
            ? file
            : "runtime-installer.exe";
    }

    /// <summary>What a fetched runtime payload deserves (see
    /// <see cref="DispositionFor"/>).</summary>
    internal enum PayloadDisposition
    {
        /// <summary>A Windows executable image: save it (re-checked before launch).</summary>
        SaveInstaller,
        /// <summary>The license page an <see cref="RuntimeInstallerSource.EulaPage"/>
        /// download is served through: open it in the browser.</summary>
        OpenEulaPage,
        /// <summary>Markup from a direct installer URL: an error page, never a license.</summary>
        RejectMarkup,
        /// <summary>An empty body.</summary>
        RejectEmpty,
        /// <summary>Anything else: not a Windows installer.</summary>
        RejectOther,
    }

    /// <summary>
    /// What the fetched payload deserves, purely from the option's source and
    /// the response's first bytes: an executable is saved; markup opens as the
    /// license page ONLY for <see cref="RuntimeInstallerSource.EulaPage"/> (AMD
    /// serves its installer through one) — a web page served where a direct
    /// installer URL promised an executable is an error page and must never be
    /// presented as a license — and everything else is rejected with nothing
    /// saved or run. Internal for tests.
    /// </summary>
    internal static PayloadDisposition DispositionFor(RuntimeInstallerSource source, ReadOnlySpan<byte> header)
    {
        if (header.IsEmpty) return PayloadDisposition.RejectEmpty;
        if (IsExecutablePayload(header)) return PayloadDisposition.SaveInstaller;
        if (!IsMarkupPayload(header)) return PayloadDisposition.RejectOther;
        return source == RuntimeInstallerSource.EulaPage
            ? PayloadDisposition.OpenEulaPage
            : PayloadDisposition.RejectMarkup;
    }

    /// <summary>True when the payload begins with the DOS/PE "MZ" magic — a Windows
    /// executable image. Internal for tests.
    /// </summary>
    internal static bool IsExecutablePayload(ReadOnlySpan<byte> header)
        => header.Length >= 2 && header[0] == (byte)'M' && header[1] == (byte)'Z';

    /// <summary>
    /// True when the payload begins with markup — after an optional UTF-8 BOM
    /// and leading whitespace — i.e. an HTML/XML page such as AMD's EULA,
    /// never an executable. Internal for tests.
    /// </summary>
    internal static bool IsMarkupPayload(ReadOnlySpan<byte> header)
    {
        var start = 0;
        if (header.Length >= 3 && header[0] == 0xEF && header[1] == 0xBB && header[2] == 0xBF) start = 3;
        while (start < header.Length && header[start] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n') start++;
        return start < header.Length && header[start] == (byte)'<';
    }

    /// <summary>The EULA/download page fallback: no executable was served, so
    /// the page is opened in the default browser instead of being saved as an
    /// .exe. Internal seam kept private — the outcome text is the UI contract.</summary>
    private static RuntimeInstallResult OpenEulaPage(Uri page, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        try
        {
            Process.Start(new ProcessStartInfo { FileName = page.AbsoluteUri, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            return Failed(
                $"The download is a license (EULA) page, not an installer, and it could not be opened " +
                $"automatically ({ex.Message}). Open it manually: {page.AbsoluteUri}");
        }
        return new RuntimeInstallResult(
            false, RuntimeInstallOutcome.OpenedEulaInBrowser, null, page,
            "The download is a license (EULA) page, not an installer: it has been opened in your browser — " +
            "the runtime installer downloads from there after you accept the license.");
    }

    private static RuntimeInstallResult Failed(string message, string? installerPath = null)
        => new(false, RuntimeInstallOutcome.Failed, installerPath, null, message);

    /// <summary>Best-effort removal of a partial download.</summary>
    private static void TryDelete(string? path)
    {
        if (path is null) return;
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static string SanitizeFileName(string name)
    {
        var bare = Path.GetFileName(name.Trim());
        if (bare.Length == 0 || bare is "." or "..") return string.Empty;
        var invalid = Path.GetInvalidFileNameChars();
        var builder = new StringBuilder(bare.Length);
        foreach (var c in bare)
            builder.Append(Array.IndexOf(invalid, c) >= 0 ? '_' : c);
        return builder.ToString();
    }
}
