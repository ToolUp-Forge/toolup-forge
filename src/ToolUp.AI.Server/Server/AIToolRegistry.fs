module ToolUp.AI.AIToolRegistry

open System.Collections.Generic
open System.Text.Json.Nodes
open Microsoft.AspNetCore.Http
open ToolUp.Platform
open ToolUp.Platform.AI
open ToolUp.Platform.Audit
open ToolUp.AI
open ToolUp.Platform.Scope
open ToolUp.Platform.Compose
open ToolUp.Platform.Infra

/// A registered tool: metadata + executable function.
/// The Execute function receives JSON arguments and HttpContext
/// (for scope resolution / DI access), returns a JSON result.
type RegisteredTool = {
    /// Shared metadata visible to both server and client
    Definition: AIToolDefinition
    /// Tool definition in the format the AI provider expects
    ProviderDef: AIProviderToolDef
    /// Execute the tool: HttpContext -> JSON args -> Async<JSON result>
    Execute: HttpContext -> string -> Async<string>
    /// The record form of `Execute`, for a server-resident
    /// tool that attaches parts to the assistant turn. When `Some`, the
    /// agent loop runs this instead of `Execute` and attaches its parts;
    /// `Execute` is its text alone, kept for every reader of the string
    /// contract. `None` for every string-returning tool. Build it with
    /// `createAnsweringTool`, which derives both from one function; the
    /// loop refuses a client-resident tool that carries one.
    Answer: (HttpContext -> string -> Async<ToolHelpers.ToolAnswer>) option
    /// The typed form of `Execute`, for a built-in tool: the context the turn
    /// read once and the arguments parsed once, answering a `ToolOutcome`.
    /// When `Some`, the agent loop runs this instead of `Execute`; `Execute`
    /// is derived from it for every reader of the string contract (the MCP
    /// host, a consumer). `None` for a tool built with `createTool`.
    ExecuteTyped: (ToolContext -> ToolArgs -> Async<ToolOutcome>) option
}

/// Sanitize a tool name to match AI provider naming constraints.
/// Claude requires ^[a-zA-Z0-9_-]{1,128}$
let private sanitizeToolName (name: string) = name.Replace(".", "_")

/// JSON-escape a string value so it can be embedded inside a
/// double-quoted JSON string literal. Required because `toProviderDef`
/// hand-builds the `InputSchema` JSON via string interpolation; a raw
/// `"` or `\` in any tool's `Name` / `Type` / `Description` would
/// otherwise terminate the string early and produce malformed JSON
/// that the AI provider's `JsonDocument.Parse` rejects at request
/// time. Order matters: backslashes first so they don't double-escape
/// the replacements that follow.
///
/// The rich-schema change moved the implementation to `ToolSchema.jsonEscape` in the
/// tier-shared Core, because the recursive schema renderer that lives
/// there has to escape nested member names and enum values by exactly
/// the same rules. Two copies of an escaper are two escapers that can
/// drift, and a drift here is a malformed request the provider rejects
/// at send time. This stays as the local name every call site below
/// already uses.
let private jsonEscape (s: string) : string = ToolSchema.jsonEscape s

/// Surface gate. Returns true when the tool's `Surface`
/// declaration permits the current request's surface. The agent loop
/// applies this filter when constructing the per-turn tool list passed
/// to the provider, so the model only sees tools that make sense for
/// the user's chat surface.
let isToolVisibleOnSurface (surface: AISurface) (def: AIToolDefinition) : bool =
    match def.Surface, surface with
    | Both, _
    | SidePanelOnly, SidePanel
    | FullPageOnly, FullPage -> true
    | SidePanelOnly, FullPage
    | FullPageOnly, SidePanel -> false

// ─── Per-module RBAC over AI tool dispatch ──────────────
//
// A module tool is an executable the model can reach on the caller's
// behalf. Until this phase the agent loop's per-turn tool list was
// filtered by SURFACE only, and the dispatch site looked a tool up by
// name and ran it — so a user holding no `Read` on a module could still
// have that module's tools invoked, simply by the model deciding to call
// one. That is a permission hole with the module's own RBAC gate sitting
// one layer below, unreached (GP 4: isolation is enforced structurally,
// not by "the module will check").
//
// Three properties the design is built around:
//
//   * **Filtered at LIST time, re-checked at DISPATCH time.** The model
//     never sees an inaccessible tool, so it never plans around one and
//     never has to be told "no" — cleaner than dispatch-time refusal
//     alone, which teaches the model that a tool exists. The dispatch
//     re-check is defence in depth for the forged-name case (a model
//     hallucinating a name it was never shown, or a replayed history).
//
//   * **Empty permission map stays unrestricted (GP 11).** RBAC is
//     opt-in per deployment; `AccessContext.hasPermission` already
//     returns `true` on an empty map, so a deployment that has never
//     configured module permissions is byte-for-byte unchanged.
//
//   * **SDK-reserved tool sources are exempt, because they are not
//     modules.** `_platform.ai.*` enforces RBAC INTERNALLY
//     per requested TARGET module — gating it on its own `SourceModule`
//     would ask whether the caller may read a module called
//     `"_platform.ai"`, which no permission map names, so the whole
//     cross-module family would vanish the moment any deployment
//     configured RBAC. See `isSdkReservedToolSource`.

/// Is this tool's `SourceModule` an SDK-reserved namespace
/// rather than a consumer module?
///
/// Two reserved namespaces, both owned by the SDK and neither ever a key
/// in a deployment's `ModulePermissions`:
///
///   * `_`-prefixed — the SDK's own tool-source convention:
///     `_platform.ai` (36.B cross-module family), `_sdk.FeatureFlags`,
///     `_sdk.ModuleVisibility`, `_algorithms`, `_facts`, `_scheduling`.
///   * `ToolUp.`-prefixed — the SDK package namespace: `ToolUp.Platform`
///     (the narrative tools), `ToolUp.KnowledgeBase`.
///
/// The phase specification named only `_platform.*` and `_sdk.*`; those
/// two prefixes cover four of the SDK's built-in tool families and miss
/// five, and a literal reading would have hidden the narrative, KB,
/// algorithm, fact and scheduling tools from every RBAC-configured
/// deployment. The generalisation is to the namespaces the SDK reserves,
/// which is the property that actually justifies the exemption.
///
/// A consumer module named inside a reserved namespace would inherit the
/// exemption. Module names are compose-time declarations by the
/// deployment author (never user input), and such a name already
/// collides with SDK identifiers — but the exemption is not absolute:
/// `isToolPermittedFor` honours an explicit permission-map entry for a
/// reserved source, so a deployment always retains the ability to gate
/// one deliberately.
let isSdkReservedToolSource (sourceModule: string) : bool =
    not (System.String.IsNullOrWhiteSpace sourceModule)
    && (sourceModule.StartsWith("_", System.StringComparison.Ordinal)
        || sourceModule.StartsWith("ToolUp.", System.StringComparison.Ordinal))

/// May this caller reach a tool sourced from this module?
///
/// The single predicate behind the list filter, the agent-loop dispatch
/// re-check, the `/api/ai/tool-result` completion gate and the
/// `GetAvailableTools` listing, so the four surfaces cannot drift apart.
///
/// Pure — `AccessContext` + `string` in, `bool` out; no framework type,
/// no I/O, no ambient state (six-rule audit: identity by value, nothing
/// to await, nothing retained between calls).
let isToolSourcePermittedFor (access: AccessContext) (sourceModule: string) : bool =
    if
        isSdkReservedToolSource sourceModule
        && (ModulePermissions.tryFind sourceModule access.ModulePermissions).IsNone
    then
        // A reserved source the deployment has not named: not a module,
        // so there is nothing to check here. Its own internal per-target
        // RBAC is the gate.
        true
    else
        AccessContext.hasPermission sourceModule ModulePermission.Read access

/// `isToolSourcePermittedFor` over a tool declaration.
let isToolPermittedFor (access: AccessContext) (def: AIToolDefinition) : bool =
    isToolSourcePermittedFor access def.SourceModule

// ─── The tool policy, and the ONE gate decision ──────────
//
// Two gates governed the tool surface and each was pure, but they were
// two functions: `isToolPermittedFor` at list time and the grant
// grant guard at dispatch, composed by hand at each of four call sites.
// The registry's own comment on `ListAccessible` said why that was
// fragile — "two gates that must agree should share their whole
// decision, not most of it" — and this is that sentence implemented.
// `ToolGate.decide` is the whole decision: RBAC, grant liveness, and
// the effect ceiling, in that order, as ONE pure function over
// `(AccessContext, ToolPolicy, ToolEffectDeclaration)`. The list filter
// calls it; the dispatch re-check calls it; the MCP host calls it; the
// F* model in `proofs/ToolGate.fst` is it, clause for clause, and the
// differential host runs the extraction beside this over every in-tree
// tool.
//
// The ceiling is expressed over CLASSES, not effects: a ceiling that
// could only name exact destinations or exact scopes could never say
// "this deployment permits no egress at all", which is the sentence a
// policy most needs to say. The payloads are the ENVELOPE's business
// (`ToolEffectEnvelope`): which capability, which destination, at the
// moment of use.

/// The classes a policy admits. `UnboundedCeiling` is the pre-793
/// posture — every class admitted, and undeclared tools with them.
type ToolEffectCeiling =
    /// Every effect class is admitted.
    | UnboundedCeiling
    /// Exactly these classes are admitted; a tool declaring any other is
    /// refused at list time and at dispatch.
    | BoundedCeiling of Set<ToolEffectClass>

/// A deployment's policy over the AI tool surface.
type ToolPolicy = {
    /// The classes a human caller's tools may exercise.
    Ceiling: ToolEffectCeiling
    /// Whether a tool that declares nothing is admitted. `true` is the
    /// pre-793 posture; a bounded policy defaults it to `false`, because
    /// an undeclared tool under a ceiling is a tool the ceiling cannot
    /// measure.
    PermitUndeclared: bool
    /// The approval gate, keyed on CLASS: a tool declaring any of
    /// these classes is held for the user's decision before it runs,
    /// whatever the deployment's `IToolApprovalPolicy` says about it by
    /// name.
    RequireApproval: Set<ToolEffectClass>
    /// The external principals — an MCP agent acting on its own
    /// service-account credential — are gated under THIS ceiling rather
    /// than `Ceiling`: default-deny by class, so a bounded policy admits
    /// an external principal to no class it did not name.
    ExternalPrincipalCeiling: ToolEffectCeiling
}

[<RequireQualifiedAccess>]
module ToolPolicy =
    /// The policy a deployment that composes none runs under: every class
    /// admitted, undeclared tools admitted, nothing held for approval by
    /// class, external principals under the same unbounded ceiling. The
    /// pre-793 tool surface, byte for byte (GP 11).
    let unrestricted: ToolPolicy = {
        Ceiling = UnboundedCeiling
        PermitUndeclared = true
        RequireApproval = Set.empty
        ExternalPrincipalCeiling = UnboundedCeiling
    }

    /// A policy admitting exactly `classes`. Undeclared tools are refused,
    /// nothing is held for approval by class, and external principals
    /// are admitted to NO class until `withExternalPrincipalCeiling`
    /// names some.
    let bounded (classes: ToolEffectClass list) : ToolPolicy = {
        Ceiling = BoundedCeiling(Set.ofList classes)
        PermitUndeclared = false
        RequireApproval = Set.empty
        ExternalPrincipalCeiling = BoundedCeiling Set.empty
    }

    /// A policy admitting the three read-only classes and nothing else.
    let readOnly: ToolPolicy = bounded (Set.toList ToolEffectClass.readOnly)

    /// Hold every tool declaring any of `classes` for the user's approval.
    let withApprovalFor (classes: ToolEffectClass list) (policy: ToolPolicy) : ToolPolicy = {
        policy with
            RequireApproval = Set.union policy.RequireApproval (Set.ofList classes)
    }

    /// Admit external principals to exactly `classes`.
    let withExternalPrincipalCeiling (classes: ToolEffectClass list) (policy: ToolPolicy) : ToolPolicy = {
        policy with
            ExternalPrincipalCeiling = BoundedCeiling(Set.ofList classes)
    }

    /// Admit undeclared tools under a bounded policy — the deliberate
    /// opt-back for a deployment migrating its tools one at a time.
    let permittingUndeclared (policy: ToolPolicy) : ToolPolicy = { policy with PermitUndeclared = true }

    /// The policy an EXTERNAL principal is decided under: the same
    /// policy with its external ceiling in force. What the MCP host
    /// passes to `ToolGate.decide`.
    let forExternalPrincipal (policy: ToolPolicy) : ToolPolicy = {
        policy with
            Ceiling = policy.ExternalPrincipalCeiling
    }

/// The gate's decision. One admitting case and four refusing ones, each
/// naming what refused so the dispatch site can audit on the right
/// stream and the model can be told the right thing.
type ToolGateVerdict =
    /// Within RBAC, the grant is live, and the declared effects sit within
    /// the ceiling.
    | ToolAdmitted
    /// The caller holds no `Read` on the tool's source module (Phase
    /// 36.A).
    | ToolRefusedSource of sourceModule: string
    /// The caller's grant on the source module is not live.
    | ToolRefusedGrant of sourceModule: string
    /// The tool declares no effects and the policy does not admit
    /// undeclared tools.
    | ToolRefusedUndeclared
    /// The tool declares effects whose classes the ceiling does not
    /// admit; `exceeding` is every such effect, so the refusal names
    /// them all.
    | ToolRefusedEffects of exceeding: ToolEffect list

[<RequireQualifiedAccess>]
module ToolGate =

    /// The declared effects whose class the ceiling does not admit, in
    /// declaration order. Empty exactly when the declaration sits within
    /// the ceiling.
    let exceeding (ceiling: ToolEffectCeiling) (effects: Set<ToolEffect>) : ToolEffect list =
        match ceiling with
        | UnboundedCeiling -> []
        | BoundedCeiling classes ->
            effects
            |> Set.toList
            |> List.filter (fun e -> not (Set.contains (ToolEffect.classOf e) classes))

    /// **The one decision**, over its inputs as predicates. `sourcePermitted`
    /// is `isToolSourcePermittedFor access`; `isModuleGrantLive` is
    /// `moduleGrantGate ctx`. Pure and total: nothing here reads a
    /// framework type, and this is the function `proofs/ToolGate.fst`
    /// models clause for clause.
    let decideDeclared
        (sourcePermitted: string -> bool)
        (isModuleGrantLive: string -> bool)
        (policy: ToolPolicy)
        (sourceModule: string)
        (effects: ToolEffectDeclaration)
        : ToolGateVerdict =
        if not (sourcePermitted sourceModule) then
            ToolRefusedSource sourceModule
        elif not (isModuleGrantLive sourceModule) then
            ToolRefusedGrant sourceModule
        else
            match effects with
            | UndeclaredEffects ->
                if policy.PermitUndeclared then
                    ToolAdmitted
                else
                    ToolRefusedUndeclared
            | DeclaredEffects declared ->
                match exceeding policy.Ceiling declared with
                | [] -> ToolAdmitted
                | over -> ToolRefusedEffects over

    /// `decideDeclared` over a caller and a tool definition — the form
    /// every call site uses. The definition's `EmitsActions` field is
    /// folded into its declaration first (`AIToolEffects.declaredOf`).
    let decide
        (access: AccessContext)
        (isModuleGrantLive: string -> bool)
        (policy: ToolPolicy)
        (def: AIToolDefinition)
        : ToolGateVerdict =
        decideDeclared
            (isToolSourcePermittedFor access)
            isModuleGrantLive
            policy
            def.SourceModule
            (AIToolEffects.declaredOf def)

    /// Whether a verdict admits the tool.
    let admits (verdict: ToolGateVerdict) : bool =
        match verdict with
        | ToolAdmitted -> true
        | ToolRefusedSource _
        | ToolRefusedGrant _
        | ToolRefusedUndeclared
        | ToolRefusedEffects _ -> false

    /// Approval keyed on class: whether `policy` holds this tool for the
    /// user's approval because of what it declares. An undeclared tool is
    /// never held by class — there is no class to key on — which is one
    /// more reason a bounded policy refuses it.
    let approvalRequired (policy: ToolPolicy) (def: AIToolDefinition) : bool =
        not (
            Set.isEmpty (
                Set.intersect policy.RequireApproval (ToolEffectDeclaration.classes (AIToolEffects.declaredOf def))
            )
        )

    /// The classes of a tool's declaration that the policy holds for
    /// approval — what the approval prompt names.
    let approvalClasses (policy: ToolPolicy) (def: AIToolDefinition) : ToolEffectClass list =
        Set.intersect policy.RequireApproval (ToolEffectDeclaration.classes (AIToolEffects.declaredOf def))
        |> Set.toList

    /// The reason a refusing verdict carries — what the model is told and
    /// what the audit row records. Names the module for the two
    /// authority refusals and every exceeding effect for the ceiling one.
    let describe (toolName: string) (verdict: ToolGateVerdict) : string =
        match verdict with
        | ToolAdmitted -> $"tool '{toolName}' is admitted"
        | ToolRefusedSource sourceModule -> $"requires Read on module '{sourceModule}', which you do not have access to"
        | ToolRefusedGrant sourceModule ->
            $"module '{sourceModule}' requires a live grant under its declared policy; yours is not currently live"
        | ToolRefusedUndeclared ->
            $"tool '{toolName}' declares no effects, and this deployment's tool policy admits only tools whose effects are declared"
        | ToolRefusedEffects over ->
            let named = over |> List.map ToolEffect.describe |> String.concat ", "

            $"tool '{toolName}' declares effects outside this deployment's tool policy ceiling: {named}"

/// The caller's `AccessContext`, read from the per-request
/// items.
///
/// **Why items rather than DI, and why this is load-bearing.** Tool
/// dispatch runs inside the agent loop's *background* `HttpContext`
/// (`AIAssistantHandler.createBackgroundContext`), which carries its own
/// DI scope; the DI factory reads the live request via
/// `IHttpContextAccessor`, which is null/unreliable on that flow. The
/// background context copies the principal `ScopeResolutionMiddleware`
/// stamped (ONE record under `AccessContext.ItemsKey`, never
/// reassembled from separate permission / subject / role stamps) forward,
/// so reading it back is the RBAC-correct path (GP 4), and it works
/// unchanged on a real request context. A context with no stamped
/// principal is served under `AccessContext.unresolved`, which grants
/// nothing. The built-in `_platform.ai.*` tools call it too.
let reconstructAccessContext (ctx: HttpContext) : AccessContext =
    AccessContext.ofItems ctx.Items
    |> Option.defaultWith (fun () -> AccessContext.unresolved "AIToolRegistry")

// ─── The grant / consent gate on the AI path ─────────────
//
// Phases 551 and 552 each closed their own dispatch seam and each
// recorded, in its Outcome, that this one was still open:
// `ListAccessible` and `PlatformAITools` read the principal's `ModulePermissions`
// and nothing else, so a grant that was PENDING the subject's acceptance,
// or whose counterparty consent had been REVOKED, was inert at the
// Remoting seam while its module stayed listed to the model and callable
// by it. The permission entry is present in both cases — that is the
// whole point of a pending grant — so a gate reading only the permission
// map cannot see the difference.
//
// **The mechanism, decided rather than defaulted.** An earlier deviation
// deferred a choice between two shapes and named THIS as the moment to
// revisit it: put the grant records on `AccessContext`, or extend the
// `HttpContext.Items` stamp. The stamp is taken, and the reasoning has
// moved on from 551's:
//
//   * 551's argument still holds — `AccessContext` is a Core record
//     embedded in downstream public surface, so a field would retype its
//     constructor, ripple through roughly twenty construction sites, and
//     redden every baseline that embeds it, for a value one seam reads.
//
//   * But the DECIDING argument is one 551 could not make, because 552
//     had not shipped. Grant liveness is no longer a pure property of the
//     subject. The counterparty arm's verdict is a store read plus a
//     signature check, resolved per request precisely so a revocation
//     bites at the next call (552.D). A `ModuleGrantRecord` on
//     `AccessContext` would therefore be only HALF the answer — and the
//     misleading half: `GrantPolicy.isGrantLive` returns `false` for the
//     counterparty arm by construction, so a consumer reading the field
//     and believing it would deny access that consent had legitimately
//     granted. A field that cannot be right is worse than no field.
//
// So the verdicts ride the request, where they are resolved, and this
// module reads them the same way `reconstructAccessContext` reads
// permissions — with `createBackgroundContext` carrying both stamps
// forward (730.E).

/// A per-module grant-liveness predicate for the acting
/// request. Built ONCE per turn, closed over the stamps the middleware
/// left, and applied at both the list filter and the dispatch re-check.
///
/// `true` means "the caller's authority on this module is live". The
/// decision itself is `GrantConsentStore.dispatchVerdict` — the SAME
/// function the audited Remoting-seam guard uses, so the list the model
/// is offered and the boundary that would refuse it cannot disagree.
///
/// **Costs nothing when nothing is declared (GP 13 / GP 11).** A
/// deployment declaring no `GrantPolicy` registers no
/// `ModuleGrantPolicyRegistry`, so this is one failed `GetService` and a
/// constant `true` — the pre-730 tool list, in the pre-730 order, byte
/// for byte.
///
/// SDK-reserved tool sources (`_platform.*`, `ToolUp.*`) need no special
/// case: they are not modules, so the registry resolves them to
/// `AdminDiscretion`, for which the verdict is unconditionally `Ok`. The
/// reserved-namespace exemption stays exactly where the RBAC re-check put it.
let moduleGrantGate (ctx: HttpContext) : string -> bool =
    match ctx.RequestServices.GetService(typeof<GrantPolicyGuard.ModuleGrantPolicyRegistry>) with
    | :? GrantPolicyGuard.ModuleGrantPolicyRegistry as registry when
        not (GrantPolicyGuard.ModuleGrantPolicyRegistry.isEmpty registry)
        ->
        let grants = GrantPolicyGuard.grantsFromItems ctx.Items
        let verdicts = GrantConsentStore.consentVerdictsFromItems ctx.Items

        fun moduleName ->
            match GrantConsentStore.dispatchVerdict registry grants verdicts moduleName with
            | Ok() -> true
            | Error _ -> false
    | _ -> fun _ -> true

/// A per-module AI-queryability predicate for the acting
/// request: "has this module's author opted its data into the
/// cross-module AI surface at all".
///
/// **A different question from `moduleGrantGate` above, deliberately
/// answered by a different value and composed with it rather than
/// folded into it.** The grant gate asks whether THIS SUBJECT'S grant on
/// the module is live — a per-request, per-subject lifecycle fact. This
/// asks whether the module is on the AI surface for ANYONE — a
/// compose-time declaration with no subject in it. A module can be
/// granted, `Active` and consented and still be deliberately outside the
/// AI surface, and the two must be able to say so separately: the
/// refusals they produce have different remedies (accept the grant vs
/// change the deployment), which is the whole reason
/// `UnqueryableModule` is distinct from `PermissionDenied` at the tool
/// sites.
///
/// **Absence means NOT queryable, which is the opposite default from the
/// gate above and is the point of the phase.** A deployment where no
/// module opted in registers no `ModuleAIExposureRegistry`, so this is
/// one failed `GetService` and a constant `false`: the `_platform.ai.*`
/// family enumerates nothing and dispatches nothing. That is a
/// behaviour change for every deployment that had adopted 36.B — see
/// `docs/migrations/per-module-ai-queryability.md`. It is the
/// safer-by-default half of GP 13 rather than its
/// byte-for-byte half, and the trade is deliberate: a third-party
/// module's data must not become AI-readable as a side effect of
/// installing it.
///
/// SDK-reserved tool sources (`_platform.*`) never reach this — it gates
/// the TARGET module of a cross-module read, not the tool's own
/// `SourceModule`, which is exactly the split the RBAC re-check exemption
/// established.
let moduleAIQueryGate (ctx: HttpContext) : string -> bool =
    match ctx.RequestServices.GetService(typeof<ModuleAIExposureRegistry>) with
    | :? ModuleAIExposureRegistry as registry -> ModuleAIExposureRegistry.isQueryable registry
    | _ -> fun _ -> false

/// The door a tool result passes on its way to a model: the
/// registered `IEgressGate` over `entityNames`, at
/// `EgressBoundary.aiToolResult`. Fields the gate refused are named beside
/// the result, so the model reports the gap instead of planning around it;
/// a result nothing was refused from is the executor's text, byte for byte.
/// No registered gate is a composition with no classification (GP 13).
let gateToolResult (ctx: HttpContext) (toolName: string) (entityNames: string list) (text: string) : Async<string> = async {
    match
        ctx.RequestServices.GetService(typeof<IEgressGate>), ctx.RequestServices.GetService(typeof<IFieldClassifier>)
    with
    | (:? IEgressGate as gate), (:? IFieldClassifier as classifier) ->
        let crossing =
            EgressContext.create EgressBoundary.aiToolResult (reconstructAccessContext ctx).UserId
            |> EgressContext.withDestination toolName

        let! gated = EgressGate.applyToJson classifier gate crossing entityNames text

        if List.isEmpty gated.Withheld then
            return gated.Text
        else
            return
                JsonObject(
                    [
                        KeyValuePair<string, JsonNode>(
                            "withheldFields",
                            JsonArray(
                                gated.Withheld
                                |> List.map (fun f -> JsonValue.Create f :> JsonNode)
                                |> Array.ofList
                            )
                        )
                        KeyValuePair<string, JsonNode>(
                            "withheldReason",
                            JsonValue.Create
                                "This deployment's classification policy keeps these fields from the model. Asking again returns the same; say that they were withheld."
                        )
                        KeyValuePair<string, JsonNode>("result", JsonNode.Parse gated.Text)
                    ]
                )
                    .ToJsonString()
    | _ -> return text
}

/// `gateToolResult` over the entities `moduleName` declared
/// classifications on. A module that declared none costs a dictionary read.
let gateModuleToolResult (ctx: HttpContext) (toolName: string) (moduleName: string) (text: string) : Async<string> =
    match ctx.RequestServices.GetService(typeof<ModuleClassificationRegistry>) with
    | :? ModuleClassificationRegistry as registry ->
        gateToolResult ctx toolName (ModuleClassificationRegistry.entitiesOf moduleName registry) text
    | _ -> async { return text }

/// Put a module tool's result through the door, wherever the
/// tool is called from: the agent loop and the MCP host both run
/// `Execute` / `Answer`. The attached parts go to the user's message, never
/// to the model, so only the text is gated.
let withClassifiedResults (tool: RegisteredTool) : RegisteredTool =
    let name = tool.Definition.Name
    let owner = tool.Definition.SourceModule

    {
        tool with
            Execute =
                fun ctx args -> async {
                    let! text = tool.Execute ctx args
                    return! gateModuleToolResult ctx name owner text
                }
            Answer =
                tool.Answer
                |> Option.map (fun answer ->
                    fun ctx args -> async {
                        let! answered = answer ctx args
                        let! text = gateModuleToolResult ctx name owner answered.Text
                        return { answered with Text = text }
                    })
            ExecuteTyped =
                tool.ExecuteTyped
                |> Option.map (fun execute ->
                    fun context args -> async {
                        match! execute context args with
                        | ToolOutcome.Produced text ->
                            let! gated = gateModuleToolResult context.Request name owner text
                            return ToolOutcome.Produced gated
                        | outcome -> return outcome
                    })
    }

/// The audited dispatch-time twin of `moduleGrantGate`.
///
/// The list filter above is silent by design (nothing was attempted). A
/// tool the model names ANYWAY — because it planned around a stale list,
/// or because a provider ignored the offered set — is an attempt on inert
/// authority, and that is exactly the `UnconsentedGrantRefused` row Phase
/// 551 exists to produce. Emitting it through the shipped guard rather
/// than minting a second event type is deliberate: it is the same refusal
/// at a different call site, and an operator asking "was inert authority
/// reached for" should not have to union two streams to find out.
///
/// Best-effort audit, never blocking, exactly like the seam's: the
/// control is the refusal, not the row.
let guardToolGrant (ctx: HttpContext) (access: AccessContext) (moduleName: string) : bool =
    match ctx.RequestServices.GetService(typeof<GrantPolicyGuard.ModuleGrantPolicyRegistry>) with
    | :? GrantPolicyGuard.ModuleGrantPolicyRegistry as registry when
        not (GrantPolicyGuard.ModuleGrantPolicyRegistry.isEmpty registry)
        ->
        let auditLog = ToolUp.Platform.Config.Background.auditLogOf ctx

        let scopeId = (AIRequest.scopeOf access).ScopeId

        let verdict =
            GrantConsentStore.guardDispatchWithConsent
                registry
                (GrantPolicyGuard.grantsFromItems ctx.Items)
                (GrantConsentStore.consentVerdictsFromItems ctx.Items)
                auditLog
                scopeId
                access.UserId
                moduleName

        Result.isOk verdict
    | _ -> true

/// The machine-readable verdict every unauthorized-tool
/// denial carries on its `AuthorizationDenied` audit row. Stable: the
/// `/dev/auth-denials` rollup and any operator query cut on it.
[<Literal>]
let UnauthorizedToolVerdict = "unauthorized_tool"

/// Record an unauthorized AI-tool invocation attempt.
///
/// The phase specification called for a new `_platform.ai.unauthorized_tool`
/// audit stream. The auth-audit hook landed afterwards and generalised exactly this
/// write side: `IAuthAuditHook` is the one seam every authorization denial
/// on the HTTP surface calls, and `ModulePermissionDenialRequirement` is
/// precisely this denial's class — so the row joins the existing uniform
/// trail (and the `/dev/auth-denials` rollup, and its probing-burst dedup)
/// instead of founding a ninth per-subsystem stream nobody queries. The
/// tool name rides `Reason`; `Verdict` is `unauthorized_tool`.
///
/// **Best-effort, never blocking, never throwing** — same contract as
/// `IAuditLog.Record`. A missing hook (a test bypassing `compose`) is a
/// silent no-op; the refusal itself does not depend on the audit landing.
///
/// PII envelope: the subject id the hook already sanitises, the tool
/// name, and the source module. No arguments, no bodies — a tool's
/// arguments can carry anything the model chose to put in them.
let recordUnauthorizedToolDenial
    (ctx: HttpContext)
    (access: AccessContext)
    (route: string)
    (toolName: string)
    (sourceModule: string)
    : unit =
    try
        match ctx.RequestServices.GetService(typeof<IAuthAuditHook>) with
        | :? IAuthAuditHook as hook ->
            hook.RecordDenial {
                Route = route
                Subject = access.Subject
                Requirement = ModulePermissionDenialRequirement
                Verdict = UnauthorizedToolVerdict
                Reason =
                    $"AI tool '{toolName}' requires Read on module '{sourceModule}', which this caller does not hold."
                ScopeId = access.StorageScope |> Option.map _.ScopeId
                CorrelationId = ToolUp.Remoting.Server.CallContext.correlationId ()
            }
            |> Async.Start
        | _ -> ()
    with _ ->
        ()

// ─── The gate sequence ───────────────────────────────────────────────

/// One tool call at a door, as every gate reads it.
type GateCall = {
    /// The request the call is served in, for the gates' services and stamps.
    Request: HttpContext
    /// The caller.
    Access: AccessContext
    /// The tool called.
    Tool: AIToolDefinition
    /// The arguments as the model wrote them.
    Arguments: string
    /// The module the call reaches: the tool's own source module at the
    /// loop's dispatch, the TARGET module at a reach tool.
    Module: string
}

/// One gate's answer for a call.
type GateCheck = GateCall -> Async<Result<unit, ToolRefusal>>

/// The predicates a door supplies, one per slot of the one order. A door
/// fills the slots that apply to it with its own predicates and the rest
/// with `Gates.pass`; it never chooses the order.
type GateSet = {
    /// g1–g3: `ToolGate.decide` (`Gates.toolGate`).
    ToolGate: GateCheck
    /// g4: the client-resident allowlist.
    Allowlist: GateCheck
    /// g5: the human-in-the-loop approval.
    Approval: GateCheck
    /// g6: the module's AI-queryability opt-in (`Gates.queryability`).
    Queryability: GateCheck
    /// g7: the user's consent to the read.
    Consent: GateCheck
}

/// The one place the order of a tool call's gates is written.
[<RequireQualifiedAccess>]
module Gates =
    /// A slot the door does not run.
    let pass: GateCheck = fun _ -> async.Return(Ok())

    /// The gates in the order they run, by name: the caller's authority
    /// first, then the deployment's policies over the call, then the
    /// module's opt-in, and the user last — an outer refusal never shows a
    /// dialog, and a caller who may not read a module learns nothing about
    /// the deployment's AI configuration.
    let sequence (set: GateSet) : (string * GateCheck) list = [
        "tool-gate", set.ToolGate
        "allowlist", set.Allowlist
        "approval", set.Approval
        "queryability", set.Queryability
        "consent", set.Consent
    ]

    /// Run `set` over `calls` — one read reaching several modules — in the
    /// one order: each gate asks every call before the next gate asks any, so
    /// no module's dialog is shown while another module's outer gate would
    /// still refuse. The first refusal answers, and nothing after it is asked.
    let admitAll (set: GateSet) (calls: GateCall list) : Async<Result<GateCall list, ToolRefusal>> =
        let rec across (check: GateCheck) (pending: GateCall list) = async {
            match pending with
            | [] -> return Ok()
            | call :: rest ->
                match! check call with
                | Ok() -> return! across check rest
                | Error refusal -> return Error refusal
        }

        let rec run (gates: (string * GateCheck) list) = async {
            match gates with
            | [] -> return Ok calls
            | (_, check) :: rest ->
                match! across check calls with
                | Ok() -> return! run rest
                | Error refusal -> return Error refusal
        }

        run (sequence set)

    /// Run `set` over `call` in the one order: the first refusal answers, and
    /// no gate after it is asked.
    let admit (set: GateSet) (call: GateCall) : Async<Result<GateCall, ToolRefusal>> = async {
        match! admitAll set [ call ] with
        | Ok _ -> return Ok call
        | Error refusal -> return Error refusal
    }

    /// The refusal a `ToolGate` verdict is, for `toolName`.
    let refusalOf (toolName: string) (verdict: ToolGateVerdict) : ToolRefusal option =
        match verdict with
        | ToolAdmitted -> None
        | ToolRefusedSource moduleName -> Some(ToolRefusal.Unreadable(toolName, moduleName))
        | ToolRefusedGrant moduleName -> Some(ToolRefusal.GrantNotLive(toolName, moduleName))
        | ToolRefusedUndeclared
        | ToolRefusedEffects _ -> Some(ToolRefusal.OutsideCeiling(toolName, ToolGate.describe toolName verdict))

    /// The first gate: `ToolGate.decide` over the module the call reaches,
    /// under `policy` and the grant predicate `grantLive`. A grant that is
    /// not live is audited on the grant guard's own row.
    let toolGate (grantLive: string -> bool) (policy: ToolPolicy) : GateCheck =
        fun call -> async {
            let verdict =
                ToolGate.decideDeclared
                    (isToolSourcePermittedFor call.Access)
                    grantLive
                    policy
                    call.Module
                    (AIToolEffects.declaredOf call.Tool)

            match refusalOf call.Tool.Name verdict with
            | None -> return Ok()
            | Some(ToolRefusal.GrantNotLive(_, moduleName) as refusal) ->
                guardToolGrant call.Request call.Access moduleName |> ignore
                return Error refusal
            | Some refusal -> return Error refusal
        }

    /// g6: the module has opted into the cross-module AI surface.
    let queryability: GateCheck =
        fun call -> async {
            if moduleAIQueryGate call.Request call.Module then
                return Ok()
            else
                return Error(ToolRefusal.Unqueryable(call.Tool.Name, call.Module))
        }

    /// The POST doors' gate: g1 over the module the SERVER's pending record
    /// names (`moduleName`; `None` for a call parked without one, which is
    /// ungated), checked BEFORE `complete` runs — completing removes the
    /// record, so a check after it would check nothing. Answers the status:
    /// 403 with the call left parked (its own budget owns its lifetime), 200
    /// when `complete` resumed it, 404 when it found nothing to resume.
    let completePending
        (ctx: HttpContext)
        (logger: ILogger)
        (correlation: string)
        (moduleName: string option)
        (complete: AccessContext -> Async<bool>)
        : Async<int> =
        async {
            let access = reconstructAccessContext ctx

            match moduleName with
            | Some m when not (isToolSourcePermittedFor access m) ->
                recordUnauthorizedToolDenial ctx access $"{ctx.Request.Method} {ctx.Request.Path}" correlation m

                logger.Warn
                    $"[{ctx.Request.Path}] decision POST rejected (403): caller lacks Read on module '{m}' for {correlation}"

                return 403
            | _ ->
                let! completed = complete access
                return if completed then 200 else 404
        }

/// Generate an AIProviderToolDef (JSON Schema format) from an AIToolDefinition.
/// Eliminates the need to hand-write both Definition and ProviderDef.
/// Tool names are sanitized to meet provider naming constraints.
///
/// `Name` / `Type` / `Description` are JSON-escaped before
/// interpolation — descriptions routinely contain quoted examples
/// like `e.g. "country"`, which would otherwise terminate the JSON
/// string mid-stream and trip the provider's `JsonDocument.Parse`.
///
/// **rich parameters.** A parameter whose `Type` is a
/// rendered JSON-Schema object (`ToolSchema.isRendered`) contributes
/// that object verbatim, so a nested object, an array of objects or an
/// enum reaches the provider — and the MCP projection, which republishes
/// this same `InputSchema` — intact. Every other parameter takes the
/// branch it always took, emitting the identical bytes (GP 11); the
/// top-level required list is unchanged for both, because a rich
/// parameter is still an ordinary `ToolParameterSchema` carrying
/// `Required`.
let toProviderDef (def: AIToolDefinition) : AIProviderToolDef =
    // A rendered schema is spliced rather than escaped, so a malformed
    // one would make the whole request body invalid JSON — OpenAI's
    // mapper throws mid-send, Gemini's degrades the tool to an empty
    // schema, and the author gets a failure a long way from the cause.
    // The renderer never produces one, so reaching here means a
    // hand-written `Type`: a composition error, refused at compose time
    // beside the result-budget refusal (this function is called from
    // `createTool`) rather than at the first turn that offers the tool.
    let requireWellFormed (p: ToolParameterSchema) =
        try
            use _ = System.Text.Json.JsonDocument.Parse p.Type
            ()
        with ex ->
            failwithf
                "AI tool '%s' declares parameter '%s' with a Type that looks like a rendered JSON schema but is not valid JSON (%s). Build rich parameters with ToolSchema.parameter — it renders and escapes the schema for you — or give Type a bare JSON-Schema type name."
                def.Name
                p.Name
                ex.Message

    let properties =
        def.Parameters
        |> List.map (fun p ->
            if ToolSchema.isRendered p.Type then
                requireWellFormed p
                $"\"{jsonEscape p.Name}\":{p.Type}"
            else
                $"\"{jsonEscape p.Name}\":{{\"type\":\"{jsonEscape p.Type}\",\"description\":\"{jsonEscape p.Description}\"}}")
        |> String.concat ","

    let required =
        def.Parameters
        |> List.filter _.Required
        |> List.map (fun p -> $"\"{jsonEscape p.Name}\"")
        |> String.concat ","

    {
        Name = sanitizeToolName def.Name
        Description = def.Description
        InputSchema = $"{{\"type\":\"object\",\"properties\":{{{properties}}},\"required\":[{required}]}}"
    }

// ─── Per-tool result context budget ──────────────────────
//
// A tool result is serialised straight into model context. Any module
// tool can therefore flood the conversation with an unbounded payload —
// observed in a consumer composition whose analysis tool returns the
// complete subject key list on every call, which at high cardinality is
// 10⁵+ records JSON-encoded into the prompt. The agent-loop dispatch is
// the one choke point every tool result passes through, so the guard
// belongs there.
//
// Three properties the design is deliberately built around:
//
//   * **Visible, never silent.** An over-budget result is replaced by a
//     typed JSON marker naming the tool, the elided size, the ceiling
//     and the steer. It is NOT truncated mid-value: a JSON document cut
//     at character N is invalid JSON that the model will nonetheless try
//     to read, and a *silently* shortened ranking reads as complete.
//     Same reasoning as the population disclosure's `WithheldCount` —
//     an absence has to be reported to be reasoned about.
//
//   * **Distinct from a policy withhold.** The marker's discriminator is
//     `toolResultElided`, never a `withheld*` key. A budget drop and a
//     disclosure-policy withhold must not be confusable: one is "ask me
//     something narrower", the other is "you may not have this". The
//     budget also applies strictly AFTER the tool has returned — every
//     disclosure gate inside the tool has already run — so freed budget
//     can never surface a substitute for something a policy withheld.
//
//   * **Not an error.** The budget applies only to `ToolOutcome.Produced`
//     content, which the agent loop's rails never count as an error. The
//     tool SUCCEEDED; the result was too large to carry. Having
//     it read as an error would spend the loop's two-turn early-stop
//     budget on a situation the model can recover from in one turn by
//     narrowing the query.

/// The SDK-wide default result ceiling, in characters of returned JSON.
///
/// Deliberately generous (GP 11 / GP 13): it is a flood guard, not a
/// tuning knob. 200 000 characters is roughly 50k tokens — an order of
/// magnitude above any well-behaved tool result in this repo and above
/// anything a deployment would want a *single* tool return to occupy,
/// while still well inside a modern frontier context window, so a
/// deployment that trips it was already broken rather than newly
/// constrained.
[<Literal>]
let DefaultToolResultBudgetChars = 200_000

/// Resolution + marker rendering for `AIToolResultBudget`. Pure — the
/// dispatch site in `AIAgentEngine` supplies the telemetry and logging.
module ToolResultBudget =

    /// The effective ceiling in characters, or `None` when this tool's
    /// result is not bounded.
    let limitFor (budget: AIToolResultBudget) : int option =
        match budget with
        | NoResultBudget -> None
        | DefaultResultBudget -> Some DefaultToolResultBudgetChars
        | ResultBudgetChars n -> Some n

    /// The typed replacement payload for an over-budget result. Valid
    /// JSON the model can read and act on: it names the tool, both
    /// sizes, and what to do next.
    let elisionMarker (toolName: string) (resultChars: int) (limitChars: int) : string =
        let steer =
            $"The result from '{toolName}' was {resultChars} characters, over this tool's "
            + $"{limitChars}-character context budget, and was withheld IN FULL rather than "
            + "truncated mid-value — a partial result would read as a complete one. "
            + "Narrow the request (fewer subjects, a smaller limit, a tighter filter), or call "
            + "an aggregate or paginated tool if one is available for this data."

        $"{{\"toolResultElided\":true,\"tool\":\"{jsonEscape toolName}\","
        + $"\"resultChars\":{resultChars},\"budgetChars\":{limitChars},"
        + $"\"reason\":\"over-context-budget\",\"steer\":\"{jsonEscape steer}\"}}"

    /// Apply a tool's budget to its returned JSON. Returns the payload
    /// the model should see, plus `Some elidedChars` when the result was
    /// replaced by the marker (`None` when it passed through).
    ///
    /// Under-budget results are returned **byte-identical** — the same
    /// string instance, no re-encode, no normalisation.
    let apply (toolName: string) (budget: AIToolResultBudget) (result: string) : string * int option =
        if isNull result then
            result, None
        else
            match limitFor budget with
            | None -> result, None
            | Some limit when result.Length <= limit -> result, None
            | Some limit -> elisionMarker toolName result.Length limit, Some result.Length

/// Create a RegisteredTool from an AIToolDefinition and an Execute function.
/// The ProviderDef is auto-generated from the Definition.
///
/// This is the single funnel every `RegisteredTool` passes
/// through, so it is where a nonsensical budget declaration is refused.
/// A non-positive `ResultBudgetChars` is a composition error, not a
/// silent "unbounded" — reading it as `NoResultBudget` would disable
/// exactly the guard the author was reaching for. `createTool` runs at
/// compose time (built-ins at module init, module tools inside
/// `composeAI`), so the failure lands at startup, beside the tool-name
/// collision check, and never mid-turn.
let private registered (def: AIToolDefinition) (execute: HttpContext -> string -> Async<string>) : RegisteredTool =
    match def.ResultBudget with
    | ResultBudgetChars n when n <= 0 ->
        failwithf
            "AI tool '%s' declares ResultBudgetChars %d. A result budget must be positive — use NoResultBudget to declare a tool whose contract is legitimately large, or DefaultResultBudget for the SDK ceiling (%d characters)."
            def.Name
            n
            DefaultToolResultBudgetChars
    | _ -> ()

    {
        Definition = def
        ProviderDef = toProviderDef def
        Execute = execute
        Answer = None
        ExecuteTyped = None
    }

/// Hold a tool that declares its spend to that declaration where the
/// deployment turned enforcement on (`DeclaredSpend.enforce`): each of its
/// executor forms runs inside `DeclaredSpend.within`, so the compute budget
/// refuses a charge to a budget it did not declare. The switch is read from
/// the request's services on each call. A tool that declares no spend is
/// returned unwrapped, and is never held.
let private heldToDeclaredSpend (tool: RegisteredTool) : RegisteredTool =
    let budgets = AIToolEffects.declaredSpend tool.Definition

    if Set.isEmpty budgets then
        tool
    else
        let held (ctx: HttpContext) (body: Async<'T>) : Async<'T> =
            if not (isNull ctx) && DeclaredSpend.enforcedBy ctx.RequestServices then
                DeclaredSpend.within tool.Definition.Name budgets body
            else
                body

        {
            tool with
                Execute = fun ctx args -> held ctx (tool.Execute ctx args)
                Answer =
                    tool.Answer
                    |> Option.map (fun answer -> fun ctx args -> held ctx (answer ctx args))
                ExecuteTyped =
                    tool.ExecuteTyped
                    |> Option.map (fun run -> fun context args -> held context.Request (run context args))
        }

/// Create a RegisteredTool from an AIToolDefinition and an Execute function:
/// `registered`, held to its declared spend where the deployment asks.
let createTool (def: AIToolDefinition) (execute: HttpContext -> string -> Async<string>) : RegisteredTool =
    registered def execute |> heldToDeclaredSpend

/// Create a RegisteredTool whose executor answers the record
/// form: the text the model reads and the parts the assistant message
/// carries. `Execute` is derived from `answer` (its text), so the two
/// cannot disagree. A client-resident definition is refused here, at
/// compose time: its result is the browser's, and a part is the server's
/// judgement of a read the server made.
let createAnsweringTool
    (def: AIToolDefinition)
    (answer: HttpContext -> string -> Async<ToolHelpers.ToolAnswer>)
    : RegisteredTool =
    if def.Location = ClientResident then
        failwithf
            "AI tool '%s' is client-resident and cannot attach parts to the assistant message. Register it with createTool, or declare it ServerResident."
            def.Name

    {
        registered def (fun ctx args -> async {
            let! answered = answer ctx args
            return answered.Text
        }) with
            Answer = Some answer
    }
    |> heldToDeclaredSpend

/// Create a RegisteredTool from a typed executor. The loop runs `execute`
/// directly; `Execute` is derived from it for the string contract: the
/// context read from the request (`ToolContext.ofRequest`), the arguments
/// parsed, a fault raised as `ToolHelpers.ToolFaulted` (the classification
/// every string reader already applies) and a refusal rendered.
let createTypedTool (def: AIToolDefinition) (execute: ToolContext -> ToolArgs -> Async<ToolOutcome>) : RegisteredTool =
    let asString (ctx: HttpContext) (argsJson: string) = async {
        match ToolArgs.parse argsJson with
        | Error detail -> return raise (ToolHelpers.ToolFaulted(ToolFault.InvalidArguments(def.Name, detail)))
        | Ok args ->
            match! execute (ToolContext.ofRequest ctx) args with
            | ToolOutcome.Produced text -> return text
            | ToolOutcome.Faulted fault -> return raise (ToolHelpers.ToolFaulted fault)
            | refused -> return ToolOutcome.toModel refused
    }

    {
        registered def asString with
            ExecuteTyped = Some execute
    }
    |> heldToDeclaredSpend

/// Mutable registry of AI-callable tools, populated at startup.
/// Modules register their tools via compose; the registry is immutable after startup.
///
/// The registry carries the deployment's `ToolPolicy`, so
/// every list built from it and every dispatch re-check against it
/// decides under the same policy without any call site threading it.
/// The parameterless constructor is the pre-793 one, kept as an explicit
/// secondary so its token stays in the public-API baseline (the approval gate's
/// optional-argument rule); it runs under `ToolPolicy.unrestricted`.
type AIToolRegistry(policy: ToolPolicy) =
    let mutable tools: RegisteredTool list = []


    /// Tools that have already logged a budget-elision Warn
    /// on this registry. Instance state rather than a module-level
    /// `mutable` so two composed servers in one process (tests do this)
    /// do not share a suppression set.
    let budgetWarned =
        System.Collections.Concurrent.ConcurrentDictionary<string, bool>()

    new() = AIToolRegistry(ToolPolicy.unrestricted)

    /// The policy this registry lists and dispatches under.
    member _.Policy: ToolPolicy = policy

    /// Register a list of tools (called during server startup)
    member _.RegisterAll(newTools: RegisteredTool list) = tools <- newTools @ tools

    /// Get all registered tools
    member _.GetAll() = tools

    /// Find a tool by name (matches against both Definition.Name and ProviderDef.Name)
    member _.FindByName(name: string) =
        tools
        |> List.tryFind (fun t -> t.Definition.Name = name || t.ProviderDef.Name = name)

    /// The tools this caller may reach, filtered by
    /// per-module `Read` permission on each tool's `SourceModule`.
    ///
    /// This is the list-time half of the gate: the agent loop builds its
    /// per-turn provider tool list from here, so an inaccessible tool is
    /// never described to the model at all. `GetAll` is left untouched —
    /// it remains the unfiltered registry view compose-time validators
    /// and diagnostics need.
    ///
    /// An unrestricted context (empty `ModulePermissions`) returns the
    /// same list `GetAll` does, in the same order (GP 11).
    ///
    /// **this arity is the ungated one and is preserved
    /// exactly.** It admits every tool the RBAC filter admits, taking no
    /// view on grant policy, which is precisely its pre-730 behaviour.
    /// Kept rather than widened with an optional parameter, because an
    /// optional argument folds into ONE method and would delete this
    /// token from the public-API baseline — a genuine break under the
    /// documented approval-gate rule (the same reasoning that gave the consent store's
    /// decorator two explicit constructors). Every SDK call site moves to
    /// the two-argument overload below; a consumer calling this one keeps
    /// what it had.
    member this.ListAccessible(access: AccessContext) : RegisteredTool list =
        this.ListAccessible(access, (fun _ -> true))

    /// The tools this caller may reach, filtered by BOTH the
    /// the RBAC re-check per-module `Read` permission and `isModuleGrantLive`,
    /// the grant / consent gate.
    ///
    /// The second filter is what closes the gap Phases 551 and 552 each
    /// recorded: a permission entry is PRESENT for a grant awaiting the
    /// subject's acceptance, and present for one whose counterparty
    /// consent was revoked, so the RBAC filter alone admits both. Build
    /// the predicate with `moduleGrantGate` — it reads the request's own
    /// stamps and shares its decision with the seam that would refuse the
    /// call.
    ///
    /// Order of filters is not observable (both are pure predicates over
    /// the same list) but is written permission-first deliberately: a tool
    /// the caller cannot read at all should not reach a grant lookup.
    ///
    /// There is deliberately NO reserved-namespace short-circuit here,
    /// although `isToolSourcePermittedFor` has one. It would be redundant
    /// — a reserved source is not a module, so the policy registry
    /// resolves it to `AdminDiscretion` and the verdict is unconditionally
    /// live — and, worse, it would make this filter and the dispatch-time
    /// `guardToolGrant` structurally different. Two gates that must agree
    /// should share their whole decision, not most of it.
    ///
    /// **the filter IS `ToolGate.decide`.** The two predicates
    /// this overload used to compose by hand are the first two clauses of
    /// that decision; the effect ceiling is its third. The dispatch
    /// re-check in the agent loop and the MCP host's `visibleTools` call
    /// the same function, so the list the model is offered, the boundary
    /// that would refuse a forged name, and the proved model in
    /// `proofs/ToolGate.fst` cannot disagree.
    member _.ListAccessible(access: AccessContext, isModuleGrantLive: string -> bool) : RegisteredTool list =
        tools
        |> List.filter (fun t -> ToolGate.admits (ToolGate.decide access isModuleGrantLive policy t.Definition))

    /// Claim the one budget-elision Warn allowed for this
    /// tool. Returns `true` exactly once per tool name per registry;
    /// every later elision by the same tool emits the telemetry counter
    /// but stays out of the log.
    ///
    /// The signal an operator needs is "this tool needs an aggregate
    /// shape", which is a property of the TOOL and does not become truer
    /// by being logged on every turn. A model that keeps calling an
    /// oversized tool would otherwise fill the operator log with the one
    /// line that mattered the first time — and the counter, which is
    /// where per-occurrence volume belongs, still records every one.
    member _.TryClaimBudgetWarning(toolName: string) : bool = budgetWarned.TryAdd(toolName, true)