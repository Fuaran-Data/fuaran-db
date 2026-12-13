module Fuaran.DB.Tests.ModelTests

open Expecto
open Fuaran.Core
open Fuaran.DB
open Fuaran.DB.Tests.Sample

let private expectRejection (expected: ModelRejection) (r: Result<ModelState, ModelRejection>) =
    match r with
    | Error e -> Expect.equal e expected "the named rejection"
    | Ok _ -> failtest "expected a rejection"

[<Tests>]
let tests =
    testList
        "model ops"
        [ testCase "add appends a column under its table"
          <| fun _ ->
              let c = col "c:orders.discount" "discount" DecimalType "public"

              match ModelOps.apply (ModelOp.Add("t:orders", c)) state with
              | Ok s ->
                  let t = ModelNode.tryFind "t:orders" s.Root |> Option.get
                  Expect.equal (List.last t.Children) c "appended last"
              | Error e -> failtestf "refused: %A" e

          testCase "a rename is an amend that keeps identity and every reference to it"
          <| fun _ ->
              let renamed =
                  NodeKind.Column(ColumnSpec.create "amount" "REVENUE" DecimalType "public")

              match ModelOps.apply (ModelOp.Amend("c:orders.revenue", renamed)) state with
              | Ok s ->
                  let node = ModelNode.tryFind "c:orders.revenue" s.Root |> Option.get
                  Expect.equal (ModelNode.name node) "amount" "renamed"
                  // the measure references the column by id, so the rename leaves it valid
                  Expect.isEmpty (ModelRules.check s.Root) "the measure still resolves"
              | Error e -> failtestf "refused: %A" e

          testCase "an amend may not change a node's kind"
          <| fun _ ->
              ModelOps.apply
                  (ModelOp.Amend("c:orders.revenue", NodeKind.Source { Name = "x"; Fingerprint = None }))
                  state
              |> expectRejection (ModelRejection.KindChange("c:orders.revenue", "column", "source"))

          testCase "retire removes the subtree, and its ids are never reused"
          <| fun _ ->
              match ModelOps.apply (ModelOp.Retire "t:customers") state with
              | Ok s ->
                  Expect.isNone (ModelNode.tryFind "c:customers.email" s.Root) "subtree gone"
                  Expect.isTrue (s.Retired.Contains "c:customers.email") "descendants retired too"

                  ModelOps.apply (ModelOp.Add("s:sales", table "t:customers" "customers" [])) s
                  |> expectRejection (ModelRejection.RetiredId "t:customers")
              | Error e -> failtestf "refused: %A" e

          testCase "the root cannot be retired"
          <| fun _ ->
              ModelOps.apply (ModelOp.Retire "m:retail") state
              |> expectRejection ModelRejection.RetireRoot

          testCase "an unknown address is refused naming what exists"
          <| fun _ ->
              match ModelOps.apply (ModelOp.Retire "t:returns") state with
              | Error(ModelRejection.UnknownNode(id, known)) ->
                  Expect.equal id "t:returns" "the id"
                  Expect.contains known "t:orders" "the known ids"
              | other -> failtestf "expected UnknownNode, got %A" other

          testCase "a duplicate id is refused, inside the added subtree too"
          <| fun _ ->
              ModelOps.apply (ModelOp.Add("t:orders", col "c:orders.revenue" "again" IntType "public")) state
              |> expectRejection (ModelRejection.DuplicateId "c:orders.revenue")

              let twice =
                  table "t:new" "new" [ col "c:new.a" "a" IntType "public"; col "c:new.a" "b" IntType "public" ]

              ModelOps.apply (ModelOp.Add("s:sales", twice)) state
              |> expectRejection (ModelRejection.DuplicateId "c:new.a")

          testCase "containment: a column may not sit under the root, nor a table under a table"
          <| fun _ ->
              ModelOps.apply (ModelOp.Add("m:retail", col "c:stray" "stray" IntType "public")) state
              |> expectRejection (
                  ModelRejection.IllegalChild("model", "column", [ "source"; "join"; "measure"; "limit" ])
              )

              let nested = table "t:outer" "outer" [ table "t:inner" "inner" [] ]

              ModelOps.apply (ModelOp.Add("s:sales", nested)) state
              |> expectRejection (
                  ModelRejection.IllegalChild(
                      "table",
                      "table",
                      [ "column"; "rowPolicy"; "limit"; "key"; "appendOnly"; "lookup" ]
                  )
              )

          testCase "applyAll stops at the first refusal with its index"
          <| fun _ ->
              let ops =
                  [ ModelOp.Retire "x:revenue"
                    ModelOp.Retire "x:revenue"
                    ModelOp.Retire "l:rows" ]

              match ModelOps.applyAll ops state with
              | Error(i, ModelRejection.UnknownNode("x:revenue", _)) -> Expect.equal i 1 "the second op"
              | other -> failtestf "expected the second op refused, got %A" other

          testCase "the op-stream records, verifies and replays through Core"
          <| fun _ ->
              let sw = ModelWire.streamWitness
              let stream = OpStream.canonical OpStream.defaultHash sw

              let ops =
                  [ ModelOp.Add("t:orders", col "c:orders.discount" "discount" DecimalType "public")
                    ModelOp.Retire "j:orders-customers" ]

              let appended =
                  (Ok(state, OpStream.empty), ops)
                  ||> List.fold (fun acc op ->
                      acc
                      |> Result.bind (fun (st, recs) -> OpStream.append stream (Actor.Human "author") op st recs))

              match appended with
              | Ok(final, recs) ->
                  Expect.isTrue (OpStream.verifyChain stream recs) "the chain verifies"

                  match Jsonl.write sw recs |> Jsonl.read sw with
                  | Ok back ->
                      match OpStream.replay sw state back with
                      | Ok replayed -> Expect.equal replayed final "replay reaches the same model"
                      | Error e -> failtestf "replay failed: %A" e
                  | Error e -> failtestf "fromJsonl failed: %A" e
              | Error e -> failtestf "append failed: %A" e ]

// ---- the write declarations and the one write (Phase 100, DECISIONS.md D34) ----

let private codesOf (root: ModelNode) =
    ModelRules.check root |> List.map (fun d -> d.Code, d.Node)

let private keyed (columnIds: string list) : ModelNode =
    leaf
        "k:orders"
        (NodeKind.Key(
            { Name = "order"
              ColumnIds = columnIds }
            : KeySpec
        ))

let private mark (id: string) : ModelNode =
    leaf id (NodeKind.AppendOnly({ Name = "append" }: AppendOnlySpec))

let private underOrders (extra: ModelNode list) : ModelNode =
    replace "t:orders" (fun t -> { t with Children = t.Children @ extra }) model

[<Tests>]
let writeTests =
    testList
        "the one write"
        [ testCase "a keyed append-only table passes the rules, and the model reads its key and its mark"
          <| fun _ ->
              let root = underOrders [ keyed [ "c:orders.order_id" ]; mark "a:orders" ]
              Expect.isEmpty (ModelRules.check root) "no defect"
              let t = ModelNode.tryFind "t:orders" root |> Option.get
              Expect.equal (Model.keyOf t |> Option.map (snd >> _.ColumnIds)) (Some [ "c:orders.order_id" ]) "the key"
              Expect.isTrue (Model.isAppendOnly t) "the mark"
              let other = ModelNode.tryFind "t:customers" root |> Option.get
              Expect.isNone (Model.keyOf other) "no key elsewhere"
              Expect.isFalse (Model.isAppendOnly other) "no mark elsewhere"

          testCase "an append-only table with no key is refused by the rules, by name"
          <| fun _ ->
              Expect.equal
                  (codesOf (underOrders [ mark "a:orders" ]))
                  [ ModelRules.AppendOnlyUnkeyed, Some "a:orders" ]
                  "unkeyed"

          testCase "a key names its own table's columns, at least one, none twice; one key and one mark a table"
          <| fun _ ->
              Expect.equal (codesOf (underOrders [ keyed [] ])) [ ModelRules.KeyEmpty, Some "k:orders" ] "empty"

              Expect.equal
                  (codesOf (underOrders [ keyed [ "c:customers.email" ] ]))
                  [ ModelRules.KeyColumn, Some "k:orders" ]
                  "another table's column"

              Expect.equal
                  (codesOf (underOrders [ keyed [ "c:orders.order_id"; "c:orders.order_id" ] ]))
                  [ ModelRules.KeyRepeated, Some "k:orders" ]
                  "a column twice"

              let second =
                  leaf
                      "k:orders2"
                      (NodeKind.Key(
                          { Name = "again"
                            ColumnIds = [ "c:orders.channel" ] }
                          : KeySpec
                      ))

              Expect.equal
                  (codesOf (underOrders [ keyed [ "c:orders.order_id" ]; second; mark "a:1"; mark "a:2" ]))
                  [ ModelRules.TableDeclaresTwice, Some "k:orders2"
                    ModelRules.TableDeclaresTwice, Some "a:2" ]
                  "two keys, two marks"

          testCase "the AI tools describe a table's key by column name and its mark, and deny an empty key"
          <| fun _ ->
              let root =
                  underOrders [ keyed [ "c:orders.order_id"; "c:orders.order_date" ]; mark "a:orders" ]

              let tool = AiTools.readTools |> List.find (fun t -> t.Name = "tables")
              let text = Canonical.write Rendering.CrossHost (tool.Run(ModelOps.ofRoot root))
              Expect.stringContains text "\"appendOnly\":true" "the mark"
              Expect.stringContains text "\"key\":[\"order_id\",\"order_date\"]" "the key by name"

              let plain = Canonical.write Rendering.CrossHost (tool.Run state)
              Expect.isFalse (plain.Contains "appendOnly") "a table declaring neither describes as before"

              match AiTools.decide "author" (ModelOp.Add("t:orders", keyed [])) with
              | PolicyDecision.Deny _ -> ()
              | other -> failtestf "expected a denial, got %A" other

          testCase "the projection carries no key and no mark: they govern the write, which no requester builds"
          <| fun _ ->
              let root = underOrders [ keyed [ "c:orders.order_id" ]; mark "a:orders" ]

              let grants: Fuaran.DB.Grant list =
                  [ { Classification = "public"
                      Level = GrantLevel.RowLevel } ]

              Expect.equal (ModelProjection.project root grants) (ModelProjection.project model grants) "the same"

          testCase "the check reaches each fixture's verdict, and every refusal code is reached by one"
          <| fun _ ->
              for f in Fuaran.DB.Conformance.AppendFixtures.all do
                  match Append.admit f.Writer Fuaran.DB.Conformance.AppendFixtures.model f.Request, f.Refused with
                  | Ok _, None -> ()
                  | Error r, Some code -> Expect.equal (Append.code r) code f.Id
                  | other -> failtestf "%s: %A" f.Id other

              Expect.equal
                  (Fuaran.DB.Conformance.AppendFixtures.all |> List.choose _.Refused |> Set.ofList)
                  (Set.ofList Append.codes)
                  "each reason"

              Expect.equal (Append.codes |> List.length) (Append.codes |> List.distinct |> List.length) "codes distinct"

          testCase "an admitted append carries its columns in the append's order, Core's cells and the timeout"
          <| fun _ ->
              let f =
                  Fuaran.DB.Conformance.AppendFixtures.all
                  |> List.find (fun f -> f.Id = "append-columns-reordered")

              match Append.admit f.Writer Fuaran.DB.Conformance.AppendFixtures.model f.Request with
              | Ok a ->
                  Expect.equal (a.Columns |> List.map _.Name) f.Request.Columns "the append's order"
                  Expect.equal a.Rows f.Request.Rows "the cells"
                  Expect.equal a.Table.Physical "LEDGER_EVENTS" "the table"
                  Expect.equal a.TimeoutSeconds (Some 30) "the model's timeout"
                  Expect.equal a.Principal "ledger-writer" "the principal"
              | Error r -> failtestf "%s" (Append.describe r)

          testCase "every refusal describes itself in one sentence"
          <| fun _ ->
              for f in Fuaran.DB.Conformance.AppendFixtures.all do
                  match Append.admit f.Writer Fuaran.DB.Conformance.AppendFixtures.model f.Request with
                  | Error r -> Expect.isNotEmpty (Append.describe r) f.Id
                  | Ok _ -> () ]
