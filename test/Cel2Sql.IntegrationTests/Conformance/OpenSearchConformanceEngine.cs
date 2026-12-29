using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cel2Sql.Conformance;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Xunit;

namespace Cel2Sql.IntegrationTests.Conformance;

/// <summary>
/// The conformance suite's fixtures loaded into an OpenSearch node, queried through its SQL
/// plugin, as SPEC.md ("rows") prescribes and the suite's own runner does.
///
/// OpenSearch is opt-in, as its node is large and slow to start:
/// <c>CEL2SQL_NET_OPENSEARCH_URL</c> names a running node (its indices for the suite's datasets
/// are replaced), and <c>CEL2SQL_NET_TEST_OPENSEARCH=1</c> starts the version SPEC.md lists as
/// the suite's CI does (one node, no security plugin, a 512 MB heap) with Testcontainers.
/// Without either, <see cref="Unavailable"/> says so and the OpenSearch rows checks are skipped.
///
/// There is no SQL DDL: each dataset is an index created from
/// <c>fixtures/opensearch/&lt;dataset&gt;.json</c> and filled from <c>&lt;dataset&gt;.ndjson</c>. A
/// query goes to <c>POST /_plugins/_sql?format=jdbc</c>, bound values in its <c>parameters</c>
/// array. A query that the plugin's current engine cannot plan falls back to its legacy engine;
/// SPEC.md ("OpenSearch") requires the current engine, so such a query fails here, as a query
/// error does. The current engine answers <c>_explain</c> with its plan under <c>root</c>.
/// </summary>
public sealed class OpenSearchConformanceEngine : IConformanceRowsEngine, IAsyncLifetime
{
    private static readonly string Image =
        "opensearchproject/opensearch:" + Fixtures.EngineVersion.Of("OPENSEARCH", "3.5.0");
    private const ushort Port = 9200;

    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(60) };
    private IContainer? _container;
    private string _url = "";

    public string Name => "opensearch";

    public string? Unavailable { get; private set; }

    /// <summary>The version of the node, or null without one.</summary>
    public string? Version { get; private set; }

    public async Task InitializeAsync()
    {
        string? url = Environment.GetEnvironmentVariable("CEL2SQL_NET_OPENSEARCH_URL");
        if (string.IsNullOrWhiteSpace(url))
        {
            if (Environment.GetEnvironmentVariable("CEL2SQL_NET_TEST_OPENSEARCH") != "1")
            {
                Unavailable = "set CEL2SQL_NET_TEST_OPENSEARCH=1 or CEL2SQL_NET_OPENSEARCH_URL to run OpenSearch";
                return;
            }
            _container = new ContainerBuilder(Image)
                .WithPortBinding(Port, true)
                .WithEnvironment("discovery.type", "single-node")
                .WithEnvironment("DISABLE_SECURITY_PLUGIN", "true")
                .WithEnvironment("DISABLE_INSTALL_DEMO_CONFIG", "true")
                .WithEnvironment("OPENSEARCH_JAVA_OPTS", "-Xms512m -Xmx512m")
                // The wait strategy escapes a query string in the path, so the cluster's health
                // is awaited in LoadFixtures.
                .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r
                    .ForPort(Port)
                    .ForPath("/_cluster/health")
                    .ForStatusCode(HttpStatusCode.OK)))
                .Build();
            await _container.StartAsync();
            url = $"http://{_container.Hostname}:{_container.GetMappedPublicPort(Port)}";
        }
        _url = url.TrimEnd('/');
        LoadFixtures();
    }

    public async Task DisposeAsync()
    {
        _http.Dispose();
        if (_container != null)
        {
            await _container.DisposeAsync();
        }
    }

    /// <summary>Loads every index of <c>fixtures/opensearch</c>, replacing any of the same name.</summary>
    private void LoadFixtures()
    {
        Request(HttpMethod.Get, "/_cluster/health?wait_for_status=yellow&timeout=50s", null, null, HttpStatusCode.OK);
        // The plugin runs each condition it cannot turn into a query as a new script; the
        // default limit, 75 every five minutes, is less than the cases need. And each query
        // opens a point-in-time context that stays open for a minute; the default limit, 300,
        // is less than the queries of one run (the rows checks run twice, once in Summary).
        Request(HttpMethod.Put, "/_cluster/settings",
            "{\"persistent\":{\"script.context.filter.max_compilations_rate\":\"10000/1m\","
            + "\"search.max_open_pit_context\":10000}}",
            "application/json", HttpStatusCode.OK);
        string dir = Path.Combine(ConformanceSuite.Instance.Directory, "fixtures", "opensearch");
        foreach (string mapping in Directory.GetFiles(dir, "*.json").OrderBy(f => f, StringComparer.Ordinal))
        {
            string index = Path.GetFileNameWithoutExtension(mapping);
            Request(HttpMethod.Delete, "/" + index, null, null, HttpStatusCode.OK, HttpStatusCode.NotFound);
            Request(HttpMethod.Put, "/" + index, File.ReadAllText(mapping, Encoding.UTF8), "application/json",
                HttpStatusCode.OK);
            JsonNode? bulk = Request(HttpMethod.Post, "/_bulk?refresh=true",
                File.ReadAllText(Path.Combine(dir, index + ".ndjson"), Encoding.UTF8), "application/x-ndjson",
                HttpStatusCode.OK);
            if (bulk?["errors"]?.GetValue<bool>() == true)
            {
                throw new InvalidOperationException($"fixtures/opensearch/{index}.ndjson: bulk load failed");
            }
        }
        Version = Request(HttpMethod.Get, "/", null, null, HttpStatusCode.OK)?["version"]?["number"]?.ToString();
    }

    public IReadOnlyCollection<long> QueryIds(string sql, IReadOnlyList<object?>? parameters)
    {
        var body = new JsonObject { ["query"] = sql };
        if (parameters is { Count: > 0 })
        {
            var array = new JsonArray();
            foreach (object? p in parameters)
            {
                array.Add(Parameter(p));
            }
            body["parameters"] = array;
        }
        string json = body.ToJsonString();
        JsonNode? result = Request(HttpMethod.Post, "/_plugins/_sql?format=jdbc", json, "application/json",
            HttpStatusCode.OK, HttpStatusCode.BadRequest, HttpStatusCode.InternalServerError,
            HttpStatusCode.ServiceUnavailable);
        if (result is not JsonObject obj || obj.ContainsKey("error") || obj["datarows"] is not JsonArray rows)
        {
            JsonNode? error = result is JsonObject o ? o["error"] : result;
            string message = error is JsonObject e
                ? $"{e["type"]}: {e["reason"]}: {e["details"]}"
                : error?.ToJsonString() ?? "no response";
            throw new InvalidOperationException(OneLine(message));
        }
        JsonNode? plan = Request(HttpMethod.Post, "/_plugins/_sql/_explain", json, "application/json", HttpStatusCode.OK);
        if (plan is not JsonObject p2 || !p2.ContainsKey("root"))
        {
            throw new InvalidOperationException("the query runs on the SQL plugin's legacy engine only");
        }
        return rows.Select(r => long.Parse(r![0]!.ToString(), System.Globalization.CultureInfo.InvariantCulture)).ToList();
    }

    /// <summary>A bound value as an entry of the SQL plugin's <c>parameters</c> array.</summary>
    private static JsonObject Parameter(object? value) => value switch
    {
        bool b => new JsonObject { ["type"] = "boolean", ["value"] = b },
        long or int or short or sbyte or byte or ushort or uint =>
            new JsonObject { ["type"] = "long", ["value"] = System.Convert.ToInt64(value) },
        double or float => new JsonObject { ["type"] = "double", ["value"] = System.Convert.ToDouble(value) },
        string s => new JsonObject { ["type"] = "string", ["value"] = s },
        _ => throw new ArgumentException("no OpenSearch parameter type for " + (value?.GetType().Name ?? "null")),
    };

    private JsonNode? Request(HttpMethod method, string path, string? body, string? contentType,
        params HttpStatusCode[] ok)
    {
        using var request = new HttpRequestMessage(method, _url + path);
        if (body != null)
        {
            request.Content = new StringContent(body, Encoding.UTF8);
            request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(contentType!);
        }
        using HttpResponseMessage response = _http.Send(request);
        string payload = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
        if (!ok.Contains(response.StatusCode))
        {
            throw new InvalidOperationException(
                $"{method} {path}: {(int)response.StatusCode} {OneLine(payload)}");
        }
        return string.IsNullOrWhiteSpace(payload) ? null : JsonNode.Parse(payload);
    }

    private static string OneLine(string s) => string.Join(' ', s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}
