# Fuaran.DB.Dialect.PostgreSql

The PostgreSQL dialect of the Fuaran.DB provider. It decides how a statement is spelled, which constructs it
does not lower, and how a host binds a parameter and decodes a result cell. It opens no connection and
references no driver. The host binds `PostgreSql.parameterValue`, and hands each result cell, as its driver
read it, to `PostgreSql.decodeCell`. It needs PostgreSQL 11 or later, for `starts_with`.

## Spelling

- **Identifiers** are double-quoted, and a double quote inside one is doubled: `a"b` is `"a""b"`. A quoted
  identifier keeps its case. The provider never writes an unquoted one, so a table created unquoted (and
  therefore folded to lower case) must be modelled under its lower-case name.
- **Parameters** are positional markers, `$1`, `$2`, …. The marker for ordinal 0 is `$1`. A host adds the
  parameters in ordinal order, each with the engine type below.
- **Strings are read under the `C` collation.** Every scanned string column and every string parameter is
  written `(… COLLATE "C")`, so strings compare, group and order by code point, whatever the column or the
  database declares. A linguistic collation would order `a` before `B`, which the reference does not.
- **Paging** is `ORDER BY key ASC|DESC NULLS LAST, … LIMIT $n OFFSET $m`. The provider has already clamped
  both counts at zero.
- **Booleans** are PostgreSQL's own: a boolean value is a condition, and a condition is a value.

## The type map

| Column type | Engine type | Read back from |
|---|---|---|
| `int` | `integer` | `integer`, `int`, `int4`, `smallint`, `int2` |
| `float` | `double precision` | `double precision`, `float8`, `real`, `float4` |
| `bool` | `boolean` | `boolean`, `bool` |
| `string` | `text` | `text`, `varchar`, `character varying` |
| `date` | `date` | `date` |
| `timestamp` (seconds) | `timestamp(0) without time zone` | `timestamp(0)` |
| `timestamp` (milliseconds) | `timestamp(3) without time zone` | `timestamp(1)` to `(3)` |
| `timestamp` (microseconds) | `timestamp(6) without time zone` | `timestamp(4)` to `(6)`, `timestamp`, `timestamp without time zone` |
| `timestamp` (nanoseconds) | refused | |
| `decimal` | `numeric` | `numeric`, `decimal` |
| `int64` | `bigint` | `bigint`, `int8` |

The exact decimal is an unconstrained `numeric`, which holds the reference's value exactly. A value outside
the .NET decimal's range is refused by `parameterValue` by name. A timestamp keeps the fractional digits
its unit states. `timestamp` holds at most six (1 microsecond), so a nanosecond timestamp is refused by
name (`typeRefusal`): `createTable` answers `Error` naming the column, and a nanosecond parameter is a
refused construct. A reported timestamp keeps the unit its precision states, the coarsest that holds its
digits (a bare `timestamp` is the engine's default of six). A timestamp value travels at its column's
unit: `parameterValue` binds a `DateTime` exact to the cell's fraction, and `decodeCell` writes the
engine's value at the column's unit, refusing by name one finer than the unit rather than truncating it.
The following read as no column type:
- `timestamp with time zone`, which carries an offset.
- `character`, which compares with its padding ignored.
- `money`, which formats by the session's locale.
- Binary and every other type.

A date binds as a `DateOnly`, and a timestamp as a `DateTime` of unspecified kind.

## What it lowers

- **Functions:**
  - `Abs`.
  - `Round`, spelled as the sign of `x` times `floor(abs(x))`, and one more where the fraction is a half or
    over. That is the reference's own rounding, where `round` would round a double half to even.
  - `Floor` and `Ceil`.
  - `Trim`, over the reference's pinned set: space, tab, carriage return and line feed.
  - `Sqrt`, which answers null for a negative argument as the reference does, where `sqrt` would raise.
  - `Replace`, which is literal and case-sensitive. An empty search leaves the text as it is.
- **Operators:** `+`, `-`, `*`, the comparisons, `AND` and `OR`. The substring tests read no wildcard:
  `Contains` is `strpos(a, b) > 0`, `StartsWith` is `starts_with(a, b)`, and `EndsWith` compares
  `right(a, length(b))` with `b`.
- **Aggregates:**
  - `Count` and `CountDistinct`. Both answer a `bigint`, which `decodeCell` narrows. A count counts the
    present values, which is the reference's `Count`: the kit's nine `count-*` fixtures (`DECISIONS.md` D16)
    put it over an all-null group, a mixed group, no rows with and without a key, a null grouping key, the
    nulls a left join leaves, a grouped operand's counts after a left join, rows beside values, and a
    distinct count past a null, and each agreed on the engine. Nothing is pinned.
  - `Sum`. Over `integer` it is `CAST(sum(x) AS bigint)`, a `bigint` at every depth, which `decodeCell`
    refuses past int32 with the reference's own refusal. The cast is there because an int the statement
    computed (a count, a sum) is a `bigint` in the engine, and `sum` over a `bigint` answers a `numeric`:
    `count-operand-after-left-join` found it on the engine (`DECISIONS.md` D16). The refusal is met only where a
    cell of the sum is read, so the provider keeps local every step that could keep one from the result
    (`DECISIONS.md` D47).
  - `Mean`, as `avg` over a `double precision` cast.
  - `Min` and `Max`. Over `boolean` they are `bool_and` and `bool_or`.
- **Joins:** every join kind the provider lowers. A join to a grouped operand (`DECISIONS.md` D16) joins a
  derived table, the operand's own select grouped on the join's keys; nothing in the dialect changes for it.
- **Derived columns** (`DECISIONS.md` D15): a `Derive` the provider lowers is a select of computed
  columns, and a grouping keyed by one groups that select. A computed string is read under `C` like any
  other, because its arms are scanned columns and parameters, each already written `COLLATE "C"`.

  | Form | PostgreSQL | Against the reference |
  |---|---|---|
  | `Case` | `(CASE WHEN … THEN … ELSE … END)`; a missing otherwise is a typed null parameter | matches |
  | `Coalesce` | `COALESCE(…)` over arms of one type | matches; arms of two types are undecided and stay local |
  | `Cast` to `double precision` from `integer` | `CAST(x AS double precision)` | matches: exact over int32 |
  | `Cast` to `boolean` from `integer` | `CAST(x AS boolean)` | matches: any non-zero integer is true |
  | `Cast` to `integer` from `boolean` | `CAST(x AS integer)` | matches: 1 and 0 |
  | `Cast` to `date` from `timestamp` | `CAST(x AS date)` | matches: a timestamp without a zone is the instant's UTC calendar day (`DECISIONS.md` D42) |
  | `Cast` to `text`, `numeric`, `timestamp` | refused | PostgreSQL formats a float and a boolean as text by its own rules, keeps a scale the reference does not state, and parses a string by the session's `DateStyle` |
  | `DateTrunc` to a year, a quarter, a month or a day | `CAST(date_trunc(unit, CAST(x AS timestamp)) AS date)` | matches over a date and over an instant: the operand is zoneless, so no session time zone is read (`DECISIONS.md` D42); a week stays local, as in every dialect, because the planner does not admit it |
  | `Not`, `IsNull`, `InList`, a comparison | a condition, which is a boolean value here | matches |
  | the functions and operators above | as in a predicate | matches |

- **Windows** (`DECISIONS.md` D39), where the provider shows the order total or the function is a rank:
  `row_number()`, `dense_rank()` (`Rank`, `DenseRank`), `rank()` (`CompetitionRank`), `lag` and `lead`; a running
  total over a `numeric` as `COALESCE(sum(x) OVER (… ROWS BETWEEN UNBOUNDED PRECEDING AND CURRENT ROW), 0)`, since
  the reference's starts from zero; a `numeric` total over the row and the two before it; and a running `max` or
  `min` over an integer, a `numeric` or a date. Order keys are written `NULLS LAST`. A string partition key lowers:
  read under `C`, strings partition by their bytes. The live leg runs the kit's `window-*` fixtures when armed; it is
  Pending at this decision, so these rest on PostgreSQL's documented window semantics and the reference-engine run.

### The 64-bit integer (DECISIONS.md D46)

An `int64` column is `bigint`, bound as the driver's own 64-bit integer and decoded whole. Over one, PostgreSQL lowers
reads, null tests, sort, page and grouping keys, a distinct, a declared join on two `int64` keys, `Min`,
`Max`, `Count` and `CountDistinct` (an int), and window partition and order keys. It refuses by name a
window that reads one (`Lag`, `Lead`, `CumulSum`, `RollingSum`, `CumulMax`, `CumulMin`,
`RollingMean`): not measured. Arithmetic, `Sum`, `Mean`, a comparison with a float, functions, `Coalesce`,
`Case` and `InList` over one stay local whatever the dialect (`int64NotLowered`), and so, by the planner's
totality verdict, do a comparison over one and a cast to one. The kit's `int64-*` fixtures run on the armed PostgreSQL leg.

## Every refusal it declares

Each refusal places the fold boundary at the step that uses the construct, and that step runs locally in the
reference evaluator. The conformance kit has a fixture that reaches each one.

| Construct | Why |
|---|---|
| `Lower`, `Upper` | case folding follows the collation's character classes, which under `C` reach ASCII only |
| `Length` | `length` counts code points, where the reference counts UTF-16 code units |
| `Substr` | `substr` counts code points from 1, where the reference counts UTF-16 code units from 0 |
| `IndexOf` | `strpos` counts code points from 1, where the reference counts UTF-16 code units from 0 |
| `DatePart` | date truncation: the reference reads a component from the first ten characters of its operand's text, a string among them, and `date_part` takes a date or timestamp and answers a double |
| `DateDiffDays` | date truncation: the reference reads each operand's day from the first ten characters of its text, and PostgreSQL parses a string by the session's `DateStyle` |
| `Concat` | `concat` reads a null as empty, and renders a non-string by its own output format |
| `Least`, `Greatest` | PostgreSQL skips a null argument, where the reference propagates it |
| `Div` | integer division: PostgreSQL truncates an integer quotient where the reference answers a float, raises on a zero divisor where the reference answers null, and scales a numeric quotient by its own rule |
| `Mod` | PostgreSQL raises on a zero divisor, where the reference answers null |
| `Median` | the median is the ordered-set aggregate `percentile_cont`, which answers a double for every input type; not measured |
| `StdDev` | `stddev_pop` sums in the engine's order; not measured |
| `First`, `Last` | an aggregate over a relation reads no row order |
| `Cast` to `text`, `numeric`, `timestamp` | `CAST` formats, scales and parses by PostgreSQL's own rules (D15) |
| an empty `IN` list | PostgreSQL cannot spell `IN ()` |
| an append of more than 65535 parameters | the engine's ceiling on one statement's parameters (`DECISIONS.md` D34) |
| a window ordered by a string | under `C`, PostgreSQL orders strings by code point, where the reference orders them by UTF-16 code unit |
| `CumulSum`, `RollingSum` over an integer or a float | the reference totals them in floating point, row by row, where PostgreSQL sums a frame exactly or in its own order |
| `CumulMax`, `CumulMin` over a float, a string, a boolean or a timestamp | not measured |
| `RollingMean` | the reference averages a trailing frame in floating point, summed in its own order; not measured |

A distinct lowers as a grouping on every column (`DECISIONS.md` D45): strings are read under the binary collation, so
every column type but a float compares as the reference's token does. One over a float column is refused by the provider on every
dialect, before this one is asked, and runs locally.

## Every difference it pins

The last column is what the recorded engine run measured (PostgreSQL 17.11, `DECISIONS.md` D11.5).

| Difference | How it is pinned | Fixture | On the engine |
|---|---|---|---|
| Collation and case | Spelled: strings are read under `C`, so they compare case-sensitively and by code point. The armed leg requires that no fixture differ as the case-insensitive pin predicts. | `difference-collation-case`, `difference-collation-order` | agreed, under a libc database and an ICU one |
| Code point order | Declared: under `C`, strings order by code point, where the reference orders them by UTF-16 code unit. They part only where a character beyond the Basic Multilingual Plane meets one in U+E000 to U+FFFF. The kit accepts the reference's answer over strings re-encoded to code-point order (`CodePointOrder`). | `difference-code-point-order` | differing as pinned (`CodePointOrder`), the one fixture that does |
| Null ordering in `ORDER BY` | Spelled: every page key is `NULLS LAST`. | `difference-null-ordering-asc`, `-desc` | agreed |
| Integer division | Refused: `Div` and `Mod` run locally. | `difference-integer-division` | agreed, boundary at the refusal |
| Float summation order | Declared: a float `Sum` or `Mean` may add in the engine's order. | `difference-float-summation-order` | agreed |
| Decimal scale on division | Refused: `Div` runs locally. Computed: an exact quotient is `numeric` `div` and `mod` over its operands scaled to integers, rounded once by the remainder under the named mode, at every scale the reference admits (`DECISIONS.md` D41); no live engine has run it here. | `difference-decimal-scale-on-division`, the `quotient-*` fixtures | agreed over the reference engine; the live leg is Pending |
| Date truncation | Refused: `DatePart` and `DateDiffDays` run locally. Computed: `DateTrunc` and an instant's day, as above (`DECISIONS.md` D42). | `difference-date-truncation`, the `date-trunc-*` and `cast-instant-*` fixtures | agreed, boundary at the refusal for `DatePart` |
| The integer width of a pushed `Sum` | Decoded: the engine answers a `bigint`, and `decodeCell` refuses it past int32 with the reference's own refusal. | `sum-int-overflow` | agreed |

## The value lookup

A value lookup (`ValueLookup`, `DECISIONS.md` D37) lowers whole for every comparison it offers, and reads the
search text literally in each: an **exact** match is `=`, a **prefix** match `starts_with(column, text)` and a
**contains** match `strpos(column, text) > 0`. None of the three reads a pattern, so no character of the text is a
wildcard and nothing needs escaping. Each compares under the `C` collation the dialect reads every string under:
case-sensitively, by code point. The grouping and the sort that follow use the same collation.

## Certification

`Fuaran.DB.Conformance` runs its fixtures through this dialect and a host's executor, and reports each one as
agreed, differing as pinned, or differing unexpectedly. When `FUARAN_DB_POSTGRESQL` holds a connection
string, the repository's suite runs the kit against that server. It creates a UTF-8 database from
`template0` for the run and drops it afterwards, which needs PostgreSQL 13. It runs the falsifier, a dialect
that reads strings bare, over a database under the ICU root locale, which needs PostgreSQL 15, and runs this
dialect over that same database, where it must still agree. When the variable is not set, the suite reports
the leg as Pending.

**The recorded run** (`DECISIONS.md` D11.5) was made on PostgreSQL 17.11 (x86-64 build, under emulation on
ARM64 Windows), in a UTF-8 database under the libc collation `English_United Kingdom.1252`. Of 64 fixtures,
63 agreed, 1 differed as pinned (`difference-code-point-order`) and 0 differed unexpectedly, before any
change to this dialect, which therefore needed none. Over the ICU root locale this dialect also gave 63,
1 and 0, and the falsifier went red there on `difference-collation-order`. That run covers what the
in-memory run cannot: the spelling, the type map in both directions, result decoding, the `COLLATE "C"`
read, the `Round` formula (`filter-round`), and the four constructs SQL Server refuses (`reach-replace`,
`reach-contains`, `reach-starts-with`, `reach-ends-with`).

**The recorded run with derived columns, grouped operands and the count fixtures** (`DECISIONS.md` D16) was
made on PostgreSQL 18.6 (Debian build, x86-64, in a local container), in a UTF-8 database under the libc
collation `en_US.utf8`. Of 107 fixtures, 106 agreed, 1 differed as pinned (`difference-code-point-order`) and
0 differed unexpectedly, the derive fixtures of D15 among them. Over the ICU root locale this dialect also gave
106, 1 and 0, and the falsifier went red there on `difference-collation-order`. Before the `Sum` cast above,
`count-operand-after-left-join` differed: the engine answered a `numeric` where the statement selects an int.

## Warehouses

The suite carries a warehouse leg through this dialect's shipped value, `PostgreSql.dialect`, unchanged (Phase 38,
`DECISIONS.md` D38): `FUARAN_DB_REDSHIFT` arms it against Amazon Redshift, and it is Pending without the variable.
Armed, it names the engine that answered by `version()`, runs the kit, the capped fixtures and the write fixtures in a
schema it creates for the run and drops afterwards, and prints every fixture's verdict.

**No warehouse run is recorded.** This dialect is not certified against Redshift, no variant value exists, and no
refusal has been added for it.

| Warehouse | Leg | Run | Engine and version | Agreed | Refusals that apply there |
|---|---|---|---|---|---|
| Amazon Redshift | `FUARAN_DB_REDSHIFT` | not run | not recorded | not recorded | not known: this dialect's own, until a run shows more |
