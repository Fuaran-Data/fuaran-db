namespace Fuaran.DB.Dialect

open System
open System.Globalization
open System.Text.RegularExpressions
open Fuaran.Core
open Fuaran.Compute
open Fuaran.DB.Provider

/// The PostgreSQL dialect (`impl=Fuaran.DB.Provider.Dialect:Fuaran.DB.Dialect.PostgreSql`, Phase 1906):
/// how a statement is spelled for PostgreSQL, which constructs it refuses and why, and how a host binds
/// a parameter and decodes a result cell. Nothing here opens a connection or names a driver type: a host
/// binds `parameterValue` and hands each result cell, as the driver read it, to `decodeCell`.
///
/// Every function, operator and aggregate of the algebra is matched below with no catch-all, either
/// mapped or refused with its reason (DECISIONS.md D11). The README names each refusal and each
/// difference the dialect pins.
[<RequireQualifiedAccess>]
module PostgreSql =

    /// `"name"`, with a double quote doubled: total over any text. A quoted identifier keeps its case;
    /// PostgreSQL folds only an unquoted one, and the provider never writes one.
    let quote (identifier: string) : string =
        "\"" + identifier.Replace("\"", "\"\"") + "\""

    /// `$1`, `$2`, …: the positional marker for the 0-based ordinal.
    let marker (ordinal: int) : string = "$" + string (ordinal + 1)

    /// The collation a string is read under: byte order over UTF-8, which is code point order.
    let collation = "\"C\""

    /// Why a column type has no engine type that holds it exactly, or `None`. `timestamp` keeps at
    /// most six fractional digits (1 microsecond), so a nanosecond timestamp would be rounded.
    let typeRefusal (t: ColumnType) : string option =
        match t with
        | TimestampType TimeUnit.Nanoseconds ->
            Some "a nanosecond timestamp: PostgreSQL's timestamp keeps at most six fractional digits (1 microsecond)"
        | TimestampType _
        | IntType
        | FloatType
        | BoolType
        | StringType
        | DateType
        | DecimalType
        | Int64Type -> None

    /// The engine type a column of this type is held in, and a parameter of it is declared as. The
    /// exact decimal is an unconstrained `numeric`, which holds the reference's value exactly. A
    /// timestamp keeps the fractional digits its unit states (`timestamp(0)`, `(3)`, `(6)`); a
    /// nanosecond one, which `typeRefusal` refuses, is spelled at the engine's finest, `timestamp(6)`.
    let mapType (t: ColumnType) : string =
        match t with
        | IntType -> "integer"
        | FloatType -> "double precision"
        | BoolType -> "boolean"
        | StringType -> "text"
        | DateType -> "date"
        | TimestampType TimeUnit.Seconds -> "timestamp(0) without time zone"
        | TimestampType TimeUnit.Milliseconds -> "timestamp(3) without time zone"
        | TimestampType TimeUnit.Microseconds
        | TimestampType TimeUnit.Nanoseconds -> "timestamp(6) without time zone"
        | DecimalType -> "numeric"
        | Int64Type -> "bigint"

    let private modifiers = Regex(@"\([^)]*\)")
    let private precisionOf = Regex(@"\(\s*(\d+)\s*\)")

    /// The other direction: the column type an engine type name reads as, ignoring its length and
    /// scale, or `None` for a type the columnar model has no column for (`timestamp with time zone`,
    /// which carries an offset; `character`, which compares with its padding
    /// ignored; `money`, which formats by the session's locale; binary and the rest). A timestamp keeps
    /// the unit its precision states: `timestamp(n)` is the coarsest unit holding `n` fractional digits,
    /// and a bare `timestamp` is the engine's default of six (microseconds).
    let columnType (engineType: string) : ColumnType option =
        let t = engineType.Trim().ToLowerInvariant()

        let name =
            modifiers.Replace(t, "").Split(' ', StringSplitOptions.RemoveEmptyEntries)
            |> String.concat " "

        let precision =
            let m = precisionOf.Match t

            if m.Success then int m.Groups[1].Value else 6

        match name with
        | "integer"
        | "int"
        | "int4"
        | "smallint"
        | "int2" -> Some IntType
        // The 64-bit integer (DECISIONS.md D46).
        | "bigint"
        | "int8" -> Some Int64Type
        | "double precision"
        | "float8"
        | "real"
        | "float4" -> Some FloatType
        | "boolean"
        | "bool" -> Some BoolType
        | "text"
        | "varchar"
        | "character varying" -> Some StringType
        | "date" -> Some DateType
        | "timestamp"
        | "timestamp without time zone" -> Some(TimestampType(TimeUnit.ofDigits precision))
        | "numeric"
        | "decimal" -> Some DecimalType
        | _ -> None

    /// A value read into the statement: a string under the C collation, so it compares, groups and
    /// orders by code point as the reference orders it by code unit (DECISIONS.md D11.2); any other
    /// value as it is.
    let readValue (t: ColumnType) (value: string) : string =
        match t with
        | StringType -> "(" + value + " COLLATE " + collation + ")"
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

    /// The most parameters one statement binds: the extended protocol's `Bind` message counts them in
    /// 16 bits (DECISIONS.md D34).
    let maxParameters = 65535

    // ---- windows (DECISIONS.md D39) ----

    /// Why a window function is not lowered, or `None` where PostgreSQL computes it as the reference does:
    /// each function on its own conformance fixture.
    let private windowRefusal (fn: WindowFn) (reads: ColumnType option) (order: (ColumnType * SortDir) list) =
        if order |> List.exists (fun (ty, _) -> ty = StringType) then
            Some
                "PostgreSQL orders strings under the C collation, by code point,, where the reference orders them by UTF-16 code unit"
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
                    "the reference totals an integer or float column in floating point, row by row, where PostgreSQL sums a frame exactly or in its own order"
            | (CumulMax | CumulMin), Some(IntType | DecimalType | DateType) -> None
            | (CumulMax | CumulMin), _ ->
                Some
                    "not measured: no fixture shows PostgreSQL's running extreme agree with the reference over this type"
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

    /// Why an exact rounding is not lowered, or `None` where the route computes the reference's answer.
    /// `numeric` holds 16383 places after the point and 131072 digits before it, so every scale the
    /// reference admits fits, and an operand past those digits raises rather than rounds.
    let private roundingRefusal (scale: int) (operands: ColumnType list) : string option =
        if operands |> List.exists (fun t -> t <> IntType && t <> DecimalType) then
            Some "an exact rounding reads an int or a decimal; the reference refuses any other operand"
        elif scale > ExactRounding.maxScale then
            Some(sprintf "a rounding to %d places is past the %d the reference admits" scale ExactRounding.maxScale)
        else
            None

    /// The exact rounding over its rendered operands (D41): both operands as `numeric`, whose `*`,
    /// `div` and `mod` are exact at any scale, the dividend times `10^scale`, divided with `div`
    /// (truncated toward zero) and `mod`, the divisor `NULLIF`ed so a zero divisor answers null rather
    /// than raising, rounded once by the remainder, and multiplied back by `10^-scale`, which is exact.
    let private roundingCall (mode: RoundingMode) (scale: int) (args: string list) : string =
        let num (x: string) = "CAST(" + x + " AS numeric)"

        let a, divisor =
            match args with
            | a :: b :: _ -> a, Some b
            | [ a ] -> a, None
            | [] -> "NULL", None

        let n =
            if scale = 0 then
                num a
            else
                "(" + num a + " * " + ExactRounding.power scale + ")"

        let d =
            divisor
            |> Option.map (fun b -> "NULLIF(" + num b + ", 0)")
            |> Option.defaultValue (num "1")

        let back (adjusted: string) =
            if scale = 0 then
                adjusted
            else
                "(" + adjusted + " * " + ExactRounding.fraction scale + ")"

        ExactRounding.subquery mode n d "div(fq_n, fq_d)" "mod(fq_n, fq_d)" back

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
                    "PostgreSQL folds case by the collation's character classes, which under the C collation reach ASCII only, not by the invariant culture"
            | Length -> Some "PostgreSQL's length counts code points, where the reference counts UTF-16 code units"
            | Substr ->
                Some
                    "PostgreSQL's substr counts code points from 1, where the reference counts UTF-16 code units from 0"
            | DatePart ->
                Some
                    "date truncation: the reference reads a component from the first ten characters of its operand's text, a string among them, and PostgreSQL's date_part takes a date or timestamp and answers a double"
            // A day, a month, a quarter or a year begins where the reference's does, and a week on the
            // Monday, as the reference's (DECISIONS.md D42).
            | DateTrunc -> None
            | DateDiffDays ->
                Some
                    "date truncation: the reference reads each operand's day from the first ten characters of its text, a string among them, and PostgreSQL parses a string by the session's DateStyle"
            | Concat ->
                Some
                    "PostgreSQL's concat reads a null as empty, and renders a non-string by its own output format rather than the reference's"
            | IndexOf ->
                Some
                    "PostgreSQL's strpos counts code points from 1, where the reference counts UTF-16 code units from 0"
            | Least
            | Greatest -> Some "PostgreSQL's LEAST and GREATEST skip a null argument, where the reference propagates it"
            | Pow
            | Exp
            | Ln
            | Log10 ->
                Some
                    "not lowered: no pinned conformance fixture shows PostgreSQL's power, exp, ln and log agree with the reference on a domain edge or in the last place"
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
                    "integer division: PostgreSQL truncates an integer quotient where the reference answers a float, raises on a zero divisor where the reference answers null, and scales a numeric quotient by its own rule"
            | Mod -> Some "PostgreSQL raises on a zero divisor, where the reference answers null"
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
            | Median ->
                Some
                    "PostgreSQL's median is the ordered-set aggregate percentile_cont, which answers a double for every input type; not measured"
            | StdDev -> Some "PostgreSQL's stddev_pop sums in the engine's order; not measured"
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
        // The provider asks only about the conversions its declared subset admits (an int to a float
        // or a bool, a bool to an int, DECISIONS.md D15.2, an instant to its day, D42, and an int to a
        // 64-bit integer, D46); each means in PostgreSQL what it means in the reference: a timestamp
        // without a zone cast to a date is its calendar day, and an int cast to bigint is the same
        // integer. Every other target is refused by name, should the subset widen.
        | Construct.Cast ty ->
            match ty with
            | IntType
            | FloatType
            | BoolType
            | DateType
            | Int64Type -> None
            | StringType -> Some "PostgreSQL's CAST to text formats a float and a boolean by its own rules"
            | DecimalType -> Some "PostgreSQL's CAST to numeric keeps a scale the reference does not state"
            | TimestampType _ -> Some "PostgreSQL's CAST parses a string by the session's DateStyle"
        | Construct.Rounding(_, scale, operands, _) -> roundingRefusal scale operands
        | Construct.EmptyList -> Some "PostgreSQL cannot spell IN ()"
        // Outside the declared subset; the lowering excludes it before a dialect is asked.
        | Construct.Interpolation -> Some "an interpolation is evaluated locally"
        // PostgreSQL `numeric` is unconstrained and exact for Add/Sub/Mul; Div/Mod delegate to Operator.
        | Construct.DecimalOperator(op, _, _) -> refuses (Construct.Operator op)
        // The one write (DECISIONS.md D34): the extended protocol counts a statement's parameters in 16 bits.
        | Construct.Append(rows, columns) ->
            if rows * columns > maxParameters then
                Some(
                    sprintf
                        "PostgreSQL's wire protocol counts a statement's parameters in 16 bits, at most %d; this append binds %d"
                        maxParameters
                        (rows * columns)
                )
            else
                None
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
            // PostgreSQL's round rounds a double half to even.
            | Round ->
                let x = one args

                $"(sign({x}) * (floor(abs({x})) + CASE WHEN abs({x}) - floor(abs({x})) >= 0.5 THEN 1 ELSE 0 END))"
            | Floor -> call "floor" args
            | Ceil -> call "ceil" args
            // The reference trims its pinned ASCII set, not every space-like character.
            | Trim -> "btrim(" + one args + ", chr(32) || chr(9) || chr(13) || chr(10))"
            // A negative root is null in the reference; sqrt raises on one.
            | Sqrt -> "(CASE WHEN " + one args + " < 0 THEN NULL ELSE sqrt(" + one args + ") END)"
            // replace matches literally and case-sensitively, whatever the collation, and an empty
            // search leaves the text as it is, as the reference does.
            | Replace -> call "replace" args
            | Lower -> call "lower" args
            | Upper -> call "upper" args
            | Length -> call "length" args
            | Substr -> call "substr" args
            | DatePart -> call "date_part" args
            | DateDiffDays -> call "DATEDIFF" args
            // The operand as a timestamp without a zone, a date at its midnight, so date_trunc reads no
            // session time zone; its answer is a timestamp, read back as the day it begins (D42).
            | DateTrunc ->
                match args with
                | [ unit; x ] -> "CAST(date_trunc(" + unit + ", CAST(" + x + " AS timestamp)) AS date)"
                | _ -> call "date_trunc" args
            | Concat -> call "concat" args
            | IndexOf -> call "strpos" args
            | Least -> call "LEAST" args
            | Greatest -> call "GREATEST" args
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
            // The substring tests read no wildcard: strpos and starts_with match the text literally,
            // and a suffix is the last characters compared for equality.
            | Contains ->
                match args with
                | [ a; b ] -> "(strpos(" + a + ", " + b + ") > 0)"
                | _ -> call "strpos" args
            | StartsWith -> call "starts_with" args
            | EndsWith ->
                match args with
                | [ a; b ] -> "(right(" + a + ", length(" + b + ")) = " + b + ")"
                | _ -> call "right" args
        // Aggregates render through `aggregate`, joins and parameters through the provider's renderer,
        // and the excluded constructs never reach a dialect; spelled for totality only.
        | Construct.Aggregate fn -> call ((sprintf "%A" fn).ToLowerInvariant()) args
        | Construct.Cast ty -> "CAST(" + one args + " AS " + mapType ty + ")"
        | Construct.DecimalOperator(op, _, _) -> render (Construct.Operator op) args
        | Construct.Rounding(mode, scale, _, _) -> roundingCall mode scale args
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
        // count answers a bigint, which `decodeCell` narrows.
        | Count -> "count(" + arg + ")"
        | CountDistinct -> "count(DISTINCT " + arg + ")"
        // sum over integer answers a bigint, so it reaches `decodeCell`, which refuses it past int32
        // exactly as the reference does. An int column the statement computed (a count, a sum) is a
        // bigint in the engine, and sum over bigint answers a numeric, so the sum is cast back to a
        // bigint: the conformance run of a sum over a grouped operand's counts found it (DECISIONS.md
        // D16).
        | Sum ->
            match ty with
            | IntType -> "CAST(sum(" + arg + ") AS bigint)"
            // The provider refuses a sum over a 64-bit integer (D46); spelled for totality only.
            | Int64Type
            | FloatType
            | DecimalType
            | BoolType
            | StringType
            | DateType
            | TimestampType _ -> "sum(" + arg + ")"
        // avg over integer answers a numeric; the reference's mean is a float.
        | Mean -> "avg(CAST(" + arg + " AS double precision))"
        | Min
        | Max ->
            match ty with
            // PostgreSQL has no min or max over boolean; bool_and and bool_or are they, nulls skipped.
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
    /// key. A key's equality is the engine's byte equality under any deterministic collation, so no
    /// collation is declared.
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

    /// SQLSTATE `23505`, `unique_violation`: the code PostgreSQL reports a primary key violation by.
    let keyConflictCodes = [ "23505" ]

    /// The dialect. A grouped operand's scan is narrowed by the keys of the relation it joins (DECISIONS.md
    /// D28): D49 withheld the narrowing on SQL Server alone, by a measurement on that engine, and the text
    /// rendered here is unchanged by it.
    let dialect: Dialect =
        { Name = "postgresql"
          QuoteIdentifier = quote
          ParameterMarker = marker
          ReadValue = readValue
          RenderFunction = render
          RenderAggregate = aggregate
          // PostgreSQL has a boolean type: a boolean value is a condition, and a condition a value.
          ValueAsCondition = id
          ConditionAsValue = id
          RenderPaging = paging
          MapType = mapType
          Refuses = refuses
          // The write-ahead log position moves for every database of the cluster and misses an unlogged
          // table: no exact counter. A source over it is fingerprinted by row count until a model
          // declares otherwise.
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

    /// A canonical timestamp as the `DateTime` the engine stores, exact to its fraction: `timestamp`
    /// keeps the microsecond. `Error` for a text that is not canonical, an instant outside
    /// `[0001-01-01, 9999-12-31]`, or a fraction finer than a microsecond.
    let private instantValue (s: string) : Result<DateTime, string> =
        match TemporalText.tryInstant TimeUnit.Nanoseconds s with
        | None -> Error(sprintf "the timestamp %s is not canonical" s)
        | Some(_, nanos) when nanos % 1000 <> 0 ->
            Error(sprintf "the timestamp %s is finer than PostgreSQL's timestamp, which keeps 1 microsecond" s)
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
    /// `DateTime` of unspecified kind for a timestamp (a `timestamp without time zone`, exact to its
    /// fraction), a `decimal` for an exact decimal. `Error` for a decimal outside the range the .NET
    /// decimal holds, which a host binds as text if its driver allows, and for a timestamp the engine
    /// cannot hold.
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
    /// `int` column read as a 64-bit value is a `count` or a `sum`, refused past int32 exactly as the
    /// reference refuses a sum; a timestamp keeps its fraction at the column's unit, and one finer than
    /// the unit is a named type error rather than truncated; a value of a shape the type does not admit
    /// is a named type error.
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
            | IntType, (:? int64 as i) ->
                if i < int64 Int32.MinValue || i > int64 Int32.MaxValue then
                    Error(OverflowError("sum overflowed int32: " + string i))
                else
                    Ok(Int(int i))
            // A 64-bit integer column, its minimum and its maximum read as a bigint (D46).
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

    /// The statement that creates a table of these columns, each nullable, in the database's own
    /// collation: the dialect reads strings under the C collation whatever a column declares.
    /// A column no engine type holds exactly (`typeRefusal`) refuses the whole statement, naming it.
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
