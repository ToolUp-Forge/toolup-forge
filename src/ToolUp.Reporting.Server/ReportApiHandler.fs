module ToolUp.Reporting.ReportApiHandler

open ToolUp.Platform.EntityTypes
open ToolUp.Platform.Narrative
open ToolUp.Platform.VectorKnowledgeTypes
open ToolUp.Reporting
open ToolUp.Reporting.IReportTemplateStore
open ToolUp.Reporting.RendererRegistry
open ToolUp.Platform.Infra
open ToolUp.Platform.Compose

// ─── Report API handler factory ──────────────────────────────────────
//
// Builds an `IReportApi` instance scoped to a particular caller
// (scopeId resolved upstream). The returned record satisfies the
// ToolUp.Remoting contract — consumers wire it through their own module's
// remoting route registration (consumer-side wiring not
// shown here; the handler factory is the SDK's surface).
//
// Render routing:
//   - Resolve template by id → if missing, TemplateNotFound
//   - Route the template format through the registry → a deck-tier
//     format refuses Renderer (FormatServedByDeckTier ...); anything
//     else with nothing registered refuses Renderer
//     (NoRendererForFormat ...)
//   - Resolve `NarrativeValue` placeholders through the disclosure
//     export door (below), projecting each document to format-
//     appropriate text
//   - Run renderer → on success, decide inline-vs-blob by byte budget
//   - Inline: return RenderedInline (bytes, mime)
//   - Blob: write to IDataObjectStore (caller-supplied), return key
//
// Audit emission:
//   - Every successful render emits a `ReportRendered` audit event
//     with template id + scope + caller + format + output-size +
//     inline/blob marker. Audit emission is the deployment's
//     responsibility — this handler accepts an `auditOnRender`
//     callback so the audit-sink wiring stays caller-side.
//
// ─── Disclosure export door ──────────────────────────────────────────
//
// A rendered report is an egress surface: narrative content whose `Metric`
// spans and chart bindings carry citations can ride a render request as a
// `NarrativeValue` placeholder. When a citation disclosure gate is supplied
// (`createWithDisclosureGate`), every citation in every narrative value, of
// every kind (a Fact, a calculation, a forecast, a modelled fact, a view
// point, a knowledge passage, a session commitment), is judged at the
// `FactExport` surface *before* rendering, through the one door every
// narrative egress shares (`CitationDisclosure.withheldIn`). Only a
// `Disclosable` verdict serves a citation: one the gate refuses, one of a
// kind no resolver is composed for, one it gives no verdict for and a
// reference of no citable kind are withheld. A withheld citation's value is
// redacted to the policy-naming marker (the redaction walk
// `NarrativeFacts.redactDeniedFacts`, reused verbatim) and the report gains
// a "Withheld values" section noting each withheld reference and its policy,
// never the value. No gate (`create`) ⇒ nothing can clear a citation, so
// every one is withheld the same way, under
// `FactDisclosureVerdict.NoDisclosureGateRef`; a narrative citing nothing,
// and every value that is not a narrative, render as before.

/// Per-render audit payload. The handler hands this to the
/// caller-supplied audit callback after a successful render — the
/// callback wires it to its IAuditLog substrate.
type ReportRenderedAudit = {
    TemplateId: TemplateId
    ScopeId: string
    Format: TemplateFormat
    OutputSize: int
    Inline: bool
}

/// Side-effect callback invoked on every successful render.
type AuditOnRender = ReportRenderedAudit -> Async<unit>

/// Side-effect callback that persists rendered bytes to whatever
/// blob substrate the deployment runs (typically `IDataObjectStore`).
/// Args: scopeId, bytes, mimeType. Returns the storage key + version
/// on success.
type StoreBlob = string -> byte[] -> string -> Async<Result<string * int, string>>

/// Project a (disclosure-resolved) narrative document to the text a
/// template of the given format embeds. `Html` templates receive an
/// HTML fragment (substitute via `{{key_raw}}` to bypass the
/// renderer's escaping); every other format receives markdown.
let private projectNarrative (format: TemplateFormat) (document: NarrativeDocument) : string =
    match format with
    | Html -> NarrativeHtml.render document
    | Markdown
    | Pdf
    | Docx
    | Xlsx
    | Pptx -> NarrativeMarkdown.render document

/// The "Withheld values" section appended to a redacted document —
/// the report output notes each withheld reference (a Fact by its id, any
/// other citation as the narrative writes it, with the policy and the
/// canonical refusal wording) without ever carrying the value.
let private withheldNoteSection (withheld: (string * string) list) : NarrativeSection = {
    Id = "withheld-values"
    Heading = "Withheld values"
    Subheading = None
    Elements =
        withheld
        |> List.map (fun (reference, policyRef) ->
            let noun =
                match NarrativeFacts.CitationRef.tryParse reference with
                | Some(NarrativeFacts.CitationRef.Fact _) -> "Fact"
                | _ -> "Citation"

            Callout(
                Notice,
                [
                    InlineSpan.Text(sprintf "%s %s — %s." noun reference (FactDisclosureVerdict.refusalText policyRef))
                ]
            ))
}

/// The policy ref the marker of a citation withheld with `verdict` names, in
/// a report and in a digest: the policy the gate gave, or why nothing could
/// clear the citation. (`Disclosable` withholds nothing; it names itself.)
let markerRef (verdict: CitationVerdict) : string =
    match verdict with
    | CitationVerdict.Withheld policyRef -> policyRef
    | CitationVerdict.Superseded -> "superseded"
    | CitationVerdict.Unresolved -> "unresolved"
    | CitationVerdict.KindUncomposed kind -> "no-resolver:" + kind
    | CitationVerdict.SessionVerifierUncomposed -> "no-session-verifier"
    | CitationVerdict.Disclosable -> "disclosable"

/// Each of `references` the door's gate withholds at `surface`, with the
/// policy ref its marker names: judged by the gate for its principal in its
/// scope when one is supplied, every citation withheld under
/// `FactDisclosureVerdict.NoDisclosureGateRef` when none is
/// (`CitationDisclosure.withheldIn`).
let internal withheldRefs
    (disclosure: (ICitationDisclosureGate * string * ToolUp.Platform.ResolvedScope) option)
    (surface: FactEgressSurface)
    (references: string seq)
    : Async<(string * string) list> =
    async {
        let gate, principal =
            match disclosure with
            | Some(gate, principal, scope) -> Some(gate, Some scope), principal
            | None -> None, ""

        let! withheld = CitationDisclosure.withheldIn gate principal surface references

        return
            withheld
            |> List.map (fun (reference, verdict, _) -> reference, markerRef verdict)
    }

/// Redact each withheld `(reference, policyRef)` in `document` to the
/// policy-naming marker (the `NarrativeFacts` walk reused) and append the
/// withheld-values note. Withholding nothing returns `document` unchanged.
let private withhold (withheld: (string * string) list) (document: NarrativeDocument) : NarrativeDocument =
    match withheld with
    | [] -> document
    | withheld ->
        let redacted = NarrativeFacts.redactDeniedFacts (Map.ofList withheld) document

        {
            redacted with
                Sections = redacted.Sections @ [ withheldNoteSection withheld ]
        }

/// The export door: judge every citation `document` carries at the
/// `FactExport` surface and withhold each one not cleared. With a gate
/// (`Some(gate, principal, scope)`) each citation takes the gate's verdict
/// for `principal` in `scope`; with none, nothing can clear a citation for
/// export, so every one is withheld under
/// `FactDisclosureVerdict.NoDisclosureGateRef`, through the same
/// withholding. A document citing nothing never consults a gate and is
/// returned unchanged either way.
let internal exportDoor
    (disclosure: (ICitationDisclosureGate * string * ToolUp.Platform.ResolvedScope) option)
    (document: NarrativeDocument)
    : Async<NarrativeDocument> =
    async {
        let! withheld = withheldRefs disclosure FactExport (NarrativeFacts.factRefs document)
        return withhold withheld document
    }

/// The export door with `gate` engaged: every citation in `document`, of
/// every kind, judged by `gate` for `principal` in `scope` at the
/// `FactExport` surface, and each one not `Disclosable` withheld. A
/// citation the gate gives no verdict for is withheld. A document citing
/// nothing never consults the gate; one whose citations are all disclosable
/// returns unchanged.
///
/// Public deliberately: the chart export bundle
/// is a second document-egress surface, and a second surface with its
/// own copy of this walk is how one door becomes two doors that agree
/// until they do not. `NarrativeExportBundle` calls THIS door — the
/// bundle is an export surface, not a side door.
let applyExportDisclosure
    (gate: ICitationDisclosureGate)
    (principal: string)
    (scope: ToolUp.Platform.ResolvedScope)
    (document: NarrativeDocument)
    : Async<NarrativeDocument> =
    exportDoor (Some(gate, principal, scope)) document

/// Does this renderer expand a narrative into the output format's own
/// structures, for THIS format?
///
/// Projecting every disclosure-resolved narrative to text before any
/// renderer ran would deny `Docx`, the one format with native Word
/// structures, those structures on the API path: a narrative exported as
/// `.docx` would arrive as flattened markdown prose, and the projection
/// engine would be reachable only by a direct caller bypassing the
/// handler.
///
/// The test is the RENDERER's own declaration, never the format. A
/// deployment composing some other `Docx` renderer — one that never
/// learned about `NarrativeValue` — would read the value as a kind
/// mismatch, so keying on `format = Docx` would break a working
/// deployment on an SDK upgrade it did not ask for. A renderer that
/// declares nothing is treated exactly as before (GP 11).
let private expandsStructurally (renderer: IReportRenderer) (format: TemplateFormat) =
    match box renderer with
    | :? IStructuralNarrativeRenderer as structural -> structural.StructuralNarrativeFormats |> List.contains format
    | _ -> false

/// Resolve every top-level `NarrativeValue` in `values` for the renderer
/// about to consume them, each passed through `door` first.
let private resolveThrough
    (door: NarrativeDocument -> Async<NarrativeDocument>)
    (renderer: IReportRenderer)
    (format: TemplateFormat)
    (values: Map<string, PlaceholderValue>)
    : Async<Map<string, PlaceholderValue>> =
    async {
        let hasNarrative =
            values
            |> Map.exists (fun _ value ->
                match value with
                | NarrativeValue _ -> true
                | _ -> false)

        if not hasNarrative then
            return values
        else
            let structural = expandsStructurally renderer format

            let! resolved =
                values
                |> Map.toList
                |> List.map (fun (key, value) -> async {
                    match value with
                    | NarrativeValue document ->
                        let! disclosed = door document

                        return
                            key,
                            if structural then
                                NarrativeValue disclosed
                            else
                                TextValue(projectNarrative format disclosed)
                    | other -> return key, other
                })
                |> Async.Sequential

            return Map.ofArray resolved
    }

/// Resolve every top-level `NarrativeValue` in the supplied values for
/// the renderer that is about to consume them.
///
/// **The disclosure door runs first, always, either way.** That is the
/// invariant that matters: what
/// reaches a structural renderer is the *redacted* document, including
/// the "Withheld values" section the door appends — an ordinary
/// `NarrativeSection`, so it survives the structural projection like
/// any other content. Only the SHAPE the resolved value arrives in
/// varies: a structural renderer receives the
/// `NarrativeValue` and expands it; every other renderer receives the
/// format-appropriate text projection, exactly as before.
///
/// A values map with no narrative content is returned as-is, so the
/// ordinary render path is untouched (GP 11). With no gate
/// (`disclosure = None`) every citation a narrative carries is withheld.
///
/// Public, for the same reason
/// `applyExportDisclosure` is: the scheduled-subscription job is a
/// second render surface, and a second surface with its own copy of
/// this routing is how one door becomes two doors that agree until they
/// do not.
let resolveValuesFor
    (disclosure: (ICitationDisclosureGate * string * ToolUp.Platform.ResolvedScope) option)
    (renderer: IReportRenderer)
    (format: TemplateFormat)
    (values: Map<string, PlaceholderValue>)
    : Async<Map<string, PlaceholderValue>> =
    resolveThrough (exportDoor disclosure) renderer format values

/// Shared handler body — `principal` is the resolved caller every
/// template write is recorded under; `door` is the export door every
/// narrative value passes before it renders.
let private createCore
    (principal: string)
    (door: NarrativeDocument -> Async<NarrativeDocument>)
    (templateStore: IReportTemplateStore)
    (registry: RendererRegistry)
    (storeBlob: StoreBlob)
    (auditOnRender: AuditOnRender)
    (config: ReportApiConfig)
    (scopeId: string)
    : IReportApi =
    // The caller, as the template seam records it.
    let caller = EntityPrincipal.ofPrincipal principal

    {
        ListTemplates = fun () -> templateStore.List scopeId

        SaveTemplate =
            fun template -> async {
                let! result = templateStore.Save(scopeId, caller, template)
                return result
            }

        DeleteTemplate =
            fun id -> async {
                let! result = templateStore.Delete(scopeId, caller, id)
                return result
            }

        Render =
            fun (id, values) -> async {
                let! templateOpt = templateStore.Get(scopeId, id)

                match templateOpt with
                | None -> return Result.Error(TemplateNotFound id)
                | Some template ->
                    // `Route`, not `TryResolve`: a deck-tier
                    // format refuses with the error that names the deck
                    // tier, rather than the "missing PackageReference"
                    // one it would otherwise fall through to.
                    match registry.Route template.Format with
                    | Result.Error routing -> return Result.Error(Renderer routing)
                    | Result.Ok renderer ->
                        // The disclosure export door runs before
                        // rendering; a values map with no narrative
                        // content passes through untouched. The resolved
                        // value keeps its narrative shape when THIS
                        // renderer expands it structurally.
                        let! values = resolveThrough door renderer template.Format values

                        let! renderResult = renderer.Render(template, values)

                        match renderResult with
                        | Result.Error e -> return Result.Error(Renderer e)
                        | Result.Ok bytes ->
                            let mime = ReportApiConfig.mimeFor template.Format config
                            let useInline = bytes.Length <= config.InlineByteBudget

                            do!
                                auditOnRender {
                                    TemplateId = id
                                    ScopeId = scopeId
                                    Format = template.Format
                                    OutputSize = bytes.Length
                                    Inline = useInline
                                }

                            if useInline then
                                return Result.Ok(RenderedInline(bytes, mime))
                            else
                                let! blobResult = storeBlob scopeId bytes mime

                                match blobResult with
                                | Result.Ok(key, version) -> return Result.Ok(RenderedToBlob(key, version, mime))
                                | Result.Error e -> return Result.Error(Renderer(RendererFailure(renderer.Name, e)))
            }
    }

/// Build a per-scope `IReportApi` from the supplied registry,
/// template store, blob writer, audit callback, and config. No
/// disclosure gate, so nothing can clear a citation for export: every
/// citation a `NarrativeValue` placeholder carries is withheld under
/// `FactDisclosureVerdict.NoDisclosureGateRef`, exactly as a refused one
/// is, while a narrative citing nothing and every other value render as
/// before. `principal` is the resolved caller — resolve it upstream
/// alongside `scopeId` (both are per-caller); every template save and
/// delete is recorded under it.
let create
    (principal: string)
    (templateStore: IReportTemplateStore)
    (registry: RendererRegistry)
    (storeBlob: StoreBlob)
    (auditOnRender: AuditOnRender)
    (config: ReportApiConfig)
    (scopeId: string)
    : IReportApi =
    createCore principal (exportDoor None) templateStore registry storeBlob auditOnRender config scopeId

/// `create` with the export door engaged: every citation a `NarrativeValue`
/// placeholder carries, of every kind, is judged through the supplied
/// citation gate at the `FactExport` surface before rendering, and each one
/// not cleared is withheld. `principal` is the resolved caller the gate
/// judges and audits against — resolve it upstream alongside `scope`, the
/// caller's resolved scope (both are per-caller). The fact tier registers the
/// gate (`ICitationDisclosureGate`) beside its store;
/// `CitationDisclosure.composedIn` reads it from a deployment's services,
/// else wraps a composed `IFactDisclosureGate` that judges Facts alone.
let createWithDisclosureGate
    (gate: ICitationDisclosureGate)
    (principal: string)
    (templateStore: IReportTemplateStore)
    (registry: RendererRegistry)
    (storeBlob: StoreBlob)
    (auditOnRender: AuditOnRender)
    (config: ReportApiConfig)
    (scope: ToolUp.Platform.ResolvedScope)
    : IReportApi =
    createCore
        principal
        (exportDoor (Some(gate, principal, scope)))
        templateStore
        registry
        storeBlob
        auditOnRender
        config
        scope.ScopeId

/// A handler over values its caller has ALREADY put through `exportDoor`:
/// each narrative value is resolved for its renderer and judged no
/// further. A second pass with no gate would withhold every citation the
/// first pass's gate cleared, since the disclosed document still carries
/// them. Internal: only a caller that ran the door itself may skip
/// it.
let internal createOverDisclosedValues
    (principal: string)
    (templateStore: IReportTemplateStore)
    (registry: RendererRegistry)
    (storeBlob: StoreBlob)
    (auditOnRender: AuditOnRender)
    (config: ReportApiConfig)
    (scopeId: string)
    : IReportApi =
    createCore principal async.Return templateStore registry storeBlob auditOnRender config scopeId

// ─── In-handler management gate ──────────────────────────────────────
//
// `IReportApi`'s per-method attributes (`[<RequiresClaim "scope">]` on
// all four) are the primary gate: the dispatcher's classifier
// refuses an anonymous caller before this handler runs. A method left
// `[<AllowAnonymous>]` while its doc comments claimed "Owner / Admin
// gated" would be the same tell as on the DSR export/erasure endpoints.
//
// The lesson there is that ONE gate whose enforcement lives entirely in
// deployment wiring is a gate nobody can point at. So, as there, the
// mutating half gets a second, in-handler check that does not depend on
// the deployment's auth middleware being wired the way the contract
// hopes. It is a decorator rather than a constructor parameter because
// the deployment's answer to "may this caller manage templates?" is the
// deployment's own role model — forge cannot express it (the first-party
// providers leave `AuthenticatedUser.Roles` empty, so an
// `[<RequiresRole "Owner">]` would be a dead gate denying
// everyone) — and because a decorator composes with BOTH `create` and
// `createWithDisclosureGate` without a combinatorial set of factories.
//
// Not composing it is a supported posture (GP 13): the attribute gate
// still refuses anonymous callers, which is the default. Composing it is
// how a deployment restores the Owner / Admin restriction its templates
// need.

/// Predicate answering "may the current caller manage templates at this
/// scope?". Resolved per call — not snapshotted at construction — so a
/// deployment that revokes a caller's management rights mid-session
/// takes effect on the caller's next write rather than at the next
/// restart. (The build-once / read-per-call seam mismatch is a live
/// defect class in this codebase; this seam is read-per-call by
/// construction.)
type CanManageTemplates = unit -> Async<bool>

/// The refusal a management-gated write returns. A single constant so
/// the two call sites cannot drift, and so a consumer can match on it.
/// Names the requirement, never the caller or the policy internals.
[<Literal>]
let TemplateManagementDenied =
    "report-template management requires an Owner / Admin caller at this scope"

/// Wrap an `IReportApi` so `SaveTemplate` / `DeleteTemplate`
/// additionally consult the deployment's management predicate. Reads and
/// renders are untouched: listing and rendering are the ordinary
/// user-facing operations, and `Render`'s own citation-level `FactExport`
/// gate is what decides which values a principal may
/// egress.
///
/// Composes over either factory:
///
/// ```fsharp
/// ReportApiHandler.createWithDisclosureGate gate principal store registry storeBlob audit config scopeId
/// // or, without the fact tier:
/// ReportApiHandler.create principal store registry storeBlob audit config scopeId
/// |> ReportApiHandler.withManagementGate canManage
/// ```
let withManagementGate (canManage: CanManageTemplates) (api: IReportApi) : IReportApi = {
    api with
        SaveTemplate =
            fun template -> async {
                let! permitted = canManage ()

                if permitted then
                    return! api.SaveTemplate template
                else
                    return Result.Error TemplateManagementDenied
            }

        DeleteTemplate =
            fun id -> async {
                let! permitted = canManage ()

                if permitted then
                    return! api.DeleteTemplate id
                else
                    return Result.Error TemplateManagementDenied
            }
}