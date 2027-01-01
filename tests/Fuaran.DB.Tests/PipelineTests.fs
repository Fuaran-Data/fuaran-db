module Fuaran.DB.Tests.PipelineTests

open Expecto
open Fuaran.Core
open Fuaran.Compute
open Fuaran.DB
open Fuaran.DB.Tests.Sample
open Fuaran.DB.Tests.RulesTests

let private check source pipeline =
    PipelineCheck.check model source pipeline

let private refused (r: Result<SchemaKnowledge, PipelineRefusal>) : PipelineRefusal =
    match r with
    | Error e -> e
    | Ok k -> failtestf "expected a refusal, the walk closed on %A" (SchemaWalk.names k)

/// The pipeline check refused for the size of the expression at `step`, by `bound`.
let private tooLarge (step: int) (bound: ExprBound) (what: string) (r: Result<SchemaKnowledge, PipelineRefusal>) =
    match r with
    | Error(PipelineRefusal.ExpressionTooLarge(s, b)) ->
        Expect.equal (s, b) (step, bound) (sprintf "%s: the step and the ceiling crossed" what)
    | Error other -> failtestf "%s: refused by another rule first: %s" what (PipelineCheck.describe other)
    | Ok _ -> failtestf "%s: the check passed" what

/// The two steps the compute core holds and this release does not admit (DECISIONS.md D50), by their wire
/// tags: each keeps rows of its input whole, choosing them by `x`, `y` and the withheld flag.
let stepsNotAdmitted (x: string) (y: string) (withheld: string option) : (string * Transform) list =
    [ "lttb",
      Lttb
          { LttbSpec.create x y 10 with
              Withheld = withheld }
      "envelopeBin",
      EnvelopeBin
          { EnvelopeBinSpec.create x y 10 with
              Withheld = withheld } ]

let private depthCrossed = ExprBound.Depth ExprBounds.maxDepth
let private nodesCrossed = ExprBound.Nodes ExprBounds.maxNodes

[<Tests>]
let tests =
    testList
        "pipeline against model"
        [ testCase "a pipeline over modelled columns and a declared relation passes, closed"
          <| fun _ ->
              let pipeline =
                  [ Filter(Binary(Ge, Col "order_date", Param "asOf"))
                    Join(Ref "order_lines", [ "order_id", "order_id" ], Inner)
                    GroupBy(
                        [ "channel" ],
                        [ { Name = "rev"
                            Fn = Sum
                            Of = "line_revenue"
                            Weight = None } ]
                    )
                    Sort [ Slot.Lit "rev", Desc ]
                    Transform.limit 10 0 ]

              match check (Ref "orders") pipeline with
              | Ok k ->
                  Expect.isTrue (SchemaWalk.isClosed k) "closed"
                  Expect.equal (SchemaWalk.names k) [ "channel"; "rev" ] "the output"
              | Error e -> failtestf "refused: %s" (PipelineCheck.describe e)

          testCase "a column the model does not name is refused, naming it and the members"
          <| fun _ ->
              match refused (check (Ref "orders") [ Filter(Binary(Gt, Col "discount", Lit(Int 0))) ]) with
              | PipelineRefusal.UnknownColumn(step, column, members) ->
                  Expect.equal step 1 "the first step"
                  Expect.equal column "discount" "the column"
                  Expect.equal members [ "order_id"; "customer_id"; "order_date"; "revenue"; "channel" ] "the members"
              | other -> failtestf "expected UnknownColumn, got %A" other

          testCase "a column the steps before have aggregated away is refused at the step that reads it"
          <| fun _ ->
              let pipeline =
                  [ GroupBy(
                        [ "channel" ],
                        [ { Name = "n"
                            Fn = Count
                            Of = "order_id"
                            Weight = None } ]
                    )
                    Filter(Binary(Gt, Col "revenue", Lit(Int 0))) ]

              match refused (check (Ref "orders") pipeline) with
              | PipelineRefusal.UnknownColumn(2, "revenue", members) ->
                  Expect.equal members [ "channel"; "n" ] "members"
              | other -> failtestf "expected UnknownColumn at step 2, got %A" other

          testCase "a derived column is a member for the steps after it"
          <| fun _ ->
              let pipeline =
                  [ Derive("doubled", Binary(Mul, Col "revenue", Lit(Int 2)))
                    Filter(Binary(Gt, Col "doubled", Lit(Int 0))) ]

              Expect.isOk (check (Ref "orders") pipeline) "admitted"

          testCase "a table the model does not hold is refused"
          <| fun _ ->
              match refused (check (Ref "returns") []) with
              | PipelineRefusal.UnknownTable(0, "returns", tables) ->
                  Expect.equal tables [ "orders"; "order_lines"; "customers" ] "the tables"
              | other -> failtestf "expected UnknownTable, got %A" other

          testCase "a join between tables the model does not relate is refused"
          <| fun _ ->
              match
                  refused (check (Ref "order_lines") [ Join(Ref "customers", [ "order_id", "customer_id" ], Inner) ])
              with
              | PipelineRefusal.UnrelatedJoin(1, "customers", _, relations) ->
                  Expect.isEmpty relations "no relation between order lines and customers"
              | other -> failtestf "expected UnrelatedJoin, got %A" other

          testCase "a join on keys the relation does not declare is refused, naming the relation"
          <| fun _ ->
              match refused (check (Ref "orders") [ Join(Ref "customers", [ "order_id", "customer_id" ], Left) ]) with
              | PipelineRefusal.UnrelatedJoin(1, "customers", _, relations) ->
                  Expect.equal relations [ "customer_id = customer_id" ] "the declared relation"
              | other -> failtestf "expected UnrelatedJoin, got %A" other

          testCase "a relation is usable from either side"
          <| fun _ ->
              Expect.isOk
                  (check (Ref "order_lines") [ Join(Ref "orders", [ "order_id", "order_id" ], Semi) ])
                  "declared orders -> lines, joined lines -> orders"

          testCase "a right-hand key the joined table lacks is refused"
          <| fun _ ->
              match refused (check (Ref "orders") [ Join(Ref "order_lines", [ "order_id", "order_ref" ], Inner) ]) with
              | PipelineRefusal.UnknownColumn(1, "order_ref", members) ->
                  Expect.equal members [ "order_id"; "sku"; "qty"; "line_revenue" ] "the joined table's members"
              | other -> failtestf "expected UnknownColumn, got %A" other

          testCase "an open walk is a refusal at the first read from it"
          <| fun _ ->
              let pipeline =
                  [ Pivot
                        { Index = [ "order_date" ]
                          On = "channel"
                          Values = "revenue"
                          Agg = Sum }
                    Filter(Binary(Gt, Col "web", Lit(Int 0))) ]

              match refused (check (Ref "orders") pipeline) with
              | PipelineRefusal.OpenWalk(2, _) -> ()
              | other -> failtestf "expected OpenWalk at step 2, got %A" other

          testCase "a downsampling step is refused by name, before any column of the pipeline is read (D50)"
          <| fun _ ->
              for kind, step in stepsNotAdmitted "order_date" "revenue" None do
                  Expect.equal
                      (refused (check (Ref "orders") [ step ]))
                      (PipelineRefusal.StepNotAdmitted(1, kind))
                      (kind + ": alone, over columns the model holds")

                  // a column the model does not hold, at the step before and in the step itself, is not the
                  // refusal: the step is refused before the walk reads either
                  Expect.equal
                      (refused (check (Ref "orders") [ Filter(Binary(Gt, Col "discount", Lit(Int 0))); step; Distinct ]))
                      (PipelineRefusal.StepNotAdmitted(2, kind))
                      (kind + ": ahead of an unknown column at step 1")

              for kind, step in stepsNotAdmitted "no_such_x" "no_such_y" (Some "no_such_flag") do
                  Expect.equal
                      (refused (check (Ref "orders") [ Distinct; step ]))
                      (PipelineRefusal.StepNotAdmitted(2, kind))
                      (kind + ": over columns the model does not hold")

          testCase "a downsampling step inside a grouped operand is refused by name and by operand (D50)"
          <| fun _ ->
              for kind, step in stepsNotAdmitted "order_id" "line_revenue" None do
                  let operand =
                      { Name = "sampled"
                        Table = "order_lines"
                        Pipeline =
                          [ step
                            GroupBy(
                                [ "order_id" ],
                                [ { Name = "rev"
                                    Fn = Sum
                                    Of = "line_revenue"
                                    Weight = None } ]
                            ) ] }

                  let joined = [ Join(Ref "sampled", [ "order_id", "order_id" ], Inner) ]

                  match PipelineCheck.checkWith model [ operand ] (Ref "orders") joined with
                  | Error(PipelineRefusal.Operand("sampled", PipelineRefusal.StepNotAdmitted(1, k))) ->
                      Expect.equal k kind "the step, by name"
                  | other -> failtestf "%s: %A" kind other

          testCase "the refusal of a step not admitted names the step, its place, its code and a rewrite (D50)"
          <| fun _ ->
              for kind, _ in stepsNotAdmitted "x" "y" None do
                  let r = PipelineRefusal.StepNotAdmitted(3, kind)
                  Expect.equal (PipelineCheck.code r) "FDB-PIPE-STEP-NOT-ADMITTED" "the code"
                  Expect.stringContains (PipelineCheck.describe r) (sprintf "step 3 is a '%s' step" kind) "the sentence"
                  let remedy = PipelineCheck.remedy r
                  Expect.equal remedy.Code "FDB-PIPE-STEP-NOT-ADMITTED" "the remedy's code"
                  Expect.stringContains remedy.Summary kind "the remedy's sentence"

                  Expect.equal
                      remedy.Action
                      (RemedyAction.RewritePipeline(sprintf "remove the '%s' step" kind))
                      "the remedy's action"

          testCase "an embedded operand is refused"
          <| fun _ ->
              let embedded = Embedded { Schema = []; Columns = [] }

              Expect.equal
                  (refused (check (Ref "orders") [ Union embedded ]))
                  (PipelineRefusal.EmbeddedOperand 1)
                  "refused"

              Expect.equal (refused (check embedded [])) (PipelineRefusal.EmbeddedOperand 0) "as a source too"

          testCase "a sort key bound at run time is refused until it is substituted"
          <| fun _ ->
              let pipeline = [ Sort [ Slot.Param "by", Asc ] ]

              Expect.equal (refused (check (Ref "orders") pipeline)) (PipelineRefusal.UnboundSortKey(1, "by")) "refused"

              let bound = Transform.substitute (Map.ofList [ "by", Str "revenue" ]) pipeline
              Expect.isOk (check (Ref "orders") bound) "admitted once bound to a member"

              let unbound = Transform.substitute (Map.ofList [ "by", Str "password" ]) pipeline

              match refused (check (Ref "orders") unbound) with
              | PipelineRefusal.UnknownColumn(1, "password", _) -> ()
              | other -> failtestf "expected UnknownColumn, got %A" other

          // ---- lineage (DECISIONS.md D19) ----

          testCase "a join after a rename of the key follows the key to its model column"
          <| fun _ ->
              let pipeline =
                  [ Project [ "order_id", "ref"; "customer_id", "buyer"; "revenue", "revenue" ]
                    Join(Ref "customers", [ "buyer", "customer_id" ], Inner) ]

              Expect.isOk (check (Ref "orders") pipeline) "the renamed key is the relation's column"

          testCase "a join after a grouping that keeps the key as a grouping key is admitted"
          <| fun _ ->
              let pipeline =
                  [ GroupBy(
                        [ "customer_id" ],
                        [ { Name = "spend"
                            Fn = Sum
                            Of = "revenue"
                            Weight = None } ]
                    )
                    Join(Ref "customers", [ "customer_id", "customer_id" ], Left) ]

              Expect.isOk (check (Ref "orders") pipeline) "the grouping keeps the relation"

          testCase "a grouping that aggregates the key loses the relation, and the refusal says the key is an aggregate"
          <| fun _ ->
              let pipeline =
                  [ GroupBy(
                        [ "channel" ],
                        [ { Name = "customer_id"
                            Fn = Max
                            Of = "customer_id"
                            Weight = None } ]
                    )
                    Join(Ref "customers", [ "customer_id", "customer_id" ], Left) ]

              match refused (check (Ref "orders") pipeline) with
              | PipelineRefusal.UnresolvedJoinKey(2, "customers", "customer_id", resolved) as r ->
                  Expect.stringContains resolved "aggregate Max of 'customer_id' at step 1" "names the aggregate"
                  Expect.stringContains resolved "'channel'" "names the keys the grouping kept"
                  Expect.stringContains (PipelineCheck.describe r) "join" "described"
              | other -> failtestf "expected UnresolvedJoinKey, got %A" other

          testCase "a grouping that drops the key loses it from the rows"
          <| fun _ ->
              let pipeline =
                  [ GroupBy(
                        [ "channel" ],
                        [ { Name = "spend"
                            Fn = Sum
                            Of = "revenue"
                            Weight = None } ]
                    )
                    Join(Ref "customers", [ "customer_id", "customer_id" ], Left) ]

              match refused (check (Ref "orders") pipeline) with
              | PipelineRefusal.UnknownColumn(2, "customer_id", members) ->
                  Expect.equal members [ "channel"; "spend" ] "what the grouping kept"
              | other -> failtestf "expected UnknownColumn, got %A" other

          testCase "a derivation named like the key matches no relation, even one that copies it"
          <| fun _ ->
              for e in [ Col "customer_id"; Binary(Add, Col "customer_id", Lit(Int 0)) ] do
                  let pipeline =
                      [ Derive("customer_id", e)
                        Join(Ref "customers", [ "customer_id", "customer_id" ], Inner) ]

                  match refused (check (Ref "orders") pipeline) with
                  | PipelineRefusal.UnresolvedJoinKey(2, "customers", "customer_id", resolved) ->
                      Expect.equal resolved "is derived at step 1" "names the derivation"
                  | other -> failtestf "expected UnresolvedJoinKey, got %A" other

          testCase "a key renamed to the relation's column name, but carrying another column, is refused"
          <| fun _ ->
              let pipeline =
                  [ Project [ "order_id", "customer_id"; "revenue", "revenue" ]
                    Join(Ref "customers", [ "customer_id", "customer_id" ], Inner) ]

              match refused (check (Ref "orders") pipeline) with
              | PipelineRefusal.UnrelatedJoin(2, "customers", _, relations) ->
                  Expect.equal relations [ "customer_id = customer_id" ] "the relation it does not follow"
              | other -> failtestf "expected UnrelatedJoin, got %A" other

          testCase "a joined table's key, suffixed _right, is followed to its own model column"
          <| fun _ ->
              let pipeline =
                  [ Join(Ref "customers", [ "customer_id", "customer_id" ], Inner)
                    Join(Ref "orders", [ "customer_id_right", "customer_id" ], Semi) ]

              Expect.isOk (check (Ref "orders") pipeline) "customers.customer_id relates to orders.customer_id"

          testCase "a union loses every key's model column, and says so"
          <| fun _ ->
              let pipeline =
                  [ Union(Ref "orders")
                    Join(Ref "customers", [ "customer_id", "customer_id" ], Inner) ]

              match refused (check (Ref "orders") pipeline) with
              | PipelineRefusal.UnresolvedJoinKey(2, "customers", "customer_id", resolved) ->
                  Expect.stringContains resolved "union at step 1" "names the union"
              | other -> failtestf "expected UnresolvedJoinKey, got %A" other

          testCase "a grouped operand's key is matched on the left key's lineage, after a rename"
          <| fun _ ->
              let operand =
                  { Name = "per_order"
                    Table = "order_lines"
                    Pipeline =
                      [ GroupBy(
                            [ "order_id" ],
                            [ { Name = "items"
                                Fn = Count
                                Of = "sku"
                                Weight = None } ]
                        ) ] }

              let renamed =
                  [ Project [ "order_id", "ref"; "revenue", "revenue" ]
                    Join(Ref "per_order", [ "ref", "order_id" ], Left) ]

              Expect.isOk (PipelineCheck.checkWith model [ operand ] (Ref "orders") renamed) "admitted"

              let derived =
                  [ Derive("ref", Col "order_id")
                    Join(Ref "per_order", [ "ref", "order_id" ], Left) ]

              match PipelineCheck.checkWith model [ operand ] (Ref "orders") derived with
              | Error(PipelineRefusal.UnresolvedJoinKey(2, "per_order", "ref", "is derived at step 1")) -> ()
              | other -> failtestf "expected UnresolvedJoinKey, got %A" other

          testCase "the staged shapes pass the check: each join key is followed to its model column"
          <| fun _ ->
              for name, pipeline in Staged.shapes do
                  match PipelineCheck.checkWith Staged.model Staged.operands (Ref "order_headers") pipeline with
                  | Ok _ -> ()
                  | Error e -> failtestf "%s: %s" name (PipelineCheck.describe e)

          testCase "a join between two stages, neither a model table, is refused by name"
          <| fun _ ->
              let pipeline =
                  Staged.orderStage
                  @ [ Join(Ref "line_checks", [ "day", "day"; "store", "store" ], Left) ]

              match PipelineCheck.checkWith Staged.model Staged.operands (Ref "order_headers") pipeline with
              | Error(PipelineRefusal.UnknownTable(_, "line_checks", _)) -> ()
              | other -> failtestf "expected UnknownTable, got %A" other

          testCase
              "a clustering's assignments add 'cluster' to its input; its centres and summary close on its keys (D23)"
          <| fun _ ->
              let kmeans (output: KMeansOutput) =
                  KMeans
                      { KMeansSpec.create [ "revenue", Col "revenue"; "late", Col "customer_id" ] 2 7L with
                          GroupBy = [ "channel" ]
                          Output = output }

              let namesAfter (output: KMeansOutput) =
                  match check (Ref "orders") [ kmeans output; Transform.limit 10 0 ] with
                  | Ok k -> SchemaWalk.names k
                  | Error e -> failtestf "%A refused: %s" output (PipelineCheck.describe e)

              Expect.equal
                  (namesAfter KMeansOutput.Assignments)
                  [ "order_id"; "customer_id"; "order_date"; "revenue"; "channel"; "cluster" ]
                  "the input rows, with their cluster"

              Expect.equal
                  (namesAfter KMeansOutput.Centres)
                  [ "channel"; "cluster"; "revenue"; "late"; "size"; "withinSS" ]
                  "a row per group and cluster"

              Expect.equal
                  (namesAfter KMeansOutput.Summary)
                  [ "channel"; "k"; "restarts"; "iterations"; "withinSS"; "converged"; "seed" ]
                  "a row per group"

              match
                  check (Ref "orders") [ kmeans KMeansOutput.Summary; Filter(Binary(Gt, Col "revenue", Lit(Int 0))) ]
              with
              | Error(PipelineRefusal.UnknownColumn(2, "revenue", _)) -> ()
              | other -> failtestf "a column the summary does not state: %A" other

              match check (Ref "orders") [ KMeans(KMeansSpec.create [ "x", Col "no_such_column" ] 2 7L) ] with
              | Error(PipelineRefusal.UnknownColumn(1, "no_such_column", _)) -> ()
              | other -> failtestf "a feature over a column the rows lack: %A" other

          testCase "a resampling's replicates and summary close on its keys and their columns (D23)"
          <| fun _ ->
              let bootstrap (output: BootstrapOutput) =
                  Bootstrap
                      { BootstrapSpec.create
                            [ { Name = "rev"
                                Fn = Sum
                                Of = "revenue"
                                Weight = None } ]
                            20
                            7L with
                          GroupBy = [ "channel" ]
                          Cluster = Some "customer_id"
                          Level = Some 0.9
                          Output = output }

              let namesAfter (output: BootstrapOutput) =
                  match check (Ref "orders") [ bootstrap output; Transform.limit 10 0 ] with
                  | Ok k -> SchemaWalk.names k
                  | Error e -> failtestf "%A refused: %s" output (PipelineCheck.describe e)

              Expect.equal (namesAfter BootstrapOutput.Replicates) [ "channel"; "replicate"; "rev" ] "per replicate"

              Expect.equal
                  (namesAfter BootstrapOutput.Summary)
                  [ "channel"; "aggregate"; "estimate"; "std_error"; "lower"; "upper" ]
                  "per aggregate"

              let unknownCluster =
                  Bootstrap
                      { BootstrapSpec.create
                            [ { Name = "rev"
                                Fn = Sum
                                Of = "revenue"
                                Weight = None } ]
                            20
                            7L with
                          Cluster = Some "no_such_column" }

              match check (Ref "orders") [ unknownCluster ] with
              | Error(PipelineRefusal.UnknownColumn(1, "no_such_column", _)) -> ()
              | other -> failtestf "a cluster column the rows lack: %A" other

          testCase "a join after either step follows a kept key to its model column, and refuses a computed one (D23)"
          <| fun _ ->
              let toCustomers = Join(Ref "customers", [ "customer_id", "customer_id" ], Inner)

              let summary =
                  KMeans
                      { KMeansSpec.create [ "revenue", Col "revenue" ] 2 7L with
                          GroupBy = [ "customer_id" ]
                          Output = KMeansOutput.Summary }

              let assignments = KMeans(KMeansSpec.create [ "revenue", Col "revenue" ] 2 7L)

              let replicates =
                  Bootstrap
                      { BootstrapSpec.create
                            [ { Name = "rev"
                                Fn = Sum
                                Of = "revenue"
                                Weight = None } ]
                            20
                            7L with
                          GroupBy = [ "customer_id" ] }

              for step in [ summary; assignments; replicates ] do
                  Expect.isOk (check (Ref "orders") [ step; toCustomers ]) (sprintf "%A keeps the key" step)

              match
                  check (Ref "orders") [ assignments; Join(Ref "customers", [ "cluster", "customer_id" ], Inner) ]
              with
              | Error(PipelineRefusal.UnresolvedJoinKey(2, "customers", "cluster", why)) ->
                  Expect.stringContains why "clustering's output at step 1" "names what the key resolved to"
              | other -> failtestf "a cluster joined as a key: %A" other

              // in a grouped operand, the operand's keys are followed through it as through a grouping
              let clustered =
                  { Name = "clustered"
                    Table = "orders"
                    Pipeline = [ summary ] }

              Expect.isOk
                  (PipelineCheck.checkWith
                      model
                      [ clustered ]
                      (Ref "customers")
                      [ Join(Ref "clustered", [ "customer_id", "customer_id" ], Inner) ])
                  "a join to a clustering's summary on its key"

          testCase "a clustering's features are unit-checked as a derive's expression is (D23)"
          <| fun _ ->
              let unitOf (u: string) =
                  match Unit.parse u with
                  | Ok unit -> unit
                  | Error e -> failtestf "unit '%s' refused: %A" u e

              let measured (id: string) (name: string) (u: string) =
                  leaf
                      id
                      (NodeKind.Column
                          { ColumnSpec.create name (name.ToUpperInvariant()) FloatType "public" with
                              Field = Field.create name FloatType |> Field.withUnit (unitOf u) })

              let freight =
                  { model with
                      Children =
                          [ { Id = "s:freight"
                              Kind = NodeKind.Source { Name = "freight"; Fingerprint = None }
                              Children =
                                [ table
                                      "t:parcels"
                                      "parcels"
                                      [ measured "c:parcels.kg" "kg" "kg"; measured "c:parcels.lb" "lb" "[lb_av]" ] ] } ] }

              let mixed =
                  KMeans(KMeansSpec.create [ "weight", Binary(Add, Col "kg", Col "lb") ] 2 7L)

              match PipelineCheck.check freight (Ref "parcels") [ mixed ] with
              | Error(PipelineRefusal.UnitMismatch(1, at, "kg", "[lb_av]")) ->
                  Expect.stringContains at "kmeans feature 'weight'" "names the feature"
              | other -> failtestf "expected a unit refusal, got %A" other

              let converted =
                  KMeans(KMeansSpec.create [ "weight", Binary(Add, Col "kg", Convert(Col "lb", unitOf "kg")) ] 2 7L)

              Expect.isOk (PipelineCheck.check freight (Ref "parcels") [ converted ]) "one unit" ]


[<Tests>]
let exprBoundTests =
    testList
        "pipeline check expression bounds (D43)"
        [ testCase "a direct check over an expression 100000 levels deep answers a typed refusal on a small stack"
          <| fun _ ->
              onSmallStack (fun () ->
                  check (Ref "orders") [ Filter(deepChain deepLevels (Binary(Eq, Col "channel", Lit(Str "web")))) ])
              |> tooLarge 1 depthCrossed "the filter"

          testCase "a direct check over a shared DAG of 2^60 paths answers at the node ceiling, on a small stack"
          <| fun _ ->
              onSmallStack (fun () -> check (Ref "orders") [ Derive("x", sharedDag 60 (Col "revenue")) ])
              |> tooLarge 1 nodesCrossed "the derive"

          testCase "every expression a step carries is held to the bounds, at the step that carries it"
          <| fun _ ->
              let deep = deepChain deepLevels (Col "revenue")
              let bomb = sharedDag 60 (Col "revenue")
              let fn: FnDef = { Name = "f"; Params = []; Body = deep }

              for what, step, bound in
                  [ "a filter's predicate", Filter deep, depthCrossed
                    "a derive's expression", Derive("x", deep), depthCrossed
                    "a definition's body", Define fn, depthCrossed
                    "a fit's term", Fit(FitSpec.ols "revenue" [ "t", bomb ]), nodesCrossed
                    "a clustering's feature", KMeans(KMeansSpec.create [ "f", bomb ] 2 7L), nodesCrossed ] do
                  onSmallStack (fun () -> check (Ref "orders") [ Limit(Slot.Lit 5, Slot.Lit 0); step ])
                  |> tooLarge 2 bound what

          testCase
              "the bounds are held before any step is read: a later bomb is refused ahead of an earlier unknown column"
          <| fun _ ->
              onSmallStack (fun () ->
                  check
                      (Ref "orders")
                      [ Filter(Binary(Eq, Col "no_such_column", Lit(Int 1)))
                        Derive("x", deepChain deepLevels (Col "revenue")) ])
              |> tooLarge 2 depthCrossed "the second step"

          testCase "a grouped operand's expression past the bounds is refused at the join that brings it in"
          <| fun _ ->
              let bombed =
                  { Name = "bombed"
                    Table = "order_lines"
                    Pipeline =
                      [ Filter(Binary(Gt, deepChain deepLevels (Col "qty"), Lit(Int 0)))
                        GroupBy(
                            [ "order_id" ],
                            [ { Name = "n"
                                Fn = Count
                                Of = "qty"
                                Weight = None } ]
                        ) ] }

              onSmallStack (fun () ->
                  PipelineCheck.checkWith
                      model
                      [ bombed ]
                      (Ref "orders")
                      [ Limit(Slot.Lit 5, Slot.Lit 0)
                        Join(Ref "bombed", [ "order_id", "order_id" ], Inner) ])
              |> tooLarge 2 depthCrossed "the operand"

          testCase "an expression at the ceiling is read as before, and one past it is refused"
          <| fun _ ->
              let chain (levels: int) =
                  deepChain (levels - 2) (Binary(Eq, Col "channel", Lit(Str "web")))

              Expect.equal (ExprBounds.check (chain ExprBounds.maxDepth)) (Ok()) "the chain sits at the ceiling"

              match check (Ref "orders") [ Filter(chain ExprBounds.maxDepth) ] with
              | Ok k -> Expect.isNonEmpty (SchemaWalk.names k) "the walk closed"
              | Error r -> failtestf "refused at the ceiling: %s" (PipelineCheck.describe r)

              check (Ref "orders") [ Filter(chain (ExprBounds.maxDepth + 1)) ]
              |> tooLarge 1 depthCrossed "one level past"

          testCase "the refusal names its rule, the ceiling and a rewrite"
          <| fun _ ->
              let r = PipelineRefusal.ExpressionTooLarge(3, ExprBound.Depth ExprBounds.maxDepth)

              Expect.equal (PipelineCheck.code r) "FDB-PIPE-EXPR-BOUND" "the code"
              Expect.stringContains (PipelineCheck.describe r) "step 3" "the step"
              Expect.stringContains (PipelineCheck.describe r) "deeper than 64 levels" "the ceiling"

              Expect.stringContains
                  (PipelineCheck.describe (PipelineRefusal.ExpressionTooLarge(1, ExprBound.Nodes ExprBounds.maxNodes)))
                  "more than 1024 nodes"
                  "the node ceiling"

              Expect.equal (PipelineCheck.remedy r).Code "FDB-PIPE-EXPR-BOUND" "the remedy's code"

              match (PipelineCheck.remedy r).Action with
              | RemedyAction.RewritePipeline _ -> ()
              | other -> failtestf "remedied as %A" other ]
