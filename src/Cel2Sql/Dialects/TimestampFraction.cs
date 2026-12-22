namespace Cel2Sql.Dialects;

/// <summary>
/// Reads the fraction of a second of a timestamp literal, for the dialects whose form of
/// <c>timestamp(s)</c> depends on it (conformance SPEC.md, "Timestamp literals").
/// </summary>
internal static class TimestampFraction
{
    /// <summary>
    /// The number of significant digits in the fraction of a second of an RFC 3339 timestamp
    /// literal: the digits after the point that follows the seconds, trailing zeros not counted.
    /// <c>07.500Z</c> has 1, <c>07.000Z</c> and <c>07Z</c> none.
    /// </summary>
    internal static int Digits(string literal)
    {
        // The fraction follows the seconds, hh:mm:ss, as the first '.' after the second ':'.
        int colons = 0;
        for (int i = 0; i < literal.Length; i++)
        {
            char c = literal[i];
            if (c == ':')
            {
                colons++;
            }
            else if (c == '.' && colons >= 2)
            {
                int last = 0;
                for (int j = i + 1; j < literal.Length && literal[j] >= '0' && literal[j] <= '9'; j++)
                {
                    if (literal[j] != '0')
                    {
                        last = j - i;
                    }
                }
                return last;
            }
        }
        return 0;
    }
}
