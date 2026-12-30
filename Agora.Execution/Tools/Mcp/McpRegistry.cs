using System.Text.Json;
using System.Text.Json.Nodes;
using System.Security.Cryptography;
using System.Text;
using Agora.Storage;

namespace Agora.Execution;

public sealed class McpRegistry(HttpClient http) : IAsyncDisposable, IMcpStatus
{
    private sealed record Entry(McpServerConfiguration Configuration, McpClient Client, IReadOnlyList<AgentTool> Tools, IReadOnlyList<McpRemoteTool> Remote);
    private sealed record Build(McpServerConfiguration Configuration, CancellationTokenSource Cancellation, Task Task);
    private readonly object gate = new();
    private readonly Dictionary<string, Entry> entries = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Build> builds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, McpServerSnapshot> snapshots = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> generations = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim permits = new(2, 2);
    private readonly CancellationTokenSource lifetime = new();
    private TaskCompletionSource? closing;
    private long generation;
    public event Action? Changed;
    public IReadOnlyList<McpServerSnapshot> Snapshots { get { lock (gate) return snapshots.Values.OrderBy(value => value.Name).ToArray(); } }
    public IReadOnlyList<AgentTool> Tools { get { lock (gate) return entries.Values.SelectMany(entry => entry.Tools).OrderBy(tool => tool.Name).ToArray(); } }

    public IReadOnlyList<McpRemoteTool> RemoteTools(string serverId)
    { lock (gate) return entries.TryGetValue(serverId, out var entry) ? entry.Remote : []; }

    // Accepted refreshes belong to the registry, not to the window waiting for them.
    public Task ConfigureAsync(McpServerConfiguration configuration, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        return Observe(Queue(configuration), token);
    }

    internal readonly record struct Pending(Task Work, bool Notify);

    // Queue while holding the catalog lock, publish to observers after releasing
    // it. A synchronous observer is then free to edit this or another server.
    internal Pending Queue(McpServerConfiguration configuration)
    {
        if (!configuration.Enabled) configuration = configuration.Disconnected();
        lock (gate)
        {
            if (closing != null) throw new OperationCanceledException();
            if (builds.TryGetValue(configuration.Id, out var active) && !active.Task.IsCompleted && active.Configuration.SameAs(configuration))
                return new(active.Task, false);
            long ticket = ++generation;
            generations[configuration.Id] = ticket;
            if (configuration.Enabled) published[configuration.Id] = configuration;
            else published.Remove(configuration.Id);
            builds.Remove(configuration.Id, out var oldBuild);
            entries.Remove(configuration.Id, out var previous);
            var cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            snapshots[configuration.Id] = new(configuration.Id, configuration.Name, configuration.Enabled ? "connecting" : "disabled", 0);
            var work = Task.Run(() => ConnectAsync(configuration, ticket, previous, oldBuild, cancellation), CancellationToken.None);
            builds[configuration.Id] = new(configuration, cancellation, work);
            return new(work, true);
        }
    }

    internal Task Observe(Pending pending, CancellationToken token = default)
    {
        if (pending.Notify) Changed?.Invoke();
        return pending.Work.WaitAsync(token);
    }

    private async Task ConnectAsync(McpServerConfiguration configuration, long ticket, Entry? previous, Build? oldBuild,
        CancellationTokenSource cancellation)
    {
        McpClient? client = null;
        bool installed = false;
        try
        {
            try
            {
                if (oldBuild is not null)
                {
                    try { await Task.WhenAll(oldBuild.Cancellation.CancelAsync(), oldBuild.Task).ConfigureAwait(false); }
                    finally { oldBuild.Cancellation.Dispose(); }
                }
            }
            finally
            {
                if (previous is not null) await previous.Client.DisposeAsync().ConfigureAwait(false);
            }
            if (!configuration.Enabled) return;
            if (configuration.RequiresEnvironment && configuration.Environment.Count == 0 || configuration.RequiresHeaders && configuration.Headers.Count == 0)
                throw new InvalidOperationException("MCP session credentials are required.");
            client = new McpClient(http, configuration);
            await permits.WaitAsync(cancellation.Token).ConfigureAwait(false);
            IReadOnlyList<McpRemoteTool> remote;
            try
            {
                for (int attempt = 0; ; attempt++)
                {
                    lock (gate)
                        if (closing != null || generations.GetValueOrDefault(configuration.Id) != ticket) return;
                    try { remote = await client.ListToolsAsync(cancellation.Token).ConfigureAwait(false); break; }
                    catch (Exception error) when (attempt < 3 && !cancellation.IsCancellationRequested &&
                        configuration.Transport != McpTransport.Stdio && ToolHttpRetry.Transient(error))
                    {
                        await client.DisposeAsync().ConfigureAwait(false);
                        await ToolHttpRetry.DelayAsync(error, cancellation.Token).ConfigureAwait(false);
                        client = new McpClient(http, configuration);
                    }
                }
            }
            finally { permits.Release(); }
            var tools = remote.Where(tool => !configuration.DisabledTools.Contains(tool.Name)).Select(tool => new AgentTool(PublicName(configuration.Id, tool.Name),
                tool.Description + " (MCP: " + configuration.Name + ")", new JsonObjectPayload(tool.InputSchema.GetRawText()), async (args, token) =>
                {
                    lock (gate)
                        if (!entries.TryGetValue(configuration.Id, out var current) || current.Client != client)
                            return new AgentToolResult("MCP server is disabled or its session was replaced.", true);
                    return await client.CallAsync(tool.Name, args, token).ConfigureAwait(false);
                })).ToArray();
            lock (gate)
            {
                if (closing == null && !cancellation.IsCancellationRequested && generations.GetValueOrDefault(configuration.Id) == ticket)
                {
                    entries[configuration.Id] = new(configuration, client, tools, remote);
                    snapshots[configuration.Id] = new(configuration.Id, configuration.Name, "connected", tools.Length);
                    installed = true;
                }
            }
        }
        catch (Exception error)
        {
            lock (gate)
                if (generations.GetValueOrDefault(configuration.Id) == ticket && !lifetime.IsCancellationRequested)
                    snapshots[configuration.Id] = new(configuration.Id, configuration.Name, "error", 0, error.GetType().Name);
        }
        finally
        {
            if (!installed && client is not null) await client.DisposeAsync().ConfigureAwait(false);
            Changed?.Invoke();
        }
    }

    public static string PublicName(string serverId, string remoteName)
    {
        var server = new string(serverId.Where(char.IsLetterOrDigit).Take(10).ToArray());
        if (server.Length == 0) server = "server";
        var tool = new string(remoteName.Select(c => char.IsLetterOrDigit(c) || c == '-' ? c : '_').ToArray()).Trim('_');
        if (tool.Length == 0) tool = "tool";
        var suffix = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(remoteName)).AsSpan(0, 3));
        var prefix = $"mcp_{server}_";
        return prefix + tool[..Math.Min(tool.Length, 64 - prefix.Length - 7)] + "_" + suffix;
    }
    public ValueTask DisposeAsync()
    {
        McpClient[] clients;
        Build[] pending;
        TaskCompletionSource done;
        lock (gate)
        {
            if (closing != null) return new(closing.Task);
            closing = done = new(TaskCreationOptions.RunContinuationsAsynchronously);
            clients = entries.Values.Select(entry => entry.Client).ToArray();
            pending = builds.Values.ToArray();
            entries.Clear();
            builds.Clear();
            published.Clear();
        }
        _ = DrainAsync(done, clients, pending);
        return new(done.Task);
    }

    private async Task DrainAsync(TaskCompletionSource done, McpClient[] clients, Build[] pending)
    {
        List<Exception> failures = [];
        try { await Task.WhenAll(pending.Select(build => build.Task).Append(lifetime.CancelAsync())).ConfigureAwait(false); }
        catch (Exception error) { failures.Add(error); }
        foreach (var build in pending) build.Cancellation.Dispose();
        lifetime.Dispose();
        foreach (var client in clients)
        {
            try { await client.DisposeAsync().ConfigureAwait(false); }
            catch (Exception error) { failures.Add(error); }
        }
        if (failures.Count == 0) done.TrySetResult();
        else done.TrySetException(failures);
    }

    private readonly Dictionary<string, McpServerConfiguration> published = new(StringComparer.Ordinal);
    internal sealed record Descriptor(string ServerId, string ServerName, McpRemoteTool Remote, AgentTool Tool);
    internal sealed record Server(string Id, string Name, string Status, Descriptor[] Tools)
    {
        internal McpServerEntry? Source { get; init; }
    }

    // Caller holds the settings lock. Never reconnect, refresh or dispatch while reading this snapshot.
    internal Server[] Snapshot(IEnumerable<McpServerConfiguration> configurations)
    {
        lock (gate)
        {
            return configurations.Where(c => c.Enabled).OrderBy(c => c.Id, StringComparer.Ordinal).Select(c =>
            {
                var status = published.TryGetValue(c.Id, out var config) && config.SameAs(c)
                    ? snapshots[c.Id].Status : "idle";
                var name = string.IsNullOrWhiteSpace(c.Name) ? "MCP server" : c.Name;
                if (status != "connected" || !entries.TryGetValue(c.Id, out var entry) || !entry.Configuration.SameAs(c))
                    return new Server(c.Id, name, status == "connected" ? "idle" : status, []);
                var enabled = entry.Remote.Where(t => !c.DisabledTools.Contains(t.Name));
                return new Server(c.Id, name, status, enabled.Zip(entry.Tools, (remote, tool) =>
                    new Descriptor(c.Id, name, remote, tool)).ToArray());
            }).ToArray();
        }
    }
}
