# Phase 1317 — an uploaded Office file is bounded before it is opened

> **Valid as of SDK 0.48.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Ships in:** ToolUp.Tabular, ToolUp.DataSources.Excel and ToolUp.KnowledgeBase.Server, the next release after
0.48.0. Additive on the public surface: `ToolUp.Tabular.PackageBounds` and `Xlsx.readRowsWithin` are new, and no
member is removed, renamed or retyped. No package gains a dependency.

**Affected:** a deployment or a consumer module that reads `.docx`, `.xlsx`, `.xlsm` or `.pptx` files through the
knowledge base, `ToolUp.Tabular` or the Excel data source, and only for a package that passes one of the limits
below.

## What changes

A `.docx`, `.xlsx` or `.pptx` is a zip, and a small one can inflate to gigabytes of XML. Every place the SDK opens
an Office package now checks it first with `PackageBounds.scan`: each entry is read once, counting the bytes it
really decompresses to (never the sizes the archive declares), and the package is refused the moment it passes a
limit. Nothing scanned is kept. A package that passes is then opened with `OpenSettings.MaxCharactersInPart` set
from the same limits.

| Limit | Default (`PackageLimits.defaults`) |
|---|---|
| `MaxEntries` — entries in the package | 10,000 |
| `MaxPartBytes` — bytes one part decompresses to (and `MaxCharactersInPart`) | 256 MiB |
| `MaxTotalBytes` — bytes every part decompresses to together | 1 GiB |
| `MaxCompressionRatio` — decompressed total over the package's length | 100:1 |

A package that decompresses to no more than 16 MiB (`PackageLimits.RatioFloorBytes`) is never refused on its ratio.
A file that is not a readable zip is not refused by the scan: the SDK's own open refuses it with the error it always
gave.

## What a refusal looks like

- **Knowledge base upload:** the document settles `Failed`, naming the file and the limit it passed. The original
  is stored as before; no exception reaches the background extraction. Both DOCX extractors, the PPTX and the XLSX
  extractor are covered.
- **`Xlsx.readRows` / `TabularReader`:** the sequence yields one `Error`, `not a readable XLSX/XLSM workbook: …`
  naming the limit, and ends, as any unreadable workbook does.
- **Excel data source:** the call answers `SchemaMismatch`, naming the limit, as for any unreadable workbook.

## What to change

Nothing, for a document inside the defaults: it reads exactly as before. To read a workbook past them through
`ToolUp.Tabular`, call `Xlsx.readRowsWithin` with your own `PackageLimits`
(`{ PackageLimits.defaults with MaxPartBytes = … }`). Code that opens an Office package itself can do what the SDK
does: `PackageBounds.openWordprocessing`, `openSpreadsheet` or `openPresentation` with the limits it wants, or
`PackageBounds.scan` before its own open.

The knowledge base and the Excel data source read with the defaults; neither has a compose-time lever for these
limits yet.
