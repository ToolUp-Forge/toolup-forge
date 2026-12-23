# Phase 6j.B — Tier-3 fast-path triage (consumer migration)

> **Valid as of SDK 0.20.1.** This page records the release it shipped in; it is not rewritten as the API moves.

**What changes.** Three things, and only the first is breaking.

1. `AIProviderCapabilities` gains two fields — `SupportsTriage: bool` and `TriageModelId: string option`. **Every construction site of that record must add them.** In-tree providers and test doubles are updated by this phase; an out-of-tree `IAIProvider` implementation that builds a capabilities record will stop compiling until it does the same.
2. A new opt-in seam, `IAIFieldRegistry` (`ToolUp.AI.Core`), through which the active module surface's settable fields reach the server.
3. A new opt-in composition helper, `AIServerApp.withFastPathTriage`, which turns the tier on.

**Nothing changes for a deployment that does not opt in.** No triage call, no event row, no metric emission; the agent loop reaches the provider exactly as it did before (GP 11 / GP 13). The only required action is the record widening in (1).

## What the tier does

An instruction that the client-side pattern tier missed — "set country to UK" — otherwise costs a full agent turn: 5–15 s and a frontier model's tokens. Tier 3 spends one cheap, tool-free, schema-constrained call (~500 ms) deciding whether the instruction maps onto exactly one *declared* field. On a hit it publishes a `Notification.ModuleAction(moduleId, "_ui.set-field", payloadJson)` — the existing action path, no new wire shape — appends a synthetic assistant recap so the next turn's history has no gap, and skips the loop. On anything else it falls through and the loop runs as usual.

**Fall-through is never an error to the user.** Unparseable output, an undeclared field id, confidence under the floor, a provider failure, a timeout: all resolve to "run the full agent loop", which is what would have happened anyway.

## Required: widen your capabilities record

```diff
 let capabilities: AIProviderCapabilities = {
     Streaming = true
     ToolUse = true
     Vision = false
     SupportsPromptCaching = false
+    SupportsTriage = false
+    TriageModelId = None
     ProviderName = "myvendor"
     Model = model
 }
```

`SupportsTriage = false` is the correct default and the value `AIProviderCapabilities.unknown` carries: the triage resolver treats it as a hard gate and never calls a provider that has not opted in.

Declare `true` only if your provider serves a small structured-output request cheaply and reliably. `TriageModelId` names the cheaper model your provider family would use for it — it is a **declaration a composition root reads**, not a dispatch instruction: `IAIProvider` has no per-call model override, so the resolver cannot re-point your provider at that id by itself.

## Optional: turn the tier on

Two pieces are needed, and both are yours to supply, because forge deliberately models neither the UI declaration surface nor the model routing:

```fsharp skip=fragment
// 1. Implement the seam over whatever your client-resident UI tier declares.
type MyFieldRegistry() =
    interface IAIFieldRegistry with
        member _.Describe(moduleId, page) = async {
            // Project your own declarations into the SDK's shape. Return
            // `None` for a surface you know nothing about — triage then
            // does not run for that turn.
            return None
        }

// 2. Compose. `withTriageProvider` is where a cheap model goes: read the
//    primary provider's `Capabilities.TriageModelId`, build a second
//    instance at that model, and pass it. Omit it and triage runs on the
//    turn's own provider — correct, but paying the frontier price for the
//    decision.
app
|> AIServerApp.withFastPathTriage (
    FastPathTriageConfig.create (MyFieldRegistry() :> IAIFieldRegistry)
    |> FastPathTriageConfig.withTriageProvider cheapProvider)
```

`FastPathTriageConfig` also carries `ConfidenceFloor` (default 0.85), `MaxInstructionChars` (240) and `TimeoutMs` (3000). The floor is high on purpose: a wrong hit changes the user's screen incorrectly *and* hides their request from the agent that could have handled it properly, whereas a wrong miss costs one cheap call.

## What you should measure before opting in

Triage trades a small per-instruction token cost for latency, and whether that trade pays depends on a number the SDK cannot compute for you: the share of your instruction traffic the declarative pattern tier already catches. `/dev/ai-fastpath` reports the answer for both tiers on one page — `TriageAttempts`, `TriageHits`, `TriageHitRate`, `TriageMeanLatencyMs`, and a per-outcome breakdown.

Read the breakdown, not just the hit rate. A healthy tier's misses are mostly `needs-full-agent` — triage correctly declining. A pile of `unparseable` or `unknown-field` means triage is failing rather than declining, and is costing a call per instruction to do it.

The same observations ride `IMetricsSink` as `toolup.ai.triage.attempts`, `toolup.ai.triage.outcomes` (tagged `outcome`) and `toolup.ai.triage.duration.ms`; the series are registered by `AIServerApp.create` whether or not you opt in, so turning the tier on mid-life needs no metrics re-wiring.

## Read-path triage stance (Phase 666)

**Reads are out of tier scope by design — this tier never grows a read path.** Tier 3 answers exactly one question: does this instruction map onto declared fields to *set* (or, since Phase 664, one declared navigation target)? An instruction that instead asks about the surface — "what is the country filter set to?", "why did revenue drop", "explain the period column" — needs live module state and real reasoning, which is precisely the `inspect_active_module` class of risk the fast-path ladder is designed to keep away from a one-shot structured call (see "The three properties that make this safe" at the top of `FastPathTriageResolver.fs`). `isEligibleInstruction` refuses these before any model call, at zero cost, and this phase does not change that: it marks the refusal, it does not extend triage to cover it.

The tier ladder already has two places that serve a read, and Tier 3 is deliberately neither:

- **Tier 1** — the client-side declarative pattern tier — can serve a read if a module author declares an explicit read-shaped instruction pattern for it (the same `InstructionPatterns` mechanism a set-field declaration uses).
- **Tier 4** — the full agent loop — serves every read that Tier 1 does not declare, with the reasoning and live-state access the question actually needs.

So a read-shaped instruction that reaches Tier 3 always falls through to Tier 4 (or was already served by Tier 1 before Tier 3 ever saw it); it is never a Tier-3 defect for that instruction not to resolve.

**Naming the refusal, without widening the attempt denominator.** `isEligibleInstruction` stays a bare bool — Phase 663's `ToolUp.TriageCalibration` tool and every other caller depend on that exact signature. A new sibling, `ineligibilityReason (maxChars: int) (instruction: string) : string option`, mirrors its checks in the same order and returns the reason a refusal fired: `IneligibleEmpty` ("empty"), `IneligibleTooLong` ("too-long"), or `IneligibleReadShaped` ("read-shaped") — one token for both question-mark and question-opener shapes, because a caller reading it has no use for which of the two surface signals fired. `None` means eligible, exactly when `isEligibleInstruction` returns `true`.

This reason is a **local, pure classification** — it is not written to the `_platform.ai.fastpath` event stream and does not add a row to `TriageAttempts` or any outcome breakdown. That is deliberate, not an oversight: "Nothing is emitted and no attempt row is written [for an ineligible instruction] — a turn that was never a triage candidate must not appear in the tier's denominator" is a standing invariant of this resolver (see `tryTriage`'s doc comment), and a pre-filter refusal is chosen *before* triage would have started, so counting it as an "attempt" would understate the tier's real hit rate. The sibling exists so a caller with its own reason to classify a refusal — today, the calibration tool's `eligibilityReason`, which currently re-derives the same answer by elimination over a private copy of the pre-filter's rules — can read the resolver's own verdict directly instead of maintaining a second, driftable copy of it. Wiring that caller over to it is a separate change; this phase only makes the token available.

## Verdict-grammar extensions (Phase 664)

Two verdicts join `set_field` and `needs_full_agent`, because a measured share of the paraphrase stratum resolves to a shape the single-field grammar cannot express:

- **`set_fields`** — an ordered list of two or more field sets (`"fields":[{"fieldId":…,"value":…},…]`). It is **all-or-nothing**: the list is refused whole if any clause is malformed, names a field twice, names an undeclared field, or clears a non-optional one — the full agent loop then hears the whole instruction. There is no partial application from triage; partial resolvability stays a Tier-1 sequencer capability. A resolved list publishes one `_ui.set-field` ModuleAction per clause, in order, and one synthetic recap naming every step.
- **`navigate`** — one target (`"target":…`). It is offered to the model, and honoured, **only on a surface that declares navigation**: an `AIFieldDescriptor` with the reserved id `_navigation` (`FastPathTriageResolver.NavigationFieldId`, the same token the Tier-1 beacon records for a navigation). Its `Description` says what navigating means there, its `InstructionPatterns` are the phrasings, and its `ValueAliases` map spoken names to the canonical targets. A resolved navigation publishes `Notification.ModuleAction(moduleId, "_ui.navigate", {"target":…,"source":"triage"})` to the active module. **Declaring `_navigation` is your statement that the module's `ActionDecoder` handles `_ui.navigate`** — a surface that declares no navigation never receives one, and the resolver never treats `_navigation` as a settable field.

A verdict carrying another verdict's members (a `set_field` with a `fields` list, say) is refused as `unparseable`. Every attempt row now carries `VerdictShape` (`single` / `multi` / `navigate`, or `""` when no action verdict parsed), so the gain and the whole-verdict refusals are attributable per shape; a pre-664 row reads back as `single` on a hit.

**Compile impact.** `TriageModelDecision` gained `Target` and `Fields`, `TriageEventPayload` gained `VerdictShape`, and `TriagePlan` gained `TriageSetFields` / `TriageNavigate`: code that builds either record as a full literal must add the fields, and an exhaustive `match` over `TriagePlan` must add the cases. Nothing changes at runtime for a deployment that has not composed the tier.

## Verification

- Your provider (or double) compiles against the widened record.
- Without `withFastPathTriage`, a chat turn hits the provider exactly once, as before.
- With it, an instruction naming a declared field resolves without a `SendMessage` call, and `/dev/ai-fastpath` shows one attempt with outcome `hit`.

## Rollback

Remove the `withFastPathTriage` call. The record widening stays — it is a compile-time contract change, not a behavioural one, and `SupportsTriage = false` restores the pre-6j.B path exactly.
