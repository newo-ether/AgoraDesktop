using Agora.Storage;

namespace Agora.Execution;

// The scheduler and archive imports share the same publication gate. Both manual
// exports and the automatic backup scheduler use this single per-runtime instance.
internal sealed class ArchiveAdmission(RuntimeHost host, object automationGate, Func<bool> hasRuns)
{
    private readonly object archiveCategoryGate = new();

    internal Task<NativeArchiveResult> ExportAsync(Func<NativeArchiveResult> export, CancellationToken token) =>
        Task.Run(() =>
        {
            lock (archiveCategoryGate) return export();
        }, token);

    internal Task<NativeArchiveResult> ImportAsync(Func<NativeArchiveResult> import, CancellationToken token) =>
        host.MutateArchiveAsync(() =>
        {
            lock (archiveCategoryGate)
            lock (automationGate)
            {
                if (hasRuns()) throw new InvalidOperationException("Wait for active Tasks to finish before importing data.");
                token.ThrowIfCancellationRequested();
                return import();
            }
        }, token);
}
