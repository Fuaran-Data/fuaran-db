namespace Fuaran.DB.Provider

open Fuaran.Core
open Fuaran.Compute
open Fuaran.DB

/// Why the provider lowers no further — one case per reason (DECISIONS.md D4). Step indices count
/// the PLANNED pipeline's steps from 1; step 0 is the pipeline's source.
///
/// Three cases refuse the pipeline WHOLE, because no statement can be written at all:
/// `EmbeddedSource`, `UnknownSource`, and `EmptyRow` at step 0. Every other case places the FOLD
/// BOUNDARY: the steps before it lower to the statement, and the step it names and every step after
/// it run in the reference evaluator over the statement's result. A boundary is not an error: the
/// pipeline still means what the reference says it means, and the step that would refuse at
/// evaluation still refuses there.
[<RequireQualifiedAccess>]
type Refusal =
    /// The pipeline's source is an embedded table; a statement reads what a source holds.
    | EmbeddedSource
    /// The pipeline's source names a table the model does not hold.
    | UnknownSource of table: string * tables: string list
    /// The rows at this step carry no columns, which no statement can select.
    | EmptyRow of step: int
    /// A verb outside the declared subset (`unpivot`, `union`, `intersect`, `except`, and the verbs a
    /// planned pipeline never carries), or a `derive` whose column's type the schema does not decide
    /// (DECISIONS.md D15).
    | VerbNotLowered of step: int * verb: string
    /// A pivot, which never lowers: it turns data values into identifiers.
    | PivotNeverLowers of step: int
    /// A `Sort` not followed by a `Limit`. A sort lowers only as the ordering of a page, and a
    /// relation keeps no order through an enclosing select.
    | UnpairedSort of step: int
    /// A `Limit` with no `Sort` before it: which rows it keeps depends on an order a relation does
    /// not have.
    | UnorderedLimit of step: int
    /// The step after an ordered page: the statement ends at its ORDER BY, because a relation keeps
    /// no order through an enclosing select.
    | AfterOrder of step: int
    /// A join kind outside the declared subset (`Right`, `Outer`).
    | JoinKindNotLowered of step: int * kind: JoinKind
    /// A join's operand is not a table of the model (an embedded table, or an unknown name).
    | OperandNotModelled of step: int * operand: string
    /// A join between tables the model does not relate on exactly those keys. Key columns are
    /// followed through renames to the model column they came from.
    | UndeclaredJoin of step: int * operand: string * on: (string * string) list
    /// A join to a grouped operand (DECISIONS.md D16) whose operand does not lower with it: it does
    /// not end in a grouping on exactly the keys the join reads, so the join could fan out; or it
    /// reads more than its one table; or one of its own steps does not lower. `reason` says which.
    | OperandNotLowered of step: int * operand: string * reason: string
    /// A step reads a column the rows reaching it do not carry; `members` are the columns they do.
    | UnknownColumn of step: int * column: string * members: string list
    /// The step's output would carry a column name twice. A result is read back by name.
    | RepeatedName of step: int * name: string
    /// A parameter the bindings do not hold.
    | UnboundParam of step: int * name: string
    /// A `Now` with no clock pinned in the bindings.
    | UnpinnedClock of step: int * grain: NowGrain
    /// A construct outside the provider's declared subset, whatever the dialect.
    | ConstructExcluded of step: int * construct: Construct
    /// A construct the dialect declares it does not lower, with the dialect's reason.
    | DialectRefuses of step: int * construct: Construct * reason: string
    /// An evaluation the reference evaluator can refuse at this step (a predicate the planner's
    /// totality verdict does not admit, an aggregate over a type it refuses, a slot bound to a cell
    /// of the wrong shape). It runs where the reference reports it.
    | MayRefuse of step: int * detail: string
    /// A type the statement needs and the expression does not decide (a predicate that is not
    /// statically boolean, a null whose type nothing around it fixes, join keys of two types).
    | Untyped of step: int * detail: string
    /// A window the provider does not lower, whatever the dialect (DECISIONS.md D39): its answer
    /// depends on how ties in its order fall and the model does not show its order total, or its
    /// function carries an argument the statement's form has no place for. `reason` says which.
    | WindowNotLowered of step: int * fn: WindowFn * reason: string
    /// A distinct the provider does not lower (DECISIONS.md D45): the engine would compare `column` by an
    /// equality that is not the reference's. A float, whatever the dialect, or a column whose type the
    /// dialect refuses to compare for a distinct (`Construct.Distinct`). `reason` says which.
    | DistinctNotLowered of step: int * column: string * reason: string
    /// A node over a 64-bit integer the provider does not lower, whatever the dialect (DECISIONS.md D46):
    /// the reference computes it by a rule no engine is shown to keep (an exact answer refused past 64 bits
    /// in its own words, a refusal where an engine answers, a sum whose refusal turns on row order, a value
    /// read at its nearest float), or no fixture shows an engine agree. `form` names the node: an
    /// operator, a function or an aggregate. `reason` says why.
    | Int64NotLowered of step: int * form: string * reason: string
    /// A step over an int sum the statement totals in 64 bits, whose grouping is planned step `grouping`
    /// (DECISIONS.md D47). The reference refuses an int sum past 32 bits whatever follows it; the
    /// statement refuses it only where a cell of the sum is read, so a step that could keep a group's row
    /// from the result (a filter, a page, a join that drops rows, a projection or a grouping that leaves the
    /// sum out, a derive that reads or replaces it) runs locally, over every group's total. `column` is the
    /// sum as the rows reaching the step name it.
    | IntSumPending of step: int * column: string * grouping: int

/// Reading a refusal.
[<RequireQualifiedAccess>]
module Refusal =

    /// The case's tag, stable, for reports and sample counts.
    let tag (r: Refusal) : string =
        match r with
        | Refusal.EmbeddedSource -> "embeddedSource"
        | Refusal.UnknownSource _ -> "unknownSource"
        | Refusal.EmptyRow _ -> "emptyRow"
        | Refusal.VerbNotLowered _ -> "verbNotLowered"
        | Refusal.PivotNeverLowers _ -> "pivotNeverLowers"
        | Refusal.UnpairedSort _ -> "unpairedSort"
        | Refusal.UnorderedLimit _ -> "unorderedLimit"
        | Refusal.AfterOrder _ -> "afterOrder"
        | Refusal.JoinKindNotLowered _ -> "joinKindNotLowered"
        | Refusal.OperandNotModelled _ -> "operandNotModelled"
        | Refusal.UndeclaredJoin _ -> "undeclaredJoin"
        | Refusal.OperandNotLowered _ -> "operandNotLowered"
        | Refusal.UnknownColumn _ -> "unknownColumn"
        | Refusal.RepeatedName _ -> "repeatedName"
        | Refusal.UnboundParam _ -> "unboundParam"
        | Refusal.UnpinnedClock _ -> "unpinnedClock"
        | Refusal.ConstructExcluded _ -> "constructExcluded"
        | Refusal.DialectRefuses _ -> "dialectRefuses"
        | Refusal.MayRefuse _ -> "mayRefuse"
        | Refusal.Untyped _ -> "untyped"
        | Refusal.WindowNotLowered _ -> "windowNotLowered"
        | Refusal.DistinctNotLowered _ -> "distinctNotLowered"
        | Refusal.Int64NotLowered _ -> "int64NotLowered"
        | Refusal.IntSumPending _ -> "intSumPending"

    /// Every tag, in declaration order.
    let allTags =
        [ "embeddedSource"
          "unknownSource"
          "emptyRow"
          "verbNotLowered"
          "pivotNeverLowers"
          "unpairedSort"
          "unorderedLimit"
          "afterOrder"
          "joinKindNotLowered"
          "operandNotModelled"
          "undeclaredJoin"
          "operandNotLowered"
          "unknownColumn"
          "repeatedName"
          "unboundParam"
          "unpinnedClock"
          "constructExcluded"
          "dialectRefuses"
          "mayRefuse"
          "untyped"
          "windowNotLowered"
          "distinctNotLowered"
          "int64NotLowered"
          "intSumPending" ]

    /// The step the refusal names; 0 for a refusal of the source.
    let step (r: Refusal) : int =
        match r with
        | Refusal.EmbeddedSource
        | Refusal.UnknownSource _ -> 0
        | Refusal.EmptyRow s
        | Refusal.VerbNotLowered(s, _)
        | Refusal.PivotNeverLowers s
        | Refusal.UnpairedSort s
        | Refusal.UnorderedLimit s
        | Refusal.AfterOrder s
        | Refusal.JoinKindNotLowered(s, _)
        | Refusal.OperandNotModelled(s, _)
        | Refusal.UndeclaredJoin(s, _, _)
        | Refusal.OperandNotLowered(s, _, _)
        | Refusal.UnknownColumn(s, _, _)
        | Refusal.RepeatedName(s, _)
        | Refusal.UnboundParam(s, _)
        | Refusal.UnpinnedClock(s, _)
        | Refusal.ConstructExcluded(s, _)
        | Refusal.DialectRefuses(s, _, _)
        | Refusal.MayRefuse(s, _)
        | Refusal.Untyped(s, _)
        | Refusal.WindowNotLowered(s, _, _)
        | Refusal.DistinctNotLowered(s, _, _)
        | Refusal.Int64NotLowered(s, _, _)
        | Refusal.IntSumPending(s, _, _) -> s

    /// A window function as the pipeline's wire names it (DECISIONS.md D39).
    let windowName (fn: WindowFn) : string =
        match fn with
        | RowNumber -> "rowNumber"
        | Rank -> "rank"
        | DenseRank -> "denseRank"
        | CompetitionRank -> "competitionRank"
        | NTile _ -> "ntile"
        | Lag -> "lag"
        | Lead -> "lead"
        | CumulSum -> "cumulSum"
        | CumulMax -> "cumulMax"
        | CumulMin -> "cumulMin"
        | RollingSum -> "rollingSum"
        | RollingMean -> "rollingMean"

    /// A construct as a reader would name it.
    let describeConstruct (c: Construct) : string =
        match c with
        | Construct.Function f -> sprintf "the function %A" f
        | Construct.Operator op -> sprintf "the operator %A" op
        | Construct.Aggregate fn -> sprintf "the aggregate %A" fn
        | Construct.Join kind -> sprintf "a %A join" kind
        | Construct.Parameter ty -> sprintf "a parameter of type %s" (ColumnType.tag ty)
        | Construct.Cast ty -> sprintf "a cast to %s" (ColumnType.tag ty)
        | Construct.Rounding(mode, scale, operands, _) ->
            sprintf
                "an exact rounding (%A) to %d place(s) of %s"
                mode
                scale
                (match operands with
                 | [ a; b ] -> "a " + ColumnType.tag a + " over a " + ColumnType.tag b
                 | _ -> operands |> List.map (fun t -> "a " + ColumnType.tag t) |> String.concat ", ")
        | Construct.EmptyList -> "a membership test against an empty list"
        | Construct.Interpolation -> "an interpolation through a curve's knots"
        | Construct.DecimalOperator(op, (lp, ls), (rp, rs)) ->
            sprintf "the decimal operator %A over decimal(%d,%d) and decimal(%d,%d)" op lp ls rp rs
        | Construct.Append(rows, columns) ->
            sprintf "an append of %d row(s) of %d value(s) each (%d parameters)" rows columns (rows * columns)
        | Construct.Window(fn, reads, partition, order) ->
            sprintf
                "the window function %s%s, partitioned by %d key(s) and ordered by %d"
                (windowName fn)
                (reads
                 |> Option.map (fun ty -> " over a " + ColumnType.tag ty + " column")
                 |> Option.defaultValue "")
                (List.length partition)
                (List.length order)
        | Construct.Distinct ty -> sprintf "a distinct over a %s column" (ColumnType.tag ty)

    /// The refusal as one sentence, naming the rule that placed it.
    let describe (r: Refusal) : string =
        match r with
        | Refusal.EmbeddedSource ->
            "the source is an embedded table; a statement reads only what a modelled source holds"
        | Refusal.UnknownSource(t, tables) ->
            sprintf
                "the source names table '%s', which the model does not hold; it holds: %s"
                t
                (String.concat ", " tables)
        | Refusal.EmptyRow 0 -> "the source table has no columns, and a statement cannot select none"
        | Refusal.EmptyRow s -> sprintf "step %d leaves no columns, and a statement cannot select none" s
        | Refusal.VerbNotLowered(s, "derive") ->
            sprintf
                "step %d is a derive whose column type the schema does not decide, which is outside the declared subset; it runs locally"
                s
        | Refusal.VerbNotLowered(s, verb) ->
            sprintf "step %d is a %s, which is outside the declared subset; it runs locally" s verb
        | Refusal.PivotNeverLowers s ->
            sprintf
                "step %d is a pivot, which never lowers: it would turn data values into identifiers; it runs locally"
                s
        | Refusal.UnpairedSort s ->
            sprintf
                "step %d sorts without a limit after it; a sort lowers only as the ordering of a page, so it runs locally"
                s
        | Refusal.UnorderedLimit s ->
            sprintf
                "step %d limits rows no sort has ordered; which rows it keeps depends on order, so it runs locally"
                s
        | Refusal.AfterOrder s ->
            sprintf
                "step %d follows an ordered page; the statement ends at its ORDER BY, because a relation keeps no order through an enclosing select"
                s
        | Refusal.JoinKindNotLowered(s, kind) ->
            sprintf "step %d is a %A join, which is outside the declared subset; it runs locally" s kind
        | Refusal.OperandNotModelled(s, operand) ->
            sprintf "step %d joins %s, which is not a table of the model; it runs locally" s operand
        | Refusal.UndeclaredJoin(s, operand, on) ->
            sprintf
                "step %d joins table '%s' on %s, a relation the model does not declare; it runs locally"
                s
                operand
                (on |> List.map (fun (a, b) -> a + " = " + b) |> String.concat ", ")
        | Refusal.OperandNotLowered(s, operand, reason) ->
            sprintf
                "step %d joins the grouped operand '%s', which does not lower with the join: %s; it runs locally"
                s
                operand
                reason
        | Refusal.UnknownColumn(s, c, members) ->
            sprintf
                "step %d reads column '%s', which the rows reaching it do not carry (they carry: %s); it runs locally, where the reference reports it"
                s
                c
                (String.concat ", " members)
        | Refusal.RepeatedName(s, name) ->
            sprintf "step %d would carry the column name '%s' twice, and a result is read back by name" s name
        | Refusal.UnboundParam(s, name) ->
            sprintf "step %d reads parameter '%s', which the bindings do not hold; it runs locally" s name
        | Refusal.UnpinnedClock(s, grain) ->
            sprintf
                "step %d reads the clock at grain '%s' and no clock is pinned; it runs locally"
                s
                (NowGrain.tag grain)
        | Refusal.ConstructExcluded(s, c) ->
            sprintf
                "step %d uses %s, which is outside the provider's declared subset; it runs locally"
                s
                (describeConstruct c)
        | Refusal.DialectRefuses(s, c, reason) ->
            sprintf
                "step %d uses %s, which the dialect does not lower (%s); it runs locally"
                s
                (describeConstruct c)
                reason
        | Refusal.MayRefuse(s, detail) ->
            sprintf "step %d can refuse at evaluation (%s); it runs locally, where the reference reports it" s detail
        | Refusal.Untyped(s, detail) -> sprintf "step %d needs a type the expression does not decide (%s)" s detail
        | Refusal.WindowNotLowered(s, fn, reason) ->
            sprintf
                "step %d is a %s window, which the provider does not lower (%s); it runs locally"
                s
                (windowName fn)
                reason
        | Refusal.DistinctNotLowered(s, column, reason) ->
            sprintf
                "step %d is a distinct over column '%s', which the provider does not lower (%s); it runs locally"
                s
                column
                reason
        | Refusal.Int64NotLowered(s, form, reason) ->
            sprintf
                "step %d reaches %s over a 64-bit integer, which the provider does not lower (%s); it runs locally"
                s
                form
                reason
        | Refusal.IntSumPending(s, column, grouping) ->
            sprintf
                "step %d could keep a row of the int sum '%s' (step %d) from the result, where a sum past 32 bits is refused when read; it runs locally, over every group's total"
                s
                column
                grouping

    /// Structured, machine-actionable remedy payload for a lowering refusal.
    let remedy (r: Refusal) : RefusalRemedy =
        let c = tag r

        match r with
        | Refusal.EmbeddedSource ->
            { Code = c
              Action = RemedyAction.RewritePipeline "use a modelled table Ref source rather than an Embedded table"
              Summary = "replace the embedded source with a modelled table reference" }
        | Refusal.UnknownSource(t, tables) ->
            { Code = c
              Action = RemedyAction.ChooseFrom("table", tables)
              Summary = sprintf "replace unknown source table '%s' with one of the model's declared tables" t }
        | Refusal.EmptyRow _ ->
            { Code = c
              Action = RemedyAction.RewritePipeline "project or aggregate at least one output column"
              Summary = "ensure the step emits at least one column" }
        | Refusal.VerbNotLowered(_, verb) ->
            { Code = c
              Action = RemedyAction.EvaluateInMemory verb
              Summary = sprintf "let verb '%s' run on the in-memory side of the fold boundary" verb }
        | Refusal.PivotNeverLowers _ ->
            { Code = c
              Action = RemedyAction.EvaluateInMemory "pivot"
              Summary = "let Pivot run on the in-memory side of the fold boundary" }
        | Refusal.UnpairedSort _ ->
            { Code = c
              Action = RemedyAction.RewritePipeline "pair Sort immediately with a Limit step to form an ordered page"
              Summary = "follow Sort directly with Limit" }
        | Refusal.UnorderedLimit _ ->
            { Code = c
              Action = RemedyAction.RewritePipeline "place an explicit Sort before Limit"
              Summary = "add a deterministic Sort before Limit" }
        | Refusal.AfterOrder _ ->
            { Code = c
              Action = RemedyAction.EvaluateInMemory "post-order step"
              Summary = "move steps after Sort+Limit to the in-memory side of the fold boundary" }
        | Refusal.JoinKindNotLowered(_, kind) ->
            { Code = c
              Action = RemedyAction.EvaluateInMemory(sprintf "%A join" kind)
              Summary = sprintf "use Inner/Left/Semi/Anti join for SQL lowering or evaluate %A join in memory" kind }
        | Refusal.OperandNotModelled(_, op) ->
            { Code = c
              Action = RemedyAction.RewritePipeline(sprintf "join a modelled table or valid operand instead of '%s'" op)
              Summary = sprintf "replace unmodelled join operand '%s' with a modelled table or grouped operand" op }
        | Refusal.UndeclaredJoin(_, op, _) ->
            { Code = c
              Action = RemedyAction.RewritePipeline(sprintf "join '%s' on a relation declared by the model" op)
              Summary = sprintf "align join keys for '%s' with a declared model relation" op }
        | Refusal.OperandNotLowered(_, op, reason) ->
            { Code = c
              Action = RemedyAction.EvaluateInMemory(sprintf "operand %s" op)
              Summary = sprintf "simplify grouped operand '%s' (%s) or evaluate it in memory" op reason }
        | Refusal.UnknownColumn(_, col, members) ->
            { Code = c
              Action = RemedyAction.ChooseFrom("column", members)
              Summary = sprintf "replace unknown column '%s' with one of the available columns" col }
        | Refusal.RepeatedName(_, name) ->
            { Code = c
              Action = RemedyAction.RenameColumn name
              Summary = sprintf "rename duplicate output column '%s'" name }
        | Refusal.UnboundParam(_, name) ->
            { Code = c
              Action = RemedyAction.BindParameter name
              Summary = sprintf "bind parameter '%s' in execution bindings" name }
        | Refusal.UnpinnedClock(_, grain) ->
            { Code = c
              Action = RemedyAction.PinClock(NowGrain.tag grain)
              Summary = sprintf "pin the clock for grain '%s' in execution bindings" (NowGrain.tag grain) }
        | Refusal.ConstructExcluded(_, construct) ->
            { Code = c
              Action = RemedyAction.EvaluateInMemory(describeConstruct construct)
              Summary = sprintf "evaluate %s on the in-memory side of the fold boundary" (describeConstruct construct) }
        | Refusal.DialectRefuses(_, construct, reason) ->
            { Code = c
              Action = RemedyAction.EvaluateInMemory(describeConstruct construct)
              Summary = sprintf "evaluate %s in memory (%s)" (describeConstruct construct) reason }
        | Refusal.MayRefuse(_, detail) ->
            { Code = c
              Action = RemedyAction.EvaluateInMemory detail
              Summary = sprintf "evaluate locally where the reference evaluator reports refusals (%s)" detail }
        | Refusal.Untyped(_, detail) ->
            { Code = c
              Action = RemedyAction.RewritePipeline(sprintf "add an explicit Cast or typed literal (%s)" detail)
              Summary = sprintf "fix expression typing (%s)" detail }
        | Refusal.WindowNotLowered(_, fn, reason) ->
            { Code = c
              Action = RemedyAction.EvaluateInMemory(windowName fn + " window")
              Summary =
                sprintf
                    "evaluate the %s window in memory (%s), or order it by columns a declared key or a grouping's keys make total"
                    (windowName fn)
                    reason }
        | Refusal.DistinctNotLowered(_, column, reason) ->
            { Code = c
              Action = RemedyAction.EvaluateInMemory "distinct"
              Summary =
                sprintf
                    "evaluate the distinct on the in-memory side of the fold boundary (column '%s': %s)"
                    column
                    reason }
        | Refusal.Int64NotLowered(_, form, reason) ->
            { Code = c
              Action = RemedyAction.EvaluateInMemory(form + " over a 64-bit integer")
              Summary =
                sprintf
                    "evaluate %s over the 64-bit integer on the in-memory side of the fold boundary (%s)"
                    form
                    reason }
        | Refusal.IntSumPending(_, column, grouping) ->
            { Code = c
              Action = RemedyAction.EvaluateInMemory(sprintf "the steps after the int sum '%s'" column)
              Summary =
                sprintf
                    "evaluate the steps after the int sum '%s' (step %d) in memory, where a sum past 32 bits is refused as the reference refuses it, or sum a decimal column to keep them in the statement"
                    column
                    grouping }

/// Why an admitted append lowers to no statement (DECISIONS.md D34). A write has no fold boundary — no
/// evaluator finishes a write locally — so a refusal refuses the whole write, before any statement exists.
[<RequireQualifiedAccess>]
type WriteRefusal =
    /// The dialect does not lower this construct of the append, with the dialect's reason: a parameter
    /// of a type its engine cannot hold exactly, or an append past its engine's ceiling.
    | DialectRefuses of construct: Construct * reason: string
    /// The dialect does not create this append-only table, with the dialect's reason (DECISIONS.md D40):
    /// a column no engine type holds exactly, or a key past its engine's ceiling.
    | CreateRefused of table: string * reason: string

/// Reading a write refusal.
[<RequireQualifiedAccess>]
module WriteRefusal =

    /// The refusal's code, stable, and what a host matches on.
    let code (r: WriteRefusal) : string =
        match r with
        | WriteRefusal.DialectRefuses _
        | WriteRefusal.CreateRefused _ -> "DB-WRITE-DIALECT-REFUSES"

    /// The refusal as one sentence.
    let describe (r: WriteRefusal) : string =
        match r with
        | WriteRefusal.DialectRefuses(construct, reason) ->
            sprintf "the dialect does not lower %s: %s" (Refusal.describeConstruct construct) reason
        | WriteRefusal.CreateRefused(table, reason) -> sprintf "the dialect does not create table '%s': %s" table reason

/// A failed statement as a host's driver reports it (DECISIONS.md D40): the engine's own code for the
/// failure, as text (a SQLSTATE, an error number, an error class), and its message. The host reads both
/// off its driver's error; no package of this library references a driver.
type EngineError =
    {
        /// The engine's code: PostgreSQL's SQLSTATE, SQL Server's error number, DuckDB's error type.
        Code: string
        /// The engine's message, for the record.
        Message: string
    }

/// Why a write statement wrote nothing (DECISIONS.md D40): a key violation, which is a value of its own,
/// or any other failure, as the engine reported it. Closed.
[<RequireQualifiedAccess>]
type WriteFailure =
    /// The append named a key the table already holds. The statement is one `INSERT`, so nothing of it
    /// was written. `code` is the engine's code that said so.
    | Conflict of table: string * code: string
    /// Any other failure: the engine's error as the host's driver reported it.
    | Failed of EngineError

/// Reading a write failure.
[<RequireQualifiedAccess>]
module WriteFailure =

    /// The failure's code, stable, and what a host matches on.
    let code (f: WriteFailure) : string =
        match f with
        | WriteFailure.Conflict _ -> "DB-WRITE-CONFLICT"
        | WriteFailure.Failed _ -> "DB-WRITE-FAILED"

    /// The failure as one sentence.
    let describe (f: WriteFailure) : string =
        match f with
        | WriteFailure.Conflict(table, code) ->
            sprintf "the append names a key table '%s' already holds (engine code %s), and wrote nothing" table code
        | WriteFailure.Failed e -> sprintf "the engine failed the write (code %s): %s" e.Code e.Message

/// Why an admitted read gives no answer over a statement whose rows were cut at the admitted `MaxRows`
/// (DECISIONS.md D36). The statement asked for one row more than the cap and got it, so the rows it
/// returned are not all the rows the steps after the split would read. A step that reads across rows
/// (a sort, a window, a distinct, a pivot, a grouping, a join, a set operation, a model step), or a
/// closing limit that the rows kept cannot fill, would answer over a cut set; it is refused instead,
/// naming the cap and the first such step.
type RowCapReached =
    {
        /// The admitted `MaxRows` the statement's rows were cut at.
        MaxRows: int
        /// The first step that would read across the cut rows, from 1, in the planned pipeline.
        Step: int
        /// That step's verb, as the split's report names it.
        Verb: string
        /// The int sum the statement carries, when one does (DECISIONS.md D47): a row left unread may hold it
        /// past 32 bits, so the cut is refused whatever runs after the split, and `Step` is its grouping.
        Sum: PendingSum option
    }

/// Reading a row-cap refusal.
[<RequireQualifiedAccess>]
module RowCapReached =

    /// The refusal's code, stable, and what a host matches on.
    let code: string = "DB-ROW-CAP-REACHED"

    /// The refusal as one sentence, with its two remedies.
    let describe (r: RowCapReached) : string =
        match r.Sum with
        | Some sum ->
            sprintf
                "the statement returned more than the admitted %d rows, and it carries the int sum '%s' of step %d, which is refused past 32 bits only where it is read, so a row left unread could hide that refusal; raise the declared row limit, or reduce the groups at or before step %d"
                r.MaxRows
                sum.Column
                sum.Step
                sum.Step
        | None ->
            sprintf
                "the statement returned more than the admitted %d rows, and step %d (%s) runs after the split and reads across rows, so its answer over the rows kept would be wrong; raise the declared row limit, or reduce the rows before step %d with steps that lower"
                r.MaxRows
                r.Step
                r.Verb
                r.Step
