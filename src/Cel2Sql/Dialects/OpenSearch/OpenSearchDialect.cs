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
/// (<c>a.b.c</c>) and nested fields are queried PartiQL-style, with
/// <c>EXISTS (SELECT * FROM parent.nested AS n WHERE ...)</c>.</para>
///
/// <para>Features OpenSearch SQL cannot express (bytes literals, <c>split()</c>/<c>join()</c>,
/// list indexing and length, <c>format()</c>, <c>all()</c>, <c>exists_one()</c>,
/// <c>map()</c>, <c>filter()</c>, membership in a multi-valued field, time zones) throw a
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

    /// <summary>Writes <c>MOD(lhs, rhs)</c>, the form the conformance suite expects (as Go writes it).</summary>
    public override void WriteModulo(StringBuilder w, SqlWriter writeLhs, SqlWriter writeRhs)
    {
        w.Append("MOD(");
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

    /// <summary>
    /// Writes <c>(target REGEXP 'pattern') = 1</c>. The plugin's <c>REGEXP</c> returns an
    /// integer, not a boolean, so a bare <c>REGEXP</c> in <c>WHERE</c> fails with "wrong result
    /// type instead of boolean"; the comparison makes it a predicate. The pattern keeps any
    /// inline <c>(?i)</c> flag, which the Java regex engine honours, so
    /// <paramref name="caseInsensitive"/> (always false from <see cref="ConvertRegex"/>) is
    /// ignored.
    /// </summary>
    public override void WriteRegexMatch(StringBuilder w, SqlWriter writeTarget, string pattern, bool caseInsensitive)
    {
        w.Append('(');
        writeTarget();
        w.Append(" REGEXP ");
        WriteStringLiteral(w, pattern);
        w.Append(") = 1");
    }

    /// <summary>Writes <c>(target REGEXP pattern) = 1</c> for a pattern that is not a literal.</summary>
    public override void WriteRegexMatchDynamic(StringBuilder w, SqlWriter writeTarget, SqlWriter writePattern)
    {
        w.Append('(');
        writeTarget();
        w.Append(" REGEXP ");
        writePattern();
        w.Append(") = 1");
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
    /// Writes <c>base.field IS NOT NULL</c>. OpenSearch does not distinguish a missing field
    /// from one explicitly set to null.
    /// </summary>
    public override void WriteJsonExistence(StringBuilder w, bool isJsonb, string fieldName, SqlWriter writeBase)
    {
        ValidateFieldName(fieldName);
        writeBase();
        w.Append('.').Append(fieldName).Append(" IS NOT NULL");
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
    public override void WriteJsonArrayLength(StringBuilder w, SqlWriter writeExpr)
    {
        throw Unsupported("array length");
    }

    /// <summary>Writes <c>root.seg1.seg2 IS NOT NULL</c>.</summary>
    public override void WriteJsonExtractPath(StringBuilder w, IReadOnlyList<string> pathSegments, SqlWriter writeRoot)
    {
        foreach (string segment in pathSegments)
        {
            ValidateFieldName(segment);
        }
        writeRoot();
        foreach (string segment in pathSegments)
        {
            w.Append('.').Append(segment);
        }
        w.Append(" IS NOT NULL");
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
        w.Append("LOCATE(");
        writeNeedle();
        w.Append(", ");
        writeHaystack();
        w.Append(") > 0");
    }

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
    /// Writes <c>EXISTS (SELECT * FROM &lt;body&gt;)</c>, the form the plugin documents for
    /// nested fields and rewrites to a nested query.
    /// </summary>
    public override void WriteComprehensionExists(StringBuilder w, SqlWriter writeBody)
    {
        w.Append("EXISTS (SELECT * FROM ");
        writeBody();
        w.Append(')');
    }

    /// <summary>
    /// Throws. <c>NOT EXISTS</c> itself is accepted, but the body of an <c>all()</c>
    /// comprehension is <c>WHERE NOT (&lt;predicate&gt;)</c> and the plugin's nested-query
    /// handler rejects <c>NOT</c> inside the subquery, so the form can never run.
    /// </summary>
    public override void WriteComprehensionNotExists(StringBuilder w, SqlWriter writeBody)
    {
        throw Unsupported("all() comprehension (NOT inside a nested subquery)");
    }

    /// <summary>Writes the source bare: a nested field is iterated as <c>parent.field AS alias</c>, with no table function.</summary>
    public override void WriteUnnest(StringBuilder w, SqlWriter writeSource)
    {
        writeSource();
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

    /// <summary>0: OpenSearch documents no identifier length limit.</summary>
    public override int MaxIdentifierLength => OpenSearchValidation.MaxIdentifierLength;

    public override void ValidateFieldName(string name)
    {
        OpenSearchValidation.ValidateFieldName(name);
    }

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
}
