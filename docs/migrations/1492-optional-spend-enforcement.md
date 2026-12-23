# Phase 1492 — a tool can be held to the spend it declares, and both halves are optional

> **Valid as of SDK 0.47.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Ships in:** ToolUp.Platform.Core, ToolUp.Platform.Server, ToolUp.AI.Server and ToolUp.Facts.Server, the next
release after 0.47.0. Additive on the public surface: no member is removed, renamed or retyped, no record gains a
field and no union gains a case.

**Affected:** nobody, unless a deployment turns enforcement on.

## What changes

A tool may declare the budgets it spends as `Spend <budget>` effects on `AIToolDefinition.Effects`.
`forecast_with_model` declares `Spend ComputeBudget.Domain` (`"compute-budget"`). Both halves of holding a tool to
that declaration are optional:

- **Declaring stays the tool author's choice.** Nothing requires a metered tool to declare a spend, at registration
  or at boot. A tool that declares no spend, whether it declares other effects or nothing at all, is never held.
- **Enforcing is the deployment's choice, and it is off by default.** With it off, nothing is held and every charge
  is decided exactly as before this phase.

## How to turn it on

Register it with the server's services:

```text
app |> ServerApp.addServiceConfig DeclaredSpend.enforce
```

`DeclaredSpend.enforce` is in `ToolUp.Platform.Infra`. It is read from the request's services each time a
spend-declaring tool runs.

## What it refuses

With it on, every tool registered through `createTool`, `createAnsweringTool` or `createTypedTool` that declares at
least one spend runs held to the budgets it declared. When the tool charges the compute budget and did not declare
`"compute-budget"`, `ComputeBudgetGuard.Admit` refuses the charge before it reads usage or reserves anything:

- the answer is a `BudgetDenial` whose `Dimension` is `"declared-spend"` (`DeclaredSpend.Dimension`), with nothing
  spent and nothing reserved, refused even where the scope's budget is unrestricted;
- it is recorded on the same `ComputeBudgetDenied` audit row a ceiling refusal is, and logged naming the tool;
- `ComputeBudgetGuard.describe` (which `ComputeBudgetGuard.toComputeError` and `forecast_with_model` use) states it
  naming the tool, the budget it charged and the budgets it declared;
- a submission through `BudgetedComputeDispatcher` is never handed to the backend.

A tool that declares the compute budget is admitted as before, and the scope's ceilings then decide its charge as
they always did.

## What it does not cover

The compute budget is the one charge point that reads the hold. The AI token and AI spend budgets are charged per
model call by the agent loop, not by a tool body, and the declassification budget is charged by the fact disclosure
gate, which no tool's hold reaches. A tool registered by hand as a `RegisteredTool` record, rather than through the
three constructors above, is not held.

## What to change

Nothing. A deployment that wants the hold registers `DeclaredSpend.enforce`, and should check first that every tool
it composes that charges the compute budget either declares `Spend ComputeBudget.Domain` or declares no spend.

New surface: `DeclaredSpend` (`Dimension`, `enforce`, `enforcedBy`, `current`, `within`, `refusing`, `describe`),
`ComputeBudgetGuard.describe` and `AIToolEffects.declaredSpend`.
