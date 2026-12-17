module ToolUp.Platform.Tests.Contracts.IFactStoreContract

open System
open Expecto
open Fuaran.Facts
open ToolUp.Facts
open ToolUp.Platform
open ToolUp.Platform.Grounding
open ToolUp.Platform.Infra
open ToolUp.Platform.Infra.Metrics
open ToolUp.Platform.Jobs
open ToolUp.Platform.Tests.KernelFixtures

// ─── IFactStore contract pack (Phase 520) ────────────────────────────
//
// Parametrised tests for any `IFactStore` implementation. The factory
// hands back a fresh `(store, scopeA, scopeB)` triple so concurrent runs
// cannot interfere. Coverage: content-address idempotency (law L2),
// derived supersession within a lineage (L3), bitemporal `AsOf`
// reconstruction (L4), competing facts never merged (D19), scope
// isolation (GP 4), and the disclosure / Absent field round-trips.

let private q2: TemporalExtent =
    period
        (DateTime(2026, 4, 1, 0, 0, 0, DateTimeKind.Utc))
        (DateTime(2026, 7, 1, 0, 0, 0, DateTimeKind.Utc))
        (Some "Q2-2026")

let private draft subjectMember metricId inputHash value : FactDraft = {
    Subject = {
        Hierarchy = "geography"
        Path = [ subjectMember ]
    }
    Metric = MetricRef metricId
    Value = scalar value
    Period = q2
    Method = Computed("rollup", "1", "p0")
    Evidence = {
        ResultRef = None
        InputHashes = [ inputHash ]
        TriggerRef = None
    }
    Confidence = None
    Disclosure = Disclosure.Surfaceable
}

let private assertOk label (store: IFactStore) (scope: string) d = async {
    let! r = store.Assert(TestScope.resolved scope, d)

    match r with
    | Ok f -> return f
    | Error e -> return failtestf "%s: expected Ok, got %s" label (FactStoreError.describe e)
}

let private assertBatchOk label (store: IFactStore) (scope: string) drafts = async {
    let! r = store.AssertBatch(TestScope.resolved scope, drafts)

    match r with
    | Ok receipt -> return receipt
    | Error e -> return failtestf "%s: expected Ok, got %s" label (FactStoreError.describe e)
}

/// The whole of a scope's fact base, current heads and superseded alike —
/// the state two write paths have to agree on.
let private wholeStore (store: IFactStore) (scope: string) = async {
    let! facts =
        store.Query(
            TestScope.resolved scope,
            {
                FactQuery.all with
                    IncludeSuperseded = true
            }
        )
        |> TestScope.ok

    return facts
}

// ─── Population read fixtures (Phase 701) ────────────────────────────

/// A draft at an arbitrary subject path. The point-read `draft` above is
/// fixed at one member, which is exactly what a population is not.
let private popDraft (path: string list) (inputHash: string) (value: FactValue) : FactDraft = {
    Subject = { Hierarchy = "geography"; Path = path }
    Metric = MetricRef "elasticity"
    Value = value
    Period = q2
    Method = Computed("rollup", "1", "p0")
    Evidence = {
        ResultRef = None
        InputHashes = [ inputHash ]
        TriggerRef = None
    }
    Confidence = None
    Disclosure = Disclosure.Surfaceable
}

/// The handful of seeded facts a population test needs to name.
type private SeededPopulation = {
    /// `[eu; uk]`'s first head (`Scalar 15`), superseded by `UkHead`.
    UkFirst: Fact
    /// `[eu; uk]`'s current head (`Scalar 30`).
    UkHead: Fact
    /// The competing `estimator` head over `[eu; fr]` (`Scalar 99`).
    FrCompeting: Fact
}

/// Seed a three-level `geography` population of `elasticity` facts:
///
/// | level | subject      | value            | method    |
/// |-------|--------------|------------------|-----------|
/// | 0     | `[]`         | `Scalar 50`      | rollup    |
/// | 1     | `[eu]`       | `Scalar 10`      | rollup    |
/// | 1     | `[na]`       | `Scalar 40`      | rollup    |
/// | 2     | `[eu; fr]`   | `Scalar 20`      | rollup    |
/// | 2     | `[eu; fr]`   | `Scalar 99`      | estimator |
/// | 2     | `[na; us]`   | `Scalar 60`      | rollup    |
/// | 2     | `[na; ca]`   | `Categorical`    | rollup    |
/// | 2     | `[na; mx]`   | `Absent`         | rollup    |
/// | 2     | `[eu; uk]`   | `Scalar 15 → 30` | rollup    |
///
/// `[eu; uk]` is seeded **last** so its pre-supersession transaction time
/// is later than every other member's — an `AsOf` replay at that instant
/// therefore sees the whole population with `uk` still at 15.
let private seedPopulation (store: IFactStore) (scope: string) : Async<SeededPopulation> = async {
    let! _ = assertOk "root" store scope (popDraft [] "h-root" (scalar 50m))
    let! _ = assertOk "eu" store scope (popDraft [ "eu" ] "h-eu" (scalar 10m))
    let! _ = assertOk "na" store scope (popDraft [ "na" ] "h-na" (scalar 40m))
    let! _ = assertOk "fr" store scope (popDraft [ "eu"; "fr" ] "h-fr" (scalar 20m))

    let! frCompeting =
        assertOk "fr-estimator" store scope {
            popDraft [ "eu"; "fr" ] "h-fr-est" (scalar 99m) with
                Method = Computed("estimator", "1", "p0")
        }

    let! _ = assertOk "us" store scope (popDraft [ "na"; "us" ] "h-us" (scalar 60m))
    let! _ = assertOk "ca" store scope (popDraft [ "na"; "ca" ] "h-ca" (Categorical "not measured"))
    let! _ = assertOk "mx" store scope (popDraft [ "na"; "mx" ] "h-mx" (Absent "no data loaded"))
    let! ukFirst = assertOk "uk-v1" store scope (popDraft [ "eu"; "uk" ] "h-uk-1" (scalar 15m))
    let! ukHead = assertOk "uk-v2" store scope (popDraft [ "eu"; "uk" ] "h-uk-2" (scalar 30m))

    return {
        UkFirst = ukFirst
        UkHead = ukHead
        FrCompeting = frCompeting
    }
}

/// Every level-2 member, largest first — the shape most population
/// assertions below start from.
let private level2Descending: PopulationQuery = {
    PopulationQuery.create (MetricRef "elasticity") "geography" with
        Level = Some 2
        Ordering = Descending
        TopK = 20
}

let private okResult label (r: Result<PopulationResult, FactStoreError>) =
    match r with
    | Ok p -> p
    | Error e -> failtestf "%s: expected Ok, got %s" label (FactStoreError.describe e)

let private refusal label (r: Result<PopulationResult, FactStoreError>) =
    match r with
    | Error(FactStoreError.Refused reason) -> reason
    | Error e -> failtestf "%s: expected a typed refusal, got %s" label (FactStoreError.describe e)
    | Ok p -> failtestf "%s: expected a typed refusal, got %d ranked" label (List.length p.Ranked)

let private scalars (facts: Fact list) =
    facts
    |> List.map (fun f ->
        match f.Value with
        | Scalar d -> DecimalText.toDecimal d
        | other -> failtestf "expected a Scalar in the ranking, got %A" other)

// ─── Facts at rest ───────────────────────────────────────────────────
//
// The Fact kernel refuses some tokens on write that a stored fact may still
// carry (a path member holding `>` or `|`, an empty one, an empty period
// label), and every read admits such a fact as it was stored. A test that
// needs one puts it in place as an earlier store left it, rather than
// through `Assert`, which refuses it.

/// A store with a way to put facts into it exactly as given — id,
/// transaction time and supersession link as stated, in the saved shape an
/// earlier store wrote — bypassing `Assert`.
type FactStoreAtRest = {
    Target: IFactStore
    TargetScope: string
    SeedAtRest: Fact list -> Async<unit>
}

[<RequireQualifiedAccess>]
module AtRest =

    /// The fact a store holds for `d` written at `asOf` behind
    /// `supersedes`: the id the write path addresses it by, and the time
    /// and link a store's plan would have stamped.
    let fact (d: FactDraft) (asOf: DateTime) (supersedes: Fact option) : Fact = {
        FactWrite.recordedAt d asOf with
            Supersedes = supersedes |> Option.map _.FactId
    }

    /// The same drafts as one store would have written them one at a time,
    /// in order: each at the next reading of `clock`, superseding the
    /// latest earlier fact of its lineage.
    let facts (clock: unit -> DateTime) (drafts: FactDraft list) : Fact list =
        drafts
        |> List.fold
            (fun (written: Fact list) d ->
                let lineage = FactLineage.keyOf d.Subject d.Metric d.Period d.Method

                let head =
                    written
                    |> List.filter (fun f -> Fact.lineageKey f = lineage)
                    |> FactWrite.headOf

                written @ [ fact d (clock().ToUniversalTime()) head ])
            []

    /// The blob store's saved layout: each fact as the platform JSON of the
    /// record under `_facts/<id>.json`, and, with `withLeaves`, the
    /// point-read index leaf the store that saved it wrote beside it. A
    /// refused leaf upload is ignored, as the store ignores it.
    let toBlob (storage: BlobStorage.IBlobStorage) (scope: string) (withLeaves: bool) (facts: Fact list) = async {
        for f in facts do
            let bytes =
                Text.Encoding.UTF8.GetBytes(Text.Json.JsonSerializer.Serialize(f, FactStorageJson.options))

            let! written = storage.Upload(scope, sprintf "_facts/%s.json" f.FactId, bytes)

            match written with
            | Ok _ -> ()
            | Error e -> failtestf "could not put %s at rest: %s" f.FactId e

            if withLeaves then
                let! _ = storage.Upload(scope, FactIndexLayout.leafName f, Array.empty)
                ()
    }

/// One draft per token the Fact kernel refuses on write and the draft's own
/// shape does not, each otherwise well formed.
let private kernelRefusedDrafts: (string * FactDraft) list =
    let d = popDraft [ "eu"; "de" ] "h-refused" (scalar 1m)

    let distribution key =
        Distribution(Map.ofList [ key, DecimalText.ofDecimal 1m ])

    [
        "a path member holding '>'",
        {
            d with
                Subject.Path = [ "eu"; "a>b" ]
        }
        "a path member holding '|'",
        {
            d with
                Subject.Path = [ "eu"; "a|b" ]
        }
        "a hierarchy holding '/'",
        {
            d with
                Subject.Hierarchy = "geo/graphy"
        }
        "a hierarchy holding '|'",
        {
            d with
                Subject.Hierarchy = "geo|graphy"
        }
        "a metric id holding '|'",
        {
            d with
                Metric = MetricRef "elas|ticity"
        }
        "a computed operation holding ':'",
        {
            d with
                Method = Computed("roll:up", "1", "p0")
        }
        "a computed version holding ':'",
        {
            d with
                Method = Computed("rollup", "1:0", "p0")
        }
        "a distribution key holding '='", { d with Value = distribution "a=b" }
        "a distribution key holding ';'", { d with Value = distribution "a;b" }
        "an empty period label", { d with Period.Label = Some "" }
    ]

/// The collision law over facts at rest: a stored fact whose lineage
/// members carry a token the kernel refuses on write renders like a clean
/// fact a writer may submit today (`["a>b"]` and `["a"; "b"]` are one
/// subject rendering). A write that meets one is refused — never merged
/// into it, skipped as idempotent, or allowed to supersede it — and the
/// stored fact reads as it was.
let atRestTests (name: string) (harness: unit -> FactStoreAtRest) =
    let stored = popDraft [ "a>b" ] "h-ab" (scalar 10m)
    let clean = popDraft [ "a"; "b" ] "h-ab" (scalar 10m)
    let asOf = DateTime(2026, 8, 1, 9, 0, 0, DateTimeKind.Utc)

    let expectRefusedAndUnchanged (label: string) (batchToo: bool) (draft: FactDraft) = async {
        let h = harness ()
        let atRest = AtRest.fact stored asOf None
        do! h.SeedAtRest [ atRest ]

        let refused (what: string) (r: Result<'T, FactStoreError>) =
            match r with
            | Error(FactStoreError.Refused reason) ->
                Expect.stringContains
                    reason
                    atRest.FactId
                    (sprintf "%s, %s: the refusal names the stored fact" label what)
            | Error other -> failtestf "%s, %s: expected a refusal, got %s" label what (FactStoreError.describe other)
            | Ok answer -> failtestf "%s, %s: expected a refusal, got %A" label what answer

        let! scalarWrite = h.Target.Assert(TestScope.resolved h.TargetScope, draft)
        refused "scalar" scalarWrite

        if batchToo then
            let! batchWrite = h.Target.AssertBatch(TestScope.resolved h.TargetScope, [ draft ])
            refused "batch" batchWrite

        let! after = wholeStore h.Target h.TargetScope
        Expect.equal after [ atRest ] (sprintf "%s: nothing was stored, and the stored fact is unchanged" label)

        let! got = h.Target.Get(TestScope.resolved h.TargetScope, atRest.FactId) |> TestScope.ok
        Expect.equal got (Some atRest) (sprintf "%s: and reads as it was stored" label)
    }

    testList $"{name} — a write meeting a fact at rest that it matches only by rendering" [

        testCase "the two drafts share an id and a lineage"
        <| fun () ->
            let a = FactWrite.recordedAt stored asOf
            let b = FactWrite.recordedAt clean asOf
            Expect.notEqual a.Subject.Path b.Subject.Path "two subjects"
            Expect.equal b.FactId a.FactId "one id"
            Expect.equal (Fact.lineageKey b) (Fact.lineageKey a) "one lineage key"

        // A scalar assert reads the fact it would return as already stored,
        // and so meets the collision. A batch whose every address is already
        // stored is answered from the census alone, without reading a fact,
        // which is what keeps re-running an unchanged population to one round
        // trip; it is not asserted here.
        testCaseAsync "a scalar draft under the same id is refused, never taken as already stored"
        <| expectRefusedAndUnchanged "same id" false clean

        testCaseAsync "a draft that would supersede it is refused"
        <| expectRefusedAndUnchanged "supersession" true {
            clean with
                Evidence = {
                    clean.Evidence with
                        InputHashes = [ "h-ab-2" ]
                }
        }
    ]

// ─── Phase 1089 — the id law and the id migration law ────────────────

/// The pre-1089 fact id recipe: SHA-256 over the five fields joined by
/// newlines, the input hashes sorted and comma-joined. Every fact written
/// before Phase 1089 is stored under it. It lives here, in the test pack,
/// and nowhere in the shipped code: it exists to seed a store exactly as
/// an upgrading deployment finds it, and `FactStoreTests` pins it against
/// an id computed outside this code base.
let legacyFactId (f: Fact) : string =
    let subject = sprintf "%s/%s" f.Subject.Hierarchy (String.concat ">" f.Subject.Path)

    let period =
        sprintf
            "%s..%s"
            ((Instant.toDateTime f.Period.From).ToString("o"))
            ((Instant.toDateTime f.Period.To).ToString("o"))

    let inputs =
        Fact.effectiveInputHashes f.Method f.Evidence f.Value
        |> List.sort
        |> String.concat ","

    [ subject; f.Metric.Value; period; Fact.methodIdentity f.Method; inputs ]
    |> String.concat "\n"
    |> Text.Encoding.UTF8.GetBytes
    |> Security.Cryptography.SHA256.HashData
    |> Convert.ToHexStringLower

/// What the id migration law needs from a store: the store, a scope, a way
/// to write facts exactly as given (ids, transaction times, supersession
/// links — bypassing `Assert`, which would re-address them), the facts as
/// stored, read without verifying their ids (the migration's own export:
/// every ordinary read of a fact under a legacy id faults), and the
/// store's migration.
type FactIdMigrationHarness = {
    Store: IFactStore
    Scope: string
    SeedRaw: Fact list -> Async<unit>
    /// Writes each fact as the stored text given beside it, byte for byte,
    /// with the index entries or columns the fact itself names: a fact held
    /// in the exact bytes an earlier store wrote.
    SeedSaved: (Fact * string) list -> Async<unit>
    Stored: unit -> Async<Fact list>
    Migrate: bool -> Async<Result<FactIdMigrationReport, string>>
}

let private t1 = DateTime(2026, 8, 1, 9, 0, 0, DateTimeKind.Utc)
let private t2 = DateTime(2026, 8, 2, 9, 0, 0, DateTimeKind.Utc)

/// A fact as a pre-1089 store holds it: under its legacy id.
let private legacyFact (d: FactDraft) (asOf: DateTime) (supersedes: Fact option) : Fact =
    let f: Fact = {
        FactId = ""
        Subject = d.Subject
        Metric = d.Metric
        Value = d.Value
        Period = d.Period
        AsOf = Instant.ofDateTime asOf
        Method = d.Method
        Evidence = d.Evidence
        Confidence = d.Confidence
        Supersedes = supersedes |> Option.map _.FactId
        Disclosure = d.Disclosure
    }

    { f with FactId = legacyFactId f }

/// A scope as an upgrading deployment finds it: one lineage of two (the
/// second superseding the first) and a second lineage of one, every id
/// and link legacy.
let private legacyScope () =
    let v1 = legacyFact (draft "uk" "revenue" "sha256:aa" 100m) t1 None
    let v2 = legacyFact (draft "uk" "revenue" "sha256:bb" 110m) t2 (Some v1)
    let fr = legacyFact (draft "fr" "revenue" "sha256:cc" 90m) t1 None
    v1, v2, fr

/// A scalar fact with a computed method in the legacy saved shape, byte for
/// byte as forge's store wrote it before the specification's encoding (the
/// form the kernel equivalence proof holds), its confidence's value written
/// as the number token `confidence`.
let legacySaved (f: Fact) (confidence: string) : string =
    let text (s: string) = Text.Json.JsonSerializer.Serialize s

    let optional =
        function
        | Some(s: string) -> text s
        | None -> "null"

    let instant (i: Instant) = (Instant.toDateTime i).ToString "o"

    let value =
        match f.Value with
        | Scalar q -> sprintf "{\"Scalar\":%s}" q.Text
        | other -> failtestf "legacySaved writes a scalar only, not %A" other

    let method =
        match f.Method with
        | Computed(operation, version, parameters) ->
            sprintf "{\"Computed\":[%s,%s,%s]}" (text operation) (text version) (text parameters)
        | other -> failtestf "legacySaved writes a computed method only, not %A" other

    let basis =
        match f.Confidence with
        | Some c -> optional c.Basis
        | None -> failtest "legacySaved writes a fact with a confidence"

    String.concat "" [
        sprintf "{\"FactId\":%s" (text f.FactId)
        sprintf
            ",\"Subject\":{\"Hierarchy\":%s,\"Path\":[%s]}"
            (text f.Subject.Hierarchy)
            (f.Subject.Path |> List.map text |> String.concat ",")
        sprintf ",\"Metric\":{\"MetricRef\":%s}" (text f.Metric.Value)
        sprintf ",\"Value\":%s" value
        sprintf
            ",\"Period\":{\"From\":%s,\"To\":%s,\"Label\":%s}"
            (text (instant f.Period.From))
            (text (instant f.Period.To))
            (optional f.Period.Label)
        sprintf ",\"AsOf\":%s" (text (instant f.AsOf))
        sprintf ",\"Method\":%s" method
        sprintf
            ",\"Evidence\":{\"ResultRef\":%s,\"InputHashes\":[%s],\"TriggerRef\":%s}"
            (optional f.Evidence.ResultRef)
            (f.Evidence.InputHashes |> List.map text |> String.concat ",")
            (optional f.Evidence.TriggerRef)
        sprintf ",\"Confidence\":{\"Value\":%s,\"Basis\":%s}" confidence basis
        sprintf ",\"Supersedes\":%s" (optional f.Supersedes)
        ",\"Disclosure\":\"Surfaceable\"}"
    ]

/// Legacy facts held as their saved bytes, each with a confidence whose
/// value's text the store must keep exactly: with a basis and without,
/// trailing zeros, a small scale, 28 places, and 29 digits.
let private legacyWithConfidence () : (Fact * string) list = [
    for i, (value, basis) in
        List.indexed [
            "0.9", None
            "0.90", Some "panel review"
            "0.9000", None
            "0.0000001", None
            "0.1234567890123456789012345678", None
            "7922816251426433759354395033.5", Some "upper bound"
        ] do
        let held =
            legacyFact (draft (sprintf "conf-%d" i) "revenue" (sprintf "sha256:c%d" i) 100m) t1 None

        let f = {
            held with
                Confidence =
                    Some {
                        Value = DecimalText.parse value
                        Basis = basis
                    }
        }

        f, legacySaved f value
]

let private migrated (report: Result<FactIdMigrationReport, string>) =
    match report with
    | Ok r -> r
    | Error e -> failtestf "expected the migration to run, got %s" e

/// The legacy scope's facts as the migration must leave them: the same
/// fields under the recomputed ids, the supersession link following its
/// predecessor's move.
let private canonicalScope () =
    let v1, v2, fr = legacyScope ()
    let c1 = { v1 with FactId = Fact.computeFor v1 }

    let c2 = {
        v2 with
            FactId = Fact.computeFor v2
            Supersedes = Some c1.FactId
    }

    let cfr = { fr with FactId = Fact.computeFor fr }
    c1, c2, cfr

let private byId (facts: Fact list) = facts |> List.sortBy _.FactId

/// Phase 1089 — the migration law: a store migrated by its tool answers
/// every query by content, under the recomputed ids, and a second run
/// changes nothing. A fact under a legacy id faults on every ordinary
/// read, so nothing is asked of the store before it is migrated except
/// through the migration's own export.
let idMigrationTests (name: string) (harness: unit -> FactIdMigrationHarness) =
    testList $"{name} — fact id migration (Phase 1089)" [

        testCaseAsync "a dry run names what would move and writes nothing"
        <| async {
            let h = harness ()
            let v1, v2, fr = legacyScope ()
            do! h.SeedRaw [ v1; v2; fr ]
            let! before = h.Stored()
            Expect.equal (byId before) (byId [ v1; v2; fr ]) "the scope holds the legacy facts as seeded"

            let! report = h.Migrate true
            let r = migrated report

            Expect.isTrue r.DryRun "a dry run says so"
            Expect.equal r.FactsRead 3 "every fact read"
            Expect.equal r.Rekeyed 3 "every legacy id would move"
            Expect.isSome r.FirstDivergent "the first divergent id is named"

            let! after = h.Stored()
            Expect.equal (byId after) (byId before) "nothing was written: every fact still under its legacy id"

            Expect.isFalse
                (after |> List.exists (fun f -> f.FactId = Fact.computeFor v2))
                "and no fact is under a new id yet"
        }

        testCaseAsync "an ordinary read of an unmigrated scope faults rather than answer"
        <| async {
            let h = harness ()
            let v1, v2, fr = legacyScope ()
            do! h.SeedRaw [ v1; v2; fr ]

            let faults label (read: Async<Result<'T, FactStoreError>>) = async {
                match! read with
                | Error(FactStoreError.StorageFault _) -> ()
                | Error other -> failtestf "%s: expected a storage fault, got %s" label (FactStoreError.describe other)
                | Ok answer -> failtestf "%s: expected a storage fault, got an answer: %A" label answer
            }

            do!
                faults
                    "the current head"
                    (h.Store.Query(TestScope.resolved h.Scope, FactQuery.forSubjectMetric v2.Subject v2.Metric))

            do! faults "the legacy id" (h.Store.Get(TestScope.resolved h.Scope, v2.FactId))
        }

        testCaseAsync "a migrated store answers every query by content, under the recomputed ids"
        <| async {
            let h = harness ()
            let v1, v2, fr = legacyScope ()
            let c1, c2, cfr = canonicalScope ()
            do! h.SeedRaw [ v1; v2; fr ]

            let! report = h.Migrate false
            let r = migrated report
            Expect.equal r.Rekeyed 3 "every legacy id moved"

            let! head =
                h.Store.Query(TestScope.resolved h.Scope, FactQuery.forSubjectMetric v2.Subject v2.Metric)
                |> TestScope.ok

            let! asOf =
                h.Store.Query(
                    TestScope.resolved h.Scope,
                    FactQuery.forSubjectMetric v1.Subject v1.Metric |> FactQuery.asOf t1
                )
                |> TestScope.ok

            let! history =
                h.Store.Query(
                    TestScope.resolved h.Scope,
                    {
                        FactQuery.forSubjectMetric v1.Subject v1.Metric with
                            IncludeSuperseded = true
                    }
                )
                |> TestScope.ok

            let! other =
                h.Store.Query(TestScope.resolved h.Scope, FactQuery.forSubjectMetric fr.Subject fr.Metric)
                |> TestScope.ok

            Expect.equal head [ c2 ] "the current head is the second version, re-keyed"
            Expect.equal asOf [ c1 ] "the AsOf read before the second version sees the first, re-keyed"
            Expect.equal (byId history) (byId [ c1; c2 ]) "the lineage's history, re-keyed"
            Expect.equal other [ cfr ] "the other lineage, re-keyed"

            let! chain =
                h.Store.QuerySupersessionChain(TestScope.resolved h.Scope, c2.FactId)
                |> TestScope.ok

            Expect.equal (byId chain) (byId [ c1; c2 ]) "the chain, re-keyed"

            Expect.equal
                (chain
                 |> List.tryFind (fun f -> f.FactId = c2.FactId)
                 |> Option.bind _.Supersedes)
                (Some c1.FactId)
                "the supersession link names the predecessor's new id"

            let! got = h.Store.Get(TestScope.resolved h.Scope, c2.FactId) |> TestScope.ok
            Expect.equal got (Some c2) "the new id resolves to the fact"

            let! legacy = h.Store.Get(TestScope.resolved h.Scope, v2.FactId) |> TestScope.ok
            Expect.isNone legacy "the legacy id is gone — moved, not dual-read"

            let! stored = h.Stored()
            Expect.equal (byId stored) (byId [ c1; c2; cfr ]) "the scope holds exactly the re-keyed facts"
        }

        testCaseAsync
            "a fact held as its legacy bytes with a confidence awaits migration, and moves with its text exact"
        <| async {
            let h = harness ()
            let v1, v2, fr = legacyScope ()
            let held = legacyWithConfidence ()

            // The bytes are the legacy saved shape: under its canonical id
            // the kernel's own legacy reader reads each as the fact.
            for f, text in held do
                let canonical = { f with FactId = Fact.computeFor f }

                Expect.equal
                    (FactStoreCodec.read (text.Replace(f.FactId, canonical.FactId)))
                    (Ok canonical)
                    "the seed is the legacy saved shape of the fact"

            do! h.SeedRaw [ v1; v2; fr ]
            do! h.SeedSaved held

            for f, _ in held do
                match! h.Store.Get(TestScope.resolved h.Scope, f.FactId) with
                | Error(FactStoreError.StorageFault _) -> ()
                | Error other ->
                    failtestf "expected the fact to await migration, got %s" (FactStoreError.describe other)
                | Ok answer -> failtestf "expected a storage fault, got an answer: %A" answer

            let! report = h.Migrate false
            let r = migrated report
            Expect.equal r.Rekeyed (3 + held.Length) "every legacy id moved, the confidences' facts among them"

            let text (c: Confidence option) =
                c |> Option.map (fun c -> c.Value.Text, c.Basis)

            for f, _ in held do
                let id = Fact.computeFor f

                match! h.Store.Get(TestScope.resolved h.Scope, id) |> TestScope.ok with
                | Some got ->
                    Expect.equal got { f with FactId = id } "the fact, under the id its members give it"
                    Expect.equal (text got.Confidence) (text f.Confidence) "the confidence's text, exactly"
                | None -> failtestf "the migrated fact %s is not under %s" f.FactId id

            let! stored = h.Stored()
            Expect.equal stored.Length (3 + held.Length) "nothing lost or duplicated"
        }

        testCaseAsync "a second run changes nothing"
        <| async {
            let h = harness ()
            let v1, v2, fr = legacyScope ()
            let c1, c2, cfr = canonicalScope ()
            do! h.SeedRaw [ v1; v2; fr ]
            let! _ = h.Migrate false
            let! again = h.Migrate false
            let r = migrated again

            Expect.equal (r.Rekeyed, r.Relinked) (0, 0) "idempotent"
            Expect.isNone r.FirstDivergent "nothing diverges"
            Expect.equal r.FactsRead 3 "and nothing was lost or duplicated"

            let! stored = h.Stored()
            Expect.equal (byId stored) (byId [ c1; c2; cfr ]) "the scope still holds exactly the re-keyed facts"
        }
    ]

let tests (name: string) (factory: unit -> IFactStore * string * string) =

    testList $"{name} — IFactStore contract" [

        // ─── The write plan law ───────────────────────────────────────
        //
        // Every store executes `FactWrite.plan`: over the facts it held
        // before the write, it stores exactly the facts the plan derives and
        // answers with the plan's receipt. `AsOf` is the store's clock, so
        // it is the one field compared by its law (strictly after the
        // predecessor) rather than by value.

        testCaseAsync "a batch stores exactly the facts FactWrite.plan derives, and returns its receipt"
        <| async {
            let store, scopeA, _ = factory ()
            let estimator = Computed("estimator", "1", "p0")

            let! _ = assertOk "seed v1" store scopeA (draft "uk" "revenue" "plan-v1" 1m)

            let! _ =
                assertOk "seed estimator" store scopeA {
                    draft "uk" "revenue" "plan-est" 3m with
                        Method = estimator
                }

            let! before = wholeStore store scopeA

            let batch = [
                draft "uk" "revenue" "plan-v2" 2m
                draft "uk" "revenue" "plan-v3" 4m
                draft "uk" "revenue" "plan-v1" 1m
                draft "fr" "revenue" "plan-f1" 5m
                draft "fr" "revenue" "plan-f1" 5m
                {
                    draft "fr" "revenue" "plan-est" 6m with
                        Method = estimator
                }
            ]

            let request =
                match FactWrite.prepare WriteShape.BatchAssert batch with
                | Ok request -> request
                | Error errors -> failtestf "the batch is well-formed: %A" errors

            let storedIds = before |> List.map _.FactId |> Set.ofList
            let expected = FactWrite.plan DateTime.UtcNow storedIds.Contains before request

            let! receipt = assertBatchOk "plan batch" store scopeA batch
            Expect.equal receipt expected.Receipt "the receipt is the plan's"

            let! after = wholeStore store scopeA
            let written = after |> List.filter (fun f -> not (storedIds.Contains f.FactId))

            let timeless (f: Fact) = {
                f with
                    AsOf = Instant.ofDateTime DateTime.MinValue
            }

            let byId (facts: Fact list) =
                facts |> List.map timeless |> List.sortBy _.FactId

            Expect.equal (byId written) (byId expected.Facts) "the stored facts are the plan's, field for field"

            let asOf = after |> List.map (fun f -> f.FactId, f.AsOf) |> Map.ofList

            for f in written do
                match f.Supersedes with
                | Some predecessor ->
                    Expect.isGreaterThan asOf[f.FactId] asOf[predecessor] "AsOf strictly after the predecessor"
                | None -> ()
        }

        testCaseAsync "a scalar assert stores the fact the plan derives"
        <| async {
            let store, scopeA, _ = factory ()
            let! _ = assertOk "seed" store scopeA (draft "uk" "revenue" "plan-s1" 1m)
            let! before = wholeStore store scopeA
            let next = draft "uk" "revenue" "plan-s2" 2m

            let request =
                match FactWrite.prepare WriteShape.ScalarAssert [ next ] with
                | Ok request -> request
                | Error errors -> failtestf "a scalar write is never refused: %A" errors

            let storedIds = before |> List.map _.FactId |> Set.ofList
            let expected = FactWrite.plan DateTime.UtcNow storedIds.Contains before request
            let! f = assertOk "scalar" store scopeA next

            Expect.equal
                [
                    {
                        f with
                            AsOf = Instant.ofDateTime DateTime.MinValue
                    }
                ]
                (expected.Facts
                 |> List.map (fun e -> {
                     e with
                         AsOf = Instant.ofDateTime DateTime.MinValue
                 }))
                "the asserted fact is the plan's"
        }

        // ─── Phase 1089 — the id law ──────────────────────────────────

        testCaseAsync "the stored id is the canonical frame's digest of the documented fields, unaltered"
        <| async {
            let store, scopeA, _ = factory ()
            let d = draft "uk" "revenue" "sha256:1089" 100m
            let! f = assertOk "assert" store scopeA d

            let expected =
                ToolUp.Platform.CanonicalFrame.digest [
                    "fact"
                    "geography/uk"
                    "revenue"
                    "2026-04-01T00:00:00.0000000Z..2026-07-01T00:00:00.0000000Z"
                    "computed:rollup:1:p0"
                    "sha256:1089"
                ]

            Expect.equal f.FactId expected "Fact.compute is a pure function of the frame fields"
            let! back = store.Get(TestScope.resolved scopeA, expected) |> TestScope.ok
            Expect.equal (back |> Option.map _.FactId) (Some expected) "and the store returns it under that id"
        }

        // ─── Content-address idempotency (L2) ─────────────────────────

        testCaseAsync "asserting an identical tuple twice yields one fact (idempotent)"
        <| async {
            let store, scopeA, _ = factory ()
            let d = draft "uk" "revenue" "hashA" 100m
            let! f1 = assertOk "first" store scopeA d
            let! f2 = assertOk "second" store scopeA d

            Expect.equal f2.FactId f1.FactId "same content-addressed id"
            Expect.equal f2.AsOf f1.AsOf "idempotent re-assert does not advance AsOf"

            let! current =
                store.Query(TestScope.resolved scopeA, FactQuery.forSubjectMetric d.Subject d.Metric)
                |> TestScope.ok

            Expect.equal current.Length 1 "one current fact, not two"
        }

        // ─── Derived supersession within a lineage (L3) ───────────────

        testCaseAsync "changed inputs yield a new fact with a derived Supersedes edge"
        <| async {
            let store, scopeA, _ = factory ()
            let! f1 = assertOk "v1" store scopeA (draft "uk" "revenue" "hashA" 100m)
            let! f2 = assertOk "v2" store scopeA (draft "uk" "revenue" "hashB" 110m)

            Expect.notEqual f2.FactId f1.FactId "changed input → new id"
            Expect.equal f2.Supersedes (Some f1.FactId) "derived supersession edge"
            Expect.isTrue (f2.AsOf > f1.AsOf) "superseder AsOf strictly greater (L3)"

            let! current =
                store.Query(TestScope.resolved scopeA, FactQuery.forSubjectMetric f1.Subject f1.Metric)
                |> TestScope.ok

            Expect.equal (current |> List.map _.FactId) [ f2.FactId ] "only the head is current now"
        }

        // ─── Bitemporal AsOf reconstruction (L4) ──────────────────────

        testCaseAsync "an AsOf query between two assertions returns the earlier fact"
        <| async {
            let store, scopeA, _ = factory ()
            let! f1 = assertOk "v1" store scopeA (draft "uk" "revenue" "hashA" 100m)
            let! f2 = assertOk "v2" store scopeA (draft "uk" "revenue" "hashB" 110m)

            // As of f1's transaction time, f2 does not yet exist.
            let! atF1 =
                store.Query(
                    TestScope.resolved scopeA,
                    FactQuery.forSubjectMetric f1.Subject f1.Metric
                    |> FactQuery.asOf (Instant.toDateTime f1.AsOf)
                )
                |> TestScope.ok

            Expect.equal (atF1 |> List.map _.FactId) [ f1.FactId ] "as-of f1.AsOf sees f1"

            // As of f2's transaction time, f2 is the current head.
            let! atF2 =
                store.Query(
                    TestScope.resolved scopeA,
                    FactQuery.forSubjectMetric f1.Subject f1.Metric
                    |> FactQuery.asOf (Instant.toDateTime f2.AsOf)
                )
                |> TestScope.ok

            Expect.equal (atF2 |> List.map _.FactId) [ f2.FactId ] "as-of f2.AsOf sees f2"
        }

        testCaseAsync "IncludeSuperseded returns the full history"
        <| async {
            let store, scopeA, _ = factory ()
            let! f1 = assertOk "v1" store scopeA (draft "uk" "revenue" "hashA" 100m)
            let! f2 = assertOk "v2" store scopeA (draft "uk" "revenue" "hashB" 110m)

            let! history =
                store.Query(
                    TestScope.resolved scopeA,
                    {
                        FactQuery.forSubjectMetric f1.Subject f1.Metric with
                            IncludeSuperseded = true
                    }
                )
                |> TestScope.ok

            Expect.equal
                (history |> List.map _.FactId |> List.sort)
                ([ f1.FactId; f2.FactId ] |> List.sort)
                "both versions"
        }

        // ─── Competing facts never merged (D19) ───────────────────────

        testCaseAsync "two methods over one (subject, metric, period) are both current, neither supersedes"
        <| async {
            let store, scopeA, _ = factory ()

            let dA = draft "uk" "revenue" "hashA" 100m

            let dB = {
                draft "uk" "revenue" "hashB" 105m with
                    Method = Computed("estimator", "1", "p0")
            }

            let! fA = assertOk "A" store scopeA dA
            let! fB = assertOk "B" store scopeA dB

            Expect.isNone fB.Supersedes "a different method is a competing fact, not a supersession"

            let! current =
                store.Query(TestScope.resolved scopeA, FactQuery.forSubjectMetric dA.Subject dA.Metric)
                |> TestScope.ok

            Expect.equal current.Length 2 "both competing facts are current"

            // Naming the method disambiguates.
            let! onlyA =
                store.Query(
                    TestScope.resolved scopeA,
                    {
                        FactQuery.forSubjectMetric dA.Subject dA.Metric with
                            Method = Some dA.Method
                    }
                )
                |> TestScope.ok

            Expect.equal (onlyA |> List.map _.FactId) [ fA.FactId ] "method filter selects one lineage"
        }

        // ─── Supersession chain ───────────────────────────────────────

        testCaseAsync "QuerySupersessionChain returns the lineage in AsOf order"
        <| async {
            let store, scopeA, _ = factory ()
            let! f1 = assertOk "v1" store scopeA (draft "uk" "revenue" "hashA" 100m)
            let! _ = assertOk "v2" store scopeA (draft "uk" "revenue" "hashB" 110m)
            let! f3 = assertOk "v3" store scopeA (draft "uk" "revenue" "hashC" 120m)

            let! chain =
                store.QuerySupersessionChain(TestScope.resolved scopeA, f3.FactId)
                |> TestScope.ok

            Expect.equal chain.Length 3 "three facts in the lineage"
            let asOfs = chain |> List.map _.AsOf
            Expect.equal asOfs (List.sort asOfs) "ordered by AsOf ascending"
            Expect.equal (List.head chain).FactId f1.FactId "earliest first"
        }

        // ─── Point reads beside their neighbours (Phase 890) ──────────
        //
        // An indexed point read narrows before it filters, so these pin
        // the shapes a narrowing could get wrong: a neighbouring period,
        // a competing lineage, another subject, and a period whose
        // `DateTime` carries no kind.

        testCaseAsync "a period clause returns the overlapping lineage and not its neighbours"
        <| async {
            let store, scopeA, _ = factory ()

            let quarter (k: int) : TemporalExtent =
                period
                    (DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMonths(3 * k))
                    (DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMonths(3 * k + 3))
                    None

            let! facts =
                [ 0..3 ]
                |> List.map (fun k -> {
                    draft "uk" "revenue" (sprintf "q%d" k) (decimal k) with
                        Period = quarter k
                })
                |> List.map (assertOk "quarter" store scopeA)
                |> Async.Sequential

            let! _ =
                assertOk "other subject" store scopeA {
                    draft "fr" "revenue" "q1-fr" 7m with
                        Period = quarter 1
                }

            let! q1 =
                store.Query(
                    TestScope.resolved scopeA,
                    {
                        FactQuery.forSubjectMetric facts[1].Subject facts[1].Metric with
                            PeriodOverlaps = Some(quarter 1)
                    }
                )
                |> TestScope.ok

            Expect.equal (q1 |> List.map _.FactId) [ facts[1].FactId ] "adjacent quarters do not overlap"

            let! all =
                store.Query(TestScope.resolved scopeA, FactQuery.forSubjectMetric facts[1].Subject facts[1].Metric)
                |> TestScope.ok

            Expect.equal
                (all |> List.map _.FactId)
                (facts |> Array.map _.FactId |> Array.toList)
                "no period clause returns every quarter, ordered by period"
        }

        testCaseAsync "QuerySupersessionChain walks its own lineage and no competitor's"
        <| async {
            let store, scopeA, _ = factory ()
            let! f1 = assertOk "v1" store scopeA (draft "uk" "revenue" "hashA" 100m)
            let! f2 = assertOk "v2" store scopeA (draft "uk" "revenue" "hashB" 110m)

            let! _ =
                assertOk "competitor" store scopeA {
                    draft "uk" "revenue" "hashE" 105m with
                        Method = Computed("estimator", "1", "p0")
                }

            let! _ =
                assertOk "neighbour period" store scopeA {
                    draft "uk" "revenue" "hashN" 90m with
                        Period = period (Instant.toDateTime q2.To) ((Instant.toDateTime q2.To).AddMonths 3) None
                }

            let! chain =
                store.QuerySupersessionChain(TestScope.resolved scopeA, f2.FactId)
                |> TestScope.ok

            Expect.equal (chain |> List.map _.FactId) [ f1.FactId; f2.FactId ] "the lineage, and only the lineage"
        }

        testCaseAsync "a period with no DateTimeKind supersedes within its lineage"
        <| async {
            let store, scopeA, _ = factory ()

            let unmarked: TemporalExtent =
                period (DateTime(2026, 1, 1)) (DateTime(2026, 2, 1)) None

            let! f1 =
                assertOk "v1" store scopeA {
                    draft "uk" "revenue" "hashA" 1m with
                        Period = unmarked
                }

            let! f2 =
                assertOk "v2" store scopeA {
                    draft "uk" "revenue" "hashB" 2m with
                        Period = unmarked
                }

            Expect.equal f2.Supersedes (Some f1.FactId) "the unmarked period is one lineage"

            let! current =
                store.Query(
                    TestScope.resolved scopeA,
                    {
                        FactQuery.forSubjectMetric f1.Subject f1.Metric with
                            PeriodOverlaps = Some unmarked
                    }
                )
                |> TestScope.ok

            Expect.equal (current |> List.map _.FactId) [ f2.FactId ] "the head is current"

            let! chain =
                store.QuerySupersessionChain(TestScope.resolved scopeA, f1.FactId)
                |> TestScope.ok

            Expect.equal (chain |> List.map _.FactId) [ f1.FactId; f2.FactId ] "and the chain walks it"
        }

        // ─── Batch assertion (Phase 704) ──────────────────────────────

        testCaseAsync "re-asserting an unchanged population is all-idempotent and writes no new facts"
        <| async {
            let store, scopeA, _ = factory ()

            let drafts = [
                for i in 1..12 -> popDraft [ "eu"; sprintf "m%d" i ] (sprintf "h%d" i) (scalar (decimal i))
            ]

            let! first = assertBatchOk "first" store scopeA drafts
            Expect.equal first.DraftCount 12 "every draft accounted for"
            Expect.equal first.AssertedCount 12 "all twelve are new"
            Expect.equal first.SupersedingCount 0 "an empty scope has nothing to supersede"
            Expect.equal first.IdempotentCount 0 "and nothing to skip"

            let! second = assertBatchOk "second" store scopeA drafts
            Expect.equal second.IdempotentCount 12 "re-running an unchanged population is a no-op (D1)"
            Expect.equal second.AssertedCount 0 "no new facts"
            Expect.equal second.SupersedingCount 0 "and none superseded"

            Expect.notEqual
                second.Digest
                first.Digest
                "the digest covers the outcomes too, so the same drafts twice are two distinguishable batches"

            let! stored = wholeStore store scopeA
            Expect.equal stored.Length 12 "twelve facts, not twenty-four"
        }

        testCaseAsync "a mixed batch reports new, unchanged and superseding drafts apart"
        <| async {
            let store, scopeA, _ = factory ()

            let a = popDraft [ "eu"; "a" ] "h-a" (scalar 1m)
            let b = popDraft [ "eu"; "b" ] "h-b" (scalar 2m)
            let! _ = assertBatchOk "seed" store scopeA [ a; b ]

            // `a` unchanged, `b` recomputed from a new input (so it
            // supersedes within its lineage), `c` brand new.
            let bPrime = popDraft [ "eu"; "b" ] "h-b2" (scalar 22m)
            let c = popDraft [ "eu"; "c" ] "h-c" (scalar 3m)
            let! mixed = assertBatchOk "mixed" store scopeA [ a; bPrime; c ]

            Expect.equal mixed.DraftCount 3 "three drafts submitted"
            Expect.equal mixed.IdempotentCount 1 "the unchanged draft is skipped"
            Expect.equal mixed.SupersedingCount 1 "the recomputed one supersedes"
            Expect.equal mixed.AssertedCount 1 "the new one is asserted"

            Expect.equal
                (mixed.AssertedCount + mixed.SupersedingCount + mixed.IdempotentCount)
                mixed.DraftCount
                "the three counts partition the batch"

            let! heads =
                store.Query(TestScope.resolved scopeA, FactQuery.forSubjectMetric bPrime.Subject bPrime.Metric)
                |> TestScope.ok

            match heads with
            | [ head ] ->
                Expect.equal mixed.SupersedingFactIds [ head.FactId ] "the receipt names the superseding fact"
                Expect.isSome head.Supersedes "which carries a derived supersession edge, exactly as Assert derives it"
            | other -> failtestf "expected one current head for b, got %d" (List.length other)
        }

        testCaseAsync "a batch and the same drafts asserted one by one leave the same store state"
        <| async {
            let store, scopeA, scopeB = factory ()

            let drafts = [
                popDraft [ "eu"; "fr" ] "h-fr" (scalar 20m)
                popDraft [ "eu"; "uk" ] "h-uk-1" (scalar 15m)
                // Same lineage as the draft above — it must supersede it
                // WITHIN the batch, which is the case a naive batch
                // implementation gets wrong by deriving every head from
                // one pre-batch snapshot of the log.
                popDraft [ "eu"; "uk" ] "h-uk-2" (scalar 30m)
                popDraft [ "na"; "us" ] "h-us" (Categorical "not measured")
            ]

            let! _ = assertBatchOk "batch" store scopeA drafts

            for d in drafts do
                let! _ = assertOk "scalar" store scopeB d
                ()

            let identity (facts: Fact list) =
                facts
                |> List.map (fun f -> f.FactId, f.Supersedes, f.Value)
                |> List.sortBy (fun (factId, _, _) -> factId)

            let! batched = wholeStore store scopeA
            let! oneByOne = wholeStore store scopeB

            Expect.equal (identity batched) (identity oneByOne) "same facts, same derived supersession edges"

            let! batchedHeads = store.Query(TestScope.resolved scopeA, FactQuery.all) |> TestScope.ok
            let! scalarHeads = store.Query(TestScope.resolved scopeB, FactQuery.all) |> TestScope.ok

            Expect.equal
                (batchedHeads |> List.map _.FactId |> List.sort)
                (scalarHeads |> List.map _.FactId |> List.sort)
                "and the same current heads"

            // Stated directly as well as by equivalence: the in-batch
            // supersession left one head at the later value.
            let! uk =
                store.Query(TestScope.resolved scopeA, FactQuery.forSubjectMetric drafts[1].Subject drafts[1].Metric)
                |> TestScope.ok

            Expect.equal (uk |> List.map _.Value) [ scalar 30m ] "the batch's later draft is the current head"
        }

        testCaseAsync "a batch is confined to its scope"
        <| async {
            let store, scopeA, scopeB = factory ()

            let drafts = [ popDraft [ "eu" ] "h-eu" (scalar 10m); popDraft [ "na" ] "h-na" (scalar 40m) ]

            let! _ = assertBatchOk "batch" store scopeA drafts

            let! inB = wholeStore store scopeB
            Expect.isEmpty inB "the other scope sees nothing (GP 4)"

            // Content addresses are deployment- and scope-independent;
            // *presence* is not. The same batch in a second scope is
            // entirely new work there.
            let! again = assertBatchOk "same batch, other scope" store scopeB drafts
            Expect.equal again.AssertedCount 2 "the same drafts are new facts in a second scope"
            Expect.equal again.IdempotentCount 0 "presence is per-scope"
        }

        testCaseAsync "one malformed draft refuses the whole batch and commits none of it"
        <| async {
            let store, scopeA, _ = factory ()

            let good1 = popDraft [ "eu"; "fr" ] "h-fr" (scalar 20m)
            let good2 = popDraft [ "eu"; "uk" ] "h-uk" (scalar 30m)

            // A degenerate valid-time extent: no period-overlap clause can
            // ever match `[From, From)`, so the fact would be written and
            // then invisible to every read that filters by period.
            let malformed = {
                popDraft [ "eu"; "de" ] "h-de" (scalar 40m) with
                    Period = { q2 with To = q2.From }
            }

            let! r = store.AssertBatch(TestScope.resolved scopeA, [ good1; malformed; good2 ])

            match r with
            | Ok receipt -> failtestf "expected a refusal, got a receipt over %d drafts" receipt.DraftCount
            | Error(FactStoreError.MalformedDrafts _ as error) ->
                let message = FactStoreError.describe error
                Expect.stringContains message "#1" "the refusal names the offender by position"
                Expect.stringContains message "geography/eu>de" "and by subject"
                Expect.stringContains message "half-open" "and says what is wrong with it"
            | Error other -> failtestf "expected a malformed-batch refusal, got %s" (FactStoreError.describe other)

            let! stored = wholeStore store scopeA
            Expect.isEmpty stored "a rejected batch writes nothing at all — not even its well-formed drafts"
        }

        testCaseAsync "a draft carrying a token the Fact kernel refuses is never written"
        <| async {
            let store, scopeA, _ = factory ()
            let good = popDraft [ "eu"; "fr" ] "h-fr" (scalar 20m)

            for label, refused in kernelRefusedDrafts do
                let! batch = store.AssertBatch(TestScope.resolved scopeA, [ good; refused ])

                match batch with
                | Error(FactStoreError.MalformedDrafts(count, [ offender ]) as error) ->
                    Expect.equal count 2 (sprintf "%s: the refusal counts the batch" label)
                    Expect.equal offender.Position 1 (sprintf "%s: and names the offender" label)

                    Expect.stringContains
                        (FactStoreError.describe error)
                        "the Fact kernel refuses it"
                        (sprintf "%s: as the kernel's refusal" label)
                | Error other ->
                    failtestf "%s: expected a malformed-batch refusal, got %s" label (FactStoreError.describe other)
                | Ok receipt ->
                    failtestf "%s: expected a refusal, got a receipt over %d drafts" label receipt.DraftCount

                // The scalar path has no pre-flight; the store still writes
                // nothing it cannot write.
                let! scalarWrite = store.Assert(TestScope.resolved scopeA, refused)
                Expect.isError scalarWrite (sprintf "%s: a scalar assert of it fails" label)

                let! stored = wholeStore store scopeA
                Expect.isEmpty stored (sprintf "%s: and nothing was written" label)
        }

        testCaseAsync "an empty path member is refused by the draft's shape, before the kernel is asked"
        <| async {
            let store, scopeA, _ = factory ()
            let empty = popDraft [ "eu"; "" ] "h-empty" (scalar 20m)
            let! batch = store.AssertBatch(TestScope.resolved scopeA, [ empty ])

            match batch with
            | Error(FactStoreError.MalformedDrafts(1, [ offender ])) ->
                Expect.equal offender.Defects [ "subject path has an empty member id" ] "the shape defect, alone"
            | Error other -> failtestf "expected a malformed-batch refusal, got %s" (FactStoreError.describe other)
            | Ok receipt -> failtestf "expected a refusal, got a receipt over %d drafts" receipt.DraftCount

            let! stored = wholeStore store scopeA
            Expect.isEmpty stored "nothing was written"
        }

        testCaseAsync "a batch keeps the population read model current"
        <| async {
            let store, scopeA, _ = factory ()

            let! _ =
                assertBatchOk "seed" store scopeA [
                    popDraft [ "eu"; "fr" ] "h-fr" (scalar 20m)
                    popDraft [ "na"; "us" ] "h-us" (scalar 60m)
                ]

            // Read FIRST, so an implementation that maintains a derived
            // read model has actually built one — otherwise the batch
            // below would be maintaining nothing and this case would pass
            // without touching the path it exists for.
            let! before = store.QueryPopulation(TestScope.resolved scopeA, level2Descending)
            Expect.equal (scalars (okResult "before" before).Ranked) [ 60m; 20m ] "the seeded population"

            // One supersession of a member already in the model, one
            // subject the model has never seen.
            let! _ =
                assertBatchOk "second" store scopeA [
                    popDraft [ "eu"; "fr" ] "h-fr-2" (scalar 99m)
                    popDraft [ "na"; "ca" ] "h-ca" (scalar 5m)
                ]

            let! after = store.QueryPopulation(TestScope.resolved scopeA, level2Descending)

            Expect.equal
                (scalars (okResult "after" after).Ranked)
                [ 99m; 60m; 5m ]
                "the superseded value is gone and the new subject is in — whichever read model answered"
        }

        testCaseAsync "an empty batch is an answer, not a failure"
        <| async {
            let store, scopeA, _ = factory ()
            let! receipt = assertBatchOk "empty" store scopeA []
            Expect.equal receipt BatchAssertReceipt.empty "the empty receipt"
            Expect.isFalse receipt.Truncated "nothing to truncate"
        }

        testCaseAsync "the receipt caps its id lists and says so, and its digest pins the full set"
        <| async {
            let store, scopeA, scopeB = factory ()
            let size = BatchAssertReceipt.IdListCap + 5

            let drafts = [
                for i in 1..size -> popDraft [ "eu"; sprintf "m%d" i ] (sprintf "h%d" i) (scalar (decimal i))
            ]

            let! receipt = assertBatchOk "capped" store scopeA drafts
            Expect.equal receipt.AssertedCount size "every draft asserted"

            Expect.equal
                receipt.AssertedFactIds.Length
                BatchAssertReceipt.IdListCap
                "the id list stops at the cap rather than becoming the batch again"

            Expect.isTrue receipt.Truncated "and the receipt says so rather than leaving a reader to infer it"

            // The digest is recomputable by a producer holding the drafts:
            // content addresses are scope-independent, so the identical
            // batch in a fresh scope digests identically.
            let! elsewhere = assertBatchOk "same batch, fresh scope" store scopeB drafts
            Expect.equal elsewhere.Digest receipt.Digest "the same batch digests the same anywhere"

            // Order is part of the batch's identity — two drafts in one
            // lineage supersede in submission order, so a digest blind to
            // order would call two different batches the same.
            let synthetic = [ BatchAsserted, "a"; BatchSuperseding, "b" ]

            Expect.notEqual
                (BatchAssertReceipt.digest synthetic)
                (BatchAssertReceipt.digest (List.rev synthetic))
                "submission order is significant"
        }

        // ─── Field round-trips ────────────────────────────────────────

        testCaseAsync "the disclosure classification round-trips"
        <| async {
            let store, scopeA, _ = factory ()

            let d = {
                draft "uk" "margin" "hashA" 42m with
                    Disclosure = Disclosure.Internal
            }

            let! f = assertOk "assert" store scopeA d
            let! got = store.Get(TestScope.resolved scopeA, f.FactId) |> TestScope.ok
            Expect.equal (got |> Option.map _.Disclosure) (Some Disclosure.Internal) "Internal survives the round-trip"
        }

        testCaseAsync "an Absent value round-trips (a queryable data gap)"
        <| async {
            let store, scopeA, _ = factory ()

            let d = {
                draft "uk" "share_of_voice" "gap" 0m with
                    Value = Absent "no data loaded for this period"
            }

            let! f = assertOk "assert" store scopeA d
            let! got = store.Get(TestScope.resolved scopeA, f.FactId) |> TestScope.ok

            match got |> Option.map _.Value with
            | Some(Absent reason) -> Expect.stringContains reason "no data" "absence reason preserved"
            | other -> failtestf "expected Absent, got %A" other
        }

        // ─── Scope isolation (GP 4) ───────────────────────────────────

        testCaseAsync "a fact asserted in scopeA is invisible from scopeB"
        <| async {
            let store, scopeA, scopeB = factory ()
            let! _ = assertOk "assert" store scopeA (draft "uk" "revenue" "hashA" 100m)

            let! fromB = store.Query(TestScope.resolved scopeB, FactQuery.all) |> TestScope.ok
            Expect.isEmpty fromB "scopeB sees none of scopeA's facts"
        }

        // ─── Competition indicator (Phase 566 / GP 9) ─────────────────

        testCaseAsync "QueryWithCompetition annotates competing heads with each other's method identity"
        <| async {
            let store, scopeA, _ = factory ()

            let dA = draft "uk" "revenue" "hashA" 100m

            let dB = {
                draft "uk" "revenue" "hashB" 105m with
                    Method = Computed("estimator", "1", "p0")
            }

            let! fA = assertOk "A" store scopeA dA
            let! fB = assertOk "B" store scopeA dB

            let! annotated =
                store.QueryWithCompetition(TestScope.resolved scopeA, FactQuery.forSubjectMetric dA.Subject dA.Metric)
                |> TestScope.ok

            let indicatorOf factId =
                annotated
                |> List.tryFind (fun a -> a.Fact.FactId = factId)
                |> Option.map _.CompetingMethods

            Expect.equal
                (indicatorOf fA.FactId)
                (Some [ Fact.methodIdentity dB.Method ])
                "A discloses B's method as competing"

            Expect.equal
                (indicatorOf fB.FactId)
                (Some [ Fact.methodIdentity dA.Method ])
                "B discloses A's method as competing"
        }

        testCaseAsync "QueryWithCompetition returns an empty indicator when a single method computed the metric"
        <| async {
            let store, scopeA, _ = factory ()
            let d = draft "uk" "revenue" "hashA" 100m
            let! _ = assertOk "assert" store scopeA d

            let! annotated =
                store.QueryWithCompetition(TestScope.resolved scopeA, FactQuery.forSubjectMetric d.Subject d.Metric)
                |> TestScope.ok

            Expect.equal annotated.Length 1 "one head"
            Expect.isEmpty (List.head annotated).CompetingMethods "uncontested → empty indicator"
        }

        testCaseAsync "QueryWithCompetition selects the same facts as Query"
        <| async {
            let store, scopeA, _ = factory ()
            let! _ = assertOk "v1" store scopeA (draft "uk" "revenue" "hashA" 100m)
            let! _ = assertOk "v2" store scopeA (draft "uk" "revenue" "hashB" 110m)

            let q =
                FactQuery.forSubjectMetric (draft "uk" "revenue" "hashA" 100m).Subject (MetricRef "revenue")

            let! plain = store.Query(TestScope.resolved scopeA, q) |> TestScope.ok
            let! annotated = store.QueryWithCompetition(TestScope.resolved scopeA, q) |> TestScope.ok

            Expect.equal
                (annotated |> List.map _.Fact.FactId)
                (plain |> List.map _.FactId)
                "identical selection + ordering"
        }

        // ─── Population read (Phase 701) ──────────────────────────────
        //
        // Registry-free semantics: explicit orderings, the ceiling, the
        // filters, L4 replay, scope isolation and the statistics. The
        // registry-directed half lives in `populationRegistryTests`,
        // which needs a store constructed over a metric registry.

        testCaseAsync "a population read ranks the current heads and never ranks a superseded value"
        <| async {
            let store, scopeA, _ = factory ()
            let! seeded = seedPopulation store scopeA

            let! r = store.QueryPopulation(TestScope.resolved scopeA, level2Descending)
            let population = okResult "level-2 descending" r

            Expect.equal
                (scalars population.Ranked)
                [ 99m; 60m; 30m; 20m ]
                "largest first across the level-2 population"

            Expect.equal population.Direction HighestFirst "an explicit Descending resolves to HighestFirst"

            Expect.isFalse
                (population.Ranked |> List.exists (fun f -> f.FactId = seeded.UkFirst.FactId))
                "the superseded uk head never ranks (L4)"

            Expect.isTrue
                (population.Ranked |> List.exists (fun f -> f.FactId = seeded.UkHead.FactId))
                "the current uk head does"
        }

        testCaseAsync "an explicit Ascending ordering resolves without a registry"
        <| async {
            let store, scopeA, _ = factory ()
            let! _ = seedPopulation store scopeA

            let! r =
                store.QueryPopulation(
                    TestScope.resolved scopeA,
                    {
                        level2Descending with
                            Ordering = Ascending
                    }
                )

            let population = okResult "level-2 ascending" r

            Expect.equal (scalars population.Ranked) [ 20m; 30m; 60m; 99m ] "smallest first"
            Expect.equal population.Direction LowestFirst "an explicit Ascending resolves to LowestFirst"
        }

        testCaseAsync "RegistryDirection against an unregistered metric is a typed refusal naming the gap (GP 9)"
        <| async {
            let store, scopeA, _ = factory ()
            let! _ = seedPopulation store scopeA

            let! r =
                store.QueryPopulation(
                    TestScope.resolved scopeA,
                    {
                        PopulationQuery.create (MetricRef "no-such-metric-701") "geography" with
                            Ordering = RegistryDirection
                    }
                )

            let message = refusal "unregistered metric" r
            Expect.stringContains message "no-such-metric-701" "the refusal names the metric"
            Expect.stringContains message "not registered" "the refusal names the gap"
        }

        testCaseAsync "the top-k ceiling bounds the ranking regardless of the requested k"
        <| async {
            let store, scopeA, _ = factory ()
            let! _ = seedPopulation store scopeA

            let! greedy =
                store.QueryPopulation(
                    TestScope.resolved scopeA,
                    {
                        level2Descending with
                            TopK = PopulationQuery.MaxTopK + 5_000
                    }
                )

            let capped = okResult "greedy k" greedy

            Expect.equal
                capped.EffectiveTopK
                PopulationQuery.MaxTopK
                "a k above the ceiling is clamped to the ceiling, not honoured"

            Expect.isFalse capped.Truncated "the seeded population is well under the ceiling"

            let! narrow = store.QueryPopulation(TestScope.resolved scopeA, { level2Descending with TopK = 2 })
            let top2 = okResult "k = 2" narrow

            Expect.equal (scalars top2.Ranked) [ 99m; 60m ] "the ranking is bounded by the requested k"
            Expect.equal top2.EffectiveTopK 2 "an in-range k is honoured verbatim"
            Expect.isTrue top2.Truncated "comparable members were dropped by the bound"

            Expect.equal
                top2.Stats.ComparableCount
                4
                "the statistics still describe the whole population, not the returned page"
        }

        testCaseAsync "a threshold filter narrows the population, not merely the ranking"
        <| async {
            let store, scopeA, _ = factory ()
            let! _ = seedPopulation store scopeA

            let! r =
                store.QueryPopulation(
                    TestScope.resolved scopeA,
                    {
                        level2Descending with
                            Threshold = Some(AtLeast 30m)
                    }
                )

            let population = okResult "threshold" r

            Expect.equal (scalars population.Ranked) [ 99m; 60m; 30m ] "only members at or above the bound"
            Expect.equal population.Stats.FactCount 3 "the statistics describe the filtered population"

            Expect.equal
                population.Stats.NonComparableCount
                0
                "a value that cannot be tested against a threshold is not in the filtered population"

            let! between =
                store.QueryPopulation(
                    TestScope.resolved scopeA,
                    {
                        level2Descending with
                            Threshold = Some(Between(20m, 60m))
                    }
                )

            Expect.equal
                (scalars (okResult "between" between).Ranked)
                [ 60m; 30m; 20m ]
                "Between bounds are inclusive at both ends"
        }

        testCaseAsync "an AsOf population read ranks the head that was current then (L4)"
        <| async {
            let store, scopeA, _ = factory ()
            let! seeded = seedPopulation store scopeA

            let! r =
                store.QueryPopulation(
                    TestScope.resolved scopeA,
                    level2Descending
                    |> PopulationQuery.asOf (Instant.toDateTime seeded.UkFirst.AsOf)
                )

            let population = okResult "as-of replay" r

            Expect.equal
                (scalars population.Ranked)
                [ 99m; 60m; 20m; 15m ]
                "the pre-supersession uk value ranks in its own place"

            Expect.isTrue
                (population.Ranked |> List.exists (fun f -> f.FactId = seeded.UkFirst.FactId))
                "the head current at that instant"

            Expect.isFalse
                (population.Ranked |> List.exists (fun f -> f.FactId = seeded.UkHead.FactId))
                "its successor did not exist yet"
        }

        testCaseAsync "the level and path-prefix filters select the subject set"
        <| async {
            let store, scopeA, _ = factory ()
            let! _ = seedPopulation store scopeA

            let baseQuery = {
                PopulationQuery.create (MetricRef "elasticity") "geography" with
                    Ordering = Descending
                    TopK = 20
            }

            let! atLevel1 = store.QueryPopulation(TestScope.resolved scopeA, { baseQuery with Level = Some 1 })
            Expect.equal (scalars (okResult "level 1" atLevel1).Ranked) [ 40m; 10m ] "level 1 only"

            let! atRoot = store.QueryPopulation(TestScope.resolved scopeA, { baseQuery with Level = Some 0 })
            Expect.equal (scalars (okResult "level 0" atRoot).Ranked) [ 50m ] "level 0 is the hierarchy root"

            let! underEu =
                store.QueryPopulation(
                    TestScope.resolved scopeA,
                    {
                        baseQuery with
                            PathPrefix = Some [ "eu" ]
                    }
                )

            Expect.equal
                (scalars (okResult "under eu" underEu).Ranked)
                [ 99m; 30m; 20m; 10m ]
                "the prefix admits the branch root and everything beneath it"

            let! euLeaves =
                store.QueryPopulation(
                    TestScope.resolved scopeA,
                    {
                        baseQuery with
                            PathPrefix = Some [ "eu" ]
                            Level = Some 2
                    }
                )

            Expect.equal (scalars (okResult "eu leaves" euLeaves).Ranked) [ 99m; 30m; 20m ] "level and prefix compose"

            let! unknownHierarchy =
                store.QueryPopulation(
                    TestScope.resolved scopeA,
                    {
                        PopulationQuery.create (MetricRef "elasticity") "org-chart" with
                            Ordering = Descending
                    }
                )

            let empty = okResult "unknown hierarchy" unknownHierarchy
            Expect.isEmpty empty.Ranked "no members"
            Expect.equal empty.Stats PopulationStats.empty "an empty population is an answer, not a refusal"
        }

        // ── The any-of and exclusion path filters ──────────────────────
        //
        // Both run in the store, before ranking and before the summary, so
        // a rank, the ceiling and the statistics all describe the subjects
        // that matched — never a wider population filtered afterwards.

        testCaseAsync "an any-of path filter ranks the union of its prefixes"
        <| async {
            let store, scopeA, _ = factory ()
            let! _ = seedPopulation store scopeA

            let! r =
                store.QueryPopulation(
                    TestScope.resolved scopeA,
                    {
                        level2Descending with
                            PathAnyOf = Some [ [ "eu"; "uk" ]; [ "na"; "us" ] ]
                    }
                )

            let population = okResult "any-of" r
            Expect.equal (scalars population.Ranked) [ 60m; 30m ] "us and uk, and nothing else"
            Expect.equal population.Stats.FactCount 2 "only the matched heads are counted"
            Expect.equal population.Stats.SubjectCount 2 "two subjects matched"
            Expect.equal population.Stats.Minimum (Some 30m) "the smallest matched value"
            Expect.equal population.Stats.Maximum (Some 60m) "the largest matched value, not fr's 99"
            Expect.equal population.Stats.Mean (Some 45m) "the mean of the matched values"

            let! underNa =
                store.QueryPopulation(
                    TestScope.resolved scopeA,
                    {
                        level2Descending with
                            PathPrefix = Some [ "na" ]
                            PathAnyOf = Some [ [ "eu"; "uk" ]; [ "na"; "us" ] ]
                    }
                )

            Expect.equal
                (scalars (okResult "any-of under a prefix" underNa).Ranked)
                [ 60m ]
                "the prefix and the any-of clause AND-combine"

            let! noPrefix =
                store.QueryPopulation(
                    TestScope.resolved scopeA,
                    {
                        level2Descending with
                            PathAnyOf = Some []
                    }
                )

            let empty = okResult "an any-of naming no prefix" noPrefix
            Expect.isEmpty empty.Ranked "an empty disjunction admits no subject"
            Expect.equal empty.Stats PopulationStats.empty "and the summary is of nothing"
        }

        testCaseAsync "an excluded path prefix is dropped before ranking and before the statistics"
        <| async {
            let store, scopeA, _ = factory ()
            let! _ = seedPopulation store scopeA

            let! r =
                store.QueryPopulation(
                    TestScope.resolved scopeA,
                    {
                        level2Descending with
                            PathExclude = Some [ [ "eu"; "fr" ] ]
                    }
                )

            let population = okResult "exclusion" r
            Expect.equal (scalars population.Ranked) [ 60m; 30m ] "both competing fr heads are gone"
            Expect.equal population.Stats.FactCount 4 "us, uk, ca and mx"
            Expect.equal population.Stats.SubjectCount 4 "four subjects remain"
            Expect.equal population.Stats.ComparableCount 2 "us and uk carry a magnitude"
            Expect.equal population.Stats.NonComparableCount 2 "ca and mx are counted, never ranked"
            Expect.equal population.Stats.Maximum (Some 60m) "the excluded 99 is not the maximum"
            Expect.equal population.Stats.Mean (Some 45m) "the mean of what remains"

            let! nothingNamed =
                store.QueryPopulation(
                    TestScope.resolved scopeA,
                    {
                        level2Descending with
                            PathExclude = Some [ [ "apac" ] ]
                    }
                )

            Expect.equal
                (scalars (okResult "an exclusion naming no member" nothingNamed).Ranked)
                [ 99m; 60m; 30m; 20m ]
                "an exclusion that names no subject excludes nothing"
        }

        testCaseAsync "an exclusion inside an inclusion removes the excluded branch from the included one"
        <| async {
            let store, scopeA, _ = factory ()
            let! _ = seedPopulation store scopeA

            let everyDepth = {
                PopulationQuery.create (MetricRef "elasticity") "geography" with
                    Ordering = Descending
                    TopK = 20
            }

            let! underEu =
                store.QueryPopulation(
                    TestScope.resolved scopeA,
                    {
                        everyDepth with
                            PathPrefix = Some [ "eu" ]
                            PathExclude = Some [ [ "eu"; "uk" ] ]
                    }
                )

            Expect.equal
                (scalars (okResult "eu without uk" underEu).Ranked)
                [ 99m; 20m; 10m ]
                "the branch root and fr remain; uk is gone"

            let! anyOfLessOne =
                store.QueryPopulation(
                    TestScope.resolved scopeA,
                    {
                        level2Descending with
                            PathAnyOf = Some [ [ "eu" ]; [ "na" ] ]
                            PathExclude = Some [ [ "eu"; "fr" ]; [ "na"; "us" ] ]
                    }
                )

            let rest = okResult "any-of less two" anyOfLessOne
            Expect.equal (scalars rest.Ranked) [ 30m ] "uk is the one comparable member left"
            Expect.equal rest.Stats.FactCount 3 "uk, ca and mx"
        }

        testCaseAsync "an exclusion that removes every member is an empty answer, not a refusal"
        <| async {
            let store, scopeA, _ = factory ()
            let! _ = seedPopulation store scopeA

            for exclusion in [ [ [ "eu" ]; [ "na" ] ]; [ [] ] ] do
                let! r =
                    store.QueryPopulation(
                        TestScope.resolved scopeA,
                        {
                            level2Descending with
                                PathExclude = Some exclusion
                        }
                    )

                let empty = okResult (sprintf "excluding %A" exclusion) r
                Expect.isEmpty empty.Ranked "no member remains"
                Expect.isFalse empty.Truncated "nothing was cut"
                Expect.equal empty.Stats PopulationStats.empty "the summary is of nothing"
        }

        testCaseAsync "the ceiling and the ranks are over the matched members only"
        <| async {
            let store, scopeA, _ = factory ()
            let! _ = seedPopulation store scopeA

            let! r =
                store.QueryPopulation(
                    TestScope.resolved scopeA,
                    {
                        level2Descending with
                            TopK = 1
                            PathExclude = Some [ [ "eu"; "fr" ] ]
                    }
                )

            let population = okResult "top one outside fr" r
            Expect.equal (scalars population.Ranked) [ 60m ] "us is first once fr is excluded"
            Expect.isTrue population.Truncated "uk was matched and cut by the ceiling"
            Expect.equal population.Stats.ComparableCount 2 "the summary still covers every matched member"
            Expect.equal population.Stats.Maximum (Some 60m) "and none of the excluded ones"
        }

        testCaseAsync "the statistics describe the population, counting the shapes that cannot be ranked"
        <| async {
            let store, scopeA, _ = factory ()
            let! _ = seedPopulation store scopeA

            let! r = store.QueryPopulation(TestScope.resolved scopeA, level2Descending)
            let stats = (okResult "stats" r).Stats

            Expect.equal stats.FactCount 6 "four scalars, one categorical, one absent"
            Expect.equal stats.SubjectCount 5 "fr contributes two competing heads under one subject"
            Expect.equal stats.ComparableCount 4 "only Scalar carries a rankable magnitude"
            Expect.equal stats.NonComparableCount 2 "Categorical and Absent are counted, never ranked"
            Expect.equal stats.Minimum (Some 20m) "smallest comparable value"
            Expect.equal stats.Maximum (Some 99m) "largest comparable value"
            Expect.equal stats.Mean (Some 52.25m) "mean over the comparable members only"
            Expect.equal stats.PeriodFrom (Some(Instant.toDateTime q2.From)) "period coverage lower bound"
            Expect.equal stats.PeriodTo (Some(Instant.toDateTime q2.To)) "period coverage upper bound"

            Expect.equal
                (stats.Freshness.FreshCount + stats.Freshness.StaleCount)
                stats.FactCount
                "every member lands in exactly one freshness bucket"
        }

        testCaseAsync "a population query never crosses scopeId (GP 4)"
        <| async {
            let store, scopeA, scopeB = factory ()
            let! _ = seedPopulation store scopeA

            let! r = store.QueryPopulation(TestScope.resolved scopeB, level2Descending)
            let fromB = okResult "other scope" r

            Expect.isEmpty fromB.Ranked "scopeB sees none of scopeA's population"
            Expect.equal fromB.Stats PopulationStats.empty "and no trace of it in the summary"
        }

        // ── Phase 1123 — a fact query names a subject branch ──────────
        //
        // The seeded population: root, [eu], [na], [eu;fr] twice (two
        // methods), [na;us], [na;ca], [na;mx], and [eu;uk] superseded once.

        testCaseAsync "a subject branch admits the subjects under its prefix, at its depth when it names one"
        <| async {
            let store, scopeA, _ = factory ()
            let! seeded = seedPopulation store scopeA

            let read branch =
                store.Query(
                    TestScope.resolved scopeA,
                    {
                        FactQuery.all with
                            Metric = Some(MetricRef "elasticity")
                            SubjectBranch = Some branch
                    }
                )
                |> TestScope.ok

            let paths (facts: Fact list) =
                facts |> List.map _.Subject.Path |> List.sort

            let geography = SubjectBranch.ofHierarchy "geography"

            let! underEu =
                read {
                    geography with
                        PathPrefix = Some [ "eu" ]
                }

            Expect.equal
                (paths underEu)
                [ [ "eu" ]; [ "eu"; "fr" ]; [ "eu"; "fr" ]; [ "eu"; "uk" ] ]
                "the prefix's own subject and every subject under it: both competing fr heads, uk's head only"

            Expect.contains underEu seeded.UkHead "the current head of a revised lineage"
            Expect.isFalse (underEu |> List.contains seeded.UkFirst) "never the head it superseded"

            let! euChildren =
                read {
                    geography with
                        PathPrefix = Some [ "eu" ]
                        Level = Some 2
                }

            Expect.equal
                (paths euChildren)
                [ [ "eu"; "fr" ]; [ "eu"; "fr" ]; [ "eu"; "uk" ] ]
                "depth narrows the prefix"

            let! topLevel = read { geography with Level = Some 1 }
            Expect.equal (paths topLevel) [ [ "eu" ]; [ "na" ] ] "depth alone admits one level of the whole hierarchy"

            let! everyone = read geography
            Expect.hasLength everyone 9 "the whole hierarchy is every current head"

            let! elsewhere = read (SubjectBranch.ofHierarchy "org-chart")
            Expect.isEmpty elsewhere "another hierarchy holds none of them"

            let! noMember =
                read {
                    geography with
                        PathPrefix = Some [ "eu"; "de" ]
                }

            Expect.isEmpty noMember "a prefix no subject lies under matches nothing"
        }

        testCaseAsync
            "a subject branch AND-combines with a subject: inside the branch the subject's read, outside it nothing"
        <| async {
            let store, scopeA, _ = factory ()
            let! seeded = seedPopulation store scopeA

            let read prefix =
                store.Query(
                    TestScope.resolved scopeA,
                    {
                        FactQuery.forSubjectMetric seeded.UkHead.Subject (MetricRef "elasticity") with
                            SubjectBranch =
                                Some {
                                    SubjectBranch.ofHierarchy "geography" with
                                        PathPrefix = Some prefix
                                }
                    }
                )
                |> TestScope.ok

            let! inside = read [ "eu" ]
            Expect.equal inside [ seeded.UkHead ] "the subject lies in the branch"

            let! outside = read [ "na" ]
            Expect.isEmpty outside "the subject lies outside the branch"
        }

        testCaseAsync "a subject branch narrows a full history and keeps every competitor in the indicator"
        <| async {
            let store, scopeA, _ = factory ()
            let! seeded = seedPopulation store scopeA

            let branch prefix =
                Some {
                    SubjectBranch.ofHierarchy "geography" with
                        PathPrefix = Some prefix
                }

            let! history =
                store.Query(
                    TestScope.resolved scopeA,
                    {
                        FactQuery.all with
                            SubjectBranch = branch [ "eu"; "uk" ]
                            IncludeSuperseded = true
                    }
                )
                |> TestScope.ok

            Expect.equal
                (history |> List.map _.FactId |> List.sort)
                ([ seeded.UkFirst.FactId; seeded.UkHead.FactId ] |> List.sort)
                "the branch's whole lineage, superseded fact included"

            let! annotated =
                store.QueryWithCompetition(
                    TestScope.resolved scopeA,
                    {
                        FactQuery.all with
                            Metric = Some(MetricRef "elasticity")
                            SubjectBranch = branch [ "eu"; "fr" ]
                    }
                )
                |> TestScope.ok

            Expect.hasLength annotated 2 "both competing fr heads"

            for a in annotated do
                Expect.hasLength a.CompetingMethods 1 "each names the other method: a branch never splits a competition"
        }
    ]

/// The registry-directed half of the population contract (Phase 701).
/// Separate from `tests` because it needs a store constructed over a
/// metric registry: `RegistryDirection` ordering and the D19 canonical
/// selection are both *registry* facts, and a store with no registry
/// cannot exhibit either. `registryFactory` hands back a fresh
/// `(store, scopeA, scopeB)` over the supplied registry.
let populationRegistryTests (name: string) (registryFactory: IMetricRegistry -> IFactStore * string * string) =

    let metric (direction: DirectionOfBetter) (canonical: string option) : MetricDefinition = {
        ToolUp.Platform.Tests.KernelFixtures.metric "elasticity" "Elasticity" "ratio" "ratio" "N2" with
            Direction = direction
            CanonicalMethod = canonical
    }

    let registryOf (direction: DirectionOfBetter) (canonical: string option) =
        MetricRegistry.build [
            {
                Module = "test"
                Definition = metric direction canonical
            }
        ] []

    let registryDirected: PopulationQuery = {
        level2Descending with
            Ordering = RegistryDirection
    }

    testList $"{name} — IFactStore population contract (registry-directed)" [

        testCaseAsync "HigherIsBetter ranks the population best-first descending"
        <| async {
            let store, scopeA, _ = registryFactory (registryOf HigherIsBetter None)
            let! _ = seedPopulation store scopeA

            let! r = store.QueryPopulation(TestScope.resolved scopeA, registryDirected)
            let population = okResult "higher is better" r

            Expect.equal population.Direction HighestFirst "best-first is largest-first"
            Expect.equal (scalars population.Ranked) [ 99m; 60m; 30m; 20m ] "descending"
        }

        testCaseAsync "LowerIsBetter ranks the same population best-first ascending"
        <| async {
            let store, scopeA, _ = registryFactory (registryOf LowerIsBetter None)
            let! _ = seedPopulation store scopeA

            let! r = store.QueryPopulation(TestScope.resolved scopeA, registryDirected)
            let population = okResult "lower is better" r

            Expect.equal population.Direction LowestFirst "best-first is smallest-first"

            Expect.equal
                (scalars population.Ranked)
                [ 20m; 30m; 60m; 99m ]
                "the sign of 'best' is a registry fact, not a model judgment"
        }

        testCaseAsync "a Neutral metric refuses a best-first ranking rather than guessing one"
        <| async {
            let store, scopeA, _ = registryFactory (registryOf Neutral None)
            let! _ = seedPopulation store scopeA

            let! r = store.QueryPopulation(TestScope.resolved scopeA, registryDirected)
            let message = refusal "neutral" r

            Expect.stringContains message "elasticity" "the refusal names the metric"
            Expect.stringContains message "Neutral" "and the declaration that makes it unrankable"

            // The population is still perfectly readable — the caller
            // simply has to say which way is up.
            let! explicit = store.QueryPopulation(TestScope.resolved scopeA, level2Descending)
            Expect.equal (scalars (okResult "explicit" explicit).Ranked) [ 99m; 60m; 30m; 20m ] "explicit works"
        }

        testCaseAsync "the canonical method is the population default; competitors are on request (D19)"
        <| async {
            let store, scopeA, _ =
                registryFactory (registryOf HigherIsBetter (Some "computed:rollup"))

            let! seeded = seedPopulation store scopeA

            let! canonical = store.QueryPopulation(TestScope.resolved scopeA, registryDirected)
            let byCanonical = okResult "canonical" canonical

            Expect.equal
                (scalars byCanonical.Ranked)
                [ 60m; 30m; 20m ]
                "the competing estimator head is not ranked under the canonical default"

            Expect.equal byCanonical.Stats.SubjectCount 5 "every subject is still in the population"

            let! all =
                store.QueryPopulation(
                    TestScope.resolved scopeA,
                    {
                        registryDirected with
                            Methods = AllCompetingMethods
                    }
                )

            let byAll = okResult "all competing" all

            Expect.equal
                (scalars byAll.Ranked)
                [ 99m; 60m; 30m; 20m ]
                "on request every competing head ranks — competition is surfaced, never hidden"

            let! named =
                store.QueryPopulation(
                    TestScope.resolved scopeA,
                    {
                        registryDirected with
                            Methods = OneMethod(Computed("estimator", "1", "p0"))
                    }
                )

            let byName = okResult "one method" named

            Expect.equal
                (byName.Ranked |> List.map _.FactId)
                [ seeded.FrCompeting.FactId ]
                "naming a method selects exactly its lineage"
        }
    ]
// ─── The read-fault law — every executor, every read member ──────────
//
// A storage fault on any read answers `StorageFault`, never absence: a store
// that cannot read a fact must not answer as if it held fewer. The law is
// the same for every executor; each binds it with a harness over storage it
// can make fail, and the law asks every read member after the fault. A
// `StorageFault` cannot be answered vacuously — a store that answered
// `Ok []` fails — so the law needs no "before" read to be meaningful.

/// A store over storage the harness can make fail, for the read-fault law.
type FactStoreFaultHarness = {
    /// The store under test.
    Executor: IFactStore
    /// The scope it is written and read in.
    InScope: string
    /// Make every read of the store's storage fail from now on.
    Fault: unit -> unit
    /// The point read to ask, when the executor answers it from storage
    /// other than the seeded fact's (a delegated metric's table); `None`
    /// asks for the seeded fact's subject and metric.
    Point: FactQuery option
    /// The population read to ask, likewise; `None` ranks the seeded
    /// fact's metric over its hierarchy, descending.
    Population: PopulationQuery option
}

/// An `IBlobStorage` over another whose every read fails once `Fault` is
/// called — the storage a blob-backed executor's harness makes fail.
type FaultableBlobStorage(inner: ToolUp.Platform.BlobStorage.IBlobStorage) =
    let mutable faulted = false

    /// Fail every download from now on.
    member _.Fault() = faulted <- true

    interface ToolUp.Platform.BlobStorage.IBlobStorage with
        member _.CanComposeFrom = false

        member _.ComposeFrom(_, _, _) =
            ToolUp.Platform.BlobStorage.composeNotSupported "test double"

        member _.Upload(container, blobName, content) =
            inner.Upload(container, blobName, content)

        member _.Download(container, blobName) = async {
            if faulted then
                return Error "injected storage fault"
            else
                return! inner.Download(container, blobName)
        }

        member _.DownloadRange(container, blobName, offset, length) = async {
            if faulted then
                return Error "injected storage fault"
            else
                return! inner.DownloadRange(container, blobName, offset, length)
        }

        member _.Delete(container, blobName) = inner.Delete(container, blobName)
        member _.List(container, prefix) = inner.List(container, prefix)
        member _.Exists(container, blobName) = inner.Exists(container, blobName)
        member _.GetMetadata(container, blobName) = inner.GetMetadata(container, blobName)

        member _.Erase(container, prefix, policy, dryRun) =
            inner.Erase(container, prefix, policy, dryRun)

let readFaultTests (name: string) (harness: unit -> FactStoreFaultHarness) =
    let faulted (label: string) (answer: Async<Result<'T, FactStoreError>>) = async {
        match! answer with
        | Error(FactStoreError.StorageFault _) -> ()
        | Error other ->
            failtestf "%s: a read over failed storage is a StorageFault, got %s" label (FactStoreError.describe other)
        | Ok _ -> failtestf "%s: a read over failed storage answered as if it held what it could read" label
    }

    testList $"IFactStore read-fault law — {name}" [
        testCaseAsync "a storage fault on every read member answers StorageFault, never absence"
        <| async {
            let h = harness ()
            let! seeded = assertOk "seed" h.Executor h.InScope (draft "uk" "revenue" "sha256:aa" 100m)
            let scope = TestScope.resolved h.InScope

            let point =
                h.Point
                |> Option.defaultValue (FactQuery.forSubjectMetric seeded.Subject seeded.Metric)

            let population =
                h.Population
                |> Option.defaultValue {
                    PopulationQuery.create seeded.Metric seeded.Subject.Hierarchy with
                        Ordering = Descending
                }

            h.Fault()

            do! h.Executor.Get(scope, seeded.FactId) |> faulted "Get"
            do! h.Executor.Query(scope, point) |> faulted "Query"
            do! h.Executor.QueryWithCompetition(scope, point) |> faulted "QueryWithCompetition"

            do!
                h.Executor.QuerySupersessionChain(scope, seeded.FactId)
                |> faulted "QuerySupersessionChain"

            do! h.Executor.QueryPopulation(scope, population) |> faulted "QueryPopulation"
        }
    ]

// ─── The integrity law — a stored fact the store cannot trust ───────
//
// A stored fact whose bytes no longer read as its own fact answers
// `IntegrityFault` naming it, on every read member that reads it and on a
// write that reads it first — never `StorageFault`, which says a retry may
// pass, and never absence. The read-fault law above holds the other half: a
// store that cannot be reached still answers `StorageFault`.

/// The input the integrity law's fact is seeded with, as its stored bytes
/// carry it, and the input a harness writes over it. An input is in the
/// fact's id (a computed fact's value is not), so the bytes still decode and
/// the content no longer gives the id they state.
[<Literal>]
let IntegritySeedInput = "sha256:5eed"

[<Literal>]
let IntegrityTamperedInput = "sha256:dead"

/// A stored fact's text with its seeded input written over, as a harness
/// damages it.
let tamper (text: string) : string =
    if not (text.Contains IntegritySeedInput) then
        failtestf "the stored fact does not carry the seeded input %s: %s" IntegritySeedInput text

    text.Replace(IntegritySeedInput, IntegrityTamperedInput)

/// Write a stored blob over with what `rewrite` makes of its text, as a
/// harness over blob storage damages a fact.
let rewriteBlob
    (storage: ToolUp.Platform.BlobStorage.IBlobStorage)
    (scope: string)
    (name: string)
    (rewrite: string -> string)
    : unit =
    let text =
        match storage.Download(scope, name) |> Async.RunSynchronously with
        | Ok bytes -> Text.Encoding.UTF8.GetString bytes
        | Error e -> failtestf "the stored blob %s did not download: %s" name e

    match
        storage.Upload(scope, name, Text.Encoding.UTF8.GetBytes(rewrite text))
        |> Async.RunSynchronously
    with
    | Ok _ -> ()
    | Error e -> failtestf "the damaged blob %s did not upload: %s" name e

/// Write a stored blob over with its tampered text (`tamper`).
let damageBlob (storage: ToolUp.Platform.BlobStorage.IBlobStorage) (scope: string) (name: string) : unit =
    rewriteBlob storage scope name tamper

/// A store whose stored fact the harness can damage, for the integrity law.
type FactStoreDamageHarness = {
    /// The store under test.
    DamagedStore: IFactStore
    /// The scope it is written and read in.
    DamagedScope: string
    /// Write the stored text of the fact with this id over with what the
    /// function makes of it, under the same key.
    Rewrite: string -> (string -> string) -> unit
}

/// The id no fact the integrity law seeds has: a link to it names nothing.
let private unknownFactId = String('e', 64)

let integrityFaultTests (name: string) (harness: unit -> FactStoreDamageHarness) =
    let damagedAs (cls: RefusalClass) (label: string) (factId: string) (answer: Async<Result<'T, FactStoreError>>) = async {
        match! answer with
        | Error(FactStoreError.IntegrityFault(named, found)) ->
            Expect.equal named factId (sprintf "%s: the fault names the damaged fact" label)
            Expect.equal found.Class cls (sprintf "%s: and says what was found" label)
        | Error other ->
            failtestf "%s: a damaged fact is an IntegrityFault, got %s" label (FactStoreError.describe other)
        | Ok _ -> failtestf "%s: a read over a damaged fact answered as if it could trust it" label
    }

    let damaged label factId (answer: Async<Result<'T, FactStoreError>>) =
        damagedAs RefusalClass.FactIdMismatch label factId answer

    // The stored text of a fact, read through the harness's own rewrite.
    let storedText (h: FactStoreDamageHarness) (factId: string) =
        let mutable text = ""

        h.Rewrite factId (fun stored ->
            text <- stored
            stored)

        text

    testList $"IFactStore integrity law — {name}" [
        testCaseAsync "a damaged stored fact answers IntegrityFault naming it, on every read member and on a write"
        <| async {
            let h = harness ()
            let seed = draft "uk" "revenue" IntegritySeedInput 100m
            let! seeded = assertOk "seed" h.DamagedStore h.DamagedScope seed
            let! beside = assertOk "seed beside" h.DamagedStore h.DamagedScope (draft "fr" "revenue" "sha256:ab" 5m)
            let scope = TestScope.resolved h.DamagedScope
            let point = FactQuery.forSubjectMetric seeded.Subject seeded.Metric

            h.Rewrite seeded.FactId tamper

            do! h.DamagedStore.Get(scope, seeded.FactId) |> damaged "Get" seeded.FactId
            do! h.DamagedStore.Query(scope, point) |> damaged "Query" seeded.FactId

            do!
                h.DamagedStore.QueryWithCompetition(scope, point)
                |> damaged "QueryWithCompetition" seeded.FactId

            do!
                h.DamagedStore.QuerySupersessionChain(scope, seeded.FactId)
                |> damaged "QuerySupersessionChain" seeded.FactId

            do!
                h.DamagedStore.Assert(scope, seed)
                |> damaged "Assert (a replay of the damaged fact)" seeded.FactId

            match! h.DamagedStore.Get(scope, beside.FactId) with
            | Ok(Some read) -> Expect.equal read beside "a fact beside the damaged one reads as it did"
            | other -> failtestf "a fact beside the damaged one did not read: %A" other
        }

        testCaseAsync "a fact stored under another fact's id answers IntegrityFault naming the id it is held under"
        <| async {
            let h = harness ()
            let! kept = assertOk "seed" h.DamagedStore h.DamagedScope (draft "uk" "revenue" "sha256:ab" 100m)
            let! held = assertOk "seed held" h.DamagedStore h.DamagedScope (draft "fr" "revenue" "sha256:cd" 5m)
            let scope = TestScope.resolved h.DamagedScope
            let keptText = storedText h kept.FactId

            // The bytes are a whole, verifiable fact: just not the one the key names.
            h.Rewrite held.FactId (fun _ -> keptText)

            do! h.DamagedStore.Get(scope, held.FactId) |> damaged "Get" held.FactId

            do!
                h.DamagedStore.Query(scope, FactQuery.forSubjectMetric held.Subject held.Metric)
                |> damaged "Query" held.FactId

            do! h.DamagedStore.Query(scope, FactQuery.all) |> damaged "Query (all)" held.FactId

            do!
                h.DamagedStore.QuerySupersessionChain(scope, held.FactId)
                |> damaged "QuerySupersessionChain" held.FactId

            match! h.DamagedStore.Get(scope, kept.FactId) with
            | Ok(Some read) -> Expect.equal read kept "the fact the bytes are still reads under its own id"
            | other -> failtestf "the fact under its own id did not read: %A" other
        }

        testCaseAsync
            "a supersession chain whose link does not name its predecessor answers IntegrityFault naming the fact whose link breaks"
        <| async {
            let h = harness ()
            let! first = assertOk "first" h.DamagedStore h.DamagedScope (draft "uk" "revenue" "sha256:a1" 1m)
            let! second = assertOk "second" h.DamagedStore h.DamagedScope (draft "uk" "revenue" "sha256:a2" 2m)
            let! third = assertOk "third" h.DamagedStore h.DamagedScope (draft "uk" "revenue" "sha256:a3" 3m)
            let scope = TestScope.resolved h.DamagedScope

            Expect.equal third.Supersedes (Some second.FactId) "seeded as one linear lineage"

            let relink (from: string) (into: string) (text: string) =
                if not (text.Contains from) then
                    failtestf "the stored fact does not name %s: %s" from text

                text.Replace(from, into)

            // A fork, as two writers that read the same head leave one: the
            // third supersedes the first, where its lineage's head was the second.
            h.Rewrite third.FactId (relink second.FactId first.FactId)

            do!
                h.DamagedStore.QuerySupersessionChain(scope, first.FactId)
                |> damagedAs RefusalClass.SupersedesNotHead "a fork" third.FactId

            // A link to a fact the lineage does not hold.
            h.Rewrite third.FactId (relink first.FactId unknownFactId)

            do!
                h.DamagedStore.QuerySupersessionChain(scope, second.FactId)
                |> damagedAs RefusalClass.SupersedesUnknown "a link to nothing" third.FactId

            // The link is not in the id, so the fact itself still reads: a point
            // read answers what is stored, and only the chain names the break.
            match! h.DamagedStore.Get(scope, third.FactId) with
            | Ok(Some read) ->
                Expect.equal read.Supersedes (Some unknownFactId) "the point read answers the stored fact"
            | other -> failtestf "the relinked fact did not read by id: %A" other
        }
    ]

// ─── Differential pack — two implementations, one answer (Phase 888) ─
//
// The contract packs above hold one store to the laws. This one holds a
// CANDIDATE store to a REFERENCE store: one seeded fact base, asserted
// through both under the same deterministic clock, then every query shape
// compared value for value — the Phase 702 population matrix, a point-read
// matrix over every clause the seed can distinguish (subject × metric ×
// period × method × history × visibility instant), every supersession
// chain and every fact by id.
//
// What is normalised, and why: a point read's listing is ordered by
// (hierarchy, metric, period start) under the contract, and ties are left
// to the implementation — so both listings are compared re-sorted with the
// content address as the tiebreak, and each is separately required to be
// in the contract's order. A competition indicator is a set rendered as a
// list, so it is compared sorted. Nothing else is normalised: population
// results, chains and facts compare exactly.
//
// What it no longer has to establish is that the two stores WRITE alike:
// both execute `FactWrite.plan`, and the plan law at the head of `tests`
// holds each store to it. It stays for the reads — the population matrix,
// the point-read matrix and the chains — which no write plan governs, and
// for which SQL and an in-memory pipeline remain two implementations.

/// A deterministic, strictly-increasing clock — identical sequences give
/// both stores identical transaction times.
let private differentialClock () : unit -> DateTime =
    let current = ref (DateTime(2026, 8, 1, 0, 0, 0, DateTimeKind.Utc))

    fun () ->
        let value = current.Value
        current.Value <- value.AddSeconds 1.0
        value

let private differentialRegistry: IMetricRegistry =
    MetricRegistry.build [
        {
            Module = "test"
            Definition = {
                metric "elasticity" "Elasticity" "ratio" "ratio" "N2" with
                    Direction = HigherIsBetter
                    CanonicalMethod = Some "computed:rollup"
            }
        }
    ] []

let private q3Differential: TemporalExtent =
    period (Instant.toDateTime q2.To) ((Instant.toDateTime q2.To).AddMonths 3) (Some "Q3-2026")

let private unmarkedDifferential: TemporalExtent =
    period (DateTime(2026, 1, 1)) (DateTime(2026, 2, 1)) None

let private localDifferential: TemporalExtent =
    period (DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Local)) (DateTime(2026, 4, 1, 0, 0, 0, DateTimeKind.Local)) None

let private rollupMethod = Computed("rollup", "1", "p0")
let private estimatorMethod = Computed("estimator", "1", "p0")

/// Paths carrying every character a key, a path or a separator could trip
/// on, and the empty segment.
let private awkwardDifferentialPath = [ "a/b"; ""; "c>d"; "x|y"; "100%"; "é"; "we>ird\tta\\b\nnl" ]

let private differentialDraft
    (path: string list)
    (metric: string)
    (method': MethodRef)
    (value: FactValue)
    (inputHash: string)
    : FactDraft =
    {
        Subject = { Hierarchy = "geography"; Path = path }
        Metric = MetricRef metric
        Value = value
        Period = q2
        Method = method'
        Evidence = {
            ResultRef = None
            InputHashes = [ inputHash ]
            TriggerRef = None
        }
        Confidence = None
        Disclosure = Disclosure.Surfaceable
    }

/// The seed: the Phase 702 population (supersession, competition, the
/// non-comparable shapes, a second depth, a neighbouring metric, awkward
/// and empty path segments, equal magnitudes at different scales) plus the
/// Phase 890 point-read shapes (several periods, unmarked and local-kind
/// periods, supersession within each), one draft at a time — then a batch
/// carrying one lineage twice. A draft the write path refuses (a path
/// segment holding `>` or `|`, an empty one) is put at rest instead, as an
/// earlier store left it (`seedDifferential`).
let private differentialDrafts: FactDraft list = [
    for i in 0..5 do
        differentialDraft
            [ "eu"; sprintf "sku-%06d" i ]
            "elasticity"
            rollupMethod
            (scalar (decimal (10 * i)))
            (sprintf "h%d" i)
    differentialDraft [ "eu"; "sku-000000" ] "elasticity" rollupMethod (scalar 95m) "h0-v2"
    differentialDraft [ "eu"; "sku-000001" ] "elasticity" (HumanAsserted "cfo") (scalar 77m) "cfo-1"
    differentialDraft [ "eu"; "sku-000006" ] "elasticity" rollupMethod (Absent "no data loaded") "h6"
    differentialDraft [ "eu"; "sku-000007" ] "elasticity" rollupMethod (Categorical "n/a") "h7"
    differentialDraft
        [ "eu"; "sku-000008" ]
        "elasticity"
        rollupMethod
        (Interval(DecimalText.ofDecimal 1m, DecimalText.ofDecimal 2m))
        "h8"
    differentialDraft [ "eu" ] "elasticity" rollupMethod (scalar 500m) "hroot"
    differentialDraft [ "eu"; "sku-000000" ] "revenue" rollupMethod (scalar 1234m) "rev0"
    differentialDraft [ "eu"; "we>ird\tta\\b\nnl" ] "elasticity" rollupMethod (scalar 42m) "hodd"
    differentialDraft [ "eu"; "" ] "elasticity" rollupMethod (scalar 43.0m) "hempty"
    differentialDraft [ "eu"; "sku-000009" ] "elasticity" rollupMethod (scalar 43.00m) "htie"
    differentialDraft [ "uk" ] "revenue" rollupMethod (scalar 1m) "uk-q2-v1"
    differentialDraft [ "uk" ] "revenue" rollupMethod (scalar 2m) "uk-q2-v2"
    differentialDraft [ "uk" ] "revenue" estimatorMethod (scalar 3m) "uk-q2-est"
    {
        differentialDraft [ "uk" ] "revenue" rollupMethod (scalar 4m) "uk-q3" with
            Period = q3Differential
    }
    {
        differentialDraft [ "uk" ] "revenue" rollupMethod (scalar 5m) "uk-un-v1" with
            Period = unmarkedDifferential
    }
    {
        differentialDraft [ "uk" ] "revenue" rollupMethod (scalar 6m) "uk-un-v2" with
            Period = unmarkedDifferential
    }
    {
        differentialDraft [ "uk" ] "revenue" rollupMethod (scalar 7m) "uk-loc" with
            Period = localDifferential
    }
    differentialDraft [ "uk" ] "cost" rollupMethod (scalar 8m) "uk-cost"
    differentialDraft [ "fr" ] "revenue" rollupMethod (scalar 9m) "fr-q2"
    differentialDraft awkwardDifferentialPath "revenue" rollupMethod (scalar 10m) "awk-v1"
    differentialDraft awkwardDifferentialPath "revenue" rollupMethod (scalar 11m) "awk-v2"
    differentialDraft [ "de" ] "elasticity" rollupMethod (scalar 12m) "de-rollup"
    differentialDraft [ "de" ] "elasticity" estimatorMethod (scalar 13m) "de-est"
    // An idempotent replay — no new fact and no clock read, in either store.
    differentialDraft [ "fr" ] "revenue" rollupMethod (scalar 9m) "fr-q2"
]

let private differentialBatch: FactDraft list = [
    differentialDraft [ "eu"; "sku-000003" ] "elasticity" rollupMethod (scalar 999m) "h3-v2"
    differentialDraft [ "eu"; "sku-000003" ] "elasticity" rollupMethod (scalar 998m) "h3-v3"
    differentialDraft [ "eu"; "sku-000004" ] "elasticity" (HumanAsserted "cfo") (scalar 61m) "cfo-4"
    differentialDraft [ "eu"; "sku-000010" ] "elasticity" rollupMethod (scalar 88m) "h10"
    differentialDraft [ "eu"; "sku-000002" ] "elasticity" rollupMethod (scalar 20m) "h2"
]

/// Assert the seed's drafts in order, putting each run of consecutive
/// drafts the write path refuses at rest in one step, each at the next
/// reading of the store's own `clock` — what an assert would have stamped —
/// so every fact, and every transaction time after it, is what the store
/// held before the kernel refused those tokens.
let private seedDifferential (h: FactStoreAtRest) (clock: unit -> DateTime) : Async<Fact list * BatchAssertReceipt> = async {
    let written = ResizeArray<Fact>()
    let pending = ResizeArray<FactDraft>()

    let flush () = async {
        if pending.Count > 0 then
            let facts = AtRest.facts clock (List.ofSeq pending)
            pending.Clear()
            do! h.SeedAtRest facts
            written.AddRange facts
    }

    for d in differentialDrafts do
        if List.isEmpty (FactDraft.defects d) then
            do! flush ()
            let! f = assertOk "differential seed" h.Target h.TargetScope d
            written.Add f
        else
            pending.Add d

    do! flush ()
    let! receipt = assertBatchOk "differential batch" h.Target h.TargetScope differentialBatch
    return List.ofSeq written, receipt
}

/// The Phase 702 population matrix, plus the shapes the seed adds.
let private populationMatrix: (string * PopulationQuery) list =
    let baseQuery = PopulationQuery.create (MetricRef "elasticity") "geography"
    let level2 = { baseQuery with Level = Some 2 }

    let noWhen =
        period (DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc)) (DateTime(2020, 2, 1, 0, 0, 0, DateTimeKind.Utc)) None

    [
        "registry-directed, default top-k", level2
        "explicit descending", { level2 with Ordering = Descending }
        "explicit ascending", { level2 with Ordering = Ascending }
        "every depth", { baseQuery with Ordering = Descending }
        "root level",
        {
            baseQuery with
                Level = Some 0
                Ordering = Descending
        }
        "path prefix",
        {
            level2 with
                Ordering = Descending
                PathPrefix = Some [ "eu" ]
        }
        "empty path prefix",
        {
            baseQuery with
                Ordering = Descending
                PathPrefix = Some []
        }
        "path prefix matching nothing",
        {
            baseQuery with
                Ordering = Descending
                PathPrefix = Some [ "apac" ]
        }
        "path any-of",
        {
            baseQuery with
                Ordering = Descending
                PathAnyOf = Some [ [ "eu"; "sku-000003" ]; [ "eu"; "sku-000010" ]; [ "apac" ] ]
        }
        "path any-of naming no prefix",
        {
            baseQuery with
                Ordering = Descending
                PathAnyOf = Some []
        }
        "path exclusion",
        {
            level2 with
                Ordering = Descending
                PathExclude = Some [ [ "eu"; "sku-000003" ] ]
        }
        "path exclusion inside a prefix",
        {
            baseQuery with
                Ordering = Ascending
                PathPrefix = Some [ "eu" ]
                PathExclude = Some [ [ "eu"; "sku-000004" ]; [ "eu"; "sku-000002" ] ]
        }
        "path any-of over awkward segments",
        {
            baseQuery with
                Ordering = Descending
                PathAnyOf = Some [ awkwardDifferentialPath; [ "uk" ]; [ "eu"; "" ] ]
        }
        "path exclusion of awkward segments",
        {
            baseQuery with
                Ordering = Descending
                PathExclude = Some [ awkwardDifferentialPath; [ "eu"; "" ] ]
        }
        "path exclusion of everything",
        {
            level2 with
                Ordering = Descending
                PathExclude = Some [ [] ]
        }
        "threshold AtLeast",
        {
            level2 with
                Ordering = Descending
                Threshold = Some(AtLeast 30m)
        }
        "threshold AtMost",
        {
            level2 with
                Ordering = Ascending
                Threshold = Some(AtMost 43m)
        }
        "threshold Between",
        {
            level2 with
                Ordering = Ascending
                Threshold = Some(Between(20m, 50m))
        }
        "threshold excluding everything",
        {
            level2 with
                Ordering = Ascending
                Threshold = Some(AtMost -1m)
        }
        "threshold over all competing methods",
        {
            level2 with
                Ordering = Descending
                Methods = AllCompetingMethods
                Threshold = Some(AtLeast 50m)
        }
        "top-k of one",
        {
            level2 with
                Ordering = Descending
                TopK = 1
        }
        "top-k of zero clamps up",
        {
            level2 with
                Ordering = Descending
                TopK = 0
        }
        "top-k above the ceiling",
        {
            level2 with
                Ordering = Descending
                TopK = PopulationQuery.MaxTopK * 4
        }
        "all competing methods",
        {
            level2 with
                Ordering = Descending
                Methods = AllCompetingMethods
        }
        "one named method",
        {
            level2 with
                Ordering = Descending
                Methods = OneMethod(HumanAsserted "cfo")
        }
        "period overlapping",
        {
            level2 with
                Ordering = Descending
                PeriodOverlaps = Some q2
        }
        "period overlapping nothing",
        {
            level2 with
                Ordering = Descending
                PeriodOverlaps = Some noWhen
        }
        "another hierarchy",
        {
            baseQuery with
                Hierarchy = "nowhere"
                Ordering = Descending
        }
        "a neighbouring metric",
        {
            PopulationQuery.create (MetricRef "revenue") "geography" with
                Ordering = Descending
        }
        "a registry-directed refusal", PopulationQuery.create (MetricRef "revenue") "geography"
    ]

/// The point-read matrix: every subject × metric × period clause × method
/// clause × history flag × visibility instant the seed distinguishes, and
/// the whole-scope reads.
let private pointMatrix (instants: DateTime list) : FactQuery list = [
    let paths = [
        [ "uk" ]
        [ "fr" ]
        awkwardDifferentialPath
        [ "de" ]
        [ "eu"; "sku-000003" ]
        [ "nobody" ]
    ]

    let periods = [
        None
        Some q2
        Some q3Differential
        Some unmarkedDifferential
        Some localDifferential
    ]

    let asOfs = None :: (instants |> List.map Some)

    for path in paths do
        for metric in [ "revenue"; "cost"; "elasticity" ] do
            for period in periods do
                for method' in [ None; Some rollupMethod; Some estimatorMethod ] do
                    for history in [ false; true ] do
                        for asOf in asOfs do
                            yield {
                                Subject = Some { Hierarchy = "geography"; Path = path }
                                SubjectBranch = None
                                Metric = Some(MetricRef metric)
                                PeriodOverlaps = period
                                Method = method'
                                AsOf = asOf
                                IncludeSuperseded = history
                            }

    // Phase 1123 — the subject-branch clause, alone and beside a subject,
    // through every read model (the metric-only current-heads shape is the
    // one the blob store answers from its surface rows).
    let branches = [
        SubjectBranch.ofHierarchy "geography"
        {
            SubjectBranch.ofHierarchy "geography" with
                PathPrefix = Some [ "eu" ]
        }
        {
            SubjectBranch.ofHierarchy "geography" with
                Level = Some 1
        }
        {
            SubjectBranch.ofHierarchy "geography" with
                PathPrefix = Some awkwardDifferentialPath
                Level = Some(List.length awkwardDifferentialPath)
        }
        SubjectBranch.ofHierarchy "org-chart"
    ]

    for branch in branches do
        for metric in [ None; Some(MetricRef "revenue"); Some(MetricRef "elasticity") ] do
            for period in periods do
                for history in [ false; true ] do
                    for asOf in asOfs do
                        yield {
                            FactQuery.all with
                                SubjectBranch = Some branch
                                Metric = metric
                                PeriodOverlaps = period
                                IncludeSuperseded = history
                                AsOf = asOf
                        }

        yield {
            FactQuery.forSubjectMetric
                {
                    Hierarchy = "geography"
                    Path = [ "uk" ]
                }
                (MetricRef "revenue") with
                SubjectBranch = Some branch
        }

    for history in [ false; true ] do
        for asOf in asOfs do
            yield {
                FactQuery.all with
                    IncludeSuperseded = history
                    AsOf = asOf
            }

            yield {
                FactQuery.all with
                    Metric = Some(MetricRef "elasticity")
                    IncludeSuperseded = history
                    AsOf = asOf
            }
]

let private listingKey (f: Fact) =
    f.Subject.Hierarchy, f.Metric.Value, f.Period.From

let private byListingThenId (a: Fact) (b: Fact) =
    match compare (listingKey a) (listingKey b) with
    | 0 -> String.CompareOrdinal(a.FactId, b.FactId)
    | c -> c

let private expectContractOrder (label: string) (facts: Fact list) =
    Expect.equal (facts |> List.map listingKey) (facts |> List.map listingKey |> List.sort) label

/// Hold `candidate` to `reference` over one seeded fact base and every
/// query shape (Phase 888). Each factory builds a FRESH store over the
/// supplied registry and clock, and returns it with a scope to seed and a
/// way to put facts in that scope at rest.
let differentialTests
    (name: string)
    (referenceFactory: IMetricRegistry option -> (unit -> DateTime) -> FactStoreAtRest)
    (candidateFactory: IMetricRegistry option -> (unit -> DateTime) -> FactStoreAtRest)
    =

    let bothOver (registry: IMetricRegistry option) = async {
        let referenceClock = differentialClock ()
        let candidateClock = differentialClock ()
        let referenceHarness = referenceFactory registry referenceClock
        let candidateHarness = candidateFactory registry candidateClock

        let reference, referenceScope =
            referenceHarness.Target, referenceHarness.TargetScope

        let candidate, candidateScope =
            candidateHarness.Target, candidateHarness.TargetScope

        let! referenceFacts, referenceReceipt = seedDifferential referenceHarness referenceClock
        let! candidateFacts, candidateReceipt = seedDifferential candidateHarness candidateClock

        Expect.equal candidateFacts referenceFacts "the seed wrote the same facts, with the same transaction times"
        Expect.equal candidateReceipt referenceReceipt "the batch settled identically, digest included"

        return reference, referenceScope, candidate, candidateScope, referenceFacts
    }

    let comparePopulation (registry: IMetricRegistry option) = async {
        let! reference, referenceScope, candidate, candidateScope, facts = bothOver registry
        let midpoint = Instant.toDateTime facts[12].AsOf

        let queries =
            populationMatrix
            @ (populationMatrix
               |> List.map (fun (label, q) -> label + " (as of the seed's midpoint)", PopulationQuery.asOf midpoint q))

        for label, query in queries do
            let! expected = reference.QueryPopulation(TestScope.resolved referenceScope, query)
            let! actual = candidate.QueryPopulation(TestScope.resolved candidateScope, query)
            Expect.equal actual expected (sprintf "%s — population '%s' answers identically" name label)
    }

    let comparePoints (registry: IMetricRegistry option) = async {
        let! reference, referenceScope, candidate, candidateScope, facts = bothOver registry

        let instants =
            [ facts[0].AsOf; facts[13].AsOf; facts[20].AsOf ] |> List.map Instant.toDateTime

        let renderCompetition (xs: FactWithCompetition list) =
            xs
            |> List.sortWith (fun a b -> byListingThenId a.Fact b.Fact)
            |> List.map (fun x -> x.Fact, List.sort x.CompetingMethods)

        for query in pointMatrix instants do
            let! expected = reference.Query(TestScope.resolved referenceScope, query) |> TestScope.ok
            let! actual = candidate.Query(TestScope.resolved candidateScope, query) |> TestScope.ok
            expectContractOrder (sprintf "%s — Query listing order for %A" name query) actual

            Expect.equal
                (List.sortWith byListingThenId actual)
                (List.sortWith byListingThenId expected)
                (sprintf "%s — Query agrees for %A" name query)

            let! expectedC =
                reference.QueryWithCompetition(TestScope.resolved referenceScope, query)
                |> TestScope.ok

            let! actualC =
                candidate.QueryWithCompetition(TestScope.resolved candidateScope, query)
                |> TestScope.ok

            Expect.equal
                (renderCompetition actualC)
                (renderCompetition expectedC)
                (sprintf "%s — QueryWithCompetition agrees for %A" name query)

        let! everything =
            reference.Query(
                TestScope.resolved referenceScope,
                {
                    FactQuery.all with
                        IncludeSuperseded = true
                }
            )
            |> TestScope.ok

        Expect.isGreaterThan (List.length everything) 30 "the whole-history read saw the whole seed"

        for f in everything do
            let! expectedChain =
                reference.QuerySupersessionChain(TestScope.resolved referenceScope, f.FactId)
                |> TestScope.ok

            let! actualChain =
                candidate.QuerySupersessionChain(TestScope.resolved candidateScope, f.FactId)
                |> TestScope.ok

            Expect.equal actualChain expectedChain (sprintf "%s — the chain of %s agrees" name f.FactId)

            let! got = candidate.Get(TestScope.resolved candidateScope, f.FactId) |> TestScope.ok
            Expect.equal got (Some f) (sprintf "%s — Get %s agrees" name f.FactId)

        let! unknown =
            candidate.QuerySupersessionChain(TestScope.resolved candidateScope, "no-such-fact")
            |> TestScope.ok

        Expect.isEmpty unknown "an unknown id has no chain"
    }

    testList $"{name} — differential against the reference store (Phase 888)" [
        testCaseAsync "every population shape answers identically (registry with a canonical method)"
        <| comparePopulation (Some differentialRegistry)

        testCaseAsync "every population shape answers identically (no registry)"
        <| comparePopulation None

        testCaseAsync "every point read, competition indicator, chain and id answers identically (registry)"
        <| comparePoints (Some differentialRegistry)

        testCaseAsync "every point read, competition indicator, chain and id answers identically (no registry)"
        <| comparePoints None
    ]