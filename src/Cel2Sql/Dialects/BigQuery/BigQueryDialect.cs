using System.Globalization;
using System.Text;
using Cel2Sql.Errors;

namespace Cel2Sql.Dialects.BigQuery;

/// <summary>
/// BigQuery dialect implementation.
/// Implements the <see cref="IDialect"/> interface for BigQuery-specific SQL generation.
///
/// <para>Ported from the Go <c>dialect/bigquery/dialect.go</c> implementation.</para>
/// </summary>
public sealed class BigQueryDialect : DialectBase, IIndexAdvisor
{
    public BigQueryDialect()
    {
    }

    public override DialectName Name => DialectName.BigQuery;

    // --- Literals ---

    /// <summary>Writes a BigQuery string literal, escaping backslashes, quotes and newlines.</summary>
    public override void WriteStringLiteral(StringBuilder w, string value)
    {
        w.Append('\'').Append(EscapeStringLiteral(value)).Append('\'');
    }

    /// <summary>
    /// Escapes a value for use inside a single-quoted BigQuery string literal.
    /// BigQuery treats a backslash inside a quoted string as an escape character, and
    /// rejects a quoted string that contains a raw newline. Backslashes are doubled before
    /// the quote itself is escaped, so a value ending in a backslash cannot swallow the
    /// closing quote and let the rest of the value run on as SQL.
    /// </summary>
    internal static string EscapeStringLiteral(string value)
    {
        return value.Replace("\\", "\\\\")
            .Replace("'", "\\'")
            .Replace("\n", "\\n")
            .Replace("\r", "\\r");
    }

    public override void WriteBytesLiteral(StringBuilder w, byte[] value)
    {
        w.Append("b\"");
        foreach (byte b in value)
        {
            w.Append(string.Format(CultureInfo.InvariantCulture, "\\{0}", Convert.ToString(b & 0xFF, 8).PadLeft(3, '0')));
        }
        w.Append('"');
    }

    public override void WriteParamPlaceholder(StringBuilder w, int paramIndex)
    {
        w.Append("@p").Append(paramIndex);
    }

    /// <summary>
    /// <c>REGEXP_CONTAINS(x, 'p')</c>. REGEXP_CONTAINS uses RE2, which reads a leading
    /// <c>(?i)</c> itself, so a case-insensitive pattern keeps the flag.
    /// </summary>
    public override void WriteRegexMatch(StringBuilder w, SqlWriter writeTarget, string pattern, bool caseInsensitive)
    {
        w.Append("REGEXP_CONTAINS(");
        writeTarget();
        w.Append(", ");
        WriteStringLiteral(w, caseInsensitive ? "(?i)" + pattern : pattern);
        w.Append(')');
    }

    public override void WriteRegexMatchDynamic(StringBuilder w, SqlWriter writeTarget, SqlWriter writePattern)
    {
        w.Append("REGEXP_CONTAINS(");
        writeTarget();
        w.Append(", ");
        writePattern();
        w.Append(')');
    }

    public override void WriteLikeEscape(StringBuilder w)
    {
        // No-op: BigQuery uses backslash as the default escape character, no ESCAPE keyword needed
    }

    public override void WriteArrayMembership(StringBuilder w, SqlWriter writeElem, SqlWriter writeArray)
    {
        writeElem();
        w.Append(" IN UNNEST(");
        writeArray();
        w.Append(')');
    }

    // --- Type Casting ---

    /// <summary>GoogleSQL has no <c>::</c> cast.</summary>
    public override void WriteJsonNumber(StringBuilder w, SqlWriter writeValue)
    {
        w.Append("CAST(");
        writeValue();
        w.Append(" AS FLOAT64)");
    }

    public override void WriteTypeName(StringBuilder w, string celTypeName)
    {
        switch (celTypeName)
        {
            case "bool":
                w.Append("BOOL");
                break;
            case "bytes":
                w.Append("BYTES");
                break;
            case "double":
                w.Append("FLOAT64");
                break;
            case "int":
                w.Append("INT64");
                break;
            case "string":
                w.Append("STRING");
                break;
            case "uint":
                w.Append("INT64");
                break;
            default:
                w.Append(celTypeName.ToUpperInvariant());
                break;
        }
    }

    public override void WriteEpochExtract(StringBuilder w, SqlWriter writeExpr)
    {
        w.Append("UNIX_SECONDS(");
        writeExpr();
        w.Append(')');
    }

    /// <summary><c>TIMESTAMP_SECONDS(n)</c> (conformance SPEC.md, "Timestamps from numbers").</summary>
    public override void WriteTimestampFromSeconds(StringBuilder w, SqlWriter writeSeconds) =>
        WriteFunctionOf(w, "TIMESTAMP_SECONDS", writeSeconds);

    /// <summary>Null: <c>DIV(a, b)</c>, which truncates; <c>/</c> gives a <c>FLOAT64</c> (SPEC.md, "Integer division").</summary>
    public override string? IntDivisionOperator => null;

    public override void WriteTimestampCast(StringBuilder w, SqlWriter writeExpr)
    {
        w.Append("CAST(");
        writeExpr();
        w.Append(" AS TIMESTAMP)");
    }

    // --- Arrays ---

    public override void WriteArrayLiteralOpen(StringBuilder w)
    {
        w.Append('[');
    }

    public override void WriteArrayLiteralClose(StringBuilder w)
    {
        w.Append(']');
    }

    /// <summary>
    /// <c>ARRAY_LENGTH(x)</c>, without the <c>COALESCE(..., 0)</c> of the other dialects, as the
    /// conformance suite expects (arrays/size_list). BigQuery stores a NULL array written to a
    /// table as an empty one (GoogleSQL data types, "NULLs and the array type"), whose
    /// <c>ARRAY_LENGTH</c> is 0, and <c>ARRAY(SELECT ...)</c> is never NULL.
    /// </summary>
    /// <summary>False: BigQuery stores a NULL array as an empty one.</summary>
    public override bool ListColumnsMayBeNull => false;

    /// <summary>
    /// True: <c>v IN UNNEST(...)</c> is NULL for a list that holds a null and not <c>v</c>.
    /// </summary>
    public override bool CoalescesJsonListMembership => true;

    public override void WriteArrayLength(StringBuilder w, int dimension, SqlWriter writeExpr)
    {
        w.Append("ARRAY_LENGTH(");
        writeExpr();
        w.Append(')');
    }

    public override void WriteListIndex(StringBuilder w, SqlWriter writeArray, SqlWriter writeIndex)
    {
        writeArray();
        w.Append("[SAFE_OFFSET(");
        writeIndex();
        w.Append(")]");
    }

    public override void WriteListIndexConst(StringBuilder w, SqlWriter writeArray, long index)
    {
        writeArray();
        w.Append("[SAFE_OFFSET(").Append(index).Append(")]");
    }

    public override void WriteEmptyTypedArray(StringBuilder w, string typeName)
    {
        w.Append("ARRAY<").Append(BigQueryTypeName(typeName)).Append(">[]");
    }

    // --- JSON ---

    public override void WriteJsonFieldAccess(StringBuilder w, SqlWriter writeBase, string fieldName, bool isFinal)
    {
        string escapedField = EscapeJsonFieldName(fieldName);
        if (isFinal)
        {
            w.Append("JSON_VALUE(");
        }
        else
        {
            w.Append("JSON_QUERY(");
        }
        writeBase();
        w.Append(", '$.").Append(escapedField).Append("')");
    }

    /// <summary>
    /// A path with a list index in it is one path, <c>JSON_VALUE(tree, '$.rows[0].a.b')</c>, as
    /// <c>JSON_VALUE(doc, '$.labels[0]')</c> is, and <c>JSON_QUERY</c> where it is read as JSON
    /// (conformance SPEC.md, "JSON key chains", "A chain after a list index"). A path of keys
    /// alone is one call per key, as before.
    /// </summary>
    public override void WriteJsonPathAccess(StringBuilder w, SqlWriter writeBase, IReadOnlyList<string> path, bool isFinal)
    {
        if (!HasJsonIndexStep(path))
        {
            base.WriteJsonPathAccess(w, writeBase, path, isFinal);
            return;
        }
        if (HasJsonComputedIndexStep(path))
        {
            WriteComputedIndexRead(w, writeBase, path, isFinal);
            return;
        }
        w.Append(isFinal ? "JSON_VALUE(" : "JSON_QUERY(");
        writeBase();
        w.Append(", '$");
        AppendJsonSteps(w, path, EscapeJsonFieldName);
        w.Append("')");
    }

    /// <summary>
    /// A read through a computed index, which a JSON path cannot hold: the list read with
    /// <c>JSON_QUERY_ARRAY</c>, its element at <c>[SAFE_OFFSET(K)]</c>, NULL past the end, and the
    /// steps after it read from the element: <c>JSON_VALUE(JSON_QUERY_ARRAY(tree,
    /// '$.rows')[SAFE_OFFSET(K)], '$.a.b')</c>, <c>JSON_VALUE(...[SAFE_OFFSET(K)])</c> for a
    /// trailing index (conformance SPEC.md, "Computed list indexes", "An index into a JSON list").
    /// </summary>
    private void WriteComputedIndexRead(StringBuilder w, SqlWriter writeBase, IReadOnlyList<string> path, bool isFinal)
    {
        int c = path.Count - 1;
        while (!IsJsonComputedIndexStep(path[c], out _)) c--;
        IsJsonComputedIndexStep(path[c], out SqlWriter? writeIndex);
        var prefix = path.Take(c).ToList();
        var rest = path.Skip(c + 1).ToList();
        SqlWriter element = () =>
        {
            w.Append("JSON_QUERY_ARRAY(");
            if (prefix.Count == 0)
            {
                writeBase();
            }
            else if (HasJsonComputedIndexStep(prefix))
            {
                WriteComputedIndexRead(w, writeBase, prefix, isFinal: false);
            }
            else
            {
                writeBase();
                w.Append(", '$");
                AppendJsonSteps(w, prefix, EscapeJsonFieldName);
                w.Append('\'');
            }
            w.Append(")[SAFE_OFFSET(");
            writeIndex!();
            w.Append(")]");
        };
        if (rest.Count == 0)
        {
            if (!isFinal)
            {
                element();
                return;
            }
            w.Append("JSON_VALUE(");
            element();
            w.Append(')');
            return;
        }
        w.Append(isFinal ? "JSON_VALUE(" : "JSON_QUERY(");
        element();
        w.Append(", '$");
        AppendJsonSteps(w, rest, EscapeJsonFieldName);
        w.Append("')");
    }

    /// <summary><c>JSON_TYPE(X) = 'null'</c>.</summary>
    public override void WriteJsonNullTestOfValue(StringBuilder w, bool isJsonb, SqlWriter writeJson)
    {
        w.Append("JSON_TYPE(");
        writeJson();
        w.Append(") = 'null'");
    }

    /// <summary><c>INT64</c>.</summary>
    protected override string JsonIndexIntType => "INT64";

    /// <summary>
    /// <c>CASE WHEN JSON_TYPE(JSON_QUERY(tree, '$.n')) = 'number' THEN CASE WHEN
    /// CAST(JSON_VALUE(tree, '$.n') AS FLOAT64) BETWEEN 0 AND 2147483647 AND ... END END</c>.
    /// </summary>
    public override void WriteJsonIndexOfJsonNumber(StringBuilder w, bool isJsonb, SqlWriter writeBase, IReadOnlyList<string> path) =>
        WriteJsonIndexOfNumber(w, () =>
        {
            w.Append("JSON_TYPE(");
            WriteJsonPathAccess(w, writeBase, path, isFinal: false);
            w.Append(") = 'number'");
        }, () => WriteJsonNumber(w, () => WriteJsonPathAccess(w, writeBase, path, isFinal: true)), "INT64");

    /// <summary>
    /// <c>JSON_QUERY(x, '$.k') IS NOT NULL</c>. On a <c>JSON</c> value <c>JSON_QUERY</c> gives the
    /// JSON value null for a key whose value is null, which is not SQL NULL, and SQL NULL for a
    /// missing key; <c>JSON_VALUE</c> gives SQL NULL for both, and <c>has()</c> is true of a key
    /// whose value is null (conformance SPEC.md, "has() on BigQuery and Spark"). The form assumes
    /// a <c>JSON</c> column.
    /// </summary>
    /// <summary>
    /// <c>CASE JSON_TYPE(X) WHEN 'array' THEN ... WHEN 'object' THEN X['q'] IS NOT NULL END</c>: the
    /// JSON subscript operator takes the field name as a value, and is SQL NULL where the field is
    /// not found or <c>X</c> is not an object (GoogleSQL, "JSON subscript operator").
    /// </summary>
    public override void WriteJsonDynMembership(StringBuilder w, bool isJsonb, SqlWriter writeRoot, IReadOnlyList<string> path,
        SqlWriter writeJson, SqlWriter writeListForm, SqlWriter writeKey, bool mapOnly, bool coalesce,
        string? element, JsonSought sought, bool top) =>
        WriteJsonDynCase(w, () =>
        {
            w.Append("JSON_TYPE(");
            writeJson();
            w.Append(')');
        }, "array", "object", writeListForm, () =>
        {
            writeJson();
            w.Append('[');
            writeKey();
            w.Append("] IS NOT NULL");
        }, writeKey, mapOnly, coalesce, sought, top, nullColumnCase: true, guardsFailingKey: true);

    /// <summary>
    /// <c>EXISTS (SELECT 1 FROM UNNEST(JSON_QUERY_ARRAY(X)) AS `$value` WHERE CASE WHEN
    /// JSON_TYPE(`$value`) = ... END)</c>, the JSON type of each element tested: for a column
    /// <c>'null'</c> (<c>v IS NULL</c>) and <c>'string'</c>, for a number <c>'number'</c>.
    /// </summary>
    public override void WriteJsonListMembershipTyped(StringBuilder w, bool isJsonb, JsonSought sought, SqlWriter writeValue, SqlWriter writeJson)
    {
        w.Append("EXISTS (SELECT 1 FROM UNNEST(JSON_QUERY_ARRAY(");
        writeJson();
        w.Append(")) AS `$value` WHERE CASE WHEN ");
        if (sought == JsonSought.Number)
        {
            w.Append("JSON_TYPE(`$value`) = 'number' THEN CAST(JSON_VALUE(`$value`) AS FLOAT64) = ");
            writeValue();
        }
        else if (sought is JsonSought.NumberValue or JsonSought.BoolValue)
        {
            w.Append("JSON_TYPE(`$value`) = 'null' THEN ");
            writeValue();
            w.Append(sought == JsonSought.NumberValue
                ? " IS NULL WHEN JSON_TYPE(`$value`) = 'number' THEN CAST(JSON_VALUE(`$value`) AS FLOAT64) = "
                : " IS NULL WHEN JSON_TYPE(`$value`) = 'boolean' THEN CAST(JSON_VALUE(`$value`) AS BOOL) = ");
            writeValue();
        }
        else
        {
            w.Append("JSON_TYPE(`$value`) = 'null' THEN ");
            writeValue();
            w.Append(" IS NULL WHEN JSON_TYPE(`$value`) = 'string' THEN JSON_VALUE(`$value`) = ");
            writeValue();
        }
        w.Append(" ELSE FALSE END)");
    }

    public override void WriteJsonExistence(StringBuilder w, bool isJsonb, string fieldName, SqlWriter writeBase)
    {
        string escapedField = EscapeJsonFieldName(fieldName);
        w.Append("JSON_QUERY(");
        writeBase();
        w.Append(", '$.").Append(escapedField).Append("') IS NOT NULL");
    }

    /// <summary><c>JSON_TYPE(r) = 'array'</c>.</summary>
    public override void WriteJsonElementIsArray(StringBuilder w, bool isJsonb, string iterVar) =>
        w.Append("JSON_TYPE(").Append(iterVar).Append(") = 'array'");

    /// <summary><c>JSON_TYPE(JSON_QUERY(r, '$[0]')) = 'number'</c>.</summary>
    public override void WriteJsonElementIndexIsType(StringBuilder w, bool isJsonb, string iterVar, long index, JsonElementKind? kind) =>
        w.Append("JSON_TYPE(JSON_QUERY(").Append(iterVar).Append(", '$[").Append(index).Append("]')) = '")
            .Append(kind switch { JsonElementKind.Number => "number", JsonElementKind.String => "string", JsonElementKind.Bool => "boolean", _ => "null" })
            .Append('\'');

    /// <summary><c>CAST(JSON_VALUE(r, '$[0]') AS FLOAT64)</c>.</summary>
    public override void WriteJsonElementIndexAs(StringBuilder w, bool isJsonb, string iterVar, long index, JsonElementKind kind)
    {
        w.Append(kind == JsonElementKind.String ? "JSON_VALUE(" : "CAST(JSON_VALUE(").Append(iterVar).Append(", '$[").Append(index).Append("]')");
        w.Append(kind switch { JsonElementKind.Number => " AS FLOAT64)", JsonElementKind.Bool => " AS BOOL)", _ => ")" });
    }

    /// <summary>
    /// <c>JSON_TYPE(r) = 'number'</c>, <c>'string'</c>, <c>'boolean'</c> (conformance SPEC.md,
    /// "Loop elements compared with a value").
    /// </summary>
    public override void WriteJsonElementIsType(StringBuilder w, bool isJsonb, string iterVar, JsonElementKind kind) =>
        w.Append("JSON_TYPE(").Append(iterVar).Append(") = '")
            .Append(kind switch { JsonElementKind.Number => "number", JsonElementKind.String => "string", _ => "boolean" })
            .Append('\'');

    /// <summary><c>CAST(JSON_VALUE(r) AS FLOAT64)</c>, <c>JSON_VALUE(r)</c>, <c>CAST(JSON_VALUE(r) AS BOOL)</c>.</summary>
    public override void WriteJsonElementAs(StringBuilder w, bool isJsonb, string iterVar, JsonElementKind kind)
    {
        switch (kind)
        {
            case JsonElementKind.Number: w.Append("CAST(JSON_VALUE(").Append(iterVar).Append(") AS FLOAT64)"); break;
            case JsonElementKind.Bool: w.Append("CAST(JSON_VALUE(").Append(iterVar).Append(") AS BOOL)"); break;
            default: w.Append("JSON_VALUE(").Append(iterVar).Append(')'); break;
        }
    }

    /// <summary><c>JSON_TYPE(r) = 'null'</c>.</summary>
    public override void WriteJsonElementNullTest(StringBuilder w, bool isJsonb, string iterVar, bool negated) =>
        w.Append("JSON_TYPE(").Append(iterVar).Append(negated ? ") != 'null'" : ") = 'null'");

    public override void WriteJsonArrayElements(StringBuilder w, bool isJsonb, bool asText, SqlWriter writeExpr)
    {
        // JSON_VALUE_ARRAY gives the strings; JSON_QUERY_ARRAY gives JSON text with quotes.
        w.Append(asText ? "UNNEST(JSON_VALUE_ARRAY(" : "UNNEST(JSON_QUERY_ARRAY(");
        writeExpr();
        w.Append("))");
    }

    public override void WriteJsonArrayLength(StringBuilder w, bool isJsonb, SqlWriter writeExpr)
    {
        // No COALESCE: a missing key is NULL, as CEL fails on it.
        w.Append("ARRAY_LENGTH(JSON_QUERY_ARRAY(");
        writeExpr();
        w.Append("))");
    }

    /// <summary>
    /// <c>JSON_TYPE(JSON_QUERY(x, '$.k')) = 'null'</c>, one <c>JSON_QUERY</c> for each key.
    /// <c>JSON_TYPE</c> takes <c>JSON</c>, so this assumes a JSON column (conformance SPEC.md,
    /// "Missing keys and JSON null"; not executed there).
    /// </summary>
    /// <summary><c>JSON_TYPE(JSON_QUERY(x, '$.k[0]')) = 'null'</c>.</summary>
    public override void WriteJsonListIndexNullTest(StringBuilder w, bool isJsonb, SqlWriter writeBase, IReadOnlyList<string> path, long index)
    {
        w.Append("JSON_TYPE(JSON_QUERY(");
        writeBase();
        w.Append(", '").Append(JsonIndexPath(path, index, EscapeJsonFieldName)).Append("')) = 'null'");
    }

    public override void WriteJsonNullTest(StringBuilder w, bool isJsonb, SqlWriter writeBase, IReadOnlyList<string> path)
    {
        w.Append("JSON_TYPE(");
        WriteJsonPathAccess(w, writeBase, path, isFinal: false);
        w.Append(") = 'null'");
    }

    /// <summary><c>JSON_QUERY(x, '$.a.b') IS NOT NULL</c>, as <see cref="WriteJsonExistence"/> for one key.</summary>
    /// <summary>True (conformance SPEC.md, "has() where CEL fails").</summary>
    public override bool GuardsJsonKeyPresence => true;

    /// <summary><c>JSON_TYPE(JSON_QUERY(x, '$.a')) = 'object'</c>, <c>JSON_TYPE(x)</c> for the column itself.</summary>
    public override void WriteJsonIsObject(StringBuilder w, bool isJsonb, SqlWriter writeBase, IReadOnlyList<string> path) =>
        WriteJsonTypeIs(w, "JSON_TYPE", "object", writeBase, path);

    public override void WriteJsonExtractPath(StringBuilder w, IReadOnlyList<string> pathSegments, SqlWriter writeRoot)
    {
        if (HasJsonComputedIndexStep(pathSegments))
        {
            WriteComputedIndexRead(w, writeRoot, pathSegments, isFinal: false);
            w.Append(" IS NOT NULL");
            return;
        }
        w.Append("JSON_QUERY(");
        writeRoot();
        w.Append(", '$");
        AppendJsonSteps(w, pathSegments, EscapeJsonFieldName);
        w.Append("') IS NOT NULL");
    }

    public override void WriteJsonArrayMembership(StringBuilder w, string jsonFunc, SqlWriter writeElem, SqlWriter writeArray)
    {
        writeElem();
        w.Append(" IN UNNEST(JSON_VALUE_ARRAY(");
        writeArray();
        w.Append("))");
    }

    public override void WriteNestedJsonArrayMembership(StringBuilder w, SqlWriter writeElem, SqlWriter writeArray)
    {
        writeElem();
        w.Append(" IN UNNEST(JSON_VALUE_ARRAY(");
        writeArray();
        w.Append("))");
    }

    // --- Timestamps ---

    /// <summary>
    /// GoogleSQL forms of the SQL date and time functions: <c>DATE(y, m, d)</c>,
    /// <c>CAST(s AS DATETIME)</c>, <c>DATETIME(d, t)</c>, <c>CURRENT_DATE()</c>,
    /// <c>CURRENT_DATETIME(z)</c> and <c>TIMESTAMP(x, z)</c>.
    /// </summary>
    /// <summary>
    /// False: BigQuery's interval operators take a <c>DATE</c>, a <c>DATETIME</c> or a
    /// <c>TIMESTAMP</c>, not a <c>TIME</c> (conformance SPEC.md, "Intervals", Times).
    /// </summary>
    public override bool TimeIntervalArithmeticIsInfix => false;

    /// <summary><c>TIME_ADD(x, i)</c> or <c>TIME_SUB(x, i)</c>; only a time is written here.</summary>
    public override void WriteDateIntervalArithmetic(StringBuilder w, string op, string dateType, SqlWriter writeDate, SqlWriter writeInterval)
    {
        w.Append(op == "-" ? "TIME_SUB(" : "TIME_ADD(");
        writeDate();
        w.Append(", ");
        writeInterval();
        w.Append(')');
    }

    public override void WriteSqlDateTimeFunction(StringBuilder w, SqlDateTimeFunction function, IReadOnlyList<SqlWriter> args)
    {
        switch (function)
        {
            case SqlDateTimeFunction.DateFromParts:
                WriteCall(w, "DATE", args);
                break;
            case SqlDateTimeFunction.DateTime:
                WriteCast(w, args[0], "DATETIME");
                break;
            case SqlDateTimeFunction.DateTimeFromDateAndTime:
                WriteCall(w, "DATETIME", args);
                break;
            case SqlDateTimeFunction.CurrentDate:
                w.Append("CURRENT_DATE()");
                break;
            case SqlDateTimeFunction.CurrentDateTime:
                WriteCall(w, "CURRENT_DATETIME", args);
                break;
            case SqlDateTimeFunction.TimestampFromDateTime:
                WriteCall(w, "TIMESTAMP", args);
                break;
            default:
                base.WriteSqlDateTimeFunction(w, function, args);
                break;
        }
    }

    public override void WriteExtract(StringBuilder w, string part, SqlWriter writeExpr, SqlWriter writeTz)
    {
        switch (part)
        {
            case "DOW":
                // DAYOFWEEK is 1 for Sunday; CEL's getDayOfWeek() is 0 for Sunday.
                w.Append("(EXTRACT(DAYOFWEEK FROM ");
                WriteAtTimeZone(w, writeExpr, writeTz);
                w.Append(") - 1)");
                break;
            case "DOY":
                // BigQuery names the field DAYOFYEAR; it has no DOY.
                w.Append("EXTRACT(DAYOFYEAR FROM ");
                WriteAtTimeZone(w, writeExpr, writeTz);
                w.Append(')');
                break;
            default:
                w.Append("EXTRACT(").Append(part).Append(" FROM ");
                WriteAtTimeZone(w, writeExpr, writeTz);
                w.Append(')');
                break;
        }
    }

    /// <summary>
    /// <c>ts + d</c>, the <c>TIMESTAMP + INTERVAL</c> operator, for a duration that is not a
    /// literal, such as a conditional: <c>TIMESTAMP_ADD</c> takes only <c>INTERVAL n unit</c>
    /// (conformance SPEC.md, "Durations").
    /// </summary>
    public override void WriteTimestampMoveByValue(StringBuilder w, string op, SqlWriter writeTs, SqlWriter writeDur)
    {
        writeTs();
        w.Append(' ').Append(op).Append(' ');
        writeDur();
    }

    public override void WriteTimestampArithmetic(StringBuilder w, string op, SqlWriter writeTs, SqlWriter writeDur)
    {
        if ("+".Equals(op, StringComparison.Ordinal))
        {
            w.Append("TIMESTAMP_ADD(");
        }
        else
        {
            w.Append("TIMESTAMP_SUB(");
        }
        writeTs();
        w.Append(", ");
        writeDur();
        w.Append(')');
    }

    // --- String Functions ---

    /// <summary>GoogleSQL has no <c>POSITION(... IN ...)</c>.</summary>
    public override void WriteStringPosition(StringBuilder w, SqlWriter writeNeedle, SqlWriter writeHaystack)
    {
        w.Append("STRPOS(");
        writeHaystack();
        w.Append(", ");
        writeNeedle();
        w.Append(')');
    }

    public override void WriteContains(StringBuilder w, SqlWriter writeHaystack, SqlWriter writeNeedle)
    {
        w.Append("STRPOS(");
        writeHaystack();
        w.Append(", ");
        writeNeedle();
        w.Append(") > 0");
    }

    public override void WriteSplit(StringBuilder w, SqlWriter writeStr, SqlWriter writeDelim)
    {
        w.Append("SPLIT(");
        writeStr();
        w.Append(", ");
        writeDelim();
        w.Append(')');
    }

    /// <summary>
    /// 0 and 1: <c>CASE WHEN s IS NOT NULL THEN ARRAY&lt;STRING&gt;[] | [s] END</c>. 2 or more:
    /// <c>SPLIT</c> has no limit, so where the whole split <c>A</c> has more than <c>n</c>
    /// pieces the first <c>n - 1</c> are kept and the rest joined back with the delimiter as
    /// the last (<c>ARRAY_SLICE</c> counts from 0 and takes -1 for the last element):
    /// <c>CASE WHEN ARRAY_LENGTH(A) &gt; n THEN ARRAY_CONCAT(ARRAY_SLICE(A, 0, n-2),
    /// [ARRAY_TO_STRING(ARRAY_SLICE(A, n-1, -1), d)]) ELSE A END</c> (conformance SPEC.md,
    /// "Splitting a string").
    /// </summary>
    public override void WriteSplitWithLimit(StringBuilder w, SqlWriter writeStr, SqlWriter writeDelim, long limit)
    {
        if (limit <= 1)
        {
            WriteSplitOfAtMostOne(w, writeStr, limit, "ARRAY<STRING>[]", "[", "]");
            return;
        }
        w.Append("CASE WHEN ARRAY_LENGTH(");
        WriteSplit(w, writeStr, writeDelim);
        w.Append(") > ").Append(limit).Append(" THEN ARRAY_CONCAT(ARRAY_SLICE(");
        WriteSplit(w, writeStr, writeDelim);
        w.Append(", 0, ").Append(limit - 2).Append("), [ARRAY_TO_STRING(ARRAY_SLICE(");
        WriteSplit(w, writeStr, writeDelim);
        w.Append(", ").Append(limit - 1).Append(", -1), ");
        writeDelim();
        w.Append(")]) ELSE ");
        WriteSplit(w, writeStr, writeDelim);
        w.Append(" END");
    }

    public override void WriteJoin(StringBuilder w, SqlWriter writeArray, SqlWriter writeDelim)
    {
        w.Append("ARRAY_TO_STRING(");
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
        // BigQuery FORMAT() accepts C-style %s, %d, %f — pass through unchanged.
        w.Append("FORMAT(");
        WriteStringLiteral(w, formatSpec);
        foreach (SqlWriter arg in writeArgs)
        {
            w.Append(", ");
            arg();
        }
        w.Append(')');
    }

    // --- Comprehensions ---

    public override void WriteUnnest(StringBuilder w, SqlWriter writeSource)
    {
        w.Append("UNNEST(");
        writeSource();
        w.Append(')');
    }

    public override void WriteArraySubqueryOpen(StringBuilder w)
    {
        w.Append("ARRAY(SELECT ");
    }

    public override void WriteArraySubqueryExprClose(StringBuilder w)
    {
        // No-op for BigQuery
    }

    // --- Struct ---

    public override void WriteStructOpen(StringBuilder w)
    {
        w.Append("STRUCT(");
    }

    // --- Validation ---

    public override int MaxIdentifierLength => BigQueryValidation.MaxIdentifierLength;
    public override int MaxGeneratedNameLength => BigQueryValidation.MaxIdentifierLength;

    public override void ValidateFieldName(string name)
    {
        BigQueryValidation.ValidateFieldName(name);
    }

    public override IReadOnlySet<string> ReservedKeywords => BigQueryValidation.GetReservedKeywords();

    // --- Regex ---

    public override RegexResult ConvertRegex(string re2Pattern)
    {
        return BigQueryRegex.ConvertRe2ToBigQuery(re2Pattern);
    }

    public override bool SupportsRegex => true;

    // --- Capabilities ---

    public override bool SupportsNativeArrays => true;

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
            PatternType.Comparison => new IndexRecommendation(col, "CLUSTERING",
                string.Format(CultureInfo.InvariantCulture, "-- Add '{0}' as a clustering key on {1}", col, table),
                string.Format(CultureInfo.InvariantCulture, "Comparison operations on '{0}' benefit from clustering for efficient range queries", col)),
            PatternType.JsonAccess => new IndexRecommendation(col, "SEARCH_INDEX",
                string.Format(CultureInfo.InvariantCulture, "CREATE SEARCH INDEX idx_{0} ON {1} ({2});", safeName, table, col),
                string.Format(CultureInfo.InvariantCulture, "JSON field access on '{0}' benefits from a search index", col)),
            PatternType.RegexMatch => null,
            PatternType.ArrayMembership => null,
            PatternType.ArrayComprehension => null,
            PatternType.JsonArrayComprehension => new IndexRecommendation(col, "SEARCH_INDEX",
                string.Format(CultureInfo.InvariantCulture, "CREATE SEARCH INDEX idx_{0} ON {1} ({2});", safeName, table, col),
                string.Format(CultureInfo.InvariantCulture, "JSON array comprehension on '{0}' benefits from a search index", col)),
            _ => null,
        };
    }

    public IReadOnlyList<PatternType> SupportedPatterns()
    {
        return new[]
        {
            PatternType.Comparison, PatternType.JsonAccess, PatternType.JsonArrayComprehension,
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

    private static string BigQueryTypeName(string typeName)
    {
        return typeName.ToLowerInvariant() switch
        {
            "text" or "string" or "varchar" => "STRING",
            "int" or "integer" or "bigint" or "int64" => "INT64",
            "double" or "float" or "real" or "float64" => "FLOAT64",
            "boolean" or "bool" => "BOOL",
            "bytes" or "bytea" or "blob" => "BYTES",
            _ => typeName.ToUpperInvariant(),
        };
    }

    /// <summary>
    /// <c>DIV(UNIX_MICROS(TIMESTAMP_MICROS(0) + d), n)</c>, <c>n</c> the microseconds in the
    /// unit: the epoch moved by <c>d</c>, in microseconds (conformance SPEC.md, "Duration
    /// accessors", written from BigQuery's documentation).
    /// </summary>
    public override void WriteDurationTotal(StringBuilder w, string part, SqlWriter writeDuration, bool compound)
    {
        w.Append("DIV(UNIX_MICROS(TIMESTAMP_MICROS(0) + ");
        if (compound) w.Append('(');
        writeDuration();
        if (compound) w.Append(')');
        w.Append("), ").Append(DurationPartMicros(part)).Append(')');
    }

    /// <summary><c>JSON_VALUE(doc, '$.labels[0]')</c>: one path, the index in it.</summary>
    public override void WriteJsonListIndex(StringBuilder w, SqlWriter writeBase, IReadOnlyList<string> path, long index)
    {
        w.Append("JSON_VALUE(");
        writeBase();
        w.Append(", '$");
        AppendJsonSteps(w, path, EscapeJsonFieldName);
        w.Append('[').Append(index).Append("]')");
    }

    /// <summary>A literal above 2^63 - 1, the largest <c>INT64</c> literal, is <c>NUMERIC '...'</c>.</summary>
    public override void WriteUintLiteral(StringBuilder w, ulong value)
    {
        string digits = value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (value > long.MaxValue)
        {
            w.Append("NUMERIC '").Append(digits).Append('\'');
        }
        else
        {
            w.Append(digits);
        }
    }

    /// <summary>False: BigQuery has no array of arrays.</summary>
    public override bool SupportsListsOfLists => false;

    /// <summary>True: <c>DIV</c> of two <c>INT64</c>s.</summary>
    public override bool DurationTotalIsInteger => true;

    /// <summary><c>JSON_VALUE_ARRAY(x)</c>.</summary>
    public override void WriteJsonListAsArray(StringBuilder w, bool isJsonb, SqlWriter writeJson)
    {
        w.Append("JSON_VALUE_ARRAY(");
        writeJson();
        w.Append(')');
    }

    /// <summary><c>ARRAY(SELECT CAST(e AS INT64) FROM UNNEST(JSON_VALUE_ARRAY(x)) AS e)</c>, or <c>FLOAT64</c>.</summary>
    public override void WriteJsonNumberListAsArray(StringBuilder w, bool isJsonb, SqlWriter writeJson, bool isDouble)
    {
        w.Append("ARRAY(SELECT CAST(e AS ").Append(isDouble ? "FLOAT64" : "INT64").Append(") FROM UNNEST(");
        WriteJsonListAsArray(w, isJsonb, writeJson);
        w.Append(") AS e)");
    }

    /// <summary>The JSON element as text, where it is used as a string (<see cref="IDialect.WriteJsonElementText"/>).</summary>
    public override void WriteJsonElementText(StringBuilder w, bool isJsonb, string iterVar) =>
        w.Append("JSON_VALUE(").Append(iterVar).Append(')');

}
