using System.Text;

namespace Agora.Execution;

public sealed record WebMath(string Tex, bool Display);

public sealed record WebCitation(
    string Id,
    string Title,
    string? Url,
    string? FileName,
    string? Location,
    string? Excerpt);

public sealed record WebCitationMarker(
    string Token,
    string Label,
    WebCitation[] Sources,
    string AccessibilityLabel);

public sealed record WebTextData(
    string Markdown,
    WebMath[] Math,
    int[][] SourceMap,
    WebCitationMarker[] Citations);

// Android app/webui/WebUiTextMapping.kt: markdown with math already split out by the app's
// parseLatexSpans, so the browser detects formulas exactly as the app does.
public static class WebTextMapping
{
    public const char MathOpen = '\uE000';
    public const char MathClose = '\uE001';

    public static WebTextData ToWebText(this string source, bool parseInlineDollarMath)
    {
        var spans = LatexText.ParseLatexSpans(source, parseInlineDollarMath);
        var math = new List<WebMath>();
        var sourceMap = new List<int[]>();
        var builder = new StringBuilder();
        int sourceCursor = 0;
        int lastDelta = 0;
        void Mapped(char character, int original)
        {
            int length = builder.Length;
            int delta = original - length;
            if (delta != lastDelta)
            {
                sourceMap.Add([length, original]);
                lastDelta = delta;
            }
            builder.Append(character);
        }
        foreach (var span in spans)
        {
            if (span.IsLatex)
            {
                int start = source.IndexOf(span.Source, sourceCursor, StringComparison.Ordinal);
                if (start < sourceCursor) throw new InvalidOperationException("LaTeX source could not be located.");
                string slot = $"{MathOpen}{math.Count}{MathClose}";
                foreach (char character in slot) Mapped(character, start);
                sourceCursor = start + span.Source.Length;
                math.Add(new WebMath(span.Content, span.Display));
            }
            else
            {
                for (int index = 0; index < span.Content.Length; index++)
                {
                    char character = span.Content[index];
                    // Plain-span dollar escaping can insert a protective slash, but no source glyph.
                    bool inserted = character == '\\' && index + 1 < span.Content.Length &&
                        span.Content[index + 1] == '$' && sourceCursor < source.Length &&
                        source[sourceCursor] == '$';
                    Mapped(character == MathOpen || character == MathClose ? '\uFFFD' : character, sourceCursor);
                    if (!inserted) sourceCursor += 1;
                }
            }
        }
        if (sourceCursor - builder.Length != lastDelta) sourceMap.Add([builder.Length, sourceCursor]);
        return new WebTextData(builder.ToString(), math.ToArray(), sourceMap.ToArray(), []);
    }
}
