# Fuaran.DB — decisions (newest first)

## 2027-01-01 — D50: Core is 0.49.2 and Compute 0.55.1, and the two downsampling steps are refused by name until the policy has a rule for each (Phase 139)

Every package here pinned `Fuaran.Core` 0.48.0 and `Fuaran.Compute` 0.54.0. A host that keeps one version of each package
family could not take a package built on a later Core without moving these. Compute 0.55.x adds two steps to its closed
`Transform`, `Lttb` and `EnvelopeBin`, and `DownsampleError` to its closed `EvalError`, so the raise stops at every
exhaustive match: twenty-one of them, in `Fuaran.DB`, the provider and the session.

1. **The lines are `Fuaran.Core.*` 0.49.2 and `Fuaran.Compute.*` 0.55.1, exactly.** Compute 0.55.1 is built on Core 0.49.2,
   so one Core resolves. Its `DataFrame` takes the mathematics at 0.57.1. Later Compute lines exist and are not taken: a
   host's other packages name this one.

2. **Neither step is admitted, and the refusal names it.** Each step keeps rows of its input whole, choosing them by an
   ordering column, a value column and an optional withheld flag. No rule here says what that is to the policy, so a
   default would be a guess about what a subject may learn. `PipelineCheck` refuses the first such step before it walks a
   column, in the pipeline or inside a grouped operand, and every entry of the policy, the projection, template
   registration and the session reaches that check. Behind it, the policy's own walk answers the same refusal at either
   step and states no lineage, and the provider places the boundary there, so no dialect writes one.

3. **The refusal is a new case, `PipelineRefusal.StepNotAdmitted`.** Considered:
   - *`PipelineRefusal.OpenWalk`*, which exists: rejected. It says the walk lost the closed set of columns, which these
     steps do not do, and its remedy tells a caller to project the columns it needs, which would not help.
   - *`PolicyRefusal.NonSafeAggregate`*, which exists: rejected. It governs ad hoc reads of restricted columns only, so a
     row-level read, a registered template and a model check with no subject would have no refusal.
   - *A new case on `PolicyRefusal`*: rejected. The pipeline check and the projection hold no subject and answer
     `PipelineRefusal`; the policy carries that already.
   - *A new case on `PipelineRefusal`* (chosen): one typed refusal, with the step's place and its wire name, that every entry
     carries. It is the case, by the same name and shape, that `0.5.0` used for the two seeded steps (D22) and `0.6.0`
     dropped when D23 ruled on them. It is one more arm for a consumer, in a release that is breaking already.

4. **What admitting either step would need.** A ruling on each of these, as D23 gave for the seeded steps:
   - *Grants.* The ordering, value and withheld columns decide which rows are returned, so each is read row by row; whether
     a column held only in aggregate or as a key may be any of the three.
   - *The group floor.* A bin of few rows returns those rows; whether the floor bounds a bin, and by which count.
   - *Row policies and limits.* A policy's rows are dropped before the step; whether its target count satisfies the closing
     `Limit`, and how a row cap meets a step that reads every row before it chooses.
   - *Lineage.* Whether the rows kept carry their columns' lineage unchanged, the choice itself being a fact about the
     value column.
   - *Lowering.* Neither has a statement that answers the reference's rows; each would run locally, over a whole read.

5. **`evalErrorCode` answers `DownsampleError` as `DB-SESSION-EVAL-DOWNSAMPLEERROR`,** in the form of its neighbours: the
   prefix and the evaluator's own kind in capitals. A test holds all nineteen to that rule.

6. **`Round` follows the reference.** Compute 0.55.0 corrected the evaluator's rounding: it reads the fraction exactly and
   compares it with one half, where it added the half first and rounded the sum. `PostgreSql.dialect` and
   `DuckDb.dialect` spelled the old formula, `sign(x) * floor(abs(x) + 0.5)`, as the reference's own; after the raise a
   lowered `Round` answered 1 at `0.49999999999999994` and the reference 0, measured on DuckDB in process. Both now spell
   `sign(x) * (floor(abs(x)) + CASE WHEN abs(x) - floor(abs(x)) >= 0.5 THEN 1 ELSE 0 END)`, which agrees with the reference at
   every value the test holds, zeros, halves and the odd whole numbers past 2^52 included. Pinning the difference was
   rejected: it is a wrong answer with a right spelling to hand. SQL Server's `ROUND(x, 0)` is its own spelling and is not
   changed; it is not measured at these values, and neither is PostgreSQL's, whose text alone is pinned here.

7. **Versioning.** Breaking, so the minor advances: `0.11.0` is opened ahead of tagged `v0.10.2`. D24's rule holds (a
   raised union in this public surface is a break), and the surface guard, over each of the seven packages packed at the
   raise against the same package at `v0.10.2` from nuget.org, reports `Fuaran.DB`'s new union case as breaking and the
   other six unchanged. The conformance corpus moves its kit stamp and nothing else. The wire corpus is unmoved: its
   session vectors keep the version that wrote each, and every one still reads.

## 2026-12-20 — D49: SQL Server reads a grouped operand's scan as written, and the narrowing stays on the other dialects (Phase 121)

D28 narrowed the scan of a grouped operand by the keys of the relation it joins: in a chain of common table
expressions, `WHERE EXISTS (SELECT 1 FROM <left> WHERE …)` before the operand's grouping, with every chained operand
naming the one filtered left expression. On SQL Server a narrowed read's page reads grew faster than its rows. This
decision withholds the narrowing on that dialect and keeps it everywhere else. The page reads below are the server's
own counts (`SET STATISTICS IO`), summed over every table a statement reads; none is a clock.

1. **The premises.**
   - *Where the narrowing is emitted.* Held: one site, the `Scan` arm of `Render.text` in `Dialect.fs`, reached through
     `trySemiJoinScanPairs` when the statement renders as a chain. The other `EXISTS` there is a semi or anti join's
     own spelling, which is the join and not a narrowing. `Lowering.fs` emits none.
   - *What makes one expression referenced more than once.* Sharpened: the narrowing alone. The filtered left
     expression is named once by the join and once by each chained operand's `EXISTS`, so `K` operands name it `K + 1`
     times. A join whose two sides scan one table renders two subtrees and two expressions; the table is read twice,
     and no expression is shared. SQL Server expands an expression at each reference, so each `EXISTS` re-seeks the
     filtered rows for every operand row it tests: at ten times the rows, under the plan compiled for the first, the
     left table was scanned once per tested row.
   - *That it reproduces.* Held. A synthetic warehouse: a fact table clustered on its day, an event table clustered
     on its entity, three events per fact, two hundred days of history; the read joins one day's facts to three grouped
     operands over the events. Compiled at 1,200 rows and run at 12,000 on the same cached plan, the present text read
     2,959,081 then 291,941,250 pages: ninety-nine times the pages for ten times the rows. With one operand, or with no
     index leading on the entity, it did not reproduce: the reads grew with the rows.

2. **The candidates, each measured on that read at 1,200 and 12,000 rows.**
   - *Read as written* (chosen): 11,611 then 115,371 pages on one plan, ten times the pages for ten times the rows,
     and the fewest pages of every candidate at the smaller day as well. The engine seeks each operand by the join's
     key, through its own index, without being told. With no index leading on the key, the narrowed and the
     unnarrowed reads scanned alike, so in no measured shape did the narrowing read fewer pages on this engine.
   - *Recompile on every run* (`OPTION (RECOMPILE)`): 2,959,075 pages at the smaller day, on a plan compiled for its
     own rows that still re-read the left expression per tested row, and 6,813 at the larger, where the engine chose
     to hash. Rejected: which plan it compiles is the engine's guess on each run, the smaller day still reads
     two hundred and fifty times the pages of reading as written, and it spends a compile per statement.
   - *A hash join* (`OPTION (HASH JOIN)`): refused by the engine, error 8622, no plan for the hinted statement. Forced
     on a simplified read, it scanned the whole operand whatever the day's rows. Rejected.
   - *Distinct keys* (`SELECT DISTINCT` under the `EXISTS`): 79,455 then 1,597,932 pages, twenty times the pages for
     ten times the rows. Rejected: it does not bound the growth, and it reads nearly seven times the pages of reading
     as written at the smaller day.
   - *`IN` over the keys* in place of `EXISTS`: the same plan and the same reads as the present text. Rejected.
   - *Computing the keys once* (a temporary table or a table variable): not one statement, and a read here is one
     statement, one plan and one round trip. Rejected without a measurement.

3. **The form: `Narrowing.withheld`, a property of the dialect, no new field on it.** `UnnarrowedRefusals` is the
   dialect's own `Refuses`, carried inside a subclass of the function type, as D25 carries schema quoting on
   `QuoteIdentifier` and D28 carries the value type map on `MapType`; `Narrowing.narrows` reads it, and `Render.text`
   narrows only where it holds. Every refusal reads as it did. `SqlServer.dialect` withholds; PostgreSQL, DuckDB and
   the reference dialect narrow as before, and their text is unchanged byte for byte. On those engines an expression
   referenced more than once is computed once, so the hazard measured here is not theirs, and this decision moves
   nothing it did not measure. The statement on SQL Server still renders as a chain where it did; it drops one
   expression per grouped operand, and the scan the operand groups is the table as written.

4. **Its proof.** The armed SQL Server leg seeds the warehouse above, clears the procedure cache, runs the read at the
   smaller day then at the larger, asserts from `sys.dm_exec_query_stats` that the second run reused the first's plan,
   and holds the page reads to at most twelve times for ten times the rows; against the D28 text it fails. Text pins
   in `ProviderTests.fs` hold each dialect's statement for a narrowed scan; the Phase 94 differential runs every join
   kind and both floors through the SQL Server, PostgreSQL and reference dialects against the reference, so the unnarrowed reads answer the same rows; and
   the kit gains `operand-left-filtered`, run by every certification leg. The PostgreSQL live leg is not armed where
   this was written and runs in CI; its text does not change.

5. **Versioning.** Additive: `UnnarrowedRefusals` and `Narrowing` are new, and nothing is removed. The SQL Server text
   changes, so its cached plans do: `0.10.2` is opened ahead of tagged `v0.10.1`, and `STABILITY.md` records the
   behaviour.

## 2026-12-20 — D48: the Compute line is 0.54.0, and its mathematics is taken at the line DataFrame names (Phase 120)

Every package here pinned `Fuaran.Compute.DataFrame` and `Fuaran.Compute.PipelineQuery` at 0.53.0. A consumer that
moved its own `DataFrame` pin to 0.54.0 then restored `PipelineQuery` 0.53.0 beside it: two versions of packages one
repository releases together. No public surface moves, so the `0.10.1` draft slot carries it.

1. **The line is `Fuaran.Compute.*` 0.54.0 on `Fuaran.Core.*` 0.48.0.** Read at the decision from nuget.org and from the
   producer's tag: Compute's `v0.54.0` pins Core 0.48.0, so the Core line does not move. Its release record says
   `DataFrame` and `PipelineQuery` move no public surface, and the raise compiled with no error and no warning. The
   surface guard, over each of the seven packages packed at the raise against the same package at `v0.10.0` from
   nuget.org, reports every surface unchanged, so the slot's class stays a patch and the conformance corpus is not
   re-emitted.
2. **The raise brings a second producing repository into the graph.** At 0.54.0 the pinned mathematics left the
   Compute repository: `DataFrame` 0.54.0 names `Fuaran.Compute.Distributions` and `Fuaran.Compute.Regression` at
   0.55.0, published from a repository of their own, and they bring `Fuaran.Compute.Elementary`, `.Solvers` and
   `.LinearAlgebra` at 0.55.0. At 0.53.0 all five came from the Compute repository at 0.53.0. The assets file of every
   project in the solution holds one version per producing repository: Core 0.48.0, Compute 0.54.0, the mathematics
   0.55.0 (`Fuaran.DB.Tests.Released` holds the released `0.6.0` graph, one version per family, as it was built).
3. **The mathematics is not pinned here.** No project references it; it arrives at the version `DataFrame` names. A
   version property with `PackageVersion` items for the five ids pins nothing a restore reads unless transitive
   pinning is on, and transitive pinning was measured: packed at the raise, it adds from 6 (`Fuaran.DB`) to 16 (each
   dialect and the conformance kit) dependencies to every package's nuspec, every transitively pinned Core, Compute
   and FSharp.Core id among them. That widens what a consumer resolves for nothing the graph needs. One property per
   producing repository (D14.1) stays the rule for the repositories this one references; a repository reached only
   through another's package is held to one version by that package, and the assets listing shows it is.

## 2026-12-15 — D47: an int sum past 32 bits is refused whatever step follows it (Phase 111)

The reference totals an int `Sum` in 64 bits and refuses it at the grouping, `sum overflowed int32: <total>`, when a
group's total leaves the 32-bit range, whatever step follows. Every dialect renders an int `Sum` widened (`CAST(sum(x)
AS BIGINT)` on DuckDB, `CAST(sum(x) AS bigint)` on PostgreSQL, `SUM(CAST(x AS bigint))` on SQL Server) and its
`decodeCell` refuses a result cell past 32 bits in the same words (D4.6). So the statement kept the refusal only where
a cell of the sum reached its result. Reproduced at `0.9.0` (tagged `v0.9.0`) before this change, in process over
DuckDB and over the in-memory engine through each dialect's lowering: a filter on the sum or on the key, a sorted
page, a keyless count after a filter, a projection that leaves the sum out, a derive that reads it followed by such a
projection, an inner and a semi join to a table that drops the group, an inner, left, semi and anti join to a grouped
operand holding one, and a second grouping taking a `Min`, a `Count`, a `Max` that hides a sum below -2^31 or a `Sum`
of the sums each answered where the reference refused; so did a read of the sums closed by a limit under the row
ceiling, which asked the engine for the limit's rows alone (D36.1). Breaking in the `0.10.0` draft slot.

1. **The mark.** The lowering marks the output column of an int `Sum` with its grouping's planned step (`Col.Pending`),
   and follows it through a projection that keeps it (renamed or not), a grouping keyed on it, a distinct, a left join
   to a table, and a window (whose output is marked too when it reads a marked column). The planner never removes a
   grouping's aggregate and never moves a filter across a grouping: it fuses a sort and a limit, moves a filter only
   ahead of a sort or a derive, and inserts a projection after a column's last read. Such a projection can leave an
   unread sum out, and the lowering then keeps it local as it keeps any projection that does. The reference as written
   (`PlacementLaws.reference`) is the authority; the planner laws hold the planned pipeline equal to it, refusals
   included, and the lowering walks the planned steps.
2. **What lowers after an int sum, and why.** Over a relation carrying a marked column:

   | Step | Placed | Why |
   |---|---|---|
   | Filter, on the sum or on any other column | locally (`intSumPending`) | it can drop the group past 32 bits |
   | Sort, so a page | locally (`intSumPending`) | the page can leave the group out |
   | Limit no sort orders | locally (`unorderedLimit`, as before) | it never lowered; the row ceiling now reads every group (5) |
   | Projection keeping the sum | lowered, the mark following the rename | every row and the sum reach the result |
   | Projection leaving the sum out | locally (`intSumPending`) | no cell of the sum is read |
   | Derive reading or replacing the sum | locally (`intSumPending`) | the engine would read the 64-bit total, or the column is lost |
   | Derive of another column | lowered | every row and the sum are kept |
   | Grouping keyed on the sum (and on any other mark) | lowered, the key keeping the mark | one row per distinct sum: each sum reaches the result |
   | Grouping that leaves a mark out of its keys (`Min`, `Max`, `Sum`, `Count`, `Mean` over sums, a keyless count) | locally (`intSumPending`) | the second aggregate hides the sum, or reads none |
   | Distinct | lowered | a grouping on every column, the sum among its keys |
   | Window | lowered | every row and column are kept; a window reading the sum is marked too |
   | Left join to a table | lowered | every left row is kept |
   | Inner, semi or anti join to a table | locally (`intSumPending`) | it can drop the group past 32 bits |
   | Any join to a grouped operand carrying an int sum | locally (`operandNotLowered`, naming the sum) | an operand group no left row matches is never read |
   | Pivot, unpivot, a set verb, a model step | locally, by its own refusal | none lowers |

   An int sum as the last step, or followed only by steps that keep it, lowers as before: its statement text is byte
   for byte the text `0.9.0` wrote. A decimal or float sum is not marked, and nothing after one moves.
3. **The refusal.** `Refusal` gains `IntSumPending of step: int * column: string * grouping: int` (tag
   `intSumPending`), last: the step that would lower after the sum, the sum as the rows reaching it name it, and its
   grouping's planned step. Its remedy evaluates the steps after the sum locally, or sums a decimal column to keep
   them in the statement.
4. **No engine-side error, no new statement text.** Nothing is checked inside the statement: a step after the sum
   runs locally over every group's total, where the reference's own evaluator refuses it. *Not taken:* refusing to
   lower an int `Sum` (the sum is the step a database is there to do, and as the last step it is exact); a guard in the
   statement (`CASE WHEN … THEN` an error), which turns the refusal into an engine error in the engine's words; and a
   narrowing cast in the statement, which does the same.
5. **The row ceiling (D36.1, D36.2).** A statement carrying an int sum states it (`Statement.PendingSum`: the column
   and its grouping's step). With steps left after the split it asks for `MaxRows + 1` rows even when the sole step
   left is a literal limit needing fewer (the limit is a parameter, so no text moves), so every group's row is read
   and a sum past 32 bits is refused where it is read. When more than `MaxRows` come back, a row left unread may hold
   that sum, so the read is `RowCapReached` whatever runs after the split: `RowCapReached` gains `Sum: PendingSum
   option`, set with `Step` the grouping and `Verb` `groupBy`, and its sentence names the sum. A read whose groups fit
   under the ceiling is answered as before.
6. **On the record.** `StatementRecord.PendingSum` records it (wire member `pendingSum`, `{"column","step"}`, written
   only when present, D17.5): every existing vector keeps its bytes, a record written before replays as it was
   recorded, and an older reader refuses a record that carries one. `FoldSplit.answerWith` takes it after the cap,
   so `Session.replay` refuses a cut result again.
7. **The in-memory engine.** `ReferenceDialect`'s interpreter totals an int sum in 64 bits, carries it as a 64-bit
   integer through every step inside the statement, and refuses it past 32 bits only where a result cell is read, in
   the words every `decodeCell` uses: a step that drops the row or the column drops the refusal there as in an engine,
   so the laws and the fuzzer see what an engine does.
8. **One refusal, whichever group comes first.** Each evaluator names the first sum past 32 bits it meets, and which
   group an engine meets first turns on the order its rows arrive in, which a relation does not have.
   `PlacementLaws.sameRefusal` holds two such refusals the same; `Kit.agrees`, `Kit.cutFixture` and the cut law use
   it. Every kit fixture holds one such group only, so its emitted refusal names one sum.
9. **The evidence.** `Fixtures.intSums` (`intsum-*`), twenty fixtures each with a control that filters the group out
   first and answers, over four seed tables (`tallies`, `swings`, `spans`, `bands`) and the relation
   `j:tally-band`; and four capped reads (`capped-intsum-*`): a literal limit and a derive with a limit over more
   groups than the ceiling, a read whose groups fit under it, and its control. `PlacementLaws.intSumLaws` draws
   eighteen pipelines over the sampled orders, whose int `big` is 1.5e9 in a third of rows, so a group holding two
   such rows sums past 32 bits: the split answers as the
   reference does, errors included, and, closed by a limit under a ceiling of two or three rows, takes a cut-law
   verdict other than broken; it reaches a refused and an answered sum, capped and not, through every shipped
   dialect over the in-memory engine and against in-process DuckDB. The differential fuzzer draws a second case on
   every third seed: an int sum over the seed's orders (`units`, whose sums pass 32 bits of either sign) followed by
   one such step. The fixtures, the capped reads, the laws and the fuzz cases were run red at `0.9.0` before the
   change.
10. **What else only `decodeCell` refuses.** A decimal sum past the engine's decimal range: the reference adds
    decimals exactly and never refuses one, so the engine's refusal is a refusal where the reference answers, never a
    refusal lost, and it is D4.6's decimal-scale difference. A count past 32 bits: the reference's count is an int over
    an in-memory table, which cannot hold 2^31 rows, so no read reaches it. A windowed int sum: every dialect refuses
    `CumulSum` and `RollingSum` over an int, so none lowers.

*Reopen* (2) if a consumer needs a filter or a page over an int sum in the statement (it would read every group's sum
first); (5) if a consumer needs a read of more groups than the ceiling; all of it if the reference's int sum stops
refusing past 32 bits.

## 2026-12-15 — D46: a 64-bit integer column is declared, read and lowered where it is shown to agree (Phase 109)

Core `0.48.0` adds the 64-bit integer to the column model: `ColumnType.Int64Type` (tag `int64`), `Cell.Int64` and
its vector. Compute `0.53.0` reads it. This entry raises both pins and states, per dialect, what reads and what lowers
over the type. Breaking in the `0.9.0` draft slot, through the dependency and in this package. `ColumnType` and
`Cell` are closed unions that each gained a case, so every exhaustive match a consumer writes over them breaks.
`Refusal` gains `Int64NotLowered of step * form * reason`. `Construct` is unchanged.

1. **What the reference computes.** Read from Compute `0.53.0`:
   - *Comparison:* an int64 compares exactly with an int64, an int or a decimal. Against a float it is a
     `TypeError`: nothing reads an int64 as a float without being asked.
   - *Equality:* in a join key, a grouping key, a set verb and a distinct, an int64 equals only an int64 of the
     same value. An int64 key against an int key matches no row.
   - *Arithmetic:* `Add`, `Sub`, `Mul` and `Mod` are exact and refused past 64 bits. `Div` is refused.
   - *Aggregates:* `Sum` is exact. It refuses with `sum overflowed int64: <exact total>` where a running total
     leaves the range, in row order. `Count` and `CountDistinct` answer an int. `Mean` reads each value at its
     nearest double.
   - *Windows:* `CumulSum` and `RollingSum` are exact, with their own overflow refusal.
   - *Casts:* from an int to an int64 is exact.
2. **The type map.**

   | Dialect | Engine type ↔ `Int64Type` | Left unmapped |
   |---|---|---|
   | DuckDB | `BIGINT` (`INT8`, `LONG`) | `HUGEINT`, which outgrows 64 bits; the unsigned integers |
   | PostgreSQL | `bigint` (`int8`) | |
   | SQL Server | `bigint` (8 bytes in a key) | |

   `decodeCell` answers an int64 for the engine's 64-bit integer, whole. An int column still narrows the engine's
   bigint (an int `Sum`) and refuses past 32 bits, as before. A parameter of the type binds as the driver's own
   64-bit integer, typed as the engine's bigint.
3. **What lowers, on every dialect.**
   - Reads, `IsNull`, sort and page keys, and grouping keys.
   - A distinct (D45: an integer compares as the token does).
   - A declared join on two int64 keys.
   - `Min` and `Max`, which answer an int64. `Count` and `CountDistinct`, which answer an int.
   - Window partition and order keys.

   A comparison over an int64 (with an int, an int64 or a decimal) and a cast of an int to one stay local:
   Compute `0.53.0`'s planner does not yet count either total (`Plan.isTotal`), so the provider's totality check
   refuses them as `mayRefuse`. Each dialect already admits the parameter and the cast from an int, and each
   fixture's rows agree. A planner that counts them total lowers them with no change here.
4. **What stays local, and why.** Each refusal is named, and none is a bare `VerbNotLowered`.
   - `Int64NotLowered`, whatever the dialect:
     - `Add`, `Sub`, `Mul` and `Mod`: "the reference answers int64 arithmetic exactly and refuses a result outside
       the int64 range in its own words, where an engine raises its own error or answers a wider number".
     - `Div`: the reference refuses it; `Cast(float, …)` or `Quotient` states the reading.
     - A comparison with a float or another type: the reference refuses it.
     - A scalar function, `Coalesce`, `Case` and `InList` over an int64: not measured.
     - `Sum`: the reference refuses where a running total leaves the range in row order, even where the whole
       total is back inside it. The fixture `int64-sum-running-total-local` holds the largest value, then 1, then
       the smallest, whose total is 0. A statement's rows carry no order, so no engine is shown to keep that rule.
     - `Mean`: each value is read at its nearest double and summed in the reference's own order.
   - On each engine dialect, a window reading an int64 (`Lag`, `Lead`, `CumulSum`, `RollingSum`, `CumulMax`,
     `CumulMin`, `RollingMean`), refused by name: "not measured". The reference dialect lowers it.
   - A cast from an int64, or to one from anything but an int: `ConstructExcluded Cast`, as before. An exact
     rounding of one, and `Median`, `StdDev`, `First` and `Last`, stay excluded as before.
5. **Keys of two types.** An int key against an int64 key matches no row in the reference, so it must never lower
   as a join that matches.
   - The model rules refuse a relation declared on the two (`DB-JOIN-KEY-TYPE`).
   - The policy refuses an undeclared join (`FDB-PIPE-UNRELATED-JOIN`).
   - A host that skips the rules meets the provider's refusal, `Untyped "join keys … are of two types"`, which
     stays. A test pins it on every dialect, beside the reference's empty answer.

   The route is `Cast(int64, …)` of the int key. The reference matches it. Every dialect admits the cast, but the
   derived key traces to no model column, so the policy refuses the join (`FDB-PIPE-UNRESOLVED-JOIN-KEY`): the
   route does not lower. The route that lowers is a model change: declare the column an int64 at its source.
6. **Nothing changes type under a consumer.** No int64 widens to a float in silence. An int column, an int `Sum`,
   `Count` and `CountDistinct` read as they did. A column an engine reports as a bigint now reads as an int64
   where it read as no column. `Drift` names an int declared over a reported bigint, and the reverse, as a retyped
   column (`Schema.diff`). The model rules admit an int64 wherever they admit an int: as a key, a join key, a
   measure and a fingerprint's change column.
7. **The append.** A key or a serial position may be an int64 (D34 item 3, amended). The kit gains `ticks`, keyed
   by one, with an admitted append at both extremes and past 2^53, and a null key refused.
8. **The wires.** The session record gives the int64 cell its own tag, `{"$type":"int64","v":"<digits>"}`. The
   digits are canonical text: no sign before a positive value, no leading zero, inside the range. The capture key
   spells the value `l:<digits>`. The model wire carries the type by its tag, `int64`. New vectors:
   - `wire-fixtures/ops/13-add.json`, an int64 column;
   - `session/streams/int64.jsonl`, a recorded value past 2^53 and rows at both extremes beside a null;
   - two rejects, a signed digit string and one past the range.

   The session vectors that moved only in `providerVersion` were left as they were.
9. **The evidence.**
   - The kit gains `wide` and `anchors` and 21 fixtures, re-emitted under `conformance/`. The values are past
     32 bits and past 2^53, of both signs, with both extremes and a null.
   - DuckDB runs the fixtures in process. PostgreSQL and SQL Server run them on their armed legs.
   - The differential fuzzer's orders carry an int64 column with the same values, and every third variant adds a
     step over it.
   - The placement sample's orders carry one, drawn from no state, so every other drawn case is as before.
   - The request-text law reads a bound int64 past the 32-bit range as text it must not find.
10. **The two reopen clauses.**
    - *D36 (1), when Core gains a 64-bit integer:* answered, unchanged. The sentinel and the cap stay an int
      parameter. `MaxRows` and a pipeline's `Limit` are ints, so neither passes `Int32.MaxValue`, and the
      conservative read at `Int32.MaxValue` stands.
    - *D34 (3), when Core gains a 64-bit integer:* answered by the amendment to its item 3.

    `proofs/proofs-kit.json` stays at `0.47.1`: the proof kit is pinned apart from the library's pins, and this
    phase leaves it.

*Reopen* (3) when the planner counts a comparison over an int64 total: the comparisons then lower, and each needs a
fixture on every engine leg; (4) when a fixture shows an engine agree with the reference on a construct this item
keeps local.

## 2026-12-14 — D45: a distinct lowers as a grouping on every column, where each column compares as the token does (Phase 107)

D4 left `Distinct` unlowered: the reference's identity is the canonical token, which SQL's does not share, and it was
not measured. This entry measures it column type by column type, lowers a distinct where every column it compares is
one the engine compares as the token does, and names the column where one is not. Breaking, in the `0.9.0` draft slot:
`Construct` gains `Distinct of ColumnType` and `Refusal` gains `DistinctNotLowered of step * column * reason`.

1. **What the reference computes.** Read from `Fuaran.Compute` `0.52.0`: `Distinct` keeps the first row of every
   set of rows whose cells are equal by `cellToken`, in the order they first appear. `GroupBy` partitions on the same
   token in the same order, so a distinct is the grouping keyed by every column, in order, with no aggregate: the
   same rows. That is the route it lowers through: `Relation.Aggregate(input, every column, [], false)`, rendered
   `SELECT … GROUP BY …` with no `HAVING`. It is not keyless, so over no rows SQL answers none, as the reference
   does. No new relation case, and no change to any dialect's rendering, was needed.
2. **The equality rule, per type.** The token is type-tagged (a column holds one type), so the question is whether
   two cells of one column the engine holds equal are the cells the token holds equal.
   - *Integer, boolean, date:* exact on every engine; a date column holds canonical days.
   - *Decimal:* the token is the canonical text, under which `1.50` and `1.5` are one value; the engines compare
     `numeric` / `DECIMAL` by value. The same rule.
   - *Timestamp:* a column holds canonical instants, stored as a second and a fraction; equal instants are equal
     tokens, and the engines compare instants. The same rule.
   - *String:* the token is the exact string. PostgreSQL reads every string column under `COLLATE "C"` and DuckDB
     under `COLLATE "POSIX"`, so equality there is byte equality: the same rule. SQL Server groups under the
     column's collation, which can fold case, and ignores trailing spaces in any collation: **refused**, reason
     "T-SQL compares strings under the column's collation, which can fold case, and ignores trailing spaces, so it
     can keep one row where the reference keeps two".
   - *Float:* the token holds every NaN as one value and `-0.0` as `0.0`; an engine's float equality is its own,
     and which of two equal floats it keeps is too. **Refused on every dialect**, by the provider before a dialect
     is asked (the test `uniqueSets` already uses: a float cannot show rows apart).
   The dialect is asked `Construct.Distinct ty` once per column, in order; the first column refused is the one
   named.
3. **The positions that lower.** Wherever the grouping can stand in the lowered prefix: over a scan, a filter, a
   projection, a derive, a join or a grouping, and under a filter, a grouping, a window or a page. A sort and a
   limit after a distinct lower as the page over it (`Relation.Ordered` over the aggregate); nothing lowers after a
   page, as before. The statement's rows carry no order, so the kit compares a lowered distinct as a bag unless a
   page ends it.
4. **Each refusal.** `Refusal.DistinctNotLowered(step, column, reason)`, tag `distinctNotLowered`, remedy
   `EvaluateInMemory "distinct"`: a float column, with the reason in item 2, and on SQL Server a string column, with
   the dialect's reason. Never a bare `VerbNotLowered`. The distinct and every step after it run locally and answer
   as they did before this entry.
5. **The row cap (D36).** A lowered distinct leaves no step to read across rows, so the cut never reaches it: the
   kit's `capped-distinct` (a projection, a distinct and a limit of three, under a ceiling of three) now agrees,
   where it was refused. A refused distinct still meets the cut by name: `capped-distinct-local`, over a float, is
   refused at the distinct as before.
6. **The evidence.** Twelve kit fixtures (`distinct-*`), over one column and several, with nulls and with rows
   equal in every column, over no rows, before a filter, after a grouping, under a grouping, followed by a page,
   over strings that differ only in white space, and over a float, re-emitted under `conformance/`; each agrees
   with the reference through the reference dialect and the three shipped dialects, and over the in-process DuckDB
   engine. A placement law: a distinct lowers only over columns the engine compares as the reference does, the
   prefix through it equals the reference's, and a refusal names a column that is refused; an engine whose
   grouping keeps every row makes it go red. The differential fuzzer draws a distinct on every fifth seed under
   row-level grants, over repeating columns with nulls, and runs those cases against in-process DuckDB too.
7. **The value lookup (D37.6).** D37 declined `Distinct` for the lookup because no dialect lowered it, and named a
   dialect lowering it as a reason to reopen. Considered, and not taken: the lookup reads a text column, and on SQL
   Server a distinct over a string is refused where `GroupBy([column], [])` lowers. The grouping it uses is the
   same statement on the other engines, so the change would make nothing simpler and the SQL Server read local.
8. **Not changed, and said so.** `GroupBy`'s keys are not held to this rule: the grouping lowers float, decimal and
   timestamp keys on every dialect and string keys on SQL Server without a key-equality test, the last a declared
   pinned difference (the SQL Server collation row). This entry decides the distinct only.

*Reopen* when SQL Server's leg can state a binary collation per column, so its string comparison is the token's;
or when a dialect shows a float equality and representative that are the reference's.

## 2026-12-14 — D44: the bind, the recorder, the session codec and the model encoder hold their expressions and tree to the bounds first (Phase 110)

D43 listed every entry of `Fuaran.DB` and `Fuaran.DB.Provider` with the bound that covers it, and left four rows
reading "none" (item 6): the model encoders, `FoldSplit.bind`, and the entries of `Fuaran.DB.Session` that read a
predicate. Reading the sources again for every public entry of the three packages that walks an expression or a
model tree found more than D43 named: `Recording.redact` and `Recording.redactRules` walk every expression of a
pipeline, `Session.request` redacts the pipeline of a request it has refused (for its size, among other things),
`SessionWire` encodes and decodes pipelines as well as predicates, and the model tree is walked once per level by the
encoder and the decoder. Each recurses once per level or per path, so one nested far enough ends the process. This
entry closes them. Breaking in the `0.9.0` draft slot. The ceilings keep their values, and none is copied: every
walk here is `ExprBounds.check`.

1. **The table, after this entry.** Each row names its bound. D43's table stands for the rows it names and is
   amended only where a row changes.

   | Public entry | Walks | Bound |
   |---|---|---|
   | `FoldSplit.bind` | Compute's `substitute`, `substituteListParams`, `substituteNow` over each step's expressions | `Reads.require`, first: `ExprBoundsException` (was none; D43 6b). `lower` binds an admitted pipeline, which admission held (D35), through the same substitution without the second walk |
   | `ModelWire.encodeNodeJson`, `encodeStateJson`, `encodeOpJson`, `encodeNode`, `encodeState`, `encodeOp`, `streamWitness.Encode` | `encodeExpr` (Compute) over a row policy's predicate; the tree, once per level | `ExprBounds.require` per predicate: `ExprBoundsException`; the tree held to `ModelWire.maxTreeLevels` first: `ModelTreeBoundsException` (was none; D43 6a) |
   | `ModelWire.decodeNodeJson`, `decodeStateJson`, `decodeOpJson`, `decodeNode`, `decodeState`, `decodeOp`, `streamWitness.Decode` | the tree, once per level of nesting | a node more than `maxTreeLevels` levels down is `WireError.WrongShape` (`DB-WIRE-WRONG-SHAPE`) at its path, before it is read (was none for a `JVal`); the predicate as D43 |
   | `Recording.reads` | `Reads.ofExpr` over an applied predicate and the model's declared one | `ExprBounds.require` first: `ExprBoundsException` (was none; D43 6c) |
   | `Recording.redactExpr`, `redact`, `redactRules` | each expression of a pipeline or an applied rule | `ExprBounds.check` per expression, first: one past the bounds is replaced whole by one `withheld:N` slot, counted once (was none; D43 6c) |
   | `SessionWire.encodeOpJson`, `encodeOp`, `write`, `streamWitness.Encode`; `ReplayVerifier.encode`, `encodeJson` | `encodeExpr` and `encodeTransform` (Compute) over a recorded predicate and every pipeline an op carries | `ExprBounds.require` and `Reads.require` first: `ExprBoundsException` (was none) |
   | `SessionWire.decodeOpJson`, `decodeOp`, `read`, `streamWitness.Decode`; `ReplayVerifier.decodeJson`, `decode`, `decodeStatement` | `decodeExpr` and `decodeTransform` (Compute) over a predicate, and over each step of every pipeline an op or a bundle carries | the document first (`ExprBounds.expressionDocumentWithin`, `stepDocumentWithin`), then the decoded expressions: `WireError.BadExpression` (`DB-WIRE-BAD-EXPRESSION`) at the predicate's or the step's path (was none for a `JVal`) |
   | `Session.request`, `requestWith`, `requestWithMode`, `requestWithLedger`, `lower`, `run` | the request's pipeline, to admit it and to record it | admission holds it (D35) before any walk; the record is written through `Recording.redact` and `SessionWire`, held as above |
   | `ReplayVerifier.ofSession`, `verify`, `verifyDetailed` | the admitted pipeline, `Pipeline.hash` (Compute), `Recording.reads` | admission first (D35), the session's admitted pipeline having passed it |
   | `Reads.ofExpr`, `Reads.ofStep`, `Reads.ofPredictModel`; `Model.*` readers, `ModelOps.apply`, `AiTools` over a tree | the expression, whole; the tree, once per level | none, by contract: a caller holds the expression first, and the reducer admits only a tree the grammar allows. The caller-side check and its test: `ModelRules.check`, the pipeline check, admission and template registration (D43's tests), `Recording.reads` and `FoldSplit.bind` (this entry's); and a deeper `ModelOps.apply` add is `IllegalChild`, so a state the reducer reaches never nests past `maxTreeLevels` (test `a tree the reducer builds never nests past the ceiling: a deeper add is refused as an illegal child`) |

2. **Where there is no error channel, a named exception; where there is one, a typed answer.** The encoders return a
   value and `streamWitness.Encode` is a `string`-returning field of Core's witness record, so a typed answer would
   change nine signatures and could not change the last. `FoldSplit.bind` returns the pipeline, and
   `Recording.reads` the classifications, and a partial answer would misstate what was read. Each raises
   `ExprBoundsException` (`Bound` names the ceiling crossed; the message names the entry) or, for the tree,
   `ModelTreeBoundsException` (`Levels`). The decoders answer `WireError`, an existing case with an existing code.
   No signature changes; the exceptions are the additions.

3. **`bind` holds the pipeline it is given, not what the substitution makes of it, and the sources show why that
   bounds the result.** Compute `0.52.0` (identical to `0.51.0` in these functions) rewrites a `Param` and a `Now` to
   a literal in the same place, an `InParam(x, n)` to `InList(x, items)` with `x` and every item one level below the
   list, and an `InterpolateParam` to an `Interpolate` whose knots are data. No rewrite adds a level; the nodes an
   expression gains are exactly the items of the lists the caller binds, which a node ceiling then holds where the
   lowering holds it (D27), as it did. A test builds each form at the nesting ceiling, binds a 5000-item list, and
   asserts that no level is gained and that the nodes gained are the items: a Compute release that changes either
   turns it red. Holding the result as well would move a refusal the lowering already makes, from the lowering to
   the bind, for a long list.

4. **The recorder withholds what it cannot walk.** A request is recorded whether it was admitted or refused, and a
   request refused for its size is the one whose expression is past the bounds. The record keeps its shape and loses
   the expression: `Recording.redact` replaces an expression past the bounds by one `withheld:N` slot, so no literal
   in it survives, the count says one value was withheld, and the ops written are within the bounds the codec holds.
   An expression within the bounds is redacted as before, literal by literal. `Recording.reads` has nothing to
   withhold, so it raises: a request the policy admitted carries only predicates it held.

5. **The session codec holds what it writes and what it reads.** A recorded predicate or step past the bounds cannot
   be written (`ExprBoundsException`) and is not read (`BadExpression`). A stream written before this entry that
   carries a refused request's expression past the bounds, which `Recording.redact` kept whole, no longer reads, the
   same break D43 made for a model; a stream within the bounds, which is every stream a request the policy admitted
   writes, reads back the same bytes. The `wire-fixtures/session/` vectors are unchanged. A step's document is held to the
   expression document's levels plus eight for the wrappers a step opens, and to sixty-four expressions' worth of
   values, since a step carries any number of expressions and the ceiling is for the walk, not the count.

6. **The model tree.** `ModelWire.maxTreeLevels` is the deepest tree the containment grammar admits, read from
   `ModelNode.allowedChildren` (a model, its source, its table, its column: four). A tree the reducer builds is never
   deeper, so the decode refuses at a node past it, `WireError.WrongShape` (`DB-WIRE-WRONG-SHAPE`), and the encoders
   raise; a document a model could not have written is the only thing refused. The width of a level is not bounded:
   it is output the host asked for, and costs what its text costs.

7. **Measured, and the test stack.** Compute's expression decoder takes one frame per level of its document, and the
   document ceiling is 196 levels (the widest form opens three per expression level). That is a bound, but a large
   frame: a chain of one hundred `not` levels, within the ceiling, overflowed the 256 KiB thread the D43 tests use, so
   the tests of a document within the ceiling run on the test's own stack, and those past it on the small one. A host
   that decodes on a stack smaller than the runtime's default should hold its documents tighter than the ceiling.

8. **Wording.** `Policy.describe` for `ExpressionTooLarge` takes its clause from `ExprBounds.past`, as the pipeline
   refusal does, so a node ceiling reads "is reaching more than 1024 nodes" where it read "reaches more than 1024
   nodes". No code changes. `ExprBounds.pastBoundsDetail` is the one wording of a wire refusal for size, used by both codecs.

9. **Not closed here.** Compute's own walkers (fuaran-core#807): every call into one from this package, `Plan.explain`,
   `DataFrame.resolveUnits`, `Transform.substitute*`, `Pipeline.hash`, `encodeExpr`, `decodeExpr` and `decodeTransform`, is made
   after the bound. The statement's own relation, which grows with the number of steps a pipeline has rather than
   with an expression, is not an expression walk and is not held here.

10. **Tests.** Each runs on a thread with a 256 KiB stack unless item 7 says otherwise, over an expression 100 000
    levels deep built without recursion, or a shared DAG of 2^60 paths, or a model tree 100 000 levels deep:
    the bind over every step kind that carries an expression, with and without bindings; every encoder; every
    decode entry by `JVal` and by text; `Recording.redactExpr`, `redact`, `redactRules` and `reads`; a refused
    request recorded, written and read back; `ReplayVerifier.verify`, `encode` and `decodeJson`.
    Each of the bind, the recorder, the step decode and the encoder, run with its guard removed, ended the process with a stack overflow.
    An expression and a tree at their
    ceilings round-trip, and a request within the bounds is recorded as before.

## 2026-12-14 — D43: every public entry that walks an expression holds it to the bounds first (Phase 108)

D35 put `ExprBounds` (64 levels, 1024 nodes counted per path) in front of admission and named two paths it left
outside it (item 4 there): the pipeline check called directly, and template registration. Reading the sources for
every public entry that walks an expression found two more in `Fuaran.DB`, the model rules and the wire decode. Each
walk recurses once per level of an expression, so one nested far enough ends the process, and nothing a caller does
catches a stack overflow. This entry closes the four, and lists every entry of `Fuaran.DB` and `Fuaran.DB.Provider`
with the bound that covers it. Breaking in the `0.9.0` draft slot. The ceilings keep their values.

1. **The audit, and the bound that covers each entry.**

   | Public entry | Walks an expression through | Bound |
   |---|---|---|
   | `PipelineCheck.check`, `PipelineCheck.checkWith` | `Reads.ofStep`, `DataFrame.resolveUnits` (Compute) | `PipelineCheck.withinBounds`, first (this entry); was none |
   | `Policy.admit`, `admitWith`, `admitMode`, `admitWithMode`, `Policy.columns` | the pipeline check, `exprLins`, `deriveUses`, `ColExpr.substitute` | `PipelineCheck.withinBounds` before the pipeline check (D35); `PolicyFloor.bound` for each row-policy predicate before it is substituted into (D35) |
   | `ModelProjection.admits` | `Policy.columnsWithheld` | the same `withinBounds`, through `authorise` (D35) |
   | `ValueLookup.admit` | `Policy.admit` over a pipeline of literals | as `Policy.admit` |
   | `TemplateRegistry.registerWith`, `register` | `PipelineQuery.check` (Compute), then the pipeline check | `PipelineCheck.withinBounds` before the first call into Compute (this entry); was none |
   | `TemplateRegistry.admit`, `dispatch` | Compute's `dispatch` substitution over a registered template, then `Policy.admitWithMode` | the template was held at registration (this entry), the bound pipeline again by admission (D35) |
   | `ModelRules.check`, `ModelRules.registry` | `Reads.ofExpr` over each row policy's predicate | `ExprBounds.check` per predicate, before `Reads.ofExpr` (this entry); was none. It is the only rule that reads a predicate |
   | `ModelWire.decodeNodeJson`, `decodeStateJson`, `decodeOpJson`, `decodeNode`, `decodeState`, `decodeOp`, `streamWitness.Decode` | `DataFrameCodec.decodeExpr` (Compute) over a row policy's predicate | the document and the decoded expression, item 4 below (this entry); was none for a `JVal` |
   | `FoldSplit.lower`, `FoldSplit.explain` | the lowering | `Admitted`, which only `Policy.admit*` constructs (D35), and the lowering's own check of each expression (D27) |
   | `ModelWire.encodeNodeJson`, `encodeStateJson`, `encodeOpJson`, `encodeNode`, `encodeState`, `encodeOp`, `streamWitness.Encode` | `DataFrameCodec.encodeExpr` (Compute) over a row policy's predicate | **none**; see item 6 |
   | `Reads.ofExpr`, `Reads.ofStep`, `Reads.ofPredictModel` | the expression, whole | **none, by contract**: public readers a caller holds to `ExprBounds.check` first; every caller in `Fuaran.DB` and `Fuaran.DB.Provider` does, and `Reads.ofExpr` says so |
   | `FoldSplit.bind` (`Fuaran.DB.Provider`) | `Transform.substitute`, `substituteListParams`, `substituteNow` (Compute) | **none**; see item 6 |

   `ExprBounds.check` holds at most 65 frames and makes at most 1025 visits whatever it is given, so it is the only
   walk of an expression an entry may make before it has held the expression to the bounds. `ExprBounds.children`,
   `Reads.exprsOf` and `Reads.operandOf` do not recurse. `AiTools`, `Append`, `Drift` and `Fingerprint` read no
   expression: a row policy is described by its name.

2. **One walker, one refusal per layer.** `PipelineCheck.withinBounds` (internal) is the one walk of a pipeline's
   expressions against the ceilings: each written step's, each grouped operand's at the step that joins it, counted
   from 1. It replaces `PolicyAdmit.withinExprBounds`, which is removed. Admission, the pipeline check and template
   registration each call it, and each answers in its own union: `PolicyRefusal.ExpressionTooLarge` (`DB-EXPR-BOUND`),
   `PipelineRefusal.ExpressionTooLarge` (`FDB-PIPE-EXPR-BOUND`) and `TemplateRegistrationError.ExpressionTooLarge`.
   Admission still asks before the pipeline check, so a request refused for size before this entry is refused for
   size after it, with the same case, the same site, the same ceiling and the same code; a test pins it over every
   admission entry, on a small thread stack.

3. **The pipeline check refuses for size before it reads any step.** An expression past the bounds at step 3 is
   refused ahead of an unknown column at step 1: the first walk that recurses through an expression is the first
   step's read, so the bound cannot wait for the step.

4. **The wire decode.** Read from `Fuaran.Compute` `0.51.0` and `Fuaran.Core` `0.47.1`: `decodeExpr` recurses once
   per level of its document and checks nothing, and the text reader caps a document at 512 levels of nesting
   (`Json.defaultMaxDepth`), a limit a `JVal` handed to `decodeNodeJson` never meets. Nothing in this package bounded
   a decoded predicate. Two things matter. A document is held first: at most `3 * 64 + 4` levels (an expression opens
   at most three per level of its own, in a `Case`) and `16 * 1024` values counted per path, so a document sharing one
   sub-document at every level is stopped as an expression is. And the decoded expression is held after: the variadic
   `and` / `or` of three JSON levels folds into a tree as deep as it is wide, so a document within every JSON limit
   decodes to one 5000 levels deep. Either refusal is `WireError.BadExpression` at `<path>.predicate`
   (`DB-WIRE-BAD-EXPRESSION`), a case and a code that already exist. A model written before this entry whose
   predicate passed 64 levels no longer decodes; admission refused a pipeline over its table, so it was never read.
   The rule below reports the same predicate where a model was built in code.

5. **The model rules.** `DB-POLICY-EXPR-BOUND` is one defect per row policy past the bounds, at the policy node and
   related to its table, and the policy is not read: `DB-POLICY-COLUMN` is silent about it, since the columns it names
   are unknown. `ModelRules.codes` lists it.

6. **Not closed here, and why (closed by D44, which amends this table).** (a) `ModelWire.encode*` returns a value, with no error channel, so a typed answer
   would change every signature; a predicate past the bounds reaches an encoder only from a model built in code, since
   the decode refuses it and the reducer adds none. (b) `FoldSplit.bind` is public and takes any pipeline; its file is
   another phase's. (c) `Fuaran.DB.Session`, a separate package, holds three: `Recording.redactExpr`, `Recording.reads`
   (`Reads.ofExpr` over an applied predicate) and `SessionWire`'s decode of a recorded predicate through
   `decodeExpr`. Each is reported to the owner of its file and none is changed here. Compute's own walkers are
   fuaran-core#807's; every call into one made from this package is after the bound.

7. **Tests.** Each runs on a thread with a 256 KiB stack, over an expression 100 000 levels deep built without
   recursion, or a shared DAG of 2^60 paths: the pipeline check and every step kind that carries an expression, a
   grouped operand, template registration, the model rules, every `JVal` and text decode entry. Written first, each
   ended the test process with a stack overflow.

## 2026-12-14 — D42: an instant's day and a calendar truncation lower, with the reference's week kept local (Phase 99)

D27.8 left `Cast(DateType, Timestamp _)` excluded at lowering, because the reference refused it, and the algebra
had no calendar truncation. `Fuaran.Compute` `0.52.0` makes the cast total and adds `ScalarFn.DateTrunc`; this
entry lowers both where each dialect computes what the reference does. Breaking, in the `0.9.0` draft slot, by the
upstream union alone: `ScalarFn` gains `DateTrunc`, and every exhaustive match over it (the dialects' `refuses` and
`render`, `Policy.deriveUses`) decides the new case. No type of this repository changes shape.

1. **What the reference computes.** Read from `Fuaran.Compute` `0.52.0`. `Cast(DateType, x)` over a timestamp
   answers its UTC calendar day, `floor(epochSecond / 86400)`, at any unit of the timestamp; no zone is read.
   `ApplyFn(DateTrunc, [unit; x])` answers a date: the first day of `x`'s year, quarter, month or week, or `x`'s own
   day, for the units `year`, `quarter`, `month`, `week` and `day`, compared byte for byte. A week begins on the
   Monday on or before the day. `x` is a date or a timestamp, read at its UTC day first. A null `x` answers null
   for any unit. The week of `0000-01-01` and `0000-01-02` is refused (`OverflowError`), since its Monday falls
   before the first representable day.

2. **What the planner admits.** `Plan.isTotal` admits the cast over a timestamp, and a truncation only with a
   literal unit among `year`, `quarter`, `month` and `day` over a date or a timestamp, or over a null operand. A
   week over a present operand is not total, so the lowering stops there with `MayRefuse`, as it stops at any
   step that may refuse, and the week runs locally in every dialect. The provider excludes by name
   (`Construct.Function DateTrunc`) a unit that is not one of the five literals: a parameter, a column, a
   misspelling, a different case. The unit rides as a statement parameter, as every literal does.

3. **Each dialect.**

   | | DuckDB | PostgreSQL | SQL Server |
   |---|---|---|---|
   | an instant's day | `CAST(x AS DATE)` | `CAST(x AS date)` | `CAST(x AS date)` |
   | a truncation | `CAST(date_trunc(unit, CAST(x AS TIMESTAMP)) AS DATE)` | `CAST(date_trunc(unit, CAST(x AS timestamp)) AS date)` | a `CASE` over `UNICODE(unit)`, one branch per unit |

   Every engine column for an instant is a zoneless timestamp holding UTC (D27), so a cast to a date is its UTC
   day, and `date_trunc` over a zoneless timestamp reads no session time zone. SQL Server's `DATETRUNC` is not the
   route: it needs SQL Server 2022 and takes its unit as a keyword, which a parameter cannot supply, and its week
   follows the session's `DATEFIRST`. Its branches are built from `DATEFROMPARTS` over the operand's `YEAR` and
   `MONTH` (the quarter's month is `(MONTH(x) - 1) / 3 * 3 + 1`), and the day is a cast. The branch reads the
   unit's first code point, which differs between the five units, so the statement spells no unit (the
   request-text law; a branch on the word itself put `'quarter'` in the text and the fuzzer's seed `750023` went
   red). A week has no branch: it reaches the statement only over a null, and a `CASE` no branch matches is null,
   as the reference's answer is.

4. **The week, measured.** DuckDB's `date_trunc('week', …)` begins on the Monday, as the reference's does: a test
   runs it in process over every day of the calendar table and compares each with `DataFrame.evalExprInRow`. The
   week still stays local, because the planner does not admit it; should it, DuckDB and PostgreSQL (whose
   `date_trunc` week is the ISO week, Monday first) need no change, and SQL Server needs a branch of its own.

5. **What shows it.** The kit gains a table, `calendar`, of nine rows: a leap day, the last second of a year and the
   first of the next, a quarter's last day beside the next quarter's first instant, the day before the epoch, a
   Sunday and a Monday, the epoch itself, a day in 1900, and nulls; the millisecond column holds an instant within a
   millisecond or half a second of midnight. Ten fixtures: the cast, each unit over a date, over a second and over a
   millisecond instant, a grouping by month and by quarter, a truncation and a cast in a filter, a compound operand,
   and the week, which runs locally. Every fixture agrees in memory under all three dialects' lowerings and the
   reference dialect, and in process on DuckDB (161 fixtures, 160 agreed and one differing as pinned, the
   `CodePointOrder` fixture). The differential fuzzer draws the cast, and a truncation by quarter, year, month and
   week, over its temporal profile.

6. **What no live engine has confirmed.** DuckDB runs every fixture and the week in process. The PostgreSQL and SQL
   Server legs are Pending here (no server configured): their admission rests on the documented cast and
   `date_trunc` semantics, on `DATEFROMPARTS`, and on the reference-engine runs of their lowerings, as D39 and D41
   admitted on Pending legs. An armed leg runs the same fixtures.

7. **Policy.** `Policy.deriveUses` classes `DateTrunc` with `DatePart`: the derived column carries its operand's
   class. A row-level grant derives and groups by every unit; an aggregate-only operand reaches no result through
   its truncation (`DB-GRANT-AGGREGATE-ONLY`), nor a keyed one (`DB-GRANT-KEY-IN-RESULT`).

8. **What it closes.** D27.8's exclusion: the pin that held the cast refused is replaced by the parity tests above.
   D31.4's note of the ordinal timestamp comparison: `0.52.0` compares two timestamps as instants, so the fuzzer's
   timestamps again start on a whole second beside its fractions. D7's table gains a `DateTrunc` row, pinned.

9. **Not in this decision.** `DatePart` and `DateDiffDays`, which stay refused as D27 records
   (`difference-date-truncation`); a cast to a timestamp, which every dialect still refuses by name; a week in SQL.

## 2026-12-14 — D41: an exact quotient lowers where the engine's route rounds it once, at the scale and under the mode the reference names (Phase 105)

D15 and D27 left `Quotient` and `Rounded` outside the declared subset: the lowering mapped each to
`Construct.Rounding mode` and stopped the statement there, and every dialect refused it, so a pipeline with an
exact quotient ran locally from that step. This entry lowers the quotient where a dialect has a route that rounds
the exact quotient once, as the reference does. Breaking, in the `0.9.0` draft slot: `Construct.Rounding` gains the
scale, the operands' types and the places written beneath it (`Rounding of mode * scale * operands * places`), and
`Scalar` gains `Rounding of Construct * Scalar list`.

1. **What the reference computes.** Read from `Fuaran.Compute` `0.51.0` (`DecimalArith`). The operands are ints or
   decimals, an int promoted; a float operand is refused by name. A null operand answers null, and so does a zero
   divisor. The scale is a literal or a named parameter, and must lie in `0 .. 1000`, or the step is refused. The
   quotient is computed exactly by long division and rounded once, from the remainder, under the mode: `HalfEven`,
   `HalfUp` (a tie away from zero), `HalfDown` (a tie toward zero), `Up` (away from zero), `Down` (toward zero),
   `Ceiling` and `Floor`. `Rounded(x, r)` quantizes one value, which is its quotient by one. A scale given by a
   parameter is bound before lowering (`FoldSplit.bind`); one left unbound is named, `UnboundParam(step, name)`, and
   the step stays local.

2. **What the engines compute.** No engine's own decimal division is the reference's.
   - DuckDB `1.5.6`, measured in process: `/` over decimals answers a `DOUBLE`, and so does `//`. Over `HUGEINT`,
     `//` truncates toward zero, `%` takes the dividend's sign, and both answer null over a zero divisor; an
     overflow raises. `round` on a decimal rounds a tie away from zero, and `round_even` answers a `DOUBLE`.
   - PostgreSQL, documented (no server here): `numeric` `/` answers at a scale its own rule chooses and rounds a
     tie away from zero there. `div` truncates toward zero and `mod` takes the dividend's sign, both exact at any
     scale.
   - SQL Server, documented (no server here): a decimal quotient's scale follows its own rule, cut to as few as six
     places at precision 38, and rounded. Integer division stops at `bigint`, which a `decimal(38, 10)` operand
     scaled to an integer outgrows.

   An engine quotient followed by a rounding to the named scale can therefore round twice, and is never the route.

3. **The route.** Integer division over the operands scaled to integers (`ExactRounding`, in the provider, with no
   engine spelling): the dividend `n` and the divisor `d` scaled so that `n / d` is the answer times `10^scale`;
   `q`, the quotient truncated toward zero; `r`, the remainder. `q` moves one away from zero where the mode rounds
   past it: never under `Down`; where `r <> 0` under `Up`; where `r <> 0` and the signs of `n` and `d` agree under
   `Ceiling`, or differ under `Floor`; and under the half modes by comparing `|r|` with `|d| - |r|` (at least, for
   `HalfUp`; more than, for `HalfDown`; more than, or equal with `q` odd, for `HalfEven`), so twice the remainder is
   never computed. The integer is read back at the scale. Each quotient is one correlated scalar subquery, so each
   operand is read once; a compound operand is bound as a derived column first, as an amplifying operand is.
   `Rounded` takes the same route with a divisor of one.

4. **Each dialect.**

   | | DuckDB | PostgreSQL | SQL Server |
   |---|---|---|---|
   | integers | `HUGEINT` | `numeric` | refused |
   | division | `//` and `%` | `div` and `mod` | |
   | zero divisor | null from `//` and `%` | `NULLIF(divisor, 0)` | |
   | modes | all seven | all seven | none |
   | scale | `0 .. 10` | `0 .. 1000` | |
   | read back | `CAST(.. AS DECIMAL(38, 0)) * 0.0..1`, as `DECIMAL(38, 10)` | `* 0.0..1` | |

   DuckDB holds an exact decimal as `DECIMAL(38, 10)`, so it refuses by name a scale above ten and a decimal value
   written to more than ten places anywhere beneath the quotient. `Construct.Rounding` carries those places, counted
   before the operands are bound, so the refusal sees a literal inside a compound operand. Each decimal operand is
   read at ten places as a `HUGEINT`, its integer and fractional parts converted apart so no conversion rounds. An
   operand the statement computed to more places, from an earlier step the quotient cannot see, raises (`error`)
   rather than being rounded. `HUGEINT` holds about `1.7·10^38`: a dividend whose ten-place integer times
   `10^scale` passes it, roughly a magnitude of `1.7·10^(28 - scale)`, raises, and so does an answer past
   `DECIMAL(38, 10)`. The engine raises where the reference answers, which the kit reports, and never answers
   otherwise. PostgreSQL's `numeric` holds 131072 digits before the point and 16383 after, so every scale the
   reference admits fits. SQL Server refuses every mode by name, the reason naming it, until an armed engine shows a
   route that rounds once.

5. **What shows it.** The kit gains a table, `ratios`, and fourteen fixtures. Seven, one per mode, divide decimals
   that tie at two places, one rounding down and one up under half-even, with their negatives, a third, an exact
   quotient, zero and null divisors, a null dividend and a quotient of seventeen integer digits; beside them, ints
   that tie at no places. The rest cover an int over a decimal, a scale given by a parameter, a value rounded alone,
   a compound operand, a quotient in a filter, and the two DuckDB refuses by name.
   `difference-decimal-scale-on-division` now lowers on DuckDB and PostgreSQL and records SQL Server's refusal. The
   quotient law (`PlacementLaws.quotientLaws`) draws seven templates under each mode at none to three places and at
   eleven, over the placement sample: a quotient, lowered or refused, answers as the reference's over the same rows.
   Its falsifier, an engine that rounds under another mode, goes red. The law holds through every shipped dialect's
   lowering over the reference engine, and against DuckDB in process over 245 cases, every rounding under every
   template. A DuckDB route forced to one mode turned that in-process law red when tried by hand. The differential
   fuzzer gains a quotient on every other variant of its row-level profiles, each mode in turn over the boundary
   amounts and the ids divided by the boundary rates. Only there: the SafeAggregate floors read the `agg` column
   through an aggregate alone. D7's table gains a `Rounding` row, pinned.

6. **What no live engine has confirmed.** DuckDB runs every fixture, the law and the raise above in process. The
   PostgreSQL and SQL Server legs are Pending here (no server configured). PostgreSQL's admission rests on the
   documented `div`, `mod` and `numeric` semantics and on the reference-engine runs of its lowering, as D34.7 and
   D39 admitted on Pending legs; the rounding step is the same text DuckDB runs. An armed leg runs the same
   fixtures. SQL Server admits nothing here, so nothing there is unconfirmed.

7. **Not in this decision.** A SQL Server route; a DuckDB scale above ten, which needs an exact type wider than its
   decimal. Reading a DuckDB decimal past the digits a .NET decimal holds is a separate hazard of the decoder
   (`DuckDb.decodeCell`), not of the quotient: the fixtures keep their answers inside it.

## 2026-12-14 — D40: an append-only table is created from its model, a key violation is a typed conflict, and a stream is read by pipelines (Phase 101)

D34.1 left three things to this phase: creating the table an append-only model declares, telling a key violation from
any other failure, and reading an append-only table back. Each is the narrowest form that serves a stream store
(Phase 102). Breaking, in the `0.9.0` draft slot.

1. **Creation, from the model alone.** `Append.table` answers the table a model holds, marks append-only and keys
   with columns that resolve (`AppendTable`, constructed by it alone), or the first of `DB-WRITE-TABLE-UNKNOWN`,
   `DB-WRITE-NOT-APPEND-ONLY` and `DB-WRITE-UNKEYED`; `Append.admit` now reaches those three through it, in the
   same order. `Write.create` lowers an `AppendTable` to a `CreateStatement { Text; Form }`: every column of the
   table in model order, each in the engine type its column type maps to, the key's columns `NOT NULL`, and the
   declared key as the primary key, in key order. Nothing else is created: no table the model does not mark, no
   index, no default. Creating a table is a host's administrative act and admits no `Writer`: it creates an empty
   table and writes no classified value. The dialect spells it through a new record field, `RenderCreate`, handed
   the table as `SchemaTables.quoteTable` names it and the form, and may refuse by name (`WriteRefusal.CreateRefused`,
   `DB-WRITE-DIALECT-REFUSES`). Idempotent where the engine allows: PostgreSQL and DuckDB write `CREATE TABLE IF
   NOT EXISTS`; T-SQL has no such clause, so SQL Server's creation runs under `IF OBJECT_ID(N'<table>', N'U') IS
   NULL`. A table that exists under the name with another shape is left as it is; altering or dropping a table is
   not here.
2. **SQL Server's key, spelled to hold the model's equality.** `nvarchar(max)` cannot be a key column, so a string
   key column is `nvarchar(256)`; a longer key value fails at the engine as a failure, not a conflict. Every
   string column of a created table declares `COLLATE Latin1_General_100_BIN2`, so two keys the model calls
   different are never one key to the engine, whatever the database's default collation folds. A key whose
   columns can hold more than 900 bytes, SQL Server's limit on a clustered key, is refused by name (two string key
   columns are 1024 bytes). A column no engine type holds exactly is refused as the seeding helper already
   refused it (`typeRefusal`), in every dialect. PostgreSQL compares a key by bytes under any deterministic
   collation and DuckDB by bytes always, so neither declares one.
3. **The conflict: a classifier, not a second executor.** The read path's `Execute: Statement -> Result<Cell list
   list, string>` (and the conformance `Host`'s) is unchanged. A host reads its driver's error into an
   `EngineError { Code; Message }`, the engine's own code as text, and `Write.classify dialect statement error`
   answers `WriteFailure.Conflict(table, code)` (`DB-WRITE-CONFLICT`) when the code is one of the dialect's
   `KeyConflictCodes`, a second new record field, and `WriteFailure.Failed error` (`DB-WRITE-FAILED`) otherwise.
   `Write.run dialect execute statement` composes a host's `WriteStatement -> Result<int, EngineError>` with it.
   The codes: PostgreSQL SQLSTATE `23505` (`unique_violation`); SQL Server error numbers `2627` (a primary key or
   unique constraint) and `2601` (a duplicate key in a unique index); DuckDB the driver's error type `Constraint`,
   which covers every constraint the engine keeps, and a table `Write.create` makes keeps only its key and its
   key's `NOT NULL`, a null key being refused before any statement exists. The reference keeps no key and names no
   code. A conflict wrote nothing: the append is one `INSERT`, which each engine applies whole or not at all. Two
   rows of one append at the same key reach the engine and come back as the same conflict.
4. **The reads are pipelines, with no new op.** A stream's rows from one sequence to another and rows across
   streams after a position are each a filter, a sort and a literal limit (the policy requires a bounding limit to
   be a literal), admitted by the existing check and lowered whole: one statement, no suffix, no `RowCap`, so the
   row ceiling of D36 never cuts them. `StreamFixtures.streamRead` and `feedRead` write them over a store model
   whose table carries a `position` beside its key `(stream, sequence)`; which positions a reader may be served
   safely across writers is Phase 102's.
5. **Conformance.** `StreamFixtures.run` takes a dialect and a `StreamHost` (the read host, and a drop, a create, an
   append and a catalogue read of the primary key) through the table's life: created twice, its key read from the
   engine's `information_schema` and compared with the model's, five rows appended, an append at a taken key
   answered as the conflict with the row count unchanged, and both reads compared with the reference's answer.
   DuckDB runs it in process on every run, with a falsifier (a dialect naming no conflict code) that turns the
   conflict step red; the PostgreSQL and SQL Server legs run it when armed and are Pending at this decision.
   `conformance/streams/scenario.json` pins each dialect's creation, conflict codes, append texts and read texts.

*Not taken:* a second executor shape for writes on the session. The session records reads; a write executor there
would put a write on a record that has no place for one, and a classifier gives a host the conflict with no new
seam. Matching an engine's message text, which is not a contract of any engine.

*Reopen* (2) if a consumer needs string keys longer than 256 characters on SQL Server; (3) if DuckDB's driver
distinguishes a key violation from other constraints by code; (1) for altering or dropping a table, which is a new
decision.

## 2026-12-14 — D39: a window lowers where its order is shown total and the engine computes the function as the reference does (Phase 104)

D4 left `Window` unlowered: the recipe did not lower it, and its frame is order-sensitive. A window therefore ran
locally over every row its statement returned, and since D36 a window left after the split over a capped statement is
refused with `DB-ROW-CAP-REACHED`. This entry reopens D4's `Window` line for the windows below. Breaking, in the
`0.9.0` draft slot: `Construct` gains `Window`, `Relation` gains `Window`, and `Refusal` gains `WindowNotLowered`.

1. **What the reference computes.** Read from `Fuaran.Compute` `0.51.0` (`DataFrame.windowStep`). Rows are partitioned
   by the partition keys, nulls included as one key, and sorted stably by the order keys, nulls last in either
   direction, so rows that tie on every order key stay in the order they reached the step. `RowNumber`, `NTile`,
   `Lag`, `Lead`, `CumulSum`, `CumulMax`, `CumulMin`, `RollingSum` and `RollingMean` read the rows in that order, so
   their answer depends on how ties fall. `Rank` (the dense rank, kept for compatibility), `DenseRank` and
   `CompetitionRank` read only the order keys' values: a tied block shares one rank wherever its rows fall. `CumulSum`
   over an integer or float column is a float added row by row from `0.0`, present at every row, so a prefix of
   nulls answers `0.0`, not null; over a decimal column it is an exact decimal from zero. `RollingSum` and
   `RollingMean` read the row and the two before it, present values only, and answer null when there are none.
   `CumulMax` and `CumulMin` answer null until a value is read.

2. **The order rule.** SQL leaves the order of tied rows to the engine, so a function whose answer depends on how
   ties fall lowers only when no two rows of its input share its partition and order values. The lowering shows
   that from the statement, never from the data: some set of the input's columns that no two rows share must lie
   among the partition and order columns. Such sets come from a table's declared key (D34), followed through
   filters, pages, earlier windows, renames, pass-through derives, semi and anti joins, and inner and left joins
   whose right side is unique on its join keys; from a grouping's keys; and, for a keyless grouping, the empty
   set, since it answers one row at most. A float column never shows rows apart. The three ranks need no such set.
   A window outside the rule is refused before the dialect is asked: `WindowNotLowered(step, fn, reason)`
   (`windowNotLowered`) names the function and the reason, and the window runs locally as before. `NTile` is refused
   the same way: its bucket count is a value, and a window's form binds no parameter for one. A window that lowers
   leaves no step after the split, so D36's refusal does not arise for it; a refused one is in the suffix and meets
   D36 as before.

3. **The seam.** `Construct.Window(fn, reads, partition, order)` carries the function, the type of the column it
   reads (none for the row number, the ranks and the bucket number), the partition keys' types and the order keys'
   types with their directions; `Dialect.Refuses` answers it and `Dialect.RenderFunction` spells the call from its
   operands (the column read, then the partition, then the order keys). `WindowOperands.split` takes the operands
   apart, and `WindowOperands.frame` is the reference's frame: `ROWS BETWEEN UNBOUNDED PRECEDING AND CURRENT ROW` for
   the running functions, `ROWS BETWEEN 2 PRECEDING AND CURRENT ROW` for the rolling ones. `Relation.Window` is one
   `SELECT` over its input, adding one column, so a window over a grouping, a filter after a window and a window over
   an earlier window each nest. No semi join is pushed beneath a window.

4. **Each dialect, each function.** The three shipped dialects answer alike, except where SQL Server's collation
   enters.

   | Function | DuckDB | PostgreSQL | SQL Server | Reason when refused |
   |---|---|---|---|---|
   | `RowNumber` | `row_number()` | `row_number()` | `ROW_NUMBER()` | |
   | `Rank`, `DenseRank` | `dense_rank()` | `dense_rank()` | `DENSE_RANK()` | |
   | `CompetitionRank` | `rank()` | `rank()` | `RANK()` | |
   | `Lag`, `Lead` | `lag`, `lead` | `lag`, `lead` | `LAG`, `LEAD` | |
   | `CumulSum` over a decimal | `COALESCE(sum(..) OVER (..), 0)` | as DuckDB | `COALESCE(SUM(..) OVER (..), 0)` | |
   | `RollingSum` over a decimal | `sum` over the rolling frame | as DuckDB | `SUM` over the rolling frame | |
   | `CumulSum`, `RollingSum` over an integer or a float | refused | refused | refused | the reference totals them in floating point, row by row, where the engine sums a frame exactly or in its own order |
   | `CumulMax`, `CumulMin` over an integer, a decimal or a date | `max`, `min` over the running frame | as DuckDB | `MAX`, `MIN` | |
   | `CumulMax`, `CumulMin` over another type | refused | refused | refused | not measured |
   | `RollingMean` | refused | refused | refused | the reference averages in floating point, summed in its own order; not measured |
   | `NTile` | refused by the provider (2) | | | |
   | any function, a string order key | refused | refused | refused | the engine orders strings by code point (DuckDB, PostgreSQL under `C`) or under the column's collation (SQL Server), where the reference orders them by UTF-16 code unit (D11.3) |
   | any function, a string partition key | lowers | lowers | refused | SQL Server compares strings under the column's collation, which can fold case |
   | any function, a timestamp order key | lowers | lowers | lowers | |

   Order keys are written nulls last: `NULLS LAST` in DuckDB and PostgreSQL, and a null flag ahead of each key in
   SQL Server, which sorts nulls first. A window with no order key is written `OVER ()`, or with `ORDER BY (SELECT
   NULL)` in SQL Server, whose ranking and offset functions require an order; the order rule admits it only over a
   keyless grouping's one row, or for a rank, under which every row is a peer.

5. **What shows it.** The reference dialect computes a window over its input's rows taken in reverse, so it breaks
   every tie the other way from the reference: a window lowered over an order that is not total answers differently
   there. The window laws (`PlacementLaws.windowLaws`) draw windows over the placement sample: a lowered or refused
   window answers as the reference does, and a window whose answer depends on ties is lowered only over input rows
   that never tie on its partition and order, read from the rows its input statement returns. Each has a falsifier.
   The kit gains a keyed table, `series`, and eighteen fixtures: each admitted function over ties and nulls in the
   order key, nulls leading a partition, a partition keyed by null and one of a single row; a window over a grouping,
   one filtered after, and one over no rows; the bucket number, run locally; and one fixture reaching each window a
   dialect refuses. *Amended 2026-12-14:* `series` gains a millisecond timestamp, `at`, and two fixtures order a
   window by it (a competition rank, and a row number descending then by `id`) over a tie, a null and a whole second
   beside a fraction of it, so the timestamp order key is measured rather than admitted on the Sort ordering alone.
   The differential fuzzer gains windows under row-level grants (the SafeAggregate normal form
   admits none): after a keyed grouping, ordered by its keys; after a keyless one; and ranks over ties and nulls.
   DuckDB runs every fixture in process. The PostgreSQL and SQL Server legs are Pending here (no server configured):
   their admissions rest on each engine's documented window semantics and on the reference-engine runs of their
   lowerings, as D34.7 admitted appends on Pending legs, and an armed leg runs the same fixtures.

6. **Not in this decision.** `Pivot`, `Unpivot`, `Distinct` and the set operations still do not lower (D4). A
   whole-partition total, a frame other than the reference's, and a rolling mean wait for a fixture that shows an
   engine agreeing.

## 2026-12-13 — D38: the warehouse legs, through the shipped dialect values, and none of them run (Phase 38)

Azure Synapse and a Microsoft Fabric warehouse speak T-SQL, and Amazon Redshift descends from PostgreSQL, so the two
shipped dialects may reach all three with a few named refusals and no new package. That is a hypothesis. The second
dialect existed to find what the first had left in the provider (D11), which is the reason not to assume this one.
The phase allows three outcomes per engine: the shipped value certifies as it stands; a variant value beside it in
the same package certifies, differing only in spellings and in refusals it adds by name; or the engine needs a
dialect of its own, recorded as a finding with its evidence. The kit decides which. Tests only: no package surface
moves.

1. **No warehouse was run.** None was provisioned for the phase, and provisioning one is the operator's act. So no
   dialect is certified against any warehouse, no variant value exists, no refusal is added, no separate dialect is
   called for, and none of the three outcomes is chosen for any engine. Every README row says "not run". *Reopen*
   at the first armed run, Synapse first (operator ruling 2026-11-16), Redshift second, Fabric third.
2. **Three legs, on the two engine legs' pattern, in a test file of their own** (`WarehouseTests.fs`).
   `FUARAN_DB_SYNAPSE` and `FUARAN_DB_FABRIC` arm the kit through `SqlServer.dialect`; `FUARAN_DB_REDSHIFT` arms it
   through `PostgreSql.dialect`. Without its variable each leg is a Pending test and a printed line, never a
   failure, so the gate is green on a machine with no warehouse. A test holds both directions: a leg is Pending for
   an unset or empty variable, and is the armed list, built without connecting, for a set one. Armed, each runs
   four tests: it names the engine that answered; it runs the kit and prints every fixture's verdict, the step
   count the engine ran and where the boundary fell, failing on any fixture that differs unexpectedly; it runs
   the capped fixtures (`Kit.runCapped`, D36) as a test of their own, failing on any capped read answered over a
   cut set of rows; and it runs the write fixtures. Each difference an armed run prints is then classified by hand
   as a spelling a variant value carries, a refusal by name through `Refuses`, or something beyond what a variant
   can express. The SQL Server leg's staged shapes, timestamp round-trip, second-schema read, plan check and
   falsifier are not carried: the phase asks for the kit, and each of those can follow once a first run shows that
   the kit seeds at all.
3. **A warehouse is not given a database per run.** The engine legs create a database and drop it. A dedicated
   SQL pool is itself a database, a warehouse endpoint is commonly handed out as one database with no right to
   create another, and the PostgreSQL leg's database options are PostgreSQL's own. So a T-SQL leg runs in the
   database the connection string names. Before it seeds, it refuses to start if that database already holds,
   in the caller's default schema, a table of the kit's or of the write ledger's: the leg replaces those tables,
   and must never replace one it did not create. It drops every table it seeded afterwards. The Redshift leg
   creates a schema for the run, sets its connection's `search_path` to it, and drops it afterwards, so it needs
   no right over any table outside that schema.
4. **Which engine answered is stated, and a run certifies only that one.** A T-SQL leg reads
   `SERVERPROPERTY('EngineEdition')` and names 6 as a dedicated SQL pool and 11 as a serverless SQL pool or a
   Fabric warehouse, which share the number. Any other edition is named "another T-SQL endpoint" with its number,
   and a run against it certifies that endpoint, not a warehouse. Beside the class it reports the product
   version, the edition, the database's collation and `@@VERSION`, each as `unreported` where the endpoint does
   not answer it. The two numbers come from the vendor's documentation and no live run has confirmed them here.
   The Redshift leg reports `version()`, which names the Redshift build.
5. **The write fixtures run on a warehouse, as a test of their own** (D34). The phase came before the write, and
   a warehouse may refuse the shape D34.5 lowers to, a parameterised multi-row `INSERT`, or ceilings other than
   the 1000 rows and 2098 parameters `SqlServer.dialect` refuses past. Run apart from the read kit, a refused
   append is its own finding and does not hide the read result. Whether any of the three engines admits the shape
   is not known, because nothing was run.
6. **Redshift is reached with the driver the PostgreSQL leg uses.** Npgsql 10 marks its Redshift compatibility
   mode obsolete, as doing nothing, and the build refuses the obsolete member. So the leg opens a plain,
   unpooled connection. If an armed run fails at connect on Npgsql's catalog type loading, the remedy is the
   data source builder's `ConfigureTypeLoading` with `EnableTypeLoading(false)`, a change to the test host and
   not to the dialect.
7. **Fabric: `SqlDialectVariant.FabricWarehouse` is not minted.** The name came with the leg's request; no
   `SqlDialectVariant` type exists in this repository, and with no run there is nothing for one to say. The four
   differences the request named are open questions for an armed run, not findings. They are `datetime2`
   precision (the type map already writes microseconds as `datetime2(6)`, refuses nanoseconds, and writes
   `datetime2(0)` and `datetime2(3)` for the coarser units), collations, `decimal(38, 10)`, and date-predicate
   pruning over Delta and Parquet storage. Pruning decides what a statement costs, not what it answers, so the
   kit cannot certify it.
8. **When a variant is the outcome**, it is a value in the existing dialect package beside the shipped one, a
   test holds the shipped value's text and answers against its own engine unchanged, and the ship provides
   `impl=Fuaran.DB.Provider.Dialect:<the variant's name>`. When a separate dialect is the outcome, the finding is
   recorded here with the differences that forced it, and the package is not started in the same phase.

## 2026-12-13 — D37: a named value resolves to its stored spelling, by a lookup the model declares per column (Phase 39)

A question names things, and the pipeline that answers it binds each value as the source stores it. A model writing
the pipeline does not know the spelling; it guesses, and a guess that matches nothing returns an empty answer that
reads as a true zero. No read tool can answer "which values does this column hold", because no package here opens a
connection, so the lookup is a request the host runs like any other. A value list is a disclosure — the names in a
customer column are personal data with no figure beside them — so it is declared per column and off unless stated.
Breaking in the `0.9.0` draft slot.

1. **A node of its own, not a member of the column.** `lookup` is a leaf a `table` may hold (`LookupSpec { Name;
   ColumnId; MaxValues }`), naming its column by id as D34's `key` does. A member of `ColumnSpec` was considered and
   declined: every consumer that constructs a column specification by record would break (this repository's own
   suites and the conformance kit construct many), where a node kind breaks only exhaustive matches over
   `NodeKind`, which D2.1 makes deliberate. As a node it is added, amended and retired by the op vocabulary D2.3
   already has, the AI-tools policy can single it out (rule 6), the projection drops it per peer as a node (rule 3),
   and a model declaring none keeps its wire bytes. New rule codes: `DB-LOOKUP-COLUMN` (not a column of its own
   table), `DB-LOOKUP-TYPE` (not a string column: a search text matches text), `DB-LOOKUP-BOUND` (`MaxValues`
   below one) and `DB-LOOKUP-REPEATED` (two declarations of one column).
2. **The phase's rule against "a classification the model marks as never row-readable" is not built: the model
   marks no such thing.** `ModelSpec` declares the classifications and the recordable ones; how far a subject reads
   a classification is the subject's grant, never the model's. The row-level gate is therefore the policy's (rule
   4) and the projection's (rule 3). A model-wide ceiling on grant levels would be a new policy concept, read by
   admission and by the proofs of D30, and is its own decision.
3. **The projection carries a declaration only for a peer reading its column row by row.** A peer holding the
   column's classification in aggregate or as a key is not told the lookup exists, so two models differing only in
   such a declaration project to the same bytes for it (D10's property).
4. **The request: model, column and search text to a pipeline or a named refusal** (`ValueLookup`). `build` reads
   the model alone: the table and column by model name, a declaration of the column (`DB-LOOKUP-UNDECLARED`
   naming the declared columns otherwise), a text column, and a bound — the declaration's `MaxValues`, tightened to
   one fewer than the row ceiling the model and the table declare, refused as `DB-LOOKUP-NO-BOUND` below one. The
   pipeline is `Filter(match)`, `GroupBy([column], [])`, `Sort [column ascending]`, `Limit(bound + 1)`: the column's
   distinct values and no aggregate, so the lookup returns values and no counts, and one row past the bound tells a
   full list from a cut one. `Distinct` was declined for the grouping because no dialect lowers it; a grouping on
   one key lowers everywhere. `answer` reads the rows back: the first `Bound` values, and `Truncated` when there was
   one more.
5. **Policy: a row-level grant, the row policies, the limits — as any request.** `authorise` refuses a subject that
   does not read the column's classification at `RowLevel` by name (`DB-LOOKUP-NOT-ROW-LEVEL`, naming the level it
   holds). Of D30's lattice only `RowLevel` may read a column's stored values: `Aggregate` returns them only inside
   an aggregate and `Keyed` never returns them (D18). `admit` then admits the pipeline through `Policy.admit`, ad
   hoc, so the table's row policies wrap it as its first step, its cost limits hold — including the grouping cap,
   which must admit one key (`DB-COST-GROUP-KEYS` otherwise) — and the policy refuses an aggregate-only or keyed
   subject on its own terms besides. A host that records passes `Lookup.Table` and `Lookup.Pipeline` to its
   session after `build` and `authorise`; the session admits and records it as it does any request, and a search
   text over an unrecordable classification is a redacted literal on the record.
6. **The matching question.** The lookup offers `Exact`, `Prefix` and `Contains` (`LookupMatch`), each reading the
   text literally: the reference compares strings, and no dialect that lowers one spells a pattern. PostgreSQL
   lowers all three (`=`, `starts_with`, `strpos(…) > 0`) under the `C` collation; DuckDB all three (`=`,
   `starts_with`, `contains`) under `POSIX`; SQL Server lowers `Exact` only, as `=` under the column's collation,
   and refuses `StartsWith` and `Contains` as it always has (D8), since its `LIKE` reads wildcards and matches under
   the column's collation. No escaped-`LIKE` lowering is added: it could not be certified here, the SQL Server leg
   being unarmed. Each dialect's README records its comparisons and collation. **Where a comparison does not
   lower, the lookup is refused, never answered** (`placed`, `DB-LOOKUP-NOT-LOWERED`): a statement is capped at
   the row ceiling (D27.1), so a match or grouping left to the local suffix would run over a list the cap may have
   cut and could miss a value while reading as complete. The rule is that the local suffix is empty — the statement
   carries the whole lookup — and `answer` asks it again, so no truncated list is answered.
7. **The surface.** The AI-tools `tables` tool states a declared column's `lookup` bound and describes the request
   in its description; the op catalogue is model ops, so the request is described there and not as an op. The
   write policy puts an op adding or amending a lookup up for approval, since it decides a disclosure, and denies
   a bound below one as a payload fault.

*Reopen* (2) when a model-side ceiling on grant levels is decided; (6) when the SQL Server leg is armed and an
escaped `LIKE` under a stated binary collation can be certified, or when a dialect lowers `Distinct`.

## 2026-12-13 — D36: a statement with steps left asks one row past the row ceiling, and an answer is never read across a cut (Phase 103)

D27.1 capped every admitted statement at `MaxRows`, wrapping a statement that stopped at an unordered limit or an
early fold-split boundary in an unordered `Ordered(form, [], MaxRows, 0)`. The cap is right for the rows that cross
the wire, but the steps left after the split then ran over whatever the engine returned, and nothing said whether
that was all the rows. The policy requires a bounding `Limit` of at most `MaxRows` with only non-growing steps after
it (D27, `Policy.Limits`), so a cut arises exactly when that limit is in the local suffix and the statement's rows
outnumber the cap. Reproduced at `0.9.0`-draft before this change, in process over the reference engine, on a
1,000-row table under `MaxRows = 100`: a running sum after a sort, a running sum before one (ascending and descending),
a distinct (86 values, answered as fewer) and a pivot each answered over the first 100 rows the statement returned
and disagreed with the reference over the whole table; only the control, a sort and limit that lower whole, agreed.
Breaking in the `0.9.0` draft slot. D27.1 is amended in place.

1. **The sentinel.** With steps left after the split, the statement asks for `MaxRows + 1` rows and states `MaxRows`
   as its `RowCap`; a result longer than `RowCap` was cut. A statement that already ends in a page has its bound
   limit clamped to `MaxRows + 1` (so a page within the cap is unchanged), and the wrap of D27.1 asks for
   `MaxRows + 1`, or `max 0 n + max 0 offset` when the sole step left is a literal `Limit(n, offset)` needing fewer.
   With nothing left after the split, the statement is byte-identical to before and states no cap: the policy's
   bounding limit lowered, so no row is cut. The limit is a parameter in every dialect, so no text moves. At
   `Int32.MaxValue` the sentinel cannot be asked for in an `int` parameter; the statement asks for `Int32.MaxValue`
   and states one less as its cap, so a result of exactly `Int32.MaxValue` rows reads as cut, the conservative side.
   *Amended 2026-12-15 (D47.5):* a statement carrying an int sum asks for `MaxRows + 1` even when the sole step left
   is a literal limit needing fewer, so every group's row is read.
2. **The one reader of a cut result.** `FoldSplit.answer` reads the rows and runs the steps left. Within the cap it
   is `Statement.toTable` then `finish`. Over it, the first `MaxRows` rows are kept, and the answer is given
   (`Answer.TrimmedAt = Some MaxRows`) only when every step before the suffix's first `Limit` works row by row (a
   filter, a projection, a derive, a definition), every step after it keeps every row (a projection, a derive, a
   definition), and the rows kept leave the limit `offset + n` rows to read; with no limit left, every row kept must
   survive. Otherwise it is `Unanswered.RowCapReached { MaxRows; Step; Verb }` (`DB-ROW-CAP-REACHED`), naming the
   first step that reads across rows (by its planned index and the verb `FoldSplit.describe` uses), or the limit the
   rows kept could not fill. A trimmed answer is one the whole result also gives: an unordered limit may keep any
   `n` of the rows, and after a lowered page the rows kept are a prefix of its order. `Statement.toTable` refuses a
   result longer than `RowCap`, so a reader that does not know of the cut cannot hand one back, and
   `FoldSplit.acrossRows` names the offending step before anything runs. The remedies the refusal states are the two
   there are: raise the declared row limit, or reduce the rows before that step with steps that lower.
   *Amended 2026-12-15 (D47.5):* a cut result of a statement carrying an int sum is `RowCapReached` whatever runs
   after the split, with `Sum` naming it, `Step` its grouping and `Verb` `groupBy`; `acrossRows` names that grouping.
3. **Exact, and conservative where exactness would need the cut rows.** Every step the rule refuses reads across
   rows or can multiply or bring in rows (a join, an unpivot, a union); a filter after the closing limit, or a sort
   after it, is refused too, though over a full pick it would be sound, so that a trimmed answer is checkable row
   for row (below). A trimmed answer reads only the rows kept, so a row the reference would refuse to evaluate among
   the cut rows is never met, as an engine's own `LIMIT` never meets it either. *Amended 2026-12-15 (D47.5):* the
   exception is an int sum the statement carries, which the reference refuses wherever its group lies: a trim could
   hide it, so a cut is refused. *Confirmed 2026-12-15:* a trim still answers past any other row the reference would
   refuse. The rows it gives are right; the price is that one read may answer or refuse as the engine orders its rows.
   This covers a refusal one row raises on its own. A derived column whose type the rows decide together is not
   covered: an int column coalesced to a float is a float over the whole read and may be an int over the rows kept, and
   a column mixing a string and an int is refused only where both are read. The law below still calls a trim that
   differs from the whole read that way broken, and the reader does not yet refuse one.
4. **The law, at every engine the gate reaches.** `PlacementLaws.cutVerdict` judges a read over more rows than its
   cap against the reference over the whole table: the same answer as a bag when nothing was cut, a trim with as
   many rows as the reference answers (at most `MaxRows`) each one a row the whole read keeps before its closing
   limit, or a refusal by name, and a refusal only when rows were cut. `PlacementLaws.cutLaws` runs it over the
   sampled placement cases closed by a limit and admitted under a ceiling of two or three rows, through every
   shipped dialect's lowering, and must reach all three outcomes; a falsifier engine that drops a row turns it red.
   The kit's capped reads (`Fixtures.capped` under `Fixtures.cappedModel`, run by `Kit.runCapped`, neither in
   `Fixtures.all` nor emitted) take the law against the in-memory interpreter, in-process DuckDB, and the SQL Server
   and PostgreSQL legs when armed (Pending at this decision). The differential fuzzer moves each case above a cap of
   two or three rows and accepts the law's verdicts, never a wrong table. *Amended 2026-12-14:* when nothing was
   cut and the split's boundary is a closing limit no sort ordered (`Refusal.UnorderedLimit`), the law takes the
   same answer as a trim does (as many rows as the reference answers, each one the whole read keeps before that
   limit) rather than the reference's bag, since that limit may keep any `n` rows; a lowered window ordering the
   statement's rows made the stricter reading fail on a correct answer. *Amended 2026-12-15 (D47):* the same holds
   for a closing limit left after other steps with no sort among them, as an int sum's local suffix leaves one, and
   holds only where no sort orders the rows that limit reads: none before it in the suffix, and no lowered page in the
   statement's form (an ordering with keys, under the unordered cap and steps that keep each row in place). After a
   lowered page (`Sort; Limit 10; Derive; Limit 3`) the rows arrive in the page's order and the limit keeps its first
   rows, so any others are a wrong answer, and the law reads the reference's bag. A falsifier in `ProviderTests`
   hands such a read the page's rows in another order and must see it broken. *Amended 2026-12-15 (3 above):* where
   the reference refuses a row as it runs the steps left after the split, a trim is held to the rows the reference
   does not refuse (as many as the closing limit asks, each one such a row), where before the law called every such
   trim broken. The suite's own seed never drew one; seeds 7 and 43 do, and are pinned.
5. **On the record.** `StatementRecord.RowCap` records the cap (wire member `rowCap`, written only when present), so
   a `Returned` count above it records the cut; the rows recorded are the rows returned, the sentinel included. A
   refused run is `Failed` with `DB-ROW-CAP-REACHED` (`RunFailure.RowCapReached`). `Session.replay` reads the
   captured rows through `FoldSplit.answerWith` and reaches a trim's digest again, or `ReplayVerdict.Refused` for a
   refusal it reproduces; a record claiming an answer the replay refuses diverges. `VerificationBundle.TrimmedAt`
   states a trim (predicate member `trimmedAt`, written only when present), and `ReplayVerifier.verify` reads the
   snapshot through `FoldSplit.answer` and refuses a bundle whose trim differs. Each new member follows D17.5: every
   existing vector keeps its bytes, and an older reader refuses a stream or bundle that records one.

*Not taken:* a flag on the result (answer over the cut rows and mark the table "possibly incomplete"). A flag is
advisory: every consumer would have to read it, a figure computed from a running sum or a distinct over a cut set is
wrong rather than incomplete, and the cost of refusing is one of two remedies the caller controls. A typed refusal,
with the trim reserved for the case where the answer is provably one the whole result gives, keeps the rule that no
answer is read across a cut. D37.6 reaches the same rule for the lookup from the other side: a lookup is refused
unless the statement carries all of it, so its statement states no cap and this decision never applies to it.

*Reopen* (3) if a consumer needs a post-limit sort or filter over a cut result; (1) when Core gains a 64-bit integer.

## 2026-12-13 — D35: admission holds every expression to the lowering's depth and node ceilings (Phase 98)

D27 gave the SQL lowering two ceilings on an expression, 64 levels of nesting and 1024 nodes, walked so
that a shared-reference DAG is stopped in at most 1024 visits. Admission had none, and it runs first: the
pipeline check (`Reads.ofExpr`, `DataFrame.resolveUnits`), the lineage walk (`exprLins`), the derive
classification (`deriveUses`) and the row-policy substitution (`ColExpr.substitute`) each recurse through
an expression whole, once per path. An expression is a tree on the wire, but a host building one in code
can share a sub-expression, and forty levels of a node naming its child twice is 2^40 paths: measured
before this change, `Policy.columns` over such a derive gave no answer within ten seconds, and a 65-level
chain was admitted only for the lowering to refuse it. Breaking in the `0.9.0` draft slot.

1. **One bounded walk, in the domain.** `ExprBounds.check` (`Exprs.fs`) visits a node per path, asks the
   depth (root = level 1) before it counts the node, and stops at the first ceiling crossed, answering
   `ExprBound.Depth 64` or `ExprBound.Nodes 1024`. It holds at most 65 frames and makes at most 1025
   visits whatever it is given, so a 100 000-level chain or a 2^60-path DAG is answered without a deep
   stack. `ExprBounds.maxDepth` and `maxNodes` equal `Lowering.maxExprDepth` and `maxExprNodes`, and a
   test pins the two pairs equal, so admission never admits what the lowering then refuses for size.
   `ExprBounds.children` is the one closed statement of an expression's sub-expressions; `Reads.ofExpr`
   now reads through it.
2. **Every entry point, before the first unbounded walk.** `PolicyRefusal.ExpressionTooLarge(site, bound)`
   (`"DB-EXPR-BOUND"`) is answered right after the grants-held check and before the pipeline check, for
   every expression a written step carries (`Reads.exprsOf`: a filter's predicate, a derive's expression,
   a definition's body, a fit's or a prediction's terms and offset, a clustering's features) at
   `ExprSite.Step n`, and for every expression of a grouped operand at the step that brings it in. A row
   policy's predicate is checked where admission first reads one, before the subject's attributes are
   substituted into it, at `ExprSite.RowPolicy(table, policy)`. The ceilings are per expression, as the
   lowering's are, so the work is linear in the pipeline as written.
3. **Fail-closed, with a rewrite as the remedy.** The rule reads no subject attribute. Its remedy is a
   `RewritePipeline`: split a step's expression across `Derive` steps (or share no sub-expression); for a
   row policy, a pipeline that does not bring its table in, the model's predicate being the model
   author's to fix.
4. **Not covered here.** `PipelineCheck.check` / `checkWith` called directly, and so
   `TemplateRegistry.registerWith`, still walk an expression unbounded before admission is asked; the
   template registry's dispatch is covered, because it admits through `Policy.admitWithMode`.

## 2026-12-13 — D34: one write, an append to a table the model declares append-only under a key (Phase 100)

**Decided by the operator, 2026-12-12.** The domain's design made its first version read-only and called a write
vocabulary a later, separate decision (D1.3 records it as "read-only first"; the design numbers it D12). It is
amended for exactly one write: appending rows to a table the model declares append-only under a declared key. The
rest of that ruling stands. This is the narrowest write there could be: one statement, which holds no transaction
open across a boundary. Breaking, so `<Version>` advances to `0.9.0`.

1. **What is writable: one op, append rows to one table, and nothing else.** No update, no delete, no upsert, no
   general write vocabulary, and no transaction held across statements. A program that reads, decides and then
   writes is still a bounded program the host runs, not something this library admits as one act. Creating a
   table, a typed refusal for an append that collides with a stored key, and reading an append-only table back by
   its key are not here (Phase 101); a stream store over this write is not here either (Phase 102). Until Phase
   101, a host creates the table with its own DDL, and an append that collides with a stored key fails at the
   engine, as the host's failure, not as a code of this library.
2. **The model declares it, with two new node kinds under a table.** `key` names the table's columns by id, in
   key order (`KeySpec { Name; ColumnIds }`); `appendOnly` marks the table (`AppendOnlySpec { Name }`). Both are
   leaves a `table` may hold, at most one of each. They are node kinds rather than fields on the table so that
   each is added, amended and retired by the op vocabulary D2.3 already has, and a table node every consumer
   has written stays as it is. New rule codes: `DB-KEY-EMPTY` (a key naming no column), `DB-KEY-COLUMN` (a column
   that is not the table's own), `DB-KEY-REPEATED` (a column twice), `DB-TABLE-DECLARES-TWICE` (a second key or a
   second mark) and `DB-APPEND-ONLY-UNKEYED` (a mark on a table with no key). A key without the mark is admitted:
   Phase 101 reads by it.
3. **No new column type.** Core's closed `ColumnType` carries what the write needs: a serial position is an `int`
   (to 2^31 - 1), or a `decimal`, which is exact and wider; stored text is a `string`. A native 64-bit integer is
   Core's to add, not this domain's. *Amended 2026-12-15 (D46):* Core `0.48.0` added it, so a key or a serial
   position may now be an `int64`, bound as the engine's 64-bit integer and read back whole. The check is
   unchanged: it reads each column's type from the model.
4. **The check, before any statement exists** (`Append.admit`, codes `DB-WRITE-*`). A writer is its own value,
   `Writer { Principal; Writable }`, naming the classifications it may write: a read grant is not a write grant,
   and a writer that names none writes nothing (`DB-WRITE-NONE`, checked first). In order, the check refuses: a
   table the model does not hold (`DB-WRITE-TABLE-UNKNOWN`); a table not marked append-only
   (`DB-WRITE-NOT-APPEND-ONLY`); one marked with no key, or a key that does not resolve (`DB-WRITE-UNKEYED`); a
   column the table does not hold, one named twice, or one left out (`DB-WRITE-COLUMN-UNKNOWN`, `-REPEATED`,
   `-MISSING`), because what is stored is what the append says and never an engine default; a column whose
   classification the writer may not write (`DB-WRITE-COLUMN-NOT-WRITABLE`); no rows (`DB-WRITE-NO-ROWS`); a row
   of the wrong width (`DB-WRITE-ROW-WIDTH`); a cell its column's type cannot hold (`DB-WRITE-CELL-TYPE`); and a
   null in a key column (`DB-WRITE-KEY-NULL`). A refusal refuses the whole append: there is no fold split for a
   write, so nothing is written in part. Row policies, join caps and group floors govern what a read returns and
   do not apply to a write; the tightest declared timeout does.
5. **The lowering: one parameterised multi-row `INSERT`, a type apart from a read.** `Write.lower` takes the
   check's `AppendAdmitted`, which only `Append.admit` constructs, and gives a `WriteStatement { Text; Parameters;
   Form; TimeoutSeconds }`: `INSERT INTO <table> (<columns>) VALUES (<markers>), …`, with identifiers from the
   model and every value a parameter, typed by its column. A `WriteStatement` carries no result columns and is
   not a `Statement`, so no host can hand it to a path that expects rows. The dialect is asked first through its
   existing seam, one `Construct.Parameter` per column type and one `Construct.Append(rows, columns)`, and may
   refuse by name (`WriteRefusal.DialectRefuses`, `DB-WRITE-DIALECT-REFUSES`): SQL Server refuses more than 1000
   row value lists or more than 2098 parameters (its 2100, less the two a parameterised call spends);
   PostgreSQL refuses more than 65535 parameters; DuckDB, in process, refuses none. A host that needs a larger
   append sends several, each its own statement.
6. **The projection drops both.** A key and an append-only mark govern the write, and a peer builds reads against
   a projection, never a write, so `ModelProjection.project` carries neither and a projection's bytes do not move
   for a model that adds them. The AI-tools `tables` tool names a table's key by column name and its mark, each
   only when declared, and the policy denies an op adding a key that names no column.
7. **Conformance.** The kit gains a ledger model and write fixtures (`AppendFixtures`): four admitted appends
   (one of 700 rows, which SQL Server refuses by name), and one refused for each `DB-WRITE-*` code. An admitted
   append is written by the host and read back through the dialect's own read lowering; the reference applies the
   same `WriteStatement` (`ReferenceDialect.append`) and runs the same read, and the two must agree. Emitted to
   `conformance/appends/`, each admitted fixture pinning the text of every dialect. DuckDB runs them in process on
   every run; the SQL Server and PostgreSQL legs run them when armed, and are Pending at this decision.

*Reopen* (1) for any second write, which is a new decision, never a widening of this one; (3) when Core gains a
64-bit integer; (5) if an engine's ceiling moves.

## 2026-12-12 — D33: `Fuaran.DB.Dialect.DuckDb` local-file analytical dialect and in-process certification (Phase 77)

Adds `Fuaran.DB.Dialect.DuckDb` (`impl=Fuaran.DB.Provider.Dialect:Fuaran.DB.Dialect.DuckDb`), the third dialect of `Fuaran.DB.Provider`, targeting in-process analytical DuckDB over local tables, CSV files, and Parquet files with zero server infrastructure and zero database driver dependency in the library package. Additive in the `0.8.0` draft slot.

1. **Zero-driver library boundary.**
   - `Fuaran.DB.Dialect.DuckDb` mirrors `Fuaran.DB.Dialect.PostgreSql`: `net10.0`, `TreatWarningsAsErrors`, `FS0025` (exhaustive pattern matching over every `Construct`, `ColumnType`, `ScalarFn`, `BinOp`, `AggFn`, and `JoinKind`), `WarnOn 3390`, `GenerateDocumentationFile`, and a single `ProjectReference` to `Fuaran.DB.Provider`. It opens no connection and references no database driver.
   - `DuckDB.NET.Data.Full` (`1.5.6.1`) lives solely in `tests/Fuaran.DB.Tests/Fuaran.DB.Tests.fsproj` to run the certification suite in-process on every test pass with zero external containers. `DuckDbTests.fs` asserts no project under `src/` references `DuckDB.NET`.

2. **Spelling, collation, exact decimals, and SQLNULL typing.**
   - **Identifiers and parameters:** double-quoted `"name"` (with internal quotes doubled) and positional `$1`, `$2`, … markers.
   - **Collation and `SQLNULL` guard:** `DuckDb.readValue` spells every scanned string column and string parameter as `(CAST(x AS VARCHAR) COLLATE "POSIX")`. The `POSIX` collation forces UTF-8 byte / code-point order even when a database declares `SET default_collation = 'nocase'` (verified with a bare-string falsifier); the explicit `CAST(... AS VARCHAR)` ensures a bound `DBNull.Value` parameter (`SQLNULL` in DuckDB, hit on `derive-case-no-else`, `derive-null-literal`, and staged shapes) is typed as `VARCHAR` before applying `COLLATE`, preventing `Binder Error: collations are only supported for type varchar`.
   - **Exact decimals:** `DuckDb.mapType DecimalType` is `DECIMAL(38, 10)` (bare `DECIMAL` in DuckDB defaults to `DECIMAL(18, 3)`). `DuckDb.refuses` statically refuses `Construct.DecimalOperator(Mul, (lp, ls), (rp, rs))` when `lp + rp > 38 && ls + rs > 0` so products exceeding DuckDB's 38-digit cap split cleanly to the local reference evaluator.
   - **Aggregates and integer overflow:** `Sum` over `IntType` renders `CAST(sum(x) AS BIGINT)` (DuckDB's `sum(INTEGER)` otherwise returns `HUGEINT` / `BigInteger`), and `decodeCell` narrows both `int64` and `BigInteger` into `int32` or returns the reference's `OverflowError`.
   - **String operators and paging:** lowers `Replace`, `Contains` (`contains`), `StartsWith` (`starts_with`), `EndsWith` (`ends_with`), `Round` (`sign(x) * floor(abs(x) + 0.5)`), `Trim` (pinned ASCII set), `Sqrt` (null on negative), and `ORDER BY ... NULLS LAST LIMIT $n OFFSET $m`.

3. **`DateOfTimestamp` premise confirmation (D27.8, D31).**
   - Re-verified against pinned `Fuaran.Compute.DataFrame` `0.50.1`: neither `DateOfTimestamp` nor `TruncDate` exists in the algebra, and `Cast(DateType, Timestamp _)` refuses with `TypeError "cannot cast to date"`. `DuckDb` implements full mappings for the supported temporal/cast algebra (`DateType`, `TimestampType` for `Seconds`/`Milliseconds`/`Microseconds`, and admitted `Cast` targets `IntType`/`FloatType`/`BoolType`) and refuses `TimestampType TimeUnit.Nanoseconds`, `DatePart`, `DateDiffDays`, and `Cast` to `DateType`/`TimestampType`/`StringType`/`DecimalType` by name under `FS0025`.

4. **In-process certification results (DuckDB `v1.5.6`, conformance kit `0.8.0`).**
   - **In-memory DuckDB tables:** 117 fixtures — **116 agreed, 1 differing as pinned (`difference-code-point-order` / `CodePointOrder`), 0 differing unexpectedly**.
   - **Parquet file-backed views (`read_parquet`):** 117 fixtures — **116 agreed, 1 differing as pinned (`CodePointOrder`), 0 differing unexpectedly**.
   - **CSV file-backed views (`read_csv` with model-driven `DuckDb.mapType` column schemas):** 117 fixtures — **116 agreed, 1 differing as pinned (`CodePointOrder`), 0 differing unexpectedly**.
   - **Staged shapes, second-schema tables (`SchemaTables.state`), timestamp unit round-trip (`TIMESTAMP_S`, `TIMESTAMP_MS`, `TIMESTAMP`), and `NOCASE` collation falsifier:** all passed.

5. **Packaging.**
   - Added `Fuaran.DB.Dialect.DuckDb` to `Fuaran.DB.slnx`, `pack.ps1`, and `.github/workflows/publish-packages.yml` (7 packages in `0.8.0`).

## 2026-12-12 — D32: Session attestation hardening, `VerificationBundle` (`fuaran-db-session`), and deterministic `ReplayVerifier` (Phase 76)

Hardens `Fuaran.DB.Session` against weak commitments, unredacted interpolation bindings, UI-domain predicate URI drift, and reflection-based error codes; and adds a canonical, cross-pillar `VerificationBundle` (`fuaran-db-session` predicate) and standalone deterministic `ReplayVerifier` with zero external signing, fact-store, or database driver dependencies.

Five rulings; D9.4 and D9.8 are amended in place. Breaking and additive changes ride the `0.8.0` draft slot ahead of `v0.7.0`.

1. **Enforced 16-byte (128-bit) minimum secret key floor (`Session.start` & `SessionHash`).**
   - `SessionHash.minSecretBytes = 16` and `SessionHash.validateSecret` enforce that commitment secrets used for `ResultDigest.Committed` and `BoundParamCommitment` are non-null, non-whitespace, and at least 16 UTF-8 bytes (128 bits).
   - `Session.start` fails closed with `SessionRejection.WeakSecretKey(actualBytes, 16)` (`"DB-SESSION-WEAK-SECRET"`) rather than admitting weak or blank keys.
   - `SessionHash.tryResult` and `SessionHash.tryCommitBindings` return typed `Error` on weak secrets; `SessionHash.result` retains its signature and raises `ArgumentException` fail-closed if called directly with a weak secret.

2. **`InterpolateBound` runtime value redaction (`Recording.redactExpr`).**
   - `Recording.redact` / `Recording.redactExpr` redact `ColExpr.InterpolateBound(x, _, _, kind, outside)` (written by `Transform.substituteListParams` when list parameters are bound at lowering) into `InterpolateParam(x', withheldSlot count, kind, outside)` and increment the redacted count, ensuring non-recordable sessions never leak bound runtime `Cell list` values into `SessionOp.Lowered` or `VerificationBundle.SplitExplanation.Suffix`.
   - `Interpolate` (constant curve knots) and unbound `InterpolateParam` remain unchanged.

3. **Exhaustive non-reflection `EvalError` wire codes (`Session.evalErrorCode`).**
   - Replaces `FSharpValue.GetUnionFields` in `Session.fs` with an exhaustive 18-arm pattern match (`Session.evalErrorCode`) over `Fuaran.Compute.EvalError`, enforced at compile time by `<WarningsAsErrors>FS0025</WarningsAsErrors>`, preserving identical `"DB-SESSION-EVAL-..."` wire codes with zero reflection.

4. **Data-domain in-toto predicate URIs (`Export.PredicateType` & `ReplayVerifier.PredicateType`).**
   - Moves `Export.PredicateType` off `fuaran-ui.io` to `"https://fuaran-data.io/attestation/db-session/v0.1"`.
   - Defines `ReplayVerifier.PredicateName = "fuaran-db-session"` and `ReplayVerifier.PredicateType = "https://fuaran-data.io/attestation/fuaran-db-session/v0.1"` for the canonical `VerificationBundle` in-toto Statement v1 projection (`subject[0].digest.sha256` over canonical predicate bytes).

5. **Canonical `VerificationBundle` codec and deterministic `ReplayVerifier` (`ReplayVerifier.fs`).**
   - `VerificationBundle` joins `DatasetModelHash`, `Dialect` / `DialectVersion` / `ProviderVersion`, `SourceFingerprint` (`BundleSourceFingerprint`, omitting unrecordable `MaxChange` readings while preserving the `sha256:` reading digest), `AdmittedPipelineHash` (`Fuaran.Compute.Pipeline.hash`, `compute-pipeline-sha256-v1`), `StatementHash`, `BoundParamCommitment` (`Plain` when recordable, `Committed` under the host's >=16-byte secret otherwise), `SplitExplanation` (`BundleSplitExplanation` with `FoldSplit.describe` summary and redacted suffix), `ResultDigest`, `RowCount`, canonical sorted/distinct `FactRefs` citations, and an optional opaque host-attached `BundleSignature` at the DSSE signing seam (`Export.pae`).
   - `ReplayVerifier` keeps `Fuaran.DB.Session` decoupled from external signing packages, provenance fact stores, and database drivers: signatures verify via caller-supplied `SignatureVerifier`, and snapshot statements execute via `SnapshotExecute` (with `ReplayVerifier.ofDialectExecutor` adapting `ReferenceDialect.execute` or any host executor).
   - `ReplayVerifier.verify` / `verifyDetailed` distinguishes `BundleReplayVerdict.Verified | PolicyRefused | SourceDrifted | ResultMismatch | SignatureInvalid` (named distinctly from `Session.fs`'s `ReplayVerdict`).

## 2026-12-12 — D30: F\* Policy Noninterference Proof Kernel, `GrantLevel` Diamond Lattice, and Claims Ladder (`Proofs.Oracle` / `Proofs.Ladder`) (Phase 74)

Adds a formal F\* proof kernel (`proofs/PolicyNoninterference.fst`) over `Fuaran.DB.Policy`, `Fuaran.DB.ModelProjection` admissibility order, and `Fuaran.Compute.DataFrame.joinRightNames`, extracted to a standalone oracle (`proofs/oracle/`) and held to the shipped F# code via a machine-checked claims ladder (`proofs.json`).

1. **Proof Kit Adoption (`proofs/proofs-kit.json`, Custard `0.47.1`).**
   - Adopts the `Fuaran.Core` proof kit via `proofs/proofs-kit.json` (`leg: "custard"`, `proofs-kit-0.47.1.tar` SHA-256 `f0c13381a3934def05613220441262aaa9681fb76f69977a441c81bbe2748584`, F\* `v2026.10.11`, Z3 `4.13.3`) rather than a root `copies.json` (superseded by `proofs-kit.json`).
   - `proofs/check.ps1` checks `proofs/PolicyNoninterference.fst` from a cold cache under `--z3rlimit 40 --quake 3 --report_assumes error` (measured 8s cold, `budgetSeconds: 20` in `proofs/modules.json`), extracts `proofs/oracle/{Custard.fsproj,FStarCustard.fs,PolicyNoninterference.fs}` byte-for-byte with zero warnings, and verifies oracle independence (`Custard.fsproj` references `FSharp.Core` alone and zero production assemblies).

2. **`GrantLevel` Diamond Lattice Refutation and `Policy.level` Precedence (`T1`).**
   - Formalizing `Policy.fs` alongside `ModelProjection.fs` established that `GrantLevel` does **not** form a linear order `None < Keyed < Aggregate < RowLevel`.
   - `Policy.level` selects the highest grant by precedence `RowLevel > Keyed > Aggregate > None` (`resolve_level_precedence`).
   - By column-use admissibility (`grant_covers`, matching `ModelProjection.covers`), `None` is bottom and `RowLevel` is top, while `Aggregate` and `Keyed` form an **incomparable diamond lattice** (`grant_covers_diamond_incomparable`, `keyed_vs_aggregate_separation`): `Keyed` admits `Use.Key` and D20 predicate tests refused by `Aggregate`, whereas `Aggregate` admits returning `Min`/`Max`/`Median` results refused by `Keyed` (`PolicyRefusal.KeyInResult`). Admissible column uses are proved monotone over every covering pair (`use_monotone_in_covers`).

3. **Group Floor Noninterference, D29 Differencing Closure, and `Keyed` Bijection Invariance (`T1`).**
   - **D21 floor noninterference:** for any single classified input under `floor > 1`, groups with contributor count strictly below `floor` produce identical `ONone` outputs (`single_record_noninterference_below_floor`), and single-record insertion below `floor` leaves admitted group aggregates unchanged (`single_record_insertion_below_floor`).
   - **D29 single-query differencing closure:** `check_differencing` refuses `>= 2` distinct classified inputs at `floor > 1`, closing the two-aggregate subtraction attack exhibited by `diff_attack_group` (`differencing_closure_closes_two_agg_attack`).
   - **`Keyed` bijection invariance:** any presence-preserving bijection (leaving `VNull` fixed) on a `Keyed` column commutes with `filter_presence`, `equi_join_pairs`, and `group_by_pub_and_keyed`, and preserves `count_distinct_vals` and two-stage public grain rollups `rollup_by_public_after_keyed` (`keyed_rollup_bijection_invariant`, witness `swap_dept`).
   - **Non-invariance boundary for numeric `Sum`:** `swap_int_10_99` exhibits a counterexample (`sum_on_keyed_not_bijection_invariant`) proving why numeric sums/means on `Keyed` columns remain governed by D21 group-size floor suppression (`Policy.fs`).

4. **Monotone and Order-Invariant `CostLimits` Composition (`T2`).**
   - `combine_limits` (`Policy.cost`) is invariant to declaration order (`combine_limits_order_invariant`) and monotonically tightens `CostLimits` (`combine_limits_monotone`, `cost_admitted_monotone`) whenever existing declarations already bound `MaxJoins` and `MaxGroupKeys` or the added `LimitSpec` omits them; adding `MaxJoins = Some c` or `MaxGroupKeys = Some c` onto `None` intentionally widens that optional cap from zero-only to `<= c` (`Policy.within`).

5. **Join Column Renaming, `SafeAggregate` Normal Form, and Lineage Totality (`T3`).**
   - `join_right_names` (`Fuaran.Compute.DataFrame.joinRightNames`) preserves uncollided right column names, guarantees disjointness from left column names, preserves right schema length, and eliminates duplicates (`join_right_names_properties`) via base-10 string injectivity (`nat_to_str_inj`, `suffix_for_inj`) and pigeonhole collision counting (`count_hits_bound`).
   - `lin_of` (`Policy.linOf`) fails closed with `ONone` on absent columns when `f_rest = ONone` (`lin_of_fails_closed`).
   - `check_safe_step` (`AdmitMode.AdHoc`) monotonically advances `SafeStage`, forbids second `GroupBy` (`safe_steps_never_admit_second_groupby`), pre-`GroupBy` `Derive` over restricted columns, post-`GroupBy` `Derive` (`safe_steps_no_post_groupby_derive`), and analytical/set operators; admitted pipelines preserve schema lineage totality end-to-end (`pipeline_lineage_total`).

6. **Claims Ladder, Host Differentials, and Gate Census (`Proofs.Oracle` / `Proofs.Ladder`).**
   - `proofs.json` records `proved`, `tested`, `assumed`, and `policy` claims covering all 84 lemmas in `proofs/PolicyNoninterference.fst`.
   - `tests/Fuaran.DB.Tests/PolicyTests.fs` hosts `Proofs.Oracle` (adversarial property and end-to-end parity differentials plus go-red mutant checks and deterministic corpus digest) and `Proofs.Ladder` (claims ladder verification, oracle project independence checks, and go-red ladder mutations); `tests/Fuaran.DB.Tests/GateReadsCensusTests.fs` allowlists `check.ps1` alongside `check-publication-boundary.ps1`.

## 2026-12-12 — D29: Two-Tier Disclosure Boundary (`SafeAggregate` normal form), Tier 1 `PipelineQuery` templates, single-query differencing closure, and `IQueryBudgetLedger` (Phase 73)

D26 tightened structural `ColExpr` exposure inside `Derive`, leaving two architectural disclosure gaps identified in D21.4 and the `2026-12-08` robustness review:

- **Ad hoc pipeline generality over classified columns.** `Policy.admit` treated an arbitrary caller-supplied pipeline identically to a pre-vetted custodian report: an ad hoc caller reading `Aggregate` or `Keyed` columns could still construct pre-`GroupBy` arithmetic or null-guarded `Derive` expressions (such as multiplying a row-level 0/1 indicator by an `Aggregate` column, or chaining multi-stage `GroupBy` / analytical steps) that are legitimate in registered reports but broaden the ad hoc attack surface.
- **Single-query two-aggregate differencing (D21.4).** Within a single `GroupBy` under `MinGroupSize > 1`, `Policy.floored` checked each distinct classified input column's non-null count independently. Aggregating both a classified column (e.g. 5 contributors) and a distinct classified input or conditional copy (e.g. 4 contributors) passed `MinGroupSize = 3` and isolated the single excluded row's exact value by subtraction.

Five rulings; D5.5, D18, D21 and D26 are amended in place. Breaking in the `0.8.0` draft slot.

1. **Two-Tier Disclosure Boundary (`AdmitMode = RegisteredTemplate | AdHoc`).**
   - `Policy.admitWithMode` and `Policy.admitMode` take an explicit `AdmitMode`.
   - `Policy.admit` and `Policy.admitWith` default fail-closed to `AdmitMode.AdHoc` (Tier 2).
   - **Tier 2 (`AdmitMode.AdHoc`)** leaves `RowLevel`-only pipelines completely unrestricted, and confines any ad hoc pipeline reading at least one `Aggregate` or `Keyed` column to the closed `SafeAggregate` normal form:
     `Filter(row-level-only) / Join(permitted) / Project -> GroupBy(row-level-or-keyed-keys, approved-unfiltered-aggs) -> Filter(Having) -> Project -> Sort -> Limit`
     with **zero pre-`GroupBy` `Derive` over `Aggregate` or `Keyed` columns**, zero post-`GroupBy` `Derive`, and no multi-stage `GroupBy` or analytical steps (`Window`, `Pivot`, `Unpivot`, `Distinct`, set operations, `Fit`, `Predict`, `KMeans`, `Bootstrap`). Every joined grouped operand reading `Aggregate` or `Keyed` columns is held to the same normal form. Violations are refused fail-closed with `PolicyRefusal.NonSafeAggregate` (`"DB-POLICY-SAFE-AGGREGATE"`).
   - **Tier 1 (`AdmitMode.RegisteredTemplate`)** admits general `Aggregate`/`Keyed` pipelines (multi-stage `Keyed` roll-ups, null-guarded conditional copies, grouped operands, post-floor clustering) subject to all column grants, row policies, cost limits, group floor, and single-query differencing closure.
2. **Tier 1 `TemplateRegistry` bound directly to `Fuaran.Compute.PipelineQuery` / `PipelineQueryRegistry`.**
   - `Fuaran.DB` takes a package reference on `Fuaran.Compute.PipelineQuery` (`$(FuaranComputeVersion)`).
   - `TemplateRegistry` binds `PipelineQueryRegistry` to a `DatasetModel`: `TemplateRegistry.register` / `registerWith` validate each template at registration time via `PipelineQuery.check`, verify every non-operand source schema in `PipelineQuery.Sources` agrees with `Model.schemas`, and run `PipelineCheck.checkWith` against the `DatasetModel`.
   - At runtime, `TemplateRegistry.admit` and `TemplateRegistry.dispatch` validate template id and parameter `Cell` bindings via `PipelineQueryRegistry.dispatch` (which substitutes via `PipelineQuery.substitute`) and admit the bound pipeline under `AdmitMode.RegisteredTemplate`, so Tier 1 callers never supply arbitrary pipelines.
3. **Single-query two-aggregate differencing closure (`PolicyRefusal.DifferencingRisk`).**
   - Whenever `MinGroupSize > 1`, any `GroupBy` (in the main pipeline or a joined grouped operand) that aggregates two or more distinct input columns carrying `Aggregate` or `Keyed` lineage (`needs.Length > 1`) is refused fail-closed with `PolicyRefusal.DifferencingRisk` (`"DB-POLICY-DIFFERENCING"`), in both `AdHoc` and `RegisteredTemplate` modes.
   - Multiple aggregates over the **same** classified input column (`Count "x"`, `Sum "x"`, `Mean "x"`) share an identical contributor set (`needs.Length = 1`) and remain admitted. Models declaring `MinGroupSize = Some 1` (no minimum group floor) are unaffected.
4. **Optional host-side `IQueryBudgetLedger` seam in `Fuaran.DB.Session`.**
   - `Fuaran.DB.Session` adds `QueryBudgetKey` (`Subject`, `DatasetModelHash`, `SourceFingerprint`), `QueryBudgetRefusal`, `IQueryBudgetLedger`, `RequestRefusal`, `Session.withBudgetLedger`, `Session.budgetKey`, `Session.requestWithMode`, and `Session.requestWithLedger` with zero external dependencies.
   - `Session.requestWithLedger` debits an attached `IQueryBudgetLedger` only for admitted `AdmitMode.AdHoc` requests reading `Aggregate` or `Keyed` columns, recording a `SessionOp.Refused` with the ledger's refusal code if exhausted. Tier 1 `RegisteredTemplate` and `RowLevel`-only requests do not debit the ledger.
   - *Honesty boundary:* `IQueryBudgetLedger` is an operational query-accounting hook for host-defined count/rate/cost limits; it does not inject noise or claim formal differential privacy.
5. **The surface.** Breaking in the `0.8.0` draft slot (ahead of tagged `v0.7.0`): `PolicyRefusal` gains `NonSafeAggregate` and `DifferencingRisk`; `Policy.codes` gains `"DB-POLICY-SAFE-AGGREGATE"` and `"DB-POLICY-DIFFERENCING"`; `Policy.admit` / `Policy.admitWith` now default to `AdmitMode.AdHoc` and enforce `SafeAggregate` normal form and single-query differencing closure. Additive: `AdmitMode`, `Policy.admitMode`, `Policy.admitWithMode`, `TemplateRegistrationError`, `TemplateDispatchError`, `TemplateRegistry`, and the `Fuaran.DB.Session` `IQueryBudgetLedger` seam.

## 2026-12-11 — D28: Target-key CTE semi-join pushdown for grouped operands and bounded T-SQL string parameters (Phase 94)

Two SQL Server execution-plan hazards remained in lowered T-SQL on large warehouse tables:

- A filtered outer query joining one or more grouped `Operand` subqueries (`LEFT JOIN`, `INNER JOIN`, `SEMI`, `ANTI`)
  rendered each grouped operand as an independent unfiltered `GROUP BY` over its full base table, forcing SQL Server
  to scan and aggregate multi-million-row historical tables even when the outer query was restricted to a single day
  or a handful of keys.
- `SqlServer.mapType StringType` returned `"nvarchar(max)"` unconditionally, `FoldSplit` populated
  `Parameter.DialectType` solely from `dialect.MapType ty`, and `SqlServer` offered no size/type helper for bound
  cells — so hosts bound every short string literal or predicate with `Size = -1` (`nvarchar(max)`), causing
  `CONVERT_IMPLICIT` plan warnings (`PlanAffectingConvert`) and preventing index seeks over `varchar(N)` /
  `nvarchar(N)` columns.

Three rulings; D4.4, D8, D16 and D27 are amended in place. All public additions are additive in the `0.7.0` draft slot.
Ruling 1 is withheld on SQL Server by D49 (Phase 121): measured there, a narrowed read's page reads grew faster than
its rows.

1. **Sound target-key CTE semi-join pushdown for grouped operands (`Render.text` in `Dialect.fs`).**
   - *Soundness theorem.* Let $L$ be the outer (left) relation with equi-join key columns $l_1, \dots, l_m$, and let
     $R = P_R(T)$ be a grouped operand over base table $T$ joined to $L$ by $L.l_i = R.r_i$ under join kind
     $k \in \{\text{Inner}, \text{Left}, \text{Semi}, \text{Anti}\}$. Define the non-null outer key set
     $K(L) = \{ (v_1, \dots, v_m) \mid \exists \text{row} \in L,\; \forall i,\; \text{row}[l_i] = v_i \neq \text{NULL} \}$.
     Suppose:
     1. $R$'s outermost `Relation.Aggregate` has non-empty `GROUP BY` keys $G$ that are **covered by** (equal to) the
        join's right-side equality keys $\{r_1, \dots, r_m\}$ (only `Where` and `Select` may wrap that `Aggregate`), and
     2. every join key $r_i$ traces unchanged back to a scanned column $s_i$ of $T$ through only row-local `Where`,
        `Select`, pass-through `Derive` (`Scalar.Column`), or earlier `Aggregate` steps that preserve every tracked
        join key as a grouping key (with no nested `Join` or `Ordered`).
     Then $P_R$ is partition-separable on $(s_1, \dots, s_m)$: for every key tuple $g \in K(L)$, restricting $T$ by
     the semi-join $\exists \text{row} \in L: \bigwedge_i \text{row}[l_i] = T.s_i$ retains **every** input row of $T$
     belonging to group $g$ **at most once** (unlike an inner join, `EXISTS` never duplicates rows when $L$ holds
     repeated keys). Consequently every aggregate and every `Policy` `MinGroupSize` contributor count
     (`COUNT(o) >= MinGroupSize` / `= 0`, including sparse conditional counts from D21/D26) evaluates to the exact
     same value and keep/drop verdict for every $g \in K(L)$. Every group $g \notin K(L)$ (including any group with a
     `NULL` key) cannot match any row of $L$ under SQL `=`, and $k \notin \{\text{Right}, \text{Outer}\}$ discards
     unmatched right-hand rows; therefore $L \bowtie_k P_R(T) = L \bowtie_k P_R(T \ltimes L)$ identically across
     `LEFT JOIN`, `INNER JOIN`, `SEMI`, `ANTI`, `NULL` keys, missing right-hand groups, `MinGroupSize = 1` and
     `MinGroupSize > 1`.
   - *Exact boundary (what stays untouched).* Partial-key / uncovered groupings ($G \not\subseteq \{r_1,\dots,r_m\}$,
     where restricting a subset of keys or filtering on a non-key could alter group membership or contributor counts),
     keyless aggregates ($G = \emptyset$), derived grouping keys not traceable to `Scan`, and `RIGHT`/`FULL OUTER`
     joins never receive semi-join pushdown.
   - *Linear CTE sharing and single-occurrence parameters.* Pushing the semi-join inside `Render.text` via top-level
     `WITH` CTEs keeps the closed `Relation` union untouched, evaluates the outer CTE once with every parameter
     ordinal referenced exactly once in order (`PlacementLaws.requestTextIn`), applies `d.ReadValue` on the scan CTE
     before `EXISTS` so collation rules (PostgreSQL `COLLATE "C"`) stay identical, and resolves chained grouped-operand
     joins (`facts |> Filter(...) |> LeftJoin(op1) |> LeftJoin(op2)`) back to their shared outer CTE (`cteSources`,
     which is an exact key set for `Left` and a sound superset for `Inner`/`Semi`/`Anti`), keeping query size linear
     $O(K)$ instead of nesting CTE expansions $O(2^K)$ inside SQL Server's algebrizer.
2. **Value-aware parameter typing without breaking `Dialect` (`ValueTypeMap` / `ParameterTypes` in `Dialect.fs`).**
   - Following D25's `SchemaQuoting` pattern on `Dialect.QuoteIdentifier`, `ValueTypeMap` subclasses
     `FSharpFunc<ColumnType, string>` on `Dialect.MapType`. Calling `d.MapType ty` directly returns the dialect's
     column type unchanged (`"nvarchar(max)"` on SQL Server, keeping `SqlServer.createTable` and DDL semantics intact),
     while `FoldSplit.lowerCore` calls `ParameterTypes.forValue dialect ty value` to populate `Parameter.DialectType`.
     Dialects that do not opt in (`PostgreSql`, `ReferenceDialect`, external dialects) keep their existing `MapType`
     behaviour untouched.
3. **Bounded T-SQL string parameters (`SqlServer.fs`).**
   - `SqlServer` exposes `maxBoundedStringLength = 4000`, `parameterType`, `parameterTypeWithWidth`, and
     `parameterSize`, and wraps `SqlServer.dialect` with `ParameterTypes.withValue parameterType`.
   - Any `StringType` parameter whose value has length `<= 4000` (including empty string `""` and `Null`, so never
     length `0`) binds as bounded `nvarchar(4000)` (`Size = 4000`), or `nvarchar(w)` (`Size = w`) when a host supplies
     a declared schema width `w` with `1 <= w <= 4000` and `len <= w` (values wider than `w` but `<= 4000` widen safely
     to `4000` rather than truncating). Only strings strictly longer than `4000` characters fall back to
     `nvarchar(max)` (`Size = -1`).
   - Verified against live SQL Server Express LocalDB (`17.0.4025.3`): 115/117 conformance fixtures agreed (2 pinned
     collation), all 8 staged shapes agreed, differential parity across `MinGroupSize = 1` and `3`, `LEFT`/`INNER`
     joins, `NULL` keys, duplicate left keys, and `""`/`"web"`/4001-char strings matched the reference identically,
     and `SET STATISTICS XML ON` confirmed `Index Seek` with zero `PlanAffectingConvert` warnings for bounded
     `nvarchar(4000)` parameters and physical `Semi Join` operators for pushed grouped operands.

## 2026-12-11 — D27: SQL-boundary MaxRows cap, joined row-policy redaction, linear CTE lowering, static decimal scale, exact parameter binding, and packaged ReferenceDialect (Phase 57)

A hardening review of `Lowering.fs`, `FoldSplit.fs`, `Recording.fs`, `SqlServer.fs` and `PostgreSql.fs`, together
with follow-up robustness work for the `0.7.0` draft slot, closed five classes of defects and resolved one
upstream-blocked premise:

- An admitted pipeline whose lowering stopped at `UnorderedLimit` or at an early fold-split boundary emitted SQL
  with no `FETCH NEXT` / `LIMIT` clause, allowing the database to stream an unbounded table across the wire even
  though `Policy.admit` required `MaxRows`.
- `Recording.reads` matched `PolicyRule.RowPolicyApplied` predicates against table column names by exact equality
  only, missing columns renamed to `_right` or `_right_N` (`N >= 2`) by `DataFrame.joinRightNames` after a join —
  letting a request reading a non-recordable joined row-policy column record its values instead of withholding them.
- Duplicating dialect renderings (`SqlServer.Sqrt`, `SqlServer.ConditionAsValue`, `PostgreSql.Round`,
  `PostgreSql.Sqrt`, `PostgreSql.EndsWith`) emitted rendered arguments twice per nesting level, producing `O(2^N)`
  SQL text (~12 MB at depth 18) and no depth, AST-node or SQL-size ceiling guarded lowering.
- `SqlServer.parameterValue` and `PostgreSql.parameterValue` called throwing `DateTime.ParseExact` /
  `DateOnly.ParseExact`, performed unchecked `int64` ticks arithmetic without an upper `DateTime.MaxValue` bound,
  silently rounded >28-digit decimals (or underflowed tiny decimals to `0m`) via `Decimal.TryParse`, and admitted
  non-finite `NaN`/`Infinity` floats.
- `Construct.Operator Mul` carried no operand precision/scale, so SQL Server could not statically refuse
  `decimal(38,10) * decimal(38,10)` product scale truncation to `decimal(38,6)` (recorded as D15.5) without also
  refusing float and integer multiplication.

Eight rulings; D4.5, D8, D11, D15.5 and D25 are amended in place.

1. **`MaxRows` is enforced at the SQL boundary for every admitted statement** (amended by D36, Phase 103: with
   steps left after the split, the statement asks for one row more than `MaxRows` and states `MaxRows` as its
   `RowCap`, and `FoldSplit.answer` reads a longer result as cut). `FoldSplit.lower` passes
   `Some admitted.Limits.MaxRows` into `FoldSplit.enforceMaxRows`:
   - If the lowered form already ends in `Relation.Ordered`, its bound limit parameter is clamped to `<= MaxRows`
     (`<= MaxRows + 1` with steps left, D36).
   - Otherwise (`UnorderedLimit`, early `FoldSplit`, or any uncapped prefix), the form is wrapped in an unordered
     `Relation.Ordered(form, [], capOrd, zeroOrd)` so the SQL statement itself never returns more than `MaxRows`
     rows (`MaxRows + 1` with steps left, the extra row saying the rows were cut, D36). When the sole remaining
     suffix step is a literal `Limit(n, offset)`, the SQL cap tightens to `min MaxRows (max 0 n + max 0 offset)`
     (`min (MaxRows + 1) (…)`, D36).
   - `Split.Lowered` and `Split.Boundary` remain unchanged (`UnorderedLimit` / early boundary still named as before),
     and `FoldSplit.lowerUnchecked` (used by `PlacementLaws`) stays uncapped (`maxRows = None`).
2. **Joined row-policy redaction resolves `_right` and `_right_N` suffixes.** `Recording.reads` resolves every
   `PolicyRule.RowPolicyApplied(table, policy, _, predicate)` against both the table's declared `RowPolicy` node
   (un-renamed) and `Reads.ofExpr predicate` with `_right` / `_right_N` (`N >= 2`) join suffixes stripped back to
   their base column names.
3. **Linear ANF hoisting, flat CTE rendering, and hard lowering ceilings stop `O(2^N)` SQL expansion.**
   - `Lowering.hoistAmplifying` hoists any compound (non-`Col`, non-`Lit`) argument to `Sqrt`, `Round`, `EndsWith`,
     and nested `ConditionAsValue` expressions into intermediate `Relation.Derive` bindings (projected back off at
     the step boundary so output columns and `PlacementLaws.requestTextIn` stay intact). Atomic calls such as
     `Sqrt(Col x)` and single-level `ConditionAsValue` keep their prior SQL spelling unchanged.
   - `Render.text` (`Dialect.fs`) switches automatically from nested derived tables to a flat top-level CTE chain
     (`WITH t1 AS (...), ... SELECT ...`) whenever relation nesting depth exceeds 8, avoiding SQL Server's 32-level
     subquery nesting limit without adding any member to the `Dialect` record.
   - `Lowering` enforces three hard ceilings before/during lowering: `maxExprDepth = 64`, `maxExprNodes = 1024`
     (bounded walk stopping shared-reference DAG bombs before full traversal), and `maxSqlBytes = 65_536` UTF-8
     bytes per statement. Exceeding any ceiling places the fold boundary cleanly via `Refusal.MayRefuse`.
4. **Static decimal `(precision, scale)` checking closes D15.5.** `Construct` gains
   `DecimalOperator of op: BinOp * left: (int * int) * right: (int * int)`. `Lowering.asked` emits
   `DecimalOperator` whenever either operand of an arithmetic `Binary` is `DecimalType` (carrying `(38, 10)` for
   `DecimalType` columns/parameters and `(10, 0)` for promoted `IntType` operands). `SqlServer.refuses` refuses
   `DecimalOperator(Mul, (lp, ls), (rp, rs))` whenever `lp + rp + 1 > 38 && ls + rs > 0`, placing the fold boundary
   so exact-decimal multiplication runs locally in the reference evaluator; `PostgreSql.refuses` (unconstrained
   `numeric`) and `ReferenceDialect` admit it, and `Float`/`Int` multiplication continues to lower on SQL Server.
5. **Zero-exception exact parameter binding.** Both `SqlServer.parameterValue` and `PostgreSql.parameterValue`
   now:
   - validate `Date` with `TemporalText.isCanonicalDate` + `TryParseExact` (returning `Error`, never throwing
     `FormatException`),
   - bound `Timestamp` seconds against `[0001-01-01, 9999-12-31]` before `int64` ticks multiplication and check
     `[DateTime.MinValue.Ticks, DateTime.MaxValue.Ticks]` (never overflowing or throwing `ArgumentOutOfRangeException`),
   - validate `Decimal` via `DecimalText.tryCanonical` + `Decimal.TryParse` + exact canonical round-trip check
     (rejecting >28-digit silent rounding and silent underflow to `0m`),
   - refuse `Double.NaN`, `Double.PositiveInfinity` and `Double.NegativeInfinity` (`Lowering.binder` also places
     the fold boundary on non-finite float literals).
6. **Duplicate-column entry closure (Recipe 07 F1).** Alongside existing `RepeatedName` guards in `Lowering.project`,
   `Lowering.groupBy`, `Lowering.joinTo` and Compute D35's reference refusal, `FoldSplit.sourceTable` and
   `Lowering.join` now also reject tables carrying duplicate column names with `Refusal.RepeatedName` before any
   statement is built.
7. **`ReferenceDialect` moves into `Fuaran.DB.Conformance`.** `Fuaran.DB.Conformance.ReferenceDialect` is now
   shipped in the `Fuaran.DB.Conformance` package (referencing no database driver), so downstream consumers can run
   in-memory statement parity checks without copying the interpreter into their own test projects.
8. **Premise refutation — `DateOfTimestamp` and calendar date-truncation lowering.** Inspecting the pinned
   `Fuaran.Compute.DataFrame` (`0.50.1`, and current upstream `0.52.0`) shows that neither `DateOfTimestamp` nor
   calendar `TruncDate` exists in `ScalarFn`/`ColExpr`, and `DataFrame.evalPipeline` refuses
   `Cast(DateType, Timestamp _)` with `TypeError "cannot cast to date"` (`Plan.isTotal` returns `false`). Lowering
   a timestamp-to-date cast in SQL without upstream evaluator support would violate placement parity. A regression
   test pins this boundary; timestamp-to-date and calendar truncation lowering remain blocked on an upstream
   `Fuaran.Compute.DataFrame` addition and release. *Amended 2026-12-14 (D42):* Compute `0.52.0` makes the cast
   total and adds `ScalarFn.DateTrunc`; both lower, and the pin test is replaced by parity tests.

## 2026-12-11 — D26: Derive exposure tightening, fail-closed join-suffix lineage, strictest group floor, and Keyed Mean/Sum picks (Phase 56)

A security review of `Policy.fs`, `Pipeline.fs` and `Lowering.fs` identified four privacy-policy bypasses that
allowed an authorised `Aggregate`-only or `Keyed`-only subject (or, for join-suffix shadowing, a subject with no
grant over a classification at all) to extract individual row values or bypass the group floor:

- `Derive(_, e)` classified every read of `e` as `Use.Carry`, admitting arbitrary conditional (`Case`), comparison,
  predicate, membership, string-slicing/inspection, clamp, interpolation, modulo and fallback-coalescing expressions
  over `Aggregate` and `Keyed` columns, whose outputs could then be folded through `GroupBy` to extract single-row
  numbers (`CASE WHEN salary > T THEN 1 ELSE 0 END`, `CASE WHEN id = 1 THEN salary ELSE 0 END`) or individual
  characters/bits of a `Keyed` column (`Substr`, `IndexOf`, `StartsWith`, `Mod`).
- `Policy.rightName`, `Pipeline.Lineage.step` and `Lowering.joinTo` each suffixed a colliding right-hand join column
  with a single `_right`, whereas `Fuaran.Compute.DataFrame.joinRightNames` emits `_right_2`, `_right_3`, ... when
  `_right` is already taken. Because `Policy.linOf` defaulted any missing name to `noLin` when `flow.Rest` was
  `None`, pre-occupying `col` and `col_right` before a join left `col_right_2` with empty lineage — completely
  bypassing column grants, `AggregateOnly`, `KeyOnly`, `KeyInResult` and the group floor.
- `Policy.cost` combined `MinGroupSize` across the model and tables read with `List.min` (as it combines upper
  bounds such as `MaxRows` and `TimeoutSeconds`), rather than `List.max`. Because `MinGroupSize` is a lower bound,
  a table declaring a weaker floor (for instance `MinGroupSize = Some 1`) silently lowered a stricter floor on the
  model or another joined table.
- `Policy.advance` tracked only `Min`, `Max` and `Median` in `Lin.Picked`. When a `GroupBy` is keyed on a numeric
  `Keyed` column `k`, `Mean(k)` equals `k` and `Sum(k) / Count(k)` equals `k`, yet both cleared `Picked` — allowing
  a subsequent `GroupBy` over the aggregate output to clear `KeyGrain` and return exact `Keyed` values.

Seven rulings; D5.4, D18.2, D18.4, D20 and D21 are amended in place.

1. **Exposing expressions inside `Derive` are classified as `Use.Expose`.** `Policy.deriveUses` walks `ColExpr`
   structurally instead of mapping `Reads.ofExpr` uniformly to `Carry`:
   - Comparisons (`Eq`, `Ne`, `Lt`, `Le`, `Gt`, `Ge`, `Least`, `Greatest`), boolean and string predicates (`And`,
     `Or`, `Not`, `IsNull`, `Contains`, `StartsWith`, `EndsWith`), membership tests (`InList`, `InParam`), string
     slicing and inspection (`Substr`, `IndexOf`, `Length`, `Replace`), piecewise interpolation (`Interpolate`,
     `InterpolateParam`, `InterpolateBound`), modulo (`Mod`), and `Coalesce` classify every read inside them as
     `Use.Expose`, refusing `Aggregate` (`AggregateOnly`) and `Keyed` (`KeyOnly`) inputs at the `Derive` step.
   - Inside `Case(cases, els)`, every condition `w` is walked as `Use.Expose` with `tests = true`, preserving D20's
     closed set of presence tests under `Keyed` (`Tested`, not in `asKey`) while refusing non-presence predicates
     under `Keyed` and all conditions over `Aggregate`-only columns (including presence tests under `Aggregate`,
     closing D20's step-1 escape when fed into `GroupBy`).
   - A `Case`'s value branches are classified as `Use.Carry` **only** for the single-branch null-guarded copy
     `Case([ (w, t) ], Lit Null)` (where non-matching rows evaluate to `Null`, so the group floor's `Count` counts
     only contributing rows — keeping D21's shoppers roll-up and `emptyInputs` shapes intact). Any `Case` with a
     non-null `else` branch (such as `ELSE 0`) or multiple branches exposes every branch input so sparse rows cannot
     hide behind non-null defaults.
   - Pure scaling/combination (`Col`, `Cast`, `Convert`, `Rounded`, `Quotient`, `Add`, `Sub`, `Mul`, `Div`, and
     non-slicing scalar functions) stays `Carry` and propagates lineage as before. *Known boundary:* as with D21.4's
     differencing note, multiplying a row-level 0/1 indicator column by an `Aggregate` column remains outside the
     structural `ColExpr` check unless arithmetic mixing row-level and aggregate columns is separately restricted.
2. **Non-null contributor flooring on sparse conditional aggregates.** `Policy.floored` already emits one
   `Count(o)` per distinct aggregate input `o` carrying an `Aggregate` or `Keyed` column, and `Count(o)` counts
   non-null cells in the reference evaluator, SQL Server and PostgreSQL (D16.6, D21). Closing non-null-fallback
   `Case` and `Coalesce` in ruling 1 ensures non-matching rows of an admitted conditional copy stay `Null` and are
   excluded from `Count(o)`, so a single matching row in a 5-row bucket fails `MinGroupSize = Some 3` and is dropped.
3. **Single-source join-suffix naming (`DataFrame.joinRightNames`) everywhere.** `Policy.advance`,
   `Policy.afterStep`, `Pipeline.Lineage.step` and `Lowering.joinTo` all now call `DataFrame.joinRightNames`
   directly instead of hand-rolling `c + "_right"`. Under a projection, any suffixed right column (`named <> orig`
   or ending in `_right`) carries `other.Rest`'s withheld lineage. `Policy.afterStep` rewrites a joined table's row
   policy predicate using the same `DataFrame.joinRightNames` mapping, removing the obsolete `rightName` helper and
   its `_right` collision refusal.
4. **Fail-closed `Policy.linOf` (`PolicyRefusal.UnresolvedColumnLineage`).** `Policy.linOf` no longer falls back to
   `noLin` when `name` is absent from `flow.Cols` and `flow.Rest` is `None`; it returns
   `Error(PolicyRefusal.UnresolvedColumnLineage(site, name))` with stable code `"DB-GRANT-LINEAGE-UNRESOLVED"`. Every
   step in `Policy.uses`, `Policy.advance` and `Policy.walkGrants` threads this `Result` fail-closed. In particular,
   a `Union` whose right source lacks a column of the left frame is now refused with `DB-GRANT-LINEAGE-UNRESOLVED`
   rather than silently stripping the right side's lineage.
5. **`MinGroupSize` combines with `List.max`.** `Policy.cost` splits bound combination into `tightestUpper`
   (`List.min`, for `MaxRows`, `MaxJoins`, `MaxGroupKeys`, `TimeoutSeconds`) and `tightestLower` (`List.max`, for
   `MinGroupSize`). The strictest lower bound across the model and every table read now governs every floored
   grouping.
6. **`Mean` and `Sum` over a `Keyed` grouping key stay in `Picked`.** In `Policy.advance` for `GroupBy(keys, aggs)`,
   `Sum` and `Mean` add `Set.intersect (asKey l) groupKeys` to `Picked`. Grouping by a `Keyed` column (under any
   rename or derivation) and taking its `Mean` or `Sum` keeps that column in `Picked`, so the output cannot reach the
   result (`KeyInResult`) or clear the key's grain (`KeyGrain`) in a later `GroupBy`. Aggregating a `Keyed` column
   over a *different* grouping key (`Set.intersect` empty) behaves as before.
7. **The surface.** Breaking in the `0.7.0` draft slot: `PolicyRefusal` (a closed union) gains
   `UnresolvedColumnLineage of site: PolicySite * column: string`, `Policy.codes` gains
   `"DB-GRANT-LINEAGE-UNRESOLVED"`, and `Policy.admit` now refuses pipelines that 0.6.1 admitted (exposing `Derive`
   expressions over `Aggregate`/`Keyed` columns, `_right_2` bypasses, mismatched `Union`s, `Mean`/`Sum` over a
   `Keyed` grouping key) and enforces the strictest (`List.max`) `MinGroupSize`.

## 2026-12-08 — D25: a host states which tables sit in a named schema, and the provider names them in two parts (Phase 65)

Through 0.6.0 a statement named a table by its physical identifier quoted as one identifier, so a table outside the
engine's default schema could not be read: a physical identifier `sales.orders` was sent as `[sales.orders]`, which
SQL Server answers with "Invalid object name" and PostgreSQL with "relation does not exist". `Dialect.QuoteIdentifier`
is `string -> string` and is called for tables, columns and minted aliases alike, so the dialect cannot tell a
table's position from any other. The provider can: a statement names a table in exactly two places, the `Scan` arm of
`Render` and the probe's `FROM`. Six rulings.

1. **The shape.** `Fuaran.DB.Provider` gains a record `SchemaTable` (`Physical`, `Schema`, `Name`), a sealed class
   `SchemaQuoting` and a module `SchemaTables`. `SchemaTables.state tables d` answers `d` with its `QuoteIdentifier`
   replaced by a `SchemaQuoting`, which IS a `string -> string` (it inherits `FSharpFunc<string, string>`): called, it
   quotes one identifier exactly as `d` did, and it carries the stated tables. `SchemaTables.quoteTable d physical`
   is a table as a statement names it: `Schema` and `Name`, each quoted by the dialect and joined by a dot, for a
   stated table, and the dialect's one identifier for any other. `Render` and `Probe` call it at their two table
   positions and nowhere else. It works over any dialect value, so neither dialect package changes; SQL Server
   renders `[sales].[orders]` and PostgreSQL `"sales"."orders"`, each part escaped as the dialect escapes it.
2. **Position safety, by construction.** Every position that is not a table's goes through the dialect's own
   quoting, unchanged, so a column, an output alias or a minted alias whose text equals a stated table's is one
   identifier. The suite states a scanned column, a minted output alias, a minted derived-table alias and the probe's
   change column and aliases as tables, and every kit statement and probe still differs from the unstated one only
   where the stated table is named. Nothing has to be refused for it. `PlacementLaws.requestTextIn` reads
   `QuoteIdentifier` as the single quoted form of a name, which this keeps exact.
3. **Stated by the host, never inferred.** Which table sits in which schema is the host's statement when it builds
   the dialect, as plan D7 has it: never read from a request, and never found by splitting an identifier on a dot,
   since a physical identifier may hold one. `Physical` is the model's identifier, so a model whose physical names are
   already `sales.orders` needs no change, and two tables of one name in two schemas are told apart. A statement with
   an empty part, or one physical identifier stated twice (in one call or over a dialect already stating it), is
   refused when it is built, with the reason. A second call adds to the first; a record copy of a stated dialect
   (`{ d with ... }`) keeps the statement, and a host that wraps `QuoteIdentifier` in a function of its own drops it.
4. **Additive, so a released consumer takes it without rebuilding.** No record gains a field, no union a case, and no
   signature changes: the surface guard reads the change against 0.6.0 as a contract that grew, non-breaking, in
   `Fuaran.DB.Provider` alone, and every other package's surface unchanged. A consumer compiled against 0.6.0 that is
   handed a stated dialect runs on the newer provider its host restores, which reads the statement off the value. The
   suite holds that with an executor compiled against the released 0.6.0 provider package and never against this
   source (`tests/Fuaran.DB.Tests.Released`). A host that states nothing holds the value it held, and its statement
   text is 0.6.0's byte for byte: a digest over every kit statement and every probe, per dialect, was taken before the
   change and is pinned.
5. **Why schema is not a model field yet, and when it is.** A `Schema` on `TableSpec`, or a field on `Dialect`, is the
   direct statement, and both are breaking: a record gaining a field breaks every full-literal construction of it, and
   released consumers construct both. The model's wire form would move too. So it waits for the next breaking version,
   where `TableSpec` may carry the schema and the host's statement become the default for a model that names none.
   Three-part (catalog-qualified) and cross-database names are not part of this ruling.
6. **The staging helpers stay single-part, and the legs are armed in CI.** `createTable`, `dropTable` and `insertRow`
   in each dialect module name a table too, but the provider never issues them; the suite's hosts seed fixtures
   through them, and a host that stages into a schema writes its own DDL, as both legs now do. The legs create a
   schema `sales` with a table `orders` and a table `orders` in the default schema by plain DDL, read both through the
   provider with `sales.orders` stated, and show the one-identifier name refused by the engine. CI runs both legs on
   every push against SQL Server 2022 and PostgreSQL 17 service containers; until this entry it ran neither.

## 2026-12-01 — D24: Fuaran.Core 0.46.0 and Fuaran.Compute 0.50.1, and a curve whose knots are a parameter (Phase 48)

The 0.6.0 draft was built against Core 0.45.0 and Compute 0.47.0, and a later commit raised Core alone to 0.46.0, so
the restore graph held Compute 0.47.0, built on Core 0.45.0, beside Core 0.46.0: two Cores for a consumer that pins
this repository's line. This entry moves Compute to the release built on Core 0.46.0 before 0.6.0 is cut. Four
rulings.

1. **The line.** `FuaranCoreVersion` stays 0.46.0 and `FuaranComputeVersion` moves from 0.47.0 to 0.50.1, the newest
   published Compute; nuget.org serves 0.50.1 with every `Fuaran.Core.*` dependency at 0.46.0, so a consumer that
   raises to the pair restores one of each (D14). 0.49.0 is built on the same Core and was considered; it is not the
   newest, and 0.50.0 was tagged and never published. Core 0.46.0's breaks are in its interface-description layer,
   which nothing here references, and needed no repair.
2. **Two `ColExpr` cases.** Compute 0.49.0 adds `InterpolateParam` (a curve whose knots are a list parameter) and
   0.50.0 adds `InterpolateBound` (that parameter bound to cells that are no knot list, which evaluation refuses as a
   type error naming it). Every closed match over `ColExpr` here (`Exprs.fs`, `Policy.fs`, the provider's
   `Lowering.fs`, the session's `Recording.fs`) names both, with no wildcard arm. Each reads its operand and no other
   column, as the literal curve does: knots are data, never a column. Under the provider, a curve is outside the
   declared subset however its knots are given, so both stay local (`ConstructExcluded Interpolation`), and an unbound
   knot parameter is refused by its name (`UnboundParam`) as an unbound list parameter is. The binding the provider
   already makes (`Transform.substituteListParams`) binds the knots, so a bound curve is the literal one. The
   recording keeps a curve's knot parameter and its bound cells, as it keeps a literal curve's knots.
3. **Class: breaking, and it rides 0.6.0.** The raised Compute types are in the public surface (`Reads.ofExpr` takes
   a `ColExpr`), and a closed union gaining cases breaks every exhaustive match a consumer wrote over it. 0.6.0 is an
   untagged draft that already advances the minor past `v0.5.0`, so the change rides it. No type or member this
   repository publishes moves, no rule id or refusal code moves, and the conformance set and the wire corpus are
   byte-identical: no fixture or stream holds a curve.
4. **What a consumer does.** Raise its own `Fuaran.Compute.*` pins to 0.50.1 and its `Fuaran.Core.*` pins to 0.46.0
   with 0.6.0, and add the two cases to any exhaustive match it wrote over `ColExpr`.

## 2026-11-28 — D23: seeded kmeans and bootstrap steps are ruled on by the rules there are, as a fit is (Phase 45)

D22 refused both `Fuaran.Compute` steps by name because no rule of the policy said what either may read or return,
and named the reopening: a ruling, per output table of each step, on what each rule says of it. This is that ruling.
Every one of the five tables is decided by a rule the policy already has, so no output stays refused by name and the
refusal is removed. No rule is added. Nine rulings.

1. **What each step answers** (Compute 0.47.0, unchanged since 0.45.0 added them). `KMeans` clusters named feature
   expressions, one clustering per group of its `GroupBy`, and answers `Assignments` (the input rows, in order, with
   `cluster` appended), `Centres` (a row per group and cluster: the keys, `cluster`, a coordinate per feature, `size`,
   `withinSS`) or `Summary` (a row per group: the keys, `k`, `restarts`, `iterations`, `withinSS`, `converged`,
   `seed`, and `silhouette` where asked). `Bootstrap` resamples a group's rows with replacement, or whole units named
   by its `Cluster` column, and answers `Replicates` (a row per group and replicate: the keys, `replicate`, one column
   per aggregate) or `Summary` (a row per group and aggregate: the keys, `aggregate`, `estimate`, `std_error`, and
   `lower` and `upper` where a level is stated). Each is seeded from Compute's pinned generator, group `g` drawing
   stream `g` of the seed, so the same spec over the same rows in the same order answers the same bytes on every host.
2. **Grants: every column either step reads is used row by row, as a fit's is** (`Policy.uses`; the fit's ruling is
   the nearest precedent and is followed, not widened). A clustering reads its keys and every column its features
   read; a resampling its keys, its cluster column and each aggregate's input. Under a row-level grant each is
   admitted; under an aggregate grant each is refused `AggregateOnly` (`DB-GRANT-AGGREGATE-ONLY`), usage "a
   clustering's input" or "a resampling's input"; under a keyed grant `KeyOnly` (`DB-GRANT-KEY-ONLY`), the keys
   included, as a fit's keys are; with no grant `ColumnNotGranted`. Every value either table states, the keys aside,
   carries the lineage of every column the step read, because each is computed from all of them: a centre from its
   cluster's rows, an assignment from every row's distance to every centre, a replicate's aggregate from its draw.
   The replicate's number and the aggregate's name are the spec's own and carry nothing. A column read after an
   earlier grouping carries that grouping's lineage, so a clustering of floored aggregates over an aggregate-only
   column reads what the floor already released and is admitted at the aggregate level.
3. **The group floor governs neither step** (D21's floor counts a group's contributors to an aggregate input, and
   these are not aggregates it can bound). `Assignments` returns input rows: one contributor each, so there is no
   group to count, and the assignment of a row is read from that row. `Centres` is a mean per cluster, and a cluster
   is not a group of the `GroupBy`: a cluster of one row has that row as its centre, whatever the group's count.
   `Summary`'s statistics are read from every row of the group, one row's distances among them. `Replicates` repeats
   a group's rows many times over: each replicate draws as many rows as the group has, with replacement, so a draw
   of one row every time is a replicate of one contributor, and its aggregate is that row's value; over many
   replicates such a draw is likely for a small group. A floor counted in contributors over the group therefore
   bounds no replicate, and `Summary`'s interval is read off the replicates' values. The floor's rewrite (a count and a
   filter after a `GroupBy`) has nothing to attach to in either step, and inventing a per-cluster or per-replicate
   floor is a new rule, not taken. So an aggregate-only input is refused by ruling 2, never floored.
4. **Row policies apply before the step.** Neither step brings in a table, so a row policy of the source is the
   pipeline's first `Filter`, before the step, as for every other step: the step clusters or resamples only the rows
   the subject may read. `afterStep` answers no filter for either.
5. **The limits.** The grouping-key cap counts each step's `GroupBy` (`groupKeys`). Neither is a join. A resampling
   can return more rows than reach it (`Replicates`: a group's row per replicate; `Summary`: a row per group and
   aggregate), so it may not follow the bounding `Limit` (`grows`). A clustering cannot: `Assignments` is its input
   rows, `Summary` a row per group, and `Centres` at most `k` rows per group, the evaluator refusing a group with fewer
   rows than `k`. The row ceiling and the timeout read the statement and the result, as for a fit; the work a
   resampling does locally grows with its replicate count, as a fit's with its passes, and no limit here bounds local
   work. A cap on it would be a new rule, not taken.
6. **A count or a seed written as a param** (`Slot.Param`). This repository's param rule is that the policy refuses a
   param only where it must read the value: the bounding `Limit`'s count (`LimitUnbound`) and a sort key, which would
   name an identifier (`UnboundSortKey`). No rule reads `k`, the replicate count or the seed: a seed decides which
   rows are drawn, never which columns are read or how many rows return, and ruling 5 holds for any count. So each
   is admitted as written and the provider binds it from the scalar bindings (`FoldSplit.bind`, an int cell, a seed
   widened to 64 bits), as it binds a `Limit`'s. One the bindings do not hold stays a param, and the step is refused
   where it is evaluated, by Compute, naming the slot. A step written with no seed is not expressible in the type
   (the seed has no default), and its wire form with no `seed` member is refused by Compute's decoder.
7. **Where each step runs.** No dialect lowers either step: `Lowering.walk` places the fold boundary at it by name
   (`VerbNotLowered(step, "kmeans")` or `"bootstrap"`), never dropping it, and `FoldSplit.finish` runs it, and every
   step after it, in the reference evaluator over the statement's rows; `explain` and `describe` say so. A seeded
   step reads its rows in order, and a statement's rows have none, so a request whose answer must replay sorts on a
   key that orders every row before the step; that sort does not lower either (`UnpairedSort`), so the order the
   step reads is the reference's. The conformance fixtures and the seeded session streams are written that way.
8. **The checks over `Transform`.** Every match in `Policy.fs` and `Pipeline.fs` has the step's real arm, with no
   wildcard, so the next case the algebra gains stops the build again. The pipeline check's lineage (D19) keeps every
   column through `Assignments`, which adds `cluster` as a computed column, and keeps only the grouping keys through
   the other tables, as a grouping does; a grouped operand's provenance (D16) follows the same rule. A clustering's
   features are unit-checked as a derive's expression is, under the evaluator's label `kmeans feature '<name>'`; a
   resampling's aggregates read columns by name, as a grouping's do. The session's recording is unchanged (a
   clustering's features redacted as a fit's terms, its count and seed kept); the AI-tools surface reads and edits the
   model, never a pipeline, and is unaffected.
9. **Class: breaking.** `PipelineRefusal.StepNotAdmitted` is removed from a closed union, which breaks every match a
   consumer wrote naming it; a pipeline D22 refused may now be admitted, or refused by another rule's code. 0.5.0 is
   tagged, so the standing 0.5.1 draft (the Compute 0.47.0 line, unreleased) advances to 0.6.0. The conformance set
   gains one fixture per table (117), and the wire corpus five seeded session streams; its two D22 streams are now
   refused by the grant's code. D22 ruling 6 is closed by this decision. *Reopen* for a ruling that a keyed grant may
   key a fit, a clustering or a resampling (the three together), or for a floor that counts a cluster's or a
   replicate's contributors: either is a new rule.

## 2026-11-24 — D22: Fuaran.Core 0.45.0 and Fuaran.Compute 0.46.0, and kmeans and bootstrap steps refused by name (Phase 44)

`Fuaran.Compute` 0.45.0 added two `Transform` cases, `KMeans` and `Bootstrap` (wire tags `kmeans` and `bootstrap`),
each seeded from a pinned generator. Every exhaustive match over `Transform` here stopped compiling, which is what
they are written closed for, and no rule of the policy says what either step may read or return. Six rulings.

1. **The line.** `FuaranCoreVersion` moves from 0.42.0 to 0.45.0 and `FuaranComputeVersion` from 0.44.0 to 0.46.0,
   the newest published pair; Compute 0.46.0 is itself built on Core 0.45.0, so a consumer restores one of each
   (D14). The raise needed two repairs besides the steps, neither of which moves a contract: Core 0.45.0 makes
   `RuleFamily` opaque, so the dataset model's five families are built with `Validator.wholeTree` (each runs over the
   root, the whole-tree shape), their ids, order and defects unchanged; and Core 0.43.0 added a `Grant` of its own
   in the `Fuaran.Core` namespace, which `open Fuaran.Core` puts in front of this namespace's in `ModelProjection.fs`,
   so that file names `Fuaran.DB.Grant` in full. The public `Grant` is not renamed.
2. **The refusal is a pipeline refusal: `PipelineRefusal.StepNotAdmitted(step, kind)`**, `kind` the step's wire tag.
   Under the policy it is `PolicyRefusal.Pipeline`, code `DB-PIPELINE`; no new `DB-` code. No existing case fits:
   each names something the model does or does not hold, and a step's kind is not a fact about the model. A new
   `PolicyRefusal` case with a code of its own was considered and not taken. The pipeline check
   (`validator:Fuaran.DB.PipelineAgainstModel`) cannot walk either step's lineage at this version either, and every
   caller reaches it first: the policy, the projection's requester-side check and the session. Refusing there
   refuses everywhere with one spelling, where a policy code would leave the validator answering for a step nothing
   here decides, and would add a code that a consumer must learn and the phase that admits the steps would retire.
3. **Before anything.** The check refuses such a step before it walks anything, in the pipeline or in any grouped
   operand's (then as `Operand(name, StepNotAdmitted(i, kind))`, `i` counted within the operand), so no other
   refusal stands in front of it: a pipeline carrying one is always refused by name. Nothing is lowered or
   evaluated; the session records the request as received and the refusal's code, and nothing after it.
4. **Every match over `Transform` names both cases, with no wildcard arm** (`Exprs.fs`, `Pipeline.fs`, `Policy.fs`,
   the provider's `FoldSplit.fs` and `Lowering.fs`, the session's `Recording.fs`), so the next case the algebra
   gains stops the build again. What each step reads is stated as it is (a clustering its keys and its features'
   columns; a resampling its keys, its cluster column and its aggregates' inputs), and neither brings in a source.
   Where a match must still answer for a refused step, it gives the most restrictive answer it has: no provenance
   and no lineage through it; every column reaching it used row by row and carried as a row value, the rows keyed on
   all of them; it may add rows (so it cannot follow the bounding `Limit`) and counts against the join cap; its
   keys count against the grouping-key cap; a row policy cannot follow it; its unit check is the refusal itself. A
   dialect refuses each by name (`VerbNotLowered`), never drops it. A refused request is still recorded, so the
   recording redacts a clustering's features as it does a fit's terms, its count and seed staying as a fit's
   control slots do; a resampling carries no expression.
5. **Class: breaking.** `PipelineRefusal` is a closed union, so a case added to it breaks every exhaustive match a
   consumer has written; the raised Core and Compute types in the public surface break it already. 0.4.0 is tagged,
   so the change advances the minor to 0.5.0. The wire corpus gains a session stream per step: received as written,
   then refused `DB-PIPELINE`. A reader of 0.4.0 refuses either stream at the step's tag, which its Compute does not
   know.
6. **What reopens it.** A ruling, per output table of each step, on what the policy's rules (grants at each level,
   the group floor, row policies, the limits) say of it: then the refusal is narrowed to the outputs no rule
   decides, or removed. Until then this release admits neither step. *Closed 2026-11-28 by D23: every output is
   decided by a rule the policy has, and the refusal is removed.*

## 2026-11-17 — D21: the group floor drops a group for too few contributors, not for none (Phase 43)

The floor (D5.5, kept by D18.5) kept a group only when every counted input had at least the model's floor of
contributors. That dropped a group whose count for one input was zero, at any floor, the floor of 1 included. D20.6
found the first consumer's shoppers roll-up emptied by it under the keyed grant: one grouping counts the customer key
four times, three of them as copies chosen by a condition, and a group with no new shopper, or none returning, has a
count of zero for that copy. A floor cannot be declared as zero, and an undeclared floor is refused, so a model had no
way to say "no minimum". Eight rulings; D5.5 and D18.5 are amended in place, and D20.6's reopen clause is closed.

1. **The rule.** A group is dropped when some counted input has at least one contributor and fewer than the floor.
   An input with no contributor does not drop it, with one condition above a floor of 1 (ruling 2): some counted
   input has at least the floor's contributors. At a floor of 1 the floor drops nothing, which is what "no minimum
   group size" means. With one counted input, above a floor of 1, the rule is the comparison it always was, a count
   at or above the floor; with several it is a conjunction: each count none or at the floor, and some count at the
   floor. **The argument.** A count of zero says that no row of the group holds a value for the input. It names no
   value and no contributor: there is no one in that answer to be fewer than the floor. What it does say is a fact
   about each of the group's rows, that the input is absent from it, and a fact about every row of a group is a fact
   about that many contributors. So a zero is as safe as the group is large, and the floor needs the group shown to
   be at least the floor's size. A contributor is a present cell, one per row, so an input counted at the floor
   shows that many rows, and a zero beside it says one thing about each of them: the kind of answer a count at the
   floor already gives (that every one of its rows holds the input), which D5.5 admits.

2. **Why the rule as filed is narrowed: a zero over fewer rows than the floor is about them.** The phase was filed
   with "an input with no contributor does not drop the group", unconditionally. Checked at a floor above 1, that
   keeps a group of one row whose only counted input is zero. A copy of a classified column chosen by a condition on
   its own value is admitted (a `Derive` carries what it reads, a use refused at no level), and its count is floored.
   Under `Keyed`, a grouping on row-level columns counting `Case(key = 'x', key)` would keep a one-row group whose
   count is zero, telling the reader that the row's key is not `'x'`: an answer about one contributor, below the
   floor. Under `Aggregate` the plainest case does it: `Count(salary)` is zero exactly when the one row's salary is
   absent, and under `Aggregate` a presence is the column's row value (D20.3). The floor used to drop both groups, and
   with the condition of ruling 1 it still does: no count in either is at the floor. **What the condition costs.** A
   group of the floor's rows or more in which every counted input is zero is dropped, because no count shows how
   many rows it has. The algebra has no row count (D16.6: every aggregate names a column, and `Count` counts its
   present cells), so showing it would add a counted constant to every floored grouping, for a group that answers
   nothing but zeros and nulls. Recorded, not built.

3. **The alternatives D20.6 named, and why neither was taken.**
   - **Counting the group's rows instead of each input's members.** Weaker, not stronger: a group of the floor's
     rows with one contributor to an input passes, and a `Sum` or a pick of that input is that contributor's value.
     The count per input stays the floor; the group's size enters only as ruling 1's condition on a zero, read off
     the counts the floor already takes.
   - **Withholding one aggregate below the floor instead of its group.** At floors above 1 it is the more useful
     rule: a group keeps its other answers. It is not built, because the simpler rule is defensible and because it
     costs three things. Every aggregate over a floored input becomes a `Case` on its count, so a result column that
     was never null may be, and a withheld answer reads the same as an aggregate over no contributor unless a flag is
     returned beside it. Each dialect lowers a different rewrite, and the recorded rewrite grows with it. And it
     widens differencing: a group returning its total beside all but one of its parts returns the withheld part by
     subtraction, so withholding needs its own complement rule before it holds. It stays a candidate for a consumer
     that wants it at a floor above 1, with that argument answered first.

4. **A finding outside this phase: the floor counts each input, never the difference of two.** A grouping counting
   a key and a copy of it chosen by a condition, at 5 and 4 under a floor of 3, is kept before this phase and after
   it, and tells the reader that one row fails the condition; summing a classified amount and the same copy of it
   gives that one row's amount by subtraction. It holds at 0.3.0 under `Aggregate`, and under `Keyed` since D18. This
   phase does not introduce it, and the zero ruling 1 admits does not widen it: beside a count at the floor, the
   difference with a zero is that count. *Reopen* D5.5 with a complement rule (each conditionally chosen copy's
   complement in its group, counted, also none or at the floor) if a grant must hold against a subject who writes
   its own pipelines, which is the subject the floor is for.

5. **What an aggregate answers over no contributor.** A kept group can now carry aggregates over an input no row
   holds. `Count` and `CountDistinct` answer 0; `Sum`, `Mean`, `Min` and `Max` answer null, the absence of an
   answer, never 0. The reference evaluator answers so, and both shipped dialects answer the same; a probe pipeline
   over the staged rows pins it in the reference and every dialect at floors of 1 and 2, and runs on each engine
   where its leg is armed. Under `Keyed` a key's pick over no contributor is null, held as a key as D18.4 holds any
   pick.

6. **The recorded rule and the wires.** `GroupFloorApplied(step, floor, columns)` keeps its shape and its spelling:
   it records that the floor was applied, at which floor and over which columns, and the rule applied is this one.
   The session records the rewritten pipeline, which carries the filter as applied. With one counted input above a
   floor of 1 that is the same comparison as before, so no vector in the corpus moves (`keyed.jsonl` counts one input
   at a floor of 2, and keeps its bytes); with several it is the conjunction, written with the `or` and `eq` the wire
   already carries. A session test pins a two-input floor recorded, round-tripped and run.

7. **The proof on the staged shapes.** Under the keyed grant each of the six answers exactly the rows it answers
   under the row-level grant, in the reference evaluator and on each engine where its leg is armed, and each answers
   rows. The test that pinned the shoppers roll-up's empty answer now pins the equality. Seen red: with the floor of
   0.4.0 before this phase, three tests fail, the equality among them.

8. **The surface.** No public member is added or removed. Behaviour moves for an existing consumer, so the change
   is breaking in what it answers: at a floor of 1, a grouping keeps a group in which a counted input is zero (0.3.0
   dropped it); above it, a grouping with several counted inputs keeps a group in which one is zero and another is
   at the floor. A pipeline that returned fewer groups returns more. A grouping with one counted input above a floor
   of 1 answers as before, and so does every refusal.

**The evidence.** SQL Server 2025 LocalDB 17.0.4025.3 (Express Edition, 64-bit), collation
`SQL_Latin1_General_CP1_CI_AS`: the six staged shapes, admitted under the keyed grant, agreed with the reference, and
so did the empty-input probe at floors of 1 and 2; the kit's 112 fixtures, 110 agreed and 2 differing as pinned, 0
differing unexpectedly. PostgreSQL 18.7 (Debian 18.7-1.pgdg13+2, 64-bit) in a local container, database collation
`en_US.utf8`: the six shapes and the probe at both floors agreed; 112 fixtures, 111 agreed, 1 differing as pinned, 0
differing unexpectedly, and over the ICU root locale 111, 1 and 0. No conformance database survived either run.

## 2026-11-17 — D20: a keyed column's presence may be tested, and the test is not the key (Phase 42)

D18.2 refused every row-wise use of a keyed column but a grouping key or a join key, a predicate included. Phase 41
found the first consumer's six pipelines refused under the keyed grant for one reason (D19.7): they test whether a
key is present. The order stage keeps the orders of a known customer with a non-blank test of the customer key, and
the line stage labels an order without lines by testing, after a left join, whether the line's order key is null,
then groups and sorts by those labels. A presence test says whether a row has a key. It does not say which. Seven
rulings; D18.2 is amended in place, and D19.7's reopen clause is closed.

1. **What a presence test is: a closed set of forms over one name.** `IsNull` of the name; a comparison, `Eq` or
   `Ne`, of the name against the empty text; and the same comparison of the name's `Coalesce` with the empty text,
   which is how the consumer writes "not blank". Either operand may stand on either side, and a negation is `Not`
   of one, which the walk reaches as it reaches any `Not`. The name must carry one model column UNCHANGED: through
   a projection's rename, a grouping key, a join (a joined side's `_right` name included) and a grouped operand's
   output, and never through a derivation, a pick (D18.4), a union, a pivot or a model step. A derivation's nulls are
   its own, and may say anything about the key it read (a derivation null exactly when the key is one value is a
   test of that value), so the check does not read through one, as D19.2 does not for a relation. **Declined**, and
   each stays a predicate on the key: a comparison with any other literal, with a parameter or with another column;
   a `Coalesce` with any other fallback or a third member; an ordering against the empty text, which over text is
   the same question but over any other type is not, and which the set does not need; a pattern; a length; a
   membership, even of the empty text alone (the phase's charter keeps membership refused, and `Eq` asks it); and a
   null test of an expression over the column (`Upper`, `Trim`), whose answer is the expression's.

2. **Where it is admitted: a filter's predicate and a `Case`'s condition**, anywhere inside either, beside reads of
   other columns, in the pipeline and in a grouped operand. A presence test elsewhere in a `Derive` (a boolean
   column computed as `IsNull` of the key) carries the key as before: it is the same bit, and the phase's charter
   places the admission at the condition, where the consumer writes it; a host writes the column as a `Case`. Under
   `Aggregate` nothing changes, and a presence test is refused as D5.4 refuses it: that level withholds the
   column's rows one by one, and whether a given row holds a value is one row's fact about it. `Keyed` withholds the
   value and the grain, and a presence answers neither.

3. **Its result is not the key.** The walk records what a presence test reads as the column's presence, apart from
   its value. Under `Keyed` a presence is neither the key's value nor its grain: a label chosen by one may be grouped
   on, sorted by, joined on and returned, and a grouping keyed on such a label does not set the key's grain (D18.3).
   The branches of the `Case` keep their own lineage, so a branch or a default that answers the key is still the key
   (`DB-GRANT-KEY-IN-RESULT` when returned, `DB-GRANT-KEY-ONLY` when sorted by), and so is a `Coalesce` of it. Under
   `Aggregate` and `RowLevel` a presence is the column's row value exactly as before, so nothing a subject holding
   either level reads moves: the same pipelines are refused with the same refusals, and the floor counts the same
   columns.

4. **What it does not change.** The grain ruling (D18.3): a presence filter after a grouping keyed on the key leaves
   the rows at its grain, and the result is refused as `KeyGrain`. The key-in-result ruling, the picks (D18.4) and the
   group floor (D18.5) stand as written. The floor counts a keyed column's values and picks, which is what it was
   written over; a presence folded into an aggregate is neither, and is counted only under `Aggregate`, where it is
   the column's row value.

5. **The proof on the staged shapes.** All six are admitted under the subject holding the keys at `Keyed` and every
   other column row by row, as written: the five that end in a grouping lower in full with an empty local suffix in
   the reference dialect and both shipped dialects, and the sixth places its boundary at its first cast, right after
   the grouping to its grain. The lowering and placement acceptance moved from the row-level grant to the keyed one,
   and the tests that pinned the two refusals now pin the admissions, each naming the presence test's column at the
   keyed level among the granted columns. Seen red: with the walk of 0.4.0 before this phase, six tests fail, the
   admissions among them. The policy tests pin the smuggling cases by name: a comparison with a non-empty literal
   either way, with a parameter, with another key outside a join, an ordering, a pattern, a length, a membership, a
   null test of an expression over the key, a presence test of a `Case` that answers the key, a presence test of a
   derived name (an identity derivation included) and of a key's pick, a `Case` whose branch answers the key
   (returned, and sorted by), the key's `Coalesce` returned, a bare null test returned, and a presence filter that
   does not reset the key's grain.

6. **A finding the floor stands on: the shoppers roll-up is emptied under the keyed grant.** Its last grouping
   counts four columns carrying the customer key, three of them chosen by a condition (the shoppers with a spend, the
   new ones, the returning ones). Under `Keyed` the floor counts each (D18.5) and keeps a group only when each has a
   member, so a group with no new shopper, or none returning, is dropped; on the staged rows no group has both, and the
   reference answers no rows. The other five shapes answer exactly what they answer under the row-level grant, and a
   test pins both facts. The floor stands as written, as this phase was charged: a consumer counting several
   conditional copies of a key in one grouping, under a keyed grant, loses each group where any copy has no member.
   *Reopen* D18.5 if such a roll-up is wanted with a floor, with an argument for counting the group's rows rather
   than each keyed input's members, or for withholding one aggregate below the floor rather than its group.
   *Closed 2026-11-17 (D21, Phase 43):* reopened and decided. The floor drops a group for too few contributors to
   an input, not for none, while some input shows the group at the floor's size; at a floor of 1 it drops nothing.
   Neither alternative was taken (D21.3). The shoppers roll-up now answers under the keyed grant exactly what it
   answers under the row-level grant.

7. **The surface.** No public member is added or removed, and no wire moves: a refusal is narrowed. Pipelines that
   0.3.0 and Phase 40 refused under `Keyed` as `KeyOnly` or `KeyInResult` because they tested a key's presence are
   admitted; under `Aggregate` and `RowLevel` nothing moves.

**The evidence.** SQL Server 2025 LocalDB 17.0.4025.3 (Express Edition, 64-bit), collation
`SQL_Latin1_General_CP1_CI_AS`: the six shapes, admitted under the keyed grant, agreed with the reference; the kit's
112 fixtures, 110 agreed and 2 differing as pinned, 0 differing unexpectedly. PostgreSQL 18.6 (Debian
18.6-1.pgdg13+2, 64-bit) in a local container, database collation `en_US.utf8`: the six shapes agreed; 112
fixtures, 111 agreed, 1 differing as pinned, 0 differing unexpectedly, and over the ICU root locale 111, 1 and 0.
No conformance database survived either run.

## 2026-11-17 — D19: a declared relation is followed through a rename and after a grouping (Phase 41)

D4.2 admits a join only along a relation the model declares. The check compared the join's column names with the
relation's as written, at the step where the join stands, while the provider already followed each left key to the
model column it came from (D4.3) and policy follows every read the same way (D5.3). So a join written after the
left key was renamed was refused as undeclared although it joins the declared columns, and the first consumer's
staged pipelines (an order stage and a shopper stage, each a grouping, then joins on their keys) could not be
written as they are. Seven rulings.

1. **The check follows lineage.** Each column name reaching a step resolves to the model column it carries
   unchanged, or to what took it away. A projection carries its sources under their new names; a join to a
   model table or to a grouped operand brings in the right side's columns, a name the left already carries
   suffixed `_right` as the reference names it (an operand's columns through `Operand.provenance`, D16.2); a
   grouping keeps its keys; an intersection or a difference keeps the left rows. A join is admitted when every
   left key resolves to a column of one table, and the model declares a relation between that table and the joined
   one on exactly those column pairs, either way round. A key that resolves to nothing is refused as
   `UnresolvedJoinKey`, naming what it resolved to: "is derived at step 3", "is the aggregate Max of 'customer_id'
   at step 1, where the grouping keeps 'channel' as its keys", "comes through the union at step 1". A key that
   resolves to a model column on no declared pair is `UnrelatedJoin`, as before.

2. **A derivation is not a model column, even one that copies.** `Derive("k", Col "k")` resolves to "is derived";
   so does a window's output, a pivot's or unpivot's value columns, and everything after a union or a model step.
   The relation is a statement about model columns, and a derivation is a statement about an expression; the check
   does not read expressions to decide whether one is the identity. **This newly refuses** two shapes 0.3.0's check
   admitted by name: a derivation or an aggregate given the relation's column name, and a key renamed to that name
   from another column. 0.3.0's provider never lowered either (its lowering already read lineage), so a host that
   reached the provider through the check ran them locally; now the check names them. Nothing that resolves to the
   declared columns is refused, and nothing is newly admitted that 0.3.0 refused for a reason other than its name.

3. **A grouping keeps or loses a relation, and the refusal says which.** A grouping whose keys include the
   relation's column keeps it; an aggregate of the column, `Max` included, loses it, and the refusal names the
   aggregate and the keys the grouping kept. A grouping that drops the column leaves a name the rows do not carry,
   refused as `UnknownColumn` with the members that remain. This is stricter than D18.4, which holds a key's `Min`,
   `Max` or `Median` as the key for policy: a pick answers one of the group's values, but the relation is between
   columns, and the check does not admit an aggregate as a column. A pipeline that wants the key after a grouping
   keeps it as a grouping key, which is how the acceptance pack's order stage is written (ruling 6). *Reopen if* a
   consumer needs a pick of a key to join, with an argument that the check can verify the pick is functional.

4. **The provider needed no new form.** The premise was that the provider must learn to lower a join whose left
   side is a grouped pipeline. Checked against the tree: every relation already renders as a nested select, so the
   left side of a join is a derived table whatever it holds, and the lowering already followed each key through
   renames and grouping keys (`Col.Origin`). What placed the boundary in the measurement the phase was filed from
   was a key taken as an aggregate (`Max` of the customer key, grouped on the order key), which has no origin; with
   the key kept as a grouping key the same pipeline lowered in full. The phase therefore changes no lowering and no
   dialect, and every statement 0.3.0 wrote is the same text. It adds what proves the form: the placement laws gain
   the law "a join whose left side is a grouping on the relation's key, or whose key a projection renamed, equals the
   reference's join", with sample adequacy over each kind and the renamed key, eight templates (four kinds after a
   grouping, a rename, a grouped left side joined to a grouped operand, a re-aggregation after the join, and a key
   the grouping aggregated, which places the boundary), and its falsifier as a permanent test: an engine whose join
   matches a null key, which the null key's group exposes. Widening the sample left `unpinnedClock` unreached on the
   fixed seed; the generator now draws a case with no pinned clock a third of the time, and two more templates read
   the clock, so the refusal is reached by the draw rather than by hunting a seed. The kit gains `Fixtures.staged`,
   five fixtures over a seed whose customer key holds a null and repeats.

5. **What still does not lower is stated.** A join between two stages neither of which is a model table is refused
   by the check by name (`UnknownTable`): the model holds no such source, and a stage is not an operand, which
   reads one table. A host joins two results itself. A tail `Unpivot` never lowers (`VerbNotLowered`), and a cast
   to decimal is outside the subset (`ConstructExcluded`). `FoldSplit.suffix` answers the planned steps after the
   boundary, and `FoldSplit.describe` names them, so a host can assert that its suffix neither groups nor joins:
   that it reads only rows already at the grain it returns.

6. **The acceptance pack: the first consumer's shapes, as structure.** The test sample gains a neutral retail model
   (order headers, order lines, customers, web orders; an order key and a customer key, classified together; three
   relations; a group floor of one) and six pipelines with the consumer's structure: an order stage grouping the
   counted orders on both keys, then a left join to a grouped shopper operand on the customer key and to a grouped
   attribution operand on the order key, derived labels, and a projection renaming the keys; a line stage joining
   the lines on the renamed order key, after the grouping; and five roll-ups to a coarser grain (orders, lines,
   shoppers, new shoppers' products, campaigns) and a sixth (quality checks) that joins a first-orders operand on the
   shopper's suffixed key, re-aggregates by day and store, and ends in casts and an unpivot. Each ends in `Sort`
   then `Limit`, and each uses deterministic aggregates (`Max` where the consumer wrote `First`). Under a grant
   holding the keys row by row, the five lower in full with an empty local suffix in the reference dialect and both
   shipped dialects, and the sixth places its boundary at its first cast, right after the grouping to its grain;
   all six equal the reference evaluator through the in-memory interpreter and on both engines.

7. **Under the keyed grant, two refusals of D18 meet the shapes, and neither is bent.** The order stage keeps the
   orders of a known customer with a predicate on the customer key (a non-blank test), which D18.2 refuses as
   `KeyOnly` ("a filter predicate"); every shape inherits it. With that predicate alone removed, the orders,
   shoppers and campaigns shapes lower in full under the keyed grant and the quality shape to its grain; the lines
   and new-products shapes are still refused, because the line stage marks an order without lines by testing the
   line's order key for null inside the derives of its labels, so policy's lineage carries the key into those labels,
   and sorting by a label is a key used as a sort key. Both are findings about the keyed level and the shapes
   together, pinned by a test that names each refusal: the check and the provider admit and lower the shapes as
   written, and what refuses them is the policy's ruling, which this phase does not amend. *Reopen* D18.2 if a
   null test of a key (one bit, answered for a whole group) should be admitted as a predicate or a condition, or
   the consumer writes those two tests over a column that is not a key. *Closed 2026-11-17 (D20, Phase 42):* the
   first condition was met. D18.2 now admits a presence test of a keyed column as a filter predicate and as a
   `Case`'s condition, and its answer carries no lineage of the column, so all six shapes are admitted under the
   keyed grant as written.

**The evidence.** SQL Server 2025 LocalDB 17.0.4025.3 (Express Edition, 64-bit), collation
`SQL_Latin1_General_CP1_CI_AS`, through the instance's named pipe with `Encrypt=false`: 112 fixtures, 110 agreed,
2 differing as pinned (as in D16), 0 differing unexpectedly; the six shapes agreed. PostgreSQL 18.6 (Debian
18.6-1.pgdg13+2, 64-bit) in a local container, database collation `en_US.utf8`: 112 fixtures, 111 agreed, 1
differing as pinned, 0 differing unexpectedly; the six shapes agreed; over the ICU root locale, 111, 1 and 0. Every
new fixture agreed on both engines. No conformance database survived either run.

## 2026-11-17 — D18: a keyed grant, under which a classified column keys a grouping or a join and never reaches the result (Phase 40)

A grant had two levels. Under `Aggregate` a grouping key and a join key are row-wise uses and are refused (D5.4), and
under `RowLevel` a statement returning the column is admitted. A consumer's cubes join their tables on a
pseudonymous key and group on one before aggregating to the grain they return, and the consumer's rule is that such
a key may be used inside the database and never leave it. Neither level states that rule: the first refuses every
cube, the second admits a statement returning the keys. This decision adds the level between them. Nine rulings.

1. **The level is `GrantLevel.Keyed`, between `Aggregate` and `RowLevel`.** The name says what the column is for
   in a pipeline: it keys. `KeyOnly` was considered and declined, because the level also admits everything
   `Aggregate` admits as an aggregate's input, and a name saying "only" would be false; `JoinKey` was declined as
   naming one of the two uses. The refusal that names a use outside the level is still called `KeyOnly`
   (`DB-GRANT-KEY-ONLY`), since there the word describes the subject's limit, as `AggregateOnly` does.

2. **What it admits, and what it refuses, by lineage (D5.3).** A column held at `Keyed` may be carried by a
   `Project` or `Derive`, folded into a grouping aggregate other than `First` and `Last`, and used as a grouping key
   or a join key on either side, in the pipeline and in a grouped operand (D16). Every other use of its value is
   refused as `KeyOnly`, naming the step, the model column and the use: a predicate, a sort key, a window or pivot
   input, a row compared whole, a model fit's or a prediction's input, `First` and `Last`. A result column that
   carries its value, under any name and through any derivation, is refused as `KeyInResult`
   (`DB-GRANT-KEY-IN-RESULT`), naming the result column and the model column. Lineage is the walk D5.3 already
   makes, so a rename, a `Derive`, a join's `_right` suffix and an operand's output do not get the value out.
   *Amended 2026-11-17 (D20, Phase 42):* the first consumer's pipelines test whether a key is present (a filter
   keeping the rows with a non-blank customer key, and labels chosen by whether a left join found a line), and this
   ruling refused both as predicates on the key (D19.7). A presence test, D20.1's closed set of forms over a name
   carrying the column unchanged, is admitted as a filter predicate and as a `Case`'s condition, and the value it
   answers carries no lineage of the column. Every other predicate stays refused as written, as do the branches of
   a `Case`, which keep their own lineage.

3. **A result still at the key's grain is refused.** The walk now tracks the model columns the rows are grouped
   or joined on: a grouping sets them to its keys (a `Pivot` index and a fit's group keys likewise), and a join of
   any kind, semi and anti included, adds the keys it reads on both sides and, for a join that keeps the
   operand's rows, the operand's own. When the result is reached and any of them is held at `Keyed`, the pipeline
   is refused as `KeyGrain` (`DB-GRANT-KEY-GRAIN`), naming the column. So every grouping or join keyed on such a
   column must be followed, before the result, by a grouping that is not. The argument for refusing, the
   default the phase put to the test: a row per key with the key withheld still says, row by row, what is true
   of one customer or one order, which is what the consumer's rule keeps in. Its answers become identifying by
   combination (a row whose other columns are rare names its key as surely as the key would), and the policy
   cannot know which combinations are rare; and a host that wants the key's grain wants a row-level grant,
   which says so. Admitting it would make `Keyed` a renaming of `RowLevel` with one column dropped. A semi or
   anti join keyed on the column is refused on the same terms: it is a membership test on the key, and its rows
   are at the left table's grain, which the key decided. What the walk cannot see: a grouping keyed on another
   column that is functionally one row per key (a name, say) is not the key's grain to this check; the grant
   over that column decides what it may reveal. *Reopen if* a consumer needs a key's grain inside a result that
   is then reduced outside the database, with an argument the check can verify.

4. **A key's `Min`, `Max` or `Median` is a key.** Each answers one of the group's values (a `Median` of an
   odd-sized group exactly, of an even-sized one the mean of two), so over a keyed column the answer is held as
   the key itself: the walk records it as a pick of the column, and under `Keyed` a pick is the column's value. It
   may key a later grouping or join, and may be counted or folded into another aggregate (counted distinct, for
   instance); it may not reach the result (`KeyInResult`), be filtered on or sorted by (`KeyOnly`). Under
   `Aggregate` and `RowLevel` a pick is an aggregate, as before, so D5.5's record that `Min` and `Max` over a group
   at the floor answer one row's value is unchanged for those levels. The other aggregates (`Count`,
   `CountDistinct`, `Sum`, `Mean`, `StdDev`) answer no member of the group, and their answers leave, floored, as
   under `Aggregate`. Refusing `Min` and `Max` outright was the stricter alternative; holding the answer as a key
   keeps the value in as surely, and keeps what a key's pick is good for inside the statement.

5. **The group floor is unchanged (D5.5).** A grouping that aggregates a column held at `Keyed`, or a pick of one,
   takes the floor rewrite exactly as one over an `Aggregate` column does: a `Count` per such input, a `Filter` at
   the model's floor, a `Project` back. An undeclared floor is still refused (`DB-GROUP-FLOOR-UNDECLARED`). A
   grouping keyed on the column and aggregating only row-level columns needs no floor, as before; the grain
   ruling, not the floor, keeps its rows out of the result. *Amended 2026-11-17 (D21, Phase 43):* the rewrite stands
   and its filter changes, for this level and every other: a group is dropped when some counted input has at least
   one contributor and fewer than the floor; a zero does not drop it while another input is at the floor; a floor of
   1 drops nothing. Several conditional copies of a key counted in one grouping no longer empty it (D20.6).

6. **The levels are not a chain, and a keyed grant governs an aggregate one.** Ruling 4 makes `Keyed` refuse a
   result `Aggregate` admits (a key's `Min`), and `Keyed` admits keys `Aggregate` refuses, so neither covers the
   other; `RowLevel` covers both. `Policy.level` over grants holding one classification at both `Aggregate` and
   `Keyed` answers `Keyed`: the keyed grant is the statement that the value never leaves, and a second grant
   should not quietly cancel it. `ModelProjection.isBreaking` reads the order as it is: a grant changed between
   `Aggregate` and `Keyed`, either way, is breaking, and a change to `RowLevel` is not. The projection's monotone
   and drift laws keep their claims with that one exception, which they check rather than skip: a keyed grant
   added over an aggregate one always drifts breaking.

7. **The wires.** A level's tag is `"keyed"`, beside `"aggregate"` and `"row"`, which keep their spelling and
   meaning, so every 0.3.0 stream and projection reads and every existing vector keeps its bytes. Both codecs now
   read and write the tag through `Policy.levelTag` and `Policy.tryLevel`, where each held a private copy of the
   table, and an unknown tag is refused by name (`UnknownKind`, listing `Policy.levelTags`). A 0.3.0 reader
   refuses the new tag the same way, naming the two it knew; that answer was taken from the 0.3.0 package and is
   pinned by a test. The corpus gains a projection for a subject holding `personal` at `Keyed` and a session stream
   whose admitted request records the level and whose second request, returning the key under another name, is
   refused by name. The existing vectors are not regenerated: each carries the provider version that wrote it.

8. **The AI tools carry no grant level, and none is added.** `AiTools` reads the dataset model, which holds
   classifications and no subject; a level belongs to a subject's grants. What a requester's model reads about its
   own levels is the projection (D10), which carries the new level. *Reopen if* the AI surface gains a
   subject-scoped tool.

9. **The laws.** The policy laws' sample gains a subject holding `internal` at `Keyed` and three pipelines (a
   grouping keyed on the column and re-aggregated, the same returned at the key's grain, and a join keyed on it at
   its grain); sample adequacy demands the three new codes as it demands every code. The projection laws draw
   keyed grants and a keyed-then-re-aggregated count, and demand a keyed grant, a keyed grant over an aggregate
   one, and an admission at the keyed level. The grain ruling's tests were seen red with its refusal removed.

Ruling 4 of D5 is amended in place with this decision's date and reason.

## 2026-11-16 — D17: a recording session admits and records a request's grouped operands (Phase 36)

D16 taught the check, the policy and the provider to carry grouped operands, and left the recording session as
it was: `Session.request` called `Policy.admit`, which admits no operand, so a request joining one was refused by
the session although the provider admitted and lowered it when called directly. A consumer must have both at once:
the grouped join, and the record of the run that carries its statement hash and session head. Seven rulings.

1. **`Session.requestWith` beside `Session.request`.** `requestWith` takes the operands and admits through
   `Policy.admitWith`; `request` is `requestWith` with none. It is the shape D16 chose for `check`/`checkWith` and
   `admit`/`admitWith`, for the same reason: every existing caller compiles and means what it meant, and a
   request with no operand produces exactly the ops 0.2.0 produced. Changing `request`'s signature would have
   broken every caller to say nothing new. `lower`, `guard` and `run` take no operand argument: the session keeps
   the `Admitted` it was given, which holds the operands as the policy rewrote them, and `FoldSplit.lower` and
   `FoldSplit.finish` read them from there.

2. **The record holds each operand the request joins, as written and as rewritten.** An `OperandRecord` is the
   operand's name, the model table it reads, its pipeline and how many of its literals were redacted.
   `SessionOp.Received` gains the operands as written and `SessionOp.Admitted` the operands as rewritten (its
   table's row policies first, a grouping over an aggregate-only column floored); `RequestRecord.Operands`,
   `Verdict.Admitted` and `Account.Operands` carry them. Only the operands the pipeline's joins name are recorded,
   in join order: an operand passed and never joined is not part of the request, and the policy drops it too. The
   rules applied inside an operand were already `Admitted.Applied` (D16.4's `RowPolicyApplied` at the join's
   step, `GroupFloorApplied`, and the operand's columns in `ColumnsGranted`), so the recorded rules and the
   request's reads (`Recording.reads`) already covered them; a test now pins it.

3. **An operand's literals are withheld on the pipeline's rule.** One recording decision per request (D9.2)
   covers its operands: when the request reads a classification the model does not mark recordable, every
   operand pipeline is redacted with `Recording.redact`, as written and as rewritten, and a refused request's
   operands are always recorded withheld, as its pipeline is. Each operand pipeline numbers its own withheld slots
   from 1 and counts them in its own `Redacted`.

4. **The reducer holds the record to the joins (the operands law).** `Received` folds only when its operands are
   exactly those its pipeline's joins name among them, distinct and in join order; `Admitted` folds only when its
   operands are exactly those the admitted pipeline's joins name among the received ones, each reading the table
   it was received with. Anything else is refused as `SessionRejection.OperandMismatch`
   (`DB-SESSION-OPERAND-MISMATCH`), naming both lists. `StreamLaws.operandLaw` states it over drawn requests
   recorded honestly or with an operand dropped, added, reordered or moved to another table, with its own sample
   adequacy; the stream laws' generator now mixes operand requests into its chains.

5. **The wire: an absent `operands` member is none, so a 0.2.0 stream still reads.** `received` and `admitted`
   gain an optional `operands` member, an array of `{name, table, pipeline, redacted}`, written only when there is
   an operand. A request with none is written byte for byte as 0.2.0 wrote it, every frozen stream in
   `wire-fixtures/session/` still reads, verifies, folds and re-writes to its own bytes, and a test pins both. An
   empty `operands` array is refused (`DB-WIRE-WRONG-SHAPE`): none is spelled by omission, so each value has one
   spelling. A 0.2.0 reader refuses a stream that records an operand, as its strict decoder refuses any member it
   does not know: the record is readable forward, not backward. `wire-fixtures/session/streams/operand.jsonl`
   is the new vector, admitted and refused.

6. **The in-toto predicate type does not move** (`db-session/v0.1`). The predicate summarises the session (its
   header, its record count, its statement hashes, the claim) and gains no member; its subject is the session's
   head, which already covers every operand recorded through the chain. A verifier of the predicate reads nothing
   new. *Reopen* if the predicate comes to name what each statement read.

7. **Replay does not capture an operand's rows, and says so.** Where the fold split leaves an operand join in the
   local suffix, `Session.run` resolves the operand as `Operand.resolver` does (it always did, through
   `FoldSplit.finish`), over the host's `resolve` for the operand's table. The record holds the operand's
   pipeline but not that table's rows, so `Session.replay` answers `NotCaptured`, with a reason naming the
   operand, for a finished request whose recorded suffix joins one; it never reaches a silent `Reached` or an
   unnamed `Unevaluable`. A request whose operand join lowered replays as before, from the statement's captured
   rows. Capturing an operand's table would put a second statement's worth of rows in the record under the
   first statement's capture key, which the capture model does not have. *Reopen* when a consumer needs to
   replay a suffix-side operand join; the route is a capture op per resolved source.

## 2026-11-15 — D16: a join to a grouped operand on the declared key lowers, and `Count` is pinned (Phase 34)

D4.2 admits a join only along a relation the model declares between two modelled tables, because a join is
the one verb that can fan out and the model has no cardinality to check a fan-out against. A consumer's
roll-up needs one attribution row per order: the attribution rows grouped on the order key, the most of each
field, left-joined to the orders. With the grouped side outside the subset, the boundary fell at the join and
the whole roll-up ran locally. Grouping the right side on the relation's key makes it at most one row per key,
which is checkable from the pipeline alone. The same roll-up's quality figures count the orders that state a
spend beside the orders, and whether a lowered `Count` agrees with the reference on every null shape was not
pinned by any fixture. Eight rulings.

1. **A grouped operand is a named sub-pipeline, carried beside the pipeline.** The transform algebra's sources
   are an embedded table or a name (`DataSource`), so a sub-pipeline cannot be a join's operand inside the
   algebra. An `Operand` is a name, the model name of one table, and a pipeline over that table; a join brings
   it in as `Join(Ref name, on, kind)`. What it MEANS is fixed by `Operand.resolver`: the reference evaluator's
   answer to the operand's pipeline over its table. Every lowering of it is held to that. `check` and `admit`
   keep their signatures and name no operand; `PipelineCheck.checkWith` and `Policy.admitWith` take the
   operands a pipeline's joins name. *Reopen* if the algebra gains a sub-pipeline source: the operand then
   becomes that source, and this record its wire.

2. **The check runs over the operand as over any pipeline.** Its pipeline is checked against the model over
   its table (`PipelineRefusal.Operand` wraps a refusal inside it, its steps counted within the operand). It
   may be named only by a join, by a name no table of the model holds and no other operand holds, and it
   brings in no second source (`OperandMisused` says which). The join's keys must follow a relation the model
   declares between the left side's tables and the operand's table: each right key is followed through the
   operand's renames and grouping keys to the model column it carries (`Operand.provenance`, D4.3's provenance
   over a sub-pipeline), and a key the operand derives or aggregates names no relation (`UnrelatedJoin`).

3. **It lowers when it ends in a grouping on exactly the join's keys**, and that is why it cannot fan out. The
   operand must lower in full; its last grouping may be followed only by filters and projections, which keep at
   most one row per key; and that grouping's keys, followed through those projections, must be exactly the
   keys the join reads. Then the right side holds at most one row per key, so every left row meets at most one
   right row: the join keeps or drops rows and never multiplies them, whatever the model's cardinality. A
   grouped operand that breaks any of these places the boundary as `OperandNotLowered`, naming the reason
   ("it is grouped on cust, channel, not on the join's keys cust, so the join could fan out"), and the join
   runs locally over the reference's answer to the operand. Kinds are D4.4's, `Inner`, `Left`, `Semi` and
   `Anti`. *Reopen* if `JoinSpec` gains a cardinality (D4.2's own reopening), or if a consumer needs an
   operand grouped on a superset of the key with a further reduction after it.

4. **The form: a derived table joined on the minted key columns.** The operand lowers through the same walk
   as any pipeline, from a scan of its table with aliases continuing the left side's, and the join's right
   side is that relation, rendered as a derived table (`t<n>`) by the existing renderer. Its keys are the
   aliases its grouping minted. A right column the left already names is suffixed `_right`, as the reference
   names it. The right side renders after the left, so its parameters take the ordinals after the left's,
   and the request-text law holds of every statement.

5. **The policy runs over the operand as over any pipeline.** Its columns are walked against the subject's
   grants from its own table, and a refusal inside it is placed at the step of the join that brings it in
   (`PolicySite.Step` of that join), since the operand is part of that step. An aggregate-only column is
   admitted inside the operand's aggregates and flows into the pipeline as aggregated lineage; a grouping in
   the operand over one is floored at the model's floor as any grouping is (`GroupFloorApplied` at the join's
   written step), and with no floor declared it is `FloorUndeclared` at that step. **A row policy on the
   operand's table applies inside the operand, before its grouping**: its filter is the operand's first step,
   recorded as `RowPolicyApplied` at the admitted step of the join. `Admitted.Operands` carries the operands so
   rewritten, and `explain` shows the rewrite: `SplitReport.Operands` holds each operand's planned pipeline, the
   policy's filter ahead of the grouping, and `FoldSplit.describe` says each operand join in a sentence. A left
   join to an operand over a policed table is therefore admitted, where a left join to the table itself is
   `PolicyUnwrappable`. The join cap counts the operand's join as one (the operand brings in no further
   source), and its groupings are held to the grouping-column cap at its join. *No `PolicyRule` or
   `PolicySite` case is added*: both are recorded on the session's wire and in its projections, and reading
   an operand's rules through the join that brings it in loses nothing a reader needs.

6. **`Count` is pinned against the reference, and agrees.** The kit's nine `count-*` fixtures put a lowered
   `Count` over a group whose values are all null (0), a mixed group, no input with a key (no groups) and
   without one (no row, D4.5's `NonEmpty`), nulls in a grouping key (one group), the columns a left join leaves
   null (0), a grouped operand's counts after a left join (null for the row it does not match, then skipped by
   a count of them), a count of rows beside a count of values, and a distinct count past a null. Both engines
   answer the reference's meaning on every one, so no lowering changes and nothing is pinned. *A premise of
   the phase, checked and corrected*: it spoke of `Count *`. The algebra has no row count: every aggregate
   names a column (`Agg.Of`), and the reference's `Count` counts the present values of it. A count of rows is
   a count of a column no row leaves null, or of a derived constant, which is what `count-rows-and-values`
   pins. A difference found later is a fixture's verdict, never an assumption.

7. **One difference was found, in a dialect, and fixed by spelling.** PostgreSQL's `sum` over an `integer`
   answers a `bigint`, and over a `bigint` a `numeric`. A count or a sum the statement computed is a `bigint`
   in the engine, so a sum over a grouped operand's counts answered a `numeric` the decoder refused as a
   type error (`count-operand-after-left-join`, on the engine). The dialect now spells a sum over an `int`
   column `CAST(sum(x) AS bigint)`, so an int sum is a `bigint` at every depth, and `decodeCell` refuses it past
   int32 exactly as before. T-SQL already widened every int sum to `bigint` (D8) and answers `COUNT` as `int`.

8. **The evidence.** The placement laws gain two laws, each with its sample adequacy: "a join to a grouped
   operand on the relation's keys equals the reference's join to the operand's pipeline" (every kind reached)
   and "a lowered Count equals the reference's" (a count, a count fed by a left join, and a count inside an
   operand reached). The sample draws eight operands: four that lower and four that place the boundary (wider
   than the key, ungrouped, a step that does not lower, a key the operand derives). Each law's falsifier is a
   permanent test: an engine whose join matches a null key to a null key, which the operand's null group
   exposes, and an engine whose `COUNT` counts nulls. The kit gains `Fixtures.grouped` (7) and
   `Fixtures.counts` (9), 107 in all; a fixture that joins an operand emits an `operands` member. The first
   consumer's attribution shape (orders left-joined to one attribution row per key, then rolled up with a sum
   and a distinct count) lowers to one statement with an empty local suffix and equals the reference.
   - **SQL Server**: SQL Server 2025 LocalDB 17.0.4025.3 (Express Edition, 64-bit), collation
     `SQL_Latin1_General_CP1_CI_AS`, through the instance's named pipe with `Encrypt=false`: 107 fixtures,
     105 agreed, 2 differing as pinned (`difference-collation-case`, `difference-collation-order`,
     `CaseInsensitiveCollation`, as in D15), 0 differing unexpectedly. All 16 new fixtures agreed.
   - **PostgreSQL**, its first recorded run: PostgreSQL 18.6 (Debian 18.6-1.pgdg13+2, 64-bit) in a local
     container, database collation `en_US.utf8` (libc) with the kit's strings under `C`: 107 fixtures, 106
     agreed, 1 differing as pinned (`difference-code-point-order`, `CodePointOrder`), 0 differing
     unexpectedly, after ruling 7; before it, `count-operand-after-left-join` differed. Over the ICU root
     locale the dialect gave 106, 1 and 0 as well, and the falsifier went red there on
     `difference-collation-order`, as in D11.5. No conformance database survived either run.

## 2026-11-12 — D15: a statically typed `Derive` lowers, and so does a grouping keyed by it (Phase 33)

D4.4 kept `Derive` out of the declared subset on recipe 07's evidence, 20 lines on "a derived column's type
over no rows or only nulls", and named its own reopening: compute's D5 types a decided derive statically.
The first consumer needs it. It rolls a day's orders into cubes keyed by derived bands, and with `Derive`
outside the subset the fold split stopped before the first derive, so the whole grouping ran locally over
order-grain rows. Seven rulings.

1. **A `Derive` lowers when the schema decides its column's type and its expression is in the subset.**
   Four conditions, asked in this order:
   - Every node of the expression is in the declared expression subset: `Col`, values, `Binary`, `Not`,
     `IsNull`, `Coalesce`, `Case`, `InList`, `Cast` (ruling 2) and `ApplyFn`. The exclusions D4.4 names keep
     their refusal names (`ConstructExcluded` for `Lower`, `Upper`, `Length`, the exact roundings, an empty
     list, an interpolation; `UnboundParam`, `UnpinnedClock`, `UnknownColumn`), and a construct the
     dialect refuses is `DialectRefuses`, exactly as in a filter. The filter and the derive now share the
     one check.
   - The column's type is decided: the compute package's own static walk (`SchemaWalk.ofTransform`, the
     rule of its D5) names a type for it. That is the typer's decided type, or a string for an expression
     with no present value. A type the cells decide (an unbound parameter, an unpinned clock, two arms the
     exact typer keeps apart) and a refused derive (a float beside a decimal) are undecided. **An undecided
     derive places the boundary with the refusal every derive had before, `VerbNotLowered(step, "derive")`**,
     and `Refusal.describe` now says the type is what kept it.
   - The planner's totality verdict admits the step (`Plan.isTotal`), which also runs the unit check and
     requires the decided type. A derive the reference can refuse (an int sum that can overflow, a cast
     from a string) is `MayRefuse`, and runs where the reference reports it.
   - The dialect admits every construct the expression carries.

   *The evidence.* The class recipe 07 measured cannot reach a lowered derive: a decided column has its
   type on every frame, full, empty or all-null alike, and an undecided one does not lower. The kit's new
   fixtures `derive-empty`, `derive-group-empty`, `derive-all-null` and `derive-null-literal` are that class,
   and each agrees over the in-memory interpreter and over SQL Server (ruling 6).

   *A premise of the phase, checked and corrected.* The phase asked for a fixture "a `Coalesce` whose arms
   differ in type". Such a `Coalesce` is never decided: the exact typer joins `int` and `float` to
   undecided (compute D3), so it stays local by the rule above, and `derive-coalesce-mixed` shows that
   boundary. The first consumer's defaults are a string column with a string default, which is decided. The
   arms are aligned by a cast, `derive-coalesce-cast`, and then it lowers.

   *Reopen* if compute's derived-typing rule changes; if an engine run reports an unexpected difference in
   a derived value; or if a consumer needs a derive whose type its cells decide pushed down.

2. **`Cast` enters the subset along the pairs whose meaning no engine reinterprets.** D4.4 excluded it
   whole ("type affinity: the engine coerces where the reference refuses", 12 lines). The totality verdict
   now keeps every cast the reference can refuse local, which is that class. Of the casts it admits, a cast
   lowers only where SQL's meaning is the reference's: a cast to the operand's own type, and a cast of a
   null literal (each lowers as the operand, read at the target type), and three conversions the dialect
   is asked about, `int` to `float`, `int` to `bool` and `bool` to `int`. A cast to a string (each engine
   formats a number, a bit and a date its own way), to a decimal (the engine's declared scale), to a date
   or an instant (a parsed string), and from a float or a decimal to an int stays local, as
   `ConstructExcluded(Cast ty)`. Both dialects refuse a cast to every other target by name, so a wider
   subset could not reach an engine unasked. The subset is one subset: a filter's cast lowers on the same
   terms. *Reopen* a pair on a fixture that shows an engine's answer is the reference's.

3. **The form: a select of computed columns.** `Relation.Derive` carries every column through as a
   `Scalar.Column` and computes the derived one, in place when the name is already carried (the reference
   replaces the column at its position) and last otherwise. Every output takes a minted alias, as a
   `Select` does, and the derived column's field is the static walk's, unit included, so the local suffix
   reads the field the reference would have produced. `Scalar.Cast` is the one new expression form,
   rendered through the dialect's `RenderFunction (Construct.Cast ty)`. Literals are parameters (D4.3). A
   null takes its type from the decided column type or from what it is compared with, under the existing
   rule. A computed column is rendered before the select it reads from, so a derive's parameters take the
   first ordinals and the input's move up past them: the request-text law, which requires every parameter
   to be referenced once, in the order the text renders it, holds of every statement.

4. **A grouping keyed by a derived column lowers with the select that computed it, and is its own
   placement law**: "a grouping keyed by a column a lowered derive computed equals the reference grouping
   by that expression", with its own sample adequacy (`groupBy over a derived key`). Nothing in `groupBy`
   changed; a derived key is an alias like any other. The sample gained seven derives that lower (a banded
   `Case`, a `Case` with a null otherwise, a default, a cast, a derive in place, and three groupings keyed
   by or summing a derived column) and three that place the boundary (one the reference can refuse, two whose
   types the cells decide). The law's falsifier is a permanent test: an engine whose `CASE` takes the branch
   whose condition fails, and whose `COALESCE` reads its arms from the last, keeps every type and is caught.

5. **The dialects** (each README carries the table). SQL Server lowers `CASE`, `COALESCE` and the three
   casts as `CAST(x AS float)`, `CAST(x AS bit)` and `CAST(x AS int)`; a condition computed as a value keeps
   its third value through the `CASE` D8 named. PostgreSQL lowers the same table, every string still read
   under the `C` collation, since a computed string's arms are scanned columns and parameters already
   written `COLLATE "C"`. The functions and operators lower in a computed column exactly where they lower
   in a predicate, with the same refusals.
   - **One difference is recorded, not reached.** T-SQL multiplies two `decimal(38, 10)` values into
     `decimal(38, 6)`, so a decimal product with more than six fractional digits is rounded, where the
     reference is exact. A predicate has carried that since D8; a derived column can now return it. No
     fixture reaches it. The seam cannot refuse it, because `Construct.Operator Mul` carries no operand
     type, and refusing `Mul` would refuse float arithmetic too. *Reopen* the seam, or pin the difference,
     when a consumer computes such a product.

6. **The recorded SQL Server run.** SQL Server 2025 LocalDB 17.0.4025.3 (Express Edition, 64-bit),
   collation `SQL_Latin1_General_CP1_CI_AS`, connected through the instance's named pipe with
   `Encrypt=false` (D11.6): 91 fixtures, 89 agreed, 2 differing as pinned (`difference-collation-case` and
   `difference-collation-order`, `CaseInsensitiveCollation`, as before), 0 differing unexpectedly. All 22
   derive fixtures agreed on the engine, the first consumer's roll-up (`derive-spend-band-rollup`) among
   them, and the engine falsifier went red as required. No conformance database survived the run. The
   PostgreSQL leg was not armed: no PostgreSQL server was installed on the machine that took the phase, so
   the in-memory run (91 of 91 agreed through that dialect) is its evidence until a run is recorded.

7. **What the split says.** `FoldSplit.derived` answers each derive that lowered, by its planned step and
   column, and `FoldSplit.describe` says each in a sentence ("step 2 derives the column 'band' in the
   statement, as a computed column of its select"). The roll-up of the first consumer's shape, a filter,
   four derives and a grouping on three of them with `Sum` and `CountDistinct`, lowers to one statement with
   an empty local suffix.

The version: two closed unions gain a case (`Relation.Derive`, `Scalar.Cast`), which is breaking, and 0.1.0
is tagged, so this is 0.2.0 (`STABILITY.md`). Every emitted fixture is re-stamped with the kit version; the
69 existing fixtures keep their content otherwise.

## 2026-11-11 — D14: published from the line its first consumers build on (Phase 32)

This repository has its first consumers, and both restore from nuget.org alone. The decisions that make it
publishable are taken together here; the two acts that publish it (the repository made public, and the
nuget.org Trusted Publishing policy registered for `Fuaran.DB*` against `publish-packages.yml`) are the operator's.

1. **The dependency line is `Fuaran.Core.*` 0.42.0 and `Fuaran.Compute.DataFrame` 0.44.0, the newest
   published.** Read at the decision from the producers' tags and from nuget.org, never from a `<Version>`:
   Core is tagged and served through 0.42.0, Compute through 0.44.0 (a 0.45.0 is cut and neither tagged nor
   served, so a public-path pin cannot name it). Its first package consumer pins 0.40.2 / 0.43.0, and a
   module that consumes both restores one version of each family, so the lines must meet. They meet on the
   newer line: the consumer raises to it before it takes its dependency on this repository. Meeting on the
   older one was measured and is feasible (the source did not change across the two lines, and the whole
   suite passed on 0.40.2 / 0.43.0), but it was declined: a pin should name a version its producer can still
   emit, so a first release built on the older line would lag from its first day, and when lines meet the
   lagging consumer moves forward rather than this repository back. So the consumer's raise to
   0.42.0 / 0.44.0 is a precondition of its dependency on these packages, not of this release. One property
   per producing repository (`FuaranCoreVersion`, `FuaranComputeVersion`) carries the line, so the two
   families can never be raised half way. _(Amended the same day by the operator's decision, which reversed
   the first choice of the lower line.)_
2. **Not a member of the Core and Compute release cohort.** The cohort is the set of build domains raised in
   one sweep when one of them cuts, because every side compiles against them. This repository consumes them
   and nothing in that set consumes it; it moves by its own changes, as the other consumer domains do. A
   cohort sweep that raises Core or Compute does not have to raise it, and its own pins are chosen by rule 1.
3. **The publication boundary is a gate** (`gates/check-publication-boundary.ps1`), run on the head by
   `run.ps1` and with `-History` by CI and by the publish workflow. It sweeps the tracked set for the names a
   reader outside this repository cannot look up: private component, product and client names, an operator
   command and tool surface, machine and actor identifiers, absolute paths, and relative paths that leave
   the repository. A confidential name is held as the SHA-256 of its lower-cased form and matched word by
   word, so the gate does not publish what it bans. A hit that cannot be fixed is an itemised, counted,
   printed entry: the copyright holder in `LICENSE`, `NOTICE` and the package metadata; the dependency guard
   of D3, which names the package family it refuses; and `pack.ps1`'s development feed default.
   `-History` reads every commit's message and every line any commit added (merges against each parent), so
   every tree in the history is read without checking one out. **The sweep at this decision**, over every
   commit reachable from any ref (28 commits, 23,959 added lines), **is clean but for one message**: a
   dependency raise records that its pins were recorded in a version ledger at the root of the tree it was
   developed in. It names no repository, product or person. A recorded message cannot be edited in an
   ordinary change; the remedies are to rewrite the published history or to publish with it, and that choice
   is the operator's at the flip. It is carried as an itemised history entry, printed by every `-History` run,
   so the choice is taken knowingly.
4. **CI and publication.** `ci.yml` runs the history sweep and `verify.ps1` on every push. `publish-packages.yml`, on
   a `v*` tag, refuses a tag that does not name `<Version>`, sweeps and gates the tagged commit, packs the six
   packages into a directory of its own, refuses any id that is not `Fuaran.DB.*`, and pushes through
   nuget.org Trusted Publishing: the `NuGet/login` step names the policy owner's public profile, never a
   secret. The engine-backed dialect legs stay Pending on both, as they are without `FUARAN_DB_SQLSERVER` and
   `FUARAN_DB_POSTGRESQL`.
5. **The version rides: 0.1.0 is the release slot.** Nothing is tagged, served or pinned from a public
   feed, so 0.1.0 is a draft. The surface guard, over the six packages packed at the previous head and at this
   one, reports every surface unchanged: the line moving down lowers each floor and changes no type. The
   first `v0.1.0` tag releases it, and `STABILITY.md` drops DRAFT from its heading in that act.

*Reopen* (1) when the consumer raises its line, or when this repository needs a Core or Compute release its
consumer does not build on; (3) when the history entry is resolved either way at the flip.

## 2026-11-05 — D13: the posture over Compute 0.43.0's new verbs and expressions

Compute 0.43.0 adds three verbs (`Define`, `Fit`, `Predict`) and three expressions (`Arg`, `Call`,
`Interpolate`). Nothing refused them before, because nothing could write them; admitting them is a change
to the posture, so it is decided here. Decided under the operator's standing direction to take the
long-term-best option on a pin raise, and open to the operator's review.

1. **A definition and a call read what their arguments read.** A function body reads no column (Compute
   D48), so `Reads.ofExpr` of a call is its arguments' reads, an `Arg` reads nothing and a `Define` step
   reads and changes nothing. An interpolation reads its operand; its knots are data.
2. **A fit is not an aggregate the group floor governs.** Its fitted and residual values are per row, and
   a coefficient over a small group can pin a row's value. Every column a fit reads — its response, keys,
   weights and every column a term or the offset reads — is therefore used row by row ("a model fit's
   input"), so an aggregate-only grant never admits one, and every output column carries the lineage of
   everything the fit read.
3. **A prediction reads its model's table as a second source.** `Reads.operandOf` names it, the pipeline
   check requires it to be modelled and to carry every column the prediction reads from it
   (`Reads.ofPredictModel`), each of those is used row by row ("a prediction's model"), a table with a row
   policy is refused as its model (`PolicyUnwrappable`: no filter after the step can remove its rows), and
   it counts against the join cap — it pairs each row with its group's model by key.
4. **Cost.** A `Coefficients` fit can return more rows than it reads, so it may not follow the bounding
   `Limit`; a fit's and a prediction's keys count against the grouping-key cap.
5. **Nothing new lowers.** The planner expands definitions before lowering; `Fit`, `Predict` and a left
   `Define` stop the prefix (`VerbNotLowered`), `Interpolate` is outside the declared subset
   (`Construct.Interpolation`), and an unexpanded call or argument is the reference's to refuse
   (`MayRefuse`).
6. **The record.** A definition's body and literal defaults, and a fit's or a prediction's terms and offset,
   are redacted as a derive's expression is, and an embedded model source is withheld. A curve's knots and
   a fit's control slots stay, as a `Limit`'s count does: neither is ever bound for a source.

*Reopen* when a phase designs a fit over aggregate-only columns under a floor, or lowers any of these.

## 2026-10-21 — D12: a modelled column is a Core field (Phase 2)

A column of the dataset model was a record of its own: a name, a physical identifier, a type and a
classification. Core's schema entry is now a `Field` (fuaran-core#427), carrying a unit, a label, a
description and namespaced extension members, and the evaluator checks units through every pipeline
(fuaran-core#429). A model that kept its own column record would duplicate the first and miss the
second. Five rulings, each with what would reopen it.

1. **A modelled column is a `Field` plus what only the model knows.** `ColumnSpec` is
   `{ Field; Physical; Classification }`. The field's `Name` is the model name, and its type, unit, label
   and description are the column's; `c.Name` and `c.Type` read through it. `ColumnSpec.create`,
   `rename`, `retype` and `physicalField` build and refine one, carrying the metadata across, because
   Core's `Field` has no rename builder. `Model.schemaOf` and `physicalSchemaOf` hand out the fields
   themselves, so whatever reads a model's schema (the pipeline check, drift, the projection) reads the
   units without being told to. *Reopen if* Core's `Field` gains a member the model must not pass on.
2. **The classification stays a member of the column record. It does not ride the field's extension
   map.** Four reasons. The classification is governance the policy reads against a closed, declared
   set (`DB-CLASSIFICATION-UNDECLARED`), and a typed member keeps that check where it is; an extension
   value is a string Core preserves and never interprets. The field is what a pipeline carries into the
   evaluator, and a classification is not meaning a derived column should inherit or a result should
   show. A reported schema never states one, so an extension key would surface in every drift check as
   an `Ext` change Core classifies `Unknown`. And the per-peer projection withholds and rewrites
   classifications on its own terms (D10), which it can only do to a member it owns. *Reopen if* a
   second domain needs to read a column's classification from the field alone, which would mean a
   namespaced key (`fuaran.db.classification`) beside, not instead of, this member.
3. **The wire writes the field's metadata in Core's own spelling, and only when stated.** A `column` node
   carries `unit` (Core's canonical unit text), `label`, `description` and `ext` exactly as
   `ColumnCodec.fieldJson` writes them, and reads them back through `ColumnCodec.decodeField`; a refusal
   there is the new `DB-WIRE-BAD-FIELD`. A column stating none renders to the bytes it rendered before,
   so every existing vector is unchanged and `ops/09-amend.json` is the new one. The connection record's
   reported schema is written the same way, so a reported unit survives a session. The AI surface's
   `tables` tool names a column's unit, label and description where the model states them. *Reopen if*
   Core's field document changes spelling.
4. **Seeding keeps a reported field whole; drift reports only what the source states differently.**
   `Drift.seed` takes each reported field as the column's field, so a reported unit and label are the
   model's from the start. `Drift.check` is still `Schema.diff` over physical names, so a unit, label or
   description change arrives as Core's `SchemaDelta.Amended` beside a retype. Before the diff, a
   reported field's UNSTATED members are filled from the model: a source that reports no unit (most
   catalogues report none) is silent about the unit, not withdrawing it, and is not drift. The
   projection's drift gains `ProjectionChange.ColumnAmended`; a unit change there is breaking, because a
   pipeline the pin admitted can be refused under the new unit, and a label or description change is
   not. *Reopen if* a source can positively report that a column has NO unit; the overlay would then
   need a way to tell "states none" from "says nothing".
5. **A pipeline checked against the model meets the evaluator's unit check, before anything is lowered.**
   `PipelineCheck` asks Compute's `DataFrame.resolveUnits` about every filter and derive, over the fields
   the schema walk carries at that step (seeded from the model, so the model's units are the input's).
   A join's key pairs and a set operation's column pairs are held to the comparison's rule (two stated
   units must be one unit; an unconstrained side matches anything), which is the evaluator's own. A
   refusal is the new `PipelineRefusal.UnitMismatch`, naming the step, what met and both units, and
   `Policy.admit` surfaces it as it surfaces every pipeline refusal, so the provider never lowers a
   pipeline that adds pounds to kilograms. A conversion is an explicit `Convert`. The provider lowers
   none: a conversion is a cast to float times a factor, outside its declared subset, so it runs in the
   local suffix. *Reopen if* the schema walk gains its own unit verdict; this check is then replaced by
   it, not kept beside it.

**The pins move to Core 0.37.0 and Compute 0.40.0, not to Core's newest.** Compute 0.40.0 is the newest
published Compute and the first with the unit check. It was built against Core 0.37.0, the first Core
with `Field`. Its assembly references Core's `Canon`, which Core 0.39.0 removed, so Core 0.40.1 beside
it compiles and then fails to load the expression codec this package's wire uses. The pins move to
Core's newest when a published Compute is built against it. Moving them crosses two other Core breaks,
each handled where it lands: a `Column` is built through `Column.ofCells` (a cell its type cannot hold
is refused, never thrown, on every path that reads recorded or engine data), and `TimestampType` carries
a `TimeUnit`. A reported timestamp is `TimestampType TimeUnit.Seconds`, the unit both dialects' DDL
already spells (`datetime2(0)`, `timestamp(0)`). The finer units map to the same DDL for now, which is
a known gap.

**Amended 2026-10-24: the pins move to Core 0.40.3 and Compute 0.41.0.** This supersedes the closing
paragraph's choice of Core 0.37.0, on the condition it named: Compute 0.41.0, published on nuget.org, is
built against Core 0.40.2, so a published Compute is now built against a Core past 0.39.0's removal of
`Canon`. The `Fuaran.Core.*` pins take 0.40.3, the newest published Core, rather than 0.40.2, because the
full suite and both conformance legs are green on it, and a patch release beside the 0.40.2 Compute was
built on is what the pin rule asks for. The raise crosses three Core breaks and three Compute ones, each
handled where it lands:

- Core's `Canon` is gone (0.39.0): every render is `Canonical.write Rendering.CrossHost` and every tagged
  object `Canonical.typed`, which write the same bytes, so no vector and no emitted fixture moved.
- An op stream is one `Stream` value (0.39.0): the connection record's stream is `SessionWire.stream`, the
  canonical config over SHA-256, the same chain as before, and its wire is `Jsonl`'s.
- `LawResult` gained `Family`, `Kind`, `Evidence` and `Reached` (0.40.0): the laws here build their results
  with `LawResult.subject`, the iteration count as evidence.
- Compute's `ScalarFn` gained `Pow`, `Exp`, `Ln` and `Log10`. Both dialects refuse the four by name, and the
  kit gains a fixture reaching each (`reach-pow`, `reach-exp`, `reach-ln`, `reach-log10`), so the set is 68.
  None is lowered to an engine function: the reference answers null at a domain edge (a zero or negative
  logarithm, a negative base under a fractional exponent) and is host-rounded within 2 ulp, and nothing
  here yet pins an engine to either. Lowering one is a later phase, with a pinned conformance fixture
  showing the engine agrees. D7's survey gains the four as pinned rows.
- Schema-walk knowledge carries an exactness mark (`Pinned | HostRounded`). Nothing here matches on it.
- `Project`, `GroupBy`, `Unpivot` and `Pivot` refuse an output that names a column twice (compute D35).
  The lowering already refused a repeated output name (`Refusal.RepeatedName`, D4), so the two engines
  agree. The two placement-law samples that repeat a name stay as they are: they are the only samples
  that reach `repeatedName`, and renaming them leaves the refusal guard red. A test pins that the lowering
  and the reference refuse both, naming the column.

*Reopen if* a published Compute is built against a Core past 0.40.3; the pins then move again, on the same
terms.

**Amended 2026-10-24: a timestamp column's DDL follows its unit.** This closes the closing paragraph's
known gap. Each dialect spells a timestamp at the fractional digits its unit states: `datetime2(0)`, `(3)`
and `(6)` in SQL Server, `timestamp(0)`, `(3)` and `(6)` in PostgreSQL, for seconds, milliseconds and
microseconds. A nanosecond timestamp is refused by name in both (`typeRefusal`): SQL Server's `datetime2`
keeps seven digits and PostgreSQL's `timestamp` six, so either would lose the last digits. `createTable`
answers a `Result`, refusing the first such column by name, and a nanosecond parameter is a refused
construct, so the provider places it in the local suffix rather than declare a type that truncates it.
Two things stay as they were. A reported timestamp reads as seconds whatever its precision, as this
entry decided. A timestamp cell still travels as seconds text through `parameterValue` and `decodeCell`.
*Reopen if* a cell carries a sub-second value; the value path then follows the unit as the DDL now does.

**Amended 2026-10-24: units reach the model rules and the provider's result.** Two places D12.5 left
unit-blind now see units.

- A declared join whose key columns state different units is a model defect, `DB-JOIN-KEY-UNIT`, beside
  `DB-JOIN-KEY-TYPE`, on D12.5's rule: two stated units must be one unit, and a side stating none matches
  anything. Such a model was refused by every pipeline check that used the join; it is now refused once,
  where the author declared it.
- A statement's output column carries its field (`Output.Field`), so `Statement.schema`, and the table
  `Statement.toTable` reads a result into, state each column's unit. A scanned column carries the model's
  field, a projected or a join's renamed one keeps its unit under the new name, and an aggregate states
  the unit compute's `aggregateUnit` gives it (a sum, mean, minimum or maximum its operand's; a count
  none). The local suffix then runs the evaluator's unit check over a pushed-down result, as it does over
  the model's rows, so the two engines check units alike. Admission still refuses a mixed-unit pipeline
  first; this is the second check, not a replacement. The connection record still writes a statement's
  columns as name and type, so a replayed result states no unit; the wire is unchanged.

**Amended 2026-10-24: a timestamp keeps its unit when reported and when it travels.** This closes the two
things the second amendment left, on the condition it named: a millisecond or microsecond column created
at its precision holds sub-second values, so the value path now follows the unit as the DDL does.

- A reported timestamp keeps the unit its precision states, the coarsest that holds its digits
  (`TimeUnit.ofDigits`). An unstated precision is the engine's default: six digits for PostgreSQL's
  `timestamp` (microseconds), seven for SQL Server's `datetime2` (nanoseconds). SQL Server's `datetime`
  reads as milliseconds (it rounds to 1/300 s, which three digits spell exactly) and `smalldatetime` as
  seconds. Reading a bare `datetime2` as nanoseconds is deliberate: it is the only unit that holds a
  100 ns value, so the column is honestly finer than the dialect can create, and a parameter of its type is
  the refused construct `5800dd7` made it. A source whose timestamps were seeded as seconds before this
  change now reports a finer unit, which `Drift.check` shows as a retype: the source states it, and the
  model said otherwise.
- A timestamp value travels at the column's unit. `parameterValue` binds a `DateTime` exact to the cell's
  fraction (refusing, by name, a fraction finer than the engine keeps: 100 ns in SQL Server, 1 microsecond
  in PostgreSQL), where it parsed seconds text and threw on a fraction. `decodeCell` writes the engine's
  value at the column's unit in Core's minimal text (`TemporalText.instantText`), and refuses one finer than
  the unit as a named `TypeError` rather than truncate it, which is what it did.
- Nanoseconds stay refused by name as a column and as a parameter, as the second amendment decided.

A test per unit per dialect pins the reading, the binding and the decoding; the armed PostgreSQL leg
creates a column at each unit, reads its unit back through `format_type`, and round-trips an instant at the
unit's full precision. SQL Server has no armed leg here, so its value path is pinned against the driver's
`DateTime` only. *Reopen if* a driver hands a timestamp as something other than a `DateTime`, or a host
needs a nanosecond column read exactly.

**Amended 2026-10-24: the connection record keeps a result column's unit.** This closes what the third
amendment left: the record wrote a statement's result columns as name and type, so a result replayed from
it stated no unit and the local suffix's unit check could not run on it.

- `StatementRecord.Columns` is the statement's schema (`Statement.schema`), a `Field list`, where it was
  `(name, type)` pairs. `Session.replay` builds the replayed table over those fields, so the recorded
  suffix meets the evaluator's unit check exactly as the live step did: a suffix comparing kilograms with
  pounds is `UnitMismatch` live and `DB-SESSION-EVAL-UNITMISMATCH` on replay.
- The wire writes each result column as Core's field document (`ColumnCodec.fieldJson`), the spelling the
  reported schema already uses (D12.3): name and type, then unit, label, description and `ext` only when
  stated. A column stating none is written as the name-and-type pair it was, so every existing vector,
  the worked streams among them, kept its bytes on regeneration, and the statement hash, which never
  covered the columns, is unchanged.
- A record written before this change still reads: a name-and-type column decodes as a field stating
  nothing. `session/legacy/before-units.jsonl` pins it. It is the worked stream as the code before this
  change wrote it, frozen, and `--write-fixtures` never regenerates it, so a later change to the record's
  form cannot rewrite its own evidence. The new form is pinned by `session/streams/measured.jsonl` and
  `session/measured/ran.json`, over the worked model with the order amount in kilograms.

A decoder older than this change refuses a result column that states a unit, by name
(`DB-WIRE-UNKNOWN-FIELD`), as it refuses any member it does not know. *Reopen if* a record must be read by
such a decoder; the units would then need to travel beside the columns rather than in them.

**Amended 2026-10-24: SQL Server's timestamp path, proved on an engine.** The third amendment pinned SQL
Server's value path against the driver's `DateTime` only. The armed SQL Server leg now carries the twin of
the PostgreSQL test, run against SQL Server 2025 LocalDB 17.0.4025.3 (Express Edition, 64-bit), with the
connection made as ruling D11.6 records. The engine agreed with the code everywhere; nothing in the dialect
changed.

- A column the dialect creates at seconds, milliseconds and microseconds (`datetime2(0)`, `(3)`, `(6)`)
  reports its unit back through the catalog (`sys.columns`), and an instant bound at the unit's full
  precision (`…:15`, `…:15.123`, `…:15.123456`) reads back whole through `decodeCell`.
- A `datetime` column, created with raw DDL, reports milliseconds. A millisecond the engine cannot hold
  exactly reads back as bound: `.123` is stored as 37/300 s, and the driver hands it back as `.123`, not as
  the 123.333… ms the engine keeps, so the reading of `datetime` as milliseconds holds at the driver, which
  is the only place a host meets it.
- A `smalldatetime` column, created with raw DDL, reports seconds, and a whole minute reads back whole. The
  engine rounds a bound value to the minute, so `…:30:15` reads back as `…:30:00`, still at seconds. The
  test pins that rounding as the engine's; a host that writes into such a column does so through DDL the
  dialect never emits, since the dialect creates timestamps as `datetime2`.

The test was seen red once, with `datetime` read as seconds. *Reopen if* another server version or driver
hands `datetime` back at a finer fraction than the millisecond.

## 2026-10-12 — D11: PostgreSQL, the second dialect (Phase 1906)

`Fuaran.DB.Dialect.PostgreSql` is the second dialect. Its purpose is to find what the first left in the
provider. Six rulings, each with what would reopen it.

1. **One assumption moved behind the seam: a value entered the statement as the source declares it.** The
   renderer wrote a scanned column as its bare quoted identifier and a parameter as its bare marker. So the
   engine compared, grouped and ordered every string under the column's own collation, or under the
   database default for a parameter. SQL Server's `CaseInsensitiveCollation` pin absorbed this, so it did
   not show. PostgreSQL's default collation is linguistic: it puts `a` before `B` where the reference
   (ordinal, probed) puts `B` first. Pinning that would mean predicting every locale's order. So the
   dialect re-declares the order instead. The `Dialect` record gains `ReadValue: ColumnType -> string ->
   string`, which the renderer applies to every scanned column and every parameter marker. To type the
   markers, `Render.text` gains the statement's parameter types. Both changes are breaking on the 0.1.0
   draft (STABILITY.md). SQL Server and the reference dialect implement `ReadValue` as identity, so their
   text is unchanged. PostgreSQL reads a string `COLLATE "C"`. Exposed by `difference-collation-order`
   (the first three names: `1, 3, 5` by code unit; `1, 2, 3` under a case-insensitive or linguistic
   order). `difference-code-point-order` exposes it too.
   **Considered and kept in the core, each with why:**
   - The relational spellings the renderer writes are the same in both engines. These are the derived
     tables with `AS`, the four join keywords, `EXISTS` and `NOT EXISTS` for the filtering joins,
     `COALESCE`, `CASE`, `IN`, `IS NULL`, `NOT`, and `HAVING COUNT(*) > 0`.
   - Paging, booleans and typed aggregates are already the dialect's (D8.1). PostgreSQL uses its native
     `NULLS LAST`, identity conversions, `bool_and` and `bool_or`, and `avg` over a double.
   - The provider clamps a page's count and offset at zero. That is the reference's own semantics, not
     T-SQL's, and PostgreSQL, which refuses a negative `LIMIT`, needs the clamp too.
   - A marker may repeat in the text. PostgreSQL's positional markers may too.
   - `RenderFunction` stays untyped. `Derive` does not lower, so a scalar's result type never reaches a
     result column, only a comparison. A comparison of an `int` with a `float` answers the same in both
     engines, and `floor` and `round` over an integer answer a double in PostgreSQL as they answer a float
     in the reference. *Reopen* when `Derive` lowers.
   - The probe's `COUNT(*)` and `MAX`. A probe compares readings of one engine with each other, never with
     the reference, so the order its maximum is taken under only needs to be stable.
   - PostgreSQL truncates a quoted identifier past 63 bytes, both where an object is created and where it
     is named. A model's physical identifier therefore names the object the engine holds, and a minted
     alias is short.

   The provider's lowering core (`Statement.fs`, `Dialect.fs`, `Lowering.fs`, `FoldSplit.fs`, `Probe.fs`)
   writes no literal that only a dialect may write. A source-reading test in the suite holds this, and it
   was made to fail once, on an injected `" OFFSET"`, before it was trusted. *Reopen* when a third
   dialect finds a value it must read differently by something other than its type.
2. **What PostgreSQL lowers, and what it refuses.** Every function, operator and aggregate is matched with
   no catch-all.
   - **Mapped as SQL Server maps them:** `Abs`, `Floor`, `Ceil`, `Sqrt` (null for a negative argument),
     `Trim` (the reference's four characters, spelled with `chr`), the arithmetic, comparison and logical
     operators, `Count`, `CountDistinct`, `Sum`, `Mean`, `Min` and `Max`.
   - **`Round`** is spelled `sign(x) * floor(abs(x) + 0.5)`. This is the reference's own formula, probed:
     `0.49999999999999994` rounds to 1 there, which is not .NET's away-from-zero rounding, and
     PostgreSQL's `round` rounds a double half to even. A test pins the premise against the reference.
   - **Mapped here and refused by SQL Server:** `Replace`, `Contains`, `StartsWith` and `EndsWith`.
     PostgreSQL's `replace`, `strpos`, `starts_with` and `right`/`length` match literally and
     case-sensitively, with no wildcard. Probed against the reference: an empty search, case, `%`, nulls,
     and an astral suffix.
   - **Refused:** `Lower` and `Upper` (case folding by the collation's character classes, which under `C`
     reach ASCII only). `Length`, `Substr` and `IndexOf` (they count code points, where the reference
     counts UTF-16 code units; probed: an emoji has length 2). `DatePart` and `DateDiffDays`. `Concat`.
     `Least` and `Greatest` (a null is skipped). `Div` and `Mod`. `Median` and `StdDev` (not measured).
     `First` and `Last`. `Cast`. The exact roundings. The empty list.
   - **The change counter is `None`.** The write-ahead log position moves for every database in the
     cluster and misses an unlogged table.

   *Reopen* a mapping on the first unexpected difference an armed run reports.
3. **The differences, and where the two dialects part.**
   - **Collation and case** are *spelled* here (`COLLATE "C"`), and the armed leg requires that no fixture
     differ as `CaseInsensitiveCollation` predicts. SQL Server *declares* them. The two dialects part on
     `difference-collation-case` and `difference-collation-order`. Both fixtures declare the pin, so the
     difference is pinned on both: SQL Server shows it, and PostgreSQL agrees.
   - **Code point order** is *declared* by a new pin, `CodePointOrder`. Under `C`, PostgreSQL orders
     strings by code point, and the reference orders them by UTF-16 code unit. The two part only where an
     astral character meets one in U+E000 to U+FFFF. The pin predicts the reference over seed and bindings
     re-encoded so that code-unit order is code-point order. Fixture: `difference-code-point-order` (3 by
     code unit, 2 by code point). SQL Server agreed on it (ruling 6). PostgreSQL differs as pinned,
     measured on the engine (ruling 5).
   - **Null ordering** is *spelled*. **Integer division**, **decimal scale on division** and **date
     truncation** are *refused*. **Float summation order** is *declared*. **A pushed sum's width** is
     *decoded*: PostgreSQL's `sum` and `count` answer a `bigint`, and `decodeCell` narrows it, refusing a
     sum past int32 with the reference's refusal. These use the existing fixtures.
   - The four constructs ruling 2 maps here and SQL Server refuses keep their `reach-*` fixtures in the
     refusal set, not the subset. PostgreSQL lowers them there, so its agreement on them is checked
     wherever the kit runs, and the subset a dialect is certified on does not widen.
4. **The kit's seed gains a table, and the kit version does not advance.** The seed gains `words`
   (physical `CK_WORD`), and the bindings gain `p_private_use`, for the code-point fixture. `seed.json`
   changes for the new table, and `manifest.json` changes for the two new ids (64 fixtures). Every existing
   fixture file is byte-identical, and so is each existing table's encoding inside `seed.json`. A host
   that loads the new seed gains a table no earlier fixture reads. The set is additive, and the 0.1.0 slot
   is an untagged draft, so the kit's stamp, which is the assembly version, rides it. A released kit would
   take a new version for the same change. *Reopen* if a seed change ever alters an existing table.
5. **The PostgreSQL leg is armed by configuration and Pending without it, and its first run is recorded
   (amended 2026-10-23, data#4).** With `FUARAN_DB_POSTGRESQL` set to a connection string, the suite does
   the following:
   - It creates a database (`TEMPLATE template0`, UTF-8), seeds it, runs the kit, fails on any unexpected
     difference or any case-insensitive verdict, and drops the database (`WITH (FORCE)`). It prints one
     line per fixture: the verdict, the steps the engine ran and where the boundary fell.
   - It runs the falsifier: a dialect that reads strings bare, over a database created under the ICU root
     locale. That run must go red.
   - It runs this dialect over that same ICU database, where it must still agree. That is the falsifier's
     converse: it shows the `COLLATE "C"` read is what turns the run green, not an order the database
     happens to share with the reference.

   Requirements: PostgreSQL 11 for `starts_with`, 13 for the forced drop, and 15 for the ICU database.

   **The recorded run.** PostgreSQL 17.11 (`PostgreSQL 17.11 on x86_64-windows, compiled by
   msvc-19.44.35229, 64-bit`), from the EDB installer (`winget install PostgreSQL.PostgreSQL.17 --version
   17.11-5`), as a local Windows service on an ARM64 machine, so the x86-64 server runs under emulation.
   The server's default databases are UTF-8 with the libc collation `English_United Kingdom.1252`, and the
   run's database inherits it.
   - **Before any fix:** 64 fixtures. 63 agreed, 1 differing as pinned, 0 differing unexpectedly.
   - **After:** the same, because nothing differed unexpectedly and the dialect was not changed. The only
     fix was in the suite's host. Its engine description joined `datlocprovider`, a `"char"`, with `||`.
     PostgreSQL refuses that (`42725`, operator is not unique) before the kit runs, so the leg had never
     reached the kit.
   - **The differences, with their dispositions:**
     - `difference-code-point-order` differs as pinned (`CodePointOrder`), as ruling 3 predicted. It is
       the one fixture whose verdict differs from SQL Server's, and the pin stays.
     - `difference-collation-case` and `difference-collation-order` agree, so the spelled `COLLATE "C"`
       holds on the engine. SQL Server shows both as `CaseInsensitiveCollation`.
     - The other 61 fixtures agree, including the ones that exercise ruling 2 on the engine:
       - `filter-round`, the `sign(x) * floor(abs(x) + 0.5)` formula.
       - `reach-replace`, `reach-contains`, `reach-starts-with` and `reach-ends-with`, the four
         constructs SQL Server refuses.
       - `sum-int-overflow`, the `bigint` narrowing.
       - The typed seed, which binds and decodes every column type.

       Of the 64, 45 run at least one planned step on the engine and 19 stop at a refusal at step 1. Those
       19 still scan and decode the source there.
   - **ICU root locale (`und`):** this dialect gives 63 agreed, 1 differing as pinned, 0 differing
     unexpectedly. The falsifier gives the same counts, with `difference-collation-order` differing as
     `CaseInsensitiveCollation`, so it is red, as required.
   - **The falsifier over the libc database as well** was probed once and not kept as a test: 62 agreed and
     2 differing as pinned (`CaseInsensitiveCollation` on `difference-collation-order`, `CodePointOrder` on
     `difference-code-point-order`). So the bare read is wrong under the server's default locale too, not
     only under ICU.
   - No conformance database survived the runs.

   No difference stays open. Nothing in the `Dialect` seam, the kit or its fixtures changed, so
   `STABILITY.md` is untouched and every fixture is byte-identical. *Reopen* a mapping on the first
   unexpected difference a later armed run reports, including one on another server version or locale.
   The in-memory run still lowers all 64 fixtures through this dialect and agrees on all 64.
6. **The first dialect's recorded run, repeated after the seam change.** SQL Server 2025 LocalDB,
   17.0.4025.3 (Express Edition, 64-bit), collation `SQL_Latin1_General_CP1_CI_AS`.
   - **Before**, on `0f8ffbe`: 62 fixtures. 61 agreed, 1 differing as pinned, 0 differing unexpectedly.
   - **After**: 64 fixtures. 62 agreed, 2 differing as pinned, 0 differing unexpectedly.
     `difference-collation-case` and the new `difference-collation-order` differ as pinned
     (`CaseInsensitiveCollation`), and the new `difference-code-point-order` agreed.

   The falsifier went red as required both times.
   - **Again on 2026-10-23 (data#4)**, in the same suite run as ruling 5's PostgreSQL leg, on the same
     LocalDB: 64 fixtures, 62 agreed, 2 differing as pinned, 0 differing unexpectedly, the falsifier red,
     and the in-memory legs of both dialects at 64 of 64. On this ARM64 machine the `(localdb)\` alias
     fails, because the client cannot load the x64 `SQLUserInstance.dll`. The leg connects through the
     instance's named pipe (`sqllocaldb info`) with `Encrypt=false`.

## 2026-10-12 — D10: the model projected per peer (Phase 1907)

In the custodian topology the provider, the model and the policy run on the far side of a peer call. The
requester still needs something to build a pipeline against, and may not be given the whole model, because
what exists is itself information. `ModelProjection` answers the part one subject may read. Seven rulings,
each with what would reopen it.

1. **A projection is a model, and a function of the readable part alone.** `project model grants` keeps
   the classifications the model declares and the grants reach; each table with a column of one of them,
   holding just those columns; each source holding such a table; each relation whose tables and key
   columns all survive (a relation that lost one key pair is dropped, never narrowed, since a join on fewer
   keys is another relation); and each measure whose column survives. Ids and names are kept, because
   relations and measures name columns by id and pipelines read names. The root keeps its id and name, so
   the empty projection is `Model.empty` of the model the requester addressed. The output is an ordinary
   model and passes every model rule. *Reopen* if the root's name is itself to be withheld.
2. **What it never carries.** Physical identifiers become the model names (the field stays, so the model
   codec carries a projection unchanged); row policies, limits, a source's fingerprint and the recording
   rule are dropped; no classification outside the grants is declared. The shard reads that a projection
   is "a function of the model's hash and the subject's grants": it is a function of the model and the
   grants, deterministically, but it does **not** carry the model's hash, since two models that differ only
   in what the subject cannot read must project to the same bytes, and a carried model hash would tell
   them apart. *Reopen* never by addition: carrying more is a change to the posture (STABILITY.md).
3. **The grants travel with it, normalised.** A projection carries one grant per declared classification,
   at the highest level any of the subject's grants names, in the model's order. The requester needs the
   level to foresee the aggregate-only rule, and the principal and attributes are not carried: two
   subjects with the same grants share a projection. A decoded text that is not its own projection under
   its own grants, or is not a well-formed model, is refused (`DB-WIRE-WRONG-SHAPE`); that one fixed-point
   check covers every part a projection may not carry. *Reopen* if grants gain a third level.
4. **The requester's check is the custodian's column authorisation, run over the projection with every
   table taken to hold withheld columns.** `ModelProjection.admits` runs the same walk as
   `Policy.columns` (`Policy.admit`'s first half, now public), with one difference: each table's rows carry
   one more lineage, for the columns the projection may withhold, classified by a mark no grant names.
   A use of every column of the rows (a result, a `Distinct`, a set operation) meets it and is refused as
   `DB-PROJECTION-WITHHELD`; projecting the table to named columns drops it. The projection cannot say a
   table hides nothing, since saying so would distinguish two models the subject may not tell apart, so this
   is conservative by construction: the requester refuses some pipelines the custodian would admit, and the
   laws show that it happens. Every other refusal is the policy's own code. *Reopen* if requesters need
   whole-table reads, which would need the custodian to publish completeness as a deliberate disclosure.
5. **A join's renaming is the subtle case.** The evaluator suffixes a right column whose name the left rows
   hold, and withheld columns take part in that renaming. So under a projection, a right column's joined
   name carries the withheld lineage when the left rows may hide a column (the name could be the left's),
   and a `_right` name carries the right table's withheld lineage too (a withheld right column could hold
   that name ahead of it). Reading such a name is refused; naming the left rows first, and reading names
   that cannot collide, is admitted. Both rules were shown load-bearing by removing each and watching the
   agreement law fail; the `_right` rule is reached rarely by the generator (in 4 of 61 seeds at 2000 cases
   with it removed), so a worked test pins it as well. *Reopen* if the evaluator's renaming changes.
6. **Drift is in the names a pipeline reads.** `drift pinned fresh` reports columns added, removed and
   retyped per table (Core's `Schema.diff`; a rename is a removal and an addition, an order change is none),
   relations and measures added and removed by name, ends or keys and aggregate, and grant levels changed.
   A removal, a retype `ColumnType.widens` does not allow, and a lowered grant are breaking; additions and
   widenings are not. The pin is the projection's hash, `sha256:` over its canonical text. *Reopen* if a
   relation rename should be read as a rename rather than a removal and an addition.
7. **The laws live with the code** (`ModelProjection.Laws`, which adds the released
   `Fuaran.Core.Conformance` to `Fuaran.DB`, as the provider and session packages already reference it).
   Over generated models, grants, twins and pipelines: total, pure, idempotent, monotone in the grants, a
   well-formed model, never carrying a physical identifier, policy, limit, fingerprint, recording rule,
   unreadable classification or unreadable table, the same bytes for a twin that differs only outside the
   grants, a round-tripping wire, drift that is never breaking for more grants and breaking for fewer
   exactly when they read less, and agreement: a pipeline the projection admits is one `Policy.columns`
   admits for the same subject, with the same columns at the same levels. The converse is not claimed:
   the custodian also applies cost, group-size and row-policy rules, and the projection's conservatism
   refuses more. The adequacy guard demands six verdicts, from both admitting (with a join and with an
   aggregate-only column) to each kind of refusal. A seventh, a policy refusal the custodian would not make,
   was never reached in 122,000 cases (61 seeds of 2,000) and is not demanded. The peer contract and the projection's
   transport are out of scope here; this ships what the contract would carry.

## 2026-10-11 — D9: the connection record (Phase 1903)

A new package, `Fuaran.DB.Session`: what passed over a connection, recorded as a hash-chained op-stream on
Core's, so a published figure can name the pipeline, the policy rules, the statement, the schema and
fingerprint, the row count and the moment it came from. Nine rulings, each with what would reopen it.

1. **The model marks what is recordable; the model gains a field to say so.** The phase's task reads "a
   parameter value or a result row is recorded only under a classification the model marks recordable",
   and the model as it stood marked nothing: `ModelSpec` held only `Classifications`. So `ModelSpec` gains
   `Recordable: string list`, the classifications whose values a record may hold. Empty is the default and
   records nothing. The wire writes it only when it names something, so every existing vector keeps its
   bytes, and a present empty array is refused as a second spelling. A new rule, `DB-RECORDABLE-UNDECLARED`,
   refuses a recordable classification the model does not declare. The alternative, a recordable set the
   host declares when it opens a session, was considered and declined, because the task says the
   model marks it. Breaking for a full-literal `ModelSpec` on the 0.1.0 draft (STABILITY.md). *Reopen*
   when recordability needs a finer grain than the classification.
2. **One decision per request, over what the policy says it reads.** A request's reads are the
   classifications of every column `PolicyRule.ColumnsGranted` lists, every column an applied row policy
   names, and every column a group floor counts (`Recording.reads`). If all are recordable, the record holds
   the parameter values, the result rows and the pipelines verbatim. Otherwise it holds none of them. The one
   decision covers every value because a pipeline's literal is lowered to a parameter: recording the literal
   while withholding the parameter would publish what the rule withholds. A withheld pipeline is recorded
   with each literal and each embedded operand replaced by a numbered `withheld:N` slot. What remains is its
   shape (columns, verbs, operators, named parameters), and that is enough to say which pipeline it was. The
   rule over-approximates, because it does not trace which output column a classified input reaches. That
   is sound, and the price is withholding some values that could have been recorded. *Reopen* with
   per-column lineage from the provider.
3. **A refusal to record is an op, and the reducer enforces the rule.** `Withheld` names the part
   (parameters or rows) and exactly the unrecordable classifications read. The reducer refuses
   `ValuesRecorded` or `RowsRecorded` for a request whose own `Admitted` op says it reads an unrecordable
   classification, refuses a `Withheld` that does not name exactly those, and refuses a digest or capture key
   of the wrong form. So a stream that breaks the rule does not fold. The rule is a property of the record,
   not a promise made by its writer.
4. **A withheld result's digest is committed, not plain.** A plain SHA-256 over a one-row count is one guess
   away from its value. A result whose rows are withheld is therefore digested under a secret the host keeps
   (`ResultDigest.Committed`). The host can later show that a result is the one recorded, and nobody without
   the secret can test a guess against it. A recordable result's digest is plain, so anyone holding the rows
   can check it. For the same reason a withheld request has no capture key: the key hashes the values. And a
   fingerprint's change value is withheld when its change column is not recordable, with the table named.
   *Reopen* if a verifier must check a withheld result without the host.
5. **The statement hash is over the five inputs that fix it, and no value.** It is SHA-256 over an injective
   pre-image of the text, the parameter count, each parameter's marker and type, the model's hash (over its
   canonical wire), the dialect's id and version, and the provider's version. The provider's version is read
   from its assembly (`major.minor.patch`), never typed by a host. The dialect's version is declared by the
   host when it opens the session, because a `Dialect` is a record of functions with no version of its own.
   The lowering is pure, so two hosts holding the same five inputs hold one hash. *Reopen* if the `Dialect`
   record gains a version, which would replace the declared one.
6. **The capture key follows `Query.invocationKey`'s pattern, with SHA-256.** It is the statement's hash,
   `#`, and a hash of the name-sorted bindings, three fields each, spelled exactly as the invocation key
   spells a cell. SHA-256 replaces FNV-1a, so that two distinct bindings sharing a key is out of reach rather
   than merely unclaimed. A captured session replays through `Session.replayExecutor`, which answers from
   the record and refuses a miss by name. `Session.replay` takes no executor at all: it rebuilds a
   statement's result from the captured rows, runs the recorded local suffix again, and compares digests.
7. **The reader refuses by the classes Core names.** A session's wire is Core's JSONL chain, hashed with
   SHA-256. Core 0.36.0 names no "torn tail" or "rewound head" class, so the reader maps both onto what Core
   does name. A line that does not scan is Core's `JsonlFault`, called a torn tail when it is the last line.
   A broken chain is Core's `ChainBreak`. A head other than the one the reader holds has the shape of Core's
   `AppendRejection.StaleHead` and is reported as rewound. The held head matters because a hash chain
   authenticates every prefix of itself: a truncation at a line boundary verifies, and only an anchored head
   catches it. *Reopen* when Core's typed load faults (its unreleased `StreamLoadFault`) ship, and adopt
   them.
8. **The export is an in-toto Statement v1 in a DSSE envelope, and the signer is an argument.** The one
   subject is the session's head, so a signature covers every record through the chain. The predicate
   summarises what the record claims: each statement was derived from a tree under a policy, and no result
   is claimed correct. `Export.sign` takes each signer as `{ KeyId; Sign: byte[] -> byte[] }` over DSSE's
   pre-authentication encoding. The package holds no key and references no signing package: it is a
   provider at the witness seam, not a consumer of it.
9. **The carried task 2008.t3 is the `Fingerprinted` op.** Beside each statement it guarded, the record
   holds the source id, the method `Fingerprint.ofSource` returns, the kind from `Fingerprint.disclose`, the
   reading taken before the statement (from `Probe.forSource` and `Probe.readTables`, or the host's file
   metadata), and `Fingerprint.compare`'s verdict against the session's previous reading of that source.
   The verdict is computed over the true readings the session holds. The reducer recomputes it whenever
   neither reading had a value withheld, so a forged verdict does not fold.

## 2026-10-11 — D8: the SQL Server dialect and the conformance kit (Phase 1901)

Two packages: `Fuaran.DB.Dialect.SqlServer`, the first dialect, and `Fuaran.DB.Conformance`, the kit that
says what "agrees with the reference" means for an engine. Six rulings, each with what would reopen it.

1. **The dialect seam is reopened, as D4.8 said it would be.** T-SQL has no boolean type, so the record as
   Phase 1900 shipped it could not spell a bit column used as a condition (`WHERE [flag]`), a `CASE` or
   `COALESCE` yielding a condition, or a `MIN` over a bit; and a pushed `Sum` over `int` could not be
   widened without the type of the column it sums. The record gains three fields: `RenderAggregate`,
   given the aggregated column's type; and `ValueAsCondition` and `ConditionAsValue`, which the renderer
   calls where a scalar's form and its position disagree (a value in a `WHERE`, a `CASE` test or a logical
   operand; a condition anywhere else). Both are identity for an engine with a boolean type, and the
   reference dialect's text is unchanged byte for byte; the placement laws hold over it at the Phase-1900
   seed and iterations, unchanged. Breaking on the 0.1.0 draft (STABILITY.md). The probe's two aggregates
   moved to `RenderAggregate` with it. *Reopen* when a dialect finds another construct it cannot spell.
2. **What the dialect lowers, and what it refuses.** Every function, operator and aggregate is matched
   with no catch-all and either mapped or refused with a reason the dialect's README names. Mapped:
   `Abs`, `Round`, `Floor`, `Ceil`, `Trim` (the reference's four-character set, spelled), `Sqrt` (null for
   a negative argument, spelled), `+`, `-`, `*`, the comparisons, `AND`, `OR`, `Count`, `CountDistinct`,
   `Sum`, `Mean`, `Min`, `Max`. Refused: the string functions whose T-SQL counterpart reads the collation
   or counts from 1, `DatePart` and `DateDiffDays`, `Concat`, `Least` and `Greatest`, `Div`, `Mod`, the
   substring operators (predicted by recipe 07, D4.4), and the aggregates and constructs the provider's
   own subset excludes. Mapping one of them is a claim of parity: *reopen* only with a fixture that shows
   it against an engine.
3. **The differences, each pinned one of three ways, each with a fixture.** *Spelled* so the engine
   agrees: null ordering (an explicit null flag per key), booleans (ruling 1), a mean (`AVG` over a float
   cast), a negative root. *Refused* so the step runs locally: integer division and decimal scale on
   division (`Div`, `Mod`, `Quotient`, `Rounded`), date truncation (`DatePart`, `DateDiffDays`). *Declared*
   where the engine's answer may differ and the kit can say how: collation and case, and the float
   summation order. The integer width of a pushed `Sum` (D4.6) is *decoded*: the sum is widened to
   `bigint` in the engine and `decodeCell` refuses it past int32 with the reference's own refusal, so the
   statement no longer fails where the reference refuses.
4. **A pin is checkable, never a waiver.** The kit's verdicts are agreed, differing as pinned, and
   differing unexpectedly. A fixture's answer is differing as pinned only when it EQUALS an answer the pin
   predicts: under `CaseInsensitiveCollation`, the reference's over case-folded seed and bindings; under
   `FloatSummationOrder`, the reference's over some order of the source rows (a source of at most seven).
   Any other difference is unexpected. Rows compare as a bag unless the fixture ends in a page whose keys
   are unique over what it keeps. *Reopen* the pin set when a dialect meets a difference neither predicts.
5. **The kit takes the host's executor and goes through the policy.** No package opens a connection; the
   kit's `Host` seeds the physical tables and runs a statement, answering rows or a `HostFailure`. Each
   fixture is admitted by `Policy.admit` for a subject granted the seed's one classification, so the kit
   certifies the path a host uses: admit, lower, execute, finish. Every fixture therefore ends in a
   `Limit` within the seed's ceiling, and a slot bound at run time (a sort key or page count from a
   parameter) is not a fixture, because the policy refuses it before lowering. The fixtures are
   emitted to `conformance/` stamped with the kit version, and the suite fails when the emitted set and
   the committed one differ.
6. **The repository's own leg is armed by configuration and Pending without it.** With
   `FUARAN_DB_SQLSERVER` set to a connection string, the suite creates a database, seeds it, runs the kit,
   fails on any unexpected difference, runs the kit again through a dialect that reads a bit as a
   condition and requires it to go red (the falsifier), and drops the database. Without it the leg is
   reported as ignored, never failed, and the output says Pending and why. The kit over the in-memory
   interpreter, through the reference dialect and through this one, is mandatory and agrees on every
   fixture. **The first recorded run**: SQL Server 2025 LocalDB, 17.0.4025.3 (Express Edition, 64-bit),
   collation `SQL_Latin1_General_CP1_CI_AS`, 62 fixtures: 61 agreed, 1 differing as pinned
   (`difference-collation-case`, `CaseInsensitiveCollation`), 0 differing unexpectedly. The float
   summation fixture agreed on that engine. *Reopen* the subset's claim on the first unexpected
   difference any host reports.

## 2026-10-11 — D7: Substrait as a second lowering target, measured and declined (Phase 1908)

The question was whether the provider should also emit Substrait, the serialised relational-algebra format,
so that every engine reading it is reached for the cost of one target rather than one dialect each. The
phase measured first. **The answer is decline, for now.** 34 of the 58 constructs in the declared subset
(58.6%) map onto the format without a pinned difference, 23 map only with one, and 1 does not map. Through
the one consumer this domain's hosts already meet, 32 map, with every parameter reduced to a literal. The
format standardises how a construct is SPELLED. It does not settle what it MEANS, so the parity work a
dialect does is still done per consuming engine. Five rulings, each with what would reopen it.

1. **The survey, from primary sources, read 2026-10-11.**
   - *The specification* (`substrait-io/substrait`). Current release v0.106.0, 2026-10-11. The project is
     pre-1.0 and releases weekly (v0.105.0 2026-10-04, v0.104.0 2026-09-27, v0.103.1 2026-09-20). Releases
     still break: v0.98.0 removed deprecated fields, and v0.101.0 changed the extension identifiers to URNs.
     Read at `main`: `proto/substrait/algebra.proto`, `proto/substrait/plan.proto`, the function catalogue
     under `extensions/` (`functions_arithmetic`, `_arithmetic_decimal`, `_boolean`, `_comparison`,
     `_string`, `_rounding`, `_rounding_decimal`, `_datetime`, `_aggregate_generic`), and the per-function
     test cases under `tests/cases/`.
   - *What it offers the subset.* `JoinRel` has `LEFT_SEMI` and `LEFT_ANTI`. `SortField` states nulls last in
     either direction (`ASC_NULLS_LAST`, `DESC_NULLS_LAST`), which is D4.5's pin spelled as data. `FetchRel`
     takes its count and offset as expressions. A plan can carry parameters: the `DynamicParameter`
     expression, bound through `Plan.parameter_bindings`. The format also publishes a per-function test-case
     corpus that a consumer can run, a function-level conformance suite.
   - *The consumers* (`substrait.io/community/powered_by`, which carries no date). Acero and Velox consume.
     DataFusion produces and consumes. DuckDB produces and consumes, through a community extension. Ibis
     produces. Gluten turns Spark physical plans into Substrait. ADBC and Arrow Flight SQL carry plans as a
     query form. There is also an R interface.
   - *The DuckDB consumer* (`substrait-io/duckdb-substrait-extension`, last commit 2026-10-09). It is
     installed `FROM community`, not shipped in DuckDB itself. It pins specification 0.102.0, four releases
     behind. Its source (`src/from_substrait.cpp`) has no `DynamicParameter` case, so a parameter must reach
     it as a literal. It reads a `FetchRel` count and offset only as integer literals. It reads one function
     option, `distribution` for `std_dev`. Every other option a mapping relies on, such as `divide`'s
     `on_division_by_zero`, is ignored, and the engine's own function decides. It refuses the
     null-propagating `least` and `greatest` by design, because DuckDB has no such function, and it refuses
     an integer `median`.
   - *The format is not fully self-consistent yet.* `functions_arithmetic.yaml` lists `sqrt`'s
     `on_domain_error` as `NAN` or `ERROR`, while the test case `sqrt(-1::i64) [on_domain_error:NAN]` answers
     null.
   - *.NET.* `Substrait.Net.Protobuf` 0.106.0 (Apache-2.0, 2026-10-11, depends on `Google.Protobuf` only) is
     the generated bindings, released in step with the specification. `Substrait.Net` 0.1.1 is a higher-level
     library. If the target is ever built, adopting the bindings is the route. Vendoring the `.proto` files
     would only re-create a package that already tracks every release.

2. **The mapping table.** Each construct the provider asks a dialect about, and each relation and expression
   form the statement can carry, against the format. *Mapped* means the format's definition gives the
   reference evaluator's answer. Where the format needs a cast to get there, the cast is exact (a 32-bit
   integer to a 64-bit float), so the provider can insert it, and the row still counts as mapped. *Pinned*
   means the format's definition leaves a difference that someone must pin or exclude. *Unmappable* means
   the catalogue has nothing to map to. Rows marked *outside* are outside the declared subset (D4.4) and are
   not counted.

   | Construct | Format | Verdict | Reason |
   |---|---|---|---|
   | `Scan` | `ReadRel` over a `NamedTable`, `base_schema` from the model | mapped | physical identifiers only, as D4.3 |
   | `Where` | `FilterRel` | mapped | |
   | `Select` | `ProjectRel` with an emit mapping | mapped | the result is read positionally, as now |
   | `Join` (form) | `JoinRel`, the condition an `and` of `equal`s | mapped | `equal` over a null key is null, so it matches nothing |
   | `Aggregate` (form) | `AggregateRel`; `NonEmpty` as a `count()` measure, a filter on it, then a projection | mapped | the D4.5 pin, spelled as relations |
   | `Ordered` | `SortRel` with `*_NULLS_LAST`, then `FetchRel` | mapped | nulls last is native to the format |
   | `Derive` | `ProjectRel` whose expressions are the computed columns | mapped | added 2026-11-12 (D15): the expressions are the rows below |
   | `Window` | `ConsistentPartitionWindowRel`, its functions from the catalogue's window functions (`row_number`, `rank`, `dense_rank`, `lag`, `lead`) and aggregates over a frame | pinned | added 2026-12-14 (D39): the format leaves the order of rows that tie to the consumer, and a frame's `sum` carries the `Sum` row's difference |
   | `Not` | `not` | mapped | Kleene |
   | `IsNull` | `is_null` | mapped | |
   | `Coalesce` | `coalesce` | mapped | the format wants at least two arguments; one argument is itself |
   | `Case` | `IfThen` | mapped | an untaken branch cannot raise, as in the reference |
   | `InList` | `SingularOrList` | mapped | defined as a disjunction of `equal`s, which is three-valued membership |
   | `Cast` | `Cast`, `failure_behavior: THROW_EXCEPTION` | pinned | added 2026-11-12 (D15): the int-to-fp64 cast the provider admits is exact, but the format leaves an int-to-boolean and a boolean-to-int cast's meaning to the consumer |
   | `Rounding` | `divide` over decimals, then `round` (`functions_rounding_decimal`) | pinned | added 2026-12-14 (D41): the decimal `divide` answers at a scale the format's own rule derives, so a second rounding can follow the first, and the decimal `round` declares no rounding mode, where the reference rounds the exact quotient once, at the scale and under the mode it names |
   | `Add` | `add` | pinned | a decimal result is `DECIMAL<P,S>`, capped at 38 digits with a scale-reduction rule, where the reference is exact and unbounded; int overflow is the `overflow: ERROR` option, which the consumer does not read |
   | `Sub` | `subtract` | pinned | as `Add` |
   | `Mul` | `multiply` | pinned | as `Add` |
   | `Div` | `divide`, after an exact cast to fp64, `on_division_by_zero: NULL` | mapped | the reference always answers a float and a null on zero; decimal division is refused by the reference, which names `Quotient` |
   | `Mod` | `modulus`, `division_type: TRUNCATE` | pinned | the catalogue has no division-by-zero option for `modulus`, so the reference's null on a zero divisor is not stated; decimal precision as `Add` |
   | `Eq` | `equal` | mapped | null-propagating; int against float compared after an exact cast |
   | `Ne` | `not_equal` | mapped | as `Eq` |
   | `Lt` | `lt` | pinned | the reference orders strings ordinally, and the format states no collation, so the consumer's collation decides |
   | `Le` | `lte` | pinned | as `Lt` |
   | `Gt` | `gt` | pinned | as `Lt` |
   | `Ge` | `gte` | pinned | as `Lt` |
   | `And` | `and` | mapped | Kleene, as the catalogue states |
   | `Or` | `or` | mapped | Kleene |
   | `Contains` | `contains`, `case_sensitivity: CASE_SENSITIVE` | mapped | a literal substring with no wildcards; the test cases cover multi-byte text. This is better than SQL, where the reference dialect refuses it |
   | `StartsWith` | `starts_with`, case-sensitive | mapped | as `Contains` |
   | `EndsWith` | `ends_with`, case-sensitive | mapped | as `Contains` |
   | `Abs` | `abs` | mapped | int overflow is the `ERROR` option, as the reference refuses |
   | `Round` | `round(x, 0)`, `TIE_AWAY_FROM_ZERO` | pinned | the float form maps; the decimal overload (`functions_rounding_decimal`) declares no rounding mode, where the reference rounds half up |
   | `Floor` | `floor` | mapped | fp64 after an exact cast; decimal through `functions_rounding_decimal` |
   | `Ceil` | `ceil` | mapped | as `Floor` |
   | `Substr` | `substring` | pinned | 1-based, and counted in characters (code points), where the reference is 0-based and counts UTF-16 units; a negative start is option-dependent in the format and clamped to 0 in the reference |
   | `DatePart` | `extract` with `indexing: ONE` | pinned | answers an i64, not an int; the reference also reads a string operand, which the format reaches only through a cast |
   | `Concat` | `concat`, `null_handling: ACCEPT_NULLS` | pinned | null propagation matches, but the reference stringifies a non-string argument by its own cell rendering, and the format needs a cast whose rendering is the consumer's |
   | `Trim` | `trim(x, ' \t\r\n')` | mapped | the reference's pinned character set, passed as the argument |
   | `Replace` | `replace` | pinned | an empty search string returns the subject in the reference; the format does not define it and has no test case for it |
   | `DateDiffDays` | (none) | unmappable | the catalogue has no date-minus-date; `subtract` takes only an interval and answers a date |
   | `DateTrunc` | `round_calendar` with `FLOOR` | pinned | added 2026-12-14 (D42): the format's calendar rounding takes its origin and its week's first day as options, where the reference's week begins on the Monday and an instant is read at its UTC day |
   | `Sqrt` | `sqrt` | pinned | a negative argument is null in the reference; the catalogue offers `NAN` or `ERROR`, and its own test case contradicts it |
   | `Least` | `least` | mapped | null-propagating, as the reference; one argument is itself. The DuckDB consumer refuses it |
   | `Greatest` | `greatest` | mapped | as `Least` |
   | `Pow` | `power` | pinned | added 2026-10-24 (compute 0.41.0, read at `main` that day): the reference answers null outside the reals' domain and refuses int32 overflow by name, and a float exponent is host-rounded within 2 ulp; the catalogue states an overflow option only, no domain-error answer and no accuracy bound |
   | `Exp` | `exp` | pinned | added 2026-10-24: host-rounded within 2 ulp in the reference; the catalogue's `rounding` option names a tie rule, not an accuracy bound |
   | `Ln` | `ln` (`functions_logarithmic`) | pinned | added 2026-10-24: the reference answers null at zero and below; `on_domain_error: NULL` states the below, but `on_log_zero` offers `NAN`, `ERROR` or `MINUS_INFINITY`, never null; host-rounded as `Exp` |
   | `Log10` | `log10` (`functions_logarithmic`) | pinned | added 2026-10-24: as `Ln` |
   | `IndexOf` | `strpos` minus one | pinned | `strpos` is 1-based and counts characters, where the reference counts UTF-16 units |
   | `Length` | `char_length` | outside | D4.4; the format counts characters, which is the very unit question D4.4 names |
   | `Lower` | `lower` | outside | D4.4; `char_set` is `UTF8` or `ASCII_ONLY`, with neither specified |
   | `Upper` | `upper` | outside | as `Lower` |
   | `Count` | `count(x)` | pinned | answers an i64, where the reference answers an int |
   | `CountDistinct` | `count(x)`, invocation `DISTINCT` | pinned | as `Count` |
   | `Sum` | `sum` | pinned | int into i64, where the reference refuses past int32 (D4.6); decimal into `DECIMAL<38,S>` |
   | `Mean` | `avg` | pinned | `avg` over an i32 answers an i32 and over a decimal a decimal, where the reference answers a float, so a cast must precede it; the float summation order is the consumer's (D4.6) |
   | `Min` | `min` | pinned | string order is the consumer's collation, as `Lt` |
   | `Max` | `max` | pinned | as `Min` |
   | `Median` | `median`, `precision: EXACT` | outside | D4.4; the consumer refuses the integer form |
   | `StdDev` | `std_dev`, `distribution: POPULATION` | outside | D4.4; this is the one option the consumer reads |
   | `First` | (none; `any_value` is arbitrary) | outside | D4.4 |
   | `Last` | (none) | outside | D4.4 |
   | `WeightedSum` | (none) | outside | D4.4; weighted aggregate evaluated in memory |
   | `WeightedMean` | (none) | outside | D4.4; weighted aggregate evaluated in memory |
   | `WeightedVariance` | (none) | outside | D4.4; weighted aggregate evaluated in memory |
   | `EffectiveN` | (none) | outside | D4.4; weighted aggregate evaluated in memory |
   | `Inner` | `JOIN_TYPE_INNER` | mapped | |
   | `Left` | `JOIN_TYPE_LEFT` | mapped | |
   | `Semi` | `JOIN_TYPE_LEFT_SEMI` | mapped | |
   | `Anti` | `JOIN_TYPE_LEFT_ANTI` | mapped | a null key matches nothing, so its row is kept, as the provider's `NOT EXISTS` keeps it |
   | `Right` | `JOIN_TYPE_RIGHT` | outside | D4.4 |
   | `Outer` | `JOIN_TYPE_OUTER` | outside | D4.4 |
   | `IntType` | `i32` | mapped | |
   | `FloatType` | `fp64` | mapped | |
   | `BoolType` | `boolean` | mapped | |
   | `StringType` | `string` | mapped | |
   | `DateType` | `date`, days since the epoch | mapped | the canonical text converts exactly |
   | `TimestampType` | `precision_timestamp_tz` | pinned | carries a precision and a time-zone reading, where the reference holds whole-second UTC text |
   | `DecimalType` | `decimal`, `P ≤ 38` and a fixed `S` | pinned | the reference decimal is unparameterised; a value past 38 digits has no literal |
   | `Int64Type` | `i64` | mapped | |

   The count, by group: relation forms 6 of 6 mapped; expression forms 5 of 5; operators 8 of 16;
   functions 6 of 14 (7 pinned, 1 unmappable); aggregates 0 of 6; join kinds 4 of 4; parameter types 5 of 7.
   That is 34 of 58 mapped, 23 pinned and 1 unmappable. Through the DuckDB consumer, `Least` and `Greatest`
   fall to refused, which leaves 32. *Amended 2026-10-24:* compute 0.41.0 added `Pow`, `Exp`, `Ln` and
   `Log10`, each pinned (rows above), so functions are now 6 of 18 (11 pinned, 1 unmappable) and the subset
   34 of 62 mapped (54.8%), 27 pinned and 1 unmappable. Four pinned rows only move the decision further
   toward decline; it stands. Both dialects refuse the four by name until a pinned conformance fixture
   shows an engine agrees. No parameter reaches that consumer as a parameter. *Amended 2026-11-12 (D15):* the
   statement gained the `Derive` relation form, mapped, and the `Cast` expression form, pinned, so relation
   forms are 7 of 7 and expression forms 5 of 6, and the subset 35 of 64 mapped (54.7%), 28 pinned and 1
   unmappable. The decision stands. *Amended 2026-12-14 (D39):* the statement gained the `Window` relation
   form, pinned, so relation forms are 7 of 8 and the subset 35 of 65 mapped, 29 pinned and 1 unmappable.
   The decision stands. *Amended 2026-12-14 (D41):* the statement gained the `Rounding` expression form, pinned,
   so expression forms are 5 of 7 and the subset 35 of 66 mapped, 30 pinned and 1 unmappable. The decision
   stands. *Amended 2026-12-14 (D42):* compute 0.52.0 added `DateTrunc`, pinned, so the subset is
   35 of 67 mapped, 31 pinned and 1 unmappable. The decision stands. *Amended 2026-12-15 (D46):* core
   0.48.0 added the 64-bit integer column type, which maps to `i64` without a difference, so parameter types
   are 6 of 8 and the subset 36 of 68 mapped, 31 pinned and 1 unmappable. The decision stands. The suite holds this
   table to the algebra: `SubstraitSurveyTests` goes red when the transform algebra gains a function,
   operator, aggregate, join kind or column type this table does not classify, and when the counts above no
   longer match the table's rows.

3. **The decision: decline, with the evidence.** The shard names the measure, the share of the subset that
   maps without a pinned difference, but no threshold. The threshold follows from what the target was for:
   to reach engines "for the cost of one target and not one dialect each". It pays only if it removes
   per-engine parity work. That needs two things. (a) Beyond the differences D4.6 already leaves to every
   dialect, the format must add no pinned difference of its own. (b) At least one consumer must read the
   format's parameters and honour the options the mapping relies on. Neither holds. On (a), of the 23 pinned
   rows, the collation, decimal-scale, `Sum`-width and float-summation rows are D4.6's own differences in
   the format's spelling. The rest are the format's own: 1-based character units (`Substr`, `IndexOf`),
   i64 counts and an integer `avg`, `DatePart`, `Concat`'s rendering, `Replace`, `Sqrt`, decimal `Round`,
   `Mod` by zero and the timestamp precision. `DateDiffDays` has no mapping at all. On (b), the one consumer
   that reaches an engine the hosts already use reads no `DynamicParameter`, and reads one function option.
   A pinned difference is therefore realised by each consumer's engine, not by the format, and each engine
   needs its own conformance run, which is what a dialect costs. Building now would also ship a target with
   no conformance run behind it. The kit is Phase 1901's and has not shipped. An engine run would also need
   the community extension fetched at gate time, which this repository's gate does not do.
   - *The ruling is the operator's to overturn.* (A) Accept the decline: no target package, and the
     dialects (Phase 1901, and the second dialect) carry every engine, a DuckDB one included. (B) Build
     anyway, on `Substrait.Net.Protobuf`, as a target for DataFusion, Velox and Acero, which read no SQL from
     this provider, with the 24 non-mapped rows refused through the target's own `Refuses` and the
     parameters inlined as typed literals. B buys reach to engines no host here uses today, at the cost of a
     pre-1.0 dependency that releases weekly and still breaks.
   - *Reopen when any of these holds.* The format reaches 1.0, or states a compatibility policy. A consumer
     that a host here uses reads `DynamicParameter` and honours function options. A client needs an engine
     reachable only by a plan. The catalogue gains a date difference and states a string collation. The
     table above is then re-measured, not assumed, and the suite's test says where to start.

4. **If a plan target is ever built, it is not a `Dialect`.** The dialect record (D4.8) is shaped for text:
   it quotes identifiers, writes parameter markers, renders functions over rendered strings, and renders
   paging. A plan target spells none of that. It reads the statement's abstract form, `Statement.Form` (the
   `Relation` tree, with its outputs, physical identifiers and parameter ordinals), together with
   `Statement.Parameters`, and builds the plan from them. The form already is the plan in all but encoding.
   The half of the seam a target shares with the dialects is `Refuses`, which is what places the fold
   boundary. The seam would therefore split in two. (a) A capability half, `Refuses` (and `MapType` for
   reports), which `FoldSplit` asks. (b) A spelling half: text for a dialect, a plan emitted over the
   finished `Statement` for a target. The record is NOT split now. There is one implementer of the spelling
   half, the change would be a breaking change to a seam D4.8 holds open for its first real dialect, and
   reuse over a new abstraction needs the second implementer first. *Reopen* when a plan target is accepted
   under 3(B) or a reopening, and split the record in the same change, recorded as a breaking change in
   `STABILITY.md`.

5. **The positioning in the plan is corrected** where the survey was written from memory. Substrait is
   pre-1.0, so "a query as serialised data" exists, but not yet as a stable contract. The claim that "the
   tools above document the differences between their backends; they do not certify agreement" overstates
   the gap. The format publishes a per-function test-case corpus a consumer can run. What it does not
   certify is plan-level parity against a reference evaluator, which is the distinction this domain draws.
   And the plan's Q9 premise that the format reaches its engines "for little cost" is the one measured here
   and found false. The engines are reached, but each still answers the parity question for itself.

## 2026-10-11 — D6: a cheap source fingerprint (Phase 2008)

A host that re-runs work when a source changes needs to learn that it changed without reading it. A source
may declare a fingerprint the host polls; each method states how far it can be trusted. Seven rulings, each
with what would reopen it.

1. **The model declares the method. The kind and the blind spots are derived from it.**
   `SourceSpec.Fingerprint` is a `FingerprintMethod option`: `ChangeCounter`, `RowCountMaxChange` (per table,
   the change column the model names) or `FileStat` (with or without a content hash). `Fingerprint.disclose`
   derives the kind (`Exact` or `Heuristic`), the changes it can miss, and the moves it can make when nothing
   changed. An author never asserts a kind, and the wire carries none (a `fingerprint` object with an `exact`
   field is refused as an unknown field), so no model can call a heuristic exact. A source with `None`
   declares no fingerprint. Its host must read it or work to a schedule, and the probe says so by name
   (`DB-PROBE-UNFINGERPRINTED`). *Reopen if* a method's guarantee depends on deployment facts the method
   cannot name, such as a counter scoped to one schema on one engine and to a whole server on another. Its
   disclosure would then have to be the dialect's to state.
2. **Exact means no missed change. Over-reporting is disclosed and allowed.** A change counter moves on a
   write that leaves the data as it was, and on writes outside the source when its scope is wider. Both cost
   a re-run and never a wrong result, so the counter is `Exact` with those over-reports disclosed. A content
   hash is exact with nothing over-reported: an unmoved hash is `Unchanged` even when the modification time
   moved. The verdicts are not symmetric. `Unchanged` is only answered under an exact method. A heuristic's
   unmoved reading is `NoChangeSeen`, carrying its misses, so a host cannot read a heuristic silence as an
   exact one. *Reopen if* a counter is found that can stand still across a change inside one history; that
   would make it heuristic.
3. **What each heuristic misses is documented and demonstrated.** Row count plus maximum change value misses
   four things: an update that does not advance the change column; a delete paired with an insert whose
   value does not exceed the old maximum; a change within the column's resolution (Core's timestamps keep
   whole seconds); and a writer whose clock is behind. A file's size and modification time without the hash
   miss a same-size rewrite within the time resolution, or one whose writer restores the time. The suite
   shows the first three row-count misses and the file miss as real data changes the readings cannot see.
   The clock-skew case is the same shape as the second, so it has no test of its own. *Reopen if* a new
   miss is found: it is added to the disclosure, which STABILITY.md classes as a correction that rides.
4. **A row-count fingerprint covers every table of its source, once.** Four rule codes:
   `DB-FINGERPRINT-COVERAGE` for a table left out or named twice, because a change to a table left out would
   never move the fingerprint. `DB-FINGERPRINT-DANGLING` for a table or column the model does not hold.
   `DB-FINGERPRINT-FOREIGN` for another source's table or another table's column. `DB-FINGERPRINT-TYPE` for
   a change column that is not timestamp, date or int, the ordered types a writer stamps. A float, decimal,
   string or boolean maximum does not advance with a change in any useful sense. *Reopen if* a source wants
   to fingerprint some of its tables and leave the rest to a schedule; that would need a per-table
   declaration rather than a gap.
5. **Per dialect: the counter where the engine keeps one, row counts where it does not, file metadata for a
   file.** The dialect seam gains `ChangeCounter: string option`, the statement that reads the engine's own
   change counter or log position. The provider's `Probe.forSource` writes the probe from the model's method
   and the dialect: the counter text; one `SELECT COUNT(*), MAX(<change column>) FROM <table>` per table,
   rendered through the dialect's own quoting and aggregates and refused by name where the dialect refuses
   either aggregate; or a file probe that needs no statement. A counter declared over a dialect without one
   is refused (`DB-PROBE-NO-CHANGE-COUNTER`) rather than silently degraded to a heuristic. `Probe.advise`
   names the counter where the dialect keeps one and the model declares row counts or nothing, because it is
   one statement and exact. It is advice only, and the model's declaration is what probes. The count is
   `COUNT(*)`, not a count of the change column, so a row inserted with a null change value still moves it.
   *Reopen if* a dialect's counter needs parameters, or more than one value, to be read.
6. **The host reads; the domain compares.** As with drift (D2), nothing here opens a connection or a file.
   The host runs the probe, and `Probe.readTables` turns its rows into a reading, refusing a count that is
   not a non-negative integer and a maximum of the wrong type. For a file the host reads the size, the
   modification time in UTC ticks and, where the method asks, `sha256:` and 64 lowercase hex over the
   content. `Fingerprint.compare` is total and pure. A reading of the wrong shape, readings over different
   tables, or a hash the method needs and a reading lacks answer `Incomparable`, which a host treats as
   changed. A maximum is compared by Core's canonical cell token, so `1.50` and `1.5` are one value.
7. **The fingerprint is recorded in the connection record by Phase 1903, not here.** The connection record
   (`Fuaran.DB.Session`) does not exist yet, and its phase already lists the source's fingerprint among its
   ops. This phase supplies what 1903 records: the method, `Fingerprint.disclose`'s kind, and the
   `FingerprintReading` taken before each statement it guarded, with `Fingerprint.compare`'s verdict against
   the previous reading.

## 2026-10-11 — D5: policy before lowering (Phase 1902)

What a subject may read is decided on the tree, before any statement exists, by REFUSAL (the pipeline is not
lowered, and the refusal names the rule, the subject attribute it read and what would satisfy it) and by
REWRITING (steps added to the pipeline, which a reader can inspect). Ten rulings, each with what would reopen it.

1. **Only an admitted pipeline lowers.** `Policy.admit` answers `Admitted`, whose constructor is private to
   `Fuaran.DB`; `FoldSplit.lower` and `FoldSplit.explain` take it, and the statement carries its timeout. The
   ungated lowering is internal to the provider. The placement laws keep their public signature and lower
   through that internal entry point, so a dialect author outside the assembly certifies a dialect with no
   access to an ungated lowering and no `InternalsVisibleTo`; only this repository's suite is granted it, to
   exercise placement on single pipelines. This is neither a public `FoldSplit.Unchecked` (which would make an
   ungated read expressible again) nor an all-admitting policy under the laws (which would make them certify
   placement only for pipelines ending in a page). *Reopen if* a dialect author needs to lower ad hoc pipelines
   outside the laws.
2. **The subject is a value, and the default is deny.** `Subject` is a principal, its attributes and its grants;
   the domain resolves no identity. A grant names a classification and a level, `Aggregate` or `RowLevel`
   (and, since D18, `Keyed`).
   A subject with no grants is refused whole (`DB-GRANT-NONE`), and a column whose classification it holds no
   grant over is unreadable (`DB-GRANT-COLUMN`). A pipeline that reads no column (a projection to nothing)
   still answers a row count under the row policy, to any subject holding some grant. *Reopen if* counting a
   table's rows needs a grant of its own.
3. **A read is followed to the model column it came from.** Every step's reads are walked with each name's
   lineage (renames, derivations, aggregates, a join's `_right` suffix), so a column read only inside a
   predicate counts, a renamed one is still itself, and every column of the RESULT is a read: a pipeline with
   no projection reads everything. A join's right keys are reads; `Distinct` and the set operations read every
   column of both rows they compare. What a rewrite reads (a row policy, a floor count) is the model's read,
   not the subject's.
4. **Aggregate-only means aggregate input only.** A column the subject holds at `Aggregate` may be carried by a
   `Project` or `Derive` and folded into a `GroupBy` aggregate other than `First` and `Last` (each answers one
   row's value). Any row-wise use is refused (`DB-GRANT-AGGREGATE-ONLY`) and named: a predicate, a grouping or
   join key, a sort key, a window or pivot input, a row compared whole, a result column. That includes a filter
   ahead of an aggregate, which is conservative. *Reopen if* a filter on an aggregate-only column ahead of a
   floored aggregate is wanted, with the argument that the floor covers it. *Amended 2026-11-17 (D18, Phase 40):*
   a consumer's cubes join their tables on a pseudonymous key and group on one before aggregating, so this ruling
   refused every one of them, while `RowLevel` admitted a statement returning the keys. For a column held at the
   new `Keyed` level, a grouping key and a join key are no longer row-wise uses: that level admits them besides
   what this ruling admits, and keeps the column's value and its grain out of the result. For a column held at
   `Aggregate` this ruling stands as written.
5. **The group floor is a rewrite.** A grouping that aggregates an aggregate-only column gains one `Count` per
   such input column (the evaluator's `Count` counts present cells, so it is the number of contributors), a
   `Filter` keeping groups at or above the model's floor, and a `Project` back to the written columns. Without a
   declared floor it is refused (`DB-GROUP-FLOOR-UNDECLARED`). An aggregate over already-aggregated columns needs
   no second floor. `Min` and `Max` over a group at the floor still answer one row's value; that is recorded, not
   prevented. *Reopen* with a model-declared rule naming the aggregates a classification admits. (D18.5: the
   floor holds unchanged for a column held at `Keyed`; D18.4: there a `Min` or `Max` answer is held as a key.)
   *Amended 2026-11-17 (D21, Phase 43):* keeping groups "at or above the model's floor" dropped a group whose count
   for an input was zero, an answer about no one, and did so at any floor, so a model could not say "no minimum".
   The `Filter` now drops a group when some count is at least 1 and below the floor; a zero passes while another
   count is at or above the floor, which shows the group has that many rows, and at a floor of 1 every count passes.
   With one counted input above a floor of 1 the comparison is unchanged.
6. **A row policy is a model predicate over the subject's attributes.** A policy's `Param`s name subject
   attributes and are substituted as values before the policy is applied, so a request's bindings never reach
   it; an attribute the subject lacks is refused, naming it (`DB-ROW-POLICY-ATTRIBUTE`). The source's policies
   are the first steps of the admitted pipeline. A joined table's are a `Filter` immediately after an INNER join,
   under the names the join gives its columns, which is equivalent to filtering the table first. A table with a
   policy brought in by any other join kind or by a set operation is refused (`DB-ROW-POLICY-UNWRAPPABLE`): a
   `DataSource` has no wrapped form, and a filter after a left, semi or anti join or a set operation cannot remove
   the rows that decided it. *Reopen when* the transform algebra gains an operand that wraps a source.
7. **Cost limits are model declarations on the limit node.** `LimitSpec` gains `MaxJoins`, `MaxGroupKeys`,
   `MinGroupSize` and `TimeoutSeconds`, each optional and written on the wire only when declared, so no existing
   vector moved. A read is held to the tightest of the limits on the model and on every table it reads. The row
   ceiling and the timeout are required (`DB-COST-CEILING-UNDECLARED`, `DB-COST-TIMEOUT-UNDECLARED`); a join or
   grouping cap no limit declares admits none (`DB-COST-JOINS`, `DB-COST-GROUP-KEYS`). The pipeline must end in a
   `Limit` within the ceiling, with only steps that cannot add rows after it (`DB-COST-LIMIT-MISSING`); its count
   must be literal (`DB-COST-LIMIT-UNBOUND`) and within the ceiling (`DB-COST-LIMIT-CEILING`). Joins are counted
   per `Join` step; grouping keys per `GroupBy` and per `Pivot` index. *Reopen if* set operations need a cap of
   their own.
8. **The verdict carries its record.** `Admitted` holds the written pipeline, the rewritten one, the limits, and
   every rule applied in order: the columns granted with the level that admitted each, each row policy with its
   substituted predicate and its position, each floor, and the cost admitted. Phase 1903's connection record
   carries it as data.
9. **The refusals are one closed union with stable codes** (`Policy.codes`), decided in a fixed order: grants
   held, the pipeline against the model (`DB-PIPELINE`, wrapping the check's own refusal), the column grants
   step by step and then the result, the group floor, the row policies, the cost limits. `Policy.describe`
   says the rule, what it found, the subject attribute it read (`attributeRead`) and what would satisfy it
   (`remedy`).
10. **The laws live in the suite, over a generated sample with adequacy.** Over (model variant, subject,
    pipeline) cases: admission is total and pure; every admitted pipeline checks against the model; a row
    policy survives every admitted pipeline (the rows it excludes change nothing the pipeline answers, a
    pipeline that tries to filter it away among them); every aggregate over an aggregate-only column is
    followed by its floor; every admitted pipeline lowers with its timeout and its placement answers what it
    answers. Sample adequacy demands every refusal code and every rewrite (the row policy at the source and
    after a join, and the floor), and was seen red at six iterations. The row-policy law and the floor law were
    seen red with the policy and the floor stripped; those falsifiers are permanent tests. *Reopen* to publish
    the laws as a package validator when a host composes its own policy.

## 2026-10-11 — D4: the provider and the fold split (Phase 1900)

The second package, `Fuaran.DB.Provider`: a pure function from a dataset model, a dialect, a pipeline and its
bindings to one parameterised statement and the steps left to run locally, or a named refusal. Ten rulings,
each with what would reopen it.

1. **The provider is pure and references nothing but its substrate.** `FSharp.Core`, `Fuaran.DB`,
   `Fuaran.Compute.DataFrame` 0.38.1 and `Fuaran.Core.Conformance` 0.36.0 (for the law vocabulary); it opens no
   connection, reads no clock and references no ADO type. A test reads the project file and goes red on any
   other reference. *Reopen only* by a decision that names the coupling and why a seam cannot carry it.
2. **Bind, plan, split, in that order.** `FoldSplit.lower` substitutes the bindings (scalar parameters and
   slots, list parameters, and the clock once per grain), runs the compute planner (`Plan.explain`) over the
   source's model schema, and walks the PLANNED pipeline, lowering the longest prefix every step of which
   lowers. The planner's reorders therefore reach the split: a filter it moves ahead of a sort lowers with
   the page. The suffix is the rest of the planned pipeline; `FoldSplit.finish` runs it in the reference
   evaluator over the statement's result. `explain` answers the planner's report, how many planned steps
   lowered, and the refusal that placed the boundary, and `describe` says it in sentences.
   - **Reduce or preserve.** Every verb in the subset keeps or drops rows, except a join, which can fan out.
     A join is admitted only along a relation the model declares, which is the model author's statement of
     how the tables relate; the model has no cardinality to check a fan-out against. *Reopen if* `JoinSpec`
     gains a cardinality: a many-to-many join then places the boundary.
3. **The statement is data first and text second.** A `Statement` is the text, the parameters in marker
   order (each a cell with its column type and the dialect's name for it), the result columns, and the
   abstract `Relation` the text was rendered from, one nested select per step. The result is read
   POSITIONALLY into the pipeline's names (`Statement.toTable`), so no pipeline name is ever emitted.
   - **No value is text**: `Scalar` has no literal case. A literal, a bound parameter, a bound list, a
     pinned clock reading and a page's count and offset all become parameters. A parameter's type is its
     cell's; a null takes the type of what it is compared with, and a null nothing fixes places the
     boundary (`Untyped`).
   - **No identifier comes from the request** (the plan's D7): a scan names the model's PHYSICAL table and
     column identifiers, and every other identifier is minted (`c<n>` for columns, `t<n>` for derived
     tables). A join's keys are followed through renames to the model columns they came from, so a
     renamed key still names its declared relation (this is the column provenance D2.6 named as its
     reopening; the pipeline check is unchanged).
4. **The declared subset** (the plan's D5), with the evidence of recipe 07 (`fuaran-core#278`, the pushdown
   measurement: its difference list and friction findings, measured on SQLite at Core 0.30.0) beside each
   exclusion. A construct outside it places the boundary and runs locally, where the reference
   says what it means.
   - **Lowered:** `Filter` over a predicate the planner's totality verdict admits and that is statically
     boolean (`Col`, values, `Binary`, `Not`, `IsNull`, `Coalesce`, `Case`, `InList`, `ApplyFn`); `Project`;
     `Join` of kind `Inner`, `Left`, `Semi` or `Anti` along a declared relation; `GroupBy` with `Count`,
     `CountDistinct`, `Sum`, `Mean`, `Min` and `Max`; `Sort` immediately followed by `Limit`, as one page that
     ends the statement. The recipe lowered this list plus `Derive` with 0 mismatches over 418 pipelines
     under its full pin set.
   - **`Pivot` never lowers**: it would turn data values into identifiers (the plan's D6 and sixth finding;
     the recipe's chart case and `orders-by-segment` both stop at it).
   - **`Derive`, `Window`, `Distinct`, `Unpivot`, `Union`, `Intersect`, `Except` do not lower.** `Derive`:
     20 lines, "a derived column's type over no rows or only nulls" (`probe-derived-type-empty`, `gen-1008`,
     F2); compute's D5 (0.38.1) now types a decided derive statically, which removes most of that class.
     *Reopen* for `Derive` on that evidence (*reopened 2026-11-12 by D15: a derive whose type the schema
     decides lowers*). `Window`: the recipe did not lower it (`top-lines-per-category`
     stops before it, section 8), and its frame is order-sensitive. *Reopened 2026-12-14 by D39: a window whose
     order is shown total, or a rank, lowers where the dialect computes its function as the reference does.*
     `Distinct`: its identity is the
     canonical token (`Int 1` is not `Float 1.0`, NaN is one value), which SQL's does not share; not
     measured. *Reopened 2026-12-14 by D45: a distinct lowers as a grouping on every column where each column
     is one the engine compares as the token does — never a float, and never a string on SQL Server.* `Unpivot` and the set operations grow or combine rows and were not lowered by the recipe.
   - **A `Limit` with no `Sort` before it, a `Sort` with no `Limit` after it, and any step after a page do
     not lower**: "row order (a relation is unordered)", 10 lines (`gen-1021`), and "an order-sensitive local
     step after an unordered statement", 3 lines (`probe-order-sensitive-suffix`); the recipe's split stopped
     34 pipelines at an unordered limit and 83 at a sort.
   - **`Right` and `Outer` joins do not lower**: the recipe did not lower them (4 pipelines, its
     `JoinKindNotLowered`), and they append unmatched right rows after the left ones, an order a relation
     does not keep.
   - **`Median`, `StdDev`, `First` and `Last` do not lower**: `Median` was refused by the recipe (10
     pipelines at an aggregate); `First` and `Last` read row order; `StdDev` is the population deviation here
     and engines differ on which they compute (not measured).
   - **`Cast` does not lower**: "type affinity (the engine coerces where the reference refuses)", 12 lines
     (`probe-type-affinity`, `gen-1011`), and 4 pipelines stopped at a cast or a clock. *Narrowed
     2026-11-12 by D15.2: three conversions and the casts that change nothing now lower.*
   - **`Lower` and `Upper` do not lower**: "case folding beyond ASCII", 3 lines (`probe-case-folding`,
     `gen-1147`, `gen-1260`). **`Length` does not lower**: "string length unit", 1 line
     (`probe-length-unit`).
   - **`Quotient` and `Rounded` do not lower**: the recipe's pin predates the decimal type and exact
     rounding, so decimal scale, the difference the plan's D8 names, was not reachable. *Reopen* when a
     dialect's conformance run measures it. *Reopened 2026-12-14 by D41: an exact quotient lowers where the
     dialect's route rounds it once.*
   - **A membership test against an empty list does not lower**: SQL cannot spell `IN ()`.
   - **A predicate the totality verdict does not admit does not lower** (`MayRefuse`): an engine coerces or
     widens where the reference refuses (type affinity, 12 lines; integer width, 1 line,
     `probe-int-overflow`), so the step runs where the reference reports it.
   - **The substring operators are the DIALECT's call, not the subset's**: "pattern matching", 7 lines,
     pinned on SQLite and predicted refused on T-SQL, so `Contains`, `StartsWith` and `EndsWith` lower unless
     a dialect refuses them.
5. **Pinned in the form, not by the dialect**, each a difference the recipe measured: nulls sort last in
   either direction (5 lines, `probe-null-ordering`, `gen-1188`), which every order key of a page states
   and `RenderPaging` must spell; a keyless aggregate over no rows answers none (6 lines,
   `probe-empty-global-aggregate`), which `Aggregate`'s `NonEmpty` states and the renderer spells as
   `HAVING COUNT(*) > 0`; a negative count or offset (4 lines, `probe-negative-limit`) is clamped to zero at
   bind, as the reference clamps it; a repeated column name (1 line, `probe-repeated-name`, F1) places the
   boundary, because a result is read back by name.
6. **The remaining differences are a dialect's to pin or exclude** (Phase 1901): collation (2 lines),
   integer division (1), float summation order (2), sort stability under ties (1), decimal scale, and the
   integer width of a pushed `Sum` (1). The last is the one place a lowered prefix can refuse: the reference
   dialect refuses it as the reference does, and a real dialect pins it where it decodes the result.
   *Amended 2026-12-15 (D47):* decoding keeps that refusal only where a cell of the sum reaches the result, so no
   step that could keep a group's row or the sum from the result lowers after an int sum, and a statement carrying
   one reads every group's row or refuses the cut.
   Parity is claimed as written over the reference dialect, which keeps arrival order; over a real engine
   the claim is the conformance subset Phase 1901 states (bag parity unless a page ends the statement,
   unique sort keys under a limit).
7. **The clock and the parameters lower only when bound.** A `Now` with no clock pinned, and a parameter
   the bindings do not hold, place the boundary; the step then refuses locally exactly as the reference
   does (`UnpinnedClock`, `UnboundParam`). A slot bound to a cell of the wrong shape is `MayRefuse`.
8. **The dialect seam is a record of functions** (`seam:Fuaran.DB.Provider.Dialect`): quote an identifier,
   write a parameter marker, render a function (scalar functions, operators and aggregates, over rendered
   arguments), render paging (an ordering with nulls last, then a count and an offset), map a column type,
   and declare what it refuses (`Construct -> string option`, asked before each construct is emitted; a
   refusal places the boundary). No dialect ships in this phase. *Reopen* the record's shape when the first
   dialect finds a construct it cannot spell through it; it rides the draft until then.
9. **The refusal union has a case per reason**, nineteen, and three of them refuse the pipeline whole
   (an embedded source, an unmodelled source, a source with no columns); the rest place the boundary.
   Each names the step and what the model or the bindings do hold, and `Refusal.describe` names the rule.
10. **The placement laws are the validator** (`validator:Fuaran.DB.Provider.PlacementLaws`), on the shape of
    the compute package's `plannerLaws`: over generated (model, pipeline, table) triples, the statement run by
    an EXECUTOR the caller supplies, followed by the local suffix, equals the reference evaluator over the
    pipeline as written, the same table on `Ok` and the same `EvalError` on `Error`; every statement is built
    from the model and its parameters alone; the report accounts for every planned step; lowering is pure;
    nothing throws. Sample adequacy demands every refusal (the dialect's own only when it refuses something
    the sample draws), every lowered verb and join kind, every side of the split, a keyless aggregate over no
    rows, a refusal from the reference and one from the statement. The executor is a function, so the laws
    open no connection: the suite's reference dialect interprets the form in memory, with SQL's relational
    meaning and the reference's scalar and aggregate semantics, and an engine-backed run is Phase 1901's
    kit. The parity law was seen red over an engine that orders nulls first and over one that answers a
    keyless aggregate over no rows, and the request-text law over a scan that named model names; those
    falsifiers are permanent tests.

## 2026-10-11 — D3: the licence is Apache-2.0

**Decided by the operator, 2026-10-11**, closing the licence half of D1.1 when Phase 1899 closed.

1. **Apache-2.0.** `LICENSE` and `NOTICE` are at the root, and every package carries
   `PackageLicenseExpression` from `Directory.Build.props`, so a new package inherits it.
2. **Visibility is unchanged.** The repository stays private; making it public, and publishing any package
   beyond a local feed, are separate and deliberate acts.

## 2026-10-11 — D2: the dataset model (Phase 1899)

The first package, `Fuaran.DB`: the domain's artefact as a typed tree, its ops, its validators, the check of a
pipeline against it, seeding and drift, a canonical wire and an AI-tools surface. Ten rulings, each with what
would reopen it.

1. **The artefact is the dataset model, as a closed union over a homogeneous tree.** Eight kinds: model,
   source, table, column, join, measure, row policy, limit. Every node is `{ Id; Kind; Children }`, so Core's
   generic tree witness addresses and rebuilds it, and the containment grammar is data (`model` holds sources,
   joins, measures and limits; `source` holds tables; `table` holds columns, row policies and limits; the rest
   are leaves). Every match over the union is exhaustive with no catch-all, and `FS0025` is an error, so a new
   kind stops the build at each arm that must decide it. *Reopen if* a kind needs children the grammar cannot
   express as a parent-to-child list.
2. **Identity is permanent.** A node's `Id` never changes; a rename is an `Amend` that keeps it; a retired id is
   never minted again (`ModelState.Retired`), so an id in any later record names one node. References between
   nodes — a join's tables and key columns, a measure's column — are by id, so a rename breaks none of them. A
   row policy's predicate is the exception: it is a `ColExpr` over the table's *model* column names, the names
   a pipeline reads, so a rename that strands it is reported (`DB-POLICY-COLUMN`) rather than silently
   followed. *Reopen if* predicates need to survive renames, which would mean an id-addressed expression form.
3. **The op vocabulary is add, amend, retire.** `Add` appends a node, with any subtree, under a parent;
   `Amend` replaces a payload with one of the same kind; `Retire` removes a subtree. The reducer refuses an
   unknown address (naming the ids that exist), a duplicate or retired id, a child the parent's kind may not
   hold (naming what it may), a kind change, and retiring the root. A retirement does **not** cascade: a join
   or measure left pointing at a retired node is reported by the rules (`DB-JOIN-DANGLING`,
   `DB-MEASURE-DANGLING`), so what a retirement strands is visible and reviewable. *Reopen if* an ordered
   insert is needed; `Add` appends only.
4. **No second query language.** Row policies are `ColExpr`, measures name an `AggFn`, and a pipeline is a
   `Transform list`, all from the compute packages, unchanged. What a step *reads* is computed here
   (`Reads.ofStep`, `Reads.ofExpr`) by closed matches over the algebra, because the compute package's own
   reads walk is private; the closed match means a verb the algebra gains stops this build until it is decided
   what it reads. *Reopen when* the compute package publishes a reads walk: this one is then replaced, not
   kept beside it.
5. **The model rules are a Core validator registry with named codes.** Containment (`TREE-ILLEGALCHILD`),
   then `DB-ROOT-NOT-MODEL`, `DB-CLASSIFICATION-UNDECLARED`, `DB-LIMIT-NONPOSITIVE`, `DB-NAME-DUPLICATE`
   (table names model-wide, column names per table), `DB-POLICY-COLUMN`, `DB-JOIN-DANGLING`,
   `DB-JOIN-KEY-FOREIGN`, `DB-JOIN-KEY-TYPE`, `DB-JOIN-NO-KEYS`, `DB-MEASURE-DANGLING` and `DB-MEASURE-TYPE`.
   A measure's type rule is the evaluator's own: `sum`, `mean`, `median` and `stddev` need an int, float or
   decimal column, and every other aggregate takes any. Every family is total over any tree, so a decoded or
   merged tree is checked as surely as one the reducer built.
6. **A pipeline is checked against the model, default-deny** (`PipelineCheck.check`). The pipeline's source
   and every operand must be a modelled table by name; each step's reads must be members of the column set
   `SchemaWalk` derives at that step, seeded from the model's schemas; a join must match a declared relation
   between the joined table and a table already in the pipeline, in either direction, on exactly the declared
   key pairs in model names. Refusals name the step, the column or table, and the members.
   - **An open walk is a refusal at the first read from it.** An open column set can confirm a member and
     never refute one, and an absence must be a fact here. A step that opens the walk (a `Pivot`) is not
     itself refused: its own reads were checked against a closed set, and a pipeline that reads nothing after
     it asks no question the walk cannot answer.
   - **An embedded table is refused** as a source or operand: the check is about what a source holds.
   - **A sort key bound at run time is refused until substituted**: a request never chooses an identifier the
     model has not vouched for. Substituted, it is checked like any other read.
   - **A key renamed by a `Project` before a join refuses the join.** Conservative by construction: matching
     through a rename would need column provenance the walk does not carry.
   *Reopen if* a later phase needs provenance through projections; that is a walk extension, not a relaxation.
7. **Seeding and drift work in physical names.** `Drift.seed` builds one source of tables and columns from a
   reported schema, named as the source names them, under one declared classification, with ids derived from
   source, table and column, so seeding twice mints the same ids. Relations, measures, policies and limits are
   authored, never inferred. `Drift.check` gives one verdict per table: `InStep`, `Drifted` with
   `Schema.diff`'s delta over physical names, `MissingAtSource`, or `Unmodelled`. An unmodelled table is
   reported and is not drift: a model need not name everything a source holds.
8. **The wire is canonical, versioned and strict.** A state is `{"$type":"datasetModel","version":1,"root",
   "retired"}`; nodes and ops are `$type`-tagged, keys sorted by Core's canonical render, so equal values
   render to equal bytes. A container always writes `children`, a leaf never does; an unknown field, a missing
   field, an unknown kind, column type or aggregate, a malformed predicate and any other version are each a
   named refusal (`DB-WIRE-*`). The conformance corpus in `wire-fixtures/` follows the manifest pattern: the
   manifest's counts are authoritative and self-enumerated, accept vectors re-encode to their own bytes, and
   reject vectors carry their code.
9. **The AI-tools surface is Core's `AiSurfaceWitness`.** Four read tools (`outline`, `tables`, `relations`,
   `defects`), the three op kinds, one fast-path pattern (retire by id), the reducer, and guidance that names
   alternatives. The policy denies an op whose payload breaks a rule that needs no model to decide (a
   non-positive limit, a join with no keys), puts every retirement up for approval, and allows the rest.
10. **Dependencies are released Core and compute packages from the public feed, and nothing else.**
    `Fuaran.Core.*` 0.36.0 and `Fuaran.Compute.DataFrame` 0.38.1, pinned in the project files;
    a fresh restore from nuget.org alone resolves the whole graph. A test reads every project file in the
    repository and goes red on any reference to a `Fuaran.UI.*`, `Fuaran.Program.*` or `ToolUp.*` package or
    project. *Reopen only* by a decision that names the coupling and why a seam cannot carry it.

11. **One version, one pack script.** `<Version>` lives in `Directory.Build.props` and nowhere else;
    `pack.ps1` packs `Fuaran.DB` into a local folder feed (by default the shared one three directories up)
    and refuses to rewrite a slot already holding that version unless told to (`-QuietRepack` by hand,
    `-Sweep` from a multi-package sweep). A folder feed keys on id and version, so a silent same-version
    repack swaps the contract under every consumer pinned to it.

## 2026-10-03 — D1: the repository

**Decided by the operator, 2026-10-03.** The domain gets a repository of its own, private for now, in the
organisation that holds the data vertical.

1. **Private, and authored to public standard from the first commit.** No private project, product or
   workspace name appears in any file or commit message. The licence is not yet chosen; choosing it, and any
   change of visibility, are separate and deliberate acts.
2. **The workspace baseline.** `main` from the first commit; F# 10 on .NET 10, the SDK pinned in
   `global.json`; Fantomas pinned as a local tool; `run.ps1` at the root as the one-command entry point and
   `verify.ps1` as the gate. Until the solution exists, `run.ps1` states that nothing was built or tested.
3. **The design decisions are not restated here yet.** The domain's proposed decisions (the dataset model as
   the artefact, no second query language, a pure provider, policy before lowering, the connection record,
   read-only first) are recorded here as each lands with the code that implements it.

## 2026-12-12 — D31: Live-container property-based differential fuzzing, `DateOfTimestamp` premise confirmation, and upstream `DataFrame` timestamp comparison pin (Phase 75)

`DifferentialFuzzTests.fs` adds a deterministic seeded pipeline generator and differential fuzzer comparing `DataFrame.evalPipeline` (`PlacementLaws.reference`), `ReferenceDialect`, `SqlServer.dialect`, and `PostgreSql.dialect` (both offline in-memory lowering checks and live SQL Server / PostgreSQL execution when `FUARAN_DB_SQLSERVER` / `FUARAN_DB_POSTGRESQL` are armed; clean Expecto `Pending` when unset locally).

1. **Seed budget and CI wiring.**
   - Local `./run.ps1` / `verify.ps1` runs `64` deterministic seeds (`baseSeed = 750_000`) offline in under one second; `FUARAN_DB_FUZZ_SEEDS` overrides the seed count and `FUARAN_DB_FUZZ_SEED` reproduces a single seed in isolation.
   - `.github/workflows/ci.yml` arms `FUARAN_DB_FUZZ_SEEDS: "128"` against the existing SQL Server 2022 (`FUARAN_DB_SQLSERVER`) and PostgreSQL 17 (`FUARAN_DB_POSTGRESQL`) service containers via `./verify.ps1`.
   - Verified before landing across `250` seeds on live SQL Server Express LocalDB `17.0.4025.3` (`SQL_Latin1_General_CP1_CI_AS`) and live PostgreSQL `17.12` (`en_US.utf8` / `COLLATE "C"`): all 5 differential fuzzing tests passed with 0 unexpected divergences.
2. **Stratified coverage and failure diagnostics.**
   - Four profiles (`RowLevelMultiJoin`, `SafeAggregateFloor`, `RegisteredTemplateFloor`, `BoundaryAndTemporal`) exercise multi-way `_right` / `_right_2` / `_right_3` / `_right_4` join name collisions, joined `RowPolicy` rewrites (`Inner` joins on policy-bearing tables), chained grouped operands (`cust_agg`, `ev_agg`), nullable columns and `NULL` keys / `IN` lists, boundary `DecimalType` values (`0.0000000001`, `-99999999.9999999999`, `12345.6789012345`), `GroupBy` with `MinGroupSize` (`1..3`) under D29 `AdHoc` and `RegisteredTemplate` modes, `Derive` expressions (ANF-hoisted `Sqrt`/`Abs`, `Case`, `Coalesce`, `Replace`, `Contains`, `Trim`), `DateType`, `TimestampType` (`Seconds`, `Milliseconds`, `Microseconds`), `DatePart`, `DateDiffDays`, admitted and excluded `Cast` shapes, `Sort` (deterministic superkeys + `NULLS LAST`), and `Limit` (including `0`-row limits and non-zero offsets).
   - Every failing seed runs fixpoint delta-minimization (`minimizePipeline`) and reports `FUARAN_DB_FUZZ_SEED`, minimal reproducible pipeline JSON (`DataFrameCodec.encodeTransform`), dialect SQL, bound parameter values, and expected vs actual tables.
3. **`DateOfTimestamp` premise confirmation (D27.8).**
   - Confirmed against pinned `Fuaran.Compute.DataFrame` `0.50.1` (`Exprs.fs`, `Lowering.fs`, `ProviderTests.fs`): `DateOfTimestamp` and `TruncDate` do not exist in the algebra, and `Cast(DateType, Timestamp _)` refuses with `TypeError "cannot cast to date"` and remains excluded at lowering. The suite fuzzes supported temporal/cast constructs and pins this exclusion boundary. *Closed 2026-12-14 (D42):* the cast and `DateTrunc` lower, and the fuzzer draws both.
4. **Findings uncovered and pinned by initial fuzzing.**
   - *Upstream `Fuaran.Compute.DataFrame` `0.50.1` ordinal timestamp comparison (seed `750163`, live SQL Server).* `compareCells` ordered `"…15Z"` after `"…15.123Z"`. *Closed 2026-12-14 (D42):* Compute `0.52.0` compares two timestamps as instants, and the generator again mixes a whole second with a fraction of it.
   - *Wide-range decimal `Mean` summation order (seed `750246`, live SQL Server).* Averaging boundary decimals spanning `1e8` to `1e-10` via `AVG(CAST(x AS float))` exhibits last-ULP IEEE-754 summation-order drift (`Pin.FloatSummationOrder`, D8/D11). Pinned in `DifferentialFuzzTests.fs`; exact decimal parity is asserted via `Sum`, `Min`, and `Max`, while general `Mean` fuzzing uses dyadic `FloatType` inputs.
