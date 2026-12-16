using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Providers;

namespace Agora.Execution;

public sealed partial class McpClient
{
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
            if (!response.IsSuccessStatusCode) throw new IOException("MCP SSE HTTP status " + (int)response.StatusCode);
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
            if (!response.IsSuccessStatusCode) throw new IOException("MCP POST HTTP status " + (int)response.StatusCode);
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
}
