using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Agora.Execution;

public sealed record CitationAnchor(int StartIndex, int EndIndex, string CitedText);
public sealed record AnswerSource(string Title, Uri Url, IReadOnlyList<CitationAnchor> Anchors)
{
    public string Label => Url.IdnHost.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? Url.IdnHost[4..] : Url.IdnHost;
}

// Position and URL validation apply equally to a fresh answer and to imported/stored segments.
public static class AnswerCitations
{
    public static Uri? SafeUrl(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw.Length > 4096 || raw.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c == '\\') ||
            !Uri.TryCreate(raw, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http") ||
            uri.HostNameType is UriHostNameType.Unknown or UriHostNameType.Basic || uri.UserInfo.Length != 0 ||
            !uri.IsWellFormedOriginalString()) return null;
        try { return uri.IdnHost.Length == 0 || uri.AbsoluteUri.Length > 4096 ? null : uri; }
        catch (UriFormatException) { return null; }
    }

    private static string? Text(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String
            ? field.GetString() : null;

    public static AnswerSource[] Read(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object) return [];
        string? answer = null;
        var list = new Dictionary<string, (string Title, Uri Url, List<CitationAnchor> Anchors)>(StringComparer.Ordinal);
        void Add(JsonElement item)
        {
            if (SafeUrl(Text(item, "url")) is not { } url) return;
            if (!list.TryGetValue(url.AbsoluteUri, out var source))
            {
                if (list.Count >= 99) return;
                string title = Clean(Text(item, "title") ?? "").Trim().ReplaceLineEndings(" ");
                if (title.Length > 512) title = title[..(char.IsHighSurrogate(title[511]) ? 511 : 512)];
                source = (title.Length == 0 ? url.IdnHost.StartsWith("www.", StringComparison.OrdinalIgnoreCase)
                    ? url.IdnHost[4..] : url.IdnHost : title, url, []);
                list.Add(url.AbsoluteUri, source);
            }

            void Anchor(JsonElement anchor, string from, string to, string content)
            {
                if (Text(anchor, content) is not { Length: > 0 and <= 4096 } cited) return;
                answer ??= Text(payload, "text") ?? "";
                static int Index(JsonElement node, string key) =>
                    node.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int i) ? i : -1;
                int start = Index(anchor, from), end = Index(anchor, to);
                if (start < 0 || end <= start || end > answer.Length) return;
                if (!answer.AsSpan(start, end - start).SequenceEqual(cited))
                {
                    start = answer.IndexOf(cited, StringComparison.Ordinal);
                    if (start < 0 || answer.IndexOf(cited, start + 1, StringComparison.Ordinal) >= 0) return;
                    end = start + cited.Length;
                }
                if (char.IsLowSurrogate(answer[start]) || char.IsHighSurrogate(answer[end - 1])) return;
                var valid = new CitationAnchor(start, end, cited);
                int index = source.Anchors.FindIndex(a => a.StartIndex == valid.StartIndex);
                if (index >= 0 && valid.EndIndex > source.Anchors[index].EndIndex) source.Anchors[index] = valid;
                if (index < 0 && source.Anchors.Count < 32) source.Anchors.Add(valid);
            }
            if (item.TryGetProperty("anchors", out var anchors) && anchors.ValueKind == JsonValueKind.Array)
                foreach (var anchor in anchors.EnumerateArray().Take(32)) Anchor(anchor, "startIndex", "endIndex", "citedText");
            else Anchor(item, "start", "end", "text");
        }
        if (payload.TryGetProperty("citations", out var raw) && raw.ValueKind == JsonValueKind.Array)
            foreach (var item in raw.EnumerateArray().Take(99 * 32)) Add(item);
        if (payload.TryGetProperty("segments", out var segments) && segments.ValueKind == JsonValueKind.Array)
            foreach (var segment in segments.EnumerateArray())
            {
                if (Text(segment, "type") != "citation" || Text(segment, "content") is not { Length: > 0 and <= 1_000_000 } json) continue;
                try
                {
                    using var doc = JsonDocument.Parse(json);
                    var source = doc.RootElement;
                    if (source.ValueKind == JsonValueKind.Object &&
                        (!source.TryGetProperty("version", out var version) || version.ValueKind == JsonValueKind.Number &&
                            version.TryGetInt32(out var number) && number == 1)) Add(source);
                }
                catch (JsonException) { }
            }
        return list.Values.Select(s => new AnswerSource(s.Title, s.Url, s.Anchors.ToArray())).ToArray();
    }

    internal static void WriteSegments(JsonObject payload, JsonArray incoming)
    {
        var data = new JsonObject { ["text"] = payload["text"]?.DeepClone(), ["citations"] = incoming };
        foreach (var source in Read(JsonSerializer.SerializeToElement(data)))
        {
            var url = source.Url.AbsoluteUri;
            string digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("url:" + url)));
            var record = new
            {
                version = 1, sourceId = "citation_" + digest[..24], kind = "url", provider = "deepseek",
                title = source.Title, url, anchors = source.Anchors
            };
            payload["segments"]!.AsArray().Add(new JsonObject
            {
                ["type"] = "citation", ["content"] = JsonSerializer.Serialize(record, JsonSerializerOptions.Web)
            });
        }
    }

    private static readonly Regex PrivateMarkers = new(
        @"\uE200(?:cite|filecite|turn\d+[a-z]+\d+)[^\uE200\uE201]*\uE201|【turn\d+[a-z]+\d+】|cite(?:turn\d+[a-z]+\d+)+|[\uE200\uE201\uE202]",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static string Clean(string value) => PrivateMarkers.Replace(value, "");

    public static string Copy(JsonElement payload)
    {
        string answer = Clean(Text(payload, "text") ?? "");
        var sources = Read(payload);
        if (sources.Length == 0) return answer;
        var output = new StringBuilder(answer.TrimEnd()).Append("\n\n## Sources");
        int index = 0;
        foreach (var source in sources)
        {
            string label = source.Title.Replace(@"\", @"\\").Replace("[", @"\[").Replace("]", @"\]");
            string url = source.Url.AbsoluteUri.Replace("(", "%28").Replace(")", "%29");
            output.Append('\n').Append(++index).Append(". [").Append(label).Append("](").Append(url).Append(')');
        }
        return output.ToString();
    }
}
