using System.Diagnostics;
using Agora.Storage;
using Renci.SshNet;
using Target = Agora.Execution.ShellDeviceCatalog.Target;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Agora.Execution;

public sealed partial class DesktopRuntime
{
    public bool LocalShellEnabled => ReadSwitch("localShellEnabled", false);
    private Target[] Targets() => ShellDevices.Targets(LocalShellEnabled);

    private void CheckShellTarget(string id, Target target, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!ShellEnabled || !ChatSwitch(id, "shellEnabled") || !Targets().Contains(target))
            throw new ArgumentException("Shell access is disabled or the selected device changed.");
    }

    private static Target SelectTarget(Target[] targets, string? name, bool standard)
    {
        var matches = targets.Where(t => (!standard || t.Ssh is null) &&
            (string.IsNullOrWhiteSpace(name) || t.Name.Equals(name, StringComparison.OrdinalIgnoreCase))).ToArray();
        return matches.Length == 1 ? matches[0] : throw new ArgumentException("Unknown, unavailable or ambiguous server. Use shell_list.");
    }

    private AgentToolRegistry ShellTools(string conversationId, bool automation)
    {
        var targets = Targets();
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
        if (!ShellEnabled || !ChatSwitch(id, "shellEnabled")) return new("Shell access is disabled.", true);
        var data = JsonNode.Parse(args.GetRawText())!.AsObject();
        string Field(string key) => data[key]?.GetValue<string>() ?? "";
        string intent = Field("description");
        if (Encoding.UTF8.GetByteCount(intent) > 4096) throw new ArgumentException("Description exceeds 4 KiB.");
        if (name == "shell_list")
        {
            var current = Targets();
            return new(JsonSerializer.Serialize(new { type = name, devices = devices.Where(current.Contains).Select(t => t.Describe()) }));
        }
        if (name == "file_transfer") return await TransferAsync(id, devices, data, token, progress, automation).ConfigureAwait(false);
        var target = SelectTarget(devices, Field("server"), name.StartsWith("shell_job_") || name == "file_view_image");
        CheckShellTarget(id, target, token);
        // Report the resolved device the same way Compose's TargetResolved event does,
        // even when the model omitted the optional server argument.
        if (progress is not null) await progress(null, null, target.Name).ConfigureAwait(false);
        if (progress is not null) CheckShellTarget(id, target, token);
        data.Remove("server");
        if (name == "file_view_image")
        {
            string path = Field("path");
            var bytes = await LoadShellImageAsync(target, path, token).ConfigureAwait(false);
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
            if (!await ShellConfirmation.ConfirmAsync(id, target.Name, summary, token, target.TrustKey,
                    ShellApprovalTool.Capture(name, data), automation).ConfigureAwait(false))
                return new("Shell operation was refused.", true);
            CheckShellTarget(id, target, token);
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
        if (!result.IsError && JsonNode.Parse(result.Content) is JsonObject envelope)
        {
            envelope["server"] = target.Name;
            envelope["type"] = name == "file_multi_edit" ? "file_edit" : name;
            if (name.StartsWith("file_", StringComparison.Ordinal) && Field("path").Length > 0) envelope["path"] ??= Field("path");
            if (name == "file_write")
            {
                envelope["sha256"] ??= ShellFiles.Hash(Encoding.UTF8.GetBytes(Field("content")));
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
                    int remaining = 99000 - target.Name.Length - JsonEncodedText.Encode(Field("path")).EncodedUtf8Bytes.Length
                        - JsonEncodedText.Encode(Field("pattern")).EncodedUtf8Bytes.Length;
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
            var all = ShellJobs.List();
            var jobs = all.Reverse().Skip(offset).Take(limit).Select(j => new { job_id = j.JobId, command = j.Command,
                workdir = j.Workdir, state = j.State, background = j.Background, created_at = j.CreatedAt, exit_code = j.ExitCode });
            return Result(new { type = tool, server, jobs, offset, limit, total = all.Count, has_more = (long)offset + limit < all.Count });
        }
        string job = data["job_id"]?.GetValue<string>() ?? "";
        int wait = Math.Min(295000, data["timeout_ms"]?.GetValue<int>() ?? 0);
        var snapshot = tool switch
        {
            "shell_exec" => await ShellJobs.ExecuteAsync(data["command"]!.GetValue<string>(),
                data["workdir"]?.GetValue<string>() is { Length: > 0 } path ? path : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                wait, data["background"]?.GetValue<bool>() ?? false, token, data["timeout_ms"]!.GetValue<int>(), progress).ConfigureAwait(false),
            "shell_job_get" => ShellJobs.Get(job),
            "shell_job_wait" => await ShellJobs.WaitWithProgressAsync(job, wait, token, true, progress).ConfigureAwait(false),
            "shell_job_stop" => await ShellJobs.StopAsync(job, token).ConfigureAwait(false),
            _ => throw new ArgumentException("Unknown Shell tool.")
        };
        return Result(new { type = tool, server, job_id = snapshot.JobId, command = snapshot.Command, workdir = snapshot.Workdir,
            background = snapshot.Background, state = snapshot.State, output = snapshot.Output, truncated = snapshot.Truncated,
            exit_code = snapshot.ExitCode, created_at = snapshot.CreatedAt, durable = true,
            note = snapshot.State == "running" && !snapshot.Background && tool is "shell_exec" or "shell_job_wait"
                ? "Wait expired. The same job is still running. Use shell_job_wait with this job_id." : null });
    }

    internal Task<byte[]> ReadImageSourceAsync(string conversationId, string server, string path, CancellationToken token)
    {
        var target = SelectTarget(Targets(), server, true);
        CheckShellTarget(conversationId, target, token);
        return LoadShellImageAsync(target, path, token);
    }

    private static async Task<byte[]> LoadShellImageAsync(Target target, string path, CancellationToken token)
    {
        const int max = 20 * 1024 * 1024;
        byte[] bytes;
        if (target.Client is { } client)
        {
            var image = await client.PostAsync("/file/image", new(JsonSerializer.Serialize(new { path })), token).ConfigureAwait(false);
            string data = image.Element.GetProperty("data").GetString() ?? "";
            if (data.Length > (max + 2) / 3 * 4) throw new InvalidDataException("Image exceeds 20 MiB.");
            bytes = Convert.FromBase64String(data);
        }
        else
        {
            await using var input = File.OpenRead(ShellFiles.LocalPath(path));
            if (input.Length > max) throw new InvalidDataException("Image exceeds 20 MiB.");
            bytes = new byte[input.Length];
            await input.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        }
        if (bytes.Length > max) throw new InvalidDataException("Image exceeds 20 MiB.");
        ShellImages.Mime(bytes);
        return bytes;
    }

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

    public IReadOnlyList<SshServerConfiguration> SshConfigurations =>
        ShellDevices.Read().Select(entry => entry.Ssh).OfType<SshServerConfiguration>().ToArray();
    public bool HasSshSession(string id) => ShellDevices.HasSshSession(id);
    public bool UsesSshPrivateKey(string id) => ShellDevices.Read().Any(entry => entry.Ssh?.Id == id && entry.UsesPrivateKey);
    public void SaveSsh(SshServerConfiguration server, string? password = null, string? privateKey = null, string? passphrase = null,
        bool replaceProtocol = false) => ShellDevices.SaveSsh(server, password, privateKey, passphrase, replaceProtocol);
    public void RemoveSsh(string id) => ShellDevices.Remove(true, id);

    // Capture the key at transport negotiation and reject the connection before authentication.
    public static async Task<string> ProbeSshFingerprintAsync(string host, int port, CancellationToken token)
    {
        using var ssh = new SshClient(host, port, "probe", "");
        string? fingerprint = null;
        ssh.HostKeyReceived += (_, e) => { fingerprint = "SHA256:" + e.FingerPrintSHA256; e.CanTrust = false; };
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(15));
        try { await ssh.ConnectAsync(limit.Token).ConfigureAwait(false); }
        catch (Exception) when (fingerprint is not null && !limit.IsCancellationRequested) { return fingerprint; }
        throw new IOException("Could not capture the SSH host key.");
    }
}

internal static class ShellImages
{
    public static string Mime(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })) return "image/png";
        if (bytes.StartsWith(new byte[] { 255, 216, 255 })) return "image/jpeg";
        if (bytes.StartsWith("GIF87a"u8) || bytes.StartsWith("GIF89a"u8)) return "image/gif";
        if (bytes.StartsWith("RIFF"u8) && bytes.Length >= 12 && bytes[8..].StartsWith("WEBP"u8)) return "image/webp";
        throw new InvalidDataException("Unsupported image format.");
    }
}
