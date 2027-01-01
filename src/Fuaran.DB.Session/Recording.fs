namespace Fuaran.DB.Session

open Fuaran.Core
open Fuaran.Compute
open Fuaran.DB

/// The recording rule (DECISIONS.md D9): a value is recorded only when every classification the
/// request reads is one the model marks recordable. What a request reads is the policy's own account
/// of it: every column the admitted pipeline reads (`PolicyRule.ColumnsGranted`) and every column a
/// row policy applied to it names. One decision per request covers its parameter values, its result
/// rows and the literals of its recorded pipelines, because a literal in a pipeline is lowered to a
/// parameter: recording one and withholding the other would publish what the rule withholds.
[<RequireQualifiedAccess>]
module Recording =

    /// Strip a join right-side collision suffix (`_right` or `_right_N` for N >= 2) emitted by
    /// `Fuaran.Compute.DataFrame.joinRightNames`, returning the base column name when present.
    let private stripJoinRightSuffix (name: string) : string option =
        if name.EndsWith("_right", System.StringComparison.Ordinal) && name.Length > 6 then
            Some(name.Substring(0, name.Length - 6))
        else
            let marker = "_right_"
            let idx = name.LastIndexOf(marker, System.StringComparison.Ordinal)

            if idx > 0 then
                let tail = name.Substring(idx + marker.Length)

                match
                    System.Int32.TryParse(
                        tail,
                        System.Globalization.NumberStyles.None,
                        System.Globalization.CultureInfo.InvariantCulture
                    )
                with
                | true, n when n >= 2 -> Some(name.Substring(0, idx))
                | _ -> None
            else
                None

    /// The columns an expression reads, once it is shown to be within the bounds.
    let private readsHeld (e: ColExpr) : string list =
        ExprBounds.require "Recording.reads" e
        Reads.ofExpr e

    /// The classifications a request reads, sorted and distinct: from the columns the policy granted
    /// and the columns every applied row policy names (including joined `_right` / `_right_N` columns).
    /// A predicate past `ExprBounds` raises `ExprBoundsException`: its columns cannot be read without
    /// walking it, and a partial answer would under-state what the request reads (DECISIONS.md D44). A
    /// request the policy admitted carries none.
    let reads (model: ModelNode) (applied: PolicyRule list) : string list =
        applied
        |> List.collect (fun rule ->
            match rule with
            | PolicyRule.ColumnsGranted columns -> columns |> List.map (fun (c, _) -> c.Classification)
            | PolicyRule.RowPolicyApplied(table, policy, _, predicate) ->
                match Model.tryTable table model with
                | None -> []
                | Some(node, _) ->
                    let cols = Model.columns node |> List.map snd
                    let colNames = cols |> List.map _.Name |> Set.ofList

                    // Columns named by the table's declared row policy (un-renamed) when present on the table.
                    let declaredNamed =
                        node.Children
                        |> List.collect (fun ch ->
                            match ch.Kind with
                            | NodeKind.RowPolicy rp when rp.Name = policy -> readsHeld rp.Predicate
                            | _ -> [])

                    // Columns named by the applied (possibly join-renamed) predicate, resolved back through
                    // `_right` / `_right_N` suffixes when no exact column name exists or after a join rename.
                    let predicateNamed =
                        readsHeld predicate
                        |> List.collect (fun n ->
                            match stripJoinRightSuffix n with
                            | Some baseName when Set.contains baseName colNames ->
                                if Set.contains n colNames then
                                    [ n; baseName ]
                                else
                                    [ baseName ]
                            | _ -> [ n ])

                    let matched = declaredNamed @ predicateNamed |> Set.ofList

                    cols
                    |> List.filter (fun c -> Set.contains c.Name matched)
                    |> List.map _.Classification
            | PolicyRule.GroupFloorApplied(_, _, columns) -> columns |> List.map _.Classification
            | PolicyRule.CostAdmitted _ -> [])
        |> List.distinct
        |> List.sort

    /// The name a redacted literal takes: a parameter slot no pipeline writes, numbered in order.
    let withheldSlot (n: int) : string = sprintf "withheld:%d" n

    let rec private redactExprLoop (count: int ref) (e: ColExpr) : ColExpr =
        let go = redactExprLoop count

        match e with
        | Lit _ ->
            count.Value <- count.Value + 1
            Param(withheldSlot count.Value)
        | Col _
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
        // A curve's literal knots (`Interpolate`) stay: they are the curve's constants, never a
        // runtime binding. `InterpolateParam` carries a parameter name with no bound values.
        // `InterpolateBound` carries runtime-bound `Cell list` values (written by
        // `Transform.substituteListParams`), so it is redacted to `InterpolateParam` with a
        // withheld slot, stripping every bound cell value.
        | Interpolate(x, knots, kind, outside) -> Interpolate(go x, knots, kind, outside)
        | InterpolateParam(x, n, kind, outside) -> InterpolateParam(go x, n, kind, outside)
        | InterpolateBound(x, _, _, kind, outside) ->
            let x' = go x
            count.Value <- count.Value + 1
            InterpolateParam(x', withheldSlot count.Value, kind, outside)
        | Call(name, args) -> Call(name, List.map go args)
        | Arg _ -> e

    /// One expression redacted, once it is shown to be within `ExprBounds`. An expression past them is
    /// withheld whole, as one `withheld:N` slot: the walk that would redact it recurses once per path
    /// through it, and a request refused for its size is recorded all the same (DECISIONS.md D44), so
    /// nothing of it is kept, and no literal can survive.
    let private redactHeld (count: int ref) (e: ColExpr) : ColExpr =
        match ExprBounds.check e with
        | Ok() -> redactExprLoop count e
        | Error _ ->
            count.Value <- count.Value + 1
            Param(withheldSlot count.Value)

    /// Redact literal values and runtime-bound interpolation cells inside one `ColExpr`, returning
    /// the redacted expression and how many values were replaced by `withheld:N` slots. An expression
    /// past `ExprBounds` is replaced whole by one slot (counted once).
    let redactExpr (expr: ColExpr) : ColExpr * int =
        let count = ref 0
        let redacted = redactHeld count expr
        redacted, count.Value

    let private redactSource (count: int ref) (s: DataSource) : DataSource =
        match s with
        | Ref _ -> s
        | Embedded _ ->
            count.Value <- count.Value + 1
            Ref(withheldSlot count.Value)

    let private redactStep (count: int ref) (t: Transform) : Transform =
        match t with
        | Filter p -> Filter(redactHeld count p)
        | Derive(n, e) -> Derive(n, redactHeld count e)
        | Join(s, on, kind) -> Join(redactSource count s, on, kind)
        | Union s -> Union(redactSource count s)
        | Intersect s -> Intersect(redactSource count s)
        | Except s -> Except(redactSource count s)
        // A definition's body and its literal defaults are redacted: expansion inlines both into the
        // expressions that use them, where they can be bound for a source.
        | Define fd ->
            Define
                { fd with
                    Params =
                        fd.Params
                        |> List.map (fun p ->
                            match p.Default with
                            | Some(Slot.Lit _) ->
                                count.Value <- count.Value + 1

                                { p with
                                    Default = Some(Slot.Param(withheldSlot count.Value)) }
                            | Some(Slot.Param _)
                            | None -> p)
                    Body = redactHeld count fd.Body }
        // A fit's and a prediction's terms and offset are redacted like a derive's expression; their
        // control slots stay, as a `Limit`'s do. A prediction's embedded model source is withheld.
        | Fit spec -> Fit(FitSpec.mapExprs (redactHeld count) spec)
        | Predict spec ->
            let spec = PredictSpec.mapExprs (redactHeld count) spec

            Predict
                { spec with
                    Model =
                        match spec.Model with
                        | PredictModel.Training s -> PredictModel.Training(redactSource count s)
                        | PredictModel.Coefficients s -> PredictModel.Coefficients(redactSource count s) }
        // A clustering's features are redacted like a fit's terms; its count and seed stay, as a fit's
        // control slots do. A resampling carries no expression: its aggregates name columns only. Nor does
        // a downsampling, whose target stays as a `Limit`'s count does: its refused request is recorded.
        | KMeans spec -> KMeans(KMeansSpec.mapExprs (redactHeld count) spec)
        | Bootstrap _
        | Lttb _
        | EnvelopeBin _
        | Project _
        | GroupBy _
        | Window _
        | Pivot _
        | Unpivot _
        | Sort _
        | Distinct
        | Limit _ -> t

    /// A pipeline with every literal value and every embedded operand replaced by a numbered withheld
    /// slot, and how many were replaced. What remains is the pipeline's shape: its columns, verbs,
    /// operators and named parameters, none of which is a value read from or bound for a source.
    let redact (pipeline: Transform list) : Transform list * int =
        let count = ref 0
        let redacted = pipeline |> List.map (redactStep count)
        redacted, count.Value

    /// Rules with every applied row policy's predicate redacted the same way, continuing the count.
    let redactRules (start: int) (rules: PolicyRule list) : PolicyRule list * int =
        let count = ref start

        let redacted =
            rules
            |> List.map (fun rule ->
                match rule with
                | PolicyRule.RowPolicyApplied(table, policy, at, predicate) ->
                    PolicyRule.RowPolicyApplied(table, policy, at, redactHeld count predicate)
                | PolicyRule.ColumnsGranted _
                | PolicyRule.GroupFloorApplied _
                | PolicyRule.CostAdmitted _ -> rule)

        redacted, count.Value

    /// A fingerprint reading with the change value of every table whose change column is not
    /// recordable set to `Null`, and the tables so withheld. A counter's position and a file's
    /// metadata are not column values, and are recorded whole.
    let fingerprint
        (model: ModelNode)
        (recordable: string list)
        (m: FingerprintMethod)
        (reading: FingerprintReading)
        : FingerprintReading * string list =
        match m, reading with
        | FingerprintMethod.RowCountMaxChange pairs, FingerprintReading.Tables rows ->
            // the classification of each table's change column, by the table's physical identifier
            let classOf =
                pairs
                |> List.choose (fun (tableId, columnId) ->
                    match ModelNode.tryFind tableId model, Model.tryColumn columnId model with
                    | Some t, Some(_, c) ->
                        match t.Kind with
                        | NodeKind.Table spec -> Some(spec.Physical, c.Classification)
                        | NodeKind.Key _
                        | NodeKind.Lookup _
                        | NodeKind.AppendOnly _
                        | NodeKind.Model _
                        | NodeKind.Source _
                        | NodeKind.Column _
                        | NodeKind.Join _
                        | NodeKind.Measure _
                        | NodeKind.RowPolicy _
                        | NodeKind.Limit _ -> None
                    | _ -> None)
                |> Map.ofList

            let withheld (table: string) =
                match Map.tryFind table classOf with
                | Some c -> not (List.contains c recordable)
                | None -> true

            let kept =
                rows
                |> List.map (fun r -> if withheld r.Table then { r with MaxChange = Null } else r)

            FingerprintReading.Tables kept, rows |> List.filter (fun r -> withheld r.Table) |> List.map _.Table
        | FingerprintMethod.ChangeCounter, _
        | FingerprintMethod.FileStat _, _
        | FingerprintMethod.RowCountMaxChange _, _ -> reading, []
