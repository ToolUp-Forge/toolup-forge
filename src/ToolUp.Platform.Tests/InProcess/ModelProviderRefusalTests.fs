// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.InProcess.ModelProviderRefusalTests

open System
open System.Threading
open Expecto
open Fuaran.Compute
open ToolUp.Facts
open ToolUp.Platform
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.Config
open ToolUp.Platform.Infra
open ToolUp.Platform.Infra.Tracing
open ToolUp.Platform.Infra.DataObjectStore
open ToolUp.Platform.Jobs
open ToolUp.Platform.Testing

// ─── A provider's refusal is terminal, not retried ──────────────────────
//
// A model job runs on the in-process scheduler with three attempts and no
// backoff, so a failure the job layer reads as retryable is attempted three
// times and one it reads as terminal is attempted once. The providers are
// the shipped Compute fit provider and scorer, behind a decorator that only
// counts calls, so what is measured is the provider's own refusal reaching
// the job layer, not a stub's.

[<Literal>]
let private Scope = "team-1"

/// The attempts every job here is allowed.
[<Literal>]
let private MaxAttempts = 3

/// A fit provider that counts its `Fit` calls and hands each to `fit`.
type private CountingFitProvider(kind: string, fit: FitRequest -> Async<FitOutcome>) =
    let calls = ref 0

    member _.Calls = Volatile.Read &calls.contents

    interface IModelFitProvider with
        member _.Kind = kind
        member _.ProviderVersion = "counted"
        member _.DeclareGates() = []
        member _.Capabilities = ModelFitProviderCapabilities.none

        member _.Fit request =
            Interlocked.Increment &calls.contents |> ignore
            fit request

/// A score provider that counts its `Predict` calls and hands each to `inner`.
type private CountingScoreProvider(inner: IModelScoreProvider) =
    let calls = ref 0

    member _.Calls = Volatile.Read &calls.contents

    interface IModelScoreProvider with
        member _.Kind = inner.Kind
        member _.ProviderVersion = inner.ProviderVersion
        member _.RequiredInputColumns() = inner.RequiredInputColumns()

        member _.Predict(context, schema, rows) =
            Interlocked.Increment &calls.contents |> ignore
            inner.Predict(context, schema, rows)

/// The Compute provider's stores and the registry its artifacts go into.
type private Host = {
    Datasets: IDatasetStore
    Artifacts: IDataObjectStore
    Provider: ComputeFitModelProvider
    Registry: IModelRegistry
    Audit: TestAuditLog
}

let private freshHost () : Host =
    let dir = TempDir.forRun "provider-refusal"
    let blob = LocalFileStorage.LocalFileStorage(dir.Path) :> IBlobStorage
    let dataObjects = DataObjectStore(blob) :> IDataObjectStore
    let datasets = BlobDatasetStore.create dataObjects
    let audit = TestAuditLog()

    {
        Datasets = datasets
        Artifacts = dataObjects
        Provider = ComputeFitModelProvider(datasets, dataObjects)
        Registry = BlobModelRegistry.create dataObjects audit
        Audit = audit
    }

let private column name dtype role : DatasetColumn = {
    Name = name
    DType = dtype
    Nullable = false
    Role = role
}

/// `x` and a target `y`, with `x` of the given type.
let private schemaWith (xType: DatasetDType) : DatasetSchema = {
    Columns = [
        column "x" xType DatasetColumnRole.Plain
        column "y" DatasetDType.Float DatasetColumnRole.Target
    ]
}

let private seed (host: Host) (datasetId: string) (schema: DatasetSchema) (rows: DatasetRow list) = async {
    match! host.Datasets.Create(Scope, datasetId, schema, rows, "u1", Map.empty, Versioned) with
    | Ok v ->
        return
            ({
                ScopeId = Scope
                DatasetId = datasetId
                Version = v.Version
            }
            : DatasetVersionRef)
    | Error e -> return failtestf "seed failed: %s" (DatasetError.describe e)
}

/// `y = 2 + 3x`, with a residual that alternates in sign, for x = 1..8.
let private training (host: Host) =
    [ 1..8 ]
    |> List.map (fun x -> {
        Cells = [
            DatasetValue.Float(float x)
            DatasetValue.Float(2.0 + 3.0 * float x + (if x % 2 = 0 then 0.25 else -0.25))
        ]
    })
    |> seed host "training" (schemaWith DatasetDType.Float)

let private linear: Transform list = [ Fit(FitSpec.ols "y" [ "x", Col "x" ]) ]

/// A pipeline the Compute provider refuses on every attempt: its column `z`
/// reads a host function, so its bytes are not the same on every host.
let private hostRead: Transform list = [
    Derive("z", Call("hostModel", [ Col "x" ]))
    Fit(FitSpec.ols "y" [ "z", Col "z" ])
]

let private requestFor (vintage: DatasetVersionRef) (pipeline: Transform list) : FitRequest =
    match ComputeFitModelProvider.request vintage pipeline [] SubmitterClass.Human with
    | Ok request -> request
    | Error e -> failtestf "request refused: %s" (ComputeFitRefusal.describe e)

// ─── The job harness ────────────────────────────────────────────────────

let private silentChannel =
    { new INotificationChannel with
        member _.Publish(_, _) = async { return () }
        member _.Subscribe(_, _) = async { return Guid.NewGuid() }
        member _.Unsubscribe(_) = async { return () }
    }

/// Run `payload` as one manual job of `handler` on a scheduler of its own,
/// with `MaxAttempts` attempts and no backoff, and return its run rows once
/// the job has ended (succeeded or dead-lettered). The scheduler is stopped
/// before this returns.
let private runJob (handlerName: string) (handler: IJobHandler) (payload: string) : Async<JobRun list> = async {
    let dir = TempDir.forRun "provider-refusal-jobs"
    let storage = LocalFileStorage.LocalFileStorage(dir.Path) :> IBlobStorage
    let eventStore = InMemoryEventStore.InMemoryEventStore() :> IEventStore
    let store = JobStore.create storage eventStore

    let scheduler =
        JobScheduler.create
            ({
                Store = store
                EventStore = eventStore
                NotificationChannel = silentChannel
                Config = ServerConfig.defaults
                Logger = Logger.silent
                ActivitySink = NoOpActivitySink() :> IActivitySink
            }
            : JobScheduler.SchedulerDeps)
            {
                JobScheduler.SchedulerOptions.defaults with
                    DistributedLock = Some(InProcessDistributedLock.create ())
            }

    try
        let jobs = scheduler :> IJobScheduler
        jobs.RegisterHandler(handlerName, handler)

        let registration: JobRegistration = {
            ScopeId = Scope
            Handler = handlerName
            Payload = payload
            Trigger = Manual
            Idempotency = None
            RetryPolicy = {
                JobRetryPolicy.defaults with
                    MaxAttempts = MaxAttempts
                    InitialBackoff = TimeSpan.Zero
                    MaxBackoff = TimeSpan.Zero
            }
            ShardKey = None
            Precision = Minute
            CreatedBy = "test"
            Tags = Map.empty
        }

        match! jobs.Schedule registration with
        | Error e -> return failtestf "schedule failed: %A" e
        | Ok(Scheduled jobId | Coalesced jobId) ->
            match! jobs.TriggerOnce(Scope, jobId, UserId "test") with
            | Error e -> return failtestf "trigger failed: %A" e
            | Ok() ->
                let runs () =
                    store.GetRecentRuns(Scope, jobId, 20) |> Async.RunSynchronously

                let ended () =
                    match runs () |> List.tryHead with
                    | Some run -> run.Status = DeadLettered || run.Status = Succeeded
                    | None -> false

                let! settled =
                    Clock.waitUntil Clock.system (TimeSpan.FromMilliseconds 25.0) Recording.defaultBackstop ended

                Expect.isTrue settled "the job ended"
                return runs ()
    finally
        use window = new CancellationTokenSource(Recording.defaultBackstop)
        scheduler.StopAsync window.Token |> Async.AwaitTask |> Async.RunSynchronously
}

/// The highest attempt the job reached, and its last run.
let private lastOf (runs: JobRun list) : int * JobRun =
    let last = runs |> List.maxBy _.Attempt
    last.Attempt, last

// ─── Fit jobs ───────────────────────────────────────────────────────────

let private fitJob (provider: IModelFitProvider) (host: Host) (request: FitRequest) =
    let handler =
        ModelFitJobHandler.create (ModelFitProviderRegistry [ provider ]) host.Audit Logger.silent

    runJob ModelFitJobHandler.HandlerName handler (JobPayload.serialise request)

let private fitTests =
    testList "fit jobs" [
        testCaseAsync
            "a deterministic refusal by the Compute provider fails the fit job once, by name, and is not retried"
        <| async {
            let host = freshHost ()
            let! vintage = training host
            let compute = host.Provider :> IModelFitProvider
            let counted = CountingFitProvider(compute.Kind, compute.Fit)
            let! runs = fitJob counted host (requestFor vintage hostRead)
            let attempt, last = lastOf runs

            Expect.equal counted.Calls 1 "the provider was asked once"
            Expect.equal attempt 1 "the job ended on its first attempt"
            Expect.equal last.Status DeadLettered "and ended terminally, with attempts to spare"

            let reason = ComputeFitRefusal.describe (ComputeFitRefusal.NotExact "z")

            Expect.stringContains
                (last.Error |> Option.defaultValue "")
                reason
                "the provider's reason reaches the job's failure text unchanged"
        }

        testCaseAsync "a Compute fit that cannot read its vintage is still retried"
        <| async {
            let host = freshHost ()
            let! vintage = training host
            let compute = host.Provider :> IModelFitProvider
            let counted = CountingFitProvider(compute.Kind, compute.Fit)

            let missing = {
                requestFor vintage linear with
                    DatasetVersion = { vintage with DatasetId = "not-there" }
            }

            let! runs = fitJob counted host missing
            let attempt, last = lastOf runs

            Expect.equal counted.Calls MaxAttempts "the provider was asked on every attempt"
            Expect.equal attempt MaxAttempts "the job used every attempt"
            Expect.equal last.Status DeadLettered "and dead-lettered after the last"
        }

        testCaseAsync "a provider that raises anything else is retried, exactly as before"
        <| async {
            let host = freshHost ()
            let! vintage = training host

            let failing =
                CountingFitProvider("test.transient", (fun _ -> async { return raise (exn "the worker went away") }))

            let! runs =
                fitJob failing host {
                    requestFor vintage linear with
                        ProviderKind = "test.transient"
                }

            let attempt, last = lastOf runs

            Expect.equal failing.Calls MaxAttempts "the provider was asked on every attempt"
            Expect.equal attempt MaxAttempts "the job used every attempt"
            Expect.stringContains (last.Error |> Option.defaultValue "") "the worker went away" "naming the failure"
        }

        testCaseAsync "a provider's refusal is reported as refused by the envelope, and its cause rides inside"
        <| async {
            let host = freshHost ()
            let! vintage = training host
            let compute = host.Provider :> IModelFitProvider
            let request = requestFor vintage hostRead

            let! raised = async {
                try
                    let! _ = compute.Fit request
                    return None
                with ex ->
                    return Some ex
            }

            match raised with
            | Some(:? ModelProviderRefusedException as refused) ->
                Expect.equal
                    refused.InnerException
                    (ComputeFitRefused(ComputeFitRefusal.NotExact "z"))
                    "the typed refusal is the cause"
            | other -> failtestf "expected a refusal; got %A" other

            match! ModelFitEnvelope.runFit (ModelFitProviderRegistry [ compute ]) host.Audit request with
            | Error(ModelFitError.ProviderRefused(kind, reason)) ->
                Expect.equal kind ComputeFitModelProvider.Kind "the refusing provider is named"
                Expect.equal reason (ComputeFitRefusal.describe (ComputeFitRefusal.NotExact "z")) "with its reason"

                Expect.equal
                    (ModelFitJobHandler.failureOf (ModelFitError.ProviderRefused(kind, reason)))
                    (RunFailure.Terminal(ModelFitError.describe (ModelFitError.ProviderRefused(kind, reason))))
                    "and the job layer reads it as terminal"
            | other -> failtestf "expected ProviderRefused; got %A" other
        }
    ]

// ─── External fits ──────────────────────────────────────────────────────

/// A dispatcher that refuses every submission with `error`.
let private refusingDispatcher (error: ExternalComputeError) =
    { new IExternalComputeDispatcher with
        member _.Backend = "test"
        member _.Submit(_, _) = async { return Error error }
        member _.Poll _ = async { return failwith "nothing was submitted" }
        member _.Cancel _ = async { return () }
        member _.Capabilities = BackendCapabilities.none
    }

let private externalProvider (host: Host) (dispatcher: IExternalComputeDispatcher) (envelopes: string list) =
    ExternalModelFitProvider(
        dispatcher,
        host.Datasets,
        ExternalFitCompletionRegistry(),
        ExternalFitOptions.create "test.worker" "1.0.0"
        |> ExternalFitOptions.withAcceptedEnvelopes envelopes
    )
    :> IModelFitProvider

let private externalTests =
    testList "external fits" [
        testCaseAsync "a failure the external binding rules out for retry is the provider's refusal"
        <| async {
            let host = freshHost ()
            let! vintage = training host

            let provider =
                externalProvider host (refusingDispatcher (ExternalComputeError.retriable "unused")) [ "modelfit/v0" ]

            let request = {
                requestFor vintage linear with
                    ProviderKind = provider.Kind
            }

            match! ModelFitEnvelope.runFit (ModelFitProviderRegistry [ provider ]) host.Audit request with
            | Error(ModelFitError.ProviderRefused(_, reason)) ->
                Expect.stringContains reason "does not accept work-spec envelope" "the binding's own description"
            | other -> failtestf "expected ProviderRefused; got %A" other
        }

        testCaseAsync "a failure the backend says may clear is still the provider's failure"
        <| async {
            let host = freshHost ()
            let! vintage = training host

            let provider =
                externalProvider host (refusingDispatcher (ExternalComputeError.retriable "the backend is busy")) [
                    ModelFitWorkSpec.Kind
                ]

            let request = {
                requestFor vintage linear with
                    ProviderKind = provider.Kind
            }

            match! ModelFitEnvelope.runFit (ModelFitProviderRegistry [ provider ]) host.Audit request with
            | Error(ModelFitError.ProviderFailed(_, message)) ->
                Expect.stringContains message "the backend is busy" "the backend's own message"
            | other -> failtestf "expected ProviderFailed; got %A" other
        }
    ]

// ─── Scoring jobs ───────────────────────────────────────────────────────

/// Fit `linear` on the training vintage, register it and approve it.
let private approvedArtifact (host: Host) = async {
    let! vintage = training host
    let fits = ModelFitProviderRegistry [ host.Provider :> IModelFitProvider ]

    match! ModelFitEnvelope.runFit fits host.Audit (requestFor vintage linear) with
    | Error e -> return failtestf "fit failed: %s" (ModelFitError.describe e)
    | Ok outcome ->
        match! host.Registry.Register(Scope, outcome, "u1", Map.empty, "") with
        | Error e -> return failtestf "register failed: %s" (ModelRegistryError.describe e)
        | Ok artifact ->
            match!
                host.Registry.TransitionStatus(
                    Scope,
                    artifact.CompositeKey.Hash,
                    ModelArtifactStatus.Approved,
                    Owner,
                    UserId "alice"
                )
            with
            | Ok approved -> return approved
            | Error e -> return failtestf "approval failed: %s" (ModelRegistryError.describe e)
}

let private scoreJob (provider: IModelScoreProvider) (host: Host) (artifact: ModelArtifact) (input: DatasetVersionRef) =
    let scorer =
        ModelScorer.create
            (ModelScoreProviderRegistry [ provider ])
            host.Datasets
            host.Audit
            ModelScorePolicy.approvedOnly

    let handler = ModelScoringJobHandler.create host.Registry scorer Logger.silent

    let request: ScoreJobRequest = {
        ScopeId = Scope
        ArtifactKeyHash = artifact.CompositeKey.Hash
        Input = input
        OutputDatasetId = "scored"
        ScoredBy = "u1"
    }

    runJob ModelScoringJobHandler.HandlerName handler (JobPayload.serialise request)

/// A score provider that raises on every `Predict`.
let private raisingScorer (kind: string) =
    { new IModelScoreProvider with
        member _.Kind = kind
        member _.ProviderVersion = "1"
        member _.RequiredInputColumns() = []
        member _.Predict(_, _, _) = async { return raise (exn "the scorer went away") }
    }

let private scoringTests =
    testList "scoring jobs" [
        testCaseAsync "a deterministic refusal by the Compute scorer fails the scoring job once, by name"
        <| async {
            let host = freshHost ()
            let! artifact = approvedArtifact host

            // An integer the kernel's integer column cannot hold: refused on
            // every attempt, by the provider, naming the column.
            let! input =
                seed host "too-wide" (schemaWith DatasetDType.Int) [
                    {
                        Cells = [ DatasetValue.Int 5_000_000_000L; DatasetValue.Float 0.0 ]
                    }
                ]

            let counted = CountingScoreProvider(host.Provider :> IModelScoreProvider)
            let! runs = scoreJob counted host artifact input
            let attempt, last = lastOf runs

            Expect.equal counted.Calls 1 "the scorer was asked once"
            Expect.equal attempt 1 "the job ended on its first attempt"
            Expect.equal last.Status DeadLettered "and ended terminally, with attempts to spare"

            Expect.stringContains
                (last.Error |> Option.defaultValue "")
                (ComputeFitRefusal.describe (ComputeFitRefusal.ValueOutOfRange "x"))
                "the provider's reason reaches the job's failure text unchanged"
        }

        testCaseAsync "a scorer that raises anything else is retried, exactly as before"
        <| async {
            let host = freshHost ()
            let! artifact = approvedArtifact host
            let! input = training host
            let counted = CountingScoreProvider(raisingScorer ComputeFitModelProvider.Kind)
            let! runs = scoreJob counted host artifact input
            let attempt, last = lastOf runs

            Expect.equal counted.Calls MaxAttempts "the scorer was asked on every attempt"
            Expect.equal attempt MaxAttempts "the job used every attempt"
            Expect.stringContains (last.Error |> Option.defaultValue "") "the scorer went away" "naming the failure"
        }

        testCaseAsync "a scorer that raises a refusal fails the scoring job once"
        <| async {
            let host = freshHost ()
            let! artifact = approvedArtifact host
            let! input = training host

            let refusing =
                { new IModelScoreProvider with
                    member _.Kind = ComputeFitModelProvider.Kind
                    member _.ProviderVersion = "1"
                    member _.RequiredInputColumns() = []

                    member _.Predict(_, _, _) = async {
                        return raise (ModelProviderRefusedException "this model is not scored here")
                    }
                }

            let counted = CountingScoreProvider refusing
            let! runs = scoreJob counted host artifact input
            let attempt, last = lastOf runs

            Expect.equal counted.Calls 1 "the scorer was asked once"
            Expect.equal attempt 1 "the job ended on its first attempt"

            Expect.stringContains
                (last.Error |> Option.defaultValue "")
                "this model is not scored here"
                "with the provider's reason"
        }
    ]

let tests =
    testList "ModelProviderRefusal — a provider's refusal is terminal, not retried" [
        fitTests
        externalTests
        scoringTests
    ]