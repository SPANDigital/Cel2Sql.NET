using System.Data.Common;
using Cel2Sql.Conformance;
using Cel2Sql.Dialects;
using Xunit;

namespace Cel2Sql.IntegrationTests.Conformance;

/// <summary>
/// One database the conformance suite's rows checks run on. It takes its connection from the
/// fixture the other integration tests use (<typeparamref name="TFixture"/>) and loads the
/// suite's own tables into it from <c>conformance/fixtures/ddl/&lt;engine&gt;.sql</c>.
///
/// Every query runs on that one connection: the fixture SQL sets the session time zone to
/// UTC, so SPEC.md requires the queries to run in the session that loaded the fixtures. For
/// the in-memory engines it is also the only connection that sees the tables.
///
/// The fixture SQL drops and recreates only its own tables, so SPEC.md allows loading it
/// beside the <c>test_data</c> table the fixture already created. The file is UTF-8 with
/// characters outside ASCII: it is read as UTF-8, and MySqlConnector always talks utf8mb4.
/// </summary>
public sealed class ConformanceEngine<TFixture> : IConformanceRowsEngine, IAsyncLifetime
    where TFixture : IDialectFixture, new()
{
    private readonly TFixture _fixture = new();

    /// <summary>The suite's name for the engine: the fixture's dialect name.</summary>
    public string Name => _fixture.Dialect.Name.Value();

    /// <summary>Always available: the fixture starts or opens the database.</summary>
    public string? Unavailable => null;

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        LoadFixtures(Path.Combine(ConformanceSuite.Instance.Directory, "fixtures", "ddl", Name + ".sql"));
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    /// <summary>Runs a query, with bound parameters when given, and returns the ids selected.</summary>
    public IReadOnlyCollection<long> QueryIds(string sql, IReadOnlyList<object?>? parameters)
    {
        using DbCommand cmd = parameters == null
            ? _fixture.Connection.CreateCommand()
            : _fixture.BuildParamCommand(sql, parameters);
        if (parameters == null)
        {
            cmd.CommandText = sql;
        }
        cmd.CommandTimeout = 30;
        var ids = new List<long>();
        using DbDataReader reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            ids.Add(Convert.ToInt64(reader.GetValue(0)));
        }
        return ids;
    }

    /// <summary>
    /// Executes the file one line at a time, skipping blank lines and lines that begin with
    /// "--", as SPEC.md prescribes.
    /// </summary>
    private void LoadFixtures(string path)
    {
        int lineNumber = 0;
        foreach (string line in File.ReadLines(path, new System.Text.UTF8Encoding(false, true)))
        {
            lineNumber++;
            if (string.IsNullOrWhiteSpace(line) || line.StartsWith("--", StringComparison.Ordinal))
            {
                continue;
            }
            try
            {
                using DbCommand cmd = _fixture.Connection.CreateCommand();
                cmd.CommandText = line;
                cmd.ExecuteNonQuery();
            }
            catch (Exception e)
            {
                throw new InvalidOperationException($"{path}:{lineNumber}: {e.Message}", e);
            }
        }
    }
}

/// <summary>A database the conformance suite's rows checks run on.</summary>
public interface IConformanceRowsEngine
{
    /// <summary>The suite's name for the engine.</summary>
    string Name { get; }

    /// <summary>Why the rows checks cannot run on this engine, or null when they can.</summary>
    string? Unavailable { get; }

    /// <summary>Runs a query, with bound parameters when given, and returns the ids selected.</summary>
    IReadOnlyCollection<long> QueryIds(string sql, IReadOnlyList<object?>? parameters);
}
