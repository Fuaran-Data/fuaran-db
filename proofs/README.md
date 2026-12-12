# The proof leg

The `Policy` kernel (`src/Fuaran.DB/Policy.fs`) is held to an F\* model, `PolicyNoninterference.fst`: the
`GrantLevel` diamond lattice and `Policy.level` precedence, `Policy.cost` limit tightening and order
invariance, group-size floor noninterference (D21) and D29 single-query differencing closure, `Keyed`-column
bijection invariance, `DataFrame.joinRightNames` suffix injectivity and collision avoidance, `SafeAggregate`
stage monotonicity, fail-closed `linOf` resolution, and schema-lineage totality across admitted pipelines.
What it proves, what is only tested, what is assumed, and what is policy is the claims ladder,
[`../proofs.json`](../proofs.json), one row per claim, held to this tree by the `Proofs.Ladder` test family.

## How the leg runs

`pwsh ./proofs/check.ps1` runs the proof leg directly. `proofs-kit.json` pins one release asset of the
Fuaran.Core proof kit on its **custard** leg by SHA-256 (`proofs-kit-0.47.1.tar`); `check.ps1` downloads it
into the gitignored `.kit/`, refuses any other bytes, unpacks it fresh, and installs the pinned prover
(F\* `v2026.10.11`, Z3 4.13.3, hash-pinned per operating system) under the gitignored `.fstar/v2026.10.11/`, then:

1. **Checks** `PolicyNoninterference.fst` from a cold cache under `--z3rlimit 40 --quake 3 --report_assumes error`,
   and measures each run against its declared budget in `modules.json`. `-Runs 3` repeats cold checks across
   three fresh runs; `-Strict` fails on an incomplete budget declaration.
2. **Extracts** the model in one Custard run (`--codegen FSharp --custard_split`), holding `oracle/` byte for
   byte to what the prover writes: `PolicyNoninterference.fs`, `FStarCustard.fs`, and `Custard.fsproj`, and
   nothing else. `oracle/` is never hand-edited and never formatted; a model edit without `-Extract` fails
   the leg. `oracle/Custard.fsproj` is built standalone and checked for independence: it references `FSharp.Core`
   alone and zero production source or packages, so the differential can never compare production with itself.
3. **Host differentials and ladder check**: `dotnet run --project tests/Fuaran.DB.Tests -- --filter Proofs.Oracle`
   (adversarial parity differential comparing the extracted model against `Policy`, `ModelProjection`, and
   `DataFrame` plus go-red mutant variants) and `--filter Proofs.Ladder` (holding `proofs.json` to
   `proofs/modules.json`, `PolicyNoninterference.fst`, the test host cases, and `DECISIONS.md` alongside go-red
   ladder mutations).

## Model scope and boundaries

- `PolicyNoninterference.fst` sets `--fuel 0 --ifuel 0` globally and raises fuel/ifuel locally per section or lemma.
- `GrantLevel` (`Policy.fs`) is proved to form an incomparable diamond lattice (`Aggregate` and `Keyed` are
  incomparable: `Keyed` admits `Use.Key` and D20 predicate tests refused by `Aggregate`, while `Aggregate` admits
  `Min`/`Max`/`Median` outputs refused by `Keyed`), while `Policy.level` uses precedence `RowLevel > Keyed > Aggregate > None`.
- Arithmetic and list operations in the model use F\* mathematical `nat`/`int` (`Prims.int` / `bigint` in the
  Custard extraction); the gap to .NET 32-bit `int` in `LimitSpec` / `CostLimits` and host expression evaluation
  is recorded explicitly in `proofs.json` (`assumed` rows).

## Budgets

`modules.json` declares the model's cold-run budget, seeded at `max(2 x slowest observed cold run, 20)` rounded
up to the next 10s. The leg prints each measured run beside its budget; an overshoot is a recorded cost finding,
never a red leg, while an implausibly fast (<1s) cached read on a module whose fastest is >=3s is refused.

## Changing the model

Edit `PolicyNoninterference.fst`, run `pwsh ./proofs/check.ps1 -Extract` to regenerate `oracle/`, update
`../proofs.json` for any added or renamed declarations/lemmas, run `pwsh ./proofs/check.ps1 -Runs 3 -Strict`,
and commit the model, `oracle/`, `modules.json`, and `proofs.json` together.
