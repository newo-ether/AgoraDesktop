namespace Agora.Storage;

public sealed partial class InstructionFileStore
{
    // A settings editor saves one frozen draft; stale edits and duplicate targets never partially write.
    public StoredInstructionFile ReadFile(string name)
    {
        lock (gate)
        {
            string path = FilePath(name);
            return new(Path.GetFileName(path), File.ReadAllText(path, Utf8), Descriptions().GetValueOrDefault(Path.GetFileName(path), ""));
        }
    }

    public void Save(StoredInstructionFile expected, StoredInstructionFile desired)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(desired);
        lock (gate)
        {
            string source = FilePath(expected.Name), target = FilePath(desired.Name);
            string original = File.ReadAllText(source, Utf8);
            var before = Descriptions();
            if (original != expected.Content || before.GetValueOrDefault(Path.GetFileName(source), "") != expected.Description)
                throw new InvalidOperationException("Instruction file changed while this editor was open. Reopen it before saving.");
            bool rename = !source.Equals(target, StringComparison.Ordinal);
            bool caseOnly = rename && OperatingSystem.IsWindows() && source.Equals(target, StringComparison.OrdinalIgnoreCase);
            if (rename && !caseOnly && File.Exists(target)) throw new IOException("Rename target already exists.");
            var after = new Dictionary<string, string>(before, StringComparer.OrdinalIgnoreCase);
            after.Remove(Path.GetFileName(source));
            if (!string.IsNullOrWhiteSpace(desired.Description)) after[Path.GetFileName(target)] = desired.Description;
            bool bodyWritten = false, metadataWritten = false;
            try
            {
                AtomicWrite(source, desired.Content);
                bodyWritten = true;
                WriteDescriptions(after);
                metadataWritten = true;
                if (caseOnly)
                {
                    var temp = Path.Combine(root, Guid.NewGuid().ToString("N") + ".tmp");
                    File.Move(source, temp);
                    try { File.Move(temp, target); }
                    catch { File.Move(temp, source); throw; }
                }
                else if (rename) File.Move(source, target, overwrite: false);
            }
            catch (Exception failure)
            {
                try
                {
                    if (bodyWritten) AtomicWrite(source, original);
                    if (metadataWritten) WriteDescriptions(before);
                }
                catch (Exception rollback) { throw new AggregateException("Instruction save and rollback failed.", failure, rollback); }
                throw;
            }
            if (rename) LibraryMoved?.Invoke(Path.GetFileName(source), Path.GetFileName(target));
        }
        CatalogChanged?.Invoke();
    }
}
