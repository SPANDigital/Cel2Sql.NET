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
/// <para>Quoted text, <c>\Q...\E</c>, is refused by <see cref="CheckUnsupportedConstructs"/>.
/// Every check after <see cref="CheckLength"/> and <see cref="CheckCompiles"/> reads the
/// pattern through <see cref="MaskLiterals"/>: a <c>(</c>, <c>)</c>, <c>|</c> or quantifier
/// inside a bracket expression or an escape is not syntax. Read as syntax it could
/// close a group early and hide a nested quantifier (<c>([)*a]+)+b</c> is <c>([...]+)+b</c>), or
/// be taken for a lookahead (<c>[(?=]x</c> is a set of three characters).</para>
/// </summary>
internal static class RegexGuard
{
    /// <summary>
    /// How a dialect's regex engine reads a <c>{</c> that does not open a well-formed counted
    /// repetition, <c>{n}</c>, <c>{n,}</c> or <c>{n,m}</c>: a <c>{</c> before text that is not a
    /// count, such as <c>{x}</c> or <c>{red,blue}</c>, or with no closing <c>}</c>.
    /// </summary>
    internal enum BraceMode
    {
        /// <summary>RE2's reading (DuckDB, BigQuery): such a brace is literal text.</summary>
        Literal,

        /// <summary>
        /// PostgreSQL's ARE reading: a <c>{</c> followed by a character other than a digit is
        /// literal text, and a <c>{</c> followed by a digit opens a bound, which must be well
        /// formed: <c>a{x}</c> matches <c>a{x}</c>, and <c>a{2,x}</c> does not compile.
        /// </summary>
        LiteralBeforeNonDigit,

        /// <summary>
        /// The reading of Java regular expressions (Spark, OpenSearch) and ICU (MySQL): every
        /// <c>{</c> opens a counted repetition, and one that is not well formed does not compile
        /// ("Illegal repetition").
        /// </summary>
        CountOnly,
    }

    /// <summary>Maximum allowed regex pattern length.</summary>
    internal const int MaxPatternLength = 500;

    /// <summary>Maximum allowed capture groups in a pattern.</summary>
    internal const int MaxGroups = 20;

    /// <summary>Maximum allowed nesting depth of parenthesized groups.</summary>
    internal const int MaxNestingDepth = 10;

    private static readonly Regex NestedQuantifiers = new("[*+][*+]", RegexOptions.Compiled);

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
    /// Rejects quoted text, lookahead, lookbehind, and named capture groups — constructs not
    /// supported by the target engine or read differently by the engines.
    /// <paramref name="engineLabel"/> names the engine in the detail message (e.g. "DuckDB
    /// regex", "PostgreSQL POSIX regex").
    ///
    /// <para>Quoted text, <c>\Q...\E</c>, empty or not, is refused anywhere, a bracket
    /// expression included: read as one character, an empty quote hid a quantifier on the group
    /// before it, so <c>(a+)\Q\E+b</c>, which is <c>(a+)+b</c>, passed. An escaped backslash,
    /// <c>\\Q</c>, is a backslash and then <c>Q</c>, and is not one.</para>
    /// </summary>
    internal static void CheckUnsupportedConstructs(string re2Pattern, string userMessage, string engineLabel)
    {
        if (HasQuotedText(re2Pattern))
        {
            throw ConversionException.Of(
                userMessage,
                "quoted text \\Q...\\E is not supported in " + engineLabel);
        }
        if (BackreferenceIn(re2Pattern) is { } digit)
        {
            throw ConversionException.Of(
                userMessage,
                "backreference \\" + digit + " is not supported in " + engineLabel);
        }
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
    /// The digit of the first backreference in the pattern, a backslash and a digit 1 to 9,
    /// anywhere, a bracket expression included; null if there is none. RE2 has no backreferences:
    /// a single digit after a backslash does not compile, and <c>\12</c> is an octal escape there,
    /// where PostgreSQL, ICU and Java read a backreference (conformance SPEC.md, "Regular
    /// expression safety", rule 6). An escaped backslash, <c>\\1</c>, is a backslash and then
    /// <c>1</c>.
    /// </summary>
    private static char? BackreferenceIn(string pattern)
    {
        for (int i = 0; i + 1 < pattern.Length; i++)
        {
            if (pattern[i] == '\\')
            {
                if (pattern[i + 1] is >= '1' and <= '9')
                {
                    return pattern[i + 1];
                }
                i++;
            }
        }
        return null;
    }

    /// <summary>
    /// Rejects a bracket expression that holds a <c>[</c> other than an escaped <c>\[</c> (a POSIX
    /// class such as <c>[:alpha:]</c> included), or the two characters <c>&amp;&amp;</c>. In RE2
    /// and PostgreSQL's ARE such a <c>[</c> is a member of the set and <c>&amp;&amp;</c> two
    /// members; ICU (MySQL) and Java (Spark, OpenSearch) read <c>[</c> as the start of a nested
    /// class and <c>&amp;&amp;</c> as intersection, so the set ends elsewhere or means something
    /// else (conformance SPEC.md, "Regular expression safety", rule 8). Called by those dialects
    /// only. The bracket expression is read as <see cref="MaskLiterals"/> reads it; one with no
    /// closing <c>]</c> runs to the end of the pattern.
    /// </summary>
    internal static void CheckBracketSets(string re2Pattern, string userMessage)
    {
        int n = re2Pattern.Length;
        int i = 0;
        while (i < n)
        {
            char ch = re2Pattern[i];
            if (ch == '\\')
            {
                i = SkipEscape(re2Pattern, i);
                continue;
            }
            if (ch != '[')
            {
                i++;
                continue;
            }
            int end = BracketEnd(re2Pattern, i);
            if (end < 0)
            {
                end = n;
            }
            int j = i + 1;
            if (j < end && re2Pattern[j] == '^')
            {
                j++;
            }
            if (j < end && re2Pattern[j] == ']')
            {
                j++;
            }
            while (j < end)
            {
                char c = re2Pattern[j];
                if (c == '\\')
                {
                    j = SkipEscape(re2Pattern, j);
                    continue;
                }
                if (c == '[')
                {
                    throw ConversionException.Of(
                        userMessage,
                        "a [ inside a bracket expression opens a nested class on this dialect; write a literal bracket as \\[");
                }
                if (c == '&' && j + 1 < n && re2Pattern[j + 1] == '&')
                {
                    throw ConversionException.Of(
                        userMessage,
                        "&& inside a bracket expression is an intersection on this dialect");
                }
                j++;
            }
            i = end + 1;
        }
    }

    /// <summary>
    /// Rejects a pattern that does not compile as RE2 (<see cref="Re2Syntax.Error"/>, a port of
    /// Go's <c>regexp/syntax</c>), whatever the dialect's engine (conformance SPEC.md, "Regular
    /// expression safety", rule 9). Every regex dialect runs it last.
    /// </summary>
    internal static void CheckRe2Syntax(string re2Pattern, string userMessage)
    {
        if (Re2Syntax.Error(re2Pattern) is { } error)
        {
            throw ConversionException.Of(
                userMessage,
                "pattern does not compile as RE2: " + error);
        }
    }

    /// <summary>Reports whether the pattern has a <c>\Q</c> escape anywhere.</summary>
    private static bool HasQuotedText(string pattern)
    {
        for (int i = 0; i + 1 < pattern.Length; i++)
        {
            if (pattern[i] == '\\')
            {
                if (pattern[i + 1] == 'Q')
                {
                    return true;
                }
                i++;
            }
        }
        return false;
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

    /// <summary>
    /// Detects quantified alternation (<c>(a|b)+</c>) that could cause ReDoS, also where the
    /// alternation is in a nested group (<c>(a|(?:aa))+</c>, <c>(x(a|aa))+</c>) or the repetition
    /// is counted without a fixed count (<c>(a|aa){2,}</c>, <c>(a|aa){2,5}</c>).
    /// </summary>
    internal static void CheckQuantifiedAlternation(string re2Pattern, string userMessage)
    {
        if (HasQuantifiedAlternation(MaskLiterals(re2Pattern)))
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
    /// Rejects an inline flag group that the engines read differently. Extended mode,
    /// <c>(?x)</c> alone or with other flags, makes Java and PostgreSQL ignore white space in
    /// the pattern, so <c>a{1, }</c> is <c>a{1,}</c> there and literal text in RE2, which does
    /// not have the flag. A flag group with white space in it, <c>(?x )</c>, <c>(?x :...)</c>,
    /// <c>(? i)</c> or <c>(?i x)</c>, is refused too: Java skips the space once <c>x</c> is on,
    /// so <c>(?x )(a+) +b</c> is <c>(a+)+b</c> there. The flag part of a group is every letter,
    /// <c>-</c> and white space after the <c>(?</c>, so an <c>x</c> or a space anywhere in it is
    /// refused whatever follows. A standalone flag group, such as <c>(?i)</c>, is allowed only at the
    /// start of the pattern: after an atom RE2 attaches a quantifier that follows the group to
    /// the atom, so <c>(a+)(?i)+b</c> is <c>(a+)+b</c>, and PostgreSQL, MySQL and Java reject
    /// the pattern. Flags other than <c>(?i)</c> (<c>(?m</c>, <c>(?s</c>, <c>(?-</c>) are
    /// refused anywhere. <paramref name="engineLabel"/> names the engine in the detail message.
    /// </summary>
    internal static void CheckInlineFlags(string re2Pattern, string userMessage, string engineLabel)
    {
        string pattern = MaskLiterals(re2Pattern);
        for (int i = 0; i + 1 < pattern.Length; i++)
        {
            if (pattern[i] != '(' || pattern[i + 1] != '?')
            {
                continue;
            }
            int j = i + 2;
            while (j < pattern.Length && (char.IsAsciiLetter(pattern[j]) || pattern[j] == '-' || IsRegexSpace(pattern[j])))
            {
                j++;
            }
            string flags = pattern.Substring(i + 2, j - i - 2);
            if (flags.Contains('x', StringComparison.Ordinal))
            {
                throw ConversionException.Of(
                    userMessage,
                    "extended mode (?x) is not supported in " + engineLabel);
            }
            if (flags.Any(IsRegexSpace))
            {
                throw ConversionException.Of(
                    userMessage,
                    "white space in an inline flag group is not supported in " + engineLabel);
            }
            if (j == i + 2 || j == pattern.Length || (pattern[j] != ')' && pattern[j] != ':'))
            {
                continue; // (?:, (?=, (?P<name>, ... or no flag group
            }
            if (flags.IndexOfAny(new[] { 'm', 's', '-' }) >= 0)
            {
                throw ConversionException.Of(
                    userMessage,
                    "inline flags other than (?i) are not supported in " + engineLabel);
            }
            if (pattern[j] == ')' && i > 0)
            {
                throw ConversionException.Of(
                    userMessage,
                    "an inline flag group such as (?i) is supported only at the start of the pattern in " + engineLabel);
            }
        }
    }

    /// <summary>The white space Java's extended mode skips.</summary>
    private static bool IsRegexSpace(char c) => c is ' ' or '\t' or '\n' or '\r' or '\f' or '\v';

    /// <summary>
    /// Rejects a <c>{</c> that does not open a well-formed counted repetition where the engines
    /// disagree on it or the dialect's engine rejects it. A well-formed count is <c>{n}</c>,
    /// <c>{n,}</c> or <c>{n,m}</c>, of ASCII digits with no spaces and no leading zero on a number
    /// of more than one digit (<see cref="CountedRepeatEnd"/>). A count with a space or such a
    /// leading zero, <c>{1, }</c> or <c>{01,2}</c>, is refused on every dialect: RE2 reads it as
    /// literal text, and PostgreSQL, MySQL and Java as a count or an error. Any other brace, such
    /// as <c>{x}</c>, <c>{red,blue}</c> or a <c>{</c> with no closing <c>}</c>, is literal text in
    /// RE2 and is refused where <paramref name="braces"/> says the engine rejects it. The pattern
    /// is read through <see cref="MaskLiterals"/>, so a brace in a bracket expression or after a
    /// backslash, <c>\{</c> or <c>\p{L}</c>, is not seen.
    /// </summary>
    internal static void CheckBraces(string re2Pattern, string userMessage, BraceMode braces)
    {
        string pattern = MaskLiterals(re2Pattern);
        for (int i = 0; i < pattern.Length; i++)
        {
            if (pattern[i] != '{' || CountedRepeatEnd(pattern, i) > 0)
            {
                continue;
            }
            if (AmbiguousCountAt(pattern, i) is { } text)
            {
                throw ConversionException.Of(
                    userMessage,
                    "repetition count " + text + " has a space or a leading zero, which regex engines read differently; write it as {n}, {n,} or {n,m}");
            }
            switch (braces)
            {
                case BraceMode.Literal:
                    break;
                case BraceMode.LiteralBeforeNonDigit:
                    if (i + 1 < pattern.Length && char.IsAsciiDigit(pattern[i + 1]))
                    {
                        throw ConversionException.Of(
                            userMessage,
                            "a { followed by a digit must open a repetition count {n}, {n,} or {n,m} on this dialect");
                    }
                    break;
                default:
                    throw ConversionException.Of(
                        userMessage,
                        "a { must open a repetition count {n}, {n,} or {n,m} on this dialect; write a literal brace as \\{");
            }
        }
    }

    /// <summary>
    /// Returns the brace opening at <c>pattern[i]</c> when it holds only digits, commas and white
    /// space, at least one digit, and a space or a number of more than one digit with a leading
    /// zero, such as <c>{01,2}</c>, <c>{1, }</c> or <c>{ 3}</c>; otherwise <c>null</c>.
    /// </summary>
    private static string? AmbiguousCountAt(string pattern, int i)
    {
        int end = pattern.IndexOf('}', i);
        if (end < 0)
        {
            return null;
        }
        bool digits = false, space = false, leadingZero = false;
        for (int k = i + 1; k < end; k++)
        {
            char c = pattern[k];
            if (char.IsAsciiDigit(c))
            {
                digits = true;
                if (c == '0' && !char.IsAsciiDigit(pattern[k - 1]) && k + 1 < end && char.IsAsciiDigit(pattern[k + 1]))
                {
                    leadingZero = true;
                }
            }
            else if (c is ' ' or '\t' or '\n' or '\r' or '\f' or '\v')
            {
                space = true;
            }
            else if (c != ',')
            {
                return null;
            }
        }
        return digits && (space || leadingZero) ? pattern.Substring(i, end - i + 1) : null;
    }

    /// <summary>
    /// Returns the pattern with each piece that matches one character, and holds no group,
    /// alternation or quantifier, replaced by the single character <c>x</c>: a bracket expression
    /// from <c>[</c> to the <c>]</c> that closes it, and an escape such as <c>\(</c> or <c>\d</c>
    /// (with its braces, for <c>\p{Greek}</c> and <c>\x{41}</c>).
    /// <see cref="CheckUnsupportedConstructs"/> refuses quoted text, <c>\Q...\E</c>, so <c>\Q</c>
    /// is one more escape here. In a bracket expression a <c>]</c> right after the <c>[</c> or after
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
                i = SkipEscape(pattern, i);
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
                        if (QuantifierAt(pattern, i + 1) && stackTop >= 0 && groupHasQuantifier[stackTop])
                        {
                            throw ConversionException.Of(
                                userMessage,
                                "regex contains catastrophic nested quantifiers that could cause ReDoS");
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
                    if (stackTop >= 0 && QuantifierAt(pattern, i))
                    {
                        groupHasQuantifier[stackTop] = true;
                    }
                    break;
            }
        }
    }

    /// <summary>
    /// Reports whether a group that holds an alternation, at its own level or in a group nested
    /// in it, repeats without bound: it is followed by <c>*</c>, <c>+</c> or a <c>{n,}</c> or
    /// <c>{n,m}</c> repetition. <c>(a|aa)+b</c>, <c>(a|(?:aa))+b</c> and <c>(x(a|aa))+b</c> each
    /// try every way of splitting a run of <c>a</c> among the alternatives. A <c>|</c> outside
    /// every group, as in <c>a|b+</c>, and an alternation in a group that is not repeated,
    /// <c>(?:a|b)c+</c>, are not refused; nor are <c>{n}</c> and <c>?</c>, which are bounded, and
    /// a brace that opens no counted repetition, <c>(a|b){red,blue}</c>, which RE2 reads as
    /// literal text (<see cref="CheckBraces"/> refuses it where the engine does not). The pattern is the one <see cref="MaskLiterals"/> returns, so a <c>|</c> in a bracket
    /// expression or after a backslash is no alternation.
    /// </summary>
    private static bool HasQuantifiedAlternation(string pattern)
    {
        bool[] hasAlternation = new bool[pattern.Length + 1]; // per open group: holds an alternation
        int top = -1;
        for (int i = 0; i < pattern.Length; i++)
        {
            switch (pattern[i])
            {
                case '\\':
                    i++;
                    break;
                case '(':
                    hasAlternation[++top] = false;
                    break;
                case '|':
                    if (top >= 0)
                    {
                        hasAlternation[top] = true;
                    }
                    break;
                case ')':
                    if (top < 0 || !hasAlternation[top--])
                    {
                        break;
                    }
                    if (UnboundedRepeatAt(pattern, i + 1))
                    {
                        return true;
                    }
                    if (top >= 0)
                    {
                        hasAlternation[top] = true;
                    }
                    break;
            }
        }
        return false;
    }

    /// <summary>
    /// Reports whether <c>pattern[i..]</c> opens with <c>*</c>, <c>+</c> or a counted repetition
    /// with a comma, <c>{n,}</c> or <c>{n,m}</c>.
    /// </summary>
    private static bool UnboundedRepeatAt(string pattern, int i)
    {
        if (i >= pattern.Length)
        {
            return false;
        }
        char ch = pattern[i];
        if (ch == '*' || ch == '+')
        {
            return true;
        }
        int end = CountedRepeatEnd(pattern, i);
        return end > 0 && pattern.IndexOf(',', i, end - i) >= 0;
    }

    /// <summary>
    /// Reports whether <c>pattern[i..]</c> opens with a quantifier: <c>*</c>, <c>+</c>,
    /// <c>?</c> or a counted repetition, <c>{n}</c>, <c>{n,}</c> or <c>{n,m}</c>.
    /// </summary>
    private static bool QuantifierAt(string pattern, int i)
    {
        if (i >= pattern.Length)
        {
            return false;
        }
        char ch = pattern[i];
        return ch == '*' || ch == '+' || ch == '?' || CountedRepeatEnd(pattern, i) > 0;
    }

    /// <summary>
    /// Returns the offset of the closing brace of the well-formed counted repetition,
    /// <c>{n}</c>, <c>{n,}</c> or <c>{n,m}</c>, opening at <c>pattern[i]</c>, or -1 if none opens
    /// there. Each number is ASCII digits with no leading zero unless it is 0.
    /// <see cref="CheckBraces"/> refuses, or lets through as literal text, every other brace.
    /// </summary>
    private static int CountedRepeatEnd(string pattern, int i)
    {
        if (i >= pattern.Length || pattern[i] != '{')
        {
            return -1;
        }
        int j = CountNumberEnd(pattern, i + 1);
        if (j < 0)
        {
            return -1;
        }
        if (j < pattern.Length && pattern[j] == ',')
        {
            j++;
            if (j < pattern.Length && char.IsAsciiDigit(pattern[j]))
            {
                j = CountNumberEnd(pattern, j);
                if (j < 0)
                {
                    return -1;
                }
            }
        }
        return j < pattern.Length && pattern[j] == '}' ? j : -1;
    }

    /// <summary>
    /// Returns the offset just past the number of a count that starts at <c>pattern[i]</c>, or
    /// -1 if there is none or it has a leading zero.
    /// </summary>
    private static int CountNumberEnd(string pattern, int i)
    {
        int j = i;
        while (j < pattern.Length && char.IsAsciiDigit(pattern[j]))
        {
            j++;
        }
        return j == i || (pattern[i] == '0' && j - i > 1) ? -1 : j;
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
