namespace Fuaran.DB

open Fuaran.Core
open Fuaran.Compute
open PolicyLineage

module internal PolicyGrants =
    // ---- how a step uses what it reads ----

    /// How a read is used: carried into another column, folded into an aggregate, keying a grouping
    /// or a join, returned as a named result column, or used row by row (named, for the refusal).
    type Use =
        | Carry
        | AggInput
        | Key of string
        | Returned of string
        | Expose of string

    let exposeAll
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
    let rec deriveUses (at: PolicySite) (flow: Flow) (e: ColExpr) : Result<(Lin * Use) list, PolicyRefusal> =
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
            | DateTrunc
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

    let uses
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
                            | CountDistinct
                            | WeightedSum
                            | WeightedMean
                            | WeightedVariance
                            | EffectiveN -> AggInput))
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
        | Lttb _
        | EnvelopeBin _ -> Error(notAdmitted at step)

    /// How far `grants` reach a classification: row by row when any grant over it says so; as a key when
    /// one does and none says more; in aggregate when one does and none says more; and not at all when
    /// none names it. A keyed grant governs an aggregate grant over the same classification (D18): it
    /// is the statement that the value never leaves, so holding both reads the classification keyed.
    let level (grants: Fuaran.DB.Grant list) (classification: string) : GrantLevel option =
        let levels =
            grants
            |> List.filter (fun g -> g.Classification = classification)
            |> List.map _.Level

        [ GrantLevel.RowLevel; GrantLevel.Keyed; GrantLevel.Aggregate ]
        |> List.tryFind (fun l -> List.contains l levels)

    /// Check one use against the grants; `Ok` carries every column it admitted, with its level.
    let checkUse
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
                        | AggInput -> Ok((c, GrantLevel.Aggregate) :: seen)
                    | Some GrantLevel.Keyed when (asKey lin).Contains c ->
                        match how with
                        | Expose usage -> Error(PolicyRefusal.KeyOnly(at, c, usage))
                        | Returned name -> Error(PolicyRefusal.KeyInResult(name, c))
                        | Key _
                        | Carry
                        | AggInput -> Ok((c, GrantLevel.Keyed) :: seen)
                    | Some level -> Ok((c, level) :: seen)))
            (Ok [])
        |> Result.map List.rev

    /// The columns `lin` carries that a grouping over it must floor: the row values of an aggregate-only
    /// column, its presence included, and a keyed column's values and picks (ruling 5 holds for both
    /// levels, D18). A keyed column's presence is not its value, and needs no floor (D20).
    let aggregateOnly (subject: Subject) (lin: Lin) : ColumnRef list =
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
    let walkGrants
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
                            | Bootstrap _
                            | Lttb _
                            | EnvelopeBin _ -> Ok floors

                        nextFloors
                        |> Result.bind (fun floors ->
                            advance at mark model ops flow step
                            |> Result.map (fun nextFlow -> nextFlow, admitted, floors, flow :: preFlows)))))
            (Ok(start, [], Map.empty, []))
        |> Result.map (fun (flow, admitted, floors, preFlowsRev) -> flow, admitted, floors, List.rev preFlowsRev)

    /// The written pipeline walked against the grants, and its result: every column it admitted,
    /// per grouping step that aggregates an aggregate-only column the `Of` columns that need a count,
    /// and the flow reaching each step.
    let grants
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
