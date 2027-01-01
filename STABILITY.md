# Fuaran.DB — API stability

**Status:** pre-release, on the `0.x` line. The package version is single-sourced from `<Version>` in
`Directory.Build.props` (which `pack.ps1` reads). 0.1.0, 0.2.0, 0.3.0, 0.4.0, 0.5.0, 0.6.0, 0.6.1, 0.7.0, 0.8.0, 0.9.0, 0.10.0, 0.10.1, 0.10.2 and 0.11.0 are tagged and published on nuget.org, so each
names one contract and is never repacked. A version headed DRAFT below, when there is one, is untagged and pinned by
no public consumer: it is a **draft slot**, which an additive change rides and a change of a higher class
advances.

## Versioning policy

Semantic versioning from `1.0.0`. Through the `0.x` line a breaking change advances the minor and an
additive one rides the standing draft. A version that has been tagged, or that a consumer pins from a
public feed, names one contract and is never repacked: a change after that point is a new version.

## What is a contract

- **The public F# surface of `Fuaran.DB`**: the node kinds and their specs, `ModelState`, `ModelOp`,
  `ModelRejection`, `PipelineRefusal`, `WireError`, `TableDrift`, the reported-schema records, the
  policy's `GrantLevel`, `Grant`, `Subject`, `ColumnRef`, `PolicySite`, `CostLimits`, `PolicyRefusal`,
  `PolicyRule` and `Admitted`, the projection's `ProjectedModel`, `ProjectionRefusal`, `ProjectionChange`
  and `ProjectionDrift`, the fingerprint's `FingerprintMethod`, `FingerprintKind`,
  `FingerprintDisclosure`, `TableReading`, `FileReading`, `FingerprintReading` and `FingerprintVerdict`,
  the write's `KeySpec`, `AppendOnlySpec`, `Writer`, `AppendRequest`, `AppendRefusal` and `AppendAdmitted`,
  and the functions of `ModelNode`, `LimitSpec`, `Model`, `ModelOps`, `Reads`, `ModelRules`,
  `PipelineCheck`, `Policy`, `ModelProjection` (with `ModelProjection.Laws` and its `Case`), `Fingerprint`,
  `Drift`, `ModelWire`, `AiTools` and `Append`.
- **The public F# surface of `Fuaran.DB.Provider`**: `Construct`, `Scalar`, `Output`, `Pick`,
  `Relation`, `Parameter`, `Statement`, `Dialect`, `Refusal`, `Bindings`, `SplitReport`, `Lowered`,
  `PlacementCase`, `TableProbe`, `Probe`, `ProbeRefusal`, `SchemaTable`, `SchemaQuoting`, `ValueTypeMap`,
  `UnnarrowedRefusals`, the write's
  `AppendForm`, `WriteStatement` and `WriteRefusal`, the read's `Answer`, `Unanswered`, `RowCapReached` and
  `PlacementLaws.CutVerdict`, and the functions of
  `Relation`, `Statement`, `Render`, `Refusal`, `Bindings`, `FoldSplit`, `PlacementLaws`, `Probe`, `SchemaTables`, `ParameterTypes`,
  `Narrowing`, `Write`, `WriteRefusal` and `RowCapReached`. Every package in the repository is cut at the one version.
- **The public F# surface of `Fuaran.DB.Session`**: `ResultDigest`, `SessionHeader`, `StatementRecord`,
  `WithheldPart`, `OperandRecord`, `SessionOp`, `SchemaEntry`, `Guard`, `Verdict`, `Split`, `Recorded`, `Outcome`,
  `RequestRecord`, `SessionState`, `SessionRejection`, `StatementIdentity`, `SessionReadFault`, `Execute`,
  `RunFailure`, `QueryBudgetKey`, `QueryBudgetRefusal`, `IQueryBudgetLedger`, `RequestRefusal`, `Session`, `Account`,
  `ReplayVerdict`, `Signer`, `SignedSession`, `BundleReplayVerdict`, `BundleSourceFingerprint`,
  `BundleSplitExplanation`, `BundleSignature`, `SignatureVerifier`, `VerificationBundle`, `SnapshotExecute`,
  `ReplayInputs`, `BundleVerificationReport`, and the functions of `SessionOps`, `SessionHash`, `Recording`,
  `SessionWire`, `Session`, `Export`, `StreamLaws` and `ReplayVerifier`.
- **The public F# surface of `Fuaran.DB.Dialect.SqlServer`** (the `SqlServer` module), **of
  `Fuaran.DB.Dialect.PostgreSql`** (the `PostgreSql` module), **of
  `Fuaran.DB.Dialect.DuckDb`** (the `DuckDb` module) **and of
  `Fuaran.DB.Conformance`** (`Pin`, `Fixture`, `HostFailure`, `Host`, `Verdict`, `FixtureReport`,
  `Report`, `ReferenceDialect.Wrong`, the write's `AppendFixture`, `WriteHost`, `AppendVerdict` and `AppendReport`, and the
  functions of `Fixtures`, `Kit`, `ReferenceDialect` and `AppendFixtures`). `Pin` and `Verdict` are closed unions, closed on
  purpose, as above.
- **The closed unions are closed on purpose.** A case added to `NodeKind`, `ModelOp`,
  `ModelRejection`, `PipelineRefusal`, `WireError`, `TableDrift`, `GrantLevel`, `PolicySite`,
  `PolicyRefusal`, `TemplateRegistrationError`, `PolicyRule`, `ProjectionRefusal`, `ProjectionChange`, `FingerprintMethod`, `FingerprintKind`, `FingerprintReading`,
  `FingerprintVerdict`, `ResultDigest`, `WithheldPart`, `SessionOp`, `Verdict`, `Recorded`, `Outcome`,
  `SessionRejection`, `SessionReadFault`, `RunFailure`, `ReplayVerdict`, `BundleReplayVerdict`, `Construct`, `Scalar`, `Relation`, `Pick`, `Refusal`, `Probe`, `ProbeRefusal`, `AppendRefusal`, `WriteRefusal`, `AppendVerdict`, `Unanswered` or `PlacementLaws.CutVerdict` breaks every exhaustive match a consumer has written, so it is a breaking change,
  never an additive one, whatever it looks like. A function added to the `Dialect` record breaks every
  dialect, for the same reason.
- **A field added to a record** breaks every full-literal construction of it, and is breaking too.
- **The wire format, version 1** (`ModelWire.Version`): the envelope, the `$type` tags, the field
  names, and canonical rendering. The corpus in `wire-fixtures/` is its executable statement; a change
  that moves a vector's bytes is a new wire version.
- **The codes**: every `DB-*` rule code in `ModelRules.codes`, every policy refusal code in
  `Policy.codes`, every `DB-WIRE-*` code from `ModelWire.code`, every `DB-PROBE-*` code from `Probe.code`,
  `DB-PROJECTION-WITHHELD` from `ModelProjection.code`, every `DB-SESSION-*` code from `SessionOps.code`, `SessionWire.faultCode` and a recorded `Failed` op,
  every `DB-WRITE-*` code from `Append.code`, `WriteRefusal.code` and `WriteFailure.code`, `DB-ROW-CAP-REACHED` from `RowCapReached.code`,
  and the AI surface's tool names and op kinds. A host matches on these; renaming one
  is breaking.
- **What the check admits.** Making `PipelineCheck.check` or the model rules refuse something they
  admitted is breaking for a consumer whose pipelines passed; admitting something they refused is a
  change to the security posture and is recorded as a decision before it ships. The same holds for
  `Policy.admit`, and for each rewrite it applies: dropping a rewrite, or admitting a pipeline it
  refused, is a change to the posture and needs a decision first.
- **Only an admitted pipeline lowers.** `FoldSplit.lower` and `FoldSplit.explain` take the policy's
  `Admitted`, which `Policy.admit` alone constructs. Adding a public entry point that lowers a pipeline
  the policy has not admitted is a change to the posture, never an addition.
- **What is writable, and only an admitted append lowers.** One write exists: an append to a table the model
  marks append-only under a key (DECISIONS.md D34). `Write.lower` takes the check's `AppendAdmitted`, which
  `Append.admit` alone constructs, and gives a `WriteStatement`, a type apart from a read's `Statement`. Adding
  a second write, admitting an append the check refused, or a public entry point that lowers an append the
  check has not admitted, is a change to the posture and needs a decision first.
- **What is created, and what a conflict is.** `Write.create` creates only a table `Append.table` answers, with
  the declared key as its primary key (DECISIONS.md D40); creating anything else, or altering or dropping a table,
  needs a decision first. Each dialect's `KeyConflictCodes` is a contract: a host relies on a key violation
  reading as `WriteFailure.Conflict` and on nothing else doing so.
- **What a fingerprint discloses.** A method's kind and its disclosed misses are a contract a host trusts
  a schedule to: calling a method exact that was heuristic, or dropping a disclosed miss, is a change to the
  posture and needs a decision first. Adding a disclosed miss or over-report is a correction and rides.
- **What the record holds, and the session wire.** The recording rule (DECISIONS.md D9.2 to D9.4) is part
  of the security posture: recording a value the rule withholds, or a plain digest where it commits one, is
  a change to the posture and needs a decision first. The session wire (op tags, member names, canonical
  rendering, SHA-256 chain) is stated by `wire-fixtures/session/`, and moving a vector's bytes is a new wire
  version. The statement hash's pre-image is a contract: changing it changes every recorded hash.
- **What a projection carries, and what it admits.** What `ModelProjection.project` keeps and drops
  (DECISIONS.md D10.1 to D10.3) is part of the security posture: carrying anything more is a change to the
  posture and needs a decision first, and so is making `ModelProjection.admits` admit a pipeline it
  refused. The projection wire (`ModelProjection.Version`, the `modelProjection` envelope and its grant
  tags) is stated by `wire-fixtures/projections/`; moving a vector's bytes is a new wire version, and it
  moves every pinned projection's hash.
- **What lowers, and the text it lowers to.** The declared subset (DECISIONS.md D4.4) and the shape of
  the statement's form are a contract: lowering less moves work from the database to the host, and
  lowering more is a claim of parity the placement laws must hold and a decision records first. A change
  to the text a form renders to is classed with the form's own changes.

## Versions

### 0.11.0

Opened ahead of tagged `v0.10.2`, for the `Fuaran.Core` 0.49.2 and `Fuaran.Compute` 0.55.1 lines (Phase 139, DECISIONS.md
D50). A host that keeps one version of each package family needs this release to take those lines. Tagged `v0.11.0` and
published on nuget.org.

- **Dependency — built on `Fuaran.Core.*` 0.49.2 and `Fuaran.Compute.*` 0.55.1.** They move from 0.48.0 and 0.54.0. The
  mathematics `Fuaran.Compute.DataFrame` 0.55.1 depends on (`Fuaran.Compute.Distributions`, `.Regression` and what they
  bring in) now restores at 0.57.1. **What a consumer raises:** its own `Fuaran.Core.*` pins to 0.49.2, its `Fuaran.Compute.*`
  pins to 0.55.1, and a pin on any of the mathematics ids to 0.57.1; a pin below one of them is a downgrade the restore
  reports (NU1605). One that pins none of them does nothing for the restore.
- **Breaking — the compute core's closed unions gain cases, and this surface carries both.** `Transform` gains `Lttb` and
  `EnvelopeBin`, and `EvalError` gains `DownsampleError`. An exhaustive match over either gains an arm.
- **Breaking — `PipelineRefusal` gains `StepNotAdmitted of step: int * kind: string`**, code `FDB-PIPE-STEP-NOT-ADMITTED`,
  as its last case. An exhaustive match over it gains an arm. No other public member of the seven packages moves, and no
  member is removed.
- **How the two steps are answered.** Neither is admitted. A pipeline carrying an `lttb` or an `envelopeBin` step is refused
  by the step's name and place before any of its columns is read, whoever asks; one inside a grouped operand is refused by
  the operand's name as well. `PipelineCheck` answers `PipelineRefusal.StepNotAdmitted`; the policy, a projected model and a
  session's request answer it under `DB-PIPELINE`; and a template carrying one does not register. No statement is written
  for either, and no lineage is stated. A host that wants one runs it over the rows a read answers.
- **How the new error is answered.** `Session.evalErrorCode` answers `EvalError.DownsampleError` as
  `DB-SESSION-EVAL-DOWNSAMPLEERROR`.
- **Behavioural — `Round` reads the fraction exactly.** The evaluator now compares a float's exact fraction with one half,
  so `0.49999999999999994` rounds to 0, where it rounded to 1, and an odd whole number between 2^52 and 2^53 rounds to
  itself, where it rounded to the next one. `PostgreSql.dialect` and `DuckDb.dialect` spell the same rule. A statement that
  rounds has new text on both, so a host that pins statement text re-pins it. SQL Server's text does not move.
- **Corpus.** Conformance fixtures under `conformance/` are re-emitted at kit `0.11.0`; only the `kit` stamp moves. The wire
  corpus under `wire-fixtures/` does not move.

### 0.10.2

Opened ahead of tagged `v0.10.1`, for a narrowed scan that costs in proportion to its rows on SQL Server (Phase 121,
DECISIONS.md D49). No public member is removed, no wire moves, and no read is answered differently. Tagged `v0.10.2` and published on nuget.org.

- **Behavioural — `SqlServer.dialect` no longer narrows a grouped operand's scan (DECISIONS.md D49).** Where a
  statement is a chain of common table expressions, the scan of a grouped operand was narrowed by the keys of the
  relation it joins, `WHERE EXISTS (SELECT 1 FROM <left> WHERE …)` before its grouping (D28). On SQL Server that scan is
  now read as written: the statement drops one common table expression per grouped operand, and its text, so its cached
  plan, differs from `0.10.1`'s. A host that pins statement text on SQL Server re-pins it. The PostgreSQL, DuckDB and
  reference dialects render the text they rendered.
- **Additive — `Fuaran.DB.Provider` gains `UnnarrowedRefusals` and the `Narrowing` module (`narrows`, `withheld`)**,
  following the D25 `SchemaQuoting` pattern on `Dialect.Refuses`, with no new field on `Dialect`. A host dialect may
  withhold the narrowing with `Narrowing.withheld`; its refusals are unchanged. The surface guard reports the six other
  packed packages here unchanged against `v0.10.1`.
- **Corpus.** Conformance fixtures under `conformance/` are re-emitted at kit `0.10.2`: the `kit` stamp moves, and
  `operand-left-filtered` is added, a filtered left join to a grouped operand, so the narrowed and the unnarrowed
  reads are held to the same rows.

### 0.10.1

Opened ahead of tagged `v0.10.0`, for the cut law held to what DECISIONS.md D36.3 says, and for the
`Fuaran.Compute` 0.54.0 line (DECISIONS.md D48). No public member is added or removed, no wire moves, and no read is
answered differently. Tagged `v0.10.1` and published on nuget.org.

- **Dependency — built on `Fuaran.Core.*` 0.48.0 and `Fuaran.Compute.*` 0.54.0 (Phase 120, DECISIONS.md D48).**
  `Fuaran.Compute.DataFrame` and `Fuaran.Compute.PipelineQuery` move from 0.53.0; Core does not move. Neither moves a
  public surface, and the surface guard reports each of the seven packages here unchanged against `v0.10.0`. The
  mathematics `DataFrame` 0.54.0 depends on (`Fuaran.Compute.Distributions`, `.Regression`, `.Elementary`, `.Solvers`,
  `.LinearAlgebra`) now restores at 0.55.0, from a repository of its own. A consumer that pins `Fuaran.Compute.*` itself
  raises that pin to 0.54.0 (a pin below it is a downgrade the restore reports, NU1605), and one that pins any of the
  five mathematics ids raises it to 0.55.0. One that pins neither does nothing.

- **Behavioural — `PlacementLaws.cutVerdict`, and so `PlacementLaws.cutLaws`, accept a trim that missed a row the
  reference refuses (DECISIONS.md D36.3, D36.4).** The trim is held to the rows the reference does not refuse: as many as
  the closing limit asks, each one such a row. Before, every such trim was `Broken`, so `cutLaws` went red on a seed
  that drew one. An answer claimed whole where the reference refuses, and a trim over an int sum past 32 bits,
  are still `Broken`. So is a trim that types a derived column otherwise than the whole read does, which `cutLaws`
  still reports on a seed that draws one.
- **Corpus.** Conformance fixtures under `conformance/` are re-emitted at kit `0.10.1`; only the `kit` stamp moves.

### 0.10.0

Draft slot opened ahead of tagged `v0.9.0`, for an int sum past 32 bits refused whatever step follows it (Phase 111,
DECISIONS.md D47). Tagged `v0.10.0` and published on nuget.org.

- **Breaking — `Refusal` gains `IntSumPending of step: int * column: string * grouping: int`, last, tag
  `intSumPending` (Phase 111, DECISIONS.md D47).** A step the provider keeps local because it could keep a row of
  an int sum from the result names itself, the sum and the sum's grouping. The remedy is `EvaluateInMemory`.
- **Breaking — `RowCapReached` gains `Sum: PendingSum option`, last (Phase 111, DECISIONS.md D47).** A record a
  consumer builds sets it; it is `Some` when the cut statement carries an int sum.
- **Breaking — `Statement` and `StatementRecord` gain `PendingSum: PendingSum option`, last; `PendingSum` is new, a
  record of the sum's `Column` and its grouping's `Step` (Phase 111, DECISIONS.md D47).** A consumer that builds
  either record sets it.
- **Breaking — `FoldSplit.answerWith` takes the statement's `PendingSum` after the row cap (Phase 111,
  DECISIONS.md D47).** `FoldSplit.answer` passes the statement's own.
- **Behavioural — these steps after an int sum now run in process (Phase 111, DECISIONS.md D47).** A filter, on the
  sum or on another column; a sort, so a page; a projection that leaves the sum out; a derive that reads or replaces
  it; a second grouping that leaves it out of its keys (a `Min`, `Max`, `Sum`, `Mean` or `Count` over the sums, a
  keyless count); an inner, semi or anti join to a table; and a join of any kind to a grouped operand that carries an
  int sum. Each answered where the reference refuses, `sum overflowed int32: <total>`, and each now refuses as the
  reference does or answers as it does. Every step after it runs in process too. A query whose int sum is its last
  step, or is followed only by a projection keeping it, a derive of another column, a grouping keyed on it, a
  distinct, a window or a left join to a table, lowers as before, its statement text byte for byte. Decimal and float
  sums are unchanged.
- **Behavioural — these capped reads now refuse (Phase 111, DECISIONS.md D47).** A read whose statement carries an
  int sum and returns more groups than its `MaxRows` is `RowCapReached`, naming the sum, whatever runs after the
  split: before, a sole literal limit after it asked the engine for that limit's rows alone and was answered, and a
  derive or projection before the limit was answered as a trim. A read whose groups fit under the ceiling is
  answered, as before. `FoldSplit.acrossRows` names the sum's grouping for such a statement.
- **Behavioural — the reference dialect's interpreter totals an int sum as an engine does (Phase 111,
  DECISIONS.md D47).** `ReferenceDialect.execute` carries an int sum past 32 bits through the statement as a 64-bit
  total and refuses it only where a result cell is read, in the words every `decodeCell` uses.
- **Behavioural — two refusals of an int sum past 32 bits are the same refusal (Phase 111, DECISIONS.md D47).** New
  `PlacementLaws.sameRefusal` holds them so, whichever group each evaluator met first; `Kit.agrees`, the capped
  fixtures and `PlacementLaws.cutVerdict` use it. `cutVerdict` also takes a trim's reading when nothing was cut and
  no sort orders the rows the local suffix's closing limit reads: none before it in the suffix, and no lowered page in
  the statement (D36.4). Before, it took that reading only for the boundary at that limit; that reading now also
  requires no lowered page under it, so a read whose limit follows a lowered page must answer the reference's rows
  (as a bag).
- **Additive — `PlacementLaws.intSumLaws` (Phase 111, DECISIONS.md D47).** The int sum laws, capped and not, for any
  dialect and executor.
- **Wire — additive (Phase 111).** The session record's statement gains the member `pendingSum`, `{"column","step"}`,
  written only when present. Every existing vector keeps its bytes; an older reader refuses a record that carries
  one.
- **Corpus (Phase 111).** The kit gains the tables `tallies`, `swings`, `spans` and `bands`, the relation
  `j:tally-band`, `Fixtures.intSums`, forty fixtures (`intsum-*`, twenty and their controls), and the capped reads
  `capped-intsum-*`. A host seeds the four tables. `conformance/` is re-emitted with them, and every other file moves
  only in its kit stamp.

### 0.9.0

Draft slot opened ahead of tagged `v0.8.0`, for the expression bounds at admission (Phase 98, DECISIONS.md D35) and
for the one write: an append to a table the model declares append-only under a key (Phase 100, DECISIONS.md D34),
and for the value lookup a table declares per column (Phase 39, DECISIONS.md D37), and for a statement whose rows
the row ceiling cut (Phase 103, DECISIONS.md D36), and for an append-only table's creation, the typed key conflict
and the stream reads (Phase 101, DECISIONS.md D40), and for a window lowered where its order is shown total (Phase
104, DECISIONS.md D39), and for an exact quotient lowered where the engine rounds it once (Phase 105, DECISIONS.md
D41), and for every public entry that walks an expression held to the expression bounds first (Phase 108,
DECISIONS.md D43), and for an instant's day and a calendar truncation lowered (Phase 99, DECISIONS.md D42), and for the bind, the recorder, the session codec and the model encoder held to the same bounds (Phase 110, DECISIONS.md D44). Tagged `v0.9.0` and published on nuget.org.

The slot also carries a distinct lowered as a grouping on every column (Phase 107, DECISIONS.md D45):

- **Breaking — `Construct` gains `Distinct of ColumnType`, last (Phase 107, DECISIONS.md D45).** A case added to a
  closed union breaks every exhaustive match a consumer has written: a dialect written outside this repository must
  decide it in `Refuses` (whether its engine compares a column of that type as the reference's token does) and in
  its renderer, which never reaches it, since a distinct renders as a grouping. The three shipped dialects decide it:
  SQL Server refuses a string column, PostgreSQL and DuckDB admit every type asked.
- **Breaking — `Refusal` gains `DistinctNotLowered of step: int * column: string * reason: string`, last, tag
  `distinctNotLowered` (Phase 107, DECISIONS.md D45).** A distinct the provider does not lower names the first
  column it would compare by another equality and says why; it replaces `VerbNotLowered(step, "distinct")`, which a
  distinct no longer answers.
- **Behavioural — a distinct lowers (Phase 107, DECISIONS.md D45).** Where no column is a float, and on SQL Server
  none is a string, `Distinct` lowers as `GROUP BY` every column with no aggregate, at any position the grouping
  lowers at, and a sort and a limit after it lower as the page over it. A read above its row ceiling that ends in
  such a distinct and a limit is answered where it was refused (`RowCapReached`). `PlacementLaws.laws` gains the
  distinct law and its sample adequacy.
- **Corpus (Phase 107).** The kit gains `Fixtures.distincts`, twelve fixtures (`distinct-*`), and the capped read
  `capped-distinct-local`; `conformance/` is re-emitted with them. `capped-distinct` keeps its id and pipeline and
  now agrees.

The slot also carries the 64-bit integer column (Phase 109, DECISIONS.md D46):

- **Breaking — `Fuaran.Core` moves to `0.48.0` and `Fuaran.Compute` to `0.53.0`, whose `ColumnType` gains
  `Int64Type` and whose `Cell` gains `Int64` (Phase 109, DECISIONS.md D46).** A case added to a closed union is
  breaking by the rule, though it arrives through the dependency: every exhaustive match a consumer writes over
  `ColumnType` or `Cell` decides the new case, and a dialect written outside this repository must decide it in
  `mapType`, `columnType`, `parameterValue`, `decodeCell`, `refuses` and `render`.
- **Breaking — `Refusal` gains `Int64NotLowered of step: int * form: string * reason: string`, last, tag
  `int64NotLowered` (Phase 109, DECISIONS.md D46).** A node over a 64-bit integer the provider keeps local names
  its form (an operator, a function or an aggregate) and why. The remedy is `EvaluateInMemory`.
- **Behavioural — a 64-bit integer reads and lowers where it is shown to agree (Phase 109, DECISIONS.md D46).**
  Each dialect maps its 64-bit integer (`BIGINT`, `bigint`) to `Int64Type` and back. A column an engine reports
  as one now reads as an `int64` where it read as no column, so a model seeded from it gains the column. Reads,
  null tests, sort, page and grouping keys, a distinct, a declared join on two `int64` keys, `Min`, `Max`, `Count`
  and `CountDistinct` lower; a count is an int, as before. Arithmetic, `Sum`, `Mean`, a comparison with a float,
  functions and, on each engine dialect, a window reading one stay local, each by name. Nothing a consumer reads
  today changes type.
- **Wire — additive (Phase 109).** The session record gains the cell tag `int64`, its digits as canonical text,
  and the model wire the column type `int64`. A record or a model that holds neither reads and writes the same
  bytes. New vectors: `ops/13-add.json`, `session/streams/int64.jsonl` and two session rejects.
- **Corpus (Phase 109).** The kit gains the tables `wide` and `anchors` and `Fixtures.int64s`, twenty-one fixtures
  (`int64-*`). The write kit gains `ticks`, keyed by an `int64`, and two fixtures. `conformance/` is re-emitted
  with them.

- **Breaking — `Fuaran.Compute` moves to `0.52.0`, whose `ScalarFn` gains `DateTrunc` (Phase 99, DECISIONS.md
  D42).** A case added to a closed union is breaking by the rule, though it arrives through the dependency: every
  exhaustive match a consumer writes over `ScalarFn` decides the new case, and a dialect written outside this
  repository must decide it in `refuses` and `render`. No type of this repository changes shape.
- **Behavioural — an instant's day and a calendar truncation lower (Phase 99, DECISIONS.md D42).**
  `Cast(DateType, x)` over a timestamp, and `DateTrunc` to a year, a quarter, a month or a day, lower on DuckDB,
  PostgreSQL and SQL Server, where the provider excluded the cast and the reference refused it before. A week
  truncation, and a unit that is not one of the five literals, run locally. `Policy.deriveUses` classes
  `DateTrunc` with `DatePart`.
- **Corpus (Phase 99).** The kit gains the `calendar` table and ten fixtures (`cast-instant-*`, `date-trunc-*`);
  `conformance/` is re-emitted with them.

- **Breaking — `PolicyRefusal` gains `ExpressionTooLarge of site: ExprSite * bound: ExprBound`, and `Policy.codes` gains `"DB-EXPR-BOUND"` (Phase 98, DECISIONS.md D35).** Adding a case to the closed union `PolicyRefusal` breaks exhaustive matches written by consumers. `Policy.admit`, `Policy.admitWith`, `Policy.admitMode`, `Policy.admitWithMode`, `Policy.columns` and `TemplateRegistry.admit` now refuse, fail-closed and before any other walk reads it, every pipeline expression (a filter's predicate, a derive's expression, a definition's body, a fit's or a prediction's terms and offset, a clustering's features; a grouped operand's at the step that joins it) and every row-policy predicate nested more than 64 levels deep or reaching more than 1024 nodes, a shared sub-expression counted per path. They admitted such pipelines before; a pipeline within both ceilings is admitted exactly as before.
- **Breaking — `PipelineRefusal` and `TemplateRegistrationError` each gain `ExpressionTooLarge of step: int * bound: ExprBound`, last (Phase 108, DECISIONS.md D43).** Adding a case to a closed union breaks every exhaustive match a consumer has written; the surface guard classes both as breaking, and the change rides the `0.9.0` draft slot. `PipelineCheck.check` and `PipelineCheck.checkWith` now refuse, before they read any step, a pipeline carrying an expression nested more than 64 levels deep or reaching more than 1024 nodes (a shared sub-expression counted per path), a grouped operand's at the step that joins it: `FDB-PIPE-EXPR-BOUND`. `TemplateRegistry.register` and `registerWith` refuse the same before they call Compute, as `TemplateRegistrationError.ExpressionTooLarge`. Neither answered before: each walked such an expression whole, and a deep enough one ended the process. A request admission refused for size before is refused with the same case, site, ceiling and code (`DB-EXPR-BOUND`).
- **Additive — the model rules gain `DB-POLICY-EXPR-BOUND` (`ModelRules.PolicyExprBound`), listed in `ModelRules.codes` (Phase 108, DECISIONS.md D43).** One defect per row policy whose predicate is past the bounds, at the policy node and related to its table; the predicate is not read, so `DB-POLICY-COLUMN` is silent about it. A model whose predicates are within the bounds is checked exactly as before.
- **Breaking — the model wire decode refuses a row policy's predicate past the expression bounds, as `WireError.BadExpression` (`DB-WIRE-BAD-EXPRESSION`) at `<path>.predicate` (Phase 108, DECISIONS.md D43).** `ModelWire.decodeNodeJson`, `decodeStateJson`, `decodeOpJson`, `decodeNode`, `decodeState`, `decodeOp` and `streamWitness.Decode` hold the predicate's document to 196 JSON levels and 16384 values, and the decoded expression to 64 levels and 1024 nodes. They decoded such a predicate before, or ended the process on a deep `JVal`; a predicate within the bounds decodes exactly as before. The wire format and its vectors are unchanged.
- **Additive — `Fuaran.DB` gains `ExprBoundsException(bound, message)` (`Bound`), `ModelTreeBoundsException(levels)` (`Levels`), `ModelWire.maxTreeLevels`, `ExprBounds.require`, `checkAll`, `pastBoundsDetail`, `maxDocumentLevels`, `maxDocumentValues`, `withinDocument`, `expressionDocumentWithin` and `stepDocumentWithin`, and `Reads.pastBounds` and `Reads.require` (Phase 110, DECISIONS.md D44).** Two classes and the members that hold an expression, a pipeline or a document to the bounds; no existing signature changes. `FoldSplit.bind` keeps `Bindings -> Transform list -> Transform list`; the entries below keep theirs.
- **Breaking — `FoldSplit.bind` and `Recording.reads` raise `ExprBoundsException` for a pipeline or predicate past the expression bounds (Phase 110, DECISIONS.md D44).** The pipeline's input is held, before Compute's substitution reads it, to 64 levels and 1024 nodes per path; a pipeline admission has passed is within them, so only a pipeline built in code outside admission meets the exception. They ended the process on one nested far enough, or answered; a pipeline or predicate within the bounds is answered exactly as before.
- **Breaking — `ModelWire.encodeNodeJson`, `encodeStateJson`, `encodeOpJson`, `encodeNode`, `encodeState`, `encodeOp` and `streamWitness.Encode` raise `ExprBoundsException` for a row policy's predicate past the bounds, and `ModelTreeBoundsException` for a tree nested past `ModelWire.maxTreeLevels` (Phase 110, DECISIONS.md D44).** `SessionWire.encodeOpJson`, `encodeOp`, `write`, `streamWitness.Encode` and `ReplayVerifier.encode` and `encodeJson` raise `ExprBoundsException` for a predicate or a pipeline step past the bounds. Each ended the process on such an input before. The text written for one within the bounds is unchanged, byte for byte, and the `wire-fixtures/session/` vectors do not move.
- **Breaking — the decoders refuse a document past the bounds as `WireError.BadExpression` (`DB-WIRE-BAD-EXPRESSION`), and a model tree nested past `ModelWire.maxTreeLevels` as `WireError.WrongShape` (`DB-WIRE-WRONG-SHAPE`) (Phase 110, DECISIONS.md D44).** `SessionWire.decodeOpJson`, `decodeOp`, `read`, `streamWitness.Decode`, `ReplayVerifier.decodeJson`, `decode` and `decodeStatement` hold every predicate and every step of every pipeline they carry; `ModelWire.decodeNodeJson`, `decodeStateJson`, `decodeOpJson`, `decodeNode`, `decodeState`, `decodeOp` and `streamWitness.Decode` hold the tree. The tree decode accepted a deeper container before and left the reducer to refuse it as an illegal child; a stream written before this entry that records a refused request's expression past the bounds no longer reads. No `WireError` case is added.
- **Behavioural — `Recording.redactExpr`, `redact` and `redactRules` replace an expression past the bounds whole by one `withheld:N` slot, counted once (Phase 110, DECISIONS.md D44).** The record of a request refused for its size keeps its shape and drops the expression; an expression within the bounds is redacted as before. `Policy.describe` for `ExpressionTooLarge` reads "is reaching more than 1024 nodes" where it read "reaches more than 1024 nodes"; the code is unchanged.
- **Not changed, and said so.** The entries of `Reads` and the model readers hold no bound by contract, their callers do, and D44 names each caller-side check and the test that holds it. Compute's own walkers are not changed (fuaran-core#807): every call into one from these packages is made after the bound.
- **Additive — `Fuaran.DB` gains `ExprBound` (`Depth of ceiling | Nodes of ceiling`), `ExprSite` (`Step of int | RowPolicy of table * policy`), the `ExprBounds` module (`maxDepth`, `maxNodes`, `children`, `check`) and `Reads.exprsOf` (Phase 98, DECISIONS.md D35).** `ExprBound` and `ExprSite` are closed unions, closed on purpose: a case added to either is breaking.
- **Corpus.** Conformance fixtures under `conformance/` are re-emitted at kit `0.9.0`; only the `kit` stamp moves.
- **Breaking — `NodeKind` gains `Key of KeySpec` and `AppendOnly of AppendOnlySpec`, both leaves a `table` may hold
  (Phase 100, DECISIONS.md D34).** A case added to the closed union breaks every exhaustive match a consumer has
  written, and `Model.allowedChildren "table"` names the two new kinds. The wire gains the `key` (`name`, `columns`
  by id in key order) and `appendOnly` (`name`) node tags; every existing vector keeps its bytes.
- **Breaking — `Construct` gains `Append of rows: int * columns: int` (Phase 100, DECISIONS.md D34).** Every
  dialect's `refuses` and `render` decide it: SQL Server refuses more than 1000 rows or 2098 parameters,
  PostgreSQL more than 65535 parameters, DuckDB none.
- **Additive — the model rules gain `DB-KEY-EMPTY`, `DB-KEY-COLUMN`, `DB-KEY-REPEATED`,
  `DB-TABLE-DECLARES-TWICE` and `DB-APPEND-ONLY-UNKEYED`, and `Model` gains `keyOf` and `isAppendOnly`.** A
  model with neither node kind is checked as before.
- **Additive — `Fuaran.DB` gains the check of the one write:** `KeySpec`, `AppendOnlySpec`, `Writer`,
  `AppendRequest`, `AppendRefusal`, `AppendAdmitted` and the `Append` module (`admit`, `code`, `codes`,
  `describe`), with the `DB-WRITE-*` codes.
- **Additive — `Fuaran.DB.Provider` gains the write's lowering:** `AppendForm`, `WriteStatement`,
  `WriteRefusal` (`DB-WRITE-DIALECT-REFUSES`), `Write.lower` and `Render.append`.
- **Additive — `Fuaran.DB.Conformance` gains `ReferenceDialect.append` and the write fixtures** (`AppendFixture`,
  `WriteHost`, `AppendVerdict`, `AppendReport`, `AppendFixtures`), emitted to `conformance/appends/`.
- **Behavioural — the projection drops keys and append-only marks**, so a projection's bytes do not move for a
  model that adds them; the AI-tools `tables` tool names a table's key and mark only when declared.
- **Corpus (Phase 100).** `conformance/appends/` holds the write fixtures, and `wire-fixtures/` gains two op vectors
  and four reject vectors.
- **Breaking — `NodeKind` gains `Lookup of LookupSpec`, a leaf a `table` may hold (Phase 39, DECISIONS.md D37).**
  A case added to the closed union breaks every exhaustive match a consumer has written, and
  `Model.allowedChildren "table"` names the new kind. `ColumnSpec` is unchanged, so no consumer that constructs a
  column breaks. The wire gains the `lookup` node tag (`name`, `column` by id, `maxValues`); every existing vector
  keeps its bytes. Classed by the rule a closed union gaining a case follows; the surface guard runs inside a pack
  of the shared feed and was not run for this change.
- **Additive — the model rules gain `DB-LOOKUP-COLUMN`, `DB-LOOKUP-TYPE`, `DB-LOOKUP-BOUND` and
  `DB-LOOKUP-REPEATED`, and `Model` gains `lookups` and `lookupOf` (Phase 39).** A model with no lookup is checked
  as before.
- **Additive — `Fuaran.DB` gains the value lookup:** `LookupSpec`, `LookupMatch` (`Exact | Prefix | Contains`),
  `LookupRequest`, `Lookup`, `LookupAnswer`, `LookupRefusal` and the `ValueLookup` module (`build`, `authorise`,
  `admit`, `placed`, `answer`, `code`, `codes`, `describe`, `remedy`, `matchTag`, `matchTags`, `tryMatch`), with
  the `DB-LOOKUP-*` request codes. `LookupMatch` and `LookupRefusal` are closed on purpose: a case added to either
  is breaking.
- **Behavioural — the projection carries a lookup declaration only over a column the subject reads row by row**,
  and drops it otherwise; a projection's bytes do not move for a model that declares none, or one the subject may
  not use. The AI-tools `tables` tool states a declared column's `lookup` bound, and its description describes the
  lookup request; the write policy puts an op adding or amending a lookup up for approval and denies a bound below
  one.
- **Corpus (Phase 39).** `wire-fixtures/` gains one op vector and three reject vectors.
- **Breaking — a statement with steps left after the split asks for one row past the admitted `MaxRows`, and
  `Statement` gains `RowCap: int option` (Phase 103, DECISIONS.md D36, amending D27.1).** A field added to the record
  breaks every full-literal construction of it. The bound limit parameter of such a statement is `MaxRows + 1` where
  it was `MaxRows` (`Int32.MaxValue` where the cap is `Int32.MaxValue`, its `RowCap` then one less); its text is
  unchanged, the limit being a parameter in every dialect. A statement with nothing left after the split is
  byte-identical to `0.8.0`'s, its `RowCap` `None`.
- **Breaking — `Statement.toTable` refuses a result longer than the statement's `RowCap`** (`ColumnError.MalformedShape`
  naming the cap) where it read it: those rows were cut, and only `FoldSplit.answer` reads a cut result. A host that
  read an admitted statement through `toTable` and `FoldSplit.finish` gets this refusal where it got an answer
  computed over the cut rows, which could be wrong.
- **Additive — `Fuaran.DB.Provider` gains `RowCapReached` (`MaxRows`, `Step`, `Verb`) and its module (`code` =
  `"DB-ROW-CAP-REACHED"`, `describe`), `Answer` (`Table`, `TrimmedAt`), the closed union `Unanswered`
  (`Unreadable | RowCapReached | Evaluation`), and `FoldSplit.answer`, `FoldSplit.answerWith` and
  `FoldSplit.acrossRows`; `PlacementLaws` gains the closed union `CutVerdict`, `cutVerdict` and `cutLaws`.**
  `Unanswered` and `CutVerdict` are closed on purpose: a case added to either is breaking.
- **Additive — `Fuaran.DB.Conformance` gains `Fixtures.cappedCeiling`, `Fixtures.cappedModel`, `Fixtures.capped`,
  `Kit.cutFixture` and `Kit.runCapped`.** The capped reads are not in `Fixtures.all` and are not emitted, so
  `conformance/` does not move.
- **Breaking — `StatementRecord` gains `RowCap: int option`, `VerificationBundle` gains `TrimmedAt: int option`,
  `RunFailure` gains `RowCapReached of RowCapReached` and `ReplayVerdict` gains `Refused of code` (Phase 103).** Record
  fields and closed-union cases, so breaking by the rules above. On the wire each new member is optional and written
  only when present (the statement's `rowCap`, the bundle predicate's `trimmedAt`), so every existing session and
  bundle vector keeps its bytes, and a reader older than `0.9.0` refuses a stream or a bundle that records one by its
  closed member list. A run refused over a cut result is recorded as `Failed` with `DB-ROW-CAP-REACHED`.
- **Surface-guard class: breaking**, by the rules above (record fields and closed-union cases); the surface guard runs
  inside a pack of the shared feed and was not run for this change.
- **Breaking — `Dialect` gains `RenderCreate: string -> CreateForm -> Result<string, string>` and
  `KeyConflictCodes: string list` (Phase 101, DECISIONS.md D40).** A field added to the record breaks every
  full-literal construction of a dialect; one built with `{ d with … }` is unaffected. The three shipped dialects
  and the reference dialect fill both.
- **Breaking — `WriteRefusal` gains `CreateRefused of table * reason` (Phase 101).** Its code is the existing
  `DB-WRITE-DIALECT-REFUSES`.
- **Additive — `Fuaran.DB` gains `AppendTable` and `Append.table` (Phase 101).** `Append.admit` reaches the table,
  append-only and key checks through it, in the same order and with the same codes.
- **Additive — `Fuaran.DB.Provider` gains `CreateColumn`, `CreateForm`, `CreateStatement`, `EngineError`, the closed
  union `WriteFailure` (`Conflict | Failed`) and its module (`code`: `DB-WRITE-CONFLICT`, `DB-WRITE-FAILED`;
  `describe`), and `Write.create`, `Write.classify` and `Write.run` (Phase 101).** `WriteFailure` is closed on
  purpose: a case added to it is breaking. The read `Execute` shapes are unchanged.
- **Additive — each dialect package gains `renderCreate` and `keyConflictCodes`; SQL Server's also
  `keyCollation`, `keyStringType` and `maxKeyBytes` (Phase 101).** The seeding helper `createTable` is unchanged.
- **Additive — `Fuaran.DB.Conformance` gains `StreamHost` and `StreamFixtures` (the store model, `streamRead`,
  `feedRead`, `reads`, `create`, `lowerAppend`, `lowerRead`, `expected`, `run`, `emit`) (Phase 101).**
- **Corpus (Phase 101).** `conformance/streams/scenario.json` pins every dialect's creation, conflict codes, append
  texts and stream-read texts; no existing file moves.
- **No surface change — the warehouse legs (Phase 38, DECISIONS.md D38).** The suite gains three engine legs, armed
  by `FUARAN_DB_SYNAPSE`, `FUARAN_DB_FABRIC` and `FUARAN_DB_REDSHIFT` and Pending without them, that run the kit and
  the write fixtures through the shipped `SqlServer.dialect` and `PostgreSql.dialect` values. No package's surface
  moves and no dialect value is added. None of the legs has been run, so nothing here certifies a dialect against a
  warehouse.

- **Breaking — `Construct` gains `Window of fn * reads * partition * order` and `Relation` gains `Window of input * fn *
  reads * partition * order * output` (Phase 104, DECISIONS.md D39).** Cases added to closed unions break every
  exhaustive match a consumer has written; every dialect's `refuses` and `render` decide the new construct. A window
  lowers where some set of its input's columns that no two rows share (a declared key, a grouping's keys, a keyless
  grouping's one row) lies among its partition and order columns, or where its function is a rank; and where the
  dialect computes the function as the reference does: the row number, the ranks, `Lag` and `Lead` everywhere; a
  decimal running or rolling total; a running maximum or minimum over an integer, a decimal or a date. String order
  keys, integer and float running totals, the rolling mean and the bucket number stay local, and SQL Server keeps a
  window over a string partition key local. A statement whose pipeline carries such a window now ends in it, where
  the window ran locally before.
- **Breaking — `Refusal` gains `WindowNotLowered of step * fn * reason` (`windowNotLowered`), and `Refusal.windowName`
  names a window function (Phase 104).** A window the provider does not lower is refused by it, by function and
  reason, where it was `VerbNotLowered(step, "window")`.
- **Additive — `Fuaran.DB.Provider` gains `WindowOperands` (`split`, `frame`) for a dialect's window spelling, and
  `PlacementLaws` gains `windowLaws` and `tiedWindow` (Phase 104).**
- **Additive — `Fuaran.DB.Conformance` gains the keyed `series` table in the seed and `Fixtures.windows`, eighteen
  fixtures in `Fixtures.all` (Phase 104).** `ReferenceDialect` computes a window over its input's rows in reverse.
- **Corpus (Phase 104).** `conformance/` is re-emitted: `seed.json` gains `series` and its key, `manifest.json` names
  the eighteen window fixtures, and `conformance/fixtures/` gains one file each; no existing fixture moves.
- **Surface-guard class: breaking (Phase 104)**, by the rule a closed union gaining a case follows; the surface guard
  runs inside a pack of the shared feed and was not run for this change.

- **Breaking — `Construct.Rounding` becomes `Rounding of mode * scale * operands * places`, and `Scalar` gains
  `Rounding of Construct * Scalar list` (Phase 105, DECISIONS.md D41).** A changed case and a case added to a closed
  union break every match and construction a consumer has written. An exact quotient (`Quotient`) or rounding
  (`Rounded`) whose scale is a literal in `0 .. 1000` and whose operands are ints or decimals is now asked of the
  dialect, where it was excluded: DuckDB lowers every mode at a scale up to ten, PostgreSQL every mode at every scale
  the reference admits, and SQL Server refuses each by name. A statement whose pipeline carries such a quotient now
  computes it, where it ran locally from that step before. A scale left as an unbound parameter is refused as
  `UnboundParam`, where it was `ConstructExcluded`.
- **Additive — `Fuaran.DB.Provider` gains `ExactRounding` (`maxScale`, `adjusted`, `subquery`, `power`, `fraction`),
  and `PlacementLaws` gains `quotientLaws` (Phase 105).**
- **Additive — `Fuaran.DB.Conformance` gains the `ratios` table in the seed and `Fixtures.quotients`, fourteen fixtures
  in `Fixtures.all`, with `Fixtures.quotient` and `Fixtures.elevenPlaces` (Phase 105).** `ReferenceDialect` computes
  a lowered quotient as the reference does.
- **Corpus (Phase 105).** `conformance/` is re-emitted: `seed.json` gains `ratios`, `manifest.json` names the fourteen
  quotient fixtures, `conformance/fixtures/` gains one file each, and `difference-decimal-scale-on-division.json`
  names the construct with its scale and operands and its new description.
- **Surface-guard class: breaking (Phase 105)**, by the rule a closed union gaining or changing a case follows; the
  surface guard runs inside a pack of the shared feed and was not run for this change.

### 0.8.0

Draft slot opened ahead of tagged `v0.7.0` for the Two-Tier Disclosure Boundary (`SafeAggregate` normal form), Tier 1 `PipelineQuery` template registry, single-query two-aggregate differencing closure, and optional `IQueryBudgetLedger` session seam (Phase 73, DECISIONS.md D29). Tagged `v0.8.0` and published on nuget.org.

- **Breaking — `PolicyRefusal` gains `NonSafeAggregate of step: int * reason: string` and `DifferencingRisk of step: int * columns: string list * reason: string`, and `Policy.codes` gains `"DB-POLICY-SAFE-AGGREGATE"` and `"DB-POLICY-DIFFERENCING"` (Phase 73, DECISIONS.md D29).** Adding cases to the closed union `PolicyRefusal` breaks exhaustive matches written by consumers.
- **Breaking — Two-Tier admission posture and single-query differencing closure in `Policy.admit` / `Policy.admitWith` (Phase 73, DECISIONS.md D29):**
  - `Policy.admit` and `Policy.admitWith` now default fail-closed to `AdmitMode.AdHoc` (Tier 2). Ad hoc pipelines reading `Aggregate` or `Keyed` columns are confined to the closed `SafeAggregate` normal form (`Filter -> Join -> GroupBy -> Filter -> Project -> Sort -> Limit`, zero pre-`GroupBy` `Derive` over classified columns, no multi-stage `GroupBy`), refusing non-conforming pipelines with `NonSafeAggregate` (`"DB-POLICY-SAFE-AGGREGATE"`). `RowLevel`-only ad hoc pipelines remain unrestricted.
  - Whenever `MinGroupSize > 1`, any `GroupBy` aggregating two or more distinct classified input columns is refused fail-closed with `DifferencingRisk` (`"DB-POLICY-DIFFERENCING"`) in both `AdHoc` and `RegisteredTemplate` modes, closing single-query two-aggregate differencing (D21.4). Multiple aggregates over the same classified input column remain admitted.
- **Additive — `Fuaran.DB` gains `AdmitMode` (`RegisteredTemplate | AdHoc`), `Policy.admitMode`, `Policy.admitWithMode`, `TemplateRegistrationError`, `TemplateDispatchError`, and `TemplateRegistry` (Phase 73, DECISIONS.md D29).** `Fuaran.DB` now references `Fuaran.Compute.PipelineQuery` (`$(FuaranComputeVersion)`), binding Tier 1 registered templates directly to `PipelineQuery` / `PipelineQueryRegistry` with registration-time `PipelineQuery.check` + source-schema + `PipelineCheck.checkWith` validation and runtime `Cell` parameter substitution via `PipelineQueryRegistry.dispatch`.
- **Additive — `Fuaran.DB.Session` gains `QueryBudgetKey`, `QueryBudgetRefusal`, `IQueryBudgetLedger`, `RequestRefusal`, `Session.withBudgetLedger`, `Session.budgetKey`, `Session.requestWithMode`, and `Session.requestWithLedger` (Phase 73, DECISIONS.md D29).** Optional host-side query budget accounting seam keyed by `(subject, datasetModelHash, sourceFingerprint)` for ad hoc aggregate/keyed queries, with zero external dependencies.
- **Breaking — `SessionRejection` gains `WeakSecretKey of actualBytes: int * minimumBytes: int`, `SessionOps.code` gains `"DB-SESSION-WEAK-SECRET"`, and `Session.start` / `SessionHash.result` enforce a 16-byte (128-bit) minimum secret floor (Phase 76, DECISIONS.md D32).** Adding a case to the closed union `SessionRejection` breaks exhaustive matches, and blank or `< 16`-byte UTF-8 secrets are now refused fail-closed.
- **Breaking — `Export.PredicateType` moves off `fuaran-ui.io` to `"https://fuaran-data.io/attestation/db-session/v0.1"` (Phase 76, DECISIONS.md D32).** External verifiers keying off the in-toto predicate URI must match the data-domain URI.
- **Behavioural — `Recording.redact` / `Recording.redactExpr` redact `InterpolateBound` runtime values, and `Session.evalErrorCode` replaces reflection with an `FS0025`-checked exhaustive match (Phase 76, DECISIONS.md D32).**
- **Additive — `Fuaran.DB.Session` gains `SessionHash` secret/commitment helpers (`minSecretBytes`, `validateSecret`, `tryResult`, `fingerprintReading`, `bindingsText`, `tryCommitBindings`), `Recording.redactExpr`, `Session.evalErrorCode`, and `ReplayVerifier` (`BundleReplayVerdict`, `BundleSourceFingerprint`, `BundleSplitExplanation`, `BundleSignature`, `SignatureVerifier`, `VerificationBundle`, `SnapshotExecute`, `ReplayInputs`, `BundleVerificationReport`, `fuaran-db-session` predicate/statement codecs, and deterministic `ReplayVerifier.verify` / `verifyDetailed`) with zero external signing or driver dependencies (Phase 76, DECISIONS.md D32).**
- **Additive — `Fuaran.DB.Dialect.DuckDb` (`DuckDb` module, Phase 77, DECISIONS.md D33).** Pure, zero-driver-dependency DuckDB dialect package (`DuckDb.dialect`, `quote`, `marker`, `collation`, `typeRefusal`, `mapType`, `columnType`, `readValue`, `refuses`, `parameterValue`, `decodeCell`, `createTable`, `dropTable`, `insertRow`) certified in-process against DuckDB `v1.5.6` over tables, Parquet views, and CSV views (116/117 agreed, 1 pinned `CodePointOrder`, 0 unexpected).
- **Corpus.** Conformance fixtures under `conformance/` are re-emitted at kit `0.8.0`.

### 0.7.0

Draft slot opened ahead of `v0.6.1` for breaking policy tightening (Phase 56) and subsequent additive hardening and SQL Server lowering improvements (Phases 57, 94). Tagged `v0.7.0` and published on nuget.org.

- **Breaking — `PolicyRefusal` gains `UnresolvedColumnLineage of site: PolicySite * column: string`, and `Policy.codes` gains `"DB-GRANT-LINEAGE-UNRESOLVED"` (Phase 56, DECISIONS.md D26).** `Policy.linOf` now fails closed with `UnresolvedColumnLineage` whenever a column name is absent from `flow.Cols` and `flow.Rest` is `None` rather than defaulting to empty lineage. Adding a case to the closed union `PolicyRefusal` breaks exhaustive matches written by consumers.
- **Breaking — privacy policy tightening in `Policy.admit` (Phase 56, DECISIONS.md D26):**
  - Conditional, comparison, predicate, membership, string-slicing/inspection (`Substr`, `IndexOf`, `Length`, `Replace`), clamp (`Least`, `Greatest`), interpolation (`Interpolate*`), modulo (`Mod`) and `Coalesce` expressions inside `Derive` over `Aggregate` or `Keyed` columns are now classified as `Use.Expose` rather than `Carry`, refusing them at the `Derive` step (`DB-GRANT-AGGREGATE-ONLY` / `DB-GRANT-KEY-ONLY`). D20 presence tests inside `Case` conditions remain admitted under `Keyed`, and single-branch null-guarded copies `Case([ w, t ], Lit Null)` remain admitted under non-null contributor flooring; `Case` with a non-null `else` branch or multiple branches now exposes its branch inputs.
  - Join-suffix column naming across `Policy.fs`, `Pipeline.fs` and `Lowering.fs` now uses `Fuaran.Compute.DataFrame.joinRightNames` (`_right`, `_right_2`, ...), closing the `_right_2` column-grant bypass and enabling `_right_2` lineage resolution and lowering.
  - `MinGroupSize` across the model and read tables now combines with `List.max` (strictest lower bound) instead of `List.min`.
  - `Mean` and `Sum` over a `Keyed` column inside a `GroupBy` keyed by that column now stay in `Lin.Picked`, preventing exact-value exfiltration through re-grouping (`DB-GRANT-KEY-IN-RESULT` / `DB-GRANT-KEY-GRAIN`).
- **Breaking — `Construct` gains `DecimalOperator of op: BinOp * left: (int * int) * right: (int * int)` (Phase 57, DECISIONS.md D27).** Adding a case to the closed union `Construct` breaks exhaustive matches written by external dialect authors. `Lowering.asked` emits `DecimalOperator` for arithmetic binary operators with a `DecimalType` operand so `SqlServer.refuses` statically catches T-SQL `decimal(38,10)` product scale truncation (D15.5) and splits via `FoldSplit`, while `PostgreSql.refuses` and `ReferenceDialect` admit unconstrained decimal multiplication and `Float`/`Int` multiplication continues to lower on SQL Server.
- **Behavioural — SQL-boundary `MaxRows`, linear CTE lowering, `_right`/`_right_N` redaction, exact parameter binding, and duplicate-column entry guards (Phase 57, DECISIONS.md D27):**
  - `FoldSplit.lower` now caps every admitted statement at `admitted.Limits.MaxRows` at the SQL boundary (`Relation.Ordered`), including `UnorderedLimit` and early `FoldSplit` prefixes; non-paged statement text in 0.7.0 therefore carries `FETCH NEXT` / `LIMIT` and differs from 0.6.0/0.6.1.
  - `Recording.reads` now resolves `_right` and `_right_N` (`N >= 2`) joined row-policy column references (and the table's declared row policy) so non-recordable joined classifications are withheld.
  - `Lowering` hoists compound arguments of duplicating constructs (`Sqrt`, `Round`, `EndsWith`, nested `ConditionAsValue`) into linear bindings, `Render.text` emits a flat top-level `WITH` CTE chain when relation depth exceeds 8, and `Lowering` enforces hard bounds (`maxExprDepth = 64`, `maxExprNodes = 1024`, `maxSqlBytes = 65_536`).
  - `SqlServer.parameterValue` and `PostgreSql.parameterValue` return typed `Error` values instead of throwing on malformed dates or out-of-range timestamps, reject >28-digit silent decimal rounding/underflow, and reject `NaN`/`Infinity` floats (`Lowering.binder` also places the boundary on non-finite float literals).
  - `FoldSplit.sourceTable` and `Lowering.join` reject duplicate table column names with `Refusal.RepeatedName`.
- **Additive — `Fuaran.DB.Conformance` gains the `ReferenceDialect` module** (`dialect`, `Wrong`, `right`, `executeAs`, `execute`), moved out of the test project with no database driver dependency (Phase 57, DECISIONS.md D27).
- **Additive — value-aware parameter typing and bounded T-SQL string parameter helpers (Phase 94, DECISIONS.md D28):**
  - `Fuaran.DB.Provider` gains `ValueTypeMap` and the `ParameterTypes` module (`withValue`, `forValue`), following the D25 `SchemaQuoting` pattern on `Dialect.MapType` with no new field on `Dialect`. `FoldSplit.lower` now populates `Parameter.DialectType` through `ParameterTypes.forValue`.
  - `Fuaran.DB.Dialect.SqlServer` gains `maxBoundedStringLength` (`4000`), `parameterType`, `parameterTypeWithWidth`, and `parameterSize`, and wires `SqlServer.dialect` through `ParameterTypes.withValue parameterType`. Strings of length `<= 4000` (including empty strings and `Null`s of `StringType`) now emit `DialectType = "nvarchar(4000)"` (or `nvarchar(w)` when a host supplies a valid declared width `1 <= w <= 4000`) and bind with `Size = 4000` (or `w`), falling back to `"nvarchar(max)"` / `Size = -1` only past `4000` characters. `SqlServer.mapType StringType` remains `"nvarchar(max)"` for DDL compatibility.
- **Behavioural — target-key CTE semi-join pushdown for grouped operands (Phase 94, DECISIONS.md D28):**
  - `Render.text` now emits a top-level `WITH` CTE chain pushing `WHERE EXISTS (SELECT 1 FROM <outer_cte> WHERE ...)` into a grouped operand's base scan before `GROUP BY` whenever the join kind is `Inner`, `Left`, `Semi`, or `Anti`, the operand ends in a keyed `Aggregate` whose `GROUP BY` keys are covered by (equal to) the join equality keys, and all join keys trace unchanged to the operand's base `Scan`. Chained grouped operands share the same outer CTE (`O(K)` SQL size), parameter ordinals remain single-occurrence in render order, and uncovered groupings, keyless aggregates, derived grouping keys, and `Right`/`Outer` joins stay untouched.

### 0.6.1

A host reads a table that sits in a named schema (Phase 65, DECISIONS.md D25). 0.6.0 is tagged, so the change cannot
ride it, and it is additive, so on the `0.x` line it opens this slot. Built against the same line as 0.6.0,
`Fuaran.Core.*` 0.46.0 and `Fuaran.Compute.DataFrame` 0.50.1. Tagged `v0.6.1` and published on nuget.org.

- **Additive — `Fuaran.DB.Provider` gains `SchemaTable`, `SchemaQuoting` and the `SchemaTables` module**
  (`state`, `stated`, `quoteTable`). The surface guard reads it against 0.6.0 as a contract that grew, non-breaking,
  in this package alone; the other five packages' surfaces are unchanged.
- **Behaviour.** A table a host states is named as its schema and its name, each quoted and escaped by the dialect,
  in a scan and in the probe's statement: `[sales].[orders]` on SQL Server, `"sales"."orders"` on PostgreSQL. Every
  other identifier, and every other position, is quoted as before. A host that states nothing gets 0.6.0's statement
  text byte for byte, so a statement's hash in a recorded session moves only where a schema is stated.
- **Corpus.** The conformance set is re-emitted at kit 0.6.1 with only the stamp moving. The wire corpus does not move.
- Unchanged: every other type and member, every rule id, refusal code and wire spelling 0.6.0 wrote.

**What a consumer does.** Nothing, unless it reads a table outside the engine's default schema. A host that does
takes `Fuaran.DB.Provider` 0.6.1 (with `Fuaran.DB` 0.6.1, which it brings) and states each such table over the
dialect value it already builds, before handing it on:

```fsharp
let dialect =
    SchemaTables.state [ { Physical = "sales.orders"; Schema = "sales"; Name = "orders" } ] SqlServer.dialect
```

`Physical` is the table's physical identifier in the model. A consumer compiled against 0.6.0 that is handed the
value needs no rebuild; it must run on the 0.6.1 provider, which the host's restore gives it, and a host that pins
`Fuaran.DB.Provider` directly raises that pin. Taking the dialect packages at 0.6.1 keeps every package on one
version.

### 0.6.0

Built against `Fuaran.Core.*` 0.46.0 and `Fuaran.Compute.DataFrame` 0.50.1, the newest published line, on which
Compute is itself built (DECISIONS.md D24). 0.5.0 is tagged, so the change cannot ride it, and it is breaking, so on the `0.x` line it
advances the minor: the 0.5.1 draft, never tagged, is folded into this slot (DECISIONS.md D23). Tagged `v0.6.0` and
published on nuget.org.

- **Breaking — `PipelineRefusal.StepNotAdmitted` is removed.** A seeded `kmeans` or `bootstrap` step is no longer
  refused by name: the policy rules on each of the five tables the two steps answer with the rules it already has,
  every column either step reads used row by row, as a fit's are. A row-level subject's request is admitted; an
  aggregate-only or keyed input is refused by the grant's code (`DB-GRANT-AGGREGATE-ONLY`, `DB-GRANT-KEY-ONLY`), no
  longer `DB-PIPELINE`; a resampling may not follow the bounding `Limit`; each step's keys count against the
  grouping-key cap. A count or a seed written as a param is admitted and bound by the provider. A closed union losing
  a case breaks every match a consumer wrote naming it.
- **Breaking — the Core and Compute line moves from 0.45.0 and 0.46.0 to 0.46.0 and 0.50.1** (DECISIONS.md D24;
  the 0.5.1 draft's move to Compute 0.47.0 is folded into it). Every package here now depends on the new line, and
  Compute 0.50.1 is itself built on Core 0.46.0. Compute 0.49.0 and 0.50.0 each add a `ColExpr` case
  (`InterpolateParam`, a curve whose knots are a list parameter, and `InterpolateBound`, that parameter bound to
  cells that are no knot list), so an exhaustive match over `ColExpr` breaks. Here each reads its operand alone, as
  the literal curve does; the provider keeps either local (`ConstructExcluded Interpolation`), and refuses an unbound
  knot parameter by its name (`UnboundParam`).
- **Behaviour.** No dialect lowers either step: each places the fold boundary by name and runs in the reference
  evaluator over the statement's rows. The pipeline check walks both steps' tables (the assignments add `cluster`; the
  other tables keep the grouping keys) and unit-checks a clustering's features.
- **Corpus.** The conformance set gains five fixtures, one per table (117 in all), and is re-emitted at kit 0.6.0
  with only the stamp moving in the other 112 files. The wire corpus gains five seeded session streams, and its two
  streams of Phase 44 are re-emitted refused by `DB-GRANT-AGGREGATE-ONLY` (12 streams).
- Unchanged: every other type and member this repository publishes, every rule id, every other refusal code, and
  every wire spelling 0.5.0 wrote.

**What a consumer does.** Remove any arm naming `PipelineRefusal.StepNotAdmitted`. Raise its own `Fuaran.Core.*`
pins to 0.46.0 and its `Fuaran.Compute.*` pins to 0.50.1 with this release, so the restore graph holds one Core and
one Compute, and add `InterpolateParam` and `InterpolateBound` to any exhaustive match it wrote over `ColExpr`. A consumer that relied on either step being
refused gets an admission or a grant refusal instead; one whose answers must replay sorts on a key that orders every
row before the step.

### 0.5.0

Built against `Fuaran.Core.*` 0.45.0 and `Fuaran.Compute.DataFrame` 0.46.0, the newest published line, on which
Compute is itself built (DECISIONS.md D22). 0.4.0 is tagged, so the change cannot ride it, and it is breaking, so on
the `0.x` line it advances the minor. Tagged `v0.5.0` and published on nuget.org.

- **Breaking — the Core and Compute line moves from 0.42.0 and 0.44.0 to 0.45.0 and 0.46.0.** Their types are in
  this package's public surface (`ModelNode`, `Transform`, `ColExpr`, `Table`, `Defect`), and every package here now
  depends on the new line. Earlier releases fail at run time on Core 0.45.0: the type initialiser of `ModelRules`
  builds a `RuleFamily`, which Core 0.45.0 made opaque.
- **Breaking — `PipelineRefusal` gains `StepNotAdmitted(step, kind)`**, last. A pipeline carrying a `kmeans` or a
  `bootstrap` step, in itself or in a grouped operand, is refused by name before anything is walked, decided or
  lowered; under the policy it is `PolicyRefusal.Pipeline`, code `DB-PIPELINE`, so `Policy.codes` does not move. A
  closed union gaining a case breaks every exhaustive match a consumer has written.
- Unchanged: the rule ids, their order and every defect they report; the public `Grant` type; every refusal code and
  wire spelling that 0.4.0 wrote; the dialect conformance fixtures, re-emitted at kit 0.5.0 with only the stamp
  moving.

**What a consumer does.** Raise its own `Fuaran.Core.*` pins to 0.45.0 and its `Fuaran.Compute.*` pins to 0.46.0
with this release, so the restore graph holds one Core and one Compute. An exhaustive match over `Transform` gains
`KMeans` and `Bootstrap`, and one over `PipelineRefusal` gains `StepNotAdmitted`. A consumer that passed either step
to the policy gets the refusal; one that names `Grant` with `Fuaran.Core` and `Fuaran.DB` both open names it in full.

### 0.4.0

A keyed grant: a classified column keys a grouping or a join, and never reaches the result (Phase 40,
DECISIONS.md D18). 0.3.0 is tagged, so the change cannot ride it, and a closed union gains a case, so on the `0.x`
line it advances the minor. Built against the same line as 0.3.0, `Fuaran.Core.*` 0.42.0 and
`Fuaran.Compute.DataFrame` 0.44.0. Tagged `v0.4.0` and published on nuget.org.

- **Breaking — `GrantLevel` gains `Keyed`**, between `Aggregate` and `RowLevel`. A closed union gaining a case
  breaks every exhaustive match a consumer has written.
- **Breaking — `PolicyRefusal` gains `KeyOnly`, `KeyInResult` and `KeyGrain`** (`DB-GRANT-KEY-ONLY`,
  `DB-GRANT-KEY-IN-RESULT`, `DB-GRANT-KEY-GRAIN`), and `Policy.codes` lists them after `DB-GRANT-AGGREGATE-ONLY`;
  read the codes by value, not by position.
- **The posture, widened and decided (D18)**: a subject holding a classification at `Keyed` may use its columns as
  a grouping key and a join key, in the pipeline and in a grouped operand, besides what `Aggregate` admits. Its
  value never reaches the result, under any name or derivation, and neither does a row at its grain. A key's
  `Min`, `Max` or `Median` is held as a key, so it no longer reaches the result where `Aggregate` lets it.
  Nothing a subject holding `Aggregate` or `RowLevel` reads moves.
- **`Policy.level` with both an aggregate and a keyed grant** over one classification answers `Keyed` (D18.6);
  a row-level grant still governs both.
- **The projection's drift (D18.6)**: a grant changed between `Aggregate` and `Keyed`, either way, is breaking, and
  a change to `RowLevel` from either is not. `ModelProjection.Laws` draws keyed grants, and its monotone and drift
  laws state the one exception, a keyed grant governing an aggregate one, as a checked property; two shapes and a
  verdict are added to its sample adequacy. Read laws by name, not by position.
- **Additive — `Policy.levelTag`, `Policy.levelTags` and `Policy.tryLevel`**: a level's wire tag, every tag, and
  the level a tag names. The session wire and the projection wire read and write levels through them.
- **The wires, extended (D18.7)**: a level is written `"keyed"` beside `"aggregate"` and `"row"`, which keep their
  spelling and meaning, so a 0.3.0 stream and a 0.3.0 projection read unchanged and every existing vector keeps its
  bytes. A 0.3.0 reader refuses the new tag by name (`UnknownKind` at the level's path); a test pins the refusal as
  the 0.3.0 package answered it. `wire-fixtures/projections/accept/retail-personal-keyed.json` and
  `wire-fixtures/session/streams/keyed.jsonl` are added.
- **The conformance set**: every emitted file is re-stamped with the kit version, 0.4.0. No fixture content moves.

A declared relation is followed through a rename and after a grouping (Phase 41, DECISIONS.md D19). It rides this
draft: its one surface change of the highest class is a closed union gaining a case, which is the class the draft
already carries, so no number moves.

- **Breaking — `PipelineRefusal` gains `UnresolvedJoinKey`**: a join key that carries no model column (a
  derivation, an aggregate, a column after a union, a pivot, an unpivot or a model step), naming what it resolved
  to. A closed union gaining a case breaks every exhaustive match a consumer has written.
- **The check, by lineage (D19)**: `PipelineCheck.check` and `checkWith` follow each join key to the model column it
  came from, through a rename, a join's `_right` suffix and a grouping that keeps it as a key, and match the
  relation on model columns. Newly admitted: a join on a renamed key, on a key a grouping kept, on a joined table's
  suffixed key, and to a grouped operand from a renamed key; each was refused for its name alone. **Newly refused**:
  a join on a key a derivation or an aggregate produced under the relation's column name, or on a key renamed to
  that name from another column. 0.3.0's check admitted those by name, and its provider never lowered them; they
  are now `UnresolvedJoinKey` or `UnrelatedJoin` at the check, before any policy.
- **The provider, unchanged in form**: a join whose left side is a grouping lowers as a join of two derived tables,
  as every relation renders, and it now reaches the provider because the check admits it. Every dialect's
  statement for a pipeline 0.3.0 lowered is the same text.
- **Additive — `FoldSplit.suffix`**: the planned steps after the boundary. `FoldSplit.describe` adds one sentence
  naming them where a boundary falls.
- **The placement laws**: one law (a join after a grouping or a rename equals the reference's) with its sample
  adequacy over every kind and the renamed key, and ten sample templates (two of them reading the clock); the
  generator draws a case with no pinned clock a third of the time, where it drew one a quarter of the time. Read
  laws by name, not by position.
- **The conformance set**: `Fixtures.staged`, five fixtures (`join-after-grouping-left`, `-inner`, `-anti`,
  `join-after-rename`, `join-after-grouping-rollup`), is added to `Fixtures.all`, 112 in all, with their files and
  the manifest. No existing fixture moves.

A keyed column's presence may be tested, and the test is not the key (Phase 42, DECISIONS.md D20). It rides this
draft: no public member is added or removed and no wire moves, so its class is a refusal narrowed, below the draft's.

- **The posture, narrowed (D20, amending D18.2)**: under `Keyed`, a presence test of a keyed column (`IsNull` of
  it, or `Eq` / `Ne` of it, or of its `Coalesce` with the empty text, against the empty text, and the negation of
  each) is admitted as a filter predicate and as a `Case`'s condition, over a name carrying the column unchanged
  (never a derivation or a pick). Its answer carries no lineage of the column, so a label chosen by it may be
  grouped on, sorted by and returned. Pipelines refused before as `KeyOnly` or `KeyInResult` for such a test are
  admitted. Every other predicate on a keyed column, and every `Case` branch that answers it, is refused as before.
- **Unchanged**: a subject holding `Aggregate` or `RowLevel` reads nothing differently, the same refusals and the
  same floor; and under `Keyed` the grain, key-in-result, pick and floor rulings stand. A floor over several
  conditional copies of a key can now be reached under `Keyed`, and drops each group where any copy has no member
  (D20.6).

The group floor drops a group for too few contributors, not for none (Phase 43, DECISIONS.md D21). It rides this
draft: no public member is added or removed and no wire vector moves. What moves is what a floored grouping answers,
for a consumer pinned to 0.3.0 as much as for one on this draft.

- **Breaking in behaviour — a floored grouping returns more groups (D21, amending D5.5 and D18.5).** A group is
  dropped when some counted input has at least one contributor and fewer than the floor. A count of zero no longer
  drops it, provided some other counted input is at or above the floor; at a floor of 1 the floor drops nothing. What
  a 0.3.0 consumer sees: at a floor of 1, a group in which an aggregated classified column has no value, which 0.3.0
  dropped, is returned; above a floor of 1, a grouping that aggregates several classified inputs returns a group in
  which one has no contributor and another has at least the floor's. A grouping with one counted input above a floor
  of 1 answers exactly as before, and so does every refusal. Totals summed over the returned groups can therefore
  change; a consumer comparing figures with a 0.3.0 run should expect the added groups and nothing else.
- **What a kept group's aggregates answer over no contributor**: `Count` and `CountDistinct` 0; `Sum`, `Mean`, `Min`
  and `Max` null. The reference evaluator and both dialects agree, and a test pins it.
- **The recorded rewrite**: `GroupFloorApplied` keeps its shape. The admitted pipeline the session records carries
  the filter as applied, which for one counted input above a floor of 1 is the same comparison as before; for several
  it is a conjunction using `or` and `eq`, which the wire already encodes. No corpus vector's bytes move.
- **Under the keyed grant** each of the first consumer's six staged pipeline shapes now answers exactly what it
  answers under the row-level grant; the roll-up D20.6 found emptied returns its rows.

### 0.3.0

A recording session admits and records a request's grouped operands (Phase 36, DECISIONS.md D17). 0.2.0 is
tagged, so the change cannot ride it, and closed unions' cases gain fields, so on the `0.x` line it advances the
minor. Built against the same line as 0.2.0, `Fuaran.Core.*` 0.42.0 and `Fuaran.Compute.DataFrame` 0.44.0.
Tagged `v0.3.0` and published on nuget.org.

- **Breaking — two `SessionOp` cases gain a field**: `Received` gains `operands` (before `at`) and `Admitted`
  gains `operands` (last), each an `OperandRecord list`. Every pattern and construction of either case stops
  compiling. **`Verdict.Admitted` gains `operands`** (last) for the same reason.
- **Breaking — `SessionRejection` gains `OperandMismatch`** (`DB-SESSION-OPERAND-MISMATCH`): the reducer refuses
  operands that are not exactly those the pipeline's joins name, in join order, each on its received table.
- **Breaking — two records gain a field**: `RequestRecord.Operands` and `Account.Operands`, so a full-literal
  construction stops compiling.
- **Additive — `OperandRecord`** (a name, a table, a pipeline, a redaction count), **`Session.requestWith`**, which
  admits through `Policy.admitWith`, **`SessionOps.joined`** (the operands a pipeline's joins name) and
  **`StreamLaws.operandLaw`**, which `StreamLaws.laws` now answers last; read laws by name, not by position.
  `Session.request` keeps its signature and is `requestWith` with no operand.
- **The record, unchanged for a request with no operand**: the ops `Session.request` appends, and their bytes, are
  what 0.2.0 appended (the provider version in `Opened` and in each statement's hash is the package's own, as on
  every release). The recording rule is unchanged and covers the operands (D17.3): an unrecordable request
  records its operands' literals withheld, and a refused request always does.
- **The session wire, extended (D17.5)**: `received` and `admitted` carry an optional `operands` member, written
  only when there is an operand. A 0.2.0 stream reads unchanged and every existing vector keeps its bytes; an
  empty `operands` array is refused; a 0.2.0 reader refuses a stream that records an operand.
  `wire-fixtures/session/streams/operand.jsonl` is added. The in-toto predicate type stays `db-session/v0.1`
  (D17.6).
- **Replay (D17.7)**: a finished request whose recorded local suffix joins a grouped operand replays as
  `NotCaptured`, naming the operand, where it would have been `Unevaluable`.
- **The conformance set**: every emitted file is re-stamped with the kit version, 0.3.0. No fixture content moves.

### 0.2.0

A statically typed `Derive` lowers, and so does a grouping keyed by it (Phase 33, DECISIONS.md D15). 0.1.0 is
tagged, so the change cannot ride it, and two closed unions gain a case, so on the `0.x` line it advances the
minor. Built against the same line as 0.1.0, `Fuaran.Core.*` 0.42.0 and `Fuaran.Compute.DataFrame` 0.44.0.

- **Breaking — `Relation` gains `Derive`**, a select of computed columns (D15.3), and **`Scalar` gains
  `Cast`**, a conversion along a pair the declared subset admits (D15.2). A closed union gaining a case
  breaks every exhaustive match a consumer has written, a dialect's included if it matches the form.
  `Render.text` renders both; no field is added to the `Dialect` record, and a dialect renders a cast
  through `RenderFunction (Construct.Cast ty)`, which it was already total over.
- **The posture, widened and decided (D15)**: the declared subset lowers more. A `Derive` whose column's type
  the schema decides, whose expression is in the subset and which the totality verdict admits is part of
  the statement, and so is a grouping keyed by its column. `Cast` lowers to the operand's own type, from a
  null literal, and from `int` to `float` or `bool` and `bool` to `int`, in a filter as in a derive. A
  derive whose type is undecided places the boundary with the refusal it had, `VerbNotLowered`.
- **The posture, unchanged where it was refused**: every construct D4.4 excludes is still excluded, with its
  refusal name, and the rest of the casts stay local as `ConstructExcluded(Cast ty)`.
- **Both dialects' refusals are narrowed**: `refuses (Construct.Cast ty)` admits `int`, `float` and `bool`
  and refuses every other target by name, where it refused every cast. A dialect that renders through
  `render` spells `CAST(x AS <engine type>)`. The type maps are unchanged.
- **Additive — `FoldSplit.derived`**, each lowered derive's planned step and column; `FoldSplit.describe`
  says each in a sentence, and `Refusal.describe` names the undecided type for a derive.
- **Additive — the placement laws**: a law that a grouping keyed by a derived column equals the reference
  grouping by that expression, with its own sample adequacy; the lowered-verb adequacy now requires a
  `derive`. `PlacementLaws.laws` answers two more `LawResult`s, so a consumer reading results by position
  should read them by law.
- **Additive — the conformance set**: `Fixtures.derives`, 22 fixtures, take the set to 91. Every existing
  fixture keeps its content; every emitted file is re-stamped with the kit version, 0.2.0.

A join to a grouped operand on the declared key lowers, and `Count`'s null semantics are pinned against the
reference (Phase 34, DECISIONS.md D16). It rides this draft: its changes are of the class the draft already
declares, breaking on the `0.x` line, and 0.2.0 is untagged.

- **Breaking — three closed unions gain cases.** `PipelineRefusal` gains `Operand` (a refusal inside a grouped
  operand's pipeline) and `OperandMisused`; the provider's `Refusal` gains `OperandNotLowered`, and
  `Refusal.allTags` gains its tag.
- **Breaking — four records gain a field**, so a full-literal construction stops compiling: `Fixture.Operands`,
  `PlacementCase.Operands`, `SplitReport.Operands` (each grouped operand as planned, an `OperandPlan`) and
  `Lowered.Operands` (the operands bound, which `FoldSplit.finish` reads).
- **Additive — the grouped operand.** `Operand` (a name, a table, a pipeline) with `Operand.tryFind`,
  `Operand.resolver` (what an operand means: the reference over its pipeline) and `Operand.provenance`;
  `PipelineCheck.checkWith` and `Policy.admitWith` take the operands a pipeline's joins name, and
  `Admitted.Operands` carries them rewritten by the policy. `check` and `admit` keep their signatures and
  admit no operand, so every existing caller compiles and means what it meant.
- **The posture, widened (D16)**: a `Join` lowers when it names a grouped operand that reads one modelled
  table, lowers in full, and ends in a grouping on exactly the keys the join reads, along a relation the model
  declares. Any other operand places the boundary as `OperandNotLowered`, and the join runs locally over the
  reference's answer to the operand. No `PolicyRule` or `PolicySite` case is added: an operand's row policy is
  a `RowPolicyApplied` at the admitted step of its join, and a refusal inside it is placed at that step.
- **A dialect's spelling changes**: PostgreSQL's `Sum` over an `integer` column is
  `CAST(sum(x) AS bigint)`, where it was `sum(x)`. A computed int (a count, a sum) is a `bigint` in the engine,
  and `sum` over a `bigint` answers a `numeric` the decoder refused.
- **Additive — `FoldSplit.joinedOperands`**, each lowered operand join's planned step and plan;
  `FoldSplit.describe` says each in a sentence.
- **Additive — the placement laws**: a grouped-operand law and a `Count` law, each with its sample adequacy.
  `PlacementLaws.laws` answers four more `LawResult`s; read them by law, not by position.
- **Additive — the conformance set**: `Fixtures.grouped` (7) and `Fixtures.counts` (9) take the set to 107. A
  fixture that joins a grouped operand carries an `operands` member, each a name, a source table and a
  pipeline with the bindings substituted; a fixture without one emits no such member, so the 91 existing
  files are unchanged.

### 0.1.0

The first surface (Phase 1899): the dataset model and its op vocabulary, the model rules, the pipeline
check, seeding and drift, the wire codec with its corpus, and the AI-tools surface. Built against
`Fuaran.Core.*` 0.36.0 and `Fuaran.Compute.DataFrame` 0.38.1.

Additive, riding the draft (Phase 1900): the new package `Fuaran.DB.Provider` — the statement and its
abstract form, the dialect seam, the refusal union, the fold split with `explain`, and the placement
laws. No dialect ships with it. `Fuaran.DB`'s own surface is unchanged.

Riding the draft (Phase 1902), which no feed holds and nothing has tagged or pinned, so no consumer's
contract moves. Two of its changes are BREAKING in shape and are recorded as such: they would advance
the version on a released slot.

- **Breaking — `FoldSplit.lower` and `FoldSplit.explain` change signature**: from
  `model -> dialect -> source -> pipeline -> bindings` to `Admitted -> dialect -> bindings`. The ungated
  lowering is internal to the provider; the placement laws keep their public signature and lower
  through it, so a dialect is certified without being given an ungated entry point.
- **Breaking — two records gain fields**: `LimitSpec` gains the optional `MaxJoins`, `MaxGroupKeys`,
  `MinGroupSize` and `TimeoutSeconds`, and `Statement` gains `TimeoutSeconds`. A full-literal
  construction of either stops compiling; `LimitSpec.rows` builds a limit that declares only its row
  ceiling.
- **Additive — the policy**: `Policy.admit` and its vocabulary (the types listed above, `Policy.codes`,
  `describe`, `attributeRead`, `remedy`, `ruleTag`), and `LimitSpec.fault`, which the model rules and the
  AI surface now share.
- **Additive — the wire**: a `limit` node may carry `maxJoins`, `maxGroupKeys`, `minGroupSize` and
  `timeoutSeconds`, each written only when declared. A limit declaring none renders to the bytes it
  rendered before, so every existing vector is unchanged; `ops/06-amend.json` is the new one. A
  decoder older than this draft refuses a limit that declares any of them, by name.
- **The posture, tightened**: `DB-LIMIT-NONPOSITIVE` now also reports a negative join or grouping cap
  and a group floor or timeout below one.

Riding the draft (Phase 2008), on the same terms: the source fingerprint. Two changes are BREAKING in
shape and recorded as such.

- **Breaking — `SourceSpec` gains `Fingerprint: FingerprintMethod option`.** A full-literal construction
  stops compiling; `Fingerprint = None` is the source that declares none, as every source did before.
- **Breaking — the `Dialect` record gains `ChangeCounter: string option`**, the statement reading the
  engine's own change counter, or `None`. Every dialect value must name it.
- **Additive — the fingerprint**: `FingerprintMethod` and the reading and verdict types above, the
  `Fingerprint` module (`disclose`, `kind`, `trySource`, `ofSource`, `compare`), the provider's `Probe`
  module (`forSource`, `advise`, `readTables`, `code`) with `TableProbe`, `Probe` and `ProbeRefusal`, and
  the AI surface's `sources` read tool.
- **Additive — the wire**: a `source` node may carry `fingerprint`, a typed object (`changeCounter`,
  `rowCountMaxChange` with its `tables` pairs, or `fileStat` with `contentHash`), written only when
  declared. A source declaring none renders to the bytes it rendered before, so every existing vector is
  unchanged; `ops/07-amend.json` is the new one. The kind is never on the wire: it follows from the method.
- **The posture, tightened**: four new rule codes, `DB-FINGERPRINT-DANGLING`, `-FOREIGN`, `-TYPE` and
  `-COVERAGE`, refuse a row-count fingerprint that names what the model does not hold, reaches outside its
  source, reads a change column of a type that does not advance, or leaves a table out.

Riding the draft (Phase 1901), on the same terms: the first dialect and the conformance kit. One change
is BREAKING in shape and recorded as such; it would advance the version on a released slot.

- **Breaking — the `Dialect` record gains three fields** (DECISIONS.md D8.1, the reopening D4.8 named):
  `RenderAggregate: AggFn -> ColumnType -> string -> string`, which renders an aggregate given the type of
  the column it aggregates, and `ValueAsCondition` and `ConditionAsValue: string -> string`, which convert
  between a boolean value and a condition for an engine with no boolean type (identity for one with it).
  Every dialect value must name them. `RenderFunction` is no longer called for an aggregate, and the
  renderer now places each scalar in a condition or a value position; for a dialect whose two conversions
  are identity, every statement's text is unchanged.
- **Additive — the new package `Fuaran.DB.Dialect.SqlServer`**: `SqlServer.dialect`, its parts (`quote`,
  `marker`, `mapType`, `columnType`, `refuses`), and what a host needs to bind and read (`parameterValue`,
  `decodeCell`, `createTable`, `dropTable`, `insertRow`). Its refusals and its type map are part of its
  contract: refusing more moves work to the host, and mapping more is a claim of parity the conformance
  kit must hold first.
- **Additive — the new package `Fuaran.DB.Conformance`**: `Pin`, `Fixture`, `HostFailure`, `Host`,
  `Verdict`, `FixtureReport`, `Report`, the `Fixtures` module (the seed and the fixtures) and the `Kit`
  module (`version`, `subject`, `expected`, `agrees`, `predicted`, `runFixture`, `runWith`, `run`,
  `counts`, `describe`, the emission). The fixtures are a contract: a fixture removed, or its expected
  answer changed, is a change to what a certified dialect has been shown to agree on, and the emitted set
  in `conformance/` is its executable statement.

Riding the draft (Phase 1903), on the same terms: the connection record. One change is BREAKING in shape and
is recorded as such. It would advance the version on a released slot.

- **Breaking — `ModelSpec` gains `Recordable: string list`** (DECISIONS.md D9.1), the classifications whose
  values a connection record may hold. A full-literal construction stops compiling, and `Recordable = []`
  is the model that marks nothing recordable, which is what every model was before.
- **Additive — the wire**: a `model` node may carry `recordable`, written only when it names a
  classification. A model naming none renders to the bytes it rendered before, so every existing vector is
  unchanged; `ops/08-amend.json` is the new one. A present empty array is refused (`DB-WIRE-WRONG-SHAPE`).
- **Additive — the reading helpers**: `WireDecode` (the strict field readers the model codec already used,
  now public so the session codec reads through the same ones) and `ModelWire.fingerprintJson` and
  `fingerprintOf`.
- **The posture, tightened**: a new rule code, `DB-RECORDABLE-UNDECLARED`.
- **Additive — the new package `Fuaran.DB.Session`** (the surface listed above): the op vocabulary and its
  reducer, the statement hash and capture key, the recording rule, the canonical session wire with its
  reader, the recorder (`Session.start`, `reportSchema`, `request`, `lower`, `guard`, `run`), the reader
  (`account`), the capture and replay (`captures`, `replayExecutor`, `replay`), the export (`Export.wire`,
  `statement`, `pae`, `sign`, `envelope`) and the laws (`StreamLaws.laws`). The corpus gains
  `wire-fixtures/session/`: one op per kind, two worked streams, and nine reader refusals.

Riding the draft (Phase 1907), on the same terms: the model projected per peer. Nothing is BREAKING in
shape; every change is an addition, and the dependency set grows by one released package.

- **Additive — the projection**: `ProjectedModel`, `ProjectionRefusal`, `ProjectionChange` and
  `ProjectionDrift`, and the `ModelProjection` module (`project`, `fault`, `admits`, `code`, `describe`,
  `Version`, `encodeJson`, `encode`, `hash`, `decodeJson`, `decode`, `isBreaking`, `drift`) with its laws
  (`ModelProjection.Laws`: `Case`, `classifications`, `sample`, `verdictTags`, `shapeTags`, `laws`).
- **Additive — the policy**: `Policy.columns`, the column authorisation alone, which `Policy.admit` now
  runs first, and `Policy.level`, how far a grant list reaches a classification. `Policy.admit` admits and
  refuses exactly what it did, in the same order.
- **Additive — the wire**: a second envelope, `modelProjection`, version 1. The corpus gains
  `wire-fixtures/projections/`: three accept vectors and eight refusals. Every existing vector, and the
  emitted `conformance/` set, keeps its bytes.
- **Additive — a dependency**: `Fuaran.DB` now references the released `Fuaran.Core.Conformance` 0.36.0,
  which the provider and the session package already reference, for the laws' generator and adequacy
  guard.

Riding the draft (Phase 1906), on the same terms: the second dialect. Three changes are BREAKING in shape
and recorded as such; each would advance the version on a released slot.

- **Breaking — the `Dialect` record gains `ReadValue: ColumnType -> string -> string`** (DECISIONS.md
  D11.1), how a value of a type is read into the statement: the renderer applies it to every scanned column
  and every parameter marker. Every dialect value must name it; identity keeps a dialect's text unchanged,
  and the SQL Server dialect's text is unchanged.
- **Breaking — `Render.text` changes signature**, from `Dialect -> Relation -> string` to
  `Dialect -> ColumnType list -> Relation -> string`: the statement's parameter types, in ordinal order,
  so each marker is read as its type. `FoldSplit` passes them; the statement's `Parameters` and their
  `Marker` are unchanged.
- **Breaking — `Pin` gains `CodePointOrder`** (D11.3), with its prediction in `Kit.predicted`. A closed
  union gaining a case breaks every exhaustive match.
- **Additive — the new package `Fuaran.DB.Dialect.PostgreSql`**: `PostgreSql.dialect`, its parts (`quote`,
  `marker`, `collation`, `mapType`, `columnType`, `readValue`, `refuses`), and what a host needs to bind
  and read (`parameterValue`, `decodeCell`, `createTable`, `dropTable`, `insertRow`). Its refusals and its
  type map are part of its contract, on the SQL Server dialect's terms.
- **Additive — the conformance set**: the seed gains the table `words` and the bindings `p_private_use`;
  two fixtures, `difference-collation-order` and `difference-code-point-order`, take the set to 64. Every
  existing fixture file, and every existing table's encoding in `seed.json`, keeps its bytes (D11.4).

Riding the draft (Phase 2), on the same terms: a modelled column is a Core field (DECISIONS.md D12).
Its changes are BREAKING in shape and recorded as such; each would advance the version on a released
slot.

- **Breaking — the pins move to `Fuaran.Core.*` 0.37.0 and `Fuaran.Compute.DataFrame` 0.40.0** (D12, the
  closing paragraph). Core's `Schema` is a `Field list`, so every surface here that takes or answers a
  `Schema` (`Model.schemaOf`, `physicalSchemaOf`, `schemas`, `ReportedTable.Columns`, `Statement.schema`,
  `SchemaDelta` in `TableDrift.Drifted`) now carries fields, not `(name, type)` pairs.
- **Breaking — `ColumnSpec` is `{ Field; Physical; Classification }`.** A full-literal construction stops
  compiling; `ColumnSpec.create name physical ty classification` builds the column the old literal did, and
  `c.Name` and `c.Type` still read. Additive beside it: `ColumnSpec.rename`, `retype`, `renameField` and
  `physicalField`.
- **Breaking — `PipelineRefusal` gains `UnitMismatch`, `WireError` gains `BadField` and
  `ProjectionChange` gains `ColumnAmended`.** A closed union gaining a case breaks every exhaustive match.
  The new codes are `DB-WIRE-BAD-FIELD` and, through `Policy.admit`, the pipeline refusal it already
  carried.
- **The posture, tightened — the pipeline check runs the evaluator's unit check** (D12.5): a pipeline
  that combines or compares two different stated units, in a filter, a derive, a join key or a set
  operation, is refused before anything is lowered. A model that states no unit admits exactly what it
  admitted before.
- **Additive — the wire**: a `column` node may carry `unit`, `label`, `description` and `ext` in Core's
  field spelling, each written only when stated, and a reported schema in the connection record carries
  them the same way. A column stating none renders to the bytes it rendered before, so every existing
  vector is unchanged; `ops/09-amend.json` and the reject `column-unit-unreadable` are the new ones. A
  decoder older than this draft refuses a column that states any of them, by name.
- **Additive — drift and the AI surface**: seeding keeps a reported field's metadata; `Drift.check` reports
  a unit, label or description the source states differently through `SchemaDelta.Amended`, and never one
  it does not state; the `tables` read tool names a column's unit, label and description where stated.

Riding the draft (2026-10-24), on the same terms: the pins move to Core 0.40.3 and Compute 0.41.0
(DECISIONS.md D12, the amendment).

- **Breaking — the pins move to `Fuaran.Core.*` 0.40.3 and `Fuaran.Compute.DataFrame` 0.41.0.** Compute's
  `ScalarFn`, which `Construct.Function` and `Scalar.Function` carry, gains `Pow`, `Exp`, `Ln` and `Log10`,
  so an exhaustive match over a construct breaks. The law families answer Core 0.40's `LawResult`, which
  carries `Family`, `Kind`, `Evidence` and `Reached`.
- **The posture, tightened — both dialects refuse `Pow`, `Exp`, `Ln` and `Log10` by name.** A pipeline
  using one lowers the prefix before it and evaluates the rest locally.
- **Additive — the conformance set**: four fixtures, `reach-pow`, `reach-exp`, `reach-ln` and
  `reach-log10`, take the set to 68. Every existing fixture file keeps its bytes.
- **Breaking — `createTable` answers `Result<string, string>`** in both dialects, refusing a column no
  engine type holds exactly by name. A host that sends the text straight to its engine now matches first.
- **Additive — `typeRefusal`** in both dialects: why a column type has no exact engine type. A nanosecond
  timestamp is the one case.
- **The posture, changed — a timestamp's DDL follows its unit** (D12, the second amendment): `datetime2(3)`
  and `(6)`, `timestamp(3)` and `(6)` for milliseconds and microseconds, where every timestamp was
  seconds; a nanosecond timestamp is refused as a column and as a parameter. A seconds timestamp's DDL is
  unchanged.
- **Breaking — `Output` is `{ Alias; Field }`** (D12, the third amendment). A full-literal construction
  stops compiling; `o.Name` and `o.Type` still read, through the field. `Statement.schema` and
  `Statement.toTable` now state each column's unit, so the local suffix re-checks a pushed-down result's
  units.
- **The posture, tightened — `DB-JOIN-KEY-UNIT`**: a declared join whose key columns state different units
  is a model defect. A model that states no unit, or one unit on both sides of each key, is unaffected.
- **The posture, changed — a reported timestamp keeps its unit** (D12, the fourth amendment) in both
  dialects' `columnType`: `datetime2(n)` and `timestamp(n)` read as the coarsest unit holding `n` digits,
  a bare `datetime2` as nanoseconds, a bare `timestamp` as microseconds, `datetime` as milliseconds. Each
  read as seconds before, so a model seeded from such a source sees a retype at its next drift check.
- **The posture, changed — a timestamp value travels at its column's unit**: `parameterValue` binds a
  sub-second timestamp exactly (it threw), and `decodeCell` keeps the engine's fraction at the column's
  unit (it truncated to seconds), refusing a value finer than the unit as a named `TypeError`. Signatures
  are unchanged; a seconds timestamp binds and decodes as before.
- **Breaking — `StatementRecord.Columns` is a `Field list`** (D12, the fifth amendment), where it was
  `(string * ColumnType) list`: the statement's schema, units included. A full-literal construction stops
  compiling; `Field.create name ty` builds the column the old pair did. `Session.replay` now runs the
  recorded suffix's unit check over the recorded units.
- **Additive — the connection record's wire**: a statement's result column is Core's field document and
  may carry `unit`, `label`, `description` and `ext`, each written only when stated. A column stating none
  is written as before, so every existing vector keeps its bytes, and a record written before this draft
  still reads (`session/legacy/`). The new vectors are `session/streams/measured.jsonl` and
  `session/measured/ran.json`. A decoder older than this draft refuses a result column that states any of
  them, by name.

Riding the draft (2026-11-05), on the same terms: the Compute pin moves to 0.43.0 (DECISIONS.md D13).

- **Breaking — the pin moves to `Fuaran.Compute.DataFrame` 0.43.0.** Compute's `Transform` gains `Define`,
  `Fit` and `Predict`, its `ColExpr` gains `Arg`, `Call` and `Interpolate`, and its `EvalError` gains six
  cases, so an exhaustive match over any of them breaks.
- **Breaking — `Construct` gains `Interpolation`**, outside the declared subset; both dialects refuse it
  by name. A closed union gaining a case breaks every exhaustive match.
- **Additive — the conformance set**: `reach-interpolation` takes the set to 69. Every existing fixture file
  keeps its bytes.
- **Additive — `Reads.ofPredictModel`**: the columns a prediction reads from its model's source.
- **The posture, widened and decided (D13)**: the pipeline check and `Policy.admit` admit the new verbs
  and expressions under the rules D13 records — a fit's and a prediction's reads used row by row, a
  prediction's model table checked, policed tables refused as a model, a prediction counted as a join.
  Nothing new lowers.

Riding the draft (Phase 32), on the same terms: the release slot (DECISIONS.md D14).

- **No surface change — the dependency line stays at `Fuaran.Core.*` 0.42.0 and
  `Fuaran.Compute.DataFrame` 0.44.0**, the newest published, now carried by one property per producing
  repository (`FuaranCoreVersion`, `FuaranComputeVersion` in `Directory.Build.props`). A consumer on the
  0.40.2 / 0.43.0 line raises to it before taking this one. The surface guard, rendering all six packages
  packed at the previous head and at this one, reports every surface unchanged, so the change rides.
- **The release slot is 0.1.0.** Nothing is tagged, nothing is on a public feed and no consumer pins it from
  one, so the draft is released under its own number: the first `v0.1.0` tag publishes the six packages
  (`.github/workflows/publish-packages.yml`), and this heading drops DRAFT in that act, not before. A change landing
  between now and the tag rides or advances by the rule above, as any other.
