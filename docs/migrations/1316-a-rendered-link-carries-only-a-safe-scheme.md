# A rendered link carries only a safe scheme

> **Valid as of SDK 0.48.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Ships in:** ToolUp.Platform.Core (`SafeUrl`, `NarrativeHtml`, `HostContentSanitizer`) and
ToolUp.Platform.Client (`Markdown`, `NarrativeRenderer`).

## What changes

Every `href` and `src` a renderer binds from data now passes one check,
`ToolUp.Platform.SafeUrl.isSafe`: a relative reference, an anchor or a query is
admitted, and a URL with a scheme is admitted only when the scheme is `http`,
`https`, `mailto` or `tel`. Whitespace and control characters are ignored when the
scheme is read and case does not matter, so `JavaScript:`, ` javascript:` and
a tab or newline inside the scheme are refused with `javascript:` itself.
`vbscript:`, `data:`, `file:` and every other scheme are refused as well.

A refused URL renders as text, never as a dead link:

| Where | Refused URL renders as |
|---|---|
| a narrative `Link` (server HTML and client) | its link text, with no anchor |
| a narrative inline `Image`, a gallery image, a card image | its alt text |
| a gallery lightbox `Href` | the image, unlinked |
| a video `Poster`, a `<source>`, a `<track>` | nothing: that attribute or element is left out |
| an `Embed` (server HTML and client) | its title, with no link and no iframe |
| a `[text](url)` link in chat markdown | its text, with no anchor |

This does not depend on the React version: React 19 already blocks a
`javascript:` `href`, but the package ranges a consumer may resolve admit older
releases, and the server-rendered public page has no React at all.

`HostSanitizePolicy.default'.AllowedUrlSchemes` is now `SafeUrl.defaultSchemes`
(the same four schemes as before), and the sanitizer calls
`SafeUrl.isSafeWith policy.AllowedUrlSchemes`, so the sanitizer and the renderers
apply one check.

## Diff to apply

Nothing, for a document whose links and sources use `http`, `https`, `mailto`,
`tel` or a relative reference: its markup is byte-for-byte unchanged.

A narrative, a page or a chat reply that relied on another scheme (a `data:`
image, an app-specific `myapp:` link) now renders that item as text. Serve the
asset over `https` or a relative path instead. Code that renders its own
data-bound link can apply the same check:

```fsharp
open ToolUp.Platform

if SafeUrl.isSafe url then Html.a [ prop.href url; prop.text label ] else Html.text label
```

`SafeUrl.isSafeWith schemes url` takes an explicit scheme set for a stricter
policy.
