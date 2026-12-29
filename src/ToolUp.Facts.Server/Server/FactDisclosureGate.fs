// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

namespace ToolUp.Facts

open Fuaran.Facts
open ToolUp.Facts
open System
open System.Text.Json
open System.Threading.Tasks
open Microsoft.AspNetCore.Http
open ToolUp.Remoting.Json.SystemTextJson
open ToolUp.Platform
open ToolUp.Platform.VectorKnowledgeTypes
open ToolUp.Platform.Scope
open ToolUp.Platform.Compose

// ─── FactDisclosureGate ────────────────
//
// The one `IFactDisclosureGate` implementation — every egress choke point
// (retrieval, tool results, narrative publication, export, webhook)
// consults this gate, and the gate applies the one `DisclosureEgress`
// predicate, so enforcement is never re-implemented per surface. Scope
// isolation is structural (GP 4): fact lookup goes through the scope-
// filtered `IFactStore.Get`, so an id from another scope is unresolvable —
// and an unresolvable id is *denied*, never disclosed. Disclosure
// therefore never widens scope, and scope never overrides a deny.
//
// **Taint propagation.** When a `DisclosureTaintConfig` is
// composed, the gate layers a derivation-walk verdict on top of the Phase
// 525 predicate: a fact whose derivation includes a
// `Restricted(TaintPropagating)` input is denied even when its own
// disclosure permits egress, *unless* the path crosses a declared
// declassification routine. Each declassification-crossing on a disclosed
// fact is audited (GP 6). An **empty** config (the default) skips the walk
// entirely — the gate is byte-for-byte the base gate (GP 11 / GP 13).
//
// **The four stages and the index.** Each fact is decided by four pure
// stages (`DisclosureStages`): `viewer` (its own classification, for the
// viewer when that facet is composed), `purpose`, `taint` (a walk of the
// scope's disclosure-taint index, never the scope's facts) and `budget`.
// `FactDisclosureGate.Read` composes them into one `GroundedRead` per fact,
// `Check` is its verdict projection, and the audit rows are written in one
// step after the composition. The writes maintain the index
// (`DisclosureTaintIndex.deltaOf`); the gate reads the part of it a check
// can reach through `IDisclosureTaintAncestrySource`, the whole of it through
// `IDisclosureTaintIndexSource` where that is not offered or not answered,
// and lists the scope only for a store that offers neither.
//
// **An inert config skips the walk too.** A config whose
// policies are all `Plain`, declare no contributor scope, and that registers
// no declassifier (`DisclosureTaintConfig.isTaintInert`) is composed for its
// per-surface stance alone; its walk can seed no taint (only a
// `TaintPropagating` source does), record no crossing (a routine records one
// only when it clears taint) and name no contributor. So the check reads no
// index and decides as an empty walk would. **The audit shape is decided
// field by field and does not move:** with a walked outcome the rows carried
// `ContributorScopes` = the walked lineage's (empty: no scoped policy) and
// `UnsatisfiedScopes` = [] and no `FactDisclosureDeclassified` row; without
// one they carry the fact's own registered scope (empty: none is declared)
// and []. Equal by construction, and pinned by comparing verdicts and audit
// rows with and without the skip over the taint, multi-party, budget and
// egress corpora (`DisclosureTaintTests`).
//
// **Multi-party conjunction.** When policies declare a
// contributor scope, the taint verdict becomes a conjunction over the
// contributing parties: the derivation path must satisfy EVERY one, and a
// declassification routine clears only the parties that accepted it. One
// party's consent therefore never launders another's data. Fail-closed —
// absent or unevaluable acceptance denies — and inert when no policy
// declares a scope, so a single-party deployment is byte-for-byte the
// taint gate. The contributor scope is resolved from the composed
// policy vocabulary keyed by the ref the STORED fact carries; no party
// identity is ever read from the caller.
//
// **Declassification budgets.** A declassification routine
// that is safe to cross once is a routine a counterparty may cross a
// thousand times, and the walk above cannot notice: every crossing was
// permitted. When a `DeclassificationBudgetConfig` is composed the gate
// therefore RESERVES each budgeted crossing's charge before finalising
// the verdict and SETTLES it after, per contributing party, through the
// budget ledger seam. An exhausted ceiling denies with the same typed,
// audited refusal shape a policy denial takes (GP 6) — never a silent
// allow, and never a quantity on the wire. No config composed ⇒ the whole
// path is one option match and behaviour is byte-for-byte pre-675
// (GP 11 / GP 13). The honesty framing — accounting bounds *questions
// asked*; only a noise-drawing routine earns a DP claim; basic sequential
// composition; collusion out of scope — is stated in full in
// `DeclassificationBudget.fs`, which is also where the registration-time
// refusal of an epsilon charge on a deterministic routine lives.
//
// **Audit (GP 6).** Every deny writes a `FactDisclosureDenied` event
// (surface, fact id, metric, policy ref, principal — never the value); a
// declassification-cleared disclosure writes a `FactDisclosureDeclassified`
// event per crossing; and a disclosure carrying a
// contributing party's data writes a `FactDisclosureAccessed` event. All
// three carry the contributor scopes involved, so the per-party
// projection (plan D4) is derivable from this one stream. They ride the
// reserved `_facts` source module, joining the assert / supersession trail
// in one queryable record. Emission is best-effort: an audit-write failure
// never flips the verdict.
//
// GP 12: stateless between calls; identity by value; async at the
// boundary; scope is the shard key.

/// The ambient claimed-purpose carrier. A request states the
/// purpose it claims — typically resolved by the composition's handler
/// from a header / tool argument — and the gate reads it at evaluation
/// time. Ambient per GP 7 (request context rides the async chain), so
/// the `IFactDisclosureGate` seam's signature stays unchanged and every
/// existing choke point is purpose-checked without edits. With a
/// declared taxonomy, an unclaimed purpose refuses at every
/// purpose-bound surface (default-deny-by-shape); without one the
/// carrier is inert data nothing reads.
module FactPurposeContext =

    let private claimed = System.Threading.AsyncLocal<string option>()

    /// The purpose the current async chain claims, if any.
    let current () : string option =
        match claimed.Value with
        | Some p -> Some p
        | _ -> None

    /// Claim a purpose for the current async chain (flows into child
    /// asyncs, never into siblings or parents).
    let claim (purpose: string) : unit = claimed.Value <- Some purpose

    /// Clear the current chain's claim.
    let clear () : unit = claimed.Value <- None

// ─── The viewer a disclosure decision is made for ─────────
//
// The gate decides a `Restricted` fact for a VIEWER once team output
// visibility is composed. Who the viewer is comes from the request's
// platform-resolved access context through the ambient
// `RequestViewerContext` — established by the middleware below for an HTTP
// request, and by a background worker for a turn it runs on a user's
// behalf — never from an argument the calling door passes. A check with no
// established viewer (a job or a webhook over a carried scope) evaluates as
// the least-privileged viewer, and so does a door whose output reaches an
// audience wider than the requester.

/// Establishes the ambient request viewer for an HTTP request.
module FactViewerContext =

    // The request's viewer, read lazily off the items scope resolution
    // stamps (this middleware runs before it), and snapshotted when the
    // request ends, so work the request started that outlives it still
    // reads the same viewer — and never reads a recycled context.
    type private ViewerCell(ctx: HttpContext) =
        let sync = obj ()
        let mutable live = ctx
        let mutable snapshot: RequestViewer option = None
        let mutable closed = false

        member _.Read() : RequestViewer option =
            lock sync (fun () ->
                match snapshot with
                | Some _ -> snapshot
                | None when not closed ->
                    let viewer = RequestViewer.ofItems live.Items

                    if viewer.IsSome then
                        snapshot <- viewer

                    viewer
                | None -> None)

        member _.Close() =
            lock sync (fun () ->
                if not closed then
                    if snapshot.IsNone then
                        snapshot <- RequestViewer.ofItems live.Items

                    closed <- true
                    live <- null)

    /// The middleware body: establish the request's viewer for everything
    /// the request runs. Registered by `FactsComposeOptions.TeamOutputVisibility`
    /// ahead of scope resolution, which is why the viewer is read lazily.
    let middleware (ctx: HttpContext) (next: Func<Task>) : Task = task {
        let cell = ViewerCell ctx
        use _ = RequestViewerContext.establish cell.Read

        try
            do! next.Invoke()
        finally
            cell.Close()
    }

/// The lookups the gate resolves a viewer through. The viewer's
/// IDENTITY is never among them — that is the ambient request viewer — only
/// facts about teams: a team's output level, a member's role, and whether a
/// scope id names a team at all.
type DisclosureViewerSources = {
    /// The output level in force for a team: its own choice, else the
    /// deployment default. `Error` when it cannot be read — every
    /// `Restricted` fact is then denied.
    OutputVisibility: string -> Async<Result<TeamVisibilityLevel, string>>
    /// A user's role in a team (`teamId`, then `userId`); `None` when not a
    /// member.
    TeamRole: string -> string -> Async<TeamRole option>
    /// Whether a scope id names a team — consulted only for a string-keyed
    /// check whose scope the requester's own active team does not explain.
    IsTeam: string -> Async<bool>
}

/// The gate's viewer-aware facet, armed by
/// `FactsComposeOptions.TeamOutputVisibility`.
type ViewerAwareDisclosure = {
    /// The viewer-aware resolver. `None` uses the shipped rule over the
    /// gate's own resolver:
    /// `ViewerAwareDisclosurePolicyResolver.withTeamOutputVisibility`.
    Resolver: ViewerAwareDisclosurePolicyResolver option
    /// Where team facts are read.
    Sources: DisclosureViewerSources
}

/// Viewer resolution for the gate.
module ViewerAwareDisclosure =

    /// The policy ref a `Restricted` fact is denied under when the team's
    /// output level cannot be read (fail closed).
    [<Literal>]
    let UnreadableRef = "team-output-visibility-unreadable"

    /// Whether a surface's audience is the requester. Retrieval, tool
    /// results, exports and browsing reach the person asking, so they are
    /// decided for that person. Publishing a narrative, a webhook, a peer
    /// answer, a team publication and an email reach an audience wider than
    /// the requester, so they are decided for the least-privileged viewer —
    /// publishing is never a way to widen who sees restricted output.
    let audienceIsRequester (surface: FactEgressSurface) : bool =
        match surface with
        | FactRetrieval
        | FactToolResult
        | FactExport
        | FactBrowse -> true
        | FactNarrativePublication
        | FactWebhook
        | FactPeerEgress
        | FactTeamPublication
        | FactEmail -> false

    /// The team a checked scope belongs to. `scopeTeam` is what the scope's
    /// own resolution says (`Some` for a `ResolvedScope`); a string-keyed
    /// check falls back to the requester's active team, then to the team
    /// store.
    let private teamOf
        (sources: DisclosureViewerSources)
        (requester: RequestViewer option)
        (scopeId: string)
        (scopeTeam: string option option)
        : Async<string option> =
        match scopeTeam with
        | Some team -> async.Return team
        | None ->
            match requester with
            | Some viewer when viewer.ActiveTeamId = Some(TeamId scopeId) -> async.Return(Some scopeId)
            | _ -> async {
                let! isTeam = sources.IsTeam scopeId
                return if isTeam then Some scopeId else None
              }

    /// The viewer a check is decided for. Outside a team scope no team
    /// level applies (`TeamVisible`). Under `TeamVisible` no role is looked
    /// up — the level admits every viewer, so a team that has chosen
    /// nothing costs one level read and is decided exactly as before. Under
    /// a narrower level the requester's role is read from the team store;
    /// with no requester, or at a wider-audience surface, the check is
    /// decided for the least-privileged viewer.
    let resolveViewer
        (sources: DisclosureViewerSources)
        (requester: RequestViewer option)
        (scopeId: string)
        (scopeTeam: string option option)
        (surface: FactEgressSurface)
        : Async<Result<DisclosureViewer, string>> =
        async {
            let requester = if audienceIsRequester surface then requester else None

            match! teamOf sources requester scopeId scopeTeam with
            | None ->
                return
                    Ok {
                        DisclosureViewer.leastPrivileged TeamVisible with
                            IsPlatformAdmin = requester |> Option.exists _.IsPlatformAdmin
                    }
            | Some team ->
                match! sources.OutputVisibility team with
                | Error message -> return Error message
                | Ok TeamVisible -> return Ok(DisclosureViewer.leastPrivileged TeamVisible)
                | Ok level ->
                    match requester with
                    | None -> return Ok(DisclosureViewer.leastPrivileged level)
                    | Some viewer ->
                        let! role = sources.TeamRole team viewer.UserId.Value

                        return
                            Ok {
                                TeamRole = role
                                IsPlatformAdmin = viewer.IsPlatformAdmin
                                OutputVisibility = level
                            }
        }

/// How many of a check's facts the gate reads and decides at once. A
/// check over N facts used to start N reads together, so one large batch
/// fanned out without limit against the store; the gate now holds at most
/// `MaxConcurrentReads` in flight. Composed with
/// `FactsComposeOptions.DisclosureFanOut`; absent, the gate runs at
/// `DisclosureFanOut.DefaultMaxConcurrentReads`.
type DisclosureFanOut = {
    /// The bound, at least 1.
    MaxConcurrentReads: int
}

/// The fan-out default.
module DisclosureFanOut =

    /// Sixteen reads in flight per check: enough to keep a blob store busy,
    /// small enough that one batch cannot monopolise it.
    [<Literal>]
    let DefaultMaxConcurrentReads = 16

    /// The default bound.
    let defaults = {
        MaxConcurrentReads = DefaultMaxConcurrentReads
    }

/// The disclosure gate's IN-PROCESS entry for facts the caller
/// has already read, so a door that reads before it judges does not pay for
/// every fact twice (the id form re-reads each id from the store).
///
/// **What the caller vouches for.** Every fact in `held` was read from this
/// scope's fact store, through `scope`, during this request. The gate cannot
/// verify that: a fact's `Disclosure` is not covered by its content address,
/// so a fact handed in is judged on the classification it carries. That is
/// why this is a Facts-tier entry for in-process callers only — never on a
/// remoting, peer or webhook path, where the facts would come from outside
/// the store and the id form is the only sound one.
///
/// **Semantics.** Exactly the id form's over `factIds` — the same verdicts,
/// the same audit rows, the same taint, viewer, purpose and budget facets —
/// with each id resolved from `held` instead of the store. An id with no
/// fact in `held` is denied `unknown-fact`, exactly as the id form denies an
/// id the scope does not hold: a door whose read found nothing hands the id
/// with nothing beside it. A held fact whose id is not in `factIds` is not
/// judged. Under a taint configuration the scope's disclosure-taint index is
/// read as the id form reads it.
///
/// Composed by `FactsCompose.withOptions` as the held form of the composed
/// `IFactDisclosureGate` (`FactDisclosureGate.held`); deliberately not a
/// member of `IFactDisclosureGate`, which sits below the `Fact` type.
type IHeldFactDisclosureGate =
    /// The verdict per id in `factIds`, each resolved from `held` (the facts
    /// the caller read from `scope`'s store in this request), audited as the
    /// id form audits it.
    abstract CheckHeld:
        scope: ResolvedScope * principal: string * surface: FactEgressSurface * factIds: string list * held: Fact list ->
            Async<Map<string, FactDisclosureVerdict>>

/// What the disclosure gate reads of a fact it judges: its id,
/// its metric (for the audit row), its classification, and how what it was
/// derived from is found. Every facet beyond that is decided at check level.
type HeldFactRow = {
    /// The fact's content-addressed id.
    FactId: string
    /// The fact's metric id, as the audit rows name it.
    Metric: string
    /// The fact's own classification.
    Disclosure: Disclosure
    /// How a gate that walks taint finds what the fact was derived from. A
    /// fact its store holds is found by its id whatever this says; a figure
    /// the store answered with and holds no fact for is found only through it.
    Derivation: FigureDerivation
}

/// Construction for `HeldFactRow`.
module HeldFactRow =

    /// The row a held fact is judged by.
    let ofFact (fact: Fact) : HeldFactRow = {
        FactId = fact.FactId
        Metric = fact.Metric.Value
        Disclosure = fact.Disclosure
        Derivation = FigureDerivation.Fact fact
    }

    let private placed (metric: string) (factId: string) (disclosure: string) (place: FigurePlace) =
        Disclosure.tryParse disclosure
        |> Option.map (fun disclosure -> {
            FactId = factId
            Metric = metric
            Disclosure = disclosure
            Derivation = FigureDerivation.Place place
        })

    /// The row a head of `metric` read as a surface row is judged by; `None`
    /// where its classification does not parse, and the head is then denied as
    /// an id the caller holds no row for.
    let ofSurfaceRow (metric: string) (row: FactSurfaceRow) : HeldFactRow option =
        placed metric row.Member.FactId row.Disclosure {
            Subject = row.Member.Subject
            PeriodFrom = row.Member.PeriodFrom
            PeriodTo = row.Member.PeriodTo
        }

    /// The row a head summed into `bucket` of `metric` is judged by; `None` as
    /// `ofSurfaceRow` answers it.
    let ofContributor (metric: string) (bucket: FactBucketRow) (contributor: FactBucketContributor) =
        placed metric contributor.FactId contributor.Disclosure {
            Subject = bucket.Subject
            PeriodFrom = bucket.PeriodFrom
            PeriodTo = bucket.PeriodTo
        }

/// The disclosure gate's IN-PROCESS entry for heads the caller
/// read as rows (a fact store's own projection of its current heads, such as
/// the metric surface) rather than as whole facts, so a door that answers
/// from rows is judged without reading a fact at all.
///
/// **What the caller vouches for** — the held form's rule, unchanged: every
/// row in `held` was read from this scope's fact store, through `scope`,
/// during this request, and carries the classification of the fact it
/// projects. In-process callers only; never a remoting, peer or webhook path.
///
/// **Semantics.** Exactly the held form's, and so the id form's, over
/// `factIds`: the same verdicts and the same audit rows under the base,
/// viewer-aware, purpose, taint and budget configurations, because the gate's
/// decision procedure reads of each fact only what a `HeldFactRow` holds. An
/// id with no row in `held` is denied `unknown-fact`; a row whose id is not
/// named is not judged.
///
/// **Under a taint configuration the row form still decides.** The taint
/// stage walks the disclosure-taint index, which the gate reads from the store
/// in every form, and reaches the judged fact by id. So a row-form check under
/// taint costs one index read, as the held form does, and no read per row, and
/// nothing at all under a config that cannot taint
/// (`DisclosureTaintConfig.isTaintInert`). A store that answers with figures it
/// holds no fact for finds each where its row says it is (`Derivation`), which
/// costs that store the read of the rows again; a figure nobody can say the
/// derivation of is withheld (`DisclosureStages.UnknownDerivationRef`).
///
/// Composed as part of the platform gate (`FactDisclosureGate`); a door takes
/// it from its held gate by capability, and a held gate that does not offer it
/// is asked in its held form instead — a decorator is never bypassed.
type IHeldFactRowDisclosureGate =
    /// The verdict per id in `factIds`, each judged from its row in `held`,
    /// audited as the id form audits it.
    abstract CheckHeldRows:
        scope: ResolvedScope *
        principal: string *
        surface: FactEgressSurface *
        factIds: string list *
        held: HeldFactRow list ->
            Async<Map<string, FactDisclosureVerdict>>

/// The disclosure gate's verdict on a grouped read by classification as a
/// whole (`IFactClassDisclosureGate`).
[<RequireQualifiedAccess>]
type FactClassVerdict =
    /// Every head of every class would be disclosed, with no audit row owed
    /// for any of them: the grouped result may be served as it stands.
    | Admitted
    /// The read must be judged head by head; `reason` names why, phrased to
    /// follow "because".
    | RowsNeeded of reason: string

/// The disclosure gate's IN-PROCESS entry for a read the caller answered with
/// a fact store's grouped read by classification (`IFactBucketClassRead`):
/// sums, and beside them one row per metric and classification, with no head
/// read. The gate judges the read as a whole, because only it holds every
/// facet that bears on whether a head's verdict follows from its
/// classification alone.
///
/// **What the caller vouches for** — the row form's rule: every group was read
/// from this scope's fact store, through `scope`, during this request, and
/// each class names the classification of every head it counts. In-process
/// callers only; never a remoting, peer or webhook path. The buckets are not
/// read.
///
/// **The law.** `Admitted` only where judging every head the classes count
/// would disclose each of them and write no audit row; otherwise `RowsNeeded`,
/// and the caller judges the heads (`IHeldFactRowDisclosureGate` or the held
/// form), where every facet decides as it always does. A gate never admits
/// what the head-by-head judgement would refuse.
///
/// **What it writes.** Nothing to the audit stream, either way: an admitted
/// read is one whose heads would each write no row, and a read the gate sends
/// to the heads is audited there, head by head, once. A declassification
/// budget is never charged by this entry: a gate that composes one sends the
/// read to the heads, where each crossing is charged.
///
/// Composed as part of the platform gate (`FactDisclosureGate`); a door takes
/// it by capability, and a gate that does not offer it is judged head by head
/// — a decorator is never bypassed.
type IFactClassDisclosureGate =
    /// The verdict on serving `groups` (each metric's classes, as the store
    /// returned them) at `surface` without judging their heads.
    abstract JudgeClasses:
        scope: ResolvedScope * principal: string * surface: FactEgressSurface * groups: FactBucketClassGroup list ->
            Async<FactClassVerdict>

/// What a gate says of the budget it charges, for a door choosing between one
/// call and several over the same facts: a declassification budget is charged
/// once per fact in each call, so the two spend differently. A gate that does
/// not offer it has said nothing, and may charge one.
type internal IBudgetedDisclosureGate =
    /// Whether the gate composes a declassification budget.
    abstract ChargesBudget: bool

/// What the disclosure gate decided about one fact, and what it decided it
/// from: the value every door's verdict is a projection of. A number reaches
/// an answer only through a read whose `Verdict` is `FactDisclosable`.
type GroundedRead = {
    /// The fact's content-addressed id, as the caller named it.
    FactId: string
    /// The fact's metric id, as the audit rows name it; empty for an id the
    /// scope does not hold.
    Metric: string
    /// The verdict: the fact's own classification at the surface, then the
    /// purpose, taint and budget stages in that order.
    Verdict: FactDisclosureVerdict
    /// The taint stage's walk of the fact's derivation, when one ran (a
    /// config that can taint, a fact its own classification discloses, a
    /// check its purpose did not refuse).
    Taint: TaintOutcome option
    /// The contributing parties whose data the fact carries: the walked
    /// lineage's, or the fact's own registered policy's when no walk ran.
    ContributorScopes: string list
}

/// Projections of the gate's reads.
module GroundedRead =

    /// The verdict per fact id: what `IFactDisclosureGate.Check` answers.
    let verdicts (reads: GroundedRead list) : Map<string, FactDisclosureVerdict> =
        reads |> List.map (fun r -> r.FactId, r.Verdict) |> Map.ofList

/// What every audit row of one check shares.
type DisclosureAuditContext = {
    /// The egress surface the check judged for.
    Surface: FactEgressSurface
    /// The principal the check judged for.
    Principal: string
    /// The claimed purpose, or empty when no purpose taxonomy is declared.
    Purpose: string
    /// The purpose taxonomy's version, or empty.
    TaxonomyVersion: string
}

/// One audit row the disclosure gate writes under the reserved `_facts`
/// source module.
[<RequireQualifiedAccess>]
type DisclosureAuditRow =
    /// A denied fact.
    | Denied of FactDisclosureDeniedEvent
    /// One declassification crossing on a disclosed fact's derivation.
    | Declassified of FactDisclosureDeclassifiedEvent
    /// A disclosed fact carrying a contributing party's data.
    | Accessed of FactDisclosureAccessedEvent

/// An input of a figure the server derives from facts without storing it (a
/// forecast) whose restriction the figure would inherit, admitted because the
/// declared declassification routine for the figure's operation clears every
/// policy a figure derived from it would inherit. Names the input and the
/// policies, never its value.
type DeclassifiedInput = {
    /// The input's fact id.
    FactId: string
    /// The input's metric id; empty for an id the scope does not hold.
    Metric: string
    /// The taint-propagating policies the routine cleared, sorted.
    Policies: string list
    /// The operation id of the routine that cleared them.
    Routine: string
    /// Whether the surface withholds the input itself. `false` for an input
    /// the surface discloses whose policy taints what is derived from it: the
    /// routine cleared only what the figure inherits, and the input's own value
    /// may still be stated at the surface.
    InputWithheld: bool
}

/// Construction and rendering of `DeclassifiedInput`.
[<RequireQualifiedAccess>]
module DeclassifiedInput =

    /// The input as a certificate states it:
    /// `<metric> <fact id> cleared <policy>+<policy> by <routine>`.
    let statement (input: DeclassifiedInput) : string =
        sprintf "%s %s cleared %s by %s" input.Metric input.FactId (String.concat "+" input.Policies) input.Routine

    /// One entry per input over several surfaces' admissions, in first-seen
    /// order, each naming every policy any surface cleared for it, and
    /// withheld when any surface withheld it.
    let merge (inputs: DeclassifiedInput list) : DeclassifiedInput list =
        inputs
        |> List.groupBy _.FactId
        |> List.map (fun (_, entries) -> {
            List.head entries with
                Policies = entries |> List.collect _.Policies |> List.distinct |> List.sort
                InputWithheld = entries |> List.exists _.InputWithheld
        })

/// How the gate judges one input of a figure derived from facts.
[<RequireQualifiedAccess>]
type DerivedInputVerdict =
    /// The surface discloses the input, and a figure derived from it inherits
    /// no restriction.
    | Disclosable
    /// A figure derived from the input would inherit a restriction, and the
    /// declared routine for the figure's operation clears all of it.
    | Declassified of DeclassifiedInput
    /// Nothing clears the input: for an input withheld for the taint it passes
    /// on, the ref the same figure stored as a fact is denied under; for any
    /// other, the ref the disclosure check names for it.
    | Withheld of policyRef: string

/// The disclosure gate's entry for a figure the server derives from facts and
/// never stores (a forecast). Such a figure is decided as a stored fact
/// computed from the same facts by the same operation would be: every input
/// is judged by what the figure would inherit from it, whether or not the
/// surface discloses the input itself. An input that taints the figure is
/// admitted only when a declared declassification routine for the operation
/// clears every policy the figure would inherit from it, and the crossing is
/// then audited and budgeted as a derived fact's disclosure is.
///
/// Only taint can be cleared: an input withheld as `Internal`, under a
/// `Plain` or an unregistered policy, for its purpose, for its viewer or by a
/// budget is withheld exactly as the id form withholds it, and an input the
/// surface discloses that taints nothing is disclosable. A figure refused for
/// a restriction it would inherit is refused as the stored fact is denied:
/// under the same ref, with one denial row. A gate that does not offer this
/// entry cannot say what a figure inherits, so `DerivedFigure.judge` admits no
/// input through it; a decorator serves derived figures only by offering the
/// entry.
type IDerivedFigureDisclosureGate =
    /// Each id in `factIds` judged as an input of a figure derived by
    /// `operationId` at `version` of it, at `surface`, audited as the id form
    /// audits it. Where an input is withheld for the taint it passes on, the
    /// figure's denial is audited too, as the stored fact's is, naming
    /// `DisclosureStages.refusedFigure` in place of a fact id.
    abstract JudgeInputs:
        scope: ResolvedScope *
        principal: string *
        surface: FactEgressSurface *
        operationId: string *
        version: string *
        factIds: string list ->
            Async<Map<string, DerivedInputVerdict>>

    /// The figure `figure` (of metric `metric`), derived by `operationId` at
    /// `version` of it from the admitted `inputs`, released at `surface`: its
    /// crossings reserved
    /// from the declassification budget where one is composed, and a
    /// declassification row per crossing and an access row where a
    /// contributing party's data left, both naming `figure`. The verdict is
    /// `FactNotDisclosable` under the budget's ref when the budget refuses.
    abstract RecordDerived:
        scope: ResolvedScope *
        principal: string *
        surface: FactEgressSurface *
        operationId: string *
        version: string *
        figure: string *
        metric: string *
        inputs: DeclassifiedInput list ->
            Async<FactDisclosureVerdict>

/// The disclosure gate's four stages, each a pure function of what it is
/// given. `FactDisclosureGate` composes them per fact (viewer, purpose,
/// taint, budget), and writes each read's `auditRows` in one step after the
/// composition.
[<RequireQualifiedAccess>]
module DisclosureStages =

    /// Whether the viewer stage needs the resolved viewer for `head`: only
    /// with the viewer-aware facet composed, and only for a `Restricted`
    /// fact.
    let needsViewer (viewerAware: ViewerAwareDisclosurePolicyResolver option) (head: HeldFactRow option) : bool =
        match viewerAware, head with
        | Some _, Some h ->
            match h.Disclosure with
            | Restricted _ -> true
            | Surfaceable
            | Disclosure.Internal -> false
        | _ -> false

    /// The viewer stage: the verdict a fact's own classification earns at
    /// `surface`. An id the scope does not hold is denied `unknown-fact`
    /// (never fail open). With the viewer-aware facet composed a
    /// `Restricted` fact is decided for `viewer`; a viewer that could not be
    /// resolved, or was not, denies as unreadable.
    let viewer
        (resolve: DisclosurePolicyResolver)
        (viewerAware: ViewerAwareDisclosurePolicyResolver option)
        (surface: FactEgressSurface)
        (viewer: Result<DisclosureViewer, string> option)
        (head: HeldFactRow option)
        : FactDisclosureVerdict =
        match head with
        | None -> FactNotDisclosable "unknown-fact"
        | Some h ->
            match viewerAware, h.Disclosure, viewer with
            | Some aware, Restricted _, Some(Ok v) -> DisclosureEgress.evaluateForViewer aware surface v h.Disclosure
            | Some _, Restricted _, _ -> FactNotDisclosable ViewerAwareDisclosure.UnreadableRef
            | _ -> DisclosureEgress.evaluate resolve surface h.Disclosure

    /// The purpose stage: the refusal every fact of a check takes when the
    /// claimed purpose is not one `surface` serves, the allowed set
    /// enumerated. No declared taxonomy refuses nothing.
    let purpose
        (config: DisclosurePurposeConfig option)
        (claim: string option)
        (surface: FactEgressSurface)
        : string option =
        match config with
        | None -> None
        | Some cfg ->
            let allowed = DisclosurePurposeConfig.allowedFor cfg surface

            let allowedText =
                if List.isEmpty allowed then
                    "none"
                else
                    String.concat ", " allowed

            match claim with
            | Some p when List.contains p allowed -> None
            | Some p -> Some(sprintf "purpose-denied:%s (allowed: %s)" p allowedText)
            | None -> Some(sprintf "purpose-unclaimed (allowed: %s)" allowedText)

    /// The ref a figure is withheld under when the gate walks taint and nothing
    /// it can read says what the figure was derived from.
    [<Literal>]
    let UnknownDerivationRef = "unknown-derivation"

    /// The derivation stage, before the walk over `taint`: a fact its own
    /// classification discloses and `taint` holds no node for is withheld,
    /// since the walk would read it as derived from nothing. With nothing read
    /// (a config that cannot taint) the verdict stands.
    let derivation
        (taint: FigureTaint option)
        (factId: string)
        (verdict: FactDisclosureVerdict)
        : FactDisclosureVerdict =
        match verdict, taint with
        | FactDisclosable, Some taint when (FigureTaint.tryNode factId taint).IsNone ->
            FactNotDisclosable UnknownDerivationRef
        | _ -> verdict

    /// The taint stage: a fact its own classification discloses is walked
    /// (`walk`, over the scope's index) and denied when a restriction
    /// survives its derivation, the ref naming the unsatisfied party when
    /// one is scoped. A fact already denied is not walked; without a walk
    /// (a config that cannot taint) the verdict stands.
    let taint
        (walk: (string -> TaintOutcome) option)
        (factId: string)
        (verdict: FactDisclosureVerdict)
        : FactDisclosureVerdict * TaintOutcome option =
        match verdict, walk with
        | FactDisclosable, Some analyze ->
            let outcome = analyze factId

            match outcome.InheritedPolicyRef with
            | Some inheritedRef ->
                let denyRef =
                    if List.isEmpty outcome.UnsatisfiedScopes then
                        inheritedRef
                    else
                        DisclosureContributorScope.unsatisfiedRef outcome.UnsatisfiedScopes

                FactNotDisclosable denyRef, Some outcome
            | None -> FactDisclosable, Some outcome
        | _ -> verdict, None

    /// The crossings the budget stage must reserve before `verdict` stands:
    /// those of a release whose derivation crossed a routine. A fact already
    /// denied disclosed nothing and owes nothing.
    let crossings (verdict: FactDisclosureVerdict) (taint: TaintOutcome option) : TaintCrossing list =
        match verdict, taint with
        | FactDisclosable, Some outcome -> outcome.Crossings
        | _ -> []

    /// The budget stage: the verdict once the ledger has answered the
    /// reservation, if one was asked. A refused routine denies under its
    /// own ref.
    let budget
        (verdict: FactDisclosureVerdict)
        (reservation: DeclassificationBudgetOutcome option)
        : FactDisclosureVerdict =
        match reservation with
        | Some(CrossingsRefused(policyRef, _)) -> FactNotDisclosable policyRef
        | _ -> verdict

    /// The derived-figure stage: `read` judged as an input of a figure
    /// derived by `routine`'s operation at `version` of it (`None`: no routine
    /// is declared for the operation), by what `figureTaint` says a figure
    /// derived from it inherits. Only an input that carries taint or is a
    /// `TaintPropagating` source (one of `policies`, the refs its node
    /// carries) can taint the figure, so only such an input asks the walk; it
    /// is admitted when the routine clears every policy the figure inherits
    /// from it, at that version, through `DisclosureTaintConfig.routineClears`
    /// alone. A routine that does not name the version clears nothing.
    ///
    /// An input the surface discloses and that taints nothing is disclosable.
    /// An input the surface withholds is admitted only when it was withheld by
    /// that taint or by its own `TaintPropagating` policy, and is otherwise
    /// withheld under the read's own ref, so an input withheld as `Internal`,
    /// under a `Plain` or an unregistered policy, for its purpose, for its
    /// viewer or by a budget is refused exactly as before.
    ///
    /// An input withheld for the taint it passes on to the figure, whether the
    /// surface shows it or not, is withheld under `figureRef`: the ref the
    /// figure derived from every input by the operation at `version` is denied
    /// under, as the same figure stored as a fact is. Where that is `None`
    /// (no walk of the figure denies it) the ref is the first policy the
    /// figure keeps from the input, or the read's own ref for an input the
    /// surface withholds.
    let derivedInput
        (config: DisclosureTaintConfig)
        (routine: DeclassificationRoutine option)
        (version: string)
        (policies: string list)
        (figureTaint: unit -> TaintLabel)
        (figureRef: unit -> string option)
        (read: GroundedRead)
        : DerivedInputVerdict =
        let byTaint =
            read.Taint |> Option.exists (fun o -> not (List.isEmpty o.InheritedPolicyRefs))

        let isSource =
            policies |> List.exists (DisclosureTaintConfig.isTaintPropagating config)

        // Withheld for the taint it passes on: under the figure's own ref.
        let inherits (otherwise: unit -> string) =
            DerivedInputVerdict.Withheld(figureRef () |> Option.defaultWith otherwise)

        // The input as the figure inherits it: admitted when the routine
        // clears all of it, else withheld for the taint it passes on.
        let judged (inherited: TaintLabel) (withheldRef: TaintLabel -> string) =
            let clears =
                routine
                |> Option.map (fun r -> DisclosureTaintConfig.routineClears config r (Some version))
                |> Option.defaultValue (fun _ -> false)

            let cleared = TaintLabel.clearedBy clears inherited
            let kept = TaintLabel.narrowsTo clears inherited

            match routine with
            | Some routine when not (List.isEmpty cleared) && TaintLabel.isBottom kept ->
                DerivedInputVerdict.Declassified {
                    FactId = read.FactId
                    Metric = read.Metric
                    Policies = cleared
                    Routine = routine.OperationId
                    InputWithheld = read.Verdict <> FactDisclosable
                }
            | _ -> inherits (fun () -> withheldRef kept)

        match read.Verdict with
        | FactDisclosable when not (byTaint || isSource) -> DerivedInputVerdict.Disclosable
        | FactDisclosable ->
            let inherited = figureTaint ()

            if TaintLabel.isBottom inherited then
                DerivedInputVerdict.Disclosable
            else
                judged inherited (TaintLabel.policyRefs >> List.head)
        | FactNotDisclosable policyRef ->
            let byOwnPolicy =
                List.contains policyRef policies
                && DisclosureTaintConfig.isTaintPropagating config policyRef

            match routine with
            | Some _ when byTaint || byOwnPolicy -> judged (figureTaint ()) (fun _ -> policyRef)
            | None when byTaint || byOwnPolicy -> inherits (fun () -> policyRef)
            | _ -> DerivedInputVerdict.Withheld policyRef

    /// What the denial row of a figure derived by `operationId` at `version`
    /// of it names in place of a fact id, where the gate refuses the figure for
    /// a restriction it would inherit: `derived:<operation>@<version>`. A
    /// refused figure is never computed, so it has no id of its own.
    let refusedFigure (operationId: string) (version: string) : string =
        sprintf "derived:%s@%s" operationId version

    /// The audit rows one read writes: a denial row for a denied fact; for a
    /// disclosed one, a row per declassification crossing on its derivation
    /// and, when a contributing party's data left, one access row.
    let auditRows (context: DisclosureAuditContext) (read: GroundedRead) : DisclosureAuditRow list =
        let surface = FactEgressSurface.toString context.Surface

        match read.Verdict with
        | FactNotDisclosable policyRef -> [
            DisclosureAuditRow.Denied {
                Surface = surface
                FactId = read.FactId
                Metric = read.Metric
                PolicyRef = policyRef
                Principal = context.Principal
                Purpose = context.Purpose
                TaxonomyVersion = context.TaxonomyVersion
                ContributorScopes = read.ContributorScopes
                UnsatisfiedScopes = read.Taint |> Option.map _.UnsatisfiedScopes |> Option.defaultValue []
            }
          ]
        | FactDisclosable -> [
            match read.Taint with
            | Some outcome ->
                for crossing in outcome.Crossings do
                    DisclosureAuditRow.Declassified {
                        Surface = surface
                        FactId = read.FactId
                        DeclassifierFactId = crossing.DeclassifierFactId
                        OperationId = crossing.OperationId
                        OperationVersion = crossing.OperationVersion |> Option.defaultValue ""
                        Rationale = crossing.Rationale
                        Principal = context.Principal
                        Purpose = context.Purpose
                        TaxonomyVersion = context.TaxonomyVersion
                        ContributorScopes = outcome.ContributorScopes
                        AcceptedScopes = crossing.AcceptedScopes
                    }
            | None -> ()

            if not (List.isEmpty read.ContributorScopes) then
                DisclosureAuditRow.Accessed {
                    Surface = surface
                    FactId = read.FactId
                    Metric = read.Metric
                    ContributorScopes = read.ContributorScopes
                    Principal = context.Principal
                    Purpose = context.Purpose
                    TaxonomyVersion = context.TaxonomyVersion
                }
          ]

/// The taint ancestry a check walks while a population is being judged.
module internal JudgedTaintAncestry =

    /// The ancestry of the given facts and inputs in `scope`, read from
    /// `store`; `None` where the store does not offer it or cannot answer it
    /// whole.
    ///
    /// Each member of a population being judged is in the answer, as
    /// `PopulationUnderJudgement.indexed` puts it in the whole index. The store
    /// is asked for every member by id, so that one it holds is judged by the
    /// node it holds, and for what every member was derived from. The members
    /// are bound by the first two arguments, before any read.
    let readFrom (store: IFactStore) (scope: ResolvedScope) =
        let withJudged = PopulationUnderJudgement.indexed scope

        fun (factIds: string list) (inputs: string list) -> async {
            match store with
            | :? IDisclosureTaintAncestrySource as source ->
                let! members = withJudged (async.Return DisclosureTaintIndex.empty)

                let ids = factIds @ (DisclosureTaintIndex.toEntries members |> List.map fst)

                let derivedFrom =
                    inputs
                    @ (DisclosureTaintIndex.toEntries members
                       |> List.collect (fun (_, node) -> node.Inputs))

                match! source.ReadTaintAncestry(scope, List.distinct ids, List.distinct derivedFrom) with
                | None -> return None
                | Some ancestry ->
                    let! judged = withJudged (async.Return ancestry)
                    return Some judged
            | _ -> return None
        }

/// The default `IFactDisclosureGate` over the composed fact store.
/// Construct via `FactDisclosureGate.create`; registered in DI by
/// `FactsCompose.withOptions` alongside the store itself, so the fact
/// tier can never be composed without its egress gate.
type FactDisclosureGate
    private
    (
        store: IFactStore,
        events: IEventStore,
        resolvePolicy: DisclosurePolicyResolver option,
        taint: DisclosureTaintConfig option,
        purpose: DisclosurePurposeConfig option,
        budgets: DeclassificationBudgetConfig option,
        viewerAware: ViewerAwareDisclosure option,
        fanOut: DisclosureFanOut,
        walkInert: bool
    ) =

    static let jsonOptions = PlatformJson.options

    let maxConcurrentReads = max 1 fanOut.MaxConcurrentReads

    let taintConfig = defaultArg taint DisclosureTaintConfig.empty

    // Whether a check reads the taint index and walks it. Only when the
    // walk can change a verdict or an audit row (`isTaintInert`): a deployment
    // whose policies are all `Plain`, unscoped and undeclassified registers
    // them for their per-surface stance alone, and its walk would arrive where
    // an empty walk starts. `walkInert` is the pre-1134 rule (walk whenever the
    // config is non-empty), kept internal for the equality pins only.
    let walksTaint =
        if walkInert then
            not (DisclosureTaintConfig.isEmpty taintConfig)
        else
            not (DisclosureTaintConfig.isTaintInert taintConfig)

    // The purpose facet. `None` (no taxonomy declared) keeps
    // the facet absent: no claim is read, no refusal minted, behaviour
    // byte-for-byte pre-592 (GP 11 / GP 13).
    let purposeConfig = purpose

    // The budget facet. `None` (no budgets declared) keeps
    // the facet absent: no ledger is read, no reservation opened,
    // behaviour byte-for-byte pre-675 (GP 11 / GP 13). A config that
    // declares no routine is treated as absent for the same reason — a
    // deployment that composed the knob and declared nothing pays
    // nothing.
    let budgetConfig =
        budgets |> Option.filter (DeclassificationBudgetConfig.isEmpty >> not)

    // The policy resolver: an explicit one wins; otherwise the registered
    // taint policy vocabulary drives it (the resolver's first
    // real vocabulary); otherwise the conservative deny-unknown default.
    let resolve =
        match resolvePolicy with
        | Some r -> r
        | None when not (DisclosureTaintConfig.isEmpty taintConfig) -> DisclosureTaintConfig.resolver taintConfig
        | None -> DisclosurePolicyResolver.denyUnknown

    // The viewer-aware facet. `None` (team output visibility
    // not composed) keeps it absent: no viewer is resolved and every
    // `Restricted` fact is decided by `resolve` alone, byte-for-byte as
    // before (GP 11 / GP 13).
    let resolveForViewer =
        viewerAware
        |> Option.map (fun facet ->
            facet,
            facet.Resolver
            |> Option.defaultValue (ViewerAwareDisclosurePolicyResolver.withTeamOutputVisibility resolve))

    // Best-effort audit write under the reserved `_facts` source module — a
    // failed write is swallowed (the verdict already stands; auditing must
    // never turn a refusal into an exception on the answer path, nor block
    // a permitted disclosure).
    let writeEvent (scopeId: string) (eventType: string) (payload: string) : Async<unit> = async {
        try
            do!
                EventStore.writeOrRaise events {
                    Id = Guid.NewGuid()
                    OccurredAt = DateTime.UtcNow
                    ScopeId = scopeId
                    SourceModule = FactEvents.SourceModule
                    EventType = eventType
                    Payload = payload
                }
        with _ ->
            ()
    }

    let writeDenied (scopeId: string) (payload: FactDisclosureDeniedEvent) : Async<unit> =
        writeEvent scopeId DisclosureEvents.DeniedType (JsonSerializer.Serialize(payload, jsonOptions))

    let writeDeclassified (scopeId: string) (payload: FactDisclosureDeclassifiedEvent) : Async<unit> =
        writeEvent scopeId DisclosureEvents.DeclassifiedType (JsonSerializer.Serialize(payload, jsonOptions))

    // The per-party access facet. Written only for a fact that actually
    // carries a contributing party's data, so a deployment declaring no
    // contributor scope never emits this row (GP 11 / GP 13).
    let writeAccessed (scopeId: string) (payload: FactDisclosureAccessedEvent) : Async<unit> =
        writeEvent scopeId DisclosureEvents.AccessedType (JsonSerializer.Serialize(payload, jsonOptions))

    // The contributing party of a fact's OWN registered policy. Resolved
    // server-side from the composed vocabulary keyed by the ref the stored
    // fact carries; nothing a caller supplies reaches this lookup.
    let ownContributorScopes (head: HeldFactRow option) : string list =
        match head with
        | Some h ->
            match h.Disclosure with
            | Restricted policyRef -> DisclosureTaintConfig.scopeOf taintConfig policyRef |> Option.toList
            | _ -> []
        | None -> []

    // A store read, as the head the decision procedure judges. A read the
    // store could not make is raised (`FactStoreFault`), never judged as a
    // fact the scope does not hold.
    let storedHead (scope: ResolvedScope) (factId: string) : Async<HeldFactRow option> = async {
        let! fact = store.Get(scope, factId) |> FactStoreResult.orRaiseAsync
        return fact |> Option.map HeldFactRow.ofFact
    }

    // The scope's disclosure-taint index: read from a store that keeps one,
    // otherwise rebuilt from the scope's listing (the cost of a store that
    // does not offer the index).
    let storedIndexIn (scope: ResolvedScope) : Async<DisclosureTaintIndex> =
        match store with
        | :? IDisclosureTaintIndexSource as source -> source.ReadTaintIndex scope
        | _ -> async {
            let! all =
                store.Query(
                    scope,
                    {
                        FactQuery.all with
                            IncludeSuperseded = true
                    }
                )
                |> FactStoreResult.orRaiseAsync

            return DisclosureTaintIndex.ofFacts all
          }

    // What a check of the given heads walks. A store that holds no fact for
    // some of what it answers with is asked for the heads themselves; any other
    // for their ancestry where it answers one, and otherwise for the whole
    // stored index, with a node for each member of a population being judged.
    // The members are bound as the gate is asked, before any read of its own.
    //
    // A head the store has no node for is settled by the one its caller holds,
    // with the ancestry of its inputs beside it: the walk would otherwise read
    // it as derived from nothing. Where that node names a fact nobody has a
    // node for, the head is settled with none; a head nobody has a node for is
    // left without one (`DisclosureStages.derivation`).
    //
    // A record's evidence, unlike a stored fact's, may name a fact by its bare
    // id, and a digest that is no fact's has the same form (a value hash, which
    // the fact table writers put in the evidence of every row they mint). So a
    // bare id is read as naming a fact where the store holds one, by its node or
    // by the fact alone (a quote of a past run, which has no node), and inherits
    // nothing where it holds neither.
    let figureTaintIn (scope: ResolvedScope) : HeldFactRow list -> Async<FigureTaint> =
        let withJudged = PopulationUnderJudgement.indexed scope
        let ancestry = JudgedTaintAncestry.readFrom store scope

        let ancestryOrWhole factIds inputs = async {
            match! ancestry factIds inputs with
            | Some reachable -> return reachable
            | None -> return! withJudged (storedIndexIn scope)
        }

        fun heads -> async {
            let! taint = async {
                match store with
                | :? IDisclosureTaintFigureSource as source ->
                    return!
                        source.ReadFigureTaint(
                            scope,
                            heads
                            |> List.map (fun h -> {
                                FactId = h.FactId
                                Metric = h.Metric
                                Derivation = h.Derivation
                            })
                        )
                | _ ->
                    let! index = ancestryOrWhole (heads |> List.map _.FactId) []
                    return FigureTaint.ofIndex index
            }

            let own =
                heads
                |> List.choose (fun h ->
                    match h.Derivation with
                    | FigureDerivation.Fact fact -> Some(h.FactId, DisclosureTaintNode.ofFact fact, [])
                    | FigureDerivation.Node node ->
                        Some(h.FactId, node, node.Inputs |> List.filter ModelledFactPublish.isId)
                    | FigureDerivation.Place _
                    | FigureDerivation.Unknown -> None)
                |> List.filter (fun (factId, _, _) ->
                    not (taint.Settled.ContainsKey factId || taint.Index.Nodes.ContainsKey factId))

            match own with
            | [] -> return taint
            | _ ->
                let bare = own |> List.collect (fun (_, _, bare) -> bare) |> List.distinct

                let! upstream =
                    ancestryOrWhole bare (own |> List.collect (fun (_, node, _) -> node.Inputs) |> List.distinct)

                let index =
                    DisclosureTaintIndex.apply
                        {
                            Entries =
                                DisclosureTaintIndex.toEntries upstream
                                |> List.filter (fun (factId, _) -> not (taint.Index.Nodes.ContainsKey factId))
                        }
                        taint.Index

                let! named =
                    Async.Parallel(
                        bare
                        |> List.map (fun input -> async {
                            if index.Nodes.ContainsKey input then
                                return Some input
                            else
                                let! fact = store.Get(scope, input) |> FactStoreResult.orRaiseAsync
                                return fact |> Option.map (fun _ -> input)
                        }),
                        maxConcurrentReads
                    )

                let named = named |> Array.choose id |> Set.ofArray

                let own =
                    own
                    |> List.map (fun (factId, node, bare) ->
                        let naming (input: string) =
                            if named.Contains input && List.contains input bare then
                                FactInput.ofFactId input
                            else
                                input

                        factId,
                        {
                            node with
                                Inputs = node.Inputs |> List.map naming
                        })

                return {
                    Index = index
                    Settled =
                        own
                        |> List.fold
                            (fun settled (factId, node) ->
                                let known =
                                    DisclosureTaintNode.namedInputs node |> List.forall index.Nodes.ContainsKey

                                Map.add
                                    factId
                                    {
                                        Node = if known then Some node else None
                                        Classes = []
                                    }
                                    settled)
                            taint.Settled
                }
        }

    let scopeTeamOf (scope: ResolvedScope) : string option option =
        Some(scope.Storage |> Option.bind StorageScope.tryTeamId |> Option.map TeamId.value)

    // The one audit step, after the verdicts are composed: each read's rows
    // (`DisclosureStages.auditRows`), written best-effort under the same
    // fan-out bound as the reads.
    let audit (scopeId: string) (context: DisclosureAuditContext) (reads: GroundedRead list) : Async<unit> =
        reads
        |> List.collect (DisclosureStages.auditRows context)
        |> List.map (function
            | DisclosureAuditRow.Denied row -> writeDenied scopeId row
            | DisclosureAuditRow.Declassified row -> writeDeclassified scopeId row
            | DisclosureAuditRow.Accessed row -> writeAccessed scopeId row)
        |> fun writes -> Async.Parallel(writes, maxConcurrentReads)
        |> Async.Ignore

    // What every audit row of one check shares.
    let auditContext (surface: FactEgressSurface) (principal: string) (claim: string option) : DisclosureAuditContext = {
        Surface = surface
        Principal = principal
        Purpose = claim |> Option.defaultValue ""
        TaxonomyVersion = purposeConfig |> Option.map _.Taxonomy.Version |> Option.defaultValue ""
    }

    // The budget stage over a release's crossings: the reservation is durable
    // before the verdict stands, so a crossing cannot reach a caller on
    // credit, and every hold is settled once the verdict is known (a release
    // commits its charges, a denial settles per each routine's own declared
    // `WithholdCharge`).
    let budgeted (preBudget: FactDisclosureVerdict) (taint: TaintOutcome option) : Async<FactDisclosureVerdict> = async {
        let! reservation =
            match budgetConfig, DisclosureStages.crossings preBudget taint with
            | Some config, (_ :: _ as crossings) -> async {
                let! reserved = DeclassificationBudgetGate.reserve config crossings
                return Some(config, reserved)
              }
            | _ -> async.Return None

        let verdict = DisclosureStages.budget preBudget (reservation |> Option.map snd)

        match reservation with
        | Some(config, CrossingsHeld held)
        | Some(config, CrossingsRefused(_, held)) when not (List.isEmpty held) ->
            do! DeclassificationBudgetGate.settle config (verdict = FactDisclosable) held
        | _ -> ()

        return verdict
    }

    // The viewer, resolved at most once per check and only when a
    // `Restricted` fact actually needs it. Started on first demand;
    // the ambient request viewer flows into it. A lookup that throws
    // fails closed, exactly like an unreadable level.
    let viewerOnce
        (scopeId: string)
        (scopeTeam: string option option)
        (surface: FactEgressSurface)
        : Lazy<Task<Result<DisclosureViewer, string>>> =
        lazy
            (match resolveForViewer with
             | Some(facet, _) ->
                 async {
                     try
                         return!
                             ViewerAwareDisclosure.resolveViewer
                                 facet.Sources
                                 (RequestViewerContext.current ())
                                 scopeId
                                 scopeTeam
                                 surface
                     with ex ->
                         return Error ex.Message
                 }
                 |> Async.StartAsTask
             | None -> Task.FromResult(Ok(DisclosureViewer.leastPrivileged TeamVisible)))

    // The heads of the given facts, each beside its id: `getHead` is the store
    // read or the caller's held row.
    let headsOf (getHead: string -> Async<HeldFactRow option>) (factIds: string list) = async {
        let! heads =
            factIds
            |> List.distinct
            |> List.map (fun factId -> async {
                let! head = getHead factId
                return factId, head
            })
            |> fun reads -> Async.Parallel(reads, maxConcurrentReads)

        return List.ofArray heads
    }

    // One decision procedure over every way of naming the shard and the
    // heads: `readTaint` is what a walk from the given heads reads,
    // and `scopeId` only the audit row's shard key. The stages decide each
    // fact; the audit step follows the composition.
    let read
        (heads: (string * HeldFactRow option) list)
        (readTaint: HeldFactRow list -> Async<FigureTaint>)
        (scopeId: string)
        (scopeTeam: string option option)
        (principal: string)
        (surface: FactEgressSurface)
        : Async<GroundedRead list> =
        async {
            let viewer = viewerOnce scopeId scopeTeam surface
            let viewerAware = resolveForViewer |> Option.map snd
            let claim = purposeConfig |> Option.bind (fun _ -> FactPurposeContext.current ())
            let purposeRefusal = DisclosureStages.purpose purposeConfig claim surface

            // What the taint walk reads, once per check and only when the
            // composed config can taint (`walksTaint`). A purpose-refused
            // check never reads it: every fact is already denied.
            let! known =
                if not walksTaint || Option.isSome purposeRefusal then
                    async.Return None
                else
                    async {
                        let! known = readTaint (heads |> List.choose snd)
                        return Some known
                    }

            let walk =
                known
                |> Option.map (fun known ->
                    let walkFrom = FigureTaint.walkFrom known

                    fun factId ->
                        let index, upstream = walkFrom [ factId ]
                        DisclosureTaint.analyzeIndex taintConfig index upstream factId)

            // A figure as each class it is held under, its caller's first.
            let heldUnder (factId: string) (head: HeldFactRow option) =
                let own = head |> Option.map _.Disclosure

                head
                :: [
                    for disclosure in known |> Option.map (FigureTaint.classes factId) |> Option.defaultValue [] do
                        if Some disclosure <> own then
                            head |> Option.map (fun h -> { h with Disclosure = disclosure })
                ]
                |> List.distinct

            let! reads =
                heads
                |> List.map (fun (factId, head) -> async {
                    let held = heldUnder factId head

                    let! resolvedViewer =
                        if held |> List.exists (DisclosureStages.needsViewer viewerAware) then
                            async {
                                let! resolved = viewer.Force() |> Async.AwaitTask
                                return Some resolved
                            }
                        else
                            async.Return None

                    // The first class that refuses, or the last verdict of
                    // all: a figure is shown where every class permits.
                    let own =
                        held
                        |> List.map (DisclosureStages.viewer resolve viewerAware surface resolvedViewer)
                        |> List.reduce (fun verdict next ->
                            match verdict with
                            | FactDisclosable -> next
                            | FactNotDisclosable _ -> verdict)

                    let preBudget, taint =
                        match purposeRefusal with
                        | Some refusalRef -> FactNotDisclosable refusalRef, None
                        | None ->
                            own
                            |> DisclosureStages.derivation known factId
                            |> DisclosureStages.taint walk factId

                    let! verdict = budgeted preBudget taint

                    return {
                        FactId = factId
                        Metric = head |> Option.map _.Metric |> Option.defaultValue ""
                        Verdict = verdict
                        Taint = taint
                        ContributorScopes =
                            match taint with
                            | Some outcome -> outcome.ContributorScopes
                            | None -> held |> List.collect ownContributorScopes |> List.distinct |> List.sort
                    }
                })
                |> fun reads -> Async.Parallel(reads, maxConcurrentReads)

            let reads = List.ofArray reads

            do! audit scopeId (auditContext surface principal claim) reads
            return reads
        }

    // `check` is the read's verdict projection.
    let check getHead readTaint scopeId scopeTeam principal surface factIds = async {
        let! heads = headsOf getHead factIds
        let! reads = read heads readTaint scopeId scopeTeam principal surface
        return GroundedRead.verdicts reads
    }

    // The derived-figure judgement: the read, then each input judged by
    // `DisclosureStages.derivedInput` against the routine declared for
    // `operationId`, at `version` of it. The index is read once for both, and
    // only where it can matter: when the gate walks taint (an input may taint
    // the figure), or when a routine is declared and something is withheld (it
    // may be cleared). An input that taints nothing asks no further walk. The
    // figure itself is walked over every input, as a stored fact of the
    // operation would be, only when an input is withheld for the taint it
    // passes on: its denial names the ref every such input is withheld under,
    // and is audited once, naming `DisclosureStages.refusedFigure`.
    let judgeInputs getHead readTaint scopeId scopeTeam principal surface operationId version factIds = async {
        let! heads = headsOf getHead factIds
        let known = lazy (Async.StartAsTask(readTaint (heads |> List.choose snd)))
        let knownOnce _ = Async.AwaitTask(known.Force())
        let! reads = read heads knownOnce scopeId scopeTeam principal surface
        let routine = DisclosureTaintConfig.declassifierFor taintConfig operationId

        let withheld = reads |> List.exists (fun r -> r.Verdict <> FactDisclosable)

        let! held =
            if walksTaint || (Option.isSome routine && withheld) then
                async {
                    let! known = knownOnce ()
                    return Some(known, FigureTaint.walkFrom known)
                }
            else
                async.Return None

        let policiesOf factId =
            held
            |> Option.bind (fst >> FigureTaint.tryNode factId)
            |> Option.map _.Policies
            |> Option.defaultValue []

        // A figure derived from the one input, by no operation: what it
        // inherits before any routine of its own clears anything.
        let figureTaint factId () =
            match held with
            | Some(_, walkFrom) ->
                let index, upstream = walkFrom [ factId ]

                (DisclosureTaint.analyzeDerived taintConfig index upstream ("derived:" + factId) None [ factId ])
                    .InheritedLabel
            | None -> TaintLabel.bottom

        // The figure over every input by the operation at `version`, decided
        // by the stored fact's taint stage: its denial, when it is denied.
        let subject = DisclosureStages.refusedFigure operationId version

        let denial =
            lazy
                (held
                 |> Option.bind (fun (_, walkFrom) ->
                     let inputIds = reads |> List.map _.FactId
                     let index, upstream = walkFrom inputIds

                     let outcome =
                         DisclosureTaint.analyzeDerived
                             taintConfig
                             index
                             upstream
                             subject
                             (Some(operationId, version))
                             inputIds

                     match DisclosureStages.taint (Some(fun _ -> outcome)) subject FactDisclosable with
                     | FactNotDisclosable denyRef, taint ->
                         Some(
                             denyRef,
                             {
                                 FactId = subject
                                 Metric = ""
                                 Verdict = FactNotDisclosable denyRef
                                 Taint = taint
                                 ContributorScopes = outcome.ContributorScopes
                             }
                         )
                     | FactDisclosable, _ -> None))

        let figureRef () = denial.Force() |> Option.map fst

        let verdicts =
            reads
            |> List.map (fun r ->
                r.FactId,
                DisclosureStages.derivedInput
                    taintConfig
                    routine
                    version
                    (policiesOf r.FactId)
                    (figureTaint r.FactId)
                    figureRef
                    r)
            |> Map.ofList

        // Forced only by an input withheld for the taint it passes on.
        let refused = if denial.IsValueCreated then denial.Value else None

        match refused with
        | Some(_, denied) ->
            let claim = purposeConfig |> Option.bind (fun _ -> FactPurposeContext.current ())
            do! audit scopeId (auditContext surface principal claim) [ denied ]
        | None -> ()

        return verdicts
    }

    // A derived figure released at `surface`: the figure walked as a node
    // whose evidence names the admitted inputs and whose operation is the
    // routine's at `version`, its crossings budgeted, and its rows written as
    // a disclosed fact's are, naming the figure and the version.
    let recordDerived
        getHead
        readTaint
        scopeId
        principal
        surface
        operationId
        version
        figure
        metric
        (inputs: DeclassifiedInput list)
        =
        async {
            match inputs with
            | [] -> return FactDisclosable
            | _ ->
                let claim = purposeConfig |> Option.bind (fun _ -> FactPurposeContext.current ())

                let! preBudget, taint = async {
                    match DisclosureStages.purpose purposeConfig claim surface with
                    | Some refusalRef -> return FactNotDisclosable refusalRef, None
                    | None ->
                        let inputIds = inputs |> List.map _.FactId
                        let! heads = headsOf getHead inputIds
                        let! known = readTaint (heads |> List.choose snd)
                        let index, upstream = FigureTaint.walkFrom known inputIds

                        let outcome =
                            DisclosureTaint.analyzeDerived
                                taintConfig
                                index
                                upstream
                                figure
                                (Some(operationId, version))
                                inputIds

                        // An input with no node would reach the figure as one
                        // derived from nothing.
                        return
                            inputIds
                            |> List.fold
                                (fun verdict factId -> DisclosureStages.derivation (Some known) factId verdict)
                                FactDisclosable
                            |> DisclosureStages.taint (Some(fun _ -> outcome)) figure
                }

                let! verdict = budgeted preBudget taint

                let released = {
                    FactId = figure
                    Metric = metric
                    Verdict = verdict
                    Taint = taint
                    ContributorScopes = taint |> Option.map _.ContributorScopes |> Option.defaultValue []
                }

                do! audit scopeId (auditContext surface principal claim) [ released ]
                return verdict
        }

    // A grouped read by classification judged as a whole. Each head of a
    // class would be decided by the stages `read` composes, and the heads of
    // a class get one verdict and no audit row only where no stage reads a
    // head's id: no budget (it charges a figure's own crossings), no
    // contributing party (whose access row names the figure) and no taint
    // walk (it reaches a figure by its id). Under those conditions the
    // purpose claim and the viewer stage over the class's classification
    // decide every head of it, and a disclosed head with no crossing and no
    // contributor writes no row. The first reason that fails is named, in
    // that order with a withheld class before a contributor; nothing is
    // audited or charged here, since the heads are judged where the read goes
    // instead.
    let judgeClasses (scope: ResolvedScope) (surface: FactEgressSurface) (groups: FactBucketClassGroup list) = async {
        if Option.isSome budgetConfig then
            return
                FactClassVerdict.RowsNeeded
                    "a declassification budget is composed, which the disclosure gate charges for each figure whose derivation crosses a routine"
        else
            let viewer = viewerOnce scope.ScopeId (scopeTeamOf scope) surface
            let viewerAware = resolveForViewer |> Option.map snd
            let claim = purposeConfig |> Option.bind (fun _ -> FactPurposeContext.current ())
            let purposeRefusal = DisclosureStages.purpose purposeConfig claim surface

            let classes =
                groups
                |> List.collect (fun g -> g.Classes |> List.map (fun c -> g.Metric.Value, c))

            let rec firstReason (remaining: (string * FactBucketClass) list) = async {
                match remaining with
                | [] -> return None
                | (metric, c) :: rest ->
                    match Disclosure.tryParse c.Disclosure with
                    | None ->
                        return
                            Some(
                                sprintf
                                    "a classification of metric '%s' it sums is not one the disclosure gate reads"
                                    metric
                            )
                    | Some disclosure ->
                        let head =
                            Some {
                                FactId = c.Representative
                                Metric = metric
                                Disclosure = disclosure
                                Derivation = FigureDerivation.Unknown
                            }

                        let! verdict = async {
                            match purposeRefusal with
                            | Some refusalRef -> return FactNotDisclosable refusalRef
                            | None ->
                                let! resolved =
                                    if DisclosureStages.needsViewer viewerAware head then
                                        async {
                                            let! resolved = viewer.Force() |> Async.AwaitTask
                                            return Some resolved
                                        }
                                    else
                                        async.Return None

                                return DisclosureStages.viewer resolve viewerAware surface resolved head
                        }

                        match verdict with
                        | FactNotDisclosable policy ->
                            return Some(sprintf "a figure of metric '%s' it sums is withheld under '%s'" metric policy)
                        | FactDisclosable when not (List.isEmpty (ownContributorScopes head)) ->
                            return
                                Some
                                    "a figure it sums carries a contributing party's data, whose access is audited per figure"
                        | FactDisclosable -> return! firstReason rest
            }

            match! firstReason classes with
            | Some reason -> return FactClassVerdict.RowsNeeded reason
            | None when walksTaint ->
                return
                    FactClassVerdict.RowsNeeded
                        "the disclosure gate's taint configuration can taint a figure, which it decides by the figure's id"
            | None -> return FactClassVerdict.Admitted
    }

    // NOTE on the widened constructor. `?budgets` widens the
    // SINGLE generated `.ctor`, so the five-argument token disappears
    // from the public-API baseline — a recorded retype, regenerated
    // surgically, under the 2026-08-04 record/contract widening
    // dispensation. Every existing call site still compiles unchanged
    // (F# optional arguments), and every source form remains valid.
    //
    // The obvious alternative — keeping the five-argument arity as an
    // explicit secondary constructor so the baseline diff stayed purely
    // additive — was implemented, measured and REJECTED: two overloads
    // differing only in a trailing optional argument are ambiguous to
    // overload resolution, so `FactDisclosureGate(store, events)` stopped
    // compiling with FS0041 at three call sites in this very file. It
    // traded a recorded, source-compatible baseline retype for a genuine
    // consumer break, which is the wrong direction.

    // The public constructor, unchanged in shape. The primary
    // constructor above is private and takes every facet explicitly, so the
    // viewer-aware facet adds no optional argument here: a trailing optional
    // would widen this constructor's token (see the note above), and an
    // explicit overload differing only in a trailing optional would be
    // ambiguous. The facet is added with `WithViewerAwareness` instead.
    new
        (
            store: IFactStore,
            events: IEventStore,
            ?resolvePolicy: DisclosurePolicyResolver,
            ?taint: DisclosureTaintConfig,
            ?purpose: DisclosurePurposeConfig,
            ?budgets: DeclassificationBudgetConfig
        ) =
        FactDisclosureGate(
            store,
            events,
            resolvePolicy,
            taint,
            purpose,
            budgets,
            None,
            DisclosureFanOut.defaults,
            false
        )

    /// The grounded read of every id in `factIds` in `scope`: the verdict
    /// `Check` answers for each, with what it was decided from, in the order
    /// the ids were named (a repeated id once). Audited exactly as `Check`.
    member _.Read
        (scope: ResolvedScope, principal: string, surface: FactEgressSurface, factIds: string list)
        : Async<GroundedRead list> =
        let readTaint = figureTaintIn scope

        async {
            let! heads = headsOf (storedHead scope) factIds
            return! read heads readTaint scope.ScopeId (scopeTeamOf scope) principal surface
        }

    /// This gate with the viewer-aware facet armed: every other
    /// facet (resolver, taint, purpose, budgets, fan-out) is kept as it is,
    /// and a `Restricted` fact is decided for the viewer. Composed by
    /// `FactsComposeOptions.TeamOutputVisibility`.
    member _.WithViewerAwareness(facet: ViewerAwareDisclosure) : IFactDisclosureGate =
        FactDisclosureGate(store, events, resolvePolicy, taint, purpose, budgets, Some facet, fanOut, walkInert)
        :> IFactDisclosureGate

    /// This gate with its per-check read fan-out bounded by `bound`; every
    /// facet is kept as it is. Composed by `FactsComposeOptions.DisclosureFanOut`.
    member _.WithFanOut(bound: DisclosureFanOut) : IFactDisclosureGate =
        FactDisclosureGate(store, events, resolvePolicy, taint, purpose, budgets, viewerAware, bound, walkInert)
        :> IFactDisclosureGate

    /// This gate under the pre-1134 rule: it builds the
    /// taint index and walks it whenever any taint config is composed, inert or not.
    /// The oracle the equality pins compare the skip against; never composed.
    member internal _.WalkingInertConfigs() : FactDisclosureGate =
        FactDisclosureGate(store, events, resolvePolicy, taint, purpose, budgets, viewerAware, fanOut, true)

    interface IFactDisclosureGate with

        member _.Check(scope: ResolvedScope, principal, surface, factIds) =
            check (storedHead scope) (figureTaintIn scope) scope.ScopeId (scopeTeamOf scope) principal surface factIds

    interface IDerivedFigureDisclosureGate with

        member _.JudgeInputs(scope: ResolvedScope, principal, surface, operationId, version, factIds) =
            judgeInputs
                (storedHead scope)
                (figureTaintIn scope)
                scope.ScopeId
                (scopeTeamOf scope)
                principal
                surface
                operationId
                version
                factIds

        member _.RecordDerived(scope: ResolvedScope, principal, surface, operationId, version, figure, metric, inputs) =
            recordDerived
                (storedHead scope)
                (figureTaintIn scope)
                scope.ScopeId
                principal
                surface
                operationId
                version
                figure
                metric
                inputs

    // The held form: the request-path form with each id
    // resolved from the facts the caller read, not from the store.
    interface IHeldFactDisclosureGate with

        member _.CheckHeld(scope: ResolvedScope, principal, surface, factIds, held) =
            let byId = held |> List.map (fun f -> f.FactId, HeldFactRow.ofFact f) |> Map.ofList

            check
                (fun factId -> async.Return(Map.tryFind factId byId))
                (figureTaintIn scope)
                scope.ScopeId
                (scopeTeamOf scope)
                principal
                surface
                factIds

    // The row form: the request-path form with each id's head
    // taken from the rows the caller read. The same procedure as the held
    // form, so the same verdicts and audit in every configuration.
    interface IHeldFactRowDisclosureGate with

        member _.CheckHeldRows(scope: ResolvedScope, principal, surface, factIds, held) =
            let byId = held |> List.map (fun r -> r.FactId, r) |> Map.ofList

            check
                (fun factId -> async.Return(Map.tryFind factId byId))
                (figureTaintIn scope)
                scope.ScopeId
                (scopeTeamOf scope)
                principal
                surface
                factIds

    // The class form: a grouped read by classification judged as a whole,
    // and sent to the heads wherever a head's verdict or audit could differ
    // from its class's.
    interface IFactClassDisclosureGate with

        member _.JudgeClasses(scope: ResolvedScope, _, surface, groups) = judgeClasses scope surface groups

    interface IBudgetedDisclosureGate with

        // A type that inherits this one may charge what this one cannot see.
        member this.ChargesBudget =
            Option.isSome budgetConfig || this.GetType() <> typeof<FactDisclosureGate>

module FactDisclosureGate =

    /// The verdict per id in a gate's answer, total: an id the gate returned
    /// no verdict for is denied `unknown-fact`, so a door never fails open.
    let verdictFor (verdicts: Map<string, FactDisclosureVerdict>) : string -> FactDisclosureVerdict =
        fun factId ->
            verdicts
            |> Map.tryFind factId
            |> Option.defaultValue (FactNotDisclosable "unknown-fact")

    /// The held form of a composed gate. The platform gate is
    /// its own held form; any other `IFactDisclosureGate` (a deployment's
    /// decorator, a test double) gets the id form behind the held entry,
    /// which judges `factIds` through that gate and ignores the held facts —
    /// so a decorator is never bypassed, only left without the saving.
    let held (gate: IFactDisclosureGate) : IHeldFactDisclosureGate =
        match gate with
        | :? IHeldFactDisclosureGate as own -> own
        | other ->
            { new IHeldFactDisclosureGate with
                member _.CheckHeld(scope, principal, surface, factIds, _) =
                    other.Check(scope, principal, surface, factIds)
            }

    /// The default gate over the composed store + event store, with the
    /// conservative policy resolver (every `Restricted` ref denies until a
    /// policy vocabulary lands) and no taint propagation: the base gate.
    let create (store: IFactStore) (events: IEventStore) : IFactDisclosureGate =
        FactDisclosureGate(store, events) :> IFactDisclosureGate

    /// A gate with a deployment-supplied `Restricted`-policy resolver (no
    /// taint propagation).
    let createWithPolicyResolver
        (resolvePolicy: DisclosurePolicyResolver)
        (store: IFactStore)
        (events: IEventStore)
        : IFactDisclosureGate =
        FactDisclosureGate(store, events, resolvePolicy) :> IFactDisclosureGate

    /// A gate with a taint configuration: the registered policy
    /// vocabulary drives the resolver and taint propagates along the
    /// fact derivation graph, cleared only by a declared declassification
    /// routine. An empty config yields the base gate exactly
    /// (GP 11).
    let createWithTaint (taint: DisclosureTaintConfig) (store: IFactStore) (events: IEventStore) : IFactDisclosureGate =
        FactDisclosureGate(store, events, ?resolvePolicy = None, taint = taint) :> IFactDisclosureGate

    /// The fully-configured gate: optional taint (562) +
    /// optional purpose binding (592). With a purpose config, every check
    /// requires the ambient `FactPurposeContext` claim to be in the
    /// surface's allowed set; out-of-set or missing claims refuse with
    /// the allowed set enumerated, and grants and denials both stamp the
    /// claimed purpose + taxonomy version into the audit events. `None`
    /// on both axes is the base gate exactly (GP 11 / GP 13). This
    /// is the shape `FactsCompose`'s DI factory builds from the optional
    /// registrations.
    let createConfigured
        (taint: DisclosureTaintConfig option)
        (purpose: DisclosurePurposeConfig option)
        (store: IFactStore)
        (events: IEventStore)
        : IFactDisclosureGate =
        FactDisclosureGate(store, events, ?resolvePolicy = None, ?taint = taint, ?purpose = purpose)
        :> IFactDisclosureGate

    /// `createConfigured` with the third optional facet: declassification
    /// budgets. `None` on all three axes is the base gate exactly; `None`
    /// on this one alone is the multi-party gate
    /// exactly (GP 11 / GP 13). This is the shape `FactsCompose`'s DI
    /// factory builds from the optional registrations.
    ///
    /// A new entry point rather than a widened `createConfigured`: the
    /// existing signature is public surface a consumer binds against, and
    /// retyping it would delete that token. Same reason the gate's
    /// pre-675 constructor is kept explicitly beside the widened one.
    let createConfiguredWithBudgets
        (taint: DisclosureTaintConfig option)
        (purpose: DisclosurePurposeConfig option)
        (budgets: DeclassificationBudgetConfig option)
        (store: IFactStore)
        (events: IEventStore)
        : IFactDisclosureGate =
        FactDisclosureGate(store, events, ?resolvePolicy = None, ?taint = taint, ?purpose = purpose, ?budgets = budgets)
        :> IFactDisclosureGate

/// A figure the server derives from facts and never stores (a forecast): how
/// every door that derives one judges its inputs and records its release, so
/// no door re-implements the rule (`IDerivedFigureDisclosureGate`).
[<RequireQualifiedAccess>]
module DerivedFigure =

    /// The ref an input is withheld under when the gate that judged it does
    /// not offer `IDerivedFigureDisclosureGate` and disclosed it: the id form
    /// cannot say what a figure inherits from an input, so it admits none.
    [<Literal>]
    let UnjudgedRef = "derived-figure-unjudged"

    /// Each id's verdict as an input of a figure derived by `operationId` at
    /// `version` of it, at `surface`. A gate that does not offer the
    /// derived-figure entry (a deployment's decorator, a test double) is asked
    /// in the id form, so it is never bypassed, and every input it discloses
    /// is withheld under `UnjudgedRef`: it admits no figure. An id the gate
    /// returned no verdict for is withheld `unknown-fact`.
    let judge
        (gate: IFactDisclosureGate)
        (scope: ResolvedScope)
        (principal: string)
        (surface: FactEgressSurface)
        (operationId: string)
        (version: string)
        (factIds: string list)
        : Async<string -> DerivedInputVerdict> =
        async {
            match gate with
            | :? IDerivedFigureDisclosureGate as derived ->
                let! verdicts = derived.JudgeInputs(scope, principal, surface, operationId, version, factIds)

                return
                    fun factId ->
                        verdicts.TryFind factId
                        |> Option.defaultValue (DerivedInputVerdict.Withheld "unknown-fact")
            | _ ->
                let! verdicts = gate.Check(scope, principal, surface, factIds)

                return
                    fun factId ->
                        match FactDisclosureGate.verdictFor verdicts factId with
                        | FactDisclosable -> DerivedInputVerdict.Withheld UnjudgedRef
                        | FactNotDisclosable policyRef -> DerivedInputVerdict.Withheld policyRef
        }

    /// `factIds` judged as the inputs of a figure derived by `operationId` at
    /// `version` of it, at every one of `surfaces`, in turn. `Error` names the first id, in
    /// `factIds`' order, that a surface withholds, or that taints the figure,
    /// and that nothing clears, with the ref of the first surface that
    /// withheld it. `Ok` lists each surface that admitted an input through a
    /// routine, with the inputs it admitted; it is empty when no input taints
    /// the figure and every surface disclosed every input.
    let judgeAt
        (gate: IFactDisclosureGate)
        (scope: ResolvedScope)
        (principal: string)
        (surfaces: FactEgressSurface list)
        (operationId: string)
        (version: string)
        (factIds: string list)
        : Async<Result<(FactEgressSurface * DeclassifiedInput list) list, string * string>> =
        async {
            let! judged =
                surfaces
                |> List.map (fun surface -> async {
                    let! verdictOf = judge gate scope principal surface operationId version factIds
                    return surface, verdictOf
                })
                |> Async.Sequential

            let withheld =
                factIds
                |> List.tryPick (fun factId ->
                    judged
                    |> Array.tryPick (fun (_, verdictOf) ->
                        match verdictOf factId with
                        | DerivedInputVerdict.Withheld policyRef -> Some(factId, policyRef)
                        | _ -> None))

            match withheld with
            | Some refusal -> return Error refusal
            | None ->
                return
                    Ok [
                        for surface, verdictOf in judged do
                            let admitted =
                                factIds
                                |> List.distinct
                                |> List.choose (fun factId ->
                                    match verdictOf factId with
                                    | DerivedInputVerdict.Declassified input -> Some input
                                    | _ -> None)

                            if not (List.isEmpty admitted) then
                                yield surface, admitted
                    ]
        }

    /// The release of `figure` (of metric `metric`, derived by `operationId` at
    /// `version` of it) recorded at each surface `judgeAt` admitted inputs at: budgeted and
    /// audited by the gate (`IDerivedFigureDisclosureGate.RecordDerived`).
    /// `Error` names the first admitted input of the first surface that
    /// refused, with that surface's ref; nothing is recorded at the surfaces
    /// after it. A gate without the entry admitted nothing, so has nothing to
    /// record.
    let record
        (gate: IFactDisclosureGate)
        (scope: ResolvedScope)
        (principal: string)
        (operationId: string)
        (version: string)
        (figure: string)
        (metric: string)
        (admitted: (FactEgressSurface * DeclassifiedInput list) list)
        : Async<Result<unit, DeclassifiedInput * string>> =
        let rec go
            (remaining: (FactEgressSurface * DeclassifiedInput list) list)
            (derived: IDerivedFigureDisclosureGate)
            =
            async {
                match remaining with
                | [] -> return Ok()
                | (surface, inputs) :: rest ->
                    match!
                        derived.RecordDerived(scope, principal, surface, operationId, version, figure, metric, inputs)
                    with
                    | FactDisclosable -> return! go rest derived
                    | FactNotDisclosable policyRef -> return Error(List.head inputs, policyRef)
            }

        match gate with
        | :? IDerivedFigureDisclosureGate as derived -> go admitted derived
        | _ -> async.Return(Ok())

    /// Every input `judgeAt` admitted at any surface, once each, naming every
    /// policy any surface cleared for it.
    let declassified (admitted: (FactEgressSurface * DeclassifiedInput list) list) : DeclassifiedInput list =
        admitted |> List.collect snd |> DeclassifiedInput.merge

/// A population read whose rankable members the disclosure gate judged as a
/// whole, beside the store's answer to the query as asked. Built by
/// `JudgedPopulation.read`, which every population door reads through, so
/// none of them judges only the top-k it returns.
type JudgedPopulation = {
    /// The store's answer to the query as asked: its top-k ranking and the
    /// summary of the population it matched.
    Result: PopulationResult
    /// The gate's verdict per judged id. An id it did not judge is denied
    /// `unknown-fact`: the door never fails open.
    VerdictFor: string -> FactDisclosureVerdict
    /// What the gate established about the whole matched population.
    Judgement: PopulationJudgement
}

/// The population read every population door makes.
[<RequireQualifiedAccess>]
module JudgedPopulation =

    /// Read `query` with its rankable population judged by `judge`: the door's
    /// own gate call at its own surface, over the facts it is handed.
    ///
    /// The answer is the store's to the query as asked. The query is first
    /// read without its value threshold; when that read holds every rankable
    /// member, those are the members judged, so a population inside the
    /// requested top-k costs no read beyond the answer's. When it does not,
    /// and the population has no more rankable members than one read returns
    /// (`PopulationQuery.MaxTopK`), the population is read whole and every
    /// member is judged. Each member is judged once, so none is audited or
    /// charged against a declassification budget twice. A value threshold is
    /// applied, by a read as asked, only when the population's values are open
    /// to the caller; when they are closed the read is refused
    /// (`FactStoreError.Refused`, the store's own refusal shape) and nothing
    /// about the threshold is read. A read made only to judge writes nothing to
    /// the store: what a store records of what it quotes, it records of the
    /// answer alone. A population with more rankable members
    /// than one read returns cannot be judged whole: its thresholds are
    /// refused, and without one only the members the answer ranks are judged.
    let read
        (store: IFactStore)
        (judge: Fact list -> Async<Map<string, FactDisclosureVerdict>>)
        (scope: ResolvedScope)
        (query: PopulationQuery)
        : Async<Result<JudgedPopulation, FactStoreError>> =
        let judged (members: PopulationToJudge) =
            if List.isEmpty members.Result.Ranked then
                async.Return Map.empty
            else
                members.Judging(async { return! judge members.Result.Ranked })

        let unfiltered = { query with Threshold = None }

        // The read as asked, less its value threshold. Without a threshold it
        // is the answer, and the store's own read of it; with one it is made
        // only to judge.
        let firstRead =
            match query.Threshold with
            | Some _ -> FactPopulationCheckRead.over store scope unfiltered
            | None -> async {
                let! answered = store.QueryPopulation(scope, query)
                return answered |> Result.map (fun result -> { Result = result; Judging = id })
              }

        // Every rankable member, or `None` when one read cannot hold them all.
        let membersOf (first: PopulationToJudge) =
            if not first.Result.Truncated then
                async.Return(Ok(Some first))
            elif first.Result.Stats.ComparableCount > PopulationQuery.MaxTopK then
                async.Return(Ok None)
            else
                async {
                    let! whole =
                        FactPopulationCheckRead.over store scope {
                            unfiltered with
                                TopK = PopulationQuery.MaxTopK
                        }

                    return
                        whole
                        |> Result.map (fun whole -> if whole.Result.Truncated then None else Some whole)
                }

        async {
            match! firstRead with
            | Error error -> return Error error
            | Ok first ->
                match! membersOf first with
                | Error error -> return Error error
                | Ok None ->
                    match query.Threshold with
                    | Some _ ->
                        return Error(FactStoreError.Refused(PopulationDisclosure.valueFilterRefusal BeyondOneRead))
                    | None ->
                        let! verdicts = judged first

                        return
                            Ok {
                                Result = first.Result
                                VerdictFor = FactDisclosureGate.verdictFor verdicts
                                Judgement = BeyondOneRead
                            }
                | Ok(Some members) ->
                    let! verdicts = judged members
                    let verdictFor = FactDisclosureGate.verdictFor verdicts

                    // Every rankable member, plus any the answer ranks that
                    // the judgement did not see (one asserted between two
                    // reads): unjudged, and so denied.
                    let judgementOf (answer: PopulationResult) =
                        let unseen =
                            answer.Ranked
                            |> List.filter (fun fact -> not (Map.containsKey fact.FactId verdicts))

                        PopulationDisclosure.judge verdictFor (members.Result.Ranked @ unseen) true

                    match query.Threshold with
                    | None ->
                        return
                            Ok {
                                Result = first.Result
                                VerdictFor = verdictFor
                                Judgement = judgementOf first.Result
                            }
                    | Some _ ->
                        let judgement = judgementOf first.Result

                        if PopulationDisclosure.closesValues judgement then
                            return Error(FactStoreError.Refused(PopulationDisclosure.valueFilterRefusal judgement))
                        else
                            match! store.QueryPopulation(scope, query) with
                            | Error error -> return Error error
                            | Ok answer ->
                                return
                                    Ok {
                                        Result = answer
                                        VerdictFor = verdictFor
                                        Judgement = judgementOf answer
                                    }
        }

    /// What the answer may report: the ranking's disclosure, the gated
    /// summary and the reason a magnitude block was withheld.
    let disclose (judged: JudgedPopulation) : DisclosedPopulation =
        PopulationDisclosure.disclose judged.VerdictFor judged.Result.Ranked judged.Judgement judged.Result.Stats