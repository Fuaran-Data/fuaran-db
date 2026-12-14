namespace Fuaran.DB

open Fuaran.Core

// ============================================================================
//  The one write (Phase 100, DECISIONS.md D34): append these rows to this
//  table. A table admits it only when the model marks it append-only, and a
//  table so marked declares a key. Nothing else is writable: no update, no
//  delete, no upsert, and no statement that reads, decides and writes.
//
//  The check runs on the tree, before any statement exists, as the read
//  policy does (D5): its verdict is `AppendAdmitted`, which only
//  `Append.admit` constructs, and the provider lowers nothing else to a write.
//
//  The writer is a VALUE the host supplies: a principal and the
//  classifications whose columns it may write. Default-deny, stated once: a
//  writer that may write no classification writes nothing, and a column whose
//  classification it may not write is refused by name. A read grant is not a
//  write grant; the two are separate values.
// ============================================================================

/// What a caller may write (DECISIONS.md D34): a value the host supplies, never one the domain
/// resolves.
type Writer =
    {
        /// Who the writer is, for the record.
        Principal: string
        /// The classifications whose columns the writer may write. None: nothing is written.
        Writable: string list
    }

/// The one write op: append these rows to this table.
type AppendRequest =
    {
        /// The table's model name.
        Table: string
        /// The columns each row supplies, by model name, in the order its cells follow: every column
        /// of the table, each once.
        Columns: string list
        /// The rows, each one cell per column of `Columns`, in that order.
        Rows: Cell list list
    }

/// Why an append is not admitted — closed: each case is one rule. Every one is decided before any
/// statement exists.
[<RequireQualifiedAccess>]
type AppendRefusal =
    /// The writer may write no classification; nothing is written.
    | NoWrites of principal: string
    /// The model holds no table of this name; `tables` are those it holds.
    | UnknownTable of table: string * tables: string list
    /// The table is not marked append-only, so it admits no write.
    | NotAppendOnly of table: string
    /// The table is marked append-only and declares no key, or one the model rules refuse.
    | Unkeyed of table: string
    /// The append carries no row.
    | NoRows of table: string
    /// The append names a column the table does not hold; `columns` are those it holds.
    | UnknownColumn of table: string * column: string * columns: string list
    /// The append names a column twice.
    | RepeatedColumn of table: string * column: string
    /// The append leaves out a column of the table. A row supplies every column, so what is stored is
    /// what the append says, never an engine's default.
    | ColumnMissing of table: string * column: string
    /// The append writes a column whose classification the writer may not write; `writable` names
    /// those it may.
    | ColumnNotWritable of column: ColumnRef * writable: string list
    /// A row, counted from 0, carries another number of cells than the append names columns.
    | RowWidth of row: int * cells: int * columns: int
    /// A cell, in a row counted from 0, is not a value of its column's type.
    | CellType of row: int * column: string * expected: ColumnType * detail: string
    /// A row, counted from 0, has no value in a key column.
    | NullKey of row: int * column: string

/// An admitted append: the only value the provider lowers to a write. Constructed by `Append.admit`
/// alone.
type AppendAdmitted =
    private
        { model: ModelNode
          table: TableSpec
          columns: ColumnSpec list
          rows: Cell list list
          timeout: int option
          principal: string }

    /// The model the append was checked against.
    member a.Model = a.model
    /// The table appended to.
    member a.Table = a.table
    /// The columns each row supplies, in the append's order.
    member a.Columns = a.columns
    /// The rows, each cell in its column's type as Core reads it.
    member a.Rows = a.rows
    /// The tightest statement timeout the model and the table declare, in seconds; `None` when none
    /// declares one. The read limits' row and join caps do not bound a write.
    member a.TimeoutSeconds = a.timeout
    /// The principal it was admitted for.
    member a.Principal = a.principal

/// A table the model declares append-only under a key that resolves (DECISIONS.md D40): what an append is
/// written to and what a table's creation creates. Constructed by `Append.table` alone.
type AppendTable =
    private
        { tableNode: ModelNode
          spec: TableSpec
          columnSpecs: ColumnSpec list
          keyColumns: ColumnSpec list }

    /// The table's model node.
    member t.Node = t.tableNode
    /// The table.
    member t.Table = t.spec
    /// Every column of the table, in model order.
    member t.Columns = t.columnSpecs
    /// The declared key's columns, in key order.
    member t.Key = t.keyColumns

/// The one write's check (`validator:Fuaran.DB.Append`). Pure; writes nothing.
[<RequireQualifiedAccess>]
module Append =

    /// The rule code of a refusal; stable, and what a host matches on.
    let code (r: AppendRefusal) : string =
        match r with
        | AppendRefusal.NoWrites _ -> "DB-WRITE-NONE"
        | AppendRefusal.UnknownTable _ -> "DB-WRITE-TABLE-UNKNOWN"
        | AppendRefusal.NotAppendOnly _ -> "DB-WRITE-NOT-APPEND-ONLY"
        | AppendRefusal.Unkeyed _ -> "DB-WRITE-UNKEYED"
        | AppendRefusal.NoRows _ -> "DB-WRITE-NO-ROWS"
        | AppendRefusal.UnknownColumn _ -> "DB-WRITE-COLUMN-UNKNOWN"
        | AppendRefusal.RepeatedColumn _ -> "DB-WRITE-COLUMN-REPEATED"
        | AppendRefusal.ColumnMissing _ -> "DB-WRITE-COLUMN-MISSING"
        | AppendRefusal.ColumnNotWritable _ -> "DB-WRITE-COLUMN-NOT-WRITABLE"
        | AppendRefusal.RowWidth _ -> "DB-WRITE-ROW-WIDTH"
        | AppendRefusal.CellType _ -> "DB-WRITE-CELL-TYPE"
        | AppendRefusal.NullKey _ -> "DB-WRITE-KEY-NULL"

    /// Every refusal code, in declaration order.
    let codes =
        [ "DB-WRITE-NONE"
          "DB-WRITE-TABLE-UNKNOWN"
          "DB-WRITE-NOT-APPEND-ONLY"
          "DB-WRITE-UNKEYED"
          "DB-WRITE-NO-ROWS"
          "DB-WRITE-COLUMN-UNKNOWN"
          "DB-WRITE-COLUMN-REPEATED"
          "DB-WRITE-COLUMN-MISSING"
          "DB-WRITE-COLUMN-NOT-WRITABLE"
          "DB-WRITE-ROW-WIDTH"
          "DB-WRITE-CELL-TYPE"
          "DB-WRITE-KEY-NULL" ]

    let private listed (xs: string list) =
        if List.isEmpty xs then "none" else String.concat ", " xs

    /// A refusal as one sentence, naming the rule.
    let describe (r: AppendRefusal) : string =
        match r with
        | AppendRefusal.NoWrites p -> sprintf "'%s' may write no classification, so nothing is written" p
        | AppendRefusal.UnknownTable(t, ts) -> sprintf "the model holds no table '%s'; it holds: %s" t (listed ts)
        | AppendRefusal.NotAppendOnly t ->
            sprintf "table '%s' is not marked append-only, and a table not so marked admits no write" t
        | AppendRefusal.Unkeyed t -> sprintf "table '%s' is marked append-only and declares no key the rules admit" t
        | AppendRefusal.NoRows t -> sprintf "the append to table '%s' carries no row" t
        | AppendRefusal.UnknownColumn(t, c, cs) ->
            sprintf "table '%s' holds no column '%s'; its columns are: %s" t c (listed cs)
        | AppendRefusal.RepeatedColumn(t, c) -> sprintf "the append to table '%s' names column '%s' twice" t c
        | AppendRefusal.ColumnMissing(t, c) ->
            sprintf "the append to table '%s' leaves out column '%s'; a row supplies every column" t c
        | AppendRefusal.ColumnNotWritable(c, w) ->
            sprintf
                "column '%s' of table '%s' is classified '%s', which the writer may not write; it may write: %s"
                c.Column
                c.Table
                c.Classification
                (listed w)
        | AppendRefusal.RowWidth(i, n, m) -> sprintf "row %d carries %d cell(s); the append names %d column(s)" i n m
        | AppendRefusal.CellType(i, c, ty, d) ->
            sprintf "row %d's cell in column '%s' is not a %s value: %s" i c (ColumnType.tag ty) d
        | AppendRefusal.NullKey(i, c) -> sprintf "row %d has no value in key column '%s'" i c

    let private firstError (checks: (unit -> AppendRefusal option) list) : AppendRefusal option =
        checks |> List.tryPick (fun check -> check ())

    /// The cell as Core reads it in a column of type `ty`, or why it is not one.
    let private cellOf (ty: ColumnType) (name: string) (cell: Cell) : Result<Cell, string> =
        match Column.ofCells name ty [ cell ] with
        | Ok col ->
            match Column.toCells col with
            | [ c ] -> Ok c
            | cs -> Error(sprintf "Core read %d cells from one" (List.length cs))
        | Error e -> Error(sprintf "%A" e)

    /// The table `name` names, when the model holds it, marks it append-only and declares a key whose
    /// every column resolves (DECISIONS.md D40): the first of `DB-WRITE-TABLE-UNKNOWN`,
    /// `DB-WRITE-NOT-APPEND-ONLY` and `DB-WRITE-UNKEYED` otherwise. Pure.
    let table (model: ModelNode) (name: string) : Result<AppendTable, AppendRefusal> =
        match Model.tryTable name model with
        | None -> Error(AppendRefusal.UnknownTable(name, Model.tables model |> List.map (fun (_, t) -> t.Name)))
        | Some(node, _) when not (Model.isAppendOnly node) -> Error(AppendRefusal.NotAppendOnly name)
        | Some(node, spec) ->
            let columns = Model.columns node

            let key =
                Model.keyOf node
                |> Option.map (fun (_, k) ->
                    k.ColumnIds
                    |> List.map (fun id -> columns |> List.tryPick (fun (n, c) -> if n.Id = id then Some c else None)))

            match key with
            | Some(_ :: _ as resolved) when List.forall Option.isSome resolved ->
                Ok
                    { tableNode = node
                      spec = spec
                      columnSpecs = columns |> List.map snd
                      keyColumns = List.choose id resolved }
            | Some _
            | None -> Error(AppendRefusal.Unkeyed name)

    /// Check one append for one writer against a model: the table is known, marked append-only and
    /// keyed; the append names every column of the table once and nothing else; the writer may write
    /// each column's classification; and every row carries one cell of its column's type per column,
    /// with a value in every key column. The first rule broken refuses it, in that order.
    let admit (writer: Writer) (model: ModelNode) (request: AppendRequest) : Result<AppendAdmitted, AppendRefusal> =
        let name = request.Table

        match table model name with
        | _ when List.isEmpty writer.Writable -> Error(AppendRefusal.NoWrites writer.Principal)
        | Error r -> Error r
        | Ok target ->
            let columns = target.Columns
            let names = columns |> List.map _.Name
            let keyNames = target.Key |> List.map _.Name

            let byName (c: string) =
                columns |> List.tryFind (fun spec -> spec.Name = c)

            let refusal =
                firstError
                    [ fun () ->
                          request.Columns
                          |> List.tryFind (byName >> Option.isNone)
                          |> Option.map (fun c -> AppendRefusal.UnknownColumn(name, c, names))
                      fun () ->
                          request.Columns
                          |> List.countBy id
                          |> List.tryFind (fun (_, n) -> n > 1)
                          |> Option.map (fun (c, _) -> AppendRefusal.RepeatedColumn(name, c))
                      fun () ->
                          names
                          |> List.tryFind (fun c -> not (List.contains c request.Columns))
                          |> Option.map (fun c -> AppendRefusal.ColumnMissing(name, c))
                      fun () ->
                          request.Columns
                          |> List.choose byName
                          |> List.tryFind (fun c -> not (List.contains c.Classification writer.Writable))
                          |> Option.map (fun c ->
                              AppendRefusal.ColumnNotWritable(
                                  { Table = name
                                    Column = c.Name
                                    Classification = c.Classification },
                                  writer.Writable
                              ))
                      fun () ->
                          if List.isEmpty request.Rows then
                              Some(AppendRefusal.NoRows name)
                          else
                              None
                      fun () ->
                          let width = List.length request.Columns

                          request.Rows
                          |> List.indexed
                          |> List.tryFind (fun (_, r) -> List.length r <> width)
                          |> Option.map (fun (i, r) -> AppendRefusal.RowWidth(i, List.length r, width)) ]

            match refusal with
            | Some r -> Error r
            | None ->
                let specs = request.Columns |> List.choose byName

                let readRow (i: int) (row: Cell list) : Result<Cell list, AppendRefusal> =
                    List.zip specs row
                    |> List.fold
                        (fun acc (spec, cell) ->
                            acc
                            |> Result.bind (fun cells ->
                                match cellOf spec.Type spec.Name cell with
                                | Error d -> Error(AppendRefusal.CellType(i, spec.Name, spec.Type, d))
                                | Ok Null when List.contains spec.Name keyNames ->
                                    Error(AppendRefusal.NullKey(i, spec.Name))
                                | Ok c -> Ok(cells @ [ c ])))
                        (Ok [])

                request.Rows
                |> List.indexed
                |> List.fold
                    (fun acc (i, row) ->
                        acc
                        |> Result.bind (fun rows -> readRow i row |> Result.map (fun r -> rows @ [ r ])))
                    (Ok [])
                |> Result.map (fun rows ->
                    let timeouts =
                        PolicyLimits.limitsOf model @ PolicyLimits.limitsOf target.Node
                        |> List.choose _.TimeoutSeconds

                    { model = model
                      table = target.Table
                      columns = specs
                      rows = rows
                      timeout = PolicyLimits.tightestUpper timeouts
                      principal = writer.Principal })
