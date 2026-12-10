// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

namespace ToolUp.Facts

open Fuaran.Facts
open System
open Microsoft.Extensions.DependencyInjection
open ToolUp.Platform
open ToolUp.Platform.Grounding
open ToolUp.Platform.Infra
open ToolUp.Platform.Jobs
open ToolUp.Platform.VectorKnowledgeTypes

// ─── A fact-slice vintage ──────────────────────────────────────────────
//
// A model reads a dataset version; a deployment's data are facts. A
// fact-slice vintage is the bridge: one metric over one subject branch and
// one period range, read from `IFactStore` at an as-of rule, judged by the
// disclosure gate, and written to `IDatasetStore` as a columnar version.
//
// **Its identity is a pure function of its inputs.** The address is a digest
// over the slice spec, the as-of rule, the sorted ids of the facts it holds
// and the withheld count with its policies. Re-materialising a slice whose
// address equals the latest version's returns that version and writes
// nothing — the dataset store alone would mint a new version over the same
// content blob, which is not "unchanged". A revised input (a supersession)
// changes an id, so the address moves and the new version names what changed.
//
// **The gate decides what a vintage holds.** The rows leave the fact base for
// a store nothing re-gates, so the slice is asked at the `FactExport` door,
// for the principal the read runs as. A withheld fact is ABSENT, never
// interpolated: the version records the count and the policies (never the
// id or the value), and is labelled partial.
//
// **Labels follow the facts.** A `Restricted` fact the gate admitted labels
// the version with its policy; a partial slice is labelled partial. Labels
// ride the store's label sidecar, so a fit over the vintage reaches them
// through the dataset version its composite key names.

/// The transaction-time rule a slice is read at.
[<RequireQualifiedAccess>]
type FactSliceAsOf =
    /// The fact base as it stands when the slice is materialised.
    | Current
    /// The fact base as it stood at a fixed instant (law L4).
    | At of DateTime
    /// The fact base at the close of a UTC day, the browse's close-of-day rule.
    | CloseOfDay of day: DateTime

/// What a slice reads: one metric, one subject branch, the facts whose
/// period overlaps `[PeriodFrom, PeriodTo)`, optionally one method's
/// lineage, at one as-of rule.
type FactSliceSpec = {
    Metric: string
    Subjects: SubjectBranch
    PeriodFrom: DateTime
    PeriodTo: DateTime
    /// One method's lineage. `None` is the store's own selection: the
    /// metric's canonical method where one is declared.
    Method: MethodRef option
    AsOf: FactSliceAsOf
}

/// A slice bound to the dataset its vintages are versions of.
type FactSliceVintageBinding = {
    DatasetId: string
    Spec: FactSliceSpec
}

/// What changed between a vintage and the one before it, by fact id.
type FactSliceChange = {
    /// Facts the new vintage holds that the previous one did not, other
    /// than revisions.
    Added: string list
    /// Facts the previous vintage held that the new one does not, other
    /// than revisions.
    Removed: string list
    /// Revisions, as (previous id, new id): the same lineage — subject,
    /// metric, period and method — held at a different fact.
    Revised: (string * string) list
}

/// What materialising a slice came to.
[<RequireQualifiedAccess>]
type FactSliceVintageOutcome =
    /// A new version, and what changed since the previous one (everything
    /// is `Added` for a dataset's first version).
    | Minted of version: DatasetVersion * change: FactSliceChange
    /// The latest version already holds this content; nothing was written.
    | Unchanged of version: DatasetVersion

/// Why a slice was not materialised.
[<RequireQualifiedAccess>]
type FactSliceVintageError =
    /// The binding is malformed (`FactSliceVintage.malformed`).
    | Malformed of reason: string
    /// The fact store could not answer.
    | FactRead of FactStoreError
    /// A fact the slice holds carries no scalar value, which a column of
    /// decimals cannot hold without inventing one.
    | NotScalar of factId: string
    /// The dataset store refused the version.
    | DatasetWrite of DatasetError

module FactSliceVintageError =
    let describe =
        function
        | FactSliceVintageError.Malformed reason -> "malformed fact-slice binding: " + reason
        | FactSliceVintageError.FactRead fault -> "the slice could not be read: " + FactStoreError.describe fault
        | FactSliceVintageError.NotScalar factId ->
            sprintf "fact %s carries no scalar value, so the slice cannot hold it as a column" factId
        | FactSliceVintageError.DatasetWrite e -> "the vintage could not be written: " + DatasetError.describe e

[<RequireQualifiedAccess>]
module FactSliceVintage =

    /// Version metadata: the vintage's address.
    [<Literal>]
    let AddressKey = "factSlice.address"

    /// Version metadata: the slice spec, as the address reads it.
    [<Literal>]
    let SpecKey = "factSlice.spec"

    /// Version metadata: the as-of rule, as the address reads it.
    [<Literal>]
    let AsOfKey = "factSlice.asOf"

    /// Version metadata: the instant the slice was read.
    [<Literal>]
    let ReadAtKey = "factSlice.readAt"

    /// Version metadata: the held fact ids, sorted, comma-separated.
    [<Literal>]
    let InputsKey = "factSlice.inputs"

    /// Version metadata: how many facts the gate withheld.
    [<Literal>]
    let WithheldKey = "factSlice.withheld"

    /// Version metadata: the policies the withheld facts were denied under.
    [<Literal>]
    let WithheldPoliciesKey = "factSlice.withheldPolicies"

    /// Version metadata: what changed since the previous version.
    [<Literal>]
    let ChangeKey = "factSlice.change"

    /// The label a vintage missing withheld facts carries.
    [<Literal>]
    let PartialTag = "fact-slice:partial"

    /// The prefix of the label a `Restricted` input carries, before its policy.
    [<Literal>]
    let RestrictedTagPrefix = "fact-disclosure:restricted:"

    /// The door a slice is judged at.
    let Surface: FactEgressSurface = FactExport

    let private instantText (t: DateTime) =
        DateTime.SpecifyKind(t, DateTimeKind.Utc).ToString("o", Globalization.CultureInfo.InvariantCulture)

    /// The as-of rule as the address reads it: `Current` is the rule, not the
    /// instant it was read at, so an unchanged slice keeps its address.
    let asOfText (asOf: FactSliceAsOf) : string =
        match asOf with
        | FactSliceAsOf.Current -> "current"
        | FactSliceAsOf.At t -> "at:" + instantText t
        | FactSliceAsOf.CloseOfDay day -> "close-of-day:" + FactBrowseApi.dayText day

    /// The transaction-time instant the rule reads at; `None` is now.
    let asOfInstant (asOf: FactSliceAsOf) : DateTime option =
        match asOf with
        | FactSliceAsOf.Current -> None
        | FactSliceAsOf.At t -> Some t
        | FactSliceAsOf.CloseOfDay day -> Some(FactBrowseApi.closeOfDay day)

    /// The slice spec as the address reads it, one clause per field.
    let specText (spec: FactSliceSpec) : string =
        String.concat "|" [
            "metric=" + spec.Metric
            "hierarchy=" + spec.Subjects.Hierarchy
            "prefix="
            + (spec.Subjects.PathPrefix
               |> Option.map (String.concat ">")
               |> Option.defaultValue "*")
            "level=" + (spec.Subjects.Level |> Option.map string |> Option.defaultValue "*")
            "from=" + instantText spec.PeriodFrom
            "to=" + instantText spec.PeriodTo
            "method="
            + (spec.Method |> Option.map Fact.methodIdentity |> Option.defaultValue "*")
        ]

    /// The vintage's address: a digest over the spec, the as-of rule, the
    /// held fact ids in ordinal order and the withheld record.
    let address
        (spec: FactSliceSpec)
        (heldIds: string list)
        (withheldCount: int)
        (withheldPolicies: string list)
        : string =
        CanonicalFrame.digest [
            yield "fact-slice-vintage"
            yield specText spec
            yield asOfText spec.AsOf
            yield! heldIds |> List.sortWith (fun a b -> String.CompareOrdinal(a, b))
            yield sprintf "withheld=%d" withheldCount
            yield!
                withheldPolicies
                |> List.distinct
                |> List.sortWith (fun a b -> String.CompareOrdinal(a, b))
        ]

    /// The read a slice makes.
    let query (spec: FactSliceSpec) : FactQuery = {
        FactQuery.all with
            SubjectBranch = Some spec.Subjects
            Metric = Some(MetricRef spec.Metric)
            Method = spec.Method
            PeriodOverlaps =
                Some {
                    From = Instant.ofDateTime spec.PeriodFrom
                    To = Instant.ofDateTime spec.PeriodTo
                    Label = None
                }
            AsOf = asOfInstant spec.AsOf
    }

    /// What is wrong with `bindings` as written, each a sentence. Empty when
    /// each is well formed and no dataset is bound twice.
    let malformed (bindings: FactSliceVintageBinding list) : string list = [
        for binding in bindings do
            let name = sprintf "the fact-slice binding of dataset '%s'" binding.DatasetId

            if String.IsNullOrWhiteSpace binding.DatasetId then
                "a fact-slice binding names no dataset"

            if String.IsNullOrWhiteSpace binding.Spec.Metric then
                sprintf "%s names no metric" name

            if String.IsNullOrWhiteSpace binding.Spec.Subjects.Hierarchy then
                sprintf "%s names no subject hierarchy" name

            if binding.Spec.PeriodFrom >= binding.Spec.PeriodTo then
                sprintf "%s has a period range that is empty or reversed" name

        for datasetId, count in bindings |> List.countBy _.DatasetId do
            if count > 1 then
                sprintf "dataset '%s' is bound to %d fact slices; a dataset holds the vintages of one" datasetId count
    ]

    /// The columns of every vintage: one row per held fact. Transaction time
    /// is not a column: it is the store's clock, not the fact's content, and
    /// a column of it would let two clones holding the same facts write
    /// different bytes under one address.
    let schema: DatasetSchema = {
        Columns = [
            {
                Name = "fact_id"
                DType = DatasetDType.Text
                Nullable = false
                Role = DatasetColumnRole.Plain
            }
            {
                Name = "subject"
                DType = DatasetDType.Categorical
                Nullable = false
                Role = DatasetColumnRole.PanelUnit
            }
            {
                Name = "period_from"
                DType = DatasetDType.Timestamp
                Nullable = false
                Role = DatasetColumnRole.PanelPeriod
            }
            {
                Name = "period_to"
                DType = DatasetDType.Timestamp
                Nullable = false
                Role = DatasetColumnRole.Plain
            }
            {
                Name = "value"
                DType = DatasetDType.Decimal
                Nullable = false
                Role = DatasetColumnRole.Target
            }
            {
                Name = "method"
                DType = DatasetDType.Text
                Nullable = false
                Role = DatasetColumnRole.Plain
            }
        ]
    }

    let private stamp (t: DateTime) =
        DatasetValue.Timestamp(DateTimeOffset(DateTime.SpecifyKind(t, DateTimeKind.Utc)))

    let private rowOf (fact: Fact) : Result<DatasetRow, FactSliceVintageError> =
        let digits =
            match fact.Value with
            | Scalar d -> DatasetDecimal.tryParse d.Text
            | _ -> None

        match digits with
        | None -> Error(FactSliceVintageError.NotScalar fact.FactId)
        | Some digits ->
            Ok {
                Cells = [
                    DatasetValue.Text fact.FactId
                    DatasetValue.Categorical(Fact.subjectRendering fact.Subject)
                    stamp (Instant.toDateTime fact.Period.From)
                    stamp (Instant.toDateTime fact.Period.To)
                    DatasetValue.Decimal digits
                    DatasetValue.Text(Fact.methodIdentity fact.Method)
                ]
            }

    /// The labels the held facts carry: each admitted `Restricted` policy,
    /// and the partial label when the gate withheld any fact.
    let labels (held: Fact list) (withheldCount: int) : DataProvenanceLabel list =
        let restricted =
            held
            |> List.choose (fun f ->
                match f.Disclosure with
                | Disclosure.Restricted policyRef ->
                    Some(DataProvenanceLabel.Classified(RestrictedTagPrefix + policyRef))
                | Disclosure.Surfaceable
                | Disclosure.Internal -> None)
            |> List.sortBy DataProvenanceLabel.key

        let partial =
            if withheldCount > 0 then
                [ DataProvenanceLabel.Classified PartialTag ]
            else
                []

        DataProvenanceLabel.union restricted partial

    let private idsOf (metadata: Map<string, string>) : string list =
        match Map.tryFind InputsKey metadata with
        | Some text when text <> "" -> text.Split ',' |> List.ofArray
        | _ -> []

    let private lineageOf (f: Fact) =
        f.Subject, f.Metric, f.Period, Fact.methodIdentity f.Method

    /// What changed from the previous vintage's ids to `held`. A removed id
    /// whose fact shares a held fact's lineage is a revision of it.
    let private changeFrom
        (store: IFactStore)
        (scope: ResolvedScope)
        (previous: string list)
        (held: Fact list)
        : Async<Result<FactSliceChange, FactStoreError>> =
        async {
            let previousSet = Set.ofList previous
            let heldIds = held |> List.map _.FactId |> Set.ofList
            let added = held |> List.filter (fun f -> not (previousSet.Contains f.FactId))
            let removedIds = previous |> List.filter (heldIds.Contains >> not)

            let! removed =
                removedIds
                |> List.map (fun id -> async {
                    let! read = store.Get(scope, id)
                    return read |> Result.map (fun fact -> id, fact)
                })
                |> Async.Sequential

            match
                removed
                |> Array.tryPick (function
                    | Error e -> Some e
                    | Ok _ -> None)
            with
            | Some fault -> return Error fault
            | None ->
                let addedByLineage =
                    added |> List.map (fun f -> lineageOf f, f.FactId) |> Map.ofList

                let revised =
                    removed
                    |> Array.choose (function
                        | Ok(id, Some fact) ->
                            addedByLineage
                            |> Map.tryFind (lineageOf fact)
                            |> Option.map (fun next -> id, next)
                        | _ -> None)
                    |> List.ofArray

                let revisedFrom = revised |> List.map fst |> Set.ofList
                let revisedTo = revised |> List.map snd |> Set.ofList

                return
                    Ok {
                        Added =
                            added
                            |> List.map _.FactId
                            |> List.filter (revisedTo.Contains >> not)
                            |> List.sort
                        Removed = removedIds |> List.filter (revisedFrom.Contains >> not) |> List.sort
                        Revised = revised |> List.sort
                    }
        }

    /// The change as one metadata value.
    let changeText (change: FactSliceChange) : string =
        let ids (xs: string list) = String.concat "," xs

        sprintf
            "added=%s;removed=%s;revised=%s"
            (ids change.Added)
            (ids change.Removed)
            (change.Revised |> List.map (fun (a, b) -> a + ">" + b) |> ids)

    /// Materialise `binding` in `scope`, read as `principal`: the latest
    /// version when it already holds this content, else a new version naming
    /// what changed. `now` stamps the read.
    let materialise
        (store: IFactStore)
        (gate: IFactDisclosureGate)
        (datasets: IDatasetStore)
        (now: unit -> DateTime)
        (scope: ResolvedScope)
        (principal: string)
        (binding: FactSliceVintageBinding)
        : Async<Result<FactSliceVintageOutcome, FactSliceVintageError>> =
        async {
            match malformed [ binding ] with
            | reason :: _ -> return Error(FactSliceVintageError.Malformed reason)
            | [] ->
                let readAt = now ()

                match! store.Query(scope, query binding.Spec) with
                | Error fault -> return Error(FactSliceVintageError.FactRead fault)
                | Ok facts ->
                    let! verdicts =
                        match facts with
                        | [] -> async { return Map.empty }
                        | _ -> gate.Check(scope, principal, Surface, facts |> List.map _.FactId)

                    let verdictOf (f: Fact) =
                        verdicts
                        |> Map.tryFind f.FactId
                        |> Option.defaultValue (FactNotDisclosable "unjudged")

                    let held = facts |> List.filter (fun f -> verdictOf f = FactDisclosable)

                    let withheldPolicies =
                        facts
                        |> List.choose (fun f ->
                            match verdictOf f with
                            | FactNotDisclosable policy -> Some policy
                            | FactDisclosable -> None)

                    let withheldCount = List.length withheldPolicies

                    let ordered =
                        held
                        |> List.sortWith (fun a b ->
                            match
                                String.CompareOrdinal(Fact.subjectRendering a.Subject, Fact.subjectRendering b.Subject)
                            with
                            | 0 ->
                                match
                                    compare (Instant.toDateTime a.Period.From) (Instant.toDateTime b.Period.From)
                                with
                                | 0 -> String.CompareOrdinal(a.FactId, b.FactId)
                                | c -> c
                            | c -> c)

                    let heldIds =
                        ordered
                        |> List.map _.FactId
                        |> List.sortWith (fun a b -> String.CompareOrdinal(a, b))

                    let addr = address binding.Spec heldIds withheldCount withheldPolicies

                    let! latest = datasets.GetLatest(scope.ScopeId, binding.DatasetId)

                    match latest with
                    | Ok version when Map.tryFind AddressKey version.Metadata = Some addr ->
                        return Ok(FactSliceVintageOutcome.Unchanged version)
                    | Error e when e <> DatasetError.NotFound -> return Error(FactSliceVintageError.DatasetWrite e)
                    | _ ->
                        let rows =
                            ordered
                            |> List.fold
                                (fun acc f ->
                                    match acc, rowOf f with
                                    | Ok rows, Ok row -> Ok(row :: rows)
                                    | Error e, _
                                    | _, Error e -> Error e)
                                (Ok [])
                            |> Result.map List.rev

                        match rows with
                        | Error e -> return Error e
                        | Ok rows ->
                            let previous =
                                match latest with
                                | Ok version -> idsOf version.Metadata
                                | Error _ -> []

                            match! changeFrom store scope previous ordered with
                            | Error fault -> return Error(FactSliceVintageError.FactRead fault)
                            | Ok change ->
                                let metadata =
                                    Map.ofList [
                                        AddressKey, addr
                                        SpecKey, specText binding.Spec
                                        AsOfKey, asOfText binding.Spec.AsOf
                                        ReadAtKey, instantText readAt
                                        InputsKey, String.concat "," heldIds
                                        WithheldKey, string withheldCount
                                        WithheldPoliciesKey,
                                        withheldPolicies
                                        |> List.distinct
                                        |> List.sortWith (fun a b -> String.CompareOrdinal(a, b))
                                        |> String.concat ","
                                        ChangeKey, changeText change
                                    ]
                                    |> DataProvenanceLabels.writeInto (labels ordered withheldCount)

                                match!
                                    datasets.Create(
                                        scope.ScopeId,
                                        binding.DatasetId,
                                        schema,
                                        rows,
                                        principal,
                                        metadata,
                                        Versioned
                                    )
                                with
                                | Error e -> return Error(FactSliceVintageError.DatasetWrite e)
                                | Ok version -> return Ok(FactSliceVintageOutcome.Minted(version, change))
        }

/// What a fact-slice vintage job carries: the dataset whose binding to run.
type FactSliceVintageJobPayload = { DatasetId: string }

/// The job that materialises a bound slice, and the trigger that enqueues it
/// when a table carrying the slice's metric commits. A deployment may also
/// schedule the job on a cadence (`registrationFor` with a cron trigger):
/// an unchanged slice mints nothing, so a cadence costs a read, not a version.
[<RequireQualifiedAccess>]
module FactSliceVintageJob =

    /// The scheduler handler name.
    [<Literal>]
    let HandlerName = "_facts.slice-vintage"

    /// The principal the trigger schedules as, which the job reads the slice
    /// for at the gate.
    [<Literal>]
    let Actor = "fact-slice-vintage-trigger"

    /// The job for one binding under `trigger`. Idempotency keys on the
    /// dataset and `cause`, so a replayed cause coalesces.
    let registrationFor (scopeId: string) (datasetId: string) (cause: string) (trigger: Trigger) : JobRegistration = {
        ScopeId = scopeId
        Handler = HandlerName
        Payload = JobPayload.serialise { DatasetId = datasetId }
        Trigger = trigger
        Idempotency =
            Some {
                Key =
                    sprintf
                        "fact-slice-%s"
                        ((CanonicalFrame.digest [ "fact-slice-trigger"; datasetId; cause ]).Substring(0, 24))
                TtlSeconds = 3600
            }
        RetryPolicy = JobRetryPolicy.defaults
        ShardKey = Some datasetId
        Precision = JobPrecision.Minute
        CreatedBy = Actor
        Tags = Map.ofList [ "origin", "fact-slice-vintage"; "dataset", datasetId ]
    }

    /// The bindings a committed table moves: those whose metric the table
    /// carries in the slice's hierarchy.
    let watching
        (tables: IFactTableRegistry option)
        (bindings: FactSliceVintageBinding list)
        (tableId: string)
        : FactSliceVintageBinding list =
        match tables |> Option.bind (fun registry -> registry.TryGetTable tableId) with
        | None -> []
        | Some table ->
            let metrics = FactTableDefinition.metrics table |> Set.ofList

            bindings
            |> List.filter (fun b -> b.Spec.Subjects.Hierarchy = table.Hierarchy && metrics.Contains b.Spec.Metric)

    /// The job: materialise the payload's binding under the job's resolved
    /// scope, read as the principal the job runs as, and hand every version
    /// it mints to `minted`. An unchanged slice mints nothing and hands on
    /// nothing.
    let job
        (bindings: FactSliceVintageBinding list)
        (store: IFactStore)
        (gate: IFactDisclosureGate)
        (datasets: IDatasetStore)
        (now: unit -> DateTime)
        (minted: ResolvedScope -> FactSliceVintageBinding -> DatasetVersion -> Async<unit>)
        : RunJob<FactSliceVintageJobPayload> =
        RunJob.ofPayload HandlerName (fun ctx payload -> async {
            match bindings |> List.tryFind (fun b -> b.DatasetId = payload.DatasetId) with
            | None ->
                return Error(RunFailure.Terminal(sprintf "no fact slice is bound to dataset '%s'" payload.DatasetId))
            | Some _ when ctx.Scope.IsAnonymous ->
                return
                    Error(
                        RunFailure.Terminal
                            "a fact-slice vintage job must run under a resolved scope; this one runs anonymous"
                    )
            | Some binding ->
                match!
                    FactSliceVintage.materialise store gate datasets now ctx.Scope ctx.AccessContext.UserId binding
                with
                | Ok(FactSliceVintageOutcome.Minted(version, _)) ->
                    do! minted ctx.Scope binding version
                    return Ok()
                | Ok(FactSliceVintageOutcome.Unchanged _) -> return Ok()
                | Error(FactSliceVintageError.FactRead _ as e)
                | Error(FactSliceVintageError.DatasetWrite(DatasetError.StorageFailure _) as e) ->
                    return Error(RunFailure.Retryable(FactSliceVintageError.describe e))
                | Error e -> return Error(RunFailure.Terminal(FactSliceVintageError.describe e))
        })

    /// Register the job handler with the composed scheduler at startup, when
    /// a scheduler, a dataset store, a fact store and its gate are composed;
    /// `minted` is told of each version the job mints, with the scheduler
    /// and the logger the job runs with.
    let hostedService
        (bindings: FactSliceVintageBinding list)
        (minted: IJobScheduler -> ILogger -> ResolvedScope -> FactSliceVintageBinding -> DatasetVersion -> Async<unit>)
        (sp: IServiceProvider)
        : Microsoft.Extensions.Hosting.IHostedService =
        { new Microsoft.Extensions.Hosting.IHostedService with
            member _.StartAsync(_ct) =
                match
                    sp.GetService(typeof<IJobScheduler>),
                    sp.GetService(typeof<IDatasetStore>),
                    sp.GetService(typeof<IFactStore>),
                    sp.GetService(typeof<IFactDisclosureGate>)
                with
                | (:? IJobScheduler as scheduler),
                  (:? IDatasetStore as datasets),
                  (:? IFactStore as store),
                  (:? IFactDisclosureGate as gate) ->
                    let logger = sp.GetRequiredService<ILogger>()

                    scheduler.RegisterHandler(
                        HandlerName,
                        RunJob.handler
                            logger
                            (job bindings store gate datasets (fun () -> DateTime.UtcNow) (minted scheduler logger))
                    )
                | _ -> ()

                Threading.Tasks.Task.CompletedTask

            member _.StopAsync(_ct) = Threading.Tasks.Task.CompletedTask
        }

    /// `inner`, enqueueing the job of every binding a successful commit
    /// moves, under the commit's resolved scope. A refusal on the path is
    /// logged at Warning with the dataset and the table, and never reaches
    /// the commit.
    let decorate
        (bindings: FactSliceVintageBinding list)
        (tables: unit -> IFactTableRegistry option)
        (scheduler: unit -> IJobScheduler option)
        (logger: ILogger)
        (inner: IFactTableWriter)
        : IFactTableWriter =

        let refused (datasetId: string) (table: string) (reason: string) =
            logger.Warn(sprintf "[FactSliceVintage] dataset '%s' on a commit of table '%s': %s" datasetId table reason)

        let enqueue (scope: ResolvedScope) (table: string) (runId: string) (binding: FactSliceVintageBinding) = async {
            match scheduler () with
            | None -> refused binding.DatasetId table "no IJobScheduler is composed, so the vintage was not enqueued"
            | Some jobs ->
                let registration =
                    registrationFor scope.ScopeId binding.DatasetId (table + "/" + string runId) Trigger.Manual

                match! GroundedNarrativeTrigger.scheduleAndFire jobs scope Actor registration with
                | GroundedNarrativeTrigger.EnqueueOutcome.Started
                | GroundedNarrativeTrigger.EnqueueOutcome.Coalesced -> ()
                | GroundedNarrativeTrigger.EnqueueOutcome.TriggerRefused(jobId, reason) ->
                    refused
                        binding.DatasetId
                        table
                        (sprintf "job %O was scheduled and its trigger refused (%s)" jobId reason)
                | GroundedNarrativeTrigger.EnqueueOutcome.ScheduleRefused reason ->
                    refused binding.DatasetId table (sprintf "the scheduler refused the job (%s)" reason)
        }

        { new IFactTableWriter with
            member _.OpenRun(scope, tableId, ?provenance, ?options) =
                inner.OpenRun(scope, tableId, ?provenance = provenance, ?options = options)

            member _.WriteRows(scope, runId, rows) = inner.WriteRows(scope, runId, rows)

            member _.Commit(scope, runId) = async {
                let! result = inner.Commit(scope, runId)

                match result with
                | Error _ -> ()
                | Ok commit ->
                    let table = commit.Watermark.TableId

                    for binding in watching (tables ()) bindings table do
                        match! Async.Catch(enqueue scope table runId binding) with
                        | Choice1Of2() -> ()
                        | Choice2Of2 ex -> refused binding.DatasetId table (sprintf "scheduling threw (%s)" ex.Message)

                return result
            }

            member _.Abandon(scope, runId, reason) = inner.Abandon(scope, runId, reason)
            member _.Runs(scope, tableId) = inner.Runs(scope, tableId)
            member _.Status(scope, tableId) = inner.Status(scope, tableId)
          interface IFactTableOrphanSweep with
              member _.SweepOrphans(scope) = FactTableOrphanSweep.sweep inner scope
          interface IFactTableRunObservation with
              member _.Observe(scope, tableId, runId) =
                  FactTableRunObservation.observe inner scope tableId runId

              member _.RunKeys(scope, tableId) =
                  FactTableRunObservation.keys inner scope tableId

              member _.RunRecords(scope, tableId, runIds) =
                  FactTableRunObservation.records inner scope tableId runIds
        }