namespace Fuaran.DB.Provider

open System.Text.RegularExpressions
open Fuaran.Core
open Fuaran.Compute
open Fuaran.DB

/// One generated case: a model, a pipeline over one of its sources, the bindings, and the rows of
/// every modelled table in MODEL names.
type PlacementCase =
    {
        /// The dataset model.
        Model: ModelNode
        /// The pipeline's source.
        Source: DataSource
        /// The pipeline, as written.
        Pipeline: Transform list
        /// The grouped operands its joins may name (DECISIONS.md D16).
        Operands: Operand list
        /// What it is evaluated under.
        Bindings: Bindings
        /// Every modelled table's rows, keyed and named by the model.
        Tables: Map<string, Table>
    }

/// The placement laws (`validator:Fuaran.DB.Provider.PlacementLaws`), on the shape of the compute
/// package's `plannerLaws`: over generated (model, pipeline, table) triples, the lowered prefix — run
/// by the executor a dialect is certified with — followed by the local suffix equals the reference
/// evaluator over the pipeline AS WRITTEN, the same table on `Ok` and the same `EvalError` on
/// `Error`.
///
/// The executor is a function, so the laws open no connection: a test supplies an in-memory
/// interpreter of the statement's form, a dialect's conformance run supplies an engine. It receives
/// every modelled table keyed and named PHYSICALLY, as a source would hold it.
[<RequireQualifiedAccess>]
module PlacementLaws =

    /// Run a statement over tables keyed by physical identifier, with physical column names: the
    /// result rows, positionally, or the refusal the engine reports.
    type Executor = Statement -> Map<string, Table> -> Result<Cell list list, EvalError>

    // ---- the model ----

    let private column (id: string) (name: string) (physical: string) (ty: ColumnType) : ModelNode =
        { Id = id
          Kind = NodeKind.Column(ColumnSpec.create name physical ty "public")
          Children = [] }

    /// A table of `(name, type)` columns over `cells`, one cell list per column. The sample draws
    /// only cells its column's type holds, so a refusal is a defect in the sample and throws.
    let private tableOf (columns: (string * ColumnType) list) (cells: Cell list list) : Table =
        { Schema = columns |> List.map (fun (n, ty) -> Field.create n ty)
          Columns =
            List.zip columns cells
            |> List.map (fun ((n, ty), cs) ->
                match Column.ofCells n ty cs with
                | Ok c -> c
                | Error e -> invalidArg n (ColumnCodec.errorString e)) }

    let private table (id: string) (name: string) (physical: string) (columns: ModelNode list) : ModelNode =
        { Id = id
          Kind = NodeKind.Table { Name = name; Physical = physical }
          Children = columns }

    let private relation (id: string) (left: string) (right: string) (on: (string * string) list) : ModelNode =
        { Id = id
          Kind =
            NodeKind.Join
                { Name = id
                  Left = left
                  Right = right
                  On = on }
          Children = [] }

    /// The model every case is drawn over: a fact table, a dimension it relates to, a second fact
    /// table relating to the first, and a table with no columns. Model names differ from physical
    /// identifiers throughout, so a statement that took a name from the request cannot pass by
    /// coincidence. `amount` is the type the measure column is drawn at.
    let modelOf (amount: ColumnType) : ModelNode =
        { Id = "m"
          Kind =
            NodeKind.Model
                { Name = "placement"
                  Classifications = [ "public" ]
                  Recordable = [] }
          Children =
            [ { Id = "src"
                Kind =
                  NodeKind.Source
                      { Name = "warehouse"
                        Fingerprint = None }
                Children =
                  [ table
                        "t:f"
                        "orders"
                        "FACT_ORDER"
                        [ column "c:f:id" "id" "ORD_ID" IntType
                          column "c:f:fk" "fk" "ORD_CUST" IntType
                          column "c:f:amt" "amt" "ORD_AMOUNT" amount
                          column "c:f:s" "s" "ORD_CHANNEL" StringType
                          column "c:f:b" "b" "ORD_FLAG" BoolType
                          column "c:f:d" "d" "ORD_DAY" DateType
                          column "c:f:big" "big" "ORD_POINTS" IntType ]
                    table
                        "t:d"
                        "customers"
                        "DIM_CUSTOMER"
                        [ column "c:d:id" "id" "CUST_ID" IntType
                          column "c:d:name" "name" "CUST_NAME" StringType
                          column "c:d:amt" "amt" "CUST_LIMIT" FloatType ]
                    table
                        "t:a"
                        "touches"
                        "FACT_TOUCH"
                        [ column "c:a:ref" "ref" "TOUCH_ORDER" IntType
                          column "c:a:w" "w" "TOUCH_WEIGHT" FloatType ]
                    table "t:e" "ledger" "EMPTY_LEDGER" [] ] }
              relation "j:order-customer" "t:f" "t:d" [ "c:f:fk", "c:d:id" ]
              relation "j:touch-order" "t:a" "t:f" [ "c:a:ref", "c:f:id" ] ] }

    /// The sample's model: `modelOf`, its orders carrying a 64-bit integer `wide` (DECISIONS.md D46).
    let private sampleModelOf (amount: ColumnType) : ModelNode =
        let rec widen (n: ModelNode) =
            if n.Id = "t:f" then
                { n with
                    Children = n.Children @ [ column "c:f:wide" "wide" "ORD_SERIAL" Int64Type ] }
            else
                { n with
                    Children = n.Children |> List.map widen }

        widen (modelOf amount)

    /// Every modelled table renamed to its physical identifiers — what an executor reads.
    let physicalTables (model: ModelNode) (tables: Map<string, Table>) : Map<string, Table> =
        Model.tables model
        |> List.choose (fun (node, spec) ->
            Map.tryFind spec.Name tables
            |> Option.map (fun t ->
                let rename =
                    Model.columns node |> List.map (fun (_, c) -> c.Name, c.Physical) |> Map.ofList

                let physical (name: string) =
                    Map.tryFind name rename |> Option.defaultValue name

                spec.Physical,
                { Schema = t.Schema |> List.map (fun f -> ColumnSpec.renameField (physical f.Name) f)
                  Columns = t.Columns |> List.map (fun c -> { c with Name = physical c.Name }) }))
        |> Map.ofList

    // ---- the sample ----

    /// The clock every case that pins one pins.
    let clock: ClockWitness =
        fun g ->
            match g with
            | NowGrain.Date -> Date "2026-06-02"
            | NowGrain.Timestamp -> Timestamp "2026-06-02T12:00:00Z"

    let private agg (name: string) (fn: AggFn) (over: string) : Agg =
        { Name = name
          Fn = fn
          Of = over
          Weight = None }

    let private customersTable (rows: (Cell * Cell * Cell) list) : Table =
        tableOf
            [ "id", IntType; "name", StringType; "amt", FloatType ]
            [ rows |> List.map (fun (a, _, _) -> a)
              rows |> List.map (fun (_, b, _) -> b)
              rows |> List.map (fun (_, _, c) -> c) ]

    /// The grouped operands every case may join (DECISIONS.md D16): four that lower with their join (a
    /// grouping on the relation's key with a count over a nullable column, one through a filter and a
    /// rename of the key, and one over the dimension), and four that place the boundary (grouped on more
    /// than the key, not grouped, a step that does not lower, a key the operand derives).
    let operands: Operand list =
        let op (name: string) (table: string) (pipeline: Transform list) =
            { Name = name
              Table = table
              Pipeline = pipeline }

        [ op
              "req_touch"
              "touches"
              [ GroupBy([ "ref" ], [ agg "req_tn" Count "w"; agg "req_tmax" Max "w"; agg "req_tsum" Sum "w" ]) ]
          op
              "req_touch_kept"
              "touches"
              [ Filter(Binary(Gt, Col "w", Lit(Float 0.5)))
                Project [ "ref", "req_order"; "w", "w" ]
                GroupBy([ "req_order" ], [ agg "req_tn" Count "w" ]) ]
          op "req_cust" "customers" [ GroupBy([ "id" ], [ agg "req_cn" Count "name"; agg "req_cmax" Max "amt" ]) ]
          op "req_touch_wide" "touches" [ GroupBy([ "ref"; "w" ], [ agg "req_tn" Count "w" ]) ]
          op "req_touch_raw" "touches" [ Filter(Not(IsNull(Col "w"))) ]
          op "req_touch_mid" "touches" [ GroupBy([ "ref" ], [ agg "req_tmid" Median "w" ]) ]
          op
              "req_touch_derived"
              "touches"
              [ Derive("req_r", Col "ref"); GroupBy([ "req_r" ], [ agg "req_tn" Count "w" ]) ] ]

    /// The step templates a pipeline is drawn from. Each names what it is there to reach.
    let private templates (customers: Table) : Transform list list =
        let page key dir n offset = [ Sort [ key, dir ]; Limit(n, offset) ]

        [
          // filters that lower: total, typed, parameters bound
          [ Filter(Binary(Gt, Col "id", Lit(Int 2))) ]
          [ Filter(IsNull(Col "s")) ]
          [ Filter(Binary(Eq, Col "s", Param "p_s")) ]
          [ Filter(InParam(Col "s", "p_set")) ]
          [ Filter(Binary(Le, Col "d", Now NowGrain.Date)) ]
          [ Filter(Binary(Ge, Col "d", Now NowGrain.Date)) ]
          [ Derive("req_seen", Coalesce [ Col "d"; Now NowGrain.Date ]) ]
          [ Filter(Binary(Eq, Col "s", Lit Null)) ]
          [ Filter(Not(InList(Col "fk", [ Lit(Int 1); Lit(Int 3); Lit Null ]))) ]
          [ Filter(Case([ Binary(Gt, Col "id", Lit(Int 2)), Col "b" ], Lit(Bool false))) ]
          [ Filter(Binary(Or, IsNull(Col "b"), Binary(Eq, Coalesce [ Col "b"; Lit(Bool true) ], Lit(Bool true)))) ]
          [ Filter(Binary(Ge, Col "amt", Lit(Int 0))) ]
          // filters that place the boundary
          [ Filter(Binary(Or, Binary(Contains, Col "s", Lit(Str "1")), IsNull(Col "b"))) ]
          [ Filter(Binary(Eq, ApplyFn(Lower, [ Col "s" ]), Lit(Str "zq-abc"))) ]
          [ Filter(Binary(Gt, Cast(IntType, Col "s"), Lit(Int 1))) ]
          [ Filter(Binary(Gt, Binary(Add, Col "big", Col "big"), Lit(Int 0))) ]
          [ Filter(Binary(Lt, Col "d", Lit(Str "zq-day"))) ]
          [ Filter(Col "id") ]
          [ Filter(IsNull(Lit Null)) ]
          [ Filter(InList(Col "id", [])) ]
          [ Filter(Binary(Eq, Col "nope", Lit(Int 1))) ]
          [ Filter(Binary(Eq, Param "p_never", Col "s")) ]
          // projections
          [ Project [ "id", "id"; "fk", "fk"; "s", "req_channel"; "amt", "amt"; "big", "big" ] ]
          [ Project [ "id", "id"; "s", "s"; "b", "b"; "d", "d"; "amt", "amt"; "fk", "fk" ] ]
          [ Project [] ]
          // A repeated output name: the only sample reaching `repeatedName`, refused by the lowering
          // and, since compute 0.41.0 (its D35), by the reference too, so the parity law reads the two
          // refusals' agreement. Renaming the output would leave the refusal unreached.
          [ Project [ "id", "req_x"; "s", "req_x" ] ]
          // joins
          [ Join(Ref "customers", [ "fk", "id" ], Inner) ]
          [ Join(Ref "customers", [ "fk", "id" ], Left) ]
          [ Join(Ref "customers", [ "fk", "id" ], Semi) ]
          [ Join(Ref "touches", [ "id", "ref" ], Anti) ]
          [ Join(Ref "touches", [ "id", "ref" ], Inner) ]
          [ Join(Ref "customers", [ "fk", "id" ], Outer) ]
          [ Join(Ref "customers", [ "id", "id" ], Inner) ]
          [ Join(Ref "nowhere", [ "fk", "id" ], Inner) ]
          [ Join(Embedded customers, [ "fk", "id" ], Inner) ]
          // joins to a grouped operand that lower, every kind, and the first consumer's attribution shape
          [ Join(Ref "req_touch", [ "id", "ref" ], Left) ]
          [ Join(Ref "req_touch", [ "id", "ref" ], Inner) ]
          [ Join(Ref "req_touch_kept", [ "id", "req_order" ], Semi) ]
          [ Join(Ref "req_touch", [ "id", "ref" ], Anti) ]
          [ Join(Ref "req_touch", [ "id", "ref" ], Left)
            GroupBy([ "s" ], [ agg "req_top" Max "req_tmax"; agg "req_u" CountDistinct "fk" ]) ]
          // a count over a grouped operand's counts, nulls where the left join matched nothing
          [ Join(Ref "req_cust", [ "fk", "id" ], Left)
            GroupBy([ "b" ], [ agg "req_n" Count "req_cn"; agg "req_seen" Count "req_cmax" ]) ]
          // joins whose left side is a grouping that keeps the relation's key, each kind, one after a
          // rename of the key, one to a grouped operand, and one re-aggregated to a coarser grain
          // (DECISIONS.md D19)
          [ GroupBy([ "fk" ], [ agg "req_spent" Sum "amt"; agg "req_n" Count "id" ])
            Join(Ref "customers", [ "fk", "id" ], Left) ]
          [ GroupBy([ "fk"; "s" ], [ agg "req_n" Count "id" ])
            Join(Ref "customers", [ "fk", "id" ], Inner) ]
          [ GroupBy([ "fk" ], [ agg "req_n" Count "id" ])
            Join(Ref "customers", [ "fk", "id" ], Semi) ]
          [ GroupBy([ "fk" ], [ agg "req_n" Count "id" ])
            Join(Ref "customers", [ "fk", "id" ], Anti) ]
          [ Project [ "id", "req_order"; "fk", "req_buyer"; "amt", "amt"; "s", "s" ]
            Join(Ref "customers", [ "req_buyer", "id" ], Left) ]
          [ GroupBy([ "fk" ], [ agg "req_spent" Sum "amt" ])
            Join(Ref "req_cust", [ "fk", "id" ], Left) ]
          [ GroupBy([ "fk" ], [ agg "req_spent" Sum "amt" ])
            Join(Ref "customers", [ "fk", "id" ], Left)
            GroupBy([ "name" ], [ agg "req_total" Sum "req_spent"; agg "req_k" CountDistinct "fk" ]) ]
          // a key the grouping aggregated carries no model column: the join places the boundary
          [ GroupBy([ "s" ], [ agg "fk" Max "fk" ])
            Join(Ref "customers", [ "fk", "id" ], Left) ]
          // joins to a grouped operand that place the boundary
          [ Join(Ref "req_touch_wide", [ "id", "ref" ], Left) ]
          [ Join(Ref "req_touch_raw", [ "id", "ref" ], Left) ]
          [ Join(Ref "req_touch_mid", [ "id", "ref" ], Inner) ]
          [ Join(Ref "req_touch_derived", [ "id", "req_r" ], Left) ]
          // groupings
          [ GroupBy([ "s" ], [ agg "req_n" Count "id"; agg "req_total" Sum "amt" ]) ]
          [ GroupBy([], [ agg "req_n" Count "id"; agg "req_last_day" Max "d" ]) ]
          [ GroupBy(
                [ "b" ],
                [ agg "req_u" CountDistinct "s"
                  agg "req_mean" Mean "amt"
                  agg "req_lo" Min "s" ]
            ) ]
          [ GroupBy([ "fk" ], [ agg "req_points" Sum "big" ]) ]
          // a keyless aggregate over all the rows: an int32 sum the statement itself refuses
          [ GroupBy([], [ agg "req_all_points" Sum "big" ]) ]
          // a keyless aggregate over no rows, where SQL answers one row and the reference none
          [ Filter(Binary(Gt, Col "id", Lit(Int 100)))
            GroupBy([], [ agg "req_n" Count "id"; agg "req_sum" Sum "amt" ]) ]
          [ GroupBy([ "s" ], [ agg "req_mid" Median "amt" ]) ]
          [ GroupBy([ "b" ], [ agg "req_bad" Sum "s" ]) ]
          // An aggregate named as its key: `repeatedName` again, through the grouping (see above).
          [ GroupBy([ "s" ], [ agg "s" Count "id" ]) ]
          [ GroupBy([], []) ]
          // pages, and the sort and limit that do not pair
          page (Slot.Lit "id") Asc (Slot.Lit 3) (Slot.Lit 0)
          page (Slot.Lit "amt") Desc (Slot.Lit 2) (Slot.Lit 1)
          page (Slot.Param "p_col") Asc (Slot.Param "p_lim") (Slot.Lit 0)
          page (Slot.Lit "id") Desc (Slot.Lit -1) (Slot.Lit -2)
          page (Slot.Lit "nope") Asc (Slot.Lit 2) (Slot.Lit 0)
          page (Slot.Param "p_never_col") Asc (Slot.Lit 2) (Slot.Lit 0)
          page (Slot.Param "p_bad") Asc (Slot.Lit 2) (Slot.Lit 0)
          [ Sort [ Slot.Lit "id", Asc ] ]
          [ Limit(Slot.Lit 2, Slot.Lit 0) ]
          // derives that lower: a decided type, a total expression in the declared subset
          [ Derive("req_band", Case([ Binary(Gt, Col "id", Lit(Int 2)), Lit(Str "zq-high") ], Lit(Str "zq-low"))) ]
          [ Derive("req_w", Coalesce [ Cast(FloatType, Col "fk"); Lit(Float 0.5) ]) ]
          [ Derive("req_f", Cast(FloatType, Col "fk")) ]
          [ Derive("s", Coalesce [ Col "s"; Lit(Str "zq-none") ]) ]
          // groupings keyed by a derived column, and a sum of one
          [ Derive("req_k", Coalesce [ Col "s"; Lit(Str "zq-none") ])
            GroupBy([ "req_k" ], [ agg "req_n" Count "id"; agg "req_u" CountDistinct "fk" ]) ]
          [ Derive(
                "req_tier",
                Case(
                    [ Binary(Ge, Col "fk", Lit(Int 3)), Lit(Str "zq-hi")
                      Binary(Ge, Col "fk", Lit(Int 2)), Lit(Str "zq-mid") ],
                    Lit Null
                )
            )
            GroupBy([ "req_tier" ], [ agg "req_total" Sum "amt"; agg "req_ids" CountDistinct "id" ]) ]
          [ Derive("req_hit", Case([ Col "b", Lit(Int 1) ], Lit(Int 0)))
            GroupBy([ "s" ], [ agg "req_hits" Sum "req_hit" ]) ]
          // derives that place the boundary: one the reference can refuse, one whose type the cells decide
          [ Derive("req_next", Binary(Add, Col "wide", Lit(Int 1))) ]
          [ Derive("req_mixed", Case([ Col "b", Lit(Int 1) ], Lit(Str "zq-one"))) ]
          [ Derive("req_w", Coalesce [ Col "fk"; Lit(Float 0.5) ]) ]
          // verbs outside the subset
          [ Pivot
                { Index = [ "b" ]
                  On = "s"
                  Values = "id"
                  Agg = Count } ]
          // a distinct (DECISIONS.md D45): lowered over the orders when their amount is drawn exact, refused
          // over a float amount or the touches' weights; over a flag, whose rows repeat
          [ Distinct ]
          [ Project [ "b", "b" ]; Distinct ]
          // a window whose order no key makes total, which never lowers (DECISIONS.md D39)
          [ Window
                { PartitionBy = [ "s" ]
                  OrderBy = [ "id", Asc ]
                  Fn = RowNumber
                  Of = "id"
                  As = "req_rank" } ]
          [ Unpivot([ "id" ], [ "fk" ]) ]
          [ Union(Ref "orders") ] ]

    /// Draw one case from the generator state.
    let private draw (r0: ConfRng.T) : PlacementCase * ConfRng.T =
        let r = ref r0

        let below (n: int) =
            let v, r' = ConfRng.intBelow n r.Value
            r.Value <- r'
            v

        let pick (xs: 'a list) = List.item (below (List.length xs)) xs

        let amount = pick [ IntType; FloatType; DecimalType ]
        let model = sampleModelOf amount

        let amountCell () =
            let v = below 40

            if v % 7 = 0 then
                Null
            else
                match amount with
                | IntType -> Int(v - 10)
                | FloatType -> Float(float (v - 10) / 4.0)
                | DecimalType
                | Int64Type
                | BoolType
                | StringType
                | DateType
                | TimestampType _ -> Cell.decimal (sprintf "%d.%02d" (v / 10) (v % 100)) |> Option.defaultValue Null

        let maybe (p: int) (c: unit -> Cell) = if below 100 < p then Null else c ()
        let strings = [ "zq-a"; "zq-12"; "zq-Abc"; "zq1"; "" ]

        let orders =
            let n = below 7

            let rows =
                [ for i in 1..n ->
                      [ (if below 9 = 0 then Null else Int i)
                        maybe 15 (fun () -> Int(1 + below 4))
                        amountCell ()
                        maybe 20 (fun () -> Str(pick strings))
                        maybe 25 (fun () -> Bool(below 2 = 0))
                        maybe 15 (fun () -> Date(pick [ "2026-06-01"; "2026-06-02"; "2026-06-03" ]))
                        (if below 3 = 0 then Int 1500000000 else Int(below 100))
                        // A 64-bit integer past the 32-bit range, of both signs, drawn from no state, so
                        // every other cell is drawn as before (DECISIONS.md D46).
                        Int64(int64 (if i % 2 = 0 then -i else i) * 3_000_000_019L) ] ]

            let schema =
                [ "id", IntType
                  "fk", IntType
                  "amt", amount
                  "s", StringType
                  "b", BoolType
                  "d", DateType
                  "big", IntType
                  "wide", Int64Type ]

            tableOf schema (schema |> List.mapi (fun j _ -> rows |> List.map (List.item j)))

        let customers =
            customersTable
                [ for i in 1 .. below 5 ->
                      (if below 8 = 0 then Null else Int i),
                      maybe 20 (fun () -> Str(pick [ "zq-Ann"; "zq-Bo"; "zq-Cy" ])),
                      maybe 20 (fun () -> Float(float (below 50) / 2.0)) ]

        let touches =
            let rows =
                [ for _ in 1 .. below 5 ->
                      maybe 15 (fun () -> Int(1 + below 6)), maybe 15 (fun () -> Float(float (below 9) / 3.0)) ]

            tableOf [ "ref", IntType; "w", FloatType ] [ rows |> List.map fst; rows |> List.map snd ]

        let ledger = tableOf [] []

        let tables =
            Map.ofList
                [ "orders", orders
                  "customers", customers
                  "touches", touches
                  "ledger", ledger ]

        let source =
            match below 100 with
            | v when v < 84 -> Ref "orders"
            | v when v < 90 -> Ref "touches"
            | v when v < 94 -> Ref "ledger"
            | v when v < 97 -> Ref "nowhere"
            | _ -> Embedded orders

        let menu = templates customers
        let steps = [ for _ in 1 .. below 5 -> pick menu ] |> List.concat

        let bindings =
            { Params =
                Map.ofList
                    [ if below 10 > 0 then
                          "p_s", Str "zq-a"
                      if below 10 > 0 then
                          "p_col", Str(pick [ "id"; "amt"; "s" ])
                      if below 10 > 0 then
                          "p_lim", Int(below 4)
                      "p_bad", Int 5 ]
              Lists =
                if below 10 > 0 then
                    Map.ofList [ "p_set", [ Str "zq-a"; Str "zq-12" ] ]
                else
                    Map.empty
              Clock = if below 3 > 0 then Some clock else None }

        { Model = model
          Source = source
          Pipeline = steps
          Operands = operands
          Bindings = bindings
          Tables = tables },
        r.Value

    /// `count` cases from `seed`, reproducibly.
    let sample (seed: int) (count: int) : PlacementCase list =
        let r = ref (ConfRng.ofSeed seed)

        [ for _ in 1..count do
              let c, r' = draw r.Value
              r.Value <- r'
              c ]

    // ---- the two placements ----

    /// The reference: the whole pipeline as written, over the source's rows, a join to a grouped operand
    /// reading the operand's pipeline as written over its table.
    let reference (c: PlacementCase) : Result<Table, EvalError> =
        let tables (name: string) =
            match Map.tryFind name c.Tables with
            | Some t -> Ok t
            | None -> Error(UnresolvedSource name)

        let substituted (steps: Transform list) =
            let listed = Transform.substituteListParams c.Bindings.Lists steps

            match c.Bindings.Clock with
            | Some clk -> Transform.substituteNow clk listed
            | None -> listed

        let resolve =
            Operand.resolver
                c.Bindings.Params
                (c.Operands
                 |> List.map (fun o ->
                     { o with
                         Pipeline = substituted o.Pipeline }))
                tables

        let input =
            match c.Source with
            | Embedded t -> Ok t
            | Ref name -> tables name

        input
        |> Result.bind (DataFrame.evalPipelineWithInEnvAsWritten resolve c.Bindings.Params (substituted c.Pipeline))

    /// What a placement answered: the table or the refusal it reported, or why it could not finish.
    type Placed =
        /// The statement ran and the suffix finished: the answer, or the reference's own refusal.
        | Answered of Result<Table, EvalError>
        /// The statement's result could not be read back as its schema.
        | Unreadable of ColumnError

    /// The split placement: the statement through `execute`, then the suffix locally.
    let placed (execute: Executor) (c: PlacementCase) (lowered: Lowered) : Placed =
        let resolve (name: string) =
            match Map.tryFind name c.Tables with
            | Some t -> Ok t
            | None -> Error(UnresolvedSource name)

        match execute lowered.Statement (physicalTables c.Model c.Tables) with
        | Error e -> Answered(Error e)
        | Ok rows ->
            match Statement.toTable lowered.Statement rows with
            | Error e -> Unreadable e
            | Ok result -> Answered(FoldSplit.finish lowered resolve c.Bindings result)

    // ---- a read over more rows than its cap (DECISIONS.md D36) ----

    /// What a read over a table larger than its admitted cap came to, against the reference over the
    /// whole table.
    [<RequireQualifiedAccess>]
    type CutVerdict =
        /// Nothing was cut, and the answer is the reference's (as a bag), or both refused. Where the split's
        /// boundary is a closing limit no sort ordered, which may keep any `n` rows (D36), the answer is as
        /// many rows as the reference answers, each one the whole read keeps before that limit.
        | Agreed
        /// The rows were cut and the answer read from the first `MaxRows`: as many rows as the reference
        /// answers, up to `MaxRows`, each one a row the whole read keeps before its closing limit. Where the
        /// reference refuses a row as it runs the steps left after the split, the rows it does not refuse
        /// stand for the whole read (D36.3): a trim never meets a refusal among the cut rows.
        | Trimmed
        /// The rows were cut, and a step after the split that reads across rows was refused by name.
        | Refused of RowCapReached
        /// Anything else: an answer over a cut set of rows, or a refusal where nothing was cut.
        | Broken of string

    let private bagOf (t: Table) =
        [ for i in 0 .. Table.rowCount t - 1 -> t.Columns |> List.map (Column.cell i) ]
        |> List.countBy (sprintf "%A")
        |> Map.ofList

    /// A tally of what a sample reached, by name.
    type private Tally = System.Collections.Generic.Dictionary<string, int>

    /// One more `k` in the tally.
    let private bump (tally: Tally) (k: string) =
        tally[k] <-
            (match tally.TryGetValue k with
             | true, n -> n + 1
             | _ -> 1)

    /// How often each of `keys` was reached.
    let private tallied (tally: Tally) (keys: string list) : (string * int) list =
        keys
        |> List.map (fun k ->
            k,
            (match tally.TryGetValue k with
             | true, n -> n
             | _ -> 0))

    /// Every row of `answered`, as many times as it appears there, is a row of `kept`: a sub-bag.
    let private within (answered: Table) (kept: Table) =
        let kept = bagOf kept

        bagOf answered
        |> Map.forall (fun row n -> Map.tryFind row kept |> Option.exists (fun m -> n <= m))

    /// The rows the whole read (`c`) keeps before its closing limit, the first limit left after the
    /// split: the reference over the planned pipeline with that limit taken out, or `whole` when no limit
    /// is left.
    let private keptBeforeClosingLimit (c: PlacementCase) (lowered: Lowered) (whole: Result<Table, EvalError>) =
        let closing =
            lowered.Suffix
            |> List.tryFindIndex (fun t ->
                match t with
                | Limit _ -> true
                | _ -> false)

        match closing with
        | None -> whole
        | Some i ->
            let at = lowered.Split.Lowered + i

            reference
                { c with
                    Pipeline =
                        lowered.Split.Plan.Planned
                        |> List.indexed
                        |> List.filter (fun (j, _) -> j <> at)
                        |> List.map snd }

    /// How many rows the closing limit left after the split asks for; `None` when no literal limit is left.
    let private closingCount (lowered: Lowered) =
        lowered.Suffix
        |> List.tryPick (fun t ->
            match t with
            | Limit(Slot.Lit n, _) -> Some(max 0 n)
            | _ -> None)

    /// `keptBeforeClosingLimit` without the rows the reference refuses as it runs the steps left after the
    /// split (DECISIONS.md D36.3): those steps, the closing limit taken out, over the statement's rows that
    /// each answer on their own. `None` when a step left reads across rows or the statement carries an int sum
    /// (D47.5), where no trim is sound, or when the reference refuses the steps the statement carries.
    let private keptUnrefused (c: PlacementCase) (lowered: Lowered) : Table option =
        match FoldSplit.acrossRows lowered with
        | Some _ -> None
        | None ->
            let steps = lowered.Suffix |> List.filter (fun t -> not t.IsLimit)

            let left (t: Table) =
                reference
                    { c with
                        Source = Embedded t
                        Pipeline = steps }

            let rowsOf (t: Table) (at: int list) =
                let columns =
                    List.map2
                        (fun (f: Field) column ->
                            Column.ofCells f.Name f.Type (at |> List.map (fun i -> Column.cell i column)))
                        t.Schema
                        t.Columns

                if columns |> List.forall Result.isOk then
                    Some
                        { t with
                            Columns = columns |> List.choose Result.toOption }
                else
                    None

            match
                reference
                    { c with
                        Pipeline = lowered.Split.Plan.Planned |> List.take lowered.Split.Lowered }
            with
            | Error _ -> None
            | Ok all ->
                [ 0 .. Table.rowCount all - 1 ]
                |> List.filter (fun i -> rowsOf all [ i ] |> Option.exists (left >> Result.isOk))
                |> rowsOf all
                |> Option.bind (left >> Result.toOption)

    /// Are two refusals the same: equal, or both an int sum past 32 bits (DECISIONS.md D47). Each names the
    /// first such sum its evaluator meets, and which group an engine meets first turns on the order its rows
    /// arrive in, which a relation does not have.
    let sameRefusal (x: EvalError) (y: EvalError) : bool =
        let wide (e: EvalError) =
            match e with
            | OverflowError why -> why.StartsWith "sum overflowed int32: "
            | _ -> false

        x = y || (wide x && wide y)

    /// Whether a statement's rows arrive in a lowered page's order: its form is an ordering with keys, under
    /// nothing but the row ceiling's unordered cap and steps that keep each row where it is.
    let rec private paged (form: Relation) : bool =
        match form with
        | Relation.Ordered(_, _ :: _, _, _) -> true
        | Relation.Ordered(input, [], _, _)
        | Relation.Where(input, _)
        | Relation.Select(input, _)
        | Relation.Derive(input, _) -> paged input
        | _ -> false

    /// The law over one read (`c`, its tables whole), its lowering, how many rows its statement returned,
    /// and what `FoldSplit.answer` made of them: the read agrees with the reference over the whole table,
    /// is trimmed to the cap with every row one the whole read keeps, or is refused by name, and is
    /// refused only when its rows were cut.
    let cutVerdict (c: PlacementCase) (lowered: Lowered) (returned: int) (answered: Result<Answer, Unanswered>) =
        let whole = reference c

        let cut = lowered.Statement.RowCap |> Option.exists (fun cap -> returned > cap)

        let shown (r: Result<Table, EvalError>) =
            match r with
            | Ok t -> sprintf "%d row(s)" (Table.rowCount t)
            | Error e -> sprintf "refused %A" e

        match answered, whole with
        | Error(Unanswered.RowCapReached r), _ ->
            if cut && Some r.MaxRows = lowered.Statement.RowCap then
                CutVerdict.Refused r
            else
                CutVerdict.Broken(sprintf "refused with no cut: %s" (RowCapReached.describe r))
        | Error(Unanswered.Unreadable e), _ -> CutVerdict.Broken(sprintf "the rows could not be read: %A" e)
        | Error(Unanswered.Evaluation e), Error w when sameRefusal e w || cut -> CutVerdict.Agreed
        | Error(Unanswered.Evaluation e), _ ->
            CutVerdict.Broken(sprintf "the suffix refused %A; the reference answered %s" e (shown whole))
        | Ok a, Ok w when a.TrimmedAt.IsNone ->
            let sameSchema = a.Table.Schema = w.Schema

            // A closing limit no sort orders keeps whichever rows the engine returned first, so it may keep
            // any `n` of them (D36): the answer need only be as many rows as the reference's, each one the
            // whole read keeps before that limit. No sort orders it when none stands before it in the suffix
            // and the statement's rows come from no lowered page: the split's own boundary at an unordered
            // limit, or a limit after local steps over an int sum (D47). After a lowered page the rows
            // arrive in the page's order and the limit keeps its first rows, so other rows are wrong.
            let unorderedKeeps () =
                let unordered =
                    match lowered.Suffix |> List.tryFindIndex (fun t -> t.IsLimit) with
                    | Some i ->
                        not (lowered.Suffix |> List.take i |> List.exists (fun t -> t.IsSort))
                        && not (paged lowered.Statement.Form)
                    | None -> false

                unordered
                && sameSchema
                && Table.rowCount a.Table = Table.rowCount w
                && keptBeforeClosingLimit c lowered whole |> Result.exists (within a.Table)

            if (sameSchema && bagOf a.Table = bagOf w) || unorderedKeeps () then
                CutVerdict.Agreed
            else
                CutVerdict.Broken(
                    sprintf
                        "answered %d row(s) with nothing cut; the reference answered %d"
                        (Table.rowCount a.Table)
                        (Table.rowCount w)
                )
        | Ok a, Error w when a.TrimmedAt.IsNone ->
            CutVerdict.Broken(
                sprintf "answered %d row(s) with nothing cut; the reference refused %A" (Table.rowCount a.Table) w
            )
        | Ok a, _ ->
            let cap = a.TrimmedAt.Value
            let unlimited = keptBeforeClosingLimit c lowered whole

            // A row the reference refuses may lie among the cut rows, which the read never met (D36.3): the
            // answer is then held to the rows the reference does not refuse.
            let kept, schema, count =
                match unlimited, whole with
                | Ok u, Ok w -> Some u, w.Schema, min (Table.rowCount w) cap
                | _ ->
                    let kept = if cut then keptUnrefused c lowered else None

                    kept,
                    (match kept with
                     | Some k -> k.Schema
                     | None -> []),
                    min (closingCount lowered |> Option.defaultValue cap) cap

            match kept with
            | Some k when a.Table.Schema = schema && Table.rowCount a.Table = count && within a.Table k ->
                CutVerdict.Trimmed
            | _ ->
                CutVerdict.Broken(
                    sprintf
                        "trimmed at %d to %d row(s); the reference answered %s, and %s before its closing limit"
                        cap
                        (Table.rowCount a.Table)
                        (shown whole)
                        (shown unlimited)
                )

    // ---- the statement carries no request text ----

    let private minted = Regex(@"^c[0-9]+$")

    /// Why a statement is not built from the model and parameters alone, or `None`: every physical
    /// identifier is the model's, every other identifier a minted alias, the parameters referenced
    /// exactly once each and in order, and neither a pipeline name that is not a model identifier
    /// nor a string value, nor the digits of a 64-bit integer past the 32-bit range (DECISIONS.md D46),
    /// appears in the text.
    let requestTextIn (dialect: Dialect) (model: ModelNode) (s: Statement) : string option =
        let physicals =
            Model.tables model
            |> List.collect (fun (node, spec) ->
                spec.Physical :: (Model.columns node |> List.map (fun (_, c) -> c.Physical)))
            |> Set.ofList

        let rec outputNames (r: Relation) : string list =
            let own = Relation.outputs r |> List.map _.Name

            match r with
            | Relation.Scan _ -> own
            | Relation.Where(input, _)
            | Relation.Select(input, _)
            | Relation.Derive(input, _)
            | Relation.Aggregate(input, _, _, _)
            | Relation.Ordered(input, _, _, _) -> own @ outputNames input
            | Relation.Window(input, _, _, _, _, _) -> own @ outputNames input
            | Relation.Join(left, right, _, _, _) -> own @ outputNames left @ outputNames right

        let foreignPhysical =
            Relation.physicalIdentifiers s.Form
            |> List.tryFind (fun p -> not (Set.contains p physicals))

        let foreignAlias =
            Relation.aliases s.Form |> List.tryFind (fun a -> not (minted.IsMatch a))

        let ordinals = Relation.parameters s.Form
        let expected = List.init (List.length s.Parameters) id

        let quotedNames =
            outputNames s.Form
            |> List.distinct
            |> List.filter (fun n -> not (Set.contains n physicals) && not (minted.IsMatch n))
            |> List.tryFind (fun n -> s.Text.Contains(dialect.QuoteIdentifier n))

        let values =
            s.Parameters
            |> List.tryPick (fun p ->
                match p.Value with
                | Str v when v <> "" && s.Text.Contains v -> Some v
                | Int64 v when
                    (v > int64 System.Int32.MaxValue || v < int64 System.Int32.MinValue)
                    && s.Text.Contains(string v)
                    ->
                    Some(string v)
                | _ -> None)

        match foreignPhysical, foreignAlias, quotedNames, values with
        | Some p, _, _, _ -> Some(sprintf "the identifier '%s' is not a physical identifier of the model" p)
        | _, Some a, _, _ -> Some(sprintf "the alias '%s' was not minted by the provider" a)
        | _, _, Some n, _ -> Some(sprintf "the pipeline name '%s' appears in the text as an identifier" n)
        | _, _, _, Some v -> Some(sprintf "the value '%s' appears in the text" v)
        | None, None, None, None ->
            if ordinals <> expected then
                Some(sprintf "the parameters are referenced as %A, not once each in order %A" ordinals expected)
            else
                None

    // ---- the laws ----

    let private family = "PlacementLaws"

    let rec private verbsOf (r: Relation) : string list =
        match r with
        | Relation.Scan _ -> []
        | Relation.Where(input, _) -> "filter" :: verbsOf input
        | Relation.Select(input, _) -> "project" :: verbsOf input
        | Relation.Derive(input, _) -> "derive" :: verbsOf input
        | Relation.Join(left, right, kind, _, _) -> sprintf "join %A" kind :: (verbsOf left @ verbsOf right)
        | Relation.Aggregate(input, keys, _, _) ->
            (if List.isEmpty keys then "keyless groupBy" else "groupBy") :: verbsOf input
        | Relation.Ordered(input, _, _, _) -> "sort-limit page" :: verbsOf input
        | Relation.Window(input, _, _, _, _, _) -> "window" :: verbsOf input

    /// Every window the statement computes: its function, its input, and the aliases it partitions
    /// and orders by.
    let rec private windowsIn (r: Relation) : (WindowFn * Relation * string list) list =
        match r with
        | Relation.Scan _ -> []
        | Relation.Window(input, fn, _, partition, order, _) ->
            (fn, input, partition @ (order |> List.map fst)) :: windowsIn input
        | Relation.Where(input, _)
        | Relation.Select(input, _)
        | Relation.Derive(input, _)
        | Relation.Aggregate(input, _, _, _)
        | Relation.Ordered(input, _, _, _) -> windowsIn input
        | Relation.Join(left, right, _, _, _) -> windowsIn left @ windowsIn right

    /// Why a statement computes a window whose answer depends on how ties fall over rows that tie
    /// (DECISIONS.md D39), or `None`: each such window's input is run through `execute`, and no two of
    /// its rows may share their partition and order values. Read from the rows, not from the lowering's
    /// own proof, so a lowering that took an order for total when it is not is caught where the rows
    /// show it.
    let tiedWindow (dialect: Dialect) (execute: Executor) (s: Statement) (tables: Map<string, Table>) : string option =
        windowsIn s.Form
        |> List.tryPick (fun (fn, input, keys) ->
            if not (Lowering.tieSensitive fn) then
                None
            else
                let outputs = Relation.outputs input

                let sub =
                    { s with
                        Form = input
                        Text = Render.text dialect (s.Parameters |> List.map _.Type) input
                        Columns = outputs
                        RowCap = None }

                match execute sub tables with
                | Error e -> Some(sprintf "the input of the %s window could not be run: %A" (Refusal.windowName fn) e)
                | Ok rows ->
                    let at =
                        keys |> List.map (fun k -> outputs |> List.findIndex (fun o -> o.Alias = k))

                    rows
                    |> List.countBy (fun row -> at |> List.map (fun i -> Cell.token (List.item i row)))
                    |> List.tryFind (fun (_, n) -> n > 1)
                    |> Option.map (fun (key, n) ->
                        sprintf
                            "the %s window was lowered over %d rows that tie on its partition and order (%A)"
                            (Refusal.windowName fn)
                            n
                            key))

    /// The aliases of a relation's columns whose values a lowered derive computed, followed through
    /// selects, joins and grouping keys.
    let rec private computed (r: Relation) : Set<string> =
        match r with
        | Relation.Scan _ -> Set.empty
        | Relation.Where(input, _)
        | Relation.Ordered(input, _, _, _) -> computed input
        | Relation.Window(input, _, _, _, _, _) -> computed input
        | Relation.Select(input, columns) ->
            let c = computed input

            columns
            |> List.filter (fun (a, _) -> Set.contains a c)
            |> List.map (fun (_, o) -> o.Alias)
            |> Set.ofList
        | Relation.Derive(input, columns) ->
            let c = computed input

            columns
            |> List.filter (fun (s, _) ->
                match s with
                | Scalar.Column a -> Set.contains a c
                | _ -> true)
            |> List.map (fun (_, o) -> o.Alias)
            |> Set.ofList
        | Relation.Join(left, right, _, _, columns) ->
            let c = Set.union (computed left) (computed right)

            columns
            |> List.filter (fun (p, _) ->
                match p with
                | Pick.Left a
                | Pick.Right a -> Set.contains a c)
            |> List.map (fun (_, o) -> o.Alias)
            |> Set.ofList
        | Relation.Aggregate(input, keys, _, _) ->
            let c = computed input

            keys
            |> List.filter (fun (a, _) -> Set.contains a c)
            |> List.map (fun (_, o) -> o.Alias)
            |> Set.ofList

    /// Does the statement group by a key a lowered derive computed?
    let rec private groupsByDerivedKey (r: Relation) : bool =
        match r with
        | Relation.Scan _ -> false
        | Relation.Aggregate(input, keys, _, _) ->
            let c = computed input
            keys |> List.exists (fun (a, _) -> Set.contains a c) || groupsByDerivedKey input
        | Relation.Where(input, _)
        | Relation.Select(input, _)
        | Relation.Derive(input, _)
        | Relation.Ordered(input, _, _, _) -> groupsByDerivedKey input
        | Relation.Window(input, _, _, _, _, _) -> groupsByDerivedKey input
        | Relation.Join(left, right, _, _, _) -> groupsByDerivedKey left || groupsByDerivedKey right

    /// Is the relation a grouping, under any filter or projection of it: the form a grouped operand
    /// lowers to (DECISIONS.md D16)?
    let rec private grouped (r: Relation) : bool =
        match r with
        | Relation.Aggregate _ -> true
        | Relation.Where(input, _)
        | Relation.Select(input, _) -> grouped input
        | Relation.Scan _
        | Relation.Derive _
        | Relation.Join _
        | Relation.Ordered _ -> false
        | Relation.Window _ -> false

    /// The kind of every join in the statement whose right side is a grouping: a grouped operand that
    /// lowered with its join.
    let rec private groupedJoins (r: Relation) : JoinKind list =
        match r with
        | Relation.Scan _ -> []
        | Relation.Join(left, right, kind, _, _) ->
            (if grouped right then [ kind ] else [])
            @ groupedJoins left
            @ groupedJoins right
        | Relation.Where(input, _)
        | Relation.Select(input, _)
        | Relation.Derive(input, _)
        | Relation.Aggregate(input, _, _, _)
        | Relation.Ordered(input, _, _, _) -> groupedJoins input
        | Relation.Window(input, _, _, _, _, _) -> groupedJoins input

    /// Is the relation a grouping under any filter, projection or derive of it: the left side of a join
    /// placed after a grouping (DECISIONS.md D19)?
    let rec private groupedLeft (r: Relation) : bool =
        match r with
        | Relation.Aggregate _ -> true
        | Relation.Where(input, _)
        | Relation.Select(input, _)
        | Relation.Derive(input, _) -> groupedLeft input
        | Relation.Scan _
        | Relation.Join _
        | Relation.Ordered _ -> false
        | Relation.Window _ -> false

    /// The kind of every join in the statement whose LEFT side is a grouping.
    let rec private groupedLeftJoins (r: Relation) : JoinKind list =
        match r with
        | Relation.Scan _ -> []
        | Relation.Join(left, right, kind, _, _) ->
            (if groupedLeft left then [ kind ] else [])
            @ groupedLeftJoins left
            @ groupedLeftJoins right
        | Relation.Where(input, _)
        | Relation.Select(input, _)
        | Relation.Derive(input, _)
        | Relation.Aggregate(input, _, _, _)
        | Relation.Ordered(input, _, _, _) -> groupedLeftJoins input
        | Relation.Window(input, _, _, _, _, _) -> groupedLeftJoins input

    /// Does a join among the lowered steps read a left key a projection renamed before it?
    let private joinsOnRenamedKey (lowered: Transform list) : bool =
        lowered
        |> List.fold
            (fun (renamed: Set<string>, found) t ->
                match t with
                | Project pairs ->
                    (pairs
                     |> List.filter (fun (src, out) -> src <> out || Set.contains src renamed)
                     |> List.map snd
                     |> Set.ofList),
                    found
                | Join(_, on, _) -> renamed, found || on |> List.exists (fun (l, _) -> Set.contains l renamed)
                | _ -> renamed, found)
            (Set.empty, false)
        |> snd

    /// Does a left join feed the relation?
    let rec private leftJoined (r: Relation) : bool =
        match r with
        | Relation.Scan _ -> false
        | Relation.Join(left, right, kind, _, _) -> kind = Left || leftJoined left || leftJoined right
        | Relation.Where(input, _)
        | Relation.Select(input, _)
        | Relation.Derive(input, _)
        | Relation.Aggregate(input, _, _, _)
        | Relation.Ordered(input, _, _, _) -> leftJoined input
        | Relation.Window(input, _, _, _, _, _) -> leftJoined input

    /// Where the statement counts: every grouping carrying a `Count`, one fed by a left join, and one
    /// inside a grouped operand.
    let rec private countsIn (r: Relation) : string list =
        match r with
        | Relation.Scan _ -> []
        | Relation.Aggregate(input, _, aggregates, _) ->
            (if aggregates |> List.exists (fun (fn, _, _) -> fn = Count) then
                 "count lowered"
                 :: (if leftJoined input then
                         [ "count after a left join" ]
                     else
                         [])
             else
                 [])
            @ countsIn input
        | Relation.Join(left, right, _, _, _) ->
            let inside = countsIn right

            (if List.contains "count lowered" inside then
                 [ "count inside a grouped operand" ]
             else
                 [])
            @ inside
            @ countsIn left
        | Relation.Where(input, _)
        | Relation.Select(input, _)
        | Relation.Derive(input, _)
        | Relation.Ordered(input, _, _, _) -> countsIn input
        | Relation.Window(input, _, _, _, _, _) -> countsIn input

    /// The laws, over `iterations` cases drawn from `seed`, with `dialect` lowering and `execute`
    /// running its statements.
    let laws (dialect: Dialect) (execute: Executor) (seed: int) (iterations: int) : LawResult list =
        let refusals = Tally()
        let verbs = Tally()
        let sides = Tally()
        let errors = Tally()

        let note (slot: string option ref) (text: string) =
            if slot.Value.IsNone then
                slot.Value <- Some text

        let parityR: string option ref = ref None
        let derivedKeyR: string option ref = ref None
        let derivedKeys = Tally()
        let operandR: string option ref = ref None
        let operandJoins = Tally()
        let leftGroupedR: string option ref = ref None
        let leftGroupedJoins = Tally()
        let countR: string option ref = ref None
        let countSites = Tally()
        let requestR: string option ref = ref None
        let coherentR: string option ref = ref None
        let purityR: string option ref = ref None
        let totalityR: string option ref = ref None
        let distinctR: string option ref = ref None
        let distincts = Tally()

        sample seed iterations
        |> List.iteri (fun i c ->
            let at = sprintf "seed=%d iter=%d" seed i

            let attempt (f: unit -> 'a) : Result<'a, string> =
                try
                    Ok(f ())
                with ex ->
                    Error ex.Message

            match
                attempt (fun () ->
                    FoldSplit.lowerUnchecked c.Model dialect c.Operands c.Source c.Pipeline c.Bindings None)
            with
            | Error m -> note totalityR (sprintf "%s: the provider threw: %s" at m)
            | Ok(Error whole) ->
                bump refusals (Refusal.tag whole)

                let consistent =
                    match whole, c.Source with
                    | Refusal.EmbeddedSource, Embedded _ -> true
                    | Refusal.UnknownSource(name, _), Ref r -> name = r && Option.isNone (Model.tryTable r c.Model)
                    | Refusal.EmptyRow 0, Ref r ->
                        Model.tryTable r c.Model
                        |> Option.exists (fun (n, _) -> List.isEmpty (Model.columns n))
                    | _ -> false

                if not consistent then
                    note coherentR (sprintf "%s: a whole refusal %A does not describe the source %A" at whole c.Source)
            | Ok(Ok lowered) ->
                let split = lowered.Split
                let planned = split.Plan.Planned

                match split.Boundary with
                | Some r -> bump refusals (Refusal.tag r)
                | None -> ()

                verbsOf lowered.Statement.Form |> List.iter (bump verbs)

                // The keyless aggregate the statement carries over no rows is where SQL answers a row
                // the reference does not; the sample must reach it for the `NonEmpty` pin to be tested.
                planned
                |> List.take split.Lowered
                |> List.indexed
                |> List.iter (fun (k, step) ->
                    match step with
                    | GroupBy([], _) ->
                        match
                            reference
                                { c with
                                    Pipeline = List.take k planned },
                            reference c
                        with
                        | Ok t, Ok _ when Table.rowCount t = 0 -> bump sides "keyless aggregate over no rows"
                        | _ -> ()
                    | _ -> ())

                if split.Plan.Planned <> split.Plan.Written then
                    bump sides "planner rewrote"

                bump
                    sides
                    (match split.Lowered, lowered.Suffix with
                     | 0, [] -> "nothing to lower"
                     | 0, _ -> "nothing lowered"
                     | _, [] -> "all lowered"
                     | _ -> "split")

                let reportCoherent =
                    split.Lowered + List.length lowered.Suffix = List.length planned
                    && lowered.Suffix = List.skip split.Lowered planned
                    && (match split.Boundary with
                        | Some r -> Refusal.step r = split.Lowered + 1 && not (List.isEmpty lowered.Suffix)
                        | None -> List.isEmpty lowered.Suffix)

                if not reportCoherent then
                    note coherentR (sprintf "%s: the report does not account for the planned pipeline (%A)" at split)

                match requestTextIn dialect c.Model lowered.Statement with
                | Some why -> note requestR (sprintf "%s: %s; text: %s" at why lowered.Statement.Text)
                | None -> ()

                // A distinct (DECISIONS.md D45) lowers only where every column it compares is one the engine
                // compares as the reference does, and is refused only naming such a column.
                let unequal (k: int) : (string * ColumnType) option option =
                    match
                        reference
                            { c with
                                Pipeline = List.take k planned }
                    with
                    | Ok t ->
                        t.Schema
                        |> List.tryFind (fun f ->
                            f.Type = FloatType || Option.isSome (dialect.Refuses(Construct.Distinct f.Type)))
                        |> Option.map (fun f -> f.Name, f.Type)
                        |> Some
                    | Error _ -> None

                // The pipeline through the distinct alone, lowered whole, against the reference over the same
                // steps: what a later step does cannot hide a row the distinct kept or lost.
                let throughDistinct (k: int) =
                    let prefix = List.take (k + 1) planned

                    match FoldSplit.lowerUnchecked c.Model dialect c.Operands c.Source prefix c.Bindings None with
                    | Ok l when List.isEmpty l.Suffix ->
                        let upTo = { c with Pipeline = prefix }

                        match placed execute upTo l, reference upTo with
                        | Answered(Ok a), Ok b when ColumnCodec.encode (Embedded a) <> ColumnCodec.encode (Embedded b) ->
                            note
                                distinctR
                                (sprintf
                                    "%s: the distinct at step %d answered %A; the reference's, %A (pipeline=%A)"
                                    at
                                    (k + 1)
                                    a
                                    b
                                    prefix)
                        | Answered(Ok a), Ok _ when Table.rowCount a > 0 -> bump distincts "distinct over rows"
                        | _ -> ()
                    | _ -> ()

                planned
                |> List.take split.Lowered
                |> List.indexed
                |> List.iter (fun (k, step) ->
                    match step with
                    | Distinct ->
                        bump distincts "distinct lowered"

                        match unequal k with
                        | Some(Some(name, ty)) ->
                            note distinctR (sprintf "%s: a distinct over column '%s' (%A) was lowered" at name ty)
                        | _ -> ()

                        throughDistinct k
                    | _ -> ())

                match split.Boundary with
                | Some(Refusal.DistinctNotLowered(step, column, _)) ->
                    bump distincts "distinct refused"

                    match unequal (step - 1) with
                    | Some(Some(name, _)) when name = column -> ()
                    | Some other ->
                        note
                            distinctR
                            (sprintf
                                "%s: a distinct was refused naming '%s'; the first column refused is %A"
                                at
                                column
                                other)
                    | None -> ()
                | _ -> ()

                if
                    FoldSplit.lowerUnchecked c.Model dialect c.Operands c.Source c.Pipeline c.Bindings None
                    <> Ok lowered
                then
                    note purityR (sprintf "%s: lowering twice answered two statements" at)

                match attempt (fun () -> placed execute c lowered), attempt (fun () -> reference c) with
                | Error m, _
                | _, Error m -> note totalityR (sprintf "%s: a placement threw: %s" at m)
                | Ok(Unreadable e), _ ->
                    note parityR (sprintf "%s: the statement's result could not be read back: %A" at e)
                | Ok(Answered split'), Ok whole ->
                    (match whole with
                     | Error _ -> bump errors "reference refused"
                     | Ok _ -> ())

                    (match execute lowered.Statement (physicalTables c.Model c.Tables) with
                     | Error _ -> bump errors "statement refused"
                     | Ok _ -> ())

                    let agree =
                        match split', whole with
                        | Ok a, Ok b -> ColumnCodec.encode (Embedded a) = ColumnCodec.encode (Embedded b)
                        | Error a, Error b -> a = b
                        | _ -> false

                    if groupsByDerivedKey lowered.Statement.Form then
                        bump derivedKeys "groupBy over a derived key"

                        if not agree then
                            note
                                derivedKeyR
                                (sprintf
                                    "%s: the statement grouping by a derived key answered %A; the reference, grouping by the expression, %A (pipeline=%A)"
                                    at
                                    split'
                                    whole
                                    c.Pipeline)

                    match groupedJoins lowered.Statement.Form with
                    | [] -> ()
                    | kinds ->
                        kinds
                        |> List.iter (fun k -> bump operandJoins (sprintf "grouped operand join %A" k))

                        if not agree then
                            note
                                operandR
                                (sprintf
                                    "%s: the statement joining a grouped operand answered %A; the reference, joining the operand's pipeline, %A (pipeline=%A)"
                                    at
                                    split'
                                    whole
                                    c.Pipeline)

                    let leftKinds =
                        groupedLeftJoins lowered.Statement.Form
                        |> List.map (sprintf "join %A after a grouping")

                    let renamed =
                        if joinsOnRenamedKey (List.take split.Lowered planned) then
                            [ "join on a renamed key" ]
                        else
                            []

                    match leftKinds @ renamed with
                    | [] -> ()
                    | sites ->
                        sites |> List.distinct |> List.iter (bump leftGroupedJoins)

                        if not agree then
                            note
                                leftGroupedR
                                (sprintf
                                    "%s: the statement joining after a grouping or a rename answered %A; the reference, %A (pipeline=%A)"
                                    at
                                    split'
                                    whole
                                    c.Pipeline)

                    match countsIn lowered.Statement.Form with
                    | [] -> ()
                    | sites ->
                        sites |> List.distinct |> List.iter (bump countSites)

                        if not agree then
                            note
                                countR
                                (sprintf
                                    "%s: the statement's count answered %A; the reference's, %A (pipeline=%A)"
                                    at
                                    split'
                                    whole
                                    c.Pipeline)

                    if not agree then
                        note
                            parityR
                            (sprintf
                                "%s: split %A, reference %A (pipeline=%A planned=%A lowered=%d boundary=%A)"
                                at
                                split'
                                whole
                                c.Pipeline
                                planned
                                split.Lowered
                                split.Boundary))


        // A dialect that refuses nothing the sample draws cannot be asked to reach its own refusal.
        let drawn =
            [ Construct.Operator Contains
              Construct.Operator Gt
              Construct.Operator Eq
              Construct.Aggregate CountDistinct
              Construct.Aggregate Sum
              Construct.Join Semi
              Construct.Parameter StringType ]

        let refusalTags =
            if drawn |> List.exists (fun c -> Option.isSome (dialect.Refuses c)) then
                Refusal.allTags
            else
                Refusal.allTags |> List.filter (fun t -> t <> "dialectRefuses")

        [ LawResult.subject
              family
              "the lowered prefix followed by the local suffix equals the reference as written, errors included"
              iterations
              parityR.Value
          LawResult.subject
              family
              "a grouping keyed by a column a lowered derive computed equals the reference grouping by that expression"
              iterations
              derivedKeyR.Value
          LawResult.subject
              family
              "a join to a grouped operand on the relation's keys equals the reference's join to the operand's pipeline"
              iterations
              operandR.Value
          LawResult.subject
              family
              "a join whose left side is a grouping on the relation's key, or whose key a projection renamed, equals the reference's join"
              iterations
              leftGroupedR.Value
          LawResult.subject
              family
              "a lowered Count equals the reference's: nulls uncounted, an all-null group 0, a null key one group"
              iterations
              countR.Value
          LawResult.subject
              family
              "a distinct lowers only over columns the engine compares as the reference does, and then equals the reference"
              iterations
              distinctR.Value
          LawResult.subject
              family
              "every statement is built from the model and its parameters alone: no request text"
              iterations
              requestR.Value
          LawResult.subject
              family
              "the split report accounts for every planned step, and names the step the boundary falls at"
              iterations
              coherentR.Value
          LawResult.subject
              family
              "the provider is pure: lowering twice answers the same statement"
              iterations
              purityR.Value
          LawResult.subject
              family
              "the provider, the executor and the reference are total (never throw)"
              iterations
              totalityR.Value
          SampleAdequacy.reached family "refusal" seed (tallied refusals refusalTags)
          SampleAdequacy.reached
              family
              "lowered verb"
              seed
              (tallied
                  verbs
                  [ "filter"
                    "project"
                    "join Inner"
                    "join Left"
                    "join Semi"
                    "join Anti"
                    "groupBy"
                    "keyless groupBy"
                    "sort-limit page"
                    "derive" ])
          SampleAdequacy.reached
              family
              "derived grouping key"
              seed
              (tallied derivedKeys [ "groupBy over a derived key" ])
          SampleAdequacy.reached
              family
              "grouped operand join"
              seed
              (tallied
                  operandJoins
                  [ "grouped operand join Inner"
                    "grouped operand join Left"
                    "grouped operand join Semi"
                    "grouped operand join Anti" ])
          SampleAdequacy.reached
              family
              "join after a grouping or a rename"
              seed
              (tallied
                  leftGroupedJoins
                  [ "join Inner after a grouping"
                    "join Left after a grouping"
                    "join Semi after a grouping"
                    "join Anti after a grouping"
                    "join on a renamed key" ])
          SampleAdequacy.reached
              family
              "count"
              seed
              (tallied countSites [ "count lowered"; "count after a left join"; "count inside a grouped operand" ])
          SampleAdequacy.reached
              family
              "distinct"
              seed
              (tallied distincts [ "distinct lowered"; "distinct over rows"; "distinct refused" ])
          SampleAdequacy.reached
              family
              "side of the split"
              seed
              (tallied
                  sides
                  [ "all lowered"
                    "split"
                    "nothing lowered"
                    "planner rewrote"
                    "keyless aggregate over no rows" ])
          SampleAdequacy.reached
              family
              "refused placement"
              seed
              (tallied errors [ "reference refused"; "statement refused" ]) ]

    // ---- the window laws, generated (DECISIONS.md D39) ----

    /// The window pipelines the window laws draw: windows ordered by a grouping's keys, which no two rows
    /// share; a keyless grouping's one row; a rank, which reads no tie; a filter over a window; and
    /// windows whose order nothing shows total, which never lower. Each over the sampled tables, with
    /// nulls in every key and ties in every column a window does not prove distinct.
    let private windowTemplates: Transform list list =
        let win partition order fn over name =
            Window
                { PartitionBy = partition
                  OrderBy = order
                  Fn = fn
                  Of = over
                  As = name }

        [ [ GroupBy([ "fk" ], [ agg "w_n" Count "id" ])
            win [] [ "fk", Desc ] RowNumber "fk" "w_pos" ]
          [ GroupBy([ "d" ], [ agg "w_n" Count "id" ])
            win [] [ "d", Asc ] Lag "w_n" "w_prev" ]
          [ GroupBy([ "d" ], [ agg "w_n" Count "id" ])
            win [] [ "d", Desc ] Lead "w_n" "w_next" ]
          [ GroupBy([ "fk"; "b" ], [ agg "w_s" Sum "amt" ])
            win [ "b" ] [ "fk", Asc ] CumulSum "w_s" "w_run" ]
          [ GroupBy([ "fk"; "b" ], [ agg "w_s" Sum "amt" ])
            win [ "b" ] [ "fk", Asc ] RollingSum "w_s" "w_trail" ]
          [ GroupBy([ "fk" ], [ agg "w_m" Max "amt" ])
            win [] [ "fk", Asc ] CumulMax "w_m" "w_hi" ]
          [ GroupBy([ "fk" ], [ agg "w_m" Min "amt" ])
            win [] [ "fk", Asc ] CumulMin "w_m" "w_lo" ]
          [ GroupBy([], [ agg "w_n" Count "id" ]); win [] [] RowNumber "w_n" "w_pos" ]
          [ win [ "b" ] [ "amt", Desc ] CompetitionRank "amt" "w_rank" ]
          [ win [ "fk" ] [ "d", Asc; "amt", Asc ] DenseRank "amt" "w_dense" ]
          [ GroupBy([ "fk" ], [ agg "w_m" Max "amt" ])
            win [] [ "w_m", Desc; "fk", Asc ] RowNumber "w_m" "w_pos"
            Filter(Binary(Le, Col "w_pos", Lit(Int 2))) ]
          [ win [ "s" ] [ "id", Asc ] RowNumber "id" "w_pos" ]
          [ win [ "fk" ] [ "amt", Asc ] CumulSum "amt" "w_run" ] ]

    /// The window laws, over `iterations` cases drawn from `seed`, each a window template over the
    /// sampled tables, with `dialect` lowering and `execute` running its statements: a lowered window's
    /// answer equals the reference's over the same rows, compared as a bag; a window whose answer depends
    /// on how ties fall is lowered only over rows that never tie on its partition and order; and a window
    /// the provider does not lower is refused by name and still answered as the reference answers it.
    let windowLaws (dialect: Dialect) (execute: Executor) (seed: int) (iterations: int) : LawResult list =
        let reached = Tally()

        let note (slot: string option ref) (text: string) =
            if slot.Value.IsNone then
                slot.Value <- Some text

        let parityR: string option ref = ref None
        let tiedR: string option ref = ref None

        sample seed iterations
        |> List.iteri (fun i c0 ->
            let at = sprintf "seed=%d iter=%d" seed i

            let c =
                { c0 with
                    Source = Ref "orders"
                    Pipeline = List.item (i % List.length windowTemplates) windowTemplates }

            match FoldSplit.lowerUnchecked c.Model dialect c.Operands c.Source c.Pipeline c.Bindings None with
            | Error r -> note parityR (sprintf "%s: the window case was refused whole: %s" at (Refusal.describe r))
            | Ok lowered ->
                match lowered.Split.Boundary with
                | Some(Refusal.WindowNotLowered _ as r) -> bump reached (Refusal.tag r)
                | Some(Refusal.DialectRefuses(_, Construct.Window _, _) as r) -> bump reached (Refusal.tag r)
                | _ -> ()

                windowsIn lowered.Statement.Form
                |> List.iter (fun (fn, _, _) -> bump reached (Refusal.windowName fn))

                match tiedWindow dialect execute lowered.Statement (physicalTables c.Model c.Tables) with
                | Some why -> note tiedR (sprintf "%s: %s (pipeline=%A)" at why c.Pipeline)
                | None -> ()

                let agree =
                    match placed execute c lowered, reference c with
                    | Answered(Ok a), Ok b -> a.Schema = b.Schema && bagOf a = bagOf b
                    | Answered(Error a), Error b -> a = b
                    | _ -> false

                if not agree then
                    note
                        parityR
                        (sprintf
                            "%s: split %A, reference %A (pipeline=%A boundary=%A)"
                            at
                            (placed execute c lowered)
                            (reference c)
                            c.Pipeline
                            lowered.Split.Boundary))

        [ LawResult.subject
              family
              "a window, lowered or refused, answers as the reference's window over the same rows"
              iterations
              parityR.Value
          LawResult.subject
              family
              "a window whose answer depends on how ties fall is lowered only over rows that never tie on its partition and order"
              iterations
              tiedR.Value
          SampleAdequacy.reached
              family
              "window"
              seed
              (tallied reached [ "rowNumber"; "lag"; "lead"; "competitionRank"; "windowNotLowered" ]) ]

    // ---- the quotient law, generated (DECISIONS.md D41) ----

    /// The quotient pipelines the quotient law draws, each under a rounding the iteration picks: the
    /// measure over a nullable int key, which ties at small scales; over a decimal value; an int over an
    /// int past what a double adds exactly; one value rounded alone; a quotient in a filter; a quotient
    /// of a grouping's sum over its count; and a quotient of a compound operand. The measure is drawn
    /// as an int, a float (which the reference refuses by name) or a decimal.
    let private quotientTemplates (r: Rounding) : Transform list list =
        let decimal (text: string) =
            Lit(Cell.decimal text |> Option.defaultValue Null)

        [ [ Derive("q", Quotient(Col "amt", Col "fk", r)) ]
          [ Derive("q", Quotient(Col "amt", decimal "0.3", r)) ]
          [ Derive("q", Quotient(Col "big", Col "id", r)) ]
          [ Derive("q", Rounded(Col "amt", r)) ]
          [ Filter(Binary(Gt, Quotient(Col "amt", Col "fk", r), decimal "0.5")) ]
          [ GroupBy([ "fk" ], [ agg "q_s" Sum "amt"; agg "q_n" Count "id" ])
            Derive("q", Quotient(Col "q_s", Col "q_n", r)) ]
          [ Derive("q", Quotient(Binary(Sub, Col "amt", Col "fk"), Col "fk", r)) ] ]

    /// The roundings the quotient law cycles through: every mode, at scales from none to three places,
    /// and at eleven, past what a decimal holds in some engines.
    let private quotientRoundings: Rounding list =
        [ for scale in [ 2; 0; 1; 3; 11 ] do
              for mode in
                  [ RoundingMode.HalfEven
                    RoundingMode.HalfUp
                    RoundingMode.HalfDown
                    RoundingMode.Up
                    RoundingMode.Down
                    RoundingMode.Ceiling
                    RoundingMode.Floor ] -> { Scale = Slot.Lit scale; Mode = mode } ]

    /// The quotient law, over `iterations` cases drawn from `seed`, each a quotient template under one
    /// rounding over the sampled tables, with `dialect` lowering and `execute` running its statements: an
    /// exact quotient, lowered or refused, answers as the reference's over the same rows, compared as a
    /// bag, so a dialect that rounds at another scale, under another mode or twice is caught. The sample
    /// must reach a quotient the dialect lowers (or, for one that lowers none, refuses by name) and one the
    /// provider excludes for its operand.
    let quotientLaws (dialect: Dialect) (execute: Executor) (seed: int) (iterations: int) : LawResult list =
        let reached = Tally()

        let parityR: string option ref = ref None

        let perRound =
            List.length (
                quotientTemplates
                    { Scale = Slot.Lit 0
                      Mode = RoundingMode.Down }
            )

        sample seed iterations
        |> List.iteri (fun i c0 ->
            let at = sprintf "seed=%d iter=%d" seed i
            // Each rounding meets every template in turn: the rounding moves once per round of templates.
            let r = List.item ((i / perRound) % List.length quotientRoundings) quotientRoundings

            let templates = quotientTemplates r

            let c =
                { c0 with
                    Source = Ref "orders"
                    Pipeline = List.item (i % List.length templates) templates }

            match FoldSplit.lowerUnchecked c.Model dialect c.Operands c.Source c.Pipeline c.Bindings None with
            | Error why ->
                if parityR.Value.IsNone then
                    parityR.Value <-
                        Some(sprintf "%s: the quotient case was refused whole: %s" at (Refusal.describe why))
            | Ok lowered ->
                match lowered.Split.Boundary with
                | None -> bump reached "lowered"
                | Some(Refusal.DialectRefuses(_, Construct.Rounding _, _)) -> bump reached "refused"
                | Some(Refusal.ConstructExcluded(_, Construct.Rounding _)) -> bump reached "excluded"
                | Some _ -> ()

                let agree =
                    match placed execute c lowered, reference c with
                    | Answered(Ok a), Ok b -> a.Schema = b.Schema && bagOf a = bagOf b
                    | Answered(Error a), Error b -> a = b
                    | _ -> false

                if not agree && parityR.Value.IsNone then
                    parityR.Value <-
                        Some(
                            sprintf
                                "%s: split %A, reference %A (pipeline=%A boundary=%A)"
                                at
                                (placed execute c lowered)
                                (reference c)
                                c.Pipeline
                                lowered.Split.Boundary
                        ))

        let lowers =
            (dialect.Refuses(Construct.Rounding(RoundingMode.HalfEven, 2, [ DecimalType; IntType ], 0))).IsNone

        [ LawResult.subject
              family
              "an exact quotient, lowered or refused, answers as the reference's over the same rows"
              iterations
              parityR.Value
          SampleAdequacy.reached
              family
              "quotient"
              seed
              (tallied reached [ (if lowers then "lowered" else "refused"); "excluded" ]) ]

    // ---- the cut law, generated ----

    /// Every modelled table of `model` under a row ceiling of `cap`.
    let private capped (cap: int) (model: ModelNode) : ModelNode =
        { model with
            Children =
                model.Children
                @ [ { Id = "l:cap"
                      Kind =
                        NodeKind.Limit
                            { Name = "cap"
                              MaxRows = cap
                              MaxJoins = None
                              MaxGroupKeys = None
                              MinGroupSize = None
                              TimeoutSeconds = Some 30 }
                      Children = [] } ] }

    /// The cut law over generated reads (DECISIONS.md D36): each sampled pipeline, closed with a limit of
    /// one or two rows (now and then past an offset), is admitted under a ceiling of two or three rows,
    /// over tables of up to six, so its statement's rows are often cut; the read through `execute` and
    /// `FoldSplit.answer` must take a `CutVerdict` other than `Broken`. Reports the law and the outcomes
    /// it reached: agreed, trimmed and refused.
    let cutLaws (dialect: Dialect) (execute: Executor) (seed: int) (iterations: int) : LawResult list =
        let outcomes = Tally()

        let mutable broken: string option = None

        let subject: Subject =
            { Principal = "law"
              Attributes = Map.empty
              Grants =
                [ { Classification = "public"
                    Level = GrantLevel.RowLevel } ] }

        sample seed iterations
        |> List.iteri (fun i c ->
            let at = sprintf "seed=%d iter=%d" seed i
            let model = capped (2 + i % 2) c.Model
            let close = Limit(Slot.Lit(1 + i % 2), Slot.Lit(if i % 5 = 0 then 1 else 0))

            try
                match Policy.admitWith model subject c.Operands c.Source (c.Pipeline @ [ close ]) with
                | Error _ -> bump outcomes "policy refused"
                | Ok admitted ->
                    match FoldSplit.lower admitted dialect c.Bindings with
                    | Error _ -> bump outcomes "no statement"
                    | Ok lowered ->
                        let c' =
                            { c with
                                Model = model
                                Pipeline = admitted.Pipeline }

                        match execute lowered.Statement (physicalTables model c.Tables) with
                        | Error _ -> bump outcomes "statement refused"
                        | Ok rows ->
                            let resolve (name: string) =
                                match Map.tryFind name c.Tables with
                                | Some t -> Ok t
                                | None -> Error(UnresolvedSource name)

                            let answered = FoldSplit.answer lowered resolve c.Bindings rows

                            match cutVerdict c' lowered (List.length rows) answered with
                            | CutVerdict.Agreed -> bump outcomes "agreed"
                            | CutVerdict.Trimmed -> bump outcomes "trimmed"
                            | CutVerdict.Refused _ -> bump outcomes "refused"
                            | CutVerdict.Broken why ->
                                if broken.IsNone then
                                    broken <- Some(sprintf "%s: %s (pipeline %A)" at why lowered.Split.Plan.Planned)
            with ex ->
                if broken.IsNone then
                    broken <- Some(sprintf "%s: threw %s" at ex.Message))

        [ LawResult.subject
              family
              "a read over more rows than its cap agrees with the reference, is trimmed to the cap, or is refused by name"
              iterations
              broken
          SampleAdequacy.reached
              family
              "read over more rows than its cap"
              seed
              (tallied outcomes [ "agreed"; "trimmed"; "refused" ]) ]

    // ---- the int sum laws, generated (DECISIONS.md D47) ----

    /// The grouped operand the int sum laws join: each customer key's total of `big`, an int that is 1.5e9
    /// one row in three, so a group holding two such rows sums past 32 bits.
    let private orderTotals: Operand =
        { Name = "req_order_totals"
          Table = "orders"
          Pipeline = [ GroupBy([ "fk" ], [ agg "req_ototal" Sum "big" ]) ] }

    /// The int sum pipelines the int sum laws draw: a per-key total of `big` read as it is, and followed by
    /// each step that can lose the group past 32 bits — a filter on the total or on the key, a page, a
    /// projection or a derived flag that leaves the total out, a second grouping that reads it (a minimum,
    /// a maximum, a sum, a count, a grouping on it), a join to a table that drops the group — and by steps
    /// that keep every row and the total (a window partitioned by it, a distinct over it); a keyless total
    /// behind a filter; and joins to a grouped operand holding the total, from either side's point of view.
    let private intSumTemplates: Transform list list =
        let total = GroupBy([ "fk" ], [ agg "req_total" Sum "big"; agg "req_n" Count "id" ])

        [ [ total ]
          [ total; Filter(Binary(Lt, Col "req_total", Lit(Int 100))) ]
          [ total; Filter(Binary(Ne, Col "fk", Lit(Int 1))) ]
          [ total; Project [ "fk", "fk"; "req_n", "req_n" ] ]
          [ total
            Derive("req_many", Binary(Gt, Col "req_total", Lit(Int 100)))
            Project [ "fk", "fk"; "req_many", "req_many" ] ]
          [ total
            GroupBy([], [ agg "req_least" Min "req_total"; agg "req_groups" Count "req_total" ]) ]
          [ total; GroupBy([], [ agg "req_most" Max "req_total" ]) ]
          [ total; GroupBy([], [ agg "req_all" Sum "req_total" ]) ]
          [ total; GroupBy([ "req_total" ], [ agg "req_keys" Count "fk" ]) ]
          [ total; Join(Ref "customers", [ "fk", "id" ], Inner) ]
          [ total; Sort [ Slot.Lit "fk", Desc ]; Limit(Slot.Lit 1, Slot.Lit 0) ]
          [ total
            Window
                { PartitionBy = [ "req_total" ]
                  OrderBy = [ "fk", Asc ]
                  Fn = RowNumber
                  Of = "fk"
                  As = "req_pos" } ]
          [ total; Project [ "req_total", "req_total" ]; Distinct ]
          [ GroupBy([], [ agg "req_total" Sum "big" ])
            Filter(Binary(Gt, Col "req_total", Lit(Int 0))) ]
          [ Join(Ref "req_order_totals", [ "fk", "fk" ], Inner) ]
          [ Join(Ref "req_order_totals", [ "fk", "fk" ], Left) ]
          [ Join(Ref "req_order_totals", [ "fk", "fk" ], Semi) ]
          [ Join(Ref "req_order_totals", [ "fk", "fk" ], Anti) ] ]

    /// The int sum laws (DECISIONS.md D47), over `iterations` cases drawn from `seed`, each an int sum
    /// template over the sampled orders, with `dialect` lowering and `execute` running its statements. An int
    /// sum past 32 bits is refused by the reference whatever step follows it; the split must answer as the
    /// reference does, errors included, so a step lowered after the sum that drops, cuts or stops reading
    /// the group past 32 bits is caught. The same read is then closed with a limit of one or two rows under
    /// a ceiling of two or three, and the cut law must give a verdict other than broken. The sample must
    /// reach a refused sum, an answered one, and a capped read of each.
    let intSumLaws (dialect: Dialect) (execute: Executor) (seed: int) (iterations: int) : LawResult list =
        let reached = Tally()

        let note (slot: string option ref) (text: string) =
            if slot.Value.IsNone then
                slot.Value <- Some text

        let parityR: string option ref = ref None
        let cutR: string option ref = ref None

        let subject: Subject =
            { Principal = "law"
              Attributes = Map.empty
              Grants =
                [ { Classification = "public"
                    Level = GrantLevel.RowLevel } ] }

        sample seed iterations
        |> List.iteri (fun i c0 ->
            let at = sprintf "seed=%d iter=%d" seed i

            let c =
                { c0 with
                    Source = Ref "orders"
                    Operands = c0.Operands @ [ orderTotals ]
                    Pipeline = List.item (i % List.length intSumTemplates) intSumTemplates }

            let expected = reference c

            let wide =
                match expected with
                | Error(OverflowError _) -> "refused"
                | _ -> "answered"

            match FoldSplit.lowerUnchecked c.Model dialect c.Operands c.Source c.Pipeline c.Bindings None with
            | Error r -> note parityR (sprintf "%s: the int sum case was refused whole: %s" at (Refusal.describe r))
            | Ok lowered ->
                bump reached wide

                let agree =
                    match placed execute c lowered, expected with
                    | Answered(Ok a), Ok b -> a.Schema = b.Schema && bagOf a = bagOf b
                    | Answered(Error a), Error b -> sameRefusal a b
                    | _ -> false

                if not agree then
                    note
                        parityR
                        (sprintf
                            "%s: split %A, reference %A (pipeline=%A boundary=%A)"
                            at
                            (placed execute c lowered)
                            expected
                            c.Pipeline
                            lowered.Split.Boundary)

            // The ceiling admits the templates' one join and their groupings.
            let model =
                { c.Model with
                    Children =
                        c.Model.Children
                        @ [ { Id = "l:cap"
                              Kind =
                                NodeKind.Limit
                                    { Name = "cap"
                                      MaxRows = 2 + i % 2
                                      MaxJoins = Some 1
                                      MaxGroupKeys = Some 2
                                      MinGroupSize = None
                                      TimeoutSeconds = Some 30 }
                              Children = [] } ] }

            let close = Limit(Slot.Lit(1 + i % 2), Slot.Lit 0)

            match Policy.admitWith model subject c.Operands c.Source (c.Pipeline @ [ close ]) with
            // The grouped operand is not a relation the sample's model declares, so its joins are not admitted.
            | Error _ -> ()
            | Ok admitted ->
                match FoldSplit.lower admitted dialect c.Bindings with
                | Error r -> note cutR (sprintf "%s: the capped int sum was refused whole: %s" at (Refusal.describe r))
                | Ok lowered ->
                    match execute lowered.Statement (physicalTables model c.Tables) with
                    | Error e when
                        (match reference { c with Pipeline = admitted.Pipeline } with
                         | Error w -> sameRefusal e w
                         | Ok _ -> false)
                        ->
                        bump reached "capped refused"
                    | Error e -> note cutR (sprintf "%s: the capped statement was refused: %A" at e)
                    | Ok rows ->
                        let resolve (name: string) =
                            match Map.tryFind name c.Tables with
                            | Some t -> Ok t
                            | None -> Error(UnresolvedSource name)

                        let c' =
                            { c with
                                Model = model
                                Pipeline = admitted.Pipeline }

                        let answered = FoldSplit.answer lowered resolve c.Bindings rows

                        match cutVerdict c' lowered (List.length rows) answered with
                        | CutVerdict.Broken why -> note cutR (sprintf "%s: %s (pipeline %A)" at why admitted.Pipeline)
                        | _ -> bump reached ("capped " + wide))

        [ LawResult.subject
              family
              "an int sum past 32 bits is refused whatever step follows it, and a sum within 32 bits is answered, as the reference answers"
              iterations
              parityR.Value
          LawResult.subject
              family
              "an int sum read over more rows than its cap agrees with the reference, is trimmed to the cap, or is refused by name"
              iterations
              cutR.Value
          SampleAdequacy.reached
              family
              "int sum"
              seed
              (tallied reached [ "refused"; "answered"; "capped refused"; "capped answered" ]) ]
