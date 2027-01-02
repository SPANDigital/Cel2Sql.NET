using AwesomeAssertions;
using Cel2Sql.Cel;
using Cel2Sql.Conformance;
using Cel2Sql.Dialects;
using Cel2Sql.Errors;
using Xunit;

namespace Cel2Sql.Tests;

/// <summary>
/// Forms of the conformance suite v0.35.0 rules that the suite's cases do not reach, from the
/// cross-library review: a typed value sought in a dyn JSON list, a value sought that may fail,
/// the column of MySQL's derived table of a map() or filter(), and a native list column named
/// as a column of SQLite's json_each. tree is a dyn JSON variable, age an int column, adult a
/// bool column and string_list a list of strings.
/// </summary>
public class Cel2SqlV035ReviewTest
{
    private static readonly SuiteEnvironment Default = ConformanceSuite.Instance.Environments["default"];

    private static string Convert(string cel, string dialect, bool parameterized = false)
    {
        try
        {
            CelAst ast = ConformanceEnvironments.Build(Default, false).Compile(cel);
            Action<ConvertOptions> options = ConformanceEnvironments.Options(Default, TestDialects.Get(dialect));
            return parameterized
                ? Cel2SqlConverter.ConvertParameterized(ast, options).Sql
                : Cel2SqlConverter.Convert(ast, options);
        }
        catch (ConversionException e)
        {
            return "ERR " + e.Message;
        }
    }

    private static string ConvertIn(CelEnvironment env, string cel, string dialect, Dictionary<string, string>? aliases = null)
    {
        CelAst ast = env.Compile(cel);
        return Cel2SqlConverter.Convert(ast, o =>
        {
            o.WithDialect(TestDialects.Get(dialect));
            if (aliases != null) o.WithColumnAliases(aliases);
        });
    }

    // --- C: a typed value sought in a dyn JSON list matches JSON values of its type ----------

    [Theory]
    [InlineData(TestDialects.PostgreSql,
        "CASE jsonb_typeof(tree->'a') WHEN 'array' THEN tree->'a' @> jsonb_build_array(age) WHEN 'object' THEN FALSE END")]
    [InlineData(TestDialects.MySql,
        "CASE JSON_TYPE(tree->'$.a') WHEN 'ARRAY' THEN JSON_OVERLAPS(JSON_ARRAY(age), tree->'$.a') WHEN 'OBJECT' THEN FALSE END")]
    [InlineData(TestDialects.Sqlite,
        "CASE json_type(tree, '$.a') WHEN 'array' THEN EXISTS (SELECT 1 FROM (SELECT value AS \"$value\", type AS \"$type\" FROM json_each(json_extract(tree, '$.a'))) WHERE \"$type\" IN ('integer', 'real', 'null') AND \"$value\" IS age) WHEN 'object' THEN FALSE END")]
    [InlineData(TestDialects.DuckDb,
        "CASE json_type(tree->'a') WHEN 'ARRAY' THEN EXISTS (SELECT 1 FROM (SELECT value AS \"$value\" FROM json_each(tree->'a')) WHERE CASE WHEN json_type(\"$value\") IN ('BIGINT', 'UBIGINT', 'DOUBLE') THEN (\"$value\"->>'$')::DOUBLE = age WHEN json_type(\"$value\") = 'NULL' THEN age IS NULL ELSE FALSE END) WHEN 'OBJECT' THEN FALSE END")]
    [InlineData(TestDialects.BigQuery,
        "CASE JSON_TYPE(JSON_QUERY(tree, '$.a')) WHEN 'array' THEN EXISTS (SELECT 1 FROM UNNEST(JSON_QUERY_ARRAY(JSON_QUERY(tree, '$.a'))) AS `$value` WHERE CASE WHEN JSON_TYPE(`$value`) = 'null' THEN age IS NULL WHEN JSON_TYPE(`$value`) = 'number' THEN CAST(JSON_VALUE(`$value`) AS FLOAT64) = age ELSE FALSE END) WHEN 'object' THEN FALSE END")]
    [InlineData(TestDialects.Spark,
        "ERR Unsupported dialect feature")]
    public void AnIntColumnSoughtInADynListMatchesNumbersOnly(string dialect, string expected)
    {
        string sql = Convert("age in tree.a", dialect);
        if (expected.StartsWith("ERR", StringComparison.Ordinal)) sql.Should().StartWith(expected);
        else sql.Should().Be(expected);
    }

    [Theory]
    [InlineData(TestDialects.MySql, "JSON_OVERLAPS(JSON_ARRAY(CAST(CASE adult WHEN TRUE THEN 'true' WHEN FALSE THEN 'false' END AS JSON)), tree->'$.a')")]
    [InlineData(TestDialects.Sqlite, "WHERE \"$type\" IN ('true', 'false', 'null') AND \"$value\" IS adult)")]
    [InlineData(TestDialects.DuckDb, "THEN (\"$value\"->>'$')::BOOLEAN = adult WHEN json_type(\"$value\") = 'NULL' THEN adult IS NULL ELSE FALSE END")]
    [InlineData(TestDialects.BigQuery, "WHEN JSON_TYPE(`$value`) = 'boolean' THEN CAST(JSON_VALUE(`$value`) AS BOOL) = adult")]
    [InlineData(TestDialects.PostgreSql, "tree->'a' @> jsonb_build_array(adult) WHEN 'object' THEN FALSE END")]
    public void ABoolColumnSoughtInADynListMatchesBooleansOnly(string dialect, string expected) =>
        Convert("adult in tree.a", dialect).Should().Contain(expected);

    [Theory]
    [InlineData(TestDialects.PostgreSql)]
    [InlineData(TestDialects.MySql)]
    [InlineData(TestDialects.Sqlite)]
    [InlineData(TestDialects.DuckDb)]
    [InlineData(TestDialects.BigQuery)]
    public void ATypedExpressionSoughtInADynListIsNullWhereItFails(string dialect)
    {
        string sql = Convert("(age + 1) in tree.a", dialect);
        sql.Should().StartWith("CASE WHEN age + 1 IS NOT NULL THEN CASE ").And.EndWith(" END END");
    }

    [Fact]
    public void AJsonColumnTakesTheJsonbCastForATypedValue()
    {
        SuiteEnvironment product = ConformanceSuite.Instance.Environments["product"];
        CelAst ast = ConformanceEnvironments.Build(product, false).Compile("product.price in product.attributes.a");
        Cel2SqlConverter.Convert(ast, ConformanceEnvironments.Options(product, TestDialects.Get(TestDialects.PostgreSql)))
            .Should().Contain("WHEN 'array' THEN (product.attributes->'a')::jsonb @> jsonb_build_array(product.price) WHEN 'object' THEN FALSE END");
    }

    // --- B: a value sought that may fail stays NULL, under ! too ----------------------------

    [Theory]
    // = ANY and IN UNNEST are NULL for NULL; MySQL's JSON_OVERLAPS(JSON_ARRAY(NULL), X) is
    // true for [null], and the value is tested first.
    [InlineData(TestDialects.PostgreSql, "WHEN 'array' THEN string_list[1000] = ANY(")]
    [InlineData(TestDialects.MySql, "THEN CASE WHEN string_list->>'$[999]' IS NOT NULL THEN JSON_OVERLAPS(JSON_ARRAY(string_list->>'$[999]'), tree->'$.a') END")]
    [InlineData(TestDialects.BigQuery, "WHEN 'array' THEN string_list[SAFE_OFFSET(999)] IN UNNEST(")]
    public void AFailingValueSoughtInADynListIsNull(string dialect, string expected) =>
        Convert("string_list[999] in tree.a", dialect).Should().Contain(expected);

    [Theory]
    [InlineData(TestDialects.PostgreSql, "THEN CASE WHEN string_list[1000] IS NOT NULL THEN COALESCE(string_list[1000] = ANY(")]
    [InlineData(TestDialects.BigQuery, "THEN CASE WHEN string_list[SAFE_OFFSET(999)] IS NOT NULL THEN COALESCE(")]
    [InlineData(TestDialects.MySql, "THEN CASE WHEN string_list->>'$[999]' IS NOT NULL THEN JSON_OVERLAPS(")]
    public void AFailingValueSoughtInADynListIsNullUnderNot(string dialect, string expected) =>
        Convert("!(string_list[999] in tree.a)", dialect).Should().Contain(expected);

    // --- F: MySQL's derived table of a map() or filter() names its column privately ---------

    [Fact]
    public void TheDerivedTableColumnIsPrivateBesideAColumnNamedValue() =>
        Convert("[\"a\"].map(x, x).exists(y, y == value)", TestDialects.MySql).Should().Be(
            "(SELECT COUNT(*) FROM (SELECT x.`$value` AS `$value` FROM JSON_TABLE(JSON_ARRAY('a'), '$[*]' COLUMNS(`$value` TEXT PATH '$')) AS x) AS y WHERE y.`$value` = value) > 0");

    [Fact]
    public void TheDerivedTableColumnIsPrivateBesideAnAliasNamedValue() =>
        ConvertIn(CelEnvironment.NewBuilder().AddVariable("v", CelVarType.String).Build(),
                "[\"a\"].filter(x, x == \"a\").exists(y, y == v)", TestDialects.MySql, new() { ["v"] = "VALUE" })
            .Should().Contain("AS `$value` FROM").And.Contain("y.`$value` <=> VALUE");

    [Fact]
    public void TheDerivedTableColumnKeepsItsNameOtherwise() =>
        Convert("[\"a\"].map(x, x).exists(y, y == name)", TestDialects.MySql)
            .Should().Contain("AS value FROM").And.Contain("y.value");

    // --- K: a native list column named as a column of json_each on SQLite --------------------

    [Fact]
    public void ANativeListColumnNamedValueIsNotCaptured() =>
        ConvertIn(CelEnvironment.NewBuilder().AddVariable("value", CelVarType.List(CelVarType.String)).Build(),
                "\"q\" in value", TestDialects.Sqlite)
            .Should().Contain("(SELECT value AS \"$json\"), json_each(\"$json\")");

    [Fact]
    public void ANativeListAliasNamedValueIsNotCaptured() =>
        ConvertIn(CelEnvironment.NewBuilder().AddVariable("labels", CelVarType.List(CelVarType.String)).Build(),
                "\"q\" in labels", TestDialects.Sqlite, new() { ["labels"] = "value" })
            .Should().Contain("(SELECT value AS \"$json\"), json_each(\"$json\")");

    // --- D: an index of a loop element is compared under the test of its JSON type ----------

    [Theory]
    [InlineData(TestDialects.PostgreSql, "r[0] == 1",
        "CASE WHEN jsonb_typeof(r) = 'array' THEN CASE WHEN jsonb_typeof(r->0) = 'number' THEN (r->>0)::numeric = 1 ELSE FALSE END END")]
    [InlineData(TestDialects.PostgreSql, "r[0] != 1",
        "CASE WHEN jsonb_typeof(r) = 'array' THEN CASE WHEN jsonb_typeof(r->0) = 'number' THEN (r->>0)::numeric != 1 ELSE TRUE END END")]
    [InlineData(TestDialects.PostgreSql, "1 < r[0]",
        "CASE WHEN jsonb_typeof(r) = 'array' THEN CASE WHEN jsonb_typeof(r->0) = 'number' THEN 1 < (r->>0)::numeric END END")]
    [InlineData(TestDialects.PostgreSql, "r[0] == true",
        "CASE WHEN jsonb_typeof(r) = 'array' THEN CASE WHEN jsonb_typeof(r->0) = 'boolean' THEN (r->>0)::boolean = TRUE ELSE FALSE END END")]
    [InlineData(TestDialects.PostgreSql, "r[0] != null",
        "CASE WHEN jsonb_typeof(r) = 'array' THEN NOT (jsonb_typeof(r->0) = 'null') END")]
    [InlineData(TestDialects.MySql, "r[0] == 1",
        "CASE WHEN JSON_TYPE(r.`$value`) = 'ARRAY' THEN CASE WHEN JSON_TYPE(r.`$value`->'$[0]') IN ('INTEGER', 'UNSIGNED INTEGER', 'DOUBLE', 'DECIMAL') THEN r.`$value`->>'$[0]' + 0 = 1 ELSE FALSE END END")]
    [InlineData(TestDialects.Sqlite, "r[0] == 1",
        "CASE WHEN r.\"$type\" = 'array' THEN CASE WHEN json_type(r.\"$value\", '$[0]') IN ('integer', 'real') THEN json_extract(r.\"$value\", '$[0]') = 1 ELSE FALSE END END")]
    [InlineData(TestDialects.DuckDb, "r[0] == 1",
        "CASE WHEN json_type(r) = 'ARRAY' THEN CASE WHEN json_type(r, '$[0]') IN ('BIGINT', 'UBIGINT', 'DOUBLE') THEN json_extract_string(r, '$[0]')::DOUBLE = 1 ELSE FALSE END END")]
    [InlineData(TestDialects.BigQuery, "r[0] == 1",
        "CASE WHEN JSON_TYPE(r) = 'array' THEN CASE WHEN JSON_TYPE(JSON_QUERY(r, '$[0]')) = 'number' THEN CAST(JSON_VALUE(r, '$[0]') AS FLOAT64) = 1 ELSE FALSE END END")]
    public void AnIndexOfALoopElementIsComparedUnderItsJsonType(string dialect, string predicate, string expected) =>
        Convert("tree.rows.exists(r, " + predicate + ")", dialect).Should().Contain("WHERE " + expected);

    [Fact]
    public void AnIndexOfALoopElementComparedWithAStringKeepsTheTextRead() =>
        Convert("tree.rows.exists(r, r[0] == \"x\")", TestDialects.PostgreSql)
            .Should().Contain("WHERE CASE WHEN jsonb_typeof(r) = 'array' THEN r->>0 END = 'x'");

    [Fact]
    public void SparkRefusesAnIndexOfALoopElementComparedWithANumber() =>
        Convert("tree.rows.exists(r, r[0] == 1)", TestDialects.Spark).Should().StartWith("ERR Unsupported dialect feature");

    // --- I: PostgreSQL gives a bound number sought in a dyn list its type -------------------

    [Fact]
    public void ABoundNumberSoughtInADynListIsTyped()
    {
        Convert("1 in tree.a", TestDialects.PostgreSql, parameterized: true)
            .Should().Contain("@> jsonb_build_array($1::numeric)");
        Convert("1 in tree.a", TestDialects.PostgreSql).Should().Contain("@> jsonb_build_array(1)");
    }
}
