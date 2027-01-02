namespace Cel2Sql.Dialects;

/// <summary>
/// What <c>in</c> seeks in a JSON value (<see cref="IDialect.WriteJsonDynMembership"/>;
/// conformance SPEC.md, "JSON lists", "A value sought that is not a string literal").
/// </summary>
public enum JsonSought
{
    /// <summary>A string literal, or the placeholder bound to one.</summary>
    Literal,

    /// <summary>
    /// A column, whose NULL is CEL's <c>null</c>: in a list that holds a JSON null, in no
    /// other list and in no map's keys.
    /// </summary>
    Column,

    /// <summary>A JSON value, NULL where it is missing, where CEL fails.</summary>
    JsonValue,

    /// <summary>Any other expression, whose NULL is a failure (an index past the end).</summary>
    Expression,

    /// <summary>A number literal: equal to no string, and so in no map's keys.</summary>
    Number,
}
