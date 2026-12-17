# Llama

**Local LLMs, one click away — right from your Windows system tray.**

Llama is a Windows 11 tray app for running [llama.cpp](https://github.com/ggml-org/llama.cpp) models locally. It's a WinUI 3 port of [Llama for Mac](https://github.com/ggml-org/Llama-macOS).

<img width="1310" height="737" alt="Tray flyout showing available and recommended models" src="https://github.com/user-attachments/assets/6d726939-5c81-4702-a7a4-f28a14ce4876" />

## Install

Grab the latest `.msixbundle` (x64 + ARM64) from [**Releases**](https://github.com/ggml-org/Llama-Windows/releases) and double-click to install.

## Highlights

- **Lives in your tray** — a borderless, Mica-backed flyout anchored to the tray icon
- **Zero-setup llama.cpp** — uses your existing `llama.exe`, or downloads one for you
- **One-click models** — browse and download recommended models from the Hugging Face Hub
- **Memory-bounded multi-model serving** — models stay loaded while they fit, with a 1 GiB safety margin and least-recently-used eviction instead of a one-model cap
- **Model details** — click any model for a context-length picker with per-option memory estimates (read from the GGUF header), remembered per model, plus chat, copy-model-ID, curl-request, and Hugging Face actions
- **Standard storage** — models live in the Hugging Face cache, shared with `llama.cpp` and other tools
- **Spotlight-like overlay** — press `Alt+Space` from any app to chat with your loaded model
- **Ollama Cloud** — chat with hosted Ollama models directly from the tray app using an API key

## The overlay

`Alt+Space` from any app opens a borderless window with the WebUI for whichever model is loaded. It hides instead of closing, so re-summoning is instant and your conversation is still there.

<p align="center">
  <img src=".images/overlay_streaming.gif" alt="Streaming a response in the overlay" width="640">
</p>

## How it works

Llama manages a `llama serve` process and talks to it over its REST API. Your models stay in the standard Hugging Face cache (`%USERPROFILE%\.cache\huggingface\hub`), shared with `llama.cpp` and HF tooling. Settings and logs live under `%LOCALAPPDATA%\Llama`.

## Per-model overrides

Advanced llama.cpp options can be set per model in `%USERPROFILE%\.llama\models.user.ini`. Open an installed model's details and choose **Edit** beside Context length to add its section automatically, or open the file from **Settings → Llama → Model Overrides**. Only the keys you set are needed; Llama keeps its generated model paths and other defaults. Choose **Apply overrides** after editing; changes take effect the next time each model loads.

```ini
[ggml-org/gemma-4-E4B-it-GGUF:Q8_0]
ctx-size = 32768
temp = 0.7
top-p = 0.8
```

The generated `model-context-presets.ini` is rewritten by Llama, so keep custom changes in `models.user.ini`. If llama.cpp rejects an unknown option, Llama retries without the overrides and shows a warning until the file changes.

## Ollama Cloud

Add an Ollama API key in **Settings → Identity**, choose a model name from the [Ollama Cloud model library](https://ollama.com/search?c=cloud), then open the cloud-chat button in the tray flyout. The app sends requests directly to `https://ollama.com/api/chat`; it does not route cloud prompts through the local llama.cpp server. The API key is encrypted for your Windows account with DPAPI. Local models and the local chat flow are unchanged.

## Privacy

Llama sends no telemetry — no events, no analytics, no install id. Local inference stays on your device. When you use Ollama Cloud, your prompts and model requests are sent directly to Ollama and authenticated with your configured API key. Other outbound HTTP requests (model downloads, release-update checks, and calls to the local llama-server) carry the standard User-Agent header:

```
llama-win/0.12.0 (10.0.26100; x64)
```

— the app version, the Windows build, and the processor architecture.

## Building from source

You'll need the **.NET 10 SDK** on Windows (ARM64 or x64 host; the SDK cross-builds both).

The WinUI app is built per-platform — pass the matching `-p:Platform` alongside the `-r` runtime identifier:

```bash
dotnet build LlamaApp.csproj -c Release -r win-arm64 -p:Platform=ARM64
dotnet build LlamaApp.csproj -c Release -r win-x64   -p:Platform=x64
dotnet build LlamaApp.csproj -c Release -r win-x86   -p:Platform=x86

# run the unit tests (two test projects; see the ARM64 note below)
dotnet test LlamaApp.Tests/LlamaApp.Tests.csproj -c Release
dotnet test LlamaApp.LlamaCpp.Tests/LlamaApp.LlamaCpp.Tests.csproj -c Release

To get a runnable (unpackaged, loose-files) build, publish it. This is what
[`.github/workflows/publish.yml`](.github/workflows/publish.yml) produces:

```bash
dotnet publish LlamaApp.csproj -c Release -r win-arm64 -p:Platform=ARM64 \
    --self-contained true -p:PublishReadyToRun=false -p:PublishSingleFile=false \
    -o publish/win-arm64
```

The app runs unpackaged from that folder. Trim/R2R are off in the official
builds because the app relies on reflection-based JSON serialization and COM
`dynamic` interop, which the trimmer would strip (see the IL2026/IL2072
warnings if you enable `PublishTrimmed`).

**Testing on an ARM64 host:** `LlamaApp.Tests` references the WinUI app, which
the test project pins to x64 (`SetPlatform=Platform=x64`), so the app assembly
it loads is x64. On ARM64 Windows, run that suite under the x64 .NET runtime
(installed at `C:\Program Files\dotnet\x64`) with `--arch x64`:

```bash
dotnet test LlamaApp.Tests/LlamaApp.Tests.csproj -c Release --arch x64
```

`LlamaApp.LlamaCpp.Tests` is platform-agnostic and runs natively.

### Building the MSIX

The installed release is a signed `.msix`, produced by the CI
([`.github/workflows/_build.yml`](.github/workflows/_build.yml)) with Visual
Studio MSBuild and the `GenerateAppxPackage` target — `dotnet build` alone
does not pack the Appx. `dotnet publish` above is sufficient for local use.

---

Made with 🦙 for Windows 11 · Run models locally or connect directly to Ollama Cloud.
