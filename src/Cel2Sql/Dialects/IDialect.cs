using System.Text;

namespace Cel2Sql.Dialects;

/// <summary>
/// Defines the interface for SQL dialect-specific code generation.
/// The converter calls these methods at every point where SQL syntax diverges
/// between databases. Methods receive a <see cref="StringBuilder"/> that shares the
/// converter's output buffer, and callback functions (<see cref="SqlWriter"/>) for
/// writing sub-expressions.
/// </summary>
public interface IDialect
{
    /// <summary>The dialect name.</summary>
    DialectName Name { get; }

    // --- Literals ---

    /// <summary>Writes a string literal in the dialect's syntax.</summary>
    void WriteStringLiteral(StringBuilder w, string value);

    /// <summary>Writes a byte array literal in the dialect's syntax.</summary>
    void WriteBytesLiteral(StringBuilder w, byte[] value);

    /// <summary>
    /// Writes a byte array literal that is a binary value by itself, for a place where
    /// nothing else gives the literal its type, such as the operand of <c>size()</c>.
    /// <see cref="WriteBytesLiteral"/> may write a literal that is binary only when compared
    /// with a binary value: on PostgreSQL and DuckDB an untyped <c>'\x...'</c> is text.
    /// </summary>
    void WriteTypedBytesLiteral(StringBuilder w, byte[] value);

    /// <summary>Writes a parameter placeholder. PostgreSQL: $1; MySQL: ?; BigQuery: @p1.</summary>
    void WriteParamPlaceholder(StringBuilder w, int paramIndex);

    // --- Operators ---

    /// <summary>Writes a string concatenation expression.</summary>
    void WriteStringConcat(StringBuilder w, SqlWriter writeLhs, SqlWriter writeRhs);

    /// <summary>
    /// Writes the remainder of an integer division, CEL's <c>%</c>. The writers put an operand
    /// in parentheses where an infix <c>%</c> needs them.
    /// </summary>
    void WriteModulo(StringBuilder w, SqlWriter writeLhs, SqlWriter writeRhs);

    /// <summary>
    /// Writes a regex match against a literal pattern, already converted by
    /// <see cref="ConvertRegex"/>. When <paramref name="caseInsensitive"/> is true the pattern
    /// began with <c>(?i)</c>, which <see cref="ConvertRegex"/> removed: the dialect must make
    /// the match ignore case, and never drop the flag.
    /// </summary>
    void WriteRegexMatch(StringBuilder w, SqlWriter writeTarget, string pattern, bool caseInsensitive);

    /// <summary>
    /// Writes a regex match against a pattern that is not a literal, such as a column. The
    /// pattern is passed to the engine as it is, with the same operator or function as
    /// <see cref="WriteRegexMatch"/> uses for a literal pattern.
    /// </summary>
    void WriteRegexMatchDynamic(StringBuilder w, SqlWriter writeTarget, SqlWriter writePattern);

    /// <summary>
    /// Writes a boolean column (an identifier or a field selection whose CEL type is
    /// <c>bool</c>) that is used directly as a predicate: the whole condition, an operand of
    /// <c>AND</c>/<c>OR</c>/<c>NOT</c>, the condition of a conditional, or a comprehension's
    /// predicate. The default (<see cref="DialectBase"/>) writes the column bare, which every
    /// engine but OpenSearch accepts. OpenSearch ignores a bare boolean column and rejects
    /// <c>NOT column</c>, so it writes <c>column = true</c>.
    /// </summary>
    void WriteBooleanFieldPredicate(StringBuilder w, SqlWriter writeField);

    /// <summary>Writes the LIKE escape clause.</summary>
    void WriteLikeEscape(StringBuilder w);

    /// <summary>Writes an array membership test.</summary>
    void WriteArrayMembership(StringBuilder w, SqlWriter writeElem, SqlWriter writeArray);

    /// <summary>
    /// Writes the concatenation of two lists, CEL's <c>list + list</c>: <c>a || b</c>, or
    /// <c>JSON_MERGE_PRESERVE(a, b)</c> on MySQL, where lists are JSON and <c>||</c> is a
    /// logical OR. SQLite throws: its lists are JSON text, it has no function that joins two
    /// JSON arrays, and <c>||</c> would join the texts into something that is not JSON.
    /// </summary>
    void WriteListConcat(StringBuilder w, SqlWriter writeLhs, SqlWriter writeRhs);

    /// <summary>
    /// Writes the concatenation of a LIKE pattern computed in SQL with a literal wildcard:
    /// <c>p || '%'</c>, or <c>CONCAT(p, '%')</c> on MySQL, where <c>||</c> is a logical OR.
    /// Used for <c>startsWith</c>/<c>endsWith</c> with an argument that is not a literal.
    /// </summary>
    void WriteLikePatternConcat(StringBuilder w, SqlWriter writeLhs, SqlWriter writeRhs);

    // --- Type Casting ---

    /// <summary>
    /// Writes a JSON value whose CEL type is a number (extracted as text) as a number, the
    /// same way wherever it appears (conformance SPEC.md, "JSON numbers"):
    /// <c>(v)::numeric</c> on PostgreSQL, <c>(v)::DOUBLE</c> on DuckDB,
    /// <c>CAST(v AS FLOAT64)</c> on BigQuery, <c>(v) + 0</c> on MySQL, SQLite and Spark.
    /// </summary>
    void WriteJsonNumber(StringBuilder w, SqlWriter writeValue);

    /// <summary>Writes a type name for CAST expressions.</summary>
    void WriteTypeName(StringBuilder w, string celTypeName);

    /// <summary>Writes extraction of epoch from a timestamp.</summary>
    void WriteEpochExtract(StringBuilder w, SqlWriter writeExpr);

    /// <summary>
    /// Writes the conversion of a boolean expression to an integer, for CEL <c>int(bool)</c>:
    /// 1 for true and 0 for false. <paramref name="celTypeName"/> is <c>int</c> or <c>uint</c>.
    /// </summary>
    void WriteBoolToIntCast(StringBuilder w, string celTypeName, SqlWriter writeExpr);

    /// <summary>
    /// Writes the conversion of a boolean expression to a string, for CEL <c>string(bool)</c>:
    /// the text <c>true</c> or <c>false</c>, never <c>1</c> or <c>0</c>, and NULL for NULL.
    /// <paramref name="canBeNull"/> is false only when the argument is a boolean literal;
    /// for anything else the SQL must give NULL when the argument is NULL, because CEL's
    /// <c>string(null)</c> fails and the row must not be selected. <paramref name="writeExpr"/>
    /// writes the argument, already parenthesised if it needs to be, and may be called twice.
    /// </summary>
    void WriteBoolToStringCast(StringBuilder w, SqlWriter writeExpr, bool canBeNull);

    /// <summary>
    /// Writes the length of a string expression in characters, for CEL <c>size(string)</c>.
    /// Not used for <c>bytes</c> values, whose size is a byte count.
    /// </summary>
    void WriteStringLength(StringBuilder w, SqlWriter writeExpr);

    /// <summary>
    /// Writes the length of a bytes expression in bytes, for CEL <c>size(bytes)</c>.
    /// </summary>
    void WriteBytesLength(StringBuilder w, SqlWriter writeExpr);

    /// <summary>Writes a cast to timestamp type.</summary>
    void WriteTimestampCast(StringBuilder w, SqlWriter writeExpr);

    // --- Arrays ---

    /// <summary>Writes the opening of an array literal.</summary>
    void WriteArrayLiteralOpen(StringBuilder w);

    /// <summary>Writes the closing of an array literal.</summary>
    void WriteArrayLiteralClose(StringBuilder w);

    /// <summary>Writes an array length expression.</summary>
    void WriteArrayLength(StringBuilder w, int dimension, SqlWriter writeExpr);

    /// <summary>Writes a list index expression with dynamic index.</summary>
    void WriteListIndex(StringBuilder w, SqlWriter writeArray, SqlWriter writeIndex);

    /// <summary>Writes a constant list index (converts 0-indexed to dialect-appropriate).</summary>
    void WriteListIndexConst(StringBuilder w, SqlWriter writeArray, long index);

    /// <summary>Writes an empty typed array literal.</summary>
    void WriteEmptyTypedArray(StringBuilder w, string typeName);

    // --- JSON ---

    /// <summary>Writes JSON field access.</summary>
    void WriteJsonFieldAccess(StringBuilder w, SqlWriter writeBase, string fieldName, bool isFinal);

    /// <summary>
    /// Writes access to a value inside a JSON column or variable: <paramref name="path"/> holds
    /// the keys from the JSON value that <paramref name="writeBase"/> writes down to the field,
    /// at least one. <paramref name="isFinal"/> asks for the last step as text; every earlier
    /// step yields JSON (<c>product.metadata-&gt;'specs'-&gt;&gt;'color'</c>). The default
    /// (<see cref="DialectBase"/>) chains <see cref="WriteJsonFieldAccess"/> once per key. MySQL,
    /// which allows <c>-&gt;</c> and <c>-&gt;&gt;</c> only directly after a column, writes one
    /// path, <c>col-&gt;&gt;'$.specs.color'</c>.
    /// </summary>
    void WriteJsonPathAccess(StringBuilder w, SqlWriter writeBase, IReadOnlyList<string> path, bool isFinal);

    /// <summary>Writes a JSON key existence check.</summary>
    void WriteJsonExistence(StringBuilder w, bool isJsonb, string fieldName, SqlWriter writeBase);

    /// <summary>Writes a call to extract JSON array elements.</summary>
    void WriteJsonArrayElements(StringBuilder w, bool isJsonb, bool asText, SqlWriter writeExpr);

    /// <summary>Writes a JSON array length expression.</summary>
    void WriteJsonArrayLength(StringBuilder w, SqlWriter writeExpr);

    /// <summary>Writes a JSON path extraction function.</summary>
    void WriteJsonExtractPath(StringBuilder w, IReadOnlyList<string> pathSegments, SqlWriter writeRoot);

    /// <summary>
    /// Writes the presence test of a path of two or more keys in a JSON value,
    /// <c>has(x.a.b)</c>, knowing whether the value is <c>jsonb</c>. The default ignores
    /// <paramref name="isJsonb"/> and calls
    /// <see cref="WriteJsonExtractPath(StringBuilder, IReadOnlyList{string}, SqlWriter)"/>.
    /// PostgreSQL overrides it: <c>json</c> has no <c>jsonb_extract_path</c>, so there it is a
    /// chain of <c>-&gt;</c>, <c>x-&gt;'a'-&gt;'b' IS NOT NULL</c>.
    /// </summary>
    void WriteJsonExtractPath(StringBuilder w, bool isJsonb, IReadOnlyList<string> pathSegments, SqlWriter writeRoot);

    /// <summary>Writes a JSON array membership test for the IN operator.</summary>
    void WriteJsonArrayMembership(StringBuilder w, string jsonFunc, SqlWriter writeElem, SqlWriter writeArray);

    /// <summary>Writes a nested JSON array membership test.</summary>
    void WriteNestedJsonArrayMembership(StringBuilder w, SqlWriter writeElem, SqlWriter writeArray);

    /// <summary>
    /// True when a JSON access (<c>-&gt;</c>, <c>-&gt;&gt;</c>) must be parenthesised wherever
    /// something can stand to its left in the same expression. DuckDB before 2.0 gives these
    /// operators a lower precedence than whatever stands to their left, so
    /// <c>age &gt; 30 AND page-&gt;&gt;'title' = 'test'</c> takes <c>age &gt; 30 AND page</c> as
    /// the left operand. The converter then writes a single-step access bare only where nothing
    /// can precede it (the left operand of a comparison that is the whole condition or a whole
    /// parenthesised group, or the start of a function argument), and a chain of two or more
    /// steps always in parentheses.
    /// </summary>
    bool JsonAccessNeedsParentheses { get; }

    /// <summary>
    /// True when a JSON access that is the right operand of string concatenation must be
    /// parenthesised. PostgreSQL gives <c>||</c> and <c>-&gt;&gt;</c> the same precedence, left
    /// to right, so <c>'x' || page-&gt;&gt;'title'</c> is <c>('x' || page)-&gt;&gt;'title'</c>.
    /// (On a dialect where <see cref="JsonAccessNeedsParentheses"/> is true, a JSON access
    /// that is an operand of <c>||</c> or of membership is parenthesised on either side.)
    /// </summary>
    bool JsonAccessNeedsParenthesesAfterConcat { get; }

    /// <summary>
    /// Writes the source of a comprehension over an array held in JSON, with its alias:
    /// <c>jsonb_array_elements_text(x) AS v</c> on PostgreSQL,
    /// <c>JSON_TABLE(text, ...) AS v</c> on MySQL, <c>json_each(x) AS v</c> on SQLite,
    /// <c>UNNEST(CAST(x AS VARCHAR[])) AS _t(v)</c> on DuckDB,
    /// <c>UNNEST(JSON_VALUE_ARRAY(x)) AS v</c> on BigQuery and
    /// <c>EXPLODE(from_json(x, 'ARRAY&lt;STRING&gt;')) AS v</c> on Spark.
    /// <paramref name="writeJson"/> writes the array as a JSON value, <paramref name="writeText"/>
    /// as JSON text (MySQL <c>-&gt;&gt;</c>).
    /// <para>
    /// With <paramref name="asText"/> each element is text. Without it each element is a JSON
    /// value, for an array of objects whose fields the comprehension reads
    /// (<c>items.exists(i, has(i.sku))</c>): <c>jsonb_array_elements(x) AS v</c> on PostgreSQL,
    /// a <c>JSON</c> column of <c>JSON_TABLE</c> on MySQL, <c>UNNEST(CAST(x AS JSON[]))</c> on
    /// DuckDB and <c>JSON_QUERY_ARRAY</c> on BigQuery.
    /// </para>
    /// </summary>
    void WriteJsonArrayComprehensionSource(
        StringBuilder w, bool isJsonb, bool asText, SqlWriter writeJson, SqlWriter writeText, string iterVar);

    // --- Timestamps ---

    /// <summary>Writes a duration/interval literal.</summary>
    void WriteDuration(StringBuilder w, long value, string unit);

    /// <summary>Writes an INTERVAL expression from a variable.</summary>
    void WriteInterval(StringBuilder w, SqlWriter writeValue, string unit);

    /// <summary>
    /// Writes the extraction of one field of a timestamp. <paramref name="part"/> is one of:
    /// <list type="bullet">
    /// <item><c>YEAR</c>, <c>HOUR</c>, <c>MINUTE</c>: the field as it is.</item>
    /// <item><c>MONTH</c>: 1 to 12. <c>DAY</c>: 1 to 31. <c>DOY</c>: 1 to 366. The converter
    /// subtracts 1 for the zero-based CEL accessors getMonth, getDayOfMonth and getDayOfYear.</item>
    /// <item><c>DOW</c>: 0 to 6 with 0 for Sunday, which is CEL's getDayOfWeek.</item>
    /// <item><c>SECOND</c>: a whole number, 0 to 59; a fraction of a second is dropped.</item>
    /// <item><c>MILLISECOND</c>: the milliseconds within the second, 0 to 999.</item>
    /// </list>
    /// <paramref name="writeTz"/> is null when the CEL accessor has no time zone argument;
    /// otherwise the field is taken in that zone. A dialect that cannot give a field with
    /// this meaning, or cannot convert between time zones, must throw
    /// <see cref="Cel2Sql.Errors.ConversionException"/> and never write a different value.
    /// </summary>
    void WriteExtract(StringBuilder w, string part, SqlWriter writeExpr, SqlWriter writeTz);

    /// <summary>
    /// True when <see cref="WriteExtract"/> writes, for this part, an expression with an
    /// operator at its top level, such as <c>DAYOFWEEK(x) - 1</c> or
    /// <c>EXTRACT(MILLISECONDS FROM x) % 1000</c>. The converter then parenthesises it where
    /// it is an operand of arithmetic. A comparison needs no parentheses.
    /// </summary>
    bool ExtractHasTopLevelOperator(string part);

    /// <summary>Writes timestamp arithmetic.</summary>
    void WriteTimestampArithmetic(StringBuilder w, string op, SqlWriter writeTs, SqlWriter writeDur);

    // --- String Functions ---

    /// <summary>Writes a string contains expression.</summary>
    void WriteContains(StringBuilder w, SqlWriter writeHaystack, SqlWriter writeNeedle);

    /// <summary>
    /// Writes the 1-based position of <paramref name="writeNeedle"/> in
    /// <paramref name="writeHaystack"/>, 0 when absent: <c>POSITION(n IN h)</c>, or
    /// <c>INSTR(h, n)</c> on SQLite and <c>STRPOS(h, n)</c> on BigQuery, which have no
    /// <c>POSITION(... IN ...)</c>.
    /// </summary>
    void WriteStringPosition(StringBuilder w, SqlWriter writeNeedle, SqlWriter writeHaystack);

    /// <summary>
    /// Writes the reverse of a string, <c>REVERSE(x)</c>. SQLite, which has no such function,
    /// throws.
    /// </summary>
    void WriteReverse(StringBuilder w, SqlWriter writeExpr);

    /// <summary>
    /// Writes a CEL int that becomes a start or a length of <c>SUBSTRING</c> (the operands of
    /// <c>charAt()</c>, <c>substring()</c> and the offsets of <c>indexOf()</c> and
    /// <c>lastIndexOf()</c>). PostgreSQL's <c>SUBSTRING</c> takes <c>integer</c> and has no
    /// <c>bigint</c> overload, so it casts anything but an integer literal: a bound
    /// <c>long</c> parameter or a <c>BIGINT</c> column.
    /// <paramref name="grouped"/> is true where the value is subtracted (a non-literal start of
    /// <c>substring()</c> in the length <c>end - start</c>), so it must be kept in one piece:
    /// <c>LENGTH(name) - (LENGTH(name) - 2)</c> (conformance SPEC.md, "<c>SUBSTRING</c>
    /// arguments"). The default parenthesises it then; PostgreSQL's cast is one piece already.
    /// </summary>
    void WriteSubstringIntArg(StringBuilder w, SqlWriter writeExpr, bool grouped);

    /// <summary>Writes a string split expression.</summary>
    void WriteSplit(StringBuilder w, SqlWriter writeStr, SqlWriter writeDelim);

    /// <summary>Writes a string split expression with a limit.</summary>
    void WriteSplitWithLimit(StringBuilder w, SqlWriter writeStr, SqlWriter writeDelim, long limit);

    /// <summary>Writes an array join expression.</summary>
    void WriteJoin(StringBuilder w, SqlWriter writeArray, SqlWriter writeDelim);

    /// <summary>
    /// Writes a string format expression. <paramref name="formatSpec"/> is already validated
    /// against the accepted specifiers (%s, %d, %f). Implementations render it as a string
    /// literal then emit the argument writers comma-separated.
    /// </summary>
    void WriteFormat(StringBuilder w, string formatSpec, IReadOnlyList<SqlWriter> writeArgs);

    // --- Comprehensions ---

    /// <summary>Writes the UNNEST source for comprehensions.</summary>
    void WriteUnnest(StringBuilder w, SqlWriter writeSource);

    /// <summary>
    /// Writes the comprehension source (UNNEST/json_each + alias) for subqueries.
    /// Default implementation calls <see cref="WriteUnnest"/> and appends <c>AS iterVar</c>.
    /// </summary>
    void WriteComprehensionSource(StringBuilder w, SqlWriter writeSource, string iterVar);

    /// <summary>
    /// Writes a reference to the element of a comprehension, the iteration variable
    /// <paramref name="iterVar"/>: the alias itself where the source names the element
    /// (<c>UNNEST(...) AS x</c>), or <c>x.value</c> on MySQL and SQLite, whose sources
    /// (<c>JSON_TABLE(...) AS x</c>, <c>json_each(...) AS x</c>) name a row.
    /// </summary>
    void WriteComprehensionElement(StringBuilder w, string iterVar);

    /// <summary>
    /// True when a comprehension over the result of <c>map()</c> or <c>filter()</c> must read
    /// that result as a derived table, <c>(SELECT expr AS value FROM ... [WHERE ...]) AS y</c>,
    /// instead of unnesting the array the inner comprehension builds. On MySQL a subquery in
    /// the argument of JSON_TABLE does not see the row's columns ("Unknown column ... in 'a
    /// table function argument'"). The derived table's column is <c>value</c>, which
    /// <see cref="WriteComprehensionElement"/> must reference.
    /// </summary>
    bool ComprehensionOverListComprehensionNeedsDerivedTable { get; }

    /// <summary>
    /// Wraps a comprehension's existential subquery: <c>EXISTS (SELECT 1 FROM &lt;body&gt;)</c>.
    /// MySQL overrides this with a COUNT comparison because its 8.x optimizer turns a
    /// correlated EXISTS into a semijoin and loses the correlation to a JSON_TABLE source,
    /// silently matching nothing.
    /// </summary>
    void WriteComprehensionExists(StringBuilder w, SqlWriter writeBody);

    /// <summary>Negation of <see cref="WriteComprehensionExists"/>: <c>NOT EXISTS (SELECT 1 FROM &lt;body&gt;)</c>.</summary>
    void WriteComprehensionNotExists(StringBuilder w, SqlWriter writeBody);

    /// <summary>Writes the prefix before the transform expression in an array-building subquery.</summary>
    void WriteArraySubqueryOpen(StringBuilder w);

    /// <summary>Writes the suffix after the transform expression and before FROM.</summary>
    void WriteArraySubqueryExprClose(StringBuilder w);

    // --- Struct ---

    /// <summary>Writes the opening of a struct/row literal.</summary>
    void WriteStructOpen(StringBuilder w);

    /// <summary>Writes the closing of a struct/row literal.</summary>
    void WriteStructClose(StringBuilder w);

    // --- Validation ---

    /// <summary>The maximum identifier length for this dialect.</summary>
    int MaxIdentifierLength { get; }

    /// <summary>Validates a field name for this dialect.</summary>
    void ValidateFieldName(string name);

    /// <summary>The set of reserved SQL keywords for this dialect.</summary>
    IReadOnlySet<string> ReservedKeywords { get; }

    // --- Regex ---

    /// <summary>Converts an RE2 regex pattern to the dialect's native format.</summary>
    RegexResult ConvertRegex(string re2Pattern);

    /// <summary>Whether this dialect supports regex matching.</summary>
    bool SupportsRegex { get; }

    // --- Capabilities ---

    /// <summary>Whether this dialect has native array types.</summary>
    bool SupportsNativeArrays { get; }

    /// <summary>Whether this dialect has a distinct JSONB type.</summary>
    bool SupportsJsonb { get; }

    /// <summary>Whether index analysis is supported.</summary>
    bool SupportsIndexAnalysis { get; }

    /// <summary>
    /// Whether a subquery may appear as a value expression: <c>ARRAY(SELECT ...)</c>,
    /// <c>(SELECT collect_list(...))</c> or <c>(SELECT COUNT(*) ...) = 1</c>. The
    /// <c>filter()</c>, <c>map()</c> and <c>exists_one()</c> comprehensions are written in that
    /// form, so the converter rejects them with
    /// <see cref="Cel2Sql.Errors.ErrorMessages.UnsupportedDialectFeature"/> for a dialect that
    /// answers false. The default (<see cref="DialectBase"/>) is true; OpenSearch, which allows
    /// a subquery only inside an <c>EXISTS</c> or <c>IN</c> predicate, answers false.
    /// </summary>
    bool SupportsSubqueryExpressions { get; }
}
