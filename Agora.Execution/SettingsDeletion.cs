namespace Agora.Execution;

// A confirmation grants authority over one incarnation of one setting.
// Ordinary storage failures still propagate to the editor or the exit drain.
public sealed class SettingsDeletion
{
    internal sealed class Changed : Exception { }
    private readonly Func<Task> commit;

    internal SettingsDeletion(Func<Task> commit) => this.commit = commit;

    internal static void Require(bool current)
    {
        if (!current) throw new Changed();
    }

    public async Task<bool> TryCommitAsync()
    {
        try { await commit().ConfigureAwait(false); return true; }
        catch (Changed) { return false; }
    }
}

// Reuse the existing per-domain monitor. A successful save replaces even an
// identical definition, e.g. a session-only password or header may have changed.
internal sealed class SettingsRevisionGate<TKey> where TKey : notnull
{
    private readonly Dictionary<TKey, object> revisions = [];

    public void Saved(TKey key) => revisions[key] = new();
    public void Removed(TKey key) => revisions.Remove(key);
    public object? Revision(TKey key) => revisions.GetValueOrDefault(key);

    public SettingsDeletion Prepare(TKey key, Func<Task> commit)
    {
        lock (this)
        {
            var revision = revisions.GetValueOrDefault(key);
            return new(() =>
            {
                lock (this)
                {
                    SettingsDeletion.Require(revision == revisions.GetValueOrDefault(key));
                    return commit();
                }
            });
        }
    }
}
