/// The value lookup (Phase 39, DECISIONS.md D37): the declaration and its rules, the wire and the
/// projection carrying it, the request built from it, the policy over it, the bound and its truncation
/// flag, the search text read literally, where each dialect lowers each comparison, and the lookup run
/// end to end in process against DuckDB.
module Fuaran.DB.Tests.ValueLookupTests

open Expecto
open Fuaran.Core
open Fuaran.Compute
open Fuaran.DB
open Fuaran.DB.Provider
open Fuaran.DB.Dialect
open Fuaran.DB.Conformance
open Fuaran.DB.Session

// ---- a model of accounts: a personal name and a public region, each declared for lookup ----

let private column (id: string) (name: string) (ty: ColumnType) (cls: string) : ModelNode =
    Sample.leaf id (NodeKind.Column(ColumnSpec.create name name ty cls))

let private lookupNode (id: string) (columnId: string) (maxValues: int) : ModelNode =
    Sample.leaf
        id
        (NodeKind.Lookup
            { Name = id
              ColumnId = columnId
              MaxValues = maxValues })

let private limit (maxRows: int) : ModelNode =
    Sample.leaf
        "l:accounts"
        (NodeKind.Limit
            { LimitSpec.rows "accounts" maxRows with
                MaxGroupKeys = Some 1
                TimeoutSeconds = Some 30 })

let private accountsWith (extra: ModelNode list) (maxRows: int) : ModelNode =
    { Id = "m:accounts"
      Kind =
        NodeKind.Model
            { Name = "accounts"
              Classifications = [ "public"; "personal" ]
              Recordable = [ "public" ] }
      Children =
        [ { Id = "s:crm"
            Kind = NodeKind.Source { Name = "crm"; Fingerprint = None }
            Children =
              [ { Id = "t:accounts"
                  Kind =
                    NodeKind.Table
                        { Name = "accounts"
                          Physical = "accounts" }
                  Children =
                    [ column "c:acct.id" "id" IntType "public"
                      column "c:acct.name" "name" StringType "personal"
                      column "c:acct.region" "region" StringType "public"
                      column "c:acct.tier" "tier" IntType "public"
                      Sample.leaf
                          "p:accounts.open"
                          (NodeKind.RowPolicy
                              { Name = "open regions"
                                Predicate = Binary(Ne, Col "region", Lit(Str "restricted")) })
                      limit maxRows ]
                    @ extra } ] } ] }

let private declared =
    [ lookupNode "u:acct.name" "c:acct.name" 3
      lookupNode "u:acct.region" "c:acct.region" 10 ]

let private model = accountsWith declared 100

let private rows: Map<string, Table> =
    let names =
        [ "Acme Ltd", "north"
          "ACME Holdings", "south"
          "Acme_Corp", "north"
          "Acme%Co", "south"
          "AcmeXCorp", "north"
          "Acme Ltd", "south"
          "Beta", "north"
          "Acme Hidden", "restricted" ]

    let n = List.length names

    Map.ofList
        [ "accounts",
          { Schema = Sample.fields [ "id", IntType; "name", StringType; "region", StringType; "tier", IntType ]
            Columns =
              [ Sample.column "id" IntType [ for i in 1..n -> Int i ]
                Sample.column "name" StringType (names |> List.map (fst >> Str))
                Sample.column "region" StringType (names |> List.map (snd >> Str))
                Sample.column "tier" IntType [ for i in 1..n -> Int(i % 3) ] ] } ]

let private subject (grants: (string * GrantLevel) list) : Subject =
    { Principal = "analyst"
      Attributes = Map.empty
      Grants = grants |> List.map (fun (c, l) -> { Classification = c; Level = l }) }

let private reader =
    subject [ "public", GrantLevel.RowLevel; "personal", GrantLevel.RowLevel ]

let private ask (column: string) (text: string) (m: LookupMatch) : LookupRequest =
    { Table = "accounts"
      Column = column
      Text = text
      Match = m }

let private refusedWith (code: string) (r: Result<'a, LookupRefusal>) =
    match r with
    | Ok _ -> failtestf "expected %s, and the lookup was not refused" code
    | Error e -> Expect.equal (ValueLookup.code e) code (ValueLookup.describe e)

let private ok (what: string) (r: Result<'a, LookupRefusal>) : 'a =
    match r with
    | Ok v -> v
    | Error e -> failtestf "%s: %s" what (ValueLookup.describe e)

/// The lookup answered over the in-memory reference: the admitted pipeline evaluated over the rows,
/// read back as the answer, as a statement that carried the whole of it would be.
let private reference (lookup: Lookup) (admitted: Admitted) : LookupAnswer =
    match
        PlacementLaws.reference
            { Model = model
              Source = Ref "accounts"
              Pipeline = admitted.Pipeline
              Operands = []
              Bindings = Bindings.none
              Tables = rows }
    with
    | Error e -> failtestf "the reference refused: %A" e
    | Ok table -> ValueLookup.answer lookup [] table |> ok "answer"

let private lookedUp (request: LookupRequest) : LookupAnswer =
    let lookup, admitted = ValueLookup.admit model reader request |> ok "admit"
    reference lookup admitted

let private codes (m: ModelNode) = ModelRules.check m |> List.map _.Code

[<Tests>]
let tests =
    testList
        "value lookup"
        [ testList
              "the declaration"
              [ testCase "a model declaring lookups on text columns of their own table is well formed"
                <| fun _ -> Expect.isEmpty (codes model) "no defect"

                testCase "a lookup is declared per column and is off unless stated"
                <| fun _ ->
                    let table = Model.tryTable "accounts" model |> Option.get |> fst
                    Expect.isSome (Model.lookupOf "c:acct.name" table) "name declared"
                    Expect.isNone (Model.lookupOf "c:acct.tier" table) "tier not declared"
                    let bare = Model.tryTable "orders" Sample.model |> Option.get |> fst
                    Expect.isEmpty (Model.lookups bare) "the worked retail model declares none"

                testCase
                    "the rules refuse a lookup of a foreign column, a non-text column, a bound below one, and a second of one column"
                <| fun _ ->
                    let foreign = accountsWith [ lookupNode "u:x" "c:orders.channel" 5 ] 100
                    Expect.contains (codes foreign) ModelRules.LookupColumn "foreign column"
                    let numeric = accountsWith [ lookupNode "u:x" "c:acct.tier" 5 ] 100
                    Expect.contains (codes numeric) ModelRules.LookupType "non-text column"
                    let unbounded = accountsWith [ lookupNode "u:x" "c:acct.region" 0 ] 100
                    Expect.contains (codes unbounded) ModelRules.LookupBound "bound below one"

                    let twice =
                        accountsWith [ lookupNode "u:x" "c:acct.region" 5; lookupNode "u:y" "c:acct.region" 6 ] 100

                    Expect.contains (codes twice) ModelRules.LookupRepeated "two of one column"

                testCase "a lookup is held by a table and by nothing else"
                <| fun _ ->
                    match
                        ModelOps.apply
                            (ModelOp.Add("s:crm", lookupNode "u:x" "c:acct.region" 5))
                            (ModelOps.ofRoot model)
                    with
                    | Error(ModelRejection.IllegalChild("source", "lookup", _)) -> ()
                    | other -> failtestf "expected an illegal child, got %A" other

                    match
                        ModelOps.apply
                            (ModelOp.Add("t:accounts", lookupNode "u:id" "c:acct.region" 5))
                            (ModelOps.ofRoot (accountsWith [] 100))
                    with
                    | Ok s -> Expect.equal (ModelNode.tryFind "u:id" s.Root |> Option.map _.Id) (Some "u:id") "added"
                    | Error e -> failtestf "refused: %A" e ]

          testList
              "the wire and the projection"
              [ testCase "a lookup node round-trips to its own bytes"
                <| fun _ ->
                    let node = lookupNode "u:acct.name" "c:acct.name" 3
                    let text = ModelWire.encodeNode node

                    Expect.equal
                        text
                        """{"$type":"lookup","column":"c:acct.name","id":"u:acct.name","maxValues":3,"name":"u:acct.name"}"""
                        "canonical"

                    match ModelWire.decodeNode text with
                    | Ok back -> Expect.equal back node "the same node"
                    | Error e -> failtestf "%A" e

                    let state = ModelOps.ofRoot model

                    match ModelWire.decodeState (ModelWire.encodeState state) with
                    | Ok back -> Expect.equal back state "the same state"
                    | Error e -> failtestf "%A" e

                testCase "a model declaring no lookup encodes to the bytes it did before"
                <| fun _ ->
                    let before = ModelWire.encodeState Sample.state

                    let path =
                        System.IO.Path.Combine(CorpusTests.fixturesDir (), "states", "retail.json")

                    Expect.equal before (System.IO.File.ReadAllText path) "the pinned retail state"

                testCase "a peer is shown a lookup only over a column it reads row by row"
                <| fun _ ->
                    let lookupsOf (p: ProjectedModel) =
                        ModelNode.preorder p.Model
                        |> List.choose (fun n ->
                            match n.Kind with
                            | NodeKind.Lookup l -> Some l.ColumnId
                            | _ -> None)

                    let full = ModelProjection.project model reader.Grants
                    Expect.equal (lookupsOf full) [ "c:acct.name"; "c:acct.region" ] "row level on both"
                    Expect.isNone (ModelProjection.fault full) "a projection"

                    for level in [ GrantLevel.Aggregate; GrantLevel.Keyed ] do
                        let narrow =
                            ModelProjection.project
                                model
                                (subject [ "public", GrantLevel.RowLevel; "personal", level ]).Grants

                        Expect.equal (lookupsOf narrow) [ "c:acct.region" ] (sprintf "%A on personal" level)
                        Expect.isNone (ModelProjection.fault narrow) "a projection"

                    let publicOnly =
                        ModelProjection.project model (subject [ "public", GrantLevel.Aggregate ]).Grants

                    Expect.isEmpty (lookupsOf publicOnly) "aggregate on public"

                testCase "two models that differ only in a lookup the peer may not use project to the same bytes"
                <| fun _ ->
                    let grants =
                        (subject [ "public", GrantLevel.RowLevel; "personal", GrantLevel.Aggregate ]).Grants

                    let without = accountsWith [ lookupNode "u:acct.region" "c:acct.region" 10 ] 100

                    Expect.equal
                        (ModelProjection.encode (ModelProjection.project model grants))
                        (ModelProjection.encode (ModelProjection.project without grants))
                        "the name lookup is invisible to an aggregate reader" ]

          testList
              "the request"
              [ testCase "a column not declared for lookup is refused, and so are an unknown table and column"
                <| fun _ ->
                    ValueLookup.build model (ask "tier" "1" LookupMatch.Exact)
                    |> refusedWith "DB-LOOKUP-UNDECLARED"

                    ValueLookup.build
                        Sample.model
                        { ask "channel" "web" LookupMatch.Exact with
                            Table = "orders" }
                    |> refusedWith "DB-LOOKUP-UNDECLARED"

                    ValueLookup.build
                        model
                        { ask "name" "x" LookupMatch.Exact with
                            Table = "nowhere" }
                    |> refusedWith "DB-LOOKUP-TABLE-UNKNOWN"

                    ValueLookup.build model (ask "nickname" "x" LookupMatch.Exact)
                    |> refusedWith "DB-LOOKUP-COLUMN-UNKNOWN"

                testCase "the pipeline is the match, the column's distinct values, sorted, and one past the bound"
                <| fun _ ->
                    let lookup =
                        ValueLookup.build model (ask "name" "Ac" LookupMatch.Prefix) |> ok "build"

                    Expect.equal lookup.Bound 3 "the declared bound"

                    Expect.equal
                        lookup.Pipeline
                        [ Filter(Binary(StartsWith, Col "name", Lit(Str "Ac")))
                          GroupBy([ "name" ], [])
                          Sort [ Slot.Lit "name", Asc ]
                          Limit(Slot.Lit 4, Slot.Lit 0) ]
                        "the pipeline"

                testCase "the bound is tightened to one fewer than the row ceiling, and a ceiling of one leaves none"
                <| fun _ ->
                    let tight = accountsWith declared 3

                    let lookup =
                        ValueLookup.build tight (ask "region" "" LookupMatch.Prefix) |> ok "build"

                    Expect.equal lookup.Bound 2 "ceiling 3 leaves room for 2 and one more"

                    ValueLookup.build (accountsWith declared 1) (ask "region" "" LookupMatch.Prefix)
                    |> refusedWith "DB-LOOKUP-NO-BOUND"

                testCase
                    "an aggregate-only or keyed subject is refused by name, and the policy refuses the pipeline besides"
                <| fun _ ->
                    for level in [ GrantLevel.Aggregate; GrantLevel.Keyed ] do
                        let narrow = subject [ "public", GrantLevel.RowLevel; "personal", level ]

                        ValueLookup.admit model narrow (ask "name" "Acme" LookupMatch.Exact)
                        |> refusedWith "DB-LOOKUP-NOT-ROW-LEVEL"

                        let lookup =
                            ValueLookup.build model (ask "name" "Acme" LookupMatch.Exact) |> ok "build"

                        Expect.isError
                            (Policy.admit model narrow (Ref lookup.Table) lookup.Pipeline)
                            (sprintf "the policy alone refuses %A" level)

                    ValueLookup.admit
                        model
                        (subject [ "public", GrantLevel.RowLevel ])
                        (ask "name" "x" LookupMatch.Exact)
                    |> refusedWith "DB-LOOKUP-NOT-ROW-LEVEL"

                testCase "the table's row policy wraps the lookup as it wraps any request"
                <| fun _ ->
                    let _, admitted =
                        ValueLookup.admit model reader (ask "name" "Acme" LookupMatch.Prefix)
                        |> ok "admit"

                    Expect.exists
                        admitted.Applied
                        (fun r ->
                            match r with
                            | PolicyRule.RowPolicyApplied("accounts", "open regions", 1, _) -> true
                            | _ -> false)
                        "the row policy is the first step"

                    let answer = lookedUp (ask "name" "Acme H" LookupMatch.Prefix)
                    Expect.equal answer.Values [] "the restricted region's account is filtered out"

                    let regions = lookedUp (ask "region" "" LookupMatch.Prefix)
                    Expect.equal regions.Values [ "north"; "south" ] "the restricted region itself is not a value"

                testCase "a lookup is held to the model's grouping cap as any request is"
                <| fun _ ->
                    let uncapped =
                        Sample.replace
                            "l:accounts"
                            (fun n ->
                                { n with
                                    Kind =
                                        NodeKind.Limit
                                            { LimitSpec.rows "accounts" 100 with
                                                TimeoutSeconds = Some 30 } })
                            model

                    ValueLookup.admit uncapped reader (ask "region" "n" LookupMatch.Prefix)
                    |> refusedWith "DB-COST-GROUP-KEYS"

                testCase "the bound cuts the list and the answer says so; under the bound it does not"
                <| fun _ ->
                    let cut = lookedUp (ask "name" "Acme" LookupMatch.Prefix)
                    Expect.equal cut.Values [ "Acme Ltd"; "Acme%Co"; "AcmeXCorp" ] "the first three, sorted"
                    Expect.isTrue cut.Truncated "four match, the bound is three"

                    let whole = lookedUp (ask "name" "Acme Ltd" LookupMatch.Exact)
                    Expect.equal whole.Values [ "Acme Ltd" ] "one value, though two accounts carry it"
                    Expect.isFalse whole.Truncated "one value, under the bound"

                    let none = lookedUp (ask "name" "Gamma" LookupMatch.Exact)
                    Expect.equal none { Values = []; Truncated = false } "no match is an empty, complete list"

                testCase "a search text holding a wildcard character matches it literally"
                <| fun _ ->
                    Expect.equal (lookedUp (ask "name" "_" LookupMatch.Contains)).Values [ "Acme_Corp" ] "underscore"
                    Expect.equal (lookedUp (ask "name" "%" LookupMatch.Contains)).Values [ "Acme%Co" ] "percent"
                    Expect.equal (lookedUp (ask "name" "Acme_" LookupMatch.Prefix)).Values [ "Acme_Corp" ] "prefix"
                    Expect.equal (lookedUp (ask "name" "Acme%Co" LookupMatch.Exact)).Values [ "Acme%Co" ] "exact"

                testCase "the answer carries values and no count, and refuses rows without the column"
                <| fun _ ->
                    let lookup =
                        ValueLookup.build model (ask "name" "x" LookupMatch.Exact) |> ok "build"

                    ValueLookup.answer
                        lookup
                        []
                        { Schema = Sample.fields [ "n", IntType ]
                          Columns = [ Sample.column "n" IntType [ Int 4 ] ] }
                    |> refusedWith "DB-LOOKUP-RESULT"

                testCase "the codes are listed, described and given a remedy"
                <| fun _ ->
                    let col =
                        { Table = "accounts"
                          Column = "name"
                          Classification = "personal" }

                    let refusals =
                        [ LookupRefusal.TableUnknown("t", [])
                          LookupRefusal.ColumnUnknown("t", "c", [ "a" ])
                          LookupRefusal.Undeclared("t", "c", [])
                          LookupRefusal.NotText(col, IntType)
                          LookupRefusal.NoBound(col, 3, Some 1)
                          LookupRefusal.NotRowLevel(col, Some GrantLevel.Aggregate)
                          LookupRefusal.NotLowered(LookupMatch.Prefix, [ "filter" ])
                          LookupRefusal.ResultShape("c", []) ]

                    Expect.equal (refusals |> List.map ValueLookup.code) ValueLookup.codes "one code each, in order"

                    for r in refusals do
                        Expect.stringStarts (ValueLookup.describe r) (ValueLookup.code r) "described by its code"
                        Expect.equal (ValueLookup.remedy r).Code (ValueLookup.code r) "a remedy under its code"

                    Expect.equal
                        (ValueLookup.matchTags
                         |> List.choose ValueLookup.tryMatch
                         |> List.map ValueLookup.matchTag)
                        ValueLookup.matchTags
                        "the tags round-trip" ]

          testList
              "placement"
              [ let lowered (dialect: Dialect) (m: LookupMatch) =
                    let lookup, admitted =
                        ValueLookup.admit model reader (ask "name" "Acme" m) |> ok "admit"

                    match FoldSplit.lower admitted dialect Bindings.none with
                    | Error r -> failtestf "no statement: %s" (Refusal.describe r)
                    | Ok l -> lookup, l

                testCase
                    "PostgreSQL and DuckDB carry every comparison whole, as one statement returning the column alone"
                <| fun _ ->
                    for dialect in [ PostgreSql.dialect; DuckDb.dialect ] do
                        for m in [ LookupMatch.Exact; LookupMatch.Prefix; LookupMatch.Contains ] do
                            let lookup, l = lowered dialect m
                            Expect.isEmpty l.Suffix (sprintf "%s %A: nothing local" dialect.Name m)
                            Expect.isOk (ValueLookup.placed lookup l.Suffix) "placed"

                            Expect.equal (l.Statement.Columns |> List.map _.Name) [ "name" ] "the values, and no count"

                testCase "SQL Server carries an exact match whole and refuses a prefix or contains match by name"
                <| fun _ ->
                    let lookup, l = lowered SqlServer.dialect LookupMatch.Exact
                    Expect.isEmpty l.Suffix "exact: nothing local"
                    Expect.isOk (ValueLookup.placed lookup l.Suffix) "placed"

                    for m in [ LookupMatch.Prefix; LookupMatch.Contains ] do
                        let lookup, l = lowered SqlServer.dialect m
                        Expect.isNonEmpty l.Suffix (sprintf "%A stays local on SQL Server" m)
                        ValueLookup.placed lookup l.Suffix |> refusedWith "DB-LOOKUP-NOT-LOWERED"

                        ValueLookup.answer lookup l.Suffix (Sample.Staged.tables |> Map.toList |> List.head |> snd)
                        |> refusedWith "DB-LOOKUP-NOT-LOWERED"

                testCase "a lookup run in process against DuckDB answers as the reference does"
                <| fun _ ->
                    DuckDbTests.withInMemoryDb (fun conn ->
                        let host = DuckDbTests.duckDbHost conn

                        match host.Seed(PlacementLaws.physicalTables model rows) with
                        | Error e -> failtestf "seed failed: %s" e
                        | Ok() ->
                            for request in
                                [ ask "name" "Acme" LookupMatch.Prefix
                                  ask "name" "Acme Ltd" LookupMatch.Exact
                                  ask "name" "_" LookupMatch.Contains
                                  ask "name" "%" LookupMatch.Contains
                                  ask "name" "Acme H" LookupMatch.Prefix
                                  ask "region" "" LookupMatch.Prefix ] do
                                let lookup, admitted = ValueLookup.admit model reader request |> ok "admit"

                                match FoldSplit.lower admitted DuckDb.dialect Bindings.none with
                                | Error r -> failtestf "no statement: %s" (Refusal.describe r)
                                | Ok l ->
                                    match host.Execute l.Statement with
                                    | Error e -> failtestf "DuckDB failed: %A" e
                                    | Ok cells ->
                                        match Statement.toTable l.Statement cells with
                                        | Error e -> failtestf "unreadable: %A" e
                                        | Ok table ->
                                            let engine = ValueLookup.answer lookup l.Suffix table |> ok "answer"

                                            Expect.equal
                                                engine
                                                (reference lookup admitted)
                                                (sprintf "%A: DuckDB and the reference agree" request)) ]

          testList
              "the surface and the record"
              [ testCase "the tables tool states which columns are declared for lookup, and describes the request"
                <| fun _ ->
                    let tool = AiTools.readTools |> List.find (fun t -> t.Name = "tables")
                    let text = Canonical.write Rendering.CrossHost (tool.Run(ModelOps.ofRoot model))
                    Expect.stringContains text "\"lookup\":{\"maxValues\":3}" "the name's bound"
                    Expect.stringContains text "\"lookup\":{\"maxValues\":10}" "the region's bound"
                    Expect.stringContains tool.Description "value lookup request" "the request is described"

                    let plain = Canonical.write Rendering.CrossHost (tool.Run Sample.state)
                    Expect.isFalse (plain.Contains "\"lookup\"") "a model declaring none says nothing of it"

                testCase "declaring a lookup needs approval, and a bound below one is denied"
                <| fun _ ->
                    match AiTools.decide "agent" (ModelOp.Add("t:accounts", lookupNode "u:x" "c:acct.id" 5)) with
                    | PolicyDecision.NeedsApproval -> ()
                    | other -> failtestf "expected approval, got %A" other

                    match
                        AiTools.decide "agent" (ModelOp.Amend("u:acct.name", (lookupNode "u:x" "c:acct.name" 9).Kind))
                    with
                    | PolicyDecision.NeedsApproval -> ()
                    | other -> failtestf "expected approval, got %A" other

                    match AiTools.decide "agent" (ModelOp.Add("t:accounts", lookupNode "u:x" "c:acct.name" 0)) with
                    | PolicyDecision.Deny _ -> ()
                    | other -> failtestf "expected a denial, got %A" other

                testCase
                    "the lookup is recorded on the connection record as any request is, its personal search text withheld"
                <| fun _ ->
                    let lookup =
                        ValueLookup.build model (ask "name" "Acme" LookupMatch.Prefix) |> ok "build"

                    ValueLookup.authorise reader lookup |> ok "authorise"

                    match
                        Session.start
                            (Actor.Human "host")
                            model
                            ReferenceDialect.dialect
                            "1.0"
                            "session-lookup"
                            "a-secret-the-host-keeps"
                            "2026-12-13T00:00:00Z"
                        |> Result.bind (
                            Session.request "lookup-1" reader lookup.Table lookup.Pipeline "2026-12-13T00:00:01Z"
                        )
                    with
                    | Error e -> failtestf "the session refused: %A" e
                    | Ok(s, verdict) ->
                        Expect.isOk verdict "admitted"
                        let record = s.State.Requests.["lookup-1"]
                        Expect.equal record.Table "accounts" "the table"
                        Expect.equal record.Redacted 1 "the search text over a personal column is withheld" ] ]
