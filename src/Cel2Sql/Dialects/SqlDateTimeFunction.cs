namespace Cel2Sql.Dialects;

/// <summary>
/// The functions of the SQL date and time types (<see cref="Cel.SqlTypes"/>) that a dialect
/// writes with <see cref="IDialect.WriteSqlDateTimeFunction"/>. Each names its arguments in order.
/// </summary>
public enum SqlDateTimeFunction
{
    /// <summary><c>date(string)</c>: a date from its text, <c>DATE('2000-01-01')</c>.</summary>
    Date,

    /// <summary><c>date(year, month, day)</c>: a date from its parts.</summary>
    DateFromParts,

    /// <summary><c>time(string)</c>: a time of day from its text.</summary>
    Time,

    /// <summary><c>datetime(string)</c>: a date and time without a zone, from its text.</summary>
    DateTime,

    /// <summary><c>datetime(date, time)</c>: the date at the time of day.</summary>
    DateTimeFromDateAndTime,

    /// <summary><c>current_date()</c>: today.</summary>
    CurrentDate,

    /// <summary><c>current_datetime(zone)</c>: the date and time now, in the named zone.</summary>
    CurrentDateTime,

    /// <summary>
    /// <c>timestamp(datetime, zone)</c>: the instant at which the clocks of the named zone show
    /// the date and time.
    /// </summary>
    TimestampFromDateTime,
}
