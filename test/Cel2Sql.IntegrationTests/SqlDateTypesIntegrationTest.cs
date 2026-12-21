using System.Data.Common;
using AwesomeAssertions;
using Cel2Sql.Cel;
using Cel2Sql.Errors;
using Cel2Sql.IntegrationTests.Fixtures;
using Xunit;

namespace Cel2Sql.IntegrationTests;

/// <summary>
/// Runs, on a real engine, the SQL date and time types of <see cref="SqlTypes"/>
/// (<see cref="CelEnvironmentBuilder.AddSqlDateTypes"/>) in the forms the conformance suite's
/// sql-datetime cases do not have: every constructor, comparisons, arithmetic with an interval
/// for each type, a quantity that is not a literal, and a datetime in a named zone. Each check
/// runs with inline SQL and with bound parameters.
///
/// The table <c>date_probe</c> has four rows:
/// <list type="table">
/// <item>1: birthday 1994-05-17, time 08:30:00, datetime 2024-01-15 09:30:00, created 2024-01-01 10:00:00 UTC, n 1.</item>
/// <item>2: birthday 2007-03-02, time 17:45:10, datetime 2024-03-01 18:00:00, created 2024-01-01 00:30:00 UTC, n 2.</item>
/// <item>3: birthday 1979-11-30, time 12:00:00, datetime 2023-12-31 23:59:59, created 2023-12-31 23:30:00 UTC, n -1.</item>
/// <item>4: all NULL but the id.</item>
/// </list>
/// </summary>
public abstract class SqlDateTypesTestBase
{
    private static readonly CelEnvironment Env = CelEnvironment.NewBuilder()
        .AddSqlDateTypes()
        .AddVariable("birthday", SqlTypes.Date)
        .AddVariable("fixed_time", SqlTypes.Time)
        .AddVariable("scheduled_at", SqlTypes.DateTime)
        .AddVariable("created_at", CelVarType.Timestamp)
        .AddVariable("n", CelVarType.Int)
        .Build();

    private readonly IDialectFixture _fixture;

    protected SqlDateTypesTestBase(IDialectFixture fixture, params string[] setup)
    {
        _fixture = fixture;
        Execute("DROP TABLE IF EXISTS date_probe");
        foreach (string sql in setup)
        {
            Execute(sql);
        }
    }

    private void Execute(string sql)
    {
        using DbCommand cmd = _fixture.Connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    protected void AssertSelects(string cel, params int[] expectedIds)
    {
        CelAst ast = Env.Compile(cel);
        foreach (bool parameterized in new[] { false, true })
        {
            var ids = new SortedSet<int>();
            string where;
            DbCommand cmd;
            if (parameterized)
            {
                ConvertResult result = Cel2SqlConverter.ConvertParameterized(ast, o => o.WithDialect(_fixture.Dialect));
                where = result.Sql;
                cmd = _fixture.BuildParamCommand("SELECT id FROM date_probe WHERE " + where, result.Parameters);
            }
            else
            {
                where = Cel2SqlConverter.Convert(ast, o => o.WithDialect(_fixture.Dialect));
                cmd = _fixture.Connection.CreateCommand();
                cmd.CommandText = "SELECT id FROM date_probe WHERE " + where;
            }
            using (cmd)
            using (DbDataReader reader = cmd.ExecuteReader())
            {
                while (reader.Read())
                {
                    ids.Add(Convert.ToInt32(reader.GetValue(0)));
                }
            }
            ids.Should().BeEquivalentTo(expectedIds, $"CEL '{cel}' -> SQL '{where}' (parameterized: {parameterized})");
        }
    }

    protected void AssertUnsupported(string cel)
    {
        CelAst ast = Env.Compile(cel);
        var convert = () => Cel2SqlConverter.Convert(ast, o => o.WithDialect(_fixture.Dialect));
        convert.Should().Throw<ConversionException>().Which.UserMessage.Should().Be(ErrorMessages.UnsupportedDialectFeature);
        var parameterized = () => Cel2SqlConverter.ConvertParameterized(ast, o => o.WithDialect(_fixture.Dialect));
        parameterized.Should().Throw<ConversionException>();
    }

    /// <summary>date(s), comparisons between dates, and the date accessors.</summary>
    [Fact]
    public void Dates()
    {
        AssertSelects("birthday > date(\"1990-01-01\")", 1, 2);
        AssertSelects("birthday >= date(\"1994-05-17\") && birthday <= date(\"1994-05-17\")", 1);
        AssertSelects("birthday < date(\"1990-01-01\") || birthday == date(\"2007-03-02\")", 2, 3);
        AssertSelects("birthday.getFullYear() == 1994", 1);
        AssertSelects("birthday.getMonth() == 10", 3);
        AssertSelects("birthday.getDayOfMonth() == 1", 2);
        AssertSelects("birthday < current_date()", 1, 2, 3);
    }

    /// <summary>A date plus or minus an interval, the quantity a literal or a column.</summary>
    [Fact]
    public void DateArithmetic()
    {
        AssertSelects("birthday + interval(1, MONTH) > date(\"2000-01-01\")", 2);
        AssertSelects("birthday - interval(20, YEAR) < date(\"1960-01-01\")", 3);
        AssertSelects("birthday + interval(n, YEAR) > date(\"2008-01-01\")", 2);
        AssertSelects("birthday - interval(n, DAY) == date(\"1979-12-01\")", 3);
        AssertSelects("birthday + interval(-1, DAY) == date(\"1994-05-16\")", 1);
    }

    /// <summary>time(s), a time plus an interval, and getMinutes().</summary>
    [Fact]
    public void Times()
    {
        AssertSelects("fixed_time > time(\"12:00:00\")", 2);
        AssertSelects("fixed_time.getMinutes() == 45", 2);
        AssertSelects("fixed_time.getHours() == 17 && fixed_time.getSeconds() == 10", 2);
        AssertSelects("fixed_time + interval(30, MINUTE) == time(\"09:00:00\")", 1);
        AssertSelects("fixed_time - interval(2, HOUR) < time(\"07:00:00\")", 1);
    }

    /// <summary>datetime(s), datetime(date, time), arithmetic and the accessors.</summary>
    [Fact]
    public void DateTimes()
    {
        AssertSelects("scheduled_at.getMonth() == 0", 1);
        AssertSelects("scheduled_at.getMinutes() == 59", 3);
        AssertSelects("scheduled_at.getHours() == 23 && scheduled_at.getSeconds() == 59", 3);
        AssertSelects("scheduled_at.getFullYear() == 2023", 3);
        AssertSelects("scheduled_at - interval(1, DAY) < datetime(\"2024-01-01 00:00:00\")", 3);
        AssertSelects("scheduled_at + interval(2, HOUR) > datetime(\"2024-03-01 19:00:00\")", 2);
        AssertSelects("scheduled_at == datetime(date(\"2024-01-15\"), time(\"09:30:00\"))", 1);
    }

    /// <summary>A timestamp plus or minus an interval.</summary>
    [Fact]
    public void TimestampArithmetic()
    {
        AssertSelects("created_at + interval(1, HOUR) > timestamp(\"2024-01-01T10:30:00Z\")", 1);
        AssertSelects("created_at - interval(1, DAY) < timestamp(\"2023-12-31T00:00:00Z\")", 3);
    }
}

public sealed class PostgresSqlDateTypesTest : SqlDateTypesTestBase, IClassFixture<PostgresFixture>
{
    public PostgresSqlDateTypesTest(PostgresFixture fixture) : base(fixture,
        "CREATE TABLE date_probe (id INTEGER PRIMARY KEY, birthday DATE, fixed_time TIME, scheduled_at TIMESTAMP, created_at TIMESTAMPTZ, n BIGINT)",
        "INSERT INTO date_probe VALUES "
            + "(1, '1994-05-17', '08:30:00', '2024-01-15 09:30:00', '2024-01-01 10:00:00+00', 1), "
            + "(2, '2007-03-02', '17:45:10', '2024-03-01 18:00:00', '2024-01-01 00:30:00+00', 2), "
            + "(3, '1979-11-30', '12:00:00', '2023-12-31 23:59:59', '2023-12-31 23:30:00+00', -1), "
            + "(4, NULL, NULL, NULL, NULL, NULL)")
    { }

    /// <summary>make_date, and AT TIME ZONE for a datetime in a zone and for now.</summary>
    [Fact]
    public void PartsAndZones()
    {
        AssertSelects("birthday == date(1994, 5, 17)", 1);
        AssertSelects("timestamp(scheduled_at, \"Asia/Tokyo\") == timestamp(\"2024-01-15T00:30:00Z\")", 1);
        AssertSelects("scheduled_at < current_datetime(\"UTC\")", 1, 2, 3);
    }
}

public sealed class MySqlSqlDateTypesTest : SqlDateTypesTestBase, IClassFixture<MySqlFixture>
{
    public MySqlSqlDateTypesTest(MySqlFixture fixture) : base(fixture,
        "CREATE TABLE date_probe (id INTEGER PRIMARY KEY, birthday DATE, fixed_time TIME, scheduled_at DATETIME, created_at DATETIME(6), n BIGINT)",
        "INSERT INTO date_probe VALUES "
            + "(1, '1994-05-17', '08:30:00', '2024-01-15 09:30:00', '2024-01-01 10:00:00', 1), "
            + "(2, '2007-03-02', '17:45:10', '2024-03-01 18:00:00', '2024-01-01 00:30:00', 2), "
            + "(3, '1979-11-30', '12:00:00', '2023-12-31 23:59:59', '2023-12-31 23:30:00', -1), "
            + "(4, NULL, NULL, NULL, NULL, NULL)")
    { }

    /// <summary>CONVERT_TZ for a datetime in a zone and for now; MySQL has no make_date.</summary>
    [Fact]
    public void PartsAndZones()
    {
        AssertUnsupported("birthday == date(1994, 5, 17)");
        AssertSelects("timestamp(scheduled_at, \"Asia/Tokyo\") == timestamp(\"2024-01-15T00:30:00Z\")", 1);
        AssertSelects("scheduled_at < current_datetime(\"UTC\")", 1, 2, 3);
    }
}

public sealed class SqliteSqlDateTypesTest : SqlDateTypesTestBase, IClassFixture<SqliteFixture>
{
    public SqliteSqlDateTypesTest(SqliteFixture fixture) : base(fixture,
        "CREATE TABLE date_probe (id INTEGER PRIMARY KEY, birthday TEXT, fixed_time TEXT, scheduled_at TEXT, created_at TEXT, n INTEGER)",
        "INSERT INTO date_probe VALUES "
            + "(1, '1994-05-17', '08:30:00', '2024-01-15 09:30:00', '2024-01-01 10:00:00', 1), "
            + "(2, '2007-03-02', '17:45:10', '2024-03-01 18:00:00', '2024-01-01 00:30:00', 2), "
            + "(3, '1979-11-30', '12:00:00', '2023-12-31 23:59:59', '2023-12-31 23:30:00', -1), "
            + "(4, NULL, NULL, NULL, NULL, NULL)")
    { }

    /// <summary>A date from its parts with printf; SQLite has no time zone data.</summary>
    [Fact]
    public void PartsAndZones()
    {
        AssertSelects("birthday == date(1994, 5, 17)", 1);
        AssertUnsupported("timestamp(scheduled_at, \"Asia/Tokyo\") == timestamp(\"2024-01-15T00:30:00Z\")");
        AssertUnsupported("scheduled_at < current_datetime(\"UTC\")");
    }
}

public sealed class DuckDbSqlDateTypesTest : SqlDateTypesTestBase, IClassFixture<DuckDbFixture>
{
    public DuckDbSqlDateTypesTest(DuckDbFixture fixture) : base(fixture,
        "CREATE TABLE date_probe (id INTEGER PRIMARY KEY, birthday DATE, fixed_time TIME, scheduled_at TIMESTAMP, created_at TIMESTAMPTZ, n BIGINT)",
        "INSERT INTO date_probe VALUES "
            + "(1, '1994-05-17', '08:30:00', '2024-01-15 09:30:00', '2024-01-01 10:00:00+00', 1), "
            + "(2, '2007-03-02', '17:45:10', '2024-03-01 18:00:00', '2024-01-01 00:30:00+00', 2), "
            + "(3, '1979-11-30', '12:00:00', '2023-12-31 23:59:59', '2023-12-31 23:30:00+00', -1), "
            + "(4, NULL, NULL, NULL, NULL, NULL)")
    { }

    /// <summary>make_date, and AT TIME ZONE for a datetime in a zone and for now.</summary>
    [Fact]
    public void PartsAndZones()
    {
        AssertSelects("birthday == date(1994, 5, 17)", 1);
        AssertSelects("timestamp(scheduled_at, \"Asia/Tokyo\") == timestamp(\"2024-01-15T00:30:00Z\")", 1);
        AssertSelects("scheduled_at < current_datetime(\"UTC\")", 1, 2, 3);
    }
}
