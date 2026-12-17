using System.Data.Common;
using AwesomeAssertions;
using Cel2Sql.Cel;
using Cel2Sql.Errors;
using Cel2Sql.IntegrationTests.Fixtures;
using Xunit;

namespace Cel2Sql.IntegrationTests;

/// <summary>
/// Runs every CEL timestamp accessor on a real engine and compares the rows selected with
/// what the CEL language definition gives: getMonth 0 to 11, getDate 1 to 31, getDayOfMonth
/// 0 to 30, getDayOfWeek 0 for Sunday, getDayOfYear from 0, getSeconds a whole number,
/// getMilliseconds 0 to 999. Also covers <c>string(bool)</c> and <c>int(bool)</c> of a NULL.
///
/// The table <c>accessor_probe</c> has three rows chosen so that a wrong base, a kept
/// fraction or a dropped zone selects different rows:
/// <list type="number">
/// <item>2024-03-08 15:25:07.123 UTC, a Friday with a fraction of a second; in Tokyo it is
/// Saturday the 9th, 00:25. <c>flag</c> is true.</item>
/// <item>2023-12-31 20:00:00 UTC, a Sunday; in Tokyo it is Monday 1 January 2024, 05:00: the
/// year, the month and the day all change. <c>flag</c> is false.</item>
/// <item>2024-02-29 23:59:59 UTC, a Thursday in a leap year; in Tokyo it is Friday 1 March.
/// <c>flag</c> is NULL.</item>
/// </list>
/// </summary>
public abstract class TimestampAccessorTestBase
{
    private const string Zone = "Asia/Tokyo";

    private static readonly CelEnvironment Env = CelEnvironment.NewBuilder()
        .AddVariable("ts", CelVarType.Timestamp)
        .AddVariable("flag", CelVarType.Bool)
        .AddFunction("int", "bool_to_int", CelVarType.Int, CelVarType.Bool)
        .Build();

    /// <summary>accessor -> its value on rows 1, 2 and 3, in UTC.</summary>
    private static readonly (string Accessor, int[] Values)[] InUtc =
    {
        ("getFullYear", new[] { 2024, 2023, 2024 }),
        ("getMonth", new[] { 2, 11, 1 }),
        ("getDate", new[] { 8, 31, 29 }),
        ("getDayOfMonth", new[] { 7, 30, 28 }),
        ("getDayOfWeek", new[] { 5, 0, 4 }),
        ("getDayOfYear", new[] { 67, 364, 59 }),
        ("getHours", new[] { 15, 20, 23 }),
        ("getMinutes", new[] { 25, 0, 59 }),
        ("getSeconds", new[] { 7, 0, 59 }),
        ("getMilliseconds", new[] { 123, 0, 0 }),
    };

    /// <summary>The same in Asia/Tokyo, nine hours ahead.</summary>
    private static readonly (string Accessor, int[] Values)[] InTokyo =
    {
        ("getFullYear", new[] { 2024, 2024, 2024 }),
        ("getMonth", new[] { 2, 0, 2 }),
        ("getDate", new[] { 9, 1, 1 }),
        ("getDayOfMonth", new[] { 8, 0, 0 }),
        ("getDayOfWeek", new[] { 6, 1, 5 }),
        ("getDayOfYear", new[] { 68, 0, 60 }),
        ("getHours", new[] { 0, 5, 8 }),
        ("getMinutes", new[] { 25, 0, 59 }),
        ("getSeconds", new[] { 7, 0, 59 }),
        ("getMilliseconds", new[] { 123, 0, 0 }),
    };

    private readonly IDialectFixture _fixture;

    protected TimestampAccessorTestBase(IDialectFixture fixture, params string[] setup)
    {
        _fixture = fixture;
        Execute("DROP TABLE IF EXISTS accessor_probe");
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

    private void AssertSelects(string cel, bool parameterized, params int[] expectedIds)
    {
        var ast = Env.Compile(cel);
        var ids = new SortedSet<int>();
        string where;
        DbCommand cmd;
        if (parameterized)
        {
            ConvertResult result = Cel2SqlConverter.ConvertParameterized(ast, o => o.WithDialect(_fixture.Dialect));
            where = result.Sql;
            cmd = _fixture.BuildParamCommand("SELECT id FROM accessor_probe WHERE " + where, result.Parameters);
        }
        else
        {
            where = Cel2SqlConverter.Convert(ast, o => o.WithDialect(_fixture.Dialect));
            cmd = _fixture.Connection.CreateCommand();
            cmd.CommandText = "SELECT id FROM accessor_probe WHERE " + where;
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

    private void AssertAccessors((string Accessor, int[] Values)[] expected, string argument)
    {
        foreach ((string accessor, int[] values) in expected)
        {
            foreach (int value in values.Distinct())
            {
                int[] ids = Enumerable.Range(1, 3).Where(id => values[id - 1] == value).ToArray();
                AssertSelects($"ts.{accessor}({argument}) == {value}", false, ids);
                AssertSelects($"ts.{accessor}({argument}) == {value}", true, ids);
            }
        }
    }

    /// <summary>Every accessor, without a zone, selects the rows CEL selects.</summary>
    protected void AssertAccessorsInUtc() => AssertAccessors(InUtc, "");

    /// <summary>Every accessor, with a zone, selects the rows CEL selects.</summary>
    protected void AssertAccessorsInTokyo() => AssertAccessors(InTokyo, "\"" + Zone + "\"");

    /// <summary>
    /// An accessor written with an operator at its top level (<c>... - 1</c>,
    /// <c>... % 1000</c>) is parenthesised inside arithmetic.
    /// </summary>
    protected void AssertAccessorsInsideArithmetic()
    {
        AssertSelects("ts.getMonth() * 2 == 4", false, 1);
        AssertSelects("10 - ts.getMonth() == 8", false, 1);
        AssertSelects("ts.getDayOfMonth() * 2 == 14", false, 1);
        AssertSelects("ts.getDayOfYear() * 2 == 134", false, 1);
        AssertSelects("ts.getDayOfWeek() * 2 == 10", false, 1);
        AssertSelects("10 - ts.getDayOfWeek() == 5", false, 1);
        AssertSelects("ts.getMilliseconds() * 2 == 246", false, 1);
        AssertSelects("-ts.getMonth() == -11", false, 2);
    }

    /// <summary>
    /// <c>string(null)</c> and <c>int(null)</c> fail in CEL, so row 3 is never selected.
    /// </summary>
    protected void AssertNullBooleanIsNotSelected()
    {
        AssertSelects("string(flag) == \"true\"", false, 1);
        AssertSelects("string(flag) == \"false\"", false, 2);
        AssertSelects("string(flag) != \"true\"", false, 2);
        AssertSelects("string(flag) != \"false\"", false, 1);
        AssertSelects("int(flag) == 0", false, 2);
        AssertSelects("int(flag) != 1", false, 2);
    }

    protected void AssertZoneIsRefused()
    {
        var ast = Env.Compile($"ts.getHours(\"{Zone}\") == 0");
        Assert.Throws<ConversionException>(() => Cel2SqlConverter.Convert(ast, o => o.WithDialect(_fixture.Dialect)));
    }
}

public sealed class PostgresTimestampAccessorTest : TimestampAccessorTestBase, IClassFixture<PostgresFixture>
{
    public PostgresTimestampAccessorTest(PostgresFixture fixture) : base(fixture,
        "CREATE TABLE accessor_probe (id INTEGER PRIMARY KEY, ts TIMESTAMPTZ NOT NULL, flag BOOLEAN)",
        "INSERT INTO accessor_probe VALUES (1, '2024-03-08 15:25:07.123+00', TRUE), (2, '2023-12-31 20:00:00+00', FALSE), (3, '2024-02-29 23:59:59+00', NULL)")
    { }

    [Fact] public void AccessorsInUtc() => AssertAccessorsInUtc();
    [Fact] public void AccessorsInTokyo() => AssertAccessorsInTokyo();
    [Fact] public void AccessorsInsideArithmetic() => AssertAccessorsInsideArithmetic();
    [Fact] public void NullBooleanIsNotSelected() => AssertNullBooleanIsNotSelected();
}

public sealed class MySqlTimestampAccessorTest : TimestampAccessorTestBase, IClassFixture<MySqlFixture>
{
    public MySqlTimestampAccessorTest(MySqlFixture fixture) : base(fixture,
        "CREATE TABLE accessor_probe (id INTEGER PRIMARY KEY, ts DATETIME(3) NOT NULL, flag BOOLEAN)",
        "INSERT INTO accessor_probe VALUES (1, '2024-03-08 15:25:07.123', TRUE), (2, '2023-12-31 20:00:00', FALSE), (3, '2024-02-29 23:59:59', NULL)")
    { }

    [Fact] public void AccessorsInUtc() => AssertAccessorsInUtc();
    [Fact] public void AccessorsInTokyo() => AssertAccessorsInTokyo();
    [Fact] public void AccessorsInsideArithmetic() => AssertAccessorsInsideArithmetic();
    [Fact] public void NullBooleanIsNotSelected() => AssertNullBooleanIsNotSelected();
}

public sealed class SqliteTimestampAccessorTest : TimestampAccessorTestBase, IClassFixture<SqliteFixture>
{
    public SqliteTimestampAccessorTest(SqliteFixture fixture) : base(fixture,
        "CREATE TABLE accessor_probe (id INTEGER PRIMARY KEY, ts TEXT NOT NULL, flag INTEGER)",
        "INSERT INTO accessor_probe VALUES (1, '2024-03-08 15:25:07.123', 1), (2, '2023-12-31 20:00:00', 0), (3, '2024-02-29 23:59:59', NULL)")
    { }

    [Fact] public void AccessorsInUtc() => AssertAccessorsInUtc();
    [Fact] public void AccessorsInsideArithmetic() => AssertAccessorsInsideArithmetic();
    [Fact] public void NullBooleanIsNotSelected() => AssertNullBooleanIsNotSelected();

    /// <summary>SQLite has no time zone data: a zone is refused, never ignored.</summary>
    [Fact] public void ZoneIsRefused() => AssertZoneIsRefused();
}

public sealed class DuckDbTimestampAccessorTest : TimestampAccessorTestBase, IClassFixture<DuckDbFixture>
{
    public DuckDbTimestampAccessorTest(DuckDbFixture fixture) : base(fixture,
        "SET TimeZone = 'UTC'",
        "CREATE TABLE accessor_probe (id INTEGER PRIMARY KEY, ts TIMESTAMPTZ NOT NULL, flag BOOLEAN)",
        "INSERT INTO accessor_probe VALUES (1, '2024-03-08 15:25:07.123+00', TRUE), (2, '2023-12-31 20:00:00+00', FALSE), (3, '2024-02-29 23:59:59+00', NULL)")
    { }

    [Fact] public void AccessorsInUtc() => AssertAccessorsInUtc();
    [Fact] public void AccessorsInTokyo() => AssertAccessorsInTokyo();
    [Fact] public void AccessorsInsideArithmetic() => AssertAccessorsInsideArithmetic();
    [Fact] public void NullBooleanIsNotSelected() => AssertNullBooleanIsNotSelected();
}
