<div align="center">
  <img src="AgoraDesktop/Assets/agora.png" alt="Agora" width="96" />

# Agora Desktop

**Continue a chat between your desktop and Android. Give one AI agent shell access to multiple machines.**

[**Download for Windows and Linux**](https://github.com/newo-ether/AgoraDesktop/releases/latest) · [Choose a package](#getting-started) · [Cross-device sync](#cross-device-sync) · [Multi-device shell access](#multi-device-shell-access) · [Build from source](#build-from-source) · [Agora for Android](https://github.com/newo-ether/Agora)

[![Support Agora Desktop on Afdian](https://img.shields.io/badge/Support_Agora_Desktop-Afdian-7651D4?style=for-the-badge)](https://afdian.com/a/newoether)

</div>

![Agora Desktop in dark mode showing an example conversation about comparing models](docs/images/chat.png)

Agora Desktop is an open-source AI client for Windows and Linux. Your conversations live on your PC. Use your own provider or model server, with or without a phone.

| What you want to do | Where to start |
| --- | --- |
| Pick up a chat from your phone on your PC, including its branches, files and tool history. Switch models and keep going. | [Cross-device sync](#cross-device-sync) |
| Ask one agent to run tests on your PC, compare the output with a Linux build host and copy a report to your file server. | [Multi-device shell access](#multi-device-shell-access) |
| Let an agent operate Android apps on a separate screen with Shizuku. Requires the F-Droid or GitHub build. | [Phone Use on Android](https://github.com/newo-ether/Agora#phone-use) |
| Continue a native Agora Desktop or coding agent session from Android. | [Remote](#remote) |

[Conversations](#conversations-and-context) · [Agent tools](#agent-tools) · [Voice and media](#voice-and-media) · [Browser access](#browser-access) · [Data and privacy](#data-and-privacy)

**Device Sync keeps a copy on each device.** To control a conversation running on this computer instead, use **Remote**.

## Remote

1. Open **Settings → Remote** on the computer. Choose **Install Filo** to download the [Filo](https://github.com/newo-ether/filo) version pinned by this Desktop build from GitHub. After verification, select **Agora Desktop** and any other clients you use, then confirm. You can change the selection, check for updates or stop the service here.
2. Choose **Pair Device** or use `filo pair --qr` in a private terminal with a compatible Filo installation. Pair the phone in **Remote** on Android. Keep the pairing code private. A paired phone can send messages and approve tools with the permissions of the original session.
3. Start your client as usual. Open the computer in Remote and select the client and session. Keep a CLI session open to control it.

For Agora Desktop, you can choose a model and a saved system prompt before the first message, see the estimated context, switch branches and regenerate replies. For other clients, available controls depend on the native session. You can also [install Filo directly](https://github.com/newo-ether/filo#readme) on a computer without Agora Desktop.

For IP / URL, use a reachable service on your LAN, an existing network or the internet. With Tailcat enabled at both ends, devices can connect across networks without a public IP or port forwarding. Tailcat tries a direct connection and uses an encrypted relay when needed. Keep the address and QR secret. Hiding a code does not revoke credentials.

The pinned first-install release v0.6.2 supports IP. Tailcat and terminal QR require a newer compatible Filo build. Install or update only from a verified source, then enable the intended connection method.

## Cross-device sync

Pair **one Windows or Linux PC and one [Android phone](https://github.com/newo-ether/Agora/releases/latest)** using IP / Domain or Tailcat. The devices exchange selected data with end-to-end encryption. If you continue a chat offline on both devices, you can switch between the replies as branches after reconnecting.

1. Open **Settings → Device Sync** on each device. Choose **Pair Device** on your PC. Scan the QR code on Android or paste the invitation.
2. Compare the verification codes. Approve only if every group matches.
3. Choose **Sync Chat** on a conversation. **Sync New Chats** starts off on each device. Enabling it includes future ordinary chats created there and leaves existing chats alone.

For IP / Domain, bind a local IP and set the phone target separately if needed. TCP defaults to port 39453. Use `[2001:db8::1]:39453` or `sync.example:39453` for a custom target. HTTP URLs and paths are unsupported.

After changing networks, open **Change Connection** on the paired PC with sync enabled. Scan the new code under **Change Connection** on Android and choose **Verify and Save**. You can also type the reachable TCP target for an existing listener. This works even if the old connection has failed. Cancel to keep the old address. Keep the original pairing.

Keep Desktop running and Agora in the foreground on Android for transfers. If the apps report incompatible sync protocols, update both before trying to pair again.

| Scope | What crosses devices |
| --- | --- |
| **Shared conversation** | Branches, tool history, eligible attachments, Compact summaries, Goals, Todos and the conversation's subagents. Sharing the parent includes its child conversations. |
| **Libraries** | System Prompts, Skills, Saved Memories and Active Memory each need separate approval on both devices. Review conflicting versions in **Device Sync → Libraries**. |
| **Local setup** | Configure credentials, model connections and tool permissions independently. Receiving a transcript does not run its commands or transfer control of a running agent. |

**Library sharing applies beyond shared chats.** An enabled category includes existing entries, future edits and confirmed deletions. A tool running in a private chat can change a shared library. Changes to Active Memory or a selected prompt can affect future model requests on the other device.

**Move to Trash** moves a shared chat to Trash on both devices for 30 days. Deleting a single message or branch bypasses Trash. Choose **Save a Local Copy** for an independent copy, or **Remove from This Device** to leave the other device's history in place.

## Multi-device shell access

Open **Settings → Shell**. Give each machine a distinct name and review its confirmation policy. A model with tool support can choose a different machine for each step of a request.

> Run the failing test on `Local Windows`. Check the same test on `Linux Builder` at the same commit. Save the two logs on `File Server` and explain where the results diverge.

For this example, enable Local Shell and add both remote machines as Conch hosts. The agent can run the test commands and transfer the logs in the same conversation. No phone pairing is needed.

| Target | What it can do |
| --- | --- |
| **Local Windows** | Turn on **Enable Local Shell** to run PowerShell and access files as the current Windows user. This is off by default. Commands run on your PC with your account's permissions. |
| **Local Linux** | Turn on **Enable Local Shell** to run Bash and access files with your desktop account. This is off by default. |
| **[Conch](https://github.com/newo-ether/conch)** | Run commands and manage jobs on other computers. Search and edit remote files, inspect images and transfer results back to this PC or another Conch host. |
| **SSH** | Connect with a password or private key. Run commands and use SFTP for file operations. Verify the server's host key. Durable jobs and `file_transfer` are unavailable over SSH. |

**Long jobs.** On the local shell and Conch, a foreground wait can expire while the command keeps running. Ask for the existing job's output, wait longer or stop it by ID. Keep Desktop running for local jobs.

**File tools.** Search by filename or content, read sections of a file, apply exact replacements or inspect an image. The `file_transfer` tool copies one file up to **1 GiB** between or within local and Conch targets. It retains the source and verifies SHA-256. The model receives a transfer receipt without the file bytes.

## Getting started

**Windows.** Download a [Windows x64 release](https://github.com/newo-ether/AgoraDesktop/releases/latest). Choose an installation folder in **Setup.exe**, or extract the entire **ZIP** or **7z** archive and run `AgoraDesktop.exe`. All three packages include the .NET runtime. The packages are unsigned. Compare your download's SHA-256 with `SHA256SUMS.txt` on the release page before opening it.

**Linux.** [Download a release](https://github.com/newo-ether/AgoraDesktop/releases/latest) for x64 (x86_64 or amd64) or ARM64 (aarch64). Check the matching `SHA256SUMS-linux-*.txt`. Run `sh ./AgoraDesktop-*-Setup.run` as your desktop user to choose an installation folder. You can also use a portable archive or [the package for your distribution](#package-linux-x64-or-arm64). Sign in to a graphical session with an unlocked Secret Service keyring.

1. Open **Settings → Providers**. Enter an API key, sign in to an account or configure a compatible server.
2. Open **Settings → Models**. Sync the model list or add a custom model, then enable the ones you want to use.
3. Start a **New Chat** and pick a model in the composer. You can send your first message without pairing a phone or granting shell access.

| Connection | Options |
| --- | --- |
| Built-in providers | OpenAI, Anthropic, Google Gemini, DeepSeek, Qwen (DashScope), Groq, OpenRouter and OpenCode Go |
| Account sign-in | ChatGPT, DeepSeek and OpenCode |
| Custom endpoints | OpenAI-compatible, Anthropic or Google protocols. The runtime supports both OpenAI Chat Completions and Responses. |
| Self-hosted models | Point Agora at Ollama or another compatible endpoint on this PC or your network. Desktop does not load GGUF files itself. [Agora for Android](https://github.com/newo-ether/Agora#getting-started) includes its own llama.cpp runtime. |

Keep multiple keys for a provider, choose the active key and give models shorter names. Adjust generation and reasoning controls where supported. Set separate models for title generation, context summaries, image transcription and image generation.

## Conversations and context

- **Branch or fork.** Edit a previous message or regenerate a reply without losing the other path. Fork a new conversation at a particular turn to work on a separate copy.
- **Keep writing.** Queue follow-ups while an answer streams. Search the current thread or find conversations in the sidebar. Pin frequently used chats to the top of the sidebar.
- **Manage long chats.** The composer estimates context usage. Choose a token budget and run Compact manually or automatically. Choose a summary model and prompt, and keep recent messages verbatim. You can still read the original turns.
- **Set up your workspace.** Edit system prompts with variable chips or plain text. Customize colors, fonts, motion, language, notifications and the presentation of reasoning and tool calls.

## Agent tools

A tool-capable model can work through several steps in one conversation. Inspect its calls and results, answer questions or stop a run. Use the conversation's tool controls to narrow access for a particular task.

| Capability | How it works |
| --- | --- |
| **Plan and interaction** | Give a conversation a Goal and a Todo list that persist across branches. The model can ask you a question, wait for a decision or continue while you respond. |
| **Subagents** | Delegate work to isolated conversations. Choose eligible models and concurrency limits. Inspect a child conversation, send follow-ups, collect results or stop the agent. |
| **Memory and Skills** | Keep recurring context in Active Memory. Store detailed notes as named memories and reusable instructions as Markdown skills. With access enabled, the model can read relevant entries on demand. |
| **Conversation search** | Search history by keyword. Choose whether the model can search and read past conversations, how many hits to return and how much surrounding text to include. |
| **Web research** | Search with DuckDuckGo, Brave, Kagi, Serper, Tavily, Exa or SearXNG. Fetch page text and open source citations in replies. |
| **MCP servers** | Connect Streamable HTTP or legacy SSE endpoints, or start a trusted local **stdio** server. Choose which tools to expose. The model can discover tools on demand. Supply session-only environment values again after reopening. |
| **Tasks** | Save a prompt with a model and system prompt. Run it manually, once or on a recurring schedule, including custom cron expressions. Check run history from **Tasks** in the sidebar. |
| **Loops** | Ask the same conversation to continue at intervals, with an optional follow-up prompt and a cycle limit. A running Loop appears above the composer. |

**Keep the app running for scheduled work.** Closing the window hides Agora in the system tray. Use the tray menu to reopen it, start a chat or exit. Launching Agora again brings the existing window forward.

## Voice and media

**Voice Chat** uses separate speech recognition and read-aloud settings. Choose the platform voice tools or a remote provider, then enable both directions for a call. You can interrupt a spoken reply or share a camera or screen frame with a voice turn. Use dictation or playback independently if you prefer.

**Files and images.** Drop files into the chat or paste an image from the clipboard. Render selected PDF pages or sample video frames. Configure image transcription for text-only chat models. Generate and edit images with compatible OpenAI or Gemini endpoints, including reference images from the local computer or Conch.

**Rich replies.** Read Markdown, code, LaTeX and citations alongside inline media. Open interactive HTML previews in chat. Windows uses Microsoft Edge WebView2. On Linux, HTML previews use WebKitGTK and screen sharing uses the desktop portal on Wayland. Video frame extraction needs `ffmpeg` and `ffprobe`. PDF rendering needs Poppler's `pdfinfo` and `pdftoppm`.

## Browser access

Enable **Settings → WebUI** to use this PC's running Agora instance from a browser. Set a password, use HTTPS and compare the certificate fingerprint before signing in. A signed-in browser can read conversations and submit requests. Keep the service on a trusted network.

The [bundled WebUI](Agora.Execution/WebUi/README.md) uses the desktop runtime. It needs no device pairing and does not create a separate synchronized library.

## Data and privacy

- **Local storage.** On Windows, conversations, attachments and settings live under `%LOCALAPPDATA%\AgoraDesktop` and provider keys use Credential Manager. Linux uses `$XDG_DATA_HOME/AgoraDesktop` (normally `~/.local/share/AgoraDesktop`) and Secret Service. This applies to portable builds too. **Usage** keeps local request and token totals in 15-minute intervals, even after a chat is deleted.
- **Network access.** The selected provider receives the request context, which can include attachments, memories and tool results. Remote tools and speech services receive the inputs they process. Review HTTP or SOCKS proxy bypass rules for local services. Configure an API key for Conch application-layer encryption. Without a key, use HTTPS to protect plain JSON in transit.
- **Portability.** In **Settings → Data Control**, export selected categories to a `.agora` archive or schedule backups. Preview ChatGPT and Claude exports before merging them. Keep the originals for unsupported attachments and treat backups as private.
- **Diagnostics.** You can check for updates from About. After a crash, Agora keeps a pending report locally for you to review before deciding whether to submit it. Use sample data in public bug reports.

## Build from source

Install the .NET 10 SDK on Windows or Linux. On Linux, install the [native build dependencies](development/linux-desktop.md#build) first. Framework-dependent builds also require the ASP.NET Core 10 runtime for the WebUI server. The SDK includes this runtime.

```powershell
git clone https://github.com/newo-ether/AgoraDesktop.git
cd AgoraDesktop
dotnet restore AgoraDesktop.slnx
dotnet build AgoraDesktop.slnx -c Release --no-restore
dotnet run --project AgoraDesktop/AgoraDesktop.csproj -c Release --no-build
```

### Package Windows x64

Use Windows PowerShell 5.1 or PowerShell 7, the .NET 10 SDK, NSIS 3 and 7-Zip. Run this from the repository root.

```powershell
.\build.ps1
```

The script looks for `makensis.exe` and `7z.exe` on `PATH` and in standard Program Files directories. For portable tools, pass `-MakeNsis` and `-SevenZip` with executable paths. Alternatively, put the original `nsis-3.13.zip` in `artifacts/tools/`. The script verifies the archive checksum before use.

Each run builds in Release mode, runs the runtime tests and publishes a self-contained app using the version in `AgoraDesktop/AgoraDesktop.csproj`. Use `-SkipTests` for a local packaging check. The script extracts all three packages and compares each file with the staged app by SHA-256. Installation and upload are separate steps. Windows and Linux packages omit the Filo binary. Installing Desktop or opening Remote does not download Filo. Installing or checking for updates to Filo requires an internet connection. Existing installations and pairing settings remain in place.

The final `Packages:` line points to a fresh directory under `artifacts/` containing the installer, ZIP, 7z and `SHA256SUMS.txt`. Launching from Explorer keeps the result open until you press Enter. From a terminal, use `.\build.ps1 -PauseOnSuccess` for the same behavior. CI and redirected runs finish without prompting.

### Package Linux x64 or ARM64

Run this on a Linux x64 build host with the [packaging tools](development/linux-desktop.md#build) installed. Choose a fresh output directory for each build.

```sh
sh build-linux.sh "$PWD/artifacts/my-linux-x64" --rid linux-x64
cd artifacts/my-linux-x64
sha256sum -c SHA256SUMS-linux-x64.txt
```

For ARM64 use `linux-arm64` and matching native helpers. Limit the output with `--targets`, for example `--targets setup deb`.

| Choose | When to use it |
| --- | --- |
| `-Setup.run` | Install for your user, choose a directory and register the launcher. Run `sh ./AgoraDesktop-*-Setup.run` as your desktop user. |
| `.deb` | Debian or Ubuntu, managed by APT |
| `.rpm` | Fedora, managed by DNF |
| `.pkg.tar.zst` | Arch Linux, managed by pacman |
| `.tar.gz` | Extract the whole directory and start `AgoraDesktop` without registering a launcher. |

See [Linux setup, native features and verification](development/linux-desktop.md) for runtime dependencies, tested systems, updates and removal.

## Development

| Project | Responsibility |
| --- | --- |
| [AgoraDesktop](AgoraDesktop/) | Avalonia views, media playback, window and tray integration |
| [Agora.Execution](Agora.Execution/) | Conversation execution, tools, scheduling, WebUI and provider configuration |
| [Agora.Providers](Agora.Providers/) | Model APIs, request formats and response streaming |
| [Agora.Runtime](Agora.Runtime/) | Conversation state and lifecycle transitions |
| [Agora.Storage](Agora.Storage/) | SQLite persistence, attachments and archive handling |
| [Agora.Runtime.Tests](Agora.Runtime.Tests/) | Runtime, provider, storage and integration tests |
| [AgoraDesktop.UiTests](AgoraDesktop.UiTests/) | Desktop UI and interaction tests |

Start with [architecture](ARCHITECTURE.md) and [the development guide](development/README.md) for ownership and [the library sync implementation notes](development/sync-library-implementation.md) for cross-device behavior. The desktop project groups `MainWindow` partials by feature under `Shell/`, `Chat/`, `Settings/` and `Tasks/`. Shared controls live in `Controls/`.

Run the tests after building the solution. The UI suite requires an interactive desktop. On Linux, use a graphical session with X11 or XWayland and the [media dependencies](development/linux-desktop.md#runtime).

```powershell
dotnet test Agora.Runtime.Tests/Agora.Runtime.Tests.csproj -c Release --no-build
dotnet run --project AgoraDesktop.UiTests/AgoraDesktop.UiTests.csproj -c Release --no-build
```

The Windows credential integration test is opt-in. Set `AGORA_TEST_WINDOWS_VAULT=1` for the test process to exercise temporary credentials in an isolated namespace.

## Support

**[Support Agora Desktop on Afdian](https://afdian.com/a/newoether)** to help fund development for Windows and Linux.

## License

Licensed under the [GNU General Public License v3.0](LICENSE). See [third-party notices](NOTICE.md) for asset sources and licenses. The screenshot uses a simulated conversation.
