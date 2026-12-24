using System.Globalization;
using System.Text;

namespace Nimbus.Launcher;

/// <summary>
/// The calculator of the search box: + - * / (also x × ÷), ^, % (divides by 100) and parentheses, in double precision.
/// Numbers: with both "," and ".", the last one is the decimal mark and the other separates thousands; a single "," or "." is
/// the decimal mark (in English, "1,500" is one thousand five hundred); several of the same kind separate thousands.
/// </summary>
public static class Calculator
{
    private const int MaxLength = 200;

    private readonly record struct Token(char Kind, double Value);   // Kind: 'n' number, or the operator

    /// <param name="english">English reads a comma followed by groups of three digits as thousands.</param>
    /// <param name="format">How to write the result and the interpreted expression.</param>
    public static bool TryEvaluate(string query, bool english, CultureInfo format, out string result, out string interpreted)
    {
        result = interpreted = null;
        if (string.IsNullOrWhiteSpace(query) || query.Length > MaxLength) return false;
        var tokens = Tokenize(query, english);
        if (tokens == null || !tokens.Any(t => t.Kind is '+' or '-' or '*' or '/' or '^' or '%')) return false;

        int at = 0;
        if (!Sum(tokens, ref at, out double value) || at != tokens.Count || !double.IsFinite(value)) return false;

        value = Math.Round(value, 10);
        result = (value == 0 ? 0 : value).ToString("#,0.##########", format);
        interpreted = Write(tokens, format);
        return true;
    }

    private static List<Token> Tokenize(string q, bool english)
    {
        var list = new List<Token>();
        for (int i = 0; i < q.Length;)
        {
            char c = q[i];
            if (char.IsWhiteSpace(c)) { i++; continue; }
            if (char.IsAsciiDigit(c) || c is '.' or ',')
            {
                int start = i;
                while (i < q.Length && (char.IsAsciiDigit(q[i]) || q[i] is '.' or ',')) i++;
                if (!TryNumber(q[start..i], english, out double n)) return null;
                list.Add(new Token('n', n));
                continue;
            }
            char op = c switch { 'x' or '×' => '*', '÷' => '/', '+' or '-' or '*' or '/' or '^' or '%' or '(' or ')' => c, _ => '\0' };
            if (op == '\0') return null;
            list.Add(new Token(op, 0));
            i++;
        }
        return list;
    }

    public static bool TryNumber(string text, bool english, out double value)
    {
        value = 0;
        if (string.IsNullOrEmpty(text) || !text.Any(char.IsAsciiDigit)) return false;
        int dots = text.Count(c => c == '.'), commas = text.Count(c => c == ',');
        string plain;
        if (dots > 0 && commas > 0)
        {
            int last = Math.Max(text.LastIndexOf('.'), text.LastIndexOf(','));
            char mark = text[last], group = mark == ',' ? '.' : ',';
            string whole = text[..last];
            if (whole.Contains(mark) || !IsGrouped(whole, group)) return false;
            plain = whole.Replace(group.ToString(), "") + "." + text[(last + 1)..];
        }
        else if (commas == 1 && !(english && IsGrouped(text, ','))) plain = text.Replace(',', '.');
        else if (dots == 1) plain = text;
        else if (commas + dots > 0)
        {
            char group = commas > 0 ? ',' : '.';
            if (!IsGrouped(text, group)) return false;
            plain = text.Replace(group.ToString(), "");
        }
        else plain = text;
        return double.TryParse(plain, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out value);
    }

    /// <summary>1 to 3 digits (not starting with 0), then groups of exactly 3.</summary>
    private static bool IsGrouped(string text, char separator)
    {
        var parts = text.Split(separator);
        return parts.Length > 1 && parts[0].Length is >= 1 and <= 3 && parts[0][0] != '0' && parts.Skip(1).All(p => p.Length == 3);
    }

    private static bool Take(List<Token> t, ref int at, char kind)
    {
        if (at >= t.Count || t[at].Kind != kind) return false;
        at++;
        return true;
    }

    private static bool Sum(List<Token> t, ref int at, out double value)
    {
        if (!Product(t, ref at, out value)) return false;
        while (true)
        {
            bool add = Take(t, ref at, '+');
            if (!add && !Take(t, ref at, '-')) return true;
            if (!Product(t, ref at, out double right)) return false;
            value = add ? value + right : value - right;
        }
    }

    private static bool Product(List<Token> t, ref int at, out double value)
    {
        if (!Signed(t, ref at, out value)) return false;
        while (true)
        {
            bool multiply = Take(t, ref at, '*');
            if (!multiply && !Take(t, ref at, '/')) return true;
            if (!Signed(t, ref at, out double right)) return false;
            value = multiply ? value * right : value / right;
        }
    }

    // -2^2 is -4: the power binds tighter than the sign.
    private static bool Signed(List<Token> t, ref int at, out double value)
    {
        if (Take(t, ref at, '-'))
        {
            bool ok = Signed(t, ref at, out value);
            value = -value;
            return ok;
        }
        if (Take(t, ref at, '+')) return Signed(t, ref at, out value);

        if (Take(t, ref at, '('))
        {
            if (!Sum(t, ref at, out value) || !Take(t, ref at, ')')) return false;
        }
        else
        {
            value = 0;
            if (at >= t.Count || t[at].Kind != 'n') return false;
            value = t[at++].Value;
        }
        while (Take(t, ref at, '%')) value /= 100;
        if (Take(t, ref at, '^'))
        {
            if (!Signed(t, ref at, out double exponent)) return false;   // right associative
            value = Math.Pow(value, exponent);
        }
        return true;
    }

    private static string Write(List<Token> tokens, CultureInfo format)
    {
        var sb = new StringBuilder();
        char previous = '\0';
        foreach (var token in tokens)
        {
            bool afterValue = previous is 'n' or ')' or '%';
            switch (token.Kind)
            {
                case 'n': sb.Append(token.Value.ToString("0.###############", format)); break;
                case '+' or '-' or '*' or '/' when afterValue:
                    sb.Append(' ').Append(token.Kind == '*' ? '×' : token.Kind == '/' ? '÷' : token.Kind).Append(' ');
                    break;
                default: sb.Append(token.Kind); break;
            }
            previous = token.Kind;
        }
        return sb.ToString();
    }
}
