using System.Globalization;
using Cel2Sql.Errors;

namespace Cel2Sql.Dialects.DuckDb;

/// <summary>
/// DuckDB-specific field name validation and reserved keyword management.
/// Ported from the Go <c>dialect/duckdb/validation.go</c> implementation.
/// </summary>
internal static class DuckDbValidation
{
    /// <summary>DuckDB has no maximum identifier length limit.</summary>
    internal const int MaxIdentifierLength = 0;

    /// <summary>
    /// The DuckDb list of the conformance suite's SPEC.md, appendix "Reserved words"
    /// (<see cref="ReservedWords"/>).
    /// </summary>
    private static readonly IReadOnlySet<string> ReservedSqlKeywords = ReservedWords.DuckDb;

    /// <summary>
    /// Validates a field name for use as a DuckDB identifier.
    /// </summary>
    /// <param name="name">The field name to validate.</param>
    /// <exception cref="ConversionException">
    /// If the field name is empty, contains invalid characters, or is a reserved keyword.
    /// </exception>
    internal static void ValidateFieldName(string? name)
        => FieldNameValidator.Validate(name, "DuckDB", MaxIdentifierLength, ReservedSqlKeywords);

    /// <summary>
    /// Returns the set of reserved SQL keywords for DuckDB.
    /// </summary>
    /// <returns>An unmodifiable set of lowercased reserved keywords.</returns>
    internal static IReadOnlySet<string> GetReservedKeywords() => ReservedSqlKeywords;
}
