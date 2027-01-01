# Fuaran.DB

**The dataset model: what a source holds, and what may be asked of it.**

A query sent from an analytical module to a database is still an attack surface. This domain closes it
the way a renderer closes a display: the query is data, and the host that owns the connection runs only
what it can check.

- **The artefact is the dataset model**: sources, tables, columns with a type and a classification,
  permitted joins, measures, row policies and limits, as a typed tree with operations, validators, a wire
  format and an op-stream. A table, column or join the model does not name does not exist for any query
  checked against it.
- **There is no second query language.** Queries are pipelines in an existing, closed transform algebra.
- **A pure provider lowers them.** The reducing part of a pipeline becomes one parameterised statement per
  dialect, with identifiers taken from the model and values always bound; the rest runs locally.
- **Policy is decided on the tree, before any statement exists**: column grants, row policies, cost limits
  and minimum group sizes, each a named refusal or a visible rewrite.
- **One write, and nothing else is writable.** A table the model declares append-only under a declared key takes
  one op: append these rows. It is checked against the model and the writer's grants before any statement
  exists, and lowers to one parameterised multi-row `INSERT`, a statement of its own type that no read path
  accepts. There is no update, no delete, no upsert and no transaction held across statements
  ([`DECISIONS.md`](DECISIONS.md) D34).
- **A named value resolves to its stored spelling.** A column its table declares for lookup may be asked which
  stored values a search text matches (exact, by prefix or as contained, the text read literally). The lookup is
  an ordinary pipeline the policy admits, under a row-level grant and the table's row policies, bounded, answered
  only from a statement that carries all of it, and its answer says when the bound cut the list short
  ([`DECISIONS.md`](DECISIONS.md) D37).
- **No answer is read across rows the row ceiling cut.** A statement never returns more than one row past the
  declared `MaxRows`; when steps are left to run locally over it, that extra row says the rows were cut. A step
  that reads across rows (a sort, a window, a distinct left local, a pivot, a grouping, a join, a set operation) is then
  refused by name, never answered over the rows kept ([`DECISIONS.md`](DECISIONS.md) D36).
- **What passed over a connection is recorded** as its own op-stream, so a published figure can name the
  statement, the schema and the moment it came from.

No package here opens a connection: the host supplies the executor.

## Status

Pre-release, on the `0.x` line. 0.1.0, 0.2.0, 0.3.0, 0.4.0, 0.5.0, 0.6.0, 0.6.1, 0.7.0, 0.8.0, 0.9.0, 0.10.0, 0.10.1, 0.10.2 and 0.11.0 of the six core packages (`Fuaran.DB`, `Fuaran.DB.Provider`,
`Fuaran.DB.Dialect.SqlServer`, `Fuaran.DB.Dialect.PostgreSql`, `Fuaran.DB.Conformance` and
`Fuaran.DB.Session`) are tagged and on nuget.org, pushed from their `v*` tags by
[`publish-packages.yml`](.github/workflows/publish-packages.yml) (`Fuaran.DB.Dialect.DuckDb` joined as the seventh package in `0.8.0`); the standing version is the one
[`STABILITY.md`](STABILITY.md) heads, marked DRAFT while it is an untagged draft slot. Every dependency restores from nuget.org, at `Fuaran.Core.*` 0.49.2 and
`Fuaran.Compute.*` 0.55.1 (whose mathematics restores at 0.57.1).

`Fuaran.DB` holds the dataset model: its node kinds and op vocabulary, the model rules, the
check of a pipeline against a model (which follows each join key through renames, joins and the groupings that
keep it to the model column it came from, and matches the declared relation on model columns, after holding every
expression to a depth of 64 levels and 1024 nodes, as every entry that walks one does: the pipeline check, template
registration, admission, the model rules and the wire decode), seeding and drift
against a reported schema, a canonical wire codec with its conformance corpus in [`wire-fixtures/`](wire-fixtures/), and an AI-tools surface. It also holds the
policy: for a subject the host supplies, column grants, row policies, cost limits and a minimum group size
(which drops a group for too few contributors to a classified aggregate input, never for none) decide on the
tree whether a pipeline is admitted, refusing by name or rewriting visibly. A grant reads a
classification in aggregate only, as a key (a grouping or join key whose value and grain never reach the
result, and whose presence alone a filter or a condition may test), or row by row. For a peer that
holds no credential, the model projects per subject to the part its grants may read, with no physical
identifier, row policy, limit, key or append-only mark, and the same bytes whatever the model holds outside it; the peer pins the
projection by hash, checks a fresh one for drift, and checks a pipeline against it before sending, and what
the projection admits the owner's column authorisation admits too. A source may declare
a fingerprint a host polls to learn that it moved without reading it, each method disclosing whether it is
exact or heuristic and what it can miss; the provider writes each dialect's probe for it.
The one write is checked here too (`Append.admit`): the table must be marked append-only and keyed, the append must
name each of its columns once, each cell must fit its column and no key cell may be null, and the writer must hold
a write grant for every column's classification; a refusal is named by a `DB-WRITE-*` code and refuses the whole
append.
The value lookup is built here too (`ValueLookup.build`, `authorise`, `admit`, `placed`, `answer`): a table's
`lookup` declaration names a text column and a bound; the lookup is a filter, a grouping on the column, a sort and
a `Limit` one past the bound, and is refused by a `DB-LOOKUP-*` code where the column is not declared, the subject
does not read it row by row, or the statement would leave any step of it to run locally over capped rows. A
projection carries a declaration only for a subject reading its column row by row.
`Fuaran.DB.Provider` lowers an admitted pipeline and an admitted append, and nothing else: the dialect seam, the fold split that
lowers the longest reducing prefix to one parameterised statement and runs the rest locally, the write's lowering to
one `INSERT` with every value a parameter (`Write.lower`), the named
refusals that set where the split falls, and the placement laws a dialect is certified against.
A host reads a statement's rows through `FoldSplit.answer` (`Statement.toTable` refuses a cut result, so no reader
hands one back). When nothing is left after the split, or the statement returned no more than the admitted `MaxRows`,
the answer is the reference's. When it returned one row more, the rows were cut, and the caller sees one of two
things: an answer read from the first `MaxRows` rows (`Answer.TrimmedAt`), given only when every step left works row
by row up to a closing limit those rows fill; or `Unanswered.RowCapReached` (`DB-ROW-CAP-REACHED`), naming the cap and
the first step that reads across rows, or the closing limit the rows kept could not fill. `FoldSplit.acrossRows` names
that step before anything runs. The two remedies: raise the declared row limit, or reduce the rows before that step
with steps that lower (a filter, a grouping, a distinct, a page), so the statement carries them
([`DECISIONS.md`](DECISIONS.md) D36). A session records the cap with the statement and the refusal by its code, and
a verification bundle states a trim.
A window lowers where the engine's answer equals the reference's ([`DECISIONS.md`](DECISIONS.md) D39): a rank
always, and a row number, a lag or lead, or a running or rolling total, maximum or minimum only when a declared key
or a grouping's keys lie among its partition and order columns, so no two rows tie; and only where the dialect
computes the function as the reference does. Any other window is refused by function and reason
(`windowNotLowered`) and runs locally, as every window did before.
An exact quotient (`Quotient`, `Rounded`) lowers where the dialect divides the operands as integers and rounds the
exact quotient once, at the scale and under the mode the pipeline names ([`DECISIONS.md`](DECISIONS.md) D41):
every mode on DuckDB at up to ten places and on PostgreSQL at every scale the reference admits. SQL Server refuses
each by name, and the quotient runs locally there, as every quotient did before.
A distinct lowers as a grouping on every column, with no aggregate, where each column is one the engine compares as
the reference's token does ([`DECISIONS.md`](DECISIONS.md) D45): never a float, on any dialect, and on SQL Server
never a string, which it compares under the column's collation. A distinct refused names the column and the reason
(`distinctNotLowered`) and runs locally, as every distinct did before.
A 64-bit integer column (`int64`) is declared, read and written on every dialect ([`DECISIONS.md`](DECISIONS.md) D46):
the engine's `BIGINT` / `bigint` reads as one, whole. Reads, null tests, sort, page and grouping keys, a distinct, a
declared join on two `int64` keys, `Min`, `Max`, `Count` and `CountDistinct` lower. Arithmetic, `Sum`, `Mean`, a
comparison with a float and a window reading one stay local, each by name (`int64NotLowered`, or the dialect's
refusal), and so, until the reference's planner counts them total, do a comparison over one and a cast to one. An int
key never joins an `int64` key: the reference matches no row across the two types.
An int `Sum` lowers, and an engine totals it in 64 bits; the reference refuses a total past 32 bits at the grouping,
and a dialect refuses it where a cell of it is read ([`DECISIONS.md`](DECISIONS.md) D47). So a step after it that
could keep such a sum from the result (a filter, a page, a join that drops rows, a projection or a second grouping
that leaves it out) runs locally (`intSumPending`), and a read that carries one asks for every group's row or
refuses the cut (`RowCapReached`, naming the sum). An int sum as the last step keeps its statement as it was.
A table outside the engine's default schema is read by stating it: the host that builds the dialect states each
such table's schema and name, and the provider names it in two parts wherever a statement names a table, each quoted
by the dialect (`SchemaTables.state`, [`STABILITY.md`](STABILITY.md) 0.6.1). Nothing infers a schema by splitting a
physical identifier on a dot.
`Fuaran.DB.Dialect.SqlServer` is the first dialect, T-SQL, its refusals and pinned differences named in
[its README](src/Fuaran.DB.Dialect.SqlServer/README.md). `Fuaran.DB.Dialect.PostgreSql` is the second,
written to find what the first left in the provider; it reads every string under the `C` collation through
the seam that moved for it, and [its README](src/Fuaran.DB.Dialect.PostgreSql/README.md) names its refusals and pins; its engine runs are recorded
in [`DECISIONS.md`](DECISIONS.md), and the suite arms that leg when `FUARAN_DB_POSTGRESQL` holds a connection
string. `Fuaran.DB.Dialect.DuckDb` is the third dialect, targeting in-process analytical DuckDB over local
tables, CSV files, and Parquet files with zero server infrastructure and zero driver dependency in the
library package ([its README](src/Fuaran.DB.Dialect.DuckDb/README.md)); the suite runs its full conformance
leg in-process on every test run. `Fuaran.DB.Conformance` is the kit a
dialect is certified with: a seed, stated fixtures with the reference's answers (emitted to [`conformance/`](conformance/)),
and a runner over the host's executor, with
write fixtures that append through the host and read back through the dialect (`conformance/appends/`).
`Fuaran.DB.Session` is the connection record. It holds what passed over a connection as a hash-chained
op-stream: the schema each source reported, each pipeline with the grouped operands its joins name and its
policy verdict, the fingerprint guarding
each statement, the statement by hash with its parameter types, the row count, a result digest and the
outcome. It records values only under a classification the model marks recordable, and records each
refusal to record as an op. A captured session replays without a database, and a session exports as the
in-toto statement a witness signs, with the signer passed in.
[`DECISIONS.md`](DECISIONS.md) records the decisions taken so far, and [`STABILITY.md`](STABILITY.md) what
is a contract.

## Building

Requires the .NET SDK pinned in [`global.json`](global.json).

```powershell
./run.ps1      # restore tools, format, build, test
./verify.ps1   # the gate
./gates/check-publication-boundary.ps1 -History   # the publication sweep, every commit included
```

The suite runs the conformance kit, the staged shapes and a table in a second schema against a real SQL Server
only when `FUARAN_DB_SQLSERVER` holds a connection string to one it may create and drop a database on, and against a
real PostgreSQL only when `FUARAN_DB_POSTGRESQL` does; without one, that leg reports Pending. CI sets both, against
SQL Server and PostgreSQL service containers.

Three warehouse legs run the kit, the capped fixtures and the write fixtures through the shipped dialect values,
unchanged ([`DECISIONS.md`](DECISIONS.md) D38): the SQL Server dialect against Azure Synapse (`FUARAN_DB_SYNAPSE`) and
a Microsoft Fabric warehouse (`FUARAN_DB_FABRIC`), and the PostgreSQL dialect against Amazon Redshift
(`FUARAN_DB_REDSHIFT`). Each reports Pending without its variable, and CI sets none of them. **None has been run:
no dialect is certified against a warehouse.**

## Licence

Apache-2.0. See [`LICENSE`](LICENSE) and [`NOTICE`](NOTICE).
