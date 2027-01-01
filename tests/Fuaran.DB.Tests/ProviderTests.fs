/// The provider and the fold split (Phase 1900): the placement laws over the reference dialect, their
/// falsifiers, the split's report on worked pipelines, and the statement's freedom from request text.
module Fuaran.DB.Tests.ProviderTests

open System.IO
open System.Text.RegularExpressions
open Expecto
open Fuaran.Core
open Fuaran.Compute
open Fuaran.DB
open Fuaran.DB.Provider
open Fuaran.DB.Dialect
open Fuaran.DB.Conformance

let private seed = 19000
let private iterations = 600

let private model = PlacementLaws.modelOf DecimalType
let private d = ReferenceDialect.dialect

let private lower (pipeline: Transform list) (bindings: Bindings) =
    match FoldSplit.lowerUnchecked model d [] (Ref "orders") pipeline bindings None with
    | Ok l -> l
    | Error r -> failwithf "refused whole: %s" (Refusal.describe r)

let private failed (results: LawResult list) =
    results |> List.filter (fun r -> not r.Passed)

let private census (title: string) (results: LawResult list) =
    printfn "%s: %d law(s), %d held" title (List.length results) (results |> List.filter _.Passed |> List.length)

    for r in results do
        printfn
            "  [%s] %s%s"
            (if r.Passed then "held" else "FAILED")
            r.Law
            (r.Counterexample |> Option.map (fun c -> " -- " + c) |> Option.defaultValue "")

/// The relation with `f` applied at every node, its inputs rewritten first: how a falsifier's engine changes
/// a statement in one place.
let rec private rewrite (f: Relation -> Relation) (r: Relation) : Relation =
    let go = rewrite f

    f (
        match r with
        | Relation.Where(input, p) -> Relation.Where(go input, p)
        | Relation.Select(input, columns) -> Relation.Select(go input, columns)
        | Relation.Derive(input, columns) -> Relation.Derive(go input, columns)
        | Relation.Aggregate(input, keys, aggregates, nonEmpty) ->
            Relation.Aggregate(go input, keys, aggregates, nonEmpty)
        | Relation.Ordered(input, keys, limit, offset) -> Relation.Ordered(go input, keys, limit, offset)
        | Relation.Window(input, fn, reads, partition, order, o) ->
            Relation.Window(go input, fn, reads, partition, order, o)
        | Relation.Join(left, right, kind, on, columns) -> Relation.Join(go left, go right, kind, on, columns)
        | Relation.Scan _ -> r
    )

/// Every identifier the reference dialect quoted in a text.
let private quoted = Regex("\"((?:[^\"]|\"\")*)\"")
let private minted = Regex(@"^[ct][0-9]+$")

/// The text-level reading of the request-text rule, for the reference dialect's spelling: every
/// quoted identifier is a physical identifier of the model or a minted alias, no string literal is
/// written, and every number outside an identifier is a parameter marker's or one of the provider's
/// own constants (the null flag's 1 and 0, `HAVING COUNT(*) > 0`, `SELECT 1`).
let private textOffence (m: ModelNode) (s: Statement) : string option =
    let physicals =
        Model.tables m
        |> List.collect (fun (node, spec) ->
            spec.Physical :: (Model.columns node |> List.map (fun (_, c) -> c.Physical)))
        |> Set.ofList

    let identifiers =
        quoted.Matches s.Text
        |> Seq.map (fun x -> x.Groups[1].Value.Replace("\"\"", "\""))
        |> List.ofSeq

    let outside = quoted.Replace(s.Text, " ")
    let markers = Regex.Replace(outside, @"@p[0-9]+", " ")

    let numbers =
        Regex.Matches(markers, @"[0-9]+")
        |> Seq.map _.Value
        |> Seq.filter (fun n -> n <> "0" && n <> "1")
        |> List.ofSeq

    match
        identifiers
        |> List.tryFind (fun i -> not (Set.contains i physicals) && not (minted.IsMatch i))
    with
    | Some i -> Some(sprintf "quoted identifier '%s' is neither the model's nor minted" i)
    | None ->
        if outside.Contains "'" then
            Some "the text writes a string literal"
        else
            match numbers with
            | n :: _ -> Some(sprintf "the text writes the number %s outside a marker" n)
            | [] -> None

// ---- the seeded steps (DECISIONS.md D23) ----

/// The order headers whose spend and units are present: a clustering refuses a null feature.
let private present =
    Binary(And, Not(IsNull(Col "spend")), Not(IsNull(Col "units")))

/// Each table a seeded step answers, by label and wire tag, drawn from `seed`, over the order headers.
let private seeded (seed: int64) : (string * string * Transform) list =
    let kmeans (output: KMeansOutput) =
        KMeans
            { KMeansSpec.create [ "spend", Col "spend"; "units", Col "units" ] 2 seed with
                Restarts = 2
                Silhouette = true
                Output = output }

    let bootstrap (output: BootstrapOutput) =
        Bootstrap
            { BootstrapSpec.create
                  [ { Name = "mean_spend"
                      Fn = Mean
                      Of = "spend"
                      Weight = None }
                    { Name = "units"
                      Fn = Sum
                      Of = "units"
                      Weight = None } ]
                  25
                  seed with
                GroupBy = [ "store" ]
                Level = Some 0.9
                Output = output }

    [ "kmeans assignments", "kmeans", kmeans KMeansOutput.Assignments
      "kmeans centres", "kmeans", kmeans KMeansOutput.Centres
      "kmeans summary", "kmeans", kmeans KMeansOutput.Summary
      "bootstrap replicates", "bootstrap", bootstrap BootstrapOutput.Replicates
      "bootstrap summary", "bootstrap", bootstrap BootstrapOutput.Summary ]

/// The step with its seed written as the param `seed`.
let private withSeedParam (step: Transform) : Transform =
    match step with
    | KMeans spec -> KMeans { spec with Seed = Slot.Param "seed" }
    | Bootstrap spec -> Bootstrap { spec with Seed = Slot.Param "seed" }
    | other -> other

/// The step over the present order headers in one order, whatever order an engine returns them in:
/// sorted on every column, so two rows the sort cannot tell apart are the same row. A seeded step reads
/// its rows in order, and a statement's rows have none (D23).
let private ordered (step: Transform) : Transform list =
    [ Filter present
      Sort
          [ for c in
                [ "order_key"
                  "customer_key"
                  "order_day"
                  "store"
                  "spend"
                  "units"
                  "first_online"
                  "counts_toward"
                  "staff_gift" ] -> Slot.Lit c, Asc ]
      step
      Limit(Slot.Lit 100, Slot.Lit 0) ]

/// A table as its canonical bytes: what "the same answer" means here.
let private bytesOf (t: Table) : string =
    Canonical.write Rendering.CrossHost (ColumnCodec.encodeJson (Embedded t))

// ---- a table in a named schema (DECISIONS.md D25) ----

/// `dialect`, with each `(physical, name)` stated in the schema `schema`.
let inSchema (schema: string) (tables: (string * string) list) (dialect: Dialect) : Dialect =
    match
        SchemaTables.state
            [ for physical, name in tables ->
                  { Physical = physical
                    Schema = schema
                    Name = name } ]
            dialect
    with
    | Ok d -> d
    | Error why -> failwithf "the statement was refused: %s" why

/// Every kit fixture's statement through a dialect, in fixture order: its id and its text, or its refusal.
let private kitTexts (dialect: Dialect) : (string * string) list =
    [ for f in Fixtures.all ->
          f.Id,
          match Policy.admitWith Fixtures.model Kit.subject f.Operands (Ref f.Source) f.Pipeline with
          | Error r -> "refused by the policy: " + Policy.describe r
          | Ok admitted ->
              match FoldSplit.lower admitted dialect f.Bindings with
              | Ok l -> l.Statement.Text
              | Error r -> "refused: " + Refusal.describe r ]

/// The kit's model with its source fingerprinted by row count and maximum change, over every table.
let private fingerprinted: ModelNode =
    { Fixtures.model with
        Children =
            Fixtures.model.Children
            |> List.map (fun n ->
                match n.Kind with
                | NodeKind.Source s ->
                    { n with
                        Kind =
                            NodeKind.Source
                                { s with
                                    Fingerprint =
                                        Some(
                                            FingerprintMethod.RowCountMaxChange
                                                [ "t:orders", "c:o:at"
                                                  "t:customers", "c:c:id"
                                                  "t:points", "c:p:id"
                                                  "t:readings", "c:r:id"
                                                  "t:words", "c:w:id"
                                                  "t:series", "c:s:id"
                                                  "t:ratios", "c:q:id"
                                                  "t:calendar", "c:k:id"
                                                  "t:wide", "c:i:id"
                                                  "t:anchors", "c:a:n"
                                                  "t:tallies", "c:t:id"
                                                  "t:swings", "c:w2:id"
                                                  "t:spans", "c:sp:id"
                                                  "t:bands", "c:b:id" ]
                                        ) } }
                | _ -> n) }

/// The probe's statements through a dialect, one per fingerprinted table.
let private probeTexts (dialect: Dialect) : string list =
    match Probe.forSource dialect "s:conformance" fingerprinted with
    | Ok(Probe.Tables ps) -> ps |> List.map _.Text
    | other -> failwithf "expected table probes, got %A" other

/// One SHA-256, lowercase hex, over every kit statement's text and every probe's text through a dialect.
let private textDigest (dialect: Dialect) : string =
    (kitTexts dialect |> List.map (fun (id, text) -> id + "\n" + text))
    @ probeTexts dialect
    |> String.concat "\n\n"
    |> System.Text.Encoding.UTF8.GetBytes
    |> System.Security.Cryptography.SHA256.HashData
    |> System.Convert.ToHexStringLower

/// The engine legs' DDL (D25), written as plain text and never through a dialect's quoting: a second schema
/// `sales` holding a table `orders`, and a table of the same name in the engine's default schema, each with
/// its own rows. Both engines read it as written; unquoted, PostgreSQL folds it to lower case.
let schemaLegDdl: string list =
    [ "CREATE SCHEMA sales"
      "CREATE TABLE sales.orders (id int NULL, units int NULL)"
      "INSERT INTO sales.orders (id, units) VALUES (1, 100), (2, 200), (3, 300)"
      "CREATE TABLE orders (id int NULL, units int NULL)"
      "INSERT INTO orders (id, units) VALUES (1, 10), (2, 20)" ]

/// The model over the legs' tables: `sales_orders`, whose physical identifier `sales.orders` the host states
/// in the schema `sales` as `orders`, and `orders`, in the default schema and stated nowhere.
let private schemaLegModel: ModelNode =
    let column (id: string) (physical: string) =
        { Id = id
          Kind = NodeKind.Column(ColumnSpec.create physical physical IntType "public")
          Children = [] }

    let table (id: string) (name: string) (physical: string) =
        { Id = id
          Kind = NodeKind.Table { Name = name; Physical = physical }
          Children = [ column (id + ":id") "id"; column (id + ":units") "units" ] }

    { Id = "m:schemas"
      Kind =
        NodeKind.Model
            { Name = "schemas"
              Classifications = [ "public" ]
              Recordable = [] }
      Children =
        [ { Id = "s:schemas"
            Kind = NodeKind.Source { Name = "schemas"; Fingerprint = None }
            Children =
              [ table "t:sales" "sales_orders" "sales.orders"
                table "t:default" "orders" "orders" ] } ] }

/// `dialect` with the legs' `sales.orders` stated in the schema `sales`.
let schemaLegDialect (dialect: Dialect) : Dialect =
    inSchema "sales" [ "sales.orders", "orders" ] dialect

/// The rows each model table of the legs holds, as `(id, units)`.
let schemaLegRows: (string * Cell list list) list =
    [ "sales_orders", [ [ Int 1; Int 100 ]; [ Int 2; Int 200 ]; [ Int 3; Int 300 ] ]
      "orders", [ [ Int 1; Int 10 ]; [ Int 2; Int 20 ] ] ]

/// The model table `source` of the legs read through `dialect` by `execute`: a filtered scan, its rows in
/// `id` order.
let schemaLegRead
    (dialect: Dialect)
    (execute: Statement -> Result<Cell list list, string>)
    (source: string)
    : Result<Cell list list, string> =
    match
        FoldSplit.lowerUnchecked
            schemaLegModel
            dialect
            []
            (Ref source)
            [ Filter(Binary(Gt, Col "units", Lit(Int 0))) ]
            Bindings.none
            None
    with
    | Error r -> Error(Refusal.describe r)
    | Ok l -> execute l.Statement |> Result.map (List.sortBy (fun row -> sprintf "%A" row))

/// The legs' checks, given an engine's executor (D25): each table read through the stated dialect is its own
/// rows, the default schema's included, and the stated table read through the dialect as shipped is refused
/// by the engine, as it was at 0.6.0. Answers a line per check for the run's record.
let schemaLegChecks (dialect: Dialect) (execute: Statement -> Result<Cell list list, string>) : string list =
    let stated = schemaLegDialect dialect

    [ for source, rows in schemaLegRows do
          Expect.equal (schemaLegRead stated execute source) (Ok rows) (source + ", read through the stated dialect")
          yield sprintf "%s read as %d row(s) through the stated dialect" source (List.length rows)

      match schemaLegRead dialect execute "sales_orders" with
      | Error why -> yield "sales.orders as one identifier, as at 0.6.0, refused by the engine: " + why
      | Ok rows -> failtestf "the engine read the one-identifier name as %A" rows ]

[<Tests>]
let tests =
    testList
        "provider"
        [ testCase "the placement laws hold over the reference dialect, with every refusal, verb and side reached"
          <| fun _ ->
              let results = PlacementLaws.laws d ReferenceDialect.execute seed iterations
              census "PlacementLaws (reference dialect)" results
              Expect.isEmpty (failed results) "every placement law holds"

          testCase "the window laws hold over the reference dialect, reaching lowered and refused windows (D39)"
          <| fun _ ->
              let results = PlacementLaws.windowLaws d ReferenceDialect.execute seed iterations
              census "the window laws (reference dialect)" results
              Expect.isEmpty (failed results) "every window law holds"

          testCase "the window laws hold through every shipped dialect's lowering, over the reference engine"
          <| fun _ ->
              for dialect in [ SqlServer.dialect; PostgreSql.dialect; DuckDb.dialect ] do
                  let results =
                      PlacementLaws.windowLaws dialect ReferenceDialect.execute seed iterations

                  census (sprintf "the window laws (%s, reference engine)" dialect.Name) results
                  Expect.isEmpty (failed results) (dialect.Name + ": every window law holds")

          testCase "the quotient law holds over the reference dialect and every shipped dialect's lowering (D41)"
          <| fun _ ->
              for dialect in [ d; SqlServer.dialect; PostgreSql.dialect; DuckDb.dialect ] do
                  let results =
                      PlacementLaws.quotientLaws dialect ReferenceDialect.execute seed iterations

                  census (sprintf "the quotient law (%s, reference engine)" dialect.Name) results
                  Expect.isEmpty (failed results) (dialect.Name + ": the quotient law holds")

          testCase
              "the int sum laws hold over the reference dialect and every shipped dialect's lowering, capped and not (D47)"
          <| fun _ ->
              for dialect in [ d; SqlServer.dialect; PostgreSql.dialect; DuckDb.dialect ] do
                  let results =
                      PlacementLaws.intSumLaws dialect ReferenceDialect.execute seed iterations

                  census (sprintf "the int sum laws (%s, reference engine)" dialect.Name) results
                  Expect.isEmpty (failed results) (dialect.Name + ": every int sum law holds")

          testCase "the quotient law goes red over an engine that rounds under another mode (its falsifier)"
          <| fun _ ->
              let other (mode: RoundingMode) =
                  match mode with
                  | RoundingMode.HalfUp -> RoundingMode.HalfDown
                  | _ -> RoundingMode.HalfUp

              let rec scalar (x: Scalar) =
                  match x with
                  | Scalar.Rounding(Construct.Rounding(mode, scale, operands, places), xs) ->
                      Scalar.Rounding(Construct.Rounding(other mode, scale, operands, places), List.map scalar xs)
                  | Scalar.Operator(op, a, b) -> Scalar.Operator(op, scalar a, scalar b)
                  | _ -> x

              let reround =
                  rewrite (fun r ->
                      match r with
                      | Relation.Derive(input, columns) ->
                          Relation.Derive(input, columns |> List.map (fun (x, o) -> scalar x, o))
                      | Relation.Where(input, p) -> Relation.Where(input, scalar p)
                      | other -> other)

              let rounder: PlacementLaws.Executor =
                  fun statement tables ->
                      ReferenceDialect.execute
                          { statement with
                              Form = reround statement.Form }
                          tables

              let results = PlacementLaws.quotientLaws d rounder seed iterations
              Expect.isFalse (results |> List.head |> _.Passed) "a quotient rounded under another mode is caught"

          testCase
              "the window parity law goes red over an engine that orders a window's keys the other way (its falsifier)"
          <| fun _ ->
              let flip (s: Statement) =
                  let other (dir: SortDir) = if dir = Asc then Desc else Asc

                  let go =
                      rewrite (fun r ->
                          match r with
                          | Relation.Window(input, fn, reads, partition, order, o) ->
                              Relation.Window(
                                  input,
                                  fn,
                                  reads,
                                  partition,
                                  order |> List.map (fun (k, dir) -> k, other dir),
                                  o
                              )
                          | r -> r)

                  { s with Form = go s.Form }

              let backwards: PlacementLaws.Executor =
                  fun statement tables -> ReferenceDialect.execute (flip statement) tables

              let results = PlacementLaws.windowLaws d backwards seed iterations
              Expect.isFalse (results |> List.head |> _.Passed) "a window ordered the other way is caught"

          testCase
              "the tie law goes red over a lowering that takes a window's order for total when it is not (its falsifier)"
          <| fun _ ->
              // The window over the sampled orders by their channel: many rows share one. Its statement,
              // built by hand as a lowering that skipped the order rule would build it, is caught by the
              // rows its input returns.
              let total =
                  lower
                      [ GroupBy(
                            [ "s" ],
                            [ { Name = "n"
                                Fn = Count
                                Of = "id"
                                Weight = None } ]
                        )
                        Window
                            { PartitionBy = []
                              OrderBy = [ "s", Asc ]
                              Fn = RowNumber
                              Of = "s"
                              As = "pos" } ]
                      Bindings.none

              let rec ungroup (r: Relation) =
                  match r with
                  | Relation.Window(Relation.Aggregate(input, keys, _, _), fn, reads, partition, order, o) ->
                      Relation.Window(Relation.Select(input, keys), fn, reads, partition, order, o)
                  | Relation.Window(input, fn, reads, partition, order, o) ->
                      Relation.Window(ungroup input, fn, reads, partition, order, o)
                  | Relation.Select(input, columns) -> Relation.Select(ungroup input, columns)
                  | other -> other

              let untotal =
                  { total.Statement with
                      Form = ungroup total.Statement.Form }

              let tables =
                  PlacementLaws.sample seed 40
                  |> List.map (fun c -> PlacementLaws.physicalTables c.Model c.Tables)

              for t in tables do
                  Expect.isNone
                      (PlacementLaws.tiedWindow d ReferenceDialect.execute total.Statement t)
                      "a window ordered by a grouping's keys never ties"

              let caught =
                  tables
                  |> List.choose (PlacementLaws.tiedWindow d ReferenceDialect.execute untotal)

              Expect.isNonEmpty caught "a window ordered by a column rows share is caught"
              Expect.stringContains (List.head caught) "tie on its partition and order" "the rows that tie are named"

          testCase "a window over a grouping's keys lowers whole: no suffix, no boundary (D39)"
          <| fun _ ->
              for fn in
                  [ RowNumber
                    Lag
                    Lead
                    CumulSum
                    RollingSum
                    CumulMax
                    CumulMin
                    DenseRank
                    CompetitionRank ] do
                  let l =
                      lower
                          [ GroupBy(
                                [ "fk" ],
                                [ { Name = "t"
                                    Fn = Sum
                                    Of = "amt"
                                    Weight = None } ]
                            )
                            Window
                                { PartitionBy = []
                                  OrderBy = [ "fk", Desc ]
                                  Fn = fn
                                  Of = "t"
                                  As = "w" } ]
                          Bindings.none

                  Expect.isEmpty l.Suffix (sprintf "%A: nothing is left to run locally" fn)
                  Expect.isNone l.Split.Boundary (sprintf "%A: no boundary" fn)

                  match l.Statement.Form with
                  | Relation.Window(Relation.Aggregate _, f, _, [], [ _, Desc ], _) -> Expect.equal f fn "the function"
                  | other -> failtestf "%A: not a window over the grouping: %A" fn other

          testCase "a window the provider does not lower is refused by name and reason, never as an unlowered verb"
          <| fun _ ->
              let win fn order over =
                  Window
                      { PartitionBy = [ "s" ]
                        OrderBy = order
                        Fn = fn
                        Of = over
                        As = "w" }

              let refused =
                  [ [ win RowNumber [ "d", Asc ] "id" ], "rowNumber", "not shown total"
                    [ win (NTile 4) [ "id", Asc ] "id" ], "ntile", "bucket count"
                    [ win CumulSum [ "amt", Asc ] "amt" ], "cumulSum", "not shown total" ]

              for pipeline, name, why in refused do
                  let l = lower pipeline Bindings.none

                  match l.Split.Boundary with
                  | Some(Refusal.WindowNotLowered(1, fn, reason) as r) ->
                      Expect.equal (Refusal.windowName fn) name "the function, by name"
                      Expect.stringContains reason why "the reason"
                      Expect.stringContains (Refusal.describe r) name "the description names the function"
                      Expect.equal (Refusal.tag r) "windowNotLowered" "the tag"
                  | other -> failtestf "%s: %A" name other

                  Expect.equal (List.length l.Suffix) 1 (name + ": the window runs locally")

              // A rank reads no tie: it lowers over any order.
              let ranked = lower [ win CompetitionRank [ "d", Asc ] "id" ] Bindings.none
              Expect.isEmpty ranked.Suffix "a rank lowers over an order rows share"

          testCase "a window's function is refused by the dialect where its engine answers otherwise"
          <| fun _ ->
              let call fn reads partition order =
                  Construct.Window(fn, reads, partition, order)

              for dialect in [ SqlServer.dialect; PostgreSql.dialect; DuckDb.dialect ] do
                  let admits c = dialect.Refuses c = None

                  Expect.isTrue
                      (admits (call RowNumber None [ IntType ] [ IntType, Asc ]))
                      (dialect.Name + ": row number")

                  Expect.isTrue
                      (admits (call CumulSum (Some DecimalType) [] [ DateType, Asc ]))
                      (dialect.Name + ": decimal running total")

                  Expect.isFalse
                      (admits (call CumulSum (Some IntType) [] [ IntType, Asc ]))
                      (dialect.Name + ": integer running total")

                  Expect.isFalse
                      (admits (call RollingMean (Some DecimalType) [] [ IntType, Asc ]))
                      (dialect.Name + ": rolling mean")

                  Expect.isFalse (admits (call RowNumber None [] [ StringType, Asc ])) (dialect.Name + ": string order")

              Expect.isFalse
                  (SqlServer.dialect.Refuses(call RowNumber None [ StringType ] [ IntType, Asc ]) = None)
                  "SQL Server: a string partition, under the column's collation"

              Expect.isTrue
                  (DuckDb.dialect.Refuses(call RowNumber None [ StringType ] [ IntType, Asc ]) = None)
                  "DuckDB: a string partition, compared as bytes"

          testCase "a repeated output name is refused by the lowering and by the reference alike"
          <| fun _ ->
              // The two samples that reach `repeatedName` in the placement laws. The reference has
              // refused both since compute 0.41.0 (its D35); the lowering refuses them by name, so
              // the boundary falls at the step and the suffix meets the reference's own refusal.
              let pipelines =
                  [ [ Project [ "id", "req_x"; "s", "req_x" ] ], "req_x"
                    [ GroupBy(
                          [ "s" ],
                          [ { Name = "s"
                              Fn = Count
                              Of = "id"
                              Weight = None } ]
                      ) ],
                    "s" ]

              let case0 = PlacementLaws.sample seed 1 |> List.head

              for pipeline, name in pipelines do
                  match FoldSplit.lowerUnchecked model d [] (Ref "orders") pipeline Bindings.none None with
                  | Ok l ->
                      match l.Split.Boundary with
                      | Some(Refusal.RepeatedName(_, n)) -> Expect.equal n name "the lowering names the column"
                      | other -> failtestf "%A: the lowering placed no repeated-name boundary: %A" pipeline other
                  | Error(Refusal.RepeatedName(_, n)) -> Expect.equal n name "the lowering names the column"
                  | Error r -> failtestf "%A: the lowering refused otherwise: %s" pipeline (Refusal.describe r)

                  let c =
                      { case0 with
                          Source = Ref "orders"
                          Pipeline = pipeline
                          Bindings = Bindings.none }

                  match PlacementLaws.reference c with
                  | Error(TypeError msg) -> Expect.stringContains msg name "the reference names the column"
                  | other -> failtestf "%A: the reference did not refuse it: %A" pipeline other

          testCase "the parity law goes red over an engine that orders nulls first (its falsifier)"
          <| fun _ ->
              let results =
                  PlacementLaws.laws
                      d
                      (ReferenceDialect.executeAs
                          { ReferenceDialect.right with
                              NullsFirst = true })
                      seed
                      iterations

              Expect.isFalse (results |> List.head |> _.Passed) "nulls-first ordering is caught"

          testCase
              "the parity law goes red over an engine that answers a keyless aggregate over nothing (its falsifier)"
          <| fun _ ->
              let results =
                  PlacementLaws.laws
                      d
                      (ReferenceDialect.executeAs
                          { ReferenceDialect.right with
                              KeylessAlwaysRow = true })
                      seed
                      iterations

              Expect.isFalse (results |> List.head |> _.Passed) "the missing HAVING is caught"

          testCase "the derived-key law goes red over an engine that computes a derived column wrongly (its falsifier)"
          <| fun _ ->
              // An engine whose CASE takes the branch whose condition fails, and whose COALESCE reads its
              // arms from the last: each computed column keeps its type and changes its values.
              let rec wrong (s: Scalar) : Scalar =
                  match s with
                  | Scalar.Case(cases, otherwise) ->
                      Scalar.Case(cases |> List.map (fun (w, t) -> Scalar.Not w, t), otherwise)
                  | Scalar.Coalesce xs -> Scalar.Coalesce(List.rev xs)
                  | other -> other

              let skew =
                  rewrite (fun r ->
                      match r with
                      | Relation.Derive(input, columns) ->
                          Relation.Derive(input, columns |> List.map (fun (s, o) -> wrong s, o))
                      | other -> other)

              let skewed: PlacementLaws.Executor =
                  fun statement tables ->
                      ReferenceDialect.execute
                          { statement with
                              Form = skew statement.Form }
                          tables

              // A derived key is one draw among many, so the falsifier reads a longer sample than the laws.
              let results = PlacementLaws.laws d skewed seed (iterations * 3)

              let law =
                  results
                  |> List.find (fun r -> r.Law.StartsWith "a grouping keyed by a column a lowered derive computed")

              Expect.isFalse law.Passed "a derived key computed wrongly is caught"

          testCase "a pipeline carrying a pivot lowers its prefix, leaves the pivot local, and explain says so"
          <| fun _ ->
              let pipeline =
                  [ Filter(Binary(Gt, Col "id", Lit(Int 0)))
                    GroupBy(
                        [ "b"; "s" ],
                        [ { Name = "n"
                            Fn = Count
                            Of = "id"
                            Weight = None } ]
                    )
                    Pivot
                        { Index = [ "b" ]
                          On = "s"
                          Values = "n"
                          Agg = Sum } ]

              let l = lower pipeline Bindings.none
              // The planner prunes the columns the grouping does not read, so the planned pipeline
              // carries a projection the written one does not.
              let planned = List.length l.Split.Plan.Planned
              Expect.equal l.Split.Lowered (planned - 1) "every planned step before the pivot lowers"
              Expect.equal l.Split.Boundary (Some(Refusal.PivotNeverLowers planned)) "the pivot places the boundary"
              Expect.equal l.Suffix [ List.last pipeline ] "the pivot alone is the suffix"
              let said = FoldSplit.describe l.Split |> String.concat "\n"
              Expect.stringContains said "pivot, which never lowers" "explain names the rule"

              Expect.stringContains
                  said
                  (sprintf "steps 1 to %d of %d lower" (planned - 1) planned)
                  "explain names the prefix"

          testCase "the planner runs first: a filter it moves ahead of a sort lowers with the page"
          <| fun _ ->
              let pipeline =
                  [ Transform.sortBy [ "id", Asc ]
                    Filter(Binary(Gt, Col "id", Lit(Int 1)))
                    Transform.limit 2 0 ]

              let l = lower pipeline Bindings.none
              Expect.isNonEmpty l.Split.Plan.Applied "the planner rewrote"
              Expect.equal l.Split.Lowered 3 "every planned step lowers"
              Expect.isNone l.Split.Boundary "nothing runs locally"

          testCase "a roll-up keyed by derived columns lowers to one statement, and explain names each derive"
          <| fun _ ->
              // The first consumer's shape (DECISIONS.md D15): a filter, a band, a flag read as a type,
              // a default, then a grouping on the three with a sum and a distinct count.
              let pipeline =
                  [ Filter(Binary(Gt, Col "id", Lit(Int 0)))
                    Derive(
                        "band",
                        Case(
                            [ Binary(Ge, Col "fk", Lit(Int 3)), Lit(Str "zq-high")
                              Binary(Ge, Col "fk", Lit(Int 2)), Lit(Str "zq-mid") ],
                            Lit(Str "zq-low")
                        )
                    )
                    Derive("shopper", Case([ Col "b", Lit(Str "zq-new") ], Lit(Str "zq-returning")))
                    Derive("channel", Coalesce [ Col "s"; Lit(Str "zq-unknown") ])
                    Derive("stated", Case([ IsNull(Col "amt"), Lit(Int 0) ], Lit(Int 1)))
                    GroupBy(
                        [ "band"; "shopper"; "channel" ],
                        [ { Name = "spend"
                            Fn = Sum
                            Of = "amt"
                            Weight = None }
                          { Name = "orders"
                            Fn = CountDistinct
                            Of = "id"
                            Weight = None }
                          { Name = "stating"
                            Fn = Sum
                            Of = "stated"
                            Weight = None } ]
                    ) ]

              let l = lower pipeline Bindings.none
              Expect.isNone l.Split.Boundary "every planned step lowers"
              Expect.isEmpty l.Suffix "nothing runs locally"

              Expect.equal
                  (FoldSplit.derived l.Split |> List.map snd)
                  [ "band"; "shopper"; "channel"; "stated" ]
                  "explain reports each derive that lowered"

              let said = FoldSplit.describe l.Split |> String.concat "\n"
              Expect.stringContains said "derives the column 'band' in the statement" "describe says it"
              Expect.isFalse (l.Statement.Text.Contains "zq-") "every literal is a parameter"
              Expect.isNone (textOffence model l.Statement) "no request text"

              Expect.equal
                  (Relation.parameters l.Statement.Form)
                  (List.init (List.length l.Statement.Parameters) id)
                  "the parameters are referenced once each, in the order the text renders them"

              Expect.equal
                  (l.Statement.Columns |> List.map (fun o -> o.Name, o.Type))
                  [ "band", StringType
                    "shopper", StringType
                    "channel", StringType
                    "spend", DecimalType
                    "orders", IntType
                    "stating", IntType ]
                  "the result schema, in the pipeline's names"

          testCase "the count law goes red over an engine whose COUNT counts nulls (its falsifier)"
          <| fun _ ->
              let results =
                  PlacementLaws.laws
                      d
                      (ReferenceDialect.executeAs
                          { ReferenceDialect.right with
                              CountsNulls = true })
                      seed
                      iterations

              let law =
                  results
                  |> List.find (fun r -> r.Law.StartsWith "a lowered Count equals the reference's")

              Expect.isFalse law.Passed "a null counted as a value is caught"

          testCase "the grouped-operand law goes red over an engine whose join matches a null key (its falsifier)"
          <| fun _ ->
              // A grouped operand holds one row for the null key, and a left row with a null key must not
              // meet it: an engine that matches the two is caught by the operand law itself.
              let results =
                  PlacementLaws.laws
                      d
                      (ReferenceDialect.executeAs
                          { ReferenceDialect.right with
                              NullKeysMatch = true })
                      seed
                      iterations

              let law =
                  results
                  |> List.find (fun r -> r.Law.StartsWith "a join to a grouped operand on the relation's keys")

              Expect.isFalse law.Passed "a null key matched is caught"

          testCase
              "the first consumer's attribution pipeline lowers to one statement with an empty local suffix, and equals the reference"
          <| fun _ ->
              // Each order left-joined to one attribution row per order (touches grouped on the order key,
              // the most of each field), then rolled up by the attributed value with a sum and a distinct
              // count (DECISIONS.md D16). A filter with a bound value on each side orders the parameters.
              let attribution: Operand =
                  { Name = "attribution"
                    Table = "touches"
                    Pipeline =
                      [ Filter(Binary(Gt, Col "w", Param "p_floor"))
                        GroupBy(
                            [ "ref" ],
                            [ { Name = "weight"
                                Fn = Max
                                Of = "w"
                                Weight = None } ]
                        ) ] }

              let pipeline =
                  [ Filter(Binary(Ne, Col "s", Param "p_s"))
                    Join(Ref "attribution", [ "id", "ref" ], Left)
                    GroupBy(
                        [ "weight" ],
                        [ { Name = "spend"
                            Fn = Sum
                            Of = "amt"
                            Weight = None }
                          { Name = "customers"
                            Fn = CountDistinct
                            Of = "fk"
                            Weight = None } ]
                    ) ]

              let bindings =
                  { Bindings.none with
                      Params = Map.ofList [ "p_floor", Float 0.5; "p_s", Str "zq-a" ] }

              match FoldSplit.lowerUnchecked model d [ attribution ] (Ref "orders") pipeline bindings None with
              | Error r -> failtestf "refused whole: %s" (Refusal.describe r)
              | Ok l ->
                  Expect.isNone l.Split.Boundary "every planned step lowers"
                  Expect.isEmpty l.Suffix "nothing runs locally"

                  Expect.equal
                      (FoldSplit.joinedOperands l.Split |> List.map (fun (_, o) -> o.Name))
                      [ "attribution" ]
                      "explain names the operand joined"

                  Expect.stringContains
                      (FoldSplit.describe l.Split |> String.concat "\n")
                      "joins the grouped operand 'attribution' as a derived table"
                      "describe says it"

                  Expect.isNone (textOffence model l.Statement) "no request text"

                  Expect.equal
                      (Relation.parameters l.Statement.Form)
                      (List.init (List.length l.Statement.Parameters) id)
                      "the parameters are referenced once each, in the order the text renders them"

                  Expect.equal
                      (l.Statement.Parameters |> List.map _.Value)
                      [ Str "zq-a"; Float 0.5 ]
                      "the left side's parameters render first, the operand's after them"

                  let c =
                      { (PlacementLaws.sample seed 1 |> List.head) with
                          Source = Ref "orders"
                          Pipeline = pipeline
                          Operands = [ attribution ]
                          Bindings = bindings }

                  match PlacementLaws.placed ReferenceDialect.execute c l with
                  | PlacementLaws.Answered answer ->
                      Expect.equal answer (PlacementLaws.reference c) "the placement equals the reference"
                  | other -> failtestf "%A" other

          testCase "a grouped operand not grouped on exactly the join's keys places the boundary, by name"
          <| fun _ ->
              let operand (steps: Transform list) : Operand =
                  { Name = "touch"
                    Table = "touches"
                    Pipeline = steps }

              let count =
                  { Name = "n"
                    Fn = Count
                    Of = "w"
                    Weight = None }

              let boundaryOf (o: Operand) =
                  match
                      FoldSplit.lowerUnchecked
                          model
                          d
                          [ o ]
                          (Ref "orders")
                          [ Join(Ref "touch", [ "id", "ref" ], Left) ]
                          Bindings.none
                          None
                  with
                  | Ok l -> l.Split.Boundary
                  | Error r -> failtestf "refused whole: %s" (Refusal.describe r)

              for steps, said in
                  [ [ GroupBy([ "ref"; "w" ], [ count ]) ], "could fan out"
                    [ Filter(Not(IsNull(Col "w"))) ], "does not end in a grouping"
                    [ GroupBy([ "ref" ], [ count ]); Derive("m", Col "n") ], "after its last grouping"
                    [ GroupBy([ "ref" ], [ { count with Fn = Median } ]) ], "does not lower"
                    [ Join(Ref "orders", [ "ref", "id" ], Inner); GroupBy([ "ref" ], [ count ]) ], "second source" ] do
                  match boundaryOf (operand steps) with
                  | Some(Refusal.OperandNotLowered(1, "touch", why) as r) ->
                      Expect.stringContains why said (sprintf "%A" steps)
                      Expect.stringContains (Refusal.describe r) "grouped operand 'touch'" "describe names the operand"
                  | other -> failtestf "%A placed %A" steps other

              Expect.isNone (boundaryOf (operand [ GroupBy([ "ref" ], [ count ]) ])) "grouped on the key, it lowers"

          testCase "a derive whose type the schema does not decide places the boundary as it did before"
          <| fun _ ->
              let pipeline =
                  [ Filter(Binary(Gt, Col "id", Lit(Int 0)))
                    Derive("mixed", Case([ Col "b", Lit(Int 1) ], Lit(Str "zq-one"))) ]

              let l = lower pipeline Bindings.none
              let at = List.length l.Split.Plan.Planned
              Expect.equal l.Split.Boundary (Some(Refusal.VerbNotLowered(at, "derive"))) "the refusal it had"
              Expect.isEmpty (FoldSplit.derived l.Split) "no derive lowered"

              Expect.stringContains
                  (FoldSplit.describe l.Split |> String.concat "\n")
                  "a derive whose column type the schema does not decide"
                  "describe names the rule"

          testCase "a cast lowers only along the pairs the subset admits, and a derive in place keeps its position"
          <| fun _ ->
              let boundary (e: ColExpr) =
                  (lower [ Derive("x", e) ] Bindings.none).Split.Boundary

              Expect.isNone (boundary (Cast(FloatType, Col "fk"))) "an int to a float lowers"
              Expect.isNone (boundary (Cast(IntType, Col "b"))) "a bool to an int lowers"
              Expect.isNone (boundary (Cast(StringType, Lit Null))) "a typed null lowers as a parameter"
              Expect.isNone (boundary (Cast(IntType, Col "id"))) "a cast to the operand's own type lowers"

              Expect.equal
                  (boundary (Cast(StringType, Col "fk")))
                  (Some(Refusal.ConstructExcluded(1, Construct.Cast StringType)))
                  "a number formatted as text stays local"

              Expect.equal
                  (boundary (Cast(IntType, Col "amt")))
                  (Some(Refusal.ConstructExcluded(1, Construct.Cast IntType)))
                  "a decimal truncated to an int stays local"

              let l =
                  lower [ Derive("s", Coalesce [ Col "s"; Lit(Str "zq-none") ]) ] Bindings.none

              Expect.equal
                  (l.Statement.Columns |> List.map _.Name)
                  [ "id"; "fk"; "amt"; "s"; "b"; "d"; "big" ]
                  "a derive over a carried name replaces it in place"

          testCase
              "an exact quotient lowers to the rounding it names, and stays local where the reference refuses it (D41)"
          <| fun _ ->
              let r scale =
                  { Scale = scale
                    Mode = RoundingMode.HalfDown }

              let boundary (e: ColExpr) (bindings: Bindings) =
                  (lower [ Derive("x", e) ] bindings).Split.Boundary

              let twelve = Lit(Cell.decimal "0.000000000125" |> Option.get)

              Expect.isNone
                  (boundary (Quotient(Col "amt", Col "fk", r (Slot.Lit 2))) Bindings.none)
                  "a decimal over an int"

              Expect.isNone (boundary (Rounded(Col "big", r (Slot.Lit 0))) Bindings.none) "an int rounded alone"

              Expect.isNone
                  (boundary
                      (Quotient(Col "amt", Col "fk", r (Slot.Param "p_s")))
                      { Bindings.none with
                          Params = Map.ofList [ "p_s", Int 3 ] })
                  "a scale bound before lowering"

              Expect.equal
                  (boundary (Quotient(Col "amt", Col "fk", r (Slot.Param "p_s"))) Bindings.none)
                  (Some(Refusal.UnboundParam(1, "p_s")))
                  "an unbound scale is named"

              Expect.equal
                  (boundary (Quotient(Col "amt", Col "s", r (Slot.Lit 2))) Bindings.none)
                  (Some(
                      Refusal.ConstructExcluded(
                          1,
                          Construct.Rounding(RoundingMode.HalfDown, 2, [ DecimalType; StringType ], 0)
                      )
                  ))
                  "an operand the reference refuses by type stays local"

              Expect.equal
                  (boundary (Quotient(Col "amt", Col "fk", r (Slot.Lit 1001))) Bindings.none)
                  (Some(
                      Refusal.ConstructExcluded(
                          1,
                          Construct.Rounding(RoundingMode.HalfDown, 1001, [ DecimalType; IntType ], 0)
                      )
                  ))
                  "a scale past the reference's thousand stays local"

              let l =
                  lower
                      [ Derive("x", Quotient(Binary(Add, Col "amt", twelve), Col "fk", r (Slot.Lit 2))) ]
                      Bindings.none

              Expect.isNone l.Split.Boundary "a compound operand lowers"

              let rec roundings (x: Scalar) =
                  match x with
                  | Scalar.Rounding(c, xs) -> c :: List.collect roundings xs
                  | _ -> []

              let rec derived (r: Relation) =
                  match r with
                  | Relation.Derive(input, columns) -> (columns |> List.map (fun (x, o) -> x, o.Name)) @ derived input
                  | Relation.Select(input, _)
                  | Relation.Where(input, _) -> derived input
                  | _ -> []

              let columns = derived l.Statement.Form

              Expect.equal
                  (columns |> List.collect (fst >> roundings) |> List.length)
                  1
                  "one quotient, over the bound operand"

              // The dialect is asked before the operand is bound, so the places written anywhere beneath the
              // quotient reach it: DuckDB, which reads a decimal at ten, refuses twelve by name.
              match
                  FoldSplit.lowerUnchecked
                      model
                      DuckDb.dialect
                      []
                      (Ref "orders")
                      [ Derive("x", Quotient(Binary(Add, Col "amt", twelve), Col "fk", r (Slot.Lit 2))) ]
                      Bindings.none
                      None
              with
              | Ok duck ->
                  match duck.Split.Boundary with
                  | Some(Refusal.DialectRefuses(1, c, _)) ->
                      Expect.equal
                          c
                          (Construct.Rounding(RoundingMode.HalfDown, 2, [ DecimalType; IntType ], 12))
                          "the construct carries the mode, the scale, the operands' types and the written places"
                  | other -> failtestf "DuckDB lowered a twelve-place operand: %A" other
              | Error why -> failtestf "refused whole: %s" (Refusal.describe why)

              Expect.isTrue
                  (columns
                   |> List.exists (fun (x, name) ->
                       name.StartsWith "__cse"
                       && (match x with
                           | Scalar.Operator(Add, _, _) -> true
                           | _ -> false)))
                  "the compound dividend is computed once, before the quotient reads it"

          testCase "a curve whose knots are a parameter stays local: unbound by its name, bound or not as a curve"
          <| fun _ ->
              let boundary (lists: Map<string, Cell list>) =
                  let curve = InterpolateParam(Col "fk", "k", InterpKind.Linear, InterpOutside.Clamp)

                  (lower [ Derive("x", curve) ] { Bindings.none with Lists = lists }).Split.Boundary

              Expect.equal (boundary Map.empty) (Some(Refusal.UnboundParam(1, "k"))) "an unbound knot list"

              Expect.equal
                  (boundary (Map.ofList [ "k", [ Int 0; Int 0; Int 10; Int 1 ] ]))
                  (Some(Refusal.ConstructExcluded(1, Construct.Interpolation)))
                  "knots bound as a curve"

              Expect.equal
                  (boundary (Map.ofList [ "k", [ Str "zq-a"; Str "zq-b" ] ]))
                  (Some(Refusal.ConstructExcluded(1, Construct.Interpolation)))
                  "cells that are no knots"

          testCase "a clock lowers only when pinned, and then as a parameter"
          <| fun _ ->
              let pipeline = [ Filter(Binary(Le, Col "d", Now NowGrain.Date)) ]
              let unpinned = lower pipeline Bindings.none

              Expect.equal
                  unpinned.Split.Boundary
                  (Some(Refusal.UnpinnedClock(1, NowGrain.Date)))
                  "an unpinned clock places the boundary"

              let pinned =
                  lower
                      pipeline
                      { Bindings.none with
                          Clock = Some PlacementLaws.clock }

              Expect.isNone pinned.Split.Boundary "a pinned clock lowers"

              Expect.equal
                  (pinned.Statement.Parameters |> List.map (fun p -> p.Value, p.Type))
                  [ Date "2026-06-02", DateType ]
                  "the reading is a typed parameter"

          testCase "values bind as typed parameters, a null typed by what it is compared with, a page clamped"
          <| fun _ ->
              let pipeline =
                  [ Filter(Binary(And, Binary(Eq, Col "s", Param "p"), Not(Binary(Eq, Col "fk", Lit Null))))
                    Filter(InParam(Col "s", "set"))
                    Sort [ Slot.Param "col", Desc ]
                    Limit(Slot.Lit -3, Slot.Lit 1) ]

              let bindings =
                  { Bindings.none with
                      Params = Map.ofList [ "p", Str "zq-a"; "col", Str "amt" ]
                      Lists = Map.ofList [ "set", [ Str "zq-a"; Str "zq-b" ] ] }

              let l = lower pipeline bindings
              Expect.isNone l.Split.Boundary "every step lowers"

              Expect.equal
                  (l.Statement.Parameters |> List.map (fun p -> p.Value, p.Type))
                  [ Str "zq-a", StringType
                    Null, IntType
                    Str "zq-a", StringType
                    Str "zq-b", StringType
                    Int 0, IntType
                    Int 1, IntType ]
                  "each value in marker order, with its type"

          testCase "the statement renders as nested selects over physical identifiers and minted aliases"
          <| fun _ ->
              let l =
                  lower
                      [ Filter(Binary(Gt, Col "id", Lit(Int 2)))
                        Join(Ref "customers", [ "fk", "id" ], Inner)
                        GroupBy(
                            [ "name" ],
                            [ { Name = "total"
                                Fn = Sum
                                Of = "amt"
                                Weight = None } ]
                        ) ]
                      Bindings.none

              Expect.equal
                  l.Statement.Text
                  ("SELECT \"c9\" AS \"c9\", SUM(\"c3\") AS \"c11\" FROM (SELECT \"t2\".\"c1\" AS \"c1\", "
                   + "\"t2\".\"c2\" AS \"c2\", \"t2\".\"c3\" AS \"c3\", \"t2\".\"c4\" AS \"c4\", \"t2\".\"c5\" AS \"c5\", "
                   + "\"t2\".\"c6\" AS \"c6\", \"t2\".\"c7\" AS \"c7\", \"t4\".\"c8\" AS \"c8\", \"t4\".\"c9\" AS \"c9\", "
                   + "\"t4\".\"c10\" AS \"c10\" FROM (SELECT \"c1\", \"c2\", \"c3\", \"c4\", \"c5\", \"c6\", \"c7\" FROM "
                   + "(SELECT \"ORD_ID\" AS \"c1\", \"ORD_CUST\" AS \"c2\", \"ORD_AMOUNT\" AS \"c3\", \"ORD_CHANNEL\" AS \"c4\", "
                   + "\"ORD_FLAG\" AS \"c5\", \"ORD_DAY\" AS \"c6\", \"ORD_POINTS\" AS \"c7\" FROM \"FACT_ORDER\") AS \"t3\" "
                   + "WHERE (\"c1\" > @p0)) AS \"t2\" INNER JOIN (SELECT \"CUST_ID\" AS \"c8\", \"CUST_NAME\" AS \"c9\", "
                   + "\"CUST_LIMIT\" AS \"c10\" FROM \"DIM_CUSTOMER\") AS \"t4\" ON \"t2\".\"c2\" = \"t4\".\"c8\") AS \"t1\" "
                   + "GROUP BY \"c9\"")
                  "the rendered text"

              Expect.equal
                  (l.Statement.Columns |> List.map (fun o -> o.Name, o.Type))
                  [ "name", StringType; "total", DecimalType ]
                  "the result schema, in the pipeline's names"

          testCase "a source the model cannot read from is refused whole"
          <| fun _ ->
              let refused (source: DataSource) =
                  match FoldSplit.lowerUnchecked model d [] source [] Bindings.none None with
                  | Error r -> Some r
                  | Ok _ -> None

              Expect.equal (refused (Embedded Table.empty)) (Some Refusal.EmbeddedSource) "embedded"

              Expect.equal
                  (refused (Ref "nowhere"))
                  (Some(Refusal.UnknownSource("nowhere", [ "orders"; "customers"; "touches"; "ledger" ])))
                  "unmodelled"

              Expect.equal (refused (Ref "ledger")) (Some(Refusal.EmptyRow 0)) "no columns"

          testCase "a join is admitted only along a declared relation, followed through a rename"
          <| fun _ ->
              let renamed =
                  lower
                      [ Project [ "id", "order_id"; "fk", "customer" ]
                        Join(Ref "customers", [ "customer", "id" ], Left) ]
                      Bindings.none

              Expect.isNone renamed.Split.Boundary "the renamed key still names the declared relation"

              let undeclared =
                  lower [ Join(Ref "customers", [ "id", "id" ], Inner) ] Bindings.none

              Expect.equal
                  undeclared.Split.Boundary
                  (Some(Refusal.UndeclaredJoin(1, "customers", [ "id", "id" ])))
                  "a relation the model does not declare"

          testCase "no statement over the sample carries text taken from a request"
          <| fun _ ->
              let offences =
                  PlacementLaws.sample seed iterations
                  |> List.choose (fun c ->
                      match FoldSplit.lowerUnchecked c.Model d c.Operands c.Source c.Pipeline c.Bindings None with
                      | Error _ -> None
                      | Ok l ->
                          textOffence c.Model l.Statement
                          |> Option.orElse (PlacementLaws.requestTextIn d c.Model l.Statement)
                          |> Option.map (fun why -> why, l.Statement.Text))

              Expect.equal offences [] "every identifier is the model's or minted, every value a marker"

          testCase "the request-text checks catch a name and a value smuggled into a statement (their falsifier)"
          <| fun _ ->
              let l =
                  lower [ Filter(Binary(Eq, Col "s", Lit(Str "zq-a"))); Project [ "s", "req_channel" ] ] Bindings.none

              let s = l.Statement
              Expect.isNone (PlacementLaws.requestTextIn d model s) "the honest statement passes"
              Expect.isNone (textOffence model s) "and its text"

              let withName =
                  { s with
                      Text = s.Text.Replace("\"c8\"", "\"req_channel\"") }

              let withValue =
                  { s with
                      Text = s.Text.Replace("@p0", "'zq-a'") }

              let foreignScan =
                  { s with
                      Form = Relation.Scan("users", []) }

              Expect.isSome (PlacementLaws.requestTextIn d model withName) "a pipeline name used as an identifier"
              Expect.isSome (textOffence model withName) "and in the text"
              Expect.isSome (PlacementLaws.requestTextIn d model withValue) "a value written into the text"
              Expect.isSome (textOffence model withValue) "and as a literal"
              Expect.isSome (PlacementLaws.requestTextIn d model foreignScan) "a table the model does not hold"

          testCase "the provider references only FSharp.Core, Fuaran.Core, the compute packages and Fuaran.DB"
          <| fun _ ->
              let root = Path.GetDirectoryName(CorpusTests.fixturesDir ())

              let text =
                  File.ReadAllText(Path.Combine(root, "src", "Fuaran.DB.Provider", "Fuaran.DB.Provider.fsproj"))

              let references =
                  Regex.Matches(text, @"<(PackageReference|ProjectReference)\s[^>]*(Include|Update)\s*=\s*""([^""]+)""")
                  |> Seq.map (fun m ->
                      let target = m.Groups[3].Value

                      if m.Groups[1].Value = "ProjectReference" then
                          Path.GetFileNameWithoutExtension(target.Replace('\\', '/'))
                      else
                          target)
                  |> List.ofSeq

              Expect.isNonEmpty references "the scan read the project"

              let foreign =
                  references
                  |> List.filter (fun id ->
                      not (
                          id = "FSharp.Core"
                          || id = "Fuaran.DB"
                          || id.StartsWith "Fuaran.Core."
                          || id.StartsWith "Fuaran.Compute."
                      ))

              Expect.equal foreign [] "references outside the provider's boundary"

          // ---- the staged shapes: the acceptance pack (DECISIONS.md D19) ----

          testCase "the join-after-a-grouping law goes red over an engine whose join matches a null key (its falsifier)"
          <| fun _ ->
              // A grouping keeps the null key as one group, and a dimension row may hold a null key: an
              // engine that matches the two is caught by the law over joins after a grouping.
              let results =
                  PlacementLaws.laws
                      d
                      (ReferenceDialect.executeAs
                          { ReferenceDialect.right with
                              NullKeysMatch = true })
                      seed
                      iterations

              let law =
                  results
                  |> List.find (fun r -> r.Law.StartsWith "a join whose left side is a grouping on the relation's key")

              Expect.isFalse law.Passed "a null key matched after a grouping is caught"

          testCase "under the keyed grant, the staged shapes are admitted as written, their presence tests included"
          <| fun _ ->
              // The order stage keeps the orders of a known customer by testing the customer key for
              // presence, and the line stage labels an order without lines by testing the line's order key
              // for null, then sorts by the labels. Phase 41 found both refused under the keyed grant
              // (DECISIONS.md D19.7). Each answers whether a row has a key, never which (D20).
              let keyedAt (table: string) (column: string) =
                  { Table = table
                    Column = column
                    Classification = Sample.Staged.keyed },
                  GrantLevel.Keyed

              for name, pipeline in Sample.Staged.shapes do
                  match Sample.Staged.admit Sample.Staged.subject pipeline with
                  | Ok admitted ->
                      let granted =
                          admitted.Applied
                          |> List.collect (function
                              | PolicyRule.ColumnsGranted cs -> cs
                              | _ -> [])

                      Expect.contains granted (keyedAt "order_headers" "customer_key") (name + ": its presence test")

                      if name = "lines" || name = "new_shopper_products" then
                          Expect.contains granted (keyedAt "order_lines" "order_key") (name + ": the line's key")
                  | Error r -> failtestf "%s: %s" name (Policy.describe r)

          testCase
              "under the keyed grant, five staged shapes lower in full in every dialect, and the sixth's prefix ends at its grain"
          <| fun _ ->
              for dialect in [ d; SqlServer.dialect; PostgreSql.dialect ] do
                  for name, pipeline in Sample.Staged.shapes do
                      match Sample.Staged.admit Sample.Staged.subject pipeline with
                      | Error r -> failtestf "%s: %s" name (Policy.describe r)
                      | Ok admitted ->
                          match FoldSplit.explain admitted dialect Bindings.none with
                          | Error r -> failtestf "%s through %s: %s" name dialect.Name (Refusal.describe r)
                          | Ok report ->
                              let local = FoldSplit.suffix report

                              if name = "quality" then
                                  // The boundary is the first step after the returned grain, and the
                                  // suffix neither groups nor joins: it reads rows already at that grain.
                                  let lastGrouping =
                                      report.Plan.Planned
                                      |> List.findIndexBack (function
                                          | GroupBy _ -> true
                                          | _ -> false)

                                  Expect.isSome report.Boundary "the sixth places its boundary"
                                  Expect.isGreaterThan report.Lowered lastGrouping "the prefix ends at the grain"

                                  Expect.isTrue
                                      (report.Plan.Planned
                                       |> List.skip (lastGrouping + 1)
                                       |> List.take (report.Lowered - lastGrouping - 1)
                                       |> List.forall (function
                                           | Filter _
                                           | Project _ -> true
                                           | _ -> false))
                                      "only the grouping's own filter and projection lower after it"

                                  Expect.isFalse
                                      (local
                                       |> List.exists (function
                                           | GroupBy _
                                           | Join _ -> true
                                           | _ -> false))
                                      "the suffix neither groups nor joins"

                                  Expect.isTrue
                                      (local
                                       |> List.exists (function
                                           | Unpivot _ -> true
                                           | _ -> false))
                                      "the tail unpivot stays local"

                                  let said = FoldSplit.describe report |> String.concat "\n"
                                  Expect.stringContains said "the local suffix is steps" "explain names the suffix"
                              else
                                  Expect.isNone
                                      report.Boundary
                                      (sprintf "%s through %s lowers in full" name dialect.Name)

                                  Expect.isEmpty local (name + ": an empty local suffix")

          testCase "under the keyed grant each staged shape answers exactly what the row-level grant answers (D21)"
          <| fun _ ->
              let answer (holder: Subject) (pipeline: Transform list) =
                  match Sample.Staged.admit holder pipeline with
                  | Ok admitted -> admitted, Sample.Staged.reference admitted
                  | Error r -> failtestf "%s: %s" holder.Principal (Policy.describe r)

              for name, pipeline in Sample.Staged.shapes do
                  let admitted, keyed = answer Sample.Staged.subject pipeline
                  let _, rows = answer Sample.Staged.rowLevel pipeline

                  if name = "shoppers" then
                      // Its grouping counts four keyed columns, three of them chosen by a condition, and
                      // a group with no new shopper, or none returning, has a count of zero for that copy.
                      // The floor still counts the customer key; a zero no longer drops the group (D21).
                      let last =
                          admitted.Applied
                          |> List.choose (function
                              | PolicyRule.GroupFloorApplied(step, _, cs) -> Some(step, cs)
                              | _ -> None)
                          |> List.maxBy fst

                      Expect.equal
                          (snd last |> List.map (fun c -> c.Table, c.Column))
                          [ "order_headers", "customer_key" ]
                          "the floor counts the customer key"

                  match keyed with
                  | Ok t -> Expect.isGreaterThan (Table.rowCount t) 0 (name + ": the keyed grant answers rows")
                  | Error e -> failtestf "%s: the reference refused: %A" name e

                  Expect.isTrue
                      (Fuaran.DB.Conformance.Kit.agrees true keyed rows)
                      (sprintf "%s: %A against %A" name keyed rows)

          testCase
              "a kept group's aggregates over an input with no contributor, in the reference and every dialect (D21)"
          <| fun _ ->
              let execute (s: Statement) =
                  ReferenceDialect.execute s Sample.Staged.physical
                  |> Result.mapError (sprintf "%A")

              let floor = 1

              let admitted =
                  match Sample.Staged.admitAt floor Sample.Staged.subject Sample.Staged.emptyInputs with
                  | Ok a -> a
                  | Error r -> failtestf "floor %d: %s" floor (Policy.describe r)

              let expected =
                  match Sample.Staged.reference admitted with
                  | Ok t -> t
                  | Error e -> failtestf "floor %d: the reference refused: %A" floor e

              Expect.isGreaterThan (Table.rowCount expected) 0 (sprintf "floor %d: groups are kept" floor)

              let cellsOf (name: string) =
                  expected.Columns
                  |> List.zip (expected.Schema |> List.map _.Name)
                  |> List.find (fun (n, _) -> n = name)
                  |> snd
                  |> Sample.cells

              // a count over no contributor is zero; a sum, a mean and a pick over nothing are null
              for name, answer in
                  [ "never_shoppers", Int 0
                    "never_distinct", Int 0
                    "never_count", Int 0
                    "never_sum", Null
                    "never_mean", Null
                    "never_least", Null
                    "never_most", Null ] do
                  for cell in cellsOf name do
                      Expect.equal cell answer (sprintf "floor %d: %s over no contributor" floor name)

              // At floor > 1, two distinct classified inputs (shopper and never_shopper) in the same
              // GroupBy are refused fail-closed by D29 single-query differencing closure.
              match Sample.Staged.admitAt 2 Sample.Staged.subject Sample.Staged.emptyInputs with
              | Error(PolicyRefusal.DifferencingRisk _) -> ()
              | other -> failtestf "floor 2: expected DifferencingRisk, got %A" other

              for dialect in [ d; SqlServer.dialect; PostgreSql.dialect ] do
                  match Sample.Staged.placed dialect execute admitted with
                  | Error why -> failtestf "floor %d through %s: %s" floor dialect.Name why
                  | Ok(_, answer) ->
                      Expect.isTrue
                          (Fuaran.DB.Conformance.Kit.agrees true answer (Ok expected))
                          (sprintf "floor %d through %s: %A against %A" floor dialect.Name answer expected)

          testCase "the staged shapes' placements equal the reference evaluator in every dialect"
          <| fun _ ->
              let execute (s: Statement) =
                  ReferenceDialect.execute s Sample.Staged.physical
                  |> Result.mapError (sprintf "%A")

              for dialect in [ d; SqlServer.dialect; PostgreSql.dialect ] do
                  for name, pipeline in Sample.Staged.shapes do
                      match Sample.Staged.admit Sample.Staged.subject pipeline with
                      | Error r -> failtestf "%s: %s" name (Policy.describe r)
                      | Ok admitted ->
                          let expected = Sample.Staged.reference admitted

                          match expected with
                          | Ok t -> Expect.isGreaterThan (Table.rowCount t) 0 (name + ": the reference answers rows")
                          | Error e -> failtestf "%s: the reference refused: %A" name e

                          match Sample.Staged.placed dialect execute admitted with
                          | Error why -> failtestf "%s through %s: %s" name dialect.Name why
                          | Ok(_, answer) ->
                              Expect.isTrue
                                  (Fuaran.DB.Conformance.Kit.agrees true answer expected)
                                  (sprintf "%s through %s: %A against %A" name dialect.Name answer expected)
          testCase "no dialect lowers a seeded step: each places the boundary by name, and the step runs locally (D23)"
          <| fun _ ->
              for dialect in [ d; SqlServer.dialect; PostgreSql.dialect ] do
                  for label, verb, step in seeded 7L do
                      let pipeline = [ Filter present; step; Limit(Slot.Lit 100, Slot.Lit 0) ]

                      match Sample.Staged.admit Sample.Staged.rowLevel pipeline with
                      | Error r -> failtestf "%s: %s" label (Policy.describe r)
                      | Ok admitted ->
                          match FoldSplit.lower admitted dialect Bindings.none with
                          | Error r -> failtestf "%s through %s: %s" label dialect.Name (Refusal.describe r)
                          | Ok lowered ->
                              Expect.equal
                                  lowered.Split.Boundary
                                  (Some(Refusal.VerbNotLowered(2, verb)))
                                  (sprintf "%s through %s: the boundary, by name" label dialect.Name)

                              Expect.equal
                                  lowered.Suffix
                                  [ step; Limit(Slot.Lit 100, Slot.Lit 0) ]
                                  (sprintf "%s through %s: the step is kept, locally" label dialect.Name)

                              let said = FoldSplit.describe lowered.Split |> String.concat "\n"
                              Expect.stringContains said verb (sprintf "%s: explain names the step" label)

          testCase "no dialect lowers a downsampling step, and no admitted pipeline carries one to a dialect (D50)"
          <| fun _ ->
              for kind, step in PipelineTests.stepsNotAdmitted "order_day" "spend" (Some "staff_gift") do
                  let pipeline = [ Filter present; step; Limit(Slot.Lit 100, Slot.Lit 0) ]

                  // the only way to a statement is an admitted pipeline, and the policy admits none of these
                  match Sample.Staged.admit Sample.Staged.rowLevel pipeline with
                  | Error(PolicyRefusal.Pipeline(PipelineRefusal.StepNotAdmitted(2, k))) ->
                      Expect.equal k kind "refused before a dialect is asked"
                  | Error r -> failtestf "%s: refused another way: %s" kind (Policy.describe r)
                  | Ok _ -> failtestf "%s: admitted" kind

                  // and past the policy, by the internal entry, the provider places the boundary at the step
                  for dialect in [ d; SqlServer.dialect; PostgreSql.dialect; DuckDb.dialect ] do
                      let lower steps =
                          match
                              FoldSplit.lowerUnchecked
                                  Sample.Staged.model
                                  dialect
                                  []
                                  (Ref "order_headers")
                                  steps
                                  Bindings.none
                                  None
                          with
                          | Ok lowered -> lowered
                          | Error r -> failtestf "%s through %s: %s" kind dialect.Name (Refusal.describe r)

                      let lowered = lower pipeline

                      Expect.equal
                          lowered.Split.Boundary
                          (Some(Refusal.VerbNotLowered(2, kind)))
                          (sprintf "%s through %s: the boundary, by name" kind dialect.Name)

                      Expect.equal
                          lowered.Suffix
                          [ step; Limit(Slot.Lit 100, Slot.Lit 0) ]
                          (sprintf "%s through %s: nothing of it in the statement" kind dialect.Name)

                      Expect.equal
                          lowered.Statement.Text
                          (lower [ Filter present ]).Statement.Text
                          (sprintf "%s through %s: the statement is the prefix's alone" kind dialect.Name)

                      Expect.stringContains
                          (FoldSplit.describe lowered.Split |> String.concat "\n")
                          kind
                          (kind + ": explain names the step")

          testCase "the same seed answers the same bytes twice, in every dialect, as the reference does (D23)"
          <| fun _ ->
              let execute (s: Statement) =
                  ReferenceDialect.execute s Sample.Staged.physical
                  |> Result.mapError (sprintf "%A")

              let answer (dialect: Dialect) (seedValue: int64) (step: Transform) =
                  match Sample.Staged.admit Sample.Staged.rowLevel (ordered step) with
                  | Error r -> failtestf "refused: %s" (Policy.describe r)
                  | Ok admitted ->
                      match Sample.Staged.placed dialect execute admitted with
                      | Error why -> failtestf "through %s: %s" dialect.Name why
                      | Ok(_, Error e) ->
                          failtestf "seed %d through %s: the reference refused: %A" seedValue dialect.Name e
                      | Ok(_, Ok t) -> admitted, t

              for dialect in [ d; SqlServer.dialect; PostgreSql.dialect ] do
                  for (label, _, step), (_, _, reseeded) in List.zip (seeded 7L) (seeded 8L) do
                      let admitted, first = answer dialect 7L step
                      let _, second = answer dialect 7L step
                      let _, other = answer dialect 8L reseeded
                      let what = sprintf "%s through %s" label dialect.Name

                      Expect.isGreaterThan (Table.rowCount first) 0 (what + ": the step answers rows")
                      Expect.equal (bytesOf second) (bytesOf first) (what + ": the same seed, the same bytes")

                      match Sample.Staged.reference admitted with
                      | Ok expected ->
                          Expect.equal (bytesOf first) (bytesOf expected) (what + ": the reference's bytes")
                      | Error e -> failtestf "%s: the reference refused: %A" what e

                      // a resampling's draws follow the seed; a clustering of two well-parted clouds may not
                      if label.StartsWith "bootstrap" then
                          Expect.notEqual (bytesOf other) (bytesOf first) (what + ": another seed, other draws")

          testCase
              "a seed written as a param is bound from the bindings; a step whose seed is left unbound is refused (D23)"
          <| fun _ ->
              let execute (s: Statement) =
                  ReferenceDialect.execute s Sample.Staged.physical
                  |> Result.mapError (sprintf "%A")

              let resolve (name: string) =
                  match Map.tryFind name Sample.Staged.tables with
                  | Some t -> Ok t
                  | None -> Error(UnresolvedSource name)

              let run (bindings: Bindings) (admitted: Admitted) =
                  match FoldSplit.lower admitted d bindings with
                  | Error r -> failtestf "refused whole: %s" (Refusal.describe r)
                  | Ok lowered ->
                      match
                          execute lowered.Statement
                          |> Result.bind (fun cells ->
                              Statement.toTable lowered.Statement cells |> Result.mapError (sprintf "%A"))
                      with
                      | Error why -> failtestf "the statement: %s" why
                      | Ok result -> FoldSplit.finish lowered resolve bindings result

              let bound =
                  { Bindings.none with
                      Params = Map.ofList [ "seed", Int 7 ] }

              for (label, _, literal), (_, _, step) in
                  List.zip (seeded 7L) (seeded 0L |> List.map (fun (l, v, s) -> l, v, withSeedParam s)) do
                  let admit (s: Transform) =
                      match Sample.Staged.admit Sample.Staged.rowLevel (ordered s) with
                      | Ok a -> a
                      | Error r -> failtestf "%s: %s" label (Policy.describe r)

                  match run bound (admit step), run Bindings.none (admit literal) with
                  | Ok viaParam, Ok viaLiteral ->
                      Expect.isGreaterThan (Table.rowCount viaParam) 0 (label + ": the bound step answers rows")
                      Expect.equal (bytesOf viaParam) (bytesOf viaLiteral) (label + ": a bound seed is the literal")
                  | other -> failtestf "%s: %A" label other

                  match run Bindings.none (admit step) with
                  | Error e ->
                      Expect.stringContains (DataFrame.errorString e) "seed" (label + ": the evaluator names the seed")
                  | Ok t -> failtestf "%s: an unbound seed answered %d rows" label (Table.rowCount t)

          testCase "a seeded step written with no seed is refused by the wire, as the evaluator's type has none (D23)"
          <| fun _ ->
              for label, _, step in seeded 7L do
                  match DataFrameCodec.encodeTransform step with
                  | JObj members ->
                      Expect.isOk (DataFrameCodec.decodeTransform (JObj members)) (label + ": as written")

                      Expect.isError
                          (DataFrameCodec.decodeTransform (JObj(members |> List.filter (fun (k, _) -> k <> "seed"))))
                          (label + ": with no seed")
                  | other -> failtestf "%s encoded as %A" label other

          // ---- a table in a named schema (DECISIONS.md D25) ----

          testCase
              "a table stated in a schema is named as two quoted parts in every scan and probe, through each dialect"
          <| fun _ ->
              for dialect, one, two in
                  [ d, "\"CK_ORDER\"", "\"sales\".\"CK_ORDER\""
                    SqlServer.dialect, "[CK_ORDER]", "[sales].[CK_ORDER]"
                    PostgreSql.dialect, "\"CK_ORDER\"", "\"sales\".\"CK_ORDER\"" ] do
                  let stated = inSchema "sales" [ "CK_ORDER", "CK_ORDER" ] dialect

                  let pairs = List.zip (kitTexts dialect) (kitTexts stated)

                  for (id, plain), (_, text) in pairs do
                      Expect.equal
                          text
                          (plain.Replace(" FROM " + one, " FROM " + two))
                          (sprintf "%s through %s: only the stated table's name moves" id dialect.Name)

                  Expect.isGreaterThan
                      (pairs |> List.filter (fun ((_, a), (_, b)) -> a <> b) |> List.length)
                      100
                      (dialect.Name + ": the scans of the stated table are named in its schema")

                  match probeTexts stated, probeTexts dialect with
                  | orders :: others, plain :: plainOthers ->
                      Expect.equal orders (plain.Replace(" FROM " + one, " FROM " + two)) (dialect.Name + ": the probe")
                      Expect.stringEnds orders (" FROM " + two) (dialect.Name + ": the stated table's probe")
                      Expect.equal others plainOthers (dialect.Name + ": every other table's probe")
                  | other -> failtestf "probes expected: %A" other

          testCase "a host that states no schema keeps the unstated 0.7.0 statement text byte for byte"
          <| fun _ ->
              // One digest over the 117 kit statements and both probes, per dialect, taken at 0.7.0
              // after Phase 57 (D27) enforced MaxRows at the SQL boundary for non-paged statements.
              for dialect in [ d; SqlServer.dialect; PostgreSql.dialect ] do
                  let baseline = textDigest dialect

                  Expect.isTrue
                      (obj.ReferenceEquals(SchemaTables.state [] dialect |> Result.defaultValue d, dialect))
                      (dialect.Name + ": stating no table answers the dialect itself")

                  Expect.equal
                      (textDigest (inSchema "sales" [ "NOT_A_TABLE", "NOT_A_TABLE" ] dialect))
                      baseline
                      (dialect.Name + ": stating a table no statement names moves no text")

          testCase "a column or a minted alias whose text equals a stated table's is quoted as one identifier"
          <| fun _ ->
              // Stated as tables: a scanned column, a minted output alias, a minted derived-table alias,
              // the probe's change column and its two aliases. Only the scan's and the probe's table
              // position reads a statement; every other position is the dialect's own quoting.
              let decoys = [ "ORD_ID"; "c1"; "t1"; "ORD_AT"; "rows"; "maxChange" ]

              for dialect in [ d; SqlServer.dialect; PostgreSql.dialect ] do
                  let q = dialect.QuoteIdentifier
                  let one, two = q "CK_ORDER", q "sales" + "." + q "CK_ORDER"

                  let stated =
                      inSchema "sales" (("CK_ORDER", "CK_ORDER") :: (decoys |> List.map (fun x -> x, x))) dialect

                  let plain = kitTexts dialect |> List.map snd

                  for decoy in decoys |> List.except [ "ORD_AT"; "rows"; "maxChange" ] do
                      Expect.exists plain (fun t -> t.Contains(q decoy)) (decoy + " is in some statement")

                  for (id, text), before in List.zip (kitTexts stated) plain do
                      Expect.equal
                          text
                          (before.Replace(" FROM " + one, " FROM " + two))
                          (sprintf "%s through %s: no decoy is two parts" id dialect.Name)

                  for text, before in List.zip (probeTexts stated) (probeTexts dialect) do
                      Expect.equal
                          text
                          (before.Replace(" FROM " + one, " FROM " + two))
                          (dialect.Name + ": the probe's column and aliases stay one identifier")

                  Expect.equal (stated.QuoteIdentifier "t1") (q "t1") "called, the quoting is the dialect's"

          testCase "the engine legs' statements name sales.orders as two parts and orders as one, through each dialect"
          <| fun _ ->
              for dialect in [ SqlServer.dialect; PostgreSql.dialect ] do
                  let q = dialect.QuoteIdentifier

                  let textOf source =
                      schemaLegRead (schemaLegDialect dialect) (fun s -> Ok [ [ Str s.Text ] ]) source

                  match textOf "sales_orders", textOf "orders" with
                  | Ok [ [ Str sales ] ], Ok [ [ Str plain ] ] ->
                      Expect.stringContains sales (" FROM " + q "sales" + "." + q "orders") dialect.Name
                      Expect.stringContains plain (" FROM " + q "orders" + ")") dialect.Name
                  | other -> failtestf "%A" other

          testCase "an executor compiled against 0.6.0 and not rebuilt, handed a stated dialect, names the schema"
          <| fun _ ->
              // `Released.Executor` restores Fuaran.DB.Provider 0.6.0 and is compiled against it; here it runs
              // on this source's provider, as a released consumer does when its host takes the next package.
              let referenced =
                  System.Reflection.Assembly.Load("Fuaran.DB.Tests.Released").GetReferencedAssemblies()
                  |> Array.find (fun a -> a.Name = "Fuaran.DB.Provider")

              Expect.equal (referenced.Version.ToString 3) "0.6.0" "the executor was compiled against 0.6.0"

              Expect.notEqual
                  (typeof<SchemaTable>.Assembly.GetName().Version.ToString 3)
                  "0.6.0"
                  "and runs on the source's provider"

              let admitted id =
                  let f = Fixtures.all |> List.find (fun f -> f.Id = id)

                  match Policy.admitWith Fixtures.model Kit.subject f.Operands (Ref f.Source) f.Pipeline with
                  | Ok a -> a
                  | Error r -> failtestf "%s: %s" id (Policy.describe r)

              let ofSource id dialect =
                  match FoldSplit.lower (admitted id) dialect Bindings.none with
                  | Ok l -> Ok l.Statement.Text
                  | Error r -> Error(Refusal.describe r)

              for dialect, two in
                  [ SqlServer.dialect, "[sales].[CK_ORDER]"
                    PostgreSql.dialect, "\"sales\".\"CK_ORDER\"" ] do
                  let stated = inSchema "sales" [ "CK_ORDER", "CK_ORDER" ] dialect

                  for id in [ "filter-compare-int"; "project-bracket" ] do
                      match Released.Executor.statementText (admitted id) stated with
                      | Ok text ->
                          Expect.stringContains text (" FROM " + two) (id + " through " + dialect.Name)
                          Expect.equal (Ok text) (ofSource id stated) (id + ": the source's own text")
                      | Error why -> failtestf "%s: %s" id why

                      Expect.equal
                          (Released.Executor.statementText (admitted id) dialect)
                          (ofSource id dialect)
                          (id + ": the shipped dialect, as the source renders it")

                  match Released.Executor.probeTexts stated "s:conformance" fingerprinted with
                  | Ok(orders :: _) -> Expect.stringEnds orders (" FROM " + two) (dialect.Name + ": the probe")
                  | other -> failtestf "%A" other

          testCase "a host's statement of schemas is refused when it is built, with the reason"
          <| fun _ ->
              let table physical schema name =
                  { Physical = physical
                    Schema = schema
                    Name = name }

              let refusal tables dialect =
                  match SchemaTables.state tables dialect with
                  | Error why -> why
                  | Ok _ -> failtestf "%A was admitted" tables

              Expect.stringContains
                  (refusal [ table "CK_ORDER" "" "CK_ORDER" ] SqlServer.dialect)
                  "empty"
                  "an empty schema"

              Expect.stringContains (refusal [ table "CK_ORDER" "sales" "" ] SqlServer.dialect) "empty" "an empty name"

              Expect.stringContains
                  (refusal [ table "CK_ORDER" "sales" "a"; table "CK_ORDER" "staging" "a" ] SqlServer.dialect)
                  "twice"
                  "one table stated in two schemas"

              let once = inSchema "sales" [ "CK_ORDER", "CK_ORDER" ] SqlServer.dialect

              Expect.stringContains
                  (refusal [ table "CK_ORDER" "staging" "CK_ORDER" ] once)
                  "twice"
                  "a table restated over a dialect that already states it"

          testCase "a stated dialect keeps its tables through a record copy, and a second statement adds to them"
          <| fun _ ->
              let once = inSchema "sales" [ "CK_ORDER", "CK_ORDER" ] SqlServer.dialect

              let copied =
                  { once with
                      Name = "sqlserver-copied"
                      ValueAsCondition = id }

              let both = inSchema "staging" [ "CK_CUSTOMER", "customers" ] copied

              Expect.equal (SchemaTables.quoteTable copied "CK_ORDER") "[sales].[CK_ORDER]" "a record copy keeps them"

              Expect.equal
                  (SchemaTables.stated both |> List.map (fun t -> t.Physical, t.Schema, t.Name))
                  [ "CK_CUSTOMER", "staging", "customers"; "CK_ORDER", "sales", "CK_ORDER" ]
                  "both statements, by physical identifier"

              Expect.equal (SchemaTables.stated SqlServer.dialect) [] "the shipped dialect states none"
              Expect.equal (SchemaTables.quoteTable both "CK_POINTS") "[CK_POINTS]" "an unstated table is one part"

          // ---- Phase 57: MaxRows SQL boundary, O(2^N) CSE/CTE bound, decimal scale, F1 duplicate columns ----

          testCase "Phase 57 (D2a): UnorderedLimit and early FoldSplit push MaxRows strictly to the SQL boundary"
          <| fun _ ->
              let subject: Subject =
                  { Principal = "analyst"
                    Attributes = Map.empty
                    Grants =
                      [ { Classification = "public"
                          Level = GrantLevel.RowLevel } ] }

              let admit pipeline =
                  match Policy.admit Fixtures.model subject (Ref "orders") pipeline with
                  | Ok a -> a
                  | Error r -> failtestf "admit failed: %s" (Policy.describe r)

              let unordered =
                  admit [ Filter(Binary(Gt, Col "id", Lit(Int 0))); Limit(Slot.Lit 5, Slot.Lit 0) ]

              let earlySplit =
                  admit
                      [ Filter(Binary(Eq, ApplyFn(Lower, [ Col "channel" ]), Lit(Str "web")))
                        Limit(Slot.Lit 5, Slot.Lit 0) ]

              for label, admitted in [ "unorderedLimit", unordered; "earlyFoldSplit", earlySplit ] do
                  for dialect, expectToken in
                      [ SqlServer.dialect, "FETCH NEXT"; PostgreSql.dialect, "LIMIT"; d, "LIMIT" ] do
                      match FoldSplit.lower admitted dialect Bindings.none with
                      | Error r -> failtestf "%s/%s: %s" label dialect.Name (Refusal.describe r)
                      | Ok l ->
                          match l.Statement.Form with
                          | Relation.Ordered(_, _, limitOrd, _) ->
                              let cap = l.Statement.Parameters[limitOrd].Value

                              // Steps are left after the split in both, so the statement asks for at
                              // most one row past the cap, the sentinel that says a result was cut, and
                              // states the cap as its RowCap (Phase 103, DECISIONS.md D36).
                              Expect.equal
                                  l.Statement.RowCap
                                  (Some admitted.Limits.MaxRows)
                                  (sprintf "%s/%s: the statement states the cap" label dialect.Name)

                              match cap with
                              | Int n ->
                                  Expect.isLessThanOrEqual
                                      n
                                      (admitted.Limits.MaxRows + 1)
                                      (sprintf "%s/%s: SQL limit <= MaxRows + 1" label dialect.Name)
                              | other -> failtestf "%s/%s: expected Int limit param, got %A" label dialect.Name other
                          | other ->
                              failtestf
                                  "%s/%s: expected SQL Form to end in Relation.Ordered (MaxRows cap), got %A"
                                  label
                                  dialect.Name
                                  other

                          Expect.stringContains
                              l.Statement.Text
                              expectToken
                              (sprintf "%s/%s: SQL text carries row cap" label dialect.Name)

                          Expect.equal
                              (PlacementLaws.requestTextIn dialect Fixtures.model l.Statement)
                              None
                              (sprintf "%s/%s: request-text law holds" label dialect.Name)

          testCase "Phase 57 (D2c/F12): nested Sqrt, Round, EndsWith and ConditionAsValue stay linear, not O(2^N)"
          <| fun _ ->
              let subject: Subject =
                  { Principal = "analyst"
                    Attributes = Map.empty
                    Grants =
                      [ { Classification = "public"
                          Level = GrantLevel.RowLevel } ] }

              let nest (n: int) (wrap: ColExpr -> ColExpr) (seed: ColExpr) =
                  [ 1..n ] |> List.fold (fun acc _ -> wrap acc) seed

              let nestedSqrt = nest 18 (fun x -> ApplyFn(Sqrt, [ x ])) (Col "price")
              let nestedRound = nest 18 (fun x -> ApplyFn(Round, [ x ])) (Col "price")

              let nestedCond =
                  nest 18 (fun c -> Binary(Eq, c, Lit(Bool true))) (Binary(Gt, Col "id", Lit(Int 0)))

              let nestedEndsWith =
                  nest 18 (fun s -> ApplyFn(Replace, [ s; Lit(Str "a"); Lit(Str "b") ])) (Col "channel")
                  |> fun pat -> Binary(EndsWith, Col "channel", pat)

              let checkLinear (label: string) (dialect: Dialect) (pipeline: Transform list) =
                  match Policy.admit Fixtures.model subject (Ref "orders") pipeline with
                  | Error r -> failtestf "%s: admit failed: %s" label (Policy.describe r)
                  | Ok a ->
                      match FoldSplit.lower a dialect Bindings.none with
                      | Error r -> failtestf "%s: lower failed: %s" label (Refusal.describe r)
                      | Ok l ->
                          Expect.isLessThan
                              l.Statement.Text.Length
                              32_768
                              (sprintf
                                  "%s/%s: SQL length %d exploded (expected linear < 32768)"
                                  label
                                  dialect.Name
                                  l.Statement.Text.Length)

              checkLinear
                  "SqlServer nested Sqrt"
                  SqlServer.dialect
                  [ Derive("r", nestedSqrt); Limit(Slot.Lit 10, Slot.Lit 0) ]

              checkLinear
                  "SqlServer nested ConditionAsValue"
                  SqlServer.dialect
                  [ Derive("b", nestedCond); Limit(Slot.Lit 10, Slot.Lit 0) ]

              checkLinear
                  "PostgreSql nested Round"
                  PostgreSql.dialect
                  [ Derive("r", nestedRound); Limit(Slot.Lit 10, Slot.Lit 0) ]

              checkLinear
                  "PostgreSql nested Sqrt"
                  PostgreSql.dialect
                  [ Derive("r", nestedSqrt); Limit(Slot.Lit 10, Slot.Lit 0) ]

              checkLinear
                  "PostgreSql nested EndsWith"
                  PostgreSql.dialect
                  [ Filter nestedEndsWith; Limit(Slot.Lit 10, Slot.Lit 0) ]

          testCase "Phase 57 (F12): MaxExprDepth places the fold boundary cleanly on pathological nesting"
          <| fun _ ->
              let subject: Subject =
                  { Principal = "analyst"
                    Attributes = Map.empty
                    Grants =
                      [ { Classification = "public"
                          Level = GrantLevel.RowLevel } ] }

              let deepExpr =
                  [ 1..90 ]
                  |> List.fold (fun acc _ -> Binary(Add, acc, Lit(Float 1.0))) (Col "price")

              let pipeline = [ Derive("d", deepExpr); Limit(Slot.Lit 10, Slot.Lit 0) ]

              // Admission refuses it first (Phase 98, D35); the lowering's own ceiling stays the defence
              // behind it, reached unchecked.
              match Policy.admit Fixtures.model subject (Ref "orders") pipeline with
              | Error(PolicyRefusal.ExpressionTooLarge(ExprSite.Step 1, ExprBound.Depth _)) -> ()
              | Error r -> failtestf "admit: %s" (Policy.describe r)
              | Ok _ -> failtest "admitted past the admission depth ceiling"

              match
                  FoldSplit.lowerUnchecked
                      Fixtures.model
                      SqlServer.dialect
                      []
                      (Ref "orders")
                      pipeline
                      Bindings.none
                      None
              with
              | Error r -> failtestf "lower: %s" (Refusal.describe r)
              | Ok l ->
                  Expect.equal l.Split.Lowered 0 "deep expression exceeding MaxExprDepth places boundary before derive"

                  Expect.isSome l.Split.Boundary "boundary refusal is recorded"

          testCase
              "Phase 57 (F12 / D15.5): SQL Server statically refuses decimal(38,10) product rounding while float Mul and PostgreSQL lower"
          <| fun _ ->
              let subject: Subject =
                  { Principal = "analyst"
                    Attributes = Map.empty
                    Grants =
                      [ { Classification = "public"
                          Level = GrantLevel.RowLevel } ] }

              let decMul =
                  [ Derive("prod", Binary(Mul, Col "amount", Col "amount"))
                    Limit(Slot.Lit 10, Slot.Lit 0) ]

              let floatMul =
                  [ Derive("prod", Binary(Mul, Col "price", Lit(Float 2.0)))
                    Limit(Slot.Lit 10, Slot.Lit 0) ]

              let admit p =
                  match Policy.admit Fixtures.model subject (Ref "orders") p with
                  | Ok a -> a
                  | Error r -> failtestf "%s" (Policy.describe r)

              match FoldSplit.lower (admit decMul) SqlServer.dialect Bindings.none with
              | Ok l ->
                  Expect.equal l.Split.Lowered 0 "SQL Server splits before decimal product"

                  match l.Split.Boundary with
                  | Some(Refusal.DialectRefuses(1, _, why)) ->
                      Expect.stringContains why "decimal" "refusal explains decimal scale truncation"
                  | other -> failtestf "expected DialectRefuses on decimal Mul, got %A" other
              | Error r -> failtestf "%s" (Refusal.describe r)

              match FoldSplit.lower (admit decMul) PostgreSql.dialect Bindings.none with
              | Ok l -> Expect.equal l.Split.Lowered 1 "PostgreSQL unconstrained numeric lowers decimal product"
              | Error r -> failtestf "%s" (Refusal.describe r)

              match FoldSplit.lower (admit floatMul) SqlServer.dialect Bindings.none with
              | Ok l -> Expect.equal l.Split.Lowered 1 "SQL Server still lowers float Mul"
              | Error r -> failtestf "%s" (Refusal.describe r)

          testCase "Phase 57 (F12 / Recipe 07 F1): source table with duplicate column names is refused before lowering"
          <| fun _ ->
              let dupModel: ModelNode =
                  { Id = "m:dup"
                    Kind =
                      NodeKind.Model
                          { Name = "dup"
                            Classifications = [ "public" ]
                            Recordable = [] }
                    Children =
                      [ { Id = "s:dup"
                          Kind = NodeKind.Source { Name = "src"; Fingerprint = None }
                          Children =
                            [ { Id = "t:dup"
                                Kind = NodeKind.Table { Name = "items"; Physical = "ITEMS" }
                                Children =
                                  [ { Id = "c:1"
                                      Kind = NodeKind.Column(ColumnSpec.create "x" "X1" IntType "public")
                                      Children = [] }
                                    { Id = "c:2"
                                      Kind = NodeKind.Column(ColumnSpec.create "x" "X2" IntType "public")
                                      Children = [] } ] } ] } ] }

              match FoldSplit.lowerUnchecked dupModel d [] (Ref "items") [] Bindings.none None with
              | Error(Refusal.RepeatedName(0, "x")) -> ()
              | other -> failtestf "expected RepeatedName(0, \"x\") on duplicate source columns, got %A" other

          testCase
              "Phase 57 (F12): shared-reference DAG expression bomb is stopped in O(maxExprNodes) and CTE-hoisted expressions keep exact parity"
          <| fun _ ->
              let subject: Subject =
                  { Principal = "analyst"
                    Attributes = Map.empty
                    Grants =
                      [ { Classification = "public"
                          Level = GrantLevel.RowLevel } ] }

              // Shared-reference DAG of 2^12 = 4,096 nodes (depth 13 <= maxExprDepth): exceeds maxExprNodes (1024)
              // and places the fold boundary cleanly instead of emitting oversized SQL.
              let dagBomb =
                  [ 1..12 ] |> List.fold (fun acc _ -> Binary(Add, acc, acc)) (Col "price")

              let bombed = [ Derive("bomb", dagBomb); Limit(Slot.Lit 10, Slot.Lit 0) ]

              // Admission refuses it first (Phase 98, D35); the lowering's own ceiling stays the defence
              // behind it, reached unchecked.
              match Policy.admit Fixtures.model subject (Ref "orders") bombed with
              | Error(PolicyRefusal.ExpressionTooLarge(ExprSite.Step 1, ExprBound.Nodes _)) -> ()
              | Error r -> failtestf "admit: %s" (Policy.describe r)
              | Ok _ -> failtest "admitted past the admission node ceiling"

              match
                  FoldSplit.lowerUnchecked Fixtures.model SqlServer.dialect [] (Ref "orders") bombed Bindings.none None
              with
              | Error r -> failtestf "lower: %s" (Refusal.describe r)
              | Ok l ->
                  Expect.equal l.Split.Lowered 0 "shared-DAG bomb places boundary before derive"
                  Expect.isSome l.Split.Boundary "boundary refusal is recorded"

              // Depth-12 nested Sqrt and ConditionAsValue use CTE rendering and match reference evaluator exactly.
              let nest (n: int) (wrap: ColExpr -> ColExpr) (seed: ColExpr) =
                  [ 1..n ] |> List.fold (fun acc _ -> wrap acc) seed

              let nestedSqrt = nest 12 (fun x -> ApplyFn(Sqrt, [ x ])) (Col "price")

              let nestedCond =
                  nest 12 (fun c -> Binary(Eq, c, Lit(Bool true))) (Binary(Gt, Col "id", Lit(Int 0)))

              for label, expr in [ "nestedSqrt", nestedSqrt; "nestedCond", nestedCond ] do
                  let pipeline = [ Derive("v", expr); Limit(Slot.Lit 10, Slot.Lit 0) ]

                  match Policy.admit Fixtures.model subject (Ref "orders") pipeline with
                  | Error r -> failtestf "%s admit: %s" label (Policy.describe r)
                  | Ok a ->
                      for dialect in [ d; SqlServer.dialect; PostgreSql.dialect ] do
                          match FoldSplit.lower a dialect Bindings.none with
                          | Error r -> failtestf "%s/%s lower: %s" label dialect.Name (Refusal.describe r)
                          | Ok l ->
                              Expect.stringStarts
                                  l.Statement.Text
                                  "WITH "
                                  (sprintf "%s/%s uses CTE rendering" label dialect.Name)

                              Expect.equal
                                  (PlacementLaws.requestTextIn dialect Fixtures.model l.Statement)
                                  None
                                  (sprintf "%s/%s passes request-text law" label dialect.Name)

                              let case: PlacementCase =
                                  { Model = Fixtures.model
                                    Source = Ref "orders"
                                    Pipeline = a.Pipeline
                                    Operands = a.Operands
                                    Bindings = Bindings.none
                                    Tables = Fixtures.tables }

                              Expect.equal
                                  (PlacementLaws.placed ReferenceDialect.execute case l)
                                  (PlacementLaws.Answered(PlacementLaws.reference case))
                                  (sprintf "%s/%s matches reference evaluator" label dialect.Name)

          testCase
              "an instant's day and a truncation lower whole through every dialect and answer as the reference (D42)"
          <| fun _ ->
              let calendar =
                  Fixtures.calendar |> List.filter (fun f -> f.Id <> "date-trunc-week-local")

              Expect.isNonEmpty calendar "the kit holds the calendar's fixtures"

              for dialect in
                  [ ReferenceDialect.dialect
                    SqlServer.dialect
                    PostgreSql.dialect
                    DuckDb.dialect ] do
                  for f in calendar do
                      match Policy.admitWith Fixtures.model Kit.subject f.Operands (Ref f.Source) f.Pipeline with
                      | Error r -> failtestf "%s admit: %s" f.Id (Policy.describe r)
                      | Ok a ->
                          match FoldSplit.lower a dialect f.Bindings with
                          | Error r -> failtestf "%s/%s lower: %s" f.Id dialect.Name (Refusal.describe r)
                          | Ok l ->
                              // The kit's closing bound is an unordered limit, which runs locally (D36).
                              match l.Split.Boundary with
                              | None
                              | Some(Refusal.UnorderedLimit _) -> ()
                              | Some r -> failtestf "%s/%s does not lower: %s" f.Id dialect.Name (Refusal.describe r)

                              // The unit rides as a parameter, and no dialect spells it in the text.
                              Expect.equal
                                  (PlacementLaws.requestTextIn dialect Fixtures.model l.Statement)
                                  None
                                  (sprintf "%s/%s passes the request-text law" f.Id dialect.Name)

                              let case: PlacementCase =
                                  { Model = Fixtures.model
                                    Source = Ref f.Source
                                    Pipeline = a.Pipeline
                                    Operands = a.Operands
                                    Bindings = f.Bindings
                                    Tables = Fixtures.tables }

                              Expect.equal
                                  (PlacementLaws.placed ReferenceDialect.execute case l)
                                  (PlacementLaws.Answered(PlacementLaws.reference case))
                                  (sprintf "%s/%s answers as the reference" f.Id dialect.Name)

          testCase "the reference's day of an instant and its truncations, on each boundary the calendar holds (D42)"
          <| fun _ ->
              let trunc unit x =
                  ApplyFn(DateTrunc, [ Lit(Str unit); x ])

              let pipeline =
                  [ Derive("d", Cast(DateType, Col "at"))
                    Derive("y", trunc "year" (Col "day"))
                    Derive("q", trunc "quarter" (Col "day"))
                    Derive("m", trunc "month" (Col "at"))
                    Derive("w", trunc "week" (Col "day"))
                    Project [ "id", "id"; "d", "d"; "y", "y"; "q", "q"; "m", "m"; "w", "w" ]
                    Sort [ Slot.Lit "id", Asc ] ]

              let case: PlacementCase =
                  { Model = Fixtures.model
                    Source = Ref "calendar"
                    Pipeline = pipeline
                    Operands = []
                    Bindings = Bindings.none
                    Tables = Fixtures.tables }

              let rows =
                  match PlacementLaws.reference case with
                  | Ok t ->
                      let columns = t.Columns |> List.map Column.toCells
                      List.init (List.length (List.head columns)) (fun i -> columns |> List.map (List.item i))
                  | Error e -> failtestf "the reference refused: %A" e

              let row id =
                  rows |> List.find (fun r -> List.head r = Int id)

              let date (s: string) = Date s
              // A leap day keeps its day; its quarter and year begin before it.
              Expect.equal
                  (row 1)
                  [ Int 1
                    date "2024-02-29"
                    date "2024-01-01"
                    date "2024-01-01"
                    date "2024-02-01"
                    date "2024-02-26" ]
                  "a leap day"
              // The last second of a year is that year's day; the week of 2026-01-01 began in 2025.
              Expect.equal (List.item 1 (row 2)) (date "2025-12-31") "the last second of a year"
              Expect.equal (List.item 5 (row 3)) (date "2025-12-29") "a week that begins in the year before"
              Expect.equal (List.item 3 (row 4)) (date "2026-01-01") "the last day of a quarter"
              Expect.equal (List.item 4 (row 4)) (date "2026-04-01") "the first second of a month"
              // The last second before the epoch is the day before it: the epoch second rounded down.
              Expect.equal (List.item 1 (row 5)) (date "1969-12-31") "an instant before the epoch"
              Expect.equal (List.item 5 (row 6)) (date "2026-06-01") "a Sunday's week begins on the Monday before"
              Expect.equal (row 7) [ Int 7; Null; Null; Null; Null; Null ] "a null is null whatever the unit"

          testCase "a week truncation runs after the statement: the planner does not admit it over a present day (D42)"
          <| fun _ ->
              let f = Fixtures.calendar |> List.find (fun f -> f.Id = "date-trunc-week-local")

              for dialect in
                  [ ReferenceDialect.dialect
                    SqlServer.dialect
                    PostgreSql.dialect
                    DuckDb.dialect ] do
                  match Policy.admitWith Fixtures.model Kit.subject f.Operands (Ref f.Source) f.Pipeline with
                  | Error r -> failtestf "admit: %s" (Policy.describe r)
                  | Ok a ->
                      match FoldSplit.lower a dialect f.Bindings with
                      | Error r -> failtestf "%s lower: %s" dialect.Name (Refusal.describe r)
                      | Ok l ->
                          match l.Split.Boundary with
                          | Some(Refusal.MayRefuse(1, _)) -> ()
                          | other -> failtestf "%s: expected the week to stay local, got %A" dialect.Name other

          testCase "a truncation whose unit is no literal the reference names stays outside the declared subset (D42)"
          <| fun _ ->
              for unit in [ Lit(Str "decade"); Lit(Str "Month"); Col "channel" ] do
                  let pipeline =
                      [ Derive("t", ApplyFn(DateTrunc, [ unit; Col "day" ]))
                        Limit(Slot.Lit 10, Slot.Lit 0) ]

                  match Policy.admitWith Fixtures.model Kit.subject [] (Ref "orders") pipeline with
                  | Error r -> failtestf "admit: %s" (Policy.describe r)
                  | Ok a ->
                      match FoldSplit.lower a PostgreSql.dialect Bindings.none with
                      | Error r -> failtestf "lower: %s" (Refusal.describe r)
                      | Ok l ->
                          Expect.equal
                              l.Split.Boundary
                              (Some(Refusal.ConstructExcluded(1, Construct.Function DateTrunc)))
                              (sprintf "%A stays local" unit)

          testCase "Phase 57 (D2a execution): MaxRows SQL cap actually bounds rows returned by the SQL statement"
          <| fun _ ->
              let smallCapModel: ModelNode =
                  { Id = "m:cap"
                    Kind =
                      NodeKind.Model
                          { Name = "cap"
                            Classifications = [ "public" ]
                            Recordable = [] }
                    Children =
                      [ { Id = "s:cap"
                          Kind = NodeKind.Source { Name = "cap"; Fingerprint = None }
                          Children =
                            [ { Id = "t:nums"
                                Kind = NodeKind.Table { Name = "nums"; Physical = "NUMS" }
                                Children =
                                  [ { Id = "c:id"
                                      Kind = NodeKind.Column(ColumnSpec.create "id" "ID" IntType "public")
                                      Children = [] }
                                    { Id = "c:s"
                                      Kind = NodeKind.Column(ColumnSpec.create "s" "S" StringType "public")
                                      Children = [] } ] } ] }
                        { Id = "l:cap"
                          Kind =
                            NodeKind.Limit
                                { Name = "cap"
                                  MaxRows = 3
                                  MaxJoins = Some 0
                                  MaxGroupKeys = Some 1
                                  MinGroupSize = None
                                  TimeoutSeconds = Some 10 }
                          Children = [] } ] }

              let tenRows =
                  { Schema = [ Field.create "ID" IntType; Field.create "S" StringType ]
                    Columns =
                      [ Sample.column "ID" IntType [ for i in 1..10 -> Int i ]
                        Sample.column "S" StringType [ for i in 1..10 -> Str(sprintf "Row%d" i) ] ] }

              let subject: Subject =
                  { Principal = "analyst"
                    Attributes = Map.empty
                    Grants =
                      [ { Classification = "public"
                          Level = GrantLevel.RowLevel } ] }

              // Both UnorderedLimit and early FoldSplit (Lower is excluded) return at most 3 rows and the
              // sentinel from SQL, and no answer is read from more than 3 (Phase 103, DECISIONS.md D36):
              // the filter that did not lower keeps one of the 3 rows kept, short of the limit's 2, so the
              // read is refused rather than answered over the cut.
              for label, pipeline in
                  [ "unorderedLimit", [ Limit(Slot.Lit 2, Slot.Lit 0) ]
                    "earlyFoldSplit",
                    [ Filter(Binary(Eq, ApplyFn(Lower, [ Col "s" ]), Lit(Str "row1")))
                      Limit(Slot.Lit 2, Slot.Lit 0) ] ] do
                  match Policy.admit smallCapModel subject (Ref "nums") pipeline with
                  | Error r -> failtestf "%s admit: %s" label (Policy.describe r)
                  | Ok a ->
                      match FoldSplit.lower a d Bindings.none with
                      | Error r -> failtestf "%s lower: %s" label (Refusal.describe r)
                      | Ok l ->
                          match ReferenceDialect.execute l.Statement (Map.ofList [ "NUMS", tenRows ]) with
                          | Error e -> failtestf "%s execute: %A" label e
                          | Ok rows ->
                              Expect.isLessThanOrEqual
                                  (List.length rows)
                                  4
                                  (sprintf
                                      "%s: SQL statement returned %d rows (> MaxRows + 1 = 4)"
                                      label
                                      (List.length rows))

                              match
                                  FoldSplit.answer l (fun n -> Error(UnresolvedSource n)) Bindings.none rows, label
                              with
                              | Ok answer, "unorderedLimit" ->
                                  Expect.equal (Table.rowCount answer.Table) 2 "the limit's two rows"
                                  Expect.equal answer.TrimmedAt None "two rows asked, none cut"
                              | Error(Unanswered.RowCapReached r), "earlyFoldSplit" ->
                                  Expect.equal (r.MaxRows, r.Step, r.Verb) (3, 2, "limit") "the cap and the limit"
                              | other, _ -> failtestf "%s: %A" label other

          testCase
              "Phase 94: filtered 1-day fact extract LEFT JOINing two grouped operands pushes key semi-joins before GROUP BY"
          <| fun _ ->
              let semiModel: ModelNode =
                  { Id = "m:semi"
                    Kind =
                      NodeKind.Model
                          { Name = "semi"
                            Classifications = [ "public" ]
                            Recordable = [ "public" ] }
                    Children =
                      [ { Id = "s:semi"
                          Kind = NodeKind.Source { Name = "semi"; Fingerprint = None }
                          Children =
                            [ { Id = "t:facts"
                                Kind = NodeKind.Table { Name = "facts"; Physical = "FACTS" }
                                Children =
                                  [ { Id = "c:facts.id"
                                      Kind = NodeKind.Column(ColumnSpec.create "fact_id" "FACT_ID" IntType "public")
                                      Children = [] }
                                    { Id = "c:facts.ent"
                                      Kind = NodeKind.Column(ColumnSpec.create "entity_id" "ENTITY_ID" IntType "public")
                                      Children = [] }
                                    { Id = "c:facts.day"
                                      Kind = NodeKind.Column(ColumnSpec.create "day" "DAY" DateType "public")
                                      Children = [] }
                                    { Id = "c:facts.amt"
                                      Kind = NodeKind.Column(ColumnSpec.create "amount" "AMOUNT" FloatType "public")
                                      Children = [] } ] }
                              { Id = "t:events_a"
                                Kind =
                                  NodeKind.Table
                                      { Name = "events_a"
                                        Physical = "EVENTS_A" }
                                Children =
                                  [ { Id = "c:ea.ent"
                                      Kind = NodeKind.Column(ColumnSpec.create "entity_id" "ENTITY_ID" IntType "public")
                                      Children = [] }
                                    { Id = "c:ea.score"
                                      Kind = NodeKind.Column(ColumnSpec.create "score" "SCORE" FloatType "public")
                                      Children = [] } ] }
                              { Id = "t:events_b"
                                Kind =
                                  NodeKind.Table
                                      { Name = "events_b"
                                        Physical = "EVENTS_B" }
                                Children =
                                  [ { Id = "c:eb.ent"
                                      Kind = NodeKind.Column(ColumnSpec.create "entity_id" "ENTITY_ID" IntType "public")
                                      Children = [] }
                                    { Id = "c:eb.weight"
                                      Kind = NodeKind.Column(ColumnSpec.create "weight" "WEIGHT" FloatType "public")
                                      Children = [] } ] } ] }
                        { Id = "j:facts_ea"
                          Kind =
                            NodeKind.Join
                                { Name = "facts_events_a"
                                  Left = "t:facts"
                                  Right = "t:events_a"
                                  On = [ "c:facts.ent", "c:ea.ent" ] }
                          Children = [] }
                        { Id = "j:facts_eb"
                          Kind =
                            NodeKind.Join
                                { Name = "facts_events_b"
                                  Left = "t:facts"
                                  Right = "t:events_b"
                                  On = [ "c:facts.ent", "c:eb.ent" ] }
                          Children = [] }
                        { Id = "l:semi"
                          Kind =
                            NodeKind.Limit
                                { Name = "semi"
                                  MaxRows = 100
                                  MaxJoins = Some 4
                                  MaxGroupKeys = Some 4
                                  MinGroupSize = Some 1
                                  TimeoutSeconds = Some 30 }
                          Children = [] } ] }

              let opA: Operand =
                  { Name = "agg_a"
                    Table = "events_a"
                    Pipeline =
                      [ GroupBy(
                            [ "entity_id" ],
                            [ { Name = "max_score"
                                Fn = Max
                                Of = "score"
                                Weight = None } ]
                        ) ] }

              let opB: Operand =
                  { Name = "agg_b"
                    Table = "events_b"
                    Pipeline =
                      [ GroupBy(
                            [ "entity_id" ],
                            [ { Name = "sum_weight"
                                Fn = Sum
                                Of = "weight"
                                Weight = None } ]
                        ) ] }

              let pipeline =
                  [ Filter(Binary(Eq, Col "day", Lit(Date "2026-06-02")))
                    Join(Ref "agg_a", [ "entity_id", "entity_id" ], Left)
                    Join(Ref "agg_b", [ "entity_id", "entity_id" ], Left)
                    Limit(Slot.Lit 50, Slot.Lit 0) ]

              let subject: Subject =
                  { Principal = "analyst"
                    Attributes = Map.empty
                    Grants =
                      [ { Classification = "public"
                          Level = GrantLevel.RowLevel } ] }

              match Policy.admitWith semiModel subject [ opA; opB ] (Ref "facts") pipeline with
              | Error r -> failtestf "admit: %s" (Policy.describe r)
              | Ok admitted ->
                  // SQL Server withholds the narrowing (DECISIONS.md D49): each operand reads its table as
                  // written, and the filtered outer source is named once, by the join that reads it.
                  match FoldSplit.lower admitted SqlServer.dialect Bindings.none with
                  | Error r -> failtestf "lower: %s" (Refusal.describe r)
                  | Ok l ->
                      Expect.isFalse (l.Statement.Text.Contains "EXISTS") "no operand's scan is narrowed"

                      Expect.isNone
                          (PlacementLaws.requestTextIn SqlServer.dialect semiModel l.Statement)
                          "single-occurrence parameters and no request text"

                  match FoldSplit.lower admitted PostgreSql.dialect Bindings.none with
                  | Error r -> failtestf "lower: %s" (Refusal.describe r)
                  | Ok l ->
                      let sql = l.Statement.Text
                      Expect.stringStarts sql "WITH " "uses a CTE chain to share the filtered outer source"

                      let existsMatches =
                          System.Text.RegularExpressions.Regex.Matches(
                              sql,
                              "WHERE EXISTS \\(SELECT 1 FROM \"t\\d+\" WHERE "
                          )

                      Expect.equal
                          existsMatches.Count
                          2
                          (sprintf
                              "expected 2 pushed semi-joins (one per grouped operand), got %d in:\n%s"
                              existsMatches.Count
                              sql)

                      let firstGroupBy = sql.IndexOf("GROUP BY", System.StringComparison.Ordinal)
                      let firstExists = sql.IndexOf("WHERE EXISTS", System.StringComparison.Ordinal)
                      Expect.isGreaterThan firstExists 0 "EXISTS present"
                      Expect.isLessThan firstExists firstGroupBy "semi-join scopes operand scan before GROUP BY"

                      // Both operands must share the SAME outer filtered CTE (O(K), not nested O(2^K)).
                      let targets =
                          [ for m in existsMatches ->
                                System.Text.RegularExpressions.Regex.Match(m.Value, "\"t\\d+\"").Value ]

                      Expect.equal
                          (targets |> List.distinct |> List.length)
                          1
                          (sprintf "both grouped operands must semi-join against the same outer CTE, got %A" targets)

                      Expect.isNone
                          (PlacementLaws.requestTextIn PostgreSql.dialect semiModel l.Statement)
                          "single-occurrence parameters and no request text"

          testCase
              "Phase 94: differential parity across LEFT/INNER/SEMI/ANTI joins, NULL keys, duplicate left keys, missing right groups, and MinGroupSize 1 vs 3"
          <| fun _ ->
              let makeModel (floor: int) : ModelNode =
                  { Id = "m:p94"
                    Kind =
                      NodeKind.Model
                          { Name = "p94"
                            Classifications = [ "public"; "agg" ]
                            Recordable = [ "public" ] }
                    Children =
                      [ { Id = "s:p94"
                          Kind = NodeKind.Source { Name = "p94"; Fingerprint = None }
                          Children =
                            [ { Id = "t:facts"
                                Kind = NodeKind.Table { Name = "facts"; Physical = "FACTS" }
                                Children =
                                  [ { Id = "c:facts.id"
                                      Kind = NodeKind.Column(ColumnSpec.create "fact_id" "FACT_ID" IntType "public")
                                      Children = [] }
                                    { Id = "c:facts.ent"
                                      Kind = NodeKind.Column(ColumnSpec.create "entity_id" "ENTITY_ID" IntType "public")
                                      Children = [] }
                                    { Id = "c:facts.day"
                                      Kind = NodeKind.Column(ColumnSpec.create "day" "DAY" DateType "public")
                                      Children = [] } ] }
                              { Id = "t:events"
                                Kind = NodeKind.Table { Name = "events"; Physical = "EVENTS" }
                                Children =
                                  [ { Id = "c:ev.ent"
                                      Kind = NodeKind.Column(ColumnSpec.create "entity_id" "ENTITY_ID" IntType "public")
                                      Children = [] }
                                    { Id = "c:ev.val"
                                      Kind = NodeKind.Column(ColumnSpec.create "val" "VAL" FloatType "agg")
                                      Children = [] } ] } ] }
                        { Id = "j:facts_ev"
                          Kind =
                            NodeKind.Join
                                { Name = "facts_events"
                                  Left = "t:facts"
                                  Right = "t:events"
                                  On = [ "c:facts.ent", "c:ev.ent" ] }
                          Children = [] }
                        { Id = "l:p94"
                          Kind =
                            NodeKind.Limit
                                { Name = "p94"
                                  MaxRows = 100
                                  MaxJoins = Some 4
                                  MaxGroupKeys = Some 4
                                  MinGroupSize = Some floor
                                  TimeoutSeconds = Some 30 }
                          Children = [] } ] }

              // Dataset covers:
              // - entity_id = 1: 3 duplicate rows on left (same day), 2 rows on right -> suppressed at MinGroupSize = 3, kept at 1
              // - entity_id = 2: 1 row on left, 4 rows on right -> kept at both floors
              // - entity_id = 3: 1 row on left, 0 rows on right (missing right group)
              // - entity_id = NULL: 1 row on left AND 5 rows on right with NULL key -> never matches
              // - entity_id = 99: off-day row on left, 6 rows on right -> scoped out by 1-day semi-join
              let factsTable =
                  { Schema =
                      [ Field.create "fact_id" IntType
                        Field.create "entity_id" IntType
                        Field.create "day" DateType ]
                    Columns =
                      [ Sample.column "fact_id" IntType [ Int 1; Int 2; Int 3; Int 4; Int 5; Int 6; Int 7 ]
                        Sample.column "entity_id" IntType [ Int 1; Int 1; Int 1; Int 2; Int 3; Null; Int 99 ]
                        Sample.column
                            "day"
                            DateType
                            [ Date "2026-06-02"
                              Date "2026-06-02"
                              Date "2026-06-02"
                              Date "2026-06-02"
                              Date "2026-06-02"
                              Date "2026-06-02"
                              Date "2026-06-01" ] ] }

              let eventsTable =
                  { Schema = [ Field.create "entity_id" IntType; Field.create "val" FloatType ]
                    Columns =
                      [ Sample.column
                            "entity_id"
                            IntType
                            [ Int 1
                              Int 1
                              Int 2
                              Int 2
                              Int 2
                              Int 2
                              Null
                              Null
                              Null
                              Null
                              Null
                              Int 99
                              Int 99
                              Int 99
                              Int 99
                              Int 99
                              Int 99 ]
                        Sample.column
                            "val"
                            FloatType
                            [ Float 10.0
                              Float 20.0
                              Float 5.0
                              Float 15.0
                              Float 25.0
                              Float 35.0
                              Float 1.0
                              Float 2.0
                              Float 3.0
                              Float 4.0
                              Float 5.0
                              Float 9.0
                              Float 9.0
                              Float 9.0
                              Float 9.0
                              Float 9.0
                              Float 9.0 ] ] }

              let tables = Map.ofList [ "facts", factsTable; "events", eventsTable ]

              let aggOp: Operand =
                  { Name = "ev_agg"
                    Table = "events"
                    Pipeline =
                      [ GroupBy(
                            [ "entity_id" ],
                            [ { Name = "total_val"
                                Fn = Sum
                                Of = "val"
                                Weight = None }
                              { Name = "n_val"
                                Fn = Count
                                Of = "val"
                                Weight = None } ]
                        ) ] }

              let subject: Subject =
                  { Principal = "analyst"
                    Attributes = Map.empty
                    Grants =
                      [ { Classification = "public"
                          Level = GrantLevel.RowLevel }
                        { Classification = "agg"
                          Level = GrantLevel.Aggregate } ] }

              for floor in [ 1; 3 ] do
                  let m = makeModel floor

                  for kind in [ Left; Inner; Semi; Anti ] do
                      let pipeline =
                          [ Filter(Binary(Eq, Col "day", Lit(Date "2026-06-02")))
                            Join(Ref "ev_agg", [ "entity_id", "entity_id" ], kind)
                            Sort [ Slot.Lit "fact_id", Asc ]
                            Limit(Slot.Lit 50, Slot.Lit 0) ]

                      match Policy.admitWith m subject [ aggOp ] (Ref "facts") pipeline with
                      | Error r -> failtestf "floor=%d kind=%A admit: %s" floor kind (Policy.describe r)
                      | Ok admitted ->
                          for dialect in [ SqlServer.dialect; PostgreSql.dialect; ReferenceDialect.dialect ] do
                              match FoldSplit.lower admitted dialect Bindings.none with
                              | Error r -> failtestf "floor=%d kind=%A lower: %s" floor kind (Refusal.describe r)
                              | Ok l ->
                                  Expect.isNone l.Split.Boundary "all steps lower"
                                  Expect.stringStarts l.Statement.Text "WITH " "CTE emitted"

                                  // Narrowed where the dialect narrows, and only there (DECISIONS.md D49): one
                                  // `EXISTS` for the narrowing, and one for a semi or anti join itself.
                                  Expect.equal
                                      (Regex.Matches(l.Statement.Text, "EXISTS \\(SELECT 1 FROM ").Count)
                                      ((if Narrowing.narrows dialect then 1 else 0)
                                       + (if kind = Semi || kind = Anti then 1 else 0))
                                      (sprintf
                                          "%s %A: the grouped operand's scan is narrowed as the dialect says"
                                          dialect.Name
                                          kind)

                                  Expect.isNone
                                      (PlacementLaws.requestTextIn dialect m l.Statement)
                                      "no request text and single-occurrence parameters"

                                  let case: PlacementCase =
                                      { Model = m
                                        Source = Ref "facts"
                                        Pipeline = admitted.Pipeline
                                        Operands = admitted.Operands
                                        Bindings = Bindings.none
                                        Tables = tables }

                                  match PlacementLaws.placed ReferenceDialect.execute case l with
                                  | PlacementLaws.Answered actual ->
                                      Expect.equal
                                          actual
                                          (PlacementLaws.reference case)
                                          (sprintf "floor=%d kind=%A dialect=%s exact parity" floor kind dialect.Name)
                                  | other -> failtestf "unexpected placement %A" other

          testCase
              "Phase 94: uncovered groupings, keyless aggregates, derived keys, and RIGHT/FULL joins never receive semi-join pushdown"
          <| fun _ ->
              let col alias name ty =
                  { Alias = alias
                    Field = Field.create name ty }

              let leftScan = Relation.Scan("FACTS", [ "ENTITY_ID", col "c1" "entity_id" IntType ])

              let rightScan =
                  Relation.Scan(
                      "EVENTS",
                      [ "ENTITY_ID", col "c2" "entity_id" IntType
                        "BUCKET", col "c3" "bucket" IntType
                        "VAL", col "c4" "val" FloatType ]
                  )

              let sumOut = col "c5" "total" FloatType

              // 1. Uncovered grouping: GROUP BY (c2, c3) joined only on (c1 = c2) -> must NOT push semi-join.
              let partialAgg =
                  Relation.Aggregate(
                      rightScan,
                      [ "c2", col "c2" "entity_id" IntType; "c3", col "c3" "bucket" IntType ],
                      [ Sum, "c4", sumOut ],
                      false
                  )

              let partialJoin =
                  Relation.Join(
                      leftScan,
                      partialAgg,
                      Left,
                      [ "c1", "c2" ],
                      [ Pick.Left "c1", col "c1" "entity_id" IntType; Pick.Right "c5", sumOut ]
                  )

              let partialSql = Render.text PostgreSql.dialect [] partialJoin
              Expect.isFalse (partialSql.Contains("WHERE EXISTS")) "uncovered partial-key grouping stays untouched"

              // 2. Keyless aggregate: GROUP BY () -> must NOT push semi-join.
              let keylessAgg = Relation.Aggregate(rightScan, [], [ Sum, "c4", sumOut ], true)

              let keylessJoin =
                  Relation.Join(
                      leftScan,
                      keylessAgg,
                      Left,
                      [ "c1", "c5" ],
                      [ Pick.Left "c1", col "c1" "entity_id" IntType; Pick.Right "c5", sumOut ]
                  )

              let keylessSql = Render.text PostgreSql.dialect [] keylessJoin
              Expect.isFalse (keylessSql.Contains("WHERE EXISTS")) "keyless aggregate stays untouched"

              // 3. Derived grouping key: key computed via Derive (not traceable to Scan) -> must NOT push semi-join.
              let derivedKey = col "c6" "shifted" IntType

              let derivedRel =
                  Relation.Derive(
                      rightScan,
                      [ Scalar.Operator(Add, Scalar.Column "c2", Scalar.Parameter 0), derivedKey
                        Scalar.Column "c4", col "c4" "val" FloatType ]
                  )

              let derivedAgg =
                  Relation.Aggregate(derivedRel, [ "c6", derivedKey ], [ Sum, "c4", sumOut ], false)

              let derivedJoin =
                  Relation.Join(
                      leftScan,
                      derivedAgg,
                      Left,
                      [ "c1", "c6" ],
                      [ Pick.Left "c1", col "c1" "entity_id" IntType; Pick.Right "c5", sumOut ]
                  )

              let derivedSql = Render.text PostgreSql.dialect [ IntType ] derivedJoin
              Expect.isFalse (derivedSql.Contains("WHERE EXISTS")) "derived grouping key stays untouched"

              // 4. RIGHT JOIN and FULL OUTER JOIN over covered grouping -> must NOT push semi-join (would drop unmatched right groups).
              let coveredAgg =
                  Relation.Aggregate(rightScan, [ "c2", col "c2" "entity_id" IntType ], [ Sum, "c4", sumOut ], false)

              for outerKind in [ Right; Outer ] do
                  let outerJoin =
                      Relation.Join(
                          leftScan,
                          coveredAgg,
                          outerKind,
                          [ "c1", "c2" ],
                          [ Pick.Left "c1", col "c1" "entity_id" IntType; Pick.Right "c5", sumOut ]
                      )

                  let outerSql = Render.text PostgreSql.dialect [] outerJoin

                  Expect.isFalse
                      (outerSql.Contains("WHERE EXISTS"))
                      (sprintf "%A join must not push semi-join into right operand" outerKind)

              // 5. Composite covered keys: GROUP BY (c2, c3) joined on (c1 = c2 AND c7 = c3) -> DOES push composite semi-join!
              let leftComposite =
                  Relation.Scan(
                      "FACTS",
                      [ "ENTITY_ID", col "c1" "entity_id" IntType
                        "BUCKET", col "c7" "bucket" IntType ]
                  )

              let compositeJoin =
                  Relation.Join(
                      leftComposite,
                      partialAgg,
                      Left,
                      [ "c1", "c2"; "c7", "c3" ],
                      [ Pick.Left "c1", col "c1" "entity_id" IntType; Pick.Right "c5", sumOut ]
                  )

              let compositeSql = Render.text PostgreSql.dialect [] compositeJoin

              Expect.stringContains
                  compositeSql
                  "WHERE EXISTS (SELECT 1 FROM \"t1\" WHERE "
                  "composite covered keys push semi-join"

              Expect.stringContains compositeSql " AND " "composite semi-join compares both keys"

          // The text of a narrowed scan on each dialect (Phase 121, DECISIONS.md D49): PostgreSQL and DuckDB
          // narrow a grouped operand's scan by the joined relation's keys; SQL Server reads it as written.
          testCase "a grouped operand's scan is narrowed on PostgreSQL and DuckDB and read as written on SQL Server"
          <| fun _ ->
              let col alias name ty =
                  { Alias = alias
                    Field = Field.create name ty }

              let day =
                  Relation.Where(
                      Relation.Scan(
                          "FACTS",
                          [ "ENTITY_ID", col "c1" "entity_id" IntType; "DAY", col "c2" "day" DateType ]
                      ),
                      Scalar.Operator(Eq, Scalar.Column "c2", Scalar.Parameter 0)
                  )

              let total = col "c5" "total" FloatType

              let grouped =
                  Relation.Aggregate(
                      Relation.Scan(
                          "EVENTS",
                          [ "ENTITY_ID", col "c3" "entity_id" IntType; "VAL", col "c4" "val" FloatType ]
                      ),
                      [ "c3", col "c3" "entity_id" IntType ],
                      [ Sum, "c4", total ],
                      false
                  )

              let form =
                  Relation.Join(
                      day,
                      grouped,
                      Left,
                      [ "c1", "c3" ],
                      [ Pick.Left "c1", col "c1" "entity_id" IntType; Pick.Right "c5", total ]
                  )

              // Any dialect may withhold it; PostgreSQL withheld spells what SQL Server's text says.
              let withheld = Narrowing.withheld PostgreSql.dialect

              let narrowed =
                  "WITH 't1' AS (SELECT 'ENTITY_ID' AS 'c1', 'DAY' AS 'c2' FROM 'FACTS'), 't2' AS (SELECT 'c1', 'c2' FROM 't1' WHERE ('c2' = $1)), 't3' AS (SELECT 'ENTITY_ID' AS 'c3', 'VAL' AS 'c4' FROM 'EVENTS'), 't4' AS (SELECT 'c3', 'c4' FROM 't3' WHERE EXISTS (SELECT 1 FROM 't2' WHERE 't2'.'c1' = 't3'.'c3')), 't5' AS (SELECT 'c3' AS 'c3', sum('c4') AS 'c5' FROM 't4' GROUP BY 'c3') SELECT 't2'.'c1' AS 'c1', 't5'.'c5' AS 'c5' FROM 't2' LEFT JOIN 't5' ON 't2'.'c1' = 't5'.'c3'"
                      .Replace("'", "\"")

              let pins =
                  [ SqlServer.dialect,
                    "WITH [t1] AS (SELECT [ENTITY_ID] AS [c1], [DAY] AS [c2] FROM [FACTS]), [t2] AS (SELECT [c1], [c2] FROM [t1] WHERE ([c2] = @p0)), [t3] AS (SELECT [ENTITY_ID] AS [c3], [VAL] AS [c4] FROM [EVENTS]), [t4] AS (SELECT [c3] AS [c3], SUM([c4]) AS [c5] FROM [t3] GROUP BY [c3]) SELECT [t2].[c1] AS [c1], [t4].[c5] AS [c5] FROM [t2] LEFT JOIN [t4] ON [t2].[c1] = [t4].[c3]"
                    PostgreSql.dialect, narrowed
                    DuckDb.dialect, narrowed
                    withheld,
                    "WITH 't1' AS (SELECT 'ENTITY_ID' AS 'c1', 'DAY' AS 'c2' FROM 'FACTS'), 't2' AS (SELECT 'c1', 'c2' FROM 't1' WHERE ('c2' = $1)), 't3' AS (SELECT 'ENTITY_ID' AS 'c3', 'VAL' AS 'c4' FROM 'EVENTS'), 't4' AS (SELECT 'c3' AS 'c3', sum('c4') AS 'c5' FROM 't3' GROUP BY 'c3') SELECT 't2'.'c1' AS 'c1', 't4'.'c5' AS 'c5' FROM 't2' LEFT JOIN 't4' ON 't2'.'c1' = 't4'.'c3'"
                        .Replace("'", "\"") ]

              for d, expected in pins do
                  Expect.equal (Render.text d [ DateType ] form) expected d.Name

              Expect.isFalse (Narrowing.narrows SqlServer.dialect) "SQL Server withholds the narrowing"
              Expect.isTrue (Narrowing.narrows PostgreSql.dialect) "PostgreSQL narrows"
              Expect.isTrue (Narrowing.narrows DuckDb.dialect) "DuckDB narrows"
              Expect.isFalse (Narrowing.narrows withheld) "withheld on any dialect"
              Expect.isFalse (Narrowing.narrows (Narrowing.withheld withheld)) "withholding twice is withholding once"

              for c in [ Construct.Join Semi; Construct.EmptyList; Construct.Aggregate Sum ] do
                  Expect.equal (withheld.Refuses c) (PostgreSql.dialect.Refuses c) "its refusals are the dialect's" ]

// ---- the one write (Phase 100, DECISIONS.md D34) ----

/// A write host over the reference engine: the seed held in memory, a write applied by the reference,
/// a read run by its interpreter.
let referenceWriteHost () : WriteHost =
    let mutable held: Map<string, Table> = Map.empty

    { Host =
        { Seed =
            fun tables ->
                held <- tables
                Ok()
          Execute = fun statement -> ReferenceDialect.execute statement held |> Result.mapError HostFailure.Refused }
      Append =
        fun w ->
            match ReferenceDialect.append w held with
            | Ok tables ->
                held <- tables
                Ok w.Form.Rows.Length
            | Error e -> Error(HostFailure.Failed e) }

let private appendFixture (id: string) =
    AppendFixtures.all |> List.find (fun f -> f.Id = id)

let private written (dialect: Dialect) (id: string) : WriteStatement =
    match AppendFixtures.lower dialect (appendFixture id) with
    | Ok w -> w
    | Error e -> failtestf "%s: %A" id e

[<Tests>]
let writeTests =
    testList
        "the one write's lowering"
        [ testCase "an admitted append lowers to one multi-row INSERT, every value a parameter"
          <| fun _ ->
              let w = written d "append-two-rows"

              Expect.equal
                  w.Text
                  "INSERT INTO \"LEDGER_EVENTS\" (\"EVT_STREAM\", \"EVT_VERSION\", \"EVT_KIND\", \"EVT_PAYLOAD\") VALUES (@p0, @p1, @p2, @p3), (@p4, @p5, @p6, @p7)"
                  "the text"

              Expect.equal (w.Parameters |> List.map _.Ordinal) [ 0..7 ] "ordinals row by row"
              Expect.equal (w.Parameters |> List.map _.Marker) [ for i in 0..7 -> "@p" + string i ] "markers"

              Expect.equal
                  (w.Parameters |> List.map _.Value)
                  ((appendFixture "append-two-rows").Request.Rows |> List.concat)
                  "the values, in order"

              Expect.equal
                  (w.Parameters |> List.take 4 |> List.map _.Type)
                  [ StringType; IntType; StringType; StringType ]
                  "typed by column"

              Expect.equal w.Form.Rows [ [ 0; 1; 2; 3 ]; [ 4; 5; 6; 7 ] ] "the form"
              Expect.equal w.Form.Table "LEDGER_EVENTS" "the physical table"
              Expect.equal w.TimeoutSeconds (Some 30) "the model's timeout"

              for p in w.Parameters do
                  match p.Value with
                  | Str s when s <> "" -> Expect.isFalse (w.Text.Contains s) "no value is text"
                  | _ -> ()

          testCase "a write is a type apart from a read: it carries no result columns for a read path to expect"
          <| fun _ ->
              let members (t: System.Type) =
                  t.GetProperties() |> Array.map _.Name |> Set.ofArray

              Expect.notEqual typeof<WriteStatement> typeof<Statement> "two types"
              Expect.isFalse (members typeof<WriteStatement> |> Set.contains "Columns") "no result columns"
              Expect.isTrue (members typeof<Statement> |> Set.contains "Columns") "a read has them"

          testCase "the append is spelled in each dialect, the columns in the append's order"
          <| fun _ ->
              Expect.equal
                  (written PostgreSql.dialect "append-two-rows").Text
                  "INSERT INTO \"LEDGER_EVENTS\" (\"EVT_STREAM\", \"EVT_VERSION\", \"EVT_KIND\", \"EVT_PAYLOAD\") VALUES ($1, $2, $3, $4), ($5, $6, $7, $8)"
                  "postgresql"

              Expect.equal
                  (written SqlServer.dialect "append-two-rows").Text
                  "INSERT INTO [LEDGER_EVENTS] ([EVT_STREAM], [EVT_VERSION], [EVT_KIND], [EVT_PAYLOAD]) VALUES (@p0, @p1, @p2, @p3), (@p4, @p5, @p6, @p7)"
                  "sql server"

              Expect.equal
                  (written DuckDb.dialect "append-two-rows").Text
                  "INSERT INTO \"LEDGER_EVENTS\" (\"EVT_STREAM\", \"EVT_VERSION\", \"EVT_KIND\", \"EVT_PAYLOAD\") VALUES ($1, $2, $3, $4), ($5, $6, $7, $8)"
                  "duckdb"

              Expect.equal
                  (written d "append-columns-reordered").Text
                  "INSERT INTO \"LEDGER_EVENTS\" (\"EVT_PAYLOAD\", \"EVT_KIND\", \"EVT_VERSION\", \"EVT_STREAM\") VALUES (@p0, @p1, @p2, @p3)"
                  "reordered"

          testCase "a table stated in a schema is named in two parts"
          <| fun _ ->
              let schemaed = inSchema "ledger" [ "LEDGER_EVENTS", "events" ] SqlServer.dialect

              Expect.stringStarts
                  (written schemaed "append-two-rows").Text
                  "INSERT INTO [ledger].[events] ([EVT_STREAM]"
                  "two parts"

          testCase "an append past an engine's ceiling is refused by the dialect, by name, and lowers nowhere"
          <| fun _ ->
              match AppendFixtures.lower SqlServer.dialect (appendFixture "append-many-rows") with
              | Error(Choice2Of2(WriteRefusal.DialectRefuses(Construct.Append(700, 4), why)) as r) ->
                  Expect.stringContains why "2098" "the ceiling named"

                  match r with
                  | Choice2Of2 w -> Expect.equal (WriteRefusal.code w) "DB-WRITE-DIALECT-REFUSES" "the code"
                  | Choice1Of2 _ -> ()
              | other -> failtestf "expected the dialect's refusal, got %A" other

              Expect.isSome (SqlServer.refuses (Construct.Append(1001, 1))) "more than 1000 rows"
              Expect.isNone (SqlServer.refuses (Construct.Append(1000, 2))) "1000 rows of 2"
              Expect.isSome (PostgreSql.refuses (Construct.Append(16384, 4))) "more than 65535 values"
              Expect.isNone (PostgreSql.refuses (Construct.Append(700, 4))) "within"
              Expect.isNone (DuckDb.refuses (Construct.Append(100000, 4))) "no ceiling in process"
              Expect.isOk (AppendFixtures.lower PostgreSql.dialect (appendFixture "append-many-rows")) "postgresql"

          testCase "a parameter type the dialect cannot hold refuses the write before any text"
          <| fun _ ->
              let refusing =
                  { d with
                      Refuses =
                          fun c ->
                              match c with
                              | Construct.Parameter IntType -> Some "no ints here"
                              | _ -> None }

              match AppendFixtures.lower refusing (appendFixture "append-two-rows") with
              | Error(Choice2Of2(WriteRefusal.DialectRefuses(Construct.Parameter IntType, "no ints here"))) -> ()
              | other -> failtestf "expected the parameter refused, got %A" other

          testCase "the kit's write fixtures agree over the reference engine, or are refused as each expects"
          <| fun _ ->
              let reports = AppendFixtures.run d (referenceWriteHost ())

              for r in reports do
                  match r.Verdict with
                  | AppendVerdict.Agreed
                  | AppendVerdict.RefusedAsExpected _ -> ()
                  | other -> failtestf "%s: %A" r.Fixture other

              Expect.equal
                  (reports
                   |> List.filter (fun r -> r.Verdict = AppendVerdict.Agreed)
                   |> List.length)
                  5
                  "the five admitted appends written and read back, the 64-bit key among them"

          // The falsifier: a host that answers each write's row count and writes nothing is caught by the
          // read-back, so the agreement above is the engine's rows, not the host's word.
          testCase "the kit goes red for a host that claims a write and keeps the seed"
          <| fun _ ->
              let honest = referenceWriteHost ()

              let lying =
                  { honest with
                      Append = fun w -> Ok w.Form.Rows.Length }

              let reports = AppendFixtures.run d lying

              Expect.equal
                  (reports
                   |> List.filter (fun r ->
                       match r.Verdict with
                       | AppendVerdict.Unexpected _ -> true
                       | _ -> false)
                   |> List.length)
                  5
                  "every admitted append is caught"

          testCase "the reference applies a write: the rows follow the seed, each value in its column"
          <| fun _ ->
              let w = written d "append-columns-reordered"

              match ReferenceDialect.append w AppendFixtures.physical with
              | Ok tables ->
                  let t = tables["LEDGER_EVENTS"]
                  Expect.equal (Table.rowCount t) 3 "two seeded, one appended"

                  Expect.equal
                      (t.Columns |> List.map (fun c -> Column.cell 2 c))
                      [ Str "c"; Int 1; Str "opened"; Str "{}" ]
                      "in the table's column order"
              | Error e -> failtestf "%s" e

              Expect.isError (ReferenceDialect.append w Map.empty) "no such table" ]

// ---- Phase 107: a distinct lowered as a grouping on every column (DECISIONS.md D45) ----

/// The in-memory engine over the kit's seed.
let private seedEngine (s: Statement) : Result<Cell list list, HostFailure> =
    ReferenceDialect.execute s Fixtures.physical
    |> Result.mapError HostFailure.Refused

/// The column a fixture's distinct must be refused over through `dialect`, or `None` where it lowers: a
/// float through every dialect, a string through SQL Server's.
let private distinctRefusedOver (dialect: Dialect) (f: Fixture) : string option =
    match f.Id with
    | "distinct-float-local" -> Some "w"
    | "distinct-whole-row-local" -> Some "price"
    | _ when dialect.Name <> SqlServer.dialect.Name -> None
    | "distinct-one-column"
    | "distinct-several-columns"
    | "distinct-no-rows"
    | "distinct-then-filter"
    | "distinct-then-grouping"
    | "distinct-then-page" -> Some "channel"
    | "distinct-white-space" -> Some "note"
    | _ -> None

let private shippedDialects =
    [ d; SqlServer.dialect; PostgreSql.dialect; DuckDb.dialect ]

[<Tests>]
let distinctTests =
    testList
        "a distinct lowered as a grouping on every column (Phase 107)"
        [ testCase "each distinct fixture agrees with the reference through every shipped dialect, lowered or not"
          <| fun _ ->
              for dialect in shippedDialects do
                  for f in Fixtures.distincts do
                      let r = Kit.runFixture dialect seedEngine f
                      Expect.equal r.Verdict Verdict.Agreed (sprintf "%s through %s" f.Id dialect.Name)

                      match distinctRefusedOver dialect f, r.Boundary with
                      | Some column, Some(Refusal.DistinctNotLowered(_, named, why)) ->
                          Expect.equal named column (sprintf "%s through %s: the column named" f.Id dialect.Name)
                          Expect.isNonEmpty why "a reason is given"
                      | Some column, other ->
                          failtestf
                              "%s through %s: expected a refusal naming '%s', got %A"
                              f.Id
                              dialect.Name
                              column
                              other
                      | None, Some(Refusal.DistinctNotLowered _ as refused) ->
                          failtestf "%s through %s: refused %A" f.Id dialect.Name refused
                      | None, _ -> ()

          testCase "an admitted distinct lowers to one statement with no step left, and carries no request text"
          <| fun _ ->
              for dialect in shippedDialects do
                  for f in Fixtures.distincts do
                      if Option.isNone (distinctRefusedOver dialect f) then
                          // The fixture without the kit's closing limit, which an unordered read leaves local.
                          let pipeline =
                              match List.rev f.Pipeline with
                              | Limit _ :: rest when not f.Ordered -> List.rev rest
                              | _ -> f.Pipeline

                          match
                              FoldSplit.lowerUnchecked Fixtures.model dialect [] (Ref f.Source) pipeline f.Bindings None
                          with
                          | Error r -> failtestf "%s through %s: %s" f.Id dialect.Name (Refusal.describe r)
                          | Ok l ->
                              Expect.isEmpty l.Suffix (sprintf "%s through %s: nothing left" f.Id dialect.Name)

                              Expect.isNone
                                  (PlacementLaws.requestTextIn dialect Fixtures.model l.Statement)
                                  (sprintf "%s through %s: no request text" f.Id dialect.Name)

                              if dialect.Name = d.Name then
                                  Expect.isNone
                                      (textOffence Fixtures.model l.Statement)
                                      (f.Id + ": the text writes no value")

          testCase "a distinct renders as a grouping on every column, with no aggregate and no HAVING"
          <| fun _ ->
              let l = lower [ Project [ "s", "s"; "b", "b" ]; Distinct ] Bindings.none
              Expect.isEmpty l.Suffix "nothing left"

              match l.Statement.Form with
              | Relation.Aggregate(Relation.Select(_, columns), keys, [], false) ->
                  Expect.equal (keys |> List.map snd) (columns |> List.map snd) "keyed by every column, in order"
              | other -> failtestf "the form: %A" other

              Expect.stringContains l.Statement.Text "GROUP BY" "a grouping"
              Expect.isFalse (l.Statement.Text.Contains "HAVING") "no HAVING: a distinct over no rows answers none"

          testCase "a refused distinct names its column and reason, never a bare verb, and its remedy runs it locally"
          <| fun _ ->
              let refusal =
                  match
                      FoldSplit.lowerUnchecked
                          Fixtures.model
                          SqlServer.dialect
                          []
                          (Ref "orders")
                          [ Project [ "cust", "cust"; "channel", "channel" ]; Distinct ]
                          Bindings.none
                          None
                  with
                  | Ok l -> l.Split.Boundary
                  | Error r -> failtestf "%A" r

              match refusal with
              | Some(Refusal.DistinctNotLowered(2, "channel", why) as r) ->
                  Expect.stringContains why "collation" "SQL Server's reason"
                  Expect.stringContains (Refusal.describe r) "'channel'" "the description names the column"
                  Expect.equal (Refusal.tag r) "distinctNotLowered" "its own tag"

                  match (Refusal.remedy r).Action with
                  | RemedyAction.EvaluateInMemory "distinct" -> ()
                  | other -> failtestf "the remedy: %A" other
              | other -> failtestf "the boundary: %A" other

              for dialect in [ PostgreSql.dialect; DuckDb.dialect; d ] do
                  Expect.isNone
                      (dialect.Refuses(Construct.Distinct StringType))
                      (dialect.Name + " compares strings exactly")

              for dialect in shippedDialects do
                  for ty in [ IntType; DecimalType; BoolType; DateType; TimestampType TimeUnit.Seconds ] do
                      Expect.isNone
                          (dialect.Refuses(Construct.Distinct ty))
                          (sprintf "%s compares a %A as the reference does" dialect.Name ty)

          testCase "the distinct law goes red over an engine whose grouping keeps every row (its falsifier)"
          <| fun _ ->
              let keepAll =
                  rewrite (fun r ->
                      match r with
                      | Relation.Aggregate(input, keys, [], _) -> Relation.Select(input, keys)
                      | other -> other)

              let duplicating: PlacementLaws.Executor =
                  fun statement tables ->
                      ReferenceDialect.execute
                          { statement with
                              Form = keepAll statement.Form }
                          tables

              let law =
                  PlacementLaws.laws d duplicating seed iterations
                  |> List.find (fun r -> r.Law.StartsWith "a distinct lowers only over columns")

              Expect.isFalse law.Passed "a duplicate row kept is caught" ]

// ---- Phase 103: a step left over that reads across rows, over a row-capped statement (DECISIONS.md D36) ----

/// The eight pipelines over a 1,000-row table inserted in shuffled order, under a declared `MaxRows`
/// of 100: `cat = id % 3`, `k = id % 250`, `tag` one of two, `v = (id * 37) % 101 + 1`. Every pipeline
/// starts with a filter that lowers and keeps 667 rows.
module private RowCap =

    let maxRows = 100

    let col (id: string) (name: string) (ty: ColumnType) : ModelNode =
        { Id = id
          Kind = NodeKind.Column(ColumnSpec.create name (name.ToUpperInvariant()) ty "public")
          Children = [] }

    let model: ModelNode =
        { Id = "m:rowcap"
          Kind =
            NodeKind.Model
                { Name = "rowcap"
                  Classifications = [ "public" ]
                  Recordable = [ "public" ] }
          Children =
            [ { Id = "s:rowcap"
                Kind = NodeKind.Source { Name = "rowcap"; Fingerprint = None }
                Children =
                  [ { Id = "t:events"
                      Kind = NodeKind.Table { Name = "events"; Physical = "EVENTS" }
                      Children =
                        [ col "c:id" "id" IntType
                          col "c:cat" "cat" IntType
                          col "c:k" "k" IntType
                          col "c:tag" "tag" StringType
                          col "c:v" "v" IntType ] } ] }
              { Id = "l:rowcap"
                Kind =
                  NodeKind.Limit
                      { Name = "rowcap"
                        MaxRows = maxRows
                        MaxJoins = Some 0
                        MaxGroupKeys = Some 2
                        MinGroupSize = None
                        TimeoutSeconds = Some 30 }
                Children = [] } ] }

    /// `ids` as the table's rows, in that order.
    let tableOf (ids: int list) : Table =
        { Schema =
            [ Field.create "id" IntType
              Field.create "cat" IntType
              Field.create "k" IntType
              Field.create "tag" StringType
              Field.create "v" IntType ]
          Columns =
            [ Sample.column "id" IntType [ for i in ids -> Int i ]
              Sample.column "cat" IntType [ for i in ids -> Int(i % 3) ]
              Sample.column "k" IntType [ for i in ids -> Int(i % 250) ]
              Sample.column "tag" StringType [ for i in ids -> Str(if i % 2 = 0 then "even" else "odd") ]
              Sample.column "v" IntType [ for i in ids -> Int((i * 37) % 101 + 1) ] ] }

    /// 1 to `n` in an order shuffled by a fixed seed.
    let shuffled (n: int) : int list =
        let a = [| 1..n |]
        let rng = System.Random 103

        for i in n - 1 .. -1 .. 1 do
            let j = rng.Next(i + 1)
            let t = a[i]
            a[i] <- a[j]
            a[j] <- t

        List.ofArray a

    let subject: Subject =
        { Principal = "analyst"
          Attributes = Map.empty
          Grants =
            [ { Classification = "public"
                Level = GrantLevel.RowLevel } ] }

    let kept = Filter(Binary(Ne, Col "cat", Lit(Int 0)))

    let running: Transform =
        Window
            { PartitionBy = []
              OrderBy = [ "id", Asc ]
              Fn = CumulSum
              Of = "v"
              As = "run" }

    let page (n: int) = Limit(Slot.Lit n, Slot.Lit 0)

    /// The eight cases: id, pipeline, and whether the split leaves a step that reads across rows. A distinct
    /// over an exact column lowers (DECISIONS.md D45), so 3 and 3b leave none; over a float it does not (3c).
    let cases: (string * Transform list * bool) list =
        [ "1 sort, running sum, limit", [ kept; Sort [ Slot.Lit "id", Asc ]; running; page 10 ], true
          "2 running sum, sort, limit", [ kept; running; Sort [ Slot.Lit "id", Asc ]; page 10 ], true
          "2b running sum, sort descending, limit", [ kept; running; Sort [ Slot.Lit "id", Desc ]; page 10 ], true
          "3 project, distinct, limit", [ kept; Project [ "k", "k" ]; Distinct; page 100 ], false
          "3b project, distinct, sort, limit",
          [ kept; Project [ "k", "k" ]; Distinct; Sort [ Slot.Lit "k", Asc ]; page 20 ],
          false
          "3c a float, distinct, limit",
          [ kept
            Derive("f", Cast(FloatType, Col "k"))
            Project [ "f", "f" ]
            Distinct
            page 100 ],
          true
          "4 control: sort, limit", [ kept; Sort [ Slot.Lit "id", Asc ]; page 10 ], false
          "5 pivot, limit",
          [ kept
            Pivot
                { Index = [ "cat" ]
                  On = "tag"
                  Values = "v"
                  Agg = Sum }
            page 10 ],
          true ]

    let admitted (pipeline: Transform list) =
        match Policy.admit model subject (Ref "events") pipeline with
        | Ok a -> a
        | Error r -> failtestf "admit: %s" (Policy.describe r)

    let reference (table: Table) (pipeline: Transform list) =
        PlacementLaws.reference
            { Model = model
              Source = Ref "events"
              Pipeline = pipeline
              Operands = []
              Bindings = Bindings.none
              Tables = Map.ofList [ "events", table ] }

    let physical (table: Table) =
        PlacementLaws.physicalTables model (Map.ofList [ "events", table ])

    let lowered (dialect: Dialect) (pipeline: Transform list) =
        match FoldSplit.lower (admitted pipeline) dialect Bindings.none with
        | Ok l -> l
        | Error r -> failtestf "lower: %s" (Refusal.describe r)

    let rows (l: Lowered) (table: Table) =
        match ReferenceDialect.execute l.Statement (physical table) with
        | Ok rows -> rows
        | Error e -> failtestf "execute: %A" e

    let unresolved (n: string) : Result<Table, EvalError> = Error(UnresolvedSource n)

    /// The read through `FoldSplit.answer`, over the reference engine.
    let answer (table: Table) (pipeline: Transform list) =
        let l = lowered d pipeline
        l, FoldSplit.answer l unresolved Bindings.none (rows l table)

    /// The bound limit parameter of a statement that ends in a page.
    let limitOf (l: Lowered) =
        match l.Statement.Form with
        | Relation.Ordered(_, _, at, _) -> l.Statement.Parameters[at].Value
        | other -> failtestf "no page: %A" other

    let ofTag (tag: string) =
        Filter(Binary(Eq, ApplyFn(Lower, [ Col "tag" ]), Lit(Str tag)))

    /// The read over `table` whole, as the cut law takes it.
    let caseOf (table: Table) (pipeline: Transform list) : PlacementCase =
        { Model = model
          Source = Ref "events"
          Pipeline = (admitted pipeline).Pipeline
          Operands = []
          Bindings = Bindings.none
          Tables = Map.ofList [ "events", table ] }

// ---- an append-only table's creation, the typed conflict, and the stream reads (Phase 101, D40) ----

let private created (dialect: Dialect) : CreateStatement =
    match StreamFixtures.create dialect with
    | Ok c -> c
    | Error e -> failtestf "%s: %s" dialect.Name e

let private readOf (dialect: Dialect) (id: string) : Lowered =
    let _, pipeline, bindings =
        StreamFixtures.reads |> List.find (fun (i, _, _) -> i = id)

    match StreamFixtures.lowerRead dialect pipeline bindings with
    | Ok l -> l
    | Error e -> failtestf "%s %s: %s" dialect.Name id e

let private conflictStatement (dialect: Dialect) : WriteStatement =
    match StreamFixtures.lowerAppend dialect StreamFixtures.conflicting with
    | Ok w -> w
    | Error e -> failtestf "%s: %s" dialect.Name e

[<Tests>]
let streamTests =
    testList
        "an append-only table's creation, the typed conflict, and the stream reads"
        [ testCase "the creation names every column in model order, the key's columns NOT NULL, and the key"
          <| fun _ ->
              let c = created d

              Expect.equal
                  c.Text
                  "CREATE TABLE IF NOT EXISTS \"STORE_EVENTS\" (\"EVT_POSITION\" int NULL, \"EVT_STREAM\" string NOT NULL, \"EVT_SEQUENCE\" int NOT NULL, \"EVT_KIND\" string NULL, \"EVT_PAYLOAD\" string NULL, PRIMARY KEY (\"EVT_STREAM\", \"EVT_SEQUENCE\"))"
                  "the reference's text"

              Expect.equal c.Form.Table "STORE_EVENTS" "the physical table"
              Expect.equal c.Form.Key [ "EVT_STREAM"; "EVT_SEQUENCE" ] "the key, in key order"

              Expect.equal
                  (c.Form.Columns |> List.filter _.InKey |> List.map _.Name)
                  [ "EVT_STREAM"; "EVT_SEQUENCE" ]
                  "the key's columns"

          testCase "each engine's creation is idempotent where the engine allows it, and names the key"
          <| fun _ ->
              Expect.equal
                  (created PostgreSql.dialect).Text
                  "CREATE TABLE IF NOT EXISTS \"STORE_EVENTS\" (\"EVT_POSITION\" integer NULL, \"EVT_STREAM\" text NOT NULL, \"EVT_SEQUENCE\" integer NOT NULL, \"EVT_KIND\" text NULL, \"EVT_PAYLOAD\" text NULL, PRIMARY KEY (\"EVT_STREAM\", \"EVT_SEQUENCE\"))"
                  "postgresql"

              Expect.equal
                  (created DuckDb.dialect).Text
                  "CREATE TABLE IF NOT EXISTS \"STORE_EVENTS\" (\"EVT_POSITION\" INTEGER NULL, \"EVT_STREAM\" VARCHAR NOT NULL, \"EVT_SEQUENCE\" INTEGER NOT NULL, \"EVT_KIND\" VARCHAR NULL, \"EVT_PAYLOAD\" VARCHAR NULL, PRIMARY KEY (\"EVT_STREAM\", \"EVT_SEQUENCE\"))"
                  "duckdb"

              Expect.equal
                  (created SqlServer.dialect).Text
                  "IF OBJECT_ID(N'[STORE_EVENTS]', N'U') IS NULL CREATE TABLE [STORE_EVENTS] ([EVT_POSITION] int NULL, [EVT_STREAM] nvarchar(256) COLLATE Latin1_General_100_BIN2 NOT NULL, [EVT_SEQUENCE] int NOT NULL, [EVT_KIND] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL, [EVT_PAYLOAD] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL, PRIMARY KEY ([EVT_STREAM], [EVT_SEQUENCE]))"
                  "sqlserver: no IF NOT EXISTS, so OBJECT_ID guards it"

          testCase "a table stated in a schema is created under its two-part name"
          <| fun _ ->
              match
                  SchemaTables.state
                      [ { Physical = "STORE_EVENTS"
                          Schema = "store"
                          Name = "events" } ]
                      SqlServer.dialect
              with
              | Error e -> failtest e
              | Ok stated ->
                  Expect.stringStarts
                      (created stated).Text
                      "IF OBJECT_ID(N'[store].[events]', N'U') IS NULL CREATE TABLE [store].[events] ("
                      "two parts, in the guard and in the creation"

          testCase "only a table the model marks append-only under a key is created"
          <| fun _ ->
              let refusal table =
                  match Append.table AppendFixtures.model table with
                  | Ok _ -> failtestf "%s was admitted" table
                  | Error r -> Append.code r

              Expect.equal (refusal "accounts") "DB-WRITE-NOT-APPEND-ONLY" "not marked"
              Expect.equal (refusal "drafts") "DB-WRITE-UNKEYED" "marked with no key"
              Expect.equal (refusal "returns") "DB-WRITE-TABLE-UNKNOWN" "not held"

          testCase "SQL Server refuses by name a key column no engine type holds, and a key past 900 bytes"
          <| fun _ ->
              let form (key: (string * ColumnType) list) : CreateForm =
                  { Table = "T"
                    Columns = key |> List.map (fun (n, t) -> { Name = n; Type = t; InKey = true })
                    Key = key |> List.map fst }

              match SqlServer.renderCreate "[T]" (form [ "at", TimestampType TimeUnit.Nanoseconds ]) with
              | Error why -> Expect.stringContains why "'at'" "names the column"
              | Ok text -> failtestf "created: %s" text

              match SqlServer.renderCreate "[T]" (form [ "a", StringType; "b", StringType ]) with
              | Error why -> Expect.stringContains why "900" "names the limit"
              | Ok text -> failtestf "created: %s" text

              Expect.isOk (SqlServer.renderCreate "[T]" (form [ "a", StringType; "n", IntType ])) "a string and an int"

          testCase "an engine error carrying the dialect's key code is a conflict; any other is the engine's failure"
          <| fun _ ->
              for dialect, code in
                  [ PostgreSql.dialect, "23505"
                    SqlServer.dialect, "2627"
                    SqlServer.dialect, "2601"
                    DuckDb.dialect, "Constraint" ] do
                  let w = conflictStatement dialect

                  match Write.classify dialect w { Code = code; Message = "duplicate" } with
                  | WriteFailure.Conflict(table, c) ->
                      Expect.equal (table, c) ("STORE_EVENTS", code) dialect.Name
                      Expect.equal (WriteFailure.code (WriteFailure.Conflict(table, c))) "DB-WRITE-CONFLICT" "code"
                  | other -> failtestf "%s %s: %A" dialect.Name code other

              let other =
                  { Code = "08006"
                    Message = "connection lost" }

              match Write.classify PostgreSql.dialect (conflictStatement PostgreSql.dialect) other with
              | WriteFailure.Failed e as f ->
                  Expect.equal e other "the engine's error, as it is"
                  Expect.equal (WriteFailure.code f) "DB-WRITE-FAILED" "code"
              | f -> failtestf "%A" f

              Expect.isEmpty ReferenceDialect.dialect.KeyConflictCodes "the reference keeps no key"

          testCase "Write.run answers the rows written, or the executor's error classified"
          <| fun _ ->
              let w = conflictStatement SqlServer.dialect

              Expect.equal (Write.run SqlServer.dialect (fun _ -> Ok 2) w) (Ok 2) "written"

              Expect.equal
                  (Write.run SqlServer.dialect (fun _ -> Error { Code = "2627"; Message = "PK" }) w)
                  (Error(WriteFailure.Conflict("STORE_EVENTS", "2627")))
                  "a conflict"

          testCase "both stream reads lower whole: one statement, nothing left after it, no row cap"
          <| fun _ ->
              for dialect in [ d; PostgreSql.dialect; SqlServer.dialect; DuckDb.dialect ] do
                  for id, _, _ in StreamFixtures.reads do
                      let l = readOf dialect id
                      Expect.isEmpty l.Suffix (sprintf "%s %s: nothing left" dialect.Name id)
                      Expect.isNone l.Statement.RowCap (sprintf "%s %s: no cap" dialect.Name id)

          testCase "a stream's range reads as a filter on the stream and its sequence, ordered and limited"
          <| fun _ ->
              let l = readOf PostgreSql.dialect "stream-range"

              Expect.equal
                  l.Statement.Text
                  "SELECT \"c1\", \"c2\", \"c3\", \"c4\", \"c5\" FROM (SELECT \"c1\", \"c2\", \"c3\", \"c4\", \"c5\" FROM (SELECT \"EVT_POSITION\" AS \"c1\", (\"EVT_STREAM\" COLLATE \"C\") AS \"c2\", \"EVT_SEQUENCE\" AS \"c3\", (\"EVT_KIND\" COLLATE \"C\") AS \"c4\", (\"EVT_PAYLOAD\" COLLATE \"C\") AS \"c5\" FROM \"STORE_EVENTS\") AS \"t2\" WHERE ((\"c2\" = ($1 COLLATE \"C\")) AND ((\"c3\" >= $2) AND (\"c3\" <= $3)))) AS \"t1\" ORDER BY \"c3\" ASC NULLS LAST LIMIT $4 OFFSET $5"
                  "postgresql"

              Expect.equal
                  (l.Statement.Parameters |> List.map _.Value)
                  [ Str "a"; Int 2; Int 3; Int 100; Int 0 ]
                  "every value a parameter"

              Expect.equal
                  (readOf SqlServer.dialect "stream-range").Statement.Text
                  "SELECT [c1], [c2], [c3], [c4], [c5] FROM (SELECT [c1], [c2], [c3], [c4], [c5] FROM (SELECT [EVT_POSITION] AS [c1], [EVT_STREAM] AS [c2], [EVT_SEQUENCE] AS [c3], [EVT_KIND] AS [c4], [EVT_PAYLOAD] AS [c5] FROM [STORE_EVENTS]) AS [t2] WHERE (([c2] = @p0) AND (([c3] >= @p1) AND ([c3] <= @p2)))) AS [t1] WHERE @p3 > 0 ORDER BY CASE WHEN [c3] IS NULL THEN 1 ELSE 0 END, [c3] ASC OFFSET @p4 ROWS FETCH NEXT (SELECT CASE WHEN @p3 > 0 THEN @p3 ELSE 1 END) ROWS ONLY"
                  "sqlserver"

          testCase "rows across streams after a position read as a filter on the position, ordered and limited"
          <| fun _ ->
              let l = readOf PostgreSql.dialect "feed-after"

              Expect.equal
                  l.Statement.Text
                  "SELECT \"c1\", \"c2\", \"c3\", \"c4\", \"c5\" FROM (SELECT \"c1\", \"c2\", \"c3\", \"c4\", \"c5\" FROM (SELECT \"EVT_POSITION\" AS \"c1\", (\"EVT_STREAM\" COLLATE \"C\") AS \"c2\", \"EVT_SEQUENCE\" AS \"c3\", (\"EVT_KIND\" COLLATE \"C\") AS \"c4\", (\"EVT_PAYLOAD\" COLLATE \"C\") AS \"c5\" FROM \"STORE_EVENTS\") AS \"t2\" WHERE (\"c1\" > $1)) AS \"t1\" ORDER BY \"c1\" ASC NULLS LAST LIMIT $2 OFFSET $3"
                  "postgresql"

              Expect.equal
                  (readOf SqlServer.dialect "feed-after").Statement.Text
                  "SELECT [c1], [c2], [c3], [c4], [c5] FROM (SELECT [c1], [c2], [c3], [c4], [c5] FROM (SELECT [EVT_POSITION] AS [c1], [EVT_STREAM] AS [c2], [EVT_SEQUENCE] AS [c3], [EVT_KIND] AS [c4], [EVT_PAYLOAD] AS [c5] FROM [STORE_EVENTS]) AS [t2] WHERE ([c1] > @p0)) AS [t1] WHERE @p1 > 0 ORDER BY CASE WHEN [c1] IS NULL THEN 1 ELSE 0 END, [c1] ASC OFFSET @p2 ROWS FETCH NEXT (SELECT CASE WHEN @p1 > 0 THEN @p1 ELSE 1 END) ROWS ONLY"
                  "sqlserver"

          testCase "the reference answers both reads after the first append"
          <| fun _ ->
              let positions id =
                  let _, p, b = StreamFixtures.reads |> List.find (fun (i, _, _) -> i = id)

                  match StreamFixtures.expected p b with
                  | Ok t ->
                      match Table.tryColumn "position" t with
                      | Some c -> Column.toCells c
                      | None -> failtest "no position"
                  | Error e -> failtest e

              Expect.equal (positions "stream-range") [ Int 3; Int 4 ] "stream a, sequences 2 and 3"
              Expect.equal (positions "feed-after") [ Int 3; Int 4; Int 5 ] "every stream, after position 2" ]

[<Tests>]
let rowCapTests =
    let table = RowCap.tableOf (RowCap.shuffled 1000)

    let expectedRefusals =
        Map.ofList
            [ "1 sort, running sum, limit", (2, "sort")
              "2 running sum, sort, limit", (2, "window")
              "2b running sum, sort descending, limit", (2, "window")
              "3c a float, distinct, limit", (6, "distinct")
              "5 pivot, limit", (3, "pivot") ]

    testList
        "a row-capped statement with steps left over (Phase 103)"
        [ testCase "the cut law holds over generated reads above their cap, reaching agreed, trimmed and refused"
          <| fun _ ->
              let results = PlacementLaws.cutLaws d ReferenceDialect.execute seed iterations
              census "the cut law (reference dialect)" results
              Expect.isEmpty (failed results) "the cut law holds, and reaches every outcome"

          testCase "the cut law holds through every shipped dialect's lowering, over the reference engine"
          <| fun _ ->
              for dialect in [ SqlServer.dialect; PostgreSql.dialect; DuckDb.dialect ] do
                  let results = PlacementLaws.cutLaws dialect ReferenceDialect.execute seed iterations
                  census (sprintf "the cut law (%s, reference engine)" dialect.Name) results
                  Expect.isEmpty (failed results) (dialect.Name + ": the cut law holds")

          testCase "the cut law goes red over an engine that drops a row (its falsifier)"
          <| fun _ ->
              let dropping: PlacementLaws.Executor =
                  fun statement tables ->
                      ReferenceDialect.execute statement tables
                      |> Result.map (fun rows -> if List.length rows > 1 then List.tail rows else rows)

              let results = PlacementLaws.cutLaws d dropping seed iterations
              Expect.isFalse (results |> List.head |> _.Passed) "a dropped row is caught"

          testCase
              "an unordered closing limit may keep any rows the read keeps before it, and only those, as many as the reference's (D36)"
          <| fun _ ->
              // Twenty rows, under the cap of 100: nothing is cut. The limit no sort orders is the split's
              // boundary, so the statement asks for three rows in whatever order the engine reads them. The
              // engine here reads the table's rows in the reverse of the reference's order.
              let ids = RowCap.shuffled 20
              let small = RowCap.tableOf ids
              let otherOrder = RowCap.tableOf (List.rev ids)
              let unordered = [ RowCap.kept; RowCap.page 3 ]
              let l = RowCap.lowered d unordered

              Expect.equal
                  l.Split.Boundary
                  (Some(Refusal.UnorderedLimit 2))
                  "the closing limit is the boundary, unordered"

              let verdict (c: PlacementCase) (l: Lowered) (answerOf: Lowered) (rows: Cell list list) =
                  PlacementLaws.cutVerdict
                      c
                      l
                      (List.length rows)
                      (FoldSplit.answer answerOf RowCap.unresolved Bindings.none rows)

              let reversed = RowCap.rows l otherOrder
              let c = RowCap.caseOf small unordered

              // The probe: the engine's other order keeps other rows than the reference does.
              match FoldSplit.answer l RowCap.unresolved Bindings.none reversed with
              | Ok a ->
                  Expect.isFalse
                      (Kit.agrees false (Ok a.Table) (RowCap.reference small unordered))
                      "the reversed order keeps other rows than the reference's"
              | other -> failtestf "reversed: %A" other

              Expect.equal (verdict c l l reversed) PlacementLaws.CutVerdict.Agreed "any rows the read keeps"

              // A row the read does not keep: every value moved off the table's.
              let moved =
                  reversed
                  |> List.map (
                      List.map (function
                          | Int v -> Int(v + 1000)
                          | cell -> cell)
                  )

              match verdict c l l moved with
              | PlacementLaws.CutVerdict.Broken _ -> ()
              | other -> failtestf "a row the read does not keep: %A" other

              // Fewer rows than the reference answers: read through a limit of two.
              match verdict c l (RowCap.lowered d [ RowCap.kept; RowCap.page 2 ]) reversed with
              | PlacementLaws.CutVerdict.Broken _ -> ()
              | other -> failtestf "too few rows: %A" other

              // A closing limit a sort orders still takes the reference's rows exactly: the same rows read
              // through the unordered limit are rows the read keeps, but not the ones its order keeps.
              let sorted =
                  [ RowCap.kept; RowCap.ofTag "even"; Sort [ Slot.Lit "id", Asc ]; RowCap.page 3 ]

              let ls = RowCap.lowered d sorted
              let evenRows = RowCap.rows ls otherOrder
              let unsorted = RowCap.lowered d [ RowCap.kept; RowCap.ofTag "even"; RowCap.page 3 ]

              match FoldSplit.answer unsorted RowCap.unresolved Bindings.none evenRows with
              | Ok a ->
                  Expect.isFalse
                      (Kit.agrees false (Ok a.Table) (RowCap.reference small sorted))
                      "the unordered rows are not the sorted read's"
              | other -> failtestf "unsorted: %A" other

              match verdict (RowCap.caseOf small sorted) ls unsorted evenRows with
              | PlacementLaws.CutVerdict.Broken _ -> ()
              | other -> failtestf "an ordered limit answered with other rows: %A" other

          testCase "the eight pipelines over 1,000 rows take the cut law's verdict"
          <| fun _ ->
              for id, pipeline, across in RowCap.cases do
                  let l = RowCap.lowered d pipeline
                  let rows = RowCap.rows l table

                  let c = RowCap.caseOf table pipeline

                  match
                      PlacementLaws.cutVerdict
                          c
                          l
                          (List.length rows)
                          (FoldSplit.answer l RowCap.unresolved Bindings.none rows)
                  with
                  | PlacementLaws.CutVerdict.Refused _ when across -> ()
                  | PlacementLaws.CutVerdict.Agreed when not across -> ()
                  | other -> failtestf "%s: %A" id other

          testCase "each pipeline whose suffix reads across a cut result is refused, naming the cap and the step"
          <| fun _ ->
              for id, pipeline, across in RowCap.cases do
                  let l, answered = RowCap.answer table pipeline

                  match answered, Map.tryFind id expectedRefusals with
                  | Error(Unanswered.RowCapReached r), Some(step, verb) ->
                      Expect.isTrue across id

                      Expect.equal
                          (r.MaxRows, r.Step, r.Verb)
                          (RowCap.maxRows, step, verb)
                          (id + ": the cap, and the first step that reads across rows")

                      Expect.equal (FoldSplit.acrossRows l) (Some(step, verb)) (id + ": known before the rows are read")

                      Expect.stringContains
                          (RowCapReached.describe r)
                          "raise the declared row limit"
                          (id + ": the remedies")
                  | Ok a, None ->
                      // the control: nothing left after the split, so nothing was cut
                      Expect.isFalse across id
                      Expect.equal a.TrimmedAt None id

                      Expect.isTrue
                          (Kit.agrees false (Ok a.Table) (RowCap.reference table pipeline))
                          (id + ": agrees with the reference over the whole table")
                  | other, _ -> failtestf "%s: %A" id other

          testCase "a running sum over the table's declared key lowers whole, so its cap is never met (D39)"
          <| fun _ ->
              // The events keyed by id: the running sum's order is total, so it lowers, nothing is left
              // after the split, and the cut never reaches it.
              let keyed =
                  let rec add (n: ModelNode) =
                      match n.Kind with
                      | NodeKind.Table _ ->
                          { n with
                              Children =
                                  n.Children
                                  @ [ { Id = "k:events"
                                        Kind =
                                          NodeKind.Key(
                                              { Name = "event"
                                                ColumnIds = [ "c:id" ] }
                                              : KeySpec
                                          )
                                        Children = [] } ] }
                      | _ ->
                          { n with
                              Children = n.Children |> List.map add }

                  add RowCap.model

              let running =
                  Window
                      { PartitionBy = []
                        OrderBy = [ "id", Asc ]
                        Fn = RowNumber
                        Of = "id"
                        As = "pos" }

              let pipeline = [ RowCap.kept; running; Sort [ Slot.Lit "id", Asc ]; RowCap.page 10 ]

              let admitted =
                  match Policy.admit keyed RowCap.subject (Ref "events") pipeline with
                  | Ok a -> a
                  | Error r -> failtestf "admit: %s" (Policy.describe r)

              for dialect in [ d; SqlServer.dialect; PostgreSql.dialect; DuckDb.dialect ] do
                  match FoldSplit.lower admitted dialect Bindings.none with
                  | Error r -> failtestf "%s: %s" dialect.Name (Refusal.describe r)
                  | Ok l ->
                      Expect.isEmpty l.Suffix (dialect.Name + ": the window lowers")
                      Expect.equal (FoldSplit.acrossRows l) None (dialect.Name + ": no step reads across a cut")

              let l =
                  match FoldSplit.lower admitted d Bindings.none with
                  | Ok l -> l
                  | Error r -> failtestf "%s" (Refusal.describe r)

              let physical = PlacementLaws.physicalTables keyed (Map.ofList [ "events", table ])

              match ReferenceDialect.execute l.Statement physical with
              | Error e -> failtestf "execute: %A" e
              | Ok rows ->
                  match FoldSplit.answer l RowCap.unresolved Bindings.none rows with
                  | Ok a ->
                      let whole =
                          PlacementLaws.reference
                              { Model = keyed
                                Source = Ref "events"
                                Pipeline = pipeline
                                Operands = []
                                Bindings = Bindings.none
                                Tables = Map.ofList [ "events", table ] }

                      Expect.isTrue
                          (Kit.agrees true (Ok a.Table) whole)
                          "agrees with the reference over the whole table"
                  | Error e -> failtestf "the lowered window met the cap: %A" e

          testCase "the reader that does not know of the cut refuses the cut result, rather than handing it back"
          <| fun _ ->
              for id, pipeline, across in RowCap.cases do
                  if across then
                      let l = RowCap.lowered d pipeline
                      let rows = RowCap.rows l table
                      Expect.equal (List.length rows) (RowCap.maxRows + 1) (id + ": the sentinel row came back")
                      Expect.isError (Statement.toTable l.Statement rows) (id + ": toTable refuses a cut result")

          testCase "the sentinel: one row past the cap with steps left, and the statement unchanged with nothing left"
          <| fun _ ->
              let _, case1, _ = RowCap.cases |> List.head

              for dialect in [ d; SqlServer.dialect; PostgreSql.dialect; DuckDb.dialect ] do
                  let l = RowCap.lowered dialect case1
                  Expect.equal l.Statement.RowCap (Some RowCap.maxRows) (dialect.Name + ": the cap is stated")
                  Expect.equal (RowCap.limitOf l) (Int(RowCap.maxRows + 1)) (dialect.Name + ": the sentinel")

                  Expect.equal
                      (PlacementLaws.requestTextIn dialect RowCap.model l.Statement)
                      None
                      (dialect.Name + ": the widened limit is a parameter, never text")

              // Nothing left after the split: the statement is what it was before Phase 103.
              let control =
                  RowCap.lowered d [ RowCap.kept; Sort [ Slot.Lit "id", Asc ]; RowCap.page 10 ]

              Expect.equal control.Statement.RowCap None "nothing left, no cap stated"
              Expect.isEmpty control.Suffix "nothing left"

              Expect.equal
                  control.Statement.Text
                  ("SELECT \"c1\", \"c2\", \"c3\", \"c4\", \"c5\" FROM (SELECT \"c1\", \"c2\", \"c3\", \"c4\", \"c5\" FROM "
                   + "(SELECT \"ID\" AS \"c1\", \"CAT\" AS \"c2\", \"K\" AS \"c3\", \"TAG\" AS \"c4\", \"V\" AS \"c5\" FROM \"EVENTS\") AS \"t2\" "
                   + "WHERE (\"c2\" <> @p0)) AS \"t1\" ORDER BY CASE WHEN \"c1\" IS NULL THEN 1 ELSE 0 END, \"c1\" ASC LIMIT @p1 OFFSET @p2")
                  "the statement's text, as before Phase 103"

              Expect.equal
                  (control.Statement.Parameters |> List.map _.Value)
                  [ Int 0; Int 10; Int 0 ]
                  "its values, as before Phase 103"

          testCase "at the cap exactly the read is answered, one row past it is refused, and within it agrees"
          <| fun _ ->
              let read (keep: int) =
                  let pipeline =
                      [ Filter(Binary(Le, Col "id", Lit(Int keep)))
                        Sort [ Slot.Lit "id", Asc ]
                        RowCap.running
                        RowCap.page 10 ]

                  pipeline, snd (RowCap.answer table pipeline)

              for keep in [ 90; RowCap.maxRows ] do
                  match read keep with
                  | pipeline, Ok a ->
                      Expect.equal a.TrimmedAt None (sprintf "%d rows: nothing cut" keep)

                      Expect.isTrue
                          (Kit.agrees true (Ok a.Table) (RowCap.reference table pipeline))
                          (sprintf "%d rows: the reference's answer" keep)
                  | _, other -> failtestf "%d rows: %A" keep other

              match read (RowCap.maxRows + 1) with
              | _, Error(Unanswered.RowCapReached r) ->
                  Expect.equal (r.MaxRows, r.Step, r.Verb) (RowCap.maxRows, 2, "sort") "one row past the cap"
              | _, other -> failtestf "one row past the cap: %A" other

          testCase "a suffix that works row by row up to a closing limit is read from the rows kept, at the cap"
          <| fun _ ->
              let pipeline =
                  [ RowCap.kept
                    RowCap.ofTag "even"
                    Derive("w", Binary(Mul, Col "v", Lit(Int 2)))
                    RowCap.page 10
                    Project [ "id", "id"; "w", "w" ] ]

              let l, answered = RowCap.answer table pipeline
              Expect.equal (FoldSplit.acrossRows l) None "no step reads across rows"

              match answered with
              | Ok a ->
                  Expect.equal a.TrimmedAt (Some RowCap.maxRows) "read from the first 100 rows"
                  Expect.equal (Table.rowCount a.Table) 10 "the limit, filled"

                  Expect.equal
                      (PlacementLaws.cutVerdict
                          (RowCap.caseOf table pipeline)
                          l
                          (List.length (RowCap.rows l table))
                          answered)
                      PlacementLaws.CutVerdict.Trimmed
                      "every row one the whole read keeps, as many as it answers"
              | other -> failtestf "%A" other

          testCase "a trimmed read never meets a refusal among the cut rows, and stays held to the rows it read (D36.3)"
          <| fun _ ->
              // One row past the hundred kept, its `v` too large to double: the reference, which reads every
              // row, refuses it, and the trimmed read never meets it.
              let withWide =
                  let ids = RowCap.shuffled 1000 |> List.filter (fun i -> i % 3 <> 0 && i % 2 = 0)
                  let t = RowCap.tableOf (ids @ [ 1000 ])

                  { t with
                      Columns =
                          t.Columns
                          |> List.map (fun c ->
                              if c.Name = "v" then
                                  Sample.column "v" IntType ([ for i in ids -> Int(i % 100) ] @ [ Int 2000000000 ])
                              else
                                  c) }

              let doubled = Derive("w", Binary(Mul, Col "v", Lit(Int 2)))

              let verdict (pipeline: Transform list) (answered: Result<Answer, Unanswered>) =
                  let l = RowCap.lowered d pipeline

                  PlacementLaws.cutVerdict
                      (RowCap.caseOf withWide pipeline)
                      l
                      (List.length (RowCap.rows l withWide))
                      answered

              let broken (why: string) (v: PlacementLaws.CutVerdict) =
                  match v with
                  | PlacementLaws.CutVerdict.Broken _ -> ()
                  | other -> failtestf "%s: %A" why other

              for id, pipeline in
                  [ "before the closing limit", [ RowCap.kept; RowCap.ofTag "even"; doubled; RowCap.page 10 ]
                    "after the closing limit", [ RowCap.kept; RowCap.ofTag "even"; RowCap.page 10; doubled ] ] do
                  match RowCap.answer withWide pipeline with
                  | _, Ok a ->
                      Expect.equal a.TrimmedAt (Some RowCap.maxRows) (id + ": read from the first 100 rows")
                      Expect.equal (verdict pipeline (Ok a)) PlacementLaws.CutVerdict.Trimmed (id + ": a trim")

                      // The same read, its values moved off the table's; one row short; and claimed whole.
                      let moved =
                          { a.Table with
                              Columns =
                                  a.Table.Columns
                                  |> List.map (fun c ->
                                      if c.Name = "w" then
                                          Sample.column "w" IntType [ for _ in 1 .. Table.rowCount a.Table -> Int -7 ]
                                      else
                                          c) }

                      verdict pipeline (Ok { a with Table = moved })
                      |> broken (id + ": rows no read keeps")

                      let short =
                          match
                              RowCap.answer
                                  withWide
                                  (pipeline |> List.map (fun t -> if t.IsLimit then RowCap.page 9 else t))
                          with
                          | _, Ok s -> s
                          | _, other -> failtestf "%s, nine rows: %A" id other

                      verdict pipeline (Ok short) |> broken (id + ": a row short")

                      // Claimed as read whole, it is the reference's answer only where the reference gives one.
                      match RowCap.reference withWide pipeline, verdict pipeline (Ok { a with TrimmedAt = None }) with
                      | Ok _, v -> Expect.equal v PlacementLaws.CutVerdict.Agreed (id + ": the reference's answer")
                      | Error _, v -> v |> broken (id + ": claimed whole")
                  | _, other -> failtestf "%s: %A" id other

              // The refusal the statement itself carries is not one a trim may miss (D47.5).
              let summed =
                  [ GroupBy(
                        [ "id" ],
                        [ { Name = "t"
                            Fn = Sum
                            Of = "v"
                            Weight = None } ]
                    )
                    RowCap.page 10 ]

              let sumsWide =
                  { withWide with
                      Columns =
                          withWide.Columns
                          |> List.map (fun c ->
                              if c.Name = "id" then
                                  let n = Table.rowCount withWide
                                  Sample.column "id" IntType [ for i in 1..n -> Int(if i >= n - 1 then 5000 else i) ]
                              elif c.Name = "v" then
                                  let n = Table.rowCount withWide

                                  Sample.column
                                      "v"
                                      IntType
                                      [ for i in 1..n -> Int(if i >= n - 1 then 2000000000 else 1) ]
                              else
                                  c) }

              let l = RowCap.lowered d summed
              Expect.isSome l.Statement.PendingSum "the statement carries the int sum"

              let claimed =
                  match RowCap.reference (RowCap.tableOf [ 1..10 ]) summed with
                  | Ok t -> t
                  | Error e -> failtestf "ten small sums: %A" e

              let ones =
                  { claimed with
                      Columns =
                          claimed.Columns
                          |> List.map (fun c ->
                              if c.Name = "t" then
                                  Sample.column "t" IntType [ for _ in 1..10 -> Int 1 ]
                              else
                                  c) }

              PlacementLaws.cutVerdict
                  (RowCap.caseOf sumsWide summed)
                  l
                  (RowCap.maxRows + 1)
                  (Ok
                      { Table = ones
                        TrimmedAt = Some RowCap.maxRows })
              |> broken "a trim over an int sum past 32 bits"

          testCase "the cut law holds where the generated reads cut away a row the reference refuses (D36.3)"
          <| fun _ ->
              // Seeds that went red before the law allowed it: an addition past 32 bits, and a clock not pinned.
              for s in [ 7; 43 ] do
                  Expect.isEmpty
                      (failed (PlacementLaws.cutLaws d ReferenceDialect.execute s iterations))
                      (sprintf "seed %d" s)

          testCase "a closing limit the rows kept cannot fill, and a step after it that reads across rows, refuse"
          <| fun _ ->
              let short = [ RowCap.kept; RowCap.ofTag "even"; RowCap.page 80 ]

              match RowCap.answer table short with
              | l, Error(Unanswered.RowCapReached r) ->
                  Expect.equal (FoldSplit.acrossRows l) None "statically, nothing reads across rows"
                  Expect.equal (r.MaxRows, r.Step, r.Verb) (RowCap.maxRows, 3, "limit") "the limit, short"
              | _, other -> failtestf "short: %A" other

              let sortedAfter =
                  [ RowCap.kept
                    RowCap.ofTag "even"
                    RowCap.page 10
                    Sort [ Slot.Lit "id", Asc ] ]

              match RowCap.answer table sortedAfter with
              | _, Error(Unanswered.RowCapReached r) ->
                  Expect.equal (r.Step, r.Verb) (4, "sort") "a sort after the closing limit"
              | _, other -> failtestf "sort after: %A" other

          testCase "at Int32.MaxValue the sentinel cannot be asked for, so the cap read is one less"
          <| fun _ ->
              let wide =
                  { RowCap.model with
                      Children =
                          RowCap.model.Children
                          |> List.map (fun n ->
                              match n.Kind with
                              | NodeKind.Limit l ->
                                  { n with
                                      Kind =
                                          NodeKind.Limit
                                              { l with
                                                  MaxRows = System.Int32.MaxValue } }
                              | _ -> n) }

              let _, case1, _ = RowCap.cases |> List.head

              match Policy.admit wide RowCap.subject (Ref "events") case1 with
              | Error r -> failtestf "admit: %s" (Policy.describe r)
              | Ok a ->
                  match FoldSplit.lower a d Bindings.none with
                  | Error r -> failtestf "lower: %s" (Refusal.describe r)
                  | Ok l ->
                      Expect.equal l.Statement.RowCap (Some(System.Int32.MaxValue - 1)) "one less"
                      Expect.equal (RowCap.limitOf l) (Int System.Int32.MaxValue) "no overflow" ]

// ---- Phase 110: the bind holds its pipeline to the expression bounds first (D44) ----

/// `f`'s answer on the small stack the bound tests of D43 run under, which must raise
/// `ExprBoundsException`; the exception is returned for the test to read.
let private boundsRaisedBy (what: string) (f: unit -> 'a) : ExprBoundsException =
    try
        RulesTests.onSmallStack f |> ignore
        failtestf "%s: answered" what
    with :? ExprBoundsException as e ->
        e

/// How deep `e` nests, the root counted as 1. Recursive: only for an expression within the ceiling.
let rec private levelsOf (e: ColExpr) : int =
    1 + (ExprBounds.children e |> List.map levelsOf |> List.fold max 0)

/// How many nodes `e` has, a shared one counted per path. Recursive: only for a small expression.
let rec private nodesOf (e: ColExpr) : int =
    1 + (ExprBounds.children e |> List.sumBy nodesOf)

let private exprsOfPipeline (pipeline: Transform list) : ColExpr list = pipeline |> List.collect Reads.exprsOf

[<Tests>]
let bindBoundTests =
    testList
        "fold split bind expression bounds (D44)"
        [ testCase "every step kind that carries an expression is held before it is substituted into, on a small stack"
          <| fun _ ->
              let deep = RulesTests.deepChain RulesTests.deepLevels (Param "p")
              let bomb = RulesTests.sharedDag 60 (Param "p")
              let fn: FnDef = { Name = "f"; Params = []; Body = deep }

              let bindings =
                  { Bindings.none with
                      Params = Map.ofList [ "p", Int 1 ]
                      Lists = Map.ofList [ "l", [ Int 1; Int 2 ] ]
                      Clock = Some PlacementLaws.clock }

              for what, step, bound in
                  [ "a filter's predicate", Filter deep, ExprBound.Depth ExprBounds.maxDepth
                    "a derive's expression", Derive("x", deep), ExprBound.Depth ExprBounds.maxDepth
                    "a definition's body", Define fn, ExprBound.Depth ExprBounds.maxDepth
                    "a fit's term", Fit(FitSpec.ols "revenue" [ "t", bomb ]), ExprBound.Nodes ExprBounds.maxNodes
                    "a clustering's feature",
                    KMeans(KMeansSpec.create [ "f", bomb ] 2 7L),
                    ExprBound.Nodes ExprBounds.maxNodes ] do
                  for label, withBindings in [ "no bindings", Bindings.none; "every binding", bindings ] do
                      let e =
                          boundsRaisedBy (what + ", " + label) (fun () ->
                              FoldSplit.bind withBindings [ Limit(Slot.Lit 5, Slot.Lit 0); step ])

                      Expect.equal e.Bound bound (sprintf "%s, %s: the ceiling" what label)
                      Expect.stringContains e.Message "step 2" (sprintf "%s, %s: names the step" what label)
                      Expect.stringContains e.Message "FoldSplit.bind" (sprintf "%s, %s: names the entry" what label)

          testCase "a pipeline within the bounds binds as Compute's substitutions bind it, parameter by parameter"
          <| fun _ ->
              let pipeline =
                  [ Filter(Binary(Gt, Col "qty", Param "p"))
                    Filter(InParam(Col "sku", "l"))
                    Derive("when", Now NowGrain.Date)
                    Limit(Slot.Param "n", Slot.Lit 0) ]

              let bindings =
                  { Params = Map.ofList [ "p", Int 3; "n", Int 10 ]
                    Lists = Map.ofList [ "l", [ Str "a"; Str "b" ] ]
                    Clock = Some PlacementLaws.clock }

              let expected =
                  pipeline
                  |> Transform.substitute bindings.Params
                  |> Transform.substituteListParams bindings.Lists
                  |> Transform.substituteNow PlacementLaws.clock

              Expect.equal (FoldSplit.bind bindings pipeline) expected "the same pipeline"

              Expect.equal
                  (FoldSplit.bind bindings pipeline).[0]
                  (Filter(Binary(Gt, Col "qty", Lit(Int 3))))
                  "the parameter is a literal"

          testCase "a substitution gives no expression a level, and nodes only as the items of a bound list"
          <| fun _ ->
              // One expression at the nesting ceiling for each form a substitution rewrites, with the
              // parameter, the list, the clock and the knots at its deepest level.
              let atCeiling (leaf: ColExpr) =
                  RulesTests.deepChain (ExprBounds.maxDepth - levelsOf leaf) leaf

              let shapes =
                  [ "a scalar parameter", atCeiling (Param "p"), 0
                    "a list parameter", atCeiling (InParam(Col "c", "l")), 1
                    "the clock", atCeiling (Now NowGrain.Timestamp), 0
                    "knots", atCeiling (InterpolateParam(Col "c", "k", InterpKind.Linear, InterpOutside.Clamp)), 0
                    "a scalar in a rounding slot",
                    atCeiling (
                        Rounded(
                            Col "c",
                            { Scale = Slot.Param "p"
                              Mode = RoundingMode.HalfUp }
                        )
                    ),
                    0 ]

              let items = 5000

              let bindings =
                  { Params = Map.ofList [ "p", Int 1 ]
                    Lists =
                      Map.ofList
                          [ "l", List.init items (fun i -> Int i)
                            "k", [ Float 0.0; Float 1.0; Float 1.0; Float 2.0 ] ]
                    Clock = Some PlacementLaws.clock }

              for what, e, lists in shapes do
                  Expect.equal (ExprBounds.check e) (Ok()) (what + ": the input is within the bounds")

                  let bound =
                      FoldSplit.bind bindings [ Filter e ] |> exprsOfPipeline |> List.exactlyOne

                  Expect.isLessThanOrEqual (levelsOf bound) (levelsOf e) (what + ": no level gained")

                  Expect.equal
                      (nodesOf bound)
                      (nodesOf e + lists * items)
                      (what + ": nodes grow by the list's items only") ]

// ---- the 64-bit integer (Phase 109, DECISIONS.md D46) ----

/// The four dialects the kit certifies.
let private allDialects =
    [ ReferenceDialect.dialect
      DuckDb.dialect
      PostgreSql.dialect
      SqlServer.dialect ]

/// A 64-bit integer fixture of the kit, by id.
let private int64Fixture (id: string) =
    Fixtures.int64s |> List.find (fun f -> f.Id = id)

/// One fixture lowered through `dialect`, admitted as the kit admits it.
let private lowerFixture (dialect: Dialect) (f: Fixture) : Lowered =
    match Policy.admitWith Fixtures.model Kit.subject f.Operands (Ref f.Source) f.Pipeline with
    | Error r -> failtestf "%s: the policy refused it: %s" f.Id (Policy.describe r)
    | Ok admitted ->
        match FoldSplit.lower admitted dialect f.Bindings with
        | Ok l -> l
        | Error r -> failtestf "%s through %s: %s" f.Id dialect.Name (Refusal.describe r)

/// The kit's model with a relation declared between an int key and a 64-bit one: one the model rules
/// refuse, so only a host that skips them reaches the provider with it.
let private mixedKeyModel: ModelNode =
    { Fixtures.model with
        Children =
            Fixtures.model.Children
            @ [ { Id = "j:small-anchor"
                  Kind =
                    NodeKind.Join
                        { Name = "small-anchor"
                          Left = "t:wide"
                          Right = "t:anchors"
                          On = [ "c:i:small", "c:a:key" ] }
                  Children = [] } ] }

/// The reference's answer to a pipeline over the kit's seed under `model`.
let private referenceOver (model: ModelNode) (pipeline: Transform list) =
    PlacementLaws.reference
        { Model = model
          Source = Ref "wide"
          Pipeline = pipeline
          Operands = []
          Bindings = Fixtures.bindings
          Tables = Fixtures.tables }

[<Tests>]
let int64Tests =
    testList
        "the 64-bit integer (Phase 109)"
        [ testCase "each 64-bit integer fixture lowers whole, or places its boundary by name, through every dialect"
          <| fun _ ->
              // The fixtures every dialect lowers whole, and the refusal each of the rest is kept local by.
              // A comparison over a 64-bit integer, and a cast to one, stay local by the planner's totality
              // verdict (`mayRefuse`): compute 0.53.0 does not yet count either total.
              let whole =
                  [ "int64-read"
                    "int64-null-test"
                    "int64-page-asc"
                    "int64-page-desc"
                    "int64-group-key"
                    "int64-extremes-and-counts"
                    "int64-distinct"
                    "int64-join"
                    "int64-window-order-key" ]

              let local =
                  [ "int64-filter-int", "mayRefuse"
                    "int64-filter-value", "mayRefuse"
                    "int64-filter-int-column", "mayRefuse"
                    "int64-filter-decimal", "mayRefuse"
                    "int64-cast-int", "mayRefuse"
                    "int64-filter-float-local", "int64NotLowered"
                    "int64-sum-local", "int64NotLowered"
                    "int64-sum-running-total-local", "int64NotLowered"
                    "int64-sum-overflow-local", "mayRefuse"
                    "int64-mean-local", "int64NotLowered"
                    "int64-arithmetic-local", "int64NotLowered" ]

              Expect.equal
                  (Set.ofList (whole @ List.map fst local @ [ "int64-window-local" ]))
                  (Fixtures.int64s |> List.map _.Id |> Set.ofList)
                  "every fixture is classified"

              // The refusal that places each fixture's boundary, by tag: none where only the closing
              // limit no sort orders is left (its own boundary, `unorderedLimit`).
              let placed (dialect: Dialect) (id: string) =
                  match (lowerFixture dialect (int64Fixture id)).Split.Boundary with
                  | None
                  | Some(Refusal.UnorderedLimit _) -> "whole"
                  | Some r -> Refusal.tag r

              for dialect in allDialects do
                  // A window reading a 64-bit integer: each engine dialect refuses it by name; the reference
                  // dialect lowers every window.
                  let window =
                      if dialect.Name = ReferenceDialect.dialect.Name then
                          "whole"
                      else
                          "dialectRefuses"

                  Expect.equal
                      [ for f in Fixtures.int64s -> f.Id, placed dialect f.Id ]
                      [ for f in Fixtures.int64s ->
                            f.Id,
                            if List.contains f.Id whole then "whole"
                            elif f.Id = "int64-window-local" then window
                            else List.find (fun (i, _) -> i = f.Id) local |> snd ]
                      (dialect.Name + ": where each fixture's boundary falls")

          testCase "no 64-bit integer fixture's statement carries a value or a name from the request"
          <| fun _ ->
              for dialect in allDialects do
                  for f in Fixtures.int64s do
                      let s = (lowerFixture dialect f).Statement

                      // The reference dialect's text is read for numbers too; every dialect's for request text.
                      let numbers =
                          if dialect.Name = ReferenceDialect.dialect.Name then
                              textOffence Fixtures.model s
                          else
                              None

                      match numbers |> Option.orElse (PlacementLaws.requestTextIn dialect Fixtures.model s) with
                      | Some why -> failtestf "%s through %s: %s in %s" f.Id dialect.Name why s.Text
                      | None -> ()

              // The value no double holds never reaches a statement's text.
              for dialect in allDialects do
                  let s = (lowerFixture dialect (int64Fixture "int64-filter-value")).Statement
                  Expect.isFalse (s.Text.Contains "9007199254740993") (dialect.Name + ": the value is never written")

              // Each engine dialect binds a 64-bit integer as the driver's own, whole at both extremes.
              for value in [ System.Int64.MaxValue; System.Int64.MinValue; 9007199254740993L ] do
                  Expect.equal (DuckDb.parameterValue (Int64 value)) (Ok(box value)) "DuckDB binds it whole"
                  Expect.equal (PostgreSql.parameterValue (Int64 value)) (Ok(box value)) "PostgreSQL binds it whole"
                  Expect.equal (SqlServer.parameterValue (Int64 value)) (Ok(box value)) "SQL Server binds it whole"

          testCase "the request-text law catches a 64-bit value written into a statement (its falsifier)"
          <| fun _ ->
              let s =
                  (lowerFixture ReferenceDialect.dialect (int64Fixture "int64-read")).Statement

              let bound =
                  { Ordinal = List.length s.Parameters
                    Marker = "@p" + string (List.length s.Parameters)
                    Value = Int64 9007199254740993L
                    Type = Int64Type
                    DialectType = "bigint" }

              let honest =
                  { s with
                      Parameters = s.Parameters @ [ bound ] }

              let written =
                  { honest with
                      Text = s.Text + " -- 9007199254740993" }

              Expect.equal
                  (PlacementLaws.requestTextIn ReferenceDialect.dialect Fixtures.model honest
                   |> Option.filter (fun why -> why.Contains "9007199254740993"))
                  None
                  "a bound 64-bit value not in the text passes"

              Expect.isSome
                  (PlacementLaws.requestTextIn ReferenceDialect.dialect Fixtures.model written)
                  "a 64-bit value in the text"

          testCase "a count over a 64-bit integer is an int, and its extremes are 64-bit integers"
          <| fun _ ->
              for dialect in allDialects do
                  let s = (lowerFixture dialect (int64Fixture "int64-extremes-and-counts")).Statement

                  Expect.equal
                      (s.Columns |> List.map (fun c -> c.Name, c.Type))
                      [ "grp", IntType
                        "lo", Int64Type
                        "hi", Int64Type
                        "n", IntType
                        "kinds", IntType ]
                      (dialect.Name + ": the counts read as an int, as they do today")

          testCase
              "an int key against a 64-bit key: no relation the rules admit joins them, and the reference matches no row"
          <| fun _ ->
              let join = Join(Ref "anchors", [ "small", "key" ], Inner)

              match Policy.admitWith Fixtures.model Kit.subject [] (Ref "wide") [ join ] with
              | Error(PolicyRefusal.Pipeline(PipelineRefusal.UnrelatedJoin(1, "anchors", [ "small", "key" ], _))) -> ()
              | other -> failtestf "expected an unrelated join, got %A" other

              Expect.contains
                  (ModelRules.check mixedKeyModel |> List.map _.Code)
                  ModelRules.JoinKeyType
                  "the rules refuse a relation declared on an int key and a 64-bit one"

              // A host that skips the rules: every dialect keeps the join local, by the keys' two types.
              for dialect in allDialects do
                  match FoldSplit.lowerUnchecked mixedKeyModel dialect [] (Ref "wide") [ join ] Bindings.none None with
                  | Ok l ->
                      Expect.equal
                          l.Split.Boundary
                          (Some(Refusal.Untyped(1, "join keys 'small' and 'key' are of two types")))
                          (dialect.Name + ": the join stays local")
                  | Error r -> failtestf "%s: %s" dialect.Name (Refusal.describe r)

              // Both tables hold 7, and the reference joins an int to a 64-bit integer to no row.
              match referenceOver mixedKeyModel [ join ] with
              | Ok t -> Expect.equal (Table.rowCount t) 0 "an int key matches no 64-bit key"
              | Error e -> failtestf "%A" e

          testCase
              "the route is the cast of the int key: the reference matches it, and the policy keeps it from a dialect"
          <| fun _ ->
              let route =
                  [ Derive("small_wide", Cast(Int64Type, Col "small"))
                    Join(Ref "anchors", [ "small_wide", "key" ], Inner) ]

              match referenceOver Fixtures.model route with
              | Ok t -> Expect.equal (Table.rowCount t) 5 "the five rows holding 7 match the key 7"
              | Error e -> failtestf "%A" e

              // A derived key traces to no model column, so no declared relation names it.
              match Policy.admitWith Fixtures.model Kit.subject [] (Ref "wide") route with
              | Error(PolicyRefusal.Pipeline(PipelineRefusal.UnresolvedJoinKey(2, "anchors", "small_wide", _))) -> ()
              | other -> failtestf "expected an unresolved join key, got %A" other

          testCase "a 64-bit integer refusal names its form, its reason and its remedy"
          <| fun _ ->
              let r = Refusal.Int64NotLowered(2, "Sum", "a reason")
              Expect.equal (Refusal.tag r) "int64NotLowered" "the tag"
              Expect.contains Refusal.allTags "int64NotLowered" "among every tag"
              Expect.equal (Refusal.step r) 2 "the step"
              Expect.stringContains (Refusal.describe r) "Sum over a 64-bit integer" "the form"
              Expect.stringContains (Refusal.describe r) "a reason" "the reason"

              match (Refusal.remedy r).Action with
              | RemedyAction.EvaluateInMemory what -> Expect.equal what "Sum over a 64-bit integer" "evaluated locally"
              | other -> failtestf "%A" other ]

// ---- an int sum past 32 bits (DECISIONS.md D47) ----

/// A kit fixture admitted under the kit's model and lowered through `dialect`.
let private loweredFixture (dialect: Dialect) (model: ModelNode) (f: Fixture) : Lowered =
    match Policy.admitWith model Kit.subject f.Operands (Ref f.Source) f.Pipeline with
    | Error r -> failtestf "%s: the policy refused it: %A" f.Id r
    | Ok admitted ->
        match FoldSplit.lower admitted dialect f.Bindings with
        | Error r -> failtestf "%s: no statement: %A" f.Id r
        | Ok l -> l

[<Tests>]
let intSumTests =
    // Where each int sum fixture's split falls: at the step after the sum that could keep the group past
    // 32 bits from the result, or at the closing limit, every step before it lowered.
    let expected =
        Map.ofList
            [ "intsum-filter-sum", "intSumPending 2"
              "intsum-filter-key", "intSumPending 2"
              "intsum-page", "intSumPending 2"
              "intsum-keyless-count", "intSumPending 2"
              "intsum-project", "intSumPending 2"
              "intsum-derive-project", "intSumPending 2"
              "intsum-join-inner", "intSumPending 2"
              "intsum-join-semi", "intSumPending 2"
              "intsum-operand-inner", "operandNotLowered 1"
              "intsum-operand-left", "operandNotLowered 1"
              "intsum-operand-semi", "operandNotLowered 1"
              "intsum-operand-anti", "operandNotLowered 1"
              "intsum-min", "intSumPending 2"
              "intsum-count", "intSumPending 2"
              "intsum-max-negative", "intSumPending 2"
              "intsum-sum-cancels", "intSumPending 2"
              "intsum-regroup", "unorderedLimit 3"
              "intsum-distinct", "unorderedLimit 4"
              "intsum-window", "unorderedLimit 3"
              "intsum-keyed", "unorderedLimit 2" ]

    let shown (r: Refusal option) =
        match r with
        | Some r -> sprintf "%s %d" (Refusal.tag r) (Refusal.step r)
        | None -> "none"

    testList
        "an int sum past 32 bits (D47)"
        [ testCase "each step after an int sum lowers or runs locally as D47 decides, through every dialect"
          <| fun _ ->
              for dialect in shippedDialects do
                  for f in Fixtures.intSums |> List.filter (fun f -> not (f.Id.EndsWith "-control")) do
                      let l = loweredFixture dialect Fixtures.model f

                      Expect.equal
                          (shown l.Split.Boundary)
                          expected[f.Id]
                          (sprintf "%s through %s: where the split falls" f.Id dialect.Name)

                      match l.Split.Boundary with
                      | Some(Refusal.IntSumPending(_, column, grouping)) ->
                          Expect.equal (column, grouping) ("total", 1) (f.Id + ": the sum and its grouping")
                      | Some(Refusal.OperandNotLowered(_, operand, why)) ->
                          Expect.equal operand "tally_sums" (f.Id + ": the operand")
                          Expect.stringContains why "int sum 'total'" (f.Id + ": the sum")
                      | _ -> ()

          testCase "a control's split falls where its fixture's does: the mark is the sum's type, never its value"
          <| fun _ ->
              for dialect in shippedDialects do
                  for f in Fixtures.intSums |> List.filter (fun f -> f.Id.EndsWith "-control") do
                      let l = loweredFixture dialect Fixtures.model f
                      let id = f.Id.Replace("-control", "")

                      // The control filters first, and the planner may add a step of its own before the sum,
                      // so its steps sit later; the rule that places its split is its fixture's.
                      Expect.equal
                          (l.Split.Boundary |> Option.map Refusal.tag)
                          (Some((expected[id]).Split(' ')[0]))
                          (sprintf "%s through %s" f.Id dialect.Name)

          testCase "no statement of an int sum fixture carries request text, a 64-bit value or a value at all"
          <| fun _ ->
              for dialect in shippedDialects do
                  for f in Fixtures.intSums do
                      let l = loweredFixture dialect Fixtures.model f

                      Expect.isNone
                          (PlacementLaws.requestTextIn dialect Fixtures.model l.Statement)
                          (sprintf "%s through %s: the request-text law" f.Id dialect.Name)

          testCase
              "the statement carries its int sum only where the split leaves steps over it, and asks for every group"
          <| fun _ ->
              for dialect in [ SqlServer.dialect; PostgreSql.dialect; DuckDb.dialect ] do
                  let l =
                      loweredFixture
                          dialect
                          Fixtures.model
                          (Fixtures.intSums |> List.find (fun f -> f.Id = "intsum-keyed"))

                  Expect.equal
                      l.Statement.PendingSum
                      (Some { Column = "total"; Step = 1 })
                      (dialect.Name + ": the keyed sum reaches the result")

                  // The closing limit no sort orders asks for its rows and the sentinel, not for its count.
                  let limits =
                      l.Statement.Parameters |> List.map _.Value |> List.filter (fun v -> v = Int 101)

                  Expect.equal limits [ Int 101 ] (dialect.Name + ": the cap and its sentinel")

                  let filtered =
                      loweredFixture
                          dialect
                          Fixtures.model
                          (Fixtures.intSums |> List.find (fun f -> f.Id = "intsum-filter-sum"))

                  Expect.equal filtered.Statement.PendingSum (Some { Column = "total"; Step = 1 }) dialect.Name

          testCase
              "an int sum as the last step keeps its statement text, and a decimal or a float sum lowers what follows"
          <| fun _ ->
              let grouped (pipeline: Transform list) =
                  { Fixtures.intSums.Head with
                      Id = "sums"
                      Source = "orders"
                      Pipeline = pipeline
                      Operands = [] }

              for dialect in [ SqlServer.dialect; PostgreSql.dialect; DuckDb.dialect ] do
                  // A decimal sum and a float sum leave nothing pending: the filter after them lowers.
                  for over in [ "amount"; "price" ] do
                      let l =
                          loweredFixture
                              dialect
                              Fixtures.model
                              (grouped
                                  [ GroupBy(
                                        [ "channel" ],
                                        [ { Name = "s"
                                            Fn = Sum
                                            Of = over
                                            Weight = None } ]
                                    )
                                    Filter(Not(IsNull(Col "s")))
                                    Limit(Slot.Lit 100, Slot.Lit 0) ])

                      Expect.equal (shown l.Split.Boundary) "unorderedLimit 3" (dialect.Name + ": a sum of " + over)
                      Expect.isNone l.Statement.PendingSum (dialect.Name + ": nothing pending over " + over)

          testCase "a pending sum refusal names the step, the sum and its grouping, and its remedy"
          <| fun _ ->
              let r = Refusal.IntSumPending(3, "total", 2)
              Expect.equal (Refusal.tag r) "intSumPending" "the tag"
              Expect.contains Refusal.allTags "intSumPending" "among every tag"
              Expect.equal (Refusal.step r) 3 "the step"
              Expect.stringContains (Refusal.describe r) "int sum 'total' (step 2)" "the sum and its grouping"

              match (Refusal.remedy r).Action with
              | RemedyAction.EvaluateInMemory what -> Expect.stringContains what "'total'" "evaluated locally"
              | other -> failtestf "%A" other

              let cut =
                  { MaxRows = 3
                    Step = 2
                    Verb = "groupBy"
                    Sum = Some { Column = "total"; Step = 2 } }

              Expect.stringContains (RowCapReached.describe cut) "the int sum 'total' of step 2" "the cut names the sum" ]

/// The cut law's verdict on a read over the kit's seed, its statement run on the in-memory engine and its rows
/// handed back through `arrange`: the falsifier below hands back the right rows in another order.
let private cutVerdictOver (source: string) (pipeline: Transform list) (arrange: Cell list list -> Cell list list) =
    match Policy.admitWith Fixtures.model Kit.subject [] (Ref source) pipeline with
    | Error r -> failtestf "the policy refused it: %A" r
    | Ok admitted ->
        match FoldSplit.lower admitted ReferenceDialect.dialect Bindings.none with
        | Error r -> failtestf "no statement: %A" r
        | Ok lowered ->
            let c: PlacementCase =
                { Model = Fixtures.model
                  Source = Ref source
                  Pipeline = admitted.Pipeline
                  Operands = []
                  Bindings = Bindings.none
                  Tables = Fixtures.tables }

            let resolve (name: string) =
                match Map.tryFind name Fixtures.tables with
                | Some t -> Ok t
                | None -> Error(UnresolvedSource name)

            match ReferenceDialect.execute lowered.Statement Fixtures.physical with
            | Error e -> failtestf "the engine refused: %A" e
            | Ok rows ->
                let rows = arrange rows

                lowered,
                PlacementLaws.cutVerdict
                    c
                    lowered
                    (List.length rows)
                    (FoldSplit.answer lowered resolve Bindings.none rows)

[<Tests>]
let cutOrderTests =
    let verdictKind (v: PlacementLaws.CutVerdict) =
        match v with
        | PlacementLaws.CutVerdict.Agreed -> "agreed"
        | PlacementLaws.CutVerdict.Trimmed -> "trimmed"
        | PlacementLaws.CutVerdict.Refused _ -> "refused"
        | PlacementLaws.CutVerdict.Broken _ -> "broken"

    testList
        "the cut law reads a closing limit's order (Phase 111 review)"
        [ testCase "a limit after a lowered page keeps the page's first rows: other rows of the page are a wrong answer"
          <| fun _ ->
              // A page that lowers, then a step that stays local (the split's boundary follows the page), then a
              // limit with no sort of its own: the rows reach it in the page's order, so it keeps the first two.
              let verdicts =
                  [ Derive("twice", Binary(Mul, Col "qty", Lit(Int 2)))
                    Filter(Binary(Ge, Col "id", Lit(Int 0))) ]
                  |> List.map (fun after ->
                      let pipeline =
                          [ Sort [ Slot.Lit "id", Desc ]
                            Limit(Slot.Lit 5, Slot.Lit 0)
                            after
                            Limit(Slot.Lit 2, Slot.Lit 0) ]

                      let lowered, inOrder = cutVerdictOver "orders" pipeline id
                      let _, reversed = cutVerdictOver "orders" pipeline List.rev
                      Expect.isNonEmpty lowered.Suffix (sprintf "%A: steps are left after the page" after)
                      sprintf "%A" after, verdictKind inOrder, verdictKind reversed)

              Expect.equal
                  verdicts
                  (verdicts |> List.map (fun (after, _, _) -> after, "agreed", "broken"))
                  "the page's rows in its order agree, and in another order are broken"

          testCase "an unsorted limit after local steps over an int sum may keep any rows (D47)"
          <| fun _ ->
              // The grouping's sums stay inside 32 bits (group 9 is filtered out first); the filter after the sum
              // stays local, and the closing limit no sort orders may keep any two groups.
              let pipeline =
                  [ Filter(Binary(Ne, Col "g", Lit(Int 9)))
                    GroupBy(
                        [ "g" ],
                        [ { Name = "total"
                            Fn = Sum
                            Of = "v"
                            Weight = None } ]
                    )
                    Filter(Binary(Gt, Col "total", Lit(Int 0)))
                    Limit(Slot.Lit 2, Slot.Lit 0) ]

              let lowered, inOrder = cutVerdictOver "spans" pipeline id
              let _, reversed = cutVerdictOver "spans" pipeline List.rev

              Expect.isSome lowered.Statement.PendingSum "the statement carries the int sum"
              Expect.equal (verdictKind inOrder) "agreed" "the groups in the engine's order"
              Expect.equal (verdictKind reversed) "agreed" "the groups in another order" ]
