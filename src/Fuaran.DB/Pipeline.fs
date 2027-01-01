namespace Fuaran.DB

open Fuaran.Core
open Fuaran.Compute

/// Why a pipeline is refused against a model — each case names what the model does hold.
[<RequireQualifiedAccess>]
type PipelineRefusal =
    /// A step reads a column the rows reaching it do not carry. `members` is the walked column
    /// set at that step: the model's columns, as renamed, derived and aggregated by the steps
    /// before it.
    | UnknownColumn of step: int * column: string * members: string list
    /// A source names a table the model does not hold.
    | UnknownTable of step: int * table: string * tables: string list
    /// A join between tables the model does not relate on those keys. `relations` names the
    /// relations the model declares for the joined table, as `left.col = right.col` pairs.
    | UnrelatedJoin of step: int * table: string * on: (string * string) list * relations: string list
    /// The walk lost the closed column set before this step read from it: a membership verdict
    /// needs an absence to be a fact, and an open set can only confirm. `reason` is the walk's.
    | OpenWalk of step: int * reason: string
    /// An embedded table, rather than a modelled source, is brought into the pipeline. The check
    /// is about what a source holds, and an embedded table is not held by one.
    | EmbeddedOperand of step: int
    /// A sort key is bound at run time; a request never chooses an identifier the model has not
    /// vouched for. Substitute the binding first and check the result.
    | UnboundSortKey of step: int * param: string
    /// The evaluator's unit check (Phase 2, over Compute's `DataFrame.resolveUnits`) refuses the
    /// step over the model's fields: `at` names what met (the step and expression, a join key, a
    /// set-operation column) and `left` / `right` the two units, as their canonical text. A column
    /// the model states no unit for is unconstrained and never refused.
    | UnitMismatch of step: int * at: string * left: string * right: string
    /// A grouped operand's own pipeline is refused against the model (DECISIONS.md D16): `refusal`
    /// counts its steps within the operand, from 1.
    | Operand of operand: string * refusal: PipelineRefusal
    /// A grouped operand is named where it may not be: by a step other than a join, by a name the
    /// model's tables or another operand already hold, or over a pipeline that brings in a second
    /// source. `reason` says which.
    | OperandMisused of step: int * operand: string * reason: string
    /// A join key that carries no model column, so it matches no relation the model declares
    /// (DECISIONS.md D19): `resolved` says what the key resolved to — a derivation, an aggregate (a
    /// grouping that did not keep the column as a key), or a step after which no column carries one.
    | UnresolvedJoinKey of step: int * table: string * key: string * resolved: string
    /// An expression of the step is past `ExprBounds`, a depth of `maxDepth` or `maxNodes` nodes counted per
    /// path (DECISIONS.md D43). It is answered before the pipeline's first expression is read, so a pipeline
    /// carrying one is refused whole; a grouped operand's expression is placed at the step that joins it.
    | ExpressionTooLarge of step: int * bound: ExprBound
    /// A step of a kind this release does not admit, named by its wire tag (`lttb`, `envelopeBin`): no rule
    /// of the policy decides what it may read or return yet, so a pipeline carrying one is refused before its
    /// columns or their lineage are walked, and nothing of it is lowered (DECISIONS.md D50).
    | StepNotAdmitted of step: int * kind: string

/// A grouped operand (DECISIONS.md D16): a named sub-pipeline over one modelled table, which a `Join`
/// brings in as its right side by naming it, `Join(Ref name, on, kind)`. The transform algebra's
/// sources are a table or a name, so a sub-pipeline travels beside the pipeline that joins it, as
/// the reference evaluator's resolver would answer the name: by evaluating the operand's pipeline.
type Operand =
    {
        /// The name a join gives it. No table of the model may hold it.
        Name: string
        /// The model name of the one table it reads.
        Table: string
        /// Its pipeline over that table. It brings in no other source; it lowers with the join that
        /// names it when it ends in a grouping on the joined relation's keys.
        Pipeline: Transform list
    }

/// The grouped operands a pipeline joins.
[<RequireQualifiedAccess>]
module Operand =

    /// The operand `name` names, if any.
    let tryFind (name: string) (operands: Operand list) : Operand option =
        operands |> List.tryFind (fun o -> o.Name = name)

    /// `resolve` with every operand's name answered by the reference evaluator over the operand's
    /// pipeline as written, its table read through `resolve`, under the scalar bindings `env`. This
    /// is what an operand MEANS: a join to it is the reference's join to that table.
    let resolver
        (env: Map<string, Cell>)
        (operands: Operand list)
        (resolve: string -> Result<Table, EvalError>)
        : string -> Result<Table, EvalError> =
        fun name ->
            match tryFind name operands with
            | Some o ->
                resolve o.Table
                |> Result.bind (DataFrame.evalPipelineWithInEnvAsWritten resolve env o.Pipeline)
            | None -> resolve name

    /// The model column each output name of an operand's pipeline carries unchanged from its table,
    /// by model column name: followed through a projection's renames and a grouping's keys, where a
    /// derived, aggregated or windowed column carries none (DECISIONS.md D4.3's provenance, over a
    /// sub-pipeline).
    let provenance (columns: string list) (pipeline: Transform list) : Map<string, string> =
        let keep (keys: string list) (m: Map<string, string>) =
            keys
            |> List.choose (fun k -> Map.tryFind k m |> Option.map (fun c -> k, c))
            |> Map.ofList

        let step (m: Map<string, string>) (t: Transform) =
            match t with
            | Filter _
            | Sort _
            | Limit _
            | Distinct
            | Define _ -> m
            | Project pairs ->
                pairs
                |> List.choose (fun (src, out) -> Map.tryFind src m |> Option.map (fun c -> out, c))
                |> Map.ofList
            | Derive(name, _) -> Map.remove name m
            | Window spec -> Map.remove spec.As m
            | GroupBy(keys, _) -> keep keys m
            // A clustering's assignments are its input rows with `cluster` appended; its centres and
            // its summary, and a resampling's tables, keep the grouping keys as a grouping does
            // (DECISIONS.md D23).
            | KMeans spec ->
                match spec.Output with
                | KMeansOutput.Assignments -> Map.remove "cluster" m
                | KMeansOutput.Centres
                | KMeansOutput.Summary -> keep spec.GroupBy m
            | Bootstrap spec -> keep spec.GroupBy m
            | Join _
            | Union _
            | Intersect _
            | Except _
            | Pivot _
            | Unpivot _
            | Fit _
            | Predict _
            // Refused before it is walked (DECISIONS.md D50): nothing is vouched for through it.
            | Lttb _
            | EnvelopeBin _ -> Map.empty

        pipeline |> List.fold step (columns |> List.map (fun c -> c, c) |> Map.ofList)

/// The check of a transform pipeline against a dataset model
/// (`validator:Fuaran.DB.PipelineAgainstModel`). Default-deny: a table, column or join the model
/// does not name does not exist for a pipeline checked here. Pure; evaluates nothing.
module PipelineCheck =

    /// Step indices in refusals count from 1; step 0 is the pipeline's source.
    let private sourceStep = 0

    /// A refusal as one sentence.
    let rec describe (r: PipelineRefusal) : string =
        match r with
        | PipelineRefusal.Operand(o, inner) -> sprintf "in the grouped operand '%s', %s" o (describe inner)
        | PipelineRefusal.OperandMisused(s, o, reason) ->
            sprintf "step %d names the grouped operand '%s', which %s" s o reason
        | PipelineRefusal.UnknownColumn(s, c, members) ->
            sprintf
                "step %d reads column '%s', which is not a member; the members at that step are: %s"
                s
                c
                (String.concat ", " members)
        | PipelineRefusal.UnknownTable(s, t, tables) ->
            sprintf
                "step %d names table '%s', which the model does not hold; it holds: %s"
                s
                t
                (String.concat ", " tables)
        | PipelineRefusal.UnrelatedJoin(s, t, on, relations) ->
            sprintf
                "step %d joins table '%s' on %s, a relation the model does not declare; it declares: %s"
                s
                t
                (on |> List.map (fun (a, b) -> a + " = " + b) |> String.concat ", ")
                (if List.isEmpty relations then
                     "none for that table"
                 else
                     String.concat "; " relations)
        | PipelineRefusal.UnresolvedJoinKey(s, t, key, resolved) ->
            sprintf
                "step %d joins table '%s' on key '%s', which %s; a key matches a declared relation only while it carries the model column it came from"
                s
                t
                key
                resolved
        | PipelineRefusal.OpenWalk(s, reason) ->
            sprintf "step %d reads from a column set the walk cannot close: %s" s reason
        | PipelineRefusal.EmbeddedOperand s -> sprintf "step %d brings in an embedded table, not a modelled source" s
        | PipelineRefusal.UnboundSortKey(s, p) ->
            sprintf "step %d sorts by param '%s', bound at run time; substitute it and check again" s p
        | PipelineRefusal.UnitMismatch(s, at, l, r) ->
            sprintf "step %d: unit mismatch in %s: %s against %s; convert one side explicitly" s at l r
        | PipelineRefusal.ExpressionTooLarge(s, b) -> sprintf "step %d carries an expression %s" s (ExprBounds.past b)
        | PipelineRefusal.StepNotAdmitted(s, kind) ->
            sprintf "step %d is a '%s' step, which this release does not admit: no policy rule decides it yet" s kind

    /// Stable code identifying the pipeline refusal case.
    let rec code (r: PipelineRefusal) : string =
        match r with
        | PipelineRefusal.UnknownColumn _ -> "FDB-PIPE-UNKNOWN-COLUMN"
        | PipelineRefusal.UnknownTable _ -> "FDB-PIPE-UNKNOWN-TABLE"
        | PipelineRefusal.UnrelatedJoin _ -> "FDB-PIPE-UNRELATED-JOIN"
        | PipelineRefusal.OpenWalk _ -> "FDB-PIPE-OPEN-WALK"
        | PipelineRefusal.EmbeddedOperand _ -> "FDB-PIPE-EMBEDDED-OPERAND"
        | PipelineRefusal.UnboundSortKey _ -> "FDB-PIPE-UNBOUND-SORT-KEY"
        | PipelineRefusal.UnitMismatch _ -> "FDB-PIPE-UNIT-MISMATCH"
        | PipelineRefusal.Operand(_, inner) -> code inner
        | PipelineRefusal.OperandMisused _ -> "FDB-PIPE-OPERAND-MISUSED"
        | PipelineRefusal.UnresolvedJoinKey _ -> "FDB-PIPE-UNRESOLVED-JOIN-KEY"
        | PipelineRefusal.ExpressionTooLarge _ -> "FDB-PIPE-EXPR-BOUND"
        | PipelineRefusal.StepNotAdmitted _ -> "FDB-PIPE-STEP-NOT-ADMITTED"

    /// Structured, machine-actionable remedy payload for a pipeline refusal.
    let rec remedy (r: PipelineRefusal) : RefusalRemedy =
        match r with
        | PipelineRefusal.Operand(_, inner) -> remedy inner
        | PipelineRefusal.UnknownColumn(_, c, members) ->
            { Code = code r
              Action = RemedyAction.ChooseFrom("column", members)
              Summary = sprintf "replace unknown column '%s' with one of the available columns" c }
        | PipelineRefusal.UnknownTable(_, t, tables) ->
            { Code = code r
              Action = RemedyAction.ChooseFrom("table", tables)
              Summary = sprintf "replace unknown table '%s' with one of the model's declared tables" t }
        | PipelineRefusal.UnrelatedJoin(_, t, _, relations) ->
            { Code = code r
              Action = RemedyAction.ChooseFrom("relation", relations)
              Summary = sprintf "join table '%s' on one of the relations declared by the model" t }
        | PipelineRefusal.OpenWalk(_, reason) ->
            { Code = code r
              Action = RemedyAction.RewritePipeline reason
              Summary = sprintf "project or constrain columns explicitly so the schema walk stays closed (%s)" reason }
        | PipelineRefusal.EmbeddedOperand _ ->
            { Code = code r
              Action = RemedyAction.RewritePipeline "use a modelled table Ref source rather than an Embedded table"
              Summary = "replace the embedded table operand with a modelled table reference" }
        | PipelineRefusal.UnboundSortKey(_, p) ->
            { Code = code r
              Action = RemedyAction.BindParameter p
              Summary = sprintf "substitute parameter '%s' for the sort key before checking" p }
        | PipelineRefusal.UnitMismatch(_, at, l, rUnit) ->
            { Code = code r
              Action = RemedyAction.RewritePipeline(sprintf "convert %s explicitly between %s and %s" at l rUnit)
              Summary = sprintf "convert one side of %s explicitly (%s vs %s)" at l rUnit }
        | PipelineRefusal.OperandMisused(_, o, reason) ->
            { Code = code r
              Action = RemedyAction.RewritePipeline reason
              Summary = sprintf "fix grouped operand '%s' usage: %s" o reason }
        | PipelineRefusal.UnresolvedJoinKey(_, t, key, resolved) ->
            { Code = code r
              Action = RemedyAction.RewritePipeline(sprintf "join '%s' on an unmodified model key column" t)
              Summary = sprintf "use an unmodified model column as join key '%s' on '%s' (%s)" key t resolved }
        | PipelineRefusal.ExpressionTooLarge(s, _) ->
            { Code = code r
              Action =
                RemedyAction.RewritePipeline "split the expression across Derive steps within the expression bounds"
              Summary =
                sprintf
                    "split the expression of step %d across Derive steps, at most %d levels deep and %d nodes"
                    s
                    ExprBounds.maxDepth
                    ExprBounds.maxNodes }
        | PipelineRefusal.StepNotAdmitted(s, kind) ->
            { Code = code r
              Action = RemedyAction.RewritePipeline(sprintf "remove the '%s' step" kind)
              Summary = sprintf "remove the '%s' step at step %d, and run it over the answer's rows instead" kind s }

    /// A declared relation as the column-name pairs a pipeline would write, oriented so the
    /// joined (right) table is `right`. `None` when the relation does not involve `right` and
    /// `left`, or names a column the model does not hold.
    let private oriented
        (root: ModelNode)
        (left: string)
        (right: string)
        (j: JoinSpec)
        : (string * string) list option =
        let name (colId: string) =
            Model.tryColumn colId root |> Option.map (fun (_, c) -> c.Name)

        let pairs (flip: bool) =
            j.On
            |> List.map (fun (l, r) ->
                match name l, name r with
                | Some a, Some b -> Some(if flip then (b, a) else (a, b))
                | _ -> None)
            |> fun xs ->
                if xs |> List.forall Option.isSome then
                    Some(xs |> List.choose id)
                else
                    None

        if j.Left = left && j.Right = right then pairs false
        elif j.Left = right && j.Right = left then pairs true
        else None

    let private tableNames (root: ModelNode) =
        Model.tables root |> List.map (fun (_, t) -> t.Name)

    /// What each column name reaching a step resolved to (DECISIONS.md D19): the model column it carries
    /// unchanged, as `(table id, column id)`, or what took the model column away. A name the map does not
    /// hold resolves to `Otherwise`.
    type private Lineage =
        { Columns: Map<string, Result<string * string, string>>
          Otherwise: string }

    [<RequireQualifiedAccess>]
    module private Lineage =

        /// The columns of a modelled table, each carrying itself.
        let ofTable (node: ModelNode) : (string * Result<string * string, string>) list =
            Model.columns node |> List.map (fun (c, spec) -> spec.Name, Ok(node.Id, c.Id))

        let start (node: ModelNode) : Lineage =
            { Columns = ofTable node |> Map.ofList
              Otherwise = "carries no model column" }

        let resolve (l: Lineage) (name: string) : Result<string * string, string> =
            match Map.tryFind name l.Columns with
            | Some r -> r
            | None -> Error l.Otherwise

        let private keep (names: string list) (l: Lineage) : Map<string, Result<string * string, string>> =
            names |> List.map (fun n -> n, resolve l n) |> Map.ofList

        /// The lineage after one step. `right` is what a join brings in, each name as the joined rows
        /// carry it (`left` the names before the join, so right names colliding with left ones take
        /// `DataFrame.joinRightNames`: `_right`, `_right_2`, ...).
        let step
            (step: int)
            (left: string list)
            (right: (string * Result<string * string, string>) list)
            (l: Lineage)
            (t: Transform)
            : Lineage =
            match t with
            | Filter _
            | Sort _
            | Limit _
            | Distinct
            | Define _
            // The rows an intersection or a difference keeps are the left side's own.
            | Intersect _
            | Except _ -> l
            | Project pairs ->
                { l with
                    Columns = pairs |> List.map (fun (src, out) -> out, resolve l src) |> Map.ofList }
            | Derive(name, _) ->
                { l with
                    Columns = Map.add name (Error(sprintf "is derived at step %d" step)) l.Columns }
            | Window spec ->
                { l with
                    Columns = Map.add spec.As (Error(sprintf "is a window's output at step %d" step)) l.Columns }
            | GroupBy(keys, aggs) ->
                let aggregated =
                    aggs
                    |> List.map (fun a ->
                        a.Name,
                        Error(
                            sprintf
                                "is the aggregate %A of '%s' at step %d, where the grouping keeps %s as its keys"
                                a.Fn
                                a.Of
                                step
                                (if List.isEmpty keys then
                                     "nothing"
                                 else
                                     keys |> List.map (sprintf "'%s'") |> String.concat ", ")
                        ))

                { Columns = Map.fold (fun m k v -> Map.add k v m) (keep keys l) (Map.ofList aggregated)
                  Otherwise = sprintf "was dropped by the grouping at step %d" step }
            | Join(_, _, kind) ->
                match kind with
                | Semi
                | Anti -> l
                | Inner
                | Left
                | Right
                | Outer ->
                    let rightNamed = DataFrame.joinRightNames left (right |> List.map fst)

                    { l with
                        Columns =
                            List.zip rightNamed right
                            |> List.fold (fun m (named, (_, r)) -> Map.add named r m) l.Columns }
            | Union _ ->
                { Columns = Map.empty
                  Otherwise = sprintf "comes through the union at step %d, whose rows are two sources' rows" step }
            | Pivot spec ->
                { Columns = keep spec.Index l
                  Otherwise = sprintf "is a pivoted column at step %d" step }
            | Unpivot(ids, _) ->
                { Columns = keep ids l
                  Otherwise = sprintf "is an unpivoted column at step %d" step }
            | Fit _
            | Predict _ ->
                { Columns = Map.empty
                  Otherwise = sprintf "comes through the model step at step %d" step }
            // A clustering's assignments are its input rows with `cluster` appended. Its centres and its
            // summary, and a resampling's tables, keep the grouping keys as a grouping does, and every
            // other column they state is computed (DECISIONS.md D23).
            | KMeans spec ->
                match spec.Output with
                | KMeansOutput.Assignments ->
                    { l with
                        Columns =
                            Map.add "cluster" (Error(sprintf "is a clustering's output at step %d" step)) l.Columns }
                | KMeansOutput.Centres
                | KMeansOutput.Summary ->
                    { Columns = keep spec.GroupBy l
                      Otherwise = sprintf "comes through the clustering at step %d, which keeps only its keys" step }
            | Bootstrap spec ->
                { Columns = keep spec.GroupBy l
                  Otherwise = sprintf "comes through the resampling at step %d, which keeps only its keys" step }
            // Refused before it is walked (DECISIONS.md D50): no column resolves through it.
            | Lttb _
            | EnvelopeBin _ ->
                { Columns = Map.empty
                  Otherwise =
                    sprintf "comes through the %s step at step %d, which is not admitted" (Transform.verbName t) step }

    type private Walk =
        {
            Knowledge: SchemaKnowledge
            /// The ids of the tables whose rows the pipeline has brought in so far.
            Tables: string list
            /// What each column name resolves to (DECISIONS.md D19).
            Lineage: Lineage
        }

    /// Does the model declare a relation between one left table and `right` (a table id) on exactly
    /// these pairs of `(left table id, left column id)` and right column id, in either orientation?
    let private declaredOn (root: ModelNode) (right: string) (pairs: ((string * string) * string) list) : bool =
        match pairs |> List.map (fun ((t, _), _) -> t) |> List.distinct with
        | [ left ] ->
            let wanted = pairs |> List.map (fun ((_, l), r) -> l, r) |> Set.ofList

            Model.joins root
            |> List.exists (fun (_, j) ->
                (j.Left = left && j.Right = right && Set.ofList j.On = wanted)
                || (j.Left = right
                    && j.Right = left
                    && Set.ofList (j.On |> List.map (fun (a, c) -> c, a)) = wanted))
        | _ -> false

    /// The relations the model declares between the tables brought in so far and `right` (a table
    /// id), as the pairs a pipeline would write: what an `UnrelatedJoin` names.
    let private offered (root: ModelNode) (walk: Walk) (right: string) : string list =
        Model.joins root
        |> List.choose (fun (_, j) -> walk.Tables |> List.tryPick (fun left -> oriented root left right j))
        |> List.map (fun pairs -> pairs |> List.map (fun (a, b) -> a + " = " + b) |> String.concat ", ")

    /// The id of the column a table names `name`.
    let private columnId (table: ModelNode) (name: string) : string option =
        Model.columns table
        |> List.tryFind (fun (_, spec) -> spec.Name = name)
        |> Option.map (fun (c, _) -> c.Id)

    /// The join's left keys resolved through the walk's lineage, or the first that carries no model
    /// column, refused naming what it resolved to.
    let private resolveLeft
        (step: int)
        (table: string)
        (walk: Walk)
        (on: (string * string) list)
        : Result<(string * string) list, PipelineRefusal> =
        on
        |> List.fold
            (fun acc (l, _) ->
                acc
                |> Result.bind (fun found ->
                    match Lineage.resolve walk.Lineage l with
                    | Ok c -> Ok(found @ [ c ])
                    | Error why -> Error(PipelineRefusal.UnresolvedJoinKey(step, table, l, why))))
            (Ok [])

    let private membersAt (k: SchemaKnowledge) = SchemaWalk.names k

    /// Every read of one step, checked against the knowledge reaching it.
    let private checkReads (step: int) (reads: string list) (k: SchemaKnowledge) : PipelineRefusal option =
        if List.isEmpty reads then
            None
        else
            match k with
            | SchemaKnowledge.AtLeast(_, reason) -> Some(PipelineRefusal.OpenWalk(step, reason))
            | SchemaKnowledge.Closed _ ->
                reads
                |> List.tryFind (fun c -> not (SchemaWalk.has c k))
                |> Option.map (fun c -> PipelineRefusal.UnknownColumn(step, c, membersAt k))

    /// The fields the knowledge reaching a step states, each with its unit — what the evaluator's
    /// unit check reads. An undecided type stands in as a string: the check reads units, not types.
    let private fieldsAt (k: SchemaKnowledge) : Schema =
        SchemaWalk.columns k |> List.map (ColumnKnowledge.toFieldAs StringType)

    /// Two stated units must be one unit where two columns meet as one (a join key, a set
    /// operation's column pair); an unconstrained side matches anything — the evaluator's rule.
    let private unitsMeet (step: int) (at: string) (l: UnitOfMeasure option) (r: UnitOfMeasure option) =
        match l, r with
        | Some lu, Some ru when Unit.render lu <> Unit.render ru ->
            Some(PipelineRefusal.UnitMismatch(step, at, Unit.render lu, Unit.render ru))
        | _ -> None

    /// The evaluator's unit check over one step, decided over the model's fields before any row:
    /// a filter's predicate and a derive's expression through `DataFrame.resolveUnits`, a join's
    /// key pairs and a set operation's column pairs by the comparison's rule.
    let private checkUnits
        (step: int)
        (t: Transform)
        (k: SchemaKnowledge)
        (operand: (ModelNode * TableSpec) option)
        : PipelineRefusal option =
        let resolve (what: string) (e: ColExpr) =
            match DataFrame.resolveUnits what (fieldsAt k) e with
            | Ok _ -> None
            | Error(UnitMismatch(at, _, l, r)) -> Some(PipelineRefusal.UnitMismatch(step, at, l, r))
            | Error other -> Some(PipelineRefusal.UnitMismatch(step, DataFrame.errorString other, "", ""))

        let operandUnit (c: string) =
            operand
            |> Option.bind (fun (n, _) -> Model.schemaOf n |> List.tryFind (fun f -> f.Name = c))
            |> Option.bind _.Unit

        match t with
        | Filter p -> resolve "filter" p
        | Derive(name, e) -> resolve ("derive '" + name + "'") e
        | Join(_, on, _) ->
            on
            |> List.tryPick (fun (l, r) ->
                unitsMeet step ("join key '" + l + "' = '" + r + "'") (SchemaWalk.unitOf l k) (operandUnit r))
        | Union _
        | Intersect _
        | Except _ ->
            match operand with
            | None -> None
            | Some(n, _) ->
                // Columns pair by position; a width mismatch is the evaluator's shape refusal, not a
                // unit's, so only equal widths are paired here.
                let left = SchemaWalk.columns k
                let right = Model.schemaOf n

                if List.length left <> List.length right then
                    None
                else
                    List.zip left right
                    |> List.tryPick (fun (l, r) -> unitsMeet step ("set column '" + l.Name + "'") l.Unit r.Unit)
        // A fit's and a prediction's terms and offset, and a clustering's features, are unit-checked as a
        // derive's expression is, under the evaluator's own labels; a prediction's are evaluated over the
        // rows reaching it.
        | Fit spec ->
            (spec.Predictors |> List.map (fun (n, e) -> "fit term '" + n + "'", e))
            @ (spec.Offset |> Option.map (fun e -> "fit offset", e) |> Option.toList)
            |> List.tryPick (fun (what, e) -> resolve what e)
        | Predict spec ->
            (spec.Fit.Predictors |> List.map (fun (n, e) -> "predict term '" + n + "'", e))
            @ (spec.Fit.Offset |> Option.map (fun e -> "predict offset", e) |> Option.toList)
            |> List.tryPick (fun (what, e) -> resolve what e)
        | KMeans spec ->
            spec.Features
            |> List.tryPick (fun (n, e) -> resolve ("kmeans feature '" + n + "'") e)
        | Lttb _
        | EnvelopeBin _ -> Some(PipelineRefusal.StepNotAdmitted(step, Transform.verbName t))
        // A resampling reads its aggregates' inputs by name, as a grouping does.
        | Bootstrap _
        | Project _
        | GroupBy _
        | Window _
        | Pivot _
        | Unpivot _
        | Sort _
        | Distinct
        | Limit _
        | Define _ -> None

    /// The modelled table an operand names, or why it is refused.
    let private operandTable
        (root: ModelNode)
        (step: int)
        (source: DataSource)
        : Result<ModelNode * TableSpec, PipelineRefusal> =
        match source with
        | Embedded _ -> Error(PipelineRefusal.EmbeddedOperand step)
        | Ref name ->
            match Model.tryTable name root with
            | Some t -> Ok t
            | None -> Error(PipelineRefusal.UnknownTable(step, name, tableNames root))

    /// What the walk knows of a source as a schema: `None` when it cannot name every column's type.
    let private schemaOfKnowledge (k: SchemaKnowledge) : Schema option =
        let fields = SchemaWalk.columns k |> List.map ColumnKnowledge.toField

        if List.forall Option.isSome fields then
            Some(List.choose id fields)
        else
            None

    /// A join to a grouped operand (DECISIONS.md D16): the operand's pipeline checked against the model
    /// as any pipeline over its table is, then the join's keys along a relation the model declares
    /// between the left side's tables and the operand's table, each right key followed through the
    /// operand's renames and grouping to the model column it carries.
    let private checkOperandStep
        (root: ModelNode)
        (sources: string -> Schema option)
        (operands: Operand list)
        (checkOver: DataSource -> Transform list -> Result<SchemaKnowledge, PipelineRefusal>)
        (walk: Walk)
        (step: int, t: Transform)
        (o: Operand)
        : Result<Walk, PipelineRefusal> =
        let misused (why: string) =
            Error(PipelineRefusal.OperandMisused(step, o.Name, why))

        match t with
        | Join(_, on, _) ->
            if Option.isSome (Model.tryTable o.Name root) then
                misused "shares its name with a table of the model"
            elif operands |> List.filter (fun x -> x.Name = o.Name) |> List.length > 1 then
                misused "more than one operand is named"
            else
                match checkReads step (on |> List.map fst) walk.Knowledge with
                | Some r -> Error r
                | None ->
                    match Model.tryTable o.Table root with
                    | None ->
                        Error(
                            PipelineRefusal.Operand(
                                o.Name,
                                PipelineRefusal.UnknownTable(sourceStep, o.Table, tableNames root)
                            )
                        )
                    | Some(node, _) ->
                        match
                            o.Pipeline
                            |> List.indexed
                            |> List.tryFind (fun (_, s) -> Option.isSome (Reads.operandOf s))
                        with
                        | Some(i, _) ->
                            misused (
                                sprintf
                                    "brings in a second source at its step %d, where an operand reads one table"
                                    (i + 1)
                            )
                        | None ->
                            checkOver (Ref o.Table) o.Pipeline
                            |> Result.mapError (fun e -> PipelineRefusal.Operand(o.Name, e))
                            |> Result.bind (fun out ->
                                let members = SchemaWalk.names out

                                match on |> List.tryFind (fun (_, r) -> not (List.contains r members)) with
                                | Some(_, r) -> Error(PipelineRefusal.UnknownColumn(step, r, members))
                                | None ->
                                    let carried =
                                        Operand.provenance (Model.schemaOf node |> List.map _.Name) o.Pipeline

                                    // Each output name of the operand, resolved to its table's model
                                    // column where it carries one unchanged.
                                    let rightLineage =
                                        members
                                        |> List.map (fun n ->
                                            n,
                                            match Map.tryFind n carried |> Option.bind (columnId node) with
                                            | Some c -> Ok(node.Id, c)
                                            | None ->
                                                Error(sprintf "is computed inside the grouped operand '%s'" o.Name))

                                    let declared =
                                        resolveLeft step o.Name walk on
                                        |> Result.map (fun lefts ->
                                            let rights =
                                                on
                                                |> List.map (fun (_, r) ->
                                                    Map.tryFind r carried |> Option.bind (columnId node))

                                            rights |> List.forall Option.isSome
                                            && declaredOn
                                                root
                                                node.Id
                                                (List.zip lefts (rights |> List.map Option.get)))

                                    match declared with
                                    | Error refusal -> Error refusal
                                    | Ok false ->
                                        Error(
                                            PipelineRefusal.UnrelatedJoin(step, o.Name, on, offered root walk node.Id)
                                        )
                                    | Ok true ->
                                        match
                                            on
                                            |> List.tryPick (fun (l, r) ->
                                                unitsMeet
                                                    step
                                                    ("join key '" + l + "' = '" + r + "'")
                                                    (SchemaWalk.unitOf l walk.Knowledge)
                                                    (SchemaWalk.unitOf r out))
                                        with
                                        | Some r -> Error r
                                        | None ->
                                            let joined (name: string) =
                                                if name = o.Name then
                                                    schemaOfKnowledge out
                                                else
                                                    sources name

                                            Ok
                                                { walk with
                                                    Knowledge = SchemaWalk.ofTransform joined walk.Knowledge t
                                                    Lineage =
                                                        Lineage.step
                                                            step
                                                            (SchemaWalk.names walk.Knowledge)
                                                            rightLineage
                                                            walk.Lineage
                                                            t })
        | _ -> misused "only a join may bring in"

    let private checkStep
        (root: ModelNode)
        (sources: string -> Schema option)
        (walk: Walk)
        (step: int, t: Transform)
        : Result<Walk, PipelineRefusal> =
        let reads =
            Reads.ofStep t
            |> Result.mapError (fun p -> PipelineRefusal.UnboundSortKey(step, p))

        let operand =
            match Reads.operandOf t with
            | None -> Ok None
            | Some source -> operandTable root step source |> Result.map Some

        match reads, operand with
        | Error r, _
        | _, Error r -> Error r
        | Ok reads, Ok operand ->
            match checkReads step reads walk.Knowledge with
            | Some r -> Error r
            | None ->
                let joinCheck =
                    match t, operand with
                    | Join(_, on, _), Some(rightNode, rightSpec) ->
                        let rightMembers = Model.schemaOf rightNode |> List.map _.Name

                        match on |> List.tryFind (fun (_, r) -> not (List.contains r rightMembers)) with
                        | Some(_, r) -> Error(PipelineRefusal.UnknownColumn(step, r, rightMembers))
                        | None ->
                            // Each left key is followed to the model column it came from (DECISIONS.md
                            // D19); the right keys name the joined table's own columns.
                            // Every right key is a member of the joined table, checked above.
                            let rights = on |> List.map (snd >> columnId rightNode >> Option.get)

                            resolveLeft step rightSpec.Name walk on
                            |> Result.bind (fun lefts ->
                                if declaredOn root rightNode.Id (List.zip lefts rights) then
                                    Ok()
                                else
                                    Error(
                                        PipelineRefusal.UnrelatedJoin(
                                            step,
                                            rightSpec.Name,
                                            on,
                                            offered root walk rightNode.Id
                                        )
                                    ))
                    // A prediction's model source must carry every column the prediction reads from it.
                    | Predict spec, Some(modelNode, _) ->
                        let modelMembers = Model.schemaOf modelNode |> List.map _.Name

                        match
                            Reads.ofPredictModel spec
                            |> List.tryFind (fun c -> not (List.contains c modelMembers))
                        with
                        | Some c -> Error(PipelineRefusal.UnknownColumn(step, c, modelMembers))
                        | None -> Ok()
                    | _ -> Ok()

                joinCheck
                |> Result.bind (fun () ->
                    match checkUnits step t walk.Knowledge operand with
                    | Some r -> Error r
                    | None -> Ok())
                |> Result.map (fun () ->
                    let right =
                        match t, operand with
                        | Join _, Some(n, _) -> Lineage.ofTable n
                        | _ -> []

                    { Knowledge = SchemaWalk.ofTransform sources walk.Knowledge t
                      Lineage = Lineage.step step (SchemaWalk.names walk.Knowledge) right walk.Lineage t
                      Tables =
                        match operand with
                        | Some(n, _) when not (List.contains n.Id walk.Tables) -> walk.Tables @ [ n.Id ]
                        | Some _
                        | None -> walk.Tables })

    /// Every expression of the pipeline within `ExprBounds` (DECISIONS.md D35, D43): each written step's, and
    /// each grouped operand's, at the step that brings it in, counted from 1. `Error` carries that step and the
    /// ceiling the first expression crossed. It is the one walk of the bound over a pipeline: the pipeline
    /// check, admission and template registration each run it before the first walk that recurses through an
    /// expression whole. A step's own expressions are held by `Reads.pastBounds`; this adds only the operand's.
    let internal withinBounds (operands: Operand list) (pipeline: Transform list) : Result<unit, int * ExprBound> =
        let operandExprs (step: Transform) =
            match Reads.operandOf step with
            | Some(Ref name) ->
                Operand.tryFind name operands
                |> Option.map (fun o -> o.Pipeline |> List.collect Reads.exprsOf)
                |> Option.defaultValue []
            | Some(Embedded _)
            | None -> []

        pipeline
        |> List.indexed
        |> List.tryPick (fun (i, step) ->
            match Reads.pastBounds [ step ] with
            | Some(_, bound) -> Some(i + 1, bound)
            | None ->
                match ExprBounds.checkAll (operandExprs step) with
                | Error bound -> Some(i + 1, bound)
                | Ok() -> None)
        |> function
            | Some refusal -> Error refusal
            | None -> Ok()

    /// Is this a step no rule of the policy decides yet (DECISIONS.md D50)? Closed over the evaluator's
    /// `Transform`, so a step the evaluator gains later is admitted or refused here or this does not build.
    let private notAdmitted (step: Transform) : bool =
        match step with
        | Lttb _
        | EnvelopeBin _ -> true
        | Filter _
        | Project _
        | Derive _
        | GroupBy _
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
        | Bootstrap _ -> false

    /// The first step this release does not admit, of `pipeline` or of a grouped operand it brings in, as
    /// its refusal: by the step's own place, and by the operand's name where it is inside one.
    let private firstNotAdmitted (operands: Operand list) (pipeline: Transform list) : PipelineRefusal option =
        let firstOf (steps: Transform list) =
            steps
            |> List.tryFindIndex notAdmitted
            |> Option.map (fun i -> PipelineRefusal.StepNotAdmitted(i + 1, Transform.verbName steps[i]))

        match firstOf pipeline with
        | Some refusal -> Some refusal
        | None ->
            pipeline
            |> List.tryPick (fun step ->
                match Reads.operandOf step with
                | Some(Ref name) ->
                    Operand.tryFind name operands
                    |> Option.bind (fun o ->
                        firstOf o.Pipeline |> Option.map (fun r -> PipelineRefusal.Operand(o.Name, r)))
                | Some(Embedded _)
                | None -> None)

    let rec private walk
        (model: ModelNode)
        (operands: Operand list)
        (source: DataSource)
        (pipeline: Transform list)
        : Result<SchemaKnowledge, PipelineRefusal> =
        let sources = SchemaWalk.ofMap (Model.schemas model)

        let step (w: Walk) (i: int, t: Transform) =
            let named =
                match Reads.operandOf t with
                | Some(Ref name) -> Operand.tryFind name operands
                | Some(Embedded _)
                | None -> None

            match named with
            | Some o -> checkOperandStep model sources operands (walk model []) w (i, t) o
            | None -> checkStep model sources w (i, t)

        operandTable model sourceStep source
        |> Result.bind (fun (n, _) ->
            let start =
                { Knowledge = SchemaWalk.ofSource sources source
                  Tables = [ n.Id ]
                  Lineage = Lineage.start n }

            pipeline
            |> List.mapi (fun i t -> i + 1, t)
            |> List.fold (fun acc st -> acc |> Result.bind (fun w -> step w st)) (Ok start)
            |> Result.map _.Knowledge)

    /// Check `pipeline` over `source` against `model`, its joins bringing in `operands` by name
    /// (DECISIONS.md D16). `Ok` carries the walked output knowledge; `Error` the first refusal, in
    /// step order, except that an expression past `ExprBounds` anywhere in the pipeline or its operands is
    /// refused first, as `ExpressionTooLarge`, before any expression is read (DECISIONS.md D43), and then a
    /// step this release does not admit, as `StepNotAdmitted`, before any column is (D50). Nothing is
    /// lowered or evaluated.
    let checkWith
        (model: ModelNode)
        (operands: Operand list)
        (source: DataSource)
        (pipeline: Transform list)
        : Result<SchemaKnowledge, PipelineRefusal> =
        withinBounds operands pipeline
        |> Result.mapError PipelineRefusal.ExpressionTooLarge
        |> Result.bind (fun () ->
            match firstNotAdmitted operands pipeline with
            | Some refusal -> Error refusal
            | None -> walk model operands source pipeline)

    /// Check `pipeline` over `source` against `model`, with no grouped operand: `checkWith` over none.
    let check
        (model: ModelNode)
        (source: DataSource)
        (pipeline: Transform list)
        : Result<SchemaKnowledge, PipelineRefusal> =
        checkWith model [] source pipeline
