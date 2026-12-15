module Fuaran.DB.Tests.RulesTests

open System
open Expecto
open Fuaran.Core
open Fuaran.Compute
open Fuaran.DB
open Fuaran.DB.Tests.Sample

let private codes (root: ModelNode) =
    ModelRules.check root |> List.map (fun d -> d.Code, d.Node)

let private expectOnly (code: string) (node: string) (root: ModelNode) =
    Expect.equal (codes root) [ code, Some node ] (sprintf "exactly one %s at %s" code node)

// ---- the small-stack harness every Phase 108 test runs under (DECISIONS.md D43) ----

/// A thread stack small enough that a walk recursing once per level of an expression nested a hundred
/// thousand deep ends the process: a stack overflow is not catchable, so a missing bound is a dead test
/// run, never an exception to assert on.
let smallStackBytes = 256 * 1024

/// `f`'s answer, run on a thread whose stack is `smallStackBytes`.
let onSmallStack (f: unit -> 'a) : 'a =
    let answer = ref None
    let failure = ref None

    let worker =
        Threading.Thread(
            (fun () ->
                try
                    answer.Value <- Some(f ())
                with e ->
                    failure.Value <- Some e),
            smallStackBytes
        )

    worker.Start()
    worker.Join()

    match failure.Value, answer.Value with
    | Some e, _ ->
        Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e).Throw() |> ignore
        failwith "unreachable"
    | None, Some a -> a
    | None, None -> failwith "the worker gave no answer"

/// An expression `levels` deep that is far past the nesting ceiling, built without recursion. Never
/// compared, hashed or printed whole: each of those would recurse through it.
let deepChain (levels: int) (leaf: ColExpr) : ColExpr =
    let mutable e = leaf

    for _ in 1..levels do
        e <- Not e

    e

/// How deep the chains of these tests go: far past any stack, past the ceiling by five orders.
let deepLevels = 100_000

/// A shared-reference expression of `depth` levels, each naming the one below it twice: 2^depth paths.
let sharedDag (depth: int) (leaf: ColExpr) : ColExpr =
    let mutable e = leaf

    for _ in 1..depth do
        e <- Binary(And, e, e)

    e

[<Tests>]
let tests =
    testList
        "model rules"
        [ testCase "the worked model is clean"
          <| fun _ -> Expect.isEmpty (ModelRules.check model) "no defects"

          testCase
              "the registry builds through Core's constructors, and each family runs alone over the sample model as it runs in the registry"
          <| fun _ ->
              // Core 0.45.0 made `RuleFamily` opaque; a family built as a record failed the type
              // initialiser of `ModelRules` at run time, before any rule ran.
              let families = ModelRules.registry.Families

              Expect.equal
                  (families |> List.map _.Id)
                  [ "containment"; "model"; "tables"; "joins"; "measures"; "sources" ]
                  "the families, in registration order"

              let alone (root: ModelNode) =
                  families
                  |> List.collect (fun f -> Validator.runAll ModelNode.witness { Families = [ f ] } root)

              let dangling =
                  model
                  |> replace "j:orders-lines" (fun n ->
                      match n.Kind with
                      | NodeKind.Join j ->
                          { n with
                              Kind = NodeKind.Join { j with Right = "t:returns" } }
                      | _ -> n)

              let stray =
                  { model with
                      Children = model.Children @ [ col "c:stray" "stray" IntType "public" ] }

              for label, root in
                  [ "the worked model", model
                    "a dangling join", dangling
                    "a stray column", stray ] do
                  Expect.equal (alone root) (ModelRules.check root) (sprintf "%s: each family alone, in order" label)

              Expect.isEmpty (alone model) "every family is clean on the worked model"
              Expect.isNonEmpty (alone dangling) "a family reports the dangling join"

          testCase "a join between tables the model does not hold is refused"
          <| fun _ ->
              model
              |> replace "j:orders-lines" (fun n ->
                  match n.Kind with
                  | NodeKind.Join j ->
                      { n with
                          Kind = NodeKind.Join { j with Right = "t:returns" } }
                  | _ -> n)
              |> expectOnly ModelRules.JoinDangling "j:orders-lines"

          testCase "a join keyed on a column of another table is refused"
          <| fun _ ->
              model
              |> replace "j:orders-lines" (fun n ->
                  match n.Kind with
                  | NodeKind.Join j ->
                      { n with
                          Kind =
                              NodeKind.Join
                                  { j with
                                      On = [ "c:orders.order_id", "c:customers.customer_id" ] } }
                  | _ -> n)
              |> expectOnly ModelRules.JoinKeyForeign "j:orders-lines"

          testCase "a join relating columns of different types is refused"
          <| fun _ ->
              model
              |> replace "j:orders-lines" (fun n ->
                  match n.Kind with
                  | NodeKind.Join j ->
                      { n with
                          Kind =
                              NodeKind.Join
                                  { j with
                                      On = [ "c:orders.order_id", "c:lines.sku" ] } }
                  | _ -> n)
              |> expectOnly ModelRules.JoinKeyType "j:orders-lines"

          testCase "a measure over a column of the wrong type is refused"
          <| fun _ ->
              model
              |> replace "x:revenue" (fun n ->
                  { n with
                      Kind =
                          NodeKind.Measure
                              { Name = "revenue"
                                Fn = Mean
                                Column = "c:orders.channel" } })
              |> expectOnly ModelRules.MeasureType "x:revenue"

          testCase "a count over a string column is a measure the model admits"
          <| fun _ ->
              model
              |> replace "x:revenue" (fun n ->
                  { n with
                      Kind =
                          NodeKind.Measure
                              { Name = "channels"
                                Fn = CountDistinct
                                Column = "c:orders.channel" } })
              |> ModelRules.check
              |> fun ds -> Expect.isEmpty ds "admitted"

          testCase "a 64-bit integer is a key, a join key and a measure wherever an int is (Phase 109, D46)"
          <| fun _ ->
              let retype (ty: ColumnType) (n: ModelNode) =
                  match n.Kind with
                  | NodeKind.Column c ->
                      { n with
                          Kind = NodeKind.Column(ColumnSpec.create c.Name c.Physical ty c.Classification) }
                  | _ -> n

              let wide =
                  model
                  |> replace "c:orders.order_id" (retype Int64Type)
                  |> replace "c:lines.order_id" (retype Int64Type)
                  |> replace "x:revenue" (fun n ->
                      { n with
                          Kind =
                              NodeKind.Measure
                                  { Name = "orders"
                                    Fn = Sum
                                    Column = "c:orders.order_id" } })

              Expect.isEmpty (ModelRules.check wide) "a relation on two 64-bit keys, and a sum of one, admitted"

              for fn in [ Mean; Min; Max; Count; CountDistinct ] do
                  wide
                  |> replace "x:revenue" (fun n ->
                      { n with
                          Kind =
                              NodeKind.Measure
                                  { Name = "orders"
                                    Fn = fn
                                    Column = "c:orders.order_id" } })
                  |> ModelRules.check
                  |> fun ds -> Expect.isEmpty ds (sprintf "%A over a 64-bit integer is a measure" fn)

              // An int key related to a 64-bit one is two types: the reference matches no row across them.
              model
              |> replace "c:lines.order_id" (retype Int64Type)
              |> expectOnly ModelRules.JoinKeyType "j:orders-lines"

          testCase "a row policy naming a column the table lacks is refused"
          <| fun _ ->
              let defects =
                  model
                  |> replace "p:orders.web" (fun n ->
                      { n with
                          Kind =
                              NodeKind.RowPolicy
                                  { Name = "web-only"
                                    Predicate = Binary(Eq, Col "sales_channel", Lit(Str "web")) } })
                  |> ModelRules.check

              match defects with
              | [ d ] ->
                  Expect.equal d.Code ModelRules.PolicyColumn "the code"
                  Expect.stringContains d.Message "sales_channel" "names the column"
                  Expect.stringContains d.Message "channel" "names the members"
              | other -> failtestf "expected one defect, got %A" other

          testCase
              "a row policy whose predicate is past the bounds is one defect with its own code, and is not walked (D43)"
          <| fun _ ->
              let over (predicate: ColExpr) =
                  model
                  |> replace "p:orders.web" (fun n ->
                      { n with
                          Kind =
                              NodeKind.RowPolicy
                                  { Name = "web-only"
                                    Predicate = predicate } })

              let atCeiling = over (deepChain (ExprBounds.maxDepth - 1) (Col "channel"))
              Expect.isEmpty (ModelRules.check atCeiling) "a predicate at the ceiling reads clean"

              for what, predicate, bound in
                  [ "one level past the depth ceiling",
                    deepChain ExprBounds.maxDepth (Col "channel"),
                    ExprBound.Depth ExprBounds.maxDepth
                    "a chain of 100000 levels",
                    deepChain deepLevels (Col "channel"),
                    ExprBound.Depth ExprBounds.maxDepth
                    "a shared DAG of 2^60 paths", sharedDag 60 (Col "channel"), ExprBound.Nodes ExprBounds.maxNodes ] do
                  let defects = onSmallStack (fun () -> ModelRules.check (over predicate))

                  match defects with
                  | [ d ] ->
                      Expect.equal d.Code ModelRules.PolicyExprBound (sprintf "%s: the code" what)
                      Expect.equal d.Node (Some "p:orders.web") (sprintf "%s: the policy node" what)
                      Expect.equal d.Related [ "t:orders" ] (sprintf "%s: the table" what)
                      Expect.stringContains d.Message "web-only" (sprintf "%s: names the policy" what)

                      match bound with
                      | ExprBound.Depth c ->
                          Expect.stringContains
                              d.Message
                              (sprintf "deeper than %d levels" c)
                              (sprintf "%s: the ceiling" what)
                      | ExprBound.Nodes c ->
                          Expect.stringContains
                              d.Message
                              (sprintf "more than %d nodes" c)
                              (sprintf "%s: the ceiling" what)
                  | other -> failtestf "%s: expected one defect, got %d" what (List.length other)

              Expect.contains ModelRules.codes ModelRules.PolicyExprBound "a listed code"
              Expect.equal ModelRules.PolicyExprBound "DB-POLICY-EXPR-BOUND" "the spelling is a contract"

          testCase "a policy past the bounds reports no column defect, though it names a column the table lacks"
          <| fun _ ->
              let defects =
                  model
                  |> replace "p:orders.web" (fun n ->
                      { n with
                          Kind =
                              NodeKind.RowPolicy
                                  { Name = "web-only"
                                    Predicate = deepChain deepLevels (Col "no_such_column") } })
                  |> ModelRules.check
                  |> fun ds -> ds |> List.map _.Code

              Expect.equal defects [ ModelRules.PolicyExprBound ] "only the bound: the predicate is not read"

          testCase "a classification outside the declared set is refused"
          <| fun _ ->
              model
              |> replace "c:customers.email" (fun _ -> col "c:customers.email" "email" StringType "secret")
              |> expectOnly ModelRules.ClassificationUndeclared "c:customers.email"

          testCase "a limit that is not positive is refused"
          <| fun _ ->
              for bad in [ 0; -1 ] do
                  model
                  |> replace "l:rows" (fun n ->
                      { n with
                          Kind = NodeKind.Limit(LimitSpec.rows "rows" bad) })
                  |> expectOnly ModelRules.LimitNonPositive "l:rows"

          testCase "a cost cap out of range is refused: a negative join or grouping cap, a floor or timeout below one"
          <| fun _ ->
              let rows = LimitSpec.rows "rows" 10

              for bad in
                  [ { rows with MaxJoins = Some -1 }
                    { rows with MaxGroupKeys = Some -1 }
                    { rows with MinGroupSize = Some 0 }
                    { rows with TimeoutSeconds = Some 0 } ] do
                  model
                  |> replace "l:rows" (fun n -> { n with Kind = NodeKind.Limit bad })
                  |> expectOnly ModelRules.LimitNonPositive "l:rows"

              // zero joins and zero grouping keys are caps, not faults
              Expect.isNone
                  (LimitSpec.fault
                      { rows with
                          MaxJoins = Some 0
                          MaxGroupKeys = Some 0 })
                  "a cap of zero admits none"

          testCase "duplicate table and column names are refused"
          <| fun _ ->
              model
              |> replace "t:lines" (fun n ->
                  { n with
                      Kind = NodeKind.Table { Name = "orders"; Physical = "dbo.x" } })
              |> expectOnly ModelRules.NameDuplicate "m:retail"

          testCase "a decoded tree that breaks containment is reported, not trusted"
          <| fun _ ->
              let bad =
                  { model with
                      Children = model.Children @ [ col "c:stray" "stray" IntType "public" ] }

              Expect.equal (codes bad) [ Validator.IllegalChildCode, Some "c:stray" ] "containment" ]
