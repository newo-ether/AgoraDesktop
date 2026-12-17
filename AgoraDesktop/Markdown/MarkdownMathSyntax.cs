using System;
using System.Linq;
using System.Text.RegularExpressions;
using Markdig;
using Markdig.Helpers;
using Markdig.Parsers;
using Markdig.Renderers;
using Markdig.Renderers.Html;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace AgoraDesktop;

internal sealed class MarkdownMathInline : LeafInline
{
    public required string Formula { get; init; }
    public required string Original { get; init; }
    public bool Display { get; init; }
    public bool Rendered { get; set; }
}

// Only the Markdown inline parser can admit a formula; code and link destinations keep their normal owners.
internal sealed class MarkdownMathExtension(bool dollar) : IMarkdownExtension
{
    public void Setup(MarkdownPipelineBuilder pipeline) => pipeline.InlineParsers.Insert(0, new Parser(dollar));
    public void Setup(MarkdownPipeline pipeline, IMarkdownRenderer renderer)
    {
        if (renderer is HtmlRenderer html) html.ObjectRenderers.Insert(0, new SignatureRenderer());
    }

    private sealed class SignatureRenderer : HtmlObjectRenderer<MarkdownMathInline>
    {
        protected override void Write(HtmlRenderer renderer, MarkdownMathInline value) => renderer.WriteEscape(value.Original);
    }

    private sealed class Parser : InlineParser
    {
        private readonly bool dollar;
        public Parser(bool dollar) { this.dollar = dollar; OpeningCharacters = ['$', '\\']; }
        public override bool Match(InlineProcessor processor, ref StringSlice slice)
        {
            int start = slice.Start;
            string input = slice.Text;
            string? close = null;
            int width = 2;
            bool display = false;
            if (slice.CurrentChar == '$' && slice.PeekChar() == '$') { close = "$$"; display = true; }
            else if (slice.CurrentChar == '\\' && slice.PeekChar() is '[' or '(')
            {
                display = slice.PeekChar() == '['; close = display ? "\\]" : "\\)";
            }
            else if (dollar && slice.CurrentChar == '$' && (start == 0 || input[start - 1] is not ('\\' or '$')))
            { close = "$"; width = 1; }
            if (close is null || start > 0 && input[start - 1] == '\\') return false;
            int end = input.IndexOf(close, start + width, StringComparison.Ordinal);
            if (width == 1)
                while (end >= 0 && input[end - 1] == '\\') end = input.IndexOf(close, end + 1, StringComparison.Ordinal);
            if (end < 0 || end + width - 1 > slice.End)
            {
                // Preserve an explicit opener while waiting for the next chunk.
                // Only consume the delimiter so subsequent Markdown still parses.
                if (slice.CurrentChar != '\\') return false;
                processor.Inline = new LiteralInline(input.Substring(start, width))
                {
                    Span = new SourceSpan(processor.GetSourcePosition(start), processor.GetSourcePosition(start + width - 1))
                };
                slice.Start += width;
                return true;
            }
            if (width == 1 && input.AsSpan(start, end - start).Contains('\n')) return false;
            string formula = input[(start + width)..end].Trim();
            if (formula.Length == 0 || !UnicodeAllowed(formula) || width == 1 && !LikelyMath(formula)) return false;
            int sourceStart = processor.GetSourcePosition(start, out int line, out int column);
            processor.Inline = new MarkdownMathInline
            {
                Formula = formula, Original = input[start..(end + width)], Display = display,
                Span = new SourceSpan(sourceStart, processor.GetSourcePosition(end + width - 1)), Line = line, Column = column
            };
            slice.Start = end + width;
            return true;
        }
    }

    private static bool UnicodeAllowed(string text)
    {
        int depth = 0; bool escaped = false;
        foreach (char value in text)
        {
            if (escaped) { escaped = false; continue; }
            if (value == '\\') { escaped = true; continue; }
            if (value == '{') depth++;
            else if (value == '}') depth = Math.Max(0, depth - 1);
            else if (value > 127 && depth == 0 && value is not (>= '\u0370' and <= '\u03ff' or >= '\u2200' and <= '\u2aff') && char.IsLetter(value)) return false;
        }
        return true;
    }

    private static bool LikelyMath(string text)
    {
        if (Regex.IsMatch(text, @"\\[a-zA-Z]+|\\\$|[\^_]\{|\\begin|\\end") || Regex.IsMatch(text, @"^-?\d+(\.\d+)?\\?%?$")) return true;
        if (text.Length == 1 && char.IsLetterOrDigit(text[0])) return true;
        bool operators = text.IndexOfAny(['+', '-', '*', '/', '=', '<', '>', '|', '^', '_']) >= 0;
        if (Regex.IsMatch(text, "[.!?;:][\"\u00bb) \\t]")) return false;
        var words = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        const string prose = "and|or|the|an|in|on|to|for|of|is|are|was|were|be|it|we|you|he|she|they|costs?|price|dollar|another|other|this|that|each|per|total|only|about|more|less|than|with|from|by|can|will|would|should|could|may|not|but|one|two|three|four|five|ten|new|old|some|all|any|just|also|has|have|had|what";
        if (!operators && (words.Length > 5 || words.Any(word => Regex.IsMatch(word, "^(" + prose + ")$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)))) return false;
        return operators || text.Any(char.IsLetter);
    }
}
