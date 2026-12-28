namespace Cel2Sql.Dialects;

/// <summary>
/// One side of a comparison of two timestamps, as the converter hands it to
/// <see cref="IDialect.WriteTimestampComparisonOperand"/> where
/// <see cref="IDialect.ComparesTimestampOperands"/> is true.
/// </summary>
/// <param name="Write">
/// Writes the timestamp. For a literal, <c>timestamp(s)</c> of a string literal <c>s</c>, it
/// writes <c>s</c> alone, inline or as a placeholder; for any other timestamp, the expression as
/// the dialect otherwise writes it.
/// </param>
/// <param name="Literal">The text of <c>s</c> when the timestamp is a literal <c>timestamp(s)</c>; otherwise null.</param>
/// <param name="Moves">
/// The durations or intervals the timestamp is moved by, in order: <c>x + d1 - d2</c> has two.
/// Empty for an operand that is not timestamp arithmetic.
/// </param>
/// <param name="WriteString">
/// Where the timestamp is <c>timestamp(s)</c> of a string <c>s</c>, a literal or not, or of a
/// <c>dyn</c> value that may hold one (such as a field of a JSON map), writes
/// <c>s</c> alone, so that a dialect may read the text itself rather than its timestamp cast
/// (SQLite's <c>datetime(s)</c> drops a fraction of a second); otherwise null.
/// </param>
/// <param name="WriteSeconds">
/// Where the timestamp is <c>timestamp(n)</c> of an int <c>n</c> (seconds since the Unix epoch),
/// writes <c>n</c> alone, so that a dialect may write its own form of it (SQLite
/// <c>julianday(n, 'unixepoch')</c>); otherwise null.
/// </param>
public sealed record TimestampOperand(SqlWriter Write, string? Literal, IReadOnlyList<TimestampMove> Moves, SqlWriter? WriteString = null, SqlWriter? WriteSeconds = null);

/// <summary>A duration or an interval added to or subtracted from a timestamp in a <see cref="TimestampOperand"/>.</summary>
/// <param name="Op"><c>+</c> or <c>-</c>.</param>
/// <param name="Write">Writes the duration or interval, as <see cref="IDialect.WriteDuration"/> or <see cref="IDialect.WriteInterval"/> does.</param>
public sealed record TimestampMove(string Op, SqlWriter Write);
