// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.AI.Client.Tests.FactBrowseClientTests

// ─── The fact browse client companion ────────────────────────────────
//
// Pins, under Fable, the client half of the fact browse surface:
//
//   1. **The pages render with a table that has no runs yet**, and every
//      page has its empty state — asserted over real markup from a real
//      mount.
//   2. **The browser holds one page.** The model's transitions never
//      widen a request past the contract's page ceiling, and a drill-down
//      page replaces the last rather than accumulating.
//   3. **The knowledge base badge is gated on composition.** A coverage
//      narrative shows no fact-table badge until the fact browse module
//      is in the shell's published module list, and every other document
//      is untouched either way — so a deployment without the companion
//      renders byte-for-byte as before.
//
// Fable-side for the reason every pack here records: the model holds a
// module-level `Api.makeProxy`, which cannot be built under .NET
// reflection, and rendering needs a JS runtime.

open System
open Fable.Core
open Fable.Core.JsInterop
open Feliz
open SharedTypes
open ToolUp.Platform
open ToolUp.Platform.Testing
open ToolUp.Platform.VectorKnowledgeTypes
open ToolUp.Facts
open ToolUp.Facts.Client
open ToolUp.Facts.Client.FactBrowseModel
open Fuaran.UI.Operability
open ToolUp.AI.Client.Tests.NodeTest

// ─── Fixtures ────────────────────────────────────────────────────────

let private listing (tableId: string) (metrics: string list) : FactTableListing = {
    TableId = tableId
    Module = "Pricing"
    Metrics = metrics
    Hierarchy = "product"
    Level = "sku"
    PeriodGrain = "Month"
    HistoryMode = "AppendByRun"
    RowCount = None
    LastRefreshedAt = None
    Freshness = "never-refreshed"
    OverdueBySeconds = None
    LatestRunOutcome = None
    LatestRunReason = None
    RunStamp = None
    Description = None
}

let private detail (tableId: string) : FactTableDetail = {
    Listing = listing tableId [ "elasticity" ]
    Columns = [
        {
            Metric = "elasticity"
            Shape = "Scalar"
            Disclosure = "Surfaceable"
            Description = None
        }
    ]
    ProducingOperation = "price-model"
    SchemaVersion = 1
    RefreshCadenceSeconds = 86_400L
    Requirement = "Optional"
    Description = None
    RunDays = []
    AsOfDay = None
}

/// The same table, described: a table description and one column hint.
let private describedDetail (tableId: string) : FactTableDetail =
    let plain = detail tableId

    {
        plain with
            Description = Some "Monthly price response by SKU, from the price-test extract."
            Columns =
                plain.Columns
                |> List.map (fun c -> {
                    c with
                        Description = Some "Own-price elasticity of unit volume."
                })
    }

let private noRuns (tableId: string) : FactRunPage = {
    TableId = tableId
    Runs = []
    Page = 0
    PageSize = FactBrowseApi.DefaultPageSize
    MaxPageSize = FactBrowseApi.MaxPageSize
    TotalRuns = 0
}

let private noCall () : Async<'T> = async { return failwith "not called in this test" }

/// A fake API: the transitions only BUILD commands here, so no member is
/// ever invoked — building one that fails loudly proves it.
let private fakeApi: IFactBrowseApi = {
    ListTables = fun () -> noCall ()
    GetTable = fun _ -> noCall ()
    GetTableAsOf = fun _ -> noCall ()
    ListRuns = fun _ -> noCall ()
    GetRunMovers = fun _ -> noCall ()
    QueryRows = fun _ -> noCall ()
    GetFact = fun _ -> noCall ()
    QuerySeries = fun _ -> noCall ()
    QuerySeriesColumns = fun _ -> noCall ()
    QuerySlice = fun _ -> noCall ()
    QueryCoverage = fun _ -> noCall ()
}

let private step (msg: Msg) (model: Model) = updateWith fakeApi msg model |> fst

/// A remote call as a value, for comparing against the steps an update
/// returns with `=` (a call's own equality: its method and argument).
let private expectCall (methodName: string) (arg: 'a) : Fuaran.MVU.Step<Msg, RemoteEffect<Msg>> =
    Fuaran.MVU.Do(
        RemoteEffect.call methodName (fun (_: 'a) -> noCall ()) arg (fun (_: Result<obj, exn>) ->
            Unchecked.defaultof<Msg>)
    )

/// The follow-up messages a step list asks for.
let private dispatched (steps: Fuaran.MVU.Step<Msg, RemoteEffect<Msg>> list) : Msg list =
    steps
    |> List.choose (function
        | Fuaran.MVU.Then msg -> Some msg
        | Fuaran.MVU.Do _ -> None)

let private noop (_: Msg) = ()

let private emptyRowPage: FactRowPage = {
    TableId = "prices"
    Metric = "elasticity"
    Direction = TopOfRanking
    SubjectPrefix = []
    Page = 0
    PageSize = FactBrowseApi.DefaultPageSize
    MaxPageSize = FactBrowseApi.MaxPageSize
    RankCeiling = 1000
    Rows = []
    WithheldCount = 0
    Withheld = []
    HasMore = false
    ReachedRankCeiling = false
    Population = {
        SubjectCount = 0
        FactCount = 0
        ComparableCount = 0
        NonComparableCount = 0
        PeriodFrom = None
        PeriodTo = None
        FreshCount = 0
        StaleCount = 0
        Methods = []
        Minimum = None
        Maximum = None
        Mean = None
        ValueStatisticsWithheld = false
    }
}

/// A page drawn from one model and then, on the button, from the next: the module re-rendering in place.
[<ReactComponent>]
let private Redraw (first: Model) (next: Model) (page: Model -> ReactElement) =
    let model, setModel = React.useState first

    Html.div [
        Html.button [ prop.id "next-model"; prop.onClick (fun _ -> setModel next) ]
        page model
    ]

/// The markup of `page` once it has been drawn from `first` and redrawn from `next`.
let private redrawn (page: Model -> ReactElement) (first: Model) (next: Model) : string =
    ViewMount.mountAndInteract
        (fun host ->
            let button: obj = host?querySelector ("#next-model")
            button?click ())
        (Redraw first next page)

/// The markup of a page that lowers a tree, refusing the renderer's loading
/// placeholder: a mount that drew it measured the chunk's arrival, not the page.
let private mountTree (element: ReactElement) : string =
    let markup = ViewMount.mount element

    if markup.Contains "animate-pulse rounded bg-gray-100" then
        failwith $"the renderer chunk had not arrived, so the page drew its placeholder: {markup}"

    markup

/// A case over a page that lowers a tree. The renderer loads on demand, so
/// the first mount asks for it and the case's assertions run once it has
/// arrived, which is when a module page draws its tree in the shell too.
let private treeCase (name: string) (body: unit -> unit) : TestItem =
    testCaseDeferred name 3000 (fun () ->
        ViewMount.mount (FactBrowseView.TablePage empty noop) |> ignore
        body)

// ─── Model ───────────────────────────────────────────────────────────

let private modelTests =
    testList "fact browse model" [
        testCase "init asks for the table list and nothing else"
        <| fun _ ->
            let model, _ = initWith fakeApi ()
            Expect.equal model.Tables Loading "the table list loads first"
            Expect.equal model.Rows NotAsked "no row is asked for before a table is chosen"
            Expect.equal model.Runs NotAsked "no run history before a table is chosen"

        testCase "a drill-down request never exceeds the page ceiling"
        <| fun _ ->
            let request = {
                defaultRowQuery "t" "elasticity" with
                    PageSize = 100_000
                    Page = -3
            }

            let model = step (RowsRequested request) empty

            match model.RowQuery with
            | Some q ->
                Expect.equal q.PageSize FactBrowseApi.MaxPageSize "clamped to the contract's ceiling"
                Expect.equal q.Page 0 "a negative page reads as the first"
            | None -> failwith "the request must be recorded"

        testCase "a metric filter that matches one table opens it"
        <| fun _ ->
            let loaded = {
                empty with
                    Tables = Loaded [ listing "a" [ "elasticity" ]; listing "b" [ "margin" ] ]
            }

            let model, cmd = updateWith fakeApi (FilterByMetric "margin") loaded
            Expect.equal (visibleTables model |> List.map _.TableId) [ "b" ] "narrowed to the carrying table"
            Expect.equal (dispatched cmd) [ OpenTable "b" ] "the only match is opened"

        testCase "a metric filter that matches several tables lists them"
        <| fun _ ->
            let loaded = {
                empty with
                    Tables = Loaded [ listing "a" [ "elasticity" ]; listing "b" [ "elasticity"; "margin" ] ]
            }

            let model, cmd = updateWith fakeApi (FilterByMetric "elasticity") loaded
            Expect.equal (visibleTables model |> List.length) 2 "both carry it"
            Expect.equal (dispatched cmd) [] "nothing is opened on the user's behalf"

        testCase "opening a table resets the drill-down, so one page is held at a time"
        <| fun _ ->
            let before = {
                empty with
                    SelectedTable = Some "a"
                    RowQuery = Some(defaultRowQuery "a" "elasticity")
                    Rows = LoadFailed "stale"
            }

            let model = step (OpenTable "b") before
            Expect.equal model.SelectedTable (Some "b") "selected"
            Expect.equal model.Rows NotAsked "the previous table's page is dropped"
            Expect.isNone model.RowQuery "the previous query is dropped"

        testCase "the detail's arrival asks for the first page of the first metric"
        <| fun _ ->
            let model = step (DetailLoaded(Ok(detail "a"))) (step (OpenTable "a") empty)

            match model.RowQuery with
            | Some q ->
                Expect.equal q.Metric "elasticity" "the first declared column"
                Expect.equal q.Direction TopOfRanking "top of the ranking"
                Expect.equal q.Page 0 "first page"
            | None -> failwith "the population summary needs its first page"

        testCase "choosing a day reads the detail and the open drill-down as of it, from the server"
        <| fun _ ->
            let opened = {
                empty with
                    SelectedTable = Some "prices"
                    Detail = Loaded(detail "prices")
                    RowQuery = Some(defaultRowQuery "prices" "elasticity")
                    Rows = Loaded emptyRowPage
            }

            let day = DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc)
            let model, steps = updateWith fakeApi (ChooseDay(Some day)) opened

            Expect.equal model.Day (Some day) "the day is held"
            Expect.equal model.Detail Loading "the detail is read again"
            Expect.equal (model.RowQuery |> Option.bind _.AsOfDay) (Some day) "the drill-down moves to the day"

            Expect.isTrue
                (steps = [
                    expectCall "IFactBrowseApi.GetTableAsOf" ("prices", day)
                    expectCall "IFactBrowseApi.QueryRows" {
                        defaultRowQuery "prices" "elasticity" with
                            AsOfDay = Some day
                    }
                ])
                "two server reads, the slice never asked"

        testCase "clearing the day reads the current run again, and opening another table drops the day"
        <| fun _ ->
            let day = DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc)

            let onDay = {
                empty with
                    SelectedTable = Some "prices"
                    Day = Some day
                    Detail = Loaded(detail "prices")
            }

            let model, steps = updateWith fakeApi (ChooseDay None) onDay
            Expect.isNone model.Day "the current run"
            Expect.isTrue (steps = [ expectCall "IFactBrowseApi.GetTable" "prices" ]) "the current detail"

            Expect.isNone (step (OpenTable "costs") onDay).Day "another table opens on its current run"

        testCase "a subject prefix is typed as a path"
        <| fun _ ->
            Expect.equal (parseSubjectPrefix " region-1 > store-9 ") [ "region-1"; "store-9" ] "split and trimmed"
            Expect.equal (parseSubjectPrefix "") [] "blank is no prefix"
    ]

// ─── Pages ───────────────────────────────────────────────────────────

/// A fact opened by id, asserted on `asOf`, with one later or earlier value
/// beside it in its chain and one more withheld.
let private openedFact (superseded: bool) : FactDetailView =
    let asOf = DateTime(2026, 9, 4, 0, 0, 0, DateTimeKind.Utc)

    let row: FactRowView = {
        Rank = 0
        FactId = "f-opened"
        Subject = "product/acme>a1"
        SubjectPath = [ "acme"; "a1" ]
        Rendering = "10"
        PeriodFrom = DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc)
        PeriodTo = DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc)
        PeriodLabel = Some "2026-09"
        AsOf = asOf
        Freshness = if superseded then "stale" else "fresh"
    }

    let other: FactChainEntry = {
        FactId = "f-other"
        Rendering = "15"
        AsOf = if superseded then asOf.AddDays 1.0 else asOf.AddDays -1.0
        Method = "computed"
        Supersedes = if superseded then Some "f-opened" else None
    }

    {
        Row = row
        Metric = "revenue"
        Disclosure = "internal"
        Method = "computed"
        TableId = Some "prices"
        RunId = Some "run-1"
        ResultRef = None
        InputHashes = []
        TriggerRef = None
        Chain = [ other ]
        ChainWithheldCount = 1
        Superseded = superseded
    }

let private factPanelOf (fact: FactDetailView) : string =
    ViewMount.mount (
        FactBrowseView.RowsPage
            {
                empty with
                    SelectedTable = Some "prices"
                    Detail = Loaded(detail "prices")
                    RowQuery = Some(defaultRowQuery "prices" "elasticity")
                    Rows = Loaded emptyRowPage
                    Fact = Loaded fact
            }
            noop
    )

let private pageTests =
    testList "fact browse pages" [
        treeCase "the tables page states that no table is declared"
        <| fun _ ->
            let markup =
                mountTree (FactBrowseView.tablesView { empty with Tables = Loaded [] } noop)

            Expect.isTrue (markup.Contains "No fact tables are declared") "a considered empty state"

        treeCase "the tables page lists a table that has never run"
        <| fun _ ->
            let markup =
                mountTree (
                    FactBrowseView.tablesView
                        {
                            empty with
                                Tables = Loaded [ listing "prices" [ "elasticity" ] ]
                        }
                        noop
                )

            Expect.isTrue (markup.Contains "prices") "the table is listed"
            Expect.isTrue (markup.Contains "never refreshed") "its standing says so"

        treeCase "the table page renders a table with no runs yet"
        <| fun _ ->
            let model = {
                empty with
                    SelectedTable = Some "prices"
                    Detail = Loaded(detail "prices")
                    Runs = Loaded(noRuns "prices")
                    Rows = NotAsked
            }

            let markup = mountTree (FactBrowseView.TablePage model noop)
            Expect.isTrue (markup.Contains "not been refreshed yet") "the run history's empty state"
            Expect.isTrue (markup.Contains "elasticity") "the declared columns render"

        treeCase "the table page shows a declared description under the title, and each column's beside it"
        <| fun _ ->
            let model = {
                empty with
                    SelectedTable = Some "prices"
                    Detail = Loaded(describedDetail "prices")
                    Runs = Loaded(noRuns "prices")
                    Rows = NotAsked
            }

            let markup = mountTree (FactBrowseView.TablePage model noop)

            Expect.isTrue
                (markup.Contains "Monthly price response by SKU, from the price-test extract.")
                "the table's description renders"

            Expect.isTrue (markup.Contains "Own-price elasticity of unit volume.") "the column's description renders"

            Expect.isTrue
                (markup.Contains "<th" && markup.Contains ">Description<")
                "in the columns table's Description column"

        treeCase "an undescribed table renders no description and no hint"
        <| fun _ ->
            let model = {
                empty with
                    SelectedTable = Some "prices"
                    Detail = Loaded(detail "prices")
                    Runs = Loaded(noRuns "prices")
                    Rows = NotAsked
            }

            let markup = mountTree (FactBrowseView.TablePage model noop)
            Expect.isFalse (markup.Contains "Own-price elasticity") "no column hint"
            Expect.isFalse (markup.Contains "price-test extract") "no table description"

        treeCase "the table page with nothing chosen points at the tables page"
        <| fun _ ->
            let markup = mountTree (FactBrowseView.TablePage empty noop)
            Expect.isTrue (markup.Contains "No table is chosen") "a considered empty state"

        testCase "an empty drill-down page says where bulk extraction lives"
        <| fun _ ->
            let model = {
                empty with
                    SelectedTable = Some "prices"
                    Detail = Loaded(detail "prices")
                    RowQuery = Some(defaultRowQuery "prices" "elasticity")
                    Rows = Loaded emptyRowPage
            }

            let markup = ViewMount.mount (FactBrowseView.RowsPage model noop)
            Expect.isTrue (markup.Contains "reporting path") "bulk extraction is an export, and the page says so"

        testCase "a fact opened below its lineage's head is labelled superseded, and its chain worded so"
        <| fun _ ->
            let markup = factPanelOf (openedFact true)
            Expect.isTrue (markup.Contains "Superseded:") "the opened fact is labelled superseded"
            Expect.isTrue (markup.Contains "supersede it") "the chain says which values supersede it"

            Expect.isTrue
                (markup.Contains "1 other values in its chain are withheld")
                "a withheld step is not called an earlier value"

            Expect.isFalse (markup.Contains "earlier values are") "never worded as if the opened fact were the head"

        testCase "the head of its lineage keeps the earlier-values wording and no superseded label"
        <| fun _ ->
            let markup = factPanelOf (openedFact false)
            Expect.isFalse (markup.Contains "Superseded:") "the head is not labelled superseded"
            Expect.isTrue (markup.Contains "1 earlier values are withheld") "its withheld steps are earlier values"

        treeCase "the run history holds the page it shows while another is read"
        <| fun _ ->
            let shown = {
                empty with
                    SelectedTable = Some "prices"
                    Detail = Loaded(detail "prices")
                    Runs = Loaded(noRuns "prices")
            }

            let markup =
                redrawn (fun m -> FactBrowseView.TablePage m noop) shown { shown with Runs = Loading }

            Expect.isFalse
                (markup.Contains "animate-pulse rounded bg-gray-100")
                "the tree is drawn, not its placeholder"

            Expect.isTrue (markup.Contains "not been refreshed yet") "the page it replaces stays on screen"
            Expect.isTrue (markup.Contains "aria-busy=\"true\"") "marked as on its way out"

        testCase "the drill-down holds the rows it shows while another page is read"
        <| fun _ ->
            let shown = {
                empty with
                    SelectedTable = Some "prices"
                    Detail = Loaded(detail "prices")
                    RowQuery = Some(defaultRowQuery "prices" "elasticity")
                    Rows = Loaded emptyRowPage
            }

            let markup =
                redrawn (fun m -> FactBrowseView.RowsPage m noop) shown { shown with Rows = Loading }

            Expect.isTrue (markup.Contains "reporting path") "the page it replaces stays on screen"
            Expect.isFalse (markup.Contains "Loading…") "the page does not collapse to a loading line"
            Expect.isTrue (markup.Contains "aria-busy=\"true\"") "marked as on its way out"

        testCase "the drill-down holds nothing on its first read, or from another table"
        <| fun _ ->
            let shown = {
                empty with
                    SelectedTable = Some "prices"
                    Detail = Loaded(detail "prices")
                    RowQuery = Some(defaultRowQuery "prices" "elasticity")
                    Rows = Loading
            }

            Expect.isTrue
                ((ViewMount.mount (FactBrowseView.RowsPage shown noop)).Contains "Loading…")
                "nothing has been drawn to hold"

            let other = {
                shown with
                    SelectedTable = Some "costs"
                    RowQuery = Some(defaultRowQuery "costs" "elasticity")
            }

            let markup =
                redrawn
                    (fun m -> FactBrowseView.RowsPage m noop)
                    {
                        shown with
                            Rows = Loaded emptyRowPage
                    }
                    other

            Expect.isTrue (markup.Contains "Loading…") "another table's rows are not this one's"
    ]

// ─── The table select, derived from the tree ─────────────────────────

let private listedTables = [ listing "prices" [ "elasticity" ]; listing "costs" [ "margin" ] ]

let private listingModel = {
    empty with
        Tables = Loaded listedTables
}

let private openedModel = {
    listingModel with
        SelectedTable = Some "prices"
        Detail = Loaded(detail "prices")
        Runs = Loaded(noRuns "prices")
}

/// A listed table carrying a description.
let private described (tableId: string) (description: string) : FactTableListing = {
    listing tableId [ "sales" ] with
        Description = Some description
}

let private firstRunDay = DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc)
let private secondRunDay = DateTime(2026, 9, 3, 0, 0, 0, DateTimeKind.Utc)

/// The opened table with runs on two days.
let private dayModel = {
    openedModel with
        Detail =
            Loaded {
                detail "prices" with
                    RunDays = [ secondRunDay; firstRunDay ]
            }
}

/// The table select's `set` affordance, as the reference derivation reads it
/// off the tree.
let private tableSet (tree: Fuaran.UI.Types.Node<Msg>) =
    Operability.derive None tree
    |> List.tryFind (fun a -> a.Id = "table:set")
    |> Option.defaultWith (fun () -> failwith "the tree has no table select to set")

let private optionValues (tree: Fuaran.UI.Types.Node<Msg>) : string list =
    match (tableSet tree).Slot with
    | Some(Slot.Enumeration options) -> options |> List.map _.Value
    | other -> failwith $"the table select's slot is not the listed tables: {other}"

/// The message an instruction resolves to on `tree`, through the node's own
/// action: `None` when nothing on the tree answers it.
let private resolvedMessage (instruction: string) (tree: Fuaran.UI.Types.Node<Msg>) : Msg option =
    let affordances = Operability.derive None tree

    match Operability.resolve instruction affordances with
    | Outcome.Resolved [ id, value ] ->
        match (affordances |> List.find (fun a -> a.Id = id)).Resolve value with
        | Some(Fuaran.UI.Generated.Action.Dispatch msg) -> Some msg
        | other -> failwith $"'{instruction}' resolved to an action that is not a message: {other}"
    | Outcome.Resolved many -> failwith $"'{instruction}' resolved to several clauses: {many}"
    | Outcome.NotResolved -> None
    | Outcome.Ambiguous ids -> failwith $"'{instruction}' is ambiguous between {ids}"

/// React's own change handler for `element`: the harness installs jsdom after
/// React has loaded, so a real `change` event never reaches `onChange`.
[<Emit("$0[Object.keys($0).find(k => k.startsWith('__reactProps'))].onChange({ target: { value: $1 }, currentTarget: { value: $1 } })")>]
let private invokeChange (element: obj) (value: string) : unit = jsNative

/// Choose `value` in the table select of `page`; the messages it dispatched
/// and the pages the shell was asked to show.
let private choose (value: string) (page: (Msg -> unit) -> ReactElement) : Msg list * string list =
    let seen = ResizeArray<Msg>()
    let shown = ResizeArray<string>()
    let stop = NavigationRequest.subscribe shown.Add

    try
        ViewMount.mountAndInteract
            (fun host ->
                let select: obj = host?querySelector "select"

                if isNull select then
                    failwith $"no select on the page: {host?innerHTML}"

                invokeChange select value)
            (page seen.Add)
        |> ignore
    finally
        stop ()

    List.ofSeq seen, List.ofSeq shown

let private selectTests =
    testList "the table select" [
        testCase "the tables tree names the table select, with one option per listed table"
        <| fun _ ->
            let set = tableSet (FactBrowseView.Trees.tables listingModel)
            Expect.equal set.Node "table" "the select is named"

            Expect.equal
                (optionValues (FactBrowseView.Trees.tables listingModel))
                [ "prices"; "costs" ]
                "the listed tables"

        testCase "a metric filter narrows the options to the tables that carry it"
        <| fun _ ->
            let filtered = {
                listingModel with
                    MetricFilter = Some "margin"
            }

            Expect.equal (optionValues (FactBrowseView.Trees.tables filtered)) [ "costs" ] "only the carrying table"

        testCase "the table page offers the same select over the listed tables"
        <| fun _ ->
            Expect.equal
                (optionValues (FactBrowseView.Trees.table openedModel noop))
                [ "prices"; "costs" ]
                "the detail switches between the listed tables"

        testCase "each declared phrasing opens the named table, on either page"
        <| fun _ ->
            for tree in
                [
                    FactBrowseView.Trees.tables listingModel
                    FactBrowseView.Trees.table openedModel noop
                ] do
                for instruction in
                    [
                        "open costs"
                        "open the costs table"
                        "Show the costs table."
                        "set table to costs"
                        "change table to costs"
                    ] do
                    Expect.equal
                        (resolvedMessage instruction tree)
                        (Some(OpenTable "costs"))
                        $"'{instruction}' sends OpenTable with the canonical id"

        testCase "a paraphrase outside the declared phrasings, or a table not listed, resolves to nothing"
        <| fun _ ->
            let tree = FactBrowseView.Trees.tables listingModel

            for instruction in [ "bring up the costs numbers"; "open the margins table"; "costs" ] do
                Expect.isNone (resolvedMessage instruction tree) $"'{instruction}' falls through"

        testCase "the select reads which table is open, and dispatches nothing for it"
        <| fun _ ->
            let affordances =
                Operability.derive None (FactBrowseView.Trees.table openedModel noop)

            match Operability.resolve "what is table?" affordances with
            | Outcome.Resolved [ id, _ ] ->
                Expect.equal id "table:read" "the read affordance answers"

                Expect.isNone
                    ((affordances |> List.find (fun a -> a.Id = id)).Resolve SlotValue.NoValue)
                    "a read sends no message"
            | other -> failwith $"the read did not resolve: {other}"

        testCase "an instruction using a table's listed description opens it by its canonical id"
        <| fun _ ->
            let tree =
                FactBrowseView.Trees.tables {
                    empty with
                        Tables = Loaded [ described "daily_trade" "Daily sales."; listing "costs" [ "margin" ] ]
                }

            for instruction in
                [
                    "open the daily sales table"
                    "Show the daily sales table."
                    "open daily sales"
                ] do
                Expect.equal
                    (resolvedMessage instruction tree)
                    (Some(OpenTable "daily_trade"))
                    $"'{instruction}' sends OpenTable with the canonical id"

        testCase "a table the listing carries no description for offers no alias"
        <| fun _ ->
            // The listing leaves a description off when the caller may not
            // read it, so the select has nothing to offer for that table.
            let tree =
                FactBrowseView.Trees.tables {
                    empty with
                        Tables = Loaded [ listing "daily_trade" [ "sales" ]; listing "costs" [ "margin" ] ]
                }

            Expect.isNone (resolvedMessage "open the daily sales table" tree) "no alias, so nothing resolves"

        testCase "two tables with the same description resolve to neither"
        <| fun _ ->
            let tree =
                FactBrowseView.Trees.tables {
                    empty with
                        Tables =
                            Loaded [
                                described "daily_trade" "Daily sales"
                                described "daily_retail" "daily sales."
                            ]
                }

            Expect.isNone (resolvedMessage "open the daily sales table" tree) "an alias two tables share names neither"

            Expect.equal
                (resolvedMessage "open daily_retail" tree)
                (Some(OpenTable "daily_retail"))
                "each table still opens by its id"

        testCase "the Table page names the day select, with one option per day the table has a run on"
        <| fun _ ->
            let tree = FactBrowseView.Trees.table dayModel noop

            let set =
                Operability.derive None tree
                |> List.tryFind (fun a -> a.Id = "day:set")
                |> Option.defaultWith (fun () -> failwith "the Table page has no day select")

            match set.Slot with
            | Some(Slot.Enumeration options) ->
                Expect.equal (options |> List.map _.Value) [ "2026-09-03"; "2026-09-01" ] "the run days, newest first"
            | other -> failwith $"the day select's slot is not the run days: {other}"

        testCase
            "choosing a day sends ChooseDay, an unknown day resolves to nothing, and clearing returns to the current run"
        <| fun _ ->
            let tree = FactBrowseView.Trees.table dayModel noop

            for instruction in
                [
                    "set day to 2026-09-01"
                    "as of 2026-09-01"
                    "show the table as of 2026-09-01"
                ] do
                Expect.equal
                    (resolvedMessage instruction tree)
                    (Some(ChooseDay(Some firstRunDay)))
                    $"'{instruction}' chooses the day"

            Expect.isNone (resolvedMessage "set day to 2026-09-02" tree) "a day with no run is not an option"

            Expect.equal
                (resolvedMessage "clear day" tree)
                (Some(ChooseDay None))
                "clearing the day returns to the current run"

        testCase "a table with no run day has no day select"
        <| fun _ ->
            Expect.isFalse
                (Operability.derive None (FactBrowseView.Trees.table openedModel noop)
                 |> List.exists (fun a -> a.Node = "day"))
                "nothing to choose from"

        testCase "with no table listed there is no select to set"
        <| fun _ ->
            let affordances =
                Operability.derive None (FactBrowseView.Trees.tables { empty with Tables = Loaded [] })

            Expect.isFalse (affordances |> List.exists (fun a -> a.Node = "table")) "nothing to choose from"

        treeCase "the lowered listing names the select and lists its options"
        <| fun _ ->
            let markup = mountTree (FactBrowseView.tablesView listingModel noop)
            Expect.isTrue (markup.Contains "<select") "a native select"

            Expect.isTrue
                (markup.Contains "value=\"prices\"" && markup.Contains "value=\"costs\"")
                "an option per table"

            Expect.isTrue (markup.Contains "Fact tables") "the page is named"

        treeCase "choosing a table on the listing opens it and shows its page"
        <| fun _ ->
            let seen, shown =
                choose "costs" (fun dispatch -> FactBrowseView.tablesView listingModel dispatch)

            Expect.equal seen [ OpenTable "costs" ] "the select's change sends OpenTable"
            Expect.equal shown [ FactBrowseLinks.sidebarId FactBrowseLinks.TableRoute ] "and the Table page is shown"

        treeCase "choosing a table on the table page opens it in place"
        <| fun _ ->
            let seen, shown =
                choose "costs" (fun dispatch -> FactBrowseView.TablePage openedModel dispatch)

            Expect.equal seen [ OpenTable "costs" ] "the select's change sends OpenTable"
            Expect.equal shown [] "the page stays where it is"

        treeCase "the listing and the detail pass the Strict floor in every state"
        <| fun _ ->
            let listingStates = [
                empty
                { empty with Tables = Loaded [] }
                listingModel
                {
                    listingModel with
                        MetricFilter = Some "absent"
                }
                {
                    empty with
                        Tables = LoadFailed "refused"
                }
            ]

            for model in listingStates do
                mountTree (FactBrowseView.tablesView model noop)
                |> Accessibility.assertHtml Accessibility.Strict
                |> ignore

            let detailStates = [
                empty
                listingModel
                { openedModel with Detail = Loading }
                openedModel
                {
                    openedModel with
                        Detail = Loaded(describedDetail "prices")
                }
            ]

            for model in detailStates do
                mountTree (FactBrowseView.TablePage model noop)
                |> Accessibility.assertHtml Accessibility.Strict
                |> ignore
    ]

// ─── The knowledge base badge ────────────────────────────────────────

let private coverageDoc: KnowledgeDocument = {
    Id = "coverage-1"
    FileName = "elasticity coverage"
    FileType = "narrative"
    UploadedAt = DateTimeOffset(2026, 9, 1, 9, 0, 0, TimeSpan.Zero)
    UploadedBy = "_facts"
    Status = IngestionStatus.Complete 1
    SizeBytes = 400L
    ChunkCount = 1
    Source =
        KnowledgeSource.FromNarrative {
            ModuleId = FactBrowseLinks.CoverageNarrativeModuleId
            PageRoute = None
            SettingsKey = FactBrowseLinks.CoverageSettingsKeyPrefix + "elasticity"
            SettingsDisplay = []
            GeneratedAt = DateTimeOffset(2026, 9, 1, 9, 0, 0, TimeSpan.Zero)
        }
    ContentHash = None
    Version = 1
    Tags = []
}

let private listConfig: KnowledgeListView.KnowledgeListConfig = {
    EmptyStateText = "nothing here"
    RowAction = None
    InstanceKey = "phase-895-tests"
}

/// The badge's distinguishing class.
[<Literal>]
let private BadgeClass = "bg-teal-50"

let private withModules (ids: string list) (body: unit -> unit) =
    let before = RegisteredModules.snapshot ()

    RegisteredModules.publish (
        ids
        |> List.map (fun id -> {
            RegisteredModules.ModuleEntry.ModuleId = id
            ModuleName = id
            PageRoutes = []
        })
    )

    try
        body ()
    finally
        RegisteredModules.publish before

let private badgeTests =
    testList "knowledge base fact-table badge" [
        testCase "a coverage narrative shows no badge while the browse module is absent"
        <| fun _ ->
            withModules [] (fun () ->
                let markup =
                    ViewMount.mount (KnowledgeListView.KnowledgeListView listConfig [ coverageDoc ])

                Expect.isFalse (markup.Contains BadgeClass) "no link to a page the deployment does not have")

        testCase "a coverage narrative is one item with a fact-table badge once the module is composed"
        <| fun _ ->
            withModules [ FactBrowseLinks.ModuleId ] (fun () ->
                let markup =
                    ViewMount.mount (KnowledgeListView.KnowledgeListView listConfig [ coverageDoc ])

                Expect.isTrue (markup.Contains BadgeClass) "the badge renders"
                Expect.isTrue (markup.Contains "elasticity") "it names the metric it links to")

        testCase "any other document is byte-identical whether or not the module is composed"
        <| fun _ ->
            let plain = {
                coverageDoc with
                    Source = KnowledgeSource.UploadedFile
            }

            let mutable absent = ""
            let mutable present = ""

            withModules [] (fun () ->
                absent <- ViewMount.mount (KnowledgeListView.KnowledgeListView listConfig [ plain ]))

            withModules [ FactBrowseLinks.ModuleId ] (fun () ->
                present <- ViewMount.mount (KnowledgeListView.KnowledgeListView listConfig [ plain ]))

            Expect.isTrue (absent.Length > 0) "the row actually rendered"
            Expect.equal present absent "the companion changes nothing about a document it does not describe"
    ]

// ─── The slice, refined locally under Fable ──────────────────────────
//
// The .NET pack holds the slice's pipelines to the server reads over a real
// store. Here the same pipelines run under Fable over a slice built and
// encoded on this host, against answers worked out by hand: ranks keep a
// withheld head's position, the branch filter is a prefix of members, the
// series keeps a withheld point's place, and a page inside the slice costs
// no server read.

let private september = DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc)
let private october = DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc)

let private sliceCell (brand: string) (sku: string) (value: decimal) (desc: int) (asc: int) (withheld: bool) =
    {
        Metric = "revenue"
        FactId = "f-" + sku
        Subject = sprintf "product/%s>%s" brand sku
        SubjectPath = [ brand; sku ]
        PeriodFrom = september
        PeriodTo = october
        PeriodLabel = Some "2026-09"
        Value = if withheld then None else Some value
        Rendering = if withheld then None else Some(string value)
        AsOf = september.AddDays 3.0
        Freshness = "fresh"
        WithheldPolicy = if withheld then Some "licence-x" else None
        RankDescending = Some desc
        RankAscending = Some asc
    }
    : FactSliceCell

/// Three heads: z1 = 50 (largest), a2 = 20 (withheld), a1 = 10 (smallest).
let private fixtureSlice: FactSlice =
    let encoded =
        FactBrowseSlice.build [ "revenue" ] [
            sliceCell "acme" "a1" 10m 3 1 false
            sliceCell "acme" "a2" 20m 2 2 true
            sliceCell "zeta" "z1" 50m 1 3 false
        ]
        |> Result.bind FactBrowseSlice.encode

    {
        TableId = "t"
        Hierarchy = "product"
        Level = "sku"
        Method = "computed:price-model:v1:t"
        PeriodFrom = FactBrowseApi.AllPeriodsFrom
        PeriodTo = FactBrowseApi.AllPeriodsTo
        SubjectPrefix = []
        Metrics = [
            {
                Metric = "revenue"
                DisplayFormat = ""
                RollUp = ""
            }
        ]
        Table =
            match encoded with
            | Ok text -> text
            | Error e -> failwith e
        RunStamp = Some "t@1:abc"
        CellCount = 3
        MaxCells = FactBrowseApi.MaxSliceCells
        RankCeiling = 1000
        WithheldCount = 1
        Withheld = [ { PolicyRef = "licence-x"; Count = 1 } ]
    }

let private heldFixture () =
    match FactBrowseSlice.hold fixtureSlice with
    | Ok held -> held
    | Error e -> failwith e

let private page (direction: FactRowDirection) (prefix: string list) (index: int) (size: int) =
    let request = {
        defaultRowQuery "t" "revenue" with
            Direction = direction
            SubjectPrefix = prefix
            Page = index
            PageSize = size
    }

    match FactBrowseSlice.rowPage (heldFixture ()) request with
    | Ok p -> p
    | Error e -> failwith e

let private ranks (p: FactRowPage) =
    p.Rows |> List.map (fun r -> r.Rank, r.FactId)

let private sliceTests =
    testList "Phase 1127 — the view slice, refined locally" [
        testCase "a held slice never answers a request read as of a day"
        <| fun _ ->
            let request = {
                defaultRowQuery "t" "revenue" with
                    AsOfDay = Some(DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc))
            }

            Expect.isFalse (FactBrowseSlice.coversRows fixtureSlice request) "a slice holds current heads"
            Expect.isTrue (FactBrowseSlice.coversRows fixtureSlice (defaultRowQuery "t" "revenue")) "the control"

        testCase "a page keeps a withheld head's rank, so no row is promoted"
        <| fun _ ->
            let top = page TopOfRanking [] 0 2
            Expect.equal (ranks top) [ 1, "f-z1" ] "z1 is first; a2's rank 2 is withheld"
            Expect.equal top.WithheldCount 1 "one withheld head on the page"
            Expect.isTrue top.HasMore "a third ranked head lies past the page"
            Expect.equal (ranks (page TopOfRanking [] 1 2)) [ 3, "f-a1" ] "a1 keeps rank 3"
            Expect.equal (ranks (page BottomOfRanking [] 0 3)) [ 1, "f-a1"; 3, "f-z1" ] "the smallest first"

        testCase "the branch filter ranks within the branch"
        <| fun _ ->
            Expect.equal (ranks (page TopOfRanking [ "acme" ] 0 1)) [] "a2 heads the acme branch and is withheld"
            Expect.equal (ranks (page TopOfRanking [ "acme" ] 1 1)) [ 2, "f-a1" ] "a1 is second in its branch"
            Expect.equal (ranks (page TopOfRanking [ "acme"; "a1" ] 0 5)) [ 1, "f-a1" ] "a member path is a branch"
            Expect.equal (ranks (page TopOfRanking [ "acm" ] 0 5)) [] "a prefix is of members, not of text"

        testCase "the summary withholds magnitudes whenever a matched head is withheld"
        <| fun _ ->
            let all = (page TopOfRanking [] 0 5).Population
            Expect.isTrue all.ValueStatisticsWithheld "a2 is in the population"
            Expect.isNone all.Minimum "no minimum"
            Expect.equal (all.SubjectCount, all.FactCount, all.ComparableCount) (3, 3, 3) "counts always ride"
            let zeta = (page TopOfRanking [ "zeta" ] 0 5).Population
            Expect.isFalse zeta.ValueStatisticsWithheld "nothing withheld in zeta"

            Expect.equal
                (zeta.Minimum, zeta.Maximum, zeta.Mean)
                (Some "50", Some "50", Some "50")
                "the magnitudes over one head"

        testCase "the series keeps a withheld point's place, and its cap"
        <| fun _ ->
            let request: FactSeriesQuery = {
                TableId = "t"
                Metric = "revenue"
                SubjectPrefix = []
                SubjectLevel = None
                PeriodFrom = september
                PeriodTo = october
                MaxPoints = FactBrowseApi.MaxSeriesPoints
                View = None
                Grain = None
            }

            match FactBrowseSlice.series (heldFixture ()) request with
            | Error e -> failwith e
            | Ok s ->
                Expect.equal (s.Points |> List.map _.FactId) [ "f-a1"; "f-a2"; "f-z1" ] "subject then period order"
                Expect.equal (s.Points |> List.map _.Value) [ Some 10m; None; Some 50m ] "a gap where withheld"
                Expect.equal (s.Points |> List.map _.Withheld) [ false; true; false ] "marked withheld"
                Expect.equal s.Points.Head.PeriodFrom september "the instant round-trips"

            match FactBrowseSlice.series (heldFixture ()) { request with MaxPoints = 2 } with
            | Ok _ -> failwith "three points over a cap of two must be refused"
            | Error e -> Expect.isTrue (e.Contains "over the cap of 2") "the refusal names the cap"

        testCase "a series over a view is never answered from a table slice"
        <| fun _ ->
            let held = heldFixture ()

            let request: FactSeriesQuery = {
                TableId = "t"
                Metric = "revenue"
                SubjectPrefix = []
                SubjectLevel = None
                PeriodFrom = september
                PeriodTo = october
                MaxPoints = FactBrowseApi.MaxSeriesPoints
                View = None
                Grain = None
            }

            let overView = {
                request with
                    View =
                        Some {
                            ViewId = "trade_net"
                            Arguments = Map.ofList [ "min", FactViewArgument.Integer 0 ]
                        }
            }

            Expect.isTrue (FactBrowseSlice.coversSeries held.Slice request) "the table read is the slice's"
            Expect.isFalse (FactBrowseSlice.coversSeries held.Slice overView) "the view read is not"

            match FactBrowseSlice.series held overView with
            | Ok _ -> failwith "a slice must not answer a view-sourced series"
            | Error e -> Expect.isTrue (e.Contains "view 'trade_net'") "the refusal names the view"

        testCase "a derived figure renders as .NET renders it"
        <| fun _ ->
            Expect.equal (FactBrowseSlice.renderDerived "N2" 1234.5m) "1,234.50" "N2"
            Expect.equal (FactBrowseSlice.renderDerived "N0" -1234.5m) "-1,235" "N0, half away from zero"
            Expect.equal (FactBrowseSlice.renderDerived "F1" 2.25m) "2.3" "F1"
            Expect.equal (FactBrowseSlice.renderDerived "P1" 0.1234m) "12.3 %" "P1"
            Expect.equal (FactBrowseSlice.renderDerived "" 3.5m) "3.5" "verbatim"
            Expect.equal (FactBrowseSlice.renderDerived "C0" 71760m) "71,760" "C0, no unit: no symbol"
            Expect.equal (FactBrowseSlice.renderDerived "C2" 71760.5m) "71,760.50" "C2, no unit: no symbol"
            Expect.equal (FactBrowseSlice.renderDerived "C" 71760m) "71,760.00" "C, no unit: no symbol"
            Expect.equal (FactBrowseSlice.renderDerived "c2" 71760m) "71,760.00" "c2, no unit: no symbol"
            Expect.equal (FactBrowseSlice.renderDerived "C 2" 71760m) "71760" "C 2 is custom: verbatim"
            Expect.equal (FactBrowseSlice.renderDerived "C+2" 71760m) "71760" "C+2 is custom: verbatim"
            Expect.equal (FactBrowseSlice.renderDerived "CHF #,##0" 71760m) "71760" "a custom format: verbatim"

        testCase "inside the slice a page, a metric or a prefix costs no server read"
        <| fun _ ->
            let query = defaultRowQuery "t" "revenue"

            let waiting = {
                empty with
                    SelectedTable = Some "t"
                    RowQuery = Some query
                    Rows = Loading
                    Slice = Loading
            }

            let held, cmd = updateWith fakeApi (SliceLoaded("t", Ok fixtureSlice)) waiting
            Expect.isTrue (List.isEmpty cmd) "the waiting page is answered from the slice"

            match held.Rows with
            | Loaded p -> Expect.equal (ranks p) [ 1, "f-z1"; 3, "f-a1" ] "the first page, a2's rank 2 withheld"
            | other -> failwithf "expected a page, got %A" other

            let paged, cmd =
                updateWith
                    fakeApi
                    (RowsRequested {
                        query with
                            SubjectPrefix = [ "acme" ]
                            Page = 1
                            PageSize = 1
                    })
                    held

            Expect.isTrue (List.isEmpty cmd) "a branch page is local"

            match paged.Rows with
            | Loaded p -> Expect.equal (ranks p) [ 2, "f-a1" ] "ranked within the branch"
            | other -> failwithf "expected a page, got %A" other

        testCase "a moved run stamp, or the run notification, drops the slice"
        <| fun _ ->
            let held, _ =
                updateWith fakeApi (SliceLoaded("t", Ok fixtureSlice)) {
                    empty with
                        SelectedTable = Some "t"
                        RowQuery = Some(defaultRowQuery "t" "revenue")
                        Slice = Loading
                }

            let unchanged, _ =
                updateWith
                    fakeApi
                    (DetailLoaded(
                        Ok {
                            detail "t" with
                                Listing = {
                                    listing "t" [ "revenue" ] with
                                        RunStamp = Some "t@1:abc"
                                }
                        }
                    ))
                    held

            match unchanged.Slice with
            | Loaded _ -> ()
            | other -> failwithf "the same stamp keeps the slice, got %A" other

            let moved, cmd =
                updateWith
                    fakeApi
                    (DetailLoaded(
                        Ok {
                            detail "t" with
                                Listing = {
                                    listing "t" [ "revenue" ] with
                                        RunStamp = Some "t@2:def"
                                }
                        }
                    ))
                    held

            Expect.equal moved.Slice Loading "a new stamp reads the slice again"
            Expect.isFalse (List.isEmpty cmd) "and asks for it"

            let notified, _ =
                updateWith
                    fakeApi
                    (RunCommitted {
                        TableId = "t"
                        RunId = "r2"
                        RowCount = 3
                        New = 0
                        Changed = 1
                        Unchanged = 2
                        Removed = 0
                    })
                    held

            Expect.equal notified.Slice Loading "the run's notification drops the slice too"

        testCase "a slice at the cap decodes, prepares and pages in the browser's runtime"
        <| fun _ ->
            let n = FactBrowseApi.MaxSliceCells

            let encoded =
                FactBrowseSlice.build [ "revenue" ] [
                    for i in 0 .. n - 1 do
                        sliceCell (sprintf "b%02d" (i % 20)) (sprintf "s%05d" i) (decimal i) (n - i) (i + 1) false
                ]
                |> Result.bind FactBrowseSlice.encode

            let text =
                match encoded with
                | Ok t -> t
                | Error e -> failwith e

            let started = DateTime.UtcNow

            let held =
                match
                    FactBrowseSlice.hold {
                        fixtureSlice with
                            Table = text
                            CellCount = n
                    }
                with
                | Ok h -> h
                | Error e -> failwith e

            let prepared = DateTime.UtcNow
            let prepareMs = (prepared - started).TotalMilliseconds

            let first =
                match FactBrowseSlice.rowPage held (defaultRowQuery "t" "revenue") with
                | Ok p -> p
                | Error e -> failwith e

            let pageMs = (DateTime.UtcNow - prepared).TotalMilliseconds

            printfn
                "Phase 1127 slice at the cap under Fable (%d cells, %d encoded chars): decode+prepare %.0f ms, one local page %.0f ms"
                n
                text.Length
                prepareMs
                pageMs

            Expect.equal (List.length first.Rows) FactBrowseApi.DefaultPageSize "a full first page"
            Expect.equal first.Rows.Head.FactId (sprintf "f-s%05d" (n - 1)) "the largest first"

        testCase "a refused slice sends the drill-down to the server's pages"
        <| fun _ ->
            let model, cmd =
                updateWith fakeApi (SliceLoaded("t", Error "The slice would hold 60000 cells, over the cap")) {
                    empty with
                        SelectedTable = Some "t"
                        RowQuery = Some(defaultRowQuery "t" "revenue")
                        Slice = Loading
                }

            Expect.equal model.Rows Loading "the page is read from the server"
            Expect.isFalse (List.isEmpty cmd) "one QueryRows read"

            match model.Slice with
            | LoadFailed _ -> ()
            | other -> failwithf "the refusal is held, got %A" other
    ]

/// Every fact browse client case.
let tests =
    testList "Phase 895 — fact browse client" [ modelTests; pageTests; selectTests; badgeTests; sliceTests ]