namespace Fuaran.DB.Dialect

open System
open System.Globalization
open Fuaran.Core
open Fuaran.Compute
open Fuaran.DB.Provider

/// The SQL Server dialect (`impl=Fuaran.DB.Provider.Dialect:Fuaran.DB.Dialect.SqlServer`, Phase 1901):
/// how a statement is spelled in T-SQL, which constructs it refuses and why, and how a host binds a
/// parameter and decodes a result cell. Nothing here opens a connection or names a driver type: a
/// host binds `parameterValue` and hands each result cell, as the driver read it, to `decodeCell`.
///
/// Every function, operator and aggregate of the algebra is matched below with no catch-all, either
/// mapped or refused with its reason (DECISIONS.md D8). The README names each refusal and each
/// difference the dialect pins.
[<RequireQualifiedAccess>]
module SqlServer =

    /// `[name]`, with a closing bracket doubled: total over any text.
    let quote (identifier: string) : string =
        "[" + identifier.Replace("]", "]]") + "]"

    /// `@p0`, `@p1`, …: a named marker per ordinal.
    let marker (ordinal: int) : string = "@p" + string ordinal

    /// Why a column type has no engine type that holds it exactly, or `None`. `datetime2` keeps at
    /// most seven fractional digits (100 ns), so a nanosecond timestamp would be truncated.
    let typeRefusal (t: ColumnType) : string option =
        match t with
        | TimestampType TimeUnit.Nanoseconds ->
            Some "a nanosecond timestamp: T-SQL's datetime2 keeps at most seven fractional digits (100 ns)"
        | TimestampType _
        | IntType
        | FloatType
        | BoolType
        | StringType
        | DateType
        | DecimalType
        | Int64Type -> None

    /// The engine type a column of this type is held in, and a parameter of it is declared as. The
    /// exact decimal is `decimal(38, 10)`: thirty-eight digits, ten of them after the point. A
    /// timestamp keeps the fractional digits its unit states (`datetime2(0)`, `(3)`, `(6)`); a
    /// nanosecond one, which `typeRefusal` refuses, is spelled at the engine's finest, `datetime2(7)`.
    let mapType (t: ColumnType) : string =
        match t with
        | IntType -> "int"
        | FloatType -> "float"
        | BoolType -> "bit"
        | StringType -> "nvarchar(max)"
        | DateType -> "date"
        | TimestampType TimeUnit.Seconds -> "datetime2(0)"
        | TimestampType TimeUnit.Milliseconds -> "datetime2(3)"
        | TimestampType TimeUnit.Microseconds -> "datetime2(6)"
        | TimestampType TimeUnit.Nanoseconds -> "datetime2(7)"
        | DecimalType -> "decimal(38, 10)"
        | Int64Type -> "bigint"

    /// The other direction: the column type an engine type name reads as, ignoring its length and
    /// scale, or `None` for a type the columnar model has no column for (`datetimeoffset`, which
    /// carries an offset; binary and spatial types). `bigint` is the 64-bit integer (DECISIONS.md D46). A timestamp keeps the unit
    /// its precision states: `datetime2(n)` is the coarsest unit holding `n` fractional digits, a bare
    /// `datetime2` is the engine's default of seven (nanoseconds, which `typeRefusal` refuses to create),
    /// `datetime` keeps milliseconds (it rounds to 1/300 s, which three digits spell exactly) and
    /// `smalldatetime` whole seconds.
    let columnType (engineType: string) : ColumnType option =
        let t = engineType.Trim().ToLowerInvariant()

        let name, precision =
            match t.IndexOf '(' with
            | -1 -> t, None
            | i ->
                match
                    Int32.TryParse(
                        t.Substring(i + 1).TrimEnd(')', ' '),
                        NumberStyles.None,
                        CultureInfo.InvariantCulture
                    )
                with
                | true, n -> t.Substring(0, i).Trim(), Some n
                | false, _ -> t.Substring(0, i).Trim(), None

        match name with
        | "int"
        | "smallint"
        | "tinyint" -> Some IntType
        | "bigint" -> Some Int64Type
        | "float"
        | "real" -> Some FloatType
        | "bit" -> Some BoolType
        | "nvarchar"
        | "varchar"
        | "nchar"
        | "char" -> Some StringType
        | "date" -> Some DateType
        | "datetime2" -> Some(TimestampType(TimeUnit.ofDigits (defaultArg precision 7)))
        | "datetime" -> Some(TimestampType TimeUnit.Milliseconds)
        | "smalldatetime" -> Some(TimestampType TimeUnit.Seconds)
        | "decimal"
        | "numeric"
        | "money"
        | "smallmoney" -> Some DecimalType
        | _ -> None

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

    /// The most rows one `VALUES` list holds (DECISIONS.md D34).
    let maxRowValues = 1000

    /// The most values one append binds: SQL Server takes 2100 parameters in a request, and the driver's
    /// `sp_executesql` spends two on the statement text and its parameter declarations (DECISIONS.md D34).
    let maxParameters = 2098

    // ---- windows (DECISIONS.md D39) ----

    /// Why a window function is not lowered, or `None` where SQL Server computes it as the reference
    /// does: each function on its own conformance fixture.
    let private windowRefusal
        (fn: WindowFn)
        (reads: ColumnType option)
        (partition: ColumnType list)
        (order: (ColumnType * SortDir) list)
        =
        if (partition @ (order |> List.map fst)) |> List.contains StringType then
            Some "T-SQL compares, partitions and orders strings under the column's collation, which can fold case"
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
                    "the reference totals an integer or float column in floating point, row by row, where T-SQL sums a frame exactly or in its own order"
            | (CumulMax | CumulMin), Some(IntType | DecimalType | DateType) -> None
            | (CumulMax | CumulMin), _ ->
                Some "not measured: no fixture shows T-SQL's running extreme agree with the reference over this type"
            | RollingMean, _ ->
                Some "the reference averages a trailing frame in floating point, summed in its own order; not measured"
            | NTile _, _ -> Some "the bucket count is a value, which the provider binds no parameter for"

    /// A window function over its rendered operands: the column it reads, then its partition and order
    /// keys, ordered with nulls last in either direction by a null flag (T-SQL sorts nulls first), over
    /// the reference's own frame. T-SQL requires an order for every function here; with no order key the
    /// order is a constant, under which every row is a peer.
    let private windowCall
        (fn: WindowFn)
        (reads: ColumnType option)
        (partition: ColumnType list)
        (order: (ColumnType * SortDir) list)
        (args: string list)
        : string =
        let value, parts, keys = WindowOperands.split reads partition order args
        let v = Option.defaultValue "" value

        let ordering =
            match keys with
            | [] -> "(SELECT NULL)"
            | _ ->
                keys
                |> List.collect (fun (k, dir) ->
                    [ "CASE WHEN " + k + " IS NULL THEN 1 ELSE 0 END"
                      k + (if dir = Asc then " ASC" else " DESC") ])
                |> String.concat ", "

        let over =
            [ if not (List.isEmpty parts) then
                  "PARTITION BY " + String.concat ", " parts
              "ORDER BY " + ordering
              yield! Option.toList (WindowOperands.frame fn) ]
            |> String.concat " "

        let call name = name + " OVER (" + over + ")"

        match fn with
        | RowNumber -> call "ROW_NUMBER()"
        | Rank
        | DenseRank -> call "DENSE_RANK()"
        | CompetitionRank -> call "RANK()"
        | Lag -> call ("LAG(" + v + ")")
        | Lead -> call ("LEAD(" + v + ")")
        // The reference's running total starts from zero, so a prefix of nulls totals zero, not null.
        | CumulSum -> "COALESCE(" + call ("SUM(" + v + ")") + ", 0)"
        | RollingSum -> call ("SUM(" + v + ")")
        | CumulMax -> call ("MAX(" + v + ")")
        | CumulMin -> call ("MIN(" + v + ")")
        // Refused above; spelled for totality only, and never reached.
        | RollingMean -> call ("AVG(" + v + ")")
        | NTile _ -> call "NTILE()"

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
            | Sqrt -> None
            | Lower
            | Upper -> Some "T-SQL folds case by the column's collation, not by the invariant culture"
            | Length -> Some "T-SQL's LEN ignores trailing spaces"
            | Substr ->
                Some
                    "T-SQL's SUBSTRING counts from 1, shortens an out-of-range start rather than clamping it, and raises on a negative length"
            | DatePart ->
                Some
                    "date truncation: the reference reads a date from the first ten characters of its text, and T-SQL's DATEPART takes its grain as a keyword, which a parameter cannot supply"
            // Spelled from the operand's year and month, not DATETRUNC, which needs SQL Server 2022 and
            // takes its unit as a keyword (DECISIONS.md D42).
            | DateTrunc -> None
            | DateDiffDays ->
                Some
                    "date truncation: the reference reads each operand's day from the first ten characters of its text, a string among them, and T-SQL parses a string by the session's language settings"
            | Concat ->
                Some
                    "T-SQL's CONCAT reads a null as empty, and renders a non-string by its own formatting rather than the reference's"
            | Replace -> Some "T-SQL's REPLACE matches under the column's collation, so it can fold case"
            | IndexOf -> Some "T-SQL's CHARINDEX matches under the column's collation and counts from 1"
            | Least
            | Greatest -> Some "T-SQL's LEAST and GREATEST skip a null argument, where the reference propagates it"
            | Pow
            | Exp
            | Ln
            | Log10 ->
                Some
                    "not lowered: no pinned conformance fixture shows T-SQL's POWER, EXP and LOG agree with the reference on a domain edge or in the last place"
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
            | Or -> None
            | Div ->
                Some
                    "integer division: T-SQL truncates an integer quotient where the reference answers a float, raises on a zero divisor where the reference answers null, and scales a decimal quotient by its own rule"
            | Mod -> Some "T-SQL raises on a zero divisor, where the reference answers null"
            | Contains
            | StartsWith
            | EndsWith -> Some "T-SQL's LIKE reads wildcards in the pattern and matches under the column's collation"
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
            | Median -> Some "T-SQL has no median aggregate; PERCENTILE_CONT is a window function"
            | StdDev -> Some "T-SQL's STDEVP sums in the engine's order; not measured"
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
        // 64-bit integer, D46); each means in T-SQL what it means in the reference: a datetime2 cast to a
        // date is its calendar day, and an int cast to bigint is the same integer. Every other target is
        // refused by name, should the subset widen.
        | Construct.Cast ty ->
            match ty with
            | IntType
            | FloatType
            | BoolType
            | DateType
            | Int64Type -> None
            | StringType -> Some "T-SQL's CAST to a string formats a number, a bit and a date by its own rules"
            | DecimalType -> Some "T-SQL's CAST to a decimal takes the declared scale, decimal(38, 10)"
            | TimestampType _ -> Some "T-SQL's CAST parses a string by the session's language settings"
        // No exact route is shown on T-SQL (DECISIONS.md D41): its integer division stops at bigint, which
        // a decimal(38, 10) operand outgrows, and its decimal quotient is cut to as few as six places, so
        // every mode stays refused until an armed engine run shows a route that rounds once.
        | Construct.Rounding(mode, _, _, _) ->
            Some(
                sprintf
                    "decimal scale on division: T-SQL divides exactly only within bigint, which a decimal(38, 10) operand outgrows, and scales a decimal quotient by its own rule, so no statement is shown to round once under %A"
                    mode
            )
        | Construct.EmptyList -> Some "T-SQL cannot spell IN ()"
        // Outside the declared subset; the lowering excludes it before a dialect is asked.
        | Construct.Interpolation -> Some "an interpolation is evaluated locally"
        // T-SQL multiplies decimal(p1,s1) * decimal(p2,s2) as decimal(p1+p2+1, s1+s2), capping precision
        // at 38 and reducing scale to as low as 6 when precision overflows 38 (DECISIONS.md D15.5, D27).
        | Construct.DecimalOperator(op, (lp, ls), (rp, rs)) ->
            match op with
            | Mul when lp + rp + 1 > 38 && ls + rs > 0 ->
                Some(
                    sprintf
                        "decimal product scale truncation: T-SQL types decimal(%d,%d) * decimal(%d,%d) with reduced scale (decimal(38,6)), where the reference is exact (DECISIONS.md D15.5)"
                        lp
                        ls
                        rp
                        rs
                )
            | _ -> refuses (Construct.Operator op)
        // The one write (DECISIONS.md D34): a row constructor list and a request each have a ceiling.
        | Construct.Append(rows, columns) ->
            if rows > maxRowValues then
                Some(sprintf "T-SQL's VALUES list holds at most %d rows; this append carries %d" maxRowValues rows)
            elif rows * columns > maxParameters then
                Some(
                    sprintf
                        "SQL Server takes at most 2100 parameters in one request, two of which the driver's sp_executesql spends on the text and its declarations, so %d remain; this append binds %d"
                        maxParameters
                        (rows * columns)
                )
            else
                None
        | Construct.Window(fn, reads, partition, order) -> windowRefusal fn reads partition order
        // A distinct's comparison of a column (DECISIONS.md D45): T-SQL groups strings under the column's
        // collation, which can fold case, and ignores trailing spaces in any collation.
        | Construct.Distinct StringType ->
            Some
                "T-SQL compares strings under the column's collation, which can fold case, and ignores trailing spaces, so it can keep one row where the reference keeps two"
        | Construct.Distinct _ -> None

    /// A function or an operator over rendered arguments; only what `refuses` admits is reached.
    let rec private render (c: Construct) (args: string list) : string =
        match c with
        | Construct.Function f ->
            match f with
            | Abs -> call "ABS" args
            | Round -> "ROUND(" + one args + ", 0)"
            | Floor -> call "FLOOR" args
            | Ceil -> call "CEILING" args
            // The reference trims its pinned ASCII set, not every space-like character.
            | Trim -> "TRIM(NCHAR(32) + NCHAR(9) + NCHAR(13) + NCHAR(10) FROM " + one args + ")"
            // A negative root is null in the reference; SQRT raises on one.
            | Sqrt -> "(CASE WHEN " + one args + " < 0 THEN NULL ELSE SQRT(" + one args + ") END)"
            | Lower -> call "LOWER" args
            | Upper -> call "UPPER" args
            | Length -> call "LEN" args
            | Substr -> call "SUBSTRING" args
            | DatePart -> call "DATEPART" args
            | DateDiffDays -> call "DATEDIFF" args
            // The unit is a bound parameter, and the lowering binds only `year`, `quarter`, `month`,
            // `week` or `day`, whose first code points differ; the branch reads that code point, so the
            // statement spells no unit a parameter carries (the request-text law). Each unit the planner
            // admits over a present operand is a branch: the first day of the year, the quarter or the
            // month from the operand's own year and month, and the day by a cast. A week has no branch:
            // the planner admits it only over a null, and a CASE no branch matches is null, as the
            // reference's answer is (D42).
            | DateTrunc ->
                match args with
                | [ unit; x ] ->
                    "(CASE UNICODE("
                    + unit
                    + ") WHEN 121 THEN DATEFROMPARTS(YEAR("
                    + x
                    + "), 1, 1) WHEN 113 THEN DATEFROMPARTS(YEAR("
                    + x
                    + "), (MONTH("
                    + x
                    + ") - 1) / 3 * 3 + 1, 1) WHEN 109 THEN DATEFROMPARTS(YEAR("
                    + x
                    + "), MONTH("
                    + x
                    + "), 1) WHEN 100 THEN CAST("
                    + x
                    + " AS date) END)"
                | _ -> call "DATETRUNC" args
            | Concat -> call "CONCAT" args
            | Replace -> call "REPLACE" args
            | IndexOf -> call "CHARINDEX" args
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
            | Contains
            | StartsWith
            | EndsWith -> binary "LIKE" args
        // Aggregates render through `aggregate`, joins and parameters through the provider's renderer,
        // and the excluded constructs never reach a dialect; spelled for totality only.
        | Construct.Aggregate fn -> call ((sprintf "%A" fn).ToUpperInvariant()) args
        | Construct.Cast ty -> "CAST(" + one args + " AS " + mapType ty + ")"
        | Construct.DecimalOperator(op, _, _) -> render (Construct.Operator op) args
        | Construct.Join _
        | Construct.Parameter _
        | Construct.Rounding _
        | Construct.EmptyList
        | Construct.Interpolation
        | Construct.Append _
        // Never rendered: a distinct is a grouping on every column (DECISIONS.md D45).
        | Construct.Distinct _ -> one args
        | Construct.Window(fn, reads, partition, order) -> windowCall fn reads partition order args

    /// An aggregate over a rendered column of this type.
    let private aggregate (fn: AggFn) (ty: ColumnType) (arg: string) : string =
        match fn with
        | Count -> "COUNT(" + arg + ")"
        | CountDistinct -> "COUNT(DISTINCT " + arg + ")"
        | Sum ->
            match ty with
            // SUM over int is int in T-SQL and raises past int32; widened to bigint, the sum reaches
            // `decodeCell`, which refuses it past int32 exactly as the reference does.
            | IntType -> "SUM(CAST(" + arg + " AS bigint))"
            // The provider refuses a sum over a 64-bit integer (D46); spelled for totality only.
            | Int64Type
            | FloatType
            | DecimalType
            | BoolType
            | StringType
            | DateType
            | TimestampType _ -> "SUM(" + arg + ")"
        // AVG over int is an int in T-SQL; the reference's mean is a float.
        | Mean -> "AVG(CAST(" + arg + " AS float))"
        | Min
        | Max ->
            let name = if fn = Min then "MIN" else "MAX"

            match ty with
            // T-SQL has no MIN or MAX over bit.
            | BoolType -> "CAST(" + name + "(CAST(" + arg + " AS tinyint)) AS bit)"
            | IntType
            | FloatType
            | DecimalType
            | StringType
            | DateType
            | TimestampType _
            | Int64Type -> name + "(" + arg + ")"
        | Median
        | StdDev
        | First
        | Last
        | WeightedSum
        | WeightedMean
        | WeightedVariance
        | EffectiveN -> render (Construct.Aggregate fn) [ arg ]

    /// `ORDER BY` the keys with nulls last in either direction, then `OFFSET … FETCH`. T-SQL refuses a
    /// fetch of no rows, so a page of zero rows is spelled as a `WHERE` that keeps none.
    let private paging (keys: (string * SortDir) list) (limit: string) (offset: string) : string =
        let order =
            match keys with
            | [] -> "(SELECT NULL)"
            | _ ->
                keys
                |> List.collect (fun (k, dir) ->
                    [ "CASE WHEN " + k + " IS NULL THEN 1 ELSE 0 END"
                      k + (if dir = Asc then " ASC" else " DESC") ])
                |> String.concat ", "

        "WHERE "
        + limit
        + " > 0 ORDER BY "
        + order
        + " OFFSET "
        + offset
        + " ROWS FETCH NEXT (SELECT CASE WHEN "
        + limit
        + " > 0 THEN "
        + limit
        + " ELSE 1 END) ROWS ONLY"

    /// The maximum character length T-SQL accepts for a bounded `nvarchar(N)` parameter before
    /// falling back to `nvarchar(max)` (DECISIONS.md D28).
    let maxBoundedStringLength = 4000

    let private stringBindingSize (declaredWidth: int option) (value: Cell) : int =
        let len =
            match value with
            | Str s -> s.Length
            | _ -> 0

        if len > maxBoundedStringLength then
            -1
        else
            match declaredWidth with
            | Some w when w >= 1 && w <= maxBoundedStringLength && len <= w -> w
            | _ -> maxBoundedStringLength

    /// The engine type name a parameter of column type `ty` bound to `value` should be declared as,
    /// honouring an optional declared schema width for strings (DECISIONS.md D28): strings of length
    /// `<= 4000` (including empty strings and nulls of `StringType`) bind as bounded `nvarchar(N)`
    /// (`N = declaredWidth` when `1 <= N <= 4000` and `len <= N`, otherwise `nvarchar(4000)`), and
    /// only strings longer than 4,000 characters fall back to `nvarchar(max)`.
    let parameterTypeWithWidth (declaredWidth: int option) (ty: ColumnType) (value: Cell) : string =
        match ty with
        | StringType ->
            match stringBindingSize declaredWidth value with
            | -1 -> "nvarchar(max)"
            | n -> sprintf "nvarchar(%d)" n
        | _ -> mapType ty

    /// The engine type name a parameter of column type `ty` bound to `value` should be declared as
    /// when no column width is known: `nvarchar(4000)` for strings of length `<= 4000` (including
    /// empty strings and nulls) and `nvarchar(max)` only past 4,000 characters (DECISIONS.md D28).
    let parameterType (ty: ColumnType) (value: Cell) : string = parameterTypeWithWidth None ty value

    /// The `SqlParameter.Size` a host should bind for a parameter of column type `ty` and `value`,
    /// honouring an optional declared schema width for strings (DECISIONS.md D28): `Some n`
    /// (`1 <= n <= 4000`, never `0` for empty strings) for bounded strings, `Some -1` (`nvarchar(max)`)
    /// only past 4,000 characters, and `None` for non-string types.
    let parameterSize (declaredWidth: int option) (ty: ColumnType) (value: Cell) : int option =
        match ty with
        | StringType -> Some(stringBindingSize declaredWidth value)
        | _ -> None

    /// The first column of these no engine type holds exactly (`typeRefusal`), as the refusal that names it.
    let private refusedColumn (columns: (string * ColumnType) list) : string option =
        columns
        |> List.tryPick (fun (c, t) ->
            typeRefusal t
            |> Option.map (fun why -> sprintf "the column '%s' cannot be created: %s" c why))

    /// The collation every string column of a created table declares (DECISIONS.md D40): binary, so the
    /// key's equality is the model's, whatever the database's default collation folds.
    let keyCollation = "Latin1_General_100_BIN2"

    /// The engine type of a string column the key holds: `nvarchar(max)` cannot be a key column, so a
    /// key string is held to 256 characters.
    let keyStringType = "nvarchar(256)"

    /// The most bytes a clustered primary key's columns may hold together.
    let maxKeyBytes = 900

    /// The bytes a key column of this type holds at most.
    let private keyBytes (t: ColumnType) : int =
        match t with
        | IntType -> 4
        | FloatType -> 8
        | BoolType -> 1
        | StringType -> 512
        | DateType -> 3
        | TimestampType _ -> 8
        | DecimalType -> 17
        | Int64Type -> 8

    /// The statement that creates an append-only table (DECISIONS.md D40): T-SQL has no `CREATE TABLE IF
    /// NOT EXISTS`, so the creation runs when `OBJECT_ID` finds no table of the name. Each column in its
    /// engine type, a key string as `keyStringType`, every string under `keyCollation`, the key's columns
    /// `NOT NULL`, and the declared key as the primary key. Refused by name for a column no engine type
    /// holds exactly, or a key whose columns can hold more than `maxKeyBytes`.
    let renderCreate (table: string) (form: CreateForm) : Result<string, string> =
        let width =
            form.Columns |> List.filter _.InKey |> List.sumBy (fun c -> keyBytes c.Type)

        match refusedColumn (form.Columns |> List.map (fun c -> c.Name, c.Type)) with
        | Some why -> Error why
        | None when width > maxKeyBytes ->
            Error(
                sprintf
                    "the key's columns can hold %d bytes, past SQL Server's %d-byte limit on a primary key"
                    width
                    maxKeyBytes
            )
        | None ->
            let spell (c: CreateColumn) =
                let engineType =
                    match c.Type with
                    | StringType when c.InKey -> keyStringType + " COLLATE " + keyCollation
                    | StringType -> mapType c.Type + " COLLATE " + keyCollation
                    | t -> mapType t

                quote c.Name + " " + engineType + (if c.InKey then " NOT NULL" else " NULL")

            Ok(
                "IF OBJECT_ID(N'"
                + table.Replace("'", "''")
                + "', N'U') IS NULL CREATE TABLE "
                + table
                + " ("
                + (form.Columns |> List.map spell |> String.concat ", ")
                + ", PRIMARY KEY ("
                + (form.Key |> List.map quote |> String.concat ", ")
                + "))"
            )

    /// Error numbers 2627 (a primary key or unique constraint violated) and 2601 (a duplicate key in a
    /// unique index): the numbers SQL Server reports a key violation by.
    let keyConflictCodes = [ "2627"; "2601" ]

    /// The dialect. A grouped operand's scan is not narrowed by the keys of the relation it joins
    /// (`Narrowing.withheld`, DECISIONS.md D49): the engine re-reads that relation for each row it tests
    /// under a plan compiled for fewer rows, and it seeks an operand by the join's key without being told.
    let dialect: Dialect =
        { Name = "sqlserver"
          QuoteIdentifier = quote
          ParameterMarker = marker
          // A value is read as the source declares it: strings compare under the column's collation,
          // which is the difference `CaseInsensitiveCollation` pins.
          ReadValue = fun _ value -> value
          RenderFunction = render
          RenderAggregate = aggregate
          // T-SQL has no boolean type: a bit is a value, and a condition is not one.
          ValueAsCondition = fun v -> "(" + v + " = 1)"
          ConditionAsValue =
            fun c ->
                "(CASE WHEN "
                + c
                + " THEN CAST(1 AS bit) WHEN NOT "
                + c
                + " THEN CAST(0 AS bit) END)"
          RenderPaging = paging
          MapType = mapType
          Refuses = refuses
          // The engine's change tracking is per database and needs enabling; a source over it is
          // fingerprinted by row count until a model declares otherwise.
          ChangeCounter = None
          RenderCreate = renderCreate
          KeyConflictCodes = keyConflictCodes }
        |> ParameterTypes.withValue parameterType
        |> Narrowing.withheld

    // ---- what a host needs to bind and to read ----

    let private dateFormat = "yyyy-MM-dd"
    let private epochTicks = DateTime(1970, 1, 1).Ticks
    let private ticksPerSecond = 10_000_000L
    let private minDateTimeSecond = -epochTicks / ticksPerSecond

    let private maxDateTimeSecond =
        (DateTime.MaxValue.Ticks - epochTicks) / ticksPerSecond

    /// A canonical timestamp as the `DateTime` the engine stores, exact to its fraction: `datetime2`
    /// keeps the 100 ns tick a `DateTime` does. `Error` for a text that is not canonical, an instant
    /// outside `[0001-01-01, 9999-12-31]`, or a fraction finer than a tick.
    let private instantValue (s: string) : Result<DateTime, string> =
        match TemporalText.tryInstant TimeUnit.Nanoseconds s with
        | None -> Error(sprintf "the timestamp %s is not canonical" s)
        | Some(_, nanos) when nanos % 100 <> 0 -> Error(sprintf "the timestamp %s is finer than datetime2's 100 ns" s)
        | Some(second, nanos) ->
            if Double.IsNaN second || Double.IsInfinity second then
                Error(sprintf "the timestamp %s is not finite" s)
            elif second < float minDateTimeSecond then
                Error(sprintf "the timestamp %s is before the year 1, which datetime2 cannot hold" s)
            elif second > float maxDateTimeSecond then
                Error(sprintf "the timestamp %s is after the year 9999, which datetime2 cannot hold" s)
            else
                let sec = int64 second
                let tickOffset = int64 (nanos / 100)

                if
                    sec = maxDateTimeSecond
                    && tickOffset > DateTime.MaxValue.Ticks - (epochTicks + sec * ticksPerSecond)
                then
                    Error(sprintf "the timestamp %s is after the year 9999, which datetime2 cannot hold" s)
                else
                    let ticks = epochTicks + sec * ticksPerSecond + tickOffset

                    if ticks < DateTime.MinValue.Ticks || ticks > DateTime.MaxValue.Ticks then
                        Error(sprintf "the timestamp %s is outside the range datetime2 holds" s)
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

    /// The value a host binds for a parameter cell: `DBNull` for a null, a `DateTime` for a date or a
    /// timestamp (a timestamp exact to its fraction), a `decimal` for an exact decimal. `Error` for a
    /// decimal outside the range the .NET decimal holds, which a host binds as text if its driver
    /// allows, and for a timestamp `datetime2` cannot hold.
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
                match DateTime.TryParseExact(s, dateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None) with
                | true, d -> Ok(box d)
                | false, _ -> Error(sprintf "the date %s is outside the range a .NET DateTime holds" s)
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
    /// `int` column read as a 64-bit value is a widened `Sum`, refused past int32 exactly as the
    /// reference refuses it; a timestamp keeps its fraction at the column's unit, and one finer than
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
            | IntType, (:? byte as i) -> Ok(Int(int i))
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
            | DateType, (:? DateTime as d) -> Ok(Date(d.ToString(dateFormat, CultureInfo.InvariantCulture)))
            | DateType, (:? DateOnly as d) -> Ok(Date(d.ToString(dateFormat, CultureInfo.InvariantCulture)))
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

    /// The statement that creates a table of these columns, each nullable, or the refusal of the
    /// first column no engine type holds exactly (`typeRefusal`).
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

    /// The statement that inserts one row into these columns, its values the markers `@p0` onwards.
    let insertRow (table: string) (columns: string list) : string =
        "INSERT INTO "
        + quote table
        + " ("
        + (columns |> List.map quote |> String.concat ", ")
        + ") VALUES ("
        + (columns |> List.mapi (fun i _ -> marker i) |> String.concat ", ")
        + ")"
