using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using Cel2Sql.Cel;
using Cel2Sql.Dialects;
using Cel2Sql.Dialects.BigQuery;
using Cel2Sql.Dialects.DuckDb;
using Cel2Sql.Dialects.MySql;
using Cel2Sql.Dialects.OpenSearch;
using Cel2Sql.Dialects.Postgres;
using Cel2Sql.Dialects.Spark;
using Cel2Sql.Dialects.Sqlite;
using Cel2Sql.Errors;

namespace Cel2Sql.Conformance;

/// <summary>What became of one case on one dialect.</summary>
public enum UnitOutcome
{
    Passed,
    ExpectedFailure,
    Skipped,
    Failed,
}

/// <summary>What the checks for one case on one dialect found.</summary>
public sealed class UnitResult
{
    public required string CaseId { get; init; }
    public required string Dialect { get; init; }

    /// <summary>Non-null: the unit is not asserted, and why.</summary>
    public string? Skip { get; set; }

    /// <summary>The skip reason without its detail, for the summary.</summary>
    public string? SkipCategory { get; set; }

    /// <summary>Every check that failed.</summary>
    public List<string> Failures { get; } = new();

    /// <summary>The suite asserts a rows check for this case on this dialect.</summary>
    public bool RowsApply { get; set; }

    /// <summary>Rows checks executed with the inline SQL and with bound parameters.</summary>
    public int RowsInlineExecuted { get; set; }

    public int RowsParamsExecuted { get; set; }

    /// <summary>What the library produced, for the test output.</summary>
    public List<string> Produced { get; } = new();
}

/// <summary>The outcome of a unit after the gaps rule is applied.</summary>
public sealed record Verdict(UnitOutcome Outcome, string Message, string? SkipCategory = null);

/// <summary>Runs a query on an engine and returns the ids it selects.</summary>
public delegate IReadOnlyCollection<long> RowsQuery(string sql, IReadOnlyList<object?>? parameters);

/// <summary>
/// Checks this library against the suite, one case on one dialect at a time.
///
/// That pair is the unit: its text, parameter and rows checks pass or fail together and
/// gaps.yaml lists units, as SPEC.md defines a gap. Cel2Sql.Tests evaluates every unit without
/// a database (text, parameters, errors); Cel2Sql.IntegrationTests evaluates the units that
/// have a rows check again, with the database, so the rows check is part of the same unit.
/// </summary>
public sealed class ConformanceRunner
{
    public const string CompileErrorKind = "compile-error";

    /// <summary>
    /// The dialects this library implements, by suite name: all seven of the suite's. A dialect
    /// of the suite that is missing here is skipped as "dialect not implemented"; it is not a gap.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, IDialect> Implemented =
        new IDialect[]
        {
            new PostgresDialect(), new MySqlDialect(), new SqliteDialect(),
            new DuckDbDialect(), new BigQueryDialect(), new SparkDialect(),
            new OpenSearchDialect(),
        }.ToDictionary(d => d.Name.Value(), StringComparer.Ordinal);

    private readonly ConformanceSuite _suite;
    private readonly ConcurrentDictionary<(string Env, bool StringsExt), CelEnvironment> _environments = new();

    public ConformanceRunner(ConformanceSuite suite) => _suite = suite;

    public ConformanceSuite Suite => _suite;

    /// <summary>
    /// Why a case is not asserted on a dialect, or null when it is. Decided from the suite
    /// data alone, before anything is compiled.
    /// </summary>
    public (string Reason, string Category)? SkipReason(SuiteCase c, string dialect)
    {
        if (!Implemented.ContainsKey(dialect))
        {
            return ("dialect not implemented: " + dialect, "dialect not implemented");
        }
        // A missing capability skips the case on every dialect. It is not a gap.
        foreach (string need in _suite.Environments[c.Env].Requires.Concat(c.Requires))
        {
            if (!ConformanceCapabilities.Claimed.Contains(need))
            {
                return ("missing capability: " + need, "missing capability: " + need);
            }
        }
        if (c.Unsupported.TryGetValue(dialect, out string? why))
        {
            return ("unsupported by the suite on this dialect: " + why, "unsupported by the suite");
        }
        bool wantError = c.Error != null && c.Error.Dialects.Contains(dialect);
        bool hasParams = c.Params != null && c.Params.Sql.ContainsKey(dialect);
        if (!wantError && !c.Sql.ContainsKey(dialect) && !hasParams)
        {
            return ("not asserted by the suite on this dialect", "not asserted by the suite");
        }
        return null;
    }

    /// <summary>
    /// Runs every check of one unit. <paramref name="rows"/> executes SQL on the unit's
    /// engine; when it is null the rows check is not run and <see cref="UnitResult.RowsApply"/>
    /// says whether one was due.
    /// </summary>
    public UnitResult Evaluate(SuiteCase c, string dialect, RowsQuery? rows)
    {
        var u = new UnitResult { CaseId = c.Id, Dialect = dialect };
        if (SkipReason(c, dialect) is { } skip)
        {
            (u.Skip, u.SkipCategory) = skip;
            return u;
        }

        bool hasSql = c.Sql.TryGetValue(dialect, out string? wantSql);
        string? wantParamSql = null;
        bool hasParams = c.Params != null && c.Params.Sql.TryGetValue(dialect, out wantParamSql);
        bool wantError = c.Error != null && c.Error.Dialects.Contains(dialect);
        if (wantError && (hasSql || hasParams))
        {
            u.Failures.Add($"malformed case: {dialect} is listed under error and under sql/params");
            return u;
        }

        // Compilation is a separate step from conversion, and that is the only way this
        // library tells a compile failure from a conversion failure: CelEnvironment.Compile
        // reports through the same ConversionException that conversion uses.
        CelAst? ast = null;
        string? compileError = null;
        try
        {
            ast = EnvironmentFor(c).Compile(c.Cel);
        }
        catch (ConversionException e)
        {
            compileError = e.InternalDetails;
        }
        catch (Exception e)
        {
            compileError = e.GetType().Name + ": " + e.Message;
        }

        // The dialect, and the environment's map variables named as JSON columns and its
        // schemas. SPEC.md makes the latter two part of building the environment; every other
        // option is the default.
        Action<ConvertOptions> options = ConformanceEnvironments.Options(_suite.Environments[c.Env], Implemented[dialect]);
        if (wantError)
        {
            CheckError(u, c, options, ast, compileError);
            return u;
        }
        if (ast == null)
        {
            u.Failures.Add("CEL compile failed: " + OneLine(compileError!));
            return u;
        }

        string? gotSql = null;
        if (hasSql)
        {
            try
            {
                gotSql = Cel2SqlConverter.Convert(ast, options);
                u.Produced.Add("sql: " + gotSql);
                if (gotSql != wantSql)
                {
                    u.Failures.Add($"sql: text differs\n    want: {wantSql}\n    got:  {gotSql}");
                }
            }
            catch (Exception e)
            {
                u.Failures.Add("sql: conversion failed: " + Describe(e));
            }
        }

        ConvertResult? gotParams = null;
        if (hasParams)
        {
            try
            {
                gotParams = Cel2SqlConverter.ConvertParameterized(ast, options);
                List<string> want = DescribeWant(c.Params!.Values);
                List<string> got = DescribeGot(gotParams.Parameters);
                u.Produced.Add($"params: {gotParams.Sql}  [{string.Join(", ", got)}]");
                if (gotParams.Sql != wantParamSql)
                {
                    u.Failures.Add($"params: text differs\n    want: {wantParamSql}\n    got:  {gotParams.Sql}");
                }
                if (!want.SequenceEqual(got))
                {
                    u.Failures.Add(
                        $"params: values differ\n    want: [{string.Join(", ", want)}]\n    got:  [{string.Join(", ", got)}]");
                }
            }
            catch (Exception e)
            {
                u.Failures.Add("params: conversion failed: " + Describe(e));
            }
        }

        // rows: asserted on each engine listed under sql and not under rows.except, with the
        // SQL this library generated, and again with the parameterized SQL and its bound
        // values when the case has params for the engine. A case without rows says why in
        // "unexecuted", which a runner does nothing with: only its text is checked.
        if (c.Rows == null || !hasSql || !ConformanceSuite.Engines.Contains(dialect) || c.Rows.Except.ContainsKey(dialect))
        {
            return u;
        }
        if (!_suite.Datasets.Contains(c.Rows.Dataset))
        {
            u.Failures.Add($"rows: dataset \"{c.Rows.Dataset}\" is not in fixtures/datasets.yaml");
            return u;
        }
        u.RowsApply = true;
        if (rows == null)
        {
            return u;
        }
        if (gotSql != null)
        {
            u.RowsInlineExecuted++;
            CheckRows(u, rows, "rows", c.Rows, gotSql, null);
        }
        if (gotParams != null)
        {
            u.RowsParamsExecuted++;
            CheckRows(u, rows, "rows (parameterized)", c.Rows, gotParams.Sql, gotParams.Parameters);
        }
        return u;
    }

    /// <summary>
    /// Applies the gaps rule: an unlisted failure fails, a listed unit that passes fails as a
    /// stale gap, and a listed unit that fails is an expected failure, never a pass.
    /// <paramref name="rowsExecuted"/> is false in the project that has no database.
    /// </summary>
    public Verdict Judge(UnitResult u, bool rowsExecuted)
    {
        Gap? gap = _suite.GapFor(u.CaseId, u.Dialect);
        string where = $"{u.CaseId} on {u.Dialect}";
        if (u.Skip != null)
        {
            // A gap is for behaviour. An entry that names a dialect on which the case is not
            // run is a mistake; one without dialects simply does not apply here.
            if (gap is { NamesDialects: true })
            {
                return new Verdict(UnitOutcome.Failed,
                    $"gaps.yaml lists {where}, but the case is not run there ({u.Skip}); remove the entry");
            }
            return new Verdict(UnitOutcome.Skipped, u.Skip, u.SkipCategory);
        }
        string failures = string.Join("\n", u.Failures);
        if (u.Failures.Count > 0 && gap != null)
        {
            return new Verdict(UnitOutcome.ExpectedFailure,
                $"expected failure (gaps.yaml): {OneLine(gap.Reason)}\n{failures}");
        }
        if (u.Failures.Count > 0)
        {
            return new Verdict(UnitOutcome.Failed, $"{where} failed and is not listed in gaps.yaml:\n{failures}");
        }
        if (gap != null && u.RowsApply && !rowsExecuted)
        {
            // The text matched, but the rows check that may be what fails runs only in
            // Cel2Sql.IntegrationTests, so here the gap can neither be confirmed nor called stale.
            const string pending = "listed in gaps.yaml; confirmed by the rows check in the integration tests";
            return new Verdict(UnitOutcome.Skipped,
                $"{pending} (text and parameters match here; gap reason: {OneLine(gap.Reason)})", pending);
        }
        if (gap != null)
        {
            return new Verdict(UnitOutcome.Failed,
                $"stale gap: {where} is listed in gaps.yaml but passes; remove the entry (reason given: {OneLine(gap.Reason)})");
        }
        return new Verdict(UnitOutcome.Passed, "passed");
    }

    /// <summary>
    /// Mistakes in gaps.yaml that no single unit would report: an entry for an unknown case or
    /// dialect, without a reason, covering nothing that is asserted, or duplicating another.
    /// </summary>
    public List<string> GapFileProblems()
    {
        var problems = new List<string>();
        var covered = new HashSet<(string, string)>();
        foreach (Gap g in _suite.Gaps)
        {
            if (!_suite.CasesById.TryGetValue(g.Id, out SuiteCase? c))
            {
                problems.Add($"gaps.yaml: \"{g.Id}\" is not a case in the suite; remove the entry");
                continue;
            }
            if (string.IsNullOrWhiteSpace(g.Reason))
            {
                problems.Add($"gaps.yaml: \"{g.Id}\" has no reason");
            }
            int matched = 0;
            foreach (string d in g.Dialects ?? new List<string>())
            {
                if (!ConformanceSuite.Dialects.Contains(d))
                {
                    problems.Add($"gaps.yaml: \"{g.Id}\" lists unknown dialect \"{d}\"");
                }
            }
            foreach (string d in ConformanceSuite.Dialects.Where(g.Covers))
            {
                if (SkipReason(c, d) is { } skip)
                {
                    if (g.NamesDialects)
                    {
                        problems.Add(
                            $"gaps.yaml lists {g.Id} on {d}, but the case is not run there ({skip.Reason}); remove the entry");
                    }
                    continue;
                }
                matched++;
                if (!covered.Add((g.Id, d)))
                {
                    problems.Add($"gaps.yaml: more than one entry covers {g.Id} on {d}");
                }
            }
            if (matched == 0)
            {
                problems.Add(
                    $"gaps.yaml: the entry for \"{g.Id}\" matches no asserted case and dialect; remove it");
            }
        }
        return problems;
    }

    private CelEnvironment EnvironmentFor(SuiteCase c)
    {
        // The CEL strings extension is enabled for a case that requires strings-ext or
        // format, and not otherwise.
        bool stringsExt = c.Requires.Contains("strings-ext") || c.Requires.Contains("format");
        return _environments.GetOrAdd(
            (c.Env, stringsExt),
            key => ConformanceEnvironments.Build(_suite.Environments[key.Env], key.StringsExt));
    }

    /// <summary>
    /// Conversion must fail in both APIs. This library has one exception type and no error
    /// codes, so it cannot tell the suite's error kinds apart and, as SPEC.md allows, the kind
    /// is not checked. One distinction is kept: a failure to compile satisfies only
    /// <c>compile-error</c> or an absent kind, and <c>compile-error</c> is satisfied only by
    /// a failure to compile.
    /// </summary>
    private static void CheckError(
        UnitResult u, SuiteCase c, Action<ConvertOptions> options, CelAst? ast, string? compileError)
    {
        string? kind = string.IsNullOrEmpty(c.Error!.Kind) ? null : c.Error.Kind;
        if (ast == null)
        {
            u.Produced.Add("compile error: " + OneLine(compileError!));
            if (kind != null && kind != CompileErrorKind)
            {
                u.Failures.Add($"error: want kind {kind}, but the expression failed to compile: {OneLine(compileError!)}");
            }
            return;
        }
        if (kind == CompileErrorKind)
        {
            u.Failures.Add("error: want a compile error, but the expression compiled");
            return;
        }
        ExpectFailure(u, "Convert", () => Cel2SqlConverter.Convert(ast, options));
        ExpectFailure(u, "ConvertParameterized", () => Cel2SqlConverter.ConvertParameterized(ast, options).Sql);
    }

    private static void ExpectFailure(UnitResult u, string api, Func<string> convert)
    {
        try
        {
            string sql = convert();
            u.Failures.Add($"error: {api} succeeded, want failure\n    got:  {sql}");
        }
        catch (ConversionException e)
        {
            u.Produced.Add($"{api} failed: {OneLine(e.InternalDetails)}");
        }
        catch (Exception e)
        {
            // The library's contract is ConversionException. Anything else is a crash that
            // happens to stop the conversion, and is not counted as the failure the suite asks for.
            u.Failures.Add($"error: {api} threw {e.GetType().Name} instead of ConversionException: {OneLine(e.Message)}");
        }
    }

    private static void CheckRows(
        UnitResult u, RowsQuery rows, string label, RowsSpec spec, string where, IReadOnlyList<object?>? parameters)
    {
        // The dataset name was checked against fixtures/datasets.yaml, and the condition is
        // the output under test: it must run exactly as generated. On OpenSearch the index is
        // aliased to its own name, as SPEC.md prescribes: the plugin's current engine resolves
        // the qualifier of product.metadata.brand only when it is an alias.
        string table = u.Dialect == "opensearch" ? spec.Dataset + " AS " + spec.Dataset : spec.Dataset;
        string query = "SELECT id FROM " + table + " WHERE " + where;
        long[] want = spec.Ids.Distinct().OrderBy(i => i).ToArray();
        try
        {
            long[] got = rows(query, parameters).Distinct().OrderBy(i => i).ToArray();
            u.Produced.Add($"{label}: [{string.Join(", ", got)}]");
            if (!want.SequenceEqual(got))
            {
                u.Failures.Add(
                    $"{label}: selected ids [{string.Join(", ", got)}], want [{string.Join(", ", want)}]\n    query: {query}");
            }
        }
        catch (Exception e)
        {
            u.Failures.Add($"{label}: query failed: {e.GetType().Name}: {OneLine(e.Message)}\n    query: {query}");
        }
    }

    // DescribeWant and DescribeGot put parameter values in one comparable form,
    // "<type>:<value>", so that both the type and the value are compared. Every .NET integer
    // type is "int" and every binary floating-point type is "double".

    public static List<string> DescribeWant(IEnumerable<ParamValue> values) =>
        values.Select(v => v switch
        {
            { String: not null } => "string:" + Quote(v.String),
            { Int: not null } => "int:" + v.Int.Value.ToString(CultureInfo.InvariantCulture),
            { Double: not null } => "double:" + v.Double.Value.ToString("R", CultureInfo.InvariantCulture),
            { Bool: not null } => "bool:" + (v.Bool.Value ? "true" : "false"),
            { BytesHex: not null } => "bytes_hex:" + v.BytesHex.ToLowerInvariant(),
            _ => "unknown value type in the suite",
        }).ToList();

    public static List<string> DescribeGot(IEnumerable<object?> values) =>
        values.Select(v => v switch
        {
            null => "null",
            string s => "string:" + Quote(s),
            sbyte or byte or short or ushort or int or uint or long or ulong
                => "int:" + ((IFormattable)v).ToString(null, CultureInfo.InvariantCulture),
            float f => "double:" + ((double)f).ToString("R", CultureInfo.InvariantCulture),
            double d => "double:" + d.ToString("R", CultureInfo.InvariantCulture),
            Half h => "double:" + ((double)h).ToString("R", CultureInfo.InvariantCulture),
            bool b => "bool:" + (b ? "true" : "false"),
            byte[] bytes => "bytes_hex:" + System.Convert.ToHexString(bytes).ToLowerInvariant(),
            _ => v.GetType().FullName + ":" + System.Convert.ToString(v, CultureInfo.InvariantCulture),
        }).ToList();

    private static string Quote(string s)
    {
        var sb = new StringBuilder(s.Length + 2).Append('"');
        foreach (char ch in s)
        {
            switch (ch)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (char.IsControl(ch)) sb.Append("\\u").Append(((int)ch).ToString("x4", CultureInfo.InvariantCulture));
                    else sb.Append(ch);
                    break;
            }
        }
        return sb.Append('"').ToString();
    }

    private static string Describe(Exception e) =>
        e is ConversionException ce
            ? OneLine(ce.InternalDetails)
            : e.GetType().Name + ": " + OneLine(e.Message);

    private static string OneLine(string s) =>
        string.Join(" ", s.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()));
}

/// <summary>Counts outcomes per dialect and renders the summary a run reports.</summary>
public sealed class ConformanceTally
{
    private readonly Dictionary<string, int[]> _counts = new();
    private readonly SortedDictionary<(string Dialect, string Reason), int> _skips = new();
    private readonly Dictionary<string, (int Inline, int Params)> _rows = new();

    public void Add(UnitResult u, Verdict v)
    {
        if (!_counts.TryGetValue(u.Dialect, out int[]? n))
        {
            _counts[u.Dialect] = n = new int[4];
        }
        n[(int)v.Outcome]++;
        if (v.Outcome == UnitOutcome.Skipped)
        {
            var key = (u.Dialect, v.SkipCategory ?? v.Message);
            _skips[key] = _skips.GetValueOrDefault(key) + 1;
        }
        (int inline, int bound) = _rows.GetValueOrDefault(u.Dialect);
        _rows[u.Dialect] = (inline + u.RowsInlineExecuted, bound + u.RowsParamsExecuted);
    }

    public int Count(UnitOutcome outcome) => _counts.Values.Sum(n => n[(int)outcome]);

    public string Render(ConformanceSuite suite, string scope, IEnumerable<string> dialects, bool rowsExecuted)
    {
        string[] shown = dialects.ToArray();
        var b = new StringBuilder();
        b.Append(CultureInfo.InvariantCulture, $"conformance suite {suite.Version} - {suite.Cases.Count} cases - {scope}\n");
        b.Append(CultureInfo.InvariantCulture, $"{"dialect",-11} {"passed",7} {"expected-fail",13} {"skipped",8} {"failed",7}\n");
        foreach (string d in shown)
        {
            int[] n = _counts.GetValueOrDefault(d) ?? new int[4];
            b.Append(CultureInfo.InvariantCulture,
                $"{d,-11} {n[(int)UnitOutcome.Passed],7} {n[(int)UnitOutcome.ExpectedFailure],13} {n[(int)UnitOutcome.Skipped],8} {n[(int)UnitOutcome.Failed],7}\n");
        }
        if (_skips.Count > 0)
        {
            b.Append("skipped, by reason:\n");
            foreach (string d in shown)
            {
                foreach (var ((dialect, reason), count) in _skips)
                {
                    if (dialect == d)
                    {
                        b.Append(CultureInfo.InvariantCulture, $"{d,-11} {count,4}  {reason}\n");
                    }
                }
            }
        }
        if (rowsExecuted)
        {
            b.Append("rows checks executed (inline SQL / bound parameters):\n");
            foreach (string d in shown)
            {
                (int inline, int bound) = _rows.GetValueOrDefault(d);
                b.Append(CultureInfo.InvariantCulture, $"{d,-11} {inline} / {bound}\n");
            }
        }
        return b.ToString();
    }

    /// <summary>
    /// Appends the summary to the GitHub Actions job summary when the run is in a workflow,
    /// where the output of a passing test is otherwise only in the uploaded .trx file.
    /// </summary>
    public static void PublishToJobSummary(string title, string summary)
    {
        string? file = System.Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY");
        if (string.IsNullOrEmpty(file))
        {
            return;
        }
        try
        {
            File.AppendAllText(file, $"### {title}\n\n```\n{summary}```\n\n");
        }
        catch (IOException)
        {
            // The summary is a convenience; the test output has the same text.
        }
    }
}
