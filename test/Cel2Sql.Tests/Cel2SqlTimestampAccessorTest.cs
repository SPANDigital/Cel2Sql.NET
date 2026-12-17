using AwesomeAssertions;
using Cel2Sql.Cel;
using Cel2Sql.Errors;
using Xunit;

namespace Cel2Sql.Tests;

/// <summary>
/// The SQL of every CEL timestamp accessor on every dialect, with and without a time zone.
/// The values follow the CEL language definition: getMonth 0 to 11, getDate 1 to 31,
/// getDayOfMonth 0 to 30, getDayOfWeek 0 for Sunday, getDayOfYear from 0, getSeconds a
/// whole number, getMilliseconds 0 to 999.
/// </summary>
public class Cel2SqlTimestampAccessorTest
{
    private static readonly CelEnvironment Env = CelEnvironment.NewBuilder()
        .AddVariable("created_at", CelVarType.Timestamp)
        .AddVariable("age", CelVarType.Int)
        .Build();

    private static string Sql(string cel, string dialect) =>
        Cel2SqlConverter.Convert(Env.Compile(cel), o => o.WithDialect(TestDialects.Get(dialect)));

    private const string P = TestDialects.PostgreSql, M = TestDialects.MySql, L = TestDialects.Sqlite,
        D = TestDialects.DuckDb, B = TestDialects.BigQuery, S = TestDialects.Spark;

    // {0} is the timestamp, already converted to the zone where there is one.
    public static IEnumerable<object[]> Forms() => new[]
    {
        F("getFullYear", P, "EXTRACT(YEAR FROM {0})"), F("getFullYear", M, "EXTRACT(YEAR FROM {0})"),
        F("getFullYear", D, "EXTRACT(YEAR FROM {0})"), F("getFullYear", B, "EXTRACT(YEAR FROM {0})"),
        F("getFullYear", S, "EXTRACT(YEAR FROM {0})"), F("getFullYear", L, "CAST(strftime('%Y', {0}) AS INTEGER)"),

        F("getMonth", P, "EXTRACT(MONTH FROM {0}) - 1"), F("getMonth", M, "EXTRACT(MONTH FROM {0}) - 1"),
        F("getMonth", D, "EXTRACT(MONTH FROM {0}) - 1"), F("getMonth", B, "EXTRACT(MONTH FROM {0}) - 1"),
        F("getMonth", S, "EXTRACT(MONTH FROM {0}) - 1"), F("getMonth", L, "CAST(strftime('%m', {0}) AS INTEGER) - 1"),

        F("getDate", P, "EXTRACT(DAY FROM {0})"), F("getDate", M, "EXTRACT(DAY FROM {0})"),
        F("getDate", D, "EXTRACT(DAY FROM {0})"), F("getDate", B, "EXTRACT(DAY FROM {0})"),
        F("getDate", S, "EXTRACT(DAY FROM {0})"), F("getDate", L, "CAST(strftime('%d', {0}) AS INTEGER)"),

        F("getDayOfMonth", P, "EXTRACT(DAY FROM {0}) - 1"), F("getDayOfMonth", M, "EXTRACT(DAY FROM {0}) - 1"),
        F("getDayOfMonth", D, "EXTRACT(DAY FROM {0}) - 1"), F("getDayOfMonth", B, "EXTRACT(DAY FROM {0}) - 1"),
        F("getDayOfMonth", S, "EXTRACT(DAY FROM {0}) - 1"), F("getDayOfMonth", L, "CAST(strftime('%d', {0}) AS INTEGER) - 1"),

        F("getDayOfWeek", P, "EXTRACT(DOW FROM {0})"), F("getDayOfWeek", M, "DAYOFWEEK({0}) - 1"),
        F("getDayOfWeek", D, "EXTRACT(DOW FROM {0})"), F("getDayOfWeek", B, "(EXTRACT(DAYOFWEEK FROM {0}) - 1)"),
        F("getDayOfWeek", S, "(dayofweek({0}) - 1)"), F("getDayOfWeek", L, "CAST(strftime('%w', {0}) AS INTEGER)"),

        F("getDayOfYear", P, "EXTRACT(DOY FROM {0}) - 1"), F("getDayOfYear", M, "DAYOFYEAR({0}) - 1"),
        F("getDayOfYear", D, "EXTRACT(DOY FROM {0}) - 1"), F("getDayOfYear", B, "EXTRACT(DAYOFYEAR FROM {0}) - 1"),
        F("getDayOfYear", S, "EXTRACT(DOY FROM {0}) - 1"), F("getDayOfYear", L, "CAST(strftime('%j', {0}) AS INTEGER) - 1"),

        F("getHours", P, "EXTRACT(HOUR FROM {0})"), F("getHours", M, "EXTRACT(HOUR FROM {0})"),
        F("getHours", D, "EXTRACT(HOUR FROM {0})"), F("getHours", B, "EXTRACT(HOUR FROM {0})"),
        F("getHours", S, "EXTRACT(HOUR FROM {0})"), F("getHours", L, "CAST(strftime('%H', {0}) AS INTEGER)"),

        F("getMinutes", P, "EXTRACT(MINUTE FROM {0})"), F("getMinutes", M, "EXTRACT(MINUTE FROM {0})"),
        F("getMinutes", D, "EXTRACT(MINUTE FROM {0})"), F("getMinutes", B, "EXTRACT(MINUTE FROM {0})"),
        F("getMinutes", S, "EXTRACT(MINUTE FROM {0})"), F("getMinutes", L, "CAST(strftime('%M', {0}) AS INTEGER)"),

        F("getSeconds", P, "FLOOR(EXTRACT(SECOND FROM {0}))"), F("getSeconds", M, "EXTRACT(SECOND FROM {0})"),
        F("getSeconds", D, "EXTRACT(SECOND FROM {0})"), F("getSeconds", B, "EXTRACT(SECOND FROM {0})"),
        F("getSeconds", S, "second({0})"), F("getSeconds", L, "CAST(strftime('%S', {0}) AS INTEGER)"),

        F("getMilliseconds", P, "FLOOR(EXTRACT(MILLISECONDS FROM {0})) % 1000"),
        F("getMilliseconds", M, "EXTRACT(MICROSECOND FROM {0}) DIV 1000"),
        F("getMilliseconds", D, "EXTRACT(MILLISECONDS FROM {0}) % 1000"),
        F("getMilliseconds", B, "EXTRACT(MILLISECOND FROM {0})"),
        F("getMilliseconds", L, "CAST(substr(strftime('%f', {0}), 4) AS INTEGER)"),
    };

    private static object[] F(string accessor, string dialect, string form) => new object[] { accessor, dialect, form };

    [Theory]
    [MemberData(nameof(Forms))]
    public void AccessorWithoutAZone(string accessor, string dialect, string form) =>
        Sql($"created_at.{accessor}()", dialect).Should().Be(string.Format(form, "created_at"));

    [Theory]
    [MemberData(nameof(Forms))]
    public void AccessorWithAZone(string accessor, string dialect, string form)
    {
        if (dialect == L)
        {
            // SQLite has no time zone data: a zone is refused, never ignored.
            var e = Assert.Throws<ConversionException>(() => Sql($"created_at.{accessor}(\"Asia/Tokyo\")", dialect));
            e.UserMessage.Should().Contain("Unsupported");
            return;
        }
        string value = dialect == M
            ? "CONVERT_TZ(created_at, '+00:00', 'Asia/Tokyo')"
            : "created_at AT TIME ZONE 'Asia/Tokyo'";
        Sql($"created_at.{accessor}(\"Asia/Tokyo\")", dialect).Should().Be(string.Format(form, value));
    }

    [Theory]
    [InlineData(P, "EXTRACT(DOY FROM created_at AT TIME ZONE $1) - 1 = $2")]
    [InlineData(M, "DAYOFYEAR(CONVERT_TZ(created_at, '+00:00', ?)) - 1 = ?")]
    [InlineData(D, "EXTRACT(DOY FROM created_at AT TIME ZONE $1) - 1 = $2")]
    [InlineData(B, "EXTRACT(DAYOFYEAR FROM created_at AT TIME ZONE @p1) - 1 = @p2")]
    [InlineData(S, "EXTRACT(DOY FROM created_at AT TIME ZONE ?) - 1 = ?")]
    public void TheZoneIsBoundBeforeTheComparedValue(string dialect, string expected)
    {
        ConvertResult result = Cel2SqlConverter.ConvertParameterized(
            Env.Compile("created_at.getDayOfYear(\"Asia/Tokyo\") == 0"),
            o => o.WithDialect(TestDialects.Get(dialect)));
        result.Sql.Should().Be(expected);
        result.Parameters.Should().Equal("Asia/Tokyo", 0L);
    }

    /// <summary>
    /// Spark's EXTRACT(SECOND ...) keeps the fraction of a second; second() is the whole
    /// second that CEL's getSeconds() returns. The zone stays a bound parameter, bound before
    /// the compared value.
    /// </summary>
    [Fact]
    public void SparkGetSecondsIsSecond()
    {
        Sql("created_at.getSeconds() == 45", S).Should().Be("second(created_at) = 45");
        Sql("created_at.getSeconds(\"Asia/Tokyo\") == 7", S)
            .Should().Be("second(created_at AT TIME ZONE 'Asia/Tokyo') = 7");
        ConvertResult result = Cel2SqlConverter.ConvertParameterized(
            Env.Compile("created_at.getSeconds(\"Asia/Tokyo\") == 7"),
            o => o.WithDialect(TestDialects.Get(S)));
        result.Sql.Should().Be("second(created_at AT TIME ZONE ?) = ?");
        result.Parameters.Should().Equal("Asia/Tokyo", 7L);
    }

    [Fact]
    public void SparkRefusesGetMilliseconds()
    {
        // Spark's EXTRACT has no millisecond field, so no form is known to be right.
        var e = Assert.Throws<ConversionException>(() => Sql("created_at.getMilliseconds()", S));
        e.UserMessage.Should().Contain("Unsupported");
        Assert.Throws<ConversionException>(() => Sql("created_at.getMilliseconds(\"Asia/Tokyo\")", S));
    }

    /// <summary>
    /// A form with an operator at its top level needs no parentheses beside a comparison and
    /// gets them inside arithmetic. A form without one never gets them.
    /// </summary>
    [Theory]
    [InlineData(P, "created_at.getMonth() == 11", "EXTRACT(MONTH FROM created_at) - 1 = 11")]
    [InlineData(P, "created_at.getMonth() * 2 == 4", "(EXTRACT(MONTH FROM created_at) - 1) * 2 = 4")]
    [InlineData(P, "age - created_at.getMonth() == 4", "age - (EXTRACT(MONTH FROM created_at) - 1) = 4")]
    [InlineData(P, "-created_at.getDayOfYear() == -1", "-(EXTRACT(DOY FROM created_at) - 1) = -1")]
    [InlineData(P, "created_at.getMilliseconds() + 1 == 124", "(FLOOR(EXTRACT(MILLISECONDS FROM created_at)) % 1000) + 1 = 124")]
    [InlineData(P, "created_at.getHours() * 2 == 4", "EXTRACT(HOUR FROM created_at) * 2 = 4")]
    [InlineData(P, "created_at.getDayOfWeek() * 2 == 4", "EXTRACT(DOW FROM created_at) * 2 = 4")]
    [InlineData(M, "created_at.getDayOfWeek() * 2 == 4", "(DAYOFWEEK(created_at) - 1) * 2 = 4")]
    [InlineData(M, "created_at.getMilliseconds() * 2 == 4", "(EXTRACT(MICROSECOND FROM created_at) DIV 1000) * 2 = 4")]
    [InlineData(D, "created_at.getMilliseconds() * 2 == 4", "(EXTRACT(MILLISECONDS FROM created_at) % 1000) * 2 = 4")]
    [InlineData(L, "created_at.getMonth() * 2 == 4", "(CAST(strftime('%m', created_at) AS INTEGER) - 1) * 2 = 4")]
    [InlineData(B, "created_at.getDayOfWeek() * 2 == 4", "(EXTRACT(DAYOFWEEK FROM created_at) - 1) * 2 = 4")]
    [InlineData(S, "created_at.getSeconds() * 2 == 4", "second(created_at) * 2 = 4")]
    [InlineData(S, "age - created_at.getSeconds(\"Asia/Tokyo\") == 4", "age - second(created_at AT TIME ZONE 'Asia/Tokyo') = 4")]
    public void ParenthesesInsideArithmetic(string dialect, string cel, string expected) =>
        Sql(cel, dialect).Should().Be(expected);
}
