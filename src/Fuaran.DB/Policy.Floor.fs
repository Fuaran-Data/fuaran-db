namespace Fuaran.DB

open Fuaran.Core
open Fuaran.Compute
open PolicyLineage

module internal PolicyFloor =
    // ---- row policy ----

    /// An expression with its column names mapped — how a joined table's policy follows the
    /// evaluator's renaming of a colliding column.
    let rec renameCols (f: string -> string) (e: ColExpr) : ColExpr =
        let go = renameCols f

        match e with
        | Col c -> Col(f c)
        | Lit _
        | Param _
        | Now _ -> e
        | Binary(op, a, b) -> Binary(op, go a, go b)
        | Not x -> Not(go x)
        | IsNull x -> IsNull(go x)
        | Cast(ty, x) -> Cast(ty, go x)
        | Convert(x, u) -> Convert(go x, u)
        | Rounded(x, r) -> Rounded(go x, r)
        | InParam(x, n) -> InParam(go x, n)
        | Coalesce xs -> Coalesce(List.map go xs)
        | ApplyFn(fn, xs) -> ApplyFn(fn, List.map go xs)
        | Case(cases, els) -> Case(cases |> List.map (fun (w, t) -> go w, go t), go els)
        | InList(x, items) -> InList(go x, List.map go items)
        | Quotient(a, b, r) -> Quotient(go a, go b, r)
        | Interpolate(x, knots, kind, outside) -> Interpolate(go x, knots, kind, outside)
        | InterpolateParam(x, n, kind, outside) -> InterpolateParam(go x, n, kind, outside)
        | InterpolateBound(x, n, value, kind, outside) -> InterpolateBound(go x, n, value, kind, outside)
        | Call(name, args) -> Call(name, List.map go args)
        | Arg _ -> e

    let policiesOf (node: ModelNode) : RowPolicySpec list =
        node.Children
        |> List.choose (fun n ->
            match n.Kind with
            | NodeKind.RowPolicy p -> Some p
            | NodeKind.Key _
            | NodeKind.Lookup _
            | NodeKind.AppendOnly _
            | NodeKind.Model _
            | NodeKind.Source _
            | NodeKind.Table _
            | NodeKind.Column _
            | NodeKind.Join _
            | NodeKind.Measure _
            | NodeKind.Limit _ -> None)

    /// A table's row policies with the subject's attributes substituted; a predicate past `ExprBounds`
    /// (DECISIONS.md D35), refused before the substitution walks it; or the attribute missing.
    let bound (subject: Subject) (table: TableSpec) (node: ModelNode) : Result<(string * ColExpr) list, PolicyRefusal> =
        policiesOf node
        |> List.fold
            (fun acc p ->
                acc
                |> Result.bind (fun done' ->
                    match ExprBounds.check p.Predicate with
                    | Error b -> Error(PolicyRefusal.ExpressionTooLarge(ExprSite.RowPolicy(table.Name, p.Name), b))
                    | Ok() ->
                        let pred = ColExpr.substitute subject.Attributes p.Predicate

                        match ColExpr.paramsOf pred with
                        | a :: _ ->
                            Error(
                                PolicyRefusal.AttributeMissing(
                                    table.Name,
                                    p.Name,
                                    a,
                                    subject.Attributes |> Map.toList |> List.map fst
                                )
                            )
                        | [] -> Ok((p.Name, pred) :: done')))
            (Ok [])
        |> Result.map List.rev

    /// The filters to apply right after written step `step`, which brings in `source`: the table's
    /// policies over the post-join names, for an inner join; a refusal for any other step.
    let afterStep
        (model: ModelNode)
        (subject: Subject)
        (flow: Flow)
        (index: int, step: Transform)
        : Result<(string * string * ColExpr) list, PolicyRefusal> =
        match Reads.operandOf step with
        | None -> Ok []
        | Some(Embedded _) -> Ok []
        | Some(Ref name) ->
            match Model.tryTable name model with
            | None -> Ok []
            | Some(node, spec) ->
                bound subject spec node
                |> Result.bind (fun policies ->
                    match policies with
                    | [] -> Ok []
                    | (first, _) :: _ ->
                        let refuse why =
                            Error(PolicyRefusal.PolicyUnwrappable(index, spec.Name, first, why))

                        match step with
                        | Join(_, _, Inner) ->
                            let leftNames = flow.Cols |> List.map fst
                            let rightCols = Model.columns node |> List.map (fun (_, c) -> c.Name)

                            let rightMap =
                                List.zip rightCols (DataFrame.joinRightNames leftNames rightCols) |> Map.ofList

                            let joinedName (c: string) =
                                Map.tryFind c rightMap |> Option.defaultValue c

                            Ok(policies |> List.map (fun (p, pred) -> spec.Name, p, renameCols joinedName pred))
                        | Join(_, _, how) ->
                            refuse (
                                sprintf
                                    "a %A join keeps or tests rows of the table that a filter after it cannot remove"
                                    how
                            )
                        | Union _
                        | Intersect _
                        | Except _ ->
                            refuse "a set operation compares or adds the table's rows whole, before any filter"
                        | Predict _ ->
                            refuse "a prediction reads the table's rows whole as its model, before any filter"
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
                        | Define _
                        | Fit _
                        | KMeans _
                        | Bootstrap _
                        | Lttb _
                        | EnvelopeBin _ -> Ok [])

    // ---- the group floor ----

    let fresh (taken: string list) (stem: string) : string =
        let rec go (name: string) =
            if List.contains name taken then go (name + "_") else name

        go stem

    /// A grouping rewritten to drop a group for too few contributors, not for none (DECISIONS.md D21):
    /// each counted input has no contributor or at least `floor`, and, above a floor of 1, some input
    /// has at least `floor`, which shows the group has at least `floor` rows. A count of zero is then a
    /// fact about that many rows, of the kind a count at the floor already answers; with one input the
    /// two conditions are one comparison, as they were before D21. At a floor of 1 every group has a row
    /// to show, and the floor drops nothing.
    let floored (floor: int) (keys: string list) (aggs: Agg list) (needs: (string * ColumnRef list) list) =
        let taken = keys @ (aggs |> List.map _.Name)

        let counts =
            needs
            |> List.mapi (fun j (o, _) ->
                { Name = fresh taken (sprintf "floor_count_%d" (j + 1))
                  Fn = Count
                  Of = o
                  Weight = None })

        let atFloor (c: Agg) = Binary(Ge, Col c.Name, Lit(Int floor))

        let noneOrAtFloor (c: Agg) =
            Binary(Or, Binary(Eq, Col c.Name, Lit(Int 0)), atFloor c)

        let keep =
            match counts with
            | [ c ] when floor > 1 -> atFloor c
            | _ ->
                (counts |> List.map noneOrAtFloor)
                @ (if floor > 1 then
                       [ counts |> List.map atFloor |> List.reduce (fun a b -> Binary(Or, a, b)) ]
                   else
                       [])
                |> List.reduce (fun a b -> Binary(And, a, b))

        [ GroupBy(keys, aggs @ counts)
          Filter keep
          Project(taken |> List.map (fun n -> n, n)) ]
