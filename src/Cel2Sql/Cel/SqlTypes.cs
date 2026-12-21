namespace Cel2Sql.Cel;

/// <summary>
/// SQL date and time types that CEL itself does not have: <c>DATE</c>, <c>TIME</c>,
/// <c>DATETIME</c> (a date and time without a time zone), <c>INTERVAL</c> and the date part
/// (<c>YEAR</c>, <c>MONTH</c>, ...) an interval is counted in. They are CEL abstract types,
/// with the names the Go library's <c>sqltypes</c> package gives them, and
/// <see cref="CelEnvironmentBuilder.AddSqlDateTypes"/> declares the constants, functions and
/// operators that use them (conformance capability <c>sql-date-types</c>).
/// <code>
/// CelEnvironment env = CelEnvironment.NewBuilder()
///     .AddSqlDateTypes()
///     .AddVariable("birthday", SqlTypes.Date)
///     .Build();
/// CelAst ast = env.Compile("birthday + interval(1, MONTH) &gt; date(\"2000-01-01\")");
/// // PostgreSQL: birthday + INTERVAL '1 MONTH' &gt; DATE('2000-01-01')
/// </code>
/// </summary>
public static class SqlTypes
{
    /// <summary>The name of <see cref="Date"/>.</summary>
    public const string DateName = "DATE";

    /// <summary>The name of <see cref="Time"/>.</summary>
    public const string TimeName = "TIME";

    /// <summary>The name of <see cref="DateTime"/>.</summary>
    public const string DateTimeName = "DATETIME";

    /// <summary>The name of <see cref="Interval"/>.</summary>
    public const string IntervalName = "INTERVAL";

    /// <summary>The name of <see cref="DatePart"/>.</summary>
    public const string DatePartName = "date_part";

    /// <summary>A SQL <c>DATE</c>: a calendar date.</summary>
    public static CelVarType Date { get; } = CelVarType.Abstract(DateName);

    /// <summary>A SQL <c>TIME</c>: a time of day, without a date or a time zone.</summary>
    public static CelVarType Time { get; } = CelVarType.Abstract(TimeName);

    /// <summary>
    /// A SQL date and time without a time zone: <c>TIMESTAMP</c> (without time zone) on
    /// PostgreSQL and DuckDB, <c>DATETIME</c> on MySQL and BigQuery, <c>TIMESTAMP_NTZ</c> on Spark.
    /// </summary>
    public static CelVarType DateTime { get; } = CelVarType.Abstract(DateTimeName);

    /// <summary>A SQL <c>INTERVAL</c>, made by <c>interval(n, PART)</c>.</summary>
    public static CelVarType Interval { get; } = CelVarType.Abstract(IntervalName);

    /// <summary>The unit of an interval: the type of the constants <see cref="DateParts"/>.</summary>
    public static CelVarType DatePart { get; } = CelVarType.Abstract(DatePartName);

    /// <summary>
    /// The date part constants <see cref="CelEnvironmentBuilder.AddSqlDateTypes"/> declares,
    /// each a variable of type <see cref="DatePart"/>: <c>interval(1, MONTH)</c>.
    /// </summary>
    public static IReadOnlyList<string> DateParts { get; } = new[] { "YEAR", "MONTH", "DAY", "HOUR", "MINUTE", "SECOND" };

    /// <summary>True for <see cref="Date"/>, <see cref="Time"/> and <see cref="DateTime"/>.</summary>
    internal static bool IsDateOrTime(CelTypeRef? type) =>
        type != null && (type.IsAbstract(DateName) || type.IsAbstract(TimeName) || type.IsAbstract(DateTimeName));

    /// <summary>True for <see cref="Interval"/>.</summary>
    internal static bool IsInterval(CelTypeRef? type) => type != null && type.IsAbstract(IntervalName);

    /// <summary>True for <see cref="DatePart"/>.</summary>
    internal static bool IsDatePart(CelTypeRef? type) => type != null && type.IsAbstract(DatePartName);

    /// <summary>
    /// Declares the SQL date and time types on <paramref name="b"/>; see
    /// <see cref="CelEnvironmentBuilder.AddSqlDateTypes"/>.
    /// </summary>
    internal static void Declare(CelEnvironmentBuilder b)
    {
        CelVarType str = CelVarType.String, i = CelVarType.Int, ts = CelVarType.Timestamp;
        foreach (string part in DateParts)
        {
            b.AddVariable(part, DatePart);
        }

        b.AddFunction("date", "date_string", Date, str);
        b.AddFunction("date", "date_int_int_int", Date, i, i, i);
        b.AddFunction("time", "time_string", Time, str);
        b.AddFunction("datetime", "datetime_string", DateTime, str);
        b.AddFunction("datetime", "datetime_date_time", DateTime, Date, Time);
        b.AddFunction("timestamp", "timestamp_datetime_string", ts, DateTime, str);
        b.AddFunction("interval", "interval_int_datepart", Interval, i, DatePart);
        b.AddFunction("current_date", "current_date", Date);
        b.AddFunction("current_datetime", "current_datetime_string", DateTime, str);

        foreach ((string prefix, CelVarType type) in new[] { ("date", Date), ("time", Time), ("datetime", DateTime), ("timestamp", ts) })
        {
            b.AddFunction("_+_", prefix + "_add_interval", type, type, Interval);
            b.AddFunction("_-_", prefix + "_sub_interval", type, type, Interval);
        }
        foreach ((string prefix, CelVarType type) in new[] { ("date", Date), ("time", Time), ("datetime", DateTime) })
        {
            b.AddFunction("_<_", $"{prefix}_lt_{prefix}", CelVarType.Bool, type, type);
            b.AddFunction("_<=_", $"{prefix}_le_{prefix}", CelVarType.Bool, type, type);
            b.AddFunction("_>_", $"{prefix}_gt_{prefix}", CelVarType.Bool, type, type);
            b.AddFunction("_>=_", $"{prefix}_ge_{prefix}", CelVarType.Bool, type, type);
        }

        foreach ((string prefix, CelVarType type) in new[] { ("date", Date), ("datetime", DateTime) })
        {
            b.AddMemberFunction("getFullYear", prefix + "_getFullYear", i, type);
            b.AddMemberFunction("getMonth", prefix + "_getMonth", i, type);
            b.AddMemberFunction("getDayOfMonth", prefix + "_getDayOfMonth", i, type);
        }
        foreach ((string prefix, CelVarType type) in new[] { ("time", Time), ("datetime", DateTime) })
        {
            b.AddMemberFunction("getHours", prefix + "_getHours", i, type);
            b.AddMemberFunction("getMinutes", prefix + "_getMinutes", i, type);
            b.AddMemberFunction("getSeconds", prefix + "_getSeconds", i, type);
        }
    }
}
