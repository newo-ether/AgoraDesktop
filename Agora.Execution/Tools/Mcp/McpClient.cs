using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Providers;

namespace Agora.Execution;

// A server owns its serialized JSON-RPC session; Provider generations only consume immutable tools.
public sealed class McpClient(HttpClient http, McpServerConfiguration configuration) : IAsyncDisposable
{
    private static readonly string[] Versions = ["2025-11-25", "2025-06-18", "2025-03-26", "2024-11-05"];
    private readonly SemaphoreSlim mutex = new(1, 1);
    private readonly CancellationTokenSource lifetime = new();
    private string version = configuration.Transport == McpTransport.ServerSentEvents ? Versions[^1] : Versions[0];
    private string? session;
    private bool initialized;
    private long nextId;

    public async Task<IReadOnlyList<McpRemoteTool>> ListToolsAsync(CancellationToken token = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token);
        linked.CancelAfter(TimeSpan.FromSeconds(60));
        await mutex.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            await InitializeAsync(linked.Token).ConfigureAwait(false);
            var tools = new List<McpRemoteTool>();
            var names = new HashSet<string>(StringComparer.Ordinal);
            var cursors = new HashSet<string>(StringComparer.Ordinal);
            string? cursor = null;
            for (int page = 0; page < 100; page++)
            {
                var result = await RequestAsync("tools/list", cursor is null ? new JsonObject() : new JsonObject { ["cursor"] = cursor }, linked.Token).ConfigureAwait(false);
                foreach (var item in result.GetProperty("tools").EnumerateArray())
                {
                    var name = item.GetProperty("name").GetString()!;
                    if (string.IsNullOrWhiteSpace(name) || !names.Add(name) || tools.Count == 4096) throw new InvalidDataException("MCP tool names are missing, duplicated or exceed the limit.");
                    var schema = item.TryGetProperty("inputSchema", out var input) && input.ValueKind == JsonValueKind.Object ? input.Clone() :
                        JsonSerializer.SerializeToElement(new { type = "object", properties = new { } });
                    tools.Add(new(name, item.TryGetProperty("description", out var description) ? description.GetString() ?? "" : "", schema));
                }
                cursor = result.TryGetProperty("nextCursor", out var next) && next.ValueKind == JsonValueKind.String ? next.GetString() : null;
                if (string.IsNullOrEmpty(cursor)) return tools.AsReadOnly();
                if (!cursors.Add(cursor)) throw new InvalidDataException("MCP pagination cursor repeated.");
            }
            throw new InvalidDataException("MCP tools/list exceeded 100 pages.");
        }
        finally { mutex.Release(); }
    }

    public async Task<AgentToolResult> CallAsync(string name, JsonElement arguments, CancellationToken token = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token);
        linked.CancelAfter(TimeSpan.FromMinutes(10));
        await mutex.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            await InitializeAsync(linked.Token).ConfigureAwait(false);
            var result = await RequestAsync("tools/call", new JsonObject { ["name"] = name,
                ["arguments"] = JsonNode.Parse(arguments.GetRawText()) }, linked.Token).ConfigureAwait(false);
            var failed = result.TryGetProperty("isError", out var error) && error.ValueKind == JsonValueKind.True;
            if (!result.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
                return new(result.GetRawText(), failed);
            var body = JsonNode.Parse(result.GetRawText())!.AsObject();
            var images = new List<ToolImage>();
            foreach (var block in body["content"]!.AsArray().OfType<JsonObject>())
            {
                if (block["type"]?.GetValue<string>() != "image") continue;
                var mime = block["mimeType"]?.GetValue<string>();
                var extension = mime switch
                {
                    "image/png" => "png", "image/jpeg" => "jpg", "image/webp" => "webp", "image/gif" => "gif",
                    _ => throw new InvalidDataException("Unsupported MCP image format.")
                };
                byte[] bytes = Convert.FromBase64String(block["data"]!.GetValue<string>());
                if (images.Count >= 16 || bytes.Length == 0) throw new InvalidDataException("Invalid MCP image count or size.");
                var file = $"mcp-{images.Count + 1}.{extension}";
                images.Add(new ToolImage(bytes, mime!, file));
                block.Remove("data");
                block["name"] = file;
            }
            return new(body.ToJsonString(), failed, images.Count == 0 ? null : images);
        }
        finally { mutex.Release(); }
    }

    private async Task InitializeAsync(CancellationToken token)
    {
        if (initialized) return;
        if (configuration.Transport == McpTransport.Stdio) await EnsureStdioAsync(token).ConfigureAwait(false);
        if (configuration.Transport == McpTransport.ServerSentEvents) await EnsureLegacyAsync(token).ConfigureAwait(false);
        foreach (var candidate in configuration.Transport == McpTransport.ServerSentEvents ? new[] { Versions[^1] } : Versions)
        {
            version = candidate;
            JsonElement result;
            try
            {
                result = await RequestAsync("initialize", new JsonObject { ["protocolVersion"] = version, ["capabilities"] = new JsonObject(),
                    ["clientInfo"] = new JsonObject { ["name"] = "AgoraDesktop", ["version"] = "1" } }, token).ConfigureAwait(false);
            }
            catch (McpRpcException error) when (candidate != Versions[^1] && error.UnsupportedVersion)
            {
                session = null;
                continue;
            }
            var negotiated = result.GetProperty("protocolVersion").GetString()!;
            if (!Versions.Contains(negotiated, StringComparer.Ordinal)) throw new InvalidDataException("Unsupported negotiated MCP protocol version.");
            version = negotiated;
            await SendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/initialized" }, null, token).ConfigureAwait(false);
            initialized = true;
            return;
        }
        throw new InvalidDataException("MCP initialization failed.");
    }

    private async Task<JsonElement> RequestAsync(string method, JsonObject parameters, CancellationToken token)
    {
        long id = Interlocked.Increment(ref nextId);
        var response = await SendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = parameters }, id, token).ConfigureAwait(false);
        if (response is not { } root || root.ValueKind != JsonValueKind.Object || root.GetProperty("jsonrpc").GetString() != "2.0" ||
            !root.TryGetProperty("id", out var responseId) || !responseId.TryGetInt64(out var number) || number != id)
            throw new InvalidDataException("MCP response identity does not match the request.");
        if (root.TryGetProperty("error", out var error) && error.ValueKind != JsonValueKind.Null)
        {
            var message = error.TryGetProperty("message", out var text) ? text.GetString() ?? "" : "";
            throw new McpRpcException(message.Contains("unsupported", StringComparison.OrdinalIgnoreCase) && message.Contains("protocol version", StringComparison.OrdinalIgnoreCase));
        }
        return root.TryGetProperty("result", out var result) && result.ValueKind == JsonValueKind.Object ? result.Clone() :
            throw new InvalidDataException("MCP response has no result object.");
    }

    private HttpRequestMessage Message(HttpMethod method, Uri endpoint)
    {
        var request = new HttpRequestMessage(method, endpoint);
        request.Headers.Add("Accept", "application/json, text/event-stream");
        request.Headers.Add("MCP-Protocol-Version", version);
        if (session is not null) request.Headers.Add("Mcp-Session-Id", session);
        foreach (var pair in configuration.Headers) request.Headers.Add(pair.Key, pair.Value);
        return request;
    }

    private async Task<JsonElement?> SendAsync(JsonObject envelope, long? id, CancellationToken token)
    {
        if (configuration.Transport == McpTransport.Stdio) return await SendStdioAsync(envelope, id, token).ConfigureAwait(false);
        if (configuration.Transport == McpTransport.ServerSentEvents) return await SendLegacyAsync(envelope, id, token).ConfigureAwait(false);
        using var request = Message(HttpMethod.Post, configuration.Endpoint!);
        request.Content = new StringContent(envelope.ToJsonString(), Encoding.UTF8, "application/json");
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        // A failed mutation is never replayed; reconnect on the next explicit operation instead.
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
        { initialized = false; session = null; }
        if (!response.IsSuccessStatusCode) throw ToolHttpRetry.Status(response);
        if (response.Headers.TryGetValues("Mcp-Session-Id", out var values))
        {
            var received = values.Single();
            if (received.Length is 0 or > 1024 || received.Any(char.IsControl)) throw new InvalidDataException("Invalid MCP session identity.");
            if (initialized && session is not null && received != session) { initialized = false; session = null; throw new InvalidDataException("MCP session changed during a request."); }
            session = received;
        }
        if (id is null) return null;
        await using var body = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        if (response.Content.Headers.ContentType?.MediaType?.Equals("text/event-stream", StringComparison.OrdinalIgnoreCase) == true)
        {
            var readBudget = 8 * 1024 * 1024;
            await foreach (var item in ServerSentEvents.ReadAsync(body, cancellationToken: token).ConfigureAwait(false))
            {
                readBudget -= Encoding.UTF8.GetByteCount(item.Data);
                if (readBudget < 0) throw new InvalidDataException("MCP response exceeded the byte limit.");
                using var document = JsonDocument.Parse(item.Data);
                if (document.RootElement.TryGetProperty("id", out var found))
                {
                    if (!found.TryGetInt64(out var value) || value != id) throw new InvalidDataException("MCP SSE response identity mismatch.");
                    return document.RootElement.Clone();
                }
            }
            throw new InvalidDataException("MCP stream ended before its response.");
        }
        var bytes = await ReadBoundedAsync(body, 8 * 1024 * 1024, token).ConfigureAwait(false);
        using var json = JsonDocument.Parse(bytes);
        return json.RootElement.Clone();
    }

    private static async Task<byte[]> ReadBoundedAsync(Stream stream, int limit, CancellationToken token)
    {
        using var result = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            int count = await stream.ReadAsync(buffer, token).ConfigureAwait(false);
            if (count == 0) return result.ToArray();
            if (result.Length + count > limit) throw new InvalidDataException("MCP response exceeded the byte limit.");
            result.Write(buffer, 0, count);
        }
    }
    public async ValueTask DisposeAsync()
    {
        await lifetime.CancelAsync().ConfigureAwait(false);
        await CloseLegacyAsync().ConfigureAwait(false);
        await CloseStdioAsync().ConfigureAwait(false);
        await mutex.WaitAsync().ConfigureAwait(false);
        mutex.Release();
    }
    private sealed class McpRpcException(bool unsupported) : IOException("MCP JSON-RPC request failed.")
    { public bool UnsupportedVersion { get; } = unsupported; }

    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> pending = new();
    private TaskCompletionSource<Uri>? legacyEndpoint;
    private CancellationTokenSource? legacyCancellation;
    private Task? legacyReader;

    private async Task EnsureLegacyAsync(CancellationToken token)
    {
        if (legacyReader is null || legacyReader.IsCompleted)
        {
            legacyCancellation?.Dispose();
            legacyCancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            legacyEndpoint = new(TaskCreationOptions.RunContinuationsAsynchronously);
            legacyReader = ReadLegacyAsync(legacyEndpoint, legacyCancellation.Token);
        }
        await legacyEndpoint!.Task.WaitAsync(token).ConfigureAwait(false);
    }

    private async Task ReadLegacyAsync(TaskCompletionSource<Uri> endpoint, CancellationToken token)
    {
        Exception failure = new IOException("MCP SSE session ended.");
        try
        {
            using var request = Message(HttpMethod.Get, configuration.Endpoint!);
            request.Headers.Remove("Accept");
            request.Headers.Add("Accept", "text/event-stream");
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) throw ToolHttpRetry.Status(response);
            await using var body = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            await foreach (var item in ServerSentEvents.ReadAsync(body, cancellationToken: token).ConfigureAwait(false))
            {
                if (item.Event == "endpoint")
                {
                    var target = new Uri(configuration.Endpoint!, item.Data);
                    if (target.Scheme != configuration.Endpoint!.Scheme || target.Authority != configuration.Endpoint.Authority ||
                        target.UserInfo.Length != 0 || target.Fragment.Length != 0 || !endpoint.TrySetResult(target))
                        throw new InvalidDataException("MCP SSE endpoint must be unique and same-origin.");
                }
                else if (item.Event == "message")
                {
                    using var document = JsonDocument.Parse(item.Data);
                    var root = document.RootElement;
                    if (root.TryGetProperty("id", out var id))
                    {
                        if (!id.TryGetInt64(out var number) || !pending.TryRemove(number, out var waiter))
                            throw new InvalidDataException("MCP SSE response identity is not pending.");
                        waiter.TrySetResult(root.Clone());
                    }
                }
            }
        }
        catch (Exception error) { failure = error; }
        finally
        {
            initialized = false;
            endpoint.TrySetException(failure);
            foreach (var item in pending.ToArray())
                if (pending.TryRemove(item.Key, out var waiter)) waiter.TrySetException(failure);
        }
    }

    private async Task<JsonElement?> SendLegacyAsync(JsonObject envelope, long? id, CancellationToken token)
    {
        await EnsureLegacyAsync(token).ConfigureAwait(false);
        var endpoint = await legacyEndpoint!.Task.WaitAsync(token).ConfigureAwait(false);
        TaskCompletionSource<JsonElement>? waiter = null;
        if (id is not null)
        {
            waiter = new(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!pending.TryAdd(id.Value, waiter)) throw new InvalidOperationException("Duplicate MCP request identity.");
        }
        try
        {
            using var request = Message(HttpMethod.Post, endpoint);
            request.Content = new StringContent(envelope.ToJsonString(), Encoding.UTF8, "application/json");
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) throw ToolHttpRetry.Status(response);
            if (id is null) return null;
            if (response.StatusCode != HttpStatusCode.Accepted && response.Content.Headers.ContentLength != 0)
            {
                await using var body = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                var bytes = await ReadBoundedAsync(body, 8 * 1024 * 1024, token).ConfigureAwait(false);
                if (bytes.Length != 0)
                {
                    using var document = JsonDocument.Parse(bytes);
                    return document.RootElement.Clone();
                }
            }
            return await waiter!.Task.WaitAsync(token).ConfigureAwait(false);
        }
        finally { if (id is not null) pending.TryRemove(id.Value, out _); }
    }

    private async Task CloseLegacyAsync()
    {
        if (legacyCancellation is null) return;
        await legacyCancellation.CancelAsync().ConfigureAwait(false);
        if (legacyReader is not null) await legacyReader.ConfigureAwait(false);
    }

    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> stdioPending = new();
    private readonly SemaphoreSlim stdioWrites = new(1, 1);
    private readonly SemaphoreSlim stdioClose = new(1, 1);
    private Process? stdioProcess;
    private CancellationTokenSource? stdioLifetime;
    private Task? stdioReader;
    private Task? stdioErrors;

    private async Task EnsureStdioAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (stdioProcess is { HasExited: false } && stdioReader is { IsCompleted: false }) return;
        await CloseStdioAsync().ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(configuration.Command!)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = new UTF8Encoding(false, true),
            StandardErrorEncoding = new UTF8Encoding(false),
            WorkingDirectory = configuration.WorkingDirectory ?? Path.GetDirectoryName(configuration.Command!)!
        };
        // Do not copy the host's API keys or unrelated session credentials into a tool process.
        var inherited = start.Environment.ToArray();
        start.Environment.Clear();
        foreach (var pair in inherited)
            if (new[] { "PATH", "SystemRoot", "WINDIR", "TEMP", "TMP", "HOME", "USERPROFILE", "APPDATA", "LOCALAPPDATA", "PATHEXT", "COMSPEC" }
                .Contains(pair.Key, StringComparer.OrdinalIgnoreCase)) start.Environment[pair.Key] = pair.Value;
        foreach (string argument in configuration.Arguments) start.ArgumentList.Add(argument);
        foreach (var pair in configuration.Environment) start.Environment[pair.Key] = pair.Value;
        var process = new Process { StartInfo = start };
        try { if (!process.Start()) throw new IOException("MCP process did not start."); }
        catch { process.Dispose(); throw; }
        stdioProcess = process;
        stdioLifetime = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        stdioReader = ReadStdioAsync(process, stdioLifetime.Token);
        stdioErrors = DrainStderrAsync(process, stdioLifetime.Token);
    }

    private async Task ReadStdioAsync(Process process, CancellationToken token)
    {
        Exception failure = new IOException("MCP process output ended.");
        try
        {
            var buffer = new char[4096];
            var line = new StringBuilder();
            while (true)
            {
                int count = await process.StandardOutput.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false);
                if (count == 0) break;
                for (int index = 0; index < count; index++)
                {
                    char value = buffer[index];
                    if (value != '\n')
                    {
                        if (line.Length >= 8 * 1024 * 1024) throw new InvalidDataException("MCP stdio message exceeds the limit.");
                        line.Append(value); continue;
                    }
                    if (line.Length > 0 && line[^1] == '\r') line.Length--;
                    using var document = JsonDocument.Parse(line.ToString()); line.Clear();
                    var message = document.RootElement;
                    if (message.ValueKind != JsonValueKind.Object || !message.TryGetProperty("jsonrpc", out var rpc) || rpc.GetString() != "2.0")
                        throw new InvalidDataException("Invalid MCP stdio envelope.");
                    if (message.TryGetProperty("method", out var method))
                    {
                        if (message.TryGetProperty("id", out var requestId))
                        {
                            var response = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = JsonNode.Parse(requestId.GetRawText()) };
                            if (method.GetString() == "ping") response["result"] = new JsonObject();
                            else response["error"] = new JsonObject { ["code"] = -32601, ["message"] = "Client method not supported." };
                            await WriteStdioAsync(process, response, token).ConfigureAwait(false);
                        }
                        continue;
                    }
                    if (!message.TryGetProperty("id", out var id) || !id.TryGetInt64(out long number) || !stdioPending.TryRemove(number, out var waiter))
                        throw new InvalidDataException("MCP stdio response identity is not pending.");
                    waiter.TrySetResult(message.Clone());
                }
            }
            if (line.Length != 0) failure = new InvalidDataException("MCP stdio ended with an incomplete message.");
        }
        catch (Exception error) { failure = error; }
        finally
        {
            initialized = false;
            foreach (var pair in stdioPending.ToArray())
                if (stdioPending.TryRemove(pair.Key, out var waiter)) waiter.TrySetException(failure);
            // A broken stdout session cannot leave an idle owned server running.
            if (!token.IsCancellationRequested)
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (process.HasExited) { }
            }
        }
    }

    private static async Task DrainStderrAsync(Process process, CancellationToken token)
    {
        try
        {
            var buffer = new char[4096];
            while (await process.StandardError.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false) != 0) { }
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException) { }
    }

    private async Task WriteStdioAsync(Process process, JsonObject envelope, CancellationToken token)
    {
        string text = envelope.ToJsonString();
        if (Encoding.UTF8.GetByteCount(text) > 8 * 1024 * 1024) throw new InvalidDataException("MCP stdio request exceeds the limit.");
        await stdioWrites.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await process.StandardInput.WriteLineAsync(text.AsMemory(), token).ConfigureAwait(false);
            await process.StandardInput.FlushAsync(token).ConfigureAwait(false);
        }
        finally { stdioWrites.Release(); }
    }

    private async Task<JsonElement?> SendStdioAsync(JsonObject envelope, long? id, CancellationToken token)
    {
        var process = stdioProcess ?? throw new IOException("MCP process is not connected.");
        if (process.HasExited || stdioReader!.IsCompleted) throw new IOException("MCP process session ended.");
        TaskCompletionSource<JsonElement>? waiter = null;
        if (id is not null)
        {
            waiter = new(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!stdioPending.TryAdd(id.Value, waiter)) throw new InvalidOperationException("Duplicate MCP request identity.");
        }
        try
        {
            await WriteStdioAsync(process, envelope, token).ConfigureAwait(false);
            return waiter is null ? null : await waiter.Task.WaitAsync(token).ConfigureAwait(false);
        }
        catch
        {
            await CloseStdioAsync().ConfigureAwait(false);
            throw;
        }
        finally { if (id is not null) stdioPending.TryRemove(id.Value, out _); }
    }

    private async Task CloseStdioAsync()
    {
        await stdioClose.WaitAsync().ConfigureAwait(false);
        try
        {
            if (stdioProcess is not { } process) return;
            initialized = false;
            process.StandardInput.Close();
            if (stdioLifetime is not null) await stdioLifetime.CancelAsync().ConfigureAwait(false);
            try
            {
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (process.HasExited) { }
                await process.WaitForExitAsync().ConfigureAwait(false);
            }
            if (stdioReader is not null) await stdioReader.ConfigureAwait(false);
            if (stdioErrors is not null) await stdioErrors.ConfigureAwait(false);
            process.Dispose(); stdioLifetime?.Dispose();
            stdioProcess = null; stdioReader = null; stdioErrors = null; stdioLifetime = null;
        }
        finally { stdioClose.Release(); }
    }
}
