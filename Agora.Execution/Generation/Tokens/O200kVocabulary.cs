using System.IO.Compression;

namespace Agora.Execution;

// Agora Android's o200k_base.tiktoken (SHA-256
// 702e3db23c94d9ddf44eee3ef1ab1a48de320fdcd9706ba6cb4702de9160d1cb).
// To reproduce: decode each base64 token in ascending consecutive rank order, prefix
// each with its byte length (one byte), concatenate and Brotli-compress at quality 9.
internal sealed class O200kVocabulary
{
    private const int Entries = 199_998;
    private const int Slots = 1 << 19;
    private readonly byte[] data = new byte[1_597_668];
    private readonly int[] offsets = new int[Entries];
    private readonly int[] buckets = new int[Slots];

    internal O200kVocabulary()
    {
        using var resource = typeof(O200kVocabulary).Assembly.GetManifestResourceStream("O200kBase.br")
            ?? throw new InvalidDataException("Missing o200k vocabulary.");
        using var reader = new BrotliStream(resource, CompressionMode.Decompress);
        reader.ReadExactly(data);
        int offset = 0;
        for (int rank = 0; rank < Entries; rank++)
        {
            int length = data[offset];
            offsets[rank] = offset;
            int slot = Slot(data.AsSpan(offset + 1, length));
            while (buckets[slot] != 0) slot = (slot + 1) & (Slots - 1);
            buckets[slot] = rank + 1;
            offset += length + 1;
        }
        if (offset != data.Length || reader.ReadByte() != -1)
            throw new InvalidDataException("Unexpected o200k vocabulary length.");
    }

    private static int Slot(ReadOnlySpan<byte> token)
    {
        var hash = new HashCode();
        hash.AddBytes(token);
        return hash.ToHashCode() & (Slots - 1);
    }

    public int Rank(ReadOnlySpan<byte> token)
    {
        if (token.Length > byte.MaxValue) return int.MaxValue;
        int slot = Slot(token);
        while (buckets[slot] != 0)
        {
            int rank = buckets[slot] - 1;
            int offset = offsets[rank];
            if (data[offset] == token.Length && token.SequenceEqual(data.AsSpan(offset + 1, token.Length)))
                return rank;
            slot = (slot + 1) & (Slots - 1);
        }
        return int.MaxValue;
    }
}
