module KnowledgeBase.ServerIngestionObserver

open System
open System.Collections.Generic
open System.Runtime.CompilerServices
open ToolUp.Platform
open ToolUp.Platform.BlobStorage
open SharedTypes
open KnowledgeBase.ServerKnowledgeCatalogStore
open KnowledgeBase.ServerIndexStorage
open KnowledgeBase.ServerJsonHelpers
open ToolUp.Platform.Infra
open ToolUp.Platform.Compose
open ToolUp.RAG.IngestionTypes

// ─── The knowledge base's ingestion attempts ──────────────────────
//
// A document can be ingested more than once under the same id: an edited
// re-upload supersedes in place, a note is re-saved, a failed document is
// re-indexed. Each enqueue is an attempt, and chunks of an earlier attempt
// can still report long after a newer one has started (a scheduled retry,
// a durable queue's redelivery). So each attempt keeps its own record —
// its id, its target and the chunks it has counted — and a callback of a
// superseded attempt, or of a chunk already counted, moves nothing.
//
// Progress is the record's: one small write per chunk. The scope's index
// is written when the attempt changes class — seeded in flight at `Begin`,
// settled at its terminal — so a document's ingestion costs its index two
// writes whatever its chunk count.

/// The `IngestionStatusUpdate` outcome, chunk count and reason for a
/// terminal status, or `None` for a status the attempt has not settled.
let private terminalOutcome (status: IngestionStatus) : (string * int * string) option =
    match status with
    | IngestionStatus.Complete n -> Some("Complete", n, "")
    | IngestionStatus.Failed reason -> Some("Failed", 0, reason)
    | UnsupportedFormat detail -> Some("UnsupportedFormat", 0, detail)
    | OcrUnavailable detail -> Some("OcrUnavailable", 0, detail)
    | UploadRejected reason -> Some("UploadRejected", 0, reason)
    | Queued
    | ExtractingText
    | Embedding _ -> None

/// The `IngestionStatusNotificationKey` announcement of a document's
/// terminal status to `uploadedBy`, or `None` for a status that is not
/// terminal.
let terminalAnnouncement
    (documentId: string)
    (fileName: string)
    (uploadedBy: string)
    (status: IngestionStatus)
    : AttemptAnnouncement option =
    terminalOutcome status
    |> Option.map (fun (outcome, chunkCount, errorReason) ->
        let payload: IngestionStatusUpdate = {
            DocumentId = documentId
            FileName = fileName
            Outcome = outcome
            ChunkCount = chunkCount
            ErrorReason = errorReason
            UploadedBy = uploadedBy
        }

        {
            Recipient = uploadedBy
            Key = IngestionStatusNotificationKey
            Payload = toJson payload
        })

/// The knowledge-base lattice over a chunk report. A record persisted
/// before it carried a status reads as in flight at its count.
let private knowledgeStep (target: int) (counted: int) (status: IngestionStatus) (report: ChunkReport) =
    let status =
        if isNull (box status) then
            Embedding(counted, target)
        else
            status

    let outcome =
        match report with
        | ChunkReport.Indexed _ -> ChunkIndexed
        | ChunkReport.Failed(_, reason) -> ChunkFailed reason

    IngestionStatus.step target status outcome

/// Forget `docId`'s ingestion attempt — the document was deleted or swept.
/// Idempotent: a document with no recorded attempt deletes nothing.
let forgetIngestionAttempt (storage: IBlobStorage) (container: string) (docId: string) =
    (attemptRecords storage).Delete(container, ingestionAttemptBlobName docId)

/// The knowledge base's `IIngestionAttemptStore`: attempt records beside
/// each document, its catalog head written on a change of class. `Settle`
/// sets a terminal status no chunk callback will reach (the upload path's
/// direct sets) and announces it through `notifications`.
type KnowledgeAttemptStore
    (storage: IBlobStorage, catalog: IKnowledgeCatalogStore, notifications: INotificationChannel option, logger: ILogger)
    =
    let records = attemptRecords storage

    /// Construct over the default blob-backed `IKnowledgeCatalogStore`.
    new(storage: IBlobStorage, notifications: INotificationChannel option, logger: ILogger) =
        KnowledgeAttemptStore(storage, BlobKnowledgeCatalogStore.forStorage storage, notifications, logger)

    /// Begin an attempt: its record, then ONE catalog write seeding
    /// `Embedding(0, enqueuedChunks)` and, when given, the document's full
    /// chunk count (the figure `Complete` reports).
    member _.Begin
        (container: string, docId: string, attemptId: string, enqueuedChunks: int, chunkCount: int option)
        : Async<unit> =
        async {
            let status = Embedding(0, enqueuedChunks)

            do!
                records.Replace(
                    container,
                    ingestionAttemptBlobName docId,
                    {
                        AttemptId = attemptId
                        EnqueuedChunks = enqueuedChunks
                        Counted = []
                        Status = status
                    }
                )

            let! _ = catalog.TransitionStatus(container, docId, status, chunkCount, None)
            IngestionStatusFeed.publish docId status
        }

    /// Settle `docId` at `status` directly — a terminal no chunk callback
    /// will reach. Its attempt is forgotten (a late callback is then
    /// dropped), the catalog head takes the status (and, for `Complete n`,
    /// the chunk count `n`), and the status is announced to `recipient`.
    member _.Settle(container: string, docId: string, recipient: string, status: IngestionStatus) : Async<unit> = async {
        do! records.Delete(container, ingestionAttemptBlobName docId)

        let settledChunkCount =
            match status with
            | Complete n -> Some n
            | _ -> None

        let! settled = catalog.TransitionStatus(container, docId, status, settledChunkCount, None)
        IngestionStatusFeed.publish docId status

        match settled, notifications with
        | Applied doc, Some channel ->
            match terminalAnnouncement doc.Id doc.FileName recipient status with
            | Some announcement -> do! AttemptAnnouncement.publish channel logger announcement
            | None -> ()
        | _ -> ()
    }

    interface IIngestionAttemptStore with
        member this.Begin(container, docId, attemptId, enqueuedChunks) =
            this.Begin(container, docId, attemptId, enqueuedChunks, None)

        member _.Advance(report) = async {
            let! moved =
                records.Advance(
                    report.Scope,
                    ingestionAttemptBlobName report.DocumentId,
                    report.AttemptId,
                    report.Report,
                    knowledgeStep
                )

            match moved with
            | AttemptStep.Unmoved -> return AttemptTransition.Dropped
            | AttemptStep.Moved record when not (IngestionStatus.isTerminal record.Status) ->
                IngestionStatusFeed.publish report.DocumentId record.Status
                return AttemptTransition.Stepped
            | AttemptStep.Moved record ->
                // `Complete` reports the document's FULL chunk count — the
                // display figure — even when the attempt re-embedded only the
                // changed subset.
                let! nextStatus = async {
                    match record.Status with
                    | Complete _ ->
                        match! catalog.TryGetDocument(report.Scope, report.DocumentId) with
                        | Ok(Some existing) -> return Complete existing.ChunkCount
                        | _ -> return record.Status
                    | other -> return other
                }

                let! settled = catalog.TransitionStatus(report.Scope, report.DocumentId, nextStatus, None, None)

                match settled with
                | Applied doc ->
                    IngestionStatusFeed.publish doc.Id doc.Status

                    return
                        AttemptTransition.Terminal(terminalAnnouncement doc.Id doc.FileName doc.UploadedBy doc.Status)
                | NotFound
                | Conflict _ ->
                    clearStatus report.DocumentId
                    return AttemptTransition.Terminal None
        }

        member _.Forget(container, docId) =
            forgetIngestionAttempt storage container docId

/// The observers this module built, each with its attempts, so that they can be
/// told from others; an entry lives as long as its observer.
let private builtHere =
    ConditionalWeakTable<IIngestionStatusObserver, IIngestionAttemptStore>()

/// When two observers are one. A deployment runs one knowledge base, so any
/// two of its observers are equal whatever each was built over; any other
/// observer equals only itself. Registered in the container, where RAG reads
/// it: a root that still passes the knowledge base's observer by hand is
/// observed once, by the one the container holds.
let internal observerIdentity: IEqualityComparer<IIngestionStatusObserver> =
    let isOurs (observer: IIngestionStatusObserver) = builtHere.TryGetValue observer |> fst

    HashIdentity.FromFunctions
        (fun observer ->
            if isOurs observer then
                0
            else
                RuntimeHelpers.GetHashCode observer)
        (fun a b -> obj.ReferenceEquals(a, b) || isOurs a && isOurs b)

/// The knowledge base's ingestion-status observer over an explicit
/// `IKnowledgeCatalogStore`, announcing each terminal transition through
/// `notificationChannel` to the document's uploader.
let makeIngestionStatusObserverWithCatalog
    (storage: IBlobStorage)
    (catalog: IKnowledgeCatalogStore)
    (notificationChannel: INotificationChannel option)
    (logger: ILogger)
    : IIngestionStatusObserver =
    let attempts =
        KnowledgeAttemptStore(storage, catalog, notificationChannel, logger) :> IIngestionAttemptStore

    let observer =
        ToolUp.RAG.IngestionObserver.create attempts notificationChannel logger

    builtHere.Add(observer, attempts)
    observer

/// The knowledge base's ingestion-status observer: the one RAG observer over
/// a `KnowledgeAttemptStore`, announcing each terminal transition through
/// `notificationChannel` to the document's uploader. The AI Assistant
/// subscribes to that key, so the user sees ingestion finish without waiting
/// for the next status poll.
let makeIngestionStatusObserver
    (storage: IBlobStorage)
    (notificationChannel: INotificationChannel option)
    (logger: ILogger)
    : IIngestionStatusObserver =
    makeIngestionStatusObserverWithCatalog
        storage
        (BlobKnowledgeCatalogStore.forStorage storage)
        notificationChannel
        logger

/// A service the composition root registers for every deployment.
let private composed<'T> (services: IServiceProvider) : 'T =
    ServiceComposition.tryService<'T> services
    |> Option.defaultWith (fun () ->
        invalidOp
            $"The knowledge base's ingestion observer needs an {typeof<'T>.Name} and none is registered. The ServerApp composition registers one unconditionally; a host that bypasses it must register one.")

/// The observer over what the running deployment composed: its `IBlobStorage`
/// (the encrypted one where encryption is composed), its
/// `IKnowledgeCatalogStore` or the blob-backed one over that storage, and its
/// notification channel. They are the services the knowledge API reads, so an
/// upload and its completion meet in one place.
let internal ofServices (services: IServiceProvider) : IIngestionStatusObserver =
    let storage = composed<IBlobStorage> services

    let catalog =
        ServiceComposition.tryService<IKnowledgeCatalogStore> services
        |> Option.defaultWith (fun () -> BlobKnowledgeCatalogStore.forStorage storage)

    makeIngestionStatusObserverWithCatalog
        storage
        catalog
        (ServiceComposition.tryService<INotificationChannel> services)
        (composed<ILogger> services)