using System.Text.Json;

namespace Agora.Storage;

// Reads one array record at a time; the buffer grows only for the current JSON value.
internal static class NativeJsonRecords
{
    public static IEnumerable<(string Array, JsonElement Value)> Read(Stream stream)
    {
        byte[] buffer = new byte[65536];
        int length = 0;
        bool final = false;
        var state = new JsonReaderState(new JsonReaderOptions { MaxDepth = 128 });
        string? field = null;
        bool inArray = false;
        bool root = false;
        bool ended = false;
        var fields = new HashSet<string>(StringComparer.Ordinal);
        while (true)
        {
            var result = Consume(buffer.AsSpan(0, length), final, state, field, inArray, root, ended, fields);
            state = result.State; field = result.Field; inArray = result.InArray; root = result.Root; ended = result.Ended;
            int consumed = result.Consumed;
            buffer.AsSpan(consumed, length - consumed).CopyTo(buffer);
            length -= consumed;
            if (result.Record is { } record) { yield return (result.Array!, record); continue; }
            if (final)
            {
                if (!ended || length != 0) throw new InvalidDataException("Incomplete native graph JSON.");
                yield break;
            }
            if (length == buffer.Length) Array.Resize(ref buffer, checked(buffer.Length * 2));
            int read = stream.Read(buffer.AsSpan(length));
            if (read == 0) final = true;
            length += read;
        }
    }

    private static (JsonReaderState State, string? Field, bool InArray, bool Root, bool Ended,
        int Consumed, string? Array, JsonElement? Record) Consume(ReadOnlySpan<byte> bytes, bool final,
        JsonReaderState state, string? field, bool inArray, bool root, bool ended, HashSet<string> fields)
    {
        var reader = new Utf8JsonReader(bytes, final, state);
        while (true)
        {
            var before = reader;
            if (!reader.Read()) break;
            if (ended) throw new InvalidDataException("Trailing native graph content.");
            if (!root)
            {
                if (reader.TokenType != JsonTokenType.StartObject) throw new InvalidDataException("Native graph must be an object.");
                root = true;
                continue;
            }
            if (inArray)
            {
                if (reader.TokenType == JsonTokenType.EndArray) { inArray = false; field = null; continue; }
                if (!JsonDocument.TryParseValue(ref reader, out var document)) { reader = before; break; }
                using (document)
                    return (reader.CurrentState, field, inArray, root, ended, checked((int)reader.BytesConsumed), field, document.RootElement.Clone());
            }
            if (reader.TokenType == JsonTokenType.EndObject) { ended = true; continue; }
            if (reader.TokenType == JsonTokenType.PropertyName)
            {
                field = reader.GetString()!;
                if (!fields.Add(field)) throw new InvalidDataException("Duplicate native graph property.");
                continue;
            }
            if (field is null) throw new InvalidDataException("Unexpected native graph token.");
            if (reader.TokenType != JsonTokenType.StartArray) throw new InvalidDataException("Native graph collections must be arrays.");
            inArray = true;
        }
        return (reader.CurrentState, field, inArray, root, ended, checked((int)reader.BytesConsumed), null, null);
    }
}
