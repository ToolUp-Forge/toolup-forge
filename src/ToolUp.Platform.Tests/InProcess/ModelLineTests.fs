// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.InProcess.ModelLineTests

open System
open Expecto
open ToolUp.Platform
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.Infra.DataObjectStore
open ToolUp.Platform.Infra
open ToolUp.Platform.Testing
open ToolUp.Platform.Tests.Contracts
open ToolUp.Platform.Tests.Contracts.InMemoryBlobStorage

let private inMemorySubject () : IModelLineStoreContract.Subject =
    let store = InMemoryModelLineStore() :> IModelLineStore

    {
        Store = store
        Reopen = fun () -> store
    }

let private blobSubject () : IModelLineStoreContract.Subject =
    let blob = InMemoryBlobStorage() :> IBlobStorage

    let open' () =
        BlobModelLineStore(DataObjectStore(blob) :> IDataObjectStore) :> IModelLineStore

    { Store = open' (); Reopen = open' }

/// Both stores, each bound to the shared pack.
let contractTests =
    testList "ModelLine — stores" [
        IModelLineStoreContract.tests "in-memory" inMemorySubject
        IModelLineStoreContract.tests "blob" blobSubject
    ]

let private t0 = DateTimeOffset(2026, 11, 1, 9, 0, 0, TimeSpan.Zero)

/// A registry holding approved artifacts for `specs`, a line store, and a
/// clock the case advances by hand.
let private fixture (specs: string list) = async {
    let dataObjects = DataObjectStore(InMemoryBlobStorage()) :> IDataObjectStore
    let audit = TestAuditLog()
    let registry = BlobModelRegistry.create dataObjects audit
    let mutable now = t0

    let! keys =
        specs
        |> List.map (fun spec -> async {
            let key = FitCompositeKey.compute spec "team-1/sales@v1" 1L "reference" "1.0.0"

            let outcome: FitOutcome = {
                CompositeKey = key
                ArtifactRef = {
                    ArtifactId = key.Hash
                    ContentHash = "content-" + key.Hash
                    ByteLength = 1L
                }
                Diagnostics = Map.empty
                DiagnosticUnits = Map.empty
                GateVerdicts = []
                DurationMs = 0L
                CostUnits = 0.0
            }

            let! _ = registry.Register("team-1", outcome, "alice", Map.empty, "")
            let! _ = registry.TransitionStatus("team-1", key.Hash, ModelArtifactStatus.Approved, Owner, UserId "alice")
            return key.Hash
        })
        |> Async.Sequential

    let deps = {
        Registry = registry
        Lines = InMemoryModelLineStore() :> IModelLineStore
        Audit = audit
        Now = fun () -> now
    }

    return deps, Array.toList keys, (fun (at: DateTimeOffset) -> now <- at)
}

let private alice = ModelTransitionAuthor.LocalUser(UserId "alice", Owner)

let private promote deps key author reason =
    ModelLines.promote deps "team-1" ModelTransitionAuthority.full {
        Line = "sales-forecast"
        ArtifactKey = key
        Author = author
        Reason = reason
    }

let private landed =
    function
    | Ok(line: ModelLine) -> line
    | Error r -> failtestf "expected the act to land; got %s" (ModelLineRefusal.describe r)

/// The line-change rows the deps' audit log holds, oldest first.
let private lineRows (deps: ModelLineDeps) : ModelLineChangedPayload list =
    (deps.Audit :?> TestAuditLog).Events |> List.choose ModelLineAudit.tryRead

let private resolved deps (asOf: DateTimeOffset) = async {
    match! ModelLines.resolve deps "team-1" "sales-forecast" asOf with
    | Ok resolution -> return resolution
    | Error r -> return failtestf "resolution refused: %s" (ModelLineRefusal.describe r)
}

let tests =
    testList "ModelLine — lines" [

        testCase "a line name is letters, digits, '.', '_' and '-'"
        <| fun () ->
            Expect.isNone (ModelLine.nameProblem "sales.weekly_forecast-2") "an ordinary name"

            for bad in
                [
                    ""
                    "sales forecast"
                    "sales@v1"
                    "team:sales"
                    String('a', 129)
                    "prévision"
                ] do
                Expect.isSome (ModelLine.nameProblem bad) $"'{bad}' is refused"

        testCaseAsync "a line resolves to its current artifact, and an earlier instant to the artifact current then"
        <| async {
            let! deps, keys, setNow = fixture [ "spec-a"; "spec-b" ]
            let a, b = keys.[0], keys.[1]

            let! _ = promote deps a alice (Some "first")
            setNow (t0.AddDays 7.0)
            let! _ = promote deps b alice (Some "refit")

            let! before = resolved deps (t0.AddDays -1.0)
            let! first = resolved deps (t0.AddDays 3.0)
            let! latest = resolved deps (t0.AddDays 8.0)

            match before with
            | ModelLineResolution.NoCurrentArtifact(_, _, ModelLineVacancy.NotYetPromoted) -> ()
            | other -> failtestf "before the first promotion the line is stated empty; got %A" other

            Expect.equal (ModelLineResolution.artifactKey first) (Some a) "the artifact current at the earlier instant"
            Expect.equal (ModelLineResolution.artifactKey latest) (Some b) "the current artifact"

            match latest with
            | ModelLineResolution.Resolved(line, asOf, _, promotion) ->
                Expect.equal line "sales-forecast" "the resolution names the line"
                Expect.equal asOf (t0.AddDays 8.0) "and the instant it was asked at"
                Expect.equal promotion.Reason "refit" "and the promotion that made it current"
            | other -> failtestf "expected a resolution; got %A" other
        }

        testCaseAsync
            "a rollback is a promotion of an earlier artifact, recorded like any other, and the displaced artifact stays approved"
        <| async {
            let! deps, keys, setNow = fixture [ "spec-a"; "spec-b" ]
            let a, b = keys.[0], keys.[1]

            let! _ = promote deps a alice None
            setNow (t0.AddDays 1.0)
            let! _ = promote deps b alice None
            setNow (t0.AddDays 2.0)
            let! rolledBack = promote deps a (ModelTransitionAuthor.PeerActor("peer-1", "bob")) (Some "rollback")
            let line = landed rolledBack

            Expect.equal (line.History |> List.map _.ArtifactKey) [ a; b; a ] "every promotion is in the history"

            Expect.equal
                (line.History |> List.map _.Kind |> List.distinct)
                [ ModelLineEntry.Promoted ]
                "a rollback is a promotion"

            Expect.equal line.History.[2].AuthorId "peer-1/bob" "the peer author is recorded"
            Expect.equal line.History.[2].Channel "peer" "on the peer channel"

            let! displaced = deps.Registry.Get("team-1", b)

            match displaced with
            | Ok artifact ->
                Expect.equal artifact.Status ModelArtifactStatus.Approved "a line promotion retires nothing"
            | Error e -> failtestf "registry read failed: %s" (ModelRegistryError.describe e)

            let! between = resolved deps (t0.AddDays 1.5)

            Expect.equal
                (ModelLineResolution.artifactKey between)
                (Some b)
                "the history still answers for the rolled-back period"
        }

        testCaseAsync "promoting the current artifact again is refused and records nothing"
        <| async {
            let! deps, keys, _ = fixture [ "spec-a" ]
            let! _ = promote deps keys.[0] alice None
            let! again = promote deps keys.[0] alice None

            match again with
            | Error(ModelLineRefusal.AlreadyCurrent _) -> ()
            | other -> failtestf "expected AlreadyCurrent; got %A" other

            let! line = deps.Lines.Get("team-1", "sales-forecast")

            match line with
            | Ok(Some line) -> Expect.equal line.History.Length 1 "nothing was appended"
            | other -> failtestf "expected the line; got %A" other
        }

        testCaseAsync "an author whose grant does not admit approval cannot promote"
        <| async {
            let! deps, keys, _ = fixture [ "spec-a" ]

            let! refused =
                ModelLines.promote deps "team-1" (ModelTransitionAuthority.ofTargets [ "Retired" ]) {
                    Line = "sales-forecast"
                    ArtifactKey = keys.[0]
                    Author = ModelTransitionAuthor.PolicyVerdict "refresh-policy"
                    Reason = None
                }

            match refused with
            | Error(ModelLineRefusal.InsufficientAuthority(_, "refresh-policy")) -> ()
            | other -> failtestf "expected InsufficientAuthority; got %A" other
        }

        testCaseAsync "an unknown artifact and an invalid name are refused by name"
        <| async {
            let! deps, _, _ = fixture []
            let! unknown = promote deps "no-such-artifact" alice None

            match unknown with
            | Error(ModelLineRefusal.UnknownArtifact "no-such-artifact") -> ()
            | other -> failtestf "expected UnknownArtifact; got %A" other

            let! badName =
                ModelLines.promote deps "team-1" ModelTransitionAuthority.full {
                    Line = "sales@v1"
                    ArtifactKey = "no-such-artifact"
                    Author = alice
                    Reason = None
                }

            match badName with
            | Error(ModelLineRefusal.InvalidLineName("sales@v1", _)) -> ()
            | other -> failtestf "expected InvalidLineName; got %A" other

            let! missing = ModelLines.resolve deps "team-1" "never-promoted" t0

            match missing with
            | Error(ModelLineRefusal.UnknownLine "never-promoted") -> ()
            | other -> failtestf "expected UnknownLine; got %A" other
        }

        testCaseAsync
            "retiring the current artifact retires it through the seam and leaves the line without one, stated"
        <| async {
            let! deps, keys, setNow = fixture [ "spec-a" ]
            let a = keys.[0]
            let! _ = promote deps a alice None
            setNow (t0.AddDays 1.0)

            let! retired =
                ModelLines.retire deps "team-1" ModelTransitionAuthority.full {
                    Line = "sales-forecast"
                    Author = alice
                    Reason = Some "withdrawn"
                }

            let line = landed retired
            Expect.equal (List.last line.History).Kind ModelLineEntry.Vacated "the vacancy is recorded"

            let! artifact = deps.Registry.Get("team-1", a)

            match artifact with
            | Ok artifact -> Expect.equal artifact.Status ModelArtifactStatus.Retired "the artifact is retired"
            | Error e -> failtestf "registry read failed: %s" (ModelRegistryError.describe e)

            let! now = resolved deps (t0.AddDays 2.0)

            match now with
            | ModelLineResolution.NoCurrentArtifact(_, _, ModelLineVacancy.Vacated key) ->
                Expect.equal key a "the vacancy names the retired artifact"
            | other -> failtestf "expected the line to be stated vacant; got %A" other

            let! before = resolved deps (t0.AddHours 1.0)

            Expect.equal
                (ModelLineResolution.artifactKey before)
                (Some a)
                "the history still answers for before the retirement"

            let! again =
                ModelLines.retire deps "team-1" ModelTransitionAuthority.full {
                    Line = "sales-forecast"
                    Author = alice
                    Reason = None
                }

            match again with
            | Error(ModelLineRefusal.NoCurrentArtifact _) -> ()
            | other -> failtestf "a vacant line has nothing to retire; got %A" other
        }

        testCaseAsync "a retirement the seam refuses records nothing on the line"
        <| async {
            let! deps, keys, _ = fixture [ "spec-a" ]
            let! _ = promote deps keys.[0] alice None

            let! refused =
                ModelLines.retire deps "team-1" ModelTransitionAuthority.none {
                    Line = "sales-forecast"
                    Author = ModelTransitionAuthor.PeerActor("peer-1", "bob")
                    Reason = None
                }

            match refused with
            | Error(ModelLineRefusal.TransitionRefused(ModelTransitionRefusal.InsufficientAuthority _)) -> ()
            | other -> failtestf "expected the seam's refusal; got %A" other

            let! line = deps.Lines.Get("team-1", "sales-forecast")

            match line with
            | Ok(Some line) -> Expect.equal line.History.Length 1 "nothing was appended"
            | other -> failtestf "expected the line; got %A" other
        }

        testCaseAsync "a current artifact retired by another route is stated, never resolved"
        <| async {
            let! deps, keys, _ = fixture [ "spec-a" ]
            let a = keys.[0]
            let! _ = promote deps a alice None
            let! _ = deps.Registry.TransitionStatus("team-1", a, ModelArtifactStatus.Retired, Owner, UserId "alice")

            let! now = resolved deps (t0.AddDays 1.0)

            match now with
            | ModelLineResolution.NoCurrentArtifact(_, _, ModelLineVacancy.RetiredOutsideLine key) ->
                Expect.equal key a "the vacancy names the retired artifact"
            | other -> failtestf "expected RetiredOutsideLine; got %A" other

            let! retired = promote deps a alice None

            match retired with
            | Error(ModelLineRefusal.ArtifactNotApproved(_, "Retired")) -> ()
            | other -> failtestf "a retired artifact cannot be promoted back; got %A" other
        }

        testCaseAsync
            "a promotion writes one audit row naming the line, the artifact, the one it displaced and the author"
        <| async {
            let! deps, keys, setNow = fixture [ "spec-a"; "spec-b" ]
            let a, b = keys.[0], keys.[1]
            let! _ = promote deps a alice (Some "first")
            Expect.equal (lineRows deps).Length 1 "the first promotion writes one row"
            setNow (t0.AddDays 1.0)
            let! _ = promote deps b alice (Some "refit")

            match lineRows deps with
            | [ first; second ] ->
                Expect.equal first.PreviousArtifactKey None "the first promotion displaced nothing"

                Expect.equal
                    second
                    {
                        ScopeId = "team-1"
                        Line = "sales-forecast"
                        Act = ModelLineAudit.Promoted
                        ArtifactKey = b
                        PreviousArtifactKey = Some a
                        Sequence = 2
                        AuthorKind = "user"
                        AuthorId = "alice"
                        Channel = "local"
                        PolicyId = None
                        DeclaredBy = None
                        Reason = "refit"
                    }
                    "the row names the line, its scope, the act, both artifacts, the author and the reason"
            | rows -> failtestf "expected one row per promotion; got %A" rows

            let row =
                (deps.Audit :?> TestAuditLog).Records
                |> List.filter (fun r -> ModelLineAudit.tryRead r.Event |> Option.isSome)
                |> List.last

            Expect.equal row.Scope (AuditScope.shard "team-1") "the row is written to the line's scope"
        }

        testCaseAsync
            "a retirement through the line writes one row, and a vacancy for an artifact retired elsewhere one more"
        <| async {
            let! deps, keys, _ = fixture [ "spec-a"; "spec-b" ]
            let a, b = keys.[0], keys.[1]
            let! _ = promote deps a alice None

            let! _ =
                ModelLines.retire deps "team-1" ModelTransitionAuthority.full {
                    Line = "sales-forecast"
                    Author = alice
                    Reason = Some "withdrawn"
                }

            match lineRows deps with
            | [ _; retired ] ->
                Expect.equal retired.Act ModelLineAudit.Retired "the line drove the retirement"
                Expect.equal retired.ArtifactKey a "naming the retired artifact"
                Expect.equal retired.PreviousArtifactKey (Some a) "which the line named until then"
                Expect.equal retired.Reason "withdrawn" "with the reason"
                Expect.equal retired.Sequence 2 "at its place in the history"
            | rows -> failtestf "expected a promotion row and a retirement row; got %A" rows

            let! _ = promote deps b alice None
            let! _ = deps.Registry.TransitionStatus("team-1", b, ModelArtifactStatus.Retired, Owner, UserId "alice")

            let! _ =
                ModelLines.retire deps "team-1" ModelTransitionAuthority.full {
                    Line = "sales-forecast"
                    Author = alice
                    Reason = Some "retired upstream"
                }

            match lineRows deps |> List.skip 2 with
            | [ promoted; vacated ] ->
                Expect.equal promoted.PreviousArtifactKey None "a promotion onto a vacant line displaced nothing"
                Expect.equal vacated.Act ModelLineAudit.Vacated "only the vacancy was recorded"
                Expect.equal vacated.ArtifactKey b "naming the artifact retired elsewhere"
            | rows -> failtestf "expected a promotion row and a vacancy row; got %A" rows
        }

        testCaseAsync "a refused act writes no line row"
        <| async {
            let! deps, keys, _ = fixture [ "spec-a"; "spec-b" ]
            let a, b = keys.[0], keys.[1]
            let! _ = promote deps a alice None
            let! _ = deps.Registry.TransitionStatus("team-1", b, ModelArtifactStatus.Retired, Owner, UserId "alice")
            let before = lineRows deps

            match! promote deps b alice None with
            | Error(ModelLineRefusal.ArtifactNotApproved _) -> ()
            | other -> failtestf "an artifact that is not approved is refused; got %A" other

            match! promote deps a alice None with
            | Error(ModelLineRefusal.AlreadyCurrent _) -> ()
            | other -> failtestf "a promotion that changes nothing is refused; got %A" other

            let! _ =
                ModelLines.retire deps "team-1" ModelTransitionAuthority.none {
                    Line = "sales-forecast"
                    Author = ModelTransitionAuthor.PeerActor("peer-1", "bob")
                    Reason = None
                }

            Expect.equal (lineRows deps) before "no refused act writes a row"
        }

        testCaseAsync "a policy's promotion names the policy and who declared it; a person's names neither"
        <| async {
            let! deps, keys, _ = fixture [ "spec-a"; "spec-b" ]
            let! _ = promote deps keys.[0] alice None

            let! _ =
                ModelLines.promoteByPolicy deps "team-1" ModelTransitionAuthority.full "owner-1" {
                    Line = "sales-forecast"
                    ArtifactKey = keys.[1]
                    Author = ModelTransitionAuthor.PolicyVerdict "sales-refresh"
                    Reason = Some "inside its bands"
                }

            match lineRows deps with
            | [ person; policy ] ->
                Expect.equal (person.PolicyId, person.DeclaredBy) (None, None) "a person's promotion names no policy"
                Expect.equal policy.AuthorKind "policy" "the policy is the author"
                Expect.equal policy.PolicyId (Some "sales-refresh") "the policy is named"
                Expect.equal policy.DeclaredBy (Some "owner-1") "and who declared it"
            | rows -> failtestf "expected two rows; got %A" rows
        }
    ]