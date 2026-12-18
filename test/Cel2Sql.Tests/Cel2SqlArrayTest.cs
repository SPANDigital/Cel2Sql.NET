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
        // list_index_literal: array indexing only for PG/DuckDB/BQ
        yield return Case("list_index_literal", "[1, 2, 3][0] == 1", TestDialects.PostgreSql, "(ARRAY[1, 2, 3])[1] = 1");
        yield return Case("list_index_literal", "[1, 2, 3][0] == 1", TestDialects.DuckDb, "[1, 2, 3][1] = 1");
        yield return Case("list_index_literal", "[1, 2, 3][0] == 1", TestDialects.BigQuery, "[1, 2, 3][OFFSET(0)] = 1");

        // size_list: array size only for PG/DuckDB/BQ
        yield return Case("size_list", "size(string_list)", TestDialects.PostgreSql, "COALESCE(ARRAY_LENGTH(string_list, 1), 0)");
        yield return Case("size_list", "size(string_list)", TestDialects.DuckDb, "COALESCE(array_length(string_list), 0)");
        yield return Case("size_list", "size(string_list)", TestDialects.BigQuery, "COALESCE(ARRAY_LENGTH(string_list), 0)");

        // in_list: all 5 dialects with different containment syntax
        yield return Case("in_list", "name in [\"a\", \"b\", \"c\"]", TestDialects.PostgreSql, "name = ANY(ARRAY['a', 'b', 'c'])");
        yield return Case("in_list", "name in [\"a\", \"b\", \"c\"]", TestDialects.MySql, "JSON_OVERLAPS(JSON_ARRAY(name), JSON_ARRAY('a', 'b', 'c'))");
        yield return Case("in_list", "name in [\"a\", \"b\", \"c\"]", TestDialects.Sqlite, "name IN (SELECT value FROM json_each(json_array('a', 'b', 'c')))");
        yield return Case("in_list", "name in [\"a\", \"b\", \"c\"]", TestDialects.DuckDb, "name = ANY(['a', 'b', 'c'])");
        yield return Case("in_list", "name in [\"a\", \"b\", \"c\"]", TestDialects.BigQuery, "name IN UNNEST(['a', 'b', 'c'])");

        // size_list_var_method: array size via .size() method
        yield return Case("size_list_var_method", "string_list.size()", TestDialects.PostgreSql, "COALESCE(ARRAY_LENGTH(string_list, 1), 0)");
        yield return Case("size_list_var_method", "string_list.size()", TestDialects.DuckDb, "COALESCE(array_length(string_list), 0)");
        yield return Case("size_list_var_method", "string_list.size()", TestDialects.BigQuery, "COALESCE(ARRAY_LENGTH(string_list), 0)");
    }

    private static object[] Case(string name, string cel, string dialectName, string sql) =>
        new object[] { name, cel, dialectName, sql };

    public static IEnumerable<object[]> ListConcatCases()
    {
        // MySQL lists are JSON arrays, and || is a logical OR there: lists are joined with
        // JSON_MERGE_PRESERVE. The other dialects join arrays with ||.
        yield return Case("concat_literals_in", "1 in [1] + [2, 3]", TestDialects.MySql,
            "JSON_OVERLAPS(JSON_ARRAY(1), JSON_MERGE_PRESERVE(JSON_ARRAY(1), JSON_ARRAY(2, 3)))");
        yield return Case("concat_literals_in", "1 in [1] + [2, 3]", TestDialects.PostgreSql, "1 = ANY(ARRAY[1] || ARRAY[2, 3])");
        yield return Case("concat_literals_in", "1 in [1] + [2, 3]", TestDialects.DuckDb, "1 = ANY([1] || [2, 3])");
        yield return Case("concat_literals_in", "1 in [1] + [2, 3]", TestDialects.BigQuery, "1 IN UNNEST([1] || [2, 3])");
        yield return Case("concat_literals_in", "1 in [1] + [2, 3]", TestDialects.Spark, "array_contains(array(1) || array(2, 3), 1)");
        yield return Case("concat_columns_in", "\"unique\" in tags + string_list", TestDialects.MySql,
            "JSON_OVERLAPS(JSON_ARRAY('unique'), JSON_MERGE_PRESERVE(tags, string_list))");
        yield return Case("concat_columns_in", "\"unique\" in tags + string_list", TestDialects.PostgreSql,
            "'unique' = ANY(tags || string_list)");
        yield return Case("concat_three", "\"unique\" in tags + string_list + tags", TestDialects.MySql,
            "JSON_OVERLAPS(JSON_ARRAY('unique'), JSON_MERGE_PRESERVE(JSON_MERGE_PRESERVE(tags, string_list), tags))");
        yield return Case("concat_size", "size(tags + string_list) == 2", TestDialects.MySql,
            "COALESCE(JSON_LENGTH(JSON_MERGE_PRESERVE(tags, string_list)), 0) = 2");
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
            "string_list[-1] == \"a\"",
            "int_list[-2] == 1",
            "[1, 2, 3][-1] == 3",
            "string_list[9223372036854775807] == \"a\"",
            "[1, 2, 3][9223372036854775807] == 3",
        };
        foreach (string dialect in TestDialects.Available)
            foreach (string cel in expressions)
                yield return new object[] { cel, dialect };
    }

    /// <summary>
    /// CEL fails on a negative index, and no list reaches index long.MaxValue (on the 1-based
    /// dialects adding 1 to it wrapped to long.MinValue). A constant index of either kind is
    /// rejected on every dialect, by both conversions.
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

    [Fact]
    public void NegativeConstantIndex_IsRejectedOnJsonColumns()
    {
        var ast = CelTestEnv.Compile("page.items[-1] == \"a\"");
        var convert = () => Cel2SqlConverter.Convert(ast,
            o => o.WithDialect(TestDialects.Get(TestDialects.PostgreSql)).WithJsonVariables("page"));
        convert.Should().Throw<Cel2Sql.Errors.ConversionException>();
    }

    [Theory]
    [InlineData(TestDialects.PostgreSql, "(string_list)[1] = 'a'")]
    [InlineData(TestDialects.DuckDb, "string_list[1] = 'a'")]
    [InlineData(TestDialects.BigQuery, "string_list[OFFSET(0)] = 'a'")]
    [InlineData(TestDialects.Spark, "string_list[0] = 'a'")]
    public void ConstantIndexZero_IsStillConverted(string dialectName, string expectedSql)
    {
        var ast = CelTestEnv.Compile("string_list[0] == \"a\"");
        Cel2SqlConverter.Convert(ast, o => o.WithDialect(TestDialects.Get(dialectName)))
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
}
