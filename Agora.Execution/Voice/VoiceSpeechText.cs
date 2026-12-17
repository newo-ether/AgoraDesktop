using System.Text;
using System.Text.RegularExpressions;

namespace Agora.Execution;

// Keep a watermark into stable plain text. Neither a streaming code fence nor a source
// URL should be spoken or sent to the configured speech service.
public static class VoiceSpeechText
{
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
    private static readonly Regex Blocks = new(@"```[\s\S]*?(?:```|$)|~~~[\s\S]*?(?:~~~|$)|\$\$[\s\S]*?(?:\$\$|$)|\\\[[\s\S]*?(?:\\\]|$)", Options);
    private static readonly Regex Images = new(@"!\[[^\]]*\]\([^)]*(?:\)|$)", Options);
    private static readonly Regex Links = new(@"\[([^\]]+)\]\([^)]*(?:\)|$)", Options);
    private static readonly Regex Hidden = new(
        @"https?://\S+|<[^>]+>|:?\bcontentReference\[oaicite:\d+\]\{index=\d+\}|\[\d+(?:\s*,\s*\d+)*\]|" +
        @"\uE200[^\uE200\uE201]*(?:\uE201|$)|【turn\d+[a-z]+\d+】|cite(?:turn\d+[a-z]+\d+)+|[\uE201\uE202]|[`*_~]", Options);
    private static readonly Regex Prefix = new(@"^[ \t]*(?:#{1,6}|>+|[-+]|\d+\.)[ \t]+", Options | RegexOptions.Multiline);
    private static readonly Regex Spaces = new(@"[ \t|]+", Options);
    private static readonly Regex Horizontal = new(@"^[\s\-:|]+$", Options);
    private const string Closing = "”’》）」】]}\"')";
    private const string Pause = "，,、：:";

    public static string Clean(string markdown, bool settled = true)
    {
        string text = Blocks.Replace(markdown.ReplaceLineEndings("\n"), "\n");
        if (!settled)
        {
            int bracket = text.LastIndexOf('[');
            if (bracket >= 0)
            {
                string tail = text[bracket..];
                if (!tail.Contains(']') || tail.EndsWith(']') || tail.Contains("](") && !tail.Contains(')'))
                    text = text[..bracket];
            }
            int reference = text.LastIndexOf("contentReference[", StringComparison.OrdinalIgnoreCase);
            if (reference >= 0 && !text[reference..].Contains('}')) text = text[..reference];
        }
        text = Links.Replace(Images.Replace(text, ""), "$1");
        text = Hidden.Replace(Prefix.Replace(text, ""), "").Replace(@"\(", "").Replace(@"\)", "");
        return string.Join('\n', Spaces.Replace(text, " ").Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Where(line => !Horizontal.IsMatch(line)));
    }

    public static bool HasSpeech(string text) => text.EnumerateRunes().Any(Rune.IsLetterOrDigit);

    public static IReadOnlyList<string> Chunks(string clean, ref int consumed, bool settled, bool live)
    {
        var output = new List<string>();
        while (consumed < clean.Length)
        {
            int limit = live ? consumed == 0 ? 48 : 180 : consumed == 0 ? 140 : 360;
            int count = Boundary(clean.AsSpan(consumed), limit, live, settled);
            if (count == 0) break;
            string chunk = clean.Substring(consumed, count).Trim();
            consumed += count;
            if (HasSpeech(chunk)) output.Add(chunk);
        }
        return output;
    }

    private static int Boundary(ReadOnlySpan<char> text, int limit, bool live, bool settled)
    {
        int boundary = 0;
        for (int i = 0; i < Math.Min(limit, text.Length); i++)
        {
            char c = text[i];
            bool end = "。！？；\n".Contains(c) || ".!?;".Contains(c) &&
                (i + 1 == text.Length ? settled : char.IsWhiteSpace(text[i + 1]) || Closing.Contains(text[i + 1]));
            if (!end && !(limit == 48 && i >= 11 && Pause.Contains(c))) continue;
            while (i + 1 < Math.Min(limit, text.Length) && Closing.Contains(text[i + 1])) i++;
            if (limit == 48 && i < 5) continue;
            boundary = i + 1;
            if (live) return boundary;
        }
        if (text.Length < limit) return settled ? text.Length : boundary;
        if (boundary != 0) return boundary;
        for (int i = limit - 1; i >= limit / 2; i--)
            if (Pause.Contains(text[i]) || char.IsWhiteSpace(text[i])) return i + 1;
        return char.IsHighSurrogate(text[limit - 1]) ? limit - 1 : limit;
    }
}
