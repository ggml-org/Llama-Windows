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
    public static async Task<RuntimeInstallResult> DownloadAsync(
        RuntimeInstallerOption option,
        IProgress<RuntimeDownloadProgress>? progress = null,
        CancellationToken cancel = default)
    {
        ArgumentNullException.ThrowIfNull(option);
        if (option.Source == RuntimeInstallerSource.Unsupported || option.DownloadUrl is not { } url)
            return Failed(option.Message);

        string? partialPath = null;
        try
        {
            Directory.CreateDirectory(DownloadDirectory);
            var finalPath = Path.Combine(DownloadDirectory, InstallerFileName(url));
            partialPath = finalPath + ".partial";

            // Internet download: system proxy welcome, redirects allowed (the
            // vendors' CDNs answer through them), unbounded client timeout —
            // the caller's cancellation and MaxDownloadBytes are the bounds.
            // The response is requested as identity — the payload is sniffed
            // and saved exactly as received — and decompressed regardless, so a
            // CDN that compresses anyway can never make a compressed stream
            // land on disk as an ".exe" (or hide a page from the probe).
            using var client = new HttpClient(new SocketsHttpHandler
            {
                AutomaticDecompression = DecompressionMethods.All,
            });
            client.Timeout = Timeout.InfiniteTimeSpan;
            client.DefaultRequestHeaders.AcceptEncoding.ParseAdd("identity");
            client.DefaultRequestHeaders.UserAgent.ParseAdd(HttpUserAgent.Value);

            using var resp = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancel);
            if (!resp.IsSuccessStatusCode)
            {
                // For an EULA page a failed direct fetch just means the
                // executable is not served directly — the page is the way.
                return option.Source == RuntimeInstallerSource.EulaPage
                    ? OpenEulaPage(url)
                    : Failed($"The runtime installer download failed (HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}).");
            }

            var totalBytes = resp.Content.Headers.ContentLength;
            await using var body = await resp.Content.ReadAsStreamAsync(cancel);
            await using var file = new FileStream(
                partialPath, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 81920, useAsync: true);

            // Decide what we actually received BEFORE persisting anything
            // executable: an EULA/HTML page must never be saved or run as an
            // .exe, and an unrecognizable body is not a Windows installer.
            var header = new byte[512];
            var headerLength = 0;
            while (headerLength < header.Length)
            {
                var read = await body.ReadAsync(header.AsMemory(headerLength), cancel);
                if (read == 0) break;
                headerLength += read;
            }
            var disposition = DispositionFor(option.Source, header.AsSpan(0, headerLength));
            if (disposition != PayloadDisposition.SaveInstaller)
            {
                await file.DisposeAsync();
                TryDelete(partialPath);
                return disposition switch
                {
                    PayloadDisposition.OpenEulaPage => OpenEulaPage(url),
                    PayloadDisposition.RejectMarkup => Failed(
                        $"The download from {url.Host} is a web page, not a Windows installer; nothing was saved or run."),
                    PayloadDisposition.RejectEmpty => Failed(
                        "The runtime installer download returned an empty response; nothing was saved or run."),
                    _ => Failed(
                        $"The download from {url.Host} is not a Windows installer (unexpected content); nothing was saved or run."),
                };
            }

            await file.WriteAsync(header.AsMemory(0, headerLength), cancel);
            var received = (long)headerLength;
            progress?.Report(new RuntimeDownloadProgress(received, totalBytes));

            var buffer = new byte[81920];
            int chunk;
            while ((chunk = await body.ReadAsync(buffer, cancel)) > 0)
            {
                received += chunk;
                if (received > MaxDownloadBytes)
                {
                    await file.DisposeAsync();
                    TryDelete(partialPath);
                    return Failed($"The runtime installer download exceeded {MaxDownloadBytes} bytes and was aborted; nothing was kept.");
                }
                await file.WriteAsync(buffer.AsMemory(0, chunk), cancel);
                progress?.Report(new RuntimeDownloadProgress(received, totalBytes));
            }

            await file.FlushAsync(cancel);
            await file.DisposeAsync();
            File.Move(partialPath, finalPath, overwrite: true);
            return new RuntimeInstallResult(true, RuntimeInstallOutcome.Downloaded, finalPath, null, null);
        }
        catch (OperationCanceledException)
        {
            TryDelete(partialPath);
            throw;
        }
        catch (Exception ex)
        {
            TryDelete(partialPath);
            return Failed($"The runtime installer download failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Hands a previously downloaded installer to the shell (the vendor's own
    /// installer runs interactively, elevating if it needs to). The file's
    /// header is re-checked first: a response that is not an actual Windows
    /// executable is never executed. A failure keeps
    /// <see cref="RuntimeInstallResult.InstallerPath"/> — the file is on disk
    /// and the user must be able to find (or delete) it when the shell launch
    /// is what failed.
    /// </summary>
    public static RuntimeInstallResult Launch(string installerPath)
    {
        if (string.IsNullOrWhiteSpace(installerPath) || !File.Exists(installerPath))
            return Failed($"The runtime installer '{installerPath}' was not found.", installerPath);

        var header = new byte[2];
        int headerLength;
        using (var file = new FileStream(installerPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            headerLength = file.Read(header, 0, header.Length);
        if (!IsExecutablePayload(header.AsSpan(0, headerLength)))
            return Failed($"Refusing to run '{Path.GetFileName(installerPath)}': the downloaded file is not a Windows executable.", installerPath);

        try
        {
            Process.Start(new ProcessStartInfo { FileName = installerPath, UseShellExecute = true });
        }
        catch (Exception ex)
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
        return download.Outcome == RuntimeInstallOutcome.Downloaded
            ? Launch(download.InstallerPath!)
            : download;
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
    private static RuntimeInstallResult OpenEulaPage(Uri page)
    {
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
