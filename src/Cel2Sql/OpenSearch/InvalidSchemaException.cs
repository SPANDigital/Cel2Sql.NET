namespace Cel2Sql.OpenSearch;

/// <summary>
/// An OpenSearch index mapping that cannot be turned into a schema: an invalid index name, a
/// malformed or empty mapping, or one nested too deeply. Go's <c>ErrInvalidSchema</c>.
/// </summary>
public sealed class InvalidSchemaException : Exception
{
    public InvalidSchemaException(string message)
        : base(message)
    {
    }

    public InvalidSchemaException(string message, Exception? innerException)
        : base(message, innerException)
    {
    }
}
