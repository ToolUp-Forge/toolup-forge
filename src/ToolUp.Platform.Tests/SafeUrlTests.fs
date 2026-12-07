// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.SafeUrlTests

open Expecto
open ToolUp.Platform
open ToolUp.Platform.Narrative

// ─── A rendered link carries only a safe scheme ──────────────────────
//
// `SafeUrl.isSafe` is the one scheme check: the server narrative renderer,
// the client renderers and the hosted-content sanitizer all call it. These
// cases pin the check itself, then drive `NarrativeHtml` through every
// data-bound `href` / `src` it emits with a refused URL and with an
// ordinary one, so a site that stops asking turns a case red.

let private refused = [
    "javascript:alert(1)"
    "JavaScript:alert(1)"
    "  javascript:alert(1)"
    "java\tscript:alert(1)"
    "java\nscript:alert(1)"
    "\u0001javascript:alert(1)"
    "vbscript:msgbox(1)"
    "data:text/html,<script>alert(1)</script>"
    "file:///etc/passwd"
]

let private admitted = [
    "https://example.com/a?b=c#d"
    "http://example.com"
    "HTTPS://EXAMPLE.COM"
    "mailto:someone@example.com"
    "tel:+441234567890"
    "/relative/path"
    "relative/path"
    "../up"
    "#anchor"
    "?query=1"
    "//example.com/protocol-relative"
    "/path/with:colon"
    "page?x=javascript:alert(1)"
    ""
]

/// A test name with every control character spelled out, so a name stays
/// one printable line.
let private shown (url: string) =
    url
    |> String.collect (fun c -> if c < ' ' then sprintf "\\u%04x" (int c) else string c)

let private norm (s: string) = s.Replace("\r\n", "\n")

let private docWith (elements: NarrativeElement list) : NarrativeDocument = {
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

let private render (el: NarrativeElement) =
    norm (NarrativeHtml.render (docWith [ el ]))

let private renderWith options (el: NarrativeElement) =
    norm (NarrativeHtml.renderWith options (docWith [ el ]))

let private evil = "javascript:alert(1)"

/// The refused URL reaches no attribute: the rendered HTML names no
/// `javascript:` anywhere, so neither an `href` nor a `src` carries it.
let private inert (html: string) =
    Expect.isFalse (html.ToLowerInvariant().Contains "javascript:") (sprintf "no javascript: URL survives:\n%s" html)

let private media (src: string) : MediaSource = { Src = src; Type = Some "video/mp4" }

let private track (src: string) : MediaTrack = {
    Src = src
    Kind = "captions"
    Label = "English"
    SrcLang = Some "en"
    IsDefault = false
}

let private image (src: string) : ImageSpec = {
    Src = src
    Alt = "the alt"
    Caption = None
    Href = None
}

[<Tests>]
let tests =
    testList "SafeUrl" [
        testList "isSafe" [
            for url in refused do
                test (sprintf "refuses '%s'" (shown url)) { Expect.isFalse (SafeUrl.isSafe url) "refused scheme" }
            for url in admitted do
                test (sprintf "admits '%s'" (shown url)) { Expect.isTrue (SafeUrl.isSafe url) "safe URL" }
            test "isSafeWith narrows to the schemes it is given" {
                Expect.isFalse (SafeUrl.isSafeWith (Set.ofList [ "https" ]) "http://example.com") "http not listed"
                Expect.isTrue (SafeUrl.isSafeWith (Set.ofList [ "https" ]) "https://example.com") "https listed"
                Expect.isTrue (SafeUrl.isSafeWith Set.empty "/relative") "relative needs no scheme"
            }
            test "the sanitizer's default policy allows exactly the default schemes" {
                Expect.equal HostSanitizePolicy.default'.AllowedUrlSchemes SafeUrl.defaultSchemes "one list"
            }
        ]

        testList "NarrativeHtml renders a refused URL as text" [
            test "a link keeps its text and loses its anchor" {
                let html = render (Paragraph [ Link(evil, [ Text "click me" ]) ])
                inert html
                Expect.stringContains html "<p>click me</p>" "the text renders, not a dead link"
                Expect.isFalse (html.Contains "<a ") "no anchor"
            }
            test "an inline image renders its alt text" {
                let html = render (Paragraph [ Image(evil, "the alt", None) ])
                inert html
                Expect.stringContains html "<p>the alt</p>" "alt text"
            }
            test "a video drops a refused poster, source and track" {
                let html =
                    render (
                        Video {
                            Sources = [ media evil; media "/ok.mp4" ]
                            Poster = Some evil
                            Tracks = [ track evil ]
                            Caption = None
                        }
                    )

                inert html
                Expect.stringContains html "<source src=\"/ok.mp4\"" "the safe source stays"
                Expect.isFalse (html.Contains "poster=") "no poster"
                Expect.isFalse (html.Contains "<track") "no track"
            }
            test "an audio drops a refused source and track" {
                let html =
                    render (
                        Audio {
                            Sources = [ media evil ]
                            Tracks = [ track evil ]
                            Caption = None
                        }
                    )

                inert html
                Expect.isFalse (html.Contains "<source") "no source"
                Expect.isFalse (html.Contains "<track") "no track"
            }
            test "a gallery drops a refused lightbox link and image" {
                let html =
                    render (
                        ImageGallery [
                            {
                                image "/ok.png" with
                                    Href = Some evil
                            }
                            image evil
                        ]
                    )

                inert html
                Expect.stringContains html "    <img src=\"/ok.png\" alt=\"the alt\" />\n" "safe image, unlinked"
                Expect.stringContains html "    the alt\n" "refused image as alt text"
                Expect.isFalse (html.Contains "<a ") "no lightbox anchor"
            }
            test "a blocked embed renders its title, not a link" {
                let html =
                    render (
                        Embed {
                            Url = evil
                            Title = "the embed"
                            AspectRatio = None
                        }
                    )

                inert html
                Expect.stringContains html ">the embed</p>" "the title"
                Expect.isFalse (html.Contains "<a ") "no anchor"
            }
            test "an allow-listed origin with a refused scheme renders no iframe" {
                let options = {
                    NarrativeHtml.RenderOptions.Default with
                        AllowedEmbedOrigins = Set.ofList [ "javascript://x" ]
                }

                let html =
                    renderWith
                        options
                        (Embed {
                            Url = "javascript://x/%0aalert(1)"
                            Title = "t"
                            AspectRatio = None
                        })

                inert html
                Expect.isFalse (html.Contains "<iframe") "no iframe"
            }
            test "a card image renders its alt text" {
                let html =
                    render (
                        Card {
                            Heading = None
                            Image = Some(image evil)
                            Body = []
                        }
                    )

                inert html
                Expect.stringContains html "<p>the alt</p>" "alt text"
            }
        ]

        testList "NarrativeHtml leaves an ordinary URL unchanged" [
            for url in
                [
                    "https://example.com/x"
                    "/docs/x"
                    "mailto:a@example.com"
                    "tel:+441234"
                    "#s"
                ] do
                test (sprintf "a link to %s" url) {
                    let html = render (Paragraph [ Link(url, [ Text "go" ]) ])
                    Expect.stringContains html (sprintf "<p><a href=\"%s\">go</a></p>" url) "anchor unchanged"
                }
            test "a gallery item stays one linked line" {
                let html =
                    render (
                        ImageGallery [
                            {
                                image "/a.png" with
                                    Href = Some "/full.png"
                            }
                        ]
                    )

                Expect.stringContains
                    html
                    "    <a class=\"narrative-gallery__lightbox\" href=\"/full.png\"><img src=\"/a.png\" alt=\"the alt\" /></a>\n"
                    "byte-identical lightbox"
            }
            test "a blocked embed with a safe URL stays a link" {
                let html =
                    render (
                        Embed {
                            Url = "https://example.com/v"
                            Title = "t"
                            AspectRatio = None
                        }
                    )

                Expect.stringContains html "<a href=\"https://example.com/v\" rel=\"noopener nofollow\">t</a>" "link"
            }
        ]
    ]