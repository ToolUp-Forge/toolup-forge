// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

namespace ToolUp.Facts

open Fuaran.Facts
open ToolUp.Facts
open System.Collections.Generic
open ToolUp.Platform
open ToolUp.Platform.Infra
open ToolUp.Platform.VectorKnowledgeTypes

// ─── DisclosureTaint ─────────────────────────────────────────────────
//
// The taint walk: information-flow control as *data* on the fact
// derivation graph, layered onto the egress verdict of a fact's own disclosure. For a fact
// whose derivation includes a `Restricted(TaintPropagating)` input, the
// gate inherits the restriction — unless the path from that tainted input
// down to the fact crosses a declared declassification routine (a
// `Computed` fact whose operation is in the catalog). Each crossing is an
// auditable event (GP 6).
//
// **The graph.** A fact-to-fact derivation edge exists where a downstream
// fact's `Evidence.InputHashes` names a data-object version that an
// upstream fact *produced* as its `Series` value — the only fact→fact
// derivation the fact store records (supersession is a *within-lineage*
// edge, not a derivation, and is deliberately NOT a taint conduit: a
// correction of a value is not a derivation *from* it). Absent that
// linkage a fact has no upstream and cannot be tainted — so a deployment
// that does not chain facts through series outputs sees no taint, exactly
// as before (GP 11).
//
// **The conjunction.** Taint is carried as the SET of
// contributing policies rather than one representative, and a policy may
// declare a contributor scope (a party). A declassification routine then
// clears only the parties that accepted it, so a joint fact discloses only
// when the path satisfies EVERY contributing party's policy. Fail-closed:
// a party-scoped policy needs an explicit acceptance, and an unscoped
// policy is cleared by any declared routine, so a deployment declaring no scope
// is unchanged.
//
// **Computed lineage.** The graph above is INFERRED, and the
// sentence two paragraphs up states the consequence plainly: a derivation
// not routed through a `Series` output is invisible, and an invisible
// upstream carries no taint. That is a property of the projection, not of
// the computation — the transform tree that produced the frame knows what
// flowed into it. `analyzeWithLineage` therefore consumes a computed label
// where one exists (`ComputedLineage`, fed from the assembly algebra by
// `AssemblyTaint`) and uses the inferred graph only where none does. The
// fallback is not silent: it raises a `LineageInferred` finding naming the
// facts it fell back on, so a verdict resting on inference can never pass
// for one resting on computation. Verdicts are otherwise unchanged — a
// deployment wiring no transform trees gets the verdicts of the inferred graph.
//
// **A fact computed from named facts.** A derived fact whose evidence names
// its inputs as facts (`FactInput`, `fact:<id>`) carries a computed lineage
// of its own: its label is the join of those facts' labels, read from the
// same nodes, so a restricted input taints it at every door, a declared
// routine for its operation clears it, and no `LineageInferred` finding is
// raised for it.
//
// **Pure core.** The walk (`analyze`) is a pure function over an explicit
// `FactDerivationGraph`, so it is unit-testable with hand-built graphs and
// carries no store dependency; `buildGraph` projects an `IFactStore`
// listing onto that graph. The gate composes the two.

/// The fact derivation graph the taint walk runs over — every fact in
/// scope keyed by id, plus the immediate-upstream adjacency (a fact id →
/// the fact ids it was derived from). `UpstreamOf` returns `[]` for a leaf
/// (or an unknown id), so the walk terminates at inputs with no recorded
/// producer.
type FactDerivationGraph = {
    Facts: Map<string, Fact>
    UpstreamOf: string -> string list
}

/// One declassification crossing found on a fact's derivation — a
/// declared routine that cleared otherwise-inherited taint. Audited on the
/// disclose path (GP 6).
type TaintCrossing = {
    /// The declassifier fact on the path.
    DeclassifierFactId: string
    OperationId: string
    /// The version of the operation the declassifier was computed by, when
    /// its node records exactly one.
    OperationVersion: string option
    Rationale: string
    /// The contributing parties whose taint this crossing
    /// actually cleared (the routine's accepting scopes ∩ what reached it).
    /// Empty when the cleared policies declare no party, so no party
    /// accepted anything.
    AcceptedScopes: string list
}

/// The taint analysis for one target fact at one egress check.
type TaintOutcome = {
    /// The target inherits an undeclassified restriction from an upstream
    /// input ⇒ the gate must deny even though the target's own disclosure
    /// permits egress. `None` when the target is clean.
    ///
    /// The *representative* of `InheritedPolicyRefs` (the nearest declared
    /// policy first), which a single-party verdict's deny ref names.
    InheritedPolicyRef: string option
    /// EVERY tainting policy that reaches the target and that
    /// no accepted declassification cleared. The conjunction is exactly
    /// "this list is empty": a path satisfies every contributing party's
    /// policy or the gate denies.
    InheritedPolicyRefs: string list
    /// The contributing parties among `InheritedPolicyRefs`,
    /// distinct and sorted. These are the parties whose consent is missing;
    /// the deny names them.
    UnsatisfiedScopes: string list
    /// Every contributing party whose restricted data reaches
    /// the target's lineage at all, cleared or not (the contribution facet,
    /// plan D4). Distinct and sorted.
    ContributorScopes: string list
    /// Declassification crossings on the target's derivation (deduped by
    /// declassifier fact id). Audited when the target discloses.
    Crossings: TaintCrossing list
    /// `InheritedPolicyRefs` as a lattice element. The same
    /// content, in the type that has a named join and executable laws; the
    /// list beside it keeps its nearest-declared-first ORDER, which is what
    /// picks `InheritedPolicyRef`, the deny ref.
    InheritedLabel: TaintLabel
    /// What the reader of this verdict must know about the
    /// EVIDENCE it rests on, over and above the verdict itself. Findings
    /// never change a verdict. The one raised here names the facts whose
    /// upstream was inferred from evidence linkage rather than computed from
    /// a transform tree, so a weaker derivation can never pass for a
    /// stronger one silently.
    Findings: DisclosureFinding list
}

/// The COMPUTED side of lineage: the label a fact's own
/// transform tree computed for it, for the facts that have one.
///
/// The inferred graph beside it answers "what does the store's evidence
/// linkage suggest flowed in"; this answers "what does the computation say
/// flowed in". Where both exist the computed answer wins, because it is the
/// derivation rather than a projection of it — and, crucially, a fact with a
/// computed label needs no upstream edge at all, so a derivation that never
/// routed through a `Series` output stops being invisible.
///
/// `LabelOf` returns `None` for a fact with no computed lineage, which is
/// the fallback — recorded as a `LineageInferred` finding, never silent.
type ComputedLineage = { LabelOf: string -> TaintLabel option }

module ComputedLineage =

    /// Nothing is computed: every derivation falls back to the inferred
    /// graph and says so. What `analyze` passes, so a deployment that has
    /// wired no transform trees keeps the inferred graph's verdicts exactly
    /// and gains only the honesty about how they were reached.
    let none: ComputedLineage = { LabelOf = fun _ -> None }

    let ofMap (labels: Map<string, TaintLabel>) : ComputedLineage = { LabelOf = labels.TryFind }

    let ofList (labels: (string * TaintLabel) list) : ComputedLineage = ofMap (Map.ofList labels)

module DisclosureTaint =

    /// The routine a node declares: a node whose one operation is in the
    /// catalog. A node with no operation, or with two (a join of payloads
    /// that disagree), is never a declassifier.
    let private routineOf (config: DisclosureTaintConfig) (node: DisclosureTaintNode) : DeclassificationRoutine option =
        match node.Operations with
        | [ operationId ] -> DisclosureTaintConfig.declassifierFor config operationId
        | _ -> None

    /// The declassification routine a fact's method declares, when any — a
    /// `Computed` fact whose operation id is in the catalog. A
    /// `HumanAsserted` / `Imported` fact is never a declassifier (a routine
    /// is a deterministic operation, plan 562.B).
    let declassifierOf (config: DisclosureTaintConfig) (fact: Fact) : DeclassificationRoutine option =
        routineOf config (DisclosureTaintNode.ofFact fact)

    /// The policies that make a node a taint *source*: the `Restricted`
    /// policies it carries that are declared `TaintPropagating`.
    let private sourcePolicies (config: DisclosureTaintConfig) (node: DisclosureTaintNode) : string list =
        node.Policies |> List.filter (DisclosureTaintConfig.isTaintPropagating config)

    /// One node the walk is part-way through: the inputs still to settle, and
    /// the policy refs its settled inputs carry, in the order they were met.
    /// `Fact` is `None` for the target, whose own output is not asked for.
    type private OpenNode = {
        Fact: (string * DisclosureTaintNode) option
        mutable Pending: string list
        InputRefs: ResizeArray<string>
    }

    /// Analyse the taint reaching `targetId` in `graph` under `config`.
    ///
    /// Taint of a fact's *output* propagates downstream along derivation
    /// edges: a fact's output is tainted iff it is a taint source itself OR
    /// any input's output is tainted — *unless* the fact is a declassifier,
    /// which clears the taint its routine is entitled to clear (and whose
    /// clearing is recorded as a crossing). The target's verdict is driven
    /// by its *inputs*: it inherits whatever taint survives. The target's
    /// own disclosure is handled by the egress resolver, not here — so a
    /// directly-classified fact permitted at the surface is not self-denied.
    ///
    /// **The conjunction.** Taint is carried as the SET of
    /// contributing policies rather than one representative, and a
    /// declassifier clears only the policies its `AcceptingScopes` entitles
    /// it to, at a version of its operation its `Versions` names
    /// (`DisclosureTaintConfig.routineClears`, at the version the node
    /// records). Three consequences:
    ///
    ///  - a routine accepted by party A does **not** clear party B's taint —
    ///    B's restriction survives A's declassification and the target
    ///    denies, so one party's consent can never launder another's data
    ///    (plan D3);
    ///  - the verdict is a conjunction over the contributing parties: every
    ///    one must be satisfied, and any survivor denies;
    ///  - a routine narrowed to versions clears nothing at a fact of another
    ///    version of its operation, so the taint flows on and no crossing is
    ///    recorded there.
    ///
    /// Fail-closed throughout: a party-scoped policy is cleared only by an
    /// explicit acceptance, so an absent, unknown or unevaluable acceptance
    /// denies. An **unscoped** policy is cleared by any declared routine,
    /// so a deployment that declares no contributor
    /// scope is byte-for-byte unchanged (GP 11 / GP 13).
    ///
    /// **Computed lineage, with the inferred graph as a reported
    /// fallback.** Where `lineage` supplies a label a transform tree
    /// computed for a fact, that label IS the fact's upstream: the
    /// computation says what flowed in, so the inferred adjacency is neither
    /// consulted nor needed, and a derivation that never routed through a
    /// `Series` output is no longer invisible. Where it does not, the walk
    /// falls back to the inferred graph exactly as before — and records a
    /// `LineageInferred` finding naming the facts it fell back on, so no
    /// party can mistake an inference for a computation. A fact with no
    /// evidence inputs at all raises nothing: there is no derivation there to
    /// have inferred.
    let private walk
        (config: DisclosureTaintConfig)
        (lineage: ComputedLineage)
        (nodeOf: string -> DisclosureTaintNode option)
        (upstreamOf: string -> string list)
        (targetId: string)
        : TaintOutcome =
        // Memoised output-taint per fact id: the distinct policy refs the
        // fact's output carries, nearest-declared first. Empty ⇒ clean.
        let memo = Dictionary<string, string list>()
        // Crossings deduped by declassifier fact id.
        let crossings = Dictionary<string, TaintCrossing>()
        // Every contributing party seen anywhere on the walked
        // lineage, cleared or not (the contribution facet).
        let contributors = HashSet<string>()
        // Facts whose upstream the walk took from the inferred
        // graph because no transform tree had labelled them.
        let inferred = HashSet<string>()

        /// A fact with inferred evidence inputs and no computed label had its
        /// upstream INFERRED. A fact with no inputs is a leaf, and a fact whose
        /// every input names a fact (`FactInput`) had its lineage computed:
        /// nothing was inferred about either, so reporting them would be noise.
        let noteInferred (factId: string) (node: DisclosureTaintNode) =
            if not (List.isEmpty (DisclosureTaintNode.inferredInputs node)) then
                inferred.Add factId |> ignore

        let noteContributor (policyRef: string) =
            match DisclosureTaintConfig.scopeOf config policyRef with
            | Some party -> contributors.Add party |> ignore
            | None -> ()

        let recordCrossing
            (factId: string)
            (routine: DeclassificationRoutine)
            (version: string option)
            (cleared: string list)
            =
            if not (crossings.ContainsKey factId) then
                crossings[factId] <- {
                    DeclassifierFactId = factId
                    OperationId = routine.OperationId
                    OperationVersion = version
                    Rationale = routine.Rationale
                    AcceptedScopes =
                        cleared
                        |> List.choose (DisclosureTaintConfig.scopeOf config)
                        |> List.distinct
                        |> List.sort
                }

        /// A node opened with its inputs unsettled. A label a transform tree
        /// computed is the fact's upstream outright. Otherwise the facts its
        /// evidence names (`FactInput`) are its computed lineage, and the
        /// data-object versions it names are taken from the inferred graph,
        /// which is reported.
        let openInputs (factId: string) (node: DisclosureTaintNode) (fact: (string * DisclosureTaintNode) option) =
            match lineage.LabelOf factId with
            | Some computed -> {
                Fact = fact
                Pending = []
                InputRefs = ResizeArray(TaintLabel.policyRefs computed)
              }
            | None ->
                noteInferred factId node

                {
                    Fact = fact
                    Pending = DisclosureTaintNode.namedInputs node @ upstreamOf factId
                    InputRefs = ResizeArray()
                }

        /// The taint a fact's output carries, given what its inputs carry.
        let outputTaint (factId: string) (node: DisclosureTaintNode) (inputTaint: string list) : string list =
            match routineOf config node with
            | Some routine ->
                // A declassifier clears only what it is entitled to at its
                // node's version; anything else flows on. The crossing is
                // recorded when it actually cleared something.
                let version = DisclosureTaintNode.versionOf node

                let cleared, retained =
                    inputTaint
                    |> List.partition (DisclosureTaintConfig.routineClears config routine version)

                if not (List.isEmpty cleared) then
                    recordCrossing factId routine version cleared

                retained
            | None ->
                // Own source first (so the deny names the nearest declared
                // policy), then inherited — a fact can be a source AND carry
                // upstream taint, and the conjunction needs both.
                match sourcePolicies config node with
                | [] -> inputTaint
                | sources -> sources @ inputTaint |> List.distinct

        /// The join of the output labels of everything `start` still has
        /// pending: their union, nearest-declared first, so a deny keeps
        /// naming the nearest policy.
        ///
        /// Depth first, each node settled after its inputs and each input
        /// before the next, over a stack on the heap: the length of a
        /// derivation chain is data a writer chooses, and a call per step
        /// would let a long one overflow the thread's stack, which ends the
        /// process.
        let inputTaintOf (start: OpenNode) : string list =
            let path = Stack<OpenNode>()
            // The facts open on `path`. Cycle guard — the content-addressed
            // store is acyclic, but never let a malformed graph loop.
            let visiting = HashSet<string>()
            let mutable settled = []
            path.Push start

            while path.Count > 0 do
                let current = path.Peek()

                match current.Pending with
                | input :: rest ->
                    current.Pending <- rest

                    match memo.TryGetValue input with
                    | true, cached -> current.InputRefs.AddRange cached
                    | _ when visiting.Contains input -> ()
                    | _ ->
                        match nodeOf input with
                        // An input with no visible producing fact contributes
                        // no taint (it is not a taint source we can see).
                        | None -> memo[input] <- []
                        | Some node ->
                            visiting.Add input |> ignore
                            path.Push(openInputs input node (Some(input, node)))
                | [] ->
                    path.Pop() |> ignore
                    let inputTaint = current.InputRefs |> List.ofSeq |> List.distinct

                    match current.Fact with
                    | None -> settled <- inputTaint
                    | Some(factId, node) ->
                        let output = outputTaint factId node inputTaint

                        // Every policy this fact's output carries is a
                        // contribution; a ref cleared upstream by a declassifier
                        // was already noted at the source fact that minted it,
                        // so clearing never erases the contribution facet.
                        for policyRef in output do
                            noteContributor policyRef

                        visiting.Remove factId |> ignore
                        memo[factId] <- output
                        path.Peek().InputRefs.AddRange output

            settled

        // The target's inherited taint = the union of its inputs' output
        // taint, less whatever the target's own routine (if it is a
        // declassifier) is entitled to clear.
        let targetNode = nodeOf targetId

        let inputTaint =
            match targetNode, lineage.LabelOf targetId with
            | Some node, _ -> inputTaintOf (openInputs targetId node None)
            | None, Some computed -> TaintLabel.policyRefs computed
            | None, None ->
                inputTaintOf {
                    Fact = None
                    Pending = upstreamOf targetId
                    InputRefs = ResizeArray()
                }

        let targetRoutine =
            targetNode
            |> Option.bind (fun node ->
                routineOf config node
                |> Option.map (fun routine -> routine, DisclosureTaintNode.versionOf node))

        let inheritedPolicyRefs =
            match targetRoutine with
            | Some(routine, version) ->
                let cleared, retained =
                    inputTaint
                    |> List.partition (DisclosureTaintConfig.routineClears config routine version)

                if not (List.isEmpty cleared) then
                    recordCrossing targetId routine version cleared

                retained
            | None -> inputTaint

        // The target's own registered policy is a contribution too — a
        // party's own fact disclosed under its own policy is still that
        // party's data leaving (the audit facet, plan D4). Its egress
        // stance is the egress resolver's business, not the walk's.
        targetNode
        |> Option.iter (fun node -> node.Policies |> List.iter noteContributor)

        {
            InheritedPolicyRef = List.tryHead inheritedPolicyRefs
            InheritedPolicyRefs = inheritedPolicyRefs
            UnsatisfiedScopes =
                inheritedPolicyRefs
                |> List.choose (DisclosureTaintConfig.scopeOf config)
                |> List.distinct
                |> List.sort
            ContributorScopes = contributors |> List.ofSeq |> List.sort
            Crossings = crossings.Values |> List.ofSeq
            InheritedLabel = TaintLabel.ofPolicyRefs inheritedPolicyRefs
            Findings =
                if inferred.Count = 0 then
                    []
                else
                    [ DisclosureFinding.LineageInferred(inferred |> List.ofSeq |> List.sort) ]
        }

    /// The walk over an explicit graph of facts.
    let analyzeWithLineage
        (config: DisclosureTaintConfig)
        (lineage: ComputedLineage)
        (graph: FactDerivationGraph)
        (targetId: string)
        : TaintOutcome =
        walk
            config
            lineage
            (fun factId -> graph.Facts.TryFind factId |> Option.map DisclosureTaintNode.ofFact)
            graph.UpstreamOf
            targetId

    /// The walk over a scope's disclosure-taint index: the same outcome the
    /// walk over the scope's facts gives, read from the nodes the writes
    /// recorded. `upstream` is `DisclosureTaintIndex.upstream index`, built
    /// once per check and shared by every fact the check judges.
    let analyzeIndex
        (config: DisclosureTaintConfig)
        (index: DisclosureTaintIndex)
        (upstream: string -> string list)
        (targetId: string)
        : TaintOutcome =
        walk config ComputedLineage.none (fun factId -> DisclosureTaintIndex.tryNode factId index) upstream targetId

    /// The walk of a figure the server derives from facts and never stores (a
    /// forecast), over a scope's disclosure-taint index: the figure is the node
    /// `figureId`, carrying no policy of its own, whose evidence names each of
    /// `inputs` as a fact, and whose operation is `operationId` when one is
    /// given with the version of it the figure is computed by. So the figure is
    /// decided exactly as a stored fact computed from the same facts by the
    /// same operation at the same version would be: it inherits what its
    /// inputs' outputs carry, and a declared routine for the operation clears
    /// what it is entitled to at that version, recording the crossing.
    /// `figureId` must not be a fact id the index holds.
    let analyzeDerived
        (config: DisclosureTaintConfig)
        (index: DisclosureTaintIndex)
        (upstream: string -> string list)
        (figureId: string)
        (operation: (string * string) option)
        (inputs: string list)
        : TaintOutcome =
        let figure: DisclosureTaintNode = {
            Policies = []
            Operations = operation |> Option.map fst |> Option.toList
            Versions = operation |> Option.map snd |> Option.toList
            Inputs = inputs |> List.map FactInput.ofFactId
            Produces = []
        }

        walk
            config
            ComputedLineage.none
            (fun factId ->
                if factId = figureId then
                    Some figure
                else
                    DisclosureTaintIndex.tryNode factId index)
            upstream
            figureId

    /// The walk with no computed lineage — every derivation taken from the
    /// inferred graph, which is what the store can offer on its own. Verdicts
    /// are the inferred graph's, and the outcome SAYS its lineage was
    /// inferred.
    let analyze (config: DisclosureTaintConfig) (graph: FactDerivationGraph) (targetId: string) : TaintOutcome =
        analyzeWithLineage config ComputedLineage.none graph targetId

    /// Project a fact listing onto a `FactDerivationGraph`. The upstream
    /// adjacency is the disclosure-taint index's (`DisclosureTaintIndex.upstream`):
    /// a fact's `Evidence.InputHashes` linked to the facts whose `Series`
    /// value produced those data-object versions, every producer of a version
    /// included. Facts with no such linkage are leaves, so a deployment that
    /// does not chain facts through series outputs has an edgeless graph and
    /// sees no taint.
    let buildGraph (facts: Fact list) : FactDerivationGraph = {
        Facts = facts |> List.map (fun f -> f.FactId, f) |> Map.ofList
        UpstreamOf = DisclosureTaintIndex.upstream (DisclosureTaintIndex.ofFacts facts)
    }

/// The bridge between the dataset-assembly transform algebra
/// and the taint lattice: the one place the two tiers meet.
///
/// The algebra's fold (`AssemblyLabelling`) is generic in the label and
/// knows nothing about disclosure; the lattice (`TaintLabel`) knows nothing
/// about frames. This module supplies one to the other, so there is exactly
/// one join in the estate and the transform tier never grew a second.
module AssemblyTaint =

    /// The labelling the algebra's fold runs over: the lattice, plus the
    /// caller's declared label per source.
    let labelling (labelOfSource: AssemblySource -> TaintLabel) : TransformLabelling<TaintLabel> = {
        Bottom = TaintLabel.bottom
        Join = TaintLabel.join
        LabelOfSource = labelOfSource
    }

    /// A per-source labelling from declared `(source, policy refs)` pairs,
    /// keyed by the source's provenance identity so two bindings that name
    /// the same vintage agree.
    ///
    /// A source nobody declared labels as `bottom` — a positive statement
    /// that it carries no restricted data, not an oversight the model can
    /// detect. That is why the declaration is compose-time data: which party
    /// a source belongs to is knowledge the composition has and the frame
    /// does not.
    let labelOfSources (sourceLabels: (AssemblySource * string list) list) : AssemblySource -> TaintLabel =
        let byIdentity =
            sourceLabels
            |> List.map (fun (source, policyRefs) ->
                AssemblyProvenance.sourceIdentity source, TaintLabel.ofPolicyRefs policyRefs)
            |> Map.ofList

        fun source ->
            byIdentity.TryFind(AssemblyProvenance.sourceIdentity source)
            |> Option.defaultValue TaintLabel.bottom

    /// The label a labelled node's output frame carries — the join of
    /// everything that flowed into it.
    let labelOf (node: LabelledTransform<TaintLabel>) : TaintLabel = node.Label

    /// The label a single transform CONTRIBUTES, as a function of the node
    /// alone. Only `Join` contributes anything: it is where a second party
    /// enters the pipeline.
    let contributedBy (labelOfSource: AssemblySource -> TaintLabel) (transform: AssemblyTransform) : TaintLabel =
        AssemblyLabelling.contributedBy (labelling labelOfSource) transform

    /// The labelled pipeline of a spec: every node with the label its output
    /// carries, and the label of the frame the spec produces.
    let ofSpec (labelOfSource: AssemblySource -> TaintLabel) (spec: DatasetAssemblySpec) =
        AssemblyLabelling.ofSpec (labelling labelOfSource) spec

    /// The label of the frame a spec produces — what a fact asserted from any
    /// of its output versions inherits.
    let outputLabel (labelOfSource: AssemblySource -> TaintLabel) (spec: DatasetAssemblySpec) : TaintLabel =
        AssemblyLabelling.outputLabelOf (labelling labelOfSource) spec

    /// Declassification of a computed label under a declared routine crossed
    /// at `version` of its operation — the one operator that lowers it,
    /// entitled exactly as far as `DisclosureTaintConfig.routineClears` says.
    /// The walk above filters its ordered ref list by the same predicate; that
    /// the two agree on every label is a stated law rather than an assumption.
    let declassify
        (config: DisclosureTaintConfig)
        (routine: DeclassificationRoutine)
        (version: string option)
        (label: TaintLabel)
        : TaintLabel =
        TaintLabel.narrowsTo (DisclosureTaintConfig.routineClears config routine version) label

    /// The computed lineage for facts asserted from labelled assemblies:
    /// each fact takes the output label of the spec that produced it. The
    /// `ComputedLineage` the walk consumes, and the reason those facts raise
    /// no `LineageInferred` finding.
    let lineageOf
        (labelOfSource: AssemblySource -> TaintLabel)
        (producedBy: (string * DatasetAssemblySpec) list)
        : ComputedLineage =
        producedBy
        |> List.map (fun (factId, spec) -> factId, outputLabel labelOfSource spec)
        |> ComputedLineage.ofList

/// A composed surface whose contract is that a withheld point is never drawn
/// and is named: the fact render tools, the page requests, the narrative
/// publication read. A composition registers one per surface it arms
/// (`FactsCompose.addWithholdingSurface`), and the startup finding below
/// reads them.
type WithholdingSurface = {
    /// What was composed, in the words the finding uses ("render tools").
    Name: string
    /// The egress door it asks the disclosure gate at.
    Surface: FactEgressSurface
}

/// The finding raised when a withholding surface is composed over a
/// disclosure configuration that cannot withhold at it.
module DisclosureReachFinding =

    /// The finding's code, leading its message.
    [<Literal>]
    let Code = "FACTS-DISCLOSURE-CANNOT-TAINT"

    /// The message, or `None` when nothing needs saying: no surface is
    /// composed, no policy is registered (every `Restricted` ref then
    /// denies), or something can be withheld at the composed surfaces.
    let assess (config: DisclosureTaintConfig) (composed: WithholdingSurface list) : string option =
        let surfaces = composed |> List.map _.Surface |> List.distinct

        match surfaces, DisclosureTaintConfig.withholdingReachAt surfaces config with
        | [], _
        | _, Unregistered
        | _, CanWithhold _ -> None
        | _, CannotWithhold ->
            let policies =
                config.Policies
                |> Map.toList
                |> List.map (fun (_, policy) ->
                    sprintf
                        "%s (%A; permits %s)"
                        policy.PolicyRef
                        policy.Mode
                        (policy.PermitSurfaces
                         |> List.map FactEgressSurface.toString
                         |> String.concat ", "))
                |> String.concat "; "

            let names = composed |> List.map _.Name |> List.distinct |> String.concat ", "

            Some(
                sprintf
                    "%s: %s composed, whose contract is that a withheld point is never drawn and is named, but the disclosure configuration cannot withhold at %s. Policies: %s. None is taint-propagating or contributor-scoped and each permits every composed surface, so no Restricted fact can be withheld there and the withheld-point paths are unreachable (Internal facts are still withheld). If a plain configuration is intended, set TOOLUP_ACCEPT_PLAIN_DISCLOSURE=1; otherwise narrow a policy's PermitSurfaces or mark one TaintPropagating."
                    Code
                    names
                    (surfaces |> List.map FactEgressSurface.toString |> String.concat ", ")
                    policies
            )