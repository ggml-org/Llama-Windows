using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using LlamaApp.Common;

namespace LlamaApp.Llama;

/// <summary>
/// The GPU runtime family the installer output points at. Derived ONLY from
/// the output text — the app never probes GPUs or device drivers.
/// </summary>
public enum RuntimeVendor
{
    /// <summary>No (or contradictory) hint — offer both vendors' choices.</summary>
    Unknown,
    /// <summary>NVIDIA / CUDA.</summary>
    Nvidia,
    /// <summary>AMD / HIP / ROCm.</summary>
    Amd,
}

/// <summary>How a runtime installer can be obtained on a given architecture.</summary>
public enum RuntimeInstallerSource
{
    /// <summary>No installer exists for this architecture.</summary>
    Unsupported,
    /// <summary>A direct executable download from the vendor's CDN.</summary>
    DirectDownload,
    /// <summary>
    /// A vendor EULA/download page (AMD's HIP installer): it may serve the
    /// executable directly, or only an HTML license page the user must accept
    /// in a browser.
    /// </summary>
    EulaPage,
}

/// <summary>
/// One runtime installer the UI can offer: the vendor, the architecture the
/// decision was made for, how it can be obtained, its URL (null when
/// <see cref="Source"/> is <see cref="RuntimeInstallerSource.Unsupported"/>),
/// and a ready-to-show support message.
/// </summary>
public sealed record RuntimeInstallerOption(
    RuntimeVendor Vendor,
    Architecture Architecture,
    RuntimeInstallerSource Source,
    Uri? DownloadUrl,
    string Message);

/// <summary>
/// Pure installer-output classification and architecture-specific runtime
/// installer decisions for the onboarding recovery flow: given only the
/// install script's stdout/stderr text (no WMI, no device detection), identify
/// NVIDIA/CUDA versus AMD/HIP/ROCm hints and map them to the official
/// installer URL — or an honest support message — for the machine's
/// architecture (<see cref="RuntimeInformation.OSArchitecture"/>), and resolve
/// the vendor's download page from any URL the output itself names
/// (<see cref="DownloadPageFor(RuntimeVendor, string?)"/>).
/// </summary>
public static partial class InstallRuntimeGuidance
{
    /// <summary>NVIDIA CUDA network installer for Windows x64.</summary>
    public const string NvidiaCudaX64Url =
        "https://developer.download.nvidia.com/compute/cuda/13.5.1/network_installers/cuda_13.5.1_windows_x86_64_network.exe";

    /// <summary>NVIDIA CUDA network installer for Windows ARM64.</summary>
    public const string NvidiaCudaArm64Url =
        "https://developer.download.nvidia.com/compute/cuda/13.5.1/network_installers/cuda_13.5.1_windows_arm64_network.exe";

    /// <summary>
    /// AMD's official HIP runtime download — the AMD Software PRO Edition
    /// EULA page for Windows x86-64 (AMD publishes no ARM64 build). The URL is
    /// used exactly as supplied: the response is either the installer or the
    /// EULA page (see <see cref="RuntimeInstaller"/>).
    /// </summary>
    public const string AmdHipEulaUrl =
        "https://www.amd.com/en/developer/resources/rocm-hub/eula/licenses.html?filename=AMD-Software-PRO-Edition-26.Q3-Win11-For-HIP.exe";

    /// <summary>
    /// NVIDIA's public CUDA toolkit download page — the fallback download
    /// page for <see cref="RuntimeVendor.Nvidia"/> when the installer output
    /// names no NVIDIA page of its own.
    /// </summary>
    public const string NvidiaDownloadPageUrl =
        "https://developer.nvidia.com/cuda-downloads";

    /// <summary>
    /// Word roots that mark output as NVIDIA/CUDA-related ("cuda",
    /// "ggml_cuda_init", "cudnn", "nvidia-smi", …).
    /// </summary>
    private static readonly string[] NvidiaRoots =
        { "cuda", "nvidia", "nvcc", "nvrtc", "nvml", "cublas", "cudnn", "nccl", "geforce" };

    /// <summary>
    /// Word roots that mark output as AMD/HIP/ROCm-related ("hip",
    /// "hipError…", "rocm", "radeon", …). "amd" itself is matched as a whole
    /// word only — "amd64" is an architecture name, not a vendor hint.
    /// </summary>
    private static readonly string[] AmdRoots =
        { "hip", "rocm", "radeon", "amdgpu" };

    /// <summary>
    /// The installers' explicit vendor-detection lines, matched as
    /// case-insensitive substrings of the raw output.
    /// </summary>
    private const string NvidiaDetectionLine = "NVIDIA GPU detected";
    private const string AmdDetectionLine = "AMD GPU detected";

    private const string RuntimeName =
        @"(?:GPU|NVIDIA|AMD|CUDA|HIP|ROCm)(?: or (?:CUDA|HIP|ROCm))? (?:runtime|toolkit|SDK|driver)";

    [GeneratedRegex(@"\b(?:(?:no|missing|could not find|cannot find) " + RuntimeName + "|" +
        RuntimeName + @" (?:is )?(?:missing|not installed|not found|unavailable|required))\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MissingRuntimeMessage();

    /// <summary>
    /// Null for ordinary installer failures; Unknown for a missing runtime
    /// without an unambiguous vendor. install.ps1 uses exit 111 for both.
    /// Only diagnostic lines count: probing CUDA before ROCm is not evidence
    /// that this PC needs either runtime.
    /// </summary>
    public static RuntimeVendor? ClassifyRuntimeFailure(string? installerOutput)
    {
        if (string.IsNullOrEmpty(installerOutput)) return null;

        var strictExit = installerOutput.Contains(
            "REQUIRE_RUNTIME is set, not falling back", StringComparison.OrdinalIgnoreCase);
        var missing = strictExit;
        var detectedNvidia = false;
        var detectedAmd = false;
        var nvidia = false;
        var amd = false;
        foreach (var line in installerOutput.AsSpan().EnumerateLines())
        {
            var text = line.Trim().TrimEnd('.');
            // With fallback enabled, a missing toolkit can be just a warning
            // before a different backend's download or verification fails.
            if (!strictExit &&
                (text.StartsWith("Failed to download", StringComparison.OrdinalIgnoreCase) ||
                 text.StartsWith("No prebuilt llama binary", StringComparison.OrdinalIgnoreCase) ||
                 text.StartsWith("Downloaded llama binary failed to run", StringComparison.OrdinalIgnoreCase) ||
                 text.StartsWith("Version mismatch:", StringComparison.OrdinalIgnoreCase)))
                return null;

            // Explicit detection wins over a different vendor's failed probe.
            if (IsRuntimeDetection(text, NvidiaDetectionLine)) detectedNvidia = true;
            if (IsRuntimeDetection(text, AmdDetectionLine)) detectedAmd = true;
            if (detectedNvidia || detectedAmd) continue;

            foreach (var match in MissingRuntimeMessage().EnumerateMatches(text))
            {
                missing = true;
                // Ignore probe names even when they share the diagnostic's line.
                var diagnostic = text.Slice(match.Index, match.Length);
                nvidia |= diagnostic.Contains("CUDA", StringComparison.OrdinalIgnoreCase) ||
                          diagnostic.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase);
                amd |= diagnostic.Contains("HIP", StringComparison.OrdinalIgnoreCase) ||
                       diagnostic.Contains("ROCm", StringComparison.OrdinalIgnoreCase) ||
                       diagnostic.Contains("AMD", StringComparison.OrdinalIgnoreCase);
            }
        }

        if (detectedNvidia || detectedAmd) return VendorFor(detectedNvidia, detectedAmd);
        return missing ? VendorFor(nvidia, amd) : null;
    }

    private static bool IsRuntimeDetection(ReadOnlySpan<char> text, string detection)
        => text.StartsWith(detection, StringComparison.OrdinalIgnoreCase) &&
           (text.Length == detection.Length || MissingRuntimeMessage().IsMatch(text));

    /// <summary>
    /// Classifies installer stdout/stderr text. The installers' explicit
    /// detection lines take precedence over the token-root hints, because
    /// probe noise precedes the detection line: install.ps1 probes CUDA before
    /// ROCm, so an AMD machine's output also prints "Probing CUDA…" and would
    /// otherwise match both vendors' root sets. "NVIDIA GPU detected" is
    /// <see cref="RuntimeVendor.Nvidia"/> and "AMD GPU detected" is
    /// <see cref="RuntimeVendor.Amd"/> (case-insensitive substring of the raw
    /// output); both lines together are contradictory and stay
    /// <see cref="RuntimeVendor.Unknown"/>. Only when neither detection line
    /// is present do the token-root hints apply: a lone set of NVIDIA/CUDA
    /// hints is <see cref="RuntimeVendor.Nvidia"/>, a lone set of
    /// AMD/HIP/ROCm hints is <see cref="RuntimeVendor.Amd"/>. Unknown wording,
    /// no hint at all, or BOTH vendors' hints (e.g. "no CUDA or HIP runtime
    /// found") stay <see cref="RuntimeVendor.Unknown"/> — the UI then offers
    /// both choices instead of guessing.
    /// </summary>
    public static RuntimeVendor ClassifyOutput(string? installerOutput)
    {
        var nvidia = installerOutput?.Contains(NvidiaDetectionLine, StringComparison.OrdinalIgnoreCase) == true;
        var amd = installerOutput?.Contains(AmdDetectionLine, StringComparison.OrdinalIgnoreCase) == true;
        if (!nvidia && !amd)
        {
            nvidia = HasNvidiaHint(installerOutput);
            amd = HasAmdHint(installerOutput);
        }

        return VendorFor(nvidia, amd);
    }

    private static RuntimeVendor VendorFor(bool nvidia, bool amd) =>
        (nvidia, amd) switch
        {
            (true, false) => RuntimeVendor.Nvidia,
            (false, true) => RuntimeVendor.Amd,
            _ => RuntimeVendor.Unknown,
        };

    /// <summary>
    /// The vendor's download page for a "get the runtime from the vendor"
    /// action: the first HTTP(S) URL in <paramref name="installerOutput"/>
    /// hosted on the vendor's own domains — NVIDIA: nvidia.com and its
    /// subdomains (developer.nvidia.com, developer.download.nvidia.com, …),
    /// AMD: amd.com and its subdomains (www.amd.com, rocm.docs.amd.com, …) —
    /// or the vendor's canonical page otherwise
    /// (<see cref="NvidiaDownloadPageUrl"/> /
    /// <see cref="AmdHipEulaUrl"/>). Any other host is ignored — lookalikes
    /// like "nvidia.com.evil.example", other vendors' hosts, and URLs merely
    /// mentioned inside another host's query string included. Trailing log
    /// punctuation around a URL is trimmed. This layer only computes the URL;
    /// opening it is the UI's job.
    /// </summary>
    /// <remarks>
    /// For <see cref="RuntimeVendor.Unknown"/> either vendor's page is
    /// accepted from the output, falling back to
    /// <see cref="NvidiaDownloadPageUrl"/>.
    /// </remarks>
    public static Uri DownloadPageFor(RuntimeVendor vendor, string? installerOutput)
    {
        foreach (var candidate in ExtractUrls(installerOutput))
        {
            if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri)) continue;
            var allowed = vendor switch
            {
                RuntimeVendor.Nvidia => IsNvidiaHost(uri.Host),
                RuntimeVendor.Amd => IsAmdHost(uri.Host),
                _ => IsNvidiaHost(uri.Host) || IsAmdHost(uri.Host),
            };
            if (allowed) return uri;
        }
        return new Uri(vendor == RuntimeVendor.Amd ? AmdHipEulaUrl : NvidiaDownloadPageUrl);
    }

    /// <summary>True when <paramref name="host"/> is nvidia.com or a subdomain of it.</summary>
    private static bool IsNvidiaHost(string host)
        => IsHostOn(host, "nvidia.com");

    /// <summary>
    /// True when <paramref name="host"/> is amd.com or a subdomain of it —
    /// www.amd.com, rocm.docs.amd.com, developer.amd.com, …
    /// </summary>
    private static bool IsAmdHost(string host)
        => IsHostOn(host, "amd.com");

    private static bool IsHostOn(string host, string domain)
        => host.Equals(domain, StringComparison.OrdinalIgnoreCase) ||
           host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Yields the HTTP(S) URLs in <paramref name="output"/> in order, with
    /// surrounding log punctuation trimmed. A URL runs from its scheme to the
    /// next whitespace, quote, or bracket — so "(see https://…/page)." yields
    /// "https://…/page" — and a run is never re-scanned: an http(s) URL
    /// smuggled into another host's query string stays part of that run and is
    /// rejected by the host check instead of extracted on its own.
    /// </summary>
    private static IEnumerable<string> ExtractUrls(string? output)
    {
        if (string.IsNullOrEmpty(output)) yield break;
        var text = output!;
        var at = 0;
        while (true)
        {
            var marker = text.IndexOf("://", at, StringComparison.Ordinal);
            if (marker < 0) yield break;

            var schemeLength =
                marker >= 5 && string.Compare(text, marker - 5, "https", 0, 5, StringComparison.OrdinalIgnoreCase) == 0 ? 5 :
                marker >= 4 && string.Compare(text, marker - 4, "http", 0, 4, StringComparison.OrdinalIgnoreCase) == 0 ? 4 :
                0;
            if (schemeLength == 0 ||
                (marker - schemeLength > 0 && char.IsLetterOrDigit(text[marker - schemeLength - 1])))
            {
                at = marker + 3;
                continue;
            }

            var end = marker + 3;
            while (end < text.Length && !IsUrlTerminator(text[end])) end++;
            at = end;
            yield return TrimLogPunctuation(text[(marker - schemeLength)..end]);
        }
    }

    /// <summary>Whitespace, quotes, and brackets delimit a URL in log text.</summary>
    private static bool IsUrlTerminator(char c)
        => char.IsWhiteSpace(c) ||
           c is '"' or '\'' or '<' or '>' or '(' or ')' or '[' or ']' or '{' or '}' or '|' or '`';

    /// <summary>
    /// Drops trailing sentence punctuation ("…/page." or "…/page," becomes
    /// "…/page"); characters like '?', '=', and '/' stay — they are part of
    /// the URL.
    /// </summary>
    private static string TrimLogPunctuation(string url)
    {
        var end = url.Length;
        while (end > 0 && url[end - 1] is '.' or ',' or ';' or ':' or '!' or '?' or '*' or '\'' or '"')
            end--;
        return end == url.Length ? url : url[..end];
    }

    /// <summary>The NVIDIA/CUDA choice for <paramref name="architecture"/>.</summary>
    public static RuntimeInstallerOption NvidiaOption(Architecture architecture) => architecture switch
    {
        Architecture.X64 => new(
            RuntimeVendor.Nvidia, architecture, RuntimeInstallerSource.DirectDownload,
            new Uri(NvidiaCudaX64Url),
            "Download and run NVIDIA's CUDA network installer to add the CUDA runtime."),
        Architecture.Arm64 => new(
            RuntimeVendor.Nvidia, architecture, RuntimeInstallerSource.DirectDownload,
            new Uri(NvidiaCudaArm64Url),
            "Download and run NVIDIA's CUDA network installer (Windows ARM64) to add the CUDA runtime."),
        _ => new(
            RuntimeVendor.Nvidia, architecture, RuntimeInstallerSource.Unsupported, null,
            $"NVIDIA's CUDA runtime installer is available for Windows x64 and ARM64 only (this PC is {architecture})."),
    };

    /// <summary>The AMD/HIP/ROCm choice for <paramref name="architecture"/>.</summary>
    public static RuntimeInstallerOption AmdOption(Architecture architecture) => architecture switch
    {
        Architecture.X64 => new(
            RuntimeVendor.Amd, architecture, RuntimeInstallerSource.EulaPage,
            new Uri(AmdHipEulaUrl),
            "AMD's HIP runtime (AMD Software PRO Edition, Windows x64) is downloaded from AMD's EULA page — " +
            "the installer downloads there after the license is accepted."),
        _ => new(
            RuntimeVendor.Amd, architecture, RuntimeInstallerSource.Unsupported, null,
            $"AMD's HIP runtime is available for Windows x64 only (this PC is {architecture}); AMD publishes no ARM64 build."),
    };

    /// <summary>
    /// The choices to offer for a classification on
    /// <paramref name="architecture"/>: one per hinted vendor, or both
    /// vendors' choices for <see cref="RuntimeVendor.Unknown"/>. Each entry
    /// carries its own URL or support message — an unsupported architecture is
    /// reported as such, never with a URL that does not exist.
    /// </summary>
    public static IReadOnlyList<RuntimeInstallerOption> Options(RuntimeVendor vendor, Architecture architecture)
        => vendor switch
        {
            RuntimeVendor.Nvidia => new[] { NvidiaOption(architecture) },
            RuntimeVendor.Amd => new[] { AmdOption(architecture) },
            _ => new[] { NvidiaOption(architecture), AmdOption(architecture) },
        };

    /// <summary>
    /// <see cref="Options(RuntimeVendor, Architecture)"/> for the running
    /// machine's <see cref="RuntimeInformation.OSArchitecture"/>.
    /// </summary>
    public static IReadOnlyList<RuntimeInstallerOption> Options(RuntimeVendor vendor)
        => Options(vendor, RuntimeInformation.OSArchitecture);

    /// <summary>
    /// Resolves the current NVIDIA Windows network installer from NVIDIA's
    /// official download page. The page is the source of truth for the latest
    /// release; the pinned URL remains an offline/metadata-failure fallback.
    /// </summary>
    public static async Task<RuntimeInstallerOption> NvidiaOptionAsync(
        Architecture architecture, CancellationToken cancel = default)
    {
        var fallback = NvidiaOption(architecture);
        if (fallback.Source == RuntimeInstallerSource.Unsupported) return fallback;

        try
        {
            using var handler = new SocketsHttpHandler { AllowAutoRedirect = true };
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd(HttpUserAgent.Value);
            var arch = architecture == Architecture.Arm64 ? "arm64" : "x86_64";
            var url = $"{NvidiaDownloadPageUrl}?target_os=Windows&target_arch={arch}&target_version=11&target_type=exe_network";
            var html = await client.GetStringAsync(url, cancel);
            if (ParseLatestNvidiaInstaller(html, architecture) is { } latest)
                return latest;
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Warn(ex, "latest CUDA metadata fetch failed; using the pinned installer URL");
        }
        return fallback;
    }

    /// <summary>Async counterpart to <see cref="Options(RuntimeVendor)"/>.</summary>
    public static async Task<IReadOnlyList<RuntimeInstallerOption>> OptionsAsync(
        RuntimeVendor vendor, Architecture architecture, CancellationToken cancel = default)
        => vendor switch
        {
            RuntimeVendor.Nvidia => new[] { await NvidiaOptionAsync(architecture, cancel) },
            RuntimeVendor.Amd => new[] { AmdOption(architecture) },
            _ => new[] { await NvidiaOptionAsync(architecture, cancel), AmdOption(architecture) },
        };

    /// <summary>Async counterpart to <see cref="Options(RuntimeVendor)"/> for this machine.</summary>
    public static Task<IReadOnlyList<RuntimeInstallerOption>> OptionsAsync(
        RuntimeVendor vendor, CancellationToken cancel = default)
        => OptionsAsync(vendor, RuntimeInformation.OSArchitecture, cancel);

    /// <summary>
    /// Extracts the newest numeric CUDA release's Windows network-installer
    /// link from NVIDIA's official HTML. Internal for deterministic tests.
    /// </summary>
    internal static RuntimeInstallerOption? ParseLatestNvidiaInstaller(
        string html, Architecture architecture)
    {
        var arch = architecture == Architecture.Arm64 ? "arm64" : "x86_64";
        var pattern = new Regex(
            @"https://developer\.download\.nvidia\.com/compute/cuda/(?<version>\d+\.\d+\.\d+)/network_installers/cuda_\k<version>_windows_" + arch + @"_network\.exe",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        var candidates = pattern.Matches(html)
            .Select(match => new
            {
                Version = Version.TryParse(match.Groups["version"].Value, out var version) ? version : null,
                Url = match.Value,
            })
            .Where(candidate => candidate.Version is not null)
            .OrderByDescending(candidate => candidate.Version)
            .ThenBy(candidate => candidate.Url, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (candidates.Count == 0) return null;

        var latest = candidates[0];
        return new RuntimeInstallerOption(
            RuntimeVendor.Nvidia,
            architecture,
            RuntimeInstallerSource.DirectDownload,
            new Uri(latest.Url),
            architecture == Architecture.Arm64
                ? "Download and run NVIDIA's CUDA network installer (Windows ARM64) to add the CUDA runtime."
                : "Download and run NVIDIA's CUDA network installer to add the CUDA runtime.");
    }

    /// <summary>True when the text hints at NVIDIA's CUDA runtime.</summary>
    internal static bool HasNvidiaHint(string? installerOutput)
        => AnyToken(installerOutput, static token =>
            NvidiaRoots.Any(root => token.StartsWith(root, StringComparison.Ordinal)));

    /// <summary>True when the text hints at AMD's HIP/ROCm runtime.</summary>
    internal static bool HasAmdHint(string? installerOutput)
        => AnyToken(installerOutput, static token =>
            string.Equals(token, "amd", StringComparison.Ordinal) ||
            AmdRoots.Any(root => token.StartsWith(root, StringComparison.Ordinal)));

    /// <summary>
    /// Splits the output into lower-case alphanumeric words and tests each —
    /// word matching (not substring) is what keeps "windows_amd64",
    /// "shipped", or "chipset" from faking an AMD hint while "ggml_cuda_init"
    /// and "hipErrorNoBinaryForGpu" still count.
    /// </summary>
    private static bool AnyToken(string? output, Func<string, bool> predicate)
    {
        if (string.IsNullOrEmpty(output)) return false;
        var normalized = new char[output!.Length];
        for (var i = 0; i < output.Length; i++)
            normalized[i] = char.IsLetterOrDigit(output[i]) ? char.ToLowerInvariant(output[i]) : ' ';
        foreach (var token in new string(normalized).Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (predicate(token)) return true;
        }
        return false;
    }
}
