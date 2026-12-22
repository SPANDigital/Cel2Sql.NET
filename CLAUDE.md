# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## What This Is

Cel2Sql.NET is a C# library that converts CEL (Common Expression Language) expressions into SQL WHERE clauses across seven SQL dialects. It is a faithful port of the Java library `cel2sql4j`, which is itself a port of the Go library `github.com/spandigital/cel2sql`.

Reference sources:
- Java port (the direct upstream for this port): `/Users/richardwooding/Code/SPAN/cel2sql4j`
- Go upstream (original): `/Users/richardwooding/Code/SPAN/cel2sql`

When porting a feature or fix, prefer mirroring the Java implementation (`Converter.java`, the dialect classes) because the C# converter is a near-mechanical translation of it.

## Build & Test Commands

```bash
dotnet build                                              # Build the solution
dotnet test test/Cel2Sql.Tests/Cel2Sql.Tests.csproj      # Unit tests
dotnet test test/Cel2Sql.IntegrationTests/Cel2Sql.IntegrationTests.csproj  # Integration tests (Docker required for PG/MySQL)

# Run a single test (xUnit filter)
dotnet test test/Cel2Sql.Tests/Cel2Sql.Tests.csproj --filter "FullyQualifiedName~Cel2SqlBasicTest"
dotnet test test/Cel2Sql.Tests/Cel2Sql.Tests.csproj --filter "DisplayName~startsWith"
```

### SDK / framework notes

- The library targets **net8.0** (`Directory.Build.props`). Test projects also target net8.0.
- The solution file is **`Cel2Sql.slnx`** (the XML solution format), which requires a **.NET 9+ SDK** to load.
- Locally, only the **.NET 10 SDK** may be installed. The test projects set `RollForward=Major` so the net8.0 test host runs on the .NET 10 runtime. CI installs both 8.0.x and 10.0.x.
- Central package management is on (`Directory.Packages.props`); add/bump versions there, not in individual csproj files.

## Architecture

### Public API (`src/Cel2Sql/Cel2SqlConverter.cs`)

Static class with three entry points, each with a `params Action<ConvertOptions>[]` overload and a pre-built `ConvertOptions` overload:
- `Convert(ast, ...)` &mdash; inline literals in the SQL string
- `ConvertParameterized(ast, ...)` &mdash; placeholders + extracted parameter list (`ConvertResult`)
- `AnalyzeQuery(ast, ...)` &mdash; SQL + dialect-specific index recommendations (`AnalyzeResult`)

All default to PostgreSQL when no dialect is specified. Options use the fluent builder in `ConvertOptions.cs`: `WithDialect / WithSchemas / WithJsonVariables / WithColumnAliases / WithParamStartIndex / WithMaxDepth / WithMaxOutputLength / WithLogger`.

Result types are records: `ConvertResult(Sql, Parameters)`, `AnalyzeResult(Sql, Recommendations)`, `IndexRecommendation(Column, IndexType, Expression, Reason)`.

### Core Conversion (`src/Cel2Sql/Converter.cs`)

Single-pass AST visitor. Walks `CelExprNode` nodes via `Visit()` dispatch on `node.Kind` (Constant, Ident, Select, Call, List, Comprehension, Struct, Map). Key internal concerns:

- **Operator precedence** drives parenthesization decisions (`IsComplexOperatorWithRespectTo`): a child of lower precedence is parenthesised, and one of the same precedence only on the right (`10 - (5 - 2)`), except under `AND`/`OR`, which are associative: the CEL parser balances a chain of `&&` (`(a && b) && (c && d)`), and it is written `a AND b AND c AND d`, as the Go library does.
- **Parameterization** &mdash; booleans and nulls are always inlined (never parameterized) for query-plan optimization.
- **Depth/length guards** &mdash; `MaxDepth` (default 100) and `MaxOutputLength` (default 50000) prevent runaway queries.
- **`SqlWriter` callback pattern** &mdash; dialect methods receive `SqlWriter` delegates (closures that append to the shared `StringBuilder`) instead of pre-rendered strings, so dialect code controls output ordering.

### CEL Adapter (`src/Cel2Sql/Cel/`)

This is the layer that isolates the converter from the underlying CEL implementation (Cel.NET) so the converter can mirror the Java `dev.cel` accessor surface:

- `CelEnvironment` / `CelEnvironmentBuilder` &mdash; wraps Cel.NET's `Env`. `NewBuilder().AddVariable(name, CelVarType).Build().Compile(src)` parses + type-checks and returns a `CelAst`. `AddMemberFunction` declares receiver-style functions. `AddFunction` declares a global function overload (`Decls.NewOverload`), for calls CEL does not declare but the converter translates, such as `int(bool)` and `bool(int)`; an overload added to a standard function name sits beside the standard ones. `Build()` adds the function form `matches(string, string)`, which Cel.NET lacks.
- `CelVarType` &mdash; factory methods (`String/Int/Uint/Bool/Double/Bytes/Timestamp/Duration/Dyn/List/Map/Object`) over the Cel.NET proto `Type`; insulates callers from proto types.
- Object types (a variable typed as a table row, the conformance capability `object-types`): `CelEnvironmentBuilder.AddObjectType(name, fields)` declares the type with one CEL type per column, `CelVarType.Object(name)` types a variable (or field) with it. `Build()` then passes `ObjectTypeProvider` (internal; a Cel.NET `ITypeProvider` that answers `FindType`/`FindFieldType` for the declared types and hands every other name to the default `ProtoTypeRegistry`) through `EnvOptions.CustomTypeProvider`, the counterpart of a dev.cel `StructType` in a `CelTypeProvider` in the Java port. A column is typed by the declaration and an unknown column fails to compile; `Build()` throws `InvalidOperationException` for an object type that is not declared. The checked type of the variable is `CelTypeKind.Struct`. Without object types `Build()` is what it was.
- SQL date and time types (the conformance capability `sql-date-types`): `SqlTypes` holds CEL abstract types (`CelVarType.Abstract(name)`, `Decls.NewAbstractType`) named as Go's `sqltypes` package names them (`DATE`, `TIME`, `DATETIME`, `INTERVAL`, `date_part`); `CelEnvironmentBuilder.AddSqlDateTypes()` (`SqlTypes.Declare`) declares the constants `YEAR`..`SECOND`, `date`/`time`/`datetime`/`timestamp(datetime, zone)`/`interval`/`current_date`/`current_datetime`, `+`/`-` with an interval (timestamps too), `<`/`<=`/`>`/`>=` and the accessors `getFullYear`, `getMonth`, `getDayOfMonth` (dates, datetimes) and `getHours`, `getMinutes`, `getSeconds` (times, datetimes), as Go's `testutil.NewTimestampEnv` (minus `date + int`) and the Java port's `SqlTypes.library()`. The checked type is `CelTypeKind.Abstract` with `CelTypeRef.Name`. The converter writes the functions through `IDialect.WriteSqlDateTimeFunction(w, SqlDateTimeFunction, args)` (`DialectBase` has the PostgreSQL/DuckDB forms), `interval(n, UNIT)` through `IDialect.WriteInterval` (the quantity visited as any value, so bound in the parameterized conversion, and written by the dialect as conformance SPEC.md, "Intervals", requires for a literal of either sign, an expression or a parameter: `DialectBase` bare `INTERVAL q UNIT`, DuckDB parenthesises all but an unsigned literal, Spark and PostgreSQL multiply a one-unit interval by all but an integer literal, SQLite `'+'||n||' unit'` or `(q)||' unit'`; the unit must be a date part constant, and a date part anywhere else throws), and `x +/- interval` as infix arithmetic unless `IDialect.DateIntervalArithmeticIsInfix` is false (OpenSearch `DATE_ADD`/`DATE_SUB`, SQLite `date(x, modifier)`/`time`/`datetime`, `NegateModifier` for `-`).
- `CelAst` &mdash; equivalent to dev.cel's `CelAbstractSyntaxTree`. Built from a Cel.NET `Ast` via `CelAst.FromCelNet(ast)`, which reads the per-node type map from the proto `CheckedExpr` (`AstToCheckedExpr().TypeMap`). `GetType(exprId)` mirrors `ast.getType(id).orElse(null)`.
- `CelExprNode` &mdash; wraps the proto `Expr` and presents the same accessor surface as dev.cel's `CelExpr` (`Id`, `Kind`, call/select/list/comprehension/struct accessors).
- `CelTypeRef` / `CelEnums` &mdash; collapse the proto type representation to the small surface the converter needs (kind + list element type), mirroring dev.cel `CelType`/`ListType`/`MapType`.

### Dialect System (`src/Cel2Sql/Dialects/`)

`IDialect` interface (~35 methods) organized by: literals, operators, type casting, arrays, JSON, timestamps, string functions, comprehensions, structs, validation, regex, capabilities. `DialectBase` is an abstract base providing the one default behaviour (`WriteComprehensionSource`) that the Java port expressed as an interface default method; dialects override it as needed.

The dialect name lives in the `DialectName` enum. Each dialect lives in `Cel2Sql.Dialects.<X>` with:
- `XxxDialect.cs` &mdash; implements `IDialect` (via `DialectBase`) and, where applicable, `IIndexAdvisor`.
- `XxxValidation.cs` &mdash; field name validation, reserved keyword set.
- `XxxRegex.cs` &mdash; RE2 -> dialect-native regex conversion with ReDoS protection (except SQLite, which doesn't support regex).

Regular expressions (conformance SPEC.md, "Rewriting regular expressions"): a pattern reaches the engine as written. `(?:` is never rewritten; only `PostgresRegex.RewriteClassEscapes` rewrites PostgreSQL's class escapes (`\d` `[[:digit:]]` ... `\b` `\y`, `\B` `\Y`), copying a bracket expression (a `]` right after `[` or `[^` is a member, `[:alpha:]` too), any other escape and `\Q...\E` whole. `RegexGuard.CheckCatastrophicQuantifiers` refuses a quantified group that holds a quantifier (`(a+)+`, `(?:a+)+`); the `?` right after a group's `(` is no quantifier, so `(?:ab)+` converts, and a backslash skips the character after it.

Timestamp literals (SPEC.md, "Timestamp literals"): `Converter.CallTimestampFromString` passes a string literal to `IDialect.WriteTimestampLiteral` with its text (default `WriteTimestampCast`); MySQL writes `CAST(s AS DATETIME(6))` and SQLite `strftime('%Y-%m-%d %H:%M:%f', s)` when `TimestampFraction.Digits` (significant fraction digits) is not 0, SQLite refusing more than 3. Spark's split delimiter (SPEC.md, "Splitting a string"): where `IDialect.SplitDelimiterIsRegex`, `Converter.CallSplit` writes a string-literal delimiter as `IDialect.QuoteSplitDelimiter` gives it (inline or bound) and refuses any other delimiter with `UnsupportedDialectFeature`, unless the limit is 0 or 1. MySQL `double()` is `CAST(x AS DOUBLE)` and `join()` throws; SQLite parenthesises a computed list index inside its JSON path; `has()` is `JSON_QUERY(...) IS NOT NULL` on BigQuery and `array_contains(json_object_keys(...), 'k')` on Spark (SPEC.md, "has() on BigQuery and Spark").

Seven dialects: `Postgres`, `MySql`, `Sqlite`, `DuckDb`, `BigQuery`, `Spark`, `OpenSearch`. Default is PostgreSQL.

Key dialect differences to be aware of:

| Feature | PostgreSQL | MySQL | SQLite | DuckDB | BigQuery | Spark | OpenSearch |
|---|---|---|---|---|---|---| --- |
| Param style | `$N` | `?` | `?` | `$N` | `@pN` | `?` | `?` |
| String concat | `\|\|` | `CONCAT()` | `\|\|` | `\|\|` | `\|\|` | `concat()` | `CONCAT()` |
| Array type | native | JSON | JSON | native | native | native (`ARRAY<T>`) | none (literal `IN (...)` lists) |
| Contains | `POSITION()` | `LOCATE()` | `INSTR()` | `CONTAINS()` | `STRPOS()` | `LOCATE()` | `LOCATE()` |
| Regex | `~` / `~*` | `REGEXP` / `REGEXP_LIKE(x, p, 'i')` | unsupported | `regexp_matches(x, p)` / `regexp_matches(x, p, 'i')` | `REGEXP_CONTAINS()`, `(?i)` kept | `RLIKE` (Java regex), `(?i)` kept | `(x REGEXP '[\\s\\S]*(?:p)[\\s\\S]*') = 1`, `(?i)` kept |
| List concat (`a + b`) | `a \|\| b` | `JSON_MERGE_PRESERVE(a, b)` | unsupported (throws) | `a \|\| b` | `a \|\| b` | `a \|\| b` | unsupported (throws) |
| String position (`indexOf`) | `POSITION(n IN s)` | `POSITION(n IN s)` | `INSTR(s, n)` | `POSITION(n IN s)` | `STRPOS(s, n)` | `POSITION(n IN s)` | `POSITION(n IN s)` |
| `reverse()` | `REVERSE()` | `REVERSE()` | unsupported (throws) | `REVERSE()` | `REVERSE()` | `REVERSE()` | `REVERSE()` |
| JSON number | `(v)::numeric` | `(v) + 0` | `(v) + 0` | `(v)::DOUBLE` | `CAST(v AS FLOAT64)` | `(v) + 0` | `(v)` |
| Comprehension source / element | `UNNEST(a) AS x` / `x` | `JSON_TABLE(a, ...) AS x` / `x.value` | `json_each(a) AS x` / `x.value` | `UNNEST(a) AS _t(x)` / `x` | `UNNEST(a) AS x` / `x` | `EXPLODE(a) AS x` / `x` | none: `exists()` only, as `field = v`, an `OR` over a literal list or `nested(list.f, list) = v` |
| `split()` | `regexp_split_to_array(s, '***=' \|\| d)` | unsupported (throws) | unsupported (throws) | `STRING_SPLIT` | `SPLIT` | `split` | unsupported (throws) |
| Modulo (`a % b`) | `MOD(a, b)` | `MOD(a, b)` | `MOD(a, b)` | `MOD(a, b)` | `MOD(a, b)` | `MOD(a, b)` | `MOD(a, b)` |
| JSON access | `->>` | `->>'$.k'` | `json_extract` | `->>`, parenthesised where something precedes it | `JSON_VALUE` | `get_json_object` | dot path (`a.b.c`) |
| String length | `LENGTH()` | `CHAR_LENGTH()` | `LENGTH()` | `LENGTH()` | `LENGTH()` | `LENGTH()` | throws (`LENGTH` counts bytes) |
| Bytes length (`size(bytes)`) | `LENGTH()` | `LENGTH()` | `LENGTH()` | `octet_length()` | `LENGTH()` | `LENGTH()` | `LENGTH()` |
| Bytes literal inside `size()` | `'\x...'::bytea` | `X'...'` | `X'...'` | `'\xHH\xHH...'::BLOB` | `b"\ooo..."` | `X'...'` | unsupported (throws) |
| `string(bool)` | `CAST(x AS TEXT)` | `CASE WHEN x THEN 'true' WHEN NOT x THEN 'false' END` | `CASE WHEN x THEN 'true' WHEN NOT x THEN 'false' END` | `CAST(x AS VARCHAR)` | `CAST(x AS STRING)` | `CAST(x AS STRING)` | `CAST(x AS STRING)` |
| `int(bool)` | `CAST(x AS INTEGER)` | `CAST(x AS SIGNED)` | `CAST(x AS INTEGER)` | `CAST(x AS BIGINT)` | `CAST(x AS INT64)` | `CAST(x AS BIGINT)` | `CAST(x AS LONG)` |
| `getDayOfWeek` (0 = Sunday) | `EXTRACT(DOW ...)` | `DAYOFWEEK(x) - 1` | `strftime('%w')` | `EXTRACT(DOW ...)` | `(EXTRACT(DAYOFWEEK ...) - 1)` | `(dayofweek(x) - 1)` | `DAYOFWEEK(x) - 1` |
| `getDayOfYear` (from 0) | `EXTRACT(DOY ...) - 1` | `DAYOFYEAR(x) - 1` | `strftime('%j') - 1` | `EXTRACT(DOY ...) - 1` | `EXTRACT(DAYOFYEAR ...) - 1` | `EXTRACT(DOY ...) - 1` | `DAYOFYEAR(x) - 1` |
| `getSeconds` (whole) | `FLOOR(EXTRACT(SECOND ...))` | `EXTRACT(SECOND ...)` | `strftime('%S')` | `EXTRACT(SECOND ...)` | `EXTRACT(SECOND ...)` | `second(x)` | `EXTRACT(SECOND ...)` |
| `getMilliseconds` (0-999) | `FLOOR(EXTRACT(MILLISECONDS ...)) % 1000` | `EXTRACT(MICROSECOND ...) DIV 1000` | `substr(strftime('%f'), 4)` | `EXTRACT(MILLISECONDS ...) % 1000` | `EXTRACT(MILLISECOND ...)` | unsupported (throws) | `FLOOR(MICROSECOND(x) / 1000)` |
| Accessor with time zone | `AT TIME ZONE` | `CONVERT_TZ(x, '+00:00', tz)` | unsupported (throws) | `AT TIME ZONE` | `AT TIME ZONE` | `AT TIME ZONE` | unsupported (throws) |
| String literal escaping | `'` -> `''` | `\` -> `\\`, `'` -> `''` | `'` -> `''` | `'` -> `''` | `\` -> `\\`, `'` -> `\'`, newline -> `\n` | `\` -> `\\`, `'` -> `\'` | `\` -> `\\`, `'` -> `''` |
| Duration | `INTERVAL '1 HOUR'` | `INTERVAL 1 HOUR` | `'+1 hours'` modifier | `INTERVAL 1 HOUR`, negative `INTERVAL (-1) HOUR` | `INTERVAL 1 HOUR` | `INTERVAL 1 HOUR` | `INTERVAL 1 HOUR` (milliseconds as `MICROSECOND`) |
| `interval(q, DAY)`, q not an unsigned literal | `INTERVAL '-2 DAY'`, `(q) * INTERVAL '1 DAY'` | `INTERVAL q DAY` | `(q)\|\|' days'` | `INTERVAL (q) DAY` | `INTERVAL q DAY` | `INTERVAL -2 DAY`, `(q) * INTERVAL 1 DAY` | `INTERVAL q DAY` |
| Index advisor | yes | yes | yes | yes | yes | n/a (storage-specific) | n/a (OpenSearch indexes every field) |

A list that is indexed is parenthesised when it is an operator expression, on every dialect (`(a || b)[1]`), and on PostgreSQL (`IDialect.ParenthesizesListIndexOperand`) when it is anything but a variable or a field (`(ARRAY[1, 2, 3])[1]`, `string_list[1]`; `Converter.VisitListIndexOperand`). DuckDB writes `matches()` as `regexp_matches`, never `~`: before DuckDB 2.0 `~` matches the whole string (CEL's `matches()` searches) and `~*` does not exist. A constant list index that is negative or `long.MaxValue` is rejected with `ErrorMessages.InvalidArguments` on every dialect (`Converter.CheckConstantListIndex`), because CEL fails on it and SQL would not. A `(?i)` pattern must never lose its flag: `IDialect.WriteRegexMatch` receives it as `caseInsensitive` (MySQL `REGEXP_LIKE(x, p, 'i')`, BigQuery puts `(?i)` back into the pattern). A non-literal pattern goes through `IDialect.WriteRegexMatchDynamic`, with the dialect's own operator or function. List concatenation goes through `IDialect.WriteListConcat` (MySQL `JSON_MERGE_PRESERVE`, because `||` is a logical OR there; SQLite throws, because it has no function that joins two JSON arrays and `||` joins their texts: conformance SPEC.md, "Lists on SQLite"). MySQL and SQLite throw for `split()`; SQLite throws for `reverse()` and `lastIndexOf()` (`IDialect.WriteReverse`; it has no `REVERSE`). String positions (`indexOf`, `lastIndexOf`) go through `IDialect.WriteStringPosition` (SQLite `INSTR`, BigQuery `STRPOS`). `indexOf(sub, offset)` follows conformance SPEC.md, "`indexOf` with an offset": `CASE WHEN POSITION(sub IN SUBSTRING(s, offset + 1)) > 0 THEN POSITION(...) + offset - 1 ELSE -1 END`, a literal offset folded into the position (`SUBSTRING(s, 4)` for 3, in both APIs; `long.MaxValue` is not folded) and written as it is in the sum. `lastIndexOf(sub, offset)` follows conformance SPEC.md, "`lastIndexOf` with an offset": `CASE WHEN LENGTH(s) > offset AND POSITION(REVERSE(sub) IN REVERSE(p)) > 0 THEN LENGTH(p) - POSITION(...) - LENGTH(sub) + 1 ELSE -1 END` with `p = SUBSTRING(s, 1, offset + LENGTH(sub))`; a literal negative offset of `indexOf()` or `lastIndexOf()` throws `ErrorMessages.InvalidArguments` (`Converter.CheckNonNegativeOffset`). Every int that becomes a start or length of `SUBSTRING` goes through `IDialect.WriteSubstringIntArg` (PostgreSQL `CAST(x AS INTEGER)` unless an integer literal); `grouped: true` marks a non-literal `substring()` start subtracted in the length `end - start`, which the other dialects parenthesise (SPEC.md, "`SUBSTRING` arguments"), and a literal start is subtracted as a number. `startsWith`/`endsWith` with an argument that is not a literal escape its LIKE wildcards in SQL with `REPLACE(REPLACE(REPLACE(x, '\', '\\'), '%', '\%'), '_', '\_')` and join it to `'%'` with `IDialect.WriteLikePatternConcat` (MySQL `CONCAT`).

Double literals (conformance SPEC.md, "Double literals"): an inline double is written by `Converter.FormatDoubleLiteral`, which takes the shortest round-trip digits and decimal exponent from `"R"` and writes them itself: positional with a point and at least one digit after it for zero and 1e-4 <= |x| < 1e15 (`2.0`, `0.0001`, `999999999999999.0`), otherwise `d[.ddd]e[-]X` with a lower-case `e`, no `+` and no leading zeros (`1e15`, `-1.5e16`, `1e-5`, `5e-324`), `-0.0` as `-0.0`; NaN and the infinities stay as `"R"` writes them. So a whole number is never an integer in SQL (`7.0 / 4.0`, not `7 / 4`, which is integer division on PostgreSQL and SQLite; `100000 * 100000` overflows INT32 on PostgreSQL and DuckDB), and a literal from 1e15 up or below 1e-4 is a DOUBLE, not an exact DECIMAL, on MySQL and DuckDB (`10000000000000000.0 * 10000000000000000.0` overflows DECIMAL(18) on DuckDB). It is the only place a double is written into SQL; a parameterized double is bound as a `double`.

JSON numbers (conformance SPEC.md, "JSON numbers"): a JSON access whose CEL type is a number is written through `IDialect.WriteJsonNumber` wherever it appears (`Converter.WriteJsonValue`); a dyn JSON value (a field of a JSON column or of a comprehension element over a JSON list) gets the same form when it is compared with a number (`VisitJSONComparisonWithCast`), is an operand of arithmetic whose other operand is a number (`Converter.VisitArithmeticOperand`, `IsDynJsonNumber`), or is negated (CEL negates only numbers). Under `*`, `/`, `%` and unary minus the form is parenthesised on every dialect (`((x->>'k')::numeric) * 1.5`; MySQL, SQLite and Spark need it for their top-level `+ 0`). A list held in JSON is sized with `IDialect.WriteJsonArrayLength` and iterated with `IDialect.WriteJsonArrayComprehensionSource`. On PostgreSQL a JSON access on the right of `||` is parenthesised (`IDialect.JsonAccessNeedsParenthesesAfterConcat`): `||` and `->>` have the same precedence there.

Comprehensions: at most three nested (`MAX_COMPREHENSION_DEPTH`, conformance SPEC.md "Limits"). `Converter.WriteComprehensionSource` picks the source; a reference to an iteration variable is written by `IDialect.WriteComprehensionElement` (`x.value` on MySQL and SQLite, whose sources `JSON_TABLE(...) AS x` / `json_each(...) AS x` name a row). On MySQL (`IDialect.ComprehensionOverListComprehensionNeedsDerivedTable`) a comprehension over `map()`/`filter()` reads it as a derived table `(SELECT expr AS value FROM ... ) AS y`: a subquery in a `JSON_TABLE` argument does not see the row's columns.

JSON access on DuckDB (`IDialect.JsonAccessNeedsParentheses`; conformance SPEC.md, "JSON access on DuckDB"): before 2.0, `->`/`->>` bind more loosely than whatever stands to their left, and 2.0 misreads a chain followed by a comparison. `Converter.WriteJsonAccess` wraps every JSON access the converter writes: a chain of two or more steps is always parenthesised; a single step that is an operand of a comparison is bare only as the left operand of a comparison that is the whole condition or a whole group `VisitMaybeNested` parenthesised (`_groupStartId`; `VisitOperand` records the comparison operand); anywhere else a single step is bare only where nothing of its expression precedes it in the output (after `(`, `,`, or at the start, as a function argument). DuckDB compares `json_each` elements through `json_extract_string(value, '$')`, because `value` is JSON. A JSON access that is an operand of string concatenation or of `in` is always parenthesised on DuckDB (`Converter.VisitJsonOperand`, `VisitInElement`).

Every value written into SQL text (literals, LIKE patterns, regex patterns, format strings, JSON field names) must go through the dialect's `WriteStringLiteral` / `EscapeStringLiteral`. Never wrap a value in quotes by hand: a backslash is an escape character inside a quoted string on MySQL, BigQuery and Spark, so quote doubling alone lets `x\' OR 1=1 -- ` close the literal.

Casts are chosen by the checked type of the argument (`Converter.CallCasting`): `int(timestamp)` is an epoch extraction, and `int(bool)` / `string(bool)` go through `IDialect.WriteBoolToIntCast` / `WriteBoolToStringCast`, because PostgreSQL has no boolean-to-bigint cast and MySQL and SQLite cast TRUE to `'1'`. String lengths go through `IDialect.WriteStringLength` (MySQL `LENGTH()` counts bytes); `size(bytes)`, chosen by the checked type, goes through `IDialect.WriteBytesLength` (`LENGTH()`, DuckDB `octet_length()`, since DuckDB has no `LENGTH` for a BLOB). A bytes literal is written untyped (`IDialect.WriteBytesLiteral`) where the other operand gives it its type, as in `data = '\x74657374'` on PostgreSQL; where nothing does, which today is only the operand of `size()`, it is written by `IDialect.WriteTypedBytesLiteral`: `'\x...'::bytea` on PostgreSQL and `'\xHH\xHH...'::BLOB` (every byte escaped) on DuckDB, because an untyped `'\x...'` is text on both and its length counts characters. In parameterized mode a bytes literal is always a bound `byte[]`. A timestamp accessor with a time zone must never drop the zone: SQLite throws. `string(bool)` must give NULL for NULL (CEL's `string(null)` fails, so the row is not selected): MySQL and SQLite use `CASE WHEN x THEN 'true' WHEN NOT x THEN 'false' END`, and only a boolean literal, which cannot be NULL, gets the short `... ELSE 'false' END`.

Timestamp accessors follow the CEL language definition: `getMonth` 0-11, `getDate` 1-31, `getDayOfMonth` 0-30, `getDayOfWeek` 0 = Sunday, `getDayOfYear` from 0, `getSeconds` a whole number, `getMilliseconds` 0-999. `Converter.CallExtractFromTimestamp` appends ` - 1` for the three zero-based ones; `IDialect.WriteExtract` receives the parts `YEAR`, `MONTH`, `DAY`, `DOY`, `DOW`, `HOUR`, `MINUTE`, `SECOND`, `MILLISECOND` with the meanings documented on the interface, and throws where a dialect cannot give one (Spark `MILLISECOND`). Spark writes `SECOND` as `second(x)`, because its `EXTRACT(SECOND ...)` keeps the fraction of a second. A form with a top-level operator (`... - 1`, `... % 1000`; see `IDialect.ExtractHasTopLevelOperator`) is parenthesised only where it is an operand of arithmetic.

BigQuery writes the length of an array as `ARRAY_LENGTH(x)`, with no `COALESCE(..., 0)` (conformance arrays/size_list): BigQuery stores a NULL array as an empty one. PostgreSQL, DuckDB and Spark keep the `COALESCE`. `split(d, n)` (conformance SPEC.md, "Splitting a string", "A limit"): `Converter.CallSplit` refuses a limit that is not an integer literal (`ErrorMessages.UnsupportedExpression`) and writes a negative one as no limit; 0 and more go to `IDialect.WriteSplitWithLimit`, the limit written as a number, never bound: 0 and 1 are `CASE WHEN s IS NOT NULL THEN <empty list> | <list of s> END` (`DialectBase.WriteSplitOfAtMostOne`), 2 or more keep the rest of the string in the last piece (Spark `split(s, d, n)`; PostgreSQL, DuckDB and BigQuery a `CASE` over the whole split, the delimiter written and bound each time). `Converter.VisitListIndexOperand` parenthesises a list written as a `CASE` on every dialect (`(CASE ... END)[2]`). The size of a `split()` (with or without a limit) goes through `IDialect.WriteSplitLength` and takes no `COALESCE`, because the split of a NULL string is NULL and CEL fails on `null.split()` (conformance SPEC.md, "Splitting a string"; strings/split_size): PostgreSQL `CARDINALITY(x)` (`ARRAY_LENGTH(x, 1)` is NULL for an empty array), DuckDB `array_length(x)`, Spark `size(x)`; the default, `WriteArrayLength` of one dimension, serves BigQuery (`ARRAY_LENGTH(x)`). PostgreSQL's split is `regexp_split_to_array(s, '***=' || d)` (SPEC.md, "Splitting a string": the `***=` director makes the delimiter literal, `"".split(d)` is `{""}` and an empty delimiter splits into characters, where `STRING_TO_ARRAY` gave `{}` and `{s}`).

Spark notes: the length of an array that is not a list column (a `map()`/`filter()` result) uses `COALESCE(size(arr), 0)`; a list column's is `size(x)`, NULL for a NULL column; `getDayOfWeek` emits `(dayofweek(...) - 1)` to convert Spark's 1=Sunday convention to CEL's 0=Sunday convention; `getMilliseconds` throws, because Spark's `EXTRACT` has no millisecond field; string concat uses `concat()`. Index analysis is intentionally a no-op on Spark &mdash; `AnalyzeQuery` returns an empty recommendations list because indexing on Spark is storage-layer-specific (Delta Z-order vs Iceberg sort vs plain Parquet) and not portable.

OpenSearch notes (`Dialects/OpenSearch/`, ported from Go's `dialect/opensearch`): MySQL-flavoured SQL for the SQL plugin (`POST _plugins/_sql`). Object fields and fields of a JSON (flat_object) value are dot paths (`WriteJsonFieldAccess`). The SQL must run on the plugin's *current* engine (conformance SPEC.md, "OpenSearch", settled on OpenSearch 3.5.0); `IS TRUE`/`IS FALSE`, `nested(path, condition)` and PartiQL `EXISTS` run on the legacy engine only. Each rule is an `IDialect` member whose `DialectBase` default leaves every other dialect unchanged:
- `WriteConstantCondition` (a boolean literal that is a condition: the whole condition, an operand of `AND`/`OR`/`NOT`, a conditional's condition, a comprehension's predicate; `Converter.VisitPredicate`/`VisitPredicateOperand`, and negated as the other constant in `WriteNegated`; default `TRUE`/`FALSE`, OpenSearch `1 = 1`/`1 = 0`, since the plugin drops a literal condition: conformance SPEC.md, "OpenSearch", "Constant conditions"). A literal compared with a value is not a condition (`adult = true`).
- `WriteBooleanFieldPredicate` (a boolean column used as a condition: the whole condition, an operand of `AND`/`OR`, a conditional's condition; `Converter.VisitPredicate`/`VisitPredicateOperand`/`IsBooleanField`; OpenSearch `x = true`, since it ignores a bare one) and `WriteBoolComparison` (`x == true/false`, default `IS [NOT] TRUE/FALSE`; OpenSearch `x = true`, `NOT x = true`).
- `PushesNegationDown`: `NOT c` is a `must_not` query that selects documents whose field is missing, so `Converter.VisitNegated` pushes `!` to the leaves: De Morgan (a disjunction that is an operand of `AND` is parenthesized; `Converter._andOperands`), the inverse comparison operator (the same node with another function, `CelExprNode.WithFunction`, so its id and types are kept; `IS NULL`/`IS NOT NULL` swap through it), `!(x in [a, b])` as `x != a AND x != b`, `!b` as `b = false`, and the negated forms `WriteNegatedContains`, `WriteStartsWith`/`WriteEndsWith` with `negated`, `WriteNegatedRegexMatch[Dynamic]`; any other operand of `!` throws.
- `ExistsAsFieldPredicate` (`Converter.WriteExistsAsFieldPredicate`; `!` of any `exists()` throws, since a NULL or missing list cannot be told from an empty one): only `exists()`, as one comparison of the element (field on the left, mirrored if needed) on a list of scalars, the `OR` of the predicate with each element substituted (`CelExprNode.SubstituteIdent`) over a list literal, or `WriteNestedField` (`nested(list.f, list)`) over a list of objects. Scalar vs object comes from the CEL element type (struct/map = object, primitive = scalar), then the schema (`ElementType` json/jsonb/nested or a nested schema), else the predicate's shape. `all()`, `exists_one()`, `map()`, `filter()`, nested comprehensions and any other predicate throw; `SupportsSubqueryExpressions` is false as well. An `exists()` over a field (not a list literal) inside a conditional or an operand of a comparison, arithmetic or membership (`_searchValueDepth`, counted in `VisitCall` by `IsValueOperator`) throws: the plugin runs those as a script, in which the multi-valued or nested field has no value (SPEC.md, "Conditionals").
- `SupportsJsonKeyPresence` false: `has()` on an operand typed map or `dyn`, and `"k" in map`, throw (OpenSearch does not index a JSON null).
- `AffixMatchUsesLike` false: `startsWith`/`endsWith` go to `WriteStartsWith`/`WriteEndsWith` (`LOCATE(p, s) = 1`, `LOCATE(REVERSE(q), REVERSE(s)) = 1`), a literal affix inlined through `WriteStringLiteral` (`LIKE` ignores case there).
- `WriteStringLength` throws (`LENGTH` counts bytes), so `size(string)` and `lastIndexOf` are refused; `WriteSubstringIntArg` writes a non-literal bound `CAST(x AS INT)` (one piece, so `grouped` adds no parentheses), and `CastsIndexOfOffsetSum` casts the `indexOf` offset in the `CASE` sum too.
- `WriteUnaryMinus` is `0 - x`, and `IsCompoundUnaryMinus` parenthesizes it as an operand of arithmetic or unary minus (`Converter.IsCompoundUnaryMinusIn`).
- `WriteRegexMatch` wraps the pattern in `[\s\S]*(?:p)[\s\S]*` (`REGEXP` is Java's `Pattern.matches`, which matches the whole string), a column pattern via `CONCAT`; `(x REGEXP p) = 1` because the plugin's `REGEXP` returns an integer; `(?i)` stays in the pattern.

Everything OpenSearch SQL cannot express throws `ConversionException` with `ErrorMessages.UnsupportedDialectFeature`: bytes literals, `split`/`join`, list index, length and `+`, `format()`, membership in anything but a literal list (`WriteArrayMembership` checks that the written array is one parenthesised group), time zones, and the forms above. Identifiers: bare-identifier regex, Go's OpenSearch reserved keywords, no length limit.

`OpenSearchTypeProvider` (`src/Cel2Sql/OpenSearch/`, ported from Go's `opensearch/provider.go`) turns `GET /<index>/_mapping` JSON (`System.Text.Json`; a string or a `JsonElement`, or `LoadTableSchemaAsync` over an `HttpClient`) into a `Schema` per index: scalars by `CelType`, `object` fields (or `properties` without a type) nested schemas, `nested` fields repeated nested schemas (`elementType` `nested`), `flat_object` a JSON field; properties in name order, multi-fields ignored, nesting capped at 32, errors `InvalidSchemaException` with Go's messages. `DeclareTypes(builder)` declares the index and each object/nested field as an object type named by its dotted path (`products.dims`) through `AddObjectType`; `FindType`/`FindFields`/`TypeNames` expose them. `Schemas` is for `WithSchemas`, keyed by index name (re-key under the variable's name).

### Empty lists and JSON values in a list

`Converter.FoldEmptyLists` (run once in the constructor, `_root`) first replaces each `map()`/`filter()` of `[]` by `[]` (`CelExprNode.ReplaceWithEmptyLists`, operands first, so chains fold), then each `x in []` and each `all()`/`exists()`/`exists_one()` over `[]` by the boolean literal that is its value (`CelExprNode.ReplaceWithBoolLiterals`: a copy with the same node ids, made only where there is one; the caller's `CelAst` is unchanged; the element of each folded `x in []` is kept in `_foldedInElements`), so it is written as any literal condition is: `FALSE`, `NOT FALSE`, `FALSE OR age > 40`, `1 = 0` on OpenSearch (conformance SPEC.md, "Empty lists"). PostgreSQL cannot type `ARRAY[]`, MySQL's `JSON_TABLE(JSON_ARRAY(), ...)` meets a column of another collation, and OpenSearch runs `name IN ()` on the legacy engine.

A JSON value (`IsJsonValueAccess`: a field of a JSON column or JSON variable, or its index by a literal key) in a list that is not held in JSON goes through `IDialect.WriteJsonValueMembership` (default `WriteArrayMembership`; MySQL `v MEMBER OF(list)`, NULL for a missing key, where `JSON_OVERLAPS(JSON_ARRAY(v), list)` is false and its negation selected the row: SPEC.md, "A JSON value in a list"). A column keeps `JSON_OVERLAPS`.

### Missing keys and JSON null (conformance SPEC.md, "Missing keys and JSON null")

The converter tracks whether a condition is at the *top* (only `AND`/`OR` between it and the top of the `WHERE`, or of a comprehension subquery's `WHERE`): `Convert` sets `_nextAtTop`, `Visit` moves it to `_exprAtTop` (and `_nextUnderNot` to `_exprUnderNot`), and the visit method of the condition reads it before visiting anything else. `VisitCallBinary` passes it to the operands of `AND`/`OR`; `VisitConditionWithElement` sets it for a subquery's `WHERE` (not for `all()`'s `WHERE NOT (...)` nor the any-of select list); `VisitPredicate` takes it for a literal it writes without `Visit`. At the top the plain form is kept; elsewhere:
- a list read from a JSON key (`IsJsonKeyList`) is guarded, `CASE WHEN <list> IS NOT NULL THEN ... END` (`WriteJsonListGuarded` for membership, with `<elem> IS NOT NULL AND` for a JSON value sought; `WriteJsonListGuard` for `exists()`), unless `IDialect.JsonListMembershipPropagatesNull` (MySQL, Spark); `all()` over one is guarded everywhere;
- `exists()` over a list of JSON objects whose predicate reads a field (`JsonElementsOf`) is `TRUE IN (SELECT p FROM ...)`; `all()` is `FALSE NOT IN (...)` everywhere (`ComprehensionFormOf`, `WriteComprehensionAnyOf`); on MySQL (`IDialect.CompareAnyOfSubquery`) the form is `(<form>) = TRUE` except directly under a `NOT` that is itself at the top (exists; `VisitCallUnary` sets `_nextUnderNot` only then), at the top (all) and inside a guard: 8.0 and 8.4 make a semijoin of the bare forms that selects nothing (`NOT NOT (TRUE IN (...))` too);
- `==`/`in` of a dyn JSON value (`IsDynJsonValue`) away from the top, and `!=` everywhere, are `CASE WHEN <IDialect.WriteJsonNullTest> THEN FALSE|TRUE ELSE <comparison> END` (`WriteJsonNullTested`; the `ELSE` is not a group start, so DuckDB parenthesizes its access); the `DialectBase` default throws, which is OpenSearch's answer;
- a folded `x in []` with a JSON value `x` is `CASE WHEN x IS NOT NULL THEN FALSE END` (`WriteFoldedJsonValueIn`); OpenSearch's `!(x in [])` is `x IS NOT NULL` for a `map<K,V>` value and throws for a dyn one;
- `NOT` parenthesizes an operand written as a `CASE` or an any-of (`NotOperandIsCase`); MySQL writes a JSON value sought in a JSON list with `MEMBER OF` (`IDialect.JsonValueMembershipInJsonLists`); a dyn JSON value sought in a list of numbers is a JSON number; `WriteJsonArrayLength(w, isJsonb, ...)` has no `COALESCE` (`json_array_length` for a PostgreSQL `json` value), and `size()` of a dyn value under a JSON column (`IsDynJsonList`) is the JSON array length, the value taken to be a list (SPEC.md, "JSON lists", size()).

### NULL columns (conformance SPEC.md, "NULL columns", "NULL list columns", "Comparisons with true and false")

`Converter.IsNullableColumn`: a variable of the environment (not JSON, not dyn, not a list/map/row), a column of a row-typed variable not held in JSON (`product.name`), or the iteration variable of a comprehension over a list of scalars (not `IsJSONElementVar`). `==`/`!=` of one and a literal (not null, not bool), a parameter or another such column (`IsNullSafeComparison`): `!=` wherever it is and `==` below the top go through `IDialect.WriteNullSafeComparison` (`IS [NOT] DISTINCT FROM` by default, MySQL/Spark `<=>`, SQLite `IS [NOT]`); on OpenSearch (`PushesNegationDown`) `!=` is `NOT x = v` and `==` in a conditional's condition (`_searchValueDepth > 1`) `x IS NOT NULL AND x = v`, and `WriteNegatedIn` writes `NOT x = a AND ...` for a column. `x in [literal list]` below the top is `CASE WHEN x IS NULL THEN FALSE ELSE <membership> END` unless `IDialect.ArrayMembershipIsNullSafe` (MySQL). `WriteBoolLiteralComparison`: `e ==/!= true/false`, `e` not a boolean column, literal or JSON value, is `(e) != B` everywhere and `(e) = B` below the top (lower case on OpenSearch). A list column (`IsListColumn`: a list-typed variable): `size()` is `IDialect.WriteListLength` (no `COALESCE`); `ComprehensionForm.ColumnGuard` guards `all()` everywhere and `exists()`/`exists_one()` below the top, membership below the top unless `IDialect.ListMembershipPropagatesNull` (PostgreSQL, MySQL, Spark); never where `IDialect.ListColumnsMayBeNull` is false (BigQuery). `exists_one()` over a list of objects (`AnyOf`) is `(SELECT CASE WHEN COUNT(*) = COUNT(p) THEN COUNT(CASE WHEN p THEN 1 END) = 1 END FROM ...)`, guarded like `exists()`. `IDialect.CoalescesJsonListMembership` (PostgreSQL, BigQuery, Spark) writes membership in a JSON-key list below the top `COALESCE(..., FALSE)` inside the guard (Spark then guarded too). `x in []` with `x` a field of an iteration variable is not folded (`_unfoldedEmptyIns`); `WriteEmptyListMembership` writes it. OpenSearch: `!` of any `exists()` throws; `IDialect.UniformCaseTypes` casts an integer-literal branch beside a non-literal one, `CAST(n AS LONG)`.

Times (SPEC.md, "Intervals", Times): `time(s)` is `CAST(s AS TIME)`, SQLite `TIME(s)`, Spark included (needs Spark 4.1+). `IDialect.TimeIntervalArithmeticIsInfix` (default `DateIntervalArithmeticIsInfix`; BigQuery false: `TIME_ADD`/`TIME_SUB` in `WriteDateIntervalArithmetic`); OpenSearch casts a time's `DATE_ADD` back, `CAST(DATE_ADD(...) AS TIME)`.

Conditionals (conformance SPEC.md, "Conditionals"): `c ? a : b` is `CASE c WHEN TRUE THEN a WHEN FALSE THEN b END` on every dialect, OpenSearch included (`VisitCallConditional`), so a NULL `c`, where CEL fails, gives NULL; `c` is written once by `VisitPredicate`, below the top (JSON null test, DuckDB parentheses, MySQL `= TRUE`). `string(bool)` keeps its `CASE WHEN x THEN 'true' WHEN NOT x THEN 'false' END`.

### Error Handling

`ConversionException` (`src/Cel2Sql/Errors/`) separates `UserMessage` (safe for end users) from `InternalDetails` (for logs only) &mdash; the CWE-209 pattern. Factory methods: `ConversionException.Of(userMsg, details)` and `ConversionException.Wrap(userMsg, cause)`.

### Schema System (`src/Cel2Sql/Schema/`)

`FieldSchema` (record) and `Schema` describe table columns for JSON/JSONB field detection. `Schema` keeps a list for ordered iteration plus a dictionary index for O(1) `FindField`. Passed via `ConvertOptions.WithSchemas()`. When schemas are absent, the converter treats all fields as plain columns.

JSON columns of a row-typed variable (conformance environment `product`): in `product.metadata.brand` the column is `product.metadata` and `brand` the first key (`Converter.IsSchemaJSONValue`; `ShouldUseJSONPath` is true only for a step *into* a JSON column). A JSON access is written from its whole key path by `IDialect.WriteJsonPathAccess` (every step but the last as JSON; MySQL one path `col->>'$.a.b'`, since `->` is allowed only after a column; BigQuery `JSON_QUERY` for the inner steps); a list held in JSON is read as JSON (`Converter.VisitJSONArray`) for `in`, `size()` and a comprehension's range. A comprehension whose range is an array held in JSON (`IsJSONArrayRange`, which includes a `dyn` value inside a JSON column) gives its elements as text, or as JSON values when its body reads a field of the element (`JsonElementsOf`/`SelectsFieldOf`, recorded in `_jsonElementVars`): then the source is `IDialect.WriteJsonArrayComprehensionSource(..., asText: false, ...)` (`jsonb_array_elements`, a `JSON` column of `JSON_TABLE`, `UNNEST(CAST(x AS JSON[]))`, `JSON_QUERY_ARRAY`) and `i.sku.code` / `has(i.sku.code)` are JSON access on the element. `has()` of a path of two or more keys goes through `IDialect.WriteJsonExtractPath(w, isJsonb, ...)`: PostgreSQL `jsonb_extract_path(...) IS NOT NULL` on jsonb (not `_text`, which is NULL for a JSON null) and a chain of `->` on json. The WHERE of a comprehension's subquery is a whole condition for DuckDB's parentheses (`VisitConditionWithElement` sets `_groupStartId`).

`ConvertOptions.WithJsonVariables(params string[])` is the alternative for **flat JSONB columns** &mdash; mark a variable name as a JSONB column and any dot/bracket access on it emits `->>` text-extraction operators (e.g. `context.host` -> `context->>'host'`). `WithColumnAliases(IReadOnlyDictionary<string,string>)` rewrites CEL identifier names to differently-named DB columns at emit time (alias values are validated against the dialect's identifier rules). `WithParamStartIndex(int)` shifts the placeholder counter so a generated CEL fragment can be embedded in a larger pre-parameterized query.

## Differences from the Java cel2sql4j / Go upstream

- **Built on Cel.NET (rayokota/cel.net), not Google `dev.cel`.** Cel.NET is a .NET port of cel-java. The CEL adapter in `src/Cel2Sql/Cel/` isolates this dependency so `Converter.cs` reads like the Java converter (same accessor names, same `GetType(id)` shape).
- **Cel.NET pulls transitive dependencies** &mdash; Antlr4 runtime, Google.Protobuf, Grpc.Core.Api, Avro, NodaTime and Newtonsoft.Json. Cel.NET 1.x also pulled System.Drawing.Common 4.7.0 (advisory GHSA-rxg9-xrhp-64gj, through Antlr4BuildTasks and Microsoft.Build.Utilities.Core), which `Directory.Packages.props` pinned to a patched 8.0.x; 2.x no longer depends on it, so the pin is gone.
- **Public API takes a `CelAst` wrapper**, not a Cel.NET proto type, insulating consumers from the underlying proto/AST types. Power users with their own Cel.NET `Ast` use `CelAst.FromCelNet(ast)`.
- **C# idioms.** Records (`ConvertResult`, `AnalyzeResult`, `IndexRecommendation`, `FieldSchema`), nullable reference types, `params Action<ConvertOptions>[]` instead of Java varargs `Consumer`, and `IDialect` + abstract `DialectBase` instead of an interface-with-default-methods.
- **Targets net8.0.**
- Like cel2sql4j: **no name-based numeric cast heuristic** (explicit `int(x)`/`double(x)` required); a **single `ConversionException`** instead of upstream Go's 16 sentinel errors; **no JDBC/ADO schema loaders** (users construct `Schema` directly); **`format()` is dialect-restricted** (PostgreSQL/BigQuery `FORMAT()`, SQLite/DuckDB `printf()`, MySQL and OpenSearch throw; only `%s`/`%d`/`%f`).

## Test Patterns

Unit tests (`test/Cel2Sql.Tests/`) use xUnit `[Theory]` + `[MemberData]` providing `IEnumerable<object[]>`.

- `CelTestEnv` provides a `Standard` environment pre-loaded with common variable declarations (name:string, age:int, adult:bool, height:double, tags:list<string>, scores:list<int>, created_at:timestamp, etc.) and `Compile(celExpr)` to get a checked `CelAst`. Mirrors the Java `CelHelper`.
- `TestDialects` is a registry mapping a serializable dialect **name** string (e.g. `TestDialects.PostgreSql`) to an `IDialect` instance via `ByName`. Theory data carries the name (so it shows up in test output); the test resolves the instance.
- To add a test case, add an entry (test name, CEL expression, expected SQL) to the relevant `*Test` member-data source.

Integration tests (`test/Cel2Sql.IntegrationTests/`) execute generated SQL against real engines: PostgreSQL and MySQL via Testcontainers (Docker required), SQLite and DuckDB embedded (in-process). `IntegrationCelEnv`, `IntegrationCatalog`, and `IntegrationTestCase` set up the shared fixtures.

### Conformance suite

`conformance/` is a pinned, verbatim copy of https://github.com/SPANDigital/cel2sql-conformance (`cases/`, `environments.yaml`, `fixtures/`) at the ref in `conformance/VERSION`. Its `SPEC.md` (in that repository) is normative. Never edit the copy: run `scripts/sync-conformance.sh [ref]` (`CONFORMANCE_REPO` overrides the source). `conformance/gaps.yaml` belongs to this repository and the script never touches it.

- The runner is `test/Cel2Sql.Tests/Conformance/` (`ConformanceSuite.cs` model and YAML loader, `ConformanceEnvironments.cs` environment building and the capability list, `ConformanceRunner.cs` checks and the gaps rule, `ConformanceTest.cs` the xUnit tests). `Cel2Sql.IntegrationTests` links the first three files and adds `Conformance/ConformanceRowsTest.cs`, which runs the rows checks on the four engines. Both projects copy `conformance/` next to the test assembly.
- One case on one dialect is one unit and one test. A failure not in `gaps.yaml` fails; a unit in `gaps.yaml` that passes fails as a stale gap; a listed unit that fails is a skipped test marked "expected failure". Skips use `Xunit.SkippableFact` because xUnit 2 cannot skip a running test.
- When a fix closes a gap, remove its entry from `gaps.yaml` in the same change. When a change makes a case fail, fix it; add a gap only for a known difference, with the observed SQL or database error as the reason.
- All seven suite dialects are implemented. The rows checks run on OpenSearch too when a node is available (`OpenSearchConformanceEngine`, opt-in): `CEL2SQL_NET_OPENSEARCH_URL` names a running node, `CEL2SQL_NET_TEST_OPENSEARCH=1` starts `opensearchproject/opensearch:3.5.0` with Testcontainers; `fixtures/opensearch` is loaded into it, the query is `SELECT id FROM <t> AS <t> WHERE <sql>` through `POST /_plugins/_sql?format=jdbc` with bound values in `parameters`, and a query whose `_explain` has no `root` (it runs on the legacy engine only) fails. Without a node those tests are skipped. `OpenSearchFormsIntegrationTest` checks OpenSearch forms the suite does not reach against the rows DuckDB selects. Capabilities are declared in `ConformanceCapabilities`; each has a probe that must agree with the claim. Claimed: all nine, `regex`, `matches-function`, `format`, `strings-ext`, `native-arrays`, `json`, `object-types`, `sql-date-types`, `type-check`. The `sql-datetime` environment calls `AddSqlDateTypes()` when it requires `sql-date-types`, and maps `sql.date`, `sql.time`, `sql.datetime` to the `SqlTypes`.
- Row-typed variables (SPEC.md, "Row-typed variables"): `ConformanceEnvironments.Build` declares each table under an environment's `schemas` with `AddObjectType` (column types `text` -> string, `double precision` -> double, `json`/`jsonb` -> dyn, `repeated` -> list), an `object<name>` variable with `CelVarType.Object`, and `ConformanceEnvironments.Schemas` passes the same tables to `WithSchemas` (`json`, `jsonb`, `repeated` with one dimension, `element_type` or none). `ConformanceEnvironments.Options` is the one place the runner and the probes build a case's options.
- The functions an environment lists (`bool(int)`, `int(bool)`) are declared with `CelEnvironmentBuilder.AddFunction`. The function form `matches(string, string)` (capability `matches-function`): Cel.NET does not declare it, so `CelEnvironmentBuilder.Build()` declares it in every environment (overload id `matches`, as cel-go; skipped when the caller declared a global two-argument `matches` itself), and `Converter.CallMatches` takes `matches(s, re)` as `s.matches(re)`.
- Every `map<K,V>` variable of an environment is passed to `WithJsonVariables`, and its `schemas` to `WithSchemas`, as SPEC.md requires; all other options are the defaults.

## CI/CD

### CI (`.github/workflows/ci.yml`)

Runs on push to `main` and PRs targeting `main`:
- **build** &mdash; sets up .NET 8.0.x + 10.0.x, `dotnet restore` / `build -c Release` / unit tests; uploads `*.trx` results (14-day retention). The unit tests include the conformance suite's text, parameter and error checks.
- **integration-test** &mdash; runs after build, executes the integration test project (Testcontainers PG/MySQL + embedded SQLite/DuckDB); uploads results. This includes the conformance suite's rows checks. Both jobs append the suite's per-dialect counts to the job summary.

### Release (`.github/workflows/release.yml`)

Triggered by pushing a tag matching `v*`:
1. Validates tag format (`vX.Y.Z` or `vX.Y.Z-qualifier`).
2. Runs unit tests.
3. `dotnet pack` with `-p:Version=<tag-without-v>`.
4. `dotnet nuget push` to NuGet.org (requires the `NUGET_API_KEY` secret).
5. Creates a GitHub Release with auto-generated notes (qualifier tags marked prerelease).

### Cutting a Release

```bash
git tag -a v0.2.0 -m "Release v0.2.0 - description"
git push origin v0.2.0
gh run watch
```

### Required Secrets

| Secret | Purpose |
|---|---|
| `NUGET_API_KEY` | NuGet.org API key used by `dotnet nuget push` |

### Dependabot (`.github/dependabot.yml`)

Weekly updates for the `nuget` and `github-actions` ecosystems.
