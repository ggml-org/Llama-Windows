using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Xunit;

namespace LlamaApp.Tests;

public sealed class OllamaCloudClientTests
{
    [Fact]
    public async Task StreamChatAsync_UsesBearerAuthAndYieldsNdjsonContent()
    {
        var handler = new CapturingHandler(
            HttpStatusCode.OK,
            "{\"message\":{\"role\":\"assistant\",\"content\":\"Hello\"},\"done\":false}\n" +
            "{\"message\":{\"role\":\"assistant\",\"content\":\" there\"},\"done\":true}\n");
        using var client = new OllamaCloudClient("cloud-secret", handler);
        var messages = new[] { new OllamaCloudClient.Message("user", "Hi") };
        var chunks = new List<string>();

        await foreach (var chunk in client.StreamChatAsync("gemma4:31b", messages, CancellationToken.None))
            chunks.Add(chunk);

        Assert.Equal(new[] { "Hello", " there" }, chunks);
        Assert.Equal(new Uri("https://ollama.com/api/chat"), handler.RequestUri);
        Assert.Equal("Bearer", handler.Authorization?.Scheme);
        Assert.Equal("cloud-secret", handler.Authorization?.Parameter);
        using var body = JsonDocument.Parse(handler.Body!);
        Assert.Equal("gemma4:31b", body.RootElement.GetProperty("model").GetString());
        Assert.True(body.RootElement.GetProperty("stream").GetBoolean());
        Assert.Equal("user", body.RootElement.GetProperty("messages")[0].GetProperty("role").GetString());
        Assert.Equal("Hi", body.RootElement.GetProperty("messages")[0].GetProperty("content").GetString());
    }

    [Fact]
    public async Task StreamChatAsync_ReportsHttpStatusWithoutReadingResponseBody()
    {
        var handler = new CapturingHandler(HttpStatusCode.Unauthorized, "response body must not be surfaced");
        using var client = new OllamaCloudClient("cloud-secret", handler);

        var exception = await Assert.ThrowsAsync<HttpRequestException>(async () =>
        {
            await foreach (var _ in client.StreamChatAsync(
                               "gemma4:31b",
                               [new OllamaCloudClient.Message("user", "Hi")],
                               CancellationToken.None))
            {
            }
        });

        Assert.Equal(HttpStatusCode.Unauthorized, exception.StatusCode);
        Assert.DoesNotContain("cloud-secret", exception.Message);
        Assert.DoesNotContain("response body", exception.Message);
    }

    private sealed class CapturingHandler(HttpStatusCode status, string responseBody) : HttpMessageHandler
    {
        public Uri? RequestUri { get; private set; }
        public AuthenticationHeaderValue? Authorization { get; private set; }
        public string? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestUri = request.RequestUri;
            Authorization = request.Headers.Authorization;
            Body = await request.Content!.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(status)
            {
                Content = new StringContent(responseBody),
            };
        }
    }
}
