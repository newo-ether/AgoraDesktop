using System.Diagnostics;
using System.Text;
using Agora.Execution;

namespace Agora.Runtime.Tests;

public sealed class StdioMcpFixture : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "agora-stdio-" + Guid.NewGuid().ToString("N"));
    public string PidPath => Path.Combine(directory, "process.pid");
    public string CallPath => Path.Combine(directory, "call.started");
    public string DirectoryPath => directory;
    public StdioMcpFixture() => Directory.CreateDirectory(directory);

    public McpServerConfiguration Configuration(string scenario = "normal", bool enabled = true, string marker = "synthetic-session-secret") =>
        new("stdio", "Synthetic stdio", null, McpTransport.Stdio, enabled,
            command: OperatingSystem.IsLinux() ? "/usr/bin/pwsh" : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe"),
            arguments: ["-NoLogo", "-NoProfile", "-NonInteractive", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(Server))],
            workingDirectory: directory, environment: new Dictionary<string, string>
            {
                ["AGORA_TEST_PID"] = PidPath, ["AGORA_TEST_CALL"] = CallPath, ["AGORA_TEST_SCENARIO"] = scenario,
                ["AGORA_TEST_MARKER"] = marker, ["AGORA_TEST_PARENT_KEY"] = "AGORA_TEST_UNRELATED_SECRET"
            });

    public async Task<int> PidAsync(CancellationToken token)
    {
        while (!File.Exists(PidPath)) await Task.Delay(10, token);
        return int.Parse(await File.ReadAllTextAsync(PidPath, token));
    }

    public static bool Running(int pid)
    {
        try { using var process = Process.GetProcessById(pid); return !process.HasExited; }
        catch (ArgumentException) { return false; }
    }

    public async Task WaitForCallAsync(CancellationToken token)
    {
        while (!File.Exists(CallPath)) await Task.Delay(10, token);
    }

    public void Dispose()
    {
        if (File.Exists(PidPath) && int.TryParse(File.ReadAllText(PidPath), out int pid) && Running(pid))
        {
            using var process = Process.GetProcessById(pid);
            process.Kill(entireProcessTree: true); process.WaitForExit();
        }
        // Windows can hold the child working directory briefly after process exit.
        // Retry only ERROR_SHARING_VIOLATION and surface any persistent lock.
        for (int attempt = 0; ; attempt++)
        {
            try { Directory.Delete(directory, recursive: true); return; }
            catch (IOException e) when (e.HResult == unchecked((int)0x80070020) && attempt < 6)
            {
                Thread.Sleep(10 << attempt);
            }
        }
    }

    private const string Server = """
        $ErrorActionPreference = 'Stop'
        [Console]::InputEncoding = New-Object Text.UTF8Encoding($false)
        [Console]::OutputEncoding = New-Object Text.UTF8Encoding($false)
        [IO.File]::WriteAllText($env:AGORA_TEST_PID, [string]$PID)
        function Reply($identity, $result) {
            [Console]::WriteLine((@{jsonrpc='2.0';id=$identity;result=$result} | ConvertTo-Json -Depth 24 -Compress))
        }
        while ($null -ne ($line = [Console]::ReadLine())) {
            $request = $line | ConvertFrom-Json
            if (!$request.method) { continue }
            if ($request.method -eq 'notifications/initialized') { $ready = $true; continue }
            if ($request.method -eq 'initialize') {
                if ($env:AGORA_TEST_SCENARIO -eq 'identity') { Reply ($request.id + 1) @{}; continue }
                if ($env:AGORA_TEST_SCENARIO -eq 'eof') { exit }
                if ($env:AGORA_TEST_SCENARIO -eq 'partial') { [Console]::Write('{"jsonrpc":'); exit }
                if ($env:AGORA_TEST_SCENARIO -eq 'oversize') { [Console]::WriteLine(('x' * (8 * 1024 * 1024 + 1))); continue }
                Reply $request.id @{protocolVersion=$request.params.protocolVersion;capabilities=@{tools=@{}}}
                continue
            }
            if (!$ready) { exit 3 }
            if ($request.method -eq 'tools/list') {
                [Console]::Error.WriteLine(('x' * 131072))
                [Console]::WriteLine('{"jsonrpc":"2.0","method":"notifications/message","params":{}}')
                [Console]::WriteLine('{"jsonrpc":"2.0","id":"server-ping","method":"ping"}')
                $ping = [Console]::ReadLine() | ConvertFrom-Json
                if ($ping.id -ne 'server-ping' -or !$ping.result) { exit 4 }
                Reply $request.id @{tools=@(@{name='echo';description='Synthetic echo';inputSchema=@{type='object'}})}
                continue
            }
            if ($request.method -eq 'tools/call') {
                [IO.File]::WriteAllText($env:AGORA_TEST_CALL, 'started')
                if ($env:AGORA_TEST_SCENARIO -eq 'block') { Start-Sleep -Seconds 60; continue }
                $text = @{value=$request.params.arguments.value;marker=$env:AGORA_TEST_MARKER;cwd=[Environment]::CurrentDirectory;
                    parent=[Environment]::GetEnvironmentVariable($env:AGORA_TEST_PARENT_KEY);pid=$PID} | ConvertTo-Json -Compress
                Reply $request.id @{content=@(@{type='text';text=$text})}
            }
        }
        """;
}
