// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Facts.Client.FactBrowseModel

// ─── Fact browse — state and transitions ─────────────────────────────
//
// The Elmish half of the fact browse companion. Three pages share this
// model — Tables, Table detail, Drill-down — and it holds what the server
// handed it: the table list (tens of rows), one page of one table's runs,
// one run's movers at a time, one opened fact, and the open table's VIEW
// SLICE.
//
// **The drill-down reads once and refines locally**, rather than making
// every change a server read. Opening a table's
// drill-down reads its slice — every head of every metric over every
// period, gated, as one columnar table — once, and holds it prepared.
// Every change of page, metric, direction or subject prefix inside it is
// a `Transform` pipeline over the held slice (`FactBrowseSlice.rowPage`),
// not a server read. The slice is read again only when the view leaves it
// (another table) or its run stamp moves: the table's listing carries the
// current stamp, so a refreshed detail or table list that names a
// different one drops the slice, and so does the per-run notification
// for the table. A day chosen on the Table page reads the detail and the
// drill-down as of that day from the server, since a slice holds only the
// current heads; clearing it returns to the slice. The bound is the contract's: a table whose slice would
// exceed `FactBrowseApi.MaxSliceCells` is refused before the gate, and the
// drill-down then reads page by page from the server exactly as before —
// so a table too large to hold is never held. `GetFact` (one fact's
// provenance chain) and `GetRunMovers` (one run's movers and the facts
// they replaced) stay server reads: neither answer is in a slice of
// current heads.
//
// `updateWith` takes the API record as a parameter so the transitions are
// testable against a fake, and returns the remote calls as effect values
// (`RemoteEffect`); `updateWith` runs them on the loop and `update` binds
// the real proxy.

open System
open Fuaran.MVU
open ToolUp.Platform
open ToolUp.Facts

/// One server read's state.
type Load<'T> =
    /// Not requested yet.
    | NotAsked
    /// In flight.
    | Loading
    /// Answered.
    | Loaded of 'T
    /// Refused or failed — the server's own sentence.
    | LoadFailed of string

/// The browse state.
type Model = {
    /// The declared tables.
    Tables: Load<FactTableListing list>
    /// A metric the table list is narrowed to (opened from a coverage
    /// narrative's badge). `None` lists every table.
    MetricFilter: string option
    /// The table the detail and drill-down pages read.
    SelectedTable: string option
    /// The selected table's declaration and standing.
    Detail: Load<FactTableDetail>
    /// The UTC day the selected table is read as of. `None` reads its
    /// current run.
    Day: DateTime option
    /// The page of the selected table's run history.
    Runs: Load<FactRunPage>
    /// The run whose movers are open, and their state.
    Movers: (string * Load<FactRunMovers>) option
    /// The last drill-down request.
    RowQuery: FactRowQuery option
    /// The drill-down page.
    Rows: Load<FactRowPage>
    /// The opened fact.
    Fact: Load<FactDetailView>
    /// The selected table's view slice, prepared. `LoadFailed`
    /// (a slice over the cap, say) sends the drill-down to the server's
    /// page reads until the table is opened again.
    Slice: Load<FactBrowseSlice.Held>
}

/// Browse messages.
type Msg =
    /// Reload the table list (and the selected table's standing).
    | RefreshTables
    /// The table list arrived.
    | TablesLoaded of Result<FactTableListing list, string>
    /// Narrow the table list to the tables carrying a metric; when exactly
    /// one does, it is also selected.
    | FilterByMetric of metric: string
    /// Drop the metric filter.
    | ClearMetricFilter
    /// Select a table: load its detail, its first page of runs, and the
    /// first drill-down page of its first metric.
    | OpenTable of tableId: string
    /// The selected table's detail arrived.
    | DetailLoaded of Result<FactTableDetail, string>
    /// Read the selected table as of a UTC day it has a run on, or (with
    /// `None`) as of its current run again.
    | ChooseDay of day: DateTime option
    /// Ask for a page of the selected table's runs.
    | RunsPageRequested of page: int
    /// A page of runs arrived.
    | RunsLoaded of Result<FactRunPage, string>
    /// Open (or close, when already open) one run's movers.
    | ToggleMovers of runId: string
    /// One run's movers arrived.
    | MoversLoaded of runId: string * Result<FactRunMovers, string>
    /// Ask for a drill-down page.
    | RowsRequested of FactRowQuery
    /// A drill-down page arrived.
    | RowsLoaded of Result<FactRowPage, string>
    /// Open one fact and its provenance.
    | OpenFact of factId: string
    /// The opened fact arrived.
    | FactLoaded of Result<FactDetailView, string>
    /// Close the opened fact.
    | CloseFact
    /// A run committed in this scope — the per-run notification.
    | RunCommitted of FactTableRunNotice
    /// A table's view slice arrived.
    | SliceLoaded of tableId: string * Result<FactSlice, string>

/// The empty state: nothing loaded yet.
let empty: Model = {
    Tables = NotAsked
    MetricFilter = None
    SelectedTable = None
    Detail = NotAsked
    Day = None
    Runs = NotAsked
    Movers = None
    RowQuery = None
    Rows = NotAsked
    Fact = NotAsked
    Slice = NotAsked
}

/// The drill-down request a freshly selected table opens with: its first
/// metric, top of the ranking, no prefix, first page.
let defaultRowQuery (tableId: string) (metric: string) : FactRowQuery = {
    TableId = tableId
    Metric = metric
    Direction = TopOfRanking
    SubjectPrefix = []
    Page = 0
    PageSize = FactBrowseApi.DefaultPageSize
    AsOfDay = None
}

/// The tables the list page shows under the model's metric filter.
let visibleTables (model: Model) : FactTableListing list =
    match model.Tables with
    | Loaded tables ->
        match model.MetricFilter with
        | None -> tables
        | Some metric -> tables |> List.filter (fun t -> List.contains metric t.Metrics)
    | _ -> []

/// A subject prefix as a user types it (`member>member`), split into
/// member ids. Blank segments are dropped.
let parseSubjectPrefix (text: string) : string list =
    if isNull text then
        []
    else
        text.Split '>'
        |> Array.map _.Trim()
        |> Array.filter (fun s -> s <> "")
        |> List.ofArray

let private settle (result: Result<'T, string>) : Load<'T> =
    match result with
    | Ok value -> Loaded value
    | Error message -> LoadFailed message

/// One step's remote calls and follow-ups.
type private Steps = Step<Msg, RemoteEffect<Msg>> list

let private loadTables (api: IFactBrowseApi) : Steps = [
    Do(RemoteEffect.call "IFactBrowseApi.ListTables" api.ListTables () (RemoteEffect.flatten >> TablesLoaded))
]

let private loadRuns (api: IFactBrowseApi) (tableId: string) (page: int) : Steps = [
    Do(
        RemoteEffect.call
            "IFactBrowseApi.ListRuns"
            api.ListRuns
            (tableId, page, FactBrowseApi.DefaultPageSize)
            (RemoteEffect.flatten >> RunsLoaded)
    )
]

let private loadRows (api: IFactBrowseApi) (query: FactRowQuery) : Steps = [
    Do(RemoteEffect.call "IFactBrowseApi.QueryRows" api.QueryRows query (RemoteEffect.flatten >> RowsLoaded))
]

let private loadDetail (api: IFactBrowseApi) (tableId: string) : Steps = [
    Do(RemoteEffect.call "IFactBrowseApi.GetTable" api.GetTable tableId (RemoteEffect.flatten >> DetailLoaded))
]

let private loadDetailAsOf (api: IFactBrowseApi) (tableId: string) (day: DateTime) : Steps = [
    Do(
        RemoteEffect.call
            "IFactBrowseApi.GetTableAsOf"
            api.GetTableAsOf
            (tableId, day)
            (RemoteEffect.flatten >> DetailLoaded)
    )
]

/// The detail read for the model's selected day.
let private loadDetailFor (api: IFactBrowseApi) (model: Model) (tableId: string) : Steps =
    match model.Day with
    | Some day -> loadDetailAsOf api tableId day
    | None -> loadDetail api tableId

/// The slice a table's drill-down reads: every metric over
/// every period across the whole table, so every drill-down request on the
/// table is answered inside it.
let sliceQueryFor (tableId: string) : FactSliceQuery = {
    TableId = tableId
    PeriodFrom = FactBrowseApi.AllPeriodsFrom
    PeriodTo = FactBrowseApi.AllPeriodsTo
    SubjectPrefix = []
    Metrics = []
}

let private loadSlice (api: IFactBrowseApi) (tableId: string) : Steps = [
    Do(
        RemoteEffect.call "IFactBrowseApi.QuerySlice" api.QuerySlice (sliceQueryFor tableId) (fun reply ->
            SliceLoaded(tableId, RemoteEffect.flatten reply))
    )
]

/// Answer a drill-down request: locally when the held slice covers it;
/// after the slice when one is in flight; by reading the slice first when
/// none is held; and from the server page by page when the table's slice
/// was refused (over the cap, say).
let private requestRows (api: IFactBrowseApi) (model: Model) (query: FactRowQuery) : Model * Steps =
    let model = { model with RowQuery = Some query }

    match model.Slice with
    | _ when query.AsOfDay.IsSome -> { model with Rows = Loading }, loadRows api query
    | Loaded held when FactBrowseSlice.coversRows held.Slice query ->
        {
            model with
                Rows = settle (FactBrowseSlice.rowPage held query)
        },
        []
    | Loading -> { model with Rows = Loading }, []
    | LoadFailed _ -> { model with Rows = Loading }, loadRows api query
    | NotAsked
    | Loaded _ ->
        {
            model with
                Rows = Loading
                Slice = Loading
        },
        loadSlice api query.TableId

/// Drop the held slice when the table's listing names a run stamp other
/// than the slice's — a run landed since the slice was read — and read the
/// open drill-down again through a fresh slice.
let private dropStaleSlice (api: IFactBrowseApi) (listing: FactTableListing) (model: Model) : Model * Steps =
    match model.Slice with
    | Loaded held when held.Slice.TableId = listing.TableId && held.Slice.RunStamp <> listing.RunStamp ->
        let model = { model with Slice = NotAsked }

        match model.RowQuery with
        | Some query -> requestRows api model query
        | None -> model, []
    | _ -> model, []

/// Initial state: load the table list.
let initWith (api: IFactBrowseApi) () : Model * Step<Msg, RemoteEffect<Msg>> list =
    { empty with Tables = Loading }, loadTables api

/// The transitions, over an explicit API, with their remote calls as
/// values.
let updateWith (api: IFactBrowseApi) (msg: Msg) (model: Model) : Model * Step<Msg, RemoteEffect<Msg>> list =
    match msg with
    | RefreshTables ->
        let reloadSelected =
            match model.SelectedTable with
            | Some tableId -> [ loadDetailFor api model tableId; loadRuns api tableId 0 ]
            | None -> []

        { model with Tables = Loading }, loadTables api @ List.concat reloadSelected

    | TablesLoaded result ->
        let model = { model with Tables = settle result }

        // The selected table's listing carries its current run stamp.
        let model, refresh =
            match result, model.SelectedTable with
            | Ok tables, Some tableId ->
                match tables |> List.tryFind (fun t -> t.TableId = tableId) with
                | Some row -> dropStaleSlice api row model
                | None -> model, []
            | _ -> model, []

        // A metric filter that narrows to exactly one table selects it.
        match model.MetricFilter, visibleTables model with
        | Some _, [ only ] when model.SelectedTable <> Some only.TableId ->
            model, refresh @ [ Then(OpenTable only.TableId) ]
        | _ -> model, refresh

    | FilterByMetric metric ->
        let model = {
            model with
                MetricFilter = Some metric
        }

        match model.Tables with
        | Loaded _ ->
            match visibleTables model with
            | [ only ] -> model, [ Then(OpenTable only.TableId) ]
            | _ -> model, []
        | Loading -> model, []
        | NotAsked
        | LoadFailed _ -> { model with Tables = Loading }, loadTables api

    | ClearMetricFilter -> { model with MetricFilter = None }, []

    | OpenTable tableId ->
        {
            model with
                SelectedTable = Some tableId
                Detail = Loading
                // A day is the selected table's: another table opens on its
                // current run.
                Day = None
                Runs = Loading
                Movers = None
                RowQuery = None
                Rows = NotAsked
                // A slice is the selected table's: another table's is
                // dropped, and a refused one is asked for again.
                Slice =
                    match model.Slice with
                    | Loaded held when held.Slice.TableId = tableId -> model.Slice
                    | _ -> NotAsked
        },
        loadDetail api tableId @ loadRuns api tableId 0

    | ChooseDay day ->
        match model.SelectedTable with
        | Some tableId when model.Day <> day ->
            let model = {
                model with
                    Day = day
                    Detail = Loading
                    Movers = None
            }

            // The open drill-down moves to the day; the detail's arrival asks
            // for the first page when none is open.
            match model.RowQuery with
            | Some query ->
                let model, rows = requestRows api model { query with AsOfDay = day; Page = 0 }
                model, loadDetailFor api model tableId @ rows
            | None -> model, loadDetailFor api model tableId
        | _ -> model, []

    | DetailLoaded result ->
        let model = { model with Detail = settle result }

        let model, refresh =
            match result with
            // An as-of detail names a past run's stamp, which says nothing
            // about the held slice of current heads.
            | Ok detail when detail.AsOfDay.IsNone -> dropStaleSlice api detail.Listing model
            | _ -> model, []

        match result, model.RowQuery with
        // The detail names the table's metrics, so the drill-down's first
        // page (and with it the population summary) can be asked for now —
        // unless a fact opened the table and already asked for its row.
        | Ok detail, None when model.SelectedTable = Some detail.Listing.TableId ->
            match detail.Listing.Metrics with
            | metric :: _ ->
                let model, cmd =
                    requestRows api model {
                        defaultRowQuery detail.Listing.TableId metric with
                            AsOfDay = model.Day
                    }

                model, refresh @ cmd
            | [] -> model, refresh
        | _ -> model, refresh

    | RunsPageRequested page ->
        match model.SelectedTable with
        | Some tableId ->
            {
                model with
                    Runs = Loading
                    Movers = None
            },
            loadRuns api tableId page
        | None -> model, []

    | RunsLoaded result -> { model with Runs = settle result }, []

    | ToggleMovers runId ->
        match model.Movers, model.SelectedTable with
        | Some(openRun, _), _ when openRun = runId -> { model with Movers = None }, []
        | _, Some tableId ->
            {
                model with
                    Movers = Some(runId, Loading)
            },
            [
                Do(
                    RemoteEffect.call "IFactBrowseApi.GetRunMovers" api.GetRunMovers (tableId, runId) (fun reply ->
                        MoversLoaded(runId, RemoteEffect.flatten reply))
                )
            ]
        | _, None -> model, []

    | MoversLoaded(runId, result) ->
        match model.Movers with
        // A late answer for a run the user has since closed is dropped.
        | Some(openRun, _) when openRun = runId ->
            {
                model with
                    Movers = Some(runId, settle result)
            },
            []
        | _ -> model, []

    | RowsRequested query ->
        let query = {
            query with
                Page = FactBrowseApi.clampPage query.Page
                PageSize = FactBrowseApi.clampPageSize query.PageSize
        }

        requestRows api model query

    | RowsLoaded result -> { model with Rows = settle result }, []

    | SliceLoaded(tableId, result) ->
        // A late answer for a table the user has since left is dropped.
        if model.SelectedTable <> Some tableId then
            model, []
        else
            let held = result |> Result.bind FactBrowseSlice.hold
            let model = { model with Slice = settle held }

            // The waiting request is answered locally when the slice covers
            // it, and by the server otherwise — never by asking again.
            match model.RowQuery, model.Slice with
            | Some query, Loaded slice when FactBrowseSlice.coversRows slice.Slice query -> requestRows api model query
            | Some query, _ -> { model with Rows = Loading }, loadRows api query
            | None, _ -> model, []

    | OpenFact factId ->
        { model with Fact = Loading },
        [
            Do(RemoteEffect.call "IFactBrowseApi.GetFact" api.GetFact factId (RemoteEffect.flatten >> FactLoaded))
        ]

    | FactLoaded result ->
        let model = { model with Fact = settle result }

        match result with
        // A fact a declared table wrote opens its table, and the
        // drill-down narrows to its subject so its row is on the page.
        | Ok fact ->
            match fact.TableId with
            | Some tableId ->
                let query = {
                    defaultRowQuery tableId fact.Metric with
                        SubjectPrefix = fact.Row.SubjectPath
                }

                // A fact opens on the current run, so a table read as of a
                // day is read again.
                let reloadTable =
                    if model.SelectedTable = Some tableId && model.Day.IsNone then
                        []
                    else
                        [ loadDetail api tableId; loadRuns api tableId 0 ]

                let model, rows =
                    requestRows
                        api
                        {
                            model with
                                SelectedTable = Some tableId
                                Day = None
                                Detail = (if reloadTable.IsEmpty then model.Detail else Loading)
                                Runs = (if reloadTable.IsEmpty then model.Runs else Loading)
                                Movers = (if reloadTable.IsEmpty then model.Movers else None)
                                Slice = (if reloadTable.IsEmpty then model.Slice else NotAsked)
                        }
                        query

                model, rows @ List.concat reloadTable
            | None -> model, []
        | Error _ -> model, []

    | CloseFact -> { model with Fact = NotAsked }, []

    | RunCommitted notice ->
        // One notification per run: refresh the list's standing, and the
        // open table's runs when the run was its own. The run moved the
        // table's stamp, so its slice is dropped and the open drill-down is
        // read again through a fresh one.
        if model.SelectedTable = Some notice.TableId then
            let model, rows =
                match model.RowQuery with
                | Some query -> requestRows api { model with Slice = NotAsked } query
                | None -> { model with Slice = NotAsked }, []

            model,
            List.concat [
                loadTables api
                loadDetailFor api model notice.TableId
                loadRuns api notice.TableId 0
                rows
            ]
        else
            model, loadTables api

// ─── The proxy ───────────────────────────────────────────────────────

// Header freshness is the CsrfClient request-guard's job — see
// `UserSession.withRequestHeaders`.
let private factBrowseApi: IFactBrowseApi =
    Api.makeProxy<IFactBrowseApi> (
        routeBuilder = FactBrowseApi.routeBuilder,
        customOptions = UserSession.withRequestHeaders
    )

/// Initial state over the real proxy.
let init () : Model * Step<Msg, RemoteEffect<Msg>> list = initWith factBrowseApi ()

/// The transitions over the real proxy.
let update (msg: Msg) (model: Model) : Model * Step<Msg, RemoteEffect<Msg>> list = updateWith factBrowseApi msg model