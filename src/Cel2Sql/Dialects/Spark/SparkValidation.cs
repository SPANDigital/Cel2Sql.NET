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
    /// <summary>
    /// No limit (0): the Spark SQL Reference documents none for a column name, and Spark 3.5.3
    /// and 4.3.0 create and read a column of 1,000 characters (conformance SPEC.md, "Limits",
    /// "Column names"; suite v0.31.0). Before v0.31.0 this was 128.
    /// </summary>
    internal const int MaxIdentifierLength = 0;

    /// <summary>Pattern for valid Spark identifiers (unquoted form): letter or underscore start, alphanumeric or underscore body.</summary>
    private static readonly Regex FieldNamePattern = new("^[a-zA-Z_][a-zA-Z0-9_]*$", RegexOptions.Compiled);

    /// <summary>
    /// The Spark list of the conformance suite's SPEC.md, appendix "Reserved words"
    /// (<see cref="ReservedWords"/>).
    /// </summary>
    private static readonly IReadOnlySet<string> ReservedSqlKeywords = ReservedWords.Spark;

    /// <summary>
    /// Validates a field name, or a lambda variable, which has no limit either (conformance
    /// SPEC.md, "Limits", Identifier length; suite v0.28.0).
    /// </summary>
    internal static void ValidateFieldName(string? name)
    {
        if (string.IsNullOrEmpty(name))
        {
            throw new ConversionException(
                "Invalid field name",
                "field name cannot be empty");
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
