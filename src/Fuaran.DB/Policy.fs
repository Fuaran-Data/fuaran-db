namespace Fuaran.DB

open Fuaran.Core
open Fuaran.Compute

// ============================================================================
//  Policy before lowering (Phase 1902). What a subject may read is decided on
//  the tree, before any statement exists, in two forms and no others:
//
//  REFUSAL — the pipeline is not lowered, and the refusal names the rule, the
//  subject attribute it read, and what would satisfy it.
//
//  REWRITING — the pipeline is changed before lowering, by steps a reader can
//  inspect: a row policy becomes a `Filter` the pipeline cannot remove, and a
//  grouping over an aggregate-only column gains a count and a `Filter` that
//  drops a group with too few contributors, never one with none (D21).
//
//  The subject is a VALUE the host supplies: a principal, its attributes and its
//  grants, as data. The domain never resolves an identity.
//
//  Default-deny, stated once: a subject with no grants lowers nothing, and a
//  column whose classification the subject holds no grant over is unreadable.
//  The verdict is `Admitted`, which only `Policy.admit` constructs; the provider
//  lowers nothing else (DECISIONS.md D5).
// ============================================================================

/// How far a grant over a classification reaches.
[<RequireQualifiedAccess>]
type GrantLevel =
    /// A column of the classification may be read only as the input of an aggregate, in groups no
    /// smaller than the model's floor; never row by row.
    | Aggregate
    /// A column of the classification may be read as `Aggregate` reads it, and may also key a grouping
    /// or a join, in the pipeline and in a grouped operand; its value never reaches the result, under
    /// any name or derivation, and neither does a row at its grain (DECISIONS.md D18). The answer of a
    /// `Min`, `Max` or `Median` over it is one of its values, so it is held as a key too.
    | Keyed
    /// A column of the classification may be read row by row.
    | RowLevel

/// One grant: a classification the model declares, and how far the subject may read it.
type Grant =
    {
        /// The classification granted.
        Classification: string
        /// How far it reaches.
        Level: GrantLevel
    }

/// The subject a pipeline is checked for — a value the host supplies, never one the domain
/// resolves. In a custodian topology the host builds it from a validated peer token, never from
/// the request.
type Subject =
    {
        /// Who the subject is, for the record.
        Principal: string
        /// The subject's attributes, which a row policy's `Param`s name.
        Attributes: Map<string, Cell>
        /// What the subject may read. No grants: nothing lowers.
        Grants: Grant list
    }

/// A model column, as a policy verdict names it.
type ColumnRef =
    {
        /// The table's model name.
        Table: string
        /// The column's model name.
        Column: string
        /// The column's classification.
        Classification: string
    }

/// Where a pipeline uses a column: at one of its steps, counted from 1, or in its result.
[<RequireQualifiedAccess>]
type PolicySite =
    | Step of int
    | Result

/// The cost limits a read is held to: the tightest the model and every table read declare.
type CostLimits =
    {
        /// The row ceiling.
        MaxRows: int
        /// The join cap; `None` when no limit declares one, and then no join is admitted.
        MaxJoins: int option
        /// The grouping-column cap; `None` when no limit declares one, and then no grouping key is admitted.
        MaxGroupKeys: int option
        /// The group floor; `None` when no limit declares one, and then no aggregate over an
        /// aggregate-only column is admitted.
        MinGroupSize: int option
        /// The statement timeout, in seconds.
        TimeoutSeconds: int
    }

/// How a pipeline is being admitted under the Two-Tier Disclosure Boundary (DECISIONS.md D29).
[<RequireQualifiedAccess>]
type AdmitMode =
    /// Tier 1: a registered `PipelineQuery` template validated against the `DatasetModel` at
    /// registration time and invoked only with typed parameter `Cell` values. Admits general
    /// `Aggregate`/`Keyed` pipelines subject to column grants, row policies, cost limits, group
    /// floor, and single-query differencing closure.
    | RegisteredTemplate
    /// Tier 2: an ad hoc pipeline supplied at runtime. Unrestricted for columns held at `RowLevel`;
    /// when any `Aggregate` or `Keyed` column is read, confined to the closed `SafeAggregate`
    /// normal form with zero pre-`GroupBy` `Derive` over classified columns.
    | AdHoc

/// Why a pipeline is not lowered for a subject — closed: each case is one rule.
[<RequireQualifiedAccess>]
type PolicyRefusal =
    /// The subject holds no grants; nothing lowers.
    | NoGrants of principal: string
    /// The pipeline asks for something the model does not hold.
    | Pipeline of PipelineRefusal
    /// A column is read whose classification the subject holds no grant over. `granted` names the
    /// classifications it does hold.
    | ColumnNotGranted of site: PolicySite * column: ColumnRef * granted: string list
    /// A column the subject may read only in aggregate is used row by row; `usage` names how.
    | AggregateOnly of site: PolicySite * column: ColumnRef * usage: string
    /// A column the subject may read only as a key or in aggregate is used otherwise; `usage` names how.
    | KeyOnly of site: PolicySite * column: ColumnRef * usage: string
    /// A result column carries the value of a column the subject may read only as a key or in
    /// aggregate, under whatever name and through whatever derivation.
    | KeyInResult of resultColumn: string * column: ColumnRef
    /// The result is still one row per value of a column the subject may read only as a key or in
    /// aggregate: a grouping or join keyed on it is not followed by a grouping that is not.
    | KeyGrain of column: ColumnRef
    /// A step references a column whose lineage the policy walk could not resolve; refused
    /// fail-closed rather than treated as unrestricted (DECISIONS.md D26).
    | UnresolvedColumnLineage of site: PolicySite * column: string
    /// An ad hoc pipeline reading `Aggregate` or `Keyed` columns is outside the closed
    /// `SafeAggregate` normal form (DECISIONS.md D29).
    | NonSafeAggregate of step: int * reason: string
    /// A `GroupBy` aggregates two or more distinct classified inputs under `MinGroupSize > 1`,
    /// exposing single-query two-aggregate differencing (DECISIONS.md D29).
    | DifferencingRisk of step: int * columns: string list * reason: string
    /// An aggregate over an aggregate-only column, and no limit declares a group floor.
    | FloorUndeclared of step: int * column: ColumnRef
    /// A row policy names a subject attribute the subject does not carry. `held` names those it does.
    | AttributeMissing of table: string * policy: string * attribute: string * held: string list
    /// A table with a row policy is brought in by a step the policy cannot be applied after.
    | PolicyUnwrappable of step: int * table: string * policy: string * reason: string
    /// No limit on the model or on any table read declares a row ceiling.
    | RowCeilingUndeclared of tables: string list
    /// No limit on the model or on any table read declares a statement timeout.
    | TimeoutUndeclared of tables: string list
    /// The pipeline does not end in a `Limit` (only steps that cannot add rows may follow it).
    | LimitMissing of ceiling: int
    /// The bounding `Limit`'s row count is bound at run time; the ceiling cannot be checked.
    | LimitUnbound of step: int * param: string
    /// The bounding `Limit` asks for more rows than the ceiling.
    | LimitAboveCeiling of step: int * requested: int * ceiling: int
    /// More joins than the cap; a cap of `None` admits none.
    | TooManyJoins of joins: int * cap: int option
    /// A grouping step names more keys than the cap; a cap of `None` admits none.
    | TooManyGroupKeys of step: int * keys: int * cap: int option

/// What the policy did to admit a pipeline — returned WITH the verdict, so a connection record can
/// carry it.
[<RequireQualifiedAccess>]
type PolicyRule =
    /// Every column the pipeline reads, with the grant level that admitted it.
    | ColumnsGranted of columns: (ColumnRef * GrantLevel) list
    /// A row policy, its subject attributes substituted, applied as the `Filter` at step `at` of the
    /// admitted pipeline (counted from 1): first, for the source; right after the join, for a joined table.
    | RowPolicyApplied of table: string * policy: string * at: int * predicate: ColExpr
    /// The grouping at written step `step` gained a count per aggregate-only column, and a `Filter`
    /// dropping a group in which some count is between 1 and one fewer than `floor` (DECISIONS.md D21).
    | GroupFloorApplied of step: int * floor: int * columns: ColumnRef list
    /// The cost limits the pipeline was held to, and what it used: the rows its bounding `Limit`
    /// asks for, its joins and its widest grouping.
    | CostAdmitted of rows: int * joins: int * groupKeys: int * limits: CostLimits

/// An admitted pipeline: the only value the provider lowers. Constructed by `Policy.admit` alone.
type Admitted =
    private
        { model: ModelNode
          source: DataSource
          written: Transform list
          pipeline: Transform list
          operands: Operand list
          applied: PolicyRule list
          limits: CostLimits
          principal: string }

    /// The model the pipeline was checked against.
    member a.Model = a.model
    /// The pipeline's source.
    member a.Source = a.source
    /// The pipeline as the request wrote it.
    member a.Written = a.written
    /// The pipeline to lower: the written one, rewritten by every rule that rewrites.
    member a.Pipeline = a.pipeline
    /// The grouped operands its joins bring in (DECISIONS.md D16), each rewritten as the pipeline is:
    /// its table's row policies first, before its grouping, and a grouping over an aggregate-only
    /// column floored. Only the operands the pipeline joins are kept.
    member a.Operands = a.operands
    /// Every rule applied, in the order applied.
    member a.Applied = a.applied
    /// The cost limits it was held to.
    member a.Limits = a.limits
    /// The statement timeout, in seconds, every statement lowered from it carries.
    member a.TimeoutSeconds = a.limits.TimeoutSeconds
    /// The principal it was admitted for.
    member a.Principal = a.principal

/// Policy before lowering: column grants (`validator:Fuaran.DB.Policy.ColumnGrants`), cost limits
/// (`validator:Fuaran.DB.Policy.CostLimits`), row policy (`domain:Fuaran.DB.Policy.RowRewrite`) and
/// minimum group size (`domain:Fuaran.DB.Policy.MinimumGroupSize`). Pure; evaluates nothing.
[<RequireQualifiedAccess>]
module Policy =

    // ---- the vocabulary a reader matches on ----

    /// The rule code of a refusal; stable, and what a host matches on.
    let code (r: PolicyRefusal) : string =
        match r with
        | PolicyRefusal.NoGrants _ -> "DB-GRANT-NONE"
        | PolicyRefusal.Pipeline _ -> "DB-PIPELINE"
        | PolicyRefusal.ColumnNotGranted _ -> "DB-GRANT-COLUMN"
        | PolicyRefusal.AggregateOnly _ -> "DB-GRANT-AGGREGATE-ONLY"
        | PolicyRefusal.KeyOnly _ -> "DB-GRANT-KEY-ONLY"
        | PolicyRefusal.KeyInResult _ -> "DB-GRANT-KEY-IN-RESULT"
        | PolicyRefusal.KeyGrain _ -> "DB-GRANT-KEY-GRAIN"
        | PolicyRefusal.UnresolvedColumnLineage _ -> "DB-GRANT-LINEAGE-UNRESOLVED"
        | PolicyRefusal.NonSafeAggregate _ -> "DB-POLICY-SAFE-AGGREGATE"
        | PolicyRefusal.DifferencingRisk _ -> "DB-POLICY-DIFFERENCING"
        | PolicyRefusal.FloorUndeclared _ -> "DB-GROUP-FLOOR-UNDECLARED"
        | PolicyRefusal.AttributeMissing _ -> "DB-ROW-POLICY-ATTRIBUTE"
        | PolicyRefusal.PolicyUnwrappable _ -> "DB-ROW-POLICY-UNWRAPPABLE"
        | PolicyRefusal.RowCeilingUndeclared _ -> "DB-COST-CEILING-UNDECLARED"
        | PolicyRefusal.TimeoutUndeclared _ -> "DB-COST-TIMEOUT-UNDECLARED"
        | PolicyRefusal.LimitMissing _ -> "DB-COST-LIMIT-MISSING"
        | PolicyRefusal.LimitUnbound _ -> "DB-COST-LIMIT-UNBOUND"
        | PolicyRefusal.LimitAboveCeiling _ -> "DB-COST-LIMIT-CEILING"
        | PolicyRefusal.TooManyJoins _ -> "DB-COST-JOINS"
        | PolicyRefusal.TooManyGroupKeys _ -> "DB-COST-GROUP-KEYS"

    /// Every refusal code, in declaration order.
    let codes =
        [ "DB-GRANT-NONE"
          "DB-PIPELINE"
          "DB-GRANT-COLUMN"
          "DB-GRANT-AGGREGATE-ONLY"
          "DB-GRANT-KEY-ONLY"
          "DB-GRANT-KEY-IN-RESULT"
          "DB-GRANT-KEY-GRAIN"
          "DB-GRANT-LINEAGE-UNRESOLVED"
          "DB-POLICY-SAFE-AGGREGATE"
          "DB-POLICY-DIFFERENCING"
          "DB-GROUP-FLOOR-UNDECLARED"
          "DB-ROW-POLICY-ATTRIBUTE"
          "DB-ROW-POLICY-UNWRAPPABLE"
          "DB-COST-CEILING-UNDECLARED"
          "DB-COST-TIMEOUT-UNDECLARED"
          "DB-COST-LIMIT-MISSING"
          "DB-COST-LIMIT-UNBOUND"
          "DB-COST-LIMIT-CEILING"
          "DB-COST-JOINS"
          "DB-COST-GROUP-KEYS" ]

    /// The kind of an applied rule: what a sample must reach. A row policy is told apart by where
    /// it is applied, because the two places are two rewrites.
    let ruleTag (r: PolicyRule) : string =
        match r with
        | PolicyRule.ColumnsGranted _ -> "columns granted"
        | PolicyRule.RowPolicyApplied _ -> "row policy"
        | PolicyRule.GroupFloorApplied _ -> "group floor"
        | PolicyRule.CostAdmitted _ -> "cost admitted"

    /// Every applied-rule kind.
    let ruleTags = [ "columns granted"; "row policy"; "group floor"; "cost admitted" ]

    /// A grant level's wire tag, which every codec that carries a level writes.
    let levelTag (l: GrantLevel) : string =
        match l with
        | GrantLevel.Aggregate -> "aggregate"
        | GrantLevel.Keyed -> "keyed"
        | GrantLevel.RowLevel -> "row"

    /// Every level's wire tag, narrowest first.
    let levelTags = [ "aggregate"; "keyed"; "row" ]

    /// The level a wire tag names, or `None` for a tag this version does not know.
    let tryLevel (tag: string) : GrantLevel option =
        [ GrantLevel.Aggregate; GrantLevel.Keyed; GrantLevel.RowLevel ]
        |> List.tryFind (fun l -> levelTag l = tag)

    let private site (s: PolicySite) =
        match s with
        | PolicySite.Step n -> sprintf "step %d" n
        | PolicySite.Result -> "the result"

    let private col (c: ColumnRef) =
        sprintf "column '%s.%s' (classified '%s')" c.Table c.Column c.Classification

    let private listed (xs: string list) =
        if List.isEmpty xs then "none" else String.concat ", " xs

    let private cap (c: int option) =
        match c with
        | Some n -> sprintf "the cap is %d" n
        | None -> "no limit declares a cap, so none is admitted"

    /// The subject attribute a refusal read: the grants, a named attribute, or nothing of the
    /// subject's at all (a model declaration decided it).
    let attributeRead (r: PolicyRefusal) : string =
        match r with
        | PolicyRefusal.NoGrants _
        | PolicyRefusal.ColumnNotGranted _
        | PolicyRefusal.AggregateOnly _
        | PolicyRefusal.KeyOnly _
        | PolicyRefusal.KeyInResult _
        | PolicyRefusal.KeyGrain _
        | PolicyRefusal.NonSafeAggregate _
        | PolicyRefusal.DifferencingRisk _
        | PolicyRefusal.FloorUndeclared _ -> "the subject's grants"
        | PolicyRefusal.AttributeMissing(_, _, a, _) -> sprintf "the subject attribute '%s'" a
        | PolicyRefusal.Pipeline _
        | PolicyRefusal.UnresolvedColumnLineage _
        | PolicyRefusal.PolicyUnwrappable _
        | PolicyRefusal.RowCeilingUndeclared _
        | PolicyRefusal.TimeoutUndeclared _
        | PolicyRefusal.LimitMissing _
        | PolicyRefusal.LimitUnbound _
        | PolicyRefusal.LimitAboveCeiling _
        | PolicyRefusal.TooManyJoins _
        | PolicyRefusal.TooManyGroupKeys _ -> "no subject attribute: the model's declarations decide it"

    /// What would satisfy the rule.
    let remedy (r: PolicyRefusal) : string =
        match r with
        | PolicyRefusal.NoGrants _ -> "a grant over at least the classifications the pipeline reads"
        | PolicyRefusal.Pipeline _ -> "a pipeline over the tables, columns and relations the model declares"
        | PolicyRefusal.ColumnNotGranted(_, c, _) ->
            sprintf "a grant over '%s', or a pipeline that does not read the column" c.Classification
        | PolicyRefusal.AggregateOnly(_, c, _) ->
            sprintf "a row-level grant over '%s', or reading the column only as an aggregate's input" c.Classification
        | PolicyRefusal.KeyOnly(_, c, _) ->
            sprintf
                "a row-level grant over '%s', or using the column only as a grouping key, a join key or an aggregate's input"
                c.Classification
        | PolicyRefusal.KeyInResult(_, c) ->
            sprintf
                "a result without the column's value: project it away, or fold it into a count, before the result (or a row-level grant over '%s')"
                c.Classification
        | PolicyRefusal.KeyGrain c ->
            sprintf
                "a grouping not keyed on the column after the last grouping or join keyed on it (or a row-level grant over '%s')"
                c.Classification
        | PolicyRefusal.UnresolvedColumnLineage(_, name) ->
            sprintf "a pipeline whose steps name only columns with resolved lineage (not '%s')" name
        | PolicyRefusal.NonSafeAggregate _ ->
            "a Tier 1 registered PipelineQuery template, or an ad hoc pipeline in SafeAggregate normal form (Filter -> Join -> GroupBy -> Filter -> Project -> Sort -> Limit) with zero pre-GroupBy Derive over Aggregate or Keyed columns"
        | PolicyRefusal.DifferencingRisk _ ->
            "aggregating a single common classified input column per GroupBy when MinGroupSize > 1, or a limit with MinGroupSize = 1"
        | PolicyRefusal.FloorUndeclared _ -> "a limit declaring minGroupSize, or a row-level grant"
        | PolicyRefusal.AttributeMissing(_, _, a, _) -> sprintf "a subject carrying the attribute '%s'" a
        | PolicyRefusal.PolicyUnwrappable _ ->
            "an inner join to the table, along a declared relation, or a pipeline that does not bring it in"
        | PolicyRefusal.RowCeilingUndeclared _ -> "a limit on the model or on a table read"
        | PolicyRefusal.TimeoutUndeclared _ -> "a limit declaring timeoutSeconds on the model or on a table read"
        | PolicyRefusal.LimitMissing c ->
            sprintf "a final Limit of at most %d rows, followed only by steps that cannot add rows" c
        | PolicyRefusal.LimitUnbound(_, p) -> sprintf "the Limit's count substituted for param '%s' first" p
        | PolicyRefusal.LimitAboveCeiling(_, _, c) -> sprintf "a Limit of at most %d rows" c
        | PolicyRefusal.TooManyJoins _ -> "fewer joins, or a limit declaring a higher maxJoins"
        | PolicyRefusal.TooManyGroupKeys _ -> "fewer grouping columns, or a limit declaring a higher maxGroupKeys"

    /// What the rule found, as a sentence.
    let private finding (r: PolicyRefusal) : string =
        match r with
        | PolicyRefusal.NoGrants p -> sprintf "subject '%s' holds no grants, and a subject with none reads nothing" p
        | PolicyRefusal.Pipeline p -> PipelineCheck.describe p
        | PolicyRefusal.ColumnNotGranted(s, c, granted) ->
            sprintf "%s reads %s; the subject is granted: %s" (site s) (col c) (listed granted)
        | PolicyRefusal.AggregateOnly(s, c, usage) ->
            sprintf "%s uses %s as %s; the subject may read it only in aggregate" (site s) (col c) usage
        | PolicyRefusal.KeyOnly(s, c, usage) ->
            sprintf "%s uses %s as %s; the subject may read it only as a key or in aggregate" (site s) (col c) usage
        | PolicyRefusal.KeyInResult(name, c) ->
            sprintf
                "result column '%s' carries the value of %s; the subject may read it only as a key or in aggregate"
                name
                (col c)
        | PolicyRefusal.KeyGrain c ->
            sprintf
                "the result is still one row per value of %s: a grouping or join keyed on it is not followed by a grouping that is not"
                (col c)
        | PolicyRefusal.UnresolvedColumnLineage(s, name) ->
            sprintf "%s reads column '%s', whose lineage could not be resolved" (site s) name
        | PolicyRefusal.NonSafeAggregate(s, why) -> sprintf "step %d violates SafeAggregate normal form: %s" s why
        | PolicyRefusal.DifferencingRisk(s, cols, why) ->
            sprintf "step %d risks single-query differencing over (%s): %s" s (listed cols) why
        | PolicyRefusal.FloorUndeclared(s, c) ->
            sprintf "step %d aggregates %s, readable only in aggregate, and no limit declares a group floor" s (col c)
        | PolicyRefusal.AttributeMissing(t, p, a, held) ->
            sprintf
                "row policy '%s' on table '%s' reads subject attribute '%s'; the subject carries: %s"
                p
                t
                a
                (listed held)
        | PolicyRefusal.PolicyUnwrappable(s, t, p, why) ->
            sprintf "step %d brings in table '%s', whose row policy '%s' cannot be applied there: %s" s t p why
        | PolicyRefusal.RowCeilingUndeclared ts ->
            sprintf "no limit on the model or on the tables read (%s) declares a row ceiling" (listed ts)
        | PolicyRefusal.TimeoutUndeclared ts ->
            sprintf "no limit on the model or on the tables read (%s) declares a statement timeout" (listed ts)
        | PolicyRefusal.LimitMissing c ->
            sprintf "the pipeline's rows are not bounded by a final Limit; the ceiling is %d" c
        | PolicyRefusal.LimitUnbound(s, p) -> sprintf "step %d limits rows by param '%s', bound at run time" s p
        | PolicyRefusal.LimitAboveCeiling(s, n, c) -> sprintf "step %d asks for %d rows; the ceiling is %d" s n c
        | PolicyRefusal.TooManyJoins(n, c) -> sprintf "the pipeline makes %d join(s); %s" n (cap c)
        | PolicyRefusal.TooManyGroupKeys(s, n, c) -> sprintf "step %d groups by %d column(s); %s" s n (cap c)

    /// A refusal as one sentence: the rule, what it found, the subject attribute it read, and what
    /// would satisfy it.
    let describe (r: PolicyRefusal) : string =
        sprintf "%s: %s (read %s); satisfied by %s" (code r) (finding r) (attributeRead r) (remedy r)

    // ---- column lineage: which model columns a name at a step carries ----

    /// The model columns a name carries: as row values (`Raw`), and folded into an aggregate (`Agg`).
    /// `Picked` is the part of `Agg` folded into an aggregate whose answer is one of the group's values
    /// (`Min`, `Max`, `Median`): under a keyed grant that answer is a key (D18), under any other it
    /// is an aggregate. `Tested` is the model columns whose presence, and nothing else of them, the
    /// value answers (D20): under a keyed grant that answer is not the key, under any other it is the
    /// column's row value, as it was. `Exact` is the model column a name carries unchanged, through
    /// renames, grouping keys and joins and never through a derivation: the only kind of name whose
    /// presence a presence test answers.
    type private Lin =
        { Raw: Set<ColumnRef>
          Agg: Set<ColumnRef>
          Picked: Set<ColumnRef>
          Tested: Set<ColumnRef>
          Exact: ColumnRef option }

    let private noLin =
        { Raw = Set.empty
          Agg = Set.empty
          Picked = Set.empty
          Tested = Set.empty
          Exact = None }

    let private rawLin (c: ColumnRef) = { noLin with Raw = Set.singleton c }

    let private join (a: Lin) (b: Lin) =
        { Raw = a.Raw + b.Raw
          Agg = a.Agg + b.Agg
          Picked = a.Picked + b.Picked
          Tested = a.Tested + b.Tested
          Exact = if a.Exact = b.Exact then a.Exact else None }

    /// What a name carries that a keyed grant holds as a key's value: its row values and its picks.
    let private asKey (l: Lin) = l.Raw + l.Picked

    /// The names flowing at a step, each with its lineage. `Rest` is the lineage of names a walk
    /// cannot list (after a pivot). `Keys` is the model columns the rows are grouped or joined on
    /// since the last grouping that is not keyed on them: the grain a keyed grant keeps out of the
    /// result (D18).
    type private Flow =
        { Cols: (string * Lin) list
          Rest: Lin option
          Keys: Set<ColumnRef> }

    let private noFlow =
        { Cols = []
          Rest = None
          Keys = Set.empty }

    let private collectResults (f: 'a -> Result<'b, 'e>) (xs: 'a list) : Result<'b list, 'e> =
        xs
        |> List.fold (fun acc x -> acc |> Result.bind (fun ys -> f x |> Result.map (fun y -> ys @ [ y ]))) (Ok [])

    let private linOf (at: PolicySite) (flow: Flow) (name: string) : Result<Lin, PolicyRefusal> =
        match flow.Cols |> List.tryFind (fun (n, _) -> n = name) with
        | Some(_, l) -> Ok l
        | None ->
            match flow.Rest with
            | Some l -> Ok l
            | None -> Error(PolicyRefusal.UnresolvedColumnLineage(at, name))

    let private linOfAll (at: PolicySite) (flow: Flow) (names: string list) : Result<Lin, PolicyRefusal> =
        collectResults (linOf at flow) names |> Result.map (List.fold join noLin)

    let private everything (flow: Flow) : Lin list =
        (flow.Cols |> List.map snd) @ Option.toList flow.Rest

    let private upsert (name: string) (lin: Lin) (cols: (string * Lin) list) =
        if cols |> List.exists (fun (n, _) -> n = name) then
            cols |> List.map (fun (n, l) -> if n = name then n, lin else n, l)
        else
            cols @ [ name, lin ]

    /// The lineage of the columns a projection withholds from `table`: one column no grant can name,
    /// classified `mark`, which the projection's own grants never hold (Phase 1907).
    let private withheldLin (mark: string) (table: string) : Lin =
        rawLin
            { Table = table
              Column = ""
              Classification = mark }

    /// A table's columns as a read of it starts. Under a projection (`mark`), the table may hold columns
    /// the projection withholds, so a read of it carries them as the walk's `Rest`: a use of every
    /// column of the rows meets them, and a projection to named columns drops them.
    let private tableFlow (mark: string option) (node: ModelNode) (spec: TableSpec) : Flow =
        { Cols =
            Model.columns node
            |> List.map (fun (_, c) ->
                let col =
                    { Table = spec.Name
                      Column = c.Name
                      Classification = c.Classification }

                c.Name, { rawLin col with Exact = Some col })
          Rest = mark |> Option.map (fun m -> withheldLin m spec.Name)
          Keys = Set.empty }

    let private operandFlow
        (mark: string option)
        (model: ModelNode)
        (ops: Map<string, Flow>)
        (source: DataSource)
        : Flow =
        match source with
        | Ref name ->
            // A grouped operand flows out as its own pipeline left it (DECISIONS.md D16).
            match Map.tryFind name ops, Model.tryTable name model with
            | Some flow, _ -> flow
            | None, Some(node, spec) -> tableFlow mark node spec
            | None, None -> noFlow
        | Embedded _ -> noFlow

    let private joinRest (a: Lin option) (b: Lin option) : Lin option =
        match a, b with
        | Some x, Some y -> Some(join x y)
        | Some _, None -> a
        | None, _ -> b

    // ---- a presence test: whether a row has a key, never which (D20) ----

    /// The name a presence test asks about, when `e` is one: a null test of the name, or a comparison
    /// (`Eq` or `Ne`) of the name, or of its `Coalesce` with the empty text, against the empty text,
    /// either way round. Its negation is `Not` of one, which the walk below reaches. The set is closed:
    /// a comparison with any other literal, a parameter or a column, a pattern, an ordering, a length
    /// and a membership are not presence tests, and read the name as any expression does.
    let private presenceOf (e: ColExpr) : string option =
        let empty (x: ColExpr) =
            match x with
            | Lit(Str "") -> true
            | _ -> false

        let asked (x: ColExpr) =
            match x with
            | Col n
            | Coalesce [ Col n; Lit(Str "") ] -> Some n
            | _ -> None

        match e with
        | IsNull(Col n) -> Some n
        | Binary((Eq | Ne), a, b) when empty b -> asked a
        | Binary((Eq | Ne), a, b) when empty a -> asked b
        | _ -> None

    /// The lineage of each read of an expression, left to right as `Reads.ofExpr` lists them, except
    /// that inside a condition (`tests`: a filter's predicate, a `Case`'s conditions) a presence test of
    /// a name carrying one model column unchanged is one read answering that column's presence only.
    /// A name a derivation produced is not tested this way, even one whose lineage is a key: its
    /// nulls are the derivation's, and may say anything about the key it read.
    let rec private exprLins
        (at: PolicySite)
        (flow: Flow)
        (tests: bool)
        (e: ColExpr)
        : Result<Lin list, PolicyRefusal> =
        let within = exprLins at flow tests

        let tested =
            if tests then
                match presenceOf e with
                | Some n ->
                    linOf at flow n
                    |> Result.map (fun l ->
                        l.Exact |> Option.map (fun c -> [ { noLin with Tested = Set.singleton c } ]))
                | None -> Ok None
            else
                Ok None

        tested
        |> Result.bind (function
            | Some ls -> Ok ls
            | None ->
                match e with
                | Col c -> linOf at flow c |> Result.map List.singleton
                | Lit _
                | Param _
                | Now _
                | Arg _ -> Ok []
                | Binary(_, a, b)
                | Quotient(a, b, _) -> collectResults within [ a; b ] |> Result.map List.concat
                | Not x
                | IsNull x
                | Cast(_, x)
                | Convert(x, _)
                | Rounded(x, _)
                | InParam(x, _)
                | Interpolate(x, _, _, _)
                | InterpolateParam(x, _, _, _)
                | InterpolateBound(x, _, _, _, _) -> within x
                | Coalesce xs
                | ApplyFn(_, xs)
                | Call(_, xs) -> collectResults within xs |> Result.map List.concat
                | Case(cases, els) ->
                    collectResults
                        (fun (w, t) ->
                            exprLins at flow true w
                            |> Result.bind (fun ws -> within t |> Result.map (fun ts -> ws @ ts)))
                        cases
                    |> Result.bind (fun cs -> within els |> Result.map (fun es -> List.concat cs @ es))
                | InList(x, items) -> collectResults within (x :: items) |> Result.map List.concat)

    /// A step whose every statistic is computed from every column it reads (a fit, a clustering, a
    /// resampling): the lineage of everything it read, its grouping keys, each with its own, the grain they
    /// set, and its statistics' names, each carrying what it read.
    let private computed (at: PolicySite) (flow: Flow) (step: Transform) (groupBy: string list) =
        linOfAll at flow (Reads.ofStep step |> Result.defaultValue [])
        |> Result.bind (fun read ->
            collectResults (fun k -> linOf at flow k |> Result.map (fun l -> k, l)) groupBy
            |> Result.map (fun keys ->
                let stats (names: string list) = names |> List.map (fun n -> n, read)
                read, keys, keys |> List.map (snd >> asKey) |> Set.unionMany, stats))

    /// The lineage flowing out of one step.
    let private advance
        (at: PolicySite)
        (mark: string option)
        (model: ModelNode)
        (ops: Map<string, Flow>)
        (flow: Flow)
        (step: Transform)
        : Result<Flow, PolicyRefusal> =
        match step with
        | Filter _
        | Sort _
        | Limit _
        | Distinct
        | Intersect _
        | Except _ -> Ok flow
        | Union source ->
            let other = operandFlow mark model ops source

            collectResults (fun (n, l) -> linOf at other n |> Result.map (fun r -> n, join l r)) flow.Cols
            |> Result.map (fun cols ->
                { flow with
                    Cols = cols
                    Keys = flow.Keys + other.Keys })
        | Project pairs ->
            collectResults (fun (src, out) -> linOf at flow src |> Result.map (fun l -> out, l)) pairs
            |> Result.map (fun cols -> { flow with Cols = cols; Rest = None })
        | Derive(name, e) ->
            exprLins at flow false e
            |> Result.map (fun ls ->
                { flow with
                    Cols = upsert name (ls |> List.fold join noLin) flow.Cols })
        | GroupBy(keys, aggs) ->
            collectResults (fun k -> linOf at flow k |> Result.map (fun l -> k, l)) keys
            |> Result.bind (fun keyCols ->
                let groupKeys = keyCols |> List.map (snd >> asKey) |> Set.unionMany

                collectResults
                    (fun (a: Agg) ->
                        linOf at flow a.Of
                        |> Result.map (fun l ->
                            let picked =
                                match a.Fn with
                                | Min
                                | Max
                                | Median -> asKey l
                                | Sum
                                | Mean -> Set.intersect (asKey l) groupKeys
                                | Count
                                | StdDev
                                | CountDistinct
                                | First
                                | Last -> Set.empty

                            // A presence folded into an aggregate is an aggregate's input like any row value.
                            a.Name,
                            { noLin with
                                Agg = l.Raw + l.Agg + l.Tested
                                Picked = picked }))
                    aggs
                |> Result.map (fun aggCols ->
                    { Cols = keyCols @ aggCols
                      Rest = None
                      // A grouping sets the grain: the rows are now one per value of its keys.
                      Keys = groupKeys }))
        | Join(source, on, how) ->
            let other = operandFlow mark model ops source

            collectResults (fst >> linOf at flow) on
            |> Result.bind (fun leftKeyLins ->
                collectResults (snd >> linOf at other) on
                |> Result.map (fun rightKeyLins ->
                    let keyed = (leftKeyLins @ rightKeyLins) |> List.map asKey |> Set.unionMany

                    match how with
                    | Semi
                    | Anti -> { flow with Keys = flow.Keys + keyed }
                    | Inner
                    | Left
                    | Right
                    | Outer ->
                        let leftNames = flow.Cols |> List.map fst
                        let rightNames = DataFrame.joinRightNames leftNames (other.Cols |> List.map fst)

                        // Under a projection the withheld columns take part in the evaluator's renaming too,
                        // so a right column's name may, over the full table, name a withheld column instead:
                        // any name when the left rows carry withheld columns, and any suffixed (`_right`,
                        // `_right_2`, ...) name when the right table does. Such a name carries the withheld
                        // lineage, so reading it is refused.
                        let taint (orig: string) (named: string) (l: Lin) =
                            match mark with
                            | None -> l
                            | Some _ ->
                                let suffixed = named <> orig || named.EndsWith "_right"

                                [ flow.Rest; (if suffixed then other.Rest else None) ]
                                |> List.choose id
                                |> List.fold join l

                        { Cols =
                            flow.Cols
                            @ (List.zip rightNames other.Cols
                               |> List.map (fun (named, (orig, l)) -> named, taint orig named l))
                          Rest = joinRest flow.Rest other.Rest
                          Keys = flow.Keys + other.Keys + keyed }))
        | Window spec ->
            linOfAll at flow (spec.PartitionBy @ (spec.OrderBy |> List.map fst) @ [ spec.Of ])
            |> Result.map (fun l ->
                { flow with
                    Cols = upsert spec.As l flow.Cols })
        | Pivot spec ->
            collectResults (fun k -> linOf at flow k |> Result.map (fun l -> k, l)) spec.Index
            |> Result.bind (fun keyCols ->
                linOfAll at flow [ spec.On; spec.Values ]
                |> Result.map (fun rest ->
                    { Cols = keyCols
                      Rest = Some rest
                      Keys = keyCols |> List.map (snd >> asKey) |> Set.unionMany }))
        | Unpivot(idVars, valueVars) ->
            collectResults (fun k -> linOf at flow k |> Result.map (fun l -> k, l)) idVars
            |> Result.bind (fun idCols ->
                linOfAll at flow valueVars
                |> Result.map (fun vals ->
                    { flow with
                        Cols = idCols @ [ "variable", noLin; "value", vals ]
                        Rest = None }))
        // A definition changes no frame.
        | Define _ -> Ok flow
        // A fit's every statistic is computed from every column it reads, and a categorical term's
        // `term` names carry its levels, which are row values: each output column carries the lineage of
        // everything the fit read. Its tables are closed, so the column names are the evaluator's own.
        | Fit spec ->
            computed at flow step spec.GroupBy
            |> Result.map (fun (read, keys, grain, stats) ->
                match spec.Output with
                | FitOutput.Coefficients ->
                    { Cols = keys @ stats [ "term"; "estimate"; "std_error"; "t" ] @ [ "unit", noLin ]
                      Rest = None
                      Keys = grain }
                | FitOutput.Summary ->
                    let theta =
                        match spec.Family with
                        | FitFamily.NegativeBinomial _ -> [ "theta"; "theta_std_error"; "alternations" ]
                        | _ -> []

                    { Cols =
                        keys
                        @ stats (
                            [ "n"
                              "df"
                              "sigma"
                              "r2"
                              "rank"
                              "deviance"
                              "null_deviance"
                              "dispersion"
                              "iterations"
                              "converged" ]
                            @ theta
                        )
                      Rest = None
                      Keys = grain }
                | FitOutput.Fitted ->
                    { flow with
                        Cols = upsert "fitted" read flow.Cols }
                | FitOutput.Residuals ->
                    { flow with
                        Cols = upsert "residual" read flow.Cols })
        // A prediction appends columns computed from the row's keys and terms AND from every column of
        // the model's source it reads.
        | Predict spec ->
            let other =
                match spec.Model with
                | PredictModel.Training source
                | PredictModel.Coefficients source -> operandFlow mark model ops source

            linOfAll at flow (Reads.ofStep step |> Result.defaultValue [])
            |> Result.bind (fun leftRead ->
                linOfAll at other (Reads.ofPredictModel spec)
                |> Result.map (fun rightRead ->
                    let read = join leftRead rightRead

                    let appended =
                        match spec.Model with
                        | PredictModel.Coefficients _ -> [ "predicted" ]
                        | PredictModel.Training _ ->
                            [ "predicted"; "se_fit"; "se_pred" ]
                            @ (if Option.isSome spec.Interval then
                                   [ "lower"; "upper" ]
                               else
                                   [])

                    { flow with
                        Cols = appended |> List.fold (fun cols n -> upsert n read cols) flow.Cols }))
        // A clustering and a resampling are read as a fit is (DECISIONS.md D23): every value either
        // states is computed from every column it reads, so each carries the lineage of all of them. The
        // assignments are the input rows with `cluster` appended; every other table is one row per group
        // (and cluster, or replicate, or aggregate), keyed on the grouping's keys. A table's fixed names
        // are the evaluator's own; the replicate's number and the aggregate's name are the spec's, and
        // carry nothing.
        | KMeans spec ->
            computed at flow step spec.GroupBy
            |> Result.map (fun (read, keys, grain, stats) ->
                match spec.Output with
                | KMeansOutput.Assignments ->
                    { flow with
                        Cols = upsert "cluster" read flow.Cols }
                | KMeansOutput.Centres ->
                    { Cols =
                        keys
                        @ stats ("cluster" :: (spec.Features |> List.map fst) @ [ "size"; "withinSS" ])
                      Rest = None
                      Keys = grain }
                | KMeansOutput.Summary ->
                    { Cols =
                        keys
                        @ stats (
                            [ "k"; "restarts"; "iterations"; "withinSS"; "converged"; "seed" ]
                            @ (if spec.Silhouette then [ "silhouette" ] else [])
                        )
                      Rest = None
                      Keys = grain })
        | Bootstrap spec ->
            computed at flow step spec.GroupBy
            |> Result.map (fun (_, keys, grain, stats) ->
                match spec.Output with
                | BootstrapOutput.Replicates ->
                    { Cols = keys @ [ "replicate", noLin ] @ stats (spec.Aggregates |> List.map _.Name)
                      Rest = None
                      Keys = grain }
                | BootstrapOutput.Summary ->
                    { Cols =
                        keys
                        @ [ "aggregate", noLin ]
                        @ stats (
                            [ "estimate"; "std_error" ]
                            @ (if Option.isSome spec.Level then
                                   [ "lower"; "upper" ]
                               else
                                   [])
                        )
                      Rest = None
                      Keys = grain })

    // ---- how a step uses what it reads ----

    /// How a read is used: carried into another column, folded into an aggregate, keying a grouping
    /// or a join, returned as a named result column, or used row by row (named, for the refusal).
    type private Use =
        | Carry
        | AggInput
        | Key of string
        | Returned of string
        | Expose of string

    let private exposeAll
        (at: PolicySite)
        (flow: Flow)
        (tests: bool)
        (usage: string)
        (e: ColExpr)
        : Result<(Lin * Use) list, PolicyRefusal> =
        exprLins at flow tests e |> Result.map (List.map (fun l -> l, Expose usage))

    /// How a `Derive` expression uses the columns it reads (DECISIONS.md D26). Conditional,
    /// predicate, comparison, membership, string-slicing/inspection, clamp, interpolation, modulo
    /// and fallback-coalescing expressions expose their inputs row by row so `Derive` + `GroupBy`
    /// cannot extract single rows or individual bits/characters of `Aggregate` or `Keyed` columns.
    /// Inside a `Case` condition, D20 presence tests still produce `Tested` (admitted under `Keyed`,
    /// refused under `Aggregate`). A single-branch null-guarded copy `Case([ w, t ], Lit Null)`
    /// leaves non-matching rows null so the group floor's `Count` enforces `MinGroupSize` on
    /// contributing rows; any `Case` with a non-null fallback or multiple branches exposes its
    /// branch inputs.
    let rec private deriveUses (at: PolicySite) (flow: Flow) (e: ColExpr) : Result<(Lin * Use) list, PolicyRefusal> =
        let expose usage x = exposeAll at flow false usage x

        match e with
        | Col c -> linOf at flow c |> Result.map (fun l -> [ l, Carry ])
        | Lit _
        | Param _
        | Now _
        | Arg _ -> Ok []
        | Binary(op, a, b) ->
            match op with
            | Add
            | Sub
            | Mul
            | Div -> collectResults (deriveUses at flow) [ a; b ] |> Result.map List.concat
            | Mod ->
                collectResults (expose "a modulo expression in a derivation") [ a; b ]
                |> Result.map List.concat
            | Eq
            | Ne
            | Lt
            | Le
            | Gt
            | Ge ->
                collectResults (expose "a comparison in a derivation") [ a; b ]
                |> Result.map List.concat
            | And
            | Or ->
                collectResults (expose "a predicate in a derivation") [ a; b ]
                |> Result.map List.concat
            | Contains
            | StartsWith
            | EndsWith ->
                collectResults (expose "a string predicate in a derivation") [ a; b ]
                |> Result.map List.concat
        | Not x -> expose "a predicate in a derivation" x
        | IsNull x -> expose "a predicate in a derivation" x
        | InList(x, items) ->
            collectResults (expose "a membership test in a derivation") (x :: items)
            |> Result.map List.concat
        | InParam(x, _) -> expose "a membership test in a derivation" x
        | Cast(_, x)
        | Convert(x, _)
        | Rounded(x, _) -> deriveUses at flow x
        | Quotient(a, b, _) -> collectResults (deriveUses at flow) [ a; b ] |> Result.map List.concat
        | Coalesce xs ->
            collectResults (expose "a conditional expression in a derivation") xs
            |> Result.map List.concat
        | Case(cases, els) ->
            let conds =
                collectResults (fun (w, _) -> exposeAll at flow true "a conditional expression in a derivation" w) cases
                |> Result.map List.concat

            let branches =
                match cases, els with
                | [ (_, t) ], Lit Null -> deriveUses at flow t
                | _ ->
                    collectResults
                        (expose "a conditional expression in a derivation")
                        ((cases |> List.map snd) @ [ els ])
                    |> Result.map List.concat

            conds |> Result.bind (fun cs -> branches |> Result.map (fun bs -> cs @ bs))
        | ApplyFn(fn, xs) ->
            match fn with
            | Substr
            | IndexOf
            | Length
            | Replace ->
                collectResults (expose "a string operation in a derivation") xs
                |> Result.map List.concat
            | Least
            | Greatest ->
                collectResults (expose "a comparison in a derivation") xs
                |> Result.map List.concat
            | Abs
            | Round
            | Floor
            | Ceil
            | Lower
            | Upper
            | DatePart
            | Concat
            | Trim
            | DateDiffDays
            | Sqrt
            | Pow
            | Exp
            | Ln
            | Log10 -> collectResults (deriveUses at flow) xs |> Result.map List.concat
        | Interpolate(x, _, _, _)
        | InterpolateParam(x, _, _, _)
        | InterpolateBound(x, _, _, _, _) -> expose "an interpolation in a derivation" x
        | Call(_, xs) -> collectResults (deriveUses at flow) xs |> Result.map List.concat

    let private uses
        (at: PolicySite)
        (mark: string option)
        (model: ModelNode)
        (ops: Map<string, Flow>)
        (flow: Flow)
        (step: Transform)
        : Result<(Lin * Use) list, PolicyRefusal> =
        let names (u: Use) (ns: string list) =
            collectResults (fun n -> linOf at flow n |> Result.map (fun l -> l, u)) ns

        match step with
        | Filter p -> exposeAll at flow true "a filter predicate" p
        | Project pairs -> names Carry (pairs |> List.map fst)
        | Derive(_, e) -> deriveUses at flow e
        | GroupBy(keys, aggs) ->
            names (Key "a grouping key") keys
            |> Result.bind (fun keyUses ->
                collectResults
                    (fun (a: Agg) ->
                        linOf at flow a.Of
                        |> Result.map (fun l ->
                            l,
                            match a.Fn with
                            | First
                            | Last -> Expose "the first or last value of a group, one row's value"
                            | Sum
                            | Mean
                            | Min
                            | Max
                            | Count
                            | Median
                            | StdDev
                            | CountDistinct -> AggInput))
                    aggs
                |> Result.map (fun aggUses -> keyUses @ aggUses))
        | Join(source, on, _) ->
            let other = operandFlow mark model ops source

            names (Key "a join key") (on |> List.map fst)
            |> Result.bind (fun leftUses ->
                collectResults (fun (_, r) -> linOf at other r |> Result.map (fun l -> l, Key "a join key")) on
                |> Result.map (fun rightUses -> leftUses @ rightUses))
        | Window spec ->
            names (Expose "a window's input") (spec.PartitionBy @ (spec.OrderBy |> List.map fst) @ [ spec.Of ])
        | Pivot spec -> names (Expose "a pivot's input") (spec.Index @ [ spec.On; spec.Values ])
        | Unpivot(idVars, valueVars) -> names Carry (idVars @ valueVars)
        | Sort keys ->
            keys
            |> List.choose (fun (slot, _) ->
                match slot with
                | Slot.Lit c -> Some c
                | Slot.Param _ -> None)
            |> names (Expose "a sort key")
        | Distinct -> Ok(everything flow |> List.map (fun l -> l, Expose "part of a row compared whole"))
        | Limit _ -> Ok []
        | Union source
        | Intersect source
        | Except source ->
            Ok(
                (everything flow @ everything (operandFlow mark model ops source))
                |> List.map (fun l -> l, Expose "part of a row compared whole")
            )
        | Define _ -> Ok []
        // A fit is not an aggregate the group floor governs: its fitted and residual values are per
        // row, and a coefficient over a small group can pin a row's value. Every column it reads is
        // used row by row.
        | Fit _ -> names (Expose "a model fit's input") (Reads.ofStep step |> Result.defaultValue [])
        | Predict spec ->
            let source =
                match spec.Model with
                | PredictModel.Training s
                | PredictModel.Coefficients s -> s

            let other = operandFlow mark model ops source

            names (Expose "a prediction's input") (Reads.ofStep step |> Result.defaultValue [])
            |> Result.bind (fun leftUses ->
                collectResults
                    (fun c -> linOf at other c |> Result.map (fun l -> l, Expose "a prediction's model"))
                    (Reads.ofPredictModel spec)
                |> Result.map (fun rightUses -> leftUses @ rightUses))
        // Neither is an aggregate the group floor governs (DECISIONS.md D23). A centre of a cluster of
        // one row is that row, and an assignment is per row; a replicate draws a group's rows with
        // replacement, so one row drawn every time is a replicate of one contributor, whatever the
        // group's count. Every column either reads, its keys included, is used row by row, as a fit's.
        | KMeans _ -> names (Expose "a clustering's input") (Reads.ofStep step |> Result.defaultValue [])
        | Bootstrap _ -> names (Expose "a resampling's input") (Reads.ofStep step |> Result.defaultValue [])

    /// How far `grants` reach a classification: row by row when any grant over it says so; as a key when
    /// one does and none says more; in aggregate when one does and none says more; and not at all when
    /// none names it. A keyed grant governs an aggregate grant over the same classification (D18): it
    /// is the statement that the value never leaves, so holding both reads the classification keyed.
    let level (grants: Grant list) (classification: string) : GrantLevel option =
        let levels =
            grants
            |> List.filter (fun g -> g.Classification = classification)
            |> List.map _.Level

        [ GrantLevel.RowLevel; GrantLevel.Keyed; GrantLevel.Aggregate ]
        |> List.tryFind (fun l -> List.contains l levels)

    /// Check one use against the grants; `Ok` carries every column it admitted, with its level.
    let private checkUse
        (subject: Subject)
        (at: PolicySite)
        (lin: Lin, how: Use)
        : Result<(ColumnRef * GrantLevel) list, PolicyRefusal> =
        let granted = subject.Grants |> List.map _.Classification |> List.distinct

        // A presence is the column's row value to every level but `Keyed` (D20).
        let rowValues = lin.Raw + lin.Tested

        Set.toList (rowValues + lin.Agg)
        |> List.fold
            (fun acc c ->
                acc
                |> Result.bind (fun seen ->
                    match level subject.Grants c.Classification with
                    | None -> Error(PolicyRefusal.ColumnNotGranted(at, c, granted))
                    | Some GrantLevel.Aggregate when rowValues.Contains c ->
                        match how with
                        | Expose usage
                        | Key usage -> Error(PolicyRefusal.AggregateOnly(at, c, usage))
                        | Returned _ -> Error(PolicyRefusal.AggregateOnly(at, c, "a result column"))
                        | Carry
                        | AggInput -> Ok(seen @ [ c, GrantLevel.Aggregate ])
                    | Some GrantLevel.Keyed when (asKey lin).Contains c ->
                        match how with
                        | Expose usage -> Error(PolicyRefusal.KeyOnly(at, c, usage))
                        | Returned name -> Error(PolicyRefusal.KeyInResult(name, c))
                        | Key _
                        | Carry
                        | AggInput -> Ok(seen @ [ c, GrantLevel.Keyed ])
                    | Some level -> Ok(seen @ [ c, level ])))
            (Ok [])

    /// The columns `lin` carries that a grouping over it must floor: the row values of an aggregate-only
    /// column, its presence included, and a keyed column's values and picks (ruling 5 holds for both
    /// levels, D18). A keyed column's presence is not its value, and needs no floor (D20).
    let private aggregateOnly (subject: Subject) (lin: Lin) : ColumnRef list =
        asKey lin + lin.Tested
        |> Set.toList
        |> List.filter (fun c ->
            match level subject.Grants c.Classification with
            | Some GrantLevel.Aggregate -> (lin.Raw + lin.Tested).Contains c
            | Some GrantLevel.Keyed -> (asKey lin).Contains c
            | Some GrantLevel.RowLevel
            | None -> false)

    /// The written pipeline walked against the grants, step by step: the lineage flowing out of its last
    /// step, every column it admitted, per grouping step that aggregates an aggregate-only column the
    /// `Of` columns that need a count, and the flow reaching each step.
    let private walkGrants
        (mark: string option)
        (model: ModelNode)
        (ops: Map<string, Flow>)
        (subject: Subject)
        (start: Flow)
        (pipeline: Transform list)
        : Result<
              Flow *
              (ColumnRef * GrantLevel) list *
              Map<int, string list * Agg list * (string * ColumnRef list) list> *
              Flow list,
              PolicyRefusal
           >
        =
        pipeline
        |> List.indexed
        |> List.fold
            (fun acc (i, step) ->
                acc
                |> Result.bind (fun (flow, admitted, floors, preFlows) ->
                    let at = PolicySite.Step(i + 1)

                    uses at mark model ops flow step
                    |> Result.bind (fun stepUses ->
                        stepUses
                        |> List.fold
                            (fun inner u ->
                                inner
                                |> Result.bind (fun seen -> checkUse subject at u |> Result.map ((@) seen)))
                            (Ok admitted))
                    |> Result.bind (fun admitted ->
                        let nextFloors =
                            match step with
                            | GroupBy(keys, aggs) ->
                                aggs
                                |> List.map _.Of
                                |> List.distinct
                                |> collectResults (fun o ->
                                    linOf at flow o
                                    |> Result.map (fun l ->
                                        match aggregateOnly subject l with
                                        | [] -> None
                                        | cs -> Some(o, cs)))
                                |> Result.map (fun chosen ->
                                    let needs = chosen |> List.choose id

                                    if List.isEmpty needs then
                                        floors
                                    else
                                        Map.add (i + 1) (keys, aggs, needs) floors)
                            | Filter _
                            | Project _
                            | Derive _
                            | Join _
                            | Window _
                            | Pivot _
                            | Unpivot _
                            | Sort _
                            | Distinct
                            | Limit _
                            | Union _
                            | Intersect _
                            | Except _
                            | Define _
                            | Fit _
                            | Predict _
                            | KMeans _
                            | Bootstrap _ -> Ok floors

                        nextFloors
                        |> Result.bind (fun floors ->
                            advance at mark model ops flow step
                            |> Result.map (fun nextFlow -> nextFlow, admitted, floors, preFlows @ [ flow ])))))
            (Ok(start, [], Map.empty, []))

    /// The written pipeline walked against the grants, and its result: every column it admitted,
    /// per grouping step that aggregates an aggregate-only column the `Of` columns that need a count,
    /// and the flow reaching each step.
    let private grants
        (mark: string option)
        (model: ModelNode)
        (ops: Map<string, Flow>)
        (subject: Subject)
        (start: Flow)
        (pipeline: Transform list)
        : Result<
              (ColumnRef * GrantLevel) list *
              Map<int, string list * Agg list * (string * ColumnRef list) list> *
              Flow list,
              PolicyRefusal
           >
        =
        walkGrants mark model ops subject start pipeline
        |> Result.bind (fun (flow, admitted, floors, preFlows) ->
            // the names a walk cannot list are reported under one name: every column of the rows
            (flow.Cols @ (flow.Rest |> Option.map (fun l -> "*", l) |> Option.toList))
            |> List.fold
                (fun acc (name, l) ->
                    acc
                    |> Result.bind (fun seen ->
                        checkUse subject PolicySite.Result (l, Returned name) |> Result.map ((@) seen)))
                (Ok admitted)
            |> Result.bind (fun admitted ->
                // a keyed column keeps its grain out of the result as well as its value (D18)
                match
                    flow.Keys
                    |> Set.toList
                    |> List.tryFind (fun c -> level subject.Grants c.Classification = Some GrantLevel.Keyed)
                with
                | Some c -> Error(PolicyRefusal.KeyGrain c)
                | None -> Ok(List.distinct admitted, floors, preFlows)))

    // ---- cost limits ----

    let private limitsOf (node: ModelNode) : LimitSpec list =
        node.Children
        |> List.choose (fun n ->
            match n.Kind with
            | NodeKind.Limit l -> Some l
            | NodeKind.Model _
            | NodeKind.Source _
            | NodeKind.Table _
            | NodeKind.Column _
            | NodeKind.Join _
            | NodeKind.Measure _
            | NodeKind.RowPolicy _ -> None)

    let private tightestUpper (values: int list) : int option =
        if List.isEmpty values then None else Some(List.min values)

    let private tightestLower (values: int list) : int option =
        if List.isEmpty values then None else Some(List.max values)

    /// Whether a step can return more rows than reach it. Only these may not follow the bounding `Limit`.
    let private grows (step: Transform) : bool =
        match step with
        | Join(_, _, how) ->
            match how with
            | Inner
            | Left
            | Right
            | Outer -> true
            | Semi
            | Anti -> false
        | Union _
        | Unpivot _ -> true
        // A resampling's replicates are a group's row per replicate, and its summary a row per group and
        // aggregate: either can outnumber the rows read (DECISIONS.md D23).
        | Bootstrap _ -> true
        // A clustering's assignments are its input rows; its centres are at most `k` rows per group, and
        // the evaluator refuses a group with fewer rows than `k`; its summary is a row per group.
        | KMeans _ -> false
        // A coefficient table holds a row per group and term, which can outnumber the rows read.
        | Fit spec ->
            match spec.Output with
            | FitOutput.Coefficients -> true
            | FitOutput.Summary
            | FitOutput.Fitted
            | FitOutput.Residuals -> false
        | Filter _
        | Project _
        | Derive _
        | GroupBy _
        | Window _
        | Pivot _
        | Sort _
        | Distinct
        | Limit _
        | Intersect _
        | Except _
        | Define _
        | Predict _ -> false

    /// The bounding `Limit`: the last one, with only non-growing steps after it, and its 1-based step.
    let private bounding (pipeline: Transform list) : (int * Slot<int>) option =
        let rec back (steps: (int * Transform) list) =
            match steps with
            | [] -> None
            | (i, Limit(n, _)) :: _ -> Some(i + 1, n)
            | (_, step) :: rest -> if grows step then None else back rest

        back (pipeline |> List.indexed |> List.rev)

    let private groupKeys (step: Transform) : int =
        match step with
        | GroupBy(keys, _) -> List.length keys
        | Pivot spec -> List.length spec.Index
        // A fit, and a prediction from its training rows, group by the spec's keys.
        | Fit spec -> List.length spec.GroupBy
        | Predict spec -> List.length spec.Fit.GroupBy
        // A clustering and a resampling group by the spec's keys (DECISIONS.md D23).
        | KMeans spec -> List.length spec.GroupBy
        | Bootstrap spec -> List.length spec.GroupBy
        | Filter _
        | Project _
        | Derive _
        | Join _
        | Window _
        | Unpivot _
        | Sort _
        | Distinct
        | Limit _
        | Union _
        | Intersect _
        | Except _
        | Define _ -> 0

    let private isJoin (step: Transform) : bool =
        match step with
        | Join _ -> true
        // A prediction pairs each row with its group's model, read from another table by key: a join
        // in all but name, and held to the same cap.
        | Predict _ -> true
        | Filter _
        | Project _
        | Derive _
        | GroupBy _
        | Window _
        | Pivot _
        | Unpivot _
        | Sort _
        | Distinct
        | Limit _
        | Union _
        | Intersect _
        | Except _
        | Define _
        | Fit _
        // Each reads only the rows reaching it (DECISIONS.md D23).
        | KMeans _
        | Bootstrap _ -> false

    let private cost
        (model: ModelNode)
        (tables: (ModelNode * TableSpec) list)
        (pipeline: Transform list)
        (operandKeys: (int * int) list)
        : Result<int * int * int * CostLimits, PolicyRefusal> * int option =
        let declared = limitsOf model @ (tables |> List.collect (fun (n, _) -> limitsOf n))

        let names = tables |> List.map (fun (_, t) -> t.Name)
        let floor = tightestLower (declared |> List.choose _.MinGroupSize)

        let verdict =
            match
                tightestUpper (declared |> List.map _.MaxRows), tightestUpper (declared |> List.choose _.TimeoutSeconds)
            with
            | None, _ -> Error(PolicyRefusal.RowCeilingUndeclared names)
            | _, None -> Error(PolicyRefusal.TimeoutUndeclared names)
            | Some ceiling, Some timeout ->
                let limits =
                    { MaxRows = ceiling
                      MaxJoins = tightestUpper (declared |> List.choose _.MaxJoins)
                      MaxGroupKeys = tightestUpper (declared |> List.choose _.MaxGroupKeys)
                      MinGroupSize = floor
                      TimeoutSeconds = timeout }

                let within (n: int) (c: int option) =
                    n = 0
                    || (match c with
                        | Some c -> n <= c
                        | None -> false)

                let joins = pipeline |> List.filter isJoin |> List.length

                // A grouped operand's groupings are held to the same cap, at the step of the join that
                // brings it in (DECISIONS.md D16).
                let widest =
                    (pipeline |> List.mapi (fun i s -> i + 1, groupKeys s)) @ operandKeys
                    |> List.tryFind (fun (_, n) -> not (within n limits.MaxGroupKeys))

                if not (within joins limits.MaxJoins) then
                    Error(PolicyRefusal.TooManyJoins(joins, limits.MaxJoins))
                else
                    match widest with
                    | Some(at, n) -> Error(PolicyRefusal.TooManyGroupKeys(at, n, limits.MaxGroupKeys))
                    | None ->
                        match bounding pipeline with
                        | None -> Error(PolicyRefusal.LimitMissing ceiling)
                        | Some(i, Slot.Param p) -> Error(PolicyRefusal.LimitUnbound(i, p))
                        | Some(i, Slot.Lit n) when n > ceiling -> Error(PolicyRefusal.LimitAboveCeiling(i, n, ceiling))
                        | Some(_, Slot.Lit n) ->
                            let keys =
                                (pipeline |> List.map groupKeys) @ (operandKeys |> List.map snd)
                                |> List.fold max 0

                            Ok(n, joins, keys, limits)

        verdict, floor

    // ---- row policy ----

    /// An expression with its column names mapped — how a joined table's policy follows the
    /// evaluator's renaming of a colliding column.
    let rec private renameCols (f: string -> string) (e: ColExpr) : ColExpr =
        let go = renameCols f

        match e with
        | Col c -> Col(f c)
        | Lit _
        | Param _
        | Now _ -> e
        | Binary(op, a, b) -> Binary(op, go a, go b)
        | Not x -> Not(go x)
        | IsNull x -> IsNull(go x)
        | Cast(ty, x) -> Cast(ty, go x)
        | Convert(x, u) -> Convert(go x, u)
        | Rounded(x, r) -> Rounded(go x, r)
        | InParam(x, n) -> InParam(go x, n)
        | Coalesce xs -> Coalesce(List.map go xs)
        | ApplyFn(fn, xs) -> ApplyFn(fn, List.map go xs)
        | Case(cases, els) -> Case(cases |> List.map (fun (w, t) -> go w, go t), go els)
        | InList(x, items) -> InList(go x, List.map go items)
        | Quotient(a, b, r) -> Quotient(go a, go b, r)
        | Interpolate(x, knots, kind, outside) -> Interpolate(go x, knots, kind, outside)
        | InterpolateParam(x, n, kind, outside) -> InterpolateParam(go x, n, kind, outside)
        | InterpolateBound(x, n, value, kind, outside) -> InterpolateBound(go x, n, value, kind, outside)
        | Call(name, args) -> Call(name, List.map go args)
        | Arg _ -> e

    let private policiesOf (node: ModelNode) : RowPolicySpec list =
        node.Children
        |> List.choose (fun n ->
            match n.Kind with
            | NodeKind.RowPolicy p -> Some p
            | NodeKind.Model _
            | NodeKind.Source _
            | NodeKind.Table _
            | NodeKind.Column _
            | NodeKind.Join _
            | NodeKind.Measure _
            | NodeKind.Limit _ -> None)

    /// A table's row policies with the subject's attributes substituted, or the attribute missing.
    let private bound
        (subject: Subject)
        (table: TableSpec)
        (node: ModelNode)
        : Result<(string * ColExpr) list, PolicyRefusal> =
        policiesOf node
        |> List.fold
            (fun acc p ->
                acc
                |> Result.bind (fun done' ->
                    let pred = ColExpr.substitute subject.Attributes p.Predicate

                    match ColExpr.paramsOf pred with
                    | a :: _ ->
                        Error(
                            PolicyRefusal.AttributeMissing(
                                table.Name,
                                p.Name,
                                a,
                                subject.Attributes |> Map.toList |> List.map fst
                            )
                        )
                    | [] -> Ok(done' @ [ p.Name, pred ])))
            (Ok [])

    /// The filters to apply right after written step `step`, which brings in `source`: the table's
    /// policies over the post-join names, for an inner join; a refusal for any other step.
    let private afterStep
        (model: ModelNode)
        (subject: Subject)
        (flow: Flow)
        (index: int, step: Transform)
        : Result<(string * string * ColExpr) list, PolicyRefusal> =
        match Reads.operandOf step with
        | None -> Ok []
        | Some(Embedded _) -> Ok []
        | Some(Ref name) ->
            match Model.tryTable name model with
            | None -> Ok []
            | Some(node, spec) ->
                bound subject spec node
                |> Result.bind (fun policies ->
                    match policies with
                    | [] -> Ok []
                    | (first, _) :: _ ->
                        let refuse why =
                            Error(PolicyRefusal.PolicyUnwrappable(index, spec.Name, first, why))

                        match step with
                        | Join(_, _, Inner) ->
                            let leftNames = flow.Cols |> List.map fst
                            let rightCols = Model.columns node |> List.map (fun (_, c) -> c.Name)

                            let rightMap =
                                List.zip rightCols (DataFrame.joinRightNames leftNames rightCols) |> Map.ofList

                            let joinedName (c: string) =
                                Map.tryFind c rightMap |> Option.defaultValue c

                            Ok(policies |> List.map (fun (p, pred) -> spec.Name, p, renameCols joinedName pred))
                        | Join(_, _, how) ->
                            refuse (
                                sprintf
                                    "a %A join keeps or tests rows of the table that a filter after it cannot remove"
                                    how
                            )
                        | Union _
                        | Intersect _
                        | Except _ ->
                            refuse "a set operation compares or adds the table's rows whole, before any filter"
                        | Predict _ ->
                            refuse "a prediction reads the table's rows whole as its model, before any filter"
                        | Filter _
                        | Project _
                        | Derive _
                        | GroupBy _
                        | Window _
                        | Pivot _
                        | Unpivot _
                        | Sort _
                        | Distinct
                        | Limit _
                        | Define _
                        | Fit _
                        | KMeans _
                        | Bootstrap _ -> Ok [])

    // ---- the group floor ----

    let private fresh (taken: string list) (stem: string) : string =
        let rec go (name: string) =
            if List.contains name taken then go (name + "_") else name

        go stem

    /// A grouping rewritten to drop a group for too few contributors, not for none (DECISIONS.md D21):
    /// each counted input has no contributor or at least `floor`, and, above a floor of 1, some input
    /// has at least `floor`, which shows the group has at least `floor` rows. A count of zero is then a
    /// fact about that many rows, of the kind a count at the floor already answers; with one input the
    /// two conditions are one comparison, as they were before D21. At a floor of 1 every group has a row
    /// to show, and the floor drops nothing.
    let private floored (floor: int) (keys: string list) (aggs: Agg list) (needs: (string * ColumnRef list) list) =
        let taken = keys @ (aggs |> List.map _.Name)

        let counts =
            needs
            |> List.mapi (fun j (o, _) ->
                { Name = fresh taken (sprintf "floor_count_%d" (j + 1))
                  Fn = Count
                  Of = o })

        let atFloor (c: Agg) = Binary(Ge, Col c.Name, Lit(Int floor))

        let noneOrAtFloor (c: Agg) =
            Binary(Or, Binary(Eq, Col c.Name, Lit(Int 0)), atFloor c)

        let keep =
            match counts with
            | [ c ] when floor > 1 -> atFloor c
            | _ ->
                (counts |> List.map noneOrAtFloor)
                @ (if floor > 1 then
                       [ counts |> List.map atFloor |> List.reduce (fun a b -> Binary(Or, a, b)) ]
                   else
                       [])
                |> List.reduce (fun a b -> Binary(And, a, b))

        [ GroupBy(keys, aggs @ counts)
          Filter keep
          Project(taken |> List.map (fun n -> n, n)) ]

    // ---- admission ----

    /// A refusal about one of a grouped operand's steps, placed at the step of the join that brings the
    /// operand in: the operand is part of that step (DECISIONS.md D16).
    let private atJoin (j: int) (r: PolicyRefusal) : PolicyRefusal =
        match r with
        | PolicyRefusal.ColumnNotGranted(PolicySite.Step _, c, granted) ->
            PolicyRefusal.ColumnNotGranted(PolicySite.Step j, c, granted)
        | PolicyRefusal.AggregateOnly(PolicySite.Step _, c, usage) ->
            PolicyRefusal.AggregateOnly(PolicySite.Step j, c, usage)
        | PolicyRefusal.KeyOnly(PolicySite.Step _, c, usage) -> PolicyRefusal.KeyOnly(PolicySite.Step j, c, usage)
        | PolicyRefusal.UnresolvedColumnLineage(PolicySite.Step _, name) ->
            PolicyRefusal.UnresolvedColumnLineage(PolicySite.Step j, name)
        | other -> other

    /// A grouped operand the pipeline joins, walked against the grants.
    type private Joined =
        {
            Operand: Operand
            /// The written step of the first join that brings it in.
            At: int
            Node: ModelNode
            Spec: TableSpec
            /// The lineage flowing out of its pipeline, into the join.
            Out: Flow
            /// Every column it admitted, with its level.
            Admitted: (ColumnRef * GrantLevel) list
            /// Its grouping steps that need a floor, by its own step.
            Floors: Map<int, string list * Agg list * (string * ColumnRef list) list>
            /// The flow reaching each step of the operand's pipeline.
            PreFlows: Flow list
        }

    /// Every grouped operand `pipeline` joins, in join order, each walked against the grants over its
    /// own table, as any pipeline is: a column it reads must be granted, and an aggregate-only column is
    /// admitted inside its aggregates.
    let private joinedOperands
        (mark: string option)
        (model: ModelNode)
        (subject: Subject)
        (operands: Operand list)
        (pipeline: Transform list)
        : Result<Joined list, PolicyRefusal> =
        pipeline
        |> List.indexed
        |> List.choose (fun (i, s) ->
            match s with
            | Join(Ref name, _, _) -> Operand.tryFind name operands |> Option.map (fun o -> o, i + 1)
            | _ -> None)
        |> List.distinctBy (fun (o, _) -> o.Name)
        |> List.fold
            (fun acc (o, at) ->
                acc
                |> Result.bind (fun seen ->
                    match Model.tryTable o.Table model with
                    | None ->
                        Error(
                            PolicyRefusal.Pipeline(
                                PipelineRefusal.Operand(
                                    o.Name,
                                    PipelineRefusal.UnknownTable(
                                        0,
                                        o.Table,
                                        Model.tables model |> List.map (fun (_, t) -> t.Name)
                                    )
                                )
                            )
                        )
                    | Some(node, spec) ->
                        walkGrants mark model Map.empty subject (tableFlow mark node spec) o.Pipeline
                        |> Result.mapError (atJoin at)
                        |> Result.map (fun (out, admitted, floors, preFlows) ->
                            seen
                            @ [ { Operand = o
                                  At = at
                                  Node = node
                                  Spec = spec
                                  Out = out
                                  Admitted = admitted
                                  Floors = floors
                                  PreFlows = preFlows } ])))
            (Ok [])

    /// The column authorisation, the first half of admission: grants held, the pipeline against the
    /// model, then the column grants step by step and the result. `Ok` carries the source table, every
    /// column admitted with its level, the grouping steps that need a floor, and the grouped operands
    /// the pipeline joins.
    let private authorise
        (mark: string option)
        (model: ModelNode)
        (subject: Subject)
        (operands: Operand list)
        (source: DataSource)
        (pipeline: Transform list)
        =
        if List.isEmpty subject.Grants then
            Error(PolicyRefusal.NoGrants subject.Principal)
        else
            PipelineCheck.checkWith model operands source pipeline
            |> Result.mapError PolicyRefusal.Pipeline
            |> Result.bind (fun _ ->
                match source with
                | Embedded _ -> Error(PolicyRefusal.Pipeline(PipelineRefusal.EmbeddedOperand 0))
                | Ref name ->
                    match Model.tryTable name model with
                    | None ->
                        Error(
                            PolicyRefusal.Pipeline(
                                PipelineRefusal.UnknownTable(
                                    0,
                                    name,
                                    Model.tables model |> List.map (fun (_, t) -> t.Name)
                                )
                            )
                        )
                    | Some(node, spec) -> Ok(node, spec))
            |> Result.bind (fun (sourceNode, sourceSpec) ->
                joinedOperands mark model subject operands pipeline
                |> Result.bind (fun joined ->
                    let ops = joined |> List.map (fun j -> j.Operand.Name, j.Out) |> Map.ofList

                    grants mark model ops subject (tableFlow mark sourceNode sourceSpec) pipeline
                    |> Result.map (fun (admitted, floors, preFlows) ->
                        (sourceNode, sourceSpec),
                        List.distinct (admitted @ (joined |> List.collect _.Admitted)),
                        floors,
                        joined,
                        preFlows)))

    /// The column authorisation alone (`validator:Fuaran.DB.Policy.ColumnGrants`): whether `subject`'s
    /// grants admit every column `pipeline` reads over `source`, and how far. `Ok` carries each column
    /// admitted with its level; `Error` the first refusal, in `admit`'s order. It applies no cost, group
    /// floor or row policy, so a pipeline it admits may still be refused by `admit`.
    let columns
        (model: ModelNode)
        (subject: Subject)
        (source: DataSource)
        (pipeline: Transform list)
        : Result<(ColumnRef * GrantLevel) list, PolicyRefusal> =
        authorise None model subject [] source pipeline
        |> Result.map (fun (_, admitted, _, _, _) -> admitted)

    /// The column authorisation over a projection (Phase 1907): as `columns`, except that every table
    /// may hold columns the projection withholds. Their lineage carries one column classified `mark`,
    /// which the caller chooses so that no grant names it: a use that may read one is refused as
    /// `ColumnNotGranted` with that column, which the caller reports as withheld.
    let internal columnsWithheld
        (mark: string)
        (model: ModelNode)
        (subject: Subject)
        (source: DataSource)
        (pipeline: Transform list)
        : Result<(ColumnRef * GrantLevel) list, PolicyRefusal> =
        authorise (Some mark) model subject [] source pipeline
        |> Result.map (fun (_, admitted, _, _, _) -> admitted)

    // ---- Two-Tier SafeAggregate normal form and single-query differencing closure (DECISIONS.md D29) ----

    type private SafeStage =
        | PreGroup
        | PostGroup
        | Projected
        | Sorted
        | Limited

    let private isRestrictedLevel (lvl: GrantLevel) =
        lvl = GrantLevel.Aggregate || lvl = GrantLevel.Keyed

    let private linHasRestricted (subject: Subject) (l: Lin) : bool =
        (l.Raw + l.Agg + l.Tested + l.Picked)
        |> Set.exists (fun c ->
            match level subject.Grants c.Classification with
            | Some lvl -> isRestrictedLevel lvl
            | None -> false)

    let private checkSafePipeline
        (subject: Subject)
        (allAggregatedInOperands: bool)
        (flows: Flow list)
        (pipeline: Transform list)
        : Result<unit, PolicyRefusal> =
        let fail step reason =
            Error(PolicyRefusal.NonSafeAggregate(step, reason))

        List.zip flows (pipeline |> List.indexed |> List.map (fun (i, s) -> i + 1, s))
        |> List.fold
            (fun acc (flow, (stepNum, step)) ->
                acc
                |> Result.bind (fun stage ->
                    match step with
                    | Filter _ ->
                        match stage with
                        | PreGroup -> Ok PreGroup
                        | PostGroup -> Ok PostGroup
                        | Projected
                        | Sorted
                        | Limited ->
                            fail stepNum "Filter may not follow Project, Sort, or Limit in SafeAggregate normal form"
                    | Join _ ->
                        match stage with
                        | PreGroup -> Ok PreGroup
                        | PostGroup
                        | Projected
                        | Sorted
                        | Limited -> fail stepNum "Join may not follow GroupBy in SafeAggregate normal form"
                    | Project _ ->
                        match stage with
                        | PreGroup -> Ok PreGroup
                        | PostGroup
                        | Projected -> Ok Projected
                        | Sorted
                        | Limited -> fail stepNum "Project may not follow Sort or Limit in SafeAggregate normal form"
                    | Derive(_, e) ->
                        match stage with
                        | PreGroup ->
                            exprLins (PolicySite.Step stepNum) flow false e
                            |> Result.bind (fun ls ->
                                if ls |> List.exists (linHasRestricted subject) then
                                    fail
                                        stepNum
                                        "pre-GroupBy Derive over Aggregate or Keyed columns is forbidden in ad hoc SafeAggregate queries"
                                else
                                    Ok PreGroup)
                        | PostGroup
                        | Projected
                        | Sorted
                        | Limited ->
                            fail stepNum "post-GroupBy Derive is outside the closed SafeAggregate normal form"
                    | GroupBy _ ->
                        match stage with
                        | PreGroup -> Ok PostGroup
                        | PostGroup
                        | Projected
                        | Sorted
                        | Limited ->
                            fail
                                stepNum
                                "multi-stage GroupBy over Aggregate or Keyed columns is forbidden in ad hoc SafeAggregate queries"
                    | Sort _ ->
                        match stage with
                        | PreGroup when allAggregatedInOperands -> Ok Sorted
                        | PostGroup
                        | Projected -> Ok Sorted
                        | PreGroup -> fail stepNum "Sort must follow GroupBy in SafeAggregate normal form"
                        | Sorted
                        | Limited -> fail stepNum "Sort may not follow Sort or Limit in SafeAggregate normal form"
                    | Limit _ ->
                        match stage with
                        | PreGroup when allAggregatedInOperands -> Ok Limited
                        | PostGroup
                        | Projected
                        | Sorted -> Ok Limited
                        | PreGroup -> fail stepNum "Limit must follow GroupBy in SafeAggregate normal form"
                        | Limited -> fail stepNum "a second Limit is outside the closed SafeAggregate normal form"
                    | Window _
                    | Pivot _
                    | Unpivot _
                    | Distinct
                    | Union _
                    | Intersect _
                    | Except _
                    | Define _
                    | Fit _
                    | Predict _
                    | KMeans _
                    | Bootstrap _ ->
                        fail
                            stepNum
                            "step is outside the closed SafeAggregate normal form for ad hoc queries over Aggregate or Keyed columns"))
            (Ok PreGroup)
        |> Result.map ignore

    let private checkSafeAggregate
        (mode: AdmitMode)
        (subject: Subject)
        (admitted: (ColumnRef * GrantLevel) list)
        (joined: Joined list)
        (flows: Flow list)
        (pipeline: Transform list)
        : Result<unit, PolicyRefusal> =
        match mode with
        | AdmitMode.RegisteredTemplate -> Ok()
        | AdmitMode.AdHoc ->
            let hasRestricted = admitted |> List.exists (snd >> isRestrictedLevel)

            if not hasRestricted then
                Ok()
            else
                let checkOperands =
                    joined
                    |> List.fold
                        (fun acc j ->
                            acc
                            |> Result.bind (fun () ->
                                if j.Admitted |> List.exists (snd >> isRestrictedLevel) then
                                    checkSafePipeline subject false j.PreFlows j.Operand.Pipeline
                                    |> Result.mapError (function
                                        | PolicyRefusal.NonSafeAggregate(_, why) ->
                                            PolicyRefusal.NonSafeAggregate(j.At, why)
                                        | other -> other)
                                else
                                    Ok()))
                        (Ok())

                let allAggregatedInOperands =
                    not (List.isEmpty joined)
                    && not (
                        pipeline
                        |> List.exists (function
                            | GroupBy _ -> true
                            | _ -> false)
                    )

                checkOperands
                |> Result.bind (fun () -> checkSafePipeline subject allAggregatedInOperands flows pipeline)

    let private checkDifferencing
        (floor: int option)
        (floors: Map<int, string list * Agg list * (string * ColumnRef list) list>)
        (joined: Joined list)
        : Result<unit, PolicyRefusal> =
        match floor with
        | Some f when f > 1 ->
            let firstIn (at: int -> int) (fs: Map<int, string list * Agg list * (string * ColumnRef list) list>) =
                fs
                |> Map.toList
                |> List.tryPick (fun (step, (_, _, needs)) ->
                    if List.length needs > 1 then
                        let cols = needs |> List.map fst

                        Some(
                            PolicyRefusal.DifferencingRisk(
                                at step,
                                cols,
                                sprintf
                                    "GroupBy aggregates %d distinct classified inputs (%s) under MinGroupSize = %d, allowing single-query two-aggregate differencing"
                                    (List.length cols)
                                    (listed cols)
                                    f
                            )
                        )
                    else
                        None)

            match
                firstIn id floors
                |> Option.orElse (joined |> List.tryPick (fun j -> firstIn (fun _ -> j.At) j.Floors))
            with
            | Some r -> Error r
            | None -> Ok()
        | Some _
        | None -> Ok()

    /// Decide what `subject` may read of `pipeline` over `source`, against `model`, under `mode`
    /// (`AdmitMode.RegisteredTemplate` for Tier 1 registered templates; `AdmitMode.AdHoc` for Tier 2
    /// ad hoc queries, DECISIONS.md D29), its joins bringing in `operands` by name (DECISIONS.md D16).
    /// `Ok` is the admitted pipeline with every rule applied; `Error` the first refusal, in this order:
    /// grants held, the pipeline and its operands against the model, the column grants step by step
    /// (an operand's at the join that brings it in) and then the result, `SafeAggregate` normal form
    /// (Tier 2 `AdHoc` over `Aggregate`/`Keyed` columns), the group floor, single-query differencing
    /// closure (`MinGroupSize > 1`), the row policies, the cost limits.
    let admitWithMode
        (mode: AdmitMode)
        (model: ModelNode)
        (subject: Subject)
        (operands: Operand list)
        (source: DataSource)
        (pipeline: Transform list)
        : Result<Admitted, PolicyRefusal> =
        authorise None model subject operands source pipeline
        |> Result.bind (fun ((sourceNode, sourceSpec), admitted, floors, joined, flows) ->
            checkSafeAggregate mode subject admitted joined flows pipeline
            |> Result.bind (fun () ->
                let brought =
                    pipeline
                    |> List.choose Reads.operandOf
                    |> List.choose (fun s ->
                        match s with
                        | Ref n -> Model.tryTable n model
                        | Embedded _ -> None)

                let tables =
                    ((sourceNode, sourceSpec) :: brought)
                    @ (joined |> List.map (fun j -> j.Node, j.Spec))
                    |> List.distinctBy (fun (n, _) -> n.Id)

                let operandKeys =
                    joined
                    |> List.collect (fun j -> j.Operand.Pipeline |> List.map (fun s -> j.At, groupKeys s))

                let costVerdict, floor = cost model tables pipeline operandKeys

                let needing (at: int -> int) (fs: Map<int, string list * Agg list * (string * ColumnRef list) list>) =
                    fs
                    |> Map.toList
                    |> List.tryPick (fun (step, (_, _, needs)) ->
                        needs |> List.collect snd |> List.tryHead |> Option.map (fun c -> at step, c))

                let first =
                    needing id floors
                    |> Option.orElse (joined |> List.tryPick (fun j -> needing (fun _ -> j.At) j.Floors))

                (match floor, first with
                 | None, Some(step, c) -> Error(PolicyRefusal.FloorUndeclared(step, c))
                 | None, None
                 | Some _, _ -> Ok(admitted, floors))
                |> Result.bind (fun (admitted, floors) ->
                    checkDifferencing floor floors joined |> Result.map (fun () -> admitted, floors))
                |> Result.bind (fun (admitted, floors) ->
                    bound subject sourceSpec sourceNode
                    |> Result.bind (fun heads ->
                        joined
                        |> List.fold
                            (fun acc j ->
                                acc
                                |> Result.bind (fun xs ->
                                    bound subject j.Spec j.Node |> Result.map (fun h -> xs @ [ j, h ])))
                            (Ok [])
                        |> Result.map (fun operandHeads -> heads, operandHeads))
                    |> Result.bind (fun (heads, operandHeads) ->
                        List.zip flows (pipeline |> List.indexed |> List.map (fun (i, s) -> i + 1, s))
                        |> List.fold
                            (fun acc (flow, st) ->
                                acc
                                |> Result.bind (fun xs ->
                                    afterStep model subject flow st |> Result.map (fun a -> xs @ [ a ])))
                            (Ok [])
                        |> Result.map (fun after -> admitted, floors, heads, operandHeads, after)))
                |> Result.bind (fun (admitted, floors, heads, operandHeads, after) ->
                    costVerdict
                    |> Result.map (fun (rows, joins, keys, limits) ->
                        let headSteps = heads |> List.map (fun (_, p) -> Filter p)

                        let headRules =
                            heads
                            |> List.mapi (fun i (p, pred) ->
                                PolicyRule.RowPolicyApplied(sourceSpec.Name, p, i + 1, pred))

                        let flooredBy
                            (f: int)
                            (fs: Map<int, string list * Agg list * (string * ColumnRef list) list>)
                            =
                            List.indexed
                            >> List.collect (fun (i, step) ->
                                match Map.tryFind (i + 1) fs with
                                | Some(keys, aggs, needs) -> floored f keys aggs needs
                                | None -> [ step ])

                        let floorRule (at: int) (f: int) (needs: (string * ColumnRef list) list) =
                            PolicyRule.GroupFloorApplied(at, f, needs |> List.collect snd |> List.distinct)

                        // the admitted pipeline, its rules, and each written step's admitted position
                        let steps, rules, positions =
                            List.zip (pipeline |> List.indexed) after
                            |> List.fold
                                (fun
                                    (steps: Transform list, rules: PolicyRule list, positions: Map<int, int>)
                                    ((i, step), policies) ->
                                    let positions = Map.add (i + 1) (List.length steps + 1) positions

                                    let written, floorRules =
                                        match Map.tryFind (i + 1) floors, limits.MinGroupSize with
                                        | Some(keys, aggs, needs), Some f ->
                                            floored f keys aggs needs, [ floorRule (i + 1) f needs ]
                                        | Some _, None
                                        | None, _ -> [ step ], []

                                    let steps = steps @ written

                                    let policyRules =
                                        policies
                                        |> List.mapi (fun j (t, p, pred) ->
                                            PolicyRule.RowPolicyApplied(t, p, List.length steps + j + 1, pred))

                                    steps @ (policies |> List.map (fun (_, _, pred) -> Filter pred)),
                                    rules @ floorRules @ policyRules,
                                    positions)
                                (headSteps, [], Map.empty)

                        // each operand rewritten: its row policies first, then its pipeline, floored
                        let admittedOperands, operandRules =
                            operandHeads
                            |> List.map (fun (j, h) ->
                                let pipeline, flooredRules =
                                    match limits.MinGroupSize with
                                    | Some f ->
                                        flooredBy f j.Floors j.Operand.Pipeline,
                                        j.Floors
                                        |> Map.toList
                                        |> List.map (fun (_, (_, _, needs)) -> floorRule j.At f needs)
                                    | None -> j.Operand.Pipeline, []

                                let at = Map.tryFind j.At positions |> Option.defaultValue j.At

                                { j.Operand with
                                    Pipeline = (h |> List.map (fun (_, p) -> Filter p)) @ pipeline },
                                (h
                                 |> List.map (fun (p, pred) ->
                                     PolicyRule.RowPolicyApplied(j.Spec.Name, p, at, pred)))
                                @ flooredRules)
                            |> List.unzip

                        { model = model
                          source = source
                          written = pipeline
                          pipeline = steps
                          operands = admittedOperands
                          applied =
                            [ PolicyRule.ColumnsGranted admitted ]
                            @ headRules
                            @ rules
                            @ List.concat operandRules
                            @ [ PolicyRule.CostAdmitted(rows, joins, keys, limits) ]
                          limits = limits
                          principal = subject.Principal }))))

    /// Decide what `subject` may read of `pipeline` over `source`, against `model`, under `mode`
    /// (`admitWithMode` with no grouped operand).
    let admitMode
        (mode: AdmitMode)
        (model: ModelNode)
        (subject: Subject)
        (source: DataSource)
        (pipeline: Transform list)
        : Result<Admitted, PolicyRefusal> =
        admitWithMode mode model subject [] source pipeline

    /// Decide what `subject` may read of an ad hoc `pipeline` over `source`, against `model`, its joins
    /// bringing in `operands` by name (`admitWithMode AdmitMode.AdHoc`, fail-closed Tier 2 default).
    let admitWith
        (model: ModelNode)
        (subject: Subject)
        (operands: Operand list)
        (source: DataSource)
        (pipeline: Transform list)
        : Result<Admitted, PolicyRefusal> =
        admitWithMode AdmitMode.AdHoc model subject operands source pipeline

    /// Decide what `subject` may read of an ad hoc `pipeline` over `source`, against `model`:
    /// `admitWith` with no grouped operand (fail-closed Tier 2 default).
    let admit
        (model: ModelNode)
        (subject: Subject)
        (source: DataSource)
        (pipeline: Transform list)
        : Result<Admitted, PolicyRefusal> =
        admitWith model subject [] source pipeline

/// Why a Tier 1 `PipelineQuery` template was refused at registration time (DECISIONS.md D29).
[<RequireQualifiedAccess>]
type TemplateRegistrationError =
    /// `PipelineQuery.check` or `PipelineQueryRegistry.register` refused the query declaration,
    /// result schema, or parameter declarations.
    | PipelineQuery of PipelineQueryError
    /// A source declared in `PipelineQuery.Sources` is unknown to the `DatasetModel` or its
    /// schema disagrees with the model's declared table schema.
    | SourceSchemaMismatch of table: string * reason: string
    /// `PipelineCheck.checkWith` refused the template's pipeline against the `DatasetModel`.
    | ModelCheck of PipelineRefusal

/// Why dispatching a Tier 1 registered template failed at runtime (DECISIONS.md D29).
[<RequireQualifiedAccess>]
type TemplateDispatchError =
    /// `PipelineQueryRegistry.dispatch` refused the template id or runtime parameter bindings.
    | Query of QueryError
    /// Policy admission (`AdmitMode.RegisteredTemplate`) refused the bound template for this subject.
    | Policy of PolicyRefusal

/// A registry of Tier 1 `PipelineQuery` templates bound to a `DatasetModel` (DECISIONS.md D29).
/// Every template in a `TemplateRegistry` passed `PipelineQuery.check`, source-schema agreement
/// with the model, and `PipelineCheck.checkWith` at registration time. Runtime callers identify a
/// template by id and supply only typed parameter `Cell` values — never an arbitrary pipeline.
type TemplateRegistry =
    private
        { model: ModelNode
          registry: PipelineQueryRegistry
          operands: Map<string, Operand list> }

/// Tier 1 registered template registration and parameter-substituted dispatch (`Fuaran.Compute.PipelineQuery`).
[<RequireQualifiedAccess>]
module TemplateRegistry =

    /// An empty Tier 1 template registry bound to `model`.
    let empty (model: ModelNode) : TemplateRegistry =
        { model = model
          registry = PipelineQueryRegistry.empty
          operands = Map.empty }

    /// The `DatasetModel` this registry is bound to.
    let model (r: TemplateRegistry) : ModelNode = r.model

    /// The underlying `PipelineQueryRegistry` of validated templates.
    let underlying (r: TemplateRegistry) : PipelineQueryRegistry = r.registry

    /// Find a registered template by id.
    let tryFind (id: string) (r: TemplateRegistry) : PipelineQuery option =
        PipelineQueryRegistry.tryFind id r.registry

    /// Enumerate every registered template in id order.
    let enumerate (r: TemplateRegistry) : PipelineQuery list =
        PipelineQueryRegistry.enumerate r.registry

    /// Register a `PipelineQuery` template with optional grouped `operands`. Validates `pq` via
    /// `PipelineQuery.check`, verifies every non-operand source schema in `pq.Sources` agrees with
    /// `r.model`, validates the pipeline against `r.model` via `PipelineCheck.checkWith`, and adds
    /// `pq` to the underlying `PipelineQueryRegistry`.
    let registerWith
        (operands: Operand list)
        (pq: PipelineQuery)
        (r: TemplateRegistry)
        : Result<TemplateRegistry, TemplateRegistrationError> =
        let modelSchemas = Model.schemas r.model
        let operandNames = operands |> List.map _.Name |> Set.ofList

        let checkSources =
            pq.Sources
            |> Map.toList
            |> List.fold
                (fun acc (name, declared) ->
                    acc
                    |> Result.bind (fun () ->
                        if Set.contains name operandNames then
                            Ok()
                        else
                            match Map.tryFind name modelSchemas with
                            | None ->
                                Error(
                                    TemplateRegistrationError.SourceSchemaMismatch(
                                        name,
                                        "table is not declared in the DatasetModel"
                                    )
                                )
                            | Some expected when expected <> declared ->
                                Error(
                                    TemplateRegistrationError.SourceSchemaMismatch(
                                        name,
                                        "declared PipelineQuery source schema disagrees with the DatasetModel table schema"
                                    )
                                )
                            | Some _ -> Ok()))
                (Ok())

        PipelineQuery.check pq
        |> Result.mapError TemplateRegistrationError.PipelineQuery
        |> Result.bind (fun () -> checkSources)
        |> Result.bind (fun () ->
            PipelineCheck.checkWith r.model operands pq.Query.Source pq.Pipeline
            |> Result.mapError TemplateRegistrationError.ModelCheck)
        |> Result.bind (fun _ ->
            PipelineQueryRegistry.register pq r.registry
            |> Result.mapError TemplateRegistrationError.PipelineQuery
            |> Result.map (fun reg ->
                { r with
                    registry = reg
                    operands = Map.add pq.Query.Id operands r.operands }))

    /// Register a `PipelineQuery` template with no grouped operands.
    let register (pq: PipelineQuery) (r: TemplateRegistry) : Result<TemplateRegistry, TemplateRegistrationError> =
        registerWith [] pq r

    /// Validate runtime parameter `Cell` bindings through `PipelineQueryRegistry.dispatch`
    /// (substituting them via `PipelineQuery.substitute`) and admit the bound pipeline under
    /// `AdmitMode.RegisteredTemplate` for `subject`.
    let admit
        (r: TemplateRegistry)
        (id: string)
        (subject: Subject)
        (args: (string * Cell) list)
        : Result<Admitted, TemplateDispatchError> =
        let mutable verdict: Result<Admitted, PolicyRefusal> option = None
        let ops = Map.tryFind id r.operands |> Option.defaultValue []

        match
            PipelineQueryRegistry.dispatch r.registry id args (fun boundPq ->
                verdict <-
                    Some(
                        Policy.admitWithMode
                            AdmitMode.RegisteredTemplate
                            r.model
                            subject
                            ops
                            boundPq.Query.Source
                            boundPq.Pipeline
                    )

                Deferred.Pending)
        with
        | Error qe -> Error(TemplateDispatchError.Query qe)
        | Ok _ ->
            match verdict with
            | Some(Ok admitted) -> Ok admitted
            | Some(Error refusal) -> Error(TemplateDispatchError.Policy refusal)
            | None ->
                Error(
                    TemplateDispatchError.Query(QueryError.ExecutionFailed(id, [ "template dispatch did not resolve" ]))
                )

    /// Admit a Tier 1 registered template with runtime `args` via `PipelineQueryRegistry.dispatch`
    /// and execute the admitted pipeline through `execute`.
    let dispatch
        (r: TemplateRegistry)
        (id: string)
        (subject: Subject)
        (args: (string * Cell) list)
        (execute: Admitted -> Deferred<QueryResult>)
        : Result<Deferred<QueryResult>, TemplateDispatchError> =
        admit r id subject args |> Result.map execute
