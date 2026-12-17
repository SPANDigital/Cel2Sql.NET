using System.Data.Common;
using AwesomeAssertions;
using Cel2Sql.Cel;
using Cel2Sql.IntegrationTests.Fixtures;
using Xunit;

namespace Cel2Sql.IntegrationTests;

/// <summary>
/// Runs on real engines the SQL forms that depend on the argument's checked type or on what
/// the dialect can express: <c>int(bool)</c>, <c>string(bool)</c>, the character length of a
/// string with a multi-byte character, and timestamp accessors with a time zone.
/// Uses the shared <c>test_data</c> table: rows 1, 3, 4 and 5 are adults; row 6
/// (<c>aardvark</c>) was created at 2024-02-29 23:59:59 UTC, which is Friday
/// 2024-03-01 08:59:59 in Tokyo.
/// </summary>
public abstract class BoolCastTimeZoneTestBase
{
    private static readonly CelEnvironment Env = CelEnvironment.NewBuilder()
        .AddVariable("name", CelVarType.String)
        .AddVariable("age", CelVarType.Int)
        .AddVariable("adult", CelVarType.Bool)
        .AddVariable("created_at", CelVarType.Timestamp)
        .AddFunction("int", "bool_to_int", CelVarType.Int, CelVarType.Bool)
        .Build();

    private readonly IDialectFixture _fixture;

    protected BoolCastTimeZoneTestBase(IDialectFixture fixture) => _fixture = fixture;

    protected void AssertSelects(string cel, params int[] expectedIds)
    {
        string where = Cel2SqlConverter.Convert(Env.Compile(cel), o => o.WithDialect(_fixture.Dialect));
        var ids = new SortedSet<int>();
        using DbCommand cmd = _fixture.Connection.CreateCommand();
        cmd.CommandText = "SELECT id FROM test_data WHERE " + where;
        using DbDataReader reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            ids.Add(Convert.ToInt32(reader.GetValue(0)));
        }
        ids.Should().BeEquivalentTo(expectedIds, $"CEL '{cel}' -> SQL '{where}'");
    }

    protected void AssertBoolCasts()
    {
        AssertSelects("int(adult) == 1", 1, 3, 4, 5);
        AssertSelects("int(adult) == 0", 2, 6);
        AssertSelects("int(age > 18) == 1", 1, 3, 4, 5);
        AssertSelects("string(adult) == \"true\"", 1, 3, 4, 5);
        AssertSelects("string(adult) == \"false\"", 2, 6);
        AssertSelects("string(age > 18) == \"true\"", 1, 3, 4, 5);
    }
}

public sealed class PostgresBoolCastTest : BoolCastTimeZoneTestBase, IClassFixture<PostgresFixture>
{
    public PostgresBoolCastTest(PostgresFixture fixture) : base(fixture) { }

    [Fact]
    public void BoolCasts() => AssertBoolCasts();
}

public sealed class DuckDbBoolCastTest : BoolCastTimeZoneTestBase, IClassFixture<DuckDbFixture>
{
    public DuckDbBoolCastTest(DuckDbFixture fixture) : base(fixture) { }

    [Fact]
    public void BoolCasts() => AssertBoolCasts();
}

public sealed class SqliteBoolCastTest : BoolCastTimeZoneTestBase, IClassFixture<SqliteFixture>
{
    public SqliteBoolCastTest(SqliteFixture fixture) : base(fixture) { }

    [Fact]
    public void BoolCasts() => AssertBoolCasts();
}

public sealed class MySqlBoolCastTimeZoneTest : BoolCastTimeZoneTestBase, IClassFixture<MySqlFixture>
{
    public MySqlBoolCastTimeZoneTest(MySqlFixture fixture) : base(fixture) { }

    [Fact]
    public void BoolCasts() => AssertBoolCasts();

    [Fact]
    public void SizeCountsCharactersNotBytes()
    {
        // 'zoë' is three characters and four bytes in utf8mb4.
        AssertSelects("size(\"zoë\") == 3", 1, 2, 3, 4, 5, 6);
        AssertSelects("size(name + \"ë\") == 4", 2, 5);
    }

    [Theory]
    [InlineData("getFullYear", 2024)]
    [InlineData("getDate", 1)]
    [InlineData("getHours", 8)]
    [InlineData("getMinutes", 59)]
    [InlineData("getSeconds", 59)]
    public void AccessorInTokyo(string accessor, int expected) =>
        AssertSelects($"name == \"aardvark\" && created_at.{accessor}(\"Asia/Tokyo\") == {expected}", 6);

    /// <summary>
    /// getMonth, getDayOfMonth and getDayOfWeek are compared with their own UTC value, not
    /// with a constant: the zone moves row 6 from Thursday 29 February to Friday 1 March.
    /// Their absolute values on MySQL are a separate matter from the time zone (the month and
    /// the day of the month are not yet zero-based, and the day-of-week formula is off by
    /// one), and getDayOfYear is not valid MySQL with or without a zone.
    /// </summary>
    [Theory]
    [InlineData("created_at.getMonth(\"Asia/Tokyo\") == created_at.getMonth() + 1")]
    [InlineData("created_at.getDayOfMonth(\"Asia/Tokyo\") == created_at.getDayOfMonth() - 28")]
    [InlineData("created_at.getDayOfWeek(\"Asia/Tokyo\") == created_at.getDayOfWeek() + 1")]
    public void AccessorMovesWithTheZone(string condition) =>
        AssertSelects("name == \"aardvark\" && " + condition, 6);

    [Fact]
    public void TheZoneChangesTheResult()
    {
        // In UTC the same instant is still the 29th of February, 23 hours.
        AssertSelects("name == \"aardvark\" && created_at.getDate() == 29", 6);
        AssertSelects("name == \"aardvark\" && created_at.getHours() == 23", 6);
        AssertSelects("created_at.getHours(\"Asia/Tokyo\") == 19", 1);
    }
}
