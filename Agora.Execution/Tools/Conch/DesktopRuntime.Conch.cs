using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Storage;

namespace Agora.Execution;

public sealed record ConchServerConfiguration(string Id, string Name, Uri Endpoint, bool Enabled = false, string Description = "");

public sealed partial class DesktopRuntime
{
    public ShellDeviceCatalog ShellDevices { get; }
    public IReadOnlyList<ConchServerConfiguration> ConchConfigurations =>
        ShellDevices.Read().Select(entry => entry.Conch).OfType<ConchServerConfiguration>().ToArray();
    public bool HasConchSession(string id) => ShellDevices.Read().Any(entry => entry.Conch?.Id == id && entry.Configured);
    public void SaveConch(ConchServerConfiguration configuration, string? sessionKey = null, bool replaceProtocol = false) =>
        ShellDevices.SaveConch(configuration, sessionKey, replaceProtocol);
    public void RemoveConch(string id) => ShellDevices.Remove(false, id);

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
