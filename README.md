# Cel2Sql.NET

A .NET library that converts [CEL (Common Expression Language)](https://cel.dev/) expressions into SQL WHERE clauses. Write filter expressions once in CEL and target any supported SQL dialect.

Cel2Sql.NET is a .NET port of [cel2sql](https://github.com/SPANDigital/cel2sql), the original Go library, with the same API design, dialect coverage and test cases. CEL parsing and type-checking are provided by the [Cel.NET](https://github.com/rayokota/cel.net) library (a .NET port of cel-java). See [The cel2sql family](#the-cel2sql-family) for the other implementations.

<!-- Restore when Cel2Sql is published to NuGet:
[![NuGet](https://img.shields.io/nuget/v/Cel2Sql.svg)](https://www.nuget.org/packages/Cel2Sql)
[![NuGet Downloads](https://img.shields.io/nuget/dt/Cel2Sql.svg)](https://www.nuget.org/packages/Cel2Sql)
-->
[![CI](https://github.com/SPANDigital/Cel2Sql.NET/actions/workflows/ci.yml/badge.svg)](https://github.com/SPANDigital/Cel2Sql.NET/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/License-MIT-green.svg)](LICENSE)
[![.NET 8.0](https://img.shields.io/badge/.NET-8.0-512BD4?logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/)

[![PostgreSQL](https://img.shields.io/badge/PostgreSQL-4169E1?logo=postgresql&logoColor=white)](https://www.postgresql.org/)
[![MySQL](https://img.shields.io/badge/MySQL-4479A1?logo=mysql&logoColor=white)](https://www.mysql.com/)
[![SQLite](https://img.shields.io/badge/SQLite-003B57?logo=sqlite&logoColor=white)](https://www.sqlite.org/)
[![DuckDB](https://img.shields.io/badge/DuckDB-FFF000?logo=duckdb&logoColor=black)](https://duckdb.org/)
[![BigQuery](https://img.shields.io/badge/BigQuery-669DF6?logo=googlebigquery&logoColor=white)](https://cloud.google.com/bigquery)
[![Spark](https://img.shields.io/badge/Apache%20Spark-E25A1C?logo=apachespark&logoColor=white)](https://spark.apache.org/)
[![OpenSearch](https://img.shields.io/badge/OpenSearch-005EB8?logo=opensearch&logoColor=white)](https://opensearch.org/)

## Features

- **7 SQL dialects** &mdash; PostgreSQL, MySQL, SQLite, DuckDB, BigQuery, Apache Spark, OpenSearch SQL
- **Parameterized queries** &mdash; literal values become bound parameters instead of SQL text
- **Index analysis** &mdash; dialect-specific index recommendations for your query patterns
- **JSON/JSONB support** &mdash; field access, existence checks, array operations
- **Array comprehensions** &mdash; `all`, `exists`, `exists_one`, `map`, `filter`
- **Timestamp arithmetic** &mdash; durations, intervals, EXTRACT, timezone handling
- **Regex with ReDoS protection** &mdash; RE2 pattern conversion per dialect
- **Security limits** &mdash; configurable max recursion depth and output length

## Installation

Cel2Sql.NET has not been released to NuGet yet. Until the first tagged release, build it
from source and add a project reference:

```bash
git clone https://github.com/SPANDigital/Cel2Sql.NET.git
dotnet add <your-project>.csproj reference Cel2Sql.NET/src/Cel2Sql/Cel2Sql.csproj
```

Or add a `ProjectReference` to your project file:

```xml
<ProjectReference Include="path/to/Cel2Sql.NET/src/Cel2Sql/Cel2Sql.csproj" />
```

**Requirements:** .NET 8.0 or later.

## Quick Start

### Basic Conversion

```csharp
using Cel2Sql;
using Cel2Sql.Cel;

// 1. Build a CEL environment with your variable declarations
var env = CelEnvironment.NewBuilder()
    .AddVariable("name", CelVarType.String)
    .AddVariable("age", CelVarType.Int)
    .Build();

// 2. Compile (parse + type-check) the CEL expression
CelAst ast = env.Compile("name == \"alice\" && age > 21");

// 3. Convert to SQL (defaults to PostgreSQL)
string sql = Cel2SqlConverter.Convert(ast);
// => "name = 'alice' AND age > 21"
```

### Choosing a Dialect

```csharp
using Cel2Sql;
using Cel2Sql.Cel;
using Cel2Sql.Dialects.Postgres;
using Cel2Sql.Dialects.MySql;
using Cel2Sql.Dialects.Sqlite;
using Cel2Sql.Dialects.DuckDb;
using Cel2Sql.Dialects.BigQuery;
using Cel2Sql.Dialects.Spark;
using Cel2Sql.Dialects.OpenSearch;

var env = CelEnvironment.NewBuilder()
    .AddVariable("age", CelVarType.Int)
    .Build();
CelAst ast = env.Compile("age > 21");

string pg     = Cel2SqlConverter.Convert(ast);                                       // PostgreSQL (default)
string pgExpl = Cel2SqlConverter.Convert(ast, o => o.WithDialect(new PostgresDialect()));
string mysql  = Cel2SqlConverter.Convert(ast, o => o.WithDialect(new MySqlDialect()));
string sqlite = Cel2SqlConverter.Convert(ast, o => o.WithDialect(new SqliteDialect()));
string duckdb = Cel2SqlConverter.Convert(ast, o => o.WithDialect(new DuckDbDialect()));
string bq     = Cel2SqlConverter.Convert(ast, o => o.WithDialect(new BigQueryDialect()));
string spark  = Cel2SqlConverter.Convert(ast, o => o.WithDialect(new SparkDialect()));
string os     = Cel2SqlConverter.Convert(ast, o => o.WithDialect(new OpenSearchDialect())); // the SQL plugin, POST _plugins/_sql
```

### Parameterized Queries

Literal values are replaced with placeholders and returned separately, so they reach the database as bound parameters and never as SQL text:

```csharp
using Cel2Sql;
using Cel2Sql.Cel;

var env = CelEnvironment.NewBuilder()
    .AddVariable("age", CelVarType.Int)
    .Build();
CelAst ast = env.Compile("age == 18");

ConvertResult result = Cel2SqlConverter.ConvertParameterized(ast);

string sql = result.Sql;
// PostgreSQL: "age = $1"
// MySQL:      "age = ?"

IReadOnlyList<object?> parameters = result.Parameters;
// [18]
```

Booleans and nulls are always inlined (never parameterized) so the database can plan the query optimally.

A few string constants are written into the SQL text in both modes, because they shape the
query itself: `matches()` regex patterns, constant `startsWith()` / `endsWith()` patterns,
`format()` format strings, `duration()` values and JSON field names. They are escaped as
string literals for the target dialect, including the backslash on MySQL, BigQuery and
Spark, where it is an escape character inside a quoted string. That escaping assumes each
database's default settings: `NO_BACKSLASH_ESCAPES` off on MySQL,
`standard_conforming_strings` on in PostgreSQL, and
`spark.sql.parser.escapedStringLiterals` off on Spark.

## Advanced Usage

### Index Analysis

Get dialect-specific index recommendations for your query patterns:

```csharp
using Cel2Sql;
using Cel2Sql.Cel;
using Cel2Sql.Dialects;
using Cel2Sql.Dialects.Postgres;

var env = CelEnvironment.NewBuilder()
    .AddVariable("name", CelVarType.String)
    .AddVariable("age", CelVarType.Int)
    .Build();
CelAst ast = env.Compile("name == \"alice\" && age > 21");

AnalyzeResult result = Cel2SqlConverter.AnalyzeQuery(ast, o => o.WithDialect(new PostgresDialect()));

Console.WriteLine(result.Sql);
// "name = 'alice' AND age > 21"

foreach (IndexRecommendation rec in result.Recommendations)
{
    Console.WriteLine(rec.Column);      // "name", "age"
    Console.WriteLine(rec.IndexType);   // "BTREE"
    Console.WriteLine(rec.Expression);  // "CREATE INDEX idx_name ON table_name (name);"
    Console.WriteLine(rec.Reason);      // why this index helps
}
```

> Index analysis is a no-op on Spark and OpenSearch (which indexes every mapped field itself) &mdash; `AnalyzeQuery` returns an empty `Recommendations` list because indexing on Spark is storage-layer-specific (Delta Z-order vs Iceberg sort vs plain Parquet) and not portable.

### JSON/JSONB Field Schemas

Define schemas to enable JSON field access and type-aware conversions:

```csharp
using Cel2Sql;
using Cel2Sql.Cel;
using Cel2Sql.Dialects.Postgres;
using Cel2Sql.Schema;

var schema = new Schema(new[]
{
    new FieldSchema("metadata", "jsonb", isJson: true, isJsonb: true),
});

string sql = Cel2SqlConverter.Convert(ast, o => o
    .WithDialect(new PostgresDialect())
    .WithSchemas(new Dictionary<string, Schema> { ["default"] = schema }));
```

### Row-typed variables (object types)

A variable can be typed as a row of a table: declare the table as an object type, one CEL type
per column, with `AddObjectType`, and the variable with `CelVarType.Object`. A column is then
typed by the declaration, and a name that is not a column is rejected when the expression is
compiled. Pass the table's `Schema` under the variable's name to `WithSchemas`, so that the
columns held as JSON become JSON access:

```csharp
CelEnvironment env = CelEnvironment.NewBuilder()
    .AddObjectType("product",
        ("name", CelVarType.String),
        ("price", CelVarType.Double),
        ("metadata", CelVarType.Dyn),                      // a jsonb column
        ("tags", CelVarType.List(CelVarType.String)),      // a jsonb array
        ("items", CelVarType.List(CelVarType.Dyn)))        // a jsonb array of objects
    .AddVariable("product", CelVarType.Object("product"))
    .Build();

var schemas = new Dictionary<string, Schema>
{
    ["product"] = new Schema(new[]
    {
        new FieldSchema("name", "text"),
        new FieldSchema("price", "double precision"),
        new FieldSchema("metadata", "jsonb", isJson: true, isJsonb: true),
        new FieldSchema("tags", "jsonb", repeated: true, dimensions: 1, isJson: true, isJsonb: true, elementType: "text"),
        new FieldSchema("items", "jsonb", repeated: true, dimensions: 1, isJson: true, isJsonb: true, elementType: "jsonb"),
    }),
};

CelAst ast = env.Compile(
    "product.price > 1.5 && product.metadata.specs.color == \"red\" && product.items.exists(i, has(i.sku.code))");
string sql = Cel2SqlConverter.Convert(ast, o => o.WithSchemas(schemas));
// product.price > 1.5 AND product.metadata->'specs'->>'color' = 'red'
//   AND EXISTS (SELECT 1 FROM jsonb_array_elements(product.items) AS i WHERE jsonb_extract_path(i, 'sku', 'code') IS NOT NULL)

env.Compile("product.no_such_column == 1");   // throws ConversionException
```

`product.column` is the qualified column, so the SQL runs where the table (or an alias) is named
`product`. Only the last step of a nested JSON access is extracted as text; MySQL writes the
path as one (`product.metadata->>'$.specs.color'`), BigQuery uses `JSON_QUERY` for the inner
steps. A comprehension over a JSON array gives its elements as text, or as JSON values when it
reads fields of them (`i.sku.code`). An object type may have a field of another object type
declared on the same builder; `Build()` throws for an object type that is not declared. The type
is for type-checking only: an expression is translated, never evaluated.

### SQL date and time types

CEL has timestamps and durations, but no SQL `DATE`, `TIME`, `DATETIME` or `INTERVAL`.
`AddSqlDateTypes()` declares them as CEL abstract types (`SqlTypes.Date`, `SqlTypes.Time`,
`SqlTypes.DateTime`, `SqlTypes.Interval`, `SqlTypes.DatePart`; the names of the Go library's
`sqltypes` package) together with what uses them, the conformance suite's `sql-datetime`
environment:

```csharp
CelEnvironment env = CelEnvironment.NewBuilder()
    .AddSqlDateTypes()
    .AddVariable("birthday", SqlTypes.Date)
    .AddVariable("fixed_time", SqlTypes.Time)
    .AddVariable("scheduled_at", SqlTypes.DateTime)   // a date and time without a zone
    .Build();

Cel2SqlConverter.Convert(env.Compile("birthday + interval(1, MONTH) > date(\"2000-01-01\")"));
// birthday + INTERVAL '1 MONTH' > DATE('2000-01-01')
Cel2SqlConverter.Convert(env.Compile("scheduled_at.getMonth() == 0"));
// EXTRACT(MONTH FROM scheduled_at) - 1 = 0
```

| CEL | PostgreSQL | Notes |
|---|---|---|
| `date("2000-01-01")` | `DATE('2000-01-01')` | the same on every dialect |
| `date(y, m, d)` | `make_date(y, m, d)` | `DATE(y, m, d)` on BigQuery, `date(printf(...))` on SQLite; MySQL and OpenSearch throw |
| `time("09:00:00")` | `CAST('09:00:00' AS TIME)` | `TIME(...)` on SQLite (`CAST` is a number there); on Spark it needs 4.1 or later |
| `datetime("2024-01-15 09:30:00")` | `CAST(... AS TIMESTAMP)` | `DATETIME` on MySQL and BigQuery, `TIMESTAMP_NTZ` on Spark, `datetime(...)` on SQLite |
| `datetime(d, t)` | `(d + t)` | `TIMESTAMP(d, t)` on MySQL, `DATETIME(d, t)` on BigQuery; Spark and OpenSearch throw |
| `timestamp(dt, "Asia/Tokyo")` | `(dt AT TIME ZONE 'Asia/Tokyo')` | the instant the zone's clocks show `dt`: `CONVERT_TZ` on MySQL, `TIMESTAMP(dt, z)` on BigQuery, `to_utc_timestamp` on Spark; SQLite and OpenSearch throw |
| `current_date()` | `CURRENT_DATE` | |
| `current_datetime("UTC")` | `(CURRENT_TIMESTAMP AT TIME ZONE 'UTC')` | SQLite and OpenSearch throw |
| `interval(1, MONTH)` | `INTERVAL '1 MONTH'` | `INTERVAL 1 MONTH`; `'+'\|\|1\|\|' months'` on SQLite |
| `interval(-2, DAY)` | `INTERVAL '-2 DAY'` | `INTERVAL -2 DAY`; `INTERVAL (-2) DAY` on DuckDB; `(-2)\|\|' days'` on SQLite |
| `interval(age - 19, DAY)` | `(age - 19) * INTERVAL '1 DAY'` | `INTERVAL age - 19 DAY` on MySQL, BigQuery and OpenSearch; `INTERVAL (age - 19) DAY` on DuckDB; `(age - 19) * INTERVAL 1 DAY` on Spark; `(age - 19)\|\|' days'` on SQLite |
| `birthday + interval(1, MONTH)` | `birthday + INTERVAL '1 MONTH'` | `DATE_ADD(...)` on OpenSearch, `date(birthday, '+'\|\|1\|\|' months')` on SQLite |
| `birthday - interval(-2, DAY)` | `birthday - INTERVAL '-2 DAY'` | `DATE_SUB(...)` on OpenSearch, `date(birthday, -(-2)\|\|' days')` on SQLite |
| `fixed_time + interval(1, HOUR)` | `fixed_time + INTERVAL '1 HOUR'` | `TIME_ADD(fixed_time, INTERVAL 1 HOUR)` on BigQuery, `CAST(DATE_ADD(...) AS TIME)` on OpenSearch, `time(fixed_time, '+'\|\|1\|\|' hours')` on SQLite |

The date parts are the constants `YEAR`, `MONTH`, `DAY`, `HOUR`, `MINUTE` and `SECOND`. `+` and `-`
of a date, time, datetime or timestamp and an interval, `<`, `<=`, `>`, `>=` between two values of
the same type, and the accessors `getFullYear()`, `getMonth()`, `getDayOfMonth()` (dates and
datetimes) and `getHours()`, `getMinutes()` and `getSeconds()` (times and datetimes) are declared; the accessors count as they do
for a timestamp. The quantity of an interval is bound in the parameterized conversion, a literal
too: `($1) * INTERVAL '1 MONTH'` on PostgreSQL, `INTERVAL ? MONTH` on MySQL, `INTERVAL ($1) MONTH`
on DuckDB, `(?) * INTERVAL 1 MONTH` on Spark, `(?)||' months'` on SQLite (conformance SPEC.md,
"Intervals").

### OpenSearch Index Mappings

OpenSearch is a search engine, not a relational database: its SQL has no arrays, no JSON
functions and no subqueries as values. Object fields are addressed by dot path. The SQL written
is what the SQL plugin's current engine runs (the rules of the conformance suite's SPEC.md,
"OpenSearch", checked on OpenSearch 3.5.0):

- A boolean field used as a condition is `active = true`; `x == true` is `x = true`,
  `x != true` is `NOT x = true` and `!active` is `active = false` (no `IS TRUE`/`IS FALSE`).
- A boolean literal that is a condition is `1 = 1` or `1 = 0`: `age > 40 && false` is
  `age > 40 AND 1 = 0`, `!false` is `1 = 1`. The SQL plugin drops a bare `TRUE` or `FALSE` in a
  condition (`WHERE false` selects every document).
- `NOT` is a `must_not` query that also selects documents whose field is missing, so `!` is
  pushed down to the leaves: `!(a && b)` is `NOT a OR NOT b`, a comparison takes the inverse
  operator (`page.title != 'test'`), `!(x in [a, b])` is `x != a AND x != b`. Any other operand
  of `!` is unsupported, `!` of `exists()` included.
- A column compared with `!=` is `NOT x = v`, which like CEL's `null != v` selects a document
  with no `x`; so `x = v` and `NOT x = v` are each other's negation, and `!(x in [a, b])` is
  `NOT x = a AND NOT x = b`. In a conditional's condition, which runs as a script, `x == v` is
  `x IS NOT NULL AND x = v`. An integer literal next to a branch that is not one is
  `CAST(n AS LONG)`: the branches of a `CASE` must have one type.
- `exists()` is a predicate on the multi-valued field: `tags.exists(t, t == "a")` is
  `tags = 'a'`, `[17, 45].exists(a, a == age)` is `(17 = age OR 45 = age)`, and over a `nested`
  field (a list of objects) `p.variants.exists(v, v.sku == "A")` is
  `nested(p.variants.sku, p.variants) = 'A'`. Only one comparison of the element (or of one
  field of it) with a constant is translated, and only where it is run as a query: as the
  condition of a conditional or an operand of a comparison (`tags.exists(...) == true`) it
  would run in a script, which sees one value of the field, and is unsupported.
- `startsWith`/`endsWith` are `LOCATE(p, s) = 1` and `LOCATE(REVERSE(q), REVERSE(s)) = 1`
  (`LIKE` ignores case); `matches` is `(s REGEXP '[\\s\\S]*(?:p)[\\s\\S]*') = 1`, since
  `REGEXP` matches the whole string; unary minus of a column is `0 - x`; a `SUBSTRING` bound
  that is not a literal is `CAST(x AS INT)`.

Bytes literals, `split()`/`join()`, list indexing, `size()` of a list or a string (`LENGTH`
counts bytes), `lastIndexOf()`, list `+`, `format()`, `all()`, `exists_one()`, `map()`,
`filter()`, any other `exists()`, `has()` on a JSON or map key (a JSON null is not indexed),
membership in anything but a literal list, and timestamp accessors with a time zone throw
`ConversionException` with the user message `ErrorMessages.UnsupportedDialectFeature`
("Unsupported dialect feature").

`OpenSearchTypeProvider` (in `Cel2Sql.OpenSearch`) builds schemas from an index mapping (the
body of `GET /<index>/_mapping`, read with `System.Text.Json`) and declares them as object types:

```csharp
using Cel2Sql.OpenSearch;

var provider = new OpenSearchTypeProvider();
provider.LoadTableSchema("products", mappingResponseJson);   // throws InvalidSchemaException
// or: await provider.LoadTableSchemaAsync(httpClient, "products");  // GET products/_mapping

CelEnvironment env = provider.DeclareTypes(CelEnvironment.NewBuilder())
    .AddVariable("p", provider.FindType("products")!)
    .Build();

CelAst ast = env.Compile("p.dims.width > 10.0 && p.variants.exists(v, v.sku == \"A\")");
string sql = Cel2SqlConverter.Convert(ast, o => o.WithDialect(new OpenSearchDialect()));
// p.dims.width > 10.0 AND nested(p.variants.sku, p.variants) = 'A'
```

Keyword and text fields are `string`, integer types `int`, floating-point types `double`,
`boolean` `bool`, `binary` `bytes`, `date` and `date_nanos` `timestamp`, and anything else
`dyn`. An `object` field (or one with `properties` and no type) is an object type named by its
path (`products.dims`); a `nested` field is a list of such objects; a `flat_object` is a JSON
field. `provider.Schemas` holds the schemas by index name; pass one under the variable's name to
`WithSchemas` (`["p"] = provider.Schemas["products"]`). `OpenSearchTypeProvider.ParseMapping(json)`
turns just the `"mappings"` object into field schemas.

### Configuration Options

All options are set via fluent `With...` calls on `ConvertOptions`. Pass them inline as
`params Action<ConvertOptions>[]`, or build a `ConvertOptions` once and reuse it:

```csharp
using Cel2Sql;
using Cel2Sql.Dialects.Postgres;

string sql = Cel2SqlConverter.Convert(ast, o => o
    .WithDialect(new PostgresDialect())                                 // SQL dialect (default: PostgreSQL)
    .WithSchemas(schemas)                                               // Schema map for JSON field detection
    .WithJsonVariables("context", "tags")                              // Flat JSONB columns (use ->> instead of .)
    .WithColumnAliases(new Dictionary<string, string> { ["name"] = "usr_name" }) // CEL identifier -> SQL column rename
    .WithParamStartIndex(5)                                            // Embed in larger query: placeholders start at $5
    .WithMaxDepth(100)                                                 // Max AST recursion depth (default: 100)
    .WithMaxOutputLength(50000)                                        // Max SQL output length (default: 50,000)
    .WithLogger(logger));                                              // ILogger for debugging
```

**Flat JSONB columns** &mdash; mark variables typed as JSONB columns so dot-access uses
JSON operators rather than plain SQL dot notation:

```csharp
// CEL: context.host == "web-1"
// Without:                            context.host = 'web-1'
// With .WithJsonVariables("context"): context->>'host' = 'web-1'
```

**Column aliases** &mdash; map user-facing CEL names to actual database column names
(e.g. when columns are prefixed). Alias values are validated against the dialect's identifier rules:

```csharp
string sql = Cel2SqlConverter.Convert(ast, o => o
    .WithColumnAliases(new Dictionary<string, string>
    {
        ["name"] = "usr_name",
        ["active"] = "usr_active",
    }));
// CEL: name == "Alice"  ->  SQL: usr_name = 'Alice'
```

**Parameter start index** &mdash; useful when embedding the generated SQL into a larger
pre-parameterized query so placeholders don't clash:

```csharp
ConvertResult res = Cel2SqlConverter.ConvertParameterized(ast, o => o.WithParamStartIndex(5));
// PostgreSQL: name = $5 AND age > $6
// Caller appends res.Parameters to their args at positions 5+.
```

### Power users: bring your own Cel.NET AST

If you already hold a type-checked Cel.NET `Ast`, wrap it directly with
`CelAst.FromCelNet(ast)` instead of going through `CelEnvironment`.

## Supported CEL Functions

| Category | Functions |
|---|---|
| String predicates | `contains`, `startsWith`, `endsWith`, `matches`, `size` |
| String manipulation | `lowerAscii`, `upperAscii`, `trim`, `charAt`, `indexOf`, `lastIndexOf`, `substring`, `replace`, `reverse`, `split`, `join`, `format` |
| Type conversion | `bool`, `bytes`, `double`, `int`, `string`, `duration`, `timestamp` |
| Timestamp extraction | `getFullYear`, `getMonth`, `getDate`, `getDayOfMonth`, `getDayOfYear`, `getDayOfWeek`, `getHours`, `getMinutes`, `getSeconds`, `getMilliseconds` |
| Comprehensions | `all`, `exists`, `exists_one`, `map`, `filter` |

> **Timestamp accessors follow the CEL language definition** &mdash; `getMonth()` is 0 to 11,
> `getDate()` 1 to 31, `getDayOfMonth()` 0 to 30, `getDayOfWeek()` 0 for Sunday, `getDayOfYear()`
> counts from 0, `getSeconds()` is a whole number and `getMilliseconds()` 0 to 999. The SQL
> adjusts where the database counts differently (`EXTRACT(MONTH FROM x) - 1`). With a zone
> argument, such as `getHours("Asia/Tokyo")`, the value is taken in that zone; SQLite has no
> time zone data and throws.

> **Functions the CEL standard library does not declare** &mdash; `int(bool)` and `bool(int)` are
> translated to casts, but CEL itself has no such overloads, so declare them on the environment:
> `builder.AddFunction("int", "bool_to_int", CelVarType.Int, CelVarType.Bool)`. Member functions
> such as `format` are declared with `AddMemberFunction`.

> **Note on `format()`** &mdash; supported on PostgreSQL (via `FORMAT()`), BigQuery (via `FORMAT()`),
> SQLite and DuckDB (via `printf()`). MySQL and OpenSearch throw because they have no printf-style FORMAT.
> Only `%s`, `%d`, `%f` specifiers are accepted; format strings are bounded to 1000 characters.

> **Note on `split()`** &mdash; MySQL and SQLite throw a `ConversionException` ("Unsupported
> operation"): neither has a function that splits a string into an array. `size()` of a split is
> NULL for a NULL string, as CEL fails on `null.split()`, so it takes no `COALESCE(..., 0)`:
> `CARDINALITY(regexp_split_to_array(name, '***=' || ' '))` on PostgreSQL (`ARRAY_LENGTH(a, 1)` is
> NULL for an empty array), `array_length(STRING_SPLIT(...))` on DuckDB, `ARRAY_LENGTH(SPLIT(...))` on
> BigQuery and `array_size(split(...))` on Spark (conformance SPEC.md, "Splitting a string"). On
> PostgreSQL the split is `regexp_split_to_array(s, '***=' || d)`: the director `***=` makes the
> delimiter a literal string, `"".split(d)` is `{""}` and an empty delimiter splits into
> characters, as in CEL (`STRING_TO_ARRAY` gave `{}` and `{s}`).
>
> `split(d, n)` takes an integer literal `n`, written into the SQL as a number; any other limit
> throws ("Unsupported expression type"). A negative limit is no limit; 0 is
> `CASE WHEN s IS NOT NULL THEN ARRAY[]::text[] END` and 1 `CASE WHEN s IS NOT NULL THEN ARRAY[s] END`
> (the empty list and the list of `s` in each dialect's form); 2 or more keep the rest of the
> string in the last piece: `split(s, d, n)` on Spark, and elsewhere
> `CASE WHEN CARDINALITY(A) > n THEN (A)[1:n-1] || ARRAY_TO_STRING((A)[n:], d) ELSE A END` with
> `A` the split without a limit (DuckDB and BigQuery in their own forms). The delimiter is bound
> each time it is written.
>
> Spark's `split` reads its delimiter as a Java regular expression, so there a string-literal
> delimiter gets a backslash before each of `\^$.|?*+()[]{}`: `name.split(".")` is
> `split(name, '\\.')`, and the bound value is `\.`. A delimiter that is not a literal cannot be
> quoted, and Spark throws `ConversionException` ("Unsupported dialect feature") for it
> (conformance SPEC.md, "Splitting a string").

> **`join()` on MySQL** throws a `ConversionException` ("Unsupported dialect feature"): MySQL has
> no function that joins the elements of a JSON array (`JSON_UNQUOTE(l)` is the JSON text of the
> list whatever the delimiter, and `GROUP_CONCAT` over `JSON_TABLE` truncates at
> `group_concat_max_len`). Until the conformance suite v0.17.0 it converted to `JSON_UNQUOTE(l)`.

> **`double()` and timestamp literals on MySQL and SQLite** &mdash; `double(x)` is
> `CAST(x AS DOUBLE)` on MySQL (8.0.17 or later); it was `CAST(x AS DECIMAL)`, which is
> `DECIMAL(10, 0)` and rounds `1.5` to 2. `timestamp(s)` of a string literal follows its fraction of
> a second (conformance SPEC.md, "Timestamp literals"): MySQL writes `CAST(s AS DATETIME(6))` for a
> fraction of one to six digits (`DATETIME` rounds it away) and SQLite
> `strftime('%Y-%m-%d %H:%M:%f', s)` for one to three digits, throwing ("Unsupported dialect
> feature") for four or more, which it cannot hold; a whole second, or a fraction of zeros only,
> keeps `CAST(s AS DATETIME)` and `datetime(s)`. `timestamp(x)` of a string that is not a literal
> is `CAST(x AS DATETIME(6))` on MySQL (until the conformance suite v0.19.0 `DATETIME`, which
> rounded its fraction) and `datetime(x)` on SQLite. `timestamp(ts)` of a timestamp is `ts` alone
> on every dialect (it was a cast, and MySQL's `CAST(ts AS DATETIME)` rounded the fraction).
> Outside a comparison, on SQLite, arithmetic on a timestamp is always
> `strftime('%Y-%m-%d %H:%M:%f', x, m)`, one call per move:
> `timestamp("2024-03-08T15:25:07.500Z") + duration("1s")` is
> `strftime('%Y-%m-%d %H:%M:%f', strftime('%Y-%m-%d %H:%M:%f', '2024-03-08T15:25:07.500Z'), '+1 seconds')`
> and `(updated_at + duration("1h")).getMilliseconds()` reads
> `strftime('%Y-%m-%d %H:%M:%f', updated_at, '+1 hours')`, where `datetime(x, m)`, the form until
> the conformance suite v0.19.0 for a whole-unit move, dropped the column's fraction. Dates, times
> and datetimes of the SQL date types keep `date()`, `time()` and `datetime()`.

> **Timestamp comparisons on SQLite** &mdash; SQLite holds a timestamp as text, which compares as
> time only when both sides have as many digits in their fraction of a second (`...07.1` is less
> than `...07.100` as text). So a comparison of two timestamps (`==`, `!=`, `<`, `<=`, `>`, `>=`)
> compares the `julianday()` of each side (conformance SPEC.md, "Timestamp comparisons on
> SQLite"): `julianday(updated_at) < julianday(created_at)`, a literal as it is written,
> `julianday(created_at) = julianday('2024-03-08T15:25:07.123Z')` (or `julianday(?)` bound), and a
> timestamp moved by durations or intervals as `julianday(x, m1, m2, ...)`,
> `julianday(created_at, '-1 hours') < julianday('2024-01-01T00:00:00Z')`. It is exact to the
> millisecond, which is all SQLite keeps. Until the conformance suite v0.18.0 the text of the two
> sides was compared (`created_at > datetime('2024-06-01T00:00:00Z')`), which missed a value stored
> with fewer fraction digits than the other side. `timestamp(s)` of a string that is not a literal,
> or of a `dyn` value such as a field of a JSON map declared `map<string,dyn>`, is `julianday(s)`
> too (`julianday(name) = julianday('2024-05-01T08:00:07.100Z')`,
> `julianday(json_extract(page, '$.when')) = julianday(created_at)`): it was
> `julianday(datetime(s))`, and `datetime()` dropped the fraction of `s`. `timestamp(ts)` of a
> timestamp is stepped through while the moves are collected, so
> `timestamp(created_at + duration("1s")) == timestamp("2024-05-01T08:00:07.100Z")` is
> `julianday(created_at, '+1 seconds') = julianday('2024-05-01T08:00:07.100Z')` (it was
> `julianday(datetime(created_at, '+1 seconds'))`), and each step counts one level toward
> `WithMaxDepth`, as visiting it would.
> `IDialect.ComparesTimestampOperands` and `IDialect.WriteTimestampComparisonOperand` (with
> `TimestampOperand`, whose optional `WriteString` writes the string of `timestamp(s)` alone, and
> `TimestampMove`) carry it.

> **Durations under a second** &mdash; MySQL has no `MILLISECOND` unit, so `duration("100ms")` is
> `INTERVAL 100000 MICROSECOND` there (OpenSearch already wrote it so), and SQLite has no
> millisecond modifier, so it is `'+0.1 seconds'`, in the fewest digits (conformance SPEC.md,
> "Durations"). Until the conformance suite v0.18.0 they were `INTERVAL 100 MILLISECOND`, a syntax
> error on MySQL, and `'+100 milliseconds'`, which SQLite reads as NULL. Outside a comparison, on
> SQLite, arithmetic by such a duration is `strftime('%Y-%m-%d %H:%M:%f', x, '+0.1 seconds')`, as
> `datetime(x, '+0.1 seconds')` adds the fraction and drops it: until this was fixed
> `(updated_at + duration("100ms")).getMilliseconds()` was 0 on every row. A duration finer than a
> dialect keeps throws ("Unsupported dialect feature"; conformance SPEC.md, "Durations finer than
> a dialect keeps"): one that is not a whole number of microseconds on every dialect
> (`duration("1ns")` was `INTERVAL 0 SECOND`, which adds nothing), and on SQLite, which computes a
> time to the millisecond, one that is not a whole number of milliseconds (`'+0.0015 seconds'` is
> added as 2 milliseconds).
>
> A timestamp moved by a sum or difference of durations is moved by each in turn, with the sign
> each has in the whole (conformance SPEC.md, "Durations"): `created_at - (duration("1h") +
> duration("1m"))` is `created_at - INTERVAL '1 HOUR' - INTERVAL '1 MINUTE'`, nested
> `TIMESTAMP_SUB()`/`DATE_SUB()` calls on BigQuery and OpenSearch and
> `julianday(created_at, '-1 hours', '-1 minutes')` on SQLite. A conditional duration is
> `created_at + (CASE ... END)` (BigQuery uses the `TIMESTAMP + INTERVAL` operator, not
> `TIMESTAMP_ADD`; SQLite a `CASE` of modifiers; OpenSearch `DATE_ADD(x, (CASE ... END))`), and
> throws on MySQL. Until the conformance suite v0.21.0 the sum was one interval, which added the
> minute in `x - (d1 + d2)` and was refused on MySQL, SQLite and OpenSearch.
>
> A duration outside timestamp arithmetic (either side of `duration("10s") > duration("9s")`, a
> duration plus or minus a duration, a duration in `in`) and the difference of two timestamps, `updated_at - created_at`,
> are intervals on PostgreSQL, DuckDB, BigQuery and Spark, and throw ("Unsupported dialect
> feature") on MySQL, SQLite and OpenSearch, which have no interval value (conformance SPEC.md,
> "Durations outside timestamp arithmetic"; `IDialect.HasIntervalValues`). This is decided from the
> checked types of each operator's own operands: `updated_at - (created_at + duration("1h"))` is a
> difference of two timestamps, written `updated_at - (created_at + INTERVAL '1 HOUR')` with its
> parentheses. On SQLite, subtracting a move whose modifier has no sign to flip, such as
> `created_at - (adult ? interval(1, HOUR) : interval(2, HOUR))`, throws too.
>
> `timestamp(n)` of an int, a literal or any int expression (`size(l)`, `ts.getFullYear()`), is the
> instant `n` seconds after the Unix epoch (conformance SPEC.md, "Timestamps from numbers"):
> `to_timestamp(n)` on PostgreSQL and DuckDB, `TIMESTAMP '1970-01-01 00:00:00' + INTERVAL n SECOND`
> on MySQL (UTC in any session `time_zone`, and right for a negative `n`; `FROM_UNIXTIME(n)` until
> the conformance suite v0.21.0), `FROM_UNIXTIME(n)` on OpenSearch,
> `datetime(n, 'unixepoch')` on SQLite (`julianday(n, 'unixepoch')` in a comparison),
> `TIMESTAMP_SECONDS(n)` on BigQuery and `CAST(n AS TIMESTAMP)` on Spark
> (`IDialect.WriteTimestampFromSeconds`). A JSON int anywhere in `n`'s arithmetic is cast to the
> integer type, `CAST(string_int_map->>'one' AS BIGINT)`. Until the conformance suite v0.20.0 it
> was the cast of a string, which fails or is NULL everywhere but Spark.
>
> CEL's `/` between two ints (decided by the checked types) truncates toward zero (conformance
> SPEC.md, "Integer division"): `/` on PostgreSQL, SQLite and OpenSearch, `DIV` on MySQL, `//` on
> DuckDB, `DIV(a, b)` on BigQuery and `div` on Spark; `%` is `MOD(a, b)`, but `a % b` on OpenSearch,
> whose `MOD` has the sign of the divisor, and on SQLite, whose `MOD()` is a `REAL`, wrong above
> 2^53 (`MOD(9007199254741025, 4)` is 0.0; until the conformance suite v0.22.0 SQLite wrote
> `MOD()`, cast to `INTEGER` in an operand of `/`). A divisor that is not an int literal is
> `NULLIF(d, 0)`, NULL where CEL fails, and a literal `0` divisor throws ("Invalid arguments"). A
> JSON int in either operand is cast to the integer type, and so is a dyn JSON value beside an
> int. Where the SQL operand type is not an integer, it is cast too so that `/` truncates:
> PostgreSQL's `EXTRACT` is a `numeric` (`CAST(EXTRACT(YEAR FROM created_at) AS BIGINT) / 100`).
> An accessor written with an operator keeps its parentheses,
> `(CAST(strftime('%m', created_at) AS INTEGER) - 1) / 2`. Until the conformance suite v0.21.0
> every dialect wrote `/` and `MOD()`.
>
> A JSON uint, a value of a `map<string,uint>` variable, may exceed the largest signed 64-bit
> integer, and a double rounds it, so it is cast to an exact type wherever it is (conformance
> SPEC.md, "JSON uints"): `CAST(v AS NUMERIC)` on PostgreSQL and BigQuery, `UNSIGNED` on MySQL,
> `UBIGINT` on DuckDB and `DECIMAL(20, 0)` on Spark; it throws ("Unsupported dialect feature") on
> SQLite, whose `json_extract` gives a `REAL` above 2^63 - 1, and on OpenSearch, which cannot read
> an `unsigned_long` field. `/` of one is `DIV(a, b)` on PostgreSQL and throws on Spark, whose
> `div` of a `DECIMAL` wraps around. A uint literal is its digits, on BigQuery `NUMERIC '...'`
> above 2^63 - 1, and is bound unwrapped (a `ulong` above `long.MaxValue`). Until the conformance
> suite v0.22.0 a JSON uint was compared as a double and divided as a signed or unsigned integer.
>
> `getHours()`, `getMinutes()`, `getSeconds()` and `getMilliseconds()` of a duration are its whole
> number of the unit, truncated toward zero (conformance SPEC.md, "Duration accessors"):
> `TRUNC(EXTRACT(EPOCH FROM d) / 60)` on PostgreSQL, `epoch_us(d) // 60000000` on DuckDB (exact;
> until the conformance suite v0.23.0 DuckDB had PostgreSQL's form, a `DOUBLE`, and 1001 ms gave
> 1000),
> `DIV(UNIX_MICROS(TIMESTAMP_MICROS(0) + d), 60000000)` on BigQuery and
> `unix_micros(timestamp_micros(0) + d) div 60000000` on Spark; they throw on MySQL, SQLite and
> OpenSearch, which have no duration value. Until the conformance suite v0.22.0 they were the
> field, `EXTRACT(MINUTE FROM INTERVAL '90 MINUTE')`, which is 30.
> A computed list index on SQLite is in parentheses inside the JSON path,
> `json_extract(l, '$[' || (i + 1) || ']')`, since `||` binds more tightly than `+` there. On Spark
> every list index is `get(l, i)` (Spark 3.4 or later), NULL past the end, where `l[i]` fails the
> whole query under ANSI mode (until the conformance suite v0.22.0 it was `l[i]`). An index into a
> list held in JSON is a step of the path, `doc->'labels'->>0` on PostgreSQL,
> `doc->>'$.labels[0]'` on MySQL (conformance SPEC.md, "JSON lists").
>
> Suite v0.23.0 (SPEC.md, "JSON lists", "Indexes into lists of strings on MySQL", "Addition and
> concatenation"): a `dyn` variable named to `WithJsonVariables` that holds a list is read as a
> list under a key is, `'z' = ANY(ARRAY(SELECT jsonb_array_elements_text(labels)))`, guarded below
> a `NOT`; an index into a JSON list whose type says nothing of its elements is text or a number
> by the value it is compared with, `labels->>0 = 'x'`, `(ranks->>0)::numeric > 2`; a JSON list of
> ints or doubles whose element type is declared is a typed native array for membership and
> concatenation (`CAST(ARRAY(SELECT jsonb_array_elements_text(x)) AS BIGINT[])`, DuckDB
> `CAST(x AS BIGINT[])`, BigQuery `ARRAY(SELECT CAST(e AS INT64) ...)`, Spark
> `from_json(x, 'ARRAY<BIGINT>')`), and an untyped one is refused in a concatenation except on
> MySQL. On MySQL an element of a list of strings is text, `string_list->>'$[0]'` for a column and
> `JSON_UNQUOTE(JSON_EXTRACT(l, p))` otherwise. On PostgreSQL an iteration variable over a JSON
> list that has the name of a variable is aliased `AS page(page)`. Spark's `filter()` whose
> predicate can fail is the single-pass
> `aggregate(L, CAST(array() AS ARRAY<T>), (__result__, x) -> CASE p WHEN TRUE THEN concat(__result__, array(x)) WHEN FALSE THEN __result__ END)`.
>
> Suite v0.24.0 (SPEC.md, "JSON lists", "Missing keys and JSON null", "Comprehensions on Spark",
> "Addition and concatenation"): the PostgreSQL alias `AS v(v)` is used for an iteration variable
> with the name of any declared variable, read or not (the environment's declarations, or
> `ConvertOptions.WithVariables(...)` for a tree built elsewhere), or of an enclosing iteration
> variable. An element of a `dyn` JSON list compared with `!=` (or `==` away from the top) is
> tested for JSON null with the index as a path step,
> `CASE WHEN jsonb_typeof(slots->0) = 'null' THEN TRUE ELSE slots->>0 != 'x' END`. `all()`, and
> `exists()` away from the top, over `map()` or `filter()` of a list are guarded by that list's
> NULL test. A repeated JSON column takes its element type from the schema: `bigint` elements are
> a typed array in a concatenation, and a column with no element type is refused there except on
> MySQL. Spark's filter accumulator is `__result__` or the first free `__result_N__`, and its start
> value is `slice(L, 1, 0)` where the element type is unknown. A column of the text family
> (`character varying`, `varchar(255)`, ...) is a string operand of `+`.
>
> Suite v0.25.0 (SPEC.md, "Missing keys and JSON null", "NULL columns", "JSON lists", "Comprehensions
> on Spark", "Environments"): where both operands of `==` or `!=` can be null and one is a `dyn`
> JSON value (the other a `dyn` value or a column), the nulls are compared, the top included:
> `CASE WHEN Na OR Nb THEN Na AND Nb ELSE a = b END` and
> `CASE WHEN Na OR Nb THEN NOT (Na AND Nb) ELSE a != b END`, `Na` the JSON type test of a `dyn`
> value (on Spark `schema_of_variant(variant_get(parse_json(x), '$.k')) = 'VOID'`, NULL for a
> missing key) and `c IS NULL` for a column. Beside an operand that may fail but is never null (a
> value of a `map` variable, arithmetic, a call, an index) the JSON null branch also requires
> `e IS NOT NULL`. The JSON null test reads a value several keys deep as JSON at every step
> (`json_type((product.metadata->'specs'->'color'))` on DuckDB). The PostgreSQL `AS v(v)` check and
> the Spark filter accumulator compare names without regard to ASCII case (`AS AGE(AGE)` beside
> the column `age`; `__result_1__` beside `__RESULT__`). Without declared variable names, only the
> names the expression uses and the enclosing iteration variables count for `AS v(v)`, not the
> tables of `WithSchemas` nor the JSON variables of `WithJsonVariables`. The Spark
> `slice(L, 1, 0)` copy that a `filter()` drops again does not count toward the output length
> limit.
>
> Suite v0.26.0 (SPEC.md, "JSON lists", "Missing keys and JSON null", "NULL columns", "Computed
> list indexes", "Comprehensions on Spark"): an iteration variable that equals, ignoring ASCII case
> and not exactly, a name its comprehension reads (an outer iteration variable or a variable of the
> environment) is written under the first free generated name, `y_1`, `y_2`, ... on every dialect:
> `["x"].exists(Y, doc.labels.exists(y, y == Y))` is
> `... jsonb_array_elements_text(doc->'labels') AS y_1 WHERE y_1 = Y`. BigQuery indexes every list
> with `SAFE_OFFSET`, NULL past the end as CEL fails on that row only. SQLite and Spark read a path
> of several keys as one path, `json_extract(x, '$.a.b')`, `json_type(x, '$.a.b')`,
> `get_json_object(x, '$.a.b')`, which is NULL under a JSON string. Over a list of scalars whose
> predicate compares the element with a `dyn` value, `exists()` away from the top is
> `TRUE IN (SELECT p ...)` and `all()` `FALSE NOT IN (SELECT p ...)`. A Spark `filter()` whose
> predicate holds the two-values JSON-null form, or the form beside an operand that may fail, is the
> single-pass `aggregate()`. OpenSearch refuses `==` and `!=` of two columns with
> `unsupported-dialect-feature`.
>
> Suite v0.27.0 (SPEC.md, "NULL columns", "Comprehensions on Spark", "JSON lists"): `==` of two
> columns, row fields or elements is null-safe at the top too, `name IS NOT DISTINCT FROM mark`
> (`<=>` on MySQL and Spark, `IS` on SQLite), in the `WHERE` of `exists()`, the count of
> `exists_one()`, `filter()` predicates and Spark lambdas as well; a column against a literal or a
> parameter keeps `=` at the top. A Spark `filter()` keeps the plain form only where its predicate
> cannot be NULL where CEL fails (a boolean literal, `==`/`!=` of literals, parameters, columns or
> elements, and `!`, `&&`, `||` of those); anything else, a bare boolean column, an ordering
> comparison or any JSON-null form included, is the strict `aggregate()`, and Spark's
> `exists_one()` takes its `forall()` guard by the same rule. `exists_one()` over a list of
> scalars beside a `dyn` value is the NULL-preserving scalar subquery
> `(SELECT CASE WHEN COUNT(*) = COUNT(p) THEN ... END ...)`. A generated loop name longer than the
> dialect's limit has its base cut to leave room for the suffix (PostgreSQL 63 bytes, MySQL 256,
> BigQuery 300, none on SQLite, DuckDB and Spark), and a column name from `WithColumnAliases` is
> compared with an iteration variable, ignoring case and exactly: in
> `labels.exists(usr_name, usr_name == name)` with `name` written `usr_name`, the element is
> `usr_name_1`.
>
> Suite v0.28.0 (SPEC.md, "Environments", "Limits"): a loop variable is written as a table alias,
> a column alias or a lambda variable, so its length meets the dialect's limit for an alias
> (PostgreSQL 63 bytes, MySQL 256 characters, BigQuery 300, none on SQLite, DuckDB and Spark), not
> the column-name limit, which a field or column keeps (MySQL 64; see v0.31.0 below). On PostgreSQL a CEL
> loop variable past 63 bytes is refused with `invalid-field-name`, read or not, since PostgreSQL
> would truncate it. A column name from `WithColumnAliases` counts as a variable's name for
> PostgreSQL's range too: in `labels.exists(name, name == "x")` with `nick` written `name`, the
> range is `AS name(name)`, read or not.
>
> Suite v0.29.0 (SPEC.md, "Limits", Identifier length): a loop variable is checked where its
> comprehension binds it, against the alias limit and the rules for a field name (characters,
> reserved words), on every dialect, whether or not the body reads it and whether or not the SQL
> writes it. `[1, 2].exists(score, true)` fails on OpenSearch, whose SQL for it would be
> `(1 = 1 OR 1 = 1)`, since `score` is a reserved word there; a reserved word is never written as
> an alias (`AS select`).
>
> Suite v0.30.0: each dialect's reserved words are the lists of the suite's SPEC.md (appendix
> "Reserved words"), matched ignoring case and applied to field names (after column aliases) and
> loop variables. A word off its dialect's list is accepted: `hour` and `month` on Spark and
> OpenSearch, `update` on PostgreSQL, `key` or `replace` on SQLite. The lists are generated into
> `src/Cel2Sql/Dialects/ReservedWords.cs` by `scripts/gen-reserved-words.py` from
> `conformance/SPEC.md`, and a test checks them against it. A comprehension over an empty list
> has its loop variable checked before it is folded to a constant, so `[].exists(user, true)`
> fails on PostgreSQL and Spark as `[1].exists(user, true)` does.
>
> Suite v0.31.0 (SPEC.md, "Reserved words", "JSON keys"; "Limits", "Column names"): a JSON key is
> data inside a quoted path, so no reserved word applies to it, however it is read: `page["select"]`
> is `page->>'select'` on PostgreSQL and `json_extract(page, '$.select')` on SQLite, and
> `page.update`, a key under `has()`, each key of a nested path and a key of a comprehension's
> element convert alike. OpenSearch, which writes a key bare as a path segment (`page.select`),
> still refuses a key on its list with `invalid-field-name`. A key must still be a plain name, and
> meets no column-name limit. A field name (after column aliases) meets its dialect's limit for a
> column name: PostgreSQL 63 bytes, MySQL 64 characters, BigQuery 300, OpenSearch 50,000, none on
> SQLite, DuckDB and Spark (which refused past 128 before).
>
> Suite v0.32.0 (SPEC.md, "JSON key chains"): a JSON key read by index with a string literal is
> the field of that name, so a chain in any mix of the forms (`tree["a"]["b"]`, `tree.a["b"]`,
> `tree["a"].c.d`, `product.metadata["specs"].color`) gives exactly the SQL of the field chain
> `tree.a.b`, in every context: `==`, `!=` and a negated `==` with the JSON null test, a
> comparison with a number with its cast, `has()`, `size()`, `in`, the range of `exists()` and
> `all()`, a list index and string functions, on JSON variables, `dyn` variables and schema JSON
> columns. On PostgreSQL the functions follow the root column: `json_*` for a `json` column,
> `jsonb_*` for `jsonb`. A list under the keys of a `dyn` variable is read as JSON at every step
> for `in` (`jsonb_array_elements_text(tree->'a'->'labels')`). Each step counts one level toward
> the depth limit, `has()` of a key holding JSON null is true, and a key that is not a plain name
> fails with `invalid-field-name`.
>
> Suite v0.33.0 (SPEC.md, "JSON key chains"): the iteration variable of a comprehension over a
> JSON list of objects is a JSON value, so `v["k"]`, `i["sku"].code` and `v["a"].b` give exactly
> the SQL of `v.k`, `i.sku.code` and `v.a.b` in every context; an iteration variable over strings
> stays text, even named after a JSON variable. A list index followed by more steps is one step of
> the JSON path, kept as JSON (`tree->'rows'->0->'a'->>'b'`, `tree->>'$.rows[0].a.b'`,
> `JSON_VALUE(tree, '$.rows[0].a.b')`), one level of depth; OpenSearch refuses it. A chain in
> parentheses gives the SQL of the chain. Away from the top of a condition (`!has()`, or inside
> any other operator) `has()` of a JSON key is NULL where its parent is not an object, as CEL fails
> there: `NOT (CASE WHEN jsonb_typeof(tree->'a') = 'object' THEN jsonb_extract_path(tree, 'a', 'b') IS NOT NULL END)`;
> An index reads only a list: PostgreSQL's `has()` after one is a chain of `->`, and MySQL guards
> each read after one with `CASE WHEN JSON_TYPE(<list>) = 'ARRAY' THEN ... END`. PostgreSQL's
> `has()` of one key is `x->'k' IS NOT NULL`. Spark's `has()` of a path reads the parent with
> `from_json` (after an index, from the element read with `get_json_object`).
>
> Suite v0.34.0 (SPEC.md, "JSON key chains", "JSON lists", "Computed list indexes"): `has()` is
> unguarded only at the top of a condition, and its guarded `CASE` takes no parentheses of its
> own (`(CASE ... END) != TRUE`, `NOT (CASE ... END)`). On SQLite `has()` on a loop element tests
> `r.type = 'object'` first; Spark refuses `has()` on a loop element and on a key read directly off
> a list element. `"q" in X`, `X` a `dyn` JSON value, is a `CASE` on its JSON type, the elements
> for an array and the keys for an object (`CASE jsonb_typeof(X) WHEN 'array' THEN ... WHEN 'object'
> THEN X->'q' IS NOT NULL END`), and for a map held in JSON (`page`) the object branch alone;
> OpenSearch refuses it. A list index that is the last step of a path, or is followed by another
> index, reads only where the list is an array: `CASE WHEN jsonb_typeof(doc->'labels') = 'array'
> THEN doc->'labels'->>0 END` on PostgreSQL `jsonb`, and MySQL tests every list it indexes. `[1u]`
> and `[1.0]` read element 1; a literal index that is negative, a fraction or 2^31 or more reads
> nothing, `NULL = 's'`. A computed index into a JSON list is an int that is NULL wherever CEL fails
> on the index (`CASE WHEN i BETWEEN 0 AND 2147483647 THEN i END`, and for a JSON number a test
> that it is a whole number in range), written into the path (`->(K)`, `CONCAT('$.rows[', K, ']')`,
> `'$.rows[' || (K) || ']'`, `JSON_QUERY_ARRAY(...)[SAFE_OFFSET(K)]`). Where the outermost field of
> a Spark `from_json` schema is `_corrupt_record`, the call names another corrupt-record column.
>
> Suite v0.35.0 (SPEC.md, "Columns of a loop source", "Loop elements compared with a value",
> "JSON lists", "Computed list indexes"): the columns of every loop source have names no CEL
> identifier can be, so an outer column named `value` or `key` is never read as the element:
> `jsonb_array_elements(X) AS r(r)` on PostgreSQL, ``COLUMNS(`$value` ...)`` on MySQL (and a
> private column for the derived table of a `map()` or `filter()` beside a column named `value`),
> `(SELECT value AS "$value", type AS "$type" FROM json_each(X)) AS r` on SQLite, whose argument
> is read through `(SELECT value AS "$json")` where it names a column of `json_each`. A loop
> element compared with a number, a bool or `null`, ordered, or indexed is compared under a test
> of its JSON type, `CASE WHEN jsonb_typeof(r) = 'number' THEN (r #>> '{}')::numeric = 1 ELSE
> FALSE END`; Spark and OpenSearch refuse it. A NULL column sought in a JSON object is NULL, as
> cel-go fails there. A number, or an int, uint, double or bool value, sought in a `dyn` JSON list
> matches JSON values of its type only, and no object's keys. A computed index that is a double or
> `dyn()` is read where it is a whole number in range, and an index read through another list index
> is a number too. A literal index into a list column that is negative or 2^31 or more reads
> nothing, `NULL = 'good'`.
>
> Suite v0.35.1: a value sought in a map that may fail is tested in the DuckDB guard too,
> `CASE WHEN json_type(page) = 'OBJECT' AND v IS NOT NULL THEN list_contains(json_keys(page), v) END`,
> as DuckDB 2.0.1's `list_contains` of a NULL in an empty list is false.
>
> `!x` as an operand of a comparison is parenthesized, `active = (NOT adult)`
> (`active = (adult = false)` on OpenSearch): `active = NOT adult` is a syntax error on MySQL and
> Spark. A Spark accessor with a zone reads `from_utc_timestamp(created_at, 'Asia/Tokyo')`, which
> needs a session in UTC; Spark has no `AT TIME ZONE`. MySQL `TIMESTAMP` columns need a session in
> UTC too, as the conformance fixtures set (SPEC.md, "Tested engines").

> **Not on SQLite** &mdash; list concatenation (`a + b` on lists), `reverse()` and `lastIndexOf()`
> throw a `ConversionException` ("Unsupported operation") on SQLite: its lists are JSON text and it
> has no function that joins two JSON arrays (`||` would join the texts into something that is
> not JSON), and it has no `REVERSE` function. `indexOf()` uses `INSTR` there and `STRPOS` on
> BigQuery, neither of which has `POSITION(... IN ...)`.

> **`indexOf()` and `lastIndexOf()` with an offset, and `substring()`** &mdash;
> `s.indexOf(sub, offset)` searches `SUBSTRING(s, offset + 1)` and adds the offset back, so a match
> that starts at the offset counts and an offset at or past the end gives -1; a literal offset is
> folded into the position, `SUBSTRING(s, 4)` for 3, in the parameterized conversion too.
> `s.lastIndexOf(sub, offset)` is the
> last match that starts at or before `offset`, as in CEL: the SQL tests
> `LENGTH(s) > offset` (an offset at or past the end gives -1) and searches the prefix
> `SUBSTRING(s, 1, offset + LENGTH(sub))`, so a match that starts at the offset counts. A literal
> negative offset of `lastIndexOf()` or `indexOf()`, an error in CEL, throws a
> `ConversionException` ("Invalid function arguments"); before, it converted to SQL. In
> `s.substring(start, end)` a start that is not a literal is subtracted whole in the length,
> `LENGTH(name) - (LENGTH(name) - 2)`; on PostgreSQL each bound that is not an integer literal is
> `CAST(x AS INTEGER)`, since `SUBSTRING` takes only `integer` there.

> **Double literals** &mdash; a CEL double is written from its shortest round-trip digits
> (conformance SPEC.md, "Double literals"), the same on every dialect however the CEL source spells
> it. Zero and a magnitude of at least 1e-4 and less than 1e15 have a point: `2.0`, `50000.50` is
> `50000.5`, `1e6` is `1000000.0`, `0.0001`, `999999999999999.0`. Any other magnitude has an
> exponent with a lower-case `e` and no `+`: `1e15`, `-1.5e16`, `1e-5`, `9.999e-5`, `5e-324`;
> `-0.0` is `-0.0`. A whole number never loses its point (`7 / 4` is integer division on
> PostgreSQL and SQLite), and a large or small one is not written with a point, which MySQL and
> DuckDB read as an exact DECIMAL (`10000000000000000.0 * 10000000000000000.0` overflows on
> DuckDB). Until the conformance suite v0.10.0 the exponent was .NET's (`1E+17`, `1E-05`) and began
> at 1e17. A parameterized double is bound as a `double`.

> **JSON numbers** &mdash; a JSON value whose CEL type is a number, such as a value of a
> `map<string,int>` JSON variable, is made a number wherever it appears: `(x->>'k')::numeric`
> (PostgreSQL), `(x->>'k')::DOUBLE` (DuckDB), `CAST(JSON_VALUE(x, '$.k') AS FLOAT64)` (BigQuery),
> `(...) + 0` (MySQL, SQLite, Spark). A JSON value whose CEL type is `dyn` (a field of a JSON
> column, or of an element of a JSON list in a comprehension) gets the same form when it is
> compared with a number, is an operand of arithmetic with one, or is negated:
> `product.items.exists(i, i.qty * 1.5 > 14.5)` is `((i->>'qty')::numeric) * 1.5 > 14.5` on
> PostgreSQL. As an operand of `*`, `/`, `%` or unary minus the form is in parentheses on every
> dialect. A list held in JSON is sized and iterated as a JSON array
> (`jsonb_array_length`, `jsonb_array_elements_text`, `UNNEST(CAST(x AS VARCHAR[]))` on DuckDB,
> `JSON_VALUE_ARRAY` on BigQuery, `from_json` on Spark).

> **Comprehensions** &mdash; at most three may be nested inside each other; a fourth throws
> `ConversionException` ("Comprehension nesting exceeds maximum depth"). On MySQL and SQLite the
> source is `JSON_TABLE(...) AS x` / `json_each(...) AS x` and the element is `x.value`; on MySQL a
> comprehension over the result of `map()` or `filter()` reads it as a derived table, because a
> subquery in the argument of `JSON_TABLE` does not see the row's columns.

> **Regex** &mdash; the function form `matches(name, "a+")` is the member form `name.matches("a+")`;
> Cel.NET does not declare it, so every `CelEnvironment` does. A `(?i)` pattern ignores case on every dialect that supports regex: `~*` on
> PostgreSQL, `REGEXP_LIKE(x, p, 'i')` on MySQL (whose `REGEXP` follows the column's collation),
> the `'i'` option of `regexp_matches` on DuckDB, and the flag kept in the pattern on BigQuery and
> Spark, whose engines read it. A pattern that is not a literal, such as a column
> (`name.matches(pattern)`), is passed to the engine unchanged with the same operator or function.
> A literal pattern reaches the engine as it is written (conformance SPEC.md, "Rewriting regular
> expressions"): a non-capturing group `(?:...)` is kept on every dialect, and only PostgreSQL
> rewrites anything, its class escapes (`\d` to `[[:digit:]]`, `\w`, `\s` and their negations,
> `\b` to `\y`, `\B` to `\Y`), and never inside a bracket expression, an escape or `\Q...\E`, so
> `[\d-]` stays `[\d-]`. A quantified group that holds a quantifier, `(a+)+` or `(?:a+)+`, is
> refused as a ReDoS risk; `(?:ab)+` converts. Until the conformance suite v0.17.0 `(?:` was
> rewritten to `(` (also in `[(?:]` and `\(?:`), `(?:ab)+` was refused, and PostgreSQL's `\B` was
> `[^[:alnum:]_]`, which consumed a character. The ReDoS guard reads each bracket expression (a `]`
> first and `[:alpha:]` are members), escape (`\p{..}` and `\x{..}` with their braces) and `\Q...\E`
> as one character, so a `)`, `|` or quantifier inside one is not syntax: `([)*a]+)+b`, which is
> `([...]+)+b`, `([^)]+)+b` and `(a|[)a])*b` are refused, where the `)` of the set used to close the
> group and let them through, and `([+])+`, `(\p{L})+`, `\++` and `[(?=]x`, refused for a `+`, `(` or
> `{` that is not syntax, now convert. A group holding an alternation, at its own level or in a
> group nested in it, and followed by `*`, `+`, `{n,}` or `{n,m}` is refused, as it tries every way
> of splitting a run of `a` among the alternatives: `(a|(?:aa))+b`, `(x(a|aa))+b` and `(a|aa){2,}b`,
> which passed while the guard saw a `|` only in a group with no `)` before its end, are refused;
> `(a|b){3}`, `(a|b)?`, `(?:a|b)c+` and `a|b+` still convert. From the conformance suite v0.18.0
> ("Regular expression safety"), a pattern that does not compile as RE2 is refused on every
> dialect, whatever its engine, by a port of the checks of Go's `regexp/syntax` (so
> `([a[b]c)]+)+b`, whose set ends at the first `]` in RE2, is refused on PostgreSQL too); a
> backreference (`\1` to `\9`) is refused anywhere, as `\12` is an octal escape in RE2 and a
> backreference elsewhere; and on MySQL, Spark and OpenSearch a `[` inside a bracket expression (a
> POSIX class such as `[[:alpha:]]` included) or `&&` is refused, as ICU and Java read a nested
> class and an intersection there (`^[\[(]` converts).

> **JSON access on DuckDB** &mdash; before DuckDB 2.0, `->` and `->>` bind more loosely than whatever
> stands to their left, so `age > 30 AND page->>'title' = 'test'` fails there. On DuckDB a JSON
> access is written in parentheses wherever something can precede it:
> `age > 30 AND (page->>'title') = 'test'`, `'test' = (page->>'title')`. It stays bare as the left
> operand of a comparison that is the whole condition or a whole parenthesised group
> (`page->>'title' = 'test'`, `NOT (page->>'title' = 'test')`) and as a function argument; a
> chain of two or more steps is always parenthesised.

## Supported Dialects

| Feature | PostgreSQL | MySQL | SQLite | DuckDB | BigQuery | Spark | OpenSearch |
|---|---|---|---|---|---|---| --- |
| Param style | `$N` | `?` | `?` | `$N` | `@pN` | `?` | `?` |
| String concat | `\|\|` | `CONCAT()` | `\|\|` | `\|\|` | `\|\|` | `concat()` | `CONCAT()` |
| Array type | native | JSON | JSON | native | native | native (`ARRAY<T>`) | none (literal `IN (...)` lists) |
| Contains | `POSITION()` | `LOCATE()` | `INSTR()` | `CONTAINS()` | `STRPOS()` | `LOCATE()` | `LOCATE()` |
| Regex | `~` / `~*` | `REGEXP` / `REGEXP_LIKE(x, p, 'i')` | unsupported | `regexp_matches(x, p)` / `regexp_matches(x, p, 'i')` | `REGEXP_CONTAINS()`, `(?i)` kept | `RLIKE` (Java regex), `(?i)` kept | `(x REGEXP '[\\s\\S]*(?:p)[\\s\\S]*') = 1`, `(?i)` kept |
| List concat (`a + b`) | `a \|\| b` | `JSON_MERGE_PRESERVE(a, b)` | unsupported (throws) | `a \|\| b` | `a \|\| b` | `a \|\| b` | unsupported (throws) |
| `indexOf()` position | `POSITION(n IN s)` | `POSITION(n IN s)` | `INSTR(s, n)` | `POSITION(n IN s)` | `STRPOS(s, n)` | `POSITION(n IN s)` | `POSITION(n IN s)` |
| `reverse()` | `REVERSE()` | `REVERSE()` | unsupported (throws) | `REVERSE()` | `REVERSE()` | `REVERSE()` | `REVERSE()` |
| `split()` | `regexp_split_to_array(s, '***=' \|\| d)` | unsupported (throws) | unsupported (throws) | `STRING_SPLIT` | `SPLIT` | `split` | unsupported (throws) |
| Integer division (`a / b`, ints) | `a / b` | `a DIV b` | `a / b` | `a // b` | `DIV(a, b)` | `a div b` | `a / b` |
| Modulo (`a % b`) | `MOD(a, b)` | `MOD(a, b)` | `a % b` | `MOD(a, b)` | `MOD(a, b)` | `MOD(a, b)` | `a % b` |
| JSON access | `->>`, parenthesised on the right of `\|\|` | `->>'$.k'` | `json_extract` | `->>`, parenthesised where something precedes it and as an operand of `\|\|` or `in` | `JSON_VALUE` | `get_json_object` | dot path (`a.b.c`) |
| JSON number | `(v)::numeric` | `(v) + 0` | `(v) + 0` | `(v)::DOUBLE` | `CAST(v AS FLOAT64)` | `(v) + 0` | `(v)` |
| List membership | `= ANY(...)` | `JSON_OVERLAPS(JSON_ARRAY(x), ...)`; a JSON value `v MEMBER OF(...)` | `IN (SELECT value FROM json_each(...))` | `= ANY(...)` | `IN UNNEST(...)` | `array_contains()` | `IN (...)` |
| Comprehension source | `UNNEST(a) AS x` | `JSON_TABLE(a, ...) AS x`, element `x.value` | `json_each(a) AS x`, element `x.value` | `UNNEST(a) AS _t(x)` | `UNNEST(a) AS x` | none: higher-order functions `exists(a, x -> p)`, `forall(a, x -> p)`, `array_size(filter(a, x -> p)) = 1`, `transform(a, x -> e)`, `filter(a, x -> p)`; a JSON array `from_json(a, 'ARRAY<STRING>')` | none: `exists()` only, as `field = v`, an `OR` over a literal list or `nested(list.f, list) = v`; `all`, `exists_one`, `map`, `filter` unsupported |
| String length | `LENGTH()` | `CHAR_LENGTH()` | `LENGTH()` | `LENGTH()` | `LENGTH()` | `LENGTH()` | unsupported (throws; `LENGTH` counts bytes) |
| Bytes length (`size(bytes)`) | `LENGTH()` | `LENGTH()` | `LENGTH()` | `octet_length()` | `LENGTH()` | `LENGTH()` | `LENGTH()` |
| Bytes literal inside `size()` | `'\x...'::bytea` | `X'...'` | `X'...'` | `'\xHH\xHH...'::BLOB` | `b"\ooo..."` | `X'...'` | unsupported (throws) |
| `string(bool)` | `CAST(x AS TEXT)` | `CASE WHEN x THEN 'true' WHEN NOT x THEN 'false' END` | `CASE WHEN x THEN 'true' WHEN NOT x THEN 'false' END` | `CAST(x AS VARCHAR)` | `CAST(x AS STRING)` | `CAST(x AS STRING)` | `CAST(x AS STRING)` |
| `int(bool)` | `CAST(x AS INTEGER)` | `CAST(x AS SIGNED)` | `CAST(x AS INTEGER)` | `CAST(x AS BIGINT)` | `CAST(x AS INT64)` | `CAST(x AS BIGINT)` | `CAST(x AS LONG)` |
| `getDayOfWeek` (0 = Sunday) | `EXTRACT(DOW ...)` | `DAYOFWEEK(x) - 1` | `strftime('%w')` | `EXTRACT(DOW ...)` | `(EXTRACT(DAYOFWEEK ...) - 1)` | `(dayofweek(x) - 1)` | `DAYOFWEEK(x) - 1` |
| `getDayOfYear` (from 0) | `EXTRACT(DOY ...) - 1` | `DAYOFYEAR(x) - 1` | `strftime('%j') - 1` | `EXTRACT(DOY ...) - 1` | `EXTRACT(DAYOFYEAR ...) - 1` | `EXTRACT(DOY ...) - 1` | `DAYOFYEAR(x) - 1` |
| `getSeconds` (whole) | `FLOOR(EXTRACT(SECOND ...))` | `EXTRACT(SECOND ...)` | `strftime('%S')` | `EXTRACT(SECOND ...)` | `EXTRACT(SECOND ...)` | `second(x)` | `EXTRACT(SECOND ...)` |
| `getMilliseconds` (0-999) | `FLOOR(EXTRACT(MILLISECONDS ...)) % 1000` | `EXTRACT(MICROSECOND ...) DIV 1000` | `substr(strftime('%f'), 4)` | `EXTRACT(MILLISECONDS ...) % 1000` | `EXTRACT(MILLISECOND ...)` | unsupported (throws) | `FLOOR(MICROSECOND(x) / 1000)` |
| Accessor with time zone | `AT TIME ZONE` | `CONVERT_TZ(x, '+00:00', tz)` | unsupported (throws) | `AT TIME ZONE` | `AT TIME ZONE` | `from_utc_timestamp(x, tz)` (UTC session) | unsupported (throws) |
| Duration accessor (`d.getMinutes()`, a total) | `TRUNC(EXTRACT(EPOCH FROM d) / 60)` | unsupported (throws) | unsupported (throws) | `TRUNC(EXTRACT(EPOCH FROM d) / 60)` | `DIV(UNIX_MICROS(TIMESTAMP_MICROS(0) + d), 60000000)` | `unix_micros(timestamp_micros(0) + d) div 60000000` | unsupported (throws) |
| List index (`l[0]`) | `l[1]` | `JSON_EXTRACT(l, '$[0]')` | `json_extract(l, '$[0]')` | `l[1]` | `l[SAFE_OFFSET(0)]` | `get(l, 0)` | unsupported (throws) |
| Index into a JSON list (`doc.labels[0]`) | `doc->'labels'->>0` | `doc->>'$.labels[0]'` | `json_extract(doc, '$.labels[0]')` | `(doc->'labels'->>0)` | `JSON_VALUE(doc, '$.labels[0]')` | `get_json_object(doc, '$.labels[0]')` | unsupported (throws) |
| JSON uint (`map<string,uint>` value) | `CAST(v AS NUMERIC)`, `/` is `DIV(a, b)` | `CAST(v AS UNSIGNED)` | unsupported (throws) | `CAST(v AS UBIGINT)` | `CAST(v AS NUMERIC)`, `NUMERIC '...'` literals above 2^63 - 1 | `CAST(v AS DECIMAL(20, 0))`, `/` unsupported | unsupported (throws) |
| Negative duration | `INTERVAL '-30 MINUTE'` | `INTERVAL -30 MINUTE` | `'-30 minutes'` modifier | `INTERVAL (-30) MINUTE` | `INTERVAL -30 MINUTE` | `INTERVAL -30 MINUTE` | `INTERVAL -30 MINUTE` |
| Index advisor | yes | yes | yes | yes | yes | no (storage-specific) | no (OpenSearch indexes every field) |

Membership in the empty list literal, and `all()`, `exists()` or `exists_one()` over it, is the
constant that is its value on every dialect (conformance SPEC.md, "Empty lists"): `name in []`
is `FALSE` (`1 = 0` on OpenSearch), `!(name in [])` is `NOT FALSE`, `[].all(x, ...)` is `TRUE`.
PostgreSQL cannot type an empty array, and MySQL's `JSON_TABLE` over `JSON_ARRAY()` fails against
a column of another collation. On MySQL a JSON value in a list is `v MEMBER OF(list)`, which is
NULL where the document lacks the key, as CEL fails there, so its negation selects nothing either;
`JSON_OVERLAPS(JSON_ARRAY(NULL), ...)` is false (SPEC.md, "A JSON value in a list"). A column
keeps `JSON_OVERLAPS`. `map()` and `filter()` of `[]` are `[]`, so `"a" in [].map(x, x + "!")` is
`FALSE` too.

### Missing JSON keys and JSON null

A key that a JSON value lacks is an error in CEL, and the row must not be selected; a JSON null
is CEL's `null`, so `null == "Acme"` is false and `null != "Acme"` true. In SQL both are most often
NULL. The converter tracks whether a condition is at the *top*, where nothing but `AND` and `OR`
stands between it and the top of the `WHERE` (or of a comprehension's subquery): there FALSE and
NULL select the same rows and the plain form is kept. Elsewhere, under `NOT`, as the condition of
a conditional or as a value, the SQL is NULL exactly where CEL fails (conformance SPEC.md,
"Missing keys and JSON null"):

| CEL | PostgreSQL |
|---|---|
| `!("new" in product.metadata.labels)` | `NOT (CASE WHEN product.metadata->'labels' IS NOT NULL THEN 'new' = ANY(ARRAY(SELECT jsonb_array_elements_text(product.metadata->'labels'))) END)` |
| `product.metadata.labels.all(l, l != "new")` (anywhere) | `CASE WHEN product.metadata->'labels' IS NOT NULL THEN NOT EXISTS (...) END` |
| `!product.items.exists(i, i.qty > 5)` | `NOT (TRUE IN (SELECT (i->>'qty')::numeric > 5 FROM jsonb_array_elements(product.items) AS i))` |
| `product.items.all(i, i.qty < 10)` (anywhere) | `FALSE NOT IN (SELECT (i->>'qty')::numeric < 10 FROM jsonb_array_elements(product.items) AS i)` |
| `!(product.metadata.brand == "Acme")` | `NOT (CASE WHEN jsonb_typeof(product.metadata->'brand') = 'null' THEN FALSE ELSE product.metadata->>'brand' = 'Acme' END)` |
| `product.metadata.brand != "Acme"` (anywhere) | `CASE WHEN jsonb_typeof(product.metadata->'brand') = 'null' THEN TRUE ELSE product.metadata->>'brand' != 'Acme' END` |
| `!(page.title in [])` | `NOT (CASE WHEN page->>'title' IS NOT NULL THEN FALSE END)` |
| `size(doc.labels) == 0` | `jsonb_array_length(doc->'labels') = 0` (no `COALESCE`, which made a missing list 0) |
| `size(product.metadata.labels) == 0` (a `dyn` value) | `jsonb_array_length(product.metadata->'labels') = 0` (the JSON array length, not the length of its text) |
| `(page.title == "home" ? 1 : 0) == 0` | `(CASE page->>'title' = 'home' WHEN TRUE THEN 1 WHEN FALSE THEN 0 END) = 0` |

A conditional `c ? a : b` is `CASE c WHEN TRUE THEN a WHEN FALSE THEN b END` on every dialect
(conformance SPEC.md, "Conditionals"): it is NULL where `c` is NULL, where CEL fails, while
`CASE WHEN c THEN a ELSE b END` took the `ELSE`. `c` is written as a condition below the top.
`size()` of a `dyn` value under a JSON column takes it to be a list, as membership and
comprehensions do (`json_array_length` for a PostgreSQL `json` column).

The JSON null test (`IDialect.WriteJsonNullTest`) applies to a JSON value whose CEL type is `dyn`:
`JSON_TYPE(x->'$.k') = 'NULL'` on MySQL, `json_type(x, '$.k') = 'null'` on SQLite,
`json_type(x->'k') = 'NULL'` on DuckDB, `JSON_TYPE(JSON_QUERY(x, '$.k')) = 'null'` on BigQuery,
`is_variant_null(variant_get(parse_json(x), '$.k'))` on Spark. `has()` of a JSON key is true
for a key whose value is JSON null, which BigQuery and Spark tell from a missing key with
`JSON_QUERY(x, '$.k') IS NOT NULL` and `array_contains(json_object_keys(x), 'k')`
(`array_contains(json_object_keys(get_json_object(x, '$.a')), 'b')` for `has(x.a.b)`; conformance
SPEC.md, "has() on BigQuery and Spark"); until the conformance suite v0.17.0 they wrote
`JSON_VALUE(...) IS NOT NULL` and `get_json_object(...) IS NOT NULL`, false for a JSON null. MySQL's `JSON_OVERLAPS`/`MEMBER OF`
and Spark's `array_contains` are NULL for a NULL list already and are not guarded
(`IDialect.JsonListMembershipPropagatesNull`). MySQL 8.0 and 8.4 make a semijoin of
`NOT (FALSE NOT IN (SELECT ... FROM JSON_TABLE(...)))` and of a `TRUE IN (...)` outside `NOT`
that selects nothing, so on MySQL an any-of is written `(<form>) = TRUE` except directly under
a `NOT` that is at the top (`TRUE IN`), at the top (`FALSE NOT IN`) and inside a guard's `CASE`
(`IDialect.CompareAnyOfSubquery`): `!(!items.exists(...))` is `NOT NOT ((TRUE IN (...)) = TRUE)`,
since `NOT NOT (TRUE IN (...))` selected nothing. OpenSearch cannot tell a missing list from an empty one nor a
JSON null from a missing key, so `!` of `exists()` over a list read from a JSON key, `==` or `in`
of a `dyn` JSON value away from the top, and its `!=` throw "Unsupported dialect feature";
`!(page.title in [])` is `page.title IS NOT NULL` there.

### NULL columns

A column that is NULL, and an element of a list of scalars that is NULL or JSON null, is CEL's
`null`: `null == "a"` is false, `null != "a"` true and `null in ["a"]` false, where SQL gives
NULL. So `!=` of a column (a variable, a column of a row-typed variable, or the element of a
comprehension over a list of scalars) and a literal, a parameter or another column is null-safe
wherever it is, and `==` and `in` a literal list below the top (conformance SPEC.md, "NULL
columns"; `IDialect.WriteNullSafeComparison`):

| CEL | PostgreSQL, DuckDB, BigQuery | MySQL, Spark | SQLite |
|---|---|---|---|
| `age != 20` | `age IS DISTINCT FROM 20` | `NOT (age <=> 20)` | `age IS NOT 20` |
| `!(name == "a")` | `NOT (name IS NOT DISTINCT FROM 'a')` | `NOT (name <=> 'a')` | `NOT (name IS 'a')` |
| `!(name in ["a", "b"])` | `NOT (CASE WHEN name IS NULL THEN FALSE ELSE name = ANY(ARRAY['a', 'b']) END)` | MySQL keeps `JSON_OVERLAPS`, false for NULL | `CASE WHEN name IS NULL THEN FALSE ELSE ... END` |

A NULL list column is CEL's `null` too, on which every operation fails ("NULL list columns"):
`size(list)` takes no `COALESCE` (`CARDINALITY(x)`, `JSON_LENGTH(x)`, `json_array_length(x)`,
`array_length(x)`, `ARRAY_LENGTH(x)`, `array_size(x)`); `all()` is guarded,
`CASE WHEN list IS NOT NULL THEN ... END`, wherever it is, and `exists()`, `exists_one()` and,
on SQLite and DuckDB, membership away from the top. `size()` of `map()` or `filter()` of a list
column (through any chain of them, `size(l.filter(x, p).map(y, e))`, and of a list column of a
row-typed variable, `t.arr`) is guarded too on PostgreSQL, MySQL, SQLite and DuckDB, since the
subquery over a NULL list is an empty list of length 0. BigQuery stores no NULL array and its
list columns are never guarded. Every other list that may be NULL is guarded on every dialect
but Spark, BigQuery included: a repeated JSON column (`product.notes IS NOT NULL`), a list read
from a JSON key (`product.metadata->'labels' IS NOT NULL`) and a split. `size(c ? a : b)` is the
conditional of the two sizes, each as on its own; `size(a + b)` takes no `COALESCE` (on
PostgreSQL a list of lists counts its first dimension); `size([])` is `0` (suite v0.21.0). On Spark every list length is `array_size(x)`, NULL for a NULL array whatever the
settings (`size()` is -1 without ANSI mode, so `size(l) < 1` selected a NULL list; needs Spark
3.3), and Spark's comprehensions take no list guard; until the conformance suite v0.20.0 it was
`size(x)`, and `COALESCE(size(x), 0)` for a computed list. On Spark an element compared with an
operand CEL may reject is `CASE WHEN F(e) THEN x <=> e END` (SPEC.md, "Comprehensions on
Spark"; suite v0.21.0). A boolean expression that is not a column compared with `true` or `false` is
`(e) != TRUE` wherever it is and `(e) = TRUE` below the top ("Comparisons with true and
false"); a boolean column keeps `IS TRUE` and the like. Below the top, membership in a list read
from a JSON key is `COALESCE(..., FALSE)` inside its guard on PostgreSQL, BigQuery and Spark,
whose membership is NULL for a list that holds a null. `exists_one()` over a list of objects
whose predicate reads a field is
`(SELECT CASE WHEN COUNT(*) = COUNT(p) THEN COUNT(CASE WHEN p THEN 1 END) = 1 END FROM ...)`.

Every list that may be NULL is guarded as a list column is, whatever declares it (suite v0.22.0):
a native list field of a row-typed variable (`product.sizes`, not on BigQuery) and a repeated JSON
field (`product.notes`, `product.items`, BigQuery included) take the guard of `all()`, of
`exists()` and `exists_one()` away from the top, of `size()` of `map()`/`filter()`, and of
membership away from the top where its form is not already NULL for a NULL list
(`NOT (CASE WHEN product.notes IS NOT NULL THEN 'x' = ANY(ARRAY(SELECT jsonb_array_elements_text(product.notes))) END)`).
On MySQL the any-of form inside such a guard is bare. On Spark, a field of a row in a list of
rows compared in a lambda is tested by its row, `CASE WHEN r IS NOT NULL THEN x <=> r.name END`,
and a `filter()` whose predicate has a failure test, or reads a field of an element of a list of
objects, is `CASE WHEN forall(L, x -> (p) IS NOT NULL) THEN filter(L, x -> p) END`, its predicate
written and bound twice (SPEC.md, "Comprehensions on Spark").

A list concatenation keeps a NULL list NULL (conformance SPEC.md, "NULL lists in a
concatenation"). Each list has a NULL test `T(l)`: none for a literal, `l IS NOT NULL` for a list
that may be NULL, `T(r)` for `map()`/`filter()` of `r`, `T(a) AND T(b)` for `a + b`, and per
branch for a conditional. PostgreSQL's `||` takes a NULL array as an empty one, so a
concatenation there is `CASE WHEN T(a) AND T(b) THEN a || b END`
(`CARDINALITY(CASE WHEN string_list IS NOT NULL THEN string_list || ARRAY['x'] END)`); on MySQL
and DuckDB a `map()`/`filter()` operand, whose subquery over a NULL list is an empty list, is
guarded in place (and on MySQL coalesced to `JSON_ARRAY()`); `size()` of `map()`/`filter()` over
a concatenation or a conditional is guarded by the test of its range (on BigQuery, over a
conditional of list columns, `CASE WHEN adult IS NOT NULL THEN ... END`); and an empty literal
operand is left out on every dialect, `l + []` being `l`. The size of a list of lists
(`list<list<string>>`) is `COALESCE(ARRAY_LENGTH(x, 1), CARDINALITY(x))` on PostgreSQL; BigQuery
has no array of arrays, and a list of lists throws there. Until the conformance suite v0.22.0
the concatenation was unguarded, and `size(string_list + ["x"]) == 1` selected a NULL
`string_list` on PostgreSQL.

## CEL Expression Examples

| CEL Expression | PostgreSQL Output |
|---|---|
| `age > 21` | `age > 21` |
| `name == "alice"` | `name = 'alice'` |
| `active == true` | `active = TRUE` |
| `name == "a" && age > 18` | `name = 'a' AND age > 18` |
| `status == "active" \|\| role == "admin"` | `status = 'active' OR role = 'admin'` |
| `email.startsWith("admin")` | `email LIKE 'admin%' ESCAPE E'\\'` |
| `name.contains("test")` | `POSITION('test' IN name) > 0` |
| `name.matches("^a.*z$")` | `name ~ '^a.*z$'` |
| `"admin" in roles` | `'admin' = ANY(roles)` |
| `scores.all(s, s >= 60)` | `CASE WHEN scores IS NOT NULL THEN NOT EXISTS (SELECT 1 FROM UNNEST(scores) AS s WHERE NOT (s >= 60)) END` |
| `age > 18 ? "adult" : "minor"` | `CASE age > 18 WHEN TRUE THEN 'adult' WHEN FALSE THEN 'minor' END` |

## Resource Limits

Cel2Sql.NET enforces several caps to keep generated SQL safe and bounded. The depth and length
defaults are the conformance suite's (SPEC.md, "Limits", v0.23.0); exceeding either throws
`ConversionException`. Deep input never exhausts the stack: the converter checks the stack where it
recurses (`RuntimeHelpers.EnsureSufficientExecutionStack`), so with the depth limit raised a stack
too small for the input fails with `ConversionException` too, in any build and on any thread.

| Limit | Default | Configurable | Purpose |
|---|---|---|---|
| Recursion depth | 100 | `WithMaxDepth(int)` | Prevent stack overflow on deeply nested CEL |
| SQL output length | 50 000 chars | `WithMaxOutputLength(int)` | Cap total generated SQL size, checked on the whole SQL written; in the parameterized conversion the bound strings and bytes count too |
| Byte literal length (inline mode) | 10 000 bytes | constant | Prevent CWE-400 hex expansion (parameterized mode bypasses this &mdash; bytes go straight to the parameter list) |
| `format()` string length | 1 000 chars | constant | Bound expansion in formatted SQL |
| Comprehension nesting | 3 | constant | Each level is a correlated subquery (conformance SPEC.md, "Limits") |

## Error Handling

Conversion failures throw `ConversionException` (in `Cel2Sql.Errors`), which separates a
`UserMessage` (safe to surface to end users) from `InternalDetails` (for logs only) &mdash;
the CWE-209 pattern.

## Conformance Suite

Cel2Sql.NET is checked against the [cel2sql conformance suite](https://github.com/SPANDigital/cel2sql-conformance),
the test cases it shares with the rest of [the cel2sql family](#the-cel2sql-family). Each case is a CEL
expression, the SQL it must become on each dialect, and the rows that SQL must select on a real
database.

- `conformance/` holds a pinned copy of the suite (`cases/`, `environments.yaml`, `fixtures/`) at
  the ref in `conformance/VERSION`. `scripts/sync-conformance.sh [ref]` replaces it.
- `conformance/gaps.yaml` lists the cases this library is known to fail, each with the reason.
  A failure that is not listed fails the build, and so does a listed case that passes: close a
  gap by fixing the library and removing its entry in the same change.
- The text, parameter and error checks run with the unit tests; the rows checks run with the
  integration tests on PostgreSQL, MySQL, SQLite and DuckDB, and on OpenSearch when a node is
  available: `CEL2SQL_NET_OPENSEARCH_URL` names a running node (its indices for the suite's
  datasets are replaced), and `CEL2SQL_NET_TEST_OPENSEARCH=1` starts
  `opensearchproject/opensearch:3.5.0` with Testcontainers. A query that the SQL plugin runs on
  its legacy engine only fails. The engines started are `postgres:16-alpine`, `mysql:8.0` and
  OpenSearch 3.5.0 unless `CEL2SQL_CONFORMANCE_POSTGRESQL_VERSION`,
  `CEL2SQL_CONFORMANCE_MYSQL_VERSION` or `CEL2SQL_CONFORMANCE_OPENSEARCH_VERSION` names another
  image tag (for example `17` and `8.4`), as the suite's SPEC.md ("Tested engines") asks.

```bash
dotnet test test/Cel2Sql.Tests/Cel2Sql.Tests.csproj --filter "FullyQualifiedName~Conformance"
dotnet test test/Cel2Sql.IntegrationTests/Cel2Sql.IntegrationTests.csproj --filter "FullyQualifiedName~Conformance"
```

A case the library is known to fail, and a case that is not asserted (a capability the library
lacks), is reported as a skipped test with the reason; so are the OpenSearch rows checks
without a node. Add `--logger "console;verbosity=detailed"` to see the per-dialect summary.

## Contributing

Issues and pull requests are welcome on [GitHub](https://github.com/SPANDigital/Cel2Sql.NET). Run the unit and integration tests, the conformance checks included (see [Conformance Suite](#conformance-suite)), before opening a pull request. `conformance/cases/`, `environments.yaml` and `fixtures/` are a copy of the suite and are never edited here: if a case looks wrong, report it to [cel2sql-conformance](https://github.com/SPANDigital/cel2sql-conformance).

## The cel2sql family

cel2sql is implemented in five languages. Every implementation converts CEL to SQL for the same seven dialects — PostgreSQL, MySQL, SQLite, DuckDB, BigQuery, Spark and OpenSearch — and is held to the same [conformance suite](https://github.com/SPANDigital/cel2sql-conformance): each case is a CEL expression, the SQL it must become on each dialect, and the rows that SQL must select on a real database.

| Language | Repository | Package | Install |
|---|---|---|---|
| Go (the original) | [cel2sql](https://github.com/SPANDigital/cel2sql) | [`github.com/spandigital/cel2sql/v4`](https://pkg.go.dev/github.com/spandigital/cel2sql/v4) | `go get github.com/spandigital/cel2sql/v4` |
| Python | [pycel2sql](https://github.com/SPANDigital/pycel2sql) | [`pycel2sql`](https://pypi.org/project/pycel2sql/) | `pip install pycel2sql` |
| Java | [cel2sql4j](https://github.com/SPANDigital/cel2sql4j) | [`com.spandigital:cel2sql4j`](https://central.sonatype.com/artifact/com.spandigital/cel2sql4j) | Gradle or Maven, see the cel2sql4j README |
| .NET — this library | [Cel2Sql.NET](https://github.com/SPANDigital/Cel2Sql.NET) | `Cel2Sql` (not yet on NuGet) | build from source |
| Rust | [cel2sql-rs](https://github.com/SPANDigital/cel2sql-rs) | [`cel2sql`](https://crates.io/crates/cel2sql) | `cargo add cel2sql` |

This library pins suite [v0.35.1](https://github.com/SPANDigital/cel2sql-conformance/releases/tag/v0.35.1) in `conformance/VERSION` and passes every case. See how every implementation does on each case on the [parity page](https://spandigital.github.io/cel2sql-conformance/parity.html), and this library's known gaps in [`conformance/gaps.yaml`](conformance/gaps.yaml).

## License

[MIT](LICENSE) &copy; Span Digital
