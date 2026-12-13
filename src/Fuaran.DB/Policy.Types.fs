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

/// Where an expression admission refused for its size sits (DECISIONS.md D35).
[<RequireQualifiedAccess>]
type ExprSite =
    /// An expression of the written step, counted from 1; a grouped operand's, at the join that brings
    /// it in.
    | Step of int
    /// A row policy's predicate, by its table's and its own model name.
    | RowPolicy of table: string * policy: string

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
    /// An expression is nested deeper, or reaches more nodes, than `ExprBounds` admits; the walk
    /// stopped at the ceiling and no rule read the expression (DECISIONS.md D35).
    | ExpressionTooLarge of site: ExprSite * bound: ExprBound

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
module internal PolicyVocab =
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
        | PolicyRefusal.ExpressionTooLarge _ -> "DB-EXPR-BOUND"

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
          "DB-COST-GROUP-KEYS"
          "DB-EXPR-BOUND" ]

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

    let listed (xs: string list) =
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
        | PolicyRefusal.TooManyGroupKeys _
        | PolicyRefusal.ExpressionTooLarge _ -> "no subject attribute: the model's declarations decide it"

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
        | PolicyRefusal.ExpressionTooLarge(ExprSite.Step _, _) ->
            sprintf
                "an expression at most %d levels deep reaching at most %d nodes: split it across Derive steps, or share no sub-expression"
                ExprBounds.maxDepth
                ExprBounds.maxNodes
        | PolicyRefusal.ExpressionTooLarge(ExprSite.RowPolicy _, _) ->
            sprintf
                "a row policy predicate at most %d levels deep reaching at most %d nodes, or a pipeline that does not bring its table in"
                ExprBounds.maxDepth
                ExprBounds.maxNodes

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
        | PolicyRefusal.ExpressionTooLarge(at, b) ->
            let where =
                match at with
                | ExprSite.Step s -> sprintf "an expression of step %d" s
                | ExprSite.RowPolicy(t, p) -> sprintf "row policy '%s' on table '%s'" p t

            match b with
            | ExprBound.Depth c -> sprintf "%s is nested deeper than %d levels" where c
            | ExprBound.Nodes c ->
                sprintf "%s reaches more than %d nodes, shared sub-expressions counted per path" where c

    /// A refusal as one sentence: the rule, what it found, the subject attribute it read, and what
    /// would satisfy it.
    let describe (r: PolicyRefusal) : string =
        sprintf "%s: %s (read %s); satisfied by %s" (code r) (finding r) (attributeRead r) (remedy r)


    /// Structured, machine-actionable remedy payload for a policy refusal.
    let remedyPayload (r: PolicyRefusal) : RefusalRemedy =
        let c = code r
        let s = remedy r

        let action =
            match r with
            | PolicyRefusal.NoGrants _ -> RemedyAction.RequestGrant(None, None)
            | PolicyRefusal.Pipeline p -> (PipelineCheck.remedy p).Action
            | PolicyRefusal.ColumnNotGranted(_, col, _) -> RemedyAction.RequestGrant(Some col.Classification, None)
            | PolicyRefusal.AggregateOnly(_, col, _) -> RemedyAction.RequestGrant(Some col.Classification, Some "row")
            | PolicyRefusal.KeyOnly(_, col, _) -> RemedyAction.RequestGrant(Some col.Classification, Some "row")
            | PolicyRefusal.KeyInResult(_, col) -> RemedyAction.RequestGrant(Some col.Classification, Some "row")
            | PolicyRefusal.KeyGrain col -> RemedyAction.RequestGrant(Some col.Classification, Some "row")
            | PolicyRefusal.UnresolvedColumnLineage(_, name) ->
                RemedyAction.RewritePipeline(sprintf "ensure column '%s' carries resolved lineage" name)
            | PolicyRefusal.NonSafeAggregate _ ->
                RemedyAction.RewritePipeline "use a registered template or SafeAggregate normal form"
            | PolicyRefusal.DifferencingRisk _ ->
                RemedyAction.RewritePipeline "aggregate a single common classified input column per GroupBy"
            | PolicyRefusal.FloorUndeclared _ -> RemedyAction.DeclareModelLimit "minGroupSize"
            | PolicyRefusal.AttributeMissing(_, _, a, _) -> RemedyAction.SupplyAttribute a
            | PolicyRefusal.PolicyUnwrappable _ ->
                RemedyAction.RewritePipeline "use an inner join along a declared relation"
            | PolicyRefusal.RowCeilingUndeclared _ -> RemedyAction.DeclareModelLimit "maxRows"
            | PolicyRefusal.TimeoutUndeclared _ -> RemedyAction.DeclareModelLimit "timeoutSeconds"
            | PolicyRefusal.LimitMissing ceiling -> RemedyAction.AddLimit ceiling
            | PolicyRefusal.LimitUnbound(_, p) -> RemedyAction.BindParameter p
            | PolicyRefusal.LimitAboveCeiling(_, _, ceiling) -> RemedyAction.AddLimit ceiling
            | PolicyRefusal.TooManyJoins _ -> RemedyAction.RewritePipeline "reduce the number of joins"
            | PolicyRefusal.TooManyGroupKeys _ -> RemedyAction.RewritePipeline "reduce the number of grouping keys"
            | PolicyRefusal.ExpressionTooLarge(ExprSite.Step _, _) ->
                RemedyAction.RewritePipeline "split the expression across Derive steps within the expression bounds"
            | PolicyRefusal.ExpressionTooLarge(ExprSite.RowPolicy _, _) ->
                RemedyAction.RewritePipeline "do not bring in the table whose row policy exceeds the expression bounds"

        { Code = c
          Action = action
          Summary = s }
