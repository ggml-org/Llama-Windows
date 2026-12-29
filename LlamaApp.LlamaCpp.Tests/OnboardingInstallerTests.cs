using System.Runtime.InteropServices;
using System.Text;
using LlamaApp.Llama;
using Xunit;

namespace LlamaApp.LlamaCpp.Tests;

/// <summary>
/// The onboarding installer surface: the child-environment mapping of
/// <see cref="InstallAttemptOptions"/> (strict first attempt vs. fallback
/// retry), installer-output classification, vendor download-page URL
/// resolution (<see cref="InstallRuntimeGuidance.DownloadPageFor(RuntimeVendor, string?)"/>),
/// and architecture-specific runtime
/// installer URLs (<see cref="InstallRuntimeGuidance"/>), the pure download
/// helpers of <see cref="RuntimeInstaller"/> and
/// <see cref="InstallOutputCapture"/>, and the install-attempt lifecycle of
/// <see cref="LlamaManager.InstallWithResultAsync"/> (gate/state ordering,
/// timeout vs. caller cancellation, output capture). Everything here is
/// deterministic and needs no network, no process, and no GPU.
/// </summary>
public sealed class OnboardingInstallerTests : IDisposable
{
    private readonly string _dir;

    public OnboardingInstallerTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "llama-onboarding-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private LlamaManager NewManager()
        => new(2276, "127.0.0.1", null,
            new UserModelOverrides(Path.Combine(_dir, UserModelOverrides.FileName)),
            _dir, startSupervisor: false);

    /// <summary>Synchronous progress sink — <see cref="Progress{T}"/> marshals
    /// through the sync context and would make assertions racy.</summary>
    private sealed class Recorder<T> : IProgress<T>
    {
        public List<T> Items { get; } = new();
        public void Report(T value) => Items.Add(value);
    }

    // ---- Child-environment mapping ----

    [Fact]
    public void RequireRuntimeAttempt_Sets_REQUIRE_RUNTIME_1_And_Pins_Version()
    {
        var env = new Dictionary<string, string?>();

        LlamaManager.ApplyInstallEnvironment(env, new InstallAttemptOptions(RequireRuntime: true));

        Assert.Equal("1", env["REQUIRE_RUNTIME"]);
        Assert.Equal(LlamaVersion.LLAMA_VERSION, env["LLAMA_VERSION"]);
    }

    [Fact]
    public void RetryAttempt_Removes_RequireRuntime_And_Pins_Version()
    {
        // The child inherits our environment block — a leaked or user-set
        // REQUIRE_RUNTIME must not survive the fallback retry.
        var env = new Dictionary<string, string?>
        {
            ["REQUIRE_RUNTIME"] = "1",
            ["LLAMA_VERSION"] = "b0000",
        };

        LlamaManager.ApplyInstallEnvironment(env, new InstallAttemptOptions());

        Assert.False(env.ContainsKey("REQUIRE_RUNTIME"));
        Assert.Equal(LlamaVersion.LLAMA_VERSION, env["LLAMA_VERSION"]);
    }

    [Fact]
    public void DefaultAttempt_Does_Not_Require_Runtime()
        => Assert.False(new InstallAttemptOptions().RequireRuntime);

    // ---- Installer-output classification ----

    [Theory]
    [InlineData("NVIDIA GPU detected", RuntimeVendor.Nvidia)]
    [InlineData("AMD GPU detected", RuntimeVendor.Amd)]
    [InlineData("ggml_cuda_init: CUDA runtime not found", RuntimeVendor.Nvidia)]
    [InlineData("CUDA_GetDeviceCount failed: driver version is insufficient", RuntimeVendor.Nvidia)]
    [InlineData("nvidia-smi not found; a CUDA-capable device is present", RuntimeVendor.Nvidia)]
    [InlineData("hipErrorNoBinaryForGpu: no AMD HIP runtime found", RuntimeVendor.Amd)]
    [InlineData("ROCm build selected (hipBLAS missing)", RuntimeVendor.Amd)]
    [InlineData("AMD Software PRO Edition required", RuntimeVendor.Amd)]
    public void Classifies_Single_Vendor_Hints(string output, RuntimeVendor expected)
        => Assert.Equal(expected, InstallRuntimeGuidance.ClassifyOutput(output));

    [Theory]
    [InlineData("GPU detected", RuntimeVendor.Unknown)]
    [InlineData("warning: no GPU detected", RuntimeVendor.Unknown)]
    [InlineData("no CUDA or HIP runtime found; GPU acceleration disabled", RuntimeVendor.Unknown)]
    [InlineData("installed llama to the user PATH", RuntimeVendor.Unknown)]
    [InlineData("", RuntimeVendor.Unknown)]
    [InlineData(null, RuntimeVendor.Unknown)]
    [InlineData("windows_amd64 build shipped without chipset tweaks", RuntimeVendor.Unknown)]
    public void Unknown_Or_Mixed_Output_Stays_Unknown(string? output, RuntimeVendor expected)
        => Assert.Equal(expected, InstallRuntimeGuidance.ClassifyOutput(output));

    [Fact]
    public void Identifier_Style_Hints_Still_Classify()
    {
        // Underscored/camel identifiers carry the hint too; "amd64" as an
        // architecture name must not fake one.
        Assert.Equal(RuntimeVendor.Nvidia, InstallRuntimeGuidance.ClassifyOutput("ggml_cuda_init: FATAL"));
        Assert.Equal(RuntimeVendor.Amd, InstallRuntimeGuidance.ClassifyOutput("hipErrorNoBinaryForGpu"));
        Assert.Equal(RuntimeVendor.Unknown, InstallRuntimeGuidance.ClassifyOutput("x86_64 windows_amd64 shipped"));
    }

    [Theory]
    // install.ps1 probes CUDA before ROCm, so an AMD machine's output carries
    // CUDA probe noise before its own detection line — the explicit line wins.
    [InlineData("Probing CUDA...\nAMD GPU detected, but the HIP SDK is not installed.", RuntimeVendor.Amd)]
    [InlineData("probing cuda...\namd gpu detected, but the hip sdk is not installed.", RuntimeVendor.Amd)]
    [InlineData("Probing CUDA...\nNVIDIA GPU detected, the CUDA runtime is available.\nHIP SDK not found; ROCm probe skipped.", RuntimeVendor.Nvidia)]
    // With neither detection line the token-root fallback is unchanged.
    [InlineData("Probing CUDA...\nHIP SDK not found; ROCm probe skipped.", RuntimeVendor.Unknown)]
    public void Explicit_Detection_Lines_Outweigh_Probe_Noise(string output, RuntimeVendor expected)
        => Assert.Equal(expected, InstallRuntimeGuidance.ClassifyOutput(output));

    [Theory]
    [InlineData("Probing CUDA...\nNVIDIA GPU detected, but the CUDA Toolkit is not installed.", RuntimeVendor.Nvidia)]
    [InlineData("Probing CUDA...\nDownloading cuda-probe.exe...\r\nProbing ROCm...\r\nAMD GPU detected, but the HIP SDK is not installed.", RuntimeVendor.Amd)]
    [InlineData("NVIDIA GPU detected", RuntimeVendor.Nvidia)]
    [InlineData("amd gpu detected.", RuntimeVendor.Amd)]
    [InlineData("Probing CUDA...\nHIP runtime missing", RuntimeVendor.Amd)]
    [InlineData("Probing CUDA... HIP runtime missing", RuntimeVendor.Amd)]
    [InlineData("HIP SDK not found; ROCm probe skipped.\nNVIDIA GPU detected, but the CUDA Toolkit is not installed.", RuntimeVendor.Nvidia)]
    [InlineData("Probing ROCm...\nCUDA driver not found", RuntimeVendor.Nvidia)]
    [InlineData("Probing CUDA...\nno GPU runtime found", RuntimeVendor.Unknown)]
    [InlineData("No CUDA or HIP runtime found", RuntimeVendor.Unknown)]
    [InlineData("NVIDIA GPU detected\nAMD GPU detected", RuntimeVendor.Unknown)]
    [InlineData("Probing CUDA...\nREQUIRE_RUNTIME is set, not falling back to another backend.", RuntimeVendor.Unknown)]
    [InlineData("AMD GPU detected, but the HIP SDK is not installed.\nFailed to download\nREQUIRE_RUNTIME is set, not falling back to another backend.", RuntimeVendor.Amd)]
    public void RuntimeFailure_UsesOnlyTheRuntimeDiagnostics(string output, RuntimeVendor vendor)
        => Assert.Equal(vendor, InstallRuntimeGuidance.ClassifyRuntimeFailure(output));

    [Theory]
    [InlineData(null)]
    [InlineData("Arch not supported")]
    [InlineData("No version found")]
    [InlineData("Probing CUDA...\nDownloading cuda-probe.exe...\nFailed to download")]
    [InlineData("Probing ROCm...\nDownloading rocm-probe.exe...\nHTTP 503")]
    [InlineData("No NVIDIA GPU detected")]
    [InlineData("NVIDIA GPU detected, the CUDA runtime is available.\nNetwork unavailable")]
    [InlineData("AMD GPU detected, but the HIP SDK is not installed.\nProbing CPU...\nNo prebuilt llama binary is available for your system.")]
    public void ProbeNoiseAndOrdinaryFailures_AreNotMissingRuntimes(string? output)
        => Assert.Null(InstallRuntimeGuidance.ClassifyRuntimeFailure(output));

    // ---- Vendor download-page URL resolution ----

    [Theory]
    [InlineData(RuntimeVendor.Nvidia, "NVIDIA GPU detected\nGet CUDA from https://developer.nvidia.com/cuda-downloads.",
        "https://developer.nvidia.com/cuda-downloads")]
    [InlineData(RuntimeVendor.Nvidia, "see (https://www.nvidia.com/en-us/driver), then reboot",
        "https://www.nvidia.com/en-us/driver")]
    [InlineData(RuntimeVendor.Amd, "AMD GPU detected; installer: https://www.amd.com/en/developer/resources/rocm-hub.html",
        "https://www.amd.com/en/developer/resources/rocm-hub.html")]
    [InlineData(RuntimeVendor.Amd, "docs at https://rocm.docs.amd.com/en/latest",
        "https://rocm.docs.amd.com/en/latest")]
    public void DownloadPage_Takes_The_Vendor_Url_From_The_Output(RuntimeVendor vendor, string output, string expected)
        => Assert.Equal(expected, InstallRuntimeGuidance.DownloadPageFor(vendor, output).AbsoluteUri);

    [Fact]
    public void DownloadPage_Matches_Vendor_Hosts_Case_Insensitively()
    {
        var uri = InstallRuntimeGuidance.DownloadPageFor(
            RuntimeVendor.Nvidia, "NVIDIA GPU detected: HTTPS://DEVELOPER.NVIDIA.COM/cuda-downloads");

        Assert.Equal("developer.nvidia.com", uri.Host);
        Assert.Equal("https", uri.Scheme);
    }

    [Fact]
    public void DownloadPage_Takes_The_First_Allowlisted_Url()
    {
        var uri = InstallRuntimeGuidance.DownloadPageFor(
            RuntimeVendor.Nvidia,
            "hostile https://evil.example/1 https://www.nvidia.com/en-us/driver https://developer.nvidia.com/cuda-downloads");

        Assert.Equal("https://www.nvidia.com/en-us/driver", uri.AbsoluteUri);
    }

    [Theory]
    [InlineData(RuntimeVendor.Nvidia, null)]
    [InlineData(RuntimeVendor.Nvidia, "NVIDIA GPU detected")]
    [InlineData(RuntimeVendor.Nvidia, "download failed (exit code 1)")]
    [InlineData(RuntimeVendor.Amd, null)]
    [InlineData(RuntimeVendor.Amd, "AMD GPU detected")]
    public void DownloadPage_Falls_Back_To_The_Vendor_Default(RuntimeVendor vendor, string? output)
    {
        var expected = vendor == RuntimeVendor.Amd
            ? InstallRuntimeGuidance.AmdHipEulaUrl
            : InstallRuntimeGuidance.NvidiaDownloadPageUrl;

        Assert.Equal(expected, InstallRuntimeGuidance.DownloadPageFor(vendor, output).AbsoluteUri);
    }

    [Theory]
    [InlineData(RuntimeVendor.Nvidia, "download https://nvidia.com.evil.example/cuda")]
    [InlineData(RuntimeVendor.Nvidia, "download https://evil.example/nvidia.com/cuda")]
    [InlineData(RuntimeVendor.Nvidia, "see https://evil.example/?next=https://developer.nvidia.com/cuda-downloads")]
    [InlineData(RuntimeVendor.Nvidia, "run javascript:alert(1) or ftp://developer.nvidia.com/cuda")]
    [InlineData(RuntimeVendor.Nvidia, "AMD GPU detected https://www.amd.com/en/developer/resources/rocm-hub")]
    [InlineData(RuntimeVendor.Amd, "get https://notamd.com/rocm-hub")]
    [InlineData(RuntimeVendor.Amd, "mirror: http://amd.com.evil.example/rocm")]
    public void DownloadPage_Rejects_Hostile_Urls_And_Other_Vendors(RuntimeVendor vendor, string output)
    {
        var expected = vendor == RuntimeVendor.Amd
            ? InstallRuntimeGuidance.AmdHipEulaUrl
            : InstallRuntimeGuidance.NvidiaDownloadPageUrl;

        Assert.Equal(expected, InstallRuntimeGuidance.DownloadPageFor(vendor, output).AbsoluteUri);
    }

    [Fact]
    public void DownloadPage_For_Unknown_Accepts_Either_Vendor_And_Falls_Back()
    {
        Assert.Equal("https://rocm.docs.amd.com/en/latest",
            InstallRuntimeGuidance.DownloadPageFor(RuntimeVendor.Unknown, "see https://rocm.docs.amd.com/en/latest").AbsoluteUri);
        Assert.Equal(InstallRuntimeGuidance.NvidiaDownloadPageUrl,
            InstallRuntimeGuidance.DownloadPageFor(RuntimeVendor.Unknown, "no hint").AbsoluteUri);
    }

    [Fact]
    public void LatestNvidiaParser_Selects_The_Newest_Official_Release_For_X64()
    {
        const string html = """
            https://developer.download.nvidia.com/compute/cuda/13.4.0/network_installers/cuda_13.4.0_windows_x86_64_network.exe
            https://developer.download.nvidia.com/compute/cuda/13.5.1/network_installers/cuda_13.5.1_windows_x86_64_network.exe
            https://developer.download.nvidia.com/compute/cuda/13.5.1/network_installers/cuda_13.5.1_windows_arm64_network.exe
            """;

        var option = InstallRuntimeGuidance.ParseLatestNvidiaInstaller(html, Architecture.X64);

        Assert.NotNull(option);
        Assert.Equal(
            "https://developer.download.nvidia.com/compute/cuda/13.5.1/network_installers/cuda_13.5.1_windows_x86_64_network.exe",
            option.DownloadUrl!.AbsoluteUri);
        Assert.DoesNotContain("13.5.1", option.Message);
    }

    [Fact]
    public void LatestNvidiaParser_Selects_The_Arm64_Installer()
    {
        const string html = """
            https://developer.download.nvidia.com/compute/cuda/13.5.1/network_installers/cuda_13.5.1_windows_x86_64_network.exe
            https://developer.download.nvidia.com/compute/cuda/13.5.1/network_installers/cuda_13.5.1_windows_arm64_network.exe
            """;

        var option = InstallRuntimeGuidance.ParseLatestNvidiaInstaller(html, Architecture.Arm64);

        Assert.NotNull(option);
        Assert.Equal(
            "https://developer.download.nvidia.com/compute/cuda/13.5.1/network_installers/cuda_13.5.1_windows_arm64_network.exe",
            option.DownloadUrl!.AbsoluteUri);
    }

    [Fact]
    public void LatestNvidiaParser_ReturnsNull_When_No_Official_Installer_Is_Present()
        => Assert.Null(InstallRuntimeGuidance.ParseLatestNvidiaInstaller(
            "https://example.com/not-an-installer", Architecture.X64));

    // ---- Architecture-specific URL/support decisions ----

    [Fact]
    public void Nvidia_X64_Uses_The_Exact_Cuda_Network_Installer_Url()
    {
        var option = Assert.Single(InstallRuntimeGuidance.Options(RuntimeVendor.Nvidia, Architecture.X64));

        Assert.Equal(RuntimeInstallerSource.DirectDownload, option.Source);
        Assert.Equal(
            "https://developer.download.nvidia.com/compute/cuda/13.5.1/network_installers/cuda_13.5.1_windows_x86_64_network.exe",
            option.DownloadUrl!.AbsoluteUri);
    }

    [Fact]
    public void Nvidia_Arm64_Uses_The_Exact_Cuda_Arm64_Installer_Url()
    {
        var option = Assert.Single(InstallRuntimeGuidance.Options(RuntimeVendor.Nvidia, Architecture.Arm64));

        Assert.Equal(RuntimeInstallerSource.DirectDownload, option.Source);
        Assert.Equal(
            "https://developer.download.nvidia.com/compute/cuda/13.5.1/network_installers/cuda_13.5.1_windows_arm64_network.exe",
            option.DownloadUrl!.AbsoluteUri);
    }

    [Theory]
    [InlineData(Architecture.X86)]
    [InlineData(Architecture.Arm)]
    public void Nvidia_Other_Architectures_Are_Unsupported_Without_A_Url(Architecture architecture)
    {
        var option = Assert.Single(InstallRuntimeGuidance.Options(RuntimeVendor.Nvidia, architecture));

        Assert.Equal(RuntimeInstallerSource.Unsupported, option.Source);
        Assert.Null(option.DownloadUrl);
        Assert.False(string.IsNullOrWhiteSpace(option.Message));
    }

    [Fact]
    public void Amd_X64_Uses_The_Supplied_Eula_Url()
    {
        var option = Assert.Single(InstallRuntimeGuidance.Options(RuntimeVendor.Amd, Architecture.X64));

        Assert.Equal(RuntimeInstallerSource.EulaPage, option.Source);
        Assert.Equal(
            "https://www.amd.com/en/developer/resources/rocm-hub/eula/licenses.html?filename=AMD-Software-PRO-Edition-26.Q3-Win11-For-HIP.exe",
            option.DownloadUrl!.AbsoluteUri);
    }

    [Theory]
    [InlineData(Architecture.Arm64)]
    [InlineData(Architecture.X86)]
    [InlineData(Architecture.Arm)]
    public void Amd_Other_Architectures_Are_Unsupported_And_Claim_No_Arm64_Build(Architecture architecture)
    {
        var option = Assert.Single(InstallRuntimeGuidance.Options(RuntimeVendor.Amd, architecture));

        Assert.Equal(RuntimeInstallerSource.Unsupported, option.Source);
        Assert.Null(option.DownloadUrl);
        // The support message names x64 as the only published build — it never
        // advertises an ARM64 installer.
        Assert.Contains("x64", option.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Unknown_Vendor_Offers_Both_Vendors_Choices()
    {
        var x64 = InstallRuntimeGuidance.Options(RuntimeVendor.Unknown, Architecture.X64);
        Assert.Equal(
            new[] { RuntimeVendor.Nvidia, RuntimeVendor.Amd },
            x64.Select(o => o.Vendor));
        Assert.All(x64, o => Assert.NotNull(o.DownloadUrl));

        // On ARM64 the AMD entry is honestly reported as unsupported while
        // NVIDIA's ARM64 installer remains offered.
        var arm64 = InstallRuntimeGuidance.Options(RuntimeVendor.Unknown, Architecture.Arm64);
        Assert.Equal(RuntimeInstallerSource.DirectDownload, arm64[0].Source);
        Assert.Equal(RuntimeInstallerSource.Unsupported, arm64[1].Source);
        Assert.Null(arm64[1].DownloadUrl);
    }

    // ---- Live output capture ----

    [Fact]
    public void OutputCapture_Emits_Completed_Lines_And_Retains_Raw_Text()
    {
        var capture = new InstallOutputCapture(isError: false);

        var first = capture.Append("downloading\r\nwor");
        var second = capture.Append("ld\n");
        var empty = capture.Append("a\n\n");

        Assert.Equal(new[] { "downloading" }, first.Select(l => l.Text));
        Assert.Equal(new[] { "world" }, second.Select(l => l.Text));
        Assert.Equal(new[] { "a", "" }, empty.Select(l => l.Text));
        Assert.Equal("downloading\r\nworld\na\n\n", capture.Text);
    }

    [Fact]
    public void OutputCapture_Flushes_The_Trailing_Partial_Line()
    {
        var capture = new InstallOutputCapture(isError: false);
        capture.Append("no newline at end");

        var trailing = capture.Flush();

        Assert.Equal("no newline at end", trailing!.Text);
        Assert.Equal("no newline at end", capture.Text);
        Assert.Null(capture.Flush());
    }

    [Fact]
    public void OutputCapture_Flush_Trims_A_Terminal_Cr_Like_A_Crlf_Line()
    {
        var capture = new InstallOutputCapture(isError: false);

        capture.Append("cut mid crlf\r");
        var trailing = capture.Flush();

        // The CR of a CRLF the stream was cut inside is a line-terminator
        // fragment, reported exactly like a complete CRLF line — while the
        // raw text keeps every character.
        Assert.Equal("cut mid crlf", trailing!.Text);
        Assert.Equal("cut mid crlf\r", capture.Text);
        Assert.Null(capture.Flush());
    }

    [Fact]
    public void OutputCapture_Marks_Error_Stream_Lines()
    {
        var capture = new InstallOutputCapture(isError: true);

        var line = Assert.Single(capture.Append("boom\n"));
        capture.Append("bang");
        var trailing = capture.Flush();

        Assert.True(line.IsError);
        Assert.True(trailing!.IsError);
    }

    // ---- CLIXML filtering ----

    /// <summary>Captures one stream fed in <paramref name="chunks"/>, returning
    /// the final filtered text, the reported line texts (trailing partial line
    /// included), and the raw text.</summary>
    private static (string Text, string[] Lines, string RawText) CaptureByChunks(bool isError, params string[] chunks)
    {
        var capture = new InstallOutputCapture(isError);
        var lines = new List<InstallOutput>();
        foreach (var chunk in chunks) lines.AddRange(capture.Append(chunk));
        if (capture.Flush() is { } trailing) lines.Add(trailing);
        return (capture.Text, lines.Select(l => l.Text).ToArray(), capture.RawText);
    }

    [Fact]
    public void OutputCapture_Drops_The_Clixml_Block_And_Keeps_The_Messages_Around_It()
    {
        var capture = new InstallOutputCapture(isError: true);

        var lines = capture.Append(
            "download ok\r\n" +
            "#< CLIXML\r\n" +
            "<Objs Version=\"1.1.0.1\" xmlns=\"http://schemas.microsoft.com/powershell/2004/04\">" +
            "<Obj S=\"error\" RefId=\"0\"><TN RefId=\"0\"><T>System.Management.Automation.ErrorRecord</T></TN>" +
            "<ToString>remote server failed</ToString></Obj></Objs>\r\n" +
            "REQUIRE_RUNTIME is set, not falling back to another backend.\r\n");

        // Only the marker line and the <Objs> element (delimiters included)
        // are skipped — the messages around them survive untouched.
        Assert.Equal(new[] { "download ok", "REQUIRE_RUNTIME is set, not falling back to another backend." },
            lines.Select(l => l.Text));
        Assert.Equal(
            "download ok\r\nREQUIRE_RUNTIME is set, not falling back to another backend.\r\n",
            capture.Text);

        // Diagnostics lose nothing: the raw capture is character-for-character.
        Assert.DoesNotContain("CLIXML", capture.Text);
        Assert.Contains("#< CLIXML", capture.RawText);
        Assert.Contains("remote server failed", capture.RawText);
    }

    [Fact]
    public void OutputCapture_Drops_Multiple_Clixml_Blocks_But_Only_The_Blocks()
    {
        var capture = new InstallOutputCapture(isError: false);

        var lines = capture.Append(
            "before\n" +
            "#< CLIXML\n<Objs Version=\"1.1.0.1\"><Obj S=\"error\">first</Obj></Objs>\n" +
            "middle\n" +
            "<Objs Version=\"1.1.0.1\"><Obj S=\"error\">second</Obj></Objs>\n" +
            "after\n");

        Assert.Equal(new[] { "before", "middle", "after" }, lines.Select(l => l.Text));
        Assert.Equal("before\nmiddle\nafter\n", capture.Text);
    }

    [Fact]
    public void OutputCapture_Matches_Clixml_Delimiters_Split_Across_Chunks()
    {
        // The pump's reads cut the stream wherever they like — here the
        // marker, the <Objs> open and the </Objs> close are all split
        // mid-delimiter.
        var capture = new InstallOutputCapture(isError: true);
        var lines = new List<InstallOutput>();
        foreach (var fragment in new[] { "pre\n#<", " C", "LIXML\r", "\n<Ob", "js V=\"1\"><X>da", "ta</Ob", "js>\r\npost\n" })
            lines.AddRange(capture.Append(fragment));

        Assert.Equal(new[] { "pre", "post" }, lines.Select(l => l.Text));
        Assert.Equal("pre\npost\n", capture.Text);
        Assert.Equal("pre\n#< CLIXML\r\n<Objs V=\"1\"><X>data</Objs>\r\npost\n", capture.RawText);
    }

    [Fact]
    public void OutputCapture_Filtering_Does_Not_Depend_On_The_Chunk_Boundaries()
    {
        // Blocks with and without a marker, a block mid-line joining the text
        // around it, a marker-looking ordinary line, and a "#< CLIXML" that is
        // not at a line start (so not a marker).
        const string raw =
            "a\r\n#< CLIXML\r\n<Objs V=\"1\"><Obj>err</Obj></Objs>\r\n" +
            "b<Objs></Objs>c\n#< CLIXML-ish note\n<Obj>keep</Obj>#< CLIXML";

        var (text, lines, rawText) = CaptureByChunks(isError: true, raw);
        Assert.Equal("a\r\nbc\n#< CLIXML-ish note\n<Obj>keep</Obj>#< CLIXML", text);
        Assert.Equal(new[] { "a", "bc", "#< CLIXML-ish note", "<Obj>keep</Obj>#< CLIXML" }, lines);
        Assert.Equal(raw, rawText);

        // Every two-way split — including inside "#< CLIXML", "<Objs" and
        // "</Objs>" — and a feed of one character at a time must agree.
        for (var split = 1; split < raw.Length; split++)
        {
            var (t, l, _) = CaptureByChunks(isError: true, raw[..split], raw[split..]);
            Assert.Equal(text, t);
            Assert.Equal(lines, l);
        }
        var (charText, charLines, _) = CaptureByChunks(isError: true, raw.Select(c => c.ToString()).ToArray());
        Assert.Equal(text, charText);
        Assert.Equal(lines, charLines);
    }

    [Fact]
    public void OutputCapture_Drops_An_Unterminated_Clixml_Block_At_End_Of_Stream()
    {
        var capture = new InstallOutputCapture(isError: true);

        var lines = capture.Append("done\n#< CLIXML\n<Objs Version=\"1.1.0.1\"><Obj S=\"error\">trunc");
        lines.AddRange(capture.Append("ated"));
        var trailing = capture.Flush();

        // The block never closed — everything from "<Objs" on is CLIXML and
        // goes; the raw capture keeps the cut payload for diagnostics.
        Assert.Equal(new[] { "done" }, lines.Select(l => l.Text));
        Assert.Null(trailing);
        Assert.Equal("done\n", capture.Text);
        Assert.Contains("<Obj S=\"error\">truncated", capture.RawText);
    }

    [Fact]
    public void OutputCapture_Keeps_A_Delimiter_That_Never_Completed_As_Ordinary_Text()
    {
        var partial = new InstallOutputCapture(isError: false);
        partial.Append("prefix\n#< CLI");
        var trailing = partial.Flush();

        // "#< CLI" could still have become the marker — cut here it is just
        // text, reported exactly like any trailing partial line.
        Assert.Equal("#< CLI", trailing!.Text);
        Assert.Equal("prefix\n#< CLI", partial.Text);

        var open = new InstallOutputCapture(isError: false);
        open.Append("tail<Obj");
        Assert.Equal("tail<Obj", open.Flush()!.Text);

        // A complete marker with the stream cut right behind it is still a
        // marker (its block is simply missing) — dropped, while the raw
        // capture keeps it.
        var marker = new InstallOutputCapture(isError: false);
        marker.Append("x\n#< CLIXML");
        Assert.Null(marker.Flush());
        Assert.Equal("x\n", marker.Text);
        Assert.Equal("x\n#< CLIXML", marker.RawText);
    }

    [Fact]
    public void OutputCapture_Keeps_Ordinary_Xml_Looking_And_Plain_Messages()
    {
        var capture = new InstallOutputCapture(isError: true);

        var lines = capture.Append(
            "REQUIRE_RUNTIME is set, not falling back to another backend.\n" +
            "<Objects>not the CLIXML root</Objects>\n" +
            "<Obj S=\"warning\">also not the root</Obj>\n" +
            "</Objs>\n" +
            "<?xml version=\"1.0\"?>\n" +
            "compare a < b and keep <docs> intact\n");

        // Only "<Objs …> … </Objs>" pairs are blocks; look-alikes and plain
        // words are never touched.
        Assert.Equal(new[]
        {
            "REQUIRE_RUNTIME is set, not falling back to another backend.",
            "<Objects>not the CLIXML root</Objects>",
            "<Obj S=\"warning\">also not the root</Obj>",
            "</Objs>",
            "<?xml version=\"1.0\"?>",
            "compare a < b and keep <docs> intact",
        }, lines.Select(l => l.Text));
        Assert.Equal(
            "REQUIRE_RUNTIME is set, not falling back to another backend.\n" +
            "<Objects>not the CLIXML root</Objects>\n" +
            "<Obj S=\"warning\">also not the root</Obj>\n" +
            "</Objs>\n" +
            "<?xml version=\"1.0\"?>\n" +
            "compare a < b and keep <docs> intact\n",
            capture.Text);
    }

    [Fact]
    public void OutputCapture_Preserves_Empty_Lines_Crlf_And_Trailing_Partial_Lines_Around_Clixml()
    {
        var capture = new InstallOutputCapture(isError: false);

        var lines = capture.Append("a\r\n\r\n#< CLIXML\r\n<Objs><Obj/></Objs>\r\n\r\nb\r\ntrail");
        var trailing = capture.Flush();

        // The empty lines before and after the block survive and the trailing
        // partial line still surfaces — while the block's own line goes away
        // entirely instead of leaving a blank behind.
        Assert.Equal(new[] { "a", "", "", "b" }, lines.Select(l => l.Text));
        Assert.Equal("trail", trailing!.Text);
        Assert.Equal("a\r\n\r\n\r\nb\r\ntrail", capture.Text);
    }

    // ---- RuntimeInstaller pure helpers ----

    [Fact]
    public void InstallerFileName_Prefers_The_Eula_Filename_Hint()
        => Assert.Equal(
            "AMD-Software-PRO-Edition-26.Q3-Win11-For-HIP.exe",
            RuntimeInstaller.InstallerFileName(new Uri(InstallRuntimeGuidance.AmdHipEulaUrl)));

    [Fact]
    public void InstallerFileName_Takes_It_From_The_Url_Path()
        => Assert.Equal(
            "cuda_13.5.1_windows_x86_64_network.exe",
            RuntimeInstaller.InstallerFileName(new Uri(InstallRuntimeGuidance.NvidiaCudaX64Url)));

    [Fact]
    public void InstallerFileName_Cannot_Escape_The_Download_Directory()
        => Assert.Equal(
            "x.exe",
            RuntimeInstaller.InstallerFileName(new Uri("https://evil.example/dl?filename=..%2F..%2Fx.exe")));

    [Fact]
    public void Payload_Probe_Separates_Executables_From_Markup()
    {
        // ASCII is fine for the plain-ASCII payloads; the cases with raw byte
        // escapes are built as explicit bytes because Encoding.ASCII rewrites
        // \x90 and the UTF-8 BOM to '?', silently defeating the probe.
        static byte[] Bytes(string s) => Encoding.ASCII.GetBytes(s);
        byte[] dosStubHeader = [0x4D, 0x5A, 0x90, 0x00, (byte)'r', (byte)'e', (byte)'s', (byte)'t'];
        byte[] mzHeader = [0x4D, 0x5A, 0x90];
        byte[] bomWhitespaceMarkup = [0xEF, 0xBB, 0xBF, (byte)' ', (byte)' ', (byte)'\n', (byte)'<', (byte)'h', (byte)'t', (byte)'m', (byte)'l', (byte)'>'];

        Assert.True(RuntimeInstaller.IsExecutablePayload(dosStubHeader));
        Assert.False(RuntimeInstaller.IsExecutablePayload(Bytes("<!DOCTYPE html>")));
        Assert.False(RuntimeInstaller.IsExecutablePayload(Bytes("")));

        Assert.True(RuntimeInstaller.IsMarkupPayload(Bytes("<!DOCTYPE html><html>")));
        Assert.True(RuntimeInstaller.IsMarkupPayload(bomWhitespaceMarkup)); // BOM + whitespace
        Assert.False(RuntimeInstaller.IsMarkupPayload(mzHeader));
        Assert.False(RuntimeInstaller.IsMarkupPayload(Bytes("")));
    }

    [Fact]
    public void Markup_Payload_Is_An_Eula_Page_Only_For_The_Eula_Source()
    {
        static byte[] Bytes(string s) => Encoding.ASCII.GetBytes(s);
        var markup = Bytes("<!DOCTYPE html><html>");
        byte[] mz = [0x4D, 0x5A, 0x90];

        // AMD's EULA URL serves the license page AS the payload — that is the
        // way to the installer, so it opens in the browser ...
        Assert.Equal(RuntimeInstaller.PayloadDisposition.OpenEulaPage,
            RuntimeInstaller.DispositionFor(RuntimeInstallerSource.EulaPage, markup));
        // ... but a web page served where a direct NVIDIA URL promised the
        // executable is an error page, never a license page: rejected with
        // nothing saved or run.
        Assert.Equal(RuntimeInstaller.PayloadDisposition.RejectMarkup,
            RuntimeInstaller.DispositionFor(RuntimeInstallerSource.DirectDownload, markup));

        // An executable is saved either way; emptiness and junk are rejected.
        Assert.Equal(RuntimeInstaller.PayloadDisposition.SaveInstaller,
            RuntimeInstaller.DispositionFor(RuntimeInstallerSource.DirectDownload, mz));
        Assert.Equal(RuntimeInstaller.PayloadDisposition.SaveInstaller,
            RuntimeInstaller.DispositionFor(RuntimeInstallerSource.EulaPage, mz));
        Assert.Equal(RuntimeInstaller.PayloadDisposition.RejectEmpty,
            RuntimeInstaller.DispositionFor(RuntimeInstallerSource.DirectDownload, Bytes("")));
        Assert.Equal(RuntimeInstaller.PayloadDisposition.RejectOther,
            RuntimeInstaller.DispositionFor(RuntimeInstallerSource.DirectDownload, Bytes("garbage")));
    }

    [Fact]
    public void Launch_Failures_Retain_The_Installer_Path()
    {
        // A saved file that is not an executable is refused without starting
        // anything — and the result still names the file, so the user can find
        // (or delete) it instead of the UI being left pointing at nothing.
        var junk = Path.Combine(_dir, "runtime-installer.exe");
        File.WriteAllText(junk, "not an executable");

        var refused = RuntimeInstaller.Launch(junk);

        Assert.False(refused.Success);
        Assert.Equal(RuntimeInstallOutcome.Failed, refused.Outcome);
        Assert.Equal(junk, refused.InstallerPath);
        Assert.False(string.IsNullOrWhiteSpace(refused.FailureMessage));

        // The same for a path whose file is gone: the failure names what was
        // asked for instead of dropping it.
        var missing = Path.Combine(_dir, "absent.exe");
        var notFound = RuntimeInstaller.Launch(missing);

        Assert.False(notFound.Success);
        Assert.Equal(RuntimeInstallOutcome.Failed, notFound.Outcome);
        Assert.Equal(missing, notFound.InstallerPath);
        Assert.False(string.IsNullOrWhiteSpace(notFound.FailureMessage));
    }

    // ---- InstallWithResultAsync without a process ----

    [Fact]
    public async Task CancelledInstallWithResult_TouchesNoState_AndThrows()
    {
        var mgr = NewManager();
        var transitions = new List<LlamaManager.InstallState>();
        mgr.StateChanged += (_, _) => transitions.Add(mgr.State);
        var progress = new Recorder<InstallOutput>();

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => mgr.InstallWithResultAsync(
                new InstallAttemptOptions(RequireRuntime: true), progress, cts.Token));

        // No result is fabricated for a cancelled attempt, no output was
        // produced, and the gate is acquired before any state is touched —
        // so the attempt never enters Installing and fires no StateChanged.
        Assert.Empty(progress.Items);
        Assert.Equal(LlamaManager.InstallState.Idle, mgr.State);
        Assert.Empty(transitions);
    }

    /// <summary>Records each new consecutive <see cref="LlamaManager.State"/>
    /// value seen through StateChanged (the event also fires for non-state
    /// property changes such as <see cref="LlamaManager.FailureMessage"/>).</summary>
    private static List<LlamaManager.InstallState> RecordStates(LlamaManager mgr)
    {
        var states = new List<LlamaManager.InstallState>();
        mgr.StateChanged += (_, _) =>
        {
            if (states.Count == 0 || states[^1] != mgr.State) states.Add(mgr.State);
        };
        return states;
    }

    // ---- Install-attempt lifecycle: timeout vs. cancellation, gate/state ordering ----

    [Fact]
    public async Task ExpiredInstallBudget_Yields_A_Failure_Result_Not_A_Cancellation()
    {
        var mgr = NewManager();
        var states = RecordStates(mgr);

        // The script download's budget expiring surfaces as an
        // OperationCanceledException that is NOT the caller's token: a failed
        // attempt carrying the pre-process sentinel — never a throw, and never
        // a result that pretends the caller cancelled.
        var result = await mgr.RunInstallAttemptAsync(
            new InstallAttemptOptions(RequireRuntime: true),
            (_, _, _) => throw new OperationCanceledException("The operation was canceled."),
            progress: null, cancel: default);

        Assert.False(result.Success);
        Assert.Equal(-1, result.ExitCode); // PowerShell never ran
        Assert.Equal("", result.Stdout);
        Assert.Equal("", result.Stderr);
        Assert.True(result.RequireRuntime);
        Assert.False(string.IsNullOrWhiteSpace(result.FailureMessage));
        Assert.Equal(LlamaManager.InstallState.Failed, mgr.State);
        Assert.Equal(new[] { LlamaManager.InstallState.Installing, LlamaManager.InstallState.Failed }, states);
    }

    [Fact]
    public async Task CallerCancellation_MidRun_Restores_The_Interrupted_State_And_Throws()
    {
        var mgr = NewManager();
        var states = RecordStates(mgr);
        using var cts = new CancellationTokenSource();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => mgr.RunInstallAttemptAsync(
                new InstallAttemptOptions(),
                (_, _, ct) =>
                {
                    cts.Cancel();
                    ct.ThrowIfCancellationRequested();
                    return Task.FromResult(new LlamaManager.InstallerProcessRun(0, "", ""));
                },
                progress: null, cts.Token));

        // A cancelled attempt never happened: the state it interrupted is
        // restored (the Installing pulse stops) and the cancellation still
        // reaches the caller — no result is fabricated.
        Assert.Equal(LlamaManager.InstallState.Idle, mgr.State);
        Assert.Equal(new[] { LlamaManager.InstallState.Installing, LlamaManager.InstallState.Idle }, states);
    }

    [Fact]
    public async Task CancelledRetry_MidRun_Restores_The_Failed_Record()
    {
        var mgr = NewManager();
        typeof(LlamaManager).GetProperty(nameof(LlamaManager.State))!
            .SetValue(mgr, LlamaManager.InstallState.Failed);
        var states = RecordStates(mgr);
        using var cts = new CancellationTokenSource();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => mgr.RunInstallAttemptAsync(
                new InstallAttemptOptions(),
                (_, _, ct) =>
                {
                    cts.Cancel();
                    ct.ThrowIfCancellationRequested();
                    return Task.FromResult(new LlamaManager.InstallerProcessRun(0, "", ""));
                },
                progress: null, cts.Token));

        // A cancelled retry must not erase the failed attempt it interrupted
        // (nor claim Idle).
        Assert.Equal(LlamaManager.InstallState.Failed, mgr.State);
        Assert.Equal(new[] { LlamaManager.InstallState.Installing, LlamaManager.InstallState.Failed }, states);
    }

    [Fact]
    public async Task CancelledWhileQueued_Does_Not_Restore_Stale_Installing()
    {
        var mgr = NewManager();
        var states = RecordStates(mgr);

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = mgr.RunInstallAttemptAsync(
            new InstallAttemptOptions(),
            async (_, _, _) =>
            {
                started.SetResult();
                await release.Task;
                return new LlamaManager.InstallerProcessRun(3, "", "boom");
            },
            progress: null, cancel: default);
        await started.Task;

        // A second attempt queues behind the running one — it must neither
        // observe nor later "restore" the first attempt's Installing state.
        var secondRan = false;
        using var cts = new CancellationTokenSource();
        var second = mgr.RunInstallAttemptAsync(
            new InstallAttemptOptions(),
            (_, _, _) =>
            {
                secondRan = true;
                return Task.FromResult(new LlamaManager.InstallerProcessRun(0, "", ""));
            },
            progress: null, cts.Token);
        Assert.False(second.IsCompleted);

        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);
        Assert.False(secondRan);
        // The first attempt still owns the gate and the Installing state.
        Assert.Equal(LlamaManager.InstallState.Installing, mgr.State);

        release.SetResult();
        var result = await first;

        // The first attempt's failure stands: the queued, cancelled attempt
        // left no stale Installing behind (the old pre-gate capture restored
        // exactly that), and its nonzero exit code reached the result.
        Assert.False(result.Success);
        Assert.Equal(3, result.ExitCode);
        Assert.Equal("boom", result.Stderr);
        Assert.Equal(LlamaManager.InstallState.Failed, mgr.State);
        Assert.Equal(new[] { LlamaManager.InstallState.Installing, LlamaManager.InstallState.Failed }, states);
    }

    // ---- Output pump and drain (no process) ----

    /// <summary>A reader that delivers its text once, then fails like a broken
    /// pipe (the killed tree closed it under the pump).</summary>
    private sealed class BrokenPipeReader : TextReader
    {
        private readonly string _text;
        private bool _delivered;

        public BrokenPipeReader(string text) => _text = text;

        public override ValueTask<int> ReadAsync(Memory<char> buffer, CancellationToken cancellationToken)
        {
            if (_delivered) throw new IOException("pipe closed");
            _delivered = true;
            _text.AsSpan().CopyTo(buffer.Span);
            return ValueTask.FromResult(_text.Length);
        }
    }

    [Fact]
    public async Task OutputPump_Keeps_The_Captured_Output_When_The_Read_Fails()
    {
        var capture = new InstallOutputCapture(isError: true);
        var progress = new Recorder<InstallOutput>();

        await LlamaManager.PumpOutputAsync(
            new BrokenPipeReader("partial resu"), capture, progress, CancellationToken.None);

        // What already arrived is the run's output whatever happens to the
        // pipe — retained in the capture and still flushed to the UI.
        Assert.Equal("partial resu", capture.Text);
        Assert.Equal(new[] { "partial resu" }, progress.Items.Select(l => l.Text));
    }

    [Fact]
    public async Task OutputPump_Reports_Filtered_Lines_And_Keeps_The_Raw_Clixml()
    {
        var capture = new InstallOutputCapture(isError: true);
        var progress = new Recorder<InstallOutput>();

        await LlamaManager.PumpOutputAsync(new StringReader(
            "step one\r\n#< CLIXML\r\n<Objs Version=\"1.1.0.1\"><Obj S=\"error\">bad</Obj></Objs>\r\nstep two"),
            capture, progress, CancellationToken.None);

        // The UI's line stream never sees the CLIXML block; the raw capture
        // keeps it in full.
        Assert.Equal(new[] { "step one", "step two" }, progress.Items.Select(l => l.Text));
        Assert.Equal("step one\r\nstep two", capture.Text);
        Assert.Contains("bad", capture.RawText);
        Assert.DoesNotContain("bad", capture.Text);
    }

    [Fact]
    public async Task OutputDrain_Is_Bounded_When_A_Pump_Never_Finishes()
    {
        // A grandchild that inherited the pipe handles keeps a pump's read
        // open forever; the drain must give up (and report it) instead of
        // hanging the install — while finished pumps are reported finished.
        var hung = new TaskCompletionSource();
        Assert.False(await LlamaManager.DrainPumpsAsync(
            hung.Task, Task.CompletedTask, TimeSpan.FromMilliseconds(50)));
        Assert.True(await LlamaManager.DrainPumpsAsync(
            Task.CompletedTask, Task.CompletedTask, TimeSpan.FromMilliseconds(50)));
        Assert.True(await LlamaManager.DrainPumpsAsync(
            Task.FromException(new IOException("pump died")), Task.CompletedTask, TimeSpan.FromMilliseconds(50)));
    }

    /// <summary>Yields its chunks, but blocks on the second read until
    /// released — a grandchild still holding the pipe handles open.</summary>
    private sealed class GatedReader : TextReader
    {
        private readonly Queue<string> _chunks;
        private readonly TaskCompletionSource _secondReadStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _reads;

        public GatedReader(params string[] chunks) => _chunks = new(chunks);

        public Task SecondReadStarted => _secondReadStarted.Task;

        public void Release() => _release.SetResult();

        public override async ValueTask<int> ReadAsync(Memory<char> buffer, CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref _reads) == 2)
            {
                _secondReadStarted.SetResult();
                await _release.Task.WaitAsync(cancellationToken);
            }
            if (_chunks.Count == 0) return 0;
            var chunk = _chunks.Dequeue();
            chunk.AsSpan().CopyTo(buffer.Span);
            return chunk.Length;
        }
    }

    [Fact]
    public async Task OutputDrain_Timeout_Freezes_Capture_And_Drops_Late_Output_And_Reports()
    {
        var capture = new InstallOutputCapture(isError: false);
        var progress = new Recorder<InstallOutput>();
        var reader = new GatedReader("before\n", "late");
        var pump = LlamaManager.PumpOutputAsync(reader, capture, progress, CancellationToken.None);
        await reader.SecondReadStarted;

        // The second read is held open like a grandchild's inherited pipe:
        // the drain deadline expires and freezes the capture.
        var drained = await LlamaManager.DrainPumpsAsync(
            pump, Task.CompletedTask, TimeSpan.FromMilliseconds(50),
            onTimeout: () => capture.Freeze());
        Assert.False(drained);
        Assert.True(capture.IsFrozen);

        var snapshot = capture.Freeze();
        Assert.Equal("before\n", snapshot.Text);
        Assert.Equal("before\n", snapshot.RawText);
        Assert.Equal(new[] { "before" }, progress.Items.Select(l => l.Text));

        // The pipe finally yields after the deadline: the pump must neither
        // mutate the frozen capture nor emit a late line (or trailing flush).
        reader.Release();
        await pump;

        Assert.Equal("before\n", capture.Text);
        Assert.Equal("before\n", capture.RawText);
        Assert.Equal(new[] { "before" }, progress.Items.Select(l => l.Text));
    }
}
