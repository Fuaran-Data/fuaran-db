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
        | Bootstrap _ -> []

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
        | Define _
        | Fit _ -> None
