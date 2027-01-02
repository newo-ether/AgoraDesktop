using Target = Agora.Execution.ShellDeviceCatalog.Target;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Agora.Execution;

internal sealed class ShellTransfers(string root, ShellToolAccess access, ShellConfirmationController confirmation)
{
    private const int TransferChunk = 256 * 1024;
    private const long TransferMax = 1024L * 1024 * 1024;

    internal async Task<AgentToolResult> TransferAsync(string conversation, Target[] devices, JsonObject args,
        CancellationToken token, ToolProgress? progress, bool automation)
    {
        string Required(string key) => args[key]?.GetValue<string>() is { } value && !string.IsNullOrWhiteSpace(value)
            ? value : throw new ArgumentException(key + " is required.");
        var source = ShellToolAccess.SelectTarget(devices, Required("source_server"), true);
        var destination = ShellToolAccess.SelectTarget(devices, Required("destination_server"), true);
        string from = Required("source_path"), to = Required("destination_path");
        bool overwrite = args["overwrite"]?.GetValue<bool>() ?? false;
        if (source.Client is null) from = ShellFiles.LocalPath(from);
        if (destination.Client is null) to = ShellFiles.LocalPath(to);
        void Check()
        {
            token.ThrowIfCancellationRequested();
            var current = access.Targets();
            if (!access.Enabled(conversation) || !current.Contains(source) || !current.Contains(destination))
                throw new IOException("A transfer endpoint changed or Shell access was disabled.");
        }
        long checkedAt = 0;
        void CheckChunk()
        {
            token.ThrowIfCancellationRequested();
            long now = Environment.TickCount64;
            if (now - checkedAt < 250) return;
            Check();
            checkedAt = now;
        }
        Check();
        string summary = $"Copy {source.Name}:{from}\nto {destination.Name}:{to}" + (overwrite ? "\nOverwrite existing file" : "");
        if (!await confirmation.ConfirmAsync(conversation, destination.Name, summary, token, destination.TrustKey,
                preview: null, automation: automation).ConfigureAwait(false))
            return new("File transfer was refused.", true);
        int last = -1;
        async Task ReportAsync(int percent)
        {
            if (progress is null || percent <= last) return;
            last = percent;
            await progress("Copying file", percent).ConfigureAwait(false);
        }
        Check();
        await ReportAsync(0).ConfigureAwait(false);
        bool fromDirect = await CheckSupportAsync(source.Client, token).ConfigureAwait(false);
        bool toDirect = await CheckSupportAsync(destination.Client, token).ConfigureAwait(false);
        long size;
        string hash;
        if (source.Client is { } input)
        {
            var info = await input.TransferAsync("info", new { path = from }, token).ConfigureAwait(false);
            size = info["size"]!.GetValue<long>();
            hash = info["sha256"]!.GetValue<string>().ToLowerInvariant();
            from = info["path"]!.GetValue<string>();
        }
        else
        {
            if ((File.GetAttributes(from) & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                throw new IOException("Transfer source must be a regular file.");
            await using var stream = File.OpenRead(from);
            size = stream.Length;
            if (size > TransferMax) throw new IOException("File exceeds 1 GiB.");
            hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false));
        }
        if (size is < 0 or > TransferMax || hash.Length != 64 || !hash.All(Uri.IsHexDigit))
            throw new IOException("Invalid source length or digest.");
        bool direct = false;
        AgentToolResult Receipt(string status) => new(JsonSerializer.Serialize(new { type = "file_transfer", ok = true, direct, status,
            source_server = source.Name, source_path = from, destination_server = destination.Name, destination_path = to,
            bytes = size, source_sha256 = hash, destination_sha256 = hash }));
        if (source == destination && string.Equals(from, to,
            source.Client is null ? ExecutionPlatform.Current.PathComparison : StringComparison.Ordinal))
            return Receipt("unchanged");

        if (size > 0 && source != destination && fromDirect && toDirect)
        {
            using var probe = CancellationTokenSource.CreateLinkedTokenSource(token);
            probe.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                var peer = await source.Client!.SealReadAsync(true, new { }, probe.Token).ConfigureAwait(false);
                var reply = await destination.Client!.TransferAsync("probe", new { peer }, probe.Token).ConfigureAwait(false);
                direct = reply["direct"]?.GetValue<bool>() == true;
            }
            catch (Exception) when (!token.IsCancellationRequested) { /* Only preflight may fall back to relay. */ }
        }
        string spool = Path.Combine(root, ".transfer-" + Guid.NewGuid().ToString("N"));
        await using var staged = direct ? null : new FileStream(spool, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
            TransferChunk, FileOptions.DeleteOnClose | FileOptions.Asynchronous);
        if (staged is not null)
        {
            await using var local = source.Client is null ? File.OpenRead(from) : null;
            byte[] buffer = new byte[TransferChunk];
            for (long offset = 0; offset < size; offset += TransferChunk)
            {
                CheckChunk();
                int count = (int)Math.Min(TransferChunk, size - offset);
                if (local is not null)
                {
                    if (local.Length != size) throw new IOException("Source changed during transfer.");
                    await local.ReadExactlyAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                }
                else
                {
                    var read = await source.Client!.TransferAsync("read", new { path = from, offset, size }, token).ConfigureAwait(false);
                    string encoded = read["data"]!.GetValue<string>();
                    if (read["offset"]!.GetValue<long>() != offset || read["size"]!.GetValue<long>() != size ||
                        encoded.Length > (TransferChunk + 2) / 3 * 4 || !Convert.TryFromBase64String(encoded, buffer, out int actual) || actual != count)
                        throw new IOException("Invalid source chunk.");
                }
                await staged.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                await ReportAsync((int)((offset + count) * 50 / size)).ConfigureAwait(false);
            }
            await VerifyTransferAsync(staged, size, hash, token).ConfigureAwait(false);
        }
        Check();
        if (destination.Client is null)
        {
            var staging = to + "." + Guid.NewGuid().ToString("N") + ".tmp";
            if (File.Exists(to) && (File.GetAttributes(to) & (FileAttributes.Device | FileAttributes.ReparsePoint)) != 0)
                throw new IOException("Destination is not a regular file.");
            bool created = false;
            try
            {
                await using (var output = new FileStream(staging, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
                {
                    created = true;
                    var buffer = new byte[TransferChunk];
                    while (await staged!.ReadAsync(buffer, token).ConfigureAwait(false) is int count && count > 0)
                    {
                        CheckChunk();
                        await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                        await ReportAsync(50 + (int)(output.Position * 49 / size)).ConfigureAwait(false);
                    }
                    await VerifyTransferAsync(output, size, hash, token).ConfigureAwait(false);
                }
                Check();
                File.Move(staging, to, overwrite);
                created = false;
            }
            finally { if (created) File.Delete(staging); }
        }
        else
        {
            var receipt = await PublishRemoteAsync(new(destination.Client, to, overwrite, size, hash), new(staged, source.Client, from),
                Check, CheckChunk, ReportAsync, token).ConfigureAwait(false);
            if (receipt["size"]!.GetValue<long>() != size || !hash.Equals(receipt["sha256"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase))
                throw new IOException("Invalid committed destination receipt. Inspect the destination before retrying.");
            to = receipt["path"]!.GetValue<string>();
        }
        return Receipt("copied");
    }

    private static async Task<bool> CheckSupportAsync(ConchClient? client, CancellationToken token)
    {
        if (client is null) return false;
        var caps = await client.TransferAsync("capabilities", new { }, token).ConfigureAwait(false);
        if (caps["chunk_bytes"]?.GetValue<int>() != TransferChunk || caps["max_bytes"]?.GetValue<long>() < TransferMax || caps["max_bytes"] is null)
            throw new IOException("Incompatible Conch transfer protocol.");
        return client.CanDelegate && caps["direct"]?.GetValue<bool>() == true;
    }

    private static async Task VerifyTransferAsync(FileStream file, long size, string hash, CancellationToken token)
    {
        file.Flush(true);
        file.Position = 0;
        if (file.Length != size || Convert.ToHexStringLower(await SHA256.HashDataAsync(file, token).ConfigureAwait(false)) != hash)
            throw new IOException("Transfer digest mismatch. No destination was published.");
        file.Position = 0;
    }

    private sealed record RemoteUpload(ConchClient Remote, string Path, bool Overwrite, long Size, string Hash);
    private sealed record TransferInput(Stream? Spool, ConchClient? Source, string From);

    private static async Task<JsonObject> PublishRemoteAsync(RemoteUpload upload, TransferInput input,
        Action check, Action checkChunk, Func<int, Task> report, CancellationToken token)
    {
        var (remote, path, overwrite, size, hash) = upload;
        var (spool, source, from) = input;
        string id = Guid.NewGuid().ToString("N");
        bool committed = false;
        try
        {
            var start = await remote.TransferAsync("begin", new { id, path, size, sha256 = hash, overwrite }, token).ConfigureAwait(false);
            if (start["id"]?.GetValue<string>() != id || start["state"]?.GetValue<string>() != "writing")
                throw new IOException("Invalid staging receipt.");
            byte[] buffer = new byte[TransferChunk];
            for (long offset = 0; offset < size; offset += TransferChunk)
            {
                checkChunk();
                int count = (int)Math.Min(TransferChunk, size - offset);
                object payload;
                if (spool is not null)
                {
                    await spool.ReadExactlyAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                    payload = new { id, offset, data = Convert.ToBase64String(buffer, 0, count) };
                }
                else
                {
                    var peer = await source!.SealReadAsync(false, new { path = from, offset, size }, token).ConfigureAwait(false);
                    payload = new { id, offset, size, peer };
                }
                JsonObject result;
                try { result = await remote.TransferAsync(spool is null ? "pull" : "chunk", payload, token).ConfigureAwait(false); }
                catch (Exception) when (!token.IsCancellationRequested)
                {
                    result = await remote.TransferAsync("status", new { id }, token).ConfigureAwait(false);
                    if (result["state"]?.GetValue<string>() != "writing") throw new IOException("Unknown chunk outcome. Do not replay.");
                }
                if (result["offset"]?.GetValue<long>() != offset + count) throw new IOException("Unexpected accepted chunk offset.");
                await report(spool is null ? (int)((offset + count) * 99 / size)
                    : 50 + (int)((offset + count) * 49 / size)).ConfigureAwait(false);
            }
            check();
            JsonObject receipt;
            try { receipt = await remote.TransferAsync("commit", new { id }, token).ConfigureAwait(false); }
            catch (Exception) when (!token.IsCancellationRequested)
            {
                receipt = await remote.TransferAsync("status", new { id }, token).ConfigureAwait(false);
            }
            if (receipt["id"]?.GetValue<string>() != id || receipt["state"]?.GetValue<string>() != "committed")
                throw new IOException("Unknown transfer outcome. Inspect the destination before retrying.");
            committed = true;
            return receipt;
        }
        finally
        {
            if (!committed)
            {
                using var abort = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try { await remote.TransferAsync("abort", new { id }, abort.Token).ConfigureAwait(false); }
                catch (Exception error) { System.Diagnostics.Trace.TraceWarning("Transfer abort outcome unknown ({0})", error.GetType().Name); }
            }
        }
    }
}
