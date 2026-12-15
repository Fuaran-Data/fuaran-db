/// The reference dialect (`impl=Fuaran.DB.Provider.Dialect:Fuaran.DB.Conformance.ReferenceDialect`,
/// packaged in `Fuaran.DB.Conformance` by Phase 57, DECISIONS.md D27): an ANSI-shaped rendering, and
/// an in-memory interpreter of the statement's ABSTRACT FORM, so the placement laws and consumer test
/// suites can verify lowered statements against the reference evaluator without a database.
///
/// The interpreter gives the form SQL's relational meaning where SQL and the reference evaluator
/// part — a keyless aggregate over no rows answers one row unless the form says `NonEmpty`, a join
/// key that is null matches nothing, an ordering is the form's keys with nulls last and nothing else
/// — and borrows the reference evaluator's SCALAR and AGGREGATE semantics through its exposed
/// primitives (`evalExprInRow`, `aggregateCells`, `rowCompareBy`), which is what a dialect certified
/// on the declared subset is held to. It reads only what the statement carries: physical
/// identifiers, minted aliases and parameter ordinals, never a pipeline name.
///
/// An int sum it totals as every dialect's statement does, in 64 bits, and refuses past 32 only where a
/// result cell is read, as every dialect's `decodeCell` does (DECISIONS.md D47): a step inside the
/// statement that drops the row or the column drops the refusal here as it does in an engine.
module Fuaran.DB.Conformance.ReferenceDialect

open Fuaran.Core
open Fuaran.Compute
open Fuaran.DB.Provider

let private quote (s: string) = "\"" + s.Replace("\"", "\"\"") + "\""

let private operator (op: BinOp) : string =
    match op with
    | Add -> "+"
    | Sub -> "-"
    | Mul -> "*"
    | Div -> "/"
    | Mod -> "%"
    | Eq -> "="
    | Ne -> "<>"
    | Lt -> "<"
    | Le -> "<="
    | Gt -> ">"
    | Ge -> ">="
    | And -> "AND"
    | Or -> "OR"
    | Contains -> "CONTAINS"
    | StartsWith -> "STARTS_WITH"
    | EndsWith -> "ENDS_WITH"

let private render (c: Construct) (args: string list) : string =
    let call (name: string) =
        name + "(" + String.concat ", " args + ")"

    match c, args with
    | Construct.Operator op, [ a; b ]
    | Construct.DecimalOperator(op, _, _), [ a; b ] -> "(" + a + " " + operator op + " " + b + ")"
    | Construct.Aggregate CountDistinct, [ a ] -> "COUNT(DISTINCT " + a + ")"
    | Construct.Aggregate fn, _ -> call ((sprintf "%A" fn).ToUpperInvariant())
    | Construct.Function f, _ -> call ((sprintf "%A" f).ToUpperInvariant())
    | Construct.Cast ty, [ a ] -> "CAST(" + a + " AS " + ColumnType.tag ty + ")"
    // An exact rounding (DECISIONS.md D41), named with its mode and scale; the interpreter computes it.
    | Construct.Rounding(mode, scale, _, _), _ ->
        let name = if List.length args = 1 then "ROUNDED" else "QUOTIENT"

        name
        + "("
        + String.concat ", " (args @ [ (sprintf "%A" mode).ToUpperInvariant(); string scale ])
        + ")"
    // A window (DECISIONS.md D39), in the standard's spelling: the function, then its partition, its
    // order with a null flag ahead of each key, and its frame.
    | Construct.Window(fn, reads, partition, order), _ ->
        let value, parts, keys = WindowOperands.split reads partition order args

        let over =
            [ if not (List.isEmpty parts) then
                  "PARTITION BY " + String.concat ", " parts
              if not (List.isEmpty keys) then
                  "ORDER BY "
                  + (keys
                     |> List.collect (fun (k, dir) ->
                         [ "CASE WHEN " + k + " IS NULL THEN 1 ELSE 0 END"
                           k + (if dir = Asc then " ASC" else " DESC") ])
                     |> String.concat ", ")
              yield! Option.toList (WindowOperands.frame fn) ]
            |> String.concat " "

        (Refusal.windowName fn).ToUpperInvariant()
        + "("
        + Option.defaultValue "" value
        + ") OVER ("
        + over
        + ")"
    | _ -> call "UNRENDERABLE"

/// The reference dialect: double-quoted identifiers, `@pN` markers, nulls-last ordering spelled with
/// a null flag, and one declared refusal (the substring operators, which recipe 07 found an engine's
/// pattern matching does not keep).
let dialect: Dialect =
    { Name = "reference"
      QuoteIdentifier = quote
      ParameterMarker = fun i -> "@p" + string i
      ReadValue = fun _ value -> value
      RenderFunction = render
      RenderAggregate = fun fn _ a -> render (Construct.Aggregate fn) [ a ]
      ValueAsCondition = id
      ConditionAsValue = id
      RenderPaging =
        fun keys limit offset ->
            let order =
                match keys with
                | [] -> ""
                | _ ->
                    "ORDER BY "
                    + (keys
                       |> List.collect (fun (k, dir) ->
                           [ "CASE WHEN " + k + " IS NULL THEN 1 ELSE 0 END"
                             k + (if dir = Asc then " ASC" else " DESC") ])
                       |> String.concat ", ")
                    + " "

            order + "LIMIT " + limit + " OFFSET " + offset
      MapType = ColumnType.tag
      Refuses =
        fun c ->
            match c with
            | Construct.Operator Contains
            | Construct.Operator StartsWith
            | Construct.Operator EndsWith ->
                Some "an engine's pattern matching folds case and reads wildcards (recipe 07)"
            | Construct.DecimalOperator((Contains | StartsWith | EndsWith), _, _) ->
                Some "an engine's pattern matching folds case and reads wildcards (recipe 07)"
            | _ -> None
      // The reference engine keeps no change counter; a source over it is fingerprinted by row count.
      ChangeCounter = None
      // The reference's text of a creation (DECISIONS.md D40), emitted beside each engine's; the
      // in-memory engine keeps no key, so it names no conflict code.
      RenderCreate =
        fun table form ->
            Ok(
                "CREATE TABLE IF NOT EXISTS "
                + table
                + " ("
                + (form.Columns
                   |> List.map (fun c ->
                       quote c.Name
                       + " "
                       + ColumnType.tag c.Type
                       + (if c.InKey then " NOT NULL" else " NULL"))
                   |> String.concat ", ")
                + ", PRIMARY KEY ("
                + (form.Key |> List.map quote |> String.concat ", ")
                + "))"
            )
      KeyConflictCodes = [] }

// ---- the interpreter ----

/// A relation's rows, with the alias schema they are read by.
type private Rows = { Schema: Schema; Rows: Cell[] list }

let rec private toExpr (parameters: Parameter list) (s: Scalar) : ColExpr =
    let go = toExpr parameters

    match s with
    | Scalar.Column a -> Col a
    | Scalar.Parameter i -> Lit (List.item i parameters).Value
    | Scalar.Function(f, args) -> ApplyFn(f, args |> List.map go)
    | Scalar.Operator(op, a, b) -> Binary(op, go a, go b)
    | Scalar.Not x -> Not(go x)
    | Scalar.IsNull x -> IsNull(go x)
    | Scalar.Coalesce xs -> Coalesce(xs |> List.map go)
    | Scalar.Case(cases, otherwise) -> Case(cases |> List.map (fun (w, t) -> go w, go t), go otherwise)
    | Scalar.InList(x, items) -> InList(go x, items |> List.map go)
    | Scalar.Cast(ty, x) -> Cast(ty, go x)
    // An exact rounding (DECISIONS.md D41) is the reference's own, at the scale and mode it carries.
    | Scalar.Rounding(Construct.Rounding(mode, scale, _, _), operands) ->
        let r = { Scale = Slot.Lit scale; Mode = mode }

        match operands |> List.map go with
        | [ a; b ] -> Quotient(a, b, r)
        | [ a ] -> Rounded(a, r)
        | xs -> Call("rounding", xs)
    | Scalar.Rounding(_, xs) -> Call("rounding", xs |> List.map go)

let private index (schema: Schema) (alias: string) =
    schema |> List.findIndex (fun f -> f.Name = alias)

let private traverse (f: 'a -> Result<'b, 'e>) (xs: 'a list) : Result<'b list, 'e> =
    let rec go acc =
        function
        | [] -> Ok(List.rev acc)
        | x :: rest ->
            match f x with
            | Ok y -> go (y :: acc) rest
            | Error e -> Error e

    go [] xs

/// A join key matches when both cells are present and equal.
let private keyEq (a: Cell) (b: Cell) =
    not (Cell.isNull a) && not (Cell.isNull b) && Cell.compare a b = Some 0

/// How a deliberately wrong engine departs from SQL's meaning, for the laws' falsifiers.
type Wrong =
    {
        /// Nulls sort first ascending.
        NullsFirst: bool
        /// A keyless aggregate over no rows answers a row, as if `NonEmpty` were dropped.
        KeylessAlwaysRow: bool
        /// `COUNT` counts null values as rows.
        CountsNulls: bool
        /// A join matches a null key to a null key.
        NullKeysMatch: bool
    }

/// The engine that departs from nothing.
let right: Wrong =
    { NullsFirst = false
      KeylessAlwaysRow = false
      CountsNulls = false
      NullKeysMatch = false }

/// An int column's cells totalled in 64 bits: what an engine's statement holds for an int sum it widens.
let private wideSum (cells: Cell list) : int64 =
    cells
    |> List.sumBy (fun c ->
        match c with
        | Int i -> int64 i
        | Int64 i -> i
        | _ -> 0L)

/// Whether a cell is a wide total: an int sum the statement holds past 32 bits (`wideSum`).
let private isWide (c: Cell) =
    match c with
    | Int64 v -> v < int64 System.Int32.MinValue || v > int64 System.Int32.MaxValue
    | _ -> false

/// The rows as an engine's own steps read them: an int column holding a wide total is a 64-bit integer
/// column inside the statement, so a comparison, an ordering, a grouping or an aggregate over it reads the
/// 64-bit value, as an engine reads its 64-bit sum. Rows holding no wide total are returned as they are.
let private widen (rows: Rows) : Rows =
    let wide =
        rows.Schema
        |> List.mapi (fun j f -> f.Type = IntType && rows.Rows |> List.exists (fun row -> isWide row[j]))

    if not (List.contains true wide) then
        rows
    else
        let promote (row: Cell[]) =
            row
            |> Array.mapi (fun j c ->
                match wide[j], c with
                | true, Int i -> Int64(int64 i)
                | _ -> c)

        { Schema =
            List.zip rows.Schema wide
            |> List.map (fun (f, w) -> if w then Field.create f.Name Int64Type else f)
          Rows = rows.Rows |> List.map promote }

/// The statement's result rows as a host reads them: an int column holding a wide total is refused past
/// 32 bits, row by row and cell by cell, in the words every dialect's `decodeCell` uses (DECISIONS.md D47).
/// No step inside the statement checks it, so a step that drops the row or the column drops the refusal.
let private readOut (columns: Output list) (rows: Rows) : Result<Cell list list, EvalError> =
    rows.Rows
    |> traverse (fun row ->
        List.zip columns (Array.toList row)
        |> traverse (fun (column, cell) ->
            match column.Type, cell with
            | IntType, Int64 v when isWide cell -> Error(OverflowError("sum overflowed int32: " + string v))
            | IntType, Int64 v -> Ok(Int(int v))
            | _, c -> Ok c))

let rec private run
    (tables: Map<string, Table>)
    (parameters: Parameter list)
    (wrong: Wrong)
    (r: Relation)
    : Result<Rows, EvalError> =
    let go = run tables parameters wrong

    let schemaOf (outputs: Output list) =
        outputs |> List.map (fun o -> Field.create o.Alias o.Type)

    match r with
    | Relation.Scan(table, columns) ->
        match Map.tryFind table tables with
        | None -> Error(UnresolvedSource table)
        | Some t ->
            let cells =
                columns
                |> List.map (fun (physical, _) ->
                    Column.toCells (t.Columns |> List.find (fun c -> c.Name = physical))
                    |> List.toArray)

            Ok
                { Schema = columns |> List.map snd |> schemaOf
                  Rows = [ for i in 0 .. Table.rowCount t - 1 -> cells |> List.map (fun c -> c[i]) |> List.toArray ] }
    | Relation.Where(input, predicate) ->
        go input
        |> Result.map widen
        |> Result.bind (fun rows ->
            let e = toExpr parameters predicate

            rows.Rows
            |> traverse (fun row ->
                DataFrame.evalExprInRow Map.empty rows.Schema (List.ofArray row) e
                |> Result.map (fun c -> if c = Bool true then Some row else None))
            |> Result.map (fun kept -> { rows with Rows = List.choose id kept }))
    | Relation.Select(input, columns) ->
        go input
        |> Result.map (fun rows ->
            let at = columns |> List.map (fun (a, _) -> index rows.Schema a)

            { Schema = columns |> List.map snd |> schemaOf
              Rows =
                rows.Rows
                |> List.map (fun row -> at |> List.map (fun i -> row[i]) |> List.toArray) })
    | Relation.Derive(input, columns) ->
        go input
        |> Result.map widen
        |> Result.bind (fun rows ->
            let exprs = columns |> List.map (fun (s, _) -> toExpr parameters s)

            rows.Rows
            |> traverse (fun row ->
                exprs
                |> traverse (DataFrame.evalExprInRow Map.empty rows.Schema (List.ofArray row))
                |> Result.map List.toArray)
            |> Result.map (fun out ->
                { Schema = columns |> List.map snd |> schemaOf
                  Rows = out }))
    | Relation.Join(left, right, kind, on, columns) ->
        go left
        |> Result.bind (fun l ->
            go right
            |> Result.map (fun rr ->
                let keys = on |> List.map (fun (a, b) -> index l.Schema a, index rr.Schema b)

                let matches (lrow: Cell[]) (rrow: Cell[]) =
                    keys
                    |> List.forall (fun (i, j) ->
                        keyEq lrow[i] rrow[j]
                        || (wrong.NullKeysMatch && Cell.isNull lrow[i] && Cell.isNull rrow[j]))

                let pick (lrow: Cell[]) (rrow: Cell[] option) =
                    columns
                    |> List.map (fun (p, _) ->
                        match p with
                        | Pick.Left a -> lrow[index l.Schema a]
                        | Pick.Right a ->
                            match rrow with
                            | Some row -> row[index rr.Schema a]
                            | None -> Null)
                    |> List.toArray

                let rows =
                    l.Rows
                    |> List.collect (fun lrow ->
                        let hits = rr.Rows |> List.filter (matches lrow)

                        match kind with
                        | Semi -> if List.isEmpty hits then [] else [ pick lrow None ]
                        | Anti -> if List.isEmpty hits then [ pick lrow None ] else []
                        | Inner -> hits |> List.map (fun h -> pick lrow (Some h))
                        | Left
                        | Right
                        | Outer ->
                            if List.isEmpty hits then
                                [ pick lrow None ]
                            else
                                hits |> List.map (fun h -> pick lrow (Some h)))

                { Schema = columns |> List.map snd |> schemaOf
                  Rows = rows }))
    | Relation.Aggregate(input, keys, aggregates, nonEmpty) ->
        go input
        |> Result.map widen
        |> Result.bind (fun rows ->
            let keyAt = keys |> List.map (fun (a, _) -> index rows.Schema a)

            let groups =
                rows.Rows
                |> List.groupBy (fun row -> keyAt |> List.map (fun i -> Cell.token row[i]))
                |> List.map snd

            // SQL answers one row for a keyless aggregate over no rows; `NonEmpty` drops it.
            let groups =
                if
                    List.isEmpty keys
                    && List.isEmpty groups
                    && (wrong.KeylessAlwaysRow || not nonEmpty)
                then
                    [ [] ]
                else
                    groups

            groups
            |> traverse (fun members ->
                let keyCells =
                    match members with
                    | first :: _ -> keyAt |> List.map (fun i -> first[i])
                    | [] -> keyAt |> List.map (fun _ -> Null)

                aggregates
                |> traverse (fun (fn, a, _) ->
                    let i = index rows.Schema a
                    let cells = members |> List.map (fun row -> row[i])

                    if wrong.CountsNulls && fn = Count then
                        Ok(Int(List.length cells))
                    else
                        match fn, DataFrame.aggregateCells fn rows.Schema[i].Type cells with
                        // An int sum past 32 bits is totalled wide, as every engine's statement totals
                        // it, and refused only where a result cell is read (`readOut`, DECISIONS.md D47).
                        | Sum, Error(OverflowError _) when rows.Schema[i].Type = IntType -> Ok(Int64(wideSum cells))
                        | _, answer -> answer)
                |> Result.map (fun cells -> keyCells @ cells |> List.toArray))
            |> Result.map (fun out ->
                { Schema =
                    (keys |> List.map snd) @ (aggregates |> List.map (fun (_, _, o) -> o))
                    |> schemaOf
                  Rows = out }))
    | Relation.Ordered(input, keys, limit, offset) ->
        go input
        |> Result.map widen
        |> Result.map (fun rows ->
            let count (ordinal: int) =
                match (List.item ordinal parameters).Value with
                | Int n -> n
                | _ -> 0

            let ordered =
                match keys with
                | [] -> rows.Rows
                | _ ->
                    let order =
                        if wrong.NullsFirst then
                            // A deliberately wrong engine, for the laws' falsifier: nulls first ascending.
                            fun (a: Cell list) (b: Cell list) ->
                                let flagged (row: Cell list) =
                                    keys
                                    |> List.map (fun (k, _) ->
                                        if Cell.isNull row[index rows.Schema k] then
                                            Int 0
                                        else
                                            Int 1)

                                match compare (flagged a) (flagged b) with
                                | 0 -> DataFrame.rowCompareBy rows.Schema keys a b
                                | c -> c
                        else
                            DataFrame.rowCompareBy rows.Schema keys

                    rows.Rows
                    |> List.map List.ofArray
                    |> List.sortWith order
                    |> List.map List.toArray

            { rows with
                Rows =
                    ordered
                    |> List.skip (min (count offset) ordered.Length)
                    |> List.truncate (count limit) })
    // A window (DECISIONS.md D39), computed by the reference's own window over the input's rows taken in
    // REVERSE: SQL leaves the order of tied rows to the engine, and this engine breaks every tie the other
    // way from the reference, so a window whose order is not total answers differently here.
    | Relation.Window(input, fn, reads, partition, order, o) ->
        go input
        |> Result.map widen
        |> Result.bind (fun rows ->
            let spec: WindowSpec =
                { PartitionBy = partition
                  OrderBy = order
                  Fn = fn
                  Of = Option.defaultValue "" reads
                  As = o.Alias }

            DataFrame.windowStep rows.Schema (rows.Rows |> List.rev |> List.map List.ofArray) spec
            |> Result.map (fun (_, out) ->
                { Schema = rows.Schema @ schemaOf [ o ]
                  Rows = out |> List.rev |> List.map List.toArray }))

/// Run a statement's form over tables keyed and named physically, departing from SQL's meaning as `wrong`
/// says: its rows, positionally.
let executeAs (wrong: Wrong) : PlacementLaws.Executor =
    fun statement tables ->
        run tables statement.Parameters wrong statement.Form
        |> Result.bind (readOut statement.Columns)

/// The reference engine.
let execute: PlacementLaws.Executor = executeAs right

/// Apply the one write (DECISIONS.md D34) to tables keyed and named physically: the rows its form
/// names, each value read from its parameter, appended to its table. A column of the table the form
/// does not write gains a null. Refused, with the reason, for a table the map does not hold, a column
/// the table does not hold, an ordinal with no parameter, or a value its column's type does not admit.
let append (statement: WriteStatement) (tables: Map<string, Table>) : Result<Map<string, Table>, string> =
    let form = statement.Form

    let value (ordinal: int) =
        statement.Parameters
        |> List.tryFind (fun p -> p.Ordinal = ordinal)
        |> Option.map _.Value
        |> function
            | Some v -> Ok v
            | None -> Error(sprintf "the statement binds no parameter %d" ordinal)

    match Map.tryFind form.Table tables with
    | None -> Error(sprintf "no table '%s'" form.Table)
    | Some table ->
        match
            form.Columns
            |> List.tryFind (fun c -> not (table.Schema |> List.exists (fun f -> f.Name = c)))
        with
        | Some c -> Error(sprintf "table '%s' holds no column '%s'" form.Table c)
        | None ->
            form.Rows
            |> traverse (traverse value)
            |> Result.bind (fun rows ->
                List.zip table.Schema table.Columns
                |> traverse (fun (field, column) ->
                    let added =
                        match form.Columns |> List.tryFindIndex (fun c -> c = field.Name) with
                        | Some j -> rows |> List.map (fun r -> List.item j r)
                        | None -> rows |> List.map (fun _ -> Null)

                    Column.ofCells field.Name field.Type (Column.toCells column @ added)
                    |> Result.mapError (fun e -> sprintf "column '%s': %A" field.Name e)))
            |> Result.map (fun columns -> Map.add form.Table { table with Columns = columns } tables)
