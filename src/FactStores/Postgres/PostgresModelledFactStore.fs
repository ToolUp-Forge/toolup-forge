// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

namespace ToolUp.FactStores.Postgres

open System
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.DependencyInjection.Extensions
open Npgsql
open NpgsqlTypes
open Fuaran.Facts
open ToolUp.Facts
open ToolUp.Platform
open ToolUp.Platform.Compose

// ─── PostgreSQL-backed IModelledFactStore ────────────────────────────
//
// Published model outputs as rows of a table of their OWN — by default
// `toolup_modelled_facts` — never the observed fact store's table. No
// statement of `PostgresFactStore` names this table and no statement here
// names that one, so a query over observed facts cannot return a modelled
// row, by construction rather than by a filter. The boot preflight and the
// store's first use check that the table it is pointed at carries a
// `modelled_fact_id` column, so a store configured with the observed table's
// name is refused rather than writing into it.
//
// **Content address is the primary key**, `(scope, modelled_fact_id)`: a
// replayed record is a no-op by constraint. A publish is ONE transaction:
// it reads what is stored under its ids, refuses the whole list if any
// stored record differs, inserts the rest, and commits — so a refused
// publish writes nothing, and a racing writer that stored a different
// record first refuses this publish the same way.
//
// The columns a query filters on are stored beside the record: subject,
// metric, period, the model's id, vintage, dataset vintage and run mode, and
// `AsOf`. A read pushes down the scope and every column clause, then holds
// every row to `ModelledFactQuery.admits` (which also decides a subject
// branch) and answers in `ModelledFactQuery.ordered` order — the decisions
// `BlobModelledFactStore` makes, so the two stores answer alike.
//
// **GP 1** — Npgsql lives here only. **GP 4** — `scope` leads the key and
// is a predicate of every statement. **GP 12** — identity by value, async
// at every boundary, failure as `Result`, stateless between calls (the data
// source is a connection pool), ordering promised only within a scope.
// Distributed-ready: any number of replicas may share one database.

/// Raised at construction for options or a connection string no store can be
/// built from. A store that is built reports every failure as data.
exception PostgresModelledFactStoreException of message: string

/// Configuration of the modelled fact store.
type PostgresModelledFactStoreOptions = {
    /// Unqualified table name, validated as a plain SQL identifier (the
    /// observed store's rule, `PostgresFactStoreOptions.isSafeIdentifier`).
    /// Never the observed store's table: a table that is not a modelled-fact
    /// table is refused at start and at first use, untouched.
    Table: string
    /// Schema reconciliation performed at the store's first use.
    SchemaMode: PostgresFactSchemaMode
    /// Per-command timeout in seconds. `0` inherits the data source's.
    CommandTimeoutSeconds: int
}

/// Defaults and validation for `PostgresModelledFactStoreOptions`.
[<RequireQualifiedAccess>]
module PostgresModelledFactStoreOptions =

    /// `toolup_modelled_facts`, auto-migrated, the data source's timeout.
    let defaults: PostgresModelledFactStoreOptions = {
        Table = "toolup_modelled_facts"
        SchemaMode = AutoMigrate
        CommandTimeoutSeconds = 0
    }

    /// The problems with `options`, or the empty list.
    let validate (options: PostgresModelledFactStoreOptions) : string list = [
        if not (PostgresFactStoreOptions.isSafeIdentifier options.Table) then
            sprintf
                "Table '%s' is not a plain SQL identifier of at most %d characters (letters, digits, underscores; not starting with a digit)."
                options.Table
                PostgresFactStoreOptions.MaxTableNameLength

        if options.CommandTimeoutSeconds < 0 then
            sprintf "CommandTimeoutSeconds is %d; it must be 0 (inherit) or positive." options.CommandTimeoutSeconds
    ]

/// The statements of the modelled fact store, over its table.
[<RequireQualifiedAccess>]
module ModelledFactSql =

    /// The idempotent schema: the table, keyed by content address within a
    /// scope, and the two indexes a filtered read rides.
    let migration (table: string) : string list = [
        $"""CREATE TABLE IF NOT EXISTS {table} (
    scope text NOT NULL,
    modelled_fact_id text NOT NULL,
    hierarchy text NOT NULL,
    path text[] NOT NULL,
    metric text NOT NULL,
    period_from_ticks bigint NOT NULL,
    period_to_ticks bigint NOT NULL,
    model_id text NOT NULL,
    model_version text NOT NULL,
    dataset_vintage_hash text NOT NULL,
    run_mode text NOT NULL,
    as_of_ticks bigint NOT NULL,
    payload text NOT NULL,
    PRIMARY KEY (scope, modelled_fact_id)
)"""
        $"CREATE INDEX IF NOT EXISTS {table}_model_idx ON {table} (scope, model_id, model_version, metric)"
        $"CREATE INDEX IF NOT EXISTS {table}_subject_idx ON {table} (scope, metric, hierarchy, period_from_ticks)"
    ]

    /// Whether the named table in the current schema carries the column only
    /// a modelled-fact table has. Unquoted identifiers are folded to lower case.
    let shapeProbe =
        "SELECT count(*) FROM information_schema.columns WHERE table_schema = current_schema() AND table_name = lower(@table) AND column_name = 'modelled_fact_id'"

    /// The stored records under a set of ids, each with the id it is held
    /// under: one primary-key probe per id whatever the table's statistics
    /// (`Sql.probeEach`), never a walk of the scope through an index that
    /// leads with it.
    let getByIds (table: string) =
        Sql.probeEach table [ "payload"; "modelled_fact_id" ] "ids" "modelled_fact_id" ""

    /// One record, inserted unless its content address is already stored.
    let insert (table: string) =
        $"INSERT INTO {table} (scope, modelled_fact_id, hierarchy, path, metric, period_from_ticks, period_to_ticks, model_id, model_version, dataset_vintage_hash, run_mode, as_of_ticks, payload) VALUES (@scope, @id, @hierarchy, @path, @metric, @period_from, @period_to, @model_id, @model_version, @dataset_vintage_hash, @run_mode, @as_of, @payload) ON CONFLICT (scope, modelled_fact_id) DO NOTHING"

    /// The column clauses `query` pushes down, each over a parameter of its
    /// own. A subject branch is pushed down as its hierarchy; the rest of a
    /// branch, and every clause again, is decided by `ModelledFactQuery.admits`.
    let internal clauses (query: ModelledFactQuery) : string list = [
        match query.Subject, query.SubjectBranch with
        | Some _, _ -> "hierarchy = @hierarchy AND path = @path"
        | None, Some _ -> "hierarchy = @hierarchy"
        | None, None -> ()

        if query.Metric.IsSome then
            "metric = @metric"

        if query.PeriodOverlaps.IsSome then
            "period_from_ticks < @period_to AND @period_from < period_to_ticks"

        if query.ModelId.IsSome then
            "model_id = @model_id"

        if query.ModelVersion.IsSome then
            "model_version = @model_version"

        if query.DatasetVintageHash.IsSome then
            "dataset_vintage_hash = @dataset_vintage_hash"

        if query.RunMode.IsSome then
            "run_mode = @run_mode"

        if query.AsOf.IsSome then
            "as_of_ticks <= @as_of"
    ]

    /// The read `query` executes: the scope, then every pushed-down clause.
    ///
    /// A query by model, whose every clause is a column of the model index,
    /// binds the scope once (`Sql.scopeOnce`): bound as `@scope`, a scope
    /// written since the last `ANALYZE` is costed at a row or so, and one
    /// model was read by walking the scope through the subject index. With
    /// any other clause, or none, the average share `scopeOnce` stands for
    /// can pick an index where a sequential scan is cheaper, so those bind
    /// `@scope`.
    let select (table: string) (query: ModelledFactQuery) =
        let byModelOnly =
            query.ModelId.IsSome
            && {
                   query with
                       ModelId = None
                       ModelVersion = None
                       Metric = None
               } = ModelledFactQuery.all

        let scope = if byModelOnly then Sql.scopeOnce else "@scope"

        $"SELECT payload, modelled_fact_id FROM {table} WHERE "
        + String.concat " AND " ($"scope = {scope}" :: clauses query)

    /// Every statement that touches rows, with every clause a read can carry,
    /// for the check that each binds the scope (GP 4) and names this table only.
    let scopeBoundStatements (table: string) : string list = [
        getByIds table
        insert table
        select table ModelledFactQuery.all
        select table (ModelledFactQuery.forVintage "m" "v")
        select table {
            ModelledFactQuery.all with
                Subject = Some { Hierarchy = "h"; Path = [ "p" ] }
                Metric = Some(MetricRef "m")
                PeriodOverlaps =
                    Some {
                        From = Instant.ofTicks 0L
                        To = Instant.ofTicks 1L
                        Label = None
                    }
                ModelId = Some "m"
                ModelVersion = Some "v"
                DatasetVintageHash = Some "d"
                RunMode = Some Promoted
                AsOf = Some DateTime.UnixEpoch
        }
    ]

/// The PostgreSQL-backed `IModelledFactStore` (see the file header).
/// Construct through `PostgresModelledFactStore.create` or `createWithDataSource`.
type PostgresModelledFactStore
    internal
    (
        dataSource: NpgsqlDataSource,
        options: PostgresModelledFactStoreOptions,
        events: IEventStore,
        clock: unit -> DateTime,
        ownsDataSource: bool,
        ask: NpgsqlDataSource -> Async<Result<unit, string>>,
        firstUse: FirstUse<unit>
    ) =

    let table = options.Table

    // Every connection this store issues a statement on: opened once first
    // use has reconciled the schema.
    let connect () : Async<NpgsqlConnection> = async {
        do! firstUse.Get()
        return! PostgresSignIn.openConnection dataSource
    }

    let command (sql: string) (conn: NpgsqlConnection) (tx: NpgsqlTransaction) : NpgsqlCommand =
        let cmd = new NpgsqlCommand(sql, conn, tx)

        if options.CommandTimeoutSeconds > 0 then
            cmd.CommandTimeout <- options.CommandTimeoutSeconds

        cmd

    let add (cmd: NpgsqlCommand) (name: string) (kind: NpgsqlDbType) (value: obj) =
        cmd.Parameters.Add(NpgsqlParameter(name, kind, Value = value)) |> ignore

    let addText cmd name (value: string) =
        add cmd name NpgsqlDbType.Text (box value)

    let addBigint cmd name (value: int64) =
        add cmd name NpgsqlDbType.Bigint (box value)

    let addTextArray cmd name (values: string list) =
        add cmd name (NpgsqlDbType.Array ||| NpgsqlDbType.Text) (box (Array.ofList values))

    let bindQuery (cmd: NpgsqlCommand) (query: ModelledFactQuery) =
        match query.Subject, query.SubjectBranch with
        | Some subject, _ ->
            addText cmd "hierarchy" subject.Hierarchy
            addTextArray cmd "path" subject.Path
        | None, Some branch -> addText cmd "hierarchy" branch.Hierarchy
        | None, None -> ()

        query.Metric |> Option.iter (fun m -> addText cmd "metric" m.Value)

        query.PeriodOverlaps
        |> Option.iter (fun p ->
            addBigint cmd "period_from" p.From.Ticks
            addBigint cmd "period_to" p.To.Ticks)

        query.ModelId |> Option.iter (addText cmd "model_id")
        query.ModelVersion |> Option.iter (addText cmd "model_version")
        query.DatasetVintageHash |> Option.iter (addText cmd "dataset_vintage_hash")
        query.RunMode |> Option.iter (ModelRunMode.code >> addText cmd "run_mode")

        query.AsOf
        |> Option.iter (fun t -> addBigint cmd "as_of" (Instant.ofDateTime t).Ticks)

    // The records a read returned, each verified (kind, rules, id) and held
    // to the id its row is keyed by. A row that does not read, or that holds
    // another record, is the integrity fault naming the row's id — never a
    // shorter answer.
    let readPayloads (cmd: NpgsqlCommand) : Async<ModelledFact list> = async {
        use! reader = cmd.ExecuteReaderAsync() |> Async.AwaitTask
        let facts = ResizeArray<ModelledFact>()

        let rec loop () = async {
            let! more = reader.ReadAsync() |> Async.AwaitTask

            if more then
                let heldAs = reader.GetString 1

                match ModelledFactPublish.read (reader.GetString 0) with
                | Ok fact when String.Equals(fact.ModelledFactId, heldAs, StringComparison.Ordinal) -> facts.Add fact
                | Ok fact ->
                    raise (
                        FactStoreFault(
                            FactStoreError.IntegrityFault(heldAs, FactIntegrity.misplaced heldAs fact.ModelledFactId)
                        )
                    )
                | Error refusal -> raise (FactStoreFault(FactStoreError.IntegrityFault(heldAs, refusal)))

                return! loop ()
        }

        do! loop ()
        return List.ofSeq facts
    }

    let storedUnder (conn: NpgsqlConnection) (tx: NpgsqlTransaction) (scopeId: string) (ids: string list) = async {
        use cmd = command (ModelledFactSql.getByIds table) conn tx
        addText cmd "scope" scopeId
        addTextArray cmd "ids" ids
        return! readPayloads cmd
    }

    let insert (conn: NpgsqlConnection) (tx: NpgsqlTransaction) (scopeId: string) (p: ModelledFactPublish.Prepared) = async {
        let fact = p.Fact
        use cmd = command (ModelledFactSql.insert table) conn tx
        addText cmd "scope" scopeId
        addText cmd "id" fact.ModelledFactId
        addText cmd "hierarchy" fact.Subject.Hierarchy
        addTextArray cmd "path" fact.Subject.Path
        addText cmd "metric" fact.Metric.Value
        addBigint cmd "period_from" fact.Period.From.Ticks
        addBigint cmd "period_to" fact.Period.To.Ticks
        addText cmd "model_id" fact.Model.ModelId
        addText cmd "model_version" fact.Model.ModelVersion
        addText cmd "dataset_vintage_hash" fact.Model.DatasetVintageHash
        addText cmd "run_mode" (ModelRunMode.code fact.Model.RunMode)
        addBigint cmd "as_of" fact.AsOf.Ticks
        addText cmd "payload" p.Encoded
        let! rows = cmd.ExecuteNonQueryAsync() |> Async.AwaitTask
        return rows = 1
    }

    let byIdOf (facts: ModelledFact list) =
        facts |> List.map (fun f -> f.ModelledFactId, f) |> Map.ofList

    // One publish, one transaction. `Error` before the commit rolls back
    // everything this publish wrote.
    let publish (scopeId: string) (total: int) (prepared: ModelledFactPublish.Prepared list) = async {
        use! conn = connect ()
        use! tx = conn.BeginTransactionAsync().AsTask() |> Async.AwaitTask

        let! stored = storedUnder conn tx scopeId (prepared |> List.map _.Fact.ModelledFactId)
        let byId = byIdOf stored

        let found =
            prepared |> List.map (fun p -> p, byId |> Map.tryFind p.Fact.ModelledFactId)

        match ModelledFactPublish.reconcile total found with
        | Error refused -> return Error refused
        | Ok(toWrite, matched) ->
            let! inserted =
                toWrite
                |> List.map (fun p -> async {
                    let! wrote = insert conn tx scopeId p
                    return p, wrote
                })
                |> Async.Sequential

            // A row a concurrent writer committed between the read and the
            // insert: held to the same comparison as a row found by the read.
            let raced = inserted |> Array.filter (snd >> not) |> Array.map fst |> List.ofArray

            let! racedStored =
                if List.isEmpty raced then
                    async.Return []
                else
                    storedUnder conn tx scopeId (raced |> List.map _.Fact.ModelledFactId)

            let racedById = byIdOf racedStored

            match
                ModelledFactPublish.reconcile
                    total
                    (raced |> List.map (fun p -> p, racedById |> Map.tryFind p.Fact.ModelledFactId))
            with
            | Error refused -> return Error refused
            | Ok(_, racedMatched) ->
                do! tx.CommitAsync() |> Async.AwaitTask

                let written =
                    inserted |> Array.filter snd |> Array.map (fun (p, _) -> p.Fact) |> List.ofArray

                return Ok(written, matched @ racedMatched)
    }

    /// What the store's readiness check answers.
    member internal _.Readiness() : Async<HealthChecks.HealthResult> =
        StoreStart.readiness (ask dataSource) (fun () -> firstUse.Failure)

    interface IDisposable with
        member _.Dispose() =
            if ownsDataSource then
                dataSource.Dispose()

    interface IModelledFactStore with

        member _.Publish(scope: ResolvedScope, facts: ModelledFact list) = async {
            let scopeId = scope.ScopeId

            match ModelledFactPublish.prepare facts with
            | Error refused -> return Error refused
            | Ok [] -> return Ok []
            | Ok prepared ->
                try
                    match! publish scopeId (List.length facts) prepared with
                    | Error refused -> return Error refused
                    | Ok(written, matched) ->
                        do! ModelledFactPublish.audit events scopeId (clock ()) written (List.length matched)
                        return Ok(ModelledFactPublish.answer prepared matched)
                with
                | FactStoreFault fault -> return Error fault
                | ex -> return Error(FactStoreError.StorageFault("publish", ex.Message))
        }

        member _.Get(scope: ResolvedScope, modelledFactId: string) = async {
            if not (ModelledFactPublish.isId modelledFactId) then
                return Ok None
            else
                try
                    use! conn = connect ()
                    let! stored = storedUnder conn null scope.ScopeId [ modelledFactId ]
                    return Ok(List.tryHead stored)
                with
                | FactStoreFault fault -> return Error fault
                | ex -> return Error(FactStoreError.StorageFault("get", ex.Message))
        }

        member _.Query(scope: ResolvedScope, query: ModelledFactQuery) = async {
            try
                use! conn = connect ()
                use cmd = command (ModelledFactSql.select table query) conn null
                addText cmd "scope" scope.ScopeId
                bindQuery cmd query
                let! rows = readPayloads cmd
                let admits = ModelledFactQuery.admits query
                return Ok(rows |> List.filter admits |> ModelledFactQuery.ordered)
            with
            | FactStoreFault fault -> return Error fault
            | ex -> return Error(FactStoreError.StorageFault("query", ex.Message))
        }

/// Construction for `PostgresModelledFactStore`.
[<RequireQualifiedAccess>]
module PostgresModelledFactStore =

    let private orFail (built: Result<'T, string>) : 'T =
        match built with
        | Ok value -> value
        | Error problem -> raise (PostgresModelledFactStoreException("[PostgresModelledFactStore] " + problem))

    let private validated (options: PostgresModelledFactStoreOptions) : Result<unit, string> =
        match PostgresModelledFactStoreOptions.validate options with
        | [] -> Ok()
        | problems -> Error("Invalid options: " + String.concat " " problems)

    // Whether `table` is a modelled-fact table, which a table that exists must
    // be before any statement runs against it: the observed store's table is
    // refused untouched.
    let private ofItsShape (table: string) (dataSource: NpgsqlDataSource) : Async<Result<unit, string>> = async {
        use cmd = dataSource.CreateCommand ModelledFactSql.shapeProbe
        cmd.Parameters.AddWithValue("table", table) |> ignore
        let! columns = cmd.ExecuteScalarAsync() |> Async.AwaitTask

        if Convert.ToInt64 columns = 1L then
            return Ok()
        else
            return
                Error(
                    sprintf
                        "[PostgresModelledFactStore] Table '%s' is not a modelled-fact table (it has no modelled_fact_id column). Modelled facts are never kept in the observed fact store's table: name a table of their own."
                        table
                )
    }

    // What the store's first use needs of its database, asked without changing
    // anything.
    let private ask (options: PostgresModelledFactStoreOptions) (dataSource: NpgsqlDataSource) = async {
        match! StoreDatabase.ask StoreIdentity.modelled options.SchemaMode options.Table dataSource with
        | Error why -> return Error why
        | Ok() ->
            match! StoreDatabase.tableExists dataSource options.Table with
            | true -> return! ofItsShape options.Table dataSource
            | false -> return Ok()
    }

    /// `ask` over a data source of its own, built as `createWithSignIn` builds
    /// the store's: the boot preflight runs before the host's container
    /// exists.
    let internal preflight
        (connectionString: string)
        (signIn: PostgresSignIn)
        (options: PostgresModelledFactStoreOptions)
        : Async<Result<unit, string>> =
        async {
            match
                validated options
                |> Result.bind (fun () -> PostgresSignIn.dataSource connectionString signIn)
            with
            | Error problem -> return Error("[PostgresModelledFactStore] " + problem)
            | Ok dataSource ->
                use dataSource = dataSource
                return! ask options dataSource
        }

    // Connectivity, schema reconciliation and the shape check, at first use.
    let private reconcile (dataSource: NpgsqlDataSource) (options: PostgresModelledFactStoreOptions) : Async<unit> = async {
        let! usable = ask options dataSource
        StoreDatabase.orRefuse usable

        if options.SchemaMode = AutoMigrate then
            do! StoreDatabase.migrate StoreIdentity.modelled dataSource (ModelledFactSql.migration options.Table)
            let! shaped = ofItsShape options.Table dataSource
            StoreDatabase.orRefuse shaped
    }

    let private build
        (dataSource: NpgsqlDataSource)
        (ownsDataSource: bool)
        (options: PostgresModelledFactStoreOptions)
        (events: IEventStore)
        (clock: unit -> DateTime)
        : PostgresModelledFactStore =
        let firstUse = FirstUse(fun () -> reconcile dataSource options)
        new PostgresModelledFactStore(dataSource, options, events, clock, ownsDataSource, ask options, firstUse)

    /// Build a store over a data source the CALLER owns. Options are validated
    /// here and no connection is opened: the store's first use probes (or
    /// migrates) the database and checks its table, once, and answers a
    /// `StorageFault` where it cannot, which the next use tries again. `clock`
    /// stamps the audit row's time.
    let createWithDataSource
        (dataSource: NpgsqlDataSource)
        (options: PostgresModelledFactStoreOptions)
        (events: IEventStore)
        (clock: unit -> DateTime)
        : PostgresModelledFactStore =
        validated options |> orFail
        build dataSource false options events clock

    /// Build a store from a connection string, signing in as `signIn` says.
    /// The store owns the pooled data source it creates and disposes it with
    /// itself. Under a renewed credential, a connection string carrying a
    /// password is refused before anything is built.
    let createWithSignIn
        (connectionString: string)
        (signIn: PostgresSignIn)
        (options: PostgresModelledFactStoreOptions)
        (events: IEventStore)
        (clock: unit -> DateTime)
        : PostgresModelledFactStore =
        validated options |> orFail
        let dataSource = PostgresSignIn.dataSource connectionString signIn |> orFail
        build dataSource true options events clock

    /// Build a store from a connection string, signing in as it says. The
    /// store owns the pooled data source it creates and disposes it with
    /// itself.
    let create
        (connectionString: string)
        (options: PostgresModelledFactStoreOptions)
        (events: IEventStore)
        (clock: unit -> DateTime)
        : PostgresModelledFactStore =
        createWithSignIn connectionString PostgresSignIn.ConnectionString options events clock

/// Composition for `PostgresModelledFactStore`.
[<RequireQualifiedAccess>]
module PostgresModelledFactStoreCompose =

    let private owner = ComponentId.forCompanionSlot "ToolUp.FactStores.Postgres"

    /// Compose a `PostgresModelledFactStore` over `connectionString` as the
    /// app's `IModelledFactStore`, built when first resolved from the composed
    /// `IEventStore` with `DateTime.UtcNow` as the audit clock. It replaces the
    /// blob store `FactsCompose.withModelledFactStore` registers, whichever is
    /// composed first.
    ///
    /// Neither composing nor resolving it opens a connection: its first use
    /// probes (or migrates) and checks the table. A boot preflight asks the
    /// database first and refuses the start, naming the store, when it cannot
    /// be reached, when it holds no table under `VerifyOnly`, or when the table
    /// is not a modelled-fact table; a readiness check asks the same while the
    /// host runs.
    ///
    /// It is the modelled half of a Postgres-backed fact tier and pairs with
    /// `PostgresFactStoreCompose.withPostgresFactStore`, which backs only the
    /// observed store; the two take separate tables and may share a database.
    ///
    /// ```fsharp
    /// ServerApp.empty
    /// |> ServerApp.withStorage blob
    /// |> FactsCompose.withOptions FactsComposeOptions.defaults
    /// |> PostgresFactStoreCompose.withPostgresFactStore connectionString PostgresFactStoreOptions.defaults
    /// |> PostgresModelledFactStoreCompose.withPostgresModelledFactStore connectionString PostgresModelledFactStoreOptions.defaults
    /// |> ServerApp.run
    /// ```
    ///
    /// The store signs in as `signIn` says: `PostgresSignIn.fromSetting`
    /// reads the deployment's selection, the observed store's too. So does
    /// `PostgresFactSchemaMode.fromSetting`: where the deployment sets
    /// `TOOLUP_FACT_STORE_SCHEMA`, the store runs in the mode it selects, read
    /// by the preflight and as the store is built, and otherwise in the one
    /// `options` names.
    let withPostgresModelledFactStoreSignIn
        (connectionString: string)
        (signIn: PostgresSignIn)
        (options: PostgresModelledFactStoreOptions)
        (app: ServerApp)
        : ServerApp =
        let deployed () =
            PostgresFactSchemaMode.fromSetting options.SchemaMode
            |> Result.map (fun mode -> { options with SchemaMode = mode })
            |> Result.mapError (fun problem -> "[PostgresModelledFactStore] " + problem)

        let ask () = async {
            match deployed () with
            | Error problem -> return Error problem
            | Ok options -> return! PostgresModelledFactStore.preflight connectionString signIn options
        }

        let ready (composed: IModelledFactStore) =
            match composed with
            | :? PostgresModelledFactStore as store -> store.Readiness()
            | _ -> async.Return HealthChecks.Healthy

        let register (services: IServiceCollection) =
            services.RemoveAll<IModelledFactStore>() |> ignore

            services.AddSingleton<IModelledFactStore>(
                Func<IServiceProvider, IModelledFactStore>(fun sp ->
                    let options =
                        match deployed () with
                        | Ok options -> options
                        | Error problem -> raise (PostgresModelledFactStoreException problem)

                    PostgresModelledFactStore.createWithSignIn
                        connectionString
                        signIn
                        options
                        (sp.GetRequiredService<IEventStore>())
                        (fun () -> DateTime.UtcNow)
                    :> IModelledFactStore)
            )
            |> StoreStart.register<IModelledFactStore, IModelledFactStore>
                StoreIdentity.modelled
                options.Table
                ask
                ready

        app |> ServerApp.addContribution (Contribution.service owner register)

    /// `withPostgresModelledFactStoreSignIn` signing in as the connection
    /// string says.
    let withPostgresModelledFactStore
        (connectionString: string)
        (options: PostgresModelledFactStoreOptions)
        (app: ServerApp)
        : ServerApp =
        withPostgresModelledFactStoreSignIn connectionString PostgresSignIn.ConnectionString options app