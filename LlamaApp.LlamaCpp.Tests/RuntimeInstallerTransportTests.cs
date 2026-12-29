using System.Net;
using System.Runtime.InteropServices;
using LlamaApp.Llama;
using Xunit;

namespace LlamaApp.LlamaCpp.Tests;

public sealed class RuntimeInstallerTransportTests : IDisposable
{
    private static readonly RuntimeInstallerOption Option = InstallRuntimeGuidance.NvidiaOption(Architecture.X64);
    private readonly string _directory = Directory.CreateTempSubdirectory("llama-runtime-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Stalled_Headers_Or_Body_Fail_With_Retry_Guidance_And_No_Partial(bool duringBody)
    {
        var content = duringBody ? new StreamContent(new FragmentedStream(Payload(), stallAtEnd: true)) : null;
        if (content is not null) content.Headers.ContentLength = null;
        var result = await DownloadAsync(content, idleTimeout: TimeSpan.FromMilliseconds(100));

        Assert.Equal(RuntimeInstallOutcome.Failed, result.Outcome);
        Assert.Contains("timed out", result.FailureMessage);
        Assert.Contains("try again", result.FailureMessage);
        Assert.Empty(Directory.EnumerateFiles(_directory));
    }

    [Fact]
    public async Task Oversize_Content_Length_Rejects_Without_Reading_The_Body()
    {
        var stream = new FragmentedStream(Payload());
        var content = new StreamContent(stream);
        content.Headers.ContentLength = RuntimeInstaller.MaxDownloadBytes + 1;

        var result = await DownloadAsync(content);

        Assert.Equal(RuntimeInstallOutcome.Failed, result.Outcome);
        Assert.Equal(0, stream.ReadCount);
        Assert.Empty(Directory.EnumerateFiles(_directory));
    }

    [Theory]
    [InlineData(HttpStatusCode.PartialContent)]
    [InlineData(HttpStatusCode.OK)]
    public async Task Partial_Installer_Does_Not_Replace_A_Previous_Download(HttpStatusCode status)
    {
        var path = Path.Combine(_directory, RuntimeInstaller.InstallerFileName(Option.DownloadUrl!));
        File.WriteAllText(path, "previous installer");
        var content = new ByteArrayContent(Payload());
        if (status == HttpStatusCode.OK)
            content.Headers.ContentLength = Payload().Length + 1;

        var result = await RuntimeInstaller.DownloadCoreAsync(Option, null, CancellationToken.None,
            TimeSpan.FromSeconds(5), new Handler(content, status), _directory);

        Assert.Equal(RuntimeInstallOutcome.Failed, result.Outcome);
        Assert.Equal("previous installer", File.ReadAllText(path));
        Assert.Equal(path, Assert.Single(Directory.EnumerateFiles(_directory)));
    }

    [Fact]
    public async Task Cancellation_On_Final_Progress_Preserves_Existing_Files_And_Removes_Only_Own_Partial()
    {
        var path = Path.Combine(_directory, RuntimeInstaller.InstallerFileName(Option.DownloadUrl!));
        File.WriteAllText(path, "previous installer");
        File.WriteAllText(path + ".partial", "another attempt");
        using var cancel = new CancellationTokenSource();
        var progress = new Sink(value =>
        {
            if (value.BytesReceived == value.TotalBytes) cancel.Cancel();
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            DownloadAsync(new ByteArrayContent(Payload()), progress, cancel.Token));

        Assert.Equal("previous installer", File.ReadAllText(path));
        Assert.Equal("another attempt", File.ReadAllText(path + ".partial"));
        Assert.Equal(new[] { path, path + ".partial" }, Directory.EnumerateFiles(_directory).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Fragmented_Installer_Is_Saved_Intact_With_Coalesced_And_Final_Progress()
    {
        var bytes = Payload();
        var stream = new FragmentedStream(bytes);
        var reports = new List<RuntimeDownloadProgress>();

        var result = await DownloadAsync(new StreamContent(stream), new Sink(reports.Add));

        Assert.Equal(RuntimeInstallOutcome.Downloaded, result.Outcome);
        Assert.Equal(bytes, File.ReadAllBytes(result.InstallerPath!));
        Assert.True(reports.Count < stream.ReadCount / 2);
        Assert.Equal(new RuntimeDownloadProgress(bytes.Length, bytes.Length), reports[^1]);
    }

    private Task<RuntimeInstallResult> DownloadAsync(HttpContent? content,
        IProgress<RuntimeDownloadProgress>? progress = null, CancellationToken cancel = default,
        TimeSpan? idleTimeout = null) => RuntimeInstaller.DownloadCoreAsync(
            Option, progress, cancel, idleTimeout ?? TimeSpan.FromSeconds(5), new Handler(content), _directory);

    private static byte[] Payload()
    {
        var bytes = new byte[8192];
        "MZ"u8.CopyTo(bytes);
        bytes[^1] = 42;
        return bytes;
    }

    private sealed class Sink(Action<RuntimeDownloadProgress> report) : IProgress<RuntimeDownloadProgress>
    {
        public void Report(RuntimeDownloadProgress value) => report(value);
    }

    private sealed class Handler(HttpContent? content, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (content is null) await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken);
            return new HttpResponseMessage(status) { Content = content };
        }
    }

    private sealed class FragmentedStream(byte[] bytes, bool stallAtEnd = false) : MemoryStream(bytes)
    {
        public int ReadCount { get; private set; }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ReadCount++;
            if (stallAtEnd && Position == Length) await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken);
            return await base.ReadAsync(buffer[..Math.Min(64, buffer.Length)], cancellationToken);
        }
    }
}
