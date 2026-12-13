namespace Fuaran.DB

open Fuaran.Core
open Fuaran.Compute
open PolicyLineage
open PolicyGrants
open PolicyLimits
open PolicyFloor

module internal PolicyAdmit =
    // ---- admission ----

    /// A refusal about one of a grouped operand's steps, placed at the step of the join that brings the
    /// operand in: the operand is part of that step (DECISIONS.md D16).
    let atJoin (j: int) (r: PolicyRefusal) : PolicyRefusal =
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
    type Joined =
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
    let joinedOperands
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
                            { Operand = o
                              At = at
                              Node = node
                              Spec = spec
                              Out = out
                              Admitted = admitted
                              Floors = floors
                              PreFlows = preFlows }
                            :: seen)))
            (Ok [])
        |> Result.map List.rev

    /// Every expression of the pipeline within `ExprBounds` (DECISIONS.md D35): each written step's, and
    /// each grouped operand's, at the step that brings it in. It runs before the pipeline check, the first
    /// walk that recurses through an expression whole.
    let withinExprBounds (operands: Operand list) (pipeline: Transform list) : Result<unit, PolicyRefusal> =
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
            Reads.exprsOf step @ operandExprs step
            |> List.tryPick (fun e ->
                match ExprBounds.check e with
                | Error b -> Some(PolicyRefusal.ExpressionTooLarge(ExprSite.Step(i + 1), b))
                | Ok() -> None))
        |> function
            | Some r -> Error r
            | None -> Ok()

    /// The column authorisation, the first half of admission: grants held, the expression bounds, the
    /// pipeline against the model, then the column grants step by step and the result. `Ok` carries
    /// the source table, every column admitted with its level, the grouping steps that need a floor,
    /// and the grouped operands the pipeline joins.
    let authorise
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
            withinExprBounds operands pipeline
            |> Result.bind (fun () ->
                PipelineCheck.checkWith model operands source pipeline
                |> Result.mapError PolicyRefusal.Pipeline)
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

    type SafeStage =
        | PreGroup
        | PostGroup
        | Projected
        | Sorted
        | Limited

    let isRestrictedLevel (lvl: GrantLevel) =
        lvl = GrantLevel.Aggregate || lvl = GrantLevel.Keyed

    let linHasRestricted (subject: Subject) (l: Lin) : bool =
        (l.Raw + l.Agg + l.Tested + l.Picked)
        |> Set.exists (fun c ->
            match level subject.Grants c.Classification with
            | Some lvl -> isRestrictedLevel lvl
            | None -> false)

    let checkSafePipeline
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

    let checkSafeAggregate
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

    let checkDifferencing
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
                                    (PolicyVocab.listed cols)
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
    /// grants held, the expression bounds (D35), the pipeline and its operands against the model, the
    /// column grants step by step (an operand's at the join that brings it in) and then the result,
    /// `SafeAggregate` normal form (Tier 2 `AdHoc` over `Aggregate`/`Keyed` columns), the group floor,
    /// single-query differencing closure (`MinGroupSize > 1`), the row policies (each predicate held to
    /// the expression bounds first), the cost limits.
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
                        |> collectResults (fun j -> bound subject j.Spec j.Node |> Result.map (fun h -> j, h))
                        |> Result.map (fun operandHeads -> heads, operandHeads))
                    |> Result.bind (fun (heads, operandHeads) ->
                        List.zip flows (pipeline |> List.indexed |> List.map (fun (i, s) -> i + 1, s))
                        |> collectResults (fun (flow, st) -> afterStep model subject flow st)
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
                            let stepsAcc = ResizeArray<Transform>(headSteps)
                            let rulesAcc = ResizeArray<PolicyRule>()
                            let mutable positions = Map.empty

                            for (i, step), policies in List.zip (pipeline |> List.indexed) after do
                                positions <- Map.add (i + 1) (stepsAcc.Count + 1) positions

                                let written, floorRules =
                                    match Map.tryFind (i + 1) floors, limits.MinGroupSize with
                                    | Some(keys, aggs, needs), Some f ->
                                        floored f keys aggs needs, [ floorRule (i + 1) f needs ]
                                    | Some _, None
                                    | None, _ -> [ step ], []

                                stepsAcc.AddRange(written)
                                rulesAcc.AddRange(floorRules)

                                let basePos = stepsAcc.Count

                                policies
                                |> List.iteri (fun j (t, p, pred) ->
                                    rulesAcc.Add(PolicyRule.RowPolicyApplied(t, p, basePos + j + 1, pred))
                                    stepsAcc.Add(Filter pred))

                            List.ofSeq stepsAcc, List.ofSeq rulesAcc, positions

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
