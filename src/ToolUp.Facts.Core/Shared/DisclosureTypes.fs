// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

namespace ToolUp.Facts

open Fuaran.Facts

open ToolUp.Platform.VectorKnowledgeTypes

// ─── Disclosure egress predicate ─────────────────────────
//
// THE disclosure predicate — `fact × egress-surface → allow/deny` — in one
// place, shared by every egress choke point (retrieval, tool results,
// narrative publication) and never re-implemented per surface. The choke
// points consume it through the fact-companion-free `IFactDisclosureGate`
// seam (`ToolUp.Platform.VectorKnowledgeTypes`); the gate implementation
// in the server companion is the only caller that also holds the typed
// `Fact`, so classification and enforcement cannot drift apart.
//
// `Internal` facts stay fully first-class *inputs* to server-side
// computation and internal audit — this predicate restricts the answer
// composer's egress doors, never computation (plan D14).

/// Resolves a `Restricted` policy ref at an egress surface.
///
///  - `Some true`  — the named policy permits disclosure at this surface.
///  - `Some false` — the named policy forbids it.
///  - `None`       — the policy is unknown to this deployment ⇒ **deny**
///    (conservative resolution; an unrecognised policy ref must never
///    fail open).
///
/// A typed policy vocabulary is a later metric-pack concern (plan open
/// question 7) — until one lands, deployments run the conservative
/// default below and every `Restricted` fact is denied at every door.
type DisclosurePolicyResolver = string -> FactEgressSurface -> bool option

module DisclosurePolicyResolver =
    /// The conservative default: no policy vocabulary is registered, so
    /// every `Restricted` policy ref resolves as unknown ⇒ deny.
    let denyUnknown: DisclosurePolicyResolver = fun _ _ -> None

// ─── Viewer-aware resolution ─────────────────────────────
//
// `DisclosurePolicyResolver` receives no principal and no role, so a
// `Restricted` fact is visible to everyone or to no one at a surface. The
// viewer-aware resolver below sits BESIDE it — the existing type and every
// composition supplying it are untouched — and additionally sees who is
// looking. The gate, never the caller, builds the `DisclosureViewer`: from
// the platform-resolved access context of the request, or, for a carried
// scope with no request (a job, a webhook), as the least-privileged viewer.

/// Who a disclosure decision is made for. Built by the
/// disclosure gate from the request's resolved access context and the
/// team's output-visibility level; a caller can neither supply nor widen it.
type DisclosureViewer = {
    /// The viewer's role in the team whose scope is being read. `None` when
    /// the viewer is not a member, when no team store is composed to say, or
    /// when there is no resolved viewer at all.
    TeamRole: ToolUp.Platform.TeamRole option
    /// Whether the viewer holds `PlatformRole.PlatformAdmin`.
    IsPlatformAdmin: bool
    /// The output-visibility level in force for the team whose scope is
    /// being read; `TeamVisible` outside a team scope.
    OutputVisibility: ToolUp.Platform.TeamVisibilityLevel
}

/// Constructors for `DisclosureViewer`.
module DisclosureViewer =
    /// The viewer a check evaluates as when no viewer was resolved — a job
    /// or a webhook running over a carried scope, or a door whose output
    /// reaches an audience wider than the requester. No team role, not a
    /// platform admin: it sees exactly what `TeamVisible` output admits.
    let leastPrivileged (outputVisibility: ToolUp.Platform.TeamVisibilityLevel) : DisclosureViewer = {
        TeamRole = None
        IsPlatformAdmin = false
        OutputVisibility = outputVisibility
    }

/// Resolves a `Restricted` policy ref at an egress surface FOR A VIEWER.
/// Same answers as `DisclosurePolicyResolver` — `Some true`
/// permits, `Some false` forbids, `None` is an unknown policy and denies —
/// with the viewer as a further input.
type ViewerAwareDisclosurePolicyResolver = string -> FactEgressSurface -> DisclosureViewer -> bool option

/// Constructors for `ViewerAwareDisclosurePolicyResolver`.
module ViewerAwareDisclosurePolicyResolver =
    /// Lift a viewer-blind resolver: the viewer is ignored, so a gate given
    /// this decides exactly as it did with the resolver alone.
    let ofResolver (resolve: DisclosurePolicyResolver) : ViewerAwareDisclosurePolicyResolver =
        fun policyRef surface _ -> resolve policyRef surface

    /// The shipped viewer-aware rule: the deployment's policy must permit
    /// the surface (an unknown policy still denies), AND the team's output
    /// visibility must admit the viewer (`TeamOutputVisibility.canSee`).
    /// Module permission is deliberately not consulted: permission governs
    /// USE of a module, the team's policy governs who sees its output.
    let withTeamOutputVisibility (resolve: DisclosurePolicyResolver) : ViewerAwareDisclosurePolicyResolver =
        fun policyRef surface viewer ->
            resolve policyRef surface
            |> Option.map (fun permitted ->
                permitted
                && ToolUp.Platform.TeamOutputVisibility.canSee
                    viewer.OutputVisibility
                    viewer.TeamRole
                    viewer.IsPlatformAdmin)

module DisclosureEgress =

    /// The one disclosure predicate. Pure — evaluation over
    /// the classification alone; the calling gate supplies scope
    /// resolution and audit.
    ///
    ///  - `Surfaceable` ⇒ disclosable at every egress surface (composition
    ///    policy above this layer may still narrow — never widen).
    ///  - `Internal` ⇒ never disclosable; the verdict names the
    ///    classification (`"Internal"`) as its policy ref.
    ///  - `Restricted policyRef` ⇒ disclosable only when `resolvePolicy`
    ///    affirmatively permits it at this surface; unknown ⇒ deny.
    let evaluate
        (resolvePolicy: DisclosurePolicyResolver)
        (surface: FactEgressSurface)
        (disclosure: Disclosure)
        : FactDisclosureVerdict =
        match disclosure with
        | Surfaceable -> FactDisclosable
        | Internal -> FactNotDisclosable "Internal"
        | Restricted policyRef ->
            match resolvePolicy policyRef surface with
            | Some true -> FactDisclosable
            | Some false
            | None -> FactNotDisclosable policyRef

    /// The predicate over a full fact — sugar for gate implementations.
    let evaluateFact (resolvePolicy: DisclosurePolicyResolver) (surface: FactEgressSurface) (fact: Fact) =
        evaluate resolvePolicy surface fact.Disclosure

    /// The predicate for a viewer — `evaluate` with a
    /// viewer-aware resolver. `Surfaceable` and `Internal` are decided
    /// exactly as `evaluate` decides them; only a `Restricted` fact consults
    /// the viewer, and a denial names its policy ref, never the value.
    let evaluateForViewer
        (resolvePolicy: ViewerAwareDisclosurePolicyResolver)
        (surface: FactEgressSurface)
        (viewer: DisclosureViewer)
        (disclosure: Disclosure)
        : FactDisclosureVerdict =
        match disclosure with
        | Surfaceable -> FactDisclosable
        | Internal -> FactNotDisclosable "Internal"
        | Restricted policyRef ->
            match resolvePolicy policyRef surface viewer with
            | Some true -> FactDisclosable
            | Some false
            | None -> FactNotDisclosable policyRef

/// Reserved event-type discriminator for the disclosure-deny audit trail.
/// Rides the fact store's `_facts` source module (`FactEvents.SourceModule`)
/// so `IEventStore.ReadBySource scope "_facts"` returns asserts,
/// supersessions, and denies as one queryable record (GP 6).
module DisclosureEvents =
    /// A disclosure check denied a fact at an egress surface.
    [<Literal>]
    let DeniedType = "FactDisclosureDenied"

    /// A declared declassification routine cleared inherited taint on a
    /// fact that then disclosed (every declassification is an auditable
    /// event, GP 6). Rides the same `_facts` source module as
    /// the deny trail, so the whole disclosure story is one queryable
    /// record.
    [<Literal>]
    let DeclassifiedType = "FactDisclosureDeclassified"

    /// A fact carrying at least one contributing party's restricted data
    /// disclosed at an egress surface (the per-party **access** facet, plan
    /// D4). Emitted ONLY when the disclosed fact has
    /// a contributing contributor scope, so a deployment that declares no
    /// party never sees this row and stays byte-for-byte as before (GP 11 /
    /// GP 13). Rides the same `_facts` source module, so contribution,
    /// access, refusal and declassification are one queryable record.
    [<Literal>]
    let AccessedType = "FactDisclosureAccessed"

/// Payload of a `FactDisclosureDenied` audit event (JSON-serialised into
/// `ModuleEvent.Payload`). PII-free: identifiers + classification only —
/// the denied *value* never rides the audit row.
type FactDisclosureDeniedEvent = {
    /// Canonical surface name (`FactEgressSurface.toString`).
    Surface: string
    FactId: string
    /// Registered metric id of the denied fact; empty when the id was
    /// unresolvable in scope.
    Metric: string
    /// Why: `"Internal"`, the `Restricted` policy ref, `"unknown-fact"`
    /// for an id the scope cannot see, or a `purpose-*` ref for
    /// a claim outside the surface's allowed purpose set.
    PolicyRef: string
    /// The principal whose egress was refused.
    Principal: string
    /// The purpose the request claimed; empty when no
    /// taxonomy is declared (facet absent) or the request claimed none.
    Purpose: string
    /// The taxonomy version the claim was judged against;
    /// empty when the facet is absent.
    TaxonomyVersion: string
    /// Every contributing party whose restricted data reaches
    /// this fact's lineage (the **contribution** facet, plan D4). Empty in
    /// a deployment that declares no contributor scope, so a per-party
    /// projection is derivable from this one stream without a second
    /// (GP 6).
    ContributorScopes: string list
    /// The contributing parties whose policy this derivation
    /// path did NOT satisfy: the parties that caused the refusal. Names the
    /// party, never the counterparty's data.
    UnsatisfiedScopes: string list
}

// ─── Taint-propagating disclosure vocabulary ─────────────
//
// The licensed-data story: a `Restricted` policy gains an opt-in
// **`TaintPropagating`** mode. Anything *derived* from a restricted input
// inherits the restriction — unless the derivation path crosses a declared
// **declassification routine** (a catalog entry carrying `Declassifies:
// true` + rationale, every crossing an auditable event). Information-flow
// control implemented as *data* on the existing derivation walk, not a
// type system — a routine is data the gate reads, never code the gate
// special-cases. The default stays permissive (deriving disclosable
// insight from confidential inputs is the point): no policy declared ⇒ the
// conservative resolver, no declassifier ⇒ no path ever clears taint,
// and — crucially — an empty config is byte-for-byte the gate without a
// taint walk (GP 11 / GP 13; plan D17).
//
// Honesty boundary (restated from the plan): this is NOT statistical
// disclosure control / inference-control. It propagates a *declared*
// classification along *recorded* derivation edges; it makes no claim
// about what a determined reader could infer from an aggregate.

/// The disclosure mode of a `Restricted` policy. `Plain` is
/// the policy as a plain classification — it governs only the facts directly
/// classified under it. `TaintPropagating` additionally taints everything
/// derived from such a fact (see `DisclosureTaint`), until a declared
/// declassification routine clears it.
type DisclosureMode =
    | Plain
    | TaintPropagating

/// A registered disclosure policy — the typed vocabulary a deployment
/// declares at compose time so `Restricted(policyRef)` refs resolve to a
/// real per-surface allow/deny stance. This is the first
/// concrete source the `DisclosurePolicyResolver` seam has had;
/// an undeclared ref still resolves as unknown ⇒ deny (conservative
/// default unchanged).
type DisclosurePolicy = {
    /// The ref carried by `Restricted(policyRef)`; the registry key.
    PolicyRef: string
    Mode: DisclosureMode
    /// The egress surfaces at which the policy permits *direct* disclosure
    /// of a fact classified under it. A surface absent from the list is
    /// denied; an empty list is a fully-sealed policy (denied everywhere).
    /// Taint of *derived* facts is governed separately by `DisclosureTaint`
    /// — this stance is only about a directly-classified fact's own egress.
    PermitSurfaces: FactEgressSurface list
    /// The **contributing party** this policy belongs to, as a
    /// value-typed party id (plan D4). Deliberately NOT an auth principal:
    /// a contributor scope is a declared data-provenance dimension of the
    /// composition, not an identity the request carries — it is resolved
    /// from the fact's own registered policy on the server side and can
    /// never be asserted by a caller.
    ///
    /// `None` (the shipped shape) ⇒ the policy makes no per-party claim and
    /// behaves as an unscoped policy: its taint is cleared by any
    /// declared declassification routine. `Some party` opts the policy into
    /// the multi-party conjunction, at which point only a routine that names
    /// `party` in its `AcceptingScopes` can clear its taint — one party's
    /// consent can never launder another's data (plan D3).
    ContributorScope: string option
}

/// Catalog metadata declaring a deterministic operation a **declassification
/// routine**: its output is disclosable regardless of tainted
/// inputs, because the operation is an approved information-losing transform
/// (aggregation-over-k, an approved index formula). A routine is *data* —
/// the `OperationId` matches a `Computed(operationId, _, _)` method; the
/// gate reads this catalog and never special-cases an operation in code.
type DeclassificationRoutine = {
    /// The `Computed` operation id whose output declassifies its inputs.
    OperationId: string
    /// Why this operation is a safe declassifier — recorded verbatim on
    /// every crossing (GP 6), so the audit trail explains the exemption.
    Rationale: string
    /// The contributor scopes that **accept** this routine as a
    /// declassifier of their own restricted data (plan D3). Fail-closed by
    /// construction: a party-scoped policy's taint is cleared only when this
    /// list names that party, so the empty list (the shipped shape) accepts
    /// *no* party and can never launder a scoped contribution. An
    /// **unscoped** policy is unaffected — it is cleared by any declared
    /// routine (GP 11), so a deployment that declares
    /// no contributor scope never pays for the conjunction (GP 13).
    ///
    /// A scope named here that no registered policy declares is inert: it
    /// clears nothing. Acceptance is a claim about a party that exists.
    AcceptingScopes: string list
    /// The versions of the operation this routine clears, each matched
    /// exactly against the second field of a `Computed(operationId,
    /// version, _)` method (a declared forecast's `<name>@<version>`, a
    /// derived table's `v<schemaVersion>`). Empty means every version, now
    /// and later. A routine that names versions clears nothing at a crossing
    /// of any other version, or of a version the taint index did not record,
    /// so an acceptance given for one method is never inherited by a method
    /// added afterwards.
    Versions: string list
}

/// The taint configuration a deployment registers at compose time: the policy vocabulary keyed by policy ref + the
/// declassification catalog keyed by operation id. Inert when empty
/// (`DisclosureTaintConfig.empty`): the gate then behaves byte-for-byte as
/// the gate without a taint walk (GP 11).
type DisclosureTaintConfig = {
    Policies: Map<string, DisclosurePolicy>
    Declassifiers: Map<string, DeclassificationRoutine>
}

/// What a `DisclosureTaintConfig` can withhold at the egress surfaces asked
/// about — the reading a deployment's advertised withholding
/// is checked against. `Internal` facts are withheld under every
/// configuration; this is about `Restricted` refs, which a configuration
/// decides.
type WithholdingReach =
    /// No policy is registered, so every `Restricted` ref is unknown and
    /// denies (the conservative default). Withholding is real; it is not
    /// configured.
    | Unregistered
    /// Policies are registered, none can taint, and none denies any surface
    /// asked about: no declared ref can be withheld there, so a withheld
    /// point is unreachable at those surfaces.
    | CannotWithhold
    /// Something can be withheld: the policies that can taint (a
    /// `TaintPropagating` mode or a contributor scope), and for each policy
    /// the asked-about surfaces it denies.
    | CanWithhold of taintSources: string list * denials: (string * FactEgressSurface list) list

module DisclosureTaintConfig =

    /// The inert config — no policy vocabulary, no declassifiers. A gate
    /// built with this is indistinguishable from the gate without a taint walk.
    let empty: DisclosureTaintConfig = {
        Policies = Map.empty
        Declassifiers = Map.empty
    }

    /// Build a config from a list of policies + declassification routines
    /// (the compose-time registration shape). Later entries win on a
    /// duplicate key.
    let ofLists
        (policies: DisclosurePolicy list)
        (declassifiers: DeclassificationRoutine list)
        : DisclosureTaintConfig =
        {
            Policies = policies |> List.map (fun p -> p.PolicyRef, p) |> Map.ofList
            Declassifiers = declassifiers |> List.map (fun r -> r.OperationId, r) |> Map.ofList
        }

    /// Nothing registered ⇒ the gate skips the taint walk entirely and is
    /// byte-for-byte the gate without a taint walk (GP 13).
    let isEmpty (config: DisclosureTaintConfig) : bool =
        config.Policies.IsEmpty && config.Declassifiers.IsEmpty

    /// Whether a policy can taint: a `TaintPropagating` mode or a
    /// contributor scope. The one definition `isTaintInert` and
    /// `withholdingReachAt` share.
    let private canTaint (policy: DisclosurePolicy) : bool =
        policy.Mode <> Plain || Option.isSome policy.ContributorScope

    /// Whether the taint walk can change nothing under this
    /// config: no registered policy is `TaintPropagating`, none declares a
    /// `ContributorScope`, and no declassification routine is registered.
    /// The walk then arrives exactly where an empty walk starts (no inherited
    /// taint, no crossing, no contributor beyond the judged fact's own), so a
    /// door may decide without building the derivation graph. The policies
    /// still matter for their per-surface stance (`resolver`), which reads no
    /// graph. An empty config is taint-inert; the converse does not hold.
    ///
    /// The one definition every door reads (the disclosure gate today), so
    /// "this deployment cannot taint" is never decided twice.
    let isTaintInert (config: DisclosureTaintConfig) : bool =
        config.Declassifiers.IsEmpty
        && config.Policies |> Map.forall (fun _ policy -> not (canTaint policy))

    /// Every egress surface, in declaration order. A test holds it to the
    /// union's cases, so a surface added later cannot be missing here.
    let allSurfaces: FactEgressSurface list = [
        FactRetrieval
        FactToolResult
        FactNarrativePublication
        FactExport
        FactWebhook
        FactPeerEgress
        FactBrowse
        FactTeamPublication
        FactEmail
    ]

    /// What the config can withhold at `surfaces`. A policy
    /// withholds at a surface it does not permit (an unregistered ref denies
    /// at every surface, which `Unregistered` states); a policy that can
    /// taint withholds derived facts whatever it permits. The reading a
    /// deployment's advertised withholding is checked against: where it is
    /// `CannotWithhold`, a withheld-point note is unreachable.
    ///
    /// Distinct from `isTaintInert`, which asks only whether the taint walk
    /// can change a verdict: a `Plain` policy that permits few surfaces is
    /// taint-inert and still withholds at the rest.
    let withholdingReachAt (surfaces: FactEgressSurface list) (config: DisclosureTaintConfig) : WithholdingReach =
        if config.Policies.IsEmpty then
            Unregistered
        else
            let policies = config.Policies |> Map.toList |> List.map snd

            let taintSources = policies |> List.filter canTaint |> List.map _.PolicyRef

            let denials =
                policies
                |> List.choose (fun policy ->
                    match surfaces |> List.filter (fun s -> not (List.contains s policy.PermitSurfaces)) with
                    | [] -> None
                    | denied -> Some(policy.PolicyRef, denied))

            if taintSources.IsEmpty && denials.IsEmpty then
                CannotWithhold
            else
                CanWithhold(taintSources, denials)

    /// `withholdingReachAt` every egress surface.
    let withholdingReach (config: DisclosureTaintConfig) : WithholdingReach = withholdingReachAt allSurfaces config

    /// The `DisclosurePolicyResolver` built from the registered
    /// policies — the policy vocabulary the resolver seam has
    /// lacked. A registered ref permits a surface iff it is in the policy's
    /// `PermitSurfaces`; an *unregistered* ref stays unknown ⇒ deny, so the
    /// conservative default is preserved for undeclared refs.
    let resolver (config: DisclosureTaintConfig) : DisclosurePolicyResolver =
        fun policyRef surface ->
            config.Policies.TryFind policyRef
            |> Option.map (fun policy -> List.contains surface policy.PermitSurfaces)

    /// Whether a policy ref is registered as `TaintPropagating` (an
    /// unregistered or `Plain` ref is not — taint only flows from a
    /// declared taint-propagating source).
    let isTaintPropagating (config: DisclosureTaintConfig) (policyRef: string) : bool =
        match config.Policies.TryFind policyRef with
        | Some policy -> policy.Mode = TaintPropagating
        | None -> false

    /// The declassification routine registered for a `Computed` operation
    /// id, when any.
    let declassifierFor (config: DisclosureTaintConfig) (operationId: string) : DeclassificationRoutine option =
        config.Declassifiers.TryFind operationId

    // ── Contributor scope + policy conjunction ────────
    //
    // Contributor scope is resolved from the REGISTERED POLICY, never from
    // anything the caller supplies: `scopeOf` is a lookup in the composed
    // vocabulary keyed by the ref the fact itself carries. There is no
    // request-borne party claim anywhere in this file, and that is the
    // point — a party id a caller could assert would be an authorisation
    // token, and this is a provenance dimension.

    /// The contributing party a registered policy belongs to.
    /// `None` for an unscoped policy AND for an unregistered ref — an
    /// unregistered ref is not a taint source at all (see
    /// `isTaintPropagating`), so it never reaches the conjunction.
    let scopeOf (config: DisclosureTaintConfig) (policyRef: string) : string option =
        config.Policies.TryFind policyRef |> Option.bind _.ContributorScope

    /// Every contributor scope the composed policy vocabulary declares,
    /// distinct and ordered. Empty ⇒ a single-party (or party-agnostic)
    /// deployment: the conjunction machinery is inert (GP 13).
    let contributorScopes (config: DisclosureTaintConfig) : string list =
        config.Policies
        |> Map.toList
        |> List.choose (fun (_, policy) -> policy.ContributorScope)
        |> List.distinct
        |> List.sort

    /// Whether a declassification routine, crossed at `version` of its
    /// operation, may clear the taint of the named policy — the single
    /// decision point of every declassification.
    ///
    /// **Fail-closed, on both conditions, which must both hold.** The
    /// version: a routine whose `Versions` is empty clears at every version;
    /// one that names versions clears only at a crossing whose version it
    /// names, and never at a crossing whose version is unknown (`None`). The
    /// party: an unscoped policy is cleared by the routine (the policy makes
    /// no party claim); a party-scoped policy is cleared ONLY by a routine
    /// whose `AcceptingScopes` names that party, so absent, unknown or
    /// unevaluable acceptance never clears and an unsatisfied party's
    /// restriction survives every other party's declassification.
    let routineClears
        (config: DisclosureTaintConfig)
        (routine: DeclassificationRoutine)
        (version: string option)
        (policyRef: string)
        : bool =
        let versionNamed =
            match routine.Versions, version with
            | [], _ -> true
            | named, Some crossed -> List.contains crossed named
            | _, None -> false

        versionNamed
        && match scopeOf config policyRef with
           | None -> true
           | Some party -> List.contains party routine.AcceptingScopes


    /// The closed label alphabet a deployment declares: its
    /// registered `TaintPropagating` policy refs, distinct and sorted. A
    /// `Plain` policy never taints and an unregistered ref is not a taint
    /// source at all, so neither is a label. Closed because the vocabulary
    /// is compose-time data, which is what makes the lattice laws checkable
    /// EXHAUSTIVELY over a deployment rather than only sampled.
    let taintVocabulary (config: DisclosureTaintConfig) : string list =
        config.Policies
        |> Map.toList
        |> List.choose (fun (policyRef, policy) ->
            if policy.Mode = TaintPropagating then
                Some policyRef
            else
                None)
        |> List.distinct
        |> List.sort

// ─── The taint label lattice ─────────────────────────────
//
// Taint was a `string list` of policy refs, combined wherever two lineages
// met by `List.collect … |> List.distinct`: a join in fact, with no name,
// no stated law, and no test that it is one. `TaintLabel` gives it a type. A `TaintLabel` is the SET of taint-propagating
// policy refs a value's lineage carries, ordered by inclusion — `bottom`
// (nothing reaches the value) at the foot, the whole declared vocabulary
// at the head.
//
// `join` is the least upper bound: what a value carries when two lineages
// meet. It is associative, commutative, idempotent, and has `bottom` as a
// two-sided identity. `narrowsTo` is the ONE operator in the model that
// moves DOWN the lattice, and it moves only as far as a declared
// declassification routine is entitled to move it at the version of its
// operation crossed (`routineClears` above). Nothing else can lower
// a label — which is the property every downstream claim rests on, and the
// reason declassification is a single named operator rather than a
// scattering of filters.
//
// **The laws are executable, and parameterised over the operator under
// test.** `joinLawFailuresOf` / `narrowingLawFailuresOf` return a readable
// sentence per violation rather than asserting, so each is consumed twice:
// bound to the real operator and asserted empty, and bound to a
// deliberately-broken one to assert the specific law that must catch it
// fires. A law that stopped having teeth fails its go-red control instead
// of quietly passing everywhere. And because the vocabulary is closed,
// `vocabulary` enumerates every label a deployment can express, so the
// laws are checked over all of them and not only over samples.

/// The taint a value's lineage carries: the set of taint-propagating
/// policy refs that reach it. Built only through the `TaintLabel` module —
/// the `string list` representation is retired behind the type, so no
/// caller can combine two labels by concatenating them and no caller can
/// lower one except through `narrowsTo`.
type TaintLabel = private TaintRefs of Set<string>

module TaintLabel =

    /// The clean label: no policy reaches the value. The join's identity
    /// and the bottom of the order.
    let bottom: TaintLabel = TaintRefs Set.empty

    /// The label carrying exactly one policy ref.
    let ofPolicyRef (policyRef: string) : TaintLabel = TaintRefs(Set.singleton policyRef)

    /// The label carrying every ref given. Order and duplicates are
    /// immaterial — which is the whole point of the type.
    let ofPolicyRefs (policyRefs: string seq) : TaintLabel = TaintRefs(Set.ofSeq policyRefs)

    /// The refs a label carries, distinct and sorted.
    let policyRefs (TaintRefs refs) : string list = Set.toList refs

    /// Nothing reaches the value.
    let isBottom (TaintRefs refs) : bool = Set.isEmpty refs

    /// Whether the named policy reaches the value.
    let contains (policyRef: string) (TaintRefs refs) : bool = Set.contains policyRef refs

    /// The least upper bound — what a value carries when two lineages meet.
    let join (TaintRefs a) (TaintRefs b) : TaintLabel = TaintRefs(Set.union a b)

    /// The join of many. `bottom` over an empty sequence, which is the
    /// identity law doing its work rather than a special case.
    let joinAll (labels: TaintLabel seq) : TaintLabel = Seq.fold join bottom labels

    /// The lattice order: `a` is at or below `b` when joining it into `b`
    /// adds nothing.
    let below (a: TaintLabel) (b: TaintLabel) : bool = join a b = b

    /// Declassification — the ONE operator that LOWERS a label. `clears` is
    /// the routine's entitlement predicate
    /// (`DisclosureTaintConfig.routineClears config routine version`): at a
    /// version the routine clears, an unscoped policy is cleared and a
    /// party-scoped one only by a routine that party accepted. So one
    /// party's consent can never lower another party's label, and no other
    /// code path can lower one at all.
    let narrowsTo (clears: string -> bool) (TaintRefs refs) : TaintLabel =
        TaintRefs(refs |> Set.filter (clears >> not))

    /// The refs `narrowsTo` would drop — what a crossing actually cleared.
    /// Empty ⇒ the routine cleared nothing, so the crossing declassified
    /// nothing and is not recorded as one.
    let clearedBy (clears: string -> bool) (TaintRefs refs) : string list = refs |> Set.filter clears |> Set.toList

    /// The label as the RUNTIME tier's egress decision sees
    /// it. The projection across the tier boundary, written on this side
    /// because this is the side that can see both types: `ToolUp.Facts`
    /// depends on `ToolUp.Platform`, never the reverse, so the egress
    /// seam cannot name `TaintLabel` and names its mirror instead (the
    /// cross-pillar rule's second shape — a data mirror plus a drift
    /// check, not a type reference).
    ///
    /// The result is always LABELLED, including for `bottom`: a computed
    /// lineage that carries nothing is `EgressLabel.clean`, which is a
    /// different value from `EgressLabel.unlabelled` and is exactly the
    /// distinction the verified profile refuses on. A surface that has a
    /// `TaintLabel` at all has computed one; only a surface with NO
    /// label is unlabelled, and it says so by not calling this.
    let toEgressLabel (label: TaintLabel) : ToolUp.Platform.EgressLabel =
        ToolUp.Platform.EgressLabel.ofPolicyRefs (policyRefs label)

    /// A readable rendering for law-failure messages.
    let render (label: TaintLabel) : string =
        if isBottom label then
            "(clean)"
        else
            policyRefs label |> String.concat "+"

    /// Every label expressible over a closed policy vocabulary — its power
    /// set, `2^n` labels. This is what makes the laws checkable
    /// exhaustively; keep the vocabulary small when calling it, because the
    /// associativity law is cubic in the result.
    let vocabulary (policyRefs: string list) : TaintLabel list =
        policyRefs
        |> List.distinct
        |> List.sort
        |> List.fold
            (fun acc policyRef ->
                acc
                @ (acc |> List.map (fun (TaintRefs refs) -> TaintRefs(Set.add policyRef refs))))
            [ bottom ]

    /// Every way the join under test fails a lattice law over `labels`, as
    /// readable sentences. A broken law fails at many points at once, so
    /// each failure names the labels that witness it. Parameterised over
    /// the operator so a test can perturb it and prove the check has teeth.
    let joinLawFailuresOf (j: TaintLabel -> TaintLabel -> TaintLabel) (labels: TaintLabel list) : string list =
        let coveredBy a b = j a b = b

        [
            for a in labels do
                if j a a <> a then
                    yield sprintf "join is not idempotent at %s" (render a)

                if j bottom a <> a then
                    yield sprintf "bottom is not a LEFT identity at %s" (render a)

                if j a bottom <> a then
                    yield sprintf "bottom is not a RIGHT identity at %s" (render a)

            for a in labels do
                for b in labels do
                    if j a b <> j b a then
                        yield sprintf "join is not commutative at %s / %s" (render a) (render b)

                    let ab = j a b

                    if not (coveredBy a ab && coveredBy b ab) then
                        yield sprintf "the join does not cover its parts at %s / %s" (render a) (render b)

            for a in labels do
                for b in labels do
                    for c in labels do
                        if j (j a b) c <> j a (j b c) then
                            yield sprintf "join is not associative at %s / %s / %s" (render a) (render b) (render c)
        ]

    /// The join laws bound to the real `join`.
    let joinLawFailures (labels: TaintLabel list) : string list = joinLawFailuresOf join labels

    /// Every way the narrowing under test fails a declassification law,
    /// given the entitlement predicate it is handed. Same shape and same
    /// reason as `joinLawFailuresOf`.
    let narrowingLawFailuresOf
        (n: (string -> bool) -> TaintLabel -> TaintLabel)
        (clears: string -> bool)
        (labels: TaintLabel list)
        : string list =
        [
            for a in labels do
                let narrowed = n clears a

                if not (below narrowed a) then
                    yield
                        sprintf "narrowing did not LOWER the label at %s — it produced %s" (render a) (render narrowed)

                if n clears narrowed <> narrowed then
                    yield sprintf "narrowing is not idempotent at %s" (render a)

                if n (fun _ -> false) a <> a then
                    yield sprintf "a routine entitled to clear nothing still lowered the label at %s" (render a)

                if not (isBottom (n (fun _ -> true) a)) then
                    yield sprintf "a routine entitled to clear everything left taint behind at %s" (render a)

                for policyRef in policyRefs a do
                    if contains policyRef narrowed <> not (clears policyRef) then
                        yield
                            sprintf
                                "narrowing cleared the wrong refs at %s: the ref %s %s"
                                (render a)
                                policyRef
                                (if clears policyRef then
                                     "survived a routine entitled to clear it"
                                 else
                                     "was cleared by a routine not entitled to clear it")

            for a in labels do
                for b in labels do
                    if below a b && not (below (n clears a) (n clears b)) then
                        yield sprintf "narrowing is not monotone at %s / %s" (render a) (render b)
        ]

    /// The narrowing laws bound to the real `narrowsTo`.
    let narrowingLawFailures (clears: string -> bool) (labels: TaintLabel list) : string list =
        narrowingLawFailuresOf narrowsTo clears labels

/// A finding raised alongside a disclosure verdict: something
/// the verdict's reader must be told that is not itself an allow or a deny.
/// A finding never changes a verdict — it qualifies the EVIDENCE the
/// verdict rests on — which is why it is a separate value and not a third
/// verdict case (`DisclosureEgress.evaluate` is unchanged).
[<RequireQualifiedAccess>]
type DisclosureFinding =
    /// The named facts' upstream was INFERRED from evidence linkage (the
    /// evidence projection: a fact's `Evidence.InputHashes` matched against
    /// whichever fact emitted that data-object version as `Series`) rather
    /// than COMPUTED from the transform tree that produced them. That
    /// inference is sound only where a derivation is routed through a series
    /// output; a derivation that is not is invisible to it, and an invisible
    /// upstream carries no taint at all. So a verdict resting on inference
    /// is weaker than one resting on computation, and this is how every
    /// party is told which of the two it was given.
    | LineageInferred of factIds: string list

module DisclosureFinding =

    /// Stable, greppable ref for the inferred-lineage finding — the same
    /// role `DisclosureContributorScope.UnsatisfiedPrefix` plays for the
    /// conjunction refusal.
    [<Literal>]
    let LineageInferredRef = "lineage-inferred"

    let describe (finding: DisclosureFinding) : string =
        match finding with
        | DisclosureFinding.LineageInferred factIds ->
            sprintf
                "%s: the lineage of %d fact(s) was inferred from evidence linkage rather than computed from a transform tree (%s)"
                LineageInferredRef
                (List.length factIds)
                (String.concat ", " factIds)

/// Payload of a `FactDisclosureDeclassified` audit event (JSON-serialised into `ModuleEvent.Payload`). PII-free: the fact being
/// disclosed, the declassifier fact on its derivation path, the operation
/// id + catalog rationale, the surface, and the principal — never any
/// fact *value*.
type FactDisclosureDeclassifiedEvent = {
    /// Canonical surface name (`FactEgressSurface.toString`).
    Surface: string
    /// The disclosed fact whose derivation crossed the declassifier.
    FactId: string
    /// The declassifier fact on the path (a `Computed` fact whose operation
    /// is a declared routine) that cleared otherwise-inherited taint.
    DeclassifierFactId: string
    /// The declassifying operation id.
    OperationId: string
    /// The version of the operation that crossed: the second field of the
    /// declassifier's `Computed` method (a declared forecast's
    /// `<name>@<version>`). Empty when the taint index recorded no single
    /// version for the declassifier, which only a routine that names no
    /// version can have cleared.
    OperationVersion: string
    /// The rationale recorded from the catalog (why the exemption holds).
    Rationale: string
    /// The principal whose egress the declassification permitted.
    Principal: string
    /// The purpose the request claimed (grants stamp the
    /// declared why too); empty when the facet is absent.
    Purpose: string
    /// The taxonomy version the claim was judged against;
    /// empty when the facet is absent.
    TaxonomyVersion: string
    /// Every contributing party whose restricted data reaches
    /// the disclosed fact's lineage (the contribution facet).
    ContributorScopes: string list
    /// The contributing parties whose taint THIS crossing
    /// cleared, i.e. the parties that accepted this routine. Empty when the
    /// cleared policies declare no party (the unscoped shape), which is
    /// exactly the case in which no party accepted anything.
    AcceptedScopes: string list
}

/// Payload of a `FactDisclosureAccessed` audit event. The
/// per-party access facet: a fact carrying contributing parties' data left
/// through an egress surface. PII-free — ids, parties, surface, principal;
/// never a fact value. Emitted only when `ContributorScopes` is non-empty.
type FactDisclosureAccessedEvent = {
    /// Canonical surface name (`FactEgressSurface.toString`).
    Surface: string
    FactId: string
    /// Registered metric id of the disclosed fact.
    Metric: string
    /// The contributing parties whose restricted data reaches this fact.
    ContributorScopes: string list
    /// The principal the disclosure was made to.
    Principal: string
    /// The purpose the request claimed; empty when absent.
    Purpose: string
    /// The taxonomy version; empty when the facet is absent.
    TaxonomyVersion: string
}

/// The typed refusal vocabulary for a multi-party conjunction
/// failure. The verdict's policy ref names the **unsatisfied party**, not
/// the counterparty's policy internals and never its data: the refused
/// caller learns which consent is missing and nothing else.
module DisclosureContributorScope =

    /// The `FactNotDisclosable` ref for a derivation that failed one or
    /// more contributing parties' policies. Stable and greppable; the
    /// parties are already sorted+distinct by the walk.
    [<Literal>]
    let UnsatisfiedPrefix = "multi-party-unsatisfied:"

    let unsatisfiedRef (scopes: string list) : string =
        UnsatisfiedPrefix + String.concat "," scopes

// ─── Purpose-bound disclosure — the declared-why facet ───
//
// The disclosure model above gates *who* may receive *what*; mature
// governance regimes also demand the **declared why** — access justified
// by a stated purpose, with the purpose recorded. Purpose is a typed
// facet of the disclosure vocabulary: a composition declares its purpose
// taxonomy (a closed, versioned set of purpose ids + descriptions —
// plain declared data, not a policy engine), each egress surface carries
// the purposes it is *allowed* to serve, a request carries the purpose
// it *claims* (the ambient `FactPurposeContext` in the server companion),
// and the disclosure gate refuses a claim outside the surface's allowed
// set — an auditable refusal, like every other disclosure denial. Grants
// and denials both stamp the claimed purpose into the audit events above,
// so "who did what, why" is answerable from the trail. Because the
// taxonomy, the per-surface allowed sets, and the gate are all
// composition-declared data checked by readable code, purpose governance
// is part of the inspectable disclosure envelope — not runtime
// configuration a reviewer must trust blind. Opt-in (GP 13): no taxonomy
// declared ⇒ the facet is absent and behaviour is byte-for-byte today's
// (GP 11).

/// One declared purpose in the taxonomy: a stable id + a human-readable
/// description of what the purpose covers (for reviewers / admin UIs).
type DisclosurePurpose = {
    PurposeId: string
    Description: string
}

/// The closed, versioned purpose taxonomy a composition declares. Plain
/// declared data; the version is stamped into every
/// purpose-bearing audit event so the trail records *which* vocabulary a
/// claim was judged against.
type PurposeTaxonomy = {
    /// Taxonomy version, advanced by the composition when the id set
    /// changes — recorded verbatim in audit events.
    Version: string
    /// The closed purpose id set. A claim outside this set can never be
    /// in any surface's allowed set.
    Purposes: DisclosurePurpose list
}

/// The purpose configuration a deployment registers at compose time:
/// the taxonomy + the per-surface allowed sets — "this
/// disclosure route may serve these purposes". A surface absent from the
/// map serves NO purpose (default-deny-by-shape, the same posture as
/// `DisclosurePolicy.PermitSurfaces`).
type DisclosurePurposeConfig = {
    Taxonomy: PurposeTaxonomy
    /// Purpose ids each egress surface is allowed to serve.
    AllowedBySurface: Map<FactEgressSurface, string list>
}

module DisclosurePurposeConfig =

    /// The declared purpose ids (the closed vocabulary).
    let purposeIds (config: DisclosurePurposeConfig) : Set<string> =
        config.Taxonomy.Purposes |> List.map _.PurposeId |> Set.ofList

    /// The purposes a surface is allowed to serve; a surface absent from
    /// the map serves none (default-deny-by-shape).
    let allowedFor (config: DisclosurePurposeConfig) (surface: FactEgressSurface) : string list =
        config.AllowedBySurface.TryFind surface |> Option.defaultValue []

    /// Build a config from the taxonomy + per-surface allowed sets (the
    /// compose-time registration shape). Later entries win on a duplicate
    /// surface.
    let ofLists
        (taxonomy: PurposeTaxonomy)
        (allowed: (FactEgressSurface * string list) list)
        : DisclosurePurposeConfig =
        {
            Taxonomy = taxonomy
            AllowedBySurface = Map.ofList allowed
        }

// ─── A fact computed from named facts ────────────────────────────────
//
// A fact the assistant's pipeline computed (`PipelineAssertion`) names the
// facts it was computed from in its `Evidence.InputHashes`, one entry per
// input, each `fact:<id>`: the fact's content address under the reference
// kind a narrative cites a fact by. The entry is in the content-hash form
// (`InputHash.isContentHash`), so a reader tells it from a run token or a bare
// value hash, and it enters the derived fact's content address, so a moved
// input mints a new fact that supersedes the old within its lineage.
//
// The taint walk reads these entries as the derived fact's COMPUTED lineage:
// the computation named what flowed in, so nothing is inferred
// (`DisclosureTaint`).

/// The evidence entry naming a fact a derived fact was computed from.
[<RequireQualifiedAccess>]
module FactInput =

    /// The prefix every entry carries: the reference kind of a fact.
    [<Literal>]
    let Prefix = "fact:"

    /// The entry naming the fact `factId`.
    let ofFactId (factId: string) : string = Prefix + factId

    /// The fact an entry names, when it names one.
    let tryFactId (entry: string) : string option =
        if
            not (isNull entry)
            && entry.Length > Prefix.Length
            && entry.StartsWith(Prefix, System.StringComparison.Ordinal)
        then
            Some(entry.Substring Prefix.Length)
        else
            None

    /// The facts an evidence list names, in its order.
    let factIdsOf (inputs: string list) : string list = inputs |> List.choose tryFactId

// ─── The disclosure-taint index ──────────────────────────────────────
//
// What the taint walk reads of a scope, maintained by the writes that change
// it, so a gated check reads the index instead of listing every fact in the
// scope. A fact-to-fact derivation edge exists where a fact's evidence names
// a data-object version another fact produced as its `Series` value, and
// where it names another fact outright (`FactInput`);
// supersession is not a derivation and adds no edge, so a write only ever
// ADDS entries (a superseded fact stays a node: a downstream fact may still
// cite what it produced).
//
// The index is a join-semilattice: entries are keyed by content address and
// two entries for one address join field by field, so applying deltas is
// commutative, associative and idempotent, and the order writes land in
// cannot change it. Two writers of one address with different payloads (the
// content address does not cover a fact's classification) leave the JOIN,
// never the last writer's: every policy either named stays a taint source,
// and an address claiming two operations is no declassifier. Fail-closed.
//
// A node records the version of the operation its fact was computed by, so a
// routine narrowed to versions is decided from the index alone. A node
// persisted before versions were recorded reads as recording none
// (`DisclosureTaintIndex.ofEntries`): every routine that names no version
// decides it exactly as before, and a routine that names versions clears
// nothing at it until the store records the node again.

/// One fact as the taint walk reads it: the five facets of a fact the walk
/// consults, and nothing else.
type DisclosureTaintNode = {
    /// The `Restricted` policy refs the fact is classified under (one for a
    /// stored fact; more only where two payloads of one address joined).
    Policies: string list
    /// The `Computed` operation ids the fact came from (at most one for a
    /// stored fact). A node with exactly one may be a declassifier.
    Operations: string list
    /// The versions of those operations, each the second field of a
    /// `Computed` method (at most one for a stored fact). A routine that
    /// names versions clears at the node only when it holds exactly one.
    Versions: string list
    /// The data-object versions the fact was derived from, in evidence order.
    Inputs: string list
    /// The data-object versions the fact produced as its `Series` value.
    Produces: string list
}

/// Construction and the join of `DisclosureTaintNode`.
module DisclosureTaintNode =

    let private policiesOf (disclosure: Disclosure) : string list =
        match disclosure with
        | Restricted policyRef -> [ policyRef ]
        | Surfaceable
        | Internal -> []

    /// The node of a record that is not a fact: its classification and the
    /// evidence inputs it was derived from, in the form a fact's evidence names
    /// them. It names no operation, so no routine clears anything at it.
    let ofInputs (disclosure: Disclosure) (inputs: string list) : DisclosureTaintNode = {
        Policies = policiesOf disclosure
        Operations = []
        Versions = []
        Inputs = inputs
        Produces = []
    }

    /// The node a fact is.
    let ofFact (fact: Fact) : DisclosureTaintNode = {
        Policies = policiesOf fact.Disclosure
        Operations =
            match fact.Method with
            | Computed(operationId, _, _) -> [ operationId ]
            | HumanAsserted _
            | Imported _ -> []
        Versions =
            match fact.Method with
            | Computed(_, version, _) -> [ version ]
            | HumanAsserted _
            | Imported _ -> []
        Inputs = fact.Evidence.InputHashes
        Produces =
            match fact.Value with
            | Series(address, _) -> [ address.Text ]
            | _ -> []
    }

    /// The facts the node's evidence names outright (`FactInput`), in its
    /// order: its computed lineage.
    let namedInputs (node: DisclosureTaintNode) : string list = FactInput.factIdsOf node.Inputs

    /// The node's other evidence inputs: the data-object versions whose
    /// producers the walk infers.
    let inferredInputs (node: DisclosureTaintNode) : string list =
        node.Inputs |> List.filter (FactInput.tryFactId >> Option.isNone)

    /// The version of the node's operation, when it records exactly one: the
    /// version a crossing at the node is decided at. `None` for a node with
    /// none (one persisted before versions were recorded) or with two (a join
    /// of payloads that disagree).
    let versionOf (node: DisclosureTaintNode) : string option =
        match node.Versions with
        | [ version ] -> Some version
        | _ -> None

    /// Two nodes for one address. Equal nodes join to themselves, so a
    /// well-formed index keeps every field in the fact's own order; unequal
    /// nodes join to the sorted union of every field.
    let join (a: DisclosureTaintNode) (b: DisclosureTaintNode) : DisclosureTaintNode =
        if a = b then
            a
        else
            let union (x: string list) (y: string list) = x @ y |> List.distinct |> List.sort

            {
                Policies = union a.Policies b.Policies
                Operations = union a.Operations b.Operations
                Versions = union a.Versions b.Versions
                Inputs = union a.Inputs b.Inputs
                Produces = union a.Produces b.Produces
            }

/// The entries one write adds to the index: one per fact the write stored.
type DisclosureTaintDelta = {
    Entries: (string * DisclosureTaintNode) list
}

/// The disclosure-taint index of one scope: every stored fact's node, keyed by
/// content address.
type DisclosureTaintIndex = {
    Nodes: Map<string, DisclosureTaintNode>
}

/// The disclosure-taint index's construction, its deltas and its reads.
module DisclosureTaintIndex =

    /// The index of a scope holding no fact.
    let empty: DisclosureTaintIndex = { Nodes = Map.empty }

    /// The delta of a fact listing, as if each fact had just been written.
    let deltaOfFacts (facts: Fact list) : DisclosureTaintDelta = {
        Entries = facts |> List.map (fun f -> f.FactId, DisclosureTaintNode.ofFact f)
    }

    /// The delta of a write: a node for every fact the plan stores, asserted
    /// or superseding. A write that stores nothing adds nothing.
    let deltaOf (plan: WritePlan) : DisclosureTaintDelta = deltaOfFacts plan.Facts

    /// `index` with `delta` applied: each entry joined into the node already
    /// held for its address, or added.
    let apply (delta: DisclosureTaintDelta) (index: DisclosureTaintIndex) : DisclosureTaintIndex = {
        Nodes =
            delta.Entries
            |> List.fold
                (fun nodes (factId, node) ->
                    match Map.tryFind factId nodes with
                    | Some held -> Map.add factId (DisclosureTaintNode.join held node) nodes
                    | None -> Map.add factId node nodes)
                index.Nodes
    }

    /// The index rebuilt from a listing of every fact in a scope.
    let ofFacts (facts: Fact list) : DisclosureTaintIndex = apply (deltaOfFacts facts) empty

    /// The join of two indexes.
    let union (a: DisclosureTaintIndex) (b: DisclosureTaintIndex) : DisclosureTaintIndex =
        apply { Entries = Map.toList b.Nodes } a

    /// The addresses the index holds a node for.
    let factIds (index: DisclosureTaintIndex) : Set<string> =
        index.Nodes |> Map.toSeq |> Seq.map fst |> Set.ofSeq

    /// `index` without the nodes of addresses outside `factIds`: a store
    /// reconciling its index with the facts it holds.
    let restrictTo (factIds: Set<string>) (index: DisclosureTaintIndex) : DisclosureTaintIndex = {
        Nodes = index.Nodes |> Map.filter (fun factId _ -> factIds.Contains factId)
    }

    /// The node held for an address.
    let tryNode (factId: string) (index: DisclosureTaintIndex) : DisclosureTaintNode option = index.Nodes.TryFind factId

    /// The addresses of the facts that produced a version a node was derived
    /// from, in its evidence order. Built once per index, so every node asked
    /// about, held by the index or not, pays for the reverse map once.
    let producers (index: DisclosureTaintIndex) : DisclosureTaintNode -> string list =
        let producers =
            index.Nodes
            |> Map.toList
            |> List.collect (fun (factId, node) -> node.Produces |> List.map (fun version -> version, factId))
            |> List.groupBy fst
            |> List.map (fun (version, pairs) -> version, pairs |> List.map snd)
            |> Map.ofList

        fun node ->
            node.Inputs
            |> List.collect (fun version -> producers.TryFind version |> Option.defaultValue [])
            |> List.distinct

    /// The immediate upstream of every fact: the addresses of the facts that
    /// produced a version it was derived from, in its evidence order. Built
    /// once per index, so a walk pays for the reverse map once.
    let upstream (index: DisclosureTaintIndex) : string -> string list =
        let producers = producers index

        fun factId -> index.Nodes.TryFind factId |> Option.map producers |> Option.defaultValue []

    /// The part of the index a walk from `factIds`, or from a figure derived
    /// from `inputs`, can reach: the node of each id, of each fact an input
    /// names (`FactInput`) or whose produced version it is, and of everything
    /// those were derived from in turn. An id the index holds no node for has
    /// none here.
    let ancestry (factIds: string list) (inputs: string list) (index: DisclosureTaintIndex) : DisclosureTaintIndex =
        let producersOf =
            let asked = Set.ofList inputs

            index.Nodes
            |> Map.toList
            |> List.filter (fun (_, node) -> node.Produces |> List.exists asked.Contains)
            |> List.map fst

        let inferred = upstream index

        let parents (factId: string) =
            let named =
                tryNode factId index
                |> Option.map DisclosureTaintNode.namedInputs
                |> Option.defaultValue []

            named @ inferred factId

        let rec walk (reached: Set<string>) (pending: string list) =
            match pending with
            | [] -> reached
            | factId :: rest when reached.Contains factId -> walk reached rest
            | factId :: rest -> walk (reached.Add factId) (parents factId @ rest)

        restrictTo (walk Set.empty (factIds @ FactInput.factIdsOf inputs @ producersOf)) index

    /// The index as a flat entry list in address order: the shape a store
    /// persists.
    let toEntries (index: DisclosureTaintIndex) : (string * DisclosureTaintNode) list = Map.toList index.Nodes

    /// The index a persisted entry list describes; a repeated address joins.
    /// A node persisted before versions were recorded deserialises with no
    /// `Versions` list at all, and is read as recording none.
    let ofEntries (entries: (string * DisclosureTaintNode) list) : DisclosureTaintIndex =
        let recorded (factId: string, node: DisclosureTaintNode) =
            if isNull (box node.Versions) then
                factId, { node with Versions = [] }
            else
                factId, node

        apply
            {
                Entries = entries |> List.map recorded
            }
            empty

/// A fact store that keeps each scope's disclosure-taint index. The
/// disclosure gate reads a scope's index through this rather than listing
/// the scope's facts; a store that does not offer it is listed per check.
///
/// The answer holds a node for every fact the scope held when the read
/// started. A store whose index is missing rebuilds it once from its own
/// listing, writes it and logs the rebuild; nodes of addresses the store no
/// longer holds are dropped.
type IDisclosureTaintIndexSource =
    /// The disclosure-taint index of `scope`.
    abstract ReadTaintIndex: scope: ToolUp.Platform.ResolvedScope -> Async<DisclosureTaintIndex>

/// A fact store that can also read the taint ancestry of the facts a check
/// judges, so that the check's cost does not grow with the unrelated facts of
/// the scope. The disclosure gate asks for the ancestry where it is offered
/// and answered, and reads the whole index otherwise.
type IDisclosureTaintAncestrySource =
    inherit IDisclosureTaintIndexSource

    /// The nodes of `factIds`, and of everything they were derived from.
    /// `inputs` are the evidence inputs of figures the store holds no node for:
    /// what each names or was produced by is in the answer too, with its own
    /// ancestry.
    ///
    /// `Some` holds at least `DisclosureTaintIndex.ancestry` of the scope's
    /// index, each node as the index holds it, so a walk from any of `factIds`
    /// is the walk over the whole index. A node beyond the ancestry is harmless
    /// and a missing one is not: it would read as a fact derived from nothing.
    /// A store that cannot say its answer is complete answers `None`. An id the
    /// store holds no fact for has no node, and is no reason for `None`.
    abstract ReadTaintAncestry:
        scope: ToolUp.Platform.ResolvedScope * factIds: string list * inputs: string list ->
            Async<DisclosureTaintIndex option>

/// Where a store finds a figure it answered a read with: among its metric's
/// figures, at `Subject` or beneath it, whose period overlaps
/// `[PeriodFrom, PeriodTo)`. A figure's own subject and period name it alone;
/// the subject and window it was summed under name it among others, and its id
/// says which it is.
type FigurePlace = {
    /// The figure's subject, or one above it.
    Subject: SubjectRef
    /// The start of the figure's period, or of a window it overlaps
    /// (inclusive).
    PeriodFrom: System.DateTime
    /// The end of it (exclusive).
    PeriodTo: System.DateTime
}

/// How the disclosure gate finds what a figure was derived from, as far as the
/// caller holding the figure can say. The node a store holds under the
/// figure's id is read in every case.
[<RequireQualifiedAccess>]
type FigureDerivation =
    /// The fact itself, its evidence included.
    | Fact of Fact
    /// Where the store that answered with the figure finds it again.
    | Place of FigurePlace
    /// What the figure was derived from, for a record a fact store does not
    /// keep. An input that is the bare id of a fact the store holds names that
    /// fact, as `FactInput` does; one that is no held fact's is a digest of
    /// something else, and inherits nothing.
    | Node of DisclosureTaintNode
    /// Nothing beyond the id. Where no store holds a node under it, a gate that
    /// walks taint withholds the figure.
    | Unknown

/// A figure a check judges.
type JudgedFigure = {
    /// The figure's content-addressed id.
    FactId: string
    /// Its metric's id.
    Metric: string
    Derivation: FigureDerivation
}

/// What a check knows of one figure it judges, beside what a store records.
type SettledFigure = {
    /// What the figure was derived from. `None` where something it names cannot
    /// be found, so its derivation is not known whole and the gate withholds it.
    Node: DisclosureTaintNode option
    /// The classes the figure is held under beside the one its caller read it
    /// with. It is shown where every one of them permits.
    Classes: Disclosure list
}

/// What a walk from a check's figures reads.
type FigureTaint = {
    /// The nodes the store records.
    Index: DisclosureTaintIndex
    /// The figures the check settles, by id. An entry stands for its figure
    /// alone: any other figure derived from it is walked over `Index`, so that
    /// the verdict on a figure asked about by id or as a row is the same
    /// whichever others are asked about with it. A figure recorded as derived
    /// from several is walked from all of them at once, each as it was settled,
    /// and so depends on every one it names.
    Settled: Map<string, SettledFigure>
}

/// Construction and the reads of `FigureTaint`.
module FigureTaint =

    /// What a store records, with no figure settled.
    let ofIndex (index: DisclosureTaintIndex) : FigureTaint = { Index = index; Settled = Map.empty }

    /// The node a figure is walked from: the settled one where there is an
    /// entry, else the recorded one.
    let tryNode (factId: string) (taint: FigureTaint) : DisclosureTaintNode option =
        match taint.Settled.TryFind factId with
        | Some settled -> settled.Node
        | None -> DisclosureTaintIndex.tryNode factId taint.Index

    /// The classes a figure is held under beside its caller's.
    let classes (factId: string) (taint: FigureTaint) : Disclosure list =
        taint.Settled.TryFind factId |> Option.map _.Classes |> Option.defaultValue []

    /// The index and the upstream a walk from `figures` reads: each of them as
    /// it was settled, and everything else as the store records it. The reverse
    /// map is built once, however many walks are asked for.
    let walkFrom (taint: FigureTaint) : string list -> DisclosureTaintIndex * (string -> string list) =
        let producers = DisclosureTaintIndex.producers taint.Index

        fun figures ->
            let index: DisclosureTaintIndex = {
                Nodes =
                    figures
                    |> List.fold
                        (fun nodes factId -> nodes |> Map.change factId (fun _ -> tryNode factId taint))
                        taint.Index.Nodes
            }

            index,
            fun factId ->
                DisclosureTaintIndex.tryNode factId index
                |> Option.map producers
                |> Option.defaultValue []

/// A fact store that answers reads with figures it holds no fact for, and can
/// say what each was derived from. The disclosure gate asks it for the nodes of
/// what it judges, in place of the reads it inherits.
type IDisclosureTaintFigureSource =
    inherit IDisclosureTaintAncestrySource

    /// What a walk from `figures` reads: in the index, at least what
    /// `ReadTaintAncestry` owes for their ids, or the whole index where the
    /// store cannot say an ancestry is complete; and settled, every figure the
    /// store answers reads with and finds, whether or not it holds a fact for
    /// it, with its ancestry in the index.
    ///
    /// A settled figure is held under every class the store knows for it: the
    /// one it was committed under, and the one declared now. One whose own
    /// evidence names a fact no store holds a node for is settled with no node.
    /// A figure the store cannot find is not settled, and the gate withholds it
    /// where the index holds no node for it either. A row whose run a later
    /// commit replaced is at no place in the current table: it is settled from
    /// the fact a quote stored while it was current, under that fact's class,
    /// and withheld where none did. A read that fails raises.
    ///
    /// A decorator over a store that offers this offers it too, by handing it
    /// on: behind one that hides it a quoted cell is judged by the class its
    /// caller read it with, and the class it was committed under is not looked up.
    ///
    /// The promise is about the evidence of the figures asked about, and no
    /// further up. A figure derived from an unquoted cell, or from a quote of a
    /// past run, names an id the index holds no node for, and inherits nothing
    /// from that cell.
    abstract ReadFigureTaint: scope: ToolUp.Platform.ResolvedScope * figures: JudgedFigure list -> Async<FigureTaint>