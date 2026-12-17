// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ClientModel

open Fuaran.MVU
open ToolUp.Platform
open SharedTypes
open PlatformKnowledgeApi
open ToolUp.Remoting.Client
open Fable.Core
open Fable.Core.JsInterop

// Alias for the neutral Platform-side knowledge types.
// Not `open`ed because `SourceLocator` / `ChunkOrigin` case names
// collide with the KB-side `SourceLocation` / `KnowledgeSource` DUs.
module VK = ToolUp.Platform.VectorKnowledgeTypes

/// Which note the editor panel is currently authoring. `CreateNew`
/// means the editor was opened from the "New note" button; `EditExisting`
/// carries the docId of the note being edited.
type NoteEditorTarget =
    | CreateNew
    | EditExisting of docId: string

/// The version-history drawer's state, held for exactly ONE
/// document at a time.
///
/// `Model.VersionHistory = None` is the closed drawer, and that is where
/// every session starts and where a deployment that never composed
/// `withDocumentVersioning` stays forever: nothing is fetched until a
/// drawer is opened, so rendering the document list costs precisely what
/// it cost without version history — no eager N+1 sweep over
/// `GetDocumentVersions` (GP 11 / GP 13).
type VersionHistoryState = {
    /// The lineage id whose history this is.
    DocId: string
    /// The document's file name at open time, carried so the drawer
    /// header reads correctly without looking the document back up (and
    /// so it still reads correctly if a concurrent refresh reorders the
    /// list underneath it).
    FileName: string
    /// `None` while the lazy fetch is in flight. `Some []` is a real
    /// answer, not an error: the server returns `[]` for an id the
    /// caller's scope cannot see rather than an existence signal (GP 4).
    Versions: KnowledgeDocumentVersion list option
    LoadError: string option
    /// Version number whose original is currently being fetched.
    Downloading: int option
    DownloadError: string option
}

type Model = {
    Documents: KnowledgeDocument list
    Uploading: bool
    UploadError: string option
    LoadError: string option
    Resetting: bool

    /// True while a `RefreshAIContextRequested` round-trip is in flight.
    /// Drives the Refresh button's spinner / disabled state. The server
    /// re-publishes the inventory notification synchronously so the
    /// in-flight window is short, but the busy indicator avoids
    /// double-clicks.
    RefreshingAIContext: bool

    // ── Notes ──
    /// Open editor target; `None` means the editor panel is closed.
    /// Title + body drafts live in `React.useState` inside the view —
    /// the model only tracks open/closed and which note is being edited.
    NoteEditor: NoteEditorTarget option
    SavingNote: bool
    NoteSaveError: string option

    // ── Standing AI context ──
    /// `None` until the first GetAIContext returns. After that, `Some None`
    /// means the team has no standing context written; `Some (Some e)` is
    /// the loaded entry.
    AIContext: AIContextEntry option option
    AIContextLoadError: string option
    AIContextEditorOpen: bool
    SavingAIContext: bool
    AIContextSaveError: string option

    // ── Platform Library (read-only view of the Platform Knowledge Base) ──
    /// Cross-team documents the Platform Admin has curated. Read when the
    /// module opens and on `DataRefreshed("PlatformKnowledgeBase", _)`
    /// notifications.
    /// Writes happen exclusively through the separate `_sdk.PlatformKnowledgeAdmin`
    /// module (gated on `canModifyPlatformConfig`) — this list is read-only
    /// here so non-admin users get transparent visibility into the shared
    /// reference content the AI assistant will draw from.
    PlatformDocuments: KnowledgeDocument list
    PlatformDocsLoaded: bool
    PlatformDocsLoading: bool
    PlatformDocsLoadError: string option
    /// Whether the deployment serves the platform library
    /// (`IPlatformKnowledgeApi`), from the module's context; a 404 to a read
    /// made while it was not known makes it `NotServed`. Where it is
    /// `NotServed` the module neither reads nor listens to the library, and
    /// its page says plainly that this deployment has none.
    PlatformLibrary: ApiServed

    // ── Bulk import ──
    /// True while an `ImportBatch` round-trip is in flight. Separate from
    /// `Uploading` so the single-file path's spinner semantics are
    /// untouched (GP 11).
    BulkImporting: bool
    /// The last batch's per-item report, kept until dismissed. This is
    /// the batch's roll-up view: N documents, one summary, one place to
    /// read what was refused and why — instead of N transient toasts a
    /// user cannot scroll back through.
    BulkReport: BulkImportReport option
    BulkImportError: string option

    // ── Version history ──
    /// `None` = the drawer is closed and nothing has been fetched. This
    /// is the only state a single-version / unversioned deployment ever
    /// reaches, because the affordance that opens it is itself gated on
    /// `KnowledgeDocument.Version > 1`.
    VersionHistory: VersionHistoryState option
    /// The Knowledge Base section of
    /// `ClientModuleContext.Messages`, kept from `init` so `update` authors
    /// its errors in the session's language (a locale switch re-initialises
    /// the module).
    Messages: KnowledgeBaseMessages
}

type Msg =
    | LoadDocuments of ApiCall<unit, KnowledgeDocument list>
    | UploadRequested of byte[] * string
    | UploadCompleted of ApiCall<byte[] * string, KnowledgeDocument>
    | DeleteRequested of string
    | DocumentDeleted of string
    /// Replace a document's tag set. The server
    /// normalises and re-stamps the document's chunks, so the returned
    /// document is authoritative for what the tags actually became (a
    /// client that echoed its own input would drift from the canonical
    /// form the retrieval filter matches).
    | SetTagsRequested of docId: string * tags: string list
    | TagsUpdated of KnowledgeDocument
    | SetTagsFailed of string
    /// The upload / delete RPC threw (network, 413, 500, expired auth) — without
    /// these a failed call was swallowed and the spinner hung.
    | UploadFailed of string
    | DeleteFailed of string
    | PollStatuses
    | StatusPolled of string * IngestionStatus
    /// A status poll that failed in transport. Nothing changes: the poll
    /// loop's next cycle asks again while the document is still ingesting.
    | StatusPollFailed of docId: string * reason: string
    | ResetIndexRequested
    | ResetIndexCompleted of Result<unit, string>
    | RefreshAIContextRequested
    | RefreshAIContextCompleted
    | RefreshAIContextFailed of reason: string
    | DocumentsLoadFailed of reason: string
    | DismissError

    // ── Notes ──
    | OpenNoteEditor of NoteEditorTarget
    | CloseNoteEditor
    /// Carries the title + body drafts pulled from React-local state at
    /// click time — the model never stores per-keystroke input.
    | SaveNote of NoteEditorTarget * title: string * body: string
    | NoteSaved of Result<KnowledgeDocument, string>

    // ── Standing AI context ──
    | LoadAIContext of ApiCall<unit, AIContextEntry option>
    | AIContextLoadFailed of reason: string
    | OpenAIContextEditor
    | CloseAIContextEditor
    | SaveAIContext of body: string
    | AIContextSaved of Result<AIContextEntry, string>

    // ── Platform Library ──
    | LoadPlatformDocuments of ApiCall<unit, KnowledgeDocument list>
    | PlatformDocumentsLoadFailed of string
    /// The library read was answered 404: the deployment has
    /// none. An answer, not a failure.
    | PlatformLibraryNotServed

    // ── Bulk import ──
    /// Submit many sources — plain files, archives to expand, or URLs —
    /// as ONE `ImportBatch` call. The view reads the local files itself
    /// (a `FileReader` round-trip is ephemeral view work, exactly as the
    /// single-file path already treats it) and dispatches the assembled
    /// sources.
    | BulkImportRequested of BulkImportSource list
    | BulkImportCompleted of BulkImportReport
    | BulkImportFailed of string
    | DismissBulkReport

    // ── Version history ──
    /// Open the drawer for one document AND start its history fetch.
    /// The fetch is deliberately tied to the open rather than to the
    /// list load: a corpus of N documents would otherwise cost N extra
    /// round-trips on every render to populate an affordance almost
    /// nobody clicks.
    | OpenVersionHistory of docId: string * fileName: string
    | VersionHistoryLoaded of docId: string * versions: KnowledgeDocumentVersion list
    | VersionHistoryFailed of docId: string * reason: string
    | CloseVersionHistory
    /// Fetch and hand a version's preserved original to the browser
    /// through the original-delivery path.
    | DownloadVersionRequested of version: KnowledgeDocumentVersion
    | DownloadVersionSettled of Result<unit, string>

// `withMultipartOptimization` is required for the `byte[]` argument on
// `UploadDocument`: ToolUp.Remoting's default JSON transport encodes byte
// arrays as a JSON array of ints, which the byte[] converter cannot
// deserialise into `System.Byte[]` (it expects base64). Multipart
// sends each byte[]
// arg as `application/octet-stream` and the rest as JSON parts.
let private knowledgeApi =
    Api.makeProxy<KnowledgeApi> (customOptions = (UserSession.withRequestHeaders >> Remoting.withMultipartOptimization))

/// Read-only proxy used by the team-side "Platform Library" page. Writes
/// to the Platform Knowledge Base flow through the separate
/// `_sdk.PlatformKnowledgeAdmin` module's proxy, which is identical at
/// the wire level but kept distinct so an audit by call-site distinguishes
/// the two surfaces.
let private platformKnowledgeApi =
    Api.makeProxy<IPlatformKnowledgeApi> (customOptions = UserSession.withRequestHeaders)

let init (ctx: ClientModuleContext) : Model * Step<Msg, RemoteEffect<Msg>> list =
    ({
        Documents = []
        Uploading = false
        UploadError = None
        LoadError = None
        Resetting = false
        RefreshingAIContext = false

        NoteEditor = None
        SavingNote = false
        NoteSaveError = None

        AIContext = None
        AIContextLoadError = None
        AIContextEditorOpen = false
        SavingAIContext = false
        AIContextSaveError = None

        PlatformDocuments = []
        PlatformDocsLoaded = false
        PlatformDocsLoading = false
        PlatformDocsLoadError = None
        PlatformLibrary = ClientModuleContext.serves (nameof IPlatformKnowledgeApi) ctx

        BulkImporting = false
        BulkReport = None
        BulkImportError = None

        VersionHistory = None
        Messages = ctx.Messages.KnowledgeBase
     },
     [ Then(LoadAIContext(Start())) ])

let private hasNonTerminal (docs: KnowledgeDocument list) =
    docs |> List.exists (fun d -> not (IngestionStatus.isTerminal d.Status))

/// One step's remote calls and follow-ups.
type private Steps = Step<Msg, RemoteEffect<Msg>> list

/// A call's reply, with a failure sent to the call's own failure message.
let private orElse (ofAnswer: 'result -> Msg) (ofFailure: string -> Msg) (reply: Result<'result, exn>) : Msg =
    match reply with
    | Ok answer -> ofAnswer answer
    | Error ex -> ofFailure ex.Message

/// Whether a remote call's failure is the server saying it
/// has no such route: a deployment that does not mount the API.
let internal isNotServed (ex: exn) : bool =
    match ex with
    | :? ProxyRequestException as refused -> refused.StatusCode = 404
    | _ -> false

/// The library read's reply as a message: a 404 is the answer
/// "this deployment has none", any other failure an error, as before.
let internal platformDocumentsAnswer (reply: Result<KnowledgeDocument list, exn>) : Msg =
    match reply with
    | Error ex when isNotServed ex -> PlatformLibraryNotServed
    | _ -> orElse (fun docs -> LoadPlatformDocuments(Finished docs)) PlatformDocumentsLoadFailed reply

/// Schedule a delayed `PollStatuses` dispatch. Used to drive a 2s polling
/// loop while at least one document is non-terminal — the loop self-terminates
/// once every doc reaches `Complete` / `Failed`.
let private schedulePoll () : Steps = [ Do(RemoteEffect.delay "KnowledgeBase.schedulePoll" 2000 PollStatuses) ]

// ─── Original-bytes → browser ──────────
//
// Fetches an original through a scope-gated API and hands it to the
// browser: a new tab where the popup is allowed and the content type
// is passive, a download anchor otherwise. Honours a PDF page locator as a `#page=N` deep
// link where present; other locator kinds have no portable in-document
// anchor and degrade to opening at the top.
//
// This block sits ABOVE `update` because the version-history drawer's
// download arm is an `update` effect and F# resolves in file order. `originalDocumentOpener` (the AI Sources
// panel's bridge, at the foot of this file) still consumes it.

[<Fable.Core.Emit("new Blob([new Uint8Array($0)], { type: $1 })")>]
let private makeOriginalBlob (bytes: byte[]) (mime: string) : obj = jsNative

[<Fable.Core.Emit("URL.createObjectURL($0)")>]
let private createOriginalObjectUrl (blob: obj) : string = jsNative

// Keep the object URL alive long enough for the new tab / download to
// read it, then release it.
[<Fable.Core.Emit("setTimeout(function () { URL.revokeObjectURL($0) }, 60000)")>]
let private revokeOriginalUrlLater (url: string) : unit = jsNative

// Returns the opened Window, or null when the browser blocked the popup.
[<Fable.Core.Emit("window.open($0, '_blank')")>]
let private openOriginalTab (url: string) : obj = jsNative

/// PDF viewers honour a `#page=N` fragment; other locator kinds have no
/// portable in-document anchor, so they degrade to opening at the top.
let private pageFragment (location: VK.SourceLocator option) : string =
    match location with
    | Some(VK.SourceLocator.Page n) -> sprintf "#page=%d" n
    | _ -> ""

let private downloadOriginal (url: string) (fileName: string) : unit =
    let a = Browser.Dom.document.createElement "a" :?> Browser.Types.HTMLAnchorElement

    a.href <- url
    a?download <- fileName
    Browser.Dom.document.body.appendChild a |> ignore
    a.click ()
    Browser.Dom.document.body.removeChild a |> ignore

/// A `blob:` URL is same-origin with the app, so only a passive content
/// type is opened in a tab (`OriginalDisposition.forContentType`). An
/// active or unknown type is re-typed `application/octet-stream` and
/// downloaded: its script never runs in the app's origin.
let private openOriginal (original: OriginalDocument) (location: VK.SourceLocator option) : unit =
    match OriginalDisposition.forContentType original.ContentType with
    | OriginalDisposition.Open ->
        let url =
            createOriginalObjectUrl (makeOriginalBlob original.Content original.ContentType)

        if isNull (openOriginalTab (url + pageFragment location)) then
            // Popup blocked — fall back to a download (loses the page deep
            // link but still delivers the file to the user).
            downloadOriginal url original.FileName

        revokeOriginalUrlLater url
    | OriginalDisposition.Download ->
        let url =
            createOriginalObjectUrl (makeOriginalBlob original.Content OriginalContentType.OctetStream)

        downloadOriginal url original.FileName
        revokeOriginalUrlLater url

/// Deliver a document's preserved original to the browser
/// through the **existing** original-delivery path, rather than through
/// a second byte route invented for the drawer.
///
/// `Inline` takes the blob-URL route above; a `SignedUrl` is opened
/// directly, which is the entire point of that mode — a deployment that
/// composed `withSignedOriginalUrls` keeps the bytes out of the API
/// response, and re-streaming them here would quietly undo it. A
/// deployment that composed nothing gets `Inline` every time and this
/// arm never runs (GP 11).
///
/// Refusals are typed, not thrown (GP 9), and an out-of-scope id is
/// reported in the same words as an absent one so the drawer cannot be
/// used to probe for a document in another tenant's scope (GP 4).
let private deliverOriginal (msgs: KnowledgeErrorMessages) (docId: string) : Async<Result<unit, string>> = async {
    let! result = knowledgeApi.GetOriginalDelivery docId

    match result with
    | Ok(PreviewContent.Inline original) ->
        openOriginal original None
        return Ok()
    | Ok(PreviewContent.SignedUrl(url, _)) ->
        if isNull (openOriginalTab url) then
            return Error msgs.PopupBlocked
        else
            return Ok()
    | Error NotInScope -> return Error msgs.DocumentNotAvailable
    | Error NoOriginalAvailable -> return Error msgs.NoOriginalForVersion
    | Error(OriginalRetrievalFailed _) -> return Error msgs.OriginalFetchFailed
}

/// The transitions, with their remote calls as values.
let update (msg: Msg) (model: Model) : Model * Step<Msg, RemoteEffect<Msg>> list =
    match msg with
    | LoadDocuments(Start()) ->
        model,
        [
            Do(
                RemoteEffect.call
                    "KnowledgeApi.GetDocuments"
                    knowledgeApi.GetDocuments
                    ()
                    (orElse (fun docs -> LoadDocuments(Finished docs)) DocumentsLoadFailed)
            )
        ]

    | LoadDocuments(Finished docs) ->
        let pollCmd = if hasNonTerminal docs then schedulePoll () else []

        {
            model with
                Documents = docs
                LoadError = None
        },
        pollCmd

    | UploadRequested(bytes, fileName) ->
        {
            model with
                Uploading = true
                UploadError = None
        },
        [
            Do(
                RemoteEffect.call
                    "KnowledgeApi.UploadDocument"
                    (fun (b, n) -> knowledgeApi.UploadDocument b n)
                    (bytes, fileName)
                    (orElse (fun doc -> UploadCompleted(Finished doc)) UploadFailed)
            )
        ]

    | UploadCompleted(Finished doc) ->
        match doc.Status with
        // A policy rejection never persisted anything, so it
        // must NOT join the document list. Surface the reason as an upload
        // error instead; no poll loop is needed (nothing is ingesting).
        | IngestionStatus.UploadRejected reason ->
            {
                model with
                    Uploading = false
                    UploadError = Some reason
            },
            []
        | _ ->
            let docs =
                model.Documents |> List.filter (fun d -> d.Id <> doc.Id) |> List.append [ doc ]

            // Newly-uploaded doc starts non-terminal — kick the poll loop in case
            // it had naturally stopped because every prior doc was already terminal.
            {
                model with
                    Documents = docs
                    Uploading = false
            },
            schedulePoll ()

    | UploadCompleted _ ->
        {
            model with
                Uploading = false
                UploadError = Some model.Messages.Errors.UploadFailed
        },
        []

    // ── Bulk import ──

    | BulkImportRequested sources ->
        {
            model with
                BulkImporting = true
                BulkImportError = None
                BulkReport = None
        },
        [
            Do(
                RemoteEffect.call
                    "KnowledgeApi.ImportBatch"
                    knowledgeApi.ImportBatch
                    ({ Sources = sources }: BulkImportRequest)
                    (orElse BulkImportCompleted BulkImportFailed)
            )
        ]

    | BulkImportCompleted report ->
        // Merge every admitted document into the list, replacing any
        // existing entry with the same id — a dedup hit and a versioned
        // supersede both return an id already present, and appending
        // blindly would show it twice.
        let admitted =
            report.Items
            |> List.choose (fun item ->
                match item.Outcome with
                | BulkItemOutcome.Admitted doc ->
                    match doc.Status with
                    | IngestionStatus.UploadRejected _ -> None
                    | _ -> Some doc
                | BulkItemOutcome.Refused _ -> None)

        let admittedIds = admitted |> List.map _.Id |> Set.ofList

        let docs =
            (model.Documents |> List.filter (fun d -> not (admittedIds.Contains d.Id)))
            @ admitted

        {
            model with
                Documents = docs
                BulkImporting = false
                BulkReport = Some report
        },
        // Freshly-admitted documents start non-terminal; restart the poll
        // loop in case it had stopped because everything was terminal.
        (if List.isEmpty admitted then [] else schedulePoll ())

    | BulkImportFailed reason ->
        {
            model with
                BulkImporting = false
                BulkImportError = Some reason
        },
        []

    | DismissBulkReport ->
        {
            model with
                BulkReport = None
                BulkImportError = None
        },
        []

    // ── Version history ──

    | OpenVersionHistory(docId, fileName) ->
        {
            model with
                VersionHistory =
                    Some {
                        DocId = docId
                        FileName = fileName
                        Versions = None
                        LoadError = None
                        Downloading = None
                        DownloadError = None
                    }
        },
        [
            Do(
                RemoteEffect.call
                    "KnowledgeApi.GetDocumentVersions"
                    knowledgeApi.GetDocumentVersions
                    docId
                    (orElse (fun versions -> VersionHistoryLoaded(docId, versions)) (fun reason ->
                        VersionHistoryFailed(docId, reason)))
            )
        ]

    // Both arrival arms are gated on the drawer still being open on the
    // SAME document. Without it, closing the drawer and reopening it on
    // another document during a slow fetch would land the first
    // document's history under the second's heading — a wrong answer
    // that looks exactly like a right one.
    | VersionHistoryLoaded(docId, versions) ->
        match model.VersionHistory with
        | Some state when state.DocId = docId ->
            {
                model with
                    VersionHistory =
                        Some {
                            state with
                                Versions = Some(versions |> List.sortByDescending _.Version)
                                LoadError = None
                        }
            },
            []
        | _ -> model, []

    | VersionHistoryFailed(docId, reason) ->
        match model.VersionHistory with
        | Some state when state.DocId = docId ->
            {
                model with
                    VersionHistory = Some { state with LoadError = Some reason }
            },
            []
        | _ -> model, []

    | CloseVersionHistory -> { model with VersionHistory = None }, []

    | DownloadVersionRequested version ->
        match model.VersionHistory with
        | Some state ->
            {
                model with
                    VersionHistory =
                        Some {
                            state with
                                Downloading = Some version.Version
                                DownloadError = None
                        }
            },
            [
                Do(
                    RemoteEffect.call
                        "KnowledgeApi.GetOriginalDelivery"
                        (deliverOriginal model.Messages.Errors)
                        version.DocumentId
                        (RemoteEffect.flatten >> DownloadVersionSettled)
                )
            ]
        | None -> model, []

    | DownloadVersionSettled result ->
        match model.VersionHistory with
        | Some state ->
            {
                model with
                    VersionHistory =
                        Some {
                            state with
                                Downloading = None
                                DownloadError =
                                    match result with
                                    | Ok() -> None
                                    | Error reason -> Some reason
                        }
            },
            []
        | None -> model, []

    | DeleteRequested docId ->
        model,
        [
            Do(
                RemoteEffect.call
                    "KnowledgeApi.DeleteDocument"
                    knowledgeApi.DeleteDocument
                    docId
                    (orElse (fun _ -> DocumentDeleted docId) DeleteFailed)
            )
        ]

    | DocumentDeleted docId ->
        let docs = model.Documents |> List.filter (fun d -> d.Id <> docId)
        { model with Documents = docs }, []

    | SetTagsRequested(docId, tags) ->
        model,
        [
            Do(
                RemoteEffect.call
                    "KnowledgeApi.SetDocumentTags"
                    knowledgeApi.SetDocumentTags
                    { DocId = docId; Tags = tags }
                    (fun reply ->
                        match RemoteEffect.flatten reply with
                        | Ok doc -> TagsUpdated doc
                        | Error reason -> SetTagsFailed reason)
            )
        ]

    | TagsUpdated doc ->
        // Replace in place with the SERVER's document: tags are
        // normalised server-side (trimmed, lower-cased, de-duplicated,
        // capped), and the canonical form is what the retrieval filter
        // matches, so echoing the raw input would show the user a tag
        // that narrows nothing.
        let docs = model.Documents |> List.map (fun d -> if d.Id = doc.Id then doc else d)

        { model with Documents = docs }, []

    | SetTagsFailed reason ->
        {
            model with
                LoadError = Some(model.Messages.Errors.TagsUpdateFailed reason)
        },
        []

    | UploadFailed reason ->
        {
            model with
                Uploading = false
                UploadError = Some reason
        },
        []

    | DeleteFailed reason ->
        {
            model with
                LoadError = Some(model.Messages.Errors.DeleteFailed reason)
        },
        []

    | PollStatuses ->
        // Fire all status fetches in parallel and queue the next poll cycle.
        // Scheduling here (rather than in `StatusPolled`) keeps one poll loop
        // running per session — N parallel `StatusPolled` returns would
        // otherwise each schedule their own next cycle and fan out.
        let nonTerminal =
            model.Documents
            |> List.filter (fun d -> not (IngestionStatus.isTerminal d.Status))

        let fetchCmds =
            nonTerminal
            |> List.map (fun doc ->
                Do(
                    RemoteEffect.call
                        "KnowledgeApi.GetStatus"
                        knowledgeApi.GetStatus
                        doc.Id
                        (orElse (fun status -> StatusPolled(doc.Id, status)) (fun reason ->
                            StatusPollFailed(doc.Id, reason)))
                ))

        let nextPoll = if not nonTerminal.IsEmpty then schedulePoll () else []

        model, nextPoll @ fetchCmds

    | StatusPolled(docId, status) ->
        let docs =
            model.Documents
            |> List.map (fun d -> if d.Id = docId then { d with Status = status } else d)

        { model with Documents = docs }, []

    | StatusPollFailed _ -> model, []

    | ResetIndexRequested ->
        { model with Resetting = true },
        [
            Do(
                RemoteEffect.call
                    "KnowledgeApi.ResetIndex"
                    knowledgeApi.ResetIndex
                    ()
                    (RemoteEffect.flatten >> ResetIndexCompleted)
            )
        ]

    | ResetIndexCompleted(Ok()) ->
        // Server publishes `DataRefreshed("KnowledgeBase", _)` after the wipe;
        // the view's notification subscription reloads the document list.
        // Eagerly clearing here keeps the UI feeling responsive while the
        // round-trip completes.
        {
            model with
                Documents = []
                Resetting = false
                UploadError = None
                LoadError = None
        },
        []

    | ResetIndexCompleted(Error reason) ->
        {
            model with
                Resetting = false
                UploadError = Some(model.Messages.Errors.ResetFailed reason)
        },
        []

    | RefreshAIContextRequested ->
        {
            model with
                RefreshingAIContext = true
        },
        [
            Do(
                RemoteEffect.call
                    "KnowledgeApi.RefreshAIContext"
                    knowledgeApi.RefreshAIContext
                    ()
                    (orElse (fun () -> RefreshAIContextCompleted) RefreshAIContextFailed)
            )
        ]

    | RefreshAIContextCompleted ->
        {
            model with
                RefreshingAIContext = false
        },
        []

    | RefreshAIContextFailed reason ->
        {
            model with
                RefreshingAIContext = false
                UploadError = Some reason
        },
        []

    | DocumentsLoadFailed reason -> { model with LoadError = Some reason }, []

    | DismissError ->
        {
            model with
                UploadError = None
                LoadError = None
                NoteSaveError = None
                AIContextSaveError = None
                AIContextLoadError = None
        },
        []

    // ── Notes ──

    | OpenNoteEditor target ->
        {
            model with
                NoteEditor = Some target
                NoteSaveError = None
        },
        []

    | CloseNoteEditor ->
        {
            model with
                NoteEditor = None
                NoteSaveError = None
        },
        []

    | SaveNote(target, title, body) ->
        let cmd =
            match target with
            | CreateNew ->
                RemoteEffect.call
                    "KnowledgeApi.AddNote"
                    knowledgeApi.AddNote
                    { Title = title; Body = body }
                    (RemoteEffect.flatten >> NoteSaved)
            | EditExisting docId ->
                RemoteEffect.call
                    "KnowledgeApi.UpdateNote"
                    knowledgeApi.UpdateNote
                    {
                        DocId = docId
                        Title = title
                        Body = body
                    }
                    (RemoteEffect.flatten >> NoteSaved)

        {
            model with
                SavingNote = true
                NoteSaveError = None
        },
        [ Do cmd ]

    | NoteSaved(Ok doc) ->
        let docs =
            model.Documents |> List.filter (fun d -> d.Id <> doc.Id) |> List.append [ doc ]

        {
            model with
                Documents = docs
                SavingNote = false
                NoteEditor = None
                NoteSaveError = None
        },
        // Newly-saved note starts non-terminal — make sure the poll loop
        // is running. `schedulePoll` is idempotent w.r.t. state, the loop
        // self-terminates when no doc is non-terminal.
        schedulePoll ()

    | NoteSaved(Error reason) ->
        {
            model with
                SavingNote = false
                NoteSaveError = Some reason
        },
        []

    // ── Standing AI context ──

    | LoadAIContext(Start()) ->
        model,
        [
            Do(
                RemoteEffect.call
                    "KnowledgeApi.GetAIContext"
                    knowledgeApi.GetAIContext
                    ()
                    (orElse (fun entry -> LoadAIContext(Finished entry)) AIContextLoadFailed)
            )
        ]

    | LoadAIContext(Finished entry) ->
        {
            model with
                AIContext = Some entry
                AIContextLoadError = None
        },
        []

    | AIContextLoadFailed reason ->
        {
            model with
                AIContextLoadError = Some reason
        },
        []

    | OpenAIContextEditor ->
        {
            model with
                AIContextEditorOpen = true
                AIContextSaveError = None
        },
        []

    | CloseAIContextEditor ->
        {
            model with
                AIContextEditorOpen = false
                AIContextSaveError = None
        },
        []

    | SaveAIContext body ->
        {
            model with
                SavingAIContext = true
                AIContextSaveError = None
        },
        [
            Do(
                RemoteEffect.call
                    "KnowledgeApi.SetAIContext"
                    knowledgeApi.SetAIContext
                    body
                    (RemoteEffect.flatten >> AIContextSaved)
            )
        ]

    | AIContextSaved(Ok entry) ->
        {
            model with
                AIContext = Some(Some entry)
                AIContextEditorOpen = false
                SavingAIContext = false
                AIContextSaveError = None
        },
        []

    | AIContextSaved(Error reason) ->
        {
            model with
                SavingAIContext = false
                AIContextSaveError = Some reason
        },
        []

    // ── Platform Library ──

    // A deployment with no platform library is asked nothing.
    | LoadPlatformDocuments(Start()) when model.PlatformLibrary = ApiServed.NotServed -> model, []

    | LoadPlatformDocuments(Start()) ->
        {
            model with
                PlatformDocsLoading = true
                PlatformDocsLoadError = None
        },
        [
            Do(
                RemoteEffect.call
                    "IPlatformKnowledgeApi.ListPlatformDocuments"
                    platformKnowledgeApi.ListPlatformDocuments
                    ()
                    platformDocumentsAnswer
            )
        ]

    | LoadPlatformDocuments(Finished docs) ->
        {
            model with
                PlatformDocuments = docs |> List.sortByDescending _.UploadedAt
                PlatformDocsLoaded = true
                PlatformDocsLoading = false
                PlatformDocsLoadError = None
        },
        []

    | PlatformDocumentsLoadFailed reason ->
        {
            model with
                PlatformDocsLoaded = true
                PlatformDocsLoading = false
                PlatformDocsLoadError = Some reason
        },
        []

    | PlatformLibraryNotServed ->
        {
            model with
                PlatformLibrary = ApiServed.NotServed
                PlatformDocsLoaded = true
                PlatformDocsLoading = false
                PlatformDocsLoadError = None
        },
        []

// ─── Narrative → KB commit handler ─────────────────────
//
// `narrativeCommitHandler` is a value the SDK reads from
// `ClientConfig.Composition.Handlers.NarrativeCommitHandler` at boot. It brokers
// the `Save to Knowledge Base` button in `NarrativeRenderer`.
//
// Was (legacy):
//   let installNarrativeCommit () : unit =
//       ... do Toolup.NarrativeCommit.install { Submit = submit }
//
// Now:
//   let narrativeCommitHandler : NarrativeCommitHandler = { Submit = submit }
//
// Consumer migration:
//   // was: KnowledgeBaseView.installNarrativeCommit ()
//   // now: Handlers = { ... NarrativeCommitHandler =
//   //                          Some KnowledgeBaseView.narrativeCommitHandler }

let private submitNarrative
    (doc: ToolUp.Platform.Narrative.NarrativeDocument)
    (overwrite: bool)
    : Async<NarrativeCommitResult> =
    async {
        let! result =
            knowledgeApi.IngestNarrative {
                Document = doc
                Overwrite = overwrite
            }

        match result with
        | Ok kbDoc -> return NarrativeCommitResult.Committed(kbDoc.Id, kbDoc.FileName)
        | Error SharedTypes.MissingProvenance -> return NarrativeCommitResult.MissingProvenance
        | Error(SharedTypes.DuplicateExists existing) ->
            let generatedAt =
                match existing.Source with
                | FromNarrative src -> src.GeneratedAt
                | UploadedFile
                | Note _ -> existing.UploadedAt

            return NarrativeCommitResult.Duplicate(existing.FileName, generatedAt)
        | Error(SharedTypes.IngestFailed reason) -> return NarrativeCommitResult.Failed reason
    }

/// Companion-exported NarrativeCommit handler. Add to
/// `ClientConfig.Composition.Handlers.NarrativeCommitHandler` (as `Some
/// KnowledgeBaseView.narrativeCommitHandler`) to enable
/// `NarrativeRenderer`'s "Save to Knowledge Base" button.
let narrativeCommitHandler: NarrativeCommitHandler = { Submit = submitNarrative }

/// Companion-exported "view original" opener. Registered into
/// `ToolUp.Platform.OriginalDocumentBridge` by `KnowledgeBaseView.register`
/// so the AI Sources panel can open a citation's original document
/// without a compile-time edge onto the Knowledge Base.
let originalDocumentOpener: ToolUp.Platform.OriginalDocumentBridge.OriginalDocumentOpener =
    fun (catalog: MessageCatalog) (originalRef: VK.OriginalDocumentRef) -> async {
        let msgs = catalog.KnowledgeBase.Errors
        let! result = knowledgeApi.GetOriginalDocument originalRef.DocumentId

        match result with
        | Ok original ->
            openOriginal original originalRef.Location
            return Ok()
        // Out-of-scope is deliberately indistinguishable from absent —
        // no existence oracle (GP 4).
        | Error NotInScope -> return Error msgs.SourceNotAvailable
        | Error NoOriginalAvailable -> return Error msgs.SourceHasNoOriginal
        | Error(OriginalRetrievalFailed _) -> return Error msgs.OriginalOpenFailed
    }