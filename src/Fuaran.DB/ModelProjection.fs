namespace Fuaran.DB

open Fuaran.Core
open Fuaran.Compute

// `Fuaran.DB.Grant` is written in full in this file: `open Fuaran.Core` brings Core's own `Grant`
// (from `Fuaran.Core.Function`, since Core 0.43.0) into scope after this namespace's, and the later
// open wins.

// ============================================================================
//  The model projected per peer (Phase 1907). In the custodian topology the
//  provider, the model and the policy run on the far side of a peer call, and
//  the requester holds only the ability to send a pipeline. It builds that
//  pipeline against a PROJECTION: the part of the custodian's model one
//  subject's grants may read, and nothing else. What exists is itself
//  information, so the projection is a function of the readable part alone:
//  two models that differ only in what the subject cannot read project to the
//  same bytes.
//
//  The requester pins the projection and checks a fresh one against the pin
//  (a data snapshot with drift conformance), and checks a pipeline against it
//  before sending, so most refusals happen at the requester and the
//  custodian's refusal is the backstop, not the interface.
// ============================================================================

/// What one subject may know of a custodian's dataset model: the readable sub-model, and how far
/// the subject may read each classification it holds. A projection carries no physical identifier,
/// row policy, limit, fingerprint, recording rule, key or append-only mark, and no classification the
/// subject is not granted; those are the custodian's business. A key and an append-only mark govern the
/// one write (DECISIONS.md D34), and a requester builds reads against a projection, never a write. It
/// carries a column's lookup declaration only where the subject reads the column row by row (D37).
type ProjectedModel =
    {
        /// The readable sub-model: a well-formed model whose physical identifiers are its model names.
        Model: ModelNode
        /// One grant per classification the projected model declares, at the subject's level, in the
        /// model's order.
        Grants: Fuaran.DB.Grant list
    }

/// Why a pipeline is refused against a projection, at the requester, before it is sent.
[<RequireQualifiedAccess>]
type ProjectionRefusal =
    /// The rule the custodian's column authorisation applies, decided against the projection.
    | Policy of PolicyRefusal
    /// A use that may read a column the projection withholds from `table`: every column of its rows
    /// (a result, a `Distinct`, a set operation), or a name the withheld columns could also produce
    /// after a join. Projecting the table to named columns first answers it.
    | Withheld of site: PolicySite * table: string

/// One difference between a pinned projection and a fresh one, in the names a pipeline reads.
[<RequireQualifiedAccess>]
type ProjectionChange =
    /// The fresh projection holds a column the pin does not.
    | ColumnAdded of table: string * column: string * ty: ColumnType
    /// The pin holds a column the fresh projection does not.
    | ColumnRemoved of table: string * column: string * ty: ColumnType
    /// A column both hold changed type; safe when `ColumnType.widens from into`.
    | ColumnRetyped of table: string * column: string * from: ColumnType * into: ColumnType
    /// A column both hold changed a metadata member — its unit, label, description or an extension
    /// member — as Core's `SchemaDelta.Amended` reports it (Phase 2). A unit change is breaking: a
    /// pipeline the pin admitted can be refused by the evaluator's unit check under the new unit.
    | ColumnAmended of table: string * column: string * change: FieldChange
    /// A relation, by name, ends and key names, that only the fresh projection declares.
    | RelationAdded of name: string
    /// A relation, by name, ends and key names, that only the pin declares.
    | RelationRemoved of name: string
    /// A measure, by name, aggregate and column, that only the fresh projection declares.
    | MeasureAdded of name: string
    /// A measure, by name, aggregate and column, that only the pin declares.
    | MeasureRemoved of name: string
    /// How far the subject may read a classification changed; `None` is not at all.
    | GrantChanged of classification: string * from: GrantLevel option * into: GrantLevel option

/// The drift verdict between a pinned projection and a fresh one.
type ProjectionDrift =
    {
        /// The pinned projection's hash.
        Pinned: string
        /// The fresh projection's hash.
        Fresh: string
        /// Every change, columns first (by table, in the pin's table order and then the fresh
        /// one's), then relations, measures and grants.
        Changes: ProjectionChange list
        /// The changes that can refuse a pipeline the pin admitted: a removal, a retype that is not a
        /// widening, a lowered grant.
        Breaking: ProjectionChange list
    }

/// The projection of a dataset model per subject (`domain:Fuaran.DB.ModelProjection`): the function,
/// its hash, its drift verdict, the requester-side check, and its canonical wire. Pure.
module ModelProjection =

    /// Whether a subject reading at `wide` may read everything one reading at `narrow` may. The levels
    /// are not a chain: a keyed grant admits keys an aggregate grant refuses, and holds as a key the
    /// answer of a `Min`, `Max` or `Median` an aggregate grant returns (D18), so neither covers the other.
    let private covers (wide: GrantLevel option) (narrow: GrantLevel option) =
        match narrow, wide with
        | None, _
        | _, Some GrantLevel.RowLevel -> true
        | Some n, Some w -> n = w
        | Some _, None -> false

    let private column (readable: Set<string>) (n: ModelNode) : ModelNode option =
        match n.Kind with
        | NodeKind.Column c when readable.Contains c.Classification ->
            Some
                { n with
                    Kind = NodeKind.Column { c with Physical = c.Name }
                    Children = [] }
        | NodeKind.Key _
        | NodeKind.Lookup _
        | NodeKind.AppendOnly _
        | NodeKind.Column _
        | NodeKind.Model _
        | NodeKind.Source _
        | NodeKind.Table _
        | NodeKind.Join _
        | NodeKind.Measure _
        | NodeKind.RowPolicy _
        | NodeKind.Limit _ -> None

    /// A table's lookup declarations a peer may use (DECISIONS.md D37): each naming a column the
    /// projection keeps whose classification the peer reads row by row. A lookup answers stored values,
    /// so a peer reading the column only in aggregate or as a key is not told it exists.
    let private lookups (rowLevel: Set<string>) (n: ModelNode) (columns: ModelNode list) : ModelNode list =
        let kept =
            columns
            |> List.choose (fun c ->
                match c.Kind with
                | NodeKind.Column cs when rowLevel.Contains cs.Classification -> Some c.Id
                | NodeKind.Column _
                | NodeKind.Model _
                | NodeKind.Source _
                | NodeKind.Table _
                | NodeKind.Join _
                | NodeKind.Measure _
                | NodeKind.RowPolicy _
                | NodeKind.Limit _
                | NodeKind.Key _
                | NodeKind.AppendOnly _
                | NodeKind.Lookup _ -> None)
            |> Set.ofList

        Model.lookups n
        |> List.filter (fun (_, l) -> kept.Contains l.ColumnId)
        |> List.map (fun (l, _) -> { l with Children = [] })

    let private table (readable: Set<string>) (rowLevel: Set<string>) (n: ModelNode) : ModelNode option =
        match n.Kind with
        | NodeKind.Table t ->
            match n.Children |> List.choose (column readable) with
            | [] -> None
            | columns ->
                Some
                    { n with
                        Kind = NodeKind.Table { t with Physical = t.Name }
                        Children = columns @ lookups rowLevel n columns }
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

    /// The projection of `model` for a subject holding `grants`: the classifications the model declares
    /// and the grants reach; the tables with a column of one of them, holding just those columns; the
    /// sources holding such a table; the relations whose tables and key columns all survive; the
    /// measures whose column survives; the lookup declarations over a column the subject reads row by
    /// row. Physical identifiers become model names; row policies, limits, keys, append-only marks,
    /// lookups over any other column, fingerprints and the recording rule are dropped. Grants over nothing the model declares carry
    /// nothing. A subject with no grants projects to the empty model.
    let project (model: ModelNode) (grants: Fuaran.DB.Grant list) : ProjectedModel =
        let spec =
            Model.spec model
            |> Option.defaultValue
                { Name = ""
                  Classifications = []
                  Recordable = [] }

        let held =
            spec.Classifications
            |> List.distinct
            |> List.choose (fun c -> Policy.level grants c |> Option.map (fun l -> { Classification = c; Level = l }))

        let readable = held |> List.map _.Classification |> Set.ofList

        let rowLevel =
            held
            |> List.filter (fun g -> g.Level = GrantLevel.RowLevel)
            |> List.map _.Classification
            |> Set.ofList

        let source (n: ModelNode) =
            match n.Kind with
            | NodeKind.Source s ->
                match n.Children |> List.choose (table readable rowLevel) with
                | [] -> None
                | tables ->
                    Some
                        { n with
                            Kind = NodeKind.Source { s with Fingerprint = None }
                            Children = tables }
            | NodeKind.Key _
            | NodeKind.Lookup _
            | NodeKind.AppendOnly _
            | NodeKind.Model _
            | NodeKind.Table _
            | NodeKind.Column _
            | NodeKind.Join _
            | NodeKind.Measure _
            | NodeKind.RowPolicy _
            | NodeKind.Limit _ -> None

        let isRoot = Option.isSome (Model.spec model)
        let sources = if isRoot then model.Children |> List.choose source else []

        let kept =
            sources
            |> List.collect (fun s -> s :: s.Children @ (s.Children |> List.collect _.Children))
            |> List.map _.Id
            |> Set.ofList

        let children =
            if not isRoot then
                []
            else
                model.Children
                |> List.choose (fun n ->
                    match n.Kind with
                    | NodeKind.Source _ -> sources |> List.tryFind (fun s -> s.Id = n.Id)
                    | NodeKind.Join j when
                        kept.Contains j.Left
                        && kept.Contains j.Right
                        && j.On |> List.forall (fun (l, r) -> kept.Contains l && kept.Contains r)
                        ->
                        Some n
                    | NodeKind.Measure m when kept.Contains m.Column -> Some n
                    | NodeKind.Key _
                    | NodeKind.Lookup _
                    | NodeKind.AppendOnly _
                    | NodeKind.Join _
                    | NodeKind.Measure _
                    | NodeKind.Model _
                    | NodeKind.Table _
                    | NodeKind.Column _
                    | NodeKind.RowPolicy _
                    | NodeKind.Limit _ -> None)

        { Model =
            { Id = model.Id
              Kind =
                NodeKind.Model
                    { Name = spec.Name
                      Classifications = held |> List.map _.Classification
                      Recordable = [] }
              Children = children }
          Grants = held }

    /// Why `p` is not a projection, or `None`: a projection is the projection of its own model under
    /// its own grants, and a well-formed model.
    let fault (p: ProjectedModel) : string option =
        if project p.Model p.Grants <> p then
            Some
                "it is not its own projection: it carries a physical identifier, a row policy, a limit, a key, an append-only mark, a lookup over a column not read row by row, a fingerprint, a recording rule, a part no grant reads, or grants not one per declared classification in order"
        else
            match ModelRules.check p.Model with
            | [] -> None
            | d :: _ -> Some(sprintf "its model is not well formed: %s: %s" d.Code d.Message)

    // ---- the requester-side check ----

    /// A classification no grant of `p` names, for the withheld columns' lineage.
    let private markFor (p: ProjectedModel) : string =
        let taken = p.Grants |> List.map _.Classification |> Set.ofList

        let rec fresh (stem: string) =
            if taken.Contains stem then fresh (stem + "'") else stem

        fresh "withheld"

    /// Check `pipeline` over `source` against the projection, as the custodian's column authorisation
    /// would for the subject the projection is of, with every table taken to hold columns the
    /// projection withholds. `Ok` carries every column admitted with its level. A pipeline admitted
    /// here is one the custodian's column authorisation admits, with the same columns at the same
    /// levels (`Laws`); the custodian may still refuse it on cost, group size or row policy.
    let admits
        (p: ProjectedModel)
        (source: DataSource)
        (pipeline: Transform list)
        : Result<(ColumnRef * GrantLevel) list, ProjectionRefusal> =
        let mark = markFor p

        let subject =
            { Principal = "the projection's subject"
              Attributes = Map.empty
              Grants = p.Grants }

        Policy.columnsWithheld mark p.Model subject source pipeline
        |> Result.mapError (fun r ->
            match r with
            | PolicyRefusal.ColumnNotGranted(site, c, _) when c.Classification = mark ->
                ProjectionRefusal.Withheld(site, c.Table)
            | other -> ProjectionRefusal.Policy other)

    /// The stable code of a projection refusal: the policy's own, or `DB-PROJECTION-WITHHELD`.
    let code (r: ProjectionRefusal) : string =
        match r with
        | ProjectionRefusal.Policy p -> Policy.code p
        | ProjectionRefusal.Withheld _ -> "DB-PROJECTION-WITHHELD"

    /// A projection refusal as one sentence.
    let describe (r: ProjectionRefusal) : string =
        match r with
        | ProjectionRefusal.Policy p -> Policy.describe p
        | ProjectionRefusal.Withheld(site, t) ->
            sprintf
                "DB-PROJECTION-WITHHELD: %s may read a column the projection withholds from table '%s'; satisfied by projecting '%s' to named columns before using every column of its rows, and by reading no name a join could give a withheld column"
                (match site with
                 | PolicySite.Step n -> sprintf "step %d" n
                 | PolicySite.Result -> "the result")
                t
                t

    // ---- the wire ----

    /// The wire version this codec writes and the only one it reads.
    [<Literal>]
    let Version = 1

    /// A projection as a `JVal`: `{"$type":"modelProjection","version":1,"model","grants"}`.
    let encodeJson (p: ProjectedModel) : JVal =
        Canonical.typed
            "modelProjection"
            [ "version", JInt Version
              "model", ModelWire.encodeNodeJson p.Model
              "grants",
              JArr(
                  p.Grants
                  |> List.map (fun g ->
                      JObj
                          [ "classification", JStr g.Classification
                            "level", JStr(Policy.levelTag g.Level) ])
              ) ]

    /// A projection's canonical text: keys sorted, one spelling per value.
    let encode (p: ProjectedModel) : string =
        Canonical.write Rendering.CrossHost (encodeJson p)

    /// The projection's hash: `sha256:` over its canonical text. Two subjects whose grants read the
    /// same part of one model, or of two models that differ only outside it, share it.
    let hash (p: ProjectedModel) : string = "sha256:" + Hash.sha256Hex (encode p)

    open WireDecode

    let private grantOf (path: string) (v: JVal) : Result<Fuaran.DB.Grant, WireError> =
        result {
            let! fs = fieldsOf path v
            do! only path [ "classification"; "level" ] fs
            let! c = str path "classification" fs
            let! tag = str path "level" fs

            match Policy.tryLevel tag with
            | Some level -> return { Classification = c; Level = level }
            | None -> return! Error(WireError.UnknownKind(path + ".level", tag, Policy.levelTags))
        }

    /// A projection from a `JVal`. Strict as the model's codec, and more: a text that decodes but is
    /// not a projection (`fault`) is refused as `WrongShape` at `$`.
    let decodeJson (v: JVal) : Result<ProjectedModel, WireError> =
        let path = "$"

        result {
            let! fs = fieldsOf path v
            let! tag = str path "$type" fs

            if tag <> "modelProjection" then
                return! Error(WireError.UnknownKind(path + ".$type", tag, [ "modelProjection" ]))
            else
                do! only path [ "$type"; "version"; "model"; "grants" ] fs
                let! version = intField path "version" fs

                if version <> Version then
                    return! Error(WireError.UnsupportedVersion(version, [ Version ]))
                else
                    let! modelJson = field path "model" fs
                    let! model = ModelWire.decodeNodeAtPath "$.model" modelJson
                    let! grantsJson = arr path "grants" fs
                    let! grants = traverse (fun i g -> grantOf (sprintf "$.grants[%d]" i) g) grantsJson
                    let p = { Model = model; Grants = grants }

                    match fault p with
                    | Some why -> return! Error(WireError.WrongShape(path, "a model projection; " + why))
                    | None -> return p
        }

    /// A projection from its text.
    let decode (text: string) : Result<ProjectedModel, WireError> =
        Json.parse text |> Result.mapError WireError.NotJson |> Result.bind decodeJson

    // ---- drift ----

    let private tablesOf (p: ProjectedModel) : (string * Schema) list =
        Model.tables p.Model |> List.map (fun (n, t) -> t.Name, Model.schemaOf n)

    let private columnName (p: ProjectedModel) (id: string) =
        match Model.tryColumn id p.Model with
        | Some(t, c) -> ModelNode.name t + "." + c.Name
        | None -> id

    let private tableName (p: ProjectedModel) (id: string) =
        ModelNode.tryFind id p.Model
        |> Option.map ModelNode.name
        |> Option.defaultValue id

    /// A relation as a pipeline meets it: its name, its tables and its key columns, by name.
    let private relations (p: ProjectedModel) : (string * string) list =
        Model.joins p.Model
        |> List.map (fun (_, j) ->
            j.Name,
            sprintf
                "%s|%s|%s|%s"
                j.Name
                (tableName p j.Left)
                (tableName p j.Right)
                (j.On
                 |> List.map (fun (l, r) -> columnName p l + "=" + columnName p r)
                 |> String.concat ","))

    /// A measure as a pipeline meets it: its name, its aggregate and its column, by name.
    let private measures (p: ProjectedModel) : (string * string) list =
        ModelNode.preorder p.Model
        |> List.choose (fun n ->
            match n.Kind with
            | NodeKind.Measure m ->
                Some(m.Name, sprintf "%s|%s|%s" m.Name (ModelWire.aggTag m.Fn) (columnName p m.Column))
            | NodeKind.Key _
            | NodeKind.Lookup _
            | NodeKind.AppendOnly _
            | NodeKind.Model _
            | NodeKind.Source _
            | NodeKind.Table _
            | NodeKind.Column _
            | NodeKind.Join _
            | NodeKind.RowPolicy _
            | NodeKind.Limit _ -> None)

    let private keyed
        (added: string -> ProjectionChange)
        (removed: string -> ProjectionChange)
        (pinned: (string * string) list)
        (fresh: (string * string) list)
        =
        let p = pinned |> List.map snd |> Set.ofList
        let f = fresh |> List.map snd |> Set.ofList

        (pinned
         |> List.filter (fun (_, k) -> not (f.Contains k))
         |> List.map (fst >> removed))
        @ (fresh
           |> List.filter (fun (_, k) -> not (p.Contains k))
           |> List.map (fst >> added))

    /// Whether a change can refuse a pipeline the pin admitted.
    let isBreaking (c: ProjectionChange) : bool =
        match c with
        | ProjectionChange.ColumnAdded _
        | ProjectionChange.RelationAdded _
        | ProjectionChange.MeasureAdded _ -> false
        | ProjectionChange.ColumnRemoved _
        | ProjectionChange.RelationRemoved _
        | ProjectionChange.MeasureRemoved _ -> true
        | ProjectionChange.ColumnRetyped(_, _, from, into) -> not (ColumnType.widens from into)
        | ProjectionChange.ColumnAmended(_, _, change) ->
            match change with
            | FieldChange.Unit _ -> true
            | FieldChange.Label _
            | FieldChange.Description _
            | FieldChange.Ext _ -> false
        | ProjectionChange.GrantChanged(_, from, into) -> not (covers into from)

    /// The drift verdict of a fresh projection against a pinned one, in the names a pipeline reads:
    /// columns added, removed, retyped and amended per table (`Schema.diff`; a rename is a removal and an
    /// addition, and an order change is none), relations and measures added and removed, and grant
    /// levels changed. `Breaking` is the changes `isBreaking` holds.
    let drift (pinned: ProjectedModel) (fresh: ProjectedModel) : ProjectionDrift =
        let before = tablesOf pinned
        let after = tablesOf fresh

        let names =
            (before |> List.map fst)
            @ (after
               |> List.map fst
               |> List.filter (fun t -> not (List.exists (fun (b, _) -> b = t) before)))

        let schemaIn (ts: (string * Schema) list) (t: string) =
            ts
            |> List.tryFind (fun (n, _) -> n = t)
            |> Option.map snd
            |> Option.defaultValue []

        let columns =
            names
            |> List.collect (fun t ->
                let d = Schema.diff (schemaIn before t) (schemaIn after t)

                (d.Removed
                 |> List.map (fun f -> ProjectionChange.ColumnRemoved(t, f.Name, f.Type)))
                @ (d.Retyped
                   |> List.map (fun (c, from, into) -> ProjectionChange.ColumnRetyped(t, c, from, into)))
                @ (d.Amended
                   |> List.map (fun (c, change) -> ProjectionChange.ColumnAmended(t, c, change)))
                @ (d.Added |> List.map (fun f -> ProjectionChange.ColumnAdded(t, f.Name, f.Type))))

        let grants =
            (pinned.Grants @ fresh.Grants)
            |> List.map _.Classification
            |> List.distinct
            |> List.choose (fun c ->
                let from = Policy.level pinned.Grants c
                let into = Policy.level fresh.Grants c

                if from = into then
                    None
                else
                    Some(ProjectionChange.GrantChanged(c, from, into)))

        let changes =
            columns
            @ keyed ProjectionChange.RelationAdded ProjectionChange.RelationRemoved (relations pinned) (relations fresh)
            @ keyed ProjectionChange.MeasureAdded ProjectionChange.MeasureRemoved (measures pinned) (measures fresh)
            @ grants

        { Pinned = hash pinned
          Fresh = hash fresh
          Changes = changes
          Breaking = changes |> List.filter isBreaking }
