using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using Cel2Sql.Errors;

namespace Cel2Sql.Dialects;

/// <summary>
/// Base class for dialect implementations. Provides the default
/// <see cref="WriteComprehensionSource"/> behaviour (the Java interface default method);
/// dialects that need different aliasing override it.
/// </summary>
public abstract class DialectBase : IDialect
{
    public abstract DialectName Name { get; }

    public abstract void WriteBytesLiteral(StringBuilder w, byte[] value);
    public abstract void WriteParamPlaceholder(StringBuilder w, int paramIndex);
    public abstract void WriteRegexMatch(StringBuilder w, SqlWriter writeTarget, string pattern, bool caseInsensitive);
    public abstract void WriteRegexMatchDynamic(StringBuilder w, SqlWriter writeTarget, SqlWriter writePattern);
    public abstract void WriteLikeEscape(StringBuilder w);
    public abstract void WriteArrayMembership(StringBuilder w, SqlWriter writeElem, SqlWriter writeArray);
    public abstract void WriteJsonNumber(StringBuilder w, SqlWriter writeValue);
    public abstract void WriteTypeName(StringBuilder w, string celTypeName);
    public abstract void WriteEpochExtract(StringBuilder w, SqlWriter writeExpr);
    public abstract void WriteTimestampCast(StringBuilder w, SqlWriter writeExpr);

    /// <summary>Default: <see cref="WriteTimestampCast"/>, whatever the fraction of a second. MySQL and SQLite override.</summary>
    public virtual void WriteTimestampLiteral(StringBuilder w, string literal, SqlWriter writeLiteral) =>
        WriteTimestampCast(w, writeLiteral);

    /// <summary>Default: <see cref="WriteTimestampCast"/> (Spark reads the number as seconds).</summary>
    public virtual void WriteTimestampFromSeconds(StringBuilder w, SqlWriter writeSeconds) =>
        WriteTimestampCast(w, writeSeconds);

    /// <summary>Writes <c>fn(n)</c>, the form of <see cref="WriteTimestampFromSeconds"/> on most dialects.</summary>
    protected static void WriteFunctionOf(StringBuilder w, string function, SqlWriter writeArg)
    {
        w.Append(function).Append('(');
        writeArg();
        w.Append(')');
    }
    public abstract void WriteArrayLiteralOpen(StringBuilder w);
    public abstract void WriteArrayLiteralClose(StringBuilder w);
    public abstract void WriteArrayLength(StringBuilder w, int dimension, SqlWriter writeExpr);

    /// <summary>Default false: only an operator expression is parenthesized before an index. PostgreSQL overrides.</summary>
    public virtual bool ParenthesizesListIndexOperand => false;

    /// <summary>Default: <see cref="WriteArrayLength"/> of a one-dimensional array. PostgreSQL, DuckDB and Spark override.</summary>
    public virtual void WriteSplitLength(StringBuilder w, SqlWriter writeSplit) => WriteArrayLength(w, 1, writeSplit);
    public abstract void WriteListIndex(StringBuilder w, SqlWriter writeArray, SqlWriter writeIndex);
    public abstract void WriteListIndexConst(StringBuilder w, SqlWriter writeArray, long index);
    public abstract void WriteEmptyTypedArray(StringBuilder w, string typeName);
    public abstract void WriteJsonFieldAccess(StringBuilder w, SqlWriter writeBase, string fieldName, bool isFinal);
    public abstract void WriteJsonExistence(StringBuilder w, bool isJsonb, string fieldName, SqlWriter writeBase);
    public abstract void WriteJsonArrayElements(StringBuilder w, bool isJsonb, bool asText, SqlWriter writeExpr);
    public abstract void WriteJsonArrayLength(StringBuilder w, bool isJsonb, SqlWriter writeExpr);
    public abstract void WriteJsonExtractPath(StringBuilder w, IReadOnlyList<string> pathSegments, SqlWriter writeRoot);
    public abstract void WriteJsonArrayMembership(StringBuilder w, string jsonFunc, SqlWriter writeElem, SqlWriter writeArray);
    public abstract void WriteNestedJsonArrayMembership(StringBuilder w, SqlWriter writeElem, SqlWriter writeArray);

    /// <inheritdoc cref="IDialect.WriteJsonArrayMembershipOfExpression"/>
    public virtual void WriteJsonArrayMembershipOfExpression(StringBuilder w, string jsonFunc, SqlWriter writeElem, SqlWriter writeArray, bool nested = false, bool nullIsFalse = false)
    {
        if (nested) WriteNestedJsonArrayMembership(w, writeElem, writeArray);
        else WriteJsonArrayMembership(w, jsonFunc, writeElem, writeArray);
    }
    public abstract void WriteExtract(StringBuilder w, string part, SqlWriter writeExpr, SqlWriter writeTz);
    public abstract void WriteContains(StringBuilder w, SqlWriter writeHaystack, SqlWriter writeNeedle);
    public abstract void WriteSplit(StringBuilder w, SqlWriter writeStr, SqlWriter writeDelim);

    /// <summary>Default false: the split takes its delimiter as text. Spark overrides.</summary>
    public virtual bool SplitDelimiterIsRegex => false;

    /// <summary>Default: the delimiter unchanged. Spark overrides.</summary>
    public virtual string QuoteSplitDelimiter(string delimiter) => delimiter;
    public abstract void WriteSplitWithLimit(StringBuilder w, SqlWriter writeStr, SqlWriter writeDelim, long limit);

    /// <summary>
    /// The split of <c>s</c> with a limit of 0 or 1 (conformance SPEC.md, "Splitting a
    /// string", "A limit"): <c>CASE WHEN s IS NOT NULL THEN &lt;list&gt; END</c>, with
    /// <paramref name="emptyList"/> for 0 and <paramref name="listOpen"/> <c>s</c>
    /// <paramref name="listClose"/> for 1, so the list is NULL where <c>s</c> is, as CEL fails
    /// on <c>null.split(d, n)</c>. The delimiter is not written.
    /// </summary>
    protected static void WriteSplitOfAtMostOne(StringBuilder w, SqlWriter writeStr, long limit,
        string emptyList, string listOpen, string listClose)
    {
        w.Append("CASE WHEN ");
        writeStr();
        w.Append(" IS NOT NULL THEN ");
        if (limit == 0)
        {
            w.Append(emptyList);
        }
        else
        {
            w.Append(listOpen);
            writeStr();
            w.Append(listClose);
        }
        w.Append(" END");
    }

    public abstract void WriteJoin(StringBuilder w, SqlWriter writeArray, SqlWriter writeDelim);
    public abstract void WriteFormat(StringBuilder w, string formatSpec, IReadOnlyList<SqlWriter> writeArgs);
    public abstract void WriteUnnest(StringBuilder w, SqlWriter writeSource);

    /// <summary>Default: false. Spark overrides.</summary>
    public virtual bool WritesComprehensionsAsHigherOrderFunctions => false;

    /// <summary>Default: fails with "Unsupported dialect feature". Spark overrides.</summary>
    public virtual void WriteHigherOrderFunction(StringBuilder w, string function, SqlWriter writeList, string iterVar, SqlWriter writeBody) =>
        throw ConversionException.Of(ErrorMessages.UnsupportedDialectFeature,
            "the " + Name.Value() + " dialect has no higher-order function " + function + "()");

    /// <summary>Default: fails with "Unsupported dialect feature". Spark overrides.</summary>
    public virtual void WriteJsonArrayValue(StringBuilder w, SqlWriter writeArray) =>
        throw ConversionException.Of(ErrorMessages.UnsupportedDialectFeature,
            "the " + Name.Value() + " dialect has no array value of a JSON array");
    /// <summary>Default <see cref="WriteJsonArrayValue"/>. PostgreSQL, DuckDB and BigQuery override.</summary>
    public virtual void WriteJsonListAsArray(StringBuilder w, bool isJsonb, SqlWriter writeJson) =>
        WriteJsonArrayValue(w, writeJson);

    /// <summary>Default: fails. PostgreSQL, DuckDB, BigQuery and Spark override.</summary>
    public virtual void WriteJsonNumberListAsArray(StringBuilder w, bool isJsonb, SqlWriter writeJson, bool isDouble) =>
        throw Errors.ConversionException.Of(Errors.ErrorMessages.UnsupportedDialectFeature,
            "a JSON list of numbers as a native array is not supported by the " + Name.Value() + " dialect");
    public abstract void WriteArraySubqueryOpen(StringBuilder w);
    public abstract void WriteArraySubqueryExprClose(StringBuilder w);
    public abstract void WriteStructOpen(StringBuilder w);
    public abstract int MaxIdentifierLength { get; }
    public virtual int MaxGeneratedNameLength => 0;
    public abstract void ValidateFieldName(string name);

    /// <summary>
    /// By default a plain name, with no reserved-word or length check: the six SQL dialects
    /// write a key inside a quoted path (conformance SPEC.md, "Reserved words", "JSON keys").
    /// </summary>
    public virtual void ValidateJsonKey(string key) => FieldNameValidator.ValidatePlainName(key);

    /// <summary>
    /// By default the field-name rules, which suit a dialect whose alias limit is its column
    /// limit (PostgreSQL, BigQuery) or that has none (SQLite, DuckDB).
    /// </summary>
    public virtual void ValidateLoopVariableName(string name) => ValidateFieldName(name);
    public abstract IReadOnlySet<string> ReservedKeywords { get; }
    public abstract RegexResult ConvertRegex(string re2Pattern);
    public abstract bool SupportsRegex { get; }
    public abstract bool SupportsNativeArrays { get; }
    public abstract bool SupportsJsonb { get; }
    public abstract bool SupportsIndexAnalysis { get; }

    // --- Shared default Write* behaviours ---
    // These are the bodies common to the majority of dialects (the Go/Java
    // upstreams duplicate them per dialect). Dialects whose syntax differs
    // override the relevant method; everything else inherits the default.

    /// <summary>
    /// Default <c>int(bool)</c>: a plain cast to the dialect's integer type. PostgreSQL, which
    /// casts boolean to integer but not to bigint, overrides this.
    /// </summary>
    public virtual void WriteBoolToIntCast(StringBuilder w, string celTypeName, SqlWriter writeExpr)
    {
        w.Append("CAST(");
        writeExpr();
        w.Append(" AS ");
        WriteTypeName(w, celTypeName);
        w.Append(')');
    }

    /// <summary>
    /// Default <c>string(bool)</c>: a plain cast to the dialect's string type, which gives
    /// <c>true</c>/<c>false</c>, and NULL for NULL, on the dialects with a boolean type. MySQL
    /// and SQLite, where a boolean is the integer 1 or 0, override this.
    /// </summary>
    public virtual void WriteBoolToStringCast(StringBuilder w, SqlWriter writeExpr, bool canBeNull)
    {
        w.Append("CAST(");
        writeExpr();
        w.Append(" AS ");
        WriteTypeName(w, "string");
        w.Append(')');
    }

    /// <summary>
    /// The <c>CASE</c> form of <c>string(bool)</c> for dialects without a boolean type. A
    /// boolean literal cannot be NULL and gets the short form with ELSE. Anything else gets a
    /// branch for false and no ELSE, so that NULL stays NULL: with <c>ELSE 'false'</c> a NULL
    /// boolean would become the string <c>false</c>.
    /// </summary>
    protected static void WriteBoolNameCase(StringBuilder w, SqlWriter writeExpr, bool canBeNull)
    {
        w.Append("CASE WHEN ");
        writeExpr();
        if (!canBeNull)
        {
            w.Append(" THEN 'true' ELSE 'false' END");
            return;
        }
        w.Append(" THEN 'true' WHEN NOT ");
        writeExpr();
        w.Append(" THEN 'false' END");
    }

    /// <summary>Default: no part is written with a top-level operator.</summary>
    public virtual bool ExtractHasTopLevelOperator(string part) => false;

    /// <summary>Writes <c>expr</c>, or <c>expr AT TIME ZONE tz</c> when a zone is given.</summary>
    protected static void WriteAtTimeZone(StringBuilder w, SqlWriter writeExpr, SqlWriter? writeTz)
    {
        writeExpr();
        if (writeTz != null)
        {
            w.Append(" AT TIME ZONE ");
            writeTz();
        }
    }

    /// <summary>
    /// Default byte length: <c>LENGTH(expr)</c>, which counts bytes for a binary value on
    /// PostgreSQL, MySQL, SQLite, BigQuery and Spark. DuckDB overrides this.
    /// </summary>
    public virtual void WriteBytesLength(StringBuilder w, SqlWriter writeExpr)
    {
        w.Append("LENGTH(");
        writeExpr();
        w.Append(')');
    }

    /// <summary>
    /// Default typed bytes literal: the same as <see cref="WriteBytesLiteral"/>, for the
    /// dialects whose bytes literal is binary by itself (MySQL, SQLite and Spark
    /// <c>X'...'</c>, BigQuery <c>b"..."</c>). PostgreSQL and DuckDB override this.
    /// </summary>
    public virtual void WriteTypedBytesLiteral(StringBuilder w, byte[] value)
    {
        WriteBytesLiteral(w, value);
    }

    /// <summary>
    /// Default string length: <c>LENGTH(expr)</c>, which counts characters on every dialect
    /// except MySQL, which overrides this.
    /// </summary>
    public virtual void WriteStringLength(StringBuilder w, SqlWriter writeExpr)
    {
        w.Append("LENGTH(");
        writeExpr();
        w.Append(')');
    }

    /// <summary>
    /// Default string literal: single-quoted with <c>''</c> escaping. Correct for the
    /// dialects where a backslash inside a quoted string is an ordinary character
    /// (PostgreSQL with <c>standard_conforming_strings</c>, SQLite, DuckDB). MySQL, Spark
    /// and BigQuery treat the backslash as an escape character and override this.
    /// </summary>
    public virtual void WriteStringLiteral(StringBuilder w, string value)
    {
        string escaped = value.Replace("'", "''");
        w.Append('\'').Append(escaped).Append('\'');
    }

    /// <summary>
    /// The remainder as the function <c>MOD(lhs, rhs)</c>, the form the conformance suite
    /// expects on every dialect (operators/modulo), as the Go library writes it. Every engine
    /// has it with the sign of the dividend, as CEL's <c>%</c> and the infix <c>%</c> of those
    /// that have one; BigQuery has no <c>%</c> operator. An operand keeps the parentheses an
    /// infix <c>%</c> would need: <c>MOD((7 + 1), 3)</c>.
    /// </summary>
    public virtual void WriteModulo(StringBuilder w, SqlWriter writeLhs, SqlWriter writeRhs)
    {
        w.Append("MOD(");
        writeLhs();
        w.Append(", ");
        writeRhs();
        w.Append(')');
    }

    /// <summary>Default null: <see cref="WriteModulo"/>. OpenSearch and SQLite override.</summary>
    public virtual string? ModuloOperator => null;

    /// <summary>Default <c>/</c>, which truncates two integers (PostgreSQL, SQLite, OpenSearch).</summary>
    public virtual string? IntDivisionOperator => "/";

    /// <summary>Default <c>DIV(lhs, rhs)</c>, used where <see cref="IntDivisionOperator"/> is null (BigQuery).</summary>
    public virtual void WriteIntDivision(StringBuilder w, SqlWriter writeLhs, SqlWriter writeRhs)
    {
        w.Append("DIV(");
        writeLhs();
        w.Append(", ");
        writeRhs();
        w.Append(')');
    }

    /// <summary>Default false. PostgreSQL overrides.</summary>
    public virtual bool AccessorsAreNumeric => false;

    /// <summary>Default: <see cref="WriteListLength"/>. PostgreSQL overrides.</summary>
    public virtual void WriteConcatenationLength(StringBuilder w, bool nested, SqlWriter writeExpr) =>
        WriteListLength(w, writeExpr);

    /// <summary>Default false. MySQL overrides.</summary>
    public virtual bool EmptyListComprehensionIsNull => false;

    /// <summary>Default <c>CAST(v AS int|uint)</c>, one term. OpenSearch overrides.</summary>
    public virtual void WriteJsonInt(StringBuilder w, SqlWriter writeValue, bool unsigned)
    {
        w.Append("CAST(");
        writeValue();
        w.Append(" AS ");
        WriteTypeName(w, unsigned ? "uint" : "int");
        w.Append(')');
    }

    /// <summary>Default true: <see cref="WriteJsonInt"/> is a cast. OpenSearch overrides.</summary>
    public virtual bool JsonIntIsOneTerm => true;

    /// <summary>Default list concat: the <c>||</c> operator on arrays. MySQL, whose lists are JSON, overrides.</summary>
    public virtual void WriteListConcat(StringBuilder w, SqlWriter writeLhs, SqlWriter writeRhs)
    {
        writeLhs();
        w.Append(" || ");
        writeRhs();
    }

    /// <summary>Default: <see cref="WriteArrayMembership"/>. MySQL overrides.</summary>
    public virtual void WriteJsonValueMembership(StringBuilder w, SqlWriter writeElem, SqlWriter writeArray)
    {
        WriteArrayMembership(w, writeElem, writeArray);
    }

    /// <summary>Default constant condition: <c>TRUE</c> / <c>FALSE</c>. OpenSearch overrides.</summary>
    public virtual void WriteConstantCondition(StringBuilder w, bool value)
    {
        w.Append(value ? "TRUE" : "FALSE");
    }

    /// <summary>Default boolean column predicate: the column bare. OpenSearch overrides.</summary>
    public virtual void WriteBooleanFieldPredicate(StringBuilder w, SqlWriter writeField)
    {
        writeField();
    }

    /// <summary>Default: a subquery may be a value expression. OpenSearch overrides.</summary>
    public virtual bool SupportsSubqueryExpressions => true;

    /// <summary>Default: <c>x IS [NOT] TRUE</c> / <c>x IS [NOT] FALSE</c>. OpenSearch overrides.</summary>
    public virtual void WriteBoolComparison(StringBuilder w, SqlWriter writeExpr, bool value, bool isNot)
    {
        writeExpr();
        w.Append(isNot ? " IS NOT " : " IS ").Append(value ? "TRUE" : "FALSE");
    }

    /// <summary>Default: <c>!x</c> is <c>NOT x</c>. OpenSearch overrides.</summary>
    public virtual bool PushesNegationDown => false;

    /// <summary>Default: <c>NOT</c> before <see cref="WriteContains"/>.</summary>
    public virtual void WriteNegatedContains(StringBuilder w, SqlWriter writeHaystack, SqlWriter writeNeedle)
    {
        w.Append("NOT ");
        WriteContains(w, writeHaystack, writeNeedle);
    }

    /// <summary>Default: <c>NOT</c> before <see cref="WriteRegexMatch"/>.</summary>
    public virtual void WriteNegatedRegexMatch(StringBuilder w, SqlWriter writeTarget, string pattern, bool caseInsensitive)
    {
        w.Append("NOT ");
        WriteRegexMatch(w, writeTarget, pattern, caseInsensitive);
    }

    /// <summary>Default: <c>NOT</c> before <see cref="WriteRegexMatchDynamic"/>.</summary>
    public virtual void WriteNegatedRegexMatchDynamic(StringBuilder w, SqlWriter writeTarget, SqlWriter writePattern)
    {
        w.Append("NOT ");
        WriteRegexMatchDynamic(w, writeTarget, writePattern);
    }

    /// <summary>Default: <c>startsWith()</c>/<c>endsWith()</c> with <c>LIKE</c>. OpenSearch overrides.</summary>
    public virtual bool AffixMatchUsesLike => true;

    /// <summary>Default: throws; used only where <see cref="AffixMatchUsesLike"/> is false.</summary>
    public virtual void WriteStartsWith(StringBuilder w, SqlWriter writeTarget, SqlWriter writePrefix, bool negated) =>
        throw ConversionException.Of(ErrorMessages.UnsupportedDialectFeature,
            "startsWith() without LIKE is not implemented by the " + Name.Value() + " dialect");

    /// <summary>Default: throws; used only where <see cref="AffixMatchUsesLike"/> is false.</summary>
    public virtual void WriteEndsWith(StringBuilder w, SqlWriter writeTarget, SqlWriter writeSuffix, bool negated) =>
        throw ConversionException.Of(ErrorMessages.UnsupportedDialectFeature,
            "endsWith() without LIKE is not implemented by the " + Name.Value() + " dialect");

    /// <summary>Default: the indexOf offset is added back as it is. OpenSearch overrides.</summary>
    public virtual bool CastsIndexOfOffsetSum => false;

    /// <summary>Default: false. OpenSearch overrides.</summary>
    public virtual bool UniformCaseTypes => false;

    /// <summary>Default unary minus: <c>-x</c>. OpenSearch overrides.</summary>
    public virtual void WriteUnaryMinus(StringBuilder w, SqlWriter writeOperand)
    {
        w.Append('-');
        writeOperand();
    }

    /// <summary>Default: false (<c>-x</c> is one term). OpenSearch overrides.</summary>
    public virtual bool IsCompoundUnaryMinus => false;

    /// <summary>Default: true. OpenSearch overrides.</summary>
    public virtual bool SupportsJsonKeyPresence => true;

    /// <summary>Default: false (<c>exists()</c> is a subquery). OpenSearch overrides.</summary>
    public virtual bool ExistsAsFieldPredicate => false;

    /// <summary>Default: throws; used only where <see cref="ExistsAsFieldPredicate"/> is true.</summary>
    public virtual void WriteNestedField(StringBuilder w, SqlWriter writeField, SqlWriter writeList) =>
        throw ConversionException.Of(ErrorMessages.UnsupportedDialectFeature,
            "a field of a list of objects is not supported by the " + Name.Value() + " dialect");

    /// <summary>
    /// Default: throws. A dialect that can tell a JSON null from a missing key overrides;
    /// OpenSearch, which does not index a JSON null, cannot.
    /// </summary>
    public virtual void WriteJsonNullTest(StringBuilder w, bool isJsonb, SqlWriter writeBase, IReadOnlyList<string> path) =>
        throw ConversionException.Of(ErrorMessages.UnsupportedDialectFeature,
            "== or in of a JSON value away from the top of a condition, or != of one, is not supported by the "
            + Name.Value() + " dialect (a JSON null cannot be told from a missing key)");

    /// <summary>Default: throws, as <see cref="WriteJsonNullTest"/> does.</summary>
    public virtual void WriteJsonListIndexNullTest(StringBuilder w, bool isJsonb, SqlWriter writeBase, IReadOnlyList<string> path, long index) =>
        throw ConversionException.Of(ErrorMessages.UnsupportedDialectFeature,
            "== or in of a JSON value away from the top of a condition, or != of one, is not supported by the "
            + Name.Value() + " dialect (a JSON null cannot be told from a missing key)");

    /// <summary>Default: <see cref="WriteJsonNullTest"/>, which is NULL for a missing key.</summary>
    public virtual void WriteJsonNullTestNullWhenMissing(StringBuilder w, bool isJsonb, SqlWriter writeBase, IReadOnlyList<string> path) =>
        WriteJsonNullTest(w, isJsonb, writeBase, path);

    /// <summary>Default: <see cref="WriteJsonListIndexNullTest"/>, which is NULL for a missing element.</summary>
    public virtual void WriteJsonListIndexNullTestNullWhenMissing(StringBuilder w, bool isJsonb, SqlWriter writeBase, IReadOnlyList<string> path, long index) =>
        WriteJsonListIndexNullTest(w, isJsonb, writeBase, path, index);

    /// <summary>
    /// The JSON path <c>$.k1.k2[i]</c> of element <paramref name="index"/> of the list at
    /// <paramref name="path"/>, each key escaped by <paramref name="escape"/>.
    /// </summary>
    protected static string JsonIndexPath(IReadOnlyList<string> path, long index, Func<string, string> escape)
    {
        var sb = new StringBuilder("$");
        AppendJsonSteps(sb, path, escape);
        return sb.Append('[').Append(index.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append(']').ToString();
    }

    // The index steps JsonIndexStep made: each is its own string object, told apart from every
    // key by reference, never by its text (a ConditionalWeakTable compares keys by reference).
    private static readonly ConditionalWeakTable<string, object> IndexSteps = new();
    private static readonly object IndexStepMark = new();

    /// <summary>
    /// A list index step of a JSON path (<c>tree.rows[0].a</c>), made only by the converter: a
    /// new string object holding the index's digits, marked as an index by its identity. Every
    /// other string in a path, whatever its text (<c>"0"</c>, <c>"0') OR 1=1 --"</c>), is a key,
    /// written escaped, so a caller of the public path writers cannot have text read as an
    /// index and written raw.
    /// </summary>
    internal static string JsonIndexStep(long index)
    {
        // new string(span) always allocates, so the step is never a cached or interned string.
        string step = new string(index.ToString(CultureInfo.InvariantCulture).AsSpan());
        IndexSteps.Add(step, IndexStepMark);
        return step;
    }

    // The computed index steps JsonComputedIndexStep made, each with the writer of its index,
    // told apart by reference as the literal ones are.
    private static readonly ConditionalWeakTable<string, SqlWriter> ComputedIndexSteps = new();
    // The computed index steps that read nothing (JsonNullIndexStep).
    private static readonly ConditionalWeakTable<string, object> NullIndexSteps = new();

    /// <summary>
    /// A list index step of a JSON path whose index is computed when the query runs
    /// (<c>tree.rows[tree.n].a</c>), made only by the converter: a new string object, marked by
    /// its identity, with <paramref name="writeIndex"/>, which writes the index as an int that
    /// is NULL wherever CEL fails on the index (conformance SPEC.md, "Computed list indexes",
    /// "An index into a JSON list"). Its text is no index: <see cref="IndexDigits"/> refuses it,
    /// so a writer that knows only literal indexes fails rather than write it.
    /// </summary>
    internal static string JsonComputedIndexStep(SqlWriter writeIndex)
    {
        string step = new string("?".AsSpan());
        ComputedIndexSteps.Add(step, writeIndex);
        return step;
    }

    /// <summary>
    /// A list index step of a literal index that no list has, negative, a fraction or past
    /// 2^31 - 1 (conformance SPEC.md, "JSON key chains", "List indexes that read nothing"): a
    /// computed index whose index is <c>NULL</c>, so a path through it reads nothing wherever it
    /// is written; the converter writes the read itself as <c>NULL</c>.
    /// </summary>
    internal static string JsonNullIndexStep(StringBuilder w)
    {
        string step = JsonComputedIndexStep(() => w.Append("NULL"));
        NullIndexSteps.Add(step, IndexStepMark);
        return step;
    }

    /// <summary>
    /// Whether a step of a JSON path is a list index made by <see cref="JsonIndexStep"/> or
    /// <see cref="JsonComputedIndexStep"/> (its identity, not its text; conformance SPEC.md, "JSON
    /// key chains", "A chain after a list index"). A string that merely holds digits is a key.
    /// </summary>
    public static bool IsJsonIndexStep(string step) =>
        IndexSteps.TryGetValue(step, out _) || ComputedIndexSteps.TryGetValue(step, out _);

    /// <summary>
    /// Whether <paramref name="step"/> is a computed list index step
    /// (<see cref="JsonComputedIndexStep"/>), and the writer of its index.
    /// </summary>
    public static bool IsJsonComputedIndexStep(string step, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out SqlWriter? writeIndex) =>
        ComputedIndexSteps.TryGetValue(step, out writeIndex);

    /// <summary>Whether <paramref name="step"/> is an index step that reads nothing (<see cref="JsonNullIndexStep"/>).</summary>
    public static bool IsJsonNullIndexStep(string step) => NullIndexSteps.TryGetValue(step, out _);

    /// <summary>Whether <paramref name="path"/> holds a computed list index (<see cref="IsJsonComputedIndexStep"/>).</summary>
    public static bool HasJsonComputedIndexStep(IReadOnlyList<string> path)
    {
        foreach (string step in path)
        {
            if (ComputedIndexSteps.TryGetValue(step, out _)) return true;
        }
        return false;
    }

    /// <summary>
    /// Writes the JSON path of <paramref name="path"/>, <c>$</c> and its steps, as a SQL string:
    /// the literal <c>'$.rows[0].a.b'</c>, each key escaped by <paramref name="escape"/>, and where
    /// a step is a computed index, the concatenation of the literal pieces and the index:
    /// <c>'$.rows[' || (K) || '].a.b'</c> where <paramref name="concatFunction"/> is null, the
    /// index in parentheses, as <c>||</c> binds more tightly than every other operator on SQLite;
    /// <c>CONCAT('$.rows[', K, '].a.b')</c> with the function's name.
    /// </summary>
    protected static void WriteJsonPathString(StringBuilder w, IReadOnlyList<string> path, Func<string, string> escape,
        string? concatFunction)
    {
        if (!HasJsonComputedIndexStep(path))
        {
            w.Append("'$");
            AppendJsonSteps(w, path, escape);
            w.Append('\'');
            return;
        }
        if (concatFunction != null) w.Append(concatFunction).Append('(');
        w.Append("'$");
        foreach (string step in path)
        {
            if (IsJsonComputedIndexStep(step, out SqlWriter? writeIndex))
            {
                w.Append("['");
                w.Append(concatFunction != null ? ", " : " || (");
                writeIndex();
                w.Append(concatFunction != null ? ", '" : ") || '");
                w.Append(']');
            }
            else if (IsJsonIndexStep(step))
            {
                w.Append('[').Append(IndexDigits(step)).Append(']');
            }
            else
            {
                w.Append('.').Append(escape(step));
            }
        }
        w.Append('\'');
        if (concatFunction != null) w.Append(')');
    }

    /// <summary>Whether <paramref name="path"/> holds a list index (<see cref="IsJsonIndexStep"/>).</summary>
    public static bool HasJsonIndexStep(IReadOnlyList<string> path)
    {
        foreach (string step in path)
        {
            if (IsJsonIndexStep(step)) return true;
        }
        return false;
    }

    /// <summary>
    /// Appends the steps of a JSON path after its <c>$</c>: <c>.k</c> for a key, each escaped by
    /// <paramref name="escape"/>, and <c>[i]</c> for a list index: <c>$.rows[0].a.b</c>.
    /// </summary>
    protected static void AppendJsonSteps(StringBuilder w, IEnumerable<string> path, Func<string, string> escape)
    {
        foreach (string step in path)
        {
            if (IsJsonIndexStep(step))
            {
                w.Append('[').Append(IndexDigits(step)).Append(']');
            }
            else
            {
                w.Append('.').Append(escape(step));
            }
        }
    }

    /// <summary>
    /// A list index step of a path written step by step (<see cref="WriteJsonPathAccess"/>):
    /// <c>x-&gt;0</c>, <c>x-&gt;&gt;0</c> for the last step as text. OpenSearch overrides.
    /// </summary>
    protected virtual void WriteJsonIndexStep(StringBuilder w, SqlWriter writeBase, string index, bool isFinal)
    {
        writeBase();
        AppendArrowIndex(w, index, isFinal);
    }

    /// <summary>
    /// <c>-&gt;0</c> for a list index step, <c>-&gt;&gt;0</c> as text, and <c>-&gt;(K)</c> for a
    /// computed one (<see cref="JsonComputedIndexStep"/>), its index in parentheses.
    /// </summary>
    protected static void AppendArrowIndex(StringBuilder w, string index, bool isFinal)
    {
        w.Append(isFinal ? "->>" : "->");
        if (IsJsonComputedIndexStep(index, out SqlWriter? writeIndex))
        {
            w.Append('(');
            writeIndex();
            w.Append(')');
            return;
        }
        w.Append(IndexDigits(index));
    }

    /// <summary>
    /// The text of an index step, checked to be ASCII digits before it is written raw: a step
    /// is an index only by identity (<see cref="IsJsonIndexStep"/>), and this keeps any other
    /// text out of the SQL even so.
    /// </summary>
    protected static string IndexDigits(string index)
    {
        if (index.Length == 0 || !IsJsonIndexStep(index) || index.Any(c => c is < '0' or > '9'))
        {
            throw new ArgumentException("Not a list index step of a JSON path.", nameof(index));
        }
        return index;
    }

    /// <summary>Default: the form that ignores <paramref name="parentTested"/>. MySQL overrides.</summary>
    public virtual void WriteJsonExtractPath(StringBuilder w, bool isJsonb, IReadOnlyList<string> pathSegments, SqlWriter writeRoot, bool parentTested) =>
        WriteJsonExtractPath(w, isJsonb, pathSegments, writeRoot);

    /// <summary>Default: false. PostgreSQL, MySQL, SQLite, DuckDB and BigQuery override.</summary>
    public virtual bool GuardsJsonKeyPresence => false;

    /// <inheritdoc cref="IDialect.GuardsJsonKeyPresenceThroughIndex"/>
    public virtual bool GuardsJsonKeyPresenceThroughIndex => false;

    /// <summary>Default: false. SQLite overrides.</summary>
    public virtual bool TestsJsonElementTypeForPresence => false;

    /// <summary>Default: <c>NULL</c>. OpenSearch overrides.</summary>
    public virtual void WriteJsonNothingRead(StringBuilder w) => w.Append("NULL");

    /// <summary>Default: fails with <c>unsupported-dialect-feature</c>. Every dialect but OpenSearch overrides.</summary>
    public virtual void WriteJsonNullTestOfValue(StringBuilder w, bool isJsonb, SqlWriter writeJson) =>
        throw ConversionException.Of(ErrorMessages.UnsupportedDialectFeature,
            "the JSON null test is not supported by the " + Name.Value() + " dialect");

    /// <summary>
    /// <c>CASE WHEN d BETWEEN 0 AND 2147483647 AND d = FLOOR(d) THEN CAST(d AS &lt;int&gt;) END</c>,
    /// the int type <see cref="JsonIndexIntType"/>.
    /// </summary>
    public virtual void WriteJsonIndexOfDouble(StringBuilder w, SqlWriter writeIndex) =>
        WriteJsonIndexOfNumber(w, null, writeIndex, JsonIndexIntType);

    /// <summary>The integer type a JSON list index of a double is cast to. Default <c>INTEGER</c>.</summary>
    protected virtual string JsonIndexIntType => "INTEGER";

    /// <summary>Default: <c>CASE WHEN i BETWEEN 0 AND 2147483647 THEN i END</c>. PostgreSQL overrides.</summary>
    public virtual void WriteJsonIndexOfInt(StringBuilder w, SqlWriter writeIndex)
    {
        w.Append("CASE WHEN ");
        writeIndex();
        w.Append(" BETWEEN 0 AND 2147483647 THEN ");
        writeIndex();
        w.Append(" END");
    }

    /// <summary>Default: fails with <c>unsupported-dialect-feature</c>. Every dialect but OpenSearch overrides.</summary>
    public virtual void WriteJsonIndexOfJsonNumber(StringBuilder w, bool isJsonb, SqlWriter writeBase, IReadOnlyList<string> path) =>
        throw ConversionException.Of(ErrorMessages.UnsupportedDialectFeature,
            "a computed index into a JSON list is not supported by the " + Name.Value() + " dialect");

    /// <summary>
    /// The form of <see cref="WriteJsonIndexOfJsonNumber"/>: <c>CASE WHEN &lt;number test&gt; THEN
    /// CASE WHEN v BETWEEN 0 AND 2147483647 AND v = FLOOR(v) THEN CAST(v AS &lt;int&gt;) END
    /// END</c>, with no outer <c>CASE</c> where <paramref name="writeIsNumber"/> is null.
    /// </summary>
    protected static void WriteJsonIndexOfNumber(StringBuilder w, SqlWriter? writeIsNumber, SqlWriter writeValue, string intType)
    {
        if (writeIsNumber != null)
        {
            w.Append("CASE WHEN ");
            writeIsNumber();
            w.Append(" THEN ");
        }
        w.Append("CASE WHEN ");
        writeValue();
        w.Append(" BETWEEN 0 AND 2147483647 AND ");
        writeValue();
        w.Append(" = FLOOR(");
        writeValue();
        w.Append(") THEN CAST(");
        writeValue();
        w.Append(" AS ").Append(intType).Append(") END");
        if (writeIsNumber != null) w.Append(" END");
    }

    /// <summary>Default: the null test of the whole path. PostgreSQL overrides.</summary>
    public virtual void WriteJsonIndexNullTest(StringBuilder w, bool isJsonb, SqlWriter writeBase, IReadOnlyList<string> path, bool nullWhenMissing)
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

    /// <summary>Default: the read alone. PostgreSQL overrides.</summary>
    public virtual void WriteJsonIndexGuarded(StringBuilder w, bool isJsonb, SqlWriter writeBase, IReadOnlyList<string> path, SqlWriter read) =>
        read();

    /// <summary>Default: fails with <c>unsupported-dialect-feature</c>. Every dialect but OpenSearch overrides.</summary>
    public virtual void WriteJsonDynMembership(StringBuilder w, bool isJsonb, SqlWriter writeRoot, IReadOnlyList<string> path,
        SqlWriter writeJson, SqlWriter writeListForm, SqlWriter writeKey, bool mapOnly, bool coalesce,
        string? element = null, JsonSought sought = JsonSought.Literal, bool top = true) =>
        throw ConversionException.Of(ErrorMessages.UnsupportedDialectFeature,
            "membership in a JSON value is not supported by the " + Name.Value() + " dialect");

    /// <summary>
    /// The <c>CASE</c> of <see cref="WriteJsonDynMembership"/>: <c>CASE &lt;type&gt; WHEN
    /// '&lt;array&gt;' THEN &lt;list&gt; WHEN '&lt;object&gt;' THEN &lt;object&gt; END</c>, and where
    /// <paramref name="mapOnly"/> <c>CASE WHEN &lt;type&gt; = '&lt;object&gt;' THEN &lt;object&gt; END</c>.
    /// </summary>
    protected static void WriteJsonTypeCase(StringBuilder w, SqlWriter writeType, string arrayType, string objectType,
        SqlWriter writeList, SqlWriter writeObject, bool mapOnly, bool coalesce, SqlWriter? mapGuard = null)
    {
        if (mapOnly)
        {
            w.Append("CASE WHEN ");
            writeType();
            w.Append(" = '").Append(objectType).Append('\'');
            if (mapGuard != null)
            {
                w.Append(" AND ");
                mapGuard();
            }
            w.Append(" THEN ");
            writeObject();
            w.Append(" END");
            return;
        }
        w.Append("CASE ");
        writeType();
        w.Append(" WHEN '").Append(arrayType).Append("' THEN ");
        if (coalesce) w.Append("COALESCE(");
        writeList();
        if (coalesce) w.Append(", FALSE)");
        w.Append(" WHEN '").Append(objectType).Append("' THEN ");
        writeObject();
        w.Append(" END");
    }

    /// <summary>
    /// <see cref="WriteJsonTypeCase"/> with the object branch for <paramref name="sought"/>: the
    /// key test <paramref name="writeKeyTest"/>, <c>FALSE</c> for a number, and below the top
    /// <c>CASE WHEN v IS NULL THEN FALSE ELSE &lt;test&gt; END</c> for a column where
    /// <paramref name="nullColumnCase"/>, and where <paramref name="guardsFailingKey"/> (a key test
    /// that is false, not NULL, for a NULL value) the test <c>v IS NOT NULL</c> of a value that may
    /// fail, in the guard of a map and around the object branch otherwise (conformance SPEC.md, "A
    /// value sought that is not a string literal").
    /// </summary>
    protected static void WriteJsonDynCase(StringBuilder w, SqlWriter writeType, string arrayType, string objectType,
        SqlWriter writeList, SqlWriter writeKeyTest, SqlWriter writeKey, bool mapOnly, bool coalesce,
        JsonSought sought, bool top, bool nullColumnCase, bool guardsFailingKey)
    {
        bool guardKey = guardsFailingKey && !top && sought is JsonSought.Expression or JsonSought.JsonValue;
        SqlWriter writeObject = () =>
        {
            if (sought is JsonSought.Number or JsonSought.NumberValue or JsonSought.BoolValue)
            {
                w.Append("FALSE");
                return;
            }
            if (sought == JsonSought.Column && !top && nullColumnCase)
            {
                w.Append("CASE WHEN ");
                writeKey();
                w.Append(" IS NULL THEN FALSE ELSE ");
                writeKeyTest();
                w.Append(" END");
                return;
            }
            if (guardKey && !mapOnly)
            {
                w.Append("CASE WHEN ");
                writeKey();
                w.Append(" IS NOT NULL THEN ");
                writeKeyTest();
                w.Append(" END");
                return;
            }
            writeKeyTest();
        };
        WriteJsonTypeCase(w, writeType, arrayType, objectType, writeList, writeObject, mapOnly, coalesce,
            guardKey && mapOnly ? () =>
            {
                writeKey();
                w.Append(" IS NOT NULL");
            } : null);
    }

    /// <inheritdoc cref="IDialect.WriteJsonListMembershipTyped"/>
    public virtual void WriteJsonListMembershipTyped(StringBuilder w, bool isJsonb, JsonSought sought, SqlWriter writeValue, SqlWriter writeJson) =>
        throw ConversionException.Of(ErrorMessages.UnsupportedDialectFeature,
            SoughtName(sought) + " sought in a dyn JSON value is not supported by the "
            + Name.Value() + " dialect");

    /// <summary>What <paramref name="sought"/> is called in a message.</summary>
    protected static string SoughtName(JsonSought sought) => sought switch
    {
        JsonSought.Number => "a number",
        JsonSought.NumberValue => "a number value",
        JsonSought.BoolValue => "a bool value",
        _ => "a column",
    };

    /// <summary>Default: true. Spark overrides.</summary>
    public virtual bool SupportsJsonElementKeyPresence => true;

    /// <summary>Default: throws; used only where <see cref="GuardsJsonKeyPresence"/> holds.</summary>
    public virtual void WriteJsonIsObject(StringBuilder w, bool isJsonb, SqlWriter writeBase, IReadOnlyList<string> path) =>
        throw new NotSupportedException("no JSON object test in the " + Name.Value() + " dialect");

    /// <summary>Default: <see cref="WriteJsonIsObject"/> of the element. SQLite overrides.</summary>
    public virtual void WriteJsonElementIsObject(StringBuilder w, bool isJsonb, string iterVar, SqlWriter writeElement, IReadOnlyList<string> path) =>
        WriteJsonIsObject(w, isJsonb, writeElement, path);

    /// <summary>
    /// Writes <paramref name="function"/><c>(&lt;value&gt;) = '</c><paramref name="objectType"/><c>'</c>,
    /// the value the base itself for an empty path, and otherwise the path read as JSON
    /// (<see cref="WriteJsonPathAccess"/>), in parentheses of its own when
    /// <paramref name="parenthesizeChain"/> and the path has two or more steps (DuckDB).
    /// </summary>
    protected void WriteJsonTypeIs(StringBuilder w, string function, string objectType, SqlWriter writeBase,
        IReadOnlyList<string> path, bool parenthesizeChain = false)
    {
        w.Append(function).Append('(');
        if (path.Count == 0)
        {
            writeBase();
        }
        else
        {
            bool parens = parenthesizeChain && path.Count > 1;
            if (parens) w.Append('(');
            WriteJsonPathAccess(w, writeBase, path, isFinal: false);
            if (parens) w.Append(')');
        }
        w.Append(") = '").Append(objectType).Append('\'');
    }

    /// <summary>Default: false. MySQL and Spark override.</summary>
    public virtual bool JsonListMembershipPropagatesNull => false;

    /// <summary>Default: false. PostgreSQL, BigQuery and Spark override.</summary>
    public virtual bool CoalescesJsonListMembership => false;

    /// <summary>Default: <c>x IS [NOT] DISTINCT FROM v</c>. MySQL, Spark and SQLite override.</summary>
    public virtual void WriteNullSafeComparison(StringBuilder w, bool negate, SqlWriter writeLhs, SqlWriter writeRhs)
    {
        writeLhs();
        w.Append(negate ? " IS DISTINCT FROM " : " IS NOT DISTINCT FROM ");
        writeRhs();
    }

    /// <summary>Default: false. MySQL overrides.</summary>
    public virtual bool ArrayMembershipIsNullSafe => false;

    /// <summary>Default: <see cref="WriteArrayLength"/> of one dimension. Every dialect but BigQuery overrides.</summary>
    public virtual void WriteListLength(StringBuilder w, SqlWriter writeExpr) => WriteArrayLength(w, 1, writeExpr);

    /// <summary>Default: true. BigQuery overrides.</summary>
    public virtual bool ListColumnsMayBeNull => true;

    /// <summary>Default: false. PostgreSQL, MySQL and Spark override.</summary>
    public virtual bool ListMembershipPropagatesNull => false;

    /// <summary>Default: false. MySQL overrides.</summary>
    public virtual bool JsonValueMembershipInJsonLists => false;

    /// <summary>Default: false. MySQL overrides.</summary>
    public virtual bool CompareAnyOfSubquery => false;

    /// <summary>Default: a JSON access needs no parentheses of its own. DuckDB overrides.</summary>
    public virtual bool JsonAccessNeedsParentheses => false;

    /// <summary>Default: false. PostgreSQL overrides.</summary>
    public virtual bool JsonAccessNeedsParenthesesAfterConcat => false;

    /// <summary>Default LIKE pattern concatenation: <c>lhs || rhs</c>. MySQL overrides.</summary>
    public virtual void WriteLikePatternConcat(StringBuilder w, SqlWriter writeLhs, SqlWriter writeRhs)
    {
        writeLhs();
        w.Append(" || ");
        writeRhs();
    }

    /// <summary>Default string position: <c>POSITION(needle IN haystack)</c>. SQLite and BigQuery override.</summary>
    public virtual void WriteStringPosition(StringBuilder w, SqlWriter writeNeedle, SqlWriter writeHaystack)
    {
        w.Append("POSITION(");
        writeNeedle();
        w.Append(" IN ");
        writeHaystack();
        w.Append(')');
    }

    /// <summary>Default string reverse: <c>REVERSE(x)</c>. SQLite overrides (throws).</summary>
    public virtual void WriteReverse(StringBuilder w, SqlWriter writeExpr)
    {
        w.Append("REVERSE(");
        writeExpr();
        w.Append(')');
    }

    /// <summary>
    /// Default SUBSTRING start or length: the expression as it is, in parentheses when
    /// <paramref name="grouped"/>. PostgreSQL overrides.
    /// </summary>
    public virtual void WriteSubstringIntArg(StringBuilder w, SqlWriter writeExpr, bool grouped)
    {
        if (grouped)
        {
            w.Append('(');
        }
        writeExpr();
        if (grouped)
        {
            w.Append(')');
        }
    }

    /// <summary>Default comprehension element: the iteration variable itself. MySQL and SQLite override.</summary>
    public virtual void WriteComprehensionElement(StringBuilder w, string iterVar)
    {
        w.Append(iterVar);
    }

    /// <inheritdoc cref="IDialect.WriteJsonElementText"/>
    public virtual void WriteJsonElementText(StringBuilder w, bool isJsonb, string iterVar) => WriteComprehensionElement(w, iterVar);

    /// <inheritdoc cref="IDialect.WriteDerivedTableElement"/>
    public virtual void WriteDerivedTableElement(StringBuilder w, string iterVar) => WriteComprehensionElement(w, iterVar);

    /// <inheritdoc cref="IDialect.WriteDerivedTableElement(StringBuilder, string, bool)"/>
    public virtual void WriteDerivedTableElement(StringBuilder w, string iterVar, bool privateColumn) => WriteDerivedTableElement(w, iterVar);

    private ConversionException ElementIndexUnsupported() => ConversionException.Of(ErrorMessages.UnsupportedDialectFeature,
        "an index into a loop element of a JSON list compared with a value is not supported by the " + Name.Value() + " dialect");

    /// <inheritdoc cref="IDialect.WriteJsonElementIsArray"/>
    public virtual void WriteJsonElementIsArray(StringBuilder w, bool isJsonb, string iterVar) => throw ElementIndexUnsupported();

    /// <inheritdoc cref="IDialect.WriteJsonElementIndexIsType"/>
    public virtual void WriteJsonElementIndexIsType(StringBuilder w, bool isJsonb, string iterVar, long index, JsonElementKind? kind) =>
        throw ElementIndexUnsupported();

    /// <inheritdoc cref="IDialect.WriteJsonElementIndexAs"/>
    public virtual void WriteJsonElementIndexAs(StringBuilder w, bool isJsonb, string iterVar, long index, JsonElementKind kind) =>
        throw ElementIndexUnsupported();

    /// <inheritdoc cref="IDialect.JsonListMembershipOfNullIsTrueForNull"/>
    public virtual bool JsonListMembershipOfNullIsTrueForNull => false;

    /// <inheritdoc cref="IDialect.WriteDerivedTableColumn"/>
    public virtual void WriteDerivedTableColumn(StringBuilder w, bool privateColumn) => w.Append("value");

    /// <inheritdoc cref="IDialect.LoopSourceArgumentsReadOwnColumns"/>
    public virtual bool LoopSourceArgumentsReadOwnColumns => false;

    /// <inheritdoc cref="IDialect.SupportsJsonElementComparison"/>
    public virtual bool SupportsJsonElementComparison => true;

    /// <inheritdoc cref="IDialect.WriteJsonElementIndexGuarded"/>
    public virtual void WriteJsonElementIndexGuarded(StringBuilder w, bool isJsonb, string iterVar, SqlWriter writeElement,
        IReadOnlyList<string> path, SqlWriter read) => WriteJsonIndexGuarded(w, isJsonb, writeElement, path, read);

    /// <inheritdoc cref="IDialect.WriteJsonElementIsType"/>
    public virtual void WriteJsonElementIsType(StringBuilder w, bool isJsonb, string iterVar, JsonElementKind kind) =>
        throw ConversionException.Of(ErrorMessages.UnsupportedDialectFeature,
            "a loop element compared with a value is not supported by the " + Name.Value() + " dialect");

    /// <inheritdoc cref="IDialect.WriteJsonElementAs"/>
    public virtual void WriteJsonElementAs(StringBuilder w, bool isJsonb, string iterVar, JsonElementKind kind) =>
        throw ConversionException.Of(ErrorMessages.UnsupportedDialectFeature,
            "a loop element compared with a value is not supported by the " + Name.Value() + " dialect");

    /// <inheritdoc cref="IDialect.WriteJsonElementBoolLiteralComparison"/>
    public virtual bool WriteJsonElementBoolLiteralComparison(StringBuilder w, bool isJsonb, string iterVar, bool literal, bool equals) => false;

    /// <inheritdoc cref="IDialect.WriteJsonElementNullTest"/>
    public virtual void WriteJsonElementNullTest(StringBuilder w, bool isJsonb, string iterVar, bool negated) =>
        throw ConversionException.Of(ErrorMessages.UnsupportedDialectFeature,
            "a loop element compared with a value is not supported by the " + Name.Value() + " dialect");


    /// <summary>Default: false. MySQL overrides.</summary>
    public virtual bool ComprehensionOverListComprehensionNeedsDerivedTable => false;

    /// <summary>Default <see cref="IDialect.WriteListIndexConst"/>. MySQL overrides.</summary>
    public virtual void WriteStringListIndexConst(StringBuilder w, SqlWriter writeArray, long index, bool column) =>
        WriteListIndexConst(w, writeArray, index);

    /// <summary>Default <see cref="IDialect.WriteListIndex"/>. MySQL overrides.</summary>
    public virtual void WriteStringListIndex(StringBuilder w, SqlWriter writeArray, SqlWriter writeIndex) =>
        WriteListIndex(w, writeArray, writeIndex);

    /// <summary>Default <see cref="IDialect.WriteArrayLiteralOpen"/> and <see cref="IDialect.WriteArrayLiteralClose"/>. PostgreSQL overrides.</summary>
    public virtual void WriteUntypedEmptyArray(StringBuilder w)
    {
        WriteArrayLiteralOpen(w);
        WriteArrayLiteralClose(w);
    }

    /// <summary>Default false. PostgreSQL overrides.</summary>
    public virtual bool JsonArrayElementsAliasNamesRowOnly => false;

    /// <summary>
    /// Default comprehension source over a JSON array: <see cref="IDialect.WriteJsonArrayElements"/>
    /// with text or JSON elements, then <c>AS iterVar</c>. MySQL and DuckDB override.
    /// </summary>
    public virtual void WriteJsonArrayComprehensionSource(
        StringBuilder w, bool isJsonb, bool asText, SqlWriter writeJson, SqlWriter writeText, string iterVar)
    {
        WriteJsonArrayElements(w, isJsonb, asText, writeJson);
        w.Append(" AS ").Append(iterVar);
    }

    /// <summary>
    /// Default path access: <see cref="IDialect.WriteJsonFieldAccess"/> once per key, every step
    /// but the last as JSON. MySQL overrides.
    /// </summary>
    public virtual void WriteJsonPathAccess(StringBuilder w, SqlWriter writeBase, IReadOnlyList<string> path, bool isFinal)
    {
        if (path.Count == 0)
        {
            throw new ArgumentException("A JSON path needs at least one key.", nameof(path));
        }
        WriteJsonPathStep(w, writeBase, path, path.Count, isFinal);
    }

    private void WriteJsonPathStep(StringBuilder w, SqlWriter writeBase, IReadOnlyList<string> path, int length, bool isFinal)
    {
        SqlWriter below = length == 1 ? writeBase : () => WriteJsonPathStep(w, writeBase, path, length - 1, false);
        string step = path[length - 1];
        if (IsJsonIndexStep(step))
        {
            WriteJsonIndexStep(w, below, step, isFinal);
            return;
        }
        WriteJsonFieldAccess(w, below, step, isFinal);
    }

    /// <summary>Default: the presence test ignores whether the value is jsonb. PostgreSQL overrides.</summary>
    public virtual void WriteJsonExtractPath(StringBuilder w, bool isJsonb, IReadOnlyList<string> pathSegments, SqlWriter writeRoot) =>
        WriteJsonExtractPath(w, pathSegments, writeRoot);

    /// <summary>Default string concat using the SQL <c>||</c> operator. MySQL (CONCAT) and Spark (concat) override.</summary>
    public virtual void WriteStringConcat(StringBuilder w, SqlWriter writeLhs, SqlWriter writeRhs)
    {
        writeLhs();
        w.Append(" || ");
        writeRhs();
    }

    /// <summary>A microsecond. SQLite overrides.</summary>
    public virtual long DurationResolutionNanos => 1_000L;

    /// <summary>True. MySQL, SQLite and OpenSearch override.</summary>
    public virtual bool HasIntervalValues => true;

    /// <summary>Default duration literal: <c>INTERVAL &lt;value&gt; &lt;unit&gt;</c>. PostgreSQL and SQLite override.</summary>
    public virtual void WriteDuration(StringBuilder w, long value, string unit)
    {
        w.Append("INTERVAL ").Append(value).Append(' ').Append(unit);
    }

    /// <summary>
    /// Default interval expression: <c>INTERVAL &lt;value&gt; &lt;unit&gt;</c> with the value as
    /// it is written, <c>INTERVAL -2 DAY</c>, <c>INTERVAL age - 19 DAY</c>, <c>INTERVAL ? DAY</c>:
    /// MySQL and OpenSearch read the whole expression as the quantity, and BigQuery's grammar is
    /// <c>INTERVAL int64_expression datetime_part</c> (conformance SPEC.md, "Intervals").
    /// PostgreSQL, SQLite, DuckDB and Spark override.
    /// </summary>
    public virtual void WriteInterval(StringBuilder w, SqlWriter writeValue, string unit)
    {
        w.Append("INTERVAL ");
        writeValue();
        w.Append(' ').Append(unit);
    }

    /// <summary>Reports whether <paramref name="s"/> is an optionally signed run of ASCII digits.</summary>
    protected static bool IsIntegerLiteral(string s)
    {
        int i = s.StartsWith('-') ? 1 : 0;
        if (i == s.Length)
        {
            return false;
        }
        for (; i < s.Length; i++)
        {
            if (s[i] < '0' || s[i] > '9')
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>True when what is written from <paramref name="start"/> on is one or more ASCII digits.</summary>
    protected static bool IsUnsignedInteger(StringBuilder w, int start)
    {
        if (w.Length == start) return false;
        for (int i = start; i < w.Length; i++)
        {
            if (!char.IsAsciiDigit(w[i])) return false;
        }
        return true;
    }

    /// <summary>
    /// Default forms of the SQL date and time functions, which PostgreSQL and DuckDB use:
    /// <c>DATE(s)</c>, <c>make_date(y, m, d)</c>, <c>CAST(s AS TIME)</c>,
    /// <c>CAST(s AS TIMESTAMP)</c>, <c>(d + t)</c>, <c>CURRENT_DATE</c>,
    /// <c>(CURRENT_TIMESTAMP AT TIME ZONE z)</c> and <c>(x AT TIME ZONE z)</c>.
    /// </summary>
    public virtual void WriteSqlDateTimeFunction(StringBuilder w, SqlDateTimeFunction function, IReadOnlyList<SqlWriter> args)
    {
        switch (function)
        {
            case SqlDateTimeFunction.Date:
                WriteCall(w, "DATE", args);
                break;
            case SqlDateTimeFunction.DateFromParts:
                WriteCall(w, "make_date", args);
                break;
            case SqlDateTimeFunction.Time:
                WriteCast(w, args[0], "TIME");
                break;
            case SqlDateTimeFunction.DateTime:
                WriteCast(w, args[0], "TIMESTAMP");
                break;
            case SqlDateTimeFunction.DateTimeFromDateAndTime:
                w.Append('(');
                args[0]();
                w.Append(" + ");
                args[1]();
                w.Append(')');
                break;
            case SqlDateTimeFunction.CurrentDate:
                w.Append("CURRENT_DATE");
                break;
            case SqlDateTimeFunction.CurrentDateTime:
                w.Append("(CURRENT_TIMESTAMP AT TIME ZONE ");
                args[0]();
                w.Append(')');
                break;
            case SqlDateTimeFunction.TimestampFromDateTime:
                w.Append('(');
                args[0]();
                w.Append(" AT TIME ZONE ");
                args[1]();
                w.Append(')');
                break;
            default:
                throw UnsupportedDateTimeFunction(function);
        }
    }

    /// <summary>Writes <c>name(a, b, ...)</c>.</summary>
    protected static void WriteCall(StringBuilder w, string name, IReadOnlyList<SqlWriter> args)
    {
        w.Append(name).Append('(');
        for (int i = 0; i < args.Count; i++)
        {
            if (i > 0) w.Append(", ");
            args[i]();
        }
        w.Append(')');
    }

    /// <summary>Writes <c>CAST(x AS type)</c>.</summary>
    protected static void WriteCast(StringBuilder w, SqlWriter writeValue, string type)
    {
        w.Append("CAST(");
        writeValue();
        w.Append(" AS ").Append(type).Append(')');
    }

    /// <summary>The error for a SQL date and time function the dialect has no form for.</summary>
    protected ConversionException UnsupportedDateTimeFunction(SqlDateTimeFunction function) =>
        ConversionException.Of(ErrorMessages.UnsupportedDialectFeature,
            $"{function} of the SQL date and time types is not supported by dialect {Name}");

    /// <summary>Default: the infix operator. OpenSearch and SQLite override.</summary>
    public virtual bool DateIntervalArithmeticIsInfix => true;

    /// <summary>Default: false, the timestamps are compared as they are written. SQLite overrides.</summary>
    public virtual bool ComparesTimestampOperands => false;

    /// <summary>Default: throws; used only where <see cref="ComparesTimestampOperands"/> is true.</summary>
    public virtual void WriteTimestampComparisonOperand(StringBuilder w, TimestampOperand operand) =>
        throw new NotSupportedException(GetType().Name + " compares timestamps as they are written");

    /// <summary>Default: <see cref="DateIntervalArithmeticIsInfix"/>. BigQuery overrides.</summary>
    public virtual bool TimeIntervalArithmeticIsInfix => DateIntervalArithmeticIsInfix;

    /// <summary>Default: <c>x op i</c>. Used only where <see cref="DateIntervalArithmeticIsInfix"/> is false.</summary>
    public virtual void WriteDateIntervalArithmetic(StringBuilder w, string op, string dateType, SqlWriter writeDate, SqlWriter writeInterval)
    {
        writeDate();
        w.Append(' ').Append(op).Append(' ');
        writeInterval();
    }

    /// <summary>Default timestamp arithmetic: <c>&lt;ts&gt; &lt;op&gt; &lt;dur&gt;</c>. BigQuery and SQLite override.</summary>
    public virtual void WriteTimestampArithmetic(StringBuilder w, string op, SqlWriter writeTs, SqlWriter writeDur)
    {
        writeTs();
        w.Append(' ').Append(op).Append(' ');
        writeDur();
    }

    /// <summary>Default: <see cref="WriteTimestampArithmetic"/>. BigQuery and MySQL override.</summary>
    public virtual void WriteTimestampMoveByValue(StringBuilder w, string op, SqlWriter writeTs, SqlWriter writeDur) =>
        WriteTimestampArithmetic(w, op, writeTs, writeDur);

    /// <summary>Default struct close: <c>)</c>. Shared by all dialects.</summary>
    public virtual void WriteStructClose(StringBuilder w)
    {
        w.Append(')');
    }

    /// <summary>
    /// Default comprehension source: <c>UNNEST(...) AS iterVar</c>.
    /// Dialects that need different aliasing override this.
    /// </summary>
    public virtual void WriteComprehensionSource(StringBuilder w, SqlWriter writeSource, string iterVar)
    {
        WriteUnnest(w, writeSource);
        w.Append(" AS ").Append(iterVar);
    }

    /// <summary>Default existential wrapper: <c>EXISTS (SELECT 1 FROM &lt;body&gt;)</c>.</summary>
    public virtual void WriteComprehensionExists(StringBuilder w, SqlWriter writeBody)
    {
        w.Append("EXISTS (SELECT 1 FROM ");
        writeBody();
        w.Append(')');
    }

    /// <summary>Default negated existential wrapper: <c>NOT EXISTS (SELECT 1 FROM &lt;body&gt;)</c>.</summary>
    public virtual void WriteComprehensionNotExists(StringBuilder w, SqlWriter writeBody)
    {
        w.Append("NOT EXISTS (SELECT 1 FROM ");
        writeBody();
        w.Append(')');
    }

    /// <summary>Default <c>CAST(v AS NUMERIC)</c>. MySQL, DuckDB, Spark, SQLite and OpenSearch override.</summary>
    public virtual void WriteJsonUint(StringBuilder w, SqlWriter writeValue)
    {
        w.Append("CAST(");
        writeValue();
        w.Append(" AS NUMERIC)");
    }

    /// <summary>Default <see cref="IntDivisionOperator"/>. PostgreSQL overrides.</summary>
    public virtual string? JsonUintDivisionOperator => IntDivisionOperator;

    /// <summary>Default true. Spark overrides.</summary>
    public virtual bool SupportsJsonUintDivision => true;

    /// <summary>Default: the digits. BigQuery overrides.</summary>
    public virtual void WriteUintLiteral(StringBuilder w, ulong value) =>
        w.Append(value.ToString(System.Globalization.CultureInfo.InvariantCulture));

    /// <summary>Default false. PostgreSQL overrides.</summary>
    public virtual bool ConcatenationTakesNullAsEmpty => false;

    /// <summary>Default false. MySQL and DuckDB override.</summary>
    public virtual bool GuardsConcatenationAggregates => false;

    /// <summary>Default false. MySQL overrides.</summary>
    public virtual bool ListConcatIsFunction => false;

    /// <summary>Default true. MySQL and Spark override.</summary>
    public virtual bool JsonColumnMembershipNeedsGuard => true;

    /// <summary>Default true. BigQuery overrides.</summary>
    public virtual bool SupportsListsOfLists => true;

    /// <summary>Default <see cref="WriteListLength"/>. PostgreSQL overrides.</summary>
    public virtual void WriteNestedListLength(StringBuilder w, SqlWriter writeExpr) => WriteListLength(w, writeExpr);

    /// <summary>Default <c>TRUNC(EXTRACT(EPOCH FROM d) / n)</c> (PostgreSQL). DuckDB, BigQuery and Spark override.</summary>
    public virtual void WriteDurationTotal(StringBuilder w, string part, SqlWriter writeDuration, bool compound)
    {
        w.Append("TRUNC(EXTRACT(EPOCH FROM ");
        writeDuration();
        w.Append(')');
        switch (part)
        {
            case "HOUR": w.Append(" / 3600"); break;
            case "MINUTE": w.Append(" / 60"); break;
            case "MILLISECOND": w.Append(" * 1000"); break;
        }
        w.Append(')');
    }

    /// <summary>Default false. Spark overrides.</summary>
    public virtual bool DurationTotalHasTopLevelOperator => false;

    /// <summary>Default false. BigQuery and Spark override.</summary>
    public virtual bool DurationTotalIsInteger => false;

    /// <summary>The number of microseconds in a duration accessor's unit, for the forms that divide microseconds.</summary>
    protected static long DurationPartMicros(string part) => part switch
    {
        "HOUR" => 3_600_000_000L,
        "MINUTE" => 60_000_000L,
        "SECOND" => 1_000_000L,
        _ => 1_000L,
    };

    /// <summary>Default <c>doc-&gt;'labels'-&gt;&gt;0</c>. MySQL, SQLite, BigQuery, Spark and OpenSearch override; the converter parenthesizes it as any JSON access of two or more steps (DuckDB).</summary>
    public virtual void WriteJsonListIndex(StringBuilder w, SqlWriter writeBase, IReadOnlyList<string> path, long index)
    {
        if (path.Count == 0)
        {
            writeBase();
        }
        else
        {
            WriteJsonPathAccess(w, writeBase, path, isFinal: false);
        }
        w.Append("->>").Append(index.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }
}
