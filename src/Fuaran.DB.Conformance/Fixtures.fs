namespace Fuaran.DB.Conformance

open Fuaran.Core
open Fuaran.Compute
open Fuaran.DB
open Fuaran.DB.Provider

/// A difference between an engine and the reference that a fixture may show, with the answers it
/// predicts (DECISIONS.md D8). A fixture whose answer differs from the reference is DIFFERING AS
/// PINNED only when it equals one of the answers a pin it declares predicts; any other difference is
/// unexpected. A pin is checkable, never a waiver.
[<RequireQualifiedAccess>]
type Pin =
    /// Strings compared, grouped and ordered under a case-insensitive collation. Predicts the
    /// reference over the fixture with every string of the seed and the bindings in lower case.
    | CaseInsensitiveCollation
    /// A float sum or mean added up in the engine's order. Predicts the reference over every
    /// permutation of the source table's rows (a source of at most seven rows).
    | FloatSummationOrder
    /// Strings compared and ordered by Unicode code point, where the reference compares UTF-16 code
    /// units: the two part only where a character beyond the Basic Multilingual Plane meets one in
    /// U+E000 to U+FFFF. Predicts the reference over the fixture with every string of the seed and the
    /// bindings re-encoded so that code-unit order is code-point order (DECISIONS.md D11.3); a fixture
    /// declaring it answers no string, since the re-encoded strings are not the engine's.
    | CodePointOrder

/// One fixture: a pipeline over a table of the seed, what it is evaluated under, and what it is there
/// to show.
type Fixture =
    {
        /// A stable id, the emitted file's name.
        Id: string
        /// What the fixture is there to show.
        Description: string
        /// The source table's model name.
        Source: string
        /// The pipeline as written. Every pipeline ends in a `Limit` within the seed's row ceiling,
        /// as the policy requires of any pipeline that lowers.
        Pipeline: Transform list
        /// What it is evaluated under.
        Bindings: Bindings
        /// Whether the answer's row order is part of it: true only for a pipeline ending in a page
        /// whose sort keys are unique over the rows it keeps. Otherwise rows compare as a bag.
        Ordered: bool
        /// The differences the fixture may show.
        Pins: Pin list
        /// The construct the fixture exists to reach, where it exists to reach one: a dialect that
        /// refuses it places the boundary there.
        Reaches: Construct option
        /// The grouped operands its joins name (DECISIONS.md D16), each over a table of the seed.
        Operands: Operand list
    }

/// The seed and the fixtures: the stated subset a dialect is certified on (`validator:Fuaran.DB.Conformance`).
[<RequireQualifiedAccess>]
module Fixtures =

    let private column (id: string) (name: string) (physical: string) (ty: ColumnType) : ModelNode =
        { Id = id
          Kind = NodeKind.Column(ColumnSpec.create name physical ty "public")
          Children = [] }

    let private table (id: string) (name: string) (physical: string) (columns: ModelNode list) : ModelNode =
        { Id = id
          Kind = NodeKind.Table { Name = name; Physical = physical }
          Children = columns }

    /// `t` with a key named `name` declared over its columns `columnIds` (DECISIONS.md D34).
    let private keyed (name: string) (columnIds: string list) (t: ModelNode) : ModelNode =
        { t with
            Children =
                t.Children
                @ [ { Id = "k:" + name
                      Kind = NodeKind.Key({ Name = name; ColumnIds = columnIds }: KeySpec)
                      Children = [] } ] }

    /// The seed's row ceiling, and the bound every fixture that does not end in a page ends with.
    let ceiling = 100

    /// The seed schema: ten tables whose physical identifiers differ from their model names, a column
    /// of every type the columnar model has (in `orders`, and the 64-bit integer in `wide`), one
    /// physical identifier carrying a closing bracket, two declared relations, two declared keys, and
    /// a limit that admits every fixture.
    let model: ModelNode =
        { Id = "m:conformance"
          Kind =
            NodeKind.Model
                { Name = "conformance"
                  Classifications = [ "public" ]
                  Recordable = [] }
          Children =
            [ { Id = "s:conformance"
                Kind =
                  NodeKind.Source
                      { Name = "conformance"
                        Fingerprint = None }
                Children =
                  [ table
                        "t:orders"
                        "orders"
                        "CK_ORDER"
                        [ column "c:o:id" "id" "ORD_ID" IntType
                          column "c:o:cust" "cust" "ORD_CUST" IntType
                          column "c:o:qty" "qty" "ORD_QTY" IntType
                          column "c:o:price" "price" "ORD_PRICE" FloatType
                          column "c:o:amount" "amount" "ORD_AMOUNT" DecimalType
                          column "c:o:channel" "channel" "ORD_CHANNEL" StringType
                          column "c:o:flag" "flag" "ORD_FLAG" BoolType
                          column "c:o:day" "day" "ORD_DAY" DateType
                          column "c:o:at" "at" "ORD_AT" (TimestampType TimeUnit.Seconds)
                          column "c:o:note" "note" "ORD_NOTE]X" StringType ]
                    table
                        "t:customers"
                        "customers"
                        "CK_CUSTOMER"
                        [ column "c:c:id" "id" "CUST_ID" IntType
                          column "c:c:name" "name" "CUST_NAME" StringType
                          column "c:c:tier" "tier" "CUST_TIER" IntType ]
                    table
                        "t:points"
                        "points"
                        "CK_POINTS"
                        [ column "c:p:id" "id" "PT_ID" IntType
                          column "c:p:pts" "pts" "PT_VALUE" IntType ]
                    table
                        "t:readings"
                        "readings"
                        "CK_READING"
                        [ column "c:r:id" "id" "RD_ID" IntType
                          column "c:r:w" "w" "RD_VALUE" FloatType ]
                    table
                        "t:words"
                        "words"
                        "CK_WORD"
                        [ column "c:w:id" "id" "WD_ID" IntType
                          column "c:w:text" "text" "WD_TEXT" StringType ]
                    // The windows' table (DECISIONS.md D39): keyed by `id`, so a window ordered by it
                    // within any partition is total.
                    keyed
                        "series"
                        [ "c:s:id" ]
                        (table
                            "t:series"
                            "series"
                            "CK_SERIES"
                            [ column "c:s:id" "id" "SR_ID" IntType
                              column "c:s:grp" "grp" "SR_GROUP" IntType
                              column "c:s:k" "k" "SR_RANK_KEY" IntType
                              column "c:s:v" "v" "SR_VALUE" IntType
                              column "c:s:amt" "amt" "SR_AMOUNT" DecimalType
                              column "c:s:day" "day" "SR_DAY" DateType
                              column "c:s:label" "label" "SR_LABEL" StringType
                              column "c:s:at" "at" "SR_AT" (TimestampType TimeUnit.Milliseconds) ])
                    // The quotients' table (DECISIONS.md D41): decimal and int operands whose quotients
                    // sit on ties at the fixtures' scales, with negatives, zero and null divisors.
                    table
                        "t:ratios"
                        "ratios"
                        "CK_RATIO"
                        [ column "c:q:id" "id" "RT_ID" IntType
                          column "c:q:num" "num" "RT_NUM" DecimalType
                          column "c:q:den" "den" "RT_DEN" DecimalType
                          column "c:q:k" "k" "RT_K" IntType
                          column "c:q:j" "j" "RT_J" IntType ]
                    // The calendar's table (DECISIONS.md D42): days and instants on the boundaries a
                    // truncation or an instant's day can cross.
                    table
                        "t:calendar"
                        "calendar"
                        "CK_CALENDAR"
                        [ column "c:k:id" "id" "CAL_ID" IntType
                          column "c:k:day" "day" "CAL_DAY" DateType
                          column "c:k:at" "at" "CAL_AT" (TimestampType TimeUnit.Seconds)
                          column "c:k:at_ms" "at_ms" "CAL_AT_MS" (TimestampType TimeUnit.Milliseconds) ]
                    // The 64-bit integers' tables (DECISIONS.md D46): values past the 32-bit range and
                    // past 2^53, of both signs, the two extremes and a null, an int column holding a
                    // value one of them holds too, and a keyed table a declared relation reaches.
                    table
                        "t:wide"
                        "wide"
                        "CK_WIDE"
                        [ column "c:i:id" "id" "WI_ID" IntType
                          column "c:i:big" "big" "WI_BIG" Int64Type
                          column "c:i:grp" "grp" "WI_GROUP" IntType
                          column "c:i:ref" "ref" "WI_REF" Int64Type
                          column "c:i:small" "small" "WI_SMALL" IntType
                          column "c:i:amt" "amt" "WI_AMOUNT" DecimalType
                          column "c:i:w" "w" "WI_WEIGHT" FloatType ]
                    keyed
                        "anchors"
                        [ "c:a:key" ]
                        (table
                            "t:anchors"
                            "anchors"
                            "CK_ANCHOR"
                            [ column "c:a:key" "key" "AN_KEY" Int64Type
                              column "c:a:label" "label" "AN_LABEL" StringType
                              column "c:a:n" "n" "AN_N" IntType ])
                    // The int sums' tables (DECISIONS.md D47): groups whose int sum passes 32 bits beside
                    // groups whose sum does not, and a table a declared relation reaches from a group key.
                    table
                        "t:tallies"
                        "tallies"
                        "CK_TALLY"
                        [ column "c:t:id" "id" "TL_ID" IntType
                          column "c:t:g" "g" "TL_GROUP" IntType
                          column "c:t:v" "v" "TL_VALUE" IntType ]
                    table
                        "t:swings"
                        "swings"
                        "CK_SWING"
                        [ column "c:w2:id" "id" "SW_ID" IntType
                          column "c:w2:g" "g" "SW_GROUP" IntType
                          column "c:w2:v" "v" "SW_VALUE" IntType ]
                    table
                        "t:spans"
                        "spans"
                        "CK_SPAN"
                        [ column "c:sp:id" "id" "SP_ID" IntType
                          column "c:sp:g" "g" "SP_GROUP" IntType
                          column "c:sp:v" "v" "SP_VALUE" IntType ]
                    table
                        "t:bands"
                        "bands"
                        "CK_BAND"
                        [ column "c:b:id" "id" "BD_ID" IntType
                          column "c:b:label" "label" "BD_LABEL" StringType ] ] }
              { Id = "j:order-customer"
                Kind =
                  NodeKind.Join
                      { Name = "order-customer"
                        Left = "t:orders"
                        Right = "t:customers"
                        On = [ "c:o:cust", "c:c:id" ] }
                Children = [] }
              // A relation on two 64-bit integer keys (DECISIONS.md D46).
              { Id = "j:wide-anchor"
                Kind =
                  NodeKind.Join
                      { Name = "wide-anchor"
                        Left = "t:wide"
                        Right = "t:anchors"
                        On = [ "c:i:ref", "c:a:key" ] }
                Children = [] }
              // A relation from a group key of the int sums' table (DECISIONS.md D47).
              { Id = "j:tally-band"
                Kind =
                  NodeKind.Join
                      { Name = "tally-band"
                        Left = "t:tallies"
                        Right = "t:bands"
                        On = [ "c:t:g", "c:b:id" ] }
                Children = [] }
              { Id = "l:conformance"
                Kind =
                  NodeKind.Limit
                      { Name = "conformance"
                        MaxRows = ceiling
                        MaxJoins = Some 1
                        MaxGroupKeys = Some 2
                        MinGroupSize = None
                        TimeoutSeconds = Some 30 }
                Children = [] } ] }

    /// A table of `(name, type)` columns over `rows`. The seed holds only cells its columns' types
    /// hold, so a refusal is a defect in the seed and throws.
    let internal tableOf (columns: (string * ColumnType) list) (rows: Cell list list) : Table =
        { Schema = columns |> List.map (fun (name, ty) -> Field.create name ty)
          Columns =
            columns
            |> List.mapi (fun j (name, ty) ->
                match Column.ofCells name ty (rows |> List.map (List.item j)) with
                | Ok c -> c
                | Error e -> invalidArg name (ColumnCodec.errorString e)) }

    let private dec (text: string) =
        Cell.decimal text |> Option.defaultValue Null

    /// The seed rows, keyed and named by the model. The strings of `orders.channel` are lower case
    /// and distinct under any collation; `customers.name` holds two names that differ only in case,
    /// read by the collation fixture alone.
    let tables: Map<string, Table> =
        let orders =
            tableOf
                [ "id", IntType
                  "cust", IntType
                  "qty", IntType
                  "price", FloatType
                  "amount", DecimalType
                  "channel", StringType
                  "flag", BoolType
                  "day", DateType
                  "at", (TimestampType TimeUnit.Seconds)
                  "note", StringType ]
                [ [ Int 1
                    Int 1
                    Int 3
                    Float 2.5
                    dec "10.25"
                    Str "web"
                    Bool true
                    Date "2026-06-01"
                    Timestamp "2026-06-01T08:00:00Z"
                    Str " a\t" ]
                  [ Int 2
                    Int 2
                    Int 5
                    Null
                    dec "7.5"
                    Str "store"
                    Bool false
                    Date "2026-06-02"
                    Timestamp "2026-06-02T09:30:00Z"
                    Str "b" ]
                  [ Int 3
                    Int 1
                    Null
                    Float 4.0
                    Null
                    Str "web"
                    Null
                    Date "2026-06-03"
                    Null
                    Null ]
                  [ Int 4
                    Int 3
                    Int 2
                    Float 1.25
                    dec "3.1"
                    Null
                    Bool true
                    Null
                    Timestamp "2026-06-04T00:00:00Z"
                    Str "c\r\n" ]
                  [ Int 5
                    Null
                    Int 7
                    Float 8.0
                    dec "12"
                    Str "phone"
                    Bool false
                    Date "2026-06-02"
                    Timestamp "2026-06-02T23:59:59Z"
                    Str "a" ]
                  [ Int 6
                    Int 4
                    Int 1
                    Null
                    dec "0.05"
                    Str "store"
                    Bool true
                    Date "2026-06-05"
                    Timestamp "2026-06-05T12:00:00Z"
                    Null ]
                  [ Int 7
                    Int 2
                    Int 4
                    Float 3.5
                    dec "2"
                    Str "web"
                    Bool false
                    Date "2026-06-01"
                    Timestamp "2026-06-01T00:00:01Z"
                    Str "d" ]
                  [ Null
                    Int 1
                    Int 6
                    Float 2.0
                    dec "5.5"
                    Str "phone"
                    Null
                    Date "2026-06-03"
                    Timestamp "2026-06-03T06:00:00Z"
                    Str "e" ] ]

        let customers =
            tableOf
                [ "id", IntType; "name", StringType; "tier", IntType ]
                [ [ Int 1; Str "Ann"; Int 1 ]
                  [ Int 2; Str "ann"; Int 2 ]
                  [ Int 3; Str "Bo"; Null ]
                  [ Int 4; Null; Int 1 ]
                  [ Int 5; Str "Cy"; Int 2 ] ]

        let points =
            tableOf
                [ "id", IntType; "pts", IntType ]
                [ [ Int 1; Int 1500000000 ]; [ Int 2; Int 1000000000 ]; [ Int 3; Int 5 ] ]

        // Added left to right, the two ones are lost against 1e16 differently from any other order.
        let readings =
            tableOf
                [ "id", IntType; "w", FloatType ]
                [ [ Int 1; Float 1e16 ]
                  [ Int 2; Float 1.0 ]
                  [ Int 3; Float -1e16 ]
                  [ Int 4; Float 1.0 ] ]

        // A private-use character of the Basic Multilingual Plane, a character beyond it, and two ASCII
        // letters of different case: ordered by code unit, by code point and under a linguistic
        // collation, the four fall in three different orders (DECISIONS.md D11.3).
        let words =
            tableOf
                [ "id", IntType; "text", StringType ]
                [ [ Int 1; Str "" ]
                  [ Int 2; Str "\U0001F600" ]
                  [ Int 3; Str "a" ]
                  [ Int 4; Str "B" ] ]

        // The windows' rows (DECISIONS.md D39): a partition of four, one of two, one keyed by null, and
        // one of a single row; ties and nulls in the order key `k`; nulls leading a partition's values;
        // and labels apart only in case, which a case-folding collation would partition together. The
        // timestamp `at` holds milliseconds, which all three engines hold: two rows of the first partition
        // tie on it, one is null and one is the whole second before the tie (which a comparison of the
        // timestamps' text would place after it), and two of the second are a millisecond apart.
        let series =
            tableOf
                [ "id", IntType
                  "grp", IntType
                  "k", IntType
                  "v", IntType
                  "amt", DecimalType
                  "day", DateType
                  "label", StringType
                  "at", TimestampType TimeUnit.Milliseconds ]
                [ [ Int 1
                    Int 1
                    Int 10
                    Null
                    Null
                    Date "2026-06-02"
                    Str "a"
                    Timestamp "2026-06-01T08:00:00.25Z" ]
                  [ Int 2
                    Int 1
                    Int 10
                    Int 5
                    dec "2.25"
                    Date "2026-06-01"
                    Str "A"
                    Timestamp "2026-06-01T08:00:00.25Z" ]
                  [ Int 3; Int 1; Null; Int 7; dec "1.50"; Null; Str "b"; Null ]
                  [ Int 4
                    Int 1
                    Int 20
                    Int 3
                    dec "-0.75"
                    Date "2026-06-01"
                    Str "a"
                    Timestamp "2026-06-01T08:00:00Z" ]
                  [ Int 5
                    Int 2
                    Int 5
                    Int 9
                    dec "10"
                    Date "2026-06-04"
                    Str "B"
                    Timestamp "2026-06-02T12:00:00.125Z" ]
                  [ Int 6
                    Null
                    Int 30
                    Int 1
                    dec "0.5"
                    Null
                    Null
                    Timestamp "2026-06-01T08:00:00.251Z" ]
                  [ Int 7
                    Null
                    Int 30
                    Null
                    dec "4"
                    Date "2026-06-02"
                    Str "b"
                    Timestamp "2026-05-31T23:59:59.5Z" ]
                  [ Int 8
                    Int 2
                    Null
                    Int 2
                    Null
                    Date "2026-06-05"
                    Str "A"
                    Timestamp "2026-06-02T12:00:00.124Z" ]
                  [ Int 9
                    Int 3
                    Int 1
                    Int 4
                    dec "3.10"
                    Date "2026-06-06"
                    Str "a"
                    Timestamp "2026-06-03T00:00:00Z" ] ]

        // The quotients' rows (DECISIONS.md D41). At two places `num / den` is a tie that rounds down
        // under the half-even mode (0.125) and one that rounds up (0.175), each also negative; a third
        // and two thirds, which no mode ties; a quotient that is exact; zero and null divisors and a null
        // dividend; and a quotient of seventeen integer digits, past what a double holds exactly, yet
        // inside the digits every engine's decimal decodes through. `k / j` ties at no places: 3.5, 2.5
        // and their negatives.
        let ratios =
            tableOf
                [ "id", IntType
                  "num", DecimalType
                  "den", DecimalType
                  "k", IntType
                  "j", IntType ]
                [ [ Int 1; dec "0.25"; dec "2"; Int 7; Int 2 ]
                  [ Int 2; dec "0.35"; dec "2"; Int 5; Int 2 ]
                  [ Int 3; dec "-0.25"; dec "2"; Int -7; Int 2 ]
                  [ Int 4; dec "-0.35"; dec "2"; Int -5; Int 2 ]
                  [ Int 5; dec "1"; dec "3"; Int 1; Int 3 ]
                  [ Int 6; dec "2"; dec "-3"; Int 2; Int -3 ]
                  [ Int 7; dec "1.5"; dec "-0.5"; Int 9; Int 4 ]
                  [ Int 8; dec "5"; dec "0"; Int 4; Int 0 ]
                  [ Int 9; Null; dec "2"; Null; Int 2 ]
                  [ Int 10; dec "7"; Null; Int 7; Null ]
                  [ Int 11; dec "0"; dec "-7"; Int 0; Int -7 ]
                  [ Int 12; dec "1234567890123.4567890123"; dec "0.0001"; Int 2147483647; Int 7 ] ]

        // The calendar's rows (DECISIONS.md D42): a leap day, the last second of a year beside the first,
        // the last millisecond of a quarter, the last second before the epoch (whose day is the one before
        // it, the epoch second rounded down), a Sunday beside the Monday that begins its week, a row of
        // nulls, and a day and an instant in the century before the epoch.
        let calendar =
            tableOf
                [ "id", IntType
                  "day", DateType
                  "at", TimestampType TimeUnit.Seconds
                  "at_ms", TimestampType TimeUnit.Milliseconds ]
                [ [ Int 1
                    Date "2024-02-29"
                    Timestamp "2024-02-29T23:59:59Z"
                    Timestamp "2024-02-29T23:59:59.999Z" ]
                  [ Int 2
                    Date "2025-12-31"
                    Timestamp "2025-12-31T23:59:59Z"
                    Timestamp "2026-01-01T00:00:00Z" ]
                  [ Int 3
                    Date "2026-01-01"
                    Timestamp "2026-01-01T00:00:00Z"
                    Timestamp "2025-12-31T23:59:59.5Z" ]
                  [ Int 4
                    Date "2026-03-31"
                    Timestamp "2026-04-01T00:00:00Z"
                    Timestamp "2026-03-31T23:59:59.999Z" ]
                  [ Int 5
                    Date "1969-12-31"
                    Timestamp "1969-12-31T23:59:59Z"
                    Timestamp "1969-12-31T23:59:59.5Z" ]
                  [ Int 6
                    Date "2026-06-07"
                    Timestamp "2026-06-01T00:00:00Z"
                    Timestamp "2026-06-07T23:59:59.999Z" ]
                  [ Int 7; Null; Null; Null ]
                  [ Int 8
                    Date "2000-02-29"
                    Timestamp "1970-01-01T00:00:00Z"
                    Timestamp "2000-12-31T12:00:00.25Z" ]
                  [ Int 9; Date "1900-03-01"; Timestamp "1899-12-31T12:00:00Z"; Null ] ]

        // The 64-bit integers' rows (DECISIONS.md D46). Group 1 holds the largest value, then 1, then the
        // smallest: its running total leaves 64 bits at the second row though the whole total is 0. The
        // values past 2^53 are an odd one no double holds and its negative, and 2^53 itself; 2^31 and
        // -(2^31 + 1) sit just past the 32-bit range. `small` holds 7 where `big` holds 7 too, and
        // `anchors` holds the key 7, which no int key of the same value matches.
        let wide =
            let max = System.Int64.MaxValue
            let min = System.Int64.MinValue

            tableOf
                [ "id", IntType
                  "big", Int64Type
                  "grp", IntType
                  "ref", Int64Type
                  "small", IntType
                  "amt", DecimalType
                  "w", FloatType ]
                [ [ Int 1; Int64 max; Int 1; Int64 4294967296L; Int 3; dec "1.5"; Float 0.5 ]
                  [ Int 2; Int64 1L; Int 1; Null; Int 7; dec "-2"; Float 1.5 ]
                  [ Int 3; Int64 min; Int 1; Int64 -4294967296L; Null; dec "0"; Null ]
                  [ Int 4
                    Int64 9007199254740993L
                    Int 2
                    Int64 4294967296L
                    Int 5
                    dec "9007199254740992.5"
                    Float 2.5 ]
                  [ Int 5; Int64 -9007199254740993L; Int 2; Int64 7L; Int 7; Null; Float -1.0 ]
                  [ Int 6
                    Int64 2147483648L
                    Int 3
                    Int64 7L
                    Int 2147483647
                    dec "2147483647.5"
                    Float 0.0 ]
                  [ Int 7
                    Int64 -2147483649L
                    Int 3
                    Int64 5000000000L
                    Int -2147483648
                    dec "-3"
                    Float 4.0 ]
                  [ Int 8; Int64 5L; Int 3; Int64 -4294967296L; Int 1; dec "5"; Float 5.0 ]
                  [ Int 9; Null; Int 4; Null; Int 7; dec "1"; Float 1.0 ]
                  [ Int 10
                    Int64 9007199254740992L
                    Int 4
                    Int64 4294967296L
                    Int 7
                    dec "-1"
                    Float 3.0 ]
                  [ Int 11
                    Int64 7L
                    Int 5
                    Int64 9223372036854775807L
                    Int 7
                    dec "7"
                    Float 7.0 ] ]

        let anchors =
            tableOf
                [ "key", Int64Type; "label", StringType; "n", IntType ]
                [ [ Int64 4294967296L; Str "four-g"; Int 1 ]
                  [ Int64 -4294967296L; Str "minus-four-g"; Int 2 ]
                  [ Int64 7L; Str "seven"; Int 3 ]
                  [ Int64 System.Int64.MaxValue; Str "largest"; Int 4 ]
                  [ Int64 System.Int64.MinValue; Str "smallest"; Int 5 ] ]

        let byGroup (rows: (int * int * int) list) =
            tableOf
                [ "id", IntType; "g", IntType; "v", IntType ]
                (rows |> List.map (fun (id, g, v) -> [ Int id; Int g; Int v ]))

        // Group 1 sums to 2,500,000,000, past int32; groups 2, 3 and 4 stay small.
        let tallies =
            byGroup [ 1, 1, 1500000000; 2, 1, 1000000000; 3, 2, 5; 4, 3, 7; 5, 4, 9; 6, 2, 1 ]

        // Group 1 sums to -2,500,000,000, below int32; groups 2 and 3 to 2,000,000,000 and 500,000,000, so
        // the three sums total 0 and the greatest is in range. One group only passes 32 bits, so every engine
        // names the same sum, whatever order its groups arrive in.
        let swings =
            byGroup
                [ 1, 1, -1500000000
                  2, 1, -1000000000
                  3, 2, 1500000000
                  4, 2, 500000000
                  5, 3, 500000000 ]

        // Six small groups, then group 9, past int32, in the last two rows: more groups than the capped
        // ceiling, the one a statement cut at it leaves out.
        let spans =
            byGroup ([ for k in 1..6 -> k, k, k ] @ [ 7, 9, 1500000000; 8, 9, 1000000000 ])

        // No band for group 1, so a join that keeps only matched groups drops the group past int32.
        let bands =
            tableOf
                [ "id", IntType; "label", StringType ]
                [ [ Int 2; Str "two" ]; [ Int 3; Str "three" ]; [ Int 4; Str "four" ] ]

        Map.ofList
            [ "orders", orders
              "customers", customers
              "points", points
              "readings", readings
              "words", words
              "series", series
              "ratios", ratios
              "calendar", calendar
              "wide", wide
              "anchors", anchors
              "tallies", tallies
              "swings", swings
              "spans", spans
              "bands", bands ]

    /// The seed as an executor reads it: keyed and named by physical identifier.
    let physical: Map<string, Table> = PlacementLaws.physicalTables model tables

    /// The bindings every fixture is evaluated under: one scalar parameter per use, one list, and the
    /// clock pinned at 2026-06-02.
    let bindings: Bindings =
        { Params = Map.ofList [ "p_channel", Str "web"; "p_name", Str "ann"; "p_private_use", Str "" ]
          Lists = Map.ofList [ "p_channels", [ Str "web"; Str "phone" ] ]
          Clock = Some PlacementLaws.clock }

    let private bound (steps: Transform list) =
        steps @ [ Limit(Slot.Lit ceiling, Slot.Lit 0) ]

    let private agg (name: string) (fn: AggFn) (over: string) : Agg =
        { Name = name
          Fn = fn
          Of = over
          Weight = None }

    let private page (key: Slot<string>) (dir: SortDir) (n: Slot<int>) (offset: Slot<int>) =
        [ Sort [ key, dir ]; Limit(n, offset) ]

    let private fixture (id: string) (description: string) (source: string) (pipeline: Transform list) : Fixture =
        { Id = id
          Description = description
          Source = source
          Pipeline = bound pipeline
          Bindings = bindings
          Ordered = false
          Pins = []
          Reaches = None
          Operands = [] }

    let private ordered (id: string) (description: string) (pipeline: Transform list) : Fixture =
        { fixture id description "orders" [] with
            Pipeline = pipeline
            Ordered = true }

    let private reaching (c: Construct) (id: string) (source: string) (pipeline: Transform list) : Fixture =
        { fixture id (sprintf "reaches %A: a dialect that refuses it places the boundary here" c) source pipeline with
            Reaches = Some c }

    let private gt a b = Binary(Gt, a, b)
    let private ge a b = Binary(Ge, a, b)
    let private eq a b = Binary(Eq, a, b)
    let private float (f: float) = Lit(Float f)
    let private int (i: int) = Lit(Int i)
    let private str (s: string) = Lit(Str s)
    let private filter (e: ColExpr) = [ Filter e ]
    let private fn (f: ScalarFn) (args: ColExpr list) = ApplyFn(f, args)

    /// The subset: what a certified dialect agrees with the reference on.
    let subset: Fixture list =
        [ fixture "filter-compare-int" "an integer comparison" "orders" (filter (gt (Col "qty") (int 2)))
          fixture "filter-is-null" "the presence test" "orders" (filter (IsNull(Col "channel")))
          fixture "filter-param" "a bound scalar parameter" "orders" (filter (eq (Col "channel") (Param "p_channel")))
          fixture "filter-in-list-param" "a bound list" "orders" (filter (InParam(Col "channel", "p_channels")))
          fixture
              "filter-not-in-with-null"
              "three-valued membership in a list holding a null"
              "orders"
              (filter (Not(InList(Col "cust", [ int 1; int 3; Lit Null ]))))
          fixture "filter-bool-column" "a boolean column read as a condition" "orders" (filter (Col "flag"))
          fixture "filter-not-bool" "a negated boolean column" "orders" (filter (Not(Col "flag")))
          fixture
              "filter-case-yielding-bool"
              "a CASE whose branches are boolean values"
              "orders"
              (filter (Case([ gt (Col "id") (int 2), Col "flag" ], Lit(Bool false))))
          fixture
              "filter-coalesce-bool"
              "a COALESCE over a boolean column, compared"
              "orders"
              (filter (Binary(Or, IsNull(Col "flag"), eq (Coalesce [ Col "flag"; Lit(Bool true) ]) (Lit(Bool true)))))
          fixture
              "filter-condition-as-value"
              "a comparison read as a boolean value"
              "orders"
              (filter (eq (gt (Col "qty") (int 3)) (Col "flag")))
          fixture
              "filter-date-clock"
              "a date compared with the pinned clock"
              "orders"
              (filter (Binary(Le, Col "day", Now NowGrain.Date)))
          fixture
              "filter-timestamp"
              "a timestamp comparison"
              "orders"
              (filter (ge (Col "at") (Lit(Timestamp "2026-06-02T00:00:00Z"))))
          fixture "filter-decimal" "an exact decimal comparison" "orders" (filter (ge (Col "amount") (Lit(dec "5.5"))))
          fixture
              "filter-float-arithmetic"
              "float arithmetic in a predicate"
              "orders"
              (filter (gt (Binary(Sub, Binary(Mul, Col "price", float 2.0), float 1.0)) (float 5.0)))
          fixture "filter-abs" "ABS" "orders" (filter (gt (fn Abs [ Binary(Sub, Col "price", float 4.0) ]) (float 1.0)))
          fixture
              "filter-floor-ceil"
              "FLOOR and CEILING"
              "orders"
              (filter (
                  Binary(And, ge (fn Floor [ Col "price" ]) (float 2.0), Binary(Le, fn Ceil [ Col "price" ], float 4.0))
              ))
          fixture
              "filter-round"
              "ROUND half away from zero"
              "orders"
              (filter (gt (fn Round [ Col "price" ]) (float 3.0)))
          fixture
              "filter-sqrt-negative"
              "a negative root is null"
              "orders"
              (filter (IsNull(fn Sqrt [ Binary(Sub, Col "price", float 3.0) ])))
          fixture
              "filter-trim"
              "TRIM of the pinned ASCII set"
              "orders"
              (filter (InList(fn Trim [ Col "note" ], [ str "a"; str "c" ])))
          fixture
              "project-bracket"
              "a projection renaming a column whose physical identifier holds a closing bracket"
              "orders"
              [ Project [ "id", "id"; "note", "remark"; "channel", "ch" ] ]
          fixture "join-inner" "an inner join" "orders" [ Join(Ref "customers", [ "cust", "id" ], Inner) ]
          fixture "join-left" "a left join" "orders" [ Join(Ref "customers", [ "cust", "id" ], Left) ]
          fixture "join-semi" "a semi join" "orders" [ Join(Ref "customers", [ "cust", "id" ], Semi) ]
          fixture "join-anti" "an anti join" "orders" [ Join(Ref "customers", [ "cust", "id" ], Anti) ]
          fixture
              "group-by-channel"
              "count, an int sum, a decimal sum and a mean by a string key"
              "orders"
              [ GroupBy(
                    [ "channel" ],
                    [ agg "n" Count "id"
                      agg "qty" Sum "qty"
                      agg "amount" Sum "amount"
                      agg "mean_qty" Mean "qty" ]
                ) ]
          fixture
              "group-by-flag"
              "distinct count, a string minimum and a date maximum by a boolean key"
              "orders"
              [ GroupBy(
                    [ "flag" ],
                    [ agg "channels" CountDistinct "channel"
                      agg "first_channel" Min "channel"
                      agg "last_day" Max "day" ]
                ) ]
          fixture
              "group-min-max-bool"
              "the minimum and maximum of a boolean column"
              "orders"
              [ GroupBy([ "channel" ], [ agg "lo" Min "flag"; agg "hi" Max "flag" ]) ]
          fixture
              "group-keyless-empty"
              "a keyless aggregate over no rows answers none"
              "orders"
              [ Filter(gt (Col "id") (int 100))
                GroupBy([], [ agg "n" Count "id"; agg "amount" Sum "amount" ]) ]
          fixture
              "group-keyless"
              "a keyless aggregate over every row"
              "orders"
              [ GroupBy([], [ agg "n" Count "id"; agg "latest" Max "at"; agg "earliest" Min "day" ]) ]
          fixture
              "sum-int-in-range"
              "an int sum inside int32"
              "points"
              [ Filter(eq (Col "id") (int 3)); GroupBy([], [ agg "total" Sum "pts" ]) ]
          fixture
              "sum-int-overflow"
              "an int sum past int32 is refused, as the reference refuses it"
              "points"
              [ GroupBy([], [ agg "total" Sum "pts" ]) ]
          ordered
              "page-id"
              "a page by a unique key, skipping one row"
              (page (Slot.Lit "id") Asc (Slot.Lit 3) (Slot.Lit 1))
          ordered "page-price-desc" "a descending page" (page (Slot.Lit "price") Desc (Slot.Lit 5) (Slot.Lit 0))
          ordered
              "page-empty"
              "a page of no rows (a negative count, clamped)"
              (page (Slot.Lit "id") Asc (Slot.Lit -1) (Slot.Lit 0))
          ordered
              "filter-then-page"
              "a filter lowered with the page"
              (Filter(Col "flag") :: page (Slot.Lit "qty") Desc (Slot.Lit 2) (Slot.Lit 0)) ]

    /// The pinned differences, each with its fixture (DECISIONS.md D8).
    let differences: Fixture list =
        [ { fixture
                "difference-collation-case"
                "collation and case: a name compared with a bound value, then counted"
                "customers"
                [ Filter(eq (Col "name") (Param "p_name"))
                  GroupBy([], [ agg "n" Count "id" ]) ] with
              Pins = [ Pin.CaseInsensitiveCollation ] }
          ordered
              "difference-null-ordering-asc"
              "null ordering: nulls last ascending"
              (page (Slot.Lit "qty") Asc (Slot.Lit 8) (Slot.Lit 0))
          ordered
              "difference-null-ordering-desc"
              "null ordering: nulls last descending"
              (page (Slot.Lit "qty") Desc (Slot.Lit 8) (Slot.Lit 0))
          { fixture
                "difference-integer-division"
                "integer division: an integer quotient compared"
                "orders"
                (filter (ge (Binary(Div, Col "qty", int 2)) (float 2.0))) with
              Reaches = Some(Construct.Operator Div) }
          { fixture
                "difference-float-summation-order"
                "float summation order: a sum and a mean whose value depends on the order of addition"
                "readings"
                [ GroupBy([], [ agg "total" Sum "w"; agg "mean" Mean "w" ]) ] with
              Pins = [ Pin.FloatSummationOrder ] }
          // Since D41 the exact quotient lowers where a dialect's route computes it to the named scale
          // (DuckDB, PostgreSQL); SQL Server still refuses it, so the difference is recorded there.
          { fixture
                "difference-decimal-scale-on-division"
                "decimal scale on division: an exact quotient compared, which a dialect with no exact route refuses"
                "orders"
                (filter (
                    gt
                        (Quotient(
                            Col "amount",
                            int 3,
                            { Scale = Slot.Lit 2
                              Mode = RoundingMode.HalfEven }
                        ))
                        (Lit(dec "2"))
                )) with
              Reaches = Some(Construct.Rounding(RoundingMode.HalfEven, 2, [ DecimalType; IntType ], 0)) }
          { fixture
                "difference-date-truncation"
                "date truncation: the month read from a timestamp"
                "orders"
                (filter (eq (fn DatePart [ str "month"; Col "at" ]) (int 6))) with
              Reaches = Some(Construct.Function DatePart) }
          { fixture
                "difference-collation-order"
                "collation and order: the first three names in order, their ids kept"
                "customers"
                [ Sort [ Slot.Lit "name", Asc ]
                  Limit(Slot.Lit 3, Slot.Lit 0)
                  Project [ "id", "id" ] ] with
              Pins = [ Pin.CaseInsensitiveCollation ] }
          { fixture
                "difference-code-point-order"
                "code point order: strings below a private-use character, counted"
                "words"
                [ Filter(Binary(Lt, Col "text", Param "p_private_use"))
                  GroupBy([], [ agg "n" Count "id" ]) ] with
              Pins = [ Pin.CodePointOrder ] } ]

    /// One fixture per function, operator and aggregate a dialect may refuse, each reaching it where
    /// the reference evaluates it without refusing.
    let refusals: Fixture list =
        let f (c: ScalarFn) id args =
            reaching (Construct.Function c) id "orders" (filter (IsNull(fn c args)))

        let op (o: BinOp) id a b =
            reaching (Construct.Operator o) id "orders" (filter (IsNull(Binary(o, a, b))))

        let ag (a: AggFn) id over =
            reaching (Construct.Aggregate a) id "orders" [ GroupBy([ "channel" ], [ agg "v" a over ]) ]

        [ f Lower "reach-lower" [ Col "channel" ]
          f Upper "reach-upper" [ Col "channel" ]
          f Length "reach-length" [ Col "channel" ]
          f Substr "reach-substr" [ Col "channel"; int 1; int 2 ]
          f DateDiffDays "reach-date-diff-days" [ Col "day"; Col "at" ]
          f Concat "reach-concat" [ Col "channel"; Col "note" ]
          f Replace "reach-replace" [ Col "channel"; str "e"; str "E" ]
          f IndexOf "reach-index-of" [ Col "channel"; str "e" ]
          f Least "reach-least" [ Col "qty"; Col "cust" ]
          f Greatest "reach-greatest" [ Col "qty"; Col "cust" ]
          f Pow "reach-pow" [ Col "price"; int 2 ]
          f Exp "reach-exp" [ Col "price" ]
          f Ln "reach-ln" [ Binary(Sub, Col "price", float 8.0) ]
          f Log10 "reach-log10" [ Col "price" ]
          op Mod "reach-mod" (Col "qty") (int 3)
          op Contains "reach-contains" (Col "channel") (str "e")
          op StartsWith "reach-starts-with" (Col "channel") (str "w")
          op EndsWith "reach-ends-with" (Col "channel") (str "e")
          ag Median "reach-median" "price"
          ag StdDev "reach-std-dev" "price"
          ag First "reach-first" "price"
          ag Last "reach-last" "price"
          reaching (Construct.Cast StringType) "reach-cast" "orders" (filter (IsNull(Cast(StringType, Col "qty"))))
          reaching Construct.EmptyList "reach-empty-list" "orders" (filter (InList(Col "qty", [])))
          reaching
              Construct.Interpolation
              "reach-interpolation"
              "orders"
              (filter (
                  IsNull(Interpolate(Col "price", [ 0.0, 0.0; 10.0, 1.0 ], InterpKind.Linear, InterpOutside.Clamp))
              )) ]

    /// The derived columns (DECISIONS.md D15): one fixture per expression form a lowered derive may
    /// compute, over all-null and empty inputs as well as the seed, and the first consumer's roll-up — a
    /// grouping keyed by derived bands with a sum and a distinct count.
    let derives: Fixture list =
        let derive (id: string) (description: string) (steps: Transform list) = fixture id description "orders" steps

        let band =
            Case(
                [ ge (Col "amount") (Lit(dec "10")), str "high"
                  ge (Col "amount") (Lit(dec "5")), str "mid" ],
                str "low"
            )

        [ derive "derive-column" "a column carried as a derived column" [ Derive("q", Col "qty") ]
          derive "derive-value" "a literal value, bound as a parameter" [ Derive("tag", str "batch") ]
          derive
              "derive-arithmetic"
              "float arithmetic computed per row"
              [ Derive("doubled", Binary(Sub, Binary(Mul, Col "price", float 2.0), float 0.5)) ]
          derive
              "derive-comparison"
              "a comparison read as a boolean value, null where its operand is"
              [ Derive("large", gt (Col "qty") (int 3)) ]
          derive "derive-not" "three-valued negation of a boolean column" [ Derive("unflagged", Not(Col "flag")) ]
          derive "derive-is-null" "the presence test, never null" [ Derive("no_channel", IsNull(Col "channel")) ]
          derive
              "derive-coalesce-default"
              "a default for a missing string"
              [ Derive("channel_or", Coalesce [ Col "channel"; str "unknown" ]) ]
          derive
              "derive-coalesce-mixed"
              "a COALESCE whose arms differ in type, a float column then an integer column: the cells decide its type, so it stays local"
              [ Derive("price_or_qty", Coalesce [ Col "price"; Col "qty" ]) ]
          derive
              "derive-coalesce-cast"
              "a COALESCE whose arms differ in type until a cast aligns them, which decides the type and lowers"
              [ Derive("price_or_qty", Coalesce [ Col "price"; Cast(FloatType, Col "qty") ]) ]
          derive
              "derive-case"
              "a banded CASE over an integer column"
              [ Derive(
                    "size",
                    Case([ ge (Col "qty") (int 5), str "high"; ge (Col "qty") (int 3), str "mid" ], str "low")
                ) ]
          derive
              "derive-case-no-else"
              "a CASE whose otherwise branch is null"
              [ Derive("new", Case([ Col "flag", str "yes" ], Lit Null)) ]
          derive
              "derive-in-list"
              "three-valued membership, computed per row"
              [ Derive("online", InList(Col "channel", [ str "web"; str "phone" ])) ]
          derive "derive-cast-int-float" "an integer cast to a float" [ Derive("qty_f", Cast(FloatType, Col "qty")) ]
          derive "derive-cast-bool-int" "a boolean cast to an integer" [ Derive("flag_n", Cast(IntType, Col "flag")) ]
          derive "derive-cast-int-bool" "an integer cast to a boolean" [ Derive("cust_b", Cast(BoolType, Col "cust")) ]
          derive
              "derive-function"
              "ROUND and TRIM computed per row"
              [ Derive("rounded", fn Round [ Col "price" ])
                Derive("trimmed", fn Trim [ Col "note" ]) ]
          derive
              "derive-all-null"
              "a derive over a column holding only nulls"
              [ Filter(IsNull(Col "qty"))
                Derive("qty_f", Coalesce [ Cast(FloatType, Col "qty"); Col "price" ]) ]
          derive
              "derive-null-literal"
              "a column of nulls, typed by its cast"
              [ Derive("nothing", Cast(StringType, Lit Null)) ]
          derive "derive-empty" "a derive over no rows" [ Filter(gt (Col "id") (int 100)); Derive("band", band) ]
          derive
              "derive-group-empty"
              "a grouping by a derived key over no rows answers none"
              [ Filter(gt (Col "id") (int 100))
                Derive("band", band)
                GroupBy([ "band" ], [ agg "n" Count "id" ]) ]
          derive
              "derive-group-by-band"
              "a grouping keyed by a derived band"
              [ Derive("band", band)
                GroupBy([ "band" ], [ agg "n" Count "id"; agg "qty" Sum "qty" ]) ]
          derive
              "derive-spend-band-rollup"
              "the first consumer's roll-up: spend band and shopper type, a summed decimal, a distinct count, and a sum of the orders stating a spend"
              [ Filter(Not(IsNull(Col "id")))
                Derive("band", band)
                Derive("shopper", Case([ Col "flag", str "new" ], str "returning"))
                Derive("stated", Case([ IsNull(Col "amount"), int 0 ], int 1))
                GroupBy(
                    [ "band"; "shopper" ],
                    [ agg "spend" Sum "amount"
                      agg "customers" CountDistinct "cust"
                      agg "stating" Sum "stated" ]
                ) ] ]

    /// A grouped operand (DECISIONS.md D16).
    let private operand (name: string) (table: string) (pipeline: Transform list) : Operand =
        { Name = name
          Table = table
          Pipeline = pipeline }

    /// The joins to a grouped operand (DECISIONS.md D16): each kind, a key renamed inside the operand, a
    /// filter before its grouping, the first consumer's attribution shape (a left join to one row per
    /// key, then a roll-up with a sum and a distinct count), and an operand grouped on more than the key,
    /// which places the boundary and runs locally.
    let grouped: Fixture list =
        let perCustomer =
            operand
                "orders_per_customer"
                "orders"
                [ GroupBy(
                      [ "cust" ],
                      [ agg "spend" Sum "amount"
                        agg "priced" Count "price"
                        agg "last_channel" Max "channel" ]
                  ) ]

        let joined
            (id: string)
            (description: string)
            (o: Operand)
            (on: string * string)
            (kind: JoinKind)
            (rest: Transform list)
            =
            { fixture id description "customers" ([ Join(Ref o.Name, [ on ], kind) ] @ rest) with
                Operands = [ o ] }

        [ joined
              "operand-left"
              "customers left-joined to their orders grouped on the customer key: one row per customer, a customer with no orders kept with nulls"
              perCustomer
              ("id", "cust")
              Left
              []
          joined
              "operand-inner"
              "customers inner-joined to their orders grouped on the customer key"
              perCustomer
              ("id", "cust")
              Inner
              []
          joined
              "operand-semi"
              "customers holding an order of more than 5, through an operand filtered before its grouping"
              (operand
                  "large_orders"
                  "orders"
                  [ Filter(gt (Col "amount") (Lit(dec "5")))
                    GroupBy([ "cust" ], [ agg "n" Count "id" ]) ])
              ("id", "cust")
              Semi
              []
          joined
              "operand-anti"
              "customers holding no order of more than 5"
              (operand
                  "large_orders"
                  "orders"
                  [ Filter(gt (Col "amount") (Lit(dec "5")))
                    GroupBy([ "cust" ], [ agg "n" Count "id" ]) ])
              ("id", "cust")
              Anti
              []
          joined
              "operand-renamed-key"
              "an operand that renames its key before grouping: the key is followed to the relation's column"
              (operand
                  "spend_per_buyer"
                  "orders"
                  [ Project [ "cust", "buyer"; "amount", "amount" ]
                    GroupBy([ "buyer" ], [ agg "spend" Sum "amount" ]) ])
              ("id", "buyer")
              Left
              []
          joined
              "operand-grouped-wide"
              "an operand grouped on the key and a second column, which could fan out: the join runs locally"
              (operand "per_customer_channel" "orders" [ GroupBy([ "cust"; "channel" ], [ agg "n" Count "id" ]) ])
              ("id", "cust")
              Left
              []
          { fixture
                "operand-attribution-rollup"
                "the first consumer's attribution shape: each order left-joined to one attribute row per key, the most of each attribute, then rolled up by an attribute with a summed decimal and a distinct count"
                "orders"
                [ Join(Ref "customer_attributes", [ "cust", "id" ], Left)
                  GroupBy([ "tier" ], [ agg "spend" Sum "amount"; agg "customers" CountDistinct "cust" ]) ] with
              Operands =
                  [ operand
                        "customer_attributes"
                        "customers"
                        [ GroupBy([ "id" ], [ agg "tier" Max "tier"; agg "name" Max "name" ]) ] ] }
          // A dialect narrows the operand's scan by the filtered customers' keys, or reads it as written
          // (DECISIONS.md D28, D49): the rows are the same either way.
          { fixture
                "operand-left-filtered"
                "customers past the first, left-joined to their orders grouped on the customer key"
                "customers"
                [ Filter(gt (Col "id") (int 1))
                  Join(Ref "orders_per_customer", [ "id", "cust" ], Left) ] with
              Operands = [ perCustomer ] } ]

    /// `Count` against the reference on every null shape (DECISIONS.md D16): a group whose values are all
    /// null, a mixed group, no input at all with and without keys, nulls in a grouping key, the rows
    /// a left join leaves unmatched, a count of rows beside a count of values, and a distinct count
    /// past a null.
    let counts: Fixture list =
        let one = Derive("one", int 1)

        [ fixture
              "count-all-null-group"
              "a count of values in a group whose values are all null is 0"
              "orders"
              [ GroupBy([ "channel" ], [ agg "priced" Count "price" ]) ]
          fixture
              "count-mixed-group"
              "a count of values counts the present ones, for a decimal, a boolean and an integer column"
              "orders"
              [ GroupBy(
                    [ "channel" ],
                    [ agg "stated" Count "amount"
                      agg "flagged" Count "flag"
                      agg "with_id" Count "id" ]
                ) ]
          fixture
              "count-rows-and-values"
              "a count of rows, as a count of a derived constant, beside a count of the values a column states"
              "orders"
              [ one; GroupBy([], [ agg "orders" Count "one"; agg "stating" Count "amount" ]) ]
          fixture
              "count-empty-keyed"
              "a count grouped over no rows answers no groups"
              "orders"
              [ Filter(gt (Col "id") (int 100))
                GroupBy([ "channel" ], [ agg "n" Count "amount" ]) ]
          fixture
              "count-empty-keyless"
              "a count over no rows with no key answers no row"
              "orders"
              [ Filter(gt (Col "id") (int 100)); GroupBy([], [ agg "n" Count "amount" ]) ]
          fixture
              "count-null-key"
              "nulls in a grouping key form one group, and its counts are counted like any other"
              "orders"
              [ one
                GroupBy([ "cust" ], [ agg "rows" Count "one"; agg "stated" Count "amount" ]) ]
          fixture
              "count-after-left-join"
              "a count over the columns a left join leaves null for a customer with no orders is 0"
              "customers"
              [ Join(Ref "orders", [ "id", "cust" ], Left)
                GroupBy([ "id" ], [ agg "orders" Count "id_right"; agg "stated" Count "amount" ]) ]
          { fixture
                "count-operand-after-left-join"
                "a grouped operand's counts after a left join: null for the customer it does not match, and a count of them skips it"
                "customers"
                [ Join(Ref "orders_per_customer", [ "id", "cust" ], Left)
                  GroupBy(
                      [],
                      [ agg "matched" Count "priced"
                        agg "priced" Sum "priced"
                        agg "customers" Count "id" ]
                  ) ] with
              Operands =
                  [ operand "orders_per_customer" "orders" [ GroupBy([ "cust" ], [ agg "priced" Count "price" ]) ] ] }
          fixture
              "count-distinct-null"
              "a distinct count skips a null"
              "orders"
              [ GroupBy([], [ agg "channels" CountDistinct "channel" ]) ] ]

    /// Joins whose LEFT side is a grouping that keeps the relation's key, or whose key a projection
    /// renamed (DECISIONS.md D19): each statement joins a derived table. The seed's `orders.cust` holds a
    /// null and repeats a customer, so the grouping meets null keys and duplicate keys before the join.
    let staged: Fixture list =
        [ fixture
              "join-after-grouping-left"
              "orders grouped on the customer key, then left-joined to the customers: one row per key, the null key's group kept with nulls"
              "orders"
              [ GroupBy([ "cust" ], [ agg "spend" Sum "amount"; agg "orders" Count "id" ])
                Join(Ref "customers", [ "cust", "id" ], Left) ]
          fixture
              "join-after-grouping-inner"
              "orders grouped on the customer key and a channel, then inner-joined to the customers: a key repeated across groups meets its customer in each"
              "orders"
              [ GroupBy([ "cust"; "channel" ], [ agg "orders" Count "id" ])
                Join(Ref "customers", [ "cust", "id" ], Inner) ]
          fixture
              "join-after-grouping-anti"
              "orders grouped on the customer key, keeping the groups no customer matches: the null key's group among them"
              "orders"
              [ GroupBy([ "cust" ], [ agg "orders" Count "id" ])
                Join(Ref "customers", [ "cust", "id" ], Anti) ]
          fixture
              "join-after-rename"
              "orders with the customer key renamed, then left-joined to the customers on the renamed key"
              "orders"
              [ Project [ "id", "order_ref"; "cust", "buyer"; "amount", "amount" ]
                Join(Ref "customers", [ "buyer", "id" ], Left) ]
          fixture
              "join-after-grouping-rollup"
              "orders grouped on the customer key, joined to the customers, then re-aggregated by tier with a sum and a distinct count"
              "orders"
              [ GroupBy([ "cust" ], [ agg "spend" Sum "amount" ])
                Join(Ref "customers", [ "cust", "id" ], Left)
                GroupBy([ "tier" ], [ agg "total" Sum "spend"; agg "buyers" CountDistinct "cust" ]) ] ]

    /// The seeded steps (DECISIONS.md D23): a clustering for each table it answers and a resampling for
    /// each of its two, over the orders whose quantity and price are present, sorted on their unique key
    /// so the rows reach the step in one order whatever order an engine returns them in. No dialect lowers
    /// the step, nor the sort before it: the statement reads the filtered table, and the reference runs
    /// the rest over its rows, so the same seed answers the same rows on every host.
    let seeded: Fixture list =
        let present = Binary(And, Not(IsNull(Col "qty")), Not(IsNull(Col "price")))

        let over (step: Transform) =
            [ Filter present; Sort [ Slot.Lit "id", Asc ]; step ]

        let kmeans (output: KMeansOutput) =
            KMeans
                { KMeansSpec.create [ "qty", Col "qty"; "price", Col "price" ] 2 7L with
                    Standardise = true
                    Restarts = 3
                    Silhouette = true
                    Output = output }

        let bootstrap (output: BootstrapOutput) =
            Bootstrap
                { BootstrapSpec.create [ agg "spend" Sum "amount"; agg "orders" Count "id" ] 10 7L with
                    GroupBy = [ "channel" ]
                    Level = Some 0.8
                    Output = output }

        [ fixture
              "seeded-kmeans-assignments"
              "a seeded clustering of the orders on quantity and price, standardised: every input row with its cluster"
              "orders"
              (over (kmeans KMeansOutput.Assignments))
          fixture
              "seeded-kmeans-centres"
              "the same clustering's centres: a row per cluster, its coordinates, size and within-cluster sum of squares"
              "orders"
              (over (kmeans KMeansOutput.Centres))
          fixture
              "seeded-kmeans-summary"
              "the same clustering's summary: one row, its passes, convergence, seed and mean silhouette width"
              "orders"
              (over (kmeans KMeansOutput.Summary))
          fixture
              "seeded-bootstrap-replicates"
              "a seeded resampling of the orders per channel: a row per channel and replicate, each aggregate over its draw"
              "orders"
              (over (bootstrap BootstrapOutput.Replicates))
          fixture
              "seeded-bootstrap-summary"
              "the same resampling's summary: per channel and aggregate, the estimate, its standard error and an 80% interval"
              "orders"
              (over (bootstrap BootstrapOutput.Summary)) ]

    /// The windows (DECISIONS.md D39), over `series`: each function a dialect computes, over ties and
    /// nulls in the order key, nulls leading a partition, a partition keyed by null and one of a single
    /// row; two ordered by a timestamp; a window over a grouping, one filtered after, and one over no
    /// rows; the bucket number, which runs locally; and one fixture per window a dialect refuses,
    /// reaching it.
    let windows: Fixture list =
        let win partition order fn over name =
            Window
                { PartitionBy = partition
                  OrderBy = order
                  Fn = fn
                  Of = over
                  As = name }

        let w (id: string) (description: string) (steps: Transform list) = fixture id description "series" steps

        let reachingWindow fn reads partition order id steps =
            reaching (Construct.Window(fn, reads, partition, order)) id "series" steps

        [ w
              "window-row-number"
              "a row number per group, ordered by a key with ties and nulls and then by the table's key"
              [ win [ "grp" ] [ "k", Asc; "id", Asc ] RowNumber "id" "n" ]
          w
              "window-row-number-desc"
              "a row number over the whole table, by the key descending: nulls still last"
              [ win [] [ "k", Desc; "id", Desc ] RowNumber "id" "n" ]
          w
              "window-dense-rank"
              "a dense rank per group over a key with ties and nulls: no tie-break needed"
              [ win [ "grp" ] [ "k", Desc ] DenseRank "id" "r" ]
          w
              "window-competition-rank"
              "a competition rank over the whole table: tied rows share a rank and leave a gap"
              [ win [] [ "k", Asc ] CompetitionRank "id" "r" ]
          w
              "window-lag"
              "the previous value per group: null at each group's first row"
              [ win [ "grp" ] [ "id", Asc ] Lag "v" "prev" ]
          w
              "window-lead"
              "the next amount per group, ordered by the key then the table's key: null at each group's last row"
              [ win [ "grp" ] [ "k", Asc; "id", Asc ] Lead "amt" "next" ]
          w
              "window-cumul-sum"
              "a running decimal total per group: zero where only nulls have been read"
              [ win [ "grp" ] [ "id", Asc ] CumulSum "amt" "run" ]
          w
              "window-rolling-sum"
              "a decimal total over each row and the two before it, ordered by a date with nulls"
              [ win [] [ "day", Asc; "id", Asc ] RollingSum "amt" "trail" ]
          w
              "window-cumul-max"
              "a running integer maximum per group: null until a value is read"
              [ win [ "grp" ] [ "id", Asc ] CumulMax "v" "hi" ]
          w
              "window-cumul-min"
              "a running earliest date, by the key descending then the table's key"
              [ win [] [ "k", Desc; "id", Asc ] CumulMin "day" "lo" ]
          w
              "window-after-group"
              "a grouping's totals, each with the one before it in group order: the grouping's keys make the order total"
              [ GroupBy([ "grp" ], [ agg "total" Sum "amt" ])
                win [] [ "grp", Asc ] Lag "total" "prev" ]
          w
              "window-top-per-group"
              "the largest amount per group: a row number filtered after the window"
              [ win [ "grp" ] [ "amt", Desc; "id", Asc ] RowNumber "id" "n"
                Filter(Binary(Eq, Col "n", int 1)) ]
          w
              "window-empty"
              "a row number over no rows"
              [ Filter(gt (Col "id") (int 100)); win [] [ "id", Asc ] RowNumber "id" "n" ]
          w
              "window-competition-rank-timestamp"
              "a competition rank per group by a millisecond timestamp with a tie and a null: no tie-break needed"
              [ win [ "grp" ] [ "at", Asc ] CompetitionRank "id" "r" ]
          w
              "window-row-number-timestamp-desc"
              "a row number per group by the timestamp descending, then the table's key: nulls still last"
              [ win [ "grp" ] [ "at", Desc; "id", Asc ] RowNumber "id" "n" ]
          w
              "window-ntile"
              "the bucket number, which no dialect is asked for: it runs locally over the statement's rows"
              [ win [ "grp" ] [ "id", Asc ] (NTile 2) "id" "bucket" ]
          reachingWindow
              CumulSum
              (Some IntType)
              [ IntType ]
              [ IntType, Asc ]
              "reach-window-cumul-sum-int"
              [ win [ "grp" ] [ "id", Asc ] CumulSum "v" "run" ]
          reachingWindow
              RollingMean
              (Some DecimalType)
              []
              [ IntType, Asc ]
              "reach-window-rolling-mean"
              [ win [] [ "id", Asc ] RollingMean "amt" "avg" ]
          reachingWindow
              RowNumber
              None
              []
              [ StringType, Asc; IntType, Asc ]
              "reach-window-string-order"
              [ win [] [ "label", Asc; "id", Asc ] RowNumber "id" "n" ]
          reachingWindow
              RowNumber
              None
              [ StringType ]
              [ IntType, Asc ]
              "reach-window-string-partition"
              [ win [ "label" ] [ "id", Asc ] RowNumber "id" "n" ] ]

    // ---- exact quotients (DECISIONS.md D41) ----

    /// A quotient of `a` over `b` to `scale` places under `mode`.
    let quotient (mode: RoundingMode) (scale: int) (a: ColExpr) (b: ColExpr) : ColExpr =
        Quotient(a, b, { Scale = Slot.Lit scale; Mode = mode })

    /// The decimal operand of more places than DuckDB reads a decimal at: eleven.
    let elevenPlaces = "0.00000000005"

    /// The quotients over `ratios`: each rounding mode over decimal ties at two places that round down
    /// and up, their negatives, a third, an exact quotient and zero and null divisors and a null
    /// dividend, beside int ties at no places; an int over a decimal; a scale given by a parameter; a
    /// rounding of one operand; a compound operand; a quotient compared in a filter; and the two a dialect
    /// with a narrower route refuses by name, a scale and a written value past its places.
    let quotients: Fixture list =
        let ratios (id: string) (description: string) (steps: Transform list) = fixture id description "ratios" steps

        let modes =
            [ RoundingMode.HalfEven, "half-even"
              RoundingMode.HalfUp, "half-up"
              RoundingMode.HalfDown, "half-down"
              RoundingMode.Up, "up"
              RoundingMode.Down, "down"
              RoundingMode.Ceiling, "ceiling"
              RoundingMode.Floor, "floor" ]

        let byMode =
            modes
            |> List.map (fun (mode, name) ->
                ratios
                    ("quotient-" + name)
                    (sprintf "an exact quotient rounded %s: decimal ties at two places, int ties at none" name)
                    [ Derive("q", quotient mode 2 (Col "num") (Col "den"))
                      Derive("qi", quotient mode 0 (Col "k") (Col "j")) ])

        let scaleParameter =
            let r =
                { Scale = Slot.Param "p_scale"
                  Mode = RoundingMode.HalfEven }

            { ratios
                  "quotient-scale-parameter"
                  "an exact quotient whose scale is a bound parameter"
                  [ Derive("q", Quotient(Col "num", Col "den", r)) ] with
                Bindings =
                    { bindings with
                        Params = Map.add "p_scale" (Int 3) bindings.Params } }

        let rounded (mode: RoundingMode) (scale: int) (x: ColExpr) =
            Rounded(x, { Scale = Slot.Lit scale; Mode = mode })

        byMode
        @ [ ratios
                "quotient-int-over-decimal"
                "an int dividend over a decimal divisor, to three places"
                [ Derive("q", quotient RoundingMode.HalfUp 3 (Col "k") (Col "den")) ]
            scaleParameter
            ratios
                "rounded-half-even"
                "one decimal rounded to one place, half to even, and an int to none, half up"
                [ Derive("r", rounded RoundingMode.HalfEven 1 (Col "num"))
                  Derive("ri", rounded RoundingMode.HalfUp 0 (Col "k")) ]
            ratios
                "quotient-compound-operand"
                "an exact quotient of a sum, which the statement binds once before it divides"
                [ Derive("q", quotient RoundingMode.HalfEven 2 (Binary(Add, Col "num", Col "den")) (Col "den")) ]
            ratios
                "quotient-in-filter"
                "rows whose exact quotient passes a decimal bound"
                (filter (gt (quotient RoundingMode.HalfEven 2 (Col "num") (Col "den")) (Lit(dec "0.12"))))
            reaching
                (Construct.Rounding(RoundingMode.HalfEven, 11, [ DecimalType; DecimalType ], 0))
                "reach-quotient-eleven-places"
                "ratios"
                [ Derive("q", quotient RoundingMode.HalfEven 11 (Col "num") (Col "den")) ]
            reaching
                (Construct.Rounding(RoundingMode.HalfEven, 2, [ DecimalType; DecimalType ], 11))
                "reach-quotient-long-literal"
                "ratios"
                [ Derive("q", quotient RoundingMode.HalfEven 2 (Col "num") (Lit(dec elevenPlaces))) ] ]

    /// The calendar (DECISIONS.md D42): an instant's UTC day, and a date or an instant truncated to its year,
    /// quarter, month and day, over leap days, year and quarter boundaries, an instant before the epoch and
    /// nulls; in a filter, under a grouping, over a compound operand; and the week, which the planner does
    /// not admit over a present operand, so it runs locally after the statement.
    let calendar: Fixture list =
        let c (id: string) (description: string) (steps: Transform list) = fixture id description "calendar" steps
        let trunc (unit: string) (x: ColExpr) = fn DateTrunc [ str unit; x ]

        let units (x: string) =
            [ Derive("y", trunc "year" (Col x))
              Derive("q", trunc "quarter" (Col x))
              Derive("m", trunc "month" (Col x))
              Derive("d", trunc "day" (Col x)) ]

        [ c
              "cast-instant-to-day"
              "an instant's UTC calendar day, at a second and at a millisecond"
              [ Derive("d", Cast(DateType, Col "at"))
                Derive("d_ms", Cast(DateType, Col "at_ms")) ]
          c "date-trunc-of-day" "a date truncated to its year, quarter, month and day" (units "day")
          c "date-trunc-of-instant" "an instant truncated to its year, quarter, month and day" (units "at")
          c
              "date-trunc-of-millisecond-instant"
              "an instant with milliseconds truncated to its year, quarter, month and day"
              (units "at_ms")
          c
              "date-trunc-group-by-month"
              "rows counted by the month of their instant, nulls a group of their own"
              [ Derive("m", trunc "month" (Col "at"))
                GroupBy([ "m" ], [ agg "n" Count "id" ]) ]
          c
              "date-trunc-group-by-quarter"
              "the latest instant of each quarter of the day"
              [ Derive("q", trunc "quarter" (Col "day"))
                GroupBy([ "q" ], [ agg "latest" Max "at" ]) ]
          c
              "date-trunc-in-filter"
              "the rows whose day falls in the year that begins 2026-01-01"
              (filter (eq (trunc "year" (Col "day")) (Lit(Date "2026-01-01"))))
          c
              "cast-instant-in-filter"
              "the rows whose instant falls on 2025-12-31"
              (filter (eq (Cast(DateType, Col "at_ms")) (Lit(Date "2025-12-31"))))
          c
              "date-trunc-compound-operand"
              "the month of the day, or of the instant's day where the day is null"
              [ Derive("m", trunc "month" (Coalesce [ Col "day"; Cast(DateType, Col "at") ])) ]
          c
              "date-trunc-week-local"
              "the Monday that begins each day's week, run after the statement"
              [ Derive("w", trunc "week" (Col "day")) ] ]

    /// The distinct (DECISIONS.md D45): over one column and several, with nulls and with rows equal in every
    /// column, over no rows, before a filter, after a grouping, under a grouping, and followed by a page; over
    /// strings that differ only in surrounding white space; and over a float, which no dialect lowers. Where a
    /// dialect refuses a column's comparison (SQL Server, a string) the distinct runs locally and agrees.
    let distincts: Fixture list =
        let project (columns: string list) = Project [ for c in columns -> c, c ]

        [ fixture
              "distinct-one-column"
              "the channels, each once: a null is one value"
              "orders"
              [ project [ "channel" ]; Distinct ]
          fixture
              "distinct-several-columns"
              "the channel and customer pairs, each once: two orders share a pair, nulls in either column"
              "orders"
              [ project [ "channel"; "cust" ]; Distinct ]
          fixture
              "distinct-equal-rows"
              "the day and flag pairs, each once: two pairs repeat whole, one of them null in its flag"
              "orders"
              [ project [ "day"; "flag" ]; Distinct ]
          fixture
              "distinct-exact-types"
              "the amount and instant pairs, each once: a decimal and a timestamp compared as values"
              "orders"
              [ project [ "amount"; "at"; "qty" ]; Distinct ]
          fixture
              "distinct-no-rows"
              "a distinct over no rows answers none"
              "orders"
              [ Filter(gt (Col "qty") (int 100)); project [ "channel"; "cust" ]; Distinct ]
          fixture
              "distinct-white-space"
              "the notes, each once: strings that differ only in white space are distinct, nulls one value"
              "orders"
              [ project [ "note" ]; Distinct ]
          fixture
              "distinct-then-filter"
              "the channel and customer pairs, each once, then those of a customer above 1"
              "orders"
              [ project [ "channel"; "cust" ]; Distinct; Filter(gt (Col "cust") (int 1)) ]
          fixture
              "distinct-after-grouping"
              "the order counts per customer, each count once"
              "orders"
              [ GroupBy([ "cust" ], [ agg "n" Count "id" ]); project [ "n" ]; Distinct ]
          fixture
              "distinct-then-grouping"
              "the customers of each channel, counted once each"
              "orders"
              [ project [ "channel"; "cust" ]
                Distinct
                GroupBy([ "channel" ], [ agg "customers" Count "cust" ]) ]
          ordered
              "distinct-then-page"
              "the first three channels in order, each once"
              [ project [ "channel" ]
                Distinct
                Sort [ Slot.Lit "channel", Asc ]
                Limit(Slot.Lit 3, Slot.Lit 0) ]
          fixture
              "distinct-float-local"
              "the readings' weights, each once: a float column is never lowered, so the distinct runs locally"
              "readings"
              [ project [ "w" ]; Distinct ]
          fixture
              "distinct-whole-row-local"
              "every order once: the row holds a float, so the distinct runs locally"
              "orders"
              [ Distinct ] ]

    /// The 64-bit integer (DECISIONS.md D46): a read, comparisons, a page, a grouping key, a distinct,
    /// the extremes and the counts, a join on two 64-bit keys, and every construct the provider keeps
    /// local over one, each refused by name: a sum (its running total is the reference's own), a mean,
    /// arithmetic, a comparison with a float and a window reading one. A join of an int key with a 64-bit
    /// one is refused before it reaches a dialect (ProviderTests pins it).
    let int64s: Fixture list =
        let wide (id: string) (description: string) (steps: Transform list) = fixture id description "wide" steps
        let big (v: int64) = Lit(Int64 v)

        [ wide
              "int64-read"
              "every 64-bit integer read back exactly: past 2^53, both signs, both extremes and a null"
              [ Project [ "id", "id"; "big", "big"; "ref", "ref" ] ]
          wide "int64-filter-int" "a 64-bit integer compared with an int literal" [ Filter(gt (Col "big") (int 5)) ]
          wide
              "int64-filter-value"
              "a 64-bit integer equal to a bound 64-bit value that no double holds"
              [ Filter(eq (Col "big") (big 9007199254740993L)) ]
          wide
              "int64-filter-int-column"
              "a 64-bit integer compared with an int column: equal values compare equal"
              [ Filter(Binary(Le, Col "big", Col "small")) ]
          wide
              "int64-filter-decimal"
              "a 64-bit integer compared with a decimal column and a decimal value, exactly"
              [ Filter(Binary(Lt, Col "big", Col "amt"))
                Filter(ge (Col "big") (Lit(Decimal "-2147483648.5"))) ]
          wide
              "int64-filter-float-local"
              "a 64-bit integer compared with a float: refused by the reference, so never lowered"
              [ Filter(gt (Col "big") (Col "w")) ]
          wide "int64-null-test" "the rows whose 64-bit integer is null" [ Filter(IsNull(Col "big")) ]
          { (ordered
                "int64-page-asc"
                "a page by a 64-bit integer ascending: the smallest first, the null last"
                [ Sort [ Slot.Lit "big", Asc ]; Limit(Slot.Lit 11, Slot.Lit 0) ]) with
              Source = "wide" }
          { (ordered
                "int64-page-desc"
                "a page by a 64-bit integer descending, skipping one row: the null still last"
                [ Sort [ Slot.Lit "big", Desc ]; Limit(Slot.Lit 4, Slot.Lit 1) ]) with
              Source = "wide" }
          wide
              "int64-group-key"
              "a 64-bit integer as a grouping key: equal values are one group, the null one more"
              [ GroupBy([ "ref" ], [ agg "n" Count "id" ]) ]
          wide
              "int64-extremes-and-counts"
              "the minimum, the maximum and the counts of a 64-bit integer per group: the counts are ints"
              [ GroupBy(
                    [ "grp" ],
                    [ agg "lo" Min "big"
                      agg "hi" Max "big"
                      agg "n" Count "big"
                      agg "kinds" CountDistinct "big" ]
                ) ]
          wide
              "int64-distinct"
              "the 64-bit integer keys, each once: a null is one value"
              [ Project [ "ref", "ref" ]; Distinct ]
          wide
              "int64-join"
              "a join on two 64-bit integer keys, past the 32-bit range and of both signs"
              [ Join(Ref "anchors", [ "ref", "key" ], Inner) ]
          wide
              "int64-cast-int"
              "an int cast to a 64-bit integer, its two extremes included"
              [ Derive("widened", Cast(Int64Type, Col "small"))
                Project [ "id", "id"; "widened", "widened" ] ]
          wide
              "int64-sum-local"
              "a sum of a 64-bit integer per group whose running totals stay inside 64 bits: kept local"
              [ Filter(ge (Col "grp") (int 2))
                GroupBy([ "grp" ], [ agg "total" Sum "big" ]) ]
          wide
              "int64-sum-running-total-local"
              "a group whose running total leaves 64 bits at its second row though its whole total is 0: refused"
              [ GroupBy([ "grp" ], [ agg "total" Sum "big" ]) ]
          wide
              "int64-sum-overflow-local"
              "a sum past 64 bits is refused, with its exact total, as the reference refuses it"
              [ Filter(gt (Col "big") (int 0)); GroupBy([], [ agg "total" Sum "big" ]) ]
          wide
              "int64-mean-local"
              "a mean of 64-bit integers past 2^53, each read at its nearest double: kept local"
              [ Filter(ge (Col "grp") (int 2)); GroupBy([ "grp" ], [ agg "avg" Mean "big" ]) ]
          wide
              "int64-arithmetic-local"
              "a 64-bit integer plus an int: exact in the reference and refused past 64 bits, so kept local"
              [ Filter(ge (Col "grp") (int 2))
                Derive("next", Binary(Add, Col "big", int 1)) ]
          fixture
              "int64-window-local"
              "the previous 64-bit key in key order: an engine dialect lowers no window reading one"
              "anchors"
              [ Window
                    { PartitionBy = []
                      OrderBy = [ "key", Asc ]
                      Fn = Lag
                      Of = "key"
                      As = "prev" } ]
          fixture
              "int64-window-order-key"
              "a row number ordered by a 64-bit key, the extremes first and last"
              "anchors"
              [ Window
                    { PartitionBy = []
                      OrderBy = [ "key", Asc ]
                      Fn = RowNumber
                      Of = "key"
                      As = "rn" } ] ]

    /// An int sum past 32 bits, whatever step follows it (DECISIONS.md D47). Each pipeline groups a table
    /// in which one group's int sum passes 32 bits, then runs a step after the grouping; the reference
    /// refuses at the grouping, so every one expects the refusal. Each has its control (`-control`): the
    /// same steps over the same table with the group past 32 bits filtered out before the grouping, which
    /// answers.
    let intSums: Fixture list =
        let total = GroupBy([ "g" ], [ agg "total" Sum "v" ])

        // The fixture groups `source` and runs `after`; its control filters by `spared` first. `pipeline`
        // closes the steps as the fixture reads them.
        let pair
            (id: string)
            (description: string)
            (source: string)
            (spared: ColExpr)
            (after: Transform list)
            (pipeline: Transform list -> Fixture)
            =
            [ { pipeline (total :: after) with
                  Id = id
                  Description = description
                  Source = source }
              { pipeline (Filter spared :: total :: after) with
                  Id = id + "-control"
                  Description = description + "; the control, every sum inside int32"
                  Source = source } ]

        let read (after: Transform list) = fixture "" "" "" after

        let tallied id description after =
            pair id description "tallies" (Binary(Ne, Col "g", int 1)) after read

        let paged (after: Transform list) =
            { fixture "" "" "" [] with
                Pipeline = after }

        let perGroup =
            operand "tally_sums" "tallies" [ GroupBy([ "g" ], [ agg "total" Sum "v" ]) ]

        let perGroupSpared =
            operand
                "tally_sums"
                "tallies"
                [ Filter(Binary(Ne, Col "g", int 1))
                  GroupBy([ "g" ], [ agg "total" Sum "v" ]) ]

        let fromBands (id: string) (description: string) (kind: JoinKind) =
            let joined o suffix =
                { fixture
                      (id + suffix)
                      (description
                       + (if suffix = "" then
                              ""
                          else
                              "; the control, every sum inside int32"))
                      "bands"
                      [ Join(Ref "tally_sums", [ "id", "g" ], kind) ] with
                    Operands = [ o ] }

            [ joined perGroup ""; joined perGroupSpared "-control" ]

        let window =
            Window
                { PartitionBy = [ "total" ]
                  OrderBy = [ "g", Asc ]
                  Fn = RowNumber
                  Of = "g"
                  As = "r" }

        tallied
            "intsum-filter-sum"
            "a filter on the sum drops the group past int32"
            [ Filter(Binary(Lt, Col "total", int 100)) ]
        @ tallied
            "intsum-filter-key"
            "a filter on the key drops the group past int32"
            [ Filter(Binary(Ne, Col "g", int 1)) ]
        @ pair
            "intsum-page"
            "a sorted page leaves the group past int32 out"
            "tallies"
            (Binary(Ne, Col "g", int 1))
            [ Sort [ Slot.Lit "g", Desc ]; Limit(Slot.Lit 1, Slot.Lit 0) ]
            paged
        @ tallied
            "intsum-keyless-count"
            "a filter on the sum drops the group past int32, then a keyless count"
            [ Filter(Binary(Lt, Col "total", int 100)); GroupBy([], [ agg "n" Count "g" ]) ]
        @ tallied "intsum-project" "a projection leaves the sum out" [ Project [ "g", "g" ] ]
        @ tallied
            "intsum-derive-project"
            "a derive reads the sum, and a projection keeps the derived column and not the sum"
            [ Derive("large", Binary(Gt, Col "total", int 100))
              Project [ "g", "g"; "large", "large" ] ]
        @ tallied
            "intsum-join-inner"
            "an inner join drops the group past int32, which no band matches"
            [ Join(Ref "bands", [ "g", "id" ], Inner) ]
        @ tallied
            "intsum-join-semi"
            "a semi join drops the group past int32, which no band matches"
            [ Join(Ref "bands", [ "g", "id" ], Semi) ]
        @ fromBands "intsum-operand-inner" "bands inner-joined to a grouped operand whose int sum passes int32" Inner
        @ fromBands "intsum-operand-left" "bands left-joined to a grouped operand whose int sum passes int32" Left
        @ fromBands
            "intsum-operand-semi"
            "bands semi-joined to a grouped operand whose int sum passes int32: no operand column is kept"
            Semi
        @ fromBands
            "intsum-operand-anti"
            "bands anti-joined to a grouped operand whose int sum passes int32: no operand column is kept"
            Anti
        @ tallied
            "intsum-min"
            "a second grouping takes the least sum, which hides a sum past int32"
            [ GroupBy([], [ agg "m" Min "total" ]) ]
        @ tallied
            "intsum-count"
            "a second grouping counts the sums and reads none of them"
            [ GroupBy([], [ agg "n" Count "total" ]) ]
        @ pair
            "intsum-max-negative"
            "a second grouping takes the greatest sum, which hides a sum below -2^31"
            "swings"
            (Binary(Ne, Col "g", int 1))
            [ GroupBy([], [ agg "m" Max "total" ]) ]
            read
        @ pair
            "intsum-sum-cancels"
            "a second grouping totals the sums, and a sum below -2^31 cancels against the rest"
            "swings"
            (Binary(Eq, Col "g", int 3))
            [ GroupBy([], [ agg "s" Sum "total" ]) ]
            read
        // Steps that keep every row and every sum: each lowers, and the refusal survives it.
        @ tallied
            "intsum-regroup"
            "a second grouping keyed on the sum keeps every sum"
            [ GroupBy([ "total" ], [ agg "n" Count "g" ]) ]
        @ tallied
            "intsum-distinct"
            "a distinct over the sums keeps every sum"
            [ Project [ "total", "total" ]; Distinct ]
        @ tallied "intsum-window" "a window partitioned by the sum keeps every row and the sum" [ window ]
        @ tallied "intsum-keyed" "a keyed int sum as the last step" []

    /// Every fixture of the kit.
    let all: Fixture list =
        subset
        @ differences
        @ refusals
        @ derives
        @ grouped
        @ counts
        @ staged
        @ seeded
        @ windows
        @ quotients
        @ calendar
        @ distincts
        @ int64s
        @ intSums

    // ---- reads above a row cap (DECISIONS.md D36) ----

    /// The capped ceiling: below the eight rows of `orders`, so a read with steps left after the split
    /// meets a statement whose rows were cut.
    let cappedCeiling = 3

    /// The seed's model under the capped ceiling. Its tables are the seed's, so a host seeded with
    /// `physical` serves both.
    let cappedModel: ModelNode =
        { model with
            Children =
                model.Children
                |> List.map (fun n ->
                    match n.Kind with
                    | NodeKind.Limit l ->
                        { n with
                            Kind = NodeKind.Limit { l with MaxRows = cappedCeiling } }
                    | _ -> n) }

    /// The reads over `orders` under `cappedModel`, each ending in a limit within its ceiling: run by
    /// `Kit.runCapped` under the cut law (`PlacementLaws.cutVerdict`), never by `Kit.run`, and not
    /// emitted. Over the reference, steps that read across rows are refused, steps that work row by row
    /// are trimmed or refused for want of rows, and reads within the cap agree.
    let capped: Fixture list =
        let read (id: string) (description: string) (pipeline: Transform list) =
            { fixture id description "orders" [] with
                Pipeline = pipeline }

        let running =
            Window
                { PartitionBy = []
                  OrderBy = [ "id", Asc ]
                  Fn = CumulSum
                  Of = "qty"
                  As = "run" }

        let lowerChannel = fn Lower [ Col "channel" ]

        let spans (id: string) (description: string) (pipeline: Transform list) =
            { read id description pipeline with
                Source = "spans" }

        let perGroup = GroupBy([ "g" ], [ agg "total" Sum "v" ])

        [ read
              "capped-sort-window"
              "a sort that does not lower, then a running sum: reads across the cut rows"
              [ Sort [ Slot.Lit "id", Asc ]; running; Limit(Slot.Lit 2, Slot.Lit 0) ]
          read
              "capped-distinct"
              "a distinct that lowers (D45): nothing reads across rows after the split, so the closing limit is kept"
              [ Project [ "channel", "channel" ]; Distinct; Limit(Slot.Lit 3, Slot.Lit 0) ]
          read
              "capped-distinct-local"
              "a distinct over a float, which never lowers: left after the split, it reads across the cut rows"
              [ Project [ "price", "price" ]; Distinct; Limit(Slot.Lit 3, Slot.Lit 0) ]
          read
              "capped-pivot"
              "a pivot left after the split: reads across the cut rows"
              [ Pivot
                    { Index = [ "flag" ]
                      On = "channel"
                      Values = "qty"
                      Agg = Sum }
                Limit(Slot.Lit 2, Slot.Lit 0) ]
          read
              "capped-row-by-row"
              "a filter and a derive that work row by row, a closing limit the rows kept fill, and a projection"
              [ Filter(Binary(Ne, lowerChannel, str "phone"))
                Derive("twice", Binary(Mul, Col "qty", int 2))
                Limit(Slot.Lit 2, Slot.Lit 0)
                Project [ "id", "id"; "twice", "twice" ] ]
          read
              "capped-short"
              "a filter that may leave the rows kept short of the closing limit"
              [ Filter(eq lowerChannel (str "phone")); Limit(Slot.Lit 1, Slot.Lit 0) ]
          read
              "capped-within"
              "a filter that lowers to the cap exactly, then a sort and a running sum: nothing cut"
              [ Filter(Binary(Le, Col "id", int cappedCeiling))
                Sort [ Slot.Lit "id", Asc ]
                running
                Limit(Slot.Lit 2, Slot.Lit 0) ]
          read
              "capped-page"
              "a page that lowers whole: nothing left, nothing cut"
              (page (Slot.Lit "id") Asc (Slot.Lit 2) (Slot.Lit 0))
          // An int sum past 32 bits in a group a cut statement leaves out (DECISIONS.md D47): the reference
          // refuses at the grouping, so the read is refused, by the reference's refusal or by name.
          spans
              "capped-intsum-derive"
              "a grouping with an int sum past int32, a derive that stays local and a closing limit: the cut leaves the group out"
              [ perGroup
                Derive("half", Binary(Div, Col "total", int 2))
                Limit(Slot.Lit 2, Slot.Lit 0) ]
          spans
              "capped-intsum-limit"
              "a grouping with an int sum past int32 and a closing limit alone: the limit leaves the group out"
              [ perGroup; Limit(Slot.Lit 2, Slot.Lit 0) ]
          spans
              "capped-intsum-within"
              "the control: the groups inside int32 and within the cap, answered"
              [ Filter(Binary(Le, Col "g", int 2)); perGroup; Limit(Slot.Lit 2, Slot.Lit 0) ]
          spans
              "capped-intsum-over-cap"
              "the control: every sum inside int32, more groups than the cap"
              [ Filter(Binary(Lt, Col "g", int 9)); perGroup; Limit(Slot.Lit 2, Slot.Lit 0) ] ]
