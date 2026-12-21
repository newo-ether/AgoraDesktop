using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Agora.Execution.Sync;

// A deliberately small subset of deterministic CBOR shared by the sync packets and signed payloads.
internal static class Wire
{
    internal const int Limit = 1_048_576;
    internal static readonly UTF8Encoding Utf8 = new(false, true);
    internal static InvalidDataException Bad() => new("Invalid sync packet.");
    internal static void Check(bool ok) { if (!ok) throw Bad(); }
    internal static byte[] Hash(byte[] bytes) => SHA256.HashData(bytes);
    internal static string Hex(byte[] bytes) => Convert.ToHexStringLower(bytes);
    internal static bool Same(byte[] a, byte[] b) => CryptographicOperations.FixedTimeEquals(a, b);
    internal static byte[] Domain(string name, params object?[] fields) =>
        Encode(new object?[] { "agora/1/" + name }.Concat(fields).ToArray());

    internal static byte[] Encode(params object?[] fields) => Pack(fields);
    internal const int TreeLimit = 16 * 1024 * 1024;
    internal static byte[] Pack(object? value, bool tree = false, int textLimit = 4096)
    {
        using var output = new MemoryStream();
        int remaining = tree ? 128000 : 8192;
        int limit = tree ? TreeLimit : Limit;
        void Head(int type, long n)
        {
            Check(n >= 0);
            int size = n < 24 ? 0 : n <= 255 ? 1 : n <= 65535 ? 2 : n <= uint.MaxValue ? 4 : 8;
            int code = size switch { 0 => (int)n, 1 => 24, 2 => 25, 4 => 26, _ => 27 };
            output.WriteByte((byte)((type << 5) | code));
            for (int i = size - 1; i >= 0; i--) output.WriteByte((byte)(n >> (8 * i)));
        }
        void Put(object? item, int depth)
        {
            Check(depth <= 16 && --remaining >= 0);
            switch (item)
            {
                case null: output.WriteByte(246); break;
                case bool b: output.WriteByte((byte)(b ? 245 : 244)); break;
                case int n: Head(0, n); break;
                case long n: Head(0, n); break;
                case byte[] data:
                    Check(data.Length <= limit);
                    Head(2, data.Length);
                    output.Write(data);
                    break;
                case string text:
                    Check(text.Length <= textLimit);
                    var bytes = Utf8.GetBytes(text);
                    Check(bytes.Length <= textLimit);
                    Head(3, bytes.Length);
                    output.Write(bytes);
                    break;
                case object?[] array:
                    Check(array.Length <= (tree ? 8192 : 1024));
                    Head(4, array.Length);
                    foreach (var element in array) Put(element, depth + 1);
                    break;
                default: throw Bad();
            }
            Check(output.Length <= limit);
        }
        Put(value, 0);
        return output.ToArray();
    }

    internal static object?[] Decode(byte[] data, bool tree = false, int textLimit = 4096)
    {
        Check(data.Length > 0 && data.Length <= (tree ? TreeLimit : Limit));
        int offset = 0, remaining = tree ? 128000 : 8192;
        int Next() => offset < data.Length ? data[offset++] : throw Bad();
        object? Item(int depth)
        {
            Check(depth <= 16 && --remaining >= 0);
            int first = Next();
            if (first == 246) return null;
            if (first is 244 or 245) return first == 245;
            int type = first >> 5;
            int code = first & 31;
            Check(type is 0 or 2 or 3 or 4 && code <= 27);
            long n = code;
            if (code >= 24)
            {
                n = 0;
                for (int i = 0; i < (1 << (code - 24)); i++) n = (n << 8) | (uint)Next();
                Check(n >= (code switch { 24 => 24L, 25 => 256L, 26 => 65536L, _ => 4294967296L }));
            }
            if (type == 0) return n;
            Check(n <= data.Length - offset);
            int count = (int)n;
            if (type == 4)
            {
                Check(count <= (tree ? 8192 : 1024));
                var array = new object?[count];
                for (int i = 0; i < count; i++) array[i] = Item(depth + 1);
                return array;
            }
            Check(type != 3 || count <= textLimit);
            offset += count;
            return type == 2 ? data[(offset - count)..offset] : Utf8.GetString(data, offset - count, count);
        }
        var result = ArrayOf(Item(0));
        Check(offset == data.Length);
        return result;
    }

    internal static object?[] ArrayOf(object? item, int count = -1) =>
        item is object?[] a && (count < 0 || a.Length == count) ? a : throw Bad();
    internal static byte[] Bytes(object? item, int size = 32) =>
        item is byte[] b && (size < 0 || b.Length == size) ? b : throw Bad();
    internal static long Number(object? item) => item is long n ? n : throw Bad();
    internal static string Str(object? item) => item as string ?? throw Bad();
    internal static void Expect(object? actual, object? expected) => Check(Same(Pack(actual), Pack(expected)));

    internal static async Task Write(Stream stream, object?[] packet, CancellationToken token)
    {
        byte[] body = Encode(packet), prefix = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(prefix, body.Length);
        await stream.WriteAsync(prefix, token);
        await stream.WriteAsync(body, token);
        await stream.FlushAsync(token);
    }

    internal static async Task<object?[]> Read(Stream stream, CancellationToken token)
    {
        var prefix = new byte[4];
        await stream.ReadExactlyAsync(prefix, token);
        var length = BinaryPrimitives.ReadInt32BigEndian(prefix);
        Check(length is > 0 and <= Limit);
        var bytes = new byte[length];
        await stream.ReadExactlyAsync(bytes, token);
        return Decode(bytes);
    }
}
