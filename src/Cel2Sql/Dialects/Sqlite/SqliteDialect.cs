using System.Globalization;
using System.Text;
using Cel2Sql.Errors;

namespace Cel2Sql.Dialects.Sqlite;

/// <summary>
/// SQLite dialect implementation.
/// Implements the <see cref="IDialect"/> interface for SQLite-specific SQL generation.
///
/// <para>Ported from the Go <c>dialect/sqlite/dialect.go</c> implementation.</para>
/// </summary>
public sealed class SqliteDialect : DialectBase, IIndexAdvisor
{
    public SqliteDialect()
    {
    }

    public override DialectName Name => DialectName.Sqlite;

    // --- Literals ---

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

    public override void WriteRegexMatch(StringBuilder w, SqlWriter writeTarget, string pattern, bool caseInsensitive)
    {
        throw ConversionException.Of("Unsupported operation", "regex matching is not supported in SQLite");
    }

    public override void WriteRegexMatchDynamic(StringBuilder w, SqlWriter writeTarget, SqlWriter writePattern)
    {
        throw ConversionException.Of("Unsupported operation", "regex matching is not supported in SQLite");
    }

    public override void WriteLikeEscape(StringBuilder w)
    {
        w.Append(" ESCAPE '\\'");
    }

    public override void WriteArrayMembership(StringBuilder w, SqlWriter writeElem, SqlWriter writeArray)
    {
        writeElem();
        w.Append(" IN (SELECT value FROM ");
        WriteJsonEach(w, writeArray);
        w.Append(')');
    }

    /// <summary>
    /// <c>json_each(X)</c>, or where <paramref name="writeArg"/> reads a column named as one of
    /// json_each's own (<see cref="SourceColumnArgument"/>) <c>(SELECT X AS "$json"),
    /// json_each("$json")</c>: SQLite reads an argument as a constraint on the function's
    /// hidden columns, so <c>json_each(value)</c> reads its own <c>value</c> (conformance
    /// SPEC.md, "Columns of a loop source"). Written after <c>FROM</c>.
    /// </summary>
    private static void WriteJsonEach(StringBuilder w, SqlWriter writeArg)
    {
        if (SourceColumnArgument.IsMarked(writeArg))
        {
            w.Append("(SELECT ");
            writeArg();
            w.Append(" AS \"$json\"), json_each(\"$json\")");
            return;
        }
        w.Append("json_each(");
        writeArg();
        w.Append(')');
    }

    /// <summary>
    /// <c>(SELECT value AS "$value"[, type AS "$type"] FROM json_each(X))</c>, or with
    /// <c>key AS "$key"</c>: json_each's columns under names no CEL identifier can be, so a
    /// bare name inside the subquery is a column of the outer row (conformance SPEC.md,
    /// "Columns of a loop source").
    /// </summary>
    private static void WriteJsonEachRenamed(StringBuilder w, string columns, SqlWriter writeArg)
    {
        w.Append("(SELECT ").Append(columns).Append(" FROM ");
        WriteJsonEach(w, writeArg);
        w.Append(')');
    }

    /// <summary>
    /// <c>r."$type" IN ('integer', 'real')</c>, <c>= 'text'</c>, <c>IN ('true', 'false')</c>:
    /// json_each's type of the element (conformance SPEC.md, "Loop elements compared with a value").
    /// </summary>
    public override void WriteJsonElementIsType(StringBuilder w, bool isJsonb, string iterVar, JsonElementKind kind) =>
        w.Append(iterVar).Append(".\"$type\"")
            .Append(kind switch
            {
                JsonElementKind.Number => " IN ('integer', 'real')",
                JsonElementKind.String => " = 'text'",
                _ => " IN ('true', 'false')",
            });

    /// <summary><c>r."$type" = 'array'</c>.</summary>
    public override void WriteJsonElementIsArray(StringBuilder w, bool isJsonb, string iterVar) =>
        w.Append(iterVar).Append(".\"$type\" = 'array'");

    /// <summary><c>json_type(r."$value", '$[0]') IN ('integer', 'real')</c>.</summary>
    public override void WriteJsonElementIndexIsType(StringBuilder w, bool isJsonb, string iterVar, long index, JsonElementKind? kind) =>
        w.Append("json_type(").Append(iterVar).Append(".\"$value\", '$[").Append(index).Append("]')")
            .Append(kind switch
            {
                JsonElementKind.Number => " IN ('integer', 'real')",
                JsonElementKind.String => " = 'text'",
                JsonElementKind.Bool => " IN ('true', 'false')",
                _ => " = 'null'",
            });

    /// <summary><c>json_extract(r."$value", '$[0]')</c>, <c>(json_type(r."$value", '$[0]') = 'true')</c>.</summary>
    public override void WriteJsonElementIndexAs(StringBuilder w, bool isJsonb, string iterVar, long index, JsonElementKind kind)
    {
        if (kind == JsonElementKind.Bool)
        {
            w.Append("(json_type(").Append(iterVar).Append(".\"$value\", '$[").Append(index).Append("]') = 'true')");
            return;
        }
        w.Append("json_extract(").Append(iterVar).Append(".\"$value\", '$[").Append(index).Append("]')");
    }

    /// <summary><c>r."$value"</c>, and for a boolean <c>(r."$type" = 'true')</c>: json_each gives <c>true</c> as 1.</summary>
    public override void WriteJsonElementAs(StringBuilder w, bool isJsonb, string iterVar, JsonElementKind kind)
    {
        if (kind == JsonElementKind.Bool)
        {
            w.Append('(').Append(iterVar).Append(".\"$type\" = 'true')");
            return;
        }
        w.Append(iterVar).Append(".\"$value\"");
    }

    /// <summary><c>r."$type" = 'true'</c>.</summary>
    public override bool WriteJsonElementBoolLiteralComparison(StringBuilder w, bool isJsonb, string iterVar, bool literal, bool equals)
    {
        w.Append(iterVar).Append(".\"$type\"").Append(equals ? " = '" : " != '").Append(literal ? "true" : "false").Append('\'');
        return true;
    }

    /// <summary><c>CASE WHEN r."$type" = 'array' THEN json_extract(r."$value", '$[0]') END</c>.</summary>
    public override void WriteJsonElementIndexGuarded(StringBuilder w, bool isJsonb, string iterVar, SqlWriter writeElement,
        IReadOnlyList<string> path, SqlWriter read)
    {
        w.Append("CASE WHEN ").Append(iterVar).Append(".\"$type\" = 'array' THEN ");
        read();
        w.Append(" END");
    }

    /// <summary><c>r."$type" = 'null'</c>.</summary>
    public override void WriteJsonElementNullTest(StringBuilder w, bool isJsonb, string iterVar, bool negated) =>
        w.Append(iterVar).Append(".\"$type\"").Append(negated ? " != 'null'" : " = 'null'");

    /// <summary>True: json_each reads its arguments as constraints on its hidden columns.</summary>
    public override bool LoopSourceArgumentsReadOwnColumns => true;

    private const string ValueColumns = "value AS \"$value\"";
    private const string ElementColumns = "value AS \"$value\", type AS \"$type\"";
    private const string KeyColumns = "key AS \"$key\"";

    // --- Type Casting ---

    public override void WriteJsonNumber(StringBuilder w, SqlWriter writeValue)
    {
        w.Append('(');
        writeValue();
        w.Append(") + 0");
    }

    /// <summary>
    /// Unsupported: SQLite lists are JSON text and SQLite has no function that joins two JSON
    /// arrays; <c>a || b</c> joins their texts, <c>[1][2,3]</c>, which is not JSON
    /// (conformance SPEC.md, "Lists on SQLite").
    /// </summary>
    public override void WriteListConcat(StringBuilder w, SqlWriter writeLhs, SqlWriter writeRhs)
    {
        throw ConversionException.Of("Unsupported operation", "list concatenation is not supported in SQLite");
    }

    public override void WriteTypeName(StringBuilder w, string celTypeName)
    {
        switch (celTypeName)
        {
            case "bool":
                w.Append("INTEGER");
                break;
            case "bytes":
                w.Append("BLOB");
                break;
            case "double":
                w.Append("REAL");
                break;
            case "int":
                w.Append("INTEGER");
                break;
            case "string":
                w.Append("TEXT");
                break;
            case "uint":
                w.Append("INTEGER");
                break;
            default:
                w.Append(celTypeName.ToUpperInvariant());
                break;
        }
    }

    public override void WriteEpochExtract(StringBuilder w, SqlWriter writeExpr)
    {
        w.Append("CAST(strftime('%s', ");
        writeExpr();
        w.Append(") AS INTEGER)");
    }

    public override void WriteTimestampCast(StringBuilder w, SqlWriter writeExpr)
    {
        w.Append("datetime(");
        writeExpr();
        w.Append(')');
    }

    /// <summary>
    /// <c>datetime(n, 'unixepoch')</c>: without the modifier SQLite reads the number as a Julian
    /// day number (conformance SPEC.md, "Timestamps from numbers").
    /// </summary>
    public override void WriteTimestampFromSeconds(StringBuilder w, SqlWriter writeSeconds)
    {
        w.Append("datetime(");
        writeSeconds();
        w.Append(", 'unixepoch')");
    }

    /// <summary>
    /// <c>datetime(s)</c> for a whole second, or a fraction of zeros only, whose text then
    /// equals a whole second stored without a fraction; <c>strftime('%Y-%m-%d %H:%M:%f', s)</c>
    /// for a fraction of one to three digits, which <c>datetime()</c> drops; and an
    /// unsupported-dialect-feature error for four digits or more, which <c>%f</c>, keeping
    /// milliseconds only, cannot hold (conformance SPEC.md, "Timestamp literals").
    /// </summary>
    public override void WriteTimestampLiteral(StringBuilder w, string literal, SqlWriter writeLiteral)
    {
        int digits = CheckLiteralFraction(literal);
        if (digits == 0)
        {
            WriteTimestampCast(w, writeLiteral);
            return;
        }
        w.Append(FractionalTimestampOpen);
        writeLiteral();
        w.Append(')');
    }

    /// <summary>
    /// The number of digits of the fraction of a second of a timestamp literal
    /// (<see cref="TimestampFraction.Digits"/>); throws an unsupported-dialect-feature error for
    /// more than three, which SQLite, keeping milliseconds only, cannot hold.
    /// </summary>
    private static int CheckLiteralFraction(string literal)
    {
        int digits = TimestampFraction.Digits(literal);
        if (digits > 3)
        {
            throw ConversionException.Of(ErrorMessages.UnsupportedDialectFeature,
                "a timestamp literal finer than a millisecond is not supported in SQLite");
        }
        return digits;
    }

    /// <summary>True: a comparison of two timestamps compares their <c>julianday()</c>.</summary>
    public override bool ComparesTimestampOperands => true;

    /// <summary>
    /// One side of a comparison of two timestamps as its <c>julianday()</c>:
    /// <c>julianday(x)</c> for a column or another timestamp expression, <c>julianday(s)</c> for a
    /// literal <c>timestamp(s)</c>, written as it is (<c>julianday()</c> reads its <c>T</c> and
    /// <c>Z</c>), and so is <c>timestamp(s)</c> of a string that is not a literal,
    /// <c>julianday(s)</c> rather than <c>julianday(datetime(s))</c>, as <c>datetime()</c> drops a
    /// fraction of a second; and <c>julianday(x, m1, m2, ...)</c> for <c>x</c> moved by durations or
    /// intervals whose modifiers are <c>m1</c>, <c>m2</c>, ..., each negated for <c>-</c>. SQLite
    /// holds a timestamp as text, which compares as time only when both sides have as many digits
    /// in their fraction, and <c>datetime(x, m)</c> drops the fraction; <c>julianday()</c> reads
    /// either to the millisecond (conformance SPEC.md, "Timestamp comparisons on SQLite"). A
    /// literal with a fraction finer than a millisecond fails, as in
    /// <see cref="WriteTimestampLiteral"/>.
    /// </summary>
    public override void WriteTimestampComparisonOperand(StringBuilder w, TimestampOperand operand)
    {
        if (operand.Literal != null)
        {
            CheckLiteralFraction(operand.Literal);
        }
        w.Append("julianday(");
        if (operand.WriteSeconds != null)
        {
            // timestamp(n) of an int: julianday(n, 'unixepoch', m...).
            operand.WriteSeconds();
            w.Append(", 'unixepoch'");
        }
        else
        {
            (operand.WriteString ?? operand.Write)();
        }
        foreach (TimestampMove move in operand.Moves)
        {
            w.Append(", ");
            int start = w.Length;
            move.Write();
            if ("-".Equals(move.Op, StringComparison.Ordinal))
            {
                NegateModifier(w, start);
            }
        }
        w.Append(')');
    }

    /// <summary>
    /// Opens the form of a timestamp with a fraction of a second: a timestamp literal with one
    /// (<see cref="WriteTimestampLiteral"/>), and arithmetic on a timestamp
    /// (<see cref="WriteTimestampArithmetic"/>).
    /// </summary>
    private const string FractionalTimestampOpen = "strftime('%Y-%m-%d %H:%M:%f', ";

    // --- Arrays ---

    public override void WriteArrayLiteralOpen(StringBuilder w)
    {
        w.Append("json_array(");
    }

    public override void WriteArrayLiteralClose(StringBuilder w)
    {
        w.Append(')');
    }

    /// <summary><c>json_array_length(x)</c>: NULL for a NULL list, 0 for an empty one.</summary>
    public override void WriteListLength(StringBuilder w, SqlWriter writeExpr)
    {
        w.Append("json_array_length(");
        writeExpr();
        w.Append(')');
    }

    /// <summary><c>x IS v</c> and <c>x IS NOT v</c>.</summary>
    public override void WriteNullSafeComparison(StringBuilder w, bool negate, SqlWriter writeLhs, SqlWriter writeRhs)
    {
        writeLhs();
        w.Append(negate ? " IS NOT " : " IS ");
        writeRhs();
    }

    public override void WriteArrayLength(StringBuilder w, int dimension, SqlWriter writeExpr)
    {
        w.Append("COALESCE(json_array_length(");
        writeExpr();
        w.Append("), 0)");
    }

    public override void WriteListIndex(StringBuilder w, SqlWriter writeArray, SqlWriter writeIndex)
    {
        w.Append("json_extract(");
        writeArray();
        // || binds more tightly than every other binary operator on SQLite, so the index is
        // always in parentheses: '$[' || n + 1 || ']' is ('$[' || n) + (1 || ']'), a number
        // (conformance SPEC.md, "Computed list indexes").
        w.Append(", '$[' || (");
        writeIndex();
        w.Append(") || ']')");
    }

    public override void WriteListIndexConst(StringBuilder w, SqlWriter writeArray, long index)
    {
        w.Append("json_extract(");
        writeArray();
        w.Append(", '$[").Append(index).Append("]')");
    }

    public override void WriteEmptyTypedArray(StringBuilder w, string typeName)
    {
        w.Append("json_array()");
    }

    // --- JSON ---

    public override void WriteJsonFieldAccess(StringBuilder w, SqlWriter writeBase, string fieldName, bool isFinal)
    {
        string escapedField = EscapeJsonFieldName(fieldName);
        w.Append("json_extract(");
        writeBase();
        w.Append(", '$.").Append(escapedField).Append("')");
    }

    public override void WriteJsonExistence(StringBuilder w, bool isJsonb, string fieldName, SqlWriter writeBase)
    {
        string escapedField = EscapeJsonFieldName(fieldName);
        w.Append("json_type(");
        writeBase();
        w.Append(", '$.").Append(escapedField).Append("') IS NOT NULL");
    }

    public override void WriteJsonArrayElements(StringBuilder w, bool isJsonb, bool asText, SqlWriter writeExpr) =>
        WriteJsonEachRenamed(w, ElementColumns, writeExpr);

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

    /// <summary><c>json_type(x, '$.k[0]') = 'null'</c>.</summary>
    public override void WriteJsonListIndexNullTest(StringBuilder w, bool isJsonb, SqlWriter writeBase, IReadOnlyList<string> path, long index)
    {
        w.Append("json_type(");
        writeBase();
        w.Append(", '").Append(JsonIndexPath(path, index, EscapeJsonFieldName)).Append("') = 'null'");
    }

    public override void WriteJsonNullTest(StringBuilder w, bool isJsonb, SqlWriter writeBase, IReadOnlyList<string> path)
    {
        if (path.Count == 0)
        {
            throw new ArgumentException("A JSON path needs at least one key.", nameof(path));
        }
        w.Append("json_type(");
        writeBase();
        w.Append(", ");
        WriteOnePath(w, path);
        w.Append(") = 'null'");
    }

    /// <summary>
    /// <c>json_extract(x, '$.a.b')</c>: a path of several keys is one path. Nested,
    /// <c>json_extract(json_extract(x, '$.a'), '$.b')</c>, the inner call gives a JSON string as
    /// its text and the outer one reads that text as JSON (conformance SPEC.md, "JSON lists",
    /// suite v0.26.0); one path is NULL under a string, as a missing key is.
    /// </summary>
    public override void WriteJsonPathAccess(StringBuilder w, SqlWriter writeBase, IReadOnlyList<string> path, bool isFinal)
    {
        if (path.Count == 0)
        {
            throw new ArgumentException("A JSON path needs at least one key.", nameof(path));
        }
        w.Append("json_extract(");
        writeBase();
        w.Append(", ");
        WriteOnePath(w, path);
        w.Append(')');
    }

    // The path as a SQL string, '$.a[0].b', or '$.rows[' || (K) || '].a.b' with a computed index.
    private static void WriteOnePath(StringBuilder w, IReadOnlyList<string> path) =>
        WriteJsonPathString(w, path, EscapeJsonFieldName, concatFunction: null);

    /// <summary><c>json_type(X) = 'null'</c>.</summary>
    public override void WriteJsonNullTestOfValue(StringBuilder w, bool isJsonb, SqlWriter writeJson)
    {
        w.Append("json_type(");
        writeJson();
        w.Append(") = 'null'");
    }

    /// <summary>
    /// <c>CASE WHEN json_type(tree, '$.n') IN ('integer', 'real') THEN CASE WHEN
    /// json_extract(tree, '$.n') BETWEEN 0 AND 2147483647 AND ... END END</c>.
    /// </summary>
    public override void WriteJsonIndexOfJsonNumber(StringBuilder w, bool isJsonb, SqlWriter writeBase, IReadOnlyList<string> path) =>
        WriteJsonIndexOfNumber(w, () =>
        {
            w.Append("json_type(");
            writeBase();
            w.Append(", ");
            WriteOnePath(w, path);
            w.Append(") IN ('integer', 'real')");
        }, () => WriteJsonPathAccess(w, writeBase, path, isFinal: true), "INTEGER");

    /// <summary>True (conformance SPEC.md, "has() where CEL fails").</summary>
    public override bool GuardsJsonKeyPresence => true;

    /// <summary><c>json_type(x, '$.a') = 'object'</c>, <c>json_type(x)</c> for the column itself.</summary>
    public override void WriteJsonIsObject(StringBuilder w, bool isJsonb, SqlWriter writeBase, IReadOnlyList<string> path)
    {
        w.Append("json_type(");
        writeBase();
        if (path.Count != 0)
        {
            w.Append(", ");
            WriteOnePath(w, path);
        }
        w.Append(") = 'object'");
    }

    /// <summary>
    /// <c>json_each</c> gives a string element unquoted in <c>x.value</c>, so <c>json_type(x.value)</c>
    /// reads the string <c>"{}"</c> as an object; the element is an object where its
    /// <c>x.type</c> is <c>'object'</c>: <c>i.type = 'object'</c>. A parent below the element
    /// keeps the suite's <c>json_type(i.value, '$.sku') = 'object'</c>
    /// (<c>key_chains/loop_not_has_index_field</c>), which reads a string element holding an
    /// object's text as that object too; no case has such an element.
    /// </summary>
    public override void WriteJsonElementIsObject(StringBuilder w, bool isJsonb, string iterVar, SqlWriter writeElement, IReadOnlyList<string> path)
    {
        w.Append(iterVar).Append(".\"$type\" = 'object'");
        if (path.Count != 0)
        {
            w.Append(" AND ");
            WriteJsonIsObject(w, isJsonb, writeElement, path);
        }
    }

    /// <summary>True: <c>json_each</c> gives a string element holding JSON text as that text.</summary>
    public override bool TestsJsonElementTypeForPresence => true;

    /// <summary>
    /// <c>CASE json_type(root, '$.p') WHEN 'array' THEN ... WHEN 'object' THEN EXISTS (SELECT 1
    /// FROM json_each(X) WHERE key = 'q') END</c>, the type read by the one path from the root.
    /// </summary>
    public override void WriteJsonDynMembership(StringBuilder w, bool isJsonb, SqlWriter writeRoot, IReadOnlyList<string> path,
        SqlWriter writeJson, SqlWriter writeListForm, SqlWriter writeKey, bool mapOnly, bool coalesce,
        string? element, JsonSought sought, bool top) =>
        WriteJsonDynCase(w, () =>
        {
            if (element != null && path.Count == 0)
            {
                // The element's json_each type: json_type(r.value) reads a string element
                // holding JSON text as that text's type.
                w.Append(element).Append(".\"$type\"");
                return;
            }
            w.Append("json_type(");
            writeRoot();
            if (path.Count != 0)
            {
                w.Append(", ");
                WriteOnePath(w, path);
            }
            w.Append(')');
        }, "array", "object", writeListForm, () =>
        {
            w.Append("EXISTS (SELECT 1 FROM ");
            WriteJsonEachRenamed(w, KeyColumns, writeJson);
            w.Append(" WHERE \"$key\" = ");
            writeKey();
            w.Append(')');
        }, writeKey, mapOnly, coalesce, sought, top, nullColumnCase: false, guardsFailingKey: true);

    /// <summary>
    /// <c>EXISTS (SELECT 1 FROM (SELECT value AS "$value", type AS "$type" FROM json_each(X))
    /// WHERE "$type" IN ('text', 'null') AND "$value" IS v)</c> for a column, and
    /// <c>"$type" IN ('integer', 'real') AND "$value" = v</c> for a number: json_each gives an
    /// object as its JSON text and <c>true</c> as 1, so the type is tested.
    /// </summary>
    public override void WriteJsonListMembershipTyped(StringBuilder w, bool isJsonb, JsonSought sought, SqlWriter writeValue, SqlWriter writeJson)
    {
        w.Append("EXISTS (SELECT 1 FROM ");
        WriteJsonEachRenamed(w, ElementColumns, writeJson);
        // json_each gives a JSON null as NULL, true as 1 of type 'true', and 1.0 as a real equal to 1.
        w.Append(sought switch
        {
            JsonSought.Number => " WHERE \"$type\" IN ('integer', 'real') AND \"$value\" = ",
            JsonSought.NumberValue => " WHERE \"$type\" IN ('integer', 'real', 'null') AND \"$value\" IS ",
            JsonSought.BoolValue => " WHERE \"$type\" IN ('true', 'false', 'null') AND \"$value\" IS ",
            _ => " WHERE \"$type\" IN ('text', 'null') AND \"$value\" IS ",
        });
        writeValue();
        w.Append(')');
    }

    /// <summary>
    /// <c>v IN (SELECT value FROM json_each(X) WHERE value IS NOT NULL)</c>: the value sought
    /// outside the subquery, where json_each's <c>key</c> and <c>value</c> cannot hide a column of
    /// that name; false, as the literal form is, for a list holding a JSON null.
    /// </summary>
    public override void WriteJsonArrayMembershipOfExpression(StringBuilder w, string jsonFunc, SqlWriter writeElem, SqlWriter writeArray, bool nested = false, bool nullIsFalse = false)
    {
        if (nullIsFalse) w.Append("COALESCE(");
        writeElem();
        w.Append(" IN (SELECT value FROM ");
        WriteJsonEach(w, writeArray);
        w.Append(" WHERE value IS NOT NULL)");
        if (nullIsFalse) w.Append(", FALSE)");
    }

    public override void WriteJsonExtractPath(StringBuilder w, IReadOnlyList<string> pathSegments, SqlWriter writeRoot)
    {
        w.Append("json_type(");
        writeRoot();
        w.Append(", ");
        WriteOnePath(w, pathSegments);
        w.Append(") IS NOT NULL");
    }

    public override void WriteJsonArrayMembership(StringBuilder w, string jsonFunc, SqlWriter writeElem, SqlWriter writeArray)
    {
        w.Append("EXISTS (SELECT 1 FROM ");
        WriteJsonEachRenamed(w, ValueColumns, writeArray);
        w.Append(" WHERE \"$value\" = ");
        writeElem();
        w.Append(')');
    }

    public override void WriteNestedJsonArrayMembership(StringBuilder w, SqlWriter writeElem, SqlWriter writeArray)
    {
        w.Append("EXISTS (SELECT 1 FROM ");
        WriteJsonEachRenamed(w, ValueColumns, writeArray);
        w.Append(" WHERE \"$value\" = ");
        writeElem();
        w.Append(')');
    }

    // --- Timestamps ---

    /// <summary>
    /// A millisecond: SQLite computes a time to the millisecond, so
    /// <c>strftime('%Y-%m-%d %H:%M:%f', '2024-05-01 08:00:07.1', '+0.0015 seconds')</c> is
    /// <c>07.102</c>, and a duration that is not a whole number of milliseconds fails
    /// (conformance SPEC.md, "Durations finer than a dialect keeps").
    /// </summary>
    public override long DurationResolutionNanos => 1_000_000L;

    /// <summary>False: a duration is a modifier, which compares as text, and the difference of two timestamps subtracts their text.</summary>
    public override bool HasIntervalValues => false;

    /// <summary>
    /// A <c>datetime()</c> modifier, <c>'+90 seconds'</c>, <c>'-1 hours'</c>. SQLite has no
    /// millisecond or microsecond modifier (<c>'+100 milliseconds'</c> makes <c>datetime()</c> and
    /// <c>julianday()</c> return NULL), so a duration of a fraction of a second is a number of
    /// seconds with its fraction, in the fewest digits: <c>'+0.1 seconds'</c>,
    /// <c>'-1.5 seconds'</c> (conformance SPEC.md, "Durations").
    /// </summary>
    public override void WriteDuration(StringBuilder w, long value, string unit)
    {
        int scale = unit switch { "MILLISECOND" => 3, "MICROSECOND" => 6, _ => 0 };
        if (scale > 0)
        {
            decimal seconds = Math.Abs((decimal)value);
            for (int k = 0; k < scale; k++)
            {
                seconds /= 10;
            }
            w.Append('\'').Append(value < 0 ? '-' : '+')
                .Append(seconds.ToString("0.#########", CultureInfo.InvariantCulture))
                .Append(" seconds'");
            return;
        }
        w.Append(string.Format(CultureInfo.InvariantCulture, "'{0:+0;-0} {1}s'", value, unit.ToLowerInvariant()));
    }

    /// <summary>
    /// A <c>datetime()</c> modifier: <c>'+'||n||' months'</c> for an unsigned integer
    /// <c>n</c>, as the conformance suite writes it (timestamps/interval_month), and
    /// <c>(n)||' months'</c> for anything else, whose sign is its own.
    /// </summary>
    public override void WriteInterval(StringBuilder w, SqlWriter writeValue, string unit)
    {
        int start = w.Length;
        writeValue();
        if (IsUnsignedInteger(w, start))
        {
            w.Insert(start, "'+'||");
        }
        else
        {
            w.Insert(start, '(');
            w.Append(')');
        }
        w.Append("||' ").Append(unit.ToLowerInvariant()).Append("s'");
    }

    /// <summary>
    /// SQLite forms of the SQL date and time functions: dates and times are text, made by
    /// <c>DATE(s)</c>, <c>date(printf('%04d-%02d-%02d', y, m, d))</c>, <c>TIME(s)</c> (the text
    /// of the time: <c>CAST(s AS TIME)</c> is a number on SQLite; conformance SPEC.md, "Intervals",
    /// Times),
    /// <c>datetime(s)</c> and <c>datetime(d || ' ' || t)</c>. SQLite has no time zone data, so
    /// <c>current_datetime(z)</c> and <c>timestamp(x, z)</c> throw.
    /// </summary>
    public override void WriteSqlDateTimeFunction(StringBuilder w, SqlDateTimeFunction function, IReadOnlyList<SqlWriter> args)
    {
        switch (function)
        {
            case SqlDateTimeFunction.DateFromParts:
                w.Append("date(printf('%04d-%02d-%02d', ");
                args[0]();
                w.Append(", ");
                args[1]();
                w.Append(", ");
                args[2]();
                w.Append("))");
                break;
            case SqlDateTimeFunction.Time:
                WriteCall(w, "TIME", args);
                break;
            case SqlDateTimeFunction.DateTime:
                WriteCall(w, "datetime", args);
                break;
            case SqlDateTimeFunction.DateTimeFromDateAndTime:
                w.Append("datetime(");
                args[0]();
                w.Append(" || ' ' || ");
                args[1]();
                w.Append(')');
                break;
            case SqlDateTimeFunction.CurrentDateTime:
            case SqlDateTimeFunction.TimestampFromDateTime:
                throw UnsupportedDateTimeFunction(function);
            default:
                base.WriteSqlDateTimeFunction(w, function, args);
                break;
        }
    }

    /// <summary>
    /// False: a date, time or datetime is text, and <c>+</c> would add numbers. An interval is
    /// a modifier of the function that reads the value.
    /// </summary>
    public override bool DateIntervalArithmeticIsInfix => false;

    /// <summary>
    /// <c>date(x, modifier)</c>, <c>time(x, modifier)</c> or <c>datetime(x, modifier)</c> by
    /// <paramref name="dateType"/>, the modifier negated for <c>-</c>. A datetime with a fraction
    /// of a second keeps it (see <see cref="WriteModified"/>). A CEL timestamp moved by an
    /// interval is <see cref="WriteTimestampArithmetic"/>,
    /// <c>strftime('%Y-%m-%d %H:%M:%f', x, m)</c>, as a timestamp moved by a duration is:
    /// <c>datetime(x, m)</c> would drop the column's fraction of a second (conformance SPEC.md,
    /// "Intervals", "Outside a comparison on SQLite").
    /// </summary>
    public override void WriteDateIntervalArithmetic(StringBuilder w, string op, string dateType, SqlWriter writeDate, SqlWriter writeInterval)
    {
        if (dateType == "TIMESTAMP")
        {
            WriteTimestampArithmetic(w, op, writeDate, writeInterval);
            return;
        }
        string function = dateType switch
        {
            Cel.SqlTypes.DateName => "date",
            Cel.SqlTypes.TimeName => "time",
            _ => "datetime",
        };
        WriteModified(w, function, op, writeDate, writeInterval);
    }

    /// <summary>
    /// SQLite has no boolean type: TRUE is the integer 1 and <c>CAST(TRUE AS TEXT)</c> is
    /// <c>'1'</c>. CEL's <c>string(true)</c> is <c>"true"</c>, so the name is chosen with CASE.
    /// </summary>
    public override void WriteBoolToStringCast(StringBuilder w, SqlWriter writeExpr, bool canBeNull) =>
        WriteBoolNameCase(w, writeExpr, canBeNull);

    /// <summary>
    /// Extracts a timestamp field with <c>strftime</c>. SQLite has no time zone data, so an
    /// accessor with a time zone argument is refused: ignoring the zone would silently give
    /// the UTC value.
    /// </summary>
    public override void WriteExtract(StringBuilder w, string part, SqlWriter writeExpr, SqlWriter writeTz)
    {
        if (writeTz != null)
        {
            throw ConversionException.Of("Unsupported operation",
                "timestamp accessors with a time zone argument are not supported in SQLite");
        }
        if (part == "MILLISECOND")
        {
            // strftime('%f') is the seconds with their fraction, "SS.SSS"; the milliseconds
            // within the second are the three digits after the point.
            w.Append("CAST(substr(strftime('%f', ");
            writeExpr();
            w.Append("), 4) AS INTEGER)");
            return;
        }
        string format = part switch
        {
            "YEAR" => "%Y",
            "MONTH" => "%m",
            "DAY" => "%d",
            "HOUR" => "%H",
            "MINUTE" => "%M",
            "SECOND" => "%S",
            "DOY" => "%j",
            "DOW" => "%w",
            _ => throw ConversionException.Of("Unsupported operation",
                "unsupported extract part: " + part),
        };
        w.Append("CAST(strftime('").Append(format).Append("', ");
        writeExpr();
        w.Append(") AS INTEGER)");
    }

    /// <summary>
    /// Writes SQLite timestamp arithmetic. SQLite has no interval type: a duration is a
    /// <c>datetime()</c> modifier such as <c>'+1 hours'</c>, and subtracting one means writing the
    /// modifier with the opposite sign. Prefixing the modifier with another sign does not work,
    /// because <c>'-+1 hours'</c> is not a valid modifier and makes <c>datetime()</c> return NULL.
    /// <para>
    /// The timestamp moved is always <c>strftime('%Y-%m-%d %H:%M:%f', x, m)</c>, whatever
    /// <c>x</c> and <c>m</c> are, and each move is one call, so moves nest: <c>datetime(x, m)</c>
    /// drops any fraction of a second, the one <c>x</c> holds as well as one <c>m</c> adds, and
    /// <c>(updated_at + duration("1h")).getMilliseconds()</c> would be 0 (conformance SPEC.md,
    /// "Durations", "Outside a comparison on SQLite"). This is the form outside a comparison,
    /// such as the operand of an accessor; in a comparison of two timestamps each side is
    /// <c>julianday(x, m)</c> instead (<see cref="WriteTimestampComparisonOperand"/>; SPEC.md,
    /// "Timestamp comparisons on SQLite").
    /// </para>
    /// </summary>
    /// <summary>
    /// <c>%</c>: SQLite's <c>MOD()</c> is a <c>REAL</c>, which reads its operands as doubles, so
    /// <c>MOD(9007199254741025, 4)</c> is 0.0; <c>%</c> takes two <c>INTEGER</c>s and has the
    /// sign of the dividend (conformance SPEC.md, "Integer division").
    /// </summary>
    public override string? ModuloOperator => "%";

    public override void WriteTimestampArithmetic(StringBuilder w, string op, SqlWriter writeTs, SqlWriter writeDur)
    {
        w.Append(FractionalTimestampOpen);
        writeTs();
        w.Append(", ");
        int start = w.Length;
        writeDur();
        if ("-".Equals(op, StringComparison.Ordinal))
        {
            NegateModifier(w, start);
        }
        w.Append(')');
    }

    /// <summary>
    /// Writes <c>function(x, m)</c>, a date, time or datetime of the <c>sql-date-types</c>
    /// environment moved by the modifier <c>m</c>, with the sign of <c>m</c> flipped for
    /// <c>-</c> (conformance SPEC.md, "Intervals"). <c>datetime()</c> drops a fraction of a
    /// second, so where the result has one, <c>datetime(x, m)</c> is
    /// <c>strftime('%Y-%m-%d %H:%M:%f', x, m)</c> instead: where <c>x</c> is itself written in
    /// <see cref="FractionalTimestampOpen"/> form, and where <c>m</c> is a duration with a
    /// fraction of a second, such as <c>'+0.1 seconds'</c> (<see cref="WriteDuration"/>). Any
    /// other <c>x</c> and <c>m</c> keep <c>datetime()</c>, as the suite asserts. A CEL timestamp
    /// is moved by <see cref="WriteTimestampArithmetic"/> instead.
    /// </summary>
    private static void WriteModified(StringBuilder w, string function, string op, SqlWriter writeValue, SqlWriter writeModifier)
    {
        int open = w.Length;
        w.Append(function).Append('(');
        int valueStart = w.Length;
        writeValue();
        bool fractional = function == "datetime" && IsFractionalTimestamp(w, valueStart);
        w.Append(", ");
        int start = w.Length;
        writeModifier();
        if ("-".Equals(op, StringComparison.Ordinal))
        {
            NegateModifier(w, start);
        }
        fractional = fractional || (function == "datetime" && IsFractionalSecondsModifier(w, start));
        w.Append(')');
        if (fractional)
        {
            w.Remove(open, valueStart - open).Insert(open, FractionalTimestampOpen);
        }
    }

    /// <summary>
    /// Whether the SQL from offset <paramref name="start"/> to the end of <paramref name="w"/> is
    /// a modifier that <see cref="WriteDuration"/> writes with a fraction of a second, such as
    /// <c>'+0.1 seconds'</c> or <c>'-1.5 seconds'</c>.
    /// </summary>
    private static bool IsFractionalSecondsModifier(StringBuilder w, int start)
    {
        const string suffix = " seconds'";
        int end = w.Length - suffix.Length;
        if (end - start < 5 || w[start] != '\'' || (w[start + 1] != '+' && w[start + 1] != '-')
            || w.ToString(end, suffix.Length) != suffix)
        {
            return false;
        }
        int point = -1;
        for (int i = start + 2; i < end; i++)
        {
            char ch = w[i];
            if (ch == '.' && point < 0)
            {
                point = i;
            }
            else if (ch < '0' || ch > '9')
            {
                return false;
            }
        }
        return point > start + 2 && point < end - 1;
    }

    /// <summary>
    /// Whether the SQL from offset <paramref name="start"/> to the end of <paramref name="w"/> is
    /// one call in <see cref="FractionalTimestampOpen"/> form: it opens with it, and the
    /// parenthesis that opens closes at the end. Parentheses in quoted text do not count.
    /// </summary>
    private static bool IsFractionalTimestamp(StringBuilder w, int start)
    {
        if (w.Length - start < FractionalTimestampOpen.Length
            || w.ToString(start, FractionalTimestampOpen.Length) != FractionalTimestampOpen)
        {
            return false;
        }
        int depth = 0;
        bool inQuote = false;
        for (int i = start; i < w.Length; i++)
        {
            char ch = w[i];
            if (ch == '\'')
            {
                inQuote = !inQuote; // '' inside quoted text toggles twice
            }
            else if (inQuote)
            {
                continue;
            }
            else if (ch == '(')
            {
                depth++;
            }
            else if (ch == ')')
            {
                depth--;
                if (depth == 0)
                {
                    return i == w.Length - 1;
                }
            }
        }
        return false;
    }

    /// <summary>
    /// Flips the sign of the <c>datetime()</c> modifier that begins at offset
    /// <paramref name="start"/> in <paramref name="w"/>. Modifiers are written by
    /// <see cref="WriteDuration"/> and <see cref="WriteInterval"/>, which open with a quote
    /// followed by an explicit sign (<c>'+1 hours'</c>, <c>'+'||n||' months'</c>), or, for an
    /// interval of a value that is not an unsigned integer, with that value in parentheses
    /// (<c>(q)||' months'</c>). Any other modifier, such as a conditional choosing between two
    /// intervals, has no sign to flip, and fails with "Unsupported dialect feature" rather than
    /// moving the timestamp the wrong way.
    /// </summary>
    private static void NegateModifier(StringBuilder w, int start)
    {
        if (w.Length - start >= 2 && w[start] == '\'' && (w[start + 1] == '+' || w[start + 1] == '-'))
        {
            w[start + 1] = w[start + 1] == '+' ? '-' : '+';
            return;
        }
        if (IsParenthesizedIntervalModifier(w, start))
        {
            // (n)||' months' from WriteInterval: -(n)||' months', the unary minus binding first.
            w.Insert(start, '-');
            return;
        }
        throw ConversionException.Of(ErrorMessages.UnsupportedDialectFeature,
            "subtracting this duration or interval is not supported in the sqlite dialect: "
            + "its modifier has no sign to flip: " + w.ToString(start, w.Length - start));
    }

    /// <summary>
    /// Whether the SQL from <paramref name="start"/> to the end of <paramref name="w"/> is
    /// <c>(q)||' unit'</c> as <see cref="WriteInterval"/> writes it: a parenthesis that closes
    /// right before <c>||' </c>, and a quoted unit to the end.
    /// </summary>
    private static bool IsParenthesizedIntervalModifier(StringBuilder w, int start)
    {
        if (w.Length - start < 2 || w[start] != '(')
        {
            return false;
        }
        int depth = 0;
        bool inQuote = false;
        for (int i = start; i < w.Length; i++)
        {
            char ch = w[i];
            if (ch == '\'')
            {
                inQuote = !inQuote;
            }
            else if (inQuote)
            {
                continue;
            }
            else if (ch == '(')
            {
                depth++;
            }
            else if (ch == ')' && --depth == 0)
            {
                string rest = w.ToString(i + 1, w.Length - i - 1);
                return rest.StartsWith("||' ", StringComparison.Ordinal) && rest.EndsWith("s'", StringComparison.Ordinal)
                    && rest.IndexOf('\'', 4) == rest.Length - 1;
            }
        }
        return false;
    }

    // --- String Functions ---

    public override void WriteContains(StringBuilder w, SqlWriter writeHaystack, SqlWriter writeNeedle)
    {
        w.Append("INSTR(");
        writeHaystack();
        w.Append(", ");
        writeNeedle();
        w.Append(") > 0");
    }

    /// <summary>SQLite has no <c>POSITION(... IN ...)</c>; <c>INSTR(h, n)</c> is the same position.</summary>
    public override void WriteStringPosition(StringBuilder w, SqlWriter writeNeedle, SqlWriter writeHaystack)
    {
        w.Append("INSTR(");
        writeHaystack();
        w.Append(", ");
        writeNeedle();
        w.Append(')');
    }

    /// <summary>Unsupported: SQLite has no REVERSE function.</summary>
    public override void WriteReverse(StringBuilder w, SqlWriter writeExpr)
    {
        throw ConversionException.Of("Unsupported operation", "string reverse is not supported in SQLite");
    }

    public override void WriteSplit(StringBuilder w, SqlWriter writeStr, SqlWriter writeDelim)
    {
        throw ConversionException.Of("Unsupported operation", "string split is not supported in SQLite");
    }

    public override void WriteSplitWithLimit(StringBuilder w, SqlWriter writeStr, SqlWriter writeDelim, long limit)
    {
        throw ConversionException.Of("Unsupported operation", "string split is not supported in SQLite");
    }

    public override void WriteJoin(StringBuilder w, SqlWriter writeArray, SqlWriter writeDelim)
    {
        throw ConversionException.Of("Unsupported operation", "array join is not supported in SQLite");
    }

    public override void WriteFormat(StringBuilder w, string formatSpec, IReadOnlyList<SqlWriter> writeArgs)
    {
        // SQLite's printf() supports C-style %s/%d/%f directly.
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

    public override void WriteUnnest(StringBuilder w, SqlWriter writeSource) =>
        WriteJsonEachRenamed(w, ElementColumns, writeSource);

    /// <summary>
    /// <c>(SELECT value AS "$value", type AS "$type" FROM json_each(...)) AS x</c> names a row
    /// whose column <c>"$value"</c> is the element, so the element is <c>x."$value"</c>
    /// (conformance SPEC.md, "Columns of a loop source").
    /// </summary>
    public override void WriteComprehensionElement(StringBuilder w, string iterVar)
    {
        w.Append(iterVar).Append(".\"$value\"");
    }

    public override void WriteArraySubqueryOpen(StringBuilder w)
    {
        w.Append("(SELECT json_group_array(");
    }

    public override void WriteArraySubqueryExprClose(StringBuilder w)
    {
        w.Append(')');
    }

    // --- Struct ---

    public override void WriteStructOpen(StringBuilder w)
    {
        w.Append("json_object(");
    }

    // --- Validation ---

    public override int MaxIdentifierLength => 0;

    public override void ValidateFieldName(string name)
    {
        SqliteValidation.ValidateFieldName(name);
    }

    public override IReadOnlySet<string> ReservedKeywords => SqliteValidation.GetReservedKeywords();

    // --- Regex ---

    public override RegexResult ConvertRegex(string re2Pattern)
    {
        throw ConversionException.Of("Unsupported operation", "regex is not supported in SQLite");
    }

    public override bool SupportsRegex => false;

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
            _ => null,
        };
    }

    public IReadOnlyList<PatternType> SupportedPatterns()
    {
        return new[] { PatternType.Comparison };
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

    /// <summary><c>json_extract(doc, '$.labels[0]')</c>: one path, the index in it.</summary>
    public override void WriteJsonListIndex(StringBuilder w, SqlWriter writeBase, IReadOnlyList<string> path, long index)
    {
        w.Append("json_extract(");
        writeBase();
        w.Append(", '$");
        AppendJsonSteps(w, path, EscapeJsonFieldName);
        w.Append('[').Append(index).Append("]')");
    }

    /// <summary>Refused: <c>json_extract</c> gives a <c>REAL</c> for an integer above 2^63 - 1.</summary>
    public override void WriteJsonUint(StringBuilder w, SqlWriter writeValue) =>
        throw ConversionException.Of(ErrorMessages.UnsupportedDialectFeature,
            "a JSON uint is not supported by the sqlite dialect, whose json_extract gives a REAL above 2^63 - 1");
}
