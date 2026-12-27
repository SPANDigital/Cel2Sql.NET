using System.Text;
using Cel2Sql.Errors;

namespace Cel2Sql.Dialects.Postgres;

/// <summary>
/// Converts RE2 regex patterns to POSIX ERE format for PostgreSQL.
/// Performs security validation to prevent ReDoS attacks (CWE-1333) via the
/// shared <see cref="RegexGuard"/> primitives.
///
/// <para>Ported from the Go <c>dialect/postgres/regex.go</c> implementation.</para>
/// </summary>
internal static class PostgresRegex
{
    private const string UserMessage = "Invalid pattern in expression";
    private const string EngineLabel = "PostgreSQL POSIX regex";

    /// <summary>
    /// Converts an RE2 regex pattern to POSIX ERE format for PostgreSQL.
    ///
    /// <para>Security checks performed (in order):
    /// <list type="number">
    ///   <item>Pattern length limit</item>
    ///   <item>Extract <c>(?i)</c> flag</item>
    ///   <item>Detect unsupported features: lookahead, lookbehind, named groups, inline flags</item>
    ///   <item>Detect catastrophic nested quantifiers</item>
    ///   <item>Count and limit capture groups</item>
    ///   <item>Detect exponential alternation</item>
    ///   <item>Check nesting depth</item>
    /// </list></para>
    /// </summary>
    /// <param name="re2Pattern">The RE2 regex pattern.</param>
    /// <returns>A <see cref="RegexResult"/> with the POSIX pattern and case sensitivity flag.</returns>
    /// <exception cref="ConversionException">If the pattern is invalid or contains unsupported features.</exception>
    internal static RegexResult ConvertRe2ToPosix(string re2Pattern)
    {
        // 1. Check pattern length
        RegexGuard.CheckLength(re2Pattern, UserMessage);

        // 2. Extract case-insensitive flag
        bool caseInsensitive = false;
        string pattern = re2Pattern;
        if (pattern.StartsWith("(?i)", StringComparison.Ordinal))
        {
            caseInsensitive = true;
            pattern = pattern.Substring(4);
        }

        // 3. Detect unsupported features (incl. inline flags other than (?i))
        RegexGuard.CheckUnsupportedConstructs(pattern, UserMessage, EngineLabel);
        RegexGuard.CheckBraces(pattern, UserMessage, RegexGuard.BraceMode.LiteralBeforeNonDigit);
        RegexGuard.CheckInlineFlags(pattern, UserMessage, EngineLabel);

        // 4. Detect catastrophic nested quantifiers
        RegexGuard.CheckCatastrophicQuantifiers(pattern, UserMessage);

        // 5. Count and limit capture groups
        RegexGuard.CheckGroupCount(pattern, UserMessage);

        // 6. Detect exponential alternation patterns
        RegexGuard.CheckQuantifiedAlternation(pattern, UserMessage);

        // 7. Check nesting depth
        RegexGuard.CheckNestingDepth(pattern, UserMessage);

        // Rule 9 (conformance SPEC.md, "Regular expression safety"): the pattern compiles as RE2.
        RegexGuard.CheckRe2Syntax(re2Pattern, UserMessage);

        // 8. Rewrite the class escapes to their POSIX forms
        string posix = RewriteClassEscapes(pattern);

        return new RegexResult(posix, caseInsensitive);
    }

    /// <summary>
    /// The PostgreSQL ARE form of each Perl class escape. <c>\B</c> is <c>\Y</c>, ARE's "not at
    /// the beginning or end of a word": both are zero-width, where a bracket expression would
    /// consume a character.
    /// </summary>
    private static string? ClassEscapeForm(char escaped) => escaped switch
    {
        'd' => "[[:digit:]]",
        'D' => "[^[:digit:]]",
        'w' => "[[:alnum:]_]",
        'W' => "[^[:alnum:]_]",
        's' => "[[:space:]]",
        'S' => "[^[:space:]]",
        'b' => "\\y",
        'B' => "\\Y",
        _ => null,
    };

    /// <summary>
    /// Writes each Perl class escape of an RE2 pattern in its PostgreSQL form and copies
    /// everything else as it stands (conformance SPEC.md, "Rewriting regular expressions"). The
    /// pattern is read from left to right, and three things are copied whole: an escape other
    /// than a class escape (<c>\\d</c> is a backslash and then <c>d</c>); a bracket expression,
    /// from <c>[</c> to the <c>]</c> that closes it, where a <c>]</c> right after the <c>[</c> or
    /// after <c>[^</c> is a member, and so is a class such as <c>[:alpha:]</c> (a class escape
    /// inside one is read by PostgreSQL itself: <c>[\d-]</c> stays <c>[\d-]</c>, where
    /// <c>[[[:digit:]]-]</c> would not match <c>5</c>); and quoted text, from <c>\Q</c> to
    /// <c>\E</c> or the end of the pattern. A non-capturing group <c>(?:...)</c> is read by
    /// PostgreSQL's ARE and is not rewritten.
    /// </summary>
    internal static string RewriteClassEscapes(string pattern)
    {
        var output = new StringBuilder(pattern.Length);
        int i = 0;
        while (i < pattern.Length)
        {
            char c = pattern[i];
            if (c == '\\' && i + 1 < pattern.Length)
            {
                char next = pattern[i + 1];
                if (next == 'Q')
                {
                    int close = pattern.IndexOf("\\E", i + 2, StringComparison.Ordinal);
                    int end = close < 0 ? pattern.Length : close + 2;
                    output.Append(pattern, i, end - i);
                    i = end;
                    continue;
                }
                string? form = ClassEscapeForm(next);
                if (form != null)
                {
                    output.Append(form);
                }
                else
                {
                    output.Append(pattern, i, 2);
                }
                i += 2;
            }
            else if (c == '[')
            {
                int end = BracketExpressionEnd(pattern, i);
                output.Append(pattern, i, end - i);
                i = end;
            }
            else
            {
                output.Append(c);
                i++;
            }
        }
        return output.ToString();
    }

    /// <summary>
    /// Returns the index just past the <c>]</c> that closes the bracket expression opening at
    /// <paramref name="start"/>, or the length of the pattern if none does.
    /// </summary>
    private static int BracketExpressionEnd(string pattern, int start)
    {
        int j = start + 1;
        if (j < pattern.Length && pattern[j] == '^')
        {
            j++;
        }
        if (j < pattern.Length && pattern[j] == ']')
        {
            j++;
        }
        while (j < pattern.Length)
        {
            char c = pattern[j];
            if (c == ']')
            {
                return j + 1;
            }
            if (c == '\\')
            {
                j += 2;
            }
            else if (c == '[' && j + 1 < pattern.Length && pattern[j + 1] == ':')
            {
                int close = pattern.IndexOf(":]", j + 2, StringComparison.Ordinal);
                j = close < 0 ? j + 1 : close + 2;
            }
            else
            {
                j++;
            }
        }
        return pattern.Length;
    }
}
