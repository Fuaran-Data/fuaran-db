# Fuaran.DB.Dialect.SqlServer

The SQL Server (T-SQL) dialect of the Fuaran.DB provider. It decides how a statement is spelled, which
constructs it does not lower, and how a host binds a parameter and decodes a result cell. It opens no
connection and references no driver: the host binds `SqlServer.parameterValue` and hands each result cell,
as its driver read it, to `SqlServer.decodeCell`.

## Spelling

- **Identifiers** are bracketed, a closing bracket doubled: `ORD_NOTE]X` is `[ORD_NOTE]]X]`.
- **Parameters** are named markers, `@p0`, `@p1`, …; a host declares each with the engine type below.
- **Paging** is `ORDER BY … OFFSET @off ROWS FETCH NEXT … ROWS ONLY`, each key preceded by
  `CASE WHEN key IS NULL THEN 1 ELSE 0 END` so nulls sort last in either direction. T-SQL refuses a fetch of
  no rows, so the page also carries `WHERE @limit > 0` and its fetch count never falls below one: a page
  of zero rows is a valid statement that keeps none.
- **Booleans.** T-SQL has no boolean type: a bit read where a condition is required is spelled `(v = 1)`,
  and a condition read where a value is required is
  `(CASE WHEN c THEN CAST(1 AS bit) WHEN NOT c THEN CAST(0 AS bit) END)`, which keeps its third value.

## The type map

| Column type | Engine type | Read back from |
|---|---|---|
| `int` | `int` | `int`, `smallint`, `tinyint` |
| `float` | `float` | `float`, `real` |
| `bool` | `bit` | `bit` |
| `string` | `nvarchar(max)` | `nvarchar`, `varchar`, `nchar`, `char` |
| `date` | `date` | `date` |
| `timestamp` (seconds) | `datetime2(0)` | `datetime2(0)`, `smalldatetime` |
| `timestamp` (milliseconds) | `datetime2(3)` | `datetime2(1)` to `(3)`, `datetime` |
| `timestamp` (microseconds) | `datetime2(6)` | `datetime2(4)` to `(6)` |
| `timestamp` (nanoseconds) | refused | `datetime2(7)`, `datetime2` |
| `decimal` | `decimal(38, 10)` | `decimal`, `numeric`, `money`, `smallmoney` |
| `int64` | `bigint` | `bigint` |

The exact decimal is `decimal(38, 10)`: a value with more than ten digits after the point is rounded by
the engine when it is stored, and a value outside the .NET decimal's range is refused by
`parameterValue` by name. `datetimeoffset`, binary and spatial types read as no column type.
A timestamp keeps the fractional digits its unit states. `datetime2` holds at most seven (100 ns), so a
nanosecond timestamp is refused by name (`typeRefusal`): `createTable` answers `Error` naming the column,
and a nanosecond parameter is a refused construct. A reported timestamp keeps the unit its precision
states, the coarsest that holds its digits (a bare `datetime2` is the engine's default of seven). A
timestamp value travels at its column's unit: `parameterValue` binds a `DateTime` exact to the cell's
fraction, and `decodeCell` writes the engine's value at the column's unit, refusing by name one finer than
the unit rather than truncating it.

## What it lowers

Functions `Abs`, `Round` (`ROUND(x, 0)`, half away from zero, as the reference rounds), `Floor`, `Ceil`,
`Trim` (the reference's pinned set: space, tab, carriage return, line feed) and `Sqrt` (null for a negative
argument, as the reference answers, where `SQRT` would raise). Operators `+`, `-`, `*`, the comparisons,
`AND` and `OR`. Aggregates `Count`, `CountDistinct`, `Sum` (over `int` widened to `bigint`, refused past 32 bits
where a cell of it is read, so a step that could keep one from the result runs locally, `DECISIONS.md` D47), `Mean`
(`AVG` over a `float` cast), `Min` and `Max` (over `bit` through `tinyint`). Every join kind the provider
lowers.

Windows (`DECISIONS.md` D39), where the provider shows the order total or the function is a rank:
`ROW_NUMBER()`, `DENSE_RANK()` (`Rank`, `DenseRank`), `RANK()` (`CompetitionRank`), `LAG` and `LEAD`; a running
total over a `decimal` as `COALESCE(SUM(x) OVER (… ROWS BETWEEN UNBOUNDED PRECEDING AND CURRENT ROW), 0)`, since the
reference's starts from zero; a `decimal` total over the row and the two before it; and a running `MAX` or `MIN` over
an `int`, a `decimal` or a `date`. T-SQL sorts nulls first, so each order key is preceded by a null flag,
`CASE WHEN k IS NULL THEN 1 ELSE 0 END`; a window with no order key is ordered by `(SELECT NULL)`, which the order
rule admits only where every row is a peer. The live leg runs the kit's `window-*` fixtures when armed; it is Pending
at this decision, so these rest on T-SQL's documented window semantics and the reference-engine run.

### Derived columns

A `Derive` the provider lowers (its column's type decided by the schema, its expression in the declared
subset) is a select of computed columns, and a grouping keyed by one groups that select. Each expression
form in a computed column, against the reference:

| Form | T-SQL | Against the reference |
|---|---|---|
| `Case` | `(CASE WHEN … THEN … ELSE … END)`; a missing otherwise is a typed null parameter | matches: the first branch whose condition holds, an untaken branch not evaluated |
| `Coalesce` | `COALESCE(…)` over arms of one type | matches; arms of two types are undecided and stay local, so T-SQL's own type precedence is never reached |
| `Cast` to `float` from `int` | `CAST(x AS float)` | matches: exact over int32 |
| `Cast` to `bit` from `int` | `CAST(x AS bit)` | matches: any non-zero integer is 1, as the reference reads it as true |
| `Cast` to `int` from `bit` | `CAST(x AS int)` | matches: 1 and 0 |
| `Cast` to `date` from `datetime2` | `CAST(x AS date)` | matches: the instant's UTC calendar day, as the reference reads it (`DECISIONS.md` D42) |
| `Cast` to `nvarchar`, `decimal`, `datetime2` | refused | T-SQL formats a number, a bit and a date as text by its own rules, takes the declared scale of `decimal(38, 10)`, and parses a string by the session's language settings |
| `DateTrunc` to a year, a quarter, a month or a day | a `CASE` over the bound unit: `DATEFROMPARTS` from the operand's `YEAR` and `MONTH`, and the day by `CAST(x AS date)`; never `DATETRUNC`, which needs SQL Server 2022 and takes its unit as a keyword | matches over a date and over an instant (`DECISIONS.md` D42); a week stays local, as in every dialect, because the planner does not admit it |
| `Not`, `IsNull`, `InList`, a comparison | a condition read as a value, `(CASE WHEN c THEN CAST(1 AS bit) WHEN NOT c THEN CAST(0 AS bit) END)` | matches, keeping the third value |
| `Abs`, `Round`, `Floor`, `Ceil`, `Trim`, `Sqrt`, `+`, `-`, `*` | as in a predicate, above | matches, with the refusals below unchanged |

The provider admits only those four cast pairs, a cast to the operand's own type and a cast of a null;
the dialect's `Cast` refusals name the rest, should the provider's subset widen.

### A join to a grouped operand

A join whose right side is a grouped operand (`DECISIONS.md` D16) is a join to a derived table, the operand's
own select grouped on the join's keys, spelled by the renderer as any other right side. Its parameters follow
the left side's. Nothing in the dialect changes for it: every construct inside the operand is asked about
exactly as it is in the pipeline.

The operand's scan is read as written (`DECISIONS.md` D49). Where the statement is a chain of common table
expressions, the other dialects narrow that scan to the keys of the relation it joins, a
`WHERE EXISTS (SELECT 1 FROM <left> WHERE …)` before the grouping (`DECISIONS.md` D28); this dialect withholds it
(`Narrowing.withheld`). SQL Server expands a common table expression at each reference, so the narrowing re-read the
joined relation once for each row it tested, under a plan compiled for the rows of the first parameters it saw, and
the page reads grew faster than the rows. Read as written, a day's rows joined to three grouped operands read
pages in proportion to the rows on one cached plan, measured from the server's own page counts by the armed leg. The
engine seeks an operand by the join's key on its own where an index leads with it. The rows are the same either way:
`operand-left-filtered` in the kit holds that.

### `Count` against the reference

`COUNT(x)` counts the present values of `x` and answers `int`, which is the reference's `Count`; nothing is
spelled differently and nothing is pinned. Each case has a fixture, and each agreed on the engine:

| Case | Fixture | Answer |
|---|---|---|
| A group whose values are all null | `count-all-null-group` | 0 |
| A group of present and null values | `count-mixed-group` | the present values |
| No rows, with a key | `count-empty-keyed` | no groups |
| No rows, with no key | `count-empty-keyless` | no row (`HAVING COUNT(*) > 0`, D4.5) |
| Nulls in a grouping key | `count-null-key` | one group for the null key |
| The columns a left join leaves null | `count-after-left-join` | 0 for the unmatched row |
| A grouped operand's count after a left join | `count-operand-after-left-join` | null for the unmatched row, skipped by a count over it |
| Rows beside values | `count-rows-and-values` | a count of a derived constant is the rows |
| A distinct count past a null | `count-distinct-null` | the null skipped |

### The 64-bit integer (DECISIONS.md D46)

An `int64` column is `bigint`, bound as the driver's own 64-bit integer and decoded whole. Over one, SQL Server lowers
reads, null tests, sort, page and grouping keys, a distinct, a declared join on two `int64` keys, `Min`,
`Max`, `Count` and `CountDistinct` (an int), and window partition and order keys. It refuses by name a
window that reads one (`Lag`, `Lead`, `CumulSum`, `RollingSum`, `CumulMax`, `CumulMin`,
`RollingMean`): not measured. Arithmetic, `Sum`, `Mean`, a comparison with a float, functions, `Coalesce`,
`Case` and `InList` over one stay local whatever the dialect (`int64NotLowered`), and so, by the planner's
totality verdict, do a comparison over one and a cast to one. The kit's `int64-*` fixtures run on the armed SQL Server leg.

## Every refusal it declares

Each places the fold boundary at the step that uses it, and the step runs locally in the reference
evaluator. The conformance kit has a fixture reaching each one.

| Construct | Why |
|---|---|
| `Lower`, `Upper` | T-SQL folds case by the column's collation, not by the invariant culture |
| `Length` | T-SQL's `LEN` ignores trailing spaces |
| `Substr` | `SUBSTRING` counts from 1, shortens an out-of-range start rather than clamping it, and raises on a negative length |
| `DatePart` | date truncation: the reference reads a date from the first ten characters of its text, and `DATEPART` takes its grain as a keyword, which a parameter cannot supply |
| `DateDiffDays` | date truncation: the reference reads each operand's day from the first ten characters of its text, a string among them, and T-SQL parses a string by the session's language settings |
| `Concat` | `CONCAT` reads a null as empty, and renders a non-string by its own formatting |
| `Replace` | `REPLACE` matches under the column's collation, so it can fold case |
| `IndexOf` | `CHARINDEX` matches under the column's collation and counts from 1 |
| `Least`, `Greatest` | T-SQL skips a null argument, where the reference propagates it |
| `Div` | integer division: T-SQL truncates an integer quotient where the reference answers a float, raises on a zero divisor where the reference answers null, and scales a decimal quotient by its own rule |
| `Mod` | T-SQL raises on a zero divisor, where the reference answers null |
| `Contains`, `StartsWith`, `EndsWith` | `LIKE` reads wildcards in the pattern and matches under the column's collation |
| `Median` | T-SQL has no median aggregate; `PERCENTILE_CONT` is a window function |
| `StdDev` | `STDEVP` sums in the engine's order; not measured |
| `First`, `Last` | an aggregate over a relation reads no row order |
| `Cast` to `nvarchar`, `decimal`, `date`, `datetime2` | `CAST` formats, scales and parses by T-SQL's own rules (D15) |
| `Quotient`, `Rounded` | decimal scale on division: T-SQL divides exactly only within `bigint`, which a `decimal(38, 10)` operand outgrows, and scales a decimal quotient by its own rule, so every mode is refused (`DECISIONS.md` D41) |
| an empty `IN` list | T-SQL cannot spell `IN ()` |
| an append of more than 1000 rows or 2098 parameters | the engine's ceilings: 1000 row value lists in one `INSERT`, and 2100 parameters less the two a parameterised call spends (`DECISIONS.md` D34) |
| a window partitioned or ordered by a string | T-SQL compares, partitions and orders strings under the column's collation, which can fold case |
| a distinct over a string column | T-SQL compares strings under the column's collation, which can fold case, and ignores trailing spaces, so it can keep one row where the reference keeps two (`DECISIONS.md` D45) |
| `CumulSum`, `RollingSum` over an `int` or a `float` | the reference totals them in floating point, row by row, where T-SQL sums a frame exactly or in its own order |
| `CumulMax`, `CumulMin` over a `float`, a string, a `bit` or a `datetime2` | not measured |
| `RollingMean` | the reference averages a trailing frame in floating point, summed in its own order; not measured |

A distinct over columns of any other type lowers as a grouping on every column (`DECISIONS.md` D45). One over a float
column is refused by the provider on every dialect, before this one is asked, and runs locally.

`Lower`, `Upper`, `Length`, `Median`, `StdDev`, `First`, `Last`, every cast but the four it admits, the
exact roundings and the empty list are also outside the provider's own declared subset, which refuses them
first.

## Every difference it pins

| Difference | How it is pinned | Fixture |
|---|---|---|
| Collation and case | Declared: strings compare, group and order under the column's collation. Under a case-insensitive one an answer may be the reference's over case-folded strings, and the kit accepts exactly that answer as differing as pinned. The kit's other fixtures keep strings distinct under any collation; trailing spaces, which T-SQL ignores in a comparison, are kept out of them too. | `difference-collation-case`, `difference-collation-order` |
| Null ordering in `ORDER BY` | Spelled: every page key sorts nulls last explicitly. | `difference-null-ordering-asc`, `-desc` |
| Integer division | Refused: `Div` and `Mod` run locally. | `difference-integer-division` |
| Float summation order | Declared: a float `Sum` or `Mean` may add in the engine's order; the kit accepts the reference's answer under any order of the source rows. | `difference-float-summation-order` |
| Decimal scale on division | Refused: `Div`, `Quotient` and `Rounded` run locally, under every rounding mode (`DECISIONS.md` D41). | `difference-decimal-scale-on-division` |
| Date truncation | Refused: `DatePart` and `DateDiffDays` run locally. Computed: `DateTrunc` and an instant's day, as above (`DECISIONS.md` D42). | `difference-date-truncation`, the `date-trunc-*` and `cast-instant-*` fixtures |
| The integer width of a pushed `Sum` | Decoded: a `Sum` over `int` is widened to `bigint` in the engine and refused past int32 by `decodeCell`, with the reference's own refusal. | `sum-int-overflow` |

## The value lookup

A value lookup (`ValueLookup`, `DECISIONS.md` D37) is answered only from a statement that carries the whole of it.
Here an **exact** match lowers, as `=` under the column's collation: under a case-insensitive collation it matches a
stored value that differs from the search text only in case, and the grouping that follows answers one spelling
per case-folded value, the engine's choice. A **prefix** or **contains** match does not lower (`StartsWith` and
`Contains` are refused, above: T-SQL's `LIKE` reads wildcards in the pattern and matches under the column's
collation), so the lowering leaves the match to run locally over rows the row ceiling may have cut, and the lookup
refuses it by name (`DB-LOOKUP-NOT-LOWERED`) rather than answer a list that could miss a value. No search text is
ever spelled into a `LIKE` pattern.

## Certification

`Fuaran.DB.Conformance` runs its fixtures through this dialect and a host's executor and reports each as
agreed, differing as pinned or differing unexpectedly. The repository's suite runs it against a server
when `FUARAN_DB_SQLSERVER` holds a connection string, creating and dropping a database for the run, and
reports the leg as Pending when it does not.

**The recorded run with derived columns** (`DECISIONS.md` D15) was made on SQL Server 2025 LocalDB
17.0.4025.3 (Express Edition, 64-bit), collation `SQL_Latin1_General_CP1_CI_AS`: of 91 fixtures, 89 agreed,
2 differed as pinned (the collation pair) and 0 differed unexpectedly. Every derive fixture agreed on the
engine, the first consumer's roll-up among them.

**The recorded run with grouped operands and the count fixtures** (`DECISIONS.md` D16) was made on the same
engine and collation: of 107 fixtures, 105 agreed, 2 differed as pinned (the collation pair) and 0 differed
unexpectedly. All seven grouped-operand fixtures and all nine count fixtures agreed, the first consumer's
attribution shape (`operand-attribution-rollup`) among them.

## Warehouses

The suite carries two warehouse legs through this dialect's shipped value, `SqlServer.dialect`, unchanged (Phase 38,
`DECISIONS.md` D38): `FUARAN_DB_SYNAPSE` arms one against Azure Synapse and `FUARAN_DB_FABRIC` one against a
Microsoft Fabric Data Warehouse's T-SQL endpoint. Each is Pending without its variable. Armed, it names the engine
that answered (from `SERVERPROPERTY('EngineEdition')`, with the product version, edition, collation and `@@VERSION`),
runs the kit, the capped fixtures and the write fixtures, and prints every fixture's verdict. It runs in the database
the connection string names, refuses to start when that database already holds a table the kit would replace, and
drops every table it seeded.

**No warehouse run is recorded.** This dialect is not certified against any of them, no variant value exists, and no
refusal has been added for one.

| Warehouse | Leg | Run | Engine and version | Agreed | Refusals that apply there |
|---|---|---|---|---|---|
| Azure Synapse, dedicated SQL pool | `FUARAN_DB_SYNAPSE` | not run | not recorded | not recorded | not known: this dialect's own, until a run shows more |
| Azure Synapse, serverless SQL pool | `FUARAN_DB_SYNAPSE` | not run | not recorded | not recorded | not known: this dialect's own, until a run shows more |
| Microsoft Fabric Data Warehouse | `FUARAN_DB_FABRIC` | not run | not recorded | not recorded | not known: this dialect's own, until a run shows more |

A run against one engine certifies that engine only: a dedicated and a serverless pool are different engines. For
Fabric, four differences were named when its leg was asked for: `datetime2` precision, collations, `decimal(38, 10)`
and date-predicate pruning over Delta and Parquet storage. The first three are for an armed run to classify as a
spelling a variant value carries, a refusal by name, or a finding. The fourth is a matter of cost, not of answers, so
the kit, which compares answers, cannot certify it.
