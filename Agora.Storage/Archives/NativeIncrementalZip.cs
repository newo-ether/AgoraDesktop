using System.IO.Compression;
using ICSharpCode.SharpZipLib.Zip;
using SharpZipFile = ICSharpCode.SharpZipLib.Zip.ZipFile;

namespace Agora.Storage;

// Safe updates read the pinned baseline but publish into a separate, caller-owned temporary file.
internal static class NativeIncrementalZip
{
    public static void Assemble(string baseline, string delta, string output, IReadOnlySet<string> retained, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var source = new SharpZipFile(File.Open(baseline, FileMode.Open, FileAccess.Read, FileShare.Read));
        using var additions = new ZipArchive(File.OpenRead(delta), ZipArchiveMode.Read);
        using var storage = new OutputStorage(output, token);
        source.BeginUpdate(storage);
        try
        {
            foreach (ZipEntry entry in source)
            {
                token.ThrowIfCancellationRequested();
                if (!retained.Contains(entry.Name)) source.Delete(entry);
            }
            foreach (var entry in additions.Entries)
            {
                token.ThrowIfCancellationRequested();
                if (retained.Contains(entry.FullName)) throw new InvalidDataException("Incremental entry collision.");
                source.Add(new EntrySource(entry, token), entry.FullName, CompressionMethod.Deflated, true);
            }
            source.CommitUpdate();
        }
        catch { source.AbortUpdate(); throw; }
    }

    private sealed class EntrySource(ZipArchiveEntry entry, CancellationToken token) : IStaticDataSource
    {
        public Stream GetSource() => new EntryInput(entry.Open(), entry.Length, token);
    }
    private sealed class EntryInput(Stream input, long length, CancellationToken token) : Stream
    {
        private long position;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get => position; set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count)
        { token.ThrowIfCancellationRequested(); int read = input.Read(buffer, offset, count); position += read; return read; }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { if (disposing) input.Dispose(); base.Dispose(disposing); }
    }
    private sealed class OutputStorage(string path, CancellationToken token) : IArchiveStorage, IDisposable
    {
        private Stream? output;
        public FileUpdateMode UpdateMode => FileUpdateMode.Safe;
        public Stream GetTemporaryOutput() => output = new CheckedOutput(path, token);
        public Stream ConvertTemporaryToFinal()
        {
            output?.Dispose(); output = null;
            token.ThrowIfCancellationRequested();
            using (var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) file.Flush(flushToDisk: true);
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        }
        public Stream MakeTemporaryCopy(Stream stream) => throw new NotSupportedException("Only full Safe updates are allowed.");
        public Stream OpenForDirectUpdate(Stream stream) => throw new NotSupportedException("Baseline mutation is forbidden.");
        public void Dispose() { output?.Dispose(); output = null; }
    }
    private sealed class CheckedOutput(string path, CancellationToken token)
        : FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None)
    {
        public override void Write(byte[] buffer, int offset, int count)
        { token.ThrowIfCancellationRequested(); base.Write(buffer, offset, count); }
        public override void Write(ReadOnlySpan<byte> buffer)
        { token.ThrowIfCancellationRequested(); base.Write(buffer); }
        public override void WriteByte(byte value)
        { token.ThrowIfCancellationRequested(); base.WriteByte(value); }
    }
}
