using System.Data.Common;
using AwesomeAssertions;
using Cel2Sql.Cel;
using Cel2Sql.IntegrationTests.Fixtures;
using Xunit;

namespace Cel2Sql.IntegrationTests;

/// <summary>
/// Runs <c>size()</c> of bytes on a real engine: of a bytes column, and of bytes literals,
/// which have nothing else to give them a type inside <c>size()</c> and so must be written as
/// binary values by themselves. Each check runs with inline SQL and with bound parameters.
///
/// The table <c>bytes_probe</c> has five rows:
/// <list type="number">
/// <item><c>zoë</c> in UTF-8: three characters in four bytes.</item>
/// <item><c>test</c>: four ASCII bytes.</item>
/// <item>No bytes.</item>
/// <item>A zero byte, a quote and a backslash: three bytes.</item>
/// <item>NULL.</item>
/// </list>
/// </summary>
public abstract class BytesSizeTestBase
{
    private static readonly CelEnvironment Env = CelEnvironment.NewBuilder()
        .AddVariable("data", CelVarType.Bytes)
        .Build();

    private static readonly int[] AllRows = { 1, 2, 3, 4, 5 };

    private readonly IDialectFixture _fixture;

    protected BytesSizeTestBase(IDialectFixture fixture, params string[] setup)
    {
        _fixture = fixture;
        Execute("DROP TABLE IF EXISTS bytes_probe");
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

    private void AssertSelects(string cel, params int[] expectedIds)
    {
        foreach (bool parameterized in new[] { false, true })
        {
            var ast = Env.Compile(cel);
            var ids = new SortedSet<int>();
            string where;
            DbCommand cmd;
            if (parameterized)
            {
                ConvertResult result = Cel2SqlConverter.ConvertParameterized(ast, o => o.WithDialect(_fixture.Dialect));
                where = result.Sql;
                cmd = _fixture.BuildParamCommand("SELECT id FROM bytes_probe WHERE " + where, result.Parameters);
            }
            else
            {
                where = Cel2SqlConverter.Convert(ast, o => o.WithDialect(_fixture.Dialect));
                cmd = _fixture.Connection.CreateCommand();
                cmd.CommandText = "SELECT id FROM bytes_probe WHERE " + where;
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

    /// <summary>size() of a bytes column counts its bytes, not its characters.</summary>
    protected void AssertSizeOfAColumn()
    {
        AssertSelects("size(data) == 4", 1, 2);
        AssertSelects("size(data) == 3", 4);
        AssertSelects("size(data) == 0", 3);
        AssertSelects("data.size() == 4", 1, 2);
        AssertSelects("size(data) == size(b\"test\")", 1, 2);
    }

    /// <summary>
    /// size() of a bytes literal counts its bytes: escapes, UTF-8 text, a quote, a backslash
    /// and a zero byte each count as what they are, and not as the characters of an escape.
    /// </summary>
    protected void AssertSizeOfALiteral()
    {
        AssertSelects("size(b\"\\xc3\\xab\") == 2", AllRows);
        AssertSelects("size(b\"\\xc3\\xab\") == 6");
        AssertSelects("size(b\"zoë\") == 4", AllRows);
        AssertSelects("size(b\"zoë\") == 3");
        AssertSelects("size(b\"'a\\\\\\x00\") == 4", AllRows);
        AssertSelects("size(b\"\") == 0", AllRows);
    }
}

public sealed class PostgresBytesSizeTest : BytesSizeTestBase, IClassFixture<PostgresFixture>
{
    public PostgresBytesSizeTest(PostgresFixture fixture) : base(fixture,
        "CREATE TABLE bytes_probe (id INTEGER PRIMARY KEY, data BYTEA)",
        "INSERT INTO bytes_probe VALUES (1, '\\x7a6fc3ab'), (2, '\\x74657374'), (3, '\\x'), (4, '\\x00275c'), (5, NULL)")
    { }

    [Fact] public void SizeOfAColumn() => AssertSizeOfAColumn();
    [Fact] public void SizeOfALiteral() => AssertSizeOfALiteral();
}

public sealed class MySqlBytesSizeTest : BytesSizeTestBase, IClassFixture<MySqlFixture>
{
    public MySqlBytesSizeTest(MySqlFixture fixture) : base(fixture,
        "CREATE TABLE bytes_probe (id INTEGER PRIMARY KEY, data VARBINARY(16))",
        "INSERT INTO bytes_probe VALUES (1, X'7a6fc3ab'), (2, X'74657374'), (3, X''), (4, X'00275c'), (5, NULL)")
    { }

    [Fact] public void SizeOfAColumn() => AssertSizeOfAColumn();
    [Fact] public void SizeOfALiteral() => AssertSizeOfALiteral();
}

public sealed class SqliteBytesSizeTest : BytesSizeTestBase, IClassFixture<SqliteFixture>
{
    public SqliteBytesSizeTest(SqliteFixture fixture) : base(fixture,
        "CREATE TABLE bytes_probe (id INTEGER PRIMARY KEY, data BLOB)",
        "INSERT INTO bytes_probe VALUES (1, X'7a6fc3ab'), (2, X'74657374'), (3, X''), (4, X'00275c'), (5, NULL)")
    { }

    [Fact] public void SizeOfAColumn() => AssertSizeOfAColumn();
    [Fact] public void SizeOfALiteral() => AssertSizeOfALiteral();
}

public sealed class DuckDbBytesSizeTest : BytesSizeTestBase, IClassFixture<DuckDbFixture>
{
    public DuckDbBytesSizeTest(DuckDbFixture fixture) : base(fixture,
        "CREATE TABLE bytes_probe (id INTEGER PRIMARY KEY, data BLOB)",
        "INSERT INTO bytes_probe VALUES (1, '\\x7A\\x6F\\xC3\\xAB'::BLOB), (2, 'test'::BLOB), (3, ''::BLOB), (4, '\\x00\\x27\\x5C'::BLOB), (5, NULL)")
    { }

    /// <summary>DuckDB has no LENGTH for a BLOB; this is octet_length.</summary>
    [Fact] public void SizeOfAColumn() => AssertSizeOfAColumn();
    [Fact] public void SizeOfALiteral() => AssertSizeOfALiteral();
}
