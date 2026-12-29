// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.InProcess.DelegateFactHarness

open System
open Expecto
open Microsoft.Extensions.DependencyInjection
open ToolUp.Platform
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.Grounding
open ToolUp.Platform.Scope.StorageScopeResolver
open ToolUp.Platform.VectorKnowledgeTypes
open Fuaran.Facts
open ToolUp.Facts
open ToolUp.Platform.Tests.Contracts.InMemoryBlobStorage
open ToolUp.Platform.Tests.Contracts.IHeldFactRowDisclosureGateContract
open ToolUp.Platform.Infra
open ToolUp.Platform.Infra.Metrics
open ToolUp.Platform.Config
open ToolUp.Platform.Jobs
open ToolUp.Platform.Compose
open ToolUp.Platform.Tests.KernelFixtures
open ToolUp.Platform.Narrative

// A composed fact tier over delegated tables, for the core cases and for a fact
// store companion's own.

let t0 = DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc)

let newScope () = "team-" + Guid.NewGuid().ToString("N")

let metric (id: string) (rollUp: RollUp option) : MetricDefinition = {
    ToolUp.Platform.Tests.KernelFixtures.metric id id "count" "count" "" with
        Direction = HigherIsBetter
        RollUp = rollUp
}

let products: SubjectDefinition = {
    Id = "products"
    Name = "Products"
    Levels = [ "brand"; "sku" ]
    Calendar = None
}

let registry: IMetricRegistry =
    MetricRegistry.build [
        {
            MetricRegistration.Module = "sales"
            Definition = metric "revenue" (Some(Additive(DecimalText.ofDecimal 0.01m)))
        }
        {
            MetricRegistration.Module = "sales"
            Definition = metric "segment" None
        }
    ] [
        {
            SubjectRegistration.Module = "sales"
            Definition = products
        }
    ]

let skuTable (history: FactTableHistoryMode) : FactTableDefinition = {
    Id = "sku-sales"
    SchemaVersion = 1
    Hierarchy = "products"
    Level = "sku"
    Columns = [
        FactTableDefinition.column "revenue" FactTableValueShape.Scalar
        {
            (FactTableDefinition.column "segment" FactTableValueShape.Categorical) with
                Disclosure = Some FactTableDisclosure.Internal
        }
    ]
    PeriodGrain = FactTablePeriodGrain.Month
    ProducingOperation = "sales-rollup"
    RefreshCadence = TimeSpan.FromDays 1.0
    HistoryMode = history
    Disclosure = FactTableDisclosure.Surfaceable
    Requirement = FactTableRequirement.Optional
}

/// `skuTable` with the revenue column under a classification of its own.
let skuTableUnder (revenue: FactTableDisclosure) (history: FactTableHistoryMode) : FactTableDefinition =
    let table = skuTable history

    {
        table with
            Columns =
                table.Columns
                |> List.map (fun column ->
                    if column.Metric = "revenue" then
                        {
                            column with
                                Disclosure = Some revenue
                        }
                    else
                        column)
    }

/// The registry declaring `table` alone, bound to `destination`.
let tablesOf (table: FactTableDefinition) (destination: string) : IFactTableRegistry =
    FactTableRegistry.build [
        {
            FactTableRegistration.Module = "sales"
            Definition = table
        }
    ] [ BindFactTable(table.Id, destination) ]

let tablesFor (history: FactTableHistoryMode) (destination: string) : IFactTableRegistry =
    tablesOf (skuTable history) destination

let september: TemporalExtent =
    period
        (DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc))
        (DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc))
        (Some "2026-09")

let row (brand: string) (sku: string) (revenue: decimal) : FactTableRow = {
    Subject = [ brand; sku ]
    Period = september
    Values = Map.ofList [ "revenue", scalar revenue; "segment", Categorical "core" ]
}

/// A population with ties (the ranking's tiebreak is load-bearing) across
/// ten brands.
let population (n: int) : FactTableRow list = [
    for i in 1..n -> row (sprintf "brand-%02d" (i % 10)) (sprintf "sku-%06d" i) (decimal ((i * 37) % 97))
]

/// A clock that moves one second per reading.
let tickingClock () : unit -> DateTime =
    let ticks = ref 0

    fun () ->
        ticks.Value <- ticks.Value + 1
        t0.AddSeconds(float ticks.Value)

type World = {
    Writer: IFactTableWriter
    /// The composed store — the delegated decorator, or the plain store.
    Store: IFactStore
    /// The store under the decorator — what the fact tier actually holds.
    Inner: IFactStore
    Delegated: DelegatedFactStore option
    Events: IEventStore
    Storage: IBlobStorage
    Scope: ResolvedScope
}

/// `table`'s facts written by the default writer.
let plainWorldOf (storage: IBlobStorage) (table: FactTableDefinition) : World =
    let clock = tickingClock ()
    let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore

    let store =
        BlobFactStore.createWithRegistryAndClock storage events (Some registry) clock

    {
        Writer =
            DefaultFactTableWriter.createWithClock
                store
                storage
                events
                (tablesOf table DefaultFactTableWriter.Destination)
                (Some registry)
                clock
        Store = store
        Inner = store
        Delegated = None
        Events = events
        Storage = storage
        Scope = TestScope.resolved (newScope ())
    }

let plainWorldOver (storage: IBlobStorage) (history: FactTableHistoryMode) : World =
    plainWorldOf storage (skuTable history)

let plainWorld (history: FactTableHistoryMode) : World =
    plainWorldOver (InMemoryBlobStorage() :> IBlobStorage) history

let delegatedWorldOver (storage: IBlobStorage) (history: FactTableHistoryMode) (refresh: bool) : World =
    let clock = tickingClock ()
    let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore

    let inner =
        BlobFactStore.createWithRegistryAndClock storage events (Some registry) clock

    let tables = tablesFor history DelegateFact.Destination

    let delegates =
        match DelegateFacts.resolve tables (Some registry) [ "sku-sales" ] with
        | Ok ds -> ds
        | Error e -> failtestf "resolve: %s" e

    let delegated =
        DelegatedFactStore.create inner storage delegates (Some registry) clock

    let composed = delegated :> IFactStore

    {
        Writer =
            DelegatedFactStore.writer
                None
                storage
                events
                tables
                (Some registry)
                delegates
                (fun () -> if refresh then Some composed else None)
                clock
        Store = composed
        Inner = inner
        Delegated = Some delegated
        Events = events
        Storage = storage
        Scope = TestScope.resolved (newScope ())
    }

let delegatedWorldWith (history: FactTableHistoryMode) (refresh: bool) : World =
    delegatedWorldOver (InMemoryBlobStorage() :> IBlobStorage) history refresh

let delegatedWorld (history: FactTableHistoryMode) = delegatedWorldWith history true

/// Open under `options`, stage (in batches) and commit.
let commitUnder (options: FactTableRunOptions) (w: World) (rows: FactTableRow list) : string * FactTableCommit =
    let opened =
        match
            w.Writer.OpenRun(w.Scope, "sku-sales", options = options)
            |> Async.RunSynchronously
        with
        | Ok r -> r
        | Error e -> failtestf "open: %s" (FactTableWriteError.describe e)

    for batch in rows |> List.chunkBySize 10_000 do
        match w.Writer.WriteRows(w.Scope, opened.RunId, batch) |> Async.RunSynchronously with
        | Ok _ -> ()
        | Error e -> failtestf "write: %s" (FactTableWriteError.describe e)

    match w.Writer.Commit(w.Scope, opened.RunId) |> Async.RunSynchronously with
    | Ok c -> opened.RunId, c
    | Error e -> failtestf "commit: %s" (FactTableWriteError.describe e)

/// Open, stage (in batches) and commit.
let commit (w: World) (rows: FactTableRow list) : string * FactTableCommit =
    commitUnder FactTableRunOptions.none w rows

let top (w: World) (k: int) (configure: PopulationQuery -> PopulationQuery) : PopulationResult =
    let q =
        {
            PopulationQuery.create (MetricRef "revenue") "products" with
                TopK = k
                Ordering = Descending
        }
        |> configure

    match w.Store.QueryPopulation(w.Scope, q) |> Async.RunSynchronously with
    | Ok r -> r
    | Error e -> failtestf "population: %s" (FactStoreError.describe e)

let point (w: World) (metricId: string) (path: string list) : Fact list =
    w.Store.Query(w.Scope, FactQuery.forSubjectMetric { Hierarchy = "products"; Path = path } (MetricRef metricId))
    |> TestScope.ok
    |> Async.RunSynchronously

/// Every fact the fact tier holds for a metric at the sku level (history
/// included) — asked of the INNER store, so nothing is minted by asking.
let held (w: World) (metricId: string) : Fact list =
    w.Inner.Query(
        w.Scope,
        {
            FactQuery.all with
                Metric = Some(MetricRef metricId)
                IncludeSuperseded = true
        }
    )
    |> TestScope.ok
    |> Async.RunSynchronously
    |> List.filter (fun f -> f.Subject.Path.Length = 2)

/// The revenue heads of the whole table, as a read of one branch asks for them.
let revenueBranch: FactQuery = {
    FactQuery.all with
        Metric = Some(MetricRef "revenue")
        SubjectBranch =
            Some {
                Hierarchy = "products"
                PathPrefix = None
                Level = None
            }
}

/// The rows a door hands the gate for `revenueBranch`: the store's own rows of
/// a delegated table, and those of its facts from a plain store.
let revenueRows (w: World) : HeldFactRow list =
    match w.Delegated with
    | Some store ->
        match
            (store :> IFactSeriesRowRead).QuerySeriesRows(w.Scope, revenueBranch)
            |> Async.RunSynchronously
        with
        | Some rows -> rows |> List.choose (HeldFactRow.ofSurfaceRow "revenue")
        | None -> failtest "the delegated store answers a series as rows"
    | None ->
        w.Store.Query(w.Scope, revenueBranch)
        |> TestScope.ok
        |> Async.RunSynchronously
        |> List.map HeldFactRow.ofFact

/// `world`, over a table whose revenue column is classified as asked, as the
/// held-row contract's figure laws read it.
let figureHarness (world: FactTableDefinition -> World) (own: Disclosure) : FigureGateHarness =
    let revenue =
        match own with
        | Disclosure.Surfaceable -> FactTableDisclosure.Surfaceable
        | Disclosure.Internal -> FactTableDisclosure.Internal
        | Disclosure.Restricted policy -> FactTableDisclosure.Restricted policy

    let w = world (skuTableUnder revenue FactTableHistoryMode.AppendByRun)

    {
        Store = w.Inner
        Events = w.Events
        Scope = w.Scope
        Rows = fun config -> FactDisclosureGate(w.Store, w.Events, taint = config) :> IHeldFactRowDisclosureGate
        Write =
            fun inputs ->
                commitUnder
                    {
                        FactTableRunOptions.none with
                            Inputs = inputs
                    }
                    w
                    [ row "acme" "a1" 10m; row "acme" "a2" 20m; row "zeta" "z1" 30m ]
                |> ignore

                revenueRows w |> List.sortBy _.FactId
    }

let valueOf (f: Fact) =
    match f.Value with
    | Scalar d -> DecimalText.toDecimal d
    | other -> failtestf "expected a scalar, got %A" other

let enabledApp () = {
    ServerApp.empty with
        Config = {
            ServerConfig.defaults with
                Stores = {
                    ServerConfig.defaults.Stores with
                        FactStore = FeatureMode.Enabled
                }
        }
}

/// The delegated decorator of `table` over `inner`, in `scopeId`, writing its
/// rows to `storage`.
let delegatedOf
    (table: FactTableDefinition)
    (inner: IFactStore)
    (storage: IBlobStorage)
    (events: IEventStore)
    (clock: unit -> DateTime)
    (scopeId: string)
    : World =
    let tables = tablesOf table DelegateFact.Destination

    let delegates =
        match DelegateFacts.resolve tables (Some registry) [ "sku-sales" ] with
        | Ok ds -> ds
        | Error e -> failtestf "resolve: %s" e

    let delegated =
        DelegatedFactStore.create inner storage delegates (Some registry) clock

    let composed = delegated :> IFactStore

    {
        Writer =
            DelegatedFactStore.writer
                None
                storage
                events
                tables
                (Some registry)
                delegates
                (fun () -> Some composed)
                clock
        Store = composed
        Inner = inner
        Delegated = Some delegated
        Events = events
        Storage = storage
        Scope = TestScope.resolved scopeId
    }

/// The delegated decorator over `inner`, in `scopeId`, writing its tables to
/// `storage`.
let delegatedOver
    (inner: IFactStore)
    (storage: IBlobStorage)
    (events: IEventStore)
    (clock: unit -> DateTime)
    (history: FactTableHistoryMode)
    (scopeId: string)
    : World =
    delegatedOf (skuTable history) inner storage events clock scopeId

let visitsDraft (store: string) (value: decimal) : FactDraft = {
    Subject = {
        Hierarchy = "stores"
        Path = [ store ]
    }
    Metric = MetricRef "visits"
    Value = scalar value
    Period = september
    Method = HumanAsserted "analyst"
    Evidence = {
        ResultRef = None
        InputHashes = []
        TriggerRef = None
    }
    Confidence = None
    Disclosure = Surfaceable
}

let assertedIn (store: IFactStore) (scope: ResolvedScope) (draft: FactDraft) : Fact =
    match store.Assert(scope, draft) |> Async.RunSynchronously with
    | Ok fact -> fact
    | Error e -> failtestf "assert: %s" (FactStoreError.describe e)

/// The ids of a fact's supersession chain, or the fault reading it.
let chainOf (store: IFactStore) (scope: ResolvedScope) (factId: string) =
    store.QuerySupersessionChain(scope, factId)
    |> Async.RunSynchronously
    |> Result.map (List.map _.FactId)

/// What the narrative grounding gate makes of one citation of `factId`
/// stating `stated`, read through `store`: `Ok ()` when it grounds, else
/// the reasons it is refused.
let groundingOf (store: IFactStore) (events: IEventStore) (scope: ResolvedScope) (factId: string) stated =
    let issuer =
        { new IGroundingCertificateIssuer with
            member _.Issue(_, _, _, _) = async { return failwith "no certificate is issued here" }
        }

    let gate =
        FactNarrativeGroundingGate.create store (FactDisclosureGate.create store events) None [] issuer

    let document: NarrativeDocument = {
        Title = "Summary"
        Subtitle = None
        Sections = [
            {
                Id = "summary"
                Heading = "Summary"
                Subheading = None
                Elements = [
                    NarrativeElement.Paragraph [ InlineSpan.Metric("Figure", stated, Some factId) ]
                ]
            }
        ]
        Provenance = None
        Lang = None
        CanonicalUrl = None
    }

    match
        gate.Check(scope, "reader", FactNarrativePublication, document)
        |> Async.RunSynchronously
    with
    | Grounded _ -> Ok()
    | Ungrounded offences -> Error(offences |> List.map _.Reason)

// ─── A store replaced after what decorates it ────────────────────────
//
// `withOptions` composes a replacement before the decorations of the same
// call, and a later call composes over the earlier one. A replacement in a
// later call would remove the decorated store from under the delegated
// tables and the coverage narrative, so the delegate writer would keep
// writing where no read looks. It is refused, naming what it would discard;
// the replacement first, then the decorations, composes and reads as before.

/// The composition's registrations over a substrate, the way the platform
/// hands them over: the app's own contributions applied to a collection that
/// already holds the storage, the events and the registries.
let providerOf (storage: IBlobStorage) (events: IEventStore) (app: ServerApp) : IServiceProvider =
    let services = ServiceCollection() :> IServiceCollection
    services.AddSingleton<IBlobStorage>(storage) |> ignore
    services.AddSingleton<IEventStore>(events) |> ignore
    services.AddSingleton<IMetricRegistry>(registry) |> ignore

    services.AddSingleton<IFactTableRegistry>(tablesFor FactTableHistoryMode.Replace DelegateFact.Destination)
    |> ignore

    services.AddSingleton<ILogger>(ConsoleLogger.ConsoleLogger() :> ILogger)
    |> ignore

    match ServerApp.serviceConfig app with
    | Some configure -> configure services |> ignore
    | None -> failtest "the composition registers nothing"

    services.BuildServiceProvider() :> IServiceProvider

/// The world a composed provider serves: its writer and its store.
let composedWorld (storage: IBlobStorage) (events: IEventStore) (inner: IFactStore) (sp: IServiceProvider) = {
    Writer = sp.GetRequiredService<IFactTableWriter>()
    Store = sp.GetRequiredService<IFactStore>()
    Inner = inner
    Delegated = ServiceComposition.tryService<DelegatedFactStore> sp
    Events = events
    Storage = storage
    Scope = TestScope.resolved (newScope ())
}

let delegating (tables: string list) =
    FactsCompose.withOptions {
        FactsComposeOptions.defaults with
            DelegateFacts = tables
    }

let expectReplacementRefused (refusal: CompositionRefusal) (names: string list) =
    match refusal with
    | CompositionRefusal.InvalidDeclaration(builder, reason) ->
        Expect.equal builder "FactsComposeOptions.StoreImplementation" "the replacement is the field refused"

        for name in names do
            Expect.stringContains reason name "the refusal names what the replacement would discard"

        Expect.stringContains reason "before" "and the order that works"
    | other -> failtestf "expected the replacement refused, got %A" other