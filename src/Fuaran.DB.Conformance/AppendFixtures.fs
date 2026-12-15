namespace Fuaran.DB.Conformance

open Fuaran.Core
open Fuaran.Compute
open Fuaran.DB
open Fuaran.DB.Provider

// ============================================================================
//  The one write's fixtures (Phase 100, DECISIONS.md D34): a ledger model with
//  one append-only keyed table, one table not marked append-only and one marked
//  append-only with no key; an append the check admits, and one refused for
//  each reason the check has. An admitted append is lowered through the dialect
//  under test, run by the host, and read back through the dialect's own read
//  lowering; the reference applies the same write statement to the same seed
//  and runs the same read statement, and the two must agree row for row.
// ============================================================================

/// One fixture of the one write: a writer, an append, and the verdict the check reaches.
type AppendFixture =
    {
        /// A stable id, the emitted file's name.
        Id: string
        /// What the fixture is there to show.
        Description: string
        /// The writer the append is checked for.
        Writer: Writer
        /// The append.
        Request: AppendRequest
        /// `None` when the check admits the append; else the code it refuses it with.
        Refused: string option
    }

/// What the kit needs from a host to certify the one write: the read host, which seeds the ledger
/// and runs the read-back, and a way to run a write statement, answering how many rows it wrote.
type WriteHost =
    {
        /// The read host: its seed replaces the ledger's tables before each admitted fixture.
        Host: Host
        /// Run one write statement against the seeded database, answering the rows written.
        Append: WriteStatement -> Result<int, HostFailure>
    }

/// One write fixture's verdict.
[<RequireQualifiedAccess>]
type AppendVerdict =
    /// Admitted, written by the host, and read back as the reference reads it back.
    | Agreed
    /// Refused by the check with the fixture's code, before any statement existed.
    | RefusedAsExpected of code: string
    /// Admitted, and refused by the dialect by name: an append past its engine's ceiling.
    | DialectRefused of reason: string
    /// Anything else, with what happened.
    | Unexpected of detail: string

/// One write fixture's outcome.
type AppendReport =
    {
        /// The fixture's id.
        Fixture: string
        /// The verdict.
        Verdict: AppendVerdict
        /// The write statement's text, where one was written.
        Statement: string option
    }

/// The one write's seed, fixtures and runner (`validator:Fuaran.DB.Conformance.Append`).
[<RequireQualifiedAccess>]
module AppendFixtures =

    let private column (id: string) (name: string) (physical: string) (ty: ColumnType) (cls: string) =
        { Id = id
          Kind = NodeKind.Column(ColumnSpec.create name physical ty cls)
          Children = [] }

    let private node (id: string) (kind: NodeKind) (children: ModelNode list) =
        { Id = id
          Kind = kind
          Children = children }

    /// The read-back's row ceiling.
    let ceiling = 1000

    /// The ledger: `events`, append-only under the key `(stream, version)`, its payload classified
    /// `restricted`; `accounts`, not marked append-only; and `drafts`, marked append-only with no key,
    /// which the model rules refuse and which is here so the check's refusal of it is covered; and
    /// `ticks`, append-only under a 64-bit integer serial position (DECISIONS.md D46).
    let model: ModelNode =
        node
            "m:ledger"
            (NodeKind.Model
                { Name = "ledger"
                  Classifications = [ "public"; "restricted" ]
                  Recordable = [] })
            [ node
                  "s:ledger"
                  (NodeKind.Source { Name = "ledger"; Fingerprint = None })
                  [ node
                        "t:events"
                        (NodeKind.Table
                            { Name = "events"
                              Physical = "LEDGER_EVENTS" })
                        [ column "c:events.stream" "stream" "EVT_STREAM" StringType "public"
                          column "c:events.version" "version" "EVT_VERSION" IntType "public"
                          column "c:events.kind" "kind" "EVT_KIND" StringType "public"
                          column "c:events.payload" "payload" "EVT_PAYLOAD" StringType "restricted"
                          node
                              "k:events"
                              (NodeKind.Key(
                                  { Name = "stream position"
                                    ColumnIds = [ "c:events.stream"; "c:events.version" ] }
                                  : KeySpec
                              ))
                              []
                          node "a:events" (NodeKind.AppendOnly({ Name = "events append" }: AppendOnlySpec)) [] ]
                    node
                        "t:accounts"
                        (NodeKind.Table
                            { Name = "accounts"
                              Physical = "LEDGER_ACCOUNTS" })
                        [ column "c:accounts.id" "id" "ACC_ID" IntType "public"
                          column "c:accounts.name" "name" "ACC_NAME" StringType "public" ]
                    node
                        "t:drafts"
                        (NodeKind.Table
                            { Name = "drafts"
                              Physical = "LEDGER_DRAFTS" })
                        [ column "c:drafts.note" "note" "DRF_NOTE" StringType "public"
                          node "a:drafts" (NodeKind.AppendOnly({ Name = "drafts append" }: AppendOnlySpec)) [] ]
                    // An append-only table keyed by a 64-bit integer serial position (DECISIONS.md D46).
                    node
                        "t:ticks"
                        (NodeKind.Table
                            { Name = "ticks"
                              Physical = "LEDGER_TICKS" })
                        [ column "c:ticks.serial" "serial" "TCK_SERIAL" Int64Type "public"
                          column "c:ticks.note" "note" "TCK_NOTE" StringType "public"
                          node
                              "k:ticks"
                              (NodeKind.Key(
                                  { Name = "serial"
                                    ColumnIds = [ "c:ticks.serial" ] }
                                  : KeySpec
                              ))
                              []
                          node "a:ticks" (NodeKind.AppendOnly({ Name = "ticks append" }: AppendOnlySpec)) [] ] ]
              node
                  "l:ledger"
                  (NodeKind.Limit
                      { LimitSpec.rows "ledger" ceiling with
                          TimeoutSeconds = Some 30 })
                  [] ]

    /// The seed, in model names: two events of stream `a`, one account, and one tick past the 32-bit range.
    let tables: Map<string, Table> =
        Map.ofList
            [ "events",
              Fixtures.tableOf
                  [ "stream", StringType
                    "version", IntType
                    "kind", StringType
                    "payload", StringType ]
                  [ [ Str "a"; Int 1; Str "opened"; Str "{}" ]
                    [ Str "a"; Int 2; Str "noted"; Str "{\"n\":1}" ] ]
              "accounts", Fixtures.tableOf [ "id", IntType; "name", StringType ] [ [ Int 1; Str "ann" ] ]
              "ticks",
              Fixtures.tableOf [ "serial", Int64Type; "note", StringType ] [ [ Int64 4294967296L; Str "seed" ] ] ]

    /// The seed as a host places it: keyed and named physically.
    let physical: Map<string, Table> = PlacementLaws.physicalTables model tables

    /// A writer that may write every classification the ledger declares.
    let writer: Writer =
        { Principal = "ledger-writer"
          Writable = [ "public"; "restricted" ] }

    /// The subject the read-back is admitted for: every classification, row by row.
    let subject: Subject =
        { Principal = "ledger-reader"
          Attributes = Map.empty
          Grants =
            [ { Classification = "public"
                Level = GrantLevel.RowLevel }
              { Classification = "restricted"
                Level = GrantLevel.RowLevel } ] }

    let private eventColumns = [ "stream"; "version"; "kind"; "payload" ]

    let private event (stream: string) (version: int) (kind: string) (payload: string) =
        [ Str stream; Int version; Str kind; Str payload ]

    let private request (table: string) (columns: string list) (rows: Cell list list) : AppendRequest =
        { Table = table
          Columns = columns
          Rows = rows }

    let private admitted (id: string) (description: string) (r: AppendRequest) : AppendFixture =
        { Id = id
          Description = description
          Writer = writer
          Request = r
          Refused = None }

    let private refused (code: string) (id: string) (description: string) (r: AppendRequest) : AppendFixture =
        { admitted id description r with
            Refused = Some code }

    let private twoEvents =
        request "events" eventColumns [ event "b" 1 "opened" "{}"; event "b" 2 "closed" "{\"ok\":true}" ]

    /// Every fixture, in order: the admitted appends, then one refusal per rule of the check.
    let all: AppendFixture list =
        [ admitted "append-two-rows" "two rows appended to the append-only table, every value a parameter" twoEvents
          admitted
              "append-columns-reordered"
              "the append names the columns in another order than the model; each value lands in its column"
              (request
                  "events"
                  [ "payload"; "kind"; "version"; "stream" ]
                  [ [ Str "{}"; Str "opened"; Int 1; Str "c" ] ])
          admitted
              "append-null-payload"
              "a null in a column outside the key is written as a null"
              (request "events" eventColumns [ [ Str "d"; Int 1; Str "opened"; Null ] ])
          admitted
              "append-many-rows"
              "700 rows of 4 values: an engine with a ceiling on a statement's parameters refuses it by name"
              (request "events" eventColumns (List.init 700 (fun i -> event "m" (i + 1) "tick" (string i))))
          { admitted "append-no-writes" "a writer that may write no classification writes nothing" twoEvents with
              Writer = { Principal = "nobody"; Writable = [] }
              Refused = Some "DB-WRITE-NONE" }
          refused
              "DB-WRITE-TABLE-UNKNOWN"
              "append-unknown-table"
              "a table the model does not hold"
              { twoEvents with Table = "returns" }
          refused
              "DB-WRITE-NOT-APPEND-ONLY"
              "append-not-append-only"
              "a table not marked append-only admits no write"
              (request "accounts" [ "id"; "name" ] [ [ Int 2; Str "bo" ] ])
          refused
              "DB-WRITE-UNKEYED"
              "append-unkeyed"
              "a table marked append-only with no key admits no write"
              (request "drafts" [ "note" ] [ [ Str "x" ] ])
          refused
              "DB-WRITE-COLUMN-UNKNOWN"
              "append-unknown-column"
              "a column the table does not hold"
              (request "events" (eventColumns @ [ "extra" ]) [ event "b" 1 "opened" "{}" @ [ Str "x" ] ])
          refused
              "DB-WRITE-COLUMN-REPEATED"
              "append-repeated-column"
              "a column named twice"
              (request "events" (eventColumns @ [ "kind" ]) [ event "b" 1 "opened" "{}" @ [ Str "x" ] ])
          refused
              "DB-WRITE-COLUMN-MISSING"
              "append-column-missing"
              "a column of the table left out: what is stored is what the append says, never an engine default"
              (request "events" [ "stream"; "version"; "kind" ] [ [ Str "b"; Int 1; Str "opened" ] ])
          { refused
                "DB-WRITE-COLUMN-NOT-WRITABLE"
                "append-column-not-writable"
                "the payload is classified restricted, which this writer may not write"
                twoEvents with
              Writer =
                  { Principal = "public-writer"
                    Writable = [ "public" ] } }
          refused "DB-WRITE-NO-ROWS" "append-no-rows" "an append of no row" (request "events" eventColumns [])
          refused
              "DB-WRITE-ROW-WIDTH"
              "append-row-width"
              "a row of three cells under four columns"
              (request "events" eventColumns [ event "b" 1 "opened" "{}"; [ Str "b"; Int 2; Str "closed" ] ])
          refused
              "DB-WRITE-CELL-TYPE"
              "append-cell-type"
              "a string in the int column"
              (request "events" eventColumns [ [ Str "b"; Str "one"; Str "opened"; Str "{}" ] ])
          refused
              "DB-WRITE-KEY-NULL"
              "append-null-key"
              "a row with no value in a key column"
              (request "events" eventColumns [ [ Str "b"; Null; Str "opened"; Str "{}" ] ])
          admitted
              "append-int64-key"
              "rows keyed by a 64-bit integer serial position, at both extremes and past 2^53: each written whole"
              (request
                  "ticks"
                  [ "serial"; "note" ]
                  [ [ Int64 System.Int64.MaxValue; Str "last" ]
                    [ Int64 System.Int64.MinValue; Str "first" ]
                    [ Int64 9007199254740993L; Str "past 2^53" ] ])
          refused
              "DB-WRITE-KEY-NULL"
              "append-int64-null-key"
              "a row with no value in a 64-bit integer key column"
              (request "ticks" [ "serial"; "note" ] [ [ Null; Str "none" ] ]) ]

    /// The read-back: every row of the appended table, ordered by its key, through `dialect`'s own read
    /// lowering.
    let readBack (dialect: Dialect) (table: string) : Result<Lowered, string> =
        let key =
            match table with
            | "ticks" -> [ "serial" ]
            | _ -> [ "stream"; "version" ]

        let pipeline =
            [ Sort [ for k in key -> Slot.Lit k, Asc ]
              Limit(Slot.Lit ceiling, Slot.Lit 0) ]

        match Policy.admit model subject (Ref table) pipeline with
        | Error r -> Error(sprintf "the read-back was refused: %A" r)
        | Ok a ->
            FoldSplit.lower a dialect Bindings.none
            |> Result.mapError (sprintf "the read-back lowered to no statement: %A")

    /// Check and lower one fixture's append through `dialect`: the check's refusal, the dialect's, or
    /// the write statement.
    let lower (dialect: Dialect) (f: AppendFixture) : Result<WriteStatement, Choice<AppendRefusal, WriteRefusal>> =
        Append.admit f.Writer model f.Request
        |> Result.mapError Choice1Of2
        |> Result.bind (Write.lower dialect >> Result.mapError Choice2Of2)

    let private readTable (lowered: Lowered) (rows: Cell list list) : Result<Table, EvalError> =
        match FoldSplit.answer lowered (fun name -> Error(UnresolvedSource name)) Bindings.none rows with
        | Ok answer -> Ok answer.Table
        | Error(Unanswered.Evaluation e) -> Error e
        | Error(Unanswered.Unreadable e) -> Error(UnresolvedSource(sprintf "the read-back could not be read: %A" e))
        | Error(Unanswered.RowCapReached r) -> Error(UnresolvedSource(sprintf "the read-back was cut: %A" r))

    /// Run one fixture through `dialect` and the host.
    let runFixture (dialect: Dialect) (host: WriteHost) (f: AppendFixture) : AppendReport =
        let report verdict statement =
            { Fixture = f.Id
              Verdict = verdict
              Statement = statement }

        match lower dialect f, f.Refused with
        | Error(Choice1Of2 r), Some code when Append.code r = code -> report (AppendVerdict.RefusedAsExpected code) None
        | Error(Choice1Of2 r), _ ->
            report (AppendVerdict.Unexpected(sprintf "the check refused it: %s" (Append.describe r))) None
        | Ok w, Some code ->
            report (AppendVerdict.Unexpected(sprintf "admitted; the check should refuse %s" code)) (Some w.Text)
        | Error(Choice2Of2(WriteRefusal.DialectRefuses(Construct.Append _, why))), None ->
            report (AppendVerdict.DialectRefused why) None
        | Error(Choice2Of2 r), _ -> report (AppendVerdict.Unexpected(WriteRefusal.describe r)) None
        | Ok w, None ->
            let wrote = Some w.Text
            let expectedRows = List.length f.Request.Rows

            let outcome =
                readBack dialect f.Request.Table
                |> Result.bind (fun lowered ->
                    host.Host.Seed physical
                    |> Result.bind (fun () ->
                        match host.Append w with
                        | Error e -> Error(sprintf "the host failed the write: %A" e)
                        | Ok n when n <> expectedRows ->
                            Error(sprintf "the host wrote %d row(s); the append carries %d" n expectedRows)
                        | Ok _ ->
                            match host.Host.Execute lowered.Statement with
                            | Error e -> Error(sprintf "the host failed the read-back: %A" e)
                            | Ok rows ->
                                let reference =
                                    ReferenceDialect.append w physical
                                    |> Result.mapError UnresolvedSource
                                    |> Result.bind (ReferenceDialect.execute lowered.Statement)
                                    |> Result.bind (readTable lowered)

                                let engine = readTable lowered rows

                                if Kit.agrees true engine reference then
                                    Ok()
                                else
                                    Error(
                                        sprintf "the engine read back %A; the reference read back %A" engine reference
                                    )))

            match outcome with
            | Ok() -> report AppendVerdict.Agreed wrote
            | Error detail -> report (AppendVerdict.Unexpected detail) wrote

    /// Run every fixture through `dialect` and the host.
    let run (dialect: Dialect) (host: WriteHost) : AppendReport list =
        all |> List.map (runFixture dialect host)

    // ---- the emitted fixture set ----

    let private stamp (fields: (string * JVal) list) =
        Canonical.write Rendering.CrossHost (JObj(("kit", JStr Kit.version) :: fields))

    /// A cell in the expression codec's own spelling of a literal's cell.
    let internal cellJson (c: Cell) : JVal =
        match DataFrameCodec.encodeExpr (Lit c) with
        | JObj fs ->
            fs
            |> List.tryFind (fun (k, _) -> k = "cell")
            |> Option.map snd
            |> Option.defaultWith (fun () -> failwith "the expression codec spells a literal without its cell")
        | other -> failwithf "the expression codec spells a literal as %A" other

    /// One fixture as emitted: its writer, its append, the verdict the check reaches, and, for an
    /// admitted append, each dialect's text of it, or the dialect's refusal of it by name, the reference
    /// dialect first.
    let fixtureJson (dialects: Dialect list) (f: AppendFixture) : string =
        stamp (
            [ "id", JStr f.Id
              "description", JStr f.Description
              "writer",
              JObj
                  [ "principal", JStr f.Writer.Principal
                    "writable", JArr(f.Writer.Writable |> List.map JStr) ]
              "request",
              JObj
                  [ "table", JStr f.Request.Table
                    "columns", JArr(f.Request.Columns |> List.map JStr)
                    "rows", JArr(f.Request.Rows |> List.map (List.map cellJson >> JArr)) ] ]
            @ (match f.Refused with
               | Some code -> [ "refused", JStr code ]
               | None ->
                   [ "admitted",
                     JObj
                         [ "rows", JInt(List.length f.Request.Rows)
                           "texts",
                           JObj(
                               ReferenceDialect.dialect :: dialects
                               |> List.map (fun d ->
                                   d.Name,
                                   match lower d f with
                                   | Ok w -> JObj [ "text", JStr w.Text ]
                                   | Error(Choice2Of2 r) -> JObj [ "refused", JStr(WriteRefusal.describe r) ]
                                   | Error(Choice1Of2 r) -> JObj [ "refused", JStr(Append.describe r) ])
                           ) ] ])
        )

    /// The emitted set, as (relative path, text): the ledger seed, a manifest, and one file per fixture,
    /// under `appends/`, each admitted append's text pinned through the reference dialect and `dialects`.
    let emit (dialects: Dialect list) : (string * string) list =
        [ "appends/manifest.json",
          stamp
              [ "fixtures", JArr(all |> List.map (fun f -> JStr f.Id))
                "count", JInt(List.length all) ]
          "appends/seed.json",
          stamp
              [ "model", ModelWire.encodeNodeJson model
                "tables",
                JObj(
                    physical
                    |> Map.toList
                    |> List.map (fun (k, t) -> k, ColumnCodec.encodeJson (Embedded t))
                ) ] ]
        @ (all
           |> List.map (fun f -> "appends/fixtures/" + f.Id + ".json", fixtureJson dialects f))
