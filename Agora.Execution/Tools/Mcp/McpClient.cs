using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Providers;

namespace Agora.Execution;

// A server owns its serialized JSON-RPC session; Provider generations only consume immutable tools.
public sealed partial class McpClient(HttpClient http, McpServerConfiguration configuration) : IAsyncDisposable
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
}
