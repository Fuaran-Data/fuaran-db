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
    @ [ Construct.Cast StringType
        Construct.Rounding RoundingMode.HalfEven
        Construct.EmptyList
        Construct.Interpolation ]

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

/// Write the emitted fixture set under `conformance/` (`--write-conformance`).
let writeConformance () =
    let utf8 = UTF8Encoding(false)

    for path, text in Kit.emit () do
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

let private addParameter (cmd: SqlCommand) (name: string) (ty: ColumnType) (value: Cell) =
    let p = SqlParameter(name, sqlType ty)

    match ty with
    | StringType -> p.Size <- -1
    | TimestampType _ -> p.Scale <- 0uy
    | DecimalType ->
        p.Precision <- 38uy
        p.Scale <- 10uy
    | IntType
    | FloatType
    | BoolType
    | DateType -> ()

    match SqlServer.parameterValue value with
    | Ok v -> p.Value <- v
    | Error e -> failwith e

    cmd.Parameters.Add p |> ignore

let private nonQuery (conn: SqlConnection) (text: string) =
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

/// The engine's version and the database's collation.
let private describeEngine (conn: SqlConnection) : string * string =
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
let private withDatabase (prefix: string) (connectionString: string) (f: SqlConnection -> 'a) : 'a =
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
                    DecimalType ] do
                  Expect.equal (SqlServer.columnType (SqlServer.mapType t)) (Some t) (ColumnType.tag t)

              Expect.equal (SqlServer.mapType DecimalType) "decimal(38, 10)" "the exact decimal"
              Expect.equal (SqlServer.columnType "NUMERIC(18,2)") (Some DecimalType) "numeric reads as decimal"
              Expect.equal (SqlServer.columnType "bigint") None "bigint has no column"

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
              let emitted = Kit.emit ()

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
                   [ // A timestamp keeps its unit through the engine: a column created at each unit reports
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
