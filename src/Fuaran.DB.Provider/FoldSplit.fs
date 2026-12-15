namespace Fuaran.DB.Provider

open Fuaran.Core
open Fuaran.Compute
open Fuaran.DB

/// What a pipeline is evaluated under: scalar parameters, list parameters, and a pinned clock. The
/// provider reads no clock of its own; a `Now` with none pinned does not lower (DECISIONS.md D4.5).
type Bindings =
    {
        /// Scalar parameters: `ColExpr.Param`, and the `Slot.Param`s of `Sort` and `Limit`.
        Params: Map<string, Cell>
        /// List parameters: `ColExpr.InParam`, and `ColExpr.InterpolateParam`'s knots.
        Lists: Map<string, Cell list>
        /// The pinned clock, read at most once per grain.
        Clock: ClockWitness option
    }

/// A grouped operand as the split planned it (DECISIONS.md D16).
type OperandPlan =
    {
        /// The name its join gives it.
        Name: string
        /// The model name of its table.
        Table: string
        /// The compute planner's report over its pipeline as admitted and bound: a row policy on its
        /// table is its first step, before its grouping.
        Plan: PlanReport
    }

/// What the fold split decided, and why (`explain`).
type SplitReport =
    {
        /// The compute planner's report over the pipeline as bound: what it read, the pipeline it
        /// planned, and every rewrite it applied or declined. The split reads `Plan.Planned`.
        Plan: PlanReport
        /// How many of the planned steps the statement carries, from the first.
        Lowered: int
        /// The rule that placed the boundary at step `Lowered + 1`, or `None` when every step lowered.
        Boundary: Refusal option
        /// Each grouped operand the pipeline's joins name, as planned.
        Operands: OperandPlan list
    }

/// A lowered pipeline: the statement for the prefix, the planned steps after it, and the report.
type Lowered =
    {
        /// The one statement the prefix lowers to.
        Statement: Statement
        /// The planned steps the reference evaluator runs over the statement's result, in order.
        Suffix: Transform list
        /// What was decided, and why.
        Split: SplitReport
        /// The grouped operands, bound: what a join to one in the suffix reads, by the reference.
        Operands: Operand list
    }

/// A read's answer (`FoldSplit.answer`, DECISIONS.md D36): the table, and whether the statement's rows
/// were cut at the admitted `MaxRows` and trimmed to it before the steps after the split ran over them.
type Answer =
    {
        /// The answer.
        Table: Table
        /// `Some MaxRows` when the statement returned more rows than its cap and the answer was read
        /// from the first `MaxRows` of them: every step after the split works row by row up to a
        /// closing limit the rows kept could fill, so the answer is one the whole result also gives.
        /// `None` when no row was cut.
        TrimmedAt: int option
    }

/// Why a statement's rows give no answer.
[<RequireQualifiedAccess>]
type Unanswered =
    /// The rows are not the statement's shape, or a cell is not its column's type.
    | Unreadable of ColumnError
    /// The rows were cut at the admitted `MaxRows`, and a step after the split reads across them.
    | RowCapReached of RowCapReached
    /// The steps after the split refused, in the reference evaluator.
    | Evaluation of EvalError

/// Bindings with nothing bound.
[<RequireQualifiedAccess>]
module Bindings =

    /// No parameters, no lists, no clock.
    let none: Bindings =
        { Params = Map.empty
          Lists = Map.empty
          Clock = None }

/// The fold split and the provider (`domain:Fuaran.DB.Provider.FoldSplit`): a PURE function from a
/// dataset model, a dialect, a pipeline over a modelled source and its bindings to one parameterised
/// statement and the steps that remain, or a named refusal. It opens no connection, reads no clock
/// and evaluates nothing.
///
/// The order is fixed (DECISIONS.md D4.2): the bindings are substituted, the compute planner plans
/// the bound pipeline over the source's model schema, and the split walks the PLANNED pipeline,
/// lowering the longest prefix every step of which lowers. The suffix is the rest of the planned
/// pipeline, which the reference evaluator runs over the statement's result.
[<RequireQualifiedAccess>]
module FoldSplit =

    /// The substitution itself, over a pipeline already held to `ExprBounds`: an admitted one (every expression
    /// of it was held by admission, DECISIONS.md D35), or one `bind` held.
    let private substitute (bindings: Bindings) (pipeline: Transform list) : Transform list =
        let bound =
            pipeline
            |> Transform.substitute bindings.Params
            |> Transform.substituteListParams bindings.Lists

        match bindings.Clock with
        | Some clock -> Transform.substituteNow clock bound
        | None -> bound

    /// The pipeline with its bindings substituted: scalar parameters and slots, list parameters,
    /// and the clock, pinned once per grain. What stays unbound stays a parameter, and refuses
    /// wherever it is evaluated, exactly as the reference refuses it.
    ///
    /// Compute's substitutions recurse once per path through each expression, so an expression past
    /// `ExprBounds` is refused first, with `ExprBoundsException`: the entry has no error channel (DECISIONS.md
    /// D44). Only the pipeline given is held, not what the substitution makes of it. A bound scalar is a literal
    /// where the parameter stood, a bound list is literal items beside the list's subject, a pinned clock is a
    /// literal, and a knot parameter's knots are data: no expression gains a level, and one gains nodes only as
    /// the items of a list the caller binds, so a bound on the input bounds the result's depth. A test pins it.
    let bind (bindings: Bindings) (pipeline: Transform list) : Transform list =
        Reads.require "FoldSplit.bind" pipeline
        substitute bindings pipeline

    let private sourceTable (model: ModelNode) (source: DataSource) : Result<ModelNode * TableSpec, Refusal> =
        match source with
        | Embedded _ -> Error Refusal.EmbeddedSource
        | Ref name ->
            match Model.tryTable name model with
            | None -> Error(Refusal.UnknownSource(name, Model.tables model |> List.map (fun (_, t) -> t.Name)))
            | Some(node, spec) ->
                let cols = Model.columns node

                if List.isEmpty cols then
                    Error(Refusal.EmptyRow 0)
                else
                    match
                        cols
                        |> List.map (fun (_, c) -> c.Name)
                        |> List.countBy id
                        |> List.tryFind (fun (_, n) -> n > 1)
                        |> Option.map fst
                    with
                    | Some dup -> Error(Refusal.RepeatedName(0, dup))
                    | None -> Ok(node, spec)

    /// Enforce an admitted `MaxRows` ceiling at the SQL boundary (DECISIONS.md D27, D36), answering
    /// the statement's form and its `RowCap`.
    /// - With nothing left after the split, the statement is capped at `MaxRows` exactly, and its rows
    ///   are the answer: the policy's bounding limit (at most `MaxRows`) lowered, so no row is cut.
    /// - With steps left, the statement asks for ONE row more than the cap (the sentinel), and its
    ///   `RowCap` is the cap: a result longer than `RowCap` was cut, and `answer` reads it as such.
    /// In both, a form that already ends in `Relation.Ordered` has its bound limit clamped to the
    /// statement's limit; any other form is wrapped in an unordered `Relation.Ordered(form, [], at,
    /// at + 1)`. When the sole remaining suffix step is a literal `Limit(n, offset)`, the wrap asks for
    /// no more than `max 0 n + max 0 offset` rows, unless the statement carries an int sum (`pending`,
    /// DECISIONS.md D47): every group's row must then be read, so it asks for the sentinel. At
    /// `Int32.MaxValue` the sentinel cannot be asked for, so the cap read is one less: a result of exactly
    /// `Int32.MaxValue` rows reads as cut.
    let private enforceMaxRows
        (dialect: Dialect)
        (maxRows: int option)
        (suffix: Transform list)
        (pending: PendingSum option)
        (built: Built)
        : Result<Built * int option, Refusal> =
        match maxRows with
        | None -> Ok(built, None)
        | Some rawCap ->
            let cap = max 0 rawCap

            let rowCap, asked =
                if List.isEmpty suffix then
                    None, cap
                else
                    let rowCap = min cap (System.Int32.MaxValue - 1)
                    Some rowCap, rowCap + 1

            match built.Relation with
            | Relation.Ordered(_, _, limitOrd, _) ->
                let clampedParams =
                    built.Params
                    |> List.mapi (fun i (cell, ty) ->
                        if i = limitOrd then
                            match cell with
                            | Int n when n > asked -> Int asked, ty
                            | _ -> cell, ty
                        else
                            cell, ty)

                Ok({ built with Params = clampedParams }, rowCap)
            | _ ->
                match dialect.Refuses(Construct.Parameter IntType) with
                | Some why -> Error(Refusal.DialectRefuses(0, Construct.Parameter IntType, why))
                | None ->
                    let sqlCap =
                        match suffix with
                        | [ Limit(Slot.Lit n, Slot.Lit offset) ] when Option.isNone pending ->
                            let need = int64 (max 0 n) + int64 (max 0 offset)
                            int (min (int64 asked) need)
                        | _ -> asked

                    let at = List.length built.Params

                    Ok(
                        { built with
                            Relation = Relation.Ordered(built.Relation, [], at, at + 1)
                            Params = built.Params @ [ Int sqlCap, IntType; Int 0, IntType ] },
                        rowCap
                    )

    let private lowerCore
        (model: ModelNode)
        (dialect: Dialect)
        (operands: Operand list)
        (source: DataSource)
        (pipeline: Transform list)
        (bindings: Bindings)
        (timeoutSeconds: int option)
        (maxRows: int option)
        : Result<Lowered, Refusal> =
        sourceTable model source
        |> Result.bind (fun (node, spec) ->
            let bound = substitute bindings pipeline
            let report = Plan.explain (Model.schemaOf node) bound

            // Each operand is bound and planned over its own table's schema, as a pipeline is.
            let operands =
                operands
                |> List.map (fun o ->
                    let o =
                        { o with
                            Pipeline = substitute bindings o.Pipeline }

                    let schema =
                        Model.tryTable o.Table model
                        |> Option.map (fst >> Model.schemaOf)
                        |> Option.defaultValue []

                    o, Plan.explain schema o.Pipeline)

            let relation, columns, next = Lowering.scan node spec 1

            let built, lowered, boundary =
                Lowering.walk
                    dialect
                    model
                    bindings.Params
                    (operands |> List.map (fun (o, plan) -> o, plan.Planned))
                    { Relation = relation
                      Columns = columns
                      Params = []
                      Next = next }
                    report.Planned

            let suffix = List.skip lowered report.Planned

            let pending =
                built.Columns
                |> List.tryPick (fun c ->
                    c.Pending |> Option.map (fun step -> { Column = c.Output.Name; Step = step }))

            enforceMaxRows dialect maxRows suffix pending built
            |> Result.map (fun (capped, rowCap) ->
                let form = capped.Relation

                { Statement =
                    { Text = Render.text dialect (capped.Params |> List.map snd) form
                      Parameters =
                        capped.Params
                        |> List.mapi (fun i (value, ty) ->
                            { Ordinal = i
                              Marker = dialect.ParameterMarker i
                              Value = value
                              Type = ty
                              DialectType = ParameterTypes.forValue dialect ty value })
                      Columns = Relation.outputs form
                      Form = form
                      TimeoutSeconds = timeoutSeconds
                      RowCap = rowCap
                      PendingSum = pending }
                  Suffix = suffix
                  Split =
                    { Plan = report
                      Lowered = lowered
                      Boundary = boundary
                      Operands =
                        operands
                        |> List.map (fun (o, plan) ->
                            { Name = o.Name
                              Table = o.Table
                              Plan = plan }) }
                  Operands = operands |> List.map fst }))

    /// Lower `pipeline` over `source` against `model` through `dialect`, with no policy: the
    /// placement laws' entry point, internal so that nothing outside this assembly lowers a pipeline
    /// the policy has not admitted (DECISIONS.md D5). `Error` only when no statement can be written
    /// at all (the source is embedded, unmodelled, or has no columns); otherwise the statement for the
    /// longest lowerable prefix of the planned pipeline, the steps left to run locally, and the rule
    /// that stopped the prefix.
    let internal lowerUnchecked
        (model: ModelNode)
        (dialect: Dialect)
        (operands: Operand list)
        (source: DataSource)
        (pipeline: Transform list)
        (bindings: Bindings)
        (timeoutSeconds: int option)
        : Result<Lowered, Refusal> =
        lowerCore model dialect operands source pipeline bindings timeoutSeconds None

    /// Lower an ADMITTED pipeline through `dialect`: the pipeline the policy rewrote, over its source,
    /// against its model, with the grouped operands it admitted, the statement carrying the admitted
    /// timeout and strictly capped at `admitted.Limits.MaxRows` at the SQL boundary (DECISIONS.md D27).
    /// A pipeline reaches a statement only through `Policy.admit` or `Policy.admitWith`, so an
    /// ungated read is not expressible (DECISIONS.md D5). `Error` only when no statement can be written
    /// at all (the source is embedded, unmodelled, or has no columns); otherwise the statement for the
    /// longest lowerable prefix of the planned pipeline, the steps left to run locally, and the rule that
    /// stopped the prefix.
    let lower (admitted: Admitted) (dialect: Dialect) (bindings: Bindings) : Result<Lowered, Refusal> =
        lowerCore
            admitted.Model
            dialect
            admitted.Operands
            admitted.Source
            admitted.Pipeline
            bindings
            (Some admitted.TimeoutSeconds)
            (Some admitted.Limits.MaxRows)

    /// The split alone: where the boundary falls in the admitted pipeline as planned, and the rule
    /// that put it there.
    let explain (admitted: Admitted) (dialect: Dialect) (bindings: Bindings) : Result<SplitReport, Refusal> =
        lower admitted dialect bindings |> Result.map _.Split

    /// The derives that lowered: each lowered `Derive` step's index (from 1, in the planned pipeline)
    /// and the column it computes in the statement (DECISIONS.md D15).
    let derived (report: SplitReport) : (int * string) list =
        report.Plan.Planned
        |> List.truncate report.Lowered
        |> List.indexed
        |> List.choose (fun (i, t) ->
            match t with
            | Derive(name, _) -> Some(i + 1, name)
            | _ -> None)

    /// The grouped operands joined in the statement: each lowered join's step (from 1, in the planned
    /// pipeline) and the operand's plan (DECISIONS.md D16).
    let joinedOperands (report: SplitReport) : (int * OperandPlan) list =
        report.Plan.Planned
        |> List.truncate report.Lowered
        |> List.indexed
        |> List.choose (fun (i, t) ->
            match t with
            | Join(Ref name, _, _) ->
                report.Operands
                |> List.tryFind (fun o -> o.Name = name)
                |> Option.map (fun o -> i + 1, o)
            | _ -> None)

    /// The local suffix: the planned steps after the boundary, which the reference evaluator runs over
    /// the statement's rows (DECISIONS.md D19). Empty when every planned step lowers. A consumer that
    /// needs the suffix to read only rows at the grain it returns asserts that no step here groups or
    /// joins.
    let suffix (report: SplitReport) : Transform list =
        report.Plan.Planned |> List.skip report.Lowered

    /// A planned step's verb, as `describe` names it.
    let private verb (t: Transform) : string =
        match t with
        | Filter _ -> "filter"
        | Project _ -> "project"
        | Derive(name, _) -> sprintf "derive '%s'" name
        | Join _ -> "join"
        | GroupBy _ -> "groupBy"
        | Sort _ -> "sort"
        | Limit _ -> "limit"
        | Pivot _ -> "pivot"
        | Unpivot _ -> "unpivot"
        | Window _ -> "window"
        | Distinct -> "distinct"
        | Union _ -> "union"
        | Intersect _ -> "intersect"
        | Except _ -> "except"
        | Define _ -> "define"
        | Fit _ -> "fit"
        | Predict _ -> "predict"
        | KMeans _ -> "kmeans"
        | Bootstrap _ -> "bootstrap"

    /// The split as sentences: what the planner rewrote, which steps lower, each derive and each grouped
    /// operand that lowered, where the boundary fell and why, and the local suffix it leaves.
    let describe (report: SplitReport) : string list =
        let planned = List.length report.Plan.Planned

        let rewrites =
            (report.Plan.Applied
             |> List.map (fun a -> sprintf "the planner applied %A at step %d: %s" a.Class (a.At + 1) a.Detail))
            @ (report.Plan.Declined
               |> List.map (fun d -> sprintf "the planner declined %A at step %d: %s" d.Class (d.At + 1) d.Reason))

        let lowered =
            if report.Lowered = 0 then
                "no step lowers: the statement reads the source table, and every planned step runs locally"
            else
                sprintf "steps 1 to %d of %d lower to one statement" report.Lowered planned

        let boundary =
            match report.Boundary with
            | None -> [ "every planned step lowers; nothing runs locally" ]
            | Some r ->
                [ sprintf "the boundary falls at step %d: %s" (Refusal.step r) (Refusal.describe r)
                  sprintf
                      "the local suffix is steps %d to %d, run over the statement's rows: %s"
                      (report.Lowered + 1)
                      planned
                      (suffix report |> List.map verb |> String.concat ", ") ]

        let derives =
            derived report
            |> List.map (fun (step, name) ->
                sprintf
                    "step %d derives the column '%s' in the statement, as a computed column of its select"
                    step
                    name)

        let operands =
            joinedOperands report
            |> List.map (fun (step, o) ->
                sprintf
                    "step %d joins the grouped operand '%s' as a derived table: its %d planned step(s) over table '%s' lower inside it, %s first"
                    step
                    o.Name
                    (List.length o.Plan.Planned)
                    o.Table
                    (match o.Plan.Planned with
                     | Filter _ :: _ -> "a filter"
                     | _ -> "no filter"))

        rewrites @ [ lowered ] @ derives @ operands @ boundary

    /// Run the suffix over the statement's result, in the reference evaluator, under the same
    /// bindings — the second half of the placement. The suffix is already bound, so the clock it
    /// was pinned with is the one the statement was lowered under. A join in the suffix to a grouped
    /// operand reads the operand as the reference does: its pipeline over its table, read through
    /// `resolve`.
    let finish
        (lowered: Lowered)
        (resolve: string -> Result<Table, EvalError>)
        (bindings: Bindings)
        (result: Table)
        : Result<Table, EvalError> =
        DataFrame.evalPipelineWithInEnv
            (Operand.resolver bindings.Params lowered.Operands resolve)
            bindings.Params
            lowered.Suffix
            result

    let private rowLocal (t: Transform) =
        match t with
        | Filter _
        | Project _
        | Derive _
        | Define _ -> true
        | _ -> false

    let private oneToOne (t: Transform) =
        match t with
        | Project _
        | Derive _
        | Define _ -> true
        | _ -> false

    /// The suffix read over rows cut at `cap`: the steps before its closing limit, the limit and the
    /// steps after it, how many rows the first must leave for the limit to be filled, and the step a
    /// shortfall names;
    /// or the first step (from 1, in the planned pipeline, and its verb) that reads across rows. Before
    /// the closing limit only steps that work row by row may run (a filter, a projection, a derive, a
    /// definition); after it, only steps that keep every row. With no closing limit, every row kept
    /// must survive the filters.
    let private overCut
        (lowered: int)
        (suffix: Transform list)
        (cap: int)
        : Result<Transform list * Transform list * int * (int * string), int * string> =
        let at i = lowered + i + 1
        let steps = List.indexed suffix

        let closing =
            steps
            |> List.tryFind (fun (_, t) ->
                match t with
                | Limit _ -> true
                | _ -> false)

        let before, after =
            match closing with
            | Some(i, _) -> List.take i steps, List.skip (i + 1) steps
            | None -> steps, []

        let firstOf (ok: Transform -> bool) (xs: (int * Transform) list) =
            xs
            |> List.tryFind (fun (_, t) -> not (ok t))
            |> Option.map (fun (i, t) -> at i, verb t)

        match firstOf rowLocal before, firstOf oneToOne after, closing with
        | Some across, _, _
        | None, Some across, _ -> Error across
        | None, None, Some(i, Limit(Slot.Lit n, Slot.Lit offset)) ->
            let need = min (int64 cap + 1L) (int64 (max 0 n) + int64 (max 0 offset))
            Ok(List.map snd before, List.map snd (List.skip i steps), int need, (at i, "limit"))
        | None, None, Some(i, t) -> Error(at i, verb t)
        | None, None, None ->
            let short =
                firstOf oneToOne before |> Option.defaultValue (at 0, verb (List.head suffix))

            Ok(List.map snd before, [], cap, short)

    /// The first step left after the split that would read across the statement's rows were they cut at
    /// its `RowCap` (from 1, in the planned pipeline, and its verb), or `None` when the steps left work
    /// row by row up to a closing limit, or nothing is left. Whether the rows kept fill that limit is
    /// known only once the rows are read (`answer`).
    let acrossRows (lowered: Lowered) : (int * string) option =
        match lowered.Statement.RowCap, lowered.Statement.PendingSum with
        | Some _, Some sum when not (List.isEmpty lowered.Suffix) -> Some(sum.Step, "groupBy")
        | Some cap, None when not (List.isEmpty lowered.Suffix) ->
            match overCut lowered.Split.Lowered lowered.Suffix cap with
            | Error across -> Some across
            | Ok _ -> None
        | _ -> None

    /// `answer` over a split as recorded: the statement's `RowCap` and `PendingSum`, how many planned steps it
    /// carries, the steps left, a reader of its rows that does not itself refuse a cut result, and a runner of
    /// steps in the reference evaluator. What a replay from a record calls, where no `Lowered` exists.
    let answerWith
        (rowCap: int option)
        (pending: PendingSum option)
        (lowered: int)
        (suffix: Transform list)
        (read: Cell list list -> Result<Table, ColumnError>)
        (run: Transform list -> Table -> Result<Table, EvalError>)
        (rows: Cell list list)
        : Result<Answer, Unanswered> =
        let run steps table =
            run steps table |> Result.mapError Unanswered.Evaluation

        match rowCap with
        | Some cap when List.length rows > cap && not (List.isEmpty suffix) ->
            let refused (step, verb) =
                Error(
                    Unanswered.RowCapReached
                        { MaxRows = cap
                          Step = step
                          Verb = verb
                          Sum = None }
                )

            match pending, overCut lowered suffix cap with
            // A row left unread may hold the int sum past 32 bits (DECISIONS.md D47).
            | Some sum, _ ->
                Error(
                    Unanswered.RowCapReached
                        { MaxRows = cap
                          Step = sum.Step
                          Verb = "groupBy"
                          Sum = Some sum }
                )
            | None, Error across -> refused across
            | None, Ok(before, after, need, short) ->
                read (List.truncate cap rows)
                |> Result.mapError Unanswered.Unreadable
                |> Result.bind (run before)
                |> Result.bind (fun t ->
                    if Table.rowCount t < need then
                        refused short
                    else
                        run after t)
                |> Result.map (fun t -> { Table = t; TrimmedAt = Some cap })
        | Some cap when List.length rows > cap ->
            Error(
                Unanswered.Unreadable(
                    ColumnError.MalformedShape(
                        sprintf "the statement returned more than its %d-row cap with no step left to read them" cap
                    )
                )
            )
        | _ ->
            read rows
            |> Result.mapError Unanswered.Unreadable
            |> Result.bind (run suffix)
            |> Result.map (fun t -> { Table = t; TrimmedAt = None })

    /// Read the statement's rows and run the steps left after the split over them: the one way to read a
    /// statement whose rows may have been cut at the admitted `MaxRows` (DECISIONS.md D36). When the
    /// statement returned no more than its `RowCap`, this is `Statement.toTable` then `finish`. When it
    /// returned more, its rows were cut: the first `MaxRows` are kept, and the answer is given only when
    /// every step left works row by row up to a closing limit those rows fill (`TrimmedAt`); otherwise it
    /// is `Unanswered.RowCapReached`, naming the cap and the first step that reads across rows. A cut result
    /// carrying an int sum (`PendingSum`, DECISIONS.md D47) is refused whatever runs after the split, naming
    /// the sum and its grouping. No answer is read from more than `MaxRows` rows of a cut result, and none
    /// across one.
    let answer
        (lowered: Lowered)
        (resolve: string -> Result<Table, EvalError>)
        (bindings: Bindings)
        (rows: Cell list list)
        : Result<Answer, Unanswered> =
        let statement = lowered.Statement

        answerWith
            statement.RowCap
            statement.PendingSum
            lowered.Split.Lowered
            lowered.Suffix
            (Statement.toTable { statement with RowCap = None })
            (DataFrame.evalPipelineWithInEnv (Operand.resolver bindings.Params lowered.Operands resolve) bindings.Params)
            rows
