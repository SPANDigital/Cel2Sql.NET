using System.Text;
using Cel2Sql.Errors;

namespace Cel2Sql.Dialects.Spark;

/// <summary>
/// Apache Spark SQL dialect implementation.
///
/// <para>Ported from the Go <c>dialect/spark/dialect.go</c> implementation. Spark
/// runs on the JVM and uses <c>java.util.regex.Pattern</c>, so the regex
/// translator is mostly a passthrough. Spark has no separate JSONB type — JSON
/// fields are accessed via <c>get_json_object</c>; arrays use the native
/// <c>ARRAY&lt;T&gt;</c> type with <c>array_contains</c> / <c>size</c>, and comprehensions are the
/// higher-order functions <c>exists</c> / <c>forall</c> / <c>filter</c> / <c>transform</c>.</para>
///
/// <para>Spark does not implement <see cref="IIndexAdvisor"/>: indexing on Spark is
/// storage-layer-specific (Delta Z-order vs Iceberg sort vs plain Parquet) and not
/// portable as a single set of SQL recommendations. <see cref="SupportsIndexAnalysis"/>
/// is <c>false</c>, so <c>analyzeQuery</c> returns an empty recommendation list.</para>
/// </summary>
public sealed class SparkDialect : DialectBase, IIndexAdvisor
{
    public SparkDialect()
    {
    }

    /// <summary>
    /// False: a loop element compared with a value fails with <c>unsupported-dialect-feature</c>
    /// (conformance SPEC.md, "Loop elements compared with a value").
    /// </summary>
    /// <summary>True: <c>has()</c> through a list index tests its parent for NULL.</summary>
    public override bool GuardsJsonKeyPresenceThroughIndex => true;

    /// <summary>
    /// <c>&lt;read&gt; IS NOT NULL</c>: used only for <c>has()</c> through a literal index no list
    /// has, <c>CASE WHEN NULL IS NOT NULL THEN NULL IS NOT NULL END</c>
    /// (<see cref="GuardsJsonKeyPresenceThroughIndex"/>).
    /// </summary>
    public override void WriteJsonIsObject(StringBuilder w, bool isJsonb, SqlWriter writeBase, IReadOnlyList<string> path)
    {
        writeBase();
        w.Append(" IS NOT NULL");
    }

    public override bool SupportsJsonElementComparison => false;

    public override DialectName Name => DialectName.Spark;

    // --- Literals ---

    /// <summary>Writes a Spark SQL string literal with backslash escaping.</summary>
    public override void WriteStringLiteral(StringBuilder w, string value)
    {
        w.Append('\'').Append(EscapeStringLiteral(value)).Append('\'');
    }

    /// <summary>
    /// Escapes a value for use inside a single-quoted Spark SQL string literal.
    /// Spark SQL treats a backslash inside a quoted string as an escape character unless
    /// <c>spark.sql.parser.escapedStringLiterals</c> is set, which it is not by default.
    /// The quote is written with a backslash and not by doubling it, because before
    /// Spark 4.1 two adjacent quotes end one literal and begin another. Backslashes are
    /// doubled first, so a value ending in a backslash cannot swallow the closing quote.
    /// </summary>
    internal static string EscapeStringLiteral(string value)
    {
        return value.Replace("\\", "\\\\").Replace("'", "\\'");
    }

    public override void WriteBytesLiteral(StringBuilder w, byte[] value)
    {
        w.Append("X'");
        w.Append(Convert.ToHexString(value));
        w.Append('\'');
    }

    /// <summary>
    /// Writes a positional placeholder (<c>?</c>). Spark JDBC uses positional
    /// parameters, so the index argument is unused (the converter relies on
    /// parameter list order to correlate values).
    /// </summary>
    public override void WriteParamPlaceholder(StringBuilder w, int paramIndex)
    {
        w.Append('?');
    }

    // --- Operators ---

    public override void WriteStringConcat(StringBuilder w, SqlWriter writeLhs, SqlWriter writeRhs)
    {
        // concat() works in all Spark versions; the || operator was added in 3.0+.
        w.Append("concat(");
        writeLhs();
        w.Append(", ");
        writeRhs();
        w.Append(')');
    }

    public override void WriteRegexMatch(StringBuilder w, SqlWriter writeTarget, string pattern, bool caseInsensitive)
    {
        // Spark regex uses Java pattern syntax; (?i) inline flag is honoured by the
        // engine, so caseInsensitive is folded into the pattern by SparkRegex.
        writeTarget();
        w.Append(" RLIKE ");
        WriteStringLiteral(w, pattern);
    }

    public override void WriteRegexMatchDynamic(StringBuilder w, SqlWriter writeTarget, SqlWriter writePattern)
    {
        writeTarget();
        w.Append(" RLIKE ");
        writePattern();
    }

    public override void WriteLikeEscape(StringBuilder w)
    {
        w.Append(" ESCAPE '\\\\'");
    }

    public override void WriteArrayMembership(StringBuilder w, SqlWriter writeElem, SqlWriter writeArray)
    {
        w.Append("array_contains(");
        writeArray();
        w.Append(", ");
        writeElem();
        w.Append(')');
    }

    // --- Type Casting ---

    public override void WriteJsonNumber(StringBuilder w, SqlWriter writeValue)
    {
        // Spark has no postfix `::TYPE` cast; arithmetic coercion `+ 0` works
        // (same trick MySQL/SQLite use), forcing string→number coercion.
        w.Append('(');
        writeValue();
        w.Append(") + 0");
    }

    public override void WriteTypeName(StringBuilder w, string celTypeName)
    {
        switch (celTypeName)
        {
            case "bool":
                w.Append("BOOLEAN");
                break;
            case "bytes":
                w.Append("BINARY");
                break;
            case "double":
                w.Append("DOUBLE");
                break;
            case "int":
                w.Append("BIGINT");
                break;
            case "string":
                w.Append("STRING");
                break;
            case "uint":
                w.Append("BIGINT");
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

    /// <summary><c>div</c>, which truncates with and without ANSI mode; <c>/</c> gives a <c>DOUBLE</c> (SPEC.md, "Integer division").</summary>
    public override string? IntDivisionOperator => "div";

    public override void WriteTimestampCast(StringBuilder w, SqlWriter writeExpr)
    {
        w.Append("CAST(");
        writeExpr();
        w.Append(" AS TIMESTAMP)");
    }

    // --- Arrays ---

    public override void WriteArrayLiteralOpen(StringBuilder w)
    {
        w.Append("array(");
    }

    public override void WriteArrayLiteralClose(StringBuilder w)
    {
        w.Append(')');
    }

    /// <summary><c>array_size(x)</c>, as for a split: NULL for a NULL list, 0 for an empty one.</summary>
    public override void WriteListLength(StringBuilder w, SqlWriter writeExpr) => WriteSplitLength(w, writeExpr);

    /// <summary>True: <c>array_contains(NULL, v)</c> is NULL.</summary>
    public override bool ListMembershipPropagatesNull => true;

    /// <summary><c>x &lt;=&gt; v</c> and <c>NOT (x &lt;=&gt; v)</c>.</summary>
    public override void WriteNullSafeComparison(StringBuilder w, bool negate, SqlWriter writeLhs, SqlWriter writeRhs) =>
        MySql.MySqlDialect.WriteSpaceshipComparison(w, negate, writeLhs, writeRhs);

    public override void WriteArrayLength(StringBuilder w, int dimension, SqlWriter writeExpr)
    {
        if (dimension > 1)
        {
            throw ConversionException.Of("Unsupported feature",
                "Spark dialect does not support multi-dimensional array length (dimension=" + dimension + ")");
        }
        // Every list length on Spark is array_size(), NULL for a NULL array whatever the
        // settings, where size() is -1 without ANSI mode (spark.sql.legacy.sizeOfNull);
        // CEL fails on a NULL list (conformance SPEC.md, "NULL list columns"). Needs Spark 3.3.
        w.Append("array_size(");
        writeExpr();
        w.Append(')');
    }

    /// <summary>
    /// <c>array_size(x)</c>: the length of the split of a NULL string is NULL whatever the
    /// settings, where <c>size()</c> is -1 with <c>spark.sql.legacy.sizeOfNull</c>
    /// (conformance SPEC.md, "Splitting a string", "NULL list columns").
    /// </summary>
    public override void WriteSplitLength(StringBuilder w, SqlWriter writeSplit)
    {
        w.Append("array_size(");
        writeSplit();
        w.Append(')');
    }

    /// <summary>
    /// <c>get(L, i)</c>, from Spark 3.4: it counts from 0 and is NULL past the end with and
    /// without ANSI mode, where <c>L[i]</c> fails the whole query under ANSI mode (conformance
    /// SPEC.md, "Computed list indexes").
    /// </summary>
    public override void WriteListIndex(StringBuilder w, SqlWriter writeArray, SqlWriter writeIndex)
    {
        w.Append("get(");
        writeArray();
        w.Append(", ");
        writeIndex();
        w.Append(')');
    }

    /// <summary><c>get(L, i)</c>, as <see cref="WriteListIndex"/>.</summary>
    public override void WriteListIndexConst(StringBuilder w, SqlWriter writeArray, long index)
    {
        w.Append("get(");
        writeArray();
        w.Append(", ").Append(index).Append(')');
    }

    public override void WriteEmptyTypedArray(StringBuilder w, string typeName)
    {
        w.Append("CAST(array() AS ARRAY<").Append(SparkTypeName(typeName)).Append(">)");
    }

    // --- JSON ---

    public override void WriteJsonFieldAccess(StringBuilder w, SqlWriter writeBase, string fieldName, bool isFinal)
    {
        // Spark's get_json_object always returns a string; the same function is used
        // for both intermediate and final access (Spark has no JSON_QUERY equivalent).
        w.Append("get_json_object(");
        writeBase();
        w.Append(", '$.").Append(EscapeJsonFieldName(fieldName)).Append("')");
    }

    /// <summary>
    /// <c>get_json_object(x, '$.a.b')</c>: a path of several keys is one path. Nested,
    /// <c>get_json_object(get_json_object(x, '$.a'), '$.b')</c>, the inner call gives a JSON
    /// string as its text and the outer one reads that text as JSON (conformance SPEC.md, "JSON
    /// lists", suite v0.26.0); one path is NULL under a string, as a missing key is.
    /// </summary>
    public override void WriteJsonPathAccess(StringBuilder w, SqlWriter writeBase, IReadOnlyList<string> path, bool isFinal)
    {
        if (path.Count == 0)
        {
            throw new ArgumentException("A JSON path needs at least one key.", nameof(path));
        }
        w.Append("get_json_object(");
        writeBase();
        w.Append(", ");
        WriteJsonPathString(w, path, EscapeJsonFieldName, "concat");
        w.Append(')');
    }

    /// <summary><c>is_variant_null(X)</c>.</summary>
    public override void WriteJsonNullTestOfValue(StringBuilder w, bool isJsonb, SqlWriter writeJson)
    {
        w.Append("is_variant_null(");
        writeJson();
        w.Append(')');
    }

    /// <summary><c>INT</c>.</summary>
    protected override string JsonIndexIntType => "INT";

    /// <summary>
    /// <c>CASE WHEN v BETWEEN 0 AND 2147483647 AND v = FLOOR(v) THEN CAST(v AS INT) END</c>, with
    /// no test of the JSON type: <c>v</c>, <c>from_json(tree, 'STRUCT&lt;`n`: DOUBLE&gt;').`n`</c>,
    /// is NULL for a string, a null or a missing key.
    /// </summary>
    public override void WriteJsonIndexOfJsonNumber(StringBuilder w, bool isJsonb, SqlWriter writeBase, IReadOnlyList<string> path)
    {
        if (HasJsonIndexStep(path))
        {
            throw ConversionException.Of(ErrorMessages.UnsupportedDialectFeature,
                "an index read from JSON below a list index is not supported by the spark dialect");
        }
        foreach (string k in path) ValidateJsonKey(k);
        WriteJsonIndexOfNumber(w, null, () =>
        {
            var schema = new StringBuilder();
            foreach (string k in path) schema.Append("STRUCT<`").Append(k).Append("`: ");
            schema.Append("DOUBLE").Append('>', path.Count);
            w.Append("from_json(");
            writeBase();
            w.Append(", ");
            WriteStringLiteral(w, schema.ToString());
            WriteCorruptRecordOption(w, path[0]);
            w.Append(')');
            foreach (string k in path) w.Append(".`").Append(k).Append('`');
        }, "INT");
    }

    /// <summary>
    /// <c>array_contains(json_object_keys(x), 'k')</c>: <c>json_object_keys</c> lists the keys of
    /// the outermost object, a key whose value is null among them, where
    /// <c>get_json_object(x, '$.k')</c> is NULL for it, and <c>has()</c> is true of such a key
    /// (conformance SPEC.md, "has() on BigQuery and Spark"). It is NULL when <c>x</c> is NULL or
    /// not an object.
    /// </summary>
    public override void WriteJsonExistence(StringBuilder w, bool isJsonb, string fieldName, SqlWriter writeBase)
    {
        w.Append("array_contains(json_object_keys(");
        writeBase();
        w.Append("), ");
        WriteStringLiteral(w, fieldName);
        w.Append(')');
    }

    public override void WriteJsonArrayElements(StringBuilder w, bool isJsonb, bool asText, SqlWriter writeExpr)
    {
        // Element type is fixed to STRING.
        w.Append("EXPLODE(");
        WriteJsonArrayValue(w, writeExpr);
        w.Append(')');
    }

    /// <summary><c>from_json(x, 'ARRAY&lt;STRING&gt;')</c>: the elements as text, NULL for a NULL or missing list.</summary>
    public override void WriteJsonArrayValue(StringBuilder w, SqlWriter writeArray)
    {
        w.Append("from_json(");
        writeArray();
        w.Append(", 'ARRAY<STRING>')");
    }

    /// <summary>
    /// <c>array_size(from_json(x, 'ARRAY&lt;STRING&gt;'))</c>, without COALESCE, which would make a
    /// missing list 0 (conformance SPEC.md, "Missing keys and JSON null"); <c>array_size(NULL)</c>
    /// is NULL whatever the settings.
    /// </summary>
    public override void WriteJsonArrayLength(StringBuilder w, bool isJsonb, SqlWriter writeExpr)
    {
        w.Append("array_size(from_json(");
        writeExpr();
        w.Append(", 'ARRAY<STRING>'))");
    }

    /// <summary>
    /// <c>is_variant_null(variant_get(parse_json(x), '$.a.b'))</c> (Spark 4.0 or later): true for
    /// a JSON null, false for a missing key, where the <c>CASE</c> then takes its <c>ELSE</c>
    /// (conformance SPEC.md, "Missing keys and JSON null"; not executed there).
    /// </summary>
    /// <summary><c>is_variant_null(variant_get(parse_json(x), '$.k[0]'))</c>.</summary>
    public override void WriteJsonListIndexNullTest(StringBuilder w, bool isJsonb, SqlWriter writeBase, IReadOnlyList<string> path, long index)
    {
        w.Append("is_variant_null(variant_get(parse_json(");
        writeBase();
        w.Append("), '").Append(JsonIndexPath(path, index, EscapeJsonFieldName)).Append("'))");
    }

    public override void WriteJsonNullTest(StringBuilder w, bool isJsonb, SqlWriter writeBase, IReadOnlyList<string> path)
    {
        w.Append("is_variant_null(");
        WriteVariantGet(w, writeBase, path);
        w.Append(')');
    }

    /// <summary>
    /// <c>schema_of_variant(variant_get(parse_json(x), '$.a.b')) = 'VOID'</c> (Spark 4.0 or
    /// later): <c>VOID</c> for a JSON null, and NULL for a missing key, where
    /// <c>is_variant_null()</c> is false (conformance SPEC.md, "Missing keys and JSON null",
    /// Two values that can be null; suite v0.25.0).
    /// </summary>
    public override void WriteJsonNullTestNullWhenMissing(StringBuilder w, bool isJsonb, SqlWriter writeBase, IReadOnlyList<string> path)
    {
        w.Append("schema_of_variant(");
        WriteVariantGet(w, writeBase, path);
        w.Append(") = 'VOID'");
    }

    /// <summary><c>schema_of_variant(variant_get(parse_json(x), '$.k[0]')) = 'VOID'</c>.</summary>
    public override void WriteJsonListIndexNullTestNullWhenMissing(StringBuilder w, bool isJsonb, SqlWriter writeBase, IReadOnlyList<string> path, long index)
    {
        w.Append("schema_of_variant(variant_get(parse_json(");
        writeBase();
        w.Append("), '").Append(JsonIndexPath(path, index, EscapeJsonFieldName)).Append("')) = 'VOID'");
    }

    // variant_get(parse_json(x), '$.a.b'): the value at the path, read as a variant.
    private void WriteVariantGet(StringBuilder w, SqlWriter writeBase, IReadOnlyList<string> path)
    {
        w.Append("variant_get(parse_json(");
        writeBase();
        w.Append("), ");
        WriteJsonPathString(w, path, EscapeJsonFieldName, "concat");
        w.Append(')');
    }

    /// <summary>True: <c>array_contains</c> is NULL when the array or the value is NULL.</summary>
    public override bool JsonListMembershipPropagatesNull => true;

    /// <summary>
    /// True: <c>array_contains</c> is NULL for a list that holds a null and not the value, so
    /// below the top it is guarded and coalesced.
    /// </summary>
    public override bool CoalescesJsonListMembership => true;

    /// <summary>
    /// The last key among the keys of its parent, the parent read with <c>from_json</c> from the
    /// root of the path, each key before the last a struct field and the parent a map:
    /// <c>map_contains_key(from_json(x, 'STRUCT&lt;`a`: MAP&lt;STRING, STRING&gt;&gt;').`a`, 'b')</c>,
    /// NULL wherever the parent is not an object, is missing, or the root is NULL, so it takes no
    /// guard. After a list index the root is the element, read with <c>get_json_object</c> and
    /// parsed by itself, where the path up to the parent is not NULL:
    /// <c>CASE WHEN get_json_object(tree, '$.rows[0].a') IS NOT NULL THEN
    /// map_contains_key(from_json(get_json_object(tree, '$.rows[0]'), 'STRUCT&lt;`a`: ...&gt;').`a`, 'b') END</c>
    /// (conformance SPEC.md, "has() on BigQuery and Spark"). SPEC gives no form where the parent
    /// is the element itself (<c>has(tree.rows[0].b)</c>), which is refused. One key is
    /// <see cref="WriteJsonExistence"/>.
    /// </summary>
    public override void WriteJsonExtractPath(StringBuilder w, IReadOnlyList<string> pathSegments, SqlWriter writeRoot)
    {
        if (pathSegments.Count == 0)
        {
            throw ConversionException.Of(ErrorMessages.InvalidFieldAccess, "a JSON path existence check needs a key");
        }
        int parent = pathSegments.Count - 1;
        if (parent == 0)
        {
            WriteJsonExistence(w, false, pathSegments[0], writeRoot);
            return;
        }
        int lastIndex = -1;
        for (int i = 0; i < parent; i++)
        {
            // Keys are written bare in backquotes in the schema and the accessor, so each is
            // checked to be a plain name here too, whoever calls.
            if (IsJsonIndexStep(pathSegments[i])) lastIndex = i;
            else ValidateJsonKey(pathSegments[i]);
        }
        if (lastIndex == parent - 1)
        {
            throw ConversionException.Of(ErrorMessages.UnsupportedDialectFeature,
                "has() of a key of a list element is not supported by the spark dialect");
        }
        SqlWriter writeBase = writeRoot;
        if (lastIndex >= 0)
        {
            w.Append("CASE WHEN ");
            WriteJsonPathAccess(w, writeRoot, pathSegments.Take(parent).ToList(), isFinal: false);
            w.Append(" IS NOT NULL THEN ");
            var element = pathSegments.Take(lastIndex + 1).ToList();
            writeBase = () => WriteJsonPathAccess(w, writeRoot, element, isFinal: false);
        }
        int first = lastIndex + 1;
        var schema = new StringBuilder();
        for (int i = first; i < parent; i++)
        {
            schema.Append("STRUCT<`").Append(pathSegments[i]).Append("`: ");
        }
        schema.Append("MAP<STRING, STRING>").Append('>', parent - first);
        w.Append("map_contains_key(from_json(");
        writeBase();
        w.Append(", ");
        WriteStringLiteral(w, schema.ToString());
        WriteCorruptRecordOption(w, pathSegments[first]);
        w.Append(')');
        for (int i = first; i < parent; i++)
        {
            w.Append(".`").Append(pathSegments[i]).Append('`');
        }
        w.Append(", ");
        WriteStringLiteral(w, pathSegments[parent]);
        w.Append(')');
        if (lastIndex >= 0)
        {
            w.Append(" END");
        }
    }

    /// <summary>
    /// <c>CASE WHEN A IS NOT NULL THEN array_contains(A, 'q') ELSE map_contains_key(M, 'q') END</c>,
    /// <c>A</c> and <c>M</c> the value read with <c>from_json</c> from the root of the path as
    /// <c>ARRAY&lt;STRING&gt;</c> and as <c>MAP&lt;STRING, STRING&gt;</c>, each NULL for any other
    /// value; a map is <c>map_contains_key(M, 'q')</c> alone. After a list index the root is the
    /// element, read with <c>get_json_object</c> where the key after the index is not NULL, as for
    /// has(); a value read at a trailing index has no form (conformance SPEC.md, "JSON lists",
    /// "Membership in a dyn value").
    /// </summary>
    public override void WriteJsonDynMembership(StringBuilder w, bool isJsonb, SqlWriter writeRoot, IReadOnlyList<string> path,
        SqlWriter writeJson, SqlWriter writeListForm, SqlWriter writeKey, bool mapOnly, bool coalesce,
        string? element, JsonSought sought, bool top)
    {
        // array_contains is NULL for a NULL value sought, and ARRAY<STRING> reads 1 and "1"
        // alike (conformance SPEC.md, "A value sought that is not a string literal").
        if (sought is JsonSought.Number or JsonSought.NumberValue or JsonSought.BoolValue
            || (sought == JsonSought.Column && !mapOnly))
        {
            throw ConversionException.Of(ErrorMessages.UnsupportedDialectFeature,
                SoughtName(sought)
                + " sought in a dyn JSON value is not supported by the spark dialect");
        }
        int lastIndex = -1;
        for (int i = 0; i < path.Count; i++)
        {
            if (IsJsonIndexStep(path[i])) lastIndex = i;
        }
        if (path.Count != 0 && lastIndex == path.Count - 1)
        {
            throw ConversionException.Of(ErrorMessages.UnsupportedDialectFeature,
                "membership in a JSON value read at a list index is not supported by the spark dialect");
        }
        var keys = new List<string>();
        for (int i = lastIndex + 1; i < path.Count; i++)
        {
            // Written bare in backquotes in the schema and the accessor.
            ValidateJsonKey(path[i]);
            keys.Add(path[i]);
        }
        SqlWriter root = writeRoot;
        if (lastIndex >= 0)
        {
            w.Append("CASE WHEN ");
            WriteJsonPathAccess(w, writeRoot, path.Take(lastIndex + 2).ToList(), isFinal: false);
            w.Append(" IS NOT NULL THEN ");
            var elementPath = path.Take(lastIndex + 1).ToList();
            root = () => WriteJsonPathAccess(w, writeRoot, elementPath, isFinal: false);
        }
        void FromJson(string leaf)
        {
            var schema = new StringBuilder();
            foreach (string k in keys) schema.Append("STRUCT<`").Append(k).Append("`: ");
            schema.Append(leaf).Append('>', keys.Count);
            w.Append("from_json(");
            root();
            w.Append(", ");
            WriteStringLiteral(w, schema.ToString());
            if (keys.Count != 0) WriteCorruptRecordOption(w, keys[0]);
            w.Append(')');
            foreach (string k in keys) w.Append(".`").Append(k).Append('`');
        }
        void MapContains()
        {
            // A NULL value sought (a NULL column) is in no map's keys, where map_contains_key is
            // NULL: below the top, FALSE where the value is a map (conformance SPEC.md, "A value
            // sought that is not a string literal").
            bool nullIsFalse = sought == JsonSought.Column && !top;
            if (nullIsFalse)
            {
                w.Append("CASE WHEN ");
                FromJson("MAP<STRING, STRING>");
                w.Append(" IS NOT NULL THEN CASE WHEN ");
                writeKey();
                w.Append(" IS NULL THEN FALSE ELSE ");
            }
            w.Append("map_contains_key(");
            FromJson("MAP<STRING, STRING>");
            w.Append(", ");
            writeKey();
            w.Append(')');
            if (nullIsFalse) w.Append(" END END");
        }
        if (mapOnly)
        {
            MapContains();
        }
        else
        {
            w.Append("CASE WHEN ");
            FromJson("ARRAY<STRING>");
            w.Append(" IS NOT NULL THEN ");
            if (coalesce) w.Append("COALESCE(");
            w.Append("array_contains(");
            FromJson("ARRAY<STRING>");
            w.Append(", ");
            writeKey();
            w.Append(')');
            if (coalesce) w.Append(", FALSE)");
            w.Append(" ELSE ");
            MapContains();
            w.Append(" END");
        }
        if (lastIndex >= 0)
        {
            w.Append(" END");
        }
    }

    /// <summary>False: a loop element read as a string cannot be told from an object.</summary>
    public override bool SupportsJsonElementKeyPresence => false;

    /// <summary>
    /// After the schema of a <c>from_json</c> whose outermost struct field is
    /// <paramref name="outermostField"/>: where that field is <c>_corrupt_record</c>, the option
    /// <c>, map('columnNameOfCorruptRecord', '-')</c>, since <c>from_json</c> refuses a schema
    /// whose field of that name is not a nullable string (conformance SPEC.md, "has() on
    /// BigQuery and Spark", "_corrupt_record"). A field of that name deeper in the schema takes
    /// no option.
    /// </summary>
    private static void WriteCorruptRecordOption(StringBuilder w, string outermostField)
    {
        if (outermostField == "_corrupt_record")
        {
            w.Append(", map('columnNameOfCorruptRecord', '-')");
        }
    }

    /// <summary>
    /// JSON array membership (<c>elem in jsonArrayField</c>) on Spark.
    ///
    /// <para>When the column is typed as a native <c>ARRAY&lt;T&gt;</c> (rather than a JSON
    /// string parsed via <c>from_json</c>), the standard array-membership path
    /// (<see cref="WriteArrayMembership"/>) is used and emits <c>array_contains(arr, elem)</c>,
    /// which works correctly.</para>
    /// </summary>
    public override void WriteJsonArrayMembership(StringBuilder w, string jsonFunc, SqlWriter writeElem, SqlWriter writeArray)
    {
        w.Append("array_contains(from_json(");
        writeArray();
        w.Append(", 'ARRAY<STRING>'), ");
        writeElem();
        w.Append(')');
    }

    public override void WriteNestedJsonArrayMembership(StringBuilder w, SqlWriter writeElem, SqlWriter writeArray)
    {
        w.Append("array_contains(from_json(");
        writeArray();
        w.Append(", 'ARRAY<STRING>'), ");
        writeElem();
        w.Append(')');
    }

    // --- Timestamps ---

    /// <summary>
    /// Spark SQL forms of the SQL date and time functions: <c>CAST(s AS TIMESTAMP_NTZ)</c>,
    /// <c>current_date()</c>, <c>from_utc_timestamp(current_timestamp(), z)</c> and
    /// <c>to_utc_timestamp(x, z)</c>. <c>time(s)</c> is <c>CAST(s AS TIME)</c>, and a time plus
    /// or minus an interval is <c>x + INTERVAL ...</c>, which need Spark 4.1 or later, the first
    /// with a <c>TIME</c> type (conformance SPEC.md, "Intervals", Times). <c>datetime(date,
    /// time)</c> throws.
    /// </summary>
    public override void WriteSqlDateTimeFunction(StringBuilder w, SqlDateTimeFunction function, IReadOnlyList<SqlWriter> args)
    {
        switch (function)
        {
            case SqlDateTimeFunction.DateTimeFromDateAndTime:
                throw UnsupportedDateTimeFunction(function);
            case SqlDateTimeFunction.DateTime:
                WriteCast(w, args[0], "TIMESTAMP_NTZ");
                break;
            case SqlDateTimeFunction.CurrentDate:
                w.Append("current_date()");
                break;
            case SqlDateTimeFunction.CurrentDateTime:
                w.Append("from_utc_timestamp(current_timestamp(), ");
                args[0]();
                w.Append(')');
                break;
            case SqlDateTimeFunction.TimestampFromDateTime:
                WriteCall(w, "to_utc_timestamp", args);
                break;
            default:
                base.WriteSqlDateTimeFunction(w, function, args);
                break;
        }
    }

    public override void WriteExtract(StringBuilder w, string part, SqlWriter writeExpr, SqlWriter writeTz)
    {
        if (part == "MILLISECOND")
        {
            // Spark's EXTRACT has no millisecond field (its fields end at SECOND), so there
            // is no form known to be right. Refuse rather than write SQL that cannot run.
            throw ConversionException.Of("Unsupported operation",
                "getMilliseconds() is not supported in Spark: EXTRACT has no millisecond field");
        }
        if (part == "DOW")
        {
            // Spark dayofweek() returns 1=Sunday..7=Saturday; CEL convention is 0=Sunday..6=Saturday.
            w.Append("(dayofweek(");
            WriteInZone(w, writeExpr, writeTz);
            w.Append(") - 1)");
            return;
        }
        if (part == "SECOND")
        {
            // Spark's EXTRACT(SECOND ...) keeps the fraction of a second (a DECIMAL(8, 6));
            // second() is the whole second, which is what CEL's getSeconds() returns.
            w.Append("second(");
            WriteInZone(w, writeExpr, writeTz);
            w.Append(')');
            return;
        }
        w.Append("EXTRACT(").Append(part).Append(" FROM ");
        WriteInZone(w, writeExpr, writeTz);
        w.Append(')');
    }

    /// <summary>
    /// The timestamp, or with a zone <c>from_utc_timestamp(x, tz)</c>, the wall-clock time in the
    /// zone: Spark has no <c>AT TIME ZONE</c>, and the form needs a session in UTC (conformance
    /// SPEC.md, "Timestamp accessors").
    /// </summary>
    private static void WriteInZone(StringBuilder w, SqlWriter writeExpr, SqlWriter? writeTz)
    {
        if (writeTz == null)
        {
            writeExpr();
            return;
        }
        w.Append("from_utc_timestamp(");
        writeExpr();
        w.Append(", ");
        writeTz();
        w.Append(')');
    }

    // --- String Functions ---

    public override void WriteContains(StringBuilder w, SqlWriter writeHaystack, SqlWriter writeNeedle)
    {
        // LOCATE(substr, str) returns 1-based position or 0 when not found.
        w.Append("LOCATE(");
        writeNeedle();
        w.Append(", ");
        writeHaystack();
        w.Append(") > 0");
    }

    /// <summary>
    /// A Spark interval literal takes a number, signed or not, and nothing else (Spark SQL
    /// reference, literals): an integer literal is <c>INTERVAL n UNIT</c>, and any other
    /// quantity, a parameter included, multiplies an interval of one unit,
    /// <c>(expr) * INTERVAL 1 UNIT</c>, which ANSI intervals allow (Spark 3.2 and later;
    /// conformance SPEC.md, "Intervals").
    /// </summary>
    public override void WriteInterval(StringBuilder w, SqlWriter writeValue, string unit)
    {
        int start = w.Length;
        writeValue();
        string quantity = w.ToString(start, w.Length - start);
        w.Length = start;
        if (IsIntegerLiteral(quantity))
        {
            w.Append("INTERVAL ").Append(quantity).Append(' ').Append(unit);
        }
        else
        {
            w.Append('(').Append(quantity).Append(") * INTERVAL 1 ").Append(unit);
        }
    }

    /// <summary>
    /// True: Spark's <c>split</c> takes a Java regular expression, where CEL's delimiter is a
    /// plain string: <c>split('bob@example.com', '.')</c> splits at every character (conformance
    /// SPEC.md, "Splitting a string", "The delimiter on Spark").
    /// </summary>
    public override bool SplitDelimiterIsRegex => true;

    /// <summary>A backslash before each of <c>\^$.|?*+()[]{}</c>, so the Java regular expression matches the delimiter as text.</summary>
    public override string QuoteSplitDelimiter(string delimiter)
    {
        var quoted = new StringBuilder(delimiter.Length);
        foreach (char c in delimiter)
        {
            if ("\\^$.|?*+()[]{}".Contains(c))
            {
                quoted.Append('\\');
            }
            quoted.Append(c);
        }
        return quoted.ToString();
    }

    public override void WriteSplit(StringBuilder w, SqlWriter writeStr, SqlWriter writeDelim)
    {
        w.Append("split(");
        writeStr();
        w.Append(", ");
        writeDelim();
        w.Append(')');
    }

    /// <summary>
    /// 0 and 1: <c>CASE WHEN s IS NOT NULL THEN CAST(array() AS ARRAY&lt;STRING&gt;) | array(s)
    /// END</c>; <c>split(s, d, 0)</c> would be no limit. 2 or more: <c>split(s, d, n)</c>,
    /// whose last entry holds the rest of the string, as CEL's (conformance SPEC.md,
    /// "Splitting a string").
    /// </summary>
    public override void WriteSplitWithLimit(StringBuilder w, SqlWriter writeStr, SqlWriter writeDelim, long limit)
    {
        if (limit <= 1)
        {
            WriteSplitOfAtMostOne(w, writeStr, limit, "CAST(array() AS ARRAY<STRING>)", "array(", ")");
            return;
        }
        w.Append("split(");
        writeStr();
        w.Append(", ");
        writeDelim();
        w.Append(", ").Append(limit).Append(')');
    }

    public override void WriteJoin(StringBuilder w, SqlWriter writeArray, SqlWriter writeDelim)
    {
        w.Append("array_join(");
        writeArray();
        w.Append(", ");
        if (writeDelim != null)
        {
            writeDelim();
        }
        else
        {
            w.Append("''");
        }
        w.Append(')');
    }

    public override void WriteFormat(StringBuilder w, string formatSpec, IReadOnlyList<SqlWriter> writeArgs)
    {
        // Spark's format_string() is its printf-equivalent (supports %s/%d/%f directly).
        w.Append("format_string(");
        WriteStringLiteral(w, formatSpec);
        foreach (SqlWriter arg in writeArgs)
        {
            w.Append(", ");
            arg();
        }
        w.Append(')');
    }

    // --- Comprehensions ---

    /// <summary>
    /// True: a comprehension is <c>exists()</c>, <c>forall()</c>, <c>filter()</c> or
    /// <c>transform()</c> of the list (conformance SPEC.md, "Comprehensions on Spark"). A
    /// subquery over <c>EXPLODE(L) AS x</c> does not run: <c>x</c> names the table, whose column
    /// is <c>col</c>, and <c>L</c> may not be a column of the outer row.
    /// </summary>
    public override bool WritesComprehensionsAsHigherOrderFunctions => true;

    /// <summary><c>function(L, x -&gt; body)</c>; the lambda sees the outer row and the lambdas around it.</summary>
    public override void WriteHigherOrderFunction(StringBuilder w, string function, SqlWriter writeList, string iterVar, SqlWriter writeBody)
    {
        w.Append(function).Append('(');
        writeList();
        w.Append(", ").Append(iterVar).Append(" -> ");
        writeBody();
        w.Append(')');
    }

    public override void WriteUnnest(StringBuilder w, SqlWriter writeSource)
    {
        // The converter wraps this in subquery scaffolding. Spark uses EXPLODE for the
        // SELECT FROM UNNEST() pattern; the surrounding (SELECT collect_list(...)) wrapper
        // (see WriteArraySubqueryOpen) re-collects the rows into an array.
        w.Append("EXPLODE(");
        writeSource();
        w.Append(')');
    }

    public override void WriteArraySubqueryOpen(StringBuilder w)
    {
        // Spark has no ARRAY(SELECT ...) constructor; collect_list() is the closest equivalent.
        w.Append("(SELECT collect_list(");
    }

    public override void WriteArraySubqueryExprClose(StringBuilder w)
    {
        w.Append(')');
    }

    // --- Struct ---

    public override void WriteStructOpen(StringBuilder w)
    {
        w.Append("struct(");
    }

    // --- Validation ---

    public override int MaxIdentifierLength => SparkValidation.MaxIdentifierLength;

    public override void ValidateFieldName(string name)
    {
        SparkValidation.ValidateFieldName(name);
    }

    public override IReadOnlySet<string> ReservedKeywords => SparkValidation.GetReservedKeywords();

    // --- Regex ---

    public override RegexResult ConvertRegex(string re2Pattern)
    {
        return SparkRegex.ConvertRe2ToSpark(re2Pattern);
    }

    public override bool SupportsRegex => true;

    // --- Capabilities ---

    public override bool SupportsNativeArrays => true;

    public override bool SupportsJsonb => false;

    public override bool SupportsIndexAnalysis =>
        // Spark indexing is storage-layer-specific (Delta Z-order vs Iceberg sort vs
        // plain Parquet) and not portable as a single set of SQL recommendations.
        false;

    // --- Index advisor ---
    // Spark implements IIndexAdvisor but always returns null / no patterns: indexing on
    // Spark is storage-layer-specific and not portable. Implementing the interface (rather
    // than omitting it) matches the Java behavior so AnalyzeQuery uses Spark itself as the
    // advisor and returns an empty recommendation list, instead of falling back to Postgres.

    public IndexRecommendation? RecommendIndex(IndexPattern pattern) => null;

    public IReadOnlyList<PatternType> SupportedPatterns() => Array.Empty<PatternType>();

    // --- Internal helpers ---

    private static string EscapeJsonFieldName(string fieldName)
    {
        return EscapeStringLiteral(fieldName);
    }

    private static string SparkTypeName(string typeName)
    {
        return typeName.ToLowerInvariant() switch
        {
            "text" or "string" or "varchar" or "char" => "STRING",
            "int" or "integer" or "bigint" or "int64" or "long" => "BIGINT",
            "double" or "double precision" or "float" or "real" or "float64" => "DOUBLE",
            "boolean" or "bool" => "BOOLEAN",
            "bytes" or "bytea" or "blob" or "binary" => "BINARY",
            _ => typeName.ToUpperInvariant(),
        };
    }

    /// <summary>
    /// <c>unix_micros(timestamp_micros(0) + d) div n</c>, <c>n</c> the microseconds in the unit:
    /// Spark has no length of a day-time interval, and the epoch moved by <c>d</c> gives it in any
    /// session time zone (conformance SPEC.md, "Duration accessors").
    /// </summary>
    public override void WriteDurationTotal(StringBuilder w, string part, SqlWriter writeDuration, bool compound)
    {
        w.Append("unix_micros(timestamp_micros(0) + ");
        if (compound) w.Append('(');
        writeDuration();
        if (compound) w.Append(')');
        w.Append(") div ").Append(DurationPartMicros(part));
    }

    /// <summary>True: <c>... div n</c>.</summary>
    public override bool DurationTotalHasTopLevelOperator => true;

    /// <summary><c>get_json_object(doc, '$.labels[0]')</c>: one path, the index in it.</summary>
    public override void WriteJsonListIndex(StringBuilder w, SqlWriter writeBase, IReadOnlyList<string> path, long index)
    {
        w.Append("get_json_object(");
        writeBase();
        w.Append(", '$");
        AppendJsonSteps(w, path, EscapeJsonFieldName);
        w.Append('[').Append(index).Append("]')");
    }

    /// <summary><c>CAST(get_json_object(x, '$.k') AS DECIMAL(20, 0))</c>, exact for every uint.</summary>
    public override void WriteJsonUint(StringBuilder w, SqlWriter writeValue)
    {
        w.Append("CAST(");
        writeValue();
        w.Append(" AS DECIMAL(20, 0))");
    }

    /// <summary>
    /// False: <c>div</c> of a <c>DECIMAL</c> is a <c>BIGINT</c>, which wraps around above
    /// 2^63 - 1 (<c>div 1</c> of 2^64 - 1 is -1), with and without ANSI mode.
    /// </summary>
    public override bool SupportsJsonUintDivision => false;

    /// <summary>False: <c>array_contains</c> of a NULL list is NULL.</summary>
    public override bool JsonColumnMembershipNeedsGuard => false;

    /// <summary>True: <c>div</c> is a <c>BIGINT</c>.</summary>
    public override bool DurationTotalIsInteger => true;

    /// <summary><c>from_json(x, 'ARRAY&lt;BIGINT&gt;')</c>, or <c>'ARRAY&lt;DOUBLE&gt;'</c>.</summary>
    public override void WriteJsonNumberListAsArray(StringBuilder w, bool isJsonb, SqlWriter writeJson, bool isDouble)
    {
        w.Append("from_json(");
        writeJson();
        w.Append(isDouble ? ", 'ARRAY<DOUBLE>')" : ", 'ARRAY<BIGINT>')");
    }
}
