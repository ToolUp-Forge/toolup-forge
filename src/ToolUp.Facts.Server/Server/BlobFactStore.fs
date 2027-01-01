// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

namespace ToolUp.Facts

open Fuaran.Facts
open ToolUp.Facts
open System
open System.Collections.Generic
open System.Text
open System.Text.Json
open System.Threading
open ToolUp.Remoting.Json.SystemTextJson
open ToolUp.Platform
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.Infra

// ─── BlobFactStore ───────────────────────────────────────
//
// The default `IFactStore` — each fact is one immutable JSON blob at
// `<scope>/_facts/{factId}.json`. Append-only and **distributed-ready**:
// the blobs are the only truth, the content-addressed id makes writes
// idempotent, and replicas over one shared blob backend converge. What the
// store holds in memory across calls is derived and never needed (GP 12
// rule 4): the metric surface's parse cache, which answers only under a
// census just listed, and a scope's last complete listing, which may be
// behind another writer by at most `FactIndexListings.Bound`.
//
// Below the point-read index threshold every read scans the
// blobs under the scope's `_facts/` prefix (O(n) downloads per query /
// assert), which is fine for a small scope. At or above it, a point read,
// a lineage-head lookup and a supersession-chain walk read the facts they
// concern and no others — see "The point-read index" below. A large
// deployment can still swap in an indexed implementation behind the same
// `IFactStore` contract (the six-rule audit is what makes that swap
// safe). Scope isolation is structural (GP 4): the container IS the
// resolved storage scope, so one scope's facts are unreachable from
// another.
//
// **Reads that walk one metric across subjects ride the metric surface.**
// The population read does, and so does a
// current-heads query naming a metric and no subject — the fact browse's
// series read. The surface's rows carry each head's subject, period,
// method and `AsOf`, so such a query downloads the heads the rows admit
// and no others; why the surface rather than a by-metric leaf set beside
// this index's is recorded at "The series read through the surface".
//
// **What still enumerates, by definition.** A query that names neither a
// subject nor a metric — `FactQuery.all`, and the full-history listing
// built on it — is the whole-store walk: its answer is every fact, so no
// index can make it read fewer. A query naming a subject and no metric
// enumerates, as does a metric-only query the surface cannot answer from
// current heads: a historical `AsOf`, `IncludeSuperseded`, a scope below
// `FactSurfaceOptions.MinimumHeads`, or the first read of a metric whose
// surface does not exist yet, which builds it.
//
// **Fan-out.** Every parallel blob fan-out in this file runs under
// `BlobFanOut.Bound` concurrent requests — a download of a whole scope
// must never open ten thousand requests at once against an object store.
//
// **Audit (GP 6)** rides `IEventStore` under the reserved `_facts` source
// module (the `ILineageStore` pattern) — a durable, scope-isolated,
// queryable record without a core `AuditEvent` edit.

/// What the write core hands back: the plan it executed,
/// and — when it read the whole scope to find lineage heads — the scope's
/// facts as it read them, so the batch path can build an absent metric
/// surface with no further read. `ScopeInHand` is `None` when
/// the core read only the touched lineages through a complete index, or
/// read nothing (every draft already stored).
type internal DraftsWritten = {
    Plan: WritePlan
    ScopeInHand: Fact list option
}

/// The concurrency bound every parallel blob fan-out in `BlobFactStore`
/// runs under. Sixteen is well inside the per-client
/// connection budget of every shipped storage backend, and far above the
/// point where an in-memory or local backend stops getting faster.
module internal BlobFanOut =

    [<Literal>]
    let Bound = 16

    /// `Async.Parallel` under `Bound`. Result order is input order, exactly
    /// as the unbounded form's is.
    let run (computations: Async<'T> seq) : Async<'T array> = Async.Parallel(computations, Bound)

// ─── The point-read index ────────────────────────────────
//
// One empty `.ref` leaf per fact, in the blob-index layout
// (`{prefix}/{key}/{value}.ref`), nested one level deeper so that ONE leaf
// set carries both indexes the point reads need:
//
//     _factindex/{subject-metric}/{lineage}/{asOf}_{factId}.ref
//
//   - **by subject and metric** — every lineage, and so every fact, of one
//     (subject, metric) is under `_factindex/{subject-metric}/`;
//   - **by lineage** — every fact of one lineage (subject, metric, period,
//     method identity) is under `…/{subject-metric}/{lineage}/`.
//
// One leaf per fact rather than one per index is deliberate: two leaves
// written by two uploads can land half-written, and a lineage entry whose
// subject-and-metric entry is missing would answer a point read with a
// fact short. One upload is either there or not.
//
// **The census decides whether the index may answer.** A consulting read
// lists `_facts/` (the census the enumeration takes anyway) and the leaf
// set, or answers from the pair a point query listed moments before
// (`FactIndexListings`), and uses the index only when every fact in the
// census has a leaf. Anything else — a failed leaf write, a fact written
// behind the store's back, a scope that has just crossed the threshold, an
// index an operator deleted — reads as "incomplete", and that read enumerates
// (the truth, always) and writes the missing leaves from the facts it
// just read. So a failed index write costs one enumeration and never a
// different answer, and the next read is indexed again. A leaf whose fact
// is gone (an erasure) is ignored, because only census members are read.
//
// **Leaves narrow; the pipeline decides.** A leaf admits a SUPERSET of
// what the enumeration would keep, and the facts it admits then run
// through the exact filters and the exact lineage key the enumeration
// uses, in census order — so the two paths agree by construction, not by
// a second reading of the rules. Where the leaf name can be exact it is:
// a period endpoint is an instant, written as its UTC ticks (`U`) and
// compared exactly. A leaf written while endpoints carried a `DateTime`
// kind may instead be `N` (an `Unspecified` endpoint, compared exactly) or
// `L` (a `Local` endpoint stored as its UTC instant and compared within
// `LocalTolerance`, which bounds every UTC offset there is).
//
// The index is DERIVED (GP 5): the fact blobs are the truth, the leaves
// hold no fact data, and deleting every leaf loses nothing.

/// How a `BlobFactStore` maintains and consults its point-read index
/// — the by-lineage and by-subject-and-metric index that lets
/// a point read, a lineage-head lookup and a supersession-chain walk read
/// the facts they concern and no others.
type FactIndexOptions = {
    /// Whether the index is maintained and consulted at all. `false`
    /// reproduces the unindexed read and write paths byte-for-byte and
    /// writes no index blob.
    Enabled: bool
    /// The scope's fact count at or above which the index is written and
    /// consulted. Below it every read enumerates, exactly as before, and
    /// no index blob is written — so a small scope's blob layout is
    /// unchanged (GP 13).
    MinimumFacts: int
}

/// Standard point-read index policies.
module FactIndexOptions =

    /// No index: the unindexed enumeration, byte-for-byte, with no index
    /// blob written and no index listing on any path.
    let disabled: FactIndexOptions = { Enabled = false; MinimumFacts = 0 }

    /// The default policy. Enabled at 512 facts — the size the metric surface
    /// is enabled at, below which a whole-scope enumeration is still a
    /// fraction of a second and the index would be pure overhead.
    ///
    /// **On GP 11.** The index changes how a large scope's point reads
    /// execute, never what they return: the contract pack runs against
    /// both paths, and every indexed read is the enumeration's pipeline
    /// applied to a narrower read. A deployment that wants the unindexed
    /// mechanism as well as its answers composes `disabled`.
    let defaults: FactIndexOptions = { Enabled = true; MinimumFacts = 512 }

    /// Enabled at every size — no threshold. The shape the contract pack
    /// binds, so the indexed path is exercised by every contract case
    /// rather than only at a scale a test suite cannot reach.
    let always: FactIndexOptions = { defaults with MinimumFacts = 0 }

/// The point-read index's on-disk footprint.
module FactIndex =

    /// Blob-name prefix every index leaf in a scope lives under. A sibling
    /// of `_facts/`, never a child: the fact census lists `_facts/` and
    /// must never count a derived artefact.
    [<Literal>]
    let Prefix = "_factindex/"

/// One parsed index leaf.
type internal FactIndexLeaf = {
    SubjectMetric: string
    FromKind: char
    FromTicks: int64
    ToKind: char
    ToTicks: int64
    MethodHash: string
    AsOfTicks: int64
    FactId: string
}

/// The leaf layout: how a fact names its leaf, how a leaf name parses
/// back, and the superset tests a read narrows by.
module internal FactIndexLayout =

    /// Bounds any difference between a `Local` endpoint's stored UTC
    /// instant and the ticks it reads back as on another machine (every
    /// UTC offset is within 14 hours).
    let LocalTolerance = TimeSpan.FromDays(2.0).Ticks

    let private hex (s: string) = Sha256.hexOfUtf8 s

    // A fixed period and method, so the store's own lineage key can be
    // reused as the (subject, metric) key: it canonicalises the subject
    // exactly as the lineage the enumeration compares does, which a
    // second rendering of the subject here could drift from.
    let private anyPeriod: TemporalExtent = {
        From = Instant.ofDateTime (DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc))
        To = Instant.ofDateTime (DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc))
        Label = None
    }

    /// The (subject, metric) key segment.
    let subjectMetricKey (subject: SubjectRef) (metric: MetricRef) : string =
        FactLineage.digestOf subject metric anyPeriod (HumanAsserted "")

    /// The method-identity half of the lineage segment.
    let methodHash (m: MethodRef) : string =
        (hex (Fact.methodIdentity m)).Substring(0, 32)

    // A fact's endpoint is an instant (UTC ticks), so a new leaf is always
    // written as `U`. Leaves written before the endpoints became instants
    // may still carry `N` or `L`, and parse and compare as before.
    let private endpoint (i: Instant) : char * int64 = 'U', i.Ticks

    /// The leaf blob name for one fact.
    let leafName (f: Fact) : string =
        let fk, ft = endpoint f.Period.From
        let tk, tt = endpoint f.Period.To

        sprintf
            "%s%s/%c%019d%c%019d_%s/%019d_%s.ref"
            FactIndex.Prefix
            (subjectMetricKey f.Subject f.Metric)
            fk
            ft
            tk
            tt
            (methodHash f.Method)
            f.AsOf.Ticks
            (SecondaryIndex.BlobIndex.pathSafeSegment f.FactId)

    /// Parse a leaf blob name; `None` for anything that is not one (a
    /// stray blob under the prefix is ignored, never trusted).
    let tryParse (name: string) : FactIndexLeaf option =
        let parts = name.Replace('\\', '/').Split('/')

        if parts.Length < 4 || parts[parts.Length - 4] + "/" <> FactIndex.Prefix then
            None
        else
            let sm = parts[parts.Length - 3]
            let lineage = parts[parts.Length - 2]
            let leaf = parts[parts.Length - 1]

            let ticks (s: string) =
                match
                    Int64.TryParse(s, Globalization.NumberStyles.None, Globalization.CultureInfo.InvariantCulture)
                with
                | true, v -> Some v
                | _ -> None

            let kindOk (c: char) = c = 'U' || c = 'N' || c = 'L'

            if
                lineage.Length <= 41
                || lineage[40] <> '_'
                || not (kindOk lineage[0])
                || not (kindOk lineage[20])
                || not (leaf.EndsWith(".ref", StringComparison.Ordinal))
                || leaf.Length < 25
                || leaf[19] <> '_'
            then
                None
            else
                match
                    ticks (lineage.Substring(1, 19)), ticks (lineage.Substring(21, 19)), ticks (leaf.Substring(0, 19))
                with
                | Some fromTicks, Some toTicks, Some asOf ->
                    Some {
                        SubjectMetric = sm
                        FromKind = lineage[0]
                        FromTicks = fromTicks
                        ToKind = lineage[20]
                        ToTicks = toTicks
                        MethodHash = lineage.Substring 41
                        AsOfTicks = asOf
                        FactId = Uri.UnescapeDataString(leaf.Substring(20, leaf.Length - 24))
                    }
                | _ -> None

    // The ticks an endpoint READS BACK as, as an interval: exact for `U`
    // and `N`, the stored instant widened by the tolerance for `L`.
    let private readBack (kind: char) (ticks: int64) : int64 * int64 =
        if kind = 'L' then
            ticks - LocalTolerance, ticks + LocalTolerance
        else
            ticks, ticks

    /// Could this leaf's fact overlap `period`? The enumeration's test is
    /// `period.From < f.Period.To && f.Period.From < period.To` on the
    /// read-back values; this is that test against their widest range.
    let mayOverlap (period: TemporalExtent) (leaf: FactIndexLeaf) : bool =
        let fromLo, _ = readBack leaf.FromKind leaf.FromTicks
        let _, toHi = readBack leaf.ToKind leaf.ToTicks
        period.From.Ticks < toHi && fromLo < period.To.Ticks

    // Does one endpoint canonicalise — as the lineage key does, through
    // the instant (an `Unspecified` endpoint read as UTC on every
    // machine) — to the target's instant?
    let private sameInstant (kind: char) (ticks: int64) (target: Instant) : bool =
        let targetUtc = target.Ticks

        match kind with
        | 'U'
        | 'N' -> ticks = targetUtc
        | _ -> abs (ticks - targetUtc) <= LocalTolerance

    /// Could this leaf's fact share a lineage with a fact over
    /// (`subjectMetric`, `period`, `method`)? A superset test: the caller
    /// decides with the lineage key itself once the fact is read.
    let mayShareLineage (subjectMetric: string) (period: TemporalExtent) (methodHash: string) (leaf: FactIndexLeaf) =
        leaf.SubjectMetric = subjectMetric
        && leaf.MethodHash = methodHash
        && sameInstant leaf.FromKind leaf.FromTicks period.From
        && sameInstant leaf.ToKind leaf.ToTicks period.To

/// What a consulting read found when it compared the index with the census.
type internal FactIndexState =
    /// The index is off, or the scope is below the threshold: enumerate,
    /// and write no index.
    | NotConsulted
    /// Some census member has no leaf: enumerate, then write the missing
    /// leaves. Carries the fact ids that do have one.
    | Incomplete of indexed: HashSet<string>
    /// Every census member has a leaf. Carries the leaves and each census
    /// member's position and blob name, so a narrowed read keeps census
    /// order — the order the enumeration's stable sorts break ties by.
    | Complete of leaves: FactIndexLeaf list * census: Dictionary<string, int * string>

/// What a reader takes before it lists a scope, and hands back with what it
/// listed.
type internal FactListingTicket = {
    Scope: string
    Generation: int64
    Started: int64
}

/// One scope's census and leaves, as one pair of listings found them.
type internal FactIndexListing = {
    Leaves: FactIndexLeaf list
    Census: Dictionary<string, int * string>
    Started: int64
}

/// The last complete census and leaf set of each scope a point query has
/// listed, so a run of queries over an unchanged scope lists once.
///
/// A leaf says nothing of its fact that changes while the fact is stored, and
/// the fact itself is read from its blob, so a kept listing can be wrong in
/// two ways only, and each has its own answer:
///
///   - **It lacks a fact written since.** A write through this store forgets
///     the scope's listing before the write returns. A write by another
///     store, in this process or another, is not seen here, so a listing
///     serves no query that starts `Bound` or more after the listing began: a
///     write is in every answer asked for `Bound` after it landed.
///   - **It names a fact erased since.** The query still downloads every fact
///     it returns, so an erased fact is never served. A missing blob also
///     proves the listing out of date, and the query lists again: a fact
///     another store re-keys is written before its old blob is deleted, so
///     the new listing holds it.
///
/// A listing that overlaps a write may hold half of it. `Forget` moves the
/// scope's generation, and a listing begun under an earlier generation is
/// not kept.
///
/// Only the point query reads from here. Every other read lists for itself: a
/// write must see the lineage heads as they are, and concurrent surface
/// convergences are shared by the census each reader listed.
type internal FactIndexListings(bound: TimeSpan, maxFacts: int, time: TimeProvider) =
    let gate = obj ()
    let held = Dictionary<string, FactIndexListing>(StringComparer.Ordinal)
    let generations = Dictionary<string, int64>(StringComparer.Ordinal)

    let generationOf (scopeId: string) =
        match generations.TryGetValue scopeId with
        | true, generation -> generation
        | _ -> 0L

    let expired (listing: FactIndexListing) =
        time.GetElapsedTime listing.Started >= bound

    // An empty scope weighs one, so the cap bounds the entries too.
    let weight (listing: FactIndexListing) = listing.Census.Count + 1

    let heldWeight () = held.Values |> Seq.sumBy weight

    /// How long another store's write may go unseen by a point query. The
    /// listings it saves are most of a run's cost at any length of seconds,
    /// and the delay is what a reader on another replica notices, so it is
    /// short.
    static member Bound = TimeSpan.FromSeconds 5.0

    /// The facts the kept listings may name between them, over every scope.
    /// Twice the scope size the scale guard warns at, and about 90 MB. A
    /// scope larger than this is listed by every query.
    static member MaxFacts = 100_000

    /// Take a ticket, before the first listing starts.
    member _.Begin(scopeId: string) : FactListingTicket =
        lock gate (fun () -> {
            Scope = scopeId
            Generation = generationOf scopeId
            Started = time.GetTimestamp()
        })

    /// The scope's listing, if it is still inside the bound.
    member _.TryGet(scopeId: string) : FactIndexListing option =
        lock gate (fun () ->
            match held.TryGetValue scopeId with
            | true, listing when not (expired listing) -> Some listing
            | true, _ ->
                held.Remove scopeId |> ignore
                None
            | _ -> None)

    /// Keep what was listed under `ticket`, unless the scope was written
    /// since. Listings out of their bound go first, then the oldest, until
    /// the rest are within the cap.
    member _.Keep
        (ticket: FactListingTicket, leaves: FactIndexLeaf list, census: Dictionary<string, int * string>)
        : unit =
        lock gate (fun () ->
            let newest =
                match held.TryGetValue ticket.Scope with
                | true, current -> current.Started <= ticket.Started
                | _ -> true

            if newest && generationOf ticket.Scope = ticket.Generation then
                held[ticket.Scope] <- {
                    Leaves = leaves
                    Census = census
                    Started = ticket.Started
                }

            for entry in List.ofSeq held do
                if expired entry.Value || weight entry.Value > maxFacts then
                    held.Remove entry.Key |> ignore

            while heldWeight () > maxFacts do
                let oldest = held |> Seq.minBy _.Value.Started
                held.Remove oldest.Key |> ignore)

    /// Forget the scope's listing, and refuse any begun before now.
    member _.Forget(scopeId: string) : unit =
        lock gate (fun () ->
            generations[scopeId] <- generationOf scopeId + 1L
            held.Remove scopeId |> ignore)

    /// How many scopes' listings are held.
    member _.Count = lock gate (fun () -> held.Count)

/// Why one fact blob that exists could not be read. A blob that does not
/// exist is an absence, not a fault.
type FactReadFault =
    /// The storage failed the download of a blob it holds.
    | FactDownloadFailed of blobName: string * reason: string
    /// The blob downloaded but does not read as its own fact: the fact
    /// reader's refusal (`FactStoreCodec.read`), or a fact other than the
    /// one the blob's name holds (`FactIntegrity.misplaced`). Raised as the
    /// store's `IntegrityFault`, never as `FactReadFailed`.
    | FactUnparseable of blobName: string * found: Refusal
    /// The blob holds a fact the id migration re-keys: stored under an id
    /// from before the canonical frame (`FactIdMigrationRead.awaitsMigration`).
    /// The scope is unmigrated, not damaged.
    | FactUnmigrated of blobName: string * found: Refusal

/// Rendering for `FactReadFault`.
module FactReadFault =

    /// One line naming the blob and the cause.
    let describe =
        function
        | FactDownloadFailed(name, reason) -> sprintf "fact blob '%s' could not be downloaded: %s" name reason
        | FactUnparseable(name, found) ->
            sprintf "fact blob '%s' does not read as its own fact: %s" name (Refusal.describe found)
        | FactUnmigrated(name, found) ->
            sprintf
                "fact blob '%s' holds a fact under an id from before the canonical frame; the fact id migration re-keys it: %s"
                name
                (Refusal.describe found)

/// A fact read whose download failed, or whose fact awaits the id
/// migration. `BlobFactStore` raises it out of the read that met the fault
/// — a query, a population page, a supersession chain, a point read —
/// rather than answering over fewer facts than the scope holds: a shorter
/// answer is indistinguishable from a true one, a failed one is not. A blob
/// that downloads and does not read as its own fact is raised as the
/// store's `IntegrityFault` instead.
exception FactReadFailed of fault: FactReadFault with
    override this.Message = FactReadFault.describe this.fault

/// Every fact blob of one scope, read for export (the migration into an
/// indexed store reads its source through this). The query paths fault
/// (`FactReadFailed`) on a blob that will not read or parse; an export
/// reads past one instead, and names each, so the scope's readable facts
/// can still be taken out.
type FactScopeExport = {
    /// Every fact that read, parsed and sits under its own content address,
    /// in census (listing) order.
    Facts: Fact list
    /// Each fact blob that did not, as (blob name, reason).
    Unreadable: (string * string) list
}

/// Blob-backed default `IFactStore`. Construct via `BlobFactStore.create`
/// (or `createWithRegistry` to enable canonical-method
/// selection — `registry = None` preserves the registry-less behaviour
/// byte-for-byte, GP 11; or `createWithSurface` to choose the
/// metric-surface policy explicitly; or `createWithIndex` to choose the
/// point-read index policy as well).
type BlobFactStore
    internal
    (
        storage: IBlobStorage,
        events: IEventStore,
        registry: Grounding.IMetricRegistry option,
        clock: unit -> DateTime,
        surfaceOptions: FactSurfaceOptions,
        indexOptions: FactIndexOptions,
        logger: ILogger option,
        time: TimeProvider
    ) =

    static let jsonOptions = PlatformJson.options

    // Every fact read that met a fault, counted and logged before the
    // read fails with it.
    let readFaults: int64[] = Array.zeroCreate 1

    // Every surface-maintenance step of the write executor that
    // failed, counted and logged. The surface is derived and the read path
    // reconciles against the log, so such a failure never fails a write; it
    // is still a fault an operator must be able to see.
    let surfaceFaults: int64[] = Array.zeroCreate 1

    let surfaceFault (scopeId: string) (metric: string) (step: string) (ex: exn) =
        Interlocked.Increment(&surfaceFaults[0]) |> ignore

        logger
        |> Option.iter (fun l ->
            l.Warn(sprintf "fact surface %s failed in scope %s for metric %s: %s" step scopeId metric ex.Message))

    // One blob per fact under the scope's `_facts/` prefix.
    let factsPrefix = "_facts/"
    let blobName (factId: string) = sprintf "%s%s.json" factsPrefix factId

    // The blob name IS the fact id (the census rests on this):
    // `_facts/{factId}.json`, so listing the prefix enumerates every fact
    // that exists without downloading one.
    let factIdOfBlob (name: string) =
        let stem =
            if name.StartsWith(factsPrefix, StringComparison.Ordinal) then
                name.Substring factsPrefix.Length
            else
                name

        if stem.EndsWith(".json", StringComparison.Ordinal) then
            stem.Substring(0, stem.Length - 5)
        else
            stem

    // The derived current-heads read model. Constructed
    // eagerly and consulted only when the policy says so, so a disabled
    // policy costs one unused object per store and nothing per call. Its
    // census is sized to decode the largest difference the policy will
    // fold incrementally.
    let surface =
        BlobFactSurface(storage, FactCensus.widthFor surfaceOptions.MaxIncrementalFold) :> IFactSurface

    // The parse cache over the surface. It does not exist when
    // the surface is disabled, so a disabled policy holds nothing.
    let surfaceCache =
        if surfaceOptions.Enabled then
            Some(FactSurfaceCache.CreateDefault())
        else
            None

    let cacheSurface (scopeId: string) (metric: string) (snapshot: FactSurfaceSnapshot) =
        match surfaceCache with
        | Some cache -> cache.Store(scopeId, metric, snapshot)
        | None -> ()

    // The census and leaves point queries share. They do not exist when the
    // index is disabled, so a disabled policy holds nothing. They expire by
    // `time`, never by `clock`: that one stamps transaction time, and a caller
    // may hold it still or set it back.
    let listings =
        if indexOptions.Enabled then
            Some(FactIndexListings(FactIndexListings.Bound, FactIndexListings.MaxFacts, time))
        else
            None

    // Held by an operation that writes the scope's facts or leaves. The
    // listing is forgotten as the operation ends, when everything it wrote is
    // listed, and however it ends: a write that failed may have stored part of
    // what it was given, and one that found its facts already stored may have
    // found another store's.
    let forgettingListing (scopeId: string) : IDisposable =
        { new IDisposable with
            member _.Dispose() =
                listings |> Option.iter _.Forget(scopeId)
        }

    // Concurrent convergences of one (scope, metric, census)
    // share one run. A cold page fires several series reads of one metric at
    // once, and each used to rebuild the same snapshot: a scope read and a PUT
    // apiece. The first reader starts the convergence and later readers await
    // its task; the entry leaves the map when the task completes, after the
    // run has remembered its snapshot in the parse cache, so a reader arriving
    // after that finds the cache instead of starting a second run.
    //
    // Keyed by the census the reader LISTED, so a reader only ever shares a
    // run begun from the same census as its own. The run may then see a newer
    // census (a rebuild lists again), which is the answer a reader that ran
    // alone would also have got. No lock is held across any read or write:
    // the map's `GetOrAdd` is the only synchronisation, and a run belongs to
    // the reader that started it.
    let convergences =
        System.Collections.Concurrent.ConcurrentDictionary<
            struct (string * string * FactCensusValue),
            Lazy<Tasks.Task<FactSurfaceSnapshot option>>
         >()

    let sharedConvergence
        (key: struct (string * string * FactCensusValue))
        (run: Async<FactSurfaceSnapshot option>)
        : Async<FactSurfaceSnapshot option> =
        let mine =
            Lazy<Tasks.Task<FactSurfaceSnapshot option>>(fun () -> Async.StartAsTask run)

        let entry = convergences.GetOrAdd(key, mine)

        if obj.ReferenceEquals(entry, mine) then
            mine.Value.ContinueWith(
                (fun (_: Tasks.Task<FactSurfaceSnapshot option>) ->
                    convergences.TryRemove(KeyValuePair(key, mine)) |> ignore),
                Tasks.TaskContinuationOptions.ExecuteSynchronously
            )
            |> ignore

        Async.AwaitTask entry.Value

    // A fact blob is the specification's encoding (`FactWire`); a blob
    // written before the store adopted it is the legacy saved shape, read
    // as it stands and never rewritten (`FactStoreCodec.read`).
    let serialise (f: Fact) : byte[] =
        match FactWire.writeFact f with
        | Ok text -> Encoding.UTF8.GetBytes text
        | Error refusal -> invalidOp (sprintf "fact %s cannot be written: %s" f.FactId (Refusal.describe refusal))

    let deserialise (bytes: byte[]) : Fact =
        match FactStoreCodec.read (Encoding.UTF8.GetString bytes) with
        | Ok f -> f
        | Error refusal -> invalidOp (Refusal.describe refusal)

    // The id migration's export reads a fact stored under a pre-canonical
    // id, unverified (`FactIdMigrationRead`); every other read verifies.
    let deserialiseForExport (bytes: byte[]) : Fact =
        match FactIdMigrationRead.read (Encoding.UTF8.GetString bytes) with
        | Ok f -> f
        | Error refusal -> invalidOp (Refusal.describe refusal)

    // One fact blob, read. `Ok None` only when the blob does not exist —
    // a download that fails over a blob the store still holds, and a blob
    // that does not read as the fact its name holds, are faults.
    let readBlob (scopeId: string) (name: string) : Async<Result<Fact option, FactReadFault>> = async {
        match! storage.Download(scopeId, name) with
        | Ok bytes ->
            let text = Encoding.UTF8.GetString bytes

            return
                match FactStoreCodec.read text with
                | Ok f when String.Equals(f.FactId, factIdOfBlob name, StringComparison.Ordinal) -> Ok(Some f)
                | Ok f -> Error(FactUnparseable(name, FactIntegrity.misplaced (factIdOfBlob name) f.FactId))
                | Error found when FactIdMigrationRead.awaitsMigration text -> Error(FactUnmigrated(name, found))
                | Error found -> Error(FactUnparseable(name, found))
        | Error reason ->
            let! exists = storage.Exists(scopeId, name)

            return
                if exists then
                    Error(FactDownloadFailed(name, reason))
                else
                    Ok None
    }

    // A faulted read fails the operation that made it: counted, logged,
    // raised. Never a shorter answer. A blob that does not read as its own
    // fact is the store's integrity fault, naming the fact its name holds.
    let faulted (scopeId: string) (fault: FactReadFault) : 'T =
        Interlocked.Increment(&readFaults[0]) |> ignore

        logger
        |> Option.iter (fun l ->
            l.Error(sprintf "fact read failed in scope %s: %s" scopeId (FactReadFault.describe fault), None))

        match fault with
        | FactUnparseable(name, found) ->
            raise (FactStoreFault(FactStoreError.IntegrityFault(factIdOfBlob name, found)))
        | FactDownloadFailed _
        | FactUnmigrated _ -> raise (FactReadFailed fault)

    // The facts behind the given blob names, in the given order. A blob
    // that no longer exists is absent; one that will not read or parse
    // fails the read — every path that reads through here agrees.
    let loadNames (scopeId: string) (names: string list) : Async<Fact list> = async {
        let! reads = names |> List.map (readBlob scopeId) |> BlobFanOut.run

        return
            reads
            |> Array.toList
            |> List.choose (function
                | Ok fact -> fact
                | Error fault -> faulted scopeId fault)
    }

    // Every fact in scope, materialised. Stateless (recomputed per call).
    let loadAll (scopeId: string) : Async<Fact list> = async {
        let! names = storage.List(scopeId, factsPrefix)
        return! loadNames scopeId names
    }

    let load (scopeId: string) (factId: string) : Async<Fact option> = async {
        match! readBlob scopeId (blobName factId) with
        | Ok fact -> return fact
        | Error fault -> return faulted scopeId fault
    }

    // The disclosure-taint index: one blob per scope holding every fact's
    // node. A read reconciles it with the census (the `_facts/` listing), so
    // a node a write failed to record is read from its fact rather than
    // missed, and a node of a fact no longer stored is dropped; a write keeps
    // it current where this store has seen it, so a read seldom reads a fact.
    let taintIndexBlob = "_disclosuretaint/index.json"
    let conditional = storage |> tryUnbox<IConditionalBlobStorage>
    let taintIndexRebuilds: int64[] = Array.zeroCreate 1

    // The scopes this store has read or written an index in. A write
    // maintains the index only there, so a deployment whose gate never reads
    // one pays nothing for it on the write path.
    let taintIndexed =
        System.Collections.Concurrent.ConcurrentDictionary<string, unit>(StringComparer.Ordinal)

    let serialiseTaintIndex (index: DisclosureTaintIndex) : byte[] =
        JsonSerializer.SerializeToUtf8Bytes(DisclosureTaintIndex.toEntries index, jsonOptions)

    // The stored index and the token to write it back under: `None` when
    // there is no index blob to read, and an empty index when the blob does
    // not parse (it is rebuilt and overwritten).
    let readTaintBlob (scopeId: string) : Async<(DisclosureTaintIndex * string option) option> = async {
        let! read =
            match conditional with
            | Some cas -> async {
                match! cas.DownloadWithETag(scopeId, taintIndexBlob) with
                | Ok(bytes, etag) -> return Some(bytes, Some etag)
                | Error _ -> return None
              }
            | None -> async {
                match! storage.Download(scopeId, taintIndexBlob) with
                | Ok bytes -> return Some(bytes, None)
                | Error _ -> return None
              }

        return
            read
            |> Option.map (fun (bytes, etag) ->
                let index =
                    try
                        JsonSerializer.Deserialize<(string * DisclosureTaintNode) list>(bytes, jsonOptions)
                        |> DisclosureTaintIndex.ofEntries
                    with _ ->
                        DisclosureTaintIndex.empty

                index, etag)
    }

    // Write the index back: under its token where the storage offers one,
    // so a concurrent writer's nodes are never overwritten by an older view
    // (losing that race only costs the next read the facts it lacks).
    let writeTaintBlob (scopeId: string) (index: DisclosureTaintIndex) (etag: string option) = async {
        let bytes = serialiseTaintIndex index

        let! written =
            match conditional with
            | Some cas -> async {
                let condition =
                    match etag with
                    | Some token -> IfMatch token
                    | None -> IfAbsent

                match! cas.UploadWithETag(scopeId, taintIndexBlob, bytes, condition) with
                | Ok _ -> return true
                | Error _ -> return false
              }
            | None -> async {
                match! storage.Upload(scopeId, taintIndexBlob, bytes) with
                | Ok _ -> return true
                | Error _ -> return false
              }

        return written
    }

    let readTaintIndex (scopeId: string) : Async<DisclosureTaintIndex> = async {
        // The census first: the answer must hold every fact stored when the
        // read starts, and a fact listed here is read below if the index
        // lacks it.
        let! names = storage.List(scopeId, factsPrefix)
        let census = names |> List.map factIdOfBlob |> Set.ofList
        let! held = readTaintBlob scopeId

        let stored, etag =
            match held with
            | Some(index, etag) -> index, etag
            | None -> DisclosureTaintIndex.empty, None

        let kept = DisclosureTaintIndex.restrictTo census stored
        let missing = Set.difference census (DisclosureTaintIndex.factIds kept)
        taintIndexed[scopeId] <- ()

        if held.IsSome && Set.isEmpty missing && kept.Nodes.Count = stored.Nodes.Count then
            return kept
        else
            let! facts = missing |> Set.toList |> List.map blobName |> loadNames scopeId

            let healed =
                DisclosureTaintIndex.apply (DisclosureTaintIndex.deltaOfFacts facts) kept

            if held.IsNone then
                Interlocked.Increment(&taintIndexRebuilds[0]) |> ignore

                logger
                |> Option.iter (fun l ->
                    l.Info(
                        sprintf "disclosure-taint index rebuilt for scope %s from %d stored facts" scopeId facts.Length
                    ))

            let! written = writeTaintBlob scopeId healed etag

            if not written then
                logger
                |> Option.iter (fun l ->
                    l.Info(
                        sprintf
                            "disclosure-taint index of scope %s not written back (a concurrent write landed first); the next read reconciles it"
                            scopeId
                    ))

            return healed
    }

    // Record a write's nodes in a scope's index, where this store has seen
    // one: read under the token, join, write under the token, a few times
    // over a concurrent writer. A write that cannot record its nodes leaves
    // them to the next read's reconciliation; it never fails the write.
    let maintainTaintIndex (scopeId: string) (plan: WritePlan) : Async<unit> = async {
        match conditional with
        | Some _ when not (List.isEmpty plan.Facts) && taintIndexed.ContainsKey scopeId ->
            let delta = DisclosureTaintIndex.deltaOf plan

            let rec attempt (n: int) = async {
                match! readTaintBlob scopeId with
                | Some(index, (Some _ as etag)) ->
                    let! written = writeTaintBlob scopeId (DisclosureTaintIndex.apply delta index) etag

                    if not written && n < 3 then
                        return! attempt (n + 1)
                | _ -> ()
            }

            do! attempt 1
        | _ -> ()
    }

    let periodsOverlap (a: TemporalExtent) (b: TemporalExtent) : bool = a.From < b.To && b.From < a.To

    // ─── The point-read index ─────────────────────────────
    //
    // The layout, the census rule and why the two agree with the
    // enumeration are in the note above `FactIndexOptions`.

    /// Write one fact's leaf. `false` on any failure — the census check on
    /// the next consulting read is what notices, and repairs, a leaf that
    /// is missing, so a failure here is never propagated.
    ///
    /// The leaf describes the fact AS IT READS BACK — the form every read,
    /// and a rebuild, compares against — so the write path and a rebuild
    /// name the same leaf even where the serialiser normalises a
    /// `DateTimeKind` on the way through.
    let writeLeaf (scopeId: string) (f: Fact) : Async<bool> = async {
        try
            // The leaf names the fact as it reads back. A fact the kernel no
            // longer admits on write can only have been read from storage,
            // so it already is that; without this it could never be indexed,
            // and its scope would enumerate on every read.
            let readBack =
                match FactWire.writeFact f with
                | Ok text -> deserialise (Encoding.UTF8.GetBytes text)
                | Error _ -> f

            let! r = storage.Upload(scopeId, FactIndexLayout.leafName readBack, Array.empty)
            return Result.isOk r
        with _ ->
            return false
    }

    let writeLeaves (scopeId: string) (facts: Fact list) : Async<int> = async {
        let! written = facts |> List.map (writeLeaf scopeId) |> BlobFanOut.run
        return written |> Array.filter id |> Array.length
    }

    /// Compare the index with the census `names`. Lists the leaf set only
    /// when the policy consults the index at this census size.
    let readIndex (scopeId: string) (names: string list) : Async<FactIndexState> = async {
        if not indexOptions.Enabled || List.length names < indexOptions.MinimumFacts then
            return NotConsulted
        else
            let! leafNames = storage.List(scopeId, FactIndex.Prefix)
            let leaves = leafNames |> List.choose FactIndexLayout.tryParse
            let indexed = HashSet<string>(leaves |> Seq.map _.FactId, StringComparer.Ordinal)
            let census = Dictionary<string, int * string>(StringComparer.Ordinal)
            names |> List.iteri (fun i name -> census[factIdOfBlob name] <- (i, name))

            // Two census names for one id cannot both be narrowed to, so a
            // scope holding them always enumerates.
            if census.Count = List.length names && census.Keys |> Seq.forall indexed.Contains then
                return Complete(leaves, census)
            else
                return Incomplete indexed
    }

    /// Write the leaves the enumeration just proved missing. The facts are
    /// already in hand, so a repair costs writes and no reads.
    let repairIndex (scopeId: string) (facts: Fact list) (indexed: HashSet<string>) : Async<unit> =
        facts
        |> List.filter (fun f -> not (indexed.Contains f.FactId))
        |> writeLeaves scopeId
        |> Async.Ignore

    /// The census members the given leaves admit, as blob names in census
    /// order — the order the enumeration reads in, and so the order its
    /// stable sorts break ties by.
    let admittedNames (census: Dictionary<string, int * string>) (admitted: FactIndexLeaf seq) : string list =
        admitted
        |> Seq.choose (fun l ->
            match census.TryGetValue l.FactId with
            | true, entry -> Some entry
            | _ -> None)
        |> Seq.distinct
        |> Seq.sortBy fst
        |> Seq.map snd
        |> List.ofSeq

    /// The leaves that may belong to the lineage of a fact over
    /// (`subject`, `metric`, `period`, `method`).
    let lineageLeaves
        (leaves: FactIndexLeaf list)
        (subject: SubjectRef)
        (metric: MetricRef)
        (period: TemporalExtent)
        (method: MethodRef)
        : FactIndexLeaf list =
        let subjectMetric = FactIndexLayout.subjectMetricKey subject metric
        let methodHash = FactIndexLayout.methodHash method

        leaves
        |> List.filter (FactIndexLayout.mayShareLineage subjectMetric period methodHash)

    /// The facts `narrow` admits when the index, as listed now, is complete;
    /// every fact otherwise, repairing the index on the way when it was found
    /// incomplete. `completed` is given a complete listing before its facts
    /// are read.
    let readListed
        (scopeId: string)
        (completed: FactIndexLeaf list -> Dictionary<string, int * string> -> unit)
        (narrow: FactIndexLeaf list -> Dictionary<string, int * string> -> string list)
        : Async<Fact list> =
        async {
            let! names = storage.List(scopeId, factsPrefix)
            let! state = readIndex scopeId names

            match state with
            | Complete(leaves, census) ->
                completed leaves census
                return! narrow leaves census |> loadNames scopeId
            | Incomplete indexed ->
                let! all = loadNames scopeId names
                do! repairIndex scopeId all indexed
                return all
            | NotConsulted -> return! loadNames scopeId names
        }

    /// The facts a query's clauses can concern. Narrowed through the index
    /// when the query names a subject AND a metric and the index is
    /// complete; every fact otherwise — the enumeration, repairing the
    /// index on the way when it was found incomplete. The query pipeline
    /// filters whatever this returns, so a wider read is never a wrong one.
    ///
    /// Only a complete index is kept for the next query. An incomplete one
    /// was repaired by this read, which the next listing confirms, and below
    /// the threshold there are no leaves to keep.
    let queryCandidates (scopeId: string) (query: FactQuery) : Async<Fact list> = async {
        match query.Subject, query.Metric, listings with
        | Some subject, Some metric, Some listings ->
            let key = FactIndexLayout.subjectMetricKey subject metric

            let narrowed (leaves: FactIndexLeaf list) (census: Dictionary<string, int * string>) =
                leaves
                |> Seq.filter (fun l ->
                    l.SubjectMetric = key
                    && (query.PeriodOverlaps |> Option.forall (fun p -> FactIndexLayout.mayOverlap p l)))
                |> admittedNames census

            let fromListing = async {
                let ticket = listings.Begin scopeId
                let keep leaves census = listings.Keep(ticket, leaves, census)
                return! readListed scopeId keep narrowed
            }

            match listings.TryGet scopeId with
            | None -> return! fromListing
            | Some kept ->
                let names = narrowed kept.Leaves kept.Census
                let! facts = loadNames scopeId names

                if List.length facts = List.length names then
                    return facts
                else
                    listings.Forget scopeId
                    return! fromListing
        | _ -> return! loadAll scopeId
    }

    // Law L4 visibility: facts visible at `t` are those asserted by `t`
    // that no by-`t` successor supersedes.
    //
    // The supersession edges are collected into a set FIRST rather than
    // re-scanned per candidate. Same answer in the same order — a fact is
    // hidden exactly when some by-`t` fact names it — at O(n) instead of
    // O(n²). The nested scan was first measured at 500
    // heads, where the quadratic term is invisible; at the 100,000 this
    // tier is for it is the whole cost, and it made the *enumeration*
    // baseline the index is measured against unrunnable rather than
    // merely slow. Worth stating because it is the trap in every
    // "extrapolate the per-item cost" measurement: the per-item cost was
    // not constant.
    let visibleAt (t: DateTime) (all: Fact list) : Fact list =
        let at = Instant.ofDateTime t
        let byT = all |> List.filter (fun f -> f.AsOf <= at)
        let superseded = HashSet<string>(StringComparer.Ordinal)

        for f in byT do
            match f.Supersedes with
            | Some sid -> superseded.Add sid |> ignore
            | None -> ()

        byT |> List.filter (fun f -> not (superseded.Contains f.FactId))

    // ─── Canonical-method selection ─────────

    // The competition key and canonical selection are `FactCompetition`'s
    // (Facts.Core): one definition every store reads.
    let selectCanonical (heads: Fact list) : Fact list =
        FactCompetition.selectCanonical registry heads

    // The shared query pipeline: clause filters → L4 visibility → (for a
    // method-less current-heads query) canonical selection. Returns the
    // current heads at `t` (the competition base every returned fact's
    // indicator derives from) alongside the sorted listing.
    //
    // `all` is every fact, or, for a subject-and-metric query
    // over a complete index, the census-ordered facts of that (subject,
    // metric)'s lineages; or, for a current-heads query naming
    // a metric and no subject, the census-ordered heads the metric surface
    // admits. Every step below filters to that set anyway, so the inputs
    // produce the same answer.
    let runQuery (query: FactQuery) (t: DateTime) (all: Fact list) : Fact list * Fact list =

        // Clause filters minus `Method` first (subject and subject branch /
        // metric / period) — the *competition scope*. A branch never splits
        // a competition: competitors share their subject. A fact's competitors are the other
        // current heads sharing its (subject, metric, period) regardless
        // of which method the caller named, so the indicator base is
        // derived before the method clause narrows the listing.
        let admitsSubject = FactQuery.admitsSubject query

        let scoped =
            all
            |> List.filter (fun f ->
                admitsSubject f.Subject
                && (query.Metric |> Option.forall (fun m -> m = f.Metric))
                && (query.PeriodOverlaps |> Option.forall (fun p -> periodsOverlap p f.Period)))

        // Bitemporal visibility (law L4) — the current heads at `t`.
        // Supersession edges never cross a lineage (a superseder shares
        // its predecessor's method identity by construction), so applying
        // the method clause after visibility is equivalent to before it.
        let heads = visibleAt t scoped

        let byMethod (facts: Fact list) =
            match query.Method with
            | None -> facts
            | Some m ->
                facts
                |> List.filter (fun f -> Fact.methodIdentity m = Fact.methodIdentity f.Method)

        // The listing: full history when asked; otherwise the current
        // heads, resolved to the canonical method for a method-less query
        // (an explicit Method clause is already the caller's selection).
        let listing =
            if query.IncludeSuperseded then
                byMethod scoped |> List.filter (fun f -> f.AsOf <= Instant.ofDateTime t)
            elif query.Method.IsSome then
                byMethod heads
            else
                selectCanonical heads

        heads,
        listing
        |> List.sortBy (fun f -> f.Subject.Hierarchy, f.Metric.Value, f.Period.From)

    // ─── Population read ──────────────────────────────────
    //
    // The reference implementation of the cross-subject read: enumerate
    // the scope's heads, filter to the query's subject set, rank, and
    // summarise. **Correct at any size, efficient at small** — which is
    // the deliberate division of labour: this is one O(n) pass over the
    // same blobs `Query` already walks, and an indexed current-heads read
    // model is the scale path behind the same contract. A deployment that
    // never asks a population question pays nothing for it (GP 13).
    //
    // Every decidable step is shared with `PopulationQueryTypes` rather
    // than re-implemented here — the subject predicate, the threshold,
    // the ordering resolution, the ranking and the statistics fold — so
    // an indexed implementation over the same heads is byte-for-byte
    // equivalent by construction rather than by a second reading of the
    // spec.
    // The metric's declared staleness policy — an undeclared metric reads
    // as `UntilSuperseded`, the shared default across every fact surface.
    let stalenessOf (metricDef: MetricDefinition option) =
        metricDef |> Option.map _.Staleness |> Option.defaultValue UntilSuperseded

    let enumeratePopulation
        (scopeId: string)
        (query: PopulationQuery)
        (direction: RankDirection)
        (metricDef: MetricDefinition option)
        : Async<PopulationResult> =
        async {
            let! all = loadAll scopeId
            let t = query.AsOf |> Option.defaultValue (clock().ToUniversalTime())

            let scoped =
                all
                |> List.filter (fun f ->
                    f.Metric = query.Metric
                    && PopulationQuery.matchesSubject query f.Subject
                    && (query.PeriodOverlaps |> Option.forall (fun p -> periodsOverlap p f.Period)))

            // Law L4: the heads current at `t`. There is no
            // `IncludeSuperseded` on the population shape — a ranking
            // that mixed a value with the value that replaced it would
            // rank one subject twice and mean nothing.
            let heads = visibleAt t scoped

            // D19: competing methods are never merged, so a population
            // admitting every method would rank one subject once per
            // method. `CanonicalMethodOnly` is the default and reuses the
            // exact selection `Query` applies to a method-less read.
            let selected =
                match query.Methods with
                | AllCompetingMethods -> heads
                | OneMethod m ->
                    heads
                    |> List.filter (fun f -> Fact.methodIdentity m = Fact.methodIdentity f.Method)
                | CanonicalMethodOnly -> selectCanonical heads

            // The threshold narrows the POPULATION, not just the ranking,
            // so the statistics describe what the query matched.
            let population =
                match query.Threshold with
                | None -> selected
                | Some threshold -> selected |> List.filter (fun f -> ValueThreshold.satisfies threshold f.Value)

            // Freshness is derived per the metric's declared staleness
            // policy at the query instant — so an `AsOf` replay reports the
            // freshness that held THEN, not now. Every member is a current
            // head at `t` by construction of `visibleAt`.
            let policy = stalenessOf metricDef

            let stats =
                PopulationStats.ofPopulation (fun f -> Freshness.derive policy f true (Instant.ofDateTime t)) population

            let k = PopulationQuery.effectiveTopK query
            let ranked = PopulationRanking.rank direction population

            return {
                Ranked = ranked |> List.truncate k
                Direction = direction
                EffectiveTopK = k
                Truncated = List.length ranked > k
                Stats = stats
            }
        }

    // ─── The metric surface ───────────────────────────────
    //
    // The same read, executed against the derived current-heads snapshot
    // instead of the log. Every decidable step below is the SAME function
    // the enumeration above calls, applied to `PopulationMember` values
    // rather than facts — the subject predicate literally is
    // `PopulationQuery.matchesSubject`, the selection
    // `PopulationSelection.canonicalHeads`, the ranking the comparator
    // inside `PopulationRanking.rankBy`, the summary
    // `PopulationStats.ofMembersWithFreshness`. So the two paths do not
    // agree because they were checked against each other; they agree
    // because there is one implementation of each decision.
    //
    // What differs is only what is READ: a snapshot and the top-k facts,
    // instead of every fact.

    // A head is a fact no other fact supersedes — the surface's
    // population, unconstrained by any visibility instant. `visibleAt`
    // narrows that same set to an `AsOf`, which needs the superseded
    // facts a heads-only surface does not carry; hence a historical read bypasses the surface.
    let currentHeadsFor (metric: MetricRef) (all: Fact list) : Fact list =
        let superseded = HashSet<string>(StringComparer.Ordinal)

        for f in all do
            match f.Supersedes with
            | Some sid -> superseded.Add sid |> ignore
            | None -> ()

        all
        |> List.filter (fun f -> f.Metric = metric && not (superseded.Contains f.FactId))

    /// Replace the metric's snapshot from `all`, the scope's facts in
    /// census (listing) order. The read-time rebuild below and the
    /// assert-time build both come through here, so a snapshot
    /// built at assert is the one a read would build over the same log —
    /// the same heads selection, the same row order, the same census.
    let rebuildSurfaceFrom (scopeId: string) (metric: MetricRef) (all: Fact list) : Async<FactSurfaceSnapshot option> = async {
        let heads = currentHeadsFor metric all

        // The census is every fact the rebuild actually READ — never the
        // listing's names. A blob that would not read this time is left
        // out, so the next read sees it as unseen and tries it again,
        // rather than recording as folded a fact whose row is missing.
        let! r = surface.Rebuild(scopeId, metric.Value, heads, all |> List.map _.FactId)

        return
            match r with
            | Ok snapshot ->
                cacheSurface scopeId metric.Value snapshot
                Some snapshot
            | Error _ -> None
    }

    let rebuildSurface (scopeId: string) (metric: MetricRef) : Async<FactSurfaceSnapshot option> = async {
        let! all = loadAll scopeId
        return! rebuildSurfaceFrom scopeId metric all
    }

    /// Bring a snapshot up to date against the scope's fact census, or
    /// rebuild it. `None` means "could not produce a trustworthy snapshot"
    /// — the caller enumerates, which is always available and always
    /// right.
    let reconcileSurface
        (scopeId: string)
        (metric: MetricRef)
        (logIds: string list)
        (logCensus: FactCensusValue)
        (existing: FactSurfaceSnapshot option)
        : Async<FactSurfaceSnapshot option> =
        async {
            match existing with
            | Some snapshot when not snapshot.Stale ->
                let folded = FactCensus.valueOf snapshot.Census

                if folded = logCensus then
                    // The same count and the same digest: the same ids (the
                    // one assumption, stated in FactSurface.fs) — and the
                    // converged path never materialises the difference.
                    return Some snapshot
                elif logCensus.Count - folded.Count > surfaceOptions.MaxIncrementalFold then
                    // More unseen facts than the policy folds one by one:
                    // one enumeration is cheaper, whatever the decode says.
                    return! rebuildSurface scopeId metric
                else
                    match FactCensus.unseen snapshot.Census logIds with
                    | Error _ ->
                        // Undecodable, a departed fact (an erasure), or a
                        // key collision: rebuild from the log rather than
                        // reason about which rows survived.
                        return! rebuildSurface scopeId metric
                    | Ok missing ->
                        let! fetched = missing |> List.map (load scopeId) |> BlobFanOut.run
                        let facts = fetched |> Array.choose id |> Array.toList

                        if List.length facts <> List.length missing then
                            return! rebuildSurface scopeId metric
                        else
                            // Ascending `AsOf` is a topological order over
                            // the supersession edges (law L3).
                            let folded, _ =
                                FactSurfaceFold.applyFacts metric.Value (facts |> List.sortBy _.AsOf) snapshot

                            // Belt and braces: a decoded difference is only
                            // trusted when the fold lands exactly on the
                            // log's census.
                            if FactCensus.valueOf folded.Census <> logCensus then
                                return! rebuildSurface scopeId metric
                            else
                                let! put = surface.Put(scopeId, metric.Value, folded)

                                match put with
                                | Ok() -> cacheSurface scopeId metric.Value folded
                                | Error _ -> ()

                                return Some folded
            | _ -> return! rebuildSurface scopeId metric
        }

    /// Run the population question over a reconciled snapshot. `None` means
    /// the projection declined — the caller enumerates, which is always
    /// available and always right.
    let answerFromSnapshot
        (scopeId: string)
        (query: PopulationQuery)
        (direction: RankDirection)
        (metricDef: MetricDefinition option)
        (snapshot: FactSurfaceSnapshot)
        : Async<PopulationResult option> =
        async {
            let t = clock().ToUniversalTime()

            // A head stamped in the FUTURE relative to this read's instant
            // has not happened yet under law L4, so the enumeration hides
            // it — and, where it superseded something, shows that
            // predecessor instead. A heads-only projection cannot produce
            // the predecessor, so it declines the whole question rather
            // than answer it differently. Ordinary transaction times never
            // trip this; clock skew across replicas and an out-of-band
            // write do, and those are exactly the cases where a silently
            // different answer would be worst.
            if snapshot.Rows |> List.exists (fun r -> r.Member.AsOf > t) then
                return None
            else
                let admitted = FactSurfaceRead.matching query snapshot

                let selected =
                    match query.Methods with
                    | AllCompetingMethods -> admitted
                    | OneMethod m ->
                        let identity = Fact.methodIdentity m
                        admitted |> List.filter (fun x -> x.MethodIdentity = identity)
                    | CanonicalMethodOnly ->
                        match registry with
                        | None -> admitted
                        | Some _ ->
                            let selector = metricDef |> Option.bind _.CanonicalMethod

                            PopulationSelection.canonicalHeads
                                PopulationMember.competitionKey
                                _.MethodIdentity
                                (fun _ -> selector)
                                admitted

                let population =
                    match query.Threshold with
                    | None -> selected
                    | Some threshold ->
                        selected
                        |> List.filter (fun x -> ValueThreshold.satisfiesMagnitude threshold x.Magnitude)

                let policy = stalenessOf metricDef

                let stats =
                    PopulationStats.ofMembers
                        (fun x -> Freshness.deriveAt policy (Instant.ofDateTime x.AsOf) true (Instant.ofDateTime t))
                        population

                let k = PopulationQuery.effectiveTopK query
                let ranked = PopulationRanking.rankMembers direction population

                // The only fact reads a population question costs: the page
                // it actually returns, bounded by the contract's `MaxTopK`
                // rather than by the population's size.
                let! page =
                    ranked
                    |> List.truncate k
                    |> List.map (fun x -> load scopeId x.FactId)
                    |> BlobFanOut.run

                let resolved = page |> Array.choose id

                if resolved.Length <> min k (List.length ranked) then
                    // A ranked head could not be re-read. Returning a short
                    // ranking would be a different answer, not a slower one
                    // — so decline and let the caller enumerate.
                    return None
                else
                    return
                        Some {
                            Ranked = Array.toList resolved
                            Direction = direction
                            EffectiveTopK = k
                            Truncated = List.length ranked > k
                            Stats = stats
                        }
        }

    /// The metric's snapshot, converged against the census `names` — from
    /// the parse cache when the census matches, otherwise read, folded or
    /// rebuilt. `None` means "could not produce a trustworthy snapshot":
    /// the caller enumerates, which is always available and always right.
    /// Shared by the population read and the series read.
    let convergedSurface
        (scopeId: string)
        (metric: MetricRef)
        (names: string list)
        : Async<FactSurfaceSnapshot option> =
        // The census value: one key per listed id, which is what both the
        // reconcile and the parse cache compare against.
        let logIds = names |> List.map factIdOfBlob
        let logCensus = FactCensus.valueOfIds logIds

        // One convergence per (scope, metric, census) in flight.
        sharedConvergence struct (scopeId, metric.Value, logCensus)
        <| async {
            let! cached = async {
                match surfaceCache with
                | None -> return None
                | Some cache ->
                    match cache.TryGet(scopeId, metric.Value, logCensus) with
                    | None -> return None
                    | Some snapshot ->
                        // A hit still asks whether the snapshot blob exists —
                        // one probe, never a download — so `FactSurface.drop`
                        // flushes every replica's cache as well as the blob,
                        // and remains the operator's lever it was before the
                        // cache.
                        let! present = storage.Exists(scopeId, FactSurface.blobName metric.Value)

                        if present then
                            return Some snapshot
                        else
                            cache.Evict(scopeId, metric.Value)
                            return None
            }

            match cached with
            | Some snapshot -> return Some snapshot
            | None ->
                let! existing = surface.Get(scopeId, metric.Value)

                // A snapshot already converged is remembered here; the reconcile
                // remembers the ones it folds or rebuilds.
                match existing with
                | Some snapshot when not snapshot.Stale && FactCensus.valueOf snapshot.Census = logCensus ->
                    cacheSurface scopeId metric.Value snapshot
                | _ -> ()

                return! reconcileSurface scopeId metric logIds logCensus existing
        }

    let surfacePopulation
        (scopeId: string)
        (query: PopulationQuery)
        (direction: RankDirection)
        (metricDef: MetricDefinition option)
        : Async<PopulationResult option> =
        async {
            // The census. This is the same `List` call `loadAll` makes
            // first, so consulting the surface costs nothing the
            // enumeration would not have paid anyway — the saving is the
            // per-fact download and deserialisation that follows it.
            let! names = storage.List(scopeId, factsPrefix)

            if List.length names < surfaceOptions.MinimumHeads then
                // GP 13 — below the threshold a surface cannot pay for
                // itself, so none is built and the blob layout is
                // unchanged.
                return None
            else
                match! convergedSurface scopeId query.Metric names with
                | None -> return None
                | Some snapshot -> return! answerFromSnapshot scopeId query direction metricDef snapshot
        }

    // ─── The series read through the surface ─────────────
    //
    // A current-heads query that names a metric and no subject — the fact
    // browse's chart read, one metric across a subject branch over a period
    // range — used to enumerate: the point-read index is keyed by (subject,
    // metric) and has no prefix that walks one metric across subjects. The
    // metric surface already holds exactly that walk: one row per current
    // head of the metric, carrying the head's subject, period, `AsOf`,
    // method identity and fact id. So the read takes the rows the query's
    // period, method and subject branch admit, and downloads
    // those heads and no others.
    //
    // **Why the surface and not a by-metric leaf set beside the point-read index's.**
    // The deciding case is a slice-scoped run that supersedes one period.
    // A leaf set gains one leaf per new fact and keeps the superseded
    // fact's, so a read through it downloads every fact of the metric in
    // the range — heads AND the history behind them — and grows with each
    // revision. The surface folds the run's facts into its snapshot at
    // assert (one read and one write per touched metric per batch, which
    // the population read already pays) and drops the superseded rows, so
    // a read downloads the heads it returns. A replica that missed the
    // batch folds the difference it decodes from the census, one fact read
    // per unseen fact, and rebuilds only past `MaxIncrementalFold`.
    //
    // **Rows narrow; the pipeline decides — as the index's leaves do.** The
    // rows admit a superset (a `Local` period endpoint is widened by the
    // index's own tolerance), and the facts they admit run through the query
    // pipeline in census order, exactly as the enumeration's would. The read
    // declines, and the caller enumerates, wherever a heads-only snapshot
    // could answer differently from the log: a historical `AsOf`, a full
    // history (`IncludeSuperseded`), an admitted head stamped after the
    // read's instant (law L4 would show its predecessor, which a snapshot
    // does not hold), and an admitted head the census or a download cannot
    // produce.

    /// Could this surface row's head overlap `period`? The enumeration's
    /// test on the row's endpoints, widened for a `Local` endpoint, whose
    /// read-back ticks depend on the reading machine's zone.
    let rowMayOverlap (period: TemporalExtent) (m: PopulationMember) : bool =
        let slack (d: DateTime) =
            if d.Kind = DateTimeKind.Local then
                FactIndexLayout.LocalTolerance
            else
                0L

        period.From.Ticks < m.PeriodTo.Ticks + slack m.PeriodTo
        && m.PeriodFrom.Ticks - slack m.PeriodFrom < period.To.Ticks

    /// The surface rows a metric-only, current-heads query can concern, in
    /// census order, each beside its fact's blob name; `None` when the
    /// surface declines. `competition` keeps every method's heads (the
    /// competition indicator needs them); otherwise a named method narrows
    /// the rows as well.
    let surfaceAdmitted
        (scopeId: string)
        (query: FactQuery)
        (metric: MetricRef)
        (competition: bool)
        (t: DateTime)
        (names: string list)
        : Async<(FactSurfaceRow * string) list option> =
        async {
            if List.length names < surfaceOptions.MinimumHeads then
                return None
            else
                match! convergedSurface scopeId metric names with
                | None -> return None
                | Some snapshot ->
                    let methodIdentity =
                        if competition then
                            None
                        else
                            query.Method |> Option.map Fact.methodIdentity

                    // The rows carry the subject, so a subject branch
                    // narrows before anything downloads.
                    let admitsSubject = FactQuery.admitsSubject query

                    let admitted =
                        snapshot.Rows
                        |> List.filter (fun row ->
                            let m = row.Member

                            admitsSubject m.Subject
                            && (query.PeriodOverlaps |> Option.forall (fun p -> rowMayOverlap p m))
                            && (methodIdentity |> Option.forall (fun identity -> identity = m.MethodIdentity)))

                    if admitted |> List.exists (fun row -> row.Member.AsOf > t) then
                        return None
                    else
                        let census = Dictionary<string, int * string>(StringComparer.Ordinal)
                        names |> List.iteri (fun i name -> census[factIdOfBlob name] <- (i, name))

                        let chosen =
                            admitted
                            |> List.choose (fun row ->
                                match census.TryGetValue row.Member.FactId with
                                | true, (i, name) -> Some(i, (row, name))
                                | _ -> None)
                            |> List.sortBy fst
                            |> List.map snd

                        return
                            if List.length chosen <> List.length admitted then
                                None
                            else
                                Some chosen
        }

    /// The heads a metric-only, current-heads query can concern, read
    /// through the metric's surface; `None` when the surface declines.
    let surfaceCandidates
        (scopeId: string)
        (query: FactQuery)
        (metric: MetricRef)
        (competition: bool)
        (t: DateTime)
        (names: string list)
        : Async<Fact list option> =
        async {
            match! surfaceAdmitted scopeId query metric competition t names with
            | None -> return None
            | Some chosen ->
                let! facts = loadNames scopeId (chosen |> List.map snd)

                return
                    if List.length facts = List.length chosen then
                        Some facts
                    else
                        None
        }

    // ─── The series read answered from the rows ──────────
    //
    // The browse's chart read is a current-heads query naming a metric, a
    // method and no subject. `surfaceCandidates` above downloads each head
    // the rows admit and runs the query pipeline over the facts; but for
    // this query every step of that pipeline is decided by what a row
    // already holds — the subject branch, the exact period overlap, the
    // method, L4 visibility (every row is a head, and a head stamped after
    // the read's instant declines) and the listing's order (census order,
    // then a stable sort on subject hierarchy and period start). So the
    // rows ARE the answer, and nothing downloads but the snapshot.
    //
    // **Where it declines, and the caller reads facts.** Wherever the fact
    // path declines (above), and also: a method-less query (canonical
    // selection reads the registry over competing heads — a different
    // pipeline, and not the chart's); and an admitted row with a `Local`
    // instant, whose read-back from a fact blob depends on the reading
    // machine's zone, so the row and the fact could disagree about the
    // instant itself.

    /// Whether the rows can answer a query, whatever its metric: one method,
    /// no subject, current heads, now.
    let rowsMayAnswer (query: FactQuery) =
        query.Subject.IsNone
        && query.Method.IsSome
        && surfaceOptions.Enabled
        && query.AsOf.IsNone
        && not query.IncludeSuperseded

    /// The rows one metric's query returns at `t` over the census `names`,
    /// in the order `Query` returns its facts; `None` when the surface cannot
    /// answer it.
    let surfaceRowsAt
        (scopeId: string)
        (query: FactQuery)
        (metric: MetricRef)
        (t: DateTime)
        (names: string list)
        : Async<FactSurfaceRow list option> =
        async {
            match! surfaceAdmitted scopeId query metric false t names with
            | None -> return None
            | Some chosen ->
                let rows = chosen |> List.map fst

                let zoned (d: DateTime) = d.Kind = DateTimeKind.Local

                if
                    rows
                    |> List.exists (fun r ->
                        zoned r.Member.PeriodFrom || zoned r.Member.PeriodTo || zoned r.Member.AsOf)
                then
                    return None
                else
                    let overlaps (r: FactSurfaceRow) =
                        query.PeriodOverlaps
                        |> Option.forall (fun p ->
                            p.From < Instant.ofDateTime r.Member.PeriodTo
                            && Instant.ofDateTime r.Member.PeriodFrom < p.To)

                    return
                        rows
                        |> List.filter overlaps
                        |> List.sortBy (fun r -> r.Member.Subject.Hierarchy, r.Member.PeriodFrom)
                        |> Some
        }

    /// The rows a metric-only, one-method, current-heads query returns, in
    /// the order `Query` returns its facts; `None` when the surface cannot
    /// answer it — the caller then queries facts, which is always right.
    let surfaceSeriesRows (scopeId: string) (query: FactQuery) : Async<FactSurfaceRow list option> = async {
        match query.Metric with
        | Some metric when rowsMayAnswer query ->
            let t = clock().ToUniversalTime()
            let! names = storage.List(scopeId, factsPrefix)
            return! surfaceRowsAt scopeId query metric t names
        | _ -> return None
    }

    /// `surfaceSeriesRows` for each of `metrics`, at one instant over one
    /// census: the listing is read once for the slice, and each metric's
    /// surface once. `None` when any metric's surface cannot answer.
    let surfaceSliceRows
        (scopeId: string)
        (query: FactQuery)
        (metrics: MetricRef list)
        : Async<(MetricRef * FactSurfaceRow list) list option> =
        async {
            match metrics with
            | _ :: _ when rowsMayAnswer query ->
                let t = clock().ToUniversalTime()
                let! names = storage.List(scopeId, factsPrefix)

                let rec read (answered: (MetricRef * FactSurfaceRow list) list) (remaining: MetricRef list) = async {
                    match remaining with
                    | [] -> return Some(List.rev answered)
                    | metric :: rest ->
                        match! surfaceRowsAt scopeId { query with Metric = Some metric } metric t names with
                        | None -> return None
                        | Some rows -> return! read ((metric, rows) :: answered) rest
                }

                return! read [] metrics
            | _ -> return None
        }

    /// Answer a fact query: the candidates — through the metric surface for
    /// a current-heads query naming a metric and no subject,
    /// through the point-read index or the enumeration otherwise — then the
    /// shared pipeline over them.
    let answerQuery (scopeId: string) (query: FactQuery) (competition: bool) : Async<Fact list * Fact list> = async {
        let t = query.AsOf |> Option.defaultValue (clock().ToUniversalTime())

        let! all =
            match query.Subject, query.Metric with
            | None, Some metric when surfaceOptions.Enabled && query.AsOf.IsNone && not query.IncludeSuperseded -> async {
                // One census for both outcomes: the surface's, or the
                // enumeration it falls back to.
                let! names = storage.List(scopeId, factsPrefix)
                let! viaSurface = surfaceCandidates scopeId query metric competition t names

                match viaSurface with
                | Some heads -> return heads
                | None -> return! loadNames scopeId names
              }
            | _ -> queryCandidates scopeId query

        return runQuery query t all
    }

    let runPopulation (scopeId: string) (query: PopulationQuery) : Async<Result<PopulationResult, string>> = async {
        let metricDef = registry |> Option.bind (fun r -> r.TryGetMetric query.Metric.Value)

        // Resolve the ordering FIRST: a refusal (GP 9 — an unresolvable
        // direction is never guessed) costs no store read, and the caller
        // gets the same answer whether or not the population exists.
        match PopulationOrdering.resolve query.Metric.Value query.Ordering (metricDef |> Option.map _.Direction) with
        | Error refusal -> return Error refusal
        | Ok direction ->
            // A historical read bypasses the surface. The
            // surface holds current heads; reconstructing what was current
            // at `t` needs the facts a later assertion superseded, which is
            // precisely what a heads-only projection has dropped.
            // Correct-but-slow for the rare replay question, by design.
            let usesSurface = surfaceOptions.Enabled && query.AsOf.IsNone

            let! viaSurface =
                if usesSurface then
                    surfacePopulation scopeId query direction metricDef
                else
                    async.Return None

            match viaSurface with
            | Some result -> return Ok result
            | None ->
                let! enumerated = enumeratePopulation scopeId query direction metricDef
                return Ok enumerated
    }

    // Assert-time maintenance. Best effort by construction:
    // the fact is already durable when this runs, the surface is derived,
    // and the read path reconciles against the log regardless — so every
    // failure here costs a slower read and never a different answer. The
    // ladder is: fold the fact in; if that fails, flush the snapshot; if
    // the flush fails too, mark it stale. Nothing here can fail an
    // `Assert`.
    let maintainSurface (scopeId: string) (fact: Fact) : Async<unit> = async {
        if not surfaceOptions.Enabled then
            return ()
        else
            try
                let! updated = surface.Update(scopeId, fact.Metric.Value, fact)

                match updated with
                | Ok None -> return ()
                | Ok(Some written) ->
                    // Converged against the log as this replica last read
                    // it plus this fact: a read whose census matches may
                    // answer from it without a download.
                    cacheSurface scopeId fact.Metric.Value written
                    return ()
                | Error _ ->
                    do! surface.Drop(scopeId, fact.Metric.Value)
                    let! still = surface.Get(scopeId, fact.Metric.Value)

                    if still.IsSome then
                        do! surface.MarkStale(scopeId, fact.Metric.Value)
            with ex ->
                surfaceFault scopeId fact.Metric.Value "fold" ex

                try
                    do! surface.MarkStale(scopeId, fact.Metric.Value)
                with ex ->
                    surfaceFault scopeId fact.Metric.Value "stale mark" ex
    }

    // Assert-time maintenance for a BATCH. The same seam,
    // the same fold, and the same best-effort ladder as `maintainSurface`
    // above — one round trip per metric the batch touched, instead of one
    // per fact.
    //
    // Two details are load-bearing, and both are properties of
    // `FactSurfaceFold.applyFact` rather than of this function:
    //
    //  1. **Ascending `AsOf` order.** Supersession strictly increases
    //     `AsOf` within a lineage (law L3), so ascending `AsOf` is a
    //     topological order over the batch's edges; folding a successor
    //     before its predecessor would leave a row nothing ever retires.
    //     `applyFact` states this requirement of its batch callers, and
    //     this is the caller it means.
    //  2. **The WHOLE batch is folded into EVERY touched metric's
    //     snapshot**, not just that metric's own facts. A scope's facts
    //     share one blob prefix, so a snapshot's census accounts for its
    //     neighbours' facts too — `applyFact` absorbs an out-of-metric
    //     fact without making it a row, which is exactly what keeps
    //     the census count (`FactCensus.valueOf`) comparable to the scope's blob
    //     count. Absorbing them here is precisely what the read-time
    //     reconcile would otherwise do, through the same function; doing
    //     it now leaves the snapshot converged rather than one incremental
    //     fold behind.
    //
    // Nothing here can fail an `AssertBatch`: the facts are already
    // durable, the surface is derived, and the read path reconciles
    // against the log regardless — so every failure costs a slower read
    // and never a different answer.
    //
    // **An absent snapshot.** With no snapshot there is
    // nothing to fold into, and in general nothing to build from: the
    // batch knows its own facts, not the metric's earlier ones. Except
    // when the write core loaded the whole scope to find lineage heads —
    // the point-read index not consulted (below its threshold, or crossing
    // it in this batch) or incomplete — and hands those facts back as
    // `scopeInHand`. Then the earlier facts plus the facts just written ARE
    // the scope, and each absent snapshot is built with writes and no
    // fact reads, so the first browse after a first upload does not
    // enumerate. The indexed (`Complete`) path reads only the touched
    // lineages' heads, holds no scope, and passes `None`: its metrics keep
    // build-on-first-read.
    let buildAbsentSurfaces (scopeId: string) (scopeInHand: Fact list) (written: Fact list) (metrics: MetricRef list) = async {
        // One listing after the writes: the census a read would take,
        // in the order it would take it. A listed fact not in hand
        // (another writer's, landing concurrently) is left out of the
        // census exactly as an unreadable blob is left out of a
        // read-time rebuild's, so the next read folds it as unseen.
        let! names = storage.List(scopeId, factsPrefix)

        // The read path's gate (GP 13): below it no read consults a
        // surface, so none is built.
        if List.length names >= surfaceOptions.MinimumHeads then
            let inHand = Dictionary<string, Fact>(StringComparer.Ordinal)

            for f in Seq.append scopeInHand written do
                inHand[f.FactId] <- f

            let all =
                names
                |> List.choose (fun name ->
                    match inHand.TryGetValue(factIdOfBlob name) with
                    | true, f -> Some f
                    | _ -> None)

            for metric in metrics do
                try
                    let! _ = rebuildSurfaceFrom scopeId metric all
                    ()
                with ex ->
                    // Best effort: the metric's first read builds it.
                    surfaceFault scopeId metric.Value "build" ex
    }

    let maintainSurfaceBatch (scopeId: string) (scopeInHand: Fact list option) (facts: Fact list) : Async<unit> = async {
        if not surfaceOptions.Enabled || List.isEmpty facts then
            return ()
        else
            let ordered = facts |> List.sortBy _.AsOf
            let metrics = facts |> List.map _.Metric |> List.distinct
            let absent = ResizeArray<MetricRef>()

            for metric in metrics do
                try
                    let! existing = surface.Get(scopeId, metric.Value)

                    match existing with
                    // No snapshot yet is not a failure: built below when the
                    // scope is in hand, otherwise left to the first read.
                    | None -> absent.Add metric
                    | Some snapshot ->
                        // Linear in the batch: one walk of the
                        // snapshot's rows, however many heads the batch
                        // supersedes.
                        let folded, _ = FactSurfaceFold.applyFacts metric.Value ordered snapshot

                        let! put = surface.Put(scopeId, metric.Value, folded)

                        match put with
                        | Ok() -> cacheSurface scopeId metric.Value folded
                        | Error _ ->
                            do! surface.Drop(scopeId, metric.Value)
                            let! still = surface.Get(scopeId, metric.Value)

                            if still.IsSome then
                                do! surface.MarkStale(scopeId, metric.Value)
                with ex ->
                    surfaceFault scopeId metric.Value "batch fold" ex

                    try
                        do! surface.MarkStale(scopeId, metric.Value)
                    with ex ->
                        surfaceFault scopeId metric.Value "stale mark" ex

            match scopeInHand with
            | Some before when absent.Count > 0 ->
                try
                    do! buildAbsentSurfaces scopeId before facts (List.ofSeq absent)
                with ex ->
                    surfaceFault scopeId "(listing)" "build" ex
            | _ -> ()
    }

    // ─── The blob executor ────────────────────────────────────────────
    //
    // What asserting drafts MEANS is `FactWrite.plan` (Facts.Core): the
    // idempotency test, the lineage heads, the `AsOf` rule, the supersession
    // edges, the receipt and the audit rows. This executor reads what the
    // plan needs — the census, and the heads of the lineages the request
    // touches — asks for the plan, and persists the facts it names, with
    // their point-read index leaves. The scalar `Assert` is a request of
    // one, not a second copy of the derivation.
    //
    // The caller writes the plan's audit rows and maintains the surface,
    // the two steps that differ between the scalar and batch members.
    let writeDrafts
        (operation: string)
        (scopeId: string)
        (request: WriteRequest)
        : Async<Result<DraftsWritten, FactStoreError>> =
        async {
            use _ = forgettingListing scopeId

            // The census. The blob name IS the fact id (the same property
            // the metric surface rests on), so presence is decided by a
            // single `List` call — no download per draft, at any batch size.
            // This is what makes re-running an unchanged population cost one
            // round trip rather than one per subject.
            let! names = storage.List(scopeId, factsPrefix)
            let stored = HashSet<string>(names |> List.map factIdOfBlob, StringComparer.Ordinal)
            let addressed = request.Drafts

            if addressed |> List.forall (fun d -> stored.Contains d.FactId) then
                // Every draft is already stored, so no lineage head is needed
                // and the log is never read. An empty batch takes this branch
                // too, vacuously.
                return
                    Ok {
                        Plan = FactWrite.plan (clock().ToUniversalTime()) stored.Contains [] request
                        ScopeInHand = None
                    }
            else
                let! index = readIndex scopeId names

                // The scope as read, when this call reads all of
                // it (the enumerating branch below).
                let scopeInHand: Fact list option ref = ref None

                // A batch that takes the scope from below the index
                // threshold to at or above it indexes the scope as it goes. It
                // used to decide "not consulted" from the census it STARTED with
                // and write no leaf, so a first upload of thousands of facts left
                // the index empty and the first point read after it enumerated
                // the scope (a consumer deployment measured 1,755 downloads for a
                // handful of point reads at 1,742 facts). The census plus the
                // distinct addresses not yet stored is exactly the scope's size
                // once the writes land.
                let crossesThreshold =
                    match index with
                    | NotConsulted when indexOptions.Enabled ->
                        let unstored =
                            addressed
                            |> List.map _.FactId
                            |> List.distinct
                            |> List.filter (fun factId -> not (stored.Contains factId))
                            |> List.length

                        List.length names + unstored >= indexOptions.MinimumFacts
                    | _ -> false

                // The stored facts the plan derives heads from.
                let! lineageFacts = async {
                    match index with
                    | Complete(leaves, census) ->
                        // The heads of the lineages this request
                        // touches, and no others, through the index. A leaf names
                        // its fact's `AsOf`, so each lineage's head is DECIDED from
                        // the leaves and only the winner is read, to confirm it:
                        // one read per touched lineage that has a head, none for a
                        // new lineage. A winner that does not confirm (unreadable,
                        // another lineage behind a tolerant leaf, a leaf that
                        // disagrees with its fact) sends that lineage to the full
                        // rule over every candidate that reads.
                        let touched =
                            addressed
                            |> List.filter (fun d -> not (stored.Contains d.FactId))
                            |> List.distinctBy _.Lineage

                        let candidates =
                            touched
                            |> List.map (fun d ->
                                let lineage =
                                    lineageLeaves leaves d.Draft.Subject d.Draft.Metric d.Draft.Period d.Draft.Method

                                let names = lineage |> admittedNames census

                                // The winner by the head rule over the leaves' own
                                // `AsOf`, in census order: first among equals.
                                let ticksOf =
                                    lineage
                                    |> List.map (fun l -> l.FactId, l.AsOfTicks)
                                    |> List.distinctBy fst
                                    |> dict

                                let winner =
                                    names
                                    |> List.fold
                                        (fun acc name ->
                                            let ticks = ticksOf[factIdOfBlob name]

                                            match acc with
                                            | Some(_, best) when best >= ticks -> acc
                                            | _ -> Some(name, ticks))
                                        None

                                d.Lineage, names, winner)

                        let! confirmed =
                            candidates
                            |> List.map (fun (key, _, winner) -> async {
                                match winner with
                                | None -> return None
                                | Some(name, ticks) ->
                                    let! read = loadNames scopeId [ name ]

                                    match read with
                                    | [ f ] when Fact.lineageKey f = key && f.AsOf.Ticks = ticks -> return Some(Ok f)
                                    | _ -> return Some(Error())
                            })
                            |> BlobFanOut.run

                        let heads = ResizeArray<Fact>()

                        for (key, names, _), outcome in Seq.zip candidates confirmed do
                            match outcome with
                            | None -> ()
                            | Some(Ok head) -> heads.Add head
                            | Some(Error()) ->
                                let! lineage = loadNames scopeId names

                                match lineage |> List.filter (fun f -> Fact.lineageKey f = key) |> FactWrite.headOf with
                                | Some head -> heads.Add head
                                | None -> ()

                        return List.ofSeq heads
                    | NotConsulted
                    | Incomplete _ ->
                        let! all = loadAll scopeId
                        scopeInHand.Value <- Some all

                        match index with
                        | Incomplete indexed -> do! repairIndex scopeId all indexed
                        // Crossing: the facts already stored are in hand, so their
                        // leaves cost writes and no reads; this request's own
                        // follow its fact writes below.
                        | NotConsulted when crossesThreshold ->
                            do! repairIndex scopeId all (HashSet<string>(StringComparer.Ordinal))
                        | _ -> ()

                        return all
                }

                // The plan, entirely in memory: nothing is written until every
                // draft is derived, so no derivation ever sees a half-written log.
                match FactWrite.collisions lineageFacts request with
                | _ :: _ as pairs -> return Error(FactStoreError.Refused(FactWrite.describeCollisions pairs))
                | [] ->

                    let plan =
                        FactWrite.plan (clock().ToUniversalTime()) stored.Contains lineageFacts request

                    // The writes. Independent by construction — one blob per
                    // content address, and the plan never names one address twice —
                    // so they parallelise without ordering risk.
                    let! writeResults =
                        plan.Facts
                        |> Seq.map (fun f -> async {
                            let! r = storage.Upload(scopeId, blobName f.FactId, serialise f)
                            return f, r
                        })
                        |> BlobFanOut.run

                    // The index leaves, with the fact writes and after
                    // them: a leaf is written only for a fact that is durable, so no
                    // leaf ever names a fact this call failed to store. A leaf that
                    // fails is noticed by the next consulting read's census check,
                    // which enumerates and rewrites it. Below the threshold — counted
                    // after this request's writes — none.
                    match index with
                    | NotConsulted when not crossesThreshold -> ()
                    | NotConsulted
                    | Incomplete _
                    | Complete _ ->
                        do!
                            writeResults
                            |> Array.choose (fun (f, r) ->
                                match r with
                                | Ok _ -> Some f
                                | Error _ -> None)
                            |> List.ofArray
                            |> writeLeaves scopeId
                            |> Async.Ignore

                    let failures =
                        writeResults
                        |> Array.choose (fun (f, r) ->
                            match r with
                            | Error e -> Some(f.FactId, e)
                            | Ok _ -> None)

                    match failures with
                    | [||] ->
                        do! maintainTaintIndex scopeId plan

                        return
                            Ok {
                                Plan = plan
                                ScopeInHand = scopeInHand.Value
                            }
                    | [| (_, e) |] ->
                        // The scalar path's message, verbatim — a batch of one
                        // must fail the way `Assert` has always failed.
                        return Error(FactStoreError.StorageFault(operation, sprintf "fact store write failed: %s" e))
                    | many ->
                        let named =
                            many
                            |> Array.truncate 10
                            |> Array.map (fun (factId, e) -> sprintf "[%s] %s" factId e)
                            |> String.concat "; "

                        let more =
                            if many.Length > 10 then
                                sprintf " (and %d more)" (many.Length - 10)
                            else
                                ""

                        return
                            Error(
                                FactStoreError.StorageFault(
                                    operation,
                                    (sprintf
                                        "fact store write failed for %d of %d facts: %s%s"
                                        many.Length
                                        writeResults.Length
                                        named
                                        more)
                                )
                            )
        }

    /// Every policy and a logger: a faulted read is logged as well as
    /// counted (`ReadFaults`).
    new
        (
            storage: IBlobStorage,
            events: IEventStore,
            registry: Grounding.IMetricRegistry option,
            clock: unit -> DateTime,
            surfaceOptions: FactSurfaceOptions,
            indexOptions: FactIndexOptions,
            logger: ILogger option
        ) =
        BlobFactStore(storage, events, registry, clock, surfaceOptions, indexOptions, logger, TimeProvider.System)

    /// The four-argument shape, from before the metric surface, on the default surface policy.
    /// An explicit secondary constructor rather than an optional parameter
    /// on the primary: an optional argument folds into one widened
    /// constructor and the four-argument token disappears, which is a
    /// break for every existing caller.
    new(storage: IBlobStorage, events: IEventStore, registry: Grounding.IMetricRegistry option, clock: unit -> DateTime) =
        BlobFactStore(storage, events, registry, clock, FactSurfaceOptions.defaults)

    /// The five-argument shape, from before the point-read index, on the default point-read index
    /// policy — a secondary constructor for the same reason as the one
    /// above.
    new
        (
            storage: IBlobStorage,
            events: IEventStore,
            registry: Grounding.IMetricRegistry option,
            clock: unit -> DateTime,
            surfaceOptions: FactSurfaceOptions
        ) =
        BlobFactStore(storage, events, registry, clock, surfaceOptions, FactIndexOptions.defaults)

    /// The six-argument shape, with no logger: a faulted read is still
    /// counted (`ReadFaults`) and still fails the read, it is just not
    /// logged here.
    new
        (
            storage: IBlobStorage,
            events: IEventStore,
            registry: Grounding.IMetricRegistry option,
            clock: unit -> DateTime,
            surfaceOptions: FactSurfaceOptions,
            indexOptions: FactIndexOptions
        ) =
        BlobFactStore(storage, events, registry, clock, surfaceOptions, indexOptions, None)

    /// How many fact reads have failed with a `FactReadFault` since this
    /// store was built. Each one also failed the read that met it.
    member _.ReadFaults = Interlocked.Read(&readFaults[0])

    /// How many surface-maintenance steps of a write have failed since this
    /// store was built — a fold, a stale mark, or a build of an
    /// absent snapshot. None failed the write that met it; each was logged.
    member _.SurfaceFaults = Interlocked.Read(&surfaceFaults[0])

    /// How many disclosure-taint indexes this store has rebuilt from a
    /// scope's facts because none was stored. Each was logged.
    member _.TaintIndexRebuilds = Interlocked.Read(&taintIndexRebuilds[0])

    /// Rebuild the point-read index from the scope's facts —
    /// the blob index's `Rebuild` shape. Idempotent, safe to run concurrently
    /// with writes, and it deletes nothing: a leaf whose fact is gone is
    /// ignored by every read, because reads consult only census members.
    /// Writes regardless of the size threshold — an operator asking for a
    /// rebuild gets one. Returns the number of facts indexed.
    member _.RebuildIndex(scopeId: string) : Async<int> = async {
        use _ = forgettingListing scopeId
        let! all = loadAll scopeId
        return! writeLeaves scopeId all
    }

    /// The store's own answer to `query` in the shard `scopeId`, through the
    /// read path `IFactStore.Query` takes. An OPERATOR surface, like
    /// `ExportScope` beside it: reachable only by code holding the concrete
    /// executor (a composition root's operator task, such as the migration's
    /// differential check), never through `IFactStore`, whose every member
    /// takes a resolved scope.
    member _.QueryShard(scopeId: string, query: FactQuery) : Async<Fact list> = async {
        let! _, listing = answerQuery scopeId query false
        return listing
    }

    /// How many fact blobs the scope holds — one listing, no
    /// download, so a caller can refuse a scope too large to read whole
    /// before reading any of it.
    member _.CountScope(scopeId: string) : Async<int> = async {
        let! names = storage.List(scopeId, factsPrefix)
        return names.Length
    }

    /// Every fact blob in the scope, read whole: the facts
    /// exactly as stored — content address, transaction time, supersession
    /// link — and, unlike every query path, a named entry for each blob
    /// that failed to download, failed to parse, or holds a fact whose id
    /// is not its blob name. Read-only; writes no index and no audit.
    member _.ExportScope(scopeId: string) : Async<FactScopeExport> = async {
        let! names = storage.List(scopeId, factsPrefix)

        let! read =
            names
            |> List.map (fun name -> async {
                let! r = storage.Download(scopeId, name)

                return
                    match r with
                    | Error e -> Error(name, sprintf "download failed: %s" e)
                    | Ok bytes ->
                        try
                            let f = deserialiseForExport bytes

                            if f.FactId = factIdOfBlob name then
                                Ok f
                            else
                                Error(name, sprintf "holds fact %s, not the fact its name addresses" f.FactId)
                        with ex ->
                            Error(name, sprintf "does not parse as a fact: %s" ex.Message)
            })
            |> BlobFanOut.run

        return {
            Facts = read |> Array.choose Result.toOption |> List.ofArray
            Unreadable =
                read
                |> Array.choose (function
                    | Error e -> Some e
                    | Ok _ -> None)
                |> List.ofArray
        }
    }

    /// Move the scope's persisted fact ids onto the canonical
    /// frame, once. Each fact whose stored id is not `Fact.computeFor` of
    /// its own fields is re-keyed: written under its recomputed id with its
    /// `Supersedes` link mapped the same way (`FactIdMigration.plan`), given
    /// an index leaf, and only then is its old blob and old leaf deleted —
    /// every write lands before any delete, so a run interrupted anywhere
    /// is finished by running it again. The metric surfaces of every metric
    /// that moved are dropped and rebuild on their next read. Idempotent: a
    /// second run over a migrated scope plans nothing and writes nothing.
    ///
    /// `dryRun` reads and plans and writes nothing. A scope holding a blob
    /// that does not read as its own fact (`ExportScope`'s `Unreadable`),
    /// or a fact whose value is missing or null, is refused, dry run or not,
    /// naming each one, before anything is written. Run it with the
    /// deployment's writers stopped: the plan is a snapshot.
    member this.MigrateIds(scopeId: string, dryRun: bool) : Async<Result<FactIdMigrationReport, string>> = async {
        let! export = this.ExportScope scopeId

        // A fact's id is not made of its value, so a legacy fact with no
        // value reads here; it could never be written under a new id.
        let valueless =
            export.Facts
            |> List.filter (fun f -> isNull (box f.Value))
            |> List.map (fun f -> blobName f.FactId, "the fact's value is missing or null")

        match export.Unreadable @ valueless with
        | _ :: _ as unreadable ->
            let named =
                unreadable
                |> List.map (fun (name, why) -> sprintf "%s (%s)" name why)
                |> String.concat "; "

            return
                Error(
                    sprintf
                        "scope %s holds %d blob(s) that do not read as their own fact; nothing was migrated: %s"
                        scopeId
                        unreadable.Length
                        named
                )
        | [] ->
            let changes = FactIdMigration.plan export.Facts
            let report = FactIdMigration.report scopeId dryRun export.Facts.Length changes

            if dryRun || List.isEmpty changes then
                return Ok report
            else
                use _ = forgettingListing scopeId

                let! written =
                    changes
                    |> List.map (fun (_, after) -> async {
                        let! r = storage.Upload(scopeId, blobName after.FactId, serialise after)
                        return r |> Result.mapError (sprintf "%s: %s" after.FactId)
                    })
                    |> BlobFanOut.run

                match
                    written
                    |> Array.tryPick (function
                        | Error e -> Some e
                        | Ok _ -> None)
                with
                | Some failure ->
                    return
                        Error(
                            sprintf
                                "writing a migrated fact failed and nothing was deleted; run the migration again to finish it: %s"
                                failure
                        )
                | None ->
                    let! _ = changes |> List.map snd |> writeLeaves scopeId

                    let! deleted =
                        changes
                        |> List.filter (fun (before, after) -> before.FactId <> after.FactId)
                        |> List.map (fun (before, _) -> async {
                            // An orphaned leaf is ignored by every read (reads
                            // consult census members only), so its delete is
                            // tidying; the fact blob's is the one that counts.
                            let! _ = storage.Delete(scopeId, FactIndexLayout.leafName before) // best-effort-write: an orphaned leaf names an id the census no longer holds, so every read ignores it; a failed delete leaves an inert leaf, never a wrong read, and the migration's outcome is the fact-blob delete below
                            let! r = storage.Delete(scopeId, blobName before.FactId)
                            return r |> Result.mapError (sprintf "%s: %s" before.FactId)
                        })
                        |> BlobFanOut.run

                    for metric in changes |> List.map (fun (_, after) -> after.Metric.Value) |> List.distinct do
                        do! surface.Drop(scopeId, metric)

                        match surfaceCache with
                        | Some cache -> cache.Evict(scopeId, metric)
                        | None -> ()

                    match
                        deleted
                        |> Array.tryPick (function
                            | Error e -> Some e
                            | Ok _ -> None)
                    with
                    | Some failure ->
                        return
                            Error(
                                sprintf
                                    "every fact was written under its new id, but deleting an old copy failed; run the migration again to finish it: %s"
                                    failure
                            )
                    | None -> return Ok report
    }

    /// Sample the scope's facts and index leaves and check each side
    /// resolves to the other — the blob index's consistency check. A sampled
    /// fact with no leaf describing it is `UnindexedCanonicals`; a sampled
    /// leaf naming a fact the census does not hold is
    /// `OrphanedIndexEntries`. Neither ever changes an answer (the census
    /// check sends an incomplete index to the enumeration and an orphan is
    /// never read); drift is repaired by `RebuildIndex`. A scope the policy
    /// does not index (disabled, or below the threshold) reports an empty
    /// sample rather than a scope's worth of expected misses.
    member _.IndexConsistencyCheck
        (scopeId: string, sampleSize: int)
        : Async<SecondaryIndex.IndexConsistencyEntry list> =
        async {
            let! names = storage.List(scopeId, factsPrefix)

            let entry sample consistent orphans unindexed : SecondaryIndex.IndexConsistencyEntry = {
                StoreName = "facts"
                IndexName = FactIndex.Prefix.TrimEnd '/'
                SampleSize = sample
                ConsistentEntries = consistent
                OrphanedIndexEntries = orphans
                UnindexedCanonicals = unindexed
            }

            if not indexOptions.Enabled || List.length names < indexOptions.MinimumFacts then
                return [ entry 0 0 0 0 ]
            else
                let! leafNames = storage.List(scopeId, FactIndex.Prefix)
                let leaves = leafNames |> List.choose FactIndexLayout.tryParse
                let census = HashSet<string>(names |> List.map factIdOfBlob, StringComparer.Ordinal)
                let! sampled = names |> List.truncate (max sampleSize 0) |> loadNames scopeId

                let described (f: Fact) =
                    let subjectMetric = FactIndexLayout.subjectMetricKey f.Subject f.Metric
                    let methodHash = FactIndexLayout.methodHash f.Method

                    leaves
                    |> List.exists (fun l ->
                        l.FactId = f.FactId
                        && l.AsOfTicks = f.AsOf.Ticks
                        && FactIndexLayout.mayShareLineage subjectMetric f.Period methodHash l)

                let consistent = sampled |> List.filter described |> List.length

                let orphans =
                    leaves
                    |> List.truncate (max sampleSize 0)
                    |> List.filter (fun l -> not (census.Contains l.FactId))
                    |> List.length

                return [ entry sampled.Length consistent orphans (sampled.Length - consistent) ]
        }

    /// The metric surface's parse cache, or `None` when the
    /// surface policy is disabled. Internal: exposed to the test pack so
    /// "the cache is off when the surface is" is asserted, not assumed.
    member internal _.SurfaceCache: FactSurfaceCache option = surfaceCache

    /// The listings point queries share, or `None` when the index policy is
    /// disabled. Internal, for the same reason.
    member internal _.Listings: FactIndexListings option = listings

    /// Registry-less construction — the shape from before canonical-method selection, byte-for-byte.
    new(storage: IBlobStorage, events: IEventStore, clock: unit -> DateTime) =
        BlobFactStore(storage, events, None, clock)

    interface IDisclosureTaintIndexSource with
        member _.ReadTaintIndex(scope: ResolvedScope) = readTaintIndex scope.ScopeId

    interface IFactSeriesRowRead with
        member _.QuerySeriesRows(scope: ResolvedScope, query: FactQuery) = surfaceSeriesRows scope.ScopeId query

    interface IFactSliceRowRead with
        member _.QuerySliceRows(scope: ResolvedScope, query: FactQuery, metrics: MetricRef list) =
            surfaceSliceRows scope.ScopeId query metrics

    interface IFactStore with

        // The store keys on the resolved scope's shard id and on nothing
        // else. A read that meets a storage fault answers `StorageFault`
        // (counted and logged where it was met) — never a shorter answer.

        member _.Assert(scope: ResolvedScope, draft: FactDraft) : Async<Result<Fact, FactStoreError>> = async {
            let scopeId = scope.ScopeId

            try
                // A request of one. Everything but the surface
                // fold is the plan's: the scalar shape audits per fact.
                match FactWrite.prepare WriteShape.ScalarAssert [ draft ] with
                | Error refused -> return Error refused
                | Ok request ->
                    match! writeDrafts "assert" scopeId request with
                    | Error e -> return Error e
                    | Ok { Plan = plan } ->
                        // Audit (GP 6): the plan's rows — a FactAsserted
                        // event, and the supersession edge when there is one.
                        do! FactAudit.write events scopeId plan.Audit

                        match plan.Facts, plan.Unchanged with
                        | [ fact ], [] ->
                            // Fold the new head into the derived
                            // read model, in the same logical operation. The
                            // fact is already durable; this cannot fail the
                            // assert (see `maintainSurface`).
                            do! maintainSurface scopeId fact
                            return Ok fact
                        | [], [ factId ] ->
                            // Idempotent (law L2): an identical tuple already
                            // stored is a no-op — return it unchanged, no new
                            // write, no audit (nothing changed state).
                            match! load scopeId factId with
                            | Some fact ->
                                // A stored fact under the draft's id that
                                // matches it only by rendering is another
                                // fact, never this one replayed.
                                match FactWrite.collisions [ fact ] request with
                                | [] -> return Ok fact
                                | pairs -> return Error(FactStoreError.Refused(FactWrite.describeCollisions pairs))
                            | None ->
                                // The census named this id and the blob will
                                // not read back. Reporting the corrupt store
                                // beats silently overwriting it with a fact
                                // this call happens to be able to reconstruct.
                                return
                                    Error(
                                        FactStoreError.StorageFault(
                                            "read",
                                            sprintf "%s is in the census but unreadable" factId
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
                    // The pre-flight decides over the WHOLE batch before the
                    // first read: the batch is the atom the producer retries,
                    // so a batch that cannot be asserted must decide that
                    // before it has written anything.
                    match FactWrite.prepare WriteShape.BatchAssert drafts with
                    | Error refused -> return Error refused
                    | Ok request when List.isEmpty request.Drafts -> return Ok BatchAssertReceipt.empty
                    | Ok request ->
                        match! writeDrafts "batch assert" scopeId request with
                        | Error e -> return Error e
                        | Ok {
                                 Plan = plan
                                 ScopeInHand = scopeInHand
                             } ->
                            // ONE summarised audit row per batch, carrying
                            // the receipt (the plan's), even for an
                            // all-idempotent batch.
                            do! FactAudit.write events scopeId plan.Audit

                            // One fold per touched metric, through the same
                            // seam the scalar path uses; an absent snapshot
                            // is built here as well when the write core read
                            // the whole scope.
                            do! maintainSurfaceBatch scopeId scopeInHand plan.Facts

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
                    let! _, listing = answerQuery scope.ScopeId query false
                    return listing
                })

        member _.QueryWithCompetition
            (scope: ResolvedScope, query: FactQuery)
            : Async<Result<FactWithCompetition list, FactStoreError>> =
            FactStoreResult.ofRead
                "query"
                (async {
                    let! heads, listing = answerQuery scope.ScopeId query true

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

                        // The lineage's own facts through the index when it
                        // is complete; the enumeration (repairing an
                        // incomplete index) otherwise. Either way the
                        // lineage key itself makes the final cut, over facts
                        // in census order.
                        let! facts =
                            if not indexOptions.Enabled then
                                loadAll scopeId
                            else
                                readListed scopeId (fun _ _ -> ()) (fun leaves census ->
                                    lineageLeaves leaves f.Subject f.Metric f.Period f.Method
                                    |> admittedNames census)

                        let chain =
                            facts |> List.filter (fun g -> Fact.lineageKey g = key) |> List.sortBy _.AsOf

                        match FactIntegrity.chain chain with
                        | Ok linked -> return linked
                        | Error broken -> return raise (FactStoreFault broken)
                })

/// Construction for `BlobFactStore`.
module BlobFactStore =

    /// Create a `BlobFactStore` over the given blob backend, emitting
    /// audit events into `events` (the `IEventStore` under the reserved
    /// `_facts` source module). Transaction time is `DateTime.UtcNow`.
    /// Registry-less: method-less queries surface every competing head
    /// (use `createWithRegistry` for canonical-method selection).
    let create (storage: IBlobStorage) (events: IEventStore) : IFactStore =
        BlobFactStore(storage, events, None, (fun () -> DateTime.UtcNow)) :> IFactStore

    /// `create` with an explicit clock (test seam / deterministic
    /// transaction time for `AsOf` reconstruction).
    let createWithClock (storage: IBlobStorage) (events: IEventStore) (clock: unit -> DateTime) : IFactStore =
        BlobFactStore(storage, events, None, clock) :> IFactStore

    /// `create` with the metric registry: a metric whose
    /// registration declares a `CanonicalMethod` resolves method-less
    /// queries to the canonical lineage's head among the competitors.
    /// `registry = None` — and any metric with no declaration — preserves
    /// the registry-less behaviour byte-for-byte (GP 11).
    let createWithRegistry
        (storage: IBlobStorage)
        (events: IEventStore)
        (registry: Grounding.IMetricRegistry option)
        : IFactStore =
        BlobFactStore(storage, events, registry, (fun () -> DateTime.UtcNow)) :> IFactStore

    /// `createWithRegistry` with an explicit clock (test seam /
    /// deterministic transaction time for `AsOf` reconstruction).
    let createWithRegistryAndClock
        (storage: IBlobStorage)
        (events: IEventStore)
        (registry: Grounding.IMetricRegistry option)
        (clock: unit -> DateTime)
        : IFactStore =
        BlobFactStore(storage, events, registry, clock) :> IFactStore

    /// `createWithRegistryAndClock` with an explicit metric-
    /// surface policy. The population read's answers do not depend on it —
    /// the surface and the enumeration are held byte-equal by the shared
    /// decidable pipeline — so this chooses *how* the read executes, not
    /// what it returns: `FactSurfaceOptions.disabled` for the unsurfaced
    /// enumeration exactly, `always` to index at every size,
    /// `defaults` (already in force via the other factories) to index
    /// above the size at which enumeration stops being interactive.
    let createWithSurface
        (storage: IBlobStorage)
        (events: IEventStore)
        (registry: Grounding.IMetricRegistry option)
        (clock: unit -> DateTime)
        (surface: FactSurfaceOptions)
        : IFactStore =
        BlobFactStore(storage, events, registry, clock, surface) :> IFactStore

    /// `createWithSurface` with an explicit point-read index
    /// policy as well. Like the surface policy, it chooses how reads
    /// execute and never what they return: `FactIndexOptions.disabled` for
    /// the unindexed enumeration exactly, `always` to index at every size,
    /// `defaults` (already in force via the other factories) to index from
    /// the size at which a whole-scope read stops being cheap.
    let createWithIndex
        (storage: IBlobStorage)
        (events: IEventStore)
        (registry: Grounding.IMetricRegistry option)
        (clock: unit -> DateTime)
        (surface: FactSurfaceOptions)
        (index: FactIndexOptions)
        : IFactStore =
        BlobFactStore(storage, events, registry, clock, surface, index) :> IFactStore