using System.Text;
using Cel2Sql.Errors;

namespace Cel2Sql.Dialects.OpenSearch;

/// <summary>
/// OpenSearch SQL dialect implementation.
///
/// <para>OpenSearch SQL is the query language of the OpenSearch SQL plugin
/// (<c>POST _plugins/_sql</c>). Its grammar is MySQL-flavoured, but it is a search engine, not
/// a relational database: there are no array values, no JSON functions, no array-building
/// subqueries and no user-managed indexes. Object fields are addressed by dot path
/// (<c>a.b.c</c>).</para>
///
/// <para>The SQL written is what the plugin's current engine runs, by the rules of the
/// conformance suite's SPEC.md, "OpenSearch" (settled on OpenSearch 3.5.0): no
/// <c>IS TRUE</c>/<c>IS FALSE</c>, <c>nested(path, condition)</c> or PartiQL <c>EXISTS</c>,
/// which run on the legacy engine only; negation pushed down to the leaves, since <c>NOT</c> is
/// a <c>must_not</c> query (<see cref="PushesNegationDown"/>); <c>exists()</c> as a predicate on
/// the multi-valued field (<see cref="ExistsAsFieldPredicate"/>); <c>REGEXP</c> patterns wrapped
/// to match any part of the string; <c>LOCATE</c> in place of <c>LIKE</c>, which ignores case.</para>
///
/// <para>Features OpenSearch SQL cannot express (bytes literals, <c>split()</c>/<c>join()</c>,
/// list indexing and length, <c>format()</c>, <c>all()</c>, <c>exists_one()</c>,
/// <c>map()</c>, <c>filter()</c>, membership in a multi-valued field, time zones,
/// <c>has()</c> on a JSON or map key, the length of a string) throw a
/// <see cref="ConversionException"/> whose user message is
/// <see cref="ErrorMessages.UnsupportedDialectFeature"/>.</para>
///
/// <para>Ported from the Go <c>dialect/opensearch/dialect.go</c> implementation. It
/// implements <see cref="IIndexAdvisor"/> only to return no recommendations, as Spark does:
/// OpenSearch indexes every mapped field itself.</para>
/// </summary>
public sealed class OpenSearchDialect : DialectBase, IIndexAdvisor
{
    public OpenSearchDialect()
    {
    }

    /// <summary>
    /// False: a loop element compared with a value fails with <c>unsupported-dialect-feature</c>
    /// (conformance SPEC.md, "Loop elements compared with a value").
    /// </summary>
    public override bool SupportsJsonElementComparison => false;

    public override DialectName Name => DialectName.OpenSearch;

    private static ConversionException Unsupported(string feature) =>
        ConversionException.Of(
            ErrorMessages.UnsupportedDialectFeature,
            "unsupported dialect feature: " + feature + " (OpenSearch SQL)");

    // --- Literals ---

    public override void WriteStringLiteral(StringBuilder w, string value)
    {
        w.Append('\'').Append(EscapeStringLiteral(value)).Append('\'');
    }

    /// <summary>
    /// Escapes a value for use inside a single-quoted OpenSearch SQL string literal.
    /// OpenSearch SQL treats a backslash inside a quoted string as an escape character when it
    /// is followed by a quote or another backslash. A value ending in a backslash would
    /// otherwise swallow the quote that follows it and let the rest of the value run on as
    /// SQL, so backslashes are doubled before the quote itself is escaped.
    /// </summary>
    internal static string EscapeStringLiteral(string value)
    {
        return value.Replace("\\", "\\\\").Replace("'", "''");
    }

    /// <summary>Throws: OpenSearch SQL has no binary literal syntax.</summary>
    public override void WriteBytesLiteral(StringBuilder w, byte[] value)
    {
        throw Unsupported("bytes literal");
    }

    /// <summary>
    /// Writes a positional parameter (<c>?</c>), bound through the request's
    /// <c>"parameters"</c> array or a JDBC prepared statement.
    /// </summary>
    public override void WriteParamPlaceholder(StringBuilder w, int paramIndex)
    {
        w.Append('?');
    }

    // --- Operators ---

    /// <summary>Writes string concatenation with the two-argument <c>CONCAT()</c>.</summary>
    public override void WriteStringConcat(StringBuilder w, SqlWriter writeLhs, SqlWriter writeRhs)
    {
        w.Append("CONCAT(");
        writeLhs();
        w.Append(", ");
        writeRhs();
        w.Append(')');
    }

    /// <summary>Throws: OpenSearch has no array values to concatenate.</summary>
    public override void WriteListConcat(StringBuilder w, SqlWriter writeLhs, SqlWriter writeRhs)
    {
        throw Unsupported("list concatenation");
    }

    /// <summary>Matches any character, a line break included: <c>.</c> does not.</summary>
    private const string Any = "[\\s\\S]*";

    /// <summary>
    /// Writes <c>(target REGEXP '[\s\S]*(?:pattern)[\s\S]*') = 1</c>. The plugin's
    /// <c>REGEXP</c> returns an integer, not a boolean, so a bare <c>REGEXP</c> in <c>WHERE</c>
    /// fails with "wrong result type instead of boolean"; the comparison makes it a predicate.
    /// <c>REGEXP</c> is Java's <c>Pattern.matches</c>, which matches the whole string, where CEL's
    /// <c>matches()</c> matches any part of it, so the pattern is wrapped; the group keeps an
    /// alternation inside it, and <c>^</c> and <c>$</c> keep their meaning. The pattern keeps any
    /// inline <c>(?i)</c> flag, which the Java regex engine honours, so
    /// <paramref name="caseInsensitive"/> (always false from <see cref="ConvertRegex"/>) is
    /// ignored.
    /// </summary>
    public override void WriteRegexMatch(StringBuilder w, SqlWriter writeTarget, string pattern, bool caseInsensitive)
    {
        WriteLiteralRegexMatch(w, writeTarget, pattern, negated: false);
    }

    /// <summary>Writes <see cref="WriteRegexMatch"/> with <c>!= 1</c>: a missing field is not selected.</summary>
    public override void WriteNegatedRegexMatch(StringBuilder w, SqlWriter writeTarget, string pattern, bool caseInsensitive)
    {
        WriteLiteralRegexMatch(w, writeTarget, pattern, negated: true);
    }

    private void WriteLiteralRegexMatch(StringBuilder w, SqlWriter writeTarget, string pattern, bool negated)
    {
        w.Append('(');
        writeTarget();
        w.Append(" REGEXP ");
        WriteStringLiteral(w, Any + "(?:" + pattern + ")" + Any);
        w.Append(negated ? ") != 1" : ") = 1");
    }

    /// <summary>
    /// Writes <c>(target REGEXP CONCAT('[\s\S]*(?:', pattern, ')[\s\S]*')) = 1</c> for a
    /// pattern that is not a literal, wrapped as <see cref="WriteRegexMatch"/> wraps a literal.
    /// </summary>
    public override void WriteRegexMatchDynamic(StringBuilder w, SqlWriter writeTarget, SqlWriter writePattern)
    {
        WriteColumnRegexMatch(w, writeTarget, writePattern, negated: false);
    }

    /// <summary>Writes <see cref="WriteRegexMatchDynamic"/> with <c>!= 1</c>.</summary>
    public override void WriteNegatedRegexMatchDynamic(StringBuilder w, SqlWriter writeTarget, SqlWriter writePattern)
    {
        WriteColumnRegexMatch(w, writeTarget, writePattern, negated: true);
    }

    private void WriteColumnRegexMatch(StringBuilder w, SqlWriter writeTarget, SqlWriter writePattern, bool negated)
    {
        w.Append('(');
        writeTarget();
        w.Append(" REGEXP CONCAT(");
        WriteStringLiteral(w, Any + "(?:");
        w.Append(", ");
        writePattern();
        w.Append(", ");
        WriteStringLiteral(w, ")" + Any);
        w.Append(negated ? ")) != 1" : ")) = 1");
    }

    /// <summary>
    /// Writes <c>field = true</c>. The SQL plugin silently ignores a bare boolean column used
    /// as a predicate (every document matches) and rejects <c>NOT column</c>, so the comparison
    /// is always spelled out.
    /// </summary>
    public override void WriteBooleanFieldPredicate(StringBuilder w, SqlWriter writeField)
    {
        writeField();
        w.Append(" = true");
    }

    /// <summary>
    /// Writes <c>x = true</c>, <c>x = false</c>, <c>NOT x = true</c> or <c>NOT x = false</c>.
    /// <c>IS TRUE</c>, <c>IS NOT TRUE</c> and <c>IS FALSE</c> run on the legacy engine only.
    /// <c>NOT x = true</c> is a <c>must_not</c> query, which, like <c>IS NOT TRUE</c>, selects a
    /// document whose <c>x</c> is NULL or missing.
    /// </summary>
    public override void WriteBoolComparison(StringBuilder w, SqlWriter writeExpr, bool value, bool isNot)
    {
        if (isNot)
        {
            w.Append("NOT ");
        }
        writeExpr();
        w.Append(value ? " = true" : " = false");
    }

    /// <summary>
    /// True: <c>NOT c</c> is a <c>must_not</c> query, which selects every document that
    /// <c>c</c> does not match, one whose field is missing or null included.
    /// </summary>
    public override bool PushesNegationDown => true;

    /// <summary>
    /// Writes <c>1 = 1</c> or <c>1 = 0</c>: the SQL plugin drops a boolean literal that is a
    /// condition, so that <c>WHERE false</c> selects every document, <c>age &gt; 40 AND FALSE</c>
    /// what <c>age &gt; 40</c> does, and <c>FALSE OR c</c> runs on the legacy engine, which fails;
    /// a comparison of two constants is planned as any other (conformance SPEC.md,
    /// "OpenSearch", "Constant conditions").
    /// </summary>
    public override void WriteConstantCondition(StringBuilder w, bool value)
    {
        w.Append(value ? "1 = 1" : "1 = 0");
    }

    /// <summary>
    /// Writes nothing: the OpenSearch SQL grammar has no <c>ESCAPE</c> clause. <c>LIKE</c>
    /// patterns are translated to wildcard queries, which treat a backslash-prefixed <c>%</c>
    /// or <c>_</c> literally.
    /// </summary>
    public override void WriteLikeEscape(StringBuilder w)
    {
    }

    /// <summary>
    /// Writes <c>elem IN (v1, v2, ...)</c>.
    ///
    /// <para>OpenSearch has no array values, so the only list a membership test can be written
    /// against is a literal one, which <see cref="WriteArrayLiteralOpen"/> and
    /// <see cref="WriteArrayLiteralClose"/> render as a parenthesised value list. Anything else
    /// (a list variable, a nested field, a concatenation of two literals) has no OpenSearch SQL
    /// equivalent, so the array operand is checked after it is written and rejected when it is
    /// not a single parenthesised group.</para>
    /// </summary>
    public override void WriteArrayMembership(StringBuilder w, SqlWriter writeElem, SqlWriter writeArray)
    {
        writeElem();
        w.Append(" IN ");
        int start = w.Length;
        writeArray();
        if (!IsSingleParenGroup(w.ToString(start, w.Length - start)))
        {
            throw Unsupported("membership test against a non-literal list");
        }
    }

    /// <summary>
    /// Whether <paramref name="s"/> is exactly one parenthesised group, ignoring parentheses
    /// inside single-quoted string literals.
    /// </summary>
    internal static bool IsSingleParenGroup(string s)
    {
        if (s.Length < 2 || s[0] != '(' || s[^1] != ')')
        {
            return false;
        }
        int depth = 0;
        bool inString = false;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (inString)
            {
                if (c == '\'')
                {
                    // A doubled quote is an escaped quote inside the literal.
                    if (i + 1 < s.Length && s[i + 1] == '\'')
                    {
                        i++;
                        continue;
                    }
                    inString = false;
                }
                continue;
            }
            switch (c)
            {
                case '\'':
                    inString = true;
                    break;
                case '(':
                    depth++;
                    break;
                case ')':
                    depth--;
                    if (depth == 0 && i != s.Length - 1)
                    {
                        // The opening group closed before the end: "(1) || (2, 3)".
                        return false;
                    }
                    break;
            }
        }
        return depth == 0 && !inString;
    }

    // --- Type Casting ---

    /// <summary>
    /// Writes <c>(v)</c>: object sub-fields are typed by the index mapping, so a JSON number
    /// needs no coercion (Go's empty <c>WriteCastToNumeric</c>).
    /// </summary>
    public override void WriteJsonNumber(StringBuilder w, SqlWriter writeValue)
    {
        w.Append('(');
        writeValue();
        w.Append(')');
    }

    /// <summary><see cref="WriteJsonNumber"/>: a <c>map&lt;string,int&gt;</c> value is a <c>long</c> already (SPEC.md, "JSON numbers").</summary>
    public override void WriteJsonInt(StringBuilder w, SqlWriter writeValue, bool unsigned) =>
        WriteJsonNumber(w, writeValue);

    /// <summary>False: <see cref="WriteJsonInt"/> keeps the parentheses of <c>(x.k)</c>, <c>((x.k)) / 2</c>.</summary>
    public override bool JsonIntIsOneTerm => false;

    /// <summary>
    /// <c>%</c>, which has the sign of the dividend, where <c>MOD(-10, 7)</c> is 4 (SPEC.md,
    /// "Integer division").
    /// </summary>
    public override string? ModuloOperator => "%";

    public override void WriteTypeName(StringBuilder w, string celTypeName)
    {
        switch (celTypeName)
        {
            case "bool":
                w.Append("BOOLEAN");
                break;
            case "double":
                w.Append("DOUBLE");
                break;
            case "int":
            case "uint":
                w.Append("LONG");
                break;
            case "string":
                w.Append("STRING");
                break;
            default:
                w.Append(celTypeName.ToUpperInvariant());
                break;
        }
    }

    /// <summary>Writes <c>CAST(UNIX_TIMESTAMP(expr) AS LONG)</c>; the plugin's unix_timestamp returns a double.</summary>
    public override void WriteEpochExtract(StringBuilder w, SqlWriter writeExpr)
    {
        w.Append("CAST(UNIX_TIMESTAMP(");
        writeExpr();
        w.Append(") AS LONG)");
    }

    /// <summary><c>FROM_UNIXTIME(n)</c> (conformance SPEC.md, "Timestamps from numbers").</summary>
    public override void WriteTimestampFromSeconds(StringBuilder w, SqlWriter writeSeconds) =>
        WriteFunctionOf(w, "FROM_UNIXTIME", writeSeconds);

    public override void WriteTimestampCast(StringBuilder w, SqlWriter writeExpr)
    {
        w.Append("CAST(");
        writeExpr();
        w.Append(" AS TIMESTAMP)");
    }

    // --- Arrays ---

    /// <summary>Opens a parenthesised value list, the only list form OpenSearch SQL has (the right-hand side of IN).</summary>
    public override void WriteArrayLiteralOpen(StringBuilder w)
    {
        w.Append('(');
    }

    public override void WriteArrayLiteralClose(StringBuilder w)
    {
        w.Append(')');
    }

    /// <summary>Throws: OpenSearch SQL has no array length function.</summary>
    public override void WriteArrayLength(StringBuilder w, int dimension, SqlWriter writeExpr)
    {
        throw Unsupported("array length");
    }

    /// <summary>Throws: OpenSearch SQL has no array indexing.</summary>
    public override void WriteListIndex(StringBuilder w, SqlWriter writeArray, SqlWriter writeIndex)
    {
        throw Unsupported("list indexing");
    }

    /// <summary>Throws: OpenSearch SQL has no array indexing.</summary>
    public override void WriteListIndexConst(StringBuilder w, SqlWriter writeArray, long index)
    {
        throw Unsupported("list indexing");
    }

    /// <summary>Writes <c>(NULL)</c>: <c>x IN (NULL)</c> is never true, which matches membership in an empty list.</summary>
    public override void WriteEmptyTypedArray(StringBuilder w, string typeName)
    {
        w.Append("(NULL)");
    }

    // --- JSON ---

    /// <summary>
    /// Writes <c>base.field</c>: object and flat_object sub-fields are addressed by dot path in
    /// OpenSearch SQL, whether or not the access is the final step of the path.
    /// </summary>
    public override void WriteJsonFieldAccess(StringBuilder w, SqlWriter writeBase, string fieldName, bool isFinal)
    {
        ValidateFieldName(fieldName);
        writeBase();
        w.Append('.').Append(fieldName);
    }

    /// <summary>
    /// False: OpenSearch does not index a JSON null, so a key whose value is null cannot be told
    /// from a missing key, where CEL's <c>has()</c> is true of it.
    /// </summary>
    public override bool SupportsJsonKeyPresence => false;

    /// <summary>Throws; see <see cref="SupportsJsonKeyPresence"/>.</summary>
    public override void WriteJsonExistence(StringBuilder w, bool isJsonb, string fieldName, SqlWriter writeBase)
    {
        throw Unsupported("has() on a field of a JSON or map value");
    }

    /// <summary>
    /// Writes the nested field itself: the comprehension source for a nested field is
    /// <c>parent.field AS alias</c>, the PartiQL form the plugin rewrites to a nested query.
    /// </summary>
    public override void WriteJsonArrayElements(StringBuilder w, bool isJsonb, bool asText, SqlWriter writeExpr)
    {
        writeExpr();
    }

    /// <summary>Throws: OpenSearch SQL has no array length function.</summary>
    public override void WriteJsonArrayLength(StringBuilder w, bool isJsonb, SqlWriter writeExpr)
    {
        throw Unsupported("array length");
    }

    /// <summary>Throws; see <see cref="SupportsJsonKeyPresence"/>.</summary>
    public override void WriteJsonExtractPath(StringBuilder w, IReadOnlyList<string> pathSegments, SqlWriter writeRoot)
    {
        throw Unsupported("has() on a field of a JSON or map value");
    }

    /// <summary>
    /// Throws. A multi-valued OpenSearch field is not an array to the SQL plugin: expressions
    /// over it only see the first value, so <c>elem IN field</c> cannot be expressed faithfully.
    /// </summary>
    public override void WriteJsonArrayMembership(StringBuilder w, string jsonFunc, SqlWriter writeElem, SqlWriter writeArray)
    {
        throw Unsupported("membership test on a multi-value field");
    }

    /// <summary>Throws, for the same reason as <see cref="WriteJsonArrayMembership"/>.</summary>
    public override void WriteNestedJsonArrayMembership(StringBuilder w, SqlWriter writeElem, SqlWriter writeArray)
    {
        throw Unsupported("membership test on a multi-value field");
    }

    // --- Timestamps ---

    /// <summary>
    /// OpenSearch forms of the SQL date and time functions: <c>DATE(s)</c>,
    /// <c>CAST(s AS TIME)</c>, <c>CAST(s AS TIMESTAMP)</c> and <c>CURRENT_DATE()</c>. Time
    /// zones are not supported, and neither are <c>date(y, m, d)</c> and
    /// <c>datetime(date, time)</c>.
    /// </summary>
    public override void WriteSqlDateTimeFunction(StringBuilder w, SqlDateTimeFunction function, IReadOnlyList<SqlWriter> args)
    {
        switch (function)
        {
            case SqlDateTimeFunction.DateFromParts:
            case SqlDateTimeFunction.DateTimeFromDateAndTime:
            case SqlDateTimeFunction.CurrentDateTime:
            case SqlDateTimeFunction.TimestampFromDateTime:
                throw UnsupportedDateTimeFunction(function);
            case SqlDateTimeFunction.CurrentDate:
                w.Append("CURRENT_DATE()");
                break;
            default:
                base.WriteSqlDateTimeFunction(w, function, args);
                break;
        }
    }

    /// <summary>
    /// False: the SQL plugin has no <c>+</c> or <c>-</c> between a date or time and an
    /// interval (conformance SPEC.md, "OpenSearch", "Arithmetic and time"), so it is written
    /// <c>DATE_ADD(x, INTERVAL n UNIT)</c>, as a timestamp and a duration are.
    /// </summary>
    public override bool DateIntervalArithmeticIsInfix => false;

    /// <summary>False: an interval of microseconds compares wrongly, and there is no <c>-</c> of two timestamps (3.5.0).</summary>
    public override bool HasIntervalValues => false;

    /// <summary>
    /// <c>DATE_ADD(x, i)</c> or <c>DATE_SUB(x, i)</c>; for a time
    /// <c>CAST(DATE_ADD(x, i) AS TIME)</c>, since <c>DATE_ADD</c> of a <c>TIME</c> is a
    /// <c>TIMESTAMP</c> on the current day, which equals no <c>TIME</c> (conformance SPEC.md,
    /// "Intervals", Times).
    /// </summary>
    public override void WriteDateIntervalArithmetic(StringBuilder w, string op, string dateType, SqlWriter writeDate, SqlWriter writeInterval)
    {
        if (dateType != Cel.SqlTypes.TimeName)
        {
            WriteTimestampArithmetic(w, op, writeDate, writeInterval);
            return;
        }
        w.Append("CAST(");
        WriteTimestampArithmetic(w, op, writeDate, writeInterval);
        w.Append(" AS TIME)");
    }

    /// <summary>
    /// Writes <c>INTERVAL n UNIT</c>. OpenSearch has no MILLISECOND unit, so millisecond
    /// durations are written in microseconds.
    /// </summary>
    public override void WriteDuration(StringBuilder w, long value, string unit)
    {
        if (unit == "MILLISECOND")
        {
            value *= 1000;
            unit = "MICROSECOND";
        }
        w.Append("INTERVAL ").Append(value).Append(' ').Append(unit);
    }

    /// <summary><c>DAYOFWEEK(x) - 1</c> has an operator at its top level; every other form is one term.</summary>
    public override bool ExtractHasTopLevelOperator(string part) => part == "DOW";

    /// <summary>
    /// Writes a date-part extraction. DOW: OpenSearch's <c>DAYOFWEEK</c> is MySQL's
    /// (1 = Sunday ... 7 = Saturday), so <c>DAYOFWEEK(x) - 1</c>. DOY and MILLISECOND have no
    /// <c>EXTRACT</c> part and use functions instead. A time zone is rejected: the grammar has
    /// no <c>AT TIME ZONE</c>.
    /// </summary>
    public override void WriteExtract(StringBuilder w, string part, SqlWriter writeExpr, SqlWriter writeTz)
    {
        if (writeTz != null)
        {
            throw Unsupported("time zone conversion in date extraction");
        }
        switch (part)
        {
            case "DOW":
                w.Append("DAYOFWEEK(");
                writeExpr();
                w.Append(") - 1");
                break;
            case "DOY":
                w.Append("DAYOFYEAR(");
                writeExpr();
                w.Append(')');
                break;
            case "MILLISECOND":
                w.Append("FLOOR(MICROSECOND(");
                writeExpr();
                w.Append(") / 1000)");
                break;
            default:
                w.Append("EXTRACT(").Append(part).Append(" FROM ");
                writeExpr();
                w.Append(')');
                break;
        }
    }

    /// <summary>Writes <c>DATE_ADD(ts, interval)</c> or <c>DATE_SUB(ts, interval)</c>.</summary>
    public override void WriteTimestampArithmetic(StringBuilder w, string op, SqlWriter writeTs, SqlWriter writeDur)
    {
        switch (op)
        {
            case "+":
                w.Append("DATE_ADD(");
                break;
            case "-":
                w.Append("DATE_SUB(");
                break;
            default:
                throw Unsupported("timestamp arithmetic operator " + op);
        }
        writeTs();
        w.Append(", ");
        writeDur();
        w.Append(')');
    }

    // --- String Functions ---

    /// <summary>Writes <c>LOCATE(needle, haystack) &gt; 0</c>.</summary>
    public override void WriteContains(StringBuilder w, SqlWriter writeHaystack, SqlWriter writeNeedle)
    {
        WriteLocate(w, writeNeedle, writeHaystack, ") > 0");
    }

    /// <summary>
    /// Writes <c>LOCATE(needle, haystack) &lt;= 0</c>, the inverse comparison: <c>LOCATE</c> of a
    /// missing field is NULL, which no comparison selects.
    /// </summary>
    public override void WriteNegatedContains(StringBuilder w, SqlWriter writeHaystack, SqlWriter writeNeedle)
    {
        WriteLocate(w, writeNeedle, writeHaystack, ") <= 0");
    }

    /// <summary>False: <c>LIKE</c> ignores case, on a <c>keyword</c> too.</summary>
    public override bool AffixMatchUsesLike => false;

    /// <summary>
    /// Writes <c>LOCATE(prefix, target) = 1</c> (<c>!= 1</c> negated). <c>LOCATE</c> compares
    /// exactly and takes its argument as it is, so <c>%</c>, <c>_</c> and <c>\</c> need only the
    /// escaping of a string literal.
    /// </summary>
    public override void WriteStartsWith(StringBuilder w, SqlWriter writeTarget, SqlWriter writePrefix, bool negated)
    {
        WriteLocate(w, writePrefix, writeTarget, negated ? ") != 1" : ") = 1");
    }

    /// <summary>
    /// Writes <c>LOCATE(REVERSE(suffix), REVERSE(target)) = 1</c> (<c>!= 1</c> negated): the
    /// suffix is a prefix of the reversed string. <c>REVERSE</c> counts characters.
    /// </summary>
    public override void WriteEndsWith(StringBuilder w, SqlWriter writeTarget, SqlWriter writeSuffix, bool negated)
    {
        WriteLocate(w, () => WriteReverse(w, writeSuffix), () => WriteReverse(w, writeTarget),
            negated ? ") != 1" : ") = 1");
    }

    private static void WriteLocate(StringBuilder w, SqlWriter writeNeedle, SqlWriter writeHaystack, string rest)
    {
        w.Append("LOCATE(");
        writeNeedle();
        w.Append(", ");
        writeHaystack();
        w.Append(rest);
    }

    /// <summary>
    /// Throws: <c>LENGTH</c> counts bytes, and there is no <c>CHAR_LENGTH</c> or
    /// <c>CHARACTER_LENGTH</c> ("unsupported method: CHAR_LENGTH"). So <c>size()</c> of a
    /// string fails, and so does <c>lastIndexOf()</c>, which needs the length of the string.
    /// </summary>
    public override void WriteStringLength(StringBuilder w, SqlWriter writeExpr)
    {
        throw Unsupported("the length of a string (LENGTH counts bytes)");
    }

    /// <summary>
    /// Writes an integer literal as it is and anything else as <c>CAST(x AS INT)</c>, which
    /// keeps a subtracted start in one piece (<paramref name="grouped"/> needs no parentheses):
    /// <c>SUBSTRING</c> takes <c>INTEGER</c> positions, and a CEL int is a <c>LONG</c>
    /// ("substring function expected {[STRING,INTEGER],[STRING,INTEGER,INTEGER]}, but got
    /// [STRING,LONG]").
    /// </summary>
    public override void WriteSubstringIntArg(StringBuilder w, SqlWriter writeExpr, bool grouped)
    {
        int start = w.Length;
        writeExpr();
        string value = w.ToString(start, w.Length - start);
        if (IntegerLiteral.IsMatch(value))
        {
            return;
        }
        w.Length = start;
        w.Append("CAST(").Append(value).Append(" AS INT)");
    }

    private static readonly System.Text.RegularExpressions.Regex IntegerLiteral =
        new("^-?[0-9]+$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// True: the branches of a <c>CASE</c> must have one type ("All result types of CASE clause
    /// must be the same, but found [LONG, INTEGER]").
    /// </summary>
    public override bool CastsIndexOfOffsetSum => true;

    /// <summary>
    /// True: the branches of a <c>CASE</c> must have one type, and an int column is a
    /// <c>LONG</c>, an integer literal an <c>INTEGER</c> (conformance SPEC.md, "Conditionals").
    /// </summary>
    public override bool UniformCaseTypes => true;

    /// <summary>
    /// Writes <c>0 - x</c>: a unary minus of anything but a number literal does not parse ("err
    /// find condition class com.alibaba.druid.sql.ast.expr.SQLUnaryExpr").
    /// </summary>
    public override void WriteUnaryMinus(StringBuilder w, SqlWriter writeOperand)
    {
        w.Append("0 - ");
        writeOperand();
    }

    /// <summary>True: <c>0 - x</c> is two terms.</summary>
    public override bool IsCompoundUnaryMinus => true;

    /// <summary>Throws: OpenSearch SQL has no array values to split into.</summary>
    public override void WriteSplit(StringBuilder w, SqlWriter writeStr, SqlWriter writeDelim)
    {
        throw Unsupported("string split");
    }

    /// <summary>Throws: OpenSearch SQL has no array values to split into.</summary>
    public override void WriteSplitWithLimit(StringBuilder w, SqlWriter writeStr, SqlWriter writeDelim, long limit)
    {
        throw Unsupported("string split");
    }

    /// <summary>Throws: OpenSearch SQL has no array values to join.</summary>
    public override void WriteJoin(StringBuilder w, SqlWriter writeArray, SqlWriter writeDelim)
    {
        throw Unsupported("array join");
    }

    /// <summary>Throws: OpenSearch SQL has no printf-style formatting function.</summary>
    public override void WriteFormat(StringBuilder w, string formatSpec, IReadOnlyList<SqlWriter> writeArgs)
    {
        throw Unsupported("format()");
    }

    // --- Comprehensions ---

    /// <summary>
    /// True: <c>EXISTS (SELECT * FROM parent.field AS x WHERE ...)</c> runs on the legacy
    /// engine only, which rejects it over a multi-valued field, and the plugin has no
    /// <c>FROM</c> over a literal list. A comparison of a multi-valued field with a constant
    /// matches a document if any value matches, which is what <c>exists()</c> means.
    /// </summary>
    public override bool ExistsAsFieldPredicate => true;

    /// <summary>
    /// Writes <c>nested(list.field, list)</c>. The second argument names the nested field;
    /// without it the plugin takes the parent of the field to be the nested field, which fails
    /// for a field more than one step down.
    /// </summary>
    public override void WriteNestedField(StringBuilder w, SqlWriter writeField, SqlWriter writeList)
    {
        w.Append("nested(");
        writeField();
        w.Append(", ");
        writeList();
        w.Append(')');
    }

    /// <summary>Unreachable: <see cref="ExistsAsFieldPredicate"/> is true.</summary>
    public override void WriteComprehensionExists(StringBuilder w, SqlWriter writeBody)
    {
        throw Unsupported("a comprehension as a subquery");
    }

    /// <summary>Unreachable: <see cref="ExistsAsFieldPredicate"/> is true.</summary>
    public override void WriteComprehensionNotExists(StringBuilder w, SqlWriter writeBody)
    {
        throw Unsupported("a comprehension as a subquery");
    }

    /// <summary>Unreachable: <see cref="ExistsAsFieldPredicate"/> is true.</summary>
    public override void WriteUnnest(StringBuilder w, SqlWriter writeSource)
    {
        throw Unsupported("a comprehension as a subquery");
    }

    /// <summary>Unreachable: <see cref="SupportsSubqueryExpressions"/> is false.</summary>
    public override void WriteArraySubqueryOpen(StringBuilder w)
    {
        w.Append("(SELECT ");
    }

    /// <summary>Unreachable; see <see cref="WriteArraySubqueryOpen"/>.</summary>
    public override void WriteArraySubqueryExprClose(StringBuilder w)
    {
    }

    // --- Struct ---

    /// <summary>OpenSearch SQL has no struct constructor; only reached by unreachable map/filter output.</summary>
    public override void WriteStructOpen(StringBuilder w)
    {
        w.Append('(');
    }

    // --- Validation ---

    /// <summary>50,000: <c>index.mapping.field_name_length.limit</c>.</summary>
    public override int MaxIdentifierLength => OpenSearchValidation.MaxIdentifierLength;

    public override void ValidateFieldName(string name)
    {
        OpenSearchValidation.ValidateFieldName(name);
    }

    /// <summary>
    /// A key is written bare, as a segment of a dotted path, which OpenSearch's grammar reads
    /// as an identifier, so it is checked as a field name (conformance SPEC.md, "Reserved
    /// words", "JSON keys"; suite v0.31.0).
    /// </summary>
    public override void ValidateJsonKey(string key) => ValidateFieldName(key);

    public override IReadOnlySet<string> ReservedKeywords => OpenSearchValidation.GetReservedKeywords();

    // --- Regex ---

    public override RegexResult ConvertRegex(string re2Pattern)
    {
        return OpenSearchRegex.ConvertRe2ToOpenSearch(re2Pattern);
    }

    /// <summary>True: OpenSearch SQL has a <c>REGEXP</c> operator.</summary>
    public override bool SupportsRegex => true;

    // --- Capabilities ---

    /// <summary>False: OpenSearch has multi-valued fields, not arrays.</summary>
    public override bool SupportsNativeArrays => false;

    public override bool SupportsJsonb => false;

    /// <summary>False: OpenSearch indexes every mapped field itself and has no user-managed SQL indexes.</summary>
    public override bool SupportsIndexAnalysis => false;

    /// <summary>
    /// False: the plugin only allows a subquery inside an <c>EXISTS</c> or <c>IN</c> predicate,
    /// never as a value, so <c>exists_one()</c>, <c>map()</c> and <c>filter()</c> are rejected.
    /// </summary>
    public override bool SupportsSubqueryExpressions => false;

    // --- Index Advisor ---

    /// <summary>Always null: OpenSearch indexes every mapped field itself.</summary>
    public IndexRecommendation? RecommendIndex(IndexPattern pattern) => null;

    public IReadOnlyList<PatternType> SupportedPatterns() => Array.Empty<PatternType>();

    /// <summary>OpenSearch has no list index, in a path either (<c>tree.rows[0].a</c>).</summary>
    protected override void WriteJsonIndexStep(StringBuilder w, SqlWriter writeBase, string index, bool isFinal) =>
        throw Unsupported("list index");

    /// <summary>OpenSearch has no list index, so no index that reads nothing either.</summary>
    public override void WriteJsonNothingRead(StringBuilder w) => throw Unsupported("list index");

    /// <summary>OpenSearch has no list index.</summary>
    public override void WriteJsonListIndex(StringBuilder w, SqlWriter writeBase, IReadOnlyList<string> path, long index) =>
        throw Unsupported("list index");

    /// <summary>Refused: the SQL plugin cannot resolve an <c>unsigned_long</c> field.</summary>
    public override void WriteJsonUint(StringBuilder w, SqlWriter writeValue) =>
        throw Unsupported("JSON uint");
}
