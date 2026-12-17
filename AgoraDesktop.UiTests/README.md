# Desktop UI regression tests

Run on an interactive Windows desktop from the repository root. Use the same .NET SDK and font tools as the app build.

~~~powershell
dotnet run --project AgoraDesktop.UiTests/AgoraDesktop.UiTests.csproj -c Release
~~~

The executable opens one Avalonia window at a time. It uses a fresh temporary data directory, in-memory credentials and a synthetic streaming HTTP handler. GPT 6.3 Astra is a display fixture. No application data, provider account or network service is required.

The run checks composer motion, live thought text and scroll retention, group navigation, compact progress and settlement, welcome animation, built-in model labels, tool arguments and errors, and About accessibility. It exercises a wide light English window and a narrow dark simplified Chinese window. Button clicks use Avalonia routed events. The process exits with zero on success, one on failure, and two on unsupported hosts.

This executable is separate from the runtime xUnit suite because it needs a visible desktop and live layout frames.
