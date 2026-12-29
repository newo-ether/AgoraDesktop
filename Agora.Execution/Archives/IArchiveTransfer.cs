using Agora.Storage;

namespace Agora.Execution;

public interface IArchiveTransfer
{
    NativeArchivePreview PreviewArchive(NativeArchive archive, CancellationToken token = default);
    Task<NativeArchiveResult> ImportArchiveAsync(NativeArchive archive, NativeImportSelection selection,
        CancellationToken token = default);
    Task<NativeArchiveResult> ExportArchiveAsync(string destination, NativeExportSelection selection,
        CancellationToken token = default);
}

public sealed partial class DesktopRuntime : IArchiveTransfer { }
