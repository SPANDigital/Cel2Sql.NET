using System.Data.Common;
using AwesomeAssertions;
using Cel2Sql.Cel;
using Cel2Sql.IntegrationTests.Fixtures;
using Xunit;

namespace Cel2Sql.IntegrationTests;

/// <summary>
/// On SQLite a comparison of two timestamps compares the <c>julianday()</c> of each side
/// (conformance SPEC.md, "Timestamp comparisons on SQLite"). <c>timestamp(s)</c> of a value that
/// is not a literal, here a dyn field of a JSON map, was <c>julianday(datetime(s))</c>, and
/// <c>datetime()</c> dropped the fraction of <c>s</c>; it is <c>julianday(s)</c>. Each check runs
/// with inline SQL and with bound parameters.
///
/// The table <c>ts_probe</c> has three rows, each with <c>at</c> 08:00:07.1 and <c>page.when</c>:
/// 1, <c>...07.100Z</c>; 2, <c>...07Z</c>; 3, <c>...07.050Z</c>.
/// </summary>
public sealed class SqliteTimestampStringComparisonIntegrationTest : IClassFixture<SqliteFixture>
{
    private static readonly CelEnvironment Env = CelEnvironment.NewBuilder()
        .AddVariable("page", CelVarType.Map(CelVarType.String, CelVarType.Dyn))
        .AddVariable("at", CelVarType.Timestamp)
        .Build();

    private readonly SqliteFixture _fixture;

    public SqliteTimestampStringComparisonIntegrationTest(SqliteFixture fixture)
    {
        _fixture = fixture;
        Execute("DROP TABLE IF EXISTS ts_probe");
        Execute("CREATE TABLE ts_probe (id INTEGER PRIMARY KEY, page TEXT, at TEXT)");
        Execute("INSERT INTO ts_probe VALUES "
            + "(1, '{\"when\":\"2024-05-01T08:00:07.100Z\"}', '2024-05-01 08:00:07.1'), "
            + "(2, '{\"when\":\"2024-05-01T08:00:07Z\"}', '2024-05-01 08:00:07.1'), "
            + "(3, '{\"when\":\"2024-05-01T08:00:07.050Z\"}', '2024-05-01 08:00:07.1')");
    }

    [Theory]
    [InlineData("timestamp(page.when) == at", new long[] { 1 })]
    [InlineData("timestamp(page.when) == timestamp(\"2024-05-01T08:00:07.100Z\")", new long[] { 1 })]
    [InlineData("timestamp(page.when) + duration(\"50ms\") == at", new long[] { 3 })]
    [InlineData("timestamp(page.when) < at", new long[] { 2, 3 })]
    public void DynJsonString(string cel, long[] expected)
    {
        CelAst ast = Env.Compile(cel);
        string sql = Cel2SqlConverter.Convert(ast, o => o.WithDialect(_fixture.Dialect).WithJsonVariables("page"));
        Query(sql, null).Should().Equal(expected, "inline SQL: " + sql);

        ConvertResult result = Cel2SqlConverter.ConvertParameterized(ast,
            o => o.WithDialect(_fixture.Dialect).WithJsonVariables("page"));
        Query(result.Sql, result.Parameters).Should().Equal(expected, "parameterized SQL: " + result.Sql);
    }

    private List<long> Query(string where, IReadOnlyList<object?>? parameters)
    {
        string sql = "SELECT id FROM ts_probe WHERE " + where + " ORDER BY id";
        using DbCommand cmd = parameters == null ? _fixture.Connection.CreateCommand() : _fixture.BuildParamCommand(sql, parameters);
        cmd.CommandText = parameters == null ? sql : cmd.CommandText;
        var ids = new List<long>();
        using DbDataReader reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            ids.Add(Convert.ToInt64(reader.GetValue(0)));
        }
        return ids;
    }

    private void Execute(string sql)
    {
        using DbCommand cmd = _fixture.Connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}
