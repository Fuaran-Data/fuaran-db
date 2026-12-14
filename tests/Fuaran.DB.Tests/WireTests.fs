module Fuaran.DB.Tests.WireTests

open System
open Expecto
open Fuaran.Core
open Fuaran.Compute
open Fuaran.DB
open Fuaran.DB.Tests.Sample

let private codeOf (r: Result<'a, WireError>) : string =
    match r with
    | Error e -> ModelWire.code e
    | Ok v -> failtestf "expected a refusal, decoded %A" v

/// The ops the suite round-trips, one per op kind and every node kind among them.
let sampleOps: ModelOp list =
    [ ModelOp.Add("t:orders", col "c:orders.discount" "discount" DecimalType "public")
      ModelOp.Add("s:sales", lines)
      ModelOp.Amend("c:orders.revenue", NodeKind.Column(ColumnSpec.create "amount" "REVENUE" DecimalType "public"))
      ModelOp.Amend("l:rows", NodeKind.Limit(LimitSpec.rows "rows" 500))
      ModelOp.Retire "j:orders-customers"
      // last, so the vectors before it keep their numbers: a limit declaring every cost cap
      ModelOp.Amend(
          "l:rows",
          NodeKind.Limit
              { Name = "cost"
                MaxRows = 500
                MaxJoins = Some 2
                MaxGroupKeys = Some 0
                MinGroupSize = Some 5
                TimeoutSeconds = Some 30 }
      )
      // then a source declaring a row-count fingerprint (Phase 2008), written only when declared
      ModelOp.Amend(
          "s:sales",
          NodeKind.Source
              { Name = "sales"
                Fingerprint = Some(FingerprintMethod.RowCountMaxChange [ "t:orders", "c:orders.order_date" ]) }
      )
      // then the model marking a classification recordable (Phase 1903), written only when it names one
      ModelOp.Amend(
          "m:retail",
          NodeKind.Model
              { Name = "retail"
                Classifications = [ "public"; "personal" ]
                Recordable = [ "public" ] }
      )
      // then a column stating its unit, label and description (Phase 2), each written only when stated
      ModelOp.Amend(
          "c:orders.revenue",
          NodeKind.Column
              { ColumnSpec.create "revenue" "REVENUE" DecimalType "public" with
                  Field =
                      Field.create "revenue" DecimalType
                      |> Field.withUnit (
                          match Unit.parse "[GBP]" with
                          | Ok u -> u
                          | Error e -> failwithf "%A" e
                      )
                      |> Field.withLabel "Revenue"
                      |> Field.withDescription "The order's revenue, net of discounts." }
      )
      // then a key and an append-only mark under a table (Phase 100, DECISIONS.md D34)
      ModelOp.Add(
          "t:orders",
          leaf
              "k:orders"
              (NodeKind.Key(
                  { Name = "order"
                    ColumnIds = [ "c:orders.order_id"; "c:orders.order_date" ] }
                  : KeySpec
              ))
      )
      ModelOp.Add("t:orders", leaf "a:orders" (NodeKind.AppendOnly({ Name = "orders append" }: AppendOnlySpec)))
      // then a lookup declaration under a table, its column by id (Phase 39, DECISIONS.md D37)
      ModelOp.Add(
          "t:orders",
          leaf
              "u:orders.channel"
              (NodeKind.Lookup
                  { Name = "channel"
                    ColumnId = "c:orders.channel"
                    MaxValues = 20 })
      ) ]

[<Tests>]
let tests =
    testList
        "wire codec"
        [ testCase "a model state round-trips, and re-encodes to the same bytes"
          <| fun _ ->
              let retired =
                  match ModelOps.apply (ModelOp.Retire "t:customers") state with
                  | Ok s -> s
                  | Error e -> failtestf "%A" e

              for s in [ state; retired ] do
                  let text = ModelWire.encodeState s

                  match ModelWire.decodeState text with
                  | Ok back ->
                      Expect.equal back s "the same state"
                      Expect.equal (ModelWire.encodeState back) text "the same bytes"
                  | Error e -> failtestf "%s" (ModelWire.describe e)

          testCase "every op round-trips"
          <| fun _ ->
              for op in sampleOps do
                  match ModelWire.decodeOp (ModelWire.encodeOp op) with
                  | Ok back -> Expect.equal back op "the same op"
                  | Error e -> failtestf "%s" (ModelWire.describe e)

          testCase "the encoding is canonical: keys sorted, $type first"
          <| fun _ ->
              let text = ModelWire.encodeNode (leaf "l:x" (NodeKind.Limit(LimitSpec.rows "x" 5)))

              Expect.equal text """{"$type":"limit","id":"l:x","maxRows":5,"name":"x"}""" "the bytes"

          testCase "a limit's cost caps are optional: written only when declared, and an integer when present"
          <| fun _ ->
              let text =
                  """{"$type":"limit","id":"l:x","maxJoins":1,"maxRows":5,"name":"x","timeoutSeconds":9}"""

              match ModelWire.decodeNode text with
              | Ok n ->
                  Expect.equal
                      n.Kind
                      (NodeKind.Limit
                          { LimitSpec.rows "x" 5 with
                              MaxJoins = Some 1
                              TimeoutSeconds = Some 9 })
                      "the declared caps, and None for the rest"

                  Expect.equal (ModelWire.encodeNode n) text "re-encodes to its own bytes"
              | Error e -> failtestf "%s" (ModelWire.describe e)

              Expect.equal
                  (codeOf (
                      ModelWire.decodeNode """{"$type":"limit","id":"l:x","maxRows":5,"minGroupSize":"5","name":"x"}"""
                  ))
                  "DB-WIRE-WRONG-SHAPE"
                  "a cap that is not an integer"

          testCase "decoding is strict, and each refusal is named"
          <| fun _ ->
              Expect.equal (codeOf (ModelWire.decodeNode "{")) "DB-WIRE-NOT-JSON" "not JSON"

              Expect.equal
                  (codeOf (ModelWire.decodeNode """{"$type":"view","id":"v"}"""))
                  "DB-WIRE-UNKNOWN-KIND"
                  "unknown kind"

              Expect.equal
                  (codeOf (ModelWire.decodeNode """{"$type":"source","name":"s","children":[]}"""))
                  "DB-WIRE-MISSING-FIELD"
                  "missing id"

              Expect.equal
                  (codeOf (ModelWire.decodeNode """{"$type":"limit","id":"l","name":"x","maxRows":5,"note":"y"}"""))
                  "DB-WIRE-UNKNOWN-FIELD"
                  "unknown field"

              Expect.equal
                  (codeOf (ModelWire.decodeNode """{"$type":"limit","id":"l","name":"x","maxRows":5,"children":[]}"""))
                  "DB-WIRE-UNKNOWN-FIELD"
                  "a leaf carries no children"

              Expect.equal
                  (codeOf (
                      ModelWire.decodeNode
                          """{"$type":"column","id":"c","name":"a","physical":"A","type":"money","classification":"p"}"""
                  ))
                  "DB-WIRE-UNKNOWN-COLUMN-TYPE"
                  "unknown column type"

              Expect.equal
                  (codeOf (ModelWire.decodeNode """{"$type":"limit","id":"l","name":"x","maxRows":"5"}"""))
                  "DB-WIRE-WRONG-SHAPE"
                  "a string where an integer belongs"

              Expect.equal
                  (codeOf (ModelWire.decodeState """{"$type":"datasetModel","version":2,"root":{},"retired":[]}"""))
                  "DB-WIRE-UNSUPPORTED-VERSION"
                  "a version this codec does not read"

          testCase "the stream witness decodes what it encodes"
          <| fun _ ->
              for op in sampleOps do
                  Expect.equal (ModelWire.streamWitness.Decode(ModelWire.streamWitness.Encode op)) (Ok op) "round trip" ]

// ---- Phase 108: a decoded predicate is held to the expression bounds before anything walks it (D43) ----

let private channel = JObj [ "$type", JStr "col"; "name", JStr "channel" ]

/// A predicate document `levels` JSON levels deep, built without recursion.
let private deepDoc (levels: int) : JVal =
    let mutable v = channel

    for _ in 1..levels do
        v <- JObj [ "$type", JStr "not"; "expr", v ]

    v

/// A predicate document three JSON levels deep that decodes to a left-nested tree `width` levels deep:
/// the decoder folds a variadic `or` into nested binaries.
let private wideOr (width: int) : JVal =
    JObj [ "$type", JStr "or"; "exprs", JArr(List.replicate width channel) ]

let private policyDoc (predicate: JVal) : JVal =
    JObj
        [ "$type", JStr "rowPolicy"
          "id", JStr "p:x"
          "name", JStr "x"
          "predicate", predicate ]

let private stateOf (node: JVal) : JVal =
    JObj
        [ "$type", JStr "datasetModel"
          "version", JInt 1
          "root", node
          "retired", JArr [] ]

let private badExpression (what: string) (r: Result<'a, WireError>) =
    match r with
    | Error(WireError.BadExpression(path, detail)) ->
        Expect.stringContains path "predicate" (sprintf "%s: names the predicate" what)
        Expect.stringContains detail "expression bounds" (sprintf "%s: names the bounds" what)
    | Error other -> failtestf "%s: refused another way: %s" what (ModelWire.describe other)
    | Ok _ -> failtestf "%s: decoded" what

[<Tests>]
let exprBoundTests =
    testList
        "wire decode expression bounds (D43)"
        [ testCase "a predicate document 100000 levels deep is a typed wire error on a small stack, at every JVal entry"
          <| fun _ ->
              let doc = policyDoc (deepDoc RulesTests.deepLevels)

              let add = JObj [ "$type", JStr "add"; "parent", JStr "t:orders"; "node", doc ]

              let amend =
                  JObj
                      [ "$type", JStr "amend"
                        "id", JStr "p:orders.web"
                        "kind",
                        JObj
                            [ "$type", JStr "rowPolicy"
                              "name", JStr "x"
                              "predicate", deepDoc RulesTests.deepLevels ] ]

              RulesTests.onSmallStack (fun () -> ModelWire.decodeNodeJson doc)
              |> badExpression "decodeNodeJson"

              RulesTests.onSmallStack (fun () -> ModelWire.decodeStateJson (stateOf doc))
              |> badExpression "decodeStateJson"

              RulesTests.onSmallStack (fun () -> ModelWire.decodeOpJson add)
              |> badExpression "decodeOpJson add"

              RulesTests.onSmallStack (fun () -> ModelWire.decodeOpJson amend)
              |> badExpression "decodeOpJson amend"

          testCase
              "a variadic or three levels deep that folds to a tree 5000 deep is refused, in the JVal and the text entries"
          <| fun _ ->
              let doc = policyDoc (wideOr 5000)

              RulesTests.onSmallStack (fun () -> ModelWire.decodeNodeJson doc)
              |> badExpression "decodeNodeJson"

              let text = Canonical.write Rendering.CrossHost doc

              RulesTests.onSmallStack (fun () -> ModelWire.decodeNode text)
              |> badExpression "decodeNode"

              RulesTests.onSmallStack (fun () ->
                  ModelWire.decodeState (Canonical.write Rendering.CrossHost (stateOf doc)))
              |> badExpression "decodeState"

              let op = JObj [ "$type", JStr "add"; "parent", JStr "t:orders"; "node", doc ]

              RulesTests.onSmallStack (fun () -> ModelWire.decodeOp (Canonical.write Rendering.CrossHost op))
              |> badExpression "decodeOp"

              RulesTests.onSmallStack (fun () -> ModelWire.streamWitness.Decode(Canonical.write Rendering.CrossHost op))
              |> function
                  | Error said -> Expect.stringContains said "expression bounds" "the witness names the bounds"
                  | Ok _ -> failtest "the witness decoded it"

          testCase "a document that shares one sub-document 60 levels deep is refused, not walked per path"
          <| fun _ ->
              let mutable shared = channel

              for _ in 1..60 do
                  shared <- JObj [ "$type", JStr "and"; "left", shared; "right", shared ]

              let clock = Diagnostics.Stopwatch.StartNew()

              RulesTests.onSmallStack (fun () -> ModelWire.decodeNodeJson (policyDoc shared))
              |> badExpression "the shared document"

              Expect.isLessThan clock.ElapsedMilliseconds 5000L "answered inside the test's time bound"

          testCase "text nested past Core's parse ceiling is still refused as not JSON, before the predicate is read"
          <| fun _ ->
              let levels = 600
              let opens = String.replicate levels "{\"$type\":\"not\",\"expr\":"

              let text =
                  "{\"$type\":\"rowPolicy\",\"id\":\"p\",\"name\":\"x\",\"predicate\":"
                  + opens
                  + "{\"$type\":\"col\",\"name\":\"c\"}"
                  + String.replicate levels "}"
                  + "}"

              match RulesTests.onSmallStack (fun () -> ModelWire.decodeNode text) with
              | Error(WireError.NotJson _) -> ()
              | other -> failtestf "expected NotJson, got %A" (other |> Result.map ignore)

          testCase "a predicate at the nesting ceiling, written with the widest form, decodes and round-trips"
          <| fun _ ->
              // `Case` opens three JSON levels per expression level: object, `cases`, the pair.
              let mutable e = Col "channel"

              for _ in 2 .. ExprBounds.maxDepth do
                  e <- Case([ Lit(Int 1), Lit(Int 1) ], e)

              Expect.equal (ExprBounds.check e) (Ok()) "the expression sits at the ceiling"
              let node = leaf "p:x" (NodeKind.RowPolicy { Name = "x"; Predicate = e })
              Expect.equal (ModelWire.decodeNode (ModelWire.encodeNode node)) (Ok node) "round trip"

          testCase "a predicate one level past the ceiling does not decode, and the refusal carries the stable code"
          <| fun _ ->
              let mutable e = Col "channel"

              for _ in 1 .. ExprBounds.maxDepth do
                  e <- Not e

              let node = leaf "p:x" (NodeKind.RowPolicy { Name = "x"; Predicate = e })
              let r = ModelWire.decodeNode (ModelWire.encodeNode node)
              badExpression "one level past" r
              Expect.equal (codeOf r) "DB-WIRE-BAD-EXPRESSION" "the code" ]
