// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

namespace ToolUp.Facts

open Fuaran.Facts
open ToolUp.Facts
open ToolUp.Platform
open ToolUp.Platform.VectorKnowledgeTypes
open ToolUp.Platform.Compose

// ─── A published model output, cited by a narrative ──────────────────
//
// A model's published output is a `ModelledFact`, kept in `IModelledFactStore`
// and never in `IFactStore`. A grounded narrative cites one as
// `mfact:<modelled fact id>`, and only as that: an observed Fact is cited by
// its bare id, and the two kinds never stand in for each other. The ids are
// domain-separated and the stores type-separated, so a modelled fact cited as
// a Fact, or a Fact cited as `mfact:`, names nothing in the store it is looked
// up in, and the gate refuses it as a reference that does not resolve.
//
// The gate checks every `mfact:` reference it is shown:
//
//   0. **against the narrative's declared reference kinds** — `mfact` is not in
//      `GroundedNarrativeDefinition.defaultReferenceKinds`, so a narrative that
//      does not declare `mfact` (`withCitableReferenceKinds` /
//      `withReferenceKinds`) is refused under `UndeclaredReferenceKind` naming
//      the kind and the narrative before the store is read;
//   1. **from the modelled fact store, in the caller's scope** — the record
//      under the id, or nothing;
//   2. **as its own record** — the id recomputed from the record's members,
//      the model's provenance among them, is the id cited, so the provenance a
//      certificate seals is the one the id commits to;
//   3. **through the one disclosure predicate** — judged by the record's own
//      classification at the narrative's surface (the row form of the
//      composed disclosure gate); a gate that cannot judge a row is asked by
//      id, which knows no modelled fact and withholds it;
//   4. **against the surface's admitted run modes** — `promoted` and `frozen`
//      are approved outputs; `extendedPreview` and `refitPreview` are
//      previews, refused by default on published narratives under
//      `UnapprovedModelledRunMode` and admitted by default in chat with their
//      run mode carried on the verdict (`ModelledRunModePolicy`);
//   5. **at its value** — the stated figure is compared with the record's
//      value at the precision it is stated to, exactly as a Fact's is.
//
// A modelled fact is never superseded: a model re-run is a new vintage with an
// id of its own, so a published record is current. The kind is composed with
// the store: no store, no `mfact:` kind, and the gate refuses the prefix as a
// kind nobody registered.

/// The one disclosure judgement of published model outputs, shared by every
/// reader that puts a modelled figure in front of someone.
[<RequireQualifiedAccess>]
module ModelledFactDisclosure =

    /// What a record was derived from: the inputs its evidence names, a fact by
    /// its bare id among them, and the dataset vintage its model evaluated.
    let private derivationOf (fact: ModelledFact) : DisclosureTaintNode =
        fact.Model.DatasetVintageHash :: fact.Evidence.InputHashes
        |> DisclosureTaintNode.ofInputs fact.Disclosure

    /// The verdict on each of `facts` for `principal` at `surface`, keyed by
    /// modelled fact id: each record judged by its own classification through
    /// the row form of `disclosure`. A gate that cannot judge a row is asked
    /// by id, which knows no modelled fact and withholds it. Read a verdict
    /// through `FactDisclosureGate.verdictFor`, which withholds an id it
    /// finds no verdict for.
    let check
        (disclosure: IFactDisclosureGate)
        (scope: ResolvedScope)
        (principal: string)
        (surface: FactEgressSurface)
        (facts: ModelledFact list)
        : Async<Map<string, FactDisclosureVerdict>> =
        let ids = facts |> List.map _.ModelledFactId

        match facts, disclosure with
        | [], _ -> async { return Map.empty }
        | _, (:? IHeldFactRowDisclosureGate as rows) ->
            rows.CheckHeldRows(
                scope,
                principal,
                surface,
                ids,
                facts
                |> List.map (fun fact -> {
                    FactId = fact.ModelledFactId
                    Metric = fact.Metric.Value
                    Disclosure = fact.Disclosure
                    Derivation = FigureDerivation.Node(derivationOf fact)
                })
            )
        | _, idForm -> idForm.Check(scope, principal, surface, ids)

/// Which run modes of a published model output (`ModelledFact`) a surface
/// admits as a verified figure. Approved outputs (`Promoted` and `Frozen`) are
/// admitted under every policy; preview outputs (`ExtendedPreview` and
/// `RefitPreview`) are admitted only under `IncludingPreviews`.
[<RequireQualifiedAccess>]
type ModelledRunModeAdmission =
    /// Only approved outputs (`Promoted` and `Frozen`) count as verified;
    /// preview outputs (`ExtendedPreview` and `RefitPreview`) are refused.
    | ApprovedOnly
    /// Both approved outputs (`Promoted` and `Frozen`) and preview outputs
    /// (`ExtendedPreview` and `RefitPreview`) count as verified.
    | IncludingPreviews

/// Predicates over `ModelRunMode` and `ModelledRunModeAdmission`.
[<RequireQualifiedAccess>]
module ModelledRunModeAdmission =

    /// Whether `mode` is an approved model output (`Promoted` or `Frozen`).
    let isApproved (mode: ModelRunMode) : bool =
        match mode with
        | Promoted
        | Frozen -> true
        | ExtendedPreview
        | RefitPreview -> false

    /// Whether `mode` is a preview model output (`ExtendedPreview` or `RefitPreview`).
    let isPreview (mode: ModelRunMode) : bool = not (isApproved mode)

    /// Whether `admission` admits a record produced in `mode`.
    let admits (admission: ModelledRunModeAdmission) (mode: ModelRunMode) : bool =
        match admission with
        | ModelledRunModeAdmission.ApprovedOnly -> isApproved mode
        | ModelledRunModeAdmission.IncludingPreviews -> true

/// Per-surface run-mode admission for published model outputs: what published
/// narratives (`NarrativeRunModes`) and the chat assistant's answer gate
/// (`AssistantRunModes`) each admit as a verified figure.
type ModelledRunModePolicy = {
    /// Admitted run modes for published narratives (default: `ApprovedOnly`).
    NarrativeRunModes: ModelledRunModeAdmission
    /// Admitted run modes for the chat assistant's answer gate (default: `IncludingPreviews`).
    AssistantRunModes: ModelledRunModeAdmission
}

/// Defaults for `ModelledRunModePolicy`.
[<RequireQualifiedAccess>]
module ModelledRunModePolicy =

    /// Published narratives admit approved outputs (`Promoted` and `Frozen`)
    /// only; the chat assistant admits previews too, carrying the run mode on
    /// its verdict.
    let defaults: ModelledRunModePolicy = {
        NarrativeRunModes = ModelledRunModeAdmission.ApprovedOnly
        AssistantRunModes = ModelledRunModeAdmission.IncludingPreviews
    }

type internal IModelledFactCitationRunModes =
    abstract AdmittedRunModes: ModelledRunModeAdmission

/// Why an `mfact:` reference does not resolve. Each case names what to repair.
[<RequireQualifiedAccess>]
type ModelledFactCitationRefusal =
    /// The id after `mfact:` is not a modelled fact id (64 lower-case hex
    /// digits).
    | MalformedReference of reference: string
    /// The scope publishes no modelled fact under this id. An observed Fact
    /// is cited by its bare id, never as `mfact:`.
    | NotPublished of modelledFactId: string
    /// The store answered a record whose id, recomputed from its own members
    /// (the model's provenance among them), is not the id cited.
    | NotItsOwnRecord of modelledFactId: string * reason: string
    /// The modelled fact store could not be read.
    | ReadFailed of modelledFactId: string * reason: string

/// What re-reading an `mfact:` reference answers.
type ModelledFactCitationCheck =
    /// The record is published, is its own, and the reader may see it here.
    | ModelledFactCitationHolds of ModelledFact
    /// The record is published, and the reader may not see it at this
    /// surface. Names the policy, never the value.
    | ModelledFactCitationWithheld of policyRef: string
    /// The reference does not resolve, and why.
    | ModelledFactCitationRefused of ModelledFactCitationRefusal

/// A citable reference kind that re-reads a published modelled fact for the
/// narrative's reader at the narrative's surface. The grounding gate takes the
/// kind named `ModelledFactCitation.ReferenceKind` through this face; the plain
/// `Resolve` (a scope id and no surface) answers `Unresolved`, since the store
/// is only ever read under a resolved scope.
///
/// GP 12 audit: identity by value (strings and records), async at the
/// boundary, no callbacks, no state between calls.
type IModelledFactCitationKind =
    inherit ICitableReferenceKind

    /// Re-read the modelled fact a reference id (the part after the `:`)
    /// names, for `principal` in `scope`, judged at `surface`.
    abstract Recheck:
        scope: ResolvedScope * principal: string * surface: FactEgressSurface * referenceId: string ->
            Async<ModelledFactCitationCheck>

/// The `mfact:` reference kind: its name, its certificate admission, the
/// wording of its refusals and the kind over a composed store.
[<RequireQualifiedAccess>]
module ModelledFactCitation =

    /// The reference kind of a published model output: a narrative cites one
    /// as `mfact:<modelled fact id>`.
    [<Literal>]
    let ReferenceKind =
        ToolUp.Platform.Narrative.NarrativeFacts.CitationRef.ModelledFactKind

    /// The kind a modelled fact's admission carries in a grounding
    /// certificate: the record's own kind on the wire.
    [<Literal>]
    let AdmissionKind = ModelledFact.IdLabel

    /// The subject the modelled value describes, rendered.
    [<Literal>]
    let SubjectAttribute = "subject"

    /// The metric's id.
    [<Literal>]
    let MetricAttribute = "metric"

    /// The period the modelled value describes, rendered.
    [<Literal>]
    let PeriodAttribute = "period"

    /// The model's id, then its version.
    [<Literal>]
    let ModelAttribute = "model"

    /// The content address of the model's specification.
    [<Literal>]
    let SpecHashAttribute = "specHash"

    /// The content address of the dataset vintage the model evaluated.
    [<Literal>]
    let DatasetVintageAttribute = "datasetVintage"

    /// The method or provider that executed the model.
    [<Literal>]
    let ProviderAttribute = "provider"

    /// How the model produced the output (`frozen`, `extendedPreview`,
    /// `refitPreview`, `promoted`).
    [<Literal>]
    let RunModeAttribute = "runMode"

    /// The input content hashes or observed fact ids the record names as its
    /// evidence, in its order. Carried only when there is one.
    [<Literal>]
    let InputHashesAttribute = "inputHashes"

    /// The record's statistical uncertainty, `name=value` per part it states.
    /// Carried only when the record states one.
    [<Literal>]
    let UncertaintyAttribute = "uncertainty"

    /// The reference a narrative cites `fact` by.
    let reference (fact: ModelledFact) : string =
        ReferenceKind + ":" + fact.ModelledFactId

    /// One sentence naming what to repair.
    let describe (refusal: ModelledFactCitationRefusal) : string =
        match refusal with
        | ModelledFactCitationRefusal.MalformedReference reference ->
            sprintf "reference '%s' is not a modelled fact reference (mfact:<64 lower-case hex digits>)" reference
        | ModelledFactCitationRefusal.NotPublished id ->
            sprintf
                "no modelled fact '%s' is published in this scope; an observed Fact is cited by its bare id, never as mfact:"
                id
        | ModelledFactCitationRefusal.NotItsOwnRecord(id, reason) ->
            sprintf "the record stored as modelled fact '%s' is not its own: %s" id reason
        | ModelledFactCitationRefusal.ReadFailed(id, reason) ->
            sprintf "modelled fact '%s' could not be read: %s" id reason

    let private uncertaintyOf (u: ModelUncertainty) : string list = [
        "method=" + u.Method
        for name, value in
            [
                "standardError", u.StandardError
                "lower", u.Lower
                "upper", u.Upper
                "confidenceLevel", u.ConfidenceLevel
            ] do
            match value with
            | Some v -> name + "=" + v.Text
            | None -> ()
        for KeyValue(name, value) in u.DistributionSummary |> Option.defaultValue Map.empty do
            name + "=" + value.Text
    ]

    /// The admission a cited modelled fact is sealed as at `location`: what it
    /// is about, the model's provenance, its rendering as stated and its
    /// evidence, ordered by name as the signed body orders them.
    let admission
        (location: string)
        (reference: string)
        (rendering: string)
        (fact: ModelledFact)
        : CertificateAdmission =
        let model = fact.Model

        {
            Kind = AdmissionKind
            Reference = reference
            Location = location
            Attributes =
                [
                    SubjectAttribute, [ Fact.subjectRendering fact.Subject ]
                    MetricAttribute, [ fact.Metric.Value ]
                    PeriodAttribute, [ Fact.periodRendering fact.Period ]
                    CertificateAdmission.AsOfAttribute, [ Instant.toWire fact.AsOf ]
                    ModelAttribute, [ model.ModelId; model.ModelVersion ]
                    SpecHashAttribute, [ model.SpecHash ]
                    DatasetVintageAttribute, [ model.DatasetVintageHash ]
                    ProviderAttribute, [ model.ProviderId ]
                    RunModeAttribute, [ ModelRunMode.code model.RunMode ]
                    CertificateAdmission.ResultAttribute, [ rendering ]
                    if not (List.isEmpty fact.Evidence.InputHashes) then
                        InputHashesAttribute, fact.Evidence.InputHashes
                    match fact.Uncertainty with
                    | Some u -> UncertaintyAttribute, uncertaintyOf u
                    | None -> ()
                ]
                |> List.sortBy fst
                |> List.map (fun (name, values) -> { Name = name; Values = values })
        }

    /// Re-read the modelled fact `modelledFactId` names from `store` in
    /// `scope`, check it is its own record, and judge it for `principal` at
    /// `surface` through `disclosure`.
    let recheck
        (store: IModelledFactStore)
        (disclosure: IFactDisclosureGate)
        (scope: ResolvedScope)
        (principal: string)
        (surface: FactEgressSurface)
        (modelledFactId: string)
        : Async<ModelledFactCitationCheck> =
        async {
            if not (ModelledFactPublish.isId modelledFactId) then
                return
                    ModelledFactCitationRefused(
                        ModelledFactCitationRefusal.MalformedReference(ReferenceKind + ":" + modelledFactId)
                    )
            else
                match! store.Get(scope, modelledFactId) with
                | Error e ->
                    return
                        ModelledFactCitationRefused(
                            ModelledFactCitationRefusal.ReadFailed(modelledFactId, FactStoreError.describe e)
                        )
                | Ok None -> return ModelledFactCitationRefused(ModelledFactCitationRefusal.NotPublished modelledFactId)
                | Ok(Some fact) ->
                    match ModelledFact.verifyId fact with
                    | Error refusal ->
                        return
                            ModelledFactCitationRefused(
                                ModelledFactCitationRefusal.NotItsOwnRecord(modelledFactId, Refusal.describe refusal)
                            )
                    | Ok _ when fact.ModelledFactId <> modelledFactId ->
                        return
                            ModelledFactCitationRefused(
                                ModelledFactCitationRefusal.NotItsOwnRecord(
                                    modelledFactId,
                                    sprintf "the store answered modelled fact '%s'" fact.ModelledFactId
                                )
                            )
                    | Ok _ ->
                        let! verdicts = ModelledFactDisclosure.check disclosure scope principal surface [ fact ]

                        match FactDisclosureGate.verdictFor verdicts modelledFactId with
                        | FactDisclosable -> return ModelledFactCitationHolds fact
                        | FactNotDisclosable policyRef -> return ModelledFactCitationWithheld policyRef
        }

    /// What a re-read `mfact:` reference resolves to for a reader that compares
    /// figures: a record that holds is current, rendered under `registry`'s
    /// declaration of its metric as `query_modelled_facts` renders it, with its
    /// value when it is a scalar; a withheld one names its policy and never its
    /// value; a refused one resolves nothing.
    let resolution
        (registry: Grounding.IMetricRegistry option)
        (check: ModelledFactCitationCheck)
        : CitableReferenceResolution =
        match check with
        | ModelledFactCitationHolds fact ->
            let metric = registry |> Option.bind (fun r -> r.TryGetMetric fact.Metric.Value)

            CitableReferenceCurrent(
                [ FactRendering.renderFor metric fact.Value ],
                PopulationValue.comparable fact.Value
            )
        | ModelledFactCitationWithheld policyRef -> CitableReferenceWithheld policyRef
        | ModelledFactCitationRefused _ -> CitableReferenceUnresolved

    /// The `mfact:` reference kind over `store`, judging every record it
    /// re-reads through `disclosure` and admitting `admission` run modes at
    /// the narrative grounding gate.
    let kindWithRunModes
        (admission: ModelledRunModeAdmission)
        (store: IModelledFactStore)
        (disclosure: IFactDisclosureGate)
        : IModelledFactCitationKind =
        { new IModelledFactCitationKind with
            member _.Kind = ReferenceKind

            member _.Resolve(_, _, _) = async { return CitableReferenceUnresolved }

            member _.Recheck(scope, principal, surface, referenceId) =
                recheck store disclosure scope principal surface referenceId
          interface IModelledFactCitationRunModes with
              member _.AdmittedRunModes = admission
        }

    /// The `mfact:` reference kind over `store` with the default narrative
    /// run-mode admission (`ModelledRunModeAdmission.ApprovedOnly`), judging
    /// every record it re-reads through `disclosure`.
    let kind (store: IModelledFactStore) (disclosure: IFactDisclosureGate) : IModelledFactCitationKind =
        kindWithRunModes ModelledRunModePolicy.defaults.NarrativeRunModes store disclosure

    /// The `mfact:` reference kind a reader holding a resolved scope asks (the
    /// assistant's answer gate), over what a deployment composed and admitting
    /// `admission` run modes: each reference is re-read by `recheck` in that
    /// scope at the surface named, refused as `CitableReferenceUnresolved`
    /// when `admission` refuses its run mode, and otherwise rendered under
    /// `registry` (`resolution`) alongside its run-mode wire code. The plain
    /// `Resolve` answers `CitableReferenceUnresolved`. Without a modelled fact
    /// store or a disclosure gate every reference is unresolved, so it admits
    /// no figure.
    let composedWithRunModes
        (admission: ModelledRunModeAdmission)
        (store: IModelledFactStore option)
        (disclosure: IFactDisclosureGate option)
        (registry: Grounding.IMetricRegistry option)
        : IScopedCitableReferenceKind =
        let resolveModelled scope principal surface referenceId = async {
            match store, disclosure with
            | Some store, Some disclosure ->
                let! check = recheck store disclosure scope principal surface referenceId

                match check with
                | ModelledFactCitationHolds fact when not (ModelledRunModeAdmission.admits admission fact.Model.RunMode) ->
                    return CitableReferenceUnresolved, None
                | ModelledFactCitationHolds fact ->
                    return resolution registry check, Some(ModelRunMode.code fact.Model.RunMode)
                | _ -> return resolution registry check, None
            | _ -> return CitableReferenceUnresolved, None
        }

        { new IScopedCitableReferenceKind with
            member _.Kind = ReferenceKind

            member _.Resolve(_, _, _) = async { return CitableReferenceUnresolved }

            member _.ResolveIn(scope, principal, surface, referenceId) = async {
                let! resolved, _ = resolveModelled scope principal surface referenceId
                return resolved
            }
          interface IModelledCitableReferenceKind with
              member _.ResolveWithRunModeIn(scope, principal, surface, referenceId) =
                  resolveModelled scope principal surface referenceId
        }

    /// The `mfact:` reference kind a reader holding a resolved scope asks (the
    /// assistant's answer gate) under the default assistant run-mode admission
    /// (`ModelledRunModeAdmission.IncludingPreviews`).
    let composed
        (store: IModelledFactStore option)
        (disclosure: IFactDisclosureGate option)
        (registry: Grounding.IMetricRegistry option)
        : IScopedCitableReferenceKind =
        composedWithRunModes ModelledRunModePolicy.defaults.AssistantRunModes store disclosure registry