// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.Contracts.IKnowledgeCatalogStoreContract

open System
open Expecto
open SharedTypes
open KnowledgeBase.ServerKnowledgeCatalogStore

// ─── IKnowledgeCatalogStore contract pack ────────────────────────────
//
// Shared conformance bar for every `IKnowledgeCatalogStore` implementation
// (`BlobKnowledgeCatalogStore` over `IBlobStorage` and
// `PostgresKnowledgeCatalogStore` over PostgreSQL). Pins:
//   - document head upsert, lookup, listing, and per-scope isolation
//   - status transitions across all `IngestionStatus` cases + version guard
//   - tags update + version guard
//   - optimistic concurrency (`CompareAndSwapDocument`) including concurrent races
//   - provenance-key dedup (`UpsertByProvenance`, `FindByProvenance`)
//   - content-hash dedup (`FindByContentHash`, skipping `Failed`) and filename
//     predecessor lookup (`FindByFileName`, `UploadedFile` only)
//   - immutable version ledger (`AppendVersion`, `ListVersions`, bitemporal window)
//   - differential `chunk_sha256` manifest (`SaveChunkHashes`, `GetChunkHashes`,
//     preserved across `UpsertDocument` version bumps)
//   - soft-delete tombstones, provenance-slot release, retention purge
//     (`SoftDeleteDocuments`, `PurgeSoftDeletedBefore`, `PurgeDocuments`)
//   - per-scope DSR erasure (`EraseScope`) isolated to one scope.

/// Lifecycle harness for one `IKnowledgeCatalogStore` test case.
type CatalogStoreHarness = {
    /// Open a store instance against the harness's backing storage.
    Open: unit -> IKnowledgeCatalogStore
    /// Close an opened store instance without destroying underlying data, so
    /// reopen tests can verify persistence.
    Close: IKnowledgeCatalogStore -> unit
    /// Release all resources allocated for the test case.
    Dispose: unit -> unit
}

let private freshScopes () =
    let suffix = Guid.NewGuid().ToString("N").Substring(0, 12)
    "team-cat-a-" + suffix, "team-cat-b-" + suffix

let private sampleUpload (id: string) (fileName: string) (hash: string option) : KnowledgeDocument = {
    Id = id
    FileName = fileName
    FileType = "pdf"
    UploadedAt = DateTimeOffset(2026, 6, 15, 10, 0, 0, TimeSpan.Zero)
    UploadedBy = "user-1"
    Status = Queued
    SizeBytes = 2048L
    ChunkCount = 4
    Source = UploadedFile
    ContentHash = hash
    Version = 1
    Tags = [ "finance"; "q2" ]
}

let private sampleNarrative (id: string) (moduleId: string) (settingsKey: string) (title: string) : KnowledgeDocument = {
    Id = id
    FileName = title + ".narrative.md"
    FileType = "narrative"
    UploadedAt = DateTimeOffset(2026, 6, 15, 11, 0, 0, TimeSpan.Zero)
    UploadedBy = "user-2"
    Status = Complete 3
    SizeBytes = 1024L
    ChunkCount = 3
    Source =
        FromNarrative {
            ModuleId = moduleId
            PageRoute = Some "/overview"
            SettingsKey = settingsKey
            SettingsDisplay = [ "region", "north"; "period", "2026-Q2" ]
            GeneratedAt = DateTimeOffset(2026, 6, 15, 10, 55, 0, TimeSpan.Zero)
        }
    ContentHash = None
    Version = 1
    Tags = []
}

let private sampleNote (id: string) (title: string) : KnowledgeDocument = {
    Id = id
    FileName = title + ".md"
    FileType = "note"
    UploadedAt = DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero)
    UploadedBy = "user-3"
    Status = Complete 2
    SizeBytes = 512L
    ChunkCount = 2
    Source =
        Note {
            Title = title
            Author = "user-3"
            CreatedAt = DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero)
            LastEditedAt = Some(DateTimeOffset(2026, 6, 15, 12, 30, 0, TimeSpan.Zero))
        }
    ContentHash = None
    Version = 1
    Tags = [ "notes" ]
}

let private withHarness
    (factory: unit -> CatalogStoreHarness)
    (body: (unit -> IKnowledgeCatalogStore) -> IKnowledgeCatalogStore -> Async<unit>)
    =
    async {
        let harness = factory ()
        let mutable current = harness.Open()

        let reopen () =
            harness.Close current
            current <- harness.Open()
            current

        try
            do! body reopen current
        finally
            try
                harness.Close current
            finally
                harness.Dispose()
    }

/// The `IKnowledgeCatalogStore` conformance pack. `name` labels the backend;
/// `factory` constructs a fresh `CatalogStoreHarness` per test case.
let tests (name: string) (factory: unit -> CatalogStoreHarness) =
    let case label body =
        testCaseAsync label (withHarness factory body)

    testList (sprintf "IKnowledgeCatalogStore contract — %s" name) [
        case "empty scope reads as empty list and None on lookup"
        <| fun _ store -> async {
            let scopeA, _ = freshScopes ()
            let! docs = store.ListDocuments scopeA
            Expect.equal docs (Ok []) "empty scope returns empty list"

            let! missing = store.TryGetDocument(scopeA, "nonexistent")
            Expect.equal missing (Ok None) "missing document returns Ok None"

            let! versions = store.ListVersions(scopeA, "nonexistent")
            Expect.equal versions [] "missing document has no versions"

            let! hashes = store.GetChunkHashes(scopeA, "nonexistent")
            Expect.equal hashes [] "missing document has no chunk hashes"
        }

        case "UpsertDocument round-trips UploadedFile, FromNarrative, and Note sources with strict scope isolation"
        <| fun reopen store -> async {
            let scopeA, scopeB = freshScopes ()
            let upload = sampleUpload "doc-u1" "report.pdf" (Some "sha256-aaa")
            let narrative = sampleNarrative "doc-n1" "SalesAnalysis" "k=north" "North Summary"
            let note = sampleNote "doc-m1" "Architecture Notes"

            do! store.UpsertDocument(scopeA, upload)
            do! store.UpsertDocument(scopeA, narrative)
            do! store.UpsertDocument(scopeA, note)
            do! store.UpsertDocument(scopeB, sampleUpload "doc-b1" "other.pdf" (Some "sha256-bbb"))

            let reopened = reopen ()
            let! docsA = reopened.ListDocuments scopeA
            let listA = Expect.wantOk docsA "scope A lists cleanly"
            Expect.equal (listA |> List.map _.Id |> List.sort) [ "doc-m1"; "doc-n1"; "doc-u1" ] "all 3 docs in scope A"

            let! gotUpload = reopened.TryGetDocument(scopeA, "doc-u1")
            Expect.equal (Expect.wantOk gotUpload "upload lookup ok") (Some upload) "upload round-trips identically"

            let! gotNarrative = reopened.TryGetDocument(scopeA, "doc-n1")

            Expect.equal
                (Expect.wantOk gotNarrative "narrative lookup ok")
                (Some narrative)
                "narrative source round-trips identically"

            let! gotNote = reopened.TryGetDocument(scopeA, "doc-m1")
            Expect.equal (Expect.wantOk gotNote "note lookup ok") (Some note) "note source round-trips identically"

            let! crossLookup = reopened.TryGetDocument(scopeB, "doc-u1")
            Expect.equal crossLookup (Ok None) "scope B cannot see scope A's document"

            let! docsB = reopened.ListDocuments scopeB
            let listB = Expect.wantOk docsB "scope B lists cleanly"
            Expect.equal (listB |> List.map _.Id) [ "doc-b1" ] "scope B sees only its own document"
        }

        case "TransitionStatus round-trips every IngestionStatus case and enforces optional expectedVersion"
        <| fun _ store -> async {
            let scopeA, _ = freshScopes ()
            let doc = sampleUpload "doc-st1" "status.pdf" None
            do! store.UpsertDocument(scopeA, doc)

            let statuses = [
                Queued
                ExtractingText
                Embedding(2, 5)
                Complete 5
                Failed "timeout while embedding"
                UploadRejected "too large"
                UnsupportedFormat "no extractor for .bin"
                OcrUnavailable "compose IOcrProvider"
            ]

            for st in statuses do
                let! outcome = store.TransitionStatus(scopeA, doc.Id, st, Some 5, Some 1)

                match outcome with
                | Applied updated ->
                    Expect.equal updated.Status st $"status %A{st} applied"
                    Expect.equal updated.ChunkCount 5 "chunk count updated"
                | other -> failtest $"expected Applied for %A{st}, got %A{other}"

                let! readBack = store.TryGetDocument(scopeA, doc.Id)

                let stored =
                    Expect.wantSome (Expect.wantOk readBack "readBack ok") "document present"

                Expect.equal stored.Status st $"status %A{st} persisted"

            let! conflict = store.TransitionStatus(scopeA, doc.Id, Complete 9, None, Some 99)

            match conflict with
            | Conflict _ -> ()
            | other -> failtest $"expected Conflict on wrong expectedVersion, got %A{other}"

            let! notFound = store.TransitionStatus(scopeA, "missing-id", Complete 1, None, None)
            Expect.equal notFound NotFound "missing document returns NotFound"
        }

        case "UpdateTags updates tags and enforces expectedVersion"
        <| fun _ store -> async {
            let scopeA, _ = freshScopes ()
            let doc = sampleUpload "doc-tag1" "tagged.pdf" None
            do! store.UpsertDocument(scopeA, doc)

            let! okOutcome = store.UpdateTags(scopeA, doc.Id, [ "audit"; "board" ], Some 1)

            match okOutcome with
            | Applied updated -> Expect.equal updated.Tags [ "audit"; "board" ] "tags updated"
            | other -> failtest $"expected Applied, got %A{other}"

            let! conflict = store.UpdateTags(scopeA, doc.Id, [ "stale" ], Some 2)

            match conflict with
            | Conflict _ -> ()
            | other -> failtest $"expected Conflict on wrong version, got %A{other}"

            let! missing = store.UpdateTags(scopeA, "no-such-doc", [ "x" ], None)
            Expect.equal missing NotFound "missing doc returns NotFound"
        }

        case "CompareAndSwapDocument enforces optimistic concurrency including concurrent writers"
        <| fun _ store -> async {
            let scopeA, _ = freshScopes ()
            let v1 = sampleUpload "doc-cas1" "cas.pdf" (Some "h1")
            do! store.UpsertDocument(scopeA, v1)

            let! missing = store.CompareAndSwapDocument(scopeA, 1, { v1 with Id = "unknown" })
            Expect.equal missing NotFound "CAS on missing doc returns NotFound"

            let! stale = store.CompareAndSwapDocument(scopeA, 99, { v1 with Version = 100 })

            match stale with
            | Conflict _ -> ()
            | other -> failtest $"expected Conflict on stale version, got %A{other}"

            // 6 concurrent writers all attempt to advance v1 -> v2; exactly ONE must win.
            let! outcomes =
                [ 1..6 ]
                |> List.map (fun i -> async {
                    let candidate = {
                        v1 with
                            Version = 2
                            ContentHash = Some(sprintf "hash-%d" i)
                    }

                    return! store.CompareAndSwapDocument(scopeA, 1, candidate)
                })
                |> Async.Parallel

            let applied =
                outcomes
                |> Array.choose (function
                    | Applied d -> Some d
                    | _ -> None)

            let conflicts =
                outcomes
                |> Array.filter (function
                    | Conflict _ -> true
                    | _ -> false)

            Expect.equal applied.Length 1 "exactly one concurrent CAS wins"
            Expect.equal conflicts.Length 5 "all other concurrent CAS attempts see Conflict"

            let! current = store.TryGetDocument(scopeA, v1.Id)

            Expect.equal
                (Expect.wantOk current "current lookup ok")
                (Some applied.[0])
                "stored head matches winning writer"
        }

        case
            "UpsertByProvenance deduplicates, rejects when overwrite=false, replaces when overwrite=true, and is scope-isolated"
        <| fun _ store -> async {
            let scopeA, scopeB = freshScopes ()
            let first = sampleNarrative "nar-1" "SalesAnalysis" "region=north" "North Q1"

            let! inserted = store.UpsertByProvenance(scopeA, "SalesAnalysis", "region=north", first, false)
            Expect.equal inserted (Upserted first) "initial provenance insert succeeds"

            let! foundA = store.FindByProvenance(scopeA, "SalesAnalysis", "region=north")
            Expect.equal (Expect.wantOk foundA "foundA ok") (Some first) "FindByProvenance returns inserted document"

            let! foundB = store.FindByProvenance(scopeB, "SalesAnalysis", "region=north")
            Expect.equal (Expect.wantOk foundB "foundB ok") None "provenance key is isolated per scope"

            // Same provenance in scope B succeeds independently.
            let inB = sampleNarrative "nar-b1" "SalesAnalysis" "region=north" "North Q1 B"
            let! insertedB = store.UpsertByProvenance(scopeB, "SalesAnalysis", "region=north", inB, false)
            Expect.equal insertedB (Upserted inB) "same provenance key allowed in another scope"

            // Duplicate in scope A with overwrite = false must conflict without mutating.
            let second = sampleNarrative "nar-2" "SalesAnalysis" "region=north" "North Q2"
            let! conflict = store.UpsertByProvenance(scopeA, "SalesAnalysis", "region=north", second, false)
            Expect.equal conflict (ProvenanceConflict first) "overwrite=false returns ProvenanceConflict with existing"

            // Overwrite = true replaces cleanly.
            let replacement = {
                first with
                    FileName = "North Q2.narrative.md"
                    Version = 2
                    SizeBytes = 2222L
            }

            let! overwritten = store.UpsertByProvenance(scopeA, "SalesAnalysis", "region=north", replacement, true)
            Expect.equal overwritten (Upserted replacement) "overwrite=true updates existing provenance holder"

            let! afterOverwrite = store.FindByProvenance(scopeA, "SalesAnalysis", "region=north")

            Expect.equal
                (Expect.wantOk afterOverwrite "afterOverwrite ok")
                (Some replacement)
                "FindByProvenance reflects overwritten head"
        }

        case "FindByContentHash skips Failed documents and FindByFileName matches live UploadedFile only"
        <| fun _ store -> async {
            let scopeA, _ = freshScopes ()

            let failedUpload = {
                sampleUpload "doc-f1" "dup.pdf" (Some "sha-dup") with
                    Status = Failed "queue full"
            }

            let rejectedUpload = {
                sampleUpload "doc-r1" "dup.pdf" None with
                    Status = UploadRejected "policy"
            }

            let noteSameName = sampleNote "doc-note-dup" "dup"

            let liveUpload = {
                sampleUpload "doc-ok1" "dup.pdf" (Some "sha-live") with
                    Status = Complete 2
            }

            do! store.UpsertDocument(scopeA, failedUpload)
            do! store.UpsertDocument(scopeA, rejectedUpload)
            do! store.UpsertDocument(scopeA, noteSameName)

            let! hashMiss = store.FindByContentHash(scopeA, "sha-dup")
            Expect.equal (Expect.wantOk hashMiss "hashMiss ok") None "Failed document never matches FindByContentHash"

            let! nameMiss = store.FindByFileName(scopeA, "dup.pdf")

            Expect.equal
                (Expect.wantOk nameMiss "nameMiss ok")
                None
                "Failed / UploadRejected documents never match FindByFileName"

            do! store.UpsertDocument(scopeA, liveUpload)

            let! hashHit = store.FindByContentHash(scopeA, "sha-live")

            Expect.equal
                (Expect.wantOk hashHit "hashHit ok")
                (Some liveUpload)
                "live document matches FindByContentHash"

            let! nameHit = store.FindByFileName(scopeA, "dup.pdf")

            Expect.equal
                (Expect.wantOk nameHit "nameHit ok")
                (Some liveUpload)
                "live UploadedFile matches FindByFileName"
        }

        case "AppendVersion and ListVersions are idempotent, sorted ascending, and accept bitemporal metadata"
        <| fun reopen store -> async {
            let scopeA, _ = freshScopes ()
            let doc = sampleUpload "doc-ver1" "plan.pdf" (Some "h3")
            do! store.UpsertDocument(scopeA, { doc with Version = 3 })

            let mkVer v hash = {
                DocumentId = doc.Id
                Version = v
                FileName = doc.FileName
                FileType = doc.FileType
                SizeBytes = int64 (1000 * v)
                ChunkCount = v * 2
                ContentHash = Some hash
                UploadedAt = DateTimeOffset(2026, 6, v, 10, 0, 0, TimeSpan.Zero)
                UploadedBy = "user-1"
                OriginalBlobName = sprintf "knowledge/%s/versions/%d/%s" doc.Id v doc.FileName
                SupersededAt = Some(DateTimeOffset(2026, 6, v + 1, 10, 0, 0, TimeSpan.Zero))
            }

            let v2 = mkVer 2 "h2"
            let v1 = mkVer 1 "h1"

            let temporal = {
                AsOf = DateTimeOffset(2026, 6, 1, 10, 0, 0, TimeSpan.Zero)
                ValidFrom = Some(DateTimeOffset(2026, 4, 1, 0, 0, 0, TimeSpan.Zero))
                ValidTo = Some(DateTimeOffset(2026, 6, 30, 23, 59, 59, TimeSpan.Zero))
                SupersededAt = v1.SupersededAt
            }

            // Append out of order and duplicate v1 to prove sorting + idempotency.
            do! store.AppendVersion(scopeA, v2, None)
            do! store.AppendVersion(scopeA, v1, Some temporal)
            do! store.AppendVersion(scopeA, v1, Some temporal)

            let reopened = reopen ()
            let! versions = reopened.ListVersions(scopeA, doc.Id)
            Expect.equal versions [ v1; v2 ] "versions are deduplicated and ordered ascending"
        }

        case "chunk_sha256 hashes round-trip in order and survive UpsertDocument version bumps"
        <| fun reopen store -> async {
            let scopeA, _ = freshScopes ()
            let doc = sampleUpload "doc-ch1" "deck.pptx" (Some "h1")
            do! store.UpsertDocument(scopeA, doc)

            let hashesV1 = [ "c0-aaa"; "c1-bbb"; "c2-ccc" ]
            do! store.SaveChunkHashes(scopeA, doc.Id, hashesV1)

            // Version bump via UpsertDocument must NOT clobber previous chunk hashes
            // (differential re-index reads them after updating the document head).
            do!
                store.UpsertDocument(
                    scopeA,
                    {
                        doc with
                            Version = 2
                            ContentHash = Some "h2"
                    }
                )

            let reopened = reopen ()
            let! preserved = reopened.GetChunkHashes(scopeA, doc.Id)
            Expect.equal preserved hashesV1 "chunk hashes survive UpsertDocument version bump"

            let hashesV2 = [ "c0-aaa"; "c1-ddd" ]
            do! reopened.SaveChunkHashes(scopeA, doc.Id, hashesV2)

            let! updated = reopened.GetChunkHashes(scopeA, doc.Id)
            Expect.equal updated hashesV2 "SaveChunkHashes replaces manifest in order"
        }

        case
            "SoftDeleteDocuments hides docs, frees provenance key, and PurgeSoftDeletedBefore sweeps expired tombstones"
        <| fun _ store -> async {
            let scopeA, _ = freshScopes ()
            let n1 = sampleNarrative "doc-sd1" "Risk" "portfolio=core" "Core Risk"
            let u1 = sampleUpload "doc-sd2" "old.pdf" (Some "sha-old")
            let u2 = sampleUpload "doc-sd3" "recent.pdf" (Some "sha-recent")

            do! store.UpsertDocument(scopeA, n1)
            do! store.UpsertDocument(scopeA, u1)
            do! store.UpsertDocument(scopeA, u2)
            do! store.SaveChunkHashes(scopeA, u1.Id, [ "h-a"; "h-b" ])

            let tOld = DateTimeOffset(2026, 1, 10, 0, 0, 0, TimeSpan.Zero)
            let tRecent = DateTimeOffset(2026, 6, 10, 0, 0, 0, TimeSpan.Zero)
            let cutoff = DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero)

            let! sdCount = store.SoftDeleteDocuments(scopeA, [ n1.Id; u1.Id; "absent" ], tOld)
            Expect.equal sdCount 2 "SoftDeleteDocuments counts only live documents transitioned"

            let! sdRecent = store.SoftDeleteDocuments(scopeA, [ u2.Id ], tRecent)
            Expect.equal sdRecent 1 "recent doc soft-deleted"

            let! liveDocs = store.ListDocuments scopeA
            Expect.equal (Expect.wantOk liveDocs "liveDocs ok") [] "soft-deleted docs excluded from ListDocuments"

            let! gotDeleted = store.TryGetDocument(scopeA, n1.Id)
            Expect.equal (Expect.wantOk gotDeleted "gotDeleted ok") None "soft-deleted doc excluded from TryGetDocument"

            let! byHash = store.FindByContentHash(scopeA, "sha-old")
            Expect.equal (Expect.wantOk byHash "byHash ok") None "soft-deleted doc excluded from FindByContentHash"

            // Provenance slot is now free for a brand-new document id.
            let n2 = sampleNarrative "doc-sd-reborn" "Risk" "portfolio=core" "Core Risk Reborn"
            let! reborn = store.UpsertByProvenance(scopeA, "Risk", "portfolio=core", n2, false)
            Expect.equal reborn (Upserted n2) "soft-deleting frees the provenance key for a new document"

            // Purge tombstones strictly older than cutoff.
            let! purged = store.PurgeSoftDeletedBefore(scopeA, cutoff)
            Expect.equal (purged |> List.sort) [ n1.Id; u1.Id ] "only tombstones older than cutoff are purged"

            let! hashesGone = store.GetChunkHashes(scopeA, u1.Id)
            Expect.equal hashesGone [] "purged document's chunk hashes are removed"

            // Purging again with a future cutoff sweeps the recent tombstone.
            let! purgedRecent = store.PurgeSoftDeletedBefore(scopeA, tRecent.AddDays 1.0)
            Expect.equal purgedRecent [ u2.Id ] "recent tombstone purged once past cutoff"
        }

        case "PurgeDocuments and EraseScope remove catalog data, versions, and hashes without cross-scope collateral"
        <| fun _ store -> async {
            let scopeA, scopeB = freshScopes ()
            let d1 = sampleUpload "doc-e1" "a.pdf" (Some "ha")
            let d2 = sampleUpload "doc-e2" "b.pdf" (Some "hb")
            let dB = sampleUpload "doc-eb" "c.pdf" (Some "hc")

            do! store.UpsertDocument(scopeA, d1)
            do! store.UpsertDocument(scopeA, d2)
            do! store.UpsertDocument(scopeB, dB)
            do! store.SaveChunkHashes(scopeA, d1.Id, [ "x1" ])
            do! store.SaveChunkHashes(scopeA, d2.Id, [ "x2" ])
            do! store.SaveChunkHashes(scopeB, dB.Id, [ "xb" ])

            let ver = {
                DocumentId = d2.Id
                Version = 1
                FileName = d2.FileName
                FileType = d2.FileType
                SizeBytes = d2.SizeBytes
                ChunkCount = 1
                ContentHash = d2.ContentHash
                UploadedAt = d2.UploadedAt
                UploadedBy = d2.UploadedBy
                OriginalBlobName = "knowledge/doc-e2/versions/1/b.pdf"
                SupersededAt = Some DateTimeOffset.UtcNow
            }

            do! store.AppendVersion(scopeA, ver, None)

            let! purgedOne = store.PurgeDocuments(scopeA, [ d1.Id ])
            Expect.equal purgedOne 1 "PurgeDocuments removes d1"

            let! hashesD1 = store.GetChunkHashes(scopeA, d1.Id)
            Expect.equal hashesD1 [] "d1 chunk hashes purged"

            let! erasedA = store.EraseScope scopeA
            Expect.isGreaterThanOrEqual erasedA 1 "EraseScope removes remaining docs in scope A"

            let! afterA = store.ListDocuments scopeA
            Expect.equal (Expect.wantOk afterA "afterA ok") [] "scope A is empty after EraseScope"

            let! versionsD2 = store.ListVersions(scopeA, d2.Id)
            Expect.equal versionsD2 [] "scope A version ledger erased"

            let! hashesD2 = store.GetChunkHashes(scopeA, d2.Id)
            Expect.equal hashesD2 [] "scope A chunk hashes erased"

            let! afterB = store.ListDocuments scopeB
            Expect.equal (Expect.wantOk afterB "afterB ok") [ dB ] "scope B is completely unaffected"

            let! hashesB = store.GetChunkHashes(scopeB, dB.Id)
            Expect.equal hashesB [ "xb" ] "scope B chunk hashes unaffected"
        }
    ]