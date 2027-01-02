namespace Cel2Sql.Dialects;

/// <summary>
/// The JSON type a loop element read as JSON is compared as (conformance SPEC.md, "JSON key
/// chains", "Loop elements compared with a value").
/// </summary>
public enum JsonElementKind
{
    /// <summary>A JSON number, beside an int, a uint or a double.</summary>
    Number,

    /// <summary>A JSON string, beside a string.</summary>
    String,

    /// <summary>A JSON boolean, beside a bool.</summary>
    Bool,
}
