using System.Text;
using Cel2Sql.Errors;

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
    /// Writes the remainder of an integer division, CEL's <c>%</c>, as a function, where
    /// <see cref="ModuloOperator"/> is null: <c>MOD(lhs, rhs)</c> (<see cref="DialectBase"/>).
    /// The operands are written as arguments, without parentheses of their own.
    /// </summary>
    void WriteModulo(StringBuilder w, SqlWriter writeLhs, SqlWriter writeRhs);

    /// <summary>
    /// The infix operator of CEL's <c>%</c>, or null to write it with <see cref="WriteModulo"/>
    /// (conformance SPEC.md, "Integer division"). <c>MOD()</c> has the sign of the dividend on
    /// every dialect but OpenSearch, whose <c>MOD(-10, 7)</c> is 4 and which answers <c>%</c>;
    /// SQLite answers <c>%</c> too, as its <c>MOD()</c> is a <c>REAL</c>, wrong above 2^53
    /// (<c>MOD(9007199254741025, 4)</c> is 0.0), where <c>%</c> takes two <c>INTEGER</c>s and has
    /// the sign of the dividend. The operator binds as tightly as <c>*</c>, and its operands are parenthesized as for
    /// <c>/</c>.
    /// </summary>
    string? ModuloOperator { get; }

    /// <summary>
    /// The infix operator of CEL's <c>/</c> between two ints, which truncates toward zero, or
    /// null to write it with <see cref="WriteIntDivision"/> (conformance SPEC.md, "Integer
    /// division"): <c>/</c> on PostgreSQL, SQLite and OpenSearch, <c>DIV</c> on MySQL,
    /// <c>//</c> on DuckDB and <c>div</c> on Spark, each binding as tightly as <c>*</c>;
    /// BigQuery answers null. A division of doubles is always <c>/</c>.
    /// </summary>
    string? IntDivisionOperator { get; }

    /// <summary>
    /// Writes CEL's <c>/</c> between two ints as a function, where
    /// <see cref="IntDivisionOperator"/> is null: <c>DIV(lhs, rhs)</c> (BigQuery). The operands
    /// are written as arguments, without parentheses of their own.
    /// </summary>
    void WriteIntDivision(StringBuilder w, SqlWriter writeLhs, SqlWriter writeRhs);

    /// <summary>
    /// Whether the timestamp accessors (<see cref="WriteExtract"/>) give a type that <c>/</c>
    /// does not truncate, so that an accessor in an operand of CEL's <c>/</c> between two ints
    /// is cast to the dialect's integer type: PostgreSQL's <c>EXTRACT</c> is a <c>numeric</c>
    /// (14 and later), and <c>EXTRACT(YEAR FROM x) / 100</c> is 20.24 for 2024.
    /// </summary>
    bool AccessorsAreNumeric { get; }

    /// <summary>
    /// Writes the length of the concatenation of two lists, CEL's <c>size(a + b)</c>, NULL where
    /// a list is NULL (no <c>COALESCE</c>). <paramref name="nested"/> says the elements are
    /// lists, whose length is that of the first dimension. The default is
    /// <see cref="WriteListLength"/>, which counts the top-level elements; PostgreSQL, whose
    /// <c>CARDINALITY</c> counts every scalar of a multidimensional array, overrides.
    /// </summary>
    void WriteConcatenationLength(StringBuilder w, bool nested, SqlWriter writeExpr);

    /// <summary>
    /// Whether the list a <c>map()</c> or <c>filter()</c> gives is NULL when it is empty: MySQL's
    /// <c>JSON_ARRAYAGG</c> over no rows. The converter then writes it as
    /// <c>COALESCE(..., JSON_ARRAY())</c> inside a concatenation, where NULL would make the
    /// whole list NULL.
    /// </summary>
    bool EmptyListComprehensionIsNull { get; }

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
    /// Writes the membership of a JSON value (a field of a JSON column or of a JSON variable,
    /// read as a comparison reads it) in a list that is not held in JSON. A JSON value is NULL
    /// where the document lacks the key, where CEL fails, so the membership must be NULL there
    /// too, and so must its negation (conformance SPEC.md, "A JSON value in a list"). The
    /// default (<see cref="DialectBase"/>) is <see cref="WriteArrayMembership"/>, which is NULL
    /// for a NULL element on every dialect but MySQL, whose <c>JSON_OVERLAPS(JSON_ARRAY(v), list)</c>
    /// is false for one (<c>JSON_ARRAY(NULL)</c> is <c>[null]</c>): MySQL writes
    /// <c>v MEMBER OF(list)</c>.
    /// </summary>
    void WriteJsonValueMembership(StringBuilder w, SqlWriter writeElem, SqlWriter writeArray);

    /// <summary>
    /// Writes a boolean literal that is a condition: the whole condition, an operand of
    /// <c>AND</c>/<c>OR</c>/<c>NOT</c>, the condition of a conditional or a comprehension's
    /// predicate, and so a membership test in, or an <c>exists()</c> over, the empty list
    /// literal, which is false (conformance SPEC.md, "Empty lists"). The default
    /// (<see cref="DialectBase"/>) is <c>TRUE</c> or <c>FALSE</c>. OpenSearch, whose SQL plugin
    /// drops a literal condition (<c>WHERE false</c> selects every document), writes <c>1 = 1</c>
    /// or <c>1 = 0</c> (SPEC.md, "OpenSearch", "Constant conditions"). A literal that is an
    /// operand of a comparison is not a condition and is not written by this.
    /// </summary>
    void WriteConstantCondition(StringBuilder w, bool value);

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

    /// <summary>
    /// Writes a JSON value whose CEL type is <c>int</c> or <c>uint</c>, such as a value of a
    /// <c>map&lt;string,int&gt;</c> variable, as the dialect's integer type where an integer is
    /// needed: in an operand of integer <c>/</c> or <c>%</c>, or in the argument of
    /// <c>timestamp()</c>, at any depth of the arithmetic that forms it (conformance SPEC.md,
    /// "JSON numbers"). The default is <c>CAST(v AS t)</c> with <see cref="WriteTypeName"/> of
    /// <c>int</c>, or of <c>uint</c> when <paramref name="unsigned"/> (MySQL <c>UNSIGNED</c>,
    /// DuckDB <c>UBIGINT</c>), so that a uint above the largest signed integer keeps its value.
    /// OpenSearch, whose value is a <c>long</c> already, writes <see cref="WriteJsonNumber"/>.
    /// </summary>
    void WriteJsonInt(StringBuilder w, SqlWriter writeValue, bool unsigned);

    /// <summary>
    /// Whether <see cref="WriteJsonInt"/> writes one term, which takes no parentheses of its own
    /// as an operand of <c>*</c>, <c>/</c> or <c>%</c>. True for a cast; OpenSearch answers
    /// false and keeps the parentheses of its number form, <c>((x.k)) / 2</c>.
    /// </summary>
    bool JsonIntIsOneTerm { get; }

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

    /// <summary>
    /// Writes <c>timestamp(s)</c> of a string literal; <paramref name="literal"/> is its text and
    /// <paramref name="writeLiteral"/> writes it, inline or as a bound parameter. On MySQL and
    /// SQLite the form depends on the literal's fraction of a second (conformance SPEC.md,
    /// "Timestamp literals"); a dialect throws an unsupported-dialect-feature error for a
    /// fraction it cannot hold. <c>timestamp(x)</c> of anything else is
    /// <see cref="WriteTimestampCast"/>. The default is <see cref="WriteTimestampCast"/>.
    /// </summary>
    void WriteTimestampLiteral(StringBuilder w, string literal, SqlWriter writeLiteral);

    /// <summary>
    /// Writes <c>timestamp(n)</c> of an int: the instant <c>n</c> seconds after the Unix epoch
    /// (conformance SPEC.md, "Timestamps from numbers"). PostgreSQL and DuckDB
    /// <c>to_timestamp(n)</c>, MySQL and OpenSearch <c>FROM_UNIXTIME(n)</c>, SQLite
    /// <c>datetime(n, 'unixepoch')</c>, BigQuery <c>TIMESTAMP_SECONDS(n)</c>; the default is
    /// <see cref="WriteTimestampCast"/>, which reads seconds on Spark.
    /// </summary>
    void WriteTimestampFromSeconds(StringBuilder w, SqlWriter writeSeconds);

    /// <summary>
    /// True when a comparison of two timestamps (<c>==</c>, <c>!=</c>, <c>&lt;</c>, <c>&lt;=</c>,
    /// <c>&gt;</c>, <c>&gt;=</c>) compares a value computed from each side rather than the sides
    /// as they are written: the converter then writes each operand through
    /// <see cref="WriteTimestampComparisonOperand"/>, in the null-safe forms of <c>==</c> and
    /// <c>!=</c> too. SQLite holds a timestamp as text, which compares as time only when both
    /// sides have as many digits in their fraction of a second, so it compares the
    /// <c>julianday()</c> of each side (conformance SPEC.md, "Timestamp comparisons on SQLite").
    /// The default is false.
    /// </summary>
    bool ComparesTimestampOperands { get; }

    /// <summary>
    /// Writes one operand of a comparison of two timestamps where
    /// <see cref="ComparesTimestampOperands"/> is true: SQLite <c>julianday(x)</c> for a column or
    /// another timestamp expression, <c>julianday(s)</c> for a literal <c>timestamp(s)</c> as it is
    /// written, and <c>julianday(x, m1, m2, ...)</c> for <c>x</c> moved by durations or intervals
    /// whose modifiers are <c>m1</c>, <c>m2</c>, .... Throws an unsupported-dialect-feature error
    /// for a literal whose fraction the dialect cannot hold. The default throws.
    /// </summary>
    void WriteTimestampComparisonOperand(StringBuilder w, TimestampOperand operand);

    // --- Arrays ---

    /// <summary>Writes the opening of an array literal.</summary>
    void WriteArrayLiteralOpen(StringBuilder w);

    /// <summary>Writes the closing of an array literal.</summary>
    void WriteArrayLiteralClose(StringBuilder w);

    /// <summary>
    /// True when a list that is indexed is written in parentheses unless it is a variable or a
    /// field. The converter always parenthesizes an operator expression (<c>(a || b)[1]</c>); a
    /// dialect that returns true also parenthesizes anything else, such as a list literal or a
    /// function call. PostgreSQL: <c>(ARRAY[1, 2, 3])[1]</c>, but <c>string_list[1]</c>.
    /// </summary>
    bool ParenthesizesListIndexOperand { get; }

    /// <summary>Writes an array length expression.</summary>
    void WriteArrayLength(StringBuilder w, int dimension, SqlWriter writeExpr);

    /// <summary>
    /// Writes the length of the array a <c>split()</c> gives, <c>size(s.split(d))</c>: NULL for
    /// the split of a NULL string, as CEL fails on <c>null.split(d)</c>, and 0 for an empty
    /// array (conformance SPEC.md, "Splitting a string"). So it takes no
    /// <c>COALESCE(..., 0)</c>, which made the length of a NULL string's split 0. The default is
    /// <see cref="WriteArrayLength"/> of a one-dimensional array, right where that writes no
    /// <c>COALESCE</c> (BigQuery <c>ARRAY_LENGTH</c>); PostgreSQL writes <c>CARDINALITY(x)</c>, as
    /// <c>ARRAY_LENGTH(x, 1)</c> is NULL for an empty array, DuckDB <c>array_length(x)</c> and
    /// Spark <c>size(x)</c>.
    /// </summary>
    void WriteSplitLength(StringBuilder w, SqlWriter writeSplit);

    /// <summary>Writes a list index expression with dynamic index.</summary>
    void WriteListIndex(StringBuilder w, SqlWriter writeArray, SqlWriter writeIndex);

    /// <summary>Writes a constant list index (converts 0-indexed to dialect-appropriate).</summary>
    void WriteListIndexConst(StringBuilder w, SqlWriter writeArray, long index);

    /// <summary>
    /// Writes a constant index into a list whose elements are strings (or JSON values, <c>dyn</c>),
    /// read as text; <paramref name="column"/> says the list is a list column. The default is
    /// <see cref="WriteListIndexConst"/>. MySQL, whose lists are JSON and whose
    /// <c>JSON_EXTRACT</c> keeps a string's quotes, writes <c>l-&gt;&gt;'$[0]'</c> for a column
    /// and <c>JSON_UNQUOTE(JSON_EXTRACT(l, '$[0]'))</c> for any other list (conformance SPEC.md,
    /// "Indexes into lists of strings on MySQL").
    /// </summary>
    void WriteStringListIndexConst(StringBuilder w, SqlWriter writeArray, long index, bool column);

    /// <summary>
    /// Writes a computed index into a list whose elements are strings, read as text. The default
    /// is <see cref="WriteListIndex"/>; MySQL <c>JSON_UNQUOTE(JSON_EXTRACT(l, CONCAT('$[', i, ']')))</c>.
    /// </summary>
    void WriteStringListIndex(StringBuilder w, SqlWriter writeArray, SqlWriter writeIndex);

    /// <summary>Writes an empty typed array literal.</summary>
    void WriteEmptyTypedArray(StringBuilder w, string typeName);

    /// <summary>
    /// Writes an empty list that takes its type from the other branches of the <c>CASE</c> it is
    /// a branch of (conformance SPEC.md, "NULL lists in a concatenation"). The default is
    /// <see cref="WriteArrayLiteralOpen"/> and <see cref="WriteArrayLiteralClose"/> (MySQL
    /// <c>JSON_ARRAY()</c>, DuckDB and BigQuery <c>[]</c>, Spark <c>array()</c>); PostgreSQL
    /// <c>'{}'</c>, since <c>ARRAY[]</c> has no type.
    /// </summary>
    void WriteUntypedEmptyArray(StringBuilder w);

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

    /// <summary>
    /// Writes a JSON array length expression. <paramref name="isJsonb"/> is false for a
    /// PostgreSQL <c>json</c> value (<c>json_array_length</c>, not <c>jsonb_array_length</c>).
    /// </summary>
    void WriteJsonArrayLength(StringBuilder w, bool isJsonb, SqlWriter writeExpr);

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

    /// <summary>
    /// As <see cref="WriteJsonExtractPath(StringBuilder, bool, IReadOnlyList{string}, SqlWriter)"/>,
    /// where <paramref name="parentTested"/> says that the form stands inside the guard of
    /// <see cref="WriteJsonIsObject"/>, which tests what the form would otherwise test itself
    /// (MySQL's test that each list indexed is an array). The default ignores it.
    /// </summary>
    void WriteJsonExtractPath(StringBuilder w, bool isJsonb, IReadOnlyList<string> pathSegments, SqlWriter writeRoot, bool parentTested) =>
        WriteJsonExtractPath(w, isJsonb, pathSegments, writeRoot);

    /// <summary>
    /// Whether <c>has()</c> of a JSON key away from the top of a condition is guarded by a test
    /// that its parent is an object, <c>CASE WHEN &lt;parent is an object&gt; THEN &lt;has()&gt; END</c>,
    /// so that it is NULL where CEL fails (conformance SPEC.md, "JSON key chains", "has() where
    /// CEL fails"). False by default: Spark's form is NULL there already, and OpenSearch has no
    /// <c>has()</c> of a JSON key. PostgreSQL, MySQL, SQLite, DuckDB and BigQuery override.
    /// </summary>
    bool GuardsJsonKeyPresence => false;

    /// <summary>
    /// Whether <c>has()</c> through a list index is guarded at the top too, where
    /// <see cref="GuardsJsonKeyPresence"/> does not hold: Spark's <c>CASE WHEN &lt;parent&gt; IS
    /// NOT NULL THEN ... END</c>. Through a literal index no list has, the guard is kept around
    /// the NULL read, through <see cref="WriteJsonIsObject"/> (conformance SPEC.md, "List
    /// indexes that read nothing"). Default false.
    /// </summary>
    bool GuardsJsonKeyPresenceThroughIndex => false;

    /// <summary>
    /// Writes the test that the JSON value at <paramref name="path"/> below
    /// <paramref name="writeBase"/> (the base itself for an empty path) is an object, read as
    /// <see cref="WriteJsonNullTest"/> reads a value: <c>jsonb_typeof(tree-&gt;'a') = 'object'</c>.
    /// Used where <see cref="GuardsJsonKeyPresence"/> holds.
    /// </summary>
    void WriteJsonIsObject(StringBuilder w, bool isJsonb, SqlWriter writeBase, IReadOnlyList<string> path) =>
        throw new NotSupportedException("the JSON object test is not implemented by this dialect");

    /// <summary>
    /// As <see cref="WriteJsonIsObject"/>, where the root is the element of a comprehension over
    /// a JSON list, named <paramref name="iterVar"/> and written by <paramref name="writeElement"/>:
    /// SQLite's <c>json_each</c> gives a string element unquoted in its <c>value</c>, so the
    /// string <c>"{}"</c> would read as an object there, and it tests the element's
    /// <c>type</c>. The default is <see cref="WriteJsonIsObject"/>.
    /// </summary>
    void WriteJsonElementIsObject(StringBuilder w, bool isJsonb, string iterVar, SqlWriter writeElement, IReadOnlyList<string> path) =>
        WriteJsonIsObject(w, isJsonb, writeElement, path);

    /// <summary>
    /// Whether <c>has()</c> whose root is the element of a comprehension over a JSON list is
    /// made only where the element is an object, at the top of a condition too:
    /// <c>CASE WHEN r.type = 'object' THEN json_type(r.value, '$.a') IS NOT NULL END</c>, the test
    /// that of <see cref="WriteJsonElementIsObject"/> with an empty path (conformance SPEC.md,
    /// "JSON key chains", "has() on a loop element"). False by default; SQLite overrides, whose
    /// <c>json_each</c> gives a string element holding JSON text as that text, which its path
    /// functions parse.
    /// </summary>
    bool TestsJsonElementTypeForPresence => false;

    /// <summary>
    /// Whether <c>has()</c> whose root is the element of a comprehension over a JSON list has a
    /// form. True by default; Spark overrides: its elements are read through
    /// <c>from_json(..., 'ARRAY&lt;STRING&gt;')</c>, which gives a string element holding JSON
    /// text as it gives an object, and the conversion fails with
    /// <c>unsupported-dialect-feature</c> (conformance SPEC.md, "has() on BigQuery and Spark").
    /// </summary>
    bool SupportsJsonElementKeyPresence => true;

    /// <summary>
    /// Writes the value read through a literal list index that no list has, <c>NULL</c>
    /// (conformance SPEC.md, "JSON key chains", "List indexes that read nothing"). The default is
    /// <c>NULL</c>; OpenSearch, which has no list index, overrides and fails.
    /// </summary>
    void WriteJsonNothingRead(StringBuilder w) => w.Append("NULL");

    /// <summary>
    /// Writes the JSON null test of <paramref name="writeJson"/>, a JSON value given whole: the
    /// form of <see cref="WriteJsonNullTest"/> around it, <c>jsonb_typeof(X) = 'null'</c>. The
    /// converter writes it for a read through a literal list index that no list has, whose
    /// value is <c>NULL</c> (conformance SPEC.md, "JSON key chains", "List indexes that read
    /// nothing"). The default fails with <c>unsupported-dialect-feature</c>.
    /// </summary>
    void WriteJsonNullTestOfValue(StringBuilder w, bool isJsonb, SqlWriter writeJson) =>
        throw ConversionException.Of(ErrorMessages.UnsupportedDialectFeature,
            "the JSON null test is not supported by the " + Name.Value() + " dialect");

    /// <summary>
    /// Writes a computed list index whose CEL type is an int as the index of a JSON list:
    /// <c>CASE WHEN i BETWEEN 0 AND 2147483647 THEN i END</c>, NULL where CEL fails on the
    /// index, within the int4 that PostgreSQL's <c>-&gt;</c> takes (conformance SPEC.md,
    /// "Computed list indexes", "An index into a JSON list"). The default is that form.
    /// </summary>
    void WriteJsonIndexOfDouble(StringBuilder w, SqlWriter writeIndex) =>
        throw ConversionException.Of(ErrorMessages.UnsupportedDialectFeature,
            "a computed index into a JSON list is not supported by the " + Name.Value() + " dialect");

    /// <summary>
    /// A computed index of CEL type int or uint into a JSON list (see above, the double
    /// form is <see cref="WriteJsonIndexOfDouble"/>: <c>CASE WHEN d BETWEEN 0 AND 2147483647 AND
    /// d = FLOOR(d) THEN CAST(d AS &lt;int&gt;) END</c>; conformance SPEC.md, "Computed list indexes").
    /// </summary>
    void WriteJsonIndexOfInt(StringBuilder w, SqlWriter writeIndex)
    {
        w.Append("CASE WHEN ");
        writeIndex();
        w.Append(" BETWEEN 0 AND 2147483647 THEN ");
        writeIndex();
        w.Append(" END");
    }

    /// <summary>
    /// Writes a computed list index read from JSON, the value at <paramref name="path"/> below
    /// <paramref name="writeBase"/>, as the index of a JSON list: <c>CASE WHEN &lt;JSON number&gt;
    /// THEN CASE WHEN v BETWEEN 0 AND 2147483647 AND v = FLOOR(v) THEN CAST(v AS &lt;int&gt;) END
    /// END</c>, NULL for anything but a whole number in range (conformance SPEC.md, "Computed
    /// list indexes", "An index into a JSON list"). The default fails with
    /// <c>unsupported-dialect-feature</c>.
    /// </summary>
    void WriteJsonIndexOfJsonNumber(StringBuilder w, bool isJsonb, SqlWriter writeBase, IReadOnlyList<string> path) =>
        throw ConversionException.Of(ErrorMessages.UnsupportedDialectFeature,
            "a computed index into a JSON list is not supported by the " + Name.Value() + " dialect");

    /// <summary>
    /// Writes the JSON null test of the element at <paramref name="path"/>, whose last step is
    /// a list index and one step of which is a computed index
    /// (<see cref="DialectBase.IsJsonComputedIndexStep"/>). The default is
    /// <see cref="WriteJsonNullTest"/>, or <see cref="WriteJsonNullTestNullWhenMissing"/>, of
    /// the whole path.
    /// </summary>
    void WriteJsonIndexNullTest(StringBuilder w, bool isJsonb, SqlWriter writeBase, IReadOnlyList<string> path, bool nullWhenMissing)
    {
        if (nullWhenMissing)
        {
            WriteJsonNullTestNullWhenMissing(w, isJsonb, writeBase, path);
        }
        else
        {
            WriteJsonNullTest(w, isJsonb, writeBase, path);
        }
    }

    /// <summary>
    /// Writes <paramref name="read"/>, a read of <paramref name="path"/> below
    /// <paramref name="writeBase"/>, under the test that each list the path indexes is an array,
    /// where the dialect would read an element of a value that is not one (conformance SPEC.md,
    /// "JSON key chains", PostgreSQL's <c>jsonb</c>, whose <c>-&gt;0</c> reads a scalar as a list
    /// of one): <c>CASE WHEN jsonb_typeof(doc-&gt;'labels') = 'array' THEN doc-&gt;'labels'-&gt;&gt;0
    /// END</c>. Index steps are told by their identity (<see cref="DialectBase.IsJsonIndexStep"/>).
    /// The default writes the read alone.
    /// </summary>
    void WriteJsonIndexGuarded(StringBuilder w, bool isJsonb, SqlWriter writeBase, IReadOnlyList<string> path, SqlWriter read) =>
        read();

    /// <summary>
    /// Writes <c>"q" in X</c> where <c>X</c> is a <c>dyn</c> JSON value, or a <c>map</c> held in
    /// JSON (<paramref name="mapOnly"/>): a <c>CASE</c> on its JSON type, the elements tested for
    /// an array, the keys for an object, NULL for anything else (conformance SPEC.md, "JSON
    /// lists", "Membership in a dyn value"): <c>CASE jsonb_typeof(X) WHEN 'array' THEN
    /// &lt;list form&gt; WHEN 'object' THEN X-&gt;'q' IS NOT NULL END</c>, and for a map
    /// <c>CASE WHEN jsonb_typeof(X) = 'object' THEN X-&gt;'q' IS NOT NULL END</c>.
    /// <paramref name="writeRoot"/> and <paramref name="path"/> are the JSON value the path starts
    /// from and the steps to <c>X</c> (empty where <c>X</c> is the root); <paramref name="writeJson"/>
    /// writes <c>X</c> read as JSON; <paramref name="writeListForm"/> the membership of the value
    /// in <c>X</c> as a JSON list; <paramref name="writeKey"/> the value sought, a string literal
    /// or a placeholder, or any other value <paramref name="sought"/> says, written as it is (a
    /// dialect that writes it after an operator parenthesizes it); never written into a path.
    /// <paramref name="coalesce"/> asks for <c>COALESCE(&lt;list form&gt;, FALSE)</c>.
    /// <paramref name="element"/> names the iteration variable where <c>X</c> is the element of a
    /// comprehension over a JSON list itself. Below the top (not <paramref name="top"/>) the object
    /// branch of a column sought is <c>CASE WHEN v IS NULL THEN FALSE ELSE ... END</c> where the
    /// key test is NULL for a NULL value, and where the key test is false for a NULL value the
    /// guard of a value that may fail tests <c>v IS NOT NULL</c>; the object branch of a number is
    /// <c>FALSE</c> (conformance SPEC.md, "A value sought that is not a string literal"). The
    /// default fails with <c>unsupported-dialect-feature</c>; every dialect but OpenSearch overrides.
    /// </summary>
    void WriteJsonDynMembership(StringBuilder w, bool isJsonb, SqlWriter writeRoot, IReadOnlyList<string> path,
        SqlWriter writeJson, SqlWriter writeListForm, SqlWriter writeKey, bool mapOnly, bool coalesce,
        string? element = null, JsonSought sought = JsonSought.Literal, bool top = true) =>
        throw ConversionException.Of(ErrorMessages.UnsupportedDialectFeature,
            "membership in a JSON value is not supported by the " + Name.Value() + " dialect");

    /// <summary>
    /// The list branch of <see cref="WriteJsonDynMembership"/> for a column or a number sought
    /// (<paramref name="sought"/> <see cref="JsonSought.Column"/> or <see cref="JsonSought.Number"/>),
    /// which compares JSON values of the value's type only (conformance SPEC.md, "A value sought
    /// that is not a string literal"): PostgreSQL <c>X @&gt; jsonb_build_array(v)</c>, MySQL
    /// <c>JSON_OVERLAPS(JSON_ARRAY(v), X)</c>, and a test of each element's JSON type elsewhere.
    /// The default fails with <c>unsupported-dialect-feature</c>.
    /// </summary>
    void WriteJsonListMembershipTyped(StringBuilder w, bool isJsonb, JsonSought sought, SqlWriter writeValue, SqlWriter writeJson) =>
        throw ConversionException.Of(ErrorMessages.UnsupportedDialectFeature,
            (sought == JsonSought.Number ? "a number" : "a column") + " sought in a dyn JSON value is not supported by the "
            + Name.Value() + " dialect");

    /// <summary>Writes a JSON array membership test for the IN operator.</summary>
    void WriteJsonArrayMembership(StringBuilder w, string jsonFunc, SqlWriter writeElem, SqlWriter writeArray);

    /// <summary>
    /// As <see cref="WriteJsonArrayMembership"/> (or, where <paramref name="nested"/>,
    /// <see cref="WriteNestedJsonArrayMembership"/>), for a value sought that is not a literal:
    /// a column or an expression, written outside any subquery the dialect reads the list with,
    /// so that a column named <c>value</c> or <c>key</c> is not taken for the subquery's.
    /// <paramref name="nullIsFalse"/> asks for FALSE where the value sought is NULL (a NULL
    /// column). The default is the literal form.
    /// </summary>
    void WriteJsonArrayMembershipOfExpression(StringBuilder w, string jsonFunc, SqlWriter writeElem, SqlWriter writeArray, bool nested = false, bool nullIsFalse = false)
    {
        if (nested) WriteNestedJsonArrayMembership(w, writeElem, writeArray);
        else WriteJsonArrayMembership(w, jsonFunc, writeElem, writeArray);
    }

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

    /// <summary>
    /// True where the alias of <see cref="WriteJsonArrayComprehensionSource"/> names only the row
    /// and not its column (PostgreSQL: <c>jsonb_array_elements_text(x) AS page</c> has the column
    /// <c>value</c>), so that an iteration variable with the name of a variable of the
    /// environment is given as <c>page(page)</c>, naming the column too (conformance SPEC.md,
    /// "JSON lists", suite v0.23.0). Default false.
    /// </summary>
    bool JsonArrayElementsAliasNamesRowOnly { get; }

    // --- Timestamps ---

    /// <summary>Writes a duration/interval literal.</summary>
    void WriteDuration(StringBuilder w, long value, string unit);

    /// <summary>
    /// The finest duration the dialect adds exactly, in nanoseconds: <c>duration()</c> of a value
    /// that is not a whole number of it fails with "Unsupported dialect feature" (conformance
    /// SPEC.md, "Durations finer than a dialect keeps"). <see cref="DialectBase"/> answers a
    /// microsecond, which no dialect goes below; SQLite, which computes a time to the
    /// millisecond, answers a millisecond.
    /// </summary>
    long DurationResolutionNanos { get; }

    /// <summary>
    /// True when a duration outside timestamp arithmetic is an interval value that compares by
    /// length: either side of <c>duration("1500ms") &gt; duration("1s")</c>, and
    /// <c>updated_at - created_at</c>. False on MySQL, SQLite and OpenSearch, which have no such
    /// value; the converter then refuses both with "Unsupported dialect feature" (conformance
    /// SPEC.md, "Durations outside timestamp arithmetic").
    /// </summary>
    bool HasIntervalValues { get; }

    /// <summary>
    /// Writes <c>interval(n, UNIT)</c> (<see cref="Cel.SqlTypes.Interval"/>) in the form the
    /// dialect needs for a literal of either sign, an expression or a parameter (conformance
    /// SPEC.md, "Intervals"): <c>INTERVAL -2 DAY</c>, <c>INTERVAL age - 19 DAY</c> by default.
    /// <paramref name="unit"/> is one of <see cref="Cel.SqlTypes.DateParts"/>;
    /// <paramref name="writeValue"/> writes the quantity as any value is written, an integer
    /// literal as its digits, or a placeholder in the parameterized conversion.
    /// </summary>
    void WriteInterval(StringBuilder w, SqlWriter writeValue, string unit);

    /// <summary>
    /// Writes a function of the SQL date and time types (<see cref="Cel.SqlTypes"/>), with
    /// <paramref name="args"/> writing its arguments in order. Throws
    /// <see cref="Errors.ConversionException"/> with <see cref="Errors.ErrorMessages.UnsupportedDialectFeature"/>
    /// where the dialect has no form for it.
    /// </summary>
    void WriteSqlDateTimeFunction(StringBuilder w, SqlDateTimeFunction function, IReadOnlyList<SqlWriter> args);

    /// <summary>
    /// True when a date, time, datetime or timestamp plus or minus an interval is written with the infix
    /// operator, <c>birthday + INTERVAL '1 MONTH'</c>, as the converter writes any arithmetic.
    /// Otherwise it is written by <see cref="WriteDateIntervalArithmetic"/>.
    /// </summary>
    bool DateIntervalArithmeticIsInfix { get; }

    /// <summary>
    /// True when a time (<see cref="Cel.SqlTypes.TimeName"/>) plus or minus an interval is
    /// written with the infix operator. Otherwise it is written by
    /// <see cref="WriteDateIntervalArithmetic"/> with the type <c>TIME</c>. The default is
    /// <see cref="DateIntervalArithmeticIsInfix"/>; BigQuery returns false, as its interval
    /// operators do not take a <c>TIME</c>: <c>TIME_ADD(x, i)</c> and <c>TIME_SUB(x, i)</c>
    /// (conformance SPEC.md, "Intervals", Times).
    /// </summary>
    bool TimeIntervalArithmeticIsInfix { get; }

    /// <summary>
    /// Writes a date, time, datetime or timestamp (<paramref name="dateType"/>:
    /// <see cref="Cel.SqlTypes.DateName"/>, <see cref="Cel.SqlTypes.TimeName"/>,
    /// <see cref="Cel.SqlTypes.DateTimeName"/> or <c>TIMESTAMP</c>) plus
    /// (<paramref name="op"/> <c>+</c>) or minus (<c>-</c>) an interval, where
    /// <see cref="DateIntervalArithmeticIsInfix"/> (for a time
    /// <see cref="TimeIntervalArithmeticIsInfix"/>) is false: OpenSearch <c>DATE_ADD(x, i)</c>
    /// and, for a time, <c>CAST(DATE_ADD(x, i) AS TIME)</c>, SQLite <c>date(x, modifier)</c>,
    /// BigQuery <c>TIME_ADD(x, i)</c> for a time.
    /// </summary>
    void WriteDateIntervalArithmetic(StringBuilder w, string op, string dateType, SqlWriter writeDate, SqlWriter writeInterval);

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

    /// <summary>
    /// Writes a timestamp moved by a duration that is not a literal, such as a conditional of
    /// durations, <c>created_at + (CASE ... END)</c> (conformance SPEC.md, "Durations");
    /// <paramref name="writeDur"/> writes it in parentheses if it is an operator expression. The
    /// default is <see cref="WriteTimestampArithmetic"/>. BigQuery writes the
    /// <c>TIMESTAMP + INTERVAL</c> operator, since <c>TIMESTAMP_ADD</c> takes only
    /// <c>INTERVAL n unit</c>; MySQL, which has no interval value
    /// (<c>CASE ... THEN INTERVAL 1 HOUR</c> is a syntax error), refuses it.
    /// </summary>
    void WriteTimestampMoveByValue(StringBuilder w, string op, SqlWriter writeTs, SqlWriter writeDur);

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

    /// <summary>
    /// True when the dialect's split reads its delimiter as a regular expression, where CEL's
    /// delimiter is a plain string: Spark's <c>split(s, d)</c> takes a Java regular expression
    /// (conformance SPEC.md, "Splitting a string", "The delimiter on Spark"). The converter then
    /// writes a string-literal delimiter as <see cref="QuoteSplitDelimiter"/> gives it, inline or
    /// as the bound value, and refuses a delimiter that is not a literal with an
    /// unsupported-dialect-feature error. Default false.
    /// </summary>
    bool SplitDelimiterIsRegex { get; }

    /// <summary>
    /// The pattern that matches <paramref name="delimiter"/> as text, for a dialect whose
    /// <see cref="SplitDelimiterIsRegex"/> is true. Spark puts a backslash before each of
    /// <c>\^$.|?*+()[]{}</c>. The default returns the delimiter unchanged.
    /// </summary>
    string QuoteSplitDelimiter(string delimiter);

    /// <summary>
    /// Writes CEL's <c>split(s, d, limit)</c> for a literal limit of 0 or more: at most
    /// <paramref name="limit"/> pieces, the last holding the rest of the string (conformance
    /// SPEC.md, "Splitting a string", "A limit"). 0 is the empty list and 1 the list of
    /// <c>s</c>, each NULL where <c>s</c> is; 2 or more keep the rest of the string in the last
    /// piece. The converter writes a negative limit with <see cref="WriteSplit"/>, and refuses a
    /// limit that is not a literal. The delimiter is written, and bound in the parameterized
    /// conversion, each time the form needs it.
    /// </summary>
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
    /// Whether a comprehension is written as a higher-order function of the list rather than as
    /// a subquery over its elements (conformance SPEC.md, "Comprehensions on Spark"):
    /// <c>exists(L, x -&gt; p)</c>, <c>forall(L, x -&gt; p)</c>, <c>size(filter(L, x -&gt; p)) = 1</c>,
    /// <c>transform(L, x -&gt; e)</c> and <c>filter(L, x -&gt; p)</c>, each by
    /// <see cref="WriteHigherOrderFunction"/>. <see cref="DialectBase"/> answers false; Spark
    /// answers true, as a subquery over <c>EXPLODE</c> does not run there.
    /// </summary>
    bool WritesComprehensionsAsHigherOrderFunctions { get; }

    /// <summary>
    /// Writes the higher-order function <c>function(L, iterVar -&gt; body)</c> for a dialect that
    /// <see cref="WritesComprehensionsAsHigherOrderFunctions"/>. <see cref="DialectBase"/> fails.
    /// </summary>
    void WriteHigherOrderFunction(StringBuilder w, string function, SqlWriter writeList, string iterVar, SqlWriter writeBody);

    /// <summary>
    /// Writes an array held in JSON as an array value, the list of a higher-order function
    /// (<see cref="WritesComprehensionsAsHigherOrderFunctions"/>): Spark
    /// <c>from_json(x, 'ARRAY&lt;STRING&gt;')</c>. <see cref="DialectBase"/> fails.
    /// </summary>
    void WriteJsonArrayValue(StringBuilder w, SqlWriter writeArray);

    /// <summary>
    /// Writes a list of strings held in JSON (a repeated JSON column, a list read from a JSON
    /// key) as a native array, for an operand of list concatenation beside a native list, where
    /// <see cref="SupportsNativeArrays"/>: PostgreSQL has no <c>jsonb || text[]</c>. The default is
    /// <see cref="WriteJsonArrayValue"/> (Spark <c>from_json(x, 'ARRAY&lt;STRING&gt;')</c>);
    /// PostgreSQL writes <c>ARRAY(SELECT jsonb_array_elements_text(x))</c> (<c>json_</c> for a
    /// json value), DuckDB <c>CAST(x AS VARCHAR[])</c>, BigQuery <c>JSON_VALUE_ARRAY(x)</c>.
    /// </summary>
    void WriteJsonListAsArray(StringBuilder w, bool isJsonb, SqlWriter writeJson);

    /// <summary>
    /// Writes a list of numbers held in JSON, whose element type is declared
    /// (<c>map&lt;string,list&lt;int&gt;&gt;</c>), as a native array of that type, for membership and for
    /// an operand of list concatenation, where <see cref="SupportsNativeArrays"/> (conformance
    /// SPEC.md, "JSON lists", JSON lists of numbers, suite v0.23.0): PostgreSQL
    /// <c>CAST(ARRAY(SELECT jsonb_array_elements_text(x)) AS BIGINT[])</c>, DuckDB
    /// <c>CAST(x AS BIGINT[])</c>, BigQuery
    /// <c>ARRAY(SELECT CAST(e AS INT64) FROM UNNEST(JSON_VALUE_ARRAY(x)) AS e)</c>, Spark
    /// <c>from_json(x, 'ARRAY&lt;BIGINT&gt;')</c>, and the double types for <paramref name="isDouble"/>.
    /// The default fails with "Unsupported dialect feature".
    /// </summary>
    void WriteJsonNumberListAsArray(StringBuilder w, bool isJsonb, SqlWriter writeJson, bool isDouble);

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
    /// Writes the element of a comprehension over a JSON list whose elements are JSON values, as
    /// text, where it is used as a string (compared with one, or the target of a string
    /// function). The default is <see cref="WriteComprehensionElement"/>, where the element is
    /// already text.
    /// </summary>
    void WriteJsonElementText(StringBuilder w, bool isJsonb, string iterVar) => WriteComprehensionElement(w, iterVar);

    /// <summary>
    /// The element of a comprehension over the derived table of a map() or filter()
    /// (<see cref="ComprehensionOverListComprehensionNeedsDerivedTable"/>), whose column is
    /// <c>value</c>: <c>y.value</c>. The default is <see cref="WriteComprehensionElement"/>.
    /// </summary>
    void WriteDerivedTableElement(StringBuilder w, string iterVar) => WriteComprehensionElement(w, iterVar);

    /// <summary>
    /// <see cref="WriteDerivedTableElement(StringBuilder, string)"/> where
    /// <paramref name="privateColumn"/> names the column of the derived table as no CEL
    /// identifier can be (<see cref="WriteDerivedTableColumn"/>): the expression reads an outer
    /// column named as the derived table's own, which a bare name would find first.
    /// </summary>
    void WriteDerivedTableElement(StringBuilder w, string iterVar, bool privateColumn) => WriteDerivedTableElement(w, iterVar);

    /// <summary>
    /// The name of the column of the derived table of a map() or filter(): <c>value</c>, and
    /// where <paramref name="privateColumn"/> a name no CEL identifier can be. Default <c>value</c>.
    /// </summary>
    void WriteDerivedTableColumn(StringBuilder w, bool privateColumn) => w.Append("value");

    /// <summary>
    /// Whether <see cref="WriteJsonArrayMembershipOfExpression"/> is true, not NULL, for a NULL
    /// value sought in a list holding a JSON null: MySQL's <c>JSON_OVERLAPS(JSON_ARRAY(NULL), X)</c>.
    /// A value sought that fails is then tested first. Default false.
    /// </summary>
    bool JsonListMembershipOfNullIsTrueForNull => false;

    /// <summary>
    /// Whether the dialect's loop source (SQLite's <c>json_each</c>) reads its argument as a
    /// constraint on its own columns, so an argument that reads a column named as one of them
    /// is written through a derived table (<see cref="SourceColumnArgument"/>; conformance
    /// SPEC.md, "Columns of a loop source"). Default false.
    /// </summary>
    bool LoopSourceArgumentsReadOwnColumns => false;

    /// <summary>
    /// Whether a loop element read as JSON can be compared with a value by the JSON type of the
    /// element (<see cref="WriteJsonElementIsType"/>; conformance SPEC.md, "Loop elements
    /// compared with a value"). Default true; Spark, whose <c>ARRAY&lt;STRING&gt;</c> reads
    /// <c>1</c>, <c>"1"</c> and <c>true</c> alike, and OpenSearch are false.
    /// </summary>
    bool SupportsJsonElementComparison => true;

    /// <summary>
    /// <see cref="WriteJsonIndexGuarded"/> where the path starts with an index into the loop
    /// element <paramref name="iterVar"/> itself (<paramref name="writeElement"/>), read as JSON.
    /// SQLite overrides: json_each gives a string element as its text, which <c>json_extract</c>
    /// fails on, so the element's type is tested, <c>CASE WHEN r."$type" = 'array' THEN ... END</c>.
    /// </summary>
    void WriteJsonElementIndexGuarded(StringBuilder w, bool isJsonb, string iterVar, SqlWriter writeElement,
        IReadOnlyList<string> path, SqlWriter read) => WriteJsonIndexGuarded(w, isJsonb, writeElement, path, read);

    /// <summary>
    /// The test that the loop element <paramref name="iterVar"/>, read as JSON, is of the JSON
    /// type <paramref name="kind"/>: <c>jsonb_typeof(r) = 'number'</c>. The default fails.
    /// </summary>
    void WriteJsonElementIsType(StringBuilder w, bool isJsonb, string iterVar, JsonElementKind kind) =>
        throw ConversionException.Of(ErrorMessages.UnsupportedDialectFeature,
            "a loop element compared with a value is not supported by the " + Name.Value() + " dialect");

    /// <summary>
    /// The loop element <paramref name="iterVar"/>, read as JSON, as a value of
    /// <paramref name="kind"/>, where <see cref="WriteJsonElementIsType"/> holds:
    /// <c>(r #&gt;&gt; '{}')::numeric</c>. The default fails.
    /// </summary>
    void WriteJsonElementAs(StringBuilder w, bool isJsonb, string iterVar, JsonElementKind kind) =>
        throw ConversionException.Of(ErrorMessages.UnsupportedDialectFeature,
            "a loop element compared with a value is not supported by the " + Name.Value() + " dialect");

    /// <summary>
    /// Writes the element, a JSON boolean, compared with the bool literal
    /// <paramref name="literal"/> (<paramref name="equals"/> for <c>==</c>, else <c>!=</c>), and
    /// returns true, where the dialect reads a JSON boolean as text (MySQL
    /// <c>JSON_UNQUOTE(r.`$value`) = 'true'</c>, SQLite <c>r."$type" = 'true'</c>); returns false,
    /// writing nothing, where <see cref="WriteJsonElementAs"/> and the literal serve. Default false.
    /// </summary>
    bool WriteJsonElementBoolLiteralComparison(StringBuilder w, bool isJsonb, string iterVar, bool literal, bool equals) => false;

    /// <summary>
    /// <c>r == null</c> (or, where <paramref name="negated"/>, <c>r != null</c>) of the loop element
    /// <paramref name="iterVar"/> read as JSON: <c>jsonb_typeof(r) = 'null'</c>. The default fails.
    /// </summary>
    /// <summary>
    /// Writes the test that the loop element <paramref name="iterVar"/> is a JSON array, the
    /// guard of a comparison of an index of it (<c>jsonb_typeof(r) = 'array'</c>).
    /// </summary>
    void WriteJsonElementIsArray(StringBuilder w, bool isJsonb, string iterVar) =>
        throw ConversionException.Of(ErrorMessages.UnsupportedDialectFeature,
            "an index into a loop element of a JSON list compared with a value is not supported by the " + Name.Value() + " dialect");

    /// <summary>
    /// Writes the test that element <paramref name="index"/> of the loop element
    /// <paramref name="iterVar"/>, an array, is a JSON value of <paramref name="kind"/>, or JSON
    /// null where <paramref name="kind"/> is null (<c>jsonb_typeof(r-&gt;0) = 'number'</c>;
    /// conformance SPEC.md, "Loop elements compared with a value").
    /// </summary>
    void WriteJsonElementIndexIsType(StringBuilder w, bool isJsonb, string iterVar, long index, JsonElementKind? kind) =>
        throw ConversionException.Of(ErrorMessages.UnsupportedDialectFeature,
            "an index into a loop element of a JSON list compared with a value is not supported by the " + Name.Value() + " dialect");

    /// <summary>
    /// Writes element <paramref name="index"/> of the loop element <paramref name="iterVar"/> as
    /// a value of <paramref name="kind"/>, a number or a bool (<c>(r-&gt;&gt;0)::numeric</c>).
    /// </summary>
    void WriteJsonElementIndexAs(StringBuilder w, bool isJsonb, string iterVar, long index, JsonElementKind kind) =>
        throw ConversionException.Of(ErrorMessages.UnsupportedDialectFeature,
            "an index into a loop element of a JSON list compared with a value is not supported by the " + Name.Value() + " dialect");

    void WriteJsonElementNullTest(StringBuilder w, bool isJsonb, string iterVar, bool negated) =>
        throw ConversionException.Of(ErrorMessages.UnsupportedDialectFeature,
            "a loop element compared with a value is not supported by the " + Name.Value() + " dialect");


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

    /// <summary>
    /// The dialect's limit for an alias, which an iteration variable meets (conformance SPEC.md,
    /// "Limits", Identifier length; suite v0.28.0), or 0 for none: the generated name of a
    /// renamed iteration variable has its base cut to leave room for the suffix (suite
    /// v0.27.0). PostgreSQL 63 bytes, MySQL 256 characters, BigQuery 300; SQLite, DuckDB and
    /// Spark have none.
    /// </summary>
    int MaxGeneratedNameLength { get; }

    /// <summary>
    /// Validates a field name for this dialect: a plain name, not one of the dialect's reserved
    /// words, and at most <see cref="MaxIdentifierLength"/> long, the dialect's limit for a
    /// column name (conformance SPEC.md, "Limits", "Column names"; suite v0.31.0).
    /// </summary>
    void ValidateFieldName(string name);

    /// <summary>
    /// Validates a key of a JSON value (<c>page.update</c>, <c>page["select"]</c>, each key of a
    /// nested path, a key under <c>has()</c>, a key of a comprehension's element). A key is data
    /// inside a quoted string or JSON path on the SQL dialects, so no reserved word and no
    /// column-name limit applies to it: only a plain name is required (conformance SPEC.md,
    /// "Reserved words", "JSON keys"; suite v0.31.0). OpenSearch writes a key bare, as a segment
    /// of a dotted path, and checks it as a field name.
    /// </summary>
    void ValidateJsonKey(string key);

    /// <summary>
    /// Validates the name of an iteration variable, as it is written in the SQL (its CEL name or
    /// the generated name of a renamed one). A loop variable is written as a table alias, a
    /// column alias or a lambda variable, never as a table column, so its length meets the
    /// dialect's limit for an alias, <see cref="MaxGeneratedNameLength"/>, not the column-name
    /// limit (conformance SPEC.md, "Limits", Identifier length; suite v0.28.0): PostgreSQL 63
    /// bytes, MySQL 256 characters, BigQuery 300, none on SQLite, DuckDB and Spark. The other
    /// rules of <see cref="ValidateFieldName"/> apply.
    /// </summary>
    void ValidateLoopVariableName(string name);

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

    // --- The rules of conformance SPEC.md, "OpenSearch" (defaults in DialectBase) ---

    /// <summary>
    /// Writes the comparison of an expression with a boolean literal: CEL <c>x == true</c>,
    /// <c>x == false</c>, or with <paramref name="isNot"/> <c>x != true</c>, <c>x != false</c>.
    /// The default is <c>x IS [NOT] TRUE</c> or <c>x IS [NOT] FALSE</c>, which treat NULL as
    /// neither. OpenSearch, whose current SQL engine has no <c>IS TRUE</c> or <c>IS FALSE</c>,
    /// writes <c>x = true</c>, <c>x = false</c>, <c>NOT x = true</c> and <c>NOT x = false</c>: its
    /// <c>NOT</c> selects a document whose <c>x</c> is NULL or missing, as <c>IS NOT TRUE</c> does
    /// (conformance SPEC.md, "OpenSearch", "Booleans").
    /// </summary>
    void WriteBoolComparison(StringBuilder w, SqlWriter writeExpr, bool value, bool isNot);

    /// <summary>
    /// Whether CEL's <c>!</c> is written by pushing the negation down to the leaves of its
    /// operand instead of as <c>NOT (...)</c>. The default is false.
    ///
    /// Where true, <c>!(a &amp;&amp; b)</c> is <c>NOT a OR NOT b</c> (in parentheses as an operand
    /// of <c>AND</c>), <c>!(a || b)</c> is <c>NOT a AND NOT b</c>, <c>!!a</c> is <c>a</c>, a
    /// comparison takes the inverse operator (<c>=</c> and <c>!=</c>, <c>&lt;</c> and <c>&gt;=</c>,
    /// <c>&gt;</c> and <c>&lt;=</c>; <c>IS NULL</c> and <c>IS NOT NULL</c>; with a boolean literal,
    /// <see cref="WriteBoolComparison"/> with the other <c>isNot</c>), <c>x in [a, b]</c> is
    /// <c>x != a AND x != b</c>, a boolean column <c>b</c> is <c>WriteBoolComparison(b, false, false)</c>,
    /// <c>contains()</c>, <c>startsWith()</c>, <c>endsWith()</c> and <c>matches()</c> take their
    /// negated forms (<see cref="WriteNegatedContains"/>, <see cref="WriteStartsWith"/> and
    /// <see cref="WriteEndsWith"/> with <c>negated</c>, <see cref="WriteNegatedRegexMatch"/>,
    /// <see cref="WriteNegatedRegexMatchDynamic"/>), and an <c>exists()</c> that
    /// <see cref="ExistsAsFieldPredicate"/> writes as a comparison on a list of scalars keeps
    /// <c>NOT</c> before it. Any other operand of <c>!</c> fails with "Unsupported dialect feature".
    ///
    /// OpenSearch answers true: its <c>NOT c</c> is a <c>must_not</c> query, which selects every
    /// document that <c>c</c> does not match, one whose field is missing or null included, where
    /// SQL's <c>NOT</c> selects nothing for a NULL operand (conformance SPEC.md, "OpenSearch",
    /// "Negation").
    /// </summary>
    bool PushesNegationDown { get; }

    /// <summary>
    /// Writes the negation of <see cref="WriteContains"/>, only where
    /// <see cref="PushesNegationDown"/>. The default is <c>NOT</c> before it.
    /// </summary>
    void WriteNegatedContains(StringBuilder w, SqlWriter writeHaystack, SqlWriter writeNeedle);

    /// <summary>
    /// Writes the negation of <see cref="WriteRegexMatch"/>, only where
    /// <see cref="PushesNegationDown"/>. The default is <c>NOT</c> before it.
    /// </summary>
    void WriteNegatedRegexMatch(StringBuilder w, SqlWriter writeTarget, string pattern, bool caseInsensitive);

    /// <summary>
    /// Writes the negation of <see cref="WriteRegexMatchDynamic"/>, only where
    /// <see cref="PushesNegationDown"/>. The default is <c>NOT</c> before it.
    /// </summary>
    void WriteNegatedRegexMatchDynamic(StringBuilder w, SqlWriter writeTarget, SqlWriter writePattern);

    /// <summary>
    /// Whether <c>startsWith()</c> and <c>endsWith()</c> are written with <c>LIKE</c>. The
    /// default is true. Where false the converter calls <see cref="WriteStartsWith"/> and
    /// <see cref="WriteEndsWith"/> instead; OpenSearch answers false, since its <c>LIKE</c>
    /// ignores case (conformance SPEC.md, "OpenSearch", "Strings").
    /// </summary>
    bool AffixMatchUsesLike { get; }

    /// <summary>
    /// Writes <c>target.startsWith(prefix)</c>, or its negation with <paramref name="negated"/>,
    /// where <see cref="AffixMatchUsesLike"/> is false. <paramref name="writePrefix"/> writes any
    /// string expression; a literal prefix is written by <see cref="WriteStringLiteral"/>, inline
    /// also in parameterized mode, as a <c>LIKE</c> pattern is. The default throws. OpenSearch
    /// writes <c>LOCATE(prefix, target) = 1</c> (<c>!= 1</c> negated).
    /// </summary>
    void WriteStartsWith(StringBuilder w, SqlWriter writeTarget, SqlWriter writePrefix, bool negated);

    /// <summary>
    /// Writes <c>target.endsWith(suffix)</c>, or its negation with <paramref name="negated"/>, as
    /// <see cref="WriteStartsWith"/> does. The default throws. OpenSearch writes
    /// <c>LOCATE(REVERSE(suffix), REVERSE(target)) = 1</c>.
    /// </summary>
    void WriteEndsWith(StringBuilder w, SqlWriter writeTarget, SqlWriter writeSuffix, bool negated);

    /// <summary>
    /// Whether the offset of <c>indexOf(s, offset)</c> that is not a literal is also written by
    /// <see cref="WriteSubstringIntArg"/> where it is added back to the position, not only as the
    /// <c>SUBSTRING</c> start. The default is false. OpenSearch answers true: the branches of a
    /// <c>CASE</c> must have one type there, and its <c>SUBSTRING</c> position is an
    /// <c>INTEGER</c> where a CEL int is a <c>LONG</c>.
    /// </summary>
    bool CastsIndexOfOffsetSum { get; }

    /// <summary>
    /// Whether the branches of a <c>CASE</c> must have one type, where an integer literal is an
    /// <c>INTEGER</c> and an int column or arithmetic on one a wider type. The default is false.
    /// OpenSearch answers true ("All result types of CASE clause must be the same, but found
    /// [LONG, INTEGER]"): the converter then writes an integer literal that is a branch of a
    /// conditional whose other branch is not an integer literal as <c>CAST(n AS LONG)</c>, the
    /// type <see cref="WriteTypeName"/> gives <c>int</c> (conformance SPEC.md, "Conditionals",
    /// Branch types on OpenSearch).
    /// </summary>
    bool UniformCaseTypes { get; }

    /// <summary>
    /// Writes CEL's unary minus of an operand that is not a number literal (a negative number
    /// literal is always written as it is). The default is <c>-x</c>. OpenSearch, whose SQL
    /// plugin cannot parse a unary minus of anything but a number, writes <c>0 - x</c>; see
    /// <see cref="IsCompoundUnaryMinus"/>.
    /// </summary>
    void WriteUnaryMinus(StringBuilder w, SqlWriter writeOperand);

    /// <summary>
    /// Whether the SQL of <see cref="WriteUnaryMinus"/> has an operator at its top level, as
    /// <c>0 - x</c> has: the converter then parenthesizes it as an operand of
    /// <c>+ - * / %</c> and of unary minus. The default is false.
    /// </summary>
    bool IsCompoundUnaryMinus { get; }

    /// <summary>
    /// Whether <c>has()</c> can test a key of a JSON value or a map (an operand whose CEL type
    /// is a map or <c>dyn</c>), and <c>"k" in map</c> the key of a map. The default is true.
    /// OpenSearch answers false: it does not index a JSON null, so a key whose value is null
    /// cannot be told from a missing key, where CEL's <c>has()</c> is true of it (conformance
    /// SPEC.md, "OpenSearch", "has()"). The converter then fails with "Unsupported dialect feature".
    /// </summary>
    bool SupportsJsonKeyPresence { get; }

    /// <summary>
    /// Whether <c>exists()</c> is written without a subquery, as a predicate on the list itself,
    /// for an engine that has no subquery over a list. The default is false.
    ///
    /// Where true, only <c>exists()</c> is translated, in three shapes; <c>all()</c>,
    /// <c>exists_one()</c>, <c>map()</c>, <c>filter()</c>, a comprehension inside another and
    /// any other <c>exists()</c> fail with "Unsupported dialect feature" (conformance SPEC.md,
    /// "OpenSearch", "Comprehensions"):
    /// <list type="bullet">
    /// <item>over a list of scalars, one comparison (<c>== &lt; &lt;= &gt; &gt;=</c>) of the element
    /// with a constant is that comparison on the list, the list on the left:
    /// <c>string_list = 'good'</c> (a multi-valued field matches when any value does);</item>
    /// <item>over a list literal, the <c>OR</c> of the predicate with each element in place of
    /// the variable, in parentheses: <c>(17 = age OR 45 = age)</c>;</item>
    /// <item>over a list of objects, one comparison of a field of the element with a constant is
    /// that comparison on <see cref="WriteNestedField"/>.</item>
    /// </list>
    /// Whether a list holds scalars or objects is read from its CEL element type (a struct or a
    /// map is an object), then from its schema (<c>ElementType</c> json, jsonb or nested, or a
    /// nested schema), and otherwise, for a list in JSON, from the predicate.
    /// </summary>
    bool ExistsAsFieldPredicate { get; }

    /// <summary>
    /// Writes a field of the elements of a list of objects, compared as a whole where
    /// <see cref="ExistsAsFieldPredicate"/>: <paramref name="writeField"/> writes
    /// <c>list.field</c> and <paramref name="writeList"/> the list. The default throws.
    /// OpenSearch writes <c>nested(list.field, list)</c>.
    /// </summary>
    void WriteNestedField(StringBuilder w, SqlWriter writeField, SqlWriter writeList);

    /// <summary>
    /// Writes the condition that the JSON value at <paramref name="path"/> below the JSON value
    /// <paramref name="writeBase"/> writes is JSON null: TRUE there, and FALSE or NULL for any
    /// other value and for a missing key. The value is read as JSON, as <c>has()</c> reads it.
    /// <paramref name="isJsonb"/> is false for a PostgreSQL <c>json</c> value.
    /// <para>A field of a JSON value whose CEL type is <c>dyn</c> may be JSON null, which CEL
    /// compares as <c>null</c>, while the text SQL reads it as is NULL, as for a missing key. So
    /// the converter writes <c>CASE WHEN &lt;test&gt; THEN FALSE ELSE &lt;comparison&gt; END</c>
    /// for <c>==</c> and <c>in</c> away from the top of a condition, and <c>THEN TRUE</c> for
    /// <c>!=</c> everywhere (conformance SPEC.md, "Missing keys and JSON null"): PostgreSQL
    /// <c>jsonb_typeof(x-&gt;'k') = 'null'</c>, MySQL <c>JSON_TYPE(x-&gt;'$.k') = 'NULL'</c>,
    /// SQLite <c>json_type(x, '$.k') = 'null'</c>, DuckDB <c>json_type(x-&gt;'k') = 'NULL'</c>,
    /// BigQuery <c>JSON_TYPE(JSON_QUERY(x, '$.k')) = 'null'</c>, Spark
    /// <c>is_variant_null(variant_get(parse_json(x), '$.k'))</c>. The default
    /// (<see cref="DialectBase"/>) throws "Unsupported dialect feature", as OpenSearch must: it
    /// does not index a JSON null and cannot tell it from a missing key.</para>
    /// </summary>
    void WriteJsonNullTest(StringBuilder w, bool isJsonb, SqlWriter writeBase, IReadOnlyList<string> path);

    /// <summary>
    /// As <see cref="WriteJsonNullTest"/>, for element <paramref name="index"/> (from 0) of the
    /// list at <paramref name="path"/> (no keys for a JSON variable) below the JSON value
    /// <paramref name="writeBase"/> writes: an index is a path step like a key (conformance
    /// SPEC.md, "Missing keys and JSON null", suite v0.24.0). An index past the end, or a
    /// missing list, has a NULL type, so the test is NULL there. PostgreSQL
    /// <c>jsonb_typeof(x-&gt;0) = 'null'</c>, MySQL <c>JSON_TYPE(x-&gt;'$[0]') = 'NULL'</c>, SQLite
    /// <c>json_type(x, '$[0]') = 'null'</c>, DuckDB <c>json_type(x-&gt;0) = 'NULL'</c>, BigQuery
    /// <c>JSON_TYPE(JSON_QUERY(x, '$[0]')) = 'null'</c>, Spark
    /// <c>is_variant_null(variant_get(parse_json(x), '$[0]'))</c>. The default throws as
    /// <see cref="WriteJsonNullTest"/> does.
    /// </summary>
    void WriteJsonListIndexNullTest(StringBuilder w, bool isJsonb, SqlWriter writeBase, IReadOnlyList<string> path, long index);

    /// <summary>
    /// As <see cref="WriteJsonNullTest"/>, but NULL, never FALSE, for a missing key: the null
    /// test of a <c>dyn</c> value beside another value that can be null, TRUE for JSON null,
    /// FALSE for another value and NULL where the key is missing (conformance SPEC.md, "Missing
    /// keys and JSON null", Two values that can be null; suite v0.25.0). The converter writes
    /// <c>CASE WHEN Na OR Nb THEN Na AND Nb ELSE a = b END</c> for <c>==</c> and
    /// <c>CASE WHEN Na OR Nb THEN NOT (Na AND Nb) ELSE a != b END</c> for <c>!=</c>. The default
    /// (<see cref="DialectBase"/>) is <see cref="WriteJsonNullTest"/>, which is NULL for a missing
    /// key on every dialect but Spark; Spark writes
    /// <c>schema_of_variant(variant_get(parse_json(x), '$.k')) = 'VOID'</c>, since its
    /// <c>is_variant_null()</c> is false there.
    /// </summary>
    void WriteJsonNullTestNullWhenMissing(StringBuilder w, bool isJsonb, SqlWriter writeBase, IReadOnlyList<string> path);

    /// <summary>
    /// As <see cref="WriteJsonListIndexNullTest"/>, NULL for a missing list or an index past the
    /// end (<see cref="WriteJsonNullTestNullWhenMissing"/>).
    /// </summary>
    void WriteJsonListIndexNullTestNullWhenMissing(StringBuilder w, bool isJsonb, SqlWriter writeBase, IReadOnlyList<string> path, long index);

    /// <summary>
    /// Whether membership in a list held in JSON (<see cref="WriteJsonArrayMembership"/>,
    /// <see cref="WriteNestedJsonArrayMembership"/>, and <see cref="WriteJsonValueMembership"/>
    /// for a JSON value sought) is already NULL where the list or the value sought is NULL. A
    /// list read from a JSON key is NULL where the key is missing, and membership in it must
    /// then be NULL away from the top of a condition; where this is false the converter guards
    /// it there with <c>CASE WHEN &lt;list&gt; IS NOT NULL THEN ... END</c> (conformance SPEC.md,
    /// "Missing keys and JSON null"). The default (<see cref="DialectBase"/>) is false; MySQL
    /// (<c>JSON_OVERLAPS</c>, <c>MEMBER OF</c>) and Spark (<c>array_contains</c>) are true.
    /// </summary>
    bool JsonListMembershipPropagatesNull { get; }

    /// <summary>
    /// Whether membership in a list read from a JSON key, away from the top of a condition, is
    /// written <c>COALESCE(&lt;membership&gt;, FALSE)</c> inside its guard, the guard then written
    /// even where <see cref="JsonListMembershipPropagatesNull"/> is true. True where the
    /// membership is NULL for a list that holds a null and not the value sought, where CEL's
    /// <c>"a" in [null, "b"]</c> is false: PostgreSQL's <c>= ANY</c>, BigQuery's
    /// <c>IN UNNEST</c> and Spark's <c>array_contains</c> (conformance SPEC.md, "NULL columns").
    /// The default is false.
    /// </summary>
    bool CoalescesJsonListMembership { get; }

    // --- NULL columns (conformance SPEC.md, "NULL columns", "NULL list columns") ---

    /// <summary>
    /// Writes <c>lhs == rhs</c>, or with <paramref name="negate"/> <c>lhs != rhs</c>, giving true
    /// or false where an operand is NULL: a NULL column is CEL's <c>null</c>, and
    /// <c>null != "a"</c> is true, <c>null == "a"</c> false. The converter writes through it
    /// <c>!=</c> of a column (a variable, a column of a row-typed variable, or the element of a
    /// comprehension over a list of scalars) and a literal, a parameter or another column
    /// wherever it is, and <c>==</c> away from the top of a condition. The default
    /// (<see cref="DialectBase"/>) is <c>x IS [NOT] DISTINCT FROM v</c> (PostgreSQL, DuckDB,
    /// BigQuery); MySQL and Spark write <c>x &lt;=&gt; v</c> and <c>NOT (x &lt;=&gt; v)</c>, SQLite
    /// <c>x IS v</c> and <c>x IS NOT v</c>. OpenSearch is not asked: the converter writes
    /// <c>NOT x = v</c> there.
    /// </summary>
    void WriteNullSafeComparison(StringBuilder w, bool negate, SqlWriter writeLhs, SqlWriter writeRhs);

    /// <summary>
    /// Whether membership of an element in a list literal (<see cref="WriteArrayMembership"/>)
    /// is already false for a NULL element, as CEL's <c>null in ["a"]</c> is. Where it is false
    /// the converter writes the membership of a column away from the top of a condition as
    /// <c>CASE WHEN x IS NULL THEN FALSE ELSE &lt;membership&gt; END</c>. The default is false;
    /// MySQL (<c>JSON_OVERLAPS(JSON_ARRAY(x), ...)</c>) is true.
    /// </summary>
    bool ArrayMembershipIsNullSafe { get; }

    /// <summary>
    /// Writes the length of a list column, <c>size(list)</c>: NULL for a NULL column, on which
    /// CEL's <c>size()</c> fails, and 0 for an empty list, so with no <c>COALESCE(..., 0)</c>.
    /// The default is <see cref="WriteArrayLength"/> of one dimension, right where that writes
    /// no <c>COALESCE</c> (BigQuery <c>ARRAY_LENGTH</c>); PostgreSQL writes <c>CARDINALITY(x)</c>,
    /// MySQL <c>JSON_LENGTH(x)</c>, SQLite <c>json_array_length(x)</c>, DuckDB
    /// <c>array_length(x)</c> and Spark <c>size(x)</c>.
    /// </summary>
    void WriteListLength(StringBuilder w, SqlWriter writeExpr);

    /// <summary>
    /// Whether a list column may be NULL. Where it may, <c>all()</c> over it is guarded,
    /// <c>CASE WHEN x IS NOT NULL THEN ... END</c>, wherever it is, and <c>exists()</c>,
    /// <c>exists_one()</c> and (see <see cref="ListMembershipPropagatesNull"/>) membership away
    /// from the top of a condition. The default is true; BigQuery, which stores a NULL array as
    /// an empty one, is false.
    /// </summary>
    bool ListColumnsMayBeNull { get; }

    /// <summary>
    /// Whether membership in a list column is already NULL for a NULL column, so that it needs
    /// no guard. The default is false (SQLite's <c>x IN (SELECT value FROM json_each(NULL))</c>
    /// and DuckDB's <c>x = ANY(NULL)</c> are false); PostgreSQL (<c>= ANY</c>), MySQL
    /// (<c>JSON_OVERLAPS</c>) and Spark (<c>array_contains</c>) are true.
    /// </summary>
    bool ListMembershipPropagatesNull { get; }

    /// <summary>
    /// Whether a JSON value sought in a list held in JSON is written by
    /// <see cref="WriteJsonValueMembership"/> rather than by the JSON list's own membership. The
    /// default (<see cref="DialectBase"/>) is false. MySQL is true: <c>v MEMBER OF(list)</c> is
    /// NULL where the value is missing, and <c>JSON_OVERLAPS(JSON_ARRAY(v), list)</c> false
    /// (conformance SPEC.md, "Missing keys and JSON null").
    /// </summary>
    bool JsonValueMembershipInJsonLists { get; }

    /// <summary>
    /// Whether <c>TRUE IN (SELECT p FROM &lt;elements&gt;)</c> and <c>FALSE NOT IN (...)</c>, the
    /// forms of <c>exists()</c> and <c>all()</c> over a list of objects (conformance SPEC.md,
    /// "Missing keys and JSON null"), are written <c>(&lt;form&gt;) = TRUE</c>, except in the two
    /// positions the conformance suite asserts, <c>TRUE IN</c> directly under <c>NOT</c> and
    /// <c>FALSE NOT IN</c> at the top of the condition, and inside the <c>CASE</c> of a guarded
    /// list. MySQL 8.0 and 8.4 turn the bare forms over a correlated <c>JSON_TABLE</c> into a
    /// semijoin that selects nothing elsewhere: <c>NOT (FALSE NOT IN (...))</c>. The default
    /// (<see cref="DialectBase"/>) is false; MySQL is true.
    /// </summary>
    bool CompareAnyOfSubquery { get; }

    /// <summary>
    /// Writes a JSON value whose CEL type is <c>uint</c>, a value of a <c>map&lt;string,uint&gt;</c>
    /// variable, cast to an exact type wherever it is, compared, sought or an operand of
    /// arithmetic: it may be as large as 2^64 - 1, which a <c>DOUBLE</c> rounds and a signed
    /// 64-bit integer does not hold (conformance SPEC.md, "JSON uints"). One term. The default is
    /// <c>CAST(v AS NUMERIC)</c> (PostgreSQL, BigQuery); MySQL writes <c>UNSIGNED</c>, DuckDB
    /// <c>UBIGINT</c>, Spark <c>DECIMAL(20, 0)</c>; SQLite, whose <c>json_extract</c> gives a
    /// <c>REAL</c> above 2^63 - 1, and OpenSearch, whose SQL plugin cannot resolve an
    /// <c>unsigned_long</c> field, throw "Unsupported dialect feature".
    /// </summary>
    void WriteJsonUint(StringBuilder w, SqlWriter writeValue);

    /// <summary>
    /// The infix operator of CEL's <c>/</c> with a JSON uint operand (<see cref="WriteJsonUint"/>),
    /// or null to write it with <see cref="WriteIntDivision"/>. The default is
    /// <see cref="IntDivisionOperator"/>; PostgreSQL answers null, as its <c>/</c> of two
    /// <c>NUMERIC</c>s does not truncate and <c>DIV(a, b)</c> does (16 and 17).
    /// </summary>
    string? JsonUintDivisionOperator { get; }

    /// <summary>
    /// Whether CEL's <c>/</c> with a JSON uint operand has a form. The default is true; Spark
    /// answers false, as its <c>div</c> of a <c>DECIMAL</c> is a <c>BIGINT</c>, which wraps
    /// around above 2^63 - 1, and the conversion fails with "Unsupported dialect feature".
    /// </summary>
    bool SupportsJsonUintDivision { get; }

    /// <summary>
    /// Writes a uint literal. The default writes its digits; BigQuery, whose <c>INT64</c> literal
    /// stops at 2^63 - 1, writes a larger one as <c>NUMERIC '...'</c> (conformance SPEC.md, "JSON
    /// uints").
    /// </summary>
    void WriteUintLiteral(StringBuilder w, ulong value);

    /// <summary>
    /// Whether <see cref="WriteListConcat"/> takes a NULL list as an empty one, so that a
    /// concatenation is written <c>CASE WHEN T(a) AND T(b) THEN a || b END</c>, <c>T</c> the NULL
    /// test of a list (conformance SPEC.md, "NULL lists in a concatenation"). The default is
    /// false; PostgreSQL answers true, <c>ARRAY['a'] || NULL::text[]</c> being <c>{a}</c>.
    /// </summary>
    bool ConcatenationTakesNullAsEmpty { get; }

    /// <summary>
    /// Whether a <c>map()</c> or <c>filter()</c> that is an operand of list concatenation, or a
    /// branch of a conditional that is one, is guarded in place,
    /// <c>CASE WHEN T(r) THEN &lt;form&gt; END</c>, <c>r</c> its source list: its subquery over a
    /// NULL list gives an empty list, which the concatenation would join (conformance SPEC.md,
    /// "NULL lists in a concatenation"). The default is false; MySQL and DuckDB answer true.
    /// </summary>
    bool GuardsConcatenationAggregates { get; }

    /// <summary>
    /// Whether <see cref="WriteListConcat"/> is a function whose operands are arguments, written
    /// without parentheses of their own. The default is false; MySQL
    /// (<c>JSON_MERGE_PRESERVE(a, b)</c>) answers true.
    /// </summary>
    bool ListConcatIsFunction { get; }

    /// <summary>
    /// Whether membership in a repeated JSON field of a row-typed variable (<c>product.notes</c>)
    /// away from the top of a condition is guarded, <c>CASE WHEN &lt;field&gt; IS NOT NULL THEN
    /// ... END</c>, because its form is false, not NULL, for a NULL field (conformance SPEC.md,
    /// "NULL list columns"). The default is true (PostgreSQL's <c>= ANY(ARRAY(SELECT ...))</c>,
    /// SQLite's and DuckDB's subqueries, BigQuery's <c>IN UNNEST</c>); MySQL
    /// (<c>JSON_OVERLAPS</c>) and Spark (<c>array_contains</c>) answer false.
    /// </summary>
    bool JsonColumnMembershipNeedsGuard { get; }

    /// <summary>
    /// Whether a list may hold lists (<c>list&lt;list&lt;string&gt;&gt;</c>, or <c>map()</c> with a
    /// list for each element). The default is true; BigQuery answers false, as it has no array of
    /// arrays, and the conversion of such a list fails there with "Unsupported dialect feature"
    /// (conformance SPEC.md, "Lists of lists").
    /// </summary>
    bool SupportsListsOfLists { get; }

    /// <summary>
    /// Writes the length of a list column whose elements are lists, <c>size(matrix)</c>: the
    /// number of inner lists, NULL for a NULL column (conformance SPEC.md, "Lists of lists"). The
    /// default is <see cref="WriteListLength"/>; PostgreSQL, whose <c>CARDINALITY</c> counts every
    /// scalar of a multidimensional array and whose <c>ARRAY_LENGTH(x, 1)</c> is NULL for an
    /// empty one, writes <c>COALESCE(ARRAY_LENGTH(x, 1), CARDINALITY(x))</c>.
    /// </summary>
    void WriteNestedListLength(StringBuilder w, SqlWriter writeExpr);

    /// <summary>
    /// Writes an accessor of a duration <c>d</c>: its whole number of hours (<paramref name="part"/>
    /// <c>HOUR</c>), minutes (<c>MINUTE</c>), seconds (<c>SECOND</c>) or milliseconds
    /// (<c>MILLISECOND</c>), truncated toward zero, not a field of it (conformance SPEC.md,
    /// "Duration accessors"). The default is PostgreSQL's and DuckDB's
    /// <c>TRUNC(EXTRACT(EPOCH FROM d) / 60)</c>, <c>TRUNC(EXTRACT(EPOCH FROM d))</c> for seconds
    /// and <c>TRUNC(EXTRACT(EPOCH FROM d) * 1000)</c> for milliseconds. <paramref name="compound"/>
    /// is true where <c>d</c> is an operator expression (<c>updated_at - created_at</c>), which a
    /// form that adds it to something parenthesizes. Called only where
    /// <see cref="HasIntervalValues"/> is true; elsewhere the converter refuses the accessor.
    /// </summary>
    void WriteDurationTotal(StringBuilder w, string part, SqlWriter writeDuration, bool compound);

    /// <summary>
    /// Whether <see cref="WriteDurationTotal"/> has an operator at its top level, so that as an
    /// operand of arithmetic it is parenthesized. The default is false; Spark's <c>... div n</c> is.
    /// </summary>
    bool DurationTotalHasTopLevelOperator { get; }

    /// <summary>
    /// Whether <see cref="WriteDurationTotal"/> is of an integer type. The default is false
    /// (<c>TRUNC</c> of PostgreSQL's <c>numeric</c> and DuckDB's <c>DOUBLE</c>), so that in an
    /// operand of integer <c>/</c> or <c>%</c> it is cast to the integer type; BigQuery's
    /// <c>DIV</c> and Spark's <c>div</c> answer true.
    /// </summary>
    bool DurationTotalIsInteger { get; }

    /// <summary>
    /// Writes element <paramref name="index"/> (from 0) of the list at <paramref name="path"/> (at
    /// least one key) inside the JSON value <paramref name="writeBase"/> writes, as text: the
    /// index is a step of the path (conformance SPEC.md, "JSON lists"). The default is
    /// PostgreSQL's <c>doc-&gt;'labels'-&gt;&gt;0</c>.
    /// </summary>
    void WriteJsonListIndex(StringBuilder w, SqlWriter writeBase, IReadOnlyList<string> path, long index);
}
