using System.Diagnostics;
using AwesomeAssertions;
using Cel2Sql.Cel;
using Cel2Sql.Conformance;
using Cel2Sql.Errors;
using Cel2Sql.Tests.Conformance;
using Xunit;

namespace Cel2Sql.Tests;

/// <summary>
/// Rules of conformance suite v0.20.0 beyond its cases, and the review findings of other ports:
/// timestamp(n) of an int expression, durations outside timestamp arithmetic (a timestamp minus
/// a moved timestamp, durations plus durations, long chains of moves), the NULL-list guard of
/// size() over chained map()/filter(), and Spark's null-safe element comparison.
/// </summary>
public class Cel2SqlConformanceV020Test
{
    private static readonly CelEnvironment Env =
        ConformanceEnvironments.Build(ConformanceSuite.Instance.Environments["default"], false);

    /// <summary>A row-typed variable <c>t</c> with a list column <c>arr</c>, not held in JSON.</summary>
    private static readonly CelEnvironment RowEnv = CelEnvironment.NewBuilder()
        .AddObjectType("t", ("arr", CelVarType.List(CelVarType.String)))
        .AddVariable("t", CelVarType.Object("t"))
        .Build();

    private const string OpenSearch = "OpenSearch";

    private static Dialects.IDialect D(string dialect) =>
        dialect == OpenSearch ? new Dialects.OpenSearch.OpenSearchDialect() : TestDialects.Get(dialect);

    private static string Convert(string cel, string dialect, CelEnvironment? env = null)
    {
        CelAst ast = (env ?? Env).Compile(cel);
        Action<ConvertOptions> options = o => o.WithDialect(D(dialect));
        string sql = Cel2SqlConverter.Convert(ast, options);
        Cel2SqlConverter.ConvertParameterized(ast, options);
        return sql;
    }

    private static void ShouldBeRefused(string cel, string dialect, CelEnvironment? env = null)
    {
        CelAst ast = (env ?? Env).Compile(cel);
        Action<ConvertOptions> options = o => o.WithDialect(D(dialect));
        foreach (Action convert in new Action[]
                 {
                     () => Cel2SqlConverter.Convert(ast, options),
                     () => Cel2SqlConverter.ConvertParameterized(ast, options),
                 })
        {
            convert.Should().Throw<ConversionException>().Which.UserMessage
                .Should().Be(ErrorMessages.UnsupportedDialectFeature);
        }
    }

    // --- timestamp(n) of an int (SPEC.md, "Timestamps from numbers") ---------------------

    [Theory]
    [InlineData(TestDialects.PostgreSql, "to_timestamp(CARDINALITY(string_list))")]
    [InlineData(TestDialects.DuckDb, "to_timestamp(array_length(string_list))")]
    [InlineData(TestDialects.MySql, "TIMESTAMP '1970-01-01 00:00:00' + INTERVAL JSON_LENGTH(string_list) SECOND")]
    [InlineData(TestDialects.BigQuery, "TIMESTAMP_SECONDS(ARRAY_LENGTH(string_list))")]
    [InlineData(TestDialects.Spark, "CAST(array_size(string_list) AS TIMESTAMP)")]
    public void TimestampOfSize_IsUnixSeconds(string dialect, string expected)
    {
        Convert("timestamp(size(string_list)) < created_at", dialect).Should().Be(expected + " < created_at");
        Convert("timestamp(string_list.size()) < created_at", dialect).Should().Be(expected + " < created_at");
    }

    [Theory]
    [InlineData(TestDialects.PostgreSql, "created_at < to_timestamp(EXTRACT(YEAR FROM updated_at))")]
    [InlineData(TestDialects.MySql, "created_at < TIMESTAMP '1970-01-01 00:00:00' + INTERVAL EXTRACT(YEAR FROM updated_at) SECOND")]
    [InlineData(TestDialects.Sqlite,
        "julianday(created_at) < julianday(CAST(strftime('%Y', updated_at) AS INTEGER), 'unixepoch')")]
    [InlineData(TestDialects.BigQuery, "created_at < TIMESTAMP_SECONDS(EXTRACT(YEAR FROM updated_at))")]
    public void TimestampOfAnAccessor_IsUnixSeconds(string dialect, string expected) =>
        Convert("created_at < timestamp(updated_at.getFullYear())", dialect).Should().Be(expected);

    [Fact]
    public void Sqlite_TimestampOfAnInt_MovedInAComparison_KeepsUnixepochFirst() =>
        Convert(@"timestamp(age) + duration(""1h"") < created_at", TestDialects.Sqlite)
            .Should().Be("julianday(age, 'unixepoch', '+1 hours') < julianday(created_at)");

    [Fact]
    public void Sqlite_TimestampOfAnInt_OutsideAComparison_IsDatetimeUnixepoch() =>
        Convert("timestamp(age).getFullYear() == 1970", TestDialects.Sqlite)
            .Should().Be("CAST(strftime('%Y', datetime(age, 'unixepoch')) AS INTEGER) = 1970");

    // --- Durations outside timestamp arithmetic ------------------------------------------

    private const string MinusShifted =
        @"updated_at - (created_at + duration(""1h"")) == updated_at - (created_at + duration(""2h""))";

    /// <summary>
    /// A timestamp minus a moved timestamp is a difference of two timestamps, decided from both
    /// operands being timestamps; the moved timestamp keeps its parentheses (Rust dropped them,
    /// which selected wrong rows).
    /// </summary>
    [Theory]
    [InlineData(TestDialects.PostgreSql,
        "updated_at - (created_at + INTERVAL '1 HOUR') = updated_at - (created_at + INTERVAL '2 HOUR')")]
    [InlineData(TestDialects.DuckDb,
        "updated_at - (created_at + INTERVAL 1 HOUR) = updated_at - (created_at + INTERVAL 2 HOUR)")]
    [InlineData(TestDialects.Spark,
        "updated_at - (created_at + INTERVAL 1 HOUR) = updated_at - (created_at + INTERVAL 2 HOUR)")]
    [InlineData(TestDialects.BigQuery,
        "updated_at - (TIMESTAMP_ADD(created_at, INTERVAL 1 HOUR)) = updated_at - (TIMESTAMP_ADD(created_at, INTERVAL 2 HOUR))")]
    public void TimestampMinusMovedTimestamp_IsATimestampDifference(string dialect, string expected) =>
        Convert(MinusShifted, dialect).Should().Be(expected);

    public static IEnumerable<object[]> RefusedDurations()
    {
        string[] cels =
        {
            MinusShifted,
            @"duration(""10s"") > duration(""9s"")",
            @"duration(""1500ms"") > duration(""1s"")",
            @"duration(""1500us"") > duration(""1ms"")",
            @"updated_at - created_at > duration(""2904h"")",
            @"duration(""10s"") + duration(""1s"") == duration(""9s"") + duration(""2s"")",
            // A timestamp moved by a sum of durations is moved by each since suite v0.21.0
            // (Cel2SqlConformanceV021Test).
        };
        foreach (string cel in cels)
        {
            foreach (string dialect in new[] { TestDialects.MySql, TestDialects.Sqlite, OpenSearch })
            {
                yield return new object[] { cel, dialect };
            }
        }
    }

    [Theory]
    [MemberData(nameof(RefusedDurations))]
    public void DurationOutsideTimestampArithmetic_IsRefused(string cel, string dialect) =>
        ShouldBeRefused(cel, dialect);

    [Theory]
    [InlineData(TestDialects.PostgreSql,
        "INTERVAL '10 SECOND' + INTERVAL '1 SECOND' = INTERVAL '9 SECOND' + INTERVAL '2 SECOND'")]
    [InlineData(TestDialects.DuckDb, "INTERVAL 10 SECOND + INTERVAL 1 SECOND = INTERVAL 9 SECOND + INTERVAL 2 SECOND")]
    public void CompoundDurations_AreIntervalsWhereTheDialectHasThem(string dialect, string expected) =>
        Convert(@"duration(""10s"") + duration(""1s"") == duration(""9s"") + duration(""2s"")", dialect)
            .Should().Be(expected);

    /// <summary>A timestamp moved by durations, compared with a timestamp, still converts everywhere.</summary>
    [Theory]
    [InlineData(TestDialects.MySql, "created_at + INTERVAL 1 HOUR + INTERVAL 1 MINUTE < updated_at")]
    [InlineData(TestDialects.Sqlite, "julianday(created_at, '+1 hours', '+1 minutes') < julianday(updated_at)")]
    [InlineData(OpenSearch,
        "DATE_ADD(DATE_ADD(created_at, INTERVAL 1 HOUR), INTERVAL 1 MINUTE) < updated_at")]
    public void MovedTimestamp_IsNotADurationValue(string dialect, string expected) =>
        Convert(@"created_at + duration(""1h"") + duration(""1m"") < updated_at", dialect).Should().Be(expected);

    /// <summary>
    /// Fifty moves are classified from each call's own operands, in linear time (Python and
    /// Rust searched the subtree at every level, which is exponential).
    /// </summary>
    [Theory]
    [InlineData(TestDialects.PostgreSql)]
    [InlineData(TestDialects.MySql)]
    [InlineData(TestDialects.Sqlite)]
    [InlineData(TestDialects.BigQuery)]
    [InlineData(OpenSearch)]
    public void LongChainOfMoves_ConvertsQuickly(string dialect)
    {
        string chain = "created_at" + string.Concat(Enumerable.Repeat(@" + duration(""1h"")", 50));
        string cel = chain + " < updated_at && updated_at - (" + chain + ") > duration(\"0s\")";
        CelAst simple = Env.Compile(chain + " < updated_at");
        var watch = Stopwatch.StartNew();
        string sql = Cel2SqlConverter.Convert(simple, o => o.WithDialect(D(dialect)).WithMaxDepth(500));
        watch.Stop();
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(2));
        sql.Should().NotBeEmpty();

        CelAst difference = Env.Compile(cel);
        watch.Restart();
        Action convert = () => Cel2SqlConverter.Convert(difference,
            o => o.WithDialect(D(dialect)).WithMaxDepth(500));
        if (D(dialect).HasIntervalValues)
        {
            convert.Should().NotThrow();
        }
        else
        {
            convert.Should().Throw<ConversionException>().Which.UserMessage
                .Should().Be(ErrorMessages.UnsupportedDialectFeature);
        }
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(2));
    }

    // --- size() of map()/filter() of a NULL list (SPEC.md, "NULL list columns") ---------

    [Theory]
    [InlineData(TestDialects.PostgreSql)]
    [InlineData(TestDialects.MySql)]
    [InlineData(TestDialects.Sqlite)]
    [InlineData(TestDialects.DuckDb)]
    public void SizeOfChainedMapFilter_GuardsTheSourceList(string dialect)
    {
        foreach (string cel in new[]
                 {
                     @"size(t.arr.filter(x, x != ""bad"").map(y, y)) == 0",
                     @"t.arr.filter(x, x != ""bad"").map(y, y).size() == 0",
                     @"t.arr.map(y, y).filter(x, x != ""bad"").map(z, z).size() == 0",
                 })
        {
            string sql = Convert(cel, dialect, RowEnv);
            sql.Should().StartWith("CASE WHEN t.arr IS NOT NULL THEN ").And.EndWith(" END = 0");
        }
        Convert(@"size(string_list.filter(x, x != ""bad"").map(y, y)) == 0", dialect)
            .Should().StartWith("CASE WHEN string_list IS NOT NULL THEN ").And.EndWith(" END = 0");
        Convert(@"string_list.map(y, y).filter(x, x != ""bad"").size() == 0", dialect)
            .Should().StartWith("CASE WHEN string_list IS NOT NULL THEN ").And.EndWith(" END = 0");
    }

    [Fact]
    public void SizeOfChainedMapFilter_PostgreSqlForm() =>
        Convert(@"size(t.arr.filter(x, x != ""bad"").map(y, y)) == 0", TestDialects.PostgreSql, RowEnv)
            .Should().Be("CASE WHEN t.arr IS NOT NULL THEN COALESCE(ARRAY_LENGTH(ARRAY(SELECT y FROM UNNEST("
                + "ARRAY(SELECT x FROM UNNEST(t.arr) AS x WHERE x IS DISTINCT FROM 'bad')) AS y), 1), 0) END = 0");

    [Theory]
    [InlineData(TestDialects.BigQuery)]
    [InlineData(TestDialects.Spark)]
    public void SizeOfChainedMapFilter_IsNotGuardedWhereSizeIsNullOrListsAreNotNull(string dialect) =>
        Convert(@"size(t.arr.filter(x, x != ""bad"").map(y, y)) == 0", dialect, RowEnv)
            .Should().NotContain("IS NOT NULL");

    /// <summary>
    /// exists() at the top over a chained map()/filter() keeps its form; all() is guarded by the
    /// NULL test of the list the chain reads, as all() over that list is (suite v0.24.0).
    /// </summary>
    [Theory]
    [InlineData(TestDialects.PostgreSql)]
    [InlineData(TestDialects.MySql)]
    [InlineData(TestDialects.Sqlite)]
    [InlineData(TestDialects.DuckDb)]
    public void ExistsAndAllOverChainedMapFilter_AreGuardedAsOverTheirList(string dialect)
    {
        Convert(@"t.arr.filter(x, x != ""bad"").map(y, y).exists(z, z == ""a"")", dialect, RowEnv)
            .Should().NotStartWith("CASE WHEN t.arr IS NOT NULL");
        Convert(@"t.arr.filter(x, x != ""bad"").map(y, y).all(z, z == ""a"")", dialect, RowEnv)
            .Should().StartWith("CASE WHEN t.arr IS NOT NULL THEN ").And.EndWith(" END");
    }

    // --- Spark: an element compared with an expression inside exists() -------------------

    [Fact]
    public void Spark_ElementBesideAnExpression_IsNullSafeAwayFromTheTop()
    {
        Convert(@"!string_list.exists(x, x == name + ""!"")", TestDialects.Spark)
            .Should().Be("NOT exists(string_list, x -> CASE WHEN concat(name, '!') IS NOT NULL THEN x <=> concat(name, '!') END)");
        // At the top it keeps =.
        Convert(@"string_list.exists(x, x == name + ""!"")", TestDialects.Spark)
            .Should().Be("exists(string_list, x -> x = concat(name, '!'))");
    }

    /// <summary>A dyn element concatenated with a string is a string concatenation, not +.</summary>
    [Theory]
    [InlineData(TestDialects.PostgreSql, "EXISTS (SELECT 1 FROM jsonb_array_elements_text(page->'labels') AS y(y) WHERE y || '!' = 'a!')")]
    [InlineData(TestDialects.MySql, "CONCAT(")]
    public void DynElementPlusString_IsConcatenation(string dialect, string expected)
    {
        // page is a map<string,dyn>: its labels, and their elements, are dyn.
        CelAst ast = CelTestEnv.Compile(@"page.labels.exists(y, y + ""!"" == ""a!"")");
        string sql = Cel2SqlConverter.Convert(ast, o => o.WithDialect(D(dialect)).WithJsonVariables("page"));
        if (expected.EndsWith('('))
        {
            sql.Should().Contain(expected);
        }
        else
        {
            sql.Should().Be(expected);
        }
    }

    // --- Spark: exists_one() as an operand, and the size of a computed list ---------------

    [Fact]
    public void Spark_ExistsOneAsAnOperand_IsParenthesized()
    {
        Convert(@"active == string_list.exists_one(x, x == ""a"")", TestDialects.Spark)
            .Should().Be("active = (array_size(filter(string_list, x -> x = 'a')) = 1)");
        Convert(@"string_list.exists_one(x, x == ""a"") != adult", TestDialects.Spark)
            .Should().Be("(array_size(filter(string_list, x -> x = 'a')) = 1) != adult");
        // AND, OR and NOT bind more loosely than =, and need none of their own.
        Convert(@"active && string_list.exists_one(x, x == ""a"")", TestDialects.Spark)
            .Should().Be("active AND array_size(filter(string_list, x -> x = 'a')) = 1");
        Convert(@"!string_list.exists_one(x, x == ""a"")", TestDialects.Spark)
            .Should().Be("NOT (array_size(filter(string_list, x -> x = 'a')) = 1)");
    }

    [Fact]
    public void Spark_SizeOfAComputedList_HasNoCoalesce() =>
        Convert(@"size(active ? string_list : [""a""]) == 0", TestDialects.Spark)
            .Should().Be("CASE active WHEN TRUE THEN array_size(string_list) WHEN FALSE THEN array_size(array('a')) END = 0");

    // --- SQLite: subtracting an interval whose modifier has no sign to flip ---------------

    private static readonly CelEnvironment DateTimeEnv =
        ConformanceEnvironments.Build(ConformanceSuite.Instance.Environments["sql-datetime"], false);

    /// <summary>
    /// <c>x - (c ? i1 : i2)</c>: the modifier is a CASE, whose sign cannot be flipped, so it is
    /// refused in a comparison and outside one, rather than moving the timestamp forward.
    /// </summary>
    [Theory]
    [InlineData("created_at - (adult ? interval(1, HOUR) : interval(2, HOUR)) < created_at")]
    [InlineData("(created_at - (adult ? interval(1, HOUR) : interval(2, HOUR))).getHours() == 1")]
    [InlineData("created_at - (adult ? duration(\"1h\") : duration(\"2h\")) < created_at")]
    public void Sqlite_SubtractingAConditionalMove_IsRefused(string cel) =>
        ShouldBeRefused(cel, TestDialects.Sqlite, DateTimeEnv);

    [Theory]
    [InlineData("created_at - interval(age, HOUR) < created_at", "julianday(created_at, -(age)||' hours') < julianday(created_at)")]
    [InlineData("created_at - interval(2, HOUR) < created_at", "julianday(created_at, '-'||2||' hours') < julianday(created_at)")]
    [InlineData("created_at + (adult ? interval(1, HOUR) : interval(2, HOUR)) < created_at",
        "julianday(created_at, (CASE adult WHEN TRUE THEN '+'||1||' hours' WHEN FALSE THEN '+'||2||' hours' END)) < julianday(created_at)")]
    public void Sqlite_SignedMoves_StillConvert(string cel, string expected) =>
        Convert(cel, TestDialects.Sqlite, DateTimeEnv).Should().Be(expected);
}
