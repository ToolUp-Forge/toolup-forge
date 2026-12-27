module KnowledgeBase.ServerApiNarrative

open System
open System.Text
open ToolUp.Platform
open KnowledgeBase.ServerKnowledgeAuditEvents
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.VectorKnowledgeTypes
open ToolUp.Platform.Narrative
open ToolUp.RAG.Chunking
open ToolUp.RAG.IngestionTypes
open SharedTypes
open KnowledgeBase.ServerExtractors
open KnowledgeBase.ServerKnowledgeCatalogStore
open KnowledgeBase.ServerIndexStorage
open KnowledgeBase.ServerIngestionObserver
open KnowledgeBase.ServerApiDeps
open ToolUp.Platform.Infra
open ToolUp.Platform.Compose

/// The narrative-commit egress door. Every reference the document cites —
/// a Metric span's, a chart `Component`'s `factRefs` binding — is read as a
/// `CitationRef` and judged at the `FactNarrativePublication` surface by the
/// composed citation gate, each kind by its own authority. A document citing
/// anything the gate does not admit is refused commit to the (surfaceable)
/// knowledge base — the chunks would otherwise carry it into retrieval for
/// the whole scope. Returns `Some diagnostic` naming the offending refs and
/// why (a policy, never a value); `None` when everything is admitted or the
/// document cites nothing. With no gate composed a Fact is admitted (GP 13 /
/// plan D17 — a deployment without classified facts is byte-identical) and
/// every other kind is refused, as is a reference of no kind the citation
/// algebra reads. Each deny is audited by the gate that judged it (GP 6).
///
/// This commit-time judgement is the cheaper FIRST filter, not the last
/// word: the chunks a committed document produces carry its citations under
/// `_factRefs`, and the retrieval pipeline re-judges every one at the
/// `FactRetrieval` surface on every retrieval. A reference that becomes
/// non-disclosable after commit therefore drops the chunks citing it
/// without re-indexing; the retrieval-time check is the authoritative one.
let private disclosureRefusalFor (deps: KnowledgeApiDeps) (document: NarrativeDocument) : Async<string option> = async {
    match NarrativeFacts.factRefs document |> Set.toList with
    | [] -> return None
    | references ->
        let citations, unreadable = NarrativeFacts.CitationRef.parseAll references

        let! verdicts =
            CitationDisclosure.judge deps.DisclosureGate deps.UserId.Value FactNarrativePublication citations

        let offending =
            (unreadable |> List.map (sprintf "%s (not a reference of any citable kind)"))
            @ (citations
               |> List.choose (fun citation ->
                   match CitationDisclosure.verdictFor verdicts citation with
                   | CitationVerdict.Disclosable -> None
                   | verdict -> Some(CitationDisclosure.describe citation verdict)))

        match offending with
        | [] -> return None
        | offending ->
            return
                Some(
                    sprintf
                        "Narrative commit refused: %d reference(s) are not disclosable — %s. Remove or replace the offending metric spans or chart bindings, or have the references reclassified, then commit again."
                        offending.Length
                        (String.concat "; " offending)
                )
}

let private emptyElementSentinelPrefix =
    NarrativeMarkdown.render {
        Title = "T"
        Subtitle = None
        Sections = [
            {
                Id = "s"
                Heading = "H"
                Subheading = None
                Elements = []
            }
        ]
        Provenance = None
        Lang = None
        CanonicalUrl = None
    }

let private renderSingleElementMarkdown (element: NarrativeElement) : string =
    let rendered =
        NarrativeMarkdown.render {
            Title = "T"
            Subtitle = None
            Sections = [
                {
                    Id = "s"
                    Heading = "H"
                    Subheading = None
                    Elements = [ element ]
                }
            ]
            Provenance = None
            Lang = None
            CanonicalUrl = None
        }

    if rendered.Length <= emptyElementSentinelPrefix.Length then
        ""
    else
        rendered.Substring(emptyElementSentinelPrefix.Length).Trim()

let private renderSectionBodyMarkdown (section: NarrativeSection) : string =
    let emptyTitlePrefix =
        NarrativeMarkdown.render {
            Title = "T"
            Subtitle = None
            Sections = []
            Provenance = None
            Lang = None
            CanonicalUrl = None
        }

    let rendered =
        NarrativeMarkdown.render {
            Title = "T"
            Subtitle = None
            Sections = [ section ]
            Provenance = None
            Lang = None
            CanonicalUrl = None
        }

    if rendered.Length <= emptyTitlePrefix.Length then
        ""
    else
        rendered.Substring(emptyTitlePrefix.Length).Trim()

let rec private inlinePlainText (spans: InlineSpan list) : string =
    spans
    |> List.map (function
        | InlineSpan.Text t
        | InlineSpan.Strong t
        | InlineSpan.Emphasis t
        | InlineSpan.Code t -> t
        | InlineSpan.Metric(label, value, _) ->
            if String.IsNullOrWhiteSpace label then
                value
            else
                label + " " + value
        | InlineSpan.Link(_, inner) -> inlinePlainText inner
        | InlineSpan.Image(_, alt, _) -> alt
        | InlineSpan.Br -> " ")
    |> String.concat ""
    |> _.Trim()

let private stampNarrativeExtras
    (citations: NarrativeFacts.CitationRef list)
    (extraMeta: Map<string, string>)
    (chunk: TextChunk)
    : TextChunk =
    let withExtra =
        extraMeta
        |> Map.fold (fun (acc: Map<string, string>) k v -> acc.Add(k, v)) chunk.Metadata

    let withCitations =
        match citations with
        | [] -> withExtra
        | refs -> withExtra.Add(ChunkMetadata.FactRefsKey, NarrativeFacts.CitationRef.encodeMetadata refs)

    { chunk with Metadata = withCitations }

/// Render `document` to `fullMarkdown` and emit hierarchical parent section containers
/// plus searchable child leaf chunks across sections, subheadings, cards, accordions,
/// tabs, tables, and code blocks with exact `SourceSpan`s into `fullMarkdown`.
let internal buildNarrativeChunks
    (docId: string)
    (fileName: string)
    (document: NarrativeDocument)
    : string * TextChunk list =
    let fullMarkdown = NarrativeMarkdown.render document
    let out = ResizeArray<TextChunk>()
    let mutable docCursor = 0

    let titlePath =
        if String.IsNullOrWhiteSpace document.Title then
            []
        else
            [ document.Title.Trim() ]

    let locateInFull (cursor: int) (needle: string) : (int * int * int) option =
        if String.IsNullOrWhiteSpace needle then
            None
        else
            let idx = fullMarkdown.IndexOf(needle, cursor, StringComparison.Ordinal)

            if idx >= 0 then
                let endIdx = idx + needle.Length
                Some(idx, endIdx, endIdx)
            else
                None

    let rec sectionPresentationProps (elements: NarrativeElement list) : Map<string, string> =
        elements
        |> List.fold
            (fun (acc: Map<string, string>) el ->
                match el with
                | NarrativeElement.Component(_, props) ->
                    let acc =
                        match props.TryFind "presentationRequest" with
                        | Some req when not (String.IsNullOrWhiteSpace req) ->
                            acc.Add(ChunkStructure.PresentationRequestKey, req)
                        | _ -> acc

                    match props.TryFind "presentationKind" with
                    | Some kind when not (String.IsNullOrWhiteSpace kind) ->
                        acc.Add(ChunkStructure.PresentationKindKey, kind)
                    | _ -> acc
                | NarrativeElement.Card spec ->
                    sectionPresentationProps spec.Body |> Map.fold (fun m k v -> m.Add(k, v)) acc
                | NarrativeElement.Accordion panels
                | NarrativeElement.Tabs panels ->
                    panels
                    |> List.collect snd
                    |> sectionPresentationProps
                    |> Map.fold (fun m k v -> m.Add(k, v)) acc
                | _ -> acc)
            Map.empty

    for i, section in List.indexed document.Sections do
        let sectionMarkdown = renderSectionBodyMarkdown section

        let secStart, secEnd =
            match locateInFull docCursor sectionMarkdown with
            | Some(s, e, _) -> s, e
            | None -> docCursor, docCursor

        let mutable elemCursor = secStart

        let sectionPath =
            if String.IsNullOrWhiteSpace section.Heading then
                titlePath
            else
                titlePath @ [ section.Heading.Trim() ]

        let sectionCitations =
            NarrativeFacts.factRefsInSection section
            |> NarrativeFacts.CitationRef.parseAll
            |> fst

        let sectionPresMeta = sectionPresentationProps section.Elements

        let childLeaves =
            ResizeArray<string list * string * SourceSpan option * Map<string, string>>()

        let emitBlock (headingPath: string list) (block: AstBlock) (extraMeta: Map<string, string>) =
            for (pieceText, pieceSpan) in splitAstBlock ChunkingConfig.defaults (Some fullMarkdown) block do
                childLeaves.Add(headingPath, pieceText, pieceSpan, extraMeta)

        let rec walkElements
            (basePath: string list)
            (subHeadings: (int * string) list)
            (elements: NarrativeElement list)
            : (int * string) list =
            let mutable activeSubs = subHeadings

            let currentPath () = basePath @ (activeSubs |> List.map snd)

            for el in elements do
                match el with
                | NarrativeElement.Heading(level, spans) ->
                    let hText = inlinePlainText spans
                    let clamped = max 3 (min 6 level)
                    let rendered = renderSingleElementMarkdown el

                    match locateInFull elemCursor rendered with
                    | Some(_, _, nextCur) -> elemCursor <- nextCur
                    | None -> ()

                    if not (String.IsNullOrWhiteSpace hText) then
                        activeSubs <- (activeSubs |> List.filter (fun (l, _) -> l < clamped)) @ [ clamped, hText ]
                | NarrativeElement.Card spec ->
                    let cardPath =
                        match spec.Heading with
                        | Some h when not (String.IsNullOrWhiteSpace h) ->
                            let hLine =
                                renderSingleElementMarkdown (NarrativeElement.Heading(3, [ InlineSpan.Text h ]))

                            match locateInFull elemCursor hLine with
                            | Some(_, _, nextCur) -> elemCursor <- nextCur
                            | None -> ()

                            currentPath () @ [ h.Trim() ]
                        | _ -> currentPath ()

                    match spec.Image with
                    | Some img ->
                        let imgEl = NarrativeElement.ImageGallery [ img ]
                        let rendered = renderSingleElementMarkdown imgEl

                        match locateInFull elemCursor rendered with
                        | Some(s, e, nextCur) ->
                            elemCursor <- nextCur

                            emitBlock
                                cardPath
                                {
                                    Kind = AstBlockKind.Paragraph
                                    Text = fullMarkdown.Substring(s, e - s)
                                    Span = SourceSpan.create fullMarkdown s e
                                    TableRows = None
                                }
                                sectionPresMeta
                        | None -> ()
                    | None -> ()

                    let _ = walkElements cardPath [] spec.Body
                    ()
                | NarrativeElement.Accordion panels
                | NarrativeElement.Tabs panels ->
                    let outerPath = currentPath ()

                    for (panelTitle, panelBody) in panels do
                        let trimmedTitle = panelTitle.Trim()

                        let panelHeaderMd =
                            renderSingleElementMarkdown (NarrativeElement.Paragraph [ InlineSpan.Strong panelTitle ])

                        match locateInFull elemCursor panelHeaderMd with
                        | Some(_, _, nextCur) -> elemCursor <- nextCur
                        | None -> ()

                        let panelPath =
                            if String.IsNullOrWhiteSpace trimmedTitle then
                                outerPath
                            else
                                outerPath @ [ trimmedTitle ]

                        let _ = walkElements panelPath [] panelBody
                        ()
                | NarrativeElement.Divider ->
                    let rendered = renderSingleElementMarkdown el

                    match locateInFull elemCursor rendered with
                    | Some(_, _, nextCur) -> elemCursor <- nextCur
                    | None -> ()
                | NarrativeElement.Table _ ->
                    let rendered = renderSingleElementMarkdown el

                    match locateInFull elemCursor rendered with
                    | Some(s, e, nextCur) ->
                        elemCursor <- nextCur
                        let slice = fullMarkdown.Substring(s, e - s)
                        let parsed = parseMarkdownAst 6 slice

                        let tableRows =
                            parsed
                            |> List.collect _.Blocks
                            |> List.tryPick _.TableRows
                            |> Option.map (fun (hdr, rows) ->
                                hdr,
                                rows
                                |> List.map (fun (rText, rSpan) ->
                                    let absRowSpan =
                                        rSpan
                                        |> Option.bind (fun rs ->
                                            SourceSpan.create fullMarkdown (s + rs.StartOffset) (s + rs.EndOffset))

                                    rText, absRowSpan))

                        emitBlock
                            (currentPath ())
                            {
                                Kind = AstBlockKind.Table
                                Text = slice
                                Span = SourceSpan.create fullMarkdown s e
                                TableRows = tableRows
                            }
                            sectionPresMeta
                    | None -> ()
                | NarrativeElement.CodeBlock _ ->
                    let rendered = renderSingleElementMarkdown el

                    match locateInFull elemCursor rendered with
                    | Some(s, e, nextCur) ->
                        elemCursor <- nextCur

                        emitBlock
                            (currentPath ())
                            {
                                Kind = AstBlockKind.CodeBlock
                                Text = fullMarkdown.Substring(s, e - s)
                                Span = SourceSpan.create fullMarkdown s e
                                TableRows = None
                            }
                            sectionPresMeta
                    | None -> ()
                | NarrativeElement.Component(_, props) ->
                    let rendered = renderSingleElementMarkdown el

                    let compMeta =
                        let m =
                            match props.TryFind "presentationRequest" with
                            | Some r when not (String.IsNullOrWhiteSpace r) ->
                                sectionPresMeta.Add(ChunkStructure.PresentationRequestKey, r)
                            | _ -> sectionPresMeta

                        match props.TryFind "presentationKind" with
                        | Some k when not (String.IsNullOrWhiteSpace k) -> m.Add(ChunkStructure.PresentationKindKey, k)
                        | _ -> m

                    match locateInFull elemCursor rendered with
                    | Some(s, e, nextCur) ->
                        elemCursor <- nextCur

                        // Emit a dedicated leaf for a component only when the section carries no prose/table siblings,
                        // or when the component carries explicit presentation summary prose in `summary`.
                        let summaryText =
                            match props.TryFind "summary" with
                            | Some summary when not (String.IsNullOrWhiteSpace summary) -> summary
                            | _ -> fullMarkdown.Substring(s, e - s)

                        if section.Elements.Length = 1 || props.ContainsKey "summary" then
                            emitBlock
                                (currentPath ())
                                {
                                    Kind = AstBlockKind.Paragraph
                                    Text = summaryText
                                    Span = SourceSpan.create fullMarkdown s e
                                    TableRows = None
                                }
                                compMeta
                    | None -> ()
                | _ ->
                    let rendered = renderSingleElementMarkdown el

                    match locateInFull elemCursor rendered with
                    | Some(s, e, nextCur) ->
                        elemCursor <- nextCur

                        emitBlock
                            (currentPath ())
                            {
                                Kind = AstBlockKind.Paragraph
                                Text = fullMarkdown.Substring(s, e - s)
                                Span = SourceSpan.create fullMarkdown s e
                                TableRows = None
                            }
                            sectionPresMeta
                    | None -> ()

            activeSubs

        let _ = walkElements sectionPath [] section.Elements

        if
            childLeaves.Count = 0
            && not (String.IsNullOrWhiteSpace sectionMarkdown)
            && secEnd > secStart
        then
            childLeaves.Add(
                sectionPath,
                fullMarkdown.Substring(secStart, secEnd - secStart),
                SourceSpan.create fullMarkdown secStart secEnd,
                sectionPresMeta
            )

        docCursor <- max docCursor secEnd

        if childLeaves.Count > 0 then
            let src: SourceReference = {
                DocumentId = docId
                DocumentName = fileName
                FileType = "narrative"
                Location = Section section.Heading
                IndexedAt = DateTimeOffset.UtcNow
            }

            let parentHeader = sprintf "Section %d · %s" (i + 1) section.Heading
            let parentOrd = out.Count

            let parentChunk =
                makeChunk Narrative fileName parentHeader sectionMarkdown src
                |> ChunkStructure.stampParentContainer sectionPath
                |> stampNarrativeExtras sectionCitations sectionPresMeta

            out.Add parentChunk

            for (leafPath, leafText, leafSpan, leafMeta) in childLeaves do
                let breadcrumb =
                    match leafPath with
                    | _ :: tail when not tail.IsEmpty -> String.concat " > " tail
                    | _ -> section.Heading

                let childHeader = sprintf "Section %d · %s" (i + 1) breadcrumb

                let childChunk =
                    makeChunk Narrative fileName childHeader leafText src
                    |> ChunkStructure.stampChildLeaf (Some parentOrd) leafPath leafSpan
                    |> stampNarrativeExtras sectionCitations leafMeta

                out.Add childChunk

    fullMarkdown, List.ofSeq out

let ingestNarrative
    (deps: KnowledgeApiDeps)
    (request: IngestNarrativeRequest)
    : Async<Result<KnowledgeDocument, IngestNarrativeError>> =
    async {
        // Disclosure egress check before anything is
        // persisted; the refusal diagnostic rides the existing
        // `IngestFailed` wire case (additive — no client change).
        let! disclosureDiagnostic = disclosureRefusalFor deps request.Document

        match request.Document.Provenance, disclosureDiagnostic with
        | None, _ -> return Error MissingProvenance
        | _, Some diagnostic -> return Error(IngestFailed diagnostic)
        | Some prov, None ->
            let catalog = KnowledgeApiDeps.catalogStore deps

            match! catalog.FindByProvenance(deps.Scope.Container, prov.ModuleId, prov.SettingsKey) with
            | Error error -> return Error(IngestFailed(CatalogReadError.describe error))
            | Ok duplicate ->

                match duplicate, request.Overwrite with
                | Some existingDoc, false -> return Error(DuplicateExists existingDoc)
                | _ ->
                    // Use existing docId on overwrite so vector-store upserts replace by
                    // chunkId; mint a new id otherwise.
                    let docId =
                        match duplicate with
                        | Some d -> d.Id
                        | None -> Guid.NewGuid().ToString()

                    let fileName =
                        sprintf "%s.narrative.md" (KnowledgeBase.ServerNotes.sanitiseTitle request.Document.Title)

                    let fullMarkdown, rawChunks = buildNarrativeChunks docId fileName request.Document
                    let markdownBytes = Encoding.UTF8.GetBytes fullMarkdown
                    let sizeBytes = int64 markdownBytes.Length
                    let uploadedAt = DateTimeOffset.UtcNow

                    let version =
                        match duplicate with
                        | Some existingDoc -> existingDoc.Version + 1
                        | None -> 1

                    let rawAsOf, validFrom, validTo = NarrativeFacts.NarrativeTemporal.windowOf prov

                    let effectiveAsOf =
                        if rawAsOf <= DateTimeOffset.MinValue then
                            uploadedAt
                        else
                            rawAsOf

                    let chunks =
                        rawChunks
                        |> List.map (fun c -> {
                            c with
                                Metadata =
                                    NarrativeFacts.NarrativeTemporal.stampVersionMetadata
                                        deps.Scope.Container
                                        docId
                                        version
                                        effectiveAsOf
                                        validFrom
                                        validTo
                                        None
                                        c.Metadata
                        })

                    let doc: KnowledgeDocument = {
                        Id = docId
                        FileName = fileName
                        FileType = "narrative"
                        UploadedAt = uploadedAt
                        UploadedBy = deps.UserId.Value
                        Status = Queued
                        SizeBytes = sizeBytes
                        ChunkCount = chunks.Length
                        Source =
                            FromNarrative {
                                ModuleId = prov.ModuleId
                                PageRoute = prov.PageRoute
                                SettingsKey = prov.SettingsKey
                                SettingsDisplay = prov.SettingsDisplay
                                GeneratedAt = prov.GeneratedAt
                            }
                        // Narratives dedup by provenance
                        // (`DuplicateExists` + `Overwrite`), not content hash.
                        ContentHash = None
                        Version = version
                        // Narrative documents carry no tags.
                        // `SetDocumentTags` refuses them outright rather than
                        // writing a tag that could never reach a retrieval
                        // filter: these chunks are produced by the owning
                        // module, so nothing here would re-stamp them.
                        Tags = []
                    }

                    let rawBlobName = sprintf "knowledge/%s/%s" docId fileName
                    let versionArchiveBlobName = versionedOriginalBlobName docId version fileName

                    // If superseding a pre-bitemporal narrative that had no version-ledger row yet,
                    // preserve its live markdown before overwriting the live blob path.
                    let! priorHistory =
                        match duplicate with
                        | Some existingDoc ->
                            KnowledgeCatalogTemporal.listTemporalVersions catalog deps.Scope.Container existingDoc.Id
                        | None -> async.Return []

                    let existingLedgerEntry =
                        match duplicate with
                        | Some existingDoc ->
                            priorHistory |> List.tryFind (fun e -> e.Version.Version = existingDoc.Version)
                        | None -> None

                    let! legacyArchiveOk = async {
                        match duplicate, existingLedgerEntry with
                        | Some existingDoc, None ->
                            let legacyBlob =
                                versionedOriginalBlobName existingDoc.Id existingDoc.Version existingDoc.FileName

                            match! deps.Storage.Download(deps.Scope.Container, rawBlobName) with
                            | Ok priorBytes ->
                                match! deps.Storage.Upload(deps.Scope.Container, legacyBlob, priorBytes) with
                                | Ok _ -> return Ok()
                                | Error err -> return Error err
                            | Error _ -> return Ok()
                        | _ -> return Ok()
                    }

                    match legacyArchiveOk with
                    | Error storageError ->
                        return
                            Error(
                                IngestFailed(
                                    sprintf "The superseded narrative version could not be archived: %s" storageError
                                )
                            )
                    | Ok() ->
                        match! deps.Storage.Upload(deps.Scope.Container, versionArchiveBlobName, markdownBytes) with
                        | Error storageError ->
                            return Error(IngestFailed(sprintf "The narrative could not be stored: %s" storageError))
                        | Ok _ ->
                            match! deps.Storage.Upload(deps.Scope.Container, rawBlobName, markdownBytes) with
                            | Error storageError ->
                                return Error(IngestFailed(sprintf "The narrative could not be stored: %s" storageError))
                            | Ok _ ->
                                // Clean up unversioned `{docId}:chunk:{i}` chunks only when upgrading a
                                // legacy narrative that had no bitemporal version-ledger record yet;
                                // versioned `{docId}:v:{v}:chunk:{i}` chunks remain stored for `AsOf` replay.
                                match duplicate, existingLedgerEntry, deps.IndexLifecycle with
                                | Some existingDoc, None, Some lifecycle when existingDoc.ChunkCount > 0 ->
                                    let! report =
                                        lifecycle.DeleteDocument deps.VectorScope existingDoc.Id existingDoc.ChunkCount

                                    if
                                        not (ToolUp.Platform.Infra.IIndexLifecycle.IndexLifecycleReport.isClean report)
                                    then
                                        deps.Logger.Warn(
                                            sprintf
                                                "[KnowledgeBase] Legacy unversioned narrative chunk cleanup incomplete for docId=%s (scope=%s): %s"
                                                docId
                                                deps.Scope.ScopeId
                                                (ToolUp.Platform.Infra.IIndexLifecycle.IndexLifecycleReport.summarise
                                                    report)
                                        )
                                | _ -> ()

                                // Atomic provenance-keyed catalog upsert; enforces uniqueness
                                // under concurrent same-provenance writers too.
                                let! upsertOutcome =
                                    catalog.UpsertByProvenance(
                                        deps.Scope.Container,
                                        prov.ModuleId,
                                        prov.SettingsKey,
                                        doc,
                                        request.Overwrite
                                    )

                                match upsertOutcome with
                                | ProvenanceConflict existingDoc -> return Error(DuplicateExists existingDoc)
                                | Upserted _ ->
                                    // Mark the outgoing head version superseded at `effectiveAsOf`.
                                    match duplicate, existingLedgerEntry with
                                    | Some _, Some priorEntry ->
                                        let supVer = {
                                            priorEntry.Version with
                                                SupersededAt = Some effectiveAsOf
                                        }

                                        let supWindow = {
                                            priorEntry.Temporal with
                                                SupersededAt = Some effectiveAsOf
                                        }

                                        do! catalog.AppendVersion(deps.Scope.Container, supVer, Some supWindow)
                                    | Some existingDoc, None ->
                                        let priorAsOf, priorValidFrom, priorValidTo =
                                            match existingDoc.Source with
                                            | FromNarrative n ->
                                                let vf, vt =
                                                    NarrativeFacts.NarrativeTemporal.tryValidPeriod {
                                                        ModuleId = n.ModuleId
                                                        PageRoute = n.PageRoute
                                                        GeneratedAt = n.GeneratedAt
                                                        SettingsKey = n.SettingsKey
                                                        SettingsDisplay = n.SettingsDisplay
                                                    }

                                                n.GeneratedAt.ToUniversalTime(), vf, vt
                                            | _ -> existingDoc.UploadedAt.ToUniversalTime(), None, None

                                        let supVer: KnowledgeDocumentVersion = {
                                            DocumentId = existingDoc.Id
                                            Version = existingDoc.Version
                                            FileName = existingDoc.FileName
                                            FileType = existingDoc.FileType
                                            SizeBytes = existingDoc.SizeBytes
                                            ChunkCount = existingDoc.ChunkCount
                                            ContentHash = existingDoc.ContentHash
                                            UploadedAt = existingDoc.UploadedAt
                                            UploadedBy = existingDoc.UploadedBy
                                            OriginalBlobName =
                                                versionedOriginalBlobName
                                                    existingDoc.Id
                                                    existingDoc.Version
                                                    existingDoc.FileName
                                            SupersededAt = Some effectiveAsOf
                                        }

                                        let supWindow: CatalogTemporalWindow = {
                                            AsOf = priorAsOf
                                            ValidFrom = priorValidFrom
                                            ValidTo = priorValidTo
                                            SupersededAt = Some effectiveAsOf
                                        }

                                        do! catalog.AppendVersion(deps.Scope.Container, supVer, Some supWindow)
                                    | None, _ -> ()

                                    // Record the newly committed head version in the bitemporal version ledger.
                                    let headVersionRecord: KnowledgeDocumentVersion = {
                                        DocumentId = docId
                                        Version = version
                                        FileName = fileName
                                        FileType = "narrative"
                                        SizeBytes = sizeBytes
                                        ChunkCount = chunks.Length
                                        ContentHash = None
                                        UploadedAt = uploadedAt
                                        UploadedBy = deps.UserId.Value
                                        OriginalBlobName = versionArchiveBlobName
                                        SupersededAt = None
                                    }

                                    let headWindow: CatalogTemporalWindow = {
                                        AsOf = effectiveAsOf
                                        ValidFrom = validFrom
                                        ValidTo = validTo
                                        SupersededAt = None
                                    }

                                    do! catalog.AppendVersion(deps.Scope.Container, headVersionRecord, Some headWindow)

                                    let versionedDocId =
                                        NarrativeFacts.NarrativeTemporal.versionedDocumentId docId version

                                    let chunkPairs =
                                        chunks
                                        |> List.mapi (fun i chunk ->
                                            ChunkId.render {
                                                DocumentId = versionedDocId
                                                Ordinal = i
                                            },
                                            chunk)

                                    let! enqueued = KnowledgeIngest.enqueue deps doc chunkPairs

                                    let returnedDoc =
                                        match enqueued with
                                        | Ok _ -> doc
                                        | Error refused -> {
                                            doc with
                                                Status = IngestionStatus.Failed(EnqueueRefused.describe refused)
                                          }

                                    // Nothing to index, so no chunk callback will settle the
                                    // document: settle and announce it here.
                                    if chunks.IsEmpty then
                                        do! KnowledgeIngest.settle deps docId (Complete 0)

                                    // Nudge the KB client to reload its document list.
                                    // The notification scope is the user id (matches the
                                    // SSE subscription filter); the payload's `scopeId`
                                    // carries the storage scope for downstream consumers
                                    // that need it.
                                    do!
                                        deps.Notifications.Publish(
                                            deps.UserId.Value,
                                            DataRefreshed("KnowledgeBase", deps.Scope.ScopeId)
                                        )

                                    do! deps.PublishInventory()

                                    return Ok returnedDoc
    }

/// Wipe body for `resetIndex`. Authorization (owner/admin in Team /
/// MultiTeam) and the fail-closed unresolved-scope guard are applied by
/// the `resetIndex` wrapper below, so this private body assumes the
/// caller is authorised and the scope is the caller's own.
let private performReset (deps: KnowledgeApiDeps) : Async<Result<unit, string>> = async {
    // Wipe every blob under `knowledge/` (index + raw uploads +
    // rendered narratives) and drop the in-memory status/progress
    // entries for the docs that lived in this scope. The
    // container lock blocks concurrent observer writes during
    // the read-then-delete window so a chunk completing mid-reset
    // can't resurrect the index after we've cleared it.
    //
    // Vector chunks are also dropped so RAG stops surfacing the
    // wiped documents. Chunks for each doc are deleted by id
    // (`{docId}:chunk:{i}`) up to its `ChunkCount` — same pattern
    // `deleteDocument` uses. The narrative-overwrite path in
    // `ingestNarrative` does its own per-write trailing-chunk
    // cleanup (using the prior KnowledgeDocument's ChunkCount
    // captured before re-ingestion), so by the time we reach this
    // sweep there are no orphan tails left to chase.
    // Captured under the lock, emitted as a structured
    // `KnowledgeScopeErased` audit row after release (GP 6 + GP 9): the
    // scope's document count and any chunks the fan-out left retrievable.
    let mutable documentCount = 0
    let mutable orphanChunkCount = 0
    // The blobs the wipe could not remove (each with its
    // refusal); non-empty fails the reset.
    let mutable wipeRefusals: string list = []

    let lock = acquireContainerLock deps.Scope.Container
    do! lock.WaitAsync() |> Async.AwaitTask

    try
        // A reset is how a scope recovers from an unreadable catalog, so it
        // is not refused on one: the wipe proceeds, and the documents it
        // cannot list are named as unreachable rather than decided on as
        // absent.
        let catalog = KnowledgeApiDeps.catalogStore deps
        let! priorRead = catalog.ListDocuments deps.Scope.Container

        let priorDocs =
            match priorRead with
            | Ok documents -> documents
            | Error error ->
                deps.Logger.Error(
                    sprintf
                        "[KnowledgeBase] ResetIndex: %s. The scope's blobs are wiped; chunks indexed under documents the index no longer lists stay retrievable until they are re-ingested or vacuumed."
                        (CatalogReadError.describe error),
                    None
                )

                []

        documentCount <- priorDocs.Length

        // Capture narrative version ledgers BEFORE raw blob deletion wipes
        // `versions.json`, so every version's `{docId}:v:{ver}:chunk:{i}` chunks
        // are deleted alongside unversioned `{docId}:chunk:{i}` entries.
        let! priorVersionsByDoc =
            priorDocs
            |> List.map (fun d -> async {
                match d.Source with
                | FromNarrative _ ->
                    let! vers = catalog.ListVersions(deps.Scope.Container, d.Id)
                    return d.Id, vers
                | _ -> return d.Id, []
            })
            |> Async.Sequential

        let priorVersionsMap = Map.ofArray priorVersionsByDoc

        // Every delete is attempted and every refusal
        // collected. The index blob is what lists the scope's documents,
        // so it goes LAST and only once every other blob went: deleting
        // it while a refused upload stays at rest would leave bytes no
        // listing can reach. A refusal fails the reset with the
        // survivors named, the index intact, so a re-run re-finds them.
        let! listing = async {
            try
                let! blobs = deps.Storage.List(deps.Scope.Container, "knowledge/")
                return Ok blobs
            with ex ->
                return Error ex
        }

        let deleteCollecting (names: string list) = async {
            let refused = ResizeArray<string>()

            for blobName in names do
                match! deps.Storage.Delete(deps.Scope.Container, blobName) with
                | Ok() -> ()
                | Error e -> refused.Add(sprintf "%s (%s)" blobName e)

            return List.ofSeq refused
        }

        match listing with
        | Ok blobs ->
            let! refused = deleteCollecting (blobs |> List.filter (fun b -> b <> indexBlobName))

            if refused.IsEmpty then
                let! indexRefused =
                    if blobs |> List.contains indexBlobName then
                        deleteCollecting [ indexBlobName ]
                    else
                        async.Return []

                wipeRefusals <- indexRefused
            else
                wipeRefusals <- refused
        | Error ex ->
            deps.Logger.Warn(
                sprintf
                    "[KnowledgeBase] ResetIndex: blob list failed for %s; falling back to index-only delete (%s)"
                    deps.Scope.Container
                    ex.Message
            )

            let! indexRefused = deleteCollecting [ indexBlobName ]
            wipeRefusals <- indexRefused

        // Drop each prior doc's index chunks so retrieval doesn't keep
        // surfacing them. Falls through if no index seam is wired
        // (tests).
        //
        // Routes through the unified lifecycle seam so the
        // sparse index sheds the wiped documents alongside the dense store. Deliberately
        // per-document rather than `DeleteByScope`: `deps.VectorScope`
        // can be the shared `Deployment` scope, where a scope-level
        // delete would wipe other containers' chunks as collateral.
        //
        // Per-chunk failures are caught, counted, and surfaced as a single
        // summary log line per ResetIndex call.
        match deps.IndexLifecycle with
        | Some lifecycle ->
            let mutable orphanIds: string list = []

            let collectDelete docPrefix count = async {
                if count > 0 then
                    let! report = lifecycle.DeleteDocument deps.VectorScope docPrefix count

                    if not (ToolUp.Platform.Infra.IIndexLifecycle.IndexLifecycleReport.isClean report) then
                        let survivors = report.SurvivingChunkIds |> List.map snd |> List.distinct
                        orphanIds <- survivors @ orphanIds

                        deps.Logger.Warn(
                            sprintf
                                "[KnowledgeBase] ResetIndex chunk delete completed partially for docId=%s (scope=%s): %s"
                                docPrefix
                                deps.Scope.ScopeId
                                (ToolUp.Platform.Infra.IIndexLifecycle.IndexLifecycleReport.summarise report)
                        )
            }

            for doc in priorDocs do
                do! collectDelete doc.Id doc.ChunkCount

                match doc.Source with
                | FromNarrative _ ->
                    let recordedVersions = priorVersionsMap.TryFind doc.Id |> Option.defaultValue []

                    let versionCounts =
                        ((doc.Version, doc.ChunkCount)
                         :: (recordedVersions |> List.map (fun v -> v.Version, v.ChunkCount)))
                        |> List.distinctBy fst

                    for ver, cnt in versionCounts do
                        do! collectDelete (NarrativeFacts.NarrativeTemporal.versionedDocumentId doc.Id ver) cnt
                | _ -> ()

            orphanChunkCount <- (orphanIds |> List.distinct |> List.length)

            if not (List.isEmpty orphanIds) then
                deps.Logger.Warn(
                    sprintf
                        "[KnowledgeBase] ResetIndex left %d orphan chunk(s) in the retrieval indexes for scope %s; RAG may continue surfacing wiped documents. Surviving chunk ids: %s"
                        orphanIds.Length
                        deps.Scope.ScopeId
                        (orphanIds |> List.rev |> String.concat "; ")
                )
        | None -> ()

        for doc in priorDocs do
            clearStatus doc.Id

        // Cross-store coherence: wipe persisted narrative-store entries
        // for this scope alongside KB blobs and vector chunks. Without
        // this the user resets their KB but `list_narratives` continues
        // to return prior entries (the persistent narrative store is a
        // separate persistence layer from KB's own index, persisted per
        // scope; ResetIndex needs to wipe both views to stay coherent).
        // No-op when no INarrativeStore is registered (test harnesses
        // without the SDK's standard compose).
        match deps.NarrativeStore with
        | Some narrativeStore ->
            try
                let! deletedNarratives = narrativeStore.DeleteScope deps.Scope.ScopeId

                if deletedNarratives > 0 then
                    deps.Logger.Info(
                        sprintf
                            "[KnowledgeBase] ResetIndex: deleted %d persisted narrative entries for scope %s"
                            deletedNarratives
                            deps.Scope.ScopeId
                    )
            with ex ->
                deps.Logger.Warn(
                    sprintf
                        "[KnowledgeBase] ResetIndex: INarrativeStore.DeleteScope failed for %s — leaving narrative entries in place (%s)"
                        deps.Scope.ScopeId
                        ex.Message
                )
        | None -> ()

        // Drop the scope's embedder state alongside its
        // chunks. Under a scope-keyed embedding provider each scope owns
        // an IDF dictionary built from exactly the documents just wiped;
        // leaving it behind would keep a deleted corpus shaping this
        // scope's future query vectors, which is the same class of
        // residue as the narrative entries the block above clears.
        //
        // Inside the container lock, for the reason the lock exists: a
        // chunk completing mid-reset must not rebuild the vocabulary
        // after we have dropped it. Best-effort — a failed embedder reset
        // degrades to a stale local vocabulary, never to a failed reset
        // that leaves the caller's KB half-wiped.
        //
        // A no-op on every stateless embedder and on the UNSCOPED local
        // provider, whose single global vocabulary is shared by every
        // tenant and must not be wiped by one scope's reset (GP 4 in the
        // other direction: a reset must not have cross-tenant effects).
        match deps.EmbeddingProvider with
        | Some embedder ->
            try
                do! ToolUp.Platform.Infra.IEmbeddingProvider.ScopedEmbedding.resetScope embedder deps.VectorScope
            with ex ->
                deps.Logger.Warn(
                    sprintf
                        "[KnowledgeBase] ResetIndex: embedder scope-state reset failed for %s — the scope's chunks are wiped but its IDF vocabulary survives (%s)"
                        deps.Scope.ScopeId
                        ex.Message
                )
        | None -> ()
    finally
        lock.Release() |> ignore

    // Erase the catalog outside the container lock (the blob adapter takes the
    // container lock itself, and Postgres runs in its own transaction). Only
    // executed when raw blob deletion left no survivors so a retried reset can
    // still find remaining blobs.
    if wipeRefusals.IsEmpty then
        let! _ = (KnowledgeApiDeps.catalogStore deps).EraseScope deps.Scope.Container
        ()

    KnowledgeBase.ServerInventory.invalidateInventoryCache deps.Scope.Container

    if not wipeRefusals.IsEmpty then
        let survivors = String.concat "; " wipeRefusals

        deps.Logger.Warn(
            sprintf
                "[KnowledgeBase] ResetIndex for %s left blobs at rest — %s. The index is kept so the reset can be retried."
                deps.Scope.ScopeId
                survivors
        )

        // Some blobs did go, so the scope's views still refresh; the
        // erasure audit row is left to the re-run that completes it.
        do! deps.Notifications.Publish(deps.UserId.Value, DataRefreshed("KnowledgeBase", deps.Scope.ScopeId))
        do! deps.PublishInventory()

        return
            Error(sprintf "Some of the knowledge base's stored files could not be deleted (%s). Try again." survivors)
    else
        // Structured erasure-outcome audit for the scope wipe.
        // Complements the dispatcher's generic `Custom:KnowledgeIndexReset`
        // action row: that records who reset; this records what the fan-out
        // across the retrieval indexes actually did, and whether it left
        // anything retrievable (GP 6 + GP 9). `IAuditLog.Record` is
        // contractually best-effort and swallows its own failures, so an
        // audit gap never fails the reset. No-op when no `IAuditLog` is
        // composed (test harness / `FeatureMode.Disabled` deployment).
        do!
            deps.AuditLog.Record(
                StorageScope.auditScope deps.Scope,
                AuditSubject.fromSubject deps.AccessContext.Subject,
                KnowledgeAuditEvent.event (
                    KnowledgeScopeErased {
                        UserId = deps.UserId
                        ScopeId = deps.Scope.ScopeId
                        DocumentCount = documentCount
                        OrphanChunkCount = orphanChunkCount
                    }
                )
            )
            |> AuditRow.orRefuse

        do! deps.Notifications.Publish(deps.UserId.Value, DataRefreshed("KnowledgeBase", deps.Scope.ScopeId))
        do! deps.PublishInventory()
        return Ok()
}

/// Wipe the caller's KB scope. Gated before any destructive work runs:
///
/// 1. Fail closed (item 2) when scope resolution collapsed onto the shared
///    `user-anonymous` container (ScopeResolutionMiddleware unwired) — a raw
///    API call must not wipe a container shared across every unscoped caller.
/// 2. Owner / Admin only (item 1) in Team / MultiTeam modes, reusing the
///    same gate `SetAIContext` uses (`Ok ()` in Anonymous / Ephemeral /
///    Individual where the caller only reaches their own scope) — repairing
///    the asymmetry where a destructive reset was ungated while a standing-
///    context write was owner/admin-only.
///
/// Both guards run before the container lock so a refused caller never
/// contends for it. The successful-reset audit row is emitted by the
/// dispatcher's `[<Audit "Custom:KnowledgeIndexReset">]` annotation.
let resetIndex (deps: KnowledgeApiDeps) : Async<Result<unit, string>> = async {
    match KnowledgeApiDeps.guardResolvedScope deps with
    | Error e -> return Error e
    | Ok() ->
        match! deps.EnsureContextWriteAllowed() with
        | Error msg -> return Error msg
        | Ok() -> return! performReset deps
}