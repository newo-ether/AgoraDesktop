using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Storage;

namespace Agora.Execution;

public sealed record ConchServerConfiguration(string Id, string Name, Uri Endpoint, bool Enabled = false, string Description = "");

public sealed partial class DesktopRuntime
{
    private readonly SettingsRevisionGate<(bool Ssh, string Id)> conchGate = new();
    private readonly Dictionary<string, (ConchServerConfiguration Configuration, ConchClient? Client)> conchServers = new(StringComparer.Ordinal);
    public IReadOnlyList<ConchServerConfiguration> ConchConfigurations
    { get { lock (conchGate) return conchServers.Values.Select(value => value.Configuration).OrderBy(value => value.Name).ToArray(); } }
    public bool HasConchSession(string id) { lock (conchGate) return conchServers.TryGetValue(id, out var value) && value.Client is not null; }
    private void InitializeConchSettings()
    {
        InitializeSshSettings();
        if (!Settings.Read().Element.TryGetProperty("conchServers", out var values)) return;
        foreach (var value in values.EnumerateArray())
        {
            var configuration = new ConchServerConfiguration(value.GetProperty("id").GetString()!, value.GetProperty("name").GetString()!,
                new Uri(value.GetProperty("endpoint").GetString()!, UriKind.Absolute), value.GetProperty("enabled").GetBoolean(),
                value.TryGetProperty("description", out var description) ? description.GetString() ?? "" : "");
            ValidateConch(configuration);
            if (!conchServers.TryAdd(configuration.Id, (configuration, null))) throw new InvalidDataException("Duplicate Conch identity.");
        }
    }
    public void SaveConch(ConchServerConfiguration configuration, string? sessionKey = null, bool replaceProtocol = false)
    {
        ValidateConch(configuration);
        lock (conchGate)
        {
            if (replaceProtocol && (!sshServers.ContainsKey(configuration.Id) || conchServers.ContainsKey(configuration.Id)))
                throw new InvalidOperationException("Device changed during editing.");
            if (conchServers.Values.Any(value => value.Configuration.Id != configuration.Id && value.Configuration.Name.Equals(configuration.Name, StringComparison.OrdinalIgnoreCase)) ||
                sshServers.Values.Any(value => (!replaceProtocol || value.Settings.Id != configuration.Id) && value.Settings.Name.Equals(configuration.Name, StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException("Conch server names must be unique.");
            conchServers.TryGetValue(configuration.Id, out var old);
            var client = string.IsNullOrEmpty(sessionKey) ? old.Configuration?.Endpoint == configuration.Endpoint ? old.Client : null :
                new ConchClient(http, configuration.Endpoint, sessionKey);
            if (configuration.Enabled && client is null) throw new ArgumentException("A session API key is required to enable Conch.");
            var updated = conchServers.Values.Select(value => value.Configuration).Where(value => value.Id != configuration.Id).Append(configuration).ToArray();
            PersistConch(updated, replaceProtocol ? configuration.Id : null);
            if (replaceProtocol) sshServers.Remove(configuration.Id);
            conchServers[configuration.Id] = (configuration, client);
            if (replaceProtocol) conchGate.Removed((true, configuration.Id));
            conchGate.Saved((false, configuration.Id));
        }
    }
    SettingsDeletion IShellDevices.PrepareDeletion(ConchServerConfiguration expected) =>
        conchGate.PrepareServer((false, expected.Id), Settings, "conchServers", expected.Id,
            () => conchServers.GetValueOrDefault(expected.Id).Configuration == expected,
            () => { conchServers.Remove(expected.Id); return Task.CompletedTask; });

    public void RemoveConch(string id)
    {
        lock (conchGate)
        {
            PersistConch(conchServers.Values.Select(value => value.Configuration).Where(value => value.Id != id));
            conchServers.Remove(id);
            conchGate.Removed((false, id));
        }
    }
    private void ValidateConch(ConchServerConfiguration configuration)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configuration.Id); ArgumentException.ThrowIfNullOrWhiteSpace(configuration.Name);
        if (configuration.Name.Equals(LocalShellTools.ServerName, StringComparison.OrdinalIgnoreCase) || !configuration.Endpoint.IsAbsoluteUri || configuration.Endpoint.AbsolutePath != "/" ||
            configuration.Endpoint.Scheme is not ("http" or "https") || configuration.Endpoint.UserInfo.Length != 0 ||
            configuration.Endpoint.Query.Length != 0 || configuration.Endpoint.Fragment.Length != 0) throw new ArgumentException("Invalid Conch server.");
    }
    private void PersistConch(IEnumerable<ConchServerConfiguration> configurations, string? replacedSsh = null) =>
        Settings.Update(root =>
        {
            root["conchServers"] = SerializeConch(configurations);
            if (replacedSsh is not null)
                root["sshServers"] = JsonSerializer.SerializeToNode(sshServers.Values.Select(x => x.Settings)
                    .Where(x => x.Id != replacedSsh), JsonSerializerOptions.Web);
        });

    private static JsonArray SerializeConch(IEnumerable<ConchServerConfiguration> configurations) => new(
        configurations.Select(value => (JsonNode)new JsonObject { ["id"] = value.Id, ["name"] = value.Name,
            ["description"] = value.Description, ["endpoint"] = value.Endpoint.ToString(), ["enabled"] = value.Enabled }).ToArray());

    private async Task<AgentToolResult> ExecuteConchToolAsync(ConchClient client, string tool, JsonObject payload, CancellationToken token, ToolProgress? progress)
    {
        if (tool == "shell_exec")
        {
            int wait = payload["timeout_ms"]?.GetValue<int>() ?? 10000;
            var command = payload["command"]?.GetValue<string>() ?? throw new ArgumentException("Command is required.");
            var workdir = payload["workdir"]?.GetValue<string>() ?? "";
            if (System.Text.Encoding.UTF8.GetByteCount(command) > 65536 || System.Text.Encoding.UTF8.GetByteCount(workdir) > 32768) throw new ArgumentException("Conch command/workdir exceeds limits.");
            bool background = payload["background"]?.GetValue<bool>() ?? false;
            payload.Remove("background"); payload["timeout_ms"] = background ? wait : 7200000;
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
            return new((await WaitConchAsync(client, jobId, wait, token, progress).ConfigureAwait(false)).Json);
        }
        if (tool == "shell_job_wait") return new((await WaitConchAsync(client, payload["job_id"]!.GetValue<string>(), payload["timeout_ms"]!.GetValue<int>(), token, progress).ConfigureAwait(false)).Json);
        string path = tool switch { "shell_job_list" => "/jobs/list", "shell_job_get" => "/jobs/get", "shell_job_stop" => "/jobs/stop",
            _ => throw new ArgumentException("Unknown Conch tool.") };
        return new((await client.PostAsync(path, new(payload.ToJsonString()), token).ConfigureAwait(false)).Json);
    }
    private static async Task<JsonObjectPayload> WaitConchAsync(ConchClient client, string id, int milliseconds, CancellationToken token, ToolProgress? progress)
    {
        if (milliseconds is < 1 or > 295000) throw new ArgumentOutOfRangeException(nameof(milliseconds));
        var clock = Stopwatch.StartNew();
        JsonObjectPayload? last = null;
        string? displayed = null;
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
                if (status is "succeeded" or "failed" or "stopped" or "timed_out" or "interrupted") return result;
                if (status is not ("running" or "stopping" or "settling")) throw new InvalidDataException("Unknown Conch job state.");
            }
            else throw new InvalidDataException("Conch job response has no lifecycle state.");
            if (progress is not null && result.Element.TryGetProperty("output", out var field) &&
                field.ValueKind == JsonValueKind.String && field.GetString() is { Length: > 0 } text)
            {
                string current = text.Length > 16384 ? text[^16384..] : text;
                if (current != displayed) await progress(current).ConfigureAwait(false);
                displayed = current;
            }
            if (clock.ElapsedMilliseconds >= milliseconds) return new(JsonSerializer.Serialize(new { job_id = id, state = "running", durable = true,
                note = "Wait expired; keep this job_id. The same remote job was not killed or restarted.", result = result.Element }));
            int remaining = milliseconds - (int)Math.Min(int.MaxValue, clock.ElapsedMilliseconds);
            if (remaining > 0) await Task.Delay(Math.Min(500, remaining), token).ConfigureAwait(false);
        }
    }
}
