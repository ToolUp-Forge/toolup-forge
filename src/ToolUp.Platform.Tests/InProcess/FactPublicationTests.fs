// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.InProcess.FactPublicationTests

// ─── Team-to-team fact publication ───────────────────────────────────
//
// What this pack pins, one list each:
//
//   1. **A consolidated view by publishing.** Two source teams publish one
//      table each into a target team's table; the target answers a
//      population question across both, and one scoped to an origin as a
//      path-prefix query, from its own scope. Rows carry `Imported`
//      provenance naming the grant and evidence naming the origin run.
//   2. **Nothing crosses without a grant in force.** No grant, a grant with
//      one consent, a withdrawn grant, a non-owner, no viewer: nothing is
//      written to the target, and an unpublished fact cannot be read from
//      another team's scope at all.
//   3. **The source's gate decides what leaves.** A row with a cell the
//      source's gate denies at the `FactTeamPublication` door is absent; a
//      `Restricted` cell is not published past its team's output level;
//      disclosure narrows on import and never widens.
//   4. **Withdrawal.** After a grant is withdrawn and the target refreshes,
//      the target holds no row from that origin, and the facts minted from
//      them are superseded by absences naming the withdrawal.
//   5. **Audit, signing, the seam's callers, the composition.** Both sides
//      record each run and cite each other; the regulated profile signs and
//      verifies; the two-scope form is held by the one seam alone; and a
//      deployment with no publication composed is unchanged.

open System
open System.Collections.Concurrent
open System.IO
open System.Text.Json
open Expecto
open Microsoft.Extensions.DependencyInjection
open ToolUp.Platform
open ToolUp.Platform.Grounding
open ToolUp.Platform.Secrets
open ToolUp.Platform.Scope.StorageScopeResolver
open ToolUp.Platform.VectorKnowledgeTypes
open Fuaran.Facts
open ToolUp.Facts
open ToolUp.ArtefactSigning
open ToolUp.Platform.Tests.Contracts
open ToolUp.Platform.Tests.KernelFixtures
open ToolUp.Platform.Tests.Contracts.InMemoryBlobStorage
open ToolUp.Platform.Infra
open ToolUp.Platform.Infra.Metrics
open ToolUp.Platform.Config
open ToolUp.Platform.Scope
open ToolUp.Platform.Jobs
open ToolUp.Platform.Audit
open ToolUp.Platform.Compose
open ToolUp.Platform.Testing

/// The wording a read with no reader's locale is worded in: the SDK's seed in
/// its default locale.
let private defaultWording: NarrativeNoteWording = {
    Translations = DeploymentTranslations.sdk.Translations
    Locale = I18nDefaults.defaultFallback
    Fallback = I18nDefaults.defaultFallback
}

// ─── Fixtures ────────────────────────────────────────────────────────

let private north = "north"
let private south = "south"
let private group = "group"

/// Owners, and one member who is not an owner.
let private roles: Map<string * string, TeamRole> =
    Map.ofList [
        (north, "ann"), TeamRole.Owner
        (south, "bob"), TeamRole.Owner
        (group, "cat"), TeamRole.Owner
        (group, "dan"), TeamRole.Member
        (north, "eve"), TeamRole.Member
    ]

let private teamRole (teamId: string) (userId: string) : Async<TeamRole option> =
    async.Return(roles.TryFind(teamId, userId))

let private teamScope (teamId: string) : ResolvedScope =
    ScopeResolution.ofStorageScope {
        ScopeId = teamId
        Container = $"team-{teamId}"
        Persist = true
    }

/// Run `body` as the platform's request plumbing would for `userId` in
/// `teamId`: with that viewer established as the ambient request viewer.
let private asUser (userId: string) (teamId: string) (body: Async<'T>) : 'T =
    async {
        use _ =
            RequestViewerContext.establish (fun () ->
                Some {
                    UserId = UserId userId
                    ActiveTeamId = Some(TeamId teamId)
                    IsPlatformAdmin = false
                })

        return! body
    }
    |> Async.RunSynchronously

let private salesMetric (id: string) : MetricDefinition = {
    metric id id "GBP" "currency" "" with
        Direction = HigherIsBetter
}

let private products: SubjectDefinition = {
    Id = "products"
    Name = "Products"
    Levels = [ "sku" ]
    Calendar = None
}

let private groupProducts: SubjectDefinition = {
    Id = "group-products"
    Name = "Group products"
    Levels = [ "region"; "sku" ]
    Calendar = None
}

let private registry: IMetricRegistry =
    MetricRegistry.build [
        for id in [ "revenue"; "margin" ] do
            {
                MetricRegistration.Module = "sales"
                Definition = salesMetric id
            }
    ] [
        {
            SubjectRegistration.Module = "sales"
            Definition = products
        }
        {
            SubjectRegistration.Module = "group"
            Definition = groupProducts
        }
    ]

/// The source table: regional sales per SKU. `margin` is published under a
/// named policy so the disclosure arms have something to decide.
let private regionalSales: FactTableDefinition = {
    Id = "regional-sales"
    SchemaVersion = 1
    Hierarchy = "products"
    Level = "sku"
    Columns = [
        FactTableDefinition.column "revenue" FactTableValueShape.Scalar
        {
            (FactTableDefinition.column "margin" FactTableValueShape.Scalar) with
                Disclosure = Some(FactTableDisclosure.Restricted "sales")
        }
    ]
    PeriodGrain = FactTablePeriodGrain.Month
    ProducingOperation = "regional-rollup"
    RefreshCadence = TimeSpan.FromDays 1.0
    HistoryMode = FactTableHistoryMode.Replace
    Disclosure = FactTableDisclosure.Surfaceable
    Requirement = FactTableRequirement.Optional
}

/// The target table: the origin team is the root level of its hierarchy.
let private groupSales: FactTableDefinition = {
    regionalSales with
        Id = "group-sales"
        Hierarchy = "group-products"
        Columns = [
            FactTableDefinition.column "revenue" FactTableValueShape.Scalar
            FactTableDefinition.column "margin" FactTableValueShape.Scalar
        ]
        ProducingOperation = "group-consolidation"
}

let private tables: IFactTableRegistry =
    FactTableRegistry.build [
        {
            FactTableRegistration.Module = "sales"
            Definition = regionalSales
        }
        {
            FactTableRegistration.Module = "group"
            Definition = groupSales
        }
    ] [ BindAllFactTables DefaultFactTableWriter.Destination ]

let private groupTarget = FactPublicationTarget.create "group-sales" "region"

let private september: TemporalExtent =
    period
        (DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc))
        (DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc))
        (Some "2026-09")

let private row (sku: string) (revenue: decimal) (margin: decimal) : FactTableRow = {
    Subject = [ sku ]
    Period = september
    Values = Map.ofList [ "revenue", scalar revenue; "margin", scalar margin ]
}

/// A `Restricted` policy the deployment permits at every door, so what
/// decides it is the door list and the team's output level.
let private salesPolicy (surfaces: FactEgressSurface list) : DisclosurePolicy = {
    PolicyRef = "sales"
    Mode = Plain
    PermitSurfaces = surfaces
    ContributorScope = None
}

let private everyDoor = [
    FactRetrieval
    FactToolResult
    FactNarrativePublication
    FactExport
    FactWebhook
    FactPeerEgress
    FactBrowse
    FactTeamPublication
]

/// A verifier that refuses everything — the tamper arm of the signed profile.
type private RefusingVerifier() =
    interface IArtefactVerifier with
        member _.Verify(_, _) =
            async.Return(Error VerificationError.Tampered)

type private World = {
    Publication: IFactPublication
    Store: IFactStore
    Storage: InMemoryBlobStorage
    Events: IEventStore
    Writer: IFactTableWriter
    /// A second service over the same substrate, as a restarted
    /// process builds it: durable over `carrier`, or in process without one.
    Restart: ScopeCarrier option -> IFactPublication
}

type private WorldOptions = {
    Permit: FactEgressSurface list
    OutputLevel: TeamVisibilityLevel option
    Signing: PublicationSigning
    Verifier: (ISecretStore -> IArtefactVerifier) option
    /// Decorates the table writer the world composes: the
    /// writer the publication service is handed is the decorated one.
    Decorate: IFactTableWriter -> IFactTableWriter
    /// Build the service with a carrier over the world's own
    /// key ring, so grants persist.
    Durable: bool
    /// Bind the TARGET table to the delegate writer
    /// and compose the delegated store over the fact store, so a
    /// consolidation lands in a table no default writer holds.
    DelegateTarget: bool
    /// Wraps the storage the publication service is handed (and
    /// only that), so a pin can refuse the service's own deletes.
    PublicationStorage: BlobStorage.IBlobStorage -> BlobStorage.IBlobStorage
}

let private defaults = {
    Permit = everyDoor
    OutputLevel = None
    Signing = PublicationSigning.RecordedProvenance
    Verifier = None
    Decorate = id
    Durable = false
    DelegateTarget = false
    PublicationStorage = id
}

let private worldWith (options: WorldOptions) : World =
    let storage = InMemoryBlobStorage()
    let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore
    let mutable tick = DateTime(2026, 9, 29, 9, 0, 0, DateTimeKind.Utc)

    let clock () =
        tick <- tick.AddSeconds 1.0
        tick

    let tables =
        if options.DelegateTarget then
            FactTableRegistry.build [
                for t in [ regionalSales; groupSales ] ->
                    {
                        FactTableRegistration.Module = "sales"
                        Definition = t
                    }
            ] [
                BindAllFactTables DefaultFactTableWriter.Destination
                BindFactTable(groupSales.Id, DelegateFact.Destination)
            ]
        else
            tables

    let factStore =
        BlobFactStore.createWithRegistryAndClock storage events (Some registry) clock

    let delegates =
        if options.DelegateTarget then
            DelegateFacts.resolve tables (Some registry) [ groupSales.Id ]
            |> Result.defaultWith (fun e -> failtestf "resolve: %s" e)
        else
            []

    let store =
        if List.isEmpty delegates then
            factStore
        else
            DelegatedFactStore.create factStore storage delegates (Some registry) clock :> IFactStore

    let writer =
        let defaultWriter =
            DefaultFactTableWriter.createWithClock store storage events tables (Some registry) clock

        if List.isEmpty delegates then
            defaultWriter
        else
            DelegatedFactStore.writer
                (Some defaultWriter)
                storage
                events
                tables
                (Some registry)
                delegates
                (fun () -> Some store)
                clock
        |> options.Decorate

    let taint = DisclosureTaintConfig.ofLists [ salesPolicy options.Permit ] []
    let plain = FactDisclosureGate(store, events, taint = taint)

    let gate =
        match options.OutputLevel with
        | None -> plain :> IFactDisclosureGate
        | Some level ->
            plain.WithViewerAwareness {
                Resolver = None
                Sources = {
                    OutputVisibility = fun _ -> async.Return(Ok level)
                    TeamRole = teamRole
                    IsTeam = fun scopeId -> async.Return(List.contains scopeId [ north; south; group ])
                }
            }

    let secrets = Fakes.TestSecretStore() :> ISecretStore

    let signer, verifier =
        match options.Signing with
        | PublicationSigning.RecordedProvenance -> None, None
        | PublicationSigning.SignedCertificate ->
            let signer =
                DefaultArtefactSigner.createSystem secrets (NoOpAuditLog()) "publication-v1" Ed25519

            let verifier =
                match options.Verifier with
                | Some make -> make secrets
                | None -> DefaultArtefactVerifier.create secrets

            Some signer, Some verifier

    let config = {
        FactPublicationConfig.create [ groupTarget ] with
            Signing = options.Signing
    }

    let build (carrier: ScopeCarrier option) =
        let create =
            match carrier with
            | Some carrier -> FactPublication.createDurable carrier
            | None -> FactPublication.createWith

        create
            config
            store
            (options.PublicationStorage(storage :> BlobStorage.IBlobStorage))
            events
            gate
            tables
            (Some registry)
            (Some writer)
            teamRole
            signer
            verifier
            clock

    {
        Publication =
            build (
                if options.Durable then
                    Some(ScopeCarrier.ofKeyRepository (BlobXmlRepository(storage :> BlobStorage.IBlobStorage)))
                else
                    None
            )
        Restart = build
        Store = store
        Storage = storage
        Events = events
        Writer = writer
    }

let private world () = worldWith defaults

/// Commit a run of the source table in a team's own scope.
let private commitSource (w: World) (teamId: string) (rows: FactTableRow list) : unit =
    let run =
        w.Writer.OpenRun(TestScope.resolved teamId, regionalSales.Id)
        |> Async.RunSynchronously
        |> Result.defaultWith (fun e -> failtestf "open: %s" (FactTableWriteError.describe e))

    w.Writer.WriteRows(TestScope.resolved teamId, run.RunId, rows)
    |> Async.RunSynchronously
    |> Result.defaultWith (fun e -> failtestf "write: %s" (FactTableWriteError.describe e))
    |> ignore

    w.Writer.Commit(TestScope.resolved teamId, run.RunId)
    |> Async.RunSynchronously
    |> Result.defaultWith (fun e -> failtestf "commit: %s" (FactTableWriteError.describe e))
    |> ignore

let private proposal (source: string) : PublicationProposal = {
    SourceTeam = source
    SourceTable = regionalSales.Id
    TargetTeam = group
    TargetTable = groupSales.Id
    Visibility = PublicationVisibility.AggregatesOnly
}

let private owners = Map.ofList [ north, "ann"; south, "bob"; group, "cat" ]

let private propose (w: World) (source: string) : PublicationGrant =
    asUser owners[source] source (w.Publication.Propose(teamScope source, proposal source))
    |> Result.defaultWith (fun e -> failtestf "propose: %s" (PublicationRefusal.describe e))

let private consent (w: World) (teamId: string) (grantId: string) : PublicationGrant =
    asUser owners[teamId] teamId (w.Publication.Consent(teamScope teamId, grantId))
    |> Result.defaultWith (fun e -> failtestf "consent: %s" (PublicationRefusal.describe e))

/// A grant from `source` to the group with both consents.
let private grantInForce (w: World) (source: string) : PublicationGrant =
    let grant = propose w source
    consent w source grant.GrantId |> ignore
    consent w group grant.GrantId

/// The publication job's body: it runs under the source's own scope.
let private publish (w: World) (source: string) (grantId: string) =
    w.Publication.Publish(teamScope source, grantId) |> Async.RunSynchronously

let private published (w: World) (source: string) (grantId: string) : PublicationReceipt =
    publish w source grantId
    |> Result.defaultWith (fun e -> failtestf "publish: %s" (PublicationRefusal.describe e))

/// Every current fact in a scope.
let private currentFacts (w: World) (scopeId: string) : Fact list =
    w.Store.Query(TestScope.resolved scopeId, FactQuery.all)
    |> TestScope.ok
    |> Async.RunSynchronously

/// The target's current, present (non-absent) facts of the group table.
let private groupRows (w: World) : Fact list =
    currentFacts w group
    |> List.filter (fun f ->
        f.Subject.Hierarchy = groupProducts.Id
        && (match f.Value with
            | Absent _ -> false
            | _ -> true))

let private population (w: World) (prefix: string list option) : PopulationResult =
    let query = {
        PopulationQuery.create (MetricRef "revenue") groupProducts.Id with
            Level = Some 2
            PathPrefix = prefix
            TopK = 100
    }

    w.Store.QueryPopulation(teamScope group, query)
    |> Async.RunSynchronously
    |> Result.defaultWith (fun e -> failtestf "population: %s" (FactStoreError.describe e))

let private publicationEvents (w: World) (scopeId: string) : (ModuleEvent * FactPublicationEvent) list =
    w.Events.ReadBySource(scopeId, FactEvents.SourceModule)
    |> Async.RunSynchronously
    |> List.filter (fun e -> e.EventType.StartsWith "FactPublication")
    |> List.map (fun e ->
        e,
        JsonSerializer.Deserialize<FactPublicationEvent>(
            e.Payload,
            ToolUp.Remoting.Json.SystemTextJson.PlatformJson.options
        ))

let private ledgerBlobs (w: World) (scopeId: string) : string list =
    (w.Storage :> BlobStorage.IBlobStorage).List(scopeId, "_fact-publication/")
    |> Async.RunSynchronously

// ─── 1. A consolidated view by publishing ────────────────────────────

let private consolidationTests =
    testList "a consolidated view is built by publishing" [

        test "two sources publish; the target answers across both and per origin, in its own scope" {
            let w = world ()
            commitSource w north [ row "sku-1" 100m 10m; row "sku-2" 300m 30m ]
            commitSource w south [ row "sku-1" 200m 20m ]
            let fromNorth = grantInForce w north
            let fromSouth = grantInForce w south

            let r1 = published w north fromNorth.GrantId
            let r2 = published w south fromSouth.GrantId
            Expect.equal r1.RowsPublished 2 "north published both of its rows"
            Expect.equal r2.RowsPublished 1 "south published its row"

            let everything = population w None
            Expect.equal everything.Stats.SubjectCount 3 "three SKUs across both origins"

            Expect.equal
                (everything.Ranked |> List.map _.Subject.Path)
                [ [ north; "sku-2" ]; [ south; "sku-1" ]; [ north; "sku-1" ] ]
                "one ranking over both origins, each row under its origin team"

            let northOnly = population w (Some [ north ])
            Expect.equal northOnly.Stats.SubjectCount 2 "a path-prefix query scopes to one origin"

            Expect.isTrue
                (northOnly.Ranked |> List.forall (fun f -> f.Subject.Path.Head = north))
                "and admits no other origin's rows"
        }

        test "each row carries its origin team and run, and its provenance is Imported" {
            let w = world ()
            commitSource w north [ row "sku-1" 100m 10m ]
            let grant = grantInForce w north
            let receipt = published w north grant.GrantId

            let origin =
                w.Writer.Status(TestScope.resolved north, regionalSales.Id)
                |> Async.RunSynchronously
                |> Result.map (fun s -> s.LastCommit.Value.Watermark |> FactTableWatermark.render)
                |> Result.defaultWith (fun _ -> failtest "status")

            Expect.equal receipt.OriginRun (Some origin) "the receipt names the source's committed run"

            for fact in groupRows w do
                Expect.equal fact.Method (Imported(PublicationGrant.certificateRef grant)) "Imported, naming the grant"
                Expect.equal fact.Subject.Path.Head north "the origin team heads the path"

                Expect.stringContains
                    (fact.Evidence.TriggerRef |> Option.defaultValue "")
                    (sprintf "origin-run:%s" origin)
                    "the evidence names the origin run"

            Expect.isNonEmpty (groupRows w) "the target holds the published row"
        }

        test "the publication's run is an ordinary run record of the target table: committed, and declaring no options" {
            let w = world ()
            commitSource w north [ row "sku-1" 100m 10m ]
            let grant = grantInForce w north
            published w north grant.GrantId |> ignore

            let run =
                match w.Writer.Runs(TestScope.resolved group, "group-sales") |> Async.RunSynchronously with
                | Ok [ run ] -> run
                | other -> failtestf "expected the one publication run, got %A" other

            let status =
                w.Writer.Status(TestScope.resolved group, "group-sales")
                |> Async.RunSynchronously
                |> Result.defaultWith (fun e -> failtestf "status: %s" (FactTableWriteError.describe e))

            match run.Status with
            | FactTableRunStatus.Committed commit ->
                Expect.equal (Some commit) status.LastCommit "the run's record carries the table's current commit"
            | other -> failtestf "expected a committed run, got %A" other

            Expect.isTrue (FactTableRun.hasEnded run) "the run has ended"
            Expect.equal run.Options RunOptions.empty "a consolidation declares no inputs, slice or method"
            Expect.equal run.RecordVersion FactTableRunRecord.CurrentVersion "in the current record format"
        }

        test "a republished row stays in one lineage: a changed value supersedes, an unchanged one is idempotent" {
            let w = world ()
            commitSource w north [ row "sku-1" 100m 10m; row "sku-2" 50m 5m ]
            let grant = grantInForce w north
            published w north grant.GrantId |> ignore
            commitSource w north [ row "sku-1" 120m 10m; row "sku-2" 50m 5m ]
            published w north grant.GrantId |> ignore

            let revenue =
                groupRows w
                |> List.filter (fun f -> f.Metric.Value = "revenue")
                |> List.map (fun f -> f.Subject.Path, f.Value)
                |> Map.ofList

            Expect.equal revenue[[ north; "sku-1" ]] (scalar 120m) "the new value is the current one"
            Expect.equal revenue.Count 2 "no duplicate current heads"
        }

        test "the declaration states the origin level, and a non-root origin level is a defect" {
            Expect.isEmpty
                (FactPublication.defects (FactPublicationConfig.create [ groupTarget ]) tables (Some registry))
                "valid"

            let wrong = FactPublicationTarget.create "group-sales" "sku"

            let defects =
                FactPublication.defects (FactPublicationConfig.create [ wrong ]) tables (Some registry)

            Expect.isNonEmpty defects "the origin must be the hierarchy's root"
            Expect.stringContains (String.concat " " defects) "root level" "and the defect says so"

            let undeclared =
                FactPublication.defects
                    (FactPublicationConfig.create [ FactPublicationTarget.create "nope" "region" ])
                    tables
                    (Some registry)

            Expect.stringContains (String.concat " " undeclared) "not a declared fact table" "names the table"
        }

        test "a grant below the target's required visibility is refused and writes nothing" {
            let w = world ()
            commitSource w north [ row "sku-1" 100m 10m ]

            let strict =
                FactPublication.createWith
                    (FactPublicationConfig.create [
                        {
                            groupTarget with
                                Requires = PublicationVisibility.Full
                        }
                    ])
                    w.Store
                    w.Storage
                    w.Events
                    (FactDisclosureGate.create w.Store w.Events)
                    tables
                    (Some registry)
                    (Some w.Writer)
                    teamRole
                    None
                    None
                    (fun () -> DateTime.UtcNow)

            let grant =
                asUser "ann" north (strict.Propose(teamScope north, proposal north))
                |> Result.defaultWith (fun _ -> failtest "propose")

            asUser "ann" north (strict.Consent(teamScope north, grant.GrantId)) |> ignore
            asUser "cat" group (strict.Consent(teamScope group, grant.GrantId)) |> ignore

            match strict.Publish(teamScope north, grant.GrantId) |> Async.RunSynchronously with
            | Error(PublicationVisibilityBelowRequired(PublicationVisibility.AggregatesOnly, PublicationVisibility.Full)) ->
                ()
            | other -> failtestf "expected a visibility refusal, got %A" other

            Expect.isEmpty (groupRows w) "nothing written"
        }
    ]

// ─── 2. Nothing crosses without a grant in force ─────────────────────

let private grantTests =
    testList "nothing crosses without a grant in force" [

        test "an unpublished fact cannot be read across teams" {
            let w = world ()
            commitSource w north [ row "sku-1" 100m 10m ]
            let northFacts = currentFacts w north
            Expect.isNonEmpty northFacts "the source holds its facts"

            Expect.isEmpty (currentFacts w group) "the target's scope holds none of them"

            for fact in northFacts do
                let seen =
                    w.Store.Get(teamScope group, fact.FactId)
                    |> TestScope.ok
                    |> Async.RunSynchronously

                Expect.isNone seen "a source fact id resolves to nothing in the target's scope"

            // The target cannot run the source's publication either: the job
            // body refuses any scope but the source's own.
            match publish w group "no-such-grant" with
            | Error(PublicationGrantUnknown _) -> ()
            | other -> failtestf "expected unknown grant, got %A" other
        }

        test "with no grant, nothing is written to the target" {
            let w = world ()
            commitSource w north [ row "sku-1" 100m 10m ]

            match publish w north "missing" with
            | Error(PublicationGrantUnknown "missing") -> ()
            | other -> failtestf "expected unknown grant, got %A" other

            Expect.isEmpty (currentFacts w group) "no fact in the target"
            Expect.isEmpty (ledgerBlobs w group) "no ledger entry in the target"
        }

        test "a grant with only the source's consent publishes nothing" {
            let w = world ()
            commitSource w north [ row "sku-1" 100m 10m ]
            let grant = propose w north
            consent w north grant.GrantId |> ignore

            match publish w north grant.GrantId with
            | Error(PublicationGrantNotInForce(_, [ PublicationSide.Target ])) -> ()
            | other -> failtestf "expected the missing target consent, got %A" other

            Expect.isEmpty (currentFacts w group) "no fact in the target"
        }

        test "a grant with only the target's consent publishes nothing" {
            let w = world ()
            commitSource w north [ row "sku-1" 100m 10m ]
            let grant = propose w north
            consent w group grant.GrantId |> ignore

            match publish w north grant.GrantId with
            | Error(PublicationGrantNotInForce(_, [ PublicationSide.Source ])) -> ()
            | other -> failtestf "expected the missing source consent, got %A" other

            Expect.isEmpty (currentFacts w group) "no fact in the target"
        }

        test "with both consents it publishes (the arm above is not vacuous)" {
            let w = world ()
            commitSource w north [ row "sku-1" 100m 10m ]
            let grant = grantInForce w north
            Expect.isTrue (PublicationGrant.inForce grant) "in force"
            published w north grant.GrantId |> ignore
            Expect.isNonEmpty (groupRows w) "rows arrived"
        }

        test "consent is an owner's act: a member, a non-party and no viewer are refused" {
            let w = world ()
            let grant = propose w north

            match asUser "dan" group (w.Publication.Consent(teamScope group, grant.GrantId)) with
            | Error(PublicationNotOwner(team, Some(UserId "dan"))) -> Expect.equal team (TeamId group) "names the team"
            | other -> failtestf "a member may not consent, got %A" other

            match asUser "bob" south (w.Publication.Consent(teamScope south, grant.GrantId)) with
            | Error(PublicationNotAParty _) -> ()
            | other -> failtestf "a third team may not consent, got %A" other

            match w.Publication.Consent(teamScope group, grant.GrantId) |> Async.RunSynchronously with
            | Error(PublicationNotOwner(_, None)) -> ()
            | other -> failtestf "no resolved viewer may not consent, got %A" other

            match asUser "cat" north (w.Publication.Consent(teamScope north, grant.GrantId)) with
            | Error(PublicationNotOwner _) -> ()
            | other -> failtestf "an owner of another team may not consent for this one, got %A" other
        }

        test "publication runs only in the source's own scope" {
            let w = world ()
            commitSource w north [ row "sku-1" 100m 10m ]
            let grant = grantInForce w north

            match
                w.Publication.Publish(ResolvedScope.anonymous, grant.GrantId)
                |> Async.RunSynchronously
            with
            | Error(PublicationWrongScope(_, PublicationSide.Source, _, _)) -> ()
            | other -> failtestf "the anonymous scope publishes nothing, got %A" other

            match publish w group grant.GrantId with
            | Error(PublicationWrongScope(_, PublicationSide.Source, expected, actual)) ->
                Expect.equal (expected, actual) (north, group) "the target cannot publish on the source's behalf"
            | other -> failtestf "expected wrong scope, got %A" other

            Expect.isEmpty (currentFacts w group) "nothing written"
        }

        test "there is no notion of team rank: a team cannot publish to itself" {
            let w = world ()

            match
                asUser
                    "cat"
                    group
                    (w.Publication.Propose(
                        teamScope group,
                        {
                            proposal group with
                                SourceTeam = group
                        }
                    ))
            with
            | Error(PublicationSameTeam _) -> ()
            | other -> failtestf "expected same-team refusal, got %A" other
        }
    ]

// ─── 3. The source's gate decides what leaves ────────────────────────

let private disclosureTests =
    testList "the source's gate decides what leaves" [

        test "a row the source's gate denies at FactTeamPublication is absent from the target" {
            // `sales` is permitted everywhere EXCEPT the publication door.
            let w =
                worldWith {
                    defaults with
                        Permit = everyDoor |> List.filter ((<>) FactTeamPublication)
                }

            commitSource w north [ row "sku-1" 100m 10m ]
            let grant = grantInForce w north
            let receipt = published w north grant.GrantId
            Expect.equal receipt.RowsPublished 0 "the row's margin cell is denied, so the row is withheld"
            Expect.equal receipt.RowsWithheld 1 "and counted as withheld"
            Expect.isEmpty (groupRows w) "the row is absent from the target"

            let denied =
                w.Events.ReadBySource(north, FactEvents.SourceModule)
                |> Async.RunSynchronously
                |> List.filter (fun e -> e.EventType = DisclosureEvents.DeniedType)

            Expect.isNonEmpty denied "the source's own gate audited the deny"
            Expect.stringContains denied.Head.Payload "TeamPublication" "at the publication door"
        }

        test "the same row crosses when the door is permitted (the probe above is not vacuous)" {
            let w = world ()
            commitSource w north [ row "sku-1" 100m 10m ]
            let grant = grantInForce w north
            Expect.equal (published w north grant.GrantId).RowsPublished 1 "published"
        }

        test "a Restricted fact is not published past its team's output level" {
            for level, expected in [ TeamVisible, 1; TeamAdmins, 0; PlatformAdmins, 0 ] do
                let w =
                    worldWith {
                        defaults with
                            OutputLevel = Some level
                    }

                commitSource w north [ row "sku-1" 100m 10m ]
                let grant = grantInForce w north

                // Even with the source owner as the ambient viewer: the
                // publication's audience is the target, so the gate decides
                // for the least-privileged viewer of the source team.
                let receipt =
                    asUser "ann" north (w.Publication.Publish(teamScope north, grant.GrantId))
                    |> Result.defaultWith (fun e -> failtestf "publish: %s" (PublicationRefusal.describe e))

                Expect.equal
                    receipt.RowsPublished
                    expected
                    (sprintf
                        "at %s the restricted margin %s"
                        (TeamVisibilityLevel.name level)
                        (if expected = 1 then "leaves" else "stays"))

                Expect.equal (groupRows w |> List.length) (expected * 2) "the target holds exactly what left"
        }

        test "disclosure narrows on import and never widens: the floor of source and target" {
            let w = world ()
            commitSource w north [ row "sku-1" 100m 10m ]
            let grant = grantInForce w north
            published w north grant.GrantId |> ignore

            let byMetric =
                groupRows w |> List.map (fun f -> f.Metric.Value, f.Disclosure) |> Map.ofList

            Expect.equal byMetric["revenue"] Surfaceable "surfaceable on both sides stays surfaceable"

            Expect.equal
                byMetric["margin"]
                (Restricted "sales")
                "the target table declares the column Surfaceable, but the source published it Restricted: the floor is Restricted"
        }

        test "the door has its own canonical name and is decided for the least-privileged viewer" {
            Expect.equal (FactEgressSurface.toString FactTeamPublication) "TeamPublication" "canonical audit name"

            Expect.contains
                DisclosurePolicyRefSnapshot.factEgressSurfaces
                "TeamPublication"
                "the pinned vocabulary lists it"

            Expect.isFalse
                (ViewerAwareDisclosure.audienceIsRequester FactTeamPublication)
                "a publication reaches the target team, not the requester"
        }
    ]

// ─── 4. Withdrawal ───────────────────────────────────────────────────

let private withdrawalTests =
    testList "withdrawal removes the origin at the next refresh" [

        test "after withdrawal and one refresh the target holds no row from that origin" {
            let w = world ()
            commitSource w north [ row "sku-1" 100m 10m; row "sku-2" 300m 30m ]
            commitSource w south [ row "sku-1" 200m 20m ]
            let fromNorth = grantInForce w north
            let fromSouth = grantInForce w south
            published w north fromNorth.GrantId |> ignore
            published w south fromSouth.GrantId |> ignore

            asUser "ann" north (w.Publication.Revoke(teamScope north, fromNorth.GrantId))
            |> Result.defaultWith (fun e -> failtestf "revoke: %s" (PublicationRefusal.describe e))
            |> ignore

            Expect.equal (population w (Some [ north ])).Ranked.Length 2 "rows stay until the refresh"

            w.Publication.Refresh(teamScope group, groupSales.Id)
            |> Async.RunSynchronously
            |> Result.defaultWith (fun e -> failtestf "refresh: %s" (PublicationRefusal.describe e))
            |> ignore

            Expect.equal
                (population w (Some [ north ])).Ranked.Length
                0
                "no row from the withdrawn origin: its cells are absences, which rank nowhere"

            Expect.equal (population w (Some [ south ])).Ranked.Length 1 "the other origin is untouched"

            Expect.isEmpty
                (groupRows w |> List.filter (fun f -> f.Subject.Path.Head = north))
                "no present fact from that origin"

            match publish w north fromNorth.GrantId with
            | Error(PublicationGrantRevoked _) -> ()
            | other -> failtestf "a withdrawn grant publishes nothing, got %A" other
        }

        test "facts minted from a withdrawn origin are superseded by absences naming the withdrawal" {
            let w = world ()
            commitSource w north [ row "sku-1" 100m 10m ]
            let grant = grantInForce w north
            published w north grant.GrantId |> ignore

            let before = groupRows w |> List.find (fun f -> f.Metric.Value = "revenue")

            asUser "cat" group (w.Publication.Revoke(teamScope group, grant.GrantId))
            |> ignore

            w.Publication.Refresh(teamScope group, groupSales.Id)
            |> Async.RunSynchronously
            |> ignore

            let after =
                currentFacts w group
                |> List.find (fun f -> f.Metric.Value = "revenue" && f.Subject.Path = [ north; "sku-1" ])

            match after.Value with
            | Absent reason ->
                Expect.stringContains reason "withdrawn" "the absence names the withdrawal"
                Expect.stringContains reason grant.GrantId "and the grant"
            | other -> failtestf "expected an absence, got %A" other

            Expect.equal after.Supersedes (Some before.FactId) "it supersedes the imported fact, in the same lineage"
            Expect.equal after.Method before.Method "one lineage: the grant's Imported method"
            Expect.isEmpty (ledgerBlobs w group |> List.filter (fun n -> n.Contains north)) "the ledger entry is gone"
        }

        test "an origin whose grant this process no longer holds reads as withdrawn (fail closed)" {
            let w = world ()
            commitSource w north [ row "sku-1" 100m 10m ]
            let grant = grantInForce w north
            published w north grant.GrantId |> ignore

            // A second service over the same storage: the grants of the first
            // are not held, as after a restart.
            let restarted =
                FactPublication.createWith
                    (FactPublicationConfig.create [ groupTarget ])
                    w.Store
                    w.Storage
                    w.Events
                    (FactDisclosureGate.create w.Store w.Events)
                    tables
                    (Some registry)
                    (Some w.Writer)
                    teamRole
                    None
                    None
                    (fun () -> DateTime(2026, 9, 30, 0, 0, 0, DateTimeKind.Utc))

            restarted.Refresh(teamScope group, groupSales.Id)
            |> Async.RunSynchronously
            |> ignore

            Expect.isEmpty (groupRows w) "nothing survives a grant nobody holds"
        }
    ]

// ─── 5. Audit, signing, the seam, the composition ────────────────────

/// Where the two-scope form may appear, by path under `src/`.
let private seamHome = "ToolUp.Facts.Server/Server/FactPublication.fs"

/// Where it is defined — excluded from the caller scan.
let private pairDefinition = "ToolUp.Platform.Core/Shared/Types/ResolvedScope.fs"

/// The pair's type name, assembled so this file does not match itself.
let private pairType = "ResolvedScope" + "Pair"

/// Lines of a source that READ a held second scope — a pair's members, or
/// the target consent's minted scope — outside the seam markers. Pure, so
/// the go-red arm can run it over planted text.
let private readsOutsideSeam (source: string) : string list =
    let lines = source.Split '\n'
    let mutable inSeam = false

    [
        for line in lines do
            if line.Contains("SEAM-" + "BEGIN") then
                inSeam <- true
            elif line.Contains("SEAM-" + "END") then
                inSeam <- false
            elif not inSeam then
                let trimmed = line.Trim()

                let reads =
                    trimmed.Contains "pair.Target"
                    || trimmed.Contains "pair.Source"
                    || trimmed.Contains ".ConsentedTarget"
                    || trimmed.Contains(pairType + ".ofMinted")

                if reads && not (trimmed.StartsWith "//") then
                    yield trimmed
    ]

let private auditTests =
    testList "audit, signing, the seam and the composition" [

        test "both sides audit each run, and the two records cite each other" {
            let w = world ()
            commitSource w north [ row "sku-1" 100m 10m ]
            let grant = grantInForce w north
            let receipt = published w north grant.GrantId

            let sourceRecord, sourcePayload =
                publicationEvents w north
                |> List.find (fun (e, _) -> e.EventType = FactPublicationEvents.PublishedType)

            let targetRecord, targetPayload =
                publicationEvents w group
                |> List.find (fun (e, _) -> e.EventType = FactPublicationEvents.ReceivedType)

            Expect.equal sourceRecord.Id receipt.SourceRecordId "the source record is the receipt's"
            Expect.equal targetRecord.Id receipt.TargetRecordId "the target record is the receipt's"
            Expect.equal sourcePayload.CounterpartRecordId (Some targetRecord.Id) "the source cites the target"
            Expect.equal targetPayload.CounterpartRecordId (Some sourceRecord.Id) "the target cites the source"
            Expect.equal sourcePayload.PublicationRunId targetPayload.PublicationRunId "one run id on both"
            Expect.equal targetPayload.OriginRun receipt.OriginRun "the target names the origin run"
        }

        test "owner acts are audited in the acting team's scope" {
            let w = world ()
            let grant = grantInForce w north

            let consentedIn scopeId =
                publicationEvents w scopeId
                |> List.filter (fun (e, _) -> e.EventType = FactPublicationEvents.ConsentedType)
                |> List.map (fun (_, p) -> p.ByUserId)

            Expect.equal (consentedIn north) [ Some(UserId "ann") ] "the source owner's consent, in the source"
            Expect.equal (consentedIn group) [ Some(UserId "cat") ] "the target owner's consent, in the target"
            Expect.equal grant.SourceConsent.Value.ByUserId (UserId "ann") "recorded on the grant"
        }

        test "a refused run is audited on the source side and writes nothing" {
            let w = world ()
            let grant = propose w north
            publish w north grant.GrantId |> ignore

            let refused =
                publicationEvents w north
                |> List.filter (fun (e, _) -> e.EventType = FactPublicationEvents.RefusedType)

            Expect.hasLength refused 1 "one refusal record"
            Expect.stringContains (snd refused.Head).Reason.Value "not in force" "naming why"

            Expect.isEmpty
                (publicationEvents w group
                 |> List.filter (fun (e, _) -> e.EventType = FactPublicationEvents.ReceivedType))
                "no receipt"
        }

        test "the regulated profile signs each run and the seam verifies it" {
            let w =
                worldWith {
                    defaults with
                        Signing = PublicationSigning.SignedCertificate
                }

            commitSource w north [ row "sku-1" 100m 10m ]
            let grant = grantInForce w north
            let receipt = published w north grant.GrantId
            Expect.equal receipt.Signing PublicationSigning.SignedCertificate "signed"

            let _, payload =
                publicationEvents w group
                |> List.find (fun (e, _) -> e.EventType = FactPublicationEvents.ReceivedType)

            Expect.equal payload.SignatureKeyId (Some "publication-v1") "the target records the key"
            Expect.isNonEmpty (groupRows w) "and the rows arrived"
        }

        test "a signature the target cannot verify writes nothing" {
            let w =
                worldWith {
                    defaults with
                        Signing = PublicationSigning.SignedCertificate
                        Verifier = Some(fun _ -> RefusingVerifier() :> IArtefactVerifier)
                }

            commitSource w north [ row "sku-1" 100m 10m ]
            let grant = grantInForce w north

            match publish w north grant.GrantId with
            | Error(PublicationSignatureRefused _) -> ()
            | other -> failtestf "expected a signature refusal, got %A" other

            Expect.isEmpty (groupRows w) "nothing written"
            Expect.isEmpty (ledgerBlobs w group) "nothing recorded"
        }

        test "the regulated profile without a signer fails at construction" {
            let w = world ()

            Expect.throws
                (fun () ->
                    FactPublication.createWith
                        (FactPublicationConfig.signed (FactPublicationConfig.create [ groupTarget ]))
                        w.Store
                        w.Storage
                        w.Events
                        (FactDisclosureGate.create w.Store w.Events)
                        tables
                        (Some registry)
                        None
                        teamRole
                        None
                        None
                        (fun () -> DateTime.UtcNow)
                    |> ignore)
                "SignedCertificate needs a signer and a verifier"
        }

        test "the two-scope form is built from two minted scopes only" {
            Expect.isError (ResolvedScopePair.ofMinted ResolvedScope.anonymous (teamScope group)) "anonymous source"
            Expect.isError (ResolvedScopePair.ofMinted (teamScope north) ResolvedScope.anonymous) "anonymous target"
            Expect.isError (ResolvedScopePair.ofMinted (teamScope north) (teamScope north)) "one scope twice"

            match ResolvedScopePair.ofMinted (teamScope north) (teamScope group) with
            | Ok pair -> Expect.equal (pair.Source.ScopeId, pair.Target.ScopeId) (north, group) "source then target"
            | Error e -> failtest e
        }

        test "the seam classifier fires on every read outside the markers (go-red) and is quiet inside them" {
            let planted =
                String.concat "\n" [
                    "let a = pair.Target.ScopeId"
                    "let b = entry.ConsentedTarget"
                    "// " + "SEAM-" + "BEGIN"
                    "let c = pair.Target.ScopeId"
                    "// " + "SEAM-" + "END"
                    "let d = " + pairType + ".ofMinted x y"
                ]

            Expect.hasLength (readsOutsideSeam planted) 3 "two reads and a pair built outside, none inside"
        }

        test "the fact tier's only holder of two teams' scopes is the one seam" {
            let src = Path.Combine(ArchitectureFitness.repoRoot (), "src")
            let pruned = set [ "bin"; "obj"; "node_modules"; "output"; ".fable" ]

            let rec sources (dir: string) : string seq = seq {
                yield! Directory.EnumerateFiles(dir, "*.fs")

                for sub in Directory.EnumerateDirectories dir do
                    if not (pruned.Contains(Path.GetFileName sub)) then
                        yield! sources sub
            }

            let relative (path: string) =
                Path.GetRelativePath(src, path).Replace('\\', '/')

            let holders =
                sources src
                |> Seq.map (fun path -> relative path, path)
                |> Seq.filter (fun (rel, _) -> rel <> pairDefinition && not (rel.Contains ".Tests/"))
                |> Seq.filter (fun (_, path) -> (File.ReadAllText path).Contains pairType)
                |> Seq.map fst
                |> List.ofSeq

            Expect.equal holders [ seamHome ] "a second holder of the pair is a second read across teams"

            let seam = File.ReadAllText(Path.Combine(src, seamHome))
            Expect.stringContains seam ("SEAM-" + "BEGIN") "the seam is marked"

            match readsOutsideSeam seam with
            | [] -> ()
            | found ->
                failtestf
                    "the pair or the target consent's scope is read outside the seam:\n%s"
                    (found |> List.map (fun l -> "  " + l) |> String.concat "\n")
        }

        test "a deployment with no grant writes nothing anywhere" {
            let w = world ()
            commitSource w north [ row "sku-1" 100m 10m ]

            for scopeId in [ north; south; group ] do
                Expect.isEmpty (ledgerBlobs w scopeId) (sprintf "no publication ledger in %s" scopeId)
                Expect.isEmpty (publicationEvents w scopeId) (sprintf "no publication audit in %s" scopeId)

            Expect.isEmpty (currentFacts w group) "and no fact in the would-be target"
        }

        test "the compose knob leaves a deployment without the fact store unchanged" {
            let app = {
                ServerApp.empty with
                    Config = {
                        ServerApp.empty.Config with
                            Stores = {
                                ServerApp.empty.Config.Stores with
                                    FactStore = FeatureMode.Disabled
                            }
                    }
            }

            let composed =
                FactsCompose.withOptions
                    {
                        FactsComposeOptions.defaults with
                            FactPublication = Some(FactPublicationConfig.create [ groupTarget ])
                    }
                    app

            Expect.isTrue (obj.ReferenceEquals(app, composed)) "FeatureMode.Disabled: the very same app"
        }
    ]

// ─── 6. Consolidation runs keep the composed writer ─────────────────

/// Records every notification a channel is handed, by scope.
type private RecordingChannel() =
    let published = ConcurrentQueue<string * Notification>()

    /// The browse run notices published under a scope, in order.
    member _.RunNotices(scopeId: string) : FactTableRunNotice list =
        published
        |> Seq.choose (fun (scope, notification) ->
            match notification with
            | CustomNotification(key, payload) when
                scope = scopeId && key = FactBrowseLinks.RunCommittedNotificationKey
                ->
                Some(
                    JsonSerializer.Deserialize<FactTableRunNotice>(
                        payload,
                        ToolUp.Remoting.Json.SystemTextJson.PlatformJson.options
                    )
                )
            | _ -> None)
        |> List.ofSeq

    interface INotificationChannel with
        member _.Publish(scopeId, notification) = async { published.Enqueue((scopeId, notification)) }

        member _.Subscribe(_, _) =
            async.Return Unchecked.defaultof<NotificationSubscriptionId>

        member _.Unsubscribe _ = async.Return()

/// A world whose composed writer is decorated the way `withFactBrowse`
/// decorates it: every committed run publishes one notice to its scope.
let private notifyingWorld () : World * RecordingChannel =
    let channel = RecordingChannel()

    let w =
        worldWith {
            defaults with
                Decorate = FactBrowseHandler.notifyingWriter channel
        }

    w, channel

let private composedWriterTests =
    testList "consolidation runs keep the composed writer" [

        test "an ordinary run raises one browse notice in its own scope (the probe below is not vacuous)" {
            let w, channel = notifyingWorld ()
            commitSource w north [ row "sku-1" 100m 10m ]

            Expect.equal
                (channel.RunNotices north |> List.map _.TableId)
                [ regionalSales.Id ]
                "the source run notified its own scope once"
        }

        test "a consolidation run raises the same per-run browse notice an ordinary run does" {
            let w, channel = notifyingWorld ()
            commitSource w north [ row "sku-1" 100m 10m; row "sku-2" 300m 30m ]
            let grant = grantInForce w north
            let receipt = published w north grant.GrantId

            match channel.RunNotices group with
            | [ notice ] ->
                Expect.equal notice.TableId groupSales.Id "the notice names the target table"
                Expect.equal notice.RowCount 2 "and carries the consolidation run's counts"
                Expect.equal notice.New 2 "both rows are new to the target"

                let runs =
                    w.Writer.Runs(TestScope.resolved group, groupSales.Id)
                    |> Async.RunSynchronously
                    |> Result.defaultWith (fun e -> failtestf "runs: %s" (FactTableWriteError.describe e))

                Expect.equal (runs |> List.map _.RunId) [ notice.RunId ] "the notice names the run the writer holds"

                Expect.equal
                    (Some(
                        FactTableWatermark.render (
                            runs.Head.Status
                            |> function
                                | FactTableRunStatus.Committed c -> c.Watermark
                                | other -> failtestf "the run is %A" other
                        )
                    ))
                    (Some receipt.TargetRun)
                    "the receipt names that run's watermark"
            | other -> failtestf "expected one notice in the target scope, got %d" other.Length

            for fact in groupRows w do
                Expect.equal fact.Method (Imported(PublicationGrant.certificateRef grant)) "still Imported"
        }

        test "a refresh is a consolidation run too, and notifies once" {
            let w, channel = notifyingWorld ()
            commitSource w north [ row "sku-1" 100m 10m ]
            let grant = grantInForce w north
            published w north grant.GrantId |> ignore

            asUser owners[north] north (w.Publication.Revoke(teamScope north, grant.GrantId))
            |> Result.defaultWith (fun e -> failtestf "revoke: %s" (PublicationRefusal.describe e))
            |> ignore

            w.Publication.Refresh(teamScope group, groupSales.Id)
            |> Async.RunSynchronously
            |> Result.defaultWith (fun e -> failtestf "refresh: %s" (PublicationRefusal.describe e))
            |> ignore

            match channel.RunNotices group with
            | [ _; refresh ] ->
                Expect.equal refresh.RowCount 0 "the refresh left no row from the withdrawn origin"
                Expect.equal refresh.Removed 1 "and its notice counts the removal"
            | other -> failtestf "expected two notices in the target scope, got %d" other.Length
        }
    ]


// ─── 7. Grants survive a restart ─────────────────────────────────────

/// A carrier over the key ring the world's own storage persists — what a
/// restarted process builds over the same deployment.
let private ringOf (w: World) : ScopeCarrier =
    ScopeCarrier.ofKeyRepository (BlobXmlRepository(w.Storage :> BlobStorage.IBlobStorage))

let private durableWorld () =
    worldWith { defaults with Durable = true }

/// The persisted grant record, as the store holds it.
let private grantBlob (w: World) (grantId: string) : string =
    (w.Storage :> BlobStorage.IBlobStorage).Download("_platform", "_fact-publication/grants/" + grantId + ".json")
    |> Async.RunSynchronously
    |> Result.map Text.Encoding.UTF8.GetString
    |> Result.defaultWith (fun e -> failtestf "grant blob: %s" e)

let private rewriteGrantBlob (w: World) (grantId: string) (edit: string -> string) : unit =
    let before = grantBlob w grantId
    let after = edit before
    Expect.notEqual after before "the planted edit changed the record"

    (w.Storage :> BlobStorage.IBlobStorage)
        .Upload("_platform", "_fact-publication/grants/" + grantId + ".json", Text.Encoding.UTF8.GetBytes after)
    |> Async.RunSynchronously
    |> Result.defaultWith (fun e -> failtestf "rewrite: %s" e)
    |> ignore

let private revenueOf (w: World) (sku: string) : Fact option =
    groupRows w
    |> List.tryFind (fun f -> f.Metric.Value = "revenue" && f.Subject.Path = [ north; sku ])

let private restartTests =
    testList "grants survive a restart (Phase 935)" [

        test "without a carrier, a restart forgets the grant — the pre-935 behaviour, pinned" {
            let w = world ()
            commitSource w north [ row "sku-1" 100m 10m ]
            let grant = grantInForce w north
            published w north grant.GrantId |> ignore

            let restarted = w.Restart None

            let held = asUser "ann" north (restarted.Grants(teamScope north))

            Expect.isEmpty held "a service built without a carrier holds nothing it did not record itself"

            match restarted.Publish(teamScope north, grant.GrantId) |> Async.RunSynchronously with
            | Error(PublicationGrantUnknown id) -> Expect.equal id grant.GrantId "the grant is gone"
            | other -> failtestf "expected the grant to be unknown after a restart, got %A" other
        }

        test "a grant recorded with a carrier survives a restart and keeps publishing" {
            let w = durableWorld ()
            commitSource w north [ row "sku-1" 100m 10m ]
            let grant = grantInForce w north
            published w north grant.GrantId |> ignore

            // A new process: a new service and a new carrier over the same
            // storage and the same key ring.
            let restarted = w.Restart(Some(ringOf w))

            let held = asUser "ann" north (restarted.Grants(teamScope north))

            match held with
            | [ restored ] ->
                Expect.equal restored.GrantId grant.GrantId "the grant is held again"
                Expect.isTrue (PublicationGrant.inForce restored) "with both consents in force"
            | other -> failtestf "expected the one grant, got %d" other.Length

            commitSource w north [ row "sku-1" 150m 15m ]

            match restarted.Publish(teamScope north, grant.GrantId) |> Async.RunSynchronously with
            | Ok _ -> ()
            | Error e -> failtestf "publish after a restart: %s" (PublicationRefusal.describe e)

            restarted.Refresh(teamScope group, groupSales.Id)
            |> Async.RunSynchronously
            |> Result.defaultWith (fun e -> failtestf "refresh: %s" (PublicationRefusal.describe e))
            |> ignore

            match revenueOf w "sku-1" with
            | Some fact -> Expect.equal fact.Value (scalar 150m) "the consolidation received the post-restart run"
            | None -> failtest "the origin's rows are gone after a restart"
        }

        test "a restart under a key ring that did not issue the tokens drops both consents, with a named reason" {
            let w = durableWorld ()
            commitSource w north [ row "sku-1" 100m 10m ]
            let grant = grantInForce w north
            published w north grant.GrantId |> ignore

            let restarted = w.Restart(Some(ScopeCarrier.ephemeral ()))

            match asUser "ann" north (restarted.Grants(teamScope north)) with
            | [ restored ] ->
                Expect.isFalse (PublicationGrant.inForce restored) "the grant is held, but not in force"

                Expect.equal
                    (PublicationGrant.missingConsents restored)
                    [ PublicationSide.Source; PublicationSide.Target ]
                    "both consents were dropped"
            | other -> failtestf "expected the one grant, got %d" other.Length

            let reasons =
                publicationEvents w group
                |> List.filter (fun (e, _) -> e.EventType = FactPublicationEvents.RefusedType)
                |> List.choose (fun (_, p) -> p.Reason)

            Expect.exists
                reasons
                (fun r ->
                    r.Contains "Target team's consent was not restored"
                    && r.Contains "not issued by this deployment")
                "the target's audit trail names why its consent was dropped"

            restarted.Refresh(teamScope group, groupSales.Id)
            |> Async.RunSynchronously
            |> ignore

            match
                currentFacts w group
                |> List.tryFind (fun f -> f.Subject.Path = [ north; "sku-1" ])
            with
            | Some { Value = Absent reason } ->
                Expect.stringContains reason "no longer in force" "the origin is withdrawn with a named reason"
            | other -> failtestf "expected the origin withdrawn, got %A" other
        }

        test "an edit of the persisted grant drops the consents it would re-point; a copied token redeems nothing" {
            let w = durableWorld ()
            commitSource w north [ row "sku-1" 100m 10m ]
            let grant = grantInForce w north
            let other = grantInForce w south

            // Widen the grant's visibility in the store.
            rewriteGrantBlob w grant.GrantId (fun json -> json.Replace("AggregatesOnly", "Full"))

            // Copy the south grant's target token onto nothing of its own:
            // lift it into the north grant's record in place of north's.
            let tokenOf (json: string) =
                let doc = Text.Json.JsonDocument.Parse json
                doc.RootElement.GetProperty("TargetConsentToken").GetString()

            let southToken = tokenOf (grantBlob w other.GrantId)

            rewriteGrantBlob w other.GrantId (fun json -> json.Replace(southToken, tokenOf (grantBlob w grant.GrantId)))

            let restarted = w.Restart(Some(ringOf w))
            let held = asUser "ann" north (restarted.Grants(teamScope north))

            match held |> List.tryFind (fun g -> g.GrantId = grant.GrantId) with
            | Some restored ->
                Expect.equal restored.Visibility PublicationVisibility.Full "the edit is in the record"
                Expect.isFalse (PublicationGrant.inForce restored) "but no consent speaks for it"
            | None -> failtest "expected the edited grant"

            match asUser "bob" south (restarted.Grants(teamScope south)) with
            | [ restored ] ->
                Expect.equal
                    (PublicationGrant.missingConsents restored)
                    [ PublicationSide.Target ]
                    "the lifted token was issued for another grant: the target consent is dropped, the source's stands"
            | other -> failtestf "expected the south grant, got %d" other.Length
        }

        // The store keeps the record outright, so a party that
        // can write it can put back a copy from before a withdrawal. Its
        // tokens were issued by this deployment for this grant and these
        // consents, so they redeem; only the audit trail says the record is
        // stale. Pinned red first: the replayed grant came back in force.
        test "a record replayed from before a withdrawal is dropped on restore, naming the withdrawal" {
            let w = durableWorld ()
            commitSource w north [ row "sku-1" 100m 10m ]
            let grant = grantInForce w north
            let beforeWithdrawal = grantBlob w grant.GrantId

            asUser "ann" north (w.Publication.Revoke(teamScope north, grant.GrantId))
            |> Result.defaultWith (fun e -> failtestf "revoke: %s" (PublicationRefusal.describe e))
            |> ignore

            rewriteGrantBlob w grant.GrantId (fun _ -> beforeWithdrawal)

            let restarted = w.Restart(Some(ringOf w))

            match asUser "ann" north (restarted.Grants(teamScope north)) with
            | [ restored ] ->
                Expect.isFalse (PublicationGrant.inForce restored) "the replayed grant is not back in force"

                Expect.equal
                    (PublicationGrant.missingConsents restored)
                    [ PublicationSide.Source; PublicationSide.Target ]
                    "neither replayed consent stands"
            | other -> failtestf "expected the one grant, got %d" other.Length

            match restarted.Publish(teamScope north, grant.GrantId) |> Async.RunSynchronously with
            | Ok _ -> failtest "a replayed pre-withdrawal record published"
            | Error _ -> ()

            for team in [ north; group ] do
                let reasons =
                    publicationEvents w team
                    |> List.filter (fun (e, _) -> e.EventType = FactPublicationEvents.RefusedType)
                    |> List.choose (fun (_, p) -> p.Reason)

                Expect.exists
                    reasons
                    (fun r ->
                        r.Contains "older than the latest owner act"
                        && r.Contains FactPublicationEvents.RevokedType)
                    (sprintf "the %s team's audit trail names the withdrawal the record predates" team)
        }

        test "a current record restores in force when the trail is checked" {
            let w = durableWorld ()
            commitSource w north [ row "sku-1" 100m 10m ]
            let grant = grantInForce w north
            let current = grantBlob w grant.GrantId

            // A current record restores untouched: the check costs a
            // consistent store nothing.
            let restarted = w.Restart(Some(ringOf w))

            match asUser "ann" north (restarted.Grants(teamScope north)) with
            | [ restored ] -> Expect.isTrue (PublicationGrant.inForce restored) "a current record is in force"
            | other -> failtestf "expected the one grant, got %d" other.Length

            Expect.equal (grantBlob w grant.GrantId) current "and the record is not rewritten"
        }

        test "a withdrawal is persisted without any carried scope" {
            let w = durableWorld ()
            commitSource w north [ row "sku-1" 100m 10m ]
            let grant = grantInForce w north

            asUser "ann" north (w.Publication.Revoke(teamScope north, grant.GrantId))
            |> Result.defaultWith (fun e -> failtestf "revoke: %s" (PublicationRefusal.describe e))
            |> ignore

            let json = grantBlob w grant.GrantId
            let doc = Text.Json.JsonDocument.Parse json

            for field in [ "SourceConsentToken"; "TargetConsentToken" ] do
                let token = doc.RootElement.GetProperty field

                Expect.isTrue
                    (token.ValueKind = Text.Json.JsonValueKind.Null)
                    (sprintf "%s is dropped when the grant is withdrawn" field)
        }
    ]

// ─── 8. A consolidation into a delegate-bound table ──────────────────

/// The target's current facts for one cell, asked of the COMPOSED store at
/// the cell's subject — a point read, which a delegated table answers by
/// minting the row it holds.
let private cellAt (w: World) (metricId: string) (path: string list) : Fact list =
    w.Store.Query(
        teamScope group,
        FactQuery.forSubjectMetric
            {
                Hierarchy = groupProducts.Id
                Path = path
            }
            (MetricRef metricId)
    )
    |> TestScope.ok
    |> Async.RunSynchronously

let private delegateTargetTests =
    testList "a consolidation into a delegate-bound table (Phase 938)" [

        test "a consolidation into a delegate-bound table writes Imported rows" {
            let w = worldWith { defaults with DelegateTarget = true }
            commitSource w north [ row "sku-1" 100m 10m; row "sku-2" 300m 30m ]
            let grant = grantInForce w north

            // This consolidation was once refused here with
            // FactTableNotBoundHere, because only the default writer read a
            // staged provenance.
            let receipt = published w north grant.GrantId
            Expect.isNonEmpty receipt.TargetRun "the consolidation committed a run of the target"

            match cellAt w "revenue" [ north; "sku-1" ] with
            | [ fact ] ->
                Expect.equal fact.Value (scalar 100m) "the origin's value"

                Expect.equal
                    fact.Method
                    (Imported(PublicationGrant.certificateRef grant))
                    "Imported, naming the grant's certificate"

                Expect.stringContains
                    (fact.Evidence.TriggerRef |> Option.defaultValue "")
                    ("origin:" + north)
                    "the evidence names the origin"
            | other -> failtestf "expected one current fact, got %d" other.Length

            let runs =
                w.Writer.Runs(TestScope.resolved group, groupSales.Id)
                |> Async.RunSynchronously
                |> Result.defaultWith (fun e -> failtestf "runs: %s" (FactTableWriteError.describe e))

            Expect.hasLength runs 1 "the delegate writer holds the consolidation run"
        }

        test "a withdrawal from a delegate-bound table supersedes the quoted rows, naming the withdrawal" {
            let w = worldWith { defaults with DelegateTarget = true }
            commitSource w north [ row "sku-1" 100m 10m ]
            let grant = grantInForce w north
            published w north grant.GrantId |> ignore

            // Quote the row, so the fact tier holds a head to withdraw.
            Expect.hasLength (cellAt w "revenue" [ north; "sku-1" ]) 1 "quoted before the withdrawal"

            asUser owners[north] north (w.Publication.Revoke(teamScope north, grant.GrantId))
            |> Result.defaultWith (fun e -> failtestf "revoke: %s" (PublicationRefusal.describe e))
            |> ignore

            w.Publication.Refresh(teamScope group, groupSales.Id)
            |> Async.RunSynchronously
            |> Result.defaultWith (fun e -> failtestf "refresh: %s" (PublicationRefusal.describe e))
            |> ignore

            match cellAt w "revenue" [ north; "sku-1" ] with
            | [ { Value = Absent reason } as fact ] ->
                Expect.stringContains reason "withdrawn" "the absence names the withdrawal"

                Expect.equal fact.Method (Imported(PublicationGrant.certificateRef grant)) "in the origin's own lineage"
            | other -> failtestf "expected the quoted row withdrawn, got %A" other
        }
    ]


// ─── Composition does no I/O ─────────────────────────────────────────
//
// The durable publication service restored its grants in its constructor
// and the coherence check's start step scheduled its job synchronously, so
// a slow blob store or scheduler stalled whoever was composing. Both are
// pinned here over a substrate that does not answer until released.

/// Holds every listing and download until `Release`.
type private HeldStorage(inner: BlobStorage.IBlobStorage) =
    let released =
        System.Threading.Tasks.TaskCompletionSource<unit>(
            System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously
        )

    member _.Release() = released.TrySetResult() |> ignore

    interface BlobStorage.IBlobStorage with
        member _.CanComposeFrom = false

        member _.ComposeFrom(_, _, _) =
            BlobStorage.composeNotSupported "test double"

        member _.Upload(container, blobName, content) =
            inner.Upload(container, blobName, content)

        member _.Download(container, blobName) = async {
            do! released.Task |> Async.AwaitTask
            return! inner.Download(container, blobName)
        }

        member _.Delete(container, blobName) = inner.Delete(container, blobName)

        member _.List(container, prefix) = async {
            do! released.Task |> Async.AwaitTask
            return! inner.List(container, prefix)
        }

        member _.Exists(container, blobName) = inner.Exists(container, blobName)
        member _.GetMetadata(container, blobName) = inner.GetMetadata(container, blobName)

        member _.DownloadRange(container, blobName, offset, length) =
            inner.DownloadRange(container, blobName, offset, length)

        member _.Erase(container, prefix, policy, dryRun) =
            inner.Erase(container, prefix, policy, dryRun)

/// A scheduler whose `Schedule` does not answer until `Release`.
type private HeldScheduler() =
    let released =
        System.Threading.Tasks.TaskCompletionSource<unit>(
            System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously
        )

    let scheduled = ConcurrentQueue<JobRegistration>()

    member _.Release() = released.TrySetResult() |> ignore
    member _.Scheduled = List.ofSeq scheduled

    interface IJobScheduler with
        member _.RegisterHandler(_, _) = ()
        member _.RegisterHandlerAsync(_, _) = async { return Ok() }

        member _.Schedule(registration: JobRegistration) = async {
            do! released.Task |> Async.AwaitTask
            scheduled.Enqueue registration
            return Ok(Scheduled(Guid.NewGuid()))
        }

        member _.Schedule(_: ResolvedScope, registration: JobRegistration) = async {
            do! released.Task |> Async.AwaitTask
            scheduled.Enqueue registration
            return Ok(Scheduled(Guid.NewGuid()))
        }

        member _.Cancel(_, _) = async { return Ok() }
        member _.Disable(_, _) = async { return Ok() }
        member _.Enable(_, _) = async { return Ok() }
        member _.Get(_, _) = async { return None }
        member _.ListJobsUnderKey(_, _, _) = async { return [] }

        member _.ListJobs _ = async { return [] }
        member _.GetRecentRuns(_, _, _) = async { return [] }
        member _.TriggerOnce(_, _, _) = async { return Ok() }
        member _.NotifyEventWritten(_, _, _) = async { return () }

let startupTests =
    testList "composition does no I/O" [

        test "building the durable publication service returns before its grants can be read" {
            let held = ref None

            let building =
                System.Threading.Tasks.Task.Run(fun () ->
                    worldWith {
                        defaults with
                            Durable = true
                            PublicationStorage =
                                fun storage ->
                                    let h = HeldStorage(storage)
                                    held.Value <- Some h
                                    h :> BlobStorage.IBlobStorage
                    })

            let returned = building.Wait(TimeSpan.FromSeconds 10.0)

            // Release whatever happened, so a red run does not leak a
            // blocked thread into the rest of the pack.
            held.Value |> Option.iter _.Release()

            Expect.isTrue returned "the constructor did not wait on the blob store"

            let w = building.Result
            let grants = w.Publication.Grants(teamScope north) |> Async.RunSynchronously
            Expect.isEmpty grants "the first call restored (nothing) and answered"
        }

        test "the coherence check's start step returns without waiting on the scheduler" {
            let app =
                {
                    ServerApp.empty with
                        Config = {
                            ServerApp.empty.Config with
                                Stores = {
                                    ServerApp.empty.Config.Stores with
                                        FactStore = FeatureMode.Enabled
                                }
                        }
                }
                |> FactsCompose.withOptions {
                    FactsComposeOptions.defaults with
                        CoherenceChecks =
                            Some(
                                CoherenceCheckSchedule.create CoherenceConfig.defaults (Trigger.CronTrigger "0 3 * * *") [
                                    {
                                        Name = north
                                        UserId = UserId("svc-" + north)
                                        DisplayName = "the north sweep principal"
                                    }
                                ]
                            )
                }

            // The platform's declared-principal resolver, bound to a resolver
            // that resolves the sweep principal to the north shard.
            let declared =
                DeclaredPrincipalResolver(
                    ToolUp.Platform.Testing.Fakes.TestSubjectResolver(Subject.AuthenticatedUser "declared"),
                    fun _ ->
                        Some(
                            {
                                ScopeId = north
                                Container = north
                                Persist = true
                            }
                            : StorageScope
                        )
                )

            let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore
            let scheduler = HeldScheduler()
            let services = Microsoft.Extensions.DependencyInjection.ServiceCollection()

            services
                .AddSingleton<ILogger>(Logger.silent)
                .AddSingleton<IEventStore>(events)
                .AddSingleton<BlobStorage.IBlobStorage>(InMemoryBlobStorage())
                .AddSingleton<INotificationChannel>(
                    NotificationChannel.InMemoryNotificationChannel(None) :> INotificationChannel
                )
                .AddSingleton<IJobScheduler>(scheduler)
                .AddSingleton<DeclaredPrincipalResolver>(declared)
            |> ignore

            let configured =
                match ServerApp.serviceConfig app with
                | Some configure -> configure services
                | None -> failtest "the coherence check registered nothing"

            use provider =
                Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider
                    configured

            // The coherence check's own start step, among those the fact
            // store composes beside it.
            let hosted =
                configured
                |> Seq.choose (fun d ->
                    match d.ImplementationInstance with
                    | :? ToolUp.Platform.Compose.PendingAdmission as pending when
                        pending.Record.Id = ToolUp.Platform.Compose.BackgroundUnit.id "fact-coherence-check-scheduling"
                        ->
                        Some(
                            pending.Hosted.ImplementationFactory.Invoke provider
                            :?> Microsoft.Extensions.Hosting.IHostedService
                        )
                    | _ -> None)
                |> List.ofSeq

            Expect.equal hosted.Length 1 "one start step"

            let starting =
                System.Threading.Tasks.Task.Factory.StartNew(fun () ->
                    hosted.Head.StartAsync(Threading.CancellationToken.None))

            let returned = starting.Wait(TimeSpan.FromSeconds 10.0)
            scheduler.Release()

            Expect.isTrue returned "StartAsync handed back a task rather than blocking on Schedule"
            starting.Result.Wait(TimeSpan.FromSeconds 10.0) |> ignore
            Expect.equal scheduler.Scheduled.Length 1 "and the job was scheduled once the scheduler answered"
        }
    ]

// ─── A publication page's narrative read fails closed ───────────────
//
// `PublicationRead.latestNarrative` serves a fact's value only when it has
// an affirmative verdict at `FactNarrativePublication`. With no disclosure
// gate composed there is nothing to give one, so the narrative is served
// with every fact it cites withheld and named under
// `FactDisclosureVerdict.NoDisclosureGateRef`, the marker every door names;
// a narrative citing none is served as stored.

let private boardReaders: ToolUp.PublicRendering.PublicationAudience = {
    Readers = [ "board-readers" ]
    PublishingScope = north
}

let private boardReader: AccessContext = {
    AccessContexts.forSubject (AuthenticatedUser "rhea") with
        TokenRoles = [ "board-readers" ]
        Admission = Auth.PrincipalAdmission.PublicationReader
}

/// A one-paragraph narrative whose metric cites `factRef`, when there is one.
let private boardReport (title: string) (factRef: string option) : Narrative.NarrativeDocument = {
    Title = title
    Subtitle = None
    Sections = [
        {
            Id = "headline"
            Heading = "Headline"
            Subheading = None
            Elements = [ Narrative.Paragraph [ Narrative.Metric("Revenue", "1,204", factRef) ] ]
        }
    ]
    Provenance = None
    Lang = None
    CanonicalUrl = None
}

/// A narrative store holding `document`, published in the board's scope
/// under the tag the reads ask for.
let private boardStore (document: Narrative.NarrativeDocument) : INarrativeStore =
    let store = InMemoryNarrativeStore() :> INarrativeStore

    store.PublishTagged(north, "Board", None, document, [ "run:board" ])
    |> Async.RunSynchronously
    |> ignore

    store

/// The publication audit rows written under the board's scope: event type,
/// outcome and detail.
let private boardAudit (events: IEventStore) : (string * string * string) list =
    events.ReadBySource(north, ToolUp.PublicRendering.PublicationAudit.SourceModule)
    |> Async.RunSynchronously
    |> List.map (fun e ->
        let row =
            JsonSerializer.Deserialize<ToolUp.PublicRendering.PublicationAuditRow>(
                e.Payload,
                JsonSerializerOptions(JsonSerializerDefaults.Web)
            )

        e.EventType, row.Outcome, Option.defaultValue "" row.Detail)

/// Expect every lookup in `outcomes` to have served the board's narrative
/// with exactly `denied` withheld and named: each value replaced by the
/// marker naming its policy, the "Withheld values" note appended, and the
/// stated figure never served.
let private expectWithheld
    (outcomes: (string * ToolUp.PublicRendering.PublicationNarrative) list)
    (denied: (string * CitationVerdict) list)
    why
    =
    for lookup, outcome in outcomes do
        match outcome with
        | ToolUp.PublicRendering.PublicationNarrative.Served(_, document, withheld) ->
            let text = sprintf "%A" document
            Expect.equal document.Title "Board report" $"{lookup}: {why}: the narrative is served"
            Expect.equal withheld denied $"{lookup}: {why}"

            for reference, verdict in denied do
                Expect.stringContains
                    text
                    (Narrative.NarrativeFacts.notDisclosableMarker (CitationDisclosure.markerRef verdict))
                    $"{lookup}: {why}: the marker names the policy"

                Expect.stringContains text reference $"{lookup}: {why}: the note names the reference"

            Expect.stringContains text "Withheld values" $"{lookup}: {why}: the note is appended"
            Expect.isFalse (text.Contains "1,204") $"{lookup}: {why}: never the value"
        | other -> failtestf "%s: %s: expected Served, got %A" lookup why other

/// Expect every lookup in `outcomes` to have served the board's narrative as
/// stored: the figure in full, nothing withheld and no note.
let private expectServedInFull (outcomes: (string * ToolUp.PublicRendering.PublicationNarrative) list) why =
    for lookup, outcome in outcomes do
        match outcome with
        | ToolUp.PublicRendering.PublicationNarrative.Served(_, document, withheld) ->
            let text = sprintf "%A" document
            Expect.equal document.Title "Board report" $"{lookup}: {why}: the narrative"
            Expect.isEmpty withheld $"{lookup}: {why}: nothing withheld"
            Expect.stringContains text "1,204" $"{lookup}: {why}: the figure is served"
            Expect.isFalse (text.Contains "Withheld values") $"{lookup}: {why}: no note"
        | other -> failtestf "%s: %s: expected Served, got %A" lookup why other

let private publicationReadTests =
    testList "Phase 1586 — a publication's narrative read fails closed" [

        testCaseAsync
            "no disclosure gate: a narrative citing a fact is served with the fact withheld and named, the withholding audited"
        <| async {
            let store = boardStore (boardReport "Board report" (Some "fact-rev"))
            let events = Fakes.TestEventStore() :> IEventStore

            let! outcome =
                ToolUp.PublicRendering.PublicationRead.latestNarrative
                    defaultWording
                    store
                    None
                    (Some events)
                    boardReaders
                    "reports/latest"
                    "run:board"
                    boardReader

            expectWithheld
                [ "latest", outcome ]
                [
                    "fact-rev", CitationVerdict.Withheld FactDisclosureVerdict.NoDisclosureGateRef
                ]
                "every cited fact, under the no-gate policy ref"

            match boardAudit events with
            | [ eventType, outcome, detail ] ->
                Expect.equal eventType ToolUp.PublicRendering.PublicationAudit.WithheldType "a withholding row"
                Expect.equal outcome "withheld" "the outcome"
                Expect.stringContains detail "fact-rev" "names the fact"

                Expect.stringContains detail FactDisclosureVerdict.NoDisclosureGateRef "names why: no gate is composed"

                Expect.isFalse (detail.Contains "1,204") "never the value"
            | rows -> failtestf "expected one audit row, got %A" rows
        }

        testCaseAsync "no disclosure gate: a narrative citing no fact is served, as before"
        <| async {
            let store = boardStore (boardReport "Board report" None)
            let events = Fakes.TestEventStore() :> IEventStore

            match!
                ToolUp.PublicRendering.PublicationRead.latestNarrative
                    defaultWording
                    store
                    None
                    (Some events)
                    boardReaders
                    "reports/latest"
                    "run:board"
                    boardReader
            with
            | ToolUp.PublicRendering.PublicationNarrative.Served(_, document, withheld) ->
                Expect.equal document.Title "Board report" "the narrative"
                Expect.isEmpty withheld "nothing withheld"
            | other -> failtestf "a fact-free narrative needs no gate, got %A" other

            Expect.equal
                (boardAudit events |> List.map (fun (t, o, _) -> t, o))
                [ ToolUp.PublicRendering.PublicationAudit.NarrativeReadType, "read" ]
                "the read is audited"
        }

        testCaseAsync
            "a composed gate still decides: a fact it clears is served, a fact it denies is withheld and named"
        <| async {
            let store = boardStore (boardReport "Board report" (Some "fact-rev"))

            let gate (denied: Set<string>) =
                { new IFactDisclosureGate with
                    member _.Check(_scope, _principal, _surface, ids) = async {
                        return
                            ids
                            |> List.map (fun id ->
                                id,
                                (if denied.Contains id then
                                     FactNotDisclosable "Restricted:board-only"
                                 else
                                     FactDisclosable))
                            |> Map.ofList
                    }
                }

            let read denied =
                ToolUp.PublicRendering.PublicationRead.latestNarrative
                    defaultWording
                    store
                    (Some(CitationDisclosure.ofFactGate (gate denied), Some(teamScope north)))
                    None
                    boardReaders
                    "reports/latest"
                    "run:board"
                    boardReader

            let! cleared = read Set.empty
            expectServedInFull [ "latest", cleared ] "a cleared fact serves"

            let! denied = read (Set [ "fact-rev" ])

            expectWithheld
                [ "latest", denied ]
                [ "fact-rev", CitationVerdict.Withheld "Restricted:board-only" ]
                "the gate's own policy ref"
        }

        test "the no-gate marker has one definition, and the page and digest names read it" {
            Expect.equal
                ToolUp.PublicRendering.PublicationRead.NoDisclosureGateRef
                FactDisclosureVerdict.NoDisclosureGateRef
                "a published page names the one marker"

            Expect.equal
                ToolUp.Reporting.SubscriptionDigest.NoDisclosureGateRef
                FactDisclosureVerdict.NoDisclosureGateRef
                "so does a scheduled digest"
        }
    ]

// ─── A publication page judges every citation kind ──────────────────
//
// The read hands every citation a narrative carries to the composed
// citation gate, which judges each kind by the authority that owns it, at
// `FactNarrativePublication` in the publishing scope. The narrative is
// served with each citation not `Disclosable` withheld and named: one the
// gate refuses, one of a kind no resolver judges, one the gate gives no
// verdict for, a reference that reads as no citation at all, and any
// citation when no gate is composed, on the latest lookup and on the by-id
// lookup alike, and each withholding names the citation in its audit row.

/// A second reader of the board's publication, whom the citation gate
/// refuses.
let private otherBoardReader: AccessContext = {
    AccessContexts.forSubject (AuthenticatedUser "otto") with
        TokenRoles = [ "board-readers" ]
        Admission = Auth.PrincipalAdmission.PublicationReader
}

/// One reference of every kind but a Fact, as a narrative writes it.
let private nonFactReferences = [
    "calc:margin-q3"
    "fcst:revenue-q4"
    "mfact:churn-model"
    "view:regional-sales"
    "knowledge:policy-7"
    "session:s1:c1"
]

/// The questions a citation gate was asked: scope, principal, surface and
/// the citations.
type private CitationQuestion = string * string * FactEgressSurface * Narrative.NarrativeFacts.CitationRef list

/// A citation gate admitting every citation for a principal in `admits` and
/// withholding it, under a policy naming its kind, from anyone else.
let private citationGateAdmitting (admits: Set<string>) (asked: ResizeArray<CitationQuestion>) =
    { new ICitationDisclosureGate with
        member _.Disclose(scope, principal, surface, citations) = async {
            asked.Add((scope.ScopeId, principal, surface, citations))

            return
                citations
                |> List.map (fun citation ->
                    citation,
                    (if admits.Contains principal then
                         CitationVerdict.Disclosable
                     else
                         CitationVerdict.Withheld("Restricted:" + Narrative.NarrativeFacts.CitationRef.kind citation)))
                |> Map.ofList
        }
    }

/// Services composing the board's narrative citing `reference` (none:
/// citing nothing), `events`, and the fact disclosure gate and the citation
/// gate when given.
let private servicesFor
    (reference: string option)
    (facts: IFactDisclosureGate option)
    (citations: ICitationDisclosureGate option)
    (events: IEventStore)
    =
    let services = ServiceCollection()

    services.AddSingleton<INarrativeStore>(boardStore (boardReport "Board report" reference))
    |> ignore

    services.AddSingleton<IEventStore>(events) |> ignore

    facts
    |> Option.iter (fun gate -> services.AddSingleton<IFactDisclosureGate>(gate) |> ignore)

    citations
    |> Option.iter (fun gate -> services.AddSingleton<ICitationDisclosureGate>(gate) |> ignore)

    services.BuildServiceProvider()

/// Services composing the board's narrative citing `reference`, `events`,
/// a fact disclosure gate that knows no fact and, when given, `citations`.
let private boardServices (reference: string) (citations: ICitationDisclosureGate option) (events: IEventStore) =
    servicesFor (Some reference) (Some(CitationDoorFixtures.presetFacts Map.empty)) citations events

/// The citation `reference` reads as.
let private citationOf (reference: string) =
    Narrative.NarrativeFacts.CitationRef.tryParse reference |> Option.get

/// The board's narrative read over `provider` for `reader` by both lookups:
/// the latest, and the one stored under its id.
let private bothLookups (provider: IServiceProvider) (reader: AccessContext) = async {
    let store = provider.GetRequiredService<INarrativeStore>()
    let! listed = store.ListByTag(north, 1, Some "run:board")
    let id = string (List.exactlyOne listed).Id

    let! latest =
        ToolUp.PublicRendering.PublicationRead.latestNarrativeIn
            provider
            (Some(teamScope north))
            boardReaders
            "reports/latest"
            "run:board"
            reader
            None

    let! byId =
        ToolUp.PublicRendering.PublicationRead.narrativeByIdIn
            provider
            (Some(teamScope north))
            boardReaders
            ("reports/" + id)
            "run:board"
            id
            reader
            None

    return [ "latest", latest; "by id", byId ]
}

/// The withholding rows' details in the board's audit.
let private withheldDetails (events: IEventStore) : string list =
    boardAudit events
    |> List.filter (fun (eventType, _, _) -> eventType = ToolUp.PublicRendering.PublicationAudit.WithheldType)
    |> List.map (fun (_, _, detail) -> detail)

let private citationKindTests =
    testList "a publication page judges every citation kind" [

        for reference in nonFactReferences do
            testCaseAsync
                $"{reference}: served in full to a reader its gate admits, withheld and named to one it refuses, by both lookups"
            <| async {
                let events = Fakes.TestEventStore() :> IEventStore
                let asked = ResizeArray<CitationQuestion>()

                use provider =
                    boardServices reference (Some(citationGateAdmitting (Set [ "rhea" ]) asked)) events

                let! admitted = bothLookups provider boardReader
                expectServedInFull admitted "a reader the gate admits"

                let! refused = bothLookups provider otherBoardReader

                expectWithheld
                    refused
                    [
                        reference,
                        CitationVerdict.Withheld(
                            "Restricted:" + Narrative.NarrativeFacts.CitationRef.kind (citationOf reference)
                        )
                    ]
                    "a reader the gate refuses is served the citation withheld, it and its policy named"

                Expect.equal
                    (asked
                     |> Seq.map (fun (scope, principal, surface, _) -> scope, principal, surface)
                     |> List.ofSeq)
                    [
                        north, "rhea", FactNarrativePublication
                        north, "rhea", FactNarrativePublication
                        north, "otto", FactNarrativePublication
                        north, "otto", FactNarrativePublication
                    ]
                    "the citation gate judged every read, in the publishing scope, for the reader, at publication"

                match withheldDetails events with
                | [ latest; byId ] ->
                    for detail in [ latest; byId ] do
                        Expect.stringContains
                            detail
                            reference
                            "the withholding names the citation as the algebra writes it"

                        Expect.isFalse (detail.Contains "1,204") "never the value"
                | rows -> failtestf "expected two withholding rows, got %A" rows
            }

        testCaseAsync
            "no gate composed: a narrative citing any kind is served with the citation withheld under the shared marker, by both lookups"
        <| async {
            for reference in "fact-rev" :: nonFactReferences do
                let events = Fakes.TestEventStore() :> IEventStore
                use provider = servicesFor (Some reference) None None events
                let! outcomes = bothLookups provider boardReader

                expectWithheld
                    outcomes
                    [
                        reference, CitationVerdict.Withheld FactDisclosureVerdict.NoDisclosureGateRef
                    ]
                    $"{reference}: withheld under the one marker"

                for detail in withheldDetails events do
                    Expect.stringContains detail reference "names the citation"
                    Expect.stringContains detail FactDisclosureVerdict.NoDisclosureGateRef "names why"
        }

        testCaseAsync "the fact tier's citation gate with no resolver for a kind withholds that kind"
        <| async {
            let gate =
                CitationDoorFixtures.factTierGate (CitationDoorFixtures.presetFacts Map.empty) []

            for reference in nonFactReferences do
                let events = Fakes.TestEventStore() :> IEventStore
                use provider = boardServices reference (Some gate) events
                let! outcomes = bothLookups provider boardReader
                let citation = citationOf reference

                expectWithheld
                    outcomes
                    [ reference, CitationDisclosure.uncomposed citation ]
                    $"{reference}: no resolver composed for its kind"

                for detail in withheldDetails events do
                    Expect.stringContains
                        detail
                        (CitationDisclosure.describe citation (CitationDisclosure.uncomposed citation))
                        "the audit names the citation and why"
        }

        testCaseAsync "a fact gate alone judges Facts and withholds every other kind as uncomposed"
        <| async {
            let facts =
                CitationDoorFixtures.presetFacts (Map.ofList [ "fact-rev", FactDisclosable ])

            let events = Fakes.TestEventStore() :> IEventStore
            use cleared = servicesFor (Some "fact-rev") (Some facts) None events
            let! outcomes = bothLookups cleared boardReader

            expectServedInFull outcomes "a fact the fact gate clears"

            for reference in nonFactReferences do
                use provider = servicesFor (Some reference) (Some facts) None events
                let! outcomes = bothLookups provider boardReader

                expectWithheld
                    outcomes
                    [ reference, CitationDisclosure.uncomposed (citationOf reference) ]
                    $"{reference}: no resolver composed beside the fact gate"
        }

        testCaseAsync "a narrative citing nothing is served with a gate composed, and the gate is not asked"
        <| async {
            let events = Fakes.TestEventStore() :> IEventStore
            let asked = ResizeArray<CitationQuestion>()

            use provider =
                servicesFor None None (Some(citationGateAdmitting Set.empty asked)) events

            let! outcomes = bothLookups provider boardReader

            for lookup, outcome in outcomes do
                match outcome with
                | ToolUp.PublicRendering.PublicationNarrative.Served _ -> ()
                | other -> failtestf "%s: a narrative citing nothing needs no verdict, got %A" lookup other

            Expect.isEmpty asked "nothing to judge"

            Expect.equal
                (boardAudit events |> List.map (fun (t, o, _) -> t, o))
                [
                    ToolUp.PublicRendering.PublicationAudit.NarrativeReadType, "read"
                    ToolUp.PublicRendering.PublicationAudit.NarrativeReadType, "read"
                ]
                "each read audited"
        }

        testCaseAsync "a citation the gate gives no verdict for is withheld and named, its value never served"
        <| async {
            let silent =
                { new ICitationDisclosureGate with
                    member _.Disclose(_, _, _, _) = async.Return Map.empty
                }

            for reference in "fact-rev" :: nonFactReferences do
                let events = Fakes.TestEventStore() :> IEventStore
                use provider = boardServices reference (Some silent) events
                let! outcomes = bothLookups provider boardReader

                expectWithheld outcomes [ reference, CitationVerdict.Unresolved ] $"{reference}: no verdict, unresolved"
        }

        testCaseAsync "a reference that reads as no citation is withheld though the gate admits everything"
        <| async {
            let events = Fakes.TestEventStore() :> IEventStore
            let asked = ResizeArray<CitationQuestion>()

            use provider =
                boardServices "ledger:7" (Some(citationGateAdmitting (Set [ "rhea" ]) asked)) events

            let! outcomes = bothLookups provider boardReader

            expectWithheld outcomes [ "ledger:7", CitationVerdict.Unresolved ] "a kind outside the algebra"
            Expect.isEmpty asked "nothing the gate could judge"

            for detail in withheldDetails events do
                Expect.stringContains detail "ledger:7 (not a reference of any citable kind)" "the audit says why"
        }

        testCaseAsync "with no publishing scope resolved, a citation is withheld unjudged"
        <| async {
            let events = Fakes.TestEventStore() :> IEventStore
            let asked = ResizeArray<CitationQuestion>()

            use provider =
                boardServices "view:regional-sales" (Some(citationGateAdmitting (Set [ "rhea" ]) asked)) events

            let! outcome =
                ToolUp.PublicRendering.PublicationRead.latestNarrativeIn
                    provider
                    None
                    boardReaders
                    "reports/latest"
                    "run:board"
                    boardReader
                    None

            expectWithheld
                [ "latest", outcome ]
                [ "view:regional-sales", CitationVerdict.Unresolved ]
                "unjudged, so unresolved"

            Expect.isEmpty asked "the gate is never asked about another scope"

            Expect.equal
                (boardAudit events |> List.map (fun (t, o, _) -> t, o))
                [ ToolUp.PublicRendering.PublicationAudit.WithheldType, "withheld" ]
                "the read that withheld something is audited as a withholding"
        }
    ]

// ─── A listed ledger entry that reads absent ─────────────────────────
//
// A read that fails twice reads as an absent blob at the storage seam, so a
// listed entry that reads absent is listed again: still listed, it is a read
// that failed and the consolidation fails, retryably, rather than dropping
// that origin's rows; gone from the second listing, a concurrent
// consolidation removed it and it is passed over.

/// The publication service's storage, with the reads of chosen names
/// failed: `unreadable` names fail their download and answer `Exists` false,
/// as the cloud bindings do on a fault; `vanishing` names are deleted at
/// their first download, which then fails, as a concurrent removal would.
type private LedgerReadStorage(inner: BlobStorage.IBlobStorage, unreadable: string -> bool, vanishing: string -> bool) =
    interface BlobStorage.IBlobStorage with
        member _.CanComposeFrom = false

        member _.ComposeFrom(_, _, _) =
            BlobStorage.composeNotSupported "test double"

        member _.Upload(container, blobName, content) =
            inner.Upload(container, blobName, content)

        member _.Download(container, blobName) = async {
            if unreadable blobName then
                return Error "injected read failure"
            elif vanishing blobName then
                let! _ = inner.Delete(container, blobName)
                return Error "injected read failure"
            else
                return! inner.Download(container, blobName)
        }

        member _.Delete(container, blobName) = inner.Delete(container, blobName)
        member _.List(container, prefix) = inner.List(container, prefix)

        member _.Exists(container, blobName) =
            if unreadable blobName then
                async.Return false
            else
                inner.Exists(container, blobName)

        member _.GetMetadata(container, blobName) = inner.GetMetadata(container, blobName)

        member _.DownloadRange(container, blobName, offset, length) =
            inner.DownloadRange(container, blobName, offset, length)

        member _.Erase(container, prefix, policy, dryRun) =
            inner.Erase(container, prefix, policy, dryRun)

let private ledgerReadWorld (delegateTarget: bool) (unreadable: string -> bool) (vanishing: string -> bool) : World =
    worldWith {
        defaults with
            DelegateTarget = delegateTarget
            PublicationStorage =
                fun inner -> LedgerReadStorage(inner, unreadable, vanishing) :> BlobStorage.IBlobStorage
    }

let private ledgerReadTests =
    testList "a listed ledger entry that reads absent" [
        for name, delegateTarget in [ "default target", false; "delegate target", true ] do
            test $"{name}: one still listed fails the refresh retryably, and the origin's rows stay" {
                let mutable failing = false
                let northEntry = PublicationLedger.originName groupSales.Id north

                let w =
                    ledgerReadWorld delegateTarget (fun entry -> failing && entry = northEntry) (fun _ -> false)

                commitSource w north [ row "sku-1" 100m 10m ]
                commitSource w south [ row "sku-1" 200m 20m ]
                published w north (grantInForce w north).GrantId |> ignore
                published w south (grantInForce w south).GrantId |> ignore

                failing <- true

                match w.Publication.Refresh(teamScope group, groupSales.Id) |> Async.RunSynchronously with
                | Error(PublicationStorageFailure detail) ->
                    Expect.stringContains detail northEntry "the refusal names the entry"
                    Expect.stringContains detail "retried" "and says the read can be retried"
                | other -> failtestf "a listed entry that reads absent must fail the refresh, got %A" other

                Expect.equal (population w (Some [ north ])).Ranked.Length 1 "the origin's rows were not dropped"

                failing <- false

                match w.Publication.Refresh(teamScope group, groupSales.Id) |> Async.RunSynchronously with
                | Ok _ -> ()
                | Error e -> failtestf "the retry: %s" (PublicationRefusal.describe e)

                Expect.equal (population w (Some [ north ])).Ranked.Length 1 "the retry keeps the origin"
                Expect.equal (population w (Some [ south ])).Ranked.Length 1 "and the other"
            }

            test $"{name}: one removed between the listing and the read is passed over" {
                let mutable racing = false
                let northEntry = PublicationLedger.originName groupSales.Id north

                let w =
                    ledgerReadWorld delegateTarget (fun _ -> false) (fun entry -> racing && entry = northEntry)

                commitSource w north [ row "sku-1" 100m 10m ]
                commitSource w south [ row "sku-1" 200m 20m ]
                let fromNorth = grantInForce w north
                published w north fromNorth.GrantId |> ignore
                published w south (grantInForce w south).GrantId |> ignore

                asUser "ann" north (w.Publication.Revoke(teamScope north, fromNorth.GrantId))
                |> Result.defaultWith (fun e -> failtestf "revoke: %s" (PublicationRefusal.describe e))
                |> ignore

                racing <- true

                match w.Publication.Refresh(teamScope group, groupSales.Id) |> Async.RunSynchronously with
                | Ok _ -> ()
                | Error e ->
                    failtestf "an entry removed concurrently is not a failure: %s" (PublicationRefusal.describe e)

                Expect.isFalse (List.contains northEntry (ledgerBlobs w group)) "the entry is gone"
                Expect.equal (population w (Some [ south ])).Ranked.Length 1 "the origin in force is untouched"
            }
    ]

// ─── A served narrative citing a superseded fact is flagged ─────────
//
// Phase 1677. A publication page serves a narrative long after the run
// that wrote it; a fact it cites may have been restated since. The read
// asks the fact tier's lineage heads (`IFactLineageHeads`, over the store's
// supersession chain) about each Fact citation it serves, and flags each
// superseded one: the span's stated value marked, the "Restated figures"
// note naming it and its head appended, the narrative still served. A
// citation the read withheld is never asked about: no figure was served.

/// The current revenue fact for `sku` in the north scope.
let private northRevenue (w: World) (sku: string) : Fact =
    currentFacts w north
    |> List.find (fun f -> f.Metric.Value = "revenue" && List.contains sku f.Subject.Path)

/// A narrative stating sku-1's revenue as "100" and sku-2's as "50", each
/// citing its fact.
let private twoFigureReport (sku1: string) (sku2: string) : Narrative.NarrativeDocument = {
    boardReport "Board report" None with
        Sections = [
            {
                Id = "headline"
                Heading = "Headline"
                Subheading = None
                Elements = [
                    Narrative.Paragraph [
                        Narrative.Metric("sku-1 revenue", "100", Some sku1)
                        Narrative.Metric("sku-2 revenue", "50", Some sku2)
                    ]
                ]
            }
        ]
}

/// Services composing `document` in the board's scope, a fact gate giving
/// `verdicts`, and the fact tier's lineage heads over `w`'s store.
let private staleServices (w: World) (document: Narrative.NarrativeDocument) verdicts =
    let services = ServiceCollection()
    services.AddSingleton<INarrativeStore>(boardStore document) |> ignore

    services.AddSingleton<IEventStore>(Fakes.TestEventStore() :> IEventStore)
    |> ignore

    services.AddSingleton<IFactDisclosureGate>(CitationDoorFixtures.presetFacts (Map.ofList verdicts))
    |> ignore

    services.AddSingleton<IFactLineageHeads>(FactLineageHeads.create w.Store)
    |> ignore

    services.BuildServiceProvider()

/// The document a lookup served.
let private servedDocument (lookup: string, outcome: ToolUp.PublicRendering.PublicationNarrative) =
    match outcome with
    | ToolUp.PublicRendering.PublicationNarrative.Served(_, document, withheld) -> document, withheld
    | other -> failtestf "%s: expected Served, got %A" lookup other

let private staleCitationTests =
    testList "Phase 1677 — a served narrative citing a superseded fact is flagged" [

        testCaseAsync "a cited fact superseded after publication is flagged on both reads; the other citation is not"
        <| async {
            let w = world ()
            commitSource w north [ row "sku-1" 100m 10m; row "sku-2" 50m 5m ]
            let sku1 = (northRevenue w "sku-1").FactId
            let sku2 = (northRevenue w "sku-2").FactId

            let provider =
                staleServices w (twoFigureReport sku1 sku2) [ sku1, FactDisclosable; sku2, FactDisclosable ]

            let! before = bothLookups provider boardReader

            for outcome in before do
                let document, _ = servedDocument outcome
                let text = sprintf "%A" document
                Expect.isFalse (text.Contains "Restated figures") $"{fst outcome}: nothing is superseded yet"
                Expect.isFalse (text.Contains "(restated)") $"{fst outcome}: no span is marked"

            commitSource w north [ row "sku-1" 120m 10m; row "sku-2" 50m 5m ]
            let head = (northRevenue w "sku-1").FactId
            Expect.notEqual head sku1 "the republished row superseded the cited fact"

            let! after = bothLookups provider boardReader

            for outcome in after do
                let document, withheld = servedDocument outcome
                let text = sprintf "%A" document
                Expect.isEmpty withheld $"{fst outcome}: nothing is withheld"
                Expect.stringContains text "\"100 (restated)\"" $"{fst outcome}: the stale figure is marked"
                Expect.stringContains text "\"50\"" $"{fst outcome}: the current figure is served as stated"
                Expect.isFalse (text.Contains "50 (restated)") $"{fst outcome}: the current figure is not marked"
                Expect.stringContains text "Restated figures" $"{fst outcome}: the note is appended"

                Expect.stringContains
                    text
                    (sprintf "Fact %s has since been restated; the current figure is Fact %s." sku1 head)
                    $"{fst outcome}: the note names the fact and its head"

                Expect.isFalse (text.Contains(sprintf "Fact %s has" sku2)) $"{fst outcome}: never the current fact"
        }

        testCaseAsync "the flags ride the read's result: one per superseded citation, none for a current one"
        <| async {
            let w = world ()
            commitSource w north [ row "sku-1" 100m 10m; row "sku-2" 50m 5m ]
            let sku1 = (northRevenue w "sku-1").FactId
            let sku2 = (northRevenue w "sku-2").FactId
            let document = twoFigureReport sku1 sku2
            let heads = FactLineageHeads.create w.Store

            let served =
                ToolUp.PublicRendering.PublicationNarrative.Served(Guid.NewGuid(), document, [])

            let! current, noFlags =
                ToolUp.PublicRendering.PublicationRead.flagStale defaultWording heads (teamScope north) served

            Expect.isEmpty noFlags "a narrative citing no superseded fact carries no flag"
            Expect.equal current served "and is served unchanged"

            commitSource w north [ row "sku-1" 120m 10m; row "sku-2" 50m 5m ]
            let head = (northRevenue w "sku-1").FactId

            let! _, flags =
                ToolUp.PublicRendering.PublicationRead.flagStale defaultWording heads (teamScope north) served

            Expect.equal
                flags
                [
                    {
                        Narrative.NarrativeFacts.SupersededFactId = sku1
                        Narrative.NarrativeFacts.SupersededByFactId = Some head
                    }
                ]
                "exactly the superseded citation, with its head"

            let! untouched, none =
                ToolUp.PublicRendering.PublicationRead.flagStale
                    defaultWording
                    heads
                    (teamScope north)
                    ToolUp.PublicRendering.PublicationNarrative.NothingPublished

            Expect.equal untouched ToolUp.PublicRendering.PublicationNarrative.NothingPublished "nothing to flag"
            Expect.isEmpty none "and no flag"
        }

        testCaseAsync "a withheld citation is never reported stale"
        <| async {
            let w = world ()
            commitSource w north [ row "sku-1" 100m 10m; row "sku-2" 50m 5m ]
            let sku1 = (northRevenue w "sku-1").FactId
            let sku2 = (northRevenue w "sku-2").FactId

            let provider =
                staleServices w (twoFigureReport sku1 sku2) [
                    sku1, FactNotDisclosable "Restricted:board-only"
                    sku2, FactDisclosable
                ]

            commitSource w north [ row "sku-1" 120m 10m; row "sku-2" 50m 5m ]
            let! after = bothLookups provider boardReader

            for outcome in after do
                let document, withheld = servedDocument outcome
                let text = sprintf "%A" document

                Expect.equal
                    withheld
                    [ sku1, CitationVerdict.Withheld "Restricted:board-only" ]
                    $"{fst outcome}: the citation is withheld"

                Expect.isFalse (text.Contains "Restated figures") $"{fst outcome}: a withheld citation is not flagged"
                Expect.isFalse (text.Contains "(restated)") $"{fst outcome}: no span is marked"
                Expect.isFalse (text.Contains "\"100\"") $"{fst outcome}: never the withheld value"

            let heads = FactLineageHeads.create w.Store

            let! _, flags =
                ToolUp.PublicRendering.PublicationRead.flagStale
                    defaultWording
                    heads
                    (teamScope north)
                    (ToolUp.PublicRendering.PublicationNarrative.Served(
                        Guid.NewGuid(),
                        twoFigureReport sku1 sku2,
                        [ sku1, CitationVerdict.Withheld "Restricted:board-only" ]
                    ))

            Expect.isEmpty flags "the superseded fact was withheld, so nothing is flagged"
        }
    ]

let tests =
    testList "Phase 897 — team-to-team fact publication" [
        consolidationTests
        grantTests
        disclosureTests
        withdrawalTests
        auditTests
        composedWriterTests
        restartTests
        delegateTargetTests
        startupTests
        publicationReadTests
        citationKindTests
        ledgerReadTests
        staleCitationTests
    ]

// ─── A refused ledger delete is the consolidation's failure ──────────
//
// A withdrawn origin's ledger entry goes after the target table commits.
// A refused delete used to be discarded, so the refresh reported the origin
// removed while its entry stayed at rest. It now answers
// `PublicationStorageFailure` naming the entry still present; the entry is
// what the next consolidation re-derives the withdrawal from, so a re-run
// retries the delete.

/// A world whose publication service refuses deletes of `refused` blob
/// names while `refusing` holds.
let private refusingWorld (refusing: unit -> bool) (refused: string -> bool) : World =
    worldWith {
        defaults with
            PublicationStorage =
                fun inner ->
                    DataObjectStoreTests.DeleteRefusingBlobStorage(inner, fun name -> refusing () && refused name)
                    :> BlobStorage.IBlobStorage
    }

let private refresh (w: World) =
    w.Publication.Refresh(teamScope group, groupSales.Id) |> Async.RunSynchronously

let phase971Tests =
    testList "Phase 971 - Facts" [

        test "a refused ledger delete fails the refresh, keeps the entry, and the re-run removes it" {
            let mutable refusing = true
            let northEntry = PublicationLedger.originName groupSales.Id north
            let w = refusingWorld (fun () -> refusing) (fun name -> name = northEntry)
            commitSource w north [ row "sku-1" 100m 10m ]
            commitSource w south [ row "sku-1" 200m 20m ]
            let fromNorth = grantInForce w north
            let fromSouth = grantInForce w south
            published w north fromNorth.GrantId |> ignore
            published w south fromSouth.GrantId |> ignore

            asUser "ann" north (w.Publication.Revoke(teamScope north, fromNorth.GrantId))
            |> Result.defaultWith (fun e -> failtestf "revoke: %s" (PublicationRefusal.describe e))
            |> ignore

            match refresh w with
            | Error(PublicationStorageFailure detail) ->
                Expect.stringContains detail northEntry "the refusal names the ledger entry still present"
            | other -> failtestf "a refused ledger delete must fail the refresh, got %A" other

            Expect.contains (ledgerBlobs w group) northEntry "the entry stays, so a re-run re-finds the withdrawal"

            refusing <- false

            match refresh w with
            | Ok _ -> ()
            | Error e -> failtestf "the re-run: %s" (PublicationRefusal.describe e)

            Expect.isFalse (List.contains northEntry (ledgerBlobs w group)) "the re-run removed the entry"
            Expect.equal (population w (Some [ north ])).Ranked.Length 0 "no row from the withdrawn origin"
            Expect.equal (population w (Some [ south ])).Ranked.Length 1 "the origin in force is untouched"
        }

        test "every withdrawn origin's delete is attempted; only the refused entry is named and kept" {
            let northEntry = PublicationLedger.originName groupSales.Id north
            let southEntry = PublicationLedger.originName groupSales.Id south
            let w = refusingWorld (fun () -> true) (fun name -> name = northEntry)
            commitSource w north [ row "sku-1" 100m 10m ]
            commitSource w south [ row "sku-1" 200m 20m ]
            let fromNorth = grantInForce w north
            let fromSouth = grantInForce w south
            published w north fromNorth.GrantId |> ignore
            published w south fromSouth.GrantId |> ignore

            for source, grant in [ north, fromNorth; south, fromSouth ] do
                asUser owners[source] source (w.Publication.Revoke(teamScope source, grant.GrantId))
                |> Result.defaultWith (fun e -> failtestf "revoke: %s" (PublicationRefusal.describe e))
                |> ignore

            match refresh w with
            | Error(PublicationStorageFailure detail) ->
                Expect.stringContains detail northEntry "the refused entry is named"

                Expect.isFalse (detail.Contains southEntry) "an entry that went is not reported as still present"
            | other -> failtestf "a refused ledger delete must fail the refresh, got %A" other

            let ledger = ledgerBlobs w group
            Expect.contains ledger northEntry "the refused entry stays"
            Expect.isFalse (List.contains southEntry ledger) "the other withdrawn origin's delete was attempted"
        }
    ]