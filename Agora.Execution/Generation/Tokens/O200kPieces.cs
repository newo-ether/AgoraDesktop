using System.Globalization;
using System.Text;

namespace Agora.Execution;

// Matches the ordered alternatives of Android BpeTokenCount.O200K_PATTERN. Operate on
// Unicode scalars so a non-BMP letter or emoji is never split into UTF-16 surrogates.
internal static class O200kPieces
{
    [Flags]
    private enum Kind
    {
        Other = 0, Upper = 1, Lower = 2, Letter = 4, Number = 8, Space = 16,
        Word = Upper | Lower, Alphanumeric = Letter | Number
    }

    private static Kind Read(string text, int index, out int next)
    {
        if (!Rune.TryGetRuneAt(text, index, out var rune)) rune = Rune.ReplacementChar;
        next = index + rune.Utf16SequenceLength;
        return Rune.GetUnicodeCategory(rune) switch
        {
            UnicodeCategory.UppercaseLetter or UnicodeCategory.TitlecaseLetter => Kind.Letter | Kind.Upper,
            UnicodeCategory.LowercaseLetter => Kind.Letter | Kind.Lower,
            UnicodeCategory.ModifierLetter or UnicodeCategory.OtherLetter => Kind.Letter | Kind.Word,
            UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or
                UnicodeCategory.EnclosingMark => Kind.Word,
            UnicodeCategory.DecimalDigitNumber or UnicodeCategory.LetterNumber or
                UnicodeCategory.OtherNumber => Kind.Number,
            _ => Rune.IsWhiteSpace(rune) ? Kind.Space : Kind.Other
        };
    }

    internal static int End(string text, int start)
    {
        Kind first = Read(text, start, out int next);
        if (first == Kind.Number)
        {
            int end = next;
            for (int i = 1; i < 3 && end < text.Length && Read(text, end, out next) == Kind.Number; i++) end = next;
            return end;
        }

        // A combining mark can match either the optional prefix or a word character.
        int word = (first & Kind.Letter) != 0 ? start : next;
        if (text[start] is not ('\r' or '\n'))
        {
            int end = WordEnd(text, word, out bool lowerMatch);
            if (!lowerMatch && first == Kind.Word) return ContractionEnd(text, word);
            if (end > word) return ContractionEnd(text, end);
        }

        int punctuation = text[start] == ' ' ? next : start;
        int at = punctuation;
        while (at < text.Length && (Read(text, at, out next) & (Kind.Space | Kind.Alphanumeric)) == 0)
            at = next;
        if (at > punctuation)
        {
            while (at < text.Length && text[at] is '\r' or '\n' or '/') at++;
            return at;
        }

        // Whitespace through the last line break wins. Otherwise reserve one space
        // for the following piece if the run contains more than one and isn't final.
        int lastBreak = start, last = start;
        at = start;
        while (at < text.Length && Read(text, at, out next) == Kind.Space)
        {
            if (text[at] is '\r' or '\n') lastBreak = next;
            last = at;
            at = next;
        }
        if (lastBreak > start) return lastBreak;
        return at < text.Length && last > start ? last : at;
    }

    // Greedily match upper* lower+ first. A modifier, uncased letter or mark belongs
    // to both sets, so it can satisfy lower+ even before trailing uppercase letters.
    private static int WordEnd(string text, int at, out bool lowerMatch)
    {
        int lastLower = at;
        lowerMatch = false;
        while (at < text.Length)
        {
            var kind = Read(text, at, out int next);
            if ((kind & Kind.Upper) == 0) break;
            if ((kind & Kind.Lower) != 0)
            {
                lowerMatch = true;
                lastLower = next;
            }
            at = next;
        }
        while (at < text.Length && (Read(text, at, out int next) & Kind.Lower) != 0)
        {
            lowerMatch = true;
            at = lastLower = next;
        }
        return lowerMatch ? lastLower : at;
    }

    private static int ContractionEnd(string text, int end)
    {
        if (text.Length - end < 2 || text[end] != '\'') return end;
        return text[end + 1] switch
        {
            's' or 'S' or 'ſ' or 't' or 'T' or 'm' or 'M' or 'd' or 'D' => end + 2,
            'r' or 'R' or 'v' or 'V' when text.Length - end >= 3 && text[end + 2] is 'e' or 'E' => end + 3,
            'l' or 'L' when text.Length - end >= 3 && text[end + 2] is 'l' or 'L' => end + 3,
            _ => end
        };
    }
}
