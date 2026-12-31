using System.Globalization;
using Cel2Sql.Errors;

namespace Cel2Sql.Dialects.MySql;

/// <summary>
/// MySQL-specific field name validation and reserved keyword management.
/// Ported from the Go <c>dialect/mysql/validation.go</c> implementation.
/// </summary>
internal static class MySqlValidation
{
    /// <summary>Maximum identifier length in MySQL.</summary>
    internal const int MaxIdentifierLength = 64;

    /// <summary>
    /// The MySql list of the conformance suite's SPEC.md, appendix "Reserved words"
    /// (<see cref="ReservedWords"/>).
    /// </summary>
    private static readonly IReadOnlySet<string> ReservedSqlKeywords = ReservedWords.MySql;

    /// <summary>
    /// Validates a field name for use as a MySQL identifier.
    /// </summary>
    /// <param name="name">The field name to validate.</param>
    /// <exception cref="ConversionException">
    /// If the field name is empty, too long, contains invalid characters, or is a reserved keyword.
    /// </exception>
    internal static void ValidateFieldName(string? name)
        => FieldNameValidator.Validate(name, "MySQL", MaxIdentifierLength, ReservedSqlKeywords);

    /// <summary>MySQL's limit for an alias, in characters.</summary>
    internal const int MaxAliasLength = 256;

    /// <summary>As <see cref="ValidateFieldName"/>, with the alias limit of 256 characters.</summary>
    internal static void ValidateAliasName(string? name)
        => FieldNameValidator.Validate(name, "MySQL", MaxAliasLength, ReservedSqlKeywords);

    /// <summary>
    /// Returns the set of reserved SQL keywords for MySQL.
    /// </summary>
    /// <returns>An unmodifiable set of lowercased reserved keywords.</returns>
    internal static IReadOnlySet<string> GetReservedKeywords() => ReservedSqlKeywords;
}
