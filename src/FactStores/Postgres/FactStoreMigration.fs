// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

namespace ToolUp.FactStores.Postgres

open System
open System.Collections.Generic
open System.Text
open System.Text.Json
open Microsoft.Extensions.DependencyInjection
open Npgsql
open NpgsqlTypes
open ToolUp.Remoting.Json.SystemTextJson
open ToolUp.Platform
open ToolUp.Platform.ProviderExceptions
open Fuaran.Facts
open ToolUp.Facts
open ToolUp.Platform.Infra
open ToolUp.Platform.Config
open ToolUp.Platform.Jobs
open ToolUp.Platform.Compose

// ─── Migrating a BlobFactStore into the Postgres store ──
//
// A deployment that has run on `BlobFactStore` moves its facts into the
// table without losing history, and proves the copy faithful.
//
// **Why not `IFactStore.Assert`.** An assert stamps a NEW transaction time
// from the target's clock. Every AsOf read (law L4) depends on each fact's
// original `AsOf` and its `Supersedes` link, so a copy through `Assert`
// answers "what did we know at t" differently from the source — the live
// test pack pins that before it shows the import answering identically.
// The rows are therefore written raw, through the store's own row
// projection (`FactRow.write`, the one its write core uses), with the
// source's content address, transaction time, supersession link and head
// flag.
//
// **Per scope, in pages, resumably.** A scope's facts are read whole from
// `BlobFactStore.ExportScope` (the blob store itself reads a whole scope
// for a population read or an assert, so this is no larger than what it
// already does), checked (every chain linear, one head per lineage,
// transaction time strictly increasing along a chain, every fact under its
// canonical content address), ordered by
// (transaction time, content address) and written a page per transaction.
// Each page stages its rows with a binary COPY and inserts them with
// `ON CONFLICT (scope, fact_id) DO NOTHING`: the content-address primary
// key makes a replayed row a no-op, so a page written twice writes it
// once. The same transaction records the scope's progress in
// `<table>_migration`, so a run that is interrupted resumes after its last
// committed page, and a scope already verified over the same source facts
// (a digest of their content addresses) is skipped.
//
// **Verified.** After the copy, a differential check compares source and
// target: every row's presence, payload (the fact it reads back as, so a
// row in the legacy saved shape and one in the specification's encoding
// agree when they hold the same fact), transaction time, supersession
// column, lineage hash (recomputed from the stored payload, as the server
// computes it) and head flag; every lineage's chain as the target's
// columns walk it; and the AsOf reads of both stores at sampled
// transaction times. Each difference names its fact id. A source holding
// unreadable blobs the operator allowed cannot answer an AsOf read (the
// blob store fails a read over a blob that does not read), so its side of
// those reads is law L4 over the facts that did read: what a store holding
// exactly them answers.
//
// **Audit.** One `FactStoreMigrated` record per scope per run, under the
// reserved `_facts` source module, carrying the source, the target, the
// counts and the verification result. The per-fact `FactAsserted` history
// already lives in `IEventStore` and is not the fact store's to copy, so
// no per-fact event is re-emitted.
//
// **Bounded.** Reading a scope whole is what makes the source
// check and the differential possible — both need every fact of a lineage,
// and the differential also reads the scope's target rows whole — so the
// migration holds a scope's facts in memory twice over, with no bound of
// the blob store's own to lean on (it has none). A scope with more fact
// blobs than `MaxScopeFacts` (300,000 by default) is therefore refused
// before any fact is read, naming its count and the bound, rather than
// paged: a paged export alone would bound the copy and leave the check
// unbounded. An operator with the memory for a larger scope raises the
// bound for that run.
//
// Writers must be stopped while a scope migrates: the check is a snapshot
// comparison. Each page also takes the scope's exclusive write lock, so a
// Postgres-side writer that was not stopped waits rather than interleaves.

/// How `FactStoreMigration.migrate` pages, samples and names its source.
type FactStoreMigrationOptions = {
    /// Facts written per transaction — also the granularity a resumed run
    /// continues from.
    PageSize: int
    /// Transaction times the verification replays AsOf reads at, chosen
    /// evenly from the source's own; each is read at the instant and one
    /// tick before it, and "as of the end of time" is always read.
    AsOfSamples: int
    /// Migrate a scope whose source holds blobs that do not read, parse or
    /// sit under their own content address. `false` (the default) refuses
    /// such a scope and names each blob. The blob store fails every read of
    /// such a scope, so accepting them migrates the facts that do read, and
    /// the verification reads the source by law L4 over them — but that is an
    /// operator's decision, never a default.
    AllowUnreadableSource: bool
    /// The source's name in progress rows and audit records.
    SourceName: string
    /// The most fact blobs a scope may hold to be migrated or
    /// verified. A scope is read whole, and verified against its target
    /// rows read whole, so this bounds what one scope holds in memory; a
    /// larger scope is refused before any fact is read, naming its count.
    MaxScopeFacts: int
}

/// Defaults and validation for `FactStoreMigrationOptions`.
module FactStoreMigrationOptions =

    /// Pages of 1,000 facts, 16 sampled transaction times, unreadable
    /// source blobs refused, source named `BlobFactStore`, scopes of at
    /// most 300,000 facts.
    let defaults: FactStoreMigrationOptions = {
        PageSize = 1000
        AsOfSamples = 16
        AllowUnreadableSource = false
        SourceName = "BlobFactStore"
        MaxScopeFacts = 300_000
    }

    /// Every problem with `options`, empty when they are usable.
    let validate (options: FactStoreMigrationOptions) : string list = [
        if options.PageSize < 1 then
            sprintf "PageSize must be at least 1 (got %d)." options.PageSize
        if options.AsOfSamples < 0 then
            sprintf "AsOfSamples must not be negative (got %d)." options.AsOfSamples
        if String.IsNullOrWhiteSpace options.SourceName then
            "SourceName must not be empty."
        if options.MaxScopeFacts < 1 then
            sprintf "MaxScopeFacts must be at least 1 (got %d)." options.MaxScopeFacts
    ]

/// One way a migrated scope disagrees with its source, or the source with
/// itself — each names the fact (or blob, or lineage) it is about.
type MigrationDifference =
    /// A source fact with no target row.
    | MissingOnTarget of factId: string
    /// A target row with no source fact.
    | ExtraOnTarget of factId: string
    /// A target column that says something the source fact does not.
    | ColumnDiffers of factId: string * column: string * source: string * target: string
    /// The target's head flag disagrees with the source's supersession
    /// edges (a head is a fact no other fact supersedes).
    | HeadDiffers of factId: string * sourceHead: bool * targetHead: bool
    /// A lineage's chain, earliest first, as each side walks it — the
    /// source through `Supersedes`, the target from its head row through
    /// the `supersedes` column.
    | ChainDiffers of lineageHash: string * source: string list * target: string list
    /// An AsOf read (current heads, or the history listing) at `asOf`
    /// returns the fact on one side only.
    | AsOfReadDiffers of asOf: DateTime * factId: string * visibleOnSource: bool
    /// The source breaks a fact-base law, so its copy could not keep
    /// "one current head per lineage" or a linear chain.
    | InvalidSource of factId: string * reason: string
    /// A source blob that did not read, parse, or sit under its own id.
    | UnreadableSource of blobName: string * reason: string
    /// The scope holds more fact blobs than
    /// `FactStoreMigrationOptions.MaxScopeFacts`; nothing was read.
    | ScopeExceedsBound of
        /// The fact blobs the scope holds.
        factBlobs: int *
        /// The `MaxScopeFacts` the run was given.
        bound: int

/// Rendering for `MigrationDifference`.
module MigrationDifference =

    let private ids (xs: string list) = "[" + String.concat ", " xs + "]"

    /// One line naming the difference and the fact it is about.
    let describe (difference: MigrationDifference) : string =
        match difference with
        | MissingOnTarget id -> sprintf "fact %s: missing on the target" id
        | ExtraOnTarget id -> sprintf "fact %s: on the target but not the source" id
        | ColumnDiffers(id, column, source, target) ->
            sprintf "fact %s: column %s is %s on the source, %s on the target" id column source target
        | HeadDiffers(id, sourceHead, targetHead) ->
            sprintf "fact %s: head on the source %b, head on the target %b" id sourceHead targetHead
        | ChainDiffers(lineage, source, target) ->
            sprintf "lineage %s: chain %s on the source, %s on the target" lineage (ids source) (ids target)
        | AsOfReadDiffers(asOf, id, visibleOnSource) ->
            sprintf
                "fact %s: visible as of %s on the %s only"
                id
                (asOf.ToString("o"))
                (if visibleOnSource then "source" else "target")
        | InvalidSource(id, reason) -> sprintf "fact %s: invalid source: %s" id reason
        | UnreadableSource(blob, reason) -> sprintf "blob %s: unreadable source: %s" blob reason
        | ScopeExceedsBound(factBlobs, bound) ->
            sprintf
                "scope holds %d fact blobs, above the migration's bound of %d (MaxScopeFacts): a scope is read and verified whole, so it is refused before any fact is read; raise MaxScopeFacts for this run if the host has the memory"
                factBlobs
                bound

/// What happened to one scope.
type ScopeMigrationOutcome =
    /// Every row is on the target and the verification found no difference.
    | Verified
    /// An earlier run verified this scope over the same source facts;
    /// nothing was written and no audit record was added.
    | AlreadyVerified
    /// The verification found differences (the report lists them).
    | VerificationFailed
    /// The source breaks a fact-base law, or holds unreadable blobs; nothing
    /// was written.
    | SourceRefused
    /// A page failed to write; pages already committed stay, and the next
    /// run resumes after them.
    | CopyFailed of error: string
    /// A dry run (`FactStoreMigration.preview`) read and checked
    /// the source and found it migratable; nothing was written. `ResumedFrom`
    /// is what an earlier, interrupted run had already committed.
    | WouldMigrate

/// One scope's migration (or verification) result.
type ScopeMigrationReport = {
    /// The scope (the same id on both sides).
    Scope: string
    /// What happened.
    Outcome: ScopeMigrationOutcome
    /// Facts the source holds.
    SourceFacts: int
    /// Rows the target holds for the scope afterwards.
    TargetFacts: int
    /// Current heads (facts no other fact supersedes) in the source.
    Heads: int
    /// Distinct lineages in the source.
    Lineages: int
    /// Rows this run wrote. A replayed row writes nothing.
    Inserted: int
    /// Facts an earlier, interrupted run had already committed.
    ResumedFrom: int
    /// Rows this run offered that the target already held, so
    /// wrote nothing (a page replayed after an interruption).
    Skipped: int
    /// Every difference found, each naming its fact.
    Differences: MigrationDifference list
    /// The id of the `FactStoreMigrated` audit record this run
    /// wrote for the scope; `None` when it wrote none (a dry run, a
    /// verification, or a scope an earlier run already verified).
    AuditId: Guid option
}

/// The result of a migration (or verification) run over several scopes.
type FactStoreMigrationReport = {
    /// One entry per scope, in the order given.
    Scopes: ScopeMigrationReport list
} with

    /// Every scope verified, now or by an earlier run.
    member this.Passed =
        this.Scopes
        |> List.forall (fun s ->
            match s.Outcome with
            | Verified
            | AlreadyVerified
            | WouldMigrate -> true
            | _ -> false)

/// Payload of a `FactStoreMigrated` audit event — one per scope per run.
type FactStoreMigratedEvent = {
    /// The source's name (`FactStoreMigrationOptions.SourceName`).
    Source: string
    /// The target, as `postgres:<table>`.
    Target: string
    /// `verified`, `verification-failed`, `source-refused` or `copy-failed`.
    Verification: string
    /// Facts the source holds.
    SourceFacts: int
    /// Rows the target holds afterwards.
    TargetFacts: int
    /// Current heads in the source.
    Heads: int
    /// Distinct lineages in the source.
    Lineages: int
    /// Rows this run wrote.
    Inserted: int
    /// Facts an earlier run had already committed.
    ResumedFrom: int
    /// How many differences the verification found.
    Differences: int
    /// The first differences, or the copy error, as text.
    Detail: string
}

/// The statements the migration adds to the store's own.
/// Every one that reads or writes a scope's rows binds `@scope`.
module MigrationSql =

    /// The progress table beside the fact table.
    let progressTable (table: string) = table + "_migration"

    /// The staging table a page is copied into before it is inserted.
    [<Literal>]
    let StageTable = "toolup_fact_migration_stage"

    let private columns =
        "scope, fact_id, hierarchy, path, metric, period_from_ticks, period_to_ticks, method_identity, lineage_hash, as_of_ticks, as_of, supersedes, is_head, magnitude, payload"

    /// The progress table's idempotent DDL.
    let progressDdl (table: string) =
        $"""CREATE TABLE IF NOT EXISTS {progressTable table} (
    scope text PRIMARY KEY,
    source text NOT NULL,
    source_digest text NOT NULL,
    source_facts integer NOT NULL,
    copied integer NOT NULL,
    state text NOT NULL,
    detail text NULL,
    updated_at timestamptz NOT NULL
)"""

    /// One scope's progress row.
    let readProgress (table: string) =
        $"SELECT source_digest, copied, state FROM {progressTable table} WHERE scope = @scope"

    /// Record one scope's progress.
    let saveProgress (table: string) =
        $"""INSERT INTO {progressTable table} (scope, source, source_digest, source_facts, copied, state, detail, updated_at)
VALUES (@scope, @source, @digest, @facts, @copied, @state, @detail, now())
ON CONFLICT (scope) DO UPDATE SET source = EXCLUDED.source, source_digest = EXCLUDED.source_digest,
    source_facts = EXCLUDED.source_facts, copied = EXCLUDED.copied, state = EXCLUDED.state,
    detail = EXCLUDED.detail, updated_at = EXCLUDED.updated_at"""

    /// A page's staging table, dropped when its transaction ends.
    let stage (table: string) =
        $"CREATE TEMP TABLE {StageTable} (LIKE {table} INCLUDING DEFAULTS) ON COMMIT DROP"

    /// Insert the staged page; a row already stored (by content address)
    /// is left as it is and counts nothing.
    let insertStaged (table: string) =
        $"INSERT INTO {table} ({columns}) SELECT {columns} FROM {StageTable} ON CONFLICT (scope, fact_id) DO NOTHING"

    /// Every row of one scope, as the verification compares them.
    let targetRows (table: string) =
        $"SELECT fact_id, lineage_hash, as_of_ticks, supersedes, is_head, payload FROM {table} WHERE scope = @scope"

    /// Re-key one row: its id, its supersession link and its
    /// payload, which carries both. Like every per-row statement here it
    /// finds the row by its key whatever the table's statistics say
    /// (`Sql.scopeOnce`), so a scope the statistics have not counted is not
    /// walked once per row.
    let rekeyRow (table: string) =
        $"UPDATE {table} SET fact_id = @to, supersedes = @supersedes, payload = @payload WHERE scope = {Sql.scopeOnce} AND fact_id = @from"

    /// Drop a row whose migrated fact is already stored.
    let deleteRow (table: string) =
        $"DELETE FROM {table} WHERE scope = {Sql.scopeOnce} AND fact_id = @from"

    /// Move every row of one scope carrying lineage hash `@from` to `@to`.
    let internal relineage (table: string) =
        $"UPDATE {table} SET lineage_hash = @to WHERE scope = {Sql.scopeOnce} AND lineage_hash = @from"

    /// Drop the scope's disclosure-taint nodes held under `@ids`.
    let internal deleteTaintNodes (table: string) =
        $"DELETE FROM {table}_taint WHERE scope = @scope AND fact_id = ANY(@ids)"

    /// Write the scope's disclosure-taint nodes `@nodes` under `@ids`,
    /// replacing a node already held under one.
    let internal upsertTaintNodes (table: string) =
        $"INSERT INTO {table}_taint (scope, fact_id, node) SELECT @scope, t.f, t.n FROM unnest(@ids, @nodes) AS t(f, n) ON CONFLICT (scope, fact_id) DO UPDATE SET node = EXCLUDED.node"

    /// The statements that name a scope's rows, for the scope-binding check.
    let scopeBoundStatements (table: string) : string list = [
        readProgress table
        saveProgress table
        targetRows table
        rekeyRow table
        deleteRow table
        relineage table
        Sql.taintNodes table
        deleteTaintNodes table
        upsertTaintNodes table
    ]

/// What one lineage re-key over one scope did, or on a dry run would do.
type internal LineageMigrationReport = {
    ScopeId: string
    DryRun: bool
    /// Rows the scope held when the re-key read it.
    RowsRead: int
    /// Stored lineages whose hash moved.
    Lineages: int
    /// Rows those lineages held.
    Rows: int
}

module internal LineageMigrationReport =

    /// One line per scope, for an operator.
    let render (r: LineageMigrationReport) : string =
        let verb = if r.DryRun then "would move" else "moved"

        sprintf
            "%s: %d rows read, %s the lineage hash of %d rows in %d lineages"
            r.ScopeId
            r.RowsRead
            verb
            r.Rows
            r.Lineages

/// One target row, as the verification reads it.
type internal TargetRow = {
    FactId: string
    LineageHash: string
    AsOfTicks: int64
    Supersedes: string option
    IsHead: bool
    Payload: string
}

/// Migrating a `BlobFactStore` into a `PostgresFactStore`, and verifying
/// the copy. An operator entry point: `toolup facts migrate` runs it through
/// the composition root's `facts-migrate` task (`FactsMigrateTask`), so the
/// dependency-free CLI never carries Npgsql.
module FactStoreMigration =

    /// The audit event type — one per scope per run, under the reserved
    /// `_facts` source module.
    [<Literal>]
    let MigratedType = "FactStoreMigrated"

    let private jsonOptions = PlatformJson.options

    let private ordinal = StringComparer.Ordinal

    /// The fact-base laws a copy must be able to keep, checked over one
    /// scope's facts: content addresses are unique and canonical; a
    /// `Supersedes` link names a fact of the same lineage whose transaction
    /// time is strictly earlier; no fact is superseded twice; and each
    /// lineage has exactly one current head. Together these make every
    /// lineage one linear chain. Empty when the facts are a valid fact base.
    ///
    /// A fact the blob store holds under a pre-canonical content address is
    /// refused: a row is written in the specification's encoding, which
    /// cannot carry that address, so the copy would fail at its page and
    /// leave the pages before it written. The blob store's own id migration
    /// (`BlobFactStore.MigrateIds`) moves such a scope first.
    let validateSource (facts: Fact list) : MigrationDifference list =
        let byId = Dictionary<string, Fact>(ordinal)
        let differences = ResizeArray<MigrationDifference>()

        for f in facts do
            if byId.ContainsKey f.FactId then
                differences.Add(InvalidSource(f.FactId, "the content address occurs more than once"))
            else
                byId[f.FactId] <- f

            let canonical = Fact.computeFor f

            if canonical <> f.FactId then
                differences.Add(
                    InvalidSource(
                        f.FactId,
                        sprintf
                            "is stored under a pre-canonical content address (the frame gives %s); run the blob store's id migration (MigrateIds) first"
                            canonical
                    )
                )

        let successors = Dictionary<string, string>(ordinal)

        for f in facts do
            match f.Supersedes with
            | None -> ()
            | Some predecessor ->
                match byId.TryGetValue predecessor with
                | false, _ ->
                    differences.Add(
                        InvalidSource(f.FactId, sprintf "supersedes %s, which the scope does not hold" predecessor)
                    )
                | true, p ->
                    if FactRow.lineageHash p <> FactRow.lineageHash f then
                        differences.Add(
                            InvalidSource(f.FactId, sprintf "supersedes %s, a fact of another lineage" predecessor)
                        )

                    if f.AsOf <= p.AsOf then
                        differences.Add(
                            InvalidSource(
                                f.FactId,
                                sprintf
                                    "its transaction time does not exceed that of %s, which it supersedes"
                                    predecessor
                            )
                        )

                    match successors.TryGetValue predecessor with
                    | true, other ->
                        differences.Add(
                            InvalidSource(f.FactId, sprintf "supersedes %s, which %s also supersedes" predecessor other)
                        )
                    | _ -> successors[predecessor] <- f.FactId

        for lineage in facts |> List.groupBy FactRow.lineageHash do
            let heads =
                snd lineage
                |> List.filter (fun f -> not (successors.ContainsKey f.FactId))
                |> List.map _.FactId
                |> List.distinct

            if List.length heads > 1 then
                for h in heads do
                    differences.Add(
                        InvalidSource(h, sprintf "one of %d current heads of lineage %s" heads.Length (fst lineage))
                    )

        List.ofSeq differences

    // A digest of the scope's content addresses: facts are append-only, so
    // the same set of addresses is the same set of facts.
    let private digestOf (facts: Fact list) =
        facts
        |> List.map _.FactId
        |> List.sortWith (fun a b -> String.CompareOrdinal(a, b))
        |> String.concat "\n"
        |> Sha256.hexOfUtf8

    let private heads (facts: Fact list) =
        let superseded = HashSet<string>(facts |> List.choose _.Supersedes, ordinal)

        HashSet<string>(facts |> List.map _.FactId |> List.filter (superseded.Contains >> not), ordinal)

    // A chain, earliest first, walked back from `head` through `previous`.
    // Bounded by `limit` so a cyclic target cannot loop.
    let private walk (head: string) (previous: string -> string option) (limit: int) =
        let rec go (id: string) (acc: string list) (n: int) =
            if n > limit then
                List.rev acc
            else
                match previous id with
                | Some p -> go p (id :: acc) (n + 1)
                | None -> id :: acc

        go head [] 0

    let private command (target: PostgresFactStore) (sql: string) (conn: NpgsqlConnection) (tx: NpgsqlTransaction) =
        let cmd = new NpgsqlCommand(sql, conn, tx)

        if target.Options.CommandTimeoutSeconds > 0 then
            cmd.CommandTimeout <- target.Options.CommandTimeoutSeconds

        cmd

    let private add (cmd: NpgsqlCommand) (name: string) (kind: NpgsqlDbType) (value: obj) =
        cmd.Parameters.Add(NpgsqlParameter(name, kind, Value = value)) |> ignore

    // One scope's rows on an open connection (inside `tx` when one is given).
    let private readRowsOn
        (target: PostgresFactStore)
        (scope: string)
        (conn: NpgsqlConnection)
        (tx: NpgsqlTransaction)
        : Async<TargetRow list> =
        async {
            use cmd = command target (MigrationSql.targetRows target.Options.Table) conn tx
            add cmd "scope" NpgsqlDbType.Text scope
            use! reader = cmd.ExecuteReaderAsync() |> Async.AwaitTask
            let rows = ResizeArray<TargetRow>()

            let rec loop () = async {
                let! more = reader.ReadAsync() |> Async.AwaitTask

                if more then
                    rows.Add {
                        FactId = reader.GetString 0
                        LineageHash = reader.GetString 1
                        AsOfTicks = reader.GetInt64 2
                        Supersedes = if reader.IsDBNull 3 then None else Some(reader.GetString 3)
                        IsHead = reader.GetBoolean 4
                        Payload = reader.GetString 5
                    }

                    return! loop ()
            }

            do! loop ()
            return List.ofSeq rows
        }

    let private readTargetRows (target: PostgresFactStore) (scope: string) : Async<TargetRow list> = async {
        use! conn = target.OpenConnection()
        return! readRowsOn target scope conn null
    }

    // The instants the AsOf reads are compared at: `samples` of the
    // source's own transaction times, evenly spread, each read at the
    // instant and one tick before it, plus the end of time.
    let private sampleInstants (facts: Fact list) (samples: int) : DateTime list =
        let times =
            facts
            |> List.map (fun f -> Instant.toDateTime f.AsOf)
            |> List.distinct
            |> List.sort
            |> Array.ofList

        let picked =
            if samples = 0 || times.Length = 0 then
                []
            elif times.Length <= samples then
                List.ofArray times
            elif samples = 1 then
                [ times[times.Length - 1] ]
            else
                [ for i in 0 .. samples - 1 -> times[i * (times.Length - 1) / (samples - 1)] ]

        [
            for t in picked do
                if t > DateTime.MinValue then
                    t.AddTicks -1L

                t
            DateTime.MaxValue
        ]
        |> List.distinct

    let private readIds (read: FactQuery -> Async<Fact list>) (t: DateTime) (history: bool) = async {
        let! facts =
            read {
                FactQuery.all with
                    AsOf = Some t
                    IncludeSuperseded = history
            }

        return HashSet<string>(facts |> List.map _.FactId, ordinal)
    }

    // The ids a store holding exactly `facts` answers an AsOf read at `t`
    // with (law L4): every fact written by `t`, or, for a current-heads
    // read, those no fact written by `t` supersedes, resolved to each
    // metric's canonical method as a method-less read is.
    let private visibleIds
        (registry: Grounding.IMetricRegistry option)
        (facts: Fact list)
        (t: DateTime)
        (history: bool)
        : HashSet<string> =
        let at = Instant.ofDateTime t
        let written = facts |> List.filter (fun f -> f.AsOf <= at)

        let listed =
            if history then
                written
            else
                let superseded = HashSet<string>(written |> List.choose _.Supersedes, ordinal)

                written
                |> List.filter (fun f -> not (superseded.Contains f.FactId))
                |> FactCompetition.selectCanonical registry

        HashSet<string>(listed |> List.map _.FactId, ordinal)

    // The differential check: rows, columns, head flags, chains, AsOf reads.
    let private differential
        (source: BlobFactStore)
        (target: PostgresFactStore)
        (options: FactStoreMigrationOptions)
        (scope: string)
        (export: FactScopeExport)
        : Async<MigrationDifference list * int> =
        async {
            let facts = export.Facts
            let! rows = readTargetRows target scope
            let differences = ResizeArray<MigrationDifference>()
            let sourceById = Dictionary<string, Fact>(ordinal)

            for f in facts do
                sourceById[f.FactId] <- f

            let targetById = Dictionary<string, TargetRow>(ordinal)

            for r in rows do
                targetById[r.FactId] <- r

            let sourceHeads = heads facts

            for f in facts do
                match targetById.TryGetValue f.FactId with
                | false, _ -> differences.Add(MissingOnTarget f.FactId)
                | true, r ->
                    let column (name: string) (expected: string) (actual: string) =
                        if expected <> actual then
                            differences.Add(ColumnDiffers(f.FactId, name, expected, actual))

                    // The fact the row's payload holds against the source fact,
                    // both in the store's encoding: a payload in the legacy
                    // saved shape is the same fact as its specification
                    // rendering, so the comparison is of facts, not of text.
                    // A payload that does not read back is shown as stored.
                    let storedFact =
                        try
                            FactRow.serialise (FactRow.deserialise r.Payload)
                        with _ ->
                            r.Payload

                    column "payload" (FactRow.serialise f) storedFact
                    column "as_of_ticks" (string f.AsOf.Ticks) (string r.AsOfTicks)
                    column "supersedes" (defaultArg f.Supersedes "NULL") (defaultArg r.Supersedes "NULL")
                    // The row's lineage hash against what the server computes
                    // from the row it stored, not against this process's own
                    // copy arithmetic: a copy keyed on a machine whose zone
                    // moved its periods agrees with itself and with nothing
                    // else. A payload that does not read back is already a
                    // payload difference; the source fact stands in for it.
                    let recomputed =
                        try
                            FactRow.lineageHashOfPayload r.Payload
                        with _ ->
                            FactRow.lineageHash f

                    column "lineage_hash" recomputed r.LineageHash

                    let isHead = sourceHeads.Contains f.FactId

                    if isHead <> r.IsHead then
                        differences.Add(HeadDiffers(f.FactId, isHead, r.IsHead))

            for r in rows do
                if not (sourceById.ContainsKey r.FactId) then
                    differences.Add(ExtraOnTarget r.FactId)

            // Every chain, as each side walks it.
            let sourceChains =
                facts
                |> List.groupBy FactRow.lineageHash
                |> List.map (fun (lineage, members) ->
                    let chain =
                        match members |> List.filter (fun f -> sourceHeads.Contains f.FactId) with
                        | [ head ] ->
                            walk
                                head.FactId
                                (fun id ->
                                    match sourceById.TryGetValue id with
                                    | true, f -> f.Supersedes
                                    | _ -> None)
                                members.Length
                        | _ -> []

                    lineage, chain)
                |> Map.ofList

            let targetChains =
                rows
                |> List.groupBy _.LineageHash
                |> List.map (fun (lineage, members) ->
                    let chain =
                        match members |> List.filter _.IsHead with
                        | [ head ] ->
                            walk
                                head.FactId
                                (fun id ->
                                    match targetById.TryGetValue id with
                                    | true, r -> r.Supersedes
                                    | _ -> None)
                                members.Length
                        | _ -> []

                    lineage, chain)
                |> Map.ofList

            for lineage in Seq.append (Map.keys sourceChains) (Map.keys targetChains) |> Seq.distinct do
                let s = sourceChains |> Map.tryFind lineage |> Option.defaultValue []
                let t = targetChains |> Map.tryFind lineage |> Option.defaultValue []

                if s <> t then
                    differences.Add(ChainDiffers(lineage, s, t))

            // The AsOf reads, through each store's own read path. The blob
            // store fails a read over a blob that does not read, so a source
            // holding unreadable blobs the operator allowed is read by law L4
            // over the facts that did.
            for t in sampleInstants facts options.AsOfSamples do
                for history in [ false; true ] do
                    let! onSource =
                        if List.isEmpty export.Unreadable then
                            readIds (fun q -> source.QueryShard(scope, q)) t history
                        else
                            async.Return(visibleIds target.Registry facts t history)

                    let! onTarget = readIds (fun q -> target.QueryShard(scope, q)) t history

                    for id in onSource |> Seq.filter (onTarget.Contains >> not) |> Seq.sort do
                        differences.Add(AsOfReadDiffers(t, id, true))

                    for id in onTarget |> Seq.filter (onSource.Contains >> not) |> Seq.sort do
                        differences.Add(AsOfReadDiffers(t, id, false))

            return (differences |> Seq.distinct |> List.ofSeq), rows.Length
        }

    let private exec (cmd: NpgsqlCommand) = async {
        let! n = cmd.ExecuteNonQueryAsync() |> Async.AwaitTask
        return n
    }

    let private ensureProgressTable (target: PostgresFactStore) = async {
        use! conn = target.OpenConnection()
        use cmd = command target (MigrationSql.progressDdl target.Options.Table) conn null
        let! _ = exec cmd
        ()
    }

    let private readProgress (target: PostgresFactStore) (scope: string) = async {
        use! conn = target.OpenConnection()
        use cmd = command target (MigrationSql.readProgress target.Options.Table) conn null
        add cmd "scope" NpgsqlDbType.Text scope
        use! reader = cmd.ExecuteReaderAsync() |> Async.AwaitTask
        let! found = reader.ReadAsync() |> Async.AwaitTask

        if found then
            return Some(reader.GetString 0, reader.GetInt32 1, reader.GetString 2)
        else
            return None
    }

    let private bindProgress
        (cmd: NpgsqlCommand)
        (options: FactStoreMigrationOptions)
        (scope: string)
        (digest: string)
        (facts: int)
        (copied: int)
        (state: string)
        (detail: string)
        =
        add cmd "scope" NpgsqlDbType.Text scope
        add cmd "source" NpgsqlDbType.Text options.SourceName
        add cmd "digest" NpgsqlDbType.Text digest
        add cmd "facts" NpgsqlDbType.Integer facts
        add cmd "copied" NpgsqlDbType.Integer copied
        add cmd "state" NpgsqlDbType.Text state
        add cmd "detail" NpgsqlDbType.Text detail

    let private saveProgress
        (target: PostgresFactStore)
        (options: FactStoreMigrationOptions)
        (scope: string)
        (digest: string)
        (facts: int)
        (copied: int)
        (state: string)
        (detail: string)
        =
        async {
            use! conn = target.OpenConnection()
            use cmd = command target (MigrationSql.saveProgress target.Options.Table) conn null
            bindProgress cmd options scope digest facts copied state detail
            let! _ = exec cmd
            ()
        }

    // One page, one transaction: the scope's write lock, the staged COPY,
    // the conflict-free insert and the progress row commit together.
    let private writePage
        (target: PostgresFactStore)
        (options: FactStoreMigrationOptions)
        (scope: string)
        (digest: string)
        (total: int)
        (copiedAfter: int)
        (page: (Fact * bool) list)
        : Async<int> =
        async {
            let table = target.Options.Table
            use! conn = target.OpenConnection()
            use! tx = conn.BeginTransactionAsync().AsTask() |> Async.AwaitTask

            do! async {
                use lock = command target Sql.lockScopeExclusive conn tx
                add lock "scope" NpgsqlDbType.Text scope
                let! _ = exec lock
                use stage = command target (MigrationSql.stage table) conn tx
                let! _ = exec stage
                ()
            }

            do! async {
                use importer = conn.BeginBinaryImport(Sql.copyIn MigrationSql.StageTable)

                for f, isHead in page do
                    FactRow.write importer scope f isHead

                importer.Complete() |> ignore
            }

            let! inserted = async {
                use insert = command target (MigrationSql.insertStaged table) conn tx
                return! exec insert
            }

            do! async {
                use progress = command target (MigrationSql.saveProgress table) conn tx
                bindProgress progress options scope digest total copiedAfter "copying" ""
                let! _ = exec progress
                ()
            }

            do! tx.CommitAsync() |> Async.AwaitTask
            return inserted
        }

    let private audit
        (events: IEventStore)
        (target: PostgresFactStore)
        (options: FactStoreMigrationOptions)
        (report: ScopeMigrationReport)
        (detail: string)
        =
        let verification =
            match report.Outcome with
            | Verified
            | AlreadyVerified -> "verified"
            | VerificationFailed -> "verification-failed"
            | SourceRefused -> "source-refused"
            | CopyFailed _ -> "copy-failed"
            | WouldMigrate -> "would-migrate"

        let payload: FactStoreMigratedEvent = {
            Source = options.SourceName
            Target = "postgres:" + target.Options.Table
            Verification = verification
            SourceFacts = report.SourceFacts
            TargetFacts = report.TargetFacts
            Heads = report.Heads
            Lineages = report.Lineages
            Inserted = report.Inserted
            ResumedFrom = report.ResumedFrom
            Differences = report.Differences.Length
            Detail = detail
        }

        // The record's id rides back on the report, so an operator can find
        // the record a run wrote.
        async {
            let id = Guid.NewGuid()

            do!
                EventStore.writeOrRaise events {
                    Id = id
                    OccurredAt = DateTime.UtcNow
                    ScopeId = report.Scope
                    SourceModule = FactEvents.SourceModule
                    EventType = MigratedType
                    Payload = JsonSerializer.Serialize(payload, jsonOptions)
                }

            return { report with AuditId = Some id }
        }

    let private summarise (differences: MigrationDifference list) =
        let shown = differences |> List.truncate 10 |> List.map MigrationDifference.describe

        let more = differences.Length - shown.Length

        String.concat "; " shown
        + (if more > 0 then sprintf " (and %d more)" more else "")

    let private failOnInvalid (options: FactStoreMigrationOptions) =
        match FactStoreMigrationOptions.validate options with
        | [] -> ()
        | problems -> invalidArg "options" ("[FactStoreMigration] " + String.concat " " problems)

    let private baseReport (scope: string) (facts: Fact list) : ScopeMigrationReport = {
        Scope = scope
        Outcome = Verified
        SourceFacts = facts.Length
        TargetFacts = 0
        Heads = (heads facts).Count
        Lineages = facts |> List.map FactRow.lineageHash |> List.distinct |> List.length
        Inserted = 0
        ResumedFrom = 0
        Skipped = 0
        Differences = []
        AuditId = None
    }

    /// The refusal a scope of `factBlobs` fact blobs meets
    /// under `options`, if any.
    let scopeBound (options: FactStoreMigrationOptions) (factBlobs: int) : MigrationDifference option =
        if factBlobs > options.MaxScopeFacts then
            Some(ScopeExceedsBound(factBlobs, options.MaxScopeFacts))
        else
            None

    // A scope over the bound, refused before its facts are read.
    let private oversized (scope: string) (factBlobs: int) (refused: MigrationDifference) : ScopeMigrationReport = {
        baseReport scope [] with
            Outcome = SourceRefused
            SourceFacts = factBlobs
            Differences = [ refused ]
    }

    let private refusals (options: FactStoreMigrationOptions) (export: FactScopeExport) =
        let unreadable =
            if options.AllowUnreadableSource then
                []
            else
                export.Unreadable |> List.map UnreadableSource

        unreadable @ validateSource export.Facts

    // The read every non-writing pass makes first (`verify`, `preview`): the
    // scale bound, then the export and its refusals. `Error` is the scope's
    // finished `SourceRefused` report; `Ok` carries the export and the
    // scope's base report.
    let private checkSource (source: BlobFactStore) (options: FactStoreMigrationOptions) (scope: string) = async {
        let! factBlobs = source.CountScope scope

        match scopeBound options factBlobs with
        | Some refused -> return Error(oversized scope factBlobs refused)
        | None ->
            let! export = source.ExportScope scope
            let report = baseReport scope export.Facts

            match refusals options export with
            | _ :: _ as refused ->
                return
                    Error {
                        report with
                            Outcome = SourceRefused
                            Differences = refused
                    }
            | [] -> return Ok(export, report)
    }

    let private migrateScope
        (source: BlobFactStore)
        (target: PostgresFactStore)
        (events: IEventStore)
        (options: FactStoreMigrationOptions)
        (scope: string)
        : Async<ScopeMigrationReport> =
        async {
            let! factBlobs = source.CountScope scope

            match scopeBound options factBlobs with
            | Some refused ->
                let report = oversized scope factBlobs refused
                let detail = summarise [ refused ]
                do! saveProgress target options scope "" factBlobs 0 "source-refused" detail
                return! audit events target options report detail
            | None ->

                let! export = source.ExportScope scope
                let facts = export.Facts
                let digest = digestOf facts
                let report = baseReport scope facts
                let! progress = readProgress target scope

                match progress, refusals options export with
                | Some(recorded, copied, "verified"), [] when recorded = digest ->
                    return {
                        report with
                            Outcome = AlreadyVerified
                            TargetFacts = facts.Length
                            ResumedFrom = copied
                    }
                | _, (_ :: _ as refused) ->
                    let refusedReport = {
                        report with
                            Outcome = SourceRefused
                            Differences = refused
                    }

                    let detail = summarise refused
                    do! saveProgress target options scope digest facts.Length 0 "source-refused" detail
                    return! audit events target options refusedReport detail
                | _, [] ->
                    let resumeFrom =
                        match progress with
                        | Some(recorded, copied, _) when recorded = digest -> min copied facts.Length
                        | _ -> 0

                    let sourceHeads = heads facts

                    let pages =
                        facts
                        |> List.sortWith (fun a b ->
                            match compare a.AsOf.Ticks b.AsOf.Ticks with
                            | 0 -> String.CompareOrdinal(a.FactId, b.FactId)
                            | c -> c)
                        |> List.skip resumeFrom
                        |> List.map (fun f -> f, sourceHeads.Contains f.FactId)
                        |> List.chunkBySize options.PageSize

                    let copied = ref resumeFrom
                    let inserted = ref 0
                    let skipped = ref 0
                    let failure = ref None

                    for page in pages do
                        if failure.Value.IsNone then
                            let! outcome =
                                writePage target options scope digest facts.Length (copied.Value + page.Length) page
                                |> Async.Catch

                            match outcome with
                            | Choice1Of2 n ->
                                copied.Value <- copied.Value + page.Length
                                inserted.Value <- inserted.Value + n
                                skipped.Value <- skipped.Value + (page.Length - n)
                            | Choice2Of2 ex -> failure.Value <- Some(PostgresSignIn.describe ex)

                    let written = {
                        report with
                            Inserted = inserted.Value
                            ResumedFrom = resumeFrom
                            Skipped = skipped.Value
                    }

                    match failure.Value with
                    | Some message ->
                        let! rowsNow = readTargetRows target scope

                        let failed = {
                            written with
                                Outcome = CopyFailed message
                                TargetFacts = rowsNow.Length
                        }

                        let detail =
                            sprintf "page failed after %d of %d facts: %s" copied.Value facts.Length message

                        return! audit events target options failed detail
                    | None ->
                        let! differences, targetFacts = differential source target options scope export

                        let verified = {
                            written with
                                Outcome =
                                    if List.isEmpty differences then
                                        Verified
                                    else
                                        VerificationFailed
                                TargetFacts = targetFacts
                                Differences = differences
                        }

                        let state, detail =
                            if List.isEmpty differences then
                                "verified", ""
                            else
                                "verification-failed", summarise differences

                        do! saveProgress target options scope digest facts.Length copied.Value state detail
                        return! audit events target options verified detail
        }

    /// Migrate each scope from `source` into `target`, then verify it:
    /// rows written raw with their original content address, transaction
    /// time, supersession link and head flag; a page per transaction,
    /// resumable after an interruption; one `FactStoreMigrated` audit
    /// record per scope into `events` (no per-fact event). A scope an
    /// earlier run verified over the same source facts is skipped.
    ///
    /// Build `source` and `target` with the same metric registry (or both
    /// without): the verification compares their AsOf reads, and a
    /// registry decides the canonical-method selection those reads apply.
    /// Writers must be stopped for the duration. Scopes run one after
    /// another; one scope's failure does not stop the next. Raises
    /// `ArgumentException` for invalid options.
    let migrate
        (source: BlobFactStore)
        (target: PostgresFactStore)
        (events: IEventStore)
        (options: FactStoreMigrationOptions)
        (scopes: string list)
        : Async<FactStoreMigrationReport> =
        async {
            failOnInvalid options
            do! ensureProgressTable target
            let results = ResizeArray<ScopeMigrationReport>()

            for scope in scopes do
                let! result = migrateScope source target events options scope
                results.Add result

            return { Scopes = List.ofSeq results }
        }

    /// Verify each scope of `target` against `source` without writing
    /// anything — the same differential check `migrate` runs after its
    /// copy. Useful before switching the composition, and again after.
    let verify
        (source: BlobFactStore)
        (target: PostgresFactStore)
        (options: FactStoreMigrationOptions)
        (scopes: string list)
        : Async<FactStoreMigrationReport> =
        async {
            failOnInvalid options
            let results = ResizeArray<ScopeMigrationReport>()

            for scope in scopes do
                match! checkSource source options scope with
                | Error refused -> results.Add refused
                | Ok(export, report) ->
                    let! differences, targetFacts = differential source target options scope export

                    results.Add {
                        report with
                            Outcome =
                                if List.isEmpty differences then
                                    Verified
                                else
                                    VerificationFailed
                            TargetFacts = targetFacts
                            Differences = differences
                    }

            return { Scopes = List.ofSeq results }
        }

    // The progress row, or `None` when there is none — including when no
    // migration has ever run, so the progress table does not exist yet: a
    // dry run must not create it.
    let private tryReadProgress (target: PostgresFactStore) (scope: string) = async {
        let undefinedTable (ex: exn) =
            match ex with
            | ProviderException(p: PostgresException) -> p.SqlState = PostgresErrorCodes.UndefinedTable
            | _ -> false

        try
            return! readProgress target scope
        with ex when undefinedTable ex ->
            return None
    }

    /// A dry run of `migrate`: read and check each scope of
    /// `source` exactly as `migrate` does before it writes (the scale bound,
    /// unreadable blobs, the fact-base laws) and read the target's progress
    /// row, writing nothing to either store and no audit record. A
    /// migratable scope reports `WouldMigrate` (with `ResumedFrom` set when an
    /// interrupted run already committed pages over the same source facts), a
    /// scope an earlier run verified over the same source facts reports
    /// `AlreadyVerified`, and a scope `migrate` would refuse reports
    /// `SourceRefused` with each reason. Raises `ArgumentException` for
    /// invalid options.
    let preview
        (source: BlobFactStore)
        (target: PostgresFactStore)
        (options: FactStoreMigrationOptions)
        (scopes: string list)
        : Async<FactStoreMigrationReport> =
        async {
            failOnInvalid options
            let results = ResizeArray<ScopeMigrationReport>()

            for scope in scopes do
                match! checkSource source options scope with
                | Error refused -> results.Add refused
                | Ok(export, report) ->
                    let digest = digestOf export.Facts
                    let! progress = tryReadProgress target scope

                    let previewed =
                        match progress with
                        | Some(recorded, copied, "verified") when recorded = digest -> {
                            report with
                                Outcome = AlreadyVerified
                                TargetFacts = export.Facts.Length
                                ResumedFrom = copied
                          }
                        | Some(recorded, copied, _) when recorded = digest -> {
                            report with
                                Outcome = WouldMigrate
                                ResumedFrom = min copied export.Facts.Length
                          }
                        | _ -> { report with Outcome = WouldMigrate }

                    results.Add previewed

            return { Scopes = List.ofSeq results }
        }

    // Whether `table` exists, asked on an open connection inside `tx`.
    let private tableExistsOn
        (target: PostgresFactStore)
        (table: string)
        (conn: NpgsqlConnection)
        (tx: NpgsqlTransaction)
        : Async<bool> =
        async {
            use probe = command target Sql.tableRegclass conn tx
            add probe "table" NpgsqlDbType.Text table
            let! found = probe.ExecuteScalarAsync() |> Async.AwaitTask
            return not (isNull found || found = box DBNull.Value)
        }

    // The scope's disclosure-taint nodes on an open connection, inside `tx`;
    // `None` when the store's schema has no taint table.
    let private readTaintNodesOn
        (target: PostgresFactStore)
        (scope: string)
        (conn: NpgsqlConnection)
        (tx: NpgsqlTransaction)
        : Async<(string * DisclosureTaintNode) list option> =
        async {
            let table = target.Options.Table

            let! present = tableExistsOn target (table + "_taint") conn tx

            if not present then
                return None
            else
                use cmd = command target (Sql.taintNodes table) conn tx
                add cmd "scope" NpgsqlDbType.Text scope
                use! reader = cmd.ExecuteReaderAsync() |> Async.AwaitTask
                let nodes = ResizeArray<string * DisclosureTaintNode>()

                let rec loop () = async {
                    let! more = reader.ReadAsync() |> Async.AwaitTask

                    if more then
                        nodes.Add(
                            (reader.GetString 0,
                             JsonSerializer.Deserialize<DisclosureTaintNode>(reader.GetString 1, jsonOptions))
                        )

                        return! loop ()
                }

                do! loop ()
                return Some(List.ofSeq nodes)
        }

    // The scope's disclosure-taint nodes once the ids in `moves` have moved:
    // each node under its fact's new id, each `fact:` input naming a moved
    // fact following it, and two nodes landing on one id (a dropped copy and
    // the row kept under that id) joined, as the index joins them.
    let private rekeyTaint
        (moves: IReadOnlyDictionary<string, string>)
        (nodes: (string * DisclosureTaintNode) list)
        : Map<string, DisclosureTaintNode> =
        let moved (factId: string) =
            match moves.TryGetValue factId with
            | true, now -> now
            | _ -> factId

        let follow (input: string) =
            match FactInput.tryFactId input with
            | Some named -> FactInput.ofFactId (moved named)
            | None -> input

        let rekeyed =
            nodes
            |> List.map (fun (factId, node) ->
                moved factId,
                {
                    node with
                        Inputs = node.Inputs |> List.map follow
                })

        (DisclosureTaintIndex.ofEntries rekeyed).Nodes

    // Move the scope's disclosure-taint nodes with its rows, inside the
    // re-key's transaction: drop every node no longer held under its id and
    // write every node that moved or whose inputs did. A schema with no taint
    // table has nothing to move. The edges are not moved: the scope's mark
    // goes in the same transaction, so none of them is walked again and the
    // next whole-index read records them from the moved nodes.
    let private moveTaintNodes
        (target: PostgresFactStore)
        (scope: string)
        (moves: IReadOnlyDictionary<string, string>)
        (conn: NpgsqlConnection)
        (tx: NpgsqlTransaction)
        : Async<unit> =
        async {
            match! readTaintNodesOn target scope conn tx with
            | None -> ()
            | Some stored ->
                let table = target.Options.Table
                let held = (DisclosureTaintIndex.ofEntries stored).Nodes
                let rekeyed = rekeyTaint moves stored

                let gone =
                    held |> Map.keys |> Seq.filter (rekeyed.ContainsKey >> not) |> Array.ofSeq

                let written =
                    rekeyed
                    |> Map.toArray
                    |> Array.filter (fun (factId, node) -> held.TryFind factId <> Some node)

                if gone.Length > 0 then
                    use drop = command target (MigrationSql.deleteTaintNodes table) conn tx
                    add drop "scope" NpgsqlDbType.Text scope
                    add drop "ids" (NpgsqlDbType.Array ||| NpgsqlDbType.Text) gone
                    let! _ = exec drop
                    ()

                if written.Length > 0 then
                    use write = command target (MigrationSql.upsertTaintNodes table) conn tx
                    add write "scope" NpgsqlDbType.Text scope
                    add write "ids" (NpgsqlDbType.Array ||| NpgsqlDbType.Text) (Array.map fst written)

                    add
                        write
                        "nodes"
                        (NpgsqlDbType.Array ||| NpgsqlDbType.Text)
                        (written
                         |> Array.map (fun (_, node) -> JsonSerializer.Serialize(node, jsonOptions)))

                    let! _ = exec write
                    ()

                let! marks = tableExistsOn target (table + "_taint_scope") conn tx

                if marks then
                    use unmark = command target (Sql.unmarkTaintScope table) conn tx
                    add unmark "scope" NpgsqlDbType.Text scope
                    let! _ = exec unmark
                    ()
        }

    /// Move one scope's persisted fact ids onto the canonical
    /// frame, once: the Postgres half of `BlobFactStore.MigrateIds`, over
    /// the same plan (`FactIdMigration.plan`). Each fact whose stored id is
    /// not `Fact.computeFor` of its own fields has its row re-keyed —
    /// `fact_id`, `supersedes` and the payload's own `FactId` /
    /// `Supersedes`, the payload rewritten in the specification's encoding
    /// — and a fact whose id was current but whose
    /// predecessor moved has its link rewritten. Every other column is a
    /// projection of fields the migration does not change (the lineage
    /// hash, the head flag, the transaction time), so it stays as it is.
    /// The scope's disclosure-taint nodes move with the rows: each under its
    /// fact's new id, each `fact:` input a node names following the fact it
    /// names, and the node of a dropped duplicate row joined into the node
    /// kept under its id, so no node is left under an id the table no longer
    /// holds and the taint walk answers every fact as it did before.
    /// One transaction under the scope's exclusive write lock: the scope
    /// moves whole or not at all, and a second run plans nothing.
    ///
    /// `dryRun` reads and plans and writes nothing. A row whose payload
    /// names a different fact id than its `fact_id` column is refused,
    /// naming the row, before anything is written. Run it with the
    /// deployment's writers stopped.
    let migrateIds
        (target: PostgresFactStore)
        (scope: string)
        (dryRun: bool)
        : Async<Result<FactIdMigrationReport, string>> =
        async {
            let! rows = readTargetRows target scope
            // A row under a pre-canonical id does not read through the
            // verifying reader; this is the read that exists to re-key it.
            let stored =
                rows
                |> List.map (fun r ->
                    match FactIdMigrationRead.read r.Payload with
                    | Ok f -> r, f
                    | Error refusal -> invalidOp (sprintf "row %s: %s" r.FactId (Refusal.describe refusal)))

            match stored |> List.filter (fun (r, f) -> r.FactId <> f.FactId) with
            | _ :: _ as mismatched ->
                let named =
                    mismatched
                    |> List.map (fun (r, f) -> sprintf "%s (payload names %s)" r.FactId f.FactId)
                    |> String.concat "; "

                return
                    Error(
                        sprintf
                            "scope %s holds rows whose payload is another fact; nothing was migrated: %s"
                            scope
                            named
                    )
            | [] ->
                let facts = stored |> List.map snd
                let changes = FactIdMigration.plan facts
                let report = FactIdMigration.report scope dryRun facts.Length changes

                if dryRun || List.isEmpty changes then
                    return Ok report
                else
                    let table = target.Options.Table
                    let held = HashSet<string>(facts |> List.map _.FactId, ordinal)
                    use! conn = target.OpenConnection()
                    use! tx = conn.BeginTransactionAsync().AsTask() |> Async.AwaitTask

                    do! async {
                        use lock = command target Sql.lockScopeExclusive conn tx
                        add lock "scope" NpgsqlDbType.Text scope
                        let! _ = exec lock
                        ()
                    }

                    for before, after in changes do
                        if before.FactId <> after.FactId && held.Contains after.FactId then
                            // The migrated fact is already stored under its id
                            // (a duplicate copy): the old row goes.
                            use drop = command target (MigrationSql.deleteRow table) conn tx
                            add drop "scope" NpgsqlDbType.Text scope
                            add drop "from" NpgsqlDbType.Text before.FactId
                            let! _ = exec drop
                            ()
                        else
                            use rekey = command target (MigrationSql.rekeyRow table) conn tx
                            add rekey "scope" NpgsqlDbType.Text scope
                            add rekey "from" NpgsqlDbType.Text before.FactId
                            add rekey "to" NpgsqlDbType.Text after.FactId

                            add
                                rekey
                                "supersedes"
                                NpgsqlDbType.Text
                                (match after.Supersedes with
                                 | Some id -> box id
                                 | None -> box DBNull.Value)

                            add rekey "payload" NpgsqlDbType.Text (FactRow.serialise after)
                            let! _ = exec rekey
                            ()

                    let moves = Dictionary<string, string>(ordinal)

                    for before, after in changes do
                        if before.FactId <> after.FactId then
                            moves[before.FactId] <- after.FactId

                    if moves.Count > 0 then
                        do! moveTaintNodes target scope moves conn tx

                    do! tx.CommitAsync() |> Async.AwaitTask
                    return Ok report
        }

    // The lineage re-key's plan over one read of a scope: each stored hash
    // that moves, the hash it moves to and how many rows carry it. Refused
    // when a payload does not read back, when one stored lineage would split
    // into two, or when two would merge (or one would land on a hash a row
    // that is not moving already carries): each changes which facts share a
    // lineage, which is not a re-key.
    let private lineagePlan (rows: TargetRow list) : Result<(string * string * int) list, string> =
        let recomputed =
            rows
            |> List.map (fun r ->
                try
                    Ok(r, FactRow.lineageHashOfPayload r.Payload)
                with e ->
                    Error(sprintf "%s (%s)" r.FactId e.Message))

        match
            recomputed
            |> List.choose (fun x ->
                match x with
                | Error e -> Some e
                | Ok _ -> None)
        with
        | _ :: _ as unreadable ->
            Error(sprintf "rows whose payload does not read back: %s" (String.concat "; " unreadable))
        | [] ->
            let pairs =
                recomputed
                |> List.choose (fun x ->
                    match x with
                    | Ok p -> Some p
                    | Error _ -> None)

            let movingOld =
                pairs
                |> List.filter (fun (r, hash) -> r.LineageHash <> hash)
                |> List.map (fun (r, _) -> r.LineageHash)
                |> Set.ofList

            let byOld =
                pairs
                |> List.filter (fun (r, _) -> movingOld.Contains r.LineageHash)
                |> List.groupBy (fun (r, _) -> r.LineageHash)
                |> List.map (fun (old, members) -> old, members |> List.map snd |> List.distinct, members.Length)

            let staying =
                pairs
                |> List.filter (fun (r, _) -> not (movingOld.Contains r.LineageHash))
                |> List.map (fun (r, _) -> r.LineageHash)
                |> Set.ofList

            match byOld |> List.filter (fun (_, targets, _) -> targets.Length > 1) with
            | (old, targets, _) :: _ ->
                Error(
                    sprintf
                        "lineage %s would split into %d lineages (%s)"
                        old
                        targets.Length
                        (String.concat ", " targets)
                )
            | [] ->
                let moves = byOld |> List.map (fun (old, targets, n) -> old, List.head targets, n)

                let collision =
                    moves
                    |> List.groupBy (fun (_, into, _) -> into)
                    |> List.tryFind (fun (into, group) -> group.Length > 1 || staying.Contains into)

                match collision with
                | Some(into, _) -> Error(sprintf "lineage %s would merge two stored lineages" into)
                | None -> Ok moves

    /// Move one scope's stored lineage hashes onto what the server computes
    /// from each row's own payload (`FactRow.lineageHashOfPayload`): the
    /// repair for rows keyed on a machine whose zone moved their periods. The
    /// fact ids are `migrateIds`' to move; this rewrites `lineage_hash` only.
    /// Refused, naming why, before anything is written when a payload does
    /// not read back or the move would split or merge a lineage. One
    /// transaction under the scope's exclusive write lock, planned again
    /// under the lock and guarded the whole way: every move must touch
    /// exactly the rows it counted, each goes through a staging value so no
    /// two lineages ever share a head mid-move, and the scope is re-read
    /// before commit with every row on its recomputed hash, or nothing is
    /// kept. A second run plans nothing. `dryRun` reads, plans and writes
    /// nothing. Run it with the deployment's writers stopped.
    let internal migrateLineages
        (target: PostgresFactStore)
        (scope: string)
        (dryRun: bool)
        : Async<Result<LineageMigrationReport, string>> =
        async {
            let report (rowsRead: int) (moves: (string * string * int) list) = {
                ScopeId = scope
                DryRun = dryRun
                RowsRead = rowsRead
                Lineages = moves.Length
                Rows = moves |> List.sumBy (fun (_, _, n) -> n)
            }

            let refused (reason: string) =
                Error(sprintf "scope %s: %s; nothing was re-keyed" scope reason)

            let! rows = readTargetRows target scope

            match lineagePlan rows with
            | Error reason -> return refused reason
            | Ok moves when dryRun || List.isEmpty moves -> return Ok(report rows.Length moves)
            | Ok _ ->
                use! conn = target.OpenConnection()
                use! tx = conn.BeginTransactionAsync().AsTask() |> Async.AwaitTask

                do! async {
                    use lock = command target Sql.lockScopeExclusive conn tx
                    add lock "scope" NpgsqlDbType.Text scope
                    let! _ = exec lock
                    ()
                }

                let move (from: string) (into: string) (expected: int) = async {
                    use cmd = command target (MigrationSql.relineage target.Options.Table) conn tx
                    add cmd "scope" NpgsqlDbType.Text scope
                    add cmd "from" NpgsqlDbType.Text from
                    add cmd "to" NpgsqlDbType.Text into
                    let! moved = exec cmd

                    return
                        if moved = expected then
                            None
                        else
                            Some(sprintf "moving lineage %s touched %d rows, expected %d" from moved expected)
                }

                let rec moveAll (steps: (string * string * int) list) = async {
                    match steps with
                    | [] -> return None
                    | (from, into, n) :: rest ->
                        match! move from into n with
                        | Some problem -> return Some problem
                        | None -> return! moveAll rest
                }

                let staged (hash: string) = "rekey:" + hash

                // Planned again under the lock: the plan executed is the one
                // over the rows this transaction sees.
                let! locked = readRowsOn target scope conn tx

                let! outcome = async {
                    match lineagePlan locked with
                    | Error reason -> return Error reason
                    | Ok moves ->
                        match! moveAll (moves |> List.map (fun (old, next, n) -> old, staged next, n)) with
                        | Some problem -> return Error problem
                        | None ->
                            match! moveAll (moves |> List.map (fun (_, next, n) -> staged next, next, n)) with
                            | Some problem -> return Error problem
                            | None ->
                                let! after = readRowsOn target scope conn tx

                                match lineagePlan after with
                                | Ok [] -> return Ok moves
                                | Ok left ->
                                    return Error(sprintf "%d lineages still off their hash after the move" left.Length)
                                | Error reason -> return Error reason
                }

                match outcome with
                | Error problem ->
                    do! tx.RollbackAsync() |> Async.AwaitTask
                    return refused problem
                | Ok moves ->
                    do! tx.CommitAsync() |> Async.AwaitTask
                    return Ok(report locked.Length moves)
        }

    /// A process exit code for an operator host: `0` when every scope
    /// verified (or, on a dry run, would migrate), `1` otherwise.
    let exitCode (report: FactStoreMigrationReport) : int = if report.Passed then 0 else 1

    /// The report as text: one line per scope, then one line per
    /// difference, each naming its fact.
    let render (report: FactStoreMigrationReport) : string =
        let sb = StringBuilder()

        for s in report.Scopes do
            let outcome =
                match s.Outcome with
                | Verified -> "verified"
                | AlreadyVerified -> "already verified"
                | VerificationFailed -> "VERIFICATION FAILED"
                | SourceRefused -> "SOURCE REFUSED"
                | CopyFailed e -> "COPY FAILED: " + e
                | WouldMigrate -> "would migrate (dry run, nothing written)"

            let audit =
                match s.AuditId with
                | Some id -> sprintf ", audit record %O" id
                | None -> ""

            sb.AppendLine(
                sprintf
                    "%s: %s — %d source facts, %d target rows, %d heads, %d lineages, %d inserted, %d skipped as already present, resumed from %d, %d differences%s"
                    s.Scope
                    outcome
                    s.SourceFacts
                    s.TargetFacts
                    s.Heads
                    s.Lineages
                    s.Inserted
                    s.Skipped
                    s.ResumedFrom
                    s.Differences.Length
                    audit
            )
            |> ignore

            for d in s.Differences do
                sb.AppendLine("  " + MigrationDifference.describe d) |> ignore

        sb.ToString()

// ─── The migration as an operator task ─────────────────────────────
//
// `toolup facts migrate` runs the deployment's own composition root in its
// `--operator-task facts-migrate` startup mode, and this is the task it
// starts. Running inside the composition is the point: the blob backend is
// whichever storage companion the deployment composed, the Postgres
// connection string is the one the deployment resolves for its
// `withPostgresFactStore` (from its environment or secret store, never from
// a flag), and the event store that takes the audit record and the metric
// registry the verification reads are the deployment's own. The CLI that
// starts it stays dependency-free.

/// What `facts-migrate` does to each scope it is given.
[<RequireQualifiedAccess>]
type FactsMigrateMode =
    /// Copy and verify (`FactStoreMigration.migrate`).
    | Migrate
    /// Read and check the source, write nothing (`FactStoreMigration.preview`).
    | DryRun
    /// Compare an existing copy with its source, write nothing
    /// (`FactStoreMigration.verify`).
    | Verify
    /// Move persisted fact ids onto the canonical frame, in the
    /// blob store and in the Postgres table when one is composed
    /// (`BlobFactStore.MigrateIds`, `FactStoreMigration.migrateIds`), and
    /// the table's lineage hashes onto what the server computes from each
    /// row. With `dryRun`, plan and write nothing.
    | Ids of dryRun: bool

/// Which scopes `facts-migrate` runs over.
[<RequireQualifiedAccess>]
type FactsMigrateScopes =
    /// The scopes named with `--scope`, in the order given.
    | Named of string list
    /// Every scope the composition enumerates (`--all-scopes`): the composed
    /// `IScopeEnumerator`, else the team store, else the two well-known
    /// containers — the enumeration the blob store's scale guard counts.
    | All

/// A parsed `facts-migrate` invocation.
type FactsMigrateRequest = {
    Mode: FactsMigrateMode
    Scopes: FactsMigrateScopes
    Options: FactStoreMigrationOptions
}

/// The `facts-migrate` operator task.
module FactsMigrateTask =

    /// The name `--operator-task` and `toolup facts migrate` use.
    [<Literal>]
    let Name = "facts-migrate"

    /// The usage text a malformed invocation is answered with.
    let usage =
        String.concat "\n" [
            "facts-migrate (--scope <id>... | --all-scopes) [--dry-run | --verify | --ids]"
            "              [--max-scope-facts <n>] [--allow-unreadable-source]"
            "  --scope <id>               A scope to run over; repeatable."
            "  --all-scopes               Every scope the composition enumerates."
            "  --dry-run                  Read and check the source; write nothing."
            "  --verify                   Compare the existing copy with its source; write nothing."
            "  --ids                      Move persisted fact ids onto the canonical frame, and the"
            "                             table's lineage hashes onto their recomputed value (with"
            "                             --dry-run: plan only)."
            "  --max-scope-facts <n>      Raise the per-scope bound for this run."
            "  --allow-unreadable-source  Migrate scopes holding unreadable blobs (an operator's call)."
        ]

    /// Parse the task's own arguments.
    let parse (args: string list) : Result<FactsMigrateRequest, string> =
        let rec go (scopes: string list) (all: bool) (dry: bool) (verify: bool) (ids: bool) options args =
            match args with
            | [] ->
                match List.rev scopes, all with
                | [], false -> Error "name a scope (--scope <id>) or pass --all-scopes"
                | _ :: _, true -> Error "--scope and --all-scopes are exclusive"
                | named, _ ->
                    let mode =
                        match dry, verify, ids with
                        | _, true, true -> Error "--verify and --ids are exclusive"
                        | true, true, _ ->
                            Error "--dry-run and --verify are exclusive (--verify writes nothing already)"
                        | _, _, true -> Ok(FactsMigrateMode.Ids dry)
                        | true, _, _ -> Ok FactsMigrateMode.DryRun
                        | _, true, _ -> Ok FactsMigrateMode.Verify
                        | _ -> Ok FactsMigrateMode.Migrate

                    mode
                    |> Result.bind (fun mode ->
                        match FactStoreMigrationOptions.validate options with
                        | [] ->
                            Ok {
                                Mode = mode
                                Scopes =
                                    (if all then
                                         FactsMigrateScopes.All
                                     else
                                         FactsMigrateScopes.Named named)
                                Options = options
                            }
                        | problems -> Error(String.concat " " problems))
            | "--scope" :: id :: rest when not (id.StartsWith "--") -> go (id :: scopes) all dry verify ids options rest
            | "--scope" :: _ -> Error "--scope needs a scope id"
            | "--all-scopes" :: rest -> go scopes true dry verify ids options rest
            | "--dry-run" :: rest -> go scopes all true verify ids options rest
            | "--verify" :: rest -> go scopes all dry true ids options rest
            | "--ids" :: rest -> go scopes all dry verify true options rest
            | "--allow-unreadable-source" :: rest ->
                go
                    scopes
                    all
                    dry
                    verify
                    ids
                    {
                        options with
                            AllowUnreadableSource = true
                    }
                    rest
            | "--max-scope-facts" :: n :: rest ->
                match Int32.TryParse n with
                | true, value -> go scopes all dry verify ids { options with MaxScopeFacts = value } rest
                | _ -> Error(sprintf "--max-scope-facts needs a whole number (got '%s')" n)
            | [ "--max-scope-facts" ] -> Error "--max-scope-facts needs a whole number"
            | unknown :: _ -> Error(sprintf "unknown argument '%s'" unknown)

        go [] false false false false FactStoreMigrationOptions.defaults args

    let private header (request: FactsMigrateRequest) (scopes: string list) =
        let doing =
            match request.Mode with
            | FactsMigrateMode.Migrate -> "migrating"
            | FactsMigrateMode.DryRun -> "dry run — reading and checking, writing nothing —"
            | FactsMigrateMode.Verify -> "verifying, writing nothing —"
            | FactsMigrateMode.Ids true -> "planning the fact-id migration, writing nothing —"
            | FactsMigrateMode.Ids false -> "moving fact ids onto the canonical frame —"

        sprintf "facts-migrate: %s %d scope(s)\n" doing scopes.Length

    let private idsLeg (store: string) (render: 'r -> string) (results: Result<'r, string> list) =
        let lines =
            results
            |> List.map (function
                | Ok r -> sprintf "  %s %s" store (render r)
                | Error reason -> sprintf "  %s REFUSED: %s" store reason)

        lines, results |> List.exists Result.isError

    /// Run `request` over `scopes`: the report text and the process exit
    /// code — `0` when every scope verified (or would migrate, or moved its
    /// ids), `1` otherwise, `2` when the composition cannot run this mode.
    /// `target` is the composed Postgres store, `None` when the composition
    /// serves facts from elsewhere; only `--ids` runs without one.
    let run
        (source: BlobFactStore)
        (target: PostgresFactStore option)
        (events: IEventStore)
        (request: FactsMigrateRequest)
        (scopes: string list)
        : Async<string * int> =
        async {
            let head = header request scopes

            // The table's store makes its first use before anything is read or
            // written: `--ids` moves the blob store's ids first, and must not
            // when the table cannot be reached.
            match target with
            | Some t -> do! t.Prepare()
            | None -> ()

            match request.Mode, target with
            | FactsMigrateMode.Ids dryRun, _ ->
                let blob = ResizeArray()
                let table = ResizeArray()
                let lineages = ResizeArray()

                for scope in scopes do
                    let! moved = source.MigrateIds(scope, dryRun)
                    blob.Add moved

                    match target with
                    | Some t ->
                        let! rekeyed = FactStoreMigration.migrateIds t scope dryRun
                        table.Add rekeyed

                        // After the ids: the lineage hash is a projection of
                        // the row's payload, which the id move rewrites.
                        let! relineaged = FactStoreMigration.migrateLineages t scope dryRun
                        lineages.Add relineaged
                    | None -> ()

                let blobLines, blobRefused = idsLeg "blob" FactIdMigration.render (List.ofSeq blob)

                let tableLines, tableRefused =
                    idsLeg "postgres" FactIdMigration.render (List.ofSeq table)

                let lineageLines, lineageRefused =
                    idsLeg "postgres lineages" LineageMigrationReport.render (List.ofSeq lineages)

                let note =
                    match target with
                    | Some _ -> []
                    | None -> [ "  (no Postgres fact store is composed: the blob store only)" ]

                let text =
                    head + String.concat "\n" (blobLines @ tableLines @ lineageLines @ note) + "\n"

                return
                    text,
                    (if blobRefused || tableRefused || lineageRefused then
                         1
                     else
                         0)
            | _, None ->
                return
                    head
                    + "the composed fact store is not a PostgresFactStore: compose PostgresFactStoreCompose.withPostgresFactStore (and this task's FactStoreMigrationCompose.withFactsMigrateTask) in the composition root you run, then run again\n",
                    2
            | mode, Some t ->
                let! report =
                    match mode with
                    | FactsMigrateMode.DryRun -> FactStoreMigration.preview source t request.Options scopes
                    | FactsMigrateMode.Verify -> FactStoreMigration.verify source t request.Options scopes
                    | _ -> FactStoreMigration.migrate source t events request.Options scopes

                return head + FactStoreMigration.render report, FactStoreMigration.exitCode report
        }

    let private tryService<'T> (sp: IServiceProvider) : 'T option =
        match sp.GetService(typeof<'T>) with
        | :? 'T as s -> Some s
        | _ -> None

    /// The scopes the composition enumerates: the composed
    /// `IScopeEnumerator`, else the team store, else the two well-known
    /// containers (the order the blob store's scale guard reads them in).
    let listScopes (sp: IServiceProvider) : Async<string list> =
        match tryService<IScopeEnumerator> sp, tryService<TeamManagement.ITeamStore> sp with
        | Some enumerator, _ -> enumerator.ListScopes()
        | None, Some teams -> (ScopeEnumeration.fromTeamStore teams).ListScopes()
        | None, None -> async { return ScopeEnumeration.wellKnownContainers }

    /// Build the source and target from a composed provider and run. The
    /// source is the composed store when it is a `BlobFactStore`, else one
    /// built over the composed `IBlobStorage` with the defaults the fact
    /// tier composes it with. The target is the composed `IFactStore` when it
    /// is a `PostgresFactStore`, else the one
    /// `PostgresFactStoreCompose.withPostgresFactStore` recorded the composed
    /// store serving from, behind whatever decorates it (delegated tables,
    /// coverage narratives). A PostgreSQL store composed and not served from
    /// is refused, naming the store that is, before anything is read.
    let runComposed (sp: IServiceProvider) (args: string list) : Async<string * int> = async {
        match parse args with
        | Error problem -> return sprintf "facts-migrate: %s\n%s\n" problem usage, 2
        | Ok request ->
            let events = sp.GetRequiredService<IEventStore>()
            // Resolving the composed store records the PostgreSQL store it
            // serves from, so the record is read after it.
            let composed = tryService<IFactStore> sp
            let composedPostgres = tryService<PostgresFactStoreServed> sp

            let source =
                match composed with
                | Some(:? BlobFactStore as blob) -> blob
                | _ ->
                    BlobFactStore(
                        sp.GetRequiredService<BlobStorage.IBlobStorage>(),
                        events,
                        tryService<Grounding.IMetricRegistry> sp,
                        (fun () -> DateTime.UtcNow)
                    )

            let target =
                match composed with
                | Some(:? PostgresFactStore as table) -> Some table
                | _ -> composedPostgres |> Option.bind _.Store

            match composedPostgres, target with
            | Some _, None ->
                let servedBy =
                    composed
                    |> Option.map (fun store -> store.GetType().Name)
                    |> Option.defaultValue "none"

                return
                    sprintf
                        "facts-migrate: a Postgres fact store is composed, and the composed fact store (%s) does not serve facts from it: a store composed after it replaces it. Compose the PostgreSQL store as the one facts are served from, then run again; nothing was read or written\n"
                        servedBy,
                    2
            | _ ->
                let! scopes =
                    match request.Scopes with
                    | FactsMigrateScopes.Named named -> async { return named }
                    | FactsMigrateScopes.All -> listScopes sp

                return! run source target events request scopes
    }

    /// The registered task.
    let task: StartupModes.OperatorTask =
        StartupModes.OperatorTask(
            Name,
            "migrate a BlobFactStore into the composed PostgresFactStore, verify it, or move fact ids onto the canonical frame",
            runComposed
        )

/// Composition for the `facts-migrate` operator task.
module FactStoreMigrationCompose =

    /// Contribute the `facts-migrate` operator task, so
    /// `toolup facts migrate` (the `--operator-task facts-migrate` startup
    /// mode) can run against this composition. Registers nothing a normal
    /// boot reads: the task runs only when the process is started in that
    /// mode, and never binds a listener. Compose it beside
    /// `PostgresFactStoreCompose.withPostgresFactStore`; without a composed
    /// Postgres store only `--ids` runs.
    let withFactsMigrateTask (app: ServerApp) : ServerApp =
        let register (services: IServiceCollection) =
            services.AddSingleton<StartupModes.OperatorTask>(FactsMigrateTask.task)

        app
        |> ServerApp.addContribution (
            Contribution.service (ComponentId.forCompanionSlot "ToolUp.FactStores.Postgres") register
        )