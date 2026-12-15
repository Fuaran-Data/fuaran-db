namespace Fuaran.DB.Conformance

open Fuaran.Core
open Fuaran.Compute
open Fuaran.DB
open Fuaran.DB.ModelProjection

/// The projection's laws (`validator:Fuaran.DB.ModelProjection.Laws`), over generated models,
/// grants and pipelines: the projection is total, pure and idempotent, monotone in the grants,
/// and a well-formed model; it never carries what it withholds, and two models that differ only
/// there project to the same bytes; its wire round-trips; more grants are never a breaking drift,
/// except a keyed grant governing an aggregate one, which always is (D18);
/// and a pipeline the projection admits is one the custodian's column authorisation admits, with
/// the same columns at the same levels. Each verdict the laws read carries Core's sample-adequacy
/// guard, so a generator that never reached it is red.
[<RequireQualifiedAccess>]
module ModelProjectionLaws =

    /// One generated case: the custodian's model; a twin that differs from it only in what the
    /// grants cannot read; the subject's grants and a wider set; a pipeline over one source.
    type Case =
        { Model: ModelNode
          Twin: ModelNode
          Grants: Fuaran.DB.Grant list
          Wider: Fuaran.DB.Grant list
          Source: DataSource
          Pipeline: Transform list }

    let private family = "ModelProjectionLaws"

    let private covers (wide: GrantLevel option) (narrow: GrantLevel option) =
        match narrow, wide with
        | None, _
        | _, Some GrantLevel.RowLevel -> true
        | Some n, Some w -> n = w
        | Some _, None -> false

    /// The classifications every generated model declares; no one is a substring of another, so a
    /// withheld one is found in a projection's text only if it is there.
    let classifications = [ "cls-open"; "cls-staff"; "cls-secret" ]

    let private tableNames = [ "tbl_x"; "tbl_y"; "tbl_z" ]

    // Names the evaluator's join suffix can collide with are drawn on purpose.
    let private columnNames = [ "a"; "b"; "v"; "w"; "a_right"; "k_right" ]

    let private types = [ IntType; FloatType; StringType; DecimalType; Int64Type ]

    let private leaf (id: string) (kind: NodeKind) : ModelNode = { Id = id; Kind = kind; Children = [] }

    let private column (table: string) (i: int) (name: string) (ty: ColumnType) (cls: string) : ModelNode =
        leaf
            ("c:" + table + "." + name)
            (NodeKind.Column(ColumnSpec.create name (sprintf "PHYS_%s_%d" (name.ToUpperInvariant()) i) ty cls))

    let private draw (r0: ConfRng.T) : Case * ConfRng.T =
        let r = ref r0

        let below (n: int) =
            let v, r' = ConfRng.intBelow n r.Value
            r.Value <- r'
            v

        let chance (k: int) = below k = 0
        let pick (xs: 'a list) = List.item (below (List.length xs)) xs

        let shuffled (xs: 'a list) =
            let s, r' = ConfRng.shuffle xs r.Value
            r.Value <- r'
            s

        let tables =
            tableNames
            |> List.take (2 + below 2)
            |> List.mapi (fun i t ->
                // a third of the tables hold a column named as the join would suffix another of
                // theirs, ahead of it and classified apart from it, so a withheld one can take a
                // readable one's joined name
                let extra =
                    if chance 3 then
                        let apart = shuffled classifications
                        [ "a_right", pick types, List.item 0 apart; "a", pick types, List.item 1 apart ]
                    else
                        shuffled columnNames
                        |> List.take (1 + below 4)
                        |> List.map (fun n -> n, pick types, pick classifications)

                let columns =
                    column t i "k" IntType (pick classifications)
                    :: (extra |> List.map (fun (n, ty, cls) -> column t i n ty cls))

                let names = "k" :: (extra |> List.map (fun (n, _, _) -> n))

                let policy =
                    if chance 3 then
                        [ leaf
                              ("p:" + t)
                              (NodeKind.RowPolicy
                                  { Name = "only-" + t
                                    Predicate = Binary(Eq, Col(pick names), Lit(Int 1)) }) ]
                    else
                        []

                let limit =
                    if chance 4 then
                        [ leaf ("l:" + t) (NodeKind.Limit(LimitSpec.rows ("rows-" + t) (10 + below 90))) ]
                    else
                        []

                { Id = "t:" + t
                  Kind =
                    NodeKind.Table
                        { Name = t
                          Physical = sprintf "PHYS_T%d" i }
                  Children = columns @ policy @ limit })

        let main, aux =
            if List.length tables = 3 && chance 3 then
                List.take 2 tables, [ List.last tables ]
            else
                tables, []

        let source (id: string) (name: string) (ts: ModelNode list) =
            { Id = id
              Kind =
                NodeKind.Source
                    { Name = name
                      Fingerprint =
                        if chance 3 then
                            Some FingerprintMethod.ChangeCounter
                        else
                            None }
              Children = ts }

        let relations =
            [ for i, a in List.indexed tables do
                  for j, b in List.indexed tables do
                      if i < j && not (chance 3) then
                          let second =
                              match
                                  Model.columns a |> List.tryFind (fun (_, c) -> c.Name = "a"),
                                  Model.columns b |> List.tryFind (fun (_, c) -> c.Name = "a")
                              with
                              | Some(ca, sa), Some(cb, sb) when sa.Type = sb.Type && chance 3 -> [ ca.Id, cb.Id ]
                              | _ -> []

                          yield
                              leaf
                                  (sprintf "j:%d-%d" i j)
                                  (NodeKind.Join
                                      { Name = sprintf "rel_%d_%d" i j
                                        Left = a.Id
                                        Right = b.Id
                                        On = ("c:" + ModelNode.name a + ".k", "c:" + ModelNode.name b + ".k") :: second }) ]

        let measures =
            tables
            |> List.indexed
            |> List.filter (fun _ -> chance 2)
            |> List.map (fun (i, t) ->
                let numeric =
                    Model.columns t
                    |> List.filter (fun (_, c) ->
                        match c.Type with
                        | IntType
                        | FloatType
                        | DecimalType
                        | Int64Type -> true
                        | BoolType
                        | StringType
                        | DateType
                        | TimestampType _ -> false)

                let c, fn =
                    match numeric with
                    | [] -> fst (List.head (Model.columns t)), Count
                    | xs -> fst (pick xs), Sum

                leaf
                    (sprintf "x:%d" i)
                    (NodeKind.Measure
                        { Name = sprintf "msr_%d" i
                          Fn = fn
                          Column = c.Id }))

        let model =
            { Id = "m:custodian"
              Kind =
                NodeKind.Model
                    { Name = "custodian"
                      Classifications = classifications
                      Recordable = classifications |> List.filter (fun _ -> chance 2) }
              Children =
                [ source "s:main" "main" main ]
                @ (if List.isEmpty aux then
                       []
                   else
                       [ source "s:aux" "aux" aux ])
                @ relations
                @ measures
                @ (if chance 2 then
                       [ leaf "l:model" (NodeKind.Limit(LimitSpec.rows "rows" 1000)) ]
                   else
                       []) }

        let grants =
            [ for c in classifications do
                  match below 4 with
                  | 0 -> ()
                  | 1 ->
                      yield
                          { Classification = c
                            Level = GrantLevel.Aggregate }
                  | 2 ->
                      yield
                          { Classification = c
                            Level = GrantLevel.Keyed }
                  | _ ->
                      yield
                          { Classification = c
                            Level = GrantLevel.RowLevel }

                      if chance 4 then
                          yield
                              { Classification = c
                                Level = GrantLevel.Aggregate } ]
            @ (if chance 6 then
                   [ { Classification = "cls-elsewhere"
                       Level = GrantLevel.RowLevel } ]
               else
                   [])

        let wider =
            grants
            @ [ { Classification = pick classifications
                  Level = pick [ GrantLevel.Aggregate; GrantLevel.Keyed; GrantLevel.RowLevel ] } ]

        // The twin: every physical identifier, policy, limit, fingerprint and recording rule moved,
        // and, where a classification is unreadable, a column of it in every table and a table of
        // it related to the first.
        let unreadable =
            classifications |> List.filter (fun c -> Policy.level grants c |> Option.isNone)

        let rec twin (n: ModelNode) : ModelNode =
            let kind =
                match n.Kind with
                | NodeKind.Model s ->
                    NodeKind.Model
                        { s with
                            Recordable = classifications |> List.except s.Recordable }
                | NodeKind.Source s ->
                    NodeKind.Source
                        { s with
                            Fingerprint =
                                match s.Fingerprint with
                                | Some _ -> None
                                | None -> Some(FingerprintMethod.FileStat true) }
                | NodeKind.Table t ->
                    NodeKind.Table
                        { t with
                            Physical = t.Physical + "_TWIN" }
                | NodeKind.Column c ->
                    NodeKind.Column
                        { c with
                            Physical = c.Physical + "_TWIN" }
                | NodeKind.RowPolicy p ->
                    NodeKind.RowPolicy
                        { p with
                            Predicate = Binary(Ne, Col "k", Lit(Int 2)) }
                | NodeKind.Limit l -> NodeKind.Limit { l with MaxRows = l.MaxRows + 1 }
                | NodeKind.Key _
                | NodeKind.Lookup _
                | NodeKind.AppendOnly _
                | NodeKind.Join _
                | NodeKind.Measure _ -> n.Kind

            let hidden =
                match n.Kind, unreadable with
                | NodeKind.Table t, cls :: _ -> [ column t.Name 9 "zz_hidden" StringType cls ]
                | _ -> []

            { n with
                Kind = kind
                Children = (n.Children |> List.map twin) @ hidden }

        let twinModel =
            match unreadable with
            | [] -> twin model
            | cls :: _ ->
                let t = twin model

                let hiddenTable =
                    { Id = "t:tbl_hidden"
                      Kind =
                        NodeKind.Table
                            { Name = "tbl_hidden"
                              Physical = "PHYS_HIDDEN" }
                      Children = [ column "tbl_hidden" 8 "k" IntType cls ] }

                let first = List.head tables

                let related =
                    leaf
                        "j:hidden"
                        (NodeKind.Join
                            { Name = "rel_hidden"
                              Left = first.Id
                              Right = hiddenTable.Id
                              On = [ "c:" + ModelNode.name first + ".k", "c:tbl_hidden.k" ] })

                { t with
                    Children =
                        (t.Children
                         |> List.map (fun s ->
                             if s.Id = "s:main" then
                                 { s with
                                     Children = s.Children @ [ hiddenTable ] }
                             else
                                 s))
                        @ [ related ] }

        // The pipeline: over one table, its steps reading names from anywhere in the model, often a
        // first projection to readable columns, and joins along declared relations.
        let start = pick tables

        let readableOf (t: ModelNode) =
            Model.columns t
            |> List.filter (fun (_, c) -> Policy.level grants c.Classification |> Option.isSome)
            |> List.map (fun (_, c) -> c.Name)

        let allNames =
            (tables |> List.collect (Model.columns >> List.map (fun (_, c) -> c.Name)))
            @ [ "k"; "nope" ]
            |> List.distinct

        let nameOf (id: string) =
            ModelNode.tryFind id model
            |> Option.map ModelNode.name
            |> Option.defaultValue id

        let relatedTo =
            Model.joins model
            |> List.choose (fun (_, j) ->
                if j.Left = start.Id then
                    Some(j.Right, j.On |> List.map (fun (l, r) -> nameOf l, nameOf r))
                elif j.Right = start.Id then
                    Some(j.Left, j.On |> List.map (fun (l, r) -> nameOf r, nameOf l))
                else
                    None)

        let joinStep () =
            match relatedTo with
            | [] -> Distinct
            | xs ->
                let other, on = pick xs
                Join(Ref(nameOf other), on, pick [ Inner; Inner; Left; Semi; Anti ])

        // A join the requester can have admitted: the left rows named first, keys included, and
        // the joined rows named after it. Half the time the left rows are not named first, which
        // the projection must refuse whenever the right table names a column the left may hide.
        let namedJoin () =
            match relatedTo with
            | [] -> None
            | xs ->
                let other, on = pick xs
                let readable = readableOf start
                let keys = on |> List.map fst

                if keys |> List.forall (fun k -> List.contains k readable) then
                    let left =
                        if chance 2 then
                            keys @ readable
                        else
                            keys @ (shuffled readable |> List.take (below (min 2 (List.length readable))))
                        |> List.distinct

                    let right =
                        tables
                        |> List.tryFind (fun t -> t.Id = other)
                        |> Option.map readableOf
                        |> Option.defaultValue []

                    // the right names as the join gives them, suffixed where the left rows hold one
                    let renamed = DataFrame.joinRightNames left right

                    let suffixed = renamed |> List.filter (fun n -> n.EndsWith "_right")

                    let after =
                        if not (List.isEmpty suffixed) && chance 2 then
                            [ pick suffixed ]
                        else
                            shuffled (List.distinct (left @ renamed)) |> List.take 1

                    let named =
                        if chance 2 then
                            [ Project(left |> List.map (fun n -> n, n)) ]
                        else
                            []

                    Some(
                        named
                        @ [ Join(Ref(nameOf other), on, pick [ Inner; Left ])
                            Project(after |> List.map (fun n -> n, n)) ]
                    )
                else
                    None

        let step () =
            match below 11 with
            | 0 ->
                let ns = shuffled allNames |> List.take (1 + below 2)
                Project(ns |> List.map (fun n -> n, n))
            | 1 -> Filter(Binary(Gt, Col(pick allNames), Lit(Int 0)))
            | 2
            | 3 -> joinStep ()
            | 4 ->
                GroupBy(
                    [ pick allNames ],
                    [ { Name = "n"
                        Fn = Count
                        Of = pick allNames
                        Weight = None }
                      { Name = "s"
                        Fn = Sum
                        Of = pick allNames
                        Weight = None } ]
                )
            | 5 -> Distinct
            | 6 -> Sort [ Slot.Lit(pick allNames), Asc ]
            | 7 -> Limit(Slot.Lit 10, Slot.Lit 0)
            | 8 -> Derive("d", Col(pick allNames))
            | 9 -> Union(Ref(ModelNode.name (pick tables)))
            | _ ->
                GroupBy(
                    [],
                    [ { Name = "n"
                        Fn = Count
                        Of = pick allNames
                        Weight = None } ]
                )

        let projected =
            match readableOf start with
            | [] -> []
            | rs when chance 2 ->
                let keep = shuffled rs |> List.take (1 + below (min 2 (List.length rs)))

                let keep =
                    if List.contains "k" rs && chance 2 then
                        "k" :: keep |> List.distinct
                    else
                        keep

                [ Project(keep |> List.map (fun n -> n, n)) ]
            | _ -> []

        // An aggregate the requester can have admitted: a count of a readable column, grouped by
        // at most one column the grants reach row by row.
        let aggregated () =
            match readableOf start with
            | [] -> None
            | readable ->
                let rowLevel =
                    Model.columns start
                    |> List.filter (fun (_, c) -> Policy.level grants c.Classification = Some GrantLevel.RowLevel)
                    |> List.map (fun (_, c) -> c.Name)

                let keys =
                    match rowLevel with
                    | [] -> []
                    | xs -> if chance 2 then [ pick xs ] else []

                let keyed =
                    Model.columns start
                    |> List.filter (fun (_, c) -> Policy.level grants c.Classification = Some GrantLevel.Keyed)
                    |> List.map (fun (_, c) -> c.Name)

                let count (keys: string list) =
                    GroupBy(
                        keys,
                        [ { Name = "n"
                            Fn = Count
                            Of = pick readable
                            Weight = None } ]
                    )

                // Half the time over a keyed column, the count is keyed on it first and then
                // re-aggregated to the grain of the row-level keys, as a keyed grant admits (D18).
                match keyed with
                | k :: _ when chance 2 ->
                    Some
                        [ count [ k ]
                          GroupBy(
                              [],
                              [ { Name = "t"
                                  Fn = Sum
                                  Of = "n"
                                  Weight = None } ]
                          ) ]
                | _ -> Some [ count keys ]

        let pipeline =
            match below 6 with
            | 0
            | 1 -> namedJoin ()
            | 2 -> aggregated ()
            | _ -> None
            |> Option.map (fun steps -> steps @ List.init (below 2) (fun _ -> step ()))
            |> Option.defaultWith (fun () -> projected @ List.init (below 4) (fun _ -> step ()))

        { Model = model
          Twin = twinModel
          Grants = grants
          Wider = wider
          Source = Ref(ModelNode.name start)
          Pipeline = pipeline },
        r.Value

    /// `count` cases from `seed`, deterministically.
    let sample (seed: int) (count: int) : Case list =
        let rec go (n: int) (rng: ConfRng.T) (acc: Case list) =
            if n = 0 then
                List.rev acc
            else
                let c, rng' = draw rng
                go (n - 1) rng' (c :: acc)

        go count (ConfRng.ofSeed seed) []

    let private ids (p: ProjectedModel) =
        ModelNode.preorder p.Model |> List.map _.Id |> Set.ofList

    /// What the projection of `c` must not carry, as text that must not appear in its encoding:
    /// every physical identifier, row policy, limit, fingerprint and recording rule, every
    /// classification the grants do not reach, and every table none of whose columns they do.
    let private forbidden (c: Case) : string list =
        let unread =
            classifications
            |> List.filter (fun cls -> Policy.level c.Grants cls |> Option.isNone)

        let unreadTables =
            Model.tables c.Model
            |> List.filter (fun (t, _) ->
                Model.columns t
                |> List.forall (fun (_, col) -> List.contains col.Classification unread))
            |> List.collect (fun (t, spec) -> [ "\"" + t.Id + "\""; "\"" + spec.Name + "\"" ])

        [ "PHYS_"; "\"rowPolicy\""; "\"limit\""; "\"fingerprint\""; "\"recordable\"" ]
        @ (unread |> List.map (fun cls -> "\"" + cls + "\""))
        @ unreadTables

    let private widens (pipeline: Transform list) =
        pipeline
        |> List.exists (fun s ->
            match s with
            | Join(_, _, (Inner | Left | Right | Outer)) -> true
            | _ -> false)

    let private bump (d: System.Collections.Generic.Dictionary<string, int>) k =
        d[k] <-
            (match d.TryGetValue k with
             | true, v -> v + 1
             | _ -> 1)

    let private counts (d: System.Collections.Generic.Dictionary<string, int>) keys =
        keys
        |> List.map (fun k ->
            k,
            (match d.TryGetValue k with
             | true, v -> v
             | _ -> 0))

    /// The agreement law's verdicts, each of which the sample must reach.
    let verdictTags =
        [ "both admit"
          "both admit a join"
          "both admit an aggregate-only column"
          "both admit a keyed column"
          "withheld, the custodian admits"
          "withheld, the custodian refuses"
          "refused, the custodian refuses" ]

    /// The case shapes the sample must reach.
    let shapeTags =
        [ "wider grants read more"
          "no readable classification"
          "an aggregate-only grant"
          "a keyed grant"
          "a keyed grant over an aggregate one"
          "a table withheld whole"
          "a relation withheld" ]

    /// Run the laws over `iterations` cases from `seed`.
    let laws (seed: int) (iterations: int) : LawResult list =
        let slot () = ref (None: string option)

        let note (s: string option ref) (text: string) =
            if s.Value.IsNone then
                s.Value <- Some text

        let total = slot ()
        let pure' = slot ()
        let idempotent = slot ()
        let wellFormed = slot ()
        let monotone = slot ()
        let withholds = slot ()
        let invariant = slot ()
        let wire = slot ()
        let drifts = slot ()
        let agrees = slot ()

        let verdicts = System.Collections.Generic.Dictionary<string, int>()
        let shapes = System.Collections.Generic.Dictionary<string, int>()

        sample seed iterations
        |> List.iteri (fun i c ->
            let at = sprintf "seed=%d iter=%d" seed i

            match
                (try
                    let p = project c.Model c.Grants
                    Ok(p, project c.Model c.Grants, project c.Model c.Wider, admits p c.Source c.Pipeline)
                 with ex ->
                     Error ex.Message)
            with
            | Error m -> note total (sprintf "%s: threw %s" at m)
            | Ok(p, again, wide, verdict) ->
                if p <> again then
                    note pure' (sprintf "%s: two projections differ" at)

                if project p.Model p.Grants <> p || project p.Model c.Grants <> p then
                    note idempotent (sprintf "%s: projecting the projection moved it: %s" at (encode p))

                match ModelRules.check c.Model with
                | d :: _ -> note wellFormed (sprintf "%s: the generator drew an ill-formed model: %s" at d.Message)
                | [] ->
                    match fault p with
                    | Some why -> note wellFormed (sprintf "%s: %s: %s" at why (encode p))
                    | None -> ()

                // The one place more grants read differently rather than more: a keyed grant joining
                // an aggregate one over the same classification governs it (D18).
                let keyedOverAggregate (cls: string) =
                    Policy.level p.Grants cls = Some GrantLevel.Aggregate
                    && Policy.level wide.Grants cls = Some GrantLevel.Keyed

                let narrowed = classifications |> List.exists keyedOverAggregate

                let lowered =
                    classifications
                    |> List.exists (fun cls ->
                        not (covers (Policy.level wide.Grants cls) (Policy.level p.Grants cls))
                        && not (keyedOverAggregate cls))

                if not (Set.isSubset (ids p) (ids wide)) || lowered then
                    note monotone (sprintf "%s: wider grants lost something: %s vs %s" at (encode p) (encode wide))

                let text = encode p

                match forbidden c |> List.filter (fun f -> text.Contains f) with
                | [] -> ()
                | f :: _ -> note withholds (sprintf "%s: the projection carries %s: %s" at f text)

                if List.isEmpty p.Grants && not (List.isEmpty p.Model.Children) then
                    note withholds (sprintf "%s: no readable classification, yet not the empty model: %s" at text)

                let twinText = encode (project c.Twin c.Grants)

                if twinText <> text then
                    note invariant (sprintf "%s: the twin projects differently: %s vs %s" at text twinText)

                match decode text with
                | Ok back when back = p && encode back = text -> ()
                | Ok _ -> note wire (sprintf "%s: the round trip moved: %s" at text)
                | Error e -> note wire (sprintf "%s: refused its own text: %s: %s" at (ModelWire.describe e) text)

                let self = drift p p
                let up = drift p wide
                let down = drift wide p

                if not (List.isEmpty self.Changes) then
                    note drifts (sprintf "%s: a projection drifts from itself: %A" at self.Changes)
                elif narrowed && List.isEmpty up.Breaking then
                    note drifts (sprintf "%s: a keyed grant over an aggregate one did not drift breaking" at)
                elif not narrowed && not (List.isEmpty up.Breaking) then
                    note drifts (sprintf "%s: more grants drifted breaking: %A" at up.Breaking)
                elif List.isEmpty down.Breaking <> (p = wide) then
                    note
                        drifts
                        (sprintf "%s: fewer grants drift breaking iff the projections differ: %A" at down.Changes)

                if p <> wide then
                    bump shapes "wider grants read more"

                if List.isEmpty p.Grants then
                    bump shapes "no readable classification"

                if p.Grants |> List.exists (fun g -> g.Level = GrantLevel.Aggregate) then
                    bump shapes "an aggregate-only grant"

                if p.Grants |> List.exists (fun g -> g.Level = GrantLevel.Keyed) then
                    bump shapes "a keyed grant"

                if narrowed then
                    bump shapes "a keyed grant over an aggregate one"

                if List.length (Model.tables p.Model) < List.length (Model.tables c.Model) then
                    bump shapes "a table withheld whole"

                if List.length (Model.joins p.Model) < List.length (Model.joins c.Model) then
                    bump shapes "a relation withheld"

                let subject =
                    { Principal = "requester"
                      Attributes = Map.empty
                      Grants = c.Grants }

                match verdict, Policy.columns c.Model subject c.Source c.Pipeline with
                | Ok mine, Ok theirs when Set.ofList mine = Set.ofList theirs ->
                    bump verdicts "both admit"

                    if widens c.Pipeline then
                        bump verdicts "both admit a join"

                    if mine |> List.exists (fun (_, l) -> l = GrantLevel.Aggregate) then
                        bump verdicts "both admit an aggregate-only column"

                    if mine |> List.exists (fun (_, l) -> l = GrantLevel.Keyed) then
                        bump verdicts "both admit a keyed column"
                | Ok mine, Ok theirs ->
                    note agrees (sprintf "%s: the columns differ: %A vs %A over %A" at mine theirs c.Pipeline)
                | Ok _, Error r ->
                    note
                        agrees
                        (sprintf
                            "%s: the projection admits what the custodian refuses: %s over %A in %s"
                            at
                            (Policy.describe r)
                            c.Pipeline
                            (ModelWire.encodeNode c.Model))
                | Error(ProjectionRefusal.Withheld _), Ok _ -> bump verdicts "withheld, the custodian admits"
                | Error(ProjectionRefusal.Withheld _), Error _ -> bump verdicts "withheld, the custodian refuses"
                // The converse of agreement is not claimed, so a policy refusal the custodian
                // would not make is no failure; the sample reaches none, and none is demanded.
                | Error(ProjectionRefusal.Policy _), Ok _ -> ()
                | Error(ProjectionRefusal.Policy _), Error _ -> bump verdicts "refused, the custodian refuses")

        let law name (s: string option ref) =
            LawResult.subject family name iterations s.Value

        [ law "the projection is total: it never throws" total
          law "the projection is pure: projecting twice answers the same projection" pure'
          law "the projection is idempotent: a projection is its own projection" idempotent
          law "a well-formed model projects to a well-formed model that is a projection" wellFormed
          law
              "the projection is monotone in the grants: more grants never remove a part or lower a level, a keyed grant governing an aggregate one aside"
              monotone
          law
              "the projection never carries a physical identifier, row policy, limit, fingerprint, recording rule, unreadable classification or unreadable table"
              withholds
          law "two models that differ only in what the grants cannot read project to the same bytes" invariant
          law "the projection's wire decodes to the projection and re-encodes to its own bytes" wire
          law
              "a projection does not drift from itself, more grants never drift breaking unless a keyed grant governs an aggregate one (which always does), and fewer drift breaking iff they read less"
              drifts
          law
              "a pipeline the projection admits is one the custodian's column authorisation admits, with the same columns at the same levels"
              agrees
          SampleAdequacy.reached family "verdict" seed (counts verdicts verdictTags)
          SampleAdequacy.reached family "shape" seed (counts shapes shapeTags) ]
