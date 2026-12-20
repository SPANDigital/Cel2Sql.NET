using System.Net;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Cel2Sql.Cel;
using Cel2Sql.Dialects.OpenSearch;
using Cel2Sql.Errors;
using Cel2Sql.OpenSearch;
using Cel2Sql.Schema;
using Xunit;
using SchemaType = Cel2Sql.Schema.Schema;

namespace Cel2Sql.Tests.OpenSearch;

/// <summary>Ported from the Go <c>opensearch/provider_test.go</c> (by way of cel2sql4j's OpenSearchTypeProviderTest).</summary>
public class OpenSearchTypeProviderTest
{
    private static readonly string ProductsMapping =
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "OpenSearch", "testdata", "mapping.json"));

    private static OpenSearchTypeProvider ProductsProvider() =>
        new(new Dictionary<string, SchemaType>
        {
            ["products"] = new SchemaType(OpenSearchTypeProvider.ParseMapping(ProductsMapping)),
        });

    private static FieldSchema Field(string name, string type) => new(name, type);

    [Fact]
    public void NewTypeProvider()
    {
        var provider = new OpenSearchTypeProvider(new Dictionary<string, SchemaType>
        {
            ["users"] = new SchemaType(new[] { Field("id", "long"), Field("name", "keyword") }),
        });
        provider.Schemas.Should().ContainKey("users");
        new OpenSearchTypeProvider(null).Schemas.Should().BeEmpty();
    }

    [Theory]
    [InlineData("")]
    [InlineData("_hidden")]
    [InlineData("-leading")]
    [InlineData("Upper")]
    [InlineData("a/b")]
    [InlineData("idx; DROP")]
    [InlineData("logs-*")]
    [InlineData("a b")]
    [InlineData("a,b")]
    public void LoadTableSchemaRejectsInvalidNames(string name)
    {
        var provider = new OpenSearchTypeProvider();
        var load = () => provider.LoadTableSchema(name, "{\"x\": {\"mappings\": " + ProductsMapping + "}}");
        load.Should().Throw<InvalidSchemaException>().WithMessage("*invalid index name*");
    }

    [Fact]
    public async Task LoadTableSchemaAsyncRejectsInvalidNames()
    {
        using var client = new HttpClient(new StubHandler("{}"));
        var load = () => new OpenSearchTypeProvider().LoadTableSchemaAsync(client, "logs-*");
        await load.Should().ThrowAsync<InvalidSchemaException>().WithMessage("*invalid index name*");
    }

    [Fact]
    public void LoadTableSchemaReadsAMappingResponse()
    {
        var provider = new OpenSearchTypeProvider();
        provider.LoadTableSchema("products", "{\"products\": {\"mappings\": " + ProductsMapping + "}}");
        provider.Schemas["products"].FindField("variants").Should().NotBeNull();

        // An alias: the response is keyed by the concrete index, and holds exactly one.
        provider.LoadTableSchema("current", "{\"products-v2\": {\"mappings\": " + ProductsMapping + "}}");
        provider.Schemas.Keys.Should().BeEquivalentTo(new[] { "products", "current" });

        // An already parsed response.
        using JsonDocument doc = JsonDocument.Parse("{\"third\": {\"mappings\": " + ProductsMapping + "}}");
        provider.LoadTableSchema("third", doc.RootElement);
        provider.Schemas.Should().ContainKey("third");
    }

    [Fact]
    public void LoadTableSchemaErrors()
    {
        var provider = new OpenSearchTypeProvider();
        string m = "{\"mappings\": " + ProductsMapping + "}";
        ((Action)(() => provider.LoadTableSchema("products", "{\"a\": " + m + ", \"b\": " + m + "}")))
            .Should().Throw<InvalidSchemaException>().WithMessage("*contains 2 indices*");
        ((Action)(() => provider.LoadTableSchema("products", "{\"products\": {\"mappings\": {}}}")))
            .Should().Throw<InvalidSchemaException>().WithMessage("*no mapped fields*");
        ((Action)(() => provider.LoadTableSchema("products", "{\"products\": {}}")))
            .Should().Throw<InvalidSchemaException>().WithMessage("*empty mapping*");
        ((Action)(() => provider.LoadTableSchema("products", "{\"products\": ")))
            .Should().Throw<InvalidSchemaException>().WithMessage("*malformed*");
        ((Action)(() => provider.LoadTableSchema("products", "{\"products\": 1}")))
            .Should().Throw<InvalidSchemaException>().WithMessage("*malformed mapping*");
        ((Action)(() => provider.LoadTableSchema("products", "[]")))
            .Should().Throw<InvalidSchemaException>();
        provider.Schemas.Should().BeEmpty();
    }

    [Fact]
    public async Task LoadTableSchemaAsyncFetchesTheMapping()
    {
        var handler = new StubHandler("{\"products\": {\"mappings\": " + ProductsMapping + "}}");
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://opensearch.test:9200/") };
        var provider = new OpenSearchTypeProvider();
        await provider.LoadTableSchemaAsync(client, "products");
        handler.Requested.Should().Be("http://opensearch.test:9200/products/_mapping");
        provider.Schemas["products"].FindField("dims").Should().NotBeNull();

        var failing = new StubHandler("{}", HttpStatusCode.NotFound);
        using var failingClient = new HttpClient(failing) { BaseAddress = new Uri("http://opensearch.test:9200/") };
        var notFound = () => provider.LoadTableSchemaAsync(failingClient, "missing");
        await notFound.Should().ThrowAsync<HttpRequestException>();
    }

    private sealed class StubHandler(string body, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        public string? Requested { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requested = request.RequestUri?.ToString();
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
        }
    }

    [Fact]
    public void ParseMapping()
    {
        IReadOnlyList<FieldSchema> fields = OpenSearchTypeProvider.ParseMapping(ProductsMapping);
        Dictionary<string, FieldSchema> byName = fields.ToDictionary(f => f.Name);
        fields.Select(f => f.Name).Should().Equal(
            "active", "created_at", "description", "dims", "extra", "name", "price", "stock", "variants");

        byName["name"].Type.Should().Be("keyword");
        byName["description"].Type.Should().Be("text");
        byName["description"].Schema.Should().BeEmpty("multi-fields are not schema fields");
        byName["price"].Type.Should().Be("double");
        byName["stock"].Type.Should().Be("long");
        byName["active"].Type.Should().Be("boolean");
        byName["created_at"].Type.Should().Be("date");

        FieldSchema dims = byName["dims"];
        dims.Type.Should().Be("object");
        dims.Repeated.Should().BeFalse();
        dims.Schema.Select(f => f.Name).Should().Equal("height", "width");

        FieldSchema variants = byName["variants"];
        variants.Type.Should().Be("nested");
        variants.Repeated.Should().BeTrue();
        variants.Dimensions.Should().Be(1);
        variants.Schema.Should().HaveCount(3);
        FieldSchema attrs = variants.Schema[0];
        attrs.Name.Should().Be("attrs");
        attrs.Type.Should().Be("object");
        attrs.Schema.Select(f => f.Name).Should().Equal("color");

        byName["extra"].IsJson.Should().BeTrue();
    }

    [Fact]
    public void ParseMappingErrors()
    {
        ((Action)(() => OpenSearchTypeProvider.ParseMapping((string)null!))).Should().Throw<InvalidSchemaException>();
        ((Action)(() => OpenSearchTypeProvider.ParseMapping(""))).Should().Throw<InvalidSchemaException>();
        ((Action)(() => OpenSearchTypeProvider.ParseMapping("{\"properties\": "))).Should().Throw<InvalidSchemaException>();
        ((Action)(() => OpenSearchTypeProvider.ParseMapping("{\"properties\": {\"a\": {\"type\": 1}}}")))
            .Should().Throw<InvalidSchemaException>();
        ((Action)(() => OpenSearchTypeProvider.ParseMapping("{\"properties\": []}"))).Should().Throw<InvalidSchemaException>();
        OpenSearchTypeProvider.ParseMapping("{}").Should().BeEmpty();
        OpenSearchTypeProvider.ParseMapping("null").Should().BeEmpty();
    }

    [Fact]
    public void ParseMappingCapsNesting()
    {
        string deep = "{\"type\": \"keyword\"}";
        for (int i = 0; i < OpenSearchTypeProvider.MaxMappingDepth + 2; i++)
        {
            deep = "{\"properties\": {\"f\": " + deep + "}}";
        }
        ((Action)(() => OpenSearchTypeProvider.ParseMapping(deep)))
            .Should().Throw<InvalidSchemaException>().WithMessage("*nesting exceeds*");
    }

    [Fact]
    public void FindStructType()
    {
        OpenSearchTypeProvider provider = ProductsProvider();
        foreach (string name in new[] { "products", "products.dims", "products.variants", "products.variants.attrs" })
        {
            CelVarType? type = provider.FindType(name);
            type.Should().NotBeNull(name);
            type!.ToString().Should().Be(name);
        }
        foreach (string name in new[] { "missing", "products.name", "products.dims.width", "products.nope", "" })
        {
            provider.FindType(name).Should().BeNull(name);
        }
        provider.TypeNames().Should().BeEquivalentTo(
            "products", "products.dims", "products.variants", "products.variants.attrs");
    }

    [Fact]
    public void IndexNameWithADot()
    {
        var provider = new OpenSearchTypeProvider(new Dictionary<string, SchemaType>
        {
            ["logs.2024"] = new SchemaType(OpenSearchTypeProvider.ParseMapping(ProductsMapping)),
        });
        provider.FindType("logs.2024").Should().NotBeNull();
        provider.FindType("logs.2024.dims").Should().NotBeNull();
        provider.FindType("logs").Should().BeNull();
    }

    [Fact]
    public void FindStructFieldNames()
    {
        ProductsProvider().FindFields("products.dims")!.Select(f => f.Key).Should().Equal("height", "width");
        ProductsProvider().FindFields("missing").Should().BeNull();
    }

    [Theory]
    [InlineData("products", "name", "string")]
    [InlineData("products", "description", "string")]
    [InlineData("products", "price", "double")]
    [InlineData("products", "stock", "int")]
    [InlineData("products", "active", "bool")]
    [InlineData("products", "created_at", "google.protobuf.Timestamp")]
    [InlineData("products", "extra", "dyn")]
    [InlineData("products", "dims", "products.dims")]
    [InlineData("products", "variants", "list(products.variants)")]
    [InlineData("products.dims", "width", "double")]
    [InlineData("products.variants", "sku", "string")]
    [InlineData("products.variants", "attrs", "products.variants.attrs")]
    [InlineData("products.variants.attrs", "color", "string")]
    public void FindStructFieldType(string structType, string field, string want)
    {
        IReadOnlyList<KeyValuePair<string, CelVarType>> fields = ProductsProvider().FindFields(structType)!;
        fields.Single(f => f.Key == field).Value.ToString().Should().Be(want);
    }

    [Fact]
    public void FindStructFieldTypeMissing()
    {
        ProductsProvider().FindFields("products")!.Should().NotContain(f => f.Key == "nope");
        ProductsProvider().FindFields("missing").Should().BeNull();
    }

    [Fact]
    public void OtherTypes()
    {
        var provider = new OpenSearchTypeProvider(new Dictionary<string, SchemaType>
        {
            ["t"] = new SchemaType(new[]
            {
                Field("ip", "ip"), Field("b", "binary"), Field("f", "half_float"), Field("ts", "date_nanos"),
                Field("geo", "geo_point"), new FieldSchema("tags", "keyword", repeated: true, dimensions: 1),
            }),
        });
        var want = new Dictionary<string, string>
        {
            ["ip"] = "string", ["b"] = "bytes", ["f"] = "double",
            ["ts"] = "google.protobuf.Timestamp", ["geo"] = "dyn", ["tags"] = "list(string)",
        };
        provider.FindFields("t")!.ToDictionary(f => f.Key, f => f.Value.ToString()).Should().BeEquivalentTo(want);
    }

    // ===== end to end =====

    private static CelEnvironment Environment()
    {
        OpenSearchTypeProvider provider = ProductsProvider();
        return provider.DeclareTypes(CelEnvironment.NewBuilder())
            .AddVariable("p", provider.FindType("products")!)
            .Build();
    }

    public static IEnumerable<object[]> EndToEndCases()
    {
        // A nested field is a list of objects (its CEL type is a list of structs): exists() with
        // one comparison of a field of the element is a comparison on nested().
        yield return new object[]
        {
            "p.dims.width > 10.0 && p.variants.exists(v, v.sku == \"A\")",
            "p.dims.width > 10.0 AND nested(p.variants.sku, p.variants) = 'A'",
        };
        yield return new object[]
        {
            "p.variants.exists(v, v.attrs.color == \"red\")",
            "nested(p.variants.attrs.color, p.variants) = 'red'",
        };
        yield return new object[] { "!p.active || p.stock == 0", "p.active = false OR p.stock = 0" };
        yield return new object[]
        {
            "p.name in [\"a\", \"b\"] && p.created_at < timestamp(\"2024-06-01T00:00:00Z\")",
            "p.name IN ('a', 'b') AND p.created_at < CAST('2024-06-01T00:00:00Z' AS TIMESTAMP)",
        };
        yield return new object[] { "has(p.dims.height)", "p.dims.height IS NOT NULL" };
    }

    [Theory]
    [MemberData(nameof(EndToEndCases))]
    public void EndToEndConversion(string cel, string want)
    {
        CelAst ast = Environment().Compile(cel);
        Cel2SqlConverter.Convert(ast, o => o.WithDialect(new OpenSearchDialect())).Should().Be(want);
    }

    [Fact]
    public void AnUnknownFieldDoesNotCompile()
    {
        var compile = () => Environment().Compile("p.dims.depth > 1.0");
        compile.Should().Throw<ConversionException>();
    }

    /// <summary>
    /// all(), two comparisons that may match two different elements, comparing an object
    /// element as a whole, and the negation of exists() over a list of objects have no form on
    /// the plugin's current engine.
    /// </summary>
    [Theory]
    [InlineData("p.variants.all(v, v.qty > 0)")]
    [InlineData("p.variants.exists(v, v.qty > 0 && v.attrs.color == \"red\")")]
    [InlineData("p.variants.exists(v, v.qty != 0)")]
    [InlineData("!p.variants.exists(v, v.qty > 0)")]
    public void UnsupportedComprehensions(string cel)
    {
        CelAst ast = Environment().Compile(cel);
        var convert = () => Cel2SqlConverter.Convert(ast, o => o.WithDialect(new OpenSearchDialect()));
        convert.Should().Throw<ConversionException>()
            .Which.UserMessage.Should().Be(ErrorMessages.UnsupportedDialectFeature);
    }

    /// <summary>
    /// The provider's schemas, under the variable's name, go to WithSchemas: a flat_object
    /// field is a JSON field, read by dot path. (A variable named after its index would clash
    /// with the object type of the same name.)
    /// </summary>
    [Fact]
    public void SchemasGoToWithSchemas()
    {
        OpenSearchTypeProvider provider = ProductsProvider();
        CelAst ast = Environment().Compile(
            "p.extra.color == \"red\" && p.variants.exists(v, v.sku == \"A\") && p.active");
        var schemas = new Dictionary<string, SchemaType> { ["p"] = provider.Schemas["products"] };
        Cel2SqlConverter.Convert(ast, o => o.WithDialect(new OpenSearchDialect()).WithSchemas(schemas))
            .Should().Be(
                "p.extra.color = 'red' AND nested(p.variants.sku, p.variants) = 'A' AND p.active = true");
    }
}
