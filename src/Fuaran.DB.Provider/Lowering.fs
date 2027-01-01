namespace Fuaran.DB.Provider

open Fuaran.Core
open Fuaran.Compute
open Fuaran.DB

// ============================================================================
//  The lowering (Phase 1900) — one planned step at a time onto the statement's
//  abstract form, or the refusal that places the fold boundary there.
//
//  Every match over the transform algebra here is exhaustive with no catch-all,
//  so a verb, an expression form, a function or an aggregate the algebra gains
//  stops this build until it is decided whether it lowers (DECISIONS.md D4).
// ============================================================================

/// One column of the relation built so far.
type internal Col =
    {
        Output: Output
        /// The model column it came from, as `(table id, column id)`, followed through renames and
        /// grouping keys; `None` for an aggregate.
        Origin: (string * string) option
        /// The planned step of the grouping whose int sum this column holds, totalled in 64 bits and
        /// refused past 32 bits only where it is read (DECISIONS.md D47), followed through renames, keys,
        /// joins and windows; `None` for any other column.
        Pending: int option
    }

/// The statement so far.
type internal Built =
    {
        Relation: Relation
        Columns: Col list
        /// The parameters bound so far, `(value, type)`, in ordinal order.
        Params: (Cell * ColumnType) list
        /// The next alias number to mint.
        Next: int
    }

[<RequireQualifiedAccess>]
module internal Lowering =

    /// Expression nesting depth ceiling for SQL lowering (DECISIONS.md D27): admission's, `ExprBounds.maxDepth`.
    let maxExprDepth = ExprBounds.maxDepth

    /// Expression AST node ceiling (DECISIONS.md D27): admission's, `ExprBounds.maxNodes`.
    let maxExprNodes = ExprBounds.maxNodes

    /// Maximum rendered SQL statement size in UTF-8 bytes before placing the fold boundary.
    let maxSqlBytes = 65_536

    let private mint (n: int) = "c" + string n

    let schemaOf (cols: Col list) : Schema = cols |> List.map _.Output.Field

    let private members (cols: Col list) = cols |> List.map _.Output.Name

    let private tryCol (name: string) (cols: Col list) =
        cols |> List.tryFind (fun c -> c.Output.Name = name)

    /// The first name a list carries twice.
    let private repeated (names: string list) : string option =
        names |> List.countBy id |> List.tryFind (fun (_, n) -> n > 1) |> Option.map fst

    /// `f` over the list LEFT TO RIGHT, stopping at the first error: the order parameters are bound in
    /// is the order the text renders their markers in.
    let private traverse (f: 'a -> Result<'b, 'e>) (xs: 'a list) : Result<'b list, 'e> =
        let rec go acc =
            function
            | [] -> Ok(List.rev acc)
            | x :: rest ->
                match f x with
                | Ok y -> go (y :: acc) rest
                | Error e -> Error e

        go [] xs

    let private firstError (checks: (unit -> Refusal option) list) : Refusal option =
        checks |> List.tryPick (fun c -> c ())

    /// The scan of one model table: every column, physical identifier read as a minted alias.
    let scan (table: ModelNode) (spec: TableSpec) (next: int) : Relation * Col list * int =
        let columns =
            Model.columns table
            |> List.mapi (fun i (node, c) ->
                c.Physical,
                { Output =
                    { Alias = mint (next + i)
                      Field = c.Field }
                  Origin = Some(table.Id, node.Id)
                  Pending = None })

        Relation.Scan(spec.Physical, columns |> List.map (fun (p, c) -> p, c.Output)),
        columns |> List.map snd,
        next + List.length columns

    // ---- expressions ----

    /// The bounded walk admission runs (`ExprBounds.check`, DECISIONS.md D35), as the lowering's refusal
    /// detail: the first ceiling crossed, found in at most `maxExprNodes` visits.
    let private checkExprBounds (e: ColExpr) : Result<unit, string> =
        ExprBounds.check e
        |> Result.mapError (fun bound ->
            match bound with
            | ExprBound.Depth ceiling ->
                sprintf "expression nesting depth %d exceeds the SQL lowering ceiling (%d)" (ceiling + 1) ceiling
            | ExprBound.Nodes ceiling -> sprintf "expression node count exceeds the SQL lowering ceiling (%d)" ceiling)

    /// Every node of an expression, in preorder.
    let rec private nodes (e: ColExpr) : ColExpr list =
        e :: (ExprBounds.children e |> List.collect nodes)

    /// How a cast lowers (DECISIONS.md D15.2).
    [<RequireQualifiedAccess>]
    type private CastForm =
        /// The operand already has the target type, or is a null the target types: it lowers as the
        /// operand, read at the target type.
        | Retyped
        /// A conversion every dialect is asked about: an int to a float or to a bool, a bool to an int.
        | Converted

    /// How a cast of `x` to `ty` lowers over the schema, or `None` when it is outside the declared
    /// subset. Only the pairs whose meaning no engine reinterprets lower: a string's formatting, a
    /// decimal's scale, a float's truncation and a parsed text are each an engine's own.
    let private castForm (schema: Schema) (ty: ColumnType) (x: ColExpr) : CastForm option =
        match x with
        | Lit Null -> Some CastForm.Retyped
        | _ ->
            match DataFrame.typeOf schema x, ty with
            | Some from, _ when from = ty -> Some CastForm.Retyped
            | Some IntType, (FloatType | BoolType)
            | Some BoolType, IntType
            // An int widened to a 64-bit integer (DECISIONS.md D46): exact in the reference and in every
            // engine, and the route to a join of an int key against a 64-bit one.
            | Some IntType, Int64Type
            // An instant's UTC calendar day (DECISIONS.md D42): the reference's cast reads no zone, and
            // every dialect holds an instant without one.
            | Some(TimestampType _), DateType -> Some CastForm.Converted
            | _ -> None

    /// The units a date truncation lowers with (DECISIONS.md D42): the reference's own five, written
    /// as a literal, so the statement binds a unit the engine reads byte for byte as the reference does.
    let private truncUnits = set [ "year"; "quarter"; "month"; "week"; "day" ]

    /// Whether a truncation's unit is a literal the reference names. Any other unit, and a unit read
    /// from a column or a parameter, is outside the declared subset.
    let private truncUnitWritten (args: ColExpr list) : bool =
        match args with
        | [ Lit(Str unit); _ ] -> truncUnits.Contains unit
        | _ -> false

    /// An exact rounding's policy and operands, the dividend first: `Quotient`'s two, `Rounded`'s one.
    let private roundingParts (e: ColExpr) : (Rounding * ColExpr list) option =
        match e with
        | Quotient(a, b, r) -> Some(r, [ a; b ])
        | Rounded(a, r) -> Some(r, [ a ])
        | _ -> None

    /// The places of a decimal value written as text: the digits after its point.
    let private placesOf (text: string) : int =
        match text.IndexOf '.' with
        | -1 -> 0
        | dot -> text.Length - dot - 1

    /// An exact rounding's construct (DECISIONS.md D41) over the schema: `Ok` when it is inside the
    /// declared subset, its scale a literal the reference admits and every operand an int or a decimal
    /// by the schema; `Error` with the construct it reaches when it is outside. `None` for a node that is
    /// no rounding, or one whose scale is a parameter, which the unbound-parameter check names.
    let private rounding (schema: Schema) (e: ColExpr) : Result<Construct, Construct> option =
        match roundingParts e with
        | Some(r, operands) ->
            match r.Scale with
            | Slot.Lit scale ->
                let types = operands |> List.choose (DataFrame.typeOf schema)

                let places =
                    operands
                    |> List.collect nodes
                    |> List.choose (fun n ->
                        match n with
                        | Lit(Decimal text) -> Some(placesOf text)
                        | _ -> None)
                    |> List.fold max 0

                let c = Construct.Rounding(r.Mode, scale, types, places)

                let exact =
                    List.length types = List.length operands
                    && types |> List.forall (fun t -> t = IntType || t = DecimalType)

                if exact && scale >= 0 && scale <= ExactRounding.maxScale then
                    Some(Ok c)
                else
                    Some(Error c)
            | Slot.Param _ -> None
        | None -> None

    /// The construct outside the provider's declared subset an expression node is, if any
    /// (DECISIONS.md D4.4, D15).
    let private excluded (schema: Schema) (e: ColExpr) : Construct option =
        match e with
        | Cast(ty, x) ->
            match castForm schema ty x with
            | Some _ -> None
            | None -> Some(Construct.Cast ty)
        // A conversion is a cast to float times its factor (Compute D29), so it is a cast here:
        // outside the declared subset, and evaluated locally.
        | Convert _ -> Some(Construct.Cast FloatType)
        | ApplyFn(Lower, _) -> Some(Construct.Function Lower)
        | ApplyFn(Upper, _) -> Some(Construct.Function Upper)
        | ApplyFn(Length, _) -> Some(Construct.Function Length)
        | ApplyFn(DateTrunc, args) when not (truncUnitWritten args) -> Some(Construct.Function DateTrunc)
        // A rounding is inside the subset where its scale and its operands' types admit it (D41).
        | Quotient _
        | Rounded _ ->
            match rounding schema e with
            | Some(Error c) -> Some c
            | Some(Ok _)
            | None -> None
        | InList(_, []) -> Some Construct.EmptyList
        // A curve is outside the subset however its knots are given; one whose knots are a parameter
        // the binding left unformed (`InterpolateBound`) is the reference's to refuse.
        | Interpolate _
        | InterpolateParam _
        | InterpolateBound _ -> Some Construct.Interpolation
        // The planner expands every call before lowering (Compute D48); one left unexpanded is a
        // pipeline whose definitions the reference refuses, and the totality verdict keeps it local.
        | Call _
        | Arg _
        | ApplyFn _
        | Col _
        | Lit _
        | Param _
        | Now _
        | Binary _
        | Not _
        | IsNull _
        | InParam _
        | Coalesce _
        | Case _
        | InList _ -> None

    /// The types a 64-bit integer compares with exactly in the reference (DECISIONS.md D46): itself, an
    /// int and a decimal. Every engine compares the three exactly too, which the fixtures show.
    let private comparesWithInt64 (t: ColumnType) : bool =
        match t with
        | Int64Type
        | IntType
        | DecimalType -> true
        | FloatType
        | BoolType
        | StringType
        | DateType
        | TimestampType _ -> false

    /// What not measured means for a node over a 64-bit integer.
    let private int64Unmeasured =
        "not measured: no fixture shows an engine agree with the reference over an int64 here"

    /// A node over a 64-bit integer operand the provider does not lower, whatever the dialect
    /// (DECISIONS.md D46), as its form and the reason; `None` for a node that lowers or that carries no
    /// 64-bit integer. Inside the subset are a column, a parameter, a null test, a comparison with an
    /// int, a decimal or another 64-bit integer, and the widening cast of an int (`castForm`).
    let private int64Excluded (schema: Schema) (e: ColExpr) : (string * string) option =
        let typeOf = DataFrame.typeOf schema
        let isInt64 x = typeOf x = Some Int64Type

        match e with
        | Binary(op, a, b) when isInt64 a || isInt64 b ->
            match op with
            | Add
            | Sub
            | Mul
            | Mod ->
                Some(
                    sprintf "%A" op,
                    "the reference answers int64 arithmetic exactly and refuses a result outside the int64 range in its own words, where an engine raises its own error or answers a wider number"
                )
            | Div ->
                Some(
                    "Div",
                    "the reference refuses to divide an int64, which it never reads as a float in silence: Cast(float, …) or Quotient states the reading"
                )
            | Eq
            | Ne
            | Lt
            | Le
            | Gt
            | Ge ->
                match typeOf a, typeOf b with
                | Some ta, Some tb when not (comparesWithInt64 ta && comparesWithInt64 tb) ->
                    Some(
                        sprintf "%A" op,
                        "the reference refuses to compare an int64 with a float or another type: Cast(float, …) states the reading"
                    )
                | _ -> None
            | And
            | Or
            | Contains
            | StartsWith
            | EndsWith -> None
        | ApplyFn(f, args) when args |> List.exists isInt64 -> Some(sprintf "%A" f, int64Unmeasured)
        | Coalesce xs when xs |> List.exists isInt64 -> Some("Coalesce", int64Unmeasured)
        | Case(cases, els) when (els :: List.map snd cases) |> List.exists isInt64 -> Some("Case", int64Unmeasured)
        | InList(x, items) when (x :: items) |> List.exists isInt64 -> Some("InList", int64Unmeasured)
        | Binary _
        | ApplyFn _
        | Coalesce _
        | Case _
        | InList _
        | Col _
        | Lit _
        | Param _
        | Now _
        | Not _
        | IsNull _
        | Cast _
        | Convert _
        | Quotient _
        | Rounded _
        | InParam _
        | Interpolate _
        | InterpolateParam _
        | InterpolateBound _
        | Call _
        | Arg _ -> None

    /// Static `(precision, scale)` for a decimal or integer-promoted-to-decimal operand in SQL lowering
    /// (DECISIONS.md D15.5, D27). Columns and bound decimal parameters use the conservative 38-digit,
    /// 10-scale envelope; integer operands promoted to decimal carry `(10, 0)`.
    let private decimalOperandScale (schema: Schema) (e: ColExpr) : (int * int) option =
        match DataFrame.typeOf schema e with
        | Some DecimalType -> Some(38, 10)
        | Some IntType -> Some(10, 0)
        | _ -> None

    /// The construct a dialect is asked about for an expression node, if any.
    let private asked (schema: Schema) (e: ColExpr) : Construct option =
        match e with
        | ApplyFn(f, _) -> Some(Construct.Function f)
        | Binary((Add | Sub | Mul | Div | Mod) as op, a, b) ->
            match DataFrame.typeOf schema a, DataFrame.typeOf schema b with
            | Some DecimalType, _
            | _, Some DecimalType ->
                match decimalOperandScale schema a, decimalOperandScale schema b with
                | Some ls, Some rs -> Some(Construct.DecimalOperator(op, ls, rs))
                | _ -> Some(Construct.Operator op)
            | _ -> Some(Construct.Operator op)
        | Binary(op, _, _) -> Some(Construct.Operator op)
        | Cast(ty, x) ->
            match castForm schema ty x with
            | Some CastForm.Converted -> Some(Construct.Cast ty)
            | Some CastForm.Retyped
            | None -> None
        | Col _
        | Lit _
        | Param _
        | Now _
        | Not _
        | IsNull _
        | Rounded _
        | Quotient _ ->
            match rounding schema e with
            | Some(Ok c) -> Some c
            | Some(Error _)
            | None -> None
        | Convert _
        | InParam _
        | Interpolate _
        | InterpolateParam _
        | InterpolateBound _
        | Call _
        | Arg _
        | Coalesce _
        | Case _
        | InList _ -> None

    /// Lower an expression whose checks have passed. `bind` appends a parameter and answers its
    /// ordinal, or the refusal of its type.
    let rec private lowerExpr
        (step: int)
        (cols: Col list)
        (bind: Cell -> ColumnType option -> Result<int, Refusal>)
        (expected: ColumnType option)
        (e: ColExpr)
        : Result<Scalar, Refusal> =
        let schema = schemaOf cols
        let typeOf = DataFrame.typeOf schema
        let go = lowerExpr step cols bind

        match e with
        | Col c ->
            match tryCol c cols with
            | Some col -> Ok(Scalar.Column col.Output.Alias)
            | None -> Error(Refusal.UnknownColumn(step, c, members cols))
        | Lit cell -> bind cell expected |> Result.map Scalar.Parameter
        | Binary(op, a, b) ->
            let ea, eb =
                match op with
                | And
                | Or -> Some BoolType, Some BoolType
                | Contains
                | StartsWith
                | EndsWith -> Some StringType, Some StringType
                | Add
                | Sub
                | Mul
                | Div
                | Mod
                | Eq
                | Ne
                | Lt
                | Le
                | Gt
                | Ge -> typeOf b, typeOf a

            go ea a
            |> Result.bind (fun la -> go eb b |> Result.map (fun lb -> Scalar.Operator(op, la, lb)))
        | Not x -> go (Some BoolType) x |> Result.map Scalar.Not
        | IsNull x -> go (typeOf x) x |> Result.map Scalar.IsNull
        | Coalesce xs ->
            let whole = typeOf e
            traverse (go whole) xs |> Result.map Scalar.Coalesce
        | Case(cases, els) ->
            let whole = typeOf e

            traverse
                (fun (w, t) ->
                    go (Some BoolType) w
                    |> Result.bind (fun lw -> go whole t |> Result.map (fun lt -> lw, lt)))
                cases
            |> Result.bind (fun lcases -> go whole els |> Result.map (fun lels -> Scalar.Case(lcases, lels)))
        | ApplyFn(f, xs) ->
            traverse (fun x -> go (typeOf x) x) xs
            |> Result.map (fun args -> Scalar.Function(f, args))
        | InList(x, items) ->
            let itemType = items |> List.tryPick typeOf

            go (typeOf x |> Option.orElse itemType) x
            |> Result.bind (fun lx ->
                traverse (go (typeOf x |> Option.orElse itemType)) items
                |> Result.map (fun litems -> Scalar.InList(lx, litems)))
        // The checks before lowering refuse each of these; the arms say what they would refuse, so
        // the lowering is total on its own.
        | Param n
        | InParam(_, n)
        | InterpolateParam(_, n, _, _) -> Error(Refusal.UnboundParam(step, n))
        | Cast(ty, x) ->
            match castForm schema ty x with
            | Some CastForm.Retyped -> go (Some ty) x
            | Some CastForm.Converted -> go (typeOf x) x |> Result.map (fun lx -> Scalar.Cast(ty, lx))
            | None -> Error(Refusal.ConstructExcluded(step, Construct.Cast ty))
        | Now g -> Error(Refusal.UnpinnedClock(step, g))
        | Convert _ -> Error(Refusal.ConstructExcluded(step, Construct.Cast FloatType))
        | Quotient _
        | Rounded _ ->
            match roundingParts e, rounding schema e with
            | Some(_, operands), Some(Ok c) ->
                traverse (fun x -> go (typeOf x) x) operands
                |> Result.map (fun xs -> Scalar.Rounding(c, xs))
            | _, Some(Error c) -> Error(Refusal.ConstructExcluded(step, c))
            | Some(r, _), _ ->
                Error(Refusal.UnboundParam(step, Slot.paramName r.Scale |> List.tryHead |> Option.defaultValue ""))
            | None, _ -> Error(Refusal.MayRefuse(step, "a rounding without its operands"))
        | Interpolate _
        | InterpolateBound _ -> Error(Refusal.ConstructExcluded(step, Construct.Interpolation))
        | Call(name, _) -> Error(Refusal.MayRefuse(step, "the call of '" + name + "' reached the lowering unexpanded"))
        | Arg name -> Error(Refusal.MayRefuse(step, "the parameter '" + name + "' is read outside a function body"))

    /// The parameter binder over a statement under construction.
    let private binder (d: Dialect) (step: int) (b: Built) =
        let added = ResizeArray<Cell * ColumnType>()

        let bind (cell: Cell) (expected: ColumnType option) : Result<int, Refusal> =
            match cell with
            | Float f when System.Double.IsNaN f || System.Double.IsInfinity f ->
                Error(Refusal.MayRefuse(step, "a non-finite float cannot be bound as a SQL parameter"))
            | _ ->
                match Cell.typeOf cell |> Option.orElse expected with
                | None -> Error(Refusal.Untyped(step, "a null whose type nothing around it fixes"))
                | Some ty ->
                    match d.Refuses(Construct.Parameter ty) with
                    | Some why -> Error(Refusal.DialectRefuses(step, Construct.Parameter ty, why))
                    | None ->
                        added.Add(cell, ty)
                        Ok(List.length b.Params + added.Count - 1)

        bind, (fun () -> b.Params @ List.ofSeq added)

    /// Why an expression over the relation built so far does not lower, before its type and its
    /// totality are asked about: depth/size ceiling, a column the rows do not carry, an unpinned clock,
    /// an unbound parameter, a construct outside the declared subset, or one the dialect refuses.
    let private expressionRefusal (d: Dialect) (step: int) (cols: Col list) (e: ColExpr) : Refusal option =
        match checkExprBounds e with
        | Error detail -> Some(Refusal.MayRefuse(step, detail))
        | Ok() ->
            let schema = schemaOf cols
            let all = nodes e

            firstError
                [ fun () ->
                      Reads.ofExpr e
                      |> List.tryFind (fun c -> Option.isNone (tryCol c cols))
                      |> Option.map (fun c -> Refusal.UnknownColumn(step, c, members cols))
                  fun () ->
                      all
                      |> List.tryPick (fun n ->
                          match n with
                          | Now g -> Some(Refusal.UnpinnedClock(step, g))
                          | _ -> None)
                  fun () ->
                      all
                      |> List.tryPick (fun n ->
                          match n with
                          | Param name
                          | InParam(_, name)
                          | InterpolateParam(_, name, _, _)
                          | Quotient(_, _, { Scale = Slot.Param name })
                          | Rounded(_, { Scale = Slot.Param name }) -> Some(Refusal.UnboundParam(step, name))
                          | _ -> None)
                  fun () ->
                      all
                      |> List.tryPick (excluded schema)
                      |> Option.map (fun c -> Refusal.ConstructExcluded(step, c))
                  fun () ->
                      all
                      |> List.tryPick (int64Excluded schema)
                      |> Option.map (fun (form, reason) -> Refusal.Int64NotLowered(step, form, reason))
                  fun () ->
                      all
                      |> List.tryPick (fun n ->
                          asked schema n
                          |> Option.bind (fun c ->
                              d.Refuses c |> Option.map (fun why -> Refusal.DialectRefuses(step, c, why)))) ]

    let private isAtomicExpr (e: ColExpr) : bool =
        match e with
        | Col _
        | Lit _ -> true
        | _ -> false

    let private isConditionExpr (e: ColExpr) : bool =
        match e with
        | Binary((Eq | Ne | Lt | Le | Gt | Ge | And | Or | Contains | StartsWith | EndsWith), _, _)
        | Not _
        | IsNull _
        | InList _ -> true
        | _ -> false

    /// Hoist compound sub-expressions passed to duplicating dialect constructs (`Sqrt`, `Round`,
    /// `EndsWith`, and nested `ConditionAsValue`) into fresh temporary bindings so rendered SQL stays
    /// linear `O(N)` instead of exploding `O(2^N)` (DECISIONS.md D27). Leaves simple atomic calls
    /// untouched so ordinary SQL statements do not move.
    let private hoistAmplifying
        (cols: Col list)
        (inValuePos: bool)
        (e: ColExpr)
        : (string * Field * ColExpr) list * ColExpr =
        let taken =
            System.Collections.Generic.HashSet<string>(cols |> List.map _.Output.Name)

        let mutable curSchema = schemaOf cols
        let mutable seqNo = 0
        let bindings = ResizeArray<string * Field * ColExpr>()

        let freshName () =
            let rec pick () =
                seqNo <- seqNo + 1
                let candidate = "__cse_" + string seqNo
                if taken.Add candidate then candidate else pick ()

            pick ()

        let bindIfCompound (expr: ColExpr) : ColExpr =
            if isAtomicExpr expr then
                expr
            else
                match DataFrame.typeOf curSchema expr with
                | Some ty ->
                    let name = freshName ()
                    let field = Field.create name ty
                    curSchema <- curSchema @ [ field ]
                    bindings.Add(name, field, expr)
                    Col name
                | None -> expr

        let rec go (valPos: bool) (expr: ColExpr) : ColExpr =
            match expr with
            | Col _
            | Lit _
            | Param _
            | Now _
            | Arg _ -> expr
            | ApplyFn((Sqrt | Round) as fn, [ x ]) ->
                let x' = go true x |> bindIfCompound
                ApplyFn(fn, [ x' ])
            // A dialect may read a truncation's operand once per unit (D42): a compound one is bound first.
            | ApplyFn(DateTrunc, [ unit; x ]) -> ApplyFn(DateTrunc, [ unit; go true x |> bindIfCompound ])
            | ApplyFn(fn, xs) -> ApplyFn(fn, xs |> List.map (go true))
            | Binary(EndsWith, a, b) ->
                let a' = go true a
                let b' = go true b |> bindIfCompound

                if valPos then
                    Binary(EndsWith, bindIfCompound a', b')
                else
                    Binary(EndsWith, a', b')
            | Binary((And | Or) as op, a, b) ->
                let a' = go false a
                let b' = go false b

                if valPos then
                    Binary(op, bindIfCompound a', bindIfCompound b')
                else
                    Binary(op, a', b')
            | Binary(op, a, b) ->
                let a' = go true a
                let b' = go true b

                if valPos && isConditionExpr expr then
                    Binary(op, bindIfCompound a', bindIfCompound b')
                else
                    Binary(op, a', b')
            | Not x ->
                let x' = go false x

                if valPos then Not(bindIfCompound x') else Not x'
            | IsNull x ->
                let x' = go true x

                if valPos then IsNull(bindIfCompound x') else IsNull x'
            | InList(x, items) ->
                let x' = go true x
                let items' = items |> List.map (go true)

                if valPos then
                    InList(bindIfCompound x', items' |> List.map bindIfCompound)
                else
                    InList(x', items')
            | Coalesce xs -> Coalesce(xs |> List.map (go true))
            | Case(cases, els) ->
                let cases' = cases |> List.map (fun (w, t) -> go false w, go true t)
                let els' = go true els
                Case(cases', els')
            | Cast(ty, x) -> Cast(ty, go true x)
            | Convert(x, u) -> Convert(go true x, u)
            // A lowered rounding reads each operand more than once (D41): a compound one is bound first.
            | Rounded(x, r) -> Rounded(go true x |> bindIfCompound, r)
            | Quotient(a, b, r) -> Quotient(go true a |> bindIfCompound, go true b |> bindIfCompound, r)
            | InParam(x, n) -> InParam(go true x, n)
            | Interpolate(x, ks, k, o) -> Interpolate(go true x, ks, k, o)
            | InterpolateParam(x, n, k, o) -> InterpolateParam(go true x, n, k, o)
            | InterpolateBound(x, n, v, k, o) -> InterpolateBound(go true x, n, v, k, o)
            | Call(n, xs) -> Call(n, xs |> List.map (go true))

        let rewritten = go inValuePos e
        List.ofSeq bindings, rewritten

    let rec private renumberScalar (f: int -> int) (s: Scalar) : Scalar =
        let go = renumberScalar f

        match s with
        | Scalar.Column _ -> s
        | Scalar.Parameter i -> Scalar.Parameter(f i)
        | Scalar.Function(fn, args) -> Scalar.Function(fn, List.map go args)
        | Scalar.Operator(op, a, b) -> Scalar.Operator(op, go a, go b)
        | Scalar.Not x -> Scalar.Not(go x)
        | Scalar.IsNull x -> Scalar.IsNull(go x)
        | Scalar.Coalesce xs -> Scalar.Coalesce(List.map go xs)
        | Scalar.Case(cases, otherwise) -> Scalar.Case(cases |> List.map (fun (w, t) -> go w, go t), go otherwise)
        | Scalar.InList(x, items) -> Scalar.InList(go x, List.map go items)
        | Scalar.Cast(ty, x) -> Scalar.Cast(ty, go x)
        | Scalar.Rounding(c, xs) -> Scalar.Rounding(c, List.map go xs)

    /// A relation with every parameter ordinal it references mapped through `f`.
    let rec private renumber (f: int -> int) (r: Relation) : Relation =
        match r with
        | Relation.Scan _ -> r
        | Relation.Where(input, p) -> Relation.Where(renumber f input, renumberScalar f p)
        | Relation.Select(input, columns) -> Relation.Select(renumber f input, columns)
        | Relation.Derive(input, columns) ->
            Relation.Derive(renumber f input, columns |> List.map (fun (s, o) -> renumberScalar f s, o))
        | Relation.Join(left, right, kind, on, columns) ->
            Relation.Join(renumber f left, renumber f right, kind, on, columns)
        | Relation.Aggregate(input, keys, aggregates, nonEmpty) ->
            Relation.Aggregate(renumber f input, keys, aggregates, nonEmpty)
        | Relation.Ordered(input, keys, limit, offset) -> Relation.Ordered(renumber f input, keys, f limit, f offset)
        | Relation.Window(input, fn, reads, partition, order, output) ->
            Relation.Window(renumber f input, fn, reads, partition, order, output)

    /// Append one hoisted temporary column via `Relation.Derive` onto `b`.
    let private appendHoisted
        (d: Dialect)
        (step: int)
        (b: Built)
        (_, field: Field, e: ColExpr)
        : Result<Built, Refusal> =
        let bind, parameters = binder d step { b with Params = [] }

        lowerExpr step b.Columns bind (Some field.Type) e
        |> Result.map (fun scalar ->
            let added = parameters ()

            let derived =
                { Output = { Alias = ""; Field = field }
                  Origin = None
                  Pending = None }

            let computed =
                (b.Columns |> List.map (fun c -> Scalar.Column c.Output.Alias, c))
                @ [ scalar, derived ]

            let columns =
                computed
                |> List.mapi (fun i (s, c) ->
                    s,
                    { c with
                        Output =
                            { c.Output with
                                Alias = mint (b.Next + i) } })

            { b with
                Relation =
                    Relation.Derive(
                        renumber (fun i -> i + List.length added) b.Relation,
                        columns |> List.map (fun (s, c) -> s, c.Output)
                    )
                Columns = columns |> List.map snd
                Params = added @ b.Params
                Next = b.Next + List.length columns })

    let private applyHoisted
        (d: Dialect)
        (step: int)
        (b: Built)
        (hoisted: (string * Field * ColExpr) list)
        : Result<Built, Refusal> =
        hoisted
        |> List.fold (fun acc binding -> acc |> Result.bind (fun bCur -> appendHoisted d step bCur binding)) (Ok b)

    /// A `Filter` over the relation built so far.
    let private filter (d: Dialect) (step: int) (b: Built) (p: ColExpr) : Result<Built, Refusal> =
        let schema = schemaOf b.Columns

        let check =
            firstError
                [ fun () -> expressionRefusal d step b.Columns p
                  fun () ->
                      if Plan.isTotal schema (Filter p) then
                          None
                      else
                          Some(Refusal.MayRefuse(step, "the planner's totality verdict does not admit the predicate"))
                  fun () ->
                      match DataFrame.typeOf schema p with
                      | Some BoolType -> None
                      | Some ty ->
                          Some(Refusal.Untyped(step, "the predicate is typed " + ColumnType.tag ty + ", not bool"))
                      | None -> Some(Refusal.Untyped(step, "the predicate's type is not decided by the schema")) ]

        match check with
        | Some r -> Error r
        | None ->
            let hoisted, p' = hoistAmplifying b.Columns false p

            match hoisted with
            | [] ->
                let bind, parameters = binder d step b

                lowerExpr step b.Columns bind (Some BoolType) p'
                |> Result.map (fun scalar ->
                    { b with
                        Relation = Relation.Where(b.Relation, scalar)
                        Params = parameters () })
            | _ ->
                let origCount = List.length b.Columns

                applyHoisted d step b hoisted
                |> Result.bind (fun b1 ->
                    let bind, parameters = binder d step b1

                    lowerExpr step b1.Columns bind (Some BoolType) p'
                    |> Result.map (fun scalar ->
                        let filtered =
                            { b1 with
                                Relation = Relation.Where(b1.Relation, scalar)
                                Params = parameters () }

                        // Project off the temporary hoisted columns so output schema matches `b.Columns`.
                        let kept =
                            filtered.Columns
                            |> List.truncate origCount
                            |> List.mapi (fun i c ->
                                c.Output.Alias,
                                { c with
                                    Output =
                                        { c.Output with
                                            Alias = mint (filtered.Next + i) } })

                        { filtered with
                            Relation =
                                Relation.Select(filtered.Relation, kept |> List.map (fun (a, c) -> a, c.Output))
                            Columns = kept |> List.map snd
                            Next = filtered.Next + List.length kept }))

    /// The field a `Derive` of `e` named `name` gives its column over the schema, where the schema
    /// decides its type: the compute package's own static walk, so the field is the one the reference
    /// evaluator gives the column, unit included (DECISIONS.md D15.1).
    let private derivedField (schema: Schema) (name: string) (e: ColExpr) : Field option =
        SchemaWalk.ofTransform SchemaWalk.noSources (SchemaWalk.ofSchema schema) (Derive(name, e))
        |> SchemaWalk.columns
        |> List.tryFind (fun c -> c.Name = name)
        |> Option.bind ColumnKnowledge.toField

    /// A `Derive` over the relation built so far: one select carrying every column through and
    /// computing the derived one, in place where the name is already carried, as the reference
    /// evaluator places it (DECISIONS.md D15).
    let private derive (d: Dialect) (step: int) (b: Built) (name: string, e: ColExpr) : Result<Built, Refusal> =
        let schema = schemaOf b.Columns
        let field = derivedField schema name e

        let check =
            firstError
                [ fun () -> expressionRefusal d step b.Columns e
                  fun () ->
                      match field with
                      | Some _ -> None
                      | None -> Some(Refusal.VerbNotLowered(step, "derive"))
                  fun () ->
                      if Plan.isTotal schema (Derive(name, e)) then
                          None
                      else
                          Some(
                              Refusal.MayRefuse(
                                  step,
                                  "the planner's totality verdict does not admit the derived column"
                              )
                          ) ]

        match check, field with
        | Some r, _ -> Error r
        | None, None -> Error(Refusal.VerbNotLowered(step, "derive"))
        | None, Some field ->
            let origCount = List.length b.Columns
            let hoisted, e' = hoistAmplifying b.Columns true e

            applyHoisted d step b hoisted
            |> Result.bind (fun b1 ->
                // The computed columns are rendered before the select they read from, so the derive's
                // parameters take the first ordinals and the input's move up past them.
                let bind, parameters = binder d step { b1 with Params = [] }

                lowerExpr step b1.Columns bind (Some field.Type) e'
                |> Result.map (fun scalar ->
                    let added = parameters ()
                    let baseCols = b1.Columns |> List.truncate origCount

                    let derived =
                        { Output = { Alias = ""; Field = field }
                          Origin = None
                          Pending = None }

                    let computed =
                        if baseCols |> List.exists (fun c -> c.Output.Name = name) then
                            baseCols
                            |> List.map (fun c ->
                                if c.Output.Name = name then
                                    scalar, derived
                                else
                                    Scalar.Column c.Output.Alias, c)
                        else
                            (baseCols |> List.map (fun c -> Scalar.Column c.Output.Alias, c))
                            @ [ scalar, derived ]

                    let columns =
                        computed
                        |> List.mapi (fun i (s, c) ->
                            s,
                            { c with
                                Output =
                                    { c.Output with
                                        Alias = mint (b1.Next + i) } })

                    { b1 with
                        Relation =
                            Relation.Derive(
                                renumber (fun i -> i + List.length added) b1.Relation,
                                columns |> List.map (fun (s, c) -> s, c.Output)
                            )
                        Columns = columns |> List.map snd
                        Params = added @ b1.Params
                        Next = b1.Next + List.length columns }))

    /// A `Project` over the relation built so far.
    let private project (step: int) (b: Built) (pairs: (string * string) list) : Result<Built, Refusal> =
        if List.isEmpty pairs then
            Error(Refusal.EmptyRow step)
        else
            match pairs |> List.tryFind (fun (src, _) -> Option.isNone (tryCol src b.Columns)) with
            | Some(src, _) -> Error(Refusal.UnknownColumn(step, src, members b.Columns))
            | None ->
                match repeated (pairs |> List.map snd) with
                | Some name -> Error(Refusal.RepeatedName(step, name))
                | None ->
                    let picked =
                        pairs
                        |> List.mapi (fun i (src, out) ->
                            let c = (tryCol src b.Columns).Value

                            c.Output.Alias,
                            { Output =
                                { Alias = mint (b.Next + i)
                                  Field = ColumnSpec.renameField out c.Output.Field }
                              Origin = c.Origin
                              Pending = c.Pending })

                    Ok
                        { b with
                            Relation = Relation.Select(b.Relation, picked |> List.map (fun (a, c) -> a, c.Output))
                            Columns = picked |> List.map snd
                            Next = b.Next + List.length pairs }

    /// The join kinds the declared subset lowers, asked of the dialect.
    let private joinKindAdmitted (d: Dialect) (step: int) (kind: JoinKind) : Result<unit, Refusal> =
        match kind with
        | Right
        | Outer -> Error(Refusal.JoinKindNotLowered(step, kind))
        | Inner
        | Left
        | Semi
        | Anti ->
            match d.Refuses(Construct.Join kind) with
            | Some why -> Error(Refusal.DialectRefuses(step, Construct.Join kind, why))
            | None -> Ok()

    /// Does the model declare a relation between the tables `left` and `right` (node ids) on exactly the
    /// `(left column id, right column id)` pairs `wanted`, in either orientation?
    let private declaredBetween (model: ModelNode) (left: string) (right: string) (wanted: Set<string * string>) =
        Model.joins model
        |> List.exists (fun (_, j) ->
            (j.Left = left && j.Right = right && Set.ofList j.On = wanted)
            || (j.Left = right
                && j.Right = left
                && Set.ofList (j.On |> List.map (fun (a, c) -> c, a)) = wanted))

    /// The table the left side's join keys all came from, followed through renames, or `None` when a key
    /// has no model column or the keys came from two tables.
    let private leftTableOf (b: Built) (on: (string * string) list) : (string * (string * string) list) option =
        let origins = on |> List.map (fun (l, _) -> (tryCol l b.Columns).Value.Origin)

        if List.isEmpty on || origins |> List.exists Option.isNone then
            None
        else
            let pairs = List.zip (origins |> List.map Option.get) (on |> List.map snd)

            match pairs |> List.map (fun ((t, _), _) -> t) |> List.distinct with
            | [ leftTable ] -> Some(leftTable, pairs |> List.map (fun ((_, l), r) -> l, r))
            | _ -> None

    /// The join of the relation built so far to a right relation already lowered: `rightOut` its
    /// columns, `rightParams` the parameters it binds (numbered from 0, rendered after the left's) and
    /// `next` the alias number after it. The keys must share a type; right names colliding with left
    /// ones are suffixed via `DataFrame.joinRightNames` (`_right`, `_right_2`, ...), as the reference
    /// names them.
    let private joinTo
        (step: int)
        (b: Built)
        (kind: JoinKind)
        (on: (string * string) list)
        (rightRel: Relation, rightOut: Col list, rightParams: (Cell * ColumnType) list, next: int)
        : Result<Built, Refusal> =
        let rightCol (r: string) =
            rightOut |> List.find (fun c -> c.Output.Name = r)

        match
            on
            |> List.tryFind (fun (l, r) -> (tryCol l b.Columns).Value.Output.Type <> (rightCol r).Output.Type)
        with
        | Some(l, r) -> Error(Refusal.Untyped(step, sprintf "join keys '%s' and '%s' are of two types" l r))
        | None ->
            let leftNames = members b.Columns

            let rightNames =
                DataFrame.joinRightNames leftNames (rightOut |> List.map _.Output.Name)

            let rightNamed =
                List.zip rightNames rightOut
                |> List.map (fun (named, c) ->
                    if named <> c.Output.Name then
                        { c with
                            Output =
                                { c.Output with
                                    Field = ColumnSpec.renameField named c.Output.Field } }
                    else
                        c)

            let columns =
                match kind with
                | Semi
                | Anti -> b.Columns |> List.map (fun c -> Pick.Left c.Output.Alias, c)
                | Inner
                | Left
                | Right
                | Outer ->
                    (b.Columns |> List.map (fun c -> Pick.Left c.Output.Alias, c))
                    @ (rightNamed |> List.map (fun c -> Pick.Right c.Output.Alias, c))

            match repeated (columns |> List.map (fun (_, c) -> c.Output.Name)) with
            | Some name -> Error(Refusal.RepeatedName(step, name))
            | None ->
                let keyAliases =
                    on
                    |> List.map (fun (l, r) -> (tryCol l b.Columns).Value.Output.Alias, (rightCol r).Output.Alias)

                // The right side renders after the left, so its parameters take the ordinals after them.
                let shift = List.length b.Params

                Ok
                    { b with
                        Relation =
                            Relation.Join(
                                b.Relation,
                                renumber (fun i -> i + shift) rightRel,
                                kind,
                                keyAliases,
                                columns |> List.map (fun (p, c) -> p, c.Output)
                            )
                        Columns = columns |> List.map snd
                        Params = b.Params @ rightParams
                        Next = next }

    /// A `Join` onto a modelled table along a declared relation.
    let private join
        (d: Dialect)
        (model: ModelNode)
        (step: int)
        (b: Built)
        (source: DataSource, on: (string * string) list, kind: JoinKind)
        : Result<Built, Refusal> =
        let operand =
            match source with
            | Embedded _ -> Error(Refusal.OperandNotModelled(step, "an embedded table"))
            | Ref name ->
                match Model.tryTable name model with
                | Some t -> Ok t
                | None -> Error(Refusal.OperandNotModelled(step, "'" + name + "'"))

        joinKindAdmitted d step kind
        |> Result.bind (fun () -> operand)
        |> Result.bind (fun (node, spec) ->
            let rightCols = Model.columns node

            match repeated (rightCols |> List.map (fun (_, c) -> c.Name)) with
            | Some dup -> Error(Refusal.RepeatedName(step, dup))
            | None ->
                let rightCol (name: string) =
                    rightCols |> List.tryFind (fun (_, c) -> c.Name = name)

                match on |> List.tryFind (fun (l, _) -> Option.isNone (tryCol l b.Columns)) with
                | Some(l, _) -> Error(Refusal.UnknownColumn(step, l, members b.Columns))
                | None ->
                    match on |> List.tryFind (fun (_, r) -> Option.isNone (rightCol r)) with
                    | Some(_, r) -> Error(Refusal.UnknownColumn(step, r, rightCols |> List.map (fun (_, c) -> c.Name)))
                    | None ->
                        let declared =
                            leftTableOf b on
                            |> Option.exists (fun (leftTable, pairs) ->
                                declaredBetween
                                    model
                                    leftTable
                                    node.Id
                                    (pairs |> List.map (fun (l, r) -> l, (fst (rightCol r).Value).Id) |> Set.ofList))

                        if not declared then
                            Error(Refusal.UndeclaredJoin(step, spec.Name, on))
                        else
                            let rightRel, rightOut, next = scan node spec b.Next
                            joinTo step b kind on (rightRel, rightOut, [], next))

    /// The planned steps of a grouped operand that keep at most one row per key of its last grouping:
    /// that grouping's keys as the operand's output names them, followed through the projections after
    /// it, or why the operand does not end in such a grouping (DECISIONS.md D16).
    let private groupedKeys (planned: Transform list) : Result<string list, string> =
        // Walked from the last step back: steps that keep at most one row per key may follow the
        // grouping; any other step before the grouping is reached leaves the rows unkeyed.
        let rec back (steps: Transform list) (after: Transform list) =
            match steps with
            | [] -> Error "it does not end in a grouping"
            | t :: rest ->
                match t with
                | GroupBy(keys, _) -> Ok(keys, after)
                | Filter _
                | Project _ -> back rest (t :: after)
                | Join _
                | Derive _
                | Window _
                | Pivot _
                | Unpivot _
                | Sort _
                | Distinct
                | Limit _
                | Union _
                | Intersect _
                | Except _
                | Define _
                | Fit _
                | Predict _
                | KMeans _
                | Bootstrap _
                | Lttb _
                | EnvelopeBin _ -> Error "a step after its last grouping can change how many rows a key holds"

        back (List.rev planned) []
        |> Result.bind (fun (keys, after) ->
            after
            |> List.fold
                (fun acc t ->
                    acc
                    |> Result.bind (fun (keys: string list) ->
                        match t with
                        | Project pairs ->
                            // A key the projection drops leaves the rows unkeyed by what remains.
                            let renamed =
                                keys |> List.map (fun k -> pairs |> List.tryFind (fun (src, _) -> src = k))

                            if renamed |> List.forall Option.isSome then
                                Ok(renamed |> List.map (fun p -> snd p.Value))
                            else
                                Error "a projection after its grouping drops a grouping key"
                        | _ -> Ok keys))
                (Ok keys))


    /// A `Join` onto a grouped operand (DECISIONS.md D16, D28): the operand's pipeline over its one table
    /// lowers in full as a derived table, and it ends in a grouping on exactly the keys the join reads,
    /// so it holds at most one row per key and the join cannot fan out. Each right key is followed
    /// through the operand's renames to its table's model column, so the relation is the model's, and
    /// `Render.text` pushes a target-key CTE semi-join into the operand's scan before its grouping while
    /// preserving exact `MinGroupSize` contributor counts.
    let private operandJoin
        (d: Dialect)
        (model: ModelNode)
        (lowerOperand: Built -> Transform list -> Built * int * Refusal option)
        (step: int)
        (b: Built)
        (o: Operand, planned: Transform list)
        (on: (string * string) list, kind: JoinKind)
        : Result<Built, Refusal> =
        let refuse (why: string) =
            Error(Refusal.OperandNotLowered(step, o.Name, why))

        joinKindAdmitted d step kind
        |> Result.bind (fun () ->
            match on |> List.tryFind (fun (l, _) -> Option.isNone (tryCol l b.Columns)) with
            | Some(l, _) -> Error(Refusal.UnknownColumn(step, l, members b.Columns))
            | None ->
                match Model.tryTable o.Table model with
                | None -> refuse (sprintf "its table '%s' is not a table of the model" o.Table)
                | Some(node, spec) when List.isEmpty (Model.columns node) ->
                    refuse (sprintf "its table '%s' has no columns" spec.Name)
                | Some(node, spec) ->
                    match planned |> List.tryFindIndex (fun t -> Option.isSome (Reads.operandOf t)) with
                    | Some i -> refuse (sprintf "its step %d brings in a second source" (i + 1))
                    | None ->
                        let rel, cols, next = scan node spec b.Next

                        let built, lowered, boundary =
                            lowerOperand
                                { Relation = rel
                                  Columns = cols
                                  Params = []
                                  Next = next }
                                planned

                        match boundary, built.Columns |> List.tryFind (fun c -> Option.isSome c.Pending) with
                        | Some r, _ ->
                            refuse (sprintf "its step %d does not lower (%s)" (lowered + 1) (Refusal.describe r))
                        // Its groups without a match leave the result unread (DECISIONS.md D47).
                        | None, Some sum ->
                            refuse (
                                sprintf
                                    "it carries the int sum '%s' (its step %d), refused past the int range only where read, and the join can keep a group's row from the result"
                                    sum.Output.Name
                                    sum.Pending.Value
                            )
                        | None, None ->
                            match groupedKeys planned with
                            | Error why -> refuse why
                            | Ok keys ->
                                let rights = on |> List.map snd

                                if Set.ofList keys <> Set.ofList rights then
                                    refuse (
                                        sprintf
                                            "it is grouped on %s, not on the join's keys %s, so the join could fan out"
                                            (String.concat ", " keys)
                                            (String.concat ", " rights)
                                    )
                                else
                                    match rights |> List.tryFind (fun r -> Option.isNone (tryCol r built.Columns)) with
                                    | Some r -> Error(Refusal.UnknownColumn(step, r, members built.Columns))
                                    | None ->
                                        let rightOrigin (r: string) =
                                            (tryCol r built.Columns).Value.Origin
                                            |> Option.filter (fun (t, _) -> t = node.Id)

                                        let declared =
                                            rights |> List.forall (rightOrigin >> Option.isSome)
                                            && leftTableOf b on
                                               |> Option.exists (fun (leftTable, pairs) ->
                                                   declaredBetween
                                                       model
                                                       leftTable
                                                       node.Id
                                                       (pairs
                                                        |> List.map (fun (l, r) -> l, snd (rightOrigin r).Value)
                                                        |> Set.ofList))

                                        if not declared then
                                            Error(Refusal.UndeclaredJoin(step, spec.Name, on))
                                        else
                                            joinTo
                                                step
                                                b
                                                kind
                                                on
                                                (built.Relation, built.Columns, built.Params, built.Next))

    /// Whether the reference evaluator types an aggregate over a column of this type without refusing.
    let private aggregateAdmits (fn: AggFn) (ty: ColumnType) : bool =
        match fn with
        | Sum
        | Mean
        | Median
        | StdDev
        | WeightedSum
        | WeightedMean
        | WeightedVariance
        | EffectiveN ->
            match ty with
            | IntType
            | FloatType
            | DecimalType
            | Int64Type -> true
            | BoolType
            | StringType
            | DateType
            | TimestampType _ -> false
        | Min
        | Max
        | Count
        | First
        | Last
        | CountDistinct -> true

    /// The aggregates outside the provider's declared subset (DECISIONS.md D4.4).
    let private aggregateExcluded (fn: AggFn) : bool =
        match fn with
        | Median
        | StdDev
        | First
        | Last
        | WeightedSum
        | WeightedMean
        | WeightedVariance
        | EffectiveN -> true
        | Sum
        | Mean
        | Min
        | Max
        | Count
        | CountDistinct -> false

    /// A float cannot show rows apart: two floats the reference orders as equal can be stored as two.
    let private provesDistinct (o: Output) : bool = o.Type <> FloatType

    /// A `GroupBy` over the relation built so far.
    let private groupBy
        (d: Dialect)
        (step: int)
        (b: Built)
        (keys: string list, aggs: Agg list)
        : Result<Built, Refusal> =
        let check =
            firstError
                [ fun () ->
                      if List.isEmpty keys && List.isEmpty aggs then
                          Some(Refusal.EmptyRow step)
                      else
                          None
                  fun () ->
                      (keys @ (aggs |> List.map _.Of))
                      |> List.tryFind (fun c -> Option.isNone (tryCol c b.Columns))
                      |> Option.map (fun c -> Refusal.UnknownColumn(step, c, members b.Columns))
                  fun () ->
                      aggs
                      |> List.tryFind (fun a -> aggregateExcluded a.Fn)
                      |> Option.map (fun a -> Refusal.ConstructExcluded(step, Construct.Aggregate a.Fn))
                  fun () ->
                      aggs
                      |> List.tryPick (fun a ->
                          d.Refuses(Construct.Aggregate a.Fn)
                          |> Option.map (fun why -> Refusal.DialectRefuses(step, Construct.Aggregate a.Fn, why)))
                  fun () ->
                      aggs
                      |> List.tryPick (fun a ->
                          let ty = (tryCol a.Of b.Columns).Value.Output.Type

                          if aggregateAdmits a.Fn ty then
                              None
                          else
                              Some(
                                  Refusal.MayRefuse(
                                      step,
                                      sprintf
                                          "the aggregate %A over a %s column, which the reference refuses"
                                          a.Fn
                                          (ColumnType.tag ty)
                                  )
                              ))
                  fun () ->
                      aggs
                      |> List.tryPick (fun a ->
                          match a.Fn, (tryCol a.Of b.Columns).Value.Output.Type with
                          | Sum, Int64Type ->
                              Some(
                                  Refusal.Int64NotLowered(
                                      step,
                                      "Sum",
                                      "the reference totals an int64 column in row order and refuses the sum where a running total leaves the int64 range, even where the whole total is back inside it, so its answer turns on an order a relation does not have"
                                  )
                              )
                          | Mean, Int64Type ->
                              Some(
                                  Refusal.Int64NotLowered(
                                      step,
                                      "Mean",
                                      "the reference averages each int64 at its nearest float, summed in its own order, where an engine averages them exactly or in another order"
                                  )
                              )
                          | _ -> None)
                  fun () ->
                      repeated (keys @ (aggs |> List.map _.Name))
                      |> Option.map (fun name -> Refusal.RepeatedName(step, name)) ]

        match check with
        | Some r -> Error r
        | None ->
            let keyCols = keys |> List.map (fun k -> (tryCol k b.Columns).Value)

            let aggCols =
                aggs
                |> List.mapi (fun i a ->
                    let source = (tryCol a.Of b.Columns).Value

                    a.Fn,
                    source.Output.Alias,
                    let field = Field.create a.Name (DataFrame.aggregateType a.Fn source.Output.Type)

                    { Output =
                        { Alias = mint (b.Next + i)
                          Field =
                            match DataFrame.aggregateUnit a.Fn source.Output.Field.Unit None with
                            | Some u -> Field.withUnit u field
                            | None -> field }
                      Origin = None
                      // An int sum is totalled in 64 bits by every dialect and refused past 32 where read.
                      Pending =
                        match a.Fn, source.Output.Type with
                        | Sum, IntType -> Some step
                        | _ -> None })

            Ok
                { b with
                    Relation =
                        Relation.Aggregate(
                            b.Relation,
                            keyCols |> List.map (fun c -> c.Output.Alias, c.Output),
                            aggCols |> List.map (fun (fn, a, c) -> fn, a, c.Output),
                            List.isEmpty keys
                        )
                    Columns = keyCols @ (aggCols |> List.map (fun (_, _, c) -> c))
                    Next = b.Next + List.length aggs }

    /// A `Distinct` over the relation built so far (DECISIONS.md D45): the grouping on every column, in
    /// order, with no aggregate. The reference keeps one row of every set of rows whose cells are equal by
    /// their canonical token, and a grouping on every column keeps exactly those rows, so it lowers where
    /// the engine's equality on each column is the token's: never over a float, and over another type
    /// unless the dialect refuses to compare it (`Construct.Distinct`). The first column refused is named.
    let private distinct (d: Dialect) (step: int) (b: Built) : Result<Built, Refusal> =
        let refused =
            b.Columns
            |> List.tryPick (fun c ->
                if not (provesDistinct c.Output) then
                    Some(
                        Refusal.DistinctNotLowered(
                            step,
                            c.Output.Name,
                            "a float column: the reference holds every NaN as one value and -0.0 as 0.0, and which of two equal floats an engine keeps is its own"
                        )
                    )
                else
                    d.Refuses(Construct.Distinct c.Output.Type)
                    |> Option.map (fun why -> Refusal.DistinctNotLowered(step, c.Output.Name, why)))

        match refused with
        | Some r -> Error r
        | None -> groupBy d step b (b.Columns |> List.map _.Output.Name, [])

    // ---- windows (DECISIONS.md D39) ----

    /// Does the window function read the column its spec names? The row number, the three ranks and
    /// the bucket number are computed from the order alone.
    let private windowReads (fn: WindowFn) : bool =
        match fn with
        | RowNumber
        | Rank
        | DenseRank
        | CompetitionRank
        | NTile _ -> false
        | Lag
        | Lead
        | CumulSum
        | CumulMax
        | CumulMin
        | RollingSum
        | RollingMean -> true

    /// Does the function's answer depend on how ties in its order fall? The three ranks read only the
    /// order keys' values, so a tied block shares one rank in whatever order its rows fall; every other
    /// function reads the rows in sequence.
    let tieSensitive (fn: WindowFn) : bool =
        match fn with
        | Rank
        | DenseRank
        | CompetitionRank -> false
        | RowNumber
        | NTile _
        | Lag
        | Lead
        | CumulSum
        | CumulMax
        | CumulMin
        | RollingSum
        | RollingMean -> true

    /// Sets of a relation's aliases no two of its rows share values on, as the model and the statement's
    /// own steps show them: a table's declared key, followed through filters, renames, pass-through
    /// derives and joins that cannot repeat a row; a grouping's keys; and the empty set for a keyless
    /// grouping, which answers at most one row. A set holding a float column is never one.
    let rec private uniqueSets (model: ModelNode) (r: Relation) : Set<string> list =
        let through (pairs: (string * string) list) (sets: Set<string> list) =
            sets
            |> List.choose (fun s ->
                let mapped =
                    s
                    |> Set.toList
                    |> List.map (fun a -> pairs |> List.tryFind (fun (src, _) -> src = a) |> Option.map snd)

                if mapped |> List.forall Option.isSome then
                    Some(mapped |> List.map Option.get |> Set.ofList)
                else
                    None)

        match r with
        | Relation.Scan(physical, columns) ->
            Model.tables model
            |> List.tryFind (fun (_, spec) -> spec.Physical = physical)
            |> Option.bind (fun (node, _) ->
                Model.keyOf node
                |> Option.bind (fun (_, key) ->
                    let aliases =
                        key.ColumnIds
                        |> List.map (fun id ->
                            Model.columns node
                            |> List.tryFind (fun (c, _) -> c.Id = id)
                            |> Option.bind (fun (_, spec) ->
                                columns
                                |> List.tryFind (fun (p, o) -> p = spec.Physical && provesDistinct o)
                                |> Option.map (fun (_, o) -> o.Alias)))

                    if not (List.isEmpty aliases) && aliases |> List.forall Option.isSome then
                        Some(aliases |> List.map Option.get |> Set.ofList)
                    else
                        None))
            |> Option.toList
        | Relation.Where(input, _)
        | Relation.Ordered(input, _, _, _)
        | Relation.Window(input, _, _, _, _, _) -> uniqueSets model input
        | Relation.Select(input, columns) ->
            uniqueSets model input
            |> through (columns |> List.map (fun (src, o) -> src, o.Alias))
        | Relation.Derive(input, columns) ->
            uniqueSets model input
            |> through (
                columns
                |> List.choose (fun (s, o) ->
                    match s with
                    | Scalar.Column src -> Some(src, o.Alias)
                    | _ -> None)
            )
        | Relation.Aggregate(_, [], _, _) -> [ Set.empty ]
        | Relation.Aggregate(_, keys, _, _) ->
            if keys |> List.forall (snd >> provesDistinct) then
                [ keys |> List.map (fun (_, o) -> o.Alias) |> Set.ofList ]
            else
                []
        | Relation.Join(left, right, kind, on, columns) ->
            let lefts =
                uniqueSets model left
                |> through (
                    columns
                    |> List.choose (fun (p, o) ->
                        match p with
                        | Pick.Left a -> Some(a, o.Alias)
                        | Pick.Right _ -> None)
                )

            let rightKeys = on |> List.map snd |> Set.ofList

            match kind with
            | Semi
            | Anti -> lefts
            // A left row meets at most one right row when the right side holds one row per join key.
            | Inner
            | Left when uniqueSets model right |> List.exists (fun s -> Set.isSubset s rightKeys) -> lefts
            | Inner
            | Left
            | Right
            | Outer -> []

    /// A `Window` over the relation built so far (DECISIONS.md D39): lowered when its columns resolve, its
    /// output names a new column, its function's answer does not depend on how ties fall or its order is
    /// total over each partition, and the dialect computes it as the reference does.
    let private window
        (d: Dialect)
        (model: ModelNode)
        (step: int)
        (b: Built)
        (spec: WindowSpec)
        : Result<Built, Refusal> =
        let reads = windowReads spec.Fn
        let keys = spec.PartitionBy @ (spec.OrderBy |> List.map fst)

        let check =
            firstError
                [ fun () ->
                      ((if reads then [ spec.Of ] else []) @ keys)
                      |> List.tryFind (fun c -> Option.isNone (tryCol c b.Columns))
                      |> Option.map (fun c -> Refusal.UnknownColumn(step, c, members b.Columns))
                  fun () ->
                      tryCol spec.As b.Columns
                      |> Option.map (fun _ -> Refusal.RepeatedName(step, spec.As))
                  fun () ->
                      match spec.Fn with
                      | NTile _ ->
                          Some(
                              Refusal.WindowNotLowered(
                                  step,
                                  spec.Fn,
                                  "its bucket count is a value, and a window's form binds no parameter for one"
                              )
                          )
                      | _ -> None
                  fun () ->
                      let ordered =
                          keys
                          |> List.map (fun k -> (tryCol k b.Columns).Value.Output.Alias)
                          |> Set.ofList

                      if
                          tieSensitive spec.Fn
                          && not (uniqueSets model b.Relation |> List.exists (fun s -> Set.isSubset s ordered))
                      then
                          Some(
                              Refusal.WindowNotLowered(
                                  step,
                                  spec.Fn,
                                  "its answer depends on how ties in its order fall, and no key the model declares and no grouping's keys lie among its partition and order columns, so its order is not shown total"
                              )
                          )
                      else
                          None ]

        match check with
        | Some r -> Error r
        | None ->
            let col (name: string) = (tryCol name b.Columns).Value.Output
            let readsCol = if reads then Some(col spec.Of) else None

            let call =
                Construct.Window(
                    spec.Fn,
                    readsCol |> Option.map _.Type,
                    spec.PartitionBy |> List.map (fun k -> (col k).Type),
                    spec.OrderBy |> List.map (fun (k, dir) -> (col k).Type, dir)
                )

            match d.Refuses call with
            | Some why -> Error(Refusal.DialectRefuses(step, call, why))
            | None ->
                // The column's field is the reference's own: its type and its unit, as it types the step.
                match DataFrame.windowStep (schemaOf b.Columns) [] spec with
                | Error e -> Error(Refusal.MayRefuse(step, sprintf "the reference refuses the window: %A" e))
                | Ok(schema, _) ->
                    let output =
                        { Alias = mint b.Next
                          Field = List.last schema }

                    Ok
                        { b with
                            Relation =
                                Relation.Window(
                                    b.Relation,
                                    spec.Fn,
                                    readsCol |> Option.map _.Alias,
                                    spec.PartitionBy |> List.map (fun k -> (col k).Alias),
                                    spec.OrderBy |> List.map (fun (k, dir) -> (col k).Alias, dir),
                                    output
                                )
                            Columns =
                                b.Columns
                                @ [ { Output = output
                                      Origin = None
                                      // A value of a marked column carried to another row is the sum's.
                                      Pending =
                                        readsCol |> Option.bind (fun _ -> (tryCol spec.Of b.Columns).Value.Pending) } ]
                            Next = b.Next + 1 }

    /// A scalar slot's value, or why it has none.
    let private slot (env: Map<string, Cell>) (step: int) (what: string) (s: Slot<'T>) : Result<'T, Refusal> =
        match s with
        | Slot.Lit v -> Ok v
        | Slot.Param name ->
            if Map.containsKey name env then
                Error(Refusal.MayRefuse(step, sprintf "the %s slot is bound to a cell of the wrong shape" what))
            else
                Error(Refusal.UnboundParam(step, name))

    /// The `Sort` at `step` with the `Limit` at `step + 1`: one ordered page.
    let private page
        (d: Dialect)
        (env: Map<string, Cell>)
        (step: int)
        (b: Built)
        (keys: (Slot<string> * SortDir) list, n: Slot<int>, offset: Slot<int>)
        : Result<Built, Refusal> =
        traverse
            (fun (k, dir) ->
                slot env step "sort key" k
                |> Result.bind (fun name ->
                    match tryCol name b.Columns with
                    | Some c -> Ok(c.Output.Alias, dir)
                    | None -> Error(Refusal.UnknownColumn(step, name, members b.Columns))))
            keys
        |> Result.bind (fun resolved ->
            slot env step "limit" n
            |> Result.bind (fun n ->
                slot env step "offset" offset
                |> Result.bind (fun offset ->
                    match d.Refuses(Construct.Parameter IntType) with
                    | Some why -> Error(Refusal.DialectRefuses(step, Construct.Parameter IntType, why))
                    | None ->
                        // A negative count or offset keeps nothing or skips nothing in the reference
                        // (it clamps both at zero); the bound values are clamped the same way, since
                        // an engine may read a negative limit as no limit at all.
                        let at = List.length b.Params

                        Ok
                            { b with
                                Relation = Relation.Ordered(b.Relation, resolved, at, at + 1)
                                Params = b.Params @ [ Int(max 0 n), IntType; Int(max 0 offset), IntType ] })))

    /// Where a step over a relation carrying an int sum (`Col.Pending`, DECISIONS.md D47) stays out of the
    /// statement: the sum is refused past 32 bits only where a cell of it is read, so a step lowers after it
    /// only when every group's row still reaches the result with the sum in it. A window and a distinct keep
    /// every row and every column; a projection that keeps the sum, a derive that neither reads nor replaces
    /// it, a grouping on it and a left join to a table keep every group's total. A filter, a page, a join
    /// that drops rows, a projection or a grouping that leaves the sum out, a derive that reads or replaces it
    /// run locally, over every group's total, as does a join to a grouped operand that carries one (checked
    /// in `operandJoin`). A step that never lowers (a limit no sort orders among them) keeps its own refusal;
    /// the row ceiling then reads every group's row (`FoldSplit.enforceMaxRows`).
    let private pendingStop (step: int) (b: Built) (t: Transform) : Refusal option =
        let marked = b.Columns |> List.filter (fun c -> Option.isSome c.Pending)

        let stop (c: Col) =
            Some(Refusal.IntSumPending(step, c.Output.Name, c.Pending.Value))

        let firstMissing (kept: string list) =
            marked
            |> List.tryFind (fun c -> not (List.contains c.Output.Name kept))
            |> Option.bind stop

        match marked with
        | [] -> None
        | first :: _ ->
            match t with
            | Filter _
            | Sort _ -> stop first
            | Join(_, _, Left) -> None
            | Join _ -> stop first
            | Project pairs -> firstMissing (pairs |> List.map fst)
            | Derive(name, e) ->
                marked
                |> List.tryFind (fun c -> c.Output.Name = name || List.contains c.Output.Name (Reads.ofExpr e))
                |> Option.bind stop
            | GroupBy(keys, _) -> firstMissing keys
            | Window _
            | Distinct
            | Limit _
            | Pivot _
            | Unpivot _
            | Union _
            | Intersect _
            | Except _
            | Define _
            | Fit _
            | Predict _
            | KMeans _
            | Bootstrap _
            | Lttb _
            | EnvelopeBin _ -> None

    /// Lower the planned steps onto the source's scan, one at a time, until one refuses. Answers the
    /// statement built, how many planned steps it carries, and the refusal that stopped it. A join that
    /// names one of `operands` (each with its planned pipeline) joins that grouped operand (DECISIONS.md
    /// D16); an operand names none.
    let rec walk
        (d: Dialect)
        (model: ModelNode)
        (env: Map<string, Cell>)
        (operands: (Operand * Transform list) list)
        (start: Built)
        (planned: Transform list)
        : Built * int * Refusal option =
        let rec go (step: int) (b: Built) (steps: Transform list) : Built * int * Refusal option =
            let lowered = step - 1

            let next (r: Result<Built, Refusal>) (rest: Transform list) =
                match r with
                | Ok b' ->
                    let renderedBytes =
                        System.Text.Encoding.UTF8.GetByteCount(Render.text d (b'.Params |> List.map snd) b'.Relation)

                    if renderedBytes > maxSqlBytes then
                        b,
                        lowered,
                        Some(
                            Refusal.MayRefuse(
                                step,
                                sprintf
                                    "lowered SQL size %d bytes exceeds the SQL ceiling (%d)"
                                    renderedBytes
                                    maxSqlBytes
                            )
                        )
                    else
                        go (step + 1) b' rest
                | Error refusal -> b, lowered, Some refusal

            match steps with
            | [] -> b, lowered, None

            | t :: rest ->
                match pendingStop step b t, t with
                | Some refusal, _ -> b, lowered, Some refusal
                | None, Filter p -> next (filter d step b p) rest
                | None, Project pairs -> next (project step b pairs) rest
                | None, Join(source, on, kind) ->
                    let operand =
                        match source with
                        | Ref name -> operands |> List.tryFind (fun (o, _) -> o.Name = name)
                        | Embedded _ -> None

                    match operand with
                    | Some o -> next (operandJoin d model (walk d model env []) step b o (on, kind)) rest
                    | None -> next (join d model step b (source, on, kind)) rest
                | None, GroupBy(keys, aggs) -> next (groupBy d step b (keys, aggs)) rest
                | None, Sort keys ->
                    match rest with
                    | Limit(n, offset) :: after ->
                        match page d env step b (keys, n, offset) with
                        | Error refusal -> b, lowered, Some refusal
                        | Ok b' ->
                            match after with
                            | [] -> b', lowered + 2, None
                            | _ -> b', lowered + 2, Some(Refusal.AfterOrder(step + 2))
                    | _ -> b, lowered, Some(Refusal.UnpairedSort step)
                | None, Limit _ -> b, lowered, Some(Refusal.UnorderedLimit step)
                | None, Pivot _ -> b, lowered, Some(Refusal.PivotNeverLowers step)
                | None, Derive(name, e) -> next (derive d step b (name, e)) rest
                | None, Window spec -> next (window d model step b spec) rest
                | None, Unpivot _ -> b, lowered, Some(Refusal.VerbNotLowered(step, "unpivot"))
                | None, Distinct -> next (distinct d step b) rest
                | None, Union _ -> b, lowered, Some(Refusal.VerbNotLowered(step, "union"))
                | None, Intersect _ -> b, lowered, Some(Refusal.VerbNotLowered(step, "intersect"))
                | None, Except _ -> b, lowered, Some(Refusal.VerbNotLowered(step, "except"))
                // The planner drops every definition when it expands the pipeline; one that remains
                // belongs to a pipeline whose definitions the reference refuses.
                | None, Define _ -> b, lowered, Some(Refusal.VerbNotLowered(step, "define"))
                | None, Fit _ -> b, lowered, Some(Refusal.VerbNotLowered(step, "fit"))
                | None, Predict _ -> b, lowered, Some(Refusal.VerbNotLowered(step, "predict"))
                // No dialect lowers a seeded step (DECISIONS.md D23): each places the boundary by name,
                // never dropped, and runs in the reference evaluator over the statement's rows.
                | None, KMeans _ -> b, lowered, Some(Refusal.VerbNotLowered(step, "kmeans"))
                | None, Bootstrap _ -> b, lowered, Some(Refusal.VerbNotLowered(step, "bootstrap"))
                // Nor a downsampling (D50), which no admitted pipeline carries.
                | None, Lttb _ -> b, lowered, Some(Refusal.VerbNotLowered(step, "lttb"))
                | None, EnvelopeBin _ -> b, lowered, Some(Refusal.VerbNotLowered(step, "envelopeBin"))

        go 1 start planned

/// The one write's lowering (`domain:Fuaran.DB.Provider.Append`, DECISIONS.md D34): an admitted append
/// to one parameterised multi-row `INSERT`, or the dialect's refusal of it by name. Pure.
[<RequireQualifiedAccess>]
module Write =

    /// Lower an admitted append through a dialect. The dialect is asked about a parameter of each
    /// column's type, then about the append's size, and a refusal refuses the whole write: a write has no
    /// fold boundary. Every value is a parameter, row by row and column by column; the table and its
    /// columns are the model's physical identifiers.
    let lower (d: Dialect) (admitted: AppendAdmitted) : Result<WriteStatement, WriteRefusal> =
        let columns = admitted.Columns
        let width = List.length columns
        let rows = admitted.Rows

        let asked =
            (columns |> List.map (fun c -> Construct.Parameter c.Type) |> List.distinct)
            @ [ Construct.Append(List.length rows, width) ]

        match asked |> List.tryPick (fun c -> d.Refuses c |> Option.map (fun why -> c, why)) with
        | Some(c, why) -> Error(WriteRefusal.DialectRefuses(c, why))
        | None ->
            let form: AppendForm =
                { Table = admitted.Table.Physical
                  Columns = columns |> List.map _.Physical
                  Rows = rows |> List.mapi (fun i _ -> List.init width (fun j -> i * width + j)) }

            let parameters =
                rows
                |> List.mapi (fun i row ->
                    List.zip columns row
                    |> List.mapi (fun j (c, value) ->
                        let ordinal = i * width + j

                        let p: Parameter =
                            { Ordinal = ordinal
                              Marker = d.ParameterMarker ordinal
                              Value = value
                              Type = c.Type
                              DialectType = ParameterTypes.forValue d c.Type value }

                        p))
                |> List.concat

            let statement: WriteStatement =
                { Text = Render.append d form
                  Parameters = parameters
                  Form = form
                  TimeoutSeconds = admitted.TimeoutSeconds }

            Ok statement

    /// The statement that creates an append-only table (DECISIONS.md D40): every column of the table in
    /// model order, the declared key as the primary key, through the dialect's own spelling. Only a table
    /// `Append.table` answers is created, so a table the model does not mark append-only, or marks with
    /// no key, is never created here. Pure.
    let create (d: Dialect) (table: AppendTable) : Result<CreateStatement, WriteRefusal> =
        let key = table.Key |> List.map _.Physical

        let form: CreateForm =
            { Table = table.Table.Physical
              Columns =
                table.Columns
                |> List.map (fun c ->
                    { Name = c.Physical
                      Type = c.Type
                      InKey = List.contains c.Physical key })
              Key = key }

        d.RenderCreate (SchemaTables.quoteTable d form.Table) form
        |> Result.map (fun text -> { Text = text; Form = form })
        |> Result.mapError (fun why -> WriteRefusal.CreateRefused(form.Table, why))

    /// Read an engine's error for a write statement (DECISIONS.md D40): a conflict when its code is one
    /// the dialect names for a key violation, and the engine's failure as it is otherwise. A host reads
    /// the code and the message off its driver's error and applies this; its `Execute` is unchanged.
    let classify (d: Dialect) (statement: WriteStatement) (error: EngineError) : WriteFailure =
        if List.contains error.Code d.KeyConflictCodes then
            WriteFailure.Conflict(statement.Form.Table, error.Code)
        else
            WriteFailure.Failed error

    /// Run a write statement through a host's write executor, its error classified (`classify`): the rows
    /// written, a conflict, or the engine's failure.
    let run
        (d: Dialect)
        (execute: WriteStatement -> Result<int, EngineError>)
        (statement: WriteStatement)
        : Result<int, WriteFailure> =
        execute statement |> Result.mapError (classify d statement)
