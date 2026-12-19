// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

namespace ToolUp.Platform.Compose

open ToolUp.Platform
open ToolUp.Platform.Infra
open ToolUp.Platform.Config
open ToolUp.Platform.Audit

open System
open System.Text
// The remoting decoder registry the composition-profile
// facet at the foot of this file classifies an API record against.
open ToolUp.Remoting

// ─── Boot verification preflight + the verified profile ──
//
// Two things were promise-tier before this file existed, and both looked
// like guarantees from the outside.
//
// The first: **nothing checked at startup that the running composition is
// the one that was sealed.** The deploy records say what was deployed and
// seal it, with the artefact-signing scheme — but a sealed record is a
// statement filed away at deploy time. A process could start from a
// different composition entirely and no part of the substrate would
// notice, because no part of the substrate ever asked. `run` below is
// that question, asked once, at boot.
//
// The second: **runtime capability enforcement was opt-in and nothing
// required it.** `CompositionCapabilityGate` is complete,
// default-deny and tested — and a deployment that simply never composes
// it is unenforced, indistinguishable from one that composed it and had
// nothing to refuse. The **verified composition profile** below is the
// opt-in under which that gate stops being optional.
//
// ── What the preflight verifies, exactly ─────────────────────────────
//
// Four questions, in this order, and no others:
//
//   1. *Was anything supplied to verify against?* — no sealed record, or
//      no composition binding, is `Unsealed`. It is reported as its own
//      verdict rather than folded into a failure, because "unsealed" and
//      "sealed and wrong" call for opposite operator responses.
//   2. *Does the seal hold, and do the recorded artifacts match the
//      files?* — `DeployRecords.verify`, unchanged and
//      un-reimplemented.
//   3. *Does the binding belong to THIS record?* — the binding carries
//      the digest of the record's canonical bytes, so a binding minted
//      for a different deploy cannot be presented alongside this one.
//   4. *Is the running composition the one the binding recorded?* — a
//      component-by-component, knob-by-knob comparison that names every
//      difference rather than reporting a digest that did not match.
//      **The canonical-method selector was added to that
//      comparison**, and it is worth saying why it needed adding: the
//      manifest recorded a metric as its id alone, so two boots either
//      side of a canonical-method flip — the one grounding mutation that
//      changes what an already enumerated number MEANS — compared equal
//      and this preflight reported `verified`. It now compares them, and
//      reads a binding sealed before that field existed as SILENT on it
//      (`VerifiedUnrecorded`) rather than as agreeing.
//
// **A fifth is asked only of an affirmative answer to the
// four:** *under what environment guarantee does this boot stand?* The
// sealed record declares a `VerificationLevel` inside its signed bytes
// (a record sealed before the level existed is read as `Attributed`,
// inferred from its schema), the composed `IRuntimeAttestor` reports what
// it observed of the running binary, and the boot is credited with the
// higher of the record's credit and the observation — never more than
// either source actually says. A declared floor
// (`BootVerificationOptions.MinimumLevel`) the level does not reach turns
// the verdict into `BelowVerificationFloor`, naming both, which the
// policy then decides on like any other non-affirmative verdict: under
// the verified profile it refuses the start.
//
// ── What it does NOT prove ───────────────────────────────────────────
//
// Written here rather than left to be inferred, because a reader who
// over-reads this is worse off than one who knows its bound. The same
// statement, at the same level of care, is in the migration doc.
//
//   * It proves nothing about **post-boot mutation**. The verdict
//     describes the composition at the instant it was derived. Anything a
//     process does to itself afterwards — a hot-reloaded module, a
//     re-registered handler, a knob flipped through an admin surface — is
//     outside what a boot-time check can see, and this profile does not
//     freeze the composition to close that. A deployment wanting that
//     property needs a freeze, and does not have one here.
//   * It proves nothing about the **truth of the recorded inputs**. A
//     seal makes a statement attributable and tamper-evident; it does not
//     make it correct. That is the deploy records' bound and it is inherited
//     whole.
//   * It proves nothing about **code that was never composed**. The
//     manifest enumerates composed units. A library linked into the
//     process but registered with nothing is invisible to it.
//   * The capability gate binds a component to the envelope its
//     composition **declared**. It is not a sandbox: a component that
//     bypasses the gate's call sites is not stopped by it, because the
//     gate is a decision point, not a boundary.
//
// ── Cost when unused ─────────────────────────────────────────────────
//
// Everything here is new, nothing existing is retyped, and no caller is
// obliged to invoke any of it. `CompositionProfile.Standard` keeps the
// log-and-serve default, leaves the capability gate `disabled`, and
// returns the external-compute dispatcher unwrapped — so an existing
// deployment that upgrades is byte-for-byte unchanged until it opts in
// (GP 11 / GP 13).

// ─── The composition binding ─────────────────────────────────────────

/// The composition as it stood when a deployment was sealed,
/// bound to the sealed deploy record it accompanies.
///
/// **A separate sealed statement, not a field on `DeployRecord`.** The
/// same call the deploy records make, for the same reason:
/// adding a field to `DeployRecord` would retype its constructor and
/// break every consumer that builds one literally, for the benefit of
/// consumers that fill it — none, today. As a separate record, an
/// existing deployment is untouched and sealing a composition is a thing
/// a deployment starts doing rather than a thing it is retyped into
/// (GP 11 / GP 13).
///
/// **`DeployRecordDigest` is what stops a swap.** Without it a binding
/// minted for a different deploy could be presented alongside this
/// record and both seals would verify perfectly, since each is
/// individually genuine. The digest ties the pair together, and the
/// preflight checks it.
type CompositionBinding = {
    /// Schema version this binding was authored against.
    SchemaVersion: int
    /// Lowercase-hex digest of the canonical bytes of the `DeployRecord`
    /// this binding accompanies (`DeployRecords.canonicalBytes` hashed
    /// by `DeployRecords.digestBytes`).
    DeployRecordDigest: string
    /// The composition as recorded at seal time — the value a later boot
    /// derives afresh and compares itself against.
    Composition: CompositionManifest
}

/// A `CompositionBinding` plus the seal over its canonical bytes. The
/// seal is minted by the same `IDeployRecordSealer` a deployment already
/// seals its deploy records with, so a deployment adopting
/// this needs no second key, no second scheme, and no second trust root.
type SealedCompositionBinding = {
    Binding: CompositionBinding
    Seal: DeployRecordSeal
}

// ─── Drift ───────────────────────────────────────────────────────────

/// One way the running composition differs from the one the binding
/// recorded.
///
/// Every case names its subject. "The composition drifted" is not a
/// finding an operator can act on; "the audit sink `splunk-hec` is
/// composed here and was not recorded" is.
type CompositionDrift =
    /// A component composed at boot that the sealed composition did not
    /// record.
    | ComponentAdded of kind: string * id: string
    /// A component the sealed composition recorded that is not composed
    /// at boot.
    | ComponentRemoved of kind: string * id: string
    /// A component present in both whose implementation label moved —
    /// the same slot filled by something else.
    | ComponentImplChanged of kind: string * id: string * recorded: string * observed: string
    /// A composition-shaping config knob whose value moved.
    | ConfigKnobChanged of name: string * recorded: string * observed: string
    /// A config knob present at boot that the sealed composition did not
    /// record.
    | ConfigKnobAdded of name: string * value: string
    /// A config knob the sealed composition recorded that is absent at
    /// boot.
    | ConfigKnobRemoved of name: string * value: string
    /// A metric present in both compositions whose
    /// canonical-method selector moved: a method-less query over that
    /// metric now resolves to a different method's lineage than the sealed
    /// composition declared. Nothing else about the composition need have
    /// changed for this to change what a recorded number means.
    | CanonicalMethodChanged of metricId: string * recorded: string * observed: string
    /// A metric the sealed composition recorded WITHOUT a
    /// canonical method that now declares one. A first declaration is a
    /// change of resolution behaviour, not an addition to a blank slate:
    /// before it, a method-less query surfaced every competing head.
    | CanonicalMethodDeclared of metricId: string * observed: string
    /// A metric whose recorded canonical method is no longer
    /// declared. The twin of `CanonicalMethodDeclared`, and equally a
    /// change in what a method-less query returns.
    | CanonicalMethodWithdrawn of metricId: string * recorded: string
    /// A contribution in the running plan that the sealed plan did not
    /// record. `position` is its 1-based place in the running plan.
    | ContributionAdded of position: int * owner: string * kind: string
    /// A contribution the sealed plan recorded that the running plan does
    /// not carry. `position` is its 1-based place in the sealed plan.
    | ContributionRemoved of position: int * owner: string * kind: string
    /// A contribution with the same owner and kind in both plans whose
    /// required or provided seams moved. `position` is its 1-based place in
    /// the running plan.
    | ContributionChanged of position: int * owner: string * kind: string * recorded: string * observed: string
    /// A contribution identical in both plans that runs at a different
    /// place: the order `run` applies contributions in moved.
    | ContributionMoved of owner: string * kind: string * recordedPosition: int * observedPosition: int
    /// A seal-relevant config key, recorded by both compositions, whose
    /// sealed rendering moved: the deployment states a different value.
    | ConfigKeyChanged of key: string * recorded: string * observed: string
    /// The HTTP pipeline's mounted middleware stages moved: a stage was
    /// mounted or unmounted, or the order changed. Both are named in order.
    | PipelineChanged of recorded: string list * observed: string list

[<RequireQualifiedAccess>]
module CompositionDrift =
    /// One rendered line per difference, naming the subject and both
    /// sides where both exist.
    let describe =
        function
        | ComponentAdded(kind, id) -> $"composed but not recorded: {kind} '{id}'"
        | ComponentRemoved(kind, id) -> $"recorded but not composed: {kind} '{id}'"
        | ComponentImplChanged(kind, id, recorded, observed) ->
            $"{kind} '{id}' is filled by '{observed}', recorded as '{recorded}'"
        | ConfigKnobChanged(name, recorded, observed) ->
            $"config knob '{name}' is '{observed}', recorded as '{recorded}'"
        | ConfigKnobAdded(name, value) -> $"config knob '{name}' = '{value}' is set but was not recorded"
        | ConfigKnobRemoved(name, value) -> $"config knob '{name}' was recorded as '{value}' and is not set"
        | CanonicalMethodChanged(metricId, recorded, observed) ->
            $"metric '{metricId}' resolves a method-less query by canonical method '{observed}', recorded as '{recorded}'"
        | CanonicalMethodDeclared(metricId, observed) ->
            $"metric '{metricId}' declares canonical method '{observed}', and the sealed composition recorded none for it"
        | CanonicalMethodWithdrawn(metricId, recorded) ->
            $"metric '{metricId}' declares no canonical method, and the sealed composition recorded '{recorded}'"
        | ContributionAdded(position, owner, kind) ->
            $"contribution '{kind}' by '{owner}' runs at plan position {position} and was not recorded"
        | ContributionRemoved(position, owner, kind) ->
            $"contribution '{kind}' by '{owner}' was recorded at plan position {position} and is not in the plan"
        | ContributionChanged(position, owner, kind, recorded, observed) ->
            $"contribution '{kind}' by '{owner}' at plan position {position} {observed}, recorded as {recorded}"
        | ContributionMoved(owner, kind, recordedPosition, observedPosition) ->
            $"contribution '{kind}' by '{owner}' runs at plan position {observedPosition}, recorded at {recordedPosition}"
        | ConfigKeyChanged(key, recorded, observed) -> $"config key {key} is '{observed}', recorded as '{recorded}'"
        | PipelineChanged(recorded, observed) ->
            let render (stages: string list) = String.concat ", " stages
            $"the HTTP pipeline mounts [{render observed}], recorded as [{render recorded}]"

// ─── What an older binding could not record ──────────────

/// One declaration the running composition makes that the sealed binding
/// is too old to have recorded — so the comparison could not be
/// performed, and the honest report of that is neither a match nor a
/// difference.
///
/// **This exists so that "unrecorded" never renders as "unchanged".** A
/// binding sealed before a field joined the manifest is silent about it;
/// resolving that silence as agreement would let the single most
/// consequential grounding mutation pass a preflight that reported
/// `verified`, which is worse than reporting nothing because it is
/// believed.
type CompositionUnrecorded =
    /// The sealed binding predates the manifest's canonical-method field,
    /// so this metric's selector could not be compared. `observed` is what
    /// the running composition declares — `None` when it declares none,
    /// which is equally unprovable against a silent binding.
    | CanonicalMethodUnrecorded of metricId: string * observed: string option
    /// The sealed binding predates the manifest's contribution plan, so the
    /// running plan could not be compared. `observed` names each running
    /// contribution as `<kind> by <owner>`, in plan order.
    | ContributionPlanUnrecorded of observed: string list
    /// Seal-relevant config keys the running composition states that the
    /// sealed binding did not record: the whole configuration when the
    /// binding predates config-key recording, or keys the registry gained
    /// since it was sealed. Named by key.
    | ConfigKeysUnrecorded of keys: string list
    /// The sealed binding predates the manifest's pipeline field, so the
    /// running middleware could not be compared. `observed` names each
    /// mounted stage, in pipeline order.
    | PipelineUnrecorded of observed: string list

[<RequireQualifiedAccess>]
module CompositionUnrecorded =
    /// One rendered line naming the metric, what is live, and why nothing
    /// can be concluded about it.
    let describe =
        function
        | CanonicalMethodUnrecorded(metricId, Some selector) ->
            $"metric '{metricId}' resolves a method-less query by canonical method '{selector}', and the sealed binding predates canonical-method recording — so this could not be compared, and is not evidence that it did not move"
        | CanonicalMethodUnrecorded(metricId, None) ->
            $"metric '{metricId}' declares no canonical method, and the sealed binding predates canonical-method recording — so this could not be compared, and is not evidence that it did not move"
        | ContributionPlanUnrecorded observed ->
            let listed = String.concat "; " observed

            $"the running composition applies {observed.Length} contribution(s) ({listed}), and the sealed binding predates contribution-plan recording — so the plan could not be compared, and is not evidence that it did not move"
        | ConfigKeysUnrecorded keys ->
            let listed = String.concat ", " keys

            $"the running composition states {keys.Length} seal-relevant config key(s) the sealed binding did not record ({listed}) — so they could not be compared, and are not evidence that they did not move"
        | PipelineUnrecorded observed ->
            let listed = String.concat ", " observed

            $"the running composition mounts {observed.Length} HTTP pipeline stage(s) ({listed}), and the sealed binding predates pipeline recording — so the middleware could not be compared, and is not evidence that it did not move"

    /// Stable lowercase code for a payload / dashboard cut.
    let code =
        function
        | CanonicalMethodUnrecorded _ -> "canonical-method-unrecorded"
        | ContributionPlanUnrecorded _ -> "contribution-plan-unrecorded"
        | ConfigKeysUnrecorded _ -> "config-keys-unrecorded"
        | PipelineUnrecorded _ -> "pipeline-unrecorded"

// ─── Verdict ─────────────────────────────────────────────────────────

/// What the boot verification concluded.
[<RequireQualifiedAccess>]
type BootVerificationVerdict =
    /// Every question the preflight asked was answered affirmatively:
    /// the record is sealed, its artifacts match, the binding belongs to
    /// it, and the running composition is the one it recorded.
    | Verified
    /// Everything the sealed binding recorded matched, and the
    /// binding is too old to have recorded one or more declarations, so
    /// those could not be compared. Carries each.
    ///
    /// **Affirmative, and deliberately not `Verified`.** Affirmative
    /// because an old binding is not a drifted deployment: the transition
    /// boot after an upgrade must not refuse to start, or the honest fix
    /// for a blind spot would cost every sealed deployment an outage.
    /// Distinct from `Verified` because the preflight did not check what
    /// it did not check, and a verdict that said otherwise would be the
    /// silent equality this case exists to prevent. The remedy is one
    /// act — re-seal the binding from the running composition — after
    /// which the verdict is `Verified` and stays there.
    | VerifiedUnrecorded of unrecorded: CompositionUnrecorded list
    /// Nothing was supplied to verify against — no sealed deploy record,
    /// or no sealed composition binding. Its own verdict rather than a
    /// failure: an unsealed deployment is not a tampered one, and
    /// conflating them teaches operators to ignore both.
    | Unsealed of reason: string
    /// The seal did not hold, an artifact did not match, or the binding
    /// belongs to a different deploy. Carries the deploy records' own failure
    /// list plus any binding-level finding, each already self-describing.
    | VerificationFailed of failures: DeployRecords.DeployRecordVerificationFailure list * bindingFindings: string list
    /// Everything sealed verified, and the running composition is not
    /// the one that was sealed. Carries every difference found.
    | Drifted of drift: CompositionDrift list
    /// The sealed deploy record this deployment was started
    /// from has been RETIRED: a signed terminal op closed its audit
    /// ledger and a retirement reference binds the two.
    ///
    /// **Its own case, and not a `VerificationFailed` finding.** A retired
    /// record is not a broken one — its seal verifies, its artifacts
    /// match, and its composition may be exactly what was sealed. What is
    /// true of it is that the deployment it describes is over, which is a
    /// different fact calling for a different response: an operator
    /// looking at `unverified` hunts for tampering, and an operator
    /// looking at `retired` restores from the wrong backup or points a
    /// container at a decommissioned engagement.
    ///
    /// **Not affirmative, and it refuses under EVERY policy** — see
    /// `runWithRetirement`. Log-and-serve exists so a deployment can adopt
    /// a check before knowing whether it passes; there is no equivalent
    /// grace period for serving a deployment somebody signed a
    /// decommission for.
    | Retired of retirement: DeployRetirement
    /// Every other question was answered affirmatively, and
    /// the verification level this boot is credited with is below the floor
    /// the deployment declared (`BootVerificationOptions.MinimumLevel`).
    /// Carries the reading (the level, where it came from, what the runtime
    /// attestor observed) and the floor, so the refusal names both.
    ///
    /// **Not affirmative.** A deployment that declared it needs a runtime
    /// quote and is running without one is not the deployment it said it
    /// was, however well its seal verifies. The policy decides what that
    /// costs: under the verified profile, the start.
    | BelowVerificationFloor of reading: VerificationLevelReading * floor: VerificationLevel

[<RequireQualifiedAccess>]
module BootVerificationVerdict =
    /// Stable lowercase label for logs / audit payloads / dashboards.
    let label =
        function
        | BootVerificationVerdict.Verified -> "verified"
        | BootVerificationVerdict.VerifiedUnrecorded _ -> "verified-unrecorded"
        | BootVerificationVerdict.Unsealed _ -> "unsealed"
        | BootVerificationVerdict.VerificationFailed _ -> "unverified"
        | BootVerificationVerdict.Drifted _ -> "drifted"
        | BootVerificationVerdict.Retired _ -> "retired"
        | BootVerificationVerdict.BelowVerificationFloor _ -> "below-verification-floor"

    /// `true` for the two affirmative verdicts. Everything else is a
    /// reason not to serve under a refusing policy.
    ///
    /// `VerifiedUnrecorded` is affirmative on purpose — see its own
    /// documentation. A caller that needs the stricter question ("did the
    /// preflight compare everything it now knows how to compare?") matches
    /// on the verdict; that is the discrimination the case exists to make
    /// available, and folding it in here would remove it again.
    let isAffirmative =
        function
        | BootVerificationVerdict.Verified
        | BootVerificationVerdict.VerifiedUnrecorded _ -> true
        | _ -> false

    /// `true` only for the verdict under which every question the
    /// preflight can ask was asked AND answered affirmatively.
    let isFullyCompared =
        function
        | BootVerificationVerdict.Verified -> true
        | _ -> false

    /// One rendered line per finding — the operator-facing detail behind
    /// the label. Empty for `Verified`.
    let findings =
        function
        | BootVerificationVerdict.Verified -> []
        | BootVerificationVerdict.VerifiedUnrecorded unrecorded -> unrecorded |> List.map CompositionUnrecorded.describe
        | BootVerificationVerdict.Unsealed reason -> [ reason ]
        | BootVerificationVerdict.VerificationFailed(failures, bindingFindings) ->
            (failures |> List.map DeployRecords.DeployRecordVerificationFailure.describe)
            @ bindingFindings
        | BootVerificationVerdict.Drifted drift -> drift |> List.map CompositionDrift.describe
        | BootVerificationVerdict.Retired retirement -> [ DeployRetirement.describe retirement ]
        | BootVerificationVerdict.BelowVerificationFloor(reading, floor) -> [
            $"the deployment declares a verification-level floor of {VerificationLevel.label floor}, and this boot is credited with {VerificationLevelReading.describe reading}"
          ]

    /// One-line account naming the verdict and how many findings sit
    /// behind it.
    let describe (verdict: BootVerificationVerdict) : string =
        match verdict with
        | BootVerificationVerdict.Verified ->
            "boot verification: the running composition is the one the sealed deploy record covers"
        | BootVerificationVerdict.VerifiedUnrecorded unrecorded ->
            $"boot verification: the running composition matches everything the sealed binding recorded, and the binding is too old to have recorded {unrecorded.Length} declaration(s) — re-seal the composition binding to close the gap"
        | BootVerificationVerdict.Unsealed reason -> $"boot verification: nothing to verify against — {reason}"
        | BootVerificationVerdict.VerificationFailed _ ->
            let count = (findings verdict).Length
            $"boot verification: the sealed deploy record did not verify ({count} finding(s))"
        | BootVerificationVerdict.Drifted drift ->
            $"boot verification: the running composition differs from the sealed one ({drift.Length} difference(s))"
        | BootVerificationVerdict.Retired retirement ->
            $"boot verification: this deployment's sealed record was retired by '{retirement.RetiredBy}' at {retirement.RetiredAt} — its audit ledger is closed and it must not serve"
        | BootVerificationVerdict.BelowVerificationFloor(reading, floor) ->
            $"boot verification: the running composition is the sealed one, and its verification level {VerificationLevel.label reading.Level} is below the declared floor {VerificationLevel.label floor}"

// ─── Policy + profile ────────────────────────────────────────────────

/// What a non-affirmative verdict does to the process.
[<RequireQualifiedAccess>]
type BootVerificationPolicy =
    /// **The default (GP 11).** Record the verdict and serve. An existing
    /// deployment that starts running the preflight gains a row in its
    /// audit trail and changes no behaviour — which is the only way a
    /// check like this can be adopted before anyone knows whether their
    /// deployment passes it.
    | LogAndServe
    /// Refuse to start on anything but `Verified`. The posture a
    /// deployment moves to once it has watched `LogAndServe` report
    /// clean for long enough to believe it.
    | RefuseOnDrift

[<RequireQualifiedAccess>]
module BootVerificationPolicy =
    let label =
        function
        | BootVerificationPolicy.LogAndServe -> "log-and-serve"
        | BootVerificationPolicy.RefuseOnDrift -> "refuse-on-drift"

/// How much the platform binds a composition to what it
/// declared.
///
/// Deliberately a composition-level sibling of the compute dispatcher's
/// `ExecutionProfile` rather than a case added to it: one is about the
/// environment a unit of external work runs in, the other about the
/// authority the composition itself carries, and a deployment can want
/// either without the other.
[<RequireQualifiedAccess>]
type CompositionProfile =
    /// Behaviour before this phase, unchanged. The preflight honours
    /// whatever policy it was given, the capability gate stays whatever
    /// the deployment composed, and the external-compute dispatcher is
    /// returned as handed over.
    | Standard
    /// The **verified composition profile**. Three things become true at
    /// once, and the value is in the conjunction rather than any one of
    /// them:
    ///
    ///   1. The boot preflight is refuse-on-drift, whatever policy was
    ///      passed. A profile that could be configured back to serving on
    ///      drift would not be a profile.
    ///   2. The capability gate is **mandatory**: a composition that
    ///      declares no `CapabilitySignature` is refused rather than
    ///      quietly granted everything, so each module's runtime
    ///      authority is bound to its declared envelope.
    ///   3. External compute is submitted through the
    ///      `ExecutionProfileGate`, so an `Isolated` spec a backend
    ///      cannot honour is refused before submission. This profile is
    ///      that profile's enforcement layer — one build, two products.
    | Verified

[<RequireQualifiedAccess>]
module CompositionProfile =
    /// Stable lowercase label for logs / audit payloads / dev panels.
    let label =
        function
        | CompositionProfile.Standard -> "standard"
        | CompositionProfile.Verified -> "verified"

    /// The policy actually in force. `Standard` honours the policy it was
    /// given — a deployment may adopt refuse-on-drift without the rest of
    /// the profile — while `Verified` is refuse-on-drift by definition.
    let effectivePolicy (profile: CompositionProfile) (policy: BootVerificationPolicy) : BootVerificationPolicy =
        match profile with
        | CompositionProfile.Standard -> policy
        | CompositionProfile.Verified -> BootVerificationPolicy.RefuseOnDrift

    /// Whether declared reachable-seam sets are required
    /// rather than optional. Same ladder as `requiresCapabilityGate`, and
    /// deliberately a separate predicate: a deployment reading the profile
    /// to decide what to demand should not have to know that the two
    /// happen to move together today.
    let requiresSeamGrants =
        function
        | CompositionProfile.Standard -> false
        | CompositionProfile.Verified -> true

    /// Whether an enabled capability gate is required rather than
    /// optional.
    let requiresCapabilityGate =
        function
        | CompositionProfile.Standard -> false
        | CompositionProfile.Verified -> true

/// A composition that cannot satisfy the profile it declared. Refused at
/// composition time, before anything serves — a profile discovered to be
/// unsatisfiable on the first request is a profile that already failed.
type CompositionProfileRefusal =
    /// The verified profile was declared and no `CapabilitySignature`
    /// was supplied, so there is no envelope to bind any component to.
    | CapabilityGateUndeclared
    /// The verified profile was declared and a backend asked to run
    /// isolated work does not assert the clauses that make it isolating.
    | IsolationPostureShortfall of backend: string * missing: string list
    /// The verified profile was declared and one or more
    /// components declared no reachable-seam set, so their outbound
    /// authority is bound to nothing. An EMPTY component list means no
    /// `SeamGrantSignature` was supplied at all.
    | SeamGrantsUndeclared of components: string list
    /// The verified profile was declared and one or more
    /// registered API records carry a wire type with no closed-algebra
    /// decoder, so their responses decode by reflection over an open type
    /// graph. `records` names each one, because "some record" is not a
    /// finding an operator can act on.
    | RemotingDecodersUnregistered of records: string list
    /// The verified profile was declared and one or more
    /// registered API records take an argument type with no registered
    /// JSON decoder, so that record decodes some of its arguments by
    /// reflection at the argument seam instead of through the closed
    /// JSON algebra. Each entry pairs the record with the argument
    /// type(s) it carries that have no decoder — an operator reading
    /// "IPresenceApi" alone would still have to go find what is
    /// missing; the pair names what to register.
    | RemotingArgumentDecodersUnregistered of records: (string * string list) list
    /// The verified profile was declared and one or more
    /// registered AI tools declare no effects, so their bodies are bound to
    /// no envelope. `tools` names each one.
    | ToolEffectsUndeclared of tools: string list
    /// The verified profile was declared with a hardening-baseline
    /// floor, and one or more controls that floor names were observed off on
    /// the composed pipeline at boot. Each entry names the control and what
    /// was observed, because "the baseline" is not something an operator can
    /// fix; the control is.
    | HostingBaselineBelowFloor of controls: string list

[<RequireQualifiedAccess>]
module CompositionProfileRefusal =
    let describe =
        function
        | SeamGrantsUndeclared [] ->
            "the verified composition profile requires a SeamGrantSignature: each component's outbound authority is bound to the seams it declared it reaches, and a composition that declares no seam sets has nothing to bind. Declare the components' SeamGrant values and compose the signature, or run CompositionProfile.Standard."
        | SeamGrantsUndeclared components ->
            let named = String.concat "; " components

            $"the verified composition profile requires every component to declare the seams it reaches, and these declare none: {named}. Add a SeamGrant for each (SeamGrant.ofInterfaces [ \"IEntityStore\"; … ]), or run CompositionProfile.Standard."
        | CapabilityGateUndeclared ->
            "the verified composition profile requires a CapabilitySignature: each component's runtime authority is bound to its declared envelope, and a composition that declares no envelopes has nothing to bind. Declare the components' CompanionCapability values and compose the signature, or run CompositionProfile.Standard."
        | RemotingDecodersUnregistered records ->
            let named = String.concat "; " records

            $"the verified composition profile requires every registered API record to decode through the closed remoting decoder algebra, and these decode by reflection: {named}. Register a decoder for each wire type they carry (RemotingDecoders.register, see docs/platform/remoting-decoder-algebra.md), or run CompositionProfile.Standard."
        | RemotingArgumentDecodersUnregistered records ->
            let named =
                records
                |> List.map (fun (record, uncovered) -> sprintf "%s (%s)" record (String.concat ", " uncovered))
                |> String.concat "; "

            $"the verified composition profile requires every registered API record to decode its arguments through the closed JSON decoder algebra, and these carry an argument type with none: {named}. Register a JSON decoder for each type named (JsonDecoders.register), or generate one — the generator runs over a consumer's own records too, see docs/platform/remoting-decoder-algebra.md — or run CompositionProfile.Standard."
        | ToolEffectsUndeclared tools ->
            let named = String.concat "; " tools

            $"the verified composition profile requires every registered AI tool to declare the effects its body may exercise, and these declare none: {named}. Set AIToolDefinition.Effects on each (ToolEffectDeclaration.readFacts, or ToolEffectDeclaration.declare [ … ]), or run CompositionProfile.Standard."
        | IsolationPostureShortfall(backend, missing) ->
            let clauses = String.concat "; " missing

            $"the verified composition profile requires backend '{backend}' to honour ExecutionProfile.Isolated, and it does not assert: {clauses}. Compose a backend that declares the isolation posture, or drop the work to ExecutionProfile.Standard."
        | HostingBaselineBelowFloor controls ->
            let named = String.concat "; " controls

            $"the verified composition profile's hardening-baseline floor names controls the composed pipeline was observed not to enforce at boot: {named}. Compose each control (see docs/platform/security.md, \"Hardening baseline\"), drop it from the declared floor, or run CompositionProfile.Standard."

// ─── The preflight ───────────────────────────────────────────────────

/// The result of a boot verification, and the decision it produced.
type BootVerificationResult = {
    Verdict: BootVerificationVerdict
    /// The profile the deployment declared.
    Profile: CompositionProfile
    /// The policy actually in force (the profile may have overridden the
    /// one that was passed).
    Policy: BootVerificationPolicy
    /// Whether this verdict refused the process a start.
    RefusedStart: bool
    /// The verification level this boot is credited with, and
    /// where it came from. `Some` whenever the sealed record verified and
    /// the binding belongs to it (an affirmative, drifted or below-floor
    /// verdict); `None` when there was no record, its seal failed, or it
    /// was retired — a level read off a record whose seal did not hold
    /// would be a claim nobody made.
    Level: VerificationLevelReading option
}

/// Everything the preflight needs that is not the composition itself.
///
/// A new options record rather than fields on `ServerConfig`: widening
/// that record retypes its constructor and every consumer that builds
/// one, for a feature no existing consumer configures. A deployment
/// opting in constructs this and calls `run`; one that does not is
/// untouched (GP 11, and the standing design corollary for opt-in
/// surface).
type BootVerificationOptions = {
    /// The profile the deployment declares.
    Profile: CompositionProfile
    /// The policy for a non-affirmative verdict. Overridden to
    /// refuse-on-drift under `CompositionProfile.Verified`.
    Policy: BootVerificationPolicy
    /// The sealer whose scheme the deployment's seals were minted under.
    Sealer: IDeployRecordSealer
    /// How to find a recorded artifact on this host.
    Locate: DeployRecords.ArtifactLocator
    /// The sealed deploy record this deployment was started from, when
    /// it has one.
    Record: SealedDeployRecord option
    /// The sealed composition binding that accompanies it, when it has
    /// one.
    Binding: SealedCompositionBinding option
    /// The build transcript to check the record's transcript digest
    /// against, when the deployment holds it. `None` SKIPS that question
    /// rather than answering it affirmatively — the deploy records' contract,
    /// inherited unchanged.
    Transcript: BuildTranscript option
    /// Where the verdict is recorded. `None` records nothing, which is
    /// what a deployment with no audit log composed has to mean.
    AuditLog: IAuditLog
    /// Scope the verdict is recorded under.
    ScopeId: string
    /// The verification level the deployment requires. `None`
    /// declares no floor: the level is still read and reported, and never
    /// refuses anything.
    MinimumLevel: VerificationLevel option
    /// The runtime attestor asked what it observed of the
    /// running binary. `RuntimeAttestor.unattested` is the honest default:
    /// it observes nothing, so the boot is credited with exactly what the
    /// sealed record is.
    Attestor: IRuntimeAttestor
}

[<RequireQualifiedAccess>]
module BootVerificationPreflight =

    /// Scope boot verification verdicts are recorded under by default —
    /// the platform scope, since a boot verdict belongs to the
    /// deployment rather than to any tenant.
    [<Literal>]
    let PlatformScopeId = ScopeKey.PlatformContainer

    /// Framing version for the composition binding's canonical form.
    [<Literal>]
    let BindingFramingVersion = "toolup.compositionbinding.v1"

    /// Schema version of `CompositionBinding`.
    [<Literal>]
    let BindingSchemaVersion = 1

    // ─── Canonical form ──────────────────────────────────────────────

    let private kindLabel =
        function
        | ModuleComponent -> "module"
        | CompanionComponent -> "companion"
        | DataTypeComponent -> "datatype"
        | ToolComponent -> "tool"
        | MetricComponent -> "metric"
        | SubjectComponent -> "subject"
        | PurposeComponent -> "purpose"

    /// Null-list coercion on the read path. A binding that round-tripped
    /// through a serialiser predating one of these lists deserialises it
    /// as `null`, and a null F# list faults on the first list operation
    /// — including the comparison this whole file exists to perform.
    let private coerceEntries (entries: ComponentEntry list) : ComponentEntry list =
        if isNull (box entries) then [] else entries

    /// Sort key: kind, then id, then impl. Total and stable, so the
    /// canonical form is a function of the composition rather than of
    /// the order the accumulators happened to be walked in.
    let private entryKey (entry: ComponentEntry) : string * string * string =
        kindLabel entry.Kind, entry.Id.Value, (entry.Impl |> Option.defaultValue "")

    /// Every entry in the manifest, in a canonical order.
    let private canonicalEntries (manifest: CompositionManifest) : ComponentEntry list =
        [
            yield! coerceEntries manifest.Modules
            yield! coerceEntries manifest.CompanionSlots
            yield! coerceEntries manifest.DataTypes
            yield! coerceEntries manifest.Tools
            yield! coerceEntries manifest.Metrics
            yield! coerceEntries manifest.Subjects
            yield! coerceEntries manifest.Purposes
        ]
        |> List.distinctBy entryKey
        |> List.sortBy entryKey

    /// The knobs in a canonical order, de-duplicated by name.
    let private canonicalKnobs (manifest: CompositionManifest) : ConfigKnob list =
        (if isNull (box manifest.ConfigKnobs) then
             []
         else
             manifest.ConfigKnobs)
        |> List.distinctBy _.Name
        |> List.sortBy _.Name

    /// Framing version for the canonical-method block. Part of
    /// the framed bytes, so a manifest canonicalised under a future
    /// scheme can never collide with one canonicalised under this.
    [<Literal>]
    let CanonicalMethodFramingVersion = "toolup.compositionmanifest.canonicalmethods.v1"

    /// Framing version for the contribution-plan block. Part of the framed
    /// bytes, like `CanonicalMethodFramingVersion`.
    [<Literal>]
    let PlanFramingVersion = "toolup.compositionmanifest.plan.v1"

    /// Framing version for the config-key block. Part of the framed bytes,
    /// like the two above.
    [<Literal>]
    let ConfigKeyFramingVersion = "toolup.compositionmanifest.configkeys.v1"

    /// Framing version for the HTTP pipeline block, like
    /// `ConfigKeyFramingVersion`.
    [<Literal>]
    let PipelineFramingVersion = "toolup.compositionmanifest.pipeline.v1"

    /// The schema version the canonical-method block frames: the newest
    /// schema whose additions the seal COVERS, never the manifest's own
    /// `SchemaVersion`.
    ///
    /// Schema 3 added a field the seal deliberately does not cover
    /// (`LiveInterfaceTools`), so a schema-3 manifest frames `2`, exactly
    /// as a schema-2 one does: framing `3` would have made the same
    /// composition seal to new bytes for no new evidence. Schema 4 adds the
    /// contribution plan, which IS sealed, so a manifest that records it
    /// frames `4` — in the gated branch below, so no manifest that predates
    /// the plan moves. A later schema that adds a sealed field raises this
    /// in its own gated branch.
    let private sealedSchemaVersion (manifest: CompositionManifest) : int =
        let effective = CompositionManifest.effectiveSchemaVersion manifest

        if CompositionManifest.recordsPipeline manifest then
            min effective CompositionManifest.PipelineSchemaVersion
        elif CompositionManifest.recordsConfigKeys manifest then
            min effective CompositionManifest.ConfigKeySchemaVersion
        elif CompositionManifest.recordsPlan manifest then
            min effective CompositionManifest.PlanSchemaVersion
        else
            min effective CompositionManifest.CanonicalMethodSchemaVersion

    /// Length-framed canonical text for a composition manifest.
    ///
    /// Framed with the same injective scheme the deploy records use, for the same
    /// reason: without it, two distinct compositions could canonicalise
    /// to the same text by concatenation and a digest over them would be
    /// meaningless.
    ///
    /// **The canonical-method block is emitted only for a
    /// manifest that records it, and that gate is load-bearing.** A
    /// binding sealed before the block existed must canonicalise to the exact
    /// bytes its seal was minted over — for ever, on every host that
    /// re-reads it. Appending even a `"0"` length for an absent block
    /// would change the canonical form of every manifest in existence, and
    /// the first thing an upgraded deployment would find is that its own
    /// genuine, untampered seal no longer verifies. Versioned evolution
    /// means the old bytes stay reachable, not merely that the new field
    /// is optional.
    ///
    /// **`LiveInterfaceTools` is not framed at all.** It is derived from
    /// tool definitions whose names the entry block already covers, so the
    /// same composition seals to the same bytes with or without it, at
    /// schema 2 or 3 (see `sealedSchemaVersion`).
    ///
    /// **The contribution plan is framed only for a manifest that records
    /// it**, by the same rule as the canonical-method block: a binding
    /// sealed at schema 3 or below re-canonicalises to the bytes it was
    /// sealed over. Entries are framed in plan order, because the order is
    /// what `run` applies.
    let compositionCanonicalForm (manifest: CompositionManifest) : string =
        let builder = StringBuilder()
        let frame = ProvenanceFraming.frame builder
        let frameOptional = ProvenanceFraming.frameOptional builder

        let entries = canonicalEntries manifest
        let knobs = canonicalKnobs manifest

        frame (string entries.Length)

        for entry in entries do
            frame (kindLabel entry.Kind)
            frame entry.Id.Value
            frame entry.Label
            frameOptional entry.Impl

        frame (string knobs.Length)

        for knob in knobs do
            frame knob.Name
            frame knob.Value

        if CompositionManifest.recordsCanonicalMethods manifest then
            let methods = CompositionManifest.canonicalMethods manifest

            frame CanonicalMethodFramingVersion
            frame (string (sealedSchemaVersion manifest))
            frame (string methods.Length)

            for method in methods do
                frame method.MetricId
                frame method.Selector

        if CompositionManifest.recordsPlan manifest then
            let plan = CompositionManifest.plan manifest

            frame PlanFramingVersion
            frame (string plan.Length)

            for entry in plan do
                frame entry.Owner.Value
                frame entry.Kind
                frame (string entry.Requires.Length)

                for seam in entry.Requires do
                    frame seam

                frame (string entry.Provides.Length)

                for seam in entry.Provides do
                    frame seam

        if CompositionManifest.recordsConfigKeys manifest then
            let configKeys = CompositionManifest.sealedConfigKeys manifest

            frame ConfigKeyFramingVersion
            frame (string configKeys.Length)

            for entry in configKeys do
                frame entry.Name
                frame entry.Value

        if CompositionManifest.recordsPipeline manifest then
            let stages = CompositionManifest.pipeline manifest

            frame PipelineFramingVersion
            frame (string stages.Length)

            for stage in stages do
                frame stage

        builder.ToString()

    /// Length-framed canonical text for a composition binding — the
    /// exact bytes its seal is taken over.
    let bindingCanonicalForm (binding: CompositionBinding) : string =
        let builder = StringBuilder()
        let frame = ProvenanceFraming.frame builder

        frame BindingFramingVersion
        frame (string binding.SchemaVersion)
        frame binding.DeployRecordDigest
        frame (compositionCanonicalForm binding.Composition)

        builder.ToString()

    /// The canonical bytes a binding's seal covers.
    let bindingCanonicalBytes (binding: CompositionBinding) : byte[] =
        binding |> bindingCanonicalForm |> Text.Encoding.UTF8.GetBytes

    // ─── Minting a binding ───────────────────────────────────────────

    /// Bind a composition to the deploy record it was composed for.
    ///
    /// Called on the producing side — the operator tooling that sealed
    /// the deploy record seals this beside it, from the same composition
    /// the deployment will derive afresh at boot.
    let bindingFor (record: DeployRecord) (composition: CompositionManifest) : CompositionBinding = {
        SchemaVersion = BindingSchemaVersion
        DeployRecordDigest = record |> DeployRecords.canonicalBytes |> DeployRecords.digestBytes
        Composition = composition
    }

    /// Seal a composition binding with the deployment's own sealer.
    let sealBinding
        (sealer: IDeployRecordSealer)
        (binding: CompositionBinding)
        : Async<Result<SealedCompositionBinding, string>> =
        async {
            match! sealer.Seal(bindingCanonicalBytes binding) with
            | Ok seal -> return Ok { Binding = binding; Seal = seal }
            | Error reason -> return Error reason
        }

    // ─── Comparing compositions ──────────────────────────────────────

    /// Whether `recorded` is the pre-1051 `%A` rendering of
    /// the case `observed` names, for a knob `CompositionManifest.caseKnob`
    /// now renders by case name.
    ///
    /// No schema version is needed to tell the two renderings apart, and
    /// none is spent (spending one would move the canonical bytes of every
    /// default deployment, whose knobs did not change): a payload case's
    /// `%A` is the case name followed by whitespace and the payload, and a
    /// case-name rendering is a bare identifier, so the legacy value is
    /// self-identifying. A binding sealed on it therefore still compares
    /// for the case it sealed; the payload, which the seal no longer
    /// covers, does not.
    let private legacyCaseRendering (name: string) (recorded: string) (observed: string) : bool =
        CompositionManifest.caseNameKnobs.Contains name
        && recorded.Length > observed.Length
        && recorded.StartsWith(observed, StringComparison.Ordinal)
        && Char.IsWhiteSpace recorded.[observed.Length]

    let private renderSeams (entry: PlanEntry) : string =
        let seams (ids: string list) = String.concat ", " ids
        $"requires [{seams entry.Requires}] and provides [{seams entry.Provides}]"

    /// How the observed plan differs from the recorded one, both read in
    /// plan order. A longest common subsequence anchors the entries that
    /// held; of the rest, an identical entry on both sides MOVED, an entry
    /// with the same owner and kind CHANGED its seams, and anything else
    /// was added or removed. Positions are 1-based.
    let private planFindings (recorded: PlanEntry list) (observed: PlanEntry list) : CompositionDrift list =
        let r = List.toArray recorded
        let o = List.toArray observed
        let lcs = Array2D.zeroCreate<int> (r.Length + 1) (o.Length + 1)

        for i in r.Length - 1 .. -1 .. 0 do
            for j in o.Length - 1 .. -1 .. 0 do
                lcs[i, j] <-
                    if r[i] = o[j] then
                        lcs[i + 1, j + 1] + 1
                    else
                        max lcs[i + 1, j] lcs[i, j + 1]

        let rec unmatched i j (removed: int list) (added: int list) =
            if i < r.Length && j < o.Length then
                if r[i] = o[j] then
                    unmatched (i + 1) (j + 1) removed added
                elif lcs[i + 1, j] >= lcs[i, j + 1] then
                    unmatched (i + 1) j (i :: removed) added
                else
                    unmatched i (j + 1) removed (j :: added)
            else
                List.rev removed @ [ i .. r.Length - 1 ], List.rev added @ [ j .. o.Length - 1 ]

        let removed, added = unmatched 0 0 [] []

        // Pair each unmatched observed entry with the first unmatched
        // recorded entry `fits` accepts; returns the pairs and what is left
        // on both sides.
        let pair (fits: PlanEntry -> PlanEntry -> bool) (removed: int list) (added: int list) =
            let pairs, pending, unpaired =
                added
                |> List.fold
                    (fun (pairs, pending, unpaired) a ->
                        match pending |> List.tryFind (fun i -> fits r[i] o[a]) with
                        | Some i -> (i, a) :: pairs, List.filter ((<>) i) pending, unpaired
                        | None -> pairs, pending, a :: unpaired)
                    ([], removed, [])

            List.rev pairs, pending, List.rev unpaired

        let moves, removed, added = pair (=) removed added

        let changes, removed, added =
            pair (fun x y -> x.Owner = y.Owner && x.Kind = y.Kind) removed added

        [
            for i, a in moves do
                ContributionMoved(o[a].Owner.Value, o[a].Kind, i + 1, a + 1)

            for i, a in changes do
                ContributionChanged(a + 1, o[a].Owner.Value, o[a].Kind, renderSeams r[i], renderSeams o[a])

            for a in added do
                ContributionAdded(a + 1, o[a].Owner.Value, o[a].Kind)

            for i in removed do
                ContributionRemoved(i + 1, r[i].Owner.Value, r[i].Kind)
        ]

    /// Every way `observed` differs from `recorded`, each naming its
    /// subject.
    ///
    /// Accumulates: a caller holding a drifted deployment wants the whole
    /// list, and a comparison that stopped at the first difference would
    /// invite a second boot to discover the second one.
    let compare (recorded: CompositionManifest) (observed: CompositionManifest) : CompositionDrift list =
        let key (entry: ComponentEntry) = kindLabel entry.Kind, entry.Id.Value

        let recordedEntries =
            canonicalEntries recorded |> List.map (fun e -> key e, e) |> Map.ofList

        let observedEntries =
            canonicalEntries observed |> List.map (fun e -> key e, e) |> Map.ofList

        let componentFindings = [
            for KeyValue((kind, id), observedEntry) in observedEntries do
                match Map.tryFind (kind, id) recordedEntries with
                | None -> ComponentAdded(kind, id)
                | Some recordedEntry ->
                    let recordedImpl = recordedEntry.Impl |> Option.defaultValue recordedEntry.Label
                    let observedImpl = observedEntry.Impl |> Option.defaultValue observedEntry.Label

                    if recordedImpl <> observedImpl then
                        ComponentImplChanged(kind, id, recordedImpl, observedImpl)

            for KeyValue((kind, id), _) in recordedEntries do
                if not (Map.containsKey (kind, id) observedEntries) then
                    ComponentRemoved(kind, id)
        ]

        let recordedKnobs =
            canonicalKnobs recorded |> List.map (fun k -> k.Name, k.Value) |> Map.ofList

        let observedKnobs =
            canonicalKnobs observed |> List.map (fun k -> k.Name, k.Value) |> Map.ofList

        let knobFindings = [
            for KeyValue(name, observedValue) in observedKnobs do
                match Map.tryFind name recordedKnobs with
                | None -> ConfigKnobAdded(name, observedValue)
                | Some recordedValue ->
                    if
                        recordedValue <> observedValue
                        && not (legacyCaseRendering name recordedValue observedValue)
                    then
                        ConfigKnobChanged(name, recordedValue, observedValue)

            for KeyValue(name, recordedValue) in recordedKnobs do
                if not (Map.containsKey name observedKnobs) then
                    ConfigKnobRemoved(name, recordedValue)
        ]

        // The canonical-method selectors, compared ONLY when
        // both manifests record them. When the recorded side does not, the
        // comparison is not performed at all and `unrecorded` below says
        // so; silently treating the legacy side's empty list as "no metric
        // declared one" would resolve the upgrade of every sealed
        // deployment as a fresh declaration on every metric.
        let canonicalMethodFindings =
            if
                not (
                    CompositionManifest.recordsCanonicalMethods recorded
                    && CompositionManifest.recordsCanonicalMethods observed
                )
            then
                []
            else
                let metricIds (manifest: CompositionManifest) =
                    coerceEntries manifest.Metrics |> List.map _.Label |> Set.ofList

                // Restricted to metrics BOTH compositions carry: a metric
                // that appeared or vanished is already one finding
                // (`ComponentAdded` / `ComponentRemoved`), and reporting
                // its selector as a second is two lines for one move.
                let shared = Set.intersect (metricIds recorded) (metricIds observed)

                let selectors (manifest: CompositionManifest) =
                    CompositionManifest.canonicalMethods manifest
                    |> List.filter (fun m -> Set.contains m.MetricId shared)
                    |> List.map (fun m -> m.MetricId, m.Selector)
                    |> Map.ofList

                let recordedMethods = selectors recorded
                let observedMethods = selectors observed

                [
                    for KeyValue(metricId, observedSelector) in observedMethods do
                        match Map.tryFind metricId recordedMethods with
                        | None -> CanonicalMethodDeclared(metricId, observedSelector)
                        | Some recordedSelector ->
                            if recordedSelector <> observedSelector then
                                CanonicalMethodChanged(metricId, recordedSelector, observedSelector)

                    for KeyValue(metricId, recordedSelector) in recordedMethods do
                        if not (Map.containsKey metricId observedMethods) then
                            CanonicalMethodWithdrawn(metricId, recordedSelector)
                ]

        // The contribution plan, compared only when both manifests record
        // it, by the same rule as the selectors above.
        let contributionFindings =
            if
                CompositionManifest.recordsPlan recorded
                && CompositionManifest.recordsPlan observed
            then
                planFindings (CompositionManifest.plan recorded) (CompositionManifest.plan observed)
            else
                []

        // The seal-relevant config keys, compared only when both manifests
        // record them, and only over the keys both record: a key the registry
        // gained since the seal is reported by `unrecorded`, and one it
        // dropped is no longer stated by anything.
        let configKeyFindings =
            if
                CompositionManifest.recordsConfigKeys recorded
                && CompositionManifest.recordsConfigKeys observed
            then
                let recordedKeys =
                    CompositionManifest.sealedConfigKeys recorded
                    |> List.map (fun k -> k.Name, k.Value)
                    |> Map.ofList

                [
                    for entry in CompositionManifest.sealedConfigKeys observed do
                        match Map.tryFind entry.Name recordedKeys with
                        | Some recordedValue when recordedValue <> entry.Value ->
                            ConfigKeyChanged(entry.Name, recordedValue, entry.Value)
                        | _ -> ()
                ]
            else
                []

        // The mounted middleware, compared only when both manifests record
        // it: one finding naming both orders when they differ.
        let pipelineFindings =
            if
                CompositionManifest.recordsPipeline recorded
                && CompositionManifest.recordsPipeline observed
                && CompositionManifest.pipeline recorded <> CompositionManifest.pipeline observed
            then
                [
                    PipelineChanged(CompositionManifest.pipeline recorded, CompositionManifest.pipeline observed)
                ]
            else
                []

        componentFindings
        @ knobFindings
        @ canonicalMethodFindings
        @ contributionFindings
        @ configKeyFindings
        @ pipelineFindings

    /// Every declaration the running composition makes that
    /// the sealed binding is too old to have recorded.
    ///
    /// Separate from `compare` rather than folded into its return, because
    /// these are categorically not differences: a caller acting on drift
    /// must not act on these, and a policy refusing on drift must not
    /// refuse on these. Empty whenever the binding is new enough to speak
    /// — so a deployment that re-seals once never sees this again.
    let unrecorded (recorded: CompositionManifest) (observed: CompositionManifest) : CompositionUnrecorded list =
        let canonicalMethodItems =
            if CompositionManifest.recordsCanonicalMethods recorded then
                []
            else
                let metricIds (manifest: CompositionManifest) =
                    coerceEntries manifest.Metrics |> List.map _.Label |> Set.ofList

                let observedSelectors =
                    CompositionManifest.canonicalMethods observed
                    |> List.map (fun m -> m.MetricId, m.Selector)
                    |> Map.ofList

                // Only metrics BOTH sides carry. A grounding-free composition
                // therefore reports nothing at all: with no metric recorded on
                // either side, no selector can exist to be silent about, and
                // that is a provable statement rather than a hedge.
                Set.intersect (metricIds recorded) (metricIds observed)
                |> Set.toList
                |> List.map (fun metricId ->
                    CanonicalMethodUnrecorded(metricId, Map.tryFind metricId observedSelectors))

        // The plan, when the binding predates it and the running composition
        // records one with at least one entry: an empty running plan has
        // nothing to be silent about.
        let planItems =
            let plan = CompositionManifest.plan observed

            if
                not plan.IsEmpty
                && not (CompositionManifest.recordsPlan recorded)
                && CompositionManifest.recordsPlan observed
            then
                [
                    ContributionPlanUnrecorded(plan |> List.map (fun entry -> $"{entry.Kind} by {entry.Owner.Value}"))
                ]
            else
                []

        // The config keys the running composition states and the binding did
        // not record: all of them against a binding that predates the block,
        // the newly registered ones against one that records it.
        let configKeyItems =
            if CompositionManifest.recordsConfigKeys observed then
                let observedKeys = CompositionManifest.sealedConfigKeys observed |> List.map _.Name

                let missing =
                    if CompositionManifest.recordsConfigKeys recorded then
                        let recordedKeys =
                            CompositionManifest.sealedConfigKeys recorded |> List.map _.Name |> Set.ofList

                        observedKeys |> List.filter (not << recordedKeys.Contains)
                    else
                        observedKeys

                if missing.IsEmpty then
                    []
                else
                    [ ConfigKeysUnrecorded missing ]
            else
                []

        // The mounted middleware, when the binding predates it and the
        // running composition mounts at least one stage.
        let pipelineItems =
            let stages = CompositionManifest.pipeline observed

            if
                not stages.IsEmpty
                && not (CompositionManifest.recordsPipeline recorded)
                && CompositionManifest.recordsPipeline observed
            then
                [ PipelineUnrecorded stages ]
            else
                []

        canonicalMethodItems @ planItems @ configKeyItems @ pipelineItems

    // ─── Verifying ───────────────────────────────────────────────────

    /// Verify the seal over a composition binding.
    let private verifyBindingSeal
        (sealer: IDeployRecordSealer)
        (sealedBinding: SealedCompositionBinding)
        : Async<Result<unit, string list>> =
        async {
            let scheme = sealer.Scheme()

            if sealedBinding.Seal.Scheme <> scheme then
                return
                    Error [
                        $"composition binding seal scheme mismatch: verifier owns '{scheme}', seal was minted as '{sealedBinding.Seal.Scheme}'"
                    ]
            else
                let bytes = bindingCanonicalBytes sealedBinding.Binding

                match! sealer.VerifySeal(bytes, sealedBinding.Seal) with
                | Ok() -> return Ok()
                | Error reason -> return Error [ $"composition binding seal does not cover this binding: {reason}" ]
        }

    /// The four questions in the file header, without the
    /// retirement question. Private: every caller reaches it through
    /// `verifyWithRetirement`, which is the whole check.
    let private verifyUnretired (options: BootVerificationOptions) (observed: CompositionManifest) = async {
        match options.Record, options.Binding with
        | None, _ ->
            return
                BootVerificationVerdict.Unsealed
                    "this deployment was started without a sealed deploy record, so there is nothing to verify the running composition against"
        | Some _, None ->
            return
                BootVerificationVerdict.Unsealed
                    "this deployment holds a sealed deploy record but no sealed composition binding, so the running composition cannot be compared with the sealed one"
        | Some sealedRecord, Some sealedBinding ->
            let! recordResult = DeployRecords.verify options.Sealer options.Locate options.Transcript sealedRecord

            let! bindingSealResult = verifyBindingSeal options.Sealer sealedBinding

            let recordFailures =
                match recordResult with
                | Ok() -> []
                | Error failures -> failures

            let bindingFindings = [
                match bindingSealResult with
                | Ok() -> ()
                | Error findings -> yield! findings

                let recordDigest =
                    sealedRecord.Record
                    |> DeployRecord.coerce
                    |> DeployRecords.canonicalBytes
                    |> DeployRecords.digestBytes

                if
                    not (
                        String.Equals(
                            sealedBinding.Binding.DeployRecordDigest,
                            recordDigest,
                            StringComparison.OrdinalIgnoreCase
                        )
                    )
                then
                    $"composition binding belongs to a different deploy record: binding names {sealedBinding.Binding.DeployRecordDigest}, this record digests to {recordDigest}"
            ]

            if not (List.isEmpty recordFailures && List.isEmpty bindingFindings) then
                return BootVerificationVerdict.VerificationFailed(recordFailures, bindingFindings)
            else
                match compare sealedBinding.Binding.Composition observed with
                | [] ->
                    // Drift first, then what could not be
                    // compared. A drifted verdict already names an
                    // actionable difference whose remedy (re-seal the
                    // binding from the running composition) is the same
                    // act that closes the unrecorded gap, so precedence
                    // costs the reader nothing and keeps the verdict
                    // single-subject.
                    match unrecorded sealedBinding.Binding.Composition observed with
                    | [] -> return BootVerificationVerdict.Verified
                    | items -> return BootVerificationVerdict.VerifiedUnrecorded items
                | drift -> return BootVerificationVerdict.Drifted drift
    }

    /// The four questions in the file header, preceded by the
    /// retirement question — *has this deployment been retired?* — and
    /// followed by the level question (`assessLevel`).
    ///
    /// **The retirement is a parameter rather than a field on
    /// `BootVerificationOptions`.** Widening that record would retype its
    /// constructor and break every consumer that builds one literally, for
    /// a feature no existing consumer supplies — the repo's standing
    /// design corollary, and the same call the deploy records and the
    /// verified profile each made for their own records. `verify` below delegates here with
    /// `None`, so a deployment that never retires is byte-for-byte what it
    /// was (GP 11 / GP 13).
    ///
    /// **Retirement is asked FIRST, and answered only when it BINDS this
    /// record.** First, because a decommissioned deployment is the single
    /// most actionable fact available and reporting it behind a drift list
    /// would bury it. Only when bound, because a retirement naming another
    /// deploy says nothing about this one — it has been presented
    /// alongside the wrong record, which is a finding in the same
    /// binding-mismatch family the composition binding already uses, and
    /// emphatically not a reason to refuse the boot of a deployment nobody
    /// retired.
    /// The fifth question, asked of a verdict the first four
    /// answered: read the verification level, and hold it against the
    /// declared floor.
    ///
    /// The level is read only when the record's seal held and the binding
    /// belongs to it (`Verified`, `VerifiedUnrecorded`, `Drifted`); for any
    /// other verdict the record's own declaration is not evidence of
    /// anything and no reading is returned. The floor binds only an
    /// affirmative verdict: a drifted deployment is reported as drifted,
    /// the more actionable finding, with its level beside it.
    let private assessLevel
        (options: BootVerificationOptions)
        (recordDigest: string option)
        (verdict: BootVerificationVerdict)
        : Async<BootVerificationVerdict * VerificationLevelReading option> =
        async {
            match options.Record, recordDigest, verdict with
            | Some sealedRecord,
              Some digest,
              (BootVerificationVerdict.Verified | BootVerificationVerdict.VerifiedUnrecorded _ | BootVerificationVerdict.Drifted _) ->
                let declared, provenance = DeployRecord.verificationLevel sealedRecord.Record
                let! observation = options.Attestor.Observe digest

                let reading =
                    VerificationLevelReading.read declared provenance (options.Attestor.Name()) observation

                let assessed =
                    match options.MinimumLevel with
                    | Some floor when
                        BootVerificationVerdict.isAffirmative verdict
                        && not (VerificationLevel.meets floor reading.Level)
                        ->
                        BootVerificationVerdict.BelowVerificationFloor(reading, floor)
                    | _ -> verdict

                return assessed, Some reading
            | _ -> return verdict, None
        }

    /// The whole check — retirement, the four questions, and the level —
    /// returning the verdict and the level reading `runWithRetirement`
    /// reports beside it.
    let private assessWithRetirement
        (options: BootVerificationOptions)
        (retirement: DeployRetirement option)
        (observed: CompositionManifest)
        : Async<BootVerificationVerdict * VerificationLevelReading option> =
        async {
            let recordDigest =
                options.Record
                |> Option.map (fun sealedRecord ->
                    sealedRecord.Record
                    |> DeployRecord.coerce
                    |> DeployRecords.canonicalBytes
                    |> DeployRecords.digestBytes)

            match recordDigest, retirement with
            | Some digest, Some retirement when DeployRetirement.bindsRecord digest retirement ->
                return BootVerificationVerdict.Retired retirement, None
            | _ ->
                let misbound = [
                    match recordDigest, retirement with
                    | Some digest, Some retirement ->
                        $"a retirement was supplied for a different deploy record: it retires {retirement.DeployRecordDigest}, this record digests to {digest}"
                    | None, Some retirement ->
                        $"a retirement was supplied with no sealed deploy record to bind it to: it retires {retirement.DeployRecordDigest}"
                    | _, None -> ()
                ]

                let! verdict = verifyUnretired options observed

                match verdict, misbound with
                | _, [] -> return! assessLevel options recordDigest verdict
                | BootVerificationVerdict.VerificationFailed(failures, findings), _ ->
                    return BootVerificationVerdict.VerificationFailed(failures, findings @ misbound), None
                | _, _ -> return BootVerificationVerdict.VerificationFailed([], misbound), None
        }

    /// The questions in the file header, preceded by the
    /// retirement question; see `assessWithRetirement`. Returns the verdict
    /// alone.
    let verifyWithRetirement
        (options: BootVerificationOptions)
        (retirement: DeployRetirement option)
        (observed: CompositionManifest)
        : Async<BootVerificationVerdict> =
        async {
            let! verdict, _ = assessWithRetirement options retirement observed
            return verdict
        }

    /// Ask the four questions in the file header and return the verdict.
    ///
    /// Pure with respect to the process: it decides nothing and refuses
    /// nothing. `run` is what turns a verdict into a decision.
    let verify (options: BootVerificationOptions) (observed: CompositionManifest) : Async<BootVerificationVerdict> =
        verifyWithRetirement options None observed

    let private levelProvenanceLabel =
        function
        | VerificationLevelProvenance.DeclaredByRecord -> "declared"
        | VerificationLevelProvenance.InferredFromSchema _ -> "inferred"
        | VerificationLevelProvenance.ObservedByAttestor _ -> "observed"

    /// Record a verdict through the audit seam.
    ///
    /// Emitted as an ordinary `AuditEvent`, so whichever sinks the
    /// deployment composed receive it and this file depends on none of
    /// them. A deployment running a hash-chained ledger gets a
    /// chain-covered boot verdict for free; one running no sink at all
    /// still gets the row in its own audit trail.
    let recordVerdict (options: BootVerificationOptions) (result: BootVerificationResult) : Async<unit> = async {
        let payload: CompositionVerificationRecordedPayload = {
            Verdict = BootVerificationVerdict.label result.Verdict
            Profile = CompositionProfile.label result.Profile
            Policy = BootVerificationPolicy.label result.Policy
            RefusedStart = result.RefusedStart
            Findings = BootVerificationVerdict.findings result.Verdict
            Summary = BootVerificationVerdict.describe result.Verdict
            Level =
                result.Level
                |> Option.map (fun reading -> VerificationLevel.label reading.Level)
            LevelProvenance =
                result.Level
                |> Option.map (fun reading -> levelProvenanceLabel reading.Provenance)
            OccurredAt = DateTimeOffset.UtcNow
        }

        do!
            options.AuditLog.Record(
                AuditScope.shard options.ScopeId,
                AuditSubject.system "BootVerification",
                AuditEvent.CompositionVerificationRecorded payload
            )
            |> AuditRow.orRefuse
    }

    /// Run the preflight against a deployment that may have
    /// been retired, record the verdict, and decide whether the process
    /// may serve.
    ///
    /// `Ok` means serve; `Error` means refuse to start. Both carry the
    /// same result value, because the caller wants the verdict either
    /// way — a refusal an operator cannot read the reason for is a
    /// refusal they will disable.
    ///
    /// The verdict is recorded on both arms, before the decision is
    /// returned. A refusal that never reached the audit trail because the
    /// process stopped first is the one an incident review most needs.
    ///
    /// **`Retired` refuses under EVERY policy, log-and-serve included**,
    /// and that is the one place this file departs from the policy ladder
    /// it otherwise honours exactly. Log-and-serve exists so a deployment
    /// can adopt a check before it knows whether it passes — a grace
    /// period for a check that might be wrong about a deployment that is
    /// fine. A retirement is not that: it is a signed statement, made by
    /// the deployment's own key holder, that this deployment is over.
    /// There is nothing for an operator to watch and grow confident about,
    /// and a policy under which a decommissioned engagement keeps serving
    /// is a policy that makes the certificate a lie.
    ///
    /// `run` above is this with `None`, so nothing changes for a
    /// deployment that supplies no retirement.
    let runWithRetirement
        (options: BootVerificationOptions)
        (retirement: DeployRetirement option)
        (observed: CompositionManifest)
        : Async<Result<BootVerificationResult, BootVerificationResult>> =
        async {
            let policy = CompositionProfile.effectivePolicy options.Profile options.Policy
            let! verdict, level = assessWithRetirement options retirement observed

            let refusedStart =
                match verdict with
                | BootVerificationVerdict.Retired _ -> true
                | _ ->
                    match policy with
                    | BootVerificationPolicy.LogAndServe -> false
                    | BootVerificationPolicy.RefuseOnDrift -> not (BootVerificationVerdict.isAffirmative verdict)

            let result = {
                Verdict = verdict
                Profile = options.Profile
                Policy = policy
                RefusedStart = refusedStart
                Level = level
            }

            do! recordVerdict options result

            return if refusedStart then Error result else Ok result
        }

    /// Run the preflight, record the verdict, and decide whether the
    /// process may serve. `runWithRetirement` with no retirement supplied
    /// — unchanged behaviour for every deployment that has not
    /// decommissioned.
    let run
        (options: BootVerificationOptions)
        (observed: CompositionManifest)
        : Async<Result<BootVerificationResult, BootVerificationResult>> =
        runWithRetirement options None observed

    /// Whether a host whose composition declares a signed start
    /// may start with no sealed deploy record. `Ok` only where
    /// `TOOLUP_ACCEPT_UNSEALED_START` is true and the run is a local loopback
    /// run (`ServerBinding.notLocalLoopback` is empty); otherwise the reason,
    /// naming the setting. Where it is `Ok`, the evaluator runs the check
    /// under the standard profile and log-and-serve, and the verdict stays
    /// `unsealed` in the audit row and the verification report. It answers
    /// only for a run given no record: a run given one runs the whole
    /// declared check, whatever this says. It sees only `config`, never the
    /// listener's resolved addresses (`ASPNETCORE_URLS`, `DOTNET_URLS`, a
    /// `urls` setting, `Kestrel:Endpoints`): the `unsealed-start` start-up
    /// check judges those, and refuses the start before anything serves. So
    /// an evaluator never serves on this answer alone; it composes the host,
    /// whose start-up check runs, and serves only a host that started.
    let mayStartUnsealed (config: ServerConfig) : Result<unit, string> =
        ServerBinding.unsealedStart (ServerBinding.unsealedStartSet ()) (ServerBinding.notLocalLoopback config)

// ─── The verified composition profile ────────────────────────────────

[<RequireQualifiedAccess>]
module VerifiedCompositionProfile =

    /// Render a capability as `effect/determinism/readiness` for an audit
    /// payload. Stable and lowercase; the axis vocabulary is the capability gate's.
    let renderCapability (capability: CompanionCapability) : string =
        let effect =
            match capability.Effect with
            | Pure -> "pure"
            | Effecting -> "effecting"

        let determinism =
            match DeterminismSource.factors capability.Determinism |> Set.toList with
            | [] -> "deterministic"
            | factors -> factors |> List.map DeterminismFactor.toWireString |> String.concat "+"

        let readiness =
            match capability.Readiness with
            | DistributedReady -> "distributed-ready"
            | DevOnly -> "dev-only"

        $"{effect}/{determinism}/{readiness}"

    /// The audit payload for a refused capability access.
    let refusalPayload (profile: CompositionProfile) (denial: CapabilityDenial) : CompositionCapabilityRefusedPayload = {
        Component = denial.Component.Value
        Required = renderCapability denial.Required
        Declared = renderCapability denial.Declared
        Reason = denial.Reason
        Profile = CompositionProfile.label profile
        OccurredAt = DateTimeOffset.UtcNow
    }

    /// Put a refusal on the audit path, as an awaitable.
    ///
    /// The emission itself, separate from how it is scheduled. A caller
    /// that needs to observe the write — a conformance check, an operator
    /// tool draining a refusal before it reports — awaits this;
    /// `auditingObserver` is the same call started fire-and-forget.
    let recordRefusal
        (auditLog: IAuditLog)
        (scope: AuditScope)
        (profile: CompositionProfile)
        (denial: CapabilityDenial)
        : Async<unit> =
        auditLog.Record(
            scope,
            AuditSubject.system "CompositionCapabilityGate",
            AuditEvent.CompositionCapabilityRefused(refusalPayload profile denial)
        )
        |> AuditRow.orRefuse

    /// The warning a failed refusal audit write is logged as.
    let private refusalWarn =
        Background.writeFailureLogger
            "BootVerificationPreflight"
            (Some(ConsoleLogger.ConsoleLogger() :> ILogger))
            ""
            "the refusal"

    /// The deny observer that puts a refusal on the audit path.
    ///
    /// Fire-and-forget, matching `IAuditLog.Record`'s own best-effort
    /// contract: a refusal is already fail-closed by the time this runs,
    /// and blocking the refusing call site on an audit write would make
    /// the security control's cost depend on the audit backend's latency.
    /// Observed: started through `Background.startAudit`, so a
    /// sink that throws is a Warning to the console and never kills the
    /// host. The refusal itself is unaffected either way.
    let auditingObserver
        (auditLog: IAuditLog)
        (scope: AuditScope)
        (profile: CompositionProfile)
        : CapabilityDenial -> unit =
        fun denial ->
            try
                recordRefusal auditLog scope profile denial
                |> Background.startAudit refusalWarn "CompositionCapabilityRefused audit"
            with ex ->
                refusalWarn "CompositionCapabilityRefused audit" ex

    /// Resolve the capability gate a composition runs under.
    ///
    /// Under `Standard` an absent signature leaves the gate `disabled` —
    /// the pre-657 behaviour, unchanged. Under `Verified` an absent
    /// signature is **refused**: a mandatory gate with nothing to check
    /// against would grant everything while presenting as enforcement,
    /// which is worse than no gate at all because it is believed.
    let resolveGate
        (profile: CompositionProfile)
        (onDeny: CapabilityDenial -> unit)
        (signature: CapabilitySignature option)
        : Result<ICompositionCapabilityGate, CompositionProfileRefusal> =
        match profile, signature with
        | CompositionProfile.Standard, None -> Ok CompositionCapabilityGate.disabled
        | CompositionProfile.Standard, Some declared -> Ok(CompositionCapabilityGate.create onDeny declared)
        | CompositionProfile.Verified, None -> Error CapabilityGateUndeclared
        | CompositionProfile.Verified, Some declared -> Ok(CompositionCapabilityGate.create onDeny declared)

    /// The mandatory gate with its refusals already on the audit path —
    /// the one call a verified composition makes.
    let auditedGate
        (auditLog: IAuditLog)
        (scopeId: string)
        (profile: CompositionProfile)
        (signature: CapabilitySignature option)
        : Result<ICompositionCapabilityGate, CompositionProfileRefusal> =
        resolveGate profile (auditingObserver auditLog (AuditScope.shard scopeId) profile) signature

    // ─── The seam-authority arm of the profile ────────────

    /// Every component that appears in the capability signature but has
    /// declared no reachable-seam set, ordinally sorted so the refusal
    /// message is deterministic.
    ///
    /// The signature is the roster deliberately: it is the set of
    /// components the composition has already declared an envelope for,
    /// so "declared an effect envelope but no seam set" is exactly the
    /// half-declared state the verified profile must not accept. A
    /// component absent from both is invisible to the effect gate too,
    /// and the capability gate's default-deny already covers it.
    let undeclaredSeamComponents (signature: CapabilitySignature) (grants: SeamGrantSignature) : string list =
        signature
        |> Map.toList
        |> List.map fst
        |> List.filter (fun componentId -> not (SeamGrant.isDeclared (SeamGrant.resolve grants componentId)))
        |> List.map ComponentId.value
        |> List.sortWith (fun a b -> System.String.CompareOrdinal(a, b))

    /// Resolve the **seam-authority** gate a composition runs under.
    ///
    /// Under `Standard` this is additive by construction: with no grant
    /// signature the returned gate grants every seam, so its decisions are
    /// exactly `resolveGate`'s and a composition that declares nothing is
    /// byte-for-byte unchanged (GP 11). Under `Verified` a missing grant
    /// signature — or a component in the envelope that declared no seams —
    /// is **refused**, for the same reason `CapabilityGateUndeclared`
    /// exists: a mandatory seam check with nothing declared would permit
    /// every seam while presenting as enforcement, which is worse than no
    /// check because it is believed.
    let resolveSeamGate
        (profile: CompositionProfile)
        (onDeny: CapabilityDenial -> unit)
        (signature: CapabilitySignature option)
        (grants: SeamGrantSignature option)
        : Result<ISeamAuthorityGate, CompositionProfileRefusal> =
        match profile, signature, grants with
        | CompositionProfile.Standard, None, _ -> Ok SeamAuthorityGate.disabled
        | CompositionProfile.Standard, Some declared, None ->
            Ok(SeamAuthorityGate.unrestricted (CompositionCapabilityGate.create onDeny declared))
        | CompositionProfile.Standard, Some declared, Some declaredSeams ->
            Ok(SeamAuthorityGate.create onDeny declared declaredSeams)
        | CompositionProfile.Verified, None, _ -> Error CapabilityGateUndeclared
        | CompositionProfile.Verified, Some _, None -> Error(SeamGrantsUndeclared [])
        | CompositionProfile.Verified, Some declared, Some declaredSeams ->
            match undeclaredSeamComponents declared declaredSeams with
            | [] -> Ok(SeamAuthorityGate.create onDeny declared declaredSeams)
            | undeclared -> Error(SeamGrantsUndeclared undeclared)

    /// The mandatory seam gate with its refusals already on the audit path
    /// — the one call a verified composition makes for the outbound half,
    /// mirroring `auditedGate` for the effect half.
    let auditedSeamGate
        (auditLog: IAuditLog)
        (scopeId: string)
        (profile: CompositionProfile)
        (signature: CapabilitySignature option)
        (grants: SeamGrantSignature option)
        : Result<ISeamAuthorityGate, CompositionProfileRefusal> =
        resolveSeamGate profile (auditingObserver auditLog (AuditScope.shard scopeId) profile) signature grants

    /// Bind an external-compute dispatcher to the profile.
    ///
    /// Under `Verified` the dispatcher is wrapped in the
    /// `ExecutionProfileGate`, so an `Isolated` spec a backend does not
    /// declare the posture for is refused before the payload leaves the
    /// process. Under `Standard` the dispatcher is returned exactly as
    /// handed over — no decorator, no branch, no allocation (GP 13).
    ///
    /// This is what makes the verified profile the isolated-execution
    /// profile's enforcement layer rather than a second thing to
    /// remember to switch on.
    let enforceExecutionProfile
        (profile: CompositionProfile)
        (dispatcher: IExternalComputeDispatcher)
        : IExternalComputeDispatcher =
        match profile with
        | CompositionProfile.Standard -> dispatcher
        | CompositionProfile.Verified -> ExecutionProfileGate.enforce dispatcher

    /// Check a backend can honour the execution profile it will be asked
    /// for, at composition time rather than at first submission.
    ///
    /// Under `Standard` the question is not asked — the dispatcher's own
    /// per-submission check remains the gate. Under `Verified` a backend
    /// that will be handed `Isolated` work and does not assert the
    /// clauses is refused up front, naming every clause it is missing.
    let verifyIsolation
        (profile: CompositionProfile)
        (backend: string)
        (execution: ExecutionProfile)
        (posture: IsolationPosture)
        : Result<unit, CompositionProfileRefusal> =
        match profile with
        | CompositionProfile.Standard -> Ok()
        | CompositionProfile.Verified ->
            if IsolationPosture.honours execution posture then
                Ok()
            else
                Error(IsolationPostureShortfall(backend, IsolationPosture.shortfall posture))

// ─── The remoting-decoder facet ──────────────────────────
//
// Opting a record onto the closed decoder algebra is REQUIRED under the
// verified composition profile and optional everywhere else, and
// "required" is expressed the way that profile already expresses every
// requirement: as a facet the boot preflight checks and the deployment
// verification report carries, never as a build gate. GP 13 holds — a
// deployment that declares no API records to the facet declares nothing
// to check, so the lightweight platform is untouched and an existing
// verified deployment that upgrades does not suddenly refuse to boot.
//
// **The record set is what `Api.make` mounted** (`ServedApiRecords`), so a
// record a root forgot to declare is a `Reflection` line rather than an
// absence; corpus coverage alone stays declared.
//
// **Corpus coverage is declared too, and it is a separate axis from
// registration for a reason the report depends on.** A record can decode
// through the algebra over shapes the wire corpus never draws, and a
// deployment's own assertion that its decoder works is not evidence that
// it does. Splitting the two lets the report render `Verified` only for
// the conjunction and `Observed` for everything else — a deployment's
// assertion about itself never reading as a pass.

/// How one API record's responses decode.
[<RequireQualifiedAccess>]
type RemotingDecoderClass =
    /// Every wire type this record carries has a registered
    /// closed-algebra decoder.
    | Algebra
    /// At least one does not, and decodes by reflection over the open
    /// type graph instead.
    | Reflection

/// One API record's classification.
type RemotingDecoderBinding = {
    /// The API record's name, as the composition root calls it.
    DecoderApiRecord: string
    DecoderClass: RemotingDecoderClass
    /// The wire types this record carries that have no registered
    /// decoder, in declaration order. Empty exactly when the
    /// classification is `Algebra`.
    DecoderUncovered: string list
    /// Whether the wire corpus draws the shapes this record carries —
    /// DECLARED by whoever registered the decoders, never inferred here.
    /// `false` is the honest default and costs the record nothing but a
    /// `Verified` it had not earned.
    DecoderCorpusCovered: bool
}

/// What the facet found.
type RemotingDecoderFacet = {
    /// The profile the deployment declared.
    FacetProfile: CompositionProfile
    /// Whether an algebra decoder is MANDATORY under that profile rather
    /// than advisory. Carried rather than re-derived from the profile,
    /// the way `SeamAuthorityIntegrity.DeclarationMandatory` is and for
    /// the same reason: a reader deciding what is demanded should not
    /// have to know the two move together today.
    FacetRequired: bool
    /// One entry per declared API record, in declaration order.
    FacetBindings: RemotingDecoderBinding list
}

[<RequireQualifiedAccess>]
module RemotingDecoderFacet =

    /// Whether the profile makes a registered decoder mandatory.
    ///
    /// Its own predicate rather than a `= Verified` test at each call
    /// site, matching `CompositionProfile.requiresSeamGrants` and
    /// `requiresCapabilityGate`.
    let requiresAlgebraDecoders =
        function
        | CompositionProfile.Standard -> false
        | CompositionProfile.Verified -> true

    /// Classify each declared API record against the decoders registered
    /// in this process.
    ///
    /// `declared` is `(record name, the wire types it carries, whether
    /// the wire corpus draws those shapes)`. Pure, offline, and total: it
    /// reads the registry and nothing else, so it can be called from a
    /// composition root, from the report's evidence, and from a test
    /// without any of the three needing a different answer.
    let inspect (profile: CompositionProfile) (declared: (string * string list * bool) list) : RemotingDecoderFacet =
        let registered = RemotingDecoders.registered () |> Set.ofList

        let bindings =
            declared
            |> List.map (fun (record, wireTypes, corpusCovered) ->
                let uncovered =
                    wireTypes |> List.filter (fun name -> not (registered.Contains name))

                {
                    DecoderApiRecord = record
                    DecoderClass =
                        if List.isEmpty uncovered then
                            RemotingDecoderClass.Algebra
                        else
                            RemotingDecoderClass.Reflection
                    DecoderUncovered = uncovered
                    DecoderCorpusCovered = corpusCovered
                })

        {
            FacetProfile = profile
            FacetRequired = requiresAlgebraDecoders profile
            FacetBindings = bindings
        }

    /// The platform's own `_platform.*` API records, classified.
    ///
    /// The declared form: `PlatformDecoders.coveredApiRecords` is what the
    /// generator declared for every platform record. A root with its own
    /// API records composes its declarations with it and passes the whole
    /// list to `inspect`; the two go through the same function, so a
    /// consumer's record and a platform one are graded identically. The
    /// form a root usually wants is `inspectServed`, which reads what was
    /// MOUNTED rather than what was declared.
    ///
    /// It does NOT register anything. `PlatformDecoders.registerAll` is
    /// an explicit act the root performs; a facet that registered what
    /// it was about to report on would always report success.
    let inspectPlatform (profile: CompositionProfile) : RemotingDecoderFacet =
        inspect profile PlatformDecoders.coveredApiRecords

    /// The wire types an API record's methods return, by the
    /// key the registry uses: each field's curried function chain walked
    /// to its `Async<'r>` and `'r` taken. A field that does not end in an
    /// `Async<_>` is not a remoting method and carries nothing to decode.
    let private returnTypesOf (apiRecord: Type) : string list =
        let rec returnOf (fieldType: Type) : Type option =
            if Reflection.FSharpType.IsFunction fieldType then
                let _, range = Reflection.FSharpType.GetFunctionElements fieldType
                returnOf range
            elif
                fieldType.IsGenericType
                && fieldType.GetGenericTypeDefinition() = typedefof<Async<_>>
            then
                Some(fieldType.GetGenericArguments()[0])
            else
                None

        Reflection.FSharpType.GetRecordFields(
            apiRecord,
            Reflection.BindingFlags.Public ||| Reflection.BindingFlags.NonPublic
        )
        |> Array.toList
        |> List.choose (fun f -> returnOf f.PropertyType)
        |> List.distinct
        |> List.map RemotingDecoders.keyFor

    /// A type's simple name without a generic-arity suffix — the name a
    /// composition root calls the record by, and the key
    /// `coveredApiRecords` declares corpus coverage under.
    let private recordName (apiRecord: Type) : string =
        let n = apiRecord.Name
        let tick = n.IndexOf '`'
        if tick >= 0 then n.Substring(0, tick) else n

    /// Classify every API record this process has SERVED.
    ///
    /// The denominator is what `Api.make` mounted (`ServedApiRecords`),
    /// not what a root declared, so a record a root forgot to declare is
    /// a `Reflection` line rather than an absence. The wire types are
    /// read off each record's own methods; corpus coverage is still
    /// DECLARED — taken from `declared` by record name, `false` when the
    /// record declares nothing — because a mounted record proves nothing
    /// about whether the corpus draws its shapes. Only F# records with
    /// function fields are API records; any other type handed to
    /// `Api.make` is not a remoting contract and is skipped.
    let inspectServed
        (profile: CompositionProfile)
        (declared: (string * string list * bool) list)
        : RemotingDecoderFacet =
        let corpusCovered =
            declared |> List.map (fun (record, _, covered) -> record, covered) |> Map.ofList

        ServedApiRecords.all ()
        |> List.filter (fun t ->
            Reflection.FSharpType.IsRecord(t, Reflection.BindingFlags.Public ||| Reflection.BindingFlags.NonPublic))
        |> List.map (fun t ->
            let name = recordName t
            name, returnTypesOf t, (Map.tryFind name corpusCovered |> Option.defaultValue false))
        |> inspect profile

    /// The served set, with the platform's own declarations
    /// supplying corpus coverage. The one-liner for a root that mounts
    /// the SDK's surfaces and its own modules and declares nothing
    /// further: every platform record reads `Algebra` and corpus-covered
    /// (the generator verified each), a consumer's record reads whatever
    /// it registered.
    let inspectServedPlatform (profile: CompositionProfile) : RemotingDecoderFacet =
        inspectServed profile PlatformDecoders.coveredApiRecords

    /// Coverage: how many of the facet's records decode through the
    /// algebra, over how many there are.
    let coverage (facet: RemotingDecoderFacet) : int * int =
        let algebra =
            facet.FacetBindings
            |> List.filter (fun binding -> binding.DecoderClass = RemotingDecoderClass.Algebra)
            |> List.length

        algebra, List.length facet.FacetBindings

    /// One line for the boot log: the coverage ratio, the profile, and
    /// whether the algebra is mandatory under it.
    let describe (facet: RemotingDecoderFacet) : string =
        let algebra, total = coverage facet

        sprintf
            "remoting decoders: %d of %d served API record(s) decode through the closed algebra (profile %s, algebra decoders %s)"
            algebra
            total
            (CompositionProfile.label facet.FacetProfile)
            (if facet.FacetRequired then "mandatory" else "advisory")

    // ─── The ARGUMENT side, on the JSON wire ─────────────────────────
    //
    // The facet above is about what the CLIENT decodes: a record's method
    // RETURN types, on the binary wire. The server's own decode edge is the
    // other direction — the ARGUMENT types its methods take, arriving as JSON
    // and decoded at the argument seam, which consults `Codecs.resolveJson`
    // first. This is that facet: the same served set, the same classifier,
    // the same binding shape, over argument types against the JSON decoders.
    // It follows the profile (`requiresAlgebraDecoders`): the generator's
    // argument leg covers every platform record's arguments by construction.

    /// The wire types an API record's methods TAKE, by the registry key:
    /// each field's curried function chain walked to its `Async<_>`,
    /// every domain collected. `unit` is dropped — a `unit -> Async<_>`
    /// method decodes no argument at all.
    let private argumentTypesOf (apiRecord: Type) : string list =
        let rec argumentsOf (fieldType: Type) (acc: Type list) : Type list option =
            if Reflection.FSharpType.IsFunction fieldType then
                let domain, range = Reflection.FSharpType.GetFunctionElements fieldType
                argumentsOf range (domain :: acc)
            elif
                fieldType.IsGenericType
                && fieldType.GetGenericTypeDefinition() = typedefof<Async<_>>
            then
                Some(List.rev acc)
            else
                None

        Reflection.FSharpType.GetRecordFields(
            apiRecord,
            Reflection.BindingFlags.Public ||| Reflection.BindingFlags.NonPublic
        )
        |> Array.toList
        |> List.collect (fun f -> argumentsOf f.PropertyType [] |> Option.defaultValue [])
        |> List.filter (fun t -> t <> typeof<unit>)
        |> List.distinct
        |> List.map RemotingDecoders.keyFor

    /// Classify every SERVED API record by its argument
    /// types against the JSON algebra registry. Corpus coverage is
    /// `false` throughout: the wire corpus draws the corpus's own types,
    /// and no platform argument type is among them yet.
    ///
    /// A record's argument is covered when EITHER its own record-scoped
    /// registration exists, OR an unscoped one does — the same two-step
    /// lookup the seam does, read here off the process-wide table.
    let inspectServedArguments (profile: CompositionProfile) : RemotingDecoderFacet =
        let registered = ToolUp.Remoting.Json.JsonDecoders.registered () |> Set.ofList

        let bindings =
            ServedApiRecords.all ()
            |> List.filter (fun t ->
                Reflection.FSharpType.IsRecord(t, Reflection.BindingFlags.Public ||| Reflection.BindingFlags.NonPublic))
            |> List.map (fun t ->
                let recName = recordName t

                let isCovered (key: string) =
                    registered.Contains(Some recName, key) || registered.Contains(None, key)

                let uncovered = argumentTypesOf t |> List.filter (isCovered >> not)

                {
                    DecoderApiRecord = recName
                    DecoderClass =
                        if List.isEmpty uncovered then
                            RemotingDecoderClass.Algebra
                        else
                            RemotingDecoderClass.Reflection
                    DecoderUncovered = uncovered
                    DecoderCorpusCovered = false
                })

        {
            FacetProfile = profile
            FacetRequired = requiresAlgebraDecoders profile
            FacetBindings = bindings
        }

    /// One line for the boot log: argument-side coverage on the JSON wire.
    let describeArguments (facet: RemotingDecoderFacet) : string =
        let algebra, total = coverage facet

        sprintf
            "remoting argument decoders: %d of %d served API record(s) take every argument through the JSON algebra (profile %s, argument decoders %s)"
            algebra
            total
            (CompositionProfile.label facet.FacetProfile)
            (if facet.FacetRequired then "mandatory" else "advisory")

    // ─── The codec posture: one walk over every mounted contract ─────
    //
    // The two facets above read the registries' census. This one walks what
    // the dispatcher itself resolves: every argument and every answer of
    // every SERVED API record's contract, through `Codecs`, under
    // `VerifiedOnly` (`Proxy.codecMisses`, the same walk a `VerifiedOnly`
    // mount refuses on). Its misses are what the strict posture would refuse,
    // so a `ReflectionFallback` deployment reads, at boot, what turning the
    // switch would cost.

    /// Every served API record with the wire types its contract carries that
    /// `Codecs` does not resolve, in first-mount order; a record with none is
    /// listed with an empty list.
    let inspectCodecs () : (string * ToolUp.Remoting.Server.Proxy.CodecMiss list) list =
        ServedApiRecords.all ()
        |> List.filter (fun t ->
            Reflection.FSharpType.IsRecord(t, Reflection.BindingFlags.Public ||| Reflection.BindingFlags.NonPublic))
        |> List.map (fun t ->
            recordName t, ToolUp.Remoting.Server.Proxy.codecMisses (ToolUp.Remoting.Server.Contract.read t))

    /// One line for the boot log: the posture, how many served records
    /// resolve every argument and answer through a registered codec, and the
    /// records the strict posture would refuse, each with its first miss.
    let describeCodecs (policy: DecodePolicy) (inspected: (string * ToolUp.Remoting.Server.Proxy.CodecMiss list) list) =
        let refused = inspected |> List.filter (snd >> List.isEmpty >> not)

        let posture =
            match policy with
            | DecodePolicy.ReflectionFallback -> "ReflectionFallback"
            | DecodePolicy.VerifiedOnly -> "VerifiedOnly"

        let tail =
            match refused with
            | [] -> "none would be refused under VerifiedOnly"
            | records ->
                records
                |> List.map (fun (record, misses) ->
                    let first = List.head misses

                    sprintf
                        "%s (%d miss(es), first: %s %A %s)"
                        record
                        (List.length misses)
                        first.Method
                        first.Leg
                        first.WireType)
                |> String.concat "; "
                |> sprintf "would be refused under VerifiedOnly: %s"

        sprintf
            "remoting codecs: %d of %d served API record(s) read every argument and write every answer through a registered codec (posture %s); %s"
            (List.length inspected - List.length refused)
            (List.length inspected)
            posture
            tail

    /// The records this facet classifies as `Reflection`, in declaration
    /// order.
    let reflectionRecords (facet: RemotingDecoderFacet) : string list =
        facet.FacetBindings
        |> List.filter (fun binding -> binding.DecoderClass = RemotingDecoderClass.Reflection)
        |> List.map _.DecoderApiRecord

    /// The boot check.
    ///
    /// Under `Verified` a record on the reflection path REFUSES, naming
    /// every one; under every other profile the facet is informational
    /// and this returns `Ok` whatever it found. A verified deployment
    /// that declared no records also returns `Ok` — there is nothing to
    /// refuse, and refusing an empty declaration would turn the facet
    /// into the build gate GP 13 keeps it from being.
    let verify (facet: RemotingDecoderFacet) : Result<unit, CompositionProfileRefusal> =
        if not facet.FacetRequired then
            Ok()
        else
            match reflectionRecords facet with
            | [] -> Ok()
            | records -> Error(RemotingDecodersUnregistered records)

    /// The boot check for the ARGUMENT facet.
    ///
    /// A cousin of `verify` rather than a reuse of it: `verify`'s
    /// `RemotingDecodersUnregistered` names records only, matching the
    /// response facet's shipped refusal, which this leaves unchanged.
    /// The argument side's refusal names each record's UNCOVERED
    /// argument TYPES beside its name (842.B) — an operator reading
    /// "IPresenceApi" alone has nothing to act on; the pair does. Same
    /// shape otherwise: not required is `Ok`, required with nothing on
    /// the reflection path is `Ok`, and a `Verified` deployment that
    /// declared no records also returns `Ok` (GP 13 — an unmandated
    /// facet gates nothing, and neither does an empty one).
    let verifyArguments (facet: RemotingDecoderFacet) : Result<unit, CompositionProfileRefusal> =
        if not facet.FacetRequired then
            Ok()
        else
            match
                facet.FacetBindings
                |> List.filter (fun binding -> binding.DecoderClass = RemotingDecoderClass.Reflection)
                |> List.map (fun binding -> binding.DecoderApiRecord, binding.DecoderUncovered)
            with
            | [] -> Ok()
            | records -> Error(RemotingArgumentDecodersUnregistered records)

    /// Mirror the facet into the tier-neutral shape the verification report
    /// carries.
    ///
    /// The mapping lives HERE, beside the facet, rather than in the
    /// report — the shape the seam-authority posture established and the
    /// report's header requires of every section: the
    /// report mints no verification logic and re-labels a substrate's
    /// own verdict, so the substrate is what does the labelling.
    let toIntegrity (facet: RemotingDecoderFacet) : RemotingDecoderIntegrity = {
        DecoderProfile = CompositionProfile.label facet.FacetProfile
        DecoderMandatory = facet.FacetRequired
        DecoderRecords =
            facet.FacetBindings
            |> List.map (fun binding -> {
                RecordApiRecord = binding.DecoderApiRecord
                RecordClassification =
                    match binding.DecoderClass with
                    | RemotingDecoderClass.Algebra -> "algebra"
                    | RemotingDecoderClass.Reflection -> "reflection"
                RecordUncovered = binding.DecoderUncovered
                RecordCorpusCovered = binding.DecoderCorpusCovered
            })
    }