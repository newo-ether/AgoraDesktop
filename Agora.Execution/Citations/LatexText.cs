using System.Text;
using System.Text.RegularExpressions;

namespace Agora.Execution;

public sealed record LatexSpan(bool IsLatex, string Content, bool Display, string Source);

// Android ui/components/LatexRenderer.kt: parseLatexSpans and the markdown protection it
// depends on. A LaTeX span keeps Source (delimiters included, plus whitespace trimmed next to an
// inline formula) so a copy of the rendered text still reproduces the original.
public static class LatexText
{
    private static readonly Regex MathUnicode = new("[\u0370-\u03FF\u2200-\u2AFF]", RegexOptions.CultureInvariant);
    private static readonly Regex LatexCommand = new(@"\\[a-zA-Z]+", RegexOptions.CultureInvariant);
    private static readonly Regex EscapedDollar = new(@"\\\$", RegexOptions.CultureInvariant);
    private static readonly Regex MathStructure = new(@"[\^_]\{|\\begin|\\end", RegexOptions.CultureInvariant);
    private static readonly Regex PureNum = new(@"^-?\d+(\.\d+)?\\?%?$", RegexOptions.CultureInvariant);
    private static readonly Regex MathOps = new(@"[+\-*/=<>|^_]", RegexOptions.CultureInvariant);
    private static readonly Regex ProseWord = new(
        @"\b(and|or|the|a|an|in|on|to|for|of|is|are|was|were|be|it|we|you|he|she|they|" +
        @"costs?|price|dollar|another|other|this|that|each|per|total|only|about|" +
        @"more|less|than|with|from|by|can|will|would|should|could|may|not|but|" +
        @"one|two|three|four|five|ten|new|old|some|all|any|just|also|has|have|had|what)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex SentencePunct = new(@"[.!?;:][""»)\t ]", RegexOptions.CultureInvariant);
    private static readonly Regex Whitespace = new(@"[ \t\n\u000B\f\r]+", RegexOptions.CultureInvariant);

    private readonly record struct ProtectedRange(int Start, int EndExclusive);

    private static List<ProtectedRange> FindMarkdownProtectedRanges(string src)
    {
        var ranges = new List<ProtectedRange>();
        int index = 0;
        while (index < src.Length)
        {
            if (string.CompareOrdinal(src, index, "```", 0, 3) == 0)
            {
                int end = src.IndexOf("```", index + 3, StringComparison.Ordinal);
                int endExclusive = end >= 0 ? end + 3 : src.Length;
                ranges.Add(new ProtectedRange(index, endExclusive));
                index = endExclusive;
                continue;
            }
            if (src[index] == '`')
            {
                int newline = src.IndexOf('\n', index + 1);
                int lineEnd = newline >= 0 ? newline : src.Length;
                int end = src.IndexOf('`', index + 1);
                int endExclusive = end >= 0 && end < lineEnd ? end + 1 : lineEnd;
                ranges.Add(new ProtectedRange(index, endExclusive));
                index = endExclusive;
                continue;
            }
            index++;
        }
        return ranges;
    }

    private static bool NonAsciiInsideBraces(string s)
    {
        int depth = 0;
        bool escaped = false;
        foreach (char ch in s)
        {
            if (escaped)
            {
                escaped = false;
                continue;
            }
            if (ch == '\\')
            {
                escaped = true;
                continue;
            }
            if (ch == '{')
            {
                depth++;
                continue;
            }
            if (ch == '}' && depth > 0)
            {
                depth--;
                continue;
            }
            if (ch > 127 && depth == 0 && !MathUnicode.IsMatch(ch.ToString()) && char.IsLetter(ch)) return false;
        }
        return true;
    }

    private static bool IsLikelyLatex(string content)
    {
        string t = content.Trim();
        if (t.Length == 0) return false;
        if (!NonAsciiInsideBraces(t)) return false;
        if (LatexCommand.IsMatch(t)) return true;
        if (EscapedDollar.IsMatch(t)) return true;
        if (MathStructure.IsMatch(t)) return true;
        if (PureNum.IsMatch(t)) return true;
        if (t.Length == 1 && char.IsLetterOrDigit(t[0])) return true;
        bool hasMathOps = MathOps.IsMatch(t);
        if (SentencePunct.IsMatch(t)) return false;
        var words = Whitespace.Split(t);
        bool hasProseWord = words.Any(word => word.Length > 1 && ProseWord.IsMatch(word));
        if (hasProseWord && !hasMathOps) return false;
        if (words.Length > 5 && !hasMathOps) return false;
        if (!t.Any(char.IsLetter) && !hasMathOps) return false;
        return true;
    }

    public static string EscapeDollarForMarkdown(string src)
    {
        var protectedRanges = FindMarkdownProtectedRanges(src);
        var builder = new StringBuilder(src.Length);
        int protectedIndex = 0;
        int index = 0;
        while (index < src.Length)
        {
            while (protectedIndex < protectedRanges.Count && protectedRanges[protectedIndex].EndExclusive <= index)
                protectedIndex++;
            if (protectedIndex < protectedRanges.Count && index >= protectedRanges[protectedIndex].Start)
            {
                var range = protectedRanges[protectedIndex];
                builder.Append(src, index, range.EndExclusive - index);
                index = range.EndExclusive;
                protectedIndex++;
                continue;
            }
            char ch = src[index];
            if (ch == '$' && (index == 0 || src[index - 1] != '\\')) builder.Append('\\');
            builder.Append(ch);
            index++;
        }
        return builder.ToString();
    }

    private static bool StartsWith(string text, int index, string value) =>
        index + value.Length <= text.Length && string.CompareOrdinal(text, index, value, 0, value.Length) == 0;

    public static List<LatexSpan> ParseLatexSpans(string text, bool parseInlineDollarMath = false)
    {
        var spans = new List<LatexSpan>();
        var buffer = new StringBuilder();
        var protectedRanges = FindMarkdownProtectedRanges(text);
        int protectedIndex = 0;
        int index = 0;
        void FlushPlain()
        {
            if (buffer.Length == 0) return;
            string content = buffer.ToString();
            spans.Add(new LatexSpan(false, content, false, content));
            buffer.Clear();
        }
        while (index < text.Length)
        {
            while (protectedIndex < protectedRanges.Count && protectedRanges[protectedIndex].EndExclusive <= index)
                protectedIndex++;
            if (protectedIndex < protectedRanges.Count && index >= protectedRanges[protectedIndex].Start)
            {
                var range = protectedRanges[protectedIndex];
                buffer.Append(text, index, range.EndExclusive - index);
                index = range.EndExclusive;
                protectedIndex++;
                continue;
            }

            if (StartsWith(text, index, "$$"))
            {
                int end = text.IndexOf("$$", index + 2, StringComparison.Ordinal);
                if (end >= 0)
                {
                    string latex = text[(index + 2)..end].Trim();
                    if (latex.Length > 0 && NonAsciiInsideBraces(latex))
                    {
                        FlushPlain();
                        spans.Add(new LatexSpan(true, latex, true, text[index..(end + 2)]));
                        index = end + 2;
                        continue;
                    }
                    if (latex.Length > 0)
                    {
                        buffer.Append("$$");
                        index += 2;
                        continue;
                    }
                    buffer.Append("$$");
                    index += 2;
                    continue;
                }
            }

            if (StartsWith(text, index, "\\["))
            {
                int end = text.IndexOf("\\]", index + 2, StringComparison.Ordinal);
                if (end >= 0)
                {
                    string latex = text[(index + 2)..end].Trim();
                    if (latex.Length > 0 && NonAsciiInsideBraces(latex))
                    {
                        FlushPlain();
                        spans.Add(new LatexSpan(true, latex, true, text[index..(end + 2)]));
                        index = end + 2;
                        continue;
                    }
                    if (latex.Length > 0)
                    {
                        buffer.Append("\\[");
                        index += 2;
                        continue;
                    }
                    buffer.Append("\\[");
                    index += 2;
                    continue;
                }
            }

            if (StartsWith(text, index, "\\("))
            {
                int end = text.IndexOf("\\)", index + 2, StringComparison.Ordinal);
                if (end >= 0)
                {
                    string latex = text[(index + 2)..end].Trim();
                    if (latex.Length > 0 && NonAsciiInsideBraces(latex))
                    {
                        FlushPlain();
                        spans.Add(new LatexSpan(true, latex, false, text[index..(end + 2)]));
                        index = end + 2;
                        continue;
                    }
                    if (latex.Length > 0)
                    {
                        buffer.Append("\\(");
                        index += 2;
                        continue;
                    }
                    buffer.Append("\\(");
                    index += 2;
                    continue;
                }
            }

            if (parseInlineDollarMath && text[index] == '$' && !StartsWith(text, index, "$$"))
            {
                char previous = index > 0 ? text[index - 1] : ' ';
                if (previous != '\\')
                {
                    int newline = text.IndexOf('\n', index + 1);
                    int lineEnd = newline < 0 ? text.Length : newline;
                    int end = text.IndexOf('$', index + 1);
                    while (end >= index + 1 && end < lineEnd && text[end - 1] == '\\')
                        end = text.IndexOf('$', end + 1);
                    if (end >= index + 1 && end < lineEnd)
                    {
                        string latex = text[(index + 1)..end].Trim();
                        if (latex.Length > 0 && IsLikelyLatex(latex))
                        {
                            FlushPlain();
                            spans.Add(new LatexSpan(true, latex, false, text[index..(end + 1)]));
                            index = end + 1;
                            continue;
                        }
                        buffer.Append('$');
                        index++;
                        continue;
                    }
                    buffer.Append('$');
                    index++;
                    continue;
                }
            }

            if (StartsWith(text, index, "\\$"))
            {
                buffer.Append('$');
                index += 2;
                continue;
            }

            buffer.Append(text[index]);
            index++;
        }
        FlushPlain();

        for (int position = 0; position < spans.Count; position++)
        {
            var span = spans[position];
            if (!span.IsLatex)
                spans[position] = span with { Content = EscapeDollarForMarkdown(span.Content) };
        }

        for (int position = 0; position < spans.Count; position++)
        {
            var span = spans[position];
            if (!span.IsLatex || span.Display) continue;
            string source = span.Source;
            if (position > 0)
            {
                var previous = spans[position - 1];
                if (!previous.IsLatex)
                {
                    string trimmed = previous.Content.TrimEnd();
                    source = previous.Content[trimmed.Length..] + source;
                    spans[position - 1] = previous with { Content = trimmed };
                }
            }
            if (position + 1 < spans.Count)
            {
                var next = spans[position + 1];
                if (!next.IsLatex)
                {
                    string trimmed = next.Content.TrimStart();
                    source += next.Content[..(next.Content.Length - trimmed.Length)];
                    spans[position + 1] = next with { Content = trimmed };
                }
            }
            spans[position] = span with { Source = source };
        }
        return spans;
    }
}
