using Agora.Storage;

namespace Agora.Execution;

public enum NativeImportStrategy { Skip, Merge, Replace }
public sealed record NativeImportSelection(NativeImportStrategy Conversations = NativeImportStrategy.Merge,
    NativeImportStrategy Memories = NativeImportStrategy.Skip, NativeImportStrategy SystemPrompts = NativeImportStrategy.Skip,
    NativeImportStrategy Settings = NativeImportStrategy.Skip);
public sealed record NativeExportSelection(bool Conversations = true, bool Memories = true, bool SystemPrompts = true, bool Settings = false);
public sealed record NativeArchivePreview(int Conversations, int Messages, int Tasks, int Memories, int SystemPrompts, int Settings = 0);

public sealed partial class DesktopRuntime
{
    internal DesktopBackupScheduler Backups { get; }
    public IBackupSettings BackupSettings => Backups;
    public DesktopBackupResult? LastBackupResult => Backups.LastBackupResult;
    public DesktopBackupOptions ReadBackupOptions() => Backups.ReadBackupOptions();
    public void ConfigureBackup(DesktopBackupOptions options) => Backups.ConfigureBackup(options);
    public Task<DesktopBackupResult> CheckBackupAsync(CancellationToken token = default) => Backups.CheckBackupAsync(token);

    private ArchiveTransfer? archiveTransfer;
    private ArchiveTransfer Archives => LazyInitializer.EnsureInitialized(ref archiveTransfer, () =>
        new ArchiveTransfer(Paths, Settings, Store, Automation,
            new(Memories, Skills, ActiveMemory, () => InstructionGrants),
            new(Host, providerState.Gate, () => automation.Scheduler.HasRuns)));

    public Task<NativeArchiveResult> ExportConversationsAsync(string destination, CancellationToken token = default) =>
        ExportArchiveAsync(destination, new(true, false, false), token);

    public Task<NativeArchiveResult> ExportArchiveAsync(string destination, NativeExportSelection selection,
        CancellationToken token = default) => Archives.ExportArchiveAsync(destination, selection, token);

    public Task<NativeArchiveResult> ExportArchiveAsync(string destination, NativeExportSelection selection, string? baselinePath,
        CancellationToken token = default) => Archives.ExportArchiveAsync(destination, selection, baselinePath, token);

    public NativeArchivePreview PreviewArchive(NativeArchive archive, CancellationToken token = default) =>
        Archives.PreviewArchive(archive, token);

    internal Sync.LibraryGrants? InstructionGrants { get; set; }

    public Task<NativeArchiveResult> ImportConversationsAsync(NativeArchive archive, bool replace, CancellationToken token = default) =>
        ImportArchiveAsync(archive, new(replace ? NativeImportStrategy.Replace : NativeImportStrategy.Merge), token);

    public Task<NativeArchiveResult> ImportArchiveAsync(NativeArchive archive, NativeImportSelection selection,
        CancellationToken token = default) => Archives.ImportArchiveAsync(archive, selection, token);
}
