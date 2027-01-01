namespace Fuaran.DB.Dialect

open System
open System.Globalization
open System.Numerics
open System.Text.RegularExpressions
open Fuaran.Core
open Fuaran.Compute
open Fuaran.DB.Provider

/// The DuckDB dialect (`impl=Fuaran.DB.Provider.Dialect:Fuaran.DB.Dialect.DuckDb`, Phase 77):
/// how a statement is spelled for DuckDB, which constructs it refuses and why, and how a host binds
/// a parameter and decodes a result cell. Nothing here opens a connection or names a driver type: a
/// host binds `parameterValue` and hands each result cell, as the driver read it, to `decodeCell`.
///
/// Every function, operator and aggregate of the algebra is matched below with no catch-all, either
/// mapped or refused with its reason (DECISIONS.md D33). The README names each refusal and each
/// difference the dialect pins.
[<RequireQualifiedAccess>]
module DuckDb =

    /// `"name"`, with a double quote doubled: total over any text.
    let quote (identifier: string) : string =
        "\"" + identifier.Replace("\"", "\"\"") + "\""

    /// `$1`, `$2`, …: the positional marker for the 0-based ordinal.
    let marker (ordinal: int) : string = "$" + string (ordinal + 1)

    /// The collation a string is read under: binary byte order over UTF-8, which is code-point order.
    let collation = "\"POSIX\""

    /// Why a column type has no engine type that holds it exactly across .NET binding, or `None`.
    /// DuckDB's default `TIMESTAMP` keeps six fractional digits (1 microsecond) and .NET `DateTime`
    /// keeps 100 ns ticks, so a nanosecond timestamp cannot round-trip without truncation.
    let typeRefusal (t: ColumnType) : string option =
        match t with
        | TimestampType TimeUnit.Nanoseconds ->
            Some
                "a nanosecond timestamp: DuckDB's standard TIMESTAMP and .NET DateTime binding do not preserve 1 ns precision without truncation"
        | TimestampType _
        | IntType
        | FloatType
        | BoolType
        | StringType
        | DateType
        | DecimalType
        | Int64Type -> None

    /// The engine type a column of this type is held in, and a parameter of it is declared as. The
    /// exact decimal is `DECIMAL(38, 10)`: thirty-eight digits, ten of them after the point (bare
    /// `DECIMAL` in DuckDB defaults to `DECIMAL(18, 3)`). A timestamp keeps the unit its precision
    /// states (`TIMESTAMP_S`, `TIMESTAMP_MS`, `TIMESTAMP`); a nanosecond one, which `typeRefusal`
    /// refuses, is spelled at `TIMESTAMP`.
    let mapType (t: ColumnType) : string =
        match t with
        | IntType -> "INTEGER"
        | FloatType -> "DOUBLE"
        | BoolType -> "BOOLEAN"
        | StringType -> "VARCHAR"
        | DateType -> "DATE"
        | TimestampType TimeUnit.Seconds -> "TIMESTAMP_S"
        | TimestampType TimeUnit.Milliseconds -> "TIMESTAMP_MS"
        | TimestampType TimeUnit.Microseconds
        | TimestampType TimeUnit.Nanoseconds -> "TIMESTAMP"
        | DecimalType -> "DECIMAL(38, 10)"
        | Int64Type -> "BIGINT"

    let private modifiers = Regex(@"\([^)]*\)")

    /// The other direction: the column type an engine type name reads as, ignoring its length and
    /// scale, or `None` for a type the columnar model has no column for (`HUGEINT`, which outgrows
    /// 64 bits; the unsigned integers; `TIMESTAMPTZ` / `TIMESTAMP WITH TIME ZONE`, which carries an
    /// offset; `BLOB`, `UUID`, nested types and the rest). `BIGINT` is the 64-bit integer
    /// (DECISIONS.md D46).
    let columnType (engineType: string) : ColumnType option =
        let t = engineType.Trim().ToLowerInvariant()

        let name =
            modifiers.Replace(t, "").Split(' ', StringSplitOptions.RemoveEmptyEntries)
            |> String.concat " "

        match name with
        | "integer"
        | "int"
        | "int4"
        | "signed"
        | "smallint"
        | "int2"
        | "short"
        | "tinyint"
        | "int1" -> Some IntType
        | "bigint"
        | "int8"
        | "long" -> Some Int64Type
        | "double"
        | "float8"
        | "real"
        | "float4"
        | "float" -> Some FloatType
        | "boolean"
        | "bool"
        | "logical" -> Some BoolType
        | "varchar"
        | "text"
        | "string"
        | "character varying" -> Some StringType
        | "date" -> Some DateType
        | "timestamp_s" -> Some(TimestampType TimeUnit.Seconds)
        | "timestamp_ms" -> Some(TimestampType TimeUnit.Milliseconds)
        | "timestamp"
        | "timestamp without time zone"
        | "datetime" -> Some(TimestampType TimeUnit.Microseconds)
        | "timestamp_ns" -> Some(TimestampType TimeUnit.Nanoseconds)
        | "decimal"
        | "numeric" -> Some DecimalType
        | _ -> None

    /// A value read into the statement: a string cast to VARCHAR and read under the POSIX (binary)
    /// collation, so it compares, groups and orders by code point regardless of column or database
    /// collation — and so a bound NULL parameter (`SQLNULL` in DuckDB) is typed as VARCHAR before
    /// applying the collation; any other value as it is.
    let readValue (t: ColumnType) (value: string) : string =
        match t with
        | StringType -> "(CAST(" + value + " AS VARCHAR) COLLATE " + collation + ")"
        | IntType
        | FloatType
        | BoolType
        | DateType
        | TimestampType _
        | DecimalType
        | Int64Type -> value

    let private call (name: string) (args: string list) =
        name + "(" + String.concat ", " args + ")"

    let private binary (op: string) (args: string list) =
        match args with
        | [ a; b ] -> "(" + a + " " + op + " " + b + ")"
        | _ -> call op args

    let private one (args: string list) =
        match args with
        | [ a ] -> a
        | _ -> String.concat ", " args

    // ---- windows (DECISIONS.md D39) ----

    /// Why a window function is not lowered, or `None` where DuckDB computes it as the reference does:
    /// each function on its own conformance fixture.
    let private windowRefusal (fn: WindowFn) (reads: ColumnType option) (order: (ColumnType * SortDir) list) =
        if order |> List.exists (fun (ty, _) -> ty = StringType) then
            Some "DuckDB orders strings by code point, where the reference orders them by UTF-16 code unit"
        else
            match fn, reads with
            // A window reading a 64-bit integer (DECISIONS.md D46): the reference's running total over
            // one is exact and refuses past 64 bits in its own words, row by row; none is measured.
            | (Lag | Lead | CumulSum | RollingSum | CumulMax | CumulMin | RollingMean), Some Int64Type ->
                Some "not measured: no fixture shows a window reading a 64-bit integer agree with the reference"
            | (RowNumber | Rank | DenseRank | CompetitionRank | Lag | Lead), _ -> None
            | (CumulSum | RollingSum), Some DecimalType -> None
            | (CumulSum | RollingSum), _ ->
                Some
                    "the reference totals an integer or float column in floating point, row by row, where DuckDB sums a frame exactly or in its own order"
            | (CumulMax | CumulMin), Some(IntType | DecimalType | DateType) -> None
            | (CumulMax | CumulMin), _ ->
                Some "not measured: no fixture shows DuckDB's running extreme agree with the reference over this type"
            | RollingMean, _ ->
                Some "the reference averages a trailing frame in floating point, summed in its own order; not measured"
            | NTile _, _ -> Some "the bucket count is a value, which the provider binds no parameter for"

    /// A window function over its rendered operands: the column it reads, then its partition and order
    /// keys, ordered with nulls last in either direction, over the reference's own frame.
    let private windowCall
        (fn: WindowFn)
        (reads: ColumnType option)
        (partition: ColumnType list)
        (order: (ColumnType * SortDir) list)
        (args: string list)
        : string =
        let value, parts, keys = WindowOperands.split reads partition order args
        let v = Option.defaultValue "" value

        let over =
            [ if not (List.isEmpty parts) then
                  "PARTITION BY " + String.concat ", " parts
              if not (List.isEmpty keys) then
                  "ORDER BY "
                  + (keys
                     |> List.map (fun (k, dir) -> k + (if dir = Asc then " ASC" else " DESC") + " NULLS LAST")
                     |> String.concat ", ")
              yield! Option.toList (WindowOperands.frame fn) ]
            |> String.concat " "

        let call name = name + " OVER (" + over + ")"

        match fn with
        | RowNumber -> call "row_number()"
        | Rank
        | DenseRank -> call "dense_rank()"
        | CompetitionRank -> call "rank()"
        | Lag -> call ("lag(" + v + ")")
        | Lead -> call ("lead(" + v + ")")
        // The reference's running total starts from zero, so a prefix of nulls totals zero, not null.
        | CumulSum -> "COALESCE(" + call ("sum(" + v + ")") + ", 0)"
        | RollingSum -> call ("sum(" + v + ")")
        | CumulMax -> call ("max(" + v + ")")
        | CumulMin -> call ("min(" + v + ")")
        // Refused above; spelled for totality only, and never reached.
        | RollingMean -> call ("avg(" + v + ")")
        | NTile _ -> call "ntile()"

    // ---- the exact rounding (DECISIONS.md D41) ----

    /// The places DuckDB holds an exact decimal at: `DECIMAL(38, 10)`.
    let private decimalScale = 10

    /// Why an exact rounding is not lowered, or `None` where the route computes the reference's answer.
    let private roundingRefusal (scale: int) (operands: ColumnType list) (places: int) : string option =
        if operands |> List.exists (fun t -> t <> IntType && t <> DecimalType) then
            Some "an exact rounding reads an int or a decimal; the reference refuses any other operand"
        elif scale > decimalScale then
            Some(
                sprintf
                    "DuckDB holds an exact decimal as DECIMAL(38, 10), so a rounding to %d places would leave the type every decimal of the statement is held in"
                    scale
            )
        elif places > decimalScale then
            Some(
                sprintf
                    "a decimal value written to %d places reaches the rounding, and DuckDB's route reads each operand at DECIMAL(38, 10), which would round it first"
                    places
            )
        else
            None

    /// An operand as an exact HUGEINT and the places it was scaled by: an int as it is; a decimal at its
    /// ten places, its integer and fractional parts converted apart so no conversion rounds. A decimal
    /// computed to more places, which no written value reaches (`roundingRefusal`), raises rather than
    /// being rounded.
    let private unscaled (ty: ColumnType) (x: string) : string * int =
        match ty with
        | DecimalType ->
            let x10 = "CAST(" + x + " AS DECIMAL(38, 10))"

            "(CASE WHEN "
            + x
            + " IS NULL OR "
            + x10
            + " = "
            + x
            + " THEN CAST(trunc("
            + x10
            + ") AS HUGEINT) * "
            + ExactRounding.power decimalScale
            + " + CAST(("
            + x10
            + " - trunc("
            + x10
            + ")) * "
            + ExactRounding.power decimalScale
            + " AS HUGEINT) ELSE error('an operand of an exact rounding carries more than ten places') END)",
            decimalScale
        // A 64-bit integer never reaches a rounding: the provider admits an int or a decimal operand.
        | IntType
        | Int64Type
        | FloatType
        | BoolType
        | StringType
        | DateType
        | TimestampType _ -> "CAST(" + x + " AS HUGEINT)", 0

    /// The exact rounding over its rendered operands (D41): both operands as HUGEINT integers, the
    /// dividend scaled so their quotient is the answer times `10^scale`, divided with `//` and `%`
    /// (truncated toward zero, null over a zero divisor), rounded once by the remainder, and read back
    /// as `DECIMAL(38, 10)`. An integer past HUGEINT, or an answer past `DECIMAL(38, 10)`, raises.
    let private roundingCall (mode: RoundingMode) (scale: int) (operands: ColumnType list) (args: string list) =
        let n0, sa, divisor =
            match Seq.zip operands args |> List.ofSeq with
            | (ta, a) :: rest ->
                let n0, sa = unscaled ta a
                n0, sa, rest |> List.tryHead |> Option.map (fun (tb, b) -> unscaled tb b)
            | [] -> "NULL", 0, None

        let d0, sb = divisor |> Option.defaultValue ("CAST(1 AS HUGEINT)", 0)
        let e = sb - sa + scale

        let n =
            if e > 0 then
                "(" + n0 + " * " + ExactRounding.power e + ")"
            else
                n0

        let d =
            if e < 0 then
                "(" + d0 + " * " + ExactRounding.power -e + ")"
            else
                d0

        let back (adjusted: string) =
            if scale = 0 then
                "CAST(" + adjusted + " AS DECIMAL(38, 10))"
            else
                "CAST(CAST("
                + adjusted
                + " AS DECIMAL(38, 0)) * "
                + ExactRounding.fraction scale
                + " AS DECIMAL(38, 10))"

        ExactRounding.subquery mode n d "fq_n // fq_d" "fq_n % fq_d" back

    /// Why each construct the dialect does not lower is refused. `None`: it lowers.
    let rec refuses (c: Construct) : string option =
        match c with
        | Construct.Function f ->
            match f with
            | Abs
            | Round
            | Floor
            | Ceil
            | Trim
            | Sqrt
            | Replace -> None
            | Lower
            | Upper ->
                Some
                    "DuckDB folds case by ASCII / Unicode rules that differ from the invariant culture under binary collation"
            | Length -> Some "DuckDB's length counts code points, where the reference counts UTF-16 code units"
            | Substr ->
                Some "DuckDB's substr counts code points from 1, where the reference counts UTF-16 code units from 0"
            | DatePart ->
                Some
                    "date truncation: the reference reads a component from the first ten characters of its operand's text, a string among them, and DuckDB's date_part takes a date or timestamp"
            // A day, a month, a quarter or a year begins where the reference's does, and a week on the
            // Monday, as the reference's (DECISIONS.md D42).
            | DateTrunc -> None
            | DateDiffDays ->
                Some
                    "date truncation: the reference reads each operand's day from the first ten characters of its text, a string among them, and DuckDB's datediff requires typed date or timestamp operands"
            | Concat ->
                Some
                    "DuckDB's concat reads a null as empty, and renders a non-string by its own output format rather than the reference's"
            | IndexOf ->
                Some "DuckDB's instr counts code points from 1, where the reference counts UTF-16 code units from 0"
            | Least
            | Greatest -> Some "DuckDB's least and greatest skip a null argument, where the reference propagates it"
            | Pow
            | Exp
            | Ln
            | Log10 ->
                Some
                    "not lowered: no pinned conformance fixture shows DuckDB's pow, exp, ln and log10 agree with the reference on a domain edge or in the last place"
        | Construct.Operator op ->
            match op with
            | Add
            | Sub
            | Mul
            | Eq
            | Ne
            | Lt
            | Le
            | Gt
            | Ge
            | And
            | Or
            | Contains
            | StartsWith
            | EndsWith -> None
            | Div ->
                Some
                    "integer division and decimal scale: DuckDB returns Infinity/NaN on float zero division and scales a decimal quotient by its own rule, where the reference answers null on zero and keeps exact decimal scale"
            | Mod -> Some "DuckDB's modulo semantics on zero divisor and non-integers differ from the reference"
        | Construct.Aggregate fn ->
            match fn with
            | Sum
            | Mean
            | Min
            | Max
            | Count
            | CountDistinct
            | WeightedSum
            | WeightedMean
            | WeightedVariance
            | EffectiveN -> None
            | Median -> Some "DuckDB's median answers a double or engine-typed result; not measured"
            | StdDev -> Some "DuckDB's stddev_pop sums in the engine's order; not measured"
            | First
            | Last -> Some "an aggregate over a relation reads no row order"
        | Construct.Join kind ->
            match kind with
            | Inner
            | Left
            | Right
            | Outer
            | Semi
            | Anti -> None
        | Construct.Parameter ty ->
            match ty with
            | IntType
            | FloatType
            | BoolType
            | StringType
            | DateType
            | DecimalType
            | Int64Type -> None
            | TimestampType _ -> typeRefusal ty
        // The provider asks only about the conversions its declared subset admits (int -> float,
        // int -> bool, bool -> int, DECISIONS.md D15.2, an instant to its day, D42, and an int to a
        // 64-bit integer, D46); each means in DuckDB what it means in the reference: a timestamp without
        // a zone cast to a date is its calendar day, and an int cast to BIGINT is the same integer. Every
        // other target is refused by name.
        | Construct.Cast ty ->
            match ty with
            | IntType
            | FloatType
            | BoolType
            | DateType
            | Int64Type -> None
            | StringType -> Some "DuckDB's CAST to VARCHAR formats a float and a boolean by its own rules"
            | DecimalType -> Some "DuckDB's CAST to DECIMAL takes the declared scale, DECIMAL(38, 10)"
            | TimestampType _ -> Some "DuckDB's CAST to a timestamp parses strings and formats by its own rules"
        | Construct.Rounding(_, scale, operands, places) -> roundingRefusal scale operands places
        | Construct.EmptyList -> Some "DuckDB cannot spell IN ()"
        // Outside the declared subset; the lowering excludes it before a dialect is asked.
        | Construct.Interpolation -> Some "an interpolation is evaluated locally"
        // DuckDB caps DECIMAL precision at 38 digits (`DECIMAL(38, 10) * DECIMAL(38, 10)` exceeds
        // precision 38 and fails or loses scale, whereas the reference evaluator is exact).
        | Construct.DecimalOperator(op, (lp, ls), (rp, rs)) ->
            match op with
            | Mul when lp + rp > 38 && ls + rs > 0 ->
                Some(
                    sprintf
                        "decimal product precision overflow: DuckDB caps DECIMAL at 38 digits, so DECIMAL(%d,%d) * DECIMAL(%d,%d) exceeds maximum precision where the reference is exact"
                        lp
                        ls
                        rp
                        rs
                )
            | _ -> refuses (Construct.Operator op)
        // The one write (DECISIONS.md D34): DuckDB binds a statement's parameters in process, with no
        // ceiling on their number or on a VALUES list's rows.
        | Construct.Append _ -> None
        | Construct.Window(fn, reads, _, order) -> windowRefusal fn reads order
        // A distinct's comparison of a column (DECISIONS.md D45): strings are read under the binary
        // collation, so every type the provider asks about compares as the reference compares it.
        | Construct.Distinct _ -> None

    /// A function or an operator over rendered arguments; only what `refuses` admits is reached.
    let rec private render (c: Construct) (args: string list) : string =
        match c with
        | Construct.Function f ->
            match f with
            | Abs -> call "abs" args
            // The reference rounds a tie away from zero, reading the fraction exactly (DECISIONS.md D50):
            // a half added first would round the sum, and so answer 1 at 0.49999999999999994.
            | Round ->
                let x = one args

                $"(sign({x}) * (floor(abs({x})) + CASE WHEN abs({x}) - floor(abs({x})) >= 0.5 THEN 1 ELSE 0 END))"
            | Floor -> call "floor" args
            | Ceil -> call "ceil" args
            // The reference trims its pinned ASCII set, not every space-like character.
            | Trim -> "trim(" + one args + ", chr(32) || chr(9) || chr(13) || chr(10))"
            // A negative root is null in the reference; sqrt raises on one.
            | Sqrt -> "(CASE WHEN " + one args + " < 0 THEN NULL ELSE sqrt(" + one args + ") END)"
            // replace matches literally and case-sensitively, and an empty search leaves the text as is.
            | Replace -> call "replace" args
            | Lower -> call "lower" args
            | Upper -> call "upper" args
            | Length -> call "length" args
            | Substr -> call "substr" args
            | DatePart -> call "date_part" args
            | DateDiffDays -> call "datediff" args
            // The operand as a timestamp without a zone, a date at its midnight; the truncation read back
            // as the day it begins, whichever type date_trunc answers (D42).
            | DateTrunc ->
                match args with
                | [ unit; x ] -> "CAST(date_trunc(" + unit + ", CAST(" + x + " AS TIMESTAMP)) AS DATE)"
                | _ -> call "date_trunc" args
            | Concat -> call "concat" args
            | IndexOf -> call "instr" args
            | Least -> call "least" args
            | Greatest -> call "greatest" args
            // Refused above; spelled for totality only, and never reached.
            | Pow
            | Exp
            | Ln
            | Log10 -> call ((sprintf "%A" f).ToUpperInvariant()) args
        | Construct.Operator op ->
            match op with
            | Add -> binary "+" args
            | Sub -> binary "-" args
            | Mul -> binary "*" args
            | Div -> binary "/" args
            | Mod -> binary "%" args
            | Eq -> binary "=" args
            | Ne -> binary "<>" args
            | Lt -> binary "<" args
            | Le -> binary "<=" args
            | Gt -> binary ">" args
            | Ge -> binary ">=" args
            | And -> binary "AND" args
            | Or -> binary "OR" args
            // The substring tests read no wildcard: contains, starts_with and ends_with match literally.
            | Contains -> call "contains" args
            | StartsWith -> call "starts_with" args
            | EndsWith -> call "ends_with" args
        // Aggregates render through `aggregate`, joins and parameters through the provider's renderer,
        // and the excluded constructs never reach a dialect; spelled for totality only.
        | Construct.Aggregate fn -> call ((sprintf "%A" fn).ToLowerInvariant()) args
        | Construct.Cast ty -> "CAST(" + one args + " AS " + mapType ty + ")"
        | Construct.DecimalOperator(op, _, _) -> render (Construct.Operator op) args
        | Construct.Rounding(mode, scale, operands, _) -> roundingCall mode scale operands args
        | Construct.Join _
        | Construct.Parameter _
        | Construct.EmptyList
        | Construct.Interpolation
        | Construct.Append _
        // Never rendered: a distinct is a grouping on every column (DECISIONS.md D45).
        | Construct.Distinct _ -> one args
        | Construct.Window(fn, reads, partition, order) -> windowCall fn reads partition order args

    /// An aggregate over a rendered column of this type.
    let private aggregate (fn: AggFn) (ty: ColumnType) (arg: string) : string =
        match fn with
        // count answers a BIGINT, which `decodeCell` narrows.
        | Count -> "count(" + arg + ")"
        | CountDistinct -> "count(DISTINCT " + arg + ")"
        // DuckDB's sum(INTEGER) answers a HUGEINT (BigInteger); casting to BIGINT keeps it in int64
        // so `decodeCell` refuses past int32 exactly as the reference does (and `decodeCell` also
        // handles BigInteger defensively).
        | Sum ->
            match ty with
            | IntType -> "CAST(sum(" + arg + ") AS BIGINT)"
            // The provider refuses a sum over a 64-bit integer (D46); spelled for totality only.
            | Int64Type
            | FloatType
            | DecimalType
            | BoolType
            | StringType
            | DateType
            | TimestampType _ -> "sum(" + arg + ")"
        // avg over integer/decimal answers a double when cast explicitly; the reference's mean is a float.
        | Mean -> "avg(CAST(" + arg + " AS DOUBLE))"
        | Min
        | Max ->
            match ty with
            | BoolType -> (if fn = Min then "bool_and(" else "bool_or(") + arg + ")"
            | IntType
            | FloatType
            | DecimalType
            | StringType
            | DateType
            | TimestampType _
            | Int64Type -> (if fn = Min then "min(" else "max(") + arg + ")"
        | Median
        | StdDev
        | First
        | Last
        | WeightedSum
        | WeightedMean
        | WeightedVariance
        | EffectiveN -> render (Construct.Aggregate fn) [ arg ]

    /// `ORDER BY` the keys with nulls last in either direction, then `LIMIT … OFFSET`. The provider
    /// clamps both counts at zero, and `LIMIT 0` keeps no rows.
    let private paging (keys: (string * SortDir) list) (limit: string) (offset: string) : string =
        let order =
            match keys with
            | [] -> ""
            | _ ->
                "ORDER BY "
                + (keys
                   |> List.map (fun (k, dir) -> k + (if dir = Asc then " ASC" else " DESC") + " NULLS LAST")
                   |> String.concat ", ")
                + " "

        order + "LIMIT " + limit + " OFFSET " + offset

    /// The first column of these no engine type holds exactly (`typeRefusal`), as the refusal that names it.
    let private refusedColumn (columns: (string * ColumnType) list) : string option =
        columns
        |> List.tryPick (fun (c, t) ->
            typeRefusal t
            |> Option.map (fun why -> sprintf "the column '%s' cannot be created: %s" c why))

    /// The statement that creates an append-only table (DECISIONS.md D40): `CREATE TABLE IF NOT EXISTS`,
    /// each column in its engine type, the key's columns `NOT NULL` and the declared key as the primary
    /// key. DuckDB compares a key by its bytes, whatever the session's default collation.
    let renderCreate (table: string) (form: CreateForm) : Result<string, string> =
        match refusedColumn (form.Columns |> List.map (fun c -> c.Name, c.Type)) with
        | Some why -> Error why
        | None ->
            Ok(
                "CREATE TABLE IF NOT EXISTS "
                + table
                + " ("
                + (form.Columns
                   |> List.map (fun c ->
                       quote c.Name + " " + mapType c.Type + (if c.InKey then " NOT NULL" else " NULL"))
                   |> String.concat ", ")
                + ", PRIMARY KEY ("
                + (form.Key |> List.map quote |> String.concat ", ")
                + "))"
            )

    /// DuckDB's error type `Constraint`, as its driver names it. It covers every constraint the engine
    /// keeps; a table `renderCreate` makes declares only its key and its key's `NOT NULL`, and the check
    /// refuses a null key before any statement exists, so on such a table it is the key violation.
    let keyConflictCodes = [ "Constraint" ]

    /// The dialect. A grouped operand's scan is narrowed by the keys of the relation it joins (DECISIONS.md
    /// D28): D49 withheld the narrowing on SQL Server alone, by a measurement on that engine, and the text
    /// rendered here is unchanged by it.
    let dialect: Dialect =
        { Name = "duckdb"
          QuoteIdentifier = quote
          ParameterMarker = marker
          ReadValue = readValue
          RenderFunction = render
          RenderAggregate = aggregate
          // DuckDB has a native boolean type: a boolean value is a condition, and a condition a value.
          ValueAsCondition = id
          ConditionAsValue = id
          RenderPaging = paging
          MapType = mapType
          Refuses = refuses
          // DuckDB tables and local CSV/Parquet files have no engine-wide monotonic change counter;
          // a host fingerprints local files by content hash / mtime or by row count.
          ChangeCounter = None
          RenderCreate = renderCreate
          KeyConflictCodes = keyConflictCodes }

    // ---- what a host needs to bind and to read ----

    let private dateFormat = "yyyy-MM-dd"
    let private epochTicks = DateTime(1970, 1, 1).Ticks
    let private ticksPerSecond = 10_000_000L
    let private minDateTimeSecond = -epochTicks / ticksPerSecond

    let private maxDateTimeSecond =
        (DateTime.MaxValue.Ticks - epochTicks) / ticksPerSecond

    /// A canonical timestamp as the `DateTime` the engine stores, exact to its fraction: `TIMESTAMP`
    /// keeps the microsecond. `Error` for a text that is not canonical, an instant outside
    /// `[0001-01-01, 9999-12-31]`, or a fraction finer than a microsecond.
    let private instantValue (s: string) : Result<DateTime, string> =
        match TemporalText.tryInstant TimeUnit.Nanoseconds s with
        | None -> Error(sprintf "the timestamp %s is not canonical" s)
        | Some(_, nanos) when nanos % 1000 <> 0 ->
            Error(sprintf "the timestamp %s is finer than DuckDB's standard TIMESTAMP, which keeps 1 microsecond" s)
        | Some(second, nanos) ->
            if Double.IsNaN second || Double.IsInfinity second then
                Error(sprintf "the timestamp %s is not finite" s)
            elif second < float minDateTimeSecond then
                Error(sprintf "the timestamp %s is before the year 1, which a .NET DateTime cannot hold" s)
            elif second > float maxDateTimeSecond then
                Error(sprintf "the timestamp %s is after the year 9999, which a .NET DateTime cannot hold" s)
            else
                let sec = int64 second
                let tickOffset = int64 (nanos / 100)

                if
                    sec = maxDateTimeSecond
                    && tickOffset > DateTime.MaxValue.Ticks - (epochTicks + sec * ticksPerSecond)
                then
                    Error(sprintf "the timestamp %s is after the year 9999, which a .NET DateTime cannot hold" s)
                else
                    let ticks = epochTicks + sec * ticksPerSecond + tickOffset

                    if ticks < DateTime.MinValue.Ticks || ticks > DateTime.MaxValue.Ticks then
                        Error(sprintf "the timestamp %s is outside the range a .NET DateTime holds" s)
                    else
                        Ok(DateTime(ticks, DateTimeKind.Unspecified))

    /// A `DateTime` the engine answered, as a canonical timestamp at `unit`: its fraction written at the
    /// unit, never truncated. `Error` naming the value when it is finer than the unit holds.
    let private instantText (unit: TimeUnit) (d: DateTime) : Result<string, string> =
        let sinceEpoch = d.Ticks - epochTicks

        let second =
            sinceEpoch / ticksPerSecond
            - (if sinceEpoch % ticksPerSecond < 0L then 1L else 0L)

        let nanos = (sinceEpoch - second * ticksPerSecond) * 100L
        let per = 1_000_000_000L / int64 (TimeUnit.scale unit)

        if nanos % per <> 0L then
            Error(
                sprintf
                    "the engine answered %s, finer than the column's %s"
                    (d.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff", CultureInfo.InvariantCulture))
                    (ColumnType.tag (TimestampType unit))
            )
        else
            Ok(TemporalText.instantText unit (float second) (int (nanos / per)))

    /// The value a host binds for a parameter cell: `DBNull` for a null, a `DateOnly` for a date, a
    /// `DateTime` of unspecified kind for a timestamp (exact to its microsecond fraction), a `decimal`
    /// for an exact decimal. `Error` for a non-finite float, a malformed date, a decimal outside the
    /// exact .NET decimal range, or a timestamp finer than 1 microsecond / outside `DateTime` range.
    let parameterValue (c: Cell) : Result<obj, string> =
        match c with
        | Null -> Ok(box DBNull.Value)
        | Int i -> Ok(box i)
        | Int64 v -> Ok(box v)
        | Float f when Double.IsNaN f || Double.IsInfinity f ->
            Error(
                sprintf
                    "the float %s is not finite and cannot be bound as a SQL parameter"
                    (f.ToString(CultureInfo.InvariantCulture))
            )
        | Float f -> Ok(box f)
        | Bool b -> Ok(box b)
        | Str s -> Ok(box s)
        | Date s ->
            if not (TemporalText.isCanonicalDate s) then
                Error(sprintf "the date %s is not a canonical YYYY-MM-DD date" s)
            else
                match DateOnly.TryParseExact(s, dateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None) with
                | true, d -> Ok(box d)
                | false, _ -> Error(sprintf "the date %s is outside the range a .NET DateOnly holds" s)
        | Timestamp s -> instantValue s |> Result.map box
        | Decimal s ->
            match DecimalText.tryCanonical s with
            | None -> Error(sprintf "the decimal %s is not canonical" s)
            | Some canonical ->
                let style = NumberStyles.AllowLeadingSign ||| NumberStyles.AllowDecimalPoint

                match Decimal.TryParse(canonical, style, CultureInfo.InvariantCulture) with
                | true, d when DecimalText.tryCanonical (d.ToString(CultureInfo.InvariantCulture)) = Some canonical ->
                    Ok(box d)
                | true, _ ->
                    Error(sprintf "the decimal %s cannot be represented exactly as a .NET decimal without rounding" s)
                | false, _ -> Error(sprintf "the decimal %s is outside the range a .NET decimal holds" s)

    /// A result cell as the driver read it, decoded into the column type the statement selects. An
    /// `int` column read as a 64-bit or `BigInteger` value is a `count` or a `sum`, refused past int32
    /// exactly as the reference refuses a sum; a timestamp keeps its fraction at the column's unit,
    /// and one finer than the unit is a named type error rather than truncated; a value of a shape
    /// the type does not admit is a named type error.
    let decodeCell (ty: ColumnType) (value: obj) : Result<Cell, EvalError> =
        let unexpected () =
            Error(
                TypeError(
                    sprintf
                        "the engine answered a %s where the statement selects %s"
                        (value.GetType().Name)
                        (ColumnType.tag ty)
                )
            )

        match value with
        | null -> Ok Null
        | :? DBNull -> Ok Null
        | _ ->
            match ty, value with
            | IntType, (:? int as i) -> Ok(Int i)
            | IntType, (:? int16 as i) -> Ok(Int(int i))
            | IntType, (:? sbyte as i) -> Ok(Int(int i))
            | IntType, (:? int64 as i) ->
                if i < int64 Int32.MinValue || i > int64 Int32.MaxValue then
                    Error(OverflowError("sum overflowed int32: " + string i))
                else
                    Ok(Int(int i))
            | IntType, (:? BigInteger as i) ->
                if i < BigInteger Int32.MinValue || i > BigInteger Int32.MaxValue then
                    Error(OverflowError("sum overflowed int32: " + i.ToString(CultureInfo.InvariantCulture)))
                else
                    Ok(Int(int i))
            // A 64-bit integer column, its minimum and its maximum read as BIGINT (D46).
            | Int64Type, (:? int64 as i) -> Ok(Int64 i)
            | FloatType, (:? float as f) -> Ok(Float f)
            | FloatType, (:? float32 as f) -> Ok(Float(float f))
            | BoolType, (:? bool as b) -> Ok(Bool b)
            | StringType, (:? string as s) -> Ok(Str s)
            | DateType, (:? DateOnly as d) -> Ok(Date(d.ToString(dateFormat, CultureInfo.InvariantCulture)))
            | DateType, (:? DateTime as d) -> Ok(Date(d.ToString(dateFormat, CultureInfo.InvariantCulture)))
            | TimestampType unit, (:? DateTime as d) ->
                instantText unit d |> Result.map Timestamp |> Result.mapError TypeError
            | DecimalType, (:? decimal as d) ->
                match Cell.decimal (d.ToString(CultureInfo.InvariantCulture)) with
                | Some c -> Ok c
                | None -> unexpected ()
            | DecimalType, (:? string as s) ->
                match Cell.decimal s with
                | Some c -> Ok c
                | None -> unexpected ()
            | _ -> unexpected ()

    /// The statement that creates a table of these columns, each nullable. A column no engine type
    /// holds exactly (`typeRefusal`) refuses the whole statement, naming it.
    let createTable (table: string) (columns: (string * ColumnType) list) : Result<string, string> =
        match refusedColumn columns with
        | Some why -> Error why
        | None ->
            Ok(
                "CREATE TABLE "
                + quote table
                + " ("
                + (columns
                   |> List.map (fun (c, t) -> quote c + " " + mapType t + " NULL")
                   |> String.concat ", ")
                + ")"
            )

    /// The statement that drops a table if it exists.
    let dropTable (table: string) : string = "DROP TABLE IF EXISTS " + quote table

    /// The statement that inserts one row into these columns, its values the markers `$1` onwards.
    let insertRow (table: string) (columns: string list) : string =
        "INSERT INTO "
        + quote table
        + " ("
        + (columns |> List.map quote |> String.concat ", ")
        + ") VALUES ("
        + (columns |> List.mapi (fun i _ -> marker i) |> String.concat ", ")
        + ")"
