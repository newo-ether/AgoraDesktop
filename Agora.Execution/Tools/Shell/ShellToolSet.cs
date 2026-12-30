using System.Diagnostics;
using Agora.Storage;
using Target = Agora.Execution.ShellDeviceCatalog.Target;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Agora.Execution;

internal sealed class ShellToolSet(ShellToolAccess access, LocalShellJobs jobs,
    ShellConfirmationController confirmation, ShellTransfers transfers,
    Func<bool> stopping)
{
    // The run owns a foreground job beyond individual poll timeouts. Stop
    // waits for cancellation callbacks, while application exit leaves the
    // remote job intact. This synchronous callback is the run drain barrier.
    private void OwnForegroundJob(ConchClient client, string jobId, CancellationToken token)
    {
        token.UnsafeRegister(_ =>
        {
            if (stopping()) return;
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try { client.PostAsync("/jobs/stop", new(JsonSerializer.Serialize(new { job_id = jobId })), stop.Token).GetAwaiter().GetResult(); }
            catch (Exception error) { System.Diagnostics.Trace.TraceWarning("Remote stop outcome unknown ({0})", error.GetType().Name); }
        }, null);
    }

    internal AgentToolRegistry Definitions(string conversationId, bool automation)
    {
        var targets = access.Targets();
        return LocalShellTools.Definitions(targets.Select(t => t.Name).ToArray(),
            targets.Where(t => t.Ssh is null).Select(t => t.Name).ToArray(),
            async (name, args, token, progress) =>
            {
                try { return await RunShellAsync(conversationId, targets, name, args, token, progress, automation).ConfigureAwait(false); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception e) when (e is ArgumentException or IOException or InvalidDataException or TimeoutException)
                {
                    return new(JsonSerializer.Serialize(new { type = name, error = e.Message }), true);
                }
            });
    }

    private async Task<AgentToolResult> RunShellAsync(string id, Target[] devices, string name, JsonElement args,
        CancellationToken token, ToolProgress? progress, bool automation)
    {
        if (!access.Enabled(id)) return new("Shell access is disabled.", true);
        var data = JsonNode.Parse(args.GetRawText())!.AsObject();
        string Field(string key) => data[key]?.GetValue<string>() ?? "";
        string intent = Field("description");
        if (Encoding.UTF8.GetByteCount(intent) > 4096) throw new ArgumentException("Description exceeds 4 KiB.");
        if (name == "shell_list")
        {
            var current = access.Targets();
            return new(JsonSerializer.Serialize(new { type = name, devices = devices.Where(current.Contains).Select(t => t.Describe()) }));
        }
        if (name == "file_transfer") return await transfers.TransferAsync(id, devices, data, token, progress, automation).ConfigureAwait(false);
        var target = ShellToolAccess.SelectTarget(devices, Field("server"), name.StartsWith("shell_job_") || name == "file_view_image");
        access.CheckShellTarget(id, target, token);
        // Report the resolved device the same way Compose's TargetResolved event does,
        // even when the model omitted the optional server argument.
        if (progress is not null) await progress(null, null, target.Name).ConfigureAwait(false);
        if (progress is not null) access.CheckShellTarget(id, target, token);
        data.Remove("server");
        if (name == "file_view_image")
        {
            string path = Field("path");
            var bytes = await ShellToolAccess.LoadShellImageAsync(target, path, token).ConfigureAwait(false);
            var mime = ShellImages.Mime(bytes);
            return new(JsonSerializer.Serialize(new { type = name, server = target.Name, path, mime_type = mime, size = bytes.Length }),
                Images: [new ToolImage(bytes, mime, Path.GetFileName(path))]);
        }
        if (name.StartsWith("file_", StringComparison.Ordinal)) ShellFiles.Validate(name, data);
        else if (name == "shell_exec")
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(Field("command"));
            if (Encoding.UTF8.GetByteCount(Field("command")) > 65536 || Encoding.UTF8.GetByteCount(Field("workdir")) > 32768)
                throw new ArgumentException("Command or workdir exceeds the byte limit.");
        }
        if (name is "shell_exec" or "shell_job_wait")
        {
            int timeout = data["timeout_ms"]?.GetValue<int>() ?? throw new ArgumentException("timeout_ms is required.");
            data["timeout_ms"] = Math.Clamp(timeout, 1, name == "shell_exec" && data["background"]?.GetValue<bool>() == true ? 7200000 : 295000);
        }
        if (name == "shell_job_list")
        {
            data["offset"] = Math.Max(0, data["offset"]?.GetValue<int>() ?? 0);
            data["limit"] = data["limit"]?.GetValue<int>() is > 0 and var count ? Math.Min(100, count) : 10;
        }
        string? summary = name switch
        {
            "shell_exec" => (data["background"]?.GetValue<bool>() == true ? "Start background job\n" : "") +
                (Field("workdir").Length > 0 ? Field("workdir") + "\n" : "") + Field("command"),
            "shell_job_stop" => "Stop Shell job " + Field("job_id"),
            "file_write" => "Write " + Field("path") + "\n" + Field("content"),
            "file_edit" or "file_multi_edit" => ShellFiles.Preview(data),
            _ => null
        };
        if (summary is not null)
        {
            if (intent.Length > 0) summary = intent + "\n\n" + summary;
            if (!await confirmation.ConfirmAsync(id, target.Name, summary, token, target.TrustKey,
                    ShellApprovalTool.Capture(name, data), automation).ConfigureAwait(false))
                return new("Shell operation was refused.", true);
            access.CheckShellTarget(id, target, token);
        }
        data.Remove("head_lines"); data.Remove("tail_lines");
        if (name != "shell_exec") data.Remove("description");

        AgentToolResult result;
        if (name.StartsWith("file_", StringComparison.Ordinal))
        {
            if (target.Client is not null) result = await ShellFiles.ConchAsync(target.Client, name, data, token).ConfigureAwait(false);
            else if (target.Ssh is not null) result = await target.Ssh.FileAsync(name, data, token).ConfigureAwait(false);
            else result = await Task.Run(() => new ShellFiles().Execute(name, data, token), token).ConfigureAwait(false);
        }
        else if (target.Client is not null) result = await ExecuteConchToolAsync(target.Client, name, data, token, progress).ConfigureAwait(false);
        else if (target.Ssh is not null) result = await target.Ssh.ExecuteAsync(data, token).ConfigureAwait(false);
        else result = await RunLocalAsync(name, data, token, progress).ConfigureAwait(false);
        return FormatResult(result, name, target, args, Field);
    }

    private static AgentToolResult FormatResult(AgentToolResult result, string name, Target target, JsonElement args,
        Func<string, string> field)
    {
        if (!result.IsError && JsonNode.Parse(result.Content) is JsonObject envelope)
        {
            envelope["server"] = target.Name;
            envelope["type"] = name == "file_multi_edit" ? "file_edit" : name;
            if (name.StartsWith("file_", StringComparison.Ordinal) && field("path").Length > 0) envelope["path"] ??= field("path");
            if (name == "file_write")
            {
                envelope["sha256"] ??= ShellFiles.Hash(Encoding.UTF8.GetBytes(field("content")));
                envelope["ok"] ??= true;
            }
            if (name is "file_edit" or "file_multi_edit")
            {
                envelope["replaced"] ??= envelope["replacements"]?.DeepClone();
                envelope["edits"] = args.TryGetProperty("edits", out var list) ? list.GetArrayLength() : 1;
            }
            if (name is "file_glob" or "file_grep")
            {
                if (envelope.Remove("skippedLargeFiles", out var large)) envelope["skipped_large_files"] = large;
                envelope["pattern"] = args.GetProperty("pattern").GetString();
                if (envelope[name == "file_glob" ? "files" : "matches"] is JsonArray rows)
                {
                    int remaining = 99000 - target.Name.Length - JsonEncodedText.Encode(field("path")).EncodedUtf8Bytes.Length
                        - JsonEncodedText.Encode(field("pattern")).EncodedUtf8Bytes.Length;
                    int keep = 0;
                    foreach (var row in rows)
                    {
                        remaining -= (row?.ToJsonString().Length ?? 4) + 1;
                        if (remaining < 0) break;
                        keep++;
                    }
                    if (keep < rows.Count)
                    {
                        envelope["truncated"] = true;
                        while (rows.Count > keep) rows.RemoveAt(rows.Count - 1);
                    }
                }
            }
            result = new(envelope.ToJsonString(), envelope["error"] is not null);
        }
        if (target.Client is not null && !result.IsError && name is "shell_exec" or "shell_job_get" or "shell_job_wait")
            return ShellAcknowledgement.Attach(target.Client, result);
        return result;
    }

    private async Task<AgentToolResult> RunLocalAsync(string tool, JsonObject data, CancellationToken token, ToolProgress? progress)
    {
        static AgentToolResult Result(object value) => new(JsonSerializer.Serialize(value));
        var server = LocalShellTools.ServerName;
        if (tool == "shell_job_list")
        {
            int offset = data["offset"]!.GetValue<int>(), limit = data["limit"]!.GetValue<int>();
            var all = jobs.List();
            var page = all.Reverse().Skip(offset).Take(limit).Select(j => new { job_id = j.JobId, command = j.Command,
                workdir = j.Workdir, state = j.State, background = j.Background, created_at = j.CreatedAt, exit_code = j.ExitCode });
            return Result(new { type = tool, server, jobs = page, offset, limit, total = all.Count, has_more = (long)offset + limit < all.Count });
        }
        string job = data["job_id"]?.GetValue<string>() ?? "";
        int wait = Math.Min(295000, data["timeout_ms"]?.GetValue<int>() ?? 0);
        var snapshot = tool switch
        {
            "shell_exec" => await jobs.ExecuteAsync(data["command"]!.GetValue<string>(),
                data["workdir"]?.GetValue<string>() is { Length: > 0 } path ? path : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                wait, data["background"]?.GetValue<bool>() ?? false, token, data["timeout_ms"]!.GetValue<int>(), progress).ConfigureAwait(false),
            "shell_job_get" => jobs.Get(job),
            "shell_job_wait" => await jobs.WaitWithProgressAsync(job, wait, token, true, progress).ConfigureAwait(false),
            "shell_job_stop" => await jobs.StopAsync(job, token).ConfigureAwait(false),
            _ => throw new ArgumentException("Unknown Shell tool.")
        };
        return Result(new { type = tool, server, job_id = snapshot.JobId, command = snapshot.Command, workdir = snapshot.Workdir,
            background = snapshot.Background, state = snapshot.State, output = snapshot.Output, truncated = snapshot.Truncated,
            exit_code = snapshot.ExitCode, created_at = snapshot.CreatedAt, durable = true,
            note = snapshot.State == "running" && !snapshot.Background && tool is "shell_exec" or "shell_job_wait"
                ? "Wait expired. The same job is still running. Use shell_job_wait with this job_id." : null });
    }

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
            OwnForegroundJob(client, jobId, token);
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
