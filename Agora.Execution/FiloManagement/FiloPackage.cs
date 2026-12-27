namespace Agora.Execution.FiloManagement;

internal static class FiloPackage
{
    internal const int MaxArchive = 128 << 20;

    internal static bool IsRevision(string? value) =>
        value is { Length: 40 } && value.All(char.IsAsciiHexDigitLower);

    internal static byte[] ReadBounded(Stream stream, int limit)
    {
        using var data = new MemoryStream();
        byte[] buffer = new byte[64 * 1024];
        int n;
        while ((n = stream.Read(buffer)) > 0)
        {
            if (data.Length + n > limit) throw new InvalidDataException();
            data.Write(buffer, 0, n);
        }
        return data.ToArray();
    }
}
