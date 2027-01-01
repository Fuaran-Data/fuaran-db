namespace Fuaran.DB

open Fuaran.Core
open Fuaran.Compute

module internal PolicyLineage =
    // ---- column lineage: which model columns a name at a step carries ----

    /// The model columns a name carries: as row values (`Raw`), and folded into an aggregate (`Agg`).
    /// `Picked` is the part of `Agg` folded into an aggregate whose answer is one of the group's values
    /// (`Min`, `Max`, `Median`): under a keyed grant that answer is a key (D18), under any other it
    /// is an aggregate. `Tested` is the model columns whose presence, and nothing else of them, the
    /// value answers (D20): under a keyed grant that answer is not the key, under any other it is the
    /// column's row value, as it was. `Exact` is the model column a name carries unchanged, through
    /// renames, grouping keys and joins and never through a derivation: the only kind of name whose
    /// presence a presence test answers.
    type Lin =
        { Raw: Set<ColumnRef>
          Agg: Set<ColumnRef>
          Picked: Set<ColumnRef>
          Tested: Set<ColumnRef>
          Exact: ColumnRef option }

    let noLin =
        { Raw = Set.empty
          Agg = Set.empty
          Picked = Set.empty
          Tested = Set.empty
          Exact = None }

    let rawLin (c: ColumnRef) = { noLin with Raw = Set.singleton c }

    let join (a: Lin) (b: Lin) =
        { Raw = a.Raw + b.Raw
          Agg = a.Agg + b.Agg
          Picked = a.Picked + b.Picked
          Tested = a.Tested + b.Tested
          Exact = if a.Exact = b.Exact then a.Exact else None }

    /// What a name carries that a keyed grant holds as a key's value: its row values and its picks.
    let asKey (l: Lin) = l.Raw + l.Picked

    /// The names flowing at a step, each with its lineage. `Rest` is the lineage of names a walk
    /// cannot list (after a pivot). `Keys` is the model columns the rows are grouped or joined on
    /// since the last grouping that is not keyed on them: the grain a keyed grant keeps out of the
    /// result (D18).
    type Flow =
        { Cols: (string * Lin) list
          Rest: Lin option
          Keys: Set<ColumnRef> }

    let noFlow =
        { Cols = []
          Rest = None
          Keys = Set.empty }

    let collectResults (f: 'a -> Result<'b, 'e>) (xs: 'a list) : Result<'b list, 'e> =
        let rec go acc =
            function
            | [] -> Ok(List.rev acc)
            | x :: rest ->
                match f x with
                | Ok y -> go (y :: acc) rest
                | Error e -> Error e

        go [] xs

    let linOf (at: PolicySite) (flow: Flow) (name: string) : Result<Lin, PolicyRefusal> =
        match flow.Cols |> List.tryFind (fun (n, _) -> n = name) with
        | Some(_, l) -> Ok l
        | None ->
            match flow.Rest with
            | Some l -> Ok l
            | None -> Error(PolicyRefusal.UnresolvedColumnLineage(at, name))

    let linOfAll (at: PolicySite) (flow: Flow) (names: string list) : Result<Lin, PolicyRefusal> =
        collectResults (linOf at flow) names |> Result.map (List.fold join noLin)

    let everything (flow: Flow) : Lin list =
        (flow.Cols |> List.map snd) @ Option.toList flow.Rest

    let upsert (name: string) (lin: Lin) (cols: (string * Lin) list) =
        if cols |> List.exists (fun (n, _) -> n = name) then
            cols |> List.map (fun (n, l) -> if n = name then n, lin else n, l)
        else
            cols @ [ name, lin ]

    /// The lineage of the columns a projection withholds from `table`: one column no grant can name,
    /// classified `mark`, which the projection's own grants never hold (Phase 1907).
    let withheldLin (mark: string) (table: string) : Lin =
        rawLin
            { Table = table
              Column = ""
              Classification = mark }

    /// A table's columns as a read of it starts. Under a projection (`mark`), the table may hold columns
    /// the projection withholds, so a read of it carries them as the walk's `Rest`: a use of every
    /// column of the rows meets them, and a projection to named columns drops them.
    let tableFlow (mark: string option) (node: ModelNode) (spec: TableSpec) : Flow =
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

    let operandFlow (mark: string option) (model: ModelNode) (ops: Map<string, Flow>) (source: DataSource) : Flow =
        match source with
        | Ref name ->
            // A grouped operand flows out as its own pipeline left it (DECISIONS.md D16).
            match Map.tryFind name ops, Model.tryTable name model with
            | Some flow, _ -> flow
            | None, Some(node, spec) -> tableFlow mark node spec
            | None, None -> noFlow
        | Embedded _ -> noFlow

    let joinRest (a: Lin option) (b: Lin option) : Lin option =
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
    let presenceOf (e: ColExpr) : string option =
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
    let rec exprLins (at: PolicySite) (flow: Flow) (tests: bool) (e: ColExpr) : Result<Lin list, PolicyRefusal> =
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
    let computed (at: PolicySite) (flow: Flow) (step: Transform) (groupBy: string list) =
        linOfAll at flow (Reads.ofStep step |> Result.defaultValue [])
        |> Result.bind (fun read ->
            collectResults (fun k -> linOf at flow k |> Result.map (fun l -> k, l)) groupBy
            |> Result.map (fun keys ->
                let stats (names: string list) = names |> List.map (fun n -> n, read)
                read, keys, keys |> List.map (snd >> asKey) |> Set.unionMany, stats))

    /// The refusal of a step no rule of the policy decides yet (DECISIONS.md D50). The pipeline check
    /// refuses it before the policy walks anything; a walk that meets one all the same answers this, never
    /// a use or a lineage.
    let notAdmitted (at: PolicySite) (step: Transform) : PolicyRefusal =
        let place =
            match at with
            | PolicySite.Step n -> n
            | PolicySite.Result -> 0

        PolicyRefusal.Pipeline(PipelineRefusal.StepNotAdmitted(place, Transform.verbName step))

    /// The lineage flowing out of one step.
    let advance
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
                                | Mean
                                | WeightedSum
                                | WeightedMean -> Set.intersect (asKey l) groupKeys
                                | Count
                                | StdDev
                                | CountDistinct
                                | WeightedVariance
                                | EffectiveN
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
        | Lttb _
        | EnvelopeBin _ -> Error(notAdmitted at step)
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
