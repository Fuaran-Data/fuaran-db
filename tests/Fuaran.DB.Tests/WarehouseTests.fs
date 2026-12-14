/// The warehouse legs (Phase 38, DECISIONS.md D38): the conformance kit through the SHIPPED SQL Server
/// dialect against Azure Synapse and a Microsoft Fabric warehouse, and through the SHIPPED PostgreSQL
/// dialect against Amazon Redshift. Each leg is armed by its own variable and is a visible Pending, never
/// a failure, where the variable is unset; no variant value exists, and none is added without an armed
/// run that shows what it must spell or refuse.
///
/// A warehouse is not given a database of its own per run, as the SQL Server and PostgreSQL legs are: a
/// dedicated SQL pool is itself a database, a warehouse endpoint is commonly handed out as one database with
/// no right to create another, and the PostgreSQL leg's database options are PostgreSQL's own. So the T-SQL
/// legs run in the database the connection string names, refuse to start when it already holds a table the
/// kit would replace, and drop every table they seeded; the Redshift leg runs in a schema it creates for the
/// run and drops after it.
module Fuaran.DB.Tests.WarehouseTests

open System
open System.Collections.Generic
open Microsoft.Data.SqlClient
open Npgsql
open Expecto
open Fuaran.DB.Dialect
open Fuaran.DB.Conformance

/// Arms the Azure Synapse leg: a connection string to a dedicated or serverless SQL pool.
let synapseVariable = "FUARAN_DB_SYNAPSE"

/// Arms the Amazon Redshift leg: a connection string to a Redshift endpoint, provisioned or serverless.
let redshiftVariable = "FUARAN_DB_REDSHIFT"

/// Arms the Microsoft Fabric leg: a connection string to a Fabric Data Warehouse's T-SQL endpoint.
let fabricVariable = "FUARAN_DB_FABRIC"

/// An engine leg: a visible Pending when `variable` is unset or empty, and the tests `armed` builds from
/// its value otherwise. `lookup` reads the variable.
let leg (lookup: string -> string) (variable: string) (engine: string) (armed: string -> Test list) : Test =
    match lookup variable with
    | null
    | "" -> ptestCase (sprintf "PENDING: the kit against %s (set %s to arm it)" engine variable) ignore
    | value -> testList "ARMED" (armed value)

/// The leg over the process environment, saying in the run's output when it is Pending.
let private environmentLeg (variable: string) (engine: string) (armed: string -> Test list) : Test =
    match Environment.GetEnvironmentVariable variable with
    | null
    | "" ->
        printfn
            "conformance leg (%s): PENDING — no endpoint configured; set %s to a connection string to arm it"
            engine
            variable
    | _ -> ()

    leg Environment.GetEnvironmentVariable variable engine armed

/// Which T-SQL engine answered, read from `SERVERPROPERTY('EngineEdition')`. The values are the vendor's
/// documented ones; no live run has confirmed them here (D38). A run certifies only the engine it names.
[<RequireQualifiedAccess>]
type TSqlEngine =
    /// EngineEdition 6: an Azure Synapse dedicated SQL pool.
    | DedicatedSqlPool
    /// EngineEdition 11, which names both a Synapse serverless SQL pool and a Fabric warehouse endpoint;
    /// the leg's variable says which was configured, and `@@VERSION` is reported beside it.
    | ServerlessOrFabric
    /// Any other edition: another T-SQL endpoint, named by its number.
    | Other of edition: int

module TSqlEngine =

    let ofEdition (edition: int) : TSqlEngine =
        match edition with
        | 6 -> TSqlEngine.DedicatedSqlPool
        | 11 -> TSqlEngine.ServerlessOrFabric
        | n -> TSqlEngine.Other n

    let describe (engine: TSqlEngine) : string =
        match engine with
        | TSqlEngine.DedicatedSqlPool -> "a dedicated SQL pool (EngineEdition 6)"
        | TSqlEngine.ServerlessOrFabric -> "a serverless SQL pool or a Fabric warehouse (EngineEdition 11)"
        | TSqlEngine.Other n -> sprintf "another T-SQL endpoint (EngineEdition %d)" n

/// Every table a T-SQL leg seeds: the kit's and the write fixtures' ledger, by physical name.
let seededTables: string list =
    (Map.keys Fixtures.physical |> List.ofSeq)
    @ (Map.keys AppendFixtures.physical |> List.ofSeq)
    |> List.distinct

/// A host whose seed records every table it placed, so the leg can drop them after the run.
let private recording (placed: HashSet<string>) (host: Host) : Host =
    { host with
        Seed =
            fun tables ->
                for KeyValue(name, _) in tables do
                    placed.Add name |> ignore

                host.Seed tables }

/// Print a kit run against `engine` fixture by fixture, then fail on any fixture that differs unexpectedly.
let private expectKit (engine: string) (described: string) (report: Report) =
    printfn "conformance leg (%s): ARMED — %s" engine described

    PostgreSqlTests.fixtureLines report
    |> List.iter (printfn "conformance (%s, engine): %s" engine)

    Kit.describe report |> List.iter (printfn "conformance (%s, engine): %s" engine)
    let _, _, u = Kit.counts report
    Expect.equal u 0 "no fixture differs unexpectedly"

/// Print each write fixture's verdict against `engine`, then fail on any that differs unexpectedly.
let private expectWrites (engine: string) (reports: AppendReport list) =
    let unexpected =
        reports
        |> List.choose (fun r ->
            printfn "write fixture (%s, engine): %s %A" engine r.Fixture r.Verdict

            match r.Verdict with
            | AppendVerdict.Unexpected detail -> Some(r.Fixture + ": " + detail)
            | AppendVerdict.Agreed
            | AppendVerdict.RefusedAsExpected _
            | AppendVerdict.DialectRefused _ -> None)

    Expect.isEmpty unexpected "no write fixture differs unexpectedly"

/// Print a capped run against `engine` (`Kit.runCapped`, DECISIONS.md D36), then fail on any capped read
/// answered over a cut set of rows.
let private expectCapped (engine: string) (report: Report) =
    Kit.describe report
    |> List.iter (printfn "capped reads (%s, engine): %s" engine)

    let _, _, u = Kit.counts report
    Expect.equal u 0 "no capped read answered over a cut set of rows"

// ---- the T-SQL warehouses: Synapse and Fabric, through the shipped SQL Server dialect ----

let private scalar (conn: SqlConnection) (text: string) : string =
    try
        use cmd = new SqlCommand(text, conn)

        match cmd.ExecuteScalar() with
        | null -> "unreported"
        | :? DBNull -> "unreported"
        | v -> string v
    with e ->
        sprintf "unreported (%s)" e.Message

/// What answered: the engine class, then its product version, edition, `@@VERSION` and the database's
/// collation, each `unreported` where the endpoint does not answer it.
let describeTSql (conn: SqlConnection) : TSqlEngine * string =
    let edition = scalar conn "SELECT CAST(SERVERPROPERTY('EngineEdition') AS int)"

    let engine =
        match Int32.TryParse edition with
        | true, n -> TSqlEngine.ofEdition n
        | false, _ -> TSqlEngine.Other -1

    engine,
    sprintf
        "%s; product version %s, edition %s, collation %s; @@VERSION %s"
        (TSqlEngine.describe engine)
        (scalar conn "SELECT CAST(SERVERPROPERTY('ProductVersion') AS nvarchar(128))")
        (scalar conn "SELECT CAST(SERVERPROPERTY('Edition') AS nvarchar(128))")
        (scalar conn "SELECT CAST(DATABASEPROPERTYEX(DB_NAME(), 'Collation') AS nvarchar(128))")
        ((scalar conn "SELECT @@VERSION").Replace('\n', ' ').Replace('\r', ' '))

/// `f` over an open connection to the database the connection string names. It refuses to start when that
/// database already holds, in the caller's default schema, a table the kit would replace, and drops every
/// table the run seeded afterwards: the leg never replaces a table it did not create.
let withWarehouse (connectionString: string) (f: SqlConnection -> HashSet<string> -> 'a) : 'a =
    let builder = SqlConnectionStringBuilder(connectionString)
    builder.Pooling <- false
    use conn = new SqlConnection(builder.ConnectionString)
    conn.Open()

    let present =
        seededTables
        |> List.filter (fun name ->
            use cmd =
                new SqlCommand("SELECT COUNT(*) FROM sys.tables WHERE name = @p0 AND schema_id = SCHEMA_ID()", conn)

            cmd.Parameters.Add(SqlParameter("@p0", name)) |> ignore
            Convert.ToInt32(cmd.ExecuteScalar()) > 0)

    if not (List.isEmpty present) then
        failtestf
            "the configured database already holds %s; the leg replaces the kit's tables, so point it at a database dedicated to the suite"
            (String.Join(", ", present))

    let placed = HashSet<string>()

    try
        f conn placed
    finally
        for name in placed do
            try
                SqlServerTests.nonQuery conn (SqlServer.dropTable name)
            with e ->
                printfn "warehouse leg: could not drop %s: %s" name e.Message

/// The T-SQL leg's armed tests, through the shipped `SqlServer.dialect` and nothing else.
let tsqlArmed (engine: string) (connectionString: string) : Test list =
    [ testCase (sprintf "the %s endpoint states which engine answered" engine)
      <| fun _ ->
          withWarehouse connectionString (fun conn _ ->
              let _, described = describeTSql conn
              printfn "conformance leg (%s): ARMED — %s" engine described)

      testCase (
          sprintf "the kit through the shipped SQL Server dialect against %s agrees, or differs only as pinned" engine
      )
      <| fun _ ->
          let report, described =
              withWarehouse connectionString (fun conn placed ->
                  let _, described = describeTSql conn

                  match Kit.run SqlServer.dialect (recording placed (SqlServerTests.sqlHost conn)) with
                  | Ok report -> report, described
                  | Error e -> failtestf "the seed could not be placed on %s: %s" engine e)

          expectKit engine described report

      testCase (sprintf "the capped reads through the shipped SQL Server dialect against %s hold the cut law" engine)
      <| fun _ ->
          let report =
              withWarehouse connectionString (fun conn placed ->
                  match Kit.runCapped SqlServer.dialect (recording placed (SqlServerTests.sqlHost conn)) with
                  | Ok report -> report
                  | Error e -> failtestf "the seed could not be placed on %s: %s" engine e)

          expectCapped engine report

      testCase (sprintf "the write fixtures through the shipped SQL Server dialect against %s agree" engine)
      <| fun _ ->
          let reports =
              withWarehouse connectionString (fun conn placed ->
                  let host = SqlServerTests.sqlWriteHost conn

                  AppendFixtures.run
                      SqlServer.dialect
                      { host with
                          Host = recording placed host.Host })

          expectWrites engine reports ]

// ---- Redshift, through the shipped PostgreSQL dialect ----

/// The connection string a Redshift leg opens: the caller's, unpooled, so the schema the run sets on its
/// `search_path` belongs to that one connection. The driver is used as the PostgreSQL leg uses it: Npgsql 10
/// marks its Redshift compatibility mode as doing nothing, and whether its catalog type loading needs turning
/// off against Redshift is for an armed run to show (D38).
let redshiftConnectionString (connectionString: string) : string =
    let builder = NpgsqlConnectionStringBuilder(connectionString)
    builder.Pooling <- false
    builder.ConnectionString

/// What answered: `version()`, which on Redshift names the cluster's build beside the PostgreSQL release it
/// descends from.
let describeRedshift (conn: NpgsqlConnection) : string =
    try
        use cmd = new NpgsqlCommand("SELECT version()", conn)
        let version = string (cmd.ExecuteScalar())

        if version.Contains("Redshift", StringComparison.Ordinal) then
            "Amazon Redshift; version() " + version
        else
            "another PostgreSQL-wire endpoint; version() " + version
    with e ->
        sprintf "unreported (%s)" e.Message

/// `f` over an open connection whose `search_path` is a schema created for the run and dropped after it,
/// so every table the kit seeds lands there and nothing outside it is replaced.
let withRedshiftSchema (connectionString: string) (f: NpgsqlConnection -> 'a) : 'a =
    use conn = new NpgsqlConnection(redshiftConnectionString connectionString)
    conn.Open()

    let schema =
        "fuaran_db_conformance_" + Guid.NewGuid().ToString("N").Substring(0, 12)

    PostgreSqlTests.nonQuery conn ("CREATE SCHEMA " + PostgreSql.quote schema)

    try
        PostgreSqlTests.nonQuery conn ("SET search_path TO " + PostgreSql.quote schema)
        f conn
    finally
        PostgreSqlTests.nonQuery conn ("DROP SCHEMA " + PostgreSql.quote schema + " CASCADE")

/// The Redshift leg's armed tests, through the shipped `PostgreSql.dialect` and nothing else.
let redshiftArmed (connectionString: string) : Test list =
    [ testCase "the Redshift endpoint states which engine answered"
      <| fun _ ->
          withRedshiftSchema connectionString (fun conn ->
              printfn "conformance leg (redshift): ARMED — %s" (describeRedshift conn))

      testCase "the kit through the shipped PostgreSQL dialect against Redshift agrees, or differs only as pinned"
      <| fun _ ->
          let report, described =
              withRedshiftSchema connectionString (fun conn ->
                  let described = describeRedshift conn

                  match Kit.run PostgreSql.dialect (PostgreSqlTests.pgHost conn) with
                  | Ok report -> report, described
                  | Error e -> failtestf "the seed could not be placed on Redshift: %s" e)

          expectKit "redshift" described report

      testCase "the capped reads through the shipped PostgreSQL dialect against Redshift hold the cut law"
      <| fun _ ->
          let report =
              withRedshiftSchema connectionString (fun conn ->
                  match Kit.runCapped PostgreSql.dialect (PostgreSqlTests.pgHost conn) with
                  | Ok report -> report
                  | Error e -> failtestf "the seed could not be placed on Redshift: %s" e)

          expectCapped "redshift" report

      testCase "the write fixtures through the shipped PostgreSQL dialect against Redshift agree"
      <| fun _ ->
          let reports =
              withRedshiftSchema connectionString (fun conn ->
                  AppendFixtures.run PostgreSql.dialect (PostgreSqlTests.pgWriteHost conn))

          expectWrites "redshift" reports ]

let private isPending (t: Test) =
    match t with
    | TestLabel(_, _, FocusState.Pending) -> true
    | _ -> false

[<Tests>]
let tests =
    testList
        "warehouse legs"
        [ testCase "each warehouse leg is Pending, never a failure, when its variable is unset or empty"
          <| fun _ ->
              for unset in [ null; "" ] do
                  for variable in [ synapseVariable; redshiftVariable; fabricVariable ] do
                      let t =
                          leg (fun _ -> unset) variable variable (fun _ -> failtest "armed without a value")

                      Expect.isTrue (isPending t) (sprintf "%s unset reads Pending" variable)

          testCase "a warehouse leg is armed by its variable and builds its tests without connecting"
          <| fun _ ->
              let value = "Server=nowhere.invalid;Database=none"

              for t in
                  [ leg (fun _ -> value) synapseVariable "synapse" (tsqlArmed "synapse")
                    leg (fun _ -> value) redshiftVariable "redshift" redshiftArmed
                    leg (fun _ -> value) fabricVariable "fabric" (tsqlArmed "fabric") ] do
                  Expect.isFalse (isPending t) "armed"

                  match t with
                  | TestLabel("ARMED", TestList(cases, _), _) -> Expect.hasLength cases 4 "four armed tests"
                  | other -> failtestf "not the armed list: %A" other

          testCase "the warehouse variables are their own, apart from each other and from the engine legs'"
          <| fun _ ->
              let all =
                  [ synapseVariable
                    redshiftVariable
                    fabricVariable
                    SqlServerTests.serverVariable
                    PostgreSqlTests.serverVariable ]

              Expect.equal (List.distinct all) all "five distinct variables"

          testCase "the engine that answered is named from its edition, and only 6 and 11 are named as warehouses"
          <| fun _ ->
              Expect.equal (TSqlEngine.ofEdition 6) TSqlEngine.DedicatedSqlPool "dedicated"
              Expect.equal (TSqlEngine.ofEdition 11) TSqlEngine.ServerlessOrFabric "serverless or Fabric"

              for n in [ 1; 2; 3; 4; 5; 8; 9; 12 ] do
                  Expect.equal (TSqlEngine.ofEdition n) (TSqlEngine.Other n) (sprintf "edition %d" n)

              Expect.stringContains (TSqlEngine.describe (TSqlEngine.Other 5)) "EngineEdition 5" "named by number"

          testCase "the T-SQL legs seed the kit's tables and the write ledger's, each once"
          <| fun _ ->
              Expect.isNonEmpty seededTables "tables"
              Expect.equal (List.distinct seededTables) seededTables "each once"

              for name in Map.keys Fixtures.physical do
                  Expect.contains seededTables name "a kit table"

              for name in Map.keys AppendFixtures.physical do
                  Expect.contains seededTables name "a ledger table"

          testCase "the Redshift connection is unpooled and keeps the caller's settings"
          <| fun _ ->
              let built =
                  NpgsqlConnectionStringBuilder(
                      redshiftConnectionString "Host=example.invalid;Port=5439;Database=dev;Username=u"
                  )

              Expect.isFalse built.Pooling "unpooled"
              Expect.equal built.Port 5439 "port kept"
              Expect.equal built.Database "dev" "database kept"

          // THE ARMED LEGS. Synapse first, Redshift second (operator ruling 2026-11-16), Fabric third.
          testList "synapse" [ environmentLeg synapseVariable "synapse" (tsqlArmed "synapse") ]
          testList "redshift" [ environmentLeg redshiftVariable "redshift" redshiftArmed ]
          testList "fabric" [ environmentLeg fabricVariable "fabric" (tsqlArmed "fabric") ] ]
