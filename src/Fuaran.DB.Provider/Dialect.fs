namespace Fuaran.DB.Provider

open Fuaran.Core
open Fuaran.Compute

/// The dialect seam (`seam:Fuaran.DB.Provider.Dialect`): what one database engine contributes to a
/// statement, as a record of functions. The provider decides WHAT a statement says — which steps
/// lower, which identifiers and parameters it carries, and its shape as nested selects — and the
/// dialect decides how that is SPELLED. It never sees a request: every string it is handed is an
/// identifier from the model, an alias the provider minted, a parameter marker, or text it rendered
/// itself.
///
/// No dialect ships with the provider (DECISIONS.md D4.6). A dialect is a value of this record, in
/// its own package.
type Dialect =
    {
        /// The dialect's name, for reports.
        Name: string
        /// Quote one identifier. Total over any text: the identifier is a model's physical
        /// identifier or a minted alias, and a dialect escapes whatever its quoting needs.
        QuoteIdentifier: string -> string
        /// The marker for the parameter at this 0-based ordinal.
        ParameterMarker: int -> string
        /// A value of this type entering the statement — a scanned column, or a parameter marker — as
        /// the engine must read it to compare, group and order it as the reference does: identity
        /// where it already does. A dialect whose engine compares strings by a declared collation
        /// re-declares it here, so the comparison the statement makes is the reference's and not the
        /// source's (DECISIONS.md D11).
        ReadValue: ColumnType -> string -> string
        /// Render a scalar function, an operator or a cast over its already-rendered arguments. Called
        /// only for a construct `Refuses` admitted. A logical operator's arguments arrive as conditions,
        /// every other argument as a value.
        RenderFunction: Construct -> string list -> string
        /// Render an aggregate over its already-rendered argument, given the type of the column it
        /// aggregates: an engine whose aggregate types differ from the reference's widens or casts
        /// here (DECISIONS.md D8). Called only for an aggregate `Refuses` admitted.
        RenderAggregate: AggFn -> ColumnType -> string -> string
        /// A boolean VALUE read where a condition is required: identity for an engine with a boolean
        /// type, a comparison for one without (DECISIONS.md D8).
        ValueAsCondition: string -> string
        /// A CONDITION read where a boolean value is required, keeping its three values: identity for
        /// an engine with a boolean type, a `CASE` for one without (DECISIONS.md D8).
        ConditionAsValue: string -> string
        /// The clause that orders a select by these rendered keys — NULLS LAST in either direction,
        /// as the reference evaluator orders them — skips the rows `offset` names and takes the rows
        /// `limit` names (both rendered parameter markers).
        RenderPaging: (string * SortDir) list -> string -> string -> string
        /// The dialect's name for a column type, carried on each parameter.
        MapType: ColumnType -> string
        /// `Some reason` for a construct the dialect does not lower. The provider asks before it
        /// emits each one; a refusal places the fold boundary at that step, and the step runs in the
        /// reference evaluator instead.
        Refuses: Construct -> string option
        /// The statement that reads the source's own change counter or log position as one row of
        /// one column, or `None` where the engine keeps none. A source fingerprinted by
        /// `ChangeCounter` is probed through it (`Probe`, DECISIONS.md D6).
        ChangeCounter: string option
        /// The statement that creates an append-only table of this form (DECISIONS.md D40), its name
        /// already rendered as a statement names it (`SchemaTables.quoteTable`): each column in the
        /// engine type that holds its column type, the key's columns `NOT NULL`, and the declared key as
        /// the primary key. Idempotent where the engine allows it. `Error reason` refuses the creation
        /// by name: a column no engine type holds exactly, or a key past the engine's ceiling.
        RenderCreate: string -> CreateForm -> Result<string, string>
        /// The codes the engine reports a key violation by, as a host's driver gives them (DECISIONS.md
        /// D40): `Write.classify` reads an engine error carrying one of them as a conflict.
        KeyConflictCodes: string list
    }

/// A table a host states sits in a named schema (DECISIONS.md D25): the model's physical identifier for
/// it, and the two parts a statement names it by. The host that builds the dialect states it. It is never
/// read from a request, and never found by splitting an identifier on a dot: a physical identifier may
/// hold one.
type SchemaTable =
    {
        /// The table's physical identifier in the model (`TableSpec.Physical`).
        Physical: string
        /// The schema the table sits in.
        Schema: string
        /// The table's name in that schema.
        Name: string
    }

/// A dialect's identifier quoting, carrying the tables a host stated in a schema (DECISIONS.md D25). It
/// IS the dialect's `QuoteIdentifier`: called, it quotes one identifier exactly as the dialect does, in
/// every position. The provider reads the stated tables only where a statement names a table
/// (`SchemaTables.quoteTable`), so a column or an alias whose text equals a stated table's is never
/// rendered as two parts. Built by `SchemaTables.state`.
[<Sealed>]
type SchemaQuoting internal (quote: string -> string, tables: Map<string, SchemaTable>) =
    inherit FSharpFunc<string, string>()

    /// The dialect's own quoting of one identifier.
    member _.Quote: string -> string = quote

    /// The stated tables, by physical identifier.
    member _.Tables: Map<string, SchemaTable> = tables

    override _.Invoke(identifier: string) : string = quote identifier

/// Where a dialect's tables sit (DECISIONS.md D25): stated by the host over any dialect value, and read
/// by the provider wherever a statement names a table.
[<RequireQualifiedAccess>]
module SchemaTables =

    /// The tables a host stated for `d`, in physical-identifier order: none for a dialect no host stated
    /// any for.
    let stated (d: Dialect) : SchemaTable list =
        match box d.QuoteIdentifier with
        | :? SchemaQuoting as s -> s.Tables |> Map.toList |> List.map snd
        | _ -> []

    /// `d`, with each of `tables` named in a statement as its schema and its name, each quoted by `d` as
    /// one identifier and so escaped as `d` escapes it. Every other identifier, and every position but a
    /// table's, is quoted as `d` quotes it. Stating no table answers `d` itself, so its text does not
    /// move. Refused, with the reason, when a part is empty or a physical identifier is stated twice
    /// (here, or already on `d`).
    let state (tables: SchemaTable list) (d: Dialect) : Result<Dialect, string> =
        let quote, already =
            match box d.QuoteIdentifier with
            | :? SchemaQuoting as s -> s.Quote, s.Tables
            | _ -> d.QuoteIdentifier, Map.empty

        let add (acc: Result<Map<string, SchemaTable>, string>) (t: SchemaTable) =
            acc
            |> Result.bind (fun m ->
                if [ t.Physical; t.Schema; t.Name ] |> List.exists System.String.IsNullOrEmpty then
                    Error(
                        sprintf "the table '%s' is stated with an empty physical identifier, schema or name" t.Physical
                    )
                elif Map.containsKey t.Physical m then
                    Error(sprintf "the table '%s' is stated twice" t.Physical)
                else
                    Ok(Map.add t.Physical t m))

        if List.isEmpty tables then
            Ok d
        else
            tables
            |> List.fold add (Ok already)
            |> Result.map (fun m ->
                // F# does not read a subclass of `FSharpFunc` as its function type statically; the value
                // IS one at run time, so the unbox cannot fail.
                { d with
                    QuoteIdentifier = unbox<string -> string> (box (SchemaQuoting(quote, m))) })

    /// A table as a statement names it through `d`: its schema and its name, each quoted as one
    /// identifier and joined by a dot, for a table the host stated; `d.QuoteIdentifier physical` for any
    /// other.
    let quoteTable (d: Dialect) (physical: string) : string =
        match box d.QuoteIdentifier with
        | :? SchemaQuoting as s ->
            match Map.tryFind physical s.Tables with
            | Some t -> s.Quote t.Schema + "." + s.Quote t.Name
            | None -> s.Quote physical
        | _ -> d.QuoteIdentifier physical

/// A dialect's type map carrying value-aware parameter typing (DECISIONS.md D28). It IS the dialect's
/// `MapType`: called on a `ColumnType`, it answers the dialect's column type as before; read through
/// `ParameterTypes.forValue`, it answers the engine type for a bound parameter value without adding a
/// member to the `Dialect` record.
[<Sealed>]
type ValueTypeMap internal (mapType: ColumnType -> string, mapParameter: ColumnType -> Cell -> string) =
    inherit FSharpFunc<ColumnType, string>()

    /// The dialect's own column type map.
    member _.MapType: ColumnType -> string = mapType

    /// The dialect's parameter type map for a column type and bound cell.
    member _.MapParameter: ColumnType -> Cell -> string = mapParameter

    override _.Invoke(ty: ColumnType) : string = mapType ty

/// Value-aware parameter typing over any dialect value (DECISIONS.md D28).
[<RequireQualifiedAccess>]
module ParameterTypes =

    /// `d`, with bound parameter types decided by `mapParameter` when `forValue` reads them. Calling
    /// `d.MapType ty` directly keeps the dialect's column type map unchanged.
    let withValue (mapParameter: ColumnType -> Cell -> string) (d: Dialect) : Dialect =
        let baseMap =
            match box d.MapType with
            | :? ValueTypeMap as v -> v.MapType
            | _ -> d.MapType

        { d with
            MapType = unbox<ColumnType -> string> (box (ValueTypeMap(baseMap, mapParameter))) }

    /// The engine type name for a parameter of column type `ty` bound to `value`.
    let forValue (d: Dialect) (ty: ColumnType) (value: Cell) : string =
        match box d.MapType with
        | :? ValueTypeMap as v -> v.MapParameter ty value
        | _ -> d.MapType ty

/// A dialect's refusals, carrying that its engine is handed a grouped operand's scan unnarrowed (DECISIONS.md
/// D49). It IS the dialect's `Refuses`: called, it answers as the dialect's own refusals do. The provider reads
/// it only where it would narrow the scan of a grouped operand by the keys of the relation the operand joins
/// (`Narrowing.narrows`), so it adds no member to the `Dialect` record. Built by `Narrowing.withheld`.
[<Sealed>]
type UnnarrowedRefusals internal (refuses: Construct -> string option) =
    inherit FSharpFunc<Construct, string option>()

    /// The dialect's own refusals.
    member _.Refuses: Construct -> string option = refuses

    override _.Invoke(c: Construct) : string option = refuses c

/// Whether a grouped operand's scan is narrowed through a dialect (DECISIONS.md D28, D49). The provider
/// narrows the scan of an operand grouped on its join keys to the rows whose keys the joined relation holds,
/// written as an `EXISTS` against that relation's named step; a dialect whose engine re-reads that step for
/// each row it tests, under a plan compiled for fewer rows, withholds it, and the operand's scan reads its
/// table as written. The rows a statement answers are the same either way.
[<RequireQualifiedAccess>]
module Narrowing =

    /// Whether the provider narrows a grouped operand's scan through `d`: true unless `withheld` built it.
    let narrows (d: Dialect) : bool =
        match box d.Refuses with
        | :? UnnarrowedRefusals -> false
        | _ -> true

    /// `d`, its grouped operands' scans never narrowed. Its refusals and every other member are unchanged.
    let withheld (d: Dialect) : Dialect =
        if narrows d then
            // F# does not read a subclass of `FSharpFunc` as its function type statically; the value IS one
            // at run time, so the unbox cannot fail.
            { d with
                Refuses = unbox<Construct -> string option> (box (UnnarrowedRefusals d.Refuses)) }
        else
            d

/// What a dialect reads off a window construct (DECISIONS.md D39): its operands, as the provider passes
/// them to `RenderFunction`, and the frame the reference computes the function over.
[<RequireQualifiedAccess>]
module WindowOperands =

    /// The rendered operands of `Construct.Window(_, reads, partition, order)` split: the column it
    /// reads, if any, then the partition keys, then the order keys, each with its direction.
    let split
        (reads: ColumnType option)
        (partition: ColumnType list)
        (order: (ColumnType * SortDir) list)
        (args: string list)
        : string option * string list * (string * SortDir) list =
        let value, rest =
            match reads, args with
            | Some _, v :: rest -> Some v, rest
            | _ -> None, args

        let parts = List.truncate (List.length partition) rest

        let keyArgs =
            List.skip (List.length parts) rest |> List.truncate (List.length order)

        value, parts, List.zip keyArgs (order |> List.truncate (List.length keyArgs) |> List.map snd)

    /// The frame the reference computes a function over, in the standard's spelling: every row from
    /// the partition's first to the current one for a running total or extreme, the current row and the
    /// two before it for a trailing total or mean, and none for a function that reads no frame.
    let frame (fn: WindowFn) : string option =
        match fn with
        | CumulSum
        | CumulMax
        | CumulMin -> Some "ROWS BETWEEN UNBOUNDED PRECEDING AND CURRENT ROW"
        | RollingSum
        | RollingMean -> Some "ROWS BETWEEN 2 PRECEDING AND CURRENT ROW"
        | RowNumber
        | Rank
        | DenseRank
        | CompetitionRank
        | NTile _
        | Lag
        | Lead -> None

/// Rendering a statement's abstract form through a dialect: nested selects, one per relation.
[<RequireQualifiedAccess>]
module Render =

    let private joinKeyword (kind: JoinKind) : string =
        match kind with
        | Inner -> "INNER JOIN"
        | Left -> "LEFT JOIN"
        | Right -> "RIGHT JOIN"
        | Outer -> "FULL JOIN"
        // The filtering joins render as EXISTS; this arm is not reached by the renderer below.
        | Semi
        | Anti -> "INNER JOIN"

    /// Trace join equality pairs `(leftKeyAlias, rightKeyAlias)` down through a grouped operand relation
    /// `right` to its base `Scan`, returning `Some scanPairs` ONLY when:
    ///   1. `kind` discards unmatched right-hand rows (`Inner`, `Left`, `Semi`, `Anti` — never `Right`/`Outer`),
    ///   2. `on` is non-empty,
    ///   3. `right` ends in a keyed `Aggregate` (under zero or more `Where`/`Select` steps) whose `GROUP BY`
    ///      keys are non-empty and covered by (equal to) `on`'s right-side equality keys, so restricting which
    ///      groups are computed cannot alter any matching group's contributor count or `MinGroupSize` floor
    ///      (DECISIONS.md D28),
    ///   4. every tracked join key flows unchanged from the base `Scan` through any inner `Where`, `Select`,
    ///      pass-through `Derive`, or key-preserving `Aggregate` (with no nested `Join` or `Ordered`).
    let private trySemiJoinScanPairs
        (kind: JoinKind)
        (on: (string * string) list)
        (right: Relation)
        : (string * string) list option =
        match kind with
        | Right
        | Outer -> None
        | Inner
        | Left
        | Semi
        | Anti ->
            if List.isEmpty on then
                None
            else
                let rec walk (seenOuterAgg: bool) (pairs: (string * string) list) (r: Relation) =
                    match r with
                    | Relation.Scan(_, columns) ->
                        if not seenOuterAgg then
                            None
                        else
                            let scanAliases = columns |> List.map (fun (_, o) -> o.Alias) |> Set.ofList

                            if pairs |> List.forall (fun (_, ra) -> Set.contains ra scanAliases) then
                                Some pairs
                            else
                                None
                    | Relation.Where(input, _) -> walk seenOuterAgg pairs input
                    | Relation.Select(input, columns) ->
                        let mapOut = columns |> List.map (fun (src, o) -> o.Alias, src) |> Map.ofList

                        let mapped =
                            pairs
                            |> List.map (fun (la, ra) -> Map.tryFind ra mapOut |> Option.map (fun src -> la, src))

                        if mapped |> List.forall Option.isSome then
                            walk seenOuterAgg (mapped |> List.map Option.get) input
                        else
                            None
                    | Relation.Derive(input, columns) ->
                        if not seenOuterAgg then
                            None
                        else
                            let passThrough =
                                columns
                                |> List.choose (fun (s, o) ->
                                    match s with
                                    | Scalar.Column src -> Some(o.Alias, src)
                                    | _ -> None)
                                |> Map.ofList

                            let mapped =
                                pairs
                                |> List.map (fun (la, ra) ->
                                    Map.tryFind ra passThrough |> Option.map (fun src -> la, src))

                            if mapped |> List.forall Option.isSome then
                                walk true (mapped |> List.map Option.get) input
                            else
                                None
                    | Relation.Aggregate(input, keys, _, _) ->
                        if List.isEmpty keys then
                            None
                        else
                            let keyOutSet = keys |> List.map (fun (_, o) -> o.Alias) |> Set.ofList
                            let keyMap = keys |> List.map (fun (src, o) -> o.Alias, src) |> Map.ofList
                            let rightSet = pairs |> List.map snd |> Set.ofList

                            let covered =
                                if not seenOuterAgg then
                                    keyOutSet = rightSet
                                else
                                    Set.isSubset rightSet keyOutSet

                            if not covered then
                                None
                            else
                                let mapped = pairs |> List.map (fun (la, ra) -> la, Map.find ra keyMap)
                                walk true mapped input
                    // A window reads every row of its partition, so a semi-join pushed beneath it would
                    // change what it computes (DECISIONS.md D39).
                    | Relation.Join _
                    | Relation.Ordered _
                    | Relation.Window _ -> None

                walk false on right

    let rec private hasPushableGroupedJoin (r: Relation) : bool =
        match r with
        | Relation.Scan _ -> false
        | Relation.Where(input, _)
        | Relation.Select(input, _)
        | Relation.Derive(input, _)
        | Relation.Aggregate(input, _, _, _)
        | Relation.Ordered(input, _, _, _)
        | Relation.Window(input, _, _, _, _, _) -> hasPushableGroupedJoin input
        | Relation.Join(left, right, kind, on, _) ->
            Option.isSome (trySemiJoinScanPairs kind on right)
            || hasPushableGroupedJoin left
            || hasPushableGroupedJoin right

    /// The text of one relation, delegating sub-relation placement to `from` (inline derived table or
    /// top-level CTE reference). `marker` spells the parameter at an ordinal, read as its type.
    let private renderWith
        (d: Dialect)
        (marker: int -> string)
        (useCte: bool)
        (next: unit -> string)
        (root: Relation)
        : string =
        let q = d.QuoteIdentifier
        let ctes = ResizeArray<string * string>()
        // Maps a CTE alias produced by a grouped-operand join (or a pass-through Select over one) back to
        // its outer left CTE alias and column mapping so chained grouped operands all semi-join directly
        // against the filtered outer source rather than nesting CTEs O(2^K) (DECISIONS.md D28).
        let cteSources =
            System.Collections.Generic.Dictionary<string, string * Map<string, string>>()

        let rec resolveSemiSource (cteAlias: string) (pairs: (string * string) list) =
            match cteSources.TryGetValue cteAlias with
            | true, (parentAlias, colMap) ->
                let lifted =
                    pairs
                    |> List.map (fun (la, ra) -> Map.tryFind la colMap |> Option.map (fun parentCol -> parentCol, ra))

                if lifted |> List.forall Option.isSome then
                    resolveSemiSource parentAlias (lifted |> List.map Option.get)
                else
                    cteAlias, pairs
            | false, _ -> cteAlias, pairs

        // A scalar is rendered in one of two positions: as a CONDITION (a `WHERE`, a `CASE` branch's
        // test, a logical operator's operand) or as a VALUE (everywhere else). A form that yields a
        // condition read as a value, or the reverse, passes through the dialect's conversion, which is
        // identity for an engine with a boolean type.
        let isCondition (s: Scalar) : bool =
            match s with
            | Scalar.Operator((Eq | Ne | Lt | Le | Gt | Ge | And | Or | Contains | StartsWith | EndsWith), _, _)
            | Scalar.Not _
            | Scalar.IsNull _
            | Scalar.InList _ -> true
            | Scalar.Operator((Add | Sub | Mul | Div | Mod), _, _)
            | Scalar.Column _
            | Scalar.Parameter _
            | Scalar.Function _
            | Scalar.Coalesce _
            | Scalar.Case _
            | Scalar.Cast _
            | Scalar.Rounding _ -> false

        let rec value (s: Scalar) : string =
            if isCondition s then
                d.ConditionAsValue(conditionForm s)
            else
                valueForm s

        and condition (s: Scalar) : string =
            if isCondition s then
                conditionForm s
            else
                d.ValueAsCondition(valueForm s)

        /// A condition-yielding form, rendered as a condition.
        and conditionForm (s: Scalar) : string =
            match s with
            | Scalar.Operator((And | Or) as op, a, b) ->
                d.RenderFunction (Construct.Operator op) [ condition a; condition b ]
            | Scalar.Not x -> "(NOT " + condition x + ")"
            | Scalar.IsNull x -> "(" + value x + " IS NULL)"
            | Scalar.InList(x, items) ->
                "(" + value x + " IN (" + (items |> List.map value |> String.concat ", ") + "))"
            | Scalar.Operator _
            | Scalar.Column _
            | Scalar.Parameter _
            | Scalar.Function _
            | Scalar.Coalesce _
            | Scalar.Case _
            | Scalar.Cast _
            | Scalar.Rounding _ -> valueForm s

        /// A value-yielding form (and a comparison, whose operands are values), rendered as written.
        and valueForm (s: Scalar) : string =
            match s with
            | Scalar.Column a -> q a
            | Scalar.Parameter i -> marker i
            | Scalar.Function(f, args) -> d.RenderFunction (Construct.Function f) (args |> List.map value)
            | Scalar.Operator(op, a, b) -> d.RenderFunction (Construct.Operator op) [ value a; value b ]
            | Scalar.Coalesce xs -> "COALESCE(" + (xs |> List.map value |> String.concat ", ") + ")"
            | Scalar.Case(cases, otherwise) ->
                "(CASE"
                + (cases
                   |> List.map (fun (w, t) -> " WHEN " + condition w + " THEN " + value t)
                   |> String.concat "")
                + " ELSE "
                + value otherwise
                + " END)"
            | Scalar.Cast(ty, x) -> d.RenderFunction (Construct.Cast ty) [ value x ]
            | Scalar.Rounding(c, xs) -> d.RenderFunction c (xs |> List.map value)
            | Scalar.Not _
            | Scalar.IsNull _
            | Scalar.InList _ -> conditionForm s

        let columnsOf (input: Relation) =
            Relation.outputs input |> List.map (fun o -> q o.Alias) |> String.concat ", "

        let rec from (semiScope: (string * (string * string) list) option) (input: Relation) : string * string =
            if useCte then
                let body, sourceInfo = bodyOf semiScope input
                let alias = next ()
                ctes.Add(alias, body)

                match sourceInfo with
                | Some info -> cteSources[alias] <- info
                | None -> ()

                q alias, alias
            else
                let alias = next ()
                let body, _ = bodyOf semiScope input
                "(" + body + ") AS " + q alias, alias

        and bodyOf
            (semiScope: (string * (string * string) list) option)
            (r: Relation)
            : string * (string * Map<string, string>) option =
            match r with
            | Relation.Scan(table, columns) ->
                let scanSql =
                    "SELECT "
                    + (columns
                       |> List.map (fun (p, o) -> d.ReadValue o.Type (q p) + " AS " + q o.Alias)
                       |> String.concat ", ")
                    + " FROM "
                    + SchemaTables.quoteTable d table

                match semiScope with
                | None -> scanSql, None
                | Some(leftCteAlias, scanPairs) ->
                    let scanAlias = next ()
                    ctes.Add(scanAlias, scanSql)

                    let cond =
                        scanPairs
                        |> List.map (fun (la, sa) -> q leftCteAlias + "." + q la + " = " + q scanAlias + "." + q sa)
                        |> String.concat " AND "

                    "SELECT "
                    + (columns |> List.map (fun (_, o) -> q o.Alias) |> String.concat ", ")
                    + " FROM "
                    + q scanAlias
                    + " WHERE EXISTS (SELECT 1 FROM "
                    + q leftCteAlias
                    + " WHERE "
                    + cond
                    + ")",
                    None
            | Relation.Where(input, predicate) ->
                let src, _ = from semiScope input
                "SELECT " + columnsOf input + " FROM " + src + " WHERE " + condition predicate, None
            | Relation.Select(input, columns) ->
                let src, inAlias = from semiScope input

                let sourceInfo =
                    if useCte && cteSources.ContainsKey inAlias then
                        let colMap = columns |> List.map (fun (a, o) -> o.Alias, a) |> Map.ofList
                        Some(inAlias, colMap)
                    else
                        None

                "SELECT "
                + (columns
                   |> List.map (fun (a, o) -> q a + " AS " + q o.Alias)
                   |> String.concat ", ")
                + " FROM "
                + src,
                sourceInfo
            | Relation.Derive(input, columns) ->
                let src, _ = from semiScope input

                "SELECT "
                + (columns
                   |> List.map (fun (s, o) -> value s + " AS " + q o.Alias)
                   |> String.concat ", ")
                + " FROM "
                + src,
                None
            | Relation.Join(left, right, kind, on, columns) ->
                let lsrc, la = from None left

                let pushed =
                    if useCte && Narrowing.narrows d then
                        trySemiJoinScanPairs kind on right
                    else
                        None

                let rightScope =
                    pushed |> Option.map (fun scanPairs -> resolveSemiSource la scanPairs)

                let rsrc, ra = from rightScope right

                let cond =
                    on
                    |> List.map (fun (l, r) -> q la + "." + q l + " = " + q ra + "." + q r)
                    |> String.concat " AND "

                let picked =
                    columns
                    |> List.map (fun (p, o) ->
                        match p with
                        | Pick.Left a -> q la + "." + q a + " AS " + q o.Alias
                        | Pick.Right a -> q ra + "." + q a + " AS " + q o.Alias)
                    |> String.concat ", "

                let sourceInfo =
                    match pushed with
                    | Some _ ->
                        let leftColMap =
                            columns
                            |> List.choose (fun (p, o) ->
                                match p with
                                | Pick.Left a -> Some(o.Alias, a)
                                | Pick.Right _ -> None)
                            |> Map.ofList

                        Some(la, leftColMap)
                    | None -> None

                let sql =
                    match kind with
                    | Semi
                    | Anti ->
                        "SELECT "
                        + picked
                        + " FROM "
                        + lsrc
                        + " WHERE "
                        + (if kind = Anti then "NOT " else "")
                        + "EXISTS (SELECT 1 FROM "
                        + rsrc
                        + " WHERE "
                        + cond
                        + ")"
                    | Inner
                    | Left
                    | Right
                    | Outer ->
                        "SELECT "
                        + picked
                        + " FROM "
                        + lsrc
                        + " "
                        + joinKeyword kind
                        + " "
                        + rsrc
                        + " ON "
                        + cond

                sql, sourceInfo
            | Relation.Aggregate(input, keys, aggregates, nonEmpty) ->
                let src, _ = from semiScope input

                let typeOf (a: string) =
                    (Relation.outputs input |> List.find (fun o -> o.Alias = a)).Type

                let selected =
                    (keys |> List.map (fun (a, o) -> q a + " AS " + q o.Alias))
                    @ (aggregates
                       |> List.map (fun (fn, a, o) -> d.RenderAggregate fn (typeOf a) (q a) + " AS " + q o.Alias))

                "SELECT "
                + String.concat ", " selected
                + " FROM "
                + src
                + (if List.isEmpty keys then
                       ""
                   else
                       " GROUP BY " + (keys |> List.map (fun (a, _) -> q a) |> String.concat ", "))
                + (if nonEmpty then " HAVING COUNT(*) > 0" else ""),
                None
            | Relation.Ordered(input, keys, limit, offset) ->
                let src, _ = from semiScope input

                "SELECT "
                + columnsOf input
                + " FROM "
                + src
                + " "
                + d.RenderPaging (keys |> List.map (fun (a, dir) -> q a, dir)) (marker limit) (marker offset),
                None
            // The window's column is the dialect's spelling of the function over its operands: the
            // column it reads, then the partition keys, then the order keys (DECISIONS.md D39).
            | Relation.Window(input, fn, reads, partition, order, o) ->
                // No semi-join is pushed beneath a window: it would change the rows the window reads.
                let src, _ = from None input

                let typeOf (a: string) =
                    (Relation.outputs input |> List.find (fun x -> x.Alias = a)).Type

                let call =
                    Construct.Window(
                        fn,
                        reads |> Option.map typeOf,
                        partition |> List.map typeOf,
                        order |> List.map (fun (a, dir) -> typeOf a, dir)
                    )

                let operands = Option.toList reads @ partition @ (order |> List.map fst)

                "SELECT "
                + columnsOf input
                + ", "
                + d.RenderFunction call (operands |> List.map q)
                + " AS "
                + q o.Alias
                + " FROM "
                + src,
                None

        let finalSelect, _ = bodyOf None root

        if ctes.Count = 0 then
            finalSelect
        else
            "WITH "
            + (ctes
               |> Seq.map (fun (a, sql) -> q a + " AS (" + sql + ")")
               |> String.concat ", ")
            + " "
            + finalSelect

    let rec private relationDepth (r: Relation) : int =
        match r with
        | Relation.Scan _ -> 1
        | Relation.Where(input, _)
        | Relation.Select(input, _)
        | Relation.Derive(input, _)
        | Relation.Aggregate(input, _, _, _)
        | Relation.Ordered(input, _, _, _)
        | Relation.Window(input, _, _, _, _, _) -> 1 + relationDepth input
        | Relation.Join(left, right, _, _, _) -> 1 + max (relationDepth left) (relationDepth right)

    /// The statement text of a form, through a dialect, its parameters typed by `parameterTypes` in
    /// ordinal order: each marker is read as its parameter's type (`ReadValue`). Pure: the same form,
    /// types and dialect render the same text.
    let text (d: Dialect) (parameterTypes: ColumnType list) (form: Relation) : string =
        let n = ref 0

        let next () =
            n.Value <- n.Value + 1
            "t" + string n.Value

        let types = Array.ofList parameterTypes

        let marker (i: int) =
            let m = d.ParameterMarker i

            if i >= 0 && i < types.Length then
                d.ReadValue types[i] m
            else
                m

        renderWith d marker (relationDepth form > 8 || hasPushableGroupedJoin form) next form

    /// The text of the one write (DECISIONS.md D34) through a dialect: `INSERT INTO` the table, as
    /// `SchemaTables.quoteTable` names it, its columns each quoted as one identifier, then one
    /// parenthesised row of parameter markers per row. A marker is written as it is: a value stored is
    /// not compared, so no `ReadValue` wraps it. Pure: the same form and dialect render the same text.
    let append (d: Dialect) (form: AppendForm) : string =
        "INSERT INTO "
        + SchemaTables.quoteTable d form.Table
        + " ("
        + (form.Columns |> List.map d.QuoteIdentifier |> String.concat ", ")
        + ") VALUES "
        + (form.Rows
           |> List.map (fun row -> "(" + (row |> List.map d.ParameterMarker |> String.concat ", ") + ")")
           |> String.concat ", ")
