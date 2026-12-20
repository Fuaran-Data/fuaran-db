/// The SQL Server dialect and the conformance kit (Phase 1901): the dialect's spelling, its refusals
/// reached by the kit's fixtures, the kit agreeing with the reference over the in-memory interpreter
/// through both dialects, the emitted fixture set, and the ARMED leg — the kit against a real engine
/// when one is configured, and a visible Pending when none is.
module Fuaran.DB.Tests.SqlServerTests

open System
open System.IO
open System.Text
open System.Text.RegularExpressions
open System.Data
open Microsoft.FSharp.Reflection
open Microsoft.Data.SqlClient
open Expecto
open Fuaran.Core
open Fuaran.Compute
open Fuaran.DB
open Fuaran.DB.Provider
open Fuaran.DB.Dialect
open Fuaran.DB.Conformance

/// The environment variable that arms the engine-backed leg: a connection string to a SQL Server the
/// suite may create and drop a database on.
let serverVariable = "FUARAN_DB_SQLSERVER"

let repoRoot () =
    Path.GetDirectoryName(CorpusTests.fixturesDir ())

/// The in-memory interpreter of a statement's form, as a host: the seed is held, not loaded.
let memoryHost: Host =
    { Seed = fun _ -> Ok()
      Execute =
        fun statement ->
            ReferenceDialect.execute statement Fixtures.physical
            |> Result.mapError HostFailure.Refused }

let private unionCases<'T> () : 'T list =
    FSharpType.GetUnionCases typeof<'T>
    |> Array.filter (fun c -> c.GetFields().Length = 0)
    |> Array.map (fun c -> FSharpValue.MakeUnion(c, [||]) :?> 'T)
    |> List.ofArray

/// Every function, operator and aggregate of the algebra, and the excluded constructs.
let constructs: Construct list =
    (unionCases<ScalarFn> () |> List.map Construct.Function)
    @ (unionCases<BinOp> () |> List.map Construct.Operator)
    @ (unionCases<AggFn> () |> List.map Construct.Aggregate)
    @ [ Construct.Cast StringType; Construct.EmptyList; Construct.Interpolation ]
    // The exact roundings a dialect refuses (DECISIONS.md D41), each as a kit fixture reaches it.
    @ [ Construct.Rounding(RoundingMode.HalfEven, 2, [ DecimalType; IntType ], 0)
        Construct.Rounding(RoundingMode.HalfEven, 11, [ DecimalType; DecimalType ], 0)
        Construct.Rounding(RoundingMode.HalfEven, 2, [ DecimalType; DecimalType ], 11) ]
    // The windows a dialect refuses (DECISIONS.md D39), each as a kit fixture reaches it.
    @ [ Construct.Window(CumulSum, Some IntType, [ IntType ], [ IntType, Asc ])
        Construct.Window(RollingMean, Some DecimalType, [], [ IntType, Asc ])
        Construct.Window(RowNumber, None, [], [ StringType, Asc; IntType, Asc ])
        Construct.Window(RowNumber, None, [ StringType ], [ IntType, Asc ]) ]

/// Where the boundary falls for a fixture through a dialect.
let boundaryOf (dialect: Dialect) (f: Fixture) : Refusal option =
    match Policy.admitWith Fixtures.model Kit.subject f.Operands (Ref f.Source) f.Pipeline with
    | Error r -> failtestf "%s: the policy refused it: %A" f.Id r
    | Ok admitted ->
        match FoldSplit.explain admitted dialect f.Bindings with
        | Error r -> failtestf "%s: no statement: %A" f.Id r
        | Ok split -> split.Boundary

let textOf (dialect: Dialect) (id: string) : string =
    let f = Fixtures.all |> List.find (fun f -> f.Id = id)

    match Policy.admitWith Fixtures.model Kit.subject f.Operands (Ref f.Source) f.Pipeline with
    | Error r -> failtestf "%A" r
    | Ok admitted ->
        match FoldSplit.lower admitted dialect f.Bindings with
        | Error r -> failtestf "%A" r
        | Ok l -> l.Statement.Text

let private emittedDir () =
    Path.Combine(repoRoot (), "conformance")

/// The dialects whose text of each admitted append the emitted write fixtures pin (Phase 100).
let pinnedDialects: Dialect list =
    [ PostgreSql.dialect; SqlServer.dialect; DuckDb.dialect ]

/// The emitted fixture set: the read kit, the one write (Phase 100) and the stream scenario (Phase 101).
let emittedSet () : (string * string) list =
    Kit.emit ()
    @ AppendFixtures.emit pinnedDialects
    @ StreamFixtures.emit pinnedDialects

/// Write the emitted fixture set under `conformance/` (`--write-conformance`).
let writeConformance () =
    let utf8 = UTF8Encoding(false)

    for path, text in emittedSet () do
        let full = Path.Combine(emittedDir (), path)
        Directory.CreateDirectory(Path.GetDirectoryName full) |> ignore
        File.WriteAllText(full, text + "\n", utf8)
        printfn "wrote %s" full

// ---- the engine-backed host: SqlClient, in the suite only ----


let private sqlType (t: ColumnType) : SqlDbType =
    match t with
    | IntType -> SqlDbType.Int
    | FloatType -> SqlDbType.Float
    | BoolType -> SqlDbType.Bit
    | StringType -> SqlDbType.NVarChar
    | DateType -> SqlDbType.Date
    | TimestampType _ -> SqlDbType.DateTime2
    | DecimalType -> SqlDbType.Decimal
    | Int64Type -> SqlDbType.BigInt

let private addParameter (cmd: SqlCommand) (name: string) (ty: ColumnType) (value: Cell) =
    let p = SqlParameter(name, sqlType ty)

    match SqlServer.parameterSize None ty value with
    | Some sz -> p.Size <- sz
    | None -> ()

    match ty with
    | TimestampType _ -> p.Scale <- 0uy
    | DecimalType ->
        p.Precision <- 38uy
        p.Scale <- 10uy
    | StringType
    | IntType
    | FloatType
    | BoolType
    | DateType
    | Int64Type -> ()

    match SqlServer.parameterValue value with
    | Ok v -> p.Value <- v
    | Error e -> failwith e

    cmd.Parameters.Add p |> ignore

let nonQuery (conn: SqlConnection) (text: string) =
    use cmd = new SqlCommand(text, conn)
    cmd.ExecuteNonQuery() |> ignore

/// A host over one open connection, in a database the caller made for it.
let sqlHost (conn: SqlConnection) : Host =
    { Seed =
        fun tables ->
            try
                for KeyValue(name, t) in tables do
                    nonQuery conn (SqlServer.dropTable name)

                    match SqlServer.createTable name (t.Schema |> List.map (fun f -> f.Name, f.Type)) with
                    | Ok ddl -> nonQuery conn ddl
                    | Error why -> failwith why

                    let insert = SqlServer.insertRow name (t.Schema |> List.map _.Name)

                    for i in 0 .. Table.rowCount t - 1 do
                        use cmd = new SqlCommand(insert, conn)

                        t.Columns
                        |> List.iteri (fun j c -> addParameter cmd (SqlServer.marker j) c.Type (Column.cell i c))

                        cmd.ExecuteNonQuery() |> ignore

                Ok()
            with e ->
                Error e.Message
      Execute =
        fun statement ->
            try
                use cmd = new SqlCommand(statement.Text, conn)
                cmd.CommandTimeout <- defaultArg statement.TimeoutSeconds 30

                for p in statement.Parameters do
                    addParameter cmd p.Marker p.Type p.Value

                use reader = cmd.ExecuteReader()
                let rows = ResizeArray<Result<Cell list, EvalError>>()

                while reader.Read() do
                    rows.Add(
                        statement.Columns
                        |> List.mapi (fun i o -> SqlServer.decodeCell o.Type (reader.GetValue i))
                        |> List.fold
                            (fun acc c ->
                                match acc, c with
                                | Ok cs, Ok c -> Ok(cs @ [ c ])
                                | Error e, _
                                | _, Error e -> Error e)
                            (Ok [])
                    )

                match
                    rows
                    |> Seq.tryPick (fun r ->
                        match r with
                        | Error e -> Some e
                        | Ok _ -> None)
                with
                | Some e -> Error(HostFailure.Refused e)
                | None ->
                    Ok(
                        rows
                        |> Seq.choose (fun r ->
                            match r with
                            | Ok cs -> Some cs
                            | Error _ -> None)
                        |> List.ofSeq
                    )
            with e ->
                Error(HostFailure.Failed e.Message) }

/// A write host over one open connection (Phase 100): the read host, and a write statement run as a
/// command that answers rows affected, never through the read path.
let sqlWriteHost (conn: SqlConnection) : WriteHost =
    { Host = sqlHost conn
      Append =
        fun w ->
            try
                use cmd = new SqlCommand(w.Text, conn)
                cmd.CommandTimeout <- defaultArg w.TimeoutSeconds 30

                for p in w.Parameters do
                    addParameter cmd p.Marker p.Type p.Value

                Ok(cmd.ExecuteNonQuery())
            with e ->
                Error(HostFailure.Failed e.Message) }

/// The catalogue query a scenario host reads a table's primary key with (Phase 101): the key's columns in
/// key order, from the standard `information_schema` views, the table named by the first parameter.
let primaryKeyQuery (marker: string) =
    "SELECT kcu.column_name FROM information_schema.table_constraints tc "
    + "JOIN information_schema.key_column_usage kcu ON kcu.constraint_name = tc.constraint_name "
    + "AND kcu.table_name = tc.table_name AND kcu.table_schema = tc.table_schema "
    + "WHERE tc.constraint_type = 'PRIMARY KEY' AND tc.table_name = "
    + marker
    + " ORDER BY kcu.ordinal_position"

/// A scenario host over one open connection (Phase 101, DECISIONS.md D40): the read host, the table's
/// creation and the append run as commands, an engine error read as SQL Server's error number and its
/// message, and the key read from the engine's catalogue.
let sqlStreamHost (conn: SqlConnection) : StreamHost =
    let engineError (e: exn) : EngineError =
        match e with
        | :? SqlException as s ->
            { Code = string s.Number
              Message = s.Message }
        | e -> { Code = ""; Message = e.Message }

    { Host = sqlHost conn
      Drop =
        fun table ->
            try
                nonQuery conn (SqlServer.dropTable table)
                Ok()
            with e ->
                Error e.Message
      Create =
        fun c ->
            try
                nonQuery conn c.Text
                Ok()
            with e ->
                Error(engineError e)
      Append =
        fun w ->
            try
                use cmd = new SqlCommand(w.Text, conn)
                cmd.CommandTimeout <- defaultArg w.TimeoutSeconds 30

                for p in w.Parameters do
                    addParameter cmd p.Marker p.Type p.Value

                Ok(cmd.ExecuteNonQuery())
            with e ->
                Error(engineError e)
      Key =
        fun table ->
            try
                use cmd = new SqlCommand(primaryKeyQuery "@p0", conn)
                addParameter cmd "@p0" StringType (Str table)
                use r = cmd.ExecuteReader()
                let key = ResizeArray<string>()

                while r.Read() do
                    key.Add(r.GetString 0)

                Ok(List.ofSeq key)
            with e ->
                Error e.Message }

/// The engine's version and the database's collation.
let describeEngine (conn: SqlConnection) : string * string =
    use cmd =
        new SqlCommand(
            "SELECT CAST(SERVERPROPERTY('ProductVersion') AS nvarchar(128)) + ' ' + CAST(SERVERPROPERTY('Edition') AS nvarchar(128)), CAST(DATABASEPROPERTYEX(DB_NAME(), 'Collation') AS nvarchar(128))",
            conn
        )

    use r = cmd.ExecuteReader()
    r.Read() |> ignore
    r.GetString 0, r.GetString 1

/// The kit against the configured engine, in a database created for the run and dropped after it.
/// `f` over a connection to a fresh database on the configured server, named from `prefix` and dropped
/// afterwards.
let withDatabase (prefix: string) (connectionString: string) (f: SqlConnection -> 'a) : 'a =
    let database = prefix + Guid.NewGuid().ToString("N").Substring(0, 12)

    use master = new SqlConnection(connectionString)
    master.Open()
    nonQuery master ("CREATE DATABASE " + SqlServer.quote database)

    try
        let builder = SqlConnectionStringBuilder(connectionString)
        builder.InitialCatalog <- database
        builder.Pooling <- false
        use conn = new SqlConnection(builder.ConnectionString)
        conn.Open()
        f conn
    finally
        SqlConnection.ClearAllPools()

        nonQuery
            master
            ("ALTER DATABASE "
             + SqlServer.quote database
             + " SET SINGLE_USER WITH ROLLBACK IMMEDIATE")

        nonQuery master ("DROP DATABASE " + SqlServer.quote database)

let runAgainstServer (dialect: Dialect) (connectionString: string) : Report * string * string =
    withDatabase "fuaran_db_conformance_" connectionString (fun conn ->
        let version, collation = describeEngine conn

        match Kit.run dialect (sqlHost conn) with
        | Ok report -> report, version, collation
        | Error e -> failtestf "the seed could not be placed: %s" e)

/// The staged shapes over the configured server (DECISIONS.md D19, D20, D21), with the empty-input
/// probe at two floors: each admitted under the keyed grant, lowered through the dialect, run by the
/// engine, its suffix finished, and compared with the reference. Answers each run's name and whether it
/// agreed, with both answers where it did not.
let stagedAgainstServer (connectionString: string) : (string * Result<unit, string>) list =
    withDatabase "fuaran_db_conformance_" connectionString (fun conn ->
        let host = sqlHost conn

        match host.Seed Sample.Staged.physical with
        | Error e -> failtestf "the staged rows could not be placed: %s" e
        | Ok() ->
            let execute (s: Statement) =
                host.Execute s
                |> Result.mapError (function
                    | HostFailure.Failed detail -> detail
                    | HostFailure.Refused e -> sprintf "refused %A" e)

            [ for name, floor, pipeline in Sample.Staged.engineRuns ->
                  name,
                  match Sample.Staged.admitAt floor Sample.Staged.subject pipeline with
                  | Error r -> Error(Policy.describe r)
                  | Ok admitted ->
                      Sample.Staged.placed SqlServer.dialect execute admitted
                      |> Result.bind (fun (_, answer) ->
                          let expected = Sample.Staged.reference admitted

                          if Kit.agrees true answer expected then
                              Ok()
                          else
                              Error(sprintf "the engine answered %A; the reference %A" answer expected)) ])

/// The engine type of column `at` in `table`, as the catalog reports it: `datetime2` with its fractional
/// digits, any other type by its bare name.
let private reportedType (conn: SqlConnection) (table: string) : string =
    use cmd =
        new SqlCommand(
            "SELECT CASE WHEN TYPE_NAME(c.user_type_id) = 'datetime2' THEN 'datetime2(' + CAST(c.scale AS nvarchar(4)) + ')' ELSE TYPE_NAME(c.user_type_id) END FROM sys.columns AS c WHERE c.object_id = OBJECT_ID(@t) AND c.name = 'at'",
            conn
        )

    cmd.Parameters.AddWithValue("@t", SqlServer.quote table) |> ignore
    cmd.ExecuteScalar() :?> string

/// Binds `text` into column `at` of `table` at `ty`, then reads the column back through `decodeCell`.
let private bindAndRead (conn: SqlConnection) (table: string) (ty: ColumnType) (text: string) =
    nonQuery conn ("DELETE FROM " + SqlServer.quote table)
    use insert = new SqlCommand(SqlServer.insertRow table [ "at" ], conn)
    addParameter insert (SqlServer.marker 0) ty (Timestamp text)
    insert.ExecuteNonQuery() |> ignore

    use select =
        new SqlCommand("SELECT " + SqlServer.quote "at" + " FROM " + SqlServer.quote table, conn)

    SqlServer.decodeCell ty (select.ExecuteScalar())

/// One instant per unit the dialect creates, at the unit's full precision.
let private timestampsByUnit =
    [ TimeUnit.Seconds, "2026-06-02T09:30:15Z"
      TimeUnit.Milliseconds, "2026-06-02T09:30:15.123Z"
      TimeUnit.Microseconds, "2026-06-02T09:30:15.123456Z" ]

/// In a database made for the run: a column the dialect creates at each unit reports that unit back
/// through the catalog, and an instant bound at the unit's full precision reads back whole; a `datetime`
/// and a `smalldatetime` column, created with raw DDL, report and read back at milliseconds and seconds.
let timestampRoundTrip (connectionString: string) =
    withDatabase "fuaran_db_units_" connectionString (fun conn ->
        for unit, text in timestampsByUnit do
            let ty = TimestampType unit
            let table = "at_" + ColumnType.tag ty

            match SqlServer.createTable table [ "at", ty ] with
            | Ok ddl -> nonQuery conn ddl
            | Error why -> failtestf "%A: refused: %s" unit why

            let engineType = reportedType conn table
            Expect.equal (SqlServer.columnType engineType) (Some ty) (sprintf "%s reports %A" engineType unit)
            Expect.equal (bindAndRead conn table ty text) (Ok(Timestamp text)) (sprintf "%A reads back whole" unit)

        // `datetime` keeps 1/300 s and `smalldatetime` whole minutes. Each reports the unit that holds
        // what it keeps. A millisecond bound into `datetime` is stored at the nearest 1/300 s, which the
        // driver hands back rounded to the millisecond it was (.123 is stored as 37/300 s and read as
        // .123). `smalldatetime` rounds a bound value to the minute, so only a whole minute reads back
        // whole; any other second reads back as the minute the engine kept, still at seconds.
        for table, unit, bound, read in
            [ "at_datetime", TimeUnit.Milliseconds, "2026-06-02T09:30:15.123Z", "2026-06-02T09:30:15.123Z"
              "at_datetime", TimeUnit.Milliseconds, "2026-06-02T09:30:15.12Z", "2026-06-02T09:30:15.12Z"
              "at_smalldatetime", TimeUnit.Seconds, "2026-06-02T09:30:00Z", "2026-06-02T09:30:00Z"
              "at_smalldatetime", TimeUnit.Seconds, "2026-06-02T09:30:15Z", "2026-06-02T09:30:00Z" ] do
            let engineType = table.Substring 3
            let ty = TimestampType unit

            nonQuery
                conn
                ("IF OBJECT_ID(N'"
                 + table
                 + "') IS NULL CREATE TABLE "
                 + SqlServer.quote table
                 + " ([at] "
                 + engineType
                 + " NULL)")

            Expect.equal
                (SqlServer.columnType (reportedType conn table))
                (Some ty)
                (sprintf "%s reports %A" engineType unit)

            Expect.equal
                (bindAndRead conn table ty bound)
                (Ok(Timestamp read))
                (sprintf "%s reads %s back" engineType bound))

// ---- the page reads of one day's rows joined to grouped operands (Phase 121, DECISIONS.md D49) ----

/// The driving rows of the small day; the large day holds ten times as many.
let pageReadRows = 1200

/// The page-read leg's model: a table of facts read one day at a time, and a table of events grouped
/// per entity, declared joinable on the entity.
let pageReadModel: ModelNode =
    let column id name physical ty classification =
        { Id = id
          Kind = NodeKind.Column(ColumnSpec.create name physical ty classification)
          Children = [] }

    { Id = "m:pages"
      Kind =
        NodeKind.Model
            { Name = "pages"
              Classifications = [ "public"; "agg" ]
              Recordable = [ "public" ] }
      Children =
        [ { Id = "s:pages"
            Kind = NodeKind.Source { Name = "pages"; Fingerprint = None }
            Children =
              [ { Id = "t:facts"
                  Kind = NodeKind.Table { Name = "facts"; Physical = "FACTS" }
                  Children =
                    [ column "c:facts.id" "fact_id" "FACT_ID" IntType "public"
                      column "c:facts.ent" "entity_id" "ENTITY_ID" IntType "public"
                      column "c:facts.day" "day" "DAY" DateType "public" ] }
                { Id = "t:events"
                  Kind = NodeKind.Table { Name = "events"; Physical = "EVENTS" }
                  Children =
                    [ column "c:events.ent" "entity_id" "ENTITY_ID" IntType "public"
                      column "c:events.val" "val" "VAL" FloatType "agg" ] } ] }
          { Id = "j:facts-events"
            Kind =
              NodeKind.Join
                  { Name = "facts_events"
                    Left = "t:facts"
                    Right = "t:events"
                    On = [ "c:facts.ent", "c:events.ent" ] }
            Children = [] }
          { Id = "l:pages"
            Kind =
              NodeKind.Limit
                  { Name = "pages"
                    MaxRows = 20 * pageReadRows
                    MaxJoins = Some 4
                    MaxGroupKeys = Some 4
                    MinGroupSize = Some 1
                    TimeoutSeconds = Some 600 }
            Children = [] } ] }

/// One day's facts, left-joined to three operands over the events, each grouped on the entity: the shape
/// whose operands' scans the provider may narrow by the facts' keys (DECISIONS.md D28, D49).
let pageReadStatement (dialect: Dialect) : Statement =
    let operand name fn =
        { Name = name
          Table = "events"
          Pipeline =
            [ GroupBy(
                  [ "entity_id" ],
                  [ { Name = name + "_val"
                      Fn = fn
                      Of = "val"
                      Weight = None } ]
              ) ] }

    let operands =
        [ operand "ev_sum" Sum; operand "ev_count" Count; operand "ev_max" Max ]

    let pipeline =
        [ Filter(Binary(Eq, Col "day", Lit(Date "2026-01-01"))) ]
        @ (operands
           |> List.map (fun o -> Join(Ref o.Name, [ "entity_id", "entity_id" ], Left)))
        @ [ Sort [ Slot.Lit "fact_id", Asc ]
            Limit(Slot.Lit(20 * pageReadRows), Slot.Lit 0) ]

    let subject: Subject =
        { Principal = "analyst"
          Attributes = Map.empty
          Grants =
            [ { Classification = "public"
                Level = GrantLevel.RowLevel }
              { Classification = "agg"
                Level = GrantLevel.Aggregate } ] }

    match Policy.admitWith pageReadModel subject operands (Ref "facts") pipeline with
    | Error r -> failtestf "admit: %s" (Policy.describe r)
    | Ok admitted ->
        match FoldSplit.lower admitted dialect Bindings.none with
        | Error r -> failtestf "lower: %s" (Refusal.describe r)
        | Ok l ->
            Expect.isNone l.Split.Boundary "every step lowers"
            l.Statement

/// The seed of the page-read leg, in the database the caller made: the small day's facts, ten times as many
/// on the large day, and a longer history on earlier days, each fact's entity holding three events. Each
/// table is clustered on the key it is read by: the facts on their day, the events on their entity.
let seedPageReads (conn: SqlConnection) =
    let small = pageReadRows
    let large = 11 * pageReadRows
    let history = 200000

    nonQuery
        conn
        "CREATE TABLE [FACTS] ([FACT_ID] int NOT NULL, [ENTITY_ID] int NULL, [DAY] date NOT NULL, CONSTRAINT [PK_FACTS] PRIMARY KEY CLUSTERED ([DAY], [FACT_ID]))"

    nonQuery
        conn
        "CREATE TABLE [EVENTS] ([ENTITY_ID] int NOT NULL, [DAY] date NOT NULL, [SEQ] int NOT NULL, [VAL] float NULL, CONSTRAINT [PK_EVENTS] PRIMARY KEY CLUSTERED ([ENTITY_ID], [DAY], [SEQ]))"

    nonQuery
        conn
        (sprintf
            "WITH [n] AS (SELECT TOP (%d) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS [i] FROM sys.all_objects AS [a] CROSS JOIN sys.all_objects AS [b] CROSS JOIN sys.all_objects AS [c]) INSERT INTO [FACTS] ([FACT_ID], [ENTITY_ID], [DAY]) SELECT [i], ([i] * 7919) %% 10000019, CASE WHEN [i] <= %d THEN '2026-01-01' WHEN [i] <= %d THEN '2026-01-02' ELSE DATEADD(day, -1 - ([i] %% 200), '2026-01-01') END FROM [n]"
            (large + history)
            small
            large)

    nonQuery
        conn
        "INSERT INTO [EVENTS] ([ENTITY_ID], [DAY], [SEQ], [VAL]) SELECT [f].[ENTITY_ID], [f].[DAY], [s].[s], [s].[s] * 0.5 FROM [FACTS] AS [f] CROSS JOIN (VALUES (1), (2), (3)) AS [s] ([s])"

    nonQuery conn "UPDATE STATISTICS [FACTS] WITH FULLSCAN; UPDATE STATISTICS [EVENTS] WITH FULLSCAN"

/// The rows `statement` answers with its date parameter bound to `day`, and the logical page reads the
/// engine reports for it (`SET STATISTICS IO`), work tables included.
let pageReadsAt (conn: SqlConnection) (statement: Statement) (day: Cell) : int * int64 =
    let reads = ref 0L

    let handler =
        SqlInfoMessageEventHandler(fun _ e ->
            for m in Regex.Matches(e.Message, @"logical reads (\d+)") do
                reads.Value <- reads.Value + int64 m.Groups[1].Value)

    conn.InfoMessage.AddHandler handler
    nonQuery conn "SET STATISTICS IO ON"

    try
        use cmd = new SqlCommand(statement.Text, conn)
        cmd.CommandTimeout <- 600

        for p in statement.Parameters do
            addParameter cmd p.Marker p.Type (if p.Type = DateType then day else p.Value)

        let mutable rows = 0

        use reader = cmd.ExecuteReader()

        while reader.Read() do
            rows <- rows + 1

        // The engine reports the reads after the rows: reading past the last result takes them.
        while reader.NextResult() do
            ()

        reader.Close()
        rows, reads.Value
    finally
        nonQuery conn "SET STATISTICS IO OFF"
        conn.InfoMessage.RemoveHandler handler

/// How many times the engine ran its cached plan of `text`, and how many times it compiled it, for each
/// cached entry of it.
let planUses (conn: SqlConnection) (text: string) : (int64 * int64) list =
    use cmd =
        new SqlCommand(
            "SELECT [qs].[execution_count], [qs].[plan_generation_num] FROM sys.dm_exec_query_stats AS [qs] CROSS APPLY sys.dm_exec_sql_text([qs].[sql_handle]) AS [st] WHERE CHARINDEX(@text, [st].[text]) > 0",
            conn
        )

    cmd.Parameters.Add(SqlParameter("@text", SqlDbType.NVarChar, -1, Value = text))
    |> ignore

    use r = cmd.ExecuteReader()

    [ while r.Read() do
          yield r.GetInt64 0, r.GetInt64 1 ]

/// The page-read leg (Phase 121): in a database made for it, the statement runs over the small day, so the
/// engine compiles its plan for that day's rows, then over the large day on the plan it cached. Answers each
/// run's rows and page reads, and the cached plan's uses.
let pageReadLeg (connectionString: string) =
    withDatabase "fuaran_db_pages_" connectionString (fun conn ->
        seedPageReads conn
        let statement = pageReadStatement SqlServer.dialect
        nonQuery conn "ALTER DATABASE SCOPED CONFIGURATION CLEAR PROCEDURE_CACHE"
        let small = pageReadsAt conn statement (Date "2026-01-01")
        let large = pageReadsAt conn statement (Date "2026-01-02")
        statement, small, large, planUses conn statement.Text)

/// The most the page reads over ten times the driving rows may be, as a multiple of those over the rows: a
/// cost in proportion to the rows read is ten, and the excess is the engine's fixed cost of a read.
let pageReadBound = 12.0

[<Tests>]
let tests =
    testList
        "sqlserver dialect and conformance kit"
        [ testCase "identifiers are bracketed with a closing bracket doubled, parameters are named"
          <| fun _ ->
              Expect.equal (SqlServer.quote "ORD_NOTE]X") "[ORD_NOTE]]X]" "closing bracket doubled"
              Expect.equal (SqlServer.quote "a[b") "[a[b]" "an opening bracket needs nothing"
              Expect.equal (SqlServer.marker 3) "@p3" "named marker"
              let text = textOf SqlServer.dialect "project-bracket"
              Expect.stringContains text "[ORD_NOTE]]X]" "the physical identifier, escaped"

          testCase "a table stated in a schema is [schema].[name], each part escaped, and a dot is never split (D25)"
          <| fun _ ->
              let stated =
                  match
                      SchemaTables.state
                          [ { Physical = "CK_ORDER"
                              Schema = "sa]les"
                              Name = "CK]ORDER" }
                            { Physical = "sales.orders"
                              Schema = "sales"
                              Name = "orders" } ]
                          SqlServer.dialect
                  with
                  | Ok d -> d
                  | Error why -> failtest why

              Expect.equal (SchemaTables.quoteTable stated "CK_ORDER") "[sa]]les].[CK]]ORDER]" "each part escaped"
              Expect.equal (SchemaTables.quoteTable stated "sales.orders") "[sales].[orders]" "as stated"
              Expect.equal (SchemaTables.quoteTable stated "staging.orders") "[staging.orders]" "never split"
              Expect.equal (SchemaTables.quoteTable SqlServer.dialect "sales.orders") "[sales.orders]" "as at 0.6.0"
              Expect.stringContains (textOf stated "project-bracket") " FROM [sa]]les].[CK]]ORDER]" "in a scan"

          testCase "a boolean column read as a condition is compared, and a condition read as a value is a CASE"
          <| fun _ ->
              Expect.stringContains
                  (textOf SqlServer.dialect "filter-bool-column")
                  "WHERE ([c7] = 1)"
                  "bit as condition"

              Expect.stringContains
                  (textOf SqlServer.dialect "filter-condition-as-value")
                  "(CASE WHEN ([c3] > @p0) THEN CAST(1 AS bit) WHEN NOT ([c3] > @p0) THEN CAST(0 AS bit) END)"
                  "condition as value"

              let refBool = textOf ReferenceDialect.dialect "filter-bool-column"
              Expect.stringContains refBool "WHERE \"c7\")" "identity"
              Expect.stringContains refBool "LIMIT @p0 OFFSET @p1" "capped at MaxRows at the SQL boundary"

          testCase "a page orders nulls last and fetches by parameter, and a page of no rows keeps none"
          <| fun _ ->
              let text = textOf SqlServer.dialect "page-id"
              Expect.stringContains text "ORDER BY CASE WHEN [c1] IS NULL THEN 1 ELSE 0 END, [c1] ASC" "nulls last"
              Expect.stringContains text "OFFSET @p1 ROWS FETCH NEXT (SELECT CASE WHEN @p0 > 0" "offset and fetch"
              Expect.stringContains text "WHERE @p0 > 0 ORDER BY" "no rows when the count is zero"

          testCase "an instant's day is a cast to date, and a truncation a branch per unit from DATEFROMPARTS (D42)"
          <| fun _ ->
              Expect.stringContains (textOf SqlServer.dialect "cast-instant-to-day") "CAST([c3] AS date)" "the day"
              let text = textOf SqlServer.dialect "date-trunc-of-day"
              Expect.stringContains text "(CASE UNICODE(@p3) WHEN 121 THEN DATEFROMPARTS(YEAR([c2]), 1, 1)" "the year"

              Expect.stringContains
                  text
                  "WHEN 113 THEN DATEFROMPARTS(YEAR([c2]), (MONTH([c2]) - 1) / 3 * 3 + 1, 1)"
                  "the quarter"

              Expect.isFalse (text.Contains "DATETRUNC") "no DATETRUNC, which needs SQL Server 2022"
              Expect.isFalse (text.Contains "WHEN 119") "no week: the planner keeps it local"

          testCase "an int sum is widened to bigint, a mean is a float, a bit minimum goes through tinyint"
          <| fun _ ->
              let text = textOf SqlServer.dialect "group-by-channel"
              Expect.stringContains text "SUM(CAST([c3] AS bigint))" "int sum widened"
              Expect.stringContains text "SUM([c5])" "decimal sum as is"
              Expect.stringContains text "AVG(CAST([c3] AS float))" "mean"

              Expect.stringContains
                  (textOf SqlServer.dialect "group-min-max-bool")
                  "CAST(MIN(CAST([c7] AS tinyint)) AS bit)"
                  "bit min"

          testCase "a timestamp column's DDL keeps its unit's precision, and a nanosecond one is refused by name"
          <| fun _ ->
              for unit, spelled in
                  [ TimeUnit.Seconds, "datetime2(0)"
                    TimeUnit.Milliseconds, "datetime2(3)"
                    TimeUnit.Microseconds, "datetime2(6)" ] do
                  let ty = TimestampType unit

                  match SqlServer.createTable "t" [ "at", ty ] with
                  | Ok ddl -> Expect.stringContains ddl (" " + spelled + " NULL") (sprintf "%A" unit)
                  | Error why -> failtestf "%A: refused: %s" unit why

                  Expect.isNone (SqlServer.typeRefusal ty) (sprintf "%A is held" unit)
                  Expect.isNone (SqlServer.refuses (Construct.Parameter ty)) (sprintf "a %A parameter lowers" unit)

              let ns = TimestampType TimeUnit.Nanoseconds

              match SqlServer.createTable "t" [ "id", IntType; "at", ns ] with
              | Ok ddl -> failtestf "a nanosecond column was created: %s" ddl
              | Error why ->
                  Expect.stringContains why "'at'" "the refusal names the column"
                  Expect.stringContains why "nanosecond" "and why"

              Expect.isSome (SqlServer.typeRefusal ns) "the type map refuses it"
              Expect.isSome (SqlServer.refuses (Construct.Parameter ns)) "a nanosecond parameter is refused"

          testCase "a timestamp keeps its unit: read from the engine type, bound and decoded at the unit's fraction"
          <| fun _ ->
              let at = DateTime(2026, 6, 2, 9, 30, 15)

              for unit, engineType, ticks, text in
                  [ TimeUnit.Seconds, "datetime2(0)", 0L, "2026-06-02T09:30:15Z"
                    TimeUnit.Milliseconds, "datetime2(3)", 1_230_000L, "2026-06-02T09:30:15.123Z"
                    TimeUnit.Microseconds, "datetime2(6)", 1_234_560L, "2026-06-02T09:30:15.123456Z"
                    TimeUnit.Nanoseconds, "datetime2(7)", 1_234_567L, "2026-06-02T09:30:15.1234567Z" ] do
                  let ty = TimestampType unit
                  let value = at.AddTicks ticks
                  Expect.equal (SqlServer.columnType engineType) (Some ty) (sprintf "%s reads as %A" engineType unit)

                  Expect.equal
                      (SqlServer.decodeCell ty (box value))
                      (Ok(Timestamp text))
                      (sprintf "%A decodes whole" unit)

                  match SqlServer.parameterValue (Timestamp text) with
                  | Ok(:? DateTime as d) -> Expect.equal d value (sprintf "%A binds whole" unit)
                  | other -> failtestf "%A: expected a DateTime, got %A" unit other

              Expect.equal
                  (SqlServer.decodeCell (TimestampType TimeUnit.Milliseconds) (box (at.AddTicks 1_200_000L)))
                  (Ok(Timestamp "2026-06-02T09:30:15.12Z"))
                  "the minimal text: no trailing zero"

              Expect.equal
                  (SqlServer.columnType "datetime2")
                  (Some(TimestampType TimeUnit.Nanoseconds))
                  "a bare datetime2 is seven digits"

              Expect.equal (SqlServer.columnType "datetime") (Some(TimestampType TimeUnit.Milliseconds)) "datetime"
              Expect.equal (SqlServer.columnType "smalldatetime") (Some(TimestampType TimeUnit.Seconds)) "minutes"

              match SqlServer.decodeCell (TimestampType TimeUnit.Seconds) (box (at.AddTicks 5_000_000L)) with
              | Error(TypeError why) -> Expect.stringContains why "finer than the column's timestamp" "named"
              | other -> failtestf "a half second was not refused at seconds: %A" other

              Expect.isError (SqlServer.parameterValue (Timestamp "2026-06-02T09:30:15.12345678Z")) "finer than a tick"
              Expect.isError (SqlServer.parameterValue (Timestamp "0000-06-02T09:30:15Z")) "before the year 1"

          testCase "the type map: every column type to an engine type and back"
          <| fun _ ->
              for t in
                  [ IntType
                    FloatType
                    BoolType
                    StringType
                    DateType
                    (TimestampType TimeUnit.Seconds)
                    (TimestampType TimeUnit.Milliseconds)
                    (TimestampType TimeUnit.Microseconds)
                    DecimalType
                    Int64Type ] do
                  Expect.equal (SqlServer.columnType (SqlServer.mapType t)) (Some t) (ColumnType.tag t)

              Expect.equal (SqlServer.mapType DecimalType) "decimal(38, 10)" "the exact decimal"
              Expect.equal (SqlServer.columnType "NUMERIC(18,2)") (Some DecimalType) "numeric reads as decimal"
              Expect.equal (SqlServer.columnType "bigint") (Some Int64Type) "bigint is the 64-bit integer (D46)"
              Expect.equal (SqlServer.mapType Int64Type) "bigint" "and its inverse"

              Expect.equal
                  (SqlServer.decodeCell Int64Type (box System.Int64.MaxValue))
                  (Ok(Int64 System.Int64.MaxValue))
                  "the largest reads whole"

          testCase "a result cell decodes into its column type, and a widened sum past int32 is the reference's refusal"
          <| fun _ ->
              Expect.equal (SqlServer.decodeCell IntType (box 7L)) (Ok(Int 7)) "in range"

              Expect.equal
                  (SqlServer.decodeCell IntType (box 2500000005L))
                  (Error(OverflowError "sum overflowed int32: 2500000005"))
                  "past int32"

              Expect.equal (SqlServer.decodeCell DecimalType (box 12.5000000000m)) (Ok(Decimal "12.5")) "canonical"
              Expect.equal (SqlServer.decodeCell DateType (box (DateTime(2026, 6, 2)))) (Ok(Date "2026-06-02")) "date"

              Expect.equal
                  (SqlServer.decodeCell (TimestampType TimeUnit.Seconds) (box (DateTime(2026, 6, 2, 9, 30, 0))))
                  (Ok(Timestamp "2026-06-02T09:30:00Z"))
                  "timestamp"

              Expect.equal (SqlServer.decodeCell BoolType (box DBNull.Value)) (Ok Null) "null"
              Expect.isError (SqlServer.decodeCell IntType (box "seven")) "a shape the type does not admit"

          testCase "the reference's own sum overflow is what the engine-backed answer decodes to"
          <| fun _ ->
              let f = Fixtures.all |> List.find (fun f -> f.Id = "sum-int-overflow")
              Expect.equal (Kit.expected f) (Error(OverflowError "sum overflowed int32: 2500000005")) "pinned wording"

          testCase "an exact quotient is refused by name under every mode: no route is shown to round once (D41)"
          <| fun _ ->
              for mode in
                  [ RoundingMode.HalfEven
                    RoundingMode.HalfUp
                    RoundingMode.HalfDown
                    RoundingMode.Up
                    RoundingMode.Down
                    RoundingMode.Ceiling
                    RoundingMode.Floor ] do
                  match SqlServer.refuses (Construct.Rounding(mode, 2, [ DecimalType; IntType ], 0)) with
                  | Some why -> Expect.stringContains why (sprintf "%A" mode) "the reason names the mode"
                  | None -> failtestf "%A lowered on SQL Server" mode

          testCase "every refusal the dialect declares is named, and a kit fixture reaches each at lowering"
          <| fun _ ->
              let reached =
                  Fixtures.all
                  |> List.choose (fun f ->
                      match boundaryOf SqlServer.dialect f with
                      | Some(Refusal.DialectRefuses(_, c, _))
                      | Some(Refusal.ConstructExcluded(_, c)) -> Some c
                      | _ -> None)
                  |> Set.ofList

              let refused = constructs |> List.filter (fun c -> (SqlServer.refuses c).IsSome)
              Expect.isNonEmpty refused "the dialect refuses something"

              for c in refused do
                  Expect.isTrue (Set.contains c reached) (sprintf "no fixture reaches the refused %A" c)

          testCase "every fixture that names a construct to reach reaches it through the SQL Server dialect"
          <| fun _ ->
              for f in Fixtures.all do
                  match f.Reaches with
                  | None -> ()
                  | Some c ->
                      match boundaryOf SqlServer.dialect f with
                      | Some(Refusal.DialectRefuses(_, r, _))
                      | Some(Refusal.ConstructExcluded(_, r)) when r = c -> ()
                      | other -> failtestf "%s: expected the boundary at %A, got %A" f.Id c other

          testCase "the subset lowers: no fixture of the subset or the derives stops at a dialect refusal"
          <| fun _ ->
              for f in Fixtures.subset @ Fixtures.derives do
                  match boundaryOf SqlServer.dialect f with
                  | Some(Refusal.DialectRefuses _ as r) -> failtestf "%s stopped at %A" f.Id r
                  | _ -> ()

          testCase
              "the grouped-operand, count and staged fixtures lower in full up to the bounding limit, in both dialects"
          <| fun _ ->
              // Every pipeline ends in the bounding limit the policy requires, which no sort orders, so
              // the boundary falls there and nowhere earlier: the engine run is evidence about the join
              // and the count, not about a local suffix (DECISIONS.md D16).
              for dialect in [ SqlServer.dialect; PostgreSql.dialect ] do
                  for f in Fixtures.grouped @ Fixtures.counts @ Fixtures.staged do
                      match boundaryOf dialect f with
                      | Some(Refusal.OperandNotLowered(1, _, why)) when f.Id = "operand-grouped-wide" ->
                          Expect.stringContains why "could fan out" "the wide operand is named as such"
                      | Some(Refusal.UnorderedLimit _) -> ()
                      | other -> failtestf "%s through %s: the boundary is %A" f.Id dialect.Name other

          testCase "the kit agrees with the reference over the in-memory interpreter, through the reference dialect"
          <| fun _ ->
              match Kit.run ReferenceDialect.dialect memoryHost with
              | Error e -> failtest e
              | Ok report ->
                  Kit.describe report
                  |> List.iter (printfn "conformance (reference, in memory): %s")

                  Expect.equal (Kit.counts report) (List.length Fixtures.all, 0, 0) "every fixture agreed"

          // Phase 103 (DECISIONS.md D36): the capped reads, over more rows than their cap.
          testCase
              "the capped reads take the cut law's verdicts over the in-memory interpreter, through the reference dialect"
          <| fun _ ->
              let verdicts =
                  Fixtures.capped
                  |> List.map (fun f -> f.Id, snd (Kit.cutFixture ReferenceDialect.dialect memoryHost.Execute f))

              for id, v in verdicts do
                  printfn "capped read (reference, in memory): %s %A" id v

              let kind (v: PlacementLaws.CutVerdict) =
                  match v with
                  | PlacementLaws.CutVerdict.Agreed -> "agreed"
                  | PlacementLaws.CutVerdict.Trimmed -> "trimmed"
                  | PlacementLaws.CutVerdict.Refused r ->
                      match r.Sum with
                      | Some sum -> sprintf "refused at %d (%s, the int sum %s)" r.Step r.Verb sum.Column
                      | None -> sprintf "refused at %d (%s)" r.Step r.Verb
                  | PlacementLaws.CutVerdict.Broken why -> "BROKEN: " + why

              Expect.equal
                  (verdicts |> List.map (fun (id, v) -> id, kind v))
                  [ "capped-sort-window", "refused at 1 (sort)"
                    "capped-distinct", "agreed"
                    "capped-distinct-local", "refused at 2 (distinct)"
                    "capped-pivot", "refused at 1 (pivot)"
                    "capped-row-by-row", "trimmed"
                    "capped-short", "refused at 2 (limit)"
                    "capped-within", "agreed"
                    "capped-page", "agreed"
                    // An int sum the statement carries reads every group's row, or is refused (D47).
                    "capped-intsum-derive", "refused at 1 (groupBy, the int sum total)"
                    "capped-intsum-limit", "refused at 1 (groupBy, the int sum total)"
                    "capped-intsum-within", "agreed"
                    "capped-intsum-over-cap", "refused at 3 (groupBy, the int sum total)" ]
                  "each capped read, as the reference engine returns its rows"

          testCase "the capped reads hold the cut law over the in-memory interpreter, through the SQL Server dialect"
          <| fun _ ->
              match Kit.runCapped SqlServer.dialect memoryHost with
              | Error e -> failtest e
              | Ok report ->
                  Kit.describe report
                  |> List.iter (printfn "capped reads (sqlserver, in memory): %s")

                  Expect.equal (Kit.counts report) (List.length Fixtures.capped, 0, 0) "every capped read held"

          testCase "the kit agrees with the reference over the in-memory interpreter, through the SQL Server dialect"
          <| fun _ ->
              match Kit.run SqlServer.dialect memoryHost with
              | Error e -> failtest e
              | Ok report ->
                  Kit.describe report
                  |> List.iter (printfn "conformance (sqlserver, in memory): %s")

                  Expect.equal (Kit.counts report) (List.length Fixtures.all, 0, 0) "every fixture agreed"

          testCase "a pin is checkable: a case-folded answer is predicted, another wrong answer is unexpected"
          <| fun _ ->
              let f = Fixtures.all |> List.find (fun f -> f.Id = "difference-collation-case")

              let folding: Host =
                  { memoryHost with
                      Execute =
                          fun s ->
                              let folded =
                                  Fixtures.physical
                                  |> Map.map (fun _ t ->
                                      { t with
                                          Columns =
                                              t.Columns
                                              |> List.map (fun c ->
                                                  Sample.column
                                                      c.Name
                                                      c.Type
                                                      ((Column.toCells c)
                                                       |> List.map (fun x ->
                                                           match x with
                                                           | Str v -> Str(v.ToLowerInvariant())
                                                           | other -> other))) })

                              ReferenceDialect.execute s folded |> Result.mapError HostFailure.Refused }

              match Kit.runWith [ f ] SqlServer.dialect folding with
              | Ok r ->
                  Expect.equal
                      (r.Fixtures |> List.map _.Verdict)
                      [ Verdict.DifferingAsPinned Pin.CaseInsensitiveCollation ]
                      "a case-insensitive engine"
              | Error e -> failtest e

              let wrong: Host =
                  { memoryHost with
                      Execute = fun _ -> Ok [ [ Int 42 ] ] }

              match Kit.runWith [ f ] SqlServer.dialect wrong with
              | Ok r ->
                  match r.Fixtures |> List.map _.Verdict with
                  | [ Verdict.DifferingUnexpectedly _ ] -> ()
                  | other -> failtestf "expected an unexpected difference, got %A" other
              | Error e -> failtest e

          testCase "the float summation pin predicts every order of the source rows, and the reference's is among them"
          <| fun _ ->
              let f =
                  Fixtures.all |> List.find (fun f -> f.Id = "difference-float-summation-order")

              let predicted = Kit.predicted Pin.FloatSummationOrder f
              Expect.equal (List.length predicted) 24 "four rows, every order"
              Expect.isTrue (predicted |> List.exists (Kit.agrees false (Kit.expected f))) "the reference's own order"

              Expect.isGreaterThan
                  (predicted |> List.distinct |> List.length)
                  1
                  "the fixture's sum does depend on the order"

          testCase "the emitted fixture set under conformance/ is what the kit emits, stamped with the kit version"
          <| fun _ ->
              let utf8 = UTF8Encoding(false)
              let emitted = emittedSet ()

              for path, text in emitted do
                  let full = Path.Combine(emittedDir (), path)

                  Expect.isTrue
                      (File.Exists full)
                      (sprintf "%s is missing: run the suite with --write-conformance" path)

                  Expect.equal (File.ReadAllText(full, utf8)) (text + "\n") (sprintf "%s is stale" path)
                  Expect.stringContains text (sprintf "\"kit\":\"%s\"" Kit.version) "stamped"

              let onDisk =
                  Directory.GetFiles(Path.Combine(emittedDir (), "fixtures"))
                  |> Array.map Path.GetFileName
                  |> Set.ofArray

              Expect.equal
                  onDisk
                  (emitted
                   |> List.choose (fun (p, _) ->
                       if p.StartsWith "fixtures/" then
                           Some(p.Substring 9)
                       else
                           None)
                   |> Set.ofList)
                  "no fixture file the kit no longer emits"

              Expect.equal
                  (Directory.GetFiles(Path.Combine(emittedDir (), "appends", "fixtures"))
                   |> Array.map Path.GetFileName
                   |> Set.ofArray)
                  (emitted
                   |> List.choose (fun (p, _) ->
                       if p.StartsWith "appends/fixtures/" then
                           Some(p.Substring 17)
                       else
                           None)
                   |> Set.ofList)
                  "no write fixture file the kit no longer emits"

          testCase "the dialect and the kit reference no database driver"
          <| fun _ ->
              for project in
                  [ "Fuaran.DB.Dialect.SqlServer"
                    "Fuaran.DB.Dialect.PostgreSql"
                    "Fuaran.DB.Conformance" ] do
                  let text =
                      File.ReadAllText(Path.Combine(repoRoot (), "src", project, project + ".fsproj"))

                  let references =
                      Regex.Matches(
                          text,
                          @"<(PackageReference|ProjectReference)\s[^>]*(Include|Update)\s*=\s*""([^""]+)"""
                      )
                      |> Seq.map (fun m ->
                          let target = m.Groups[3].Value

                          if m.Groups[1].Value = "ProjectReference" then
                              Path.GetFileNameWithoutExtension(target.Replace('\\', '/'))
                          else
                              target)
                      |> List.ofSeq

                  Expect.equal (references |> List.sort) [ "FSharp.Core"; "Fuaran.DB.Provider" ] project

          testCase
              "Phase 57 (D2d/F12): SqlServer.parameterValue refuses bad dates, overflow ticks, rounding decimals and non-finite floats without throwing"
          <| fun _ ->
              // Malformed dates must return Error, never throw FormatException
              Expect.isError (SqlServer.parameterValue (Date "not-a-date")) "malformed date"
              Expect.isError (SqlServer.parameterValue (Date "2026-02-30")) "impossible calendar date"
              Expect.isError (SqlServer.parameterValue (Date "0000-01-01")) "year 0 date"

              // Post-9999 or out-of-range timestamps must return Error, never throw Overflow/ArgumentOutOfRange
              Expect.isError (SqlServer.parameterValue (Timestamp "10000-01-01T00:00:00Z")) "post-9999 timestamp"
              Expect.isError (SqlServer.parameterValue (Timestamp "99999-12-31T23:59:59Z")) "extreme year timestamp"

              // >28-digit decimal silent rounding or underflow to 0m must return Error
              Expect.isError
                  (SqlServer.parameterValue (Decimal "0.12345678901234567890123456789999"))
                  ">28-digit fractional decimal would silently round"

              Expect.isError
                  (SqlServer.parameterValue (Decimal "0.00000000000000000000000000001"))
                  "tiny decimal would silently underflow to 0m"

              Expect.isError
                  (SqlServer.parameterValue (Decimal "12345678901234567890123456789.5"))
                  "large decimal with fraction would silently round"

              // Non-finite floats must return Error cleanly
              Expect.isError (SqlServer.parameterValue (Float Double.NaN)) "NaN float"
              Expect.isError (SqlServer.parameterValue (Float Double.PositiveInfinity)) "+Infinity float"
              Expect.isError (SqlServer.parameterValue (Float Double.NegativeInfinity)) "-Infinity float"

              // Valid values still bind cleanly
              Expect.isOk (SqlServer.parameterValue (Date "2026-06-02")) "valid date"
              Expect.isOk (SqlServer.parameterValue (Decimal "12345.6789")) "exact decimal"
              Expect.isOk (SqlServer.parameterValue (Float 3.14)) "finite float"

          testCase
              "Phase 94: SQL Server binds bounded nvarchar(4000) for strings <= 4000 chars and nvarchar(max) only past 4000"
          <| fun _ ->
              let lowerStringLiteral (s: string) =
                  let pipeline =
                      [ Filter(Binary(Eq, Col "channel", Lit(Str s)))
                        Limit(Slot.Lit 10, Slot.Lit 0) ]

                  match Policy.admit Fixtures.model Kit.subject (Ref "orders") pipeline with
                  | Error r -> failtestf "admit: %s" (Policy.describe r)
                  | Ok admitted ->
                      match FoldSplit.lower admitted SqlServer.dialect Bindings.none with
                      | Error r -> failtestf "lower: %s" (Refusal.describe r)
                      | Ok l -> l.Statement.Parameters |> List.find (fun p -> p.Type = StringType)

              let shortParam = lowerStringLiteral "web"
              Expect.equal shortParam.DialectType "nvarchar(4000)" "short string binds as bounded nvarchar(4000)"

              let emptyParam = lowerStringLiteral ""
              Expect.equal emptyParam.DialectType "nvarchar(4000)" "empty string binds with non-zero bounded length"

              let maxBoundedParam = lowerStringLiteral (String('a', 4000))

              Expect.equal
                  maxBoundedParam.DialectType
                  "nvarchar(4000)"
                  "4000-char string binds as bounded nvarchar(4000)"

              let overflowParam = lowerStringLiteral (String('a', 4001))
              Expect.equal overflowParam.DialectType "nvarchar(max)" "4001-char string falls back to nvarchar(max)"

              // Null string parameter (typed via Cast(StringType, Lit Null) in Coalesce) binds bounded nvarchar(4000).
              let nullPipeline =
                  [ Filter(Binary(Eq, Coalesce [ Col "channel"; Cast(StringType, Lit Null) ], Lit(Str "web")))
                    Limit(Slot.Lit 10, Slot.Lit 0) ]

              match Policy.admit Fixtures.model Kit.subject (Ref "orders") nullPipeline with
              | Error r -> failtestf "admit null: %s" (Policy.describe r)
              | Ok admitted ->
                  match FoldSplit.lower admitted SqlServer.dialect Bindings.none with
                  | Error r -> failtestf "lower null: %s" (Refusal.describe r)
                  | Ok l ->
                      let nullStr =
                          l.Statement.Parameters
                          |> List.find (fun p -> p.Type = StringType && p.Value = Null)

                      Expect.equal nullStr.DialectType "nvarchar(4000)" "null string binds as bounded nvarchar(4000)"

              // Direct helper surface: parameterTypeWithWidth and parameterSize honour declared width without truncation or zero size.
              Expect.equal
                  (SqlServer.parameterTypeWithWidth (Some 50) StringType (Str "web"))
                  "nvarchar(50)"
                  "declared width 50"

              Expect.equal (SqlServer.parameterSize (Some 50) StringType (Str "web")) (Some 50) "size 50"

              Expect.equal
                  (SqlServer.parameterTypeWithWidth (Some 50) StringType (Str ""))
                  "nvarchar(50)"
                  "empty string keeps non-zero declared width"

              Expect.equal
                  (SqlServer.parameterSize (Some 50) StringType (Str ""))
                  (Some 50)
                  "empty string non-zero size"

              Expect.equal
                  (SqlServer.parameterTypeWithWidth (Some 50) StringType (Str(String('x', 80))))
                  "nvarchar(4000)"
                  "value wider than declared width widens to 4000 instead of truncating"

              Expect.equal
                  (SqlServer.parameterSize (Some 50) StringType (Str(String('x', 80))))
                  (Some 4000)
                  "widens size to 4000"

              Expect.equal
                  (SqlServer.parameterTypeWithWidth (Some 0) StringType (Str ""))
                  "nvarchar(4000)"
                  "zero declared width falls back to 4000"

              Expect.equal
                  (SqlServer.parameterSize (Some 0) StringType (Str ""))
                  (Some 4000)
                  "zero declared width size falls back to 4000"

              Expect.equal
                  (SqlServer.parameterSize (Some 50) StringType (Str(String('x', 4001))))
                  (Some -1)
                  ">4000 falls back to -1 (max)"

              Expect.equal (SqlServer.parameterSize None StringType Null) (Some 4000) "null string size is 4000"
              Expect.equal (SqlServer.parameterSize None IntType (Int 7)) None "non-string returns None"
              Expect.equal (SqlServer.parameterType IntType (Int 7)) "int" "non-string uses mapType"

              // Actual SqlParameter binding surface (addParameter) emits Size=4000 for <=4000 / empty / null, Size=-1 only for >4000.
              use cmd = new SqlCommand()
              addParameter cmd "@p0" StringType (Str "web")
              addParameter cmd "@p1" StringType (Str "")
              addParameter cmd "@p2" StringType Null
              addParameter cmd "@p3" StringType (Str(String('a', 4000)))
              addParameter cmd "@p4" StringType (Str(String('a', 4001)))
              Expect.equal cmd.Parameters["@p0"].Size 4000 "short SqlParameter.Size"
              Expect.equal cmd.Parameters["@p1"].Size 4000 "empty SqlParameter.Size is non-zero bounded"
              Expect.equal cmd.Parameters["@p2"].Size 4000 "null string SqlParameter.Size"
              Expect.equal cmd.Parameters["@p3"].Size 4000 "4000-char SqlParameter.Size"
              Expect.equal cmd.Parameters["@p4"].Size -1 "4001-char SqlParameter.Size is -1 (max)"

              // SchemaTables.state composes with SqlServer.dialect without dropping bounded string parameter typing.
              match
                  SchemaTables.state
                      [ { Physical = "ORDERS"
                          Schema = "sales"
                          Name = "ORDERS" } ]
                      SqlServer.dialect
              with
              | Error e -> failtest e
              | Ok stated ->
                  let p =
                      match
                          Policy.admit
                              Fixtures.model
                              Kit.subject
                              (Ref "orders")
                              [ Filter(Binary(Eq, Col "channel", Lit(Str "web")))
                                Limit(Slot.Lit 5, Slot.Lit 0) ]
                      with
                      | Ok a ->
                          match FoldSplit.lower a stated Bindings.none with
                          | Ok l -> l.Statement.Parameters |> List.find (fun p -> p.Type = StringType)
                          | Error e -> failtestf "%A" e
                      | Error e -> failtestf "%A" e

                  Expect.equal p.DialectType "nvarchar(4000)" "SchemaTables.state preserves bounded parameter typing"

              // PostgreSQL continues emitting text for all string lengths.
              match
                  Policy.admit
                      Fixtures.model
                      Kit.subject
                      (Ref "orders")
                      [ Filter(Binary(Eq, Col "channel", Lit(Str "web")))
                        Limit(Slot.Lit 5, Slot.Lit 0) ]
              with
              | Ok a ->
                  match FoldSplit.lower a PostgreSql.dialect Bindings.none with
                  | Ok l ->
                      let pgStr = l.Statement.Parameters |> List.find (fun p -> p.Type = StringType)
                      Expect.equal pgStr.DialectType "text" "PostgreSQL unchanged"
                  | Error e -> failtestf "%A" e
              | Error e -> failtestf "%A" e

          // THE ARMED LEG. With a server configured it runs the kit against it and fails on any
          // unexpected difference; with none it is Pending — reported as ignored, never failed — and the
          // run's output says which it was.
          (match Environment.GetEnvironmentVariable serverVariable with
           | null
           | "" ->
               printfn
                   "conformance leg (sqlserver): PENDING — no server configured; set %s to a connection string to arm it"
                   serverVariable

               ptestCase (sprintf "PENDING: the kit against a real SQL Server (set %s to arm it)" serverVariable) ignore
           | connectionString ->
               testList
                   "ARMED"
                   [ // The one write (Phase 100, DECISIONS.md D34): every write fixture admitted is written
                     // by the engine and read back as the reference reads it back; every refused one is
                     // refused as it expects; an append past the engine's ceiling is refused by name.
                     testCase "the write fixtures against the configured SQL Server agree with the reference"
                     <| fun _ ->
                         let reports =
                             withDatabase "fuaran_db_append_" connectionString (fun conn ->
                                 AppendFixtures.run SqlServer.dialect (sqlWriteHost conn))

                         for r in reports do
                             printfn "write fixture (sqlserver, engine): %s %A" r.Fixture r.Verdict

                             match r.Verdict with
                             | AppendVerdict.Unexpected detail -> failtestf "%s: %s" r.Fixture detail
                             | AppendVerdict.Agreed
                             | AppendVerdict.RefusedAsExpected _
                             | AppendVerdict.DialectRefused _ -> ()

                     // An append-only table's life (Phase 101, DECISIONS.md D40): created twice, its key read
                     // from the engine's catalogue, appended to, appended to again at a taken key as a typed
                     // conflict that writes nothing, and both stream reads answered as the reference answers them.
                     testCase
                         "the stream scenario against the configured SQL Server: create, key, append, conflict and both reads"
                     <| fun _ ->
                         let steps =
                             withDatabase "fuaran_db_stream_" connectionString (fun conn ->
                                 StreamFixtures.run SqlServer.dialect (sqlStreamHost conn))

                         for name, verdict in steps do
                             printfn "stream scenario (sqlserver, engine): %s %A" name verdict
                             Expect.isOk verdict name

                         Expect.equal (List.length steps) 6 "every step ran"

                     // A timestamp keeps its unit through the engine: a column created at each unit reports
                     // that unit back, and an instant bound at it reads back whole.
                     testCase "a timestamp column at each unit reports its unit and round-trips its fraction"
                     <| fun _ -> timestampRoundTrip connectionString

                     testCase "the kit against the configured SQL Server agrees, or differs only as pinned"
                     <| fun _ ->
                         let report, version, collation = runAgainstServer SqlServer.dialect connectionString
                         let a, p, u = Kit.counts report

                         printfn "conformance leg (sqlserver): ARMED — engine %s, collation %s" version collation
                         Kit.describe report |> List.iter (printfn "conformance (sqlserver, engine): %s")

                         printfn
                             "conformance leg (sqlserver): %d agreed, %d differing as pinned, %d differing unexpectedly"
                             a
                             p
                             u

                         Expect.equal u 0 "no fixture differs unexpectedly"

                     testCase "the capped reads against the configured SQL Server hold the cut law (Phase 103)"
                     <| fun _ ->
                         let report =
                             withDatabase "fuaran_db_capped_" connectionString (fun conn ->
                                 match Kit.runCapped SqlServer.dialect (sqlHost conn) with
                                 | Ok report -> report
                                 | Error e -> failtestf "the seed could not be placed: %s" e)

                         Kit.describe report
                         |> List.iter (printfn "capped reads (sqlserver, engine): %s")

                         let _, _, u = Kit.counts report
                         Expect.equal u 0 "no capped read answered over a cut set of rows"

                     testCase "the staged shapes against the configured SQL Server equal the reference"
                     <| fun _ ->
                         for name, verdict in stagedAgainstServer connectionString do
                             printfn
                                 "staged shape (sqlserver, engine): %s %s"
                                 name
                                 (match verdict with
                                  | Ok() -> "agreed"
                                  | Error why -> "DIFFERED: " + why)

                             Expect.isOk verdict name

                     // A table outside the default schema (D25): created by plain DDL, read through the
                     // provider with its schema stated, beside a table of the same name in `dbo`.
                     testCase "a table in a second schema and one in the default schema read through the provider"
                     <| fun _ ->
                         withDatabase "fuaran_db_schema_" connectionString (fun conn ->
                             let version, _ = describeEngine conn

                             for ddl in ProviderTests.schemaLegDdl do
                                 nonQuery conn ddl

                             let host = sqlHost conn

                             let execute (s: Statement) =
                                 host.Execute s
                                 |> Result.mapError (function
                                     | HostFailure.Failed detail -> detail
                                     | HostFailure.Refused e -> sprintf "refused %A" e)

                             printfn "schema leg (sqlserver): ARMED — engine %s" version

                             ProviderTests.schemaLegChecks SqlServer.dialect execute
                             |> List.iter (printfn "schema leg (sqlserver): %s"))

                     testCase
                         "Phase 94: live SQL Server parity for grouped operands, MinGroupSize floors, and bounded nvarchar execution plan"
                     <| fun _ ->
                         withDatabase "fuaran_db_p94_" connectionString (fun conn ->
                             let makeModel (floor: int) : ModelNode =
                                 { Id = "m:p94live"
                                   Kind =
                                     NodeKind.Model
                                         { Name = "p94live"
                                           Classifications = [ "public"; "agg" ]
                                           Recordable = [ "public" ] }
                                   Children =
                                     [ { Id = "s:p94live"
                                         Kind = NodeKind.Source { Name = "p94live"; Fingerprint = None }
                                         Children =
                                           [ { Id = "t:facts"
                                               Kind = NodeKind.Table { Name = "facts"; Physical = "FACTS" }
                                               Children =
                                                 [ { Id = "c:facts.id"
                                                     Kind =
                                                       NodeKind.Column(
                                                           ColumnSpec.create "fact_id" "FACT_ID" IntType "public"
                                                       )
                                                     Children = [] }
                                                   { Id = "c:facts.ent"
                                                     Kind =
                                                       NodeKind.Column(
                                                           ColumnSpec.create "entity_id" "ENTITY_ID" IntType "public"
                                                       )
                                                     Children = [] }
                                                   { Id = "c:facts.day"
                                                     Kind =
                                                       NodeKind.Column(ColumnSpec.create "day" "DAY" DateType "public")
                                                     Children = [] }
                                                   { Id = "c:facts.tag"
                                                     Kind =
                                                       NodeKind.Column(
                                                           ColumnSpec.create "tag" "TAG" StringType "public"
                                                       )
                                                     Children = [] } ] }
                                             { Id = "t:events"
                                               Kind = NodeKind.Table { Name = "events"; Physical = "EVENTS" }
                                               Children =
                                                 [ { Id = "c:ev.ent"
                                                     Kind =
                                                       NodeKind.Column(
                                                           ColumnSpec.create "entity_id" "ENTITY_ID" IntType "public"
                                                       )
                                                     Children = [] }
                                                   { Id = "c:ev.val"
                                                     Kind =
                                                       NodeKind.Column(ColumnSpec.create "val" "VAL" FloatType "agg")
                                                     Children = [] } ] } ] }
                                       { Id = "j:facts_ev"
                                         Kind =
                                           NodeKind.Join
                                               { Name = "facts_events"
                                                 Left = "t:facts"
                                                 Right = "t:events"
                                                 On = [ "c:facts.ent", "c:ev.ent" ] }
                                         Children = [] }
                                       { Id = "l:p94live"
                                         Kind =
                                           NodeKind.Limit
                                               { Name = "p94live"
                                                 MaxRows = 100
                                                 MaxJoins = Some 4
                                                 MaxGroupKeys = Some 4
                                                 MinGroupSize = Some floor
                                                 TimeoutSeconds = Some 30 }
                                         Children = [] } ] }

                             let longStr = String('z', 4001)

                             let factsTable =
                                 { Schema =
                                     [ Field.create "fact_id" IntType
                                       Field.create "entity_id" IntType
                                       Field.create "day" DateType
                                       Field.create "tag" StringType ]
                                   Columns =
                                     [ Sample.column
                                           "fact_id"
                                           IntType
                                           [ Int 1; Int 2; Int 3; Int 4; Int 5; Int 6; Int 7 ]
                                       Sample.column
                                           "entity_id"
                                           IntType
                                           [ Int 1; Int 1; Int 1; Int 2; Int 3; Null; Int 99 ]
                                       Sample.column
                                           "day"
                                           DateType
                                           [ Date "2026-06-02"
                                             Date "2026-06-02"
                                             Date "2026-06-02"
                                             Date "2026-06-02"
                                             Date "2026-06-02"
                                             Date "2026-06-02"
                                             Date "2026-06-01" ]
                                       Sample.column
                                           "tag"
                                           StringType
                                           [ Str "web"
                                             Str ""
                                             Str "store"
                                             Str "web"
                                             Str longStr
                                             Str "web"
                                             Str "old" ] ] }

                             let eventsTable =
                                 { Schema = [ Field.create "entity_id" IntType; Field.create "val" FloatType ]
                                   Columns =
                                     [ Sample.column
                                           "entity_id"
                                           IntType
                                           [ Int 1
                                             Int 1
                                             Int 2
                                             Int 2
                                             Int 2
                                             Int 2
                                             Null
                                             Null
                                             Null
                                             Null
                                             Int 99
                                             Int 99
                                             Int 99
                                             Int 99 ]
                                       Sample.column
                                           "val"
                                           FloatType
                                           [ Float 10.0
                                             Float 20.0
                                             Float 5.0
                                             Float 15.0
                                             Float 25.0
                                             Float 35.0
                                             Float 1.0
                                             Float 2.0
                                             Float 3.0
                                             Float 4.0
                                             Float 9.0
                                             Float 9.0
                                             Float 9.0
                                             Float 9.0 ] ] }

                             let host = sqlHost conn

                             let physicalSeed =
                                 Map.ofList
                                     [ "FACTS",
                                       { factsTable with
                                           Schema =
                                               [ Field.create "FACT_ID" IntType
                                                 Field.create "ENTITY_ID" IntType
                                                 Field.create "DAY" DateType
                                                 Field.create "TAG" StringType ] }
                                       "EVENTS",
                                       { eventsTable with
                                           Schema = [ Field.create "ENTITY_ID" IntType; Field.create "VAL" FloatType ] } ]

                             match host.Seed physicalSeed with
                             | Error e -> failtestf "seed: %s" e
                             | Ok() -> ()

                             let tables = Map.ofList [ "facts", factsTable; "events", eventsTable ]

                             let aggOp: Operand =
                                 { Name = "ev_agg"
                                   Table = "events"
                                   Pipeline =
                                     [ GroupBy(
                                           [ "entity_id" ],
                                           [ { Name = "total_val"
                                               Fn = Sum
                                               Of = "val"
                                               Weight = None }
                                             { Name = "n_val"
                                               Fn = Count
                                               Of = "val"
                                               Weight = None } ]
                                       ) ] }

                             let subject: Subject =
                                 { Principal = "analyst"
                                   Attributes = Map.empty
                                   Grants =
                                     [ { Classification = "public"
                                         Level = GrantLevel.RowLevel }
                                       { Classification = "agg"
                                         Level = GrantLevel.Aggregate } ] }

                             let execLive (stmt: Statement) (_: Map<string, Table>) =
                                 match host.Execute stmt with
                                 | Ok rows -> Ok rows
                                 | Error(HostFailure.Refused e) -> Error e
                                 | Error(HostFailure.Failed detail) ->
                                     failtestf "SQL Server failed: %s\nSQL: %s" detail stmt.Text

                             for floor in [ 1; 3 ] do
                                 let m = makeModel floor

                                 for kind in [ Left; Inner ] do
                                     let pipeline =
                                         [ Filter(Binary(Eq, Col "day", Lit(Date "2026-06-02")))
                                           Join(Ref "ev_agg", [ "entity_id", "entity_id" ], kind)
                                           Sort [ Slot.Lit "fact_id", Asc ]
                                           Limit(Slot.Lit 50, Slot.Lit 0) ]

                                     match Policy.admitWith m subject [ aggOp ] (Ref "facts") pipeline with
                                     | Error r -> failtestf "admit: %s" (Policy.describe r)
                                     | Ok admitted ->
                                         match FoldSplit.lower admitted SqlServer.dialect Bindings.none with
                                         | Error r -> failtestf "lower: %s" (Refusal.describe r)
                                         | Ok l ->
                                             let case: PlacementCase =
                                                 { Model = m
                                                   Source = Ref "facts"
                                                   Pipeline = admitted.Pipeline
                                                   Operands = admitted.Operands
                                                   Bindings = Bindings.none
                                                   Tables = tables }

                                             match PlacementLaws.placed execLive case l with
                                             | PlacementLaws.Answered actual ->
                                                 Expect.equal
                                                     actual
                                                     (PlacementLaws.reference case)
                                                     (sprintf
                                                         "live SQL Server floor=%d kind=%A exact parity"
                                                         floor
                                                         kind)
                                             | other -> failtestf "live unexpected %A" other

                             // String length boundary round-trip on live SQL Server: "", "web", and 4001-char string.
                             let m1 = makeModel 1

                             for needle in [ ""; "web"; longStr ] do
                                 let pipeline =
                                     [ Filter(Binary(Eq, Col "tag", Lit(Str needle)))
                                       Sort [ Slot.Lit "fact_id", Asc ]
                                       Limit(Slot.Lit 50, Slot.Lit 0) ]

                                 match Policy.admit m1 subject (Ref "facts") pipeline with
                                 | Error r -> failtestf "admit str: %s" (Policy.describe r)
                                 | Ok admitted ->
                                     match FoldSplit.lower admitted SqlServer.dialect Bindings.none with
                                     | Error r -> failtestf "lower str: %s" (Refusal.describe r)
                                     | Ok l ->
                                         let case: PlacementCase =
                                             { Model = m1
                                               Source = Ref "facts"
                                               Pipeline = admitted.Pipeline
                                               Operands = []
                                               Bindings = Bindings.none
                                               Tables = tables }

                                         match PlacementLaws.placed execLive case l with
                                         | PlacementLaws.Answered actual ->
                                             Expect.equal
                                                 actual
                                                 (PlacementLaws.reference case)
                                                 (sprintf "live SQL Server string len=%d parity" needle.Length)
                                         | other -> failtestf "live str unexpected %A" other

                             // Verify real SQL Server SHOWPLAN_XML on an indexed nvarchar(50) column has NO PlanAffectingConvert warning.
                             nonQuery conn "CREATE TABLE [IDX_CODES] ([ID] int NOT NULL, [CODE] nvarchar(50) NOT NULL)"
                             nonQuery conn "CREATE INDEX [IX_IDX_CODES_CODE] ON [IDX_CODES] ([CODE]) INCLUDE ([ID])"

                             nonQuery
                                 conn
                                 "INSERT INTO [IDX_CODES] ([ID], [CODE]) VALUES (1, N'alpha'), (2, N'beta'), (3, N'gamma')"

                             let showplan (sql: string) (ps: (string * ColumnType * Cell) list) : string =
                                 nonQuery conn "SET STATISTICS XML ON"

                                 try
                                     use cmd = new SqlCommand(sql, conn)

                                     for name, ty, cell in ps do
                                         addParameter cmd name ty cell

                                     use reader = cmd.ExecuteReader()
                                     let plans = ResizeArray<string>()

                                     let rec drain () =
                                         while reader.Read() do
                                             if reader.FieldCount = 1 && not (reader.IsDBNull 0) then
                                                 let v = string (reader.GetValue 0)

                                                 if v.Contains("<ShowPlanXML") then
                                                     plans.Add v

                                         if reader.NextResult() then
                                             drain ()

                                     drain ()
                                     String.concat "\n" plans
                                 finally
                                     nonQuery conn "SET STATISTICS XML OFF"

                             let seekPlan =
                                 showplan
                                     "SELECT [ID] FROM [IDX_CODES] WHERE [CODE] = @p0"
                                     [ "@p0", StringType, Str "beta" ]

                             Expect.isNonEmpty seekPlan "SHOWPLAN_XML returned a plan"

                             Expect.isFalse
                                 (seekPlan.Contains("PlanAffectingConvert"))
                                 (sprintf "bounded nvarchar(4000) must not trigger PlanAffectingConvert:\n%s" seekPlan)

                             Expect.stringContains seekPlan "Index Seek" "bounded nvarchar parameter uses Index Seek"

                             Expect.stringContains
                                 seekPlan
                                 "nvarchar(4000)"
                                 "plan declares bounded nvarchar(4000) parameter"

                             // The grouped operand's query compiles, its scan read as written: SQL Server withholds the
                             // narrowing (DECISIONS.md D49).
                             let semiPlanPipeline =
                                 [ Filter(Binary(Eq, Col "day", Lit(Date "2026-06-02")))
                                   Join(Ref "ev_agg", [ "entity_id", "entity_id" ], Left)
                                   Sort [ Slot.Lit "fact_id", Asc ]
                                   Limit(Slot.Lit 50, Slot.Lit 0) ]

                             match Policy.admitWith m1 subject [ aggOp ] (Ref "facts") semiPlanPipeline with
                             | Error r -> failtestf "admit semi plan: %s" (Policy.describe r)
                             | Ok admitted ->
                                 match FoldSplit.lower admitted SqlServer.dialect Bindings.none with
                                 | Error r -> failtestf "lower semi plan: %s" (Refusal.describe r)
                                 | Ok l ->
                                     let semiPlan =
                                         showplan
                                             l.Statement.Text
                                             (l.Statement.Parameters |> List.map (fun p -> p.Marker, p.Type, p.Value))

                                     Expect.isNonEmpty semiPlan "SHOWPLAN_XML returned the grouped operand's plan"

                                     Expect.isFalse
                                         (l.Statement.Text.Contains "EXISTS")
                                         "the grouped operand's scan is not narrowed")

                     // One day's rows joined to grouped operands, with the plan compiled for a day of a tenth
                     // of the rows (Phase 121, DECISIONS.md D49): the page reads grow with the rows.
                     testCase
                         "the page reads of a day's rows joined to grouped operands grow with the rows, on a plan compiled for a tenth of them"
                     <| fun _ ->
                         let statement, (smallRows, smallReads), (largeRows, largeReads), uses =
                             pageReadLeg connectionString

                         let ratio = float largeReads / float smallReads

                         printfn
                             "page reads (sqlserver, engine): %d rows read %d pages; %d rows read %d pages on the same plan (x%.1f, bound x%.1f)"
                             smallRows
                             smallReads
                             largeRows
                             largeReads
                             ratio
                             pageReadBound

                         Expect.equal smallRows pageReadRows "the small day answers its rows"
                         Expect.equal largeRows (10 * pageReadRows) "the large day answers its rows"
                         Expect.equal uses [ 2L, 1L ] "one plan, compiled once and run for both days"
                         Expect.isGreaterThan smallReads 0L "the engine reported the small day's reads"

                         Expect.isLessThanOrEqual
                             ratio
                             pageReadBound
                             (sprintf
                                 "ten times the rows read %d pages against %d, over the bound:\n%s"
                                 largeReads
                                 smallReads
                                 statement.Text)

                     // The falsifier: a dialect that reads a bit as a condition is caught by the engine.
                     testCase "the kit goes red over the engine for a dialect that reads a bit as a condition"
                     <| fun _ ->
                         let broken =
                             { SqlServer.dialect with
                                 Name = "sqlserver-broken"
                                 ValueAsCondition = id }

                         let report, _, _ = runAgainstServer broken connectionString
                         let _, _, u = Kit.counts report
                         Expect.isGreaterThan u 0 "the engine refuses a bit where a condition is required" ]) ]
