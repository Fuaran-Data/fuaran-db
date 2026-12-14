namespace Fuaran.DB.Conformance

open Fuaran.Core
open Fuaran.Compute
open Fuaran.DB
open Fuaran.DB.Provider

// ============================================================================
//  An append-only table's life, and the two reads a stream store needs
//  (Phase 101, DECISIONS.md D40). A store model with one table, `events`,
//  append-only under the key `(stream, sequence)` and carrying a `position`
//  that orders rows across streams. The scenario creates the table through the
//  dialect (twice: the creation is idempotent where the engine allows it),
//  reads its key back from the engine's own catalogue, appends, appends again
//  at a taken key and expects the typed conflict with nothing written, then
//  runs both reads and compares each with the reference's answer over the
//  rows the first append wrote. The reads are ordinary pipelines: a filter, a
//  sort and a limit, no new op.
// ============================================================================

/// What the scenario needs from a host: the read host, and the acts a table's life takes. The host
/// reads an engine error's code and message off its own driver; the scenario classifies it.
type StreamHost =
    {
        /// The read host. Its `Execute` runs each read; its `Seed` is not used.
        Host: Host
        /// Drop the table of this PHYSICAL identifier if it exists, so a run starts from no table.
        Drop: string -> Result<unit, string>
        /// Run a table's creation.
        Create: CreateStatement -> Result<unit, EngineError>
        /// Run one write statement, answering the rows written, or the engine's error.
        Append: WriteStatement -> Result<int, EngineError>
        /// The primary key of the table of this PHYSICAL identifier, as the engine's own catalogue
        /// reports it: its columns' identifiers in key order.
        Key: string -> Result<string list, string>
    }

/// The store model, its appends, its two reads and the scenario that runs them
/// (`validator:Fuaran.DB.Conformance.Streams`).
[<RequireQualifiedAccess>]
module StreamFixtures =

    let private column (id: string) (name: string) (physical: string) (ty: ColumnType) (cls: string) =
        { Id = id
          Kind = NodeKind.Column(ColumnSpec.create name physical ty cls)
          Children = [] }

    let private node (id: string) (kind: NodeKind) (children: ModelNode list) =
        { Id = id
          Kind = kind
          Children = children }

    /// The reads' row ceiling.
    let ceiling = 1000

    /// The store: `events`, append-only under the key `(stream, sequence)`, with a `position` across
    /// streams and a payload classified `restricted`.
    let model: ModelNode =
        node
            "m:store"
            (NodeKind.Model
                { Name = "store"
                  Classifications = [ "public"; "restricted" ]
                  Recordable = [] })
            [ node
                  "s:store"
                  (NodeKind.Source { Name = "store"; Fingerprint = None })
                  [ node
                        "t:events"
                        (NodeKind.Table
                            { Name = "events"
                              Physical = "STORE_EVENTS" })
                        [ column "c:events.position" "position" "EVT_POSITION" IntType "public"
                          column "c:events.stream" "stream" "EVT_STREAM" StringType "public"
                          column "c:events.sequence" "sequence" "EVT_SEQUENCE" IntType "public"
                          column "c:events.kind" "kind" "EVT_KIND" StringType "public"
                          column "c:events.payload" "payload" "EVT_PAYLOAD" StringType "restricted"
                          node
                              "k:events"
                              (NodeKind.Key(
                                  { Name = "stream sequence"
                                    ColumnIds = [ "c:events.stream"; "c:events.sequence" ] }
                                  : KeySpec
                              ))
                              []
                          node "a:events" (NodeKind.AppendOnly({ Name = "events append" }: AppendOnlySpec)) [] ] ]
              node
                  "l:store"
                  (NodeKind.Limit
                      { LimitSpec.rows "store" ceiling with
                          TimeoutSeconds = Some 30 })
                  [] ]

    /// The writer: every classification the store declares.
    let writer: Writer =
        { Principal = "store-writer"
          Writable = [ "public"; "restricted" ] }

    /// The reader: every classification, row by row.
    let subject: Subject =
        { Principal = "store-reader"
          Attributes = Map.empty
          Grants =
            [ { Classification = "public"
                Level = GrantLevel.RowLevel }
              { Classification = "restricted"
                Level = GrantLevel.RowLevel } ] }

    let private columns = [ "position"; "stream"; "sequence"; "kind"; "payload" ]

    let private event (position: int) (stream: string) (sequence: int) (kind: string) =
        [ Int position
          Str stream
          Int sequence
          Str kind
          Str("{\"p\":" + string position + "}") ]

    /// The first append: three events of stream `a` and two of `b`, interleaved by position.
    let first: AppendRequest =
        { Table = "events"
          Columns = columns
          Rows =
            [ event 1 "a" 1 "opened"
              event 2 "b" 1 "opened"
              event 3 "a" 2 "noted"
              event 4 "a" 3 "noted"
              event 5 "b" 2 "closed" ] }

    /// The second append: stream `a` at sequence 4, which is free, and at 3, which the first append
    /// took. One statement, so the conflict writes neither row.
    let conflicting: AppendRequest =
        { Table = "events"
          Columns = columns
          Rows = [ event 6 "a" 4 "noted"; event 7 "a" 3 "noted" ] }

    let private eq a b = Binary(Eq, a, b)
    let private both a b = Binary(And, a, b)

    /// A stream's rows from one sequence to another, both included, in sequence order, at most `count`:
    /// bound by `p_stream`, `p_from` and `p_to`.
    let streamRead (count: int) : Transform list =
        [ Filter(
              both
                  (eq (Col "stream") (Param "p_stream"))
                  (both (Binary(Ge, Col "sequence", Param "p_from")) (Binary(Le, Col "sequence", Param "p_to")))
          )
          Sort [ Slot.Lit "sequence", Asc ]
          Limit(Slot.Lit count, Slot.Lit 0) ]

    /// Rows across streams after a position, in position order, at most `count`: bound by `p_position`.
    let feedRead (count: int) : Transform list =
        [ Filter(Binary(Gt, Col "position", Param "p_position"))
          Sort [ Slot.Lit "position", Asc ]
          Limit(Slot.Lit count, Slot.Lit 0) ]

    /// The two reads the scenario runs, by id: each its pipeline and bindings.
    let reads: (string * Transform list * Bindings) list =
        [ "stream-range",
          streamRead 100,
          { Bindings.none with
              Params = Map.ofList [ "p_stream", Str "a"; "p_from", Int 2; "p_to", Int 3 ] }
          "feed-after",
          feedRead 100,
          { Bindings.none with
              Params = Map.ofList [ "p_position", Int 2 ] } ]

    /// Admit and lower one read through `dialect`.
    let lowerRead (dialect: Dialect) (pipeline: Transform list) (bindings: Bindings) : Result<Lowered, string> =
        match Policy.admit model subject (Ref "events") pipeline with
        | Error r -> Error(sprintf "the read was refused: %A" r)
        | Ok a ->
            FoldSplit.lower a dialect bindings
            |> Result.mapError (sprintf "the read lowered to no statement: %A")

    /// The creation of `events` through `dialect`, or why there is none.
    let create (dialect: Dialect) : Result<CreateStatement, string> =
        Append.table model "events"
        |> Result.mapError Append.describe
        |> Result.bind (Write.create dialect >> Result.mapError WriteRefusal.describe)

    /// Admit and lower one append through `dialect`.
    let lowerAppend (dialect: Dialect) (request: AppendRequest) : Result<WriteStatement, string> =
        Append.admit writer model request
        |> Result.mapError Append.describe
        |> Result.bind (Write.lower dialect >> Result.mapError WriteRefusal.describe)

    /// The table `events` as the reference holds it before any append: keyed and named physically.
    let empty: Map<string, Table> =
        PlacementLaws.physicalTables
            model
            (Map.ofList
                [ "events",
                  Fixtures.tableOf
                      [ "position", IntType
                        "stream", StringType
                        "sequence", IntType
                        "kind", StringType
                        "payload", StringType ]
                      [] ])

    let private answer (lowered: Lowered) (bindings: Bindings) (rows: Cell list list) : Result<Table, EvalError> =
        FoldSplit.answer lowered (fun name -> Error(UnresolvedSource name)) bindings rows
        |> Result.map _.Table
        |> Result.mapError (fun u -> UnresolvedSource(sprintf "%A" u))

    /// The reference's answer to one read after the first append.
    let expected (pipeline: Transform list) (bindings: Bindings) : Result<Table, string> =
        lowerRead ReferenceDialect.dialect pipeline bindings
        |> Result.bind (fun lowered ->
            lowerAppend ReferenceDialect.dialect first
            |> Result.bind (fun w -> ReferenceDialect.append w empty)
            |> Result.bind (fun tables ->
                ReferenceDialect.execute lowered.Statement tables
                |> Result.bind (answer lowered bindings)
                |> Result.mapError (sprintf "%A")))

    let private count (host: StreamHost) (dialect: Dialect) : Result<int, string> =
        lowerRead
            dialect
            (feedRead ceiling)
            { Bindings.none with
                Params = Map.ofList [ "p_position", Int 0 ] }
        |> Result.bind (fun lowered ->
            host.Host.Execute lowered.Statement
            |> Result.mapError (sprintf "the count read failed: %A")
            |> Result.map List.length)

    /// Run the scenario through `dialect` and the host: each step's name and whether it held, with what
    /// happened where it did not. A step after one that failed is not run.
    let run (dialect: Dialect) (host: StreamHost) : (string * Result<unit, string>) list =
        let created =
            create dialect
            |> Result.bind (fun c ->
                host.Drop c.Form.Table
                |> Result.bind (fun () -> host.Create c |> Result.mapError (sprintf "the creation failed: %A"))
                |> Result.bind (fun () ->
                    host.Create c |> Result.mapError (sprintf "the creation run again failed: %A"))
                |> Result.map (fun () -> c))

        let keyed (c: CreateStatement) =
            host.Key c.Form.Table
            |> Result.bind (fun key ->
                if key = c.Form.Key then
                    Ok()
                else
                    Error(sprintf "the engine's catalogue reports the key %A; the model declares %A" key c.Form.Key))

        let appended () =
            lowerAppend dialect first
            |> Result.bind (fun w ->
                match Write.run dialect host.Append w with
                | Ok n when n = List.length first.Rows -> Ok()
                | Ok n -> Error(sprintf "the engine wrote %d row(s); the append carries %d" n (List.length first.Rows))
                | Error f -> Error(WriteFailure.describe f))

        let conflicted () =
            lowerAppend dialect conflicting
            |> Result.bind (fun w ->
                match Write.run dialect host.Append w with
                | Error(WriteFailure.Conflict _) ->
                    count host dialect
                    |> Result.bind (fun n ->
                        if n = List.length first.Rows then
                            Ok()
                        else
                            Error(
                                sprintf
                                    "the conflict left %d row(s); the first append wrote %d"
                                    n
                                    (List.length first.Rows)
                            ))
                | Error f -> Error(sprintf "not a conflict: %s" (WriteFailure.describe f))
                | Ok n -> Error(sprintf "the engine wrote %d row(s) at a taken key" n))

        let read (pipeline: Transform list) (bindings: Bindings) () =
            lowerRead dialect pipeline bindings
            |> Result.bind (fun lowered ->
                match host.Host.Execute lowered.Statement with
                | Error e -> Error(sprintf "the host failed the read: %A" e)
                | Ok rows ->
                    let engine = answer lowered bindings rows

                    let reference = expected pipeline bindings |> Result.mapError UnresolvedSource

                    if Kit.agrees true engine reference then
                        Ok()
                    else
                        Error(sprintf "the engine answered %A; the reference answered %A" engine reference))

        match created with
        | Error e -> [ "create", Error e ]
        | Ok c ->
            let steps =
                [ "key", (fun () -> keyed c); "append", appended; "conflict", conflicted ]
                @ (reads |> List.map (fun (id, p, b) -> "read " + id, read p b))

            let rec go (acc: (string * Result<unit, string>) list) steps =
                match steps with
                | [] -> List.rev acc
                | (name, step) :: rest ->
                    match step () with
                    | Ok() -> go ((name, Ok()) :: acc) rest
                    | Error e -> List.rev ((name, Error e) :: acc)

            go [ "create", Ok() ] steps

    // ---- the emitted fixture set ----

    let private stamp (fields: (string * JVal) list) =
        Canonical.write Rendering.CrossHost (JObj(("kit", JStr Kit.version) :: fields))

    let private requestJson (r: AppendRequest) : JVal =
        JObj
            [ "table", JStr r.Table
              "columns", JArr(r.Columns |> List.map JStr)
              "rows", JArr(r.Rows |> List.map (List.map AppendFixtures.cellJson >> JArr)) ]

    let private perDialect (dialects: Dialect list) (f: Dialect -> JVal) : JVal =
        JObj(ReferenceDialect.dialect :: dialects |> List.map (fun d -> d.Name, f d))

    let private textOr (r: Result<string, string>) : JVal =
        match r with
        | Ok text -> JObj [ "text", JStr text ]
        | Error why -> JObj [ "refused", JStr why ]

    /// The scenario as emitted: the store model, each dialect's creation and conflict codes, the two
    /// appends with each dialect's text, and each read's pipeline with its bindings substituted, each
    /// dialect's text of it and the reference's answer after the first append.
    let scenarioJson (dialects: Dialect list) : string =
        stamp
            [ "model", ModelWire.encodeNodeJson model
              "create", perDialect dialects (fun d -> create d |> Result.map _.Text |> textOr)
              "conflictCodes", perDialect dialects (fun d -> JArr(d.KeyConflictCodes |> List.map JStr))
              "appends",
              JArr(
                  [ "first", first, false; "conflicting", conflicting, true ]
                  |> List.map (fun (id, r, conflicts) ->
                      JObj
                          [ "id", JStr id
                            "request", requestJson r
                            "conflicts", JBool conflicts
                            "texts", perDialect dialects (fun d -> lowerAppend d r |> Result.map _.Text |> textOr) ])
              )
              "reads",
              JArr(
                  reads
                  |> List.map (fun (id, pipeline, bindings) ->
                      JObj
                          [ "id", JStr id
                            "pipeline",
                            JArr(FoldSplit.bind bindings pipeline |> List.map DataFrameCodec.encodeTransform)
                            "texts",
                            perDialect dialects (fun d ->
                                lowerRead d pipeline bindings |> Result.map _.Statement.Text |> textOr)
                            "expected",
                            match expected pipeline bindings with
                            | Ok t -> ColumnCodec.encodeJson (Embedded t)
                            | Error why -> JObj [ "error", JStr why ] ])
              ) ]

    /// The emitted set, as (relative path, text): one scenario file under `streams/`.
    let emit (dialects: Dialect list) : (string * string) list =
        [ "streams/scenario.json", scenarioJson dialects ]
