namespace Fuaran.DB.Provider

open Fuaran.Core
open Fuaran.Compute

// ============================================================================
//  The statement (Phase 1900) — what the provider answers: text, an ordered list
//  of typed parameter cells, the result schema, and the ABSTRACT FORM the text was
//  rendered from.
//
//  The form is the statement as data. Two properties hold of it by construction,
//  and the placement laws hold them of every statement the provider emits:
//
//   * NO VALUE IS TEXT. `Scalar` has no literal case: a value the pipeline names
//     (a literal, a bound parameter, a bound list, a pinned clock reading, a page
//     size) reaches the form only as a `Parameter` ordinal into the statement's
//     parameter list.
//   * NO IDENTIFIER COMES FROM THE REQUEST. A `Scan` names the model's PHYSICAL
//     table and column identifiers; every other identifier is an alias the
//     provider minted (`c1`, `c2`, …). The pipeline's own names — a column's model
//     name, a rename, an aggregate's name — ride `Output.Name`, which is never
//     rendered: the statement's result is read POSITIONALLY into them.
// ============================================================================

/// A construct of the transform algebra a dialect renders and may refuse. The provider asks the
/// dialect about each one it is about to emit, and a refused one places the fold boundary.
[<RequireQualifiedAccess>]
type Construct =
    /// A scalar function.
    | Function of ScalarFn
    /// A binary operator: arithmetic, comparison, logical or substring predicate.
    | Operator of BinOp
    /// An aggregate in a grouping.
    | Aggregate of AggFn
    /// A join of this kind.
    | Join of JoinKind
    /// A parameter of this column type.
    | Parameter of ColumnType
    /// A cast to this type. Inside the declared subset only from an operand whose type the schema
    /// decides, along a pair whose meaning no engine reinterprets (DECISIONS.md D15.2): the dialect is
    /// asked about each cast it would emit.
    | Cast of ColumnType
    /// An exact rounding (DECISIONS.md D41): `Quotient`'s dividend over its divisor, or `Rounded`'s one
    /// operand, brought to `scale` places under `mode` with one rounding of the exact value. `operands`
    /// is each operand's type, an int or a decimal, the dividend first; `places` is the most places any
    /// decimal value written in the operands carries, so a dialect that reads an operand at a fixed
    /// scale can refuse one it would round. Rendered through `RenderFunction` over the rendered operands.
    | Rounding of mode: RoundingMode * scale: int * operands: ColumnType list * places: int
    /// A membership test against an empty list, which SQL cannot spell. Outside the declared subset.
    | EmptyList
    /// A read through a curve given as knots (`Interpolate`). Outside the declared subset.
    | Interpolation
    /// A binary arithmetic operator whose operands carry static exact-decimal `(precision, scale)`
    /// bounds (DECISIONS.md D15.5, D27), so a fixed-scale dialect can refuse truncating decimal
    /// arithmetic by name without refusing float or integer arithmetic.
    | DecimalOperator of op: BinOp * left: (int * int) * right: (int * int)
    /// A multi-row append (DECISIONS.md D34): one `INSERT` of `rows` rows of `columns` values each, every
    /// value a parameter. Asked once per write, so an engine with a ceiling on a statement's parameters
    /// or on a `VALUES` list's rows refuses an append above it by name.
    | Append of rows: int * columns: int
    /// A window function (DECISIONS.md D39): the function, the type of the column it reads (`None` for
    /// one computed from its order alone), and the types of its partition keys and of its order keys
    /// with their directions. Its frame is the function's own. Rendered through `RenderFunction` over
    /// the rendered column it reads, if any, then each partition key, then each order key, in order.
    | Window of
        fn: WindowFn *
        reads: ColumnType option *
        partition: ColumnType list *
        order: (ColumnType * SortDir) list
    /// A distinct's comparison of a column of this type (DECISIONS.md D45): the engine keeps one row of
    /// every set of rows equal in every column, so a column's equality decides which rows are one. Asked
    /// once per column of the distinct, in order. A distinct renders as a grouping on every column with no
    /// aggregate, never through `RenderFunction`.
    | Distinct of ColumnType

/// A scalar expression of the statement, over the columns of the relation it is evaluated in.
/// There is no literal case: every value is a parameter.
[<RequireQualifiedAccess>]
type Scalar =
    /// A column of the input relation, by its minted alias.
    | Column of alias: string
    /// The statement's parameter at this 0-based ordinal.
    | Parameter of ordinal: int
    /// A scalar function over its arguments.
    | Function of ScalarFn * Scalar list
    /// A binary operator.
    | Operator of BinOp * Scalar * Scalar
    /// Three-valued negation.
    | Not of Scalar
    /// The presence test; always a boolean.
    | IsNull of Scalar
    /// The first present argument.
    | Coalesce of Scalar list
    /// The first branch whose condition holds, else the otherwise branch.
    | Case of cases: (Scalar * Scalar) list * otherwise: Scalar
    /// Three-valued membership in a non-empty list.
    | InList of Scalar * Scalar list
    /// A conversion of a value to this type, along a pair the declared subset admits (DECISIONS.md D15.2).
    | Cast of ColumnType * Scalar
    /// An exact rounding (DECISIONS.md D41): the `Construct.Rounding` it renders through, and its
    /// operands, the dividend first.
    | Rounding of Construct * Scalar list

/// One column a relation produces: the alias the statement knows it by, and its field: the name the
/// pipeline knows it by, its type, and the unit, label and description it carries (DECISIONS.md D12).
/// `Name` is never rendered.
type Output =
    {
        /// The minted alias, unique within the statement.
        Alias: string
        /// The column's field. Its name is the pipeline's (a model name, or a name a step gave it), its
        /// type the reference evaluator's at that step, and its unit the model's or the step's.
        Field: Field
    }

    /// The pipeline's name for the column.
    member o.Name = o.Field.Name
    /// The column's type, as the reference evaluator types it at that step.
    member o.Type = o.Field.Type

/// Where a column of a join's output comes from.
[<RequireQualifiedAccess>]
type Pick =
    /// The left relation's column with this alias.
    | Left of alias: string
    /// The right relation's column with this alias.
    | Right of alias: string

/// The statement's abstract form: a relation built step by step, each step wrapping the last. Every
/// case is one `SELECT` when rendered.
[<RequireQualifiedAccess>]
type Relation =
    /// The model table with this PHYSICAL identifier, its physical columns read as these outputs.
    | Scan of table: string * columns: (string * Output) list
    /// The rows of the input whose predicate holds.
    | Where of Relation * Scalar
    /// The input's columns, by alias, kept or renamed as these outputs, in this order.
    | Select of Relation * columns: (string * Output) list
    /// A join on `(left alias, right alias)` key equalities. A null key matches nothing. `Semi` and
    /// `Anti` keep the left columns only.
    | Join of
        left: Relation *
        right: Relation *
        kind: JoinKind *
        on: (string * string) list *
        columns: (Pick * Output) list
    /// One row per distinct key, keys then aggregates. `NonEmpty` drops the one row a keyless
    /// aggregate over no rows answers in SQL, which the reference evaluator does not answer. A lowered
    /// `Distinct` is this case keyed by every column of its input, with no aggregate (DECISIONS.md D45).
    | Aggregate of Relation * keys: (string * Output) list * aggregates: (AggFn * string * Output) list * nonEmpty: bool
    /// The input's rows with each output computed from them: a column carried through is a
    /// `Scalar.Column`, a derived one its expression (DECISIONS.md D15). One `SELECT` of expressions.
    | Derive of Relation * columns: (Scalar * Output) list
    /// The input ordered by the keys — nulls last in either direction, as the reference orders them —
    /// then `offset` rows skipped and `limit` taken, both parameter ordinals.
    | Ordered of Relation * keys: (string * SortDir) list * limit: int * offset: int
    /// The input's columns, then one computed by a window function (DECISIONS.md D39): over the column
    /// `reads` names, if any, in partitions of equal `partition` values, each in `order` with nulls last
    /// in either direction. One `SELECT` over the input, so a window over a grouping, and a filter or a
    /// page over a window, nest as any other step does.
    | Window of
        Relation *
        fn: WindowFn *
        reads: string option *
        partition: string list *
        order: (string * SortDir) list *
        output: Output

/// One bound parameter of a statement.
type Parameter =
    {
        /// Its 0-based position in the statement's parameter list.
        Ordinal: int
        /// The marker the text carries for it, as the dialect writes one.
        Marker: string
        /// The value.
        Value: Cell
        /// The value's column type, decided by the value or, for a null, by the expression around it.
        Type: ColumnType
        /// The dialect's name for that type.
        DialectType: string
    }

/// The abstract form of the one write (DECISIONS.md D34): one multi-row `INSERT` into one model table.
/// As for a read, no value is text and no identifier comes from the request: the table and its columns
/// are the model's PHYSICAL identifiers, and every value is a parameter ordinal.
type AppendForm =
    {
        /// The table's PHYSICAL identifier.
        Table: string
        /// The columns written, by PHYSICAL identifier, in the order each row's values follow.
        Columns: string list
        /// One list of parameter ordinals per row, one ordinal per column.
        Rows: int list list
    }

/// A write statement (DECISIONS.md D34): the text a dialect rendered, its parameters in marker order,
/// and the form the text was rendered from. A TYPE apart from `Statement`: it carries no result
/// columns, and a host's read path, which takes a `Statement` and answers rows, cannot be handed one.
type WriteStatement =
    {
        /// The statement text: an `INSERT` whose every identifier is a physical identifier of the
        /// model and whose every value is a parameter marker.
        Text: string
        /// The parameters, in ordinal order: row by row, column by column.
        Parameters: Parameter list
        /// The abstract form `Text` renders.
        Form: AppendForm
        /// The statement timeout, in seconds, the model and the table declare; `None` when neither
        /// declares one.
        TimeoutSeconds: int option
    }

/// One column of a table's creation (DECISIONS.md D40): its PHYSICAL identifier, its column type, and
/// whether the declared key holds it.
type CreateColumn =
    {
        /// The column's PHYSICAL identifier.
        Name: string
        /// Its column type.
        Type: ColumnType
        /// Whether the table's declared key holds it. A key column is created `NOT NULL`.
        InKey: bool
    }

/// The abstract form of an append-only table's creation (DECISIONS.md D40): the table and its columns by
/// PHYSICAL identifier, in model order, and the declared key in key order. No identifier comes from a
/// request and no value appears: the statement binds no parameter.
type CreateForm =
    {
        /// The table's PHYSICAL identifier.
        Table: string
        /// Every column of the table, in model order.
        Columns: CreateColumn list
        /// The declared key's columns, by PHYSICAL identifier, in key order.
        Key: string list
    }

/// The statement that creates an append-only table (DECISIONS.md D40): a dialect's text and the form it
/// renders. A type apart from a read and from a write: it carries no parameters and no result columns.
type CreateStatement =
    {
        /// The statement text, idempotent where the engine allows it.
        Text: string
        /// The abstract form `Text` renders.
        Form: CreateForm
    }

/// An int sum a statement totals in 64 bits and reads back as an int (DECISIONS.md D47): the result column
/// it reaches, in the pipeline's names, and the planned step of the grouping that totals it. A cell of it past
/// 32 bits is refused where the result is read, as the reference refuses the sum, so the refusal holds only
/// when every row of the result is read.
type PendingSum =
    {
        /// The result column the sum reaches.
        Column: string
        /// The planned step of the grouping that totals it, from 1.
        Step: int
    }

/// A statement: the text a dialect rendered, its parameters in marker order, the result schema in
/// the pipeline's names (read positionally), and the form the text was rendered from.
type Statement =
    {
        /// The statement text. Every identifier in it is a physical identifier of the model or an
        /// alias the provider minted; every value is a parameter marker.
        Text: string
        /// The parameters, in ordinal order.
        Parameters: Parameter list
        /// The result columns, in the order the statement selects them.
        Columns: Output list
        /// The abstract form `Text` renders.
        Form: Relation
        /// The statement timeout, in seconds, from the cost limits the pipeline was admitted under
        /// (DECISIONS.md D5). `Some` on every statement `FoldSplit.lower` answers; `None` only
        /// from the placement laws, which certify where the split falls and admit nothing.
        TimeoutSeconds: int option
        /// The admitted `MaxRows` when steps are left to run over this statement's result: the
        /// statement asks for one row more, so a result longer than this was cut (DECISIONS.md D36).
        /// `None` when nothing is left after the split, or no cap was admitted.
        RowCap: int option
        /// An int sum the statement's result carries (DECISIONS.md D47): a result cut at `RowCap` is then
        /// refused, since a row left unread may hold the sum past 32 bits. `None` when it carries none.
        PendingSum: PendingSum option
    }

/// Reading a relation and a statement.
[<RequireQualifiedAccess>]
module Relation =

    /// The columns a relation produces, in order.
    let rec outputs (r: Relation) : Output list =
        match r with
        | Relation.Scan(_, columns) -> columns |> List.map snd
        | Relation.Where(input, _) -> outputs input
        | Relation.Select(_, columns) -> columns |> List.map snd
        | Relation.Derive(_, columns) -> columns |> List.map snd
        | Relation.Join(_, _, _, _, columns) -> columns |> List.map snd
        | Relation.Aggregate(_, keys, aggregates, _) ->
            (keys |> List.map snd) @ (aggregates |> List.map (fun (_, _, o) -> o))
        | Relation.Ordered(input, _, _, _) -> outputs input
        | Relation.Window(input, _, _, _, _, output) -> outputs input @ [ output ]

    /// Every physical identifier a relation names — its scanned tables and their columns — in order.
    let rec physicalIdentifiers (r: Relation) : string list =
        match r with
        | Relation.Scan(table, columns) -> table :: (columns |> List.map fst)
        | Relation.Where(input, _)
        | Relation.Select(input, _)
        | Relation.Derive(input, _)
        | Relation.Aggregate(input, _, _, _)
        | Relation.Ordered(input, _, _, _)
        | Relation.Window(input, _, _, _, _, _) -> physicalIdentifiers input
        | Relation.Join(left, right, _, _, _) -> physicalIdentifiers left @ physicalIdentifiers right

    let rec private scalarAliases (s: Scalar) : string list =
        match s with
        | Scalar.Column a -> [ a ]
        | Scalar.Parameter _ -> []
        | Scalar.Function(_, args)
        | Scalar.Rounding(_, args)
        | Scalar.Coalesce args -> args |> List.collect scalarAliases
        | Scalar.Operator(_, a, b) -> scalarAliases a @ scalarAliases b
        | Scalar.Not x
        | Scalar.IsNull x
        | Scalar.Cast(_, x) -> scalarAliases x
        | Scalar.Case(cases, otherwise) ->
            (cases |> List.collect (fun (w, t) -> scalarAliases w @ scalarAliases t))
            @ scalarAliases otherwise
        | Scalar.InList(x, items) -> scalarAliases x @ (items |> List.collect scalarAliases)

    /// Every alias a relation mints or reads, with duplicates.
    let rec aliases (r: Relation) : string list =
        let minted = outputs r |> List.map _.Alias

        let read =
            match r with
            | Relation.Scan _ -> []
            | Relation.Where(input, p) -> aliases input @ scalarAliases p
            | Relation.Select(input, columns) -> aliases input @ (columns |> List.map fst)
            | Relation.Derive(input, columns) -> aliases input @ (columns |> List.collect (fst >> scalarAliases))
            | Relation.Join(left, right, _, on, columns) ->
                aliases left
                @ aliases right
                @ (on |> List.collect (fun (a, b) -> [ a; b ]))
                @ (columns
                   |> List.map (fun (p, _) ->
                       match p with
                       | Pick.Left a
                       | Pick.Right a -> a))
            | Relation.Aggregate(input, keys, aggregates, _) ->
                aliases input
                @ (keys |> List.map fst)
                @ (aggregates |> List.map (fun (_, a, _) -> a))
            | Relation.Ordered(input, keys, _, _) -> aliases input @ (keys |> List.map fst)
            | Relation.Window(input, _, reads, partition, order, _) ->
                aliases input @ Option.toList reads @ partition @ (order |> List.map fst)

        minted @ read

    let rec private scalarParameters (s: Scalar) : int list =
        match s with
        | Scalar.Column _ -> []
        | Scalar.Parameter i -> [ i ]
        | Scalar.Function(_, args)
        | Scalar.Rounding(_, args)
        | Scalar.Coalesce args -> args |> List.collect scalarParameters
        | Scalar.Operator(_, a, b) -> scalarParameters a @ scalarParameters b
        | Scalar.Not x
        | Scalar.IsNull x
        | Scalar.Cast(_, x) -> scalarParameters x
        | Scalar.Case(cases, otherwise) ->
            (cases |> List.collect (fun (w, t) -> scalarParameters w @ scalarParameters t))
            @ scalarParameters otherwise
        | Scalar.InList(x, items) -> scalarParameters x @ (items |> List.collect scalarParameters)

    /// Every parameter ordinal a relation references, with duplicates, in the order the text
    /// renders them.
    let rec parameters (r: Relation) : int list =
        match r with
        | Relation.Scan _ -> []
        | Relation.Where(input, p) -> parameters input @ scalarParameters p
        | Relation.Select(input, _)
        | Relation.Aggregate(input, _, _, _)
        | Relation.Window(input, _, _, _, _, _) -> parameters input
        // The computed columns are rendered before the select they read from.
        | Relation.Derive(input, columns) -> (columns |> List.collect (fst >> scalarParameters)) @ parameters input
        | Relation.Join(left, right, _, _, _) -> parameters left @ parameters right
        | Relation.Ordered(input, _, limit, offset) -> parameters input @ [ limit; offset ]

/// The exact route a dialect spells an exact rounding with (DECISIONS.md D41): integer division over the
/// operands scaled to integers, truncated toward zero, then ONE rounding of the exact quotient read from
/// its remainder, as the reference rounds. Never the engine's own decimal quotient, which would round
/// first at a scale of its own choosing and could round a tie a second time.
[<RequireQualifiedAccess>]
module ExactRounding =

    /// The largest scale an exact rounding may name: the reference refuses a scale outside `0 .. 1000` by
    /// name (compute's `DecimalArith.maxScale`), so a rounding past it stays where that refusal is.
    let maxScale = 1000

    /// `q` moved one away from zero where `mode` rounds the exact quotient `n / d` past it: `q` is the
    /// quotient truncated toward zero and `r` the remainder `n - q * d`, every one an expression over the
    /// engine's exact integers with `%` and `abs`. The half-way modes compare the remainder with what
    /// is left of the divisor, `|r|` against `|d| - |r|`, so twice the remainder is never computed and
    /// cannot overflow.
    let adjusted (mode: RoundingMode) (n: string) (d: string) (q: string) (r: string) : string =
        let absR = "abs(" + r + ")"
        let rest = "(abs(" + d + ") - " + absR + ")"
        let negative = "((" + n + " < 0) <> (" + d + " < 0))"

        let away =
            match mode with
            | RoundingMode.Down -> None
            | RoundingMode.Up -> Some("(" + r + " <> 0)")
            | RoundingMode.Ceiling -> Some("(" + r + " <> 0 AND NOT " + negative + ")")
            | RoundingMode.Floor -> Some("(" + r + " <> 0 AND " + negative + ")")
            | RoundingMode.HalfUp -> Some("(" + absR + " >= " + rest + ")")
            | RoundingMode.HalfDown -> Some("(" + absR + " > " + rest + ")")
            | RoundingMode.HalfEven ->
                Some(
                    "("
                    + absR
                    + " > "
                    + rest
                    + " OR ("
                    + absR
                    + " = "
                    + rest
                    + " AND "
                    + q
                    + " % 2 <> 0))"
                )

        match away with
        | None -> q
        | Some cond ->
            "("
            + q
            + " + CASE WHEN "
            + cond
            + " THEN CASE WHEN "
            + negative
            + " THEN -1 ELSE 1 END ELSE 0 END)"

    /// The route as one correlated scalar subquery, so each operand is read once: `n` and `d` are the
    /// scaled dividend and divisor as the engine's exact integers (`d` null, or answering a null
    /// quotient, where the divisor is zero), `quotient` and `remainder` spell the truncated division over
    /// the names `fq_n` and `fq_d`, and `scaled` brings the adjusted integer back to the rounding's scale.
    let subquery
        (mode: RoundingMode)
        (n: string)
        (d: string)
        (quotient: string)
        (remainder: string)
        (scaled: string -> string)
        : string =
        "(SELECT "
        + scaled (adjusted mode "fq_n" "fq_d" "fq_q" "fq_r")
        + " FROM (SELECT "
        + quotient
        + " AS fq_q, "
        + remainder
        + " AS fq_r, fq_n, fq_d FROM (SELECT "
        + n
        + " AS fq_n, "
        + d
        + " AS fq_d) AS fq_0) AS fq_1)"

    /// `10^k` as integer digits, for an engine to read as an exact integer.
    let power (k: int) : string = "1" + System.String('0', k)

    /// `10^-k` as decimal digits, for an engine to read as an exact decimal of `k` places.
    let fraction (k: int) : string =
        if k <= 0 then
            "1"
        else
            "0." + System.String('0', k - 1) + "1"

/// Reading a statement's result.
[<RequireQualifiedAccess>]
module Statement =

    /// The result schema in the pipeline's names, each column's unit and metadata included: what the
    /// local suffix reads, so the evaluator re-checks a pushed-down result's units.
    let schema (s: Statement) : Schema = s.Columns |> List.map _.Field

    /// The statement's rows as a table in the pipeline's names, read POSITIONALLY: the i-th cell of
    /// every row is the i-th column. A row of another width, or a cell its column's type does not
    /// admit, is refused by name rather than read. So is a result longer than the statement's
    /// `RowCap`: those rows were cut, and only `FoldSplit.answer` reads a cut result (DECISIONS.md
    /// D36), so no reader hands back more than `MaxRows` rows.
    let toTable (s: Statement) (rows: Cell list list) : Result<Table, ColumnError> =
        let width = List.length s.Columns
        let cut = s.RowCap |> Option.filter (fun cap -> List.length rows > cap)

        match cut, rows |> List.indexed |> List.tryFind (fun (_, r) -> List.length r <> width) with
        | Some cap, _ ->
            Error(
                ColumnError.MalformedShape(
                    sprintf
                        "the statement returned more than its %d-row cap, so its rows were cut; FoldSplit.answer reads a cut result"
                        cap
                )
            )
        | None, Some(i, r) ->
            Error(
                ColumnError.MalformedShape(
                    sprintf "result row %d carries %d cell(s); the statement selects %d" i (List.length r) width
                )
            )
        | None, None ->
            let columns =
                s.Columns
                |> List.mapi (fun j o -> Column.ofCells o.Name o.Type (rows |> List.map (fun r -> List.item j r)))
                |> List.fold (fun acc c -> acc |> Result.bind (fun cs -> c |> Result.map (fun c -> c :: cs))) (Ok [])
                |> Result.map List.rev

            columns
            |> Result.bind (fun columns ->
                let table = { Schema = schema s; Columns = columns }
                Table.validate table |> Result.map (fun () -> table))
