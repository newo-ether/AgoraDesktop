<div align="center">
  <img src="AgoraDesktop/Assets/agora.png" alt="Agora" width="96" />

  # Agora Desktop

  **A Windows client for [Agora](https://github.com/newo-ether/Agora) built with Avalonia and .NET 10.**

  [**Download for Windows x64**](https://github.com/newo-ether/AgoraDesktop/releases/latest) · [Getting started](#getting-started) · [Device Sync](#device-sync) · [Build from source](#build-from-source)
</div>

Bring your own API key, switch models within a conversation, and keep your chat history on your PC. Pair with [Agora for Android](https://github.com/newo-ether/Agora) to continue selected conversations on either device.

![Agora Desktop in dark mode showing an example conversation about comparing models](docs/images/chat.png)

## Getting started

Download the [Windows x64 ZIP](https://github.com/newo-ether/AgoraDesktop/releases/latest), extract the whole folder and open `AgoraDesktop.exe`. The smaller 7z archive contains the same files. Both include the .NET runtime. The first release is unsigned. Check the archive against `SHA256SUMS.txt` on the release page before opening it.

1. Open **Settings → Providers**. Choose a provider or configure a compatible endpoint, then enter your API key.
2. In **Settings → Models**, sync the model list or add a custom model. Enable the models you want to use.
3. Start a **New Chat** and pick a model in the composer. The subtitle shows an estimate of the context in use. You can queue another message while a reply is streaming.

Open **Tasks** in the sidebar to schedule a prompt. A running loop belongs to its conversation and appears above the composer. Keep Agora running for scheduled work. Launching the app again brings the existing window to the foreground.

### Device Sync

Use Windows 11 and [Agora for Android](https://github.com/newo-ether/Agora/releases/latest). Keep both apps open on the same private network during setup.

**Update both devices together.** This build uses sync protocol v3. Agora for Android 2.3.8 and Agora Desktop 1.0.0 use v2 and can still sync with each other. If you update only one device, sync pauses until both apps support v3. Keep your existing pairing.

1. Open **Settings → Device Sync** on both devices. Choose **Pair Device** on Windows and scan the QR code on Android.
2. Compare the codes on both screens. Approve only if every group matches.
3. Open a chat and choose **Sync Chat** from its menu. To include future chats automatically, turn on **Sync New Chats** on each device where you want that behavior. It starts off and leaves existing chats alone.

One PC and one phone exchange selected conversations directly with end-to-end encryption. Branches, tool history and attachments travel with the chat. Configure provider credentials separately on each device. For changes to transfer, keep the PC running and Agora open in the foreground on Android.

**Move to Trash** affects both devices for a shared chat. You can restore it for 30 days. Use **Save a Local Copy** for an independent copy or **Remove from This Device** to keep the other device's history. Deleting individual messages or branches bypasses Trash.

### Optional services

- **Voice** supports Windows speech services and cloud speech providers. Voice input and read-aloud are configured separately. Enable both for voice chat.
- **Proxy** routes outgoing requests through an HTTP or SOCKS proxy. Check the bypass rules before using it with local services.
- **WebUI** serves the browser interface bundled from [Agora](Agora.Execution/WebUi/README.md). Set a password and enable it only on a trusted network. Use HTTPS and compare the certificate fingerprint in Settings before signing in. A signed-in browser can read chats and submit requests.
- **Usage** stores local request and token totals in 15-minute intervals. It counts new requests and keeps the statistics when you delete a conversation.
- **Data Control** previews ChatGPT and Claude conversation exports before merging them. External imports focus on text and conversation branches. Keep the original files for unsupported attachments.

### Data and privacy

- Conversations, attachments and settings live under `%LOCALAPPDATA%\AgoraDesktop`. Provider API keys are stored in Windows Credential Manager.
- Sending a message shares its request context with the selected provider. Review which tools and remote servers are enabled before sending sensitive information.
- Treat exported `.agora` archives as private. Use sample data when sharing screenshots, logs or bug reports.

## Build from source

Use Windows with the .NET 10 SDK. Framework-dependent builds also require the ASP.NET Core 10 runtime for the optional WebUI server. The SDK includes this runtime.

```powershell
git clone https://github.com/newo-ether/AgoraDesktop.git
cd AgoraDesktop
dotnet restore AgoraDesktop.slnx
dotnet build AgoraDesktop.slnx -c Release --no-restore
dotnet run --project AgoraDesktop/AgoraDesktop.csproj -c Release --no-build
```

For video frame extraction, put `ffmpeg` and `ffprobe` on PATH. PDF page rendering uses Poppler's `pdfinfo` and `pdftoppm`.

### Package Windows x64

Use Windows PowerShell 5.1 or PowerShell 7, the .NET 10 SDK, NSIS 3 and
7-Zip on Windows. Run this from the repository root.

```powershell
.\build.ps1
```

The script looks for `makensis.exe` and `7z.exe` on PATH and in their standard
Program Files directories. For portable tools, pass `-MakeNsis` and `-SevenZip`
with the executable paths. Alternatively, put the original `nsis-3.13.zip`
in `artifacts/tools/`. The script verifies the archive checksum before use.

Each run builds the current working tree in Release mode, runs the runtime
tests, and publishes a self-contained app using the version in
`AgoraDesktop/AgoraDesktop.csproj`. Use `-SkipTests` for a local packaging
check. The script extracts all three packages and compares each file with
the staged app by SHA-256. The output directory printed at the end contains
the unsigned installer, ZIP, 7z and `SHA256SUMS.txt`. Each run gets a fresh
directory under `artifacts/`. Installation and upload are separate steps.

The final `Packages:` line gives the output path after verification. Launching
the script from Explorer keeps the successful result open until you press Enter.
From an existing terminal, use `.\build.ps1 -PauseOnSuccess` to request the
same pause. CI and redirected runs finish without prompting.

## Development

| Project | Responsibility |
| --- | --- |
| `AgoraDesktop` | Avalonia views, interaction, media playback and Windows integration |
| `Agora.Execution` | Conversation execution, tools, scheduling and provider configuration |
| `Agora.Providers` | Model APIs, request formats and response streaming |
| `Agora.Runtime` | Conversation state and lifecycle transitions |
| `Agora.Storage` | SQLite persistence, attachments and archive handling |
| `Agora.Runtime.Tests` | Runtime, provider, storage and integration tests |

### Source layout

The desktop project groups views and their `MainWindow` partials by feature. Start in
`Shell/` for window and tray behavior, `Chat/` for conversations, `Settings/` for
preferences, or `Tasks/` for the scheduler. Chat has separate folders for navigation,
messages, the composer and interactions. Reusable controls and motion live under
`Controls/`. Styles, theme resources, Markdown rendering and media playback have
their own folders.

`Agora.Execution/Conversations/` coordinates the conversation lifecycle with
`Agora.Runtime`. The execution project separates generation, tools, automation,
provider configuration, prompts and archives. Wire formats live in the protocol
folders under `Agora.Providers/`. Database operations and archive codecs live in
`Agora.Storage/Sqlite/` and `Agora.Storage/Archives/`.

Tests are grouped by feature under `Agora.Runtime.Tests/`. Shared test servers,
synthetic media and temporary storage helpers live in `Fixtures/`.

Run the tests after building the solution.

```powershell
dotnet test Agora.Runtime.Tests/Agora.Runtime.Tests.csproj -c Release --no-build
```

The Windows credential integration test is opt-in. Set `AGORA_TEST_WINDOWS_VAULT=1` for the test process to exercise temporary credentials in an isolated namespace.

## License

Licensed under the [GNU General Public License v3.0](LICENSE). See [third-party notices](NOTICE.md) for asset sources and licenses. The screenshot uses a simulated conversation.
