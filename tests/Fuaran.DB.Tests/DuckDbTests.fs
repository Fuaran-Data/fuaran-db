/// The DuckDB dialect (Phase 77): its spelling, its refusals reached by the kit's fixtures, the kit
/// agreeing with the reference over the in-memory interpreter through it, the in-process live DuckDB
/// conformance leg (zero external containers), staged shapes, second-schema tables, linguistic
/// collation falsifier, and local CSV / Parquet file-backed tables.
module Fuaran.DB.Tests.DuckDbTests

open System
open System.IO
open System.Numerics
open DuckDB.NET.Data
open Expecto
open Fuaran.Core
open Fuaran.Compute
open Fuaran.DB
open Fuaran.DB.Provider
open Fuaran.DB.Dialect
open Fuaran.DB.Conformance

/// The constructs the DuckDB dialect lowers that the SQL Server dialect refuses: the kit's fixture
/// that reaches each lowers it through DuckDB instead.
let private mappedHereRefusedThere: Construct list =
    [ Construct.Function Replace
      Construct.Operator Contains
      Construct.Operator StartsWith
      Construct.Operator EndsWith
      // a string partition, compared as bytes here and under the column's collation on SQL Server (D39)
      Construct.Window(RowNumber, None, [ StringType ], [ IntType, Asc ])
      // an exact quotient at a scale DECIMAL(38, 10) holds: HUGEINT division here, none on SQL Server (D41)
      Construct.Rounding(RoundingMode.HalfEven, 2, [ DecimalType; IntType ], 0) ]

// ---- the in-process DuckDB host: DuckDB.NET.Data.Full, in the test suite only ----

let private addParameter (cmd: DuckDBCommand) (value: Cell) =
    let p = DuckDBParameter()

    match DuckDb.parameterValue value with
    | Ok v -> p.Value <- v
    | Error e -> failwith e

    cmd.Parameters.Add p |> ignore

let private nonQuery (conn: DuckDBConnection) (text: string) =
    use cmd = new DuckDBCommand(text, conn)
    cmd.ExecuteNonQuery() |> ignore

/// A host over one open in-memory DuckDB connection.
let duckDbHost (conn: DuckDBConnection) : Host =
    { Seed =
        fun tables ->
            try
                for KeyValue(name, t) in tables do
                    nonQuery conn (DuckDb.dropTable name)

                    match DuckDb.createTable name (t.Schema |> List.map (fun f -> f.Name, f.Type)) with
                    | Ok ddl -> nonQuery conn ddl
                    | Error why -> failwith why

                    let insert = DuckDb.insertRow name (t.Schema |> List.map _.Name)

                    for i in 0 .. Table.rowCount t - 1 do
                        use cmd = new DuckDBCommand(insert, conn)
                        t.Columns |> List.iter (fun c -> addParameter cmd (Column.cell i c))
                        cmd.ExecuteNonQuery() |> ignore

                Ok()
            with e ->
                Error e.Message
      Execute =
        fun statement ->
            try
                use cmd = new DuckDBCommand(statement.Text, conn)

                for p in statement.Parameters do
                    addParameter cmd p.Value

                use reader = cmd.ExecuteReader()
                let rows = ResizeArray<Result<Cell list, EvalError>>()

                while reader.Read() do
                    rows.Add(
                        statement.Columns
                        |> List.mapi (fun i o -> DuckDb.decodeCell o.Type (reader.GetValue i))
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
let duckDbWriteHost (conn: DuckDBConnection) : WriteHost =
    { Host = duckDbHost conn
      Append =
        fun w ->
            try
                use cmd = new DuckDBCommand(w.Text, conn)

                for p in w.Parameters do
                    addParameter cmd p.Value

                Ok(cmd.ExecuteNonQuery())
            with e ->
                Error(HostFailure.Failed e.Message) }

/// A scenario host over one open connection (Phase 101, DECISIONS.md D40): the read host, the table's
/// creation and the append run as commands, an engine error read as DuckDB's error type and its message,
/// and the key read from the engine's catalogue.
let duckDbStreamHost (conn: DuckDBConnection) : StreamHost =
    let engineError (e: exn) : EngineError =
        match e with
        | :? DuckDBException as d ->
            { Code = string d.ErrorType
              Message = d.Message }
        | e -> { Code = ""; Message = e.Message }

    { Host = duckDbHost conn
      Drop =
        fun table ->
            try
                nonQuery conn (DuckDb.dropTable table)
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
                use cmd = new DuckDBCommand(w.Text, conn)

                for p in w.Parameters do
                    addParameter cmd p.Value

                Ok(cmd.ExecuteNonQuery())
            with e ->
                Error(engineError e)
      Key =
        fun table ->
            try
                use cmd = new DuckDBCommand(SqlServerTests.primaryKeyQuery "$1", conn)
                addParameter cmd (Str table)
                use r = cmd.ExecuteReader()
                let key = ResizeArray<string>()

                while r.Read() do
                    key.Add(r.GetString 0)

                Ok(List.ofSeq key)
            with e ->
                Error e.Message }

/// Run `f` over a fresh in-memory DuckDB connection.
let withInMemoryDb (f: DuckDBConnection -> 'a) : 'a =
    use conn = new DuckDBConnection("DataSource=:memory:")
    conn.Open()
    f conn

/// A law executor over in-process DuckDB: each statement runs after its tables are seeded. A table with no
/// columns has no DDL; the law sample's empty ledger is never read here.
let private lawExecutor (host: Host) : PlacementLaws.Executor =
    fun statement tables ->
        match host.Seed(tables |> Map.filter (fun _ t -> not (List.isEmpty t.Schema))) with
        | Error e -> Error(EvalError.TypeError("seed: " + e))
        | Ok() ->
            match host.Execute statement with
            | Ok rows -> Ok rows
            | Error(HostFailure.Refused e) -> Error e
            | Error(HostFailure.Failed detail) -> Error(EvalError.TypeError detail)

/// The DuckDB engine version reported by `SELECT version()`.
let engineVersion (conn: DuckDBConnection) : string =
    use cmd = new DuckDBCommand("SELECT version()", conn)
    string (cmd.ExecuteScalar())

/// One instant per unit DuckDB holds, as canonical text.
let private timestampsByUnit =
    [ TimeUnit.Seconds, "2026-06-02T09:30:15Z"
      TimeUnit.Milliseconds, "2026-06-02T09:30:15.123Z"
      TimeUnit.Microseconds, "2026-06-02T09:30:15.123456Z" ]

/// Escapes a local file path for a DuckDB single-quoted SQL string literal.
let private sqlPath (path: string) : string =
    "'" + path.Replace("\\", "/").Replace("'", "''") + "'"

/// Builds a fresh temp directory for CSV/Parquet fixtures and deletes it after `f`.
let private withTempDir (f: string -> 'a) : 'a =
    let dir =
        Path.Combine(Path.GetTempPath(), "fuaran-db-duckdb-" + Guid.NewGuid().ToString("N"))

    Directory.CreateDirectory dir |> ignore

    try
        f dir
    finally
        if Directory.Exists dir then
            Directory.Delete(dir, true)

[<Tests>]
let tests =
    let text = SqlServerTests.textOf DuckDb.dialect

    testList
        "DuckDB dialect"
        [ // The one write (Phase 100, DECISIONS.md D34), in process: every admitted write fixture is
          // written by the engine and read back as the reference reads it back, and every refused one is
          // refused as it expects. DuckDB keeps no ceiling on an append's size, so none is refused by name.
          testCase "the write fixtures run in process: written by the engine and read back as the reference reads them"
          <| fun _ ->
              let reports =
                  withInMemoryDb (fun conn -> AppendFixtures.run DuckDb.dialect (duckDbWriteHost conn))

              for r in reports do
                  match r.Verdict with
                  | AppendVerdict.Agreed
                  | AppendVerdict.RefusedAsExpected _ -> ()
                  | other -> failtestf "%s: %A" r.Fixture other

              Expect.equal
                  (reports
                   |> List.filter (fun r -> r.Verdict = AppendVerdict.Agreed)
                   |> List.length)
                  5
                  "the five admitted appends, the 700-row one and the 64-bit key among them"

          // An append-only table's life (Phase 101, DECISIONS.md D40), in process: created twice, its key
          // read back from the engine's catalogue, appended to, appended to again at a taken key as a typed
          // conflict that writes nothing, and both stream reads answered as the reference answers them.
          testCase "the stream scenario runs in process: create, key, append, conflict and both reads"
          <| fun _ ->
              let steps =
                  withInMemoryDb (fun conn -> StreamFixtures.run DuckDb.dialect (duckDbStreamHost conn))

              for name, verdict in steps do
                  printfn "stream scenario (duckdb, engine): %s %A" name verdict
                  Expect.isOk verdict name

              Expect.equal
                  (steps |> List.map fst)
                  [ "create"
                    "key"
                    "append"
                    "conflict"
                    "read stream-range"
                    "read feed-after" ]
                  "every step ran"

          // The falsifier: a dialect that names no conflict code reads the same key violation as a failure.
          testCase "a dialect naming no conflict code reads the key violation as a failure, and the scenario goes red"
          <| fun _ ->
              let broken =
                  { DuckDb.dialect with
                      Name = "duckdb-no-conflict"
                      KeyConflictCodes = [] }

              let steps =
                  withInMemoryDb (fun conn -> StreamFixtures.run broken (duckDbStreamHost conn))

              match List.last steps with
              | "conflict", Error why -> Expect.stringContains why "not a conflict" "named as a failure"
              | other -> failtestf "the conflict step should fail: %A" other

          testCase "identifiers are double-quoted with a quote doubled, parameters are positional from $1"
          <| fun _ ->
              Expect.equal (DuckDb.quote "Orders") "\"Orders\"" "plain"
              Expect.equal (DuckDb.quote "a\"b") "\"a\"\"b\"" "doubled quote"
              Expect.equal (DuckDb.marker 0) "$1" "first"
              Expect.equal (DuckDb.marker 2) "$3" "third"

          testCase "a string is read under the POSIX collation, a column at its scan and a parameter at its marker"
          <| fun _ ->
              let t = text "filter-param"

              Expect.stringContains
                  t
                  "(CAST(\"ORD_CHANNEL\" AS VARCHAR) COLLATE \"POSIX\") AS "
                  "the scanned string column"

              Expect.stringContains t "(CAST($1 AS VARCHAR) COLLATE \"POSIX\")" "the string parameter"
              Expect.stringContains t "\"ORD_ID\" AS " "an int column as it is"
              Expect.isFalse (t.Contains "\"ORD_ID\" COLLATE") "no collation on an int"
              Expect.stringContains (text "filter-compare-int") "> $1)" "an int parameter as it is"

          testCase "a page orders nulls last natively and pages by LIMIT and OFFSET"
          <| fun _ ->
              Expect.stringContains (text "page-id") "ORDER BY \"c1\" ASC NULLS LAST LIMIT $1 OFFSET $2" "ascending"

              Expect.stringContains
                  (text "page-price-desc")
                  "ORDER BY \"c4\" DESC NULLS LAST LIMIT $1 OFFSET $2"
                  "descending"

          testCase "booleans are conditions as they are, and aggregates are spelled for DuckDB's types"
          <| fun _ ->
              let boolFilter = text "filter-bool-column"
              Expect.stringContains boolFilter "WHERE \"c7\")" "a boolean column is a condition"
              Expect.stringContains boolFilter "LIMIT $1 OFFSET $2" "capped at MaxRows at the SQL boundary"

              Expect.stringContains
                  (text "filter-condition-as-value")
                  "((\"c3\" > $1) = \"c7\")"
                  "a condition is a value"

              let g = text "group-by-channel"
              Expect.stringContains g "count(\"c1\")" "count"
              Expect.stringContains g "CAST(sum(\"c3\") AS BIGINT)" "int sum cast to bigint"
              Expect.stringContains g "avg(CAST(\"c3\" AS DOUBLE))" "mean cast to double"
              let b = text "group-min-max-bool"
              Expect.stringContains b "bool_and(\"c7\")" "boolean minimum"
              Expect.stringContains b "bool_or(\"c7\")" "boolean maximum"

          testCase "a timestamp column's DDL keeps its unit's precision, and a nanosecond one is refused by name"
          <| fun _ ->
              Expect.equal (DuckDb.mapType (TimestampType TimeUnit.Seconds)) "TIMESTAMP_S" "seconds"
              Expect.equal (DuckDb.mapType (TimestampType TimeUnit.Milliseconds)) "TIMESTAMP_MS" "milliseconds"
              Expect.equal (DuckDb.mapType (TimestampType TimeUnit.Microseconds)) "TIMESTAMP" "microseconds"
              Expect.isSome (DuckDb.typeRefusal (TimestampType TimeUnit.Nanoseconds)) "nanoseconds refused"

              Expect.isError
                  (DuckDb.createTable "t" [ "at", TimestampType TimeUnit.Nanoseconds ])
                  "createTable refuses nanosecond column"

              Expect.isSome
                  (DuckDb.refuses (Construct.Parameter(TimestampType TimeUnit.Nanoseconds)))
                  "nanosecond parameter refused"

          testCase "the type map: every column type to an engine type and back"
          <| fun _ ->
              let types =
                  [ IntType
                    FloatType
                    BoolType
                    StringType
                    DateType
                    TimestampType TimeUnit.Seconds
                    TimestampType TimeUnit.Milliseconds
                    TimestampType TimeUnit.Microseconds
                    DecimalType
                    Int64Type ]

              for t in types do
                  Expect.equal
                      (DuckDb.columnType (DuckDb.mapType t))
                      (Some t)
                      (sprintf "%A round-trips through %s" t (DuckDb.mapType t))

              Expect.equal (DuckDb.mapType DecimalType) "DECIMAL(38, 10)" "exact decimal scale"
              Expect.equal (DuckDb.columnType "BIGINT") (Some Int64Type) "bigint is the 64-bit integer (D46)"
              Expect.equal (DuckDb.columnType "INT8") (Some Int64Type) "int8 is its alias"
              Expect.equal (DuckDb.columnType "HUGEINT") None "hugeint outgrows 64 bits"
              Expect.equal (DuckDb.columnType "UBIGINT") None "an unsigned 64-bit integer outgrows the signed one"

              Expect.equal
                  (DuckDb.decodeCell Int64Type (box System.Int64.MinValue))
                  (Ok(Int64 System.Int64.MinValue))
                  "the smallest reads whole"

              Expect.equal
                  (DuckDb.decodeCell IntType (box 2500000005L))
                  (Error(OverflowError "sum overflowed int32: 2500000005"))
                  "an int keeps narrowing"

              Expect.equal (DuckDb.columnType "TIMESTAMPTZ") None "timestamptz carries offset"
              Expect.equal (DuckDb.columnType "BLOB") None "blob has no column type"

          testCase "a parameter binds as the driver types it, and a result cell decodes into its column type"
          <| fun _ ->
              Expect.equal
                  (DuckDb.decodeCell IntType (box 2500000005L))
                  (Error(OverflowError "sum overflowed int32: 2500000005"))
                  "int64 past int32, the reference's refusal"

              Expect.equal
                  (DuckDb.decodeCell IntType (box (BigInteger 2500000005L)))
                  (Error(OverflowError "sum overflowed int32: 2500000005"))
                  "BigInteger past int32, the reference's refusal"

              Expect.equal (DuckDb.decodeCell IntType (box (BigInteger 42))) (Ok(Int 42)) "BigInteger in range"
              Expect.equal (DuckDb.decodeCell DecimalType (box 12.5000m)) (Ok(Decimal "12.5")) "canonical decimal"
              Expect.equal (DuckDb.decodeCell DateType (box (DateOnly(2026, 6, 2)))) (Ok(Date "2026-06-02")) "date"
              Expect.equal (DuckDb.decodeCell DateType (box (DateTime(2026, 6, 2)))) (Ok(Date "2026-06-02")) "datetime"

              Expect.equal
                  (DuckDb.decodeCell (TimestampType TimeUnit.Seconds) (box (DateTime(2026, 6, 2, 9, 30, 0))))
                  (Ok(Timestamp "2026-06-02T09:30:00Z"))
                  "timestamp"

              Expect.equal (DuckDb.decodeCell BoolType (box DBNull.Value)) (Ok Null) "null"
              Expect.isError (DuckDb.decodeCell IntType (box "seven")) "wrong shape"

          testCase "DuckDb.parameterValue refuses bad dates, overflow ticks, rounding decimals and non-finite floats"
          <| fun _ ->
              Expect.isError (DuckDb.parameterValue (Date "not-a-date")) "malformed date"
              Expect.isError (DuckDb.parameterValue (Date "2026-02-30")) "impossible date"
              Expect.isError (DuckDb.parameterValue (Date "0000-01-01")) "year 0 date"
              Expect.isError (DuckDb.parameterValue (Timestamp "10000-01-01T00:00:00Z")) "post-9999 timestamp"
              Expect.isError (DuckDb.parameterValue (Timestamp "2026-06-02T09:30:15.123456789Z")) "nanosecond timestamp"

              Expect.isError
                  (DuckDb.parameterValue (Decimal "0.12345678901234567890123456789999"))
                  ">28-digit decimal would silently round"

              Expect.isError
                  (DuckDb.parameterValue (Decimal "0.00000000000000000000000000001"))
                  "tiny decimal would silently underflow"

              Expect.isError (DuckDb.parameterValue (Float Double.NaN)) "NaN"
              Expect.isError (DuckDb.parameterValue (Float Double.PositiveInfinity)) "+Infinity"
              Expect.isError (DuckDb.parameterValue (Float Double.NegativeInfinity)) "-Infinity"
              Expect.isOk (DuckDb.parameterValue (Date "2026-06-02")) "valid date"
              Expect.isOk (DuckDb.parameterValue (Decimal "12345.6789")) "exact decimal"
              Expect.isOk (DuckDb.parameterValue (Float 3.14)) "finite float"

          testCase "an instant's day and a date truncation are admitted, a cast to a timestamp refused by name (D42)"
          <| fun _ ->
              Expect.stringContains (text "cast-instant-to-day") "CAST(\"c3\" AS DATE)" "the day"

              Expect.stringContains
                  (text "date-trunc-of-day")
                  "CAST(date_trunc((CAST($4 AS VARCHAR) COLLATE \"POSIX\"), CAST(\"c2\" AS TIMESTAMP)) AS DATE)"
                  "the truncation over a zoneless timestamp"

              Expect.isNone (DuckDb.refuses (Construct.Cast DateType)) "an instant's day lowers"
              Expect.isNone (DuckDb.refuses (Construct.Function DateTrunc)) "a truncation lowers"

              Expect.isSome
                  (DuckDb.refuses (Construct.Cast(TimestampType TimeUnit.Microseconds)))
                  "Cast to TimestampType refused by name"

              Expect.isSome
                  (DuckDb.refuses (Construct.DecimalOperator(Mul, (38, 10), (38, 10))))
                  "DECIMAL(38,10) * DECIMAL(38,10) precision overflow refused by name"

          testCase
              "the week DuckDB would write begins on the reference's Monday, though the planner keeps it local (D42)"
          <| fun _ ->
              let days =
                  (Map.find "calendar" Fixtures.tables).Columns
                  |> List.find (fun c -> c.Name = "day")
                  |> Column.toCells
                  |> List.filter (fun c -> c <> Null)

              let schema = [ Field.create "day" DateType ]

              withInMemoryDb (fun conn ->
                  for day in days do
                      let reference =
                          DataFrame.evalExprInRow
                              Map.empty
                              schema
                              [ day ]
                              (ApplyFn(DateTrunc, [ Lit(Str "week"); Col "day" ]))

                      use cmd =
                          new DuckDBCommand("SELECT CAST(date_trunc('week', CAST($1 AS TIMESTAMP)) AS DATE)", conn)

                      addParameter cmd day

                      Expect.equal
                          (DuckDb.decodeCell DateType (cmd.ExecuteScalar()) |> Result.mapError string)
                          (reference |> Result.mapError string)
                          (sprintf "the week of %A" day))

          testCase "DuckDB rounds as the reference does, at the values an added half would move (D50)"
          <| fun _ ->
              let dec (text: string) = Cell.decimal text |> Option.get

              let floats =
                  [ 0.49999999999999994
                    0.5
                    1.5
                    2.5
                    2.4999999999999996
                    0.2
                    0.0
                    4503599627370495.5
                    4503599627370497.0
                    9007199254740991.0 ]

              let cases =
                  [ for x in floats do
                        FloatType, Float x
                        FloatType, Float -x
                    for text in [ "0.5"; "-0.5"; "2.4999"; "-2.5"; "17"; "0" ] do
                        DecimalType, dec text
                    FloatType, Null ]

              withInMemoryDb (fun conn ->
                  for ty, x in cases do
                      let reference =
                          DataFrame.evalExprInRow Map.empty [ Field.create "x" ty ] [ x ] (ApplyFn(Round, [ Col "x" ]))

                      let operand = sprintf "CAST($1 AS %s)" (DuckDb.mapType ty)

                      use cmd =
                          new DuckDBCommand(
                              "SELECT CAST("
                              + DuckDb.dialect.RenderFunction (Construct.Function Round) [ operand ]
                              + sprintf " AS %s)" (DuckDb.mapType ty),
                              conn
                          )

                      addParameter cmd x

                      Expect.equal
                          (DuckDb.decodeCell ty (cmd.ExecuteScalar()) |> Result.mapError string)
                          (reference |> Result.mapError string)
                          (sprintf "%A" x))

          testCase "every refusal the dialect declares is named, and a kit fixture reaches each at lowering"
          <| fun _ ->
              let reached =
                  Fixtures.all
                  |> List.choose (fun f ->
                      match SqlServerTests.boundaryOf DuckDb.dialect f with
                      | Some(Refusal.DialectRefuses(_, c, _))
                      | Some(Refusal.ConstructExcluded(_, c)) -> Some c
                      | _ -> None)
                  |> Set.ofList

              let refused =
                  SqlServerTests.constructs |> List.filter (fun c -> (DuckDb.refuses c).IsSome)

              Expect.isNonEmpty refused "the dialect refuses something"

              for c in refused do
                  Expect.isTrue (Set.contains c reached) (sprintf "no fixture reaches the refused %A" c)

          testCase "every fixture naming a construct reaches it through DuckDB, or DuckDB lowers it"
          <| fun _ ->
              for f in Fixtures.all do
                  match f.Reaches with
                  | None -> ()
                  | Some c when List.contains c mappedHereRefusedThere ->
                      Expect.isNone (DuckDb.refuses c) (sprintf "%s: %A is lowered here" f.Id c)

                      match SqlServerTests.boundaryOf DuckDb.dialect f with
                      | Some(Refusal.DialectRefuses _ as r)
                      | Some(Refusal.ConstructExcluded _ as r) -> failtestf "%s stopped at %A" f.Id r
                      | _ -> ()
                  | Some c ->
                      match SqlServerTests.boundaryOf DuckDb.dialect f with
                      | Some(Refusal.DialectRefuses(_, r, _))
                      | Some(Refusal.ConstructExcluded(_, r)) when r = c -> ()
                      | other -> failtestf "%s: expected the boundary at %A, got %A" f.Id c other

          testCase "the subset lowers: no fixture of the subset or the derives stops at a dialect refusal"
          <| fun _ ->
              for f in Fixtures.subset @ Fixtures.derives do
                  match SqlServerTests.boundaryOf DuckDb.dialect f with
                  | Some(Refusal.DialectRefuses _ as r) -> failtestf "%s stopped at %A" f.Id r
                  | _ -> ()

          testCase
              "the window fixtures lower whole through each dialect, but for the bucket number and what it refuses (D39)"
          <| fun _ ->
              for dialect in [ DuckDb.dialect; PostgreSql.dialect; SqlServer.dialect ] do
                  for f in Fixtures.windows do
                      // A fixture's closing bound is an unordered limit, which stays local (D27): a window
                      // that lowers leaves the boundary there.
                      let lowered =
                          function
                          | None
                          | Some(Refusal.UnorderedLimit _) -> true
                          | Some _ -> false

                      match f.Reaches, SqlServerTests.boundaryOf dialect f with
                      | _, Some(Refusal.WindowNotLowered(_, NTile _, _)) when f.Id = "window-ntile" -> ()
                      | Some c, Some(Refusal.DialectRefuses(_, r, _)) when r = c -> ()
                      | Some c, b when lowered b && dialect.Refuses c = None -> ()
                      | None, b when lowered b && f.Id <> "window-ntile" -> ()
                      | _, other -> failtestf "%s through %s: %A" f.Id dialect.Name other

          testCase "the kit agrees with the reference over the in-memory interpreter, through the DuckDB dialect"
          <| fun _ ->
              match Kit.run DuckDb.dialect SqlServerTests.memoryHost with
              | Error e -> failtest e
              | Ok report -> Expect.equal (Kit.counts report) (List.length Fixtures.all, 0, 0) "every fixture agreed"

          testCase "no library package (including Fuaran.DB.Dialect.DuckDb) references DuckDB.NET"
          <| fun _ ->
              let root = SqlServerTests.repoRoot ()

              let libProjects =
                  Directory.GetFiles(Path.Combine(root, "src"), "*.fsproj", SearchOption.AllDirectories)

              Expect.isNonEmpty libProjects "found library projects"

              for proj in libProjects do
                  let text = File.ReadAllText proj

                  Expect.isFalse
                      (text.Contains("DuckDB.NET", StringComparison.OrdinalIgnoreCase))
                      (sprintf "%s must not reference DuckDB.NET" proj)

          // ---- LIVE IN-PROCESS DUCKDB CERTIFICATION (runs on every test pass, zero containers) ----

          testList
              "in-process DuckDB certification"
              [ testCase "timestamp columns at each unit report their unit and round-trip their fraction"
                <| fun _ ->
                    withInMemoryDb (fun conn ->
                        for unit, text in timestampsByUnit do
                            let ty = TimestampType unit
                            let table = "at_" + ColumnType.tag ty

                            match DuckDb.createTable table [ "at", ty ] with
                            | Ok ddl -> nonQuery conn ddl
                            | Error why -> failtestf "%A: refused: %s" unit why

                            use insert = new DuckDBCommand(DuckDb.insertRow table [ "at" ], conn)
                            addParameter insert (Timestamp text)
                            insert.ExecuteNonQuery() |> ignore

                            use reported =
                                new DuckDBCommand("SELECT typeof(\"at\") FROM " + DuckDb.quote table, conn)

                            let engineType = string (reported.ExecuteScalar())

                            Expect.equal
                                (DuckDb.columnType engineType)
                                (Some ty)
                                (sprintf "%s reports %A" engineType unit)

                            use select =
                                new DuckDBCommand("SELECT " + DuckDb.quote "at" + " FROM " + DuckDb.quote table, conn)

                            Expect.equal
                                (DuckDb.decodeCell ty (select.ExecuteScalar()))
                                (Ok(Timestamp text))
                                (sprintf "%A reads back whole" unit))

                testCase
                    "the full Fuaran.DB.Conformance kit agrees against in-process DuckDB, or differs only as pinned"
                <| fun _ ->
                    withInMemoryDb (fun conn ->
                        let version = engineVersion conn

                        match Kit.run DuckDb.dialect (duckDbHost conn) with
                        | Error e -> failtestf "seed failed on DuckDB %s: %s" version e
                        | Ok report ->
                            let agreed, pinned, unexpected = Kit.counts report

                            printfn
                                "conformance (duckdb %s): %d agreed, %d differing as pinned, %d unexpected"
                                version
                                agreed
                                pinned
                                unexpected

                            for line in Kit.describe report do
                                printfn "  %s" line

                            Expect.equal unexpected 0 "no unexpected differences against in-process DuckDB"
                            Expect.equal (agreed + pinned) (List.length Fixtures.all) "all fixtures accounted for")

                testCase "the quotient law holds against in-process DuckDB, every mode at every scale it admits (D41)"
                <| fun _ ->
                    withInMemoryDb (fun conn ->
                        let execute = lawExecutor (duckDbHost conn)

                        // Seven templates under each of the thirty-five roundings, once.
                        let results = PlacementLaws.quotientLaws DuckDb.dialect execute 19041 245

                        for r in results do
                            printfn
                                "the quotient law (duckdb, in process): [%s] %s%s"
                                (if r.Passed then "held" else "FAILED")
                                r.Law
                                (r.Counterexample |> Option.map (fun c -> " -- " + c) |> Option.defaultValue "")

                        Expect.isEmpty
                            (results |> List.filter (fun r -> not r.Passed))
                            "every quotient answers as the reference's")

                testCase "the int sum laws hold against in-process DuckDB, capped and not (D47)"
                <| fun _ ->
                    withInMemoryDb (fun conn ->
                        // Eighteen templates, ten times over.
                        let results =
                            PlacementLaws.intSumLaws DuckDb.dialect (lawExecutor (duckDbHost conn)) 19047 180

                        for r in results do
                            printfn
                                "the int sum laws (duckdb, in process): [%s] %s%s"
                                (if r.Passed then "held" else "FAILED")
                                r.Law
                                (r.Counterexample |> Option.map (fun c -> " -- " + c) |> Option.defaultValue "")

                        Expect.isEmpty
                            (results |> List.filter (fun r -> not r.Passed))
                            "every int sum answers as the reference's")

                testCase "every quotient fixture lowers whole through DuckDB but the two it refuses by name (D41)"
                <| fun _ ->
                    for f in Fixtures.quotients do
                        match f.Reaches, SqlServerTests.boundaryOf DuckDb.dialect f with
                        // The fixture's closing page is unordered, so it alone stays after the split.
                        | None, Some(Refusal.UnorderedLimit _) -> ()
                        | Some c, Some(Refusal.DialectRefuses(_, r, _)) when r = c -> ()
                        | _, other -> failtestf "%s: boundary %A" f.Id other

                testCase "a quotient over an operand of more than ten places raises in DuckDB, never rounds it (D41)"
                <| fun _ ->
                    // The operand's places come from an earlier derive, which the lowering cannot see: DuckDB
                    // holds the sum at twelve places, and the route raises rather than read it at ten.
                    let twelve = Cell.decimal "0.000000000001" |> Option.get

                    let f =
                        { (Fixtures.quotients |> List.head) with
                            Id = "quotient-twelve-places"
                            Pipeline =
                                [ Derive("x", Binary(Add, Col "num", Lit twelve))
                                  Derive("q", Fixtures.quotient RoundingMode.HalfEven 2 (Col "x") (Col "den"))
                                  Limit(Slot.Lit 100, Slot.Lit 0) ] }

                    match SqlServerTests.boundaryOf DuckDb.dialect f with
                    | Some(Refusal.UnorderedLimit _) -> ()
                    | other -> failtestf "the quotient lowers, its closing page alone left: %A" other

                    withInMemoryDb (fun conn ->
                        let host = duckDbHost conn

                        match host.Seed Fixtures.physical with
                        | Error e -> failtest e
                        | Ok() ->
                            match Kit.runWith [ f ] DuckDb.dialect host with
                            | Error e -> failtest e
                            | Ok report ->
                                Expect.equal (Kit.counts report) (0, 0, 1) "the engine raised, which the kit reports"

                                Expect.stringContains
                                    (String.concat "\n" (Kit.describe report))
                                    "more than ten places"
                                    "the raise names the operand's places")

                testCase "the capped reads against in-process DuckDB hold the cut law (Phase 103)"
                <| fun _ ->
                    withInMemoryDb (fun conn ->
                        match Kit.runCapped DuckDb.dialect (duckDbHost conn) with
                        | Error e -> failtestf "seed failed on DuckDB: %s" e
                        | Ok report ->
                            Kit.describe report
                            |> List.iter (printfn "capped reads (duckdb, in process): %s")

                            for f in Fixtures.capped do
                                printfn
                                    "capped read (duckdb, in process): %s %A"
                                    f.Id
                                    (snd (Kit.cutFixture DuckDb.dialect (duckDbHost conn).Execute f))

                            Expect.equal
                                (Kit.counts report)
                                (List.length Fixtures.capped, 0, 0)
                                "no capped read answered over a cut set of rows")

                testCase "the staged shapes against in-process DuckDB equal the reference"
                <| fun _ ->
                    withInMemoryDb (fun conn ->
                        let host = duckDbHost conn

                        match host.Seed Sample.Staged.physical with
                        | Error e -> failtestf "staged seed failed: %s" e
                        | Ok() ->
                            let execute (s: Statement) =
                                host.Execute s
                                |> Result.mapError (function
                                    | HostFailure.Failed detail -> detail
                                    | HostFailure.Refused e -> sprintf "refused %A" e)

                            for name, floor, pipeline in Sample.Staged.engineRuns do
                                match Sample.Staged.admitAt floor Sample.Staged.subject pipeline with
                                | Error r -> failtestf "%s: policy refused: %s" name (Policy.describe r)
                                | Ok admitted ->
                                    match Sample.Staged.placed DuckDb.dialect execute admitted with
                                    | Error e -> failtestf "%s: placed failed: %s" name e
                                    | Ok(_, answer) ->
                                        let expected = Sample.Staged.reference admitted

                                        Expect.isTrue
                                            (Kit.agrees true answer expected)
                                            (sprintf "%s: engine answered %A; reference %A" name answer expected))

                testCase "a table in a second schema and one in the default schema read through the provider"
                <| fun _ ->
                    withInMemoryDb (fun conn ->
                        for ddl in ProviderTests.schemaLegDdl do
                            nonQuery conn ddl

                        let host = duckDbHost conn

                        let execute (s: Statement) =
                            host.Execute s
                            |> Result.mapError (function
                                | HostFailure.Failed detail -> detail
                                | HostFailure.Refused e -> sprintf "refused %A" e)

                        ProviderTests.schemaLegChecks DuckDb.dialect execute
                        |> List.iter (printfn "schema leg (duckdb): %s"))

                testCase "COLLATE POSIX overrides a NOCASE database collation, and a bare-string falsifier goes red"
                <| fun _ ->
                    withInMemoryDb (fun conn ->
                        nonQuery conn "SET default_collation = 'nocase'"
                        let host = duckDbHost conn

                        match host.Seed Fixtures.physical with
                        | Error e -> failtest e
                        | Ok() ->
                            let collationFixtures =
                                [ "difference-collation-case"; "difference-collation-order" ]
                                |> List.map (fun id -> Fixtures.all |> List.find (fun f -> f.Id = id))

                            match Kit.runWith collationFixtures DuckDb.dialect host with
                            | Error e -> failtest e
                            | Ok report ->
                                Expect.equal
                                    (Kit.counts report)
                                    (2, 0, 0)
                                    "DuckDb.dialect agreed over default_collation = nocase"

                            let bareStrings =
                                { DuckDb.dialect with
                                    ReadValue = fun _ v -> v }

                            match Kit.runWith collationFixtures bareStrings host with
                            | Error e -> failtest e
                            | Ok report ->
                                let _, pinned, unexpected = Kit.counts report

                                Expect.isGreaterThan
                                    (pinned + unexpected)
                                    0
                                    "bare-string falsifier differed under default_collation = nocase")

                testCase "CSV and Parquet file-backed tables certify the full conformance kit against the reference"
                <| fun _ ->
                    withTempDir (fun dir ->
                        withInMemoryDb (fun conn ->
                            let host = duckDbHost conn

                            // Seed the reference tables into DuckDB and export them to Parquet and CSV
                            match host.Seed Fixtures.physical with
                            | Error e -> failtest e
                            | Ok() ->
                                let tableNames = Fixtures.physical |> Map.keys |> Seq.toList

                                for name in tableNames do
                                    let parquetPath = Path.Combine(dir, name + ".parquet")
                                    let csvPath = Path.Combine(dir, name + ".csv")

                                    nonQuery
                                        conn
                                        ("COPY "
                                         + DuckDb.quote name
                                         + " TO "
                                         + sqlPath parquetPath
                                         + " (FORMAT PARQUET)")

                                    nonQuery
                                        conn
                                        ("COPY "
                                         + DuckDb.quote name
                                         + " TO "
                                         + sqlPath csvPath
                                         + " (FORMAT CSV, HEADER true, NULL '\\N')")

                                // 1. Parquet-backed views on a fresh in-memory connection (zero base tables)
                                withInMemoryDb (fun parquetConn ->
                                    for name in tableNames do
                                        let parquetPath = Path.Combine(dir, name + ".parquet")

                                        nonQuery
                                            parquetConn
                                            ("CREATE VIEW "
                                             + DuckDb.quote name
                                             + " AS SELECT * FROM read_parquet("
                                             + sqlPath parquetPath
                                             + ")")

                                    let parquetHost =
                                        { duckDbHost parquetConn with
                                            Seed = fun _ -> Ok() }

                                    match Kit.runWith Fixtures.all DuckDb.dialect parquetHost with
                                    | Error e -> failtestf "Parquet kit failed: %s" e
                                    | Ok report ->
                                        let agreed, pinned, unexpected = Kit.counts report

                                        printfn
                                            "conformance (duckdb Parquet views): %d agreed, %d differing as pinned, %d unexpected"
                                            agreed
                                            pinned
                                            unexpected

                                        Expect.equal unexpected 0 "zero unexpected differences over Parquet views"

                                        Expect.equal
                                            (agreed + pinned)
                                            Fixtures.all.Length
                                            "all Parquet fixtures accounted for")

                                // 2. CSV-backed views with explicit model-driven column types on a fresh connection
                                withInMemoryDb (fun csvConn ->
                                    for KeyValue(name, t) in Fixtures.physical do
                                        let csvPath = Path.Combine(dir, name + ".csv")

                                        let colTypes =
                                            t.Schema
                                            |> List.map (fun f ->
                                                "'"
                                                + f.Name.Replace("'", "''")
                                                + "': '"
                                                + DuckDb.mapType f.Type
                                                + "'")
                                            |> String.concat ", "

                                        nonQuery
                                            csvConn
                                            ("CREATE VIEW "
                                             + DuckDb.quote name
                                             + " AS SELECT * FROM read_csv("
                                             + sqlPath csvPath
                                             + ", header=true, nullstr='\\N', columns={"
                                             + colTypes
                                             + "})")

                                    let csvHost =
                                        { duckDbHost csvConn with
                                            Seed = fun _ -> Ok() }

                                    match Kit.runWith Fixtures.all DuckDb.dialect csvHost with
                                    | Error e -> failtestf "CSV kit failed: %s" e
                                    | Ok report ->
                                        let agreed, pinned, unexpected = Kit.counts report

                                        printfn
                                            "conformance (duckdb CSV views): %d agreed, %d differing as pinned, %d unexpected"
                                            agreed
                                            pinned
                                            unexpected

                                        Kit.describe report
                                        |> List.filter (fun line -> line.Contains "UNEXPECTEDLY")
                                        |> List.iter (printfn "conformance (duckdb CSV views): %s")

                                        Expect.equal unexpected 0 "zero unexpected differences over CSV views"

                                        Expect.equal
                                            (agreed + pinned)
                                            Fixtures.all.Length
                                            "all CSV fixtures accounted for"))) ] ]
