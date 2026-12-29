// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.InProcess.DisclosureTaintTests

open System
open Expecto
open ToolUp.Platform
open ToolUp.Platform.VectorKnowledgeTypes
open Fuaran.Facts
open ToolUp.Facts
open ToolUp.Platform.Tests.KernelFixtures
open ToolUp.Platform.Tests.Contracts
open ToolUp.Platform.Tests.Contracts.InMemoryBlobStorage
open ToolUp.Platform.Infra
open ToolUp.Platform.Infra.Metrics
open ToolUp.Platform.Scope
open ToolUp.Platform.Compose

// ─── Taint-propagating disclosure + declassification ─────
//
// A `Restricted` policy gains an opt-in `TaintPropagating` mode: anything
// derived from a restricted input inherits the restriction unless the
// derivation path crosses a declared declassification routine. Two layers
// are exercised: the pure `DisclosureTaint.analyze` walk over hand-built
// derivation graphs (inherited deny / declassified allow + crossing /
// mixed paths / Plain-mode-does-not-propagate / clean graph), and the real
// `FactDisclosureGate` over the real fact store (egress deny, declassified
// disclose + audit, the policy vocabulary the 525 resolver gained, and the
// plan-D17 byte-identical guarantee for a taint-less deployment).

// ── Fact + config builders ────────────────────────────────────────

let private q2: TemporalExtent =
    period
        (DateTime(2026, 4, 1, 0, 0, 0, DateTimeKind.Utc))
        (DateTime(2026, 7, 1, 0, 0, 0, DateTimeKind.Utc))
        (Some "Q2-2026")

/// A minimal fact with the fields the taint walk reads. `id` is used
/// verbatim (the pure walk keys on it, not the content address).
let private mkFact
    (id: string)
    (metric: string)
    (method: MethodRef)
    (value: FactValue)
    (disclosure: Disclosure)
    (inputHashes: string list)
    : Fact =
    {
        FactId = id
        Subject = {
            Hierarchy = "geography"
            Path = [ "uk" ]
        }
        Metric = MetricRef metric
        Value = value
        Period = q2
        AsOf = instant (DateTime(2026, 7, 2, 0, 0, 0, DateTimeKind.Utc))
        Method = method
        Evidence = {
            ResultRef = None
            InputHashes = inputHashes
            TriggerRef = None
        }
        Confidence = None
        Supersedes = None
        Disclosure = disclosure
    }

/// A taint config: `licensed` is a `TaintPropagating` policy permitting
/// only `FactRetrieval` directly; `aggregate-over-k` is a declassifier.
let private taintCfg =
    DisclosureTaintConfig.ofLists [
        {
            PolicyRef = "licensed"
            Mode = TaintPropagating
            PermitSurfaces = [ FactRetrieval ]
            ContributorScope = None
        }
        {
            PolicyRef = "plain-hold"
            Mode = Plain
            PermitSurfaces = [ FactRetrieval ]
            ContributorScope = None
        }
    ] [
        {
            OperationId = "aggregate-over-k"
            Rationale = "aggregation over ≥5 members loses individual attribution"
            AcceptingScopes = []
            Versions = []
        }
    ]

// ── A routine narrowed to versions of its operation ──────────────
//
// A declared forecast is `Computed("<op>", "<name>@<version>", …)`, so a
// routine for the operation would otherwise clear every method it has, now
// and later. A routine that names versions clears only at those; one that
// names none clears at every version, as before.

/// `taintCfg` with its routine narrowed to `versions` of `aggregate-over-k`.
let private taintCfgAt (versions: string list) =
    DisclosureTaintConfig.ofLists (taintCfg.Policies |> Map.toList |> List.map snd) [
        {
            OperationId = "aggregate-over-k"
            Rationale = "aggregation over ≥5 members loses individual attribution"
            AcceptingScopes = []
            Versions = versions
        }
    ]

/// R (restricted `licensed`) with a declassifier of each of two versions
/// of one operation derived from it.
let private twoVersions =
    let r =
        mkFact "R" "raw" (Computed("load", "1", "p")) (Series(HostKey "dov-raw", None)) (Restricted "licensed") []

    let at (id: string) (version: string) =
        mkFact id "index" (Computed("aggregate-over-k", version, "p")) (scalar 7m) Surfaceable [ "dov-raw" ]

    DisclosureTaint.buildGraph [ r; at "A1" "trend@1"; at "A2" "trend@2" ]

// ── The pure walk (562.A/B/C over hand-built graphs) ──────────────

let pureWalkTests =
    testList "Phase 562 taint walk (pure)" [

        test "inherited deny: a fact derived from a TaintPropagating input inherits the restriction" {
            // R (Restricted licensed, produces dov-raw) → D (passthrough).
            let r =
                mkFact "R" "raw" (Computed("load", "1", "p")) (Series(HostKey "dov-raw", None)) (Restricted "licensed") []

            let d =
                mkFact "D" "derived" (Computed("passthrough", "1", "p")) (scalar 42m) Surfaceable [ "dov-raw" ]

            let graph = DisclosureTaint.buildGraph [ r; d ]
            let outcome = DisclosureTaint.analyze taintCfg graph "D"

            Expect.equal outcome.InheritedPolicyRef (Some "licensed") "the derived fact inherits the source policy"
            Expect.isEmpty outcome.Crossings "no declassifier on the path"
        }

        test "declassified allow: a declassification routine on the path clears the taint and records a crossing" {
            let r =
                mkFact "R" "raw" (Computed("load", "1", "p")) (Series(HostKey "dov-raw", None)) (Restricted "licensed") []

            // A is the declassifier, derived directly from the tainted R.
            let a =
                mkFact "A" "index" (Computed("aggregate-over-k", "1", "p")) (scalar 7m) Surfaceable [ "dov-raw" ]

            let graph = DisclosureTaint.buildGraph [ r; a ]
            let outcome = DisclosureTaint.analyze taintCfg graph "A"

            Expect.equal outcome.InheritedPolicyRef None "the declassifier clears inherited taint"
            Expect.equal outcome.Crossings.Length 1 "exactly one crossing recorded"
            Expect.equal outcome.Crossings.Head.DeclassifierFactId "A" "the crossing names the declassifier fact"
            Expect.equal outcome.Crossings.Head.OperationId "aggregate-over-k" "the crossing names the operation"

            Expect.stringContains
                outcome.Crossings.Head.Rationale
                "aggregation"
                "the crossing carries the catalog rationale"
        }

        test "declassified-then-derived: taint cleared upstream stays cleared downstream" {
            let r =
                mkFact "R" "raw" (Computed("load", "1", "p")) (Series(HostKey "dov-raw", None)) (Restricted "licensed") []

            let a =
                mkFact
                    "A"
                    "index"
                    (Computed("aggregate-over-k", "1", "p"))
                    (Series(HostKey "dov-agg", None))
                    Surfaceable
                    [ "dov-raw" ]

            // F is derived from the *declassified* A — no residual taint.
            let f =
                mkFact "F" "report" (Computed("format", "1", "p")) (scalar 1m) Surfaceable [ "dov-agg" ]

            let graph = DisclosureTaint.buildGraph [ r; a; f ]
            let outcome = DisclosureTaint.analyze taintCfg graph "F"

            Expect.equal outcome.InheritedPolicyRef None "a fact built on a declassified output is clean"
        }

        test "mixed paths: any tainted, undeclassified path ⇒ deny (even alongside a declassified one)" {
            let r =
                mkFact "R" "raw" (Computed("load", "1", "p")) (Series(HostKey "dov-raw", None)) (Restricted "licensed") []

            // P: a plain passthrough (NOT a declassifier) — carries taint.
            let p =
                mkFact
                    "P"
                    "passthrough"
                    (Computed("passthrough", "1", "p"))
                    (Series(HostKey "dov-pass", None))
                    Surfaceable
                    [ "dov-raw" ]

            // A: a declassifier — clears taint on its own branch.
            let a =
                mkFact
                    "A"
                    "index"
                    (Computed("aggregate-over-k", "1", "p"))
                    (Series(HostKey "dov-agg", None))
                    Surfaceable
                    [ "dov-raw" ]

            // F combines both — the undeclassified P branch still taints it.
            let f =
                mkFact "F" "report" (Computed("combine", "1", "p")) (scalar 1m) Surfaceable [ "dov-pass"; "dov-agg" ]

            let graph = DisclosureTaint.buildGraph [ r; p; a; f ]
            let outcome = DisclosureTaint.analyze taintCfg graph "F"

            Expect.equal
                outcome.InheritedPolicyRef
                (Some "licensed")
                "one undeclassified tainted path is enough to deny"
        }

        test "Plain-mode restricted inputs do not propagate taint (562.A default stays permissive)" {
            let r =
                mkFact
                    "R"
                    "raw"
                    (Computed("load", "1", "p"))
                    (Series(HostKey "dov-raw", None))
                    (Restricted "plain-hold")
                    []

            let d =
                mkFact "D" "derived" (Computed("passthrough", "1", "p")) (scalar 42m) Surfaceable [ "dov-raw" ]

            let graph = DisclosureTaint.buildGraph [ r; d ]
            let outcome = DisclosureTaint.analyze taintCfg graph "D"

            Expect.equal outcome.InheritedPolicyRef None "a Plain policy governs only its own fact, never derivations"
        }

        test "an unclassified derivation graph is never tainted (empty config short-circuits)" {
            let r =
                mkFact "R" "raw" (Computed("load", "1", "p")) (Series(HostKey "dov-raw", None)) (Restricted "licensed") []

            let d =
                mkFact "D" "derived" (Computed("passthrough", "1", "p")) (scalar 42m) Surfaceable [ "dov-raw" ]

            let graph = DisclosureTaint.buildGraph [ r; d ]
            let outcome = DisclosureTaint.analyze DisclosureTaintConfig.empty graph "D"

            Expect.equal outcome.InheritedPolicyRef None "no registered policy ⇒ nothing is a taint source"
        }

        test "supersession is NOT a derivation edge — a correction of a restricted fact does not taint via lineage" {
            // D declares no series-linked input from R; the only relation is
            // a supersession, which the walk deliberately ignores.
            let r =
                mkFact "R" "raw" (Computed("load", "1", "p")) (Series(HostKey "dov-raw", None)) (Restricted "licensed") []

            let d =
                mkFact "D" "derived" (Computed("passthrough", "1", "p")) (scalar 42m) Surfaceable []

            let graph = DisclosureTaint.buildGraph [ r; d ]
            let outcome = DisclosureTaint.analyze taintCfg graph "D"

            Expect.equal outcome.InheritedPolicyRef None "no series/input linkage ⇒ no derivation edge ⇒ no taint"
        }
    ]

// ── The policy vocabulary the 525 resolver gained (562.A) ─────────

let resolverVocabularyTests =
    testList "Phase 562 policy resolver vocabulary" [

        test "a registered policy permits its declared surfaces and denies the rest" {
            let resolve = DisclosureTaintConfig.resolver taintCfg

            Expect.equal (resolve "licensed" FactRetrieval) (Some true) "licensed permits retrieval"
            Expect.equal (resolve "licensed" FactExport) (Some false) "licensed denies export"
            Expect.equal (resolve "unregistered" FactRetrieval) None "an unregistered ref stays unknown ⇒ deny"
        }

        test "isTaintPropagating distinguishes the two modes; unknown refs are not propagating" {
            Expect.isTrue (DisclosureTaintConfig.isTaintPropagating taintCfg "licensed") "licensed is taint-propagating"
            Expect.isFalse (DisclosureTaintConfig.isTaintPropagating taintCfg "plain-hold") "plain-hold is Plain"

            Expect.isFalse
                (DisclosureTaintConfig.isTaintPropagating taintCfg "nope")
                "an unknown ref is not propagating"
        }
    ]

// ── The real gate over the real store (562.C/D + audit) ───────────

/// `inner`, its taint index read as `reading` makes it.
type private IndexReadStore(inner: IFactStore, reading: Async<DisclosureTaintIndex> -> Async<DisclosureTaintIndex>) =
    interface IFactStore with
        member _.Assert(scope, draft) = inner.Assert(scope, draft)
        member _.AssertBatch(scope, drafts) = inner.AssertBatch(scope, drafts)
        member _.Get(scope, factId) = inner.Get(scope, factId)
        member _.Query(scope, query) = inner.Query(scope, query)

        member _.QueryWithCompetition(scope, query) =
            inner.QueryWithCompetition(scope, query)

        member _.QuerySupersessionChain(scope, factId) =
            inner.QuerySupersessionChain(scope, factId)

        member _.QueryPopulation(scope, query) = inner.QueryPopulation(scope, query)

    interface IDisclosureTaintIndexSource with
        member _.ReadTaintIndex scope =
            reading ((inner :?> IDisclosureTaintIndexSource).ReadTaintIndex scope)

/// `inner`, offering the taint ancestry too, over its index read as `reading`
/// makes it: the reference the gate's narrower read is judged by.
type private AncestryReadStore(inner: IFactStore, reading: Async<DisclosureTaintIndex> -> Async<DisclosureTaintIndex>) =
    inherit IndexReadStore(inner, reading)

    let gate = obj ()
    let mutable nodesRead = 0
    let mutable ancestryReads = 0

    /// The nodes every ancestry read has answered with.
    member _.NodesRead = lock gate (fun () -> nodesRead)

    member _.AncestryReads = lock gate (fun () -> ancestryReads)

    interface IDisclosureTaintAncestrySource with
        member _.ReadTaintAncestry(scope, factIds, inputs) = async {
            let! index = reading ((inner :?> IDisclosureTaintIndexSource).ReadTaintIndex scope)
            let ancestry = DisclosureTaintIndex.ancestry factIds inputs index

            lock gate (fun () ->
                nodesRead <- nodesRead + ancestry.Nodes.Count
                ancestryReads <- ancestryReads + 1)

            return Some ancestry
        }

/// `inner`, offering the ancestry and answering it for nothing.
type private UnansweredAncestryStore(inner: IFactStore) =
    inherit IndexReadStore(inner, id)

    interface IDisclosureTaintAncestrySource with
        member _.ReadTaintAncestry(_, _, _) = async.Return None

/// The two reads of the index a check can make, as the store that makes it
/// read each way. The packs that decide a verdict or an audit row under a
/// taint-walking policy run over both.
let private bothReads: (string * (IFactStore -> IFactStore)) list = [
    "over the whole index", id
    "over the ancestry", (fun store -> AncestryReadStore(store, id))
]

let private newStore () =
    let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore
    let store = BlobFactStore.create (InMemoryBlobStorage()) events
    store, events

let private assertFact (store: IFactStore) (scope: string) (draft: FactDraft) : Fact =
    match store.Assert(TestScope.resolved scope, draft) |> Async.RunSynchronously with
    | Ok fact -> fact
    | Error e -> failtestf "assert failed: %s" (FactStoreError.describe e)

let private draftOf
    (metric: string)
    (method: MethodRef)
    (value: FactValue)
    (disclosure: Disclosure)
    (inputHashes: string list)
    : FactDraft =
    {
        Subject = {
            Hierarchy = "geography"
            Path = [ "uk" ]
        }
        Metric = MetricRef metric
        Value = value
        Period = q2
        Method = method
        Evidence = {
            ResultRef = None
            InputHashes = inputHashes
            TriggerRef = None
        }
        Confidence = None
        Disclosure = disclosure
    }

/// A published model output, naming `inputs` as its evidence.
let private modelOutput (vintage: string) (inputs: string list) : ModelledFact =
    let fact =
        IModelledFactStoreContract.Fixtures.modelled "s1" "revenue" 0 1m IModelledFactStoreContract.Fixtures.shopModel

    {
        fact with
            Model = {
                fact.Model with
                    DatasetVintageHash = vintage
            }
            Evidence = {
                fact.Evidence with
                    InputHashes = inputs
            }
    }

let private gateTestsOver newStore =
    testList "Phase 562 FactDisclosureGate taint" [

        testCaseAsync "a row of a record no fact store keeps inherits what it says it was derived from"
        <| async {
            let store, events = newStore ()
            let scope = "team-" + Guid.NewGuid().ToString("N")

            let source =
                assertFact
                    store
                    scope
                    (draftOf
                        "raw"
                        (Computed("load", "1", "p"))
                        (Series(HostKey "dov-raw", None))
                        (Restricted "licensed")
                        [])

            let row (derivation: FigureDerivation) : HeldFactRow = {
                FactId = String('e', 64)
                Metric = "modelled"
                Disclosure = Surfaceable
                Derivation = derivation
            }

            let node inputs =
                FigureDerivation.Node(DisclosureTaintNode.ofInputs Surfaceable inputs)

            for name, derivation, expected in
                [
                    "naming the restricted version", node [ "dov-raw" ], FactNotDisclosable "licensed"
                    "naming the restricted fact",
                    node [ FactInput.ofFactId source.FactId ],
                    FactNotDisclosable "licensed"
                    "naming nothing restricted", node [ "dov-other" ], FactDisclosable
                    "naming a fact nobody holds",
                    node [ FactInput.ofFactId (String('f', 64)) ],
                    FactNotDisclosable DisclosureStages.UnknownDerivationRef
                    "saying nothing", FigureDerivation.Unknown, FactNotDisclosable DisclosureStages.UnknownDerivationRef
                ] do
                let held = row derivation

                let! verdicts =
                    (FactDisclosureGate(store, events, taint = taintCfg) :> IHeldFactRowDisclosureGate)
                        .CheckHeldRows(TestScope.resolved scope, "u", FactExport, [ held.FactId ], [ held ])

                Expect.equal (Map.toList verdicts) [ held.FactId, expected ] name
        }

        testCaseAsync "a published model output inherits what its evidence and its dataset vintage name"
        <| async {
            let store, events = newStore ()
            let scope = "team-" + Guid.NewGuid().ToString("N")
            let vintage = "sha256:" + String('b', 64)

            let source =
                assertFact
                    store
                    scope
                    (draftOf "raw" (Computed("load", "1", "p")) (Series(HostKey vintage, None)) (Restricted "licensed") [])

            let other = "sha256:" + String('1', 64)

            for name, fact, expected in
                [
                    "its evidence names the version", modelOutput other [ vintage ], FactNotDisclosable "licensed"
                    "its evidence names the fact by its bare id",
                    modelOutput other [ source.FactId ],
                    FactNotDisclosable "licensed"
                    "its vintage is the version", modelOutput vintage [], FactNotDisclosable "licensed"
                    "its evidence carries a digest that is no fact's id",
                    modelOutput other [ String('f', 64); Fact.valueHash source.Value ],
                    FactDisclosable
                    "its evidence says outright that it names a fact, and nobody holds it",
                    modelOutput other [ FactInput.ofFactId (String('f', 64)) ],
                    FactNotDisclosable DisclosureStages.UnknownDerivationRef
                    "it names nothing restricted", modelOutput other [ "sha256:" + String('2', 64) ], FactDisclosable
                    "it names nothing", modelOutput other [], FactDisclosable
                ] do
                let! verdicts =
                    ModelledFactDisclosure.check
                        (FactDisclosureGate(store, events, taint = taintCfg))
                        (TestScope.resolved scope)
                        "u"
                        FactExport
                        [ fact ]

                Expect.equal (Map.toList verdicts) [ fact.ModelledFactId, expected ] name
        }

        testCaseAsync
            "a Surfaceable fact derived from a TaintPropagating input is denied at egress, naming the source policy"
        <| async {
            let store, events = newStore ()
            let scope = "team-" + Guid.NewGuid().ToString("N")
            let gate = FactDisclosureGate.createWithTaint taintCfg store events

            // R (Restricted licensed → Series dov-raw), D derives from it.
            let r =
                assertFact
                    store
                    scope
                    (draftOf
                        "raw"
                        (Computed("load", "1", "p"))
                        (Series(HostKey "dov-raw", None))
                        (Restricted "licensed")
                        [])

            let d =
                assertFact
                    store
                    scope
                    (draftOf "derived" (Computed("passthrough", "1", "p")) (scalar 42m) Surfaceable [ "dov-raw" ])

            ignore r
            let! verdicts = gate.Check(TestScope.resolved scope, "user-1", FactExport, [ d.FactId ])

            Expect.equal
                (verdicts.TryFind d.FactId)
                (Some(FactNotDisclosable "licensed"))
                "the derived fact inherits the licensed restriction at egress"

            // The inherited deny is audited (GP 6) — surface, id, policy.
            let! rows = events.ReadBySource(scope, FactEvents.SourceModule)

            let denies =
                rows |> List.filter (fun e -> e.EventType = DisclosureEvents.DeniedType)

            Expect.equal denies.Length 1 "one deny row for the inherited-taint refusal"
            Expect.stringContains denies.Head.Payload "licensed" "the deny names the inherited policy"
            Expect.stringContains denies.Head.Payload "Export" "the deny names the surface"
            // The fact id is hex and may contain "42" by chance (the evidence
            // frame gives this fact one that does), so it is cut out first.
            Expect.isFalse
                (denies.Head.Payload.Replace(d.FactId, "").Contains "42")
                "the denied value never rides the audit row"
        }

        testCaseAsync "a declassification routine on the path discloses the fact and audits the crossing (GP 6)"
        <| async {
            let store, events = newStore ()
            let scope = "team-" + Guid.NewGuid().ToString("N")
            let gate = FactDisclosureGate.createWithTaint taintCfg store events

            let r =
                assertFact
                    store
                    scope
                    (draftOf
                        "raw"
                        (Computed("load", "1", "p"))
                        (Series(HostKey "dov-raw", None))
                        (Restricted "licensed")
                        [])

            // A: the declassifier, derived from the tainted R.
            let a =
                assertFact
                    store
                    scope
                    (draftOf "index" (Computed("aggregate-over-k", "1", "p")) (scalar 7m) Surfaceable [ "dov-raw" ])

            ignore r
            let! verdicts = gate.Check(TestScope.resolved scope, "user-1", FactExport, [ a.FactId ])

            Expect.equal (verdicts.TryFind a.FactId) (Some FactDisclosable) "the declassified fact discloses"

            let! rows = events.ReadBySource(scope, FactEvents.SourceModule)

            let declassifieds =
                rows |> List.filter (fun e -> e.EventType = DisclosureEvents.DeclassifiedType)

            Expect.equal declassifieds.Length 1 "the declassification crossing is audited"
            Expect.stringContains declassifieds.Head.Payload a.FactId "the crossing names the disclosed fact"
            Expect.stringContains declassifieds.Head.Payload "aggregate-over-k" "the crossing names the operation"
            Expect.stringContains declassifieds.Head.Payload "Export" "the crossing names the surface"

            let denies =
                rows |> List.filter (fun e -> e.EventType = DisclosureEvents.DeniedType)

            Expect.isEmpty denies "a declassified disclosure is not a deny"
        }

        testCaseAsync "a directly Restricted TaintPropagating fact honours its own per-surface stance"
        <| async {
            let store, events = newStore ()
            let scope = "team-" + Guid.NewGuid().ToString("N")
            let gate = FactDisclosureGate.createWithTaint taintCfg store events

            // A fact classified `licensed` directly (no derivation).
            let r =
                assertFact
                    store
                    scope
                    (draftOf
                        "raw"
                        (Computed("load", "1", "p"))
                        (Series(HostKey "dov-raw", None))
                        (Restricted "licensed")
                        [])

            // licensed permits FactRetrieval, denies FactExport.
            let! atRetrieval = gate.Check(TestScope.resolved scope, "user-1", FactRetrieval, [ r.FactId ])
            let! atExport = gate.Check(TestScope.resolved scope, "user-1", FactExport, [ r.FactId ])

            Expect.equal
                (atRetrieval.TryFind r.FactId)
                (Some FactDisclosable)
                "the policy vocabulary permits its declared surface"

            Expect.equal
                (atExport.TryFind r.FactId)
                (Some(FactNotDisclosable "licensed"))
                "the same policy denies an undeclared surface"
        }

        testCaseAsync
            "byte-identical without taint: a taint-less gate matches a create gate on the same store (plan D17)"
        <| async {
            let store, events = newStore ()
            let scope = "team-" + Guid.NewGuid().ToString("N")

            // Same derivation chain, but no taint config composed.
            let r =
                assertFact
                    store
                    scope
                    (draftOf
                        "raw"
                        (Computed("load", "1", "p"))
                        (Series(HostKey "dov-raw", None))
                        (Restricted "licensed")
                        [])

            let d =
                assertFact
                    store
                    scope
                    (draftOf "derived" (Computed("passthrough", "1", "p")) (scalar 42m) Surfaceable [ "dov-raw" ])

            ignore r
            let plainGate = FactDisclosureGate.create store events

            let emptyTaintGate =
                FactDisclosureGate.createWithTaint DisclosureTaintConfig.empty store events

            let! viaPlain = plainGate.Check(TestScope.resolved scope, "user-1", FactExport, [ d.FactId ])
            let! viaEmpty = emptyTaintGate.Check(TestScope.resolved scope, "user-1", FactExport, [ d.FactId ])

            Expect.equal
                (viaPlain.TryFind d.FactId)
                (Some FactDisclosable)
                "with no taint config the derived Surfaceable fact discloses (525 behaviour)"

            Expect.equal viaEmpty viaPlain "an empty taint config is byte-for-byte the Phase 525 gate"
        }
    ]

// ── The taint label lattice ───────────────────────────
//
// The laws are predicates, not assertions, and that is deliberate — the
// `CommutativeCipher` pack's idiom, for its reason. A commutativity
// assertion written directly as an Expecto case passes against any
// operator that happens to agree on the two labels the case chose; a law
// quantified over the whole vocabulary does not. Each law set is therefore
// consumed twice: bound to the real operator and asserted empty, and bound
// to a deliberately-broken one to assert that the SPECIFIC law which must
// catch it fires. A law that stopped having teeth fails its control rather
// than passing everywhere.
//
// The three broken joins fail on different axes, so no single law carries
// the pack:
//   - `leftProjection` is idempotent and associative, and is neither
//     commutative nor identity-respecting;
//   - `intersecting` is idempotent, commutative and associative — it is a
//     MEET, a perfectly good lattice operator that is the wrong one — and
//     is caught only by the identity laws;
//   - `truncating` is the only one of the three that is not IDEMPOTENT,
//     which is the axis the other two pass cleanly.
//
// Two sweeps: EXHAUSTIVE over the power set of a closed vocabulary (which
// is what a deployment's label alphabet actually is), and a seeded random
// sample over a wider alphabet, whose seed is printed on failure so a
// counterexample is reproducible.

/// A three-ref alphabet: 8 labels, 512 associativity triples. Small enough
/// to check exhaustively, wide enough that a two-ref-blind operator cannot
/// hide.
let private latticeAlphabet = [ "licensed"; "party-a"; "party-b" ]

let private exhaustiveLabels = TaintLabel.vocabulary latticeAlphabet

/// The entitlement predicate a party-A-accepting routine would hand
/// `narrowsTo`: it clears exactly one ref of the alphabet, so a narrowing
/// that clears too much and one that clears too little are both visible.
let private clearsPartyA (policyRef: string) = policyRef = "party-a"

let private leftProjection (a: TaintLabel) (_: TaintLabel) = a

let private intersecting (a: TaintLabel) (b: TaintLabel) =
    TaintLabel.policyRefs a
    |> List.filter (fun policyRef -> TaintLabel.contains policyRef b)
    |> TaintLabel.ofPolicyRefs

let private truncating (a: TaintLabel) (b: TaintLabel) =
    TaintLabel.join a b
    |> TaintLabel.policyRefs
    |> List.truncate 1
    |> TaintLabel.ofPolicyRefs

let private raisingNarrow (_: string -> bool) (label: TaintLabel) =
    TaintLabel.join label (TaintLabel.ofPolicyRef "smuggled-in")

let private erasingNarrow (_: string -> bool) (_: TaintLabel) = TaintLabel.bottom

let private inertNarrow (_: string -> bool) (label: TaintLabel) = label

/// A reproducible sample of labels over a wider alphabet than the
/// exhaustive sweep can afford.
let private sampledLabels (seed: int) (count: int) : TaintLabel list =
    let alphabet = [| "p-a"; "p-b"; "p-c"; "p-d"; "p-e"; "p-f" |]
    let rng = Random(seed)

    [
        for _ in 1..count -> alphabet |> Array.filter (fun _ -> rng.Next 2 = 0) |> TaintLabel.ofPolicyRefs
    ]

let private mentions (fragment: string) (failures: string list) =
    failures |> List.exists (fun failure -> failure.Contains fragment)

let latticeLawTests =
    testList "Phase 794 taint label lattice" [
        testCase "the label vocabulary is the taint-propagating policies, and only those"
        <| fun () ->
            Expect.equal
                (DisclosureTaintConfig.taintVocabulary taintCfg)
                [ "licensed" ]
                "a Plain policy never taints, so it is not part of the label alphabet"

        testCase "the power set of a closed vocabulary is every label it can express"
        <| fun () ->
            Expect.equal (List.length exhaustiveLabels) 8 "three refs admit 2^3 labels"

            Expect.equal
                (List.length (List.distinct exhaustiveLabels))
                8
                "and they are distinct — a label is a set, so no two enumerations collide"

            Expect.isTrue (List.contains TaintLabel.bottom exhaustiveLabels) "bottom is one of them"

        testCase "the join obeys every lattice law, exhaustively over the closed vocabulary"
        <| fun () ->
            let failures = TaintLabel.joinLawFailures exhaustiveLabels

            Expect.isEmpty failures (sprintf "join law violations over all 8 labels: %A" failures)

        testCase "the join obeys every lattice law over a seeded random sample"
        <| fun () ->
            for seed in [ 794; 1; 20260917 ] do
                let failures = TaintLabel.joinLawFailures (sampledLabels seed 16)

                Expect.isEmpty failures (sprintf "join law violations at seed %d: %A" seed failures)

        testCase "go-red: a left-projecting join is caught by the identity and commutativity laws"
        <| fun () ->
            let failures = TaintLabel.joinLawFailuresOf leftProjection exhaustiveLabels

            Expect.isTrue (mentions "LEFT identity" failures) "a projection discards bottom's identity"
            Expect.isTrue (mentions "not commutative" failures) "and it is order-dependent"
            Expect.isTrue (mentions "does not cover its parts" failures) "and it loses the right label entirely"

        testCase "go-red: an intersecting join is a MEET — caught by the identity laws alone"
        <| fun () ->
            let failures = TaintLabel.joinLawFailuresOf intersecting exhaustiveLabels

            Expect.isTrue (mentions "identity" failures) "intersecting with bottom is bottom, not the label"

            Expect.isFalse
                (mentions "not commutative" failures)
                "intersection IS commutative — which is exactly why a commutativity test alone proves nothing"

            Expect.isFalse (mentions "not associative" failures) "and associative, and idempotent"

        testCase "go-red: a truncating join is caught by idempotence — the axis the other two controls pass"
        <| fun () ->
            let failures = TaintLabel.joinLawFailuresOf truncating exhaustiveLabels

            Expect.isTrue (mentions "not idempotent" failures) "truncation loses refs a label already carried"

            Expect.isEmpty
                (TaintLabel.joinLawFailuresOf leftProjection exhaustiveLabels
                 |> List.filter (fun failure -> failure.Contains "not idempotent"))
                "left projection is idempotent, so idempotence alone would not catch it"

            Expect.isEmpty
                (TaintLabel.joinLawFailuresOf intersecting exhaustiveLabels
                 |> List.filter (fun failure -> failure.Contains "not idempotent"))
                "and so is intersection — no single law carries this pack"

        testCase "narrowing obeys every declassification law, exhaustively"
        <| fun () ->
            let failures = TaintLabel.narrowingLawFailures clearsPartyA exhaustiveLabels

            Expect.isEmpty failures (sprintf "narrowing law violations: %A" failures)

        testCase "narrowing obeys every declassification law over a seeded random sample"
        <| fun () ->
            for seed in [ 794; 7; 20260917 ] do
                let clearsC (policyRef: string) = policyRef = "p-c"
                let failures = TaintLabel.narrowingLawFailures clearsC (sampledLabels seed 16)

                Expect.isEmpty failures (sprintf "narrowing law violations at seed %d: %A" seed failures)

        testCase "go-red: a narrowing that RAISES the label is caught"
        <| fun () ->
            let failures =
                TaintLabel.narrowingLawFailuresOf raisingNarrow clearsPartyA exhaustiveLabels

            Expect.isTrue (mentions "did not LOWER" failures) "adding a ref is not declassification"

        testCase "go-red: a narrowing that clears everything regardless of entitlement is caught"
        <| fun () ->
            let failures =
                TaintLabel.narrowingLawFailuresOf erasingNarrow clearsPartyA exhaustiveLabels

            Expect.isTrue
                (mentions "entitled to clear nothing still lowered" failures)
                "this is the laundering shape: a routine no party accepted must clear nothing"

        testCase "go-red: a narrowing that ignores its entitlement entirely is caught"
        <| fun () ->
            let failures =
                TaintLabel.narrowingLawFailuresOf inertNarrow clearsPartyA exhaustiveLabels

            Expect.isTrue
                (mentions "entitled to clear everything left taint behind" failures)
                "an inert narrowing declassifies nothing it was entitled to"

            Expect.isTrue (mentions "cleared the wrong refs" failures) "and leaves the ref the routine covered"

        testCase "narrowing is the walk's partition — the lattice and the walk agree on every label"
        <| fun () ->
            for label in exhaustiveLabels do
                let viaLattice = TaintLabel.narrowsTo clearsPartyA label

                let viaPartition =
                    TaintLabel.policyRefs label
                    |> List.partition clearsPartyA
                    |> snd
                    |> TaintLabel.ofPolicyRefs

                Expect.equal
                    viaLattice
                    viaPartition
                    (sprintf "narrowsTo and the walk's own partition disagree at %s" (TaintLabel.render label))

                Expect.equal
                    (TaintLabel.clearedBy clearsPartyA label)
                    (TaintLabel.policyRefs label |> List.filter clearsPartyA)
                    "and clearedBy names exactly what was dropped"

        testCase "narrowing is entitled exactly as routineClears says"
        <| fun () ->
            let cfg =
                DisclosureTaintConfig.ofLists [
                    {
                        PolicyRef = "a-licensed"
                        Mode = TaintPropagating
                        PermitSurfaces = [ FactRetrieval ]
                        ContributorScope = Some "party-a"
                    }
                    {
                        PolicyRef = "b-licensed"
                        Mode = TaintPropagating
                        PermitSurfaces = [ FactRetrieval ]
                        ContributorScope = Some "party-b"
                    }
                ] []

            let acceptedByA = {
                OperationId = "joint-aggregate"
                Rationale = "aggregation over >=5 members loses individual attribution"
                AcceptingScopes = [ "party-a" ]
                Versions = []
            }

            let joint = TaintLabel.ofPolicyRefs [ "a-licensed"; "b-licensed" ]
            let narrowed = AssemblyTaint.declassify cfg acceptedByA None joint

            Expect.isFalse (TaintLabel.contains "a-licensed" narrowed) "the accepting party's own label is cleared"

            Expect.isTrue
                (TaintLabel.contains "b-licensed" narrowed)
                "and the other party's survives — one party's consent never launders another's data"
    ]

// ── The gate's per-check fan-out is bounded ─────────────────────────
//
// A check over N facts started N reads together. The bound below holds at
// the default and at a composed degree; the probe first proves the reads
// do overlap, so a bound cannot hold vacuously.

/// Delays every fact-blob download and records the most in flight at once.
type private InFlightProbe(inner: ToolUp.Platform.BlobStorage.IBlobStorage) =
    let gate = obj ()
    let mutable inFlight = 0
    let mutable maxInFlight = 0

    member _.MaxInFlight = lock gate (fun () -> maxInFlight)
    member _.Reset() = lock gate (fun () -> maxInFlight <- 0)

    interface ToolUp.Platform.BlobStorage.IBlobStorage with
        member _.CanComposeFrom = false

        member _.ComposeFrom(_, _, _) =
            ToolUp.Platform.BlobStorage.composeNotSupported "test double"

        member _.Upload(container, blobName, content) =
            inner.Upload(container, blobName, content)

        member _.Download(container, blobName) = async {
            if blobName.StartsWith("_facts/", StringComparison.Ordinal) then
                lock gate (fun () ->
                    inFlight <- inFlight + 1
                    maxInFlight <- max maxInFlight inFlight)

                try
                    do! Async.Sleep 25
                    return! inner.Download(container, blobName)
                finally
                    lock gate (fun () -> inFlight <- inFlight - 1)
            else
                return! inner.Download(container, blobName)
        }

        member _.Delete(container, blobName) = inner.Delete(container, blobName)
        member _.List(container, prefix) = inner.List(container, prefix)
        member _.Exists(container, blobName) = inner.Exists(container, blobName)
        member _.GetMetadata(container, blobName) = inner.GetMetadata(container, blobName)

        member _.DownloadRange(container, blobName, offset, length) =
            inner.DownloadRange(container, blobName, offset, length)

        member _.Erase(container, prefix, policy, dryRun) =
            inner.Erase(container, prefix, policy, dryRun)

let private batchOf (store: IFactStore) (scope: string) (n: int) = [
    for i in 1..n ->
        (assertFact store scope (draftOf (sprintf "m%03d" i) (Computed("load", "1", "p")) (scalar 1m) Surfaceable []))
            .FactId
]

let fanOutTests =
    testList "the gate's fan-out is bounded" [

        testCaseAsync "a batch of N facts holds at most the default number of reads in flight"
        <| async {
            let probe = InFlightProbe(InMemoryBlobStorage())
            let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore
            let store = BlobFactStore.create probe events
            let scope = "team-" + Guid.NewGuid().ToString("N")
            let ids = batchOf store scope 64
            probe.Reset()

            let gate = FactDisclosureGate.create store events
            let! verdicts = gate.Check(TestScope.resolved scope, "user-1", FactRetrieval, ids)
            Expect.equal verdicts.Count 64 "every fact was decided"

            Expect.isGreaterThan probe.MaxInFlight 1 "the reads did overlap"

            Expect.isLessThanOrEqual
                probe.MaxInFlight
                DisclosureFanOut.DefaultMaxConcurrentReads
                "never more than the default bound at once"
        }

        testCaseAsync "a composed degree bounds the fan-out to it"
        <| async {
            let probe = InFlightProbe(InMemoryBlobStorage())
            let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore
            let store = BlobFactStore.create probe events
            let scope = "team-" + Guid.NewGuid().ToString("N")
            let ids = batchOf store scope 32
            probe.Reset()

            let gate = (FactDisclosureGate(store, events)).WithFanOut { MaxConcurrentReads = 3 }

            let! verdicts = gate.Check(TestScope.resolved scope, "user-1", FactRetrieval, ids)
            Expect.equal verdicts.Count 32 "every fact was decided"
            Expect.isGreaterThan probe.MaxInFlight 1 "the reads did overlap"
            Expect.isLessThanOrEqual probe.MaxInFlight 3 "never more than the composed bound at once"
        }
    ]

// ── An inert config decides exactly as a walked one ──
//
// A config whose policies are all `Plain`, unscoped, and that registers no
// declassifier no longer builds the derivation graph. The skip must change
// no verdict and no audit row, so each corpus is judged twice — by the
// shipped gate and by the same gate under the pre-1134 rule
// (`WalkingInertConfigs`, which walks whenever any config is composed) — on
// every egress surface, in the id form and the row form, and the verdict
// maps and the audit streams are compared whole. The corpus carries the
// shapes the 562 taint, 674 multi-party, 675 budget and 525 egress suites
// judge: a restricted source and the facts derived from it, a
// declassifier-shaped `Computed` operation, a joint output over two
// parties' inputs, `Internal` and unregistered refs, and the consumer
// deployment's own registration.

/// Every egress surface, so no surface's stance is left out of the
/// comparison (the union is nullary throughout).
let private everySurface: FactEgressSurface list =
    Microsoft.FSharp.Reflection.FSharpType.GetUnionCases typeof<FactEgressSurface>
    |> Array.map (fun case -> Microsoft.FSharp.Reflection.FSharpValue.MakeUnion(case, [||]) :?> FactEgressSurface)
    |> List.ofArray

let private plainPolicy (policyRef: string) (surfaces: FactEgressSurface list) : DisclosurePolicy = {
    PolicyRef = policyRef
    Mode = Plain
    PermitSurfaces = surfaces
    ContributorScope = None
}

/// The inert configs, each one the corpus's vocabulary with nothing that
/// can taint: the consumer deployment's registration exactly; the 562
/// vocabulary with `licensed` made `Plain` and its routine dropped; and the
/// 674 two-party vocabulary made `Plain` and unscoped.
let private inertConfigs: (string * DisclosureTaintConfig) list = [
    "the consumer registration (one Plain policy, four surfaces)",
    DisclosureTaintConfig.ofLists [
        plainPolicy "trade-figures" [ FactRetrieval; FactToolResult; FactNarrativePublication; FactBrowse ]
    ] []
    "the 562 vocabulary, Plain and undeclassified",
    DisclosureTaintConfig.ofLists [
        plainPolicy "licensed" [ FactRetrieval ]
        plainPolicy "plain-hold" [ FactRetrieval ]
    ] []
    "the 674 two-party vocabulary, Plain and unscoped",
    DisclosureTaintConfig.ofLists [
        plainPolicy "party-a-licensed" [ FactRetrieval; FactExport ]
        plainPolicy "party-b-licensed" [ FactRetrieval; FactExport ]
        plainPolicy "trade-figures" [ FactBrowse ]
    ] []
]

/// The corpus, asserted into one scope: what each suite's fixtures build.
let private equalityCorpus (store: IFactStore) (scope: string) : string list =
    let put metric method value disclosure inputs =
        (assertFact store scope (draftOf metric method value disclosure inputs)).FactId

    [
        // 562 — a restricted source, a passthrough and a declassifier-shaped
        // aggregate over it, and a Plain-held source with a fact over both.
        put "raw" (Computed("load", "1", "p")) (Series(HostKey "dov-raw", None)) (Restricted "licensed") []
        put "derived" (Computed("passthrough", "1", "p")) (scalar 42m) Surfaceable [ "dov-raw" ]
        put "index" (Computed("aggregate-over-k", "1", "p")) (scalar 7m) Surfaceable [ "dov-raw" ]
        put "held" (Computed("load", "1", "p")) (Series(HostKey "dov-held", None)) (Restricted "plain-hold") []
        put "mixed" (Computed("passthrough", "1", "p")) (scalar 3m) Surfaceable [ "dov-raw"; "dov-held" ]
        // 674 / 675 — two parties' inputs and the joint aggregate over both.
        put "raw-a" (Computed("load", "1", "p")) (Series(HostKey "dov-a", None)) (Restricted "party-a-licensed") []
        put "raw-b" (Computed("load", "1", "p")) (Series(HostKey "dov-b", None)) (Restricted "party-b-licensed") []
        put "joint" (Computed("aggregate-over-k", "1", "p")) (scalar 11m) Surfaceable [ "dov-a"; "dov-b" ]
        // 525 egress — the consumer's policy, Internal, an unregistered ref, a leaf.
        put "trade" (HumanAsserted "analyst") (scalar 5m) (Restricted "trade-figures") []
        put "internal" (HumanAsserted "analyst") (scalar 6m) Disclosure.Internal []
        put "unknown" (HumanAsserted "analyst") (scalar 8m) (Restricted "unregistered") []
        put "leaf" (HumanAsserted "analyst") (scalar 9m) Surfaceable []
        // An id the scope does not hold.
        "no-such-fact"
    ]

let private auditRows (events: IEventStore) (scope: string) = async {
    let! rows = events.ReadBySource(scope, FactEvents.SourceModule)

    return
        rows
        |> List.filter (fun e -> e.EventType.StartsWith("FactDisclosure", StringComparison.Ordinal))
        |> List.map (fun e -> e.EventType, e.Payload)
}

/// The corpus judged by a gate made from `make` on every surface, in the id
/// and row forms: the verdicts, the audit rows the judging wrote, and the
/// fact-blob downloads it cost.
let private judged
    (counting: FactStoreTests.CountingBlobStorage)
    (store: IFactStore)
    (scope: string)
    (ids: string list)
    (make: IEventStore -> FactDisclosureGate)
    =
    async {
        let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore
        let gate = make events

        let resolved =
            StorageScopeResolver.ScopeResolution.ofStorageScope {
                ScopeId = scope
                Container = scope
                Persist = true
            }

        let! held = store.Query(TestScope.resolved scope, FactQuery.all) |> TestScope.ok
        let rows = held |> List.map HeldFactRow.ofFact
        counting.Reset()
        let verdicts = ResizeArray()

        for surface in everySurface do
            let! byId = (gate :> IFactDisclosureGate).Check(TestScope.resolved scope, "user-1", surface, ids)
            let! byRows = (gate :> IHeldFactRowDisclosureGate).CheckHeldRows(resolved, "user-1", surface, ids, rows)
            verdicts.Add(surface, byId, byRows)

        let downloads = counting.Downloads
        let! audit = auditRows events scope
        return List.ofSeq verdicts, audit, downloads
    }

let private inertEqualityTests =
    testList "Phase 1134 an inert config decides as the walked gate did" [
        test "the predicate: Plain, unscoped, undeclassified is inert; each live ingredient is not" {
            let consumer = snd inertConfigs.Head
            let policy = consumer.Policies |> Map.toList |> List.head |> snd

            Expect.isTrue (DisclosureTaintConfig.isTaintInert DisclosureTaintConfig.empty) "empty is inert"
            Expect.isTrue (DisclosureTaintConfig.isTaintInert consumer) "the consumer registration is inert"
            Expect.isFalse (DisclosureTaintConfig.isTaintInert taintCfg) "the 562 vocabulary is live"

            Expect.isFalse
                (DisclosureTaintConfig.isTaintInert (
                    DisclosureTaintConfig.ofLists [ { policy with Mode = TaintPropagating } ] []
                ))
                "a TaintPropagating policy makes it live"

            Expect.isFalse
                (DisclosureTaintConfig.isTaintInert (
                    DisclosureTaintConfig.ofLists [
                        {
                            policy with
                                ContributorScope = Some "party-a"
                        }
                    ] []
                ))
                "a contributor scope makes it live"

            Expect.isFalse
                (DisclosureTaintConfig.isTaintInert (
                    DisclosureTaintConfig.ofLists [ policy ] [
                        {
                            OperationId = "aggregate-over-k"
                            Rationale = "r"
                            AcceptingScopes = []
                            Versions = []
                        }
                    ]
                ))
                "a declassification routine makes it live"
        }

        for name, config in inertConfigs do
            for budgeted in [ false; true ] do
                let label = if budgeted then " with a crossing budget composed" else ""

                testCaseAsync (sprintf "%s%s: the same verdicts and audit rows, without the graph" name label)
                <| async {
                    let counting = FactStoreTests.CountingBlobStorage(InMemoryBlobStorage())
                    let factEvents = InMemoryEventStore.InMemoryEventStore() :> IEventStore
                    let store = BlobFactStore.create counting factEvents
                    let scope = "team-" + Guid.NewGuid().ToString("N")
                    let ids = equalityCorpus store scope

                    // A budget on the routine the corpus's aggregates name (675):
                    // with nothing tainted there is no crossing, so nothing charges.
                    let budgets () =
                        if budgeted then
                            Some(
                                DeclassificationBudgetConfig.create
                                    (InMemoryPrivacyBudgetLedger(fun () -> DateTimeOffset.UtcNow))
                                    [ DeclassificationBudget.countedCrossings "aggregate-over-k" 1 ]
                            )
                        else
                            None

                    let gateOn (events: IEventStore) =
                        FactDisclosureGate(store, events, taint = config, ?budgets = budgets ())

                    let! skipped, skippedAudit, skippedReads = judged counting store scope ids gateOn

                    let! walked, walkedAudit, walkedReads =
                        judged counting store scope ids (fun events -> (gateOn events).WalkingInertConfigs())

                    // The base gate's own cost over the same checks: the id
                    // form's reads of the ids it judges, and no graph.
                    let! _, _, baseReads =
                        judged counting store scope ids (fun events -> FactDisclosureGate(store, events))

                    Expect.equal skipped walked "every verdict, on every surface, in both forms"

                    // The gate judges a check's facts concurrently, so rows are
                    // compared as a multiset: same rows, field for field.
                    Expect.equal (List.sort skippedAudit) (List.sort walkedAudit) "every audit row, field for field"

                    // Not vacuous: the corpus both denies and discloses, the
                    // walked gate really loaded the graph, and the skip did not.
                    let all =
                        skipped
                        |> List.collect (fun (_, byId, byRows) -> Map.toList byId @ Map.toList byRows)
                        |> List.map snd

                    Expect.contains all FactDisclosable "something discloses"
                    Expect.isTrue (all |> List.exists (fun v -> v <> FactDisclosable)) "something is denied"
                    Expect.isNonEmpty skippedAudit "the denials were audited"

                    Expect.isGreaterThanOrEqual
                        walkedReads
                        (baseReads + 2 * List.length everySurface)
                        "the walked gate read the scope's taint index at every check"

                    Expect.equal skippedReads baseReads "the skip reads what the taint-free gate reads: no graph"
                }
    ]

// ── The disclosure-taint index (pure) ─────────────────────────────

/// A corpus exercising every edge the walk follows: a tainted producer, a
/// derived fact, a declassifier and a fact derived after it, a Plain hold,
/// an Internal fact, a human assertion, and a producer superseded in its
/// lineage (still a node).
let private indexCorpus: Fact list = [
    mkFact "R" "raw" (Computed("load", "1", "p")) (Series(HostKey "dov-raw", None)) (Restricted "licensed") []
    mkFact "D" "derived" (Computed("passthrough", "1", "p")) (scalar 42m) Surfaceable [ "dov-raw" ]
    mkFact "A" "index" (Computed("aggregate-over-k", "1", "p")) (Series(HostKey "dov-agg", None)) Surfaceable [
        "dov-raw"
    ]
    mkFact "E" "export" (Computed("passthrough", "1", "p")) (scalar 1m) Surfaceable [ "dov-agg" ]
    mkFact "M" "mixed" (Computed("join", "1", "p")) (scalar 2m) Surfaceable [ "dov-agg"; "dov-raw" ]
    mkFact "P" "plain" (Computed("load", "1", "p")) (Series(HostKey "dov-plain", None)) (Restricted "plain-hold") []
    mkFact "Q" "fromplain" (Computed("passthrough", "1", "p")) (scalar 3m) Surfaceable [ "dov-plain" ]
    mkFact "I" "internal" (HumanAsserted "cfo") (scalar 4m) Disclosure.Internal []
    mkFact "R2" "raw" (Computed("load", "2", "p")) (Series(HostKey "dov-raw-2", None)) (Restricted "licensed") []
]

let private indexLawTests =
    testList "the disclosure-taint index" [

        test "the walk over the index is the walk over the facts, for every fact" {
            let graph = DisclosureTaint.buildGraph indexCorpus
            let index = DisclosureTaintIndex.ofFacts indexCorpus
            let upstream = DisclosureTaintIndex.upstream index

            for f in indexCorpus do
                Expect.equal
                    (DisclosureTaint.analyzeIndex taintCfg index upstream f.FactId)
                    (DisclosureTaint.analyze taintCfg graph f.FactId)
                    (sprintf "the outcome for %s" f.FactId)

            // Not vacuous: the corpus taints, clears and records a crossing.
            let outcomes =
                indexCorpus
                |> List.map (fun f -> DisclosureTaint.analyzeIndex taintCfg index upstream f.FactId)

            Expect.exists outcomes (fun o -> o.InheritedPolicyRef = Some "licensed") "something inherits"
            Expect.exists outcomes (fun o -> not (List.isEmpty o.Crossings)) "something is declassified"
        }

        test "apply is idempotent, commutative and associative, so the order writes land in cannot matter" {
            let deltas =
                indexCorpus |> List.map (fun f -> DisclosureTaintIndex.deltaOfFacts [ f ])

            let applyAll ds =
                ds
                |> List.fold (fun index d -> DisclosureTaintIndex.apply d index) DisclosureTaintIndex.empty

            let forward = applyAll deltas
            Expect.equal forward (DisclosureTaintIndex.ofFacts indexCorpus) "one write per fact is the rebuild"
            Expect.equal (applyAll (List.rev deltas)) forward "reversed order"
            Expect.equal (applyAll (deltas @ deltas)) forward "every delta twice"

            let a = applyAll (List.take 3 deltas)
            let b = applyAll (deltas |> List.skip 3 |> List.take 3)
            let c = applyAll (List.skip 6 deltas)

            Expect.equal
                (DisclosureTaintIndex.union (DisclosureTaintIndex.union a b) c)
                (DisclosureTaintIndex.union a (DisclosureTaintIndex.union b c))
                "union is associative"

            Expect.equal (DisclosureTaintIndex.union a b) (DisclosureTaintIndex.union b a) "union is commutative"
            Expect.equal (DisclosureTaintIndex.union a a) a "union is idempotent"
        }

        test "two payloads of one address join fail-closed: both policies taint, and two operations declassify nothing" {
            let clean =
                mkFact "X" "x" (Computed("aggregate-over-k", "1", "p")) (Series(HostKey "dov-x", None)) Surfaceable [
                    "dov-raw"
                ]

            let other = {
                clean with
                    Method = Computed("load", "1", "p")
                    Disclosure = Restricted "licensed"
            }

            let joined =
                DisclosureTaintIndex.ofFacts [
                    indexCorpus.Head // R, the tainted producer of dov-raw
                    clean
                    other
                    mkFact "Y" "y" (Computed("passthrough", "1", "p")) (scalar 1m) Surfaceable [ "dov-x" ]
                ]

            let node = DisclosureTaintIndex.tryNode "X" joined |> Option.get
            Expect.equal node.Policies [ "licensed" ] "the restricted payload's policy is kept"
            Expect.equal node.Operations [ "aggregate-over-k"; "load" ] "both operations are kept"

            let outcome =
                DisclosureTaint.analyzeIndex taintCfg joined (DisclosureTaintIndex.upstream joined) "Y"

            Expect.equal outcome.InheritedPolicyRef (Some "licensed") "an ambiguous declassifier clears nothing"
            Expect.isEmpty outcome.Crossings "and records no crossing"
        }

        test
            "the index records each fact's version, so a narrowed routine decides the same over the index as over the facts" {
            let index = DisclosureTaintIndex.ofFacts indexCorpus
            let upstream = DisclosureTaintIndex.upstream index
            let graph = DisclosureTaint.buildGraph indexCorpus

            Expect.equal
                (DisclosureTaintIndex.tryNode "A" index |> Option.map _.Versions)
                (Some [ "1" ])
                "the node records the version of its operation"

            Expect.equal
                (DisclosureTaintIndex.tryNode "I" index |> Option.map _.Versions)
                (Some [])
                "and a human assertion records none"

            for config in [ taintCfgAt [ "1" ]; taintCfgAt [ "2" ] ] do
                for f in indexCorpus do
                    Expect.equal
                        (DisclosureTaint.analyzeIndex config index upstream f.FactId)
                        (DisclosureTaint.analyze config graph f.FactId)
                        (sprintf "the outcome for %s" f.FactId)

            Expect.equal
                (DisclosureTaint.analyzeIndex (taintCfgAt [ "2" ]) index upstream "E").InheritedPolicyRef
                (Some "licensed")
                "not vacuous: a routine narrowed to another version leaves E tainted"
        }

        test "a node persisted before versions were recorded reads as recording none" {
            let persisted =
                DisclosureTaintIndex.ofFacts indexCorpus
                |> DisclosureTaintIndex.toEntries
                |> fun entries ->
                    System.Text.Json.JsonSerializer.Serialize(
                        entries,
                        ToolUp.Remoting.Json.SystemTextJson.PlatformJson.options
                    )

            let before =
                persisted
                    .Replace("\"Versions\":[\"1\"],", "")
                    .Replace("\"Versions\":[\"2\"],", "")
                    .Replace("\"Versions\":[],", "")

            Expect.isFalse (before.Contains "Versions") "the fixture is a node list without the field"

            let read =
                System.Text.Json.JsonSerializer.Deserialize<(string * DisclosureTaintNode) list>(
                    before,
                    ToolUp.Remoting.Json.SystemTextJson.PlatformJson.options
                )
                |> DisclosureTaintIndex.ofEntries

            Expect.equal
                (DisclosureTaintIndex.tryNode "A" read |> Option.map _.Versions)
                (Some [])
                "an old node records no version"

            let upstream = DisclosureTaintIndex.upstream read

            Expect.equal
                (DisclosureTaint.analyzeIndex taintCfg read upstream "E").InheritedPolicyRef
                None
                "a routine that names no version decides it as before"

            Expect.equal
                (DisclosureTaint.analyzeIndex (taintCfgAt [ "1" ]) read upstream "E").InheritedPolicyRef
                (Some "licensed")
                "and a routine that names versions clears nothing at it: fail-closed"
        }

        test "a write plan's delta is a node for every fact it stores, asserted or superseding" {
            let drafts = [
                draftOf "raw" (Computed("load", "1", "p")) (Series(HostKey "dov-raw", None)) (Restricted "licensed") []
                draftOf "derived" (Computed("passthrough", "1", "p")) (scalar 42m) Surfaceable [ "dov-raw" ]
            ]

            let request =
                match FactWrite.prepare WriteShape.BatchAssert drafts with
                | Ok request -> request
                | Error _ -> failtest "the drafts are well-formed"

            let now = DateTime(2026, 8, 1, 0, 0, 0, DateTimeKind.Utc)
            let first = FactWrite.plan now (fun _ -> false) [] request

            let delta = DisclosureTaintIndex.deltaOf first
            Expect.equal (delta.Entries |> List.map fst) (first.Facts |> List.map _.FactId) "one entry per stored fact"

            // A superseding write: the new version is a node, and the old one
            // is not removed.
            let v2 = [
                {
                    drafts.Head with
                        Evidence = {
                            drafts.Head.Evidence with
                                InputHashes = [ "dov-in-2" ]
                        }
                }
            ]

            let request2 =
                match FactWrite.prepare WriteShape.BatchAssert v2 with
                | Ok request -> request
                | Error _ -> failtest "the draft is well-formed"

            let stored = first.Facts |> List.map _.FactId |> Set.ofList

            let second =
                FactWrite.plan (now.AddMinutes 1.0) stored.Contains first.Facts request2

            Expect.isNonEmpty second.Supersessions "the second write supersedes"

            let index =
                DisclosureTaintIndex.empty
                |> DisclosureTaintIndex.apply delta
                |> DisclosureTaintIndex.apply (DisclosureTaintIndex.deltaOf second)

            Expect.equal index (DisclosureTaintIndex.ofFacts (first.Facts @ second.Facts)) "the rebuild of both writes"

            // An idempotent write stores nothing and adds nothing.
            let all = Set.union stored (second.Facts |> List.map _.FactId |> Set.ofList)
            let idempotent = FactWrite.plan (now.AddMinutes 2.0) all.Contains [] request
            Expect.isEmpty (DisclosureTaintIndex.deltaOf idempotent).Entries "an idempotent write adds no entry"
        }

        test "restrictTo drops the nodes of addresses a store no longer holds" {
            let index = DisclosureTaintIndex.ofFacts indexCorpus
            let kept = DisclosureTaintIndex.restrictTo (Set.ofList [ "R"; "D" ]) index
            Expect.equal (DisclosureTaintIndex.factIds kept) (Set.ofList [ "R"; "D" ]) "only the held addresses"

            Expect.equal
                (DisclosureTaintIndex.ofEntries (DisclosureTaintIndex.toEntries index))
                index
                "the persisted entry list round-trips"
        }
    ]

// ── The walk's depth, and its equivalence to the recursion it states ──

/// `body` on a thread of a deliberately small stack, reporting what it threw.
let private onSmallStack (body: unit -> 'T) : 'T =
    let outcome: Result<'T, exn> option ref = ref None

    let thread =
        Threading.Thread(
            (fun () ->
                outcome.Value <-
                    Some(
                        try
                            Ok(body ())
                        with ex ->
                            Error ex
                    )),
            512 * 1024
        )

    thread.Start()
    thread.Join()

    match outcome.Value with
    | Some(Ok value) -> value
    | Some(Error ex) -> failtestf "the walk did not finish on a small stack: %s" ex.Message
    | None -> failtest "the thread returned nothing"

/// No computed lineage, asked for by the walk at every node it opens. It
/// refuses, with an exception, to answer on a stack that is nearly spent: a walk
/// whose stack grows with the chain then fails its test, where an overflow would
/// end the test process.
let private stackCheckedLineage: ComputedLineage = {
    LabelOf =
        fun _ ->
            Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack()
            None
}

let private chainSteps = 100_000

/// F0 (restricted `licensed`) and `chainSteps` facts, each derived from the
/// one before through the evidence `linkTo` writes; `operationAt` names the
/// operation of each step.
let private chainOf (linkTo: int -> string) (operationAt: int -> string) : Fact list = [
    for i in 0..chainSteps ->
        mkFact
            $"F{i}"
            "step"
            (Computed(operationAt i, "1", "p"))
            (Series(HostKey $"dov-{i}", None))
            (if i = 0 then Restricted "licensed" else Surfaceable)
            (if i = 0 then [] else [ linkTo (i - 1) ])
]

/// The walk by its definition: a fact's output taint is a recursion over its
/// inputs'. It costs a call per derivation step, so it is a reference for small
/// graphs only.
let private recursiveWalk
    (config: DisclosureTaintConfig)
    (lineage: ComputedLineage)
    (nodeOf: string -> DisclosureTaintNode option)
    (upstreamOf: string -> string list)
    (targetId: string)
    : TaintOutcome =
    let memo = Collections.Generic.Dictionary<string, string list>()
    let crossings = ResizeArray<TaintCrossing>()
    let mutable contributors = Set.empty
    let mutable inferred = Set.empty
    let scopesOf = List.choose (DisclosureTaintConfig.scopeOf config)

    let contribute (refs: string list) =
        contributors <- Set.union contributors (Set.ofList (scopesOf refs))

    let routineOf (node: DisclosureTaintNode) =
        match node.Operations with
        | [ operationId ] -> DisclosureTaintConfig.declassifierFor config operationId
        | _ -> None

    let clear (factId: string) (node: DisclosureTaintNode) (routine: DeclassificationRoutine) (refs: string list) =
        let version = DisclosureTaintNode.versionOf node

        let cleared, retained =
            refs
            |> List.partition (DisclosureTaintConfig.routineClears config routine version)

        if
            not cleared.IsEmpty
            && not (crossings.Exists(fun c -> c.DeclassifierFactId = factId))
        then
            crossings.Add {
                DeclassifierFactId = factId
                OperationId = routine.OperationId
                OperationVersion = version
                Rationale = routine.Rationale
                AcceptedScopes = scopesOf cleared |> List.distinct |> List.sort
            }

        retained

    let rec inputTaint (visiting: Set<string>) (factId: string) (node: DisclosureTaintNode) =
        match lineage.LabelOf factId with
        | Some computed -> TaintLabel.policyRefs computed
        | None ->
            let named =
                DisclosureTaintNode.namedInputs node |> List.collect (outputTaint visiting)

            if not (DisclosureTaintNode.inferredInputs node).IsEmpty then
                inferred <- inferred.Add factId

            named @ (upstreamOf factId |> List.collect (outputTaint visiting))
            |> List.distinct

    and outputTaint (visiting: Set<string>) (factId: string) : string list =
        match memo.TryGetValue factId with
        | true, cached -> cached
        | _ when visiting.Contains factId -> []
        | _ ->
            let result =
                match nodeOf factId with
                | None -> []
                | Some node ->
                    let inputs = inputTaint (visiting.Add factId) factId node

                    match routineOf node with
                    | Some routine -> clear factId node routine inputs
                    | None ->
                        (node.Policies |> List.filter (DisclosureTaintConfig.isTaintPropagating config))
                        @ inputs
                        |> List.distinct

            contribute result
            memo[factId] <- result
            result

    let inherited =
        match nodeOf targetId, lineage.LabelOf targetId with
        | Some node, _ ->
            let inputs = inputTaint Set.empty targetId node
            contribute node.Policies

            match routineOf node with
            | Some routine -> clear targetId node routine inputs
            | None -> inputs
        | None, Some computed -> TaintLabel.policyRefs computed
        | None, None -> upstreamOf targetId |> List.collect (outputTaint Set.empty) |> List.distinct

    {
        InheritedPolicyRef = List.tryHead inherited
        InheritedPolicyRefs = inherited
        UnsatisfiedScopes = scopesOf inherited |> List.distinct |> List.sort
        ContributorScopes = Set.toList contributors
        Crossings = List.ofSeq crossings
        InheritedLabel = TaintLabel.ofPolicyRefs inherited
        Findings =
            if inferred.IsEmpty then
                []
            else
                [ DisclosureFinding.LineageInferred(Set.toList inferred) ]
    }

let private walkShapeTests =
    testList "the taint walk over a derivation of any length and shape" [

        for name, linkTo in
            [
                "linked by produced versions", sprintf "dov-%d"
                "naming its facts", (fun i -> FactInput.ofFactId $"F{i}")
            ] do
            test $"a chain of {chainSteps} steps {name} is decided on a small stack" {
                let decide (operationAt: int -> string) =
                    let graph = DisclosureTaint.buildGraph (chainOf linkTo operationAt)

                    onSmallStack (fun () ->
                        DisclosureTaint.analyzeWithLineage taintCfg stackCheckedLineage graph $"F{chainSteps}")

                let carried = decide (fun _ -> "passthrough")
                Expect.equal carried.InheritedPolicyRefs [ "licensed" ] "the first fact's restriction reaches the last"
                Expect.isEmpty carried.Crossings "nothing on the chain declassifies"

                let cleared = decide (fun i -> if i = 1 then "aggregate-over-k" else "passthrough")

                Expect.isEmpty cleared.InheritedPolicyRefs "a routine at the far end clears it"

                Expect.equal
                    (cleared.Crossings |> List.map _.DeclassifierFactId)
                    [ "F1" ]
                    "and the crossing is recorded"
            }

        test "it decides every random graph, cyclic ones included, as the recursion does" {
            let config =
                let policy ref scope : DisclosurePolicy = {
                    PolicyRef = ref
                    Mode = TaintPropagating
                    PermitSurfaces = []
                    ContributorScope = scope
                }

                let routine operationId accepting versions : DeclassificationRoutine = {
                    OperationId = operationId
                    Rationale = operationId
                    AcceptingScopes = accepting
                    Versions = versions
                }

                DisclosureTaintConfig.ofLists [
                    policy "licensed" None
                    policy "party-a" (Some "a")
                    policy "party-b" (Some "b")
                    {
                        policy "plain-hold" (Some "c") with
                            Mode = Plain
                    }
                ] [
                    routine "clear-any" [] []
                    routine "clear-a" [ "a" ] []
                    routine "clear-b-v1" [ "b" ] [ "1" ]
                ]

            let random = Random 1789
            let pick (options: 'a list) = options[random.Next options.Length]

            let some (most: int) (one: unit -> 'a) =
                List.init (random.Next(most + 1)) (fun _ -> one ())

            let mutable cyclic = 0
            let mutable shared = 0
            let mutable crossed = 0
            let mutable crossedTwice = 0
            let mutable inherited = 0

            for case in 1..3000 do
                let size = random.Next(1, 9)
                // One id past the last is an input whose producer is not visible.
                let anyFact () = $"F{random.Next(size + 1)}"
                let ids = List.init size (sprintf "F%d")

                let nodes =
                    ids
                    |> List.map (fun factId ->
                        factId,
                        {
                            Policies = some 1 (fun () -> pick [ "licensed"; "party-a"; "party-b"; "plain-hold" ])
                            Operations =
                                some 2 (fun () -> pick [ "passthrough"; "clear-any"; "clear-a"; "clear-b-v1" ])
                                |> List.distinct
                            Versions = some 1 (fun () -> pick [ "1"; "2" ])
                            Inputs =
                                some 3 (fun () ->
                                    if random.Next 2 = 0 then
                                        FactInput.ofFactId (anyFact ())
                                    else
                                        "dov-" + anyFact ())
                            Produces = [ "dov-" + factId; "dov-" + pick ids ] |> List.distinct
                        })

                let index: DisclosureTaintIndex = { Nodes = Map.ofList nodes }
                let upstream = DisclosureTaintIndex.upstream index

                let nodeOf factId =
                    DisclosureTaintIndex.tryNode factId index

                let parents factId =
                    (nodeOf factId
                     |> Option.map DisclosureTaintNode.namedInputs
                     |> Option.defaultValue [])
                    @ upstream factId

                let rec reach (seen: Set<string>) pending =
                    match pending with
                    | [] -> seen
                    | next :: rest when seen.Contains next -> reach seen rest
                    | next :: rest -> reach (seen.Add next) (parents next @ rest)

                if
                    ids
                    |> List.exists (fun factId -> (reach Set.empty (parents factId)).Contains factId)
                then
                    cyclic <- cyclic + 1

                if
                    ids
                    |> List.collect parents
                    |> List.countBy id
                    |> List.exists (fun (_, n) -> n > 1)
                then
                    shared <- shared + 1

                for target in $"F{size}" :: ids do
                    let expected = recursiveWalk config ComputedLineage.none nodeOf upstream target

                    Expect.equal
                        (DisclosureTaint.analyzeIndex config index upstream target)
                        expected
                        $"case {case}, target {target}"

                    if not expected.InheritedPolicyRefs.IsEmpty then
                        inherited <- inherited + 1

                    if not expected.Crossings.IsEmpty then
                        crossed <- crossed + 1

                    if expected.Crossings.Length > 1 then
                        crossedTwice <- crossedTwice + 1

                // The same shape as facts, some of them with a computed label.
                let facts =
                    nodes
                    |> List.map (fun (factId, node) ->
                        mkFact
                            factId
                            "random"
                            (Computed(
                                node.Operations |> List.tryHead |> Option.defaultValue "passthrough",
                                node.Versions |> List.tryHead |> Option.defaultValue "1",
                                "p"
                            ))
                            (Series(HostKey("dov-" + factId), None))
                            (match node.Policies with
                             | policyRef :: _ -> Restricted policyRef
                             | [] -> Surfaceable)
                            node.Inputs)

                let lineage =
                    $"F{size}" :: ids
                    |> List.filter (fun _ -> random.Next 5 = 0)
                    |> List.map (fun factId ->
                        factId, TaintLabel.ofPolicyRefs (some 2 (fun () -> pick [ "licensed"; "party-a"; "party-b" ])))
                    |> ComputedLineage.ofList

                let graph = DisclosureTaint.buildGraph facts

                for target in $"F{size}" :: ids do
                    Expect.equal
                        (DisclosureTaint.analyzeWithLineage config lineage graph target)
                        (recursiveWalk
                            config
                            lineage
                            (graph.Facts.TryFind >> Option.map DisclosureTaintNode.ofFact)
                            graph.UpstreamOf
                            target)
                        $"case {case} with computed labels, target {target}"

            // Not vacuous: the sample has the shapes the two could part on.
            Expect.isGreaterThan cyclic 100 "graphs with a cycle"
            Expect.isGreaterThan shared 100 "graphs with a fact two others derive from"
            Expect.isGreaterThan inherited 100 "targets that inherit"
            Expect.isGreaterThan crossed 100 "targets with a crossing"
            Expect.isGreaterThan crossedTwice 100 "targets whose crossings have an order"
        }
    ]

// ── The four stages (pure) ────────────────────────────────────────

let private row (disclosure: Disclosure) : HeldFactRow option =
    Some {
        FactId = "F"
        Metric = "m"
        Disclosure = disclosure
        Derivation = FigureDerivation.Unknown
    }

let private outcomeOf (refs: string list) (crossings: TaintCrossing list) (scopes: string list) : TaintOutcome = {
    InheritedPolicyRef = List.tryHead refs
    InheritedPolicyRefs = refs
    UnsatisfiedScopes = []
    ContributorScopes = scopes
    Crossings = crossings
    InheritedLabel = TaintLabel.ofPolicyRefs refs
    Findings = []
}

let private crossing: TaintCrossing = {
    DeclassifierFactId = "A"
    OperationId = "aggregate-over-k"
    OperationVersion = Some "1"
    Rationale = "r"
    AcceptedScopes = []
}

let private stageTests =
    testList "the disclosure gate's four stages" [

        test "viewer: an id the scope does not hold is denied, never disclosed" {
            Expect.equal
                (DisclosureStages.viewer DisclosurePolicyResolver.denyUnknown None FactExport None None)
                (FactNotDisclosable "unknown-fact")
                "unknown-fact"
        }

        test "viewer: a fact's own classification decides, through the resolver" {
            let resolve = DisclosureTaintConfig.resolver taintCfg

            Expect.equal
                (DisclosureStages.viewer resolve None FactExport None (row Surfaceable))
                FactDisclosable
                "Surfaceable discloses"

            Expect.equal
                (DisclosureStages.viewer resolve None FactExport None (row (Restricted "licensed")))
                (FactNotDisclosable "licensed")
                "licensed is not permitted at export"

            Expect.equal
                (DisclosureStages.viewer resolve None FactRetrieval None (row (Restricted "licensed")))
                FactDisclosable
                "licensed is permitted at retrieval"
        }

        test "viewer: with the viewer-aware facet a Restricted fact with no readable viewer denies as unreadable" {
            let aware: ViewerAwareDisclosurePolicyResolver = fun _ _ _ -> Some true
            let restricted = row (Restricted "team-only")

            Expect.isTrue (DisclosureStages.needsViewer (Some aware) restricted) "a Restricted fact needs the viewer"
            Expect.isFalse (DisclosureStages.needsViewer (Some aware) (row Surfaceable)) "a Surfaceable one does not"
            Expect.isFalse (DisclosureStages.needsViewer None restricted) "nor does any fact without the facet"

            for unread in [ None; Some(Error "level unreadable") ] do
                Expect.equal
                    (DisclosureStages.viewer
                        DisclosurePolicyResolver.denyUnknown
                        (Some aware)
                        FactExport
                        unread
                        restricted)
                    (FactNotDisclosable ViewerAwareDisclosure.UnreadableRef)
                    "fail closed"

            Expect.equal
                (DisclosureStages.viewer
                    DisclosurePolicyResolver.denyUnknown
                    (Some aware)
                    FactExport
                    (Some(Ok(DisclosureViewer.leastPrivileged TeamVisible)))
                    restricted)
                FactDisclosable
                "a resolved viewer is decided for"
        }

        test "purpose: no taxonomy refuses nothing; an unclaimed or out-of-set claim refuses with the allowed set" {
            let config =
                DisclosurePurposeConfig.ofLists
                    {
                        Version = "v1"
                        Purposes = [
                            {
                                PurposeId = "audit"
                                Description = "d"
                            }
                        ]
                    }
                    [ FactExport, [ "audit" ] ]

            Expect.isNone (DisclosureStages.purpose None None FactExport) "no taxonomy"
            Expect.isNone (DisclosureStages.purpose (Some config) (Some "audit") FactExport) "an allowed claim"

            Expect.equal
                (DisclosureStages.purpose (Some config) (Some "sales") FactExport)
                (Some "purpose-denied:sales (allowed: audit)")
                "out of set"

            Expect.equal
                (DisclosureStages.purpose (Some config) None FactRetrieval)
                (Some "purpose-unclaimed (allowed: none)")
                "unclaimed, at a surface serving none"
        }

        test "taint: only a disclosed fact is walked, and a surviving restriction denies" {
            let walked = ref 0

            let walk (refs: string list) =
                Some(fun (_: string) ->
                    walked.Value <- walked.Value + 1
                    outcomeOf refs [] [])

            Expect.equal (DisclosureStages.taint None "F" FactDisclosable) (FactDisclosable, None) "no walk composed"

            let denied, none =
                DisclosureStages.taint (walk [ "licensed" ]) "F" (FactNotDisclosable "own")

            Expect.equal (denied, none, walked.Value) (FactNotDisclosable "own", None, 0) "a denied fact is not walked"

            let verdict, outcome =
                DisclosureStages.taint (walk [ "licensed" ]) "F" FactDisclosable

            Expect.equal verdict (FactNotDisclosable "licensed") "the inherited ref denies"
            Expect.isSome outcome "the walk is kept for the audit"

            let clean, _ = DisclosureStages.taint (walk []) "F" FactDisclosable
            Expect.equal clean FactDisclosable "a clean derivation discloses"
        }

        test "budget: only a released, declassified fact owes a reservation; a refusal denies under its ref" {
            let crossed = Some(outcomeOf [] [ crossing ] [])
            Expect.equal (DisclosureStages.crossings FactDisclosable crossed) [ crossing ] "a release that crossed"
            Expect.isEmpty (DisclosureStages.crossings (FactNotDisclosable "x") crossed) "a denial owes nothing"
            Expect.isEmpty (DisclosureStages.crossings FactDisclosable None) "no walk, no crossing"

            Expect.equal (DisclosureStages.budget FactDisclosable None) FactDisclosable "nothing asked"

            Expect.equal
                (DisclosureStages.budget FactDisclosable (Some(CrossingsHeld [])))
                FactDisclosable
                "an affordable crossing"

            Expect.equal
                (DisclosureStages.budget FactDisclosable (Some(CrossingsRefused("budget-exhausted:k", []))))
                (FactNotDisclosable "budget-exhausted:k")
                "a refused routine"
        }

        test "audit rows: a denial is one row; a disclosure is a row per crossing and an access row per party" {
            let context = {
                Surface = FactExport
                Principal = "u"
                Purpose = ""
                TaxonomyVersion = ""
            }

            let read = {
                FactId = "F"
                Metric = "m"
                Verdict = FactNotDisclosable "licensed"
                Taint = None
                ContributorScopes = []
            }

            match DisclosureStages.auditRows context read with
            | [ DisclosureAuditRow.Denied denied ] ->
                Expect.equal
                    (denied.PolicyRef, denied.Surface)
                    ("licensed", "Export")
                    "the denial names ref and surface"
            | other -> failtestf "one denial row, got %A" other

            let disclosed = {
                read with
                    Verdict = FactDisclosable
                    Taint = Some(outcomeOf [] [ crossing ] [ "party-a" ])
                    ContributorScopes = [ "party-a" ]
            }

            match DisclosureStages.auditRows context disclosed with
            | [ DisclosureAuditRow.Declassified d; DisclosureAuditRow.Accessed a ] ->
                Expect.equal d.DeclassifierFactId "A" "the crossing row"
                Expect.equal d.OperationVersion "1" "naming the version of the operation that crossed"
                Expect.equal a.ContributorScopes [ "party-a" ] "the access row"
            | other -> failtestf "a crossing row and an access row, got %A" other

            Expect.isEmpty
                (DisclosureStages.auditRows context { read with Verdict = FactDisclosable })
                "a party-free, uncrossed disclosure writes nothing"
        }
    ]

// ── The check no longer loads the scope ───────────────────────────

/// An `IFactStore` decorator that counts the whole-scope listings reaching
/// the store: a `Query` with `IncludeSuperseded`, which is what the taint
/// stage loaded per check before the index.
type private QueryCountingStore(inner: IFactStore) =
    let gate = obj ()
    let mutable wholeScope = 0
    let mutable indexReads = 0

    let count (query: FactQuery) =
        if query.IncludeSuperseded then
            lock gate (fun () -> wholeScope <- wholeScope + 1)

    member _.WholeScopeQueries = lock gate (fun () -> wholeScope)

    /// The taint-index reads forwarded to the inner store.
    member _.IndexReads = lock gate (fun () -> indexReads)

    // A decorator that hides its inner store's index makes the gate list the
    // scope, so this one forwards it, as a production decorator should.
    interface IDisclosureTaintIndexSource with
        member _.ReadTaintIndex(scope: ResolvedScope) =
            lock gate (fun () -> indexReads <- indexReads + 1)
            (inner :?> IDisclosureTaintIndexSource).ReadTaintIndex scope

    interface IFactStore with
        member _.Assert(scope: ResolvedScope, draft) = inner.Assert(scope, draft)
        member _.AssertBatch(scope: ResolvedScope, drafts) = inner.AssertBatch(scope, drafts)
        member _.Get(scope: ResolvedScope, factId) = inner.Get(scope, factId)

        member _.Query(scope: ResolvedScope, query) =
            count query
            inner.Query(scope, query)

        member _.QueryWithCompetition(scope: ResolvedScope, query) =
            inner.QueryWithCompetition(scope, query)

        member _.QuerySupersessionChain(scope: ResolvedScope, factId) =
            inner.QuerySupersessionChain(scope, factId)

        member _.QueryPopulation(scope: ResolvedScope, query) = inner.QueryPopulation(scope, query)

// ── A figure derived from facts and never stored (pure) ──────────

let private sealedCfg (routines: DeclassificationRoutine list) =
    DisclosureTaintConfig.ofLists
        [
            {
                PolicyRef = "sealed"
                Mode = TaintPropagating
                PermitSurfaces = []
                ContributorScope = Some "party-a"
            }
            {
                PolicyRef = "plain-sealed"
                Mode = Plain
                PermitSurfaces = []
                ContributorScope = Some "party-a"
            }
            {
                PolicyRef = "sealed-b"
                Mode = TaintPropagating
                PermitSurfaces = []
                ContributorScope = Some "party-b"
            }
        ]
        routines

let private forecastOp = "derived-op"

/// The version a figure of `forecastOp` is derived at in these cases.
let private figureVersion = "trend@2"

/// The routine for `forecastOp` that `accepting` accepted, narrowed to
/// `versions` of it.
let private routineAt (accepting: string list) (versions: string list) : DeclassificationRoutine = {
    OperationId = forecastOp
    Rationale = "an approved projection"
    AcceptingScopes = accepting
    Versions = versions
}

let private routineFor (accepting: string list) = routineAt accepting []

/// A read of `F` withheld under `policyRef`, with the walk `taint` when one ran.
let private withheldRead (policyRef: string) (taint: TaintOutcome option) : GroundedRead = {
    FactId = "F"
    Metric = "m"
    Verdict = FactNotDisclosable policyRef
    Taint = taint
    ContributorScopes = []
}

let private judgeDerived (config: DisclosureTaintConfig) (policies: string list) (inherited: string list) read =
    DisclosureStages.derivedInput
        config
        (DisclosureTaintConfig.declassifierFor config forecastOp)
        figureVersion
        policies
        (fun () -> TaintLabel.ofPolicyRefs inherited)
        (fun () -> None)
        read

let private sealedIndex =
    DisclosureTaintIndex.ofEntries [
        "R",
        {
            Policies = [ "sealed" ]
            Operations = []
            Versions = []
            Inputs = []
            Produces = []
        }
    ]

let private derivedFigureStageTests =
    testList "a figure derived from facts and never stored" [

        test "a routine the party accepted admits an input withheld by its own taint-propagating policy" {
            let config = sealedCfg [ routineFor [ "party-a" ] ]

            Expect.equal
                (judgeDerived config [ "sealed" ] [ "sealed" ] (withheldRead "sealed" None))
                (DerivedInputVerdict.Declassified {
                    FactId = "F"
                    Metric = "m"
                    Policies = [ "sealed" ]
                    Routine = forecastOp
                    InputWithheld = true
                })
                "cleared, naming the policy and the routine"
        }

        test "an input withheld by inherited taint is admitted on the same rule" {
            let config = sealedCfg [ routineFor [ "party-a" ] ]
            let read = withheldRead "sealed" (Some(outcomeOf [ "sealed" ] [] [ "party-a" ]))

            match judgeDerived config [] [ "sealed" ] read with
            | DerivedInputVerdict.Declassified input -> Expect.equal input.Policies [ "sealed" ] "the inherited policy"
            | other -> failtestf "must be admitted, got %A" other
        }

        test "no routine, a routine the party did not accept, or one that leaves a policy, withholds as before" {
            for config, inherited in
                [
                    sealedCfg [], [ "sealed" ]
                    sealedCfg [ routineFor [ "party-b" ] ], [ "sealed" ]
                    sealedCfg [ routineFor [ "party-a" ] ], [ "sealed"; "sealed-b" ]
                ] do
                Expect.equal
                    (judgeDerived config [ "sealed" ] inherited (withheldRead "sealed" None))
                    (DerivedInputVerdict.Withheld "sealed")
                    "today's ref"
        }

        test "an input withheld for the taint it passes on names the figure's ref; one withheld otherwise its own" {
            let figureRef = DisclosureContributorScope.unsatisfiedRef [ "party-a" ]

            let judge config policies read =
                DisclosureStages.derivedInput
                    config
                    (DisclosureTaintConfig.declassifierFor config forecastOp)
                    figureVersion
                    policies
                    (fun () -> TaintLabel.ofPolicyRefs [ "sealed" ])
                    (fun () -> Some figureRef)
                    read

            let shown = {
                withheldRead "sealed" None with
                    Verdict = FactDisclosable
            }

            for config in [ sealedCfg []; sealedCfg [ routineFor [ "party-b" ] ] ] do
                Expect.equal
                    (judge config [ "sealed" ] (withheldRead "sealed" None))
                    (DerivedInputVerdict.Withheld figureRef)
                    "withheld by its own policy"

                Expect.equal
                    (judge config [ "sealed" ] shown)
                    (DerivedInputVerdict.Withheld figureRef)
                    "shown, tainting"

                for policies, policyRef in [ [], "Internal"; [ "plain-sealed" ], "plain-sealed" ] do
                    Expect.equal
                        (judge config policies (withheldRead policyRef None))
                        (DerivedInputVerdict.Withheld policyRef)
                        (sprintf "%s keeps its own ref" policyRef)
        }

        test "Internal, a Plain or an unregistered policy, a purpose and a budget refusal are never admitted" {
            let config = sealedCfg [ routineFor [ "party-a" ] ]

            for policies, policyRef in
                [
                    [], "Internal"
                    [ "plain-sealed" ], "plain-sealed"
                    [ "unregistered" ], "unregistered"
                    [ "sealed" ], "purpose-unclaimed (allowed: none)"
                    [], DeclassificationBudget.ExhaustedPrefix + forecastOp
                ] do
                Expect.equal
                    (judgeDerived config policies [ "sealed" ] (withheldRead policyRef None))
                    (DerivedInputVerdict.Withheld policyRef)
                    (sprintf "%s stays withheld" policyRef)
        }

        test "a routine narrowed to the figure's version admits; one narrowed to another version withholds" {
            let read = withheldRead "sealed" None

            match
                judgeDerived (sealedCfg [ routineAt [ "party-a" ] [ figureVersion ] ]) [ "sealed" ] [ "sealed" ] read
            with
            | DerivedInputVerdict.Declassified input ->
                Expect.equal input.Policies [ "sealed" ] "admitted at its version"
            | other -> failtestf "must be admitted at the named version, got %A" other

            for versions in [ [ "trend@1" ]; [ "trend@1"; "trend@3" ] ] do
                Expect.equal
                    (judgeDerived (sealedCfg [ routineAt [ "party-a" ] versions ]) [ "sealed" ] [ "sealed" ] read)
                    (DerivedInputVerdict.Withheld "sealed")
                    (sprintf "a routine narrowed to %A clears nothing at %s" versions figureVersion)
        }

        test "at the named version, a party-scoped policy still needs the party's acceptance" {
            Expect.equal
                (judgeDerived
                    (sealedCfg [ routineAt [ "party-b" ] [ figureVersion ] ])
                    [ "sealed" ]
                    [ "sealed" ]
                    (withheldRead "sealed" None))
                (DerivedInputVerdict.Withheld "sealed")
                "the version is necessary, never sufficient"
        }

        test "a disclosed input that taints nothing is disclosable, whatever is declared, and asks no walk" {
            let read = {
                withheldRead "sealed" None with
                    Verdict = FactDisclosable
            }

            for config in [ sealedCfg []; sealedCfg [ routineFor [ "party-a" ] ] ] do
                for policies in [ []; [ "plain-sealed" ]; [ "unregistered" ] ] do
                    Expect.equal
                        (DisclosureStages.derivedInput
                            config
                            (DisclosureTaintConfig.declassifierFor config forecastOp)
                            figureVersion
                            policies
                            (fun () -> failtest "an input that is no taint source and carries no taint asks no walk")
                            (fun () -> failtest "nor the figure's")
                            read)
                        DerivedInputVerdict.Disclosable
                        (sprintf "under %A, as before" policies)
        }

        test "a disclosed taint-propagating input is admitted only through the routine, as the figure inherits it" {
            let read = {
                withheldRead "sealed" None with
                    Verdict = FactDisclosable
            }

            Expect.equal
                (judgeDerived (sealedCfg [ routineFor [ "party-a" ] ]) [ "sealed" ] [ "sealed" ] read)
                (DerivedInputVerdict.Declassified {
                    FactId = "F"
                    Metric = "m"
                    Policies = [ "sealed" ]
                    Routine = forecastOp
                    InputWithheld = false
                })
                "cleared for the figure, and still shown itself"

            for config in
                [
                    sealedCfg []
                    sealedCfg [ routineFor [ "party-b" ] ]
                    sealedCfg [ routineAt [ "party-a" ] [ "trend@1" ] ]
                ] do
                Expect.equal
                    (judgeDerived config [ "sealed" ] [ "sealed" ] read)
                    (DerivedInputVerdict.Withheld "sealed")
                    "no routine, one the party did not accept, or one narrowed to another version: withheld under the policy"

            Expect.equal
                (judgeDerived (sealedCfg [ routineFor [ "party-a" ] ]) [ "sealed" ] [ "sealed"; "sealed-b" ] read)
                (DerivedInputVerdict.Withheld "sealed-b")
                "a policy the routine leaves is the one named"

            Expect.equal
                (judgeDerived (sealedCfg [ routineFor [ "party-a" ] ]) [ "sealed" ] [] read)
                DerivedInputVerdict.Disclosable
                "a source whose node passes nothing on (a declassifier of its own) taints nothing"
        }

        test "the walk decides the figure as a fact computed from the same input by the same operation" {
            let config = sealedCfg [ routineFor [ "party-a" ] ]
            let upstream = DisclosureTaintIndex.upstream sealedIndex

            let plain =
                DisclosureTaint.analyzeDerived config sealedIndex upstream "fig" None [ "R" ]

            Expect.equal plain.InheritedPolicyRefs [ "sealed" ] "by no operation, the figure inherits the policy"
            Expect.isEmpty plain.Crossings "and crosses nothing"

            let declassified =
                DisclosureTaint.analyzeDerived config sealedIndex upstream "fig" (Some(forecastOp, figureVersion)) [
                    "R"
                ]

            Expect.isEmpty declassified.InheritedPolicyRefs "the routine clears it"

            Expect.equal
                declassified.Crossings
                [
                    {
                        DeclassifierFactId = "fig"
                        OperationId = forecastOp
                        OperationVersion = Some figureVersion
                        Rationale = "an approved projection"
                        AcceptedScopes = [ "party-a" ]
                    }
                ]
                "one crossing, naming the figure and the party that accepted it"

            Expect.equal declassified.ContributorScopes [ "party-a" ] "the party contributed"

            let otherVersion =
                DisclosureTaint.analyzeDerived
                    (sealedCfg [ routineAt [ "party-a" ] [ figureVersion ] ])
                    sealedIndex
                    upstream
                    "fig"
                    (Some(forecastOp, "trend@1"))
                    [ "R" ]

            Expect.equal
                otherVersion.InheritedPolicyRefs
                [ "sealed" ]
                "a narrowed routine clears nothing at another version"

            Expect.isEmpty otherVersion.Crossings "and records no crossing"
        }
    ]

/// A tainted lineage (R restricted `licensed`, D derived from it) in a fresh
/// scope over a counting blob store, with the gate over a counting fact store.
let private taintedScope () =
    let blobs = FactStoreTests.CountingBlobStorage(InMemoryBlobStorage())
    let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore
    let inner = BlobFactStore.create blobs events
    let scope = "team-" + Guid.NewGuid().ToString("N")

    assertFact
        inner
        scope
        (draftOf "raw" (Computed("load", "1", "p")) (Series(HostKey "dov-raw", None)) (Restricted "licensed") [])
    |> ignore

    let d =
        assertFact
            inner
            scope
            (draftOf "derived" (Computed("passthrough", "1", "p")) (scalar 42m) Surfaceable [ "dov-raw" ])

    for i in 1..5 do
        assertFact inner scope (draftOf (sprintf "other-%d" i) (HumanAsserted "a") (scalar (decimal i)) Surfaceable [])
        |> ignore

    let counted = QueryCountingStore(inner)
    blobs, counted, events, scope, d

let private scopeLoadTests =
    testList "the taint stage reads an index, not the scope" [

        testCaseAsync "one check with taint composed performs no whole-scope query"
        <| async {
            let _, counted, events, scope, d = taintedScope ()
            let gate = FactDisclosureGate.createWithTaint taintCfg counted events
            let! verdicts = gate.Check(TestScope.resolved scope, "user-1", FactExport, [ d.FactId ])

            Expect.equal (verdicts.TryFind d.FactId) (Some(FactNotDisclosable "licensed")) "the inherited deny stands"
            Expect.equal counted.WholeScopeQueries 0 "the check did not list the scope through the store"
        }

        testCaseAsync "two consecutive checks load the scope zero times, and the second reads no fact at all"
        <| async {
            let blobs, counted, events, scope, d = taintedScope ()
            let gate = FactDisclosureGate.createWithTaint taintCfg counted events
            let! _ = gate.Check(TestScope.resolved scope, "user-1", FactExport, [ d.FactId ])
            blobs.Reset()
            let! verdicts = gate.Check(TestScope.resolved scope, "user-1", FactExport, [ d.FactId ])

            Expect.equal (verdicts.TryFind d.FactId) (Some(FactNotDisclosable "licensed")) "the inherited deny stands"
            Expect.equal counted.WholeScopeQueries 0 "neither check listed the scope through the store"

            // The judged fact's own read, and the index: never the seven
            // facts of the scope.
            Expect.isLessThanOrEqual blobs.Downloads 2 "the second check read the judged fact and the index"
        }

        testCaseAsync "the taint nodes a check reads do not grow with the unrelated facts of the scope"
        <| async {
            let _, listed, events, scope, d = taintedScope ()
            let counted = AncestryReadStore(listed, id)
            let gate = FactDisclosureGate.createWithTaint taintCfg counted events

            let nodesOfOneCheck () = async {
                let before = counted.NodesRead
                let! verdicts = gate.Check(TestScope.resolved scope, "user-1", FactExport, [ d.FactId ])

                Expect.equal
                    (verdicts.TryFind d.FactId)
                    (Some(FactNotDisclosable "licensed"))
                    "the inherited deny stands"

                return counted.NodesRead - before
            }

            let! few = nodesOfOneCheck ()

            for i in 1..20 do
                assertFact
                    counted
                    scope
                    (draftOf (sprintf "unrelated-%d" i) (HumanAsserted "a") (scalar (decimal i)) Surfaceable [])
                |> ignore

            let! many = nodesOfOneCheck ()
            Expect.equal many few "twenty more unrelated facts, and the same nodes read"
            Expect.equal few 2 "the judged fact's node and its producer's"
            Expect.equal listed.IndexReads counted.AncestryReads "and the check made no whole-index read of its own"
        }
    ]

// ── A fact computed from named facts ──────────────────────────────
//
// A derived fact whose evidence names its inputs (`fact:<id>`) carries the
// join of their labels as a computed lineage: a taint-propagating input
// taints it at every door, a routine registered for its own operation clears
// it, and nothing else does.

let private derivedCfg (routines: string list) =
    DisclosureTaintConfig.ofLists
        [
            {
                PolicyRef = "licensed"
                Mode = TaintPropagating
                PermitSurfaces = [ FactRetrieval ]
                ContributorScope = None
            }
            {
                PolicyRef = "licensed-b"
                Mode = TaintPropagating
                PermitSurfaces = [ FactRetrieval ]
                ContributorScope = None
            }
            plainPolicy "plain-hold" [ FactRetrieval ]
        ]
        (routines
         |> List.map (fun operationId -> {
             OperationId = operationId
             Rationale = "an approved derivation"
             AcceptingScopes = []
             Versions = []
         }))

let private derivedMethod =
    Computed(PipelineAssertion.OperationId, "0.42.0", "pipeline-hash")

let private derivedFactTestsOver newStore =
    testList "a fact computed from named facts" [

        test "its label is the join of its inputs' labels, computed rather than inferred" {
            let a =
                mkFact "a" "raw" (Computed("load", "1", "p")) (scalar 5m) (Restricted "licensed") []

            let b =
                mkFact "b" "raw" (Computed("load", "1", "p")) (scalar 6m) (Restricted "licensed-b") []

            let c =
                mkFact "c" "raw" (Computed("load", "1", "p")) (scalar 7m) (Restricted "plain-hold") []

            let d =
                mkFact
                    "d"
                    "total"
                    derivedMethod
                    (scalar 18m)
                    Surfaceable
                    ([ "a"; "b"; "c" ] |> List.map FactInput.ofFactId)

            let outcome =
                DisclosureTaint.analyze (derivedCfg []) (DisclosureTaint.buildGraph [ a; b; c; d ]) "d"

            Expect.equal
                outcome.InheritedLabel
                (TaintLabel.joinAll [
                    TaintLabel.ofPolicyRef "licensed"
                    TaintLabel.ofPolicyRef "licensed-b"
                    TaintLabel.bottom
                ])
                "both taint-propagating inputs reach it; the plain one does not"

            Expect.equal outcome.InheritedPolicyRef (Some "licensed") "the nearest input names the deny"
            Expect.isEmpty outcome.Findings "the lineage was computed, so nothing was inferred"
        }

        test "over clean inputs it carries nothing" {
            let a = mkFact "a" "raw" (Computed("load", "1", "p")) (scalar 5m) Surfaceable []

            let d =
                mkFact "d" "total" derivedMethod (scalar 5m) Surfaceable [ FactInput.ofFactId "a" ]

            let outcome =
                DisclosureTaint.analyze (derivedCfg []) (DisclosureTaint.buildGraph [ a; d ]) "d"

            Expect.equal outcome.InheritedLabel TaintLabel.bottom "clean"
            Expect.isEmpty outcome.Findings "and computed"
        }

        testCaseAsync "it is barred at every door its restricted input is, and only its own routine clears it"
        <| async {
            let store, events = newStore ()
            let scope = "team-" + Guid.NewGuid().ToString("N")

            let input =
                assertFact
                    store
                    scope
                    (draftOf "raw" (Computed("load", "1", "p")) (scalar 5m) (Restricted "licensed") [])

            let derived =
                assertFact
                    store
                    scope
                    (draftOf "total" derivedMethod (scalar 5m) Surfaceable [ FactInput.ofFactId input.FactId ])

            let verdictsUnder (config: DisclosureTaintConfig) (factId: string) = async {
                let gate = FactDisclosureGate.createWithTaint config store events

                let! verdicts =
                    everySurface
                    |> List.map (fun surface -> async {
                        let! v = gate.Check(TestScope.resolved scope, "user-1", surface, [ factId ])
                        return surface, v.TryFind factId
                    })
                    |> Async.Sequential

                return List.ofArray verdicts
            }

            let! inputVerdicts = verdictsUnder (derivedCfg []) input.FactId
            let! untouched = verdictsUnder (derivedCfg []) derived.FactId

            for (surface, verdict) in inputVerdicts do
                if verdict <> Some FactDisclosable then
                    Expect.equal
                        (untouched |> List.find (fst >> (=) surface) |> snd)
                        (Some(FactNotDisclosable "licensed"))
                        (sprintf "barred at %A, where its input is" surface)

            Expect.isTrue
                (untouched |> List.forall (snd >> (=) (Some(FactNotDisclosable "licensed"))))
                "and at every other door: taint denies wherever it reaches"

            let! otherRoutine = verdictsUnder (derivedCfg [ "aggregate-over-k" ]) derived.FactId

            Expect.isTrue
                (otherRoutine |> List.forall (snd >> (=) (Some(FactNotDisclosable "licensed"))))
                "a routine for another operation clears nothing"

            let! ownRoutine = verdictsUnder (derivedCfg [ PipelineAssertion.OperationId ]) derived.FactId

            Expect.isTrue
                (ownRoutine |> List.forall (snd >> (=) (Some FactDisclosable)))
                (sprintf "the routine for its own operation clears it: %A" ownRoutine)
        }
    ]

module private ReachFixtures =
    open Microsoft.Extensions.DependencyInjection
    open ToolUp.Platform.AI
    open ToolUp.Platform.Providers
    open ToolUp.AI
    open ToolUp.AI.AICompose
    open ToolUp.Facts.Presentation

    let factory =
        { new IAIProviderFactory with
            member _.Available = []
            member _.PlatformDescriptors = []
            member _.PlatformDescriptor = None
            member _.Resolve _ = async { return Error NoProviderConfigured }
            member _.TryResolveByLabel(_, _) = async { return Error NoProviderConfigured }
            member _.BuildPlatform(_, _, _) = None
        }

    let profile =
        { new IProviderProfile with
            member _.Get _ = async { return None }
            member _.Set(_, _) = async { return Ok() }
            member _.Clear _ = async { return () }
            member _.ResolveEntry(_, _, _) = async { return None }
            member _.SetEntryHealth(_, _, _) = async { return Ok() }
        }

    let allSurfacesPlain =
        DisclosureTaintConfig.ofLists [ plainPolicy "trade-figures" DisclosureTaintConfig.allSurfaces ] []

    /// The surfaces the composed render tools and page requests ask at.
    let composedOnly =
        DisclosureTaintConfig.ofLists [ plainPolicy "trade-figures" [ FactToolResult; FactBrowse ] ] []

    let narrowed =
        DisclosureTaintConfig.ofLists [ plainPolicy "trade-figures" [ FactRetrieval ] ] []

    let tainting =
        DisclosureTaintConfig.ofLists [
            {
                plainPolicy "trade-figures" DisclosureTaintConfig.allSurfaces with
                    Mode = TaintPropagating
            }
        ] []

    /// The reach guard's verdict for a fact-tier deployment over `config`,
    /// requiring authentication or not, with the render tools composed or not.
    let verdict (config: DisclosureTaintConfig) (auth: bool) (renderTools: bool) : ConfigValidation.ValidationResult =
        let app: ServerApp =
            {
                ServerApp.empty with
                    Config = {
                        ServerConfig.defaults with
                            Surfaces = [
                                (if auth then
                                     SurfaceProfile.individual
                                 else
                                     SurfaceProfile.anonymous)
                            ]
                            Stores = {
                                ServerConfig.defaults.Stores with
                                    FactStore = FeatureMode.Enabled
                            }
                    }
            }
            |> FactsCompose.withOptions FactsComposeOptions.defaults

        let app =
            if renderTools then
                fst (PresentationCompose.withRenderTools (app, AIOptions.create factory profile))
            else
                app

        let services = ServiceCollection() :> IServiceCollection
        services.AddSingleton<DisclosureTaintConfig>(config) |> ignore

        let services =
            match ServerApp.serviceConfig app with
            | Some configure -> configure services
            | None -> services

        services
        |> Seq.choose (fun d ->
            match d.ImplementationInstance with
            | :? ConfigValidation.IConfigValidator as v when v.Name = "fact-disclosure-reach" -> Some v
            | _ -> None)
        |> Seq.exactlyOne
        |> fun v -> v.Validate() |> Async.RunSynchronously

    let withAccept (value: string option) (body: unit -> unit) =
        let name = ConfigKeys.Names.acceptPlainDisclosure
        let prior = Environment.GetEnvironmentVariable name

        try
            Environment.SetEnvironmentVariable(name, Option.toObj value)
            body ()
        finally
            Environment.SetEnvironmentVariable(name, prior)

let private reachTests =
    let isWarning =
        function
        | ConfigValidation.ValidationResult.Warning m ->
            m.Contains "FACTS-DISCLOSURE-CANNOT-TAINT" && m.Contains "trade-figures"
        | _ -> false

    testList "Phase 1252 a configuration that cannot withhold is named when withholding surfaces are composed" [
        test "withholdingReach reads the config as a value" {
            let reach = DisclosureTaintConfig.withholdingReach
            Expect.equal (reach DisclosureTaintConfig.empty) Unregistered "nothing registered denies by default"
            Expect.equal (reach ReachFixtures.allSurfacesPlain) CannotWithhold "all Plain, every surface"

            match reach ReachFixtures.narrowed with
            | CanWithhold([], [ "trade-figures", denied ]) ->
                Expect.isFalse (List.contains FactRetrieval denied) "the permitted surface is not a denial"
                Expect.isTrue (List.contains FactExport denied) "an unpermitted one is"
            | other -> failtestf "expected a denial, got %A" other

            match reach ReachFixtures.tainting with
            | CanWithhold([ "trade-figures" ], []) -> ()
            | other -> failtestf "expected a taint source, got %A" other
        }

        test "allSurfaces names every case of the union" {
            let cases =
                Microsoft.FSharp.Reflection.FSharpType.GetUnionCases typeof<FactEgressSurface>

            Expect.equal DisclosureTaintConfig.allSurfaces.Length cases.Length "one entry per case"
        }

        test "the all-Plain configuration with render tools composed reports" {
            ReachFixtures.withAccept None (fun () ->
                Expect.isTrue
                    (isWarning (ReachFixtures.verdict ReachFixtures.allSurfacesPlain true true))
                    "warning under auth"

                Expect.isTrue
                    (isWarning (ReachFixtures.verdict ReachFixtures.composedOnly true true))
                    "permits the composed surface")
        }

        test "under header auth it is Info: logged, never a Warning" {
            ReachFixtures.withAccept None (fun () ->
                Expect.equal
                    (ReachFixtures.verdict ReachFixtures.allSurfacesPlain false true)
                    ConfigValidation.ValidationResult.Ok
                    "no warning")
        }

        test "the same configuration without the surfaces is silent" {
            ReachFixtures.withAccept None (fun () ->
                Expect.equal
                    (ReachFixtures.verdict ReachFixtures.allSurfacesPlain true false)
                    ConfigValidation.ValidationResult.Ok
                    "nothing composed, nothing to say")
        }

        test "a policy that denies a composed surface, or taints, is silent" {
            ReachFixtures.withAccept None (fun () ->
                for config in [ ReachFixtures.narrowed; ReachFixtures.tainting; DisclosureTaintConfig.empty ] do
                    Expect.equal
                        (ReachFixtures.verdict config true true)
                        ConfigValidation.ValidationResult.Ok
                        "withholding is reachable")
        }

        test "TOOLUP_ACCEPT_PLAIN_DISCLOSURE silences it" {
            ReachFixtures.withAccept (Some "1") (fun () ->
                Expect.equal
                    (ReachFixtures.verdict ReachFixtures.allSurfacesPlain true true)
                    ConfigValidation.ValidationResult.Ok
                    "accepted")
        }
    ]

let private narrowingTestsOver newStore =
    testList "a routine narrowed to versions of its operation" [

        test "a routine narrowed to one version clears a figure of that version and not one of another version" {
            let config = taintCfgAt [ "trend@1" ]
            let named = DisclosureTaint.analyze config twoVersions "A1"
            let other = DisclosureTaint.analyze config twoVersions "A2"

            Expect.equal named.InheritedPolicyRef None "the named version clears"

            Expect.equal
                (named.Crossings |> List.map (fun c -> c.DeclassifierFactId, c.OperationVersion))
                [ "A1", Some "trend@1" ]
                "and its crossing names the version that crossed"

            Expect.equal
                other.InheritedPolicyRef
                (Some "licensed")
                "another version of the same operation clears nothing"

            Expect.isEmpty other.Crossings "and a crossing that clears nothing is not recorded as one"
        }

        test "a routine that names no version clears every version, as before" {
            for target in [ "A1"; "A2" ] do
                let outcome = DisclosureTaint.analyze taintCfg twoVersions target
                Expect.equal outcome.InheritedPolicyRef None (sprintf "%s is cleared" target)
                Expect.equal outcome.Crossings.Length 1 (sprintf "and %s's crossing is recorded" target)
        }

        test "a routine naming several versions clears at each of them" {
            let config = taintCfgAt [ "trend@1"; "trend@2" ]

            for target in [ "A1"; "A2" ] do
                Expect.equal
                    (DisclosureTaint.analyze config twoVersions target).InheritedPolicyRef
                    None
                    (sprintf "%s is cleared" target)
        }

        test "the predicate decides the version and the party together, and an unknown version only when none is named" {
            let config =
                DisclosureTaintConfig.ofLists [
                    {
                        PolicyRef = "a-licensed"
                        Mode = TaintPropagating
                        PermitSurfaces = []
                        ContributorScope = Some "party-a"
                    }
                ] []

            let routine accepting versions = {
                OperationId = "op"
                Rationale = "r"
                AcceptingScopes = accepting
                Versions = versions
            }

            for accepting, versions, crossed, policyRef, expected in
                [
                    [ "party-a" ], [], None, "a-licensed", true
                    [ "party-a" ], [], Some "v9", "a-licensed", true
                    [ "party-a" ], [ "v1" ], Some "v1", "a-licensed", true
                    [ "party-a" ], [ "v1" ], Some "v2", "a-licensed", false
                    [ "party-a" ], [ "v1" ], None, "a-licensed", false
                    [], [ "v1" ], Some "v1", "a-licensed", false
                    [], [ "v1" ], Some "v1", "unscoped", true
                    [], [ "v1" ], Some "v2", "unscoped", false
                ] do
                Expect.equal
                    (DisclosureTaintConfig.routineClears config (routine accepting versions) crossed policyRef)
                    expected
                    (sprintf "accepting %A, versions %A, crossed %A, %s" accepting versions crossed policyRef)
        }

        test "the computed-label operator reads the same predicate" {
            let label = TaintLabel.ofPolicyRef "licensed"
            let routine = (taintCfgAt [ "trend@1" ]).Declassifiers["aggregate-over-k"]

            Expect.isTrue
                (TaintLabel.isBottom (AssemblyTaint.declassify taintCfg routine (Some "trend@1") label))
                "cleared at the named version"

            Expect.equal
                (AssemblyTaint.declassify taintCfg routine (Some "trend@2") label)
                label
                "and left whole at another"
        }

        testCaseAsync
            "on the real gate: the named version discloses with the version on its audit row, another is denied"
        <| async {
            let store, events = newStore ()
            let scope = "team-" + Guid.NewGuid().ToString("N")

            let gate =
                FactDisclosureGate.createWithTaint (taintCfgAt [ "trend@1" ]) store events

            assertFact
                store
                scope
                (draftOf "raw" (Computed("load", "1", "p")) (Series(HostKey "dov-raw", None)) (Restricted "licensed") [])
            |> ignore

            let at (version: string) =
                assertFact
                    store
                    scope
                    (draftOf "index" (Computed("aggregate-over-k", version, "p")) (scalar 7m) Surfaceable [ "dov-raw" ])

            let named = at "trend@1"
            let other = at "trend@2"

            let! verdicts = gate.Check(TestScope.resolved scope, "user-1", FactExport, [ named.FactId; other.FactId ])

            Expect.equal (verdicts.TryFind named.FactId) (Some FactDisclosable) "the named version discloses"

            Expect.equal
                (verdicts.TryFind other.FactId)
                (Some(FactNotDisclosable "licensed"))
                "another version of the operation is denied under the inherited policy"

            let! rows = events.ReadBySource(scope, FactEvents.SourceModule)

            let declassifieds =
                rows |> List.filter (fun e -> e.EventType = DisclosureEvents.DeclassifiedType)

            Expect.equal declassifieds.Length 1 "one crossing is audited"
            Expect.stringContains declassifieds.Head.Payload named.FactId "naming the disclosed fact"
            Expect.stringContains declassifieds.Head.Payload "trend@1" "and the version that crossed"
        }
    ]

// ── A figure over an input its surface permits ────────────────────
//
// A taint-propagating policy taints whatever is derived from a fact classified
// under it, whatever surfaces it permits that fact at. A figure the server
// derives and never stores is decided as the same figure stored as a
// `Computed` fact of the same operation and version: the differential below
// releases both over one store, at a surface the policies permit, and compares
// the verdict and every crossing and access row written about the figure.
// Configurations that cannot taint decide every figure as the id form does.

let private figureId = "fcst:figure/1"
let private figureSurface = FactToolResult

let private permitting (policyRef: string) (party: string option) : DisclosurePolicy = {
    PolicyRef = policyRef
    Mode = TaintPropagating
    PermitSurfaces = [ figureSurface ]
    ContributorScope = party
}

let private budgetNow = DateTimeOffset(2026, 7, 2, 0, 0, 0, TimeSpan.Zero)

let private budgetsOf (declared: DeclassificationBudget list) (ledger: IPrivacyBudgetLedger) =
    match declared with
    | [] -> None
    | _ ->
        Some(
            DeclassificationBudgetConfig.create ledger declared
            |> DeclassificationBudgetConfig.withClock (fun () -> budgetNow)
        )

/// The figure released as a forecast door releases it: its inputs judged
/// (`DerivedFigure.judgeAt`), then its release recorded (`DerivedFigure.record`).
/// `Ok` lists the inputs a routine admitted.
let private releaseFigure (gate: IFactDisclosureGate) (scope: ResolvedScope) (inputs: string list) = async {
    match! DerivedFigure.judgeAt gate scope "user-1" [ figureSurface ] forecastOp figureVersion inputs with
    | Error refusal -> return Error refusal
    | Ok admitted ->
        match! DerivedFigure.record gate scope "user-1" forecastOp figureVersion figureId "figure" admitted with
        | Ok() -> return Ok(DerivedFigure.declassified admitted)
        | Error(input, policyRef) -> return Error(input.FactId, policyRef)
}

/// What a refused figure's denial row names in place of a fact id.
let private refusedSubject = DisclosureStages.refusedFigure forecastOp figureVersion

/// The rows among `rows` written about one of `subjects`, denial rows
/// included, with the subject's id replaced and a denial's metric masked so a
/// figure's rows and a stored fact's compare, in a stable order (the gate
/// writes one check's rows concurrently). A refused figure is never computed,
/// so its denial names no metric; the stored fact's names its own.
let private rowsAbout (subjects: string list) (rows: (string * string) list) =
    rows
    |> List.choose (fun (eventType, payload) ->
        let node = Text.Json.Nodes.JsonNode.Parse payload
        let subject = node["FactId"].GetValue<string>()

        if List.contains subject subjects then
            if eventType = DisclosureEvents.DeniedType then
                node["Metric"] <- Text.Json.Nodes.JsonValue.Create "<metric>"

            Some(eventType, node.ToJsonString().Replace(subject, "<subject>"))
        else
            None)
    |> List.sort

type private Differential = {
    /// Each forecast release: the inputs a routine admitted, or the input and
    /// ref it was refused on.
    Figure: Result<DeclassifiedInput list, string * string> list
    FigureRows: (string * string) list
    /// Each stored fact's check, at the same surface, in the same order.
    Stored: FactDisclosureVerdict list
    StoredRows: (string * string) list
    /// The count of crossings each path committed against `party`'s budget.
    FigureSpent: decimal
    StoredSpent: decimal
}

/// One fixture released `releases` times as a forecast over `inputs` (metric,
/// classification) and as the same figure stored as a `Computed` fact, each
/// through its own gate and budget ledger over one store.
let private differentialOver
    (newStore: unit -> IFactStore * IEventStore)
    (config: DisclosureTaintConfig)
    (budgets: DeclassificationBudget list)
    (party: string)
    (inputs: (string * Disclosure) list)
    (releases: int)
    =
    async {
        let store, events = newStore ()
        let scope = "team-" + Guid.NewGuid().ToString("N")
        let resolved = TestScope.resolved scope

        let ids = [
            for metric, disclosure in inputs ->
                (assertFact store scope (draftOf metric (Computed("load", "1", "p")) (scalar 5m) disclosure [])).FactId
        ]

        let spentIn (ledger: IPrivacyBudgetLedger) = async {
            match budgets with
            | [] -> return 0m
            | budget :: _ ->
                let! remaining = ledger.RemainingBudget(DeclassificationBudget.scopeFor budget party budgetNow, 100m)

                return remaining.EpsilonCommitted
        }

        let figureLedger =
            InMemoryPrivacyBudgetLedger(fun () -> budgetNow) :> IPrivacyBudgetLedger

        let figureGate =
            FactDisclosureGate.createConfiguredWithBudgets
                (Some config)
                None
                (budgetsOf budgets figureLedger)
                store
                events

        let! figure =
            [ for _ in 1..releases -> releaseFigure figureGate resolved ids ]
            |> Async.Sequential

        let stored =
            assertFact
                store
                scope
                (draftOf
                    "figure"
                    (Computed(forecastOp, figureVersion, "p"))
                    (scalar 5m)
                    Surfaceable
                    (ids |> List.map FactInput.ofFactId))

        let storedLedger =
            InMemoryPrivacyBudgetLedger(fun () -> budgetNow) :> IPrivacyBudgetLedger

        let storedGate =
            FactDisclosureGate.createConfiguredWithBudgets
                (Some config)
                None
                (budgetsOf budgets storedLedger)
                store
                events

        let! storedVerdicts =
            [
                for _ in 1..releases ->
                    async {
                        let! verdicts = storedGate.Check(resolved, "user-1", figureSurface, [ stored.FactId ])
                        return FactDisclosureGate.verdictFor verdicts stored.FactId
                    }
            ]
            |> Async.Sequential

        let! rows = auditRows events scope
        let! figureSpent = spentIn figureLedger
        let! storedSpent = spentIn storedLedger

        return {
            Figure = List.ofArray figure
            FigureRows = rowsAbout [ figureId; refusedSubject ] rows
            Stored = List.ofArray storedVerdicts
            StoredRows = rowsAbout [ stored.FactId ] rows
            FigureSpent = figureSpent
            StoredSpent = storedSpent
        }
    }

/// The forecast and the stored fact agree on every release's verdict and the
/// ref a refusal names, on every denial, crossing and access row, and on what
/// they charged.
let private agrees (what: string) (d: Differential) =
    Expect.equal
        (d.Figure
         |> List.map (function
             | Ok _ -> None
             | Error(_, policyRef) -> Some policyRef))
        (d.Stored
         |> List.map (function
             | FactDisclosable -> None
             | FactNotDisclosable policyRef -> Some policyRef))
        (sprintf "%s: the forecast is admitted where the stored fact discloses, and refused under its ref" what)

    Expect.equal d.FigureRows d.StoredRows (sprintf "%s: the same denial, crossing and access rows" what)
    Expect.equal d.FigureSpent d.StoredSpent (sprintf "%s: the same charge against the budget" what)

let private idFormOf (gate: IFactDisclosureGate) : IFactDisclosureGate =
    { new IFactDisclosureGate with
        member _.Check(scope, principal, surface, factIds) =
            gate.Check(scope, principal, surface, factIds)
    }

let private permittedInputTestsOver newStore =
    let differential = differentialOver newStore

    testList "a figure over an input its surface permits" [

        testCaseAsync
            "a configuration that cannot taint decides every figure, and writes every row, as the id form does"
        <| async {
            for config in
                [
                    DisclosureTaintConfig.empty
                    DisclosureTaintConfig.ofLists [
                        plainPolicy "plain-shown" [ FactToolResult; FactRetrieval ]
                        plainPolicy "plain-held" [ FactRetrieval ]
                    ] []
                ] do
                let blobs = FactStoreTests.CountingBlobStorage(InMemoryBlobStorage())
                let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore
                let counted = QueryCountingStore(BlobFactStore.create blobs events)
                let store = counted :> IFactStore
                let scope = "team-" + Guid.NewGuid().ToString("N")
                let resolved = TestScope.resolved scope

                let ids = [
                    for metric, disclosure in
                        [
                            "open", Surfaceable
                            "internal", Disclosure.Internal
                            "shown", Restricted "plain-shown"
                            "held", Restricted "plain-held"
                            "unknown", Restricted "unregistered"
                        ] ->
                        (assertFact store scope (draftOf metric (Computed("load", "1", "p")) (scalar 5m) disclosure []))
                            .FactId
                ]

                let platform = FactDisclosureGate.createWithTaint config store events

                // Every input alone, then all of them, at every surface.
                let asked = [
                    for surface in everySurface do
                        for inputs in ([ ids ] @ (ids |> List.map List.singleton)) -> surface, inputs
                ]

                // Each asked figure released through `release`, with the rows
                // the pass wrote, as a multiset: the store does not read them
                // back in the order they were written.
                let pass (release: FactEgressSurface -> string list -> Async<Result<_, string * string>>) = async {
                    let! before = auditRows events scope

                    let! answers =
                        asked
                        |> List.map (fun (surface, inputs) -> release surface inputs)
                        |> Async.Sequential

                    let! after = auditRows events scope

                    let written =
                        before
                        |> List.fold
                            (fun (rest: (string * string) list) row ->
                                match List.tryFindIndex ((=) row) rest with
                                | Some k -> List.removeAt k rest
                                | None -> rest)
                            after

                    return List.ofArray answers, List.sort written
                }

                let! viaEntry =
                    pass (fun surface inputs -> async {
                        match!
                            DerivedFigure.judgeAt
                                platform
                                resolved
                                "user-1"
                                [ surface ]
                                forecastOp
                                figureVersion
                                inputs
                        with
                        | Error refusal -> return Error refusal
                        | Ok admitted ->
                            let! recorded =
                                DerivedFigure.record
                                    platform
                                    resolved
                                    "user-1"
                                    forecastOp
                                    figureVersion
                                    figureId
                                    "figure"
                                    admitted

                            return Ok(admitted, Result.isOk recorded)
                    })

                // The gate's own id form: admitted where it discloses every
                // input, else refused on the first it withholds.
                let! viaIdForm =
                    pass (fun surface inputs -> async {
                        let! verdicts = platform.Check(resolved, "user-1", surface, inputs)

                        return
                            match
                                inputs
                                |> List.tryPick (fun factId ->
                                    match FactDisclosureGate.verdictFor verdicts factId with
                                    | FactNotDisclosable policyRef -> Some(factId, policyRef)
                                    | FactDisclosable -> None)
                            with
                            | Some refusal -> Error refusal
                            | None -> Ok([], true)
                    })

                Expect.equal (fst viaEntry) (fst viaIdForm) "every figure decided as the id form decides it"
                Expect.equal (snd viaEntry) (snd viaIdForm) "and every audit row written as it writes them"

                Expect.isTrue
                    (fst viaEntry |> List.forall (Result.forall (fst >> List.isEmpty)))
                    "nothing is admitted through a routine"

                Expect.equal counted.IndexReads 0 "the taint index is never read"
                Expect.equal counted.WholeScopeQueries 0 "nor the scope listed"
        }

        testCaseAsync "a decorator that hides the derived-figure entry never admits a figure the entry refuses"
        <| async {
            let store, events = newStore ()
            let scope = "team-" + Guid.NewGuid().ToString("N")
            let resolved = TestScope.resolved scope

            let input (metric: string) (disclosure: Disclosure) =
                (assertFact store scope (draftOf metric (Computed("load", "1", "p")) (scalar 5m) disclosure [])).FactId

            let permitted = input "raw" (Restricted "licensed")
            let untainted = input "open" Surfaceable
            let internal' = input "internal" Disclosure.Internal

            let platform =
                FactDisclosureGate.createWithTaint
                    (DisclosureTaintConfig.ofLists [ permitting "licensed" None ] [])
                    store
                    events

            let! viaEntry = releaseFigure platform resolved [ permitted ]

            Expect.equal
                viaEntry
                (Error(permitted, "licensed"))
                "the entry refuses: the figure would inherit the policy"

            let decorator = idFormOf platform

            for inputs, expected in
                [
                    [ permitted ], Error(permitted, DerivedFigure.UnjudgedRef)
                    [ untainted ], Error(untainted, DerivedFigure.UnjudgedRef)
                    [ internal'; untainted ], Error(internal', "Internal")
                ] do
                let! viaDecorator = releaseFigure decorator resolved inputs

                Expect.equal
                    viaDecorator
                    expected
                    "an input the decorator discloses is unjudged, one it withholds keeps its own ref"
        }

        testCaseAsync
            "taint: with no routine the forecast refuses as the stored fact is denied; with one both cross once"
        <| async {
            for routines in [ []; [ routineFor [] ] ] do
                let config = DisclosureTaintConfig.ofLists [ permitting "licensed" None ] routines
                let! d = differential config [] "" [ "raw", Restricted "licensed" ] 1
                agrees (sprintf "routines %A" routines) d

                match routines, d.Figure with
                | [], [ Error(_, policyRef) ] ->
                    Expect.equal policyRef "licensed" "the refusal names the policy"

                    Expect.equal
                        (d.FigureRows |> List.map fst)
                        [ DisclosureEvents.DeniedType ]
                        "one denial, about the figure"
                | [], other -> failtestf "must refuse, got %A" other
                | _, [ Ok [ input ] ] ->
                    Expect.equal
                        (input.Policies, input.InputWithheld)
                        ([ "licensed" ], false)
                        "cleared for the figure, and shown itself"

                    Expect.equal
                        (d.FigureRows |> List.map fst)
                        [ DisclosureEvents.DeclassifiedType ]
                        "one crossing, audited"
                | _, other -> failtestf "must be admitted, got %A" other
        }

        testCaseAsync "a Plain policy and an untainted input decide as before: admitted, crossing nothing"
        <| async {
            let config =
                DisclosureTaintConfig.ofLists [ plainPolicy "plain-shown" [ figureSurface ] ] [ routineFor [] ]

            let! d = differential config [] "" [ "plain", Restricted "plain-shown"; "open", Surfaceable ] 1

            agrees "plain and untainted" d
            Expect.equal d.Figure [ Ok [] ] "admitted, through no routine"
            Expect.isEmpty d.FigureRows "with no row about the figure"
        }

        testCaseAsync "multi-party: every contributing party must accept the routine, and its acceptance is audited"
        <| async {
            for accepting in [ [ "party-a" ]; [ "party-a"; "party-b" ] ] do
                let config =
                    DisclosureTaintConfig.ofLists [
                        permitting "a-terms" (Some "party-a")
                        permitting "b-terms" (Some "party-b")
                    ] [ routineFor accepting ]

                let! d = differential config [] "" [ "a", Restricted "a-terms"; "b", Restricted "b-terms" ] 1

                agrees (sprintf "accepted by %A" accepting) d

                match accepting, d.Figure with
                | [ _ ], [ Error(_, policyRef) ] ->
                    Expect.equal
                        policyRef
                        (DisclosureContributorScope.unsatisfiedRef [ "party-b" ])
                        "the party that did not accept is the one named"
                | [ _ ], other -> failtestf "must refuse, got %A" other
                | _, [ Ok _ ] ->
                    Expect.equal
                        (d.FigureRows |> List.map fst |> List.sort)
                        ([ DisclosureEvents.DeclassifiedType; DisclosureEvents.AccessedType ]
                         |> List.sort)
                        "the crossing, and both parties' data leaving"
                | _, other -> failtestf "must be admitted, got %A" other
        }

        testCaseAsync
            "a party's input, shown or withheld, that no routine its party accepted clears is refused naming the party"
        <| async {
            let! cases =
                [
                    for permits in [ [ figureSurface ]; [] ] do
                        for routines in [ []; [ routineFor [ "party-b" ] ] ] ->
                            async {
                                let config =
                                    DisclosureTaintConfig.ofLists
                                        [
                                            {
                                                permitting "a-terms" (Some "party-a") with
                                                    PermitSurfaces = permits
                                            }
                                        ]
                                        routines

                                let! d = differential config [] "" [ "a", Restricted "a-terms" ] 1
                                return sprintf "permits %A, routines %A" permits routines, d
                            }
                ]
                |> Async.Sequential

            let named =
                cases
                |> Array.map (fun (what, d) ->
                    what,
                    d.Figure
                    |> List.map (function
                        | Error(_, policyRef) -> Some policyRef
                        | Ok _ -> None))
                |> List.ofArray

            Expect.equal
                named
                (cases
                 |> Array.map (fun (what, _) -> what, [ Some(DisclosureContributorScope.unsatisfiedRef [ "party-a" ]) ])
                 |> List.ofArray)
                "every case is refused naming the party that did not accept"

            for what, d in cases do
                agrees what d

                Expect.equal
                    (d.FigureRows |> List.map fst)
                    [ DisclosureEvents.DeniedType ]
                    (sprintf "%s: one denial about the figure" what)
        }

        testCaseAsync "a routine narrowed to the figure's version admits; one narrowed to another withholds"
        <| async {
            for versions, admitted in [ [ figureVersion ], true; [ "trend@1" ], false ] do
                let config =
                    DisclosureTaintConfig.ofLists [ permitting "licensed" None ] [ routineAt [] versions ]

                let! d = differential config [] "" [ "raw", Restricted "licensed" ] 1
                agrees (sprintf "narrowed to %A" versions) d
                Expect.equal (d.Figure |> List.forall Result.isOk) admitted (sprintf "narrowed to %A" versions)
        }

        testCaseAsync "beside a withheld input a routine clears, the permitted one is judged too"
        <| async {
            let config =
                DisclosureTaintConfig.ofLists [
                    permitting "licensed" None
                    {
                        permitting "sealed-terms" None with
                            PermitSurfaces = []
                    }
                ] [ routineFor [] ]

            let! d = differential config [] "" [ "sealed", Restricted "sealed-terms"; "raw", Restricted "licensed" ] 1

            agrees "withheld and permitted" d

            match d.Figure with
            | [ Ok admitted ] ->
                Expect.equal
                    (admitted |> List.map (fun i -> i.Metric, i.Policies, i.InputWithheld))
                    [ "sealed", [ "sealed-terms" ], true; "raw", [ "licensed" ], false ]
                    "both inputs are cleared for the figure, and only the withheld one is withheld itself"
            | other -> failtestf "must be admitted, got %A" other
        }

        testCaseAsync "a budget charges the forecast as it charges the stored fact, and refuses it when spent"
        <| async {
            let config =
                DisclosureTaintConfig.ofLists [ permitting "a-terms" (Some "party-a") ] [ routineFor [ "party-a" ] ]

            let! d =
                differential
                    config
                    [ DeclassificationBudget.countedCrossings forecastOp 2 ]
                    "party-a"
                    [ "a", Restricted "a-terms" ]
                    3

            agrees "a ceiling of two" d
            Expect.equal (d.Figure |> List.map Result.isOk) [ true; true; false ] "two releases, then refused"
            Expect.equal d.FigureSpent 2m "two crossings committed"

            match List.last d.Figure with
            | Error(_, policyRef) ->
                Expect.equal
                    policyRef
                    (DeclassificationBudget.ExhaustedPrefix + forecastOp)
                    "the refusal names the spent budget"
            | Ok _ -> failtest "the third release must be refused"
        }

        testCaseAsync "a refusal names the policy and carries no input value"
        <| async {
            let store, events = newStore ()
            let scope = "team-" + Guid.NewGuid().ToString("N")

            let input =
                assertFact
                    store
                    scope
                    (draftOf "raw" (Computed("load", "1", "p")) (scalar 7.391m) (Restricted "licensed") [])

            let gate =
                FactDisclosureGate.createWithTaint
                    (DisclosureTaintConfig.ofLists [ permitting "licensed" None ] [])
                    store
                    events

            match! releaseFigure gate (TestScope.resolved scope) [ input.FactId ] with
            | Error(factId, policyRef) ->
                Expect.equal factId input.FactId "naming the input"
                Expect.equal policyRef "licensed" "and the policy"
                Expect.isFalse (policyRef.Contains "7.391") "and no value"
            | Ok _ -> failtest "must refuse"

            let! rows = auditRows events scope

            for _, payload in rows do
                Expect.isFalse (payload.Contains "7.391") "no audit row carries the value"
        }
    ]

// ── A population judged, and nothing written for it ──────────────

module Delegated = ToolUp.Platform.Tests.InProcess.DelegateFactHarness

/// The population read of the delegated `revenue` table, as every population
/// door makes it: the gate asked in its id form, at the tool-result surface.
let private judgePopulation
    (gate: IFactDisclosureGate)
    (store: IFactStore)
    (scope: ResolvedScope)
    (query: PopulationQuery)
    =
    JudgedPopulation.read
        store
        (fun facts -> gate.Check(scope, "reader", FactToolResult, facts |> List.map _.FactId))
        scope
        query
    |> Async.RunSynchronously

/// The same read as the browse makes it: the gate's held form, over the facts
/// the read handed back.
let private judgeHeldPopulation
    (gate: IFactDisclosureGate)
    (store: IFactStore)
    (scope: ResolvedScope)
    (query: PopulationQuery)
    =
    JudgedPopulation.read
        store
        (fun facts ->
            (FactDisclosureGate.held gate).CheckHeld(scope, "reader", FactBrowse, facts |> List.map _.FactId, facts))
        scope
        query
    |> Async.RunSynchronously

let private revenueTop (k: int) : PopulationQuery = {
    PopulationQuery.create (MetricRef "revenue") "products" with
        TopK = k
        Ordering = Descending
}

let private overHundred (query: PopulationQuery) : PopulationQuery = {
    query with
        Threshold = Some(AtLeast 100m)
}

/// Ten values, 91 to 100, in a delegated table nothing has quoted: the fact
/// tier holds the records its commits leave, and no cell.
let private unquotedWorld (history: ToolUp.Platform.Grounding.FactTableHistoryMode) (inputs: string list) =
    let w = Delegated.delegatedWorldWith history true

    let options =
        match inputs with
        | [] -> FactTableRunOptions.none
        | _ -> FactTableRunOptions.none |> FactTableRunOptions.withInputs inputs

    let run (raise: decimal) =
        let written = async {
            match! w.Writer.OpenRun(w.Scope, "sku-sales", options = options) with
            | Error e -> return Error e
            | Ok opened ->
                let rows = [ for i in 1..10 -> Delegated.row "acme" $"sku-{i}" (decimal (90 + i) + raise) ]

                match! w.Writer.WriteRows(w.Scope, opened.RunId, rows) with
                | Error e -> return Error e
                | Ok _ -> return! w.Writer.Commit(w.Scope, opened.RunId)
        }

        match Async.RunSynchronously written with
        | Ok committed -> committed
        | Error e -> failtestf "run: %s" (FactTableWriteError.describe e)

    w, run

/// What a judged population reports, without the instants a quote is stamped
/// with.
let private reportOf (outcome: Result<JudgedPopulation, FactStoreError>) =
    outcome
    |> Result.map (fun judged ->
        let disclosed = JudgedPopulation.disclose judged

        {|
            Ranked =
                judged.Result.Ranked
                |> List.map (fun f -> f.FactId, f.Value, judged.VerdictFor f.FactId)
            Truncated = judged.Result.Truncated
            Judgement = judged.Judgement
            Stats = disclosed.Stats
            Withheld = disclosed.Disclosure.WithheldByPolicy
            ValuesWithheld = disclosed.ValuesWithheldReason
        |})
    |> Result.mapError FactStoreError.describe

/// Every member of the population quoted, which is what a check used to leave
/// behind: the state its answer is compared against.
let private quoteAll (w: Delegated.World) (query: PopulationQuery) =
    match
        w.Store.QueryPopulation(
            w.Scope,
            {
                query with
                    Threshold = None
                    TopK = PopulationQuery.MaxTopK
            }
        )
        |> Async.RunSynchronously
    with
    | Ok _ -> ()
    | Error e -> failtestf "quote: %s" (FactStoreError.describe e)

let private recordedQuotes (w: Delegated.World) =
    w.Storage.List(w.Scope.ScopeId, "_delegate-tables/quotes/")
    |> Async.RunSynchronously
    |> List.length

let private licensedSource = "sha256:" + String('a', 64)

/// An unquoted world whose runs name an input a `Restricted` fact produced, so
/// each of its ten members inherits that restriction.
let private inheritingWorld (history: ToolUp.Platform.Grounding.FactTableHistoryMode) =
    let w, run = unquotedWorld history [ licensedSource ]

    Delegated.assertedIn w.Inner w.Scope {
        Delegated.visitsDraft "north" 1m with
            Value = Series(HostKey licensedSource, None)
            Disclosure = Restricted "licensed"
    }
    |> ignore

    w, run

let private everyMemberInherits = WholePopulation [ "licensed", 10 ]

let private judgementOf outcome =
    (Expect.wantOk (reportOf outcome) "the population is answered").Judgement

let private bothForms = [ "the id form", judgePopulation; "the held form", judgeHeldPopulation ]

let private noServices () =
    Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(
        Microsoft.Extensions.DependencyInjection.ServiceCollection()
    )

let private coverageOptions =
    CoverageNarrative.CoverageNarrativeOptions.everyScope "coverage-reader"

let private quietLogger =
    ToolUp.Platform.Config.ConsoleLogger.ConsoleLogger() :> ILogger

/// `read`, completing on a thread that carries nothing of its caller's
/// execution context, as a reply from a store's own thread does.
let private detached (read: Async<DisclosureTaintIndex>) : Async<DisclosureTaintIndex> =
    Async.FromContinuations(fun (reply, _, _) ->
        let answer () = read |> Async.RunSynchronously |> reply
        use _ = Threading.ExecutionContext.SuppressFlow()
        Threading.Thread(answer).Start())

/// `read`, each node as a store wrote it before nodes recorded versions.
let private versionless (read: Async<DisclosureTaintIndex>) : Async<DisclosureTaintIndex> = async {
    let! index = read

    return {
        Nodes = index.Nodes |> Map.map (fun _ node -> { node with Versions = [] })
    }
}

/// A delegated store like `w`'s, over `inner`.
let private delegatedOver history (inner: IFactStore) (w: Delegated.World) =
    DelegatedFactStore.create
        inner
        w.Storage
        (Expect.wantOk
            (DelegateFacts.resolve (Delegated.tablesFor history DelegateFact.Destination) (Some Delegated.registry) [
                "sku-sales"
            ])
            "the delegate resolves")
        (Some Delegated.registry)
        (fun () -> DateTime.UtcNow)

let private populationCheckTests (reads: IFactStore -> IFactStore) =
    let replace = ToolUp.Platform.Grounding.FactTableHistoryMode.Replace

    let read history (w: Delegated.World, run) =
        let inner = reads w.Inner

        {
            w with
                Inner = inner
                Store = delegatedOver history inner w
        },
        run

    let unquotedWorld history inputs =
        read history (unquotedWorld history inputs)

    let inheritingWorld history = read history (inheritingWorld history)

    // `w`'s delegated store, over its inner store with the index read as
    // `reading` makes it.
    let delegatedReading reading (w: Delegated.World) =
        match w.Inner with
        | :? IDisclosureTaintAncestrySource -> delegatedOver replace (AncestryReadStore(w.Inner, reading)) w
        | _ -> delegatedOver replace (IndexReadStore(w.Inner, reading)) w

    testList "a population check writes nothing" [

        test "a model output whose evidence names a past figure is withheld, the store holding no node for it" {
            let w, run =
                inheritingWorld ToolUp.Platform.Grounding.FactTableHistoryMode.AppendByRun

            let first = run 0m
            run 1m |> ignore

            let past =
                w.Store.Query(
                    w.Scope,
                    FactQuery.forSubjectMetric
                        {
                            Hierarchy = "products"
                            Path = [ "acme"; "sku-1" ]
                        }
                        (MetricRef "revenue")
                    |> FactQuery.asOf (first.Watermark.CommittedAt.AddTicks 1L)
                )
                |> TestScope.ok
                |> Async.RunSynchronously
                |> List.head

            let judged (input: string) =
                ModelledFactDisclosure.check
                    (FactDisclosureGate.createWithTaint taintCfg w.Store w.Events)
                    w.Scope
                    "u"
                    FactExport
                    [ modelOutput ("sha256:" + String('1', 64)) [ input ] ]
                |> Async.RunSynchronously
                |> Map.toList
                |> List.map snd

            Expect.equal
                (judged past.FactId)
                [ FactNotDisclosable DisclosureStages.UnknownDerivationRef ]
                "the store answers with the figure under that id"

            Expect.equal (judged (Fact.valueHash past.Value)) [ FactDisclosable ] "a value's digest names no fact"
        }

        test "a ranking of three is quoted, and the seven judged beside it are not" {
            let w, run = unquotedWorld replace []
            run 0m |> ignore
            let gate = FactDisclosureGate.create w.Store w.Events

            let outcome = judgePopulation gate w.Store w.Scope (revenueTop 3)

            Expect.equal (Delegated.held w "revenue" |> List.length) 3 "the answer's own quotes, and no more"

            let report = Expect.wantOk (reportOf outcome) "the population is answered"
            Expect.equal report.Judgement (WholePopulation []) "judged whole, nothing withheld"
            Expect.isNone report.ValuesWithheld "so its magnitudes ride"

            quoteAll w (revenueTop 3)
            Expect.equal (Delegated.held w "revenue" |> List.length) 10 "the count sees a member once it is quoted"

            Expect.equal
                (reportOf (judgePopulation gate w.Store w.Scope (revenueTop 3)))
                (reportOf outcome)
                "and the answer over a quoted population is the answer over an unquoted one"
        }

        test "a value threshold the population's disclosure refuses leaves the store as it found it" {
            let w, run = unquotedWorld replace []
            run 0m |> ignore

            // One member held under its own id and a policy that withholds it:
            // the id does not cover the classification, so the held fact's own
            // is the one judged.
            let first =
                w.Store.Query(
                    w.Scope,
                    {
                        FactQuery.all with
                            Metric = Some(MetricRef "revenue")
                            SubjectBranch =
                                Some {
                                    Hierarchy = "products"
                                    Level = None
                                    PathPrefix = Some [ "acme"; "sku-1" ]
                                }
                    }
                )
                |> TestScope.ok
                |> Async.RunSynchronously
                |> List.exactlyOne

            let held =
                Delegated.assertedIn w.Inner w.Scope {
                    Subject = first.Subject
                    Metric = first.Metric
                    Value = first.Value
                    Period = first.Period
                    Method = first.Method
                    Evidence = first.Evidence
                    Confidence = first.Confidence
                    Disclosure = Restricted "sealed"
                }

            Expect.equal held.FactId first.FactId "the held fact is the table's row"
            let gate = FactDisclosureGate.create w.Store w.Events

            let refused =
                reportOf (judgePopulation gate w.Store w.Scope (overHundred (revenueTop 3)))

            Expect.isError refused "a population holding a withheld member takes no threshold"
            Expect.equal (Delegated.held w "revenue" |> List.length) 1 "and the refused read quoted nothing"

            quoteAll w (revenueTop 3)

            Expect.equal
                (reportOf (judgePopulation gate w.Store w.Scope (overHundred (revenueTop 3))))
                refused
                "the refusal is the one a quoted population takes"
        }

        test "a value threshold that is answered quotes the members over it alone" {
            let w, run = unquotedWorld replace []
            run 0m |> ignore
            let gate = FactDisclosureGate.create w.Store w.Events

            let outcome =
                reportOf (judgePopulation gate w.Store w.Scope (overHundred (revenueTop 3)))

            let report =
                Expect.wantOk outcome "the population is open, so its threshold is applied"

            Expect.equal (List.length report.Ranked) 1 "one value reaches a hundred"
            Expect.equal (Delegated.held w "revenue" |> List.length) 1 "and it is the one quoted"

            quoteAll w (revenueTop 3)

            Expect.equal
                (reportOf (judgePopulation gate w.Store w.Scope (overHundred (revenueTop 3))))
                outcome
                "as over a quoted population"
        }

        test "a member nothing has quoted inherits the restriction of what its run was derived from" {
            let w, run = inheritingWorld replace
            run 0m |> ignore
            let gate = FactDisclosureGate.createWithTaint taintCfg w.Store w.Events

            let outcome = reportOf (judgePopulation gate w.Store w.Scope (revenueTop 3))
            let report = Expect.wantOk outcome "the population is answered"

            Expect.equal
                report.Judgement
                (WholePopulation [ "licensed", 10 ])
                "every member is walked, quoted or not, and withheld"

            Expect.equal (Delegated.held w "revenue" |> List.length) 3 "the answer's own quotes, and no more"

            quoteAll w (revenueTop 3)

            Expect.equal
                (reportOf (judgePopulation gate w.Store w.Scope (revenueTop 3)))
                outcome
                "as over a quoted population"
        }

        test "a population none of whose members is quoted inherits what its run was derived from" {
            let w, run = inheritingWorld replace
            run 0m |> ignore
            let gate = FactDisclosureGate.createWithTaint taintCfg w.Store w.Events

            // Withheld members refuse a value threshold; clean ones answer it.
            for form, judge in bothForms do
                Expect.isError
                    (judge gate w.Store w.Scope (overHundred (revenueTop 3)))
                    $"{form}: no stored fact carries the run's inputs, and each member is walked through them"

            Expect.equal (recordedQuotes w) 0 "a refused threshold quotes nothing"
        }

        test "a past population is judged without recording a quote of each member" {
            let w, run =
                unquotedWorld ToolUp.Platform.Grounding.FactTableHistoryMode.AppendByRun []

            let first = run 0m
            run 5m |> ignore

            let past =
                revenueTop 3 |> PopulationQuery.asOf (first.Watermark.CommittedAt.AddTicks 1L)

            let gate = FactDisclosureGate.create w.Store w.Events
            let outcome = reportOf (judgePopulation gate w.Store w.Scope past)

            Expect.equal (recordedQuotes w) 3 "the answer's own quotes, and no more"

            Expect.equal
                (Expect.wantOk outcome "the population is answered").Judgement
                (WholePopulation [])
                "judged whole"

            quoteAll w past
            Expect.equal (recordedQuotes w) 10 "the count sees a member once it is quoted"

            Expect.equal (reportOf (judgePopulation gate w.Store w.Scope past)) outcome "as over a quoted population"
        }

        test "a member is resolvable to its check and to nothing after it" {
            let w, run = unquotedWorld replace []
            run 0m |> ignore
            let gate = FactDisclosureGate.create w.Store w.Events
            let judged = ref []
            let ended = Threading.Tasks.TaskCompletionSource()

            let resolvable factIds =
                factIds
                |> List.choose (fun factId -> w.Store.Get(w.Scope, factId) |> TestScope.ok |> Async.RunSynchronously)
                |> List.length

            // Work the judgement starts and does not wait for.
            let straggler = ref (Threading.Tasks.Task.FromResult 0)

            JudgedPopulation.read
                w.Store
                (fun facts ->
                    judged.Value <- facts |> List.map _.FactId

                    straggler.Value <-
                        Threading.Tasks.Task.Run<int>(
                            Func<Threading.Tasks.Task<int>>(fun () -> task {
                                do! ended.Task
                                return resolvable judged.Value
                            })
                        )

                    gate.Check(w.Scope, "reader", FactToolResult, judged.Value))
                w.Scope
                (revenueTop 3)
            |> TestScope.ok
            |> Async.RunSynchronously
            |> ignore

            ended.SetResult()
            Expect.equal (List.length judged.Value) 10 "every member was judged"
            Expect.equal (resolvable judged.Value) 3 "and only the quoted ones are facts of the store"
            Expect.equal straggler.Value.Result 3 "for work the judgement left running as well"
        }

        test "the check writes nothing through the coverage-narrative decorator" {
            let w, run = unquotedWorld replace []
            run 0m |> ignore

            use services = noServices ()

            let store = CoverageNarrative.decorate w.Store services coverageOptions quietLogger

            let gate = FactDisclosureGate.create store w.Events
            let outcome = reportOf (judgePopulation gate store w.Scope (revenueTop 3))

            Expect.equal (Delegated.held w "revenue" |> List.length) 3 "the answer's own quotes, and no more"

            Expect.equal
                (Expect.wantOk outcome "the population is answered").Judgement
                (WholePopulation [])
                "judged whole"
        }

        test
            "an inherited restriction withholds every member in both forms of the gate, whatever store the read is made through" {
            for form, judge in bothForms do
                for name, wrap in
                    [
                        "the delegated store", (fun _ (store: IFactStore) -> store)
                        "the coverage-narrative store as it is composed",
                        (fun services store -> CoverageNarrative.decorate store services coverageOptions quietLogger)
                        "the coverage-narrative store as a host constructs it",
                        (fun services store ->
                            new CoverageNarrative.CoverageNarrativeFactStore(
                                store,
                                services,
                                coverageOptions,
                                quietLogger,
                                fun () -> DateTimeOffset.UtcNow
                            ))
                    ] do
                    let w, run = inheritingWorld replace
                    run 0m |> ignore
                    use services = noServices ()
                    let store = wrap (services :> IServiceProvider) w.Store
                    let gate = FactDisclosureGate.createWithTaint taintCfg store w.Events

                    Expect.equal
                        (judgementOf (judge gate store w.Scope (revenueTop 3)))
                        everyMemberInherits
                        $"{form}, over {name}"
        }

        test "a gate built over the store beneath the delegated one withholds what a member inherits" {
            let w, run = inheritingWorld replace
            run 0m |> ignore
            let gate = FactDisclosureGate.createWithTaint taintCfg w.Inner w.Events

            Expect.equal
                (judgementOf (judgeHeldPopulation gate w.Store w.Scope (revenueTop 3)))
                everyMemberInherits
                "the facts are handed to the gate, and so is what each was derived from"

            Expect.equal
                (judgementOf (judgePopulation gate w.Store w.Scope (revenueTop 3)))
                (WholePopulation [ "licensed", 3; "unknown-fact", 7 ])
                "asked by id it finds only what was quoted, and withholds the rest"
        }

        test "a store offering no taint index lists the members it is judged by" {
            let w, run = unquotedWorld replace []
            run 0m |> ignore
            use services = noServices ()

            let store =
                new CoverageNarrative.CoverageNarrativeFactStore(
                    w.Store,
                    services,
                    coverageOptions,
                    quietLogger,
                    fun () -> DateTimeOffset.UtcNow
                )
                :> IFactStore

            let unlisted = ref None

            JudgedPopulation.read
                store
                (fun facts -> async {
                    let! listing =
                        store.Query(
                            w.Scope,
                            {
                                FactQuery.all with
                                    IncludeSuperseded = true
                            }
                        )

                    let listed = Expect.wantOk listing "the scope is listed" |> List.map _.FactId
                    unlisted.Value <- Some(facts |> List.map _.FactId |> List.except listed)
                    return Map.empty
                })
                w.Scope
                (revenueTop 3)
            |> Async.RunSynchronously
            |> ignore

            Expect.equal unlisted.Value (Some []) "a gate that rebuilds the index finds every member it judges"
        }

        test "a member's inheritance survives an index read that loses the caller's context" {
            let w, run = inheritingWorld replace
            run 0m |> ignore

            let store = delegatedReading detached w
            let gate = FactDisclosureGate.createWithTaint taintCfg store w.Events
            let indexed = ref Set.empty

            JudgedPopulation.read
                store
                (fun facts -> async {
                    let! index = (store :> IDisclosureTaintIndexSource).ReadTaintIndex w.Scope
                    let members = facts |> List.map _.FactId |> Set.ofList
                    indexed.Value <- Set.intersect members (DisclosureTaintIndex.factIds index)
                    return Map.empty
                })
                w.Scope
                (revenueTop 3)
            |> Async.RunSynchronously
            |> ignore

            Expect.equal (Set.count indexed.Value) 10 "the store's index holds each member judged"

            for form, judge in bothForms do
                Expect.equal (judgementOf (judge gate store w.Scope (revenueTop 3))) everyMemberInherits form
        }

        test "a member the index already holds is judged by the node it holds" {
            let w, run = inheritingWorld replace
            run 0m |> ignore
            quoteAll w (revenueTop 3)
            let members = Delegated.held w "revenue"

            let operation, version =
                match members |> List.map _.Method |> List.distinct with
                | [ Computed(operation, version, _) ] -> operation, version
                | other -> failtestf "the table's rows share one computed method, not %A" other

            // A routine entitled to clear the restriction at the version the
            // members were computed at, and at no other.
            let clearing =
                DisclosureTaintConfig.ofLists (taintCfg.Policies |> Map.toList |> List.map snd) [
                    {
                        OperationId = operation
                        Rationale = "the table's rows are totals"
                        AcceptingScopes = []
                        Versions = [ version ]
                    }
                ]

            let judgements reading =
                let store = delegatedReading reading w :> IFactStore
                let gate = FactDisclosureGate.createWithTaint clearing store w.Events

                let byId =
                    gate.Check(w.Scope, "reader", FactToolResult, members |> List.map _.FactId)
                    |> Async.RunSynchronously

                byId |> Map.toList |> List.map snd |> List.distinct,
                bothForms
                |> List.map (fun (form, judge) -> form, judgementOf (judge gate store w.Scope (revenueTop 3)))

            Expect.equal
                (judgements id)
                ([ FactDisclosable ], [ "the id form", WholePopulation []; "the held form", WholePopulation [] ])
                "a node that records the version is cleared at it"

            Expect.equal
                (judgements versionless)
                ([ FactNotDisclosable "licensed" ],
                 [ "the id form", everyMemberInherits; "the held form", everyMemberInherits ])
                "one that records none is not, by a population check or by any other"
        }

        test "a population read as of an instant inherits as it does once it is quoted" {
            let w, run =
                inheritingWorld ToolUp.Platform.Grounding.FactTableHistoryMode.AppendByRun

            let first = run 0m
            let second = run 5m
            let gate = FactDisclosureGate.createWithTaint taintCfg w.Store w.Events

            let asOf (committed: ToolUp.Platform.Grounding.FactTableCommit) =
                revenueTop 3
                |> PopulationQuery.asOf (committed.Watermark.CommittedAt.AddTicks 1L)

            let read committed =
                bothForms
                |> List.map (fun (form, judge) -> form, reportOf (judge gate w.Store w.Scope (asOf committed)))

            for run, committed in [ "the run that is current", second; "a run a later one replaced", first ] do
                for form, outcome in read committed do
                    Expect.equal
                        (Expect.wantOk outcome "the population is answered").Judgement
                        everyMemberInherits
                        $"{run}, in {form}"

            let unquoted = read first
            quoteAll w (asOf first)
            Expect.equal (recordedQuotes w) 10 "every member of the past run is quoted"
            Expect.equal (read first) unquoted "a run no longer current is judged as over its quotes"
        }
    ]

// ── The two reads decide alike ─────────────────────────────────────

/// The live configurations the comparison runs under: the taint vocabulary,
/// and two contributing parties behind one routine only one of them accepts.
let private liveConfigs = [
    "one tainting policy", taintCfg
    "two parties",
    DisclosureTaintConfig.ofLists [
        for party in [ "party-a"; "party-b" ] do
            {
                PolicyRef = party + "-licensed"
                Mode = TaintPropagating
                PermitSurfaces = [ FactRetrieval; FactExport ]
                ContributorScope = Some party
            }
        plainPolicy "trade-figures" [ FactBrowse ]
    ] [
        {
            OperationId = "aggregate-over-k"
            Rationale = "the joint aggregate names no member"
            AcceptingScopes = [ "party-a" ]
            Versions = []
        }
    ]
]

let private twoReadsTests =
    testList "a check over the ancestry decides as one over the whole index" [
        for name, config in liveConfigs do
            testCaseAsync $"{name}: the same verdicts and audit rows, in every form and at every surface"
            <| async {
                let counting = FactStoreTests.CountingBlobStorage(InMemoryBlobStorage())
                let store = BlobFactStore.create counting (InMemoryEventStore.InMemoryEventStore())
                let scope = "team-" + Guid.NewGuid().ToString("N")
                let ids = equalityCorpus store scope

                let over (reading: IFactStore) = async {
                    let! verdicts, audit, _ =
                        judged counting store scope ids (fun events ->
                            FactDisclosureGate(reading, events, taint = config))

                    let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore

                    let gate =
                        FactDisclosureGate(reading, events, taint = config) :> IFactDisclosureGate

                    let! figure = releaseFigure gate (TestScope.resolved scope) ids[..2]
                    let! alone = releaseFigure gate (TestScope.resolved scope) [ ids[2] ]
                    let! figureRows = auditRows events scope
                    return verdicts, List.sort audit, figure, alone, List.sort figureRows
                }

                let ancestry = AncestryReadStore(store, id)
                let! whole = over store
                let! narrow = over ancestry
                let! unanswered = over (UnansweredAncestryStore store)

                Expect.equal narrow whole "over the ancestry"
                Expect.equal unanswered whole "over a store that cannot answer it, by the whole index"
                Expect.isGreaterThan ancestry.AncestryReads 0 "the ancestry was what one of them read"

                let verdicts, audit, _, _, figureRows = whole

                let all =
                    verdicts
                    |> List.collect (fun (_, byId, byRows) -> Map.toList byId @ Map.toList byRows)
                    |> List.map snd

                Expect.contains all FactDisclosable "something discloses"
                Expect.isTrue (all |> List.exists (fun v -> v <> FactDisclosable)) "something is denied"
                Expect.isNonEmpty audit "and is audited"
                Expect.isNonEmpty figureRows "as the figures are"
            }
    ]

/// The ancestry laws over the reference, and over a delegated store on it.
let private ancestryContractTests =
    let bound (name: string) (compose: Delegated.World -> IFactStore) =
        IDisclosureTaintIndexSourceContract.ancestryTests name (fun () ->
            let store =
                compose (Delegated.delegatedWorldWith ToolUp.Platform.Grounding.FactTableHistoryMode.Replace false)

            {
                Source = store :?> IDisclosureTaintIndexSource
                Store = store
                ScopeA = "team-" + Guid.NewGuid().ToString("N")
                ScopeB = "team-" + Guid.NewGuid().ToString("N")
                Rebuilds = None
            })

    testList "the taint ancestry" [
        bound "the reference" (fun w -> AncestryReadStore(w.Inner, id))
        bound "DelegatedFactStore" (fun w ->
            delegatedOver ToolUp.Platform.Grounding.FactTableHistoryMode.Replace (AncestryReadStore(w.Inner, id)) w)

        testCaseAsync "a delegated store over one that offers no ancestry answers none"
        <| async {
            let w =
                Delegated.delegatedWorldWith ToolUp.Platform.Grounding.FactTableHistoryMode.Replace false

            let! answer = (w.Store :?> IDisclosureTaintAncestrySource).ReadTaintAncestry(w.Scope, [], [])
            Expect.isNone answer "so the gate reads the whole index"
        }
    ]

let tests =
    testList "Phase 562 taint-propagating disclosure" [
        for name, reads in bothReads do
            let newStore () =
                let store, events = newStore ()
                reads store, events

            testList name [
                populationCheckTests reads
                permittedInputTestsOver newStore
                derivedFactTestsOver newStore
                narrowingTestsOver newStore
                gateTestsOver newStore
            ]

        twoReadsTests
        ancestryContractTests
        reachTests
        indexLawTests
        walkShapeTests
        stageTests
        derivedFigureStageTests
        scopeLoadTests
        pureWalkTests
        resolverVocabularyTests
        latticeLawTests
        fanOutTests
        inertEqualityTests
    ]