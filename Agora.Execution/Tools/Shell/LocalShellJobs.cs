using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Agora.Execution;

public sealed record ShellJobSnapshot(string JobId, string Command, string Workdir, bool Background, string State,
    string Output, bool Truncated, int? ExitCode, DateTimeOffset CreatedAt);

// Local jobs use the current user token. Only explicit cancellation kills a process tree.
public sealed class LocalShellJobs : IAsyncDisposable
{
    public const int MaximumWaitMilliseconds = 295000;
    public const int MaximumOutputBytes = 1024 * 1024;
    private readonly string journal;
    private readonly object gate = new();
    private readonly Dictionary<string, Job> jobs = new(StringComparer.Ordinal);
    private bool closed;
    public LocalShellJobs(string dataRoot) => journal = Path.Combine(dataRoot, "shell-jobs");

    public Task<ShellJobSnapshot> ExecuteAsync(string command, string workdir, int timeoutMilliseconds,
        bool background, CancellationToken runToken) =>
        ExecuteAsync(command, workdir, timeoutMilliseconds, background, runToken, 7200000, null);

    internal async Task<ShellJobSnapshot> ExecuteAsync(string command, string workdir, int timeoutMilliseconds,
        bool background, CancellationToken runToken, int backgroundLifetimeMs, ToolProgress? progress)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(command);
        ArgumentException.ThrowIfNullOrWhiteSpace(workdir);
        if (Encoding.UTF8.GetByteCount(command) > 65536 || Encoding.UTF8.GetByteCount(workdir) > 32768)
            throw new ArgumentException("Shell command or working directory exceeds its byte limit.");
        if (!Path.IsPathFullyQualified(workdir) || !Directory.Exists(workdir))
            throw new ArgumentException("Shell working directory must be an existing absolute directory.");
        ValidateWait(timeoutMilliseconds);
        runToken.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Local Shell requires Windows.");
        var start = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
            "WindowsPowerShell", "v1.0", "powershell.exe"))
        {
            WorkingDirectory = workdir, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var arg in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-EncodedCommand",
            Convert.ToBase64String(Encoding.Unicode.GetBytes("[Console]::OutputEncoding=[Text.UTF8Encoding]::new($false); $ProgressPreference='SilentlyContinue'; " +
                "& ([ScriptBlock]::Create([Text.Encoding]::Unicode.GetString([Convert]::FromBase64String([Console]::ReadLine()))))")) })
            start.ArgumentList.Add(arg);
        Job job;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(closed, this);
            job = new Job(Guid.NewGuid().ToString("N"), command, workdir, background);
            try { Persist(job.Snapshot()); }
            catch { job.Process.Dispose(); job.ProcessTree.Dispose(); throw; }
            job.Process.StartInfo = start;
            try
            {
                job.Process.Start();
                job.ProcessTree.Attach(job.Process);
                job.Process.StandardInput.WriteLine(Convert.ToBase64String(Encoding.Unicode.GetBytes(command)));
                job.Process.StandardInput.Close();
            }
            catch
            {
                try { if (!job.Process.HasExited) job.Process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                job.Process.Dispose();
                job.ProcessTree.Dispose();
                job.State = "interrupted";
                Persist(job.Snapshot());
                throw;
            }
            jobs.Add(job.Id, job);
            if (!background) job.OwnerCancellation = runToken.Register(() => Stop(job));
            int runtime = background ? Math.Clamp(backgroundLifetimeMs, 1000, 7200000) : 7200000;
            job.Deadline = new Timer(_ => Stop(job, timedOut: true), null, runtime, Timeout.Infinite);
            job.Completion = ObserveAsync(job);
        }
        return await WaitWithProgressAsync(job.Id, timeoutMilliseconds, runToken, !background, progress).ConfigureAwait(false);
    }

    public Task<ShellJobSnapshot> WaitAsync(string id, int timeoutMilliseconds, CancellationToken token, bool wait = true) =>
        WaitWithProgressAsync(id, timeoutMilliseconds, token, wait, null);

    internal async Task<ShellJobSnapshot> WaitWithProgressAsync(string id, int timeoutMilliseconds, CancellationToken token,
        bool wait, ToolProgress? progress)
    {
        ValidateWait(timeoutMilliseconds);
        Job? job;
        lock (gate) jobs.TryGetValue(id, out job);
        if (job is null) return ReadArchived(id);
        if (wait)
        {
            var elapsed = Stopwatch.StartNew();
            int seen = 0;
            while (elapsed.ElapsedMilliseconds < timeoutMilliseconds)
            {
                int remaining = Math.Max(1, timeoutMilliseconds - (int)elapsed.ElapsedMilliseconds);
                int window = progress is null ? remaining : Math.Min(250, remaining);
                try
                {
                    await job.Completion.WaitAsync(TimeSpan.FromMilliseconds(window), token).ConfigureAwait(false);
                    break;
                }
                catch (TimeoutException) { /* A wait budget is not a process runtime limit. */ }
                if (progress is null) break;
                string? latest = null;
                lock (job.Gate)
                {
                    if (job.Output.Length > seen)
                    {
                        seen = job.Output.Length;
                        int count = Math.Min(16384, seen);
                        latest = job.Output.ToString(seen - count, count);
                    }
                }
                if (latest is not null) await progress(latest).ConfigureAwait(false);
            }
        }
        return job.Snapshot();
    }

    public ShellJobSnapshot Get(string id)
    {
        lock (gate) if (jobs.TryGetValue(id, out var job)) return job.Snapshot();
        return ReadArchived(id);
    }

    public IReadOnlyList<ShellJobSnapshot> List()
    {
        var result = new Dictionary<string, ShellJobSnapshot>(StringComparer.Ordinal);
        if (Directory.Exists(journal))
            foreach (var path in Directory.EnumerateFiles(journal, "*.json"))
            {
                var item = ReadArchived(Path.GetFileNameWithoutExtension(path));
                result.Add(item.JobId, item);
            }
        lock (gate) foreach (var job in jobs.Values) result[job.Id] = job.Snapshot();
        return result.Values.OrderBy(j => j.CreatedAt).ToArray();
    }

    public async Task<ShellJobSnapshot> StopAsync(string id, CancellationToken token)
    {
        Job? job;
        lock (gate) jobs.TryGetValue(id, out job);
        if (job is null) return ReadArchived(id);
        Stop(job);
        await job.Completion.WaitAsync(token).ConfigureAwait(false);
        return job.Snapshot();
    }

    private static void Stop(Job job, bool timedOut = false)
    {
        lock (job.Gate)
        {
            if (job.State != "running") return;
            job.State = "stopping";
            job.TimedOut = timedOut;
            try { job.ProcessTree.Stop(); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { job.State = "running"; }
        }
    }

    private async Task ObserveAsync(Job job)
    {
        try
        {
            var output = PumpAsync(job, job.Process.StandardOutput);
            var errors = PumpAsync(job, job.Process.StandardError);
            await job.Process.WaitForExitAsync().ConfigureAwait(false);
            lock (job.Gate) job.ProcessTree.Stop();
            await Task.WhenAll(output, errors).ConfigureAwait(false);
            lock (job.Gate)
            {
                job.ExitCode = job.Process.ExitCode;
                job.State = job.State == "stopping" ? job.TimedOut ? "timed_out" : "stopped" : job.ExitCode == 0 ? "succeeded" : "failed";
            }
        }
        catch
        {
            Stop(job);
            lock (job.Gate) job.State = "interrupted";
            throw;
        }
        finally
        {
            job.Deadline?.Dispose();
            job.OwnerCancellation.Dispose();
            job.ProcessTree.Dispose();
            Persist(job.Snapshot());
        }
    }

    private static async Task PumpAsync(Job job, StreamReader reader)
    {
        var buffer = new char[4096];
        int read;
        while ((read = await reader.ReadAsync(buffer).ConfigureAwait(false)) != 0)
            lock (job.Gate)
            {
                var text = new string(buffer, 0, read);
                var bytes = Encoding.UTF8.GetBytes(text);
                var remaining = MaximumOutputBytes - job.OutputBytes;
                if (bytes.Length <= remaining) { job.Output.Append(text); job.OutputBytes += bytes.Length; }
                else
                {
                    var count = 0;
                    while (count < read && Encoding.UTF8.GetByteCount(buffer, 0, count + 1) <= remaining) count++;
                    if (count > 0 && char.IsHighSurrogate(buffer[count - 1])) count--;
                    job.Output.Append(buffer, 0, count);
                    job.OutputBytes += Encoding.UTF8.GetByteCount(buffer, 0, count);
                    job.Truncated = true;
                }
            }
    }

    private ShellJobSnapshot ReadArchived(string id)
    {
        if (!Guid.TryParseExact(id, "N", out _)) throw new ArgumentException("Invalid Shell job identity.", nameof(id));
        var snapshot = JsonSerializer.Deserialize<ShellJobSnapshot>(File.ReadAllText(Path.Combine(journal, id + ".json")))
            ?? throw new InvalidDataException("Invalid Shell job journal.");
        if (snapshot.JobId != id) throw new InvalidDataException("Shell job journal identity does not match.");
        return snapshot.State is "running" or "stopping" ? snapshot with { State = "interrupted" } : snapshot;
    }

    private readonly object journalGate = new();
    private void Persist(ShellJobSnapshot snapshot)
    {
        lock (journalGate)
        {
            Directory.CreateDirectory(journal);
            var target = Path.Combine(journal, snapshot.JobId + ".json");
            var temporary = target + ".tmp";
            try
            {
                using (var file = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    JsonSerializer.Serialize(file, snapshot);
                    file.Flush(flushToDisk: true);
                }
                File.Move(temporary, target, overwrite: true);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
    }

    private static void ValidateWait(int milliseconds)
    {
        if (milliseconds is < 1 or > MaximumWaitMilliseconds) throw new ArgumentOutOfRangeException(nameof(milliseconds));
    }

    public async ValueTask DisposeAsync()
    {
        Job[] owned;
        lock (gate) { if (closed) return; closed = true; owned = jobs.Values.ToArray(); }
        foreach (var job in owned) Stop(job);
        try { await Task.WhenAll(owned.Select(j => j.Completion)).ConfigureAwait(false); }
        finally { foreach (var job in owned) job.Process.Dispose(); }
    }

    private sealed class Job(string id, string command, string workdir, bool background)
    {
        public object Gate { get; } = new();
        public string Id { get; } = id;
        public Process Process { get; } = new();
        public WindowsProcessJob ProcessTree { get; } = new();
        public StringBuilder Output { get; } = new();
        public int OutputBytes;
        public bool Truncated;
        public bool TimedOut;
        public Timer? Deadline;
        public string State = "running";
        public int? ExitCode;
        public CancellationTokenRegistration OwnerCancellation;
        public Task Completion = Task.CompletedTask;
        private readonly DateTimeOffset created = DateTimeOffset.UtcNow;
        public ShellJobSnapshot Snapshot()
        {
            lock (Gate) return new(Id, command, workdir, background, State, Output.ToString(), Truncated, ExitCode, created);
        }
    }
}
