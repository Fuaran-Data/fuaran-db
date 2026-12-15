/// Property-based differential fuzzing across `DataFrame.evalPipeline`, `ReferenceDialect`, and
/// the SQL Server and PostgreSQL dialects (live containers when `FUARAN_DB_SQLSERVER` /
/// `FUARAN_DB_POSTGRESQL` are set; clean `Pending` locally when unset).
module Fuaran.DB.Tests.DifferentialFuzzTests

open System
open Expecto
open Fuaran.Core
open Fuaran.Compute
open Fuaran.DB
open Fuaran.DB.Provider
open Fuaran.DB.Dialect
open Fuaran.DB.Conformance

module Rng = Fuaran.Core.ConfRng

let private baseSeed = 750_000
let private defaultSeedCount = 64
let seedCountEnvVar = "FUARAN_DB_FUZZ_SEEDS"
let singleSeedEnvVar = "FUARAN_DB_FUZZ_SEED"

type private FuzzProfile =
    | RowLevelMultiJoin
    | SafeAggregateFloor
    | RegisteredTemplateFloor
    | BoundaryAndTemporal

type private FuzzCase =
    { Seed: int
      Profile: FuzzProfile
      Floor: int
      WithRowPolicies: bool
      Mode: AdmitMode
      Model: ModelNode
      Subject: Subject
      Source: string
      Pipeline: Transform list
      Operands: Operand list
      Bindings: Bindings
      Tables: Map<string, Table>
      Ordered: bool }

let private parseSeedSelection () : int list =
    match Environment.GetEnvironmentVariable singleSeedEnvVar with
    | null
    | "" ->
        let count =
            match Environment.GetEnvironmentVariable seedCountEnvVar with
            | null
            | "" -> defaultSeedCount
            | raw ->
                match Int32.TryParse raw with
                | true, n when n > 0 -> n
                | _ -> defaultSeedCount

        [ for i in 0 .. count - 1 -> baseSeed + i ]
    | raw ->
        match Int32.TryParse raw with
        | true, s -> [ s ]
        | _ -> [ for i in 0 .. defaultSeedCount - 1 -> baseSeed + i ]

let private decCell (text: string) : Cell =
    match Cell.decimal text with
    | Some c -> c
    | None -> failwithf "invalid decimal literal in fuzz generator: %s" text

let private colNode (id: string) (name: string) (physical: string) (ty: ColumnType) (cls: string) : ModelNode =
    { Id = id
      Kind = NodeKind.Column(ColumnSpec.create name physical ty cls)
      Children = [] }

let private tableNode (id: string) (name: string) (physical: string) (cols: ModelNode list) (extras: ModelNode list) =
    { Id = id
      Kind = NodeKind.Table { Name = name; Physical = physical }
      Children = cols @ extras }

let private joinNode (id: string) (left: string) (right: string) (on: (string * string) list) : ModelNode =
    { Id = id
      Kind =
        NodeKind.Join
            { Name = id
              Left = left
              Right = right
              On = on }
      Children = [] }

let private rowPolicyNode (id: string) (name: string) (predicate: ColExpr) : ModelNode =
    { Id = id
      Kind = NodeKind.RowPolicy { Name = name; Predicate = predicate }
      Children = [] }

let private buildFuzzModel (floor: int) (withRowPolicies: bool) : ModelNode =
    let ordersExtras =
        if withRowPolicies then
            [ rowPolicyNode "rp:orders" "exclude_blocked_orders" (Binary(Ne, Col "tag", Lit(Str "zq-blocked"))) ]
        else
            []

    let customersExtras =
        if withRowPolicies then
            [ rowPolicyNode "rp:customers" "exclude_blocked_customers" (Binary(Ne, Col "tag", Lit(Str "zq-blocked"))) ]
        else
            []

    let segmentsExtras =
        if withRowPolicies then
            [ rowPolicyNode "rp:segments" "exclude_blocked_segments" (Binary(Ne, Col "tag", Lit(Str "zq-blocked"))) ]
        else
            []

    { Id = "m:fuzz"
      Kind =
        NodeKind.Model
            { Name = "fuzz"
              Classifications = [ "public"; "agg" ]
              Recordable = [ "public" ] }
      Children =
        [ { Id = "s:fuzz"
            Kind = NodeKind.Source { Name = "fuzz"; Fingerprint = None }
            Children =
              [ tableNode
                    "t:orders"
                    "orders"
                    "FUZZ_ORDERS"
                    [ colNode "c:o.id" "id" "O_ID" IntType "public"
                      colNode "c:o.fk" "fk" "O_FK" IntType "public"
                      colNode "c:o.tag" "tag" "O_TAG" StringType "public"
                      colNode "c:o.amt" "amt" "O_AMT" DecimalType "agg"
                      colNode "c:o.rate" "rate" "O_RATE" DecimalType "public"
                      colNode "c:o.val" "val" "O_VAL" FloatType "public"
                      colNode "c:o.flag" "flag" "O_FLAG" BoolType "public"
                      colNode "c:o.day" "day" "O_DAY" DateType "public"
                      colNode "c:o.at" "at" "O_AT" (TimestampType TimeUnit.Seconds) "public"
                      colNode "c:o.at_ms" "at_ms" "O_AT_MS" (TimestampType TimeUnit.Milliseconds) "public"
                      colNode "c:o.at_us" "at_us" "O_AT_US" (TimestampType TimeUnit.Microseconds) "public"
                      colNode "c:o.note" "note" "O_NOTE" StringType "public"
                      colNode "c:o.big" "big" "O_BIG" Int64Type "public"
                      colNode "c:o.units" "units" "O_UNITS" IntType "public" ]
                    ordersExtras
                tableNode
                    "t:customers"
                    "customers"
                    "FUZZ_CUSTOMERS"
                    [ colNode "c:c.seq" "c_seq" "C_SEQ" IntType "public"
                      colNode "c:c.id" "id" "C_ID" IntType "public"
                      colNode "c:c.tag" "tag" "C_TAG" StringType "public"
                      colNode "c:c.amt" "amt" "C_AMT" DecimalType "public"
                      colNode "c:c.note" "note" "C_NOTE" StringType "public"
                      colNode "c:c.tier" "tier" "C_TIER" IntType "public" ]
                    customersExtras
                tableNode
                    "t:segments"
                    "segments"
                    "FUZZ_SEGMENTS"
                    [ colNode "c:s.seq" "s_seq" "S_SEQ" IntType "public"
                      colNode "c:s.id" "id" "S_ID" IntType "public"
                      colNode "c:s.tag" "tag" "S_TAG" StringType "public"
                      colNode "c:s.amt" "amt" "S_AMT" DecimalType "public"
                      colNode "c:s.note" "note" "S_NOTE" StringType "public" ]
                    segmentsExtras
                tableNode
                    "t:events"
                    "events"
                    "FUZZ_EVENTS"
                    [ colNode "c:e.seq" "e_seq" "E_SEQ" IntType "public"
                      colNode "c:e.id" "id" "E_ID" IntType "public"
                      colNode "c:e.tag" "tag" "E_TAG" StringType "public"
                      colNode "c:e.amt" "amt" "E_AMT" DecimalType "agg"
                      colNode "c:e.val" "val" "E_VAL" FloatType "public"
                      colNode "c:e.day" "day" "E_DAY" DateType "public"
                      colNode "c:e.note" "note" "E_NOTE" StringType "public" ]
                    []
                tableNode
                    "t:empty_t"
                    "empty_t"
                    "FUZZ_EMPTY"
                    [ colNode "c:z.id" "id" "Z_ID" IntType "public"
                      colNode "c:z.tag" "tag" "Z_TAG" StringType "public"
                      colNode "c:z.amt" "amt" "Z_AMT" DecimalType "public"
                      colNode "c:z.note" "note" "Z_NOTE" StringType "public" ]
                    [] ] }
          joinNode "j:orders-customers" "t:orders" "t:customers" [ "c:o.fk", "c:c.id" ]
          joinNode "j:orders-segments" "t:orders" "t:segments" [ "c:o.fk", "c:s.id" ]
          joinNode "j:orders-events" "t:orders" "t:events" [ "c:o.id", "c:e.id" ]
          joinNode "j:orders-empty" "t:orders" "t:empty_t" [ "c:o.id", "c:z.id" ]
          { Id = "l:fuzz"
            Kind =
              NodeKind.Limit
                  { Name = "fuzz_limits"
                    MaxRows = 1000
                    MaxJoins = Some 6
                    MaxGroupKeys = Some 5
                    MinGroupSize = Some floor
                    TimeoutSeconds = Some 30 }
            Children = [] } ] }

let private tableOf (cols: (string * ColumnType * Cell list) list) : Table =
    { Schema = cols |> List.map (fun (n, ty, _) -> Field.create n ty)
      Columns = cols |> List.map (fun (n, ty, cs) -> Sample.column n ty cs) }

let private fuzzClock: ClockWitness =
    fun grain ->
        match grain with
        | NowGrain.Date -> Date "2026-06-02"
        | NowGrain.Timestamp -> Timestamp "2026-06-02T09:30:15Z"

let private generateTables (rng0: Rng.T) : Map<string, Table> * Rng.T =
    let mutable r = rng0

    let below n =
        let v, r' = Rng.intBelow n r
        r <- r'
        v

    let pick xs = List.item (below (List.length xs)) xs

    let maybeNull pct f = if below 100 < pct then Null else f ()

    // Lowercase ASCII without trailing spaces (safe across case-sensitive and CI_AS collations).
    // `zq-` prefix prevents accidental substring overlap with SQL keywords in requestTextIn.
    let tags = [ "zq-alpha"; "zq-beta"; "zq-gamma"; "zq-delta"; "zq-blocked"; "" ]
    let paddedNotes = [ "  zq-alpha  "; "\tzq-beta\n"; "zq-gamma"; "zq-delta"; "" ]
    let days = [ "2025-01-01"; "2026-02-28"; "2026-06-02"; "2026-12-31" ]

    let secTimestamps =
        [ "2025-12-31T23:59:59Z"
          "2026-06-02T00:00:00Z"
          "2026-06-02T09:30:15Z"
          "2026-06-02T23:59:59Z" ]

    // A whole second beside a fraction of the same second: the reference orders them as instants (DECISIONS.md D42).
    let msTimestamps =
        [ "2026-06-02T09:30:15Z"
          "2026-06-02T09:30:15.123Z"
          "2026-06-02T09:30:16.999Z" ]

    let usTimestamps =
        [ "2026-06-02T09:30:15Z"
          "2026-06-02T09:30:15.123456Z"
          "2026-06-02T09:30:16.999999Z" ]

    // Keep boundary decimals inside SQL Server decimal(38,10) AND safe .NET decimal headroom for Sum/Add/Mul.
    let boundaryAmounts =
        [ "0"
          "0.0000000001"
          "-0.0000000001"
          "0.5"
          "-0.5"
          "12345.6789012345"
          "-12345.6789012345"
          "99999999.9999999999"
          "-99999999.9999999999" ]

    let boundaryRates = [ "0"; "0.0001"; "-0.0001"; "1.25"; "-12.5"; "10.0005" ]
    let dyadicFloats = [ -4.0; -0.25; 0.0; 0.25; 1.5; 4.0; 9.0 ]

    let wideValues =
        [ Int64 System.Int64.MaxValue
          Int64 System.Int64.MinValue
          Int64 9007199254740993L
          Int64 -9007199254740993L
          Null
          Int64 2147483648L
          Int64 -2147483649L
          Int64 0L
          Int64 7L ]

    // An int whose sum over two or more rows passes 32 bits, of either sign (DECISIONS.md D47).
    let unitValues =
        [ Int 1500000000
          Int 1000000000
          Int 3
          Int 1200000000
          Null
          Int -1500000000
          Int -1200000000 ]

    let orderCount = if below 15 = 0 then 0 else 6 + below 4
    let allNullAmt = below 12 = 0

    let orderRows =
        [ for i in 1..orderCount ->
              [ Int i
                maybeNull 20 (fun () -> Int(pick [ 1; 2; 3; 99 ]))
                maybeNull 20 (fun () -> Str(pick tags))
                (if allNullAmt then
                     Null
                 else
                     maybeNull 20 (fun () -> decCell (pick boundaryAmounts)))
                maybeNull 20 (fun () -> decCell (pick boundaryRates))
                maybeNull 20 (fun () -> Float(pick dyadicFloats))
                maybeNull 25 (fun () -> Bool(below 2 = 0))
                maybeNull 20 (fun () -> Date(pick days))
                maybeNull 20 (fun () -> Timestamp(pick secTimestamps))
                maybeNull 20 (fun () -> Timestamp(pick msTimestamps))
                maybeNull 20 (fun () -> Timestamp(pick usTimestamps))
                maybeNull 20 (fun () -> Str(pick paddedNotes))
                // A 64-bit integer (DECISIONS.md D46): past 2^53, of both signs, both extremes and a null,
                // each row's chosen by its position and the drawn row count, so nothing more is drawn.
                List.item ((i + orderCount) % List.length wideValues) wideValues
                List.item ((3 * i + orderCount) % List.length unitValues) unitValues ] ]

    let orders =
        let schema =
            [ "id", IntType
              "fk", IntType
              "tag", StringType
              "amt", DecimalType
              "rate", DecimalType
              "val", FloatType
              "flag", BoolType
              "day", DateType
              "at", TimestampType TimeUnit.Seconds
              "at_ms", TimestampType TimeUnit.Milliseconds
              "at_us", TimestampType TimeUnit.Microseconds
              "note", StringType
              "big", Int64Type
              "units", IntType ]

        tableOf [ for j, (n, ty) in List.indexed schema -> n, ty, orderRows |> List.map (List.item j) ]

    let custCount = 3 + below 3

    let custRows =
        [ for i in 1..custCount ->
              [ Int i
                (if i = custCount then Null else Int(pick [ 1; 1; 2; 4 ]))
                maybeNull 20 (fun () -> Str(pick tags))
                maybeNull 20 (fun () -> decCell (pick boundaryRates))
                maybeNull 20 (fun () -> Str(pick tags))
                maybeNull 20 (fun () -> Int(below 4)) ] ]

    let customers =
        let schema =
            [ "c_seq", IntType
              "id", IntType
              "tag", StringType
              "amt", DecimalType
              "note", StringType
              "tier", IntType ]

        tableOf [ for j, (n, ty) in List.indexed schema -> n, ty, custRows |> List.map (List.item j) ]

    let segCount = 3 + below 3

    let segRows =
        [ for i in 1..segCount ->
              [ Int i
                (if i = segCount then Null else Int(pick [ 1; 2; 2; 5 ]))
                maybeNull 20 (fun () -> Str(pick tags))
                maybeNull 20 (fun () -> decCell (pick boundaryRates))
                maybeNull 20 (fun () -> Str(pick tags)) ] ]

    let segments =
        let schema =
            [ "s_seq", IntType
              "id", IntType
              "tag", StringType
              "amt", DecimalType
              "note", StringType ]

        tableOf [ for j, (n, ty) in List.indexed schema -> n, ty, segRows |> List.map (List.item j) ]

    let evCount = if below 15 = 0 then 0 else 4 + below 3

    let evRows =
        [ for i in 1..evCount ->
              [ Int i
                (if i = evCount then Null else Int(pick [ 1; 1; 2; 3; 99 ]))
                maybeNull 20 (fun () -> Str(pick tags))
                maybeNull 20 (fun () -> decCell (pick boundaryRates))
                maybeNull 20 (fun () -> Float(pick dyadicFloats))
                maybeNull 20 (fun () -> Date(pick days))
                maybeNull 20 (fun () -> Str(pick tags)) ] ]

    let events =
        let schema =
            [ "e_seq", IntType
              "id", IntType
              "tag", StringType
              "amt", DecimalType
              "val", FloatType
              "day", DateType
              "note", StringType ]

        tableOf [ for j, (n, ty) in List.indexed schema -> n, ty, evRows |> List.map (List.item j) ]

    let emptyT =
        tableOf
            [ "id", IntType, []
              "tag", StringType, []
              "amt", DecimalType, []
              "note", StringType, [] ]

    Map.ofList
        [ "orders", orders
          "customers", customers
          "segments", segments
          "events", events
          "empty_t", emptyT ],
    r

let private agg (name: string) (fn: AggFn) (over: string) : Agg =
    { Name = name
      Fn = fn
      Of = over
      Weight = None }

let private generateCase (seed: int) : FuzzCase =
    let mutable r = Rng.ofSeed seed

    let below n =
        let v, r' = Rng.intBelow n r
        r <- r'
        v

    let pick xs = List.item (below (List.length xs)) xs
    let flip () = below 2 = 0

    let profile =
        match (seed - baseSeed) % 4 with
        | 0 -> RowLevelMultiJoin
        | 1 -> SafeAggregateFloor
        | 2 -> RegisteredTemplateFloor
        | _ -> BoundaryAndTemporal

    let floor =
        match profile with
        | SafeAggregateFloor -> 2 + below 2
        | RegisteredTemplateFloor -> 1 + below 3
        | RowLevelMultiJoin
        | BoundaryAndTemporal -> 1 + below 3

    let withRowPolicies = flip ()
    let model = buildFuzzModel floor withRowPolicies

    let mode, subject =
        match profile with
        | RowLevelMultiJoin ->
            AdmitMode.AdHoc,
            { Principal = "fuzz_row"
              Attributes = Map.empty
              Grants =
                [ { Classification = "public"
                    Level = GrantLevel.RowLevel }
                  { Classification = "agg"
                    Level = GrantLevel.RowLevel } ] }
        | SafeAggregateFloor ->
            AdmitMode.AdHoc,
            { Principal = "fuzz_agg_adhoc"
              Attributes = Map.empty
              Grants =
                [ { Classification = "public"
                    Level = GrantLevel.RowLevel }
                  { Classification = "agg"
                    Level = GrantLevel.Aggregate } ] }
        | RegisteredTemplateFloor ->
            AdmitMode.RegisteredTemplate,
            { Principal = "fuzz_agg_tpl"
              Attributes = Map.empty
              Grants =
                [ { Classification = "public"
                    Level = GrantLevel.RowLevel }
                  { Classification = "agg"
                    Level = GrantLevel.Aggregate } ] }
        | BoundaryAndTemporal ->
            let tpl = flip ()

            (if tpl then
                 AdmitMode.RegisteredTemplate
             else
                 AdmitMode.AdHoc),
            { Principal = "fuzz_boundary"
              Attributes = Map.empty
              Grants =
                [ { Classification = "public"
                    Level = GrantLevel.RowLevel }
                  { Classification = "agg"
                    Level = GrantLevel.RowLevel } ] }

    let tables, rTables = generateTables r
    r <- rTables

    let mutable cols: string list =
        [ "id"
          "fk"
          "tag"
          "amt"
          "rate"
          "val"
          "flag"
          "day"
          "at"
          "at_ms"
          "at_us"
          "note" ]

    let mutable tieCols: string list = [ "id" ]
    let steps = ResizeArray<Transform>()
    let operands = ResizeArray<Operand>()

    let addJoin
        (targetName: string)
        (targetCols: string list)
        (on: (string * string) list)
        (kind: JoinKind)
        (tieColOpt: string option)
        =
        steps.Add(Join(Ref targetName, on, kind))

        match kind with
        | Semi
        | Anti -> ()
        | Inner
        | Left
        | Right
        | Outer ->
            let rightNames = DataFrame.joinRightNames cols targetCols
            cols <- cols @ rightNames

            match tieColOpt with
            | Some tc when List.contains tc rightNames -> tieCols <- tieCols @ [ tc ]
            | _ -> ()

    // 1. Pre-join Filter (nullable, temporal, decimal, param, list, and boundary DatePart/DateDiffDays).
    let preFilters =
        [ Filter(Not(IsNull(Col "tag")))
          Filter(IsNull(Col "fk"))
          Filter(Binary(Eq, Col "tag", Param "p_tag"))
          Filter(InParam(Col "tag", "p_tags"))
          Filter(InList(Col "fk", [ Lit(Int 1); Lit(Int 2); Lit Null ]))
          Filter(Not(InList(Col "fk", [ Lit(Int 1); Lit Null ])))
          Filter(Binary(Le, Col "day", Now NowGrain.Date))
          Filter(Binary(Ge, Col "at", Now NowGrain.Timestamp))
          Filter(Binary(Ge, Col "at_ms", Lit(Timestamp "2026-06-02T09:30:15.123Z")))
          Filter(Binary(Ge, Col "at_us", Lit(Timestamp "2026-06-02T09:30:15.123456Z")))
          Filter(Binary(Ge, Col "rate", Lit(decCell "-0.0001")))
          Filter(Binary(Or, IsNull(Col "flag"), Binary(Eq, Coalesce [ Col "flag"; Lit(Bool true) ], Lit(Bool true)))) ]

    if flip () || profile = BoundaryAndTemporal then
        steps.Add(pick preFilters)

    // 2. Pre-join Derive (respecting D29 SafeAggregate in AdHoc mode when agg grant is Aggregate).
    let variantIdx = max 0 ((seed - baseSeed) / 4)

    let addPreDerive () =
        match profile with
        | SafeAggregateFloor -> ()
        | RegisteredTemplateFloor ->
            // Null-guarded conditional copy over Aggregate `amt`, valid in Tier 1 RegisteredTemplate.
            let cond =
                pick
                    [ Binary(Eq, Col "tag", Lit(Str "zq-alpha"))
                      Binary(Ge, Col "day", Lit(Date "2026-06-02"))
                      Not(IsNull(Col "flag")) ]

            steps.Add(Derive("d_amt", Case([ cond, Col "amt" ], Lit Null)))
            cols <- cols @ [ "d_amt" ]
        | RowLevelMultiJoin ->
            let variants =
                [ Derive("d_rate", Binary(Add, Col "rate", Lit(decCell "0.0001")))
                  Derive("d_scaled", Binary(Mul, Col "rate", Lit(decCell "1.25")))
                  Derive("d_cast_f", Cast(FloatType, Col "id"))
                  Derive("d_cast_b", Cast(BoolType, Col "id"))
                  Derive("d_cast_i", Cast(IntType, Col "flag"))
                  Derive("d_abs", ApplyFn(Abs, [ Col "val" ]))
                  Derive("d_sqrt", ApplyFn(Sqrt, [ Binary(Add, Col "val", Lit(Float 1.0)) ]))
                  Derive("d_anf", ApplyFn(Sqrt, [ ApplyFn(Abs, [ ApplyFn(Sqrt, [ ApplyFn(Abs, [ Col "val" ]) ]) ]) ]))
                  Derive("d_trim", ApplyFn(Trim, [ Col "note" ]))
                  Derive("d_band", Case([ Binary(Gt, Col "id", Lit(Int 3)), Lit(Str "zq-hi") ], Lit(Str "zq-lo"))) ]

            let candidate = List.item (variantIdx % List.length variants) variants

            match candidate with
            | Derive(name, _) ->
                steps.Add candidate
                cols <- cols @ [ name ]
            | _ -> ()
        | BoundaryAndTemporal ->
            let variants =
                [ Derive("d_month", ApplyFn(DatePart, [ Lit(Str "month"); Col "at" ]))
                  Derive("d_diff", ApplyFn(DateDiffDays, [ Col "day"; Lit(Date "2026-06-02") ]))
                  Derive("d_dec_mul", Binary(Mul, Col "amt", Col "rate"))
                  Derive("d_cast_str", Cast(StringType, Col "id"))
                  Derive("d_cast_day", Cast(DateType, Col "at"))
                  Derive("d_trunc_q", ApplyFn(DateTrunc, [ Lit(Str "quarter"); Col "at" ]))
                  Derive("d_trunc_y", ApplyFn(DateTrunc, [ Lit(Str "year"); Col "day" ]))
                  Derive("d_trunc_ms", ApplyFn(DateTrunc, [ Lit(Str "month"); Col "at_ms" ]))
                  Derive("d_trunc_wk", ApplyFn(DateTrunc, [ Lit(Str "week"); Col "day" ]))
                  Derive("d_repl", ApplyFn(Replace, [ Col "tag"; Lit(Str "zq-a"); Lit(Str "zq-x") ]))
                  Derive("d_round", ApplyFn(Round, [ Col "val" ]))
                  Derive("d_has_a", Binary(Contains, Col "tag", Lit(Str "zq-a"))) ]

            let candidate = List.item (variantIdx % List.length variants) variants

            match candidate with
            | Derive(name, _) ->
                steps.Add candidate
                cols <- cols @ [ name ]
            | _ -> ()

    if profile = RegisteredTemplateFloor || profile = BoundaryAndTemporal || flip () then
        addPreDerive ()

    // 2b. An exact quotient (DECISIONS.md D41) on every other variant, only where the `agg` column is granted
    // row by row: the SafeAggregate floors read it through an aggregate alone. Each mode in turn, at two, no
    // and four places, over the boundary amounts or the ids, divided by the boundary rates, zero and null
    // among them. Chosen by variant, not drawn, so the rest of the case is drawn as before.
    if
        (profile = RowLevelMultiJoin || profile = BoundaryAndTemporal)
        && variantIdx % 2 = 0
    then
        let turn = variantIdx / 2

        let mode =
            List.item
                (turn % 7)
                [ RoundingMode.HalfEven
                  RoundingMode.HalfUp
                  RoundingMode.HalfDown
                  RoundingMode.Up
                  RoundingMode.Down
                  RoundingMode.Ceiling
                  RoundingMode.Floor ]

        let dividend = if turn % 2 = 0 then "amt" else "id"

        steps.Add(
            Derive(
                "d_quot",
                Quotient(
                    Col dividend,
                    Col "rate",
                    { Scale = Slot.Lit(List.item (turn % 3) [ 2; 0; 4 ])
                      Mode = mode }
                )
            )
        )

        cols <- cols @ [ "d_quot" ]

    // 2c. A step over the 64-bit integer (DECISIONS.md D46) on every third variant: comparisons with an
    // int, a 64-bit value no double holds, an int column and a decimal, which lower; a comparison with a
    // float and an add that leaves 64 bits at the largest value, which stay local. Chosen by variant, not
    // drawn, so the rest of the case is drawn as before.
    if variantIdx % 3 = 1 then
        let wideSteps =
            [ Filter(Binary(Gt, Col "big", Lit(Int 0)))
              Filter(Binary(Eq, Col "big", Lit(Int64 9007199254740993L)))
              Filter(Binary(Le, Col "big", Col "id"))
              Filter(Binary(Ge, Col "big", Lit(decCell "-9007199254740992.5")))
              Filter(Not(IsNull(Col "big")))
              Filter(Binary(Gt, Col "big", Col "val"))
              Derive("d_big_next", Binary(Add, Col "big", Lit(Int 1))) ]

        steps.Add(List.item ((variantIdx / 3) % List.length wideSteps) wideSteps)

    // 3. Multi-way Join chain (strongly exercises _right, _right_2, _right_3 collisions).
    // Tables carrying a RowPolicy (customers, segments when withRowPolicies = true) require Inner joins.
    let joinCount =
        match profile with
        | RowLevelMultiJoin -> 3
        | SafeAggregateFloor
        | RegisteredTemplateFloor
        | BoundaryAndTemporal -> 2 + below 2

    let k1 = if withRowPolicies || not (flip ()) then Inner else Left
    addJoin "customers" [ "c_seq"; "id"; "tag"; "amt"; "note"; "tier" ] [ "fk", "id" ] k1 (Some "c_seq")

    if joinCount >= 2 then
        let k2 = if withRowPolicies || not (flip ()) then Inner else Left
        addJoin "segments" [ "s_seq"; "id"; "tag"; "amt"; "note" ] [ "fk", "id" ] k2 (Some "s_seq")

    if joinCount >= 3 then
        if flip () then
            if not withRowPolicies && flip () then
                let custOp: Operand =
                    { Name = "cust_agg"
                      Table = "customers"
                      Pipeline =
                        [ Filter(Not(IsNull(Col "id")))
                          GroupBy([ "id" ], [ agg "amt" Sum "amt"; agg "tag" Max "tag" ]) ] }

                operands.Add custOp
                addJoin "cust_agg" [ "id"; "amt"; "tag" ] [ "fk", "id" ] (pick [ Left; Inner ]) None

            let opName = "ev_agg"

            let evOp: Operand =
                { Name = opName
                  Table = "events"
                  Pipeline =
                    [ Filter(Not(IsNull(Col "id")))
                      GroupBy([ "id" ], [ agg "amt" Sum "amt"; agg "tag" Max "tag"; agg "note" Count "note" ]) ] }

            operands.Add evOp
            let k3 = pick [ Left; Inner; Semi; Anti ]
            addJoin opName [ "id"; "amt"; "tag"; "note" ] [ "id", "id" ] k3 None
        else
            let k3 = pick [ Left; Inner; Semi; Anti ]
            addJoin "events" [ "e_seq"; "id"; "tag"; "amt"; "val"; "day"; "note" ] [ "id", "id" ] k3 (Some "e_seq")

    // 4. Optional post-join Filter over _right / _right_2 / _right_3 collisions.
    let collisionFilters =
        [ if List.contains "tag_right" cols then
              Filter(Binary(Ne, Coalesce [ Col "tag_right"; Lit(Str "zq-none") ], Lit(Str "zq-blocked")))
          if List.contains "tag_right_2" cols then
              Filter(Binary(Or, IsNull(Col "tag_right_2"), Binary(Ne, Col "tag_right_2", Lit(Str "zq-delta"))))
          if List.contains "amt_right_2" cols then
              Filter(Binary(Or, IsNull(Col "amt_right_2"), Binary(Ge, Col "amt_right_2", Lit(decCell "-100"))))
          if List.contains "tag_right_3" cols then
              Filter(Binary(Or, IsNull(Col "tag_right_3"), Binary(Ne, Col "tag_right_3", Lit(Str "zq-delta")))) ]

    if not (List.isEmpty collisionFilters) && (profile = RowLevelMultiJoin || flip ()) then
        steps.Add(pick collisionFilters)

    if profile = RowLevelMultiJoin && List.contains "amt_right_2" cols && flip () then
        steps.Add(
            Derive("d_coalesce_amt", Coalesce [ Col "amt_right_2"; Col "amt_right"; Col "amt"; Lit(decCell "0") ])
        )

        cols <- cols @ [ "d_coalesce_amt" ]

    if profile = RowLevelMultiJoin && List.contains "amt_right" cols && flip () then
        steps.Add(Derive("d_add_amt", Binary(Add, Col "amt", Col "amt_right")))
        cols <- cols @ [ "d_add_amt" ]

    // 5. Optional GroupBy with MinGroupSize + optional post-GroupBy Filter / Project.
    let doGroupBy =
        match profile with
        | SafeAggregateFloor
        | RegisteredTemplateFloor -> true
        | RowLevelMultiJoin -> flip ()
        | BoundaryAndTemporal -> below 3 > 0

    if doGroupBy then
        let possibleKeys =
            [ "tag"
              "flag"
              "day"
              if List.contains "tag_right" cols then
                  "tag_right"
              if List.contains "tag_right_2" cols then
                  "tag_right_2" ]

        let keys =
            match below 4 with
            | 0 -> []
            | 1 -> [ pick possibleKeys ]
            | _ ->
                let kA = pick possibleKeys
                let kB = pick possibleKeys
                if kA = kB then [ kA ] else [ kA; kB ]

        // Respect D29 single-query differencing closure when Aggregate grant + floor > 1.
        let aggCol =
            if profile = RegisteredTemplateFloor && List.contains "d_amt" cols then
                "d_amt"
            else
                "amt"

        let aggs =
            match profile with
            | SafeAggregateFloor
            | RegisteredTemplateFloor ->
                // Single classified input column (`aggCol`) so D29 DifferencingRisk allows MinGroupSize > 1,
                // or Count over public `"id"` + agg over `"aggCol"`? Remember `"id"` is RowLevel (`public`)
                // so it is not counted as an Aggregate/Keyed column in `needs`.
                [ agg "g_cnt" Count "id"
                  agg "g_dcnt" CountDistinct "tag"
                  agg "g_sum" Sum aggCol
                  agg "g_mean" Mean "val"
                  agg "g_min" Min "rate"
                  agg "g_max" Max "at" ]
            | RowLevelMultiJoin ->
                let extra =
                    if List.contains "amt_right_2" cols then
                        [ agg "g_r2_sum" Sum "amt_right_2" ]
                    else
                        []

                [ agg "g_cnt" Count "id"
                  agg "g_dcnt" CountDistinct "tag"
                  agg "g_sum" Sum "amt"
                  agg "g_mean" Mean "val"
                  agg "g_min" Min "flag"
                  agg "g_max" Max "flag" ]
                @ extra
            | BoundaryAndTemporal ->
                if flip () then
                    [ agg "g_cnt" Count "id"; agg "g_med" Median "val"; agg "g_sum" Sum "amt" ]
                else
                    [ agg "g_cnt" Count "id"; agg "g_sum" Sum "amt"; agg "g_mean" Mean "val" ]

        steps.Add(GroupBy(keys, aggs))
        cols <- keys @ (aggs |> List.map _.Name)
        tieCols <- keys

        if flip () then
            steps.Add(Filter(Binary(Ge, Col "g_cnt", Lit(Int 1))))

        if profile = RowLevelMultiJoin && flip () then
            let keep =
                (keys |> List.map (fun k -> k, k)) @ [ "g_cnt", "g_cnt"; "g_sum", "g_sum" ]

            steps.Add(Project keep)
            cols <- keys @ [ "g_cnt"; "g_sum" ]

    elif profile = RowLevelMultiJoin && flip () then
        let projected =
            [ for tc in tieCols -> tc, tc ]
            @ [ "tag", "tag"; "amt", "amt" ]
            @ [ if List.contains "tag_right_2" cols then
                    "tag_right_2", "tag_right_2"
                if List.contains "tag_right_3" cols then
                    "tag_right_3", "tag_right_3" ]

        let distinctPairs = projected |> List.distinctBy snd
        steps.Add(Project distinctPairs)
        cols <- distinctPairs |> List.map snd

    // 5b. Optional window (DECISIONS.md D39). After a keyed grouping, ordered by the grouping's keys (total,
    // so it lowers where the dialect computes the function); after a keyless one, over its one row; with no
    // grouping, a rank over ties and nulls, which reads no tie. A window whose order is not total never runs
    // here: left to the suffix, it would read the statement's rows in the engine's order. Only under row-level
    // grants: the SafeAggregate normal form admits no window.
    if (profile = RowLevelMultiJoin || profile = BoundaryAndTemporal) && below 3 = 0 then
        let win partition order fn over name =
            Window
                { PartitionBy = partition
                  OrderBy = order
                  Fn = fn
                  Of = over
                  As = name }

        let dir () = if flip () then Asc else Desc

        let step =
            if doGroupBy && List.contains "g_cnt" cols then
                let keys = cols |> List.filter (fun c -> List.contains c tieCols)

                match keys with
                | [] -> win [] [] RowNumber "g_cnt" "w_fn"
                | _ ->
                    let fn, over =
                        pick
                            [ RowNumber, "g_cnt"
                              Lag, "g_cnt"
                              Lead, "g_sum"
                              CumulSum, "g_sum"
                              RollingSum, "g_sum"
                              CumulMax, "g_cnt"
                              CumulMin, "g_sum" ]

                    if List.length keys > 1 && flip () then
                        win [ List.head keys ] (List.tail keys |> List.map (fun k -> k, dir ())) fn over "w_fn"
                    else
                        win [] (keys |> List.map (fun k -> k, dir ())) fn over "w_fn"
            else
                let fn = pick [ DenseRank; CompetitionRank ]

                let key =
                    match [ "amt"; "day"; "flag"; "fk" ] |> List.filter (fun c -> List.contains c cols) with
                    | [] -> "id"
                    | present -> pick present

                let partition =
                    if List.contains "tag" cols && flip () then
                        [ "tag" ]
                    else
                        []

                win partition [ key, dir () ] fn "id" "w_fn"

        steps.Add step
        cols <- cols @ [ "w_fn" ]

    // 5c. A distinct (DECISIONS.md D45) on every fifth seed, under row-level grants only: the SafeAggregate
    // normal form admits none. Chosen by the seed, not drawn, so the rest of the case is drawn as before. With no
    // grouping, over a projection of columns that repeat and hold nulls, a decimal or an instant among them on
    // some seeds, so whole rows repeat; after a grouping, over its keys and aggregates, a float mean among them,
    // which no dialect lowers. Its rows are unique, so every column orders them totally.
    if (profile = RowLevelMultiJoin || profile = BoundaryAndTemporal) && seed % 5 = 2 then
        if not doGroupBy then
            let wanted =
                List.item
                    ((seed / 5) % 4)
                    [ [ "tag"; "flag" ]
                      [ "day"; "flag"; "fk" ]
                      [ "tag"; "amt" ]
                      [ "fk"; "at_ms"; "tag" ] ]

            let keep =
                match wanted |> List.filter (fun c -> List.contains c cols) with
                | [] -> [ "id" ]
                | present -> present

            steps.Add(Project [ for c in keep -> c, c ])
            cols <- keep

        steps.Add Distinct
        tieCols <- cols

    // 6. Sort + Limit (or intentional UnorderedLimit with Limit >= 1000 so bag equality holds).
    let unorderedOnly = (profile = BoundaryAndTemporal && below 5 = 0)

    let ordered =
        if unorderedOnly then
            steps.Add(Limit(Slot.Lit 1000, Slot.Lit 0))
            false
        else
            let sortCandidates = cols |> List.filter (fun c -> c <> "note")
            let firstKey = pick sortCandidates
            let dir = if flip () then Asc else Desc

            let baseKeys =
                if List.isEmpty tieCols then
                    [ Slot.Lit firstKey, dir ]
                else
                    let restTie =
                        tieCols
                        |> List.filter (fun t -> t <> firstKey)
                        |> List.map (fun t -> Slot.Lit t, Asc)

                    (Slot.Lit firstKey, dir) :: restTie

            steps.Add(Sort baseKeys)
            let lim = pick [ 0; 1; 2; 3; 5; 20; 100 ]
            let off = pick [ 0; 0; 1; 2 ]
            steps.Add(Limit(Slot.Lit lim, Slot.Lit off))
            true

    let bindings: Bindings =
        { Params = Map.ofList [ "p_tag", Str "zq-alpha" ]
          Lists = Map.ofList [ "p_tags", [ Str "zq-alpha"; Str "zq-beta"; Str "zq-gamma" ] ]
          Clock = Some fuzzClock }

    { Seed = seed
      Profile = profile
      Floor = floor
      WithRowPolicies = withRowPolicies
      Mode = mode
      Model = model
      Subject = subject
      Source = "orders"
      Pipeline = List.ofSeq steps
      Operands = List.ofSeq operands
      Bindings = bindings
      Tables = tables
      Ordered = ordered }

/// A second case on every third seed (DECISIONS.md D47): an int sum over the seed's own orders, grouped by
/// a key chosen by the seed, followed by one step that drops a group, cuts the rows, leaves the sum out or
/// reads it again, or by none, then a total order and a page. The unit values pass 32 bits in a group of two
/// or more rows of either sign, so many seeds refuse and every later step must keep the refusal. Chosen by
/// the seed, not drawn, so the seed's first case is drawn as before.
let private wideSumCase (seed: int) : FuzzCase =
    let tables, _ = generateTables (Rng.ofSeed seed)
    let turn = seed / 3

    let follower =
        List.item
            (turn % 12)
            [ "none"
              "filter-sum"
              "filter-count"
              "project"
              "derive-project"
              "min"
              "max"
              "sum"
              "join"
              "regroup"
              "window"
              "distinct" ]

    let keys =
        if follower = "join" then
            [ "fk" ]
        else
            List.item ((turn / 12) % 4) [ [ "fk" ]; [ "tag" ]; [ "flag" ]; [] ]

    let grouped = GroupBy(keys, [ agg "g_units" Sum "units"; agg "g_cnt" Count "id" ])

    let after, cols =
        match follower with
        | "filter-sum" -> [ Filter(Binary(Lt, Col "g_units", Lit(Int 100))) ], keys @ [ "g_units"; "g_cnt" ]
        | "filter-count" -> [ Filter(Binary(Ge, Col "g_cnt", Lit(Int 2))) ], keys @ [ "g_units"; "g_cnt" ]
        | "project" -> [ Project [ for c in keys @ [ "g_cnt" ] -> c, c ] ], keys @ [ "g_cnt" ]
        | "derive-project" ->
            [ Derive("d_many", Binary(Gt, Col "g_units", Lit(Int 100)))
              Project [ for c in keys @ [ "g_cnt"; "d_many" ] -> c, c ] ],
            keys @ [ "g_cnt"; "d_many" ]
        | "min" -> [ GroupBy([], [ agg "m_units" Min "g_units"; agg "m_n" Count "g_cnt" ]) ], [ "m_units"; "m_n" ]
        | "max" -> [ GroupBy([], [ agg "m_units" Max "g_units" ]) ], [ "m_units" ]
        | "sum" -> [ GroupBy([], [ agg "m_units" Sum "g_units" ]) ], [ "m_units" ]
        | "join" -> [ Join(Ref "customers", [ "fk", "id" ], Inner) ], [ "fk"; "g_units"; "g_cnt"; "c_seq" ]
        | "regroup" -> [ GroupBy([ "g_units" ], [ agg "m_n" Count "g_cnt" ]) ], [ "g_units"; "m_n" ]
        | "window" ->
            [ Window
                  { PartitionBy = [ "g_units" ]
                    OrderBy = [ for k in keys @ [ "g_cnt" ] -> k, Asc ]
                    Fn = RowNumber
                    Of = "g_cnt"
                    As = "w_fn" } ],
            keys @ [ "g_units"; "g_cnt"; "w_fn" ]
        | "distinct" -> [ Project [ "g_units", "g_units" ]; Distinct ], [ "g_units" ]
        | _ -> [], keys @ [ "g_units"; "g_cnt" ]

    { Seed = seed
      Profile = RowLevelMultiJoin
      Floor = 1
      WithRowPolicies = false
      Mode = AdmitMode.AdHoc
      Model = buildFuzzModel 1 false
      Subject =
        { Principal = "fuzz_row"
          Attributes = Map.empty
          Grants =
            [ { Classification = "public"
                Level = GrantLevel.RowLevel }
              { Classification = "agg"
                Level = GrantLevel.RowLevel } ] }
      Source = "orders"
      Pipeline =
        grouped :: after
        @ [ Sort [ for c in cols -> Slot.Lit c, Asc ]
            Limit(Slot.Lit(List.item (turn % 4) [ 1; 2; 3; 100 ]), Slot.Lit 0) ]
      Operands = []
      Bindings =
        { Params = Map.empty
          Lists = Map.empty
          Clock = Some fuzzClock }
      Tables = tables
      Ordered = true }

let private encodePipelineJson (pipeline: Transform list) : string =
    Canonical.write Rendering.CrossHost (JArr(pipeline |> List.map DataFrameCodec.encodeTransform))

let private describeCell (c: Cell) : string =
    match c with
    | Int n -> string n
    | Float f -> sprintf "%.17g" f
    | Bool b -> if b then "true" else "false"
    | Str s -> sprintf "%A" s
    | Date d -> sprintf "date(%s)" d
    | Timestamp ts -> sprintf "ts(%s)" ts
    | Decimal d -> sprintf "dec(%s)" d
    | Int64 n -> sprintf "int64(%d)" n
    | Null -> "null"

let private describeStatement (stmt: Statement) : string =
    let ps =
        if List.isEmpty stmt.Parameters then
            "(none)"
        else
            stmt.Parameters
            |> List.map (fun p -> sprintf "%s:%s=%s" p.Marker p.DialectType (describeCell p.Value))
            |> String.concat ", "

    sprintf "%s\n  params: [%s]" stmt.Text ps

let private describeAnswer (res: Result<Table, EvalError>) : string =
    match res with
    | Error e -> sprintf "Error(%A)" e
    | Ok t ->
        let cols =
            t.Schema
            |> List.map (fun f -> sprintf "%s:%A" f.Name f.Type)
            |> String.concat ", "

        let rows =
            [ for i in 0 .. Table.rowCount t - 1 ->
                  t.Columns
                  |> List.map (fun c -> describeCell (Column.cell i c))
                  |> String.concat " | " ]
            |> List.truncate 10
            |> String.concat "\n    "

        sprintf "Ok(schema=[%s], rows=%d)\n    %s" cols (Table.rowCount t) rows

let private evalDialectCase
    (dialect: Dialect)
    (execute: PlacementLaws.Executor)
    (c: FuzzCase)
    (pipeline: Transform list)
    : Result<Lowered * Result<Table, EvalError> * Result<Table, EvalError>, string> =
    match Policy.admitWithMode c.Mode c.Model c.Subject c.Operands (Ref c.Source) pipeline with
    | Error r -> Error(sprintf "Policy.admitWithMode refused: %s" (Policy.describe r))
    | Ok admitted ->
        let pCase: PlacementCase =
            { Model = c.Model
              Source = Ref c.Source
              Pipeline = admitted.Pipeline
              Operands = admitted.Operands
              Bindings = c.Bindings
              Tables = c.Tables }

        let expected = PlacementLaws.reference pCase

        match FoldSplit.lower admitted dialect c.Bindings with
        | Error r -> Error(sprintf "FoldSplit.lower refused: %s" (Refusal.describe r))
        | Ok lowered ->
            match PlacementLaws.placed execute pCase lowered with
            | PlacementLaws.Unreadable err ->
                Error(
                    sprintf
                        "Statement.toTable unreadable: %s\nSQL: %s"
                        (ColumnCodec.errorString err)
                        (describeStatement lowered.Statement)
                )
            | PlacementLaws.Answered actual ->
                if Kit.agrees c.Ordered actual expected then
                    Ok(lowered, expected, actual)
                else
                    Error(
                        sprintf
                            "PARITY MISMATCH (%s)\n  expected(DataFrame): %s\n  actual(%s): %s\n  boundary: %A\n  SQL:\n%s"
                            dialect.Name
                            (describeAnswer expected)
                            dialect.Name
                            (describeAnswer actual)
                            lowered.Split.Boundary
                            (describeStatement lowered.Statement)
                    )

/// Delta-minimize a failing pipeline while preserving Policy admission and the same parity failure.
let private minimizePipeline (dialect: Dialect) (execute: PlacementLaws.Executor) (c: FuzzCase) : Transform list =
    let stillFails (candidate: Transform list) : bool =
        match Policy.admitWithMode c.Mode c.Model c.Subject c.Operands (Ref c.Source) candidate with
        | Error _ -> false
        | Ok _ ->
            match evalDialectCase dialect execute c candidate with
            | Ok _ -> false
            | Error _ -> true

    let rec pass (steps: Transform list) (idx: int) =
        if idx >= List.length steps then
            steps
        else
            let without =
                steps |> List.indexed |> List.filter (fun (i, _) -> i <> idx) |> List.map snd

            if stillFails without then
                pass without idx
            else
                pass steps (idx + 1)

    let rec fixpoint (steps: Transform list) =
        let next = pass steps 0

        if List.length next < List.length steps then
            fixpoint next
        else
            next

    fixpoint c.Pipeline

let private failWithFuzzDiagnostics
    (dialect: Dialect)
    (execute: PlacementLaws.Executor)
    (c: FuzzCase)
    (reason: string)
    =
    let minimal = minimizePipeline dialect execute c

    let minimalDetail =
        match evalDialectCase dialect execute c minimal with
        | Ok _ -> "(minimal passed unexpectedly)"
        | Error detail -> detail

    let ordersPreview =
        c.Tables
        |> Map.tryFind c.Source
        |> Option.map (fun t -> describeAnswer (Ok t))
        |> Option.defaultValue "(missing)"

    let sqlInfo =
        match Policy.admitWithMode c.Mode c.Model c.Subject c.Operands (Ref c.Source) minimal with
        | Ok adm ->
            match FoldSplit.lower adm dialect c.Bindings with
            | Ok l -> describeStatement l.Statement
            | Error r -> sprintf "lower error: %s" (Refusal.describe r)
        | Error r -> sprintf "policy error: %s" (Policy.describe r)

    let operandsText =
        if List.isEmpty c.Operands then
            "[]"
        else
            c.Operands
            |> List.map (fun o -> sprintf "%s(%s)=%s" o.Name o.Table (encodePipelineJson o.Pipeline))
            |> String.concat "; "

    let msg =
        sprintf
            "Fuzz seed FAILED (reproduce with %s=%d)\n  profile: %A, mode: %A, floor: %d, rowPolicies: %b, ordered: %b\n  minimal reproducible pipeline JSON: %s\n  original pipeline JSON: %s\n  operands: %s\n  source table (%s): %s\n  dialect (%s) SQL:\n%s\n  minimal detail: %s\n  original detail: %s"
            singleSeedEnvVar
            c.Seed
            c.Profile
            c.Mode
            c.Floor
            c.WithRowPolicies
            c.Ordered
            (encodePipelineJson minimal)
            (encodePipelineJson c.Pipeline)
            operandsText
            c.Source
            ordersPreview
            dialect.Name
            sqlInfo
            minimalDetail
            reason

    printfn "%s" msg
    failtest msg

let private assertCaseParity (dialect: Dialect) (execute: PlacementLaws.Executor) (c: FuzzCase) =
    match evalDialectCase dialect execute c c.Pipeline with
    | Error reason -> failWithFuzzDiagnostics dialect execute c reason
    | Ok(lowered, expected, _) ->
        match PlacementLaws.requestTextIn dialect c.Model lowered.Statement with
        | Some why ->
            failWithFuzzDiagnostics dialect execute c (sprintf "requestTextIn violated (%s): %s" dialect.Name why)
        | None -> ()

        match evalDialectCase ReferenceDialect.dialect ReferenceDialect.execute c c.Pipeline with
        | Error refReason -> failWithFuzzDiagnostics ReferenceDialect.dialect ReferenceDialect.execute c refReason
        | Ok(_, _, refActual) ->
            if not (Kit.agrees c.Ordered refActual expected) then
                failWithFuzzDiagnostics
                    ReferenceDialect.dialect
                    ReferenceDialect.execute
                    c
                    "ReferenceDialect disagreed with DataFrame"

let private runLiveDialectFuzz (dialect: Dialect) (host: Host) (cases: FuzzCase list) =
    let execLive: PlacementLaws.Executor =
        fun stmt _ ->
            match host.Execute stmt with
            | Ok rows -> Ok rows
            | Error(HostFailure.Refused e) -> Error e
            | Error(HostFailure.Failed detail) -> Error(EvalError.TypeError detail)

    for c in cases do
        match host.Seed(PlacementLaws.physicalTables c.Model c.Tables) with
        | Error e -> failtestf "seed %d: %s seed failed: %s" c.Seed dialect.Name e
        | Ok() -> assertCaseParity dialect execLive c

// ---- reads above a row cap (Phase 103, DECISIONS.md D36) ----

/// A fuzz case moved above its row cap: the model's ceiling lowered to two or three rows, under the
/// source's six to nine, the closing limit replaced by one within it (now and then past an offset), and on
/// every other seed a filter that does not lower placed first, so every step is left after the split; on
/// every fourth, that filter and the closing limit alone.
let private cappedVariant (c: FuzzCase) : FuzzCase =
    let cap = 2 + c.Seed % 2

    let model =
        { c.Model with
            Children =
                c.Model.Children
                |> List.map (fun n ->
                    match n.Kind with
                    | NodeKind.Limit l ->
                        { n with
                            Kind = NodeKind.Limit { l with MaxRows = cap } }
                    | _ -> n) }

    // Every fourth seed keeps none of the case's own steps, so the steps left work row by row.
    let body =
        match List.rev c.Pipeline with
        | _ when c.Seed % 4 = 0 -> []
        | Limit _ :: rest -> List.rev rest
        | _ -> c.Pipeline

    let leading =
        if c.Seed % 2 = 0 then
            [ Filter(Binary(Ne, ApplyFn(Lower, [ Col "tag" ]), Lit(Str "zq-none"))) ]
        else
            []

    let close =
        Limit(Slot.Lit(1 + (c.Seed / 2) % 2), Slot.Lit(if c.Seed % 5 = 0 then 1 else 0))

    { c with
        Model = model
        Pipeline = leading @ body @ [ close ] }

/// The cut law's verdict on a capped case through `dialect` and `execute`, or why it was not admitted.
let private cappedVerdict
    (dialect: Dialect)
    (execute: PlacementLaws.Executor)
    (c: FuzzCase)
    : Result<PlacementLaws.CutVerdict, string> =
    match Policy.admitWithMode c.Mode c.Model c.Subject c.Operands (Ref c.Source) c.Pipeline with
    | Error r -> Error(Policy.describe r)
    | Ok admitted ->
        let pCase: PlacementCase =
            { Model = c.Model
              Source = Ref c.Source
              Pipeline = admitted.Pipeline
              Operands = admitted.Operands
              Bindings = c.Bindings
              Tables = c.Tables }

        match FoldSplit.lower admitted dialect c.Bindings with
        | Error r -> Error(Refusal.describe r)
        | Ok lowered ->
            match execute lowered.Statement (PlacementLaws.physicalTables c.Model c.Tables) with
            | Error e when PlacementLaws.reference pCase = Error e -> Ok PlacementLaws.CutVerdict.Agreed
            | Error e -> Ok(PlacementLaws.CutVerdict.Broken(sprintf "the engine refused %A; the reference did not" e))
            | Ok rows ->
                let resolve (name: string) =
                    match Map.tryFind name c.Tables with
                    | Some t -> Ok t
                    | None -> Error(UnresolvedSource name)

                Ok(
                    PlacementLaws.cutVerdict
                        pCase
                        lowered
                        (List.length rows)
                        (FoldSplit.answer lowered resolve c.Bindings rows)
                )

/// Every capped case through `dialect`: fails on the first `Broken` verdict, and answers how many
/// were agreed, trimmed and refused, and how many the policy did not admit.
let private runCapped (dialect: Dialect) (execute: FuzzCase -> PlacementLaws.Executor) (cases: FuzzCase list) =
    let tally = System.Collections.Generic.Dictionary<string, int>()

    let bump k =
        tally[k] <-
            (match tally.TryGetValue k with
             | true, n -> n + 1
             | _ -> 1)

    for c in cases do
        match cappedVerdict dialect (execute c) c with
        | Error _ -> bump "not admitted"
        | Ok PlacementLaws.CutVerdict.Agreed -> bump "agreed"
        | Ok PlacementLaws.CutVerdict.Trimmed -> bump "trimmed"
        | Ok(PlacementLaws.CutVerdict.Refused _) -> bump "refused"
        | Ok(PlacementLaws.CutVerdict.Broken why) ->
            failtestf
                "capped fuzz seed %d (%s) answered over a cut set of rows (reproduce with %s=%d): %s\n  pipeline: %s"
                c.Seed
                dialect.Name
                singleSeedEnvVar
                c.Seed
                why
                (encodePipelineJson c.Pipeline)

    [ "agreed"; "trimmed"; "refused"; "not admitted" ]
    |> List.map (fun k ->
        k,
        (match tally.TryGetValue k with
         | true, n -> n
         | _ -> 0))

/// The capped cases against a live host, each seeded before it runs.
let private runLiveCapped (dialect: Dialect) (host: Host) (cases: FuzzCase list) =
    let execLive (c: FuzzCase) : PlacementLaws.Executor =
        match host.Seed(PlacementLaws.physicalTables c.Model c.Tables) with
        | Error e -> failtestf "seed %d: %s seed failed: %s" c.Seed dialect.Name e
        | Ok() ->
            fun stmt _ ->
                match host.Execute stmt with
                | Ok rows -> Ok rows
                | Error(HostFailure.Refused e) -> Error e
                | Error(HostFailure.Failed detail) -> Error(EvalError.TypeError detail)

    runCapped dialect execLive (cases |> List.map cappedVariant)

let private hasRightSuffix (suffix: string) (pipeline: Transform list) : bool =
    let text = encodePipelineJson pipeline
    text.Contains suffix

let private hasStep (pred: Transform -> bool) (c: FuzzCase) : bool = c.Pipeline |> List.exists pred

/// Whether the reference refuses a case for an int sum past 32 bits (DECISIONS.md D47).
let private reachesWideIntSum (c: FuzzCase) : bool =
    match Policy.admitWithMode c.Mode c.Model c.Subject c.Operands (Ref c.Source) c.Pipeline with
    | Error _ -> false
    | Ok admitted ->
        match
            PlacementLaws.reference
                { Model = c.Model
                  Source = Ref c.Source
                  Pipeline = admitted.Pipeline
                  Operands = admitted.Operands
                  Bindings = c.Bindings
                  Tables = c.Tables }
        with
        | Error(OverflowError why) -> why.StartsWith "sum overflowed int32"
        | _ -> false

[<Tests>]
let tests =
    let seeds = parseSeedSelection ()

    let cases =
        seeds
        |> List.collect (fun seed -> generateCase seed :: (if seed % 3 = 1 then [ wideSumCase seed ] else []))

    testList
        "differential fuzzing"
        [ testCase
              "seeded cases reach multi-way _right_2/_right_3 collisions, MinGroupSize, boundary decimals, temporal ops, Cast, Quotient, Derive, GroupBy, Window, Distinct, Sort and Limit"
          <| fun _ ->
              if cases.Length > 1 then
                  let hasMultiJoin2 =
                      cases |> List.exists (fun c -> hasRightSuffix "_right_2" c.Pipeline)

                  let hasMultiJoin3 =
                      cases |> List.exists (fun c -> hasRightSuffix "_right_3" c.Pipeline)

                  let hasFloor = cases |> List.exists (fun c -> c.Floor > 1)
                  let hasRowPolicies = cases |> List.exists _.WithRowPolicies
                  let hasGroupedOp = cases |> List.exists (fun c -> not (List.isEmpty c.Operands))

                  let hasDerive =
                      cases
                      |> List.exists (
                          hasStep (function
                              | Derive _ -> true
                              | _ -> false)
                      )

                  let hasGroupBy =
                      cases
                      |> List.exists (
                          hasStep (function
                              | GroupBy _ -> true
                              | _ -> false)
                      )

                  let hasSort =
                      cases
                      |> List.exists (
                          hasStep (function
                              | Sort _ -> true
                              | _ -> false)
                      )

                  let hasLimit =
                      cases
                      |> List.exists (
                          hasStep (function
                              | Limit _ -> true
                              | _ -> false)
                      )

                  let hasWindow =
                      cases
                      |> List.exists (
                          hasStep (function
                              | Window _ -> true
                              | _ -> false)
                      )

                  let hasDistinct =
                      cases
                      |> List.exists (
                          hasStep (function
                              | Distinct -> true
                              | _ -> false)
                      )

                  let jsonAll =
                      cases |> List.map (fun c -> encodePipelineJson c.Pipeline) |> String.concat "\n"

                  Expect.isTrue hasMultiJoin2 "generator exercises _right_2 collisions"
                  Expect.isTrue hasMultiJoin3 "generator exercises _right_3 collisions"
                  Expect.isTrue hasFloor "generator exercises MinGroupSize > 1"
                  Expect.isTrue hasRowPolicies "generator exercises joined RowPolicy predicates"
                  Expect.isTrue hasGroupedOp "generator exercises grouped operands"
                  Expect.isTrue hasDerive "generator exercises Derive"
                  Expect.isTrue hasGroupBy "generator exercises GroupBy"
                  Expect.isTrue hasSort "generator exercises Sort"
                  Expect.isTrue hasLimit "generator exercises Limit"
                  Expect.isTrue hasWindow "generator exercises Window"
                  Expect.isTrue hasDistinct "generator exercises Distinct (D45)"

                  let wide = cases |> List.filter reachesWideIntSum |> List.length
                  printfn "differential fuzz: %d of %d case(s) reach an int sum past 32 bits (D47)" wide cases.Length
                  Expect.isGreaterThan wide 0 "generator reaches an int sum past 32 bits (D47)"
                  Expect.stringContains jsonAll "datePart" "generator exercises DatePart"
                  Expect.stringContains jsonAll "dateDiffDays" "generator exercises DateDiffDays"
                  Expect.stringContains jsonAll "dateTrunc" "generator exercises DateTrunc (D42)"
                  Expect.stringContains jsonAll "\"$type\":\"cast\"" "generator exercises Cast"
                  Expect.stringContains jsonAll "\"$type\":\"quotient\"" "generator exercises Quotient (D41)"

          testCase
              "offline differential parity: DataFrame.evalPipeline == ReferenceDialect == SqlServer/PostgreSql lowering"
          <| fun _ ->
              let execInMem (c: FuzzCase) : PlacementLaws.Executor =
                  fun stmt _ -> ReferenceDialect.execute stmt (PlacementLaws.physicalTables c.Model c.Tables)

              for c in cases do
                  let exec = execInMem c
                  assertCaseParity ReferenceDialect.dialect exec c
                  assertCaseParity SqlServer.dialect exec c
                  assertCaseParity PostgreSql.dialect exec c

              printfn
                  "differential fuzz (offline): %d seed(s) agreed across DataFrame, ReferenceDialect, SqlServer lowering, and PostgreSql lowering"
                  cases.Length

          testCase "differential parity against in-process DuckDB over the cases that carry a distinct (D45)"
          <| fun _ ->
              let withDistinct =
                  cases
                  |> List.filter (
                      hasStep (function
                          | Distinct -> true
                          | _ -> false)
                  )

              DuckDbTests.withInMemoryDb (fun conn ->
                  runLiveDialectFuzz DuckDb.dialect (DuckDbTests.duckDbHost conn) withDistinct)

              printfn "differential fuzz (distinct, duckdb, in process): %d seed(s) agreed" withDistinct.Length

          testCase "capped differential: above its row cap, a case is answered as the reference, trimmed, or refused"
          <| fun _ ->
              let capped = cases |> List.map cappedVariant

              let execInMem (c: FuzzCase) : PlacementLaws.Executor =
                  fun stmt _ -> ReferenceDialect.execute stmt (PlacementLaws.physicalTables c.Model c.Tables)

              for dialect in
                  [ ReferenceDialect.dialect
                    SqlServer.dialect
                    PostgreSql.dialect
                    DuckDb.dialect ] do
                  let counts = runCapped dialect execInMem capped
                  printfn "differential fuzz (capped, %s lowering, in memory): %A" dialect.Name counts

                  if cases.Length > 1 then
                      for k in [ "agreed"; "trimmed"; "refused" ] do
                          Expect.isGreaterThan
                              (List.find (fst >> (=) k) counts |> snd)
                              0
                              (sprintf "%s: reached %s" dialect.Name k)

          testCase "capped differential against in-process DuckDB: answered as the reference, trimmed, or refused"
          <| fun _ ->
              DuckDbTests.withInMemoryDb (fun conn ->
                  let counts = runLiveCapped DuckDb.dialect (DuckDbTests.duckDbHost conn) cases
                  printfn "differential fuzz (capped, duckdb, in process): %A" counts)

          testCase
              "pin: seed 750123's capped variant, whose unordered closing limit runs over a lowered window's order, holds the cut law in-process DuckDB"
          <| fun _ ->
              // Beyond the default seed count: DuckDB returns the windowed statement's rows in its window
              // order, so the unordered limit keeps other rows than the reference does (D36, amended).
              DuckDbTests.withInMemoryDb (fun conn ->
                  let counts =
                      runLiveCapped DuckDb.dialect (DuckDbTests.duckDbHost conn) [ generateCase 750123 ]

                  Expect.equal (List.find (fst >> (=) "agreed") counts |> snd) 1 "answered, nothing cut")

          testCase "pins: timestamps compared as instants, an instant's day lowered, and the diagnostic shrinker"
          <| fun _ ->
              // Pin 1 (seed 750163; DECISIONS.md D31.4, closed by D42): the reference compares two timestamps as
              // instants, so the generator mixes a whole second with a fraction of the same second.
              let wholeSec = Timestamp "2026-06-02T09:30:15Z"
              let subSec = Timestamp "2026-06-02T09:30:15.123Z"
              let schema = [ Field.create "at_ms" (TimestampType TimeUnit.Milliseconds) ]

              Expect.equal
                  (DataFrame.evalExprInRow Map.empty schema [ wholeSec ] (Binary(Ge, Col "at_ms", Lit subSec)))
                  (Ok(Bool false))
                  "a whole second is before a fraction of it"

              // Pin 2 (D27.8, closed by D42): an instant's day lowers, and answers as the reference.
              let castCase = generateCase baseSeed

              let castPipe =
                  [ Derive("d_day", Cast(DateType, Col "at")); Limit(Slot.Lit 5, Slot.Lit 0) ]

              match Policy.admitWithMode castCase.Mode castCase.Model castCase.Subject [] (Ref "orders") castPipe with
              | Error r -> failtestf "cast policy refused: %s" (Policy.describe r)
              | Ok adm ->
                  match FoldSplit.lower adm SqlServer.dialect Bindings.none with
                  | Error r -> failtestf "cast lower refused: %s" (Refusal.describe r)
                  | Ok l ->
                      // The closing limit is unordered, so it runs locally (D36); the cast lowers before it.
                      Expect.equal l.Split.Boundary (Some(Refusal.UnorderedLimit 2)) "Cast(DateType, Timestamp) lowers"

              // Pin 3: delta-minimizer + failure diagnostics contract (prints seed, minimal pipeline JSON, SQL).
              let bugCase = generateCase (baseSeed + 4)

              let faultyExec: PlacementLaws.Executor =
                  fun stmt tables ->
                      match ReferenceDialect.execute stmt tables with
                      | Ok rows ->
                          Ok(
                              rows
                              |> List.map (
                                  List.map (function
                                      | Bool b -> Bool(not b)
                                      | cell -> cell)
                              )
                          )
                      | Error e -> Error e

              let minPipe = minimizePipeline ReferenceDialect.dialect faultyExec bugCase

              Expect.isLessThanOrEqual
                  (List.length minPipe)
                  (List.length bugCase.Pipeline)
                  "minimizer shrinks or preserves pipeline"

              Expect.isNonEmpty (encodePipelineJson minPipe) "minimal reproducible pipeline JSON encodes"

              // Pin 4 (DECISIONS.md D8/D11 Pin.FloatSummationOrder, observed on fuzz seed 750246):
              // `Mean` over wide-range boundary decimals (`1e8` + `1e-10`) lowers to `AVG(CAST(x AS float))`,
              // whose last-ULP IEEE-754 float sum depends on row arrival/join order. Exact decimal parity is
              // asserted via `Sum` / `Min` / `Max` while `Mean` uses dyadic float inputs in general fuzzing.
              let wideDecimals =
                  [ for _ in 1..4 -> Decimal "99999999.9999999999" ]
                  @ [ for _ in 1..4 -> Decimal "12345.6789012345" ]
                  @ [ Decimal "0.5" ]

              Expect.notEqual
                  (DataFrame.aggregateCells Mean DecimalType wideDecimals)
                  (DataFrame.aggregateCells Mean DecimalType (List.rev wideDecimals))
                  "wide-range Mean depends on row summation order"

          (match Environment.GetEnvironmentVariable SqlServerTests.serverVariable with
           | null
           | "" ->
               printfn
                   "differential fuzz (sqlserver): PENDING — no server configured; set %s to arm it"
                   SqlServerTests.serverVariable

               ptestCase
                   (sprintf
                       "PENDING: differential fuzzing against live SQL Server (set %s to arm it)"
                       SqlServerTests.serverVariable)
                   ignore
           | connectionString ->
               testCase "live SQL Server parity across deterministic fuzz seeds"
               <| fun _ ->
                   SqlServerTests.withDatabase "fuaran_db_fuzz_" connectionString (fun conn ->
                       let version, collation = SqlServerTests.describeEngine conn
                       let host = SqlServerTests.sqlHost conn

                       printfn
                           "differential fuzz (sqlserver): ARMED — %d seed(s) on %s (collation %s)"
                           cases.Length
                           version
                           collation

                       runLiveDialectFuzz SqlServer.dialect host cases

                       printfn "differential fuzz (capped, sqlserver): %A" (runLiveCapped SqlServer.dialect host cases)))

          (match Environment.GetEnvironmentVariable PostgreSqlTests.serverVariable with
           | null
           | "" ->
               printfn
                   "differential fuzz (postgresql): PENDING — no server configured; set %s to arm it"
                   PostgreSqlTests.serverVariable

               ptestCase
                   (sprintf
                       "PENDING: differential fuzzing against live PostgreSQL (set %s to arm it)"
                       PostgreSqlTests.serverVariable)
                   ignore
           | connectionString ->
               testCase "live PostgreSQL parity across deterministic fuzz seeds"
               <| fun _ ->
                   PostgreSqlTests.withDatabase "fuaran_db_fuzz_" false connectionString (fun conn ->
                       let version, collation = PostgreSqlTests.describeEngine conn
                       let host = PostgreSqlTests.pgHost conn

                       printfn
                           "differential fuzz (postgresql): ARMED — %d seed(s) on %s (collation %s)"
                           cases.Length
                           version
                           collation

                       runLiveDialectFuzz PostgreSql.dialect host cases

                       printfn
                           "differential fuzz (capped, postgresql): %A"
                           (runLiveCapped PostgreSql.dialect host cases))) ]
