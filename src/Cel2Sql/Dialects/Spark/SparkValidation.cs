using System.Globalization;
using System.Text.RegularExpressions;
using Cel2Sql.Errors;

namespace Cel2Sql.Dialects.Spark;

/// <summary>
/// Spark-specific field name validation and reserved keyword management.
/// Ported from the Go <c>dialect/spark/validation.go</c> implementation.
/// </summary>
internal static class SparkValidation
{
    /// <summary>Spark / Hive identifier limit.</summary>
    internal const int MaxIdentifierLength = 128;

    /// <summary>Pattern for valid Spark identifiers (unquoted form): letter or underscore start, alphanumeric or underscore body.</summary>
    private static readonly Regex FieldNamePattern = new("^[a-zA-Z_][a-zA-Z0-9_]*$", RegexOptions.Compiled);

    /// <summary>
    /// The Spark list of the conformance suite's SPEC.md, appendix "Reserved words"
    /// (<see cref="ReservedWords"/>).
    /// </summary>
    private static readonly IReadOnlySet<string> ReservedSqlKeywords = ReservedWords.Spark;

    internal static void ValidateFieldName(string? name) => ValidateFieldName(name, MaxIdentifierLength);

    /// <summary>
    /// As <see cref="ValidateFieldName(string?)"/>, with <paramref name="maxLength"/> as the
    /// length limit, or none where it is 0: a lambda variable has no limit (suite v0.28.0).
    /// </summary>
    internal static void ValidateFieldName(string? name, int maxLength)
    {
        if (string.IsNullOrEmpty(name))
        {
            throw new ConversionException(
                "Invalid field name",
                "field name cannot be empty");
        }
        if (maxLength > 0 && name.Length > maxLength)
        {
            throw new ConversionException(
                "Invalid field name",
                string.Format(CultureInfo.InvariantCulture,
                    "field name length {0} exceeds Spark limit of {1}",
                    name.Length, maxLength));
        }
        if (!FieldNamePattern.IsMatch(name))
        {
            throw new ConversionException(
                "Invalid field name",
                string.Format(CultureInfo.InvariantCulture,
                    "field name '{0}' must start with a letter or underscore "
                    + "and contain only alphanumeric characters and underscores", name));
        }
        if (ReservedSqlKeywords.Contains(name.ToLowerInvariant()))
        {
            throw new ConversionException(
                "Invalid field name",
                string.Format(CultureInfo.InvariantCulture,
                    "field name '{0}' is a reserved SQL keyword and cannot be used "
                    + "without quoting", name));
        }
    }

    internal static IReadOnlySet<string> GetReservedKeywords() => ReservedSqlKeywords;
}
