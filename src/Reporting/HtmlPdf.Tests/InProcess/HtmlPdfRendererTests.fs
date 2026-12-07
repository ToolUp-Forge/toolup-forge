// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Reporting.HtmlPdf.Tests.HtmlPdfRendererTests

open System
open System.Collections.Concurrent
open System.IO
open System.Net
open System.Net.Sockets
open System.Text
open System.Threading
open System.Threading.Tasks
open Expecto
open ToolUp.Reporting
open ToolUp.Reporting.HtmlPdf
open ToolUp.Reporting.HtmlPdf.Tests

// ─── PDF assertions via PdfPig ───────────────────────────────────

let private pdfPages (bytes: byte[]) : string list =
    use doc = UglyToad.PdfPig.PdfDocument.Open bytes

    [
        for page in doc.GetPages() do
            page.GetWords() |> Seq.map _.Text |> String.concat " "
    ]

/// Text projection for the shared contract pack: all pages' extracted
/// text, joined.
let private pdfText (bytes: byte[]) : string = pdfPages bytes |> String.concat "\n"

let private pdfPageSize (bytes: byte[]) : float * float =
    use doc = UglyToad.PdfPig.PdfDocument.Open bytes
    let page = doc.GetPage 1
    float page.Width, float page.Height

let private mkTemplate (body: string) (placeholders: PlaceholderSchema list) : ReportTemplate = {
    Id = "fixture-template"
    DisplayName = "Fixture"
    Format = Pdf
    Body = Encoding.UTF8.GetBytes body
    Placeholders = placeholders
    Version = 1
}

let private render (renderer: IReportRenderer) template values =
    renderer.Render(template, values) |> Async.RunSynchronously

let private expectOk result =
    match result with
    | Ok(bytes: byte[]) -> bytes
    | Error e -> failtestf "expected Ok, got %s" (RenderError.toMessage e)

// A5 portrait in PDF points (ISO 216: 148mm × 210mm).
let private a5WidthPt, a5HeightPt = 419.5, 595.3

let private printCssFixture =
    """<!doctype html>
<html>
<head>
<style>
@page { size: A5; margin: 15mm; }
.page-break { page-break-after: always; }
h1 { font-family: sans-serif; }
</style>
</head>
<body>
<h1>FIRST-PAGE-MARKER {{title}}</h1>
<div class="page-break"></div>
<h1>SECOND-PAGE-MARKER</h1>
</body>
</html>"""


// ─── A loopback listener a rendered template must never reach ────

/// The marker every listener response carries. A PDF holding it read an
/// internal response back.
let private internalMarker = "INTERNAL-RESPONSE-MARKER"

/// A raw TCP listener on loopback that records every connection it
/// accepts and answers each request with `respond` (path -> raw HTTP
/// response). Raw TCP rather than `HttpListener`: it needs no URL
/// reservation on Windows, and it counts a connection even when no
/// complete request follows.
type private LoopbackListener(respond: string -> string) =
    let listener = new TcpListener(IPAddress.Loopback, 0)
    let seen = ConcurrentQueue<string>()
    let stop = new CancellationTokenSource()

    let readRequestLine (stream: NetworkStream) = task {
        let buffer = Array.zeroCreate<byte> 8192
        let received = StringBuilder()
        let mutable reading = true

        while reading do
            let! count = stream.ReadAsync(buffer, 0, buffer.Length, stop.Token)

            if count = 0 then
                reading <- false
            else
                received.Append(Encoding.ASCII.GetString(buffer, 0, count)) |> ignore

                if received.ToString().Contains "\r\n\r\n" then
                    reading <- false

        let text = received.ToString()
        let firstLine = text.Split([| "\r\n" |], StringSplitOptions.None)[0]
        return firstLine
    }

    let serve (client: TcpClient) = task {
        use client = client
        use stream = client.GetStream()
        let! requestLine = readRequestLine stream

        seen.Enqueue(
            if requestLine = "" then
                "(connection, no request)"
            else
                requestLine
        )

        let path =
            match requestLine.Split ' ' with
            | [| _; path; _ |] -> path
            | _ -> "/"

        let bytes = Encoding.ASCII.GetBytes(respond path)
        do! stream.WriteAsync(bytes, 0, bytes.Length)
    }

    let acceptLoop () = task {
        try
            while not stop.IsCancellationRequested do
                let! client = listener.AcceptTcpClientAsync(stop.Token)
                serve client |> ignore
        with _ ->
            ()
    }

    do
        listener.Start()
        acceptLoop () |> ignore

    member _.Origin = $"http://127.0.0.1:{(listener.LocalEndpoint :?> IPEndPoint).Port}"
    member _.Seen = List.ofSeq seen

    interface IDisposable with
        member _.Dispose() =
            stop.Cancel()
            listener.Stop()

/// An HTTP response carrying `body` as HTML.
let private okHtml (body: string) =
    $"HTTP/1.1 200 OK\r\nContent-Type: text/html\r\nContent-Length: {Encoding.ASCII.GetByteCount body}\r\nConnection: close\r\n\r\n{body}"

/// The listener a template must never reach: every path answers with
/// the internal marker.
let private internalService () =
    new LoopbackListener(fun _ -> okHtml $"<html><body><h1>{internalMarker}</h1></body></html>")

/// The red template: every element that fetches by itself, each
/// pointed at the internal listener.
let private fetchingTemplate (origin: string) =
    $"""<!doctype html>
<html>
<head>
<link rel="stylesheet" href="{origin}/stylesheet.css">
</head>
<body>
<p>DOCUMENT-MARKER</p>
<iframe src="{origin}/metadata" width="600" height="200"></iframe>
<object data="{origin}/object" width="600" height="200"></object>
<embed src="{origin}/embed" width="600" height="200">
<img src="{origin}/image.png">
</body>
</html>"""

/// Give a request the page made after the PDF was printed time to land
/// before the listener is read.
let private settle () = Thread.Sleep 250

/// An HTTP response carrying `css` as a stylesheet.
let private okCss (css: string) =
    $"HTTP/1.1 200 OK\r\nContent-Type: text/css\r\nContent-Length: {Encoding.ASCII.GetByteCount css}\r\nConnection: close\r\n\r\n{css}"

/// An HTTP redirect to `location`.
let private redirectTo (location: string) =
    $"HTTP/1.1 302 Found\r\nLocation: {location}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"

/// A stylesheet whose generated content prints `marker`, so a PDF
/// holding the marker proves the stylesheet loaded.
let private markerStylesheet (marker: string) =
    okCss $"body::after {{ content: \"{marker}\"; }}"

/// A 1x1 PNG, as an `Image` placeholder carries one.
let private onePixelPng =
    Convert.FromBase64String
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg=="

let private pdfImageCount (bytes: byte[]) : int =
    use doc = UglyToad.PdfPig.PdfDocument.Open bytes

    doc.GetPages() |> Seq.sumBy (fun page -> Seq.length (page.GetImages()))

let private textPlaceholder (key: string) : PlaceholderSchema = {
    Key = key
    DisplayName = key
    Kind = Text
    Required = true
}

/// The containment renderers close their browser soon after their render,
/// so a run of them does not hold a warm Chromium each for the default
/// five minutes.
let private shortLived = {
    HtmlPdfRendererConfig.defaults with
        BrowserIdleTimeout = TimeSpan.FromSeconds 1.0
}

let private withPolicy (policy: HtmlPdfContentPolicy) =
    HtmlPdfReportRenderer.createWithContentPolicy shortLived policy

/// Renders that wait for the network to go quiet, so a request a script
/// makes after load has landed (or been refused) before the PDF prints.
let private waitingForNetwork = {
    shortLived with
        RenderOptions = {
            PdfRenderOptions.defaults with
                WaitForNetworkIdle = true
        }
}

let private scriptedTemplate (origin: string) =
    $"""<!doctype html>
<html><body>
<p id="state">SCRIPT-DID-NOT-RUN</p>
<script>
document.getElementById('state').textContent = 'SCRIPT-RAN';
fetch('{origin}/fetched').then(r => r.text()).then(t => document.body.insertAdjacentHTML('beforeend', t));
try {{ new WebSocket('{origin.Replace("http:", "ws:")}/socket'); }} catch (e) {{ }}
</script>
</body></html>"""

// ─── Tests ───────────────────────────────────────────────────────

let private ungated =
    testList "without a browser" [
        testCase "validation errors surface before any browser launch"
        <| fun () ->
            // The factory does not launch Chromium (lazy host), so the
            // placeholder-validation error path works on machines with
            // no browser installed at all.
            let renderer = HtmlPdfReportRenderer.create ()

            let template =
                mkTemplate "Hello {{name}}" [
                    {
                        Key = "name"
                        DisplayName = "Name"
                        Kind = Text
                        Required = true
                    }
                ]

            match render renderer template Map.empty with
            | Error(MissingRequiredPlaceholder "name") -> ()
            | other -> failtestf "expected MissingRequiredPlaceholder, got %A" other

        testCase "GP 1 — no Playwright reference reaches core packages (strip-imports proof)"
        <| fun () ->
            let referencesOf (t: Type) =
                t.Assembly.GetReferencedAssemblies() |> Array.map _.Name

            for coreType in [ typeof<TemplateFormat>; typeof<ToolUp.Platform.ILogger> ] do
                Expect.isFalse
                    (referencesOf coreType
                     |> Array.exists (fun name -> name <> null && name.StartsWith "Microsoft.Playwright"))
                    (sprintf "%s's assembly must not reference Playwright" (coreType.Assembly.GetName().Name))

        testCase "an allowed asset origin that is not an http(s) origin fails composition"
        <| fun () ->
            for entry in
                [
                    "https://assets.example.com/fonts"
                    "https://assets.example.com/?v=1"
                    "file:///etc"
                    "assets.example.com"
                    "*"
                    ""
                ] do
                Expect.throwsT<ArgumentException>
                    (fun () ->
                        withPolicy {
                            HtmlPdfContentPolicy.defaults with
                                AllowedAssetOrigins = [ entry ]
                        }
                        |> ignore)
                    $"'{entry}' is refused at composition"

        testCase "launch args that set the browser's proxy fail composition"
        <| fun () ->
            for arg in
                [
                    "--proxy-server=http://corp-proxy:3128"
                    "--no-proxy-server"
                    "--proxy-pac-url=http://x/p.pac"
                ] do
                Expect.throwsT<ArgumentException>
                    (fun () ->
                        HtmlPdfReportRenderer.createWith {
                            HtmlPdfRendererConfig.defaults with
                                LaunchArgs = [ "--no-sandbox"; arg ]
                        }
                        |> ignore)
                    $"'{arg}' is refused at composition"

        testCase "an allowed origin admits that origin's requests and no other"
        <| fun () ->
            let allowed =
                match
                    HtmlPdfContentPolicy.allowedOrigins {
                        HtmlPdfContentPolicy.defaults with
                            AllowedAssetOrigins = [ "https://Assets.Example.com/"; "http://127.0.0.1:8080" ]
                    }
                with
                | Ok origins -> origins
                | Error entry -> failtestf "refused %s" entry

            let permits = HtmlPdfContentPolicy.permits allowed
            Expect.isTrue (permits "https://assets.example.com/fonts/a.woff2") "the named origin, any path"
            Expect.isTrue (permits "http://127.0.0.1:8080/x.css") "a named origin with its port"
            Expect.isTrue (permits "data:image/png;base64,AAAA") "a data: URL"
            Expect.isFalse (permits "http://assets.example.com/a.css") "another scheme is another origin"
            Expect.isFalse (permits "https://assets.example.com:8443/a.css") "another port is another origin"
            Expect.isFalse (permits "https://evil.assets.example.com/a.css") "a subdomain is another origin"
            Expect.isFalse (permits "http://127.0.0.1:8081/") "the next port is another origin"
            Expect.isFalse (permits "http://169.254.169.254/latest/meta-data/") "the metadata endpoint"
            Expect.isFalse (permits "file:///etc/hosts") "a file: URL"
            Expect.isFalse (permits "blob:https://assets.example.com/1") "a blob: URL"

            Expect.isFalse
                (HtmlPdfContentPolicy.permits Set.empty "https://assets.example.com/a.css")
                "the default allows no origin"
    ]

let private gatedRendering =
    BrowserGate.gated "with a browser" [
        // Shared contract conformance, projected through PDF text
        // extraction (raw PDF bytes carry compressed streams +
        // creation timestamps, so neither substring search nor byte
        // equality is meaningful).
        ToolUp.Platform.Tests.Contracts.IReportRendererContract.testsWith
            "HtmlPdfReportRenderer"
            HtmlPdfReportRenderer.create
            Pdf
            pdfText

        testCase "print CSS drives pagination, page size and footer"
        <| fun () ->
            let renderer =
                HtmlPdfReportRenderer.createWith {
                    HtmlPdfRendererConfig.defaults with
                        RenderOptions = {
                            PdfRenderOptions.defaults with
                                FooterTemplate =
                                    Some
                                        "<div style=\"font-size:10px;width:100%;text-align:center;\"><span class=\"pageNumber\"></span> of <span class=\"totalPages\"></span></div>"
                        }
                }

            let template =
                mkTemplate printCssFixture [
                    {
                        Key = "title"
                        DisplayName = "Title"
                        Kind = Text
                        Required = true
                    }
                ]

            let bytes =
                render renderer template (Map [ "title", TextValue "Quarterly" ]) |> expectOk

            let pages = pdfPages bytes
            Expect.equal pages.Length 2 "page-break-after produced two pages"
            Expect.stringContains pages[0] "FIRST-PAGE-MARKER Quarterly" "first page content + substitution"
            Expect.stringContains pages[1] "SECOND-PAGE-MARKER" "second page content"
            Expect.stringContains pages[1] "2 of 2" "footer page numbering rendered"

            // @page size A5 wins (PreferCssPageSize default true).
            let width, height = pdfPageSize bytes
            Expect.isTrue (abs (width - a5WidthPt) < 3.0) (sprintf "A5 width from @page CSS, got %f" width)
            Expect.isTrue (abs (height - a5HeightPt) < 3.0) (sprintf "A5 height from @page CSS, got %f" height)

        testCase "renderer failure is typed, never thrown"
        <| fun () ->
            let renderer =
                HtmlPdfReportRenderer.createWith {
                    HtmlPdfRendererConfig.defaults with
                        RenderOptions = {
                            PdfRenderOptions.defaults with
                                Format = Some "NotAPaperSize"
                        }
                }

            let template = mkTemplate "<p>hello</p>" []

            match render renderer template Map.empty with
            | Error(RendererFailure("HtmlPdfReportRenderer", _)) -> ()
            | other -> failtestf "expected RendererFailure, got %A" other

        testCase "a dead browser relaunches on the next render (crash recovery)"
        <| fun () ->
            let host = BrowserHost(TimeSpan.FromMinutes 5.0, [], HtmlPdfContentPolicy.defaults)

            try
                let renderOnce () =
                    HtmlPdfReportRenderer.renderHtmlToPdf host PdfRenderOptions.defaults "<p>RECOVERY-MARKER</p>"
                    |> _.GetAwaiter().GetResult()

                let first = renderOnce ()
                Expect.stringContains (pdfText first) "RECOVERY-MARKER" "first render OK"
                Expect.isTrue host.HasLiveBrowserForTests "browser is warm"

                // Simulate the crash: the process dies, the host's
                // handle goes disconnected.
                host.KillBrowserForTests().GetAwaiter().GetResult()
                Expect.isFalse host.HasLiveBrowserForTests "browser is dead"

                let second = renderOnce ()
                Expect.stringContains (pdfText second) "RECOVERY-MARKER" "relaunched render OK"
                Expect.isTrue host.HasLiveBrowserForTests "browser relaunched"
            finally
                host.Shutdown()
    ]


let private containment =
    BrowserGate.gated "a rendered template reaches no network" [
        testCase "a template that fetches an internal URL renders without reaching it"
        <| fun () ->
            use service = internalService ()
            let renderer = HtmlPdfReportRenderer.createWith shortLived
            let template = mkTemplate (fetchingTemplate service.Origin) []
            let text = render renderer template Map.empty |> expectOk |> pdfText
            settle ()

            Expect.stringContains text "DOCUMENT-MARKER" "the template's own content prints"
            Expect.isFalse (text.Contains internalMarker) "nothing the internal listener answered is in the PDF"
            Expect.isEmpty service.Seen "the internal listener saw no request"

        testCase "markup a render caller supplies for a raw placeholder reaches no network either"
        <| fun () ->
            use service = internalService ()
            let renderer = HtmlPdfReportRenderer.createWith shortLived

            let template =
                mkTemplate "<p>DOCUMENT-MARKER</p>{{frame_raw}}" [ textPlaceholder "frame" ]

            let injected =
                TextValue $"<iframe src=\"{service.Origin}/metadata\" width=\"600\" height=\"200\"></iframe>"

            let text =
                render renderer template (Map [ "frame", injected ]) |> expectOk |> pdfText

            settle ()

            Expect.stringContains text "DOCUMENT-MARKER" "the template's own content prints"
            Expect.isFalse (text.Contains internalMarker) "the injected frame fetched nothing"
            Expect.isEmpty service.Seen "the internal listener saw no request"

        testCase "a file: URL is not read"
        <| fun () ->
            let path = Path.GetTempFileName()

            try
                File.WriteAllText(path, $"<html><body>{internalMarker}</body></html>")
                let fileUrl = Uri(path).AbsoluteUri

                let template =
                    mkTemplate $"<p>DOCUMENT-MARKER</p><iframe src=\"{fileUrl}\" width=\"600\" height=\"200\"></iframe>" []

                let text =
                    render (HtmlPdfReportRenderer.createWith shortLived) template Map.empty
                    |> expectOk
                    |> pdfText

                Expect.stringContains text "DOCUMENT-MARKER" "the template's own content prints"
                Expect.isFalse (text.Contains internalMarker) "the local file did not print"
            finally
                File.Delete path

        testCase "script does not run by default"
        <| fun () ->
            use service = internalService ()

            let text =
                render
                    (HtmlPdfReportRenderer.createWith waitingForNetwork)
                    (mkTemplate (scriptedTemplate service.Origin) [])
                    Map.empty
                |> expectOk
                |> pdfText

            settle ()

            Expect.stringContains text "SCRIPT-DID-NOT-RUN" "the document prints as written"
            Expect.isFalse (text.Contains "SCRIPT-RAN") "the script did not run"
            Expect.isEmpty service.Seen "nothing reached the listener"

        testCase "script a deployment turns on runs, and still reaches nothing it did not name"
        <| fun () ->
            use service = internalService ()

            let renderer =
                HtmlPdfReportRenderer.createWithContentPolicy waitingForNetwork {
                    HtmlPdfContentPolicy.defaults with
                        JavaScriptEnabled = true
                }

            let text =
                render renderer (mkTemplate (scriptedTemplate service.Origin) []) Map.empty
                |> expectOk
                |> pdfText

            settle ()

            Expect.stringContains text "SCRIPT-RAN" "the opted-in script ran"
            Expect.isFalse (text.Contains internalMarker) "the script's fetch read nothing back"
            Expect.isEmpty service.Seen "neither the fetch nor the WebSocket reached the listener"

        testCase "an asset from an origin the deployment named loads"
        <| fun () ->
            use assets = new LoopbackListener(fun _ -> markerStylesheet "ALLOWED-ASSET-MARKER")

            let renderer =
                withPolicy {
                    HtmlPdfContentPolicy.defaults with
                        AllowedAssetOrigins = [ assets.Origin ]
                }

            let template =
                mkTemplate
                    $"<html><head><link rel=\"stylesheet\" href=\"{assets.Origin}/site.css\"></head><body><p>DOCUMENT-MARKER</p></body></html>"
                    []

            let text = render renderer template Map.empty |> expectOk |> pdfText

            Expect.stringContains text "ALLOWED-ASSET-MARKER" "the named origin's stylesheet applied"
            Expect.isNonEmpty assets.Seen "the named origin was asked"

        testCase "an allowed origin that cannot be reached fails its asset, not the render"
        <| fun () ->
            let closedOrigin =
                use gone = new LoopbackListener(fun _ -> okCss "")
                gone.Origin

            let renderer =
                withPolicy {
                    HtmlPdfContentPolicy.defaults with
                        AllowedAssetOrigins = [ closedOrigin ]
                }

            let template =
                mkTemplate
                    $"<html><head><link rel=\"stylesheet\" href=\"{closedOrigin}/site.css\"></head><body><p>DOCUMENT-MARKER</p></body></html>"
                    []

            let text = render renderer template Map.empty |> expectOk |> pdfText
            Expect.stringContains text "DOCUMENT-MARKER" "the document prints without the asset"

        testCase "an allowed asset that redirects is not followed to an origin nobody named"
        <| fun () ->
            use service = new LoopbackListener(fun _ -> markerStylesheet internalMarker)

            use assets =
                new LoopbackListener(fun _ -> redirectTo $"{service.Origin}/stylesheet.css")

            let renderer =
                withPolicy {
                    HtmlPdfContentPolicy.defaults with
                        AllowedAssetOrigins = [ assets.Origin ]
                }

            let template =
                mkTemplate
                    $"<html><head><link rel=\"stylesheet\" href=\"{assets.Origin}/site.css\"></head><body><p>DOCUMENT-MARKER</p></body></html>"
                    []

            let text = render renderer template Map.empty |> expectOk |> pdfText
            settle ()

            Expect.isNonEmpty assets.Seen "the named origin was asked"
            Expect.isFalse (text.Contains internalMarker) "the redirect target's stylesheet did not apply"
            Expect.isEmpty service.Seen "the redirect target saw no request"

        testCase "a template with inline styles and a data-URI image renders as before"
        <| fun () ->
            let template = {
                mkTemplate """<!doctype html>
<html><head><style>.title { font-family: sans-serif; color: #224466; }</style></head>
<body>
<h1 class="title" style="letter-spacing: 1px">INLINE-STYLE-MARKER</h1>
<img src="data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==" width="40" height="40">
{{chart}}
</body></html>""" [] with
                    Placeholders = [
                        {
                            Key = "chart"
                            DisplayName = "Chart"
                            Kind = Image "image/png"
                            Required = true
                        }
                    ]
            }

            let bytes =
                render
                    (HtmlPdfReportRenderer.createWith shortLived)
                    template
                    (Map [ "chart", ImageValue(onePixelPng, "image/png") ])
                |> expectOk

            Expect.stringContains (pdfText bytes) "INLINE-STYLE-MARKER" "the styled heading prints"
            Expect.equal (pdfImageCount bytes) 2 "the inline data-URI image and the Image placeholder both print"
    ]

let tests =
    testList "HtmlPdf" [
        ungated
        // Browser tests share warm Chromium instances; run them
        // sequenced so lifecycle assertions (crash recovery) don't
        // interleave with concurrent renders.
        testSequenced gatedRendering
        testSequenced containment
    ]