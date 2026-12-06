// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

/// A rendered link carries only a safe scheme, in the browser: the chat
/// panel's markdown and the client narrative renderer, transpiled, render a
/// `javascript:` link as its text. The check does not lean on the React
/// version: React 19 rewrites such an `href` to a throwing stub, which these
/// cases also refuse, because no `javascript:` may reach the markup at all.
module ToolUp.AI.Client.Tests.MarkdownLinkTests

open ToolUp.Platform.Narrative
open ToolUp.AI.Client.Tests.NodeTest

[<Fable.Core.Import("renderToStaticMarkup", from = "react-dom/server")>]
let private renderToStaticMarkup (element: Feliz.ReactElement) : string = Fable.Core.Util.jsNative

let private markdown (text: string) =
    RenderScope.installDom "markdown-link" |> ignore
    renderToStaticMarkup (Toolup.Markdown.render text)

let private narrative (elements: NarrativeElement list) =
    RenderScope.installDom "narrative-link" |> ignore

    renderToStaticMarkup (
        Toolup.NarrativeRenderer.render {
            Title = "T"
            Subtitle = None
            Sections = [
                {
                    Id = "s"
                    Heading = "H"
                    Subheading = None
                    Elements = elements
                }
            ]
            Provenance = None
            Lang = None
            CanonicalUrl = None
        }
    )

let private inert (html: string) =
    Expect.isFalse (html.ToLowerInvariant().Contains "javascript:") ("no javascript: URL reaches the markup: " + html)

let private contains (needle: string) (html: string) =
    Expect.isTrue (html.Contains needle) (sprintf "expected %s in %s" needle html)

let private evil = "javascript:alert(document.domain)"

let tests =
    testList "A rendered link carries only a safe scheme" [
        testCase "chat markdown renders a javascript: link as its text" (fun () ->
            let html = markdown (sprintf "see [click me](%s) now" evil)
            inert html
            Expect.isFalse (html.Contains "<a ") "no anchor"
            contains "click me" html)

        testCase "chat markdown refuses an obfuscated scheme" (fun () ->
            let html = markdown "[x](JaVaScRiPt:alert(1))"
            inert html
            Expect.isFalse (html.Contains "<a ") "no anchor")

        testCase "chat markdown keeps ordinary links" (fun () ->
            for url in [ "https://example.com/a"; "/docs/b"; "mailto:a@example.com"; "tel:+441234" ] do
                contains (sprintf "href=\"%s\"" url) (markdown (sprintf "[go](%s)" url)))

        testCase "the client narrative renders a javascript: link as its text" (fun () ->
            let html = narrative [ Paragraph [ Link(evil, [ Text "click me" ]) ] ]
            inert html
            contains "click me" html)

        testCase "the client narrative drops refused media, gallery, embed and card URLs" (fun () ->
            let image: ImageSpec = {
                Src = evil
                Alt = "the alt"
                Caption = None
                Href = Some evil
            }

            let html =
                narrative [
                    Paragraph [ Image(evil, "inline alt", None) ]
                    Video {
                        Sources = [ { Src = evil; Type = None } ]
                        Poster = Some evil
                        Tracks = [
                            {
                                Src = evil
                                Kind = "captions"
                                Label = "en"
                                SrcLang = None
                                IsDefault = false
                            }
                        ]
                        Caption = None
                    }
                    Audio {
                        Sources = [ { Src = evil; Type = None } ]
                        Tracks = []
                        Caption = None
                    }
                    ImageGallery [ image ]
                    Embed {
                        Url = evil
                        Title = "the embed"
                        AspectRatio = None
                    }
                    Card {
                        Heading = None
                        Image = Some image
                        Body = []
                    }
                ]

            inert html
            contains "inline alt" html
            contains "the embed" html
            contains "the alt" html)

        testCase "the client narrative keeps an ordinary link" (fun () ->
            contains
                "href=\"https://example.com/x\""
                (narrative [ Paragraph [ Link("https://example.com/x", [ Text "go" ]) ] ]))
    ]