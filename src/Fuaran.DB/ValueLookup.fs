namespace Fuaran.DB

open Fuaran.Core
open Fuaran.Compute

// ============================================================================
//  The value lookup (Phase 39, DECISIONS.md D37). A question names things — a
//  customer, a region — and the pipeline that answers it binds each value as
//  the source stores it. A model writing that pipeline does not know the
//  spelling, and a guess that matches nothing reads as a true zero.
//
//  The lookup is a REQUEST, not a read tool: no package here opens a
//  connection. `build` turns a table, a column the model declares for lookup
//  and a search text into an ordinary pipeline; the host runs it through the
//  same admit, lower and record path as any request, under the subject's
//  grants and the table's row policies. `answer` reads the statement's rows
//  back as values and says when the bound cut them short. It answers values
//  and never a count.
//
//  Three rules hold it honest:
//  - a column is looked up only where its table declares it (`lookup` node);
//  - a subject without a row-level grant on the column's classification gets
//    a named refusal, before anything lowers;
//  - a lookup is answered only from a statement that carries the WHOLE of it.
//    A statement is capped at the row ceiling, so a match or a grouping left
//    to run locally would run over a truncated list and could miss a value
//    that exists while reading as complete; that is refused by name.
// ============================================================================

/// How a lookup's search text is compared with a stored value. Each comparison reads the text
/// literally: no character of it is a wildcard, in the reference or in any dialect that lowers it.
[<RequireQualifiedAccess>]
type LookupMatch =
    /// The stored value equals the text.
    | Exact
    /// The stored value begins with the text.
    | Prefix
    /// The stored value contains the text.
    | Contains

/// A value lookup, as a caller asks it: a table and a column by model name, a search text and how
/// to compare it.
type LookupRequest =
    {
        /// The table's model name.
        Table: string
        /// The column's model name.
        Column: string
        /// The text to match, read literally.
        Text: string
        /// How the text is compared.
        Match: LookupMatch
    }

/// A lookup built against the model: the pipeline a host admits, lowers and records as it would any
/// request over `Table`, and the bound its answer is read against. Constructed by `ValueLookup.build`.
type Lookup =
    {
        /// The request it answers.
        Request: LookupRequest
        /// The column looked up, with its classification.
        Column: ColumnRef
        /// The table the pipeline reads, by model name: what a session's `request` names.
        Table: string
        /// The pipeline: the match, a grouping on the column (its distinct values, no aggregate), the
        /// values in order, and a `Limit` of one more than `Bound`, so the answer can tell a full list
        /// from a cut one.
        Pipeline: Transform list
        /// The most values the answer carries: the declaration's bound, tightened to one fewer than the
        /// read's row ceiling where that is lower.
        Bound: int
    }

/// A lookup's answer: the stored values that matched, sorted, and whether the bound cut the list.
type LookupAnswer =
    {
        /// The values, at most the lookup's bound, in the source's order for its column.
        Values: string list
        /// More values matched than the bound admits; `Values` is a prefix of the list, never all of it.
        Truncated: bool
    }

/// Why a lookup is not built, admitted or answered — closed: each case is one rule.
[<RequireQualifiedAccess>]
type LookupRefusal =
    /// The model holds no table of that name; `known` names those it does.
    | TableUnknown of table: string * known: string list
    /// The table holds no column of that name; `known` names those it does.
    | ColumnUnknown of table: string * column: string * known: string list
    /// The table declares no lookup of the column; `declared` names the columns it does declare.
    | Undeclared of table: string * column: string * declared: string list
    /// The declared column holds no text, so a search text matches nothing in it (`DB-LOOKUP-TYPE`).
    | NotText of column: ColumnRef * ty: ColumnType
    /// The bound leaves no room: the declaration's is below one, or the read's row ceiling is.
    | NoBound of column: ColumnRef * maxValues: int * ceiling: int option
    /// The subject does not read the column's classification row by row; `held` is the level it does.
    | NotRowLevel of column: ColumnRef * held: GrantLevel option
    /// The policy refused the lookup's pipeline, as it would any request.
    | Policy of PolicyRefusal
    /// The statement does not carry the whole lookup: `suffix` names the steps the reference would
    /// run over the statement's rows, which the row ceiling may have cut.
    | NotLowered of matching: LookupMatch * suffix: string list
    /// The rows read back do not hold the lookup's column.
    | ResultShape of column: string * found: string list

/// The value lookup (`domain:Fuaran.DB.ValueLookup`): a column the model declares may be asked for the
/// stored values a search text matches, as a bounded, policy-checked request. Pure; opens nothing.
[<RequireQualifiedAccess>]
module ValueLookup =

    /// A comparison's wire tag.
    let matchTag (m: LookupMatch) : string =
        match m with
        | LookupMatch.Exact -> "exact"
        | LookupMatch.Prefix -> "prefix"
        | LookupMatch.Contains -> "contains"

    /// Every comparison's tag, in declaration order.
    let matchTags = [ "exact"; "prefix"; "contains" ]

    /// The comparison a wire tag names, or `None`.
    let tryMatch (tag: string) : LookupMatch option =
        [ LookupMatch.Exact; LookupMatch.Prefix; LookupMatch.Contains ]
        |> List.tryFind (fun m -> matchTag m = tag)

    /// The rule code of a refusal; stable, and what a host matches on. A policy refusal answers the
    /// policy's own code.
    let code (r: LookupRefusal) : string =
        match r with
        | LookupRefusal.TableUnknown _ -> "DB-LOOKUP-TABLE-UNKNOWN"
        | LookupRefusal.ColumnUnknown _ -> "DB-LOOKUP-COLUMN-UNKNOWN"
        | LookupRefusal.Undeclared _ -> "DB-LOOKUP-UNDECLARED"
        | LookupRefusal.NotText _ -> ModelRules.LookupType
        | LookupRefusal.NoBound _ -> "DB-LOOKUP-NO-BOUND"
        | LookupRefusal.NotRowLevel _ -> "DB-LOOKUP-NOT-ROW-LEVEL"
        | LookupRefusal.Policy p -> Policy.code p
        | LookupRefusal.NotLowered _ -> "DB-LOOKUP-NOT-LOWERED"
        | LookupRefusal.ResultShape _ -> "DB-LOOKUP-RESULT"

    /// Every code a lookup refuses with beyond the policy's own, in declaration order.
    let codes =
        [ "DB-LOOKUP-TABLE-UNKNOWN"
          "DB-LOOKUP-COLUMN-UNKNOWN"
          "DB-LOOKUP-UNDECLARED"
          ModelRules.LookupType
          "DB-LOOKUP-NO-BOUND"
          "DB-LOOKUP-NOT-ROW-LEVEL"
          "DB-LOOKUP-NOT-LOWERED"
          "DB-LOOKUP-RESULT" ]

    let private list (xs: string list) =
        if List.isEmpty xs then "none" else String.concat ", " xs

    /// A refusal as one sentence: the rule, what it found, and what would satisfy it.
    let describe (r: LookupRefusal) : string =
        let finding =
            match r with
            | LookupRefusal.TableUnknown(t, known) ->
                sprintf "the model holds no table '%s'; it holds: %s" t (list known)
            | LookupRefusal.ColumnUnknown(t, c, known) ->
                sprintf "table '%s' holds no column '%s'; it holds: %s" t c (list known)
            | LookupRefusal.Undeclared(t, c, declared) ->
                sprintf
                    "table '%s' declares no lookup of column '%s'; a column is looked up only where the model declares it, and it declares: %s"
                    t
                    c
                    (list declared)
            | LookupRefusal.NotText(c, ty) ->
                sprintf
                    "column '%s' of table '%s' is a %s column; a lookup matches text"
                    c.Column
                    c.Table
                    (ColumnType.tag ty)
            | LookupRefusal.NoBound(c, maxValues, ceiling) ->
                sprintf
                    "the lookup of '%s' may answer %d value(s) and the read's row ceiling is %s; a lookup needs room for one value and one more to tell a full list from a cut one"
                    c.Column
                    maxValues
                    (ceiling |> Option.map string |> Option.defaultValue "undeclared")
            | LookupRefusal.NotRowLevel(c, held) ->
                sprintf
                    "a lookup answers stored values of '%s', classified '%s', and the subject reads it %s"
                    c.Column
                    c.Classification
                    (match held with
                     | Some l -> sprintf "at the '%s' level only" (Policy.levelTag l)
                     | None -> "not at all")
            | LookupRefusal.Policy p -> Policy.describe p
            | LookupRefusal.NotLowered(m, suffix) ->
                sprintf
                    "the %s match is not carried whole by the statement (%s would run over the statement's rows, which the row ceiling may cut), so a value could be missed while the list reads as complete"
                    (matchTag m)
                    (list suffix)
            | LookupRefusal.ResultShape(c, found) ->
                sprintf "the rows read back hold no column '%s'; they hold: %s" c (list found)

        match r with
        | LookupRefusal.Policy _ -> finding
        | _ -> sprintf "%s: %s" (code r) finding

    /// Machine-actionable remedy for a refusal.
    let remedy (r: LookupRefusal) : RefusalRemedy =
        let c = code r

        match r with
        | LookupRefusal.Policy p -> Policy.remedyPayload p
        | LookupRefusal.TableUnknown(_, known) ->
            { Code = c
              Action = RemedyAction.ChooseFrom("table", known)
              Summary = "name a table the model holds" }
        | LookupRefusal.ColumnUnknown(_, _, known) ->
            { Code = c
              Action = RemedyAction.ChooseFrom("column", known)
              Summary = "name a column the table holds" }
        | LookupRefusal.Undeclared(_, _, declared) ->
            { Code = c
              Action = RemedyAction.ChooseFrom("column", declared)
              Summary = "look up a column the model declares for lookup; declaring another is the model author's act" }
        | LookupRefusal.NotText _ ->
            { Code = c
              Action = RemedyAction.ChooseFrom("column", [])
              Summary = "the model's declaration is defective; its author declares lookups on text columns only" }
        | LookupRefusal.NoBound _ ->
            { Code = c
              Action = RemedyAction.DeclareModelLimit "maxRows"
              Summary = "declare a row ceiling of at least two, and a lookup bound of at least one" }
        | LookupRefusal.NotRowLevel(col, _) ->
            { Code = c
              Action = RemedyAction.RequestGrant(Some col.Classification, Some(Policy.levelTag GrantLevel.RowLevel))
              Summary = "hold a row-level grant on the column's classification" }
        | LookupRefusal.NotLowered _ ->
            { Code = c
              Action = RemedyAction.ChooseFrom("match", [ matchTag LookupMatch.Exact ])
              Summary =
                "ask with a comparison the source's dialect lowers (every dialect shipped lowers an exact match), or against a source whose dialect lowers this one" }
        | LookupRefusal.ResultShape(col, _) ->
            { Code = c
              Action = RemedyAction.ChooseFrom("column", [ col ])
              Summary = "read back the rows of the lookup's own statement" }

    let private comparison (m: LookupMatch) : BinOp =
        match m with
        | LookupMatch.Exact -> Eq
        | LookupMatch.Prefix -> StartsWith
        | LookupMatch.Contains -> Contains

    /// The lookup `request` asks of `model`, or the rule that refuses it. Reads the model alone: the
    /// table and the column must exist, the table must declare a lookup of the column, the column must
    /// hold text, and the bound — the declaration's, tightened to one fewer than the row ceiling the
    /// model and the table declare — must be at least one. A ceiling no limit declares is left to the
    /// policy to refuse.
    let build (model: ModelNode) (request: LookupRequest) : Result<Lookup, LookupRefusal> =
        match Model.tryTable request.Table model with
        | None ->
            Error(LookupRefusal.TableUnknown(request.Table, Model.tables model |> List.map (fun (_, t) -> t.Name)))
        | Some(table, spec) ->
            let columns = Model.columns table

            match columns |> List.tryFind (fun (_, c) -> c.Name = request.Column) with
            | None ->
                Error(
                    LookupRefusal.ColumnUnknown(spec.Name, request.Column, columns |> List.map (fun (_, c) -> c.Name))
                )
            | Some(columnNode, column) ->
                let declared =
                    Model.lookups table
                    |> List.choose (fun (_, l) ->
                        columns
                        |> List.tryPick (fun (n, c) -> if n.Id = l.ColumnId then Some c.Name else None))

                let ref =
                    { Table = spec.Name
                      Column = column.Name
                      Classification = column.Classification }

                match Model.lookupOf columnNode.Id table with
                | None -> Error(LookupRefusal.Undeclared(spec.Name, column.Name, declared))
                | Some _ when column.Type <> StringType -> Error(LookupRefusal.NotText(ref, column.Type))
                | Some(_, declaration) ->
                    let ceiling =
                        PolicyLimits.limitsOf model @ PolicyLimits.limitsOf table
                        |> List.map _.MaxRows
                        |> PolicyLimits.tightestUpper

                    let bound =
                        match ceiling with
                        | Some c -> min declaration.MaxValues (c - 1)
                        | None -> declaration.MaxValues

                    if bound < 1 then
                        Error(LookupRefusal.NoBound(ref, declaration.MaxValues, ceiling))
                    else
                        let name = column.Name

                        Ok
                            { Request = request
                              Column = ref
                              Table = spec.Name
                              Pipeline =
                                [ Filter(Binary(comparison request.Match, Col name, Lit(Str request.Text)))
                                  GroupBy([ name ], [])
                                  Sort [ Slot.Lit name, Asc ]
                                  Limit(Slot.Lit(bound + 1), Slot.Lit 0) ]
                              Bound = bound }

    /// Whether `subject` may read the lookup's values: a row-level grant on the column's classification.
    /// A subject reading it only in aggregate or as a key is refused here, by name, before the policy
    /// is asked, and the policy refuses the same pipeline on its own terms besides.
    let authorise (subject: Subject) (lookup: Lookup) : Result<unit, LookupRefusal> =
        match Policy.level subject.Grants lookup.Column.Classification with
        | Some GrantLevel.RowLevel -> Ok()
        | held -> Error(LookupRefusal.NotRowLevel(lookup.Column, held))

    /// Build the lookup, authorise the subject and admit its pipeline under the policy, ad hoc as any
    /// request is: the table's row policies are applied to it, and its cost limits hold. A host that
    /// records requests passes `Lookup.Table` and `Lookup.Pipeline` to its session instead, after
    /// `build` and `authorise`; the session admits it the same way.
    let admit
        (model: ModelNode)
        (subject: Subject)
        (request: LookupRequest)
        : Result<Lookup * Admitted, LookupRefusal> =
        build model request
        |> Result.bind (fun lookup ->
            authorise subject lookup
            |> Result.bind (fun () ->
                Policy.admit model subject (Ref lookup.Table) lookup.Pipeline
                |> Result.map (fun admitted -> lookup, admitted)
                |> Result.mapError LookupRefusal.Policy))

    let private verb (t: Transform) : string =
        match t with
        | Filter _ -> "filter"
        | Project _ -> "project"
        | Derive _ -> "derive"
        | Join _ -> "join"
        | GroupBy _ -> "group by"
        | Sort _ -> "sort"
        | Limit _ -> "limit"
        | Window _ -> "window"
        | Pivot _ -> "pivot"
        | Unpivot _ -> "unpivot"
        | Distinct -> "distinct"
        | Union _ -> "union"
        | Intersect _ -> "intersect"
        | Except _ -> "except"
        | Define _ -> "define"
        | Fit _ -> "fit"
        | Predict _ -> "predict"
        | KMeans _ -> "kmeans"
        | Bootstrap _ -> "bootstrap"

    /// Whether a lowering of the lookup may be run: only when the statement carries all of it, so the
    /// steps left to the reference (`suffix`, the lowering's local suffix) are none. A statement is
    /// capped at the row ceiling, so a match or a grouping left local would read a list the cap may
    /// have cut, and could answer a list that misses a value as though it were complete.
    let placed (lookup: Lookup) (suffix: Transform list) : Result<unit, LookupRefusal> =
        match suffix with
        | [] -> Ok()
        | steps -> Error(LookupRefusal.NotLowered(lookup.Request.Match, steps |> List.map verb))

    /// The answer read from the rows of the lookup's statement, `suffix` being the steps its lowering
    /// left to run locally, which must be none (`placed`). The first `Bound` values are the answer;
    /// one more means the bound cut the list.
    let answer (lookup: Lookup) (suffix: Transform list) (rows: Table) : Result<LookupAnswer, LookupRefusal> =
        placed lookup suffix
        |> Result.bind (fun () ->
            let name = lookup.Column.Column

            match List.zip rows.Schema rows.Columns |> List.tryFind (fun (f, _) -> f.Name = name) with
            | None -> Error(LookupRefusal.ResultShape(name, rows.Schema |> List.map _.Name))
            | Some(_, column) ->
                let values =
                    Column.toCells column
                    |> List.choose (fun c ->
                        match c with
                        | Str s -> Some s
                        | _ -> None)

                Ok
                    { Values = List.truncate lookup.Bound values
                      Truncated = List.length values > lookup.Bound })
