using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Agora.Execution;

public sealed record CitationAnchor(int StartIndex, int EndIndex, string CitedText);

// Android core/model Citation.kt: the single owner of citation identity, URL safety,
// private-marker stripping and copy text. Stored as a version 1 "citation" segment.
public sealed record CitationRecord(
    int Version,
    string SourceId,
    string Provider,
    string Kind,
    string Title,
    string? Url = null,
    string? FileName = null,
    string? Location = null,
    string? ProviderSourceId = null,
    string? Excerpt = null,
    IReadOnlyList<CitationAnchor>? Anchors = null)
{
    public IReadOnlyList<CitationAnchor> AnchorsOrEmpty => Anchors ?? Array.Empty<CitationAnchor>();
}

public static class CitationPolicy
{
    public const int Version = 1;
    public const int MaxSources = 99;
    public const int MaxAnchorsPerSource = 32;
    public const int MaxMetadataChars = 512;
    public const int MaxUrlChars = 4096;
    public const int MaxCitedTextChars = 4096;
    public const int MaxExcerptChars = 8192;

    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant |
        RegexOptions.NonBacktracking;

    private static readonly Regex PrivateEnvelope = new(
        "\uE200(?:cite|filecite)\uE202[^\uE200\uE201]+\uE201", Options);
    private static readonly Regex BarePrivateEnvelope = new(
        "\uE200(?:turn\\d+[a-z]+\\d+)(?:\uE202turn\\d+[a-z]+\\d+)*\uE201", Options);
    private static readonly Regex CjkTurnMarker = new("【turn\\d+[a-z]+\\d+】", Options);
    private static readonly Regex PlainPrivateArtifact = new("cite(?:turn\\d+[a-z]+\\d+)+", Options);
    private static readonly Regex MarkerDelimiter = new("[\uE200\uE201\uE202]", RegexOptions.CultureInvariant |
        RegexOptions.NonBacktracking);
    private static readonly Regex TrailingPlainPrivateArtifact = new(
        "cite(?:turn\\d+[a-z]+\\d+)*(?:turn(?:\\d+(?:[a-z]+\\d*)?)?)$", Options);

    private static readonly Regex[] PrivatePatterns =
    [
        PrivateEnvelope, BarePrivateEnvelope, CjkTurnMarker, PlainPrivateArtifact, TrailingPlainPrivateArtifact,
        MarkerDelimiter
    ];

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static CitationRecord? Create(
        string? provider,
        string? kind,
        string? title = null,
        string? url = null,
        string? fileName = null,
        string? location = null,
        string? providerSourceId = null,
        string? excerpt = null,
        IReadOnlyList<CitationAnchor>? anchors = null,
        string? answerText = null)
    {
        string normalizedProvider = (BoundedMetadata(provider) ?? "").ToLowerInvariant();
        string normalizedKind = (BoundedMetadata(kind) ?? "").ToLowerInvariant();
        if (normalizedProvider.Length == 0 || normalizedKind.Length == 0) return null;

        string? safeUrl = SafeHttpUrl(url);
        string? normalizedFileName = BoundedMetadata(fileName);
        string? normalizedPrivateId = BoundedMetadata(providerSourceId);
        string? explicitTitle = BoundedMetadata(title);
        if (!string.IsNullOrWhiteSpace(url) && safeUrl == null && explicitTitle == null &&
            normalizedFileName == null && normalizedPrivateId == null) return null;
        string normalizedTitle = explicitTitle ?? normalizedFileName ?? (safeUrl != null ? UrlHost(safeUrl) : null) ??
            Capitalize(normalizedProvider);
        if (safeUrl == null && normalizedFileName == null && normalizedPrivateId == null &&
            string.IsNullOrWhiteSpace(normalizedTitle)) return null;

        var normalizedAnchors = (anchors ?? [])
            .Select(anchor => NormalizeAnchor(anchor, answerText))
            .Where(anchor => anchor != null)
            .Select(anchor => anchor!)
            .Distinct()
            .Take(MaxAnchorsPerSource)
            .ToArray();
        string identity = safeUrl != null
            ? "url:" + safeUrl
            : string.Join('\u001f', normalizedProvider, normalizedKind, normalizedPrivateId ?? "",
                normalizedFileName ?? "", normalizedTitle);
        return new CitationRecord(Version, "citation_" + Sha256(identity)[..24], normalizedProvider,
            normalizedKind, normalizedTitle, safeUrl, normalizedFileName, BoundedMetadata(location),
            normalizedPrivateId, Bounded(excerpt, MaxExcerptChars), normalizedAnchors);
    }

    public static CitationRecord? Normalize(CitationRecord record, string? answerText = null)
    {
        if (record.Version != Version) return null;
        return Create(record.Provider, record.Kind, record.Title, record.Url, record.FileName, record.Location,
            record.ProviderSourceId, record.Excerpt, record.AnchorsOrEmpty, answerText);
    }

    public static CitationRecord Merge(CitationRecord first, CitationRecord incoming)
    {
        if (first.SourceId != incoming.SourceId)
            throw new ArgumentException("Citation identities differ.", nameof(incoming));
        var anchors = first.AnchorsOrEmpty.ToList();
        foreach (var anchor in incoming.AnchorsOrEmpty)
        {
            int sameStart = anchors.FindIndex(existing => existing.StartIndex == anchor.StartIndex);
            if (sameStart >= 0 && anchor.EndIndex >= anchors[sameStart].EndIndex) anchors[sameStart] = anchor;
            else if (sameStart < 0 && !anchors.Contains(anchor) && anchors.Count < MaxAnchorsPerSource)
                anchors.Add(anchor);
        }
        return first with
        {
            Title = string.IsNullOrWhiteSpace(first.Title) ? incoming.Title : first.Title,
            Url = first.Url ?? incoming.Url,
            FileName = first.FileName ?? incoming.FileName,
            Location = first.Location ?? incoming.Location,
            ProviderSourceId = first.ProviderSourceId ?? incoming.ProviderSourceId,
            Excerpt = first.Excerpt ?? incoming.Excerpt,
            Anchors = anchors
        };
    }

    // kotlinx.serialization Json defaults: encodeDefaults = false (version 1 and empty anchors
    // omitted), explicitNulls = true (null metadata written as null).
    public static string Encode(CitationRecord record)
    {
        var value = new JsonObject();
        if (record.Version != Version) value["version"] = record.Version;
        value["sourceId"] = record.SourceId;
        value["provider"] = record.Provider;
        value["kind"] = record.Kind;
        value["title"] = record.Title;
        value["url"] = record.Url;
        value["fileName"] = record.FileName;
        value["location"] = record.Location;
        value["providerSourceId"] = record.ProviderSourceId;
        value["excerpt"] = record.Excerpt;
        var anchors = record.AnchorsOrEmpty;
        if (anchors.Count > 0)
            value["anchors"] = new JsonArray(anchors.Select(anchor => (JsonNode)new JsonObject
            {
                ["startIndex"] = anchor.StartIndex,
                ["endIndex"] = anchor.EndIndex,
                ["citedText"] = anchor.CitedText
            }).ToArray());
        return value.ToJsonString(JsonOptions);
    }

    public static CitationRecord? Decode(string raw, string? answerText = null)
    {
        JsonDocument document;
        try { document = JsonDocument.Parse(raw); }
        catch (JsonException) { return null; }
        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            int version = Version;
            if (root.TryGetProperty("version", out var versionValue) &&
                (versionValue.ValueKind != JsonValueKind.Number || !versionValue.TryGetInt32(out version)))
                return null;
            if (!ReadString(root, "sourceId", required: true, out string? sourceId)) return null;
            if (!ReadString(root, "provider", required: true, out string? provider)) return null;
            if (!ReadString(root, "kind", required: true, out string? kind)) return null;
            if (!ReadString(root, "title", required: true, out string? title)) return null;
            if (!ReadString(root, "url", required: false, out string? url)) return null;
            if (!ReadString(root, "fileName", required: false, out string? fileName)) return null;
            if (!ReadString(root, "location", required: false, out string? location)) return null;
            if (!ReadString(root, "providerSourceId", required: false, out string? providerSourceId)) return null;
            if (!ReadString(root, "excerpt", required: false, out string? excerpt)) return null;
            var anchors = new List<CitationAnchor>();
            if (root.TryGetProperty("anchors", out var list))
            {
                if (list.ValueKind != JsonValueKind.Array) return null;
                foreach (var entry in list.EnumerateArray())
                {
                    if (entry.ValueKind != JsonValueKind.Object) return null;
                    if (!entry.TryGetProperty("startIndex", out var start) || start.ValueKind != JsonValueKind.Number ||
                        !start.TryGetInt32(out int startIndex)) return null;
                    if (!entry.TryGetProperty("endIndex", out var end) || end.ValueKind != JsonValueKind.Number ||
                        !end.TryGetInt32(out int endIndex)) return null;
                    if (!ReadString(entry, "citedText", required: true, out string? cited)) return null;
                    anchors.Add(new CitationAnchor(startIndex, endIndex, cited!));
                }
            }
            return Normalize(new CitationRecord(version, sourceId!, provider!, kind!, title!,
                url, fileName, location, providerSourceId, excerpt, anchors), answerText);
        }
    }

    private static bool ReadString(JsonElement value, string key, bool required, out string? result)
    {
        result = null;
        if (!value.TryGetProperty(key, out var field)) return !required;
        if (field.ValueKind == JsonValueKind.Null) return !required;
        if (field.ValueKind != JsonValueKind.String) return false;
        result = field.GetString();
        return true;
    }

    // java.net.URI normalization: lowercase scheme and host, default ports dropped, dot segments
    // resolved, non-ASCII percent-encoded by toASCIIString().
    public static string? SafeHttpUrl(string? raw)
    {
        string? value = Bounded(raw?.Trim(), MaxUrlChars);
        if (value == null) return null;
        if (!IsUriSyntax(value)) return null;
        int colon = value.IndexOf(':');
        if (colon <= 0) return null;
        for (int index = 0; index < colon; index++)
        {
            char c = value[index];
            if (index == 0 ? !char.IsAsciiLetter(c) : !(char.IsAsciiLetterOrDigit(c) || c is '+' or '-' or '.'))
                return null;
        }
        string scheme = value[..colon].ToLowerInvariant();
        if (scheme is not ("http" or "https")) return null;
        if (value.Length < colon + 3 || value[colon + 1] != '/' || value[colon + 2] != '/') return null;
        int authorityStart = colon + 3;
        int authorityEnd = authorityStart;
        while (authorityEnd < value.Length && value[authorityEnd] is not ('/' or '?' or '#')) authorityEnd++;
        string authority = value[authorityStart..authorityEnd];
        if (authority.Contains('@')) return null;
        string host;
        int port = -1;
        if (authority.StartsWith('['))
        {
            int close = authority.IndexOf(']');
            if (close < 0) return null;
            string inner = authority[1..close];
            if (inner.Length == 0 || inner.Any(c => !(char.IsAsciiHexDigit(c) || c is ':' or '.'))) return null;
            host = authority[..(close + 1)].ToLowerInvariant();
            if (close + 1 < authority.Length &&
                (authority[close + 1] != ':' || !TryPort(authority[(close + 2)..], out port))) return null;
        }
        else
        {
            int portColon = authority.IndexOf(':');
            string rawHost = portColon >= 0 ? authority[..portColon] : authority;
            if (portColon >= 0 && !TryPort(authority[(portColon + 1)..], out port)) return null;
            if (rawHost.Length == 0) return null;
            if (rawHost.Any(c => c is '/' or '\\' or '?' or '#' or '[' or ']' or '@')) return null;
            host = rawHost.ToLowerInvariant();
        }
        if (host.Length == 0) return null;
        int normalizedPort = (scheme == "http" && port == 80) || (scheme == "https" && port == 443) ? -1 : port;
        int hash = value.IndexOf('#', authorityEnd);
        int queryLimit = hash >= 0 ? hash : value.Length;
        int question = value.IndexOf('?', authorityEnd);
        if (question >= queryLimit) question = -1;
        string path = value[authorityEnd..(question >= 0 ? question : queryLimit)];
        string query = question >= 0 ? value[(question + 1)..queryLimit] : "";
        string fragment = hash >= 0 ? value[(hash + 1)..] : "";
        var builder = new StringBuilder();
        builder.Append(scheme).Append("://").Append(host);
        if (normalizedPort >= 0) builder.Append(':').Append(normalizedPort);
        builder.Append(AsciiEncode(NormalizePath(path)));
        if (question >= 0) builder.Append('?').Append(AsciiEncode(query));
        if (hash >= 0) builder.Append('#').Append(AsciiEncode(fragment));
        string result = builder.ToString();
        return result.Length <= MaxUrlChars ? result : null;
    }

    private static bool TryPort(string text, out int port)
    {
        port = -1;
        if (text.Length == 0) return true;
        if (text.Length > 9) return false;
        foreach (char c in text) if (!char.IsAsciiDigit(c)) return false;
        return int.TryParse(text, out port);
    }

    private static bool IsUriSyntax(string value)
    {
        for (int index = 0; index < value.Length; index++)
        {
            char c = value[index];
            if (c == '%')
            {
                if (index + 2 >= value.Length || !char.IsAsciiHexDigit(value[index + 1]) ||
                    !char.IsAsciiHexDigit(value[index + 2])) return false;
                index += 2;
                continue;
            }
            if (c <= 0x20 || c == 0x7F) return false;
            if (c < 0x80)
            {
                if (char.IsAsciiLetterOrDigit(c) || "-_.!~*'();/?:@&=+$,[]#".IndexOf(c) >= 0) continue;
                return false;
            }
            if (char.IsWhiteSpace(c) || char.IsControl(c)) return false;
        }
        return true;
    }

    private static string NormalizePath(string path)
    {
        if (path.Length == 0 || path[0] != '/') return path;
        var output = new List<string>();
        bool trailingSlash = path.EndsWith('/');
        string[] segments = path[1..].Split('/');
        for (int index = 0; index < segments.Length; index++)
        {
            string segment = segments[index];
            bool final = index == segments.Length - 1;
            if (segment == ".")
            {
                if (final) trailingSlash = true;
                continue;
            }
            if (segment == "..")
            {
                if (output.Count > 0) output.RemoveAt(output.Count - 1);
                if (final) trailingSlash = true;
                continue;
            }
            if (final && segment.Length == 0)
            {
                trailingSlash = true;
                continue;
            }
            output.Add(segment);
        }
        string result = "/" + string.Join("/", output);
        return trailingSlash && !result.EndsWith('/') ? result + "/" : result;
    }

    private static string AsciiEncode(string value)
    {
        if (!value.Any(c => c >= 0x80)) return value;
        var builder = new StringBuilder(value.Length);
        for (int index = 0; index < value.Length; index++)
        {
            char c = value[index];
            if (c < 0x80)
            {
                builder.Append(c);
                continue;
            }
            string scalar;
            if (char.IsHighSurrogate(c) && index + 1 < value.Length && char.IsLowSurrogate(value[index + 1]))
            {
                scalar = value.Substring(index, 2);
                index++;
            }
            else scalar = c.ToString();
            foreach (byte b in Encoding.UTF8.GetBytes(scalar)) builder.Append('%').Append(b.ToString("X2"));
        }
        return builder.ToString();
    }

    public static string StripPrivateMarkers(string text, List<int>? sourcePositions = null)
    {
        string cleaned = text;
        foreach (var pattern in PrivatePatterns)
        {
            if (sourcePositions != null)
            {
                var matches = pattern.Matches(cleaned);
                for (int index = matches.Count - 1; index >= 0; index--)
                {
                    var match = matches[index];
                    int start = Math.Min(match.Index, sourcePositions.Count);
                    int length = Math.Min(match.Length, sourcePositions.Count - start);
                    sourcePositions.RemoveRange(start, length);
                }
            }
            cleaned = pattern.Replace(cleaned, "");
        }
        return cleaned;
    }

    public static string CopyText(string answer, IReadOnlyList<CitationRecord> citations)
    {
        string cleaned = StripPrivateMarkers(answer);
        var normalized = Deduplicate(citations, cleaned);
        if (normalized.Count == 0) return cleaned;
        var sources = normalized.Select((source, index) =>
        {
            string title = EscapeMarkdownLabel(source.Title);
            string locationSuffix = source.Location != null ? " - " + source.Location : "";
            string rendered = source.Url != null
                ? $"[{title}]({source.Url.Replace(")", "%29")})" : title;
            return $"{index + 1}. {rendered}{locationSuffix}";
        });
        return cleaned.TrimEnd() + "\n\n## Sources\n" + string.Join("\n", sources);
    }

    public static List<CitationRecord> Deduplicate(IEnumerable<CitationRecord> citations, string? answerText = null)
    {
        var result = new Dictionary<string, CitationRecord>(StringComparer.Ordinal);
        var order = new List<string>();
        foreach (var raw in citations)
        {
            var citation = Normalize(raw, answerText);
            if (citation == null) continue;
            if (!result.TryGetValue(citation.SourceId, out var existing))
            {
                if (result.Count >= MaxSources) continue;
                result[citation.SourceId] = citation;
                order.Add(citation.SourceId);
            }
            else result[citation.SourceId] = Merge(existing, citation);
        }
        return order.Select(id => result[id]).ToList();
    }

    private static CitationAnchor? NormalizeAnchor(CitationAnchor anchor, string? answerText)
    {
        if (anchor.StartIndex < 0 || anchor.EndIndex <= anchor.StartIndex) return null;
        string? supplied = Bounded(anchor.CitedText, MaxCitedTextChars);
        if (supplied == null) return null;
        if (answerText == null)
        {
            if (anchor.EndIndex - anchor.StartIndex != supplied.Length) return null;
            return anchor with { CitedText = supplied };
        }
        if (anchor.EndIndex > answerText.Length) return null;
        string actual = answerText[anchor.StartIndex..anchor.EndIndex];
        if (actual == supplied) return anchor with { CitedText = actual };
        int recovered = answerText.IndexOf(supplied, StringComparison.Ordinal);
        if (recovered < 0) return null;
        if (answerText.IndexOf(supplied, recovered + 1, StringComparison.Ordinal) >= 0) return null;
        return new CitationAnchor(recovered, recovered + supplied.Length, supplied);
    }

    private static string UrlHost(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return "Source";
        string host = uri.Host;
        if (host.StartsWith("www.", StringComparison.Ordinal)) host = host[4..];
        return host.Length > 0 ? host : "Source";
    }

    private static string? BoundedMetadata(string? value) => Bounded(value?.Trim(), MaxMetadataChars);

    private static string? Bounded(string? value, int maxChars)
    {
        string? raw = string.IsNullOrEmpty(value) ? null : value;
        if (raw == null) return null;
        if (raw.Length <= maxChars) return raw;
        int end = maxChars;
        if (end >= 1 && end < raw.Length && char.IsHighSurrogate(raw[end - 1]) && char.IsLowSurrogate(raw[end]))
            end--;
        return raw[..end];
    }

    private static string Capitalize(string value) =>
        value.Length == 0 ? value : char.ToUpperInvariant(value[0]) + value[1..];

    private static string EscapeMarkdownLabel(string value) =>
        value.Replace("\\", "\\\\").Replace("[", "\\[").Replace("]", "\\]");

    private static string Sha256(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}

/// <summary>Compose: ChatMessage.citationRecords() over persisted version 1 citation segments.</summary>
public static class CitationSegments
{
    public static List<CitationRecord> Read(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object) return [];
        string answerText = payload.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String
            ? text.GetString() ?? "" : "";
        if (!payload.TryGetProperty("segments", out var segments) || segments.ValueKind != JsonValueKind.Array)
            return [];
        var decoded = new List<CitationRecord>();
        foreach (var segment in segments.EnumerateArray())
        {
            if (segment.ValueKind != JsonValueKind.Object) continue;
            if (!segment.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String ||
                type.GetString() != "citation") continue;
            if (!segment.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.String)
                continue;
            string? raw = content.GetString();
            if (string.IsNullOrEmpty(raw)) continue;
            if (CitationPolicy.Decode(raw, answerText) is { } record) decoded.Add(record);
        }
        return CitationPolicy.Deduplicate(decoded, answerText);
    }
}
