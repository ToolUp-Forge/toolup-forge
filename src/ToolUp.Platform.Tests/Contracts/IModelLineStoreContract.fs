// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.Contracts.IModelLineStoreContract

open System
open Expecto
open ToolUp.Platform
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.Infra.DataObjectStore
open ToolUp.Platform.Infra
open ToolUp.Platform.Testing
open ToolUp.Platform.Tests.Contracts.InMemoryBlobStorage

// The IModelLineStore conformance pack. Every implementation binds it:
//   * a line nobody promoted onto reads as absent;
//   * the history is append-only: an append adds one entry at the end and
//     leaves every earlier entry as it was;
//   * an append states the length it read, and a stale one is refused with
//     nothing written; two racing appends at one length land exactly once;
//   * an entry out of sequence is refused;
//   * a second instance over the same storage (a clone) reads the same line,
//     and resolves it to the same artifact at every instant;
//   * lines are listed by name, per scope;
//   * through `ModelLines.promote`, a promotion of an artifact that is not
//     approved is refused and records nothing.

/// One store under test, and a way to open a second instance over the same
/// storage. A store with no storage beyond itself reopens as itself.
type Subject = {
    Store: IModelLineStore
    Reopen: unit -> IModelLineStore
}

let private t0 = DateTimeOffset(2026, 11, 1, 9, 0, 0, TimeSpan.Zero)

let private entryAt (sequence: int) (kind: string) (artifactKey: string) (at: DateTimeOffset) : ModelLineEntry = {
    Sequence = sequence
    Kind = kind
    ArtifactKey = artifactKey
    AuthorKind = "user"
    AuthorId = "alice"
    Channel = "local"
    Reason = $"entry {sequence}"
    RecordedAt = at
}

let private promotion sequence key at =
    entryAt sequence ModelLineEntry.Promoted key at

let private okLine =
    function
    | Ok(line: ModelLine) -> line
    | Error e -> failtestf "expected the append to land; got %s" (ModelLineStoreError.describe e)

let private stored (store: IModelLineStore) (scopeId: string) (name: string) = async {
    match! store.Get(scopeId, name) with
    | Ok(Some line) -> return line
    | Ok None -> return failtestf "line '%s' is absent" name
    | Error e -> return failtestf "reading line '%s' failed: %s" name (ModelLineStoreError.describe e)
}

/// A registry with one artifact per spec, approved or left fitted.
let private registryWith (approved: string list) (fitted: string list) = async {
    let dataObjects = DataObjectStore(InMemoryBlobStorage()) :> IDataObjectStore
    let audit = TestAuditLog()
    let registry = BlobModelRegistry.create dataObjects audit

    let register (spec: string) = async {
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

        match! registry.Register("team-1", outcome, "alice", Map.empty, "") with
        | Ok artifact -> return artifact.CompositeKey.Hash
        | Error e -> return failtestf "register failed: %s" (ModelRegistryError.describe e)
    }

    let! approvedKeys = approved |> List.map register |> Async.Sequential
    let! fittedKeys = fitted |> List.map register |> Async.Sequential

    for key in approvedKeys do
        match! registry.TransitionStatus("team-1", key, ModelArtifactStatus.Approved, Owner, UserId "alice") with
        | Ok _ -> ()
        | Error e -> failtestf "approve failed: %s" (ModelRegistryError.describe e)

    return registry, audit, Array.toList approvedKeys, Array.toList fittedKeys
}

let tests (label: string) (subject: unit -> Subject) =
    testList $"ModelLine — IModelLineStore contract ({label})" [

        testCaseAsync "a line nobody promoted onto reads as absent"
        <| async {
            let s = subject ()
            let! read = s.Store.Get("team-1", "sales-forecast")
            Expect.equal read (Ok None) "an unknown line is absent, not an error"
        }

        testCaseAsync "the history is append-only: each append adds one entry and keeps every earlier one"
        <| async {
            let s = subject ()
            let first = promotion 1 "artifact-a" t0
            let second = promotion 2 "artifact-b" (t0.AddDays 1.0)

            let! created = s.Store.Append("team-1", "sales-forecast", 0, first)
            let created = okLine created
            Expect.equal created.History [ first ] "the first append creates the line"

            let! appended = s.Store.Append("team-1", "sales-forecast", 1, second)
            let appended = okLine appended
            Expect.equal appended.History [ first; second ] "the second append adds at the end"

            let! read = stored s.Store "team-1" "sales-forecast"
            Expect.equal read.History [ first; second ] "the stored history is the appended history"
            Expect.equal read.Name "sales-forecast" "the line keeps its name"
            Expect.equal read.ScopeId "team-1" "the line keeps its scope"
        }

        testCaseAsync "a stale append is refused and writes nothing"
        <| async {
            let s = subject ()
            let! _ = s.Store.Append("team-1", "sales-forecast", 0, promotion 1 "artifact-a" t0)
            let! stale = s.Store.Append("team-1", "sales-forecast", 0, promotion 1 "artifact-b" t0)

            match stale with
            | Error(ModelLineStoreError.HistoryMoved(0, 1)) -> ()
            | other -> failtestf "expected HistoryMoved(0, 1); got %A" other

            let! read = stored s.Store "team-1" "sales-forecast"
            Expect.equal (read.History |> List.map _.ArtifactKey) [ "artifact-a" ] "the refused entry is not stored"
        }

        testCaseAsync "an entry out of sequence is refused"
        <| async {
            let s = subject ()
            let! refused = s.Store.Append("team-1", "sales-forecast", 0, promotion 2 "artifact-a" t0)

            match refused with
            | Error(ModelLineStoreError.InvalidEntry _) -> ()
            | other -> failtestf "expected InvalidEntry; got %A" other

            let! read = s.Store.Get("team-1", "sales-forecast")
            Expect.equal read (Ok None) "nothing was created"
        }

        testCaseAsync "two appends racing at one length land exactly once"
        <| async {
            let s = subject ()
            let! _ = s.Store.Append("team-1", "sales-forecast", 0, promotion 1 "artifact-a" t0)

            let! results =
                [ "artifact-b"; "artifact-c" ]
                |> List.map (fun key -> s.Store.Append("team-1", "sales-forecast", 1, promotion 2 key t0))
                |> Async.Parallel

            let landed = results |> Array.filter Result.isOk |> Array.length
            Expect.equal landed 1 "exactly one racer lands"

            let! read = stored s.Store "team-1" "sales-forecast"
            Expect.equal read.History.Length 2 "the history holds the one landed entry"
        }

        testCaseAsync "a clone reads the same line and resolves it to the same artifact at every instant"
        <| async {
            let s = subject ()

            let entries = [
                promotion 1 "artifact-a" t0
                promotion 2 "artifact-b" (t0.AddDays 2.0)
                promotion 3 "artifact-a" (t0.AddDays 4.0)
                entryAt 4 ModelLineEntry.Vacated "artifact-a" (t0.AddDays 6.0)
            ]

            for e in entries do
                let! _ = s.Store.Append("team-1", "sales-forecast", e.Sequence - 1, e)
                ()

            let! here = stored s.Store "team-1" "sales-forecast"
            let! there = stored (s.Reopen()) "team-1" "sales-forecast"
            Expect.equal there here "the clone reads the same line"

            for days in [ -1.0; 0.0; 1.0; 2.0; 3.0; 4.5; 6.0; 9.0 ] do
                let asOf = t0.AddDays days
                Expect.equal (ModelLine.resolveAt asOf there) (ModelLine.resolveAt asOf here) $"same answer at {days}"

            Expect.equal
                (ModelLine.resolveAt (t0.AddDays 3.0) there |> ModelLineResolution.artifactKey)
                (Some "artifact-b")
                "the history answers which artifact the line named then"
        }

        testCaseAsync "lines are listed by name, per scope"
        <| async {
            let s = subject ()
            let! _ = s.Store.Append("team-1", "zeta", 0, promotion 1 "artifact-a" t0)
            let! _ = s.Store.Append("team-1", "alpha", 0, promotion 1 "artifact-b" t0)
            let! _ = s.Store.Append("team-2", "beta", 0, promotion 1 "artifact-c" t0)

            let! lines = s.Store.List "team-1"
            Expect.equal (lines |> List.map _.Name) [ "alpha"; "zeta" ] "team-1's lines, by name"

            let! other = s.Store.Get("team-2", "alpha")
            Expect.equal other (Ok None) "a line in one scope is not visible from another"
        }

        testCaseAsync "a promotion of an artifact that is not approved is refused and records nothing"
        <| async {
            let s = subject ()
            let! registry, audit, _, fitted = registryWith [] [ "spec-fitted" ]

            let deps = {
                Registry = registry
                Lines = s.Store
                Audit = audit
                Now = fun () -> t0
            }

            let! refused =
                ModelLines.promote deps "team-1" ModelTransitionAuthority.full {
                    Line = "sales-forecast"
                    ArtifactKey = List.head fitted
                    Author = ModelTransitionAuthor.LocalUser(UserId "alice", Owner)
                    Reason = None
                }

            match refused with
            | Error(ModelLineRefusal.ArtifactNotApproved(_, "Fitted")) -> ()
            | other -> failtestf "expected ArtifactNotApproved; got %A" other

            let! read = s.Store.Get("team-1", "sales-forecast")
            Expect.equal read (Ok None) "a refused promotion creates no line"
        }

        testCaseAsync "a promotion of an approved artifact is recorded with its author and reason"
        <| async {
            let s = subject ()
            let! registry, audit, approved, _ = registryWith [ "spec-a" ] []

            let deps = {
                Registry = registry
                Lines = s.Store
                Audit = audit
                Now = fun () -> t0
            }

            let! promoted =
                ModelLines.promote deps "team-1" ModelTransitionAuthority.full {
                    Line = "sales-forecast"
                    ArtifactKey = List.head approved
                    Author = ModelTransitionAuthor.PolicyVerdict "refresh-policy"
                    Reason = Some "first approved fit"
                }

            match promoted with
            | Ok line ->
                let e = List.exactlyOne line.History
                Expect.equal e.ArtifactKey (List.head approved) "the promoted artifact"
                Expect.equal e.AuthorKind "policy" "the author's kind"
                Expect.equal e.AuthorId "refresh-policy" "the author's id"
                Expect.equal e.Reason "first approved fit" "the reason"
                Expect.equal e.RecordedAt t0 "the instant, from the supplied clock"
            | Error r -> failtestf "expected the promotion to land; got %s" (ModelLineRefusal.describe r)

            let! read = stored (s.Reopen()) "team-1" "sales-forecast"
            Expect.equal (ModelLine.current read) (Some(List.head approved)) "the clone resolves the promotion"
        }
    ]