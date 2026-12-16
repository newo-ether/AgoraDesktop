<div align="center">
  <img src="AgoraDesktop/Assets/agora.png" alt="Agora" width="96" />

  # Agora Desktop

  **A Windows client for [Agora](https://github.com/newo-ether/Agora) built with Avalonia and .NET 10.**

  [Getting started](#getting-started) · [Build from source](#build-from-source) · [Development](#development) · [简体中文](#简体中文)
</div>

Bring your own API key, switch models within a conversation, and keep your chat history on your PC. This is a development preview. Features and translations are still being aligned with Agora for Android.

![Agora Desktop in dark mode showing an example conversation about comparing models](docs/images/chat.png)

## Getting started

1. Open **Settings → Providers**. Choose a provider or configure a compatible endpoint, then enter your API key.
2. In **Settings → Models**, sync the model list or add a custom model. Enable the models you want to use.
3. Start a **New Chat** and pick a model in the composer. The subtitle shows an estimate of the context in use. You can queue another message while a reply is streaming.

Open **Tasks** in the sidebar to schedule a prompt. A running loop belongs to its conversation and appears above the composer. Keep Agora running for scheduled work. Launching the app again brings the existing window to the foreground.

### Data and privacy

- Conversations, attachments and settings live under `%LOCALAPPDATA%\AgoraDesktop`. Provider API keys are stored in Windows Credential Manager.
- Sending a message shares its request context with the selected provider. Review which tools and remote servers are enabled before sending sensitive information.
- Treat exported `.agora` archives as private. Use sample data when sharing screenshots, logs or bug reports.

## Build from source

Use Windows with the .NET 10 SDK and Python 3. Install FontTools and make sure the `fonttools` command is on your PATH. The first build generates static font weights from the bundled variable font.

```powershell
git clone https://github.com/newo-ether/AgoraDesktop.git
cd AgoraDesktop
python -m pip install fonttools
dotnet restore AgoraDesktop.slnx
dotnet build AgoraDesktop.slnx -c Release --no-restore
dotnet run --project AgoraDesktop/AgoraDesktop.csproj -c Release --no-build
```

For video frame extraction, put `ffmpeg` and `ffprobe` on PATH. PDF page rendering uses Poppler's `pdfinfo` and `pdftoppm`.

## Development

| Project | Responsibility |
| --- | --- |
| `AgoraDesktop` | Avalonia views, interaction, media playback and Windows integration |
| `Agora.Execution` | Conversation execution, tools, scheduling and provider configuration |
| `Agora.Providers` | Model APIs, request formats and response streaming |
| `Agora.Runtime` | Conversation state and lifecycle transitions |
| `Agora.Storage` | SQLite persistence, attachments and archive handling |
| `Agora.Runtime.Tests` | Runtime, provider, storage and integration tests |

Run the tests after building the solution.

```powershell
dotnet test Agora.Runtime.Tests/Agora.Runtime.Tests.csproj -c Release --no-build
```

The Windows credential integration test is opt-in. Set `AGORA_TEST_WINDOWS_VAULT=1` for the test process to exercise temporary credentials in an isolated namespace.

See [third-party notices](NOTICE.md) for asset sources and licenses. The screenshot uses a simulated conversation.

## 简体中文

Agora Desktop 是 [Agora 安卓版](https://github.com/newo-ether/Agora) 的 Windows 桌面客户端，目前处于预览阶段。可在同一会话中切换模型、排队发送消息、查看上下文用量，也可以从侧栏进入任务页。循环按会话运行，倒计时显示在输入框上方。

按上方[构建步骤](#build-from-source)启动后，在「设置 → 提供商」中填写 API 密钥，再到「模型」里同步并启用模型。回到聊天页，在输入框下方选择模型即可开始对话。

聊天记录、附件和设置保存在本机，提供商密钥由 Windows 凭据管理器保存。发送消息时，所选提供商会收到请求所需的上下文。分享问题截图或日志前，请移除密钥、私人对话和个人路径。
