using System.Globalization;
using System.Text;
using Cel2Sql.Errors;

namespace Cel2Sql.Dialects.DuckDb;

/// <summary>
/// DuckDB dialect implementation.
/// Implements the <see cref="IDialect"/> interface for DuckDB-specific SQL generation.
///
/// <para>Ported from the Go <c>dialect/duckdb/dialect.go</c> implementation.</para>
/// </summary>
public sealed class DuckDbDialect : DialectBase, IIndexAdvisor
{
    public DuckDbDialect()
    {
    }

    public override DialectName Name => DialectName.DuckDb;

    // --- Literals ---

    public override void WriteBytesLiteral(StringBuilder w, byte[] value)
    {
        w.Append("'\\x");
        w.Append(Convert.ToHexString(value).ToLowerInvariant());
        w.Append('\'');
    }

    /// <summary>
    /// <c>'\xHH\xHH...'::BLOB</c>, every byte escaped. A string cast to BLOB reads
    /// <c>\xHH</c> as one byte and any other character as itself, so the hex digits must not
    /// be run together as in <see cref="WriteBytesLiteral"/>.
    /// </summary>
    public override void WriteTypedBytesLiteral(StringBuilder w, byte[] value)
    {
        w.Append('\'');
        foreach (byte b in value)
        {
            w.Append("\\x").Append(b.ToString("X2", CultureInfo.InvariantCulture));
        }
        w.Append("'::BLOB");
    }

    /// <summary>DuckDB has no <c>LENGTH</c> for a BLOB; <c>octet_length</c> counts its bytes.</summary>
    public override void WriteBytesLength(StringBuilder w, SqlWriter writeExpr)
    {
        w.Append("octet_length(");
        writeExpr();
        w.Append(')');
    }

    public override void WriteParamPlaceholder(StringBuilder w, int paramIndex)
    {
        w.Append('$').Append(paramIndex);
    }

    // --- Operators ---

    /// <summary>
    /// <c>regexp_matches(target, pattern)</c>, which finds the pattern anywhere in the string, as
    /// CEL's <c>matches()</c> does, on every DuckDB version. The <c>~</c> operator matches the
    /// whole string before DuckDB 2.0 and any part of it from 2.0, and <c>~*</c> does not exist
    /// before 2.0. A case-insensitive pattern passes the <c>'i'</c> option.
    /// </summary>
    public override void WriteRegexMatch(StringBuilder w, SqlWriter writeTarget, string pattern, bool caseInsensitive)
    {
        w.Append("regexp_matches(");
        writeTarget();
        w.Append(", ");
        WriteStringLiteral(w, pattern);
        if (caseInsensitive)
        {
            w.Append(", 'i'");
        }
        w.Append(')');
    }

    public override void WriteRegexMatchDynamic(StringBuilder w, SqlWriter writeTarget, SqlWriter writePattern)
    {
        w.Append("regexp_matches(");
        writeTarget();
        w.Append(", ");
        writePattern();
        w.Append(')');
    }

    public override void WriteLikeEscape(StringBuilder w)
    {
        w.Append(" ESCAPE '\\'");
    }

    public override void WriteArrayMembership(StringBuilder w, SqlWriter writeElem, SqlWriter writeArray)
    {
        writeElem();
        w.Append(" = ANY(");
        writeArray();
        w.Append(')');
    }

    // --- Type Casting ---

    /// <summary>
    /// <c>(v)::DOUBLE</c>; a value written in parentheses already, a chain of JSON steps
    /// (<c>(nums_doc-&gt;'nums'-&gt;&gt;0)::DOUBLE</c>), takes no second pair (conformance SPEC.md,
    /// "JSON lists", An element compared with a value).
    /// </summary>
    public override void WriteJsonNumber(StringBuilder w, SqlWriter writeValue)
    {
        int start = w.Length;
        writeValue();
        if (!OpenSearch.OpenSearchDialect.IsSingleParenGroup(w.ToString(start, w.Length - start)))
        {
            w.Insert(start, '(');
            w.Append(')');
        }
        w.Append("::DOUBLE");
    }

    public override void WriteTypeName(StringBuilder w, string celTypeName)
    {
        switch (celTypeName)
        {
            case "bool":
                w.Append("BOOLEAN");
                break;
            case "bytes":
                w.Append("BLOB");
                break;
            case "double":
                w.Append("DOUBLE");
                break;
            case "int":
                w.Append("BIGINT");
                break;
            case "string":
                w.Append("VARCHAR");
                break;
            case "uint":
                w.Append("UBIGINT");
                break;
            default:
                w.Append(celTypeName.ToUpperInvariant());
                break;
        }
    }

    public override void WriteEpochExtract(StringBuilder w, SqlWriter writeExpr)
    {
        w.Append("EXTRACT(EPOCH FROM ");
        writeExpr();
        w.Append(")::BIGINT");
    }

    /// <summary><c>to_timestamp(n)</c> (conformance SPEC.md, "Timestamps from numbers").</summary>
    public override void WriteTimestampFromSeconds(StringBuilder w, SqlWriter writeSeconds) =>
        WriteFunctionOf(w, "to_timestamp", writeSeconds);

    /// <summary>
    /// <c>//</c>, which truncates toward zero, also for negatives, and is exact for a
    /// <c>BIGINT</c> beyond 2^53; <c>/</c> gives a <c>DOUBLE</c> (SPEC.md, "Integer division").
    /// </summary>
    public override string? IntDivisionOperator => "//";

    public override void WriteTimestampCast(StringBuilder w, SqlWriter writeExpr)
    {
        w.Append("CAST(");
        writeExpr();
        w.Append(" AS TIMESTAMPTZ)");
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

    /// <summary><c>array_length(x)</c>, as for a split: NULL for a NULL list, 0 for an empty one.</summary>
    public override void WriteListLength(StringBuilder w, SqlWriter writeExpr) => WriteSplitLength(w, writeExpr);

    public override void WriteArrayLength(StringBuilder w, int dimension, SqlWriter writeExpr)
    {
        w.Append("COALESCE(array_length(");
        writeExpr();
        w.Append("), 0)");
    }

    /// <summary>
    /// <c>array_length(x)</c>: NULL for the split of a NULL string, where the <c>COALESCE</c>
    /// of <see cref="WriteArrayLength"/> made it 0 (conformance SPEC.md, "Splitting a string").
    /// </summary>
    public override void WriteSplitLength(StringBuilder w, SqlWriter writeSplit)
    {
        w.Append("array_length(");
        writeSplit();
        w.Append(')');
    }

    public override void WriteListIndex(StringBuilder w, SqlWriter writeArray, SqlWriter writeIndex)
    {
        writeArray();
        w.Append('[');
        writeIndex();
        w.Append(" + 1]");
    }

    public override void WriteListIndexConst(StringBuilder w, SqlWriter writeArray, long index)
    {
        writeArray();
        w.Append('[').Append(index + 1).Append(']');
    }

    public override void WriteEmptyTypedArray(StringBuilder w, string typeName)
    {
        w.Append("[]::").Append(typeName).Append("[]");
    }

    // --- JSON ---

    public override void WriteJsonFieldAccess(StringBuilder w, SqlWriter writeBase, string fieldName, bool isFinal)
    {
        writeBase();
        string escapedField = EscapeJsonFieldName(fieldName);
        if (isFinal)
        {
            w.Append("->>'");
        }
        else
        {
            w.Append("->'");
        }
        w.Append(escapedField).Append('\'');
    }

    /// <summary>
    /// <c>CASE json_type(X) WHEN 'ARRAY' THEN ... WHEN 'OBJECT' THEN list_contains(json_keys(X), 'q') END</c>.
    /// </summary>
    public override void WriteJsonDynMembership(StringBuilder w, bool isJsonb, SqlWriter writeRoot, IReadOnlyList<string> path,
        SqlWriter writeJson, SqlWriter writeListForm, SqlWriter writeKey, bool mapOnly, bool coalesce,
        string? element, JsonSought sought, bool top) =>
        WriteJsonDynCase(w, () =>
        {
            w.Append("json_type(");
            writeJson();
            w.Append(')');
        }, "ARRAY", "OBJECT", writeListForm, () =>
        {
            w.Append("list_contains(json_keys(");
            writeJson();
            w.Append("), ");
            writeKey();
            w.Append(')');
        }, writeKey, mapOnly, coalesce, sought, top, nullColumnCase: true, guardsFailingKey: true);

    /// <summary>
    /// <c>EXISTS (SELECT 1 FROM (SELECT value AS "$value" FROM json_each(X)) WHERE ...)</c>:
    /// for a column <c>json_type("$value") IN ('VARCHAR', 'NULL') AND json_extract_string("$value",
    /// '$') IS NOT DISTINCT FROM v</c>, for a number a <c>CASE</c> on the element's JSON type;
    /// <c>json_extract_string</c> gives a number or a bool as its text.
    /// </summary>
    public override void WriteJsonListMembershipTyped(StringBuilder w, bool isJsonb, JsonSought sought, SqlWriter writeValue, SqlWriter writeJson)
    {
        w.Append("EXISTS (SELECT 1 FROM (SELECT value AS \"$value\" FROM json_each(");
        writeJson();
        if (sought == JsonSought.Number)
        {
            w.Append(")) WHERE CASE WHEN json_type(\"$value\") IN ('BIGINT', 'UBIGINT', 'DOUBLE') THEN (\"$value\"->>'$')::DOUBLE = ");
            writeValue();
            w.Append(" ELSE FALSE END)");
            return;
        }
        if (sought is JsonSought.NumberValue or JsonSought.BoolValue)
        {
            // A NULL value is CEL's null, equal to a JSON null element only.
            bool number = sought == JsonSought.NumberValue;
            w.Append(number
                ? ")) WHERE CASE WHEN json_type(\"$value\") IN ('BIGINT', 'UBIGINT', 'DOUBLE') THEN (\"$value\"->>'$')::DOUBLE = "
                : ")) WHERE CASE WHEN json_type(\"$value\") = 'BOOLEAN' THEN (\"$value\"->>'$')::BOOLEAN = ");
            writeValue();
            w.Append(" WHEN json_type(\"$value\") = 'NULL' THEN ");
            writeValue();
            w.Append(" IS NULL ELSE FALSE END)");
            return;
        }
        w.Append(")) WHERE json_type(\"$value\") IN ('VARCHAR', 'NULL') AND json_extract_string(\"$value\", '$') IS NOT DISTINCT FROM ");
        writeValue();
        w.Append(')');
    }

    public override void WriteJsonExistence(StringBuilder w, bool isJsonb, string fieldName, SqlWriter writeBase)
    {
        w.Append("json_exists(");
        writeBase();
        string escapedField = EscapeJsonFieldName(fieldName);
        w.Append(", '$.").Append(escapedField).Append("')");
    }

    /// <summary><c>json_type(r) = 'ARRAY'</c>.</summary>
    public override void WriteJsonElementIsArray(StringBuilder w, bool isJsonb, string iterVar) =>
        w.Append("json_type(").Append(iterVar).Append(") = 'ARRAY'");

    /// <summary><c>json_type(r, '$[0]') IN ('BIGINT', 'UBIGINT', 'DOUBLE')</c>.</summary>
    public override void WriteJsonElementIndexIsType(StringBuilder w, bool isJsonb, string iterVar, long index, JsonElementKind? kind) =>
        w.Append("json_type(").Append(iterVar).Append(", '$[").Append(index).Append("]')")
            .Append(kind switch
            {
                JsonElementKind.Number => " IN ('BIGINT', 'UBIGINT', 'DOUBLE')",
                JsonElementKind.String => " = 'VARCHAR'",
                JsonElementKind.Bool => " = 'BOOLEAN'",
                _ => " = 'NULL'",
            });

    /// <summary><c>json_extract_string(r, '$[0]')::DOUBLE</c>.</summary>
    public override void WriteJsonElementIndexAs(StringBuilder w, bool isJsonb, string iterVar, long index, JsonElementKind kind) =>
        w.Append("json_extract_string(").Append(iterVar).Append(", '$[").Append(index).Append("]')")
            .Append(kind switch { JsonElementKind.Number => "::DOUBLE", JsonElementKind.Bool => "::BOOLEAN", _ => "" });

    /// <summary>
    /// <c>json_type(r) IN ('BIGINT', 'UBIGINT', 'DOUBLE')</c>, <c>= 'VARCHAR'</c>, <c>= 'BOOLEAN'</c>
    /// (conformance SPEC.md, "Loop elements compared with a value").
    /// </summary>
    public override void WriteJsonElementIsType(StringBuilder w, bool isJsonb, string iterVar, JsonElementKind kind) =>
        w.Append("json_type(").Append(iterVar).Append(')')
            .Append(kind switch
            {
                JsonElementKind.Number => " IN ('BIGINT', 'UBIGINT', 'DOUBLE')",
                JsonElementKind.String => " = 'VARCHAR'",
                _ => " = 'BOOLEAN'",
            });

    /// <summary><c>(r-&gt;&gt;'$')::DOUBLE</c>, <c>(r-&gt;&gt;'$')</c>, <c>(r-&gt;&gt;'$')::BOOLEAN</c>.</summary>
    public override void WriteJsonElementAs(StringBuilder w, bool isJsonb, string iterVar, JsonElementKind kind) =>
        w.Append('(').Append(iterVar).Append("->>'$')")
            .Append(kind switch { JsonElementKind.Number => "::DOUBLE", JsonElementKind.Bool => "::BOOLEAN", _ => "" });

    /// <summary><c>r IS NULL</c>: <c>CAST(... AS JSON[])</c> gives SQL NULL for a JSON null element.</summary>
    public override void WriteJsonElementNullTest(StringBuilder w, bool isJsonb, string iterVar, bool negated) =>
        w.Append(iterVar).Append(negated ? " IS NOT NULL" : " IS NULL");

    public override void WriteJsonArrayElements(StringBuilder w, bool isJsonb, bool asText, SqlWriter writeExpr)
    {
        w.Append("json_each(");
        writeExpr();
        w.Append(')');
    }

    /// <summary>
    /// <c>json_array_length(x)</c>: the length of an empty JSON array is 0, so there is no COALESCE, which would make
    /// a missing list 0 (conformance SPEC.md, "Missing keys and JSON null").
    /// </summary>
    public override void WriteJsonArrayLength(StringBuilder w, bool isJsonb, SqlWriter writeExpr)
    {
        w.Append("json_array_length(");
        writeExpr();
        w.Append(')');
    }

    /// <summary>
    /// <c>json_type(x-&gt;'k') = 'NULL'</c>: <c>'NULL'</c> for a JSON null, and NULL for a
    /// missing key (conformance SPEC.md, "Missing keys and JSON null"). The access is a
    /// function argument; a chain of two or more steps is parenthesised, as every such chain
    /// is (conformance SPEC.md, "JSON access on DuckDB", and "Missing keys and JSON null", A
    /// value several keys deep: <c>json_type((x-&gt;'a'-&gt;'b')) = 'NULL'</c>).
    /// </summary>
    public override void WriteJsonNullTest(StringBuilder w, bool isJsonb, SqlWriter writeBase, IReadOnlyList<string> path)
    {
        w.Append("json_type(");
        if (path.Count > 1)
        {
            w.Append('(');
        }
        WriteJsonPathAccess(w, writeBase, path, isFinal: false);
        if (path.Count > 1)
        {
            w.Append(')');
        }
        w.Append(") = 'NULL'");
    }

    /// <summary>
    /// <c>json_type(x-&gt;0) = 'NULL'</c>, and <c>json_type((x-&gt;'k'-&gt;0)) = 'NULL'</c> for a
    /// chain of more than one step, parenthesized as the key chain of
    /// <see cref="WriteJsonNullTest"/> is.
    /// </summary>
    public override void WriteJsonListIndexNullTest(StringBuilder w, bool isJsonb, SqlWriter writeBase, IReadOnlyList<string> path, long index)
    {
        w.Append("json_type(");
        if (path.Count == 0)
        {
            writeBase();
        }
        else
        {
            w.Append('(');
            WriteJsonPathAccess(w, writeBase, path, isFinal: false);
        }
        w.Append("->").Append(index.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (path.Count != 0) w.Append(')');
        w.Append(") = 'NULL'");
    }

    /// <summary>True (conformance SPEC.md, "has() where CEL fails").</summary>
    public override bool GuardsJsonKeyPresence => true;

    /// <summary><c>json_type(x-&gt;'a') = 'OBJECT'</c>, a chain of two steps or more in parentheses of its own.</summary>
    public override void WriteJsonIsObject(StringBuilder w, bool isJsonb, SqlWriter writeBase, IReadOnlyList<string> path) =>
        WriteJsonTypeIs(w, "json_type", "OBJECT", writeBase, path, parenthesizeChain: true);

    public override void WriteJsonExtractPath(StringBuilder w, IReadOnlyList<string> pathSegments, SqlWriter writeRoot)
    {
        w.Append("json_exists(");
        writeRoot();
        w.Append(", ");
        WriteJsonPathString(w, pathSegments, EscapeJsonFieldName, concatFunction: null);
        w.Append(')');
    }

    /// <summary><c>json_type(X) = 'NULL'</c>.</summary>
    public override void WriteJsonNullTestOfValue(StringBuilder w, bool isJsonb, SqlWriter writeJson)
    {
        w.Append("json_type(");
        writeJson();
        w.Append(") = 'NULL'");
    }

    /// <summary>
    /// <c>CASE WHEN json_type(tree-&gt;'n') IN ('BIGINT', 'UBIGINT', 'DOUBLE') THEN CASE WHEN
    /// (tree-&gt;&gt;'n')::DOUBLE BETWEEN 0 AND 2147483647 AND ... END END</c>.
    /// </summary>
    public override void WriteJsonIndexOfJsonNumber(StringBuilder w, bool isJsonb, SqlWriter writeBase, IReadOnlyList<string> path) =>
        WriteJsonIndexOfNumber(w, () =>
        {
            w.Append("json_type(");
            if (path.Count > 1) w.Append('(');
            WriteJsonPathAccess(w, writeBase, path, isFinal: false);
            if (path.Count > 1) w.Append(')');
            w.Append(") IN ('BIGINT', 'UBIGINT', 'DOUBLE')");
        }, () => WriteJsonNumber(w, () =>
        {
            if (path.Count > 1) w.Append('(');
            WriteJsonPathAccess(w, writeBase, path, isFinal: true);
            if (path.Count > 1) w.Append(')');
        }), "INTEGER");

    /// <summary>
    /// <c>EXISTS (SELECT 1 FROM (SELECT value AS "$value" FROM json_each(arr)) WHERE
    /// json_extract_string("$value", '$') = elem)</c>.
    /// The <c>value</c> column of <c>json_each</c> is JSON, and comparing it with a string
    /// parses the string as JSON, which fails ("Malformed JSON"); <c>json_extract_string</c>
    /// gives the element as text.
    /// </summary>
    public override void WriteJsonArrayMembership(StringBuilder w, string jsonFunc, SqlWriter writeElem, SqlWriter writeArray)
    {
        WriteJsonEachMembership(w, writeElem, writeArray);
    }

    /// <summary>As <see cref="WriteJsonArrayMembership"/>.</summary>
    public override void WriteNestedJsonArrayMembership(StringBuilder w, SqlWriter writeElem, SqlWriter writeArray)
    {
        WriteJsonEachMembership(w, writeElem, writeArray);
    }

    /// <summary>
    /// <c>v IN (SELECT json_extract_string(value, '$') FROM json_each(X) WHERE ... IS NOT NULL)</c>:
    /// the value sought outside the subquery, where json_each's <c>key</c> and <c>value</c> cannot
    /// hide a column of that name; false, as the literal form is, for a list holding a JSON null.
    /// </summary>
    public override void WriteJsonArrayMembershipOfExpression(StringBuilder w, string jsonFunc, SqlWriter writeElem, SqlWriter writeArray, bool nested = false, bool nullIsFalse = false)
    {
        if (nullIsFalse) w.Append("COALESCE(");
        writeElem();
        w.Append(" IN (SELECT json_extract_string(value, '$') FROM json_each(");
        writeArray();
        w.Append(") WHERE json_extract_string(value, '$') IS NOT NULL)");
        if (nullIsFalse) w.Append(", FALSE)");
    }

    private static void WriteJsonEachMembership(StringBuilder w, SqlWriter writeElem, SqlWriter writeArray)
    {
        // json_each's columns under a name no CEL identifier can be, so a bare name in the
        // value sought is a column of the outer row (conformance SPEC.md, "Columns of a loop
        // source").
        w.Append("EXISTS (SELECT 1 FROM (SELECT value AS \"$value\" FROM json_each(");
        writeArray();
        w.Append(")) WHERE json_extract_string(\"$value\", '$') = ");
        writeElem();
        w.Append(')');
    }

    /// <summary>
    /// True: before DuckDB 2.0, <c>-&gt;</c> and <c>-&gt;&gt;</c> bind more loosely than whatever
    /// stands to their left, and 2.0 misreads a chain of them followed by a comparison. See
    /// <see cref="IDialect.JsonAccessNeedsParentheses"/>.
    /// </summary>
    public override bool JsonAccessNeedsParentheses => true;

    // --- Timestamps ---

    /// <summary>
    /// <c>INTERVAL 30 MINUTE</c>. DuckDB's parser rejects a signed number there
    /// (<c>INTERVAL -30 MINUTE</c> is a syntax error on every version), so a negative value is
    /// written in parentheses: <c>INTERVAL (-30) MINUTE</c>.
    /// </summary>
    public override void WriteDuration(StringBuilder w, long value, string unit)
    {
        w.Append("INTERVAL ");
        if (value < 0)
        {
            w.Append('(').Append(value.ToString(CultureInfo.InvariantCulture)).Append(')');
        }
        else
        {
            w.Append(value.ToString(CultureInfo.InvariantCulture));
        }
        w.Append(' ').Append(unit);
    }

    /// <summary>
    /// <c>INTERVAL n UNIT</c> for an unsigned integer literal, and the quantity in parentheses
    /// otherwise, <c>INTERVAL (-2) DAY</c>, <c>INTERVAL (age - 19) DAY</c>,
    /// <c>INTERVAL ($1) DAY</c>: DuckDB rejects <c>INTERVAL -2 DAY</c> and <c>INTERVAL $1 DAY</c>
    /// as syntax errors (conformance SPEC.md, "Intervals").
    /// </summary>
    public override void WriteInterval(StringBuilder w, SqlWriter writeValue, string unit)
    {
        w.Append("INTERVAL ");
        int start = w.Length;
        writeValue();
        if (!IsUnsignedInteger(w, start))
        {
            w.Insert(start, '(');
            w.Append(')');
        }
        w.Append(' ').Append(unit);
    }

    public override void WriteExtract(StringBuilder w, string part, SqlWriter writeExpr, SqlWriter writeTz)
    {
        if (part == "MILLISECOND")
        {
            // MILLISECONDS counts the seconds too (7123); CEL's getMilliseconds() is the 123
            // within the second.
            w.Append("EXTRACT(MILLISECONDS FROM ");
            WriteAtTimeZone(w, writeExpr, writeTz);
            w.Append(") % 1000");
            return;
        }
        // DOW is 0 for Sunday, as in CEL. SECOND is a whole number on DuckDB.
        w.Append("EXTRACT(").Append(part).Append(" FROM ");
        WriteAtTimeZone(w, writeExpr, writeTz);
        w.Append(')');
    }

    public override bool ExtractHasTopLevelOperator(string part) => part == "MILLISECOND";

    // --- String Functions ---

    public override void WriteContains(StringBuilder w, SqlWriter writeHaystack, SqlWriter writeNeedle)
    {
        w.Append("CONTAINS(");
        writeHaystack();
        w.Append(", ");
        writeNeedle();
        w.Append(')');
    }

    public override void WriteSplit(StringBuilder w, SqlWriter writeStr, SqlWriter writeDelim)
    {
        w.Append("STRING_SPLIT(");
        writeStr();
        w.Append(", ");
        writeDelim();
        w.Append(')');
    }

    /// <summary>
    /// 0 and 1: <c>CASE WHEN s IS NOT NULL THEN []::text[] | [s] END</c>. 2 or more:
    /// <c>STRING_SPLIT</c> has no limit, so where the whole split <c>A</c> has more than
    /// <c>n</c> pieces the first <c>n - 1</c> are kept and the rest joined back with the
    /// delimiter as the last: <c>CASE WHEN array_length(A) &gt; n THEN A[1:n-1] ||
    /// [array_to_string(A[n:], d)] ELSE A END</c> (conformance SPEC.md, "Splitting a string").
    /// </summary>
    public override void WriteSplitWithLimit(StringBuilder w, SqlWriter writeStr, SqlWriter writeDelim, long limit)
    {
        if (limit <= 1)
        {
            WriteSplitOfAtMostOne(w, writeStr, limit, "[]::text[]", "[", "]");
            return;
        }
        w.Append("CASE WHEN array_length(");
        WriteSplit(w, writeStr, writeDelim);
        w.Append(") > ").Append(limit).Append(" THEN ");
        WriteSplit(w, writeStr, writeDelim);
        w.Append("[1:").Append(limit - 1).Append("] || [array_to_string(");
        WriteSplit(w, writeStr, writeDelim);
        w.Append('[').Append(limit).Append(":], ");
        writeDelim();
        w.Append(")] ELSE ");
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
        // DuckDB's printf() supports C-style %s/%d/%f directly.
        w.Append("printf(");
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

    public override void WriteComprehensionSource(StringBuilder w, SqlWriter writeSource, string iterVar)
    {
        WriteUnnest(w, writeSource);
        w.Append(" AS _t(").Append(iterVar).Append(')');
    }

    /// <summary>
    /// <c>UNNEST(CAST(x AS VARCHAR[])) AS _t(v)</c>: the cast gives each element of the JSON
    /// array as text without its quotes on 1.4.5 to 2.0.0. <c>json_each(x) AS v</c> would name
    /// the row, a struct, and <c>UNNEST</c> of JSON fails. Elements that are JSON values
    /// (objects whose fields the comprehension reads) are cast to <c>JSON[]</c> instead.
    /// </summary>
    public override void WriteJsonArrayComprehensionSource(
        StringBuilder w, bool isJsonb, bool asText, SqlWriter writeJson, SqlWriter writeText, string iterVar)
    {
        w.Append("UNNEST(CAST(");
        writeJson();
        w.Append(asText ? " AS VARCHAR[])) AS _t(" : " AS JSON[])) AS _t(").Append(iterVar).Append(')');
    }

    public override void WriteArraySubqueryOpen(StringBuilder w)
    {
        w.Append("ARRAY(SELECT ");
    }

    public override void WriteArraySubqueryExprClose(StringBuilder w)
    {
        // No-op for DuckDB
    }

    // --- Struct ---

    public override void WriteStructOpen(StringBuilder w)
    {
        w.Append("ROW(");
    }

    // --- Validation ---

    public override int MaxIdentifierLength => DuckDbValidation.MaxIdentifierLength;

    public override void ValidateFieldName(string name)
    {
        DuckDbValidation.ValidateFieldName(name);
    }

    public override IReadOnlySet<string> ReservedKeywords => DuckDbValidation.GetReservedKeywords();

    // --- Regex ---

    public override RegexResult ConvertRegex(string re2Pattern)
    {
        return DuckDbRegex.ConvertRe2ToDuckDb(re2Pattern);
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
            PatternType.Comparison => new IndexRecommendation(col, "ART",
                string.Format(CultureInfo.InvariantCulture, "CREATE INDEX idx_{0} ON {1} ({2});", safeName, table, col),
                string.Format(CultureInfo.InvariantCulture, "Comparison operations on '{0}' benefit from an ART index for efficient range queries and equality checks", col)),
            PatternType.JsonAccess => new IndexRecommendation(col, "ART",
                string.Format(CultureInfo.InvariantCulture, "CREATE INDEX idx_{0}_json ON {1} ({2});", safeName, table, col),
                string.Format(CultureInfo.InvariantCulture, "JSON field access on '{0}' may benefit from an ART index", col)),
            PatternType.RegexMatch => null,
            PatternType.ArrayMembership => new IndexRecommendation(col, "ART",
                string.Format(CultureInfo.InvariantCulture, "CREATE INDEX idx_{0} ON {1} ({2});", safeName, table, col),
                string.Format(CultureInfo.InvariantCulture, "Array operations on '{0}' may benefit from an ART index", col)),
            PatternType.ArrayComprehension => new IndexRecommendation(col, "ART",
                string.Format(CultureInfo.InvariantCulture, "CREATE INDEX idx_{0} ON {1} ({2});", safeName, table, col),
                string.Format(CultureInfo.InvariantCulture, "Array operations on '{0}' may benefit from an ART index", col)),
            PatternType.JsonArrayComprehension => new IndexRecommendation(col, "ART",
                string.Format(CultureInfo.InvariantCulture, "CREATE INDEX idx_{0}_json ON {1} ({2});", safeName, table, col),
                string.Format(CultureInfo.InvariantCulture, "JSON array comprehension on '{0}' may benefit from an ART index", col)),
            _ => throw new ArgumentOutOfRangeException(nameof(pattern)),
        };
    }

    public IReadOnlyList<PatternType> SupportedPatterns()
    {
        return new[]
        {
            PatternType.Comparison, PatternType.JsonAccess, PatternType.ArrayMembership,
            PatternType.ArrayComprehension, PatternType.JsonArrayComprehension,
        };
    }

    // --- Internal helpers ---

    private static string EscapeJsonFieldName(string fieldName)
    {
        return fieldName.Replace("'", "''");
    }

    private static string SanitizeIndexName(string column)
    {
        string sanitized = column.Replace(".", "_").Replace(" ", "_").Replace("-", "_");
        return sanitized.Length > 50 ? sanitized.Substring(0, 50) : sanitized;
    }

    /// <summary><c>CAST(x-&gt;&gt;'k' AS UBIGINT)</c>.</summary>
    public override void WriteJsonUint(StringBuilder w, SqlWriter writeValue)
    {
        w.Append("CAST(");
        writeValue();
        w.Append(" AS UBIGINT)");
    }

    /// <summary>True: <c>ARRAY(SELECT ...)</c> over a NULL list is an empty list.</summary>
    public override bool GuardsConcatenationAggregates => true;

    /// <summary><c>CAST(x AS VARCHAR[])</c>.</summary>
    public override void WriteJsonListAsArray(StringBuilder w, bool isJsonb, SqlWriter writeJson)
    {
        w.Append("CAST(");
        writeJson();
        w.Append(" AS VARCHAR[])");
    }

    /// <summary>
    /// <c>epoch_us(d) // n</c>, <c>n</c> the microseconds in the unit: <c>epoch_us</c> is the
    /// length of <c>d</c> in whole microseconds, a <c>BIGINT</c>, and <c>//</c> truncates it
    /// toward zero, where <c>EXTRACT(EPOCH ...)</c> is a <c>DOUBLE</c> that loses the last digit
    /// (1001 ms gave 1000; conformance SPEC.md, "Duration accessors", suite v0.23.0).
    /// </summary>
    public override void WriteDurationTotal(StringBuilder w, string part, SqlWriter writeDuration, bool compound)
    {
        w.Append("epoch_us(");
        writeDuration();
        w.Append(") // ").Append(DurationPartMicros(part));
    }

    /// <summary>True: <c>... // n</c>.</summary>
    public override bool DurationTotalHasTopLevelOperator => true;

    /// <summary>True: <c>epoch_us(d) // n</c> is a <c>BIGINT</c>.</summary>
    public override bool DurationTotalIsInteger => true;

    /// <summary><c>CAST(x AS BIGINT[])</c>, or <c>DOUBLE[]</c>.</summary>
    public override void WriteJsonNumberListAsArray(StringBuilder w, bool isJsonb, SqlWriter writeJson, bool isDouble)
    {
        w.Append("CAST(");
        writeJson();
        w.Append(isDouble ? " AS DOUBLE[])" : " AS BIGINT[])");
    }

    /// <summary>The JSON element as text, where it is used as a string (<see cref="IDialect.WriteJsonElementText"/>).</summary>
    public override void WriteJsonElementText(StringBuilder w, bool isJsonb, string iterVar) =>
        w.Append('(').Append(iterVar).Append("->>'$')");

}
