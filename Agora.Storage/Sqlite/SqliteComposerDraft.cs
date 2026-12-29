using System.Collections.Concurrent;
using System.Text.Json;

namespace Agora.Storage;

public sealed record DraftAttachment(string Id, string FileName, string StagedPath, string? Path, string State, string? Error = null,
    string Type = "image", string? Text = null, IReadOnlyList<string>? Artifacts = null, IReadOnlyList<string>? Previews = null,
    int? PageCount = null, long? DurationMs = null, IReadOnlyList<int>? SelectedPages = null, int? FrameCount = null, long? IntervalMs = null,
    bool AsFile = false)
{
    // SQLite deserializes fresh lists on each read. Compare the projections by
    // value as well as the staged source and all user-controlled selections.
    public bool SameVersion(DraftAttachment other) =>
        this == other with { Artifacts = Artifacts, Previews = Previews, SelectedPages = SelectedPages } &&
        SameValues(Artifacts, other.Artifacts) && SameValues(Previews, other.Previews) &&
        SameValues(SelectedPages, other.SelectedPages);

    private static bool SameValues<T>(IReadOnlyList<T>? a, IReadOnlyList<T>? b) =>
        a == null ? b == null : b != null && a.SequenceEqual(b);

    public bool AcceptsPreparation(DraftAttachment next, bool allowFailure = false) =>
        State == "processing" && (next.State == "ready" || allowFailure && next.State == "failed")
            ? Id == next.Id && Type == next.Type && FileName == next.FileName &&
              StagedPath == next.StagedPath && FrameCount == next.FrameCount &&
              IntervalMs == next.IntervalMs && AsFile == next.AsFile &&
              SameValues(SelectedPages, next.SelectedPages)
            : SameVersion(next);

    public static bool MatchesSelection(IReadOnlyList<DraftAttachment> selected, IReadOnlyList<DraftAttachment> current) =>
        selected.Count == current.Count && selected.Zip(current).All(pair => pair.First.AcceptsPreparation(pair.Second));
}

public sealed record ComposerDraft(long Revision, long TextRevision, string Text, IReadOnlyList<DraftAttachment> Attachments)
{
    public string? SyncPair { get; init; }
    public bool ExplicitSyncChoice { get; init; }
    public static ComposerDraft Empty { get; } = new(0,0,"",Array.Empty<DraftAttachment>());
}
public sealed record DraftConsumption(string Owner, long TextRevision, string Text, IReadOnlyList<string> AttachmentIds, string? SyncPair = null)
{
    public long? Epoch { get; init; }
    public IReadOnlyList<DraftAttachment>? Prepared { get; init; }
    public bool Voice { get; init; }

    internal ComposerDraft Consume(ComposerDraft draft, long? currentEpoch)
    {
        if (Epoch != null && Epoch != currentEpoch)
            throw new InvalidOperationException("Composer owner changed.");
        bool clearText = draft.TextRevision == TextRevision && draft.Text == Text;
        var ids = AttachmentIds.ToHashSet(StringComparer.Ordinal);
        if (Prepared != null)
        {
            var actual = draft.Attachments.Where(item => ids.Contains(item.Id)).ToArray();
            if (!Prepared.Select(item => item.Id).SequenceEqual(AttachmentIds) ||
                actual.Length != Prepared.Count || !Prepared.Zip(actual).All(pair => pair.First.SameVersion(pair.Second)))
                throw new InvalidOperationException("Attachment selection changed before admission.");
            if (Voice && (!clearText || draft.Attachments.Count != actual.Length))
                throw new InvalidOperationException("The voice draft changed before submission.");
        }
        var remaining = draft.Attachments.Where(item => !ids.Contains(item.Id)).ToArray();
        if (!clearText && remaining.Length == draft.Attachments.Count) return draft;
        return draft with
        {
            Revision = checked(draft.Revision + 1), Text = clearText ? "" : draft.Text,
            TextRevision = clearText ? checked(draft.TextRevision + 1) : draft.TextRevision,
            Attachments = remaining,
            SyncPair = clearText && remaining.Length == 0 ? null : draft.SyncPair,
            ExplicitSyncChoice = (!clearText || remaining.Length != 0) && draft.ExplicitSyncChoice
        };
    }
}

public sealed partial class SqliteConversationStore
{
    // A draft can outlive a view. Invalidate only the deleted owners, including
    // writes and uploads queued before their first durable row existed.
    private readonly ConcurrentDictionary<string, long> draftEpochs = new(StringComparer.Ordinal);
    private long nextDraftEpoch;

    public long CaptureDraftEpoch(string owner) =>
        draftEpochs.GetOrAdd(owner, _ => Interlocked.Increment(ref nextDraftEpoch));

    public ComposerDraft? TryWriteComposerText(string owner, string text, long epoch, string? initialPair = null,
        CancellationToken token = default) =>
        TryUpdateComposerDraft(owner, epoch, draft =>
        {
            token.ThrowIfCancellationRequested();
            return draft with { Text = text };
        }, initialPair);

    public ComposerDraft? TryUpdateComposerDraft(string owner, long epoch, Func<ComposerDraft, ComposerDraft> edit, string? initialPair = null)
    {
        lock (gate)
        {
            if (!draftEpochs.TryGetValue(owner, out var current) || current != epoch) return null;
            return UpdateComposerDraft(owner, edit, initialPair);
        }
    }

    public ComposerDraft ReadComposerDraft(string owner)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        lock (gate)
        {
            using var transaction = connection.BeginTransaction(deferred:true);
            return ReadComposerDraft(transaction,owner);
        }
    }

    public ComposerDraft UpdateComposerDraft(string owner, Func<ComposerDraft,ComposerDraft> edit, string? initialPair = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner); ArgumentNullException.ThrowIfNull(edit);
        lock (gate)
        {
            using var transaction = connection.BeginTransaction();
            var current = ReadComposerDraft(transaction,owner); var changed = edit(current);
            if (ReferenceEquals(current, changed)) return current;
            if (IsNewChatDraft(owner) && !changed.ExplicitSyncChoice)
            {
                var first = current.Text.Length == 0 && current.Attachments.Count == 0;
                string? scope = changed.Text.Length == 0 && changed.Attachments.Count == 0 ? null
                    : current.SyncPair ?? (first ? initialPair ?? newChatPolicy.DefaultPair : "");
                changed = changed with { SyncPair = scope };
            }
            var updated = changed with { Revision = checked(current.Revision + 1),
                TextRevision = changed.Text == current.Text ? current.TextRevision : checked(current.TextRevision + 1),
                Attachments = Array.AsReadOnly(changed.Attachments.ToArray()) };
            if (updated.Attachments.Select(item=>item.Id).Distinct(StringComparer.Ordinal).Count()!=updated.Attachments.Count)
                throw new ArgumentException("Draft attachment identities must be unique.");
            WriteComposerDraft(transaction,owner,updated); transaction.Commit(); return updated;
        }
    }

    public void MoveComposerDraft(string source, string destination)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(destination);
        if (source == destination) return;
        lock (gate)
        {
            using var transaction = connection.BeginTransaction();
            var draft = ReadComposerDraft(transaction, source);
            var target = ReadComposerDraft(transaction, destination);
            if (target.Text.Length != 0 || target.Attachments.Count != 0)
                throw new InvalidOperationException("Destination Composer draft is not empty.");
            WriteComposerDraft(transaction, destination, draft with { SyncPair = null, ExplicitSyncChoice = false, Revision = checked(target.Revision + 1), TextRevision = checked(target.TextRevision + 1) });
            WriteComposerDraft(transaction, source, draft with { Revision = checked(draft.Revision + 1), TextRevision = checked(draft.TextRevision + 1),
                Text = "", Attachments = Array.Empty<DraftAttachment>(), SyncPair = null, ExplicitSyncChoice = false });
            transaction.Commit();
        }
    }

    public void ConsumeComposerDraft(DraftConsumption consumption)
    {
        lock (gate)
        {
            using var transaction = connection.BeginTransaction(); ConsumeComposerDraft(transaction,consumption); transaction.Commit();
        }
    }

    private ComposerDraft ReadComposerDraft(Microsoft.Data.Sqlite.SqliteTransaction transaction, string owner)
    {
        using var command = Command(transaction,"SELECT payload FROM composer_drafts WHERE owner=$owner",("$owner",owner));
        if (command.ExecuteScalar() is not string json) return ComposerDraft.Empty;
        var draft = JsonSerializer.Deserialize<ComposerDraft>(json) ?? throw new InvalidDataException("Malformed composer draft.");
        if (draft.Revision<0 || draft.TextRevision<0 || draft.Text is null || draft.Attachments is null ||
            draft.Attachments.Any(item=>item is null || string.IsNullOrWhiteSpace(item.Id) || item.State is not ("processing" or "selecting" or "ready" or "failed")))
            throw new InvalidDataException("Malformed composer draft.");
        return draft with { Attachments = Array.AsReadOnly(draft.Attachments.ToArray()) };
    }

    private void ConsumeComposerDraft(Microsoft.Data.Sqlite.SqliteTransaction transaction, DraftConsumption consumption)
    {
        var draft = ReadComposerDraft(transaction, consumption.Owner);
        var next = consumption.Consume(draft, draftEpochs.TryGetValue(consumption.Owner, out var epoch) ? epoch : null);
        if (!ReferenceEquals(draft, next)) WriteComposerDraft(transaction, consumption.Owner, next);
    }

    private void WriteComposerDraft(Microsoft.Data.Sqlite.SqliteTransaction transaction, string owner, ComposerDraft draft) =>
        Execute(transaction,"INSERT INTO composer_drafts(owner,payload) VALUES($owner,$p) ON CONFLICT(owner) DO UPDATE SET payload=excluded.payload",
            ("$owner",owner),("$p",JsonSerializer.Serialize(draft)));
}
