using AwesomeAssertions;
using Xunit;

namespace Cel2Sql.Tests;

/// <summary>
/// Array/list tests covering list indexing, size, and the IN operator across
/// supported dialects. MySQL/SQLite are skipped for array indexing and size
/// (no native array support). IN-list is tested across all 5 dialects.
/// Mirrors Cel2SqlArrayTest.java.
/// </summary>
public class Cel2SqlArrayTest
{
    public static IEnumerable<object[]> ArrayCases()
    {
        // list_index_literal, in_list, and size(string_list) on PostgreSQL and DuckDB are asserted by
        // the conformance suite (arrays/list_index_literal, basic/in_list, arrays/size_list).

        // size_list: on BigQuery ARRAY_LENGTH without COALESCE, as the suite expects.
        yield return Case("size_list", "size(string_list)", TestDialects.BigQuery, "ARRAY_LENGTH(string_list)");

        // size_list_var_method: array size via .size() method; NULL for a NULL list column, with
        // no COALESCE (conformance SPEC.md, "NULL list columns")
        yield return Case("size_list_var_method", "string_list.size()", TestDialects.PostgreSql, "CARDINALITY(string_list)");
        yield return Case("size_list_var_method", "string_list.size()", TestDialects.DuckDb, "array_length(string_list)");
        yield return Case("size_list_var_method", "string_list.size()", TestDialects.BigQuery, "ARRAY_LENGTH(string_list)");
        yield return Case("size_list_var_method", "string_list.size()", TestDialects.Spark, "array_size(string_list)");
    }

    private static object[] Case(string name, string cel, string dialectName, string sql) =>
        new object[] { name, cel, dialectName, sql };

    public static IEnumerable<object[]> ListConcatCases()
    {
        // MySQL lists are JSON arrays, and || is a logical OR there: lists are joined with
        // JSON_MERGE_PRESERVE. The other dialects join arrays with ||.
        // Two lists, and literal lists, in a membership test are asserted by the conformance suite
        // (operators/list_concat_in, operators/list_concat_columns_in).
        yield return Case("concat_three", "\"unique\" in tags + string_list + tags", TestDialects.MySql,
            "JSON_OVERLAPS(JSON_ARRAY('unique'), JSON_MERGE_PRESERVE(JSON_MERGE_PRESERVE(tags, string_list), tags))");
        yield return Case("concat_size", "size(tags + string_list) == 2", TestDialects.MySql,
            "JSON_LENGTH(JSON_MERGE_PRESERVE(tags, string_list)) = 2");
    }

    [Theory]
    [MemberData(nameof(ListConcatCases))]
    public void ListConcat(string name, string celExpr, string dialectName, string expectedSql)
    {
        var ast = CelTestEnv.Compile(celExpr);
        var sql = Cel2SqlConverter.Convert(ast, o => o.WithDialect(TestDialects.Get(dialectName)));
        sql.Should().Be(expectedSql, "{0}: CEL '{1}' [{2}]", name, celExpr, dialectName);
    }

    public static IEnumerable<object[]> OutOfRangeIndexCases()
    {
        string[] expressions =
        {
            "[1, 2, 3][-1] == 3",
            "[1, 2, 3][9223372036854775807] == 3",
        };
        foreach (string dialect in TestDialects.Available)
            foreach (string cel in expressions)
                yield return new object[] { cel, dialect };
    }

    /// <summary>
    /// CEL fails on a negative index, and no list reaches index long.MaxValue (on the 1-based
    /// dialects adding 1 to it wrapped to long.MinValue). A constant index of either kind into a
    /// list literal is rejected on every dialect, by both conversions; into a list column it
    /// reads nothing (<see cref="ConstantIndexOutOfRange_ReadsNothingOnListColumns"/>).
    /// </summary>
    [Theory]
    [MemberData(nameof(OutOfRangeIndexCases))]
    public void ConstantIndexOutOfRange_IsRejected(string celExpr, string dialectName)
    {
        var ast = CelTestEnv.Compile(celExpr);
        var dialect = TestDialects.Get(dialectName);

        var convert = () => Cel2SqlConverter.Convert(ast, o => o.WithDialect(dialect));
        convert.Should().Throw<Cel2Sql.Errors.ConversionException>()
            .Which.UserMessage.Should().Be(Cel2Sql.Errors.ErrorMessages.InvalidArguments);

        var parameterized = () => Cel2SqlConverter.ConvertParameterized(ast, o => o.WithDialect(dialect));
        parameterized.Should().Throw<Cel2Sql.Errors.ConversionException>();
    }

    public static IEnumerable<object[]> OutOfRangeColumnIndexCases()
    {
        (string Cel, string Sql)[] expressions =
        {
            ("string_list[-1] == \"a\"", "NULL = 'a'"),
            ("int_list[-2] == 1", "NULL = 1"),
            ("string_list[9223372036854775807] == \"a\"", "NULL = 'a'"),
            ("string_list[2147483648] == \"a\"", "NULL = 'a'"),
            ("!(string_list[-1] == \"a\")", "NOT (NULL = 'a')"),
        };
        // TestDialects.Available has no OpenSearch, which has no list index.
        foreach (string dialect in TestDialects.Available)
        {
            foreach (var (cel, sql) in expressions)
                yield return new object[] { cel, dialect, sql };
        }
    }

    /// <summary>
    /// A literal index into a list column that is negative or 2147483648 or more fails in CEL
    /// on every list, and reads nothing: the read is NULL on every dialect but OpenSearch
    /// (conformance SPEC.md, "List indexes that read nothing", suite v0.35.0), where the
    /// library refused it.
    /// </summary>
    [Theory]
    [MemberData(nameof(OutOfRangeColumnIndexCases))]
    public void ConstantIndexOutOfRange_ReadsNothingOnListColumns(string celExpr, string dialectName, string expected)
    {
        var ast = CelTestEnv.Compile(celExpr);
        var dialect = TestDialects.Get(dialectName);
        Cel2SqlConverter.Convert(ast, o => o.WithDialect(dialect)).Should().Be(expected);
        Cel2SqlConverter.ConvertParameterized(ast, o => o.WithDialect(dialect)).Sql.Should().NotContain("[");
    }

    /// <summary>
    /// A negative index into a JSON list reads nothing, as CEL fails on it: the read is NULL
    /// (conformance SPEC.md, "JSON key chains", "List indexes that read nothing", suite v0.34.0).
    /// </summary>
    [Fact]
    public void NegativeConstantIndex_ReadsNothingOnJsonColumns()
    {
        var ast = CelTestEnv.Compile("page.items[-1] == \"a\"");
        Cel2SqlConverter.Convert(ast,
            o => o.WithDialect(TestDialects.Get(TestDialects.PostgreSql)).WithJsonVariables("page"))
            .Should().Be("NULL = 'a'");
    }

    // arrays/list_var_index in the conformance suite covers the other dialects.
    [Theory]
    [InlineData(TestDialects.PostgreSql, "string_list[1] = 'a'")]
    public void ConstantIndexZero_IsStillConverted(string dialectName, string expectedSql)
    {
        var ast = CelTestEnv.Compile("string_list[0] == \"a\"");
        Cel2SqlConverter.Convert(ast, o => o.WithDialect(TestDialects.Get(dialectName)))
            .Should().Be(expectedSql);
    }

    /// <summary>
    /// PostgreSQL subscripts a column reference as it is (arrays/list_var_index) and puts
    /// anything else in parentheses, which it needs before a subscript: an array literal
    /// (arrays/list_index_literal), a concatenation, a function call.
    /// </summary>
    [Theory]
    [InlineData("string_list[age] == \"a\"", "string_list[age + 1] = 'a'")]
    [InlineData("[1, 2, 3][0] == 1", "(ARRAY[1, 2, 3])[1] = 1")]
    [InlineData("(string_list + [\"z\"])[0] == \"a\"", "(CASE WHEN string_list IS NOT NULL THEN string_list || ARRAY['z'] END)[1] = 'a'")]
    public void PostgresParenthesizesOnlyWhatIsNotAColumn(string cel, string expectedSql)
    {
        var ast = CelTestEnv.Compile(cel);
        Cel2SqlConverter.Convert(ast, o => o.WithDialect(TestDialects.Get(TestDialects.PostgreSql)))
            .Should().Be(expectedSql);
    }

    [Theory]
    [MemberData(nameof(ArrayCases))]
    public void Array(string name, string celExpr, string dialectName, string expectedSql)
    {
        var ast = CelTestEnv.Compile(celExpr);
        var sql = Cel2SqlConverter.Convert(ast, o => o.WithDialect(TestDialects.Get(dialectName)));
        sql.Should().Be(expectedSql, "{0}: CEL '{1}' [{2}]", name, celExpr, dialectName);
    }

    /// <summary>An operator expression that is indexed is parenthesized on every dialect.</summary>
    [Theory]
    [InlineData(TestDialects.DuckDb, "(string_list || ['z'])[1] = 'a'")]
    [InlineData(TestDialects.BigQuery, "(string_list || ['z'])[SAFE_OFFSET(0)] = 'a'")]
    [InlineData(TestDialects.Spark, "get((string_list || array('z')), 0) = 'a'")]
    public void IndexedOperatorExpressionIsParenthesized(string dialectName, string expectedSql)
    {
        var ast = CelTestEnv.Compile("(string_list + [\"z\"])[0] == \"a\"");
        Cel2SqlConverter.Convert(ast, o => o.WithDialect(TestDialects.Get(dialectName)))
            .Should().Be(expectedSql);
    }
}
