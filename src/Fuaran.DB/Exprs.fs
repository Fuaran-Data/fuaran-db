namespace Fuaran.DB

open Fuaran.Core
open Fuaran.Compute

/// Which ceiling an expression crossed (DECISIONS.md D35).
[<RequireQualifiedAccess>]
type ExprBound =
    /// Nested more than `ceiling` levels deep, the root counted as level 1.
    | Depth of ceiling: int
    /// More than `ceiling` nodes, a shared sub-expression counted every time it is reached.
    | Nodes of ceiling: int

/// Raised by an entry whose signature has no error channel when it is handed an expression past
/// `ExprBounds` (DECISIONS.md D44): an encoder, a substitution. The entries that can answer in a typed
/// value do so instead.
type ExprBoundsException(bound: ExprBound, message: string) =
    inherit System.Exception(message)

    /// The ceiling the expression crossed.
    member _.Bound = bound

/// The bounded walk every expression passes before anything recurses through it whole (DECISIONS.md
/// D35). An expression is a tree to the algebra, but a host building one in code can share a
/// sub-expression, and a walk that does not stop reads each shared node once per path to it: forty
/// levels of a node naming one child twice is 2^40 visits. The walk here visits a node per path too,
/// and stops at whichever ceiling it crosses first, so it answers in at most `maxNodes` visits and
/// `maxDepth` frames whatever it was given.
[<RequireQualifiedAccess>]
module ExprBounds =

    /// The nesting ceiling. The SQL lowering holds an expression to the same one.
    let maxDepth = 64

    /// The node ceiling, counted per path. The SQL lowering holds an expression to the same one.
    let maxNodes = 1024

    /// The ceiling `bound` names, as the clause a refusal puts after "an expression": "nested deeper than 64
    /// levels", or "reaching more than 1024 nodes, shared sub-expressions counted per path".
    let internal past (bound: ExprBound) : string =
        match bound with
        | ExprBound.Depth c -> sprintf "nested deeper than %d levels" c
        | ExprBound.Nodes c -> sprintf "reaching more than %d nodes, shared sub-expressions counted per path" c

    /// The direct sub-expressions of an expression.
    let children (e: ColExpr) : ColExpr list =
        match e with
        | Col _
        | Lit _
        | Param _
        | Now _
        | Arg _ -> []
        | Binary(_, a, b)
        | Quotient(a, b, _) -> [ a; b ]
        | Not x
        | IsNull x
        | Cast(_, x)
        | Convert(x, _)
        | Rounded(x, _)
        | InParam(x, _) -> [ x ]
        // A curve's knots are data, never an expression, whether written, named as a parameter or
        // bound from one: only the operand is.
        | Interpolate(x, _, _, _)
        | InterpolateParam(x, _, _, _)
        | InterpolateBound(x, _, _, _, _) -> [ x ]
        // A defined function's body is its definition's, never the call's (Compute D48): a call's
        // sub-expressions are its arguments.
        | Coalesce xs
        | ApplyFn(_, xs)
        | Call(_, xs) -> xs
        | Case(cases, els) -> (cases |> List.collect (fun (w, t) -> [ w; t ])) @ [ els ]
        | InList(x, items) -> x :: items

    /// `Ok` when `e` is within both ceilings; otherwise the first one the walk crossed, found in at most
    /// `maxNodes` visits. Depth is asked before a node is counted, as the lowering asks it.
    let check (e: ColExpr) : Result<unit, ExprBound> =
        let visited = ref 0

        let rec go (depth: int) (siblings: ColExpr list) : Result<unit, ExprBound> =
            match siblings with
            | [] -> Ok()
            | x :: rest ->
                if depth > maxDepth then
                    Error(ExprBound.Depth maxDepth)
                else
                    visited.Value <- visited.Value + 1

                    if visited.Value > maxNodes then
                        Error(ExprBound.Nodes maxNodes)
                    else
                        match go (depth + 1) (children x) with
                        | Error b -> Error b
                        | Ok() -> go depth rest

        go 1 [ e ]

    /// What a wire refusal for size says of `what`: "<what> is past the expression bounds: at most 64 levels
    /// deep, reaching at most 1024 nodes". Every codec that holds a document or a decoded expression says it.
    let pastBoundsDetail (what: string) : string =
        sprintf
            "%s is past the expression bounds: at most %d levels deep, reaching at most %d nodes"
            what
            maxDepth
            maxNodes

    /// `Ok` when every expression of `es` is within both ceilings, each held on its own, as the lowering
    /// holds them; otherwise the first ceiling one crossed.
    let checkAll (es: ColExpr list) : Result<unit, ExprBound> =
        es
        |> List.tryPick (fun e ->
            match check e with
            | Error bound -> Some bound
            | Ok() -> None)
        |> function
            | Some bound -> Error bound
            | None -> Ok()

    /// Nothing when `e` is within both ceilings; otherwise `ExprBoundsException` naming `entry`, for an
    /// entry that has no error channel to answer in (DECISIONS.md D44). It walks as `check` does, so it
    /// holds at most 65 frames whatever it is given.
    let require (entry: string) (e: ColExpr) : unit =
        match check e with
        | Ok() -> ()
        | Error bound -> raise (ExprBoundsException(bound, sprintf "%s: an expression %s" entry (past bound)))

    /// The JSON levels the document of one expression may open. An expression opens at most three per
    /// level of its own (an object, a `cases` array, a pair), so a document within `maxDepth` levels of
    /// expression sits within this; Compute's decoder recurses once per level of the document, and a
    /// `JVal` reaches it with no cap of the text reader's.
    let maxDocumentLevels = 3 * maxDepth + 4

    /// The JSON values the document of one expression may hold, counted per path: sixteen for each node
    /// an expression may reach, so a document sharing one sub-document at every level is stopped in a
    /// bounded number of visits, as `check` stops an expression.
    let maxDocumentValues = 16 * maxNodes

    /// How many more levels the document of a pipeline step opens around its expressions: the step
    /// object, a list of terms, a term, a nested specification.
    let private stepWrapperLevels = 8

    /// How many expressions' worth of values the document of a pipeline step may hold. A step carries
    /// any number of expressions, each within `maxNodes`, so the ceiling bounds the visits, not the count.
    let private stepExpressions = 64

    /// Whether `doc` opens no more than `levels` levels and holds no more than `values` values, a value
    /// reached twice counted twice. It makes at most `values` visits and holds at most `levels` frames,
    /// whatever it is given.
    let withinDocument (levels: int) (values: int) (doc: JVal) : bool =
        let visited = ref 0

        let rec go (depth: int) (v: JVal) : bool =
            if depth > levels then
                false
            else
                visited.Value <- visited.Value + 1

                if visited.Value > values then
                    false
                else
                    match v with
                    | JObj members -> members |> List.forall (fun (_, m) -> go (depth + 1) m)
                    | JArr items -> items |> List.forall (go (depth + 1))
                    | JStr _
                    | JInt _
                    | JBool _
                    | JFloat _ -> true

        go 1 doc

    /// Whether the document of one expression is within `maxDocumentLevels` and `maxDocumentValues`.
    let expressionDocumentWithin (doc: JVal) : bool =
        withinDocument maxDocumentLevels maxDocumentValues doc

    /// Whether the document of one pipeline step is within the levels of an expression's document plus
    /// the wrapper levels a step adds, and the values of `stepExpressions` expressions.
    let stepDocumentWithin (doc: JVal) : bool =
        withinDocument (maxDocumentLevels + stepWrapperLevels) (stepExpressions * maxDocumentValues) doc

/// What a step of the transform algebra READS, by column name. Written here as closed matches over
/// `Transform`, and over `ColExpr` through `ExprBounds.children`, with no catch-all, so a verb or
/// expression form the algebra gains stops this build until it is decided what the new form reads —
/// never a silent "reads nothing".
module Reads =

    /// Every column name an expression reads, left to right, with duplicates: a column is read where
    /// it is named, and every other form reads what its sub-expressions read (`ExprBounds.children`,
    /// closed over `ColExpr`), so a parameter, a literal, the clock and a function's argument read nothing.
    /// It recurses once per path through `e` and holds no bound of its own: a caller holds `e` to
    /// `ExprBounds.check` first (DECISIONS.md D43).
    let rec ofExpr (e: ColExpr) : string list =
        match e with
        | Col c -> [ c ]
        | _ -> ExprBounds.children e |> List.collect ofExpr

    /// Every expression a step carries, in the order it writes them: a filter's predicate, a derive's
    /// expression, a definition's body, a fit's or a prediction's terms and offset, a clustering's
    /// features. Every other step carries none: it names columns.
    let exprsOf (step: Transform) : ColExpr list =
        match step with
        | Filter p -> [ p ]
        | Derive(_, e) -> [ e ]
        | Define fn -> [ fn.Body ]
        | Fit spec -> FitSpec.exprs spec
        | Predict spec -> FitSpec.exprs spec.Fit
        | KMeans spec -> KMeansSpec.exprs spec
        | Project _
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
        | Bootstrap _
        | Lttb _
        | EnvelopeBin _ -> []

    /// The first step of `pipeline`, counted from 1, that carries an expression past `ExprBounds`, and the
    /// ceiling it crossed; `None` when every expression of every step is within them. Each expression is
    /// held on its own (`ExprBounds.checkAll`), so it makes at most 1025 visits per expression whatever
    /// it is given. It reads no operand: a grouped operand's pipeline is its own.
    let pastBounds (pipeline: Transform list) : (int * ExprBound) option =
        pipeline
        |> List.indexed
        |> List.tryPick (fun (i, step) ->
            match ExprBounds.checkAll (exprsOf step) with
            | Error bound -> Some(i + 1, bound)
            | Ok() -> None)

    /// Nothing when every expression of every step of `pipeline` is within `ExprBounds`; otherwise
    /// `ExprBoundsException` naming `entry`, the step and the ceiling (`pastBounds`), for an entry that has no
    /// error channel to answer in (DECISIONS.md D44).
    let require (entry: string) (pipeline: Transform list) : unit =
        match pastBounds pipeline with
        | Some(step, bound) ->
            raise (
                ExprBoundsException(
                    bound,
                    sprintf "%s: step %d carries an expression %s" entry step (ExprBounds.past bound)
                )
            )
        | None -> ()

    /// What one step reads from the rows flowing INTO it. A sort key bound at run time is `Error`
    /// with the param's name: its column is chosen by the request, and a request never chooses an
    /// identifier the model has not vouched for.
    let ofStep (step: Transform) : Result<string list, string> =
        match step with
        | Filter p -> Ok(ofExpr p)
        | Derive(_, e) -> Ok(ofExpr e)
        | Project pairs -> Ok(pairs |> List.map fst)
        | GroupBy(keys, aggs) -> Ok(keys @ (aggs |> List.map _.Of))
        | Join(_, on, _) -> Ok(on |> List.map fst)
        | Window spec -> Ok(spec.PartitionBy @ (spec.OrderBy |> List.map fst) @ [ spec.Of ])
        | Pivot spec -> Ok(spec.Index @ [ spec.On; spec.Values ])
        | Unpivot(idVars, valueVars) -> Ok(idVars @ valueVars)
        | Sort keys ->
            keys
            |> List.fold
                (fun acc (slot, _) ->
                    acc
                    |> Result.bind (fun cols ->
                        match slot with
                        | Slot.Lit c -> Ok(cols @ [ c ])
                        | Slot.Param p -> Error p))
                (Ok [])
        | Distinct
        | Limit _
        | Union _
        | Intersect _
        | Except _
        // A definition changes no frame and reads nothing: its body reads its parameters.
        | Define _ -> Ok []
        // A fit reads its response, its keys, its weights and every column a term or the offset reads.
        | Fit spec ->
            Ok(
                (spec.Response :: spec.GroupBy)
                @ Option.toList spec.Weights
                @ (FitSpec.exprs spec |> List.collect ofExpr)
            )
        // A prediction reads its keys and its terms from the rows reaching it; what it reads from its
        // model's source is `ofPredictModel`.
        | Predict spec -> Ok(spec.Fit.GroupBy @ (FitSpec.exprs spec.Fit |> List.collect ofExpr))
        // A clustering reads its keys and every column its features read; a resampling its keys, its
        // cluster column and every aggregate's input (DECISIONS.md D23).
        | KMeans spec -> Ok(spec.GroupBy @ (KMeansSpec.exprs spec |> List.collect ofExpr))
        | Bootstrap spec -> Ok(spec.GroupBy @ Option.toList spec.Cluster @ (spec.Aggregates |> List.map _.Of))
        // A downsampling reads its ordering and value columns and the withheld flag (DECISIONS.md D50).
        | Lttb spec -> Ok(spec.X :: spec.Y :: Option.toList spec.Withheld)
        | EnvelopeBin spec -> Ok(spec.X :: spec.Y :: Option.toList spec.Withheld)

    /// What a prediction reads from its MODEL's source: from training rows, what a fit of its spec
    /// reads; from a coefficient table, the keys, `term` and `estimate` (no other column is read).
    let ofPredictModel (spec: PredictSpec) : string list =
        match spec.Model with
        | PredictModel.Training _ ->
            (spec.Fit.Response :: spec.Fit.GroupBy)
            @ Option.toList spec.Fit.Weights
            @ (FitSpec.exprs spec.Fit |> List.collect ofExpr)
        | PredictModel.Coefficients _ -> spec.Fit.GroupBy @ [ "term"; "estimate" ]

    /// The other source a step brings in, if any.
    let operandOf (step: Transform) : DataSource option =
        match step with
        | Join(source, _, _)
        | Union source
        | Intersect source
        | Except source -> Some source
        // A prediction brings in its model's source: the training rows or a coefficient table.
        | Predict spec ->
            match spec.Model with
            | PredictModel.Training source
            | PredictModel.Coefficients source -> Some source
        | Filter _
        | Derive _
        | Project _
        | GroupBy _
        | Window _
        | Pivot _
        | Unpivot _
        | Sort _
        | Distinct
        | Limit _
        | KMeans _
        | Bootstrap _
        | Lttb _
        | EnvelopeBin _
        | Define _
        | Fit _ -> None
