namespace Cel2Sql.IntegrationTests.Fixtures;

/// <summary>
/// The version of an engine the integration tests start, as the conformance suite's SPEC.md
/// ("Tested engines") asks of a runner that starts its own engines: the image tag named by
/// <c>CEL2SQL_CONFORMANCE_&lt;ENGINE&gt;_VERSION</c> when it is set (for example
/// <c>CEL2SQL_CONFORMANCE_POSTGRESQL_VERSION=17</c>, <c>CEL2SQL_CONFORMANCE_MYSQL_VERSION=8.4</c>),
/// else the default. SQLite and DuckDB are the providers' embedded engines, whose version is the
/// package's.
/// </summary>
public static class EngineVersion
{
    public static string Of(string engine, string fallback)
    {
        string? version = Environment.GetEnvironmentVariable("CEL2SQL_CONFORMANCE_" + engine + "_VERSION");
        return string.IsNullOrWhiteSpace(version) ? fallback : version.Trim();
    }
}
