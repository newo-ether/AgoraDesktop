using static Agora.Storage.SyncHistoryPolicy;
using Microsoft.Data.Sqlite;

namespace Agora.Storage;

// This policy is installed by the paired transport, never by a portable backup.
// A null draft choice inherits only while empty. "" explicitly means local.
public sealed record NewChatPolicy(string? Pair, string? Device, bool Enabled, bool Automatic, long Generation = 0)
{
    // A deliberate pause invalidates earlier draft consent, even after resuming the same pair.
    public string? DraftKey => Pair == null || Generation == 0 ? Pair : FormattableString.Invariant($"{Pair}/{Generation}");
    public string DefaultPair => Enabled && Automatic ? DraftKey ?? "" : "";
    public bool Allows(string pair) => pair.Length == 0 || Enabled && DraftKey == pair;

    public string Choice(ComposerDraft draft) => draft.SyncPair ??
        (draft.Text.Length == 0 && draft.Attachments.Count == 0 ? DefaultPair : "");
}

public sealed class SyncScopeChangedException() : InvalidOperationException("Review sync for this new chat before sending.");

public sealed partial class SqliteConversationStore
{
    private volatile NewChatPolicy newChatPolicy = new(null, null, false, false);
    public NewChatPolicy NewChatSync => newChatPolicy;
    public event Action? NewChatPolicyChanged;

    public void ConfigureNewChatSync(NewChatPolicy policy)
    {
        if (policy.Pair != null) CheckSyncId(policy.Pair);
        lock (gate)
        {
            if (newChatPolicy == policy) return;
            newChatPolicy = policy;
        }
        NewChatPolicyChanged?.Invoke();
    }

    // Only ordinary composer owners participate. Imported, scheduled and agent-created
    // roots cannot inherit a foreground user's sharing preference.
    public static bool IsNewChatDraft(string owner) => owner == "new-chat" ||
        owner.Length == 74 && owner.StartsWith("web-", StringComparison.Ordinal) &&
        owner.EndsWith("-draft", StringComparison.Ordinal) && owner.AsSpan(4, 64).IndexOfAnyExcept("0123456789ABCDEF") < 0;

    public ComposerDraft ChooseNewChatSync(string owner, string pair, long? epoch = null, CancellationToken token = default)
    {
        if (!IsNewChatDraft(owner)) throw new ArgumentException("Expected a new chat draft.");
        return UpdateComposerDraft(owner, draft =>
        {
            token.ThrowIfCancellationRequested();
            if (epoch != null && epoch != CaptureDraftEpoch(owner) || !newChatPolicy.Allows(pair))
                throw new SyncScopeChangedException();
            return draft with { SyncPair = pair, ExplicitSyncChoice = true };
        });
    }

    public string? ActiveSyncRoot(string pair, string id)
    {
        lock (gate)
        {
            using var tx = connection.BeginTransaction(deferred: true);
            using var cmd = Command(tx, "SELECT root FROM sync_roots WHERE pair=$pair AND conversation_id=$id AND conversation_id NOT IN sync_hidden",
                ("$pair", pair), ("$id", id));
            return cmd.ExecuteScalar() as string;
        }
    }

    private void AdmitNewChatScope(SqliteTransaction tx, string conversationId, DraftConsumption consumption)
    {
        if (!IsNewChatDraft(consumption.Owner)) return;
        var draft = ReadComposerDraft(tx, consumption.Owner);
        var pair = consumption.SyncPair ?? "";
        if (!newChatPolicy.Allows(pair) || (draft.SyncPair ?? "") != pair)
            throw new SyncScopeChangedException();
        if (pair.Length > 0) GrantNewSync(tx, newChatPolicy.Pair!, conversationId);
    }
}
