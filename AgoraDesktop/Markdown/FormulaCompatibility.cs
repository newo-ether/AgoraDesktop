using System;
using System.Collections.Generic;
using System.Text;

namespace AgoraDesktop;

// CSharpMath accepts a smaller command vocabulary and can consume punctuation
// as part of a command. Adapt only failed TeX, never the stored or copied text.
internal static class FormulaCompatibility
{
    public static string Adapt(string source)
    {
        var output = new StringBuilder(source.Length);
        var fractionEnds = new Stack<int>();
        int bars = 0;
        for (int i = 0; i < source.Length;)
        {
            while (fractionEnds.TryPeek(out int close) && i >= close)
            {
                output.Append('}');
                fractionEnds.Pop();
            }
            if (source[i] != '\\' || i + 1 == source.Length) { output.Append(source[i++]); continue; }
            int start = i++;
            if (!char.IsAsciiLetter(source[i]))
            {
                if (source[i] == '*') output.Append(@"\ast ");
                else output.Append(source, start, 2);
                i++;
                continue;
            }
            while (i < source.Length && char.IsAsciiLetter(source[i])) i++;
            string command = source[start..i];
            switch (command)
            {
                case @"\boldsymbol":
                    output.Append(@"\bm");
                    break;
                case @"\tfrac":
                case @"\dfrac":
                    int end = i;
                    if (ReadGroup(source, ref end) && ReadGroup(source, ref end))
                    {
                        output.Append(command == @"\tfrac" ? @"{\textstyle\frac" : @"{\displaystyle\frac");
                        // Keep scanning both arguments so nested commands also
                        // receive compatibility handling inside a boxed result.
                        fractionEnds.Push(end);
                    }
                    else output.Append(@"\frac");
                    break;
                case @"\big": case @"\Big": case @"\bigg": case @"\Bigg":
                case @"\bigl": case @"\Bigl": case @"\biggl": case @"\Biggl":
                case @"\bigr": case @"\Bigr": case @"\biggr": case @"\Biggr":
                    // CSharpMath supports scalable fences in place of fixed-size ones.
                    var rest = source.AsSpan(i).TrimStart();
                    bool bar = rest.StartsWith(@"\|") || rest.StartsWith("|");
                    if (bar) output.Append(bars++ % 2 == 0 ? @"\left" : @"\right");
                    else if (rest.StartsWith("(") || rest.StartsWith("[") || rest.StartsWith(@"\{"))
                        output.Append(@"\left");
                    else if (rest.StartsWith(")") || rest.StartsWith("]") || rest.StartsWith(@"\}"))
                        output.Append(@"\right");
                    break;
                default:
                    output.Append(command);
                    if (i < source.Length && source[i] is '\'' or '=' or '+' or '-' or '<' or '>')
                        output.Append(' ');
                    break;
            }
        }
        return output.Append('}', fractionEnds.Count).ToString();
    }

    private static bool ReadGroup(string source, ref int at)
    {
        while (at < source.Length && char.IsWhiteSpace(source[at])) at++;
        if (at >= source.Length || source[at++] != '{') return false;
        int depth = 1;
        while (at < source.Length)
        {
            char c = source[at++];
            if (c == '\\' && at < source.Length) at++;
            else if (c == '{') depth++;
            else if (c == '}' && --depth == 0) return true;
        }
        return false;
    }
}
