// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.InProcess.ViewSourcedPresentationTests

// ─── A presentation request names a view ─────────────────────────────
//
// What this pack pins:
//
//   1. **A page saved from a conversation re-resolves to the same cells**:
//      the request `render_chart` drew over a view, resolved again by the
//      page request resolver, draws the rows the conversation drew; a view
//      column withheld from the reader marks every point withheld.
//   2. **The read-set covers a view's reads**: a page drawing a view is
//      refused when the deployment does not declare a table the view reads,
//      and a view the deployment does not register is refused by name.
//   3. **A Strict turn citing `view:`**: the references `render_chart` and
//      `render_table` return are re-read for the turn's principal, so the
//      figure is admitted while the reader may see it and withheld once
//      they may not.
//   4. **A grounded narrative over a view** cites each cell by the reference
//      the view mints, and `draw` refuses a view request by name.

open System
open Expecto
open Fuaran.Core
open ToolUp.Platform
open ToolUp.Platform.AI
open ToolUp.Platform.Grounding
open ToolUp.Platform.Narrative
open ToolUp.AI
open ToolUp.AI.AnswerVerifier
open ToolUp.Facts
open ToolUp.Facts.Presentation
open ToolUp.Platform.Infra
open ToolUp.Platform.Compose

module Rf = ToolUp.Platform.Tests.InProcess.FactRenderToolTests.RenderFixtures

// ─── Fixtures ───────────────────────────────────────────────────────

let private run (a: Async<'T>) : 'T = Async.RunSynchronously a

/// The fixture world, its series read through the registered views.
let private viewWorld () : Rf.World * RegisteredView list =
    let w = Rf.world ()
    let views = NarrativeViewCitationTests.registered ()

    let deps = {
        w.Deps with
            Views = Some(ViewRegistry.seriesReader views)
    }

    { w with Deps = deps }, views

/// A trend of `column` of view `view` per site over the three seeded days.
let private viewRequest (kind: PresentationKind) (view: string) (column: string) : PresentationRequest = {
    Rf.trendRequest with
        Kind = kind
        Metrics = [ column ]
        Title = Some "Revenue through a view"
        View =
            Some {
                ViewId = view
                Arguments = Map [ "min", FactViewArgument.Integer 0 ]
            }
}

let private answers (w: Rf.World) (request: PresentationRequest) : SeriesAnswer list =
    PresentationRequest.toQueries FactBrowseApi.MaxSeriesPoints request
    |> List.map (fun q ->
        match FactBrowseHandler.querySeries w.Deps w.Scope "u" q |> run with
        | Ok s -> SeriesAnswer.Answered s
        | Error e -> SeriesAnswer.Refused(q.Metric, e))

let private resolverOf (w: Rf.World) : PageRequestResolver =
    let session = run ((PageResolutionCache None).Session(w.Scope, "u"))
    PageRequestResolver.create session (fun () -> async.Return "viewer") w.Deps w.Scope "u"

let private silentLogger =
    { new ILogger with
        member _.Debug _ = ()
        member _.Info _ = ()
        member _.Warn _ = ()
        member _.Error(_, _) = ()
    }

let private strict =
    Some {
        Mode = AnswerGateStrict
        Verifier = NumericFidelityVerifier()
    }

/// The answer the Strict gate leaves of `answer`, its turn the references
/// `tool`'s result named, resolved for the turn's principal.
let private strictAnswer
    (w: Rf.World)
    (views: RegisteredView list)
    (toolText: string)
    (answer: string)
    : string * ScopedReference list =
    let references = toolResultReferences toolText

    let resolved =
        resolveReferencesIn
            [ ViewRegistry.citations views w.Deps :> ICitableReferenceKind ]
            w.Scope.ScopeId
            w.Scope
            "u"
            references
        |> run

    let turn = {
        AnswerTurn.ofFacts [] with
            References = resolved
    }

    let text, _ =
        runVerificationStageForTurn
            strict
            None
            turn
            answer
            None
            None
            AnswerAuditJoin.none
            w.Scope.ScopeId
            (Guid.NewGuid())
            (Guid.NewGuid())
            "prov"
            "model"
            silentLogger
        |> run

    text, resolved

/// Every revenue fact id of the trade table: the facts the view reads.
let private revenueFacts (w: Rf.World) : string list =
    match
        FactBrowseHandler.querySeries w.Deps w.Scope "u" {
            TableId = Rf.trade.Id
            Metric = "revenue"
            SubjectPrefix = []
            SubjectLevel = None
            PeriodFrom = Rf.day1
            PeriodTo = Rf.day1.AddDays 3.0
            MaxPoints = FactBrowseApi.MaxSeriesPoints
            View = None
            Grain = None
        }
        |> run
    with
    | Ok series -> series.Points |> List.map _.FactId
    | Error e -> failtestf "the revenue series: %s" e

// ─── 1. A saved page re-resolves ──────────────────────────────────

let private resolverTests =
    testList "a page saved from a conversation re-resolves through the view" [
        test "the request render_chart drew resolves to the cells the conversation drew" {
            let w, _ = viewWorld ()
            let request = viewRequest PresentationKind.Trend "trade_revenue" "revenue"
            let drawn = Rf.answer RenderTool.Chart w (PresentationRequest.toJson request)
            let node, provenance = Rf.blockOf drawn

            // The page stores the request the conversation's block names.
            let stored =
                match PresentationRequest.ofJson provenance.Request with
                | Ok r -> r
                | Error e -> failtestf "the stored request: %s" (PresentationRequestError.describe e)

            Expect.equal stored.View request.View "the stored request names the view"

            let resolution =
                match (resolverOf w).ResolvePresentation stored |> run with
                | Ok r -> r
                | Error e -> failtestf "the page refused: %s" (PageRefusal.describe e)

            let read = answers w stored

            match Presentation.data stored read, Presentation.build<unit> stored read with
            | Ok { Table = Some table }, Ok block ->
                Expect.equal (PageResolution.table resolution) (Ok table) "the page's rows are the view's"
                Expect.equal (Fuaran.UI.Generated.encodeNode block.Node) node "and the conversation drew them"
                Expect.equal resolution.Rows 3 "a row per day"
            | other -> failtestf "the view drew nothing: %A" other

            Expect.isEmpty resolution.FactIds "a view's point has no fact id of its own"
        }

        test "a view column withheld from the reader withholds every point" {
            let w, _ = viewWorld ()

            match
                (resolverOf w).ResolvePresentation(viewRequest PresentationKind.Trend "trade_net" "net")
                |> run
            with
            | Error(PageRefusal.Withheld(count, withheld)) ->
                Expect.equal count 6 "every point of the three days and two sites"
                Expect.equal (withheld |> List.sumBy _.Count) 6 "each one withheld"
            | other -> failtestf "expected every point withheld, got %A" other
        }

        test "the block carries the view's identity, and no fact to open" {
            let w, _ = viewWorld ()
            let request = viewRequest PresentationKind.Trend "trade_revenue" "revenue"

            match Presentation.build<unit> request (answers w request) with
            | Ok block ->
                let identity = Presentation.viewOf block.Node
                Expect.equal (identity |> Option.map _.ViewId) (Some "trade_revenue") "the view's id"
                Expect.isTrue (identity |> Option.exists (fun i -> i.PipelineHash <> "" && i.ModelHash <> "")) "hashes"
                Expect.isEmpty block.Provenance.FactIds "no empty fact id is listed"
            | Error defect -> failtestf "the builder refused: %s" (PresentationDefect.describe defect)
        }
    ]

// ─── 2. The read-set ───────────────────────────────────────────────

/// The world's deployment, declaring the trade table alone.
let private tradeOnly (w: Rf.World) : FactBrowseHandler.FactBrowseDeps = {
    w.Deps with
        Tables =
            FactTableRegistry.build [
                {
                    FactTableRegistration.Module = "trade"
                    Definition = Rf.trade
                }
            ] [ BindAllFactTables DefaultFactTableWriter.Destination ]
}

let private readSetOf (deps: FactBrowseHandler.FactBrowseDeps) (request: PresentationRequest) =
    let requests = Map [ "net", PageRequest.Presentation(request, []) ]

    let readSet, refused =
        PageReadSet.withViews deps requests (PageReadSet.ofRequests requests)

    readSet, refused @ PageReadSet.check deps readSet

let private readSetTests =
    testList "the read-set covers a view's reads" [
        test "a view joining a table the deployment does not declare is refused" {
            let w, _ = viewWorld ()

            let readSet, reasons =
                readSetOf (tradeOnly w) (viewRequest PresentationKind.Trend "trade_net" "net")

            Expect.equal readSet.Tables [ Rf.margins.Id; Rf.trade.Id ] "the view's own table and the one it joins"
            Expect.isEmpty readSet.Metrics "a view's columns are not its table's metrics"

            Expect.equal
                reasons
                [
                    sprintf "the page reads fact table '%s', which this deployment does not declare" Rf.margins.Id
                ]
                "the joined table is named"
        }

        test "every table declared, the read-set admits the view" {
            let w, _ = viewWorld ()

            let _, reasons =
                readSetOf w.Deps (viewRequest PresentationKind.Trend "trade_net" "net")

            Expect.isEmpty reasons "admitted"
        }

        test "an unregistered view, an argument it does not take and a column it does not answer are refused by name" {
            let w, _ = viewWorld ()

            let unknown =
                readSetOf w.Deps (viewRequest PresentationKind.Trend "trade_gross" "net") |> snd

            Expect.stringContains (String.concat " " unknown) "'trade_gross'" "the unknown view"

            let column =
                readSetOf w.Deps (viewRequest PresentationKind.Trend "trade_revenue" "margin")
                |> snd

            Expect.stringContains (String.concat " " column) "margin" "the column"

            let argument =
                readSetOf w.Deps {
                    viewRequest PresentationKind.Trend "trade_revenue" "revenue" with
                        View =
                            Some {
                                ViewId = "trade_revenue"
                                Arguments = Map [ "max", FactViewArgument.Integer 0 ]
                            }
                }
                |> snd

            Expect.isNonEmpty argument "the argument"
        }

        test "render_chart refuses a view the deployment does not register before any read" {
            let w, _ = viewWorld ()

            let refused =
                Rf.answer
                    RenderTool.Chart
                    w
                    (PresentationRequest.toJson (viewRequest PresentationKind.Trend "trade_gross" "net"))

            Expect.isEmpty refused.Parts "nothing is drawn"
            Expect.stringContains refused.Text "'trade_gross'" "the view is named"
        }
    ]

// ─── 3. A Strict turn citing view: ──────────────────────────────────

let private strictCase (tool: RenderTool) (kind: PresentationKind) =
    let name = sprintf "%A: admitted while permitted, withheld once restricted" tool

    test name {
        let w, views = viewWorld ()
        let request = viewRequest kind "trade_revenue" "revenue"
        let drawn = Rf.answer tool w (PresentationRequest.toJson request)
        Expect.isNonEmpty drawn.Parts "a block is drawn"

        let references = toolResultReferences drawn.Text
        Expect.isNonEmpty references "the tool result names the view's references"
        Expect.isTrue (references |> List.forall (fun r -> r.StartsWith "view:")) "each a view: reference"

        let _, resolved = strictAnswer w views drawn.Text "Revenue came in."
        let figure = resolved.Head.Renderings.Head
        let answer = sprintf "The latest site took %s." figure

        let permitted, _ = strictAnswer w views drawn.Text answer
        Expect.equal permitted answer "the figure is admitted by its view: reference"

        w.Gate.Deny(revenueFacts w)
        let restricted, again = strictAnswer w views drawn.Text answer
        Expect.isEmpty again "a withheld reference resolves nothing"
        Expect.isFalse (restricted.Contains figure) "the figure is withheld"
    }

let private strictTests =
    testList "a Strict turn citing view:" [
        strictCase RenderTool.Chart PresentationKind.Trend
        strictCase RenderTool.Table PresentationKind.Table
    ]

// ─── 4. A grounded narrative over a view ────────────────────────────

let private narrativeTests =
    testList "a grounded narrative over a view" [
        test "drawCiting cites each cell by the reference the view mints; draw refuses by name" {
            let w, _ = viewWorld ()
            let request = viewRequest PresentationKind.Table "trade_revenue" "revenue"

            let series =
                answers w request
                |> List.choose (function
                    | SeriesAnswer.Answered s -> Some s
                    | SeriesAnswer.Refused _ -> None)

            match PresentationNarrative.draw request series with
            | Error why -> Expect.stringContains why "'trade_revenue'" "draw refuses a view, naming it"
            | Ok _ -> failtest "draw drew a view request with no way to cite it"

            match PresentationNarrative.drawCiting ViewRegistry.citationOf request series with
            | Error e -> failtestf "drawCiting refused: %s" e
            | Ok elements ->
                let cited =
                    elements
                    |> List.collect (function
                        | NarrativeElement.Table(_, rows) ->
                            rows
                            |> List.collect (List.collect id)
                            |> List.choose (function
                                | InlineSpan.Metric(_, _, Some reference) -> Some reference
                                | _ -> None)
                        | _ -> [])

                Expect.equal (List.length cited) 2 "a cell per site on the last day"
                Expect.isTrue (cited |> List.forall (fun r -> r.StartsWith "view:")) "each cites the view"
        }
    ]

let tests =
    testList "a presentation request names a view" [ resolverTests; readSetTests; strictTests; narrativeTests ]