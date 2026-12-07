# Llama

**Local LLMs, one click away — right from your Windows system tray.**

Llama runs [llama.cpp](https://github.com/ggml-org/llama.cpp) models locally on Windows 11. It's a WinUI 3 port of [Llama for Mac](https://github.com/ggml-org/Llama-macOS).

## Install

Download the latest signed `.msixbundle` from [Releases](https://github.com/ggml-org/Llama-Windows/releases) and double-click it to install. The bundle includes both x64 and ARM64.

## Run a model

1. Click the Llama tray icon to open its borderless, Mica-backed flyout. Llama uses a compatible `llama.exe` if it finds one, or downloads one for you.
2. Browse the recommended models, choose one, and click **Download** to get it from the Hugging Face Hub.
3. Open the installed model's details and choose **Chat with model**. Llama loads the model if needed and opens the local WebUI.

<img width="1310" height="737" alt="Tray flyout showing available and recommended models" src="https://github.com/user-attachments/assets/6d726939-5c81-4702-a7a4-f28a14ce4876" />

In the model details, **Context length · memory use** shows per-option estimates based on the model's file size and GGUF metadata. Llama remembers your choice per model. You can also copy the model ID, copy a `curl` command for the local API with **Build an API request**, or open the model's Hugging Face page.

## Chat from any app

Press **Alt+Space** while Llama is running to open a Spotlight-style overlay with the local WebUI. The borderless window hides rather than closes when dismissed, so you can bring it right back and pick up your chat.

<p align="center">
  <img src=".images/overlay_streaming.gif" alt="Streaming a response in the overlay" width="640" />
</p>

## Serving and storage

Llama manages a local `llama serve` process and talks to it through its REST API. By default, the server can keep multiple models loaded. It reserves 1 GiB of memory headroom and unloads the least recently used models when it needs room, rather than limiting you to one model at a time.

- **Models:** `%USERPROFILE%\.cache\huggingface\hub` by default, the standard Hugging Face cache shared with `llama.cpp` and other Hugging Face tools.
- **Settings and logs:** `%LOCALAPPDATA%\Llama`.

## Privacy

**Prompts and inference stay on your machine.** Llama sends no telemetry events, analytics, or install ID.

Llama uses the internet to fetch the model catalog, download models or llama.cpp, and check for releases. Its HTTP clients use a standard `User-Agent` header for online requests and calls to the local REST API. The header includes the app version, Windows build, and the machine's processor architecture. For example:

```text
llama-win/0.12.0 (10.0.26100; x64)
```

## Per-model overrides

Set advanced llama.cpp options in `%USERPROFILE%\.llama\models.user.ini`. In an installed model's details, choose **Edit** beside **Context length** to open the file with that model's section added for you. You can also open it from **Settings → Llama → Model Overrides → Open Override File**.

Set only the keys you want to change. Llama keeps the generated model paths and defaults for anything you leave out.

```ini
[ggml-org/gemma-4-E4B-it-GGUF:Q8_0]
ctx-size = 32768
temp = 0.7
top-p = 0.8
```

After saving, choose **Apply Overrides** under **Model Overrides**. Changes take effect the next time each model loads. Don't edit `model-context-presets.ini` directly; Llama regenerates it. If llama.cpp rejects an unknown option, Llama retries without the overrides and shows a warning until it reads a changed file.

## Build from source

Use the **.NET 10 SDK** on Windows. Either an x64 or an ARM64 host can build for both architectures. Run the commands below from the repository root.

### Build the app

Pass the WinUI platform that matches the runtime identifier:

```powershell
dotnet build LlamaApp.csproj -c Release -r win-arm64 -p:Platform=ARM64
dotnet build LlamaApp.csproj -c Release -r win-x64   -p:Platform=x64
dotnet build LlamaApp.csproj -c Release -r win-x86   -p:Platform=x86
```

### Run without installing

Publish a self-contained, unpackaged build. For example, to target ARM64:

```powershell
dotnet publish LlamaApp.csproj -c Release -r win-arm64 -p:Platform=ARM64 `
  --self-contained true -p:PublishReadyToRun=false -p:PublishSingleFile=false `
  -p:PublishTrimmed=false -o publish/win-arm64
```

Run `LlamaApp.exe` from `publish/win-arm64`. This example leaves trimming off. The on-demand [ZIP publish workflow](.github/workflows/publish.yml) enables trimming, while the MSIX build leaves it off. Both CI workflows disable ReadyToRun.

### Run the tests

```powershell
dotnet test LlamaApp.Tests/LlamaApp.Tests.csproj -c Release
dotnet test LlamaApp.LlamaCpp.Tests/LlamaApp.LlamaCpp.Tests.csproj -c Release
```

**On ARM64 Windows:** `LlamaApp.LlamaCpp.Tests` is platform-agnostic and runs natively. `LlamaApp.Tests` references the WinUI app and defaults to x64, so the test host must match the app build. For the default x64 build, install the x64 .NET runtime (normally under `C:\Program Files\dotnet\x64`) and run:

```powershell
dotnet test LlamaApp.Tests/LlamaApp.Tests.csproj -c Release --arch x64
```

The app test project also accepts `-p:Platform=ARM64` for a matching native ARM64 test host.

### Build the MSIX

The [MSIX build workflow](.github/workflows/_build.yml) uses Visual Studio MSBuild with `-p:GenerateAppxPackageOnBuild=true` to produce the per-architecture `.msix` files. The [release workflow](.github/workflows/release.yml) signs them and creates the signed `.msixbundle`. `dotnet build` alone doesn't create an MSIX; for local use, the unpackaged publish above is enough.

---

Made with 🦙 for Windows 11.
