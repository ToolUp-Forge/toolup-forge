// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.InProcess.LayoutToolsTests

// The layout tools: eight tools that propose an edit of a stored page as ops
// over the caller's folded page, validated and previewed, and a ninth that
// saves a proposal to a layer under the page store's gate. Driven in process
// over the real page store, the real fact store and the real page request
// resolver: a page seeded through the store with a comparison chart and a
// breakdowns section; the two acceptance edits proposed, previewed and saved
// by a team owner; inline rows refused by name; a member's team save refused
// and audited; a reset that needs the layer's grant; proposals never shared
// between callers; a block the model composed, admitted under a registered
// language profile and refused by name outside it; and composition only with a
// fact store and a page store.

open System
open System.Text
open Expecto
open Microsoft.Extensions.DependencyInjection
open Fuaran.UI
open Fuaran.UI.Types
open Fuaran.UI.Ops
open Fuaran.UI.Ops.Types
open ToolUp.Platform
open ToolUp.Platform.AI
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.Grounding
open ToolUp.Platform.Scope.StorageScopeResolver
open ToolUp.AI
open ToolUp.AI.AICompose
open Fuaran.Facts
open ToolUp.Facts
open ToolUp.Facts.Presentation
open ToolUp.Platform.Tests.Contracts.InMemoryBlobStorage
open ToolUp.Platform.Tests.InProcess.FactRenderToolTests.RenderFixtures
open ToolUp.Platform.Infra
open ToolUp.Platform.Scope
open ToolUp.Platform.Jobs.SmokeTests
open ToolUp.Platform.Audit
open ToolUp.Platform.Compose

let private run (a: Async<'T>) : 'T = Async.RunSynchronously a

// ── The rig: one team, its facts, its page ─────────────────────────────

let private teamId = "t1"

let private teamScope =
    ScopeResolution.ofStorageScope (StorageScope.ofKey true (ScopeKey.Team(TeamId teamId)))

let private roles =
    Map.ofList [ "owner", TeamRole.Owner; "member", TeamRole.Member ]

let private silentLogger =
    { new ILogger with
        member _.Debug _ = ()
        member _.Info _ = ()
        member _.Warn _ = ()
        member _.Error(_, _) = ()
    }

let private page = {
    PageRef.Module = "trade"
    Page = "daily"
}

type private Rig = {
    Deps: FactBrowseHandler.FactBrowseDeps
    Store: IPageDocumentStore
    Audit: IAuditLog
    Cache: PageResolutionCache
    Proposals: LayoutProposalStore
}

let private ok (label: string) (r: Async<Result<'T, 'E>>) : 'T =
    match run r with
    | Ok v -> v
    | Error e -> failtestf "%s: %A" label e

/// Facts written in the team's scope, a page store over in-memory stores.
let private facts () : FactBrowseHandler.FactBrowseDeps =
    let storage = InMemoryBlobStorage()
    let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore
    let ticks = ref 0

    let clock () =
        ticks.Value <- ticks.Value + 1
        day1.AddDays(10.0).AddSeconds(float ticks.Value)

    let store =
        BlobFactStore.createWithRegistryAndClock storage events (Some registry) clock

    let writer =
        DefaultFactTableWriter.createWithClock store storage events tables (Some registry) clock

    seed writer teamScope trade "revenue"

    {
        Tables = tables
        Writer = Some writer
        Store = store
        Gate = FactDisclosureGate(store, events)
        Registry = Some registry
        Clock = clock
        Views = None
    }

let private rigWith (options: PageStoreOptions) : Rig =
    let audit =
        AuditLog.EventStoreAuditLog(InMemoryEventStore.InMemoryEventStore(), silentLogger) :> IAuditLog

    {
        Deps = facts ()
        Store =
            BlobPageDocumentStore(
                DataObjectStore.DataObjectStore(InMemoryBlobStorage()),
                PermissionStore.PermissionStore(InMemoryBlobStorage()),
                (fun _ user -> async { return Map.tryFind user roles }),
                audit,
                options
            )
        Audit = audit
        Cache = PageResolutionCache None
        Proposals = LayoutProposalStore()
    }

let private memberOf (userId: string) =
    AccessContexts.forSubject (TeamMember(userId, teamId))

let private admin = {
    memberOf "operator" with
        PlatformRole = Some PlatformRole.PlatformAdmin
}

/// The caller `userId` of the rig.
let private callerOf (r: Rig) (userId: string) : LayoutCaller =
    let gate () =
        async.Return(
            PageGateViewer.fingerprint {
                Principal = userId
                ScopeId = teamScope.ScopeId
                ActiveTeamId = Some(TeamId teamId)
                IsPlatformAdmin = false
                TeamRole = None
                OutputVisibility = None
            }
        )

    let session = run (r.Cache.Session(teamScope, userId))

    {
        Scope = teamScope
        Access = memberOf userId
        Deps = r.Deps
        Resolver = PageRequestResolver.create session gate r.Deps teamScope userId
        Store = r.Store
        Proposals = r.Proposals
    }

// ── The seed page ──────────────────────────────────────────────────────

/// The last day's revenue against the delivery before it, per site.
let private comparison: PresentationRequest = {
    trendRequest with
        Kind = PresentationKind.Comparison
        Title = Some "Revenue against the delivery before"
}

/// One bar per site on the last day.
let private breakdown: PresentationRequest = {
    trendRequest with
        Kind = PresentationKind.Breakdown
        Title = Some "Revenue by site"
}

let private seedRequests =
    Map.ofList [
        "revenue-30d", PageRequest.Presentation(comparison, [])
        "revenue-by-site", PageRequest.Presentation(breakdown, [])
    ]

/// A chart bound to `key`, its fields read from the request's resolution.
let private chartFor (r: Rig) (id: string) (key: string) (request: PresentationRequest) : Node<unit> =
    let resolution =
        (callerOf r "operator").Resolver.ResolvePresentation request
        |> run
        |> function
            | Ok res -> res
            | Error e -> failtestf "the fixture request resolves: %s" (PageRefusal.describe e)

    let x, ys =
        match resolution.Columns with
        | x :: ys -> x, ys
        | [] -> failtest "the fixture resolution has columns"

    Fuaran.chart id {
        Defaults.chart with
            Kind = ChartKind.Bar
            Source = Binding.Query(key, (fun (o: obj) -> unbox<Map<string, obj> seq> o), None)
            XField = x
            YFields = ys
    }

let private container (id: string) (role: BoxRole) (heading: string) (children: Node<unit> list) =
    Fuaran.box id {
        Defaults.box with
            Role = role
            Heading = Some(TextSource.Literal heading)
            Children = children
    }

/// root ─ title, revenue(card: the comparison chart), breakdowns(section: `breakdowns r`)
let private seedTreeWith (breakdowns: Rig -> Node<unit> list) (r: Rig) : Node<unit> =
    Fuaran.box "root" {
        Defaults.box with
            Children = [
                Fuaran.heading "title" {
                    Defaults.heading with
                        Text = TextSource.Literal "Daily trade"
                }
                container "revenue" BoxRole.Section "Revenue" [ chartFor r "revenue-chart" "revenue-30d" comparison ]
                container "breakdowns" BoxRole.Group "Breakdowns" (breakdowns r)
            ]
    }

/// The by-site card: the breakdown chart.
let private bySite (r: Rig) =
    container "by-site" BoxRole.Section "Revenue by site" [ chartFor r "by-site-chart" "revenue-by-site" breakdown ]

/// The breakdowns section holds the by-site card.
let private seedTree (r: Rig) : Node<unit> = seedTreeWith (fun r -> [ bySite r ]) r

let private sidecarOf (requests: Map<string, PageRequest>) =
    match
        PageRequestSidecar.toBytes {
            PageRequestSidecar.empty with
                Requests = requests
        }
    with
    | Ok bytes -> bytes
    | Error e -> failtest e

/// A rig over `options` with the page `tree`, holding `requests`, seeded
/// through the store by a platform admin.
let private seededHolding
    (requests: Map<string, PageRequest>)
    (options: PageStoreOptions)
    (tree: Rig -> Node<unit>)
    : Rig =
    let r = rigWith options

    r.Store.Seed(
        teamScope,
        admin,
        page,
        {
            PageSeed.Document = Encoding.UTF8.GetBytes(PageLayers.encodeDocument (tree r))
            Sidecar = Some(sidecarOf requests)
        }
    )
    |> ok "seed"
    |> ignore

    r

/// The same over the seed page's own requests.
let private seededWith = seededHolding seedRequests

/// The page seeded under the default store options.
let private seeded () : Rig =
    seededWith PageStoreOptions.defaults seedTree

// ── Calls ──────────────────────────────────────────────────────────────

let private call (r: Rig) (userId: string) (tool: LayoutTool) (args: string) : ToolHelpers.ToolAnswer =
    LayoutTools.answerWith tool (callerOf r userId) args |> run

let private pageArgs (members: string) =
    sprintf """{"module":"trade","page":"daily",%s}""" members

/// The proposal id an answer names, failing when it names none.
let private proposalOf (answer: ToolHelpers.ToolAnswer) : string =
    let marker = "Proposal id: "

    match answer.Text.IndexOf marker with
    | -1 -> failtestf "expected a proposal, got: %s" answer.Text
    | i -> answer.Text.Substring(i + marker.Length, 32)

let private save (r: Rig) (userId: string) (proposal: string) (layer: string) =
    call r userId LayoutTool.Save (sprintf """{"proposal":"%s","layer":"%s"}""" proposal layer)

let private folded (r: Rig) (userId: string) : FoldedPage =
    r.Store.ReadFolded(teamScope, memberOf userId, page) |> ok "fold"

let private requestsOf (page: FoldedPage) : Map<string, PageRequest> =
    match page.Layers |> List.rev |> List.tryPick _.Sidecar with
    | Some bytes ->
        match PageRequestSidecar.ofBytes bytes with
        | Ok sidecar -> sidecar.Requests
        | Error e -> failtest e
    | None -> failtest "the page carries a sidecar"

/// The node of `tree` named `id`.
let rec private findNode (tree: Node<unit>) (id: string) : Node<unit> option =
    if tree.Id = id then
        Some tree
    else
        NodeChildren.children NodeChildren.Reach.kindHeld tree
        |> List.tryPick (fun child -> findNode child id)

let private chartOf (tree: Node<unit>) (id: string) : ChartSpec<unit> =
    match findNode tree id |> Option.map _.Kind with
    | Some(NodeKind.Chart spec) -> spec
    | other -> failtestf "expected chart '%s', got %A" id other

/// The ids of a container's children.
let private childrenOf (tree: Node<unit>) (id: string) : string list option =
    findNode tree id
    |> Option.map (fun n -> NodeChildren.children NodeChildren.Reach.kindHeld n |> List.map _.Id)

let private keyOf (spec: ChartSpec<unit>) =
    match spec.Source with
    | Binding.Query(key, _, _) -> key
    | other -> failtestf "expected a request binding, got %A" other

let private expectProposed (answer: ToolHelpers.ToolAnswer) =
    match answer.Parts with
    | [ BlockPart(node, provenance) ] ->
        Expect.equal provenance.Kind LayoutTools.ProposedKind "the preview is marked proposed"
        Expect.stringContains provenance.Request (proposalOf answer) "the provenance names the proposal"
        Expect.isNotEmpty node "the preview carries the proposed page"
        Expect.isNonEmpty provenance.FactIds "the preview draws facts read under the caller's gate"
        Expect.isFalse (answer.Text.Contains "1000.25") "the text the model reads carries no value"
    | other -> failtestf "expected one proposed block, got %A (%s)" other answer.Text

// ── The tests ──────────────────────────────────────────────────────────

let private acceptanceTests =
    testList "the acceptance edits" [
        test
            "changing what the comparison block compares proposes ops, previews them as proposed, and saves under an owner" {
            let r = seeded ()

            let answer =
                call
                    r
                    "owner"
                    LayoutTool.SetRequest
                    (pageArgs """ "key":"revenue-30d","period":{"day":"2026-10-02","rangeDays":2} """)

            expectProposed answer

            Expect.equal
                (chartOf (folded r "owner").Tree "revenue-chart" |> keyOf)
                "revenue-30d"
                "a proposal writes nothing"

            let saved = save r "owner" (proposalOf answer) "team"
            Expect.stringContains saved.Text "Saved proposal" saved.Text

            let after = folded r "owner"
            let chart = chartOf after.Tree "revenue-chart"
            let key = keyOf chart

            Expect.stringStarts key "revenue-30d~" "the changed request is held under a new key of the same stem"
            Expect.equal chart.YFields [ "2026-10-01"; "2026-10-02" ] "the series follow the new deliveries"

            let requests = requestsOf after
            Expect.isFalse (requests.ContainsKey "revenue-30d") "the old request is dropped"

            match requests.TryFind key with
            | Some(PageRequest.Presentation(request, _)) ->
                Expect.equal request.Kind PresentationKind.Comparison "still a comparison"
                Expect.equal request.Period (PresentationPeriod.Ending(day1.AddDays 1.0, 2)) "over the new range"
            | other -> failtestf "expected the new request, got %A" other
        }

        test "adding a breakdown under the breakdowns section binds it to a new request and saves under an owner" {
            let r = seeded ()

            let answer =
                call
                    r
                    "owner"
                    LayoutTool.AddBlock
                    (pageArgs
                        """ "request":{"kind":"presentation","payload":{"kind":"breakdown","tableId":"daily-trade","metrics":["revenue"],"period":{"day":"2026-10-01"}}},"key":"revenue-day-one","title":"Revenue by site, first day","into":"breakdowns" """)

            expectProposed answer
            Expect.stringContains answer.Text "into 'breakdowns'" "the summary says where"

            let saved = save r "owner" (proposalOf answer) "team"
            Expect.stringContains saved.Text "Saved proposal" saved.Text

            let after = folded r "owner"
            let chart = chartOf after.Tree "revenue-day-one-chart"
            Expect.stringStarts (keyOf chart) "revenue-day-one~" "the block names its request"
            Expect.equal chart.XField "subject" "a breakdown's axis"

            let section =
                match childrenOf after.Tree "breakdowns" with
                | Some ids -> ids
                | None -> failtest "the section is on the page"

            Expect.equal section [ "by-site"; "revenue-day-one" ] "added last in the section"
            Expect.isTrue ((requestsOf after).ContainsKey(keyOf chart)) "the sidecar holds the request"
        }

        test "a pipeline table holding a 64-bit integer previews with every digit, in a block a reader decodes" {
            let r = seeded ()
            let past = Fuaran.Compute.ColExpr.Lit(Fuaran.Core.Cell.Decimal "9007199254740993")

            let pipeline = [
                Fuaran.Compute.Derive("big", Fuaran.Compute.Cast(Fuaran.Core.ColumnType.Int64Type, past))
                Fuaran.Compute.Project [ "subject", "subject"; "big", "big" ]
            ]

            let request =
                PageRequest.Pipeline(
                    {
                        TableId = trade.Id
                        PeriodFrom = day1
                        PeriodTo = day1.AddDays 3.0
                        PathPrefix = []
                        Metrics = [ "revenue" ]
                        Pipeline = Fuaran.Compute.DataFrameCodec.encodePipeline pipeline
                        PipelineHash = ""
                        RunStamp = None
                    },
                    []
                )

            let payload =
                match PageRequest.toJson request with
                | Ok text -> text
                | Error e -> failtest (PageRequestError.describe e)

            let answer =
                call
                    r
                    "owner"
                    LayoutTool.AddBlock
                    (pageArgs (sprintf """ "request":%s,"key":"big","title":"Big","into":"breakdowns" """ payload))

            match answer.Parts with
            | [ BlockPart(node, _) ] ->
                Expect.stringContains node "9007199254740993" "every digit is in the preview"

                match JsonDecode.decodeNode node with
                | Ok _ -> ()
                | Error e -> failtestf "the preview does not decode: %A" e
            | other -> failtestf "expected one proposed block, got %A (%s)" other answer.Text
        }

        test "comparing against last year instead of last week is a baseline edit, saved under an owner" {
            let r = seeded ()
            let lastDay = day1.AddDays 2.0

            // The same day last week and the same weekday last year hold facts too.
            let writer = r.Deps.Writer.Value

            let opened = ok "open" (writer.OpenRun(teamScope, trade.Id))

            ok
                "write"
                (writer.WriteRows(
                    teamScope,
                    opened.RunId,
                    [
                        // A run is the table's whole delivery: the three
                        // seeded days again, then the two earlier days.
                        for day in 0..2 do
                            for site in [ "s1"; "s2" ] do
                                {
                                    Subject = [ "north"; site ]
                                    Period = {
                                        From = Instant.ofDateTime (day1.AddDays(float day))
                                        To = Instant.ofDateTime (day1.AddDays(float day + 1.0))
                                        Label = None
                                    }
                                    Values =
                                        Map.ofList [ "revenue", Scalar(DecimalText.ofDecimal (revenueOn day site)) ]
                                }
                        for before in [ 7.0; 364.0 ] do
                            for site, value in [ "s1", 900.25M; "s2", 800.75M ] do
                                {
                                    Subject = [ "north"; site ]
                                    Period = {
                                        From = Instant.ofDateTime (lastDay.AddDays -before)
                                        To = Instant.ofDateTime (lastDay.AddDays(1.0 - before))
                                        Label = None
                                    }
                                    Values = Map.ofList [ "revenue", Scalar(DecimalText.ofDecimal value) ]
                                }
                    ]
                ))
            |> ignore

            ok "commit" (writer.Commit(teamScope, opened.RunId)) |> ignore

            let edit (baseline: string) =
                let answer =
                    call
                        r
                        "owner"
                        LayoutTool.SetRequest
                        (pageArgs (
                            sprintf
                                """ "key":"%s","compareTo":"%s" """
                                (keyOf (chartOf (folded r "owner").Tree "revenue-chart"))
                                baseline
                        ))

                expectProposed answer
                let saved = save r "owner" (proposalOf answer) "team"
                Expect.stringContains saved.Text "Saved proposal" saved.Text

            edit "daysBefore:7"

            Expect.equal
                (chartOf (folded r "owner").Tree "revenue-chart").YFields
                [ "2026-09-26"; "2026-10-03" ]
                "last week"

            edit "daysBefore:364"
            let after = folded r "owner"
            let chart = chartOf after.Tree "revenue-chart"
            Expect.equal chart.YFields [ "2025-10-04"; "2026-10-03" ] "the same weekday last year"

            match (requestsOf after).TryFind(keyOf chart) with
            | Some(PageRequest.Presentation(request, _)) ->
                Expect.equal request.CompareTo (Some(PresentationCompareTo.DaysBefore 364)) "the stored baseline"
                Expect.equal request.Period comparison.Period "the period is untouched"
            | other -> failtestf "expected the changed request, got %A" other
        }
    ]


let private refusalTests =
    testList "refusals" [
        test "layout_add_block with inline rows is refused by name, and nothing is proposed" {
            let r = seeded ()

            let answer =
                call
                    r
                    "owner"
                    LayoutTool.AddBlock
                    (pageArgs
                        """ "request":{"kind":"presentation","payload":{"kind":"breakdown","tableId":"daily-trade","metrics":["revenue"],"period":{"day":"2026-10-01"}}},"rows":[{"subject":"s1","revenue":1}] """)

            Expect.stringContains answer.Text "(inline-rows)" answer.Text
            Expect.stringContains answer.Text "'rows'" "the refusal names the argument"
            Expect.isEmpty answer.Parts "nothing is previewed"
        }

        test "a chart on the page that draws anything but a held request is refused by name" {
            let r = seeded ()
            let tree = (folded r "owner").Tree

            Expect.isEmpty (LayoutTools.inlineRows seedRequests tree) "the seed names only requests it holds"

            let inline' =
                Fuaran.chart "static-chart" {
                    Defaults.chart with
                        Source = Binding.Static(Some Seq.empty)
                        XField = "subject"
                        YFields = [ "revenue" ]
                }

            let withStatic =
                match Fuaran.UI.Ops.Apply.apply (TreeOp.InsertChild(NodeId "root", inline')) tree with
                | Ok t -> t
                | Error e -> failtest e.Message

            match LayoutTools.inlineRows seedRequests withStatic with
            | [ LayoutRefusal.InlineRows where ] -> Expect.stringContains where "'static-chart'" "named"
            | other -> failtestf "expected the static chart refused, got %A" other

            match LayoutTools.inlineRows (seedRequests |> Map.remove "revenue-30d") tree with
            | [ LayoutRefusal.UnknownRequest("revenue-chart", "revenue-30d") ] -> ()
            | other -> failtestf "expected the unheld request refused, got %A" other
        }

        test
            "an argument the tool does not take, an unknown block and a request the page does not hold are refused by name" {
            let r = seeded ()

            let unknown =
                call r "owner" LayoutTool.RemoveBlock (pageArgs """ "block":"by-site","save":"team" """)

            Expect.stringContains unknown.Text "'save' is not an argument" unknown.Text

            let missing =
                call r "owner" LayoutTool.RemoveBlock (pageArgs """ "block":"nowhere" """)

            Expect.stringContains missing.Text "(unknown-node)" missing.Text

            let noRequest =
                call r "owner" LayoutTool.SetRequest (pageArgs """ "key":"nothing","metrics":["revenue"] """)

            Expect.stringContains noRequest.Text "holds no request 'nothing'" noRequest.Text
        }

        test "a chart the edit touches that does not type against its request's schema is refused by the binding check" {
            let r = seeded ()

            r.Store.AppendOps(
                teamScope,
                admin,
                page,
                PageLayer.Platform,
                [
                    TreeOp.UpdateProp(
                        NodeId "by-site-chart",
                        "YFields",
                        PropValue.Wire(Fuaran.Core.JArr [ Fuaran.Core.JStr "margin" ])
                    )
                ],
                Some(sidecarOf seedRequests)
            )
            |> ok "a platform edit naming a column the request does not resolve to"
            |> ignore

            let answer =
                call r "owner" LayoutTool.Retitle (pageArgs """ "block":"by-site-chart","title":"Sites" """)

            Expect.stringContains answer.Text "(binding)" answer.Text
            Expect.stringContains answer.Text "margin" "the defect names the column"
            Expect.isEmpty answer.Parts "nothing is previewed"
        }

        test "a request naming a metric its table does not carry is refused, and nothing is proposed" {
            let r = seeded ()

            let answer =
                call r "owner" LayoutTool.SetRequest (pageArgs """ "key":"revenue-by-site","metrics":["shoppers"] """)

            Expect.isEmpty answer.Parts answer.Text
            Expect.stringContains answer.Text "shoppers" "the refusal names the metric"
        }
    ]

let private gateTests =
    testList "the save gate" [
        test "a member may propose, and a member's team save is refused, audited and writes nothing" {
            let r = seeded ()
            let before = (folded r "owner").ContentHash

            let answer =
                call r "member" LayoutTool.Retitle (pageArgs """ "block":"breakdowns","title":"By site" """)

            expectProposed answer

            let refused = save r "member" (proposalOf answer) "team"
            Expect.stringContains refused.Text "(store-grant-missing)" refused.Text

            match
                r.Audit.GetAuditTrail(AuditScope.shard teamScope.ScopeId, None, Some "PageWriteRefused")
                |> run
            with
            | [ PageWriteRefused p ] ->
                Expect.equal p.Reason "grant-missing" "the refusal is audited by cause"
                Expect.equal p.ActorId "member" "naming the member"
                Expect.equal p.Layer "team" "and the layer"
            | other -> failtestf "expected one refusal audited, got %A" other

            Expect.equal (folded r "owner").ContentHash before "nothing was written"
        }

        test "a proposal is its proposer's: another caller cannot save it" {
            let r = seeded ()

            let answer =
                call r "owner" LayoutTool.Retitle (pageArgs """ "block":"breakdowns","title":"By site" """)

            let other = save r "member" (proposalOf answer) "team"
            Expect.stringContains other.Text "(unknown-proposal)" other.Text
        }

        test "layout_reset names the layer and lands only with that layer's grant" {
            let r = seeded ()
            let seededHash = (folded r "owner").ContentHash

            let retitled =
                call r "owner" LayoutTool.Retitle (pageArgs """ "block":"breakdowns","title":"By site" """)

            Expect.stringContains (save r "owner" (proposalOf retitled) "team").Text "Saved proposal" "the team edit"

            let edited = (folded r "owner").ContentHash
            Expect.notEqual edited seededHash "the team layer changed the page"

            let byMember = call r "member" LayoutTool.Reset (pageArgs """ "layer":"team" """)
            expectProposed byMember

            let refused = save r "member" (proposalOf byMember) "team"
            Expect.stringContains refused.Text "(store-grant-missing)" refused.Text
            Expect.equal (folded r "owner").ContentHash edited "the member's reset wrote nothing"

            let byOwner = call r "owner" LayoutTool.Reset (pageArgs """ "layer":"team" """)

            let mismatch = save r "owner" (proposalOf byOwner) "platform"
            Expect.stringContains mismatch.Text "(layer-mismatch)" "a reset saves to the layer it names"

            let reset = save r "owner" (proposalOf byOwner) "team"
            Expect.stringContains reset.Text "Saved proposal" reset.Text
            Expect.equal (folded r "owner").ContentHash seededHash "the page folds to the seed again"
        }

        test "a proposal made against a page that has since changed is refused as stale" {
            let r = seeded ()

            let first =
                call r "owner" LayoutTool.Retitle (pageArgs """ "block":"breakdowns","title":"One" """)

            let second =
                call r "owner" LayoutTool.Retitle (pageArgs """ "block":"title","title":"Two" """)

            Expect.stringContains (save r "owner" (proposalOf first) "team").Text "Saved proposal" "the first lands"

            let stale = save r "owner" (proposalOf second) "team"
            Expect.stringContains stale.Text "(stale-proposal)" stale.Text
        }
    ]

let private editTests =
    testList "the other edits" [
        test "layout_set_request carries a period that follows the reader's delivery into the saved request" {
            let r = seeded ()

            let unanchored =
                call
                    r
                    "owner"
                    LayoutTool.SetRequest
                    (pageArgs """ "key":"revenue-30d","period":{"anchor":"delivery","rangeDays":2} """)

            Expect.isEmpty unanchored.Parts "with no delivery chosen, the changed request cannot be checked"
            Expect.stringContains unanchored.Text "no delivery was chosen" "and the refusal says why"

            let answer =
                call
                    r
                    "owner"
                    LayoutTool.SetRequest
                    (pageArgs
                        """ "key":"revenue-30d","period":{"anchor":"delivery","rangeDays":2},"delivery":"2026-10-02" """)

            expectProposed answer
            let saved = save r "owner" (proposalOf answer) "team"
            Expect.stringContains saved.Text "Saved proposal" saved.Text

            let after = folded r "owner"
            let key = chartOf after.Tree "revenue-chart" |> keyOf

            match (requestsOf after).TryFind key with
            | Some(PageRequest.Presentation(request, _)) ->
                Expect.equal request.Period (PresentationPeriod.EndingAtDelivery 2) "it follows the reader, as stored"
            | other -> failtestf "expected the changed request, got %A" other
        }

        test "move, add a section, set the page's standing range and remove each propose and save" {
            let r = seeded ()

            let saveOf (answer: ToolHelpers.ToolAnswer) =
                let saved = save r "owner" (proposalOf answer) "team"
                Expect.stringContains saved.Text "Saved proposal" saved.Text

            saveOf (call r "owner" LayoutTool.MoveBlock (pageArgs """ "block":"revenue","after":"breakdowns" """))

            Expect.equal (childrenOf (folded r "owner").Tree "root") (Some [ "title"; "breakdowns"; "revenue" ]) "moved"

            saveOf (
                call
                    r
                    "owner"
                    LayoutTool.SetSection
                    (pageArgs """ "action":"add","title":"Notes","before":"revenue" """)
            )

            Expect.equal
                (childrenOf (folded r "owner").Tree "root")
                (Some [ "title"; "breakdowns"; "notes"; "revenue" ])
                "a new section, placed"

            saveOf (call r "owner" LayoutTool.SetDefault (pageArgs """ "period":{"day":"2026-10-02","rangeDays":2} """))

            let requests = requestsOf (folded r "owner")
            Expect.equal requests.Count 2 "both requests, re-keyed"

            for KeyValue(_, request) in requests do
                match request with
                | PageRequest.Presentation(p, _) ->
                    Expect.equal p.Period (PresentationPeriod.Ending(day1.AddDays 1.0, 2)) "each takes the range"
                | PageRequest.Pipeline _ -> failtest "no pipeline here"

            saveOf (
                call
                    r
                    "owner"
                    LayoutTool.AddBlock
                    (pageArgs
                        """ "request":{"kind":"presentation","payload":{"kind":"breakdown","tableId":"daily-trade","metrics":["revenue"]}},"key":"standing","into":"notes" """)
            )

            match
                requestsOf (folded r "owner")
                |> Map.toList
                |> List.tryFind (fun (key, _) -> key.StartsWith "standing~")
            with
            | Some(_, PageRequest.Presentation(p, _)) ->
                Expect.equal
                    p.Period
                    (PresentationPeriod.Ending(day1.AddDays 1.0, 2))
                    "a block added without a range takes the page's"
            | other -> failtestf "expected the added request, got %A" other

            saveOf (call r "owner" LayoutTool.RemoveBlock (pageArgs """ "block":"standing" """))
            saveOf (call r "owner" LayoutTool.RemoveBlock (pageArgs """ "block":"by-site" """))
            Expect.equal (childrenOf (folded r "owner").Tree "breakdowns") (Some []) "removed"
            Expect.equal (requestsOf (folded r "owner")).Count 1 "its request is dropped with it"
        }
    ]

// ── Tabbed sections ────────────────────────────────────────────────────

/// The breakdowns section holds two cards: by site, and by day (the
/// comparison drawn again).
let private tabbable (r: Rig) : Node<unit> =
    seedTreeWith
        (fun r -> [
            bySite r
            container "by-day" BoxRole.Section "Revenue by day" [ chartFor r "by-day-chart" "revenue-30d" comparison ]
        ])
        r

/// A tabbable page whose deployment enables every viewer's own layer.
let private tabbableRig () =
    seededWith
        {
            PageStoreOptions.defaults with
                IndividualLayer = IndividualLayer.EveryViewer
        }
        tabbable

let private saveAs (r: Rig) (userId: string) (layer: string) (answer: ToolHelpers.ToolAnswer) =
    let saved = save r userId (proposalOf answer) layer
    Expect.stringContains saved.Text "Saved proposal" saved.Text

let private tabsArgs (tabs: string) =
    pageArgs (sprintf """ "action":"tabs","section":"breakdowns","tabs":%s """ tabs)

let private bySiteAndByDay =
    tabsArgs """[{"label":"By site","blocks":["by-site"]},{"label":"By day","blocks":["by-day"]}]"""

let private parentOf (tree: Node<unit>) (id: string) : string option =
    let rec find (n: Node<unit>) =
        let children = NodeChildren.children NodeChildren.Reach.kindHeld n

        if children |> List.exists (fun c -> c.Id = id) then
            Some n.Id
        else
            children |> List.tryPick find

    find tree

let private literal (text: TextSource option) =
    match text with
    | Some(TextSource.Literal s) -> Some s
    | _ -> None

let private headingOf (tree: Node<unit>) (id: string) =
    match findNode tree id |> Option.map _.Kind with
    | Some(NodeKind.Box spec) -> literal spec.Heading
    | other -> failtestf "expected box '%s', got %A" id other

/// The section's tab set, and its tabs as (id, label, block ids).
let private tabsOf (tree: Node<unit>) (sectionId: string) =
    match childrenOf tree sectionId with
    | Some ids ->
        match
            ids
            |> List.choose (findNode tree)
            |> List.filter (fun n ->
                match n.Kind with
                | NodeKind.Tabs _ -> true
                | _ -> false)
        with
        | [ tabSet ] ->
            match tabSet.Kind with
            | NodeKind.Tabs spec ->
                Expect.isNone spec.TabHeaders "the tabs carry no header list: each card's heading is its label"

                match spec.ActiveIndex with
                | Binding.State(key, Some 0) ->
                    Expect.equal key tabSet.Id "the active tab is viewer state keyed by the tab set"
                | other -> failtestf "expected the active tab bound to viewer state, got %A" other

                tabSet.Id,
                spec.Children
                |> List.map (fun tab -> tab.Id, headingOf tree tab.Id, childrenOf tree tab.Id |> Option.defaultValue [])
            | _ -> failtest "a tab set"
        | other -> failtestf "expected one tab set in '%s', got %A" sectionId (other |> List.map _.Id)
    | None -> failtestf "no section '%s'" sectionId

/// The ops one layer holds, as stored.
let private layerOps (page: FoldedPage) (layer: PageLayer) : TreeOp<unit> list =
    page.Layers
    |> List.filter (fun l -> l.Key.Layer = layer)
    |> List.collect (fun l -> l.Records |> List.map _.Op)

/// Every op stays inside `sectionId`'s subtree, and none re-states a node's
/// children: no `EditNode` over a node holding children, no `ReplaceRoot`.
let private expectConfined (before: Node<unit>) (sectionId: string) (ops: TreeOp<unit> list) =
    let subtree (tree: Node<unit>) =
        match findNode tree sectionId with
        | Some section -> Introspect.allNodeIds section |> Set.ofList
        | None -> Set.empty

    Expect.isNonEmpty ops "the verb emitted ops"

    ops
    |> List.fold
        (fun (tree: Node<unit>) op ->
            match op with
            | TreeOp.ReplaceRoot _ -> failtest "a ReplaceRoot"
            | TreeOp.Batch _ -> failtest "a batch: each op is checked on its own"
            | TreeOp.EditNode(NodeId id, _) ->
                match findNode tree id |> Option.bind (fun n -> Introspect.getChildren n.Kind) with
                | Some(_ :: _) -> failtestf "an EditNode over '%s', which holds children" id
                | _ -> ()
            | _ -> ()

            match Apply.apply op tree with
            | Error e -> failtestf "%A does not apply: %s" op e.Message
            | Ok after ->
                let inside = Set.union (subtree tree) (subtree after)

                for target in TreeOp.targets op do
                    Expect.isTrue (inside.Contains target) (sprintf "%A stays inside section '%s'" op sectionId)

                after)
        before
    |> ignore

let private tabTests =
    testList "tabbed sections" [
        test
            "putting the breakdowns in tabs by site and by day proposes, previews and saves, and moves no block out of its id" {
            let r = tabbableRig ()
            let before = (folded r "owner").Tree

            let answer = call r "owner" LayoutTool.SetSection bySiteAndByDay
            expectProposed answer
            Expect.stringContains answer.Text "2 tab(s): 'By site', 'By day'" answer.Text

            Expect.equal
                (childrenOf (folded r "owner").Tree "breakdowns")
                (Some [ "by-site"; "by-day" ])
                "a proposal writes nothing"

            saveAs r "owner" "team" answer

            let after = folded r "owner"
            let tabSetId, tabs = tabsOf after.Tree "breakdowns"
            Expect.equal (childrenOf after.Tree "breakdowns") (Some [ tabSetId ]) "the section holds its tabs"

            Expect.equal
                (tabs |> List.map (fun (_, label, blocks) -> label, blocks))
                [ Some "By site", [ "by-site" ]; Some "By day", [ "by-day" ] ]
                "each block in its tab, under its label"

            Expect.equal (chartOf after.Tree "by-site-chart" |> keyOf) "revenue-by-site" "the block is the same node"
            Expect.isEmpty after.Conflicts "the fold is clean"
            expectConfined before "breakdowns" (layerOps after PageLayer.Team)
        }

        test "an individual's retitle inside a block survives the team tabbing the section" {
            let r = tabbableRig ()

            call r "member" LayoutTool.Retitle (pageArgs """ "block":"by-site-chart","title":"My sites" """)
            |> saveAs r "member" "individual"

            call r "owner" LayoutTool.SetSection bySiteAndByDay |> saveAs r "owner" "team"

            let mine = folded r "member"
            Expect.isEmpty mine.Conflicts "nothing conflicts"
            Expect.equal (literal (chartOf mine.Tree "by-site-chart").Title) (Some "My sites") "the retitle is intact"

            let _, tabs = tabsOf mine.Tree "breakdowns"

            Expect.equal
                (tabs |> List.map (fun (_, label, blocks) -> label, blocks))
                [ Some "By site", [ "by-site" ]; Some "By day", [ "by-day" ] ]
                "and the block is inside its tab"

            let ops = layerOps mine PageLayer.Individual

            match ops with
            | [ TreeOp.UpdateProp(NodeId "by-site-chart", "Title", _) ] -> ()
            | other -> failtestf "the individual layer holds its one edit, got %A" other
        }

        test "the team tabs, an individual retitles a block inside a tab, the team renames the tab: both edits hold" {
            let r = tabbableRig ()
            call r "owner" LayoutTool.SetSection bySiteAndByDay |> saveAs r "owner" "team"

            let siteTab =
                match tabsOf (folded r "owner").Tree "breakdowns" with
                | _, (id, _, _) :: _ -> id
                | _ -> failtest "the tabs"

            call r "member" LayoutTool.Retitle (pageArgs """ "block":"by-site-chart","title":"My sites" """)
            |> saveAs r "member" "individual"

            let before = (folded r "owner").Tree
            let opsBefore = layerOps (folded r "owner") PageLayer.Team |> List.length

            call
                r
                "owner"
                LayoutTool.SetSection
                (tabsArgs (
                    sprintf
                        """[{"tab":"%s","label":"Sites","blocks":["by-site"]},{"label":"By day","blocks":["by-day"]}]"""
                        siteTab
                ))
            |> saveAs r "owner" "team"

            let renamed = layerOps (folded r "owner") PageLayer.Team |> List.skip opsBefore

            match renamed with
            | [ TreeOp.UpdateProp(NodeId id, "Heading", _) ] when id = siteTab -> ()
            | other -> failtestf "renaming a tab is one edit of its heading, got %A" other

            expectConfined before "breakdowns" renamed

            let mine = folded r "member"
            Expect.isEmpty mine.Conflicts "nothing conflicts"
            Expect.equal (literal (chartOf mine.Tree "by-site-chart").Title) (Some "My sites") "the retitle holds"
            Expect.equal (headingOf mine.Tree siteTab) (Some "Sites") "and so does the rename"
            Expect.equal (parentOf mine.Tree "by-site") (Some siteTab) "the block is still in its tab"
        }

        test "an individual's tabs keep the team's later edits under the section" {
            let r = tabbableRig ()

            call r "member" LayoutTool.SetSection bySiteAndByDay
            |> saveAs r "member" "individual"

            call r "owner" LayoutTool.Retitle (pageArgs """ "block":"by-site-chart","title":"Sites, team" """)
            |> saveAs r "owner" "team"

            call r "owner" LayoutTool.MoveBlock (pageArgs """ "block":"revenue","into":"breakdowns" """)
            |> saveAs r "owner" "team"

            let mine = folded r "member"
            Expect.isEmpty mine.Conflicts "nothing conflicts"

            Expect.equal
                (literal (chartOf mine.Tree "by-site-chart").Title)
                (Some "Sites, team")
                "the team's later retitle reaches the block inside the individual's tab"

            let tabSetId, tabs = tabsOf mine.Tree "breakdowns"

            Expect.equal
                (childrenOf mine.Tree "breakdowns")
                (Some [ "revenue"; tabSetId ])
                "the block the team added to the section is not lost"

            Expect.equal
                (tabs |> List.map (fun (_, _, blocks) -> blocks))
                [ [ "by-site" ]; [ "by-day" ] ]
                "the tabs hold"
        }

        test "a tab the team removes under an individual's retitle of it is a conflict naming both acts" {
            let r = tabbableRig ()
            call r "owner" LayoutTool.SetSection bySiteAndByDay |> saveAs r "owner" "team"

            let siteTab, dayTab =
                match tabsOf (folded r "owner").Tree "breakdowns" with
                | _, [ (site, _, _); (day, _, _) ] -> site, day
                | _ -> failtest "two tabs"

            call r "member" LayoutTool.Retitle (pageArgs (sprintf """ "block":"%s","title":"Days" """ dayTab))
            |> saveAs r "member" "individual"

            call
                r
                "owner"
                LayoutTool.SetSection
                (tabsArgs (sprintf """[{"tab":"%s","label":"All","blocks":["by-site","by-day"]}]""" siteTab))
            |> saveAs r "owner" "team"

            let removedAt =
                layerOps (folded r "owner") PageLayer.Team
                |> List.findIndexBack (function
                    | TreeOp.RemoveNode(NodeId id) -> id = dayTab
                    | _ -> false)

            let mine = folded r "member"

            match mine.Conflicts with
            | [ conflict ] ->
                Expect.equal conflict.Act.Layer PageLayer.Individual "the individual's act"
                Expect.equal conflict.Act.Principal "member" "by the member"
                Expect.equal conflict.Act.Seq 0 "its first"

                match conflict.Cause with
                | ConflictCause.Removed(NodeId target, removedBy) ->
                    Expect.equal target dayTab "the retitled tab"
                    Expect.equal removedBy.Layer PageLayer.Team "removed by the team's act"
                    Expect.equal removedBy.Seq removedAt "the re-tab's removal"
                | other -> failtestf "expected a removal, got %A" other
            | other -> failtestf "expected one conflict, got %A" other

            let _, tabs = tabsOf mine.Tree "breakdowns"

            Expect.equal
                (tabs |> List.map (fun (_, label, blocks) -> label, blocks))
                [ Some "All", [ "by-site"; "by-day" ] ]
                "the rest folds"
        }

        test "reordering tabs is one reorder, and untab puts the blocks back where the tabs stood" {
            let r = tabbableRig ()
            call r "owner" LayoutTool.SetSection bySiteAndByDay |> saveAs r "owner" "team"
            let tabSetId, tabs = tabsOf (folded r "owner").Tree "breakdowns"

            let count () =
                layerOps (folded r "owner") PageLayer.Team |> List.length

            let n = count ()

            call
                r
                "owner"
                LayoutTool.SetSection
                (tabsArgs """[{"label":"By day","blocks":["by-day"]},{"label":"By site","blocks":["by-site"]}]""")
            |> saveAs r "owner" "team"

            match layerOps (folded r "owner") PageLayer.Team |> List.skip n with
            | [ TreeOp.ReorderChildren(NodeId id, order) ] ->
                Expect.equal id tabSetId "the tab set"
                Expect.equal order (tabs |> List.rev |> List.map (fun (tab, _, _) -> NodeId tab)) "day, then site"
            | other -> failtestf "expected one reorder, got %A" other

            let n = count ()
            let before' = (folded r "owner").Tree

            call r "owner" LayoutTool.SetSection (pageArgs """ "action":"untab","section":"breakdowns" """)
            |> saveAs r "owner" "team"

            let after = folded r "owner"
            Expect.equal (childrenOf after.Tree "breakdowns") (Some [ "by-day"; "by-site" ]) "in tab order"
            Expect.isNone (findNode after.Tree tabSetId) "the tab set is gone"
            expectConfined before' "breakdowns" (layerOps after PageLayer.Team |> List.skip n)
        }

        test "a block named twice, a node outside the section, a block in no tab and an unknown tab are refused by name" {
            let r = tabbableRig ()
            let hash = (folded r "owner").ContentHash

            let refused (args: string) (cause: string) (names: string) =
                let answer = call r "owner" LayoutTool.SetSection args
                Expect.stringContains answer.Text (sprintf "(%s)" cause) answer.Text
                Expect.stringContains answer.Text names answer.Text
                Expect.isEmpty answer.Parts "nothing is proposed"

            refused
                (tabsArgs """[{"label":"A","blocks":["by-site"]},{"label":"B","blocks":["by-day","by-site"]}]""")
                "tabs-block-named-twice"
                "'by-site'"

            refused
                (tabsArgs """[{"label":"A","blocks":["by-site","title"]},{"label":"B","blocks":["by-day"]}]""")
                "tabs-not-in-section"
                "'title'"

            refused
                (tabsArgs """[{"label":"A","blocks":["by-site","nowhere"]},{"label":"B","blocks":["by-day"]}]""")
                "unknown-node"
                "'nowhere'"

            refused (tabsArgs """[{"label":"A","blocks":["by-site"]}]""") "tabs-unassigned" "'by-day'"

            refused
                (tabsArgs """[{"tab":"by-site","label":"A","blocks":["by-site","by-day"]}]""")
                "tabs-unknown-tab"
                "'by-site'"

            refused (pageArgs """ "action":"untab","section":"breakdowns" """) "tabs-not-tabbed" "'breakdowns'"
            refused (tabsArgs "[]") "arguments" "untab"
            refused (tabsArgs """[{"label":"A","blocks":[]}]""") "arguments" "holds no blocks"

            refused
                (pageArgs """ "action":"add","title":"X","tabs":[{"label":"A","blocks":["by-site"]}] """)
                "arguments"
                "'tabs'"

            Expect.equal (folded r "owner").ContentHash hash "nothing was written"
        }
    ]

// ── A seeded metric and sparkline, with no language profile ────────────

/// The seed page's requests, and one over a table the composition does not
/// declare.
let private figureRequests =
    seedRequests
    |> Map.add
        "undeclared"
        (PageRequest.Presentation(
            {
                breakdown with
                    TableId = "not-declared"
            },
            []
        ))

/// The seed page with a metric and a sparkline beside its charts, the metric's
/// comparison drawing the request `comparison`.
let private figureTree (comparison: string) (r: Rig) : Node<unit> =
    let from (key: string) : Binding<'T> =
        Binding.Query(key, (fun (o: obj) -> unbox<'T> o), None)

    seedTreeWith
        (fun r -> [
            bySite r
            Fuaran.metric "figure" {
                Defaults.metric with
                    Label = TextSource.Literal "Revenue"
                    Value = from "revenue-by-site"
                    Trend = Some(from "revenue-30d")
                    Comparisons = [
                        {
                            Label = TextSource.Literal "Plan"
                            Value = from comparison
                            Format = CellFormat.None
                            Polarity = TrendPolarity.HigherIsBetter
                        }
                    ]
            }
            Fuaran.sparkline "line" {
                Defaults.sparkline with
                    Source = from "revenue-by-site"
            }
        ])
        r

let private figurePage (comparison: string) : Rig =
    seededHolding figureRequests PageStoreOptions.defaults (figureTree comparison)

/// The request keys of the metric's value, trend and comparison, then the
/// sparkline's; failing when one is not a request binding.
let private figureKeysOf (tree: Node<unit>) : string list =
    let key (binding: Binding<'T>) =
        match binding with
        | Binding.Query(key, _, _) -> key
        | other -> failtestf "expected a request binding, got %A" other

    match findNode tree "figure" |> Option.map _.Kind, findNode tree "line" |> Option.map _.Kind with
    | Some(NodeKind.Metric metric), Some(NodeKind.Sparkline line) -> [
        key metric.Value
        yield! metric.Trend |> Option.toList |> List.map key
        yield! metric.Comparisons |> List.map (fun c -> key c.Value)
        key line.Source
      ]
    | other -> failtestf "expected the seeded metric and sparkline, got %A" other

let private seededFigures (comparison: string) = [ "revenue-by-site"; "revenue-30d"; comparison; "revenue-by-site" ]

let private previewOf (answer: ToolHelpers.ToolAnswer) : Node<unit> =
    match answer.Parts with
    | [ BlockPart(node, _) ] ->
        match JsonDecode.decodeNode node with
        | Ok tree -> WireTree.reify tree |> Fuaran.UI.NodeMap.mapMsg (fun _ -> ())
        | Error e -> failtestf "the preview does not decode: %A" e
    | other -> failtestf "expected one proposed block, got %A (%s)" other answer.Text

let private seededFigureTests =
    testList "a seeded metric and sparkline, with no language profile" [
        test "changing a request moves the chart that draws it, and leaves the metric and sparkline as stored" {
            let r = figurePage "revenue-30d"

            for tool, members in
                [
                    LayoutTool.SetRequest, """ "key":"revenue-by-site","period":{"day":"2026-10-02"} """
                    LayoutTool.SetDefault, """ "period":{"day":"2026-10-03","rangeDays":2} """
                ] do
                let before = keyOf (chartOf (folded r "owner").Tree "by-site-chart")

                let args =
                    if tool = LayoutTool.SetRequest then
                        members.Replace("revenue-by-site", before)
                    else
                        members

                let answer = call r "owner" tool (pageArgs args)
                expectProposed answer

                Expect.stringContains
                    (save r "owner" (proposalOf answer) "team").Text
                    "Saved proposal"
                    "the edit is saved"

                let after = folded r "owner"
                Expect.notEqual (keyOf (chartOf after.Tree "by-site-chart")) before "the chart follows its request"

                Expect.equal
                    (figureKeysOf after.Tree)
                    (seededFigures "revenue-30d")
                    "the metric and sparkline are as seeded"

                Expect.isFalse ((requestsOf after).ContainsKey before) "the old request is dropped"
        }

        test "changing a request only a metric and a sparkline draw is an edit with no ops" {
            let r =
                seededHolding figureRequests PageStoreOptions.defaults (fun r ->
                    match (figureTree "revenue-30d" r).Kind with
                    | NodeKind.Box spec ->
                        Fuaran.box "root" {
                            spec with
                                Children =
                                    spec.Children
                                    |> List.map (fun n ->
                                        match n.Kind with
                                        | NodeKind.Box inner when n.Id = "breakdowns" ->
                                            Fuaran.box n.Id {
                                                inner with
                                                    Children =
                                                        inner.Children |> List.filter (fun c -> c.Id <> "by-site")
                                            }
                                        | _ -> n)
                        }
                    | other -> failtestf "expected the root box, got %A" other)

            let answer =
                call
                    r
                    "owner"
                    LayoutTool.SetRequest
                    (pageArgs """ "key":"revenue-by-site","period":{"day":"2026-10-02"} """)

            Expect.stringContains answer.Text "layout_set_request refused (no-change)" answer.Text
            Expect.stringContains answer.Text "the edit has no ops" answer.Text
        }

        test "a request only a metric's trend or comparison names leaves at the next edit, and its read is not checked" {
            let r = figurePage "undeclared"

            let answer =
                call r "owner" LayoutTool.RemoveBlock (pageArgs """ "block":"revenue" """)

            expectProposed answer

            Expect.stringContains
                (save r "owner" (proposalOf answer) "team").Text
                "Saved proposal"
                "the edit is accepted though a comparison names a table the composition does not declare"

            let after = folded r "owner"

            Expect.equal
                (requestsOf after |> Map.toList |> List.map fst)
                [ "revenue-by-site" ]
                "the requests of the value, the sparkline and the chart stay"

            Expect.equal (figureKeysOf after.Tree) (seededFigures "undeclared") "the metric and sparkline are as seeded"
        }

        test "the preview leaves the metric and sparkline as stored, and reads no request for them" {
            let r = figurePage "revenue-30d"

            let answer =
                call r "owner" LayoutTool.Retitle (pageArgs """ "block":"by-site","title":"By site" """)

            expectProposed answer

            Expect.equal
                (figureKeysOf (previewOf answer))
                (seededFigures "revenue-30d")
                "neither drawn nor replaced by a note"

            Expect.stringContains answer.Text "2 request(s) drawn" "the two charts'"
        }
    ]

// ── A composed block under a language profile ──────────────────────────

let private profileOf (profile: LanguageProfile) : RegisteredLanguageProfile =
    match LanguageProfile.register RenderTools.languageSchema profile with
    | Ok registered -> registered
    | Error refusals -> failtestf "the profile registers: %A" refusals

/// A summary card's kinds, and the four that draw from a request.
let private cardProfile =
    LanguageProfile.named "cards"
    |> LanguageProfile.withKind "Box" [ "children"; "heading"; "layout"; "role" ]
    |> LanguageProfile.withKind "Heading" [ "level"; "text" ]
    |> LanguageProfile.withKind "Markdown" [ "text" ]
    |> LanguageProfile.withKind "Chart" [ "kind"; "source"; "xField"; "yFields" ]
    |> LanguageProfile.withKind "DataGrid" [ "columns"; "rowKeyField"; "source" ]
    |> LanguageProfile.withKind "Metric" [ "comparisons"; "label"; "trend"; "value" ]
    |> LanguageProfile.withKind "Sparkline" [ "source" ]
    |> profileOf

let private composeUnder (profile: RegisteredLanguageProfile option) (r: Rig) (members: string) =
    LayoutTools.answerUnder profile LayoutTool.AddBlock (callerOf r "owner") (pageArgs members)
    |> run

/// A call of `tool` in a deployment registering the cards profile.
let private callUnder (r: Rig) (tool: LayoutTool) (args: string) =
    LayoutTools.answerUnder (Some cardProfile) tool (callerOf r "owner") args |> run

/// The arguments composing `node`, and where to place it.
let private composed (placement: string) (node: string) =
    sprintf """ "composed":%s%s """ node placement

let private cardOf (children: string list) =
    sprintf
        """{"id":"summary","kind":{"$type":"Box","children":[%s],"heading":"Summary","layout":{"$type":"Auto"},"role":"Group"}}"""
        (String.concat "," children)

let private note =
    """{"id":"summary-note","kind":{"$type":"Markdown","text":"Revenue by site, beside the trend."}}"""

let private chartNode (source: string) =
    sprintf
        """{"id":"summary-chart","kind":{"$type":"Chart","kind":"Bar","source":%s,"xField":"subject","yFields":["revenue"]}}"""
        source

let private drawing (key: string) =
    sprintf """{"$type":"Query","name":"%s"}""" key

let private metricNode (extra: string) (value: string) =
    sprintf """{"id":"summary-figure","kind":{"$type":"Metric","label":"Revenue","value":%s%s}}""" value extra

let private sparklineNode (source: string) =
    sprintf """{"id":"summary-line","kind":{"$type":"Sparkline","source":%s}}""" source

let private expectRefused (cause: string) (named: string list) (answer: ToolHelpers.ToolAnswer) =
    Expect.stringContains answer.Text (sprintf "layout_add_block refused (%s)" cause) answer.Text

    for name in named do
        Expect.stringContains answer.Text name answer.Text

    Expect.isEmpty answer.Parts "nothing is previewed"

let private saveAnswer (r: Rig) (answer: ToolHelpers.ToolAnswer) =
    let saved = save r "owner" (proposalOf answer) "team"
    Expect.stringContains saved.Text "Saved proposal" saved.Text

let private nodeOf (tree: Node<unit>) (id: string) : Node<unit> =
    match findNode tree id with
    | Some n -> n
    | None -> failtestf "the page holds '%s'" id

/// A rig whose page also draws one site's revenue: on the last day (one
/// figure), and over the three days (one series).
let private withFigures () : Rig * string * string =
    let r = seeded ()

    let add (kind: string) (key: string) (period: string) =
        call
            r
            "owner"
            LayoutTool.AddBlock
            (pageArgs (
                sprintf
                    """ "request":{"kind":"presentation","payload":{"kind":"%s","tableId":"daily-trade","metrics":["revenue"],"subjectPrefix":["north","s1"],"period":%s}},"key":"%s" """
                    kind
                    period
                    key
            ))
        |> saveAnswer r

        keyOf (chartOf (folded r "owner").Tree (key + "-chart"))

    let figure = add "breakdown" "one" """{"day":"2026-10-03"}"""
    let series = add "trend" "line" """{"day":"2026-10-03","rangeDays":3}"""
    r, figure, series

let private figuresIn (tree: Node<unit>) (id: string) =
    match (nodeOf tree id).Kind with
    | NodeKind.Metric spec -> [
        spec.Value
        yield! Option.toList spec.Trend
        yield! spec.Comparisons |> List.map _.Value
      ]
    | other -> failtestf "expected a metric, got %A" other

let private composedTests =
    testList "a composed block" [
        test "a composed card beside a chart is admitted under the profile, previewed and saved as composed" {
            let r = seeded ()
            let before = folded r "owner"

            let answer =
                cardOf [ note; chartNode (drawing "revenue-by-site") ]
                |> composed ""","after":"revenue" """
                |> composeUnder (Some cardProfile) r

            expectProposed answer
            Expect.stringContains answer.Text "the composed block 'summary' into 'root'" "the summary says where"
            Expect.stringContains answer.Text "drawing 'revenue-by-site'" "and what it draws"
            Expect.equal (folded r "owner").ContentHash before.ContentHash "a proposal writes nothing"

            saveAnswer r answer

            let after = folded r "owner"

            Expect.equal
                (childrenOf after.Tree "root")
                (Some [ "title"; "revenue"; "summary"; "breakdowns" ])
                "placed beside the chart"

            Expect.equal (childrenOf after.Tree "summary") (Some [ "summary-note"; "summary-chart" ]) "as composed"
            Expect.equal (chartOf after.Tree "summary-chart" |> keyOf) "revenue-by-site" "its chart names the request"
            Expect.equal (requestsOf after) (requestsOf before) "the page's requests are the ones it held"
        }

        test "a kind, field, row or request outside the grammar is refused, each by name" {
            let r = seeded ()
            let refused = composed "" >> composeUnder (Some cardProfile) r

            refused (cardOf [ """{"id":"tag","kind":{"$type":"Badge","label":"New"}}""" ])
            |> expectRefused "grammar" [ "'cards'"; "node 'tag' is a 'Badge'" ]

            refused (
                cardOf [
                    """{"id":"head","kind":{"$type":"Heading","level":3,"text":"T","variant":"Display"}}"""
                ]
            )
            |> expectRefused "grammar" [ "node 'head' (Heading) writes field 'variant'" ]

            refused (cardOf [ chartNode """{"$type":"Static","value":[{"subject":"s1","revenue":1}]}""" ])
            |> expectRefused "inline-rows" [ "node 'summary-chart' (Chart) writes 'source' inline" ]

            refused (chartNode """[{"subject":"s1","revenue":1}]""")
            |> expectRefused "inline-rows" [ "'summary-chart'" ]

            refused (cardOf [ sparklineNode """{"$type":"Static","value":[1,2]}""" ])
            |> expectRefused "inline-rows" [ "node 'summary-line' (Sparkline)" ]

            refused (cardOf [ chartNode (drawing "made-up") ])
            |> expectRefused "unknown-request" [ "'made-up'"; "revenue-30d, revenue-by-site" ]

            refused (
                cardOf [
                    chartNode (drawing "made-up")
                    """{"id":"tag","kind":{"$type":"Badge","label":"New"}}"""
                ]
            )
            |> expectRefused "grammar" [ "'made-up'"; "'Badge'" ]

            refused "\"a card\"" |> expectRefused "arguments" [ "not a node" ]
        }

        test "every figure of a composed metric names a request, its trend and comparisons too" {
            let r = seeded ()
            let refused = composed "" >> composeUnder (Some cardProfile) r
            let value = drawing "revenue-by-site"

            refused (metricNode "" "1200")
            |> expectRefused "inline-rows" [ "writes 'value' inline" ]

            refused (metricNode ""","trend":0.12""" value)
            |> expectRefused "inline-rows" [ "writes 'trend' inline" ]

            refused (metricNode ""","comparisons":[{"label":"Plan","value":900}]""" value)
            |> expectRefused "inline-rows" [ "writes 'comparisons' inline" ]

            refused (metricNode (sprintf ""","trend":%s""" (drawing "made-up")) value)
            |> expectRefused "unknown-request" [ "'made-up'" ]
        }

        test "a member written twice cannot carry a row past the grammar" {
            let r = seeded ()
            let rows = """{"$type":"Static","value":[{"subject":"s1","revenue":1}]}"""

            for node in
                [
                    sprintf
                        """{"id":"c","kind":{"$type":"Chart","kind":"Bar","source":%s,"source":%s,"xField":"subject","yFields":["revenue"]}}"""
                        (drawing "revenue-by-site")
                        rows
                    sprintf
                        """{"id":"c","kind":{"$type":"Markdown","text":"x"},"kind":{"$type":"Chart","kind":"Bar","source":%s,"xField":"subject","yFields":["revenue"]}}"""
                        rows
                ] do
                composed "" node
                |> composeUnder (Some cardProfile) r
                |> expectRefused "grammar" [ "repeated member name" ]
        }

        test "a composed block meets the page's own checks: an id already there, a column its request lacks" {
            let r = seeded ()
            let refused = composed "" >> composeUnder (Some cardProfile) r

            refused (cardOf [ note.Replace("summary-note", "by-site") ])
            |> expectRefused "ops-do-not-apply" [ "by-site" ]

            refused (
                cardOf [
                    (chartNode (drawing "revenue-by-site")).Replace("[\"revenue\"]", "[\"margin\"]")
                ]
            )
            |> expectRefused "binding" [ "margin" ]

            note
            |> composed ""","into":"nowhere" """
            |> composeUnder (Some cardProfile) r
            |> expectRefused "unknown-node" [ "'nowhere'" ]
        }

        test "a composed block goes without the arguments of a block drawn from a request" {
            let r = seeded ()

            for name, value in
                [
                    "title", "\"Summary\""
                    "key", "\"summary\""
                    "block", "\"chart\""
                    "request", """{"kind":"presentation","payload":{}}"""
                ] do
                note
                |> composed (sprintf ""","%s":%s""" name value)
                |> composeUnder (Some cardProfile) r
                |> expectRefused "arguments" [ sprintf "'%s'" name ]

            composeUnder (Some cardProfile) r """ "composed":null """
            |> expectRefused "arguments" [ "'request' is required" ]
        }

        test "with no profile a composed block is refused as an argument the tool does not take, or for its rows" {
            let r = seeded ()
            let refused = composed "" >> pageArgs >> call r "owner" LayoutTool.AddBlock

            refused (cardOf [ note; chartNode (drawing "revenue-by-site") ])
            |> expectRefused "arguments" [
                "'composed' is not an argument of layout_add_block (its arguments: after, before, block, delivery, into, key, module, page, request, title)"
            ]

            refused (chartNode (drawing "revenue-by-site"))
            |> expectRefused "inline-rows" [ "the argument 'composed.kind.source'" ]
        }

        test "under a profile a block drawn from a request is judged as before, and rows beside it are refused" {
            let r = seeded ()

            // The profile admits no Box, and the card the tool builds is one.
            let charts =
                LanguageProfile.named "text"
                |> LanguageProfile.withKind "Markdown" [ "text" ]
                |> profileOf

            let request =
                """ "request":{"kind":"presentation","payload":{"kind":"breakdown","tableId":"daily-trade","metrics":["revenue"],"period":{"day":"2026-10-01"}}} """

            composeUnder (Some charts) r request |> expectProposed

            composeUnder (Some charts) r (request + ""","rows":[{"subject":"s1"}] """)
            |> expectRefused "inline-rows" [ "'rows'" ]
        }

        test "a composed metric and sparkline are drawn in the preview, and follow their request when it changes" {
            let r, figure, series = withFigures ()

            let answer =
                cardOf [
                    metricNode
                        (sprintf
                            ""","trend":%s,"comparisons":[{"label":"Same","value":%s}]"""
                            (drawing figure)
                            (drawing figure))
                        (drawing figure)
                    sparklineNode (drawing series)
                ]
                |> composed ""
                |> composeUnder (Some cardProfile) r

            expectProposed answer

            let shown (tree: Node<unit>) =
                figuresIn tree "summary-figure"
                |> List.map (function
                    | Binding.Static(Some v) -> v
                    | other -> failtestf "expected the figure drawn, got %A" other)

            let on day = float (revenueOn day "s1")
            Expect.equal (shown (previewOf answer)) [ on 2; on 2; on 2 ] "the last day's figure"

            match (nodeOf (previewOf answer) "summary-line").Kind with
            | NodeKind.Sparkline { Source = Binding.Static(Some points) } ->
                Expect.equal points [ on 0; on 1; on 2 ] "the three days, in order"
            | other -> failtestf "expected the sparkline drawn, got %A" other

            saveAnswer r answer

            let changed =
                callUnder
                    r
                    LayoutTool.SetRequest
                    (pageArgs (sprintf """ "key":"%s","period":{"day":"2026-10-01"} """ figure))

            expectProposed changed
            Expect.equal (shown (previewOf changed)) [ on 0; on 0; on 0 ] "the first day's figure"
            saveAnswer r changed

            let after = folded r "owner"
            let moved = chartOf after.Tree "one-chart" |> keyOf
            Expect.notEqual moved figure "the request is held under a new key"

            for binding in figuresIn after.Tree "summary-figure" do
                match binding with
                | Binding.Query(key, _, _) -> Expect.equal key moved "every figure follows it"
                | other -> failtestf "expected a request binding, got %A" other

            Expect.isTrue ((requestsOf after).ContainsKey series) "the sparkline's request is still held"
        }

        test "a request only a metric's trend names stays with the page" {
            let r, figure, series = withFigures ()

            cardOf [ metricNode (sprintf ""","trend":%s""" (drawing figure)) (drawing series) ]
            |> composed ""
            |> composeUnder (Some cardProfile) r
            |> saveAnswer r

            callUnder r LayoutTool.RemoveBlock (pageArgs """ "block":"one" """)
            |> saveAnswer r

            Expect.isTrue ((requestsOf (folded r "owner")).ContainsKey figure) "the trend's request is held"
        }

        test "under a profile a seeded metric's comparison is kept, so its undeclared table refuses the edit" {
            let answer =
                callUnder (figurePage "undeclared") LayoutTool.RemoveBlock (pageArgs """ "block":"revenue" """)

            Expect.stringContains answer.Text "layout_remove_block refused (undeclared)" answer.Text
            Expect.stringContains answer.Text "'not-declared'" answer.Text
        }

        test "a metric whose request holds several figures previews a note, not a figure" {
            let r = seeded ()

            let answer =
                cardOf [ metricNode "" (drawing "revenue-by-site") ]
                |> composed ""
                |> composeUnder (Some cardProfile) r

            match (nodeOf (previewOf answer) "summary-figure").Kind with
            | NodeKind.Callout { Body = TextSource.Literal why } ->
                Expect.stringContains why "'revenue-by-site' does not resolve to one figure" "the note says why"
            | other -> failtestf "expected a note, got %A" other
        }
    ]

// ── Composition ────────────────────────────────────────────────────────

let private aiApp = AIToolSchemaTests.LayoutCensus.aiApp

let private names ((_, ai): ServerApp * AIOptions) =
    ai.AIAnsweringTools |> List.map (fun (d, _) -> d.Name)

let private compositionTests =
    testList "the composition" [
        test "withLayoutTools composes the nine tools with a fact store and a page store, once" {
            let once = aiApp FeatureMode.Enabled true |> PresentationCompose.withLayoutTools
            Expect.equal (names once) (LayoutTools.all |> List.map LayoutTools.name) "the nine tools"

            let twice = once |> PresentationCompose.withLayoutTools
            Expect.equal (names twice) (names once) "idempotent"

            let again = fst twice |> PresentationCompose.withPageRequests
            Expect.isTrue (obj.ReferenceEquals(again, fst twice)) "the page request resolvers are composed once"
        }

        test "no fact store, or no page store, registers nothing and returns the app itself" {
            for factStore, pageStore in
                [
                    FeatureMode.Disabled, true
                    FeatureMode.Enabled, false
                    FeatureMode.Disabled, false
                ] do
                let before = aiApp factStore pageStore
                let after = before |> PresentationCompose.withLayoutTools

                Expect.isTrue
                    (obj.ReferenceEquals(fst before, fst after)
                     && obj.ReferenceEquals(snd before, snd after))
                    (sprintf "%A, page store %b" factStore pageStore)
        }

        test "withLayoutLanguageProfile gives layout_add_block the composed block, in any order with the offsets" {
            let definitions = AIToolSchemaTests.LayoutCensus.providerDefinitions
            let bare = aiApp FeatureMode.Enabled true |> PresentationCompose.withLayoutTools
            let offering = PresentationCompose.withComparisonOffsets [ 7 ]
            let composing = PresentationCompose.withLayoutLanguageProfile cardProfile

            let changed (before: string list) (after: string list) =
                Expect.equal (List.length after) (List.length before) "no tool is added"

                List.zip before after
                |> List.filter (fun (a, b) -> a <> b)
                |> List.map (fun (_, b) -> b)

            match changed (definitions bare) (definitions (composing bare)) with
            | [ addBlock ] ->
                Expect.stringStarts addBlock "layout_add_block\n" "the one tool that moves"
                Expect.stringContains addBlock "\"composed\":" "it takes the block"
                Expect.stringContains addBlock "'cards'" "naming the profile"

                Expect.stringContains
                    addBlock
                    "Box, Chart, DataGrid, Heading, Markdown, Metric, Sparkline"
                    "and the kinds it admits"

                Expect.stringContains addBlock "\"required\":[\"module\",\"page\"]" "a request is no longer required"
            | other -> failtestf "expected one changed definition, got %A" other

            let both = definitions (bare |> composing |> offering)
            Expect.equal both (definitions (bare |> offering |> composing)) "either order offers both"
            Expect.exists both (fun d -> d.Contains "\"composed\":" && d.Contains "daysBefore:7") "the two together"

            Expect.equal (definitions (bare |> composing |> composing)) (definitions (composing bare)) "idempotent"

            Expect.equal
                (definitions (aiApp FeatureMode.Enabled true |> composing))
                (definitions (composing bare))
                "the layout tools are composed when they were not"

            for factStore, pageStore in [ FeatureMode.Disabled, true; FeatureMode.Enabled, false ] do
                let before = aiApp factStore pageStore
                let after = composing before

                Expect.isTrue
                    (obj.ReferenceEquals(fst before, fst after)
                     && obj.ReferenceEquals(snd before, snd after))
                    (sprintf "%A, page store %b: unchanged" factStore pageStore)
        }

        test "every composed executor holds the profile, offsets offered after it included" {
            let r = figurePage "revenue-30d"
            let services = ServiceCollection()
            services.AddSingleton<IFactStore>(r.Deps.Store) |> ignore

            services.AddSingleton<VectorKnowledgeTypes.IFactDisclosureGate>(r.Deps.Gate :?> FactDisclosureGate)
            |> ignore

            services.AddSingleton<IHeldFactDisclosureGate>(r.Deps.Gate) |> ignore
            services.AddSingleton<IFactTableRegistry>(r.Deps.Tables) |> ignore
            services.AddSingleton<IFactTableWriter>(r.Deps.Writer.Value) |> ignore
            services.AddSingleton<IMetricRegistry>(registry) |> ignore

            services.AddSingleton<LayoutToolsRuntime>(
                {
                    Store = r.Store
                    Resolvers = {
                        ForRequest = fun _ -> async.Return(Ok (callerOf r "owner").Resolver)
                    }
                    Proposals = r.Proposals
                }
            )
            |> ignore

            use provider = services.BuildServiceProvider()

            let answered
                (tool: LayoutTool)
                (members: string)
                (composition: ServerApp * AIOptions -> ServerApp * AIOptions)
                =
                let _, ai =
                    aiApp FeatureMode.Enabled true
                    |> PresentationCompose.withLayoutTools
                    |> composition

                let _, execute =
                    ai.AIAnsweringTools |> List.find (fun (d, _) -> d.Name = LayoutTools.name tool)

                let ctx = Microsoft.AspNetCore.Http.DefaultHttpContext(RequestServices = provider)
                ScopeResolution.carry ctx teamScope
                AccessContext.stamp ctx.Items (memberOf "owner")

                execute ctx (pageArgs members) |> run

            let underProfile =
                PresentationCompose.withLayoutLanguageProfile cardProfile
                >> PresentationCompose.withComparisonOffsets [ 7 ]

            let adding =
                answered LayoutTool.AddBlock (composed "" (cardOf [ note; chartNode (drawing "revenue-by-site") ]))

            adding id |> expectRefused "arguments" [ "'composed' is not an argument" ]

            adding underProfile |> expectProposed

            let retitling =
                answered LayoutTool.Retitle """ "block":"by-site","title":"By site" """

            Expect.equal
                (figureKeysOf (previewOf (retitling id)))
                (seededFigures "revenue-30d")
                "without the profile a seeded metric is left as stored"

            match (nodeOf (previewOf (retitling underProfile)) "figure").Kind with
            | NodeKind.Callout _ -> ()
            | other -> failtestf "expected the several figures of the seeded metric noted, got %A" other
        }

        test "the runtime is registered in a factory over the page store and the resolvers" {
            let app =
                let app, ai = aiApp FeatureMode.Enabled true |> PresentationCompose.withLayoutTools
                app |> withAI ai

            let services = ServiceCollection() :> IServiceCollection

            match ServerApp.serviceConfig app with
            | Some configure -> configure services |> ignore
            | None -> failtest "the composition registers its services"

            let runtime =
                services |> Seq.tryFind (fun d -> d.ServiceType = typeof<LayoutToolsRuntime>)

            match runtime with
            | Some d -> Expect.isNotNull (box d.ImplementationFactory) "resolved in a registration factory"
            | None -> failtest "the runtime is registered"
        }
    ]

let tests =
    testList "Layout tools" [
        acceptanceTests
        refusalTests
        gateTests
        editTests
        tabTests
        seededFigureTests
        composedTests
        compositionTests
    ]