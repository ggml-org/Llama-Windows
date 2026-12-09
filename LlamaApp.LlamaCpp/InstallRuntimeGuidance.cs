using System.Runtime.InteropServices;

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
/// architecture (<see cref="RuntimeInformation.OSArchitecture"/>).
/// </summary>
public static class InstallRuntimeGuidance
{
    /// <summary>NVIDIA CUDA 13.5.1 network installer for Windows x64.</summary>
    public const string NvidiaCudaX64Url =
        "https://developer.download.nvidia.com/compute/cuda/13.5.1/network_installers/cuda_13.5.1_windows_x86_64_network.exe";

    /// <summary>NVIDIA CUDA 13.5.1 network installer for Windows ARM64.</summary>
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
    /// Classifies installer stdout/stderr text: a lone set of NVIDIA/CUDA
    /// hints is <see cref="RuntimeVendor.Nvidia"/>, a lone set of
    /// AMD/HIP/ROCm hints is <see cref="RuntimeVendor.Amd"/>. Unknown wording,
    /// no hint at all, or BOTH vendors' hints (e.g. "no CUDA or HIP runtime
    /// found") stay <see cref="RuntimeVendor.Unknown"/> — the UI then offers
    /// both choices instead of guessing.
    /// </summary>
    public static RuntimeVendor ClassifyOutput(string? installerOutput)
        => (HasNvidiaHint(installerOutput), HasAmdHint(installerOutput)) switch
        {
            (true, false) => RuntimeVendor.Nvidia,
            (false, true) => RuntimeVendor.Amd,
            _ => RuntimeVendor.Unknown,
        };

    /// <summary>The NVIDIA/CUDA choice for <paramref name="architecture"/>.</summary>
    public static RuntimeInstallerOption NvidiaOption(Architecture architecture) => architecture switch
    {
        Architecture.X64 => new(
            RuntimeVendor.Nvidia, architecture, RuntimeInstallerSource.DirectDownload,
            new Uri(NvidiaCudaX64Url),
            "Download and run NVIDIA's CUDA 13.5.1 network installer to add the CUDA runtime."),
        Architecture.Arm64 => new(
            RuntimeVendor.Nvidia, architecture, RuntimeInstallerSource.DirectDownload,
            new Uri(NvidiaCudaArm64Url),
            "Download and run NVIDIA's CUDA 13.5.1 network installer (Windows ARM64) to add the CUDA runtime."),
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
