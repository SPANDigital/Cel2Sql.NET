using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Cel2Sql.Cel;
using Cel2Sql.Schema;
using SchemaType = Cel2Sql.Schema.Schema;

namespace Cel2Sql.OpenSearch;

/// <summary>
/// Builds cel2sql schemas from OpenSearch index mappings and declares them as CEL object types.
///
/// <para>A mapping, as returned by <c>GET /&lt;index&gt;/_mapping</c>, becomes a
/// <see cref="SchemaType"/>: scalar field types map to CEL scalars, <c>object</c> fields become
/// nested schemas addressed by dot path (<c>p.dims.width</c>) and <c>nested</c> fields become
/// lists of nested schemas that CEL comprehensions iterate
/// (<c>p.variants.exists(v, v.sku == "A")</c>), which the OpenSearch dialect writes as
/// <c>EXISTS (SELECT * FROM p.variants AS v WHERE v.sku = 'A')</c>.</para>
///
/// <para>Each index is an object type named after it, and each object or nested field an
/// object type named by its dotted path (<c>products.dims</c>, <c>products.variants</c>).
/// <see cref="DeclareTypes"/> declares them all on a <see cref="CelEnvironmentBuilder"/>
/// (<see cref="CelEnvironmentBuilder.AddObjectType(string, IEnumerable{KeyValuePair{string, CelVarType}})"/>),
/// and <see cref="FindType"/> gives the type of a variable:</para>
///
/// <code>
/// var provider = new OpenSearchTypeProvider();
/// provider.LoadTableSchema("products", mappingResponseJson); // the body of GET /products/_mapping
/// CelEnvironment env = provider.DeclareTypes(CelEnvironment.NewBuilder())
///     .AddVariable("p", provider.FindType("products")!)
///     .Build();
/// string sql = Cel2SqlConverter.Convert(env.Compile("p.dims.width > 10.0"),
///     o => o.WithDialect(new OpenSearchDialect()));
/// </code>
///
/// <para><see cref="Schemas"/> holds the schemas by index name, for
/// <see cref="ConvertOptions.WithSchemas"/> when a variable is named after its index. The
/// provider does not need a connection: the caller passes the response body, or uses
/// <see cref="LoadTableSchemaAsync"/> with an <see cref="HttpClient"/> it has set up. Mappings
/// are read with <c>System.Text.Json</c>. Ported from the Go <c>opensearch/provider.go</c>.</para>
/// </summary>
public sealed class OpenSearchTypeProvider
{
    /// <summary>
    /// OpenSearch index naming rules: lowercase, must not start with <c>_</c>, <c>-</c> or
    /// <c>+</c>, and none of <c>\ / * ? " &lt; &gt; | , # :</c> or whitespace. The name is
    /// validated so that an alias pattern or wildcard is never accepted.
    /// </summary>
    private static readonly Regex ValidIndexName = new("^[a-z0-9][a-z0-9_.+-]{0,254}$", RegexOptions.CultureInvariant);

    /// <summary>The deepest nesting of object and nested properties accepted.</summary>
    public const int MaxMappingDepth = 32;

    /// <summary>Room for <see cref="MaxMappingDepth"/> levels of mapping (two JSON levels each) and the response around them.</summary>
    private static readonly JsonDocumentOptions JsonOptions = new() { MaxDepth = (2 * MaxMappingDepth) + 64 };

    private readonly Dictionary<string, SchemaType> _schemas = new(StringComparer.Ordinal);

    /// <summary>Creates a provider with no schemas; add them with <see cref="LoadTableSchema(string, string)"/>.</summary>
    public OpenSearchTypeProvider()
    {
    }

    /// <summary>Creates a provider over pre-defined schemas, keyed by index name.</summary>
    public OpenSearchTypeProvider(IReadOnlyDictionary<string, SchemaType>? schemas)
    {
        if (schemas == null)
        {
            return;
        }
        foreach ((string name, SchemaType schema) in schemas)
        {
            _schemas[name] = schema;
        }
    }

    /// <summary>The registered schemas, keyed by index name, for <see cref="ConvertOptions.WithSchemas"/>.</summary>
    public IReadOnlyDictionary<string, SchemaType> Schemas => _schemas;

    // ===== loading =====

    /// <summary>
    /// Registers the mapping of an index under the index name, from the body of a
    /// <c>GET /&lt;index&gt;/_mapping</c> response: <c>{"&lt;index&gt;": {"mappings": {...}}}</c>.
    /// When the name is an alias, the response is keyed by the concrete index, and a response
    /// with exactly one index is accepted.
    /// </summary>
    /// <exception cref="InvalidSchemaException">The index name is invalid, the response is
    /// malformed or does not hold the index, or the index has no mapped fields.</exception>
    public void LoadTableSchema(string indexName, string mappingResponseJson)
    {
        ValidateIndexName(indexName);
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(mappingResponseJson ?? "", JsonOptions);
        }
        catch (JsonException e)
        {
            throw new InvalidSchemaException(
                $"invalid schema: malformed mapping response for \"{indexName}\": {e.Message}", e);
        }
        using (doc)
        {
            LoadTableSchema(indexName, doc.RootElement);
        }
    }

    /// <summary>
    /// Registers the mapping of an index from an already parsed <c>GET /&lt;index&gt;/_mapping</c>
    /// response; see <see cref="LoadTableSchema(string, string)"/>.
    /// </summary>
    /// <exception cref="InvalidSchemaException">As for <see cref="LoadTableSchema(string, string)"/>.</exception>
    public void LoadTableSchema(string indexName, JsonElement mappingResponse)
    {
        ValidateIndexName(indexName);
        if (mappingResponse.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidSchemaException($"invalid schema: mapping response for \"{indexName}\" is not a JSON object");
        }
        Dictionary<string, JsonElement> indices = Properties(mappingResponse);
        if (!indices.TryGetValue(indexName, out JsonElement entry))
        {
            if (indices.Count != 1)
            {
                throw new InvalidSchemaException(string.Format(CultureInfo.InvariantCulture,
                    "invalid schema: mapping response for \"{0}\" contains {1} indices", indexName, indices.Count));
            }
            entry = indices.Values.Single();
        }
        if (entry.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidSchemaException($"invalid schema: index \"{indexName}\": malformed mapping");
        }
        IReadOnlyList<FieldSchema> fields;
        try
        {
            JsonElement? mappings = Properties(entry).TryGetValue("mappings", out JsonElement m) ? m : null;
            if (mappings == null || mappings.Value.ValueKind == JsonValueKind.Null)
            {
                throw new InvalidSchemaException("empty mapping");
            }
            fields = ParseMapping(mappings.Value);
        }
        catch (InvalidSchemaException e)
        {
            throw new InvalidSchemaException($"invalid schema: index \"{indexName}\": {e.Message}", e);
        }
        if (fields.Count == 0)
        {
            throw new InvalidSchemaException($"invalid schema: index \"{indexName}\" has no mapped fields");
        }
        _schemas[indexName] = new SchemaType(fields);
    }

    /// <summary>
    /// Fetches <c>GET &lt;index&gt;/_mapping</c> with <paramref name="client"/>, whose
    /// <see cref="HttpClient.BaseAddress"/> is the cluster's address and which carries any
    /// authentication the cluster needs, and registers the mapping as
    /// <see cref="LoadTableSchema(string, string)"/> does.
    /// </summary>
    /// <exception cref="InvalidSchemaException">The index name is invalid, or the mapping is
    /// as described for <see cref="LoadTableSchema(string, string)"/>.</exception>
    /// <exception cref="HttpRequestException">The request failed or did not succeed.</exception>
    public async Task LoadTableSchemaAsync(HttpClient client, string indexName, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ValidateIndexName(indexName);
        using HttpResponseMessage response = await client
            .GetAsync(new Uri(indexName + "/_mapping", UriKind.Relative), cancellationToken)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        string body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        LoadTableSchema(indexName, body);
    }

    private static void ValidateIndexName(string? indexName)
    {
        if (indexName == null || !ValidIndexName.IsMatch(indexName))
        {
            throw new InvalidSchemaException($"invalid schema: invalid index name \"{indexName}\"");
        }
    }

    // ===== mapping =====

    /// <summary>
    /// Converts the <c>"mappings"</c> object of a <c>GET _mapping</c> response, given as JSON
    /// text, into field schemas. Multi-fields (<c>"fields"</c>) are ignored, properties come in
    /// name order, and nesting is capped at <see cref="MaxMappingDepth"/> levels. A JSON
    /// <c>null</c> is a mapping with no properties.
    /// </summary>
    /// <exception cref="InvalidSchemaException">The text is empty or not a well-formed mapping.</exception>
    public static IReadOnlyList<FieldSchema> ParseMapping(string mappingsJson)
    {
        if (string.IsNullOrEmpty(mappingsJson))
        {
            throw new InvalidSchemaException("empty mapping");
        }
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(mappingsJson, JsonOptions);
        }
        catch (JsonException e)
        {
            throw new InvalidSchemaException("malformed mapping: " + e.Message, e);
        }
        using (doc)
        {
            return ParseMapping(doc.RootElement);
        }
    }

    /// <summary>
    /// Converts an already parsed <c>"mappings"</c> object into field schemas; see
    /// <see cref="ParseMapping(string)"/>.
    /// </summary>
    /// <exception cref="InvalidSchemaException">The value is not a well-formed mapping.</exception>
    public static IReadOnlyList<FieldSchema> ParseMapping(JsonElement mappings) =>
        PropertiesToFields(Node(mappings).Properties, 0);

    /// <summary>The subset of an OpenSearch field mapping needed to build a schema.</summary>
    private readonly record struct MappingNode(string Type, Dictionary<string, JsonElement> Properties);

    private static MappingNode Node(JsonElement? value)
    {
        if (value == null || value.Value.ValueKind == JsonValueKind.Null)
        {
            return new MappingNode("", new Dictionary<string, JsonElement>());
        }
        if (value.Value.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidSchemaException("malformed mapping: a field mapping is not a JSON object");
        }
        Dictionary<string, JsonElement> map = Properties(value.Value);
        string type = "";
        if (map.TryGetValue("type", out JsonElement t) && t.ValueKind != JsonValueKind.Null)
        {
            if (t.ValueKind != JsonValueKind.String)
            {
                throw new InvalidSchemaException("malformed mapping: \"type\" is not a string");
            }
            type = t.GetString()!;
        }
        var properties = new Dictionary<string, JsonElement>();
        if (map.TryGetValue("properties", out JsonElement p) && p.ValueKind != JsonValueKind.Null)
        {
            if (p.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidSchemaException("malformed mapping: \"properties\" is not a JSON object");
            }
            properties = Properties(p);
        }
        return new MappingNode(type, properties);
    }

    /// <summary>The members of a JSON object; of a repeated name, the last one, as in Go and Java.</summary>
    private static Dictionary<string, JsonElement> Properties(JsonElement obj)
    {
        var members = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (JsonProperty member in obj.EnumerateObject())
        {
            members[member.Name] = member.Value;
        }
        return members;
    }

    private static List<FieldSchema> PropertiesToFields(Dictionary<string, JsonElement> props, int depth)
    {
        if (depth > MaxMappingDepth)
        {
            throw new InvalidSchemaException(string.Format(CultureInfo.InvariantCulture,
                "mapping nesting exceeds {0} levels", MaxMappingDepth));
        }
        var fields = new List<FieldSchema>(props.Count);
        foreach ((string name, JsonElement value) in props.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            MappingNode node = Node(value);
            string type = node.Type.ToLowerInvariant();
            switch (type)
            {
                case "nested":
                    fields.Add(new FieldSchema(name, type, repeated: true, dimensions: 1,
                        schema: PropertiesToFields(node.Properties, depth + 1), elementType: "nested"));
                    break;
                case "object":
                case "":
                    // A field with properties and no explicit type is an object.
                    fields.Add(new FieldSchema(name, "object", schema: PropertiesToFields(node.Properties, depth + 1)));
                    break;
                case "flat_object":
                    fields.Add(new FieldSchema(name, type, isJson: true));
                    break;
                default:
                    fields.Add(new FieldSchema(name, type));
                    break;
            }
        }
        return fields;
    }

    // ===== CEL types =====

    /// <summary>
    /// The CEL type of an OpenSearch field type name: <c>keyword</c>, <c>text</c> and other
    /// string types are <c>string</c>; integer types <c>int</c>; floating-point types
    /// <c>double</c>; <c>boolean</c> <c>bool</c>; <c>binary</c> <c>bytes</c>; <c>date</c> and
    /// <c>date_nanos</c> <c>timestamp</c>; anything else (an object without known properties,
    /// <c>flat_object</c>, geo types) <c>dyn</c>.
    /// </summary>
    public static CelVarType CelType(string? opensearchType) =>
        (opensearchType ?? "").ToLowerInvariant() switch
        {
            "keyword" or "text" or "ip" or "constant_keyword" or "wildcard" or "match_only_text" or "search_as_you_type"
                => CelVarType.String,
            "byte" or "short" or "integer" or "long" or "unsigned_long" => CelVarType.Int,
            "float" or "half_float" or "scaled_float" or "double" => CelVarType.Double,
            "boolean" => CelVarType.Bool,
            "binary" => CelVarType.Bytes,
            "date" or "date_nanos" => CelVarType.Timestamp,
            _ => CelVarType.Dyn,
        };

    /// <summary>
    /// The object type of an index or of an object or nested field, by its dotted path
    /// (<c>products</c>, <c>products.dims</c>, <c>products.variants</c>); null for anything
    /// else. The type is declared by <see cref="DeclareTypes"/>.
    /// </summary>
    public CelVarType? FindType(string typeName) =>
        FindSchema(typeName) != null ? CelVarType.Object(typeName) : null;

    /// <summary>
    /// The fields of the object type <paramref name="typeName"/> (see <see cref="FindType"/>)
    /// with their CEL types, in the schema's order (name order for a parsed mapping); null when there is no such type. A field with a
    /// nested schema is the object type <c>&lt;typeName&gt;.&lt;field&gt;</c>, in a list when it
    /// is a <c>nested</c> (multi-valued) mapping; any other field is <see cref="CelType"/> of
    /// its type, in a list when it is repeated.
    /// </summary>
    public IReadOnlyList<KeyValuePair<string, CelVarType>>? FindFields(string typeName)
    {
        SchemaType? schema = FindSchema(typeName);
        return schema == null ? null : Fields(typeName, schema);
    }

    /// <summary>
    /// The name of every object type: each index and, recursively, each of its object and
    /// nested fields.
    /// </summary>
    public IReadOnlyList<string> TypeNames()
    {
        var names = new List<string>();
        foreach ((string name, SchemaType schema) in _schemas)
        {
            Collect(name, schema, (n, _) => names.Add(n));
        }
        return names;
    }

    /// <summary>
    /// Declares every object type (<see cref="TypeNames"/>) with its fields
    /// (<see cref="FindFields"/>) on <paramref name="builder"/>, and returns the builder.
    /// </summary>
    /// <exception cref="ArgumentException">The builder already declares a type of the same name.</exception>
    public CelEnvironmentBuilder DeclareTypes(CelEnvironmentBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        foreach ((string name, SchemaType schema) in _schemas)
        {
            Collect(name, schema, (n, s) => builder.AddObjectType(n, Fields(n, s)));
        }
        return builder;
    }

    private static void Collect(string name, SchemaType schema, Action<string, SchemaType> visit)
    {
        visit(name, schema);
        foreach (FieldSchema field in schema.Fields)
        {
            if (field.Schema.Count > 0)
            {
                Collect(name + "." + field.Name, new SchemaType(field.Schema), visit);
            }
        }
    }

    private static List<KeyValuePair<string, CelVarType>> Fields(string typeName, SchemaType schema) =>
        schema.Fields
            .Select(f => new KeyValuePair<string, CelVarType>(f.Name, FieldType(typeName, f)))
            .ToList();

    private static CelVarType FieldType(string typeName, FieldSchema field)
    {
        CelVarType type = field.Schema.Count == 0
            ? CelType(field.Type)
            : CelVarType.Object(typeName + "." + field.Name);
        return field.Repeated ? CelVarType.List(type) : type;
    }

    /// <summary>
    /// Resolves a dotted type name (index, or index.field.subfield) to the schema at that path.
    /// An index name may itself contain dots, so the longest index name the type name starts
    /// with is taken.
    /// </summary>
    private SchemaType? FindSchema(string typeName)
    {
        if (string.IsNullOrEmpty(typeName))
        {
            return null;
        }
        string? index = null;
        foreach (string name in _schemas.Keys)
        {
            if ((typeName == name || typeName.StartsWith(name + ".", StringComparison.Ordinal))
                && (index == null || name.Length > index.Length))
            {
                index = name;
            }
        }
        if (index == null)
        {
            return null;
        }
        SchemaType current = _schemas[index];
        if (typeName.Length == index.Length)
        {
            return current;
        }
        foreach (string part in typeName.Substring(index.Length + 1).Split('.'))
        {
            FieldSchema? field = current.FindField(part);
            if (field == null || field.Schema.Count == 0)
            {
                return null;
            }
            current = new SchemaType(field.Schema);
        }
        return current;
    }
}
