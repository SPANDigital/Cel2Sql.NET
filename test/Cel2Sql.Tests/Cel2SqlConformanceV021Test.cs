using AwesomeAssertions;
using Cel2Sql.Cel;
using Cel2Sql.Errors;
using Xunit;

namespace Cel2Sql.Tests;

/// <summary>
/// Rules of conformance suite v0.21.0 beyond its cases, and the review findings of other ports:
/// integer division of a JSON uint (cast to the unsigned type), of an accessor written with an
/// operator (kept in parentheses) and of an accessor whose SQL type is numeric (cast, so that
/// <c>/</c> truncates), JSON values in the branches of a conditional, and dyn JSON values beside
/// an int.
/// </summary>
public class Cel2SqlConformanceV021Test
{
    private static readonly CelEnvironment Env = CelEnvironment.NewBuilder()
        .AddVariable("age", CelVarType.Int)
        .AddVariable("height", CelVarType.Double)
        .AddVariable("name", CelVarType.String)
        .AddVariable("created_at", CelVarType.Timestamp)
        .AddVariable("m", CelVarType.Map(CelVarType.String, CelVarType.Int))
        .AddVariable("u", CelVarType.Map(CelVarType.String, CelVarType.Uint))
        .AddVariable("d", CelVarType.Map(CelVarType.String, CelVarType.Dyn))
        .AddVariable("tags", CelVarType.List(CelVarType.String))
        .AddVariable("string_list", CelVarType.List(CelVarType.String))
        .AddVariable("updated_at", CelVarType.Timestamp)
        .AddVariable("active", CelVarType.Bool)
        .Build();

    /// <summary>A list of native rows, <c>items</c>, whose elements are typed <c>item</c>.</summary>
    private static readonly CelEnvironment RowEnv = CelEnvironment.NewBuilder()
        .AddObjectType("item", ("name", CelVarType.String))
        .AddVariable("items", CelVarType.List(CelVarType.Object("item")))
        .AddVariable("name", CelVarType.String)
        .Build();

    private const string OpenSearch = "OpenSearch";

    private static Dialects.IDialect D(string dialect) =>
        dialect == OpenSearch ? new Dialects.OpenSearch.OpenSearchDialect() : TestDialects.Get(dialect);

    private static string Convert(string cel, string dialect)
    {
        CelAst ast = Env.Compile(cel);
        Action<ConvertOptions> options = o => o.WithDialect(D(dialect)).WithJsonVariables("m", "u", "d");
        string sql = Cel2SqlConverter.Convert(ast, options);
        Cel2SqlConverter.ConvertParameterized(ast, options);
        return sql;
    }

    // --- A JSON uint is cast to an exact type (suite v0.22.0, "JSON uints") ------------------

    [Theory]
    [InlineData(TestDialects.PostgreSql, "DIV(CAST(u->>'k' AS NUMERIC), 2) = 4611686018427387904")]
    [InlineData(TestDialects.MySql, "CAST(u->>'$.k' AS UNSIGNED) DIV 2 = 4611686018427387904")]
    [InlineData(TestDialects.DuckDb, "CAST(u->>'k' AS UBIGINT) // 2 = 4611686018427387904")]
    [InlineData(TestDialects.BigQuery, "DIV(CAST(JSON_VALUE(u, '$.k') AS NUMERIC), 2) = 4611686018427387904")]
    public void JsonUintInDivisionIsCastToAnExactType(string dialect, string want) =>
        Convert("u.k / 2u == 4611686018427387904u", dialect).Should().Be(want);

    [Theory]
    [InlineData(TestDialects.MySql, "MOD(CAST(u->>'$.k' AS UNSIGNED), 10) = 8")]
    [InlineData(TestDialects.DuckDb, "MOD(CAST(u->>'k' AS UBIGINT), 10) = 8")]
    public void JsonUintInModuloIsCastToTheUnsignedType(string dialect, string want) =>
        Convert("u.k % 10u == 8u", dialect).Should().Be(want);

    [Theory]
    [InlineData(TestDialects.MySql, "CAST(m->>'$.k' AS SIGNED) DIV 2 = 1")]
    [InlineData(TestDialects.DuckDb, "CAST(m->>'k' AS BIGINT) // 2 = 1")]
    public void JsonIntInDivisionKeepsTheSignedType(string dialect, string want) =>
        Convert("m.k / 2 == 1", dialect).Should().Be(want);

    // --- An accessor written with an operator keeps its grouping in / ----------------------

    [Theory]
    [InlineData(TestDialects.Sqlite, "(CAST(strftime('%m', created_at) AS INTEGER) - 1) / 2 = 0")]
    [InlineData(TestDialects.MySql, "(EXTRACT(MONTH FROM created_at) - 1) DIV 2 = 0")]
    [InlineData(TestDialects.DuckDb, "(EXTRACT(MONTH FROM created_at) - 1) // 2 = 0")]
    [InlineData(TestDialects.Spark, "(EXTRACT(MONTH FROM created_at) - 1) div 2 = 0")]
    [InlineData(TestDialects.BigQuery, "DIV(EXTRACT(MONTH FROM created_at) - 1, 2) = 0")]
    [InlineData(OpenSearch, "(EXTRACT(MONTH FROM created_at) - 1) / 2 = 0")]
    [InlineData(TestDialects.PostgreSql, "CAST(EXTRACT(MONTH FROM created_at) - 1 AS BIGINT) / 2 = 0")]
    public void AccessorWithAnOperatorKeepsItsGroupingAsADividend(string dialect, string want) =>
        Convert("created_at.getMonth() / 2 == 0", dialect).Should().Be(want);

    [Theory]
    [InlineData(TestDialects.Sqlite, "12 / NULLIF(CAST(strftime('%m', created_at) AS INTEGER) - 1, 0) = 1")]
    [InlineData(TestDialects.PostgreSql, "12 / NULLIF(CAST(EXTRACT(MONTH FROM created_at) - 1 AS BIGINT), 0) = 1")]
    [InlineData(OpenSearch, "12 / NULLIF(DAYOFWEEK(created_at) - 1, 0) = 1")]
    public void AccessorWithAnOperatorAsADivisor(string dialect, string want) =>
        Convert(dialect == OpenSearch ? "12 / created_at.getDayOfWeek() == 1" : "12 / created_at.getMonth() == 1", dialect)
            .Should().Be(want);

    [Theory]
    [InlineData(OpenSearch, "(DAYOFWEEK(created_at) - 1) % 2 = 0")]
    [InlineData(TestDialects.MySql, "(DAYOFWEEK(created_at) - 1) DIV 2 = 0")]
    public void DayOfWeekWithAnOperatorKeepsItsGrouping(string dialect, string want) =>
        Convert(dialect == OpenSearch ? "created_at.getDayOfWeek() % 2 == 0" : "created_at.getDayOfWeek() / 2 == 0", dialect)
            .Should().Be(want);

    // --- / truncates when the SQL type of an operand is numeric (PostgreSQL EXTRACT) ------

    [Theory]
    [InlineData("created_at.getFullYear() / 100 == 20", "CAST(EXTRACT(YEAR FROM created_at) AS BIGINT) / 100 = 20")]
    [InlineData("(created_at.getFullYear() + 1) / 100 == 20", "(CAST(EXTRACT(YEAR FROM created_at) AS BIGINT) + 1) / 100 = 20")]
    [InlineData("-created_at.getHours() / 2 == 0", "-CAST(EXTRACT(HOUR FROM created_at) AS BIGINT) / 2 = 0")]
    [InlineData("(age > 1 ? created_at.getFullYear() : 0) / 100 == 20",
        "(CASE age > 1 WHEN TRUE THEN CAST(EXTRACT(YEAR FROM created_at) AS BIGINT) WHEN FALSE THEN 0 END) / 100 = 20")]
    [InlineData("age / created_at.getDayOfMonth() == 1", "age / NULLIF(CAST(EXTRACT(DAY FROM created_at) - 1 AS BIGINT), 0) = 1")]
    [InlineData("created_at.getMilliseconds() / 10 == 1",
        "CAST(FLOOR(EXTRACT(MILLISECONDS FROM created_at)) % 1000 AS BIGINT) / 10 = 1")]
    public void PostgresAccessorInDivisionIsCastSoThatItTruncates(string cel, string want) =>
        Convert(cel, TestDialects.PostgreSql).Should().Be(want);

    [Theory]
    [InlineData("created_at.getFullYear() % 100 == 24", "MOD(EXTRACT(YEAR FROM created_at), 100) = 24")]
    [InlineData("created_at.getFullYear() * 2 == 4048", "EXTRACT(YEAR FROM created_at) * 2 = 4048")]
    [InlineData("created_at.getFullYear() == 2024", "EXTRACT(YEAR FROM created_at) = 2024")]
    [InlineData("size(string(created_at.getFullYear())) / 2 == 2",
        "LENGTH(CAST(EXTRACT(YEAR FROM created_at) AS TEXT)) / 2 = 2")]
    public void PostgresAccessorOutsideTheArithmeticOfADivisionIsNotCast(string cel, string want) =>
        Convert(cel, TestDialects.PostgreSql).Should().Be(want);

    [Theory]
    [InlineData(TestDialects.DuckDb, "EXTRACT(YEAR FROM created_at) // 100 = 20")]
    [InlineData(TestDialects.MySql, "EXTRACT(YEAR FROM created_at) DIV 100 = 20")]
    [InlineData(TestDialects.BigQuery, "DIV(EXTRACT(YEAR FROM created_at), 100) = 20")]
    public void AccessorsThatAreIntegersAreNotCast(string dialect, string want) =>
        Convert("created_at.getFullYear() / 100 == 20", dialect).Should().Be(want);

    // --- JSON values in integer division ---------------------------------------------------

    [Theory]
    [InlineData("(age > 1 ? m.k : 0) / 2 == 1",
        "(CASE age > 1 WHEN TRUE THEN CAST(m->>'k' AS BIGINT) WHEN FALSE THEN 0 END) / 2 = 1")]
    [InlineData("(m.k > 1 ? age : 0) / 2 == 1",
        "(CASE (m->>'k')::numeric > 1 WHEN TRUE THEN age WHEN FALSE THEN 0 END) / 2 = 1")]
    [InlineData("d.n / 2 == 1", "CAST(d->>'n' AS BIGINT) / 2 = 1")]
    [InlineData("(d.n - 4) / 2 == 1", "(CAST(d->>'n' AS BIGINT) - 4) / 2 = 1")]
    [InlineData("age / d.n == 1", "age / NULLIF(CAST(d->>'n' AS BIGINT), 0) = 1")]
    [InlineData("m.k * 2 == 2", "((m->>'k')::numeric) * 2 = 2")]
    [InlineData("d.n / 2.0 == 1.0", "((d->>'n')::numeric) / 2.0 = 1.0")]
    public void PostgresJsonValuesInIntegerDivision(string cel, string want) =>
        Convert(cel, TestDialects.PostgreSql).Should().Be(want);

    [Theory]
    [InlineData(TestDialects.DuckDb, "CAST(d->>'n' AS BIGINT) // 2 = 1")]
    [InlineData(TestDialects.Spark, "CAST(get_json_object(d, '$.n') AS BIGINT) div 2 = 1")]
    [InlineData(TestDialects.BigQuery, "DIV(CAST(JSON_VALUE(d, '$.n') AS INT64), 2) = 1")]
    public void DynJsonValueBesideAnIntIsCastToTheIntegerType(string dialect, string want) =>
        Convert("d.n / 2 == 1", dialect).Should().Be(want);

    // --- Division by zero, doubles ---------------------------------------------------------

    [Theory]
    [InlineData("age / 0 == 0")]
    [InlineData("age % 0 == 0")]
    [InlineData("age / -0 == 0")]
    [InlineData("u.k / 0u == 0u")]
    public void LiteralZeroDivisorIsRefused(string cel)
    {
        CelAst ast = Env.Compile(cel);
        Action<ConvertOptions> options = o => o.WithJsonVariables("m", "u", "d");
        foreach (Action convert in new Action[]
                 {
                     () => Cel2SqlConverter.Convert(ast, options),
                     () => Cel2SqlConverter.ConvertParameterized(ast, options),
                 })
        {
            convert.Should().Throw<ConversionException>().Which.UserMessage.Should().Be(ErrorMessages.InvalidArguments);
        }
    }

    [Theory]
    [InlineData(TestDialects.MySql, "height / 2.0 = 1.0")]
    [InlineData(TestDialects.BigQuery, "height / 2.0 = 1.0")]
    public void DoubleDivisionIsUnchanged(string dialect, string want) =>
        Convert("height / 2.0 == 1.0", dialect).Should().Be(want);

    [Fact]
    public void ParameterizedDivisorIsBoundWithoutNullif()
    {
        ConvertResult r = Cel2SqlConverter.ConvertParameterized(Env.Compile("age / 7 == 4"),
            o => o.WithDialect(TestDialects.Get(TestDialects.MySql)));
        r.Sql.Should().Be("age DIV ? = ?");
        r.Parameters.Should().Equal(7L, 4L);
    }

    // --- size() of a conditional, of [] and of a concatenation ------------------------------

    [Theory]
    [InlineData(TestDialects.PostgreSql, "size(age > 1 ? [] : tags) == 0",
        "CASE age > 1 WHEN TRUE THEN 0 WHEN FALSE THEN CARDINALITY(tags) END = 0")]
    [InlineData(TestDialects.PostgreSql, "size(age > 1 ? tags : (age > 2 ? string_list : tags + string_list)) == 0",
        "CASE age > 1 WHEN TRUE THEN CARDINALITY(tags) WHEN FALSE THEN CASE age > 2 WHEN TRUE THEN CARDINALITY(string_list) WHEN FALSE THEN CARDINALITY(CASE WHEN tags IS NOT NULL AND string_list IS NOT NULL THEN tags || string_list END) END END = 0")]
    [InlineData(OpenSearch, "size([]) == 0", "0 = 0")]
    public void SizeOfAConditionalIsPerBranch(string dialect, string cel, string want) =>
        Convert(cel, dialect).Should().Be(want);

    [Fact]
    public void BigQueryGuardsAJsonKeyListInABranch() =>
        Convert("size(age > 1 ? d.labels.filter(l, l != \"a\") : tags) == 0", TestDialects.BigQuery)
            .Should().StartWith("CASE age > 1 WHEN TRUE THEN CASE WHEN JSON_QUERY(d, '$.labels') IS NOT NULL THEN ARRAY_LENGTH(")
            .And.EndWith(" END WHEN FALSE THEN ARRAY_LENGTH(tags) END = 0");

    [Fact]
    public void SizeOfANestedConditionalCountsTowardTheDepthLimit()
    {
        CelAst ast = Env.Compile("size(age > 1 ? tags : (age > 2 ? tags : (age > 3 ? tags : string_list))) == 0");
        Action convert = () => Cel2SqlConverter.Convert(ast, o => o.WithMaxDepth(4));
        convert.Should().Throw<ConversionException>();
        Cel2SqlConverter.Convert(ast, o => o.WithMaxDepth(20)).Should().StartWith("CASE age > 1");
    }

    // --- Timestamps moved by sums of durations and by conditional durations ----------------

    [Theory]
    [InlineData(TestDialects.MySql, "created_at + INTERVAL 1 HOUR - INTERVAL 1 MINUTE < updated_at")]
    [InlineData(TestDialects.Sqlite, "julianday(created_at, '+1 hours', '-1 minutes') < julianday(updated_at)")]
    [InlineData(OpenSearch, "DATE_SUB(DATE_ADD(created_at, INTERVAL 1 HOUR), INTERVAL 1 MINUTE) < updated_at")]
    [InlineData(TestDialects.BigQuery, "TIMESTAMP_SUB(TIMESTAMP_ADD(created_at, INTERVAL 1 HOUR), INTERVAL 1 MINUTE) < updated_at")]
    [InlineData(TestDialects.PostgreSql, "created_at + INTERVAL '1 HOUR' - INTERVAL '1 MINUTE' < updated_at")]
    public void TimestampMovedByADifferenceOfDurations(string dialect, string want) =>
        Convert("created_at + (duration(\"1h\") - duration(\"1m\")) < updated_at", dialect).Should().Be(want);

    [Theory]
    [InlineData(TestDialects.PostgreSql, "created_at - INTERVAL '1 HOUR' + INTERVAL '1 MINUTE' - INTERVAL '1 SECOND' < updated_at")]
    [InlineData(TestDialects.Sqlite, "julianday(created_at, '-1 hours', '+1 minutes', '-1 seconds') < julianday(updated_at)")]
    public void SignsOfANestedDifferenceAreThoseInTheWhole(string dialect, string want) =>
        Convert("created_at - (duration(\"1h\") - (duration(\"1m\") - duration(\"1s\"))) < updated_at", dialect)
            .Should().Be(want);

    [Theory]
    [InlineData(TestDialects.Sqlite, "strftime('%Y-%m-%d %H:%M:%f', strftime('%Y-%m-%d %H:%M:%f', created_at, '+1 hours'), '+1 minutes')")]
    [InlineData(TestDialects.BigQuery, "TIMESTAMP_ADD(TIMESTAMP_ADD(created_at, INTERVAL 1 HOUR), INTERVAL 1 MINUTE)")]
    public void TimestampMovedByASumOutsideAComparison(string dialect, string want) =>
        Convert("(created_at + (duration(\"1h\") + duration(\"1m\"))).getHours() == 1", dialect).Should().Contain(want);

    [Fact]
    public void ConditionalDurationIsRefusedOnMySql()
    {
        CelAst ast = Env.Compile("created_at + (age > 30 ? duration(\"1h\") : duration(\"2h\")) < updated_at");
        Action convert = () => Cel2SqlConverter.Convert(ast, o => o.WithDialect(TestDialects.Get(TestDialects.MySql)));
        convert.Should().Throw<ConversionException>().Which.UserMessage.Should().Be(ErrorMessages.UnsupportedDialectFeature);
    }

    [Theory]
    [InlineData("duration(\"1h\") in [duration(\"60m\")]", TestDialects.MySql)]
    [InlineData("duration(\"1h\") in [duration(\"60m\")]", TestDialects.Sqlite)]
    [InlineData("duration(\"1h\") in [duration(\"60m\")]", OpenSearch)]
    public void DurationInAListIsRefusedWithoutIntervalValues(string cel, string dialect)
    {
        CelAst ast = Env.Compile(cel);
        Action convert = () => Cel2SqlConverter.Convert(ast, o => o.WithDialect(D(dialect)));
        convert.Should().Throw<ConversionException>().Which.UserMessage.Should().Be(ErrorMessages.UnsupportedDialectFeature);
    }

    [Fact]
    public void LongSumOfDurationsCountsTowardTheDepthLimit()
    {
        string sum = string.Join(" + ", Enumerable.Repeat("duration(\"1s\")", 60));
        CelAst ast = Env.Compile("created_at + (" + sum + ") < updated_at");
        Action convert = () => Cel2SqlConverter.Convert(ast, o => o.WithMaxDepth(30));
        convert.Should().Throw<ConversionException>();
        Cel2SqlConverter.Convert(ast, o => o.WithMaxDepth(200)).Should().Contain("+ INTERVAL '1 SECOND' <");
    }

    // --- Review findings of other ports --------------------------------------------------

    [Theory]
    [InlineData("size([[1, 2], [3, 4]] + [[5, 6]]) == 3",
        "CASE WHEN ARRAY[ARRAY[1, 2], ARRAY[3, 4]] || ARRAY[ARRAY[5, 6]] IS NOT NULL THEN COALESCE(ARRAY_LENGTH(ARRAY[ARRAY[1, 2], ARRAY[3, 4]] || ARRAY[ARRAY[5, 6]], 1), 0) END = 3")]
    [InlineData("size(tags + string_list) == 3",
        "CARDINALITY(CASE WHEN tags IS NOT NULL AND string_list IS NOT NULL THEN tags || string_list END) = 3")]
    public void PostgresSizeOfAConcatenationCountsTheFirstDimension(string cel, string want) =>
        Convert(cel, TestDialects.PostgreSql).Should().Be(want);

    [Theory]
    [InlineData("size([1].filter(x, x > 1) + [2]) == 1",
        "JSON_LENGTH(JSON_MERGE_PRESERVE(COALESCE((SELECT JSON_ARRAYAGG(x.`$value`) FROM JSON_TABLE(JSON_ARRAY(1), '$[*]' COLUMNS(`$value` TEXT PATH '$')) AS x WHERE x.`$value` > 1), JSON_ARRAY()), JSON_ARRAY(2))) = 1")]
    [InlineData("size(tags.filter(x, x != \"a\") + string_list) == 0",
        "JSON_LENGTH(JSON_MERGE_PRESERVE(CASE WHEN tags IS NOT NULL THEN COALESCE((SELECT JSON_ARRAYAGG(x.`$value`) FROM JSON_TABLE(tags, '$[*]' COLUMNS(`$value` TEXT PATH '$')) AS x WHERE NOT (x.`$value` <=> 'a')), JSON_ARRAY()) END, string_list)) = 0")]
    public void MySqlEmptyFilterInAConcatenationIsAnEmptyArray(string cel, string want) =>
        Convert(cel, TestDialects.MySql).Should().Be(want);

    [Theory]
    [InlineData(TestDialects.Sqlite, "(7 % 4) / 2 == 1", "7 % 4 / 2 = 1")]
    [InlineData(TestDialects.Sqlite, "8 / (age % 5) == 1", "8 / NULLIF(age % 5, 0) = 1")]
    [InlineData(TestDialects.Sqlite, "(age % 4 + 1) / 2 == 1", "(age % 4 + 1) / 2 = 1")]
    [InlineData(TestDialects.Sqlite, "age % 4 == 1", "age % 4 = 1")]
    [InlineData(TestDialects.PostgreSql, "(7 % 4) / 2 == 1", "MOD(7, 4) / 2 = 1")]
    public void SqliteRemainderIsTheIntegerOperator(string dialect, string cel, string want) =>
        Convert(cel, dialect).Should().Be(want);

    [Theory]
    [InlineData("![\"a\"].exists(x, x == (!active ? name : \"x\"))",
        "NOT exists(array('a'), x -> CASE WHEN (NOT active) IS NOT NULL THEN x <=> (CASE NOT active WHEN TRUE THEN name WHEN FALSE THEN 'x' END) END)")]
    [InlineData("![\"a\"].exists(x, x == (active ? name : \"x\"))",
        "NOT exists(array('a'), x -> CASE WHEN active IS NOT NULL THEN x <=> (CASE active WHEN TRUE THEN name WHEN FALSE THEN 'x' END) END)")]
    public void SparkFailureTestOfANegatedCondition(string cel, string want) =>
        Convert(cel, TestDialects.Spark).Should().Be(want);

    [Theory]
    [InlineData(TestDialects.PostgreSql, "(active ? m.one : m.two) / 2 == 1",
        "(CASE active WHEN TRUE THEN CAST(m->>'one' AS BIGINT) WHEN FALSE THEN CAST(m->>'two' AS BIGINT) END) / 2 = 1")]
    [InlineData(TestDialects.BigQuery, "timestamp(active ? m.one : m.two) < created_at",
        "TIMESTAMP_SECONDS(CASE active WHEN TRUE THEN CAST(JSON_VALUE(m, '$.one') AS INT64) WHEN FALSE THEN CAST(JSON_VALUE(m, '$.two') AS INT64) END) < created_at")]
    [InlineData(TestDialects.Sqlite, "timestamp(active ? m.one : m.two) < created_at",
        "julianday(CASE active WHEN TRUE THEN CAST(json_extract(m, '$.one') AS INTEGER) WHEN FALSE THEN CAST(json_extract(m, '$.two') AS INTEGER) END, 'unixepoch') < julianday(created_at)")]
    public void JsonIntsInTheBranchesOfAConditionalAreCast(string dialect, string cel, string want) =>
        Convert(cel, dialect).Should().Be(want);

    [Theory]
    [InlineData(TestDialects.MySql)]
    [InlineData(TestDialects.Sqlite)]
    [InlineData(OpenSearch)]
    public void ConditionalDurationInAListIsRefused(string dialect)
    {
        CelAst ast = Env.Compile("(active ? duration(\"1h\") : duration(\"2h\")) in [duration(\"1h\")]");
        Action convert = () => Cel2SqlConverter.Convert(ast, o => o.WithDialect(D(dialect)));
        convert.Should().Throw<ConversionException>().Which.UserMessage.Should().Be(ErrorMessages.UnsupportedDialectFeature);
    }

    [Fact]
    public void SparkFieldOfARowElementIsTestedByItsRow()
    {
        // The row may be NULL, where CEL fails; a NULL field of a row that is present is CEL's
        // null (suite v0.22.0, "Comprehensions on Spark").
        string sql = Cel2SqlConverter.Convert(
            RowEnv.Compile("items.exists(o, ![\"a\"].exists(x, x == o.name))"),
            o => o.WithDialect(TestDialects.Get(TestDialects.Spark)));
        sql.Should().Contain("x -> CASE WHEN o IS NOT NULL THEN x <=> o.name END").And.NotContain("o.name IS NOT NULL");
    }
}
