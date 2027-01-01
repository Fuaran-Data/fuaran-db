namespace Fuaran.DB

open Fuaran.Core
open Fuaran.Compute

module internal PolicyLimits =
    // ---- cost limits ----

    let limitsOf (node: ModelNode) : LimitSpec list =
        node.Children
        |> List.choose (fun n ->
            match n.Kind with
            | NodeKind.Limit l -> Some l
            | NodeKind.Key _
            | NodeKind.Lookup _
            | NodeKind.AppendOnly _
            | NodeKind.Model _
            | NodeKind.Source _
            | NodeKind.Table _
            | NodeKind.Column _
            | NodeKind.Join _
            | NodeKind.Measure _
            | NodeKind.RowPolicy _ -> None)

    let tightestUpper (values: int list) : int option =
        if List.isEmpty values then None else Some(List.min values)

    let tightestLower (values: int list) : int option =
        if List.isEmpty values then None else Some(List.max values)

    /// Whether a step can return more rows than reach it. Only these may not follow the bounding `Limit`.
    let grows (step: Transform) : bool =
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
        // A downsampling keeps some of its input rows (DECISIONS.md D50).
        | Lttb _
        | EnvelopeBin _ -> false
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
    let bounding (pipeline: Transform list) : (int * Slot<int>) option =
        let rec back (steps: (int * Transform) list) =
            match steps with
            | [] -> None
            | (i, Limit(n, _)) :: _ -> Some(i + 1, n)
            | (_, step) :: rest -> if grows step then None else back rest

        back (pipeline |> List.indexed |> List.rev)

    let groupKeys (step: Transform) : int =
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
        | Define _
        | Lttb _
        | EnvelopeBin _ -> 0

    let isJoin (step: Transform) : bool =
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
        // Each reads only the rows reaching it (DECISIONS.md D23, D50).
        | KMeans _
        | Bootstrap _
        | Lttb _
        | EnvelopeBin _ -> false

    let cost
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
