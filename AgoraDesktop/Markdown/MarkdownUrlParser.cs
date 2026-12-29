using System;
using System.Linq;
using Markdig.Helpers;
using Markdig.Parsers;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace AgoraDesktop;

// Match before Markdown consumes underscores and brackets in a bare URL. Do not
// rewrite the source: selection, streaming and citation spans use its offsets.
internal sealed class MarkdownUrlParser : InlineParser
{
    internal static Uri? SafeLink(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Any(char.IsControl) ||
            !Uri.TryCreate(value, UriKind.Absolute, out var uri)) return null;
        return uri.Scheme switch
        {
            "https" or "http" when uri.Host.Length > 0 && uri.UserInfo.Length == 0 => uri,
            "mailto" when uri.Host.Length > 0 && uri.UserInfo.Length > 0 &&
                !value.Contains("%0a", StringComparison.OrdinalIgnoreCase) && !value.Contains("%0d", StringComparison.OrdinalIgnoreCase) => uri,
            _ => null
        };
    }

    public MarkdownUrlParser() => OpeningCharacters = ['h', 'H', 'w', 'W', 'm', 'M'];

    public override bool Match(InlineProcessor processor, ref StringSlice slice)
    {
        int start = slice.Start;
        string text = slice.Text;
        if (start > 0 && (char.IsAsciiLetterOrDigit(text[start - 1]) || text[start - 1] is '/' or '\\' or '@' or '.'))
            return false;
        var input = text.AsSpan(start, slice.Length);
        const StringComparison ignoreCase = StringComparison.OrdinalIgnoreCase;
        bool www = input.StartsWith("www.", ignoreCase);
        if (!www && !input.StartsWith("https://", ignoreCase) && !input.StartsWith("http://", ignoreCase)
            && !input.StartsWith("mailto:", ignoreCase)) return false;

        int end = 0, square = 0;
        while (end < input.Length && !Stop(input[end]))
        {
            // The next characters may be ](destination) or ][ref]. A balanced
            // bracket in a query or an IPv6 host still belongs to the URL.
            if (input[end] == '[') square++;
            if (input[end] == ']' && --square < 0) break;
            end++;
        }
        var candidate = input[..end];
        // **https://example.org**正文 must leave the closing stars for emphasis.
        if (start > 0 && text[start - 1] is '*' or '_' or '~')
        {
            int open = start - 1;
            while (open > 0 && text[open - 1] == text[start - 1]) open--;
            int close = candidate.IndexOf(text.AsSpan(open, start - open));
            if (close > 0 && (text[open] == '*' || close + start - open == end))
                candidate = candidate[..close];
        }
        int length = TrimmedLength(candidate);
        if (www && (length <= 4 || !candidate[4..length].Contains('.'))) return false;
        string label = text.Substring(start, length);
        string url = www ? "http://" + label : label;
        if (SafeLink(url) == null) return false;

        var span = new SourceSpan(processor.GetSourcePosition(start, out int line, out int column),
            processor.GetSourcePosition(start + length - 1));
        var literal = new LiteralInline(label) { Span = span, Line = line, Column = column };
        slice.Start += length;
        for (var parent = processor.Inline; parent != null; parent = parent.Parent)
        {
            if (parent is not LinkDelimiterInline) continue;
            // [url] may still become an explicit link, reference, or image.
            // Defer activation until Markdig has resolved the closing bracket.
            literal.SetData(typeof(MarkdownUrlParser), url);
            processor.Inline = literal;
            return true;
        }
        var link = new LinkInline(url, string.Empty)
        {
            Span = span, Line = line, Column = column, IsAutoLink = true, IsClosed = true
        };
        link.AppendChild(literal);
        processor.Inline = link;
        return true;
    }

    // Same prose boundaries as Compose isUrlStopCharacter and WebUI URL_STOP.
    private static bool Stop(char c) => char.IsWhiteSpace(c) || c is '<' or '>' or '"' or '\u0060' or '|' or
        >= '\u2010' and <= '\u2027' or >= '\u2030' and <= '\u205e' or >= '\u3000' and <= '\u303f' or
        >= '\uff01' and <= '\uff0f' or >= '\uff1a' and <= '\uff20' or >= '\uff3b' and <= '\uff40' or
        >= '\uff5b' and <= '\uff65';

    public static int TrimmedLength(ReadOnlySpan<char> value)
    {
        const string closing = ")]}）】》」』";
        const string opening = "([{（【《「『";
        Span<int> balance = stackalloc int[closing.Length];
        balance.Clear();
        int end = value.Length;
        bool counted = false;
        while (end > 0)
        {
            char last = value[end - 1];
            int pair = closing.IndexOf(last);
            if (pair < 0)
            {
                if (!".,:;!?\"'\u0060…。，、；：！？”’".Contains(last)) break;
            }
            else
            {
                if (!counted)
                {
                    foreach (char c in value)
                    {
                        int index = closing.IndexOf(c);
                        if (index >= 0) balance[index]++;
                        else if ((index = opening.IndexOf(c)) >= 0) balance[index]--;
                    }
                    counted = true;
                }
                if (balance[pair] <= 0) break;
                balance[pair]--;
            }
            end--;
        }
        return end;
    }
}
