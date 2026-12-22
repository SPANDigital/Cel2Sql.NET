using System.Globalization;
using System.Text.RegularExpressions;
using Cel2Sql.Errors;

namespace Cel2Sql.Dialects;

/// <summary>
/// Shared RE2 regex validation primitives used by the dialect-specific regex
/// converters (<c>PostgresRegex</c>, <c>MySqlRegex</c>, <c>DuckDbRegex</c>,
/// <c>BigQueryRegex</c>, <c>SparkRegex</c>). Centralises the ReDoS-protection
/// limits, the compiled detector patterns, and the structural checks that were
/// previously duplicated verbatim across every dialect (CWE-1333).
///
/// <para>The checks are exposed as granular methods rather than a single
/// pipeline so each dialect can compose them in its own order, with its own
/// user-facing message and engine label, preserving the exact behaviour of the
/// Go/Java upstreams it is ported from.</para>
///
/// <para>Every check after <see cref="CheckLength"/> and <see cref="CheckCompiles"/> reads the
/// pattern through <see cref="MaskLiterals"/>: a <c>(</c>, <c>)</c>, <c>|</c> or quantifier
/// inside a bracket expression, an escape or quoted text is not syntax. Read as syntax it could
/// close a group early and hide a nested quantifier (<c>([)*a]+)+b</c> is <c>([...]+)+b</c>), or
/// be taken for a lookahead (<c>[(?=]x</c> is a set of three characters).</para>
/// </summary>
internal static class RegexGuard
{
    /// <summary>Maximum allowed regex pattern length.</summary>
    internal const int MaxPatternLength = 500;

    /// <summary>Maximum allowed capture groups in a pattern.</summary>
    internal const int MaxGroups = 20;

    /// <summary>Maximum allowed nesting depth of parenthesized groups.</summary>
    internal const int MaxNestingDepth = 10;

    private static readonly Regex NestedQuantifiers = new("[*+][*+]", RegexOptions.Compiled);
    private static readonly Regex QuantifiedAlternation = new(@"\([^)]*\|[^)]*\)[*+]", RegexOptions.Compiled);

    /// <summary>Rejects patterns longer than <see cref="MaxPatternLength"/> characters.</summary>
    internal static void CheckLength(string pattern, string userMessage)
    {
        if (pattern.Length > MaxPatternLength)
        {
            throw ConversionException.Of(
                userMessage,
                string.Format(CultureInfo.InvariantCulture,
                    "pattern length {0} exceeds limit of {1} characters",
                    pattern.Length, MaxPatternLength));
        }
    }

    /// <summary>Rejects patterns that do not compile as a .NET regex.</summary>
    internal static void CheckCompiles(string pattern, string userMessage)
    {
        try
        {
            _ = new Regex(pattern);
        }
        catch (ArgumentException e)
        {
            throw ConversionException.Of(
                userMessage,
                "regex pattern does not compile: " + e.Message);
        }
    }

    /// <summary>
    /// Rejects lookahead, lookbehind, and named capture groups — constructs not
    /// supported by the target engine. <paramref name="engineLabel"/> names the
    /// engine in the detail message (e.g. "DuckDB regex", "PostgreSQL POSIX regex").
    /// </summary>
    internal static void CheckUnsupportedConstructs(string re2Pattern, string userMessage, string engineLabel)
    {
        string pattern = MaskLiterals(re2Pattern);
        if (pattern.Contains("(?=", StringComparison.Ordinal) || pattern.Contains("(?!", StringComparison.Ordinal))
        {
            throw ConversionException.Of(
                userMessage,
                "lookahead assertions (?=...), (?!...) are not supported in " + engineLabel);
        }
        if (pattern.Contains("(?<=", StringComparison.Ordinal) || pattern.Contains("(?<!", StringComparison.Ordinal))
        {
            throw ConversionException.Of(
                userMessage,
                "lookbehind assertions (?<=...), (?<!...) are not supported in " + engineLabel);
        }
        if (pattern.Contains("(?P<", StringComparison.Ordinal))
        {
            throw ConversionException.Of(
                userMessage,
                "named capture groups (?P<name>...) are not supported in " + engineLabel);
        }
    }

    /// <summary>
    /// Detects catastrophic nested quantifiers — both the simple adjacent form
    /// (<c>a**</c>) and quantified groups that themselves contain quantifiers
    /// (<c>(a+)+</c>) — which can cause exponential backtracking (ReDoS).
    /// </summary>
    internal static void CheckCatastrophicQuantifiers(string re2Pattern, string userMessage)
    {
        string pattern = MaskLiterals(re2Pattern);
        if (NestedQuantifiers.IsMatch(pattern))
        {
            throw ConversionException.Of(
                userMessage,
                "regex contains catastrophic nested quantifiers that could cause ReDoS");
        }
        ValidateNoNestedQuantifiers(pattern, userMessage);
    }

    /// <summary>Rejects patterns with more than <see cref="MaxGroups"/> capture groups.</summary>
    internal static void CheckGroupCount(string re2Pattern, string userMessage)
    {
        int groupCount = CountUnescapedParens(MaskLiterals(re2Pattern));
        if (groupCount > MaxGroups)
        {
            throw ConversionException.Of(
                userMessage,
                string.Format(CultureInfo.InvariantCulture,
                    "regex contains {0} capture groups, exceeds limit of {1}",
                    groupCount, MaxGroups));
        }
    }

    /// <summary>Detects quantified alternation (<c>(a|b)+</c>) that could cause ReDoS.</summary>
    internal static void CheckQuantifiedAlternation(string re2Pattern, string userMessage)
    {
        if (QuantifiedAlternation.IsMatch(MaskLiterals(re2Pattern)))
        {
            throw ConversionException.Of(
                userMessage,
                "regex contains quantified alternation that could cause ReDoS");
        }
    }

    /// <summary>Rejects patterns nested deeper than <see cref="MaxNestingDepth"/>.</summary>
    internal static void CheckNestingDepth(string re2Pattern, string userMessage)
    {
        int maxDepth = ComputeMaxNestingDepth(MaskLiterals(re2Pattern));
        if (maxDepth > MaxNestingDepth)
        {
            throw ConversionException.Of(
                userMessage,
                string.Format(CultureInfo.InvariantCulture,
                    "nesting depth {0} exceeds limit of {1}", maxDepth, MaxNestingDepth));
        }
    }

    /// <summary>
    /// Rejects inline flags other than <c>(?i)</c> (i.e. <c>(?m</c>, <c>(?s</c>,
    /// <c>(?-</c>). <paramref name="engineLabel"/> names the engine in the detail message.
    /// </summary>
    internal static void CheckInlineFlags(string re2Pattern, string userMessage, string engineLabel)
    {
        string pattern = MaskLiterals(re2Pattern);
        if (pattern.Contains("(?m", StringComparison.Ordinal) || pattern.Contains("(?s", StringComparison.Ordinal) || pattern.Contains("(?-", StringComparison.Ordinal))
        {
            throw ConversionException.Of(
                userMessage,
                "inline flags other than (?i) are not supported in " + engineLabel);
        }
    }

    /// <summary>
    /// Returns the pattern with each piece that matches one character, and holds no group,
    /// alternation or quantifier, replaced by the single character <c>x</c>: a bracket expression
    /// from <c>[</c> to the <c>]</c> that closes it, an escape such as <c>\(</c> or <c>\d</c> (with
    /// its braces, for <c>\p{Greek}</c> and <c>\x{41}</c>), and quoted text from <c>\Q</c> to
    /// <c>\E</c> or the end. In a bracket expression a <c>]</c> right after the <c>[</c> or after
    /// <c>[^</c> is a member, and so are a class such as <c>[:alpha:]</c> and an escaped character.
    /// The result has the groups, alternations and quantifiers of the pattern and nothing else
    /// that the structural checks read as syntax. An unterminated bracket expression is left as it
    /// stands, from its <c>[</c> to the end, for the compile check to refuse.
    /// </summary>
    internal static string MaskLiterals(string pattern)
    {
        var output = new System.Text.StringBuilder(pattern.Length);
        int i = 0;
        while (i < pattern.Length)
        {
            char ch = pattern[i];
            if (ch == '\\')
            {
                if (i + 1 < pattern.Length && pattern[i + 1] == 'Q')
                {
                    int end = pattern.IndexOf("\\E", i + 2, StringComparison.Ordinal);
                    i = end < 0 ? pattern.Length : end + 2;
                }
                else
                {
                    i = SkipEscape(pattern, i);
                }
                output.Append('x');
            }
            else if (ch == '[')
            {
                int end = BracketEnd(pattern, i);
                if (end < 0)
                {
                    output.Append(pattern, i, pattern.Length - i);
                    return output.ToString();
                }
                output.Append('x');
                i = end + 1;
            }
            else
            {
                output.Append(ch);
                i++;
            }
        }
        return output.ToString();
    }

    /// <summary>
    /// Returns the offset just past the escape that begins with the backslash at
    /// <c>pattern[i]</c>, including a braced argument: <c>\p{Greek}</c>, <c>\x{41}</c>.
    /// </summary>
    private static int SkipEscape(string pattern, int i)
    {
        if (i + 2 < pattern.Length && pattern[i + 2] == '{' && "pPx".Contains(pattern[i + 1], StringComparison.Ordinal))
        {
            int end = pattern.IndexOf('}', i + 2);
            if (end >= 0)
            {
                return end + 1;
            }
        }
        return Math.Min(i + 2, pattern.Length);
    }

    /// <summary>
    /// Returns the offset of the <c>]</c> that closes the bracket expression opening at
    /// <c>pattern[start]</c>, or -1 if none does.
    /// </summary>
    private static int BracketEnd(string pattern, int start)
    {
        int i = start + 1;
        if (i < pattern.Length && pattern[i] == '^')
        {
            i++;
        }
        if (i < pattern.Length && pattern[i] == ']')
        {
            i++; // a ] first in the set is a member
        }
        while (i < pattern.Length)
        {
            char ch = pattern[i];
            if (ch == '\\')
            {
                i = SkipEscape(pattern, i);
            }
            else if (ch == ']')
            {
                return i;
            }
            else if (string.CompareOrdinal(pattern, i, "[:", 0, 2) == 0)
            {
                int end = pattern.IndexOf(":]", i + 2, StringComparison.Ordinal);
                i = end < 0 ? i + 1 : end + 2;
            }
            else
            {
                i++;
            }
        }
        return -1;
    }

    /// <summary>
    /// Validates that no quantified groups contain inner quantifiers (nested quantifiers).
    /// This detects patterns like <c>(a+)+</c> and <c>(?:a+)+</c> that can cause catastrophic
    /// backtracking. The <c>?</c> right after a group's <c>(</c> opens the group and is not a
    /// quantifier, so <c>(?:ab)+</c> is accepted.
    /// </summary>
    private static void ValidateNoNestedQuantifiers(string pattern, string userMessage)
    {
        int depth = 0;
        bool[] groupHasQuantifier = new bool[pattern.Length + 1]; // oversized but safe
        int stackTop = -1;

        for (int i = 0; i < pattern.Length; i++)
        {
            char ch = pattern[i];

            switch (ch)
            {
                case '\\':
                    // Skip the escaped character: \( opens no group, and \+ is no quantifier.
                    i++;
                    break;
                case '(':
                    depth++;
                    stackTop++;
                    groupHasQuantifier[stackTop] = false;
                    // The ? of (?: and of (?i) opens the group and quantifies nothing: (?:ab)+
                    // holds no quantifier (conformance SPEC.md, "Rewriting regular expressions").
                    if (i + 1 < pattern.Length && pattern[i + 1] == '?')
                    {
                        i++;
                    }
                    break;
                case ')':
                    if (depth > 0)
                    {
                        depth--;
                        if (i + 1 < pattern.Length)
                        {
                            char next = pattern[i + 1];
                            if (next == '*' || next == '+' || next == '?' || next == '{')
                            {
                                if (stackTop >= 0 && groupHasQuantifier[stackTop])
                                {
                                    throw ConversionException.Of(
                                        userMessage,
                                        "regex contains catastrophic nested quantifiers that could cause ReDoS");
                                }
                            }
                        }
                        if (stackTop > 0 && groupHasQuantifier[stackTop])
                        {
                            groupHasQuantifier[stackTop - 1] = true;
                        }
                        if (stackTop >= 0)
                        {
                            stackTop--;
                        }
                    }
                    break;
                case '*':
                case '+':
                case '?':
                case '{':
                    if (stackTop >= 0)
                    {
                        groupHasQuantifier[stackTop] = true;
                    }
                    break;
            }
        }
    }

    /// <summary>
    /// Counts the number of unescaped opening parentheses in the pattern.
    /// </summary>
    private static int CountUnescapedParens(string pattern)
    {
        int count = 0;
        for (int i = 0; i < pattern.Length; i++)
        {
            if (pattern[i] == '(' && (i == 0 || pattern[i - 1] != '\\'))
            {
                count++;
            }
        }
        return count;
    }

    /// <summary>
    /// Computes the maximum nesting depth of parenthesized groups in the pattern.
    /// </summary>
    private static int ComputeMaxNestingDepth(string pattern)
    {
        int maxDepth = 0;
        int currentDepth = 0;
        for (int i = 0; i < pattern.Length; i++)
        {
            char ch = pattern[i];
            if (ch == '(' && (i == 0 || pattern[i - 1] != '\\'))
            {
                currentDepth++;
                if (currentDepth > maxDepth)
                {
                    maxDepth = currentDepth;
                }
            }
            else if (ch == ')' && (i == 0 || pattern[i - 1] != '\\'))
            {
                currentDepth--;
            }
        }
        return maxDepth;
    }
}
