using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Storage;

namespace Agora.Execution;

public sealed record ConchServerConfiguration(string Id, string Name, Uri Endpoint, bool Enabled = false);

public sealed partial class DesktopRuntime
{
    private readonly object conchGate = new();
    private readonly Dictionary<string, (ConchServerConfiguration Configuration, ConchClient? Client)> conchServers = new(StringComparer.Ordinal);
    public IReadOnlyList<ConchServerConfiguration> ConchConfigurations
    { get { lock (conchGate) return conchServers.Values.Select(value => value.Configuration).OrderBy(value => value.Name).ToArray(); } }
    public bool HasConchSession(string id) { lock (conchGate) return conchServers.TryGetValue(id, out var value) && value.Client is not null; }
    private void InitializeConchSettings()
    {
        if (!Settings.Read().Element.TryGetProperty("conchServers", out var values)) return;
        foreach (var value in values.EnumerateArray())
        {
            var configuration = new ConchServerConfiguration(value.GetProperty("id").GetString()!, value.GetProperty("name").GetString()!,
                new Uri(value.GetProperty("endpoint").GetString()!, UriKind.Absolute), value.GetProperty("enabled").GetBoolean());
            ValidateConch(configuration);
            if (!conchServers.TryAdd(configuration.Id, (configuration, null))) throw new InvalidDataException("Duplicate Conch identity.");
        }
    }
    public void SaveConch(ConchServerConfiguration configuration, string? sessionKey = null)
    {
        ValidateConch(configuration);
        lock (conchGate)
        {
            if (conchServers.Values.Any(value => value.Configuration.Id != configuration.Id && value.Configuration.Name == configuration.Name))
                throw new ArgumentException("Conch server names must be unique.");
            conchServers.TryGetValue(configuration.Id, out var old);
            var client = string.IsNullOrEmpty(sessionKey) ? old.Configuration?.Endpoint == configuration.Endpoint ? old.Client : null :
                new ConchClient(http, configuration.Endpoint, sessionKey);
            if (configuration.Enabled && client is null) throw new ArgumentException("A session API key is required to enable Conch.");
            var updated = conchServers.Values.Select(value => value.Configuration).Where(value => value.Id != configuration.Id).Append(configuration).ToArray();
            PersistConch(updated);
            conchServers[configuration.Id] = (configuration, client);
        }
    }
    public void RemoveConch(string id)
    {
        lock (conchGate)
        {
            PersistConch(conchServers.Values.Select(value => value.Configuration).Where(value => value.Id != id));
            conchServers.Remove(id);
        }
    }
    private void ValidateConch(ConchServerConfiguration configuration)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configuration.Id); ArgumentException.ThrowIfNullOrWhiteSpace(configuration.Name);
        if (configuration.Name == LocalShellTools.ServerName || !configuration.Endpoint.IsAbsoluteUri || configuration.Endpoint.AbsolutePath != "/" ||
            configuration.Endpoint.Scheme is not ("http" or "https") || configuration.Endpoint.UserInfo.Length != 0 ||
            configuration.Endpoint.Query.Length != 0 || configuration.Endpoint.Fragment.Length != 0) throw new ArgumentException("Invalid Conch server.");
    }
    private void PersistConch(IEnumerable<ConchServerConfiguration> configurations) => Settings.Update(root => root["conchServers"] = new JsonArray(
        configurations.Select(value => (JsonNode)new JsonObject { ["id"] = value.Id, ["name"] = value.Name,
            ["endpoint"] = value.Endpoint.ToString(), ["enabled"] = value.Enabled }).ToArray()));

    private AgentToolRegistry ShellTools(string conversationId)
    {
        var local = LocalShellTools.Create(ShellJobs, ShellConfirmation, conversationId, () => ShellEnabled);
        var tools = new List<AgentTool>();
        foreach (var source in local.Entries)
        {
            var function = source.Definition.Element.GetProperty("function");
            var schema = JsonNode.Parse(function.GetProperty("parameters").GetRawText())!.AsObject();
            if (schema["properties"]?["server"] is JsonObject server) server.Remove("enum");
            tools.Add(new AgentTool(source.Name, function.GetProperty("description").GetString()!.Replace("local ", "configured ", StringComparison.Ordinal),
                new JsonObjectPayload(schema.ToJsonString()), async (args, token) =>
                {
                    if (!ShellEnabled) return new("Shell access is disabled.", true);
                    if (source.Name == "list_shells")
                    {
                        lock (conchGate) return new(JsonSerializer.Serialize(new[] { LocalShellTools.ServerName }.Concat(conchServers.Values
                            .Where(value => value.Configuration.Enabled && value.Client is not null).Select(value => value.Configuration.Name))));
                    }
                    string? name = args.TryGetProperty("server", out var target) ? target.GetString() : null;
                    if (name is null || name == LocalShellTools.ServerName) return await source.ExecuteAsync(args, token).ConfigureAwait(false);
                    return await ExecuteConchToolAsync(source.Name, name, args, conversationId, token).ConfigureAwait(false);
                }));
        }
        foreach (string name in new[] { "file_read", "file_write", "file_edit", "file_glob", "file_grep" })
        {
            var properties = new JsonObject { ["server"] = new JsonObject { ["type"] = "string" }, ["path"] = new JsonObject { ["type"] = "string" } };
            foreach (var field in name switch { "file_read" => new[] { "offset", "limit" }, "file_write" => ["content"],
                "file_edit" => ["old_string", "new_string", "replace_all"], "file_glob" => ["pattern", "depth"], _ => ["pattern", "glob"] })
                properties[field] = new JsonObject { ["type"] = field is "offset" or "limit" or "depth" ? "integer" : field == "replace_all" ? "boolean" : "string" };
            tools.Add(new AgentTool(name, "Use the native bounded Conch file API on the named remote server.", new JsonObjectPayload(new JsonObject
            { ["type"] = "object", ["properties"] = properties, ["required"] = new JsonArray("server", name is "file_glob" or "file_grep" ? "pattern" : "path"),
                ["additionalProperties"] = false }.ToJsonString()), (args, token) => ExecuteConchToolAsync(name, args.GetProperty("server").GetString()!, args, conversationId, token)));
        }
        return new(tools);
    }

    private async Task<AgentToolResult> ExecuteConchToolAsync(string tool, string name, JsonElement arguments, string conversationId, CancellationToken token)
    {
        ConchClient? client; string? id;
        lock (conchGate)
        {
            var entry = conchServers.Values.SingleOrDefault(value => value.Configuration.Name == name && value.Configuration.Enabled);
            client = entry.Client; id = entry.Configuration?.Id;
        }
        if (!ShellEnabled || client is null) return new("Conch server is unavailable or Shell access is disabled.", true);
        if (tool is "execute_shell_command" or "stop_shell_job" or "file_write" or "file_edit")
        {
            var summary = tool + "\n" + arguments.GetRawText();
            if (!await ShellConfirmation.ConfirmAsync(conversationId, "Conch " + id, summary, token).ConfigureAwait(false)) return new("Conch operation was refused.", true);
        }
        lock (conchGate)
            if (!ShellEnabled || !conchServers.TryGetValue(id!, out var current) || current.Client != client || !current.Configuration.Enabled)
                return new("Conch server configuration changed.", true);
        token.ThrowIfCancellationRequested();
        var payload = JsonNode.Parse(arguments.GetRawText())!.AsObject(); payload.Remove("server");
        if (tool == "execute_shell_command")
        {
            int wait = payload["timeout_ms"]?.GetValue<int>() ?? 10000;
            if (wait is < 1 or > 295000) throw new ArgumentOutOfRangeException(nameof(arguments));
            var command = payload["command"]?.GetValue<string>() ?? throw new ArgumentException("Command is required.");
            var workdir = payload["workdir"]?.GetValue<string>() ?? throw new ArgumentException("Workdir is required.");
            if (System.Text.Encoding.UTF8.GetByteCount(command) > 65536 || System.Text.Encoding.UTF8.GetByteCount(workdir) > 32768) throw new ArgumentException("Conch command/workdir exceeds limits.");
            bool background = payload["background"]?.GetValue<bool>() ?? false;
            payload.Remove("background"); payload["timeout_ms"] = 86400000;
            var started = await client.PostAsync("/jobs/start", new(payload.ToJsonString()), token).ConfigureAwait(false);
            string jobId = started.Element.TryGetProperty("job_id", out var job) && job.ValueKind == JsonValueKind.String ? job.GetString()! :
                throw new InvalidDataException("Conch job start did not return an identity; execution outcome is unknown.");
            if (background) return new(started.Json);
            token.UnsafeRegister(_ =>
            {
                if (Volatile.Read(ref exiting) != 0) return;
                using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try { client.PostAsync("/jobs/stop", new(JsonSerializer.Serialize(new { job_id = jobId })), stop.Token).GetAwaiter().GetResult(); }
                catch { /* The remote outcome remains unknown if bounded cancellation cannot be confirmed. */ }
            }, null);
            return new((await WaitConchAsync(client, jobId, wait, token).ConfigureAwait(false)).Json);
        }
        if (tool == "wait_for_job") return new((await WaitConchAsync(client, payload["job_id"]!.GetValue<string>(), payload["timeout_ms"]!.GetValue<int>(), token).ConfigureAwait(false)).Json);
        if (tool.StartsWith("file_", StringComparison.Ordinal))
        {
            if (tool is "file_write" or "file_edit")
                foreach (string field in tool == "file_write" ? new[] { "content" } : ["old_string", "new_string"])
                    if (payload[field] is null || System.Text.Encoding.UTF8.GetByteCount(payload[field]!.GetValue<string>()) > 1048576)
                        throw new ArgumentException("Conch file content is missing or exceeds 1 MiB.");
            if (tool == "file_edit" && payload["old_string"]!.GetValue<string>().Length == 0) throw new ArgumentException("old_string must not be empty.");
            if (tool == "file_read")
            {
                long offset = payload["offset"]?.GetValue<long>() ?? 0, limit = payload["limit"]?.GetValue<long>() ?? 1048576;
                if (offset < 0 || limit is < 1 or > 1048576) throw new ArgumentOutOfRangeException(nameof(arguments));
                payload["offset"] = offset; payload["limit"] = limit;
            }
            if (tool == "file_glob" && payload["depth"] is not null && payload["depth"]!.GetValue<int>() < 0)
                throw new ArgumentOutOfRangeException(nameof(arguments));
        }
        string path = tool switch { "list_shell_jobs" => "/jobs/list", "get_shell_job" => "/jobs/get", "stop_shell_job" => "/jobs/stop",
            _ when tool.StartsWith("file_", StringComparison.Ordinal) => "/file/" + tool[5..], _ => throw new ArgumentException("Unknown Conch tool.") };
        return new((await client.PostAsync(path, new(payload.ToJsonString()), token).ConfigureAwait(false)).Json);
    }
    private static async Task<JsonObjectPayload> WaitConchAsync(ConchClient client, string id, int milliseconds, CancellationToken token)
    {
        if (milliseconds is < 1 or > 295000) throw new ArgumentOutOfRangeException(nameof(milliseconds));
        var clock = Stopwatch.StartNew();
        JsonObjectPayload? last = null;
        while (true)
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
            budget.CancelAfter(TimeSpan.FromMilliseconds(Math.Max(1, milliseconds - clock.ElapsedMilliseconds)));
            JsonObjectPayload result;
            try { result = await client.PostAsync("/jobs/get", new(JsonSerializer.Serialize(new { job_id = id })), budget.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested && budget.IsCancellationRequested)
            {
                return new(JsonSerializer.Serialize(new { job_id = id, state = "unknown", durable = true,
                    note = "Wait expired while polling; keep this job_id. The remote job was not killed or restarted.", result = last?.Element }));
            }
            last = result;
            if (result.Element.TryGetProperty("state", out var state))
            {
                string? status = state.GetString();
                if (status is "succeeded" or "failed" or "stopped" or "interrupted") return result;
                if (status is not ("running" or "stopping" or "settling")) throw new InvalidDataException("Unknown Conch job state.");
            }
            else throw new InvalidDataException("Conch job response has no lifecycle state.");
            if (clock.ElapsedMilliseconds >= milliseconds) return new(JsonSerializer.Serialize(new { job_id = id, state = "running", durable = true,
                note = "Wait expired; keep this job_id. The same remote job was not killed or restarted.", result = result.Element }));
            int remaining = milliseconds - (int)Math.Min(int.MaxValue, clock.ElapsedMilliseconds);
            if (remaining > 0) await Task.Delay(Math.Min(500, remaining), token).ConfigureAwait(false);
        }
    }
}
