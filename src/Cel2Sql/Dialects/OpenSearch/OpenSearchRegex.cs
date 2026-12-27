namespace Cel2Sql.Dialects.OpenSearch;

/// <summary>
/// Validates RE2 patterns for OpenSearch SQL's <c>REGEXP</c> operator.
///
/// <para>The SQL plugin evaluates <c>REGEXP</c> with <c>java.util.regex.Pattern</c>, a superset
/// of the safe RE2 subset cel2sql accepts: <c>\d</c>, <c>\w</c>, <c>\s</c>, <c>\b</c>,
/// <c>(?:...)</c> and an inline <c>(?i)</c> all work unchanged, so the pattern passes through
/// as it is. As on Spark, the <c>(?i)</c> flag stays inline (the Java engine honours it), so
/// <see cref="RegexResult.CaseInsensitive"/> is always false; the flag is only stripped for
/// validation.</para>
///
/// <para>Ported from the Go <c>dialect/opensearch/regex.go</c> implementation. The
/// validation is shared with the other dialects through <see cref="RegexGuard"/> (ReDoS
/// protection, CWE-1333).</para>
/// </summary>
internal static class OpenSearchRegex
{
    private const string UserMessage = "Invalid pattern in expression";
    private const string EngineLabel = "OpenSearch regex";

    /// <exception cref="Cel2Sql.Errors.ConversionException">If the pattern is invalid or contains unsupported features.</exception>
    internal static RegexResult ConvertRe2ToOpenSearch(string re2Pattern)
    {
        string toValidate = re2Pattern.StartsWith("(?i)", StringComparison.Ordinal) ? re2Pattern.Substring(4) : re2Pattern;

        RegexGuard.CheckLength(toValidate, UserMessage);
        RegexGuard.CheckCompiles(toValidate, UserMessage);
        RegexGuard.CheckUnsupportedConstructs(toValidate, UserMessage, EngineLabel);
        RegexGuard.CheckBraces(toValidate, UserMessage, RegexGuard.BraceMode.CountOnly);
        // Rule 8: ICU and Java read [ and && in a bracket expression as a nested class and an
        // intersection.
        RegexGuard.CheckBracketSets(toValidate, UserMessage);
        RegexGuard.CheckCatastrophicQuantifiers(toValidate, UserMessage);
        RegexGuard.CheckGroupCount(toValidate, UserMessage);
        RegexGuard.CheckQuantifiedAlternation(toValidate, UserMessage);
        RegexGuard.CheckNestingDepth(toValidate, UserMessage);
        RegexGuard.CheckInlineFlags(toValidate, UserMessage, EngineLabel);

        // Rule 9 (conformance SPEC.md, "Regular expression safety"): the pattern compiles as RE2.
        RegexGuard.CheckRe2Syntax(re2Pattern, UserMessage);

        return new RegexResult(re2Pattern, false);
    }
}
