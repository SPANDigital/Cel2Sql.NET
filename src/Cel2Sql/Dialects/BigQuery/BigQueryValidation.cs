using System.Globalization;
using Cel2Sql.Errors;

namespace Cel2Sql.Dialects.BigQuery;

/// <summary>
/// BigQuery-specific field name validation and reserved keyword management.
/// Ported from the Go <c>dialect/bigquery/validation.go</c> implementation.
/// </summary>
internal static class BigQueryValidation
{
    /// <summary>Maximum identifier length in BigQuery.</summary>
    internal const int MaxIdentifierLength = 300;

    /// <summary>
    /// The BigQuery list of the conformance suite's SPEC.md, appendix "Reserved words"
    /// (<see cref="ReservedWords"/>).
    /// </summary>
    private static readonly IReadOnlySet<string> ReservedSqlKeywords = ReservedWords.BigQuery;

    /// <summary>
    /// Validates a field name for use as a BigQuery identifier.
    /// </summary>
    /// <param name="name">The field name to validate.</param>
    /// <exception cref="ConversionException">
    /// If the field name is empty, too long, contains invalid characters, or is a reserved keyword.
    /// </exception>
    internal static void ValidateFieldName(string? name)
        => FieldNameValidator.Validate(name, "BigQuery", MaxIdentifierLength, ReservedSqlKeywords);

    /// <summary>
    /// Returns the set of reserved SQL keywords for BigQuery.
    /// </summary>
    /// <returns>An unmodifiable set of lowercased reserved keywords.</returns>
    internal static IReadOnlySet<string> GetReservedKeywords() => ReservedSqlKeywords;
}
