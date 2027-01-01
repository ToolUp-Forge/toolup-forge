// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

/// Forge's fact store and identity certified against the Fact wire
/// specification's conformance corpus (`wire-fixtures/` of the public
/// `fuaran-fact-specification` repository).
///
/// The kernel package certifies its own codec and laws against the same
/// corpus. What this leg certifies is forge's side of it: that the ids and
/// lineage digests forge derives (through `FactLineage` as well as through a
/// fact) are the specification's, that a fact the store persists reads back
/// through the store's own read path as the same fact, and that the store's
/// reader (`FactStoreCodec.read`, which also admits the legacy saved shape)
/// refuses every document the specification refuses, for the same class.
///
/// **The corpus is a build input**, found as `Corpus` says. An absent
/// corpus is one loud failure, never a skip: a conformance run without its
/// corpus certifies nothing.
///
/// `keptListingTests` needs no corpus. It holds the blob store's point query,
/// answered from a listing an earlier query made, to the answer a listing of
/// its own gives.
module ToolUp.Platform.Tests.FactSpecConformance

open System
open System.IO
open System.Reflection
open System.Security.Cryptography
open System.Text
open System.Text.Json
open Expecto
open Fuaran.Facts
open ToolUp.Facts
open ToolUp.Platform
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.Infra
open ToolUp.Platform.Tests
open ToolUp.Platform.Tests.Contracts
open ToolUp.Platform.Tests.Support

/// The corpus revision this leg was verified against, and the SHA-256 of
/// that revision's manifest. A corpus that moved fails the pin case by name;
/// moving the pin is a deliberate re-certification.
[<RequireQualifiedAccess>]
module Pin =
    let commit = "51993f524c87b30914ee38c7906af392d6d0be70"

    let manifestDigest =
        "9aee9478a5c4558fbf22d0f86be035be7e74ed32e9d0495a24299eb3075f8a22"

    let specification = "fact-wire"
    let wireVersion = 1

/// Where the corpus is, resolved in the order the federation-seam
/// specification home is (`FederationWireCorpus`): the directory
/// `TOOLUP_FACT_SPEC_DIR` names, checked, and no fallback when it is set but
/// wrong; else a clone named `fuaran-fact-specification` in this repository
/// (what CI checks out; the path is gitignored), here or in the main working
/// tree; else a bounded search from the main working tree's ancestors for a
/// directory of that name. The directory name is the interface.
[<RequireQualifiedAccess>]
module private Corpus =

    [<Literal>]
    let SpecDirName = "fuaran-fact-specification"

    [<Literal>]
    let SpecDirVariable = "TOOLUP_FACT_SPEC_DIR"

    /// bin/<Config>/net10.0/ToolUp.Platform.Tests.dll -> up 5.
    let private repoRoot () =
        let assemblyDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location)
        Path.GetFullPath(Path.Combine(assemblyDir, "..", "..", "..", "..", ".."))

    /// A specification home: its `wire-fixtures/manifest.json` declares the
    /// Fact wire specification. Keyed on the content, so a directory of the
    /// right name and the wrong contents is not taken for it.
    let private isSpecHome (dir: string) =
        let manifest = Path.Combine(dir, "wire-fixtures", "manifest.json")

        File.Exists manifest
        && (try
                use doc = JsonDocument.Parse(File.ReadAllBytes manifest)

                match doc.RootElement.TryGetProperty "specification" with
                | true, v -> v.ValueKind = JsonValueKind.String && v.GetString() = Pin.specification
                | _ -> false
            with _ ->
                false)

    let private anchoring = lazy (CorpusAnchor.resolve (repoRoot ()))

    /// Each ancestor of the anchor, then up to three levels beneath each,
    /// never entering another working tree of this repository.
    let private search (anchoring: CorpusAnchor.Anchoring) =
        let skip (name: string) =
            name.StartsWith '.'
            || name = "node_modules"
            || name = "bin"
            || name = "obj"
            || name = "packages"

        let rec descend (dir: string) (depth: int) =
            if depth > 3 || CorpusAnchor.excluded anchoring dir then
                None
            else
                let candidate = Path.Combine(dir, SpecDirName)

                if
                    Directory.Exists candidate
                    && isSpecHome candidate
                    && not (CorpusAnchor.excluded anchoring candidate)
                then
                    Some candidate
                else
                    try
                        Directory.EnumerateDirectories dir
                        |> Seq.filter (fun d -> not (skip (Path.GetFileName d)))
                        |> Seq.tryPick (fun d -> descend d (depth + 1))
                    with _ ->
                        None

        let rec ascend (dir: string) (levels: int) =
            if levels > 4 || String.IsNullOrEmpty dir then
                None
            else
                match descend dir 1 with
                | Some found -> Some found
                | None ->
                    match Path.GetDirectoryName dir with
                    | null -> None
                    | parent -> ascend parent (levels + 1)

        ascend anchoring.Anchor 0

    let private resolved =
        lazy
            (match Environment.GetEnvironmentVariable SpecDirVariable with
             | null
             | "" ->
                 [ repoRoot (); anchoring.Value.Anchor ]
                 |> List.distinct
                 |> List.tryPick (fun root ->
                     let inRepo = Path.Combine(root, SpecDirName)

                     if Directory.Exists inRepo && isSpecHome inRepo then
                         Some inRepo
                     else
                         None)
                 |> Option.orElseWith (fun () -> search anchoring.Value)
             // Set and right, or set and wrong: a wrong pointer is the answer,
             // never a reason to certify against some other corpus.
             | explicitDir -> if isSpecHome explicitDir then Some explicitDir else None)

    let private missing =
        $"ENVIRONMENTAL FAILURE — the Fact wire specification home was not found, so there is no
       corpus to certify against; this is the checkout's arrangement, not a defect in the code under test.
       This repository certifies against that specification; it does not own it: the normative text and
       the conformance corpus live in their own public repository (revision {Pin.commit} is the one pinned).
       Fix it in one of three ways:
         1. clone it into this repository (what CI does; the path is gitignored):
              git clone https://github.com/Fuaran-Data/{SpecDirName}.git {SpecDirName}
         2. set {SpecDirVariable} to an existing checkout of it — if it is already set, it does
            not point at one (a spec home contains wire-fixtures/manifest.json declaring '{Pin.specification}'), or
         3. place a checkout named '{SpecDirName}' at or near this repository's parent — for a
            linked git worktree that means near the MAIN working tree, which is where the search
            runs from; a checkout under a different worktree of this repository is never accepted.
       A conformance run without its corpus certifies nothing, so the leg fails rather than skips."

    let dir =
        lazy
            (match resolved.Value with
             | Some home -> Path.Combine(home, "wire-fixtures")
             | None ->
                 let worktreeNote =
                     match CorpusAnchor.mainWorkingTree (repoRoot ()) with
                     | Some main -> $" (This checkout is a linked git worktree; its main working tree is '{main}'.)"
                     | None -> ""

                 failwith (missing + worktreeNote))

    let bytes (relative: string) =
        File.ReadAllBytes(Path.Combine(dir.Value, relative.Replace('/', Path.DirectorySeparatorChar)))

/// One vector of the corpus manifest.
type private Vector = {
    Id: string
    Family: string
    Kind: string
    File: string
    Digest: string option
    RejectClass: string option
    SameAs: string option
    LineageKey: string option
}

let private optString (e: JsonElement) (name: string) =
    match e.TryGetProperty name with
    | true, v when v.ValueKind = JsonValueKind.String -> Some(v.GetString())
    | _ -> None

let private manifest =
    lazy
        (use doc = JsonDocument.Parse(Corpus.bytes "manifest.json")
         let root = doc.RootElement

         let vectors =
             root.GetProperty("vectors").EnumerateArray()
             |> Seq.map (fun v -> {
                 Id = v.GetProperty("id").GetString()
                 Family = v.GetProperty("family").GetString()
                 Kind = v.GetProperty("kind").GetString()
                 File = v.GetProperty("file").GetString()
                 Digest = optString v "digest"
                 RejectClass = optString v "rejectClass"
                 SameAs = optString v "sameAs"
                 LineageKey = optString v "lineageKey"
             })
             |> List.ofSeq

         root.GetProperty("specification").GetString(), root.GetProperty("wireVersion").GetInt32(), vectors)

let private vectors family kind =
    let _, _, all = manifest.Value
    all |> List.filter (fun v -> v.Family = family && v.Kind = kind)

let private text (v: Vector) =
    Encoding.UTF8.GetString(Corpus.bytes v.File)

let private readFact (v: Vector) : Fact =
    match FactWire.readFactText (text v) with
    | Ok f -> f
    | Error refusal -> failtestf "%s does not read: %s" v.Id (Refusal.describe refusal)

let private written (f: Fact) : string =
    match FactWire.writeFact f with
    | Ok t -> t
    | Error refusal -> failtestf "%s does not write: %s" f.FactId (Refusal.describe refusal)

/// A non-empty family, so a corpus that lost a family is red, not vacuous.
let private some (family: string) (kind: string) =
    match vectors family kind with
    | [] -> failtestf "the corpus holds no %s/%s vectors" family kind
    | vs -> vs

let tests =
    testList "Fact wire specification — forge's fact store and identity" [
        test "the corpus is the pinned Fact wire specification" {
            let specification, wireVersion, _ = manifest.Value
            Expect.equal specification Pin.specification "the manifest names the specification"
            Expect.equal wireVersion Pin.wireVersion "the wire version forge reads and writes"

            let digest =
                SHA256.HashData(Corpus.bytes "manifest.json")
                |> Convert.ToHexString
                |> _.ToLowerInvariant()

            Expect.equal
                digest
                Pin.manifestDigest
                (sprintf
                    "the corpus manifest moved from the revision this leg was certified against (%s); re-certify and move the pin"
                    Pin.commit)
        }

        test "every identity vector's id is the one forge derives" {
            for v in some "identity" "hash" do
                let f = readFact v
                Expect.equal (Some(Fact.computeFor f)) v.Digest v.Id
                Expect.equal (Some f.FactId) v.Digest (v.Id + ": the document carries its own id")
        }

        test "every lineage vector's key and digest are the ones forge derives from the parts" {
            for v in some "lineage" "hash" do
                let f = readFact v
                Expect.equal (Some(FactLineage.keyOf f.Subject f.Metric f.Period f.Method)) v.LineageKey v.Id
                Expect.equal (Some(FactLineage.digestOf f.Subject f.Metric f.Period f.Method)) v.Digest v.Id
                Expect.equal (Some(Fact.lineageDigest f)) v.Digest v.Id
        }

        testAsync "a fact the store persists reads back through the store as the same fact" {
            let storage = InMemoryBlobStorage.InMemoryBlobStorage() :> IBlobStorage

            let store =
                ToolUp.Facts.BlobFactStore(
                    storage,
                    InMemoryEventStore.InMemoryEventStore(),
                    (fun () -> DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc))
                )

            let facts =
                some "identity" "hash" @ some "lineage" "hash"
                |> List.map readFact
                |> List.distinctBy _.FactId

            for f in facts do
                let! uploaded =
                    storage.Upload("spec", sprintf "_facts/%s.json" f.FactId, Encoding.UTF8.GetBytes(written f))

                Expect.isOk uploaded f.FactId

            let! export = store.ExportScope "spec"
            Expect.isEmpty export.Unreadable "every persisted fact reads back"

            let byId = export.Facts |> List.map (fun f -> f.FactId, f) |> Map.ofList

            for f in facts do
                match byId |> Map.tryFind f.FactId with
                | Some back -> Expect.equal (written back) (written f) f.FactId
                | None -> failtestf "%s did not read back" f.FactId
        }

        test "the store's reader refuses every record the specification refuses, for the same class" {
            for v in some "record" "reject" do
                match FactStoreCodec.read (text v) with
                | Ok f -> failtestf "%s was admitted as fact %s" v.Id f.FactId
                | Error refusal -> Expect.equal (Some(RefusalClass.code refusal.Class)) v.RejectClass v.Id
        }

        test "the store's reader admits what the specification admits, as the fact it names" {
            let _, _, all = manifest.Value

            for v in some "record" "accept" do
                let target = all |> List.find (fun t -> Some t.Id = v.SameAs)

                match FactStoreCodec.read (text v) with
                | Ok f -> Expect.equal (Some f.FactId) target.Digest v.Id
                | Error refusal -> failtestf "%s was refused: %s" v.Id (Refusal.describe refusal)
        }
    ]

/// A monotonic clock that moves only when it is told to.
type private ManualTime() =
    inherit TimeProvider()
    let mutable now = 0L
    member _.Advance(by: TimeSpan) = now <- now + by.Ticks
    override _.GetTimestamp() = now
    override _.TimestampFrequency = TimeSpan.TicksPerSecond

/// Storage that counts the listings of the census and of the index, and can
/// run one action between the two listings of a read.
type private ListingStorage(inner: IBlobStorage) =
    let mutable census = 0
    let mutable index = 0
    let mutable beforeIndex: Async<unit> option = None

    member _.Listings = census, index

    member _.Reset() =
        census <- 0
        index <- 0

    member _.BeforeNextIndexListing(action: Async<unit>) = beforeIndex <- Some action

    interface IBlobStorage with
        member _.CanComposeFrom = false
        member _.ComposeFrom(_, _, _) = composeNotSupported "test double"

        member _.Upload(container, blobName, content) =
            inner.Upload(container, blobName, content)

        member _.Download(container, blobName) = inner.Download(container, blobName)
        member _.Delete(container, blobName) = inner.Delete(container, blobName)

        member _.List(container, prefix) = async {
            if prefix = "_facts/" then
                census <- census + 1

            if prefix = FactIndex.Prefix then
                index <- index + 1

                match beforeIndex with
                | Some action ->
                    beforeIndex <- None
                    do! action
                | None -> ()

            return! inner.List(container, prefix)
        }

        member _.Exists(container, blobName) = inner.Exists(container, blobName)
        member _.GetMetadata(container, blobName) = inner.GetMetadata(container, blobName)

        member _.DownloadRange(container, blobName, offset, length) =
            inner.DownloadRange(container, blobName, offset, length)

        member _.Erase(container, prefix, policy, dryRun) =
            inner.Erase(container, prefix, policy, dryRun)

/// One scope over one storage, and the stores that read and write it.
type private KeptListing(policy: FactIndexOptions) =
    let storage = ListingStorage(InMemoryBlobStorage.InMemoryBlobStorage())
    let time = ManualTime()
    let scope = TestScope.resolved "kept"
    let start = DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc)
    let mutable written = 0

    // Each fact is asserted one second after the one before it, by whichever
    // store asserts it, and every read is taken at an instant after them all.
    let writeClock () =
        written <- written + 1
        start.AddSeconds(float written)

    let storeAt (clock: unit -> DateTime) =
        BlobFactStore(
            storage,
            InMemoryEventStore.InMemoryEventStore(),
            None,
            clock,
            FactSurfaceOptions.disabled,
            policy,
            None,
            time
        )

    let subject = storeAt writeClock

    /// The store under test.
    member _.Store = subject

    /// A store with nothing kept: what one more process would be.
    member _.Another() = storeAt writeClock

    member _.Storage = storage
    member _.Blobs = storage :> IBlobStorage
    member _.Time = time

    static member Draft (sku: int) (metric: string) (value: decimal) : FactDraft = {
        Subject = {
            Hierarchy = "geography"
            Path = [ "eu"; $"sku-{sku}" ]
        }
        Metric = MetricRef metric
        Value = KernelFixtures.scalar value
        Period =
            KernelFixtures.period
                (DateTime(2026, 4, 1, 0, 0, 0, DateTimeKind.Utc))
                (DateTime(2026, 7, 1, 0, 0, 0, DateTimeKind.Utc))
                None
        Method = Computed("rollup", "1", "p0")
        Evidence = {
            ResultRef = None
            InputHashes = [ $"{sku}-{metric}-{value}" ]
            TriggerRef = None
        }
        Confidence = None
        Disclosure = Disclosure.Surfaceable
    }

    member _.Write (store: IFactStore) (draft: FactDraft) : Async<Fact> =
        store.Assert(scope, draft) |> TestScope.ok

    member _.Erase(fact: Fact) : Async<unit> = async {
        let! erased = (storage :> IBlobStorage).Delete("kept", $"_facts/{fact.FactId}.json")
        Expect.isOk erased "the fact blob is erased"
    }

    member _.Query (store: IFactStore) (query: FactQuery) : Async<Fact list> =
        store.Query(scope, query) |> TestScope.ok

    /// The current heads of one subject and metric.
    member this.Heads (store: IFactStore) (sku: int) (metric: string) : Async<Fact list> =
        this.Query store (FactQuery.forSubjectMetric (KeptListing.Draft sku metric 0m).Subject (MetricRef metric))

    /// Six subjects of two metrics, written by another store.
    member this.Seed() : Async<Fact list> = async {
        let store = this.Another()

        let! facts =
            [
                for sku in 1..6 do
                    for metric in [ "revenue"; "margin" ] ->
                        this.Write store (KeptListing.Draft sku metric (decimal sku))
            ]
            |> Async.Sequential

        return List.ofArray facts
    }

let private justUnderBound = FactIndexListings.Bound - TimeSpan.FromMilliseconds 1.0

let keptListingTests =
    testList "Blob fact store — a kept listing answers as a listing does" [

        testAsync "a run of point queries over a complete index lists the census and the index once" {
            let kept = KeptListing FactIndexOptions.always
            let! seeded = kept.Seed()
            kept.Storage.Reset()

            for round in 1..5 do
                for fact in seeded do
                    let! heads = kept.Query kept.Store (FactQuery.forSubjectMetric fact.Subject fact.Metric)
                    Expect.equal heads [ fact ] $"round {round} finds the one fact"

            Expect.equal kept.Storage.Listings (1, 1) "sixty queries, one listing of each"

            kept.Time.Advance FactIndexListings.Bound
            let! _ = kept.Heads kept.Store 1 "revenue"
            let! _ = kept.Heads kept.Store 2 "revenue"
            Expect.equal kept.Storage.Listings (2, 2) "the bound costs one more of each, whatever follows"
        }

        testAsync "a disabled index, and a scope below the threshold, keep nothing" {
            let disabled = KeptListing FactIndexOptions.disabled
            let! _ = disabled.Seed()
            disabled.Storage.Reset()

            for _ in 1..3 do
                let! heads = disabled.Heads disabled.Store 1 "revenue"
                Expect.hasLength heads 1 "the enumeration answers"

            Expect.equal disabled.Storage.Listings (3, 0) "one census a query, as before, and no index listing"
            Expect.isNone disabled.Store.Listings "a disabled policy holds nothing to keep a listing in"

            let below = KeptListing FactIndexOptions.defaults
            let! _ = below.Seed()
            below.Storage.Reset()

            for _ in 1..3 do
                let! heads = below.Heads below.Store 1 "revenue"
                Expect.hasLength heads 1 "the enumeration answers"

            Expect.equal below.Storage.Listings (3, 0) "one census a query, and no index listing"
            Expect.equal (below.Store.Listings |> Option.map _.Count) (Some 0) "and nothing is kept"
        }

        testAsync "a kept listing and a listing per query give the same facts in the same order" {
            let kept = KeptListing FactIndexOptions.always
            let! seeded = kept.Seed()
            let mutable comparisons = 0
            let mutable answered = 0

            // A store made for one query has nothing kept, so it lists.
            let compare (after: string) = async {
                for sku in 1..6 do
                    for metric in [ "revenue"; "margin" ] do
                        let draft = KeptListing.Draft sku metric 0m
                        let heads = FactQuery.forSubjectMetric draft.Subject draft.Metric

                        for query in
                            [
                                heads
                                { heads with IncludeSuperseded = true }
                                {
                                    heads with
                                        PeriodOverlaps = Some draft.Period
                                }
                            ] do
                            let! viaKept = kept.Query kept.Store query
                            let! viaListing = kept.Query (kept.Another()) query
                            comparisons <- comparisons + 1

                            if not (List.isEmpty viaListing) then
                                answered <- answered + 1

                            Expect.equal viaKept viaListing $"after {after}: {metric} of subject {sku}"
            }

            do! compare "the seed"

            let! successor = kept.Write kept.Store (KeptListing.Draft 1 "revenue" 101m)
            Expect.equal successor.Supersedes (Some seeded.Head.FactId) "the write supersedes the seeded head"
            do! compare "a write through the store"

            // The predecessor is current again once its successor is gone.
            do! kept.Erase successor
            do! compare "an erasure of a head"
            let! restored = kept.Heads kept.Store 1 "revenue"
            Expect.equal restored [ seeded.Head ] "the erased fact is not served, and the one it superseded is"

            do! kept.Erase seeded[2]
            do! compare "an erasure of a whole lineage"

            let! _ = kept.Write (kept.Another()) (KeptListing.Draft 3 "margin" 103m)
            let! _ = kept.Write (kept.Another()) (KeptListing.Draft 7 "margin" 107m)
            kept.Time.Advance FactIndexListings.Bound
            do! compare "writes through another store, once the bound has passed"

            let! _ = kept.Write kept.Store (KeptListing.Draft 2 "revenue" 102m)
            do! compare "a write over the erased lineage"

            Expect.isGreaterThan (4 * answered) (3 * comparisons) "most comparisons return facts"
        }

        testAsync "a write through another store is seen within the bound" {
            let kept = KeptListing FactIndexOptions.always
            let! seeded = kept.Seed()
            let! before = kept.Heads kept.Store 1 "revenue"
            let! successor = kept.Write (kept.Another()) (KeptListing.Draft 1 "revenue" 101m)

            kept.Time.Advance justUnderBound
            let! inside = kept.Heads kept.Store 1 "revenue"
            Expect.equal before [ seeded.Head ] "the head before the write"
            Expect.equal inside before "inside the bound the kept listing still answers"

            kept.Time.Advance(FactIndexListings.Bound - justUnderBound)
            let! after = kept.Heads kept.Store 1 "revenue"
            Expect.equal after [ successor ] "at the bound the write is seen"
        }

        testAsync "a use of a kept listing does not extend it" {
            let kept = KeptListing FactIndexOptions.always
            let! _ = kept.Seed()
            let! _ = kept.Heads kept.Store 1 "revenue"
            let! successor = kept.Write (kept.Another()) (KeptListing.Draft 1 "revenue" 101m)

            for _ in 1..4 do
                kept.Time.Advance(FactIndexListings.Bound / 4.0)
                let! _ = kept.Heads kept.Store 2 "revenue"
                ()

            let! after = kept.Heads kept.Store 1 "revenue"
            Expect.equal after [ successor ] "queries all through the bound do not hold the write back"
        }

        testAsync "a listing a write overlapped is not kept" {
            let kept = KeptListing FactIndexOptions.always
            let! seeded = kept.Seed()
            let mutable successor = None

            // The census is listed, then the write lands whole, then the index is
            // listed: every fact of that census has its leaf, so the index reads
            // as complete without the new fact.
            kept.Storage.BeforeNextIndexListing(
                async {
                    let! fact = kept.Write kept.Store (KeptListing.Draft 1 "revenue" 101m)
                    successor <- Some fact
                }
            )

            let! during = kept.Heads kept.Store 1 "revenue"
            Expect.equal during [ seeded.Head ] "the query that began first answers from the census it listed"
            let! after = kept.Heads kept.Store 1 "revenue"
            Expect.equal (Some after) (successor |> Option.map List.singleton) "the next query sees the write"
        }

        testAsync "a write that finds its fact already stored shows it to the next query" {
            let kept = KeptListing FactIndexOptions.always
            let! _ = kept.Seed()
            let! _ = kept.Heads kept.Store 1 "revenue"
            let draft = KeptListing.Draft 1 "revenue" 101m
            let! theirs = kept.Write (kept.Another()) draft
            let! ours = kept.Write kept.Store draft
            Expect.equal ours theirs "the draft is the fact the other store wrote"
            let! after = kept.Heads kept.Store 1 "revenue"
            Expect.equal after [ theirs ] "a caller told its fact is stored can read it"
        }

        testAsync "a fact another store re-keyed is found at once, not missing for the bound" {
            let kept = KeptListing FactIndexOptions.always
            let! seeded = kept.Seed()
            let! _ = kept.Heads kept.Store 1 "revenue"

            // The order the id migration works in: the new blob and its leaf,
            // then the old blob's delete.
            let! replacement = kept.Write (kept.Another()) (KeptListing.Draft 1 "revenue" 101m)
            do! kept.Erase seeded.Head

            let! after = kept.Heads kept.Store 1 "revenue"
            Expect.equal after [ replacement ] "a missing blob sends the query to a new listing"
        }

        testAsync "rebuilding the index forgets the kept listing" {
            let kept = KeptListing FactIndexOptions.always
            let! _ = kept.Seed()
            let! _ = kept.Heads kept.Store 1 "revenue"
            Expect.equal (kept.Store.Listings |> Option.map _.Count) (Some 1) "the query kept its listing"
            let! _ = kept.Store.RebuildIndex "kept"
            Expect.equal (kept.Store.Listings |> Option.map _.Count) (Some 0) "the rebuild forgot it"
        }

        test "the kept listings are bounded by the facts they name, oldest out first" {
            let time = ManualTime()
            let listings = FactIndexListings(TimeSpan.FromSeconds 5.0, 10, time)

            let keep (scopeId: string) (facts: int) =
                let census = Collections.Generic.Dictionary<string, int * string>()

                for i in 1..facts do
                    census[string i] <- (i, string i)

                listings.Keep(listings.Begin scopeId, [], census)
                time.Advance(TimeSpan.FromSeconds 1.0)

            let held () =
                [ "a"; "b"; "c" ]
                |> List.filter (fun scopeId -> (listings.TryGet scopeId).IsSome)

            keep "a" 4
            keep "b" 4
            Expect.equal (held ()) [ "a"; "b" ] "two scopes of four facts are within ten"
            keep "c" 4
            Expect.equal (held ()) [ "b"; "c" ] "a third puts the oldest out"
            keep "a" 11
            Expect.equal (held ()) [ "b"; "c" ] "a scope larger than the cap is not kept, and puts nothing out"

            time.Advance(TimeSpan.FromSeconds 5.0)
            keep "a" 1
            Expect.equal listings.Count 1 "a listing kept sweeps out those past the bound"
        }
    ]