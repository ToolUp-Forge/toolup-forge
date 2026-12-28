// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

namespace ToolUp.FactStores.Postgres

open System
open System.Collections.Generic
open System.Globalization
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Microsoft.Extensions.DependencyInjection
open Npgsql
open NpgsqlTypes
open ToolUp.Remoting.Json.SystemTextJson
open ToolUp.Platform
open Fuaran.Facts
open ToolUp.Facts
open ToolUp.Platform.ProviderExceptions
open ToolUp.Platform.Config
open ToolUp.Platform.Infra
open ToolUp.Platform.Jobs
open ToolUp.Platform.Compose

// ─── PostgreSQL-backed IFactStore ────────────────────────────────────
//
// The indexed `IFactStore` the contract has anticipated.
// Facts are rows; every read is a keyed query, so the cost of a question
// scales with its answer and not with the scope's history:
//
//   point read       (scope, hierarchy, path, metric, period_from)  index
//   lineage head     (scope, lineage_hash) WHERE is_head             unique index
//   population read  (scope, metric, hierarchy, period_to) WHERE is_head
//                    INCLUDE the read's columns                   covering index
//   supersession     (scope, supersedes)                             index
//   transaction time (scope, as_of_ticks)                            index
//
// **Content address is the primary key.** `(scope, fact_id)` — so a
// replayed assert is a no-op by constraint rather than by a read, and two
// replicas racing to write the same fact cannot both succeed.
//
// **Supersession is one transaction.** Asserting a fact that supersedes a
// head clears the head's `is_head` flag and inserts the successor in the
// same transaction. The partial unique index on `(scope, lineage_hash)
// WHERE is_head` makes "one current head per lineage" a database
// invariant, and the clear is conditional on the flag still being set, so
// two replicas deriving against the same head cannot both win: the loser
// sees a unique violation or a zero-row clear, rolls back, and re-derives
// against the new head. Supersession chains therefore stay linear under
// concurrent writers (law L3).
//
// **AsOf reads use the same table (law L4).** A fact is visible at `t`
// when its transaction time is at most `t` and no successor with a
// transaction time at most `t` names it. The current-head flag answers the
// common case (a head written by `t`); a second, narrow branch finds the
// predecessors of successors written AFTER `t`, driven from the
// transaction-time index, so a replay costs what changed since `t` and a
// read "as of now" costs nothing extra. A head whose transaction time is in
// the future (a coarse or skewed clock) is simply not yet visible and its
// predecessor is — there is no separate read model for such a head to be
// missing from, so nothing declines. Transaction and
// valid time are stored as `DateTime` ticks, so the one-tick successor rule
// (`AsOf` strictly increasing within a lineage) survives the round trip.
//
// **What the database decides, and what the shared pipeline decides.** A
// population read pushes down every decision whose arithmetic is provably
// the shared pipeline's:
//
//   pushed down  subject set (hierarchy, depth, path prefix), metric,
//                period overlap, L4 visibility, a single named method,
//                and — when no canonical-method selection can apply — the
//                value threshold (`numeric` comparison is exact decimal
//                comparison, and a non-scalar has no magnitude, so it
//                fails every threshold in both places).
//   aggregated   when no canonical selection can move the
//                population — the statistics and the top k:
//                  counts, and the distinct-subject count (a hash count
//                    first; an exact `count(DISTINCT path)` only when the
//                    hashes cannot prove every path distinct);
//                  earliest start and latest end (integer ticks);
//                  minimum and maximum (`numeric` comparison is exact
//                    decimal comparison; equal values at two scales are
//                    equal decimals, and which one the in-memory fold keeps
//                    is its enumeration order's, which no store pins);
//                  the sum, exact in `numeric`, used only when the sum of
//                    absolute values at the largest scale fits `decimal`'s
//                    mantissa — then every left-to-right partial sum is a
//                    `decimal` without rounding, so the fold's sum is this
//                    one, scale included — and the mean is the fold's own
//                    `total / decimal count`, taken in .NET;
//                  the method mix, ordered ordinally in .NET;
//                  the freshness histogram, as `as_of >= t - window` (the
//                    `Freshness.deriveAt` comparison restated), except where
//                    `asOf + window` could leave `DateTime`'s range;
//                  the top k by value, ties by content address in byte
//                    order (ordinal for a hex address), re-ranked in .NET by
//                    `PopulationRanking.rankMembers`.
//                All of it in one repeatable-read snapshot.
//   in memory    the D19 canonical-method selection (a registry fact) when
//                two methods are present to compete, and anything the
//                aggregated read declines (a sum `decimal` would round, a
//                freshness window at the edge of `DateTime`). Then every
//                visible member row is read and the whole shared pipeline
//                runs over the projected rows through
//                `PopulationQueryTypes`.
//
// **The browse's series read answers from columns.** The store offers
// `IFactSeriesRowRead`: for one metric under one method, with no subject and
// no superseded facts, it reads the visible heads' member columns, the
// magnitude (a scalar head's value) and two columns every write fills, the
// head's classification and period label, so no stored fact is decoded for a
// row those columns answer. A row whose `disclosure` is null was written
// before the columns existed, and a head with no magnitude is not a scalar:
// each is read from its payload. The rows are `Query`'s answer to the same
// query, row for fact and in order. The browse's slice read is the same
// statement over every metric the slice carries (`IFactSliceRowRead`), split
// by the metric column it projects: one read of the table for the slice.
//
// **A coarse-grain read is summed here.** The store offers
// `IFactBucketRowRead`: the same visible heads, grouped by metric, subject
// (to a depth, where named) and the ISO-week or calendar-month bucket each
// period starts in, summed exactly in `numeric`. Each bucket carries every
// contributor's id and classification column, so the caller's disclosure
// gate judges each head as it would have judged its row, and no stored fact
// is decoded. The store declines (and the caller sums the row read's heads)
// wherever a grouped answer could differ: a straddling or overlapping head,
// a row written before the classification column, a sum `decimal` would
// round, and a summing grouping of a metric not declared additive.
// `IFactBucketClassRead` is the same statement with the contributors left
// out: each bucket's sum, the least of its heads' paths, and one row per
// metric and classification with its least content address and its count
// (a second grouping set over the same heads), so what the caller holds does
// not grow with the heads summed.
//
// Only the top-k facts are read in full. A point read's listing order is
// the contract's (hierarchy, metric, period start); ties, which the
// contract leaves open, are broken by content address.
//
// **Audit (GP 6)** is exactly `BlobFactStore`'s: per-fact `FactAsserted`
// (+ `FactSuperseded`) rows on the scalar path, one summarised
// `FactBatchAsserted` row on the batch path, under the reserved `_facts`
// source module. The events are written after the transaction commits.
//
// **GP 1** — Npgsql lives here and nowhere in `ToolUp.Platform.*` or
// `ToolUp.Facts.*`. **GP 4** — `scope` is the leading column of every key
// and a predicate of every statement; there is no statement shape that
// reaches across scopes. **GP 12** — identity by value, async at every
// boundary, failure as `Result`, stateless between calls (the
// `NpgsqlDataSource` is a connection pool, not per-call state), and
// ordering promised only within a scope.
//
// **Building a store opens no connection.** The first use connects and
// reconciles the schema, once, and a first use that fails is that call's
// `StorageFault`; the next call tries again. A deployment without its database
// is refused at start by the boot preflight the compose step registers.
//
// Distributed-readiness: **production-ready / distributed-ready**. Any
// number of replicas may share one database.

/// Raised at construction for options or a connection string no store can be
/// built from. A store that is built reports every failure as data
/// (`Result`), never through this: an unreachable database and a schema it
/// cannot reconcile among them.
exception PostgresFactStoreException of message: string

/// How a store reconciles the database schema at its first use.
type PostgresFactSchemaMode =
    /// Issue the idempotent `CREATE TABLE IF NOT EXISTS` / `CREATE INDEX
    /// IF NOT EXISTS` migration. Needs DDL rights.
    | AutoMigrate
    /// Verify the table is present, and refuse the start and every use if
    /// not — for a role with no DDL grant, whose schema a migration tool
    /// provisions.
    | VerifyOnly

/// The deployment's selection of a schema mode, which both stores' compose
/// steps read into their options as a store is built.
[<RequireQualifiedAccess>]
module PostgresFactSchemaMode =

    /// The setting a deployment selects the schema mode with.
    [<Literal>]
    let Setting = ConfigKeys.Names.factStoreSchema

    /// The token selecting `AutoMigrate`.
    [<Literal>]
    let AutoMigrateToken = "auto-migrate"

    /// The token selecting `VerifyOnly`.
    [<Literal>]
    let VerifyOnlyToken = "verify-only"

    /// The mode `value` selects for a store whose options name `composed`:
    /// unset or blank keeps `composed`. A token is read in any letter case;
    /// any other value is an `Error` naming the setting and its tokens, and
    /// is read as neither mode.
    let select (value: string option) (composed: PostgresFactSchemaMode) : Result<PostgresFactSchemaMode, string> =
        match value |> Option.map _.Trim() |> Option.filter (fun v -> v <> "") with
        | None -> Ok composed
        | Some v when v.Equals(AutoMigrateToken, StringComparison.OrdinalIgnoreCase) -> Ok AutoMigrate
        | Some v when v.Equals(VerifyOnlyToken, StringComparison.OrdinalIgnoreCase) -> Ok VerifyOnly
        | Some v ->
            Error(
                sprintf
                    "%s=%s is not a schema mode: expected %s or %s (case-insensitive)."
                    Setting
                    v
                    AutoMigrateToken
                    VerifyOnlyToken
            )

    /// The mode the deployment's `TOOLUP_FACT_STORE_SCHEMA` selects, read
    /// through the configuration seam, for a store whose options name
    /// `composed`.
    let fromSetting (composed: PostgresFactSchemaMode) : Result<PostgresFactSchemaMode, string> =
        select (ConfigResolution.tryValue ConfigKeys.Names.factStoreSchema) composed

/// Companion configuration.
type PostgresFactStoreOptions = {
    /// Unqualified table name. Validated as a plain SQL identifier —
    /// identifiers cannot be parameterised, so the guard is the injection
    /// boundary.
    Table: string
    /// Schema reconciliation performed at the store's first use.
    SchemaMode: PostgresFactSchemaMode
    /// Per-command timeout in seconds. `0` inherits the data source's.
    CommandTimeoutSeconds: int
    /// How many times a write transaction is attempted when it loses a
    /// race to a concurrent writer (a unique violation on the content
    /// address or the lineage head, a serialization failure, a deadlock).
    /// Each attempt re-derives against the heads the winner left.
    MaxWriteAttempts: int
}

/// Defaults and validation for `PostgresFactStoreOptions`.
module PostgresFactStoreOptions =

    /// `toolup_facts`, auto-migrated, the data source's timeout, five
    /// write attempts.
    let defaults: PostgresFactStoreOptions = {
        Table = "toolup_facts"
        SchemaMode = AutoMigrate
        CommandTimeoutSeconds = 0
        MaxWriteAttempts = 5
    }

    /// The longest table name accepted. Index names append a suffix of at
    /// most thirteen characters, and PostgreSQL truncates identifiers at
    /// 63 bytes — a truncated index name could collide with another's.
    [<Literal>]
    let MaxTableNameLength = 48

    /// A plain unquoted SQL identifier: leading letter or underscore, then
    /// letters, digits or underscores, at most `MaxTableNameLength` long.
    let isSafeIdentifier (name: string) : bool =
        not (String.IsNullOrWhiteSpace name)
        && name.Length <= MaxTableNameLength
        && (Char.IsLetter name[0] || name[0] = '_')
        && name
           |> Seq.forall (fun c -> (c < '\u0080' && Char.IsLetterOrDigit c) || c = '_')

    /// The problems with `options`, or the empty list.
    let validate (options: PostgresFactStoreOptions) : string list = [
        if not (isSafeIdentifier options.Table) then
            sprintf
                "Table '%s' is not a plain SQL identifier of at most %d characters (letters, digits, underscores; not starting with a digit)."
                options.Table
                MaxTableNameLength

        if options.CommandTimeoutSeconds < 0 then
            sprintf "CommandTimeoutSeconds is %d; it must be 0 (inherit) or positive." options.CommandTimeoutSeconds

        if options.MaxWriteAttempts < 1 then
            sprintf "MaxWriteAttempts is %d; it must be at least 1." options.MaxWriteAttempts
    ]

// ─── Sign-in ─────────────────────────────────────────────────────────
//
// Both stores sign in to their database one of two ways: as the connection
// string says, or with a credential the host obtains and renews, for a
// database that admits a short-lived credential in place of a stored
// password. This package obtains no credential itself: the host supplies the
// function that does, so no identity provider reaches this dependency graph.
//
// The credential is handed to the driver on each new physical connection,
// never through the driver's periodic provider, because that provider keeps
// signing in with the last credential it obtained when a renewal fails. Here
// a credential is used for its renewal interval and never after it: a renewal
// that fails refuses every new connection, by one fixed description, until an
// attempt after the failure interval succeeds. A connection already open is
// not affected, since PostgreSQL authenticates a session only as it starts.
// The description never carries the credential or what the host's function
// raised, so no log, error, metric or audit record can repeat either.

/// A credential the host obtains for its database and renews.
[<NoEquality; NoComparison>]
type PostgresRenewedCredential = {
    /// Obtains a fresh credential: the password sent to PostgreSQL. Called
    /// as a new connection opens when no credential is held or the one held
    /// is due for renewal; a blank answer is a failure.
    Obtain: CancellationToken -> Task<string>
    /// How long a credential is used after it is obtained. Set it inside the
    /// credential's life: a credential is never used after this interval.
    RenewalInterval: TimeSpan
    /// After a failed attempt, how long new connections are refused before
    /// `Obtain` is asked again.
    FailureInterval: TimeSpan
}

/// How a store signs in to its database.
[<RequireQualifiedAccess; NoEquality; NoComparison>]
type PostgresSignIn =
    /// As the connection string says, with its password where it carries one.
    | ConnectionString
    /// With the credential the host renews. The connection string carries no
    /// password: one beside the credential is refused.
    | RenewedCredential of PostgresRenewedCredential

/// The deployment's selection of a sign-in, and the data source a store opens.
[<RequireQualifiedAccess>]
module PostgresSignIn =

    /// The one description of a credential that cannot be had.
    [<Literal>]
    let CredentialUnavailable =
        "The host's credential for the database could not be obtained or renewed. No connection is opened with an earlier credential or with a password; the next attempt is made after the failure interval."

    /// Raised where the host's credential cannot be had. Its message is
    /// `CredentialUnavailable` and nothing else: it carries no inner exception.
    exception internal PostgresCredentialUnavailable with
        override _.Message = CredentialUnavailable

    /// The setting a deployment selects its sign-in with.
    [<Literal>]
    let Setting = ConfigKeys.Names.factStoreSignIn

    /// The token selecting `PostgresSignIn.ConnectionString`, the default.
    [<Literal>]
    let ConnectionStringToken = "connection-string"

    /// The token selecting `PostgresSignIn.RenewedCredential`.
    [<Literal>]
    let RenewedCredentialToken = "renewed-credential"

    /// The sign-in `value` selects, `credential` serving a renewed one: unset
    /// or blank selects the connection string. A token is read in any letter
    /// case; any other value is an `Error` naming the setting and its tokens.
    let select (value: string option) (credential: PostgresRenewedCredential) : Result<PostgresSignIn, string> =
        match value |> Option.map _.Trim() |> Option.filter (fun v -> v <> "") with
        | None -> Ok PostgresSignIn.ConnectionString
        | Some v when v.Equals(ConnectionStringToken, StringComparison.OrdinalIgnoreCase) ->
            Ok PostgresSignIn.ConnectionString
        | Some v when v.Equals(RenewedCredentialToken, StringComparison.OrdinalIgnoreCase) ->
            Ok(PostgresSignIn.RenewedCredential credential)
        | Some v ->
            Error(
                sprintf
                    "%s=%s is not a sign-in: expected %s or %s (case-insensitive)."
                    Setting
                    v
                    ConnectionStringToken
                    RenewedCredentialToken
            )

    /// The sign-in the deployment's `TOOLUP_FACT_STORE_SIGN_IN` selects, read
    /// through the configuration seam, `credential` serving a renewed one.
    let fromSetting (credential: PostgresRenewedCredential) : Result<PostgresSignIn, string> =
        select (ConfigResolution.tryValue Setting) credential

    /// The credential the data source signs in with, renewed as `credential`
    /// says. One obtain at a time: concurrent opens wait for it.
    type private Held(credential: PostgresRenewedCredential) =
        let gate = new SemaphoreSlim(1, 1)
        let mutable held: (string * DateTimeOffset) option = None
        let mutable failedAt: DateTimeOffset option = None

        member _.Get(cancel: CancellationToken) : Task<string> = task {
            do! gate.WaitAsync cancel

            try
                let now = DateTimeOffset.UtcNow

                match held with
                | Some(secret, at) when now - at < credential.RenewalInterval -> return secret
                | _ ->
                    held <- None

                    match failedAt with
                    | Some at when now - at < credential.FailureInterval -> return raise PostgresCredentialUnavailable
                    | _ ->
                        let! obtained = task {
                            try
                                let! secret = credential.Obtain cancel
                                return Option.ofObj secret |> Option.filter (String.IsNullOrWhiteSpace >> not)
                            with
                            | :? OperationCanceledException when cancel.IsCancellationRequested ->
                                return raise (OperationCanceledException cancel)
                            | _ -> return None
                        }

                        match obtained with
                        | Some secret ->
                            held <- Some(secret, DateTimeOffset.UtcNow)
                            failedAt <- None
                            return secret
                        | None ->
                            failedAt <- Some DateTimeOffset.UtcNow
                            return raise PostgresCredentialUnavailable
            finally
                gate.Release() |> ignore
        }

    /// Whether `ex` is, or wraps, a credential that could not be had.
    let rec internal isUnavailable (ex: exn) : bool =
        match ex with
        | PostgresCredentialUnavailable -> true
        | :? AggregateException as a -> a.InnerExceptions |> Seq.exists isUnavailable
        | null -> false
        | _ -> not (isNull ex.InnerException) && isUnavailable ex.InnerException

    /// What a store reports of `ex`: the fixed description when the
    /// credential could not be had, else the exception's own message, out of
    /// the wrapping an awaited task gives it.
    let rec internal describe (ex: exn) : string =
        match ex with
        | _ when isUnavailable ex -> CredentialUnavailable
        | :? AggregateException as a when a.InnerExceptions.Count = 1 -> describe a.InnerExceptions[0]
        | _ -> ex.Message

    /// Open a connection, raising a credential that cannot be had as
    /// `PostgresCredentialUnavailable` alone, out of the driver's wrapping.
    let internal openConnection (dataSource: NpgsqlDataSource) : Async<NpgsqlConnection> = async {
        try
            return! dataSource.OpenConnectionAsync().AsTask() |> Async.AwaitTask
        with ex when isUnavailable ex ->
            return raise PostgresCredentialUnavailable
    }

    /// The data source a store opens from `connectionString` under `signIn`,
    /// or the problem, never repeating the connection string. Under a renewed
    /// credential a password or password file in the connection string is
    /// refused, and nothing is built.
    let internal dataSource (connectionString: string) (signIn: PostgresSignIn) : Result<NpgsqlDataSource, string> =
        if String.IsNullOrWhiteSpace connectionString then
            Error "The connection string is empty. Supply it from ISecretStore / configuration at compose time."
        else
            match signIn with
            | PostgresSignIn.ConnectionString ->
                try
                    Ok(NpgsqlDataSource.Create connectionString)
                with ex ->
                    Error(sprintf "The connection string could not be parsed: %s" ex.Message)
            | PostgresSignIn.RenewedCredential credential ->
                let parsed =
                    try
                        Ok(NpgsqlConnectionStringBuilder connectionString)
                    with ex ->
                        Error(sprintf "The connection string could not be parsed: %s" ex.Message)

                match parsed with
                | Error problem -> Error problem
                | Ok parsed when not (String.IsNullOrEmpty parsed.Password && String.IsNullOrEmpty parsed.Passfile) ->
                    Error(
                        sprintf
                            "The connection string carries a password or a password file beside a renewed credential, and the two are not combined. Remove it from the connection string, or set %s to %s."
                            Setting
                            ConnectionStringToken
                    )
                | Ok _ when credential.RenewalInterval <= TimeSpan.Zero ->
                    Error(sprintf "RenewalInterval is %O; it must be positive." credential.RenewalInterval)
                | Ok _ when credential.FailureInterval <= TimeSpan.Zero ->
                    Error(sprintf "FailureInterval is %O; it must be positive." credential.FailureInterval)
                | Ok _ ->
                    let held = Held credential
                    let builder = NpgsqlDataSourceBuilder connectionString

                    builder.UsePasswordProvider(
                        (fun _ -> held.Get(CancellationToken.None).GetAwaiter().GetResult()),
                        (fun _ cancel -> ValueTask<string>(held.Get cancel))
                    )
                    |> ignore

                    Ok(builder.Build())

/// The column filter one read applies. Every clause is optional and
/// AND-combined; `scope` is not here because it is never optional.
type internal RowFilter = {
    Hierarchy: string option
    Path: string list option
    Level: int option
    PathPrefix: string list option
    /// Admit a row whose path starts with any of these; `Some []` admits none.
    PathAnyOf: string list list option
    /// Drop a row whose path starts with any of these.
    PathExclude: string list list option
    Metric: string option
    /// Admit a row of any of these metrics; read only where `Metric` is
    /// `None`.
    MetricAnyOf: string list option
    Period: TemporalExtent option
    MethodIdentity: string option
    Threshold: ValueThreshold option
    /// Bound the period's range by the metric's longest period, read from
    /// `<table>_span_idx`. Set only where that index is present and valid:
    /// without it the longest period is a scan of the table.
    SpanBounded: bool
}

module internal RowFilter =
    let none: RowFilter = {
        Hierarchy = None
        Path = None
        Level = None
        PathPrefix = None
        PathAnyOf = None
        PathExclude = None
        Metric = None
        MetricAnyOf = None
        Period = None
        MethodIdentity = None
        Threshold = None
        SpanBounded = false
    }

/// The SQL this companion issues. Public so a reader (and the test pack)
/// can see every statement shape; every statement binds `@scope`.
module Sql =

    /// The scope, as a value the planner reads once and does not look up in
    /// the table's statistics. Compared with a column it is costed at the
    /// column's average share of rows, never at the share the statistics give
    /// that one scope: a scope written since the table was last analysed
    /// reckons a row or so where it holds thousands. A probe by key binds the
    /// scope this way, so the index on (scope, key) answers it at one row and
    /// an index that leads with the scope alone costs it the scope's share.
    ///
    /// The average is wrong the other way for a scope that holds most of the
    /// table, or for a small one in a table of few: a read of many rows bound
    /// this way walks an index where a sequential scan is cheaper, or the
    /// reverse. So only a probe that is bounded by its key or by a `LIMIT`
    /// binds it (`probeEach`, `rowsOf`, `laterVersions`); a read whose length
    /// is not bounded binds `@scope`.
    let internal scopeOnce = "(SELECT @scope)"

    /// The name of the index the period bound reads.
    let internal spanIndex (table: string) = table + "_span_idx"

    /// A migration statement, with no command timeout. An index build lasts
    /// as long as the table makes it and first waits for the transactions it
    /// must (a `CONCURRENTLY` build for every one already open), so a
    /// first use that builds one waits rather than failing at the data
    /// source's timeout. Every other statement keeps that timeout.
    let internal schemaCommand (dataSource: NpgsqlDataSource) (statement: string) : NpgsqlCommand =
        let cmd = dataSource.CreateCommand statement
        cmd.CommandTimeout <- 0
        cmd

    /// The table and its indexes. Idempotent.
    let migration (table: string) : string list = [
        $"""CREATE TABLE IF NOT EXISTS {table} (
    scope text NOT NULL,
    fact_id text NOT NULL,
    hierarchy text NOT NULL,
    path text[] NOT NULL,
    metric text NOT NULL,
    period_from_ticks bigint NOT NULL,
    period_to_ticks bigint NOT NULL,
    method_identity text NOT NULL,
    lineage_hash text NOT NULL,
    as_of_ticks bigint NOT NULL,
    as_of timestamptz NOT NULL,
    supersedes text NULL,
    is_head boolean NOT NULL,
    magnitude numeric NULL,
    payload text NOT NULL,
    PRIMARY KEY (scope, fact_id)
)"""
        $"CREATE INDEX IF NOT EXISTS {table}_point_idx ON {table} (scope, hierarchy, path, metric, period_from_ticks)"
        $"CREATE INDEX IF NOT EXISTS {table}_lineage_idx ON {table} (scope, lineage_hash)"
        $"CREATE UNIQUE INDEX IF NOT EXISTS {table}_head_idx ON {table} (scope, lineage_hash) WHERE is_head"
        // The population read's covering index: the current
        // heads of one metric, keyed by period END so the latest period is a
        // narrow range, carrying every column the summary, the method mix and
        // the top k read, so the read is index-only. It replaces the original
        // `pop_idx` (scope, metric, is_head), which every one of those
        // statements now plans past, so that index is dropped once this one
        // exists.
        $"CREATE INDEX IF NOT EXISTS {table}_population_idx ON {table} (scope, metric, hierarchy, period_to_ticks) INCLUDE (period_from_ticks, as_of_ticks, magnitude, method_identity, path, fact_id) WHERE is_head"
        $"DROP INDEX IF EXISTS {table}_pop_idx"
        $"CREATE INDEX IF NOT EXISTS {table}_succ_idx ON {table} (scope, supersedes) WHERE supersedes IS NOT NULL"
        $"CREATE INDEX IF NOT EXISTS {table}_txtime_idx ON {table} (scope, as_of_ticks)"
        // The longest period of a metric, one index row away: the bound that
        // closes a windowed read's range at both ends. Built concurrently, so
        // a populated table keeps taking writes while it builds.
        $"CREATE INDEX CONCURRENTLY IF NOT EXISTS {spanIndex table} ON {table} (scope, metric, (period_to_ticks - period_from_ticks))"
        // The disclosure-taint index: one node per stored fact, written in
        // the transaction that writes the fact.
        $"CREATE TABLE IF NOT EXISTS {table}_taint (scope text NOT NULL, fact_id text NOT NULL, node text NOT NULL, PRIMARY KEY (scope, fact_id))"
    ]

    /// The row read's two columns, added to a table an earlier release
    /// created. Nullable with no default, so adding them rewrites no row: a
    /// row stored before keeps them null and is read from its payload. Issued
    /// only where the probe below finds them absent, since the statement
    /// takes the table's exclusive lock even when they are present.
    let rowColumns (table: string) : string list = [
        $"ALTER TABLE {table} ADD COLUMN IF NOT EXISTS disclosure text NULL"
        $"ALTER TABLE {table} ADD COLUMN IF NOT EXISTS period_label text NULL"
    ]

    /// The name of the index a citation join reads.
    let citationIndexName (table: string) = table + "_cite_idx"

    /// The index a citation join reads a cited fact through: keyed by the
    /// fact's scope and id, carrying its classification and whether it is
    /// still the head of its lineage, so the join reads no heap page. It
    /// names the row read's `disclosure` column, so it is built after that
    /// column exists, and concurrently, so a populated table keeps taking
    /// writes while it builds.
    let citationIndex (table: string) =
        $"CREATE INDEX CONCURRENTLY IF NOT EXISTS {citationIndexName table} ON {table} (scope, fact_id) INCLUDE (disclosure, is_head)"

    /// The name of the partial index of the rows whose disclosure-taint edges
    /// their writer did not record.
    let internal unindexedIndex (table: string) = table + "_unindexed_idx"

    /// What the disclosure gate's ancestry read walks, beside `<table>_taint`:
    /// the edges of each node, the scopes whose edges are complete, and which
    /// rows were written with their edges. Additive: a store without them reads
    /// a scope's whole index per check, as before.
    ///
    /// The column and its default are added in one statement, so a row stored
    /// before it holds null and one written after it by a store that does not
    /// know it holds `false`; the statement rewrites no row. Like `rowColumns`
    /// it is issued only where the probe finds it absent, since it takes the
    /// table's exclusive lock even when it is present.
    let taintAncestry (table: string) : string list = [
        // `key` is the SHA-256 of the input's or the produced version's text:
        // an index key is bounded, and the text is not. `named` is the fact an
        // input names outright.
        $"CREATE TABLE IF NOT EXISTS {table}_taint_edge (scope text NOT NULL, fact_id text NOT NULL, produces boolean NOT NULL, key bytea NOT NULL, named text NULL, PRIMARY KEY (scope, fact_id, produces, key))"
        $"CREATE INDEX IF NOT EXISTS {table}_taint_prod_idx ON {table}_taint_edge (scope, key, fact_id) WHERE produces"
        $"CREATE TABLE IF NOT EXISTS {table}_taint_scope (scope text NOT NULL PRIMARY KEY)"
        $"ALTER TABLE {table} ADD COLUMN IF NOT EXISTS taint_indexed boolean NULL, ALTER COLUMN taint_indexed SET DEFAULT false"
        $"CREATE INDEX CONCURRENTLY IF NOT EXISTS {unindexedIndex table} ON {table} (scope) WHERE NOT taint_indexed"
    ]

    /// Whether everything `taintAncestry` adds is there and this role may use
    /// it. The column counts only with its default: without it, a row from a
    /// writer that does not know the column would read as one the scope's mark
    /// covers.
    let internal taintAncestryReady =
        "SELECT coalesce((SELECT bool_and(has_table_privilege(r.name::regclass, p.may)) FROM (VALUES (to_regclass(@table || '_taint_edge')), (to_regclass(@table || '_taint_scope'))) AS r(name) CROSS JOIN (VALUES ('SELECT'), ('INSERT'), ('DELETE')) AS p(may)), false)"
        + " AND EXISTS (SELECT 1 FROM pg_attribute a JOIN pg_attrdef d ON d.adrelid = a.attrelid AND d.adnum = a.attnum WHERE a.attrelid = to_regclass(@table) AND a.attname = 'taint_indexed' AND NOT a.attisdropped AND pg_get_expr(d.adbin, d.adrelid) = 'false')"
        + " AND (SELECT count(*) = 2 FROM pg_index i WHERE i.indisvalid AND i.indexrelid IN (to_regclass(@table || '_taint_prod_idx'), to_regclass(@table || '_unindexed_idx')))"

    /// How many of the row read's two columns the table `@table` has.
    let internal rowColumnCount =
        "SELECT count(*)::int FROM pg_attribute WHERE attrelid = to_regclass(@table) AND attname IN ('disclosure', 'period_label') AND attnum > 0 AND NOT attisdropped"

    /// `to_regclass` probe for `VerifyOnly`.
    let tableRegclass = "SELECT to_regclass(@table)::text"

    /// Whether the index named `@index` is present and valid. A
    /// `CONCURRENTLY` build that failed leaves an index that is present and
    /// not valid, which no read can use.
    let internal indexValid =
        "SELECT coalesce((SELECT i.indisvalid FROM pg_index i WHERE i.indexrelid = to_regclass(@index)), false)"


    /// The column list a population read projects.
    let memberColumns (alias: string) =
        $"{alias}.fact_id, {alias}.hierarchy, {alias}.path, {alias}.magnitude::text, {alias}.period_from_ticks, {alias}.period_to_ticks, {alias}.as_of_ticks, {alias}.method_identity"

    /// The row read's projection: the member columns, the classification and
    /// the period label, the payload only for a row they cannot answer
    /// (one written before the columns, or a head with no magnitude), and the
    /// metric, which splits a read of several metrics.
    let internal seriesRowColumns =
        memberColumns "f"
        + ", f.disclosure, f.period_label, CASE WHEN f.disclosure IS NULL OR f.magnitude IS NULL THEN f.payload END, f.metric"

    /// A disjunction of path-prefix tests over `alias`, one per branch, each
    /// binding two parameters named for the branch's position. The empty
    /// branch starts every path; the empty list is the empty disjunction,
    /// which is false. Each test is the slice comparison the prefix clause
    /// uses, over the path the population index carries.
    let internal pathAnyOf (alias: string) (name: string) (branches: string list list) : string =
        match branches with
        | [] -> "FALSE"
        | _ ->
            branches
            |> List.mapi (fun i branch ->
                match branch with
                | [] -> "TRUE"
                | _ -> $"{alias}.path[1:@{name}{i}_len] = @{name}{i}")
            |> String.concat " OR "
            |> sprintf "(%s)"

    /// The longest period the scope's metric holds, from `spanIndex`: one
    /// index row. Read in the statement it bounds, so from the same snapshot
    /// as the rows it bounds, whatever wrote them.
    let internal longestPeriod (table: string) =
        $"(SELECT max(sp.period_to_ticks - sp.period_from_ticks) FROM {table} sp WHERE sp.scope = @scope AND sp.metric = @metric)"

    /// The longest period any of `@metrics` holds: `longestPeriod` once per
    /// metric, so each is still one index row, and the largest of them.
    let internal longestPeriodOfAny (table: string) =
        $"(SELECT max(l.longest) FROM unnest(@metrics) AS m(metric) CROSS JOIN LATERAL (SELECT max(sp.period_to_ticks - sp.period_from_ticks) AS longest FROM {table} sp WHERE sp.scope = @scope AND sp.metric = m.metric) l)"

    /// The filter clauses of `filter` over `alias`, each prefixed ` AND `.
    ///
    /// The period clause is the overlap test. Neither index that answers a
    /// windowed read holds both of its columns, so alone it bounds the point
    /// index's range from above only, and the population index's from below
    /// only: the range runs to the series' first period, or to the metric's
    /// last. A period no longer than the metric's longest, `L`, that
    /// overlaps the window starts after `@period_from - L` and ends before
    /// `@period_to + L`, so those two bounds close both ranges and admit
    /// every row the overlap test admits.
    let internal filterClauses (table: string) (alias: string) (filter: RowFilter) : string =
        let sb = StringBuilder()

        let add (clause: string) =
            sb.Append(" AND ").Append(clause) |> ignore

        filter.Hierarchy |> Option.iter (fun _ -> add $"{alias}.hierarchy = @hierarchy")
        filter.Path |> Option.iter (fun _ -> add $"{alias}.path = @path")
        filter.Level |> Option.iter (fun _ -> add $"cardinality({alias}.path) = @level")

        match filter.PathPrefix with
        | Some(_ :: _) -> add $"{alias}.path[1:@prefix_len] = @prefix"
        | _ -> ()

        filter.PathAnyOf
        |> Option.iter (fun branches -> add (pathAnyOf alias "any_path" branches))

        match filter.PathExclude with
        | Some(_ :: _ as branches) -> add ("NOT " + pathAnyOf alias "excluded_path" branches)
        | _ -> ()

        let longest =
            match filter.Metric, filter.MetricAnyOf with
            | Some _, _ ->
                add $"{alias}.metric = @metric"
                Some(longestPeriod table)
            | None, Some _ ->
                add $"{alias}.metric = ANY(@metrics)"
                Some(longestPeriodOfAny table)
            | None, None -> None

        filter.Period
        |> Option.iter (fun _ ->
            add $"{alias}.period_from_ticks < @period_to AND @period_from < {alias}.period_to_ticks"

            match longest with
            | Some longest when filter.SpanBounded ->
                add
                    $"{alias}.period_from_ticks > @period_from - {longest} AND {alias}.period_to_ticks < @period_to + {longest}"
            | _ -> ())

        filter.MethodIdentity
        |> Option.iter (fun _ -> add $"{alias}.method_identity = @method")

        match filter.Threshold with
        | Some(AtLeast _) -> add $"{alias}.magnitude >= @t_low"
        | Some(AtMost _) -> add $"{alias}.magnitude <= @t_high"
        | Some(Between _) -> add $"{alias}.magnitude >= @t_low AND {alias}.magnitude <= @t_high"
        | None -> ()

        sb.ToString()

    /// The most rows of a named subject that `rowsOf` answers from its
    /// bounded probe. A subject that holds this many or more is read by the
    /// plain statement.
    [<Literal>]
    let internal SubjectCap = 1000

    /// The most successors written after `@t` that `laterVersions` answers
    /// from its bounded probe. A replay with this many or more reads them by
    /// the plain statement.
    [<Literal>]
    let internal LaterCap = 100

    /// The rows of the scope, aliased `f`, that meet `condition` and pass
    /// `filter`, projected to `columns`. The one place that decides how such
    /// a read binds the scope.
    ///
    /// A filter that names no subject binds `@scope`: its answer is a share
    /// of the scope, and the planner needs the statistics' own figure for
    /// that scope to choose between an index and a sequential scan.
    ///
    /// A filter that names a subject is answered from the subject index,
    /// whatever the statistics say of the scope, up to `SubjectCap` rows.
    /// Bound as `@scope` alone, a scope written since the last `ANALYZE` is
    /// costed at a row or so, so any index that leads with the scope looks as
    /// good as any other and one subject is read by walking the scope. Bound
    /// once (`scopeOnce`) alone, a subject that holds most of a large scope is
    /// read through the index row by row. So `held` counts the subject's rows,
    /// up to the cap, by index; fewer than the cap are the whole subject, and
    /// the first arm reads them the same way. Otherwise the second arm reads
    /// the subject with `@scope`. Exactly one arm runs: the other's condition
    /// on `held` is false before it reads a row.
    ///
    /// The probe tests nothing but leading columns of the subject index: the
    /// subject, the metric where the filter names one, and then the range of
    /// period starts where it names a period as well. Those are one run of
    /// that index's entries, so the `LIMIT` bounds the rows read; every other
    /// clause is outside it. A period with no single metric is not one run,
    /// so it stays outside. The `ORDER BY` is that index's own order and is
    /// required: without it the planner may choose a sequential scan for the
    /// `LIMIT`, and a subject the scope does not hold is then looked for in
    /// the whole table.
    ///
    /// A window of one metric is read once and kept, so the read examines its
    /// window and no more. Elsewhere the count reads the index alone, which
    /// costs a subject over the cap less than keeping `SubjectCap` whole rows
    /// it then discards.
    let private rowsOf (table: string) (columns: string) (condition: string) (filter: RowFilter) : string =
        let clauses = filterClauses table "f" filter

        let plain (gate: string) =
            $"SELECT {columns} FROM {table} f WHERE {gate}f.scope = @scope AND {condition}{clauses}"

        match filter.Hierarchy, filter.Path with
        | Some _, Some _ ->
            let metric =
                match filter.Metric with
                | Some _ -> " AND r.metric = @metric"
                | None -> ""

            let probe (selected: string) (window: string) =
                $"SELECT {selected} FROM {table} r WHERE r.scope = {scopeOnce} AND r.hierarchy = @hierarchy AND r.path = @path{metric}{window} ORDER BY r.metric, r.period_from_ticks LIMIT {SubjectCap}"

            let held, source =
                match filter.Metric, filter.Period with
                | Some _, Some _ ->
                    let starts =
                        if filter.SpanBounded then
                            $" AND r.period_from_ticks < @period_to AND r.period_from_ticks > @period_from - {longestPeriod table}"
                        else
                            " AND r.period_from_ticks < @period_to"

                    $"""subject AS MATERIALIZED ({probe "*" starts}), held AS MATERIALIZED (SELECT count(*) AS n FROM subject)""",
                    "subject"
                | _ ->
                    $"""held AS MATERIALIZED (SELECT count(*) AS n FROM ({probe "1" ""}) k)""", $"""({probe "*" ""})"""

            let whole = plain $"(SELECT n FROM held) >= {SubjectCap} AND "

            $"""(WITH {held}
SELECT {columns} FROM {source} f WHERE (SELECT n FROM held) < {SubjectCap} AND {condition}{clauses}
UNION ALL
{whole})"""
        | _ -> plain ""

    /// The ids the scope's facts written after `@t` supersede, as an array
    /// expression. The transaction-time index answers it up to `LaterCap`
    /// rows whatever the statistics say, as `rowsOf` answers a subject, and
    /// the `ORDER BY` is required for the same reason; a longer range is read
    /// with `@scope`, and only then. The planner runs only the array the
    /// `CASE` selects.
    let private laterVersions (table: string) : string =
        $"""(WITH later AS MATERIALIZED (SELECT l.supersedes FROM {table} l WHERE l.scope = {scopeOnce} AND l.as_of_ticks > @t ORDER BY l.as_of_ticks LIMIT {LaterCap})
SELECT CASE WHEN (SELECT count(*) FROM later) < {LaterCap} THEN ARRAY(SELECT DISTINCT later.supersedes FROM later)
  ELSE ARRAY(SELECT DISTINCT s.supersedes FROM {table} s WHERE s.scope = @scope AND s.as_of_ticks > @t) END)"""

    /// The facts visible at `@t` (law L4) that pass `filter`, projected to
    /// `columns`. Branch one is the current heads written by `@t`; branch
    /// two is the predecessors of successors written after `@t`, driven
    /// from the transaction-time index. The two are disjoint (a branch-two
    /// row has a successor, so it is not a head).
    ///
    /// Branch two is DRIVEN from the successors written after
    /// `@t`: their `supersedes` ids are read once from the transaction-time
    /// range (the sub-select names no `supersedes IS NOT NULL` predicate, so
    /// the partial supersession index cannot answer it), and each id is
    /// fetched by primary key in a lateral sub-select the planner may not
    /// flatten (`OFFSET 0`), so the join order is fixed: the ids drive, and
    /// no index on the metric can turn the read into a walk of its
    /// superseded rows. A read "as of now" therefore costs
    /// one empty index range, and a replay what changed since `@t`, by
    /// construction rather than by the planner's estimate. The `IN` form it
    /// replaces was planned on statistics older than the table's
    /// supersessions three ways, each one linear in the scope's history: a
    /// nested loop re-scanning every successor per superseded row (91 ms of
    /// a 94 ms summary at 12,000 facts; a 3.4 s population read at four
    /// callers), a walk of every successor, and a walk of every superseded
    /// row of the metric. A fresh `ANALYZE` hid all three. The heads are read
    /// by `rowsOf` and the successors after `@t` by `laterVersions`, which say
    /// how each binds the scope. The fetch by id and the check for a successor
    /// by `@t` are probes by key and bind it once (`scopeOnce`): bound as
    /// `@scope`, that check compared every superseded row with every row of a
    /// scope written since the last `ANALYZE` (200M comparisons, 4.7 s, at
    /// 10,000 supersessions in a scope of 30,000 rows).
    let internal visibleAt (table: string) (columns: string) (filter: RowFilter) : string =
        let clauses = filterClauses table "f" filter

        $"""{rowsOf table columns "f.is_head AND f.as_of_ticks <= @t" filter}
UNION ALL
SELECT {columns} FROM unnest(array_remove({laterVersions table}, NULL)) AS p(id)
CROSS JOIN LATERAL (SELECT * FROM {table} x WHERE x.scope = {scopeOnce} AND x.fact_id = p.id OFFSET 0) f
WHERE NOT f.is_head AND f.as_of_ticks <= @t{clauses}
  AND NOT EXISTS (SELECT 1 FROM {table} s2 WHERE s2.scope = {scopeOnce} AND s2.supersedes = f.fact_id AND s2.as_of_ticks <= @t)"""

    // ─── Population aggregates ───────────────────────────────────────
    //
    // The population read's statistics and top-k, answered in the database
    // over the same visible set `visibleAt` defines, so only a summary row,
    // the method mix and k members cross the wire. Every statement binds
    // what `visibleAt` binds; the summary also binds `@fresh_from` and the
    // top-k `@k`. Which arithmetic may run here, and which may not, is the
    // file header's "What the database decides" note.

    /// The visible rows, projected to what the aggregates read — `numeric`
    /// kept as `numeric` so it orders and sums as a number.
    let internal aggregateColumns =
        "f.fact_id, f.hierarchy, f.path, f.magnitude, f.period_from_ticks, f.period_to_ticks, f.as_of_ticks, f.method_identity"

    /// `decimal`'s largest mantissa, 2^96 - 1.
    [<Literal>]
    let internal DecimalMantissaMax = "79228162514264337593543950335"

    /// One row: fact count, comparable count, minimum, maximum, exact sum,
    /// whether every left-to-right partial sum is a `decimal` without
    /// rounding (the sum of absolute values at the largest scale fits the
    /// mantissa), earliest period start, latest period end, fresh count,
    /// and the count of distinct subject-path HASHES (a lower bound on the
    /// distinct subjects: equal paths hash equal, so a count equal to the
    /// fact count proves every path distinct).
    let internal populationSummary (table: string) (filter: RowFilter) : string =
        $"""SELECT count(*), count(m.magnitude), min(m.magnitude)::text, max(m.magnitude)::text, sum(m.magnitude)::text,
  coalesce(sum(abs(m.magnitude)) * power(10::numeric, max(scale(m.magnitude))) <= {DecimalMantissaMax}, true),
  min(m.period_from_ticks), max(m.period_to_ticks),
  count(*) FILTER (WHERE m.as_of_ticks >= @fresh_from),
  count(DISTINCT hash_array_extended(m.path, 0))
FROM ({visibleAt table aggregateColumns filter}) m"""

    /// The exact distinct-subject count — issued only when the hash count
    /// in `populationSummary` cannot prove it. The hierarchy is a filter,
    /// so a subject is its path.
    let internal populationSubjects (table: string) (filter: RowFilter) : string =
        $"SELECT count(DISTINCT m.path) FROM ({visibleAt table aggregateColumns filter}) m"

    /// `(method identity, count)` over the visible rows.
    let internal populationMethodMix (table: string) (filter: RowFilter) : string =
        $"SELECT m.method_identity, count(*) FROM ({visibleAt table aggregateColumns filter}) m GROUP BY m.method_identity"

    /// At most two of the visible rows' method identities — enough to tell
    /// a single-method population (where no canonical selection can apply)
    /// from a competing one.
    let internal populationMethodProbe (table: string) (filter: RowFilter) : string =
        let columns = "f.method_identity"
        $"SELECT m.method_identity FROM ({visibleAt table columns filter}) m GROUP BY m.method_identity LIMIT 2"

    /// The best `@k` comparable members, projected as `memberColumns`: by
    /// value in `direction`, ties by content address in byte order, which
    /// for a hex content address is `String.CompareOrdinal`'s — the
    /// comparator inside `PopulationRanking.rankBy`, so the SET of the top
    /// k is the shared ranking's; the caller re-ranks the k rows through
    /// that function for the order.
    let internal populationTop (table: string) (filter: RowFilter) (direction: RankDirection) : string =
        let order =
            match direction with
            | HighestFirst -> "DESC"
            | LowestFirst -> "ASC"

        $"""SELECT {memberColumns "m"} FROM ({visibleAt table aggregateColumns filter}) m
WHERE m.magnitude IS NOT NULL
ORDER BY m.magnitude {order}, m.fact_id COLLATE "C"
LIMIT @k"""

    // ─── Bucketed row read ───────────────────────────────────────────
    //
    // A metric's visible heads summed into the buckets of a period grain and
    // grouped to a subject depth, over the same visible set `visibleAt`
    // defines: one row per bucket and subject carries the exact sum, the
    // oldest `as_of`, every contributor's id and classification, and the
    // flags on which the store declines the read.

    /// The visible rows, projected to what the bucketed read groups.
    let internal bucketColumns =
        "f.fact_id, f.hierarchy, f.path, f.magnitude, f.period_from_ticks, f.period_to_ticks, f.as_of_ticks, f.disclosure, f.period_label, f.metric"

    /// `TimeSpan.TicksPerDay`.
    [<Literal>]
    let internal TicksPerDay = "864000000000"

    /// The bucket of `grain` a row over `alias` falls in, as the expressions
    /// of its start and end in ticks: the bucket its period's start day lies
    /// in, as `FactPeriodGrain.bucketOf` places it. Day 0, 1 January of year
    /// 1, is a Monday, so an ISO week starts on a day divisible by seven; a
    /// calendar month is the proleptic Gregorian month PostgreSQL's dates and
    /// .NET's share. `None` for a grain not offered.
    let internal bucketBounds (grain: string) (alias: string) : (string * string) option =
        let day = $"({alias}.period_from_ticks / {TicksPerDay})"

        let ticksOf (date: string) =
            $"(({date} - date '0001-01-01')::bigint * {TicksPerDay})"

        match grain with
        | FactPeriodGrain.Native -> Some($"{alias}.period_from_ticks", $"{alias}.period_to_ticks")
        | FactPeriodGrain.IsoWeek ->
            Some($"(({day} - {day} %% 7) * {TicksPerDay})", $"(({day} - {day} %% 7 + 7) * {TicksPerDay})")
        | FactPeriodGrain.CalendarMonth ->
            let start =
                $"date_trunc('month', (date '0001-01-01' + {day}::int)::timestamp)::date"

            Some(ticksOf start, ticksOf $"({start} + interval '1 month')::date")
        | _ -> None

    /// The heads `filter` admits at `@t`, grouped by metric, subject (the
    /// path truncated to `@depth` where `byDepth`) and the bucket
    /// `bucketBounds` names, as `GROUP BY grouping`, each group's `columns`
    /// selected after `bucketTotals`.
    let private bucketed
        (table: string)
        (filter: RowFilter)
        (bounds: string * string)
        (byDepth: bool)
        (columns: string)
        (grouping: string)
        : string =
        let start, finish = bounds
        let grouped = if byDepth then "v.path[1:@depth]" else "v.path"

        $"""SELECT g.metric, g.hierarchy, g.grouped, g.bucket_from, g.bucket_to,
  min(g.period_label), max(g.period_label), count(g.period_label),
  count(*), count(g.magnitude), sum(g.magnitude)::text,
  coalesce(sum(abs(g.magnitude)) * power(10::numeric, max(scale(g.magnitude))) <= {DecimalMantissaMax}, true),
  min(g.as_of_ticks),
  coalesce(bool_or(g.period_to_ticks > g.bucket_to), false),
  coalesce(bool_or(g.previous_to > g.period_from_ticks), false),
  coalesce(bool_or(g.disclosure IS NULL), false),
  {columns}
FROM (
  SELECT b.*, lag(b.period_to_ticks) OVER (PARTITION BY b.metric, b.hierarchy, b.path, b.bucket_from, b.bucket_to ORDER BY b.period_from_ticks, b.period_to_ticks) AS previous_to
  FROM (SELECT v.*, {start} AS bucket_from, {finish} AS bucket_to, {grouped} AS grouped FROM ({visibleAt table bucketColumns filter}) v) b
) g
GROUP BY {grouping}"""

    /// One bucket's group.
    let private bucketGroup =
        "g.metric, g.hierarchy, g.grouped, g.bucket_from, g.bucket_to"

    /// The heads `filter` admits at `@t`, grouped by metric, subject (the
    /// path truncated to `@depth` where `byDepth`) and the bucket
    /// `bucketBounds` names. Per group: the metric, hierarchy, subject path,
    /// bucket start and end; the least and greatest period label and the
    /// count of labels; the head count, the comparable count and the exact
    /// sum; whether every partial sum is a `decimal` without rounding (as
    /// `populationSummary` decides it); the oldest `as_of`; whether a head
    /// straddles the bucket's end, whether two heads of one subject overlap
    /// in it, whether a head has no classification column; and the
    /// contributors' ids and classifications, by period start then content
    /// address.
    let internal bucketRows (table: string) (filter: RowFilter) (bounds: string * string) (byDepth: bool) : string =
        let order = "g.period_from_ticks, g.fact_id COLLATE \"C\""

        bucketed
            table
            filter
            bounds
            byDepth
            $"array_agg(g.fact_id ORDER BY {order}), array_agg(coalesce(g.disclosure, '') ORDER BY {order})"
            bucketGroup

    /// `bucketRows`' groups without their contributors, and beside them one
    /// group per metric and classification. Per bucket, after `bucketRows`'
    /// columns up to the classification flag: the least of its heads' paths in
    /// byte order (which is ordinal order but where a path holds a character
    /// beyond the Basic Multilingual Plane, which UTF-16 orders otherwise) and
    /// whether one does; then, for every group, whether it is a
    /// classification's (`grouping` is 1), the classification and the least
    /// content address among its heads in byte order. A classification's
    /// group counts its heads where a bucket's does.
    let internal bucketClasses (table: string) (filter: RowFilter) (bounds: string * string) (byDepth: bool) : string =
        bucketed
            table
            filter
            bounds
            byDepth
            """min(g.path COLLATE "C"),
  coalesce(bool_or(array_to_string(g.path, '') ~ '[\U00010000-\U0010FFFF]'), false),
  grouping(g.grouped),
  g.disclosure,
  min(g.fact_id COLLATE "C")"""
            $"GROUPING SETS (({bucketGroup}), (g.metric, g.disclosure))"

    /// Every fact written by `@t` that passes `filter` — the full-history
    /// listing (`IncludeSuperseded`). `rowsOf` says how it binds the scope.
    let internal historyAt (table: string) (filter: RowFilter) : string =
        rowsOf table "f.payload, f.fact_id" "f.as_of_ticks <= @t" filter

    /// One fact by content address, from the primary key whatever the
    /// table's statistics say (`scopeOnce`).
    let getById (table: string) =
        $"SELECT payload, fact_id FROM {table} WHERE scope = {scopeOnce} AND fact_id = @fact_id"

    /// The rows of the scope whose `key` is one of the array `@keys`,
    /// projected to `columns`: one probe per element, each a lateral
    /// sub-select the planner may not flatten (`OFFSET 0`), so the keys drive
    /// and each is answered by the index on (scope, key) — the primary key or
    /// the head index — whatever the table's statistics say (`scopeOnce`).
    /// Bound as `scope = @scope`, a scope the statistics had not seen was
    /// costed at a row or so, and every small index that leads with the scope
    /// tied with the primary key: on PostgreSQL 16 the planner took the
    /// smallest and walked the scope once per key (20,000 keys took 50 s at
    /// 20,000 facts). The `= ANY` form before that tested the list as a
    /// filter over the same walk (191,040 rows read to return none, per
    /// batch). A fresh `ANALYZE` hid both.
    let internal probeEach (table: string) (columns: string list) (keys: string) (key: string) (condition: string) =
        let inner = String.concat ", " columns
        let outer = columns |> List.map (fun c -> "x." + c) |> String.concat ", "

        $"SELECT {outer} FROM unnest(@{keys}) AS k(key) CROSS JOIN LATERAL (SELECT {inner} FROM {table} r WHERE r.scope = {scopeOnce} AND r.{key} = k.key{condition} OFFSET 0) x"

    /// Several facts by content address.
    let getByIds (table: string) =
        probeEach table [ "payload"; "fact_id" ] "ids" "fact_id" ""

    /// Which of the given content addresses are stored.
    let existing (table: string) =
        probeEach table [ "fact_id" ] "ids" "fact_id" ""

    /// The current heads of the given lineages.
    let headsOf (table: string) =
        probeEach table [ "payload"; "fact_id" ] "lineages" "lineage_hash" " AND r.is_head"

    /// Every fact of one lineage, from the lineage index whatever the
    /// table's statistics say (`scopeOnce`).
    let lineage (table: string) =
        $"SELECT payload, fact_id FROM {table} WHERE scope = {scopeOnce} AND lineage_hash = @lineage"

    /// Clear the head flag of heads a batch superseded — conditional on
    /// the flag still being set, so a head a concurrent writer already
    /// superseded is not cleared twice (the row count tells the writer it
    /// lost the race). The rows are found by the same per-id probe of the
    /// primary key and updated by their row address; the outer `is_head` is
    /// the condition re-checked against a concurrent writer's version.
    let clearHeads (table: string) =
        let heads = probeEach table [ "ctid" ] "ids" "fact_id" " AND r.is_head"
        $"UPDATE {table} SET is_head = false WHERE ctid = ANY(ARRAY({heads})) AND is_head"

    /// The scope's write lock, shared: every small write holds it, so the
    /// exclusive form below waits for them and they for it. The two-key
    /// advisory form keeps it out of the lineage locks' keyspace.
    let lockScopeShared = "SELECT pg_advisory_xact_lock_shared(888, hashtext(@scope))"

    /// The scope's write lock, exclusive: a batch touching more lineages
    /// than it is sensible to lock one by one serialises against every
    /// other write in the scope instead.
    let lockScopeExclusive = "SELECT pg_advisory_xact_lock(888, hashtext(@scope))"

    /// The lineage locks of a small write, taken in the (sorted) order
    /// given, so two writers never wait on each other in opposite orders.
    let lockLineages =
        "SELECT pg_advisory_xact_lock(hashtextextended(@scope || '|' || l, 0)) FROM unnest(@lineages) AS l"

    // ─── The disclosure-taint index ──────────────────────────────────

    /// Insert nodes `@ids` / `@nodes` (parallel arrays); a node already
    /// stored for an address stands.
    let internal insertTaintNodes (table: string) =
        $"INSERT INTO {table}_taint (scope, fact_id, node) SELECT @scope, t.f, t.n FROM unnest(@ids, @nodes) AS t(f, n) ON CONFLICT (scope, fact_id) DO NOTHING"

    /// The stored facts of the scope with no node: none once the index is
    /// current, every fact before its first read. Each fact's check probes
    /// the node index by (scope, fact) whatever the statistics say
    /// (`scopeOnce`): bound as `@scope`, a scope written since the last
    /// `ANALYZE` was costed at a row or so, and the check read the scope's
    /// every node once per fact (148M index rows, 31 s, at 20,000 facts).
    let internal factsWithoutTaintNode (table: string) =
        $"SELECT f.payload, f.fact_id FROM {table} f WHERE f.scope = @scope AND NOT EXISTS (SELECT 1 FROM {table}_taint t WHERE t.scope = {scopeOnce} AND t.fact_id = f.fact_id)"

    /// Every node of the scope.
    let internal taintNodes (table: string) =
        $"SELECT fact_id, node FROM {table}_taint WHERE scope = @scope"

    /// Insert the edges `@ids` / `@produces` / `@keys` / `@named` (parallel
    /// arrays); one already stored stands.
    let internal insertTaintEdges (table: string) =
        $"INSERT INTO {table}_taint_edge (scope, fact_id, produces, key, named) SELECT @scope, e.f, e.p, e.k, e.n FROM unnest(@ids, @produces, @keys, @named) AS e(f, p, k, n) ON CONFLICT (scope, fact_id, produces, key) DO NOTHING"

    /// Whether the scope's edges are marked complete, and whether it holds a
    /// row whose edges its writer did not record.
    let internal taintScopeState (table: string) =
        $"SELECT EXISTS (SELECT 1 FROM {table}_taint_scope s WHERE s.scope = @scope), EXISTS (SELECT 1 FROM {table} u WHERE u.scope = @scope AND NOT u.taint_indexed)"

    /// Take the right to fill the scope's edges, or answer that another read
    /// is filling them.
    let internal tryLockTaintFill =
        "SELECT pg_try_advisory_xact_lock(888, hashtext('taint|' || @scope))"

    /// Mark the scope's edges complete, and take the mark away.
    let internal markTaintScope (table: string) =
        $"INSERT INTO {table}_taint_scope (scope) VALUES (@scope) ON CONFLICT (scope) DO NOTHING"

    let internal unmarkTaintScope (table: string) =
        $"DELETE FROM {table}_taint_scope WHERE scope = @scope"

    let internal deleteTaintEdges (table: string) =
        $"DELETE FROM {table}_taint_edge WHERE scope = @scope"

    /// The nodes of the rows whose edges their writer did not record.
    let internal unindexedTaintNodes (table: string) =
        $"SELECT u.fact_id, n.node FROM {table} u CROSS JOIN LATERAL (SELECT node FROM {table}_taint WHERE scope = {scopeOnce} AND fact_id = u.fact_id OFFSET 0) n WHERE u.scope = @scope AND NOT u.taint_indexed"

    /// Record that the edges of the facts `@ids` are stored.
    let internal markTaintIndexed (table: string) =
        $"UPDATE {table} SET taint_indexed = true WHERE scope = @scope AND NOT taint_indexed AND fact_id = ANY(@ids)"

    /// The disclosure-taint ancestry of the facts `@ids`, and of the producers
    /// of the versions whose digests are `@keys`: a row per fact reached, with
    /// its node, the digests of the inputs its edges record, and whether it is
    /// `lost`: stored, or the end of an edge, and without a node. A first row
    /// with no fact says that the scope's edges are complete; without it
    /// nothing was walked. One statement, so one snapshot of the marks, the
    /// edges and the nodes.
    ///
    /// Every step is a probe by key whatever the statistics say (`scopeOnce`;
    /// the `OFFSET 0` keeps each inside its own lateral). `lost` is not asked
    /// with `EXISTS`, which may be answered by hashing the whole scope. `UNION`
    /// drops a fact already reached, so a cycle ends.
    let internal taintAncestryOf (table: string) =
        let edges (columns: string) (condition: string) =
            $"SELECT {columns} FROM {table}_taint_edge e WHERE e.scope = {scopeOnce} AND {condition}"

        let inputsOf (columns: string) (factId: string) =
            edges columns $"e.fact_id = {factId} AND NOT e.produces"

        let producersOf (key: string) =
            edges "e.fact_id" $"e.key = {key} AND e.produces"

        $"""WITH RECURSIVE settled AS MATERIALIZED (
    SELECT 1 WHERE EXISTS (SELECT 1 FROM {table}_taint_scope s WHERE s.scope = @scope)
        AND NOT EXISTS (SELECT 1 FROM {table} u WHERE u.scope = @scope AND NOT u.taint_indexed)
), reached(fact_id) AS (
    SELECT a.fact_id FROM settled CROSS JOIN (
        SELECT i.id AS fact_id FROM unnest(@ids) AS i(id)
        UNION ALL
        SELECT p.fact_id FROM unnest(@keys) AS k(key) CROSS JOIN LATERAL ({producersOf "k.key"} OFFSET 0) p
    ) a
    UNION
    SELECT u.fact_id FROM reached r
        CROSS JOIN LATERAL ({inputsOf "e.key, e.named" "r.fact_id"} OFFSET 0) i
        CROSS JOIN LATERAL (SELECT i.named AS fact_id WHERE i.named IS NOT NULL UNION ALL {producersOf "i.key"}) u
)
SELECT NULL::text, NULL::text, NULL::bytea[], false FROM settled
UNION ALL
SELECT r.fact_id, n.node, ARRAY({inputsOf "e.key" "r.fact_id"}), n.node IS NULL AND (
        (SELECT true FROM {table} f WHERE f.scope = {scopeOnce} AND f.fact_id = r.fact_id LIMIT 1) IS NOT NULL
        OR ({edges "true" "e.fact_id = r.fact_id"} LIMIT 1) IS NOT NULL)
    FROM reached r
        LEFT JOIN LATERAL (SELECT t.node FROM {table}_taint t WHERE t.scope = {scopeOnce} AND t.fact_id = r.fact_id OFFSET 0) n ON true"""

    /// Every fact of the scope, whatever its transaction time: the listing
    /// a store without the index table reads per check.
    let internal scopePayloads (table: string) =
        $"SELECT payload, fact_id FROM {table} WHERE scope = @scope"

    /// The binary COPY of the original columns: what a write uses on a table
    /// without the row read's columns, and what the migration stages.
    let copyIn (table: string) =
        $"COPY {table} (scope, fact_id, hierarchy, path, metric, period_from_ticks, period_to_ticks, method_identity, lineage_hash, as_of_ticks, as_of, supersedes, is_head, magnitude, payload) FROM STDIN (FORMAT BINARY)"

    /// The binary COPY every write uses on a table with the row read's columns.
    let copyInWithRowColumns (table: string) =
        $"COPY {table} (scope, fact_id, hierarchy, path, metric, period_from_ticks, period_to_ticks, method_identity, lineage_hash, as_of_ticks, as_of, supersedes, is_head, magnitude, payload, disclosure, period_label) FROM STDIN (FORMAT BINARY)"

    /// The binary COPY of a write that records its facts' disclosure-taint
    /// edges in the same transaction.
    let internal copyInWithTaintIndexed (table: string) =
        $"COPY {table} (scope, fact_id, hierarchy, path, metric, period_from_ticks, period_to_ticks, method_identity, lineage_hash, as_of_ticks, as_of, supersedes, is_head, magnitude, payload, disclosure, period_label, taint_indexed) FROM STDIN (FORMAT BINARY)"

    /// Every statement shape that reads or writes rows, for the scope-
    /// binding check: each one names `@scope` (the COPY, and the inserts of
    /// taint nodes, edges and marks, carry the scope in every row they write
    /// instead).
    let scopeBoundStatements (table: string) : string list = [
        let subject = {
            RowFilter.none with
                Hierarchy = Some "h"
                Path = Some [ "p" ]
        }

        let window = {
            subject with
                Metric = Some "m"
                SpanBounded = true
                Period =
                    Some {
                        From = Instant.ofTicks 0L
                        To = Instant.ofTicks 1L
                        Label = None
                    }
        }

        visibleAt table (memberColumns "f") RowFilter.none
        visibleAt table (memberColumns "f") subject
        historyAt table RowFilter.none
        historyAt table subject
        historyAt table window
        getById table
        getByIds table
        existing table
        headsOf table
        lineage table
        clearHeads table
        factsWithoutTaintNode table
        taintNodes table
        scopePayloads table
        taintScopeState table
        unindexedTaintNodes table
        markTaintIndexed table
        unmarkTaintScope table
        deleteTaintEdges table
        taintAncestryOf table
    ]

/// The one row projection every write uses — the store's own write core
/// and the migration from `BlobFactStore` — so a migrated row
/// and an asserted row are the same bytes for the same fact.
module internal FactRow =

    /// The fact in the specification's encoding (`FactWire`), as
    /// `BlobFactStore` writes it (the `payload` column).
    let serialise (f: Fact) : string =
        match FactWire.writeFact f with
        | Ok text -> text
        | Error refusal -> invalidOp (sprintf "fact %s cannot be written: %s" f.FactId (Refusal.describe refusal))

    /// The fact a `payload` holds: the specification's encoding, or the
    /// legacy saved shape a row written before the store adopted it carries
    /// (`FactStoreCodec.read`). Rows are never rewritten to convert them.
    let deserialise (payload: string) : Fact =
        match FactStoreCodec.read payload with
        | Ok f -> f
        | Error refusal -> invalidOp (Refusal.describe refusal)

    /// The `lineage_hash` column: the fact's lineage digest
    /// (`Fact.lineageDigest`), so the same fact hashes the same on every
    /// machine.
    let lineageHash (f: Fact) = Fact.lineageDigest f

    /// The `lineage_hash` a stored row's payload says it should carry: the
    /// hash of the fact the store reads back, which is what every lineage
    /// lookup the server makes computes. A row whose column differs was
    /// keyed by other arithmetic (a key computed on a machine whose zone
    /// moved its period) and its lineage cannot be found.
    let lineageHashOfPayload (payload: string) = lineageHash (deserialise payload)

    // Every column but the head flag is a projection of the stored payload,
    // so a column can never say something the fact does not; `isHead` is the
    // caller's (the writer knows which fact ends its lineage).
    let private writeColumns
        (importer: NpgsqlBinaryImporter)
        (scopeId: string)
        (f: Fact)
        (isHead: bool)
        (rowColumns: bool)
        =
        let payload = serialise f
        let stored = deserialise payload
        importer.StartRow()
        importer.Write(scopeId, NpgsqlDbType.Text)
        importer.Write(stored.FactId, NpgsqlDbType.Text)
        importer.Write(stored.Subject.Hierarchy, NpgsqlDbType.Text)
        importer.Write(Array.ofList stored.Subject.Path, NpgsqlDbType.Array ||| NpgsqlDbType.Text)
        importer.Write(stored.Metric.Value, NpgsqlDbType.Text)
        importer.Write(stored.Period.From.Ticks, NpgsqlDbType.Bigint)
        importer.Write(stored.Period.To.Ticks, NpgsqlDbType.Bigint)
        importer.Write(Fact.methodIdentity stored.Method, NpgsqlDbType.Text)
        importer.Write(lineageHash stored, NpgsqlDbType.Text)
        importer.Write(stored.AsOf.Ticks, NpgsqlDbType.Bigint)
        importer.Write(DateTime(stored.AsOf.Ticks, DateTimeKind.Utc), NpgsqlDbType.TimestampTz)

        match stored.Supersedes with
        | Some id -> importer.Write(id, NpgsqlDbType.Text)
        | None -> importer.WriteNull()

        importer.Write(isHead, NpgsqlDbType.Boolean)

        match PopulationValue.comparable stored.Value with
        | Some d -> importer.Write(d, NpgsqlDbType.Numeric)
        | None -> importer.WriteNull()

        importer.Write(payload, NpgsqlDbType.Text)

        if rowColumns then
            importer.Write(Disclosure.toString stored.Disclosure, NpgsqlDbType.Text)

            match stored.Period.Label with
            | Some label -> importer.Write(label, NpgsqlDbType.Text)
            | None -> importer.WriteNull()

    /// Write `f` as one row of an open `Sql.copyIn` import.
    let write (importer: NpgsqlBinaryImporter) (scopeId: string) (f: Fact) (isHead: bool) =
        writeColumns importer scopeId f isHead false

    /// Write `f` as one row of an open `Sql.copyInWithRowColumns` import.
    let writeWithRowColumns (importer: NpgsqlBinaryImporter) (scopeId: string) (f: Fact) (isHead: bool) =
        writeColumns importer scopeId f isHead true

    /// Write `f` as one row of an open `Sql.copyInWithTaintIndexed` import.
    let writeWithTaintIndexed (importer: NpgsqlBinaryImporter) (scopeId: string) (f: Fact) (isHead: bool) =
        writeColumns importer scopeId f isHead true
        importer.Write(true, NpgsqlDbType.Boolean)

/// One edge of a fact's disclosure-taint node: an input it was derived from,
/// or a data-object version it produced.
type internal TaintEdge = {
    FactId: string
    Produces: bool
    Key: byte[]
    /// The fact an input names outright.
    Named: string option
}

module internal TaintEdge =

    /// What an input and a produced version meet by.
    let key (version: string) : byte[] =
        Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes version)

    /// `factId` as a `text` column can hold it: a lone surrogate replaced, as
    /// it is in the node's JSON, and nothing for one with a NUL, under which no
    /// fact can be stored.
    let storable (factId: string) : string option =
        if factId.Contains '\000' then
            None
        else
            Some(Encoding.UTF8.GetString(Encoding.UTF8.GetBytes factId))

    /// The digests of `versions`, each once, to compare with stored ones.
    let digests (versions: string list) : Set<string> =
        versions |> List.map (key >> Convert.ToHexString) |> Set.ofList

    /// The edges of `node`, each once.
    let ofNode (factId: string, node: DisclosureTaintNode) : TaintEdge list =
        let edge (produces: bool) (named: string -> string option) (version: string) = {
            FactId = factId
            Produces = produces
            Key = key version
            Named = named version
        }

        List.map (edge false (FactInput.tryFactId >> Option.bind storable)) node.Inputs
        @ List.map (edge true (fun _ -> None)) node.Produces
        |> List.distinctBy (fun e -> e.Produces, Convert.ToHexString e.Key)

// ─── First use, the boot preflight and readiness ─────────────────────
//
// Both stores follow one rule. Building a store opens no connection, so an
// application composed on it is hosted with no database in reach. What a
// deployment without its database is told, it is told at start: the compose
// step registers a preflight that asks the database what first use will need
// of it and refuses the start by the store's name, and a readiness check that
// asks the same while the host runs. Neither changes the schema; first use
// does, under `AutoMigrate`.

/// What names one of the stores, and its statements, to an operator.
type internal StoreIdentity = {
    /// The store's type, which leads each of its messages.
    Store: string
    /// The preflight's name, before the table's.
    Preflight: string
    /// The readiness check's name.
    Readiness: string
    /// Where an operator finds the store's DDL.
    Ddl: string
}

module internal StoreIdentity =

    let observed: StoreIdentity = {
        Store = "PostgresFactStore"
        Preflight = "postgres-fact-store"
        Readiness = "fact_store:postgres"
        Ddl = "the DDL in the companion README"
    }

    let modelled: StoreIdentity = {
        Store = "PostgresModelledFactStore"
        Preflight = "postgres-modelled-fact-store"
        Readiness = "modelled_fact_store:postgres"
        Ddl = "ModelledFactSql.migration (also in the companion README)"
    }

/// What a store asks of its database outside its reads and writes.
module internal StoreDatabase =

    let private refuse (reason: string) =
        raise (FactStoreFault(FactStoreError.StorageFault("first use", reason)))

    /// The answer a first use needs, or its failure raised as the store's
    /// `StorageFault`.
    let orRefuse (answer: Result<'T, string>) : 'T =
        match answer with
        | Ok value -> value
        | Error reason -> refuse reason

    /// Whether `table` exists.
    let tableExists (dataSource: NpgsqlDataSource) (table: string) : Async<bool> = async {
        let! cancel = Async.CancellationToken
        use cmd = dataSource.CreateCommand Sql.tableRegclass
        cmd.Parameters.AddWithValue("table", table) |> ignore
        let! found = cmd.ExecuteScalarAsync cancel |> Async.AwaitTask
        return not (isNull found || found = box DBNull.Value)
    }

    /// Whether the database answers and, under `VerifyOnly`, holds `table`;
    /// `Error` names the store and what to do.
    let ask
        (identity: StoreIdentity)
        (mode: PostgresFactSchemaMode)
        (table: string)
        (dataSource: NpgsqlDataSource)
        : Async<Result<unit, string>> =
        async {
            try
                let! cancel = Async.CancellationToken
                use cmd = dataSource.CreateCommand "SELECT 1"
                let! _ = cmd.ExecuteScalarAsync cancel |> Async.AwaitTask

                let! usable =
                    match mode with
                    | AutoMigrate -> async.Return true
                    | VerifyOnly -> tableExists dataSource table

                if usable then
                    return Ok()
                else
                    return
                        Error(
                            sprintf
                                "[%s] Table '%s' does not exist and SchemaMode = VerifyOnly. Provision it with %s, or set TOOLUP_FACT_STORE_SCHEMA=auto-migrate (or compose with SchemaMode = AutoMigrate) for a role that may change the schema."
                                identity.Store
                                table
                                identity.Ddl
                        )
            with ex ->
                return
                    Error(
                        sprintf
                            "[%s] Cannot reach the configured PostgreSQL database: %s. Check the connection string, network reachability and credentials."
                            identity.Store
                            ((PostgresSignIn.describe ex).TrimEnd '.')
                    )
        }

    /// Issue `statements` in order, the first that fails refused by name.
    let migrate (identity: StoreIdentity) (dataSource: NpgsqlDataSource) (statements: string list) : Async<unit> = async {
        for statement in statements do
            try
                use cmd = Sql.schemaCommand dataSource statement
                let! _ = cmd.ExecuteNonQueryAsync() |> Async.AwaitTask
                ()
            with ex ->
                refuse (
                    sprintf
                        "[%s] Schema migration failed on `%s`: %s. Grant this role DDL rights on the target schema, or provision it out of band with %s and set TOOLUP_FACT_STORE_SCHEMA=verify-only (or compose with SchemaMode = VerifyOnly)."
                        identity.Store
                        (statement.Split '\n' |> Array.head)
                        (PostgresSignIn.describe ex)
                        identity.Ddl
                )
    }

/// What `prepare` finds, found once: concurrent first callers share one
/// attempt, a success is kept for the store's life, and a failure is not, so
/// the next caller tries again. An attempt runs under no caller's
/// cancellation, so one caller giving up fails nobody else's call.
type internal FirstUse<'T>(prepare: unit -> Async<'T>) =
    let gate = obj ()
    let mutable attempt: Task<Result<'T, FactStoreError>> = null

    let failure () =
        if isNull attempt || not attempt.IsCompleted then
            None
        else
            match attempt.Result with
            | Ok _ -> None
            | Error why -> Some why

    /// What `prepare` found, or its failure raised as `FactStoreFault`.
    member _.Get() : Async<'T> = async {
        let current =
            lock gate (fun () ->
                if isNull attempt || (failure ()).IsSome then
                    attempt <-
                        Async.StartAsTask(
                            FactStoreResult.ofRead "first use" (prepare ()),
                            cancellationToken = CancellationToken.None
                        )

                attempt)

        let! found = Async.AwaitTask current
        return FactStoreResult.orRaise found
    }

    /// Why the last attempt failed; `None` before the first, while one runs
    /// and after a success.
    member _.Failure: FactStoreError option = lock gate failure

/// Refuses the start, by the store's name, when its database does not answer
/// `ask`. It stands down when another store was composed in its place.
type internal StorePreflight
    (identity: StoreIdentity, table: string, served: unit -> bool, ask: unit -> Async<Result<unit, string>>) =

    member _.Identity = identity

    interface ConfigValidation.IConfigValidator with
        member _.Name = sprintf "%s (%s)" identity.Preflight table

        // The whole preflight budget: a database slow to accept its first
        // connection is not a missing one.
        member _.Timeout = ConfigValidatorAggregator.aggregatorBudget

        member _.Validate() = async {
            if not (served ()) then
                return ConfigValidation.ValidationResult.Ok
            else
                match! ask () with
                | Ok() -> return ConfigValidation.ValidationResult.Ok
                | Error why -> return ConfigValidation.ValidationResult.Error why
        }

/// Registration of a store's preflight and readiness check, and what the
/// check answers.
module internal StoreStart =

    /// A store's readiness: `Unhealthy` while the database does not answer
    /// `ask`, and `Degraded`, which keeps the host in service, while it
    /// answers and the store's last first use failed. A host taken out of
    /// service would never make the use that clears it.
    let readiness (ask: Async<Result<unit, string>>) (failure: unit -> FactStoreError option) = async {
        match! ask with
        | Error why -> return HealthChecks.Unhealthy why
        | Ok() ->
            match failure () with
            | Some why -> return HealthChecks.Degraded(FactStoreError.describe why + " The next use tries again.")
            | None -> return HealthChecks.Healthy
    }

    /// Register both for the store last registered as `'Service`, whose
    /// readiness `ready` reads from the composed `'Holder`, resolved after the
    /// service itself. Composed again, the later preflight replaces the
    /// earlier, and the one readiness check asks the store the provider
    /// resolves.
    let register<'Service, 'Holder>
        (identity: StoreIdentity)
        (table: string)
        (ask: unit -> Async<Result<unit, string>>)
        (ready: 'Holder -> Async<HealthChecks.HealthResult>)
        (services: IServiceCollection)
        : IServiceCollection =
        let registered () =
            services
            |> Seq.filter (fun d -> d.ServiceType = typeof<'Service> && not d.IsKeyedService)
            |> List.ofSeq

        let own = List.last (registered ())

        // A decorator leaves the registration it wraps in the collection. A
        // replacement removes it, or registers an instance after it.
        let served () =
            let now = registered ()

            now |> List.exists (fun d -> obj.ReferenceEquals(d, own))
            && isNull (List.last now).ImplementationInstance

        let earlier =
            services
            |> Seq.filter (fun d ->
                not d.IsKeyedService
                && (match d.ImplementationInstance with
                    | :? StorePreflight as preflight -> preflight.Identity = identity
                    | _ -> false))
            |> List.ofSeq

        for preflight in earlier do
            services.Remove preflight |> ignore

        if List.isEmpty earlier then
            services.AddSingleton<HealthChecks.IHealthCheck>(
                Func<IServiceProvider, HealthChecks.IHealthCheck>(fun sp ->
                    let holder =
                        lazy
                            (sp.GetRequiredService<'Service>() |> ignore
                             sp.GetRequiredService<'Holder>())

                    { new HealthChecks.IHealthCheck with
                        member _.Name = identity.Readiness
                        member _.Kind = HealthChecks.Readiness
                        member _.Timeout = HealthChecks.IHealthCheck.defaultTimeout
                        member _.Check() = async { return! ready holder.Value }
                    })
            )
            |> ignore

        services.AddSingleton<ConfigValidation.IConfigValidator>(
            StorePreflight(identity, table, served, ask) :> ConfigValidation.IConfigValidator
        )

/// What first use finds of the fact table's schema.
type internal FactTableShape = {
    /// Whether the period bound's index is present and valid: without it the
    /// bound would scan the table for the longest period.
    SpanBounded: bool
    /// Whether the row read's columns are present: without them a write
    /// cannot fill them.
    RowColumns: bool
    /// Whether the disclosure-taint table is present.
    TaintTable: bool
    /// Whether the disclosure-taint edges can be written and walked: without
    /// them a check reads the scope's whole index.
    TaintEdges: bool
}

/// A lost race inside a write transaction — retried, never reported.
exception internal LostWriteRace of string

/// The PostgreSQL-backed `IFactStore`. Construct through
/// `PostgresFactStore.create` / `createWithDataSource`, which validate the
/// options and open no connection: the first use reconciles the schema.
type PostgresFactStore
    internal
    (
        dataSource: NpgsqlDataSource,
        options: PostgresFactStoreOptions,
        events: IEventStore,
        registry: Grounding.IMetricRegistry option,
        clock: unit -> DateTime,
        ownsDataSource: bool,
        firstUse: FirstUse<FactTableShape>
    ) =

    // A write touching at most this many lineages locks each one; a larger
    // batch locks the scope instead (advisory locks share one server-wide
    // table, so a population-scale batch must not take one per lineage).
    static let lineageLockLimit = 64

    let table = options.Table

    // What every payload read selects: the payload, then the row's id.
    static let payloadColumns = "f.payload, f.fact_id"

    // A row as the fact its payload holds, or the fault naming the row's id
    // when the payload does not read as its own fact (`FactIdMigrationRead.fault`)
    // or is a fact other than the row's (`FactIntegrity.heldUnder`).
    let factsDecoded: int64[] = Array.zeroCreate 1

    let readRow (payload: string) (factId: string) : Fact =
        Threading.Interlocked.Increment(&factsDecoded[0]) |> ignore

        match FactStoreCodec.read payload with
        | Ok f ->
            match FactIntegrity.heldUnder factId f with
            | Ok held -> held
            | Error misplaced -> raise (FactStoreFault misplaced)
        | Error found -> raise (FactStoreFault(FactIdMigrationRead.fault "read" factId payload found))

    let lineageHashOf (subject: SubjectRef) (metric: MetricRef) (period: TemporalExtent) (method: MethodRef) =
        FactLineage.digestOf subject metric period method

    let command (sql: string) (conn: NpgsqlConnection) (tx: NpgsqlTransaction) : NpgsqlCommand =
        let cmd = new NpgsqlCommand(sql, conn, tx)

        if options.CommandTimeoutSeconds > 0 then
            cmd.CommandTimeout <- options.CommandTimeoutSeconds

        cmd

    let addText (cmd: NpgsqlCommand) (name: string) (value: string) =
        cmd.Parameters.Add(NpgsqlParameter(name, NpgsqlDbType.Text, Value = value))
        |> ignore

    let addTextArray (cmd: NpgsqlCommand) (name: string) (values: string seq) =
        cmd.Parameters.Add(NpgsqlParameter(name, NpgsqlDbType.Array ||| NpgsqlDbType.Text, Value = Array.ofSeq values))
        |> ignore

    let addBigint (cmd: NpgsqlCommand) (name: string) (value: int64) =
        cmd.Parameters.Add(NpgsqlParameter(name, NpgsqlDbType.Bigint, Value = value))
        |> ignore

    let addInt (cmd: NpgsqlCommand) (name: string) (value: int) =
        cmd.Parameters.Add(NpgsqlParameter(name, NpgsqlDbType.Integer, Value = value))
        |> ignore

    let addNumeric (cmd: NpgsqlCommand) (name: string) (value: decimal) =
        cmd.Parameters.Add(NpgsqlParameter(name, NpgsqlDbType.Numeric, Value = value))
        |> ignore

    let bindFilter (cmd: NpgsqlCommand) (filter: RowFilter) =
        filter.Hierarchy |> Option.iter (addText cmd "hierarchy")
        filter.Path |> Option.iter (addTextArray cmd "path")
        filter.Level |> Option.iter (addInt cmd "level")

        match filter.PathPrefix with
        | Some(_ :: _ as prefix) ->
            addInt cmd "prefix_len" (List.length prefix)
            addTextArray cmd "prefix" prefix
        | _ -> ()

        let bindBranches (name: string) (branches: string list list) =
            branches
            |> List.iteri (fun i branch ->
                if not (List.isEmpty branch) then
                    addInt cmd $"{name}{i}_len" (List.length branch)
                    addTextArray cmd $"{name}{i}" branch)

        filter.PathAnyOf |> Option.iter (bindBranches "any_path")
        filter.PathExclude |> Option.iter (bindBranches "excluded_path")

        match filter.Metric, filter.MetricAnyOf with
        | Some metric, _ -> addText cmd "metric" metric
        | None, Some metrics -> addTextArray cmd "metrics" metrics
        | None, None -> ()

        filter.Period
        |> Option.iter (fun p ->
            addBigint cmd "period_from" p.From.Ticks
            addBigint cmd "period_to" p.To.Ticks)

        filter.MethodIdentity |> Option.iter (addText cmd "method")

        match filter.Threshold with
        | Some(AtLeast low) -> addNumeric cmd "t_low" low
        | Some(AtMost high) -> addNumeric cmd "t_high" high
        | Some(Between(low, high)) ->
            addNumeric cmd "t_low" low
            addNumeric cmd "t_high" high
        | None -> ()

    // Every connection this store issues a statement on: opened once first
    // use has reconciled the schema.
    let connect () : Async<NpgsqlConnection> = async {
        let! _ = firstUse.Get()
        return! PostgresSignIn.openConnection dataSource
    }

    // One read-only round trip on a pooled connection.
    let withConnection (work: NpgsqlConnection -> Async<'T>) : Async<'T> = async {
        use! conn = connect ()
        return! work conn
    }

    let readPayloads (cmd: NpgsqlCommand) : Async<Fact list> = async {
        use! reader = cmd.ExecuteReaderAsync() |> Async.AwaitTask
        let facts = ResizeArray<Fact>()

        let rec loop () = async {
            let! more = reader.ReadAsync() |> Async.AwaitTask

            if more then
                facts.Add(readRow (reader.GetString 0) (reader.GetString 1))
                return! loop ()
        }

        do! loop ()
        return List.ofSeq facts
    }

    let queryPayloads (sql: string) (bind: NpgsqlCommand -> unit) : Async<Fact list> =
        withConnection (fun conn -> async {
            use cmd = command sql conn null
            bind cmd
            return! readPayloads cmd
        })

    let utc (ticks: int64) = DateTime(ticks, DateTimeKind.Utc)

    // `numeric` crosses the wire as text and is parsed invariantly, so the
    // decimal keeps the scale it was written with (1.0 stays 1.0).
    let parseDecimal (text: string) =
        Decimal.Parse(text, NumberStyles.Number, CultureInfo.InvariantCulture)

    // Every member row a reader holds, in the `Sql.memberColumns` order.
    let readMemberRows (cmd: NpgsqlCommand) : Async<PopulationMember list> = async {
        use! reader = cmd.ExecuteReaderAsync() |> Async.AwaitTask
        let members = ResizeArray<PopulationMember>()

        let rec loop () = async {
            let! more = reader.ReadAsync() |> Async.AwaitTask

            if more then
                let magnitude =
                    if reader.IsDBNull 3 then
                        None
                    else
                        Some(parseDecimal (reader.GetString 3))

                members.Add {
                    FactId = reader.GetString 0
                    Subject = {
                        Hierarchy = reader.GetString 1
                        Path = reader.GetFieldValue<string[]> 2 |> List.ofArray
                    }
                    Magnitude = magnitude
                    PeriodFrom = utc (reader.GetInt64 4)
                    PeriodTo = utc (reader.GetInt64 5)
                    AsOf = utc (reader.GetInt64 6)
                    MethodIdentity = reader.GetString 7
                }

                return! loop ()
        }

        do! loop ()
        return List.ofSeq members
    }

    let readMembers (sql: string) (bind: NpgsqlCommand -> unit) : Async<PopulationMember list> =
        withConnection (fun conn -> async {
            use cmd = command sql conn null
            bind cmd
            return! readMemberRows cmd
        })

    let bindVisible (scopeId: string) (t: DateTime) (filter: RowFilter) (cmd: NpgsqlCommand) =
        addText cmd "scope" scopeId
        addBigint cmd "t" t.Ticks
        bindFilter cmd filter

    // ─── Point reads ──────────────────────────────────────────────────

    // The canonical selection is `FactCompetition`'s (Facts.Core) — the one
    // definition `BlobFactStore` reads too.
    let selectCanonical (heads: Fact list) : Fact list =
        FactCompetition.selectCanonical registry heads

    // A named subject is the narrowest subject clause, so it fills the
    // filter; a subject branch fills it only alone. A query
    // naming both is answered here only when the subject lies in the branch
    // (`runQuery` answers nothing otherwise), so the branch adds nothing.
    let pointFilter (shape: FactTableShape) (query: FactQuery) : RowFilter =
        let subjectClauses =
            match query.Subject, query.SubjectBranch with
            | Some subject, _ -> {
                RowFilter.none with
                    Hierarchy = Some subject.Hierarchy
                    Path = Some subject.Path
              }
            | None, Some branch -> {
                RowFilter.none with
                    Hierarchy = Some branch.Hierarchy
                    Level = branch.Level
                    PathPrefix = branch.PathPrefix
              }
            | None, None -> RowFilter.none

        {
            subjectClauses with
                Metric = query.Metric |> Option.map _.Value
                Period = query.PeriodOverlaps
                SpanBounded = shape.SpanBounded
        }

    let byContentAddress (facts: Fact list) =
        facts |> List.sortWith (fun a b -> String.CompareOrdinal(a.FactId, b.FactId))

    // The shared query pipeline, keyed: the heads visible at `t` within
    // the competition scope (subject / metric / period — never the method,
    // so the competition indicator sees every competitor), then the
    // listing — the history when asked, the named method's heads, or the
    // canonical selection.
    let runFiltered (scopeId: string) (query: FactQuery) : Async<Fact list * Fact list> = async {
        let! shape = firstUse.Get()
        let t = query.AsOf |> Option.defaultValue (clock().ToUniversalTime())
        let filter = pointFilter shape query

        let! heads = queryPayloads (Sql.visibleAt table payloadColumns filter) (bindVisible scopeId t filter)
        let heads = byContentAddress heads

        let! listing =
            if query.IncludeSuperseded then
                let historyFilter = {
                    filter with
                        MethodIdentity = query.Method |> Option.map Fact.methodIdentity
                }

                async {
                    let! history =
                        queryPayloads (Sql.historyAt table historyFilter) (bindVisible scopeId t historyFilter)

                    return byContentAddress history
                }
            else
                match query.Method with
                | Some m ->
                    let identity = Fact.methodIdentity m

                    async { return heads |> List.filter (fun f -> Fact.methodIdentity f.Method = identity) }
                | None -> async { return selectCanonical heads }

        return
            heads,
            listing
            |> List.sortBy (fun f -> f.Subject.Hierarchy, f.Metric.Value, f.Period.From)
    }

    // A query naming a subject outside its own branch matches nothing;
    // every other query is one filtered read.
    let runQuery (scopeId: string) (query: FactQuery) : Async<Fact list * Fact list> =
        match query.Subject with
        | Some subject when not (FactQuery.admitsSubject query subject) -> async.Return([], [])
        | _ -> runFiltered scopeId query

    // ─── The series read answered from columns ────────────────────────

    // The table's shape when it holds the row columns. `None` declines a row
    // read, as a fault met reading does, and the caller reads facts.
    let rowShape () : Async<FactTableShape option> = async {
        try
            let! shape = firstUse.Get()
            return if shape.RowColumns then Some shape else None
        with FactStoreFault _ ->
            return None
    }

    // Every row a series-row reader holds, in the `Sql.seriesRowColumns`
    // order, with its metric: from its columns, or, where the payload came
    // back, from the fact it holds.
    let readSeriesRows (cmd: NpgsqlCommand) : Async<(string * FactSurfaceRow) list> = async {
        use! reader = cmd.ExecuteReaderAsync() |> Async.AwaitTask
        let rows = ResizeArray<string * FactSurfaceRow>()

        let rec loop () = async {
            let! more = reader.ReadAsync() |> Async.AwaitTask

            if more then
                let row =
                    if reader.IsDBNull 10 then
                        let magnitude = parseDecimal (reader.GetString 3)

                        {
                            Member = {
                                FactId = reader.GetString 0
                                Subject = {
                                    Hierarchy = reader.GetString 1
                                    Path = reader.GetFieldValue<string[]> 2 |> List.ofArray
                                }
                                Magnitude = Some magnitude
                                PeriodFrom = utc (reader.GetInt64 4)
                                PeriodTo = utc (reader.GetInt64 5)
                                AsOf = utc (reader.GetInt64 6)
                                MethodIdentity = reader.GetString 7
                            }
                            Disclosure = reader.GetString 8
                            Label = if reader.IsDBNull 9 then None else Some(reader.GetString 9)
                            Value = Scalar(DecimalText.ofDecimal magnitude)
                        }
                    else
                        FactSurfaceRow.ofFact (readRow (reader.GetString 10) (reader.GetString 0))

                rows.Add((reader.GetString 11, row))

                return! loop ()
        }

        do! loop ()
        return List.ofSeq rows
    }

    // `Query`'s answer, as rows, to a one-method query with no subject and no
    // superseded facts, for each of `metrics`: one statement over the same
    // visible heads at the same instant, the method and the metrics pushed
    // down rather than filtered after, each metric's rows in `Query`'s order
    // (content address, then hierarchy and period start). Any other query, a
    // table without the row columns, and a fault met reading, answer `None`,
    // and the caller reads facts.
    let querySliceRows
        (scopeId: string)
        (query: FactQuery)
        (metrics: MetricRef list)
        : Async<(MetricRef * FactSurfaceRow list) list option> =
        async {
            let! shape = rowShape ()

            match shape, query.Subject, query.Method, metrics with
            | Some shape, None, Some method, _ :: _ when not query.IncludeSuperseded ->
                try
                    let t = query.AsOf |> Option.defaultValue (clock().ToUniversalTime())

                    // One metric is the one-metric statement, unchanged.
                    let one, several =
                        match metrics |> List.map _.Value |> List.distinct with
                        | [ metric ] -> Some metric, None
                        | distinct -> None, Some distinct

                    let filter = {
                        pointFilter shape query with
                            Metric = one
                            MetricAnyOf = several
                            MethodIdentity = Some(Fact.methodIdentity method)
                    }

                    let! rows =
                        withConnection (fun conn -> async {
                            use cmd = command (Sql.visibleAt table Sql.seriesRowColumns filter) conn null
                            bindVisible scopeId t filter cmd
                            return! readSeriesRows cmd
                        })

                    let byMetric =
                        rows
                        |> List.groupBy fst
                        |> List.map (fun (metric, group) -> metric, List.map snd group)
                        |> Map.ofList

                    return
                        metrics
                        |> List.map (fun metric ->
                            metric,
                            byMetric
                            |> Map.tryFind metric.Value
                            |> Option.defaultValue []
                            |> List.sortWith (fun a b -> String.CompareOrdinal(a.Member.FactId, b.Member.FactId))
                            |> List.sortBy (fun r -> r.Member.Subject.Hierarchy, r.Member.PeriodFrom))
                        |> Some
                with _ ->
                    return None
            | _ -> return None
        }

    // The one-metric case of `querySliceRows`, which is the same statement.
    let querySeriesRows (scopeId: string) (query: FactQuery) : Async<FactSurfaceRow list option> = async {
        match query.Metric with
        | Some metric ->
            let! groups = querySliceRows scopeId query [ metric ]
            return groups |> Option.map (List.exactlyOne >> snd)
        | None -> return None
    }

    // ─── The bucketed row read ────────────────────────────────────────

    // Whether the registry declares `metric` additive, the declaration a
    // grouping that sums its heads needs.
    let declaredAdditive (metric: MetricRef) : bool =
        match
            registry
            |> Option.bind (fun r -> r.TryGetMetric metric.Value)
            |> Option.bind _.RollUp
        with
        | Some(Additive _) -> true
        | _ -> false

    // The bucket on a bucketed reader's current row, with its metric: its
    // sum the exact sum of the heads that hold a number when `summed heads
    // numbered` says the caller reads it, and `None` otherwise. `None` for
    // the whole bucket when the store cannot answer it exactly. `First` is
    // the bucket's own subject, which `readBucketClasses` replaces.
    let bucketTotalOf
        (grain: string)
        (summed: int64 -> int64 -> bool)
        (reader: Data.Common.DbDataReader)
        : (string * FactBucketTotal) option =
        let heads = reader.GetInt64 8
        let comparable = reader.GetInt64 9
        let labels = reader.GetInt64 7
        let read = summed heads comparable

        let label =
            if grain <> FactPeriodGrain.Native then
                Ok(FactPeriodGrain.label grain (utc (reader.GetInt64 3)))
            elif labels = 0L then
                Ok None
            elif labels = heads && reader.GetString 5 = reader.GetString 6 then
                Ok(Some(reader.GetString 5))
            else
                Error()

        match label with
        | Ok label when
            not (reader.GetBoolean 13)
            && not (reader.GetBoolean 14)
            && not (reader.GetBoolean 15)
            && (reader.GetBoolean 11 || not read)
            ->
            let subject = {
                Hierarchy = reader.GetString 1
                Path = reader.GetFieldValue<string[]> 2 |> List.ofArray
            }

            Some(
                reader.GetString 0,
                {
                    Subject = subject
                    First = subject
                    PeriodFrom = utc (reader.GetInt64 3)
                    PeriodTo = utc (reader.GetInt64 4)
                    Label = label
                    Sum =
                        if read then
                            Some(parseDecimal (reader.GetString 10))
                        else
                            None
                    Heads = int heads
                    Numbered = int comparable
                    AsOf = utc (reader.GetInt64 12)
                }
            )
        | _ -> None

    // Every row a bucketed reader holds, each read by `rowOf`; `None` as soon
    // as one is a row the store cannot answer exactly.
    let readBucketed (rowOf: Data.Common.DbDataReader -> 'T option) (cmd: NpgsqlCommand) : Async<'T list option> = async {
        use! reader = cmd.ExecuteReaderAsync() |> Async.AwaitTask
        let rows = ResizeArray<'T>()

        let rec loop () = async {
            let! more = reader.ReadAsync() |> Async.AwaitTask

            if not more then
                return true
            else
                match rowOf reader with
                | Some row ->
                    rows.Add row
                    return! loop ()
                | None -> return false
        }

        let! answered = loop ()
        return if answered then Some(List.ofSeq rows) else None
    }

    // Every bucket a bucketed reader holds, with its metric and contributors.
    let readBucketRows (grain: string) : NpgsqlCommand -> Async<(string * FactBucketRow) list option> =
        readBucketed (fun reader ->
            bucketTotalOf grain (=) reader
            |> Option.map (fun (metric, total) ->
                let ids = reader.GetFieldValue<string[]> 16
                let classifications = reader.GetFieldValue<string[]> 17

                metric,
                {
                    Subject = total.Subject
                    PeriodFrom = total.PeriodFrom
                    PeriodTo = total.PeriodTo
                    Label = total.Label
                    Sum = total.Sum
                    AsOf = total.AsOf
                    Contributors =
                        Array.map2
                            (fun factId disclosure -> {
                                FactId = factId
                                Disclosure = disclosure
                            })
                            ids
                            classifications
                        |> List.ofArray
                }))

    // Every group a grouped read by classification holds, with its metric: a
    // bucket, with the least of its heads' subjects, or a classification, with
    // its representative and count. A classification the store holds no
    // column for, and a path its byte order may misplace, are declines.
    let readBucketClasses
        (grain: string)
        : NpgsqlCommand -> Async<(string * Choice<FactBucketTotal, FactBucketClass>) list option> =
        readBucketed (fun reader ->
            if reader.GetInt32 18 = 1 then
                if reader.IsDBNull 19 then
                    None
                else
                    Some(
                        reader.GetString 0,
                        Choice2Of2 {
                            Disclosure = reader.GetString 19
                            Representative = reader.GetString 20
                            Count = int (reader.GetInt64 8)
                        }
                    )
            elif reader.GetBoolean 17 then
                None
            else
                bucketTotalOf grain (fun _ numbered -> numbered > 0L) reader
                |> Option.map (fun (metric, total) ->
                    metric,
                    Choice1Of2 {
                        total with
                            First = {
                                total.Subject with
                                    Path = reader.GetFieldValue<string[]> 16 |> List.ofArray
                            }
                    }))

    // One grouped statement over `IFactSliceRowRead`'s heads for each of
    // `metrics`, summed into the buckets of `grouping` over the same visible
    // heads at the same instant: `statement` is its SQL, `read` its reader.
    // Any query the row read declines, a grain not offered, a grouping that
    // sums a metric not declared additive and a fault met reading answer
    // `None`.
    let queryBucketed
        (scopeId: string)
        (query: FactQuery)
        (metrics: MetricRef list)
        (grouping: FactBucketGrouping)
        (statement: string -> RowFilter -> string * string -> bool -> string)
        (read: NpgsqlCommand -> Async<'T list option>)
        : Async<'T list option> =
        async {
            let! shape = rowShape ()

            match shape, query.Subject, query.Method, metrics, Sql.bucketBounds grouping.Grain "v" with
            | Some shape, None, Some method, _ :: _, Some bounds when
                not query.IncludeSuperseded
                && (not (FactBucketGrouping.sums grouping) || List.forall declaredAdditive metrics)
                ->
                try
                    let t = query.AsOf |> Option.defaultValue (clock().ToUniversalTime())
                    let distinct = metrics |> List.map _.Value |> List.distinct

                    let filter = {
                        pointFilter shape query with
                            Metric = None
                            MetricAnyOf = Some distinct
                            MethodIdentity = Some(Fact.methodIdentity method)
                    }

                    return!
                        withConnection (fun conn -> async {
                            use cmd =
                                command (statement table filter bounds grouping.SubjectDepth.IsSome) conn null

                            bindVisible scopeId t filter cmd
                            grouping.SubjectDepth |> Option.iter (addInt cmd "depth")
                            return! read cmd
                        })
                with _ ->
                    return None
            | _ -> return None
        }

    // `IFactSliceRowRead`'s heads for each of `metrics`, summed into the
    // buckets of `grouping` (`queryBucketed`), a bucket the store cannot
    // answer exactly answering `None`.
    let queryBucketRows
        (scopeId: string)
        (query: FactQuery)
        (metrics: MetricRef list)
        (grouping: FactBucketGrouping)
        : Async<(MetricRef * FactBucketRow list) list option> =
        async {
            let! rows = queryBucketed scopeId query metrics grouping Sql.bucketRows (readBucketRows grouping.Grain)

            return
                rows
                |> Option.map (fun rows ->
                    let byMetric = rows |> List.groupBy fst |> Map.ofList

                    metrics
                    |> List.map (fun metric ->
                        metric,
                        byMetric
                        |> Map.tryFind metric.Value
                        |> Option.defaultValue []
                        |> List.map snd
                        |> List.sortBy (fun r -> r.Subject.Path, r.PeriodFrom)))
        }

    // `queryBucketRows`' buckets without their contributors, and each
    // metric's classifications beside them, from one statement.
    let queryBucketClasses
        (scopeId: string)
        (query: FactQuery)
        (metrics: MetricRef list)
        (grouping: FactBucketGrouping)
        : Async<FactBucketClassGroup list option> =
        async {
            let! rows =
                queryBucketed scopeId query metrics grouping Sql.bucketClasses (readBucketClasses grouping.Grain)

            return
                rows
                |> Option.map (fun rows ->
                    let byMetric = rows |> List.groupBy fst |> Map.ofList

                    metrics
                    |> List.map (fun metric ->
                        let groups =
                            byMetric |> Map.tryFind metric.Value |> Option.defaultValue [] |> List.map snd

                        {
                            Metric = metric
                            Buckets =
                                groups
                                |> List.choose (function
                                    | Choice1Of2 bucket -> Some bucket
                                    | Choice2Of2 _ -> None)
                                |> List.sortBy (fun b -> b.Subject.Path, b.PeriodFrom)
                            Classes =
                                groups
                                |> List.choose (function
                                    | Choice2Of2 c -> Some c
                                    | Choice1Of2 _ -> None)
                                |> List.sortWith (fun a b -> String.CompareOrdinal(a.Disclosure, b.Disclosure))
                        }))
        }

    // ─── Population read ──────────────────────────────────────────────

    let stalenessOf (metricDef: MetricDefinition option) =
        metricDef |> Option.map _.Staleness |> Option.defaultValue UntilSuperseded

    // The population's row filter; the threshold only when the caller
    // has shown no canonical selection can run before it.
    let populationFilter (shape: FactTableShape) (query: PopulationQuery) (withThreshold: bool) : RowFilter = {
        RowFilter.none with
            Hierarchy = Some query.Hierarchy
            Level = query.Level
            PathPrefix = query.PathPrefix
            PathAnyOf = query.PathAnyOf
            PathExclude = query.PathExclude
            Metric = Some query.Metric.Value
            Period = query.PeriodOverlaps
            MethodIdentity =
                match query.Methods with
                | OneMethod m -> Some(Fact.methodIdentity m)
                | _ -> None
            Threshold = if withThreshold then query.Threshold else None
            SpanBounded = shape.SpanBounded
    }

    // The transaction-time floor a fact must reach to be FRESH at `t` —
    // `Freshness.deriveAt` over a current head, restated as a comparison
    // the database can count. Under `FreshFor windowSeconds` a head is fresh
    // while `t <= asOf + window`, i.e. `asOf.Ticks >= t.Ticks - window.Ticks`;
    // under the other two policies every current head is fresh. `None`
    // when `asOf + window` could leave `DateTime`'s range (a negative
    // window, or one reaching past `DateTime.MaxValue` from `t`): the
    // member read runs the shared derivation there rather than the
    // database quietly answering.
    let freshFloor (policy: StalenessPolicy) (t: DateTime) : int64 option =
        match policy with
        | UntilSuperseded
        | UntilUpstreamChange -> Some Int64.MinValue
        | FreshFor windowSeconds ->
            let windowTicks = int64 windowSeconds * TimeSpan.TicksPerSecond

            if windowTicks < 0L || windowTicks > DateTime.MaxValue.Ticks - t.Ticks then
                None
            else
                Some(t.Ticks - windowTicks)

    // The full facts of the ranked members, in the members' order.
    let factsInOrder (members: PopulationMember list) (facts: Fact list) : Fact list =
        let byId = facts |> List.map (fun f -> f.FactId, f) |> dict

        members
        |> List.choose (fun m ->
            if byId.ContainsKey m.FactId then
                Some byId[m.FactId]
            else
                None)

    /// The member read: every visible member row crosses the
    /// wire and the shared pipeline decides everything in memory. Runs
    /// when the aggregate read below cannot answer identically — a
    /// canonical-method selection over competing methods, a sum `decimal`
    /// would round, or a freshness window at the edge of `DateTime`.
    let populationFromMembers
        (shape: FactTableShape)
        (scopeId: string)
        (query: PopulationQuery)
        (direction: RankDirection)
        (policy: StalenessPolicy)
        (selector: string option)
        (t: DateTime)
        : Async<PopulationResult> =
        async {
            // The threshold may run in the database only when the canonical
            // selection cannot apply: selection runs BEFORE the threshold
            // and needs every member of a contested group to decide.
            let thresholdInDatabase =
                match query.Methods with
                | CanonicalMethodOnly -> selector.IsNone
                | AllCompetingMethods
                | OneMethod _ -> true

            let filter = populationFilter shape query thresholdInDatabase

            let! heads = readMembers (Sql.visibleAt table (Sql.memberColumns "f") filter) (bindVisible scopeId t filter)

            let selected =
                match query.Methods with
                | CanonicalMethodOnly ->
                    PopulationSelection.canonicalHeads
                        PopulationMember.competitionKey
                        _.MethodIdentity
                        (fun _ -> selector)
                        heads
                | AllCompetingMethods
                | OneMethod _ -> heads

            let population =
                match query.Threshold with
                | Some threshold when not thresholdInDatabase ->
                    selected
                    |> List.filter (fun m -> ValueThreshold.satisfiesMagnitude threshold m.Magnitude)
                | _ -> selected

            let stats =
                PopulationStats.ofMembers
                    (fun m -> Freshness.deriveAt policy (Instant.ofDateTime m.AsOf) true (Instant.ofDateTime t))
                    population

            let k = PopulationQuery.effectiveTopK query
            let ranked = PopulationRanking.rankMembers direction population
            let top = ranked |> List.truncate k

            let! facts =
                match top with
                | [] -> async { return [] }
                | _ ->
                    queryPayloads (Sql.getByIds table) (fun cmd ->
                        addText cmd "scope" scopeId
                        addTextArray cmd "ids" (top |> List.map _.FactId))

            return {
                Ranked = factsInOrder top facts
                Direction = direction
                EffectiveTopK = k
                Truncated = List.length ranked > k
                Stats = stats
            }
        }

    /// The aggregate read: the summary, the method mix and the
    /// top k computed in the database, in ONE repeatable-read snapshot so
    /// the three agree with each other under concurrent writers. `None`
    /// when the answer would not be the shared pipeline's — the caller
    /// then runs the member read. The threshold is always in the database
    /// here: with `requireSingleMethod` (a canonical selector is declared)
    /// the same snapshot first proves the unthresholded population carries
    /// one method identity, where `PopulationSelection.canonicalHeads` is
    /// the identity (its own first branch) and so cannot move the
    /// threshold; two identities decline.
    let populationFromAggregates
        (shape: FactTableShape)
        (scopeId: string)
        (query: PopulationQuery)
        (direction: RankDirection)
        (freshFrom: int64)
        (requireSingleMethod: bool)
        (t: DateTime)
        : Async<PopulationResult option> =
        withConnection (fun conn -> async {
            let filter = populationFilter shape query true
            let k = PopulationQuery.effectiveTopK query

            use! tx =
                conn.BeginTransactionAsync(Data.IsolationLevel.RepeatableRead).AsTask()
                |> Async.AwaitTask

            let bound (sql: string) =
                let cmd = command sql conn tx
                bindVisible scopeId t filter cmd
                cmd

            let! competing = async {
                if requireSingleMethod then
                    let unthresholded = populationFilter shape query false
                    use probe = command (Sql.populationMethodProbe table unthresholded) conn tx
                    bindVisible scopeId t unthresholded probe
                    use! reader = probe.ExecuteReaderAsync() |> Async.AwaitTask
                    let! first = reader.ReadAsync() |> Async.AwaitTask
                    let! second = reader.ReadAsync() |> Async.AwaitTask
                    return first && second
                else
                    return false
            }

            // Everything past the method probe, in the same snapshot.
            let summarise () = async {
                // The summary row.
                use summary = bound (Sql.populationSummary table filter)
                addBigint summary "fresh_from" freshFrom

                let! row = async {
                    use! reader = summary.ExecuteReaderAsync() |> Async.AwaitTask
                    let! _ = reader.ReadAsync() |> Async.AwaitTask

                    let text (i: int) =
                        if reader.IsDBNull i then None else Some(reader.GetString i)

                    return
                        reader.GetInt64 0,
                        reader.GetInt64 1,
                        text 2,
                        text 3,
                        text 4,
                        reader.GetBoolean 5,
                        (if reader.IsDBNull 6 then 0L else reader.GetInt64 6),
                        (if reader.IsDBNull 7 then 0L else reader.GetInt64 7),
                        reader.GetInt64 8,
                        reader.GetInt64 9
                }

                let (factCount,
                     comparableCount,
                     minimum,
                     maximum,
                     total,
                     sumExact,
                     periodFrom,
                     periodTo,
                     freshCount,
                     pathHashes) =
                    row

                if not sumExact then
                    // A partial sum would round in `decimal`, and the member
                    // read's left-to-right fold rounds where it rounds.
                    do! tx.CommitAsync() |> Async.AwaitTask
                    return None
                elif factCount = 0L then
                    do! tx.CommitAsync() |> Async.AwaitTask

                    return
                        Some {
                            Ranked = []
                            Direction = direction
                            EffectiveTopK = k
                            Truncated = false
                            Stats = PopulationStats.empty
                        }
                else
                    let! subjectCount = async {
                        if pathHashes = factCount then
                            return factCount
                        else
                            use exact = bound (Sql.populationSubjects table filter)
                            let! n = exact.ExecuteScalarAsync() |> Async.AwaitTask
                            return Convert.ToInt64 n
                    }

                    use mixCommand = bound (Sql.populationMethodMix table filter)

                    let! mix = async {
                        use! reader = mixCommand.ExecuteReaderAsync() |> Async.AwaitTask
                        let rows = ResizeArray<string * int>()

                        let rec loop () = async {
                            let! more = reader.ReadAsync() |> Async.AwaitTask

                            if more then
                                rows.Add((reader.GetString 0, int (reader.GetInt64 1)))
                                return! loop ()
                        }

                        do! loop ()
                        return List.ofSeq rows
                    }

                    use topCommand = bound (Sql.populationTop table filter direction)
                    addInt topCommand "k" k
                    let! top = readMemberRows topCommand

                    // The shared comparator orders the k rows the database chose.
                    let top = PopulationRanking.rankMembers direction top

                    let! facts =
                        match top with
                        | [] -> async { return [] }
                        | _ -> async {
                            use payloads = command (Sql.getByIds table) conn tx
                            addText payloads "scope" scopeId
                            addTextArray payloads "ids" (top |> List.map _.FactId)
                            return! readPayloads payloads
                          }

                    do! tx.CommitAsync() |> Async.AwaitTask

                    // `PopulationStats.ofMembersWithFreshness`, field for field:
                    // the extremes are `numeric` min / max (equal values at two
                    // scales are equal decimals; which of them the fold keeps
                    // is its enumeration order's, which neither store pins),
                    // the sum is exact and — `sumExact` — the fold's own, and
                    // the mean is the fold's decimal division of it.
                    let comparable = int comparableCount

                    let stats: PopulationStats = {
                        SubjectCount = int subjectCount
                        FactCount = int factCount
                        ComparableCount = comparable
                        NonComparableCount = int factCount - comparable
                        PeriodFrom = Some(utc periodFrom)
                        PeriodTo = Some(utc periodTo)
                        Minimum = minimum |> Option.map parseDecimal
                        Maximum = maximum |> Option.map parseDecimal
                        Mean =
                            if comparable = 0 then
                                None
                            else
                                total |> Option.map (fun s -> parseDecimal s / decimal comparable)
                        Freshness = {
                            FreshCount = int freshCount
                            StaleCount = int factCount - int freshCount
                        }
                        MethodMix = mix |> List.sortWith (fun (a, _) (b, _) -> String.CompareOrdinal(a, b))
                    }

                    return
                        Some {
                            Ranked = factsInOrder top facts
                            Direction = direction
                            EffectiveTopK = k
                            Truncated = comparable > k
                            Stats = stats
                        }
            }

            if competing then
                do! tx.CommitAsync() |> Async.AwaitTask
                return None
            else
                return! summarise ()
        })

    let runPopulation (scopeId: string) (query: PopulationQuery) : Async<Result<PopulationResult, string>> = async {
        let metricDef = registry |> Option.bind (fun r -> r.TryGetMetric query.Metric.Value)

        // Ordering first: a refusal costs no read (GP 9), exactly as the
        // blob store resolves it.
        match PopulationOrdering.resolve query.Metric.Value query.Ordering (metricDef |> Option.map _.Direction) with
        | Error refusal -> return Error refusal
        | Ok direction ->
            let! shape = firstUse.Get()
            let t = query.AsOf |> Option.defaultValue (clock().ToUniversalTime())
            let selector = metricDef |> Option.bind _.CanonicalMethod
            let policy = stalenessOf metricDef

            // A canonical selection can only change the population when
            // two methods are present to choose between; the aggregate read
            // checks that in its own snapshot.
            let requireSingleMethod =
                match query.Methods with
                | CanonicalMethodOnly -> selector.IsSome
                | AllCompetingMethods
                | OneMethod _ -> false

            let! aggregated =
                match freshFloor policy t with
                | Some freshFrom ->
                    populationFromAggregates shape scopeId query direction freshFrom requireSingleMethod t
                | None -> async { return None }

            match aggregated with
            | Some result -> return Ok result
            | None ->
                let! result = populationFromMembers shape scopeId query direction policy selector t
                return Ok result
    }

    // ─── Writes ───────────────────────────────────────────────────────

    // Any cause counts: the attempt is awaited through `Async.AwaitTask`, so
    // the race arrives wrapped (the shared `causes` sees through it).
    let isRaceLost (ex: exn) : bool =
        causes ex
        |> List.exists (function
            | :? LostWriteRace -> true
            | ProviderException(p: PostgresException) ->
                p.SqlState = PostgresErrorCodes.UniqueViolation
                || p.SqlState = PostgresErrorCodes.SerializationFailure
                || p.SqlState = PostgresErrorCodes.DeadlockDetected
            | _ -> false)

    // ─── The disclosure-taint index ──────────────────────────────────
    //
    // One node per stored fact in `<table>_taint`, written in the fact's own
    // transaction. A read first records a node for every stored fact that
    // has none (every fact before the first read after an upgrade, or one a
    // bulk path wrote without a node), then reads the scope's nodes. A
    // schema provisioned without the table (`VerifyOnly`) is listed per
    // check instead, as before the index.
    //
    // A check does not need the scope's every node, only those upstream of
    // what it judges. `<table>_taint_edge` holds each node's inputs and
    // produced versions, so the ancestry is walked by key. It is answered only
    // when it can be shown complete: the scope is marked
    // (`<table>_taint_scope`), which a whole-index read does once it has
    // recorded the edges of every node, and no row since was written by a
    // store that records none (`taint_indexed`). Every other state answers
    // `None`, and the gate reads the whole index.

    static let taintJson = PlatformJson.options

    let taintIndexRebuilds: int64[] = Array.zeroCreate 1

    let insertTaintNodes
        (conn: NpgsqlConnection)
        (tx: NpgsqlTransaction)
        (scopeId: string)
        (delta: DisclosureTaintDelta)
        : Async<unit> =
        async {
            use cmd = command (Sql.insertTaintNodes table) conn tx
            addText cmd "scope" scopeId
            addTextArray cmd "ids" (delta.Entries |> List.map fst)

            addTextArray
                cmd
                "nodes"
                (delta.Entries
                 |> List.map (fun (_, node) -> JsonSerializer.Serialize(node, taintJson)))

            let! _ = cmd.ExecuteNonQueryAsync() |> Async.AwaitTask
            ()
        }

    // The most edges one statement inserts, so that a scope's first fill is
    // many short statements and not one that outlasts the command timeout.
    static let taintEdgeChunk = 10_000

    let insertTaintEdges
        (conn: NpgsqlConnection)
        (tx: NpgsqlTransaction)
        (scopeId: string)
        (nodes: (string * DisclosureTaintNode) list)
        : Async<unit> =
        async {
            for edges in nodes |> Seq.collect TaintEdge.ofNode |> Seq.chunkBySize taintEdgeChunk do
                use cmd = command (Sql.insertTaintEdges table) conn tx
                addText cmd "scope" scopeId
                addTextArray cmd "ids" (edges |> Seq.map _.FactId)
                addTextArray cmd "named" (edges |> Seq.map (_.Named >> Option.toObj))

                cmd.Parameters.Add(
                    NpgsqlParameter(
                        "produces",
                        NpgsqlDbType.Array ||| NpgsqlDbType.Boolean,
                        Value = Array.map _.Produces edges
                    )
                )
                |> ignore

                cmd.Parameters.Add(
                    NpgsqlParameter("keys", NpgsqlDbType.Array ||| NpgsqlDbType.Bytea, Value = Array.map _.Key edges)
                )
                |> ignore

                let! _ = cmd.ExecuteNonQueryAsync() |> Async.AwaitTask
                ()
        }

    // The nodes `sql` selects in the scope, as (fact, node) rows.
    let readTaintNodes (sql: string) (scopeId: string) (conn: NpgsqlConnection) (tx: NpgsqlTransaction) = async {
        use cmd = command sql conn tx
        addText cmd "scope" scopeId
        use! reader = cmd.ExecuteReaderAsync() |> Async.AwaitTask
        let entries = ResizeArray<string * DisclosureTaintNode>()

        let rec loop () = async {
            let! more = reader.ReadAsync() |> Async.AwaitTask

            if more then
                let node =
                    JsonSerializer.Deserialize<DisclosureTaintNode>(reader.GetString 1, taintJson)

                entries.Add((reader.GetString 0, node))
                return! loop ()
        }

        do! loop ()
        return List.ofSeq entries
    }

    // Whether the scope is marked, and whether it holds a row written without
    // its edges.
    let taintScopeState (scopeId: string) (conn: NpgsqlConnection) (tx: NpgsqlTransaction) = async {
        use cmd = command (Sql.taintScopeState table) conn tx
        addText cmd "scope" scopeId
        use! reader = cmd.ExecuteReaderAsync() |> Async.AwaitTask
        let! _ = reader.ReadAsync() |> Async.AwaitTask
        return reader.GetBoolean 0, reader.GetBoolean 1
    }

    // Record the edges the scope lacks, once every stored fact has a node: of
    // every node when the scope is not marked, otherwise of the rows written
    // without them. One transaction, so a fill that is interrupted leaves the
    // scope as it was. The shared scope lock keeps out the id re-key, which
    // moves nodes from under it; a write needs keeping out by neither, since
    // the row it adds later says for itself whether it has its edges. A read
    // that finds another filling the scope leaves it to that one.
    let fillTaintEdges (scopeId: string) : Async<unit> = async {
        use! conn = connect ()
        use! tx = conn.BeginTransactionAsync().AsTask() |> Async.AwaitTask

        let run (sql: string) (bind: NpgsqlCommand -> unit) = async {
            use cmd = command sql conn tx
            addText cmd "scope" scopeId
            bind cmd
            let! _ = cmd.ExecuteNonQueryAsync() |> Async.AwaitTask
            ()
        }

        use fill = command Sql.tryLockTaintFill conn tx
        addText fill "scope" scopeId
        let! mine = fill.ExecuteScalarAsync() |> Async.AwaitTask

        if unbox<bool> mine then
            do! run Sql.lockScopeShared ignore
            let! marked, unindexed = taintScopeState scopeId conn tx

            if not marked then
                do! run (Sql.deleteTaintEdges table) ignore

            if not marked || unindexed then
                let source =
                    if marked then
                        Sql.unindexedTaintNodes table
                    else
                        Sql.taintNodes table

                let! nodes = readTaintNodes source scopeId conn tx
                do! insertTaintEdges conn tx scopeId nodes
                do! run (Sql.markTaintIndexed table) (fun cmd -> addTextArray cmd "ids" (List.map fst nodes))
                do! run (Sql.markTaintScope table) ignore

                Diagnostics.Trace.TraceInformation(
                    sprintf
                        "[PostgresFactStore] disclosure-taint edges of scope %s: recorded those of %d stored facts"
                        scopeId
                        nodes.Length
                )

            do! tx.CommitAsync() |> Async.AwaitTask
    }

    // The disclosure-taint ancestry, or `None` where the edges cannot be shown
    // to hold all of it. A reached fact with no node, and a node whose inputs
    // are not the ones its edges record, mean the edges are not this scope's:
    // its mark goes too, so the whole-index read that follows records them
    // afresh.
    let readTaintAncestry
        (scopeId: string)
        (factIds: string list)
        (inputs: string list)
        : Async<DisclosureTaintIndex option> =
        async {
            let! shape = firstUse.Get()

            if not shape.TaintEdges then
                return None
            else
                return!
                    withConnection (fun conn -> async {
                        let entries = ResizeArray<string * DisclosureTaintNode>()
                        let mutable settled = false
                        let mutable sound = true

                        do! async {
                            use cmd = command (Sql.taintAncestryOf table) conn null
                            addText cmd "scope" scopeId

                            addTextArray
                                cmd
                                "ids"
                                (factIds @ FactInput.factIdsOf inputs |> List.choose TaintEdge.storable)

                            cmd.Parameters.Add(
                                NpgsqlParameter(
                                    "keys",
                                    NpgsqlDbType.Array ||| NpgsqlDbType.Bytea,
                                    Value = (inputs |> List.map TaintEdge.key |> Array.ofList)
                                )
                            )
                            |> ignore

                            use! reader = cmd.ExecuteReaderAsync() |> Async.AwaitTask

                            let rec loop () = async {
                                let! more = reader.ReadAsync() |> Async.AwaitTask

                                if more then
                                    if reader.IsDBNull 0 then
                                        settled <- true
                                    elif reader.IsDBNull 1 then
                                        sound <- sound && not (reader.GetBoolean 3)
                                    else
                                        let node =
                                            JsonSerializer.Deserialize<DisclosureTaintNode>(
                                                reader.GetString 1,
                                                taintJson
                                            )

                                        let recorded =
                                            reader.GetFieldValue<byte[][]> 2
                                            |> Seq.map Convert.ToHexString
                                            |> Set.ofSeq

                                        sound <- sound && recorded = TaintEdge.digests node.Inputs
                                        entries.Add((reader.GetString 0, node))

                                    return! loop ()
                            }

                            do! loop ()
                        }

                        if settled && not sound then
                            use cmd = command (Sql.unmarkTaintScope table) conn null
                            addText cmd "scope" scopeId
                            let! _ = cmd.ExecuteNonQueryAsync() |> Async.AwaitTask

                            Diagnostics.Trace.TraceWarning(
                                sprintf
                                    "[PostgresFactStore] disclosure-taint edges of scope %s do not match its nodes: the next whole-index read records them again"
                                    scopeId
                            )

                        return
                            if settled && sound then
                                Some(DisclosureTaintIndex.ofEntries (List.ofSeq entries))
                            else
                                None
                    })
        }

    let readTaintIndex (scopeId: string) : Async<DisclosureTaintIndex> = async {
        let! shape = firstUse.Get()

        if not shape.TaintTable then
            let! all = queryPayloads (Sql.scopePayloads table) (fun cmd -> addText cmd "scope" scopeId)
            return DisclosureTaintIndex.ofFacts all
        else
            let! unindexed = queryPayloads (Sql.factsWithoutTaintNode table) (fun cmd -> addText cmd "scope" scopeId)

            if not (List.isEmpty unindexed) then
                use! conn = connect ()
                use! tx = conn.BeginTransactionAsync().AsTask() |> Async.AwaitTask
                do! insertTaintNodes conn tx scopeId (DisclosureTaintIndex.deltaOfFacts unindexed)
                do! tx.CommitAsync() |> Async.AwaitTask
                Threading.Interlocked.Increment(&taintIndexRebuilds[0]) |> ignore

                Diagnostics.Trace.TraceInformation(
                    sprintf
                        "[PostgresFactStore] disclosure-taint index of scope %s: recorded %d stored facts that had no node"
                        scopeId
                        unindexed.Length
                )

            // The answer below is read from the nodes and needs no edge, so a
            // fill that fails costs the next check its shorter read, and this
            // one nothing.
            if shape.TaintEdges then
                try
                    let! marked, unindexed = withConnection (fun conn -> taintScopeState scopeId conn null)

                    if not marked || unindexed then
                        do! fillTaintEdges scopeId
                with ex ->
                    Diagnostics.Trace.TraceWarning(
                        sprintf
                            "[PostgresFactStore] disclosure-taint edges of scope %s could not be recorded (%s): a check reads the scope's whole index until they are"
                            scopeId
                            ex.Message
                    )

            let! entries = withConnection (fun conn -> readTaintNodes (Sql.taintNodes table) scopeId conn null)
            return DisclosureTaintIndex.ofEntries entries
    }

    // One write attempt: one transaction, executing `FactWrite.plan` — the
    // same plan `BlobFactStore` executes, over the stored ids
    // and the current heads this transaction reads. It persists the plan's
    // facts and applies its head moves (`IndexDeltas`); the derivation is
    // the plan's alone, so a batch settles here exactly as there.
    let attemptWrite (scopeId: string) (request: WriteRequest) : Async<WritePlan> = async {
        let! shape = firstUse.Get()
        use! conn = connect ()
        use! tx = conn.BeginTransactionAsync().AsTask() |> Async.AwaitTask

        let addressed = request.Drafts

        let lineageHashOfDraft (d: AddressedDraft) =
            lineageHashOf d.Draft.Subject d.Draft.Metric d.Draft.Period d.Draft.Method

        // Writers of the same lineage serialise here rather than racing to
        // the constraint and retrying: a small write locks its lineages
        // (under a shared scope lock), a large batch takes the scope. The
        // constraints below remain the guarantee — the locks only make the
        // common contended case wait instead of spin.
        let lineages =
            addressed
            |> List.map lineageHashOfDraft
            |> List.distinct
            |> List.sortWith (fun a b -> String.CompareOrdinal(a, b))

        do! async {
            let exclusive = List.length lineages > lineageLockLimit

            use scopeLock =
                command
                    (if exclusive then
                         Sql.lockScopeExclusive
                     else
                         Sql.lockScopeShared)
                    conn
                    tx

            addText scopeLock "scope" scopeId
            let! _ = scopeLock.ExecuteNonQueryAsync() |> Async.AwaitTask

            if not exclusive then
                use lineageLocks = command Sql.lockLineages conn tx
                addText lineageLocks "scope" scopeId
                addTextArray lineageLocks "lineages" lineages
                let! _ = lineageLocks.ExecuteNonQueryAsync() |> Async.AwaitTask
                ()
        }

        let! stored = async {
            use cmd = command (Sql.existing table) conn tx
            addText cmd "scope" scopeId
            addTextArray cmd "ids" (addressed |> List.map _.FactId |> List.distinct)
            use! reader = cmd.ExecuteReaderAsync() |> Async.AwaitTask
            let ids = HashSet<string>(StringComparer.Ordinal)

            let rec loop () = async {
                let! more = reader.ReadAsync() |> Async.AwaitTask

                if more then
                    ids.Add(reader.GetString 0) |> ignore
                    return! loop ()
            }

            do! loop ()
            return ids
        }

        if addressed |> List.forall (fun d -> stored.Contains d.FactId) then
            do! tx.CommitAsync() |> Async.AwaitTask
            return FactWrite.plan (clock().ToUniversalTime()) stored.Contains [] request
        else
            let touched =
                addressed
                |> List.filter (fun d -> not (stored.Contains d.FactId))
                |> List.map lineageHashOfDraft
                |> List.distinct

            let! headFacts = async {
                use cmd = command (Sql.headsOf table) conn tx
                addText cmd "scope" scopeId
                addTextArray cmd "lineages" touched
                return! readPayloads cmd
            }

            match FactWrite.collisions headFacts request with
            | [] -> ()
            | pairs -> raise (FactWriteCollision(FactWrite.describeCollisions pairs))

            let plan =
                FactWrite.plan (clock().ToUniversalTime()) stored.Contains headFacts request

            // The stored heads this transaction retires: every head a delta
            // moves off.
            let retired = plan.IndexDeltas |> List.choose _.Retires

            if not (List.isEmpty retired) then
                use cmd = command (Sql.clearHeads table) conn tx
                addText cmd "scope" scopeId
                addTextArray cmd "ids" retired
                let! cleared = cmd.ExecuteNonQueryAsync() |> Async.AwaitTask

                if cleared <> List.length retired then
                    raise (
                        LostWriteRace(
                            sprintf
                                "%d of %d superseded heads were already retired"
                                (List.length retired - cleared)
                                retired.Length
                        )
                    )

            // The rows. A fact is the head of its lineage when a delta names
            // it — the last fact this write landed in that lineage.
            let finalHeads =
                HashSet<string>(plan.IndexDeltas |> Seq.map _.Head, StringComparer.Ordinal)

            let! _ = async {
                use importer =
                    conn.BeginBinaryImport(
                        if shape.TaintEdges then Sql.copyInWithTaintIndexed table
                        elif shape.RowColumns then Sql.copyInWithRowColumns table
                        else Sql.copyIn table
                    )

                let write =
                    if shape.TaintEdges then FactRow.writeWithTaintIndexed
                    elif shape.RowColumns then FactRow.writeWithRowColumns
                    else FactRow.write

                for f in plan.Facts do
                    write importer scopeId f (finalHeads.Contains f.FactId)

                return importer.Complete()
            }

            // The facts' disclosure-taint nodes and edges, in the same
            // transaction, so neither ever lacks a fact this write stored.
            if shape.TaintTable && not (List.isEmpty plan.Facts) then
                let delta = DisclosureTaintIndex.deltaOf plan
                do! insertTaintNodes conn tx scopeId delta

                if shape.TaintEdges then
                    do! insertTaintEdges conn tx scopeId delta.Entries

            do! tx.CommitAsync() |> Async.AwaitTask
            return plan
    }

    // The write core: one transaction, re-attempted when it loses a race
    // to a concurrent writer. A lost race rolls back whole — the batch is
    // all-or-nothing — and the next attempt re-plans against the winner.
    let writeDrafts
        (operation: string)
        (scopeId: string)
        (request: WriteRequest)
        : Async<Result<WritePlan, FactStoreError>> =
        let rec attempt (n: int) = async {
            let! outcome = attemptWrite scopeId request |> Async.Catch

            match outcome with
            | Choice1Of2 plan -> return Ok plan
            | Choice2Of2 ex when isRaceLost ex && n < options.MaxWriteAttempts -> return! attempt (n + 1)
            | Choice2Of2(FactWriteCollision reason) -> return Error(FactStoreError.Refused reason)
            | Choice2Of2(FactStoreFault fault) -> return Error fault
            | Choice2Of2 ex ->
                return
                    Error(
                        FactStoreError.StorageFault(
                            operation,
                            sprintf "fact store write failed: %s" (PostgresSignIn.describe ex)
                        )
                    )
        }

        attempt 1

    let load (scopeId: string) (factId: string) : Async<Fact option> = async {
        let! facts =
            queryPayloads (Sql.getById table) (fun cmd ->
                addText cmd "scope" scopeId
                addText cmd "fact_id" factId)

        return List.tryHead facts
    }

    /// The query plan PostgreSQL chose for `query`'s visible-heads read,
    /// executed (`EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON)`), as JSON text.
    /// An operator's answer to "which index did this read use, and how
    /// many rows did it touch" — the rows a read touches is the figure
    /// that survives a change of hardware.
    member _.ExplainQuery(scopeId: string, query: FactQuery) : Async<string> = async {
        let! shape = firstUse.Get()
        let t = query.AsOf |> Option.defaultValue (clock().ToUniversalTime())
        let filter = pointFilter shape query
        use! conn = connect ()

        use cmd =
            command
                ("EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON) "
                 + Sql.visibleAt table payloadColumns filter)
                conn
                null

        bindVisible scopeId t filter cmd
        let! plan = cmd.ExecuteScalarAsync() |> Async.AwaitTask
        return string plan
    }

    /// The query plan PostgreSQL chose for `query`'s population
    /// summary (the statement that visits the whole selected population),
    /// executed (`EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON)`), as JSON text.
    /// The operator's check that the covering population index is in place
    /// and answers the read: an `Index Only Scan` on `<table>_population_idx`,
    /// touching the selected population rather than the table. A
    /// `VerifyOnly` deployment, which provisions its indexes out of band,
    /// confirms the index this way.
    member _.ExplainPopulation(scopeId: string, query: PopulationQuery) : Async<string> = async {
        let! shape = firstUse.Get()
        let t = query.AsOf |> Option.defaultValue (clock().ToUniversalTime())
        let filter = populationFilter shape query true
        use! conn = connect ()

        use cmd =
            command ("EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON) " + Sql.populationSummary table filter) conn null

        bindVisible scopeId t filter cmd
        // The freshness floor changes a count, never the plan.
        addBigint cmd "fresh_from" 0L
        let! plan = cmd.ExecuteScalarAsync() |> Async.AwaitTask
        return string plan
    }

    /// The store's own answer to `query` in the shard `scopeId`, through the
    /// read path `IFactStore.Query` takes — for the migration's differential
    /// check, which compares two executors' read paths shard by shard.
    member internal _.QueryShard(scopeId: string, query: FactQuery) : Async<Fact list> = async {
        let! _, listing = runQuery scopeId query
        return listing
    }

    /// A connection from the store's own pool, once first use has reconciled
    /// the schema: the migration writes its rows into the same table, through
    /// the same pool, as the store it verifies them with.
    member internal _.OpenConnection() : Async<NpgsqlConnection> = connect ()

    /// Make the store's first use now, raising its failure as `FactStoreFault`.
    member internal _.Prepare() : Async<unit> = firstUse.Get() |> Async.Ignore

    /// What the store's readiness check answers.
    member internal _.Readiness() : Async<HealthChecks.HealthResult> =
        StoreStart.readiness (StoreDatabase.ask StoreIdentity.observed options.SchemaMode table dataSource) (fun () ->
            firstUse.Failure)

    member internal _.Options: PostgresFactStoreOptions = options

    /// The registry the canonical-method selection reads.
    member internal _.Registry: Grounding.IMetricRegistry option = registry

    interface IDisposable with
        member _.Dispose() =
            if ownsDataSource then
                dataSource.Dispose()

    /// How many reads found stored facts with no disclosure-taint node and
    /// recorded them (each logged through `Trace`).
    member internal _.TaintIndexRebuilds =
        Threading.Interlocked.Read(&taintIndexRebuilds[0])

    /// How many stored facts this store has decoded from their payloads
    /// since it was built: every fact a read returned as a fact, and every
    /// row the row read could not answer from its columns. A count a
    /// deployment reads to see which of its reads decode.
    member _.FactsDecoded = Threading.Interlocked.Read(&factsDecoded[0])

    interface IDisclosureTaintIndexSource with
        member _.ReadTaintIndex(scope: ResolvedScope) = readTaintIndex scope.ScopeId

    interface IDisclosureTaintAncestrySource with
        member _.ReadTaintAncestry(scope: ResolvedScope, factIds, inputs) =
            readTaintAncestry scope.ScopeId factIds inputs

    interface IFactSeriesRowRead with
        member _.QuerySeriesRows(scope: ResolvedScope, query: FactQuery) = querySeriesRows scope.ScopeId query

    interface IFactSliceRowRead with
        member _.QuerySliceRows(scope: ResolvedScope, query: FactQuery, metrics: MetricRef list) =
            querySliceRows scope.ScopeId query metrics

    interface IFactBucketRowRead with
        member _.QueryBucketRows
            (scope: ResolvedScope, query: FactQuery, metrics: MetricRef list, grouping: FactBucketGrouping)
            =
            queryBucketRows scope.ScopeId query metrics grouping

    interface IFactBucketClassRead with
        member _.QueryBucketClasses
            (scope: ResolvedScope, query: FactQuery, metrics: MetricRef list, grouping: FactBucketGrouping)
            =
            queryBucketClasses scope.ScopeId query metrics grouping

    interface IFactStore with

        // The store keys on the resolved scope's shard id and on nothing
        // else. A read that meets a fault answers `StorageFault`, and a row
        // whose payload does not read as its own fact `IntegrityFault` — never
        // a shorter answer.

        member _.Assert(scope: ResolvedScope, draft: FactDraft) : Async<Result<Fact, FactStoreError>> = async {
            let scopeId = scope.ScopeId

            try
                match FactWrite.prepare WriteShape.ScalarAssert [ draft ] with
                | Error refused -> return Error refused
                | Ok request ->
                    match! writeDrafts "assert" scopeId request with
                    | Error e -> return Error e
                    | Ok plan ->
                        do! FactAudit.write events scopeId plan.Audit

                        match plan.Facts, plan.Unchanged with
                        | [ fact ], [] -> return Ok fact
                        | [], [ factId ] ->
                            // Idempotent (law L2): the identical tuple is
                            // stored — return it unchanged, with no write and
                            // no audit.
                            match! load scopeId factId with
                            | Some fact ->
                                // A stored fact under the draft's id that
                                // matches it only by rendering is another
                                // fact, never this one replayed.
                                match FactWrite.collisions [ fact ] request with
                                | [] -> return Ok fact
                                | pairs -> return Error(FactStoreError.Refused(FactWrite.describeCollisions pairs))
                            | None ->
                                return
                                    Error(
                                        FactStoreError.StorageFault(
                                            "read",
                                            sprintf "%s is stored but unreadable" factId
                                        )
                                    )
                        | facts, unchanged ->
                            return
                                Error(
                                    FactStoreError.StorageFault(
                                        "assert",
                                        sprintf
                                            "%d dispositions for one draft"
                                            (List.length facts + List.length unchanged)
                                    )
                                )
            with
            | FactStoreFault fault -> return Error fault
            | ex -> return Error(FactStoreError.StorageFault("assert", ex.Message))
        }

        member _.AssertBatch
            (scope: ResolvedScope, drafts: FactDraft list)
            : Async<Result<BatchAssertReceipt, FactStoreError>> =
            async {
                let scopeId = scope.ScopeId

                try
                    match FactWrite.prepare WriteShape.BatchAssert drafts with
                    | Error refused -> return Error refused
                    | Ok request when List.isEmpty request.Drafts -> return Ok BatchAssertReceipt.empty
                    | Ok request ->
                        match! writeDrafts "batch assert" scopeId request with
                        | Error e -> return Error e
                        | Ok plan ->
                            do! FactAudit.write events scopeId plan.Audit
                            return Ok plan.Receipt
                with
                | FactStoreFault fault -> return Error fault
                | ex -> return Error(FactStoreError.StorageFault("batch assert", ex.Message))
            }

        member _.Get(scope: ResolvedScope, factId: string) : Async<Result<Fact option, FactStoreError>> =
            FactStoreResult.ofRead "get" (load scope.ScopeId factId)

        member _.Query(scope: ResolvedScope, query: FactQuery) : Async<Result<Fact list, FactStoreError>> =
            FactStoreResult.ofRead
                "query"
                (async {
                    let! _, listing = runQuery scope.ScopeId query
                    return listing
                })

        member _.QueryWithCompetition
            (scope: ResolvedScope, query: FactQuery)
            : Async<Result<FactWithCompetition list, FactStoreError>> =
            FactStoreResult.ofRead
                "query"
                (async {
                    let! heads, listing = runQuery scope.ScopeId query

                    return
                        listing
                        |> List.map (fun f -> {
                            Fact = f
                            CompetingMethods = FactCompetition.competingMethods heads f
                        })
                })

        member _.QueryPopulation
            (scope: ResolvedScope, query: PopulationQuery)
            : Async<Result<PopulationResult, FactStoreError>> =
            async {
                match! FactStoreResult.ofRead "population query" (runPopulation scope.ScopeId query) with
                | Ok(Ok result) -> return Ok result
                | Ok(Error refusal) -> return Error(FactStoreError.Refused refusal)
                | Error fault -> return Error fault
            }

        member _.QuerySupersessionChain
            (scope: ResolvedScope, factId: string)
            : Async<Result<Fact list, FactStoreError>> =
            let scopeId = scope.ScopeId

            FactStoreResult.ofRead
                "supersession chain"
                (async {
                    let! target = load scopeId factId

                    match target with
                    | None -> return []
                    | Some f ->
                        let key = Fact.lineageKey f

                        let! lineage =
                            queryPayloads (Sql.lineage table) (fun cmd ->
                                addText cmd "scope" scopeId
                                addText cmd "lineage" (lineageHashOf f.Subject f.Metric f.Period f.Method))

                        let chain =
                            lineage
                            |> byContentAddress
                            |> List.filter (fun g -> Fact.lineageKey g = key)
                            |> List.sortBy _.AsOf

                        match FactIntegrity.chain chain with
                        | Ok linked -> return linked
                        | Error broken -> return raise (FactStoreFault broken)
                })

/// Construction for `PostgresFactStore`.
module PostgresFactStore =

    let private orFail (built: Result<'T, string>) : 'T =
        match built with
        | Ok value -> value
        | Error problem -> raise (PostgresFactStoreException("[PostgresFactStore] " + problem))

    let private validated (options: PostgresFactStoreOptions) : Result<unit, string> =
        match PostgresFactStoreOptions.validate options with
        | [] -> Ok()
        | problems -> Error("Invalid options: " + String.concat " " problems)

    /// What the store's first use needs of its database, asked without
    /// changing anything.
    let internal ask (options: PostgresFactStoreOptions) (dataSource: NpgsqlDataSource) : Async<Result<unit, string>> =
        StoreDatabase.ask StoreIdentity.observed options.SchemaMode options.Table dataSource

    /// `ask` over a data source of its own, built as `createWithSignIn` builds
    /// the store's: the boot preflight runs before the host's container
    /// exists.
    let internal preflight
        (connectionString: string)
        (signIn: PostgresSignIn)
        (options: PostgresFactStoreOptions)
        : Async<Result<unit, string>> =
        async {
            match
                validated options
                |> Result.bind (fun () -> PostgresSignIn.dataSource connectionString signIn)
            with
            | Error problem -> return Error("[PostgresFactStore] " + problem)
            | Ok dataSource ->
                use dataSource = dataSource
                return! ask options dataSource
        }

    // Connectivity and schema reconciliation, at first use. Where an index, a
    // pair of columns or the taint table is absent the store reads and writes
    // as an earlier release did, and names what is missing here, once.
    let private reconcile (dataSource: NpgsqlDataSource) (options: PostgresFactStoreOptions) : Async<FactTableShape> = async {
        let! usable = ask options dataSource
        StoreDatabase.orRefuse usable

        if options.SchemaMode = AutoMigrate then
            do! StoreDatabase.migrate StoreIdentity.observed dataSource (Sql.migration options.Table)

        let index = Sql.spanIndex options.Table
        use probe = dataSource.CreateCommand Sql.indexValid
        probe.Parameters.AddWithValue("index", index) |> ignore
        let! valid = probe.ExecuteScalarAsync() |> Async.AwaitTask
        let spanBounded = (valid :?> bool)

        if not spanBounded then
            Diagnostics.Trace.TraceWarning(
                sprintf
                    "[PostgresFactStore] Index '%s' on table '%s' is missing, or INVALID after a failed CONCURRENTLY build: a read that names a period scans every period of its series before the window. Build it with the DDL in the companion README (drop an invalid one first) and restart."
                    index
                    options.Table
            )

        let rowColumnCount () = async {
            use probe = dataSource.CreateCommand Sql.rowColumnCount
            probe.Parameters.AddWithValue("table", options.Table) |> ignore
            let! count = probe.ExecuteScalarAsync() |> Async.AwaitTask
            return unbox<int> count
        }

        let! present = rowColumnCount ()

        let! present =
            match options.SchemaMode with
            | AutoMigrate when present < 2 -> async {
                do! StoreDatabase.migrate StoreIdentity.observed dataSource (Sql.rowColumns options.Table)
                return! rowColumnCount ()
              }
            | _ -> async.Return present

        let rowColumns = present = 2

        if rowColumns && options.SchemaMode = AutoMigrate then
            try
                use cmd = Sql.schemaCommand dataSource (Sql.citationIndex options.Table)
                let! _ = cmd.ExecuteNonQueryAsync() |> Async.AwaitTask
                ()
            with ex ->
                Diagnostics.Trace.TraceWarning(
                    sprintf
                        "[PostgresFactStore] Index '%s' on table '%s' could not be built (%s): a citation join reads each cited fact from the table's heap. Build it with the DDL in the companion README (drop an invalid one first) and restart."
                        (Sql.citationIndexName options.Table)
                        options.Table
                        ex.Message
                )

        if not rowColumns then
            Diagnostics.Trace.TraceWarning(
                sprintf
                    "[PostgresFactStore] Table '%s' has no `disclosure` and `period_label` columns: writes leave them out and the fact browse reads every point of a series as a whole fact. Add them with the DDL in the companion README and restart."
                    options.Table
            )

        let! taintTable = StoreDatabase.tableExists dataSource (options.Table + "_taint")

        if not taintTable then
            Diagnostics.Trace.TraceWarning(
                sprintf
                    "[PostgresFactStore] Table '%s_taint' does not exist: the disclosure gate lists the scope per check. Provision it with the DDL in Sql.migration and restart."
                    options.Table
            )

        let ancestryReady () = async {
            use probe = dataSource.CreateCommand Sql.taintAncestryReady
            probe.Parameters.AddWithValue("table", options.Table) |> ignore
            let! ready = probe.ExecuteScalarAsync() |> Async.AwaitTask
            return unbox<bool> ready
        }

        let! ready = ancestryReady ()

        // An error here costs checks their shorter read and nothing else, so
        // it is named and not raised.
        let! taintEdges = async {
            if not (taintTable && rowColumns) then
                return false
            elif ready || options.SchemaMode <> AutoMigrate then
                return ready
            else
                try
                    do! StoreDatabase.migrate StoreIdentity.observed dataSource (Sql.taintAncestry options.Table)
                with ex ->
                    Diagnostics.Trace.TraceWarning ex.Message

                return! ancestryReady ()
        }

        if not taintEdges then
            Diagnostics.Trace.TraceWarning(
                sprintf
                    "[PostgresFactStore] The disclosure-taint edges of table '%s' are missing, incomplete or not granted to this role: a check under a taint-propagating policy reads its scope's whole index. Provision them with the DDL in Sql.taintAncestry (drop an invalid '%s' first) and restart."
                    options.Table
                    (Sql.unindexedIndex options.Table)
            )

        return {
            SpanBounded = spanBounded
            RowColumns = rowColumns
            TaintTable = taintTable
            TaintEdges = taintEdges
        }
    }

    let private build
        (dataSource: NpgsqlDataSource)
        (ownsDataSource: bool)
        (options: PostgresFactStoreOptions)
        (events: IEventStore)
        (registry: Grounding.IMetricRegistry option)
        (clock: unit -> DateTime)
        : PostgresFactStore =
        let firstUse = FirstUse(fun () -> reconcile dataSource options)
        new PostgresFactStore(dataSource, options, events, registry, clock, ownsDataSource, firstUse)

    /// Build a store over a data source the CALLER owns (a shared pool).
    /// Disposing the store leaves the data source open. Options are
    /// validated here and no connection is opened: the store's first use
    /// probes (or migrates) the schema, once, and answers a `StorageFault`
    /// where it cannot, which the next use tries again.
    ///
    /// `registry` supplies the D19 canonical-method selection, the
    /// registry-directed population ordering and the staleness policy —
    /// `None` behaves exactly as a registry-less `BlobFactStore`. `clock`
    /// stamps transaction time (`AsOf`).
    let createWithDataSource
        (dataSource: NpgsqlDataSource)
        (options: PostgresFactStoreOptions)
        (events: IEventStore)
        (registry: Grounding.IMetricRegistry option)
        (clock: unit -> DateTime)
        : PostgresFactStore =
        validated options |> orFail
        build dataSource false options events registry clock

    /// Build a store from a connection string, signing in as `signIn` says.
    /// The store owns the pooled `NpgsqlDataSource` it creates and disposes it
    /// with itself. Under a renewed credential, a connection string carrying
    /// a password is refused before anything is built.
    let createWithSignIn
        (connectionString: string)
        (signIn: PostgresSignIn)
        (options: PostgresFactStoreOptions)
        (events: IEventStore)
        (registry: Grounding.IMetricRegistry option)
        (clock: unit -> DateTime)
        : PostgresFactStore =
        validated options |> orFail
        let dataSource = PostgresSignIn.dataSource connectionString signIn |> orFail
        build dataSource true options events registry clock

    /// Build a store from a connection string, signing in as it says. The
    /// store owns the pooled `NpgsqlDataSource` it creates and disposes it
    /// with itself.
    let create
        (connectionString: string)
        (options: PostgresFactStoreOptions)
        (events: IEventStore)
        (registry: Grounding.IMetricRegistry option)
        (clock: unit -> DateTime)
        : PostgresFactStore =
        createWithSignIn connectionString PostgresSignIn.ConnectionString options events registry clock

/// The `PostgresFactStore` a composition composed, built when first resolved,
/// and whether the composed fact store serves facts from it, whatever decorates
/// it. A composition holding this whose store was never served composed
/// PostgreSQL and serves its facts from another store.
type internal PostgresFactStoreServed(build: unit -> PostgresFactStore) =
    let store = lazy (build ())
    let mutable served = false

    /// The store, recorded as the one the composed fact store serves from.
    member _.Serve() =
        served <- true
        store.Value

    /// The store facts are served from, when the composed fact store
    /// resolved it.
    member _.Store = if served then Some store.Value else None

/// Composition for `PostgresFactStore`.
module PostgresFactStoreCompose =

    /// Replace the composed fact store with a `PostgresFactStore` over
    /// `connectionString` — `FactsComposeOptions.StoreImplementation` with
    /// the store built when first resolved from the composed `IEventStore`, the
    /// metric registry when one is registered, and `DateTime.UtcNow` as the
    /// transaction-time clock. Every registration the fact tier builds over
    /// `IFactStore` (the evidence source, the disclosure gate, the resolver,
    /// the provenance graph, reactive recomputation, the fact tools) follows
    /// the replacement.
    ///
    /// Neither composing nor resolving the store opens a connection: its first
    /// use probes (or migrates) the schema. A boot preflight asks the database
    /// first and refuses the start, naming the store, when it cannot be reached
    /// or, under `VerifyOnly`, holds no table; a readiness check asks the same
    /// while the host runs. `ServerConfig.SkipPreflight` builds the host with
    /// no database in reach.
    ///
    /// Requires the fact tier (`ServerConfig.Stores.FactStore = FeatureMode.Enabled`);
    /// under `FeatureMode.Disabled` the app is returned unchanged. Compose it
    /// before the root's `FactsCompose.withOptions` when that declares
    /// `DelegateFacts` or `CoverageNarratives`, which decorate the store this
    /// replaces: composed after them it is refused (`CompositionRefused`, naming
    /// them), because it would discard the store they decorate. A root that
    /// declares neither may compose it before or after.
    ///
    /// ```fsharp
    /// ServerApp.empty
    /// |> ServerApp.withStorage blob
    /// |> PostgresFactStoreCompose.withPostgresFactStore connectionString PostgresFactStoreOptions.defaults
    /// |> FactsCompose.withOptions {
    ///     FactsComposeOptions.defaults with
    ///         DelegateFacts = [ "sku-sales" ]
    /// }
    /// |> ServerApp.run
    /// ```
    ///
    /// The store signs in as `signIn` says: `PostgresSignIn.fromSetting`
    /// reads the deployment's selection, so one composition signs in with a
    /// password in one deployment and with a renewed credential in another.
    /// Its schema mode is the one `TOOLUP_FACT_STORE_SCHEMA` selects where the
    /// deployment sets it (`PostgresFactSchemaMode.fromSetting`), read by the
    /// preflight and as the store is built, and otherwise the one `options`
    /// names; a value that selects neither refuses both before any statement is
    /// issued.
    let withPostgresFactStoreSignIn
        (connectionString: string)
        (signIn: PostgresSignIn)
        (options: PostgresFactStoreOptions)
        (app: ServerApp)
        : ServerApp =
        let store (sp: IServiceProvider) =
            sp.GetRequiredService<PostgresFactStoreServed>().Serve() :> IFactStore

        let deployed () =
            PostgresFactSchemaMode.fromSetting options.SchemaMode
            |> Result.map (fun mode -> { options with SchemaMode = mode })
            |> Result.mapError (fun problem -> "[PostgresFactStore] " + problem)

        let ask () = async {
            match deployed () with
            | Error problem -> return Error problem
            | Ok options -> return! PostgresFactStore.preflight connectionString signIn options
        }

        // Resolving the composed store records the PostgreSQL store it serves
        // from; one composed and then replaced is nothing to wait for.
        let ready (composed: PostgresFactStoreServed) =
            match composed.Store with
            | Some store -> store.Readiness()
            | None -> async.Return HealthChecks.Healthy

        // The store, the record an operator task reads to reach it through any
        // decorator composed over it (`FactsMigrateTask`), and what tells a
        // deployment its database is missing.
        let register (services: IServiceCollection) =
            services.AddSingleton<PostgresFactStoreServed>(
                Func<IServiceProvider, PostgresFactStoreServed>(fun sp ->
                    PostgresFactStoreServed(fun () ->
                        let options =
                            match deployed () with
                            | Ok options -> options
                            | Error problem -> raise (PostgresFactStoreException problem)

                        let registry =
                            match sp.GetService(typeof<Grounding.IMetricRegistry>) with
                            | :? Grounding.IMetricRegistry as r -> Some r
                            | _ -> None

                        PostgresFactStore.createWithSignIn
                            connectionString
                            signIn
                            options
                            (sp.GetRequiredService<IEventStore>())
                            registry
                            (fun () -> DateTime.UtcNow)))
            )
            |> StoreStart.register<IFactStore, PostgresFactStoreServed> StoreIdentity.observed options.Table ask ready

        let composed =
            app
            |> FactsCompose.withOptions {
                FactsComposeOptions.defaults with
                    StoreImplementation = Some(FactStoreReplacement.create "postgres" store)
            }

        match composed.Config.Stores.FactStore with
        | FeatureMode.Disabled -> composed
        | FeatureMode.Enabled ->
            composed
            |> ServerApp.addContribution (
                Contribution.service (ComponentId.forCompanionSlot "ToolUp.FactStores.Postgres") register
            )

    /// `withPostgresFactStoreSignIn` signing in as the connection string says.
    let withPostgresFactStore
        (connectionString: string)
        (options: PostgresFactStoreOptions)
        (app: ServerApp)
        : ServerApp =
        withPostgresFactStoreSignIn connectionString PostgresSignIn.ConnectionString options app