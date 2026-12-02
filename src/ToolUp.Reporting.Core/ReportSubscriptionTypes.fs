namespace ToolUp.Reporting

open System

// ─── Scheduled report subscriptions: shared types ────────────────────
//
// "Email me this report every Monday" is composition, not new
// infrastructure: Reporting renders, the job scheduler fires,
// transactional sinks deliver. What was
// missing is the *subject* those three seams operate on — a persisted
// record saying which report, with which parameters, on what schedule,
// to whom, in what format.
//
// This file is that record and the vocabulary around it. It lives in
// Core, and is therefore **Fable-safe by construction**: BCL primitives
// and F# records/DUs only, no `System.Security.Cryptography`, no server
// tier, no interface carrying a live handle. An admin surface renders
// exactly the shapes the server persists (GP 10).
//
// ─── Why the SDK names no report (GP 9) ──────────────────────────────
//
// A subscription does not carry a report; it carries a *producer key*.
// Modules register report producers the way they register data types —
// key + display name + parameter schema + a resolve function — and the
// SDK holds the registry without ever knowing what a "quarterly revenue
// summary" is. The consequence worth stating: `ProducerKey` is an
// opaque string to everything in this package, and a subscription
// naming a producer the deployment no longer registers is a *data*
// condition (`UnknownProducer`), never a compile-time one.
//
// ─── Why the schedule is a bare cron string ──────────────────────────
//
// `ToolUp.Platform.Trigger` also admits `OnEvent` and `Manual`, neither
// of which a *subscription* means: a subscription that never fires on a
// clock is a report, not a subscription, and run-now already covers the
// manual case without a second schedule shape. Storing the expression
// itself keeps this type free of the server-tier cron parser while
// leaving exactly one place — `ReportSubscriptionStore.validate` — that
// decides whether a string is a schedule. The zone it is read in is a
// second bare string beside it, an IANA id, decided in the same place.

/// Stable identifier for a subscription. Minted server-side at create;
/// clients never choose one.
type SubscriptionId = string

/// Opaque identifier for a registered report producer. Namespaced by
/// the registering module by convention (`"sales.pipeline-summary"`),
/// so two modules cannot silently contest one key.
type ReportProducerKey = string

/// Kind of a producer parameter, for a management UI to render an input
/// for and for the server to validate a supplied value against.
///
/// Deliberately *not* `PlaceholderKind`: a placeholder is what a
/// template slot accepts (including `Image` bytes and whole tables),
/// whereas a subscription parameter is what a human types into a
/// subscription form and what survives JSON round-tripping in a
/// persisted record. Reusing the richer type would have implied that a
/// subscription can carry an image payload in its stored parameters,
/// which it cannot and should not.
type ReportParameterKind =
    /// Free text.
    | TextParameter
    /// A number. Values are held as their round-trip string form and
    /// parsed at resolve time by the producer.
    | NumberParameter
    /// A date. Round-tripped as ISO-8601.
    | DateParameter
    /// One of a closed set. A value outside the set is rejected at
    /// create/update rather than at the first tick.
    | ChoiceParameter of options: string list

/// One declared parameter on a report producer.
type ReportParameterSchema = {
    /// Key the subscription's parameter map is keyed by.
    Key: string
    /// Label an admin surface renders.
    DisplayName: string
    Kind: ReportParameterKind
    /// A required parameter with no supplied value is refused at
    /// create/update — never discovered at the first scheduled run.
    Required: bool
}

/// What a module publishes when it registers a report producer: enough
/// for an admin surface to offer the report and build a valid
/// subscription against it, and nothing about how it is produced.
///
/// The resolve function lives with the registry in the server tier —
/// this descriptor is the half that crosses the wire.
type ReportProducerDescriptor = {
    Key: ReportProducerKey
    /// Human-readable name shown in a subscription form.
    DisplayName: string
    /// Optional one-line description of what the report contains.
    Description: string option
    Parameters: ReportParameterSchema list
    /// Formats this producer can be rendered to. A subscription naming
    /// a format outside this list is refused at create/update; an empty
    /// list means the producer declares no restriction and any format
    /// the renderer registry serves is permitted.
    Formats: TemplateFormat list
    /// The section ids of the narrative this producer delivers, in its
    /// order: what a subscription's digest may name. Empty for a producer
    /// that delivers no narrative a digest can be drawn from, over which
    /// every digest is refused.
    Sections: string list
}

/// A further narrative a digest carries in the same email: the latest
/// publication of another registered producer, included only when it has
/// published since the subscription last delivered.
type ReportDigestNarrative = {
    /// The registered producer whose narrative is included. Its edition
    /// (`ReportProducerRun.edition`) decides whether it is new.
    ProducerKey: ReportProducerKey
    /// Set on the email's subject when this narrative is included, before
    /// the subscription's own subject. The first included narrative that
    /// sets one wins.
    SubjectPrefix: string option
}

/// What a subscription's email carries beside the link to its report: the
/// named sections of the narrative it delivers, as plain text and HTML, cut
/// at an element boundary to `MaxCharacters`. Every figure in it is checked
/// at the email disclosure surface first. A subscription with no digest
/// sends the pointer email alone.
type ReportDigest = {
    /// Section ids of the producer's narrative, in the order they appear in
    /// the email. Each is one the producer declares
    /// (`ReportProducerDescriptor.Sections`).
    Sections: string list
    /// The longest the digest's plain text may be, in characters. A digest
    /// that would be longer ends at the last element that fits and says so.
    MaxCharacters: int
    /// Further narratives the same email carries, each only when new.
    Further: ReportDigestNarrative list
}

/// Outcome of the most recent run, carried on the subscription itself
/// so a management surface answers "is this working?" without a second
/// query against the job store.
///
/// The success case carries the artefact's `IDataObjectStore` key and
/// version rather than its bytes: the run history is browsable through
/// the ordinary versioned-object surface, and a subscription record
/// stays small enough to list a scope's worth of them in one call.
type SubscriptionRunOutcome =
    /// Never dispatched — a freshly created subscription.
    | NeverRun
    /// Rendered, persisted and handed to the sink.
    | RunSucceeded of
        at: DateTimeOffset *
        dataObjectKey: string *
        version: int *
        /// Recipients the address book could resolve an address for.
        /// Fewer than the subscription's recipient list means some
        /// recipients have no address registered at this scope — a
        /// normal condition the address-book contract calls a skip, and
        /// one an operator should still be able to see.
        deliveredTo: int
    /// The run failed. `terminal` distinguishes "the scheduler will try
    /// again" from "this attempt was the last one" — the latter is what
    /// raises the warning notification and the audit event.
    | RunFailed of at: DateTimeOffset * reason: string * terminal: bool
    /// The run had nothing new to deliver, so it rendered, persisted and
    /// sent nothing: the producer reported that the content it would
    /// deliver is the content this subscription last delivered, or that
    /// there is nothing to deliver yet. A skip is a success, not a
    /// failure: it is not retried and announces nothing. `lastDelivered`
    /// is the edition the subscription last delivered (see
    /// `ReportProducerRun.edition`), carried forward so the next run judges
    /// against it; `None` when nothing has been delivered yet.
    | RunSkipped of at: DateTimeOffset * reason: string * lastDelivered: string option

/// The audience a subscription is delivered to instead of named recipients:
/// the reader role a publication's pages name, whose members are read from
/// the directory each time the report is sent. Whoever may read the page is
/// who gets the email, with no list to keep in step and no address stored.
type SubscriptionAudience = {
    /// The reader role, as a `Publication` page's audience names it among
    /// its readers. Resolved at each send to the members of the directory
    /// groups the deployment maps to it, and to the holders of an
    /// in-platform reader grant for it at the subscription's scope.
    Role: string
    /// Users told when a run fails for good — platform users, resolved
    /// through the address book like named recipients. Never the audience:
    /// readers outside the application are not told about its internal
    /// failures. Empty: a failure shows on the job and the audit trail only.
    OperationalRecipientUserIds: string list
}

/// A scheduled report subscription. Persisted per scope under
/// `_platform/report-subscriptions/{scopeId}/`.
type ReportSubscription = {
    Id: SubscriptionId
    /// Owning scope. Stamped server-side from the resolved caller — a
    /// client-supplied value is always overwritten (GP 4).
    ScopeId: string
    /// Label the owner gave this subscription.
    DisplayName: string
    /// The registered producer this subscription renders.
    ProducerKey: ReportProducerKey
    /// Parameter values, keyed by `ReportParameterSchema.Key`. Held as
    /// strings; the producer parses them.
    Parameters: Map<string, string>
    /// Five-field cron expression, validated against the scheduler's
    /// supported subset at create/update.
    Schedule: string
    /// Users the rendered report is delivered to. Addresses are
    /// resolved at delivery time via `INotificationAddressBook`, so no
    /// PII is persisted here. Empty exactly when `Audience` is set.
    RecipientUserIds: string list
    /// Output format. Must be one the producer declares (when it
    /// declares any) and one the renderer registry serves.
    Format: TemplateFormat
    /// Paused subscriptions keep their schedule and their history; the
    /// handler skips them and the scheduler job is disabled.
    Enabled: bool
    LastRun: SubscriptionRunOutcome
    CreatedBy: string
    CreatedAt: DateTimeOffset
    /// What the email carries beside the link. `None`: the pointer email
    /// alone, exactly as a subscription before digests.
    Digest: ReportDigest option
    /// The IANA time zone `Schedule` is read in (`Europe/London`), so a
    /// 07:00 schedule stays 07:00 on that wall clock across a daylight-saving
    /// change. `None` reads it in UTC, as a subscription stored before
    /// zones existed does. A zone the host does not know is refused at
    /// create, update and startup.
    TimeZone: string option
    /// The audience the report is delivered to, read from the directory at
    /// each send, instead of `RecipientUserIds`: a subscription names
    /// exactly one of the two. `None` — as on a subscription stored before
    /// audiences existed — delivers to `RecipientUserIds`.
    Audience: SubscriptionAudience option
}

/// Create/update request. Carries only the fields a caller may choose —
/// `Id`, `ScopeId`, `LastRun`, `CreatedBy` and `CreatedAt` are all
/// server-stamped, so there is no shape in which a client can assert
/// them and be silently ignored.
type NewReportSubscription = {
    DisplayName: string
    ProducerKey: ReportProducerKey
    Parameters: Map<string, string>
    Schedule: string
    RecipientUserIds: string list
    Format: TemplateFormat
    Enabled: bool
    Digest: ReportDigest option
    /// The IANA time zone `Schedule` is read in; `None` for UTC.
    TimeZone: string option
    /// The audience to deliver to instead of `RecipientUserIds`; exactly
    /// one of the two is given.
    Audience: SubscriptionAudience option
}

/// Why a subscription operation was refused. Every case names the thing
/// the caller can act on; none carries a policy internal or another
/// scope's data.
type SubscriptionError =
    /// No subscription with that id at the resolved scope. Also the
    /// answer for an id belonging to a different scope — a caller must
    /// not be able to distinguish "does not exist" from "is not yours"
    /// (GP 4).
    | SubscriptionNotFound of SubscriptionId
    /// No producer is registered under that key.
    | UnknownProducer of ReportProducerKey
    /// The cron expression did not parse against the scheduler's
    /// supported subset. Carries the parser's reason verbatim so an
    /// admin surface can point at the offending field.
    | InvalidSchedule of expression: string * reason: string
    /// A required parameter was not supplied, or a `ChoiceParameter`
    /// value sat outside its declared options.
    | InvalidParameter of key: string * reason: string
    /// The requested format is not one the producer declares.
    | UnsupportedFormat of TemplateFormat * supported: TemplateFormat list
    /// A subscription with neither recipients nor an audience would render
    /// on schedule and deliver to nobody, which is a configuration mistake
    /// rather than a posture.
    | NoRecipients
    /// The caller is not permitted to manage subscriptions at this
    /// scope. See `ReportSubscriptionApiHandler.withManagementGate`.
    | SubscriptionNotAuthorised of reason: string
    /// Persistence failed. Wraps the store's message verbatim.
    | SubscriptionStorageFailure of string
    /// Run-now could not reach the scheduler — either none is composed,
    /// or the job for this subscription is not registered.
    | SchedulerUnavailable of reason: string
    /// The digest names a section the producer's narrative does not
    /// declare. `declared` is what it does declare.
    | DigestSectionUndeclared of section: string * declared: string list
    /// The digest is not one a run can carry: no section, one named twice,
    /// a cap below one character, or a further narrative that is blank,
    /// unregistered or named twice.
    | InvalidDigest of reason: string
    /// The schedule names a time zone this host does not know as an IANA
    /// time zone. `reason` is the scheduler's, naming the zone.
    | UnknownTimeZone of timeZone: string * reason: string
    /// The subscription names recipients AND an audience. It names one:
    /// two lists of who receives a report are two access lists, and the one
    /// beside the audience would drift from it.
    | RecipientsAndAudience
    /// The audience is not one this deployment can read from its directory:
    /// blank, no directory group is mapped to it, or no audience directory is
    /// composed. `reason` says which.
    | UnknownAudience of audience: string * reason: string

module SubscriptionError =
    let toMessage =
        function
        | SubscriptionNotFound id -> $"No subscription '{id}' at this scope"
        | UnknownProducer key -> $"No report producer registered under '{key}'"
        | InvalidSchedule(expr, reason) -> $"Schedule '{expr}' is not a valid cron expression: {reason}"
        | InvalidParameter(key, reason) -> $"Parameter '{key}': {reason}"
        | UnsupportedFormat(format, supported) ->
            let names = supported |> List.map (sprintf "%A") |> String.concat ", "

            let tail =
                if List.isEmpty supported then
                    "the producer declares no formats"
                else
                    $"supported: {names}"

            $"Format %A{format} is not served by this producer ({tail})"
        | NoRecipients -> "A subscription needs at least one recipient or an audience"
        | SubscriptionNotAuthorised reason -> reason
        | SubscriptionStorageFailure e -> $"Subscription storage failed: {e}"
        | SchedulerUnavailable reason -> $"Scheduler unavailable: {reason}"
        | DigestSectionUndeclared(section, declared) ->
            let names =
                if List.isEmpty declared then
                    "it declares none"
                else
                    declared
                    |> List.map (sprintf "'%s'")
                    |> String.concat ", "
                    |> sprintf "its sections are %s"

            $"The digest names section '{section}', which the producer's narrative does not declare ({names})"
        | InvalidDigest reason -> $"Digest: {reason}"
        | UnknownTimeZone(_, reason) -> $"Schedule: {reason}"
        | RecipientsAndAudience ->
            "A subscription names either recipients or an audience, never both: the audience is who may read the report"
        | UnknownAudience(audience, reason) -> $"Audience '{audience}': {reason}"

module ReportSubscription =

    /// Blob prefix a scope's subscriptions live under. Named here rather
    /// than in the store so a deployment auditing `_platform/` can find
    /// the layout from the shared types.
    [<Literal>]
    let StorePrefix = "report-subscriptions"

    /// Handler name the subscription job registers under. A single
    /// constant because the compose that registers the handler and the
    /// API handler that schedules against it must not be able to drift.
    [<Literal>]
    let JobHandlerName = "_platform.reporting.subscription"

    /// `IDataObjectStore` object id a subscription's run artefacts are
    /// versioned under. Every run appends a version, so the run history
    /// IS the object's version chain.
    let artefactObjectId (id: SubscriptionId) = $"{StorePrefix}/{id}"

    /// `IDataObjectStore` data-type tag for a run artefact.
    [<Literal>]
    let ArtefactDataType = "report-subscription-run"

    /// Validate supplied parameters against a producer's declared
    /// schema. Returns the first offending key — a management surface
    /// re-validates as the user types, so enumerating every failure
    /// buys nothing the caller uses.
    let validateParameters
        (schema: ReportParameterSchema list)
        (supplied: Map<string, string>)
        : Result<unit, SubscriptionError> =
        schema
        |> List.tryPick (fun p ->
            // An absent key and an empty value are the same condition:
            // a form posts "" for a field the user left alone, and a
            // required parameter satisfied by "" would fail later, at
            // the producer, where the caller is no longer present.
            let supplied =
                match supplied.TryFind p.Key with
                | Some value when not (String.IsNullOrWhiteSpace value) -> Some value
                | _ -> None

            match supplied, p.Required with
            | None, true -> Some(InvalidParameter(p.Key, "required, but no value was supplied"))
            | None, false -> None
            | Some value, _ ->
                match p.Kind with
                | ChoiceParameter options when not (List.contains value options) ->
                    let rendered = String.concat ", " options
                    Some(InvalidParameter(p.Key, $"'{value}' is not one of: {rendered}"))
                | _ -> None)
        |> function
            | Some error -> Error error
            | None -> Ok()

    /// Validate a requested format against a producer's declaration. An
    /// empty declaration is "no restriction", not "nothing permitted" —
    /// a producer that does not care which format it renders to should
    /// not have to enumerate the DU.
    let validateFormat (declared: TemplateFormat list) (requested: TemplateFormat) : Result<unit, SubscriptionError> =
        if List.isEmpty declared || List.contains requested declared then
            Ok()
        else
            Error(UnsupportedFormat(requested, declared))

    /// Validate a digest against the sections the producer's narrative
    /// declares (`declared`) and the producers the deployment registers
    /// (`registered`). `None` — no digest — is always valid. The first
    /// fault is returned, as `validateParameters` returns its first.
    let validateDigest
        (declared: string list)
        (registered: ReportProducerKey -> bool)
        (digest: ReportDigest option)
        : Result<unit, SubscriptionError> =
        let repeated (names: string list) =
            names |> List.countBy id |> List.tryFind (fun (_, n) -> n > 1) |> Option.map fst

        match digest with
        | None -> Ok()
        | Some digest ->
            // A digest read from a record that predates a member holds null
            // there; it is refused, never read as empty.
            let sections = if isNull (box digest.Sections) then [] else digest.Sections
            let further = if isNull (box digest.Further) then [] else digest.Further
            let furtherKeys = further |> List.map _.ProducerKey

            if List.isEmpty sections then
                Error(InvalidDigest "it names no section")
            elif digest.MaxCharacters < 1 then
                Error(InvalidDigest $"its cap of {digest.MaxCharacters} characters admits no text")
            else
                match
                    sections |> List.tryFind (fun s -> not (List.contains s declared)),
                    repeated sections,
                    furtherKeys
                    |> List.tryFind (fun key -> String.IsNullOrWhiteSpace key || not (registered key)),
                    repeated furtherKeys
                with
                | Some section, _, _, _ -> Error(DigestSectionUndeclared(section, declared))
                | None, Some section, _, _ -> Error(InvalidDigest $"it names section '{section}' more than once")
                | None, None, Some key, _ ->
                    Error(InvalidDigest $"it names further narrative '{key}', and no producer is registered under it")
                | None, None, None, Some key ->
                    Error(InvalidDigest $"it names further narrative '{key}' more than once")
                | None, None, None, None ->
                    match
                        further
                        |> List.tryPick (fun n ->
                            n.SubjectPrefix
                            |> Option.filter String.IsNullOrWhiteSpace
                            |> Option.map (fun _ -> n.ProducerKey))
                    with
                    | Some key -> Error(InvalidDigest $"further narrative '{key}' sets a blank subject prefix")
                    | None -> Ok()
// ─── Standing subscriptions, declared in composition ─────────────────
//
// A `ReportSubscription` is runtime data: a request creates it, and its
// job carries the scope that request resolved. That
// leaves no way to say, in a deployment's own composition, "this report
// runs every Monday for the trading team" — someone had to sign in and
// create it by hand, per scope, after every fresh deployment.
//
// A standing subscription is that sentence as data. It names a PRINCIPAL,
// never a scope: the deployment declares the principal (an identity its
// scope resolver accepts, as it would accept a signed-in request's), and
// the server tier resolves that principal through the deployment's own
// resolver at startup and schedules the job under the resolution. No
// field here is a scope id, so no declaration can name a shard its
// principal does not resolve to.
//
// The seeding is idempotent: a declaration's row is keyed on its `Key`,
// so a re-deploy updates the row it seeded before, and a declaration
// removed from the composition retires its row. Request-created
// subscriptions are never touched — their ids are minted server-side and
// can never carry the standing prefix.

/// A principal a deployment declares for standing subscriptions to run as.
/// This is `ToolUp.Platform.DeclaredPrincipal` — the one
/// declared-principal shape every kind of declared work runs as — under its
/// earlier name: same fields, same construction, same resolution.
[<Obsolete("Use ToolUp.Platform.DeclaredPrincipal (ToolUp.Platform.Core), the same record under its shared name. See docs/migrations/1029-one-declared-principal-shape.md. StandingSubscriptionPrincipal will be removed in a future major.")>]
type StandingSubscriptionPrincipal = ToolUp.Platform.DeclaredPrincipal

/// A report subscription a deployment declares in its composition rather
/// than creates on a request: run producer `ProducerKey` on `Schedule`, as
/// principal `Principal`, and deliver to `RecipientUserIds`.
type StandingReportSubscription = {
    /// Stable identity across deployments: re-deploying the same key
    /// updates the row it seeded, never adds one. Letters, digits, `.`,
    /// `-` and `_` only.
    Key: string
    /// Label the subscription is listed and delivered under.
    DisplayName: string
    /// The registered producer the subscription renders.
    ProducerKey: ReportProducerKey
    /// The template the producer renders. It must exist at the scope the
    /// principal resolves to, or startup is refused; seeding it there is
    /// the deployment's job.
    TemplateId: TemplateId
    /// The producer's parameter bindings, validated against its declared
    /// schema at startup.
    Parameters: Map<string, string>
    /// Five-field cron expression — the cadence.
    Schedule: string
    /// `DeclaredPrincipal.Name` of the principal the
    /// subscription runs as.
    Principal: string
    /// Users the rendered report is delivered to.
    RecipientUserIds: string list
    /// Output format.
    Format: TemplateFormat
    /// What the email carries beside the link; `None` for the pointer
    /// email alone.
    Digest: ReportDigest option
    /// The IANA time zone `Schedule` is read in; `None` for UTC. A
    /// zone the host does not know refuses startup.
    TimeZone: string option
    /// The audience to deliver to instead of `RecipientUserIds`; exactly
    /// one of the two is declared, and an audience the deployment cannot
    /// resolve refuses startup.
    Audience: SubscriptionAudience option
}

module StandingReportSubscription =

    /// The prefix a standing subscription's id carries. A request-created
    /// subscription's id is a server-minted GUID in "N" form — hex digits
    /// only — so it can never carry this prefix.
    [<Literal>]
    let IdPrefix = "standing."

    /// The subscription id a declaration's row is stored under — a pure
    /// function of its key, which is what makes seeding idempotent.
    let subscriptionId (key: string) : SubscriptionId = IdPrefix + key

    /// `true` for an id seeded from a declaration.
    let isStanding (id: SubscriptionId) : bool =
        not (isNull id) && id.StartsWith(IdPrefix, StringComparison.Ordinal)

    /// `Ok` when `key` is a usable declaration key: non-empty, and only
    /// letters, digits, `.`, `-` and `_` — it becomes part of a storage
    /// path and a job's idempotency key.
    let validateKey (key: string) : Result<unit, string> =
        if String.IsNullOrWhiteSpace key then
            Error "a standing subscription needs a non-empty key"
        elif
            key
            |> Seq.forall (fun c -> Char.IsLetterOrDigit c || c = '.' || c = '-' || c = '_')
        then
            Ok()
        else
            Error $"standing subscription key '{key}' may hold only letters, digits, '.', '-' and '_'"

    /// The create/update request a declaration seeds its row with. A
    /// standing subscription is declared enabled; pausing one is an
    /// operator's act through the management surface.
    let toRequest (declaration: StandingReportSubscription) : NewReportSubscription = {
        DisplayName = declaration.DisplayName
        ProducerKey = declaration.ProducerKey
        Parameters = declaration.Parameters
        Schedule = declaration.Schedule
        RecipientUserIds = declaration.RecipientUserIds
        Format = declaration.Format
        Enabled = true
        Digest = declaration.Digest
        TimeZone = declaration.TimeZone
        Audience = declaration.Audience
    }