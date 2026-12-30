using System.Text;
using Cel2Sql.Dialects;
using Cel2Sql.Dialects.Spark;
using Cel2Sql.Errors;
using AwesomeAssertions;
using Xunit;

namespace Cel2Sql.Tests;

/// <summary>
/// Apache Spark SQL dialect tests. Test cases covered: RLIKE for regex,
/// <c>array_contains</c> for membership, <c>size</c> + <c>COALESCE</c> for length,
/// the <c>dayofweek - 1</c> adjustment for <c>getDayOfWeek</c>, and comprehensions as the
/// higher-order functions <c>exists</c>, <c>forall</c>, <c>filter</c> and <c>transform</c>.
/// Mirrors Cel2SqlSparkTest.java.
/// </summary>
public class Cel2SqlSparkTest
{
    private static IDialect Spark => TestDialects.Get(TestDialects.Spark);

    // The Spark forms the conformance suite asserts with the same CEL (active == true,
    // null_var == null, name.startsWith("a"), [1, 2, 3][0] == 1, size(string_list) and
    // name in ["a", "b", "c"]) are not repeated here.
    public static IEnumerable<object[]> SparkBasicTests()
    {
        // Comparisons + boolean/null inlining behave the same as other dialects.
        yield return new object[] { "string_eq", "name == \"Alice\"", "name = 'Alice'" };
        yield return new object[] { "int_gt", "age > 21", "age > 21" };
        yield return new object[] { "and_logic", "age > 18 && active", "age > 18 AND active" };
        yield return new object[] { "or_logic", "name == \"a\" || name == \"b\"", "name = 'a' OR name = 'b'" };

        // String functions: concat() / RLIKE / LOCATE / LIKE.
        yield return new object[] { "concat", "name + \"_x\"", "concat(name, '_x')" };
        yield return new object[] { "contains", "name.contains(\"li\")", "LOCATE('li', name) > 0" };
        yield return new object[] { "ends_with", "name.endsWith(\"e\")", "name LIKE '%e' ESCAPE '\\\\'" };
        yield return new object[] { "regex_match", "name.matches(\"^a.*z$\")", "name RLIKE '^a.*z$'" };

        // Arrays: array literal / array_contains / COALESCE(size).
        yield return new object[] { "array_membership", "\"x\" in tags", "array_contains(tags, 'x')" };
        yield return new object[] { "array_size_method", "string_list.size()", "array_size(string_list)" };

        // Timestamps: EXTRACT(... FROM ts), with the dayofweek -1 adjustment.
        yield return new object[] { "year", "created_at.getFullYear()", "EXTRACT(YEAR FROM created_at)" };
        yield return new object[] { "hour", "created_at.getHours()", "EXTRACT(HOUR FROM created_at)" };
        yield return new object[] { "day_of_week", "created_at.getDayOfWeek()", "(dayofweek(created_at) - 1)" };
    }

    [Theory]
    [MemberData(nameof(SparkBasicTests))]
    public void TestSparkBasic(string name, string celExpr, string expectedSql)
    {
        var ast = CelTestEnv.Compile(celExpr);
        var sql = Cel2SqlConverter.Convert(ast, o => o.WithDialect(Spark));
        sql.Should().Be(expectedSql, "{0}: CEL '{1}'", name, celExpr);
    }

    [Fact]
    public void ParameterizedUsesPositionalQuestionMark()
    {
        var ast = CelTestEnv.Compile("name == \"Alice\" && age > 21");
        var res = Cel2SqlConverter.ConvertParameterized(ast, o => o.WithDialect(Spark));
        res.Sql.Should().Be("name = ? AND age > ?");
        res.Parameters.Should().Equal(new object?[] { "Alice", 21L });
    }

    [Fact]
    public void AnalyzeQueryReturnsEmptyRecommendations()
    {
        // Spark indexing is storage-layer specific; the dialect intentionally
        // returns no recommendations so callers don't get bogus Postgres advice.
        var ast = CelTestEnv.Compile("name == \"Alice\" && age > 21");
        var res = Cel2SqlConverter.AnalyzeQuery(ast, o => o.WithDialect(Spark));
        res.Sql.Should().Be("name = 'Alice' AND age > 21");
        res.Recommendations.Should().BeEmpty();
    }

    [Fact]
    public void ReservedKeywordRejectedAsFieldName()
    {
        // Spark identifier validation rejects reserved keywords (defense in depth).
        var spark = new SparkDialect();
        ((Action)(() => spark.ValidateFieldName("select"))).Should().Throw<ConversionException>();
        ((Action)(() => spark.ValidateFieldName("not"))).Should().Throw<ConversionException>();
    }

    [Fact]
    public void InvalidIdentifierShapeRejected()
    {
        var spark = new SparkDialect();
        ((Action)(() => spark.ValidateFieldName("1bad"))).Should().Throw<ConversionException>();
        ((Action)(() => spark.ValidateFieldName("name space"))).Should().Throw<ConversionException>();
        ((Action)(() => spark.ValidateFieldName(""))).Should().Throw<ConversionException>();
    }

    [Fact]
    public void MultiDimensionalArrayLengthIsRejected()
    {
        // Spark does not support multi-dim ARRAY_LENGTH; the dialect should
        // throw rather than emit invalid SQL.
        var spark = new SparkDialect();
        var sb = new StringBuilder();
        ((Action)(() => spark.WriteArrayLength(sb, 2, () => sb.Append('x'))))
            .Should().Throw<ConversionException>();
    }

    [Fact]
    public void RegexPassesThroughAndRejectsLookahead()
    {
        var spark = new SparkDialect();
        // Pass-through: Java regex == Spark regex, so the pattern is unchanged.
        var ok = spark.ConvertRegex("^[a-z]+$");
        ok.Pattern.Should().Be("^[a-z]+$");

        // Lookahead is rejected (RE2 doesn't support it; defense in depth).
        ((Action)(() => spark.ConvertRegex("(?=foo)bar"))).Should().Throw<ConversionException>();
    }

    [Fact]
    public void RegexCaseInsensitiveInlineFlagIsHonouredByEngine()
    {
        // The (?i) prefix is left in the pattern; Spark's engine honours it natively,
        // so the dialect reports caseInsensitive=false (no separate ~* operator).
        var spark = new SparkDialect();
        var res = spark.ConvertRegex("(?i)Hello");
        res.Pattern.Should().Be("(?i)Hello");
        res.CaseInsensitive.Should().BeFalse();
    }

    [Fact]
    public void JsonArrayMembershipEmitsArrayContains()
    {
        var spark = new SparkDialect();
        var sb = new StringBuilder();
        spark.WriteJsonArrayMembership(sb, "any", () => sb.Append("elem"), () => sb.Append("arr"));
        sb.ToString().Should().Be("array_contains(from_json(arr, 'ARRAY<STRING>'), elem)");

        var sb2 = new StringBuilder();
        spark.WriteNestedJsonArrayMembership(sb2, () => sb2.Append("elem"), () => sb2.Append("arr"));
        sb2.ToString().Should().Be("array_contains(from_json(arr, 'ARRAY<STRING>'), elem)");
    }

    public static IEnumerable<object[]> SparkInListTests()
    {
        yield return new object[]
        {
            "int_in_literal",
            "age in [1, 2, 3]",
            "array_contains(array(1, 2, 3), age)"
        };
    }

    [Theory]
    [MemberData(nameof(SparkInListTests))]
    public void TestSparkInList(string name, string celExpr, string expectedSql)
    {
        var ast = CelTestEnv.Compile(celExpr);
        var sql = Cel2SqlConverter.Convert(ast, o => o.WithDialect(Spark));
        sql.Should().Be(expectedSql, "{0}: CEL '{1}'", name, celExpr);
    }

    // Comprehensions are higher-order functions of the list (conformance SPEC.md, "Comprehensions
    // on Spark"): a subquery over EXPLODE does not run there. The suite covers each form; these
    // are chains, bound parameters, and the nesting limit.
    public static IEnumerable<object[]> SparkComprehensionTests()
    {
        yield return new object[] { "exists_one_under_or",
            "name == \"a\" || string_list.exists_one(x, x == \"b\")",
            "name = 'a' OR array_size(filter(string_list, x -> x = 'b')) = 1" };
        yield return new object[] { "map_filter_exists",
            "string_list.map(x, x + \"!\").filter(y, y != \"a!\").exists(z, z == name)",
            "exists(filter(transform(string_list, x -> concat(x, '!')), y -> NOT (y <=> 'a!')), z -> z <=> name)" };
        yield return new object[] { "filter_map_all",
            "scores.filter(s, s > 50).map(s, s * 2).all(t, t < age)",
            "forall(transform(aggregate(scores, CAST(array() AS ARRAY<BIGINT>), (__result__, s) -> CASE s > 50 WHEN TRUE THEN concat(__result__, array(s)) WHEN FALSE THEN __result__ END), s -> s * 2), t -> t < age)" };
        yield return new object[] { "negated_all",
            "tags.exists(t, t == name) && !scores.all(s, s > 10)",
            "exists(tags, t -> t <=> name) AND NOT forall(scores, s -> s > 10)" };
        yield return new object[] { "size_of_map",
            "size(scores.map(s, s + 1)) == 3",
            "array_size(transform(scores, s -> s + 1)) = 3" };
    }

    [Theory]
    [MemberData(nameof(SparkComprehensionTests))]
    public void TestSparkComprehension(string name, string celExpr, string expectedSql)
    {
        var ast = CelTestEnv.Compile(celExpr);
        var sql = Cel2SqlConverter.Convert(ast, o => o.WithDialect(Spark));
        sql.Should().Be(expectedSql, "{0}: CEL '{1}'", name, celExpr);
    }

    [Fact]
    public void ComprehensionBindsParametersInOrder()
    {
        var ast = CelTestEnv.Compile("scores.filter(s, s > 50).map(s, s * 2).all(t, t < age)");
        var res = Cel2SqlConverter.ConvertParameterized(ast, o => o.WithDialect(Spark));
        res.Sql.Should().Be("forall(transform(aggregate(scores, CAST(array() AS ARRAY<BIGINT>), (__result__, s) -> CASE s > ? WHEN TRUE THEN concat(__result__, array(s)) WHEN FALSE THEN __result__ END), s -> s * ?), t -> t < age)");
        res.Parameters.Should().Equal(50L, 2L);
    }

    [Fact]
    public void ComprehensionNestingLimit()
    {
        var ast = CelTestEnv.Compile(
            "string_list.exists(a, string_list.exists(b, string_list.exists(c, string_list.exists(d, a == d))))");
        Assert.Throws<ConversionException>(() => Cel2SqlConverter.Convert(ast, o => o.WithDialect(Spark)));
    }
}
