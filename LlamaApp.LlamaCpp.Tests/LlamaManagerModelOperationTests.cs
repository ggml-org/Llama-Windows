using System.Net;
using System.Reflection;
using LlamaApp.Common;
using LlamaApp.Llama;
using Xunit;

namespace LlamaApp.LlamaCpp.Tests;

public sealed class LlamaManagerModelOperationTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "llama-operation-" + Guid.NewGuid().ToString("N"));
    private static readonly IModel Model = new TestModel();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Request_Deadline_Returns_Failure(bool delete)
    {
        var handler = new Handler(async cancel =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancel);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        using var client = Client(handler);
        using var cleanup = new CancellationTokenSource();
        var operation = Operate(Manager(client), delete, cleanup.Token);
        try
        {
            Assert.False(await operation.WaitAsync(TimeSpan.FromSeconds(45)));
            Assert.False(cleanup.IsCancellationRequested);
        }
        finally
        {
            cleanup.Cancel();
            try { await operation; } catch (Exception) { }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Caller_Cancellation_Remains_Cancellation(bool delete)
    {
        var handler = new Handler(async cancel =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancel);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        using var client = Client(handler);
        using var cancel = new CancellationTokenSource();
        var operation = Operate(Manager(client), delete, cancel.Token);
        await handler.Opened.Task.WaitAsync(TimeSpan.FromSeconds(5));

        cancel.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation);
    }

    [Theory]
    [InlineData(false, HttpStatusCode.OK, true)]
    [InlineData(true, HttpStatusCode.OK, true)]
    [InlineData(false, HttpStatusCode.Conflict, false)]
    [InlineData(true, HttpStatusCode.Conflict, false)]
    public async Task Http_Status_Controls_The_Result(bool delete, HttpStatusCode status, bool expected)
    {
        var handler = new Handler(_ => Task.FromResult(new HttpResponseMessage(status)));
        using var client = Client(handler);

        Assert.Equal(expected, await Operate(Manager(client), delete));
        Assert.Equal(delete ? HttpMethod.Delete : HttpMethod.Post, handler.Method);
        Assert.Equal(delete ? "/models" : "/models/unload", handler.Path);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Transport_Failure_Returns_Failure(bool delete)
    {
        var handler = new Handler(_ => Task.FromException<HttpResponseMessage>(new HttpRequestException("connection closed")));
        using var client = Client(handler);

        Assert.False(await Operate(Manager(client), delete));
    }

    private static Task<bool> Operate(LlamaManager manager, bool delete, CancellationToken cancel = default) =>
        delete ? manager.DeleteModelAsync(Model, cancel) : manager.UnloadModelAsync(Model, cancel);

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
        BaseAddress = new Uri("http://localhost:9931"),
        Timeout = Timeout.InfiniteTimeSpan,
    };

    private sealed class Handler(Func<CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        public TaskCompletionSource Opened { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public HttpMethod? Method { get; private set; }
        public string? Path { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Method = request.Method;
            Path = request.RequestUri!.AbsolutePath;
            Opened.TrySetResult();
            return send(cancellationToken);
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
