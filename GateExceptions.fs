// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

/// The gate's held lists, read from committed records at the repository
/// root, the pure halves of the checks that read them, and the scope-literal
/// scan.
///
/// **The records.** A held list (the sites, files, projects or fixture
/// families a gate excuses or leaves alone, each with why) is DATA, so it is
/// rows in a committed record, never a literal in a gate source. Editing a
/// row is then a change to a file no build compiles: it moves no import, no
/// solution and no build-script source, and `gate-reads.json`'s `records`
/// names the legs that read each record, which are what such a change costs.
/// Both records are hand-kept (no renderer writes them). Each has a `kind`,
/// an optional `_` note and a `gates` object of sections; a section's rows
/// take the section's shape (`shapes`), and a section is named for the gate
/// that holds it, or for the `gate-reads.json` member it is rendered into.
///
/// - `gate-exceptions.json`, kind `gateExceptions`, read by the
///   `GateReconcile` and `ScopeLiterals` legs and the `Platform.Build` pack:
///   `VerifyScopeLiterals` `{ path, count, reason }`, the scope literals a
///   file may hold; `VerifyBlobDownloads` `{ path, role, reason }`, the
///   `IBlobStorage.Download` callers, each a named `home` or `allowed` until
///   it moves onto the document store; `TempHygiene` `{ family, reason }`, the
///   fixture families a run may leave behind; `GateReconcile`
///   `{ path, reason }`, the test projects that are not pack rows; `notRead`
///   `{ path, reason }`, the census's settled files; `notBuilt`
///   `{ path, reason }`, the projects the gate does not build, where a row
///   naming a `GateReconcile` project omits its reason and takes that one.
/// - `sample-exclusions.json`, kind `sampleExclusions`, read by the `Samples`
///   leg and the `Platform.Build` pack: `VerifySamples` `{ path, reason }`,
///   the samples the gate does not build. It is a record of its own because
///   the `Samples` leg is the gate's costliest local leg, and a landing
///   costs a change per file: kept in `gate-exceptions.json`, every row there
///   would cost it too.
///
/// **The scope-literal scan** (`VerifyScopeLiterals`). The container grammar
/// — the reserved `"_platform"` shard and the `team-` / `user-` / `session-`
/// prefixes — is spelt in exactly one file, `ScopeKey.fs`; every other
/// production source under `src/` renders and reads a scope through it, so
/// two spellings of one scope cannot be produced and a reader cannot
/// disagree with a writer about which scope a container names. The fix is a
/// pattern the build refuses, not a helper it offers beside the literals.
///
/// The check is textual: a string literal that IS `"_platform"`, or that
/// opens with `team-` / `user-` / `session-` followed directly by the
/// closing quote, an interpolation hole or a format specifier (`"team-"`,
/// `$"team-{id}"`, `sprintf "user-%s"`). A literal that merely begins with
/// the word (`"team-role"`, `"user-agent"`) is not a site. Directories named
/// `*.Tests` are fixtures and are not read, nor are comment lines and
/// `ScopeKey.fs` itself. A literal that has the grammar's spelling but is not
/// a scope container is a row of the record's `VerifyScopeLiterals` section:
/// exactly `count` sites of that file are excused, never more, and a row its
/// file has outgrown prints the count to record.
///
/// FAKE-free and BCL-only: compiled into the build driver, which binds the
/// sink to its trace, and source-linked into `ToolUp.Platform.Build.Tests`
/// (`GateExceptionsTests.fs`), so the gate and its proofs run one
/// implementation.
module ToolUp.Forge.GateExceptions

open System
open System.IO
open System.Text.Json
open System.Text.RegularExpressions

/// The record of the gate's held lists, at the root of the tree a gate scans.
[<Literal>]
let FileName = "gate-exceptions.json"

[<Literal>]
let Kind = "gateExceptions"

/// The sample gate's record, beside it.
[<Literal>]
let SampleExclusionsFile = "sample-exclusions.json"

[<Literal>]
let SampleExclusionsKind = "sampleExclusions"

/// One row: its key (the `path` member, or the section's own key member),
/// the count of a counted section's row (0 elsewhere), the role of a row in
/// a section with roles ("" elsewhere), and why ("" only for a row its
/// section lets inherit a reason).
type Row = {
    Path: string
    Count: int
    Role: string
    Reason: string
}

/// A record: each section's rows, keyed by the section's name.
type Record = Map<string, Row list>

/// What a section's rows hold.
type Shape = {
    /// The member that keys a row; no two rows of a section share it.
    Key: string
    /// Whether a row carries a `count` of at least 1.
    Counted: bool
    /// The values a row's `role` takes; empty when a row carries none.
    Roles: string list
    /// Whether a row may omit its `reason`.
    ReasonOptional: bool
}

let private keyed (key: string) = {
    Key = key
    Counted = false
    Roles = []
    ReasonOptional = false
}

[<Literal>]
let ScopeLiteralsSection = "VerifyScopeLiterals"

[<Literal>]
let BlobDownloadsSection = "VerifyBlobDownloads"

[<Literal>]
let TempHygieneSection = "TempHygiene"

[<Literal>]
let TestProjectsSection = "GateReconcile"

[<Literal>]
let NotReadSection = "notRead"

[<Literal>]
let NotBuiltSection = "notBuilt"

[<Literal>]
let SamplesSection = "VerifySamples"

/// A `VerifyBlobDownloads` row's role: a file that reads blobs by design.
[<Literal>]
let BlobHome = "home"

/// A `VerifyBlobDownloads` row's role: a caller still to move onto the
/// document store. These rows only shrink.
[<Literal>]
let BlobAllowed = "allowed"

/// Every section of `gate-exceptions.json` with its rows' shape, in the
/// record's order. A section outside this list, or one of these missing, is
/// a refusal.
let shapes: (string * Shape) list = [
    ScopeLiteralsSection, { keyed "path" with Counted = true }
    BlobDownloadsSection,
    {
        keyed "path" with
            Roles = [ BlobHome; BlobAllowed ]
    }
    TempHygieneSection, keyed "family"
    TestProjectsSection, keyed "path"
    NotReadSection, keyed "path"
    NotBuiltSection,
    {
        keyed "path" with
            ReasonOptional = true
    }
]

/// The sections of `gate-exceptions.json`, in the record's order.
let sections = shapes |> List.map fst

/// The one section of `sample-exclusions.json`.
let sampleShapes: (string * Shape) list = [ SamplesSection, keyed "path" ]

/// The members a row of `shape` may carry, in the order a render writes them.
let private membersOf (shape: Shape) = [
    shape.Key
    if shape.Counted then
        "count"
    if not shape.Roles.IsEmpty then
        "role"
    "reason"
]

let private rowOf (section: string) (shape: Shape) (i: int) (e: JsonElement) : Result<Row, string> =
    let at = sprintf "%s row %d" section (i + 1)
    let members = membersOf shape

    if e.ValueKind <> JsonValueKind.Object then
        Error(sprintf "%s is not an object" at)
    else
        match
            [ for p in e.EnumerateObject() -> p.Name ]
            |> List.filter (fun n -> not (List.contains n members))
        with
        | extra :: _ -> Error(sprintf "%s has `%s`; a row is { %s }" at extra (String.Join(", ", members)))
        | [] ->
            let text name =
                match e.TryGetProperty(name: string) with
                | true, v when
                    v.ValueKind = JsonValueKind.String
                    && not (String.IsNullOrWhiteSpace(v.GetString()))
                    ->
                    Some(v.GetString())
                | _ -> None

            let count =
                if not shape.Counted then
                    Some 0
                else
                    match e.TryGetProperty "count" with
                    | true, v when v.ValueKind = JsonValueKind.Number ->
                        match v.TryGetInt32() with
                        | true, n when n >= 1 -> Some n
                        | _ -> None
                    | _ -> None

            let role =
                if shape.Roles.IsEmpty then
                    Some ""
                else
                    text "role" |> Option.filter (fun r -> List.contains r shape.Roles)

            let reason =
                match text "reason" with
                | Some r -> Some r
                | None when shape.ReasonOptional && not (fst (e.TryGetProperty "reason")) -> Some ""
                | None -> None

            match text shape.Key, count, role, reason with
            | None, _, _, _ -> Error(sprintf "%s has no `%s`" at shape.Key)
            | _, None, _, _ -> Error(sprintf "%s has no `count` of at least 1" at)
            | _, _, None, _ ->
                Error(
                    sprintf "%s has no `role` of %s" at (String.Join(" or ", shape.Roles |> List.map (sprintf "`%s`")))
                )
            | _, _, _, None -> Error(sprintf "%s has no `reason`" at)
            | Some key, Some n, Some role, Some reason ->
                Ok {
                    Path = key.Replace('\\', '/')
                    Count = n
                    Role = role
                    Reason = reason
                }

/// The first refusal among `results`, or every value.
let private all (results: Result<'a, string> list) : Result<'a list, string> =
    match
        results
        |> List.tryPick (function
            | Error e -> Some e
            | Ok _ -> None)
    with
    | Some e -> Error e
    | None -> Ok(results |> List.choose Result.toOption)

/// Parse a record's text: its `kind`, then every section of `shapes` and no
/// other, each an array of rows distinct by their key. A member of the
/// record other than `kind`, `_` and `gates` is refused.
let private parseAs (kind: string) (shapes: (string * Shape) list) (json: string) : Result<Record, string> =
    let names = shapes |> List.map fst

    try
        use doc = JsonDocument.Parse json
        let root = doc.RootElement

        if root.ValueKind <> JsonValueKind.Object then
            Error "not a JSON object"
        else
            let found =
                match root.TryGetProperty "kind" with
                | true, k when k.ValueKind = JsonValueKind.String -> k.GetString()
                | _ -> ""

            let strangers =
                [ for p in root.EnumerateObject() -> p.Name ]
                |> List.filter (fun n -> not (List.contains n [ "kind"; "_"; "gates" ]))

            match strangers with
            | _ when found <> kind -> Error(sprintf "kind is `%s`, not `%s`" found kind)
            | s :: _ -> Error(sprintf "member `%s` is not the record's; a record is { kind, _, gates }" s)
            | [] ->
                match root.TryGetProperty "gates" with
                | true, gates when gates.ValueKind = JsonValueKind.Object ->
                    let present = [ for p in gates.EnumerateObject() -> p.Name, p.Value ]

                    let unknown =
                        present |> List.map fst |> List.filter (fun n -> not (List.contains n names))

                    let missing =
                        names |> List.filter (fun s -> not (present |> List.exists (fst >> (=) s)))

                    match unknown, missing with
                    | u :: _, _ ->
                        Error(sprintf "section `%s` is no gate's; the sections are %s" u (String.Join(", ", names)))
                    | _, m :: _ -> Error(sprintf "section `%s` is missing" m)
                    | [], [] ->
                        present
                        |> List.map (fun (name, value) ->
                            let shape = shapes |> List.find (fst >> (=) name) |> snd

                            if value.ValueKind <> JsonValueKind.Array then
                                Error(sprintf "section `%s` is not an array of rows" name)
                            else
                                value.EnumerateArray()
                                |> Seq.mapi (rowOf name shape)
                                |> List.ofSeq
                                |> all
                                |> Result.bind (fun rows ->
                                    match rows |> List.countBy _.Path |> List.tryFind (fun (_, n) -> n > 1) with
                                    | Some(key, _) -> Error(sprintf "section `%s` names `%s` twice" name key)
                                    | None -> Ok(name, rows)))
                        |> all
                        |> Result.map Map.ofList
                | _ -> Error "no `gates` object"
    with :? JsonException as ex ->
        Error(sprintf "not JSON: %s" ex.Message)

/// Parse the text of `gate-exceptions.json`.
let parse (json: string) : Result<Record, string> = parseAs Kind shapes json

/// Parse the text of `sample-exclusions.json`.
let parseSampleExclusions (json: string) : Result<Record, string> =
    parseAs SampleExclusionsKind sampleShapes json

let private readAs (file: string) (parser: string -> Result<Record, string>) (root: string) =
    let path = Path.Combine(root, file)

    if not (File.Exists path) then
        Ok None
    else
        parser (File.ReadAllText path)
        |> Result.map Some
        |> Result.mapError (sprintf "%s: %s" file)

let private required (file: string) (root: string) (read: Result<Record option, string>) =
    read
    |> Result.bind (function
        | Some record -> Ok record
        | None -> Error(sprintf "%s: there is no such record under %s" file root))

/// The record at the root of `root`: `Ok None` when the tree carries none
/// (it then excuses nothing), a refusal naming the file and the row when it
/// does not parse.
let read (root: string) : Result<Record option, string> = readAs FileName parse root

/// The record at the root of `root`; a tree without one is refused too, for
/// a gate that holds a list rather than only excusing.
let load (root: string) : Result<Record, string> = read root |> required FileName root

/// The sample gate's record at the root of `root`; refused when absent.
let loadSampleExclusions (root: string) : Result<Record, string> =
    readAs SampleExclusionsFile parseSampleExclusions root
    |> required SampleExclusionsFile root

/// A section's rows, empty when the record has none.
let section (name: string) (record: Record) : Row list =
    record |> Map.tryFind name |> Option.defaultValue []

/// A record's text in the committed layout: `kind`, the `_` note, then each
/// section of `shapes` in order, each row's members in its shape's order and
/// an inherited reason left out. Parsing the render gives the record back.
let render (kind: string) (note: string) (shapes: (string * Shape) list) (record: Record) : string =
    let options =
        JsonWriterOptions(
            Indented = true,
            NewLine = "\n",
            Encoder = Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        )

    use stream = new MemoryStream()

    do
        use w = new Utf8JsonWriter(stream, options)
        w.WriteStartObject()
        w.WriteString("kind", kind)
        w.WriteString("_", note)
        w.WriteStartObject "gates"

        for name, shape in shapes do
            w.WriteStartArray name

            for r in section name record do
                w.WriteStartObject()
                w.WriteString(shape.Key, r.Path)

                if shape.Counted then
                    w.WriteNumber("count", r.Count)

                if not shape.Roles.IsEmpty then
                    w.WriteString("role", r.Role)

                if r.Reason <> "" then
                    w.WriteString("reason", r.Reason)

                w.WriteEndObject()

            w.WriteEndArray()

        w.WriteEndObject()
        w.WriteEndObject()

    Text.Encoding.UTF8.GetString(stream.ToArray()) + "\n"

// ---- The blob-download census ----

/// What `VerifyBlobDownloads` finds over the files under the server tree
/// that call `IBlobStorage.Download` (`callers`) and the record's rows: the
/// callers no row names (each to read through the document store instead),
/// and the rows whose file no longer calls it (each a row to delete).
let blobDownloadFindings (rows: Row list) (callers: Set<string>) : string list * string list =
    let listed = rows |> List.map _.Path |> Set.ofList
    Set.toList (Set.difference callers listed), Set.toList (Set.difference listed callers)

// ---- The temp-hygiene check ----

/// What the temp-hygiene check finds over the fixture families a run left
/// behind (`left`, each with its directory count) and the record's
/// allowance: the families no row allows, and, under the full lane only, the
/// allowed families that left nothing (each a row to delete).
let tempHygiene (allowance: Row list) (left: (string * int) list) (fullLane: bool) : (string * int) list * string list =
    let allowed = allowance |> List.map _.Path |> Set.ofList
    let leaked = left |> List.filter (fun (family, _) -> not (allowed.Contains family))

    let stale =
        if fullLane then
            allowance
            |> List.map _.Path
            |> List.filter (fun family -> not (left |> List.exists (fst >> (=) family)))
        else
            []

    leaked, stale

// ---- The scope-literal scan ----

/// One literal site: its package (the nearest enclosing `.fsproj`), the
/// repo-relative file, the 1-based line and the line's text.
type Site = {
    Package: string
    Path: string
    Line: int
    Text: string
}

let private literal = Regex("\"_platform\"|\"(team|user|session)-(\"|\\{|%)")

let private isComment (line: string) =
    let t = line.TrimStart()
    t.StartsWith "//" || t.StartsWith "(*"

/// The grammar's one home, never scanned.
[<Literal>]
let private ScopeKeyHome = "ToolUp.Platform.Core/Shared/Types/ScopeKey.fs"

/// Every literal site under `<root>/src`, in file order: test directories
/// (`*.Tests`) and build output are not production code and are not read.
let scopeLiteralSites (root: string) : Site list =
    let srcDir = Path.Combine(root, "src")

    let rec walk (dir: string) = seq {
        for d in Directory.EnumerateDirectories dir |> Seq.sort do
            let name = Path.GetFileName d

            if
                name <> "bin"
                && name <> "obj"
                && name <> "output"
                && name <> "node_modules"
                && not (name.EndsWith ".Tests")
            then
                yield! walk d

        yield! Directory.EnumerateFiles(dir, "*.fs") |> Seq.sort
    }

    let rec packageOf (dir: string) =
        if isNull dir || not (dir.StartsWith srcDir) then
            "(no project)"
        else
            match Directory.GetFiles(dir, "*.fsproj") |> Array.sort |> Array.tryHead with
            | Some proj -> Path.GetFileNameWithoutExtension proj
            | None -> packageOf (Path.GetDirectoryName dir)

    [
        for file in walk srcDir do
            let rel = Path.GetRelativePath(root, file).Replace('\\', '/')

            if not (rel.EndsWith ScopeKeyHome) then
                for i, line in File.ReadAllLines file |> Array.indexed do
                    if not (isComment line) then
                        for _ in literal.Matches line do
                            yield {
                                Package = packageOf (Path.GetDirectoryName file)
                                Path = rel
                                Line = i + 1
                                Text = line.Trim()
                            }
    ]

/// The sites `rows` excuse and the sites they leave counted: the first
/// `count` sites of a row's file are excused, the rest count against its
/// package like any other literal.
let excuse (rows: Row list) (sites: Site list) : Site list * Site list =
    let excusedIn = rows |> List.map (fun r -> r.Path, r.Count) |> Map.ofList

    sites
    |> List.groupBy _.Path
    |> List.collect (fun (rel, fileSites) ->
        let n = excusedIn |> Map.tryFind rel |> Option.defaultValue 0
        fileSites |> List.mapi (fun i site -> i < n, site))
    |> List.partition (fst >> not)
    |> fun (counted, excused) -> List.map snd counted, List.map snd excused

/// Each row whose file holds fewer sites than its count (a file that is
/// gone holds none), with what it holds: the row to lower or delete.
let outgrown (rows: Row list) (sites: Site list) : (Row * int) list = [
    for row in rows do
        let held = sites |> List.filter (fun s -> s.Path = row.Path) |> List.length

        if held < row.Count then
            yield row, held
]

/// `VerifyScopeLiterals`: scan `<root>/src` against the record's section at
/// `<root>`, print the summary and any findings to `sink`, and return the
/// exit code (0 green, 1 red).
let verifyScopeLiterals (sink: DocGates.Sink) (root: string) : int =
    let srcDir = Path.Combine(root, "src")

    if not (Directory.Exists srcDir) then
        sink.Error(sprintf "VerifyScopeLiterals: no `src` directory under %s — nothing to scan is not a pass." root)
        1
    else
        match read root with
        | Error reason ->
            sink.Error(sprintf "VerifyScopeLiterals: %s — an unreadable record is not a pass." reason)
            1
        | Ok record ->
            let rows =
                record |> Option.map (section ScopeLiteralsSection) |> Option.defaultValue []

            let all = scopeLiteralSites root
            let sites, excused = excuse rows all
            let counts = sites |> List.countBy _.Package

            sink.Trace ""
            sink.Trace "VerifyScopeLiterals summary:"
            sink.Trace(sprintf "  scope literals : %d in %d package(s)" sites.Length counts.Length)

            if record.IsNone then
                sink.Trace(sprintf "  record         : no %s under %s; nothing is excused" FileName root)

            sink.Trace(sprintf "  excepted       : %d site(s) in %d named file(s)" excused.Length rows.Length)

            for row, held in outgrown rows excused do
                sink.Trace(
                    sprintf
                        "  exception      : %s holds %d against an exception of %d — lower its row in %s (%s)"
                        row.Path
                        held
                        row.Count
                        FileName
                        ScopeLiteralsSection
                )

            if counts.IsEmpty then
                sink.Trace ""
                sink.Trace "VerifyScopeLiterals: OK — no scope literal outside ScopeKey and the named exceptions."
                0
            else
                sink.Trace ""

                for pkg, n in counts |> List.sortBy fst do
                    sink.Error(sprintf "  %s: %d scope literal(s)" pkg n)

                    for s in sites |> List.filter (fun s -> s.Package = pkg) do
                        sink.Error(sprintf "    %s:%d: %s" s.Path s.Line s.Text)

                sink.Error(
                    sprintf
                        "VerifyScopeLiterals: %d package(s) spell a scope container by hand. Render a scope through `ScopeKey.container` / `ScopeKey.scopeId` (`ScopeKey.PlatformContainer` for the reserved shard), and read a container back through `ScopeKey.tryParseContainer` or `StorageScope.tryKey`, never a hand-written container literal. A literal that is not a scope is a row of %s's %s section, with its count and reason."
                        counts.Length
                        FileName
                        ScopeLiteralsSection
                )

                1