/// Policy before lowering (Phase 1902): default-deny, column grants, row policy, cost limits and the
/// group floor on worked pipelines; the laws over a generated sample, with sample adequacy over every
/// refusal and every rewrite; the falsifier that turns the row-policy law red; and the gated provider.
module Fuaran.DB.Tests.PolicyTests

open System
open System.IO
open System.Security.Cryptography
open System.Text
open System.Text.Json
open System.Text.RegularExpressions
open Expecto
open Fuaran.Core
open Fuaran.Compute
open Fuaran.DB
open Fuaran.DB.Provider
open Fuaran.DB.Conformance

module Rng = Fuaran.Core.ConfRng

let private seed = 19020
let private iterations = 600

// ---- the worked model: staff, departments and projects ----

let private col (table: string) (name: string) (ty: ColumnType) (cls: string) : ModelNode =
    Sample.leaf
        (sprintf "c:%s.%s" table name)
        (NodeKind.Column(ColumnSpec.create name (name.ToUpperInvariant()) ty cls))

let private policy (id: string) (name: string) (predicate: ColExpr) : ModelNode =
    Sample.leaf id (NodeKind.RowPolicy { Name = name; Predicate = predicate })

let private inRegion = Binary(Eq, Col "region", Param "region")

let private staff =
    Sample.table
        "t:staff"
        "staff"
        [ col "staff" "staff_id" IntType "public"
          col "staff" "dept" StringType "internal"
          col "staff" "region" StringType "public"
          col "staff" "salary" DecimalType "personal"
          col "staff" "email" StringType "personal"
          policy "p:staff.region" "own region" inRegion
          Sample.leaf "l:staff" (NodeKind.Limit(LimitSpec.rows "staff rows" 500)) ]

let private depts =
    Sample.table
        "t:depts"
        "depts"
        [ col "depts" "dept" StringType "internal"
          col "depts" "budget" DecimalType "internal"
          col "depts" "region" StringType "public"
          policy "p:depts.region" "department region" inRegion ]

let private projects =
    Sample.table
        "t:projects"
        "projects"
        [ col "projects" "dept" StringType "internal"
          col "projects" "project" StringType "public" ]

let private relation (id: string) (right: string) : ModelNode =
    Sample.leaf
        id
        (NodeKind.Join
            { Name = id
              Left = "t:staff"
              Right = sprintf "t:%s" right
              On = [ "c:staff.dept", sprintf "c:%s.dept" right ] })

let private fullLimit: LimitSpec =
    { Name = "cost"
      MaxRows = 1000
      MaxJoins = Some 2
      MaxGroupKeys = Some 2
      MinGroupSize = Some 3
      TimeoutSeconds = Some 30 }

let private modelWith (limits: LimitSpec list) : ModelNode =
    { Id = "m:people"
      Kind =
        NodeKind.Model
            { Name = "people"
              Classifications = [ "public"; "internal"; "personal" ]
              Recordable = [] }
      Children =
        [ { Id = "s:hr"
            Kind = NodeKind.Source { Name = "hr"; Fingerprint = None }
            Children = [ staff; depts; projects ] }
          relation "j:staff-depts" "depts"
          relation "j:staff-projects" "projects" ]
        @ (limits
           |> List.mapi (fun i l -> Sample.leaf (sprintf "l:model.%d" i) (NodeKind.Limit l))) }

let private model = modelWith [ fullLimit ]

/// The model variants a sample draws from: each removes one declaration, so the refusal that
/// declaration's absence causes is reachable.
let private variants =
    [ "full", model
      "no floor", modelWith [ { fullLimit with MinGroupSize = None } ]
      "no timeout", modelWith [ { fullLimit with TimeoutSeconds = None } ]
      "no joins declared", modelWith [ { fullLimit with MaxJoins = None } ] ]

/// A model with no limit anywhere: no row ceiling, and the staff table's own limit removed.
let private unlimited =
    Sample.replace
        "t:staff"
        (fun t ->
            { t with
                Children =
                    t.Children
                    |> List.filter (fun c ->
                        match c.Kind with
                        | NodeKind.Limit _ -> false
                        | NodeKind.Key _
                        | NodeKind.Lookup _
                        | NodeKind.AppendOnly _
                        | NodeKind.Model _
                        | NodeKind.Source _
                        | NodeKind.Table _
                        | NodeKind.Column _
                        | NodeKind.Join _
                        | NodeKind.Measure _
                        | NodeKind.RowPolicy _ -> true) })
        (modelWith [])

// ---- the subjects ----

let private grant (cls: string) (level: GrantLevel) : Grant = { Classification = cls; Level = level }

let private north = Map.ofList [ "region", Str "north" ]

let private analyst: Subject =
    { Principal = "analyst"
      Attributes = north
      Grants =
        [ grant "public" GrantLevel.RowLevel
          grant "internal" GrantLevel.RowLevel
          grant "personal" GrantLevel.Aggregate ] }

let private hr: Subject =
    { Principal = "hr"
      Attributes = north
      Grants =
        [ grant "public" GrantLevel.RowLevel
          grant "internal" GrantLevel.RowLevel
          grant "personal" GrantLevel.RowLevel ] }

let private outsider: Subject =
    { Principal = "outsider"
      Attributes = Map.ofList [ "region", Str "south" ]
      Grants = [ grant "public" GrantLevel.RowLevel ] }

let private nobody: Subject =
    { Principal = "nobody"
      Attributes = north
      Grants = [] }

let private stranger: Subject =
    { analyst with
        Principal = "stranger"
        Attributes = Map.empty }

/// Reads departments only as keys and in aggregate (Phase 40): a department may key a grouping or a
/// join, and never reaches the result.
let private keyholder: Subject =
    { Principal = "keyholder"
      Attributes = north
      Grants =
        [ grant "public" GrantLevel.RowLevel
          grant "internal" GrantLevel.Keyed
          grant "personal" GrantLevel.Aggregate ] }

let private subjects = [ analyst; hr; outsider; nobody; stranger; keyholder ]

// ---- the rows ----

let private tableOf (schema: (string * ColumnType) list) (rows: Cell list list) : Table =
    { Schema = Sample.fields schema
      Columns =
        schema
        |> List.mapi (fun i (n, ty) -> Sample.column n ty (rows |> List.map (List.item i))) }

let private dec (v: int) = Decimal(string v)

let private tables: Map<string, Table> =
    let staffRows =
        [ for i in 1..14 ->
              let dept =
                  match i % 4 with
                  | 0 -> "eng"
                  | 1 -> "eng"
                  | 2 -> "ops"
                  | _ -> if i < 8 then "sales" else "legal"

              [ Int i
                Str dept
                Str(if i % 3 = 0 then "south" else "north")
                dec (1000 * i)
                Str(sprintf "p%d@example.org" i) ] ]

    Map.ofList
        [ "staff",
          tableOf
              [ "staff_id", IntType
                "dept", StringType
                "region", StringType
                "salary", DecimalType
                "email", StringType ]
              staffRows
          "depts",
          tableOf
              [ "dept", StringType; "budget", DecimalType; "region", StringType ]
              [ [ Str "eng"; dec 500; Str "north" ]
                [ Str "ops"; dec 300; Str "south" ]
                [ Str "sales"; dec 200; Str "north" ]
                [ Str "legal"; dec 100; Str "north" ] ]
          "projects",
          tableOf
              [ "dept", StringType; "project", StringType ]
              [ [ Str "eng"; Str "atlas" ]
                [ Str "eng"; Str "beacon" ]
                [ Str "ops"; Str "cairn" ] ] ]

let private resolveIn (ts: Map<string, Table>) (name: string) =
    match Map.tryFind name ts with
    | Some t -> Ok t
    | None -> Error(UnresolvedSource name)

let private eval (ts: Map<string, Table>) (source: DataSource) (pipeline: Transform list) =
    match source with
    | Ref name ->
        resolveIn ts name
        |> Result.bind (DataFrame.evalPipelineWithInEnv (resolveIn ts) Map.empty pipeline)
    | Embedded t -> DataFrame.evalPipelineWithInEnv (resolveIn ts) Map.empty pipeline t

/// Every table with the rows its row policies exclude for `subject` removed.
let private permitted (m: ModelNode) (subject: Subject) (ts: Map<string, Table>) : Map<string, Table> =
    ts
    |> Map.map (fun name t ->
        match Model.tryTable name m with
        | None -> t
        | Some(node, _) ->
            node.Children
            |> List.choose (fun c ->
                match c.Kind with
                | NodeKind.RowPolicy p -> Some(Filter(ColExpr.substitute subject.Attributes p.Predicate))
                | NodeKind.Key _
                | NodeKind.Lookup _
                | NodeKind.AppendOnly _
                | NodeKind.Model _
                | NodeKind.Source _
                | NodeKind.Table _
                | NodeKind.Column _
                | NodeKind.Join _
                | NodeKind.Measure _
                | NodeKind.Limit _ -> None)
            |> fun filters ->
                match DataFrame.evalPipeline filters t with
                | Ok kept -> kept
                | Error e -> failwithf "a policy did not evaluate over the sample rows: %A" e)

// ---- the pipelines ----

let private page (n: int) = Limit(Slot.Lit n, Slot.Lit 0)
let private str (s: string) = Lit(Str s)

let private agg (name: string) (fn: AggFn) (over: string) : Agg =
    { Name = name
      Fn = fn
      Of = over
      Weight = None }

let private onDept = [ "dept", "dept" ]

/// A registration refusal in one line. Written as a closed match, so a case the union gains stops this
/// build, and no registration test reaches one through a wildcard.
let private registrationSaid (e: TemplateRegistrationError) : string =
    match e with
    | TemplateRegistrationError.PipelineQuery q -> sprintf "the query was refused: %A" q
    | TemplateRegistrationError.SourceSchemaMismatch(table, why) -> sprintf "source '%s' disagrees: %s" table why
    | TemplateRegistrationError.ModelCheck r -> "the model check refused it: " + PipelineCheck.describe r
    | TemplateRegistrationError.ExpressionTooLarge(step, bound) ->
        sprintf "an expression of step %d is past the bounds: %A" step bound

/// An expression exactly `depth` levels deep: `Not` around one comparison (two levels) (D35).
let private nested (depth: int) : ColExpr =
    let rec go d =
        if d <= 2 then
            Binary(Eq, Col "region", str "north")
        else
            Not(go (d - 1))

    go depth

/// `levels` additions, each naming the one below it twice: built in `levels` steps, 2^`levels` paths
/// to walk for anything that does not stop (D35).
let private sharedDag (levels: int) : ColExpr =
    let rec go n =
        if n = 0 then
            Col "staff_id"
        else
            let below = go (n - 1)
            Binary(Add, below, below)

    go levels

/// The templates a pipeline is drawn from, over `staff`, each with what it is there to reach; `n`
/// is the drawn page size.
let private templates (n: int) : (string * Transform list) list =
    [ "the whole table", [ page n ]
      "public columns", [ Project [ "staff_id", "staff_id"; "region", "region" ]; page n ]
      "an internal column read only in a predicate",
      [ Filter(Binary(Eq, Col "dept", str "eng"))
        Project [ "staff_id", "staff_id" ]
        page n ]
      "a predicate that tries to filter the row policy away",
      [ Filter(Binary(Or, Binary(Ne, Col "region", str "north"), Lit(Bool true)))
        Project [ "staff_id", "staff_id"; "region", "region" ]
        page n ]
      "a personal column renamed", [ Project [ "salary", "pay" ]; page n ]
      "a personal column in a predicate",
      [ Filter(Binary(Gt, Col "salary", Lit(dec 5000)))
        Project [ "staff_id", "staff_id" ]
        page n ]
      "a grouping over a personal column", [ GroupBy([ "dept" ], [ agg "avg" Mean "salary" ]); page n ]
      "two aggregates over a personal column, sorted",
      [ GroupBy([ "dept" ], [ agg "n" Count "salary"; agg "total" Sum "salary" ])
        Sort [ Slot.Lit "dept", Asc ]
        page n ]
      "two distinct classified inputs in one grouping",
      [ GroupBy([ "region" ], [ agg "n_dept" Count "dept"; agg "total_sal" Sum "salary" ])
        page n ]
      "a keyless aggregate over a personal column", [ GroupBy([], [ agg "total" Sum "salary" ]); page n ]
      "a group's first salary", [ GroupBy([ "dept" ], [ agg "first" First "salary" ]); page n ]
      "a public aggregate", [ GroupBy([ "region" ], [ agg "n" Count "staff_id" ]); page n ]
      "a grouping keyed on an internal column, re-aggregated",
      [ GroupBy([ "dept" ], [ agg "n" Count "staff_id" ])
        GroupBy([], [ agg "depts" Count "dept"; agg "heads" Sum "n" ])
        page n ]
      "a grouping keyed on an internal column, its grain returned",
      [ GroupBy([ "dept" ], [ agg "n" Count "staff_id" ])
        Project [ "n", "n" ]
        page n ]
      "a join keyed on an internal column, its grain returned",
      [ Join(Ref "projects", onDept, Inner)
        Project [ "staff_id", "staff_id" ]
        page n ]
      "an inner join to a policed table",
      [ Join(Ref "depts", onDept, Inner)
        Project [ "staff_id", "staff_id"; "budget", "budget"; "region_right", "dept_region" ]
        page n ]
      "an inner join to a policed table, grouped",
      [ Join(Ref "depts", onDept, Inner)
        GroupBy([ "dept" ], [ agg "n" Count "staff_id" ])
        page n ]
      "an inner join to a policed table, filtered on its column",
      [ Join(Ref "depts", onDept, Inner)
        Filter(Binary(Gt, Col "budget", Lit(dec 150)))
        Project [ "staff_id", "staff_id" ]
        page n ]
      "an inner join to a policed table, its salaries grouped",
      [ Join(Ref "depts", onDept, Inner)
        GroupBy([ "budget" ], [ agg "top" Max "salary" ])
        page n ]
      "a left join to a policed table", [ Join(Ref "depts", onDept, Left); Project [ "staff_id", "staff_id" ]; page n ]
      "a semi join to a policed table", [ Join(Ref "depts", onDept, Semi); Project [ "staff_id", "staff_id" ]; page n ]
      "an inner join whose policy column name is taken",
      [ Derive("region_right", str "x")
        Join(Ref "depts", onDept, Inner)
        Project [ "staff_id", "staff_id" ]
        page n ]
      "a join to an unpoliced table",
      [ Join(Ref "projects", onDept, Inner)
        Project [ "staff_id", "staff_id"; "project", "project" ]
        page n ]
      "three joins",
      [ Join(Ref "projects", onDept, Inner)
        Join(Ref "depts", onDept, Inner)
        Join(Ref "projects", onDept, Semi)
        Project [ "staff_id", "staff_id" ]
        page n ]
      "three grouping keys",
      [ GroupBy([ "dept"; "region"; "staff_id" ], [ agg "n" Count "staff_id" ])
        page n ]
      "no limit", [ Project [ "staff_id", "staff_id" ] ]
      "a bound limit", [ Project [ "staff_id", "staff_id" ]; Limit(Slot.Param "n", Slot.Lit 0) ]
      "a limit before a join",
      [ page n
        Join(Ref "projects", onDept, Inner)
        Project [ "staff_id", "staff_id" ] ]
      "a limit followed by a filter",
      [ Project [ "staff_id", "staff_id"; "region", "region" ]
        page n
        Filter(Binary(Gt, Col "staff_id", Lit(Int 2))) ]
      "a union with a policed table", [ Union(Ref "staff"); Project [ "staff_id", "staff_id" ]; page n ]
      "a union with a mismatched table", [ Union(Ref "projects"); page n ]
      "an unmodelled column", [ Project [ "bogus", "bogus" ]; page n ] ]

type private Case =
    { Label: string
      Variant: string
      Model: ModelNode
      Subject: Subject
      Pipeline: Transform list }

let private sample (seed: int) (count: int) : Case list =
    let mutable r = Rng.ofSeed seed

    let pick (xs: 'a list) =
        let x, r' = Rng.choose xs r
        r <- r'
        x

    [ for _ in 1..count do
          let n = pick [ 5; 50; 400; 2000 ]
          let label, pipeline = pick (templates n)
          let variant, m = pick (variants @ [ "no limits", unlimited ])
          let subject = pick subjects

          { Label = label
            Variant = variant
            Model = m
            Subject = subject
            Pipeline = pipeline } ]
    // Past the draw, so the draw every other count was certified on is unchanged: an expression one
    // level past the ceiling, for each subject, which the laws hold to as to any other case (D35).
    @ [ for subject in subjects ->
            { Label = "an expression nested past the ceiling"
              Variant = "full"
              Model = model
              Subject = subject
              Pipeline =
                [ Filter(nested (ExprBounds.maxDepth + 1))
                  Project [ "staff_id", "staff_id" ]
                  page 5 ] } ]

let private admitCase (c: Case) =
    Policy.admit c.Model c.Subject (Ref "staff") c.Pipeline

/// Which rewrites an admission applied: the row policy at the source, after a join, and the floor.
let private rewritesOf (a: Admitted) : string list =
    a.Applied
    |> List.choose (fun r ->
        match r with
        | PolicyRule.RowPolicyApplied(t, _, _, _) when t = "staff" -> Some "row policy at the source"
        | PolicyRule.RowPolicyApplied _ -> Some "row policy after a join"
        | PolicyRule.GroupFloorApplied _ -> Some "group floor"
        | PolicyRule.ColumnsGranted _
        | PolicyRule.CostAdmitted _ -> None)

let private rewriteKinds =
    [ "row policy at the source"; "row policy after a join"; "group floor" ]

/// The laws over the sample. `tamper` rewrites an admitted pipeline before it is evaluated — the
/// identity for the laws as they stand, and a stripping of the row policy for their falsifier.
let private laws (tamper: Admitted -> Transform list) (seed: int) (count: int) : LawResult list =
    let codes = System.Collections.Generic.Dictionary<string, int>()
    let rewrites = System.Collections.Generic.Dictionary<string, int>()

    let bump (d: System.Collections.Generic.Dictionary<string, int>) k =
        d[k] <-
            (match d.TryGetValue k with
             | true, v -> v + 1
             | _ -> 1)

    let mutable total: string option = None
    let mutable pure': string option = None
    let mutable inModel: string option = None
    let mutable survives: string option = None
    let mutable lowers: string option = None
    let mutable floored: string option = None

    let note (slot: string option) (text: string) = if slot.IsNone then Some text else slot

    let cases = sample seed count

    cases
    |> List.iteri (fun i c ->
        let at =
            sprintf "seed=%d iter=%d (%s, %s, %s)" seed i c.Label c.Variant c.Subject.Principal

        match
            (try
                Ok(admitCase c)
             with ex ->
                 Error ex.Message)
        with
        | Error m -> total <- note total (sprintf "%s: admit threw %s" at m)
        | Ok verdict ->
            if admitCase c <> verdict then
                pure' <- note pure' (sprintf "%s: two admissions differ" at)

            match verdict with
            | Error r -> bump codes (Policy.code r)
            | Ok a ->
                rewritesOf a |> List.distinct |> List.iter (bump rewrites)

                match PipelineCheck.check c.Model (Ref "staff") a.Pipeline with
                | Error r ->
                    inModel <-
                        note inModel (sprintf "%s: the rewrite left the model: %s" at (PipelineCheck.describe r))
                | Ok _ -> ()

                let pipeline = tamper a

                // The floor is never dropped: for a subject who reads salaries only in aggregate,
                // every grouping that aggregates one is followed by a Filter at the floor on a
                // count of it. Decided here from the subject and the column, not from the rules.
                let aggregateOnly =
                    c.Subject.Grants |> List.exists (fun g -> g.Classification = "personal")
                    && not (
                        c.Subject.Grants
                        |> List.exists (fun g -> g.Classification = "personal" && g.Level = GrantLevel.RowLevel)
                    )

                if aggregateOnly then
                    let floor = a.Limits.MinGroupSize

                    for step, next in List.pairwise pipeline @ [ List.last pipeline, Limit(Slot.Lit 0, Slot.Lit 0) ] do
                        match step with
                        | GroupBy(_, aggs) when aggs |> List.exists (fun x -> x.Of = "salary") ->
                            let counted =
                                match next, floor with
                                | Filter(Binary(Ge, Col n, Lit(Int f))), Some floor ->
                                    f = floor
                                    && aggs |> List.exists (fun x -> x.Name = n && x.Fn = Count && x.Of = "salary")
                                | _ -> false

                            if not counted then
                                floored <-
                                    note floored (sprintf "%s: a salary grouping without its floor: %A" at pipeline)
                        | _ -> ()

                // The row policy survives: rows it excludes change nothing the pipeline answers.
                let over = eval tables (Ref "staff") pipeline
                let without = eval (permitted c.Model c.Subject tables) (Ref "staff") pipeline

                if over <> without then
                    survives <-
                        note
                            survives
                            (sprintf "%s: rows the row policy excludes changed the answer: %A vs %A" at over without)

                // The admitted pipeline lowers, carries the timeout, and the placement answers what
                // the admitted pipeline answers.
                match FoldSplit.lower a ReferenceDialect.dialect Bindings.none with
                | Error r -> lowers <- note lowers (sprintf "%s: refused whole: %s" at (Refusal.describe r))
                | Ok l ->
                    if l.Statement.TimeoutSeconds <> Some a.TimeoutSeconds then
                        lowers <- note lowers (sprintf "%s: the statement carries %A" at l.Statement.TimeoutSeconds)

                    let case: PlacementCase =
                        { Model = c.Model
                          Source = Ref "staff"
                          Pipeline = a.Pipeline
                          Operands = []
                          Bindings = Bindings.none
                          Tables = tables }

                    match PlacementLaws.placed ReferenceDialect.execute case l with
                    | PlacementLaws.Answered answer when answer = eval tables (Ref "staff") a.Pipeline -> ()
                    | other -> lowers <- note lowers (sprintf "%s: the placement answered %A" at other))

    let counts (d: System.Collections.Generic.Dictionary<string, int>) keys =
        keys
        |> List.map (fun k ->
            k,
            (match d.TryGetValue k with
             | true, v -> v
             | _ -> 0))

    let law name (slot: string option) =
        LawResult.subject "PolicyLaws" name (List.length cases) slot

    [ law "admission is total: it never throws" total
      law "admission is pure: admitting twice answers the same verdict" pure'
      law "every admitted pipeline, rewrites included, checks against the model" inModel
      law "a row policy survives every admitted pipeline: rows it excludes change nothing" survives
      law "an aggregate over an aggregate-only column is always followed by its floor" floored
      law "every admitted pipeline lowers, carries its timeout, and its placement answers the admitted pipeline" lowers
      SampleAdequacy.reached "PolicyLaws" "refusal" seed (counts codes Policy.codes)
      SampleAdequacy.reached "PolicyLaws" "rewrite" seed (counts rewrites rewriteKinds) ]

let private failed (results: LawResult list) =
    results |> List.filter (fun r -> not r.Passed)

let private census (title: string) (results: LawResult list) =
    printfn "%s: %d law(s), %d held" title (List.length results) (results |> List.filter _.Passed |> List.length)

    for r in results do
        printfn
            "  [%s] %s%s"
            (if r.Passed then "held" else "FAILED")
            r.Law
            (r.Counterexample |> Option.map (fun c -> " -- " + c) |> Option.defaultValue "")

// ---- the worked cases ----

let private admit (subject: Subject) (pipeline: Transform list) =
    Policy.admit model subject (Ref "staff") pipeline

let private refused (subject: Subject) (pipeline: Transform list) : PolicyRefusal =
    match admit subject pipeline with
    | Error r -> r
    | Ok a -> failwithf "admitted: %A" a.Pipeline

let private admitted (subject: Subject) (pipeline: Transform list) : Admitted =
    match admit subject pipeline with
    | Ok a -> a
    | Error r -> failwithf "refused: %s" (Policy.describe r)

let private staffCol (name: string) (cls: string) : ColumnRef =
    { Table = "staff"
      Column = name
      Classification = cls }

let private deptCol (table: string) : ColumnRef =
    { Table = table
      Column = "dept"
      Classification = "internal" }

/// Staff grouped on the department, the grouped operand the keyed cases join (Phase 40).
let private payroll: Operand =
    { Name = "payroll"
      Table = "staff"
      Pipeline = [ GroupBy([ "dept" ], [ agg "paid" Sum "salary"; agg "heads" Count "staff_id" ]) ] }

/// The keyed cases' re-aggregation: one row per region, the department counted.
let private keyedTail: Transform list =
    [ GroupBy([ "region" ], [ agg "depts" Count "dept" ]); page 5 ]

/// Departments joined on their key to their staff grouped on it, then re-aggregated to the region.
let private keyedSteps (before: Transform list) : Transform list =
    before
    @ [ Join(Ref "payroll", onDept, Inner)
        GroupBy([ "region" ], [ agg "paid" Sum "paid"; agg "depts" Count "dept" ])
        page 5 ]

let private keyedAdmit (subject: Subject) (steps: Transform list) =
    Policy.admitWithMode AdmitMode.RegisteredTemplate model subject [ payroll ] (Ref "depts") steps

/// A seeded clustering of the staff on their salary and id, one per department, answering `output`
/// (DECISIONS.md D23).
let private clustering (output: KMeansOutput) : Transform =
    KMeans
        { KMeansSpec.create [ "salary", Col "salary"; "staff_id", Col "staff_id" ] 2 7L with
            GroupBy = [ "dept" ]
            Output = output }

/// A seeded resampling of the staff, one per department, each region drawn whole, answering `output`
/// (D23).
let private resampling (output: BootstrapOutput) : Transform =
    Bootstrap
        { BootstrapSpec.create [ agg "pay" Mean "salary"; agg "heads" Count "staff_id" ] 20 7L with
            GroupBy = [ "dept" ]
            Cluster = Some "region"
            Level = Some 0.9
            Output = output }

/// The staff table's row policy as a northern subject's attributes bind it.
let private northOnly = Binary(Eq, Col "region", str "north")

/// What each check of an admitted pipeline applied: the columns granted, with their levels; the row
/// policies, by table, name and admitted step; the group floors; and the cost's rows, joins and keys.
let private granted (a: Admitted) : Set<ColumnRef * GrantLevel> =
    a.Applied
    |> List.collect (function
        | PolicyRule.ColumnsGranted cs -> cs
        | _ -> [])
    |> Set.ofList

let private policiesApplied (a: Admitted) =
    a.Applied
    |> List.choose (function
        | PolicyRule.RowPolicyApplied(t, p, at, _) -> Some(t, p, at)
        | _ -> None)

let private floorsApplied (a: Admitted) =
    a.Applied
    |> List.choose (function
        | PolicyRule.GroupFloorApplied(step, floor, cs) -> Some(step, floor, cs)
        | _ -> None)

let private costAdmitted (a: Admitted) =
    a.Applied
    |> List.pick (function
        | PolicyRule.CostAdmitted(rows, joins, keys, _) -> Some(rows, joins, keys)
        | _ -> None)

[<Tests>]
let tests =
    testList
        "policy"
        [ testCase "a seeded clustering passes for each table it answers, and each check says what it applied (D23)"
          <| fun _ ->
              for output in [ KMeansOutput.Assignments; KMeansOutput.Centres; KMeansOutput.Summary ] do
                  let a = admitted hr [ clustering output; page 5 ]
                  let label = sprintf "%A" output

                  // the grants: every column the clustering reads, its keys included, row by row; the
                  // assignments hand every input column on, the other tables only the keys and statistics
                  let read =
                      [ staffCol "dept" "internal"
                        staffCol "salary" "personal"
                        staffCol "staff_id" "public" ]

                  let returned =
                      match output with
                      | KMeansOutput.Assignments -> read @ [ staffCol "region" "public"; staffCol "email" "personal" ]
                      | KMeansOutput.Centres
                      | KMeansOutput.Summary -> read

                  Expect.equal (granted a) (returned |> List.map (fun c -> c, GrantLevel.RowLevel) |> Set.ofList) label
                  // the row policy: first, for the source, so the clustering sees only the subject's rows
                  Expect.equal (policiesApplied a) [ "staff", "own region", 1 ] label
                  // the group floor: none, since no aggregate-only column reaches a grouping
                  Expect.isEmpty (floorsApplied a) label
                  // the limits: the page's rows, no join, the clustering's one key
                  Expect.equal (costAdmitted a) (5, 0, 1) label
                  Expect.equal a.Pipeline (Filter northOnly :: [ clustering output; page 5 ]) label

          testCase "a seeded resampling passes for each table it answers, and each check says what it applied (D23)"
          <| fun _ ->
              for output in [ BootstrapOutput.Replicates; BootstrapOutput.Summary ] do
                  let a = admitted hr [ resampling output; page 5 ]
                  let label = sprintf "%A" output

                  let read =
                      [ staffCol "dept" "internal"
                        staffCol "region" "public"
                        staffCol "salary" "personal"
                        staffCol "staff_id" "public" ]

                  Expect.equal (granted a) (read |> List.map (fun c -> c, GrantLevel.RowLevel) |> Set.ofList) label
                  Expect.equal (policiesApplied a) [ "staff", "own region", 1 ] label
                  Expect.isEmpty (floorsApplied a) label
                  Expect.equal (costAdmitted a) (5, 0, 1) label

          testCase "neither step is an aggregate the floor governs: an aggregate-only or keyed input is refused (D23)"
          <| fun _ ->
              let salaryOnly = staffCol "salary" "personal"

              for output in [ KMeansOutput.Assignments; KMeansOutput.Centres; KMeansOutput.Summary ] do
                  Expect.equal
                      (refused analyst [ clustering output; page 5 ])
                      (PolicyRefusal.AggregateOnly(PolicySite.Step 1, salaryOnly, "a clustering's input"))
                      (sprintf "%A: an aggregate-only feature" output)

              for output in [ BootstrapOutput.Replicates; BootstrapOutput.Summary ] do
                  Expect.equal
                      (refused analyst [ resampling output; page 5 ])
                      (PolicyRefusal.AggregateOnly(PolicySite.Step 1, salaryOnly, "a resampling's input"))
                      (sprintf "%A: an aggregate-only aggregate input" output)

              // a keyed column may key a grouping, and may not key either step, as it may not key a fit
              let byDept =
                  KMeans
                      { KMeansSpec.create [ "staff_id", Col "staff_id" ] 2 7L with
                          GroupBy = [ "dept" ] }

              Expect.equal
                  (refused keyholder [ byDept; page 5 ])
                  (PolicyRefusal.KeyOnly(PolicySite.Step 1, deptCol "staff", "a clustering's input"))
                  "a keyed grouping key"

              Expect.equal
                  (refused outsider [ byDept; page 5 ])
                  (PolicyRefusal.ColumnNotGranted(PolicySite.Step 1, deptCol "staff", [ "public" ]))
                  "an ungranted grouping key"

              Expect.equal
                  (Policy.code (refused analyst [ clustering KMeansOutput.Summary; page 5 ]))
                  "DB-GRANT-AGGREGATE-ONLY"
                  "under the grant's own code"

          testCase "a clustering over floored aggregates reads what the floor already released (D23, Tier 1)"
          <| fun _ ->
              let a =
                  match
                      Policy.admitMode
                          AdmitMode.RegisteredTemplate
                          model
                          analyst
                          (Ref "staff")
                          [ GroupBy([ "dept" ], [ agg "pay" Mean "salary"; agg "heads" Count "staff_id" ])
                            KMeans(KMeansSpec.create [ "pay", Col "pay"; "heads", Col "heads" ] 2 7L)
                            page 5 ]
                  with
                  | Ok a -> a
                  | Error r -> failtestf "refused: %s" (Policy.describe r)

              Expect.equal (floorsApplied a) [ 1, 3, [ staffCol "salary" "personal" ] ] "the grouping is floored"

              Expect.contains
                  (granted a)
                  (staffCol "salary" "personal", GrantLevel.Aggregate)
                  "the salary is read in aggregate"

          testCase "the limits: a resampling may not follow the bounding Limit, a clustering may, and keys count (D23)"
          <| fun _ ->
              for output in [ BootstrapOutput.Replicates; BootstrapOutput.Summary ] do
                  Expect.equal
                      (refused hr [ page 5; resampling output ])
                      (PolicyRefusal.LimitMissing 500)
                      (sprintf "%A can outnumber the rows read" output)

              for output in [ KMeansOutput.Assignments; KMeansOutput.Centres; KMeansOutput.Summary ] do
                  Expect.equal
                      (costAdmitted (admitted hr [ page 5; clustering output ]))
                      (5, 0, 1)
                      (sprintf "%A returns no more rows than reach it" output)

              let wide =
                  KMeans
                      { KMeansSpec.create [ "salary", Col "salary" ] 2 7L with
                          GroupBy = [ "dept"; "region"; "staff_id" ] }

              Expect.equal
                  (refused hr [ wide; page 5 ])
                  (PolicyRefusal.TooManyGroupKeys(1, 3, Some 2))
                  "a clustering's keys count against the grouping-key cap"

          testCase
              "a count or a seed written as a param is admitted: the policy reads neither, the provider binds both (D23)"
          <| fun _ ->
              let kmeans =
                  KMeans
                      { KMeansSpec.create [ "salary", Col "salary" ] 2 7L with
                          K = Slot.Param "k"
                          Seed = Slot.Param "seed" }

              let bootstrap =
                  Bootstrap
                      { BootstrapSpec.create [ agg "pay" Mean "salary" ] 20 7L with
                          Replicates = Slot.Param "replicates"
                          Seed = Slot.Param "seed" }

              for step in [ kmeans; bootstrap ] do
                  let a = admitted hr [ step; page 5 ]
                  Expect.equal a.Pipeline [ Filter northOnly; step; page 5 ] "admitted with its params unbound"

                  let bound =
                      FoldSplit.bind
                          { Bindings.none with
                              Params = Map.ofList [ "k", Int 2; "seed", Int 7; "replicates", Int 20 ] }
                          a.Pipeline

                  match bound with
                  | [ _; KMeans spec; _ ] ->
                      Expect.equal (spec.K, spec.Seed) (Slot.Lit 2, Slot.Lit 7L) "the count and the seed bound"
                  | [ _; Bootstrap spec; _ ] ->
                      Expect.equal
                          (spec.Replicates, spec.Seed)
                          (Slot.Lit 20, Slot.Lit 7L)
                          "the count and the seed bound"
                  | other -> failtestf "bound as %A" other

          testCase "default-deny: a subject with no grants lowers nothing, whatever the pipeline"
          <| fun _ ->
              for label, pipeline in templates 5 @ [ "nothing at all", [] ] do
                  Expect.equal
                      (refused nobody pipeline)
                      (PolicyRefusal.NoGrants "nobody")
                      (sprintf "%s is refused" label)

          testCase "a fit is no aggregate: every column it reads is used row by row, and a coefficient carries them"
          <| fun _ ->
              let fit (output: FitOutput) =
                  Fit
                      { FitSpec.ols "salary" [ "staff_id", Col "staff_id" ] with
                          GroupBy = [ "dept" ]
                          Output = output }

              Expect.equal
                  (refused analyst [ fit FitOutput.Summary; page 5 ])
                  (PolicyRefusal.AggregateOnly(PolicySite.Step 1, staffCol "salary" "personal", "a model fit's input"))
                  "an aggregate-only response is not fitted"

              Expect.equal
                  (refused outsider [ fit FitOutput.Coefficients; page 5 ])
                  (PolicyRefusal.ColumnNotGranted(PolicySite.Step 1, staffCol "salary" "personal", [ "public" ]))
                  "an ungranted response is not fitted"

              admitted hr [ fit FitOutput.Coefficients; page 5 ] |> ignore

          testCase "a prediction reads its model's table: a policed one is refused, an unmodelled column is refused"
          <| fun _ ->
              let predict (source: string) (term: string) =
                  Predict(PredictSpec.ofTraining (FitSpec.ols "budget" [ term, Col term ]) (Ref source))

              match refused hr [ predict "depts" "dept"; page 5 ] with
              | PolicyRefusal.PolicyUnwrappable(1, "depts", _, _) -> ()
              | other -> failtestf "a policed model table is refused as %A" other

              match refused hr [ predict "projects" "dept"; page 5 ] with
              | PolicyRefusal.Pipeline(PipelineRefusal.UnknownColumn(1, "budget", _)) -> ()
              | other -> failtestf "a model column the table lacks is refused as %A" other

          testCase
              "a column read only inside a predicate is checked, and the refusal names column, classification and grants"
          <| fun _ ->
              let r =
                  refused
                      outsider
                      [ Filter(Binary(Eq, Col "dept", str "eng"))
                        Project [ "staff_id", "staff_id" ]
                        page 5 ]

              Expect.equal
                  r
                  (PolicyRefusal.ColumnNotGranted(PolicySite.Step 1, staffCol "dept" "internal", [ "public" ]))
                  "the predicate's read is refused"

              let said = Policy.describe r
              Expect.stringContains said "DB-GRANT-COLUMN" "names the rule"
              Expect.stringContains said "the subject's grants" "names the attribute read"
              Expect.stringContains said "a grant over 'internal'" "names what would satisfy it"

          testCase "a column that reaches the result unread is a read: a pipeline with no projection reads every column"
          <| fun _ ->
              match refused outsider [ page 5 ] with
              | PolicyRefusal.ColumnNotGranted(PolicySite.Result, c, _) ->
                  Expect.equal c.Classification "internal" "the first ungranted result column"
              | other -> failtestf "refused as %A" other

          testCase "a column read under another name is still that column: through a rename and through a join's suffix"
          <| fun _ ->
              Expect.equal
                  (refused outsider [ Project [ "salary", "pay" ]; page 5 ])
                  (PolicyRefusal.ColumnNotGranted(PolicySite.Step 1, staffCol "salary" "personal", [ "public" ]))
                  "the rename reads salary"

              let joined =
                  refused
                      analyst
                      [ Join(Ref "depts", onDept, Inner)
                        Derive("x", Col "staff_id")
                        Filter(Binary(Gt, Col "x", Lit(Int 0)))
                        Project [ "x", "x"; "salary", "s" ]
                        Filter(Binary(Gt, Col "s", Lit(dec 0)))
                        page 5 ]

              Expect.equal
                  joined
                  (PolicyRefusal.AggregateOnly(PolicySite.Step 5, staffCol "salary" "personal", "a filter predicate"))
                  "the renamed salary in a later predicate"

          testCase "an aggregate-only column selected row by row is refused unless the grant says row-level"
          <| fun _ ->
              Expect.equal
                  (refused analyst [ Project [ "staff_id", "staff_id"; "salary", "salary" ]; page 5 ])
                  (PolicyRefusal.AggregateOnly(PolicySite.Result, staffCol "salary" "personal", "a result column"))
                  "the analyst may not see a salary"

              let a =
                  admitted hr [ Project [ "staff_id", "staff_id"; "salary", "salary" ]; page 5 ]

              Expect.contains
                  a.Applied
                  (PolicyRule.ColumnsGranted
                      [ staffCol "staff_id" "public", GrantLevel.RowLevel
                        staffCol "salary" "personal", GrantLevel.RowLevel ])
                  "the row-level grant admits it, and says so"

          testCase "a grouping over an aggregate-only column gains a count and a Filter at the model's floor"
          <| fun _ ->
              let a =
                  admitted analyst [ GroupBy([ "dept" ], [ agg "avg" Mean "salary" ]); page 50 ]

              Expect.equal
                  a.Pipeline
                  [ Filter(Binary(Eq, Col "region", str "north"))
                    GroupBy([ "dept" ], [ agg "avg" Mean "salary"; agg "floor_count_1" Count "salary" ])
                    Filter(Binary(Ge, Col "floor_count_1", Lit(Int 3)))
                    Project [ "dept", "dept"; "avg", "avg" ]
                    page 50 ]
                  "the rewrite is a pipeline a reader can inspect"

              Expect.contains
                  a.Applied
                  (PolicyRule.GroupFloorApplied(1, 3, [ staffCol "salary" "personal" ]))
                  "the floor is among the rules applied"

              // north staff: eng 1,4,5,8,13 (5), ops 2,10,14 (3), sales 7 (1), legal 11 (1)
              match eval tables (Ref "staff") a.Pipeline with
              | Ok t ->
                  Expect.equal
                      (t.Columns |> List.head |> Sample.cells)
                      [ Str "eng"; Str "ops" ]
                      "groups smaller than the floor are gone"
              | Error e -> failtestf "%A" e

          testCase "the floor drops a group for too few contributors to an input, never for none (D21)"
          <| fun _ ->
              // north staff: eng 1,4,5,8,13 (5), ops 2,10,14 (3), sales 7 (1), legal 11 (1)
              let after (n: int) = Binary(Gt, Col "staff_id", Lit(Int n))

              let counting (withAll: bool) (copies: (string * ColExpr) list) =
                  [ for name, c in copies -> Derive(name, Case([ c, Col "salary" ], Lit Null)) ]
                  @ [ GroupBy(
                          [ "dept" ],
                          (if withAll then [ agg "all" Count "salary" ] else [])
                          @ [ for name, _ in copies -> agg name Mean name ]
                      )
                      page 50 ]

              let kept (m: ModelNode) (pipeline: Transform list) =
                  match Policy.admitMode AdmitMode.RegisteredTemplate m analyst (Ref "staff") pipeline with
                  | Error r -> failtestf "refused: %s" (Policy.describe r)
                  | Ok a ->
                      match eval tables (Ref "staff") a.Pipeline with
                      | Ok t -> t.Columns |> List.head |> Sample.cells |> List.sort
                      | Error e -> failtestf "%A" e

              let none = counting true [ "none", after 20 ]
              let late = counting true [ "late", after 9 ]
              let allNone = counting false [ "none", after 20; "never", after 30 ]

              // Under D29, at floor > 1, two distinct classified inputs in one GroupBy are refused
              // fail-closed by single-query differencing closure (even in Tier 1 RegisteredTemplate).
              for name, pipeline in [ "none", none; "late", late; "all none", allNone ] do
                  match Policy.admitMode AdmitMode.RegisteredTemplate model analyst (Ref "staff") pipeline with
                  | Error(PolicyRefusal.DifferencingRisk _) -> ()
                  | other -> failtestf "%s at floor 3: expected DifferencingRisk, got %A" name other

              // at a floor of 1 the floor drops nothing and no differencing floor is active
              let atOne = modelWith [ { fullLimit with MinGroupSize = Some 1 } ]
              let everyDept = [ Str "eng"; Str "legal"; Str "ops"; Str "sales" ]

              for name, pipeline in [ "none", none; "late", late; "all none", allNone ] do
                  Expect.equal (kept atOne pipeline) everyDept (name + ": every group at a floor of 1")

              // Under Phase 56 (D26), testing a Keyed column's value inside a Case condition in Derive is
              // refused outright at step 1 (KeyOnly), even before the group floor runs.
              let byValue =
                  [ Derive("legal_dept", Case([ Binary(Eq, Col "dept", str "legal"), Col "dept" ], Lit Null))
                    GroupBy([ "staff_id" ], [ agg "legal" Count "legal_dept" ])
                    page 50 ]

              Expect.equal
                  (Policy.admit model keyholder (Ref "staff") byValue)
                  (Error(
                      PolicyRefusal.KeyOnly(
                          PolicySite.Step 1,
                          staffCol "dept" "internal",
                          "a conditional expression in a derivation"
                      )
                  ))
                  "a Case condition comparing a keyed column in Derive is refused at step 1"

              // A zero over fewer rows than the floor is still dropped by D21.2 (single classified input,
              // admitted in Tier 1 RegisteredTemplate): one row per group, counting a copy of a keyed
              // department guarded by a row-level condition that never holds.
              let neverHeld =
                  [ Derive("none_dept", Case([ Binary(Gt, Col "staff_id", Lit(Int 100)), Col "dept" ], Lit Null))
                    GroupBy([ "staff_id" ], [ agg "none" Count "none_dept" ])
                    page 50 ]

              let groups (m: ModelNode) =
                  match Policy.admitMode AdmitMode.RegisteredTemplate m keyholder (Ref "staff") neverHeld with
                  | Error r -> failtestf "refused: %s" (Policy.describe r)
                  | Ok a ->
                      match eval tables (Ref "staff") a.Pipeline with
                      | Ok t -> Table.rowCount t
                      | Error e -> failtestf "%A" e

              Expect.equal (groups model) 0 "a one-row group is dropped for its zero at a floor of 3"
              Expect.equal (groups atOne) 10 "at a floor of 1 each north row is its own group"

          testCase "without a declared floor, an aggregate over an aggregate-only column is refused"
          <| fun _ ->
              let m = modelWith [ { fullLimit with MinGroupSize = None } ]

              Expect.equal
                  (Policy.admit m analyst (Ref "staff") [ GroupBy([ "dept" ], [ agg "avg" Mean "salary" ]); page 5 ])
                  (Error(PolicyRefusal.FloorUndeclared(1, staffCol "salary" "personal")))
                  "no floor, no aggregate"

          testCase "the row policy wraps the source, and a pipeline that filters it away cannot remove it"
          <| fun _ ->
              let escape =
                  [ Filter(Binary(Or, Binary(Ne, Col "region", str "north"), Lit(Bool true)))
                    Project [ "staff_id", "staff_id"; "region", "region" ]
                    page 50 ]

              let a = admitted analyst escape

              Expect.equal (List.head a.Pipeline) (Filter(Binary(Eq, Col "region", str "north"))) "the policy is first"
              Expect.equal a.Written escape "the written pipeline is kept beside it"

              match eval tables (Ref "staff") a.Pipeline with
              | Ok t ->
                  Expect.isTrue
                      (t.Columns |> List.item 1 |> Sample.cells |> List.forall ((=) (Str "north")))
                      "only the subject's region"
              | Error e -> failtestf "%A" e

          testCase "a joined table's row policy is applied right after an inner join, under the joined name"
          <| fun _ ->
              let a =
                  admitted
                      analyst
                      [ Join(Ref "depts", onDept, Inner)
                        Project [ "staff_id", "staff_id" ]
                        page 50 ]

              Expect.equal
                  (List.item 2 a.Pipeline)
                  (Filter(Binary(Eq, Col "region_right", str "north")))
                  "the department's policy follows the join"

              Expect.contains
                  a.Applied
                  (PolicyRule.RowPolicyApplied(
                      "depts",
                      "department region",
                      3,
                      Binary(Eq, Col "region_right", str "north")
                  ))
                  "and is recorded where it sits"

          testCase "a policed table brought in where no filter can follow is refused"
          <| fun _ ->
              for how in [ Left; Semi; Anti ] do
                  match
                      refused analyst [ Join(Ref "depts", onDept, how); Project [ "staff_id", "staff_id" ]; page 5 ]
                  with
                  | PolicyRefusal.PolicyUnwrappable(1, "depts", "department region", _) -> ()
                  | other -> failtestf "%A join refused as %A" how other

          testCase "a row policy reading an attribute the subject lacks is refused, naming the attribute"
          <| fun _ ->
              let r = refused stranger [ Project [ "staff_id", "staff_id" ]; page 5 ]
              Expect.equal r (PolicyRefusal.AttributeMissing("staff", "own region", "region", [])) "region is missing"
              Expect.stringContains (Policy.describe r) "the subject attribute 'region'" "the attribute read is named"

          testCase "cost limits: the final Limit, its ceiling, the join and grouping caps, each a named refusal"
          <| fun _ ->
              let ids = Project [ "staff_id", "staff_id" ]
              Expect.equal (refused hr [ ids ]) (PolicyRefusal.LimitMissing 500) "no limit"

              Expect.equal
                  (refused hr [ ids; page 501 ])
                  (PolicyRefusal.LimitAboveCeiling(2, 501, 500))
                  "the table's ceiling is tighter"

              Expect.equal
                  (refused hr [ ids; Limit(Slot.Param "n", Slot.Lit 0) ])
                  (PolicyRefusal.LimitUnbound(2, "n"))
                  "a bound count"

              Expect.equal
                  (refused hr [ page 5; Join(Ref "projects", onDept, Inner); ids ])
                  (PolicyRefusal.LimitMissing 500)
                  "a join after the limit can add rows"

              Expect.equal
                  (refused
                      hr
                      [ Join(Ref "projects", onDept, Inner)
                        Join(Ref "depts", onDept, Inner)
                        Join(Ref "projects", onDept, Semi)
                        ids
                        page 5 ])
                  (PolicyRefusal.TooManyJoins(3, Some 2))
                  "three joins"

              Expect.equal
                  (refused
                      hr
                      [ GroupBy([ "dept"; "region"; "staff_id" ], [ agg "n" Count "staff_id" ])
                        page 5 ])
                  (PolicyRefusal.TooManyGroupKeys(1, 3, Some 2))
                  "three keys"

              Expect.equal
                  (Policy.admit unlimited hr (Ref "staff") [ ids; page 5 ])
                  (Error(PolicyRefusal.RowCeilingUndeclared [ "staff" ]))
                  "no ceiling anywhere"

          testCase "the verdict carries the rewritten pipeline and every rule applied, and the statement its timeout"
          <| fun _ ->
              let a = admitted analyst [ Project [ "staff_id", "staff_id" ]; page 20 ]

              Expect.equal
                  a.Applied
                  [ PolicyRule.ColumnsGranted [ staffCol "staff_id" "public", GrantLevel.RowLevel ]
                    PolicyRule.RowPolicyApplied("staff", "own region", 1, Binary(Eq, Col "region", str "north"))
                    PolicyRule.CostAdmitted(
                        20,
                        0,
                        0,
                        { MaxRows = 500
                          MaxJoins = Some 2
                          MaxGroupKeys = Some 2
                          MinGroupSize = Some 3
                          TimeoutSeconds = 30 }
                    ) ]
                  "the rules, in the order applied"

              match FoldSplit.lower a ReferenceDialect.dialect Bindings.none with
              | Ok l -> Expect.equal l.Statement.TimeoutSeconds (Some 30) "the timeout rides the statement"
              | Error r -> failtestf "%s" (Refusal.describe r)

          testCase "every refusal names its rule, the subject attribute it read and what would satisfy it"
          <| fun _ ->
              let all =
                  sample seed iterations
                  |> List.choose (fun c ->
                      match admitCase c with
                      | Error r -> Some r
                      | Ok _ -> None)

              for r in all do
                  let said = Policy.describe r
                  Expect.stringStarts said (Policy.code r) "the rule first"
                  Expect.stringContains said (Policy.attributeRead r) "the attribute read"
                  Expect.stringContains said (Policy.remedy r) "what would satisfy it"
                  let payload = Policy.remedyPayload r
                  Expect.equal payload.Code (Policy.code r) "structured remedy carries policy code"
                  Expect.equal payload.Summary (Policy.remedy r) "structured remedy matches prose summary"

                  match RefusalRemedy.toJson payload with
                  | JObj _ -> ()
                  | other -> failtestf "expected JObj for structured remedy, got %A" other

          testCase "structured remedies cover pipeline and lowering refusals"
          <| fun _ ->
              let pipeRem =
                  PipelineCheck.remedy (PipelineRefusal.UnknownColumn(1, "missing", [ "a"; "b" ]))

              Expect.equal pipeRem.Code "FDB-PIPE-UNKNOWN-COLUMN" "pipeline refusal code"
              Expect.equal pipeRem.Action (RemedyAction.ChooseFrom("column", [ "a"; "b" ])) "pipeline chooseFrom"

              let lowRem = Refusal.remedy (Refusal.UnboundParam(2, "p_min"))
              Expect.equal lowRem.Code "unboundParam" "lowering refusal tag"
              Expect.equal lowRem.Action (RemedyAction.BindParameter "p_min") "lowering bindParameter"

              match RefusalRemedy.toJson lowRem with
              | JObj _ -> ()
              | other -> failtestf "expected JObj for lowering remedy, got %A" other

          testCase
              "a grouped operand is admitted as a pipeline over its table: its grants, its row policy before its grouping, its floor, one join"
          <| fun _ ->
              // Departments left-joined to their staff grouped on the department (DECISIONS.md D16).
              let payroll: Operand =
                  { Name = "payroll"
                    Table = "staff"
                    Pipeline = [ GroupBy([ "dept" ], [ agg "paid" Sum "salary"; agg "heads" Count "staff_id" ]) ] }

              let ownRegion = Filter(Binary(Eq, Col "region", str "north"))

              match
                  Policy.admitWith
                      model
                      analyst
                      [ payroll ]
                      (Ref "depts")
                      [ Join(Ref "payroll", onDept, Left); page 50 ]
              with
              | Error r -> failtestf "refused: %s" (Policy.describe r)
              | Ok a ->
                  Expect.equal
                      (a.Operands |> List.map _.Pipeline)
                      [ [ ownRegion
                          GroupBy(
                              [ "dept" ],
                              [ agg "paid" Sum "salary"
                                agg "heads" Count "staff_id"
                                agg "floor_count_1" Count "salary" ]
                          )
                          Filter(Binary(Ge, Col "floor_count_1", Lit(Int 3)))
                          Project [ "dept", "dept"; "paid", "paid"; "heads", "heads" ] ] ]
                      "the operand's table policy comes first, before its grouping, and the grouping is floored"

                  Expect.contains
                      a.Applied
                      (PolicyRule.RowPolicyApplied("staff", "own region", 2, Binary(Eq, Col "region", str "north")))
                      "recorded at the admitted step of the join that brings the operand in"

                  Expect.contains
                      a.Applied
                      (PolicyRule.GroupFloorApplied(1, 3, [ staffCol "salary" "personal" ]))
                      "the operand's floor, at the written step of its join"

                  Expect.isTrue
                      (a.Applied
                       |> List.exists (fun r ->
                           match r with
                           | PolicyRule.CostAdmitted(_, 1, _, _) -> true
                           | _ -> false))
                      "the operand's join counts once against the join cap"

                  match FoldSplit.lower a ReferenceDialect.dialect Bindings.none with
                  | Error r -> failtestf "no statement: %s" (Refusal.describe r)
                  | Ok l ->
                      let operandPlan = l.Split.Operands |> List.exactlyOne
                      let planned = operandPlan.Plan.Planned

                      Expect.isLessThan
                          (planned |> List.findIndex (fun t -> t = ownRegion))
                          (planned
                           |> List.findIndex (fun t ->
                               match t with
                               | GroupBy _ -> true
                               | _ -> false))
                          "explain shows the policy inside the operand, before its grouping"

                      Expect.stringContains
                          (FoldSplit.describe l.Split |> String.concat "\n")
                          "joins the grouped operand 'payroll' as a derived table"
                          "describe names the operand join"

                      Expect.equal
                          (l.Split.Boundary |> Option.map Refusal.tag)
                          (Some "unorderedLimit")
                          "everything before the bounding limit lowers, the operand with its join"

                      let case: PlacementCase =
                          { Model = model
                            Source = Ref "depts"
                            Pipeline = a.Pipeline
                            Operands = a.Operands
                            Bindings = Bindings.none
                            Tables = tables }

                      let expected =
                          resolveIn tables "depts"
                          |> Result.bind (
                              DataFrame.evalPipelineWithInEnv
                                  (Operand.resolver Map.empty a.Operands (resolveIn tables))
                                  Map.empty
                                  a.Pipeline
                          )

                      match PlacementLaws.placed ReferenceDialect.execute case l with
                      | PlacementLaws.Answered answer -> Expect.equal answer expected "the placement is the reference's"
                      | other -> failtestf "the placement answered %A" other

          testCase "a grouped operand is refused by the rule it breaks, at the step of the join that brings it in"
          <| fun _ ->
              let op (name: string) (table: string) (steps: Transform list) : Operand =
                  { Name = name
                    Table = table
                    Pipeline = steps }

              let byDept = GroupBy([ "dept" ], [ agg "heads" Count "staff_id" ])

              let refusedWith (m: ModelNode) (subject: Subject) (o: Operand) (steps: Transform list) =
                  match Policy.admitWith m subject [ o ] (Ref "depts") (steps @ [ page 5 ]) with
                  | Error r -> r
                  | Ok _ -> failtestf "%s was admitted" o.Name

              let joined (o: Operand) = [ Join(Ref o.Name, onDept, Left) ]

              let clerk: Subject =
                  { analyst with
                      Principal = "clerk"
                      Grants = [ grant "public" GrantLevel.RowLevel; grant "internal" GrantLevel.RowLevel ] }

              Expect.equal
                  (refusedWith
                      model
                      clerk
                      (op "paid" "staff" [ GroupBy([ "dept" ], [ agg "paid" Sum "salary" ]) ])
                      (joined (op "paid" "" [])))
                  (PolicyRefusal.ColumnNotGranted(
                      PolicySite.Step 1,
                      staffCol "salary" "personal",
                      [ "public"; "internal" ]
                  ))
                  "a column the operand reads must be granted"

              Expect.equal
                  (refusedWith
                      model
                      analyst
                      (op "mailed" "staff" [ Filter(Binary(Eq, Col "email", str "x")); byDept ])
                      (joined (op "mailed" "" [])))
                  (PolicyRefusal.AggregateOnly(PolicySite.Step 1, staffCol "email" "personal", "a filter predicate"))
                  "an aggregate-only column is admitted only inside the operand's aggregates"

              Expect.equal
                  (refusedWith
                      (modelWith [ { fullLimit with MinGroupSize = None } ])
                      analyst
                      (op "paid" "staff" [ GroupBy([ "dept" ], [ agg "paid" Sum "salary" ]) ])
                      (joined (op "paid" "" [])))
                  (PolicyRefusal.FloorUndeclared(1, staffCol "salary" "personal"))
                  "no floor, no aggregate, inside an operand as outside"

              let pipelineRefusal (o: Operand) (steps: Transform list) =
                  match refusedWith model hr o steps with
                  | PolicyRefusal.Pipeline p -> p
                  | other -> failtestf "%s refused as %A" o.Name other

              match pipelineRefusal (op "heads" "staff" [ byDept ]) [ Union(Ref "heads") ] with
              | PipelineRefusal.OperandMisused(1, "heads", why) -> Expect.stringContains why "only a join" "a union"
              | other -> failtestf "%A" other

              match pipelineRefusal (op "projects" "staff" [ byDept ]) (joined (op "projects" "" [])) with
              | PipelineRefusal.OperandMisused(1, "projects", why) -> Expect.stringContains why "table" "a table's name"
              | other -> failtestf "%A" other

              match
                  pipelineRefusal
                      (op "wide" "staff" [ Join(Ref "projects", onDept, Inner); byDept ])
                      (joined (op "wide" "" []))
              with
              | PipelineRefusal.OperandMisused(1, "wide", why) -> Expect.stringContains why "second source" "one table"
              | other -> failtestf "%A" other

              match pipelineRefusal (op "lost" "nowhere" [ byDept ]) (joined (op "lost" "" [])) with
              | PipelineRefusal.Operand("lost", PipelineRefusal.UnknownTable(0, "nowhere", _)) -> ()
              | other -> failtestf "%A" other

              match
                  pipelineRefusal
                      (op "heads" "staff" [ GroupBy([ "dept" ], [ agg "heads" Count "nope" ]) ])
                      (joined (op "heads" "" []))
              with
              | PipelineRefusal.Operand("heads", PipelineRefusal.UnknownColumn(1, "nope", _)) -> ()
              | other -> failtestf "%A" other

              match
                  pipelineRefusal
                      (op "regional" "staff" [ GroupBy([ "region" ], [ agg "heads" Count "staff_id" ]) ])
                      [ Join(Ref "regional", [ "region", "region" ], Left) ]
              with
              | PipelineRefusal.UnrelatedJoin(1, "regional", _, _) -> ()
              | other -> failtestf "%A" other

              // A key renamed inside the operand is followed to the relation's column.
              match
                  Policy.admitWith
                      model
                      hr
                      [ op
                            "units"
                            "staff"
                            [ Project [ "dept", "unit"; "staff_id", "staff_id" ]
                              GroupBy([ "unit" ], [ agg "heads" Count "staff_id" ]) ] ]
                      (Ref "depts")
                      [ Join(Ref "units", [ "dept", "unit" ], Left); page 5 ]
              with
              | Ok _ -> ()
              | Error r -> failtestf "a renamed key was refused: %s" (Policy.describe r)

          testCase "the policy laws hold over the sample, with every refusal and every rewrite reached"
          <| fun _ ->
              let results = laws (fun a -> a.Pipeline) seed iterations
              census "PolicyLaws" results
              Expect.isEmpty (failed results) "every policy law holds"

          testCase "the row-policy law goes red when the policy is stripped (its falsifier)"
          <| fun _ ->
              let stripped (a: Admitted) =
                  let heads =
                      a.Applied
                      |> List.filter (fun r ->
                          match r with
                          | PolicyRule.RowPolicyApplied(t, _, _, _) -> t = "staff"
                          | PolicyRule.ColumnsGranted _
                          | PolicyRule.GroupFloorApplied _
                          | PolicyRule.CostAdmitted _ -> false)
                      |> List.length

                  List.skip heads a.Pipeline

              let results = laws stripped seed iterations

              let survival =
                  results |> List.find (fun r -> r.Law.StartsWith "a row policy survives")

              Expect.isFalse survival.Passed "a stripped policy is caught"

          testCase "the floor law goes red when the floor filter is stripped (its falsifier)"
          <| fun _ ->
              let stripped (a: Admitted) =
                  a.Pipeline
                  |> List.filter (fun s ->
                      match s with
                      | Filter(Binary(Ge, Col n, _)) -> not (n.StartsWith "floor_count")
                      | _ -> true)

              let results = laws stripped seed iterations

              let floor =
                  results
                  |> List.find (fun r -> r.Law.StartsWith "an aggregate over an aggregate-only")

              Expect.isFalse floor.Passed "a stripped floor is caught"

          // ---- the keyed level (Phase 40, DECISIONS.md D18) ----

          testCase
              "a keyed grant admits a grouping and a join keyed on the column, re-aggregated to a grain without it; an aggregate grant refuses it"
          <| fun _ ->
              let a =
                  match keyedAdmit keyholder (keyedSteps []) with
                  | Ok a -> a
                  | Error r -> failtestf "refused: %s" (Policy.describe r)

              let granted =
                  a.Applied
                  |> List.collect (fun r ->
                      match r with
                      | PolicyRule.ColumnsGranted cs -> cs
                      | _ -> [])

              Expect.contains granted (deptCol "depts", GrantLevel.Keyed) "the join key, at the keyed level"
              Expect.contains granted (deptCol "staff", GrantLevel.Keyed) "the operand's grouping key, too"

              // the re-aggregation counts the key, so ruling 5's floor holds over it as over a salary
              Expect.isTrue
                  (a.Applied
                   |> List.exists (fun r ->
                       match r with
                       | PolicyRule.GroupFloorApplied(2, 3, cs) -> List.contains (deptCol "depts") cs
                       | _ -> false))
                  "the keyed column's count is floored"

              let aggregator =
                  { keyholder with
                      Principal = "aggregator"
                      Grants =
                          [ grant "public" GrantLevel.RowLevel
                            grant "internal" GrantLevel.Aggregate
                            grant "personal" GrantLevel.Aggregate ] }

              match keyedAdmit aggregator (keyedSteps []) with
              | Error r ->
                  Expect.equal
                      r
                      (PolicyRefusal.AggregateOnly(PolicySite.Step 1, deptCol "staff", "a grouping key"))
                      "refused by name under the aggregate grant, inside the operand"

                  Expect.equal (Policy.code r) "DB-GRANT-AGGREGATE-ONLY" "its code"
              | Ok _ -> failtest "admitted under an aggregate grant"

          testCase
              "the key in the result is refused under any name, through any derivation, naming the result column and the model column"
          <| fun _ ->
              let inResult (steps: Transform list) =
                  match keyedAdmit keyholder steps with
                  | Error r -> r
                  | Ok a -> failtestf "admitted: %A" a.Pipeline

              Expect.equal
                  (inResult
                      [ Join(Ref "payroll", onDept, Inner)
                        Project [ "dept", "dept"; "paid", "paid" ]
                        page 5 ])
                  (PolicyRefusal.KeyInResult("dept", deptCol "depts"))
                  "the key itself"

              Expect.equal
                  (inResult
                      [ Join(Ref "payroll", onDept, Inner)
                        Project [ "dept", "d"; "paid", "paid" ]
                        page 5 ])
                  (PolicyRefusal.KeyInResult("d", deptCol "depts"))
                  "the key renamed"

              Expect.equal
                  (inResult
                      [ Join(Ref "payroll", onDept, Inner)
                        Derive("tag", ApplyFn(Upper, [ Col "dept_right" ]))
                        Project [ "tag", "tag"; "paid", "paid" ]
                        page 5 ])
                  (PolicyRefusal.KeyInResult("tag", deptCol "staff"))
                  "the operand's key, derived"

              Expect.equal
                  (inResult
                      [ Join(Ref "payroll", onDept, Inner)
                        Derive("tag", Coalesce [ Col "dept_right"; str "none" ])
                        Project [ "tag", "tag"; "paid", "paid" ]
                        page 5 ])
                  (PolicyRefusal.KeyOnly(PolicySite.Step 2, deptCol "staff", "a conditional expression in a derivation"))
                  "coalescing the operand's key is refused at the derivation itself"

              let r =
                  inResult [ Join(Ref "payroll", onDept, Inner); Project [ "dept", "d" ]; page 5 ]

              Expect.equal (Policy.code r) "DB-GRANT-KEY-IN-RESULT" "its code"
              Expect.stringContains (Policy.describe r) "result column 'd'" "the result column, named"
              Expect.stringContains (Policy.describe r) "'depts.dept'" "the model column, named"

          testCase "a keyed column is refused in every use but a key or an aggregate's input, by name"
          <| fun _ ->
              let refusedAs (steps: Transform list) (usage: string) =
                  Expect.equal
                      (match keyedAdmit keyholder (steps @ keyedTail) with
                       | Error r -> r
                       | Ok a -> failtestf "admitted: %A" a.Pipeline)
                      (PolicyRefusal.KeyOnly(PolicySite.Step 1, deptCol "depts", usage))
                      usage

              refusedAs [ Filter(Binary(Eq, Col "dept", str "eng")) ] "a filter predicate"
              refusedAs [ Sort [ Slot.Lit "dept", Asc ] ] "a sort key"
              refusedAs [ Distinct ] "part of a row compared whole"

              for fn in [ First; Last ] do
                  Expect.equal
                      (match keyedAdmit keyholder [ GroupBy([ "region" ], [ agg "f" fn "dept" ]); page 5 ] with
                       | Error r -> r
                       | Ok a -> failtestf "admitted: %A" a.Pipeline)
                      (PolicyRefusal.KeyOnly(
                          PolicySite.Step 1,
                          deptCol "depts",
                          "the first or last value of a group, one row's value"
                      ))
                      (sprintf "%A" fn)

              Expect.equal
                  (Policy.code (PolicyRefusal.KeyOnly(PolicySite.Step 1, deptCol "depts", "x")))
                  "DB-GRANT-KEY-ONLY"
                  "its code"

          testCase "a key's Min, Max or Median is a key: it may key a grouping and never reaches the result"
          <| fun _ ->
              for fn in [ Min; Max; Median ] do
                  match keyedAdmit keyholder [ GroupBy([ "region" ], [ agg "m" fn "dept" ]); page 5 ] with
                  | Error r ->
                      Expect.equal r (PolicyRefusal.KeyInResult("m", deptCol "depts")) (sprintf "%A returned" fn)
                  | Ok _ -> failtestf "%A of a key returned" fn

                  match
                      keyedAdmit
                          keyholder
                          [ GroupBy([ "region" ], [ agg "m" fn "dept" ])
                            GroupBy([], [ agg "n" CountDistinct "m" ])
                            page 5 ]
                  with
                  | Ok _ -> ()
                  | Error r -> failtestf "%A counted: %s" fn (Policy.describe r)

              // the other aggregates answer no group member: they leave, floored, as under Aggregate
              for fn in [ Count; CountDistinct; Sum; Mean; StdDev ] do
                  match keyedAdmit keyholder [ GroupBy([ "region" ], [ agg "a" fn "budget" ]); page 5 ] with
                  | Ok _ -> ()
                  | Error r -> failtestf "%A: %s" fn (Policy.describe r)

          testCase "a result still at the key's grain is refused: a grouping or join keyed on it is re-grouped first"
          <| fun _ ->
              let grain (steps: Transform list) =
                  match keyedAdmit keyholder (steps @ [ page 5 ]) with
                  | Error r -> r
                  | Ok a -> failtestf "admitted: %A" a.Pipeline

              Expect.equal
                  (grain [ GroupBy([ "dept" ], [ agg "b" Sum "budget" ]); Project [ "b", "b" ] ])
                  (PolicyRefusal.KeyGrain(deptCol "depts"))
                  "one row per department, the department withheld"

              Expect.equal
                  (grain [ Join(Ref "payroll", onDept, Inner); Project [ "paid", "paid" ] ])
                  (PolicyRefusal.KeyGrain(deptCol "depts"))
                  "a join keyed on it"

              Expect.equal
                  (grain [ Join(Ref "payroll", onDept, Semi); Project [ "region", "region" ] ])
                  (PolicyRefusal.KeyGrain(deptCol "depts"))
                  "a semi join keyed on it, a membership test on the key"

              Expect.equal
                  (grain
                      [ Join(Ref "payroll", onDept, Inner)
                        GroupBy([ "region"; "dept" ], [ agg "p" Sum "paid" ])
                        Project [ "region", "region"; "p", "p" ] ])
                  (PolicyRefusal.KeyGrain(deptCol "depts"))
                  "a regrouping still keyed on it"

              Expect.equal (Policy.code (PolicyRefusal.KeyGrain(deptCol "depts"))) "DB-GRANT-KEY-GRAIN" "its code"

              // a grouping that is not keyed on it clears the grain
              match keyedAdmit keyholder (keyedSteps []) with
              | Ok _ -> ()
              | Error r -> failtestf "refused: %s" (Policy.describe r)

          testCase
              "a keyed column's presence may be tested in a filter or a case's condition, and the test is not the key"
          <| fun _ ->
              let admitted (label: string) (steps: Transform list) =
                  match keyedAdmit keyholder steps with
                  | Ok a ->
                      let granted =
                          a.Applied
                          |> List.collect (function
                              | PolicyRule.ColumnsGranted cs -> cs
                              | _ -> [])

                      Expect.contains granted (deptCol "depts", GrantLevel.Keyed) (label + ": at the keyed level")
                  | Error r -> failtestf "%s: %s" label (Policy.describe r)

              let blank = str ""
              let dept = Col "dept"

              // the closed set (D20.1), each as a filter predicate
              for label, test in
                  [ "a null test", IsNull dept
                    "its negation", Not(IsNull dept)
                    "equal to the empty text", Binary(Eq, dept, blank)
                    "unequal to the empty text, written the other way round", Binary(Ne, blank, dept)
                    "its coalesce with the empty text, against the empty text",
                    Binary(Ne, Coalesce [ dept; blank ], blank)
                    "beside a predicate on another column",
                    Binary(And, Not(IsNull dept), Binary(Eq, Col "region", str "north")) ] do
                  admitted label (Filter test :: keyedTail)

              // a label chosen by a presence test may be grouped on, sorted by and returned
              let label = Derive("staffed", Case([ IsNull dept, str "no" ], str "yes"))

              admitted
                  "a label grouped on and sorted by"
                  [ label
                    GroupBy([ "staffed" ], [ agg "total" Sum "budget" ])
                    Sort [ Slot.Lit "staffed", Asc ]
                    page 5 ]

              admitted
                  "a label returned row by row"
                  [ label; Project [ "region", "region"; "staffed", "staffed" ]; page 5 ]

              admitted
                  "a condition mixing a presence test with another column"
                  [ Derive(
                        "band",
                        Case([ Binary(And, Not(IsNull dept), Binary(Eq, Col "region", str "north")), str "a" ], str "b")
                    )
                    Project [ "band", "band" ]
                    page 5 ]

              // the joined side's key, carried unchanged into the rows, is tested the same way
              admitted
                  "the joined side's key"
                  [ Join(Ref "payroll", onDept, Left)
                    Derive("paid_band", Case([ IsNull(Col "dept_right"), str "unpaid" ], str "paid"))
                    GroupBy([ "paid_band" ], [ agg "depts" Count "dept" ])
                    Sort [ Slot.Lit "paid_band", Asc ]
                    page 5 ]

          testCase "every other way of reading a keyed column through a test is refused by name"
          <| fun _ ->
              let refusal (steps: Transform list) =
                  match keyedAdmit keyholder steps with
                  | Error r -> r
                  | Ok a -> failtestf "admitted: %A" a.Pipeline

              let keyOnlyAt (step: int) (usage: string) =
                  PolicyRefusal.KeyOnly(PolicySite.Step step, deptCol "depts", usage)

              let blank = str ""
              let dept = Col "dept"

              // what a test reveals beyond present or absent stays a predicate on the key (D20.1)
              for label, test in
                  [ "equal to a non-empty literal", Binary(Eq, dept, str "eng")
                    "unequal to a non-empty literal", Binary(Ne, dept, str "eng")
                    "its coalesce compared with a non-empty literal", Binary(Eq, Coalesce [ dept; blank ], str "eng")
                    "its coalesce with another value", Binary(Eq, Coalesce [ dept; str "eng" ], blank)
                    "its coalesce with another column", Binary(Eq, Coalesce [ dept; Col "region" ], blank)
                    "a parameter", Binary(Eq, dept, Param "dept")
                    "an ordering against the empty text", Binary(Gt, dept, blank)
                    "a pattern", Binary(StartsWith, dept, str "e")
                    "a length", Binary(Eq, ApplyFn(Length, [ dept ]), Lit(Int 0))
                    "a membership", InList(dept, [ blank ])
                    "a null test of an expression over it", IsNull(ApplyFn(Upper, [ dept ]))
                    "a presence test of a case that answers the key",
                    Binary(Eq, Case([ IsNull dept, blank ], dept), blank) ] do
                  Expect.equal (refusal (Filter test :: keyedTail)) (keyOnlyAt 1 "a filter predicate") label

              // two keys compared outside a join
              Expect.equal
                  (refusal
                      [ Join(Ref "payroll", onDept, Inner)
                        Filter(Binary(Eq, dept, Col "dept_right"))
                        GroupBy([ "region" ], [ agg "depts" Count "dept" ])
                        page 5 ])
                  (keyOnlyAt 2 "a filter predicate")
                  "two keys compared outside a join"

              // a derivation's nulls are its own: a presence test of a derived name is a test of what it read;
              // and a conditional derivation testing the key is now refused even earlier, at step 1 (D26)
              Expect.equal
                  (refusal (Derive("d", dept) :: Filter(IsNull(Col "d")) :: keyedTail))
                  (keyOnlyAt 2 "a filter predicate")
                  "an identity derivation"

              Expect.equal
                  (refusal (
                      Derive("d", Case([ Binary(Eq, dept, str "eng"), Lit Null ], str "x"))
                      :: Filter(IsNull(Col "d"))
                      :: keyedTail
                  ))
                  (keyOnlyAt 1 "a conditional expression in a derivation")
                  "a derivation null exactly when the key is one value"

              // a pick of the key is the key (D18.4), and its presence is not tested this way
              Expect.equal
                  (refusal
                      [ GroupBy([ "region" ], [ agg "m" Max "dept" ])
                        Filter(IsNull(Col "m"))
                        GroupBy([], [ agg "n" Count "region" ])
                        page 5 ])
                  (keyOnlyAt 2 "a filter predicate")
                  "the presence of a key's pick"

              // the bit is not the key, and the branches still are: non-exposing derivations carrying the key
              // are refused at Result, while conditional/coalesce/predicate derivations over the key are refused
              // even earlier at step 1 (D26)
              let returned (derived: ColExpr) =
                  refusal [ Derive("x", derived); Project [ "region", "region"; "x", "x" ]; page 5 ]

              for label, derived in
                  [ "a null-guarded case whose branch answers the key",
                    Case([ Binary(Eq, Col "region", str "north"), dept ], Lit Null)
                    "an upper-cased copy of the key", ApplyFn(Upper, [ dept ]) ] do
                  Expect.equal (returned derived) (PolicyRefusal.KeyInResult("x", deptCol "depts")) label

              for label, derived, usage in
                  [ "a case whose branch answers the key with non-null fallback",
                    Case([ IsNull dept, str "none" ], dept),
                    "a conditional expression in a derivation"
                    "a case answering the key when it is present with non-null fallback",
                    Case([ Not(IsNull dept), dept ], str "none"),
                    "a conditional expression in a derivation"
                    "the key's coalesce", Coalesce [ dept; blank ], "a conditional expression in a derivation"
                    "a null test outside a condition", IsNull dept, "a predicate in a derivation"
                    "a case on a non-presence condition",
                    Case([ Binary(Eq, dept, str "eng"), str "a" ], str "b"),
                    "a conditional expression in a derivation" ] do
                  Expect.equal (returned derived) (keyOnlyAt 1 usage) label

              // and sorting by a derived copy of the key sorts by the key
              Expect.equal
                  (refusal
                      [ Derive("x", Case([ Binary(Eq, Col "region", str "north"), dept ], Lit Null))
                        Sort [ Slot.Lit "x", Asc ]
                        GroupBy([ "region" ], [ agg "n" Count "x" ])
                        page 5 ])
                  (keyOnlyAt 2 "a sort key")
                  "a sort by a branch that answers the key"

              // a presence filter does not reset a grain (D18.3)
              Expect.equal
                  (refusal
                      [ GroupBy([ "dept" ], [ agg "b" Sum "budget" ])
                        Filter(Not(IsNull dept))
                        Project [ "b", "b" ]
                        page 5 ])
                  (PolicyRefusal.KeyGrain(deptCol "depts"))
                  "the key's grain, filtered on presence"

          testCase
              "under an aggregate grant a presence test is refused as it was, and conditional Derive is refused at step 1 (D26)"
          <| fun _ ->
              let aggregator =
                  { keyholder with
                      Principal = "aggregator"
                      Grants =
                          [ grant "public" GrantLevel.RowLevel
                            grant "internal" GrantLevel.Aggregate
                            grant "personal" GrantLevel.Aggregate ] }

              let refusal (steps: Transform list) =
                  match keyedAdmit aggregator steps with
                  | Error r -> r
                  | Ok a -> failtestf "admitted: %A" a.Pipeline

              Expect.equal
                  (refusal
                      [ Filter(Not(IsNull(Col "dept")))
                        GroupBy([ "region" ], [ agg "n" Count "dept" ])
                        page 5 ])
                  (PolicyRefusal.AggregateOnly(PolicySite.Step 1, deptCol "depts", "a filter predicate"))
                  "a presence filter"

              Expect.equal
                  (refusal
                      [ Derive("staffed", Case([ IsNull(Col "dept"), str "no" ], str "yes"))
                        Project [ "staffed", "staffed" ]
                        page 5 ])
                  (PolicyRefusal.AggregateOnly(
                      PolicySite.Step 1,
                      deptCol "depts",
                      "a conditional expression in a derivation"
                  ))
                  "a label chosen by a presence test is refused at step 1 under Aggregate"

              // under Aggregate, testing presence in a Case condition even before GroupBy is refused at step 1 (D26)
              Expect.equal
                  (refusal
                      [ Derive("staffed", Case([ IsNull(Col "dept"), Lit(Int 0) ], Lit(Int 1)))
                        GroupBy([ "region" ], [ agg "staffed" Sum "staffed" ])
                        page 5 ])
                  (PolicyRefusal.AggregateOnly(
                      PolicySite.Step 1,
                      deptCol "depts",
                      "a conditional expression in a derivation"
                  ))
                  "a presence test in a Case condition over an Aggregate-only column is refused at step 1"

          testCase "a keyed grant governs an aggregate grant over the same classification; a row-level one governs both"
          <| fun _ ->
              let held (levels: GrantLevel list) =
                  Policy.level (levels |> List.map (grant "internal")) "internal"

              Expect.equal (held [ GrantLevel.Aggregate; GrantLevel.Keyed ]) (Some GrantLevel.Keyed) "keyed governs"
              Expect.equal (held [ GrantLevel.Keyed; GrantLevel.Aggregate ]) (Some GrantLevel.Keyed) "in either order"

              Expect.equal
                  (held [ GrantLevel.Keyed; GrantLevel.RowLevel ])
                  (Some GrantLevel.RowLevel)
                  "row level governs"

              Expect.equal (held []) None "none"

              for l in [ GrantLevel.Aggregate; GrantLevel.Keyed; GrantLevel.RowLevel ] do
                  Expect.equal (Policy.tryLevel (Policy.levelTag l)) (Some l) "its tag reads back"

              Expect.equal Policy.levelTags [ "aggregate"; "keyed"; "row" ] "the tags, narrowest first"
              Expect.equal (Policy.tryLevel "masked") None "an unknown tag"

          // ---- Phase 56: Derive/GroupBy exfiltration, _right_2 bypass, MinGroupSize max, Keyed Mean/Sum ----

          testCase
              "D1(a): single-row CASE WHEN, Coalesce, clamp and interpolation over Aggregate-only column in Derive are refused"
          <| fun _ ->
              let expectAggregateRefused (label: string) (step: int) (pipeline: Transform list) =
                  match Policy.admit model analyst (Ref "staff") pipeline with
                  | Error(PolicyRefusal.AggregateOnly(PolicySite.Step s, c, _)) when
                      s = step && c = staffCol "salary" "personal"
                      ->
                      ()
                  | other -> failtestf "%s: expected AggregateOnly at step %d on salary, got %A" label step other

              // Binary-search predicate on Aggregate-only salary inside Case condition
              expectAggregateRefused
                  "CASE WHEN salary > 5000 THEN 1 ELSE 0 END"
                  1
                  [ Derive("hi", Case([ Binary(Gt, Col "salary", Lit(dec 5000)), Lit(Int 1) ], Lit(Int 0)))
                    GroupBy([ "dept" ], [ agg "hits" Sum "hi" ])
                    page 50 ]

              // Single-row extraction with non-null ELSE 0 fallback (would pass COUNT = 5 >= 3)
              expectAggregateRefused
                  "CASE WHEN staff_id = 1 THEN salary ELSE 0 END"
                  1
                  [ Derive("target", Case([ Binary(Eq, Col "staff_id", Lit(Int 1)), Col "salary" ], Lit(dec 0)))
                    GroupBy([ "dept" ], [ agg "leaked" Sum "target" ])
                    page 50 ]

              // Multi-branch Case where sibling branch emits non-null 0
              expectAggregateRefused
                  "multi-branch CASE with non-null sibling branch"
                  1
                  [ Derive(
                        "target",
                        Case(
                            [ Binary(Eq, Col "staff_id", Lit(Int 1)), Col "salary"
                              Binary(Ne, Col "staff_id", Lit(Int 1)), Lit(dec 0) ],
                            Lit Null
                        )
                    )
                    GroupBy([ "dept" ], [ agg "leaked" Sum "target" ])
                    page 50 ]

              // Sparse Case(Null) followed by Coalesce(..., 0) to inflate non-null count
              expectAggregateRefused
                  "sparse Case followed by Coalesce(..., 0)"
                  2
                  [ Derive("sparse", Case([ Binary(Eq, Col "staff_id", Lit(Int 1)), Col "salary" ], Lit Null))
                    Derive("filled", Coalesce [ Col "sparse"; Lit(dec 0) ])
                    GroupBy([ "dept" ], [ agg "leaked" Sum "filled" ])
                    page 50 ]

              // Greatest/Least piecewise clamp over Aggregate-only column
              expectAggregateRefused
                  "Greatest(salary, 5000) clamp"
                  1
                  [ Derive("clamped", ApplyFn(Greatest, [ Col "salary"; Lit(dec 5000) ]))
                    GroupBy([ "dept" ], [ agg "s" Sum "clamped" ])
                    page 50 ]

              // Step interpolation acting as threshold indicator over Aggregate-only column
              expectAggregateRefused
                  "Interpolate step over salary"
                  1
                  [ Derive(
                        "step",
                        Interpolate(Col "salary", [ 4999.0, 0.0; 5000.0, 1.0 ], InterpKind.Step, InterpOutside.Clamp)
                    )
                    GroupBy([ "dept" ], [ agg "s" Sum "step" ])
                    page 50 ]

              // Under D29, a pre-GroupBy Derive over an Aggregate column is refused in Tier 2 AdHoc
              // (NonSafeAggregate); in Tier 1 RegisteredTemplate, a two-input GroupBy at floor 3 is
              // refused as DifferencingRisk, while a single-input sparse null-guarded copy is admitted
              // and drops the 1-contributor group under non-null contributor flooring.
              let sparsePipeline =
                  [ Derive("one", Case([ Binary(Eq, Col "staff_id", Lit(Int 1)), Col "salary" ], Lit Null))
                    GroupBy([ "dept" ], [ agg "all" Count "salary"; agg "one_sum" Sum "one" ])
                    page 50 ]

              match Policy.admit model analyst (Ref "staff") sparsePipeline with
              | Error(PolicyRefusal.NonSafeAggregate(1, _)) -> ()
              | other -> failtestf "sparsePipeline AdHoc: expected NonSafeAggregate(1), got %A" other

              match Policy.admitMode AdmitMode.RegisteredTemplate model analyst (Ref "staff") sparsePipeline with
              | Error(PolicyRefusal.DifferencingRisk(2, [ "salary"; "one" ], _)) -> ()
              | other -> failtestf "sparsePipeline RegisteredTemplate: expected DifferencingRisk(2), got %A" other

              let sparseAlone =
                  [ Derive("one", Case([ Binary(Eq, Col "staff_id", Lit(Int 1)), Col "salary" ], Lit Null))
                    GroupBy([ "dept" ], [ agg "one_sum" Sum "one" ])
                    page 50 ]

              match Policy.admit model analyst (Ref "staff") sparseAlone with
              | Error(PolicyRefusal.NonSafeAggregate(1, _)) -> ()
              | other -> failtestf "sparseAlone AdHoc: expected NonSafeAggregate(1), got %A" other

              let aAlone =
                  match Policy.admitMode AdmitMode.RegisteredTemplate model analyst (Ref "staff") sparseAlone with
                  | Ok a -> a
                  | Error r -> failtestf "sparseAlone RegisteredTemplate refused: %s" (Policy.describe r)

              match eval tables (Ref "staff") aAlone.Pipeline with
              | Ok t ->
                  Expect.equal (Table.rowCount t) 0 "single-input sparse aggregate with 1 contributor drops every group"
              | Error e -> failtestf "%A" e

          testCase "D1(b): bit-by-bit and char-by-char extraction of Keyed columns via Derive + GroupBy are refused"
          <| fun _ ->
              let expectKeyRefused (label: string) (colRef: ColumnRef) (pipeline: Transform list) =
                  match keyedAdmit keyholder pipeline with
                  | Error(PolicyRefusal.KeyOnly(PolicySite.Step 1, c, _)) when c = colRef -> ()
                  | other -> failtestf "%s: expected KeyOnly at step 1 on %s, got %A" label colRef.Column other

              let dept = deptCol "depts"

              let budget =
                  { Table = "depts"
                    Column = "budget"
                    Classification = "internal" }

              expectKeyRefused
                  "Substr char slice"
                  dept
                  [ Derive("c0", ApplyFn(Substr, [ Col "dept"; Lit(Int 0); Lit(Int 1) ]))
                    GroupBy([ "region" ], [ agg "n" Count "c0" ])
                    page 5 ]

              expectKeyRefused
                  "CASE WHEN Substr(dept, 0, 1) = 'e' THEN 1 ELSE 0 END"
                  dept
                  [ Derive(
                        "is_e",
                        Case(
                            [ Binary(Eq, ApplyFn(Substr, [ Col "dept"; Lit(Int 0); Lit(Int 1) ]), str "e"), Lit(Int 1) ],
                            Lit(Int 0)
                        )
                    )
                    GroupBy([ "region" ], [ agg "n" Sum "is_e" ])
                    page 5 ]

              expectKeyRefused
                  "StartsWith predicate in Derive"
                  dept
                  [ Derive("p", Binary(StartsWith, Col "dept", str "e"))
                    GroupBy([ "region" ], [ agg "n" Count "p" ])
                    page 5 ]

              expectKeyRefused
                  "IndexOf char search in Derive"
                  dept
                  [ Derive("pos", ApplyFn(IndexOf, [ Col "dept"; str "g" ]))
                    GroupBy([ "region" ], [ agg "s" Sum "pos" ])
                    page 5 ]

              expectKeyRefused
                  "Length in Derive"
                  dept
                  [ Derive("len", ApplyFn(Length, [ Col "dept" ]))
                    GroupBy([ "region" ], [ agg "s" Sum "len" ])
                    page 5 ]

              expectKeyRefused
                  "Replace in Derive"
                  dept
                  [ Derive("rep", ApplyFn(Replace, [ Col "dept"; str "eng"; str "" ]))
                    GroupBy([ "region" ], [ agg "n" Count "rep" ])
                    page 5 ]

              expectKeyRefused
                  "InList membership in Derive"
                  dept
                  [ Derive("m", InList(Col "dept", [ str "eng"; str "ops" ]))
                    GroupBy([ "region" ], [ agg "n" Count "m" ])
                    page 5 ]

              expectKeyRefused
                  "Mod bit extraction on numeric Keyed column"
                  budget
                  [ Derive("bit0", Binary(Mod, Col "budget", Lit(dec 2)))
                    GroupBy([ "region" ], [ agg "s" Sum "bit0" ])
                    page 5 ]

          testCase
              "F1(1): _right_2 join-suffix preserves lineage in Policy, PipelineCheck and Lowering, and linOf fails closed"
          <| fun _ ->
              let retailLimit =
                  { Name = "retail cost"
                    MaxRows = 1000
                    MaxJoins = Some 3
                    MaxGroupKeys = Some 2
                    MinGroupSize = Some 3
                    TimeoutSeconds = Some 30 }

              let retailModel =
                  { Sample.model with
                      Children =
                          Sample.model.Children
                          @ [ Sample.leaf "l:retail.cost" (NodeKind.Limit retailLimit) ] }

              let publicOnly: Subject =
                  { Principal = "public-only"
                    Attributes = Map.empty
                    Grants = [ grant "public" GrantLevel.RowLevel ] }

              let fullReader: Subject =
                  { Principal = "full-reader"
                    Attributes = Map.empty
                    Grants = [ grant "public" GrantLevel.RowLevel; grant "personal" GrantLevel.RowLevel ] }

              // Bypass attempt: pre-occupy email and email_right so customers.email lands at email_right_2
              let right2Pipeline =
                  [ Derive("email", str "a")
                    Derive("email_right", str "b")
                    Join(Ref "customers", [ "customer_id", "customer_id" ], Inner)
                    Project [ "order_id", "order_id"; "email_right_2", "email_right_2" ]
                    page 10 ]

              match Policy.admit retailModel publicOnly (Ref "orders") right2Pipeline with
              | Error(PolicyRefusal.ColumnNotGranted(PolicySite.Step 4, c, [ "public" ])) when
                  c = { Table = "customers"
                        Column = "email"
                        Classification = "personal" }
                  ->
                  ()
              | other -> failtestf "_right_2 bypass: expected ColumnNotGranted on customers.email, got %A" other

              // PipelineCheck tracks _right_2 lineage across chained joins
              let chainedJoin =
                  [ Derive("order_id_right", Lit(Int 0))
                    Join(Ref "order_lines", [ "order_id", "order_id" ], Inner)
                    Join(Ref "orders", [ "order_id_right_2", "order_id" ], Inner)
                    Project [ "order_id_right_2", "oid" ]
                    page 10 ]

              match PipelineCheck.check retailModel (Ref "orders") chainedJoin with
              | Ok _ -> ()
              | Error r -> failtestf "PipelineCheck failed to track _right_2 lineage: %s" (PipelineCheck.describe r)

              // Lowering names _right_2 without RepeatedName collision for an authorised reader
              match Policy.admit retailModel fullReader (Ref "orders") right2Pipeline with
              | Error r -> failtestf "full reader refused on _right_2: %s" (Policy.describe r)
              | Ok a ->
                  match FoldSplit.lower a ReferenceDialect.dialect Bindings.none with
                  | Ok _ -> ()
                  | Error r -> failtestf "Lowering failed on _right_2: %s" (Refusal.describe r)

              // Fail-closed linOf: mismatched Union cannot silently default missing column to noLin
              match Policy.admit model hr (Ref "staff") [ Union(Ref "projects"); page 5 ] with
              | Error(PolicyRefusal.UnresolvedColumnLineage(PolicySite.Step 1, "staff_id") as r) ->
                  Expect.equal (Policy.code r) "DB-GRANT-LINEAGE-UNRESOLVED" "its refusal code"
              | other -> failtestf "expected UnresolvedColumnLineage(Step 1, staff_id), got %A" other

          testCase "F1(2): MinGroupSize combines with List.max (strictest lower bound) across model and tables"
          <| fun _ ->
              let withTableLimit (tableId: string) (limitId: string) (floor: int) (m: ModelNode) =
                  Sample.replace
                      tableId
                      (fun t ->
                          { t with
                              Children =
                                  t.Children
                                  @ [ Sample.leaf
                                          limitId
                                          (NodeKind.Limit
                                              { Name = limitId
                                                MaxRows = 500
                                                MaxJoins = None
                                                MaxGroupKeys = None
                                                MinGroupSize = Some floor
                                                TimeoutSeconds = None }) ] })
                      m

              // Model floor 3, table floor 10 -> strictest lower bound is 10 (not 3)
              let m10 = withTableLimit "t:staff" "l:staff.floor10" 10 model

              match
                  Policy.admit m10 analyst (Ref "staff") [ GroupBy([ "dept" ], [ agg "avg" Mean "salary" ]); page 50 ]
              with
              | Error r -> failtestf "refused: %s" (Policy.describe r)
              | Ok a ->
                  Expect.equal a.Limits.MinGroupSize (Some 10) "table floor 10 overrides weaker model floor 3"

                  Expect.contains
                      a.Applied
                      (PolicyRule.GroupFloorApplied(1, 10, [ staffCol "salary" "personal" ]))
                      "group floor rule uses strictest lower bound 10"

              // Multi-table join: model floor 3, staff floor 1, depts floor 5 -> strictest lower bound is 5 (not 1)
              let mMulti =
                  model
                  |> withTableLimit "t:staff" "l:staff.floor1" 1
                  |> withTableLimit "t:depts" "l:depts.floor5" 5

              match
                  Policy.admit
                      mMulti
                      analyst
                      (Ref "staff")
                      [ Join(Ref "depts", onDept, Inner)
                        GroupBy([ "dept" ], [ agg "avg" Mean "salary" ])
                        page 50 ]
              with
              | Error r -> failtestf "refused: %s" (Policy.describe r)
              | Ok a -> Expect.equal a.Limits.MinGroupSize (Some 5) "joining a floor-1 table must not weaken floor 5"

          testCase
              "F1(3): Mean and Sum over a Keyed grouping key are tracked in Picked and cannot exfiltrate key values"
          <| fun _ ->
              let budget =
                  { Table = "depts"
                    Column = "budget"
                    Classification = "internal" }

              // Mean(budget) inside GroupBy([budget]) equals the exact budget value; regrouping on m must NOT clear KeyInResult/KeyGrain
              match
                  keyedAdmit
                      keyholder
                      [ GroupBy([ "budget" ], [ agg "m" Mean "budget" ])
                        GroupBy([ "m" ], [ agg "n" Count "m" ])
                        page 5 ]
              with
              | Error(PolicyRefusal.KeyInResult("m", c)) when c = budget -> ()
              | other -> failtestf "Mean over Keyed grouping key: expected KeyInResult on budget, got %A" other

              // Even when m is projected away after regrouping on m, the grain is still budget's grain
              match
                  keyedAdmit
                      keyholder
                      [ GroupBy([ "budget" ], [ agg "m" Mean "budget" ])
                        GroupBy([ "m" ], [ agg "n" Count "m" ])
                        Project [ "n", "n" ]
                        page 5 ]
              with
              | Error(PolicyRefusal.KeyGrain c) when c = budget -> ()
              | other -> failtestf "Mean over Keyed grouping key grain: expected KeyGrain on budget, got %A" other

              // Sum(budget) / Count(budget) inside GroupBy([budget]) recovers exact budget value
              match
                  keyedAdmit
                      keyholder
                      [ GroupBy([ "budget" ], [ agg "s" Sum "budget"; agg "c" Count "budget" ])
                        Derive("recovered", Binary(Div, Col "s", Col "c"))
                        GroupBy([ "recovered" ], [ agg "n" Count "recovered" ])
                        page 5 ]
              with
              | Error(PolicyRefusal.KeyInResult("recovered", c)) when c = budget -> ()
              | other -> failtestf "Sum/Count over Keyed grouping key: expected KeyInResult on budget, got %A" other

          testCase
              "Phase 73 (D29): single-query two-aggregate differencing (5 vs 4 under MinGroupSize=3) is refused fail-closed"
          <| fun _ ->
              // eng in north has 5 staff rows (staff_id 1..5); excluding staff_id = 1 leaves 4 contributors.
              // Both 5 >= 3 and 4 >= 3 pass MinGroupSize = 3, isolating staff_id = 1's salary by total - other4.
              let diffPipeline =
                  [ Derive("without_one", Case([ Binary(Ne, Col "staff_id", Lit(Int 1)), Col "salary" ], Lit Null))
                    GroupBy([ "dept" ], [ agg "total" Sum "salary"; agg "other4" Sum "without_one" ])
                    page 50 ]

              // Tier 2 AdHoc refuses at step 1 (pre-GroupBy Derive over Aggregate column)
              match Policy.admit model analyst (Ref "staff") diffPipeline with
              | Error(PolicyRefusal.NonSafeAggregate(1, _) as r) ->
                  Expect.equal (Policy.code r) "DB-POLICY-SAFE-AGGREGATE" "SafeAggregate code"
              | other -> failtestf "AdHoc diffPipeline: expected NonSafeAggregate(1), got %A" other

              // Tier 1 RegisteredTemplate refuses at step 2 (DifferencingRisk: two distinct classified inputs under floor 3)
              match Policy.admitMode AdmitMode.RegisteredTemplate model analyst (Ref "staff") diffPipeline with
              | Error(PolicyRefusal.DifferencingRisk(2, [ "salary"; "without_one" ], _) as r) ->
                  Expect.equal (Policy.code r) "DB-POLICY-DIFFERENCING" "DifferencingRisk code"
              | other -> failtestf "RegisteredTemplate diffPipeline: expected DifferencingRisk(2), got %A" other

              // Even without Derive, two distinct raw classified columns in one GroupBy at MinGroupSize > 1 are refused
              let twoRawClassified =
                  [ GroupBy([ "region" ], [ agg "n_dept" Count "dept"; agg "total_sal" Sum "salary" ])
                    page 50 ]

              for mode in [ AdmitMode.AdHoc; AdmitMode.RegisteredTemplate ] do
                  match Policy.admitMode mode model keyholder (Ref "staff") twoRawClassified with
                  | Error(PolicyRefusal.DifferencingRisk(1, [ "dept"; "salary" ], _)) -> ()
                  | other -> failtestf "%A twoRawClassified: expected DifferencingRisk(1), got %A" mode other

              // Multiple aggregates over the SAME classified input column are admitted (identical contributor set)
              match
                  Policy.admit
                      model
                      analyst
                      (Ref "staff")
                      [ GroupBy(
                            [ "dept" ],
                            [ agg "n" Count "salary"; agg "total" Sum "salary"; agg "avg" Mean "salary" ]
                        )
                        page 50 ]
              with
              | Ok _ -> ()
              | Error r -> failtestf "same-column multi-agg refused: %s" (Policy.describe r)

              // At MinGroupSize = 1 (no minimum group floor), Tier 1 RegisteredTemplate admits diffPipeline
              let floor1Model = modelWith [ { fullLimit with MinGroupSize = Some 1 } ]

              match Policy.admitMode AdmitMode.RegisteredTemplate floor1Model analyst (Ref "staff") diffPipeline with
              | Ok _ -> ()
              | Error r -> failtestf "floor 1 RegisteredTemplate refused: %s" (Policy.describe r)

          testCase
              "a date truncation carries its operand's class: a row-level instant groups by it, a classified one does not reach the result (D42)"
          <| fun _ ->
              let visits =
                  Sample.table
                      "t:visits"
                      "visits"
                      [ col "visits" "visit_id" IntType "public"
                        col "visits" "seen" (TimestampType TimeUnit.Seconds) "personal"
                        col "visits" "booked" DateType "internal" ]

              let calendarModel =
                  { model with
                      Children =
                          model.Children
                          |> List.map (fun n ->
                              match n.Kind with
                              | NodeKind.Source _ ->
                                  { n with
                                      Children = n.Children @ [ visits ] }
                              | _ -> n) }

              let trunc unit x = ApplyFn(DateTrunc, [ str unit; x ])

              let byUnit (unit: string) (over: string) =
                  [ Derive("p", trunc unit (Col over))
                    GroupBy([ "p" ], [ agg "n" Count "visit_id" ])
                    page 50 ]

              let shown (over: string) =
                  [ Derive("p", trunc "month" (Col over))
                    Project [ "visit_id", "visit_id"; "p", "p" ]
                    page 50 ]

              let refusal mode subject pipeline =
                  Policy.admitWithMode mode calendarModel subject [] (Ref "visits") pipeline
                  |> Result.map ignore
                  |> Result.mapError Policy.code

              for mode in [ AdmitMode.AdHoc; AdmitMode.RegisteredTemplate ] do
                  // Row by row, every unit derives and groups, over an instant and over a date.
                  for unit in [ "year"; "quarter"; "month"; "week"; "day" ] do
                      for over in [ "seen"; "booked" ] do
                          Expect.equal
                              (refusal mode hr (byUnit unit over))
                              (Ok())
                              (sprintf "%A: a row-level %s grouped by its %s" mode over unit)

                  for pipeline in [ byUnit "month" "seen"; shown "seen" ] do
                      Expect.equal
                          (refusal mode analyst pipeline)
                          (Error "DB-GRANT-AGGREGATE-ONLY")
                          (sprintf "%A: an aggregate-only instant reaches no result through its month" mode)

                  for pipeline in [ byUnit "year" "booked"; shown "booked" ] do
                      Expect.equal
                          (refusal mode keyholder pipeline)
                          (Error "DB-GRANT-KEY-IN-RESULT")
                          (sprintf "%A: a keyed date reaches no result through its truncation" mode)

          testCase
              "Phase 73 (D29): Tier 2 AdHoc enforces closed SafeAggregate normal form over Aggregate/Keyed and leaves RowLevel unrestricted"
          <| fun _ ->
              let expectNonSafe (label: string) (subject: Subject) (step: int) (pipeline: Transform list) =
                  match Policy.admit model subject (Ref "staff") pipeline with
                  | Error(PolicyRefusal.NonSafeAggregate(s, _) as r) when s = step ->
                      Expect.equal (Policy.code r) "DB-POLICY-SAFE-AGGREGATE" (label + ": code")
                  | other -> failtestf "%s: expected NonSafeAggregate(%d), got %A" label step other

              // Pre-GroupBy arithmetic Derive over Aggregate column
              expectNonSafe
                  "pre-GroupBy Derive over Aggregate"
                  analyst
                  1
                  [ Derive("scaled", Binary(Mul, Col "salary", Lit(dec 2)))
                    GroupBy([ "dept" ], [ agg "s" Sum "scaled" ])
                    page 50 ]

              // Post-GroupBy Derive over Aggregate output
              expectNonSafe
                  "post-GroupBy Derive"
                  analyst
                  2
                  [ GroupBy([ "dept" ], [ agg "total" Sum "salary"; agg "n" Count "salary" ])
                    Derive("ratio", Binary(Div, Col "total", Col "n"))
                    page 50 ]

              // Multi-stage GroupBy over Keyed column
              expectNonSafe
                  "multi-stage GroupBy over Keyed"
                  keyholder
                  2
                  [ GroupBy([ "dept" ], [ agg "n" Count "staff_id" ])
                    GroupBy([], [ agg "depts" Count "dept"; agg "heads" Sum "n" ])
                    page 50 ]

              // Out-of-order Filter after Project
              expectNonSafe
                  "Filter after Project"
                  analyst
                  3
                  [ GroupBy([ "dept" ], [ agg "total" Sum "salary" ])
                    Project [ "dept", "dept"; "total", "total" ]
                    Filter(Binary(Gt, Col "total", Lit(dec 1000)))
                    page 50 ]

              // Valid closed SafeAggregate normal form: Filter -> Join -> GroupBy -> Having -> Project -> Sort -> Limit
              let validSafeAggregate =
                  [ Filter(Binary(Gt, Col "staff_id", Lit(Int 0)))
                    Join(Ref "depts", onDept, Inner)
                    GroupBy([ "dept" ], [ agg "total" Sum "salary"; agg "n" Count "salary" ])
                    Filter(Binary(Gt, Col "total", Lit(dec 0)))
                    Project [ "dept", "department"; "total", "total_pay" ]
                    Sort [ Slot.Lit "department", Asc ]
                    page 50 ]

              match Policy.admit model analyst (Ref "staff") validSafeAggregate with
              | Ok _ -> ()
              | Error r -> failtestf "valid SafeAggregate refused: %s" (Policy.describe r)

              // RowLevel-only ad hoc pipelines remain unrestricted (Derive + multi-stage GroupBy admitted)
              let rowLevelAdHoc =
                  [ Derive("doubled", Binary(Mul, Col "salary", Lit(dec 2)))
                    GroupBy([ "dept" ], [ agg "s" Sum "doubled" ])
                    Derive("labeled", Binary(Add, Col "s", Lit(dec 1)))
                    GroupBy([], [ agg "grand" Sum "labeled" ])
                    page 50 ]

              match Policy.admit model hr (Ref "staff") rowLevelAdHoc with
              | Ok _ -> ()
              | Error r -> failtestf "RowLevel ad hoc pipeline refused: %s" (Policy.describe r)

          testCase
              "a downsampling step is refused by name at every admission entry, whoever asks and whatever it reads (D50)"
          <| fun _ ->
              // staff_id is public, salary personal and dept internal: `hr` reads all of them row by row
              for kind, step in PipelineTests.stepsNotAdmitted "staff_id" "salary" None do
                  let expected = PolicyRefusal.Pipeline(PipelineRefusal.StepNotAdmitted(1, kind))
                  let pipeline = [ step; page 5 ]

                  for who, subject in [ "hr", hr; "analyst", analyst; "keyholder", keyholder ] do
                      let r = refused subject pipeline
                      Expect.equal r expected (sprintf "%s: admit, as %s" kind who)
                      Expect.equal (Policy.code r) "DB-PIPELINE" (kind + ": the code")
                      Expect.stringContains (Policy.describe r) (sprintf "'%s'" kind) (kind + ": the sentence")

                      Expect.equal
                          (Policy.remedyPayload r).Action
                          (RemedyAction.RewritePipeline(sprintf "remove the '%s' step" kind))
                          (kind + ": the remedy")

                  Expect.equal
                      (Policy.admitWithMode AdmitMode.RegisteredTemplate model hr [] (Ref "staff") pipeline
                       |> Result.map _.Pipeline)
                      (Error expected)
                      (kind + ": as a registered template")

                  // no lineage is answered for it: the columns read by it, and of it, are the refusal
                  Expect.equal (Policy.columns model hr (Ref "staff") pipeline) (Error expected) (kind + ": columns")

                  // a requester holding only the projection of the model learns the same, before it sends it
                  Expect.equal
                      (ModelProjection.admits (ModelProjection.project model hr.Grants) (Ref "staff") pipeline
                       |> Result.mapError ModelProjection.code)
                      (Error "DB-PIPELINE")
                      (kind + ": against the projected model")

                  // inside a grouped operand, by the operand's name
                  let sampled =
                      { payroll with
                          Name = "sampled"
                          Pipeline = step :: payroll.Pipeline }

                  Expect.equal
                      (Policy.admitWithMode
                          AdmitMode.RegisteredTemplate
                          model
                          hr
                          [ sampled ]
                          (Ref "depts")
                          [ Join(Ref "sampled", onDept, Inner); page 5 ]
                       |> Result.map _.Pipeline)
                      (Error(
                          PolicyRefusal.Pipeline(
                              PipelineRefusal.Operand("sampled", PipelineRefusal.StepNotAdmitted(1, kind))
                          )
                      ))
                      (kind + ": in an operand")

          testCase
              "Phase 73 (D29): Tier 1 TemplateRegistry binds Fuaran.Compute.PipelineQuery, validates at registration, substitutes params, and executes"
          <| fun _ ->
              let modelSchemas = Model.schemas model

              let scaledDeptTemplate: PipelineQuery =
                  { Query =
                      { Id = "dept-scaled-salary"
                        Source = Ref "staff"
                        Params =
                          [ { Name = "min_id"
                              Type = IntType
                              Required = true }
                            { Name = "max_rows"
                              Type = IntType
                              Required = true } ]
                        ResultSchema = [ Field.create "dept" StringType; Field.create "total" DecimalType ]
                        Effect =
                          { Host = ReadsHost
                            Determinism = Effect.network }
                        TimeoutMs = None
                        PageSize = None
                        Where = []
                        OrderBy = [] }
                    Pipeline =
                      [ Filter(Binary(Ge, Col "staff_id", Param "min_id"))
                        Derive("scaled", Binary(Mul, Col "salary", Lit(dec 2)))
                        GroupBy([ "dept" ], [ agg "total" Sum "scaled" ])
                        Sort [ Slot.Lit "dept", Asc ]
                        Limit(Slot.Param "max_rows", Slot.Lit 0) ]
                    Sources = modelSchemas }

              let reg =
                  match TemplateRegistry.empty model |> TemplateRegistry.register scaledDeptTemplate with
                  | Ok r -> r
                  | Error e -> failtestf "valid template registration failed: %s" (registrationSaid e)

              Expect.isSome (TemplateRegistry.tryFind "dept-scaled-salary" reg) "template registered"
              Expect.equal (TemplateRegistry.enumerate reg |> List.length) 1 "one template enumerated"

              // Registration refuses duplicate id (PipelineQueryError.QueryRefused DuplicateQuery)
              match TemplateRegistry.register scaledDeptTemplate reg with
              | Error(TemplateRegistrationError.PipelineQuery(PipelineQueryError.QueryRefused(QueryError.DuplicateQuery _))) ->
                  ()
              | Error e -> failtestf "duplicate id: expected DuplicateQuery, got %s" (registrationSaid e)
              | Ok _ -> failtest "duplicate id: registered twice"

              // Registration refuses PipelineQueryError (undeclared parameter)
              let badParamTemplate =
                  { scaledDeptTemplate with
                      Query =
                          { scaledDeptTemplate.Query with
                              Id = "bad-param"
                              Params = [] } }

              match TemplateRegistry.register badParamTemplate reg with
              | Error(TemplateRegistrationError.PipelineQuery(PipelineQueryError.ParamUndeclared("min_id", _))) -> ()
              | Error e -> failtestf "undeclared param: expected ParamUndeclared, got %s" (registrationSaid e)
              | Ok _ -> failtest "undeclared param: registered"

              // Registration refuses SourceSchemaMismatch (forged schema disagreeing with DatasetModel)
              let forgedSchemaTemplate =
                  { scaledDeptTemplate with
                      Query =
                          { scaledDeptTemplate.Query with
                              Id = "forged-schema" }
                      Sources = Map.add "staff" [ Field.create "staff_id" IntType ] modelSchemas }

              match TemplateRegistry.register forgedSchemaTemplate reg with
              | Error(TemplateRegistrationError.SourceSchemaMismatch("staff", _))
              | Error(TemplateRegistrationError.PipelineQuery _) -> ()
              | Error e -> failtestf "forged schema: expected a schema refusal, got %s" (registrationSaid e)
              | Ok _ -> failtest "forged schema: registered"

              // Dispatch refuses unknown template id and missing/mistyped params via PipelineQueryRegistry.dispatch
              match TemplateRegistry.admit reg "no-such-template" analyst [] with
              | Error(TemplateDispatchError.Query(QueryError.NoSuchQuery _)) -> ()
              | other -> failtestf "unknown id: expected NoSuchQuery, got %A" other

              match TemplateRegistry.admit reg "dept-scaled-salary" analyst [ "min_id", Int 1 ] with
              | Error(TemplateDispatchError.Query(QueryError.RequiredParamsUnbound [ "max_rows" ])) -> ()
              | other -> failtestf "missing param: expected RequiredParamsUnbound [max_rows], got %A" other

              match
                  TemplateRegistry.admit
                      reg
                      "dept-scaled-salary"
                      analyst
                      [ "min_id", Str "not-an-int"; "max_rows", Int 10 ]
              with
              | Error(TemplateDispatchError.Query(QueryError.ParamTypeMismatch _)) -> ()
              | other -> failtestf "mistyped param: expected ParamTypeMismatch, got %A" other

              // Runtime dispatch substitutes Cell values and admits under AdmitMode.RegisteredTemplate
              // (even though the template has a pre-GroupBy Derive over salary that Tier 2 AdHoc refuses),
              // while still enforcing row policy, group floor, and cost limits.
              let admittedTemplate =
                  match
                      TemplateRegistry.admit reg "dept-scaled-salary" analyst [ "min_id", Int 1; "max_rows", Int 10 ]
                  with
                  | Ok a -> a
                  | Error e -> failtestf "valid template admit failed: %A" e

              Expect.equal
                  (floorsApplied admittedTemplate)
                  [ 3, 3, [ staffCol "salary" "personal" ] ]
                  "Tier 1 template still applies the group floor"

              // Cost limit still enforced on substituted max_rows > 500
              match
                  TemplateRegistry.admit reg "dept-scaled-salary" analyst [ "min_id", Int 1; "max_rows", Int 9999 ]
              with
              | Error(TemplateDispatchError.Policy(PolicyRefusal.LimitAboveCeiling(_, 9999, 500))) -> ()
              | other -> failtestf "limit above ceiling: expected LimitAboveCeiling, got %A" other

              // End-to-end execution through TemplateRegistry.dispatch -> FoldSplit.lower -> ReferenceDialect.execute
              let execResult =
                  TemplateRegistry.dispatch
                      reg
                      "dept-scaled-salary"
                      analyst
                      [ "min_id", Int 1; "max_rows", Int 10 ]
                      (fun a ->
                          match FoldSplit.lower a ReferenceDialect.dialect Bindings.none with
                          | Error r -> Deferred.Failed(Refusal.describe r)
                          | Ok lowered ->
                              let case: PlacementCase =
                                  { Model = model
                                    Source = Ref "staff"
                                    Pipeline = a.Pipeline
                                    Operands = a.Operands
                                    Bindings = Bindings.none
                                    Tables = tables }

                              match PlacementLaws.placed ReferenceDialect.execute case lowered with
                              | PlacementLaws.Answered(Ok final) ->
                                  Deferred.Ready
                                      { Rows = final
                                        PageNum = 0
                                        TotalRowCount = Some(Table.rowCount final)
                                        NextPageToken = None }
                              | other -> Deferred.Failed(sprintf "%A" other))

              match execResult with
              | Ok(Deferred.Ready qr) ->
                  Expect.equal
                      (qr.Rows.Schema |> List.map _.Name)
                      [ "dept"; "total" ]
                      "result columns match declaration"

                  Expect.equal (Table.rowCount qr.Rows) 2 "eng (5 rows) and ops (3 rows) pass floor 3 in north"
              | other -> failtestf "end-to-end template dispatch failed: %A" other ]

// ── Phase 98: expression bounds at admission (DECISIONS.md D35) ──

/// `f`'s answer, failing the test when it has none within ten seconds: a walk that does not stop is a
/// red test, never a hung run.
let private inBoundedTime (what: string) (f: unit -> 'a) : 'a =
    let clock = Diagnostics.Stopwatch.StartNew()
    let run = Threading.Tasks.Task.Run(fun () -> f ())

    if not (run.Wait(TimeSpan.FromSeconds 10.0)) then
        failtestf "%s gave no answer within 10 s" what

    Expect.isLessThan clock.ElapsedMilliseconds 5000L (sprintf "%s answers in milliseconds" what)
    run.Result

let private tooLarge (site: ExprSite) (bound: ExprBound) (verdict: Result<'a, PolicyRefusal>) (what: string) =
    match verdict with
    | Error(PolicyRefusal.ExpressionTooLarge(s, b)) ->
        Expect.equal (s, b) (site, bound) (sprintf "%s: the site and the ceiling crossed" what)
    | Error other -> failtestf "%s: refused by another rule first: %s" what (Policy.describe other)
    | Ok _ -> failtestf "%s: admitted" what

/// The model with every row policy of `table` replaced by `predicate`.
let private policedBy (table: string) (predicate: ColExpr) : ModelNode =
    Sample.replace
        (sprintf "t:%s" table)
        (fun t ->
            { t with
                Children =
                    t.Children
                    |> List.map (fun c ->
                        match c.Kind with
                        | NodeKind.RowPolicy p ->
                            { c with
                                Kind = NodeKind.RowPolicy { p with Predicate = predicate } }
                        | NodeKind.Model _
                        | NodeKind.Source _
                        | NodeKind.Table _
                        | NodeKind.Column _
                        | NodeKind.Join _
                        | NodeKind.Measure _
                        | NodeKind.Limit _
                        | NodeKind.Key _
                        | NodeKind.Lookup _
                        | NodeKind.AppendOnly _ -> c) })
        model

let private nodesCrossed = ExprBound.Nodes ExprBounds.maxNodes

[<Tests>]
let exprBoundTests =
    testList
        "policy expression bounds (D35)"
        [ testCase "admission holds an expression to the SQL lowering's own two ceilings"
          <| fun _ ->
              Expect.equal ExprBounds.maxDepth Lowering.maxExprDepth "one nesting ceiling"
              Expect.equal ExprBounds.maxNodes Lowering.maxExprNodes "one node ceiling"

          testCase "a depth-40 shared-reference DAG is refused at the node ceiling, in milliseconds"
          <| fun _ ->
              let verdict =
                  inBoundedTime "admitting a DAG of 2^40 paths" (fun () ->
                      Policy.admit model hr (Ref "staff") [ Derive("x", sharedDag 40); Project [ "x", "x" ]; page 5 ])

              tooLarge (ExprSite.Step 1) nodesCrossed verdict "the derive"

          testCase "a chain one level past the nesting ceiling is refused; one at it is admitted and lowers"
          <| fun _ ->
              let over =
                  inBoundedTime "admitting a 65-level chain" (fun () ->
                      admit analyst [ Filter(nested 65); Project [ "staff_id", "staff_id" ]; page 5 ])

              tooLarge (ExprSite.Step 1) (ExprBound.Depth ExprBounds.maxDepth) over "65 levels"

              let at =
                  admitted analyst [ Filter(nested 64); Project [ "staff_id", "staff_id" ]; page 5 ]

              match FoldSplit.lower at ReferenceDialect.dialect Bindings.none with
              | Ok _ -> ()
              | Error r -> failtestf "64 levels admitted but not lowered: %s" (Refusal.describe r)

          testCase
              "every expression a step carries is bounded: a fit's terms, a clustering's features, a definition's body"
          <| fun _ ->
              let bomb = sharedDag 40

              let steps =
                  [ "a fit term", Fit(FitSpec.ols "salary" [ "t", bomb ])
                    "a clustering feature", KMeans(KMeansSpec.create [ "f", bomb ] 2 7L)
                    "a definition's body", Define({ Name = "f"; Params = []; Body = bomb }: FnDef) ]

              for what, step in steps do
                  tooLarge
                      (ExprSite.Step 2)
                      nodesCrossed
                      (inBoundedTime what (fun () -> admit hr [ page 5; step; page 5 ]))
                      what

          testCase "a grouped operand's expression past the ceiling is refused at the join that brings it in"
          <| fun _ ->
              let bombed =
                  { payroll with
                      Name = "bombed"
                      Pipeline = Filter(Binary(Gt, sharedDag 40, Lit(Int 0))) :: payroll.Pipeline }

              let verdict =
                  inBoundedTime "admitting a join to a bombed operand" (fun () ->
                      Policy.admitWithMode
                          AdmitMode.RegisteredTemplate
                          model
                          hr
                          [ bombed ]
                          (Ref "depts")
                          [ Project [ "dept", "dept"; "region", "region" ]
                            Join(Ref "bombed", onDept, Inner)
                            keyedTail.Head
                            page 5 ])

              tooLarge (ExprSite.Step 2) nodesCrossed verdict "the operand"

          testCase "a row policy's predicate past the ceiling is refused, at the source and after a join"
          <| fun _ ->
              let bomb = Binary(And, inRegion, Binary(Gt, sharedDag 40, Lit(Int 0)))

              let atSource =
                  inBoundedTime "admitting over a bombed source policy" (fun () ->
                      Policy.admit
                          (policedBy "staff" bomb)
                          hr
                          (Ref "staff")
                          [ Project [ "staff_id", "staff_id" ]; page 5 ])

              tooLarge (ExprSite.RowPolicy("staff", "own region")) nodesCrossed atSource "the source's policy"

              let afterJoin =
                  inBoundedTime "admitting over a bombed joined policy" (fun () ->
                      Policy.admit
                          (policedBy "depts" bomb)
                          hr
                          (Ref "staff")
                          [ Join(Ref "depts", onDept, Inner); Project [ "staff_id", "staff_id" ]; page 5 ])

              tooLarge (ExprSite.RowPolicy("depts", "department region")) nodesCrossed afterJoin "the joined policy"

          testCase "the column validator holds the same bounds"
          <| fun _ ->
              let verdict =
                  inBoundedTime "authorising a DAG of 2^40 paths" (fun () ->
                      Policy.columns model hr (Ref "staff") [ Derive("x", sharedDag 40); page 5 ])

              tooLarge (ExprSite.Step 1) nodesCrossed verdict "the column grants"

          testCase "the walk stops a chain of 100000 levels at the ceiling without a deep stack"
          <| fun _ ->
              let mutable chain = Col "staff_id"

              for _ in 1..100_000 do
                  chain <- Not chain

              Expect.equal (ExprBounds.check chain) (Error(ExprBound.Depth ExprBounds.maxDepth)) "the depth crossed"
              Expect.equal (ExprBounds.check (sharedDag 60)) (Error nodesCrossed) "the nodes crossed"
              Expect.equal (ExprBounds.check (nested 64)) (Ok()) "at the ceiling"

          testCase "the refusal names its rule, the ceiling and a rewrite"
          <| fun _ ->
              let r =
                  refused analyst [ Filter(nested 65); Project [ "staff_id", "staff_id" ]; page 5 ]

              let said = Policy.describe r
              Expect.stringContains said "DB-EXPR-BOUND" "names the rule"
              Expect.stringContains said "deeper than 64 levels" "names the ceiling"
              Expect.contains Policy.codes (Policy.code r) "a listed code"

              match (Policy.remedyPayload r).Action with
              | RemedyAction.RewritePipeline _ -> ()
              | other -> failtestf "remedied as %A" other ]

// ── Phase 108: every public entry that walks an expression holds it to the bounds first (DECISIONS.md D43) ──

/// A template over `staff` whose pipeline is `pipeline`, declaring nothing the pipeline needs bound.
let private templateOf (id: string) (pipeline: Transform list) : PipelineQuery =
    { Query =
        { Id = id
          Source = Ref "staff"
          Params = []
          ResultSchema = [ Field.create "staff_id" IntType ]
          Effect =
            { Host = ReadsHost
              Determinism = Effect.network }
          TimeoutMs = None
          PageSize = None
          Where = []
          OrderBy = [] }
      Pipeline = pipeline
      Sources = Model.schemas model }

[<Tests>]
let registrationBoundTests =
    testList
        "policy entries hold an expression to the bounds first (D43)"
        [ testCase "template registration answers a typed refusal for an expression past the bounds, on a small stack"
          <| fun _ ->
              let deep = RulesTests.deepChain RulesTests.deepLevels (Col "staff_id")
              let bomb = RulesTests.sharedDag 60 (Col "staff_id")

              for what, pipeline, bound in
                  [ "a filter 100000 levels deep",
                    [ Filter deep; Project [ "staff_id", "staff_id" ] ],
                    ExprBound.Depth ExprBounds.maxDepth
                    "a derive of 2^60 paths", [ Derive("x", bomb); Project [ "staff_id", "staff_id" ] ], nodesCrossed
                    "a bomb at the second step", [ page 5; Filter bomb ], nodesCrossed ] do
                  let step =
                      pipeline
                      |> List.findIndex (fun t -> not (List.isEmpty (Reads.exprsOf t)))
                      |> (+) 1

                  match
                      RulesTests.onSmallStack (fun () ->
                          TemplateRegistry.empty model
                          |> TemplateRegistry.register (templateOf "bomb" pipeline))
                  with
                  | Error(TemplateRegistrationError.ExpressionTooLarge(s, b)) ->
                      Expect.equal (s, b) (step, bound) (sprintf "%s: the step and the ceiling crossed" what)
                  | Error e -> failtestf "%s: refused another way: %s" what (registrationSaid e)
                  | Ok _ -> failtestf "%s: registered" what

          testCase
              "a grouped operand's expression past the bounds is refused at registration, at the step that joins it"
          <| fun _ ->
              let bombed =
                  { payroll with
                      Name = "bombed"
                      Pipeline =
                          Filter(Binary(Gt, RulesTests.sharedDag 60 (Col "salary"), Lit(Int 0)))
                          :: payroll.Pipeline }

              let template =
                  templateOf
                      "joined"
                      [ Project [ "dept", "dept" ]
                        Join(Ref "bombed", onDept, Inner)
                        Project [ "dept", "dept" ] ]

              match
                  RulesTests.onSmallStack (fun () ->
                      TemplateRegistry.empty model
                      |> TemplateRegistry.registerWith [ bombed ] template)
              with
              | Error(TemplateRegistrationError.ExpressionTooLarge(2, b)) -> Expect.equal b nodesCrossed "the ceiling"
              | Error e -> failtestf "expected a refusal at the join, got %s" (registrationSaid e)
              | Ok _ -> failtest "registered"

          testCase "a template carrying a downsampling step does not register, and the refusal names the step (D50)"
          <| fun _ ->
              for kind, step in PipelineTests.stepsNotAdmitted "staff_id" "salary" None do
                  match
                      TemplateRegistry.empty model
                      |> TemplateRegistry.register (
                          templateOf ("sampled-" + kind) [ step; Project [ "staff_id", "staff_id" ] ]
                      )
                  with
                  | Error(TemplateRegistrationError.ModelCheck(PipelineRefusal.StepNotAdmitted(1, k))) ->
                      Expect.equal k kind "the template's step, by name"
                  | Error e -> failtestf "%s: refused another way: %s" kind (registrationSaid e)
                  | Ok _ -> failtestf "%s: registered" kind

          testCase "a template within the bounds registers as before"
          <| fun _ ->
              match
                  TemplateRegistry.empty model
                  |> TemplateRegistry.register (
                      templateOf "ok" [ Filter(nested ExprBounds.maxDepth); Project [ "staff_id", "staff_id" ] ]
                  )
              with
              | Ok reg -> Expect.isSome (TemplateRegistry.tryFind "ok" reg) "registered"
              | Error e -> failtestf "refused at the ceiling: %s" (registrationSaid e)

          testCase "every admission entry still refuses what it refused before, with the same code, on a small stack"
          <| fun _ ->
              let deep = RulesTests.deepChain RulesTests.deepLevels (Col "staff_id")
              let bomb = RulesTests.sharedDag 60 (Col "staff_id")

              let entries: (string * (Transform list -> Result<unit, PolicyRefusal>)) list =
                  [ "Policy.admit", fun p -> Policy.admit model hr (Ref "staff") p |> Result.map ignore
                    "Policy.admitWith", fun p -> Policy.admitWith model hr [] (Ref "staff") p |> Result.map ignore
                    "Policy.admitMode",
                    fun p -> Policy.admitMode AdmitMode.AdHoc model hr (Ref "staff") p |> Result.map ignore
                    "Policy.admitWithMode",
                    fun p ->
                        Policy.admitWithMode AdmitMode.RegisteredTemplate model hr [] (Ref "staff") p
                        |> Result.map ignore
                    "Policy.columns", fun p -> Policy.columns model hr (Ref "staff") p |> Result.map ignore ]

              for entry, run in entries do
                  for what, expr, bound in
                      [ "a chain", deep, ExprBound.Depth ExprBounds.maxDepth
                        "a DAG", bomb, nodesCrossed ] do
                      match RulesTests.onSmallStack (fun () -> run [ Derive("x", expr); page 5 ]) with
                      | Error(PolicyRefusal.ExpressionTooLarge(ExprSite.Step 1, b) as r) ->
                          Expect.equal b bound (sprintf "%s over %s: the ceiling" entry what)
                          Expect.equal (Policy.code r) "DB-EXPR-BOUND" (sprintf "%s over %s: the code" entry what)
                      | other -> failtestf "%s over %s: expected the bound refusal, got %A" entry what other ]

// ── Phase 74: F* PolicyNoninterference differential (Proofs.Oracle) & claims ladder (Proofs.Ladder) ──

module OracleModel = PolicyNoninterference

let private toOpt (o: 'a option) : OracleModel.opt<'a> =
    match o with
    | None -> OracleModel.opt.ONone
    | Some x -> OracleModel.opt.OSome x

let private ofOpt (o: OracleModel.opt<'a>) : 'a option =
    match o with
    | OracleModel.opt.ONone -> None
    | OracleModel.opt.OSome x -> Some x

let private toGrantLevel (l: GrantLevel) : OracleModel.grant_level =
    match l with
    | GrantLevel.Aggregate -> OracleModel.grant_level.Aggregate
    | GrantLevel.Keyed -> OracleModel.grant_level.Keyed
    | GrantLevel.RowLevel -> OracleModel.grant_level.RowLevel

let private ofGrantLevel (l: OracleModel.grant_level) : GrantLevel =
    match l with
    | OracleModel.grant_level.Aggregate -> GrantLevel.Aggregate
    | OracleModel.grant_level.Keyed -> GrantLevel.Keyed
    | OracleModel.grant_level.RowLevel -> GrantLevel.RowLevel

let private toGrants (gs: Grant list) : OracleModel.grant list =
    gs
    |> List.map (fun g ->
        { g_class = g.Classification
          g_level = toGrantLevel g.Level })

let private toLimitSpec (l: LimitSpec) : OracleModel.limit_spec =
    { l_max_rows = bigint l.MaxRows
      l_max_joins = l.MaxJoins |> Option.map bigint |> toOpt
      l_max_group_keys = l.MaxGroupKeys |> Option.map bigint |> toOpt
      l_min_group_size = l.MinGroupSize |> Option.map bigint |> toOpt
      l_timeout_seconds = l.TimeoutSeconds |> Option.map bigint |> toOpt }

let private ofCostLimits (c: OracleModel.cost_limits) : CostLimits =
    { MaxRows = int c.c_max_rows
      MaxJoins = c.c_max_joins |> ofOpt |> Option.map int
      MaxGroupKeys = c.c_max_group_keys |> ofOpt |> Option.map int
      MinGroupSize = c.c_min_group_size |> ofOpt |> Option.map int
      TimeoutSeconds = int c.c_timeout_seconds }

let private toCostLimits (c: CostLimits) : OracleModel.cost_limits =
    { c_max_rows = bigint c.MaxRows
      c_max_joins = c.MaxJoins |> Option.map bigint |> toOpt
      c_max_group_keys = c.MaxGroupKeys |> Option.map bigint |> toOpt
      c_min_group_size = c.MinGroupSize |> Option.map bigint |> toOpt
      c_timeout_seconds = bigint c.TimeoutSeconds }

let private shuffleList (rng: System.Random) (xs: 'a list) : 'a list =
    let arr = Array.ofList xs

    for i = arr.Length - 1 downto 1 do
        let j = rng.Next(0, i + 1)
        let tmp = arr.[i]
        arr.[i] <- arr.[j]
        arr.[j] <- tmp

    Array.toList arr

let private diamondCoversHost (wide: GrantLevel option) (narrow: GrantLevel option) : bool =
    match narrow, wide with
    | None, _
    | _, Some GrantLevel.RowLevel -> true
    | Some n, Some w -> n = w
    | Some _, None -> false

let private oracleRepoRoot =
    let rec up (dir: DirectoryInfo | null) =
        match dir with
        | null -> failwith "repository root (proofs.json beside Fuaran.DB.slnx) not found above test assembly"
        | d when
            File.Exists(Path.Combine(d.FullName, "proofs.json"))
            && File.Exists(Path.Combine(d.FullName, "Fuaran.DB.slnx"))
            ->
            d.FullName
        | d -> up d.Parent

    up (DirectoryInfo AppContext.BaseDirectory)

let private oracleCorpusDigest () : string =
    let sb = StringBuilder()
    let emit (s: string) = sb.Append(s).Append('\n') |> ignore

    let gs =
        [ { OracleModel.g_class = "a"
            OracleModel.g_level = OracleModel.grant_level.Aggregate }
          { OracleModel.g_class = "a"
            OracleModel.g_level = OracleModel.grant_level.Keyed }
          { OracleModel.g_class = "b"
            OracleModel.g_level = OracleModel.grant_level.RowLevel } ]

    emit (
        sprintf
            "rl=%A,%A,%A"
            (OracleModel.resolve_level gs "a")
            (OracleModel.resolve_level gs "b")
            (OracleModel.resolve_level gs "c")
    )

    let lvls =
        [ OracleModel.opt.ONone
          OracleModel.opt.OSome OracleModel.grant_level.Aggregate
          OracleModel.opt.OSome OracleModel.grant_level.Keyed
          OracleModel.opt.OSome OracleModel.grant_level.RowLevel ]

    for w in lvls do
        for n in lvls do
            emit (sprintf "cov=%b" (OracleModel.grant_covers w n))

    let lim =
        OracleModel.combine_limits
            [ { l_max_rows = 100I
                l_max_joins = OracleModel.opt.OSome 3I
                l_max_group_keys = OracleModel.opt.OSome 2I
                l_min_group_size = OracleModel.opt.OSome 3I
                l_timeout_seconds = OracleModel.opt.OSome 30I }
              { l_max_rows = 40I
                l_max_joins = OracleModel.opt.OSome 5I
                l_max_group_keys = OracleModel.opt.ONone
                l_min_group_size = OracleModel.opt.OSome 5I
                l_timeout_seconds = OracleModel.opt.OSome 15I } ]

    emit (sprintf "lim=%A" lim)

    emit (
        sprintf
            "diff=%b,%b,%A"
            (OracleModel.check_differencing (OracleModel.opt.OSome 3I) 2I)
            (OracleModel.check_differencing (OracleModel.opt.OSome 3I) 1I)
            (OracleModel.group_agg_output 3I [ "c" ] "c" OracleModel.diff_attack_group)
    )

    let tbl =
        [ [ "pub", OracleModel.val_t.VStr "north"; "k", OracleModel.val_t.VStr "eng" ]
          [ "pub", OracleModel.val_t.VStr "north"; "k", OracleModel.val_t.VStr "ops" ]
          [ "pub", OracleModel.val_t.VStr "north"; "k", OracleModel.val_t.VStr "eng" ] ]

    emit (sprintf "rk=%A" (OracleModel.rollup_by_public_after_keyed "k" "pub" tbl))
    emit (sprintf "jn=%A" (OracleModel.join_right_names [ "a"; "a_right"; "a_right_2" ] [ "a"; "b"; "a"; "a_right" ]))

    let fl = OracleModel.table_flow "staff" "personal" [ "dept"; "salary" ]

    let lp =
        OracleModel.run_lineage_pipeline
            fl
            [ "dept"; "salary" ]
            [ OracleModel.pstep.SFilter [ "dept" ]
              OracleModel.pstep.SGroupBy(
                  [ "dept" ],
                  [ { a_name = "avg_sal"
                      a_fn = OracleModel.agg_kind.AMean
                      a_of = "salary" } ]
              )
              OracleModel.pstep.SProject [ "dept", "d"; "avg_sal", "s" ] ]

    emit (sprintf "lp=%A" lp)

    use sha = SHA256.Create()
    let bytes = Encoding.UTF8.GetBytes(sb.ToString())
    let hash = sha.ComputeHash bytes
    BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant()

let private oracleCases: (string * (unit -> unit)) list =
    [ "policy level: Policy.level and GrantLevel diamond lattice agree with PolicyNoninterference over generated grants",
      fun () ->
          let rng = Random(20261212)
          let allLevels = [ GrantLevel.Aggregate; GrantLevel.Keyed; GrantLevel.RowLevel ]
          let classes = [ "public"; "internal"; "personal"; "restricted" ]

          for _ = 1 to 300 do
              let grants =
                  [ for _ = 1 to rng.Next(0, 10) do
                        yield
                            { Classification = classes.[rng.Next(classes.Length)]
                              Level = allLevels.[rng.Next(allLevels.Length)] } ]

              let modelGrants = toGrants grants

              for cls in classes do
                  let actual = Policy.level grants cls

                  let expected =
                      OracleModel.resolve_level modelGrants cls |> ofOpt |> Option.map ofGrantLevel

                  Expect.equal actual expected (sprintf "Policy.level disagrees on %s with %A" cls grants)

                  let shuffled = shuffleList rng grants
                  Expect.equal (Policy.level shuffled cls) actual "Policy.level must be permutation invariant"

          let optLevels = None :: (allLevels |> List.map Some)

          for wide in optLevels do
              for narrow in optLevels do
                  let oracleWide = wide |> Option.map toGrantLevel |> toOpt
                  let oracleNarrow = narrow |> Option.map toGrantLevel |> toOpt

                  Expect.equal
                      (OracleModel.grant_covers oracleWide oracleNarrow)
                      (diamondCoversHost wide narrow)
                      (sprintf "diamond grant_covers mismatch at (%A, %A)" wide narrow)

          Expect.isFalse
              (OracleModel.grant_covers
                  (OracleModel.opt.OSome OracleModel.grant_level.Aggregate)
                  (OracleModel.opt.OSome OracleModel.grant_level.Keyed))
              "Aggregate must NOT cover Keyed"

          Expect.isFalse
              (OracleModel.grant_covers
                  (OracleModel.opt.OSome OracleModel.grant_level.Keyed)
                  (OracleModel.opt.OSome OracleModel.grant_level.Aggregate))
              "Keyed must NOT cover Aggregate"

          let usesAll =
              [ OracleModel.policy_use.UCarry
                OracleModel.policy_use.UAggInput
                OracleModel.policy_use.UKey
                OracleModel.policy_use.UReturned
                OracleModel.policy_use.UExpose ]

          for wide in optLevels do
              for narrow in optLevels do
                  let ow = wide |> Option.map toGrantLevel |> toOpt
                  let on = narrow |> Option.map toGrantLevel |> toOpt

                  if OracleModel.grant_covers ow on then
                      for bRaw in [ false; true ] do
                          for bAgg in [ false; true ] do
                              for bPick in [ false; true ] do
                                  for bTest in [ false; true ] do
                                      for u in usesAll do
                                          if OracleModel.use_admitted_col on bRaw bAgg bPick bTest u then
                                              Expect.isTrue
                                                  (OracleModel.use_admitted_col ow bRaw bAgg bPick bTest u)
                                                  "use_admitted_col must be monotone in grant_covers"

      "keyed vs aggregate: Policy.admit separates Aggregate and Keyed at Use.Key and Min/Max/Median results",
      fun () ->
          let aggOnlyPersonal =
              { Principal = "agg-personal"
                Attributes = north
                Grants =
                  [ grant "personal" GrantLevel.Aggregate
                    grant "internal" GrantLevel.RowLevel
                    grant "public" GrantLevel.RowLevel ] }

          let keyedPersonal =
              { Principal = "keyed-personal"
                Attributes = north
                Grants =
                  [ grant "personal" GrantLevel.Keyed
                    grant "internal" GrantLevel.RowLevel
                    grant "public" GrantLevel.RowLevel ] }

          for fn in [ Min; Max; Median ] do
              let p = [ GroupBy([ "dept" ], [ agg "m" fn "salary" ]); page 5 ]

              match Policy.admitMode AdmitMode.RegisteredTemplate model aggOnlyPersonal (Ref "staff") p with
              | Ok _ -> ()
              | Error r -> failtestf "Aggregate must admit %A in result: %s" fn (Policy.describe r)

              Expect.equal
                  (Policy.admitMode AdmitMode.RegisteredTemplate model keyedPersonal (Ref "staff") p)
                  (Error(PolicyRefusal.KeyInResult("m", staffCol "salary" "personal")))
                  (sprintf "Keyed must refuse %A in result (KeyInResult)" fn)

          let keyThenRegroup =
              [ GroupBy([ "salary" ], [ agg "n" Count "staff_id" ])
                GroupBy([], [ agg "distinct_sals" Count "salary" ])
                page 5 ]

          match Policy.admitMode AdmitMode.RegisteredTemplate model keyedPersonal (Ref "staff") keyThenRegroup with
          | Ok _ -> ()
          | Error r -> failtestf "Keyed must admit salary as GroupBy key + regroup: %s" (Policy.describe r)

          match Policy.admitMode AdmitMode.RegisteredTemplate model aggOnlyPersonal (Ref "staff") keyThenRegroup with
          | Error(PolicyRefusal.AggregateOnly(PolicySite.Step 1, c, _)) ->
              Expect.equal c (staffCol "salary" "personal") "Aggregate refuses Use.Key on salary"
          | other -> failtestf "expected AggregateOnly on Use.Key, got %A" other

          Expect.isTrue
              (OracleModel.use_admitted_col
                  (OracleModel.opt.OSome OracleModel.grant_level.Aggregate)
                  false
                  false
                  true
                  false
                  OracleModel.policy_use.UReturned
               && not (
                   OracleModel.use_admitted_col
                       (OracleModel.opt.OSome OracleModel.grant_level.Keyed)
                       false
                       false
                       true
                       false
                       OracleModel.policy_use.UReturned
               ))
              "model UReturned witness separates Aggregate from Keyed"

      "cost limits: Admitted.Limits matches PolicyNoninterference.combine_limits over generated limits, shuffles, and tightening",
      fun () ->
          let rng = Random(7402)

          let randOpt (lo: int) (hi: int) =
              if rng.Next(3) = 0 then None else Some(rng.Next(lo, hi + 1))

          for _ = 1 to 250 do
              let extra =
                  [ for i = 1 to rng.Next(1, 5) do
                        yield
                            { fullLimit with
                                Name = sprintf "lim-%d" i
                                MaxRows = rng.Next(10, 500)
                                MaxJoins = randOpt 1 6
                                MaxGroupKeys = randOpt 1 6
                                MinGroupSize = randOpt 1 10
                                TimeoutSeconds = randOpt 5 60 } ]

              let specs = fullLimit :: extra
              let modelSpec = modelWith specs

              let hostLimits =
                  match
                      Policy.admitMode
                          AdmitMode.RegisteredTemplate
                          modelSpec
                          hr
                          (Ref "staff")
                          [ Project [ "staff_id", "staff_id" ]; page 1 ]
                  with
                  | Ok a -> a.Limits
                  | Error r -> failtestf "expected hr Project admitted for cost parity: %s" (Policy.describe r)

              let oracleLimits =
                  match OracleModel.combine_limits (specs |> List.map toLimitSpec) with
                  | OracleModel.opt.OSome cl -> ofCostLimits cl
                  | OracleModel.opt.ONone -> failtest "combine_limits returned ONone when fullLimit present"

              Expect.equal hostLimits oracleLimits (sprintf "Admitted.Limits mismatch for %A" specs)

              let shuffledSpecs = shuffleList rng specs
              let shuffledModel = modelWith shuffledSpecs

              let shuffledHost =
                  match
                      Policy.admitMode
                          AdmitMode.RegisteredTemplate
                          shuffledModel
                          hr
                          (Ref "staff")
                          [ Project [ "staff_id", "staff_id" ]; page 1 ]
                  with
                  | Ok a -> a.Limits
                  | Error r -> failtestf "shuffled limit refused: %s" (Policy.describe r)

              Expect.equal shuffledHost hostLimits "Policy.cost must be order-invariant"

              let tighterAdded: LimitSpec =
                  { fullLimit with
                      Name = "tighter"
                      MaxRows = rng.Next(10, 500)
                      MaxJoins =
                          if hostLimits.MaxJoins.IsSome then
                              Some(rng.Next(1, 6))
                          else
                              None
                      MaxGroupKeys =
                          if hostLimits.MaxGroupKeys.IsSome then
                              Some(rng.Next(1, 6))
                          else
                              None
                      MinGroupSize = randOpt 1 12
                      TimeoutSeconds = randOpt 5 60 }

              let clPrev = toCostLimits hostLimits

              let clNext =
                  match OracleModel.combine_limits ((tighterAdded :: specs) |> List.map toLimitSpec) with
                  | OracleModel.opt.OSome x -> x
                  | OracleModel.opt.ONone -> failtest "unexpected ONone"

              Expect.isTrue (OracleModel.limits_tighter clNext clPrev) "combined limits must tighten monotonically"

              let rCnt = bigint (rng.Next(1, 600))
              let jCnt = bigint (rng.Next(0, 7))
              let kCnt = bigint (rng.Next(0, 7))

              if OracleModel.cost_admitted clNext rCnt jCnt kCnt then
                  Expect.isTrue (OracleModel.cost_admitted clPrev rCnt jCnt kCnt) "cost_admitted must be monotone"

          // Documented boundary: adding MaxJoins = Some 3 to None widens join limit from 0 to 3.
          let baseNoJoin: OracleModel.limit_spec =
              { OracleModel.l_max_rows = 50I
                OracleModel.l_max_joins = OracleModel.opt.ONone
                OracleModel.l_max_group_keys = OracleModel.opt.ONone
                OracleModel.l_min_group_size = OracleModel.opt.ONone
                OracleModel.l_timeout_seconds = OracleModel.opt.OSome 10I }

          let withJoinCap =
              { baseNoJoin with
                  OracleModel.l_max_joins = OracleModel.opt.OSome 3I }

          match OracleModel.combine_limits [ baseNoJoin ], OracleModel.combine_limits [ withJoinCap; baseNoJoin ] with
          | OracleModel.opt.OSome b, OracleModel.opt.OSome w ->
              Expect.isFalse (OracleModel.cost_admitted b 10I 2I 0I) "None MaxJoins refuses 2 joins"
              Expect.isTrue (OracleModel.cost_admitted w 10I 2I 0I) "None -> Some 3 widens 2 joins"
          | _ -> failtest "expected OSome limits"

      "floor & differencing: D21 group floor noninterference and D29 differencing closure match Policy.admitMode and eval",
      fun () ->
          let rng = Random(7403)

          let vals =
              [ OracleModel.val_t.VNull
                OracleModel.val_t.VInt 10I
                OracleModel.val_t.VInt 25I ]

          for _ = 1 to 200 do
              let floor = bigint (rng.Next(2, 5))
              let nRows = rng.Next(0, 7)

              let grpA =
                  [ for _ in 1..nRows ->
                        [ "c1", vals.[rng.Next(vals.Length)]
                          "agg", OracleModel.val_t.VInt(bigint (rng.Next(1, 100))) ] ]

              let grpB =
                  [ for r in grpA ->
                        let v1 =
                            match r |> List.find (fun (k, _) -> k = "c1") |> snd with
                            | OracleModel.val_t.VNull -> OracleModel.val_t.VNull
                            | _ -> OracleModel.val_t.VInt(bigint (rng.Next(500, 999)))

                        [ "c1", v1; "agg", r |> List.find (fun (k, _) -> k = "agg") |> snd ] ]

              let cntA = OracleModel.contrib_count "c1" grpA

              if cntA < floor then
                  Expect.equal
                      (OracleModel.group_agg_output floor [ "c1" ] "agg" grpA)
                      OracleModel.opt.ONone
                      "group below floor must return ONone"

                  Expect.equal
                      (OracleModel.group_agg_output floor [ "c1" ] "agg" grpB)
                      OracleModel.opt.ONone
                      "presence-equivalent group below floor must also return ONone"

          // D29 witness from PolicyNoninterference.fst vs Policy.admitMode
          Expect.isFalse
              (OracleModel.check_differencing (OracleModel.opt.OSome 3I) 2I)
              "2 classified inputs at floor 3 refused"

          Expect.isTrue
              (OracleModel.check_differencing (OracleModel.opt.OSome 3I) 1I)
              "1 classified input at floor 3 admitted"

          Expect.isTrue
              (OracleModel.check_differencing (OracleModel.opt.OSome 1I) 2I)
              "floor 1 admits 2 classified inputs"

          let twoInputsPipeline =
              [ Derive("a", Case([ Binary(Gt, Col "staff_id", Lit(Int 20)), Col "salary" ], Lit Null))
                Derive("b", Case([ Binary(Gt, Col "staff_id", Lit(Int 30)), Col "salary" ], Lit Null))
                GroupBy([ "dept" ], [ agg "ga" Mean "a"; agg "gb" Mean "b" ])
                page 50 ]

          match Policy.admitMode AdmitMode.RegisteredTemplate model analyst (Ref "staff") twoInputsPipeline with
          | Error(PolicyRefusal.DifferencingRisk _) -> ()
          | other -> failtestf "expected DifferencingRisk on two classified inputs at floor 3, got %A" other

          let oneAllNullInput =
              [ Derive("none_sal", Case([ Binary(Gt, Col "staff_id", Lit(Int 100)), Col "salary" ], Lit Null))
                GroupBy([ "dept" ], [ agg "m" Count "none_sal" ])
                page 50 ]

          match Policy.admitMode AdmitMode.RegisteredTemplate model analyst (Ref "staff") oneAllNullInput with
          | Error r -> failtestf "D21 single all-null input must admit in RegisteredTemplate: %s" (Policy.describe r)
          | Ok a ->
              match eval tables (Ref "staff") a.Pipeline with
              | Ok t ->
                  Expect.equal
                      (Table.rowCount t)
                      0
                      "D21 single classified input with 0 non-null contributors drops groups below floor 3"
              | Error e -> failtestf "eval failed: %A" e

          let atOneModel = modelWith [ { fullLimit with MinGroupSize = Some 1 } ]

          match Policy.admitMode AdmitMode.RegisteredTemplate atOneModel analyst (Ref "staff") oneAllNullInput with
          | Error r -> failtestf "D21 at floor 1 must admit: %s" (Policy.describe r)
          | Ok a ->
              match eval tables (Ref "staff") a.Pipeline with
              | Ok t ->
                  Expect.equal
                      (t.Columns |> List.head |> Sample.cells |> List.sort)
                      [ Str "eng"; Str "legal"; Str "ops"; Str "sales" ]
                      "D21 at floor 1 retains all 4 groups"
              | Error e -> failtestf "eval failed: %A" e

          let multiInputAllZeroGrp =
              [ [ "c1", OracleModel.val_t.VNull
                  "c2", OracleModel.val_t.VInt 1I
                  "agg", OracleModel.val_t.VInt 5I ]
                [ "c1", OracleModel.val_t.VNull
                  "c2", OracleModel.val_t.VInt 2I
                  "agg", OracleModel.val_t.VInt 7I ] ]

          Expect.equal
              (OracleModel.group_agg_output 2I [ "c1"; "c2" ] "agg" multiInputAllZeroGrp)
              (OracleModel.opt.OSome 12I)
              "D21 multi-input all_zero_or_at_floor keeps c1=0 when c2 reaches floor 2"

      "keyed invariance: rollup_by_public_after_keyed, count_distinct, filter_presence, and equi_join are invariant under presence-preserving Keyed bijections",
      fun () ->
          let rng = Random(7404)
          let pubs = [ OracleModel.val_t.VStr "north"; OracleModel.val_t.VStr "south" ]
          let keys = [ "k1"; "k2"; "k3"; "k4" ]

          for _ = 1 to 150 do
              let perm = shuffleList rng keys |> List.zip keys |> Map.ofList

              let fwd (v: OracleModel.val_t) =
                  match v with
                  | OracleModel.val_t.VStr s when perm.ContainsKey s -> OracleModel.val_t.VStr perm.[s]
                  | other -> other

              let rows =
                  [ for _ = 1 to rng.Next(0, 12) do
                        let p = pubs.[rng.Next(pubs.Length)]

                        let k =
                            if rng.Next(4) = 0 then
                                OracleModel.val_t.VNull
                            else
                                OracleModel.val_t.VStr keys.[rng.Next(keys.Length)]

                        yield [ "pub", p; "k", k ] ]

              let mapped = OracleModel.map_table_cols fwd [ "k" ] rows

              Expect.equal
                  (OracleModel.rollup_by_public_after_keyed "k" "pub" mapped)
                  (OracleModel.rollup_by_public_after_keyed "k" "pub" rows)
                  "rollup_by_public_after_keyed must be bijection-invariant"

              Expect.equal
                  (OracleModel.count_distinct_vals (mapped |> List.map (OracleModel.lookup_col "k")))
                  (OracleModel.count_distinct_vals (rows |> List.map (OracleModel.lookup_col "k")))
                  "count_distinct_vals must be bijection-invariant"

              Expect.equal
                  ((OracleModel.filter_presence "k" mapped).Length)
                  ((OracleModel.filter_presence "k" rows).Length)
                  "filter_presence cardinality must be bijection-invariant"

              let joinedOrig = OracleModel.equi_join_pairs "k" "k" rows rows
              let joinedMapped = OracleModel.equi_join_pairs "k" "k" mapped mapped
              Expect.equal joinedMapped.Length joinedOrig.Length "equi_join_pairs count must be bijection-invariant"

          // Host DataFrame/eval witness: swapping Keyed dept strings preserves public region rollup.
          let staffTbl = tables.["staff"]

          let swappedStaffTbl =
              { staffTbl with
                  Columns =
                      (staffTbl.Schema, staffTbl.Columns)
                      ||> List.map2 (fun fld c ->
                          if fld.Name = "dept" then
                              Sample.cells c
                              |> List.map (function
                                  | Str "eng" -> Str "ops"
                                  | Str "ops" -> Str "eng"
                                  | other -> other)
                              |> Sample.column fld.Name fld.Type
                          else
                              c) }

          let rollupPipeline =
              [ Filter(Binary(Eq, Col "region", str "north"))
                GroupBy([ "region"; "dept" ], [ agg "n" Count "staff_id" ])
                GroupBy([ "region" ], [ agg "dept_groups" Count "dept"; agg "headcount" Sum "n" ]) ]

          match
              eval tables (Ref "staff") rollupPipeline,
              eval (tables |> Map.add "staff" swappedStaffTbl) (Ref "staff") rollupPipeline
          with
          | Ok origRes, Ok swappedRes ->
              Expect.equal
                  (swappedRes.Columns |> List.map Sample.cells)
                  (origRes.Columns |> List.map Sample.cells)
                  "DataFrame rollup invariant under dept bijection"
          | e1, e2 -> failtestf "eval failed: %A / %A" e1 e2

          // Non-vacuity of Sum counterexample on Keyed column:
          Expect.notEqual
              (OracleModel.sum_col
                  "k"
                  (OracleModel.map_table_cols OracleModel.swap_int_10_99 [ "k" ] [ [ "k", OracleModel.val_t.VInt 10I ] ]))
              (OracleModel.sum_col "k" [ [ "k", OracleModel.val_t.VInt 10I ] ])
              "Sum on a Keyed column is NOT bijection-invariant"

      "join renaming: DataFrame.joinRightNames matches PolicyNoninterference.join_right_names on generated and colliding schemas",
      fun () ->
          let rng = Random(7405)

          let adversarial =
              [ [], []
                [ "a" ], [ "a" ]
                [ "a"; "a_right"; "a_right_2" ], [ "a"; "a_right"; "a" ]
                [ "a"; "a_right"; "b" ], [ "a"; "a_right"; "a_right_2"; "b" ]
                [ "x"; "x_right"; "x_right_2"; "x_right_3" ], [ "x"; "x_right_2"; "x" ] ]

          let stems = [ "id"; "dept"; "salary"; "id_right"; "dept_right_2" ]

          let generated =
              [ for _ = 1 to 350 do
                    let mk () =
                        [ for _ in 1 .. rng.Next(0, 7) -> stems.[rng.Next(stems.Length)] ]
                        |> List.distinct

                    yield mk (), mk () ]

          for left, right in adversarial @ generated do
              let host = DataFrame.joinRightNames left right
              let oracle = OracleModel.join_right_names left right
              Expect.equal host oracle (sprintf "joinRightNames mismatch for (%A, %A)" left right)
              Expect.equal host.Length right.Length "renamed length must match right schema length"

              if OracleModel.no_repeats left && OracleModel.no_repeats right then
                  Expect.isTrue
                      (OracleModel.no_repeats (left @ host))
                      (sprintf "left @ host contains duplicates for (%A, %A): %A" left right host)

      "safe aggregate & lineage: AdmitMode.AdHoc, fail-closed lin_of, and pipeline lineage totality match Policy.admitMode",
      fun () ->
          let safeAdHocPipeline =
              [ Filter(Binary(Eq, Col "region", str "north"))
                GroupBy([ "dept" ], [ agg "avg_sal" Mean "salary" ])
                Project [ "dept", "d"; "avg_sal", "s" ]
                Sort [ Slot.Lit "d", Asc ]
                page 10 ]

          match Policy.admitMode AdmitMode.AdHoc model analyst (Ref "staff") safeAdHocPipeline with
          | Ok _ -> ()
          | Error r -> failtestf "canonical SafeAggregate pipeline must admit in AdHoc: %s" (Policy.describe r)

          let twoGroupBys =
              [ GroupBy([ "region"; "dept" ], [ agg "s" Sum "salary" ])
                GroupBy([ "region" ], [ agg "total" Sum "s" ])
                page 10 ]

          match Policy.admitMode AdmitMode.AdHoc model analyst (Ref "staff") twoGroupBys with
          | Error(PolicyRefusal.NonSafeAggregate _) -> ()
          | other -> failtestf "second GroupBy must be refused by SafeAggregate in AdHoc, got %A" other

          match Policy.admitMode AdmitMode.RegisteredTemplate model analyst (Ref "staff") twoGroupBys with
          | Ok _ -> ()
          | Error r -> failtestf "RegisteredTemplate must admit two-stage GroupBy: %s" (Policy.describe r)

          let postGroupDerive =
              [ GroupBy([ "dept" ], [ agg "avg_sal" Mean "salary" ])
                Derive("k", Binary(Mul, Col "avg_sal", Lit(Int 2)))
                page 10 ]

          match Policy.admitMode AdmitMode.AdHoc model analyst (Ref "staff") postGroupDerive with
          | Error(PolicyRefusal.NonSafeAggregate _) -> ()
          | other -> failtestf "post-GroupBy Derive must be refused in AdHoc, got %A" other

          // Check matching oracle check_safe_steps & run_lineage_pipeline & fail-closed lin_of
          let grants = toGrants analyst.Grants
          let fl0 = OracleModel.table_flow "staff" "personal" [ "dept"; "salary" ]

          Expect.equal
              (OracleModel.lin_of fl0 "missing_col")
              OracleModel.opt.ONone
              "lin_of fails closed on unknown column"

          match Policy.admitMode AdmitMode.AdHoc model hr (Ref "staff") [ Project [ "missing_col", "x" ]; page 5 ] with
          | Error(PolicyRefusal.Pipeline(PipelineRefusal.UnknownColumn _)) -> ()
          | other -> failtestf "host must fail closed on unknown column, got %A" other

          let fl1 =
              match OracleModel.advance_flow fl0 (OracleModel.pstep.SFilter [ "dept" ]) with
              | OracleModel.opt.OSome x -> x
              | _ -> failtest "filter flow failed"

          let gbStep =
              OracleModel.pstep.SGroupBy(
                  [ "dept" ],
                  [ { a_name = "avg_sal"
                      a_fn = OracleModel.agg_kind.AMean
                      a_of = "salary" } ]
              )

          let fl2 =
              match OracleModel.advance_flow fl1 gbStep with
              | OracleModel.opt.OSome x -> x
              | _ -> failtest "groupby flow failed"

          Expect.isTrue
              (OracleModel.check_safe_steps
                  grants
                  false
                  OracleModel.safe_stage.PreGroup
                  [ OracleModel.pstep.SFilter [ "dept" ], fl0
                    gbStep, fl1
                    OracleModel.pstep.SProject [ "dept", "d"; "avg_sal", "s" ], fl2 ])
              "valid AdHoc sequence passes check_safe_steps"

          Expect.isFalse
              (OracleModel.check_safe_steps grants false OracleModel.safe_stage.PreGroup [ gbStep, fl0; gbStep, fl2 ])
              "double GroupBy fails check_safe_steps"

          let rightFl = OracleModel.table_flow "depts" "internal" [ "dept"; "budget" ]

          let linPipe =
              [ OracleModel.pstep.SJoin(OracleModel.join_kind.JInner, [ "dept" ], [ "dept" ], rightFl)
                gbStep
                OracleModel.pstep.SProject [ "dept", "d"; "avg_sal", "s" ] ]

          match OracleModel.run_lineage_pipeline fl0 [ "dept"; "salary" ] linPipe with
          | OracleModel.opt.OSome(endFl, endCols) ->
              Expect.isTrue
                  (OracleModel.has_lineage endFl endCols)
                  "lineage must be total across join + groupby + project"
          | OracleModel.opt.ONone -> failtest "expected lineage pipeline to succeed"

      "fingerprint: PolicyNoninterference answers its fixed corpus identically",
      fun () ->
          let expected = "2751a8cf7527a39dfcda693038f68bd9229150e965eb9d119d1b3e6f1043c088"
          let actual = oracleCorpusDigest ()
          Expect.equal actual expected (sprintf "oracle corpus digest drifted (actual=%s)" actual)

      "go-red, grant_covers_diamond_incomparable: a linear None < Keyed < Aggregate rank mutant is refused by grant_covers and Policy.admit",
      fun () ->
          let brokenLinearCovers wide narrow =
              let rank =
                  function
                  | None -> 0
                  | Some GrantLevel.Keyed -> 1
                  | Some GrantLevel.Aggregate -> 2
                  | Some GrantLevel.RowLevel -> 3

              rank wide >= rank narrow

          let wide = Some GrantLevel.Aggregate
          let narrow = Some GrantLevel.Keyed
          Expect.isTrue (brokenLinearCovers wide narrow) "mutant claims Aggregate covers Keyed"
          Expect.isFalse (diamondCoversHost wide narrow) "diamond model refuses Aggregate >= Keyed"

          Expect.isFalse
              (OracleModel.grant_covers
                  (OracleModel.opt.OSome OracleModel.grant_level.Aggregate)
                  (OracleModel.opt.OSome OracleModel.grant_level.Keyed))
              "oracle refuses linear mutant"

      "go-red, resolve_level_precedence: a first-match-wins grant lookup mutant is refused by Policy.level and resolve_level",
      fun () ->
          let firstMatchLevel (gs: Grant list) cls =
              gs
              |> List.tryPick (fun g -> if g.Classification = cls then Some g.Level else None)

          let grants = [ grant "x" GrantLevel.Aggregate; grant "x" GrantLevel.Keyed ]
          Expect.equal (firstMatchLevel grants "x") (Some GrantLevel.Aggregate) "mutant takes first"
          Expect.equal (Policy.level grants "x") (Some GrantLevel.Keyed) "Policy.level prefers Keyed over Aggregate"

          Expect.equal
              (OracleModel.resolve_level (toGrants grants) "x"
               |> ofOpt
               |> Option.map ofGrantLevel)
              (Some GrantLevel.Keyed)
              "oracle prefers Keyed"

      "go-red, cost_admitted_monotone: a max-instead-of-min MaxRows combiner mutant breaks limits_tighter and Admitted.Limits",
      fun () ->
          let mutantMaxRows (specs: LimitSpec list) = specs |> List.map _.MaxRows |> List.max
          let sTight = { fullLimit with MaxRows = 10 }
          let sLoose = { fullLimit with MaxRows = 100 }
          Expect.equal (mutantMaxRows [ sTight; sLoose ]) 100 "mutant picks max (loosens)"

          let combined =
              match OracleModel.combine_limits [ toLimitSpec sTight; toLimitSpec sLoose ] with
              | OracleModel.opt.OSome x -> x
              | _ -> failtest "expected limits"

          Expect.equal combined.c_max_rows 10I "oracle picks min (tightens)"

          let hostLimits =
              (Policy.admitMode
                  AdmitMode.RegisteredTemplate
                  (modelWith [ sTight; sLoose ])
                  hr
                  (Ref "staff")
                  [ Project [ "staff_id", "staff_id" ]; page 1 ]
               |> Result.defaultWith (fun r -> failtestf "%s" (Policy.describe r)))
                  .Limits

          Expect.equal hostLimits.MaxRows 10 "host picks min (tightens)"

      "go-red, single_record_noninterference_below_floor: a row-count-instead-of-nonnull floor mutant breaks D21 below-floor invariance",
      fun () ->
          let brokenCountRows (grp: list<(string * OracleModel.val_t) list>) = bigint grp.Length

          let allNullTwoRows =
              [ [ "c", OracleModel.val_t.VNull; "agg", OracleModel.val_t.VInt 5I ]
                [ "c", OracleModel.val_t.VNull; "agg", OracleModel.val_t.VInt 7I ] ]

          let belowFloorOne =
              [ [ "c", OracleModel.val_t.VInt 1I; "agg", OracleModel.val_t.VInt 5I ] ]

          Expect.equal (brokenCountRows allNullTwoRows) 2I "broken row count treats 2 null rows as meeting floor 2"

          Expect.equal
              (OracleModel.group_agg_output 2I [ "c" ] "agg" allNullTwoRows)
              OracleModel.opt.ONone
              "single-input all-null group below floor 2 is dropped"

          Expect.equal
              (OracleModel.group_agg_output 2I [ "c" ] "agg" belowFloorOne)
              OracleModel.opt.ONone
              "single non-null count 1 < floor 2 is dropped"

      "go-red, differencing_closure_closes_two_agg_attack: an unguarded two-input differencing mutant is refused by check_differencing and DifferencingRisk",
      fun () ->
          let brokenDifferencing (_floor: OracleModel.opt<bigint>) (_distinctInputs: bigint) = true
          Expect.isTrue (brokenDifferencing (OracleModel.opt.OSome 3I) 2I) "mutant allows two-input differencing"

          Expect.isFalse
              (OracleModel.check_differencing (OracleModel.opt.OSome 3I) 2I)
              "oracle refuses two-input differencing at floor 3"

      "go-red, keyed_rollup_bijection_invariant: a non-bijective collapsing map breaks rollup_by_public_after_keyed invariance",
      fun () ->
          let collapse _ = OracleModel.val_t.VStr "same"

          let t =
              [ [ "pub", OracleModel.val_t.VStr "n"; "k", OracleModel.val_t.VStr "a" ]
                [ "pub", OracleModel.val_t.VStr "n"; "k", OracleModel.val_t.VStr "b" ] ]

          let orig = OracleModel.rollup_by_public_after_keyed "k" "pub" t

          let broken =
              OracleModel.rollup_by_public_after_keyed "k" "pub" (OracleModel.map_table_cols collapse [ "k" ] t)

          Expect.notEqual broken orig "non-bijective collapse changes distinct key-group counts"

      "go-red, join_right_names_properties: a naive suffixer without taken tracking creates duplicate column names",
      fun () ->
          let naiveJoinRight (left: string list) (right: string list) =
              let s = Set.ofList left
              right |> List.map (fun r -> if s.Contains r then r + "_right" else r)

          let left = [ "a"; "a_right" ]
          let right = [ "a" ]
          let bad = naiveJoinRight left right
          Expect.isFalse (OracleModel.no_repeats (left @ bad)) "naive suffixing collides with existing a_right"
          let good = DataFrame.joinRightNames left right
          Expect.isTrue (OracleModel.no_repeats (left @ good)) "shipped joinRightNames avoids existing a_right"
          Expect.equal good (OracleModel.join_right_names left right) "oracle and host agree on _right_2"

      "go-red, safe_steps_never_admit_second_groupby: a permissive AdHoc mutant admitting a second GroupBy disagrees with check_safe_steps and Policy.admitMode",
      fun () ->
          let permissiveSecondGroupBy = true
          let fl0 = OracleModel.table_flow "staff" "personal" [ "dept"; "salary" ]

          let gb =
              OracleModel.pstep.SGroupBy(
                  [ "dept" ],
                  [ { a_name = "s"
                      a_fn = OracleModel.agg_kind.ASum
                      a_of = "salary" } ]
              )

          let oracleAdmits =
              OracleModel.check_safe_steps
                  (toGrants analyst.Grants)
                  false
                  OracleModel.safe_stage.PreGroup
                  [ gb, fl0; gb, fl0 ]

          Expect.isTrue permissiveSecondGroupBy "mutant admits double GroupBy"
          Expect.isFalse oracleAdmits "oracle check_safe_steps refuses second GroupBy" ]

[<Tests>]
let oracleTests =
    testList "Proofs.Oracle" [ for name, fn in oracleCases -> testCase name fn ]

let private ladderLevels = set [ "proved"; "tested"; "assumed"; "policy" ]

let private ladderClasses =
    set
        [ "domain-obligation"
          "model-bridge"
          "premise"
          "host-premise"
          "witness-obligation" ]

let private jsonText (e: JsonElement) : string =
    if e.ValueKind = JsonValueKind.String then
        e.GetString() |> Option.ofObj |> Option.defaultValue ""
    else
        ""

let private jsonStr (e: JsonElement) (name: string) : string option =
    match e.TryGetProperty name with
    | true, v when v.ValueKind = JsonValueKind.String -> Some(jsonText v)
    | _ -> None

let private jsonStrings (e: JsonElement) (name: string) : string list =
    match e.TryGetProperty name with
    | true, v when v.ValueKind = JsonValueKind.Array -> [ for x in v.EnumerateArray() -> jsonText x ]
    | _ -> []

let private ladderAgreesName = "Proofs.Ladder: proofs.json agrees with this tree"

let private ladderOracleIndependentName =
    "Proofs.Ladder: oracle Custard.fsproj is independent and PolicyNoninterference.fs contains no admits or failwith"

let private ladderOracleIndependentRedName =
    "Proofs.Ladder go-red: a ProjectReference or PackageReference other than FSharp.Core in Custard.fsproj is refused"

let rec private checkLadder (root: string) (ladderText: string) (extraLadderCaseNames: string list) : string list =
    let failures = ResizeArray<string>()
    let fail (s: string) = failures.Add s

    let exists (relative: string) =
        File.Exists(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)))

    let roster =
        use mdoc =
            JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "proofs", "modules.json")))

        [ for m in mdoc.RootElement.GetProperty("modules").EnumerateArray() ->
              jsonText (m.GetProperty "module"), jsonText (m.GetProperty "kind") ]

    use doc = JsonDocument.Parse ladderText
    let ladder = doc.RootElement

    if jsonStr ladder "kind" <> Some "proofs" then
        fail "the ladder's kind is not \"proofs\""

    if (jsonStr ladder "subject" |> Option.defaultValue "") = "" then
        fail "the ladder names no subject"

    let claims =
        match ladder.TryGetProperty "claims" with
        | true, c when c.ValueKind = JsonValueKind.Array -> [ for x in c.EnumerateArray() -> x ]
        | _ ->
            fail "the ladder has no claims array"
            []

    for duplicate in
        claims
        |> List.choose (fun c -> jsonStr c "id")
        |> List.countBy id
        |> List.filter (fun (_, n) -> n > 1)
        |> List.map fst do
        fail (sprintf "row id %s is not unique" duplicate)

    let casesOf (family: string) : string list option =
        match family with
        | "Proofs.Oracle" -> Some(oracleCases |> List.map fst)
        | "Proofs.Ladder" ->
            Some(
                ladderAgreesName
                :: ladderOracleIndependentName
                :: ladderOracleIndependentRedName
                :: extraLadderCaseNames
            )
        | _ -> None

    let named = ResizeArray<string * string>()

    for c in claims do
        let id = jsonStr c "id" |> Option.defaultValue "<no id>"
        let level = jsonStr c "level" |> Option.defaultValue ""

        if not (ladderLevels.Contains level) then
            fail (sprintf "%s: level %A is not one of proved | tested | assumed | policy" id level)

        for field in [ "statement"; "boundary" ] do
            if (jsonStr c field |> Option.defaultValue "").Trim() = "" then
                fail (sprintf "%s: %s is empty" id field)

        match jsonStr c "phase" with
        | Some phase when not (Regex.IsMatch(phase, "^[a-z0-9-]+#[0-9]+$")) ->
            fail (sprintf "%s: phase %A is not <side>#<number>" id phase)
        | _ -> ()

        match c.TryGetProperty "evidence" with
        | false, _ -> fail (sprintf "%s: no evidence" id)
        | true, ev ->
            match level with
            | "proved" ->
                let modelPath = jsonStr ev "model" |> Option.defaultValue ""

                if not (modelPath.StartsWith "proofs/" && modelPath.EndsWith ".fst" && exists modelPath) then
                    fail (sprintf "%s: model %A is not a model under proofs/" id modelPath)
                else
                    let moduleName = modelPath.Substring(7, modelPath.Length - 11)

                    if not (roster |> List.exists (fun (m, _) -> m = moduleName)) then
                        fail (sprintf "%s: model %s is not on the roster (proofs/modules.json)" id moduleName)

                    let text =
                        File.ReadAllText(Path.Combine(root, modelPath.Replace('/', Path.DirectorySeparatorChar)))

                    for name in (jsonStr ev "theorem" |> Option.toList) @ jsonStrings ev "supporting" do
                        named.Add(moduleName, name)

                        if not (Regex.IsMatch(text, sprintf "(?m)^(let rec |let |val )%s\\b" (Regex.Escape name))) then
                            fail (sprintf "%s: %s is not a top-level declaration of %s" id name modelPath)

                    if jsonStr ev "theorem" = None then
                        fail (sprintf "%s: a proved row names no theorem" id)

                match jsonStr ev "prover" with
                | Some prover when not (exists prover) -> fail (sprintf "%s: prover %A does not exist" id prover)
                | _ -> ()
            | "tested" ->
                let family = jsonStr ev "family" |> Option.defaultValue ""

                match casesOf family with
                | None -> fail (sprintf "%s: family %A is not one this tree holds" id family)
                | Some known ->
                    let cs = jsonStrings ev "cases"

                    if cs.IsEmpty then
                        fail (sprintf "%s: a tested row names no cases" id)

                    for caseName in cs do
                        if not (List.contains caseName known) then
                            fail (sprintf "%s: case %A is not in family %s" id caseName family)

                for field in [ "host"; "model"; "artifact" ] do
                    match jsonStr ev field with
                    | Some p when not (exists p) -> fail (sprintf "%s: %s %A does not exist" id field p)
                    | _ -> ()
            | "assumed" ->
                if (jsonStr ev "assumption" |> Option.defaultValue "").Trim() = "" then
                    fail (sprintf "%s: an assumed row states no assumption" id)

                if not (ladderClasses.Contains(jsonStr c "class" |> Option.defaultValue "")) then
                    fail (sprintf "%s: an assumed row's class is not one of the closed set" id)

                if (jsonStr c "closes" |> Option.defaultValue "").Trim() = "" then
                    fail (sprintf "%s: an assumed row does not say what closes it" id)
            | "policy" ->
                match jsonStr ev "document" with
                | Some d when exists d -> ()
                | d -> fail (sprintf "%s: document %A does not exist" id d)
            | _ -> ()

    for m, kind in roster do
        if kind = "extracted" || kind = "proofOnly" then
            let mine = named |> Seq.filter (fun (mdl, _) -> mdl = m) |> Seq.map snd |> Set.ofSeq

            if mine.IsEmpty then
                fail (sprintf "model %s is on the roster and has no proved row" m)

            let modelText = File.ReadAllText(Path.Combine(root, "proofs", m + ".fst"))

            for lm in Regex.Matches(modelText, @"(?ms)^let (?:rec )?(\w+)\b[^=]*?:\s*Lemma\b") do
                let lemmaName = lm.Groups.[1].Value

                if not (mine.Contains lemmaName) then
                    fail (sprintf "lemma %s of model %s is named by no proved row" lemmaName m)

    List.ofSeq failures

let private checkOracleProjectIndependence (fsprojText: string) (extractedText: string) : string list =
    let errs = ResizeArray<string>()

    if Regex.IsMatch(fsprojText, "<ProjectReference\\b") then
        errs.Add "Custard.fsproj contains a ProjectReference"

    for m in Regex.Matches(fsprojText, "<PackageReference\\b[^>]*Include=\"([^\"]+)\"") do
        let pkg = m.Groups.[1].Value

        if pkg <> "FSharp.Core" then
            errs.Add(sprintf "Custard.fsproj references non-FSharp.Core package %s" pkg)

    if Regex.IsMatch(extractedText, @"\b(failwith|failwithf|admit|assume)\b") then
        errs.Add "extracted oracle contains failwith/admit/assume"

    if Regex.IsMatch(extractedText, @"\bFuaran\.DB\b") then
        errs.Add "extracted oracle references production namespace Fuaran.DB"

    List.ofSeq errs

let private ladderRedMutations: (string * (string -> string)) list =
    [ "a theorem that is not declared",
      fun t -> t.Replace("\"theorem\": \"join_right_names_properties\"", "\"theorem\": \"join_right_names_bogus\"")
      "a lemma no row names", fun t -> t.Replace("\"pipeline_lineage_total_aux\"", "\"run_lineage_pipeline\"")
      "a level outside the closed set", fun t -> t.Replace("\"level\": \"policy\"", "\"level\": \"guessed\"")
      "a case the family does not hold",
      fun t ->
          t.Replace(
              "fingerprint: PolicyNoninterference answers its fixed corpus identically",
              "fingerprint: a case nobody wrote"
          )
      "a family this tree does not hold",
      fun t -> t.Replace("\"family\": \"Proofs.Ladder\"", "\"family\": \"Suite:Nowhere\"")
      "a model off the roster",
      fun t -> t.Replace("\"model\": \"proofs/PolicyNoninterference.fst\"", "\"model\": \"proofs/check.ps1\"")
      "an assumption with no class", fun t -> t.Replace("\"class\": \"premise\"", "\"class\": \"hope\"")
      "a document that does not exist",
      fun t -> t.Replace("\"document\": \"DECISIONS.md\"", "\"document\": \"NO_SUCH_DOC.md\"")
      "an empty boundary",
      fun t ->
          Regex.Replace(
              t,
              "\"boundary\": \"[^\"]+\"",
              "\"boundary\": \"\"",
              RegexOptions.None,
              TimeSpan.FromSeconds 5.0
          ) ]

let private ladderGoRedNames =
    ladderRedMutations
    |> List.map (fun (what, _) -> sprintf "Proofs.Ladder go-red: %s is refused" what)

[<Tests>]
let ladderTests =
    let ladderText =
        lazy (File.ReadAllText(Path.Combine(oracleRepoRoot, "proofs.json")))

    let csprojText =
        lazy (File.ReadAllText(Path.Combine(oracleRepoRoot, "proofs", "oracle", "Custard.fsproj")))

    let extractedText =
        lazy (File.ReadAllText(Path.Combine(oracleRepoRoot, "proofs", "oracle", "PolicyNoninterference.fs")))

    testList
        "Proofs.Ladder"
        [ testCase ladderAgreesName
          <| fun () ->
              Expect.isEmpty
                  (checkLadder oracleRepoRoot ladderText.Value ladderGoRedNames)
                  "proofs.json ladder check failed"

          for what, mutate in ladderRedMutations do
              let name = sprintf "Proofs.Ladder go-red: %s is refused" what

              testCase name
              <| fun () ->
                  let mutated = mutate ladderText.Value
                  Expect.notEqual mutated ladderText.Value "the ladder mutation must change proofs.json"

                  Expect.isNonEmpty
                      (checkLadder oracleRepoRoot mutated ladderGoRedNames)
                      "mutated ladder must be refused"

          testCase ladderOracleIndependentName
          <| fun () ->
              Expect.isEmpty
                  (checkOracleProjectIndependence csprojText.Value extractedText.Value)
                  "Custard oracle independence check failed"

          testCase ladderOracleIndependentRedName
          <| fun () ->
              let badProj =
                  csprojText.Value.Replace(
                      "</Project>",
                      "  <ItemGroup><ProjectReference Include=\"../../src/Fuaran.DB/Fuaran.DB.fsproj\" /></ItemGroup>\n</Project>"
                  )

              Expect.isNonEmpty
                  (checkOracleProjectIndependence badProj extractedText.Value)
                  "ProjectReference inside Custard.fsproj must be refused" ]
