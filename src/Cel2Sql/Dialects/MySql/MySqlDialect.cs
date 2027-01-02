using System.Globalization;
using System.Text;
using Cel2Sql.Errors;

namespace Cel2Sql.Dialects.MySql;

/// <summary>
/// MySQL dialect implementation.
/// Implements the <see cref="IDialect"/> interface for MySQL-specific SQL generation.
///
/// <para>Ported from the Go <c>dialect/mysql/dialect.go</c> implementation.</para>
/// </summary>
public sealed class MySqlDialect : DialectBase, IIndexAdvisor
{
    public MySqlDialect()
    {
    }

    public override DialectName Name => DialectName.MySql;

    // --- Literals ---

    /// <summary>Writes a MySQL string literal, escaping backslashes and quotes.</summary>
    public override void WriteStringLiteral(StringBuilder w, string value)
    {
        w.Append('\'').Append(EscapeStringLiteral(value)).Append('\'');
    }

    /// <summary>
    /// Escapes a value for use inside a single-quoted MySQL string literal.
    /// MySQL treats a backslash inside a quoted string as an escape character unless the
    /// <c>NO_BACKSLASH_ESCAPES</c> SQL mode is enabled, which it is not by default. A value
    /// ending in a backslash would otherwise swallow the quote that follows it and let the
    /// rest of the value run on as SQL, so backslashes are doubled before the quote itself
    /// is escaped.
    /// </summary>
    internal static string EscapeStringLiteral(string value)
    {
        return value.Replace("\\", "\\\\").Replace("'", "''");
    }

    public override void WriteBytesLiteral(StringBuilder w, byte[] value)
    {
        w.Append("X'");
        w.Append(Convert.ToHexString(value).ToLowerInvariant());
        w.Append('\'');
    }

    public override void WriteParamPlaceholder(StringBuilder w, int paramIndex)
    {
        w.Append('?');
    }

    // --- Operators ---

    public override void WriteStringConcat(StringBuilder w, SqlWriter writeLhs, SqlWriter writeRhs)
    {
        w.Append("CONCAT(");
        writeLhs();
        w.Append(", ");
        writeRhs();
        w.Append(')');
    }

    /// <summary>
    /// <c>x REGEXP 'p'</c>, or <c>REGEXP_LIKE(x, 'p', 'i')</c> for a pattern that began with
    /// <c>(?i)</c>. <c>REGEXP</c> follows the column's collation, so without the <c>'i'</c>
    /// match type a case-sensitive column would match case-sensitively.
    /// </summary>
    public override void WriteRegexMatch(StringBuilder w, SqlWriter writeTarget, string pattern, bool caseInsensitive)
    {
        if (caseInsensitive)
        {
            w.Append("REGEXP_LIKE(");
            writeTarget();
            w.Append(", ");
            WriteStringLiteral(w, pattern);
            w.Append(", 'i')");
            return;
        }
        writeTarget();
        w.Append(" REGEXP ");
        WriteStringLiteral(w, pattern);
    }

    public override void WriteRegexMatchDynamic(StringBuilder w, SqlWriter writeTarget, SqlWriter writePattern)
    {
        writeTarget();
        w.Append(" REGEXP ");
        writePattern();
    }

    public override void WriteLikeEscape(StringBuilder w)
    {
        w.Append(" ESCAPE '\\\\'");
    }

    public override void WriteArrayMembership(StringBuilder w, SqlWriter writeElem, SqlWriter writeArray)
    {
        w.Append("JSON_OVERLAPS(JSON_ARRAY(");
        writeElem();
        w.Append("), ");
        writeArray();
        w.Append(')');
    }

    /// <summary>
    /// <c>v MEMBER OF(list)</c>: NULL for a NULL <c>v</c>, a key the document lacks, where
    /// <see cref="WriteArrayMembership"/>'s <c>JSON_OVERLAPS(JSON_ARRAY(v), list)</c> is false,
    /// since <c>JSON_ARRAY(NULL)</c> is <c>[null]</c>, and its <c>NOT</c> would select the
    /// document (conformance SPEC.md, "A JSON value in a list"). A column keeps
    /// <c>JSON_OVERLAPS</c>: its NULL is CEL's <c>null</c>, which is in no such list.
    /// </summary>
    public override void WriteJsonValueMembership(StringBuilder w, SqlWriter writeElem, SqlWriter writeArray)
    {
        writeElem();
        w.Append(" MEMBER OF(");
        writeArray();
        w.Append(')');
    }

    /// <summary>
    /// <c>JSON_MERGE_PRESERVE(a, b)</c>: MySQL lists are JSON arrays, and <c>||</c> is a
    /// logical OR there, not concatenation.
    /// </summary>
    public override void WriteListConcat(StringBuilder w, SqlWriter writeLhs, SqlWriter writeRhs)
    {
        w.Append("JSON_MERGE_PRESERVE(");
        writeLhs();
        w.Append(", ");
        writeRhs();
        w.Append(')');
    }

    // --- Type Casting ---

    public override void WriteJsonNumber(StringBuilder w, SqlWriter writeValue)
    {
        w.Append('(');
        writeValue();
        w.Append(") + 0");
    }

    /// <summary><c>CONCAT(p, '%')</c>: <c>||</c> is a logical OR on MySQL.</summary>
    public override void WriteLikePatternConcat(StringBuilder w, SqlWriter writeLhs, SqlWriter writeRhs)
    {
        w.Append("CONCAT(");
        writeLhs();
        w.Append(", ");
        writeRhs();
        w.Append(')');
    }

    public override void WriteTypeName(StringBuilder w, string celTypeName)
    {
        switch (celTypeName)
        {
            case "bool":
                w.Append("UNSIGNED");
                break;
            case "bytes":
                w.Append("BINARY");
                break;
            case "double":
                // DECIMAL alone is DECIMAL(10, 0), which rounds: CAST('1.5' AS DECIMAL) is 2.
                // DOUBLE as a cast target needs MySQL 8.0.17 or later (conformance SPEC.md,
                // "double()").
                w.Append("DOUBLE");
                break;
            case "int":
                w.Append("SIGNED");
                break;
            case "string":
                w.Append("CHAR");
                break;
            case "uint":
                w.Append("UNSIGNED");
                break;
            default:
                w.Append(celTypeName.ToUpperInvariant());
                break;
        }
    }

    public override void WriteEpochExtract(StringBuilder w, SqlWriter writeExpr)
    {
        w.Append("UNIX_TIMESTAMP(");
        writeExpr();
        w.Append(')');
    }

    /// <summary>
    /// <c>CAST(x AS DATETIME(6))</c>: the form of a value known only when the query runs, such
    /// as a string that is not a literal, keeps up to six digits of a fraction of a second, which
    /// <c>DATETIME</c>, <c>DATETIME(0)</c>, would round, and compares by value with a whole second
    /// (conformance SPEC.md, "Timestamp literals"). MySQL reads the <c>T</c> and the <c>Z</c> of an
    /// ISO 8601 string, with warning 1292 for the <c>Z</c>, which strict mode makes an error in
    /// <c>UPDATE</c>, <c>DELETE</c> and <c>INSERT ... SELECT</c>.
    /// </summary>
    /// <summary>
    /// False: MySQL has no interval value (<c>INTERVAL 10 SECOND &gt; INTERVAL 9 SECOND</c> is a
    /// syntax error), and <c>updated_at - created_at</c> is a number made of the digits of each value.
    /// </summary>
    public override bool HasIntervalValues => false;

    /// <summary>
    /// <c>TIMESTAMP '1970-01-01 00:00:00' + INTERVAL n SECOND</c> (conformance SPEC.md,
    /// "Timestamps from numbers"): the UTC instant in any session <c>time_zone</c>, and right for
    /// a negative <c>n</c>, where <c>FROM_UNIXTIME(n)</c> is neither. <c>n</c> is the quantity of
    /// the <c>INTERVAL</c>, which MySQL reads whole (<c>INTERVAL age * 60 SECOND</c>); it is an
    /// expression of <c>+</c>, which a move by a duration follows from the left.
    /// </summary>
    public override void WriteTimestampFromSeconds(StringBuilder w, SqlWriter writeSeconds)
    {
        w.Append("TIMESTAMP '1970-01-01 00:00:00' + INTERVAL ");
        writeSeconds();
        w.Append(" SECOND");
    }

    /// <summary>
    /// Refused: MySQL has no interval value, and <c>CASE ... THEN INTERVAL 1 HOUR ... END</c> is
    /// a syntax error (conformance SPEC.md, "Durations"). Only a duration literal moves a
    /// timestamp, through <see cref="DialectBase.WriteTimestampArithmetic"/>.
    /// </summary>
    public override void WriteTimestampMoveByValue(StringBuilder w, string op, SqlWriter writeTs, SqlWriter writeDur) =>
        throw ConversionException.Of(ErrorMessages.UnsupportedDialectFeature,
            "a timestamp moved by a duration that is not a literal is not supported in the mysql dialect");

    /// <summary>True: <c>JSON_ARRAYAGG</c> over no rows is NULL.</summary>
    public override bool EmptyListComprehensionIsNull => true;

    /// <summary><c>DIV</c>, which truncates; <c>/</c> gives a <c>DECIMAL</c> (SPEC.md, "Integer division").</summary>
    public override string? IntDivisionOperator => "DIV";

    public override void WriteTimestampCast(StringBuilder w, SqlWriter writeExpr)
    {
        w.Append("CAST(");
        writeExpr();
        w.Append(" AS DATETIME(6))");
    }

    /// <summary>
    /// <c>CAST(s AS DATETIME)</c> for a whole second, or a fraction of zeros only, and
    /// <c>CAST(s AS DATETIME(6))</c> for a fraction of up to six digits: <c>DATETIME</c> is
    /// <c>DATETIME(0)</c>, which rounds the fraction, <c>07.500</c> to <c>08</c> (conformance
    /// SPEC.md, "Timestamp literals").
    /// </summary>
    public override void WriteTimestampLiteral(StringBuilder w, string literal, SqlWriter writeLiteral)
    {
        w.Append("CAST(");
        writeLiteral();
        w.Append(TimestampFraction.Digits(literal) == 0 ? " AS DATETIME)" : " AS DATETIME(6))");
    }

    // --- Arrays ---

    public override void WriteArrayLiteralOpen(StringBuilder w)
    {
        w.Append("JSON_ARRAY(");
    }

    public override void WriteArrayLiteralClose(StringBuilder w)
    {
        w.Append(')');
    }

    /// <summary><c>JSON_LENGTH(x)</c>: NULL for a NULL list, 0 for an empty one.</summary>
    public override void WriteListLength(StringBuilder w, SqlWriter writeExpr)
    {
        w.Append("JSON_LENGTH(");
        writeExpr();
        w.Append(')');
    }

    /// <summary>True: <c>JSON_OVERLAPS(JSON_ARRAY(x), NULL)</c> is NULL.</summary>
    public override bool ListMembershipPropagatesNull => true;

    /// <summary>True: <c>JSON_OVERLAPS(JSON_ARRAY(NULL), list)</c> is false for a list of values.</summary>
    public override bool ArrayMembershipIsNullSafe => true;

    /// <summary><c>x &lt;=&gt; v</c> and <c>NOT (x &lt;=&gt; v)</c>.</summary>
    public override void WriteNullSafeComparison(StringBuilder w, bool negate, SqlWriter writeLhs, SqlWriter writeRhs) =>
        WriteSpaceshipComparison(w, negate, writeLhs, writeRhs);

    /// <summary>Writes <c>x &lt;=&gt; v</c>, or <c>NOT (x &lt;=&gt; v)</c> with <paramref name="negate"/>; Spark shares it.</summary>
    internal static void WriteSpaceshipComparison(StringBuilder w, bool negate, SqlWriter writeLhs, SqlWriter writeRhs)
    {
        if (negate) w.Append("NOT (");
        writeLhs();
        w.Append(" <=> ");
        writeRhs();
        if (negate) w.Append(')');
    }

    public override void WriteArrayLength(StringBuilder w, int dimension, SqlWriter writeExpr)
    {
        w.Append("COALESCE(JSON_LENGTH(");
        writeExpr();
        w.Append("), 0)");
    }

    public override void WriteListIndex(StringBuilder w, SqlWriter writeArray, SqlWriter writeIndex)
    {
        w.Append("JSON_EXTRACT(");
        writeArray();
        w.Append(", CONCAT('$[', ");
        writeIndex();
        w.Append(", ']'))");
    }

    public override void WriteListIndexConst(StringBuilder w, SqlWriter writeArray, long index)
    {
        w.Append("JSON_EXTRACT(");
        writeArray();
        w.Append(", '$[").Append(index).Append("]')");
    }

    public override void WriteEmptyTypedArray(StringBuilder w, string typeName)
    {
        w.Append("JSON_ARRAY()");
    }

    /// <summary>
    /// <c>l-&gt;&gt;'$[0]'</c> for a list column, <c>JSON_UNQUOTE(JSON_EXTRACT(l, '$[0]'))</c> for
    /// any other list (<c>-&gt;&gt;</c> is allowed only after a column): <c>JSON_EXTRACT</c> of a
    /// string element keeps its quotes, and <c>CONCAT</c> of it gave <c>"a"Alice</c> (8.0, 8.4).
    /// </summary>
    public override void WriteStringListIndexConst(StringBuilder w, SqlWriter writeArray, long index, bool column)
    {
        if (column)
        {
            writeArray();
            w.Append("->>'$[").Append(index).Append("]'");
            return;
        }
        w.Append("JSON_UNQUOTE(");
        WriteListIndexConst(w, writeArray, index);
        w.Append(')');
    }

    /// <summary><c>JSON_UNQUOTE(JSON_EXTRACT(l, CONCAT('$[', i, ']')))</c>.</summary>
    public override void WriteStringListIndex(StringBuilder w, SqlWriter writeArray, SqlWriter writeIndex)
    {
        w.Append("JSON_UNQUOTE(");
        WriteListIndex(w, writeArray, writeIndex);
        w.Append(')');
    }

    // --- JSON ---

    public override void WriteJsonFieldAccess(StringBuilder w, SqlWriter writeBase, string fieldName, bool isFinal)
    {
        writeBase();
        string escapedField = EscapeJsonFieldName(fieldName);
        if (isFinal)
        {
            w.Append("->>'$.").Append(escapedField).Append('\'');
        }
        else
        {
            w.Append("->'$.").Append(escapedField).Append('\'');
        }
    }

    /// <summary>
    /// <c>CASE JSON_TYPE(X) WHEN 'ARRAY' THEN ... WHEN 'OBJECT' THEN 'q' MEMBER OF(JSON_KEYS(X)) END</c>:
    /// <c>JSON_KEYS</c> gives the keys as they are, so the key is never written into a path.
    /// </summary>
    public override void WriteJsonDynMembership(StringBuilder w, bool isJsonb, SqlWriter writeRoot, IReadOnlyList<string> path,
        SqlWriter writeJson, SqlWriter writeListForm, SqlWriter writeKey, bool mapOnly, bool coalesce,
        string? element, JsonSought sought, bool top) =>
        WriteJsonDynCase(w, () =>
        {
            w.Append("JSON_TYPE(");
            writeJson();
            w.Append(')');
        }, "ARRAY", "OBJECT", writeListForm, () =>
        {
            writeKey();
            w.Append(" MEMBER OF(JSON_KEYS(");
            writeJson();
            w.Append("))");
        }, writeKey, mapOnly, coalesce, sought, top, nullColumnCase: true, guardsFailingKey: false);

    /// <summary>
    /// <c>JSON_OVERLAPS(JSON_ARRAY(v), X)</c>, which compares JSON values: true for a NULL
    /// <c>v</c> and a list holding a JSON null, false for <c>JSON_ARRAY('1')</c> and <c>[1]</c>.
    /// </summary>
    /// <summary>True: <c>JSON_OVERLAPS(JSON_ARRAY(NULL), '[null]')</c> is true.</summary>
    public override bool JsonListMembershipOfNullIsTrueForNull => true;

    public override void WriteJsonListMembershipTyped(StringBuilder w, bool isJsonb, JsonSought sought, SqlWriter writeValue, SqlWriter writeJson)
    {
        if (sought == JsonSought.BoolValue)
        {
            // MySQL's bool is an int, and JSON_ARRAY(1) matches [1], not [true]: the value is
            // made a JSON boolean, NULL staying NULL, JSON_ARRAY(NULL) being [null].
            WriteJsonArrayMembership(w, "", () =>
            {
                w.Append("CAST(CASE ");
                writeValue();
                w.Append(" WHEN TRUE THEN 'true' WHEN FALSE THEN 'false' END AS JSON)");
            }, writeJson);
            return;
        }
        WriteJsonArrayMembership(w, "", writeValue, writeJson);
    }

    public override void WriteJsonExistence(StringBuilder w, bool isJsonb, string fieldName, SqlWriter writeBase)
    {
        string escapedField = EscapeJsonFieldName(fieldName);
        w.Append("JSON_CONTAINS_PATH(");
        writeBase();
        w.Append(", 'one', '$.").Append(escapedField).Append("')");
    }

    public override void WriteJsonArrayElements(StringBuilder w, bool isJsonb, bool asText, SqlWriter writeExpr)
    {
        // A TEXT column is NULL for an element that is an object; a JSON column keeps it.
        w.Append("JSON_TABLE(");
        writeExpr();
        w.Append(asText ? ", '$[*]' COLUMNS(`$value` TEXT PATH '$'))" : ", '$[*]' COLUMNS(`$value` JSON PATH '$'))");
    }

    /// <summary>
    /// MySQL allows <c>-&gt;</c> and <c>-&gt;&gt;</c> only directly after a column, so a nested
    /// access is one path: <c>col-&gt;&gt;'$.a.b'</c>.
    /// </summary>
    public override void WriteJsonPathAccess(StringBuilder w, SqlWriter writeBase, IReadOnlyList<string> path, bool isFinal)
    {
        if (path.Count == 0)
        {
            throw new ArgumentException("A JSON path needs at least one key.", nameof(path));
        }
        WriteArrayGuarded(w, writeBase, path, false, () => WriteRawPathAccess(w, writeBase, path, isFinal));
    }

    /// <summary>
    /// MySQL reads <c>[0]</c> of a value that is not an array as the value itself, where CEL
    /// fails, so a read of a path in which a list index has more steps after it is made only
    /// where each such list is an array: <c>CASE WHEN JSON_TYPE(tree-&gt;'$.rows') = 'ARRAY' THEN
    /// &lt;read&gt; END</c> (conformance SPEC.md, "A chain after a list index"), a list index
    /// that is the last step of the read too (suite v0.34.0). <paramref name="moreAfter"/> is
    /// no longer used.
    /// </summary>
    private static void WriteArrayGuarded(StringBuilder w, SqlWriter writeBase, IReadOnlyList<string> path, bool moreAfter, Action read)
    {
        if (!HasArrayTests(path, moreAfter))
        {
            read();
            return;
        }
        w.Append("CASE WHEN ");
        WriteArrayTests(w, writeBase, path, moreAfter);
        w.Append(" THEN ");
        read();
        w.Append(" END");
    }

    private static bool HasArrayTests(IReadOnlyList<string> path, bool moreAfter)
    {
        for (int i = 0; i < path.Count; i++)
        {
            if (IsJsonIndexStep(path[i])) return true;
        }
        return false;
    }

    // JSON_TYPE(x->'$.rows') = 'ARRAY' AND ..., for each list the path indexes, the last step
    // too: MySQL reads [0] of a value that is not an array as the value itself (8.0 and 8.4).
    private static void WriteArrayTests(StringBuilder w, SqlWriter writeBase, IReadOnlyList<string> path, bool moreAfter)
    {
        bool first = true;
        for (int i = 0; i < path.Count; i++)
        {
            if (!IsJsonIndexStep(path[i])) continue;
            if (!first) w.Append(" AND ");
            first = false;
            w.Append("JSON_TYPE(");
            if (i > 0)
            {
                WriteRawPathAccess(w, writeBase, path.Take(i).ToList(), isFinal: false);
            }
            else
            {
                writeBase();
            }
            w.Append(") = 'ARRAY'");
        }
    }

    // x->'$.a.b', x->>'$.a.b' as text; with a computed index, whose path is an expression that
    // -> does not take, JSON_EXTRACT(x, CONCAT('$.rows[', K, '].a.b')), in JSON_UNQUOTE as text.
    private static void WriteRawPathAccess(StringBuilder w, SqlWriter writeBase, IReadOnlyList<string> path, bool isFinal)
    {
        if (HasJsonComputedIndexStep(path))
        {
            if (isFinal) w.Append("JSON_UNQUOTE(");
            w.Append("JSON_EXTRACT(");
            writeBase();
            w.Append(", ");
            WriteJsonPathString(w, path, EscapeJsonFieldName, "CONCAT");
            w.Append(')');
            if (isFinal) w.Append(')');
            return;
        }
        writeBase();
        w.Append(isFinal ? "->>'$" : "->'$");
        AppendJsonSteps(w, path, EscapeJsonFieldName);
        w.Append('\'');
    }

    /// <summary>
    /// <c>JSON_LENGTH(x)</c>: the length of an empty JSON array is 0, so there is no COALESCE, which would make
    /// a missing list 0 (conformance SPEC.md, "Missing keys and JSON null").
    /// </summary>
    public override void WriteJsonArrayLength(StringBuilder w, bool isJsonb, SqlWriter writeExpr)
    {
        w.Append("JSON_LENGTH(");
        writeExpr();
        w.Append(')');
    }

    /// <summary>
    /// <c>JSON_TYPE(x-&gt;'$.a.b') = 'NULL'</c>. <c>-&gt;&gt;</c> gives the text <c>null</c> for a
    /// JSON null; the JSON type tells it from every string, and is NULL for a missing key
    /// (conformance SPEC.md, "Missing keys and JSON null").
    /// </summary>
    /// <summary><c>JSON_TYPE(x-&gt;'$.k[0]') = 'NULL'</c>.</summary>
    public override void WriteJsonListIndexNullTest(StringBuilder w, bool isJsonb, SqlWriter writeBase, IReadOnlyList<string> path, long index)
    {
        w.Append("JSON_TYPE(");
        WriteArrayGuarded(w, writeBase, new List<string>(path) { JsonIndexStep(index) }, true, () =>
        {
            writeBase();
            w.Append("->'").Append(JsonIndexPath(path, index, EscapeJsonFieldName)).Append('\'');
        });
        w.Append(") = 'NULL'");
    }

    public override void WriteJsonNullTest(StringBuilder w, bool isJsonb, SqlWriter writeBase, IReadOnlyList<string> path)
    {
        w.Append("JSON_TYPE(");
        WriteJsonPathAccess(w, writeBase, path, isFinal: false);
        w.Append(") = 'NULL'");
    }

    /// <summary>
    /// True: <c>JSON_OVERLAPS(JSON_ARRAY(x), list)</c> is NULL for a NULL list, and
    /// <c>v MEMBER OF(list)</c> for a NULL <c>v</c> or list.
    /// </summary>
    public override bool JsonListMembershipPropagatesNull => true;

    /// <summary>True: a JSON value sought in a JSON list is <c>v MEMBER OF(list)</c>.</summary>
    public override bool JsonValueMembershipInJsonLists => true;

    /// <summary>
    /// True: MySQL 8.0 and 8.4 make a semijoin of <c>TRUE IN (SELECT ... FROM JSON_TABLE(...))</c>
    /// and of <c>NOT (FALSE NOT IN (...))</c> over a correlated <c>JSON_TABLE</c>, which selects
    /// nothing; <c>(&lt;form&gt;) = TRUE</c> runs as written.
    /// </summary>
    public override bool CompareAnyOfSubquery => true;

    /// <summary>True (conformance SPEC.md, "has() where CEL fails").</summary>
    public override bool GuardsJsonKeyPresence => true;

    /// <summary><c>JSON_TYPE(x-&gt;'$.a') = 'OBJECT'</c>, <c>JSON_TYPE(x)</c> for the column itself.</summary>
    public override void WriteJsonIsObject(StringBuilder w, bool isJsonb, SqlWriter writeBase, IReadOnlyList<string> path)
    {
        // Each list the path indexes is tested first, joined with the test of the parent:
        // JSON_TYPE(tree->'$.rows') = 'ARRAY' AND JSON_TYPE(tree->'$.rows[0].a') = 'OBJECT'.
        if (HasArrayTests(path, true))
        {
            WriteArrayTests(w, writeBase, path, true);
            w.Append(" AND ");
        }
        w.Append("JSON_TYPE(");
        if (path.Count == 0)
        {
            writeBase();
        }
        else
        {
            WriteRawPathAccess(w, writeBase, path, isFinal: false);
        }
        w.Append(") = 'OBJECT'");
    }

    public override void WriteJsonExtractPath(StringBuilder w, IReadOnlyList<string> pathSegments, SqlWriter writeRoot) =>
        WriteJsonExtractPath(w, false, pathSegments, writeRoot, parentTested: false);

    /// <summary>
    /// <c>JSON_CONTAINS_PATH(x, 'one', '$.a.b')</c>, guarded as every read of a path with a list
    /// index in it is, unless it stands inside the guard of <see cref="WriteJsonIsObject"/>,
    /// which tests the lists.
    /// </summary>
    public override void WriteJsonExtractPath(StringBuilder w, bool isJsonb, IReadOnlyList<string> pathSegments, SqlWriter writeRoot, bool parentTested)
    {
        if (parentTested)
        {
            WriteContainsPath(w, pathSegments, writeRoot);
            return;
        }
        WriteArrayGuarded(w, writeRoot, pathSegments, false, () => WriteContainsPath(w, pathSegments, writeRoot));
    }

    private static void WriteContainsPath(StringBuilder w, IReadOnlyList<string> pathSegments, SqlWriter writeRoot)
    {
        w.Append("JSON_CONTAINS_PATH(");
        writeRoot();
        w.Append(", 'one', ");
        WriteJsonPathString(w, pathSegments, EscapeJsonFieldName, "CONCAT");
        w.Append(')');
    }

    /// <summary><c>JSON_TYPE(X) = 'NULL'</c>.</summary>
    public override void WriteJsonNullTestOfValue(StringBuilder w, bool isJsonb, SqlWriter writeJson)
    {
        w.Append("JSON_TYPE(");
        writeJson();
        w.Append(") = 'NULL'");
    }

    /// <summary><c>SIGNED</c>.</summary>
    protected override string JsonIndexIntType => "SIGNED";

    /// <summary>
    /// <c>CASE WHEN JSON_TYPE(tree-&gt;'$.n') IN ('INTEGER', 'UNSIGNED INTEGER', 'DOUBLE', 'DECIMAL')
    /// THEN CASE WHEN (tree-&gt;&gt;'$.n') + 0 BETWEEN 0 AND 2147483647 AND ... END END</c>.
    /// </summary>
    public override void WriteJsonIndexOfJsonNumber(StringBuilder w, bool isJsonb, SqlWriter writeBase, IReadOnlyList<string> path) =>
        WriteJsonIndexOfNumber(w, () =>
        {
            w.Append("JSON_TYPE(");
            WriteJsonPathAccess(w, writeBase, path, isFinal: false);
            w.Append(") IN ('INTEGER', 'UNSIGNED INTEGER', 'DOUBLE', 'DECIMAL')");
        }, () =>
        {
            if (HasJsonIndexStep(path))
            {
                // Through a list index, the guarded JSON read unquoted (suite v0.35.0).
                w.Append("JSON_UNQUOTE(");
                WriteJsonPathAccess(w, writeBase, path, isFinal: false);
                w.Append(") + 0");
                return;
            }
            w.Append('(');
            WriteJsonPathAccess(w, writeBase, path, isFinal: true);
            w.Append(") + 0");
        }, "SIGNED");

    /// <summary>
    /// <c>COALESCE(v MEMBER OF(X), CASE WHEN X IS NOT NULL THEN FALSE END)</c> for a value sought that is not a literal: a NULL
    /// column is in no list, where <c>JSON_OVERLAPS(JSON_ARRAY(NULL), X)</c> is true of a list
    /// holding a JSON null.
    /// </summary>
    public override void WriteJsonArrayMembershipOfExpression(StringBuilder w, string jsonFunc, SqlWriter writeElem, SqlWriter writeArray, bool nested = false, bool nullIsFalse = false)
    {
        // JSON_OVERLAPS(JSON_ARRAY(v), X), which is true for a NULL v and a list holding a JSON
        // null, as CEL's null in [null] is; v MEMBER OF(X) is NULL there (conformance SPEC.md,
        // "NULL columns", suite v0.35.0).
        base.WriteJsonArrayMembershipOfExpression(w, jsonFunc, writeElem, writeArray, nested, nullIsFalse);
    }

    public override void WriteJsonArrayMembership(StringBuilder w, string jsonFunc, SqlWriter writeElem, SqlWriter writeArray)
    {
        w.Append("JSON_OVERLAPS(JSON_ARRAY(");
        writeElem();
        w.Append("), ");
        writeArray();
        w.Append(')');
    }

    public override void WriteNestedJsonArrayMembership(StringBuilder w, SqlWriter writeElem, SqlWriter writeArray)
    {
        w.Append("JSON_OVERLAPS(JSON_ARRAY(");
        writeElem();
        w.Append("), ");
        writeArray();
        w.Append(')');
    }

    // --- Timestamps ---

    /// <summary>
    /// <c>INTERVAL n UNIT</c>. MySQL has no <c>MILLISECOND</c> unit (<c>INTERVAL 100
    /// MILLISECOND</c> is a syntax error on 8.0 and 8.4), so a duration in milliseconds is
    /// written in microseconds, <c>INTERVAL 100000 MICROSECOND</c> (conformance SPEC.md,
    /// "Durations").
    /// </summary>
    public override void WriteDuration(StringBuilder w, long value, string unit)
    {
        if (unit == "MILLISECOND")
        {
            value *= 1000;
            unit = "MICROSECOND";
        }
        base.WriteDuration(w, value, unit);
    }

    /// <summary>
    /// MySQL forms of the SQL date and time functions: <c>CAST(s AS DATETIME)</c>,
    /// <c>TIMESTAMP(d, t)</c>, and <c>CONVERT_TZ</c> for a zone (a timestamp is a
    /// <c>DATETIME</c> holding UTC here, as cel2sql's own timestamp literals are). It has no
    /// <c>make_date</c>.
    /// </summary>
    public override void WriteSqlDateTimeFunction(StringBuilder w, SqlDateTimeFunction function, IReadOnlyList<SqlWriter> args)
    {
        switch (function)
        {
            case SqlDateTimeFunction.DateFromParts:
                throw UnsupportedDateTimeFunction(function);
            case SqlDateTimeFunction.DateTime:
                WriteCast(w, args[0], "DATETIME");
                break;
            case SqlDateTimeFunction.DateTimeFromDateAndTime:
                WriteCall(w, "TIMESTAMP", args);
                break;
            case SqlDateTimeFunction.CurrentDateTime:
                w.Append("CONVERT_TZ(UTC_TIMESTAMP(), '+00:00', ");
                args[0]();
                w.Append(')');
                break;
            case SqlDateTimeFunction.TimestampFromDateTime:
                w.Append("CONVERT_TZ(");
                args[0]();
                w.Append(", ");
                args[1]();
                w.Append(", '+00:00')");
                break;
            default:
                base.WriteSqlDateTimeFunction(w, function, args);
                break;
        }
    }

    /// <summary>
    /// MySQL has no boolean type: TRUE is the integer 1 and <c>CAST(TRUE AS CHAR)</c> is
    /// <c>'1'</c>. CEL's <c>string(true)</c> is <c>"true"</c>, so the name is chosen with CASE.
    /// </summary>
    public override void WriteBoolToStringCast(StringBuilder w, SqlWriter writeExpr, bool canBeNull) =>
        WriteBoolNameCase(w, writeExpr, canBeNull);

    /// <summary>
    /// <c>LENGTH()</c> counts bytes on MySQL; <c>CHAR_LENGTH()</c> counts characters, which is
    /// what CEL's <c>size(string)</c> means.
    /// </summary>
    public override void WriteStringLength(StringBuilder w, SqlWriter writeExpr)
    {
        w.Append("CHAR_LENGTH(");
        writeExpr();
        w.Append(')');
    }

    /// <summary>
    /// MySQL has no <c>AT TIME ZONE</c>. With a time zone argument the value is converted
    /// with <c>CONVERT_TZ</c> from UTC, which is what a DATETIME column is taken to hold.
    /// A zone name needs the server's time zone tables; without them CONVERT_TZ returns NULL.
    /// </summary>
    public override void WriteExtract(StringBuilder w, string part, SqlWriter writeExpr, SqlWriter writeTz)
    {
        void WriteValue()
        {
            if (writeTz == null)
            {
                writeExpr();
                return;
            }
            w.Append("CONVERT_TZ(");
            writeExpr();
            w.Append(", '+00:00', ");
            writeTz();
            w.Append(')');
        }

        switch (part)
        {
            case "DOW":
                // DAYOFWEEK is 1 for Sunday; CEL's getDayOfWeek() is 0 for Sunday.
                w.Append("DAYOFWEEK(");
                WriteValue();
                w.Append(") - 1");
                break;
            case "DOY":
                // MySQL's EXTRACT has no day-of-year unit.
                w.Append("DAYOFYEAR(");
                WriteValue();
                w.Append(')');
                break;
            case "MILLISECOND":
                // MySQL's EXTRACT has no millisecond unit; MICROSECOND is the fraction of
                // the second in microseconds.
                w.Append("EXTRACT(MICROSECOND FROM ");
                WriteValue();
                w.Append(") DIV 1000");
                break;
            default:
                w.Append("EXTRACT(").Append(part).Append(" FROM ");
                WriteValue();
                w.Append(')');
                break;
        }
    }

    public override bool ExtractHasTopLevelOperator(string part) => part is "DOW" or "MILLISECOND";

    // --- String Functions ---

    public override void WriteContains(StringBuilder w, SqlWriter writeHaystack, SqlWriter writeNeedle)
    {
        w.Append("LOCATE(");
        writeNeedle();
        w.Append(", ");
        writeHaystack();
        w.Append(") > 0");
    }

    /// <summary>
    /// Unsupported: MySQL has no function that splits a string into an array, and building
    /// JSON text by replacing the delimiter breaks when the delimiter occurs inside an escape
    /// that <c>JSON_QUOTE</c> writes.
    /// </summary>
    public override void WriteSplit(StringBuilder w, SqlWriter writeStr, SqlWriter writeDelim)
    {
        throw ConversionException.Of("Unsupported operation", "string split is not supported in MySQL");
    }

    public override void WriteSplitWithLimit(StringBuilder w, SqlWriter writeStr, SqlWriter writeDelim, long limit)
    {
        throw ConversionException.Of("Unsupported operation", "string split is not supported in MySQL");
    }

    /// <summary>
    /// Unsupported: MySQL has no function that joins the elements of a JSON array.
    /// <c>JSON_UNQUOTE(l)</c> is the JSON text of the list whatever the delimiter, and
    /// <c>GROUP_CONCAT</c> over <c>JSON_TABLE</c> truncates its result at
    /// <c>group_concat_max_len</c> and is NULL for an empty list, whose join is the empty string
    /// (conformance SPEC.md, "Joining a list").
    /// </summary>
    public override void WriteJoin(StringBuilder w, SqlWriter writeArray, SqlWriter writeDelim)
    {
        throw ConversionException.Of(ErrorMessages.UnsupportedDialectFeature, "join() is not supported in MySQL");
    }

    public override void WriteFormat(StringBuilder w, string formatSpec, IReadOnlyList<SqlWriter> writeArgs)
    {
        // MySQL has no printf-style FORMAT(); FORMAT(N, decimals) formats numbers only.
        // Rather than emit incorrect SQL, fail explicitly so callers know to handle
        // the formatting in application code or pick a different dialect.
        throw ConversionException.Of(
            "Unsupported operation",
            "format() is not supported in MySQL: MySQL has no printf-style FORMAT function");
    }

    // --- Comprehensions ---

    public override void WriteUnnest(StringBuilder w, SqlWriter writeSource)
    {
        w.Append("JSON_TABLE(");
        writeSource();
        w.Append(", '$[*]' COLUMNS(`$value` TEXT PATH '$'))");
    }

    /// <summary>
    /// <c>JSON_TABLE(...) AS x</c> names a row whose column <c>`$value`</c> is the element, so
    /// the element is <c>x.`$value`</c>: a name no CEL identifier can be, so a bare column of
    /// the outer row is never taken for it (conformance SPEC.md, "Columns of a loop source").
    /// </summary>
    public override void WriteComprehensionElement(StringBuilder w, string iterVar)
    {
        w.Append(iterVar).Append(".`$value`");
    }

    /// <summary>
    /// A subquery in the argument of JSON_TABLE does not see the row's columns, so a
    /// comprehension over map() or filter() reads their result as a derived table.
    /// </summary>
    public override bool ComprehensionOverListComprehensionNeedsDerivedTable => true;

    /// <summary><c>JSON_TYPE(r.`$value`) = 'ARRAY'</c>.</summary>
    public override void WriteJsonElementIsArray(StringBuilder w, bool isJsonb, string iterVar) =>
        w.Append("JSON_TYPE(").Append(iterVar).Append(".`$value`) = 'ARRAY'");

    /// <summary><c>JSON_TYPE(r.`$value`-&gt;'$[0]') IN ('INTEGER', ...)</c>.</summary>
    public override void WriteJsonElementIndexIsType(StringBuilder w, bool isJsonb, string iterVar, long index, JsonElementKind? kind) =>
        w.Append("JSON_TYPE(").Append(iterVar).Append(".`$value`->'$[").Append(index).Append("]')")
            .Append(kind switch
            {
                JsonElementKind.Number => " IN ('INTEGER', 'UNSIGNED INTEGER', 'DOUBLE', 'DECIMAL')",
                JsonElementKind.String => " = 'STRING'",
                JsonElementKind.Bool => " = 'BOOLEAN'",
                _ => " = 'NULL'",
            });

    /// <summary><c>r.`$value`-&gt;&gt;'$[0]' + 0</c>, <c>(r.`$value`-&gt;&gt;'$[0]' = 'true')</c>.</summary>
    public override void WriteJsonElementIndexAs(StringBuilder w, bool isJsonb, string iterVar, long index, JsonElementKind kind)
    {
        if (kind == JsonElementKind.Bool) w.Append('(');
        w.Append(iterVar).Append(".`$value`->>'$[").Append(index).Append("]'");
        w.Append(kind switch { JsonElementKind.Number => " + 0", JsonElementKind.Bool => " = 'true')", _ => "" });
    }

    /// <summary>
    /// <c>JSON_TYPE(r.`$value`) IN ('INTEGER', 'UNSIGNED INTEGER', 'DOUBLE', 'DECIMAL')</c>,
    /// <c>= 'STRING'</c>, <c>= 'BOOLEAN'</c> (conformance SPEC.md, "Loop elements compared with a value").
    /// </summary>
    public override void WriteJsonElementIsType(StringBuilder w, bool isJsonb, string iterVar, JsonElementKind kind) =>
        w.Append("JSON_TYPE(").Append(iterVar).Append(".`$value`)")
            .Append(kind switch
            {
                JsonElementKind.Number => " IN ('INTEGER', 'UNSIGNED INTEGER', 'DOUBLE', 'DECIMAL')",
                JsonElementKind.String => " = 'STRING'",
                _ => " = 'BOOLEAN'",
            });

    /// <summary><c>JSON_UNQUOTE(r.`$value`) + 0</c>, <c>JSON_UNQUOTE(r.`$value`)</c>, <c>(JSON_UNQUOTE(r.`$value`) = 'true')</c>.</summary>
    public override void WriteJsonElementAs(StringBuilder w, bool isJsonb, string iterVar, JsonElementKind kind)
    {
        if (kind == JsonElementKind.Bool) w.Append('(');
        w.Append("JSON_UNQUOTE(").Append(iterVar).Append(".`$value`)");
        w.Append(kind switch { JsonElementKind.Number => " + 0", JsonElementKind.Bool => " = 'true')", _ => "" });
    }

    /// <summary><c>JSON_UNQUOTE(r.`$value`) = 'true'</c>: the text of a JSON boolean.</summary>
    public override bool WriteJsonElementBoolLiteralComparison(StringBuilder w, bool isJsonb, string iterVar, bool literal, bool equals)
    {
        w.Append("JSON_UNQUOTE(").Append(iterVar).Append(".`$value`)").Append(equals ? " = '" : " != '")
            .Append(literal ? "true" : "false").Append('\'');
        return true;
    }

    /// <summary><c>r.`$value` IS NULL</c>: <c>JSON_TABLE</c> gives SQL NULL for a JSON null element.</summary>
    public override void WriteJsonElementNullTest(StringBuilder w, bool isJsonb, string iterVar, bool negated) =>
        w.Append(iterVar).Append(".`$value`").Append(negated ? " IS NOT NULL" : " IS NULL");


    /// <summary><c>y.value</c>: the derived table of a map() or filter() names its column <c>value</c>.</summary>
    public override void WriteDerivedTableElement(StringBuilder w, string iterVar) =>
        w.Append(iterVar).Append(".value");

    /// <summary><c>y.value</c>, or <c>y.`$value`</c> where the expression reads an outer column named <c>value</c>.</summary>
    public override void WriteDerivedTableElement(StringBuilder w, string iterVar, bool privateColumn) =>
        w.Append(iterVar).Append(privateColumn ? ".`$value`" : ".value");

    /// <summary><c>value</c>, or <c>`$value`</c>: MySQL's column names ignore case, so <c>VALUE</c> is taken too.</summary>
    public override void WriteDerivedTableColumn(StringBuilder w, bool privateColumn) =>
        w.Append(privateColumn ? "`$value`" : "value");

    /// <summary>
    /// <c>JSON_TABLE(doc-&gt;&gt;'$.k', ...) AS v</c>: JSON_TABLE takes the array as JSON text.
    /// </summary>
    public override void WriteJsonArrayComprehensionSource(
        StringBuilder w, bool isJsonb, bool asText, SqlWriter writeJson, SqlWriter writeText, string iterVar)
    {
        WriteJsonArrayElements(w, isJsonb, asText, writeText);
        w.Append(" AS ").Append(iterVar);
    }

    /// <summary>
    /// Not EXISTS: the MySQL 8.x optimizer turns a correlated EXISTS into a
    /// semijoin and loses the correlation to JSON_TABLE, silently matching
    /// nothing (works from 9.x). COUNT comparisons are never transformed.
    /// </summary>
    public override void WriteComprehensionExists(StringBuilder w, SqlWriter writeBody)
    {
        w.Append("(SELECT COUNT(*) FROM ");
        writeBody();
        w.Append(") > 0");
    }

    /// <inheritdoc cref="WriteComprehensionExists" />
    public override void WriteComprehensionNotExists(StringBuilder w, SqlWriter writeBody)
    {
        w.Append("(SELECT COUNT(*) FROM ");
        writeBody();
        w.Append(") = 0");
    }

    public override void WriteArraySubqueryOpen(StringBuilder w)
    {
        w.Append("(SELECT JSON_ARRAYAGG(");
    }

    public override void WriteArraySubqueryExprClose(StringBuilder w)
    {
        w.Append(')');
    }

    // --- Struct ---

    public override void WriteStructOpen(StringBuilder w)
    {
        w.Append("ROW(");
    }

    // --- Validation ---

    public override int MaxIdentifierLength => MySqlValidation.MaxIdentifierLength;
    public override int MaxGeneratedNameLength => MySqlValidation.MaxAliasLength;

    public override void ValidateFieldName(string name)
    {
        MySqlValidation.ValidateFieldName(name);
    }

    /// <summary>
    /// A loop variable is an alias, whose limit is 256 characters; a column's 64 does not apply
    /// (conformance SPEC.md, "Limits", Identifier length; suite v0.28.0).
    /// </summary>
    public override void ValidateLoopVariableName(string name)
    {
        MySqlValidation.ValidateAliasName(name);
    }

    public override IReadOnlySet<string> ReservedKeywords => MySqlValidation.GetReservedKeywords();

    // --- Regex ---

    public override RegexResult ConvertRegex(string re2Pattern)
    {
        return MySqlRegex.ConvertRe2ToMySql(re2Pattern);
    }

    public override bool SupportsRegex => true;

    // --- Capabilities ---

    public override bool SupportsNativeArrays => false;

    public override bool SupportsJsonb => false;

    public override bool SupportsIndexAnalysis => true;

    // --- Index Advisor ---

    public IndexRecommendation? RecommendIndex(IndexPattern pattern)
    {
        string table = !string.IsNullOrEmpty(pattern.TableHint) ? pattern.TableHint! : "table_name";
        string col = pattern.Column;
        string safeName = SanitizeIndexName(col);

        return pattern.Pattern switch
        {
            PatternType.Comparison => new IndexRecommendation(col, "BTREE",
                string.Format(CultureInfo.InvariantCulture, "CREATE INDEX idx_{0} ON {1} ({2});", safeName, table, col),
                string.Format(CultureInfo.InvariantCulture, "Comparison operations on '{0}' benefit from a B-tree index for efficient range queries and equality checks", col)),
            PatternType.JsonAccess => new IndexRecommendation(col, "BTREE",
                string.Format(CultureInfo.InvariantCulture, "CREATE INDEX idx_{0}_json ON {1} ((CAST({2}->>'$.key' AS CHAR(255))));", safeName, table, col),
                string.Format(CultureInfo.InvariantCulture, "JSON field access on '{0}' benefits from a functional B-tree index", col)),
            PatternType.RegexMatch => new IndexRecommendation(col, "FULLTEXT",
                string.Format(CultureInfo.InvariantCulture, "CREATE FULLTEXT INDEX idx_{0}_ft ON {1} ({2});", safeName, table, col),
                string.Format(CultureInfo.InvariantCulture, "Regex matching on '{0}' may benefit from a FULLTEXT index for pattern matching", col)),
            PatternType.ArrayMembership => null,
            PatternType.ArrayComprehension => null,
            PatternType.JsonArrayComprehension => new IndexRecommendation(col, "BTREE",
                string.Format(CultureInfo.InvariantCulture, "CREATE INDEX idx_{0}_json ON {1} ((CAST({2}->>'$.key' AS CHAR(255))));", safeName, table, col),
                string.Format(CultureInfo.InvariantCulture, "JSON array comprehension on '{0}' may benefit from a functional B-tree index", col)),
            _ => throw new ArgumentOutOfRangeException(nameof(pattern)),
        };
    }

    public IReadOnlyList<PatternType> SupportedPatterns()
    {
        return new[]
        {
            PatternType.Comparison, PatternType.JsonAccess, PatternType.RegexMatch,
            PatternType.JsonArrayComprehension,
        };
    }

    // --- Internal helpers ---

    private static string EscapeJsonFieldName(string fieldName)
    {
        return EscapeStringLiteral(fieldName);
    }

    private static string SanitizeIndexName(string column)
    {
        string sanitized = column.Replace(".", "_").Replace(" ", "_").Replace("-", "_");
        return sanitized.Length > 50 ? sanitized.Substring(0, 50) : sanitized;
    }

    /// <summary><c>doc-&gt;&gt;'$.labels[0]'</c>: one path, the index in it.</summary>
    public override void WriteJsonListIndex(StringBuilder w, SqlWriter writeBase, IReadOnlyList<string> path, long index)
    {
        WriteArrayGuarded(w, writeBase, new List<string>(path) { JsonIndexStep(index) }, true, () =>
        {
            writeBase();
            w.Append("->>'$");
            AppendJsonSteps(w, path, EscapeJsonFieldName);
            w.Append('[').Append(index).Append("]'");
        });
    }

    /// <summary><c>CAST(x-&gt;&gt;'$.k' AS UNSIGNED)</c>.</summary>
    public override void WriteJsonUint(StringBuilder w, SqlWriter writeValue)
    {
        w.Append("CAST(");
        writeValue();
        w.Append(" AS UNSIGNED)");
    }

    /// <summary>False: <c>JSON_OVERLAPS</c> of a NULL list is NULL.</summary>
    public override bool JsonColumnMembershipNeedsGuard => false;

    /// <summary>True: <c>JSON_ARRAYAGG</c> over no rows is NULL, for a NULL list as for an empty one.</summary>
    public override bool GuardsConcatenationAggregates => true;

    /// <summary>True: <c>JSON_MERGE_PRESERVE(a, b)</c>.</summary>
    public override bool ListConcatIsFunction => true;

    /// <summary>The JSON element as text, where it is used as a string (<see cref="IDialect.WriteJsonElementText"/>).</summary>
    public override void WriteJsonElementText(StringBuilder w, bool isJsonb, string iterVar) =>
        w.Append(iterVar).Append(".`$value`->>'$'");

}
