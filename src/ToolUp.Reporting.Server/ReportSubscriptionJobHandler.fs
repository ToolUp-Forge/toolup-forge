namespace ToolUp.Reporting

open System
open System.Text
open System.Text.Json
open ToolUp.Remoting.Json.SystemTextJson
open ToolUp.Platform
open ToolUp.Platform.VectorKnowledgeTypes
open ToolUp.Reporting.IReportTemplateStore
open ToolUp.Reporting.RendererRegistry
open ToolUp.Platform.Infra
open ToolUp.Platform.Jobs
open ToolUp.Platform.Compose
open ToolUp.Platform.Scope

// ─── Subscription execution ──────────────────────────────────────────
//
// The `IJobHandler` registered under
// `ReportSubscription.JobHandlerName`. One dispatch = one subscription
// run:
//
//   resolve subscription  → skip cleanly when disabled or deleted
//   resolve producer      → parameters into a render request, or a skip
//                           when there is nothing new to deliver
//   render                → through the renderer registry, so a
//                           subscription and an interactive render
//                           reach the same renderer by the same route
//   persist               → IDataObjectStore, versioned: the run
//                           history IS the object's version chain
//   deliver               → INotificationAddressBook resolves who can
//                           actually be reached, INotificationSink
//                           delivers
//   record                → the outcome lands on the subscription
//
// **Stateless between invocations** (GP 12 rule 4). Everything the
// handler needs arrives through `JobContext` plus the dependencies it
// closed over at compose time. Nothing is cached across runs; a
// deactivated grain or a restarted actor re-reads the subscription and
// behaves identically.
//
// ─── Failure posture, and the one thing it cannot see ────────────────
//
// Failures ride the scheduler's retry policy: a transient one (the sink
// reported a 5xx, the blob store was briefly unreachable) returns
// `TransientFailure` and the scheduler backs off per the job's
// `JobRetryPolicy`. A permanent one — a producer that cannot answer for
// these parameters, a template that no longer exists, a format no
// renderer serves — returns `PermanentFailure`, because none of those
// resolve by waiting.
//
// The terminal-failure obligation ("warning notification + audit
// event") needs to know an attempt was the LAST one, and `JobContext`
// carries `Attempt` but not `MaxAttempts` — the retry policy lives on
// the persisted `JobDefinition`, which the handler never receives.
// Rather than guess, the handler is handed the same `JobRetryPolicy`
// the compose registers the job with, so the two cannot drift: the
// compose surface takes one policy and uses it for both. A
// `PermanentFailure` is terminal by definition; a `TransientFailure` is
// terminal when `ctx.Attempt >= MaxAttempts`.

/// Audit payload for one subscription run. Handed to the caller-supplied
/// callback so audit-sink wiring stays caller-side, exactly as
/// `ReportApiHandler`'s `AuditOnRender` does.
type SubscriptionRunAudit = {
    SubscriptionId: SubscriptionId
    ScopeId: string
    ProducerKey: ReportProducerKey
    /// The principal the run acted as: the subscription's
    /// `CreatedBy`, which is the creating request's caller for a
    /// subscription created on a request, and the declared principal's user
    /// id for a standing one. The artefact is saved as it, too.
    RunAs: string
    Format: TemplateFormat
    /// `None` on a failed run.
    OutputSize: int option
    /// Recipients an address was resolved for and the sink accepted.
    DeliveredTo: int
    /// Recipients the run did not reach — no registered address at this
    /// scope, or a sink-level skip. Not an error (the address-book
    /// contract calls it a skip), but an operator wondering why three of
    /// five people never see the report needs it surfaced.
    SkippedRecipients: int
    Attempt: int
    /// `None` on success; the reason on failure.
    Failure: string option
    /// True when no further attempt will be made for this run.
    Terminal: bool
    /// The audience the run was addressed to, when the subscription names
    /// one rather than recipients. Its members are counted in
    /// `DeliveredTo` / `SkippedRecipients`; no address is carried.
    Audience: string option
}

/// Side-effect callback invoked after every subscription run, succeeded
/// or failed. A skipped run sends nothing, so it is not audited; it is
/// recorded on the subscription's `LastRun`.
type AuditOnSubscriptionRun = SubscriptionRunAudit -> Async<unit>

/// Everything the subscription job needs, gathered so the compose
/// surface passes one value rather than a dozen positional arguments.
type ReportSubscriptionJobDeps = {
    Subscriptions: IReportSubscriptionStore
    Producers: ReportProducerRegistry
    Templates: IReportTemplateStore
    Renderers: RendererRegistry
    Artefacts: IDataObjectStore
    AddressBook: INotificationAddressBook
    Sink: INotificationSink
    Audit: AuditOnSubscriptionRun
    Config: ReportApiConfig
    /// The retry policy the job is registered with. Read only to decide
    /// whether a transient failure was the last attempt — see the
    /// terminal-failure note above.
    RetryPolicy: JobRetryPolicy
    /// The citation gate, and the principal it judges for, applied to a
    /// `NarrativeValue` before rendering exactly as the interactive path
    /// applies it, and to the digest at the email surface: every citation, of
    /// every kind, is judged, and one not cleared is withheld. `None` when the
    /// deployment composes no gate (GP 13): every citation a narrative carries
    /// is then withheld, from the report's file and its digest alike.
    Disclosure: (ICitationDisclosureGate * string) option
    /// The deployment's public base URL (`ServerConfig.PublicBaseUrl`). The
    /// delivered email links to the page a producer names
    /// (`ReportProducerRun.readAt`) under it; `None` leaves the email
    /// without a link, and a run whose producer names a page says so on
    /// its row.
    PublicBaseUrl: string option
    /// How a subscription addressed to an audience reads its members at
    /// each send — the SAME value the management API is given. `None`: a
    /// subscription names recipients, and a stored one naming an audience
    /// fails each run for good, sending nothing.
    Audiences: SubscriptionAudiences option
    /// What the notes the run writes into a narrative it delivers are worded
    /// in. A run reads for no reader, so this is the deployment's default
    /// locale over its translations (`NarrativeNoteWording.forDeployment`).
    NoteWording: NarrativeNoteWording
}

/// The digest a subscription's email carries (`ReportSubscription.Digest`):
/// the declared sections of the narrative it delivers, and any further
/// narrative that is new, as plain text and HTML.
///
/// **What leaves, and what decides it.** Text-bearing elements leave as
/// written. A table, a chart or component, media and nested layouts never
/// leave: each becomes one line pointing to the report. Every cited figure
/// that does leave, whatever kind its citation is, is judged at the
/// `FactEmail` disclosure surface under the job's scope by the export door's
/// own rule, and one not cleared there is withheld to the same policy-naming
/// marker the export door writes. A deployment that
/// composes no gate withholds every cited figure, because the surface is
/// closed unless a policy names it. Figures leave without their citation
/// markup. No model is called: the text is narrative already published.
module SubscriptionDigest =
    open ToolUp.Platform.Narrative

    /// The policy ref a cited figure is withheld under when the deployment
    /// composes no disclosure gate: nothing can permit the email surface, so
    /// nothing cited leaves by it. It reads
    /// `FactDisclosureVerdict.NoDisclosureGateRef`, the marker every door
    /// names.
    [<Literal>]
    let NoDisclosureGateRef = FactDisclosureVerdict.NoDisclosureGateRef

    /// One narrative's share of a digest: its title, the sections drawn
    /// from it, and how many claims it was published without.
    type internal Part = {
        Title: string
        Sections: NarrativeSection list
        WithheldClaims: int option
    }

    /// The digest, rendered.
    type internal Rendered = {
        Text: string
        Html: string
        /// Figures withheld at the email surface.
        Withheld: int
    }

    /// The part a subscription's own narrative contributes: its declared
    /// sections, in the digest's order. A section the published narrative
    /// does not carry contributes nothing.
    let internal mainPart (sectionIds: string list) (document: NarrativeDocument) : Part = {
        Title = document.Title
        Sections =
            sectionIds
            |> List.choose (fun id -> document.Sections |> List.tryFind (fun s -> s.Id = id))
        WithheldClaims = GroundedNarrativeProducer.withheldClaims document
    }

    /// The part a further narrative contributes: every section but its
    /// withheld-claims note, under one heading, its own section headings as
    /// sub-headings.
    let internal furtherPart (document: NarrativeDocument) : Part = {
        Title = document.Title
        Sections = [
            {
                Id = "further"
                Heading = document.Title
                Subheading = None
                Elements =
                    document.Sections
                    |> List.filter (fun s -> s.Id <> GroundedRepairSummary.WithheldSectionId)
                    |> List.collect (fun s -> Heading(3, [ Text s.Heading ]) :: s.Elements)
            }
        ]
        WithheldClaims = GroundedNarrativeProducer.withheldClaims document
    }

    let private isTextBearing (element: NarrativeElement) =
        match element with
        | Paragraph _
        | Heading _
        | BulletList _
        | OrderedList _
        | KeyValueGrid _
        | Callout _
        | Blockquote _ -> true
        | _ -> false

    let private pointing (link: string option) (text: string) : NarrativeElement =
        match link with
        | Some url -> Paragraph [ Text $"{text}: "; Link(url, [ Text "read it there" ]) ]
        | None -> Paragraph [ Text $"{text}." ]

    /// What an element becomes in the email: itself when it bears text, a
    /// line pointing to the report otherwise, nothing for a divider.
    let private forEmail (link: string option) (element: NarrativeElement) : NarrativeElement option =
        match element with
        | element when isTextBearing element -> Some element
        | Divider -> None
        | Table _ -> Some(pointing link "A table is in the full report")
        | Component _ -> Some(pointing link "A chart or component is in the full report")
        | _ -> Some(pointing link "More of this section is in the full report")

    let rec private uncited (span: InlineSpan) : InlineSpan =
        match span with
        | Metric(label, value, Some _) -> Metric(label, value, None)
        | Link(href, spans) -> Link(href, List.map uncited spans)
        | other -> other

    /// The element with every citation dropped: the figure stays as written.
    let private withoutCitations (element: NarrativeElement) : NarrativeElement =
        let spans = List.map uncited

        match element with
        | Paragraph s -> Paragraph(spans s)
        | Heading(level, s) -> Heading(level, spans s)
        | BulletList items -> BulletList(List.map spans items)
        | OrderedList items -> OrderedList(List.map spans items)
        | KeyValueGrid pairs -> KeyValueGrid(pairs |> List.map (fun (k, s) -> k, spans s))
        | Callout(severity, s) -> Callout(severity, spans s)
        | Blockquote(citation, s) -> Blockquote(citation, spans s)
        | other -> other

    let private documentOf (title: string) (sections: NarrativeSection list) : NarrativeDocument = {
        Title = title
        Subtitle = None
        Sections = sections
        Provenance = None
        Lang = None
        CanonicalUrl = None
    }

    /// The citations `sections` carry that may not leave by email: each with
    /// the policy ref its marker names, judged by the export door's own
    /// rule at the email surface.
    let private withheldAt
        (disclosure: (ICitationDisclosureGate * string) option)
        (scope: ResolvedScope)
        (sections: NarrativeSection list)
        : Async<Map<string, string>> =
        async {
            let! withheld =
                ReportApiHandler.withheldRefs
                    (disclosure |> Option.map (fun (gate, principal) -> gate, principal, scope))
                    FactEmail
                    (NarrativeFacts.factRefs (documentOf "" sections))

            return Map.ofList withheld
        }

    /// Cut `sections` at the last element whose inclusion keeps the plain
    /// text of `title` and the sections within `cap`. `true` when anything
    /// was left out.
    let private capped (cap: int) (title: string) (sections: NarrativeSection list) : NarrativeSection list * bool =
        let length (kept: NarrativeSection list) =
            (NarrativePlaintext.render (documentOf title kept)).Length

        let elements =
            sections |> List.collect (fun s -> s.Elements |> List.map (fun e -> s, e))

        let prefix (count: int) =
            elements
            |> List.truncate count
            |> List.groupBy (fun (s, _) -> s.Id)
            |> List.map (fun (_, entries) -> {
                (fst entries.Head) with
                    Elements = entries |> List.map snd
            })

        let fits =
            [ 1 .. List.length elements ]
            |> List.takeWhile (fun count -> length (prefix count) <= cap)
            |> List.tryLast
            |> Option.defaultValue 0

        prefix fits, fits < List.length elements

    /// Render the digest of `parts` for a run whose report is read at
    /// `link`: each part's sections drawn for email, checked at the email
    /// surface, stripped of citation markup and cut to `cap`, then what was
    /// withheld or shortened said beneath. A section left with nothing is
    /// dropped.
    let internal render
        (disclosure: (ICitationDisclosureGate * string) option)
        (scope: ResolvedScope)
        (cap: int)
        (link: string option)
        (parts: Part list)
        : Async<Rendered> =
        async {
            let drawn =
                parts
                |> List.collect (fun part ->
                    part.Sections
                    |> List.map (fun s -> {
                        s with
                            Elements = s.Elements |> List.choose (forEmail link)
                    }))
                |> List.filter (fun s -> not (List.isEmpty s.Elements))

            let! withheld = withheldAt disclosure scope drawn

            let disclosed =
                drawn
                |> List.map (fun s -> {
                    s with
                        Elements =
                            s.Elements
                            |> List.map (NarrativeFacts.redactElement withheld >> withoutCitations)
                })

            let title = parts |> List.tryHead |> Option.map _.Title |> Option.defaultValue ""

            let kept, shortened = capped cap title disclosed

            let notes = [
                if shortened then
                    pointing link "The digest is shortened here; the full report has the rest"
                for part in parts do
                    match part.WithheldClaims with
                    | Some count ->
                        pointing
                            link
                            $"'{part.Title}' was published with {count} claim(s) withheld; the full report lists them"
                    | None -> ()
            ]

            let document =
                documentOf
                    title
                    (kept
                     @ [
                         if not (List.isEmpty notes) then
                             {
                                 Id = "digest-notes"
                                 Heading = "About this digest"
                                 Subheading = None
                                 Elements = notes
                             }
                     ])

            return {
                Text = NarrativePlaintext.render document
                Html = NarrativeHtml.render document
                Withheld = withheld.Count
            }
        }

    /// The email a digest run sends: the digest above the pointer email's
    /// own text, the HTML body carrying both, and the subject led by
    /// `prefix` when one is set.
    let internal content (prefix: string option) (digest: Rendered) (pointer: EmailContent) : EmailContent =
        match pointer with
        | InlineEmail(subject, body, _) ->
            let subject =
                match prefix with
                | Some prefix -> $"{prefix.Trim()} {subject}"
                | None -> subject

            let pointerHtml =
                body.Split([| '\n' |])
                |> Array.map _.TrimEnd('\r')
                |> Array.filter (String.IsNullOrWhiteSpace >> not)
                |> Array.map (fun line -> $"<p>{Net.WebUtility.HtmlEncode line}</p>")
                |> String.concat Environment.NewLine

            InlineEmail(
                subject,
                digest.Text + Environment.NewLine + body,
                Some(digest.Html + Environment.NewLine + pointerHtml)
            )
        | other -> other

module ReportSubscriptionJobHandler =

    /// The job payload: a subscription id and nothing else. Every other
    /// fact about the run is read from the subscription at dispatch
    /// time, so editing a subscription changes its next run rather than
    /// leaving a stale copy baked into a persisted job payload.
    type SubscriptionJobPayload = { SubscriptionId: SubscriptionId }

    /// A run that got as far as producing bytes.
    type private RunSuccess = {
        Bytes: int
        ObjectKey: string
        Version: int
        Delivered: int
        Skipped: int
        /// What an operator should see beside the success: the producer's
        /// own warning (`ReportProducerWarning`), a read-at path that is
        /// not a path, and a delivery that reached nobody.
        Warnings: string list
    }

    /// What a run that did not fail did.
    type private RunDone =
        | Delivered of RunSuccess
        /// Nothing new to deliver, for this reason. Nothing was rendered,
        /// persisted or sent.
        | Skipped of reason: string

    /// A run that did not. `Terminal` is the handler's own judgement —
    /// "waiting will not help" — before the attempt count is consulted.
    type private RunFailure = { Terminal: bool; Reason: string }

    let private jsonOptions = PlatformJson.options

    /// Serialise the payload for `JobRegistration.Payload`. Exposed so
    /// the API handler's schedule path and this module's parse path
    /// cannot disagree about the shape.
    let encodePayload (id: SubscriptionId) : string =
        JsonSerializer.Serialize({ SubscriptionId = id }, jsonOptions)

    let decodePayload (payload: string) : SubscriptionJobPayload option =
        try
            if String.IsNullOrWhiteSpace payload then
                None
            else
                let parsed =
                    JsonSerializer.Deserialize<SubscriptionJobPayload>(payload, jsonOptions)

                if String.IsNullOrWhiteSpace parsed.SubscriptionId then
                    None
                else
                    Some parsed
        with _ ->
            None

    let internal extensionFor =
        function
        | Markdown -> "md"
        | Html -> "html"
        | Pdf -> "pdf"
        | Docx -> "docx"
        | Xlsx -> "xlsx"
        | Pptx -> "pptx"

    /// Name for the run: the producer's stem when it offered one, else
    /// the subscription's display name, so an operator recognises the
    /// mail without decoding an id.
    let internal artefactName (subscription: ReportSubscription) (stem: string option) =
        stem
        |> Option.filter (String.IsNullOrWhiteSpace >> not)
        |> Option.defaultValue subscription.DisplayName

    /// The body of the delivered mail. Deliberately a pointer, never an
    /// attachment: the artefact is already a versioned object behind a
    /// scope-isolated read path, and attaching it would copy scope-owned
    /// content into a vendor's mail store — outside every retention and
    /// audit control the deployment has. A deployment that wants
    /// attachments composes a sink that fetches the object. `link` is the
    /// page the report is read at (`readAtLink`); without one the mail
    /// points at the report history.
    let internal deliveryContent
        (subscription: ReportSubscription)
        (name: string)
        (objectKey: string)
        (version: int)
        (link: string option)
        : EmailContent =
        let body =
            StringBuilder()
                .AppendLine($"Your scheduled report '{subscription.DisplayName}' is ready.")
                .AppendLine()
                .AppendLine($"Format : {extensionFor subscription.Format}")
                .AppendLine($"Stored : {objectKey} (version {version})")
                .AppendLine()
                .AppendLine(
                    match link with
                    | Some url -> $"Read it at {url}"
                    | None -> "Retrieve it through your deployment's report history."
                )
                .ToString()

        InlineEmail($"{name} — scheduled report", body, None)

    /// The address of the page a report is read at: the deployment's public
    /// base URL and the path the producer named. `Ok None` when no path is
    /// named, so the mail is unchanged; `Error` naming the value when the
    /// producer named a whole URL rather than a path under the base, and
    /// naming the setting when a path is named and the deployment has no
    /// base URL. Either way the mail carries no link: a host name is never
    /// invented.
    let internal readAtLink (publicBaseUrl: string option) (path: string option) : Result<string option, string> =
        match
            publicBaseUrl |> Option.filter (String.IsNullOrWhiteSpace >> not),
            path |> Option.filter (String.IsNullOrWhiteSpace >> not)
        with
        | _, Some path when path.Contains "://" || path.StartsWith "//" ->
            Error
                $"the producer named '{path}' as the page its report is read at, which is not a path under the deployment's public base URL; the email carries no link"
        | Some baseUrl, Some path -> Ok(Some(baseUrl.Trim().TrimEnd '/' + "/" + path.TrimStart '/'))
        | None, Some path ->
            Error
                $"the producer named '{path}' as the page its report is read at, and the deployment sets no public base URL (ServerConfig.PublicBaseUrl, TOOLUP_PUBLIC_BASE_URL); the email carries no link"
        | _, None -> Ok None

    /// The artefact metadata key a run's edition (`ReportProducerRun.edition`)
    /// is recorded under: what the next run compares its own edition with.
    [<Literal>]
    let EditionMetadataKey = "edition"

    /// The artefact metadata key a digest's further narrative's edition is
    /// recorded under, followed by its producer key: the newest edition of
    /// it seen when the subscription last delivered, which decides whether
    /// it is new next time.
    [<Literal>]
    let FurtherEditionMetadataPrefix = "edition:"

    let internal failureContent (subscription: ReportSubscription) (reason: string) : EmailContent =
        let body =
            StringBuilder()
                .AppendLine($"The scheduled report '{subscription.DisplayName}' did not run.")
                .AppendLine()
                .AppendLine($"Reason: {reason}")
                .AppendLine()
                .AppendLine(
                    "No further attempts will be made for this run. The subscription remains active for its next scheduled time."
                )
                .ToString()

        InlineEmail($"{subscription.DisplayName} — scheduled report failed", body, None)

    // ─── The run, as a Result pipeline ───────────────────────────────

    /// Deliver to every recipient the address book can reach.
    ///
    /// A recipient with no registered address is *skipped*, per the
    /// address-book contract — that is a configuration fact, and
    /// dead-lettering a report because one of five people never
    /// registered an address would be the wrong trade. A subscription
    /// where NOBODY is reachable is a different thing: it rendered and
    /// reached no one, so it fails terminally, naming that condition. A
    /// sink that skips every recipient is a success that reached nobody,
    /// and says so in the warning it returns beside the counts.
    ///
    /// An audience's members arrive with the addresses the directory gave
    /// for this send (`lent`), which are placed on the async chain for the
    /// address book and the sink to read, and are gone when the send returns.
    let private deliver
        (deps: ReportSubscriptionJobDeps)
        (subscription: ReportSubscription)
        (recipients: string list)
        (lent: Map<string, EmailAddress>)
        (version: int)
        (content: EmailContent)
        : Async<Result<int * int * string option, RunFailure>> =
        let send = async {
            let! resolved =
                recipients
                |> List.map (fun userId -> async {
                    // A report subscription addresses platform users
                    // and directory members, never an external contact:
                    // it names people who can open the report.
                    let! address = deps.AddressBook.ResolveEmail(RecipientId.User(UserId userId), subscription.ScopeId)
                    return userId, Option.isSome address
                })
                |> Async.Sequential

            let reachable = resolved |> Array.filter snd |> Array.map fst |> Array.toList
            let total = List.length recipients
            let skipped = total - List.length reachable

            if List.isEmpty reachable then
                return
                    Error {
                        Terminal = true
                        Reason =
                            "no recipient has a resolvable address at this scope — the report rendered but could not be delivered"
                    }
            else
                let envelope =
                    NotificationEnvelope.create
                        subscription.ScopeId
                        (TransactionalEmail {
                            Recipients = RecipientId.ofUserIds reachable
                            Content = content
                            // Keyed on the artefact VERSION, so a
                            // scheduler retry of one run de-duplicates
                            // at the vendor while next week's run does
                            // not.
                            CorrelationId = Some $"report-subscription:{subscription.Id}:{version}"
                        })

                let! result = deps.Sink.Send(subscription.ScopeId, envelope)

                match result with
                | SinkResult.Delivered _ -> return Ok(List.length reachable, skipped, None)
                // The sink decided not to deliver — team preferences
                // off, vendor-side dedup. That is a correct decision,
                // not a failure: retrying reaches the same one. It is
                // still a report nobody received, which the run row says.
                | SinkResult.Skipped reason ->
                    return
                        Ok(
                            0,
                            total,
                            Some
                                $"the report reached nobody: the notification sink skipped all {total} recipient(s) ({reason})"
                        )
                | SinkResult.TransientFailure error -> return Error { Terminal = false; Reason = error }
                | SinkResult.PermanentFailure error -> return Error { Terminal = true; Reason = error }
        }

        if Map.isEmpty lent then
            send
        else
            RunScopedAddresses.within subscription.ScopeId lent send

    let private persist
        (deps: ReportSubscriptionJobDeps)
        (subscription: ReportSubscription)
        (template: ReportTemplate)
        (name: string)
        (bytes: byte[])
        (editions: Map<string, string>)
        : Async<Result<DataObject, RunFailure>> =
        async {
            let metadata =
                Map [
                    "subscriptionId", subscription.Id
                    "producerKey", subscription.ProducerKey
                    "format", extensionFor subscription.Format
                    "displayName", name
                    "mimeType", ReportApiConfig.mimeFor template.Format deps.Config
                ]
                // The editions this run delivers, which the next run is
                // judged against.
                |> Map.foldBack Map.add editions

            let! saved =
                deps.Artefacts.Save(
                    subscription.ScopeId,
                    ReportSubscription.artefactObjectId subscription.Id,
                    bytes,
                    ReportSubscription.ArtefactDataType,
                    subscription.CreatedBy,
                    metadata,
                    VersioningPolicy.Versioned
                )

            return
                match saved with
                | Result.Ok artefact -> Ok artefact
                // Storage is the classic transient — the next attempt
                // may well succeed, so this one does not declare itself
                // terminal and lets the attempt count decide.
                | Result.Error e ->
                    Error {
                        Terminal = false
                        Reason = $"could not persist the run artefact: %A{e}"
                    }
        }

    let private render
        (deps: ReportSubscriptionJobDeps)
        (subscription: ReportSubscription)
        (request: ReportRenderRequest)
        : Async<Result<ReportTemplate * byte[], RunFailure>> =
        async {
            let! templateOpt = deps.Templates.Get(subscription.ScopeId, request.TemplateId)

            match templateOpt with
            | None ->
                return
                    Error {
                        Terminal = true
                        Reason = $"template '{request.TemplateId}' does not exist at this scope"
                    }
            | Some stored ->
                // The SUBSCRIPTION's format wins over the stored
                // template's: a subscription is a request for this
                // report in this format, and the format was validated
                // against the producer's declaration at create time.
                let template = {
                    stored with
                        Format = subscription.Format
                }

                match deps.Renderers.Route template.Format with
                | Result.Error routing ->
                    return
                        Error {
                            Terminal = true
                            Reason = RenderError.toMessage routing
                        }
                | Result.Ok renderer ->
                    let! values =
                        ReportApiHandler.resolveValuesFor
                            deps.NoteWording
                            (deps.Disclosure
                             |> Option.map (fun (gate, principal) ->
                                 // The scope the job runs under, as the runner
                                 // re-minted it; absent, the anonymous shard,
                                 // where no fact resolves and every ref is
                                 // withheld (fail-closed).
                                 gate,
                                 principal,
                                 ReportProducerScope.get () |> Option.defaultValue ResolvedScope.anonymous))
                            renderer
                            template.Format
                            request.Values

                    let! rendered = renderer.Render(template, values)

                    return
                        match rendered with
                        | Result.Ok bytes -> Ok(template, bytes)
                        | Result.Error e ->
                            Error {
                                Terminal = true
                                Reason = RenderError.toMessage e
                            }
        }

    /// The editions the subscription last delivered, keyed as the artefact
    /// metadata records them: read from the version a success names, and
    /// carried on a skip. A skip carries the subscription's own edition, and
    /// one whose digest names further narratives reads theirs from the latest
    /// artefact, which a skip never replaces, when that artefact delivered the
    /// edition the skip carries. A failed run carries none, so the run after a
    /// failure delivers whatever the producer resolves — a repeat is the
    /// better error than a report that never arrives.
    let private lastDelivered
        (deps: ReportSubscriptionJobDeps)
        (subscription: ReportSubscription)
        : Async<Map<string, string>> =
        let editionsOf (artefact: DataObject) =
            artefact.Metadata
            |> Map.filter (fun key _ -> key = EditionMetadataKey || key.StartsWith FurtherEditionMetadataPrefix)

        let further =
            subscription.Digest
            |> Option.exists (fun digest -> not (isNull (box digest.Further) || List.isEmpty digest.Further))

        async {
            match subscription.LastRun with
            | RunSkipped(lastDelivered = Some edition) when further ->
                match!
                    deps.Artefacts.Get(subscription.ScopeId, ReportSubscription.artefactObjectId subscription.Id)
                with
                | Result.Ok(artefact, _) when artefact.Metadata.TryFind EditionMetadataKey = Some edition ->
                    return editionsOf artefact
                | _ -> return Map [ EditionMetadataKey, edition ]
            | RunSkipped(lastDelivered = Some edition) -> return Map [ EditionMetadataKey, edition ]
            | RunSucceeded(_, objectKey, version, _) ->
                match! deps.Artefacts.GetVersion(subscription.ScopeId, objectKey, version) with
                | Result.Ok(artefact, _) -> return editionsOf artefact
                | Result.Error _ -> return Map.empty
            | RunSkipped(lastDelivered = None)
            | NeverRun
            | RunFailed _ -> return Map.empty
        }

    /// A digest's further narrative, resolved for this run.
    type private Further = {
        Narrative: ReportDigestNarrative
        /// Its narrative, when it is new since the subscription last
        /// delivered; `None` when it is not, or has nothing to deliver.
        Included: Narrative.NarrativeDocument option
        /// The edition to record for it: the one it resolved to, else the
        /// one last delivered.
        Edition: string option
        Warning: string option
    }

    /// Resolve a digest's further narrative through its producer, exactly as
    /// the subscription's own producer is resolved: included only when its
    /// edition is not the one recorded at the last delivery. A producer with
    /// nothing to deliver contributes nothing; one that fails contributes
    /// nothing and says so beside the success.
    let private resolveFurther
        (deps: ReportSubscriptionJobDeps)
        (subscription: ReportSubscription)
        (delivered: Map<string, string>)
        (further: ReportDigestNarrative)
        : Async<Further> =
        async {
            let key = FurtherEditionMetadataPrefix + further.ProducerKey
            let previous = delivered.TryFind key

            let excluded warning = {
                Narrative = further
                Included = None
                Edition = previous
                Warning = warning
            }

            match deps.Producers.TryResolve further.ProducerKey with
            | None -> return excluded (Some $"the digest's further narrative '{further.ProducerKey}' has no producer")
            | Some producer ->
                let! (resolved, notes), warning =
                    producer.Resolve subscription.ScopeId Map.empty
                    |> ReportProducerRun.collect
                    |> ReportProducerWarning.collect

                match notes.Skipped, resolved, notes.Narrative with
                | Some _, _, _ -> return excluded None
                | None, Error reason, _ ->
                    return
                        excluded (
                            Some $"the digest's further narrative '{further.ProducerKey}' did not resolve: {reason}"
                        )
                | None, Ok _, None ->
                    return excluded (Some $"the digest's further narrative '{further.ProducerKey}' named no narrative")
                | None, Ok _, Some _ when notes.Edition.IsSome && notes.Edition = previous -> return excluded warning
                | None, Ok _, Some document ->
                    return {
                        Narrative = further
                        Included = Some document
                        Edition = notes.Edition |> Option.orElse previous
                        Warning = warning
                    }
        }

    /// The email a run sends: the pointer email alone without a digest, and
    /// with one, the digest of the producer's narrative and of each further
    /// narrative that is new, checked at the email surface under the job's
    /// scope. Beside it, what an operator should see: figures withheld, a
    /// producer that named no narrative, a further narrative that failed.
    let private digestContent
        (deps: ReportSubscriptionJobDeps)
        (subscription: ReportSubscription)
        (notes: ReportProducerRun.Notes)
        (link: string option)
        (further: Further array)
        (pointer: EmailContent)
        : Async<EmailContent * string list> =
        async {
            match subscription.Digest, notes.Narrative with
            | None, _ -> return pointer, []
            | Some _, None ->
                return pointer, [ "the digest was not sent: the producer named no narrative to draw it from" ]
            | Some digest, Some document ->
                let included = further |> Array.choose _.Included |> List.ofArray

                let! drawn =
                    SubscriptionDigest.render
                        deps.Disclosure
                        (ReportProducerScope.get () |> Option.defaultValue ResolvedScope.anonymous)
                        digest.MaxCharacters
                        link
                        (SubscriptionDigest.mainPart digest.Sections document
                         :: List.map SubscriptionDigest.furtherPart included)

                let prefix =
                    further
                    |> Array.tryPick (fun f -> f.Included |> Option.bind (fun _ -> f.Narrative.SubjectPrefix))

                return
                    SubscriptionDigest.content prefix drawn pointer,
                    [
                        if drawn.Withheld > 0 then
                            $"the digest withheld {drawn.Withheld} figure(s) its disclosure policy does not permit by email"
                        yield! further |> Array.choose _.Warning
                    ]
        }

    /// Who an audience is at this send: the current members of the directory
    /// groups mapped to its role, and the holders of an in-platform reader
    /// grant for it at the subscription's scope, each once, each with the
    /// address the directory gave now. Read fresh every time — nothing is
    /// cached, so a reader removed from a group stops receiving the report at
    /// the next send and a reader added starts.
    ///
    /// **Fails closed.** A directory that cannot be read is a transient
    /// failure: the run sends nothing and the scheduler retries. There is no
    /// fallback to a last-known list; a list kept for that would be a copy of
    /// an access list that goes stale. An audience the deployment can no
    /// longer resolve — its directory or its role's groups were removed from
    /// the composition since the subscription was saved — fails for good,
    /// since waiting does not compose them.
    let private readAudience
        (deps: ReportSubscriptionJobDeps)
        (subscription: ReportSubscription)
        (audience: SubscriptionAudience)
        : Async<Result<AudienceMember list, RunFailure>> =
        async {
            let unreadable reason =
                Error {
                    Terminal = false
                    Reason =
                        $"the directory could not be read for audience '{audience.Role}', so nothing was sent: {reason}"
                }

            match deps.Audiences with
            | None ->
                return
                    Error {
                        Terminal = true
                        Reason =
                            SubscriptionError.toMessage (
                                UnknownAudience(audience.Role, "this deployment composes no IAudienceDirectory")
                            )
                    }
            | Some audiences ->
                match AudienceGroups.groupsOf audience.Role audiences.Groups with
                | None ->
                    return
                        Error {
                            Terminal = true
                            Reason =
                                SubscriptionError.toMessage (
                                    UnknownAudience(audience.Role, "no directory group is mapped to this role")
                                )
                        }
                | Some groups ->
                    let! members = audiences.Directory.GroupMembers groups |> Async.Catch

                    match members with
                    | Choice2Of2 ex -> return unreadable ex.Message
                    | Choice1Of2(Error reason) -> return unreadable reason
                    | Choice1Of2(Ok members) ->
                        let! granted =
                            match audiences.Grants with
                            | None -> async.Return(Ok [])
                            | Some(grants, users) -> async {
                                let! entries = grants.ListScope subscription.ScopeId |> Async.Catch

                                match entries with
                                | Choice2Of2 ex -> return Error ex.Message
                                | Choice1Of2 entries ->
                                    let known = members |> List.map _.UserId |> Set.ofList

                                    let holders =
                                        entries
                                        |> List.filter (fun entry ->
                                            String.Equals(entry.Role, audience.Role, StringComparison.Ordinal)
                                            && not (String.IsNullOrWhiteSpace entry.UserId)
                                            && not (known.Contains entry.UserId))
                                        |> List.map _.UserId
                                        |> List.distinct

                                    if List.isEmpty holders then
                                        return Ok []
                                    else
                                        let! resolved = users.ResolveUsers holders |> Async.Catch

                                        match resolved with
                                        | Choice2Of2 ex -> return Error ex.Message
                                        | Choice1Of2(Error reason) -> return Error reason
                                        | Choice1Of2(Ok summaries) ->
                                            return
                                                Ok [
                                                    for summary in summaries do
                                                        match summary.Email with
                                                        | Some email when not (String.IsNullOrWhiteSpace email) ->
                                                            ({
                                                                UserId = summary.UserId
                                                                Email = email.Trim()
                                                            }
                                                            : AudienceMember)
                                                        | _ -> ()
                                                ]
                              }

                        match granted with
                        | Error reason -> return unreadable reason
                        | Ok granted ->
                            // One email per person: a member reachable by two
                            // routes (a group and a grant, or two ids sharing
                            // an address) is sent the report once.
                            return
                                Ok(
                                    members @ granted
                                    |> List.filter (fun m ->
                                        not (String.IsNullOrWhiteSpace m.UserId)
                                        && not (String.IsNullOrWhiteSpace m.Email))
                                    |> List.distinctBy _.UserId
                                    |> List.distinctBy (fun m -> m.Email.Trim().ToLowerInvariant())
                                )
        }

    /// The whole run, from producer resolution to delivery. Every step
    /// short-circuits into the same `RunFailure`, so `Execute` below has
    /// exactly one failure path, and a skip or a delivery to account for.
    let private runOnce
        (deps: ReportSubscriptionJobDeps)
        (subscription: ReportSubscription)
        (delivered: Map<string, string>)
        : Async<Result<RunDone, RunFailure>> =
        async {
            match deps.Producers.TryResolve subscription.ProducerKey with
            | None ->
                return
                    Error {
                        Terminal = true
                        Reason = SubscriptionError.toMessage (UnknownProducer subscription.ProducerKey)
                    }
            | Some producer ->
                let! (resolved, notes), warning =
                    producer.Resolve subscription.ScopeId subscription.Parameters
                    |> ReportProducerRun.collect
                    |> ReportProducerWarning.collect

                match notes.Skipped, resolved with
                | Some reason, _ -> return Ok(Skipped reason)
                | None, Ok _ when notes.Edition.IsSome && notes.Edition = delivered.TryFind EditionMetadataKey ->
                    return
                        Ok(
                            Skipped
                                $"nothing new since the last delivery: edition '{Option.get notes.Edition}' was delivered already"
                        )
                | None, Error reason ->
                    return
                        Error {
                            Terminal = true
                            Reason = $"report producer could not resolve: {reason}"
                        }
                | None, Ok request ->
                    // Who the report goes to, read before anything is
                    // rendered: a directory that cannot be read sends
                    // nothing and leaves nothing behind but the failure.
                    let! addressed =
                        match subscription.Audience with
                        | None -> async.Return(Ok(subscription.RecipientUserIds, Map.empty))
                        | Some audience -> async {
                            let! members = readAudience deps subscription audience

                            return
                                members
                                |> Result.map (fun members ->
                                    members |> List.map _.UserId,
                                    members
                                    |> List.map (fun m ->
                                        m.UserId,
                                        {
                                            Address = m.Email
                                            DisplayName = None
                                        })
                                    |> Map.ofList)
                          }

                    match addressed with
                    | Error failure -> return Error failure
                    | Ok([], _) when subscription.Audience.IsSome ->
                        let role = subscription.Audience |> Option.map _.Role |> Option.defaultValue ""

                        return
                            Ok(
                                Skipped
                                    $"audience '{role}' has no members with an address in the directory, so nothing was sent"
                            )
                    | Ok(recipients, lent) ->
                        let link, linkWarning =
                            match readAtLink deps.PublicBaseUrl notes.ReadAt with
                            | Ok link -> link, None
                            | Error warning -> None, Some warning

                        let! further =
                            match subscription.Digest with
                            | Some digest when not (isNull (box digest.Further)) ->
                                digest.Further
                                |> List.map (resolveFurther deps subscription delivered)
                                |> Async.Sequential
                            | _ -> async.Return [||]

                        let editions =
                            [
                                yield! notes.Edition |> Option.map (fun e -> EditionMetadataKey, e) |> Option.toList
                                for f in further do
                                    match f.Edition with
                                    | Some e -> FurtherEditionMetadataPrefix + f.Narrative.ProducerKey, e
                                    | None -> ()
                            ]
                            |> Map.ofList

                        let! rendered = render deps subscription request

                        match rendered with
                        | Error failure -> return Error failure
                        | Ok(template, bytes) ->
                            let name = artefactName subscription request.FileNameStem
                            let! stored = persist deps subscription template name bytes editions

                            match stored with
                            | Error failure -> return Error failure
                            | Ok artefact ->
                                let objectKey = ReportSubscription.artefactObjectId subscription.Id
                                let pointer = deliveryContent subscription name objectKey artefact.Version link

                                let! content, digestWarnings =
                                    digestContent deps subscription notes link further pointer

                                let! delivery = deliver deps subscription recipients lent artefact.Version content

                                match delivery with
                                | Error failure ->
                                    return
                                        Error {
                                            failure with
                                                Reason = $"delivery failed: {failure.Reason}"
                                        }
                                | Ok(reached, skipped, deliveryWarning) ->
                                    return
                                        Ok(
                                            Delivered {
                                                Bytes = bytes.Length
                                                ObjectKey = objectKey
                                                Version = artefact.Version
                                                Delivered = reached
                                                Skipped = skipped
                                                Warnings =
                                                    List.choose id [ warning; linkWarning; deliveryWarning ]
                                                    @ digestWarnings
                                            }
                                        )
        }

    /// Record the outcome on the subscription. Best-effort by design: a
    /// run that rendered and delivered has done its job, and failing to
    /// write the bookkeeping afterwards must not turn a delivered report
    /// into a retried one — the retry would deliver it twice.
    let private recordOutcome
        (deps: ReportSubscriptionJobDeps)
        (subscription: ReportSubscription)
        (outcome: SubscriptionRunOutcome)
        : Async<unit> =
        async {
            let! _ =
                deps.Subscriptions.Save(subscription.ScopeId, { subscription with LastRun = outcome })
                |> Async.Catch

            return ()
        }

    /// The reason a run whose scope did not re-mint adds to its
    /// failure. A subscription's job names a real scope (`JobContext.ScopeId`)
    /// but ran under the anonymous one (`JobContext.Scope`): the job carries
    /// no scope token the platform accepts. Either it was scheduled without
    /// the creating request's resolved scope (`ReportSubscriptionApiHandler.create`,
    /// or a job first scheduled before subscriptions carried one), or the
    /// token was refused (issued over another key ring, or by a scheduler
    /// whose own carrier did not survive a restart). The run fails closed — it
    /// read nothing scoped — and this says why, on the subscription's last-run
    /// outcome and in the audit row. Either is repaired by
    /// saving the subscription again through `createUnder` (the default
    /// composition's factory), which re-issues the job's scope in place.
    [<Literal>]
    let ScopeNotReMinted =
        "this run's scope did not re-mint: the subscription's job carries no scope token the platform accepts (it was scheduled without the creating request's resolved scope, or its token was refused), so it ran under the anonymous scope and read nothing scoped; save the subscription again from a request resolved to the scope it reports on, which re-issues its job's scope"

    /// `true` when a job naming a real scope ran under the anonymous one.
    let private scopeNotReMinted (ctx: JobContext) : bool =
        ctx.Scope.IsAnonymous && ctx.ScopeId <> ResolvedScope.AnonymousScopeId

    /// Build the handler. Every dependency is supplied rather than
    /// resolved from a service locator inside `Execute`, so the handler
    /// is directly exercisable against in-memory sinks and stores —
    /// which is what the acceptance criteria ask for, and what makes the
    /// retry and scope-isolation behaviours testable at all.
    let create (deps: ReportSubscriptionJobDeps) : IJobHandler =
        { new IJobHandler with
            member _.Execute ctx = async {
                match decodePayload ctx.Payload with
                // A malformed payload will not parse on the next attempt
                // either.
                | None -> return PermanentFailure "subscription job payload did not carry a subscription id"
                | Some payload ->
                    let! existing = deps.Subscriptions.Get(ctx.ScopeId, payload.SubscriptionId)

                    match existing with
                    // Deleted between the scheduler's tick and this
                    // dispatch. The job has nothing to do and never
                    // will; `Success` avoids dead-lettering a job whose
                    // only fault is that its owner cancelled it. Note
                    // the lookup is at `ctx.ScopeId`, so a job carrying
                    // another scope's id lands here too (GP 4).
                    | None -> return Success
                    // Paused. Same reasoning: not an error, nothing to do.
                    | Some subscription when not subscription.Enabled -> return Success
                    | Some subscription ->
                        let! delivered = lastDelivered deps subscription

                        // The job's resolved scope rides the async chain to
                        // the producer (GP 7); a producer that needs it reads
                        // `ReportProducerScope`.
                        let! outcome = ReportProducerScope.within ctx.Scope (runOnce deps subscription delivered)

                        match outcome with
                        // Nothing new: nothing was rendered, persisted or
                        // sent, so there is nothing to audit or announce. The
                        // run row reads Succeeded with the reason beside it,
                        // and the edition last delivered is carried forward.
                        | Ok(Skipped reason) ->
                            do!
                                recordOutcome
                                    deps
                                    subscription
                                    (RunSkipped(DateTimeOffset.UtcNow, reason, delivered.TryFind EditionMetadataKey))

                            return SuccessWithWarning $"skipped: {reason}"
                        | Ok(Delivered success) ->
                            do!
                                recordOutcome
                                    deps
                                    subscription
                                    (RunSucceeded(
                                        DateTimeOffset.UtcNow,
                                        success.ObjectKey,
                                        success.Version,
                                        success.Delivered
                                    ))

                            do!
                                deps.Audit {
                                    SubscriptionId = subscription.Id
                                    ScopeId = subscription.ScopeId
                                    ProducerKey = subscription.ProducerKey
                                    RunAs = subscription.CreatedBy
                                    Format = subscription.Format
                                    OutputSize = Some success.Bytes
                                    DeliveredTo = success.Delivered
                                    SkippedRecipients = success.Skipped
                                    Attempt = ctx.Attempt
                                    Failure = None
                                    Terminal = false
                                    Audience = subscription.Audience |> Option.map _.Role
                                }

                            // A warning rides to the run row as a grounded
                            // narrative's own job carries one.
                            match success.Warnings with
                            | [] -> return Success
                            | warnings -> return SuccessWithWarning(String.concat "; " warnings)

                        | Error failure ->
                            let failure =
                                if scopeNotReMinted ctx then
                                    {
                                        failure with
                                            Reason = $"{failure.Reason} ({ScopeNotReMinted})"
                                    }
                                else
                                    failure

                            // Terminal either because the handler judged
                            // it unrecoverable, or because the retry
                            // budget the compose registered is spent.
                            let terminal = failure.Terminal || ctx.Attempt >= deps.RetryPolicy.MaxAttempts

                            do!
                                recordOutcome
                                    deps
                                    subscription
                                    (RunFailed(DateTimeOffset.UtcNow, failure.Reason, terminal))

                            do!
                                deps.Audit {
                                    SubscriptionId = subscription.Id
                                    ScopeId = subscription.ScopeId
                                    ProducerKey = subscription.ProducerKey
                                    RunAs = subscription.CreatedBy
                                    Format = subscription.Format
                                    OutputSize = None
                                    DeliveredTo = 0
                                    SkippedRecipients = List.length subscription.RecipientUserIds
                                    Attempt = ctx.Attempt
                                    Failure = Some failure.Reason
                                    Terminal = terminal
                                    Audience = subscription.Audience |> Option.map _.Role
                                }

                            // A terminal failure is the operator's
                            // problem now, so it is announced rather
                            // than left in a log: the people who would
                            // have received the report are told it did
                            // not arrive. An audience is never told — its
                            // readers sit outside the application — so a
                            // subscription addressed to one tells its
                            // operational recipients, and with none, the
                            // job and the audit row are the record.
                            // Best-effort — a warning that itself fails
                            // must not re-run the report.
                            let told =
                                match subscription.Audience with
                                | Some audience -> audience.OperationalRecipientUserIds
                                | None -> subscription.RecipientUserIds

                            if terminal && not (List.isEmpty told) then
                                let warning =
                                    NotificationEnvelope.create
                                        subscription.ScopeId
                                        (TransactionalEmail {
                                            Recipients = RecipientId.ofUserIds told
                                            Content = failureContent subscription failure.Reason
                                            CorrelationId =
                                                Some $"report-subscription-failed:{subscription.Id}:{ctx.JobId}"
                                        })

                                let! _ = deps.Sink.Send(subscription.ScopeId, warning) |> Async.Catch
                                ()

                            return
                                if terminal then
                                    PermanentFailure failure.Reason
                                else
                                    TransientFailure failure.Reason
            }
        }