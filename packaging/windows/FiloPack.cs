using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using Agora.Execution.FiloManagement;

if (args.Length != 4 || args[0] is not ("pack" or "check"))
    throw new ArgumentException("Expected pack|check release.zip sha256 output.br|published.dll");
using var file = File.OpenRead(args[1]);
if (file.Length > FiloPackage.MaxArchive) throw new InvalidDataException();
var source = new byte[(int)file.Length];
file.ReadExactly(source);
var original = WindowsFiloArchive.Verify(source, args[2]);
if (!original.Identity.Managed) throw new InvalidDataException("Expected a managed Filo release.");
using var input = new ZipArchive(new MemoryStream(source));
if (args[0] == "check")
{
    var assembly = Assembly.LoadFile(Path.GetFullPath(args[3]));
    using var packed = assembly.GetManifestResourceStream("FiloWindows.zip.br");
    using var legacy = assembly.GetManifestResourceStream("FiloWindows.zip");
    if ((packed == null) == (legacy == null)) throw new InvalidDataException("Expected one Filo resource.");
    if (packed != null) Check(WindowsFiloArchive.Unpack(FiloPackage.ReadBounded(packed, FiloPackage.MaxArchive)));
    else Check(WindowsFiloArchive.Verify(FiloPackage.ReadBounded(legacy!, FiloPackage.MaxArchive), args[2]));
    return;
}

// Never extract into the filesystem. Preserve the complete signed-off inventory, including manifest bytes.
if (input.Entries.Sum(item => item.Length) >= FiloPackage.MaxArchive) return;
using var buffer = new MemoryStream();
using (var output = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
{
    foreach (var item in input.Entries)
    {
        var copy = output.CreateEntry(item.FullName, CompressionLevel.NoCompression);
        copy.ExternalAttributes = item.ExternalAttributes;
        copy.LastWriteTime = item.LastWriteTime;
        using var from = item.Open();
        using var to = copy.Open();
        from.CopyTo(to);
    }
}
if (buffer.Length > FiloPackage.MaxArchive) return;
var plain = buffer.GetBuffer().AsSpan(0, (int)buffer.Length);
const int header = sizeof(int) + SHA256.HashSizeInBytes;
var result = new byte[source.Length];
System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(result, plain.Length);
SHA256.HashData(plain, result.AsSpan(sizeof(int)));
if (!BrotliEncoder.TryCompress(plain, result.AsSpan(header), out int written, quality: 11, window: 24)
    || header + written >= source.Length) return;
var payload = result.AsSpan(0, written + header);
Check(WindowsFiloArchive.Unpack(payload));
using var destination = new FileStream(args[3], FileMode.CreateNew, FileAccess.Write);
destination.Write(payload);
Console.WriteLine($"Filo resource: {source.Length} to {payload.Length} bytes.");

void Check(WindowsFiloArchive decoded)
{
    if (!decoded.Identity.Managed || decoded.Identity.Revision != original.Identity.Revision)
        throw new InvalidDataException("Filo identity changed.");
    using var output = new ZipArchive(new MemoryStream(decoded.Archive));
    if (output.Entries.Count != input.Entries.Count) throw new InvalidDataException();
    foreach (var (a, b) in input.Entries.Zip(output.Entries))
    {
        using var left = a.Open();
        using var right = b.Open();
        if (a.FullName != b.FullName || a.Length != b.Length || a.ExternalAttributes != b.ExternalAttributes ||
            !SHA256.HashData(left).SequenceEqual(SHA256.HashData(right)))
            throw new InvalidDataException("Embedded Filo payload differs from release.");
    }
    Console.WriteLine($"Verified {output.Entries.Count} offline Filo entries for {decoded.Identity.Revision}.");
}
