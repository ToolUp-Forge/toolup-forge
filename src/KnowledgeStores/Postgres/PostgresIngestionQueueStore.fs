// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

/// Durable, multi-replica PostgreSQL `IIngestionQueueStore` backed by
/// `FOR UPDATE SKIP LOCKED` row leasing, exponential retry backoff,
/// dead-letter transitions, scope-filtered depth metrics, and DSR scope
/// erasure — with zero Redis dependency.
module ToolUp.KnowledgeStores.Postgres.PostgresIngestionQueueStore

open System
open System.Text.Json
open Npgsql
open NpgsqlTypes
open ToolUp.Platform.VectorKnowledgeTypes
open ToolUp.Remoting.Json.SystemTextJson
open ToolUp.RAG.IngestionTypes
open ToolUp.KnowledgeStores.Postgres.KnowledgeStoreSchema

/// Snapshot of queue depth and status counts, optionally filtered to one scope.
type IngestionQueueMetrics = {
    /// Jobs waiting to be claimed (not leased, not dead-lettered).
    Pending: int
    /// Jobs currently held under a worker lease.
    InFlight: int
    /// Jobs parked in dead-letter state after exhausting their delivery budget.
    DeadLettered: int
}

/// One dead-lettered job inspected for operator triage.
type DeadLetteredIngestionJob = {
    /// Store-assigned job identifier.
    JobId: Guid
    /// Canonical `VectorScope.key` for the job.
    Scope: string
    /// Document identifier carried by the job.
    DocumentId: string
    /// Number of delivery attempts consumed before dead-lettering.
    Attempts: int
    /// Reason recorded when the job transitioned to dead-letter state.
    Reason: string
    /// UTC timestamp when the job was dead-lettered.
    DeadLetteredAt: DateTimeOffset
    /// Deserialised job payload, or `None` if stored JSON could not be decoded.
    Job: DocumentIngestionJob option
}

/// SQL statements issued by `PostgresIngestionQueueStore`, exposed so structural
/// tests can verify the `FOR UPDATE SKIP LOCKED` and partial-index predicates
/// without a live server.
[<RequireQualifiedAccess>]
module Sql =

    /// Insert a job only when active (non-dead-lettered) depth is below `@capacity`.
    let enqueue (o: PostgresIngestionQueueOptions) : string =
        $"""INSERT INTO {o.TableName} (job_id, scope, document_id, payload)
SELECT @job_id, @scope, @document_id, @payload::jsonb
WHERE (SELECT count(*) FROM {o.TableName} WHERE dead_letter_reason IS NULL) < @capacity"""

    /// Atomically claim the earliest ready job using `FOR UPDATE SKIP LOCKED`.
    let claim (o: PostgresIngestionQueueOptions) : string =
        $"""WITH next_job AS (
    SELECT job_id
    FROM {o.TableName}
    WHERE dead_letter_reason IS NULL
      AND lease_id IS NULL
      AND available_at <= now()
    ORDER BY available_at ASC, enqueued_at ASC, job_id ASC
    LIMIT 1
    FOR UPDATE SKIP LOCKED
)
UPDATE {o.TableName} q
SET lease_id = @lease_id,
    lease_expires_at = now() + make_interval(secs => @lease_seconds),
    attempts = q.attempts + 1
FROM next_job
WHERE q.job_id = next_job.job_id
RETURNING q.lease_id, q.attempts, q.payload::text"""

    /// Permanently remove an acknowledged job.
    let complete (o: PostgresIngestionQueueOptions) : string =
        $"DELETE FROM {o.TableName} WHERE lease_id = @lease_id"

    /// Extend a live lease's expiry window.
    let renewLease (o: PostgresIngestionQueueOptions) : string =
        $"""UPDATE {o.TableName}
SET lease_expires_at = now() + make_interval(secs => @lease_seconds)
WHERE lease_id = @lease_id
  AND dead_letter_reason IS NULL"""

    /// Release a lease: transition to dead-letter when `attempts >= @max_attempts`,
    /// otherwise schedule redelivery with exponential backoff.
    let release (o: PostgresIngestionQueueOptions) : string =
        $"""UPDATE {o.TableName}
SET lease_id = NULL,
    lease_expires_at = NULL,
    dead_letter_reason = CASE WHEN attempts >= @max_attempts THEN @reason ELSE NULL END,
    dead_lettered_at = CASE WHEN attempts >= @max_attempts THEN now() ELSE NULL END,
    available_at = CASE
        WHEN attempts >= @max_attempts THEN available_at
        WHEN @initial_backoff_seconds <= 0 THEN now()
        ELSE now() + make_interval(secs => least(@max_backoff_seconds, @initial_backoff_seconds * power(2.0, greatest(0, attempts - 1))))
    END
WHERE lease_id = @lease_id
  AND dead_letter_reason IS NULL"""

    /// Reclaim all expired leases left behind by crashed workers, dead-lettering
    /// any job that exhausted `@max_attempts` and re-queuing the rest with
    /// exponential backoff.
    let reclaimExpired (o: PostgresIngestionQueueOptions) : string =
        $"""UPDATE {o.TableName}
SET lease_id = NULL,
    lease_expires_at = NULL,
    dead_letter_reason = CASE WHEN attempts >= @max_attempts THEN @reason ELSE NULL END,
    dead_lettered_at = CASE WHEN attempts >= @max_attempts THEN now() ELSE NULL END,
    available_at = CASE
        WHEN attempts >= @max_attempts THEN available_at
        WHEN @initial_backoff_seconds <= 0 THEN now()
        ELSE now() + make_interval(secs => least(@max_backoff_seconds, @initial_backoff_seconds * power(2.0, greatest(0, attempts - 1))))
    END
WHERE dead_letter_reason IS NULL
  AND lease_id IS NOT NULL
  AND lease_expires_at <= now()"""

    /// Count active (pending + in-flight) jobs; dead-lettered jobs are excluded.
    let depth (o: PostgresIngestionQueueOptions) : string =
        $"SELECT count(*) FROM {o.TableName} WHERE dead_letter_reason IS NULL"

    /// Pending, in-flight and dead-lettered counts, optionally filtered by scope.
    let metrics (o: PostgresIngestionQueueOptions) : string =
        $"""SELECT
    count(*) FILTER (WHERE dead_letter_reason IS NULL AND lease_id IS NULL) AS pending,
    count(*) FILTER (WHERE dead_letter_reason IS NULL AND lease_id IS NOT NULL) AS in_flight,
    count(*) FILTER (WHERE dead_letter_reason IS NOT NULL) AS dead_lettered
FROM {o.TableName}
WHERE (@scope::text IS NULL OR scope = @scope::text)"""

    /// List dead-lettered jobs, optionally filtered by scope.
    let listDeadLetters (o: PostgresIngestionQueueOptions) : string =
        $"""SELECT job_id, scope, document_id, attempts, dead_letter_reason, dead_lettered_at, payload::text
FROM {o.TableName}
WHERE dead_letter_reason IS NOT NULL
  AND (@scope::text IS NULL OR scope = @scope::text)
ORDER BY dead_lettered_at DESC, job_id ASC
LIMIT @limit"""

    /// Delete every queued, in-flight or dead-lettered job belonging to `@scope`
    /// (DSR scope erasure).
    let eraseScope (o: PostgresIngestionQueueOptions) : string =
        $"DELETE FROM {o.TableName} WHERE scope = @scope"

let private jsonOptions = PlatformJson.options

let private encodeJob (job: DocumentIngestionJob) : string =
    JsonSerializer.Serialize(job, jsonOptions)

let private tryDecodeJob (json: string) : DocumentIngestionJob option =
    if String.IsNullOrWhiteSpace json then
        None
    else
        try
            let job = JsonSerializer.Deserialize<DocumentIngestionJob>(json, jsonOptions)
            if isNull (box job) then None else Some job
        with _ ->
            None

/// Durable PostgreSQL `IIngestionQueueStore` backed by `FOR UPDATE SKIP LOCKED`.
type PostgresIngestionQueueStore
    internal (dataSource: NpgsqlDataSource, options: PostgresIngestionQueueOptions, ownsDataSource: bool) =

    let configure (cmd: NpgsqlCommand) =
        if options.CommandTimeoutSeconds > 0 then
            cmd.CommandTimeout <- options.CommandTimeoutSeconds

        cmd

    let add (cmd: NpgsqlCommand) (name: string) (value: obj) =
        cmd.Parameters.AddWithValue(name, value) |> ignore

    let addNullableText (cmd: NpgsqlCommand) (name: string) (value: string option) =
        let p = cmd.Parameters.Add(name, NpgsqlDbType.Text)

        p.Value <-
            match value with
            | Some s -> box s
            | None -> box DBNull.Value

    let releaseCore (leaseId: string) (reason: string) : Async<unit> = async {
        if not (String.IsNullOrWhiteSpace leaseId) then
            use cmd = dataSource.CreateCommand(Sql.release options) |> configure
            add cmd "lease_id" leaseId
            add cmd "max_attempts" options.MaxDeliveryAttempts
            add cmd "reason" reason
            add cmd "initial_backoff_seconds" options.InitialRetryBackoff.TotalSeconds
            add cmd "max_backoff_seconds" options.MaxRetryBackoff.TotalSeconds
            let! _ = cmd.ExecuteNonQueryAsync() |> Async.AwaitTask
            ()
    }

    /// The validated options this store runs with.
    member _.Options = options

    /// Connectivity probe for health checks.
    member _.Probe() : Async<unit> = async {
        use cmd = dataSource.CreateCommand "SELECT 1" |> configure
        let! _ = cmd.ExecuteScalarAsync() |> Async.AwaitTask
        return ()
    }

    /// Extend the lease expiry for an in-flight job. Returns `true` when the
    /// lease is still active and was renewed, `false` if already completed,
    /// released, or dead-lettered.
    member _.RenewLease(leaseId: string, leaseDuration: TimeSpan) : Async<bool> = async {
        if String.IsNullOrWhiteSpace leaseId then
            return false
        else
            use cmd = dataSource.CreateCommand(Sql.renewLease options) |> configure
            add cmd "lease_id" leaseId
            add cmd "lease_seconds" (max 0.001 leaseDuration.TotalSeconds)
            let! updated = cmd.ExecuteNonQueryAsync() |> Async.AwaitTask
            return updated > 0
    }

    /// Release a lease with an explicit reason recorded if the job transitions
    /// to dead-letter state.
    member _.ReleaseWithReason(leaseId: string, reason: string) : Async<unit> =
        let effectiveReason =
            if String.IsNullOrWhiteSpace reason then
                "released after max delivery attempts"
            else
                reason

        releaseCore leaseId effectiveReason

    /// Read pending, in-flight and dead-lettered counts, optionally filtered to
    /// one `VectorScope`.
    member _.Metrics(?scope: VectorScope) : Async<IngestionQueueMetrics> = async {
        use cmd = dataSource.CreateCommand(Sql.metrics options) |> configure
        addNullableText cmd "scope" (scope |> Option.map VectorScope.key)
        use! reader = cmd.ExecuteReaderAsync() |> Async.AwaitTask

        let! hasRow = reader.ReadAsync() |> Async.AwaitTask

        if hasRow then
            return {
                Pending = reader.GetInt32 0
                InFlight = reader.GetInt32 1
                DeadLettered = reader.GetInt32 2
            }
        else
            return {
                Pending = 0
                InFlight = 0
                DeadLettered = 0
            }
    }

    /// List dead-lettered jobs (newest first), optionally filtered to one
    /// `VectorScope` and capped at `limit` (default 100).
    member _.ListDeadLetters(?scope: VectorScope, ?limit: int) : Async<DeadLetteredIngestionJob list> = async {
        let effectiveLimit = max 1 (defaultArg limit 100)
        use cmd = dataSource.CreateCommand(Sql.listDeadLetters options) |> configure
        addNullableText cmd "scope" (scope |> Option.map VectorScope.key)
        add cmd "limit" effectiveLimit
        use! reader = cmd.ExecuteReaderAsync() |> Async.AwaitTask
        let rows = ResizeArray<DeadLetteredIngestionJob>()

        let mutable hasRow = true

        while hasRow do
            let! next = reader.ReadAsync() |> Async.AwaitTask
            hasRow <- next

            if hasRow then
                rows.Add {
                    JobId = reader.GetGuid 0
                    Scope = reader.GetString 1
                    DocumentId = reader.GetString 2
                    Attempts = reader.GetInt32 3
                    Reason = reader.GetString 4
                    DeadLetteredAt = reader.GetFieldValue<DateTimeOffset> 5
                    Job = tryDecodeJob (reader.GetString 6)
                }

        return List.ofSeq rows
    }

    /// Erase every pending, in-flight and dead-lettered job belonging to `scope`
    /// (DSR scope erasure). Returns the number of deleted rows.
    member _.EraseScope(scope: VectorScope) : Async<int> = async {
        use cmd = dataSource.CreateCommand(Sql.eraseScope options) |> configure
        add cmd "scope" (VectorScope.key scope)
        return! cmd.ExecuteNonQueryAsync() |> Async.AwaitTask
    }

    interface IIngestionQueueStore with
        member _.Name = "postgres"

        member _.Enqueue(job: DocumentIngestionJob, capacity: int) = async {
            if capacity <= 0 then
                return false
            else
                use cmd = dataSource.CreateCommand(Sql.enqueue options) |> configure
                add cmd "job_id" (Guid.NewGuid())
                add cmd "scope" (VectorScope.key job.Scope)
                add cmd "document_id" job.DocumentId
                add cmd "payload" (encodeJob job)
                add cmd "capacity" capacity
                let! inserted = cmd.ExecuteNonQueryAsync() |> Async.AwaitTask
                return inserted > 0
        }

        member _.Claim(leaseDuration: TimeSpan) = async {
            let leaseId = Guid.NewGuid().ToString "N"
            use cmd = dataSource.CreateCommand(Sql.claim options) |> configure
            add cmd "lease_id" leaseId
            add cmd "lease_seconds" (max 0.001 leaseDuration.TotalSeconds)
            use! reader = cmd.ExecuteReaderAsync() |> Async.AwaitTask

            let! hasRow = reader.ReadAsync() |> Async.AwaitTask

            if hasRow then
                let claimedLeaseId = reader.GetString 0
                let attempts = reader.GetInt32 1
                let payloadJson = reader.GetString 2

                match tryDecodeJob payloadJson with
                | Some job ->
                    return
                        Some {
                            LeaseId = claimedLeaseId
                            Job = job
                            Attempt = attempts
                        }
                | None ->
                    // Corrupt payload: park it immediately so workers do not loop on it.
                    do! releaseCore claimedLeaseId "corrupt job payload"
                    return None
            else
                return None
        }

        member _.Complete(leaseId: string) = async {
            if not (String.IsNullOrWhiteSpace leaseId) then
                use cmd = dataSource.CreateCommand(Sql.complete options) |> configure
                add cmd "lease_id" leaseId
                let! _ = cmd.ExecuteNonQueryAsync() |> Async.AwaitTask
                ()
        }

        member _.Release(leaseId: string) =
            releaseCore leaseId "released after max delivery attempts"

        member _.ReclaimExpired() = async {
            use cmd = dataSource.CreateCommand(Sql.reclaimExpired options) |> configure
            add cmd "max_attempts" options.MaxDeliveryAttempts
            add cmd "reason" "lease expired after max delivery attempts"
            add cmd "initial_backoff_seconds" options.InitialRetryBackoff.TotalSeconds
            add cmd "max_backoff_seconds" options.MaxRetryBackoff.TotalSeconds
            return! cmd.ExecuteNonQueryAsync() |> Async.AwaitTask
        }

        member _.Depth() = async {
            use cmd = dataSource.CreateCommand(Sql.depth options) |> configure
            let! result = cmd.ExecuteScalarAsync() |> Async.AwaitTask
            return Convert.ToInt32 result
        }

    interface IDisposable with
        member _.Dispose() =
            if ownsDataSource then
                dataSource.Dispose()

let private validateOrFail (options: PostgresIngestionQueueOptions) =
    match PostgresIngestionQueueOptions.validate options with
    | Ok() -> ()
    | Error message -> fail ("[KnowledgeStore] " + message)

/// Create a queue store over a shared `NpgsqlDataSource` owned by the caller.
/// The data source is not disposed when the store is disposed.
let createWithDataSource
    (dataSource: NpgsqlDataSource)
    (options: PostgresIngestionQueueOptions)
    : PostgresIngestionQueueStore =
    validateOrFail options
    reconcileQueue dataSource options |> Async.RunSynchronously
    new PostgresIngestionQueueStore(dataSource, options, false)

/// Create a queue store over its own `NpgsqlDataSource`, disposed with the store.
let create (connectionString: string) (options: PostgresIngestionQueueOptions) : PostgresIngestionQueueStore =
    validateOrFail options

    if String.IsNullOrWhiteSpace connectionString then
        fail
            "[KnowledgeStore] The connection string is empty. Supply it from ISecretStore / configuration at compose time."

    let dataSource =
        try
            NpgsqlDataSource.Create connectionString
        with ex ->
            fail (sprintf "[KnowledgeStore] The connection string could not be parsed: %s" ex.Message)

    try
        reconcileQueue dataSource options |> Async.RunSynchronously
        new PostgresIngestionQueueStore(dataSource, options, true)
    with _ ->
        dataSource.Dispose()
        reraise ()