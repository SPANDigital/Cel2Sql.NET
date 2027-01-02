using System.Globalization;
using System.Text;
using Cel2Sql.Errors;

namespace Cel2Sql.Dialects.Postgres;

/// <summary>
/// PostgreSQL dialect implementation.
/// Implements the <see cref="IDialect"/> interface for PostgreSQL-specific SQL generation.
///
/// <para>Ported from the Go <c>dialect/postgres/postgres.go</c> implementation.</para>
/// </summary>
public sealed class PostgresDialect : DialectBase, IIndexAdvisor
{
    public PostgresDialect()
    {
    }

    public override DialectName Name => DialectName.PostgreSql;

    // --- Literals ---

    public override void WriteBytesLiteral(StringBuilder w, byte[] value)
    {
        w.Append("'\\x");
        w.Append(Convert.ToHexString(value).ToLowerInvariant());
        w.Append('\'');
    }

    /// <summary>
    /// <c>'\x...'::bytea</c>. An untyped <c>'\x...'</c> is text unless something, such as a
    /// comparison with a bytea, gives it a type, and <c>LENGTH</c> of it counts characters.
    /// </summary>
    public override void WriteTypedBytesLiteral(StringBuilder w, byte[] value)
    {
        WriteBytesLiteral(w, value);
        w.Append("::bytea");
    }

    public override void WriteParamPlaceholder(StringBuilder w, int paramIndex)
    {
        w.Append('$').Append(paramIndex);
    }

    // --- Operators ---

    public override void WriteRegexMatch(StringBuilder w, SqlWriter writeTarget, string pattern, bool caseInsensitive)
    {
        writeTarget();
        if (caseInsensitive)
        {
            w.Append(" ~* ");
        }
        else
        {
            w.Append(" ~ ");
        }
        WriteStringLiteral(w, pattern);
    }

    public override void WriteRegexMatchDynamic(StringBuilder w, SqlWriter writeTarget, SqlWriter writePattern)
    {
        writeTarget();
        w.Append(" ~ ");
        writePattern();
    }

    public override void WriteLikeEscape(StringBuilder w)
    {
        w.Append(" ESCAPE E'\\\\'");
    }

    public override void WriteArrayMembership(StringBuilder w, SqlWriter writeElem, SqlWriter writeArray)
    {
        writeElem();
        w.Append(" = ANY(");
        writeArray();
        w.Append(')');
    }

    // --- Type Casting ---

    public override void WriteJsonNumber(StringBuilder w, SqlWriter writeValue)
    {
        w.Append('(');
        writeValue();
        w.Append(")::numeric");
    }

    /// <summary><c>||</c> and <c>-&gt;&gt;</c> have the same precedence, left to right.</summary>
    public override bool JsonAccessNeedsParenthesesAfterConcat => true;

    /// <summary>
    /// PostgreSQL casts boolean to integer but has no cast from boolean to bigint
    /// ("cannot cast type boolean to bigint"), so <c>int(bool)</c> targets INTEGER.
    /// </summary>
    public override void WriteBoolToIntCast(StringBuilder w, string celTypeName, SqlWriter writeExpr)
    {
        w.Append("CAST(");
        writeExpr();
        w.Append(" AS INTEGER)");
    }

    public override void WriteTypeName(StringBuilder w, string celTypeName)
    {
        switch (celTypeName)
        {
            case "bool":
                w.Append("BOOLEAN");
                break;
            case "bytes":
                w.Append("BYTEA");
                break;
            case "double":
                w.Append("DOUBLE PRECISION");
                break;
            case "int":
                w.Append("BIGINT");
                break;
            case "string":
                w.Append("TEXT");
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
        w.Append("EXTRACT(EPOCH FROM ");
        writeExpr();
        w.Append(")::bigint");
    }

    /// <summary><c>to_timestamp(n)</c> (conformance SPEC.md, "Timestamps from numbers").</summary>
    public override void WriteTimestampFromSeconds(StringBuilder w, SqlWriter writeSeconds) =>
        WriteFunctionOf(w, "to_timestamp", writeSeconds);

    /// <summary>
    /// True: <c>EXTRACT</c> is a <c>numeric</c> (PostgreSQL 14 and later), which <c>/</c> divides
    /// exactly, so an accessor in an operand of CEL's <c>/</c> between two ints is cast to
    /// <c>BIGINT</c>: <c>CAST(EXTRACT(YEAR FROM x) AS BIGINT) / 100</c>.
    /// </summary>
    public override bool AccessorsAreNumeric => true;

    /// <summary>
    /// <c>CARDINALITY(x)</c> of a list of scalars; of a list of lists, which PostgreSQL holds as
    /// a multidimensional array whose <c>CARDINALITY</c> counts every scalar,
    /// <c>CASE WHEN x IS NOT NULL THEN COALESCE(ARRAY_LENGTH(x, 1), 0) END</c>: the first
    /// dimension, 0 for an empty array and NULL for a NULL one.
    /// </summary>
    public override void WriteConcatenationLength(StringBuilder w, bool nested, SqlWriter writeExpr)
    {
        if (!nested)
        {
            WriteSplitLength(w, writeExpr);
            return;
        }
        w.Append("CASE WHEN ");
        writeExpr();
        w.Append(" IS NOT NULL THEN COALESCE(ARRAY_LENGTH(");
        writeExpr();
        w.Append(", 1), 0) END");
    }

    public override void WriteTimestampCast(StringBuilder w, SqlWriter writeExpr)
    {
        w.Append("CAST(");
        writeExpr();
        w.Append(" AS TIMESTAMP WITH TIME ZONE)");
    }

    // --- Arrays ---

    public override void WriteArrayLiteralOpen(StringBuilder w)
    {
        w.Append("ARRAY[");
    }

    public override void WriteArrayLiteralClose(StringBuilder w)
    {
        w.Append(']');
    }

    public override void WriteArrayLength(StringBuilder w, int dimension, SqlWriter writeExpr)
    {
        w.Append("COALESCE(ARRAY_LENGTH(");
        writeExpr();
        w.Append(", ").Append(dimension).Append("), 0)");
    }

    /// <summary>
    /// <c>CARDINALITY(x)</c>: NULL for the split of a NULL string, where the
    /// <c>COALESCE</c> of <see cref="WriteArrayLength"/> made it 0, and 0 for an empty array,
    /// where <c>ARRAY_LENGTH(x, 1)</c> is NULL (conformance SPEC.md, "Splitting a string").
    /// </summary>
    public override void WriteSplitLength(StringBuilder w, SqlWriter writeSplit)
    {
        w.Append("CARDINALITY(");
        writeSplit();
        w.Append(')');
    }

    /// <summary><c>CARDINALITY(x)</c>, as for a split: NULL for a NULL list, 0 for an empty one.</summary>
    public override void WriteListLength(StringBuilder w, SqlWriter writeExpr) => WriteSplitLength(w, writeExpr);

    /// <summary>True: <c>v = ANY(NULL)</c> is NULL.</summary>
    public override bool ListMembershipPropagatesNull => true;

    /// <summary>
    /// True: <c>v = ANY(ARRAY(SELECT jsonb_array_elements_text(...)))</c> is NULL for a list
    /// that holds a JSON null and not <c>v</c>.
    /// </summary>
    public override bool CoalescesJsonListMembership => true;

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

    /// <summary>
    /// <c>ARRAY[1, 2, 3][1]</c> does not parse: anything but a column (a variable or a field) is
    /// put in parentheses before a subscript, <c>(ARRAY[1, 2, 3])[1]</c>; a column is not,
    /// <c>string_list[1]</c> (conformance arrays/list_var_index).
    /// </summary>
    public override bool ParenthesizesListIndexOperand => true;

    public override void WriteEmptyTypedArray(StringBuilder w, string typeName)
    {
        w.Append("ARRAY[]::").Append(typeName).Append("[]");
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
    /// <c>x-&gt;'k' IS NOT NULL</c>, on json and jsonb alike: <c>x ? 'k'</c> is also true of the
    /// JSON string <c>"k"</c> and of a list holding it, where CEL fails (conformance SPEC.md,
    /// "JSON key chains", <c>has()</c> of a JSON null; suite v0.33.0).
    /// </summary>
    /// <summary>
    /// <c>CASE jsonb_typeof(X) WHEN 'array' THEN ... WHEN 'object' THEN X-&gt;'q' IS NOT NULL END</c>,
    /// <c>json_typeof</c> for a <c>json</c> value: <c>-&gt;</c> reads a key of an object only, and
    /// is the JSON value null for a key holding JSON null.
    /// </summary>
    public override void WriteJsonDynMembership(StringBuilder w, bool isJsonb, SqlWriter writeRoot, IReadOnlyList<string> path,
        SqlWriter writeJson, SqlWriter writeListForm, SqlWriter writeKey, bool mapOnly, bool coalesce,
        string? element, JsonSought sought, bool top) =>
        WriteJsonDynCase(w, () =>
        {
            w.Append(isJsonb ? "jsonb_typeof(" : "json_typeof(");
            writeJson();
            w.Append(')');
        }, "array", "object", writeListForm, () =>
        {
            writeJson();
            w.Append("->");
            // -> binds more tightly than ||, and than ->> in a JSON value sought.
            bool parens = sought is JsonSought.Expression or JsonSought.JsonValue;
            if (parens) w.Append('(');
            writeKey();
            if (parens) w.Append(')');
            w.Append(" IS NOT NULL");
        }, writeKey, mapOnly, coalesce, sought, top, nullColumnCase: true, guardsFailingKey: true);

    // Whether what was written from start is one placeholder, $n.
    private static bool IsPlaceholder(StringBuilder w, int start)
    {
        if (w.Length - start < 2 || w[start] != '$') return false;
        for (int i = start + 1; i < w.Length; i++) if (!char.IsAsciiDigit(w[i])) return false;
        return true;
    }

    /// <summary>
    /// <c>X @&gt; jsonb_build_array(v)</c>: <c>@&gt;</c> matches a JSON value of the same type only,
    /// null with null, a number with a number of another type (<c>[1.0] @&gt; [1]</c>); a
    /// <c>json</c> value is cast to <c>jsonb</c>, which alone has <c>@&gt;</c>.
    /// </summary>
    public override void WriteJsonListMembershipTyped(StringBuilder w, bool isJsonb, JsonSought sought, SqlWriter writeValue, SqlWriter writeJson)
    {
        if (isJsonb)
        {
            writeJson();
        }
        else
        {
            w.Append('(');
            writeJson();
            w.Append(")::jsonb");
        }
        w.Append(" @> jsonb_build_array(");
        int start = w.Length;
        writeValue();
        // jsonb_build_array takes "any": a bound number is given its type, so a driver that
        // binds a parameter without one can prepare it ($1::numeric); inline stays 1.
        if (sought == JsonSought.Number && IsPlaceholder(w, start)) w.Append("::numeric");
        w.Append(')');
    }

    public override void WriteJsonExistence(StringBuilder w, bool isJsonb, string fieldName, SqlWriter writeBase)
    {
        writeBase();
        w.Append("->'").Append(EscapeJsonFieldName(fieldName)).Append("' IS NOT NULL");
    }

    public override void WriteJsonArrayElements(StringBuilder w, bool isJsonb, bool asText, SqlWriter writeExpr)
    {
        if (isJsonb)
        {
            w.Append(asText ? "jsonb_array_elements_text(" : "jsonb_array_elements(");
        }
        else
        {
            w.Append(asText ? "json_array_elements_text(" : "json_array_elements(");
        }
        writeExpr();
        w.Append(')');
    }

    /// <summary>
    /// <c>jsonb_array_length(x)</c>, <c>json_array_length(x)</c> for a json value: the length of an empty JSON array is 0, so there is no COALESCE, which would make
    /// a missing list 0 (conformance SPEC.md, "Missing keys and JSON null").
    /// </summary>
    public override void WriteJsonArrayLength(StringBuilder w, bool isJsonb, SqlWriter writeExpr)
    {
        w.Append(isJsonb ? "jsonb_array_length(" : "json_array_length(");
        writeExpr();
        w.Append(')');
    }

    /// <summary>
    /// <c>jsonb_typeof(x-&gt;'a'-&gt;'b') = 'null'</c>, <c>json_typeof</c> for a json value. The
    /// type is NULL for a missing key (conformance SPEC.md, "Missing keys and JSON null").
    /// </summary>
    public override void WriteJsonNullTest(StringBuilder w, bool isJsonb, SqlWriter writeBase, IReadOnlyList<string> path)
    {
        w.Append(isJsonb ? "jsonb_typeof(" : "json_typeof(");
        writeBase();
        AppendArrowSteps(w, path);
        w.Append(") = 'null'");
    }

    /// <summary>
    /// <c>jsonb_typeof(x-&gt;'k'-&gt;0) = 'null'</c>, <c>json_typeof</c> for a json value, the read
    /// guarded as <see cref="WriteJsonIndexGuarded"/> guards it.
    /// </summary>
    public override void WriteJsonListIndexNullTest(StringBuilder w, bool isJsonb, SqlWriter writeBase, IReadOnlyList<string> path, long index)
    {
        w.Append(isJsonb ? "jsonb_typeof(" : "json_typeof(");
        var full = new List<string>(path) { JsonIndexStep(index) };
        WriteJsonIndexGuarded(w, isJsonb, writeBase, full, () =>
        {
            writeBase();
            AppendArrowSteps(w, full);
        });
        w.Append(") = 'null'");
    }

    /// <summary><c>jsonb_typeof(X) = 'null'</c>, <c>json_typeof</c> for a json value.</summary>
    public override void WriteJsonNullTestOfValue(StringBuilder w, bool isJsonb, SqlWriter writeJson)
    {
        w.Append(isJsonb ? "jsonb_typeof(" : "json_typeof(");
        writeJson();
        w.Append(") = 'null'");
    }

    /// <summary>
    /// <c>CASE WHEN i BETWEEN 0 AND 2147483647 THEN CAST(i AS INTEGER) END</c>: <c>-&gt;</c> of
    /// <c>jsonb</c> takes an int4, and <c>jsonb -&gt; bigint</c> does not exist (16 and 17).
    /// </summary>
    public override void WriteJsonIndexOfInt(StringBuilder w, SqlWriter writeIndex)
    {
        w.Append("CASE WHEN ");
        writeIndex();
        w.Append(" BETWEEN 0 AND 2147483647 THEN CAST(");
        writeIndex();
        w.Append(" AS INTEGER) END");
    }

    /// <summary>
    /// <c>CASE WHEN jsonb_typeof(tree-&gt;'n') = 'number' THEN CASE WHEN (tree-&gt;&gt;'n')::numeric
    /// BETWEEN 0 AND 2147483647 AND ... THEN CAST((tree-&gt;&gt;'n')::numeric AS INTEGER) END END</c>.
    /// </summary>
    public override void WriteJsonIndexOfJsonNumber(StringBuilder w, bool isJsonb, SqlWriter writeBase, IReadOnlyList<string> path)
    {
        if (HasJsonIndexStep(path))
        {
            // A number read through a list index, the read guarded (WriteJsonIndexGuarded):
            // jsonb_typeof(G) = 'number', ((G) #>> '{}')::numeric (suite v0.35.0).
            void Guarded() => WriteJsonIndexGuarded(w, isJsonb, writeBase, path,
                () => WriteJsonPathAccess(w, writeBase, path, isFinal: false));
            WriteJsonIndexOfNumber(w, () =>
            {
                w.Append(isJsonb ? "jsonb_typeof(" : "json_typeof(");
                Guarded();
                w.Append(") = 'number'");
            }, () =>
            {
                w.Append("((");
                Guarded();
                w.Append(") #>> '{}')::numeric");
            }, "INTEGER");
            return;
        }
        WriteJsonIndexOfNumber(w, () =>
        {
            w.Append(isJsonb ? "jsonb_typeof(" : "json_typeof(");
            writeBase();
            AppendArrowSteps(w, path);
            w.Append(") = 'number'");
        }, () =>
        {
            w.Append('(');
            WriteJsonPathAccess(w, writeBase, path, isFinal: true);
            w.Append(")::numeric");
        }, "INTEGER");
    }

    /// <summary>The null test of the whole path, the read guarded as <see cref="WriteJsonIndexGuarded"/> guards it.</summary>
    public override void WriteJsonIndexNullTest(StringBuilder w, bool isJsonb, SqlWriter writeBase, IReadOnlyList<string> path, bool nullWhenMissing)
    {
        w.Append(isJsonb ? "jsonb_typeof(" : "json_typeof(");
        WriteJsonIndexGuarded(w, isJsonb, writeBase, path, () =>
        {
            writeBase();
            AppendArrowSteps(w, path);
        });
        w.Append(") = 'null'");
    }

    /// <summary>
    /// <c>CASE WHEN jsonb_typeof(doc-&gt;'labels') = 'array' THEN &lt;read&gt; END</c>, a test for
    /// each list indexed by a step that is the last of the path or is followed by another index:
    /// <c>-&gt;</c> and <c>-&gt;&gt;</c> of <c>jsonb</c> with an integer read a scalar as a list of
    /// one, <c>'"x"'::jsonb-&gt;&gt;0</c> is <c>x</c>, where a key after the index finds nothing
    /// in a scalar (16 and 17). The <c>-&gt;</c> of <c>json</c> gives NULL for a scalar, and a
    /// <c>json</c> value takes no test (conformance SPEC.md, "JSON key chains").
    /// </summary>
    public override void WriteJsonIndexGuarded(StringBuilder w, bool isJsonb, SqlWriter writeBase, IReadOnlyList<string> path, SqlWriter read)
    {
        bool any = false;
        if (isJsonb)
        {
            for (int i = 0; i < path.Count; i++)
            {
                if (!IsJsonIndexStep(path[i]) || (i + 1 < path.Count && !IsJsonIndexStep(path[i + 1]))) continue;
                w.Append(any ? " AND " : "CASE WHEN ");
                any = true;
                w.Append("jsonb_typeof(");
                writeBase();
                AppendArrowSteps(w, path.Take(i).ToList());
                w.Append(") = 'array'");
            }
        }
        if (any) w.Append(" THEN ");
        read();
        if (any) w.Append(" END");
    }

    /// <summary>True (conformance SPEC.md, "has() where CEL fails").</summary>
    public override bool GuardsJsonKeyPresence => true;

    /// <summary><c>jsonb_typeof(x-&gt;'a') = 'object'</c>, <c>json_typeof</c> for a json value.</summary>
    public override void WriteJsonIsObject(StringBuilder w, bool isJsonb, SqlWriter writeBase, IReadOnlyList<string> path)
    {
        w.Append(isJsonb ? "jsonb_typeof(" : "json_typeof(");
        writeBase();
        AppendArrowSteps(w, path);
        w.Append(") = 'object'");
    }

    public override void WriteJsonExtractPath(StringBuilder w, IReadOnlyList<string> pathSegments, SqlWriter writeRoot)
    {
        // Not jsonb_extract_path_text: it gives SQL NULL for a key whose value is JSON null,
        // and such a key is present. jsonb_extract_path gives the JSON value null.
        w.Append("jsonb_extract_path(");
        writeRoot();
        foreach (string segment in pathSegments)
        {
            w.Append(", '").Append(EscapeJsonFieldName(segment)).Append('\'');
        }
        w.Append(") IS NOT NULL");
    }

    /// <summary>
    /// <c>json</c> has no <c>jsonb_extract_path</c>, so a path in a <c>json</c> value is a chain
    /// of <c>-&gt;</c>: <c>x-&gt;'a'-&gt;'b' IS NOT NULL</c>, which is the JSON value null, not
    /// SQL NULL, for a key whose value is JSON null.
    /// </summary>
    public override void WriteJsonExtractPath(StringBuilder w, bool isJsonb, IReadOnlyList<string> pathSegments, SqlWriter writeRoot)
    {
        // After a list index the path is a chain of -> too: -> with an integer reads only an
        // array, where jsonb_extract_path reads '0' as a key of an object (conformance SPEC.md,
        // "A chain after a list index").
        if (isJsonb && !HasJsonIndexStep(pathSegments))
        {
            WriteJsonExtractPath(w, pathSegments, writeRoot);
            return;
        }
        writeRoot();
        AppendArrowSteps(w, pathSegments);
        w.Append(" IS NOT NULL");
    }

    public override void WriteJsonArrayMembership(StringBuilder w, string jsonFunc, SqlWriter writeElem, SqlWriter writeArray)
    {
        writeElem();
        w.Append(" = ANY(ARRAY(SELECT ").Append(jsonFunc).Append('(');
        writeArray();
        w.Append(")))");
    }

    public override void WriteNestedJsonArrayMembership(StringBuilder w, SqlWriter writeElem, SqlWriter writeArray)
    {
        writeElem();
        w.Append(" = ANY(ARRAY(SELECT jsonb_array_elements_text(");
        writeArray();
        w.Append(")))");
    }

    // --- Timestamps ---

    /// <summary>
    /// <c>make_date</c> takes <c>integer</c> parts and has no <c>bigint</c> overload, so a part
    /// that is not an integer literal (a bound parameter or a column) is cast:
    /// <c>make_date(CAST($1 AS INTEGER), ...)</c>. The other functions are the defaults.
    /// </summary>
    public override void WriteSqlDateTimeFunction(StringBuilder w, SqlDateTimeFunction function, IReadOnlyList<SqlWriter> args)
    {
        if (function != SqlDateTimeFunction.DateFromParts)
        {
            base.WriteSqlDateTimeFunction(w, function, args);
            return;
        }
        w.Append("make_date(");
        for (int i = 0; i < args.Count; i++)
        {
            if (i > 0) w.Append(", ");
            int start = w.Length;
            args[i]();
            if (!IsIntegerLiteral(w.ToString(start, w.Length - start)))
            {
                w.Insert(start, "CAST(");
                w.Append(" AS INTEGER)");
            }
        }
        w.Append(')');
    }

    /// <summary>
    /// Writes a PostgreSQL interval literal (<c>INTERVAL '1 HOUR'</c>). PostgreSQL requires
    /// the quantity and unit to be quoted; the unquoted <c>INTERVAL 1 HOUR</c> that MySQL
    /// and others accept is a syntax error here.
    /// </summary>
    public override void WriteDuration(StringBuilder w, long value, string unit)
    {
        w.Append("INTERVAL '").Append(value).Append(' ').Append(unit).Append('\'');
    }

    /// <summary>
    /// Writes a PostgreSQL interval from a quantity and a unit. PostgreSQL has no
    /// <c>INTERVAL expr UNIT</c> form: a whole-number quantity is written as
    /// <c>INTERVAL 'n UNIT'</c>; any other expression is multiplied by a one-unit
    /// interval, <c>(expr) * INTERVAL '1 UNIT'</c>.
    /// </summary>
    public override void WriteInterval(StringBuilder w, SqlWriter writeValue, string unit)
    {
        int start = w.Length;
        writeValue();
        string quantity = w.ToString(start, w.Length - start);
        w.Length = start;
        if (IsIntegerLiteral(quantity))
        {
            w.Append("INTERVAL '").Append(quantity).Append(' ').Append(unit).Append('\'');
        }
        else
        {
            w.Append('(').Append(quantity).Append(") * INTERVAL '1 ").Append(unit).Append('\'');
        }
    }

    public override void WriteExtract(StringBuilder w, string part, SqlWriter writeExpr, SqlWriter writeTz)
    {
        switch (part)
        {
            case "SECOND":
                // SECOND includes the fraction of a second (7.123); CEL's getSeconds() is 7.
                w.Append("FLOOR(EXTRACT(SECOND FROM ");
                WriteAtTimeZone(w, writeExpr, writeTz);
                w.Append("))");
                break;
            case "MILLISECOND":
                // MILLISECONDS is the seconds field in milliseconds, fraction included
                // (7123.456); CEL's getMilliseconds() is the 123 within the second.
                w.Append("FLOOR(EXTRACT(MILLISECONDS FROM ");
                WriteAtTimeZone(w, writeExpr, writeTz);
                w.Append(")) % 1000");
                break;
            default:
                // DOW is 0 for Sunday, as in CEL.
                w.Append("EXTRACT(").Append(part).Append(" FROM ");
                WriteAtTimeZone(w, writeExpr, writeTz);
                w.Append(')');
                break;
        }
    }

    public override bool ExtractHasTopLevelOperator(string part) => part == "MILLISECOND";

    // --- String Functions ---

    public override void WriteContains(StringBuilder w, SqlWriter writeHaystack, SqlWriter writeNeedle)
    {
        w.Append("POSITION(");
        writeNeedle();
        w.Append(" IN ");
        writeHaystack();
        w.Append(") > 0");
    }

    /// <summary>
    /// Writes a start or a length of <c>SUBSTRING</c>, which PostgreSQL declares only for
    /// <c>integer</c>: <c>SUBSTRING(text, bigint)</c> does not exist, and bigint does not
    /// convert to integer implicitly. An integer literal is already an integer and is written as
    /// it is; anything else (a bound parameter, which the driver sends as bigint, a BIGINT
    /// column, an expression over either) is cast, <c>CAST(x AS INTEGER)</c>. A value beyond
    /// the integer range fails with "integer out of range", where CEL would fail on an index
    /// beyond the string. Either form is one piece, so <paramref name="grouped"/> needs no
    /// parentheses.
    /// </summary>
    public override void WriteSubstringIntArg(StringBuilder w, SqlWriter writeExpr, bool grouped)
    {
        int start = w.Length;
        writeExpr();
        string value = w.ToString(start, w.Length - start);
        if (IsIntegerLiteral(value))
        {
            return;
        }
        w.Length = start;
        w.Append("CAST(").Append(value).Append(" AS INTEGER)");
    }

    /// <summary>
    /// <c>regexp_split_to_array(s, '***=' || d)</c>: the director <c>***=</c> makes the rest of
    /// the pattern a literal string, and the delimiter is concatenated, so that it is written
    /// and bound as anywhere else. <c>STRING_TO_ARRAY</c> gives <c>{}</c> for an empty string,
    /// where CEL gives <c>[""]</c>, and does not split at an empty delimiter (conformance
    /// SPEC.md, "Splitting a string").
    /// </summary>
    public override void WriteSplit(StringBuilder w, SqlWriter writeStr, SqlWriter writeDelim)
    {
        w.Append("regexp_split_to_array(");
        writeStr();
        w.Append(", '***=' || ");
        writeDelim();
        w.Append(')');
    }

    /// <summary>
    /// 0 and 1: <c>CASE WHEN s IS NOT NULL THEN ARRAY[]::text[] | ARRAY[s] END</c>. 2 or more:
    /// the split (<see cref="WriteSplit"/>) has no limit, so where the whole split <c>A</c> has more than
    /// <c>n</c> pieces the first <c>n - 1</c> are kept and the rest joined back with the
    /// delimiter as the last: <c>CASE WHEN CARDINALITY(A) &gt; n THEN (A)[1:n-1] ||
    /// ARRAY_TO_STRING((A)[n:], d) ELSE A END</c> (conformance SPEC.md, "Splitting a string").
    /// </summary>
    public override void WriteSplitWithLimit(StringBuilder w, SqlWriter writeStr, SqlWriter writeDelim, long limit)
    {
        if (limit <= 1)
        {
            WriteSplitOfAtMostOne(w, writeStr, limit, "ARRAY[]::text[]", "ARRAY[", "]");
            return;
        }
        w.Append("CASE WHEN CARDINALITY(");
        WriteSplit(w, writeStr, writeDelim);
        w.Append(") > ").Append(limit).Append(" THEN (");
        WriteSplit(w, writeStr, writeDelim);
        w.Append(")[1:").Append(limit - 1).Append("] || ARRAY_TO_STRING((");
        WriteSplit(w, writeStr, writeDelim);
        w.Append(")[").Append(limit).Append(":], ");
        writeDelim();
        w.Append(") ELSE ");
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
        w.Append(", '')");
    }

    public override void WriteFormat(StringBuilder w, string formatSpec, IReadOnlyList<SqlWriter> writeArgs)
    {
        // PostgreSQL's FORMAT() supports only %s (and %I/%L for identifiers/literals).
        // Coerce CEL's %d/%f to %s so numeric args print correctly via implicit casting.
        string pgSpec = System.Text.RegularExpressions.Regex.Replace(formatSpec, "%[df]", "%s");
        w.Append("FORMAT(");
        WriteStringLiteral(w, pgSpec);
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
        // No-op for PostgreSQL
    }

    // --- Struct ---

    public override void WriteStructOpen(StringBuilder w)
    {
        w.Append("ROW(");
    }

    // --- Validation ---

    public override int MaxIdentifierLength => PostgresValidation.MaxIdentifierLength;
    public override int MaxGeneratedNameLength => PostgresValidation.MaxIdentifierLength;

    public override void ValidateFieldName(string name)
    {
        PostgresValidation.ValidateFieldName(name);
    }

    public override IReadOnlySet<string> ReservedKeywords => PostgresValidation.GetReservedKeywords();

    // --- Regex ---

    public override RegexResult ConvertRegex(string re2Pattern)
    {
        return PostgresRegex.ConvertRe2ToPosix(re2Pattern);
    }

    public override bool SupportsRegex => true;

    // --- Capabilities ---

    public override bool SupportsNativeArrays => true;

    public override bool SupportsJsonb => true;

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
                string.Format(CultureInfo.InvariantCulture, "CREATE INDEX idx_{0}_btree ON {1} ({2});", safeName, table, col),
                string.Format(CultureInfo.InvariantCulture, "Comparison operations on '{0}' benefit from B-tree index for efficient range queries and equality checks", col)),
            PatternType.JsonAccess => new IndexRecommendation(col, "GIN",
                string.Format(CultureInfo.InvariantCulture, "CREATE INDEX idx_{0}_gin ON {1} USING GIN ({2});", safeName, table, col),
                string.Format(CultureInfo.InvariantCulture, "JSON path operations on '{0}' benefit from GIN index for efficient nested field access", col)),
            PatternType.RegexMatch => new IndexRecommendation(col, "GIN",
                string.Format(CultureInfo.InvariantCulture, "CREATE INDEX idx_{0}_gin_trgm ON {1} USING GIN ({2} gin_trgm_ops);", safeName, table, col),
                string.Format(CultureInfo.InvariantCulture, "Regex matching on '{0}' benefits from GIN index with pg_trgm extension for pattern matching", col)),
            PatternType.ArrayMembership => new IndexRecommendation(col, "GIN",
                string.Format(CultureInfo.InvariantCulture, "CREATE INDEX idx_{0}_gin ON {1} USING GIN ({2});", safeName, table, col),
                string.Format(CultureInfo.InvariantCulture, "Array membership tests on '{0}' benefit from GIN index for efficient element lookups", col)),
            PatternType.ArrayComprehension => new IndexRecommendation(col, "GIN",
                string.Format(CultureInfo.InvariantCulture, "CREATE INDEX idx_{0}_gin ON {1} USING GIN ({2});", safeName, table, col),
                string.Format(CultureInfo.InvariantCulture, "Array comprehension on '{0}' benefits from GIN index for efficient array operations", col)),
            PatternType.JsonArrayComprehension => new IndexRecommendation(col, "GIN",
                string.Format(CultureInfo.InvariantCulture, "CREATE INDEX idx_{0}_gin ON {1} USING GIN ({2});", safeName, table, col),
                string.Format(CultureInfo.InvariantCulture, "JSONB array comprehension on '{0}' benefits from GIN index for efficient array element access", col)),
            _ => throw new ArgumentOutOfRangeException(nameof(pattern)),
        };
    }

    public IReadOnlyList<PatternType> SupportedPatterns()
    {
        return new[]
        {
            PatternType.Comparison, PatternType.JsonAccess, PatternType.RegexMatch,
            PatternType.ArrayMembership, PatternType.ArrayComprehension, PatternType.JsonArrayComprehension,
        };
    }

    // --- Internal helpers ---

    /// <summary>The steps of a path as JSON, one <c>-&gt;</c> each: <c>-&gt;'k'</c> for a key, <c>-&gt;0</c> for a list index.</summary>
    private static void AppendArrowSteps(StringBuilder w, IReadOnlyList<string> path)
    {
        foreach (string step in path)
        {
            if (IsJsonIndexStep(step))
            {
                AppendArrowIndex(w, step, isFinal: false);
            }
            else
            {
                w.Append("->'").Append(EscapeJsonFieldName(step)).Append('\'');
            }
        }
    }

    private static string EscapeJsonFieldName(string fieldName)
    {
        return fieldName.Replace("'", "''");
    }

    private static string SanitizeIndexName(string column)
    {
        string sanitized = column.Replace(".", "_").Replace(" ", "_").Replace("-", "_");
        return sanitized.Length > 50 ? sanitized.Substring(0, 50) : sanitized;
    }

    /// <summary>Null: <c>DIV(a, b)</c> of two <c>NUMERIC</c>s truncates toward zero, where <c>/</c> does not (16 and 17).</summary>
    public override string? JsonUintDivisionOperator => null;

    /// <summary>True: <c>||</c> takes a NULL array as an empty one.</summary>
    public override bool ConcatenationTakesNullAsEmpty => true;

    /// <summary>
    /// <c>COALESCE(ARRAY_LENGTH(x, 1), CARDINALITY(x))</c>: the first dimension, and 0 for an
    /// empty array, whose <c>ARRAY_LENGTH</c> is NULL, but NULL for a NULL one.
    /// </summary>
    public override void WriteNestedListLength(StringBuilder w, SqlWriter writeExpr)
    {
        w.Append("COALESCE(ARRAY_LENGTH(");
        writeExpr();
        w.Append(", 1), CARDINALITY(");
        writeExpr();
        w.Append("))");
    }

    /// <summary><c>ARRAY(SELECT jsonb_array_elements_text(x))</c>, <c>json_array_elements_text</c> for a json value.</summary>
    public override void WriteJsonListAsArray(StringBuilder w, bool isJsonb, SqlWriter writeJson)
    {
        w.Append(isJsonb ? "ARRAY(SELECT jsonb_array_elements_text(" : "ARRAY(SELECT json_array_elements_text(");
        writeJson();
        w.Append("))");
    }

    /// <summary><c>'{}'</c>: an untyped literal that takes the array type of the other branches; <c>ARRAY[]</c> has none.</summary>
    public override void WriteUntypedEmptyArray(StringBuilder w) => w.Append("'{}'");

    /// <summary>True: <c>jsonb_array_elements_text(x) AS page</c> names the row; its column is <c>value</c>.</summary>
    public override bool JsonArrayElementsAliasNamesRowOnly => true;

    /// <summary><c>jsonb_typeof(r) = 'array'</c>.</summary>
    public override void WriteJsonElementIsArray(StringBuilder w, bool isJsonb, string iterVar) =>
        w.Append(isJsonb ? "jsonb_typeof(" : "json_typeof(").Append(iterVar).Append(") = 'array'");

    /// <summary><c>jsonb_typeof(r-&gt;0) = 'number'</c>.</summary>
    public override void WriteJsonElementIndexIsType(StringBuilder w, bool isJsonb, string iterVar, long index, JsonElementKind? kind) =>
        w.Append(isJsonb ? "jsonb_typeof(" : "json_typeof(").Append(iterVar).Append("->").Append(index).Append(") = '")
            .Append(kind switch { JsonElementKind.Number => "number", JsonElementKind.String => "string", JsonElementKind.Bool => "boolean", _ => "null" })
            .Append('\'');

    /// <summary><c>(r-&gt;&gt;0)::numeric</c>, <c>(r-&gt;&gt;0)::boolean</c>.</summary>
    public override void WriteJsonElementIndexAs(StringBuilder w, bool isJsonb, string iterVar, long index, JsonElementKind kind) =>
        w.Append('(').Append(iterVar).Append("->>").Append(index).Append(')')
            .Append(kind switch { JsonElementKind.Number => "::numeric", JsonElementKind.Bool => "::boolean", _ => "" });

    /// <summary>
    /// <c>jsonb_typeof(r) = 'number'</c>, <c>'string'</c>, <c>'boolean'</c>; <c>json_typeof</c> for
    /// a <c>json</c> column (conformance SPEC.md, "Loop elements compared with a value").
    /// </summary>
    public override void WriteJsonElementIsType(StringBuilder w, bool isJsonb, string iterVar, JsonElementKind kind) =>
        w.Append(isJsonb ? "jsonb_typeof(" : "json_typeof(").Append(iterVar).Append(") = '")
            .Append(kind switch { JsonElementKind.Number => "number", JsonElementKind.String => "string", _ => "boolean" })
            .Append('\'');

    /// <summary><c>(r #&gt;&gt; '{}')::numeric</c>, <c>(r #&gt;&gt; '{}')</c>, <c>(r #&gt;&gt; '{}')::boolean</c>.</summary>
    public override void WriteJsonElementAs(StringBuilder w, bool isJsonb, string iterVar, JsonElementKind kind) =>
        w.Append('(').Append(iterVar).Append(" #>> '{}')")
            .Append(kind switch { JsonElementKind.Number => "::numeric", JsonElementKind.Bool => "::boolean", _ => "" });

    /// <summary><c>jsonb_typeof(r) = 'null'</c>: the element of <c>jsonb_array_elements</c> is never SQL NULL.</summary>
    public override void WriteJsonElementNullTest(StringBuilder w, bool isJsonb, string iterVar, bool negated) =>
        w.Append(isJsonb ? "jsonb_typeof(" : "json_typeof(").Append(iterVar).Append(negated ? ") != 'null'" : ") = 'null'");


    /// <summary><c>CAST(ARRAY(SELECT jsonb_array_elements_text(x)) AS BIGINT[])</c>, or <c>DOUBLE PRECISION[]</c>.</summary>
    public override void WriteJsonNumberListAsArray(StringBuilder w, bool isJsonb, SqlWriter writeJson, bool isDouble)
    {
        w.Append("CAST(");
        WriteJsonListAsArray(w, isJsonb, writeJson);
        w.Append(isDouble ? " AS DOUBLE PRECISION[])" : " AS BIGINT[])");
    }

    /// <summary>The JSON element as text, where it is used as a string (<see cref="IDialect.WriteJsonElementText"/>).</summary>
    public override void WriteJsonElementText(StringBuilder w, bool isJsonb, string iterVar) =>
        w.Append(iterVar).Append(" #>> '{}'");

}
