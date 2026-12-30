namespace Agora.Storage;

// One owner epoch survives across asynchronous media callbacks and text
// batches. Read access alone permits neither admission nor draft migration.
public interface IDraftReader
{
    NewChatPolicy NewChatSync { get; }
    long CaptureDraftEpoch(string owner);
    ComposerDraft ReadComposerDraft(string owner);
}

public interface IDraftTextStore : IDraftReader
{
    ComposerDraft? TryWriteComposerText(string owner, string text, long epoch, string? initialPair = null,
        CancellationToken token = default);
}

public interface IDraftMediaStore : IDraftReader
{
    ComposerDraft? TryUpdateComposerDraft(string owner, long epoch, Func<ComposerDraft, ComposerDraft> edit, string? initialPair = null);
    void BeginDraftPreparation(string source);
    void EndDraftPreparation(string source);
}

public interface IComposerStore : IDraftTextStore, IDraftMediaStore
{
    ComposerDraft UpdateComposerDraft(string owner, Func<ComposerDraft, ComposerDraft> edit, string? initialPair = null);
    void MoveComposerDraft(string source, string destination);
    ComposerDraft ChooseNewChatSync(string owner, string pair, long? epoch = null, CancellationToken token = default);
    void ReleaseVoiceFrame(string path);
}

// Filo prepares a batch without owning or editing the native composer draft.
public interface IRemoteDraftSources
{
    void BeginDraftPreparation(string source);
    void EndRemotePreparation(IReadOnlyList<string> sources);
}
