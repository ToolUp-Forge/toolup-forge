// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.DataSources.Tests.Tests.SnowflakeBindingTests

open System
open System.Collections.Concurrent
open System.Data
open System.Data.Common
open System.IO
open System.IO.Compression
open System.Text
open System.Text.Json.Nodes
open System.Threading.Tasks
open Expecto
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.Logging
open Snowflake.Data.Client
open Snowflake.Data.Core
open ToolUp.Platform
open ToolUp.Platform.Infra
open ToolUp.Platform.Tests.Contracts
open ToolUp.DataSources.Snowflake
open ToolUp.DataSources.Tests.Support.TestFakes
open ToolUp.Platform.Testing

// ─── ToolUp.DataSources.Snowflake — bound statements ──────────────
//
// The marker reading and the command are pure, so they are tested without an
// account. The request itself is read off the wire: the driver takes a host,
// so a loopback server stands in for Snowflake and records what the driver
// sends for the connector's command. The binding laws of the data source
// contract pack then run against a real account as an armed leg: Pending
// without its variables, never Failed.

let private statementOf (text: string) (parameters: (string * BoundValue) list) =
    parameters
    |> List.fold (fun s (n, v) -> BoundStatement.bind n v s) (BoundStatement.ofText text)

let private built (statement: BoundStatement) =
    match SnowflakeBinding.command statement with
    | Ok command -> command
    | Error refusal -> failtestf "expected %s to build; got %s" statement.Text (BoundStatementError.describe refusal)

let private refusedWith (expected: BindingRefusal) (statement: BoundStatement) =
    match SnowflakeBinding.command statement with
    | Error(BoundStatementError.Refused refusal) -> Expect.equal refusal expected $"{statement.Text} is refused"
    | Error other -> failtestf "expected %A; got %s" expected (BoundStatementError.describe other)
    | Ok command ->
        command.Dispose()
        failtestf "expected %A; the command was built" expected

let private refusedText (needle: string) (statement: BoundStatement) =
    match SnowflakeBinding.command statement with
    | Error(BoundStatementError.Failed(SchemaMismatch message)) ->
        Expect.stringContains message needle $"{statement.Text}: the refusal says why"
    | Error other -> failtestf "expected a refusal naming '%s'; got %s" needle (BoundStatementError.describe other)
    | Ok command ->
        command.Dispose()
        failtestf "expected a refusal naming '%s'; the command was built" needle

let private parameters (command: SnowflakeDbCommand) =
    command.Parameters |> Seq.cast<SnowflakeDbParameter> |> List.ofSeq

// ─── The marker reading ───────────────────────────────────────────

let private markerTests =
    testList "the Snowflake marker reading" [
        test "each marker becomes one '?' and everything else is kept exactly" {
            for text, sql, names in
                [
                    "SELECT a FROM t WHERE x = @p AND y > @q OR x = @p",
                    "SELECT a FROM t WHERE x = ? AND y > ? OR x = ?",
                    [ "p"; "q"; "p" ]
                    "SELECT '@a', \"@b\", 'it''s @c' -- @d\n, @real /* @e */ FROM t",
                    "SELECT '@a', \"@b\", 'it''s @c' -- @d\n, ? /* @e */ FROM t",
                    [ "real" ]
                    // A backslash escapes in Snowflake's literals, so the quote after it closes nothing.
                    @"SELECT 'a\' @a', @p", @"SELECT 'a\' @a', ?", [ "p" ]
                    @"SELECT 'a\\', @p", @"SELECT 'a\\', ?", [ "p" ]
                    "SELECT $$it's @a$$, @p", "SELECT $$it's @a$$, ?", [ "p" ]
                    "SELECT a$$b, @p, c$$d", "SELECT a$$b, ?, c$$d", [ "p" ]
                    "SELECT 1 // @a\n, @p", "SELECT 1 // @a\n, ?", [ "p" ]
                    "SELECT v:field::string, $1, @p", "SELECT v:field::string, $1, ?", [ "p" ]
                    "SELECT $1 FROM '@stage/f' WHERE $1 = @p", "SELECT $1 FROM '@stage/f' WHERE $1 = ?", [ "p" ]
                    "SELECT @p; -- done\n", "SELECT ?; -- done\n", [ "p" ]
                    "", "", []
                ] do
                Expect.equal (SnowflakeBinding.positional text) (Ok(sql, names)) text
        }

        test "a text the reading cannot place a value in safely is refused, naming why" {
            for text, needle in
                [
                    "SELECT @p; DROP TABLE t", "more than one statement"
                    "SELECT 'open, @p", "ends inside a string literal"
                    @"SELECT 'open\', @p", "ends inside a string literal"
                    "SELECT $$open, @p", "ends inside a string literal"
                    "SELECT \"open, @p", "ends inside a quoted identifier"
                    "SELECT 1 /* open @p", "ends inside a comment"
                    "SELECT /* a /* b */ @x */ @p", "a comment inside a comment"
                    "SELECT ?, @p", "'?' marker of its own"
                    "SELECT :1, @p", "numbered marker"
                ] do
                match SnowflakeBinding.positional text with
                | Error reason -> Expect.stringContains reason needle text
                | Ok read -> failtestf "expected %s refused; read %A" text read
        }
    ]

// ─── The command the connector builds ─────────────────────────────

// Built from char values, so the source file holds no control byte.
let private nul = string (char 0)

let private hostile = [
    "it's"
    "x'); --"
    "a -- b"
    "a /* b */ c"
    "a; b"
    $"a{nul}b"
    "@q"
    "?"
    @"\'"
]

let private wideDecimal = "1234567890123456789012345678.9012345678"

let private stamp =
    DateTimeOffset(2026, 11, 11, 9, 30, 15, 123, TimeSpan.FromHours 1.0)

let private commandTests =
    testList "the command" [
        test "no value is rendered into the text" {
            for value in hostile do
                use command =
                    built (statementOf "SELECT x FROM t WHERE name = @p" [ "p", BoundValue.Text value ])

                Expect.equal command.CommandText "SELECT x FROM t WHERE name = ?" $"{value}: the text holds a marker"
                Expect.equal (List.exactlyOne (parameters command)).Value (box value) $"{value} is the parameter's"
        }

        test "a repeated marker carries its value at each position" {
            use command =
                built (statementOf "SELECT @b, @a, @b" [ "a", BoundValue.Int 1L; "b", BoundValue.Int 2L ])

            Expect.equal
                (parameters command |> List.map (fun p -> p.ParameterName, p.Value))
                [ "1", box 2L; "2", box 1L; "3", box 2L ]
                "by position, in marker order"
        }

        test "the statement's timeout is the command's" {
            use command =
                built {
                    statementOf "SELECT 1" [] with
                        Timeout = Some(TimeSpan.FromSeconds 4.2)
                }

            Expect.equal command.CommandTimeout 5 "rounded up to whole seconds"
        }

        test "what the binding laws refuse is refused before any request exists" {
            refusedWith (BindingRefusal.MissingParameter "b") (statementOf "SELECT @a, @b" [ "a", BoundValue.Int 1L ])

            refusedWith
                (BindingRefusal.UnusedParameter "b")
                (statementOf "SELECT @a" [ "a", BoundValue.Int 1L; "b", BoundValue.Int 2L ])

            refusedWith
                (BindingRefusal.DuplicateName "a")
                (statementOf "SELECT @a" [ "a", BoundValue.Int 1L; "a", BoundValue.Int 2L ])

            refusedWith
                (BindingRefusal.NonCanonicalDecimal "d")
                (statementOf "SELECT @d" [ "d", BoundValue.Decimal "1.50" ])

            // A named stage outside quotes reads as a marker, so it is refused rather than guessed at.
            refusedWith (BindingRefusal.MissingParameter "stage") (statementOf "SELECT $1 FROM @stage" [])
        }

        test "a decimal is bound up to NUMBER's width and refused by name beyond it" {
            for digits in
                [
                    wideDecimal
                    String('9', 38)
                    "-" + String('9', 38)
                    "0." + String('1', 37)
                    "0"
                ] do
                use command = built (statementOf "SELECT @d" [ "d", BoundValue.Decimal digits ])

                Expect.equal
                    (List.exactlyOne (parameters command)).Value
                    (box digits)
                    $"{digits} is bound as its digits"

            for digits in [ String('9', 39); "0." + String('1', 38); "1." + String('1', 38) ] do
                refusedText
                    "parameter 'd' is a decimal no NUMBER holds"
                    (statementOf "SELECT @d" [ "d", BoundValue.Decimal digits ])
        }
    ]

// ─── The request the driver sends ─────────────────────────────────

/// Snowflake's side of the driver's HTTP protocol on loopback: it admits any
/// login, records every query request, and answers each with one row of
/// `column` holding `cell`.
type private FakeSnowflake(column: string, cell: string) =
    let queries = ConcurrentQueue<JsonNode>()

    let bodyOf (request: HttpRequest) : Task<string> = task {
        let body: Stream =
            if string request.Headers.ContentEncoding = "gzip" then
                new GZipStream(request.Body, CompressionMode.Decompress)
            else
                request.Body

        use reader = new StreamReader(body, Encoding.UTF8)
        return! reader.ReadToEndAsync()
    }

    let app =
        let builder = WebApplication.CreateSlimBuilder()
        builder.Logging.ClearProviders() |> ignore
        let app = builder.Build()
        app.Urls.Clear()
        app.Urls.Add "http://127.0.0.1:0"

        app.Run(
            RequestDelegate(fun ctx ->
                task {
                    let! body = bodyOf ctx.Request

                    let data =
                        match ctx.Request.Path.Value with
                        | "/session/v1/login-request" ->
                            """{"token":"t","masterToken":"m","validityInSeconds":3600,"masterValidityInSeconds":14400,"sessionId":1,"parameters":[],"sessionInfo":{}}"""
                        | "/queries/v1/query-request" ->
                            queries.Enqueue(JsonNode.Parse body)

                            $"""{{"parameters":[],"rowtype":[{column}],"rowset":[["{cell}"]],"total":1,"returned":1,"queryId":"q","statementTypeId":4096,"queryResultFormat":"json"}}"""
                        | _ -> "null"

                    ctx.Response.ContentType <- "application/json"
                    do! ctx.Response.WriteAsync $"""{{"data":{data},"success":true,"code":null,"message":null}}"""
                }
                :> Task)
        )

        app.StartAsync().GetAwaiter().GetResult()
        app

    /// A connection of the driver's own to this server.
    member _.Open() : DbConnection =
        let endpoint = Uri(Seq.exactlyOne app.Urls)
        let connection = new SnowflakeDbConnection()

        connection.ConnectionString <-
            $"account=a;user=u;password=p;db=D;schema=PUBLIC;scheme=http;host={endpoint.Host};port={endpoint.Port};poolingEnabled=false;"

        connection.Open()
        connection

    /// The last query request the driver sent.
    member _.LastQuery = queries |> Seq.last

    interface IDisposable with
        member _.Dispose() =
            (app :> IAsyncDisposable).DisposeAsync().AsTask().GetAwaiter().GetResult()

let private textColumn =
    """{"name":"P","type":"text","length":16,"precision":null,"scale":null,"nullable":true}"""

/// What the driver sends for `statement`: its text, and each binding's
/// position, type and value.
let private sent (server: FakeSnowflake) (connection: DbConnection) (statement: BoundStatement) =
    use command = built statement :> DbCommand
    command.Connection <- connection
    use reader = command.ExecuteReader()
    reader.Read() |> ignore

    let request = server.LastQuery

    let bindings =
        match request["bindings"] with
        | null -> []
        | bound -> [
            for entry in bound.AsObject() ->
                let value = entry.Value["value"]

                entry.Key,
                entry.Value["type"].GetValue<string>(),
                (if isNull value then
                     None
                 else
                     Some(value.GetValue<string>()))
          ]

    request["sqlText"].GetValue<string>(), bindings

let private requestTests =
    testList "the request on the wire" [
        test "a hostile value travels in the bindings and never in the text" {
            use server = new FakeSnowflake(textColumn, "x")
            use connection = server.Open()

            for value in hostile do
                Expect.equal
                    (sent server connection (statementOf "SELECT @p" [ "p", BoundValue.Text value ]))
                    ("SELECT ?", [ "1", "TEXT", Some value ])
                    $"{value} is data"
        }

        test "each kind travels as its own Snowflake type, a decimal digit for digit" {
            use server = new FakeSnowflake(textColumn, "x")
            use connection = server.Open()

            let cases = [
                BoundValue.Float 0.1, "REAL", "0.1"
                BoundValue.Int Int64.MinValue, "FIXED", "-9223372036854775808"
                BoundValue.Bool true, "BOOLEAN", "True"
                BoundValue.Text "plain", "TEXT", "plain"
                BoundValue.Categorical "level-a", "TEXT", "level-a"
                // Nanoseconds since the epoch, then the offset in minutes past -24:00.
                BoundValue.Timestamp stamp, "TIMESTAMP_TZ", "1794385815123000000 1500"
                BoundValue.Timestamp DateTimeOffset.MinValue, "TIMESTAMP_TZ", "-62135596800000000000 1440"
                BoundValue.Decimal wideDecimal, "FIXED", wideDecimal
            ]

            for value, sfType, wire in cases do
                Expect.equal
                    (sent server connection (statementOf "SELECT @p" [ "p", value ]))
                    ("SELECT ?", [ "1", sfType, Some wire ])
                    $"{value}"

                let absent = BoundValue.Null(BoundValue.kind value)

                Expect.equal
                    (sent server connection (statementOf "SELECT @p" [ "p", absent ]))
                    ("SELECT ?", [ "1", sfType, None ])
                    $"{absent} is a typed null"
        }

        test "a parameter named as a driver setting is only a parameter" {
            use server = new FakeSnowflake(textColumn, "x")
            use connection = server.Open()

            Expect.equal
                (sent
                    server
                    connection
                    (statementOf "SELECT @MULTI_STATEMENT_COUNT" [ "MULTI_STATEMENT_COUNT", BoundValue.Int 0L ]))
                ("SELECT ?", [ "1", "FIXED", Some "0" ])
                "the driver lifts a parameter of that name out of the bindings; a position never matches it"

            Expect.isNull server.LastQuery["parameters"] "no statement setting was sent"
        }

        test "the driver rounds a NUMBER result past 28 digits, which the README's TO_VARCHAR advice answers" {
            let number =
                """{"name":"P","type":"fixed","length":null,"precision":38,"scale":10,"nullable":true}"""

            use server = new FakeSnowflake(number, wideDecimal)
            use connection = server.Open()
            use command = connection.CreateCommand()
            command.CommandText <- "SELECT 1"
            use reader = command.ExecuteReader()
            reader.Read() |> ignore

            Expect.equal
                (reader.GetValue 0)
                (box 1234567890123456789012345678.9m)
                "rounded with no error; when this fails the driver reads NUMBER exactly and the advice can go"
        }
    ]

// ─── The connector ────────────────────────────────────────────────

let private connectorTests =
    let scope = [ "account", "a"; "user", "u"; "database", "d" ]

    let run scope statement =
        let ctx = config "sf-bind" "Snowflake" scope |> context "test-scope" None
        BoundQuery.run (SnowflakeDataSource.create (TestSecretStore())) ctx statement

    testList "the connector" [
        test "declares Binds, over every kind" {
            match ConnectorCapabilities.binds (SnowflakeDataSource.createWithKeyFile ()) with
            | Ok binds -> Expect.equal binds.BindableKinds (Set.ofList BoundValue.kinds) "every kind"
            | Error refusal -> failtestf "expected Binds; %s" (CapabilityNotDeclared.describe refusal)
        }

        testCaseAsync "refuses a statement before it asks for a credential"
        <| async {
            let! result = run scope (statementOf "SELECT @a, @b" [ "a", BoundValue.Int 1L ])

            Expect.equal
                result
                (Error(BoundStatementError.Refused(BindingRefusal.MissingParameter "b")))
                "refused by name, with no credential asked for and no connection tried"
        }

        testCaseAsync "a statement it admits goes on to the connection, which asks for its credential"
        <| async {
            let! result = run scope (statementOf "SELECT @a" [ "a", BoundValue.Int 1L ])

            Expect.equal
                result
                (Error(BoundStatementError.Failed(CredentialMissing "snowflake-credential")))
                "the credential the connection needs"
        }

        testCaseAsync "a scope it cannot read fails the statement, naming the key"
        <| async {
            match! run [ "user", "u"; "database", "d" ] (statementOf "SELECT @a" [ "a", BoundValue.Int 1L ]) with
            | Error(BoundStatementError.Failed(SchemaMismatch message)) ->
                Expect.stringContains message "account" "names the missing key"
            | other -> failtestf "expected SchemaMismatch; got %A" other
        }
    ]

// ─── The armed leg ────────────────────────────────────────────────

/// Every parameter selected as text by Snowflake itself. The laws judge what
/// was bound, and the driver's own reading of a NUMBER result rounds past 28
/// digits.
let private harness: IDataSourceContract.BindingHarness = {
    SqlBindingTests.harness ToolUp.DataSources.Sql.SqlServer with
        Select =
            fun names ->
                let columns =
                    names |> List.map (fun name -> $"TO_VARCHAR(%s{BoundStatement.marker name})")

                $"""SELECT %s{String.Join(", ", columns)}"""
}

/// The connector with every call pointed at the leg's account: the contract
/// pack's call context carries no scope and no credential of its own.
let private scopedTo (scope: (string * string) list) (credential: string option) (inner: IDataSource) : IDataSource =
    let rebind (ctx: DataSourceCallContext) = {
        ctx with
            Config = {
                ctx.Config with
                    Kind = inner.Kind
                    ConnectionScope = Map.ofList scope
            }
            Credential = credential
    }

    let innerBinds = inner.Capabilities.Binds.Value

    let binds =
        { new IBindsStatements with
            member _.BindableKinds = innerBinds.BindableKinds

            member _.QueryBound(ctx, statement) =
                innerBinds.QueryBound(rebind ctx, statement)
        }

    { new IDataSource with
        member _.Kind = inner.Kind

        member _.Capabilities = {
            inner.Capabilities with
                Binds = Some binds
        }

        member _.Connect ctx = inner.Connect(rebind ctx)
        member _.ListTables ctx = inner.ListTables(rebind ctx)
        member _.GetSchema(ctx, table) = inner.GetSchema(rebind ctx, table)
        member _.Query(ctx, sql) = inner.Query(rebind ctx, sql)
    }

/// Seed a table through the connector itself: the DDL as statement text, each
/// row's cells bound as parameters. Names are quoted, so they keep the case the
/// laws write them in.
let private seeder (source: IDataSource) (schema: string) : IDataSourceContract.Seeder =
    fun sourceId table bytes ->
        let ctx = config sourceId "Snowflake" [] |> context "test-scope" None
        let name = $"\"%s{schema}\".\"%s{table}\""

        let run (result: Async<Result<byte[], 'e>>) =
            match Async.RunSynchronously result with
            | Ok _ -> ()
            | Error err -> failtestf "seeding %s: %A" table err

        let lines =
            (Encoding.UTF8.GetString bytes).Split("\r\n", StringSplitOptions.RemoveEmptyEntries)
            |> List.ofArray

        let columns =
            (List.head lines).Split ',' |> Array.map (fun c -> $"\"%s{c}\" VARCHAR")

        run (source.Query(ctx, $"""CREATE OR REPLACE TABLE %s{name} (%s{String.Join(", ", columns)})"""))

        for row in List.tail lines do
            let cells =
                row.Split ',' |> Array.mapi (fun i cell -> $"c%d{i}", BoundValue.Text cell)

            let markers = cells |> Array.map (fst >> BoundStatement.marker)

            run (
                BoundQuery.run
                    source
                    ctx
                    (statementOf
                        $"""INSERT INTO %s{name} VALUES (%s{String.Join(", ", markers)})"""
                        (List.ofArray cells))
            )

let private armedLeg =
    let required = [
        "TOOLUP_SNOWFLAKE_BIND_ACCOUNT"
        "TOOLUP_SNOWFLAKE_BIND_USER"
        "TOOLUP_SNOWFLAKE_BIND_DATABASE"
    ]

    testList "a Snowflake account (armed leg)" [
        match required |> List.filter (env >> Option.isNone) with
        | [] ->
            let schema = envOr "TOOLUP_SNOWFLAKE_BIND_SCHEMA" "PUBLIC"

            let scope = [
                yield "account", envOr "TOOLUP_SNOWFLAKE_BIND_ACCOUNT" ""
                yield "user", envOr "TOOLUP_SNOWFLAKE_BIND_USER" ""
                yield "database", envOr "TOOLUP_SNOWFLAKE_BIND_DATABASE" ""
                yield "schema", schema
                yield "authenticator", envOr "TOOLUP_SNOWFLAKE_BIND_AUTHENTICATOR" "password"
                yield "case_sensitive_identifiers", "true"
                for key in [ "warehouse"; "role"; "private_key_file" ] do
                    match env $"TOOLUP_SNOWFLAKE_BIND_{key.ToUpperInvariant()}" with
                    | Some value -> yield key, value
                    | None -> ()
            ]

            let source () =
                scopedTo scope (env "TOOLUP_SNOWFLAKE_BIND_CREDENTIAL") (SnowflakeDataSource.createWithKeyFile ())

            IDataSourceContract.capabilityLaws "SnowflakeDataSource (armed)" source

            IDataSourceContract.bindingLaws "SnowflakeDataSource (armed)" harness (fun () ->
                let bound = source ()
                bound, seeder bound schema)
        | missing ->
            let named = String.Join(", ", missing)
            ptestCase $"set %s{named} to a scratch Snowflake database" ignore
    ]

[<Tests>]
let tests =
    testList "ToolUp.DataSources.Snowflake — bound statements" [
        markerTests
        commandTests
        requestTests
        connectorTests
        armedLeg
    ]