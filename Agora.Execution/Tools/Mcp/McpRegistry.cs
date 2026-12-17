using System.Security.Cryptography;
using System.Text;
using Agora.Storage;

namespace Agora.Execution;

public sealed partial class McpRegistry(HttpClient http) : IAsyncDisposable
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
        Task work;
        lock (gate)
        {
            lifetime.Token.ThrowIfCancellationRequested();
            if (builds.TryGetValue(configuration.Id, out var active) && !active.Task.IsCompleted && active.Configuration.SameAs(configuration))
                return active.Task.WaitAsync(token);
            long ticket = ++generation;
            generations[configuration.Id] = ticket;
            if (configuration.Enabled) published[configuration.Id] = configuration;
            else published.Remove(configuration.Id);
            builds.Remove(configuration.Id, out var oldBuild);
            entries.Remove(configuration.Id, out var previous);
            var cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            snapshots[configuration.Id] = new(configuration.Id, configuration.Name, configuration.Enabled ? "connecting" : "disabled", 0);
            work = Task.Run(() => ConnectAsync(configuration, ticket, previous, oldBuild, cancellation), CancellationToken.None);
            builds[configuration.Id] = new(configuration, cancellation, work);
        }
        Changed?.Invoke();
        return work.WaitAsync(token);
    }

    private async Task ConnectAsync(McpServerConfiguration configuration, long ticket, Entry? previous, Build? oldBuild,
        CancellationTokenSource cancellation)
    {
        McpClient? client = null;
        bool installed = false;
        try
        {
            if (oldBuild is not null) { await oldBuild.Cancellation.CancelAsync().ConfigureAwait(false); await oldBuild.Task.ConfigureAwait(false); }
            if (previous is not null) await previous.Client.DisposeAsync().ConfigureAwait(false);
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
                if (!cancellation.IsCancellationRequested && generations.GetValueOrDefault(configuration.Id) == ticket)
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
    public async ValueTask DisposeAsync()
    {
        await lifetime.CancelAsync().ConfigureAwait(false);
        McpClient[] clients;
        Task[] pending;
        lock (gate)
        {
            clients = entries.Values.Select(entry => entry.Client).ToArray();
            pending = builds.Values.Select(build => build.Task).ToArray();
            entries.Clear();
        }
        await Task.WhenAll(pending).ConfigureAwait(false);
        foreach (var client in clients) await client.DisposeAsync().ConfigureAwait(false);
    }
}
