/// The connection record (Phase 1903): the op vocabulary and its laws, the statement hash, the
/// recording rule read off the emitted wire, the capture and the replay, the reader's refusals, the
/// fingerprint guarding each statement (the carried task 2008.t3), and the export a witness signs.
module Fuaran.DB.Tests.SessionTests

open System
open System.Security.Cryptography
open System.Text
open Expecto
open Fuaran.Core
open Fuaran.Compute
open Fuaran.DB
open Fuaran.DB.Provider
open Fuaran.DB.Conformance
open Fuaran.DB.Session
open Fuaran.DB.Tests.Sample

// ---- the worked session ----

/// Values the record must never carry: a classified address in the source, a literal compared with
/// it in a request, and the classified change column's maximum.
let private secretEmail = "alice.secret@example.org"
let private needle = "needle.literal@example.org"
let private secretChange = "2031-07-14T09:26:53Z"

let private withChange (cls: string) =
    table
        "t:customers"
        "customers"
        [ col "c:customers.customer_id" "customer_id" IntType "public"
          col "c:customers.email" "email" StringType "personal"
          col "c:customers.updated_at" "updated_at" (TimestampType TimeUnit.Seconds) cls ]

/// The worked model: orders are public, a customer's address is personal, and the model marks only
/// `public` recordable. `customerChange` classifies the customers' change column.
let modelWith (recordable: string list) (customerChange: string) : ModelNode =
    { Id = "m:shop"
      Kind =
        NodeKind.Model
            { Name = "shop"
              Classifications = [ "public"; "personal" ]
              Recordable = recordable }
      Children =
        [ { Id = "s:shop"
            Kind =
              NodeKind.Source
                  { Name = "shop"
                    Fingerprint =
                      Some(
                          FingerprintMethod.RowCountMaxChange
                              [ "t:orders", "c:orders.updated_at"; "t:customers", "c:customers.updated_at" ]
                      ) }
            Children =
              [ table
                    "t:orders"
                    "orders"
                    [ col "c:orders.order_id" "order_id" IntType "public"
                      col "c:orders.customer_id" "customer_id" IntType "public"
                      col "c:orders.amount" "amount" IntType "public"
                      col "c:orders.channel" "channel" StringType "public"
                      col "c:orders.updated_at" "updated_at" (TimestampType TimeUnit.Seconds) "public" ]
                withChange customerChange ] }
          leaf
              "l:cost"
              (NodeKind.Limit
                  { Name = "cost"
                    MaxRows = 1000
                    MaxJoins = Some 1
                    MaxGroupKeys = Some 2
                    MinGroupSize = None
                    TimeoutSeconds = Some 30 }) ] }

let model = modelWith [ "public" ] "personal"

let private analyst: Subject =
    { Principal = "analyst"
      Attributes = Map.empty
      Grants =
        [ { Classification = "public"
            Level = GrantLevel.RowLevel }
          { Classification = "personal"
            Level = GrantLevel.RowLevel } ] }

let private tableOf (schema: (string * ColumnType) list) (rows: Cell list list) : Table =
    { Schema = Sample.fields schema
      Columns =
        schema
        |> List.mapi (fun j (n, ty) -> Sample.column n ty (rows |> List.map (List.item j))) }

/// The source as an engine holds it, by model table name.
let private held: Map<string, Table> =
    Map.ofList
        [ "orders",
          tableOf
              [ "order_id", IntType
                "customer_id", IntType
                "amount", IntType
                "channel", StringType
                "updated_at", (TimestampType TimeUnit.Seconds) ]
              [ [ Int 1; Int 7; Int 40; Str "web"; Timestamp "2026-10-01T08:00:00Z" ]
                [ Int 2; Int 7; Int 5; Str "shop"; Timestamp "2026-10-02T08:00:00Z" ]
                [ Int 3; Int 8; Int 25; Str "web"; Timestamp "2026-10-03T08:00:00Z" ]
                [ Int 4; Int 9; Int 60; Str "retail"; Timestamp "2026-10-04T08:00:00Z" ] ]
          "customers",
          tableOf
              [ "customer_id", IntType
                "email", StringType
                "updated_at", (TimestampType TimeUnit.Seconds) ]
              [ [ Int 7; Str secretEmail; Timestamp secretChange ]
                [ Int 8; Str needle; Timestamp "2026-10-05T08:00:00Z" ] ] ]

/// The engine: the reference dialect's interpreter over the held tables, counting its calls.
let private engine (m: ModelNode) (calls: int ref) : Execute =
    let tables = PlacementLaws.physicalTables m held

    fun statement ->
        calls.Value <- calls.Value + 1
        ReferenceDialect.execute statement tables |> Result.mapError (sprintf "%A")

/// The host's clock: a fresh sequence of instants per session.
let private clock () : unit -> string =
    let n = ref 0

    fun () ->
        n.Value <- n.Value + 1
        sprintf "2026-10-11T10:00:%02dZ" n.Value

let private actor = Actor.Human "host"

/// The public request: orders over a threshold, newest first, then a local filter the reference
/// dialect refuses to lower (pattern matching), so the run has a suffix to evaluate.
let publicPipeline (threshold: int) : Transform list =
    [ Filter(Binary(Gt, Col "amount", Lit(Int threshold)))
      Sort [ Slot.Lit "order_id", Asc ]
      Limit(Slot.Lit 100, Slot.Lit 0)
      Filter(Binary(StartsWith, Col "channel", Lit(Str "w"))) ]

/// The personal request: a customer by address.
let personalPipeline: Transform list =
    [ Filter(Binary(Eq, Col "email", Lit(Str needle)))
      Sort [ Slot.Lit "customer_id", Asc ]
      Limit(Slot.Lit 10, Slot.Lit 0) ]

let private ok (what: string) (r: Result<'a, 'e>) : 'a =
    match r with
    | Ok v -> v
    | Error e -> failtestf "%s: %A" what e

let private readingOf (m: ModelNode) (orders: Table) (customers: Table) : FingerprintReading =
    let answer (t: Table) (changeAt: string) =
        let col = t.Columns |> List.find (fun c -> c.Name = changeAt)

        let max =
            (Column.toCells col)
            |> List.filter (fun c -> not (Cell.isNull c))
            |> List.sortWith (fun a b -> Cell.compare a b |> Option.defaultValue 0)
            |> List.tryLast
            |> Option.defaultValue Null

        [ Int(Table.rowCount t); max ]

    match Probe.forSource ReferenceDialect.dialect "s:shop" m with
    | Ok(Probe.Tables probes) ->
        Probe.readTables probes [ answer orders "updated_at"; answer customers "updated_at" ]
        |> ok "readTables"
    | other -> failtestf "expected table probes, got %A" other

/// Drive the worked session: a schema report, the public request guarded by a fingerprint and run,
/// a second fingerprint, the personal request run, and a refused request. `execute` is the engine,
/// or a record's replay executor.
let drive (m: ModelNode) (execute: Execute) : Session =
    let now = clock ()

    let schema: ReportedSchema =
        { Tables =
            [ { Name = "dbo.orders"
                Columns =
                  Sample.fields
                      [ "ORDER_ID", IntType
                        "CUSTOMER_ID", IntType
                        "AMOUNT", IntType
                        "CHANNEL", StringType
                        "UPDATED_AT", TimestampType TimeUnit.Seconds ] }
              { Name = "dbo.customers"
                Columns =
                  Sample.fields
                      [ "CUSTOMER_ID", IntType
                        "EMAIL", StringType
                        "UPDATED_AT", (TimestampType TimeUnit.Seconds) ] } ] }

    let resolve name = Error(EvalError.UnresolvedSource name)

    let s0 =
        Session.start actor m ReferenceDialect.dialect "1.0" "session-1" "a-secret-the-host-keeps" (now ())
        |> ok "start"

    let s1 = s0 |> Session.reportSchema "shop" schema (now ()) |> ok "schema"

    let s2, _ =
        s1
        |> Session.request "q1" analyst "orders" (publicPipeline 10) (now ())
        |> ok "request q1"

    let s3, _ = s2 |> Session.lower "q1" Bindings.none (now ()) |> ok "lower q1"

    let s4 =
        s3
        |> Session.guard "q1" "s:shop" (readingOf m held.["orders"] held.["customers"]) (now ())
        |> ok "guard q1"

    let s5, _ = s4 |> Session.run "q1" execute now resolve Bindings.none |> ok "run q1"

    let s6, _ =
        s5
        |> Session.request "q2" analyst "customers" personalPipeline (now ())
        |> ok "request q2"

    let s7, _ = s6 |> Session.lower "q2" Bindings.none (now ()) |> ok "lower q2"

    let s8 =
        s7
        |> Session.guard "q2" "s:shop" (readingOf m held.["orders"] held.["customers"]) (now ())
        |> ok "guard q2"

    let s9, _ = s8 |> Session.run "q2" execute now resolve Bindings.none |> ok "run q2"

    let nobody =
        { analyst with
            Principal = "nobody"
            Grants = [] }

    let s10, _ =
        s9
        |> Session.request "q3" nobody "orders" (publicPipeline 1) (now ())
        |> ok "request q3"

    s10

let private opsOf (s: Session) = s.Records |> List.map _.Op

let private unitOf (text: string) : UnitOfMeasure =
    match Unit.parse text with
    | Ok u -> u
    | Error e -> failwithf "unit '%s' refused: %A" text e

/// The fully recordable worked model with the order amount stated in kilograms: a record whose
/// statement columns carry a unit.
let measuredModel: ModelNode =
    modelWith [ "public"; "personal" ] "personal"
    |> Sample.replace "c:orders.amount" (fun n ->
        match n.Kind with
        | NodeKind.Column c ->
            { n with
                Kind =
                    NodeKind.Column
                        { c with
                            Field = c.Field |> Field.withUnit (unitOf "kg") } }
        | _ -> failwith "c:orders.amount is not a column")

/// The worked session over the measured model.
let measured () =
    drive measuredModel (engine measuredModel (ref 0))

// ---- a request joining a grouped operand (Phase 36) ----

/// The worked model with the relation from an order to its customer declared, so a customer can be
/// left-joined to a grouped operand over orders on the customer key.
let operandModelWith (recordable: string list) : ModelNode =
    let m = modelWith recordable "personal"

    { m with
        Children =
            m.Children
            @ [ leaf
                    "j:orders-customers"
                    (NodeKind.Join
                        { Name = "order customer"
                          Left = "t:orders"
                          Right = "t:customers"
                          On = [ "c:orders.customer_id", "c:customers.customer_id" ] }) ] }

/// One row per customer: the largest order over a threshold, written as a literal.
let spend: Operand =
    { Name = "spend"
      Table = "orders"
      Pipeline =
        [ Filter(Binary(Gt, Col "amount", Lit(Int 1)))
          GroupBy(
              [ "customer_id" ],
              [ { Name = "top"
                  Fn = Max
                  Of = "amount"
                  Weight = None } ]
          ) ] }

/// Each customer's key, left-joined to its largest order: reads only public columns.
let operandPipeline: Transform list =
    [ Project [ "customer_id", "customer_id" ]
      Join(Ref "spend", [ "customer_id", "customer_id" ], Left)
      Sort [ Slot.Lit "customer_id", Asc ]
      Limit(Slot.Lit 100, Slot.Lit 0) ]

/// A source table by model name, as the host's resolver answers it.
let private resolveHeld (name: string) : Result<Table, EvalError> =
    match Map.tryFind name held with
    | Some t -> Ok t
    | None -> Error(EvalError.UnresolvedSource name)

/// A session over `m` that admits, lowers and runs one request joining `spend`.
let operandSession (m: ModelNode) (subject: Subject) (pipeline: Transform list) : Session * Result<Table, RunFailure> =
    let now = clock ()

    let s0 =
        Session.start actor m ReferenceDialect.dialect "1.0" "session-operand" "a-secret-the-host-keeps" (now ())
        |> ok "start"

    let s1, verdict =
        s0
        |> Session.requestWith "q1" subject "customers" [ spend ] pipeline (now ())
        |> ok "request"

    match verdict with
    | Error r -> failtestf "refused: %s" (Policy.describe r)
    | Ok _ ->
        let s2, _ = s1 |> Session.lower "q1" Bindings.none (now ()) |> ok "lower"

        s2
        |> Session.run "q1" (engine m (ref 0)) now resolveHeld Bindings.none
        |> ok "run"

/// A subject granted public columns in aggregate only: the operand's filter reads an order's amount
/// row by row, so the request is refused inside the operand.
let private aggregateOnly: Subject =
    { analyst with
        Principal = "aggregator"
        Grants =
            [ { Classification = "public"
                Level = GrantLevel.Aggregate } ] }

/// The operand session as a stream: the request admitted and run, then the same request by a subject
/// not granted the operand's rows, refused.
let operandStream () : Session =
    let m = operandModelWith [ "public" ]
    let s, _ = operandSession m analyst operandPipeline

    let s', _ =
        s
        |> Session.requestWith "q2" aggregateOnly "customers" [ spend ] operandPipeline "2026-10-11T10:00:59Z"
        |> ok "request q2"

    s'

// ---- a keyed grant (Phase 40) ----

/// The operand model with the customer key classified `personal` on both tables, and a group floor of
/// two declared, for a subject that reads personal columns only as keys and in aggregate.
let keyedModel: ModelNode =
    let personal (n: ModelNode) =
        match n.Kind with
        | NodeKind.Column c ->
            { n with
                Kind = NodeKind.Column { c with Classification = "personal" } }
        | _ -> failwith "not a column"

    operandModelWith [ "public" ]
    |> Sample.replace "c:orders.customer_id" personal
    |> Sample.replace "c:customers.customer_id" personal
    |> Sample.replace "l:cost" (fun n ->
        match n.Kind with
        | NodeKind.Limit l ->
            { n with
                Kind = NodeKind.Limit { l with MinGroupSize = Some 2 } }
        | _ -> failwith "not a limit")

/// A subject reading public columns row by row and personal columns only as keys and in aggregate.
let keyholder: Subject =
    { analyst with
        Principal = "keyholder"
        Grants =
            [ { Classification = "public"
                Level = GrantLevel.RowLevel }
              { Classification = "personal"
                Level = GrantLevel.Keyed } ] }

/// The customers joined on their key to each one's largest order, then re-aggregated to one row: the
/// key keys the operand's grouping and the join, and never reaches the result.
let keyedPipeline: Transform list =
    [ Project [ "customer_id", "customer_id" ]
      Join(Ref "spend", [ "customer_id", "customer_id" ], Inner)
      GroupBy(
          [],
          [ { Name = "customers"
              Fn = Count
              Of = "customer_id"
              Weight = None }
            { Name = "largest"
              Fn = Max
              Of = "top"
              Weight = None } ]
      )
      Limit(Slot.Lit 10, Slot.Lit 0) ]

/// The same join returning the key under another name: refused, naming the result column.
let keyReturned: Transform list =
    [ Project [ "customer_id", "customer_id" ]
      Join(Ref "spend", [ "customer_id", "customer_id" ], Inner)
      Project [ "customer_id", "customer"; "top", "top" ]
      Limit(Slot.Lit 10, Slot.Lit 0) ]

/// The keyed session as a stream: the re-aggregated request admitted, lowered and run, then a request
/// returning the key, refused.
let keyedStream () : Session =
    let s, _ = operandSession keyedModel keyholder keyedPipeline

    let s', _ =
        s
        |> Session.requestWith "q2" keyholder "customers" [ spend ] keyReturned "2026-10-11T10:00:59Z"
        |> ok "request q2"

    s'

/// The seeded steps (DECISIONS.md D23), one per table each answers, by the name of its stream.
let seededSteps: (string * Transform) list =
    let kmeans (output: KMeansOutput) =
        KMeans
            { KMeansSpec.create [ "amount", Col "amount" ] 2 7L with
                Output = output }

    let bootstrap (output: BootstrapOutput) =
        Bootstrap
            { BootstrapSpec.create
                  [ { Name = "spend"
                      Fn = Mean
                      Of = "amount"
                      Weight = None } ]
                  20
                  7L with
                Level = Some 0.9
                Output = output }

    [ "kmeans-assignments", kmeans KMeansOutput.Assignments
      "kmeans-centres", kmeans KMeansOutput.Centres
      "kmeans-summary", kmeans KMeansOutput.Summary
      "bootstrap-replicates", bootstrap BootstrapOutput.Replicates
      "bootstrap-summary", bootstrap BootstrapOutput.Summary ]

/// A session whose one request carries `step` over the orders sorted on their key, so the rows reach
/// the step in one order whatever order the engine returns them in: admitted, lowered (the statement
/// reads the table; the sort, the step and the page run locally) and run.
let seededStream (name: string) (step: Transform) : Session * Table =
    let now = clock ()

    let s0 =
        Session.start actor model ReferenceDialect.dialect "1.0" ("session-" + name) "a-secret-the-host-keeps" (now ())
        |> ok "start"

    let s1, verdict =
        s0
        |> Session.request
            "q1"
            analyst
            "orders"
            [ Sort [ Slot.Lit "order_id", Asc ]; step; Limit(Slot.Lit 100, Slot.Lit 0) ]
            (now ())
        |> ok "request"

    match verdict with
    | Error r -> failtestf "%s: refused: %s" name (Policy.describe r)
    | Ok _ ->
        let s2, _ = s1 |> Session.lower "q1" Bindings.none (now ()) |> ok "lower"

        match
            s2
            |> Session.run "q1" (engine model (ref 0)) now resolveHeld Bindings.none
            |> ok "run"
        with
        | s3, Ok t -> s3, t
        | _, Error e -> failtestf "%s: the run failed: %A" name e

/// The two steps over a column the subject reads only in aggregate, by their wire tags: neither is an
/// aggregate the group floor governs, so each is refused by the grant's own rule (D23).
let refusedSteps: (string * Transform) list =
    [ "kmeans", KMeans(KMeansSpec.create [ "amount", Col "amount" ] 2 7L)
      "bootstrap",
      Bootstrap(
          BootstrapSpec.create
              [ { Name = "spend"
                  Fn = Mean
                  Of = "amount"
                  Weight = None } ]
              20
              7L
      ) ]

/// A session whose one request carries `step`, for a subject granted public columns in aggregate only:
/// refused before anything lowers, so the record holds the pipeline as received and the refusal's
/// code, and nothing after it.
let refusedStepStream (kind: string) (step: Transform) : Session =
    let now = clock ()

    let s0 =
        Session.start actor model ReferenceDialect.dialect "1.0" ("session-" + kind) "a-secret-the-host-keeps" (now ())
        |> ok "start"

    let s1, verdict =
        s0
        |> Session.request "q1" aggregateOnly "orders" [ step; Limit(Slot.Lit 100, Slot.Lit 0) ] (now ())
        |> ok "request"

    match verdict with
    | Error(PolicyRefusal.AggregateOnly(PolicySite.Step 1, c, _)) when c.Column = "amount" -> s1
    | other -> failtestf "%s: expected the amount refused as aggregate-only, got %A" kind other

/// The keyed join re-aggregated to one row, counting the key and a copy of it no row holds: the floor
/// counts both, and the copy's count is zero (DECISIONS.md D21).
let keyedNone: Transform list =
    [ Project [ "customer_id", "customer_id" ]
      Join(Ref "spend", [ "customer_id", "customer_id" ], Inner)
      Derive("never", Case([ Binary(Lt, Col "top", Lit(Int -1)), Col "customer_id" ], Lit Null))
      GroupBy(
          [],
          [ { Name = "customers"
              Fn = Count
              Of = "customer_id"
              Weight = None }
            { Name = "nevers"
              Fn = Count
              Of = "never"
              Weight = None } ]
      )
      Limit(Slot.Lit 10, Slot.Lit 0) ]

let private seed = 19030
let private iterations = 300

let private hmac (key: string) : Signer =
    { KeyId = "host-key"
      Sign = fun bytes -> (new HMACSHA256(Encoding.UTF8.GetBytes key)).ComputeHash bytes }

[<Tests>]
let tests =
    testList
        "connection record"
        [ testCase
              "a seeded request is admitted, lowered and run for each table its step answers, the same seed the same rows (D23)"
          <| fun _ ->
              for name, step in seededSteps do
                  let s, first = seededStream name step
                  let _, second = seededStream name step
                  let tags = opsOf s |> List.map SessionOps.tag

                  for tag in [ "admitted"; "lowered"; "ran"; "finished" ] do
                      Expect.contains tags tag (sprintf "%s: %s" name tag)

                  Expect.isFalse (List.contains "refused" tags || List.contains "failed" tags) name
                  Expect.isGreaterThan (Table.rowCount first) 0 (name + ": the run answers rows")
                  Expect.equal second first (name + ": the same seed, the same rows")

          testCase
              "a seeded request reading a column only in aggregate is recorded as received, then refused by the grant's code (D23)"
          <| fun _ ->
              for kind, step in refusedSteps do
                  match opsOf (refusedStepStream kind step) with
                  | [ SessionOp.Opened _; SessionOp.Received("q1", "orders", [ received; _ ], _, [], _); refusal ] ->
                      Expect.equal received step (sprintf "the %s step as received" kind)

                      Expect.equal
                          refusal
                          (SessionOp.Refused("q1", "aggregator", "DB-GRANT-AGGREGATE-ONLY"))
                          "refused, nothing lowered"
                  | other -> failtestf "%s: %A" kind other

          testCase
              "a request carrying a downsampling step is recorded as received, then refused by name, and the record reads back (D50)"
          <| fun _ ->
              for kind, step in PipelineTests.stepsNotAdmitted "order_id" "amount" None do
                  let now = clock ()

                  let s0 =
                      Session.start
                          actor
                          model
                          ReferenceDialect.dialect
                          "1.0"
                          ("session-" + kind)
                          "a-secret-the-host-keeps"
                          (now ())
                      |> ok "start"

                  let s1, verdict =
                      s0
                      |> Session.request "q1" analyst "orders" [ step; Limit(Slot.Lit 100, Slot.Lit 0) ] (now ())
                      |> ok "request"

                  match verdict with
                  | Error(PolicyRefusal.Pipeline(PipelineRefusal.StepNotAdmitted(1, k))) ->
                      Expect.equal k kind "the step, by name"
                  | other -> failtestf "%s: %A" kind other

                  match opsOf s1 with
                  | [ SessionOp.Opened _; SessionOp.Received("q1", "orders", [ received; _ ], _, [], _); refusal ] ->
                      Expect.equal received step (sprintf "the %s step as received" kind)

                      Expect.equal
                          refusal
                          (SessionOp.Refused("q1", analyst.Principal, "DB-PIPELINE"))
                          "refused, nothing lowered"
                  | other -> failtestf "%s: %A" kind other

                  let wire = Export.wire s1.Records
                  let records, _ = SessionWire.read (Some s1.Head) wire |> ok "the record reads back"
                  Expect.equal (records |> List.map _.Op) (opsOf s1) (kind + ": the same acts, over the wire")

                  // a step under a tag no build knows is a typed refusal of the reading, never an exception
                  let unknown = wire.Replace(sprintf "\"%s\"" kind, "\"noSuchStep\"")
                  Expect.notEqual unknown wire (kind + ": the probe changed the record")
                  Expect.isError (SessionWire.read None unknown) (kind + ": an unknown step does not read")

          testCase "Core's stream, reducer and capture-replay laws hold at the session witness"
          <| fun _ ->
              let laws = StreamLaws.laws seed iterations
              printfn "census (session): %d laws, %d held" laws.Length (laws |> List.filter _.Passed |> List.length)

              for l in laws do
                  printfn "  [%s] %s" (if l.Passed then "held" else "FAILED") l.Law

              Expect.isGreaterThanOrEqual laws.Length 9 "every family ran"

              for l in laws do
                  Expect.isTrue l.Passed (sprintf "%s: %A" l.Law l.Counterexample)

          testCase
              "the stream laws are not vacuous: a reducer that admits everything breaks replay determinism or the chain"
          <| fun _ ->
              // falsifier: a witness whose encoding drops the request id cannot tell two tampered ops
              // apart, so the tamper law goes red
              let lossy =
                  { SessionWire.streamWitness with
                      Encode = fun op -> SessionOps.tag op }

              let laws =
                  Conformance.streamLaws lossy StreamLaws.streamGen SessionWire.hashFn seed 100

              Expect.isTrue (laws |> List.exists (fun l -> not l.Passed)) "a lossy encoding is caught"

          testCase "the statement hash: two hosts given the same five inputs produce one hash, and each input moves it"
          <| fun _ ->
              let hashOf (s: Session) (request: string) =
                  (Session.account s.State request |> Option.get).Statement
                  |> Option.get
                  |> _.Hash

              // two hosts, two sessions, the same model, dialect, versions and pipeline
              let a = drive model (engine model (ref 0))
              let b = drive model (engine model (ref 0))
              Expect.equal (hashOf a "q1") (hashOf b "q1") "one statement, one hash"

              // a different literal is a different VALUE, not a different statement
              let now = clock ()

              let other =
                  Session.start
                      actor
                      model
                      ReferenceDialect.dialect
                      "1.0"
                      "session-2"
                      "a-secret-the-host-keeps"
                      (now ())
                  |> ok "start"
                  |> Session.request "q1" analyst "orders" (publicPipeline 30) (now ())
                  |> ok "request"
                  |> fst
                  |> Session.lower "q1" Bindings.none (now ())
                  |> ok "lower"
                  |> fst
                  |> Session.run
                      "q1"
                      (engine model (ref 0))
                      now
                      (fun n -> Error(EvalError.UnresolvedSource n))
                      Bindings.none
                  |> ok "run"
                  |> fst

              Expect.equal (hashOf other "q1") (hashOf a "q1") "the values are not in the hash"

              let identity: StatementIdentity =
                  { Text = "SELECT \"A\" FROM \"T\" WHERE \"A\" > @p0"
                    Parameters = [ "@p0", IntType ]
                    ModelHash = SessionHash.model model
                    Dialect = "reference"
                    DialectVersion = "1.0"
                    ProviderVersion = SessionHash.providerVersion }

              let h = SessionHash.statement identity
              Expect.equal (SessionHash.statement { identity with Text = identity.Text }) h "pure"

              let moved =
                  [ { identity with
                        Text = identity.Text + " " }
                    { identity with
                        Parameters = [ "@p1", IntType ] }
                    { identity with
                        Parameters = [ "@p0", DecimalType ] }
                    { identity with
                        ModelHash = SessionHash.model (modelWith [] "personal") }
                    { identity with Dialect = "sqlserver" }
                    { identity with DialectVersion = "1.1" }
                    { identity with
                        ProviderVersion = "9.9.9" } ]

              for m in moved do
                  Expect.notEqual (SessionHash.statement m) h (sprintf "%A moves the hash" m)

              Expect.stringStarts h "sha256:" "a typed digest"
              Expect.equal h.Length (7 + 64) "64 hex digits"

          testCase "the recording rule: values only under a recordable classification, and a refusal to record is an op"
          <| fun _ ->
              let s = drive model (engine model (ref 0))
              let ops = opsOf s

              let has (f: SessionOp -> bool) = ops |> List.exists f

              // the public request records its values, its rows and plain digests, and has a capture key
              Expect.isTrue
                  (has (fun o ->
                      match o with
                      | SessionOp.ValuesRecorded("q1", _ :: _) -> true
                      | _ -> false))
                  "q1's values are recorded"

              Expect.isTrue
                  (has (fun o ->
                      match o with
                      | SessionOp.RowsRecorded("q1", _) -> true
                      | _ -> false))
                  "q1's rows are recorded"

              Expect.isTrue
                  (has (fun o ->
                      match o with
                      | SessionOp.Returned("q1", _, ResultDigest.Plain _, _) -> true
                      | _ -> false))
                  "q1's digest is plain"

              let q1 = (Session.account s.State "q1").Value
              Expect.isSome q1.Statement.Value.CaptureKey "q1 is captured"

              // the personal request withholds both, by ops naming the classification, and commits its digests
              Expect.isTrue
                  (has (fun o -> o = SessionOp.Withheld("q2", WithheldPart.Parameters, [ "personal" ])))
                  "q2's values withheld"

              Expect.isTrue
                  (has (fun o -> o = SessionOp.Withheld("q2", WithheldPart.Rows, [ "personal" ])))
                  "q2's rows withheld"

              Expect.isFalse
                  (has (fun o ->
                      match o with
                      | SessionOp.ValuesRecorded("q2", _)
                      | SessionOp.RowsRecorded("q2", _) -> true
                      | _ -> false))
                  "nothing of q2 recorded"

              Expect.isTrue
                  (has (fun o ->
                      match o with
                      | SessionOp.Finished("q2", _, ResultDigest.Committed _, _) -> true
                      | _ -> false))
                  "q2's digest is committed"

              let q2 = (Session.account s.State "q2").Value
              Expect.isNone q2.Statement.Value.CaptureKey "no key over withheld values"
              Expect.isTrue (snd q2.Pipeline > 0) "q2's pipeline is recorded with its literal withheld"

              // the default is not recorded: a model marking nothing recordable records no value at all
              let none =
                  drive (modelWith [] "personal") (engine (modelWith [] "personal") (ref 0))

              Expect.isFalse
                  (opsOf none
                   |> List.exists (fun o ->
                       match o with
                       | SessionOp.ValuesRecorded _
                       | SessionOp.RowsRecorded _ -> true
                       | _ -> false))
                  "nothing is recorded by default"

          testCase "the reducer refuses a stream that records a value its own admission says is unrecordable"
          <| fun _ ->
              let s = drive model (engine model (ref 0))
              let state = s.State

              // q2 ran with its values withheld; a forged record of them does not fold, nor does a
              // plain digest of its result, nor a withholding for the public request
              let forged =
                  { state with
                      Requests =
                          state.Requests
                          |> Map.add
                              "q2"
                              { state.Requests.["q2"] with
                                  Values = None
                                  Returned = None
                                  Rows = None
                                  Outcome = None } }

              match SessionOps.apply (SessionOp.ValuesRecorded("q2", [ "@p0", Str needle ])) forged with
              | Error(SessionRejection.NotRecordable(_, [ "personal" ])) -> ()
              | other -> failtestf "expected NotRecordable, got %A" other

              let ran =
                  { forged with
                      Requests =
                          forged.Requests
                          |> Map.add
                              "q2"
                              { forged.Requests.["q2"] with
                                  Values = Some(Recorded.Withheld [ "personal" ]) } }

              match SessionOps.apply (SessionOp.Returned("q2", 1, ResultDigest.Plain "sha256:x", "t")) ran with
              | Error(SessionRejection.DigestForm _) -> ()
              | other -> failtestf "expected DigestForm, got %A" other

              let reopenedQ1 =
                  { state with
                      Requests =
                          state.Requests
                          |> Map.add
                              "q1"
                              { state.Requests.["q1"] with
                                  Rows = None
                                  Outcome = None } }

              match SessionOps.apply (SessionOp.Withheld("q1", WithheldPart.Rows, [ "public" ])) reopenedQ1 with
              | Error(SessionRejection.WithheldMismatch _) -> ()
              | other -> failtestf "expected WithheldMismatch, got %A" other

          testCase "no classified value appears in any emitted wire: the test reads the wire, not the code"
          <| fun _ ->
              let s = drive model (engine model (ref 0))
              let wire = Export.wire s.Records

              let statement =
                  Export.statement s.State s.Records |> ok "statement" |> Encoding.UTF8.GetString

              let envelope =
                  Export.sign [ hmac "k" ] s.State s.Records |> ok "sign" |> Export.envelope

              let decoded =
                  let j = Json.parse envelope |> ok "envelope json"

                  match j with
                  | JObj fs ->
                      match fs |> List.find (fun (k, _) -> k = "payload") |> snd with
                      | JStr b64 -> Encoding.UTF8.GetString(Convert.FromBase64String b64)
                      | _ -> failtest "payload"
                  | _ -> failtest "envelope"

              for text in [ wire; statement; envelope; decoded ] do
                  for secret in [ secretEmail; needle; secretChange ] do
                      Expect.isFalse (text.Contains secret) (sprintf "'%s' is not in the emitted wire" secret)

              // the probe is live: the public values ARE in the wire, so the absence above is the rule
              Expect.stringContains wire "\"v\":40" "a public row is recorded"
              Expect.stringContains wire "2026-10-04T08:00:00Z" "a public change value is recorded"

              // and the probe fails when the rule is lifted: marking `personal` recordable puts them there
              let all = modelWith [ "public"; "personal" ] "personal"
              let lifted = Export.wire (drive all (engine all (ref 0))).Records
              Expect.stringContains lifted needle "the literal, once recordable, is recorded"
              Expect.stringContains lifted secretChange "the change value, once recordable, is recorded"

          testCase
              "a capture key per statement: a captured session replays byte-identically and never reaches the database"
          <| fun _ ->
              let calls = ref 0
              let recorded = drive model (engine model calls)
              Expect.equal calls.Value 2 "the engine ran both statements"

              let replayCalls = ref 0
              let replayer = Session.replayExecutor recorded.State

              let counted: Execute =
                  fun st ->
                      replayCalls.Value <- replayCalls.Value + 1
                      replayer st

              let replayed = drive model counted

              // q1 replays from its capture, byte for byte; q2's rows were withheld, so it has none and
              // its replay is refused by name rather than sent to a database
              let q1Ops (s: Session) =
                  opsOf s
                  |> List.filter (fun o ->
                      match o with
                      | SessionOp.Ran("q1", _, _)
                      | SessionOp.Returned("q1", _, _, _)
                      | SessionOp.RowsRecorded("q1", _)
                      | SessionOp.Finished("q1", _, _, _) -> true
                      | _ -> false)
                  |> List.map SessionWire.encodeOp

              Expect.equal (q1Ops replayed) (q1Ops recorded) "the captured result replays byte-identically"
              Expect.equal calls.Value 2 "the replay never reached the engine"

              Expect.isTrue
                  (opsOf replayed
                   |> List.exists (fun o ->
                       match o with
                       | SessionOp.Failed("q2", "DB-SESSION-EXECUTE-FAILED", _) -> true
                       | _ -> false))
                  "an uncaptured statement is refused, not executed"

              // a fully recordable session replays whole: the same bytes end to end
              let all = modelWith [ "public"; "personal" ] "personal"
              let first = drive all (engine all (ref 0))
              let again = drive all (Session.replayExecutor first.State)
              Expect.equal (Export.wire again.Records) (Export.wire first.Records) "the whole record, byte for byte"

          testCase "a replay of a captured session evaluates every local suffix again and reaches the recorded results"
          <| fun _ ->
              let all = modelWith [ "public"; "personal" ] "personal"
              let s = drive all (engine all (ref 0))
              let _, state = SessionWire.read (Some s.Head) (Export.wire s.Records) |> ok "read"

              // q1 has a local suffix (the pattern filter the dialect refuses); the replay runs it again
              let q1 = state.Requests.["q1"]
              Expect.isNonEmpty q1.Split.Value.Suffix "q1 has a local suffix"

              for request in [ "q1"; "q2" ] do
                  match Session.replay state request with
                  | ReplayVerdict.Reached _ -> ()
                  | other -> failtestf "%s: %A" request other

              // falsifier: a record whose final digest is not the suffix's result is caught
              let tampered =
                  { state with
                      Requests =
                          state.Requests
                          |> Map.add
                              "q1"
                              { q1 with
                                  Outcome =
                                      Some(Outcome.Finished(9, ResultDigest.Plain(SessionHash.digest "other"), "t")) } }

              match Session.replay tampered "q1" with
              | ReplayVerdict.Diverged _ -> ()
              | other -> failtestf "expected Diverged, got %A" other

              // a withheld result has nothing to replay, and says so
              let partial = drive model (engine model (ref 0))

              match Session.replay partial.State "q2" with
              | ReplayVerdict.NotCaptured reason -> Expect.stringContains reason "withheld" "named"
              | other -> failtestf "expected NotCaptured, got %A" other

          testCase
              "a reader answers for any result, without a database: pipeline, rules, statement, schema fingerprint, rows and when"
          <| fun _ ->
              let s = drive model (engine model (ref 0))
              let _, state = SessionWire.read (Some s.Head) (Export.wire s.Records) |> ok "read"
              let a = Session.account state "q1" |> Option.get

              Expect.equal (fst a.Pipeline) (publicPipeline 10) "the pipeline, verbatim: q1 is recordable"

              match a.Verdict with
              | Some(Verdict.Admitted("analyst", reads, rules, _, 0, [])) ->
                  Expect.equal reads [ "public" ] "what it read"

                  Expect.isTrue
                      (rules
                       |> List.exists (fun r ->
                           match r with
                           | PolicyRule.CostAdmitted _ -> true
                           | _ -> false))
                      "the rules applied"
              | other -> failtestf "verdict %A" other

              Expect.isSome a.Statement "the statement"
              Expect.isTrue (a.Schemas.ContainsKey "shop") "the schema reported before it"

              Expect.isFalse
                  (a.Schemas.["shop"].Drift.Value
                   |> List.exists (fun d ->
                       match d with
                       | TableDrift.InStep _ -> false
                       | _ -> true))
                  "the reported schema is in step with the model"

              Expect.equal (List.length a.Guards) 1 "the fingerprint that guarded it"
              Expect.equal (fst a.Returned.Value) 3 "three orders over 10 returned"

              match a.Outcome with
              | Some(Outcome.Finished(2, ResultDigest.Plain _, at)) -> Expect.stringStarts at "2026-10-11T10:00:" "when"
              | other -> failtestf "outcome %A" other

              Expect.equal a.Received "2026-10-11T10:00:03Z" "when it arrived"

              // a refused request is answered too
              match (Session.account state "q3").Value.Verdict with
              | Some(Verdict.Refused("nobody", code)) -> Expect.equal code "DB-GRANT-NONE" "refused by code"
              | other -> failtestf "q3 %A" other

          testCase
              "2008.t3: each statement is recorded beside the fingerprint that guarded it, and the verdict is Fingerprint.compare's"
          <| fun _ ->
              // the change column of customers public, so every reading is recorded whole
              let open' = modelWith [ "public" ] "public"
              let s = drive open' (engine open' (ref 0))
              let q1 = (Session.account s.State "q1").Value
              let q2 = (Session.account s.State "q2").Value
              let m = Fingerprint.ofSource "s:shop" open' |> Option.get
              let expected = readingOf open' held.["orders"] held.["customers"]

              match q1.Guards, q2.Guards with
              | [ g1 ], [ g2 ] ->
                  Expect.equal g1.Source "s:shop" "the source id"
                  Expect.equal g1.Method m "the method, Fingerprint.ofSource's"
                  Expect.equal g1.Kind (Fingerprint.disclose m).Kind "the kind, Fingerprint.disclose's"
                  Expect.equal g1.Reading expected "the reading, from Probe.forSource and Probe.readTables"
                  Expect.isNone g1.Verdict "the first reading has no previous to compare with"

                  Expect.equal
                      g2.Verdict
                      (Some(Fingerprint.compare m g1.Reading g2.Reading))
                      "Fingerprint.compare's verdict"
              | other -> failtestf "guards %A" other

              // the guard sits in the stream before the statement it guarded
              let ops = opsOf s |> List.map SessionOps.tag
              let guardAt = ops |> List.findIndex ((=) "fingerprinted")
              let ranAt = ops |> List.findIndex ((=) "ran")
              Expect.isLessThan guardAt ranAt "read before the statement"

              // a forged verdict does not fold
              let forged =
                  SessionOp.Fingerprinted(
                      "q3x",
                      "s:shop",
                      m,
                      FingerprintKind.Heuristic,
                      expected,
                      [],
                      Some(FingerprintVerdict.Changed [ "forged" ]),
                      "t"
                  )

              let withQ3x =
                  SessionOps.applyAll
                      [ SessionOp.Received("q3x", "orders", [], 0, [], "t")
                        SessionOp.Admitted("q3x", "p", [ "public" ], [], [], 0, [])
                        SessionOp.Lowered("q3x", 0, [], 0, None) ]
                      s.State
                  |> ok "q3x"

              match SessionOps.apply forged withQ3x with
              | Error(SessionRejection.VerdictMismatch _) -> ()
              | other -> failtestf "expected VerdictMismatch, got %A" other

              // with the change column classified, the change value is withheld and named, and the
              // verdict the host computed over the true readings is still recorded
              let s' = drive model (engine model (ref 0))
              let g = (Session.account s'.State "q2").Value.Guards |> List.exactlyOne
              Expect.equal g.Withheld [ "dbo.customers" ] "the withheld table is named"

              match g.Reading with
              | FingerprintReading.Tables rows ->
                  Expect.equal (rows |> List.find (fun r -> r.Table = "dbo.customers")).MaxChange Null "withheld"
              | other -> failtestf "%A" other

              Expect.equal
                  g.Verdict
                  (Some(FingerprintVerdict.NoChangeSeen (Fingerprint.disclose m).Misses))
                  "the true verdict"

          testCase "the reader refuses a torn tail, a broken chain and a rewound head, by Core's classes"
          <| fun _ ->
              let s = drive model (engine model (ref 0))
              let wire = Export.wire s.Records

              // intact, with and without the head held from elsewhere
              SessionWire.read None wire |> ok "intact" |> ignore
              SessionWire.read (Some s.Head) wire |> ok "intact at its head" |> ignore

              // a write cut off mid-record
              match SessionWire.read None (wire.Substring(0, wire.Length - 20)) with
              | Error(SessionReadFault.TornTail f) -> Expect.equal f.Line (List.length s.Records) "the last line"
              | other -> failtestf "expected TornTail, got %A" other

              // a whole record dropped: the prefix verifies, and only the held head catches it
              let lines = wire.Split('\n')
              let shorter = String.Join("\n", lines |> Array.take (lines.Length - 1))
              SessionWire.read None shorter |> ok "a prefix verifies on its own" |> ignore

              match SessionWire.read (Some s.Head) shorter with
              | Error(SessionReadFault.Rewound(expected, _)) -> Expect.equal expected s.Head "names the held head"
              | other -> failtestf "expected Rewound, got %A" other

              // a record altered in place
              let altered = wire.Replace("\"principal\":\"analyst\"", "\"principal\":\"admin\"")
              Expect.notEqual altered wire "the probe altered something"

              match SessionWire.read None altered with
              | Error(SessionReadFault.Broken b) -> Expect.equal b.Reason ChainBreakReason.HashMismatch "Core's reason"
              | other -> failtestf "expected Broken, got %A" other

          testCase "export: canonical wire, and the in-toto statement a witness signs, with the signer passed in"
          <| fun _ ->
              let s = drive model (engine model (ref 0))
              let payload = Export.statement s.State s.Records |> ok "statement"
              let text = Encoding.UTF8.GetString payload
              Expect.stringContains text ("\"sha256\":\"" + s.Head + "\"") "the subject is the session's head"
              Expect.stringContains text Export.PredicateType "the predicate type"
              Expect.stringContains text "\"_type\":\"https://in-toto.io/Statement/v1\"" "an in-toto statement"
              Expect.equal s.Head.Length 64 "a SHA-256 head"

              let signed = Export.sign [ hmac "k1"; hmac "k2" ] s.State s.Records |> ok "sign"
              let pae = Export.pae Export.PayloadType payload
              Expect.equal signed.Payload payload "the payload is the statement"

              Expect.equal
                  (signed.Signatures |> List.map snd)
                  [ (hmac "k1").Sign pae; (hmac "k2").Sign pae ]
                  "each signer signed DSSE's encoding of the statement"

              Expect.stringStarts
                  (Encoding.UTF8.GetString pae)
                  (sprintf "DSSEv1 %d application/vnd.in-toto+json %d " Export.PayloadType.Length payload.Length)
                  "DSSE's pre-authentication encoding"

              Expect.isError (Export.statement SessionOps.empty []) "an empty session has no head"

          testCase "every op round-trips through the codec and re-encodes to the same bytes"
          <| fun _ ->
              let s = drive model (engine model (ref 0))
              let all = modelWith [ "public"; "personal" ] "personal"
              let s' = drive all (engine all (ref 0))
              let ops = opsOf s @ opsOf s'
              let tags = ops |> List.map SessionOps.tag |> List.distinct |> List.sort

              Expect.containsAll
                  tags
                  (SessionOps.tags |> List.filter ((<>) "failed"))
                  "every op kind but failure is exercised"

              for op in ops @ [ SessionOp.Failed("q", "DB-SESSION-EXECUTE-FAILED", "t") ] do
                  let text = SessionWire.encodeOp op

                  match SessionWire.decodeOp text with
                  | Ok back ->
                      Expect.equal back op "the same op"
                      Expect.equal (SessionWire.encodeOp back) text "the same bytes"
                  | Error e -> failtestf "%s: %s" text (ModelWire.describe e)

          testCase "the model's recordable set: written only when it names something, and held to the declared set"
          <| fun _ ->
              let spec r =
                  NodeKind.Model
                      { Name = "m"
                        Classifications = [ "public" ]
                        Recordable = r }

              let none = ModelWire.encodeOp (ModelOp.Amend("m", spec []))
              Expect.isFalse (none.Contains "recordable") "an empty set is omitted"
              let some = ModelWire.encodeOp (ModelOp.Amend("m", spec [ "public" ]))
              Expect.stringContains some "\"recordable\":[\"public\"]" "a set is written"
              Expect.equal (ModelWire.decodeOp some) (Ok(ModelOp.Amend("m", spec [ "public" ]))) "and read"

              match ModelWire.decodeOp (some.Replace("[\"public\"]", "[]")) with
              | Error e -> Expect.equal (ModelWire.code e) "DB-WIRE-WRONG-SHAPE" "an empty array is a second spelling"
              | Ok _ -> failtest "an explicit empty set is refused"

              let undeclared =
                  modelWith [ "public"; "secret" ] "personal"
                  |> ModelRules.check
                  |> List.map _.Code

              Expect.contains
                  undeclared
                  ModelRules.RecordableUndeclared
                  "a recordable classification the model does not declare"

              Expect.isEmpty (ModelRules.check model |> List.map _.Code) "the worked model is clean"

          testCase "the record writes each result column's field, and a replayed result is unit-checked like a live one"
          <| fun _ ->
              let s = measured ()
              let _, state = SessionWire.read (Some s.Head) (Export.wire s.Records) |> ok "read"
              let q1 = state.Requests.["q1"]
              let st, _ = q1.Statement.Value

              Expect.equal
                  (st.Columns |> List.map (fun f -> f.Name, f.Unit))
                  [ "order_id", None
                    "customer_id", None
                    "amount", Some(unitOf "kg")
                    "channel", None
                    "updated_at", None ]
                  "the amount states kilograms, read back off the wire"

              match Session.replay state "q1" with
              | ReplayVerdict.Reached _ -> ()
              | other -> failtestf "q1: %A" other

              // A suffix comparing the kilograms with pounds. Admission refuses such a pipeline before it
              // is lowered, so it is placed here by hand: the live local step refuses it over the
              // statement's result, and the replay refuses it over the recorded one.
              let mixed =
                  [ Filter(Binary(Gt, Col "amount", Convert(Lit(Float 1.0), unitOf "[lb_av]"))) ]

              let rows =
                  match q1.Rows with
                  | Some(Recorded.Recorded rows) -> rows
                  | other -> failtestf "q1's rows were not recorded: %A" other

              let live =
                  match
                      FoldSplit.lowerUnchecked
                          measuredModel
                          ReferenceDialect.dialect
                          []
                          (Ref "orders")
                          (publicPipeline 10)
                          Bindings.none
                          None
                  with
                  | Ok l -> { l with Suffix = mixed }
                  | Error r -> failtestf "refused whole: %s" (Refusal.describe r)

              match FoldSplit.answer live (fun n -> Error(UnresolvedSource n)) Bindings.none rows with
              | Error(Unanswered.Evaluation(UnitMismatch _)) -> ()
              | other -> failtestf "the live step admitted kilograms against pounds: %A" other

              let tampered =
                  { state with
                      Requests =
                          state.Requests
                          |> Map.add
                              "q1"
                              { q1 with
                                  Split = Some { q1.Split.Value with Suffix = mixed } } }

              match Session.replay tampered "q1" with
              | ReplayVerdict.Unevaluable code -> Expect.equal code "DB-SESSION-EVAL-UNITMISMATCH" "the unit check"
              | other -> failtestf "the replay admitted kilograms against pounds: %A" other

          testCase "a record written before result columns carried fields still reads, and replays stating no unit"
          <| fun _ ->
              let text =
                  IO.File.ReadAllText(
                      IO.Path.Combine(CorpusTests.fixturesDir (), "session", "legacy", "before-units.jsonl")
                  )

              let records, state =
                  match SessionWire.read None text with
                  | Ok r -> r
                  | Error e -> failtestf "the earlier record did not read: %s" (SessionWire.describeFault e)

              Expect.equal (SessionWire.write records) text "it re-writes to its own bytes"

              let columns =
                  state.Requests
                  |> Map.toList
                  |> List.choose (fun (_, r) -> r.Statement)
                  |> List.collect (fun (st, _) -> st.Columns)

              Expect.isNonEmpty columns "it records statement columns"
              Expect.isTrue (columns |> List.forall (fun f -> f.Unit.IsNone)) "none states a unit"

              match Session.replay state "q1" with
              | ReplayVerdict.Reached _ -> ()
              | other -> failtestf "q1: %A" other

          testCase
              "a request joining a grouped operand is admitted, lowers to one statement, runs, and its account names the operand, its table and the rules inside it"
          <| fun _ ->
              let m = operandModelWith [ "public" ]
              let s, final = operandSession m analyst operandPipeline

              match final with
              | Ok t ->
                  Expect.equal (Table.rowCount t) 2 "one row per customer"

                  let reference =
                      DataFrame.evalPipelineWithInEnvAsWritten
                          (Operand.resolver Map.empty [ spend ] resolveHeld)
                          Map.empty
                          operandPipeline
                          held.["customers"]
                      |> ok "the reference"

                  Expect.equal
                      (SessionHash.tableText t)
                      (SessionHash.tableText reference)
                      "the run equals the reference"
              | Error e -> failtestf "run: %A" e

              let _, state = SessionWire.read (Some s.Head) (Export.wire s.Records) |> ok "read"
              let a = Session.account state "q1" |> Option.get

              Expect.equal
                  a.Operands
                  [ { Name = "spend"
                      Table = "orders"
                      Pipeline = spend.Pipeline
                      Redacted = 0 } ]
                  "the operand as written, verbatim: the request reads only public columns"

              match a.Verdict with
              | Some(Verdict.Admitted("analyst", reads, rules, _, 0, [ o ])) ->
                  Expect.equal reads [ "public" ] "what it read, its operand's included"

                  Expect.equal
                      (o.Name, o.Table)
                      ("spend", "orders")
                      "the operand as rewritten names itself and its table"

                  Expect.equal o.Pipeline spend.Pipeline "no rule rewrote it: orders carry no row policy"

                  let granted =
                      rules
                      |> List.collect (fun r ->
                          match r with
                          | PolicyRule.ColumnsGranted cs -> cs |> List.map (fun (c, _) -> c.Table, c.Column)
                          | _ -> [])

                  Expect.contains granted ("orders", "amount") "the grant read inside the operand is a rule applied"
              | other -> failtestf "verdict %A" other

              match a.Statement with
              | Some st -> Expect.stringContains st.Text "MAX" "the operand lowered inside the one statement"
              | None -> failtest "no statement"

              match state.Requests.["q1"].Split with
              | Some split -> Expect.isEmpty split.Suffix "nothing runs locally"
              | None -> failtest "no split"

              match Session.replay state "q1" with
              | ReplayVerdict.Reached _ -> ()
              | other -> failtestf "a lowered operand join replays from its captured rows: %A" other

          testCase
              "the same request by a subject not granted the operand's rows is refused, with the operand recorded withheld"
          <| fun _ ->
              let s = operandStream ()
              let _, state = SessionWire.read (Some s.Head) (Export.wire s.Records) |> ok "read"
              let a = Session.account state "q2" |> Option.get

              match a.Verdict with
              | Some(Verdict.Refused("aggregator", _)) -> ()
              | other -> failtestf "verdict %A" other

              match a.Operands with
              | [ o ] ->
                  Expect.equal (o.Name, o.Table) ("spend", "orders") "named, with its table"
                  Expect.equal o.Redacted 1 "its one literal withheld"
                  Expect.isFalse (sprintf "%A" o.Pipeline |> fun t -> t.Contains "Int 1") "the literal is gone"
              | other -> failtestf "operands %A" other

          testCase
              "an unrecordable request withholds its operands' literals, as written and as rewritten, and its reads include theirs"
          <| fun _ ->
              let m = operandModelWith [ "public" ]
              // email is personal: the request reads it, so nothing it carries is recordable
              let pipeline =
                  [ Join(Ref "spend", [ "customer_id", "customer_id" ], Left)
                    Sort [ Slot.Lit "customer_id", Asc ]
                    Limit(Slot.Lit 100, Slot.Lit 0) ]

              let s, _ = operandSession m analyst pipeline
              let a = Session.account s.State "q1" |> Option.get

              Expect.equal (a.Operands |> List.map _.Redacted) [ 1 ] "as written"

              match a.Verdict with
              | Some(Verdict.Admitted(_, reads, _, _, _, [ o ])) ->
                  Expect.equal reads [ "personal"; "public" ] "both classifications"
                  Expect.equal o.Redacted 1 "as rewritten"
              | other -> failtestf "verdict %A" other

              let wire = Export.wire s.Records
              Expect.isFalse (wire.Contains secretEmail) "no classified value in the wire"

          testCase
              "where the split leaves an operand join in the local suffix, the run resolves the operand and the replay names it"
          <| fun _ ->
              let m = operandModelWith [ "public"; "personal" ]

              // a pattern match the reference dialect does not lower places the boundary before the join
              let pipeline =
                  [ Filter(Binary(StartsWith, Col "email", Lit(Str "a")))
                    Join(Ref "spend", [ "customer_id", "customer_id" ], Left)
                    Sort [ Slot.Lit "customer_id", Asc ]
                    Limit(Slot.Lit 100, Slot.Lit 0) ]

              let s, final = operandSession m analyst pipeline

              let reference =
                  DataFrame.evalPipelineWithInEnvAsWritten
                      (Operand.resolver Map.empty [ spend ] resolveHeld)
                      Map.empty
                      pipeline
                      held.["customers"]
                  |> ok "the reference"

              match final with
              | Ok t ->
                  Expect.equal
                      (SessionHash.tableText t)
                      (SessionHash.tableText reference)
                      "the run equals the reference"
              | Error e -> failtestf "run: %A" e

              match s.State.Requests.["q1"].Split with
              | Some split ->
                  Expect.isTrue
                      (split.Suffix
                       |> List.exists (fun t ->
                           match t with
                           | Join(Ref "spend", _, _) -> true
                           | _ -> false))
                      "the join runs locally"
              | None -> failtest "no split"

              match Session.replay s.State "q1" with
              | ReplayVerdict.NotCaptured reason ->
                  Expect.stringContains reason "'spend'" "the reason names the operand"
              | other -> failtestf "expected NotCaptured, got %A" other

          testCase "the reducer refuses operands that are not exactly those the pipeline's joins name"
          <| fun _ ->
              let header = (drive model (engine model (ref 0))).State.Header.Value

              let o: OperandRecord =
                  { Name = "spend"
                    Table = "orders"
                    Pipeline = []
                    Redacted = 0 }

              let joins = [ Join(Ref "spend", [ "customer_id", "customer_id" ], Left) ]

              let received =
                  SessionOps.applyAll
                      [ SessionOp.Opened header
                        SessionOp.Received("q", "customers", joins, 0, [ o ], "t") ]
                      SessionOps.empty
                  |> ok "received"

              for recorded in
                  [ []
                    [ o; o ]
                    [ { o with Table = "customers" } ]
                    [ { o with Name = "other" } ] ] do
                  match
                      SessionOps.apply (SessionOp.Admitted("q", "p", [ "public" ], [], joins, 0, recorded)) received
                  with
                  | Error(SessionRejection.OperandMismatch _ as r) ->
                      Expect.equal (SessionOps.code r) "DB-SESSION-OPERAND-MISMATCH" "its code"
                  | other -> failtestf "%A: expected OperandMismatch, got %A" recorded other

              match
                  SessionOps.applyAll
                      [ SessionOp.Opened header
                        SessionOp.Received("q", "customers", [], 0, [ o ], "t") ]
                      SessionOps.empty
              with
              | Error(_, SessionRejection.OperandMismatch _) -> ()
              | other -> failtestf "an operand no join names: %A" other

              Expect.isOk
                  (SessionOps.apply (SessionOp.Admitted("q", "p", [ "public" ], [], joins, 0, [ o ])) received)
                  "the honest record folds"

          testCase "a request with no operand records exactly what 0.2.0 recorded: no operands member is written"
          <| fun _ ->
              let s = drive model (engine model (ref 0))

              for op in opsOf s do
                  Expect.isFalse ((SessionWire.encodeOp op).Contains "operands") (SessionOps.tag op)

              // the frozen 0.2.0-era streams still read, fold and re-write to their own bytes
              let path =
                  IO.Path.Combine(CorpusTests.fixturesDir (), "session", "streams", "worked.jsonl")

              let text = IO.File.ReadAllText path
              let records, state = SessionWire.read None text |> ok "read"
              Expect.equal (SessionWire.write records) text "the same bytes"

              Expect.isTrue
                  (state.Requests |> Map.forall (fun _ r -> List.isEmpty r.Operands))
                  "an absent member is no operand"

              // an empty operands member is refused: none is written by omission
              let received =
                  """{"$type":"received","at":"t","operands":[],"pipeline":[],"redacted":0,"request":"q","table":"t"}"""

              Expect.isError (SessionWire.decodeOp received) "an empty operands array"

          testCase "a stream with an operand request round-trips byte for byte, and its export is signed over its head"
          <| fun _ ->
              let s = operandStream ()
              let wire = Export.wire s.Records
              let records, state = SessionWire.read (Some s.Head) wire |> ok "read"
              Expect.equal (SessionWire.write records) wire "the same bytes"
              Expect.equal state s.State "the same state"

              for op in opsOf s do
                  let text = SessionWire.encodeOp op
                  Expect.equal (SessionWire.decodeOp text |> ok text) op "the same op"

              let payload = Export.statement state records |> ok "statement"
              Expect.stringContains (Encoding.UTF8.GetString payload) ("\"sha256\":\"" + s.Head + "\"") "the head"

          testCase
              "a keyed subject's request is recorded admitted at the keyed level and round-trips; the key returned is refused by name"
          <| fun _ ->
              let s = keyedStream ()
              let wire = Export.wire s.Records
              let records, state = SessionWire.read (Some s.Head) wire |> ok "read"
              Expect.equal (SessionWire.write records) wire "the same bytes"
              Expect.equal state s.State "the same state"

              for op in opsOf s do
                  let text = SessionWire.encodeOp op
                  Expect.equal (SessionWire.decodeOp text |> ok text) op "the same op"

              match (Session.account state "q1" |> Option.get).Verdict with
              | Some(Verdict.Admitted(_, _, rules, _, _, _)) ->
                  let granted =
                      rules
                      |> List.collect (fun r ->
                          match r with
                          | PolicyRule.ColumnsGranted cs -> cs
                          | _ -> [])

                  Expect.contains
                      granted
                      ({ Table = "customers"
                         Column = "customer_id"
                         Classification = "personal" },
                       GrantLevel.Keyed)
                      "the key is admitted at the keyed level"
              | other -> failtestf "q1: %A" other

              match (Session.account state "q2" |> Option.get).Verdict with
              | Some(Verdict.Refused("keyholder", code)) -> Expect.equal code "DB-GRANT-KEY-IN-RESULT" "by name"
              | other -> failtestf "q2: %A" other

          testCase
              "a keyed grouping counting an input with no contributor is recorded with the floor that keeps it, round-trips and returns its row (D21, D29)"
          <| fun _ ->
              // Under D29, two distinct classified inputs in one GroupBy at floor > 1 are refused
              // fail-closed by single-query differencing closure; at floor = 1 under Tier 1
              // RegisteredTemplate, D21 zero-contributor flooring records both counts and keeps the group.
              let keyedModelFloor1 =
                  keyedModel
                  |> Sample.replace "l:cost" (fun n ->
                      match n.Kind with
                      | NodeKind.Limit l ->
                          { n with
                              Kind = NodeKind.Limit { l with MinGroupSize = Some 1 } }
                      | _ -> failwith "not a limit")

              let now = clock ()

              let s0 =
                  Session.start
                      actor
                      keyedModelFloor1
                      ReferenceDialect.dialect
                      "1.0"
                      "session-keyed-none"
                      "a-secret-the-host-keeps"
                      (now ())
                  |> ok "start"

              let s1, verdict =
                  s0
                  |> Session.requestWithMode
                      AdmitMode.RegisteredTemplate
                      "q1"
                      keyholder
                      "customers"
                      [ spend ]
                      keyedNone
                      (now ())
                  |> ok "request"

              match verdict with
              | Error r -> failtestf "floor 1 registered template refused: %s" (Policy.describe r)
              | Ok _ -> ()

              let s2, _ = s1 |> Session.lower "q1" Bindings.none (now ()) |> ok "lower"

              let s, result =
                  s2
                  |> Session.run "q1" (engine keyedModelFloor1 (ref 0)) now resolveHeld Bindings.none
                  |> ok "run"

              let wire = Export.wire s.Records
              let records, state = SessionWire.read (Some s.Head) wire |> ok "read"
              Expect.equal (SessionWire.write records) wire "the same bytes"
              Expect.equal state s.State "the same state"

              match (Session.account state "q1" |> Option.get).Verdict with
              | Some(Verdict.Admitted(_, _, rules, _, _, _)) ->
                  Expect.isTrue
                      (rules
                       |> List.exists (fun r ->
                           match r with
                           | PolicyRule.GroupFloorApplied(_, 1, _) -> true
                           | _ -> false))
                      "the floor at one"
              | other -> failtestf "q1: %A" other

              // the recorded rewrite counts the key and its copy, and keeps a group whose every count is
              // none or at the floor
              Expect.stringContains wire "floor_count_2" "a count per input"
              Expect.stringContains wire "\"op\":\"or\"" "the recorded filter says none or at the floor"

              match result with
              | Ok t -> Expect.equal (Table.rowCount t) 1 "a count of zero no longer drops the group"
              | Error e -> failtestf "run: %A" e

              // At floor = 2 (keyedModel), even Tier 1 RegisteredTemplate refuses two distinct classified
              // inputs in one GroupBy as DifferencingRisk (D29).
              let sFloor2 =
                  Session.start
                      actor
                      keyedModel
                      ReferenceDialect.dialect
                      "1.0"
                      "session-keyed-diff"
                      "a-secret-the-host-keeps"
                      (now ())
                  |> ok "start floor 2"

              match
                  sFloor2
                  |> Session.requestWithMode
                      AdmitMode.RegisteredTemplate
                      "q1"
                      keyholder
                      "customers"
                      [ spend ]
                      keyedNone
                      (now ())
                  |> ok "request floor 2"
                  |> snd
              with
              | Error(PolicyRefusal.DifferencingRisk _) -> ()
              | other -> failtestf "floor 2: expected DifferencingRisk, got %A" other

          testCase "a 0.3.0 reader refuses the keyed tag by name, and an unknown tag is refused here at the same path"
          <| fun _ ->
              // Recorded 2026-11-17 by decoding this stream's admitted op with the Fuaran.DB.Session 0.3.0
              // package from nuget.org (the same text with each "keyed" read as "aggregate" decoded there).
              let refusedBy030 =
                  WireError.UnknownKind("$.rules[0].columns[0].level", "keyed", [ "aggregate"; "row" ])

              let admitted =
                  opsOf (keyedStream ())
                  |> List.find (fun o -> SessionOps.tag o = "admitted")
                  |> SessionWire.encodeOp

              let path, known =
                  match refusedBy030 with
                  | WireError.UnknownKind(p, "keyed", k) -> p, k
                  | other -> failtestf "%A" other

              Expect.equal
                  (Policy.levelTags |> List.except known)
                  [ "keyed" ]
                  "the one tag this version adds to the two 0.3.0 knew"

              match SessionWire.decodeOp (admitted.Replace("\"level\":\"keyed\"", "\"level\":\"masked\"")) with
              | Error(WireError.UnknownKind(p, "masked", tags)) ->
                  Expect.equal p path "the path the 0.3.0 reader named"
                  Expect.equal tags Policy.levelTags "naming every tag this version knows"
              | other -> failtestf "an unknown level tag: %A" other

          testCase
              "Phase 57 (D2b): Recording.reads matches joined _right and _right_2 row-policy columns and withholds values"
          <| fun _ ->
              // Two tables sharing column name `region`: `left_t.region` is public/recordable, while
              // `right_t.region` is personal (NOT recordable) and governed by a row policy on `right_t.region`.
              let joinedModel: ModelNode =
                  { Id = "m:join-redact"
                    Kind =
                      NodeKind.Model
                          { Name = "join-redact"
                            Classifications = [ "public"; "personal" ]
                            Recordable = [ "public" ] }
                    Children =
                      [ { Id = "s:db"
                          Kind = NodeKind.Source { Name = "db"; Fingerprint = None }
                          Children =
                            [ { Id = "t:left"
                                Kind = NodeKind.Table { Name = "left_t"; Physical = "LEFT_T" }
                                Children =
                                  [ { Id = "c:l:id"
                                      Kind = NodeKind.Column(ColumnSpec.create "id" "ID" IntType "public")
                                      Children = [] }
                                    { Id = "c:l:region"
                                      Kind = NodeKind.Column(ColumnSpec.create "region" "REGION" StringType "public")
                                      Children = [] }
                                    { Id = "c:l:region_right"
                                      Kind =
                                        NodeKind.Column(ColumnSpec.create "region_right" "REGION_R" StringType "public")
                                      Children = [] } ] }
                              { Id = "t:right"
                                Kind =
                                  NodeKind.Table
                                      { Name = "right_t"
                                        Physical = "RIGHT_T" }
                                Children =
                                  [ { Id = "c:r:id"
                                      Kind = NodeKind.Column(ColumnSpec.create "id" "ID" IntType "public")
                                      Children = [] }
                                    { Id = "c:r:region"
                                      Kind = NodeKind.Column(ColumnSpec.create "region" "REGION" StringType "personal")
                                      Children = [] }
                                    { Id = "rp:right"
                                      Kind =
                                        NodeKind.RowPolicy
                                            { Name = "own-region"
                                              Predicate = Binary(Eq, Col "region", Param "tenant") }
                                      Children = [] } ] } ] }
                        { Id = "j:lr"
                          Kind =
                            NodeKind.Join
                                { Name = "lr"
                                  Left = "t:left"
                                  Right = "t:right"
                                  On = [ "c:l:id", "c:r:id" ] }
                          Children = [] }
                        { Id = "l:all"
                          Kind =
                            NodeKind.Limit
                                { Name = "all"
                                  MaxRows = 100
                                  MaxJoins = Some 2
                                  MaxGroupKeys = Some 2
                                  MinGroupSize = None
                                  TimeoutSeconds = Some 30 }
                          Children = [] } ] }

              // Direct Recording.reads check for both `_right` and `_right_2` rewritten row-policy predicates
              let rulesRight =
                  [ PolicyRule.ColumnsGranted
                        [ { Table = "left_t"
                            Column = "id"
                            Classification = "public" },
                          GrantLevel.RowLevel ]
                    PolicyRule.RowPolicyApplied(
                        "right_t",
                        "own-region",
                        2,
                        Binary(Eq, Col "region_right", Lit(Str "north"))
                    ) ]

              let rulesRight2 =
                  [ PolicyRule.ColumnsGranted
                        [ { Table = "left_t"
                            Column = "id"
                            Classification = "public" },
                          GrantLevel.RowLevel ]
                    PolicyRule.RowPolicyApplied(
                        "right_t",
                        "own-region",
                        2,
                        Binary(Eq, Col "region_right_2", Lit(Str "north"))
                    ) ]

              Expect.contains
                  (Recording.reads joinedModel rulesRight)
                  "personal"
                  "_right-suffixed row-policy column classification must be included"

              Expect.contains
                  (Recording.reads joinedModel rulesRight2)
                  "personal"
                  "_right_2-suffixed row-policy column classification must be included"

              // End-to-end admission through Policy.admit: left_t already has `region` and `region_right`,
              // so right_t's row policy is rewritten to `region_right_2`. Recording.reads MUST see `personal`.
              let subj: Subject =
                  { Principal = "analyst"
                    Attributes = Map.ofList [ "tenant", Str "north" ]
                    Grants =
                      [ { Classification = "public"
                          Level = GrantLevel.RowLevel } ] }

              let pipeline =
                  [ Join(Ref "right_t", [ "id", "id" ], Inner)
                    Project [ "id", "id" ]
                    Limit(Slot.Lit 10, Slot.Lit 0) ]

              match Policy.admit joinedModel subj (Ref "left_t") pipeline with
              | Error r -> failtestf "admit failed: %s" (Policy.describe r)
              | Ok a ->
                  Expect.contains
                      (Recording.reads joinedModel a.Applied)
                      "personal"
                      "admitted joined row policy over colliding _right_2 column must withhold personal values"

          testCase
              "Phase 73 (D29): IQueryBudgetLedger accounts for ad hoc aggregate/keyed queries by (subject, modelHash, sourceFingerprint)"
          <| fun _ ->
              let counts = System.Collections.Generic.Dictionary<QueryBudgetKey, int>()
              let seen = ResizeArray<QueryBudgetKey * string * string>()

              let ledger (cap: int) =
                  { new IQueryBudgetLedger with
                      member _.TryConsume(key, requestId, table) =
                          seen.Add(key, requestId, table)

                          let used =
                              match counts.TryGetValue key with
                              | true, n -> n
                              | _ -> 0

                          if used >= cap then
                              Error
                                  { Code = "DB-BUDGET-EXHAUSTED"
                                    Reason = sprintf "subject '%s' exceeded cap %d" key.Subject cap }
                          else
                              counts[key] <- used + 1
                              Ok() }

              let now = clock ()

              let s0 =
                  Session.start
                      actor
                      keyedModel
                      ReferenceDialect.dialect
                      "1.0"
                      "session-budget"
                      "a-secret-the-host-keeps"
                      (now ())
                  |> ok "start"
                  |> Session.withBudgetLedger (ledger 2)

              // SafeAggregate ad hoc query over Keyed column: debits ledger (1/2)
              let s1, v1 =
                  s0
                  |> Session.requestWithLedger
                      AdmitMode.AdHoc
                      "q1"
                      keyholder
                      "customers"
                      [ spend ]
                      keyedPipeline
                      (now ())
                  |> ok "q1"

              Expect.isOk v1 "first ad hoc aggregate/keyed query admitted (1/2)"

              // Second ad hoc query over same (subject, modelHash, sourceFingerprint): debits ledger (2/2)
              let s2, v2 =
                  s1
                  |> Session.requestWithLedger
                      AdmitMode.AdHoc
                      "q2"
                      keyholder
                      "customers"
                      [ spend ]
                      keyedPipeline
                      (now ())
                  |> ok "q2"

              Expect.isOk v2 "second ad hoc aggregate/keyed query admitted (2/2)"

              // Third ad hoc query: budget exhausted, refused with RequestRefusal.Budget and recorded as Refused
              let s3, v3 =
                  s2
                  |> Session.requestWithLedger
                      AdmitMode.AdHoc
                      "q3"
                      keyholder
                      "customers"
                      [ spend ]
                      keyedPipeline
                      (now ())
                  |> ok "q3"

              match v3 with
              | Error(RequestRefusal.Budget br) -> Expect.equal br.Code "DB-BUDGET-EXHAUSTED" "budget refusal code"
              | other -> failtestf "expected RequestRefusal.Budget, got %A" other

              match (Session.account s3.State "q3" |> Option.get).Verdict with
              | Some(Verdict.Refused("keyholder", "DB-BUDGET-EXHAUSTED")) -> ()
              | other -> failtestf "expected Refused(DB-BUDGET-EXHAUSTED) in stream, got %A" other

              // Lowering the budget-refused request must fail (not in s3.admitted)
              match s3 |> Session.lower "q3" Bindings.none (now ()) with
              | Error _ -> ()
              | Ok _ -> failtest "budget-refused request must not be lowerable"

              // Tier 1 RegisteredTemplate does NOT debit the ad hoc budget ledger
              let s4, v4 =
                  s3
                  |> Session.requestWithLedger
                      AdmitMode.RegisteredTemplate
                      "q4"
                      keyholder
                      "customers"
                      [ spend ]
                      keyedPipeline
                      (now ())
                  |> ok "q4"

              Expect.isOk v4 "Tier 1 registered template bypasses ad hoc budget cap"

              // RowLevel-only ad hoc query does NOT debit the ad hoc budget ledger
              let rowOnlyPipeline =
                  [ Project [ "amount", "amount" ]; Limit(Slot.Lit 5, Slot.Lit 0) ]

              let s5, v5 =
                  s4
                  |> Session.requestWithLedger AdmitMode.AdHoc "q5" keyholder "orders" [] rowOnlyPipeline (now ())
                  |> ok "q5"

              Expect.isOk v5 "RowLevel-only ad hoc query bypasses ad hoc aggregate budget cap"
              Expect.equal seen.Count 3 "only the 3 ad hoc aggregate/keyed attempts touched the ledger"

              // Recording a source fingerprint via Session.guard shifts SourceFingerprint in QueryBudgetKey
              let keyBefore = Session.budgetKey keyholder "customers" s5
              Expect.equal keyBefore.Subject "keyholder" "key carries subject"
              Expect.equal keyBefore.DatasetModelHash (SessionHash.model keyedModel) "key carries model hash"
              Expect.equal keyBefore.SourceFingerprint "" "no fingerprint recorded yet"

              let s5b, _ = s5 |> Session.lower "q5" Bindings.none (now ()) |> ok "lower q5"

              let s6 =
                  s5b
                  |> Session.guard "q5" "s:shop" (readingOf keyedModel held.["orders"] held.["customers"]) (now ())
                  |> function
                      | Ok s' -> s'
                      | Error e -> failtestf "guard failed: %A" e

              let keyAfter = Session.budgetKey keyholder "customers" s6
              Expect.notEqual keyAfter.SourceFingerprint "" "fingerprint populated after guard"

              Expect.notEqual
                  keyAfter.SourceFingerprint
                  keyBefore.SourceFingerprint
                  "new source snapshot opens new budget key"

              let _, v6 =
                  s6
                  |> Session.requestWithLedger
                      AdmitMode.AdHoc
                      "q6"
                      keyholder
                      "customers"
                      [ spend ]
                      keyedPipeline
                      (now ())
                  |> ok "q6"

              Expect.isOk v6 "ad hoc query under new source fingerprint gets fresh budget bucket"

          testCase "Phase 76: Session.start and SessionHash enforce 16-byte (128-bit) minimum secret key"
          <| fun _ ->
              let now = clock ()

              // Weak, blank, null, and multi-byte <16 UTF-8 byte secrets must be refused with WeakSecretKey
              let weakInputs =
                  [ null, 0
                    "", 0
                    "                ", 16
                    "k", 1
                    "0123456789abcde", 15
                    (String.replicate 5 "\u00e9"), 10 ]

              for weak, expectedBytes in weakInputs do
                  match Session.start actor model ReferenceDialect.dialect "1.0" "s-weak" weak (now ()) with
                  | Error(SessionRejection.WeakSecretKey(actual, minimum) as rej) ->
                      Expect.equal actual expectedBytes (sprintf "byte length reported for %A" weak)
                      Expect.equal minimum 16 "minimum secret length is 16 bytes"
                      Expect.equal (SessionOps.code rej) "DB-SESSION-WEAK-SECRET" "stable refusal code"
                      Expect.stringContains (SessionOps.describe rej) "at least 16" "describes minimum"
                  | other -> failtestf "expected WeakSecretKey for %A, got %A" weak other

                  Expect.isError (SessionHash.tryResult (Some weak) "payload") "tryResult refuses weak secret"

                  Expect.isError
                      (SessionHash.tryCommitBindings (Some weak) Bindings.none)
                      "tryCommitBindings refuses weak secret"

                  Expect.throwsT<ArgumentException>
                      (fun () -> SessionHash.result (Some weak) "payload" |> ignore)
                      "SessionHash.result refuses weak secret"

              // Exact 16-byte ASCII and 16-byte UTF-8 (8 x U+00E9) boundaries must be admitted
              for valid in [ "0123456789abcdef"; String.replicate 8 "\u00e9" ] do
                  Expect.isOk
                      (Session.start actor model ReferenceDialect.dialect "1.0" "s-ok" valid (now ()))
                      (sprintf "16-byte UTF-8 secret %A must be accepted" valid)

                  Expect.isOk (SessionHash.tryResult (Some valid) "payload") "tryResult accepts 16-byte secret"

                  Expect.isOk
                      (SessionHash.tryCommitBindings (Some valid) Bindings.none)
                      "tryCommitBindings accepts 16-byte secret"

          testCase "Phase 76: Recording.redactExpr and Session.lower redact InterpolateBound runtime values"
          <| fun _ ->
              // Constant knots (Interpolate) and unbound parameter names (InterpolateParam) stay unredacted
              let literalCurve =
                  Interpolate(Col "amount", [ 0.0, 0.0; 10.0, 1.0 ], InterpKind.Linear, InterpOutside.Clamp)

              let keptLit, keptLitCount = Recording.redactExpr literalCurve
              Expect.equal keptLitCount 0 "constant curve knots are not redacted"
              Expect.equal keptLit literalCurve "constant curve stays intact"

              let paramCurve =
                  InterpolateParam(Col "amount", "k", InterpKind.Step, InterpOutside.Clamp)

              let keptParam, keptParamCount = Recording.redactExpr paramCurve
              Expect.equal keptParamCount 0 "unbound InterpolateParam carries no value"
              Expect.equal keptParam paramCurve "unbound InterpolateParam stays intact"

              // Bound interpolation values (InterpolateBound) and nested literals must be stripped
              let boundExpr =
                  InterpolateBound(
                      Binary(Add, Col "customer_id", Lit(Int 99)),
                      "knots_param",
                      [ Str secretEmail; Int 42 ],
                      InterpKind.Linear,
                      InterpOutside.Clamp
                  )

              let redactedExpr, exprCount = Recording.redactExpr boundExpr
              Expect.equal exprCount 2 "nested literal + bound interpolation cell list counted"

              Expect.equal
                  redactedExpr
                  (InterpolateParam(
                      Binary(Add, Col "customer_id", Param "withheld:1"),
                      "withheld:2",
                      InterpKind.Linear,
                      InterpOutside.Clamp
                  ))
                  "InterpolateBound becomes InterpolateParam with withheld slot"

              // End-to-end Session.lower over non-recordable personal table with list-bound InterpolateParam
              let now = clock ()
              let interpTag = "secret-knot-token-999"

              let s0 =
                  Session.start actor model ReferenceDialect.dialect "1.0" "s-interp" "a-secret-the-host-keeps" (now ())
                  |> ok "start"

              let interpPipeline =
                  [ Project [ "customer_id", "customer_id"; "email", "email" ]
                    Derive("interp", InterpolateParam(Col "customer_id", "k", InterpKind.Linear, InterpOutside.Clamp))
                    Limit(Slot.Lit 5, Slot.Lit 0) ]

              let s1, verdict =
                  s0
                  |> Session.requestWithMode
                      AdmitMode.RegisteredTemplate
                      "q1"
                      analyst
                      "customers"
                      []
                      interpPipeline
                      (now ())
                  |> ok "request"

              Expect.isOk verdict "RegisteredTemplate admits Derive over personal table for analyst"

              let bindings =
                  { Bindings.none with
                      Lists = Map.ofList [ "k", [ Str secretEmail; Str interpTag ] ] }

              let s2, _ = s1 |> Session.lower "q1" bindings (now ()) |> ok "lower"
              let wire = Export.wire s2.Records
              Expect.isFalse (wire.Contains secretEmail) "wire must not contain secretEmail from InterpolateBound"
              Expect.isFalse (wire.Contains interpTag) "wire must not contain runtime bound tag from InterpolateBound"

              let _, foldedState = SessionWire.read (Some s2.Head) wire |> ok "round-trip wire"
              let split = foldedState.Requests["q1"].Split |> Option.get
              Expect.equal split.Redacted 1 "Lowered suffix records redacted InterpolateBound value"

          testCase "Phase 76: Session.evalErrorCode matches all 19 EvalError cases exhaustively without reflection"
          <| fun _ ->
              let cases: EvalError list =
                  [ EvalError.UnknownColumn("x", [ "a" ])
                    EvalError.TypeError "bad type"
                    EvalError.AggError "bad agg"
                    EvalError.JoinError "bad join"
                    EvalError.ArityError("f", 2, 1)
                    EvalError.UnresolvedSource "t"
                    EvalError.OverflowError "overflow"
                    EvalError.UnboundParam("p", [ "q" ])
                    EvalError.UnpinnedClock NowGrain.Date
                    EvalError.UnitMismatch("step", Col "x", "kg", "m")
                    EvalError.FunctionError("fn", "bad")
                    EvalError.RecursiveFunction [ "a"; "a" ]
                    EvalError.ExpansionTooLarge("fn", 100)
                    EvalError.InvalidKnots "too few"
                    EvalError.UnsupportedFit("gamma", "identity")
                    EvalError.FitError "no convergence"
                    EvalError.KMeansError "bad k"
                    EvalError.BootstrapError "bad spec"
                    EvalError.DownsampleError "bad threshold" ]

              for err in cases do
                  let expected = "DB-SESSION-EVAL-" + (EvalError.kind err).ToUpperInvariant()
                  Expect.equal (Session.evalErrorCode err) expected (sprintf "wire code for %s" (EvalError.kind err))

              // End-to-end Session.run failure records the exhaustive wire code without reflection
              let now = clock ()

              let s0 =
                  Session.start
                      actor
                      model
                      ReferenceDialect.dialect
                      "1.0"
                      "s-eval-err"
                      "a-secret-the-host-keeps"
                      (now ())
                  |> ok "start"

              let overflowSuffix =
                  [ Filter(Binary(StartsWith, Col "channel", Lit(Str "w")))
                    Derive("boom", Binary(Add, Col "amount", Lit(Int System.Int32.MaxValue)))
                    Limit(Slot.Lit 5, Slot.Lit 0) ]

              let s1, admitRes =
                  s0
                  |> Session.requestWithMode
                      AdmitMode.RegisteredTemplate
                      "q1"
                      analyst
                      "orders"
                      []
                      overflowSuffix
                      (now ())
                  |> ok "request"

              Expect.isOk admitRes "overflowSuffix admitted cleanly"

              let s2, _ = s1 |> Session.lower "q1" Bindings.none (now ()) |> ok "lower"

              let s3, runRes =
                  s2
                  |> Session.run
                      "q1"
                      (engine model (ref 0))
                      now
                      (fun n -> Error(EvalError.UnresolvedSource n))
                      Bindings.none
                  |> ok "run"

              Expect.isError runRes "int32 overflow in local suffix fails evaluation"

              match (Session.account s3.State "q1" |> Option.get).Outcome with
              | Some(Outcome.Failed(code, _)) ->
                  Expect.equal code "DB-SESSION-EVAL-OVERFLOWERROR" "recorded EvalError wire code"
              | other -> failtestf "expected Outcome.Failed, got %A" other

          testCase "Phase 76: Export.PredicateType names data domain and moves off fuaran-ui.io"
          <| fun _ ->
              Expect.isFalse (Export.PredicateType.Contains "fuaran-ui.io") "PredicateType must move off fuaran-ui.io"
              Expect.stringContains Export.PredicateType "fuaran-data" "PredicateType names data domain"
              Expect.equal ReplayVerifier.PredicateName "fuaran-db-session" "registered predicate short name"
              Expect.stringContains ReplayVerifier.PredicateType "fuaran-data" "bundle predicate URI names data domain"

              Expect.stringContains
                  ReplayVerifier.PredicateType
                  "fuaran-db-session"
                  "bundle predicate URI names fuaran-db-session"

          testCase
              "Phase 76: VerificationBundle export, codec round-trip, and ReplayVerifier distinguish all 5 verdicts"
          <| fun _ ->
              let hmacVerify (secretKey: string) : SignatureVerifier =
                  fun sigEnv pae ->
                      let expected = (hmac secretKey).Sign pae

                      try
                          let actual = Convert.FromBase64String sigEnv.Signature
                          CryptographicOperations.FixedTimeEquals(ReadOnlySpan actual, ReadOnlySpan expected)
                      with _ ->
                          false

              let hostKey = "witness-signing-key-at-least-16-bytes"
              let verifier = hmacVerify hostKey

              // 1. Recordable public session with guard + Fact ID citations -> Verified
              let s = drive model (engine model (ref 0))

              let factRefs =
                  [ "modelled-fact:sha256:bbbb"; "fact:sha256:aaaa"; "fact:sha256:aaaa" ]

              let bundle =
                  ReplayVerifier.ofSession "q1" factRefs (Some(hmac hostKey)) s
                  |> ok "ofSession q1"

              Expect.equal
                  bundle.FactRefs
                  [ "fact:sha256:aaaa"; "modelled-fact:sha256:bbbb" ]
                  "FactRefs sorted and distinct"

              Expect.equal bundle.PipelineHashAlgorithm Pipeline.hashAlgorithm "compute-pipeline-sha256-v1"
              Expect.equal bundle.SplitExplanation.Lowered 3 "3 steps lowered"
              Expect.equal bundle.SplitExplanation.Planned 4 "4 planned steps"
              Expect.equal bundle.SplitExplanation.Boundary (Some "afterOrder") "boundary afterOrder"
              Expect.equal bundle.SplitExplanation.SuffixRedacted 0 "recordable suffix unredacted"
              Expect.isNonEmpty bundle.SplitExplanation.Summary "split summary populated"

              Expect.isNone
                  bundle.SourceFingerprint.Reading
                  "withheld customers table omits reading while preserving digest"

              Expect.isNonEmpty bundle.SourceFingerprint.Digest "fingerprint digest populated"

              // Wire JSON codec and in-toto Statement round-trip
              let encoded = ReplayVerifier.encode bundle
              let decoded = ReplayVerifier.decode encoded |> ok "decode bundle"
              Expect.equal decoded bundle "bundle wire codec round-trips identically"
              Expect.equal (ReplayVerifier.encode decoded) encoded "re-encodes byte-for-byte"

              let stmtBytes = ReplayVerifier.statementBytes bundle
              let stmtText = Encoding.UTF8.GetString stmtBytes
              Expect.stringContains stmtText ReplayVerifier.PredicateType "statement carries fuaran-db-session URI"
              Expect.stringContains stmtText Export.StatementType "statement carries in-toto v1 type"

              let decodedFromStmt =
                  ReplayVerifier.decodeStatement stmtBytes bundle.Signature
                  |> ok "decodeStatement"

              Expect.equal decodedFromStmt bundle "statement round-trips to same bundle"

              let fpReading = readingOf model held.["orders"] held.["customers"]

              let baseInputs: ReplayInputs =
                  { Model = model
                    Subject = analyst
                    AdmitMode = AdmitMode.AdHoc
                    Table = "orders"
                    Operands = []
                    Pipeline = publicPipeline 10
                    Bindings = Bindings.none
                    Dialect = ReferenceDialect.dialect
                    DialectVersion = Some "1.0"
                    Snapshot = held
                    Execute = ReplayVerifier.ofDialectExecutor ReferenceDialect.execute
                    CurrentFingerprint = Some fpReading
                    ReportedSchema = None
                    Secret = None
                    VerifySignature = Some verifier }

              Expect.equal
                  (ReplayVerifier.verify baseInputs decoded)
                  BundleReplayVerdict.Verified
                  "valid signed bundle verifies cleanly"

              // 2. SignatureInvalid: wrong verifier key, tampered signature, unsigned when required, or tampered field
              Expect.equal
                  (ReplayVerifier.verify
                      { baseInputs with
                          VerifySignature = Some(hmacVerify "wrong-signing-key-16b") }
                      decoded)
                  BundleReplayVerdict.SignatureInvalid
                  "wrong signing key -> SignatureInvalid"

              let badSigBundle =
                  { decoded with
                      Signature =
                          decoded.Signature
                          |> Option.map (fun sg ->
                              { sg with
                                  Signature = Convert.ToBase64String [| 1uy; 2uy; 3uy |] }) }

              Expect.equal
                  (ReplayVerifier.verify baseInputs badSigBundle)
                  BundleReplayVerdict.SignatureInvalid
                  "tampered signature bytes -> SignatureInvalid"

              let badBase64Bundle =
                  { decoded with
                      Signature =
                          decoded.Signature
                          |> Option.map (fun sg ->
                              { sg with
                                  Signature = "not!valid!base64" }) }

              Expect.equal
                  (ReplayVerifier.verify
                      { baseInputs with
                          VerifySignature = None }
                      badBase64Bundle)
                  BundleReplayVerdict.SignatureInvalid
                  "malformed base64 signature -> SignatureInvalid even when callback absent"

              Expect.equal
                  (ReplayVerifier.verify baseInputs { decoded with Signature = None })
                  BundleReplayVerdict.SignatureInvalid
                  "unsigned bundle when verifier supplied -> SignatureInvalid"

              Expect.equal
                  (ReplayVerifier.verify
                      baseInputs
                      { decoded with
                          RowCount = decoded.RowCount + 1 })
                  BundleReplayVerdict.SignatureInvalid
                  "tampered field on signed bundle -> SignatureInvalid"

              // 3. PolicyRefused: revoked grant, modified model, tampered pipeline hash, or tampered split
              let unsignedInputs =
                  { baseInputs with
                      VerifySignature = None }

              let unsignedBundle = { decoded with Signature = None }

              let nobody =
                  { analyst with
                      Principal = "nobody"
                      Grants = [] }

              Expect.equal
                  (ReplayVerifier.verify
                      { unsignedInputs with Subject = nobody }
                      { unsignedBundle with
                          Principal = "nobody" })
                  BundleReplayVerdict.PolicyRefused
                  "unauthorised subject -> PolicyRefused"

              let stricterModel =
                  model
                  |> Sample.replace "c:orders.amount" (fun n ->
                      match n.Kind with
                      | NodeKind.Column c ->
                          { n with
                              Kind = NodeKind.Column { c with Classification = "personal" } }
                      | _ -> n)

              Expect.equal
                  (ReplayVerifier.verify
                      { unsignedInputs with
                          Model = stricterModel }
                      unsignedBundle)
                  BundleReplayVerdict.PolicyRefused
                  "model hash mismatch -> PolicyRefused"

              Expect.equal
                  (ReplayVerifier.verify
                      unsignedInputs
                      { unsignedBundle with
                          AdmittedPipelineHash = "sha256:" + String.replicate 64 "0" })
                  BundleReplayVerdict.PolicyRefused
                  "admitted pipeline hash mismatch -> PolicyRefused"

              Expect.equal
                  (ReplayVerifier.verify
                      unsignedInputs
                      { unsignedBundle with
                          SplitExplanation =
                              { unsignedBundle.SplitExplanation with
                                  Lowered = 2 } })
                  BundleReplayVerdict.PolicyRefused
                  "split explanation mismatch -> PolicyRefused"

              // 4. SourceDrifted: changed row count / max change, missing fingerprint, or drifted schema
              let movedOrders =
                  tableOf
                      [ "order_id", IntType
                        "customer_id", IntType
                        "amount", IntType
                        "channel", StringType
                        "updated_at", (TimestampType TimeUnit.Seconds) ]
                      [ [ Int 1; Int 7; Int 40; Str "web"; Timestamp "2026-10-01T08:00:00Z" ]
                        [ Int 2; Int 7; Int 5; Str "shop"; Timestamp "2026-10-02T08:00:00Z" ]
                        [ Int 3; Int 8; Int 25; Str "web"; Timestamp "2026-10-03T08:00:00Z" ]
                        [ Int 4; Int 9; Int 60; Str "retail"; Timestamp "2026-10-04T08:00:00Z" ]
                        [ Int 5; Int 9; Int 99; Str "web"; Timestamp "2026-10-06T08:00:00Z" ] ]

              let driftedFp = readingOf model movedOrders held.["customers"]

              Expect.equal
                  (ReplayVerifier.verify
                      { baseInputs with
                          CurrentFingerprint = Some driftedFp }
                      decoded)
                  BundleReplayVerdict.SourceDrifted
                  "moved source fingerprint -> SourceDrifted"

              Expect.equal
                  (ReplayVerifier.verify
                      { baseInputs with
                          CurrentFingerprint = None }
                      decoded)
                  BundleReplayVerdict.SourceDrifted
                  "missing current fingerprint -> SourceDrifted"

              let driftedSchema: ReportedSchema =
                  { Tables =
                      [ { Name = "dbo.orders"
                          Columns = Sample.fields [ "ORDER_ID", StringType ] } ] }

              Expect.equal
                  (ReplayVerifier.verify
                      { baseInputs with
                          ReportedSchema = Some driftedSchema }
                      decoded)
                  BundleReplayVerdict.SourceDrifted
                  "drifted reported schema -> SourceDrifted"

              // 5. ResultMismatch: silent snapshot cell tamper (same fingerprint!), tampered digest, wrong rowCount
              let tamperedOrders =
                  tableOf
                      [ "order_id", IntType
                        "customer_id", IntType
                        "amount", IntType
                        "channel", StringType
                        "updated_at", (TimestampType TimeUnit.Seconds) ]
                      [ [ Int 1; Int 7; Int 41; Str "web"; Timestamp "2026-10-01T08:00:00Z" ]
                        [ Int 2; Int 7; Int 5; Str "shop"; Timestamp "2026-10-02T08:00:00Z" ]
                        [ Int 3; Int 8; Int 25; Str "web"; Timestamp "2026-10-03T08:00:00Z" ]
                        [ Int 4; Int 9; Int 60; Str "retail"; Timestamp "2026-10-04T08:00:00Z" ] ]

              Expect.equal
                  (ReplayVerifier.verify
                      { baseInputs with
                          Snapshot = Map.add "orders" tamperedOrders held }
                      decoded)
                  BundleReplayVerdict.ResultMismatch
                  "in-place data mutation with unchanged heuristic fingerprint -> ResultMismatch"

              Expect.equal
                  (ReplayVerifier.verify
                      unsignedInputs
                      { unsignedBundle with
                          ResultDigest = ResultDigest.Plain("sha256:" + String.replicate 64 "f") })
                  BundleReplayVerdict.ResultMismatch
                  "tampered ResultDigest -> ResultMismatch"

              Expect.equal
                  (ReplayVerifier.verify unsignedInputs { unsignedBundle with RowCount = 99 })
                  BundleReplayVerdict.ResultMismatch
                  "tampered RowCount -> ResultMismatch"

              // 6. Unrecordable session (personal): Committed digest & BoundParamCommitment + zero secret leaks
              let personalBundle =
                  ReplayVerifier.ofSession "q2" [ "fact:sha256:cccc" ] (Some(hmac hostKey)) s
                  |> ok "ofSession q2"

              let personalWire = ReplayVerifier.encode personalBundle
              Expect.isFalse (personalWire.Contains secretEmail) "unrecordable bundle wire must not leak secretEmail"
              Expect.isFalse (personalWire.Contains needle) "unrecordable bundle wire must not leak needle"
              Expect.isFalse (personalWire.Contains secretChange) "unrecordable bundle wire must not leak secretChange"
              Expect.isNone personalBundle.SourceFingerprint.Reading "unrecordable bundle omits fingerprint reading"

              match personalBundle.ResultDigest, personalBundle.BoundParamCommitment with
              | ResultDigest.Committed _, ResultDigest.Committed _ -> ()
              | other -> failtestf "expected both ResultDigest and BoundParamCommitment Committed, got %A" other

              let personalInputs: ReplayInputs =
                  { Model = model
                    Subject = analyst
                    AdmitMode = AdmitMode.AdHoc
                    Table = "customers"
                    Operands = []
                    Pipeline = personalPipeline
                    Bindings = Bindings.none
                    Dialect = ReferenceDialect.dialect
                    DialectVersion = Some "1.0"
                    Snapshot = held
                    Execute = ReplayVerifier.ofDialectExecutor ReferenceDialect.execute
                    CurrentFingerprint = Some fpReading
                    ReportedSchema = None
                    Secret = Some "a-secret-the-host-keeps"
                    VerifySignature = Some verifier }

              Expect.equal
                  (ReplayVerifier.verify personalInputs personalBundle)
                  BundleReplayVerdict.Verified
                  "unrecordable committed bundle verifies with host secret"

              Expect.equal
                  (ReplayVerifier.verify { personalInputs with Secret = None } personalBundle)
                  BundleReplayVerdict.ResultMismatch
                  "unrecordable committed bundle without secret -> ResultMismatch"

              Expect.equal
                  (ReplayVerifier.verify
                      { personalInputs with
                          Secret = Some "wrong-host-secret-16bytes" }
                      personalBundle)
                  BundleReplayVerdict.ResultMismatch
                  "unrecordable committed bundle with wrong secret -> ResultMismatch"

              // Downgrading Committed -> Plain on unrecordable request violates D9 -> PolicyRefused
              Expect.equal
                  (ReplayVerifier.verify
                      { personalInputs with
                          VerifySignature = None }
                      { personalBundle with
                          Signature = None
                          ResultDigest = ResultDigest.Plain("sha256:" + String.replicate 64 "0") })
                  BundleReplayVerdict.PolicyRefused
                  "downgrading Committed to Plain on unrecordable query -> PolicyRefused"

              // 7. Grouped operand + parameterized Bindings + allRecordable reading retention
              let now = clock ()
              let opModel = operandModelWith [ "public"; "personal" ]

              let paramPipeline =
                  [ Project [ "customer_id", "customer_id" ]
                    Join(Ref "spend", [ "customer_id", "customer_id" ], Left)
                    Filter(Binary(Gt, Col "top", Param "minTop"))
                    Sort [ Slot.Lit "customer_id", Asc ]
                    Limit(Slot.Lit 100, Slot.Lit 0) ]

              let paramBindings =
                  { Bindings.none with
                      Params = Map.ofList [ "minTop", Int 10 ] }

              let ps0 =
                  Session.start
                      actor
                      opModel
                      ReferenceDialect.dialect
                      "1.0"
                      "s-param"
                      "a-secret-the-host-keeps"
                      (now ())
                  |> ok "start"

              let ps1, _ =
                  ps0
                  |> Session.requestWithMode
                      AdmitMode.RegisteredTemplate
                      "q1"
                      analyst
                      "customers"
                      [ spend ]
                      paramPipeline
                      (now ())
                  |> ok "request"

              let ps2, _ = ps1 |> Session.lower "q1" paramBindings (now ()) |> ok "lower"
              let opReading = readingOf opModel held.["orders"] held.["customers"]
              let ps3 = ps2 |> Session.guard "q1" "s:shop" opReading (now ()) |> ok "guard"

              let ps4, _ =
                  ps3
                  |> Session.run "q1" (engine opModel (ref 0)) now resolveHeld paramBindings
                  |> ok "run"

              let opBundle = ReplayVerifier.ofSession "q1" [] None ps4 |> ok "ofSession operand"
              Expect.isSome opBundle.SourceFingerprint.Reading "fully recordable bundle retains Reading"

              let opInputs: ReplayInputs =
                  { Model = opModel
                    Subject = analyst
                    AdmitMode = AdmitMode.RegisteredTemplate
                    Table = "customers"
                    Operands = [ spend ]
                    Pipeline = paramPipeline
                    Bindings = paramBindings
                    Dialect = ReferenceDialect.dialect
                    DialectVersion = Some "1.0"
                    Snapshot = held
                    Execute = ReplayVerifier.ofDialectExecutor ReferenceDialect.execute
                    CurrentFingerprint = Some opReading
                    ReportedSchema = None
                    Secret = None
                    VerifySignature = None }

              Expect.equal
                  (ReplayVerifier.verify opInputs opBundle)
                  BundleReplayVerdict.Verified
                  "parameterized grouped-operand RegisteredTemplate bundle verifies"

              Expect.equal
                  (ReplayVerifier.verify
                      { opInputs with
                          Bindings =
                              { Bindings.none with
                                  Params = Map.ofList [ "minTop", Int 20 ] } }
                      opBundle)
                  BundleReplayVerdict.ResultMismatch
                  "mutated parameter binding fails BoundParamCommitment -> ResultMismatch"

              // 8. Strict wire decode rejects for VerificationBundle
              match ReplayVerifier.decode (encoded.Replace("\"rowCount\":", "\"extraField\":1,\"rowCount\":")) with
              | Error(WireError.UnknownField(_, "extraField")) -> ()
              | other -> failtestf "expected UnknownField, got %A" other

              match ReplayVerifier.decode (encoded.Replace("\"version\":1", "\"version\":2")) with
              | Error(WireError.UnsupportedVersion(2, [ 1 ])) -> ()
              | other -> failtestf "expected UnsupportedVersion, got %A" other

              let tamperedStmt =
                  Encoding.UTF8.GetBytes(
                      (Encoding.UTF8.GetString stmtBytes).Replace("\"sha256\":\"", "\"sha256\":\"0000")
                  )

              match ReplayVerifier.decodeStatement tamperedStmt None with
              | Error(WireError.WrongShape _) -> ()
              | other -> failtestf "expected WrongShape on tampered statement subject digest, got %A" other ]

// ---- the corpus vectors (`--write-fixtures`) ----

/// The recordable variant of the worked model: every classification marked recordable.
let private allRecordable = modelWith [ "public"; "personal" ] "personal"

let private worked () = drive model (engine model (ref 0))

let private recordable () =
    drive allRecordable (engine allRecordable (ref 0))

/// One op per kind, the first of each in the worked sessions, as `NN-<kind>` and its canonical text.
let corpusOps () : (string * string) list =
    let failed =
        // a replay of the worked session with nothing captured fails its first statement by name
        drive model (fun _ -> Error "no capture") |> opsOf

    let ops = opsOf (worked ()) @ opsOf (recordable ()) @ failed

    SessionOps.tags
    |> List.mapi (fun i tag ->
        let op = ops |> List.find (fun o -> SessionOps.tag o = tag)
        sprintf "%02d-%s" (i + 1) tag, SessionWire.encodeOp op)

/// A request over the recordable model whose statement binds a 64-bit integer and returns a column of
/// them (DECISIONS.md D46): each cell its own `int64` tag, its digits as text, past 2^53 and at both
/// extremes, beside a null.
let private int64Stream () : string =
    let header = (recordable ()).State.Header.Value
    let hash = SessionHash.digest "SELECT serial"
    let values = [ "@p0", Int64 9007199254740993L ]

    let rows =
        [ [ Int64 System.Int64.MaxValue ]; [ Null ]; [ Int64 System.Int64.MinValue ] ]

    let digestText =
        match SessionHash.tableText (tableOf [ "serial", Int64Type ] rows) with
        | Ok text -> text
        | Error e -> failwithf "%A" e


    [ SessionOp.Opened header
      SessionOp.Received("q", "orders", [], 0, [], "2026-12-15T09:00:00Z")
      SessionOp.Admitted("q", "analyst", [ "public" ], [], [], 0, [])
      SessionOp.Lowered("q", 1, [], 0, None)
      SessionOp.Ran(
          "q",
          { Hash = hash
            Text = "SELECT serial"
            Parameters = [ "@p0", Int64Type ]
            Columns = [ Field.create "serial" Int64Type ]
            TimeoutSeconds = Some 30
            // the capture key spells the 64-bit value by its own tag (Hashing, DECISIONS.md D46)
            CaptureKey = Some(SessionHash.captureKey hash values)
            RowCap = None
            PendingSum = None },
          "2026-12-15T09:00:01Z"
      )
      SessionOp.ValuesRecorded("q", values)
      SessionOp.Returned("q", List.length rows, SessionHash.result None digestText, "2026-12-15T09:00:02Z")
      SessionOp.RowsRecorded("q", rows) ]
    |> List.fold (fun recs op -> OpStream.appendChainOnly SessionWire.stream actor op recs) OpStream.empty
    |> Export.wire

/// The worked sessions as canonical wire, the third over the measured model: its statements' columns
/// carry their fields, the amount stating kilograms. The last joins a grouped operand (Phase 36):
/// admitted and run, then refused for a subject not granted the operand's rows.
let corpusStreams () : (string * string) list =
    [ "worked", Export.wire (worked ()).Records
      "recordable", Export.wire (recordable ()).Records
      "measured", Export.wire (measured ()).Records
      "operand", Export.wire (operandStream ()).Records
      "keyed", Export.wire (keyedStream ()).Records
      "int64", int64Stream () ]
    @ (refusedSteps
       |> List.map (fun (kind, step) -> "refused-" + kind, Export.wire (refusedStepStream kind step).Records))
    @ (seededSteps
       |> List.map (fun (name, step) -> "seeded-" + name, Export.wire (fst (seededStream name step)).Records))

/// The measured session's `ran` op: a statement record whose result columns carry their fields.
let corpusMeasuredRan () : string =
    measured ()
    |> opsOf
    |> List.find (fun o -> SessionOps.tag o = "ran")
    |> SessionWire.encodeOp

/// Reader refusals: `(name, as, input, expected head, code)`.
let corpusRejects () : (string * string * string * string option * string) list =
    let s = worked ()
    let wire = Export.wire s.Records
    let lines = wire.Split('\n')
    let shorter = String.Join("\n", lines |> Array.take (lines.Length - 1))
    let altered = wire.Replace("\"principal\":\"analyst\"", "\"principal\":\"admin\"")

    // a chain that verifies and records a value its own admission withholds
    let refused =
        let header = s.State.Header.Value

        let ops =
            [ SessionOp.Opened header
              SessionOp.Received("q", "customers", [], 0, [], "t")
              SessionOp.Admitted("q", "p", [ "personal" ], [], [], 0, [])
              SessionOp.Lowered("q", 1, [], 0, None)
              SessionOp.Ran(
                  "q",
                  { Hash = SessionHash.digest "s"
                    Text = "SELECT 1"
                    Parameters = [ "@p0", StringType ]
                    Columns = [ Field.create "email" StringType ]
                    TimeoutSeconds = Some 30
                    CaptureKey = None
                    RowCap = None
                    PendingSum = None },
                  "t"
              )
              SessionOp.ValuesRecorded("q", [ "@p0", Str "x" ]) ]

        ops
        |> List.fold (fun recs op -> OpStream.appendChainOnly SessionWire.stream actor op recs) OpStream.empty
        |> Export.wire

    [ "torn-tail", "session", wire.Substring(0, wire.Length - 20), None, "DB-SESSION-TORN-TAIL"
      "rewound-head", "session", shorter, Some s.Head, "DB-SESSION-REWOUND-HEAD"
      "chain-broken", "session", altered, None, "DB-SESSION-CHAIN-BROKEN"
      "refused-not-recordable", "session", refused, None, "DB-SESSION-REFUSED"
      "unknown-op", "session-op", """{"$type":"deleted","request":"q"}""", None, "DB-WIRE-UNKNOWN-KIND"
      "unknown-field",
      "session-op",
      """{"$type":"refused","code":"c","principal":"p","request":"q","rows":1}""",
      None,
      "DB-WIRE-UNKNOWN-FIELD"
      "missing-field",
      "session-op",
      """{"$type":"refused","principal":"p","request":"q"}""",
      None,
      "DB-WIRE-MISSING-FIELD"
      "float-not-canonical",
      "session-op",
      """{"$type":"valuesRecorded","request":"q","values":[{"name":"@p0","value":{"$type":"float","v":"1.50"}}]}""",
      None,
      "DB-WIRE-WRONG-SHAPE"
      "int64-not-canonical",
      "session-op",
      """{"$type":"fingerprinted","at":"t","kind":"exact","method":{"$type":"fileStat","contentHash":false},"reading":{"$type":"file","modifiedUtcTicks":"007","size":"1"},"request":"q","source":"s","withheld":[]}""",
      None,
      "DB-WIRE-WRONG-SHAPE"
      "int64-cell-signed",
      "session-op",
      """{"$type":"valuesRecorded","request":"q","values":[{"name":"@p0","value":{"$type":"int64","v":"+7"}}]}""",
      None,
      "DB-WIRE-WRONG-SHAPE"
      "int64-cell-past-range",
      "session-op",
      """{"$type":"valuesRecorded","request":"q","values":[{"name":"@p0","value":{"$type":"int64","v":"9223372036854775808"}}]}""",
      None,
      "DB-WIRE-WRONG-SHAPE" ]

// ---- a row-capped statement on the record (Phase 103, DECISIONS.md D36) ----

/// The shop under a row ceiling of two, below the four orders held.
let private cappedModel: ModelNode =
    { model with
        Children =
            model.Children
            |> List.map (fun n ->
                match n.Kind with
                | NodeKind.Limit l ->
                    { n with
                        Kind = NodeKind.Limit { l with MaxRows = 2 } }
                | _ -> n) }

/// Read by a filter the reference dialect does not lower, then a closing limit: the rows kept fill it.
let private trimmedPipeline: Transform list =
    [ Filter(Binary(StartsWith, Col "channel", Lit(Str "w")))
      Limit(Slot.Lit 1, Slot.Lit 0) ]

/// Read by a filter the reference dialect does not lower, so the distinct after it is left after the split
/// too, where it reads across rows (a distinct the dialect can lower leaves nothing to read, D45).
let private acrossPipeline: Transform list =
    [ Filter(Binary(StartsWith, Col "channel", Lit(Str "w")))
      Project [ "channel", "channel" ]
      Distinct
      Limit(Slot.Lit 2, Slot.Lit 0) ]

/// A session over the capped shop: `q1` trimmed at the cap, `q2` refused over a cut result.
let private cappedSession () : Session * Result<Table, RunFailure> * Result<Table, RunFailure> =
    let now = clock ()
    let resolve name = Error(EvalError.UnresolvedSource name)

    let s0 =
        Session.start
            actor
            cappedModel
            ReferenceDialect.dialect
            "1.0"
            "session-capped"
            "a-secret-the-host-keeps"
            (now ())
        |> ok "start"

    let run id pipeline s =
        let s1, _ =
            s
            |> Session.request id analyst "orders" pipeline (now ())
            |> ok ("request " + id)

        let s2, _ = s1 |> Session.lower id Bindings.none (now ()) |> ok ("lower " + id)

        s2
        |> Session.run id (engine cappedModel (ref 0)) now resolve Bindings.none
        |> ok ("run " + id)

    let s1, trimmed = run "q1" trimmedPipeline s0
    let s2, across = run "q2" acrossPipeline s1
    s2, trimmed, across

[<Tests>]
let rowCapTests =
    testList
        "a row-capped statement on the record (Phase 103)"
        [ testCase "a cut result is recorded with its cap: one request trimmed at it, one refused by name"
          <| fun _ ->
              let s, trimmed, across = cappedSession ()

              match trimmed with
              | Ok t -> Expect.equal (Table.rowCount t) 1 "q1: the limit's one row, from the two rows kept"
              | Error e -> failtestf "q1: %A" e

              match across with
              | Error(RunFailure.RowCapReached r) ->
                  Expect.equal (r.MaxRows, r.Step, r.Verb) (2, 4, "distinct") "q2: the cap and the distinct"
              | other -> failtestf "q2: %A" other

              let q1 = s.State.Requests.["q1"]
              let q2 = s.State.Requests.["q2"]

              for id, r in [ "q1", q1; "q2", q2 ] do
                  Expect.equal (r.Statement |> Option.map (fst >> _.RowCap)) (Some(Some 2)) (id + ": the cap recorded")

                  Expect.equal
                      (r.Returned |> Option.map (fun (n, _, _) -> n))
                      (Some 3)
                      (id + ": the sentinel row returned")

              match q1.Outcome, q2.Outcome with
              | Some(Outcome.Finished(1, _, _)), Some(Outcome.Failed(code, _)) ->
                  Expect.equal code RowCapReached.code "q2 ends in the row-cap code"
              | other -> failtestf "outcomes: %A" other

          testCase "the record carries the cap on the wire, and a replay reaches the trim and the refusal again"
          <| fun _ ->
              let s, _, _ = cappedSession ()
              let wire = Export.wire s.Records
              Expect.stringContains wire "\"rowCap\":2" "the statement states its cap"

              let _, state = SessionWire.read (Some s.Head) wire |> ok "read"

              match Session.replay state "q1" with
              | ReplayVerdict.Reached _ -> ()
              | other -> failtestf "q1: %A" other

              match Session.replay state "q2" with
              | ReplayVerdict.Refused code -> Expect.equal code RowCapReached.code "q2 refused again"
              | other -> failtestf "q2: %A" other

              // falsifier: a record that claims q2 finished diverges, the replay refusing where it answered
              let q2 = state.Requests.["q2"]

              let forged =
                  { state with
                      Requests =
                          state.Requests
                          |> Map.add
                              "q2"
                              { q2 with
                                  Outcome = Some(Outcome.Finished(2, ResultDigest.Plain(SessionHash.digest "x"), "t")) } }

              match Session.replay forged "q2" with
              | ReplayVerdict.Diverged(_, replayed) -> Expect.equal replayed RowCapReached.code "named"
              | other -> failtestf "forged q2: %A" other

              // a statement without a cap writes no member, so an older record keeps its bytes
              let recorded = fst state.Requests.["q1"].Statement.Value
              let uncapped = { recorded with RowCap = None }

              let ran = SessionWire.encodeOp (SessionOp.Ran("q", uncapped, "t"))
              Expect.isFalse (ran.Contains "rowCap") "absent when there is no cap"
              Expect.equal (SessionWire.decodeOp ran |> ok "decode") (SessionOp.Ran("q", uncapped, "t")) "reads back"

          testCase "an int sum over a cut result is refused live and in replay, the record naming the sum (D47)"
          <| fun _ ->
              let now = clock ()
              let resolve name = Error(EvalError.UnresolvedSource name)

              // Three customers' totals under a ceiling of two: the limit of one would be filled, but a
              // group left unread could hold its total past 32 bits.
              let pipeline =
                  [ GroupBy(
                        [ "customer_id" ],
                        [ { Name = "total"
                            Fn = Sum
                            Of = "amount"
                            Weight = None } ]
                    )
                    Limit(Slot.Lit 1, Slot.Lit 0) ]

              let s1, _ =
                  Session.start
                      actor
                      cappedModel
                      ReferenceDialect.dialect
                      "1.0"
                      "session-sum"
                      "a-secret-the-host-keeps"
                      (now ())
                  |> ok "start"
                  |> Session.request "q" analyst "orders" pipeline (now ())
                  |> ok "request"

              let s2, _ = s1 |> Session.lower "q" Bindings.none (now ()) |> ok "lower"

              let s3, answered =
                  s2
                  |> Session.run "q" (engine cappedModel (ref 0)) now resolve Bindings.none
                  |> ok "run"

              let sum: PendingSum = { Column = "total"; Step = 1 }

              match answered with
              | Error(RunFailure.RowCapReached r) -> Expect.equal r.Sum (Some sum) "the cut names the sum"
              | other -> failtestf "q: %A" other

              let recorded = fst s3.State.Requests.["q"].Statement.Value
              Expect.equal recorded.PendingSum (Some sum) "the record carries the sum"

              let wire = Export.wire s3.Records
              Expect.stringContains wire "\"pendingSum\":{\"column\":\"total\",\"step\":1}" "on the wire"

              let _, state = SessionWire.read (Some s3.Head) wire |> ok "read"

              match Session.replay state "q" with
              | ReplayVerdict.Refused code -> Expect.equal code RowCapReached.code "refused again"
              | other -> failtestf "replay: %A" other

              let ran = SessionWire.encodeOp (SessionOp.Ran("q", recorded, "t"))
              Expect.equal (SessionWire.decodeOp ran |> ok "decode") (SessionOp.Ran("q", recorded, "t")) "reads back"

              // a record written before the sum was recorded replays as it was recorded
              let older =
                  SessionWire.encodeOp (SessionOp.Ran("q", { recorded with PendingSum = None }, "t"))

              Expect.isFalse (older.Contains "pendingSum") "absent when there is no sum"

          testCase "a bundle states the trim, verifies by replay, and a bundle that hides it does not"
          <| fun _ ->
              let s, _, _ = cappedSession ()
              let bundle = ReplayVerifier.ofSession "q1" [] None s |> ok "ofSession q1"
              Expect.equal bundle.TrimmedAt (Some 2) "trimmed at the cap"

              let encoded = ReplayVerifier.encode bundle
              Expect.stringContains encoded "\"trimmedAt\":2" "on the wire"
              let decoded = ReplayVerifier.decode encoded |> ok "decode"
              Expect.equal decoded bundle "round-trips"

              Expect.isError
                  (ReplayVerifier.ofSession "q2" [] None s)
                  "a refused request has no finished result to bundle"

              let inputs: ReplayInputs =
                  { Model = cappedModel
                    Subject = analyst
                    AdmitMode = AdmitMode.AdHoc
                    Table = "orders"
                    Operands = []
                    Pipeline = trimmedPipeline
                    Bindings = Bindings.none
                    Dialect = ReferenceDialect.dialect
                    DialectVersion = Some "1.0"
                    Snapshot = held
                    Execute = ReplayVerifier.ofDialectExecutor ReferenceDialect.execute
                    CurrentFingerprint = None
                    ReportedSchema = None
                    Secret = None
                    VerifySignature = None }

              Expect.equal (ReplayVerifier.verify inputs bundle) BundleReplayVerdict.Verified "verified"

              Expect.equal
                  (ReplayVerifier.verify inputs { bundle with TrimmedAt = None })
                  BundleReplayVerdict.ResultMismatch
                  "a bundle hiding the trim does not verify"

              // and a bundle without a trim writes no member
              let plain = drive model (engine model (ref 0))
              let untrimmed = ReplayVerifier.ofSession "q1" [] None plain |> ok "ofSession plain"
              Expect.equal untrimmed.TrimmedAt None "nothing cut"
              Expect.isFalse ((ReplayVerifier.encode untrimmed).Contains "trimmedAt") "absent when nothing was cut" ]

// ---- Phase 110: the recorder, the codec and the session hold an expression to the bounds first (D44) ----

let private deepPredicate =
    RulesTests.deepChain RulesTests.deepLevels (Col "channel")

let private bombPredicate = RulesTests.sharedDag 60 (Col "channel")

/// `f` on the small stack, which must raise `ExprBoundsException`.
let private raisesBound (what: string) (f: unit -> 'a) =
    try
        RulesTests.onSmallStack f |> ignore
        failtestf "%s: answered" what
    with :? ExprBoundsException ->
        ()

let private appliedRule (predicate: ColExpr) : PolicyRule =
    PolicyRule.RowPolicyApplied("orders", "web-only", 1, predicate)

/// A document of the expression `levels` JSON levels deep, built without recursion.
let private notDoc (levels: int) : JVal =
    let mutable v = JObj [ "$type", JStr "col"; "name", JStr "channel" ]

    for _ in 1..levels do
        v <- JObj [ "$type", JStr "not"; "expr", v ]

    v

/// `op`'s document with its member `name` replaced.
let private withMember (name: string) (value: JVal) (op: SessionOp) : JVal =
    match SessionWire.encodeOpJson op with
    | JObj members -> JObj(members |> List.map (fun (k, v) -> if k = name then k, value else k, v))
    | other -> failtestf "an op is an object, got %A" other

let private badStep (what: string) (r: Result<SessionOp, WireError>) =
    match r with
    | Error(WireError.BadExpression(path, detail)) ->
        Expect.stringContains detail "expression bounds" (sprintf "%s: names the bounds" what)
        Expect.isNotEmpty path (sprintf "%s: names where" what)
    | Error other -> failtestf "%s: refused another way: %s" what (ModelWire.describe other)
    | Ok _ -> failtestf "%s: decoded" what

[<Tests>]
let sessionBoundTests =
    testList
        "session expression bounds (D44)"
        [ testCase
              "Recording.redactExpr, redact and redactRules withhold an expression past the bounds whole, on a small stack"
          <| fun _ ->
              for what, e in [ "100000 levels", deepPredicate; "a shared DAG of 2^60 paths", bombPredicate ] do
                  let redacted, n = RulesTests.onSmallStack (fun () -> Recording.redactExpr e)
                  Expect.equal redacted (Param "withheld:1") (what + ": redactExpr: one slot")
                  Expect.equal n 1 (what + ": redactExpr: counted once")

                  let steps, count =
                      RulesTests.onSmallStack (fun () ->
                          Recording.redact [ Filter e; Derive("x", Lit(Int 1)); Derive("y", e) ])

                  Expect.equal
                      steps
                      [ Filter(Param "withheld:1")
                        Derive("x", Param "withheld:2")
                        Derive("y", Param "withheld:3") ]
                      (what + ": redact: each in its place")

                  Expect.equal count 3 (what + ": redact: counted")

                  let rules, after =
                      RulesTests.onSmallStack (fun () -> Recording.redactRules 5 [ appliedRule e ])

                  Expect.equal rules [ appliedRule (Param "withheld:6") ] (what + ": redactRules: continues the count")

                  Expect.equal after 6 (what + ": redactRules: counted")

          testCase "an expression at the ceiling is redacted as before, literal by literal"
          <| fun _ ->
              let e =
                  RulesTests.deepChain (ExprBounds.maxDepth - 2) (Binary(Eq, Col "channel", Lit(Str "web")))

              let redacted, n = Recording.redactExpr e
              Expect.equal n 1 "one literal"
              Expect.equal (ExprBounds.check redacted) (Ok()) "still within the bounds"
              Expect.isFalse (sprintf "%A" redacted |> fun text -> text.Contains "web") "the literal is gone"

          testCase
              "Recording.reads raises ExprBoundsException for an applied predicate past the bounds, on a small stack"
          <| fun _ ->
              for what, e in [ "100000 levels", deepPredicate; "a shared DAG of 2^60 paths", bombPredicate ] do
                  raisesBound what (fun () -> Recording.reads Sample.model [ appliedRule e ])

              Expect.equal
                  (Recording.reads Sample.model [ appliedRule (Binary(Eq, Col "channel", Lit(Str "web"))) ])
                  [ "public" ]
                  "within the bounds it reads the column's classification"

          testCase
              "a request refused for its size is recorded with the expression withheld whole, and the record reads back"
          <| fun _ ->
              let now = clock ()

              let s0 =
                  Session.start
                      actor
                      (modelWith [ "public" ] "public")
                      ReferenceDialect.dialect
                      "1.0"
                      "session-1"
                      "a-secret-the-host-keeps"
                      (now ())
                  |> ok "start"

              for what, e, expected in
                  [ "100000 levels", deepPredicate, ExprBound.Depth ExprBounds.maxDepth
                    "a shared DAG of 2^60 paths", bombPredicate, ExprBound.Nodes ExprBounds.maxNodes ] do
                  let session, verdict =
                      RulesTests.onSmallStack (fun () ->
                          s0
                          |> Session.request "q-big" analyst "orders" [ Filter e ] (now ())
                          |> ok "request")

                  match verdict with
                  | Error(PolicyRefusal.ExpressionTooLarge(ExprSite.Step 1, bound)) ->
                      Expect.equal bound expected (what + ": the ceiling")
                  | other -> failtestf "%s: expected the size refusal, got %A" what (other |> Result.map ignore)

                  match opsOf session |> List.rev |> List.take 2 |> List.rev with
                  | [ SessionOp.Received("q-big", "orders", [ Filter(Param "withheld:1") ], 1, [], _)
                      SessionOp.Refused("q-big", "analyst", "DB-EXPR-BOUND") ] -> ()
                  | other -> failtestf "%s: unexpected records %A" what other

                  let text = RulesTests.onSmallStack (fun () -> SessionWire.write session.Records)

                  match RulesTests.onSmallStack (fun () -> SessionWire.read None text) with
                  | Ok(records, _) -> Expect.equal records session.Records (what + ": reads back the same")
                  | Error f -> failtestf "%s: %s" what (SessionWire.describeFault f)

          testCase
              "every encoder raises ExprBoundsException for a recorded expression past the bounds, on a small stack"
          <| fun _ ->
              let encoders: (string * (SessionOp -> unit)) list =
                  [ "encodeOpJson", SessionWire.encodeOpJson >> ignore
                    "encodeOp", SessionWire.encodeOp >> ignore
                    "streamWitness.Encode", SessionWire.streamWitness.Encode >> ignore ]

              for what, e in [ "100000 levels", deepPredicate; "a shared DAG of 2^60 paths", bombPredicate ] do
                  let received = SessionOp.Received("q", "orders", [ Filter e ], 0, [], "t")
                  let admitted = SessionOp.Admitted("q", "analyst", [], [ appliedRule e ], [], 0, [])
                  let lowered = SessionOp.Lowered("q", 0, [ Derive("x", e) ], 0, None)

                  let operand: OperandRecord =
                      { Name = "o"
                        Table = "orders"
                        Pipeline = [ Filter e ]
                        Redacted = 0 }

                  let withOperand = SessionOp.Received("q", "orders", [], 0, [ operand ], "t")

                  for opName, op in
                      [ "received", received
                        "admitted: a row policy's predicate", admitted
                        "lowered: the suffix", lowered
                        "received: an operand", withOperand ] do
                      for coder, encode in encoders do
                          raisesBound (sprintf "%s, %s, %s" what opName coder) (fun () -> encode op)

          testCase "a recorded step or predicate past the bounds is a typed wire error at every decode entry"
          <| fun _ ->
              let received = SessionOp.Received("q", "orders", [], 0, [], "t")
              let lowered = SessionOp.Lowered("q", 0, [], 0, None)

              let admitted =
                  SessionOp.Admitted("q", "analyst", [], [ appliedRule (Col "channel") ], [], 0, [])

              let step (doc: JVal) =
                  JArr [ JObj [ "$type", JStr "filter"; "pred", doc ] ]

              let shared =
                  let mutable v = JObj [ "$type", JStr "col"; "name", JStr "channel" ]

                  for _ in 1..60 do
                      v <- JObj [ "$type", JStr "and"; "left", v; "right", v ]

                  v

              let rulesDoc (predicate: JVal) =
                  JArr
                      [ JObj
                            [ "$type", JStr "rowPolicyApplied"
                              "table", JStr "orders"
                              "policy", JStr "web-only"
                              "at", JInt 1
                              "predicate", predicate ] ]

              // A document within the ceiling is decoded whole before the expression is held, so one a hundred
              // levels deep needs more than the 256 KiB of the small stack the others run on: it runs on the
              // test's own thread, which is the stack a host decodes on.
              let onStack (small: bool) (f: unit -> 'a) : 'a =
                  if small then RulesTests.onSmallStack f else f ()

              for what, doc, small in
                  [ "100000 levels", notDoc RulesTests.deepLevels, true
                    "a shared document of 2^60 paths", shared, true
                    "a hundred levels, within the text reader's own ceiling", notDoc 100, false ] do
                  onStack small (fun () -> SessionWire.decodeOpJson (withMember "pipeline" (step doc) received))
                  |> badStep (what + ": received pipeline")

                  onStack small (fun () -> SessionWire.decodeOpJson (withMember "suffix" (step doc) lowered))
                  |> badStep (what + ": lowered suffix")

                  onStack small (fun () -> SessionWire.decodeOpJson (withMember "rules" (rulesDoc doc) admitted))
                  |> badStep (what + ": a row policy's predicate")

              // The text entries reach the same walk: a hundred levels is within the text reader's own ceiling.
              let text =
                  Canonical.write Rendering.CrossHost (withMember "pipeline" (step (notDoc 100)) received)

              SessionWire.decodeOp text |> badStep "decodeOp"

              match SessionWire.streamWitness.Decode text with
              | Error said -> Expect.stringContains said "expression bounds" "the witness names the bounds"
              | Ok _ -> failtest "the witness decoded it"

          testCase "a step and a predicate at the ceiling, in the widest form, write and read back the same"
          <| fun _ ->
              // `Case` opens three JSON levels per expression level.
              let mutable e = Col "channel"

              for _ in 2 .. ExprBounds.maxDepth do
                  e <- Case([ Lit(Int 1), Lit(Int 1) ], e)

              Expect.equal (ExprBounds.check e) (Ok()) "the expression sits at the ceiling"

              for op in
                  [ SessionOp.Received("q", "orders", [ Filter e; Derive("x", e) ], 0, [], "t")
                    SessionOp.Admitted("q", "analyst", [], [ appliedRule e ], [ Filter e ], 0, []) ] do
                  Expect.equal (SessionWire.decodeOp (SessionWire.encodeOp op)) (Ok op) "round trip" ]

[<Tests>]
let replayBoundTests =
    testList
        "replay verifier expression bounds (D44)"
        [ testCase "verify holds the pipeline to the bounds through admission, and the bundle codec holds its suffix"
          <| fun _ ->
              let s = drive model (engine model (ref 0))
              let bundle = ReplayVerifier.ofSession "q1" [] None s |> ok "ofSession q1"

              let inputs: ReplayInputs =
                  { Model = model
                    Subject = analyst
                    AdmitMode = AdmitMode.AdHoc
                    Table = "orders"
                    Operands = []
                    Pipeline = publicPipeline 10
                    Bindings = Bindings.none
                    Dialect = ReferenceDialect.dialect
                    DialectVersion = Some "1.0"
                    Snapshot = held
                    Execute = ReplayVerifier.ofDialectExecutor ReferenceDialect.execute
                    CurrentFingerprint = None
                    ReportedSchema = None
                    Secret = None
                    VerifySignature = None }

              for what, e in [ "100000 levels", deepPredicate; "a shared DAG of 2^60 paths", bombPredicate ] do
                  let verdict =
                      RulesTests.onSmallStack (fun () ->
                          ReplayVerifier.verify { inputs with Pipeline = [ Filter e ] } bundle)

                  Expect.equal verdict BundleReplayVerdict.PolicyRefused (what + ": refused by admission, not walked")

                  // The bundle's suffix, as an encoder and as a decoder.
                  let suffixed =
                      { bundle with
                          SplitExplanation =
                              { bundle.SplitExplanation with
                                  Suffix = [ Filter e ] } }

                  raisesBound (what + ": encode") (fun () -> ReplayVerifier.encode suffixed)
                  raisesBound (what + ": encodeJson") (fun () -> ReplayVerifier.encodeJson suffixed)

              let doc (suffix: JVal) =
                  match ReplayVerifier.encodeJson bundle with
                  | JObj members ->
                      JObj(
                          members
                          |> List.map (fun (k, v) ->
                              match k, v with
                              | "splitExplanation", JObj sp ->
                                  k,
                                  JObj(sp |> List.map (fun (sk, sv) -> if sk = "suffix" then sk, suffix else sk, sv))
                              | _ -> k, v)
                      )
                  | other -> failtestf "a bundle is an object, got %A" other

              let step (d: JVal) =
                  JArr [ JObj [ "$type", JStr "filter"; "pred", d ] ]

              match
                  RulesTests.onSmallStack (fun () ->
                      ReplayVerifier.decodeJson (doc (step (notDoc RulesTests.deepLevels))))
              with
              | Error(WireError.BadExpression(path, detail)) ->
                  Expect.stringContains path "splitExplanation.suffix" "names the suffix"
                  Expect.stringContains detail "expression bounds" "names the bounds"
              | other -> failtestf "expected BadExpression, got %A" (other |> Result.map ignore)

              Expect.equal
                  (ReplayVerifier.decodeJson (doc (JArr [])))
                  (Ok
                      { bundle with
                          SplitExplanation =
                              { bundle.SplitExplanation with
                                  Suffix = [] } })
                  "an empty suffix decodes as it is" ]
