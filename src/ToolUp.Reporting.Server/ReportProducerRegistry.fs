namespace ToolUp.Reporting

open System.Collections.Concurrent
open ToolUp.Platform.Compose

// ─── The report-producer registry ────────────────────────────────────
//
// A module registers a *report producer* the way it registers a data
// type: a key, a display name, the parameters it takes, and the code
// that turns a parameter map into something renderable. The SDK holds
// the registry and names no report (GP 9).
//
// **What a producer returns is a render REQUEST, not bytes.** The
// obvious alternative — let a producer render its own document — would
// have put a second rendering path beside the rendering pipeline, and
// the two would agree until they did not: only one of them would apply
// the disclosure export door, honour `ReportApiConfig`, or route a
// deck-tier format to its typed refusal. A producer therefore answers
// the question it is actually the expert on — *which template, filled
// with which values* — and the subscription job renders that through
// the same registry every interactive render goes through.
//
// **The resolve function is server-tier, the descriptor is not.**
// `ReportProducerDescriptor` (Core) is what an admin surface needs to
// offer the report and build a valid subscription against it. The
// resolve function reads the deployment's own data and could never
// cross the wire, so it lives here and never leaks into the Fable-safe
// tier (GP 10).

/// What a producer resolved to: a template to render and the values to
/// fill it with. Both halves are ordinary reporting vocabulary, so the
/// subscription path and the interactive `Render` path converge on the
/// same renderer call.
type ReportRenderRequest = {
    /// Template the producer wants rendered. Resolved through the
    /// deployment's `IReportTemplateStore` at the subscription's scope,
    /// so a producer cannot reach another scope's templates.
    TemplateId: TemplateId
    /// Placeholder values. A `NarrativeValue` here rides the same
    /// disclosure door and the same structural-expansion routing an
    /// interactive render does.
    Values: Map<string, PlaceholderValue>
    /// Optional filename stem for the delivered artefact, without an
    /// extension. `None` falls back to the subscription's display name.
    FileNameStem: string option
}

/// A registered report producer: the descriptor an admin surface reads,
/// plus the resolve function the subscription job calls.
///
/// **Stateless between invocations** (GP 12 rule 4). `Resolve` derives
/// its result from `(scopeId, parameters)` plus whatever infrastructure
/// the module closed over at registration. A scheduled run may execute
/// on any node, hours apart, with no memory of the previous one.
type ReportProducer = {
    Descriptor: ReportProducerDescriptor
    /// Turn a scope and a validated parameter map into a render
    /// request. `Error` carries a human-readable reason recorded on the
    /// subscription's last-run outcome and surfaced to the operator; it
    /// is treated as a *permanent* failure, because a producer that
    /// cannot answer for these parameters will not answer differently
    /// on the next attempt.
    Resolve: string -> Map<string, string> -> Async<Result<ReportRenderRequest, string>>
}

/// A warning a report producer reports beside its render
/// request: the producer did its work, and something about the result is
/// worth an admin's attention (a grounded narrative published with claims
/// withheld). The subscription job collects it around `Resolve` and returns
/// `JobResult.SuccessWithWarning`, so the run row reads `Succeeded` with the
/// warning beside it, exactly as a grounded narrative's own job does.
///
/// **A companion seam, not a field.** `ReportRenderRequest` and
/// `ReportProducer` are records consumers construct in full, and a new field
/// on either would break every one of those literals. Like
/// `ReportProducerScope`, the collector rides the async chain (GP 7): the job
/// places it for the duration of the resolve, and a producer that has nothing
/// to say never touches it — so every existing producer is unchanged.
module ReportProducerWarning =
    let private current = System.Threading.AsyncLocal<ConcurrentQueue<string> option>()

    /// Report a warning for the run this resolve belongs to. Outside a
    /// collecting run (a direct `Resolve` call, an interactive render) it is
    /// dropped: there is no job row to carry it.
    let report (warning: string) : unit =
        match current.Value with
        | Some warnings when not (System.String.IsNullOrWhiteSpace warning) -> warnings.Enqueue warning
        | _ -> ()

    /// Run `work` collecting the warnings producers report inside it. `None`
    /// when none was reported; several are joined in the order reported.
    let collect (work: Async<'T>) : Async<'T * string option> = async {
        let previous = current.Value
        let warnings = ConcurrentQueue<string>()
        current.Value <- Some warnings

        try
            let! result = work

            let warning =
                if warnings.IsEmpty then
                    None
                else
                    Some(String.concat "; " warnings)

            return result, warning
        finally
            current.Value <- previous
    }

/// What a report producer says about a run beside its render request: the
/// edition of what it resolved, the page its report is read at, or that there
/// is nothing to deliver. The subscription job collects these around
/// `Resolve`, as it collects `ReportProducerWarning`, and a producer that says
/// none of them is unchanged.
///
/// **A companion seam, not a field**, for the reason `ReportProducerWarning`
/// is one: `ReportRenderRequest` and `ReportProducer` are records consumers
/// construct in full. Each call made outside a collecting run (a direct
/// `Resolve` call) is dropped.
module ReportProducerRun =
    type internal Notes = {
        mutable Edition: string option
        mutable ReadAt: string option
        mutable Skipped: string option
        mutable Narrative: ToolUp.Platform.Narrative.NarrativeDocument option
        mutable NarrativeId: NarrativeId option
    }

    let private current = System.Threading.AsyncLocal<Notes option>()

    let private noting (note: Notes -> unit) (value: string) =
        match current.Value with
        | Some notes when not (System.String.IsNullOrWhiteSpace value) -> note notes
        | _ -> ()

    /// The edition of the content this resolve produced: a value that is the
    /// same whenever the content is the same, such as the id of a published
    /// narrative. The job records it with the run's artefact and compares the
    /// next run's edition with the one the subscription last delivered: the
    /// same edition again is a skip, and nothing is rendered, persisted or
    /// sent. A producer that reports no edition is delivered on every run.
    /// The last edition reported wins.
    let edition (identity: string) : unit =
        identity |> noting (fun notes -> notes.Edition <- Some(identity.Trim()))

    /// The page the report is read at, as a path under the deployment's
    /// public base URL. The delivered email links to it when the deployment
    /// sets one; with no base URL the email is unchanged.
    let readAt (path: string) : unit =
        path |> noting (fun notes -> notes.ReadAt <- Some(path.Trim()))

    /// There is nothing to deliver this run, for `reason`. Return the result
    /// from `Resolve`: the job then renders, persists and sends nothing, and
    /// records the run as skipped with `reason`, a success that is neither
    /// retried nor announced. A skip wins over anything the resolve returns.
    /// Outside a collecting run it is an ordinary `Error` naming the reason.
    let skip (reason: string) : Result<ReportRenderRequest, string> =
        reason |> noting (fun notes -> notes.Skipped <- Some reason)
        Error reason

    /// The narrative this run delivers: what a subscription's digest is
    /// drawn from, and what a digest's further narrative contributes. A
    /// producer that notes none delivers no digest content; the run then
    /// sends its pointer email with a warning. The last narrative noted wins.
    let narrative (document: ToolUp.Platform.Narrative.NarrativeDocument) : unit =
        match current.Value with
        | Some notes -> notes.Narrative <- Some document
        | None -> ()

    /// The id the narrative this run delivers is stored under: what a
    /// permalink to it names (`ReportProducer.withPermalink`). Both grounded
    /// producers note it beside the narrative. The last id noted wins.
    let narrativeId (id: NarrativeId) : unit =
        match current.Value with
        | Some notes -> notes.NarrativeId <- Some id
        | None -> ()

    /// The stored id noted so far in the current collecting run.
    let internal notedNarrativeId () : NarrativeId option =
        current.Value |> Option.bind _.NarrativeId

    /// Withdraw any page noted so far in the current collecting run.
    let internal clearReadAt () : unit =
        match current.Value with
        | Some notes -> notes.ReadAt <- None
        | None -> ()

    /// Run `work` collecting what producers note inside it.
    let internal collect (work: Async<'T>) : Async<'T * Notes> = async {
        let previous = current.Value

        let notes = {
            Edition = None
            ReadAt = None
            Skipped = None
            Narrative = None
            NarrativeId = None
        }

        current.Value <- Some notes

        try
            let! result = work
            return result, notes
        finally
            current.Value <- previous
    }

module ReportProducer =
    /// Build a producer from its parts. The fluent path for the common
    /// case; construct the record directly when a field needs a shape
    /// this does not offer.
    let create
        (key: ReportProducerKey)
        (displayName: string)
        (parameters: ReportParameterSchema list)
        (resolve: string -> Map<string, string> -> Async<Result<ReportRenderRequest, string>>)
        : ReportProducer =
        {
            Descriptor = {
                Key = key
                DisplayName = displayName
                Description = None
                Parameters = parameters
                Formats = []
                Sections = []
            }
            Resolve = resolve
        }

    let withDescription (description: string) (producer: ReportProducer) = {
        producer with
            Descriptor = {
                producer.Descriptor with
                    Description = Some description
            }
    }

    /// Restrict the formats this producer may be subscribed in. Leaving
    /// it unset means "no restriction" — see
    /// `ReportSubscription.validateFormat`.
    let withFormats (formats: TemplateFormat list) (producer: ReportProducer) = {
        producer with
            Descriptor = {
                producer.Descriptor with
                    Formats = formats
            }
    }

    /// Declare the section ids of the narrative this producer delivers, in
    /// its order: the sections a subscription's digest may name. For a
    /// grounded narrative, its definition's section ids
    /// (`definition.Sections |> List.map _.Id`). **Sets** the list.
    let withSections (sections: string list) (producer: ReportProducer) = {
        producer with
            Descriptor = {
                producer.Descriptor with
                    Sections = sections
            }
    }

    /// Name the page this producer's report is read at, as a path under the
    /// deployment's public base URL (`ReportProducerRun.readAt` on every
    /// resolve). **Sets** the path: it is noted after the producer's own
    /// resolve, so it replaces any path that resolve noted, and a later call
    /// replaces an earlier one.
    let withReadAt (path: string) (producer: ReportProducer) =
        let resolve = producer.Resolve

        {
            producer with
                Resolve =
                    fun scopeId parameters -> async {
                        let! resolved = resolve scopeId parameters
                        ReportProducerRun.readAt path
                        return resolved
                    }
        }

    /// Name the page this producer's report is read at as a permalink: a
    /// path under the deployment's public base URL whose `{capture}` segment
    /// is filled, on every resolve, with the id the delivered narrative is
    /// stored under (`ReportProducerRun.narrativeId`, which both grounded
    /// producers note). Each delivery then links to the narrative it
    /// announces, never to whatever is newest when the link is opened. A run
    /// that notes no stored id carries no link, and its row says so.
    /// **Sets** the path, as `withReadAt` does. Raises `ArgumentException`
    /// when `route` has no `{capture}` segment: such a route could name no
    /// stored narrative.
    let withPermalink (route: string) (capture: string) (producer: ReportProducer) =
        let segment = "{" + capture + "}"

        if
            System.String.IsNullOrWhiteSpace capture
            || not (route.Split('/') |> Array.contains segment)
        then
            invalidArg
                (nameof route)
                $"the permalink route '{route}' has no '{segment}' segment to name the stored narrative by"

        let resolve = producer.Resolve

        {
            producer with
                Resolve =
                    fun scopeId parameters -> async {
                        let! resolved = resolve scopeId parameters
                        ReportProducerRun.clearReadAt ()

                        match ReportProducerRun.notedNarrativeId () with
                        | Some id ->
                            route.Split('/')
                            |> Array.map (fun part ->
                                if part = segment then
                                    System.Uri.EscapeDataString(id.ToString "D")
                                else
                                    part)
                            |> String.concat "/"
                            |> ReportProducerRun.readAt
                        | None ->
                            ReportProducerWarning.report
                                $"the report is linked by permalink at '{route}', and the run noted no stored narrative to name, so the email carries no link"

                        return resolved
                    }
        }

/// In-process registry of report producers, populated at compose time.
///
/// Mirrors `RendererRegistry`: a small mutable holder written once
/// during composition and read-only thereafter. `ConcurrentDictionary`
/// rather than `Dictionary` because the read side is every scheduled
/// run on every worker thread, and a compose that registers a producer
/// late (a deferred declaration resolving from DI at `StartAsync`)
/// would otherwise race the first tick.
type ReportProducerRegistry() =
    let producers = ConcurrentDictionary<ReportProducerKey, ReportProducer>()

    /// Register a producer. Returns `Error` naming both claimants when
    /// the key is already taken — the same posture
    /// `AlgorithmProviderRegistry` takes on a contested algorithm id,
    /// and for the same reason: two modules quietly contesting one key
    /// means a subscription renders whichever registered last, which is
    /// a composition-order dependency nobody declared.
    member _.Register(producer: ReportProducer) : Result<unit, string> =
        let key = producer.Descriptor.Key

        if producers.TryAdd(key, producer) then
            Ok()
        else
            let existing = producers[key]

            Error(
                $"report producer key '{key}' is already registered by '{existing.Descriptor.DisplayName}'; "
                + $"'{producer.Descriptor.DisplayName}' cannot also claim it"
            )

    /// Resolve a producer by key. `None` for an unregistered key — a
    /// data condition (a subscription outliving the module that
    /// registered its producer), never an exception.
    member _.TryResolve(key: ReportProducerKey) : ReportProducer option =
        match producers.TryGetValue key with
        | true, producer -> Some producer
        | _ -> None

    /// Every registered descriptor, ordered by display name so an admin
    /// surface renders a stable list.
    member _.Descriptors: ReportProducerDescriptor list =
        producers.Values
        |> Seq.map _.Descriptor
        |> Seq.sortBy _.DisplayName
        |> List.ofSeq

    /// How many producers are registered. Read by the compose-time
    /// diagnostic and the `/dev/inspect` panel.
    member _.Count = producers.Count
// ─── A grounded narrative as a report producer ───────────────────────
//
// A grounded narrative run (a model-written report published only when
// every number is a Fact) becomes a scheduled report through the same
// registry as any other producer: the subscription job resolves it, the
// run checks and publishes the narrative, and the narrative fills a
// template placeholder as a `NarrativeValue` — so the render goes through
// the ordinary pipeline and its disclosure export door. A refused narrative
// is a producer `Error` naming every ungrounded claim, recorded on the
// subscription's last-run outcome; nothing is rendered or delivered.
//
// **The scope.** The run reads facts through the request-path fact tools,
// which take only a scope the platform resolved, and
// `Resolve` is handed the subscription's scope id as a string. The resolved
// scope therefore rides the async chain (GP 7): the subscription job
// handler places its `JobContext.Scope` in `ReportProducerScope` for the
// duration of the resolve, and this producer reads it there. A subscription
// job that runs under the anonymous scope — one scheduled through the
// string overload — gets a refusal naming that, never a run over the
// anonymous shard.

/// The resolved scope a report producer is being resolved under, carried
/// on the async chain by the subscription job handler (GP 7).
module ReportProducerScope =
    let private current =
        System.Threading.AsyncLocal<ToolUp.Platform.ResolvedScope option>()

    /// The scope the current resolve runs under, when a job set one.
    let get () : ToolUp.Platform.ResolvedScope option = current.Value

    /// Run `work` with `scope` as the producer scope.
    let within (scope: ToolUp.Platform.ResolvedScope) (work: Async<'T>) : Async<'T> = async {
        let previous = current.Value
        current.Value <- Some scope

        try
            return! work
        finally
            current.Value <- previous
    }

module GroundedNarrativeProducer =
    open ToolUp.Platform

    /// The `GroundedNarrativeRequest.Trigger` a scheduled run records.
    [<Literal>]
    let TriggerName = "report-subscription"

    /// A report producer over a registered grounded narrative run: the
    /// narrative fills `placeholder` in `templateId`. The producer takes no
    /// parameters; which narrative runs is fixed by `runKey`.
    let create
        (key: ReportProducerKey)
        (displayName: string)
        (run: IGroundedNarrativeRun)
        (runKey: string)
        (templateId: TemplateId)
        (placeholder: string)
        : ReportProducer =
        ReportProducer.create key displayName [] (fun _scopeId _parameters -> async {
            match ReportProducerScope.get () with
            | None ->
                return
                    Error
                        "a grounded narrative report needs the subscription job's resolved scope, and none was carried to the producer"
            | Some scope ->
                let! outcome =
                    run.Run {
                        RunKey = runKey
                        Scope = scope
                        Access = None
                        Trigger = TriggerName
                        Moves = []
                    }

                match outcome with
                | GroundedNarrativePublished(narrativeId = narrativeId; document = document) ->
                    // Published with claims withheld, or with an audit row not
                    // written: the narrative job's own warning, carried on.
                    match GroundedNarrativeOutcome.toJobResult outcome with
                    | SuccessWithWarning warning -> ReportProducerWarning.report warning
                    | _ -> ()

                    ReportProducerRun.narrative document
                    ReportProducerRun.narrativeId narrativeId

                    return
                        Ok {
                            TemplateId = templateId
                            Values = Map.ofList [ placeholder, NarrativeValue document ]
                            FileNameStem = None
                        }
                // A producer `Error` is terminal for the subscription run, so
                // an unfunded scope is not retried here either.
                | GroundedNarrativeRefused _
                | GroundedNarrativeFailed _
                | GroundedNarrativeUnfunded _
                | GroundedNarrativeOverBudget _ -> return Error(GroundedNarrativeOutcome.describe outcome)
        })
        |> ReportProducer.withDescription "A model-written narrative, published only when every number in it is a Fact."

    /// How many claims a published narrative was published without: the
    /// published document holds the withheld-claims note, whose list names
    /// each withheld claim. `None` for a narrative published whole.
    let withheldClaims (document: ToolUp.Platform.Narrative.NarrativeDocument) : int option =
        document.Sections
        |> List.tryFind (fun section -> section.Id = GroundedRepairSummary.WithheldSectionId)
        |> Option.map (fun note ->
            note.Elements
            |> List.sumBy (function
                | ToolUp.Platform.Narrative.BulletList items -> List.length items
                | _ -> 0))

    /// The warning a latest narrative published with claims withheld carries.
    let private withheldWarning (document: ToolUp.Platform.Narrative.NarrativeDocument) : string option =
        withheldClaims document
        |> Option.map (fun count ->
            $"the latest published narrative was published with {count} claim(s) withheld; its withheld-claims section names each one")

    /// A report producer over the narrative a run last PUBLISHED: the newest
    /// narrative in `narratives` carrying `tag` (the tag the run's definition
    /// publishes with, `GroundedNarrativeDefinition.withTags`), read in the
    /// subscription job's resolved scope, fills `placeholder` in `templateId`.
    ///
    /// It makes no model call and publishes nothing, so the report is the
    /// narrative its readers already see, and what it costs does not grow with
    /// its schedule. Its edition is the narrative's id: a run with nothing
    /// published since the subscription last delivered is skipped and sends
    /// nothing, and a run with nothing published at all is skipped too. A
    /// narrative published with claims withheld is delivered with the warning
    /// `ReportProducerWarning` carries. Prefer it to `create` wherever the
    /// narrative already runs on its own trigger; `create` runs the model on
    /// every tick and publishes a new version each time.
    let fromLatest
        (key: ReportProducerKey)
        (displayName: string)
        (narratives: INarrativeStore)
        (tag: string)
        (templateId: TemplateId)
        (placeholder: string)
        : ReportProducer =
        ReportProducer.create key displayName [] (fun _scopeId _parameters -> async {
            match ReportProducerScope.get () with
            | None ->
                return
                    Error
                        "a published narrative report needs the subscription job's resolved scope, and none was carried to the producer"
            | Some scope when scope.IsAnonymous ->
                return
                    Error
                        "a published narrative report runs under the anonymous scope, which holds no narrative a reader publishes; save the subscription from a request resolved to the scope it reports on"
            | Some scope ->
                let nothingPublished =
                    $"no narrative tagged '{tag}' has been published at this scope yet"

                match! narratives.ListByTag(scope.ScopeId, 1, Some tag) with
                | [] -> return ReportProducerRun.skip nothingPublished
                | latest :: _ ->
                    match! narratives.Get(scope.ScopeId, latest.Id) with
                    | None -> return ReportProducerRun.skip nothingPublished
                    | Some entry ->
                        ReportProducerRun.edition (string entry.Id)
                        ReportProducerRun.narrative entry.Document
                        ReportProducerRun.narrativeId entry.Id
                        withheldWarning entry.Document |> Option.iter ReportProducerWarning.report

                        return
                            Ok {
                                TemplateId = templateId
                                Values = Map.ofList [ placeholder, NarrativeValue entry.Document ]
                                FileNameStem = None
                            }
        })
        |> ReportProducer.withDescription "The narrative a run last published, delivered once per publication."