using System.Buffers;

namespace Nimbus.Launcher;

/// <summary>
/// Lower case without Latin accents, so "relatorio" and "Relatório" compare as equal. One char stays one char, except the
/// loose combining marks of decomposed (NFD) names, which are dropped. Plain ASCII costs no allocation and no table lookup.
/// </summary>
public static class TextFold
{
    // Latin-1 Supplement to Latin Extended-B, and Latin Extended Additional. Other scripts keep their letters (й is not и).
    private static readonly char[] Low = Table(0x00C0, 0x0250), High = Table(0x1E00, 0x1F00);

    private static char[] Table(int first, int end)
    {
        var t = new char[end - first];
        for (int c = first; c < end; c++)
        {
            char lower = char.ToLowerInvariant((char)c);
            string parts = lower.ToString().Normalize(System.Text.NormalizationForm.FormD);
            t[c - first] = parts.Length > 1 && parts[0] < 0x80 ? parts[0] : lower;
        }
        return t;
    }

    private static bool IsMark(char c) => c is >= '\u0300' and <= '\u036F';

    public static char Char(char c)
    {
        if (c < 0x80) return c is >= 'A' and <= 'Z' ? (char)(c | 0x20) : c;
        if (c is >= '\u00C0' and < '\u0250') return Low[c - 0x00C0];
        if (c is >= '\u1E00' and < '\u1F00') return High[c - 0x1E00];
        return char.ToLowerInvariant(c);
    }

    public static bool IsCombiningMark(char c) => IsMark(c);

    /// <summary>Writes the folded form of <paramref name="source"/> into <paramref name="dest"/> (at least as long); returns its length.</summary>
    public static int Fold(ReadOnlySpan<char> source, Span<char> dest)
    {
        source.ToLowerInvariant(dest);   // vectorised: enough for ASCII
        var lowered = dest[..source.Length];
        int first = lowered.IndexOfAnyExceptInRange('\0', '\u007F');
        if (first < 0) return source.Length;
        int n = first;
        for (int i = first; i < source.Length; i++)
            if (!IsMark(lowered[i])) dest[n++] = Char(lowered[i]);
        return n;
    }

    /// <summary>The folded text; the same instance when there is nothing to change.</summary>
    public static string Fold(string s)
    {
        if (string.IsNullOrEmpty(s)) return s;
        int i = 0;
        while (i < s.Length && !IsMark(s[i]) && Char(s[i]) == s[i]) i++;
        if (i == s.Length) return s;
        char[] rented = ArrayPool<char>.Shared.Rent(s.Length);
        try { return new string(rented, 0, Fold(s, rented)); }
        finally { ArrayPool<char>.Shared.Return(rented); }
    }
}
