using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Cel2Sql.Conformance;

// The data model of the shared cel2sql conformance suite, and its loader.
//
// conformance/ at the repository root holds a pinned, verbatim copy of
// https://github.com/SPANDigital/cel2sql-conformance (cases/, environments.yaml, fixtures/)
// at the ref recorded in conformance/VERSION; scripts/sync-conformance.sh replaces it. The
// suite's SPEC.md is normative and this runner follows it. conformance/gaps.yaml belongs to
// this repository: it lists the cases this library is known to fail.
//
// The files in this directory are compiled into both test projects (Cel2Sql.IntegrationTests
// links them), and both projects copy conformance/ next to their test assembly.

/// <summary>One test case. Fields the runner does not know are ignored, as SPEC.md requires.</summary>
public sealed class SuiteCase
{
    public string Id { get; set; } = "";
    public string Cel { get; set; } = "";
    public string Env { get; set; } = "";
    public List<string> Requires { get; set; } = new();
    public Dictionary<string, string> Sql { get; set; } = new();
    public ParamsSpec? Params { get; set; }
    public ErrorSpec? Error { get; set; }
    public Dictionary<string, string> Unsupported { get; set; } = new();
    public RowsSpec? Rows { get; set; }
}

public sealed class ParamsSpec
{
    public Dictionary<string, string> Sql { get; set; } = new();
    public List<ParamValue> Values { get; set; } = new();
}

/// <summary>A one-entry map naming the value's type.</summary>
public sealed class ParamValue
{
    public string? String { get; set; }
    public long? Int { get; set; }
    public double? Double { get; set; }
    public bool? Bool { get; set; }
    public string? BytesHex { get; set; }
}

public sealed class ErrorSpec
{
    public string? Kind { get; set; }
    public List<string> Dialects { get; set; } = new();
}

public sealed class RowsSpec
{
    public string Dataset { get; set; } = "";
    public List<long> Ids { get; set; } = new();
    public Dictionary<string, string> Except { get; set; } = new();
}

/// <summary>One entry of environments.yaml.</summary>
public sealed class SuiteEnvironment
{
    public string? Dataset { get; set; }
    public List<string> Requires { get; set; } = new();
    public Dictionary<string, string> Variables { get; set; } = new();
    public List<string> Functions { get; set; } = new();

    /// <summary>
    /// Table schemas, by table name: one entry per column (<c>name</c>, <c>type</c>, and the
    /// flags <c>json</c>, <c>jsonb</c>, <c>repeated</c>, <c>element_type</c>). An
    /// <c>object&lt;name&gt;</c> variable is a row of the table <c>name</c> (SPEC.md,
    /// "Row-typed variables").
    /// </summary>
    public Dictionary<string, List<Dictionary<string, string>>> Schemas { get; set; } = new();

    /// <summary>
    /// Column aliases (suite v0.28.0): a variable's CEL name to the SQL name of its column.
    /// The runner passes the map, as it stands, to <c>ConvertOptions.WithColumnAliases</c>;
    /// the type checker, <c>WithVariables</c> and <c>WithJsonVariables</c> keep the CEL names
    /// (SPEC.md, "Environments", "Column aliases").
    /// </summary>
    public Dictionary<string, string> ColumnAliases { get; set; } = new();
}

/// <summary>One entry of gaps.yaml: a case this library is known to fail.</summary>
public sealed class Gap
{
    public string Id { get; set; } = "";

    /// <summary>Null or empty: the gap covers every dialect.</summary>
    public List<string>? Dialects { get; set; }

    public string Reason { get; set; } = "";
    public string? Issue { get; set; }

    public bool NamesDialects => Dialects is { Count: > 0 };

    public bool Covers(string dialect) => !NamesDialects || Dialects!.Contains(dialect);
}

/// <summary>The suite as loaded from the copy next to the test assembly.</summary>
public sealed class ConformanceSuite
{
    /// <summary>Every dialect the suite defines, in reporting order.</summary>
    public static readonly IReadOnlyList<string> Dialects =
        new[] { "postgresql", "mysql", "sqlite", "duckdb", "bigquery", "spark", "opensearch" };

    /// <summary>
    /// The dialects whose SQL the suite also executes. The first four load
    /// <c>fixtures/ddl/&lt;engine&gt;.sql</c>; OpenSearch loads <c>fixtures/opensearch</c> and
    /// runs only where a node is available.
    /// </summary>
    public static readonly IReadOnlyList<string> Engines =
        new[] { "postgresql", "mysql", "sqlite", "duckdb", "opensearch" };

    private static readonly Lazy<ConformanceSuite> Loaded = new(() => Load(DefaultDirectory));

    /// <summary>The suite copied to the test output directory. Loaded once.</summary>
    public static ConformanceSuite Instance => Loaded.Value;

    /// <summary>
    /// Where the build puts the suite: both test projects copy the repository's conformance/
    /// directory next to the test assembly, so the location does not depend on the working
    /// directory or on where the repository is checked out.
    /// </summary>
    public static string DefaultDirectory => Path.Combine(AppContext.BaseDirectory, "conformance");

    public string Directory { get; }
    public string Version { get; }
    public IReadOnlyList<SuiteCase> Cases { get; }
    public IReadOnlyDictionary<string, SuiteCase> CasesById { get; }
    public IReadOnlyDictionary<string, SuiteEnvironment> Environments { get; }
    public IReadOnlySet<string> Datasets { get; }
    public IReadOnlyList<Gap> Gaps { get; }

    private ConformanceSuite(
        string directory,
        string version,
        List<SuiteCase> cases,
        Dictionary<string, SuiteEnvironment> environments,
        HashSet<string> datasets,
        List<Gap> gaps)
    {
        Directory = directory;
        Version = version;
        Cases = cases;
        CasesById = cases.ToDictionary(c => c.Id, StringComparer.Ordinal);
        Environments = environments;
        Datasets = datasets;
        Gaps = gaps;
    }

    public static ConformanceSuite Load(string directory)
    {
        if (!System.IO.Directory.Exists(directory))
        {
            throw new DirectoryNotFoundException(
                $"The conformance suite was not found at {directory}. The test projects copy the " +
                "repository's conformance/ directory to their output; rebuild the test project.");
        }

        string casesDir = Path.Combine(directory, "cases");
        string[] files = System.IO.Directory.Exists(casesDir)
            ? System.IO.Directory.GetFiles(casesDir, "*.yaml")
            : Array.Empty<string>();
        if (files.Length == 0)
        {
            throw new InvalidDataException($"No case files under {casesDir}.");
        }
        Array.Sort(files, StringComparer.Ordinal);

        var environments = Read<Dictionary<string, SuiteEnvironment>>(Path.Combine(directory, "environments.yaml"))
            ?? new Dictionary<string, SuiteEnvironment>();

        var cases = new List<SuiteCase>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string file in files)
        {
            string group = Path.GetFileNameWithoutExtension(file);
            foreach (SuiteCase c in Read<List<SuiteCase>>(file) ?? new List<SuiteCase>())
            {
                if (!c.Id.StartsWith(group + "/", StringComparison.Ordinal) || c.Id.Count(ch => ch == '/') != 1)
                {
                    throw new InvalidDataException($"{file}: case id \"{c.Id}\" is not {group}/<name>.");
                }
                if (!seen.Add(c.Id))
                {
                    throw new InvalidDataException($"{file}: duplicate case id \"{c.Id}\".");
                }
                if (!environments.ContainsKey(c.Env))
                {
                    throw new InvalidDataException(
                        $"{file}: case {c.Id} names environment \"{c.Env}\", which is not in environments.yaml.");
                }
                cases.Add(c);
            }
        }

        // Only the table names are needed: the tables themselves come from fixtures/ddl/.
        var datasets = Read<Dictionary<string, object>>(Path.Combine(directory, "fixtures", "datasets.yaml"))
            ?? new Dictionary<string, object>();

        var gaps = Read<List<Gap>>(Path.Combine(directory, "gaps.yaml")) ?? new List<Gap>();

        string versionFile = Path.Combine(directory, "VERSION");
        string version = File.Exists(versionFile) ? File.ReadAllText(versionFile).Trim() : "(VERSION missing)";

        return new ConformanceSuite(
            directory, version, cases, environments, new HashSet<string>(datasets.Keys, StringComparer.Ordinal), gaps);
    }

    /// <summary>The gap entry covering one case on one dialect, or null.</summary>
    public Gap? GapFor(string caseId, string dialect) =>
        Gaps.LastOrDefault(g => g.Id == caseId && g.Covers(dialect));

    private static T? Read<T>(string path)
    {
        // Suite keys are snake_case (bytes_hex); properties are PascalCase. Unknown keys are
        // ignored so that a suite one minor version newer than this runner can still be read.
        IDeserializer deserializer = new DeserializerBuilder()
            .WithNamingConvention(UnderscoredNamingConvention.Instance)
            .IgnoreUnmatchedProperties()
            .Build();
        try
        {
            using var reader = new StreamReader(path, new System.Text.UTF8Encoding(false, true));
            return deserializer.Deserialize<T>(reader);
        }
        catch (Exception e) when (e is not IOException)
        {
            throw new InvalidDataException($"Cannot parse {path}: {e.Message}", e);
        }
    }
}
