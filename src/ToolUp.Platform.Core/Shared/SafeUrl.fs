// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

namespace ToolUp.Platform

/// The one URL-scheme check every renderer applies before it binds a
/// data-supplied value to an `href` or a `src`: the server-rendered
/// narrative HTML, the client narrative and chat-markdown renderers, and
/// the hosted-content sanitizer. A value with no scheme (a relative
/// reference, an anchor, a query) is safe; a value with a scheme is safe
/// only when that scheme is on the allow-list. Fable-safe: BCL strings and
/// `Set` only, so the server and the browser decide identically.
[<RequireQualifiedAccess>]
module SafeUrl =

    /// The schemes a rendered link or source may carry by default:
    /// `http`, `https`, `mailto` and `tel`. `javascript:`, `vbscript:`,
    /// `data:` and every other scheme are refused.
    let defaultSchemes: Set<string> = Set.ofList [ "http"; "https"; "mailto"; "tel" ]

    /// Is `raw` safe to bind to an `href` / `src` under `schemes`?
    /// Whitespace and control characters are dropped before the scheme is
    /// read (a browser ignores them, so `java\tscript:` is `javascript:`),
    /// and the scheme is compared lower-cased. A `:` that follows a `/`,
    /// `#` or `?` is part of a path, query or fragment, not a scheme
    /// separator; a prefix holding a character no scheme may contain is
    /// not a scheme either, so both read as relative references.
    let isSafeWith (schemes: Set<string>) (raw: string) : bool =
        let cleaned =
            raw
            |> Seq.filter (fun c -> c > ' ')
            |> Seq.toArray
            |> System.String
            |> _.ToLowerInvariant()

        let colon = cleaned.IndexOf ':'

        if colon < 0 then
            true
        else
            let firstDelimiter = cleaned.IndexOfAny([| '/'; '#'; '?' |])

            if firstDelimiter >= 0 && firstDelimiter < colon then
                true
            else
                let scheme = cleaned.Substring(0, colon)

                if
                    scheme
                    |> Seq.forall (fun c -> System.Char.IsLetterOrDigit c || c = '+' || c = '-' || c = '.')
                then
                    schemes.Contains scheme
                else
                    true

    /// `isSafeWith defaultSchemes`: the check every renderer applies to a
    /// data-bound link or source.
    let isSafe (raw: string) : bool = isSafeWith defaultSchemes raw