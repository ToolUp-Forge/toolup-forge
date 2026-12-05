// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.InProcess.ComputeBudgetTests

open System
open System.IO
open Expecto
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open ToolUp.Platform
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.Infra.DataObjectStore
open ToolUp.Platform.Infra.Tracing
open ToolUp.Platform.Usage
open ToolUp.InterPlatform
open ToolUp.ModelProviders.Reference
open ToolUp.Platform.Tests.Contracts.InMemoryBlobStorage
open ToolUp.Platform.Infra
open ToolUp.Platform.Config
open ToolUp.Platform.Jobs
open ToolUp.Platform.Audit
open ToolUp.Platform.Compose
open ToolUp.Platform.Testing

// ─── Compute-budget governance ───────────────────────────────
//
// The claims, and the shape each is asserted in. Throughout, the assertion
// is on **what the inner substrate was handed** rather than on what the
// decorator returned: a returned refusal is equally consistent with a
// decorator that submitted anyway and then refused, and that is the
// failure being excluded.
//
//   1. **A concurrency cap refuses the (N+1)th in-flight run**, and the
//      backend never sees it. Paired with the control that makes the
//      assertion mean something — the same fixture with the cap raised by
//      one admits the same submission.
//
//   2. **Settling a terminal outcome frees the slot.** Otherwise claim 1
//      is indistinguishable from "the second submission always fails".
//
//   3. **An allowance is exhausted and then RESETS at the period
//      boundary**, on an injected clock rather than by waiting for
//      midnight. The reset is the interesting half: the period key is part
//      of the storage key, so this proves there is nothing to reset rather
//      than that a reset ran.
//
//   4. **Per-class differential policy** — the phase's headline: the
//      identical submission is refused as `AgentInitiated` and admitted as
//      `Human`, under one budget, in one fixture, with only the declared
//      class changed.
//
//   5. **Audit emission** — a denial records `ComputeBudgetDenied` with
//      the typed denial verbatim; an admitted submission that crosses the
//      warning threshold records `ComputeBudgetWarning` exactly ONCE
//      across repeated crossings.
//
//   6. **Transparency under budget** — an under-budget deployment gets the
//      inner dispatcher's behaviour unchanged, including the handle it
//      minted and a passthrough `Cancel`.
//
//   7. **The federated-peer path is budgeted.** The one that motivated the
//      second enforcement point: a peer fit submission never touches
//      `IExternalComputeDispatcher.Submit`, so a test that only exercised
//      the decorator would report full coverage of a control an agent
//      arriving over the federation seam walks straight past. Asserted at
//      the real join — `ModelExecutionPeerContract.ofWireSubmission` into
//      the handler-backed `ModelExecutionApi`, which is exactly what the
//      peer contract's `runOperation` calls.
//
//   8. **Metering** — a settled run emits one `compute.units` usage record
//      (the integration), and the quantity is what the run
//      actually cost rather than what admission reserved.

// ── doubles ──────────────────────────────────────────────────────────────

let private silentChannel =
    { new INotificationChannel with
        member _.Publish(_, _) = async { return () }
        member _.Subscribe(_, _) = async { return Guid.NewGuid() }
        member _.Unsubscribe(_) = async { return () }
    }

let private kinds (audit: TestAuditLog) =
    audit.Events |> List.map AuditEvent.eventTypeName

let private countOf (name: string) (audit: TestAuditLog) =
    kinds audit |> List.filter ((=) name) |> List.length

/// The audit rows as `(stream key, event)` pairs, the shape these
/// assertions read.
let private rowsOf (audit: TestAuditLog) =
    audit.Records |> List.map (fun r -> r.StreamKey, r.Event)

/// A dispatcher that records every spec it was handed and mints a handle.
/// The submission COUNT is the load-bearing observation in most of these
/// tests — a refusal that still reached the backend is the bug.
type private RecordingDispatcher() =
    let submitted = ResizeArray<string * ExternalWorkSpec>()

    member _.Submitted = List.ofSeq submitted
    member _.SubmitCount = submitted.Count

    interface IExternalComputeDispatcher with
        member _.Capabilities = BackendCapabilities.none
        member _.Backend = "recording"

        member _.Submit(scopeId, spec) = async {
            submitted.Add((scopeId, spec))

            return
                Ok {
                    HandleId = Guid.NewGuid()
                    Backend = "recording"
                    ScopeId = scopeId
                    NativeRef = $"native-{submitted.Count}"
                    SubmittedAt = DateTime.UtcNow
                }
        }

        member _.Poll _ = async { return ExternalOutcome.Succeeded "result-ref" }
        member _.Cancel _ = async { return () }

/// A dispatcher whose `Poll` outcome the test controls, so a terminal
/// outcome can be produced on demand (claim 2).
type private ControllablePoll(outcome: unit -> ExternalOutcome) =
    let submitted = ResizeArray<ExternalWorkSpec>()
    let cancelled = ResizeArray<Guid>()

    member _.SubmitCount = submitted.Count
    member _.Cancelled = List.ofSeq cancelled

    interface IExternalComputeDispatcher with
        member _.Capabilities = BackendCapabilities.none
        member _.Backend = "controllable"

        member _.Submit(scopeId, spec) = async {
            submitted.Add spec

            return
                Ok {
                    HandleId = Guid.NewGuid()
                    Backend = "controllable"
                    ScopeId = scopeId
                    NativeRef = "native"
                    SubmittedAt = DateTime.UtcNow
                }
        }

        member _.Poll _ = async { return outcome () }
        member _.Cancel handle = async { cancelled.Add handle.HandleId }

/// A mutable clock, so period boundaries and elapsed wall-clock are
/// decided by the test rather than by how long it took to run.
type private TestClock(start: DateTime) =
    let mutable current = start
    member _.Now = current
    member _.Advance(span: TimeSpan) = current <- current + span
    member _.Set(value: DateTime) = current <- value
    member this.Fn: unit -> DateTime = fun () -> this.Now

// ── fixtures ─────────────────────────────────────────────────────────────

let private scope = "team-alpha"

let private spec (kind: string) (submitter: SubmitterClass) =
    ExternalWorkSpec.create kind """{"opaque":"payload"}"""
    |> ExternalWorkSpec.withSubmitterClass submitter

/// A budget store pre-loaded with `budget` for `scope`.
let private storeWith (budget: ComputeBudget) (clock: TestClock) =
    let store = InMemoryComputeBudgetStore(clock = clock.Fn) :> IComputeBudgetStore
    store.SetBudget(scope, budget) |> Async.RunSynchronously |> ignore
    store

let private guardWith (store: IComputeBudgetStore) (audit: TestAuditLog) (clock: TestClock) =
    ComputeBudgetGuard(store, audit = (audit :> IAuditLog), clock = clock.Fn)

// ── the pure policy, exhausted without infrastructure ────────────────────

let private policyTests =
    testList "Phase 451 — the admission policy is a total function" [

        test "an unrestricted budget admits everything, whatever the class" {
            for submitter in SubmitterClass.all do
                let usage = BudgetUsage.empty ComputeBudget.Domain scope "2026-08"

                let verdict =
                    ComputeBudgetPolicy.admit scope submitter ComputeBudgetLimits.unrestricted usage None 1_000_000M

                Expect.isOk verdict $"{SubmitterClass.label submitter} is unconstrained"
        }

        test "zero is unrestricted on every numeric dimension" {
            Expect.isTrue
                (ComputeBudgetLimits.isUnrestricted ComputeBudgetLimits.unrestricted)
                "the identity limits constrain nothing"

            Expect.isTrue
                (ComputeBudgetLimits.isUnrestricted {
                    MaxConcurrent = 0
                    MaxRunDuration = None
                    PeriodAllowance = 0M
                })
                "an explicitly-zeroed limits record is the same thing"
        }

        test "the first ceiling hit is the one reported, in check order" {
            // Both concurrency AND allowance are breached; concurrency is
            // checked first, so that is what the caller is told. Reporting
            // the other would send an operator to raise the wrong number.
            let limits = {
                MaxConcurrent = 1
                MaxRunDuration = None
                PeriodAllowance = 1M
            }

            let usage = {
                BudgetUsage.empty ComputeBudget.Domain scope "2026-08" with
                    InFlight = 5
                    Spent = 99M
            }

            match ComputeBudgetPolicy.admit scope SubmitterClass.Human limits usage None 1M with
            | Error d ->
                Expect.equal
                    d.Dimension
                    (ComputeBudgetDimension.label ComputeBudgetDimension.Concurrency)
                    "concurrency is checked before allowance"

                Expect.equal d.Quota 1M "the quota is the concurrency ceiling"
                Expect.equal d.Spent 5M "spent is the live in-flight count"
            | Ok() -> failtest "expected a denial"
        }

        test "a declared duration over the cap is refused; one under it passes" {
            let limits = ComputeBudgetLimits.runDuration (TimeSpan.FromMinutes 10.0)
            let usage = BudgetUsage.empty ComputeBudget.Domain scope "perpetual"

            let over =
                ComputeBudgetPolicy.admit scope SubmitterClass.Human limits usage (Some(TimeSpan.FromMinutes 11.0)) 1M

            let under =
                ComputeBudgetPolicy.admit scope SubmitterClass.Human limits usage (Some(TimeSpan.FromMinutes 9.0)) 1M

            Expect.isError over "an over-long declaration is refused"
            Expect.isOk under "a declaration inside the cap passes"

            match over with
            | Error d ->
                Expect.equal
                    d.Dimension
                    (ComputeBudgetDimension.label ComputeBudgetDimension.RunDuration)
                    "the run-duration dimension is named"

                Expect.equal d.Quota 600M "the quota is the cap in whole seconds"
            | Ok() -> failtest "expected a denial"
        }

        test "an UNDECLARED duration is clamped to the cap, not admitted unbounded" {
            // The half that makes MaxRunDuration worth having: a cap that
            // only refused over-long declarations would bind exactly the
            // callers who were already honest.
            let limits = ComputeBudgetLimits.runDuration (TimeSpan.FromMinutes 10.0)

            Expect.equal
                (ComputeBudgetPolicy.effectiveDuration limits None)
                (Some(TimeSpan.FromMinutes 10.0))
                "no declaration is clamped to the cap"

            Expect.equal
                (ComputeBudgetPolicy.effectiveDuration limits (Some(TimeSpan.FromMinutes 3.0)))
                (Some(TimeSpan.FromMinutes 3.0))
                "a shorter declaration is left alone"

            Expect.equal
                (ComputeBudgetPolicy.effectiveDuration ComputeBudgetLimits.unrestricted None)
                None
                "no cap leaves an undeclared duration undeclared"
        }

        test "a class override REPLACES the default rather than merging into it" {
            let budget =
                ComputeBudget.create BudgetPeriod.Monthly (ComputeBudgetLimits.concurrency 10)
                |> ComputeBudget.withClassLimits SubmitterClass.AgentInitiated (ComputeBudgetLimits.allowance 5M)

            let agent = ComputeBudget.limitsFor SubmitterClass.AgentInitiated budget

            Expect.equal agent.MaxConcurrent 0 "the agent override does NOT inherit the default concurrency"
            Expect.equal agent.PeriodAllowance 5M "it is governed entirely by its own entry"

            let human = ComputeBudget.limitsFor SubmitterClass.Human budget
            Expect.equal human.MaxConcurrent 10 "a class with no override uses the default"
        }

        test "period keys are UTC and roll at the documented boundary" {
            let lateUtc = DateTime(2026, 8, 5, 23, 30, 0, DateTimeKind.Utc)
            let nextUtc = DateTime(2026, 8, 6, 0, 30, 0, DateTimeKind.Utc)

            Expect.equal (BudgetPeriod.key BudgetPeriod.Daily lateUtc) "2026-08-05" "daily key"
            Expect.equal (BudgetPeriod.key BudgetPeriod.Daily nextUtc) "2026-08-06" "daily key rolls"
            Expect.equal (BudgetPeriod.key BudgetPeriod.Monthly lateUtc) "2026-08" "monthly key"

            Expect.equal (BudgetPeriod.key BudgetPeriod.Perpetual nextUtc) "perpetual" "a perpetual budget never rolls"
        }

        test "an unknown or absent submitter-class label reads as Human, not as agent" {
            // The conservative direction, and it is not the obvious one —
            // see `SubmitterClass.ofLabelOrHuman`. Defaulting legacy
            // traffic to the harshest class would refuse work that has
            // always been allowed, at upgrade time.
            Expect.equal (SubmitterClass.ofLabelOrHuman "agent") SubmitterClass.AgentInitiated "a known label parses"

            Expect.equal
                (SubmitterClass.ofLabelOrHuman "AGENT")
                SubmitterClass.AgentInitiated
                "parsing is case-tolerant"

            Expect.equal (SubmitterClass.ofLabelOrHuman "wat") SubmitterClass.Human "an unknown label is Human"
            Expect.equal (SubmitterClass.ofLabelOrHuman null) SubmitterClass.Human "a null label is Human"
            Expect.equal (SubmitterClass.parse "wat") None "…but `parse` still reports it as unknown"
        }
    ]

// ── the dispatcher decorator ─────────────────────────────────────────────

let private dispatcherTests =
    testList "Phase 451 — BudgetedComputeDispatcher" [

        testCaseAsync
            "a concurrency cap refuses the (N+1)th run, and the backend never sees it"
            (async {
                let clock = TestClock(DateTime(2026, 8, 5, 12, 0, 0, DateTimeKind.Utc))
                let audit = TestAuditLog()

                let store =
                    storeWith (ComputeBudget.create BudgetPeriod.Monthly (ComputeBudgetLimits.concurrency 2)) clock

                let backend = ControllablePoll(fun () -> ExternalOutcome.Pending)

                let budgeted =
                    BudgetedComputeDispatcher(backend, guardWith store audit clock) :> IExternalComputeDispatcher

                let! first = budgeted.Submit(scope, spec "fit" SubmitterClass.Human)
                let! second = budgeted.Submit(scope, spec "fit" SubmitterClass.Human)
                let! third = budgeted.Submit(scope, spec "fit" SubmitterClass.Human)

                Expect.isOk first "the first run is admitted"
                Expect.isOk second "the second run fills the cap"
                Expect.isError third "the third is refused"

                // The load-bearing assertion: the refusal did not reach
                // the backend, so no payload left this process.
                Expect.equal backend.SubmitCount 2 "the backend saw exactly the admitted submissions"

                match third with
                | Error e -> Expect.isFalse e.Retriable "a budget refusal is terminal, never retriable"
                | Ok _ -> failtest "expected a refusal"
            })

        testCaseAsync
            "CONTROL — the same fixture with the cap raised by one admits the third"
            (async {
                // Without this, the test above is equally consistent with
                // "the third submission always fails".
                let clock = TestClock(DateTime(2026, 8, 5, 12, 0, 0, DateTimeKind.Utc))
                let audit = TestAuditLog()

                let store =
                    storeWith (ComputeBudget.create BudgetPeriod.Monthly (ComputeBudgetLimits.concurrency 3)) clock

                let backend = ControllablePoll(fun () -> ExternalOutcome.Pending)

                let budgeted =
                    BudgetedComputeDispatcher(backend, guardWith store audit clock) :> IExternalComputeDispatcher

                for _ in 1..3 do
                    let! result = budgeted.Submit(scope, spec "fit" SubmitterClass.Human)
                    Expect.isOk result "admitted under the raised cap"

                Expect.equal backend.SubmitCount 3 "all three reached the backend"
            })

        testCaseAsync
            "settling a terminal outcome frees the concurrency slot"
            (async {
                let clock = TestClock(DateTime(2026, 8, 5, 12, 0, 0, DateTimeKind.Utc))
                let audit = TestAuditLog()

                let store =
                    storeWith (ComputeBudget.create BudgetPeriod.Monthly (ComputeBudgetLimits.concurrency 1)) clock

                let mutable terminal = false

                let backend =
                    ControllablePoll(fun () ->
                        if terminal then
                            ExternalOutcome.Succeeded "done"
                        else
                            ExternalOutcome.Pending)

                let budgeted =
                    BudgetedComputeDispatcher(backend, guardWith store audit clock) :> IExternalComputeDispatcher

                let! first = budgeted.Submit(scope, spec "fit" SubmitterClass.Human)

                let handle =
                    match first with
                    | Ok h -> h
                    | Error e -> failtest $"expected admission: {e.Message}"

                let! blocked = budgeted.Submit(scope, spec "fit" SubmitterClass.Human)
                Expect.isError blocked "the cap of one is full"

                // A NON-terminal poll must not release the slot.
                let! stillRunning = budgeted.Poll handle
                Expect.equal stillRunning ExternalOutcome.Pending "still running"
                let! stillBlocked = budgeted.Submit(scope, spec "fit" SubmitterClass.Human)
                Expect.isError stillBlocked "a Pending poll does not free the slot"

                terminal <- true
                let! done' = budgeted.Poll handle
                Expect.equal done' (ExternalOutcome.Succeeded "done") "terminal"

                let! afterSettle = budgeted.Submit(scope, spec "fit" SubmitterClass.Human)
                Expect.isOk afterSettle "the slot was released by the terminal outcome"

                let! usage = store.ReadUsage(scope, "2026-08")
                Expect.equal usage.InFlight 1 "one run in flight — the one just admitted"
            })

        testCaseAsync
            "an allowance is exhausted, and RESETS at the period boundary"
            (async {
                let clock = TestClock(DateTime(2026, 8, 5, 12, 0, 0, DateTimeKind.Utc))
                let audit = TestAuditLog()

                let store =
                    storeWith (ComputeBudget.create BudgetPeriod.Daily (ComputeBudgetLimits.allowance 2M)) clock

                let backend = ControllablePoll(fun () -> ExternalOutcome.Pending)

                let budgeted =
                    BudgetedComputeDispatcher(backend, guardWith store audit clock) :> IExternalComputeDispatcher

                let! a = budgeted.Submit(scope, spec "fit" SubmitterClass.Human)
                let! b = budgeted.Submit(scope, spec "fit" SubmitterClass.Human)
                let! c = budgeted.Submit(scope, spec "fit" SubmitterClass.Human)

                Expect.isOk a "one unit"
                Expect.isOk b "two units — the allowance"
                Expect.isError c "the allowance is exhausted"

                match c with
                | Error e ->
                    Expect.stringContains e.Message "period-allowance" "the allowance dimension is named"
                    Expect.stringContains e.Message "2026-08-05" "the exhausted period is named"
                | Ok _ -> failtest "expected a refusal"

                // Roll the day. Nothing resets a counter — the next period
                // is a different storage key that has never been written.
                clock.Set(DateTime(2026, 8, 6, 0, 30, 0, DateTimeKind.Utc))

                let! afterRoll = budgeted.Submit(scope, spec "fit" SubmitterClass.Human)
                Expect.isOk afterRoll "the new period starts at zero consumption"

                let! oldPeriod = store.ReadUsage(scope, "2026-08-05")
                let! newPeriod = store.ReadUsage(scope, "2026-08-06")
                Expect.equal oldPeriod.Spent 2M "the exhausted period's row is untouched, not cleared"
                Expect.equal newPeriod.Spent 1M "the new period accounts only its own consumption"
            })

        testCaseAsync
            "per-class policy — an agent is denied where a human passes, same request, same budget"
            (async {
                // The phase's headline claim. One fixture, one budget, one
                // submission shape; the ONLY difference between the two
                // calls is the declared class.
                let clock = TestClock(DateTime(2026, 8, 5, 12, 0, 0, DateTimeKind.Utc))
                let audit = TestAuditLog()

                let budget =
                    ComputeBudget.create BudgetPeriod.Monthly (ComputeBudgetLimits.concurrency 10)
                    |> ComputeBudget.withClassLimits SubmitterClass.AgentInitiated (ComputeBudgetLimits.concurrency 1)

                let store = storeWith budget clock
                let backend = ControllablePoll(fun () -> ExternalOutcome.Pending)

                let budgeted =
                    BudgetedComputeDispatcher(backend, guardWith store audit clock) :> IExternalComputeDispatcher

                // Fill the agent's cap of one.
                let! agentFirst = budgeted.Submit(scope, spec "fit" SubmitterClass.AgentInitiated)
                Expect.isOk agentFirst "the agent's single slot"

                let! agentSecond = budgeted.Submit(scope, spec "fit" SubmitterClass.AgentInitiated)
                Expect.isError agentSecond "the agent is held to its own tighter ceiling"

                // The same request from a human, against the same live
                // usage row, passes.
                let! human = budgeted.Submit(scope, spec "fit" SubmitterClass.Human)
                Expect.isOk human "a human passes where the agent was refused"

                match agentSecond with
                | Error e -> Expect.stringContains e.Message "'agent'" "the refusal names the class it applied"
                | Ok _ -> failtest "expected a refusal"
            })

        testCaseAsync
            "transparency — an under-budget deployment gets the inner dispatcher unchanged"
            (async {
                let clock = TestClock(DateTime(2026, 8, 5, 12, 0, 0, DateTimeKind.Utc))
                let audit = TestAuditLog()

                let store =
                    storeWith (ComputeBudget.create BudgetPeriod.Monthly (ComputeBudgetLimits.concurrency 100)) clock

                let backend = RecordingDispatcher()

                let budgeted =
                    BudgetedComputeDispatcher(backend, guardWith store audit clock) :> IExternalComputeDispatcher

                Expect.equal budgeted.Backend "recording" "the decorator does not relabel the backend"

                let submitted = spec "render" SubmitterClass.Human
                let! result = budgeted.Submit(scope, submitted)

                match result with
                | Ok handle ->
                    Expect.equal handle.Backend "recording" "the inner backend's own handle is returned verbatim"
                    Expect.equal handle.NativeRef "native-1" "including its opaque native ref"
                | Error e -> failtest $"expected admission: {e.Message}"

                Expect.equal backend.SubmitCount 1 "the submission reached the backend"

                let scopeId, seenSpec = backend.Submitted |> List.head
                Expect.equal scopeId scope "the scope is passed through"
                Expect.equal seenSpec.Kind "render" "the spec is passed through"
                Expect.equal seenSpec.Payload submitted.Payload "the payload is untouched"

                Expect.isEmpty (kinds audit) "an under-budget submission emits no audit row"
            })

        testCaseAsync
            "an unrestricted budget touches no usage state at all"
            (async {
                // GP 13: the branch every deployment that budgets ONE class
                // takes for the others. If this wrote a usage row, an
                // unconstrained class would be paying for accounting it
                // never uses.
                let clock = TestClock(DateTime(2026, 8, 5, 12, 0, 0, DateTimeKind.Utc))
                let audit = TestAuditLog()
                let store = storeWith ComputeBudget.unrestricted clock
                let backend = RecordingDispatcher()

                let budgeted =
                    BudgetedComputeDispatcher(backend, guardWith store audit clock) :> IExternalComputeDispatcher

                for _ in 1..5 do
                    let! result = budgeted.Submit(scope, spec "fit" SubmitterClass.AgentInitiated)
                    Expect.isOk result "unconstrained"

                let! usage = store.ReadUsage(scope, "2026-08")
                Expect.equal usage.InFlight 0 "no reservation was taken"
                Expect.equal usage.Spent 0M "and nothing was charged"
                Expect.equal backend.SubmitCount 5 "every submission reached the backend"
            })

        testCaseAsync
            "the run-duration cap CLAMPS the spec the backend is handed"
            (async {
                let clock = TestClock(DateTime(2026, 8, 5, 12, 0, 0, DateTimeKind.Utc))
                let audit = TestAuditLog()

                let budget =
                    ComputeBudget.create
                        BudgetPeriod.Monthly
                        (ComputeBudgetLimits.runDuration (TimeSpan.FromMinutes 5.0))

                let store = storeWith budget clock
                let backend = RecordingDispatcher()

                let budgeted =
                    BudgetedComputeDispatcher(backend, guardWith store audit clock) :> IExternalComputeDispatcher

                // Declares no timeout — the case a refusal-only cap would
                // miss entirely.
                let! result = budgeted.Submit(scope, spec "fit" SubmitterClass.Human)
                Expect.isOk result "admitted"

                let _, seen = backend.Submitted |> List.head

                Expect.equal
                    seen.Timeout
                    (Some(TimeSpan.FromMinutes 5.0))
                    "the backend was handed the capped duration, not an unbounded one"

                // And an over-long declaration is refused outright.
                let overLong =
                    spec "fit" SubmitterClass.Human
                    |> ExternalWorkSpec.withTimeout (TimeSpan.FromHours 2.0)

                let! refused = budgeted.Submit(scope, overLong)
                Expect.isError refused "an over-long declaration is refused"
                Expect.equal backend.SubmitCount 1 "and never reached the backend"
            })

        testCaseAsync
            "a backend refusal releases the reservation rather than stranding it"
            (async {
                let clock = TestClock(DateTime(2026, 8, 5, 12, 0, 0, DateTimeKind.Utc))
                let audit = TestAuditLog()

                let store =
                    storeWith (ComputeBudget.create BudgetPeriod.Monthly (ComputeBudgetLimits.concurrency 1)) clock

                let refusing =
                    { new IExternalComputeDispatcher with
                        member _.Capabilities = BackendCapabilities.none
                        member _.Backend = "refusing"
                        member _.Submit(_, _) = async { return Error(ExternalComputeError.retriable "backend busy") }
                        member _.Poll _ = async { return ExternalOutcome.Pending }
                        member _.Cancel _ = async { return () }
                    }

                let budgeted =
                    BudgetedComputeDispatcher(refusing, guardWith store audit clock) :> IExternalComputeDispatcher

                let! first = budgeted.Submit(scope, spec "fit" SubmitterClass.Human)
                Expect.isError first "the backend refused"

                let! usage = store.ReadUsage(scope, "2026-08")

                Expect.equal
                    usage.InFlight
                    0
                    "the reservation was released — a backend refusal must not consume a slot forever"

                Expect.equal
                    usage.Spent
                    0M
                    "and the allowance was given back IN FULL — a backend having a bad afternoon must not exhaust the period's budget in refusals"

                // And the refusal that comes back is the BACKEND's, not a
                // budget denial: the budget admitted this one.
                match first with
                | Error e -> Expect.isTrue e.Retriable "the backend's own retriable error is surfaced verbatim"
                | Ok _ -> failtest "expected the backend refusal"
            })

        testCaseAsync
            "Cancel passes through and does NOT settle — teardown is not a terminal state"
            (async {
                let clock = TestClock(DateTime(2026, 8, 5, 12, 0, 0, DateTimeKind.Utc))
                let audit = TestAuditLog()

                let store =
                    storeWith (ComputeBudget.create BudgetPeriod.Monthly (ComputeBudgetLimits.concurrency 2)) clock

                let backend = ControllablePoll(fun () -> ExternalOutcome.Pending)

                let budgeted =
                    BudgetedComputeDispatcher(backend, guardWith store audit clock) :> IExternalComputeDispatcher

                let! result = budgeted.Submit(scope, spec "fit" SubmitterClass.Human)

                let handle =
                    match result with
                    | Ok h -> h
                    | Error e -> failtest $"expected admission: {e.Message}"

                do! budgeted.Cancel handle

                Expect.equal backend.Cancelled [ handle.HandleId ] "the cancel reached the backend"

                let! usage = store.ReadUsage(scope, "2026-08")

                Expect.equal
                    usage.InFlight
                    1
                    "the slot is still held — the backend may still be tearing down; Poll settles it"
            })
    ]

// ── audit ────────────────────────────────────────────────────────────────

let private auditTests =
    testList "Phase 451 — audit emission (GP 6)" [

        testCaseAsync
            "a denial records ComputeBudgetDenied carrying the typed denial verbatim"
            (async {
                let clock = TestClock(DateTime(2026, 8, 5, 12, 0, 0, DateTimeKind.Utc))
                let audit = TestAuditLog()

                let store =
                    storeWith
                        (ComputeBudget.create
                            BudgetPeriod.Monthly
                            (ComputeBudgetLimits.concurrency 0 |> fun l -> { l with MaxConcurrent = 1 }))
                        clock

                let backend = ControllablePoll(fun () -> ExternalOutcome.Pending)

                let budgeted =
                    BudgetedComputeDispatcher(backend, guardWith store audit clock) :> IExternalComputeDispatcher

                let! _ = budgeted.Submit(scope, spec "fit" SubmitterClass.AgentInitiated)
                let! refused = budgeted.Submit(scope, spec "fit" SubmitterClass.AgentInitiated)
                Expect.isError refused "refused"

                Expect.equal ((countOf "ComputeBudgetDenied" audit)) 1 "exactly one denial row"

                match
                    (rowsOf audit)
                    |> List.tryPick (fun (s, e) ->
                        match e with
                        | ComputeBudgetDenied p -> Some(s, p)
                        | _ -> None)
                with
                | Some(recordedScope, payload) ->
                    Expect.equal recordedScope scope "recorded under the refused scope"

                    Expect.equal payload.Surface ComputeBudgetSurface.ExternalCompute "the enforcement point is named"

                    Expect.equal payload.Kind "fit" "the work discriminator is recorded"
                    Expect.equal payload.Denial.ScopeId scope "the denial carries the scope"

                    Expect.equal
                        payload.Denial.SubmitterClass
                        "agent"
                        "and the class — so an operator can see WHICH traffic is exhausting the budget"

                    // The audit row and what the caller received must not
                    // be able to disagree.
                    match refused with
                    | Error e ->
                        let audited: BudgetDenial = {
                            Domain = ComputeBudget.Domain
                            ScopeId = payload.Denial.ScopeId
                            ClassLabel = payload.Denial.SubmitterClass
                            Dimension = payload.Denial.Dimension
                            Quota = payload.Denial.Quota
                            Spent = payload.Denial.Spent
                            Requested = payload.Denial.Requested
                            PeriodKey = payload.Denial.PeriodKey
                        }

                        Expect.equal
                            e.Message
                            (ComputeBudgetPolicy.describe audited)
                            "the audited denial is the one the caller got"
                    | Ok _ -> ()
                | None -> failtest "expected a ComputeBudgetDenied row"
            })

        testCaseAsync
            "the threshold warning is emitted ONCE per period, not per submission"
            (async {
                // A per-submission warning on a nearly-exhausted budget is
                // a log flood operators mute, which is the same as not
                // having the signal.
                let clock = TestClock(DateTime(2026, 8, 5, 12, 0, 0, DateTimeKind.Utc))
                let audit = TestAuditLog()

                let store =
                    storeWith (ComputeBudget.create BudgetPeriod.Daily (ComputeBudgetLimits.allowance 10M)) clock

                let backend = ControllablePoll(fun () -> ExternalOutcome.Pending)

                let budgeted =
                    BudgetedComputeDispatcher(backend, guardWith store audit clock) :> IExternalComputeDispatcher

                // 8 of 10 units crosses the 0.8 default threshold; 9 and 10
                // are past it and must NOT re-warn.
                for _ in 1..10 do
                    let! _ = budgeted.Submit(scope, spec "fit" SubmitterClass.Human)
                    ()

                Expect.equal ((countOf "ComputeBudgetWarning" audit)) 1 "exactly one crossing was reported"

                match
                    (rowsOf audit)
                    |> List.tryPick (fun (_, e) ->
                        match e with
                        | ComputeBudgetWarning p -> Some p
                        | _ -> None)
                with
                | Some payload ->
                    Expect.equal payload.Quota 10M "the quota is reported"
                    Expect.equal payload.Threshold 0.8M "and the threshold that fired"
                    Expect.equal payload.Spent 8M "at the submission that crossed it, not later"
                | None -> failtest "expected a ComputeBudgetWarning row"

                // A new period warns again — the crossing is per-period.
                clock.Set(DateTime(2026, 8, 6, 0, 30, 0, DateTimeKind.Utc))

                for _ in 1..8 do
                    let! _ = budgeted.Submit(scope, spec "fit" SubmitterClass.Human)
                    ()

                Expect.equal ((countOf "ComputeBudgetWarning" audit)) 2 "the next period crosses its own threshold"
            })

        test "both audit cases round-trip through the AuditLog registry" {
            // The gate keys the decode registry on the emitted
            // discriminator; a case with no codec silently stops archiving.
            for name in [ "ComputeBudgetDenied"; "ComputeBudgetWarning" ] do
                Expect.isTrue
                    (AuditLog.auditDecoderByType |> Map.containsKey name)
                    $"{name} has a registry decode entry"
        }
    ]

// ── metering ──────────────────────────────────────

let private meteringTests =
    testList "Phase 451 — metering integration" [

        testCaseAsync
            "a settled run meters its ACTUAL cost, not its reservation"
            (async {
                let clock = TestClock(DateTime(2026, 8, 5, 12, 0, 0, DateTimeKind.Utc))
                let store = InMemoryComputeBudgetStore(clock = clock.Fn) :> IComputeBudgetStore

                do!
                    store.SetBudget(
                        scope,
                        ComputeBudget.create BudgetPeriod.Monthly (ComputeBudgetLimits.allowance 100M)
                    )
                    |> Async.Ignore

                let metered = ResizeArray<UsageRecord>()

                // Reserve 1 unit, settle at one unit per started minute —
                // so a run of 3 minutes costs 3 and the ledger must say 3.
                let guard =
                    ComputeBudgetGuard(
                        store,
                        costModel = ComputeCostModel.perMinute 1M,
                        meter = (fun r -> async { metered.Add r }),
                        clock = clock.Fn
                    )

                let! admitted =
                    guard.Admit(
                        scope,
                        SubmitterClass.Scheduled,
                        "fit",
                        "cron",
                        ComputeBudgetSurface.ExternalCompute,
                        Map.empty,
                        None
                    )

                let reservation =
                    match admitted with
                    | Ok(r, _) -> r
                    | Error d -> failtest (ComputeBudgetPolicy.describe d)

                do! guard.Settle(reservation, TimeSpan.FromMinutes 3.0)

                Expect.equal metered.Count 1 "one usage record per settled run"
                let record = metered[0]
                Expect.equal record.ResourceKind ResourceKinds.computeUnits "the compute-units resource kind"
                Expect.equal record.Quantity 3M "the actual cost, not the 1-unit reservation"
                Expect.equal record.ScopeId scope "attributed to the submitting scope"
                Expect.equal record.Unit "units" "abstract units, never a currency (GP 1)"

                // And the store agrees: 1 reserved + (3 - 1) adjustment.
                let! usage = store.ReadUsage(scope, "2026-08")
                Expect.equal usage.Spent 3M "the period spend reflects the settled cost"
                Expect.equal usage.InFlight 0 "and the slot was released"
            })

        testCaseAsync
            "an unrestricted budget meters nothing — there is no reservation to settle"
            (async {
                let clock = TestClock(DateTime(2026, 8, 5, 12, 0, 0, DateTimeKind.Utc))
                let store = InMemoryComputeBudgetStore(clock = clock.Fn) :> IComputeBudgetStore
                let metered = ResizeArray<UsageRecord>()

                let guard =
                    ComputeBudgetGuard(store, meter = (fun r -> async { metered.Add r }), clock = clock.Fn)

                let! admitted =
                    guard.Admit(
                        scope,
                        SubmitterClass.Human,
                        "fit",
                        "u1",
                        ComputeBudgetSurface.ExternalCompute,
                        Map.empty,
                        None
                    )

                match admitted with
                | Ok(r, _) -> do! guard.Settle r
                | Error d -> failtest (ComputeBudgetPolicy.describe d)

                Expect.isEmpty metered "an unconstrained submission costs nothing and meters nothing"
            })

        test "a caller-declared cost hint cannot make work CHEAPER than the floor" {
            let model = ComputeCostModel.fromHint "cost" 2M

            Expect.equal (model.Admit(Map [ "cost", "10" ])) 10M "a higher declaration is honoured"

            Expect.equal
                (model.Admit(Map [ "cost", "0.5" ]))
                2M
                "a lower declaration is floored — hints are not discounts"

            Expect.equal (model.Admit(Map [ "cost", "not-a-number" ])) 2M "an unparseable hint falls back"
            Expect.equal (model.Admit Map.empty) 2M "an absent hint falls back"
        }

        test "the per-minute model rounds UP, so a flood of short runs is not free" {
            let model = ComputeCostModel.perMinute 1M
            Expect.equal (model.Settle Map.empty (TimeSpan.FromSeconds 1.0)) 1M "a one-second run costs one unit"
            Expect.equal (model.Settle Map.empty (TimeSpan.FromSeconds 61.0)) 2M "just over a minute costs two"
        }
    ]

// ── the blob-backed store ────────────────────────────────────────────────

let private storeTests =
    testList "Phase 451 — BlobComputeBudgetStore" [

        testCaseAsync
            "a budget round-trips, and an unconfigured scope is unrestricted"
            (async {
                let blobs = InMemoryBlobStorage() :> IBlobStorage
                let store = BlobComputeBudgetStore(blobs, Logger.silent) :> IComputeBudgetStore

                let! before = store.GetBudget "never-configured"

                Expect.isTrue (ComputeBudget.isUnrestricted before) "an unconfigured scope is unrestricted, not refused"

                let budget =
                    ComputeBudget.create BudgetPeriod.Daily {
                        MaxConcurrent = 4
                        MaxRunDuration = Some(TimeSpan.FromMinutes 30.0)
                        PeriodAllowance = 250.5M
                    }
                    |> ComputeBudget.withClassLimits SubmitterClass.AgentInitiated (ComputeBudgetLimits.allowance 10M)

                do! store.SetBudget(scope, budget) |> Async.Ignore
                let! read = store.GetBudget scope

                Expect.equal read budget "the whole budget round-trips, including the class override"
            })

        test "a stored budget names its window by the seam period's label, and reads back to the same window" {
            for period, label in
                [
                    BudgetPeriod.Perpetual, "perpetual"
                    BudgetPeriod.Daily, "daily"
                    BudgetPeriod.Monthly, "monthly"
                ] do
                let budget = ComputeBudget.create period (ComputeBudgetLimits.concurrency 2)
                let bytes = ComputeBudgetJson.serialiseBudget budget

                Expect.equal
                    (Text.Encoding.UTF8.GetString bytes)
                    $"{{\"SchemaVersion\":1,\"Period\":\"{label}\",\"Limits\":{{\"MaxConcurrent\":2,\"MaxRunDurationSeconds\":null,\"PeriodAllowance\":0}},\"ClassLimits\":{{}}}}"
                    $"{label}: the stored bytes"

                Expect.equal (BudgetPeriod.label (period)) label $"{label}: the seam label"

                Expect.equal
                    (ComputeBudgetJson.deserialiseBudget bytes |> Option.map _.Period)
                    (Some period)
                    $"{label}: reads back to the same window"
        }

        testCaseAsync
            "a corrupt budget blob degrades to unrestricted rather than throwing"
            (async {
                // The failure direction a budget may have: admitting work.
                // Failing closed would make one bad blob a deployment-wide
                // outage, which is how a control gets switched off.
                let blobs = InMemoryBlobStorage() :> IBlobStorage

                do!
                    blobs.Upload(
                        ComputeBudgetLayout.DefaultContainer,
                        ComputeBudgetLayout.budgetBlob scope,
                        Text.Encoding.UTF8.GetBytes "{ not json at all"
                    )
                    |> Async.Ignore

                let store = BlobComputeBudgetStore(blobs, Logger.silent) :> IComputeBudgetStore
                let! read = store.GetBudget scope
                Expect.isTrue (ComputeBudget.isUnrestricted read) "unreadable reads as unrestricted"
            })

        testCaseAsync
            "usage is partitioned by scope AND period in the blob path (GP 4)"
            (async {
                let clock = TestClock(DateTime(2026, 8, 5, 12, 0, 0, DateTimeKind.Utc))
                let blobs = InMemoryBlobStorage() :> IBlobStorage

                let store =
                    BlobComputeBudgetStore(blobs, Logger.silent, clock = clock.Fn) :> IComputeBudgetStore

                let admitAny = fun (_: BudgetUsage) -> Ok()

                do! store.Admit("team-a", "2026-08", 1M, admitAny) |> Async.Ignore
                do! store.Admit("team-b", "2026-08", 5M, admitAny) |> Async.Ignore

                let! a = store.ReadUsage("team-a", "2026-08")
                let! b = store.ReadUsage("team-b", "2026-08")
                Expect.equal a.Spent 1M "team-a sees only its own consumption"
                Expect.equal b.Spent 5M "team-b sees only its own"

                let! names = blobs.List(ComputeBudgetLayout.DefaultContainer, ComputeBudgetLayout.BlobPrefix)

                Expect.contains
                    names
                    (ComputeBudgetLayout.usageBlob "team-a" "2026-08")
                    "team-a's row is under its own prefix"

                Expect.contains
                    names
                    (ComputeBudgetLayout.usageBlob "team-b" "2026-08")
                    "team-b's row is under its own prefix"
            })

        testCaseAsync
            "a usage row planted under the wrong scope's path is refused, not spent"
            (async {
                // The envelope key cross-check: a mis-derived path degrades
                // to "no consumption recorded" rather than to one tenant
                // spending another's allowance.
                let blobs = InMemoryBlobStorage() :> IBlobStorage

                let foreign: BudgetUsage = {
                    Domain = ComputeBudget.Domain
                    ScopeId = "team-a"
                    PeriodKey = "2026-08"
                    InFlight = 3
                    Spent = 99M
                    UpdatedAt = DateTime(2026, 8, 5, 0, 0, 0, DateTimeKind.Utc)
                }

                do!
                    blobs.Upload(
                        ComputeBudgetLayout.DefaultContainer,
                        // team-a's envelope at team-b's own path
                        ComputeBudgetLayout.usageBlob "team-b" "2026-08",
                        BudgetUsageJson.serialise foreign
                    )
                    |> Async.Ignore

                let store = BlobComputeBudgetStore(blobs, Logger.silent) :> IComputeBudgetStore
                let! read = store.ReadUsage("team-b", "2026-08")
                Expect.equal read.Spent 0M "the foreign envelope is not read as team-b's spend"
                Expect.equal read.InFlight 0 "nor its in-flight count"
            })

        testCaseAsync
            "Settle never drives the in-flight count below zero"
            (async {
                // A negative in-flight count would silently grant extra
                // concurrency — the one direction this may not fail in.
                let blobs = InMemoryBlobStorage() :> IBlobStorage
                let store = BlobComputeBudgetStore(blobs, Logger.silent) :> IComputeBudgetStore

                do! store.Settle(scope, "2026-08", 0M)
                do! store.Settle(scope, "2026-08", 0M)

                let! read = store.ReadUsage(scope, "2026-08")
                Expect.equal read.InFlight 0 "clamped at zero"
                Expect.equal read.Spent 0M "and spend is floored too"
            })

        testCaseAsync
            "concurrent admissions against a cap of one admit exactly one"
            (async {
                // The race the whole seam exists to close: read-then-decide
                // -then-write would admit every one of these, because each
                // reads the same pre-burst count.
                let blobs = InMemoryBlobStorage() :> IBlobStorage
                let store = BlobComputeBudgetStore(blobs, Logger.silent) :> IComputeBudgetStore
                let limits = ComputeBudgetLimits.concurrency 1

                let decide (usage: BudgetUsage) =
                    ComputeBudgetPolicy.admit scope SubmitterClass.AgentInitiated limits usage None 1M

                let! results =
                    Array.init 16 (fun _ -> store.Admit(scope, "2026-08", 1M, decide))
                    |> Async.Parallel

                let admitted = results |> Array.filter Result.isOk |> Array.length
                Expect.equal admitted 1 "exactly one of sixteen concurrent submissions was admitted"

                let! usage = store.ReadUsage(scope, "2026-08")
                Expect.equal usage.InFlight 1 "and exactly one reservation was written"
            })
    ]

// ── the fit-enqueue enforcement point, and the federated peer ────────────

/// The substrate a submitter-facing deployment composes, temp-dir isolated.
type private FitFixture = {
    Scheduler: IJobScheduler
    Registry: IModelRegistry
    Datasets: IDatasetStore
    Audit: TestAuditLog
    Providers: ModelFitProviderRegistry
    Budget: IComputeBudgetStore
    Guard: ComputeBudgetGuard
    Root: string
}

let private newFitFixture (budget: ComputeBudget) (clock: TestClock) =
    // Deleted at process exit, not with the case: the job scheduler is still
    // running the item jobs a batch enqueued when a case ends, and pulling the
    // directory out from under it crashes the pack with an unhandled write
    // failure on a background thread.
    let dir = TempDir.forRun "compute-budget-fit"
    let root = dir.Path

    let blob = LocalFileStorage.LocalFileStorage(root) :> IBlobStorage
    let dataObjects = DataObjectStore(blob) :> IDataObjectStore
    let audit = TestAuditLog()

    let schedRoot = Path.Combine(root, "sched")
    Directory.CreateDirectory schedRoot |> ignore
    let schedStorage = LocalFileStorage.LocalFileStorage(schedRoot) :> IBlobStorage
    let eventStore = InMemoryEventStore.InMemoryEventStore() :> IEventStore
    let jobStore = JobStore.create schedStorage eventStore

    let scheduler =
        JobScheduler.create
            ({
                Store = jobStore
                EventStore = eventStore
                NotificationChannel = silentChannel
                Config = ServerConfig.defaults
                Logger = Logger.silent
                ActivitySink = (NoOpActivitySink())
            }
            : JobScheduler.SchedulerDeps)
            JobScheduler.SchedulerOptions.defaults
        :> IJobScheduler

    let providers = ModelFitProviderRegistry [ ReferenceModelFitProvider.create () ]
    let registry = BlobModelRegistry.create dataObjects (audit :> IAuditLog)

    scheduler.RegisterHandler(
        ModelFitBatch.ItemHandlerName,
        ModelFitBatchItemJobHandler.create providers registry (audit :> IAuditLog) Logger.silent
    )

    let budgetStore =
        InMemoryComputeBudgetStore(clock = clock.Fn) :> IComputeBudgetStore

    budgetStore.SetBudget(scope, budget) |> Async.RunSynchronously |> ignore

    {
        Scheduler = scheduler
        Registry = registry
        Datasets = BlobDatasetStore.create dataObjects
        Audit = audit
        Providers = providers
        Budget = budgetStore
        Guard = ComputeBudgetGuard(budgetStore, audit = (audit :> IAuditLog), clock = clock.Fn)
        Root = root
    }

/// The handler-backed `ModelExecutionApi` — the value a peer binding holds
/// in `ModelExecutionPeerBinding.Api`, so calling it IS the peer path.
let private apiFor (fixture: FitFixture) (userId: string) : ModelExecutionApi =
    let services = ServiceCollection()
    services.AddSingleton<IJobScheduler> fixture.Scheduler |> ignore
    services.AddSingleton<IModelRegistry> fixture.Registry |> ignore
    services.AddSingleton<IDatasetStore> fixture.Datasets |> ignore
    services.AddSingleton<IAuditLog>(fixture.Audit :> IAuditLog) |> ignore
    services.AddSingleton<ModelFitProviderRegistry> fixture.Providers |> ignore
    services.AddSingleton<ComputeBudgetGuard> fixture.Guard |> ignore

    services.AddSingleton<AccessContext>(AccessContexts.forSubject (AuthenticatedUser userId))
    |> ignore

    let ctx = DefaultHttpContext() :> HttpContext
    ctx.RequestServices <- services.BuildServiceProvider()
    ModelExecutionApiHandler.modelExecutionApi ctx

let private peerSubmission (submitterClass: string) (seed: int64) : ModelExecutionPeerSubmission = {
    Vintage = {
        DatasetId = "weekly-panel"
        Version = 1
    }
    SpecPayload = """{"link":"log"}"""
    SpecHash = $"submitter-minted-{seed}"
    ProviderKind = ReferenceModelFitProvider.Kind
    Seed = seed
    Gates = []
    SubmitterClass = submitterClass
}

let private fitEnqueueTests =
    testList "Phase 451 — the fit-enqueue enforcement point" [

        testCaseAsync
            "a federated peer's AGENT submission is refused where the same submission as HUMAN passes"
            (async {
                // The claim the second enforcement point exists for. A peer
                // `SubmitFit` never touches `IExternalComputeDispatcher.Submit`
                // — it enqueues a fit job that runs in-process — so a
                // decorator-only budget would let exactly the traffic this
                // phase targets straight through.
                //
                // Asserted at the real join: `ofWireSubmission` into the
                // handler-backed `ModelExecutionApi`, which is verbatim
                // what the peer contract's `runOperation` calls.
                let clock = TestClock(DateTime(2026, 8, 5, 12, 0, 0, DateTimeKind.Utc))

                let budget =
                    ComputeBudget.create BudgetPeriod.Monthly ComputeBudgetLimits.unrestricted
                    |> ComputeBudget.withClassLimits SubmitterClass.AgentInitiated (ComputeBudgetLimits.allowance 1M)

                let fixture = newFitFixture budget clock

                // The handler resolves the caller's config scope from
                // the `AccessContext`, so the subject id IS the budget
                // scope — pass the one the fixture configured.
                let api = apiFor fixture scope

                // First agent submission consumes the allowance of one.
                let! first = api.SubmitFit(ModelExecutionPeerContract.ofWireSubmission (peerSubmission "agent" 1L))

                Expect.isOk first "the peer's first agent fit fits the allowance"

                // Second is refused — and refused with the TYPED shape,
                // not flattened into InvalidSubmission (plan D6).
                let! second = api.SubmitFit(ModelExecutionPeerContract.ofWireSubmission (peerSubmission "agent" 2L))

                match second with
                | Error(ModelExecutionRefusal.BudgetDenied denial) ->
                    Expect.equal denial.ClassLabel "agent" "the refusal names the peer's declared class"

                    Expect.equal
                        denial.Dimension
                        (ComputeBudgetDimension.label ComputeBudgetDimension.PeriodAllowance)
                        "the allowance dimension is named"

                    Expect.equal denial.Quota 1M "the quota is enumerable data, not a string"
                    Expect.equal denial.Spent 1M "and so is the spend"
                | Error other -> failtest $"expected a typed BudgetDenied, got: {ModelExecutionRefusal.describe other}"
                | Ok _ -> failtest "expected the agent's second fit to be refused"

                // The control: the SAME submission declared human is
                // admitted, under the same budget, in the same fixture.
                let! human = api.SubmitFit(ModelExecutionPeerContract.ofWireSubmission (peerSubmission "human" 3L))

                Expect.isOk human "a human-declared peer submission is unconstrained here"

                // And the refusal was audited under the fit-enqueue
                // surface, not the external-compute one.
                match
                    (rowsOf fixture.Audit)
                    |> List.tryPick (fun (_, e) ->
                        match e with
                        | ComputeBudgetDenied p -> Some p
                        | _ -> None)
                with
                | Some payload ->
                    Expect.equal
                        payload.Surface
                        ComputeBudgetSurface.ModelFitEnqueue
                        "the fit-enqueue enforcement point is named on the audit row"
                | None -> failtest "expected a ComputeBudgetDenied row"
            })

        testCaseAsync
            "a refused batch leaves the budget exactly as it found it"
            (async {
                // Unwind, not trim: a caller retrying a too-large batch
                // must not burn allowance on every attempt without ever
                // running anything.
                let clock = TestClock(DateTime(2026, 8, 5, 12, 0, 0, DateTimeKind.Utc))

                let budget =
                    ComputeBudget.create BudgetPeriod.Monthly (ComputeBudgetLimits.allowance 2M)

                let fixture = newFitFixture budget clock

                let request (seed: int64) : FitRequest = {
                    ScopeId = scope
                    DatasetVersion = {
                        ScopeId = scope
                        DatasetId = "weekly-panel"
                        Version = 1
                    }
                    SpecRef = ModelSpecRef.ofPayload """{"opaque":"spec"}"""
                    ProviderKind = ReferenceModelFitProvider.Kind
                    Seed = seed
                    Gates = []
                    SubmitterClass = SubmitterClass.AgentInitiated
                }

                let batch: FitRequestBatch = {
                    BatchId = "wave-1"
                    ScopeId = scope
                    // Three items against an allowance of two.
                    Requests = [ request 1L; request 2L; request 3L ]
                }

                let! result =
                    ModelFitBatch.submitBudgeted
                        fixture.Scheduler
                        (fixture.Audit :> IAuditLog)
                        (Some fixture.Guard)
                        "agent-1"
                        batch

                match result with
                | Error(FitBatchError.BudgetDenied _) -> ()
                | Error other -> failtest $"expected a budget denial, got: {FitBatchError.describe other}"
                | Ok _ -> failtest "expected the over-large batch to be refused"

                let! usage = fixture.Budget.ReadUsage(scope, "2026-08")
                Expect.equal usage.Spent 0M "every reservation taken before the refusal was released"
                Expect.equal usage.InFlight 0 "and no slot is stranded"

                // Nothing was enqueued and nothing was audited as
                // submitted — a refused batch leaves no residue.
                Expect.equal
                    ((countOf "ModelFitBatchSubmitted" fixture.Audit))
                    0
                    "no submission row for work that never happened"
            })

        testCaseAsync
            "with no guard composed, the enqueue path is the pre-451 behaviour exactly"
            (async {
                // GP 11 / GP 13: `submit` is `submitBudgeted` with `None`,
                // and a deployment that never enables budgets must not be
                // able to tell this phase shipped.
                let clock = TestClock(DateTime(2026, 8, 5, 12, 0, 0, DateTimeKind.Utc))

                let fixture =
                    newFitFixture (ComputeBudget.create BudgetPeriod.Monthly (ComputeBudgetLimits.allowance 1M)) clock

                let request (seed: int64) : FitRequest = {
                    ScopeId = scope
                    DatasetVersion = {
                        ScopeId = scope
                        DatasetId = "weekly-panel"
                        Version = 1
                    }
                    SpecRef = ModelSpecRef.ofPayload """{"opaque":"spec"}"""
                    ProviderKind = ReferenceModelFitProvider.Kind
                    Seed = seed
                    Gates = []
                    SubmitterClass = SubmitterClass.AgentInitiated
                }

                let batch: FitRequestBatch = {
                    BatchId = "wave-2"
                    ScopeId = scope
                    Requests = [ request 1L; request 2L; request 3L ]
                }

                // The same batch that was refused above, against the
                // same budget — but with no guard passed.
                let! result = ModelFitBatch.submit fixture.Scheduler (fixture.Audit :> IAuditLog) "agent-1" batch

                match result with
                | Ok submission -> Expect.equal submission.ItemCount 3 "every item was enqueued"
                | Error e -> failtest $"expected admission with no budget composed: {FitBatchError.describe e}"

                let! usage = fixture.Budget.ReadUsage(scope, "2026-08")
                Expect.equal usage.Spent 0M "the budget store was never touched"
                Expect.equal ((countOf "ComputeBudgetDenied" fixture.Audit)) 0 "and nothing was refused"
            })
    ]

// ── recording doubles are written from threads the test does not own ─────
//
// The fit-enqueue path records audit rows from a background job while a
// test reads the counts. Many writers race one reader here; every read must
// answer a consistent snapshot and nothing may be lost.

let private surfaceVocabularyTests =
    testList "the enforcement points share one surface vocabulary" [
        testCase "the forecast tool's surface is a named value in the vocabulary"
        <| fun () ->
            let vocabulary = [
                ComputeBudgetSurface.ExternalCompute
                ComputeBudgetSurface.ModelFitEnqueue
                ComputeBudgetSurface.ModelForecast
            ]

            Expect.contains
                vocabulary
                ToolUp.Facts.ModelForecasts.BudgetSurface
                "the forecast surface is in the vocabulary"

            Expect.equal
                ToolUp.Facts.ModelForecasts.BudgetSurface
                "forecast-with-model"
                "the recorded string is unchanged"

            Expect.equal (List.distinct vocabulary) vocabulary "no two enforcement points share a name"
    ]

// ── holding a tool to the spend it declares ──────────────────────────────
//
// Both halves are optional. A tool runs through `createTool`, as every
// registered tool does, and its body charges the compute budget through the
// guard. The switch is the deployment's registration, read from the
// request's services, so each test builds its context with or without it.

/// A request context whose services turn enforcement on, or do not.
let private requestWith (enforced: bool) : HttpContext =
    let services = ServiceCollection()

    if enforced then
        DeclaredSpend.enforce services |> ignore

    DefaultHttpContext(RequestServices = services.BuildServiceProvider()) :> HttpContext

/// A server-resident tool definition named `name`, declaring `effects`.
let private toolDeclaring (name: string) (effects: ToolEffectDeclaration) : AIToolDefinition = {
    Name = name
    Description = "Charges the compute budget once."
    Parameters = []
    SourceModule = "metered"
    EmitsActions = None
    Location = ServerResident
    Surface = Both
    IsLiveInterface = false
    ResultBudget = DefaultResultBudget
    Effects = effects
}

/// What one call of a charging tool saw: the hold in force inside its body,
/// and the guard's answer, described as the tool would state it.
type private Charged = {
    Hold: (string * Set<string>) option
    Answer: Result<unit, string>
}

/// Run a tool declaring `effects` whose body makes one charge to the
/// compute budget, under a request with or without enforcement.
let private chargeAs (guard: ComputeBudgetGuard) (enforced: bool) (name: string) (effects: ToolEffectDeclaration) = async {
    let seen = ref None

    let tool =
        ToolUp.AI.AIToolRegistry.createTool (toolDeclaring name effects) (fun _ _ -> async {
            let hold = DeclaredSpend.current ()

            let! admitted =
                guard.Admit(
                    scope,
                    SubmitterClass.AgentInitiated,
                    name,
                    "analyst",
                    ComputeBudgetSurface.ModelForecast,
                    Map.empty,
                    None
                )

            seen.Value <-
                Some {
                    Hold = hold
                    Answer =
                        match admitted with
                        | Ok _ -> Ok()
                        | Error denial -> Error(ComputeBudgetGuard.describe denial)
                }

            return "{}"
        })

    let! _ = tool.Execute (requestWith enforced) "{}"

    return
        match seen.Value with
        | Some charged -> charged
        | None -> failtest "the tool body never ran"
}

let private spendingCompute =
    ToolEffectDeclaration.declare [ ReadFacts; Spend ComputeBudget.Domain ]

let private spendingTokensOnly =
    ToolEffectDeclaration.declare [ ReadFacts; Spend "ai-tokens" ]

let private declaredSpendTests =
    testList "a tool is held to the spend it declares, and both halves are optional" [

        testCaseAsync
            "enforcement off: a declaring tool and a non-declaring tool run unheld and charge exactly as before"
            (async {
                let clock = TestClock(DateTime(2026, 8, 5, 12, 0, 0, DateTimeKind.Utc))
                let audit = TestAuditLog()

                let store =
                    storeWith (ComputeBudget.create BudgetPeriod.Monthly (ComputeBudgetLimits.allowance 2M)) clock

                let guard = guardWith store audit clock

                // The tool declaring a budget it then does not charge is the
                // one enforcement would refuse; off, it is not even held.
                let! declaring = chargeAs guard false "declares_tokens" spendingTokensOnly
                let! plain = chargeAs guard false "declares_no_spend" ToolEffectDeclaration.readFacts
                let! third = chargeAs guard false "undeclared" UndeclaredEffects

                Expect.isNone declaring.Hold "off, a declaring tool runs with no hold"
                Expect.isNone plain.Hold "a tool declaring no spend runs with no hold"
                Expect.equal declaring.Answer (Ok()) "off, the declaring tool's charge is admitted"
                Expect.equal plain.Answer (Ok()) "and the non-declaring tool's"

                // The allowance governs as it did: the third charge is refused
                // by the ceiling, never by a declaration.
                match third.Answer with
                | Error reason ->
                    Expect.stringContains reason "period-allowance" "the third is refused by the allowance it exhausted"
                | Ok() -> failtest "a third charge over an allowance of two must be refused"

                let! usage = store.ReadUsage(scope, "2026-08")
                Expect.equal usage.Spent 2M "both admitted charges were reserved"
                Expect.equal (countOf "ComputeBudgetDenied" audit) 1 "one denial, the allowance's"
            })

        testCaseAsync
            "enforcement on: a tool charging the budget it declared is held to it and admitted"
            (async {
                let clock = TestClock(DateTime(2026, 8, 5, 12, 0, 0, DateTimeKind.Utc))
                let audit = TestAuditLog()

                let store =
                    storeWith (ComputeBudget.create BudgetPeriod.Monthly (ComputeBudgetLimits.allowance 2M)) clock

                let! charged = chargeAs (guardWith store audit clock) true "declares_compute" spendingCompute

                Expect.equal
                    charged.Hold
                    (Some("declares_compute", Set.singleton ComputeBudget.Domain))
                    "on, the body runs held to the budgets it declared"

                Expect.equal charged.Answer (Ok()) "the declared charge is admitted"
                let! usage = store.ReadUsage(scope, "2026-08")
                Expect.equal usage.Spent 1M "and reserved"
            })

        testCaseAsync
            "enforcement on: a tool charging a budget it did not declare is refused by name, before the charge"
            (async {
                let clock = TestClock(DateTime(2026, 8, 5, 12, 0, 0, DateTimeKind.Utc))
                let audit = TestAuditLog()

                let store =
                    storeWith (ComputeBudget.create BudgetPeriod.Monthly (ComputeBudgetLimits.allowance 2M)) clock

                let! charged = chargeAs (guardWith store audit clock) true "declares_tokens" spendingTokensOnly

                match charged.Answer with
                | Error reason ->
                    Expect.stringContains reason "declares_tokens" "the refusal names the tool"
                    Expect.stringContains reason ComputeBudget.Domain "and the budget it charged"
                    Expect.stringContains reason "spend(ai-tokens)" "and what it declared"
                | Ok() -> failtest "a charge to an undeclared budget must be refused"

                let! usage = store.ReadUsage(scope, "2026-08")
                Expect.equal usage.Spent 0M "nothing was reserved: the refusal came before the charge"
                Expect.equal usage.InFlight 0 "and no slot was taken"

                match audit.Events with
                | [ ComputeBudgetDenied row ] ->
                    Expect.equal row.Denial.Dimension DeclaredSpend.Dimension "the audit row names the hold"
                    Expect.equal row.Kind "declares_tokens" "and the work the tool submitted"
                | other -> failtestf "one ComputeBudgetDenied row, got %A" other
            })

        testCaseAsync
            "enforcement on: a submission brokered by a tool that did not declare the compute budget never reaches the backend"
            (async {
                let clock = TestClock(DateTime(2026, 8, 5, 12, 0, 0, DateTimeKind.Utc))
                let audit = TestAuditLog()

                let store =
                    storeWith (ComputeBudget.create BudgetPeriod.Monthly ComputeBudgetLimits.unrestricted) clock

                let backend = RecordingDispatcher()

                let budgeted =
                    BudgetedComputeDispatcher(backend, guardWith store audit clock) :> IExternalComputeDispatcher

                let! refused =
                    DeclaredSpend.within
                        "declares_tokens"
                        (Set.singleton "ai-tokens")
                        (budgeted.Submit(scope, spec "fit" SubmitterClass.AgentInitiated))

                match refused with
                | Error e ->
                    Expect.stringContains e.Message "declares_tokens" "the refusal names the tool"
                    Expect.isFalse e.Retriable "and is terminal"
                | Ok _ -> failtest "an undeclared budget must be refused even where the budget is unrestricted"

                Expect.equal backend.SubmitCount 0 "the backend never saw the submission"
            })

        testCaseAsync
            "enforcement on: a tool that declares no spend is not held, and charges as before"
            (async {
                let clock = TestClock(DateTime(2026, 8, 5, 12, 0, 0, DateTimeKind.Utc))
                let audit = TestAuditLog()

                let store =
                    storeWith (ComputeBudget.create BudgetPeriod.Monthly (ComputeBudgetLimits.allowance 2M)) clock

                let guard = guardWith store audit clock
                let! reads = chargeAs guard true "declares_no_spend" ToolEffectDeclaration.readFacts
                let! undeclared = chargeAs guard true "undeclared" UndeclaredEffects

                Expect.isNone reads.Hold "a tool declaring effects but no spend is not held"
                Expect.isNone undeclared.Hold "nor is a tool declaring nothing"
                Expect.equal reads.Answer (Ok()) "its charge is admitted"
                Expect.equal undeclared.Answer (Ok()) "and so is the undeclared tool's"
            })

        testCase "the budgets a definition declares it spends are its Spend effects, and nothing for no declaration"
        <| fun () ->
            Expect.equal
                (AIToolEffects.declaredSpend (toolDeclaring "t" spendingCompute))
                (Set.singleton ComputeBudget.Domain)
                "the compute budget"

            Expect.isEmpty
                (AIToolEffects.declaredSpend (toolDeclaring "t" ToolEffectDeclaration.readFacts))
                "a read-only declaration spends nothing"

            Expect.isEmpty
                (AIToolEffects.declaredSpend (toolDeclaring "t" UndeclaredEffects))
                "an undeclared tool declares no spend"

        testCase "with nothing registered, a deployment does not enforce"
        <| fun () ->
            Expect.isFalse (DeclaredSpend.enforcedBy (ServiceCollection().BuildServiceProvider())) "off by default"
            Expect.isFalse (DeclaredSpend.enforcedBy null) "and a request with no services is not enforced"

            Expect.isTrue
                (DeclaredSpend.enforcedBy ((DeclaredSpend.enforce (ServiceCollection())).BuildServiceProvider()))
                "the registration turns it on"
    ]

let private recordingStressTests =
    testList "recording doubles are safe to write from many threads" [
        testCase "many writers and a concurrent reader neither throw nor lose a row"
        <| fun () ->
            let audit = TestAuditLog()
            let log = audit :> IAuditLog
            let writers = 8
            let perWriter = 500
            let actor = AuditSubject.system "stress"

            let row i =
                ComputeBudgetWarning {
                    ScopeId = scope
                    SubmitterClass = "stress"
                    PeriodKey = "p"
                    Quota = 10M
                    Spent = decimal i
                    Threshold = 0.8M
                    Surface = "stress"
                    ObservedAt = DateTime.UnixEpoch
                }

            let writing =
                [
                    for w in 1..writers ->
                        async {
                            for i in 1..perWriter do
                                let! _ = log.Record(AuditScope.Shard scope, actor, row (w * perWriter + i))
                                ()
                        }
                ]
                |> Async.Parallel
                |> Async.StartAsTask

            let mutable reads = 0
            let mutable last = 0

            while not writing.IsCompleted do
                let n = (kinds audit).Length
                Expect.isGreaterThanOrEqual n last "a later snapshot never holds fewer rows"
                last <- n
                reads <- reads + 1

            writing.Wait()
            Expect.equal (countOf "ComputeBudgetWarning" audit) (writers * perWriter) "every row was kept"
            Expect.isGreaterThan reads 0 "the reader raced the writers"
    ]

[<Tests>]
let tests =
    testList "Phase 451 — compute-budget governance" [
        policyTests
        dispatcherTests
        auditTests
        meteringTests
        storeTests
        fitEnqueueTests
        surfaceVocabularyTests
        declaredSpendTests
        recordingStressTests
    ]