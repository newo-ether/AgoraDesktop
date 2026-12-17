using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Agora.Execution;

/// <summary>Produces WebToolDocument nodes for both DetailSheet renderers, including unfinished tool calls.</summary>
public static class ToolDocuments
{
    private static readonly string[] Markers =
        ["\n…[truncated for persistence]", "\n[Filo preview truncated; full output remains in Codex.]"];

    public static JsonElement Project(string text, string language)
    {
        string source = text;
        foreach (string suffix in Markers)
            if (source.EndsWith(suffix, StringComparison.Ordinal)) source = source[..^suffix.Length];
        var parser = new Parser(source, language);
        var roots = parser.ReadRoots();
        if (roots == null) return JsonSerializer.SerializeToElement(new { text, roots = Array.Empty<object>() });
        return JsonSerializer.SerializeToElement(new
        {
            roots,
            marker = text.Length == source.Length ? null : text[source.Length..].TrimStart()
        });
    }

    // Only a valid JSON prefix has a structural view. Never synthesize a closing token or
    // swallow the original text on errors. Limit nesting to leave room for the WebUI envelope.
    private sealed class Parser(string source, string language)
    {
        private int pos;
        private int remaining = 8192;
        private bool invalid;
        private bool End => pos == source.Length;
        private char Current => End ? '\0' : source[pos];
        private bool Eat(char c)
        {
            if (Current != c) return false;
            pos++;
            return true;
        }

        private void Space()
        {
            while (Current is ' ' or '\t' or '\r' or '\n') pos++;
        }

        public JsonArray? ReadRoots()
        {
            JsonArray roots = [];
            Space();
            while (!End)
            {
                var item = Value(0);
                if (invalid || item == null) return null;
                if (roots.Count == 0 || !item["complete"]!.GetValue<bool>() ||
                    !JsonNode.DeepEquals(roots[^1], item)) roots.Add(item);
                if (!End && Current is not (' ' or '\t' or '\r' or '\n')) return null;
                Space();
            }
            return roots;
        }

        private JsonObject? Value(int depth)
        {
            if (End) return null;
            if (depth >= 14 || --remaining < 0) return Bad();
            if (Eat('{')) return Container(depth, true);
            if (Eat('[')) return Container(depth, false);
            if (Eat('"'))
            {
                var content = ReadString(out var closed);
                return Scalar("STRING", content, closed);
            }
            int start = pos;
            string? word = Current switch { 't' => "true", 'f' => "false", 'n' => "null", _ => null };
            if (word != null)
            {
                while (pos - start < word.Length && !End)
                    if (!Eat(word[pos - start])) return Bad();
                return Scalar(word == "null" ? "NULL" : "BOOLEAN", source[start..pos], pos - start == word.Length);
            }
            JsonObject Number(bool done) => Scalar("NUMBER", source[start..pos], done);
            if (Eat('-') && End) return Number(false);
            if (!Eat('0') && !Digits()) return Bad();
            if (Eat('.') && !Digits()) return End ? Number(false) : Bad();
            if (Eat('e') || Eat('E'))
            {
                if (!Eat('-')) Eat('+');
                if (!Digits()) return End ? Number(false) : Bad();
            }
            return Number(true);
        }

        private bool Digits()
        {
            int start = pos;
            while (char.IsAsciiDigit(Current)) pos++;
            return pos != start;
        }

        private JsonObject? Bad()
        {
            invalid = true;
            return null;
        }

        private static JsonObject Scalar(string kind, string content, bool complete) =>
            new() { ["type"] = "scalar", ["kind"] = kind, ["content"] = content, ["complete"] = complete };

        private JsonObject? Container(int depth, bool obj)
        {
            var items = new JsonArray();
            char stop = obj ? '}' : ']';
            Space();
            bool complete = Eat(stop);
            while (!complete && !End && !invalid)
            {
                if (obj)
                {
                    if (!Eat('"')) return Bad();
                    string key = ReadString(out bool keyComplete);
                    Space();
                    var entry = new JsonObject { ["key"] = key, ["keyComplete"] = keyComplete };
                    items.Add(entry);
                    if (End) break;
                    if (!Eat(':')) return Bad();
                    Space();
                    entry["value"] = Value(depth + 1);
                }
                else if (Value(depth + 1) is { } next) items.Add(next);
                Space();
                if (End) break;
                complete = Eat(stop);
                if (!complete && !Eat(',')) return Bad();
                Space();
            }
            var node = new JsonObject
            {
                ["type"] = obj ? "object" : "array",
                [obj ? "entries" : "values"] = items,
                ["complete"] = complete
            };
            if (complete && items.Count == 0) node["emptyText"] = ToolStrings.Get(language, "tool_json_empty_container");
            return node;
        }

        private string ReadString(out bool complete)
        {
            complete = false;
            var text = new StringBuilder();
            while (!End)
            {
                char ch = source[pos++];
                if (ch == '"') { complete = true; break; }
                if (ch < ' ') { invalid = true; break; }
                if (ch == '\\')
                {
                    if (End) break;
                    char escape = source[pos++];
                    if (escape == 'u')
                    {
                        int value = 0;
                        for (int i = 0; i < 4; i++)
                        {
                            if (End) return text.ToString();
                            char digit = source[pos++];
                            if (!char.IsAsciiHexDigit(digit)) { invalid = true; return ""; }
                            value = value * 16 + (char.IsAsciiDigit(digit) ? digit - '0' : (digit | 32) - 'a' + 10);
                        }
                        ch = (char)value;
                    }
                    else
                    {
                        int index = "\"\\/bfnrt".IndexOf(escape);
                        if (index < 0) { invalid = true; break; }
                        ch = "\"\\/\b\f\n\r\t"[index];
                    }
                }
                text.Append(ch);
            }
            return text.ToString();
        }
    }
}
