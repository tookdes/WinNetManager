using System.Text;

namespace WinNetManager.Core;

/// <summary>
/// Shared PowerShell single-quoted string escaping and delimiter detection helpers.
/// PowerShell treats U+0027 (') as well as Unicode single-quote characters
/// U+2018, U+2019, U+201A, and U+201B as single-quote string delimiters.
/// </summary>
public static class PowerShellEscaping
{
    public static bool IsSingleQuoteDelimiter(char c) =>
        c is '\'' or '\u2018' or '\u2019' or '\u201A' or '\u201B';

    public static bool IsUnicodeSingleQuoteDelimiter(char c) =>
        c is '\u2018' or '\u2019' or '\u201A' or '\u201B';

    public static bool ContainsSingleQuoteDelimiter(string? input)
    {
        if (string.IsNullOrEmpty(input)) return false;
        foreach (char c in input)
        {
            if (IsSingleQuoteDelimiter(c)) return true;
        }
        return false;
    }

    public static bool ContainsUnicodeSingleQuoteDelimiter(string? input)
    {
        if (string.IsNullOrEmpty(input)) return false;
        foreach (char c in input)
        {
            if (IsUnicodeSingleQuoteDelimiter(c)) return true;
        }
        return false;
    }

    /// <summary>
    /// Escapes a string for safe use inside PowerShell single quotes ('...').
    /// Doubles all five PowerShell single-quote delimiters (U+0027, U+2018..U+201B).
    /// Other characters must be preserved: dropping any of them can silently select a
    /// different adapter or firewall rule. Callers validate names separately.
    /// </summary>
    public static string EscapeSingleQuoted(string? input)
    {
        if (string.IsNullOrEmpty(input)) return "";

        var sb = new StringBuilder(input.Length);
        foreach (char c in input)
        {
            if (IsSingleQuoteDelimiter(c))
            {
                sb.Append(c);
                sb.Append(c);
            }
            else
            {
                sb.Append(c);
            }
        }
        return sb.ToString();
    }
}
