using System.Globalization;
using Cel2Sql.Errors;

namespace Cel2Sql.Dialects.Sqlite;

/// <summary>
/// SQLite-specific field name validation and reserved keyword management.
/// Ported from the Go <c>dialect/sqlite/validation.go</c> implementation.
/// </summary>
internal static class SqliteValidation
{

    /// <summary>
    /// The Sqlite list of the conformance suite's SPEC.md, appendix "Reserved words"
    /// (<see cref="ReservedWords"/>).
    /// </summary>
    private static readonly IReadOnlySet<string> ReservedSqlKeywords = ReservedWords.Sqlite;

    /// <summary>
    /// Validates a field name for use as a SQLite identifier.
    /// </summary>
    /// <param name="name">The field name to validate.</param>
    /// <exception cref="ConversionException">
    /// If the field name is empty, contains invalid characters, or is a reserved keyword.
    /// </exception>
    internal static void ValidateFieldName(string? name)
        => FieldNameValidator.Validate(name, "SQLite", 0, ReservedSqlKeywords);

    /// <summary>
    /// Returns the set of reserved SQL keywords for SQLite.
    /// </summary>
    /// <returns>An unmodifiable set of lowercased reserved keywords.</returns>
    internal static IReadOnlySet<string> GetReservedKeywords() => ReservedSqlKeywords;
}
