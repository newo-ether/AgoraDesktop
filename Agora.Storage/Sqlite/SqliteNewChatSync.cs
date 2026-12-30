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
