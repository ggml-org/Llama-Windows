using System.Net;
using System.Reflection;
using LlamaApp.Common;
using LlamaApp.Llama;
using Xunit;

namespace LlamaApp.LlamaCpp.Tests;

public sealed class LlamaManagerDownloadWatchTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "llama-download-" + Guid.NewGuid().ToString("N"));
    private static readonly IModel Model = new TestModel();

    [Fact]
    public async Task Stalled_Download_Headers_Fail_Instead_Of_Hanging_Before_The_Post()
    {
        var handler = new DownloadHandler(stall: true);
        using var client = Client(handler);
        var manager = Manager(client);
        using var cancel = new CancellationTokenSource();
        var download = manager.DownloadModelAsync(Model, cancel: cancel.Token);
        try
        {
            var error = await Assert.ThrowsAsync<TimeoutException>(() => download)
                .WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Contains("Try again", error.Message);
            Assert.True(handler.CancellationObserved);
            Assert.Equal(0, handler.Posts);
        }
        finally
        {
            cancel.Cancel();
            try { await download; } catch (Exception) { }
        }
    }

    [Fact]
    public async Task User_Cancellation_While_Opening_Headers_Remains_Cancellation()
    {
        var handler = new DownloadHandler(stall: true);
        using var client = Client(handler);
        var manager = Manager(client);
        using var cancel = new CancellationTokenSource();
        var download = manager.DownloadModelAsync(Model, cancel: cancel.Token);
        await handler.Opened.Task.WaitAsync(TimeSpan.FromSeconds(5));

        cancel.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download);
        Assert.Equal(0, handler.Posts);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task Rejected_Headers_Keep_The_Http_Failure(HttpStatusCode status)
    {
        var handler = new DownloadHandler(status: status);
        using var client = Client(handler);
        var manager = Manager(client);

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => manager.DownloadModelAsync(Model));

        Assert.Equal(status, error.StatusCode);
        Assert.Equal(0, handler.Posts);
    }

    [Fact]
    public async Task Open_Headers_Allow_The_Download_To_Post_And_Complete()
    {
        var handler = new DownloadHandler();
        using var client = Client(handler);

        Assert.True(await Manager(client).DownloadModelAsync(Model));
        Assert.Equal(1, handler.Posts);
        Assert.Contains(Model.ServerModelId, handler.PostBody);
    }

    private LlamaManager Manager(HttpClient client)
    {
        Directory.CreateDirectory(_directory);
        var manager = new LlamaManager(2276, "127.0.0.1", null,
            new UserModelOverrides(Path.Combine(_directory, UserModelOverrides.FileName)),
            _directory, startSupervisor: false);
        var field = typeof(LlamaManager).GetField("_http", BindingFlags.Instance | BindingFlags.NonPublic)!;
        ((HttpClient)field.GetValue(manager)!).Dispose();
        field.SetValue(manager, client);
        typeof(LlamaManager).GetProperty(nameof(LlamaManager.ServerStatus))!
            .SetValue(manager, LlamaManager.ServerState.Running);
        return manager;
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    private static HttpClient Client(HttpMessageHandler handler) => new(handler)
    {
        BaseAddress = new Uri("http://127.0.0.1:9931"),
        Timeout = Timeout.InfiniteTimeSpan,
    };

    private sealed class DownloadHandler(bool stall = false, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        public TaskCompletionSource Opened { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool CancellationObserved { get; private set; }
        public int Posts { get; private set; }
        public string? PostBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Post)
            {
                Posts++;
                PostBody = await request.Content!.ReadAsStringAsync(cancellationToken);
                return new HttpResponseMessage(HttpStatusCode.OK);
            }
            Opened.TrySetResult();
            if (stall)
            {
                try { await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken); }
                catch (OperationCanceledException) { CancellationObserved = true; throw; }
            }
            return new HttpResponseMessage(status)
            {
                Content = new StringContent("data: {\"event\":\"download_finished\",\"model\":\"org/model:Q4_K_M\",\"data\":{}}\n\n"),
            };
        }
    }

    private sealed class TestModel : IModel
    {
        public string Name => "org/model";
        public string ServerModelId => "org/model:Q4_K_M";
        public string Description => "";
        public string License => "";
        public string Parameters => "";
        public string Size => "";
        public bool Vision => false;
    }
}
