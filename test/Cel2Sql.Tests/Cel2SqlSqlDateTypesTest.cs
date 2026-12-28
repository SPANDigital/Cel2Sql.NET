using AwesomeAssertions;
using Cel2Sql.Cel;
using Cel2Sql.Dialects;
using Cel2Sql.Dialects.OpenSearch;
using Cel2Sql.Errors;
using Xunit;

namespace Cel2Sql.Tests;

/// <summary>
/// The SQL date and time types (<see cref="SqlTypes"/>, <see cref="CelEnvironmentBuilder.AddSqlDateTypes"/>;
/// conformance capability <c>sql-date-types</c>). The forms the suite asserts
/// (timestamps/interval_month, date_plus_interval, date_getFullYear*, datetime_getMonth*) are
/// checked there on every dialect; these are the rest. Integration tests run them on
/// PostgreSQL, MySQL, SQLite and DuckDB.
/// </summary>
public class Cel2SqlSqlDateTypesTest
{
    private const string OpenSearch = "OpenSearch";

    private static readonly CelEnvironment Env = CelEnvironment.NewBuilder()
        .AddSqlDateTypes()
        .AddVariable("birthday", SqlTypes.Date)
        .AddVariable("fixed_time", SqlTypes.Time)
        .AddVariable("scheduled_at", SqlTypes.DateTime)
        .AddVariable("created_at", CelVarType.Timestamp)
        .AddVariable("n", CelVarType.Int)
        .AddVariable("zone", CelVarType.String)
        .Build();

    private static IDialect Dialect(string name) =>
        name == OpenSearch ? new OpenSearchDialect() : TestDialects.Get(name);

    private static string Sql(string cel, string dialect) =>
        Cel2SqlConverter.Convert(Env.Compile(cel), o => o.WithDialect(Dialect(dialect)));

    [Fact]
    public void TypesAreAbstractTypesWithGosNames()
    {
        SqlTypes.Date.ToString().Should().Be("DATE");
        SqlTypes.Time.ToString().Should().Be("TIME");
        SqlTypes.DateTime.ToString().Should().Be("DATETIME");
        SqlTypes.Interval.ToString().Should().Be("INTERVAL");
        SqlTypes.DatePart.ToString().Should().Be("date_part");
        CelVarType.Abstract("MONEY").ToString().Should().Be("MONEY");
        SqlTypes.DateParts.Should().Equal("YEAR", "MONTH", "DAY", "HOUR", "MINUTE", "SECOND");
        var blank = () => CelVarType.Abstract(" ");
        blank.Should().Throw<ArgumentException>();
    }

    /// <summary>The declarations type-check what they declare, and nothing else.</summary>
    [Theory]
    [InlineData("birthday + 1 > birthday")]
    [InlineData("birthday > scheduled_at")]
    [InlineData("birthday > created_at")]
    [InlineData("interval(1, \"MONTH\")")]
    [InlineData("interval(1.5, MONTH)")]
    [InlineData("fixed_time.getFullYear() == 1")]
    [InlineData("birthday.getMinutes() == 1")]
    [InlineData("birthday.getHours() == 1")]
    [InlineData("interval(1, MONTH) + birthday > birthday")]
    public void IllTypedExpressionsAreRejected(string cel)
    {
        var compile = () => Env.Compile(cel);
        compile.Should().Throw<ConversionException>();
    }

    [Fact]
    public void WithoutTheDeclarationsTheFunctionsDoNotCompile()
    {
        CelEnvironment plain = CelEnvironment.NewBuilder().AddVariable("birthday", SqlTypes.Date).Build();
        var compile = () => plain.Compile("birthday > date(\"2000-01-01\")");
        compile.Should().Throw<ConversionException>();
    }

    public static IEnumerable<object[]> Constructors()
    {
        // date(s): DATE(s) everywhere, as the suite expects (timestamps/date_plus_interval).
        foreach (string d in new[] { TestDialects.PostgreSql, TestDialects.MySql, TestDialects.Sqlite, TestDialects.DuckDb, TestDialects.BigQuery, TestDialects.Spark, OpenSearch })
        {
            yield return new object[] { d, "birthday == date(\"2000-01-01\")", "birthday = DATE('2000-01-01')" };
        }
        yield return new object[] { TestDialects.PostgreSql, "birthday == date(2000, 1, n)", "birthday = make_date(2000, 1, CAST(n AS INTEGER))" };
        yield return new object[] { TestDialects.DuckDb, "birthday == date(2000, 1, n)", "birthday = make_date(2000, 1, n)" };
        yield return new object[] { TestDialects.Spark, "birthday == date(2000, 1, n)", "birthday = make_date(2000, 1, n)" };
        yield return new object[] { TestDialects.BigQuery, "birthday == date(2000, 1, n)", "birthday = DATE(2000, 1, n)" };
        yield return new object[] { TestDialects.Sqlite, "birthday == date(2000, 1, n)", "birthday = date(printf('%04d-%02d-%02d', 2000, 1, n))" };

        yield return new object[] { TestDialects.PostgreSql, "fixed_time == time(\"09:00:00\")", "fixed_time = CAST('09:00:00' AS TIME)" };
        yield return new object[] { TestDialects.MySql, "fixed_time == time(\"09:00:00\")", "fixed_time = CAST('09:00:00' AS TIME)" };
        yield return new object[] { TestDialects.Sqlite, "fixed_time == time(\"09:00:00\")", "fixed_time = TIME('09:00:00')" };
        yield return new object[] { TestDialects.BigQuery, "fixed_time == time(\"09:00:00\")", "fixed_time = CAST('09:00:00' AS TIME)" };
        yield return new object[] { OpenSearch, "fixed_time == time(\"09:00:00\")", "fixed_time = CAST('09:00:00' AS TIME)" };
        // Spark has a TIME type from 4.1 (conformance SPEC.md, "Intervals", Times).
        yield return new object[] { TestDialects.Spark, "fixed_time == time(\"09:00:00\")", "fixed_time = CAST('09:00:00' AS TIME)" };

        yield return new object[] { TestDialects.PostgreSql, "scheduled_at == datetime(\"2024-01-15 09:30:00\")", "scheduled_at = CAST('2024-01-15 09:30:00' AS TIMESTAMP)" };
        yield return new object[] { TestDialects.MySql, "scheduled_at == datetime(\"2024-01-15 09:30:00\")", "scheduled_at = CAST('2024-01-15 09:30:00' AS DATETIME)" };
        yield return new object[] { TestDialects.Sqlite, "scheduled_at == datetime(\"2024-01-15 09:30:00\")", "scheduled_at = datetime('2024-01-15 09:30:00')" };
        yield return new object[] { TestDialects.BigQuery, "scheduled_at == datetime(\"2024-01-15 09:30:00\")", "scheduled_at = CAST('2024-01-15 09:30:00' AS DATETIME)" };
        yield return new object[] { TestDialects.Spark, "scheduled_at == datetime(\"2024-01-15 09:30:00\")", "scheduled_at = CAST('2024-01-15 09:30:00' AS TIMESTAMP_NTZ)" };

        const string fromParts = "scheduled_at == datetime(birthday, fixed_time)";
        yield return new object[] { TestDialects.PostgreSql, fromParts, "scheduled_at = (birthday + fixed_time)" };
        yield return new object[] { TestDialects.DuckDb, fromParts, "scheduled_at = (birthday + fixed_time)" };
        yield return new object[] { TestDialects.MySql, fromParts, "scheduled_at = TIMESTAMP(birthday, fixed_time)" };
        yield return new object[] { TestDialects.Sqlite, fromParts, "scheduled_at = datetime(birthday || ' ' || fixed_time)" };
        yield return new object[] { TestDialects.BigQuery, fromParts, "scheduled_at = DATETIME(birthday, fixed_time)" };

        yield return new object[] { TestDialects.PostgreSql, "birthday < current_date()", "birthday < CURRENT_DATE" };
        yield return new object[] { TestDialects.Sqlite, "birthday < current_date()", "birthday < CURRENT_DATE" };
        yield return new object[] { TestDialects.BigQuery, "birthday < current_date()", "birthday < CURRENT_DATE()" };
        yield return new object[] { TestDialects.Spark, "birthday < current_date()", "birthday < current_date()" };
        yield return new object[] { OpenSearch, "birthday < current_date()", "birthday < CURRENT_DATE()" };

        const string now = "scheduled_at < current_datetime(\"UTC\")";
        yield return new object[] { TestDialects.PostgreSql, now, "scheduled_at < (CURRENT_TIMESTAMP AT TIME ZONE 'UTC')" };
        yield return new object[] { TestDialects.DuckDb, now, "scheduled_at < (CURRENT_TIMESTAMP AT TIME ZONE 'UTC')" };
        yield return new object[] { TestDialects.MySql, now, "scheduled_at < CONVERT_TZ(UTC_TIMESTAMP(), '+00:00', 'UTC')" };
        yield return new object[] { TestDialects.BigQuery, now, "scheduled_at < CURRENT_DATETIME('UTC')" };
        yield return new object[] { TestDialects.Spark, now, "scheduled_at < from_utc_timestamp(current_timestamp(), 'UTC')" };

        const string inZone = "timestamp(scheduled_at, zone) < created_at";
        yield return new object[] { TestDialects.PostgreSql, inZone, "(scheduled_at AT TIME ZONE zone) < created_at" };
        yield return new object[] { TestDialects.DuckDb, inZone, "(scheduled_at AT TIME ZONE zone) < created_at" };
        yield return new object[] { TestDialects.MySql, inZone, "CONVERT_TZ(scheduled_at, zone, '+00:00') < created_at" };
        yield return new object[] { TestDialects.BigQuery, inZone, "TIMESTAMP(scheduled_at, zone) < created_at" };
        yield return new object[] { TestDialects.Spark, inZone, "to_utc_timestamp(scheduled_at, zone) < created_at" };
    }

    [Theory]
    [MemberData(nameof(Constructors))]
    public void ConstructorsPerDialect(string dialect, string cel, string expected) =>
        Sql(cel, dialect).Should().Be(expected);

    /// <summary>Where a dialect has no form, conversion fails as an unsupported dialect feature.</summary>
    [Theory]
    [InlineData(TestDialects.MySql, "birthday == date(2000, 1, 2)")]
    [InlineData(OpenSearch, "birthday == date(2000, 1, 2)")]
    [InlineData(TestDialects.Spark, "scheduled_at == datetime(birthday, fixed_time)")]
    [InlineData(OpenSearch, "scheduled_at == datetime(birthday, fixed_time)")]
    [InlineData(TestDialects.Sqlite, "scheduled_at < current_datetime(\"UTC\")")]
    [InlineData(OpenSearch, "scheduled_at < current_datetime(\"UTC\")")]
    [InlineData(TestDialects.Sqlite, "timestamp(scheduled_at, \"UTC\") < created_at")]
    [InlineData(OpenSearch, "timestamp(scheduled_at, \"UTC\") < created_at")]
    public void UnsupportedForms(string dialect, string cel)
    {
        var convert = () => Sql(cel, dialect);
        convert.Should().Throw<ConversionException>().Which.UserMessage.Should().Be(ErrorMessages.UnsupportedDialectFeature);
    }

    public static IEnumerable<object[]> Arithmetic()
    {
        const string plusLiteral = "fixed_time + interval(30, MINUTE) == fixed_time";
        yield return new object[] { TestDialects.PostgreSql, plusLiteral, "fixed_time + INTERVAL '30 MINUTE' = fixed_time" };
        yield return new object[] { TestDialects.MySql, plusLiteral, "fixed_time + INTERVAL 30 MINUTE = fixed_time" };
        yield return new object[] { TestDialects.Sqlite, plusLiteral, "time(fixed_time, '+'||30||' minutes') = fixed_time" };
        // A time: OpenSearch casts DATE_ADD's TIMESTAMP back, BigQuery has TIME_ADD (conformance
        // SPEC.md, "Intervals", Times).
        yield return new object[] { OpenSearch, plusLiteral, "CAST(DATE_ADD(fixed_time, INTERVAL 30 MINUTE) AS TIME) = fixed_time" };
        yield return new object[] { TestDialects.BigQuery, plusLiteral, "TIME_ADD(fixed_time, INTERVAL 30 MINUTE) = fixed_time" };
        yield return new object[] { TestDialects.Spark, plusLiteral, "fixed_time + INTERVAL 30 MINUTE = fixed_time" };
        yield return new object[] { TestDialects.BigQuery, "fixed_time - interval(n, MINUTE) < fixed_time", "TIME_SUB(fixed_time, INTERVAL n MINUTE) < fixed_time" };

        const string minusColumn = "scheduled_at - interval(n, DAY) < scheduled_at";
        yield return new object[] { TestDialects.PostgreSql, minusColumn, "scheduled_at - (n) * INTERVAL '1 DAY' < scheduled_at" };
        yield return new object[] { TestDialects.MySql, minusColumn, "scheduled_at - INTERVAL n DAY < scheduled_at" };
        yield return new object[] { TestDialects.DuckDb, minusColumn, "scheduled_at - INTERVAL (n) DAY < scheduled_at" };
        yield return new object[] { TestDialects.Sqlite, minusColumn, "datetime(scheduled_at, -(n)||' days') < scheduled_at" };
        yield return new object[] { OpenSearch, minusColumn, "DATE_SUB(scheduled_at, INTERVAL n DAY) < scheduled_at" };
        yield return new object[] { TestDialects.BigQuery, minusColumn, "scheduled_at - INTERVAL n DAY < scheduled_at" };
        yield return new object[] { TestDialects.Spark, minusColumn, "scheduled_at - (n) * INTERVAL 1 DAY < scheduled_at" };

        const string negative = "birthday + interval(-1, DAY) == birthday";
        yield return new object[] { TestDialects.PostgreSql, negative, "birthday + INTERVAL '-1 DAY' = birthday" };
        yield return new object[] { TestDialects.DuckDb, negative, "birthday + INTERVAL (-1) DAY = birthday" };
        yield return new object[] { TestDialects.Sqlite, negative, "date(birthday, (-1)||' days') = birthday" };
        yield return new object[] { TestDialects.MySql, negative, "birthday + INTERVAL -1 DAY = birthday" };
        yield return new object[] { TestDialects.Spark, negative, "birthday + INTERVAL -1 DAY = birthday" };

        // A timestamp and an interval: the infix operator, as for a date (BigQuery's
        // TIMESTAMP_ADD, used for a duration, has no MONTH or YEAR).
        const string timestamp = "created_at + interval(1, MONTH) > created_at";
        yield return new object[] { TestDialects.PostgreSql, timestamp, "created_at + INTERVAL '1 MONTH' > created_at" };
        yield return new object[] { TestDialects.BigQuery, timestamp, "created_at + INTERVAL 1 MONTH > created_at" };
        // On SQLite a comparison of two timestamps compares the julianday() of each side, with the
        // interval as a modifier (conformance SPEC.md, "Timestamp comparisons on SQLite").
        yield return new object[] { TestDialects.Sqlite, timestamp, "julianday(created_at, '+'||1||' months') > julianday(created_at)" };
        yield return new object[] { TestDialects.Sqlite, "timestamp(\"2024-01-31T10:00:00.250Z\") + interval(1, MONTH) > created_at",
            "julianday('2024-01-31T10:00:00.250Z', '+'||1||' months') > julianday(created_at)" };
        yield return new object[] { TestDialects.Sqlite, "created_at - interval(n, DAY) < created_at",
            "julianday(created_at, -(n)||' days') < julianday(created_at)" };
        // Outside a comparison an interval on a timestamp literal with a fraction keeps the
        // fraction, which datetime() would drop.
        yield return new object[] { TestDialects.Sqlite, "(timestamp(\"2024-01-31T10:00:00.250Z\") + interval(1, MONTH)).getMilliseconds() == 250",
            "CAST(substr(strftime('%f', strftime('%Y-%m-%d %H:%M:%f', strftime('%Y-%m-%d %H:%M:%f', '2024-01-31T10:00:00.250Z'), '+'||1||' months')), 4) AS INTEGER) = 250" };
        // So does an interval on a timestamp column, whose own fraction datetime(x, m) dropped
        // (conformance SPEC.md, "Intervals", "Outside a comparison on SQLite"); a datetime of the
        // SQL date types keeps datetime().
        yield return new object[] { TestDialects.Sqlite, "(created_at + interval(1, HOUR)).getMilliseconds() == 123",
            "CAST(substr(strftime('%f', strftime('%Y-%m-%d %H:%M:%f', created_at, '+'||1||' hours')), 4) AS INTEGER) = 123" };
        yield return new object[] { TestDialects.Sqlite, "(created_at - interval(1, HOUR) + interval(30, MINUTE)).getHours() == 1",
            "CAST(strftime('%H', strftime('%Y-%m-%d %H:%M:%f', strftime('%Y-%m-%d %H:%M:%f', created_at, '-'||1||' hours'), '+'||30||' minutes')) AS INTEGER) = 1" };
        yield return new object[] { OpenSearch, timestamp, "DATE_ADD(created_at, INTERVAL 1 MONTH) > created_at" };

        // An operand of the infix form keeps the parentheses arithmetic gives it.
        yield return new object[] { TestDialects.PostgreSql, "birthday - interval(1, DAY) - interval(1, DAY) < birthday",
            "birthday - INTERVAL '1 DAY' - INTERVAL '1 DAY' < birthday" };
    }

    [Theory]
    [MemberData(nameof(Arithmetic))]
    public void ArithmeticPerDialect(string dialect, string cel, string expected) =>
        Sql(cel, dialect).Should().Be(expected);

    /// <summary>
    /// The quantity of an interval is bound in the parameterized conversion, an unsigned
    /// literal too, and written in the form a parameter takes (conformance SPEC.md,
    /// "Intervals"; the suite asserts it for a negative literal and an expression only).
    /// </summary>
    [Theory]
    [InlineData(TestDialects.PostgreSql, "birthday + ($1) * INTERVAL '1 MONTH' > DATE($2)")]
    [InlineData(TestDialects.MySql, "birthday + INTERVAL ? MONTH > DATE(?)")]
    [InlineData(TestDialects.Sqlite, "date(birthday, (?)||' months') > DATE(?)")]
    [InlineData(TestDialects.DuckDb, "birthday + INTERVAL ($1) MONTH > DATE($2)")]
    [InlineData(TestDialects.BigQuery, "birthday + INTERVAL @p1 MONTH > DATE(@p2)")]
    [InlineData(TestDialects.Spark, "birthday + (?) * INTERVAL 1 MONTH > DATE(?)")]
    [InlineData(OpenSearch, "DATE_ADD(birthday, INTERVAL ? MONTH) > DATE(?)")]
    public void IntervalQuantityIsBoundWhenParameterized(string dialect, string expected)
    {
        ConvertResult r = Cel2SqlConverter.ConvertParameterized(
            Env.Compile("birthday + interval(1, MONTH) > date(\"2000-01-01\")"),
            o => o.WithDialect(Dialect(dialect)));
        r.Sql.Should().Be(expected);
        r.Parameters.Should().Equal(1L, "2000-01-01");
    }

    /// <summary>The accessors of the declared types, as for a timestamp.</summary>
    [Theory]
    [InlineData(TestDialects.PostgreSql, "birthday.getDayOfMonth() == 0", "EXTRACT(DAY FROM birthday) - 1 = 0")]
    [InlineData(TestDialects.Sqlite, "fixed_time.getMinutes() == 30", "CAST(strftime('%M', fixed_time) AS INTEGER) = 30")]
    [InlineData(TestDialects.MySql, "scheduled_at.getMinutes() * 2 == 60", "EXTRACT(MINUTE FROM scheduled_at) * 2 = 60")]
    [InlineData(TestDialects.PostgreSql, "birthday.getMonth() * 2 == 0", "(EXTRACT(MONTH FROM birthday) - 1) * 2 = 0")]
    [InlineData(TestDialects.DuckDb, "fixed_time.getHours() == 8", "EXTRACT(HOUR FROM fixed_time) = 8")]
    [InlineData(TestDialects.PostgreSql, "scheduled_at.getSeconds() == 59", "FLOOR(EXTRACT(SECOND FROM scheduled_at)) = 59")]
    public void Accessors(string dialect, string cel, string expected) =>
        Sql(cel, dialect).Should().Be(expected);

    /// <summary>A date part is the unit of interval(), never a value in the SQL.</summary>
    [Theory]
    [InlineData("YEAR == MONTH")]
    [InlineData("[YEAR].size() == 1")]
    public void DatePartIsNotAValue(string cel)
    {
        var convert = () => Sql(cel, TestDialects.PostgreSql);
        convert.Should().Throw<ConversionException>().Which.UserMessage.Should().Be(ErrorMessages.InvalidArguments);
    }
}
