# Fuaran.DB.Dialect.DuckDb

The DuckDB dialect of the Fuaran.DB provider. It decides how a statement is spelled, which constructs it
does not lower, and how a host binds a parameter and decodes a result cell. It opens no connection and
references no driver. The host binds `DuckDb.parameterValue`, and hands each result cell, as its driver
read it, to `DuckDb.decodeCell`.

## Spelling

- **Identifiers** are double-quoted, and a double quote inside one is doubled: `a"b` is `"a""b"`.
- **Parameters** are positional markers, `$1`, `$2`, …. The marker for ordinal 0 is `$1`. A host adds the
  parameters in ordinal order.
- **Strings are read under the `POSIX` (binary) collation.** Every scanned string column and every string
  parameter is written `(CAST(… AS VARCHAR) COLLATE "POSIX")`, so strings compare, group and order by
  UTF-8 byte / code-point order regardless of any column or database collation (such as `NOCASE`), and so
  a bound `NULL` parameter (`SQLNULL` in DuckDB) is typed as `VARCHAR` before applying the collation.
- **Paging** is `ORDER BY key ASC|DESC NULLS LAST, … LIMIT $n OFFSET $m`. The provider has already clamped
  both counts at zero.
- **Booleans** are DuckDB's own `BOOLEAN`: a boolean value is a condition, and a condition is a value.

## The type map

| Column type | Engine type | Read back from |
|---|---|---|
| `int` | `INTEGER` | `integer`, `int`, `int4`, `signed`, `smallint`, `int2`, `short`, `tinyint`, `int1` |
| `float` | `DOUBLE` | `double`, `float8`, `real`, `float4`, `float` |
| `bool` | `BOOLEAN` | `boolean`, `bool`, `logical` |
| `string` | `VARCHAR` | `varchar`, `text`, `string`, `character varying` |
| `date` | `DATE` | `date` |
| `timestamp` (seconds) | `TIMESTAMP_S` | `timestamp_s` |
| `timestamp` (milliseconds) | `TIMESTAMP_MS` | `timestamp_ms` |
| `timestamp` (microseconds) | `TIMESTAMP` | `timestamp`, `timestamp without time zone`, `datetime` |
| `timestamp` (nanoseconds) | refused | `timestamp_ns` (reported, refused by `typeRefusal`) |
| `decimal` | `DECIMAL(38, 10)` | `decimal`, `numeric` |
| `int64` | `BIGINT` | `bigint`, `int8`, `long` |

The exact decimal is `DECIMAL(38, 10)` (bare `DECIMAL` in DuckDB defaults to `DECIMAL(18, 3)`). A value
outside the exact .NET `decimal` range is refused by `parameterValue` by name without rounding or
underflow. Because DuckDB caps `DECIMAL` at 38 digits, `DECIMAL(38, 10) * DECIMAL(38, 10)` is refused
statically via `Construct.DecimalOperator` so the step runs locally in the reference evaluator rather than
overflowing precision.

A timestamp keeps the unit its precision states (`TIMESTAMP_S`, `TIMESTAMP_MS`, `TIMESTAMP`). Because
DuckDB's standard `TIMESTAMP` keeps six fractional digits (1 microsecond) and .NET `DateTime` keeps 100 ns
ticks, a nanosecond timestamp is refused by name (`typeRefusal`). The following read as no column type:
- `HUGEINT`, which outgrows 64 bits, and the unsigned integers.
- `TIMESTAMPTZ` / `TIMESTAMP WITH TIME ZONE`, which carries an offset.
- `BLOB`, `UUID`, nested types and every other type.

A date binds as a `DateOnly`, and a timestamp as a `DateTime` of unspecified kind.

## Local CSV and Parquet files

A host can mount local CSV or Parquet files as DuckDB views (`CREATE VIEW "t" AS SELECT * FROM read_parquet('...')`
or `CREATE VIEW "t" AS SELECT * FROM read_csv('...', header=true, columns={...})` using `DuckDb.mapType` for
explicit model-driven column types) and pass admitted statements directly through `DuckDb.dialect` with zero
server infrastructure.

## What it lowers

- **Functions:** `Abs`, `Round` (the sign of `x` times `floor(abs(x))`, and one more where the fraction is a
  half or over, as the reference rounds), `Floor`, `Ceil`, `Trim` (over the pinned
  ASCII whitespace set `chr(32) || chr(9) || chr(13) || chr(10)`), `Sqrt` (returning `NULL` for negative
  arguments), and `Replace` (literal and case-sensitive).
- **Operators:** `+`, `-`, `*` (with static 38-digit decimal product overflow refusal), the comparisons,
  `AND`, `OR`, `Contains` (`contains`), `StartsWith` (`starts_with`), and `EndsWith` (`ends_with`).
- **Aggregates:** `Count`, `CountDistinct`, `Sum` (over `INTEGER` as `CAST(sum(x) AS BIGINT)` so `decodeCell`
  narrows and refuses int32 overflow with the reference's own `OverflowError`; a step that could keep such a sum
  from the result runs locally, `DECISIONS.md` D47), `Mean` (`avg(CAST(x AS DOUBLE))`),
  and `Min` / `Max` (`bool_and` / `bool_or` over `BOOLEAN`).
- **Joins:** every join kind the provider lowers (`Inner`, `Left`, `Right`, `Outer`, `Semi`, `Anti`).
- **Derived columns:** `Case`, `Coalesce`, `Not`, `IsNull`, `InList`, comparisons, and `Cast` over the
  declared subset (`int` -> `float`, `int` -> `bool`, `bool` -> `int`, and an instant to its UTC calendar day,
  `CAST(x AS DATE)`).
- **Date truncation** (`DECISIONS.md` D42): `DateTrunc` to a year, a quarter, a month or a day is
  `CAST(date_trunc(unit, CAST(x AS TIMESTAMP)) AS DATE)`, over a date or an instant. A week stays local, as in every
  dialect, because the planner does not admit it; DuckDB's own week begins on the Monday, as the reference's does.
- **The one write** (`DECISIONS.md` D34): an admitted append is `INSERT INTO "t" ("a", "b") VALUES ($1, $2), …`,
  every value a parameter and no `COLLATE` on a written value. In process there is no ceiling on an append's
  rows or parameters, so `Construct.Append` is never refused. A host runs the `WriteStatement` as a command that
  answers rows affected, never through its read path.
- **An append-only table's creation and its conflict** (`DECISIONS.md` D40): `CREATE TABLE IF NOT EXISTS "t" (…,
  PRIMARY KEY (…))`, the key's columns `NOT NULL`. A key violation is reported by the driver's error type
  `Constraint`, the dialect's one `KeyConflictCodes` entry: on a table it creates, the key is the only constraint an
  append can break.

- **Windows** (`DECISIONS.md` D39), where the provider shows the order total or the function is a rank:
  `row_number()`, `dense_rank()` (`Rank`, `DenseRank`), `rank()` (`CompetitionRank`), `lag` and `lead`; a running
  total over a decimal as `COALESCE(sum(x) OVER (… ROWS BETWEEN UNBOUNDED PRECEDING AND CURRENT ROW), 0)`, since
  the reference's starts from zero; a decimal total over the row and the two before it; and a running `max` or `min`
  over an integer, a decimal or a date. Order keys are written `NULLS LAST`. Each runs in process against its kit
  fixture (`window-*`).

### The 64-bit integer (DECISIONS.md D46)

An `int64` column is `BIGINT`, bound as the driver's own 64-bit integer and decoded whole. Over one, DuckDB lowers
reads, null tests, sort, page and grouping keys, a distinct, a declared join on two `int64` keys, `Min`,
`Max`, `Count` and `CountDistinct` (an int), and window partition and order keys. It refuses by name a
window that reads one (`Lag`, `Lead`, `CumulSum`, `RollingSum`, `CumulMax`, `CumulMin`,
`RollingMean`): not measured. Arithmetic, `Sum`, `Mean`, a comparison with a float, functions, `Coalesce`,
`Case` and `InList` over one stay local whatever the dialect (`int64NotLowered`), and so, by the planner's
totality verdict, do a comparison over one and a cast to one. The kit's `int64-*` fixtures run in process on every run.

## Every refusal it declares

Each refusal places the fold boundary at the step that uses the construct, and that step runs locally in the
reference evaluator. The conformance kit has a fixture that reaches each one.

| Construct | Why |
|---|---|
| `Lower`, `Upper` | DuckDB folds case by ASCII / Unicode rules that differ from the invariant culture |
| `Length` | `length` counts code points, where the reference counts UTF-16 code units |
| `Substr` | `substr` counts code points from 1, where the reference counts UTF-16 code units from 0 |
| `IndexOf` | `instr` counts code points from 1, where the reference counts UTF-16 code units from 0 |
| `DatePart` | date truncation: the reference reads a component from the first ten characters of its operand's text, a string among them, and `date_part` takes a date or timestamp |
| `DateDiffDays` | date truncation: the reference reads each operand's day from the first ten characters of its text, and `datediff` requires typed date or timestamp operands |
| `Concat` | `concat` reads a null as empty, and renders a non-string by its own output format |
| `Least`, `Greatest` | `least` and `greatest` skip a null argument, where the reference propagates it |
| `Pow`, `Exp`, `Ln`, `Log10` | not lowered: no pinned conformance fixture covers domain edges or last-place parity |
| `Div` | returns `Infinity`/`NaN` on float zero division and scales decimal quotients by its own rule |
| `Mod` | modulo semantics on zero divisor and non-integers differ from the reference |
| `Median`, `StdDev` | not measured / engine summation order |
| `First`, `Last` | an aggregate over a relation reads no row order |
| `Cast` to `VARCHAR`, `DECIMAL`, `TIMESTAMP` | formats, scales, and parses by DuckDB's own rules |
| `DecimalOperator(Mul, ...)` when `lp + rp > 38` | DuckDB caps `DECIMAL` at 38 digits |
| `Quotient`, `Rounded` to more than ten places, or over a decimal value written to more than ten | DuckDB holds an exact decimal as `DECIMAL(38, 10)`; at ten places or fewer every mode lowers (`DECISIONS.md` D41) |
| an empty `IN` list | DuckDB cannot spell `IN ()` |
| a window ordered by a string | DuckDB orders strings by code point, where the reference orders them by UTF-16 code unit |
| `CumulSum`, `RollingSum` over an integer or a float | the reference totals them in floating point, row by row, where DuckDB sums a frame exactly or in its own order |
| `CumulMax`, `CumulMin` over a float, a string, a boolean or a timestamp | not measured |
| `RollingMean` | the reference averages a trailing frame in floating point, summed in its own order; not measured |

A distinct lowers as a grouping on every column (`DECISIONS.md` D45): strings are read under the binary collation, so
every column type but a float compares as the reference's token does. One over a float column is refused by the provider on every
dialect, before this one is asked, and runs locally.

## Every difference it pins

| Difference | How it is pinned | Fixture | On the engine (DuckDB v1.5.6) |
|---|---|---|---|
| Collation and case | Spelled: strings are read under `POSIX`, overriding even `SET default_collation = 'nocase'`. | `difference-collation-case`, `difference-collation-order` | agreed |
| Code point order | Declared (`CodePointOrder`): under `POSIX`, strings order by UTF-8 code point, where the reference orders by UTF-16 code unit. | `difference-code-point-order` | differing as pinned (`CodePointOrder`), the one fixture that does |
| Null ordering in `ORDER BY` | Spelled: every page key is `NULLS LAST`. | `difference-null-ordering-asc`, `-desc` | agreed |
| Integer division / decimal scale | Refused: `Div`, `Mod` and overflowing decimal `Mul` run locally. Computed: an exact quotient is `HUGEINT` `//` and `%` over its operands scaled to integers, rounded once by the remainder under the named mode (`DECISIONS.md` D41). | `difference-integer-division`, `difference-decimal-scale-on-division`, the `quotient-*` fixtures | agreed; boundary at the refusal for `Div` and `Mod` |
| Float summation order | Declared (`FloatSummationOrder`). | `difference-float-summation-order` | agreed |
| Date truncation | Refused: `DatePart` and `DateDiffDays` run locally. Computed: `DateTrunc` and an instant's day, as above (`DECISIONS.md` D42). | `difference-date-truncation`, the `date-trunc-*` and `cast-instant-*` fixtures | agreed; boundary at the refusal for `DatePart` |
| Integer width of a pushed `Sum` | Decoded: `CAST(sum(x) AS BIGINT)` reaches `decodeCell`, which refuses past int32 with `OverflowError`. | `sum-int-overflow` | agreed |

## The value lookup

A value lookup (`ValueLookup`, `DECISIONS.md` D37) lowers whole for every comparison it offers, and reads the
search text literally in each: an **exact** match is `=`, a **prefix** match `starts_with(column, text)` and a
**contains** match `contains(column, text)`. None of the three reads a pattern, so no character of the text is a
wildcard and nothing needs escaping. Each compares under the `POSIX` collation the dialect reads every string
under: case-sensitively, by code point. The grouping and the sort that follow use the same collation. The suite
runs the lookup in process against DuckDB and checks each answer against the reference.

## Certification

`tests/Fuaran.DB.Tests/DuckDbTests.fs` executes the entire `Fuaran.DB.Conformance` kit in-process against
DuckDB (`DuckDB.NET.Data.Full`, referenced solely by the test project) on every test run with zero external
containers:

- **In-memory DuckDB tables (v1.5.6, kit 0.8.0):** 117 fixtures — **116 agreed, 1 differing as pinned (`difference-code-point-order` / `CodePointOrder`), 0 differing unexpectedly**.
- **Parquet file-backed views (`read_parquet`):** 117 fixtures — **116 agreed, 1 differing as pinned (`CodePointOrder`), 0 differing unexpectedly**.
- **CSV file-backed views (`read_csv` with model-driven column types):** 117 fixtures — **116 agreed, 1 differing as pinned (`CodePointOrder`), 0 differing unexpectedly**.
- **Staged shapes, second-schema tables, timestamp unit round-trip, and `NOCASE` collation falsifier:** all agreed.
- **The write fixtures (kit 0.9.0):** 16 fixtures — the 4 admitted appends (one of 700 rows) written by the engine and
  read back as the reference reads them back, and the 12 refused each by its `DB-WRITE-*` code.
- **The stream scenario (kit 0.9.0):** the store table created twice, its key read from the catalogue, appended
  to, appended to again at a taken key as the typed conflict with nothing written, and both stream reads agreeing
  with the reference.
