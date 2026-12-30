using System.Text;
using Agora.Storage;

namespace Agora.Execution;

// One lifetime covers the copy into managed storage and the subsequent
// preparation. Only the copy belongs to the caller. Once appended, a draft
// owns its files and can resume preparation when that editor next opens.
internal sealed class ComposerImports(IDraftMediaStore store, DesktopSettingsStore settings,
    string root, Func<string, string, bool> asFileFor, Action<string> notify)
{
    private readonly record struct Job(string Owner, long Epoch, string Id, string Path, int? Frames, long? Interval)
    {
        public static Job For(string owner, long epoch, DraftAttachment item) =>
            new(owner, epoch, item.Id, item.StagedPath, item.FrameCount, item.IntervalMs);
    }

    private readonly object gate = new();
    private sealed class Preparation
    {
        internal Task Work = Task.CompletedTask;
        internal volatile bool Superseded;
    }
    private readonly Dictionary<Job, Preparation> tasks = [];
    private readonly CancellationTokenSource lifetime = new();
    private readonly TaskCompletionSource drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int operations;
    private bool closing;
    private volatile Func<string, string, CancellationToken, Task<PreparedDraftImage>>? imagePreparer;

    internal bool ImagesConfigured => imagePreparer != null;

    internal void Configure(Func<string, string, CancellationToken, Task<PreparedDraftImage>> prepare) =>
        imagePreparer = prepare;

    private sealed class Transfer(ComposerImports owner, CancellationTokenSource stop) : IDisposable
    {
        internal CancellationToken Token => stop.Token;
        public void Dispose()
        {
            stop.Dispose();
            owner.Finish();
        }
    }

    private Transfer Begin(CancellationToken caller)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(closing, this);
            var stop = CancellationTokenSource.CreateLinkedTokenSource(caller, lifetime.Token);
            operations++;
            return new(this, stop);
        }
    }

    private void Finish()
    {
        lock (gate)
        {
            if (--operations == 0 && closing) drained.TrySetResult();
        }
    }

    internal async Task CloseAsync()
    {
        Task[] pending;
        lock (gate)
        {
            closing = true;
            if (operations == 0) drained.TrySetResult();
            pending = tasks.Values.Select(entry => entry.Work).ToArray();
        }
        // Never invoke cancellation callbacks, observers, or SQLite under the
        // registry lock. A blocked stream may finish after cancellation.
        try { lifetime.Cancel(); }
        finally
        {
            try { await Task.WhenAll(pending.Append(drained.Task)).ConfigureAwait(false); }
            finally { lifetime.Dispose(); }
        }
    }

    internal async Task AddFilesAsync(string owner, IEnumerable<string> sources, string type, CancellationToken caller,
        long? expectedEpoch = null)
    {
        using var transfer = Begin(caller);
        var token = transfer.Token;
        long epoch = expectedEpoch ?? store.CaptureDraftEpoch(owner);
        var initialPair = store.NewChatSync.DefaultPair;
        await Task.Run(async () =>
        {
            foreach (string source in sources)
            {
                token.ThrowIfCancellationRequested();
                if (!Path.IsPathFullyQualified(source)) throw new ArgumentException("Image source must be local and absolute.");
                using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous);
                var kind = type == "file" ? NativeDraftMediaProcessor.FileType(source) : type;
                await StageAsync(owner, Path.GetFileName(source), input, kind, token, epoch, initialPair).ConfigureAwait(false);
            }
        }, token).ConfigureAwait(false);
    }

    internal async Task<string> UploadAsync(string owner, string name, Stream input, string type,
        CancellationToken caller, long? epoch = null, Func<DraftAttachment, string?, CancellationToken, bool>? tryAppend = null)
    {
        using var transfer = Begin(caller);
        return await StageAsync(owner, name, input, type, transfer.Token, epoch ?? store.CaptureDraftEpoch(owner),
            store.NewChatSync.DefaultPair, tryAppend).ConfigureAwait(false);
    }

    private async Task<string> StageAsync(string owner, string fileName, Stream input, string type,
        CancellationToken token, long epoch, string? initialPair,
        Func<DraftAttachment, string?, CancellationToken, bool>? tryAppend = null)
    {
        token.ThrowIfCancellationRequested();
        bool asFile = asFileFor(owner, type);
        if (!asFile && type == "image" && imagePreparer is null) throw new InvalidOperationException("Image import is not configured.");
        string id = Guid.NewGuid().ToString("N");
        string directory = Path.Combine(root, "media", "drafts", id); Directory.CreateDirectory(directory);
        string staged = Path.Combine(directory, "source" + Path.GetExtension(fileName));
        DraftAttachment item;
        try
        {
            await CopySourceAsync(input, staged, token).ConfigureAwait(false);
            item = new DraftAttachment(id, fileName, staged, asFile ? staged : null,
                asFile ? "ready" : "processing", Type: type, AsFile: asFile);
            bool appended = tryAppend?.Invoke(item, initialPair, token) ?? store.TryUpdateComposerDraft(owner, epoch,
                current =>
                {
                    token.ThrowIfCancellationRequested();
                    return current with { Attachments = current.Attachments.Append(item).ToArray() };
                }, initialPair) is not null;
            if (!appended)
                throw new InvalidOperationException("The draft was deleted during upload.");
        }
        catch { if (Directory.Exists(directory)) Directory.Delete(directory, true); throw; }
        // A committed draft owns the source even if a notification or the
        // preparation scheduler fails. Its next open can restart preparation.
        notify(owner);
        if (!asFile) Start(owner, item, epoch);
        return id;
    }

    internal ComposerDraft Open(string owner)
    {
        using var transfer = Begin(default);
        long epoch = store.CaptureDraftEpoch(owner);
        var draft = store.ReadComposerDraft(owner);
        foreach (var item in draft.Attachments)
            if (item.State == "processing" && (item.Type is "file" or "pdf" or "video" || ImagesConfigured))
                Start(owner, item, epoch);
        return draft;
    }

    internal async Task<ComposerDraft> ResolveAsync(FrozenComposerInput input, long epoch, CancellationToken caller)
    {
        using var transfer = Begin(caller);
        var token = transfer.Token;
        Task[] pending;
        lock (gate)
        {
            pending = input.Attachments.Select(item => tasks.GetValueOrDefault(Job.For(input.Owner, epoch, item))?.Work)
                .OfType<Task>().ToArray();
        }
        // Cancelling a waiting send never cancels the user's import.
        await Task.WhenAll(pending).WaitAsync(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var current = store.ReadComposerDraft(input.Owner);
        if (epoch != store.CaptureDraftEpoch(input.Owner)) throw new InvalidOperationException("Composer owner changed.");
        token.ThrowIfCancellationRequested();
        return current;
    }

    internal void Start(string owner, DraftAttachment item, long epoch)
    {
        var key = Job.For(owner, epoch, item);
        lock (gate)
        {
            if (closing || tasks.GetValueOrDefault(key) is { Superseded: false }) return;
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var previous = tasks.Where(entry => string.Equals(entry.Key.Path, key.Path, comparison))
                .Select(entry => entry.Value.Work).ToArray();
            operations++;
            var preparation = new Preparation();
            tasks[key] = preparation;
            preparation.Work = Task.Run(() => ProcessAsync(key, item, preparation, previous, lifetime.Token));
        }
    }

    private async Task ProcessAsync(Job key, DraftAttachment item, Preparation preparation,
        Task[] previous, CancellationToken token)
    {
        var target = new ComposerAttachmentTarget(key.Owner, key.Epoch, item.Id, Expected: item);
        bool reserved = false;
        try
        {
            // A restored draft may reuse an old source while its worker is
            // winding down. Serialize writes to that file, never unrelated IDs.
            if (previous.Length != 0)
                await Task.WhenAll(previous).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            token.ThrowIfCancellationRequested();
            store.BeginDraftPreparation(item.StagedPath);
            reserved = true;
            if (preparation.Superseded || store.CaptureDraftEpoch(key.Owner) != key.Epoch ||
                !store.ReadComposerDraft(key.Owner).Attachments.Any(item.SameVersion)) return;
            var prepared = await PrepareAsync(item, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            target.Apply(store, current => preparation.Superseded ? current : prepared, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Processing remains durable for its owner's next open.
        }
        catch (Exception error)
        {
            if (token.IsCancellationRequested) return;
            target.Apply(store, current => preparation.Superseded || token.IsCancellationRequested
                ? current : current with { Path = null, State = "failed", Error = error.GetType().Name });
        }
        finally
        {
            try { if (reserved) store.EndDraftPreparation(item.StagedPath); }
            finally
            {
                lock (gate)
                {
                    if (tasks.GetValueOrDefault(key) == preparation) tasks.Remove(key);
                }
                try { notify(key.Owner); }
                finally { Finish(); }
            }
        }
    }

    internal void Retry(ComposerAttachmentTarget target)
    {
        // An import may succeed while the client fails to decode its preview.
        using var transfer = Begin(default);
        var draft = target.Apply(store, item =>
        {
            if (item.State is not ("failed" or "ready")) return item;
            // Retire the old attempt before the retry can look identical to
            // its processing snapshot. The new worker still waits for its files.
            var key = Job.For(target.Owner, target.Epoch, item);
            lock (gate)
            {
                if (tasks.TryGetValue(key, out var previous)) previous.Superseded = true;
            }
            return item with { State = "processing", Error = null };
        });
        if (draft == null) return;
        notify(target.Owner);
        Start(target.Owner, draft.Attachments.Single(item => item.Id == target.Id), target.Epoch);
    }

    internal void Remove(ComposerAttachmentTarget target)
    {
        using var transfer = Begin(default);
        if (target.Apply(store, _ => null, removing: true) != null) notify(target.Owner);
    }

    internal bool SelectPdf(ComposerAttachmentTarget target, IReadOnlyList<int> pages)
    {
        using var transfer = Begin(default);
        if (pages.Count == 0 || pages.Distinct().Count() != pages.Count) throw new ArgumentException("Choose distinct PDF pages.");
        var draft = target.Apply(store, item =>
        {
            if (item.Type != "pdf" || item.State != "selecting" || item.Previews is not { } previews ||
                item.PageCount != previews.Count || pages.Any(page => page < 0 || page >= previews.Count))
                throw new InvalidOperationException("PDF selection is not ready.");
            var selected = pages.Order().ToArray();
            return item with { State = "ready", SelectedPages = selected, Artifacts = selected.Select(page => previews[page]).ToArray(), Path = previews[selected[0]] };
        });
        if (draft == null) return false;
        notify(target.Owner);
        return true;
    }

    internal async Task<bool> SelectVideoAsync(ComposerAttachmentTarget target,
        int frameCount, long intervalMs, CancellationToken caller)
    {
        using var transfer = Begin(caller);
        var token = transfer.Token;
        if (frameCount < 2 || intervalMs < 0) throw new ArgumentOutOfRangeException(nameof(frameCount));
        token.ThrowIfCancellationRequested();
        var source = target.Expected ?? store.ReadComposerDraft(target.Owner).Attachments.SingleOrDefault(item => item.Id == target.Id);
        if (source == null) return false;
        Task? inspection;
        var key = Job.For(target.Owner, target.Epoch, source);
        lock (gate) inspection = tasks.GetValueOrDefault(key)?.Work;
        if (inspection is not null) await inspection.WaitAsync(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var draft = target.Apply(store, item =>
        {
            if (item.StagedPath != source.StagedPath) return item;
            if (item.Type != "video" || item.State != "selecting" || item.DurationMs is not > 0)
                throw new InvalidOperationException("Video selection is not ready.");
            return item with { State = "processing", Error = null, FrameCount = frameCount, IntervalMs = intervalMs };
        }, token);
        if (draft == null) return false;
        Start(target.Owner, draft.Attachments.Single(item => item.Id == target.Id), target.Epoch);
        notify(target.Owner);
        return true;
    }

    // Imports from the local composer and remote input use the same bounds,
    // conversion policy and provider metadata. Neither owns the other's draft.
    internal static async Task CopySourceAsync(Stream input, string staged, CancellationToken token)
    {
        using (var output = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous))
        {
            if (input.CanSeek && input.Length - input.Position > 20 * 1024 * 1024) throw new InvalidDataException("Attachment exceeds20MiB.");
            var buffer = new byte[65536]; int count; long total = 0;
            while ((count = await input.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
            {
                total += count; if (total > 20 * 1024 * 1024) throw new InvalidDataException("Attachment exceeds20MiB.");
                await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
            }
            output.Flush(flushToDisk: true);
        }
        token.ThrowIfCancellationRequested();
    }

    internal async Task<DraftAttachment> PrepareAsync(DraftAttachment item, CancellationToken token)
    {
        if (item.Type is "pdf" or "video")
            return await NativeDraftMediaProcessor.PrepareAsync(item, token,
                ModelImagePolicy.From(settings.Read().Element)).ConfigureAwait(false);
        if (item.Type == "file")
        {
            using var reader = new StreamReader(item.StagedPath, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var text = new StringBuilder();
            var buffer = new char[8192];
            while (text.Length < 500_000)
            {
                int count = await reader.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, 500_000 - text.Length)),
                    token).ConfigureAwait(false);
                if (count == 0) break;
                text.Append(buffer, 0, count);
            }
            return item with { Path = item.StagedPath, Text = text.ToString(), State = "ready", Error = null };
        }
        var prepare = imagePreparer ?? throw new InvalidOperationException("Image import is not configured.");
        var prepared = await prepare(item.StagedPath, Path.GetDirectoryName(item.StagedPath)!, token).ConfigureAwait(false);
        return item with { Path = prepared.Path, State = "ready", Error = null };
    }
}
