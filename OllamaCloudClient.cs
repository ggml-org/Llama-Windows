using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LlamaApp;

internal sealed class OllamaCloudClient : IDisposable
{
    private static readonly Uri ApiBaseAddress = new("https://ollama.com/api/");
    private readonly HttpClient _http;

    internal sealed record Message(
        [property: JsonPropertyName("role")] string Role,
        [property: JsonPropertyName("content")] string Content);

    internal OllamaCloudClient(string apiKey, HttpMessageHandler? handler = null)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new ArgumentException("An Ollama Cloud API key is required.", nameof(apiKey));

        _http = new HttpClient(handler ?? new SocketsHttpHandler())
        {
            BaseAddress = ApiBaseAddress,
            Timeout = Timeout.InfiniteTimeSpan,
        };
        _http.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", apiKey.Trim());
    }

    internal async IAsyncEnumerable<string> StreamChatAsync(
        string model,
        IReadOnlyList<Message> messages,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(model))
            throw new ArgumentException("A model name is required.", nameof(model));
        if (messages.Count == 0)
            throw new ArgumentException("At least one chat message is required.", nameof(messages));

        var body = JsonSerializer.Serialize(new
        {
            model = model.Trim(),
            messages,
            stream = true,
        });
        using var request = new HttpRequestMessage(HttpMethod.Post, "chat")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        using var response = await _http.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (response.StatusCode != HttpStatusCode.OK)
            throw new HttpRequestException(
                $"Ollama Cloud returned HTTP {(int)response.StatusCode} ({response.StatusCode}).",
                null,
                response.StatusCode);

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(stream);
        var finished = false;
        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(line)) continue;

            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (root.TryGetProperty("error", out _))
                throw new InvalidOperationException("Ollama Cloud reported an error while generating a response.");

            if (root.TryGetProperty("message", out var message) &&
                message.TryGetProperty("content", out var content) &&
                content.ValueKind == JsonValueKind.String &&
                content.GetString() is { Length: > 0 } chunk)
                yield return chunk;

            if (root.TryGetProperty("done", out var done) &&
                done.ValueKind == JsonValueKind.True)
            {
                finished = true;
                break;
            }
        }

        if (!finished)
            throw new IOException("Ollama Cloud ended the response before completing the chat.");
    }

    public void Dispose() => _http.Dispose();
}
