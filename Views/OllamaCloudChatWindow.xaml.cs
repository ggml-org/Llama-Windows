using System.Net.Http;
using System.Text;
using LlamaApp.Common;
using Microsoft.UI.Windowing;
using Windows.Graphics;

namespace LlamaApp.Views;

public sealed partial class OllamaCloudChatWindow : Window
{
    private readonly OllamaCloudClient _client;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly List<OllamaCloudClient.Message> _messages = [];
    private readonly StringBuilder _transcript = new();
    private bool _isSending;

    public OllamaCloudChatWindow(string apiKey, string? model)
    {
        InitializeComponent();
        Title = "Ollama Cloud";
        AppWindow.Resize(new SizeInt32(760, 620));
        ModelBox.Text = string.IsNullOrWhiteSpace(model) ? "gemma4:31b" : model;
        _client = new OllamaCloudClient(apiKey);
        Closed += (_, _) =>
        {
            _lifetime.Cancel();
            _client.Dispose();
            _lifetime.Dispose();
        };
    }

    private async void Send_Click(object sender, Microsoft.UI.Xaml.RoutedEventArgs e)
    {
        if (_isSending) return;
        var prompt = PromptBox.Text.Trim();
        var model = ModelBox.Text.Trim();
        if (prompt.Length == 0 || model.Length == 0) return;

        _isSending = true;
        SendButton.IsEnabled = false;
        PromptBox.IsEnabled = false;
        ModelBox.IsEnabled = false;
        StatusText.Text = "Connecting…";
        Settings.Current.OllamaCloudModel = model;
        Settings.Current.Save();

        _messages.Add(new OllamaCloudClient.Message("user", prompt));
        _transcript.Append("You: ").AppendLine(prompt).Append("Ollama: ");
        RenderTranscript();
        PromptBox.Text = "";

        var response = new StringBuilder();
        try
        {
            await foreach (var chunk in _client.StreamChatAsync(model, _messages, _lifetime.Token))
            {
                response.Append(chunk);
                _transcript.Append(chunk);
                RenderTranscript();
            }

            _messages.Add(new OllamaCloudClient.Message("assistant", response.ToString()));
            _transcript.AppendLine().AppendLine();
            StatusText.Text = "";
            RenderTranscript();
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Log.Warn(ex, "Ollama Cloud chat request failed");
            if (response.Length == 0)
                _messages.RemoveAt(_messages.Count - 1);
            else
                _messages.Add(new OllamaCloudClient.Message("assistant", response.ToString()));
            StatusText.Text = ex is HttpRequestException { StatusCode: { } status }
                ? $"Request failed ({(int)status} {status}). Check the API key, model name, or Ollama account."
                : "Couldn't complete the Ollama Cloud request. Check your connection and try again.";
            _transcript.AppendLine().AppendLine();
            RenderTranscript();
        }
        finally
        {
            _isSending = false;
            SendButton.IsEnabled = true;
            PromptBox.IsEnabled = true;
            ModelBox.IsEnabled = true;
        }
    }

    private void RenderTranscript()
    {
        TranscriptBox.Text = _transcript.ToString();
        TranscriptBox.SelectionStart = TranscriptBox.Text.Length;
    }
}
