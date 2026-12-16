# Building from source

Use the **.NET 10 SDK** on Windows. Either an x64 or an ARM64 host can build for both architectures. Run the commands below from the repository root.

## Build the app

Pass the WinUI platform that matches the runtime identifier:

```powershell
dotnet build LlamaApp.csproj -c Release -r win-arm64 -p:Platform=ARM64
dotnet build LlamaApp.csproj -c Release -r win-x64   -p:Platform=x64
dotnet build LlamaApp.csproj -c Release -r win-x86   -p:Platform=x86
```

## Run without installing

Publish a self-contained, unpackaged build. For example, to target ARM64:

```powershell
dotnet publish LlamaApp.csproj -c Release -r win-arm64 -p:Platform=ARM64 `
  --self-contained true -p:PublishReadyToRun=false -p:PublishSingleFile=false `
  -p:PublishTrimmed=false -o publish/win-arm64
```

Run `LlamaApp.exe` from `publish/win-arm64`. This example leaves trimming off. The on-demand [ZIP publish workflow](../.github/workflows/publish.yml) enables trimming, while the MSIX build leaves it off. Both CI workflows disable ReadyToRun.

## Run the tests

```powershell
dotnet test LlamaApp.Tests/LlamaApp.Tests.csproj -c Release
dotnet test LlamaApp.LlamaCpp.Tests/LlamaApp.LlamaCpp.Tests.csproj -c Release
```

**On ARM64 Windows:** `LlamaApp.LlamaCpp.Tests` is platform-agnostic and runs natively. `LlamaApp.Tests` references the WinUI app and defaults to x64, so the test host must match the app build. For the default x64 build, install the x64 .NET runtime (normally under `C:\Program Files\dotnet\x64`) and run:

```powershell
dotnet test LlamaApp.Tests/LlamaApp.Tests.csproj -c Release --arch x64
```

The app test project also accepts `-p:Platform=ARM64` for a matching native ARM64 test host.

## Build the MSIX

The [MSIX build workflow](../.github/workflows/_build.yml) uses Visual Studio MSBuild with `-p:GenerateAppxPackageOnBuild=true` to produce the per-architecture `.msix` files. The [release workflow](../.github/workflows/release.yml) signs them and creates the signed `.msixbundle`. `dotnet build` alone doesn't create an MSIX; for local use, the unpackaged publish above is enough.
