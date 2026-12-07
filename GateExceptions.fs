// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

/// The gate's held lists, read from `gate-exceptions.json`, and the
/// scope-literal scan that reads its section.
///
/// **The record.** A held count — how many sites of a file a gate excuses,
/// and why — is DATA, so it is a row in a committed record at the
/// repository root, never a literal in the build script. Editing a row is
/// then a change to a file no build compiles: it moves no import, no
/// solution and no build-script source, so the `affected` lane selects by
/// the graph instead of forcing the full lane. The record is hand-kept (no
/// renderer writes it): kind `gateExceptions`, one section per gate keyed by
/// the gate's target name, each row `{ path, count, reason }`.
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

/// The record's file name, at the root of the tree a gate scans.
[<Literal>]
let FileName = "gate-exceptions.json"

[<Literal>]
let Kind = "gateExceptions"

/// One held count: the repo-relative file, how many of its sites the gate
/// excuses, and why.
type Row = {
    Path: string
    Count: int
    Reason: string
}

/// The record: each gate's rows, keyed by the gate's target name.
type Record = Map<string, Row list>

/// The section the scope-literal gate reads.
[<Literal>]
let ScopeLiteralsSection = "VerifyScopeLiterals"

/// Every section the record holds, one per gate that reads it. A section
/// outside this list, or one of these missing, is a refusal.
let sections = [ ScopeLiteralsSection ]

let private rowOf (section: string) (i: int) (e: JsonElement) : Result<Row, string> =
    let at = sprintf "%s row %d" section (i + 1)

    if e.ValueKind <> JsonValueKind.Object then
        Error(sprintf "%s is not an object" at)
    else
        let names = [ for p in e.EnumerateObject() -> p.Name ]

        match
            names
            |> List.filter (fun n -> not (List.contains n [ "path"; "count"; "reason" ]))
        with
        | extra :: _ -> Error(sprintf "%s has `%s`; a row is { path, count, reason }" at extra)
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
                match e.TryGetProperty "count" with
                | true, v when v.ValueKind = JsonValueKind.Number ->
                    match v.TryGetInt32() with
                    | true, n when n >= 1 -> Some n
                    | _ -> None
                | _ -> None

            match text "path", count, text "reason" with
            | None, _, _ -> Error(sprintf "%s has no `path`" at)
            | _, None, _ -> Error(sprintf "%s has no `count` of at least 1" at)
            | _, _, None -> Error(sprintf "%s has no `reason`" at)
            | Some path, Some n, Some reason ->
                Ok {
                    Path = path.Replace('\\', '/')
                    Count = n
                    Reason = reason
                }

/// Parse the record's text: its `kind`, then every section in `sections`
/// and no other, each an array of distinct-path rows.
let parse (json: string) : Result<Record, string> =
    try
        use doc = JsonDocument.Parse json
        let root = doc.RootElement

        let kind =
            match root.TryGetProperty "kind" with
            | true, k when k.ValueKind = JsonValueKind.String -> k.GetString()
            | _ -> ""

        if kind <> Kind then
            Error(sprintf "kind is `%s`, not `%s`" kind Kind)
        else
            match root.TryGetProperty "gates" with
            | true, gates when gates.ValueKind = JsonValueKind.Object ->
                let present = [ for p in gates.EnumerateObject() -> p.Name, p.Value ]

                let unknown =
                    present |> List.map fst |> List.filter (fun n -> not (List.contains n sections))

                let missing =
                    sections |> List.filter (fun s -> not (present |> List.exists (fst >> (=) s)))

                match unknown, missing with
                | u :: _, _ ->
                    Error(sprintf "section `%s` is no gate's; the sections are %s" u (String.Join(", ", sections)))
                | _, m :: _ -> Error(sprintf "section `%s` is missing" m)
                | [], [] ->
                    let folded =
                        present
                        |> List.map (fun (name, value) ->
                            if value.ValueKind <> JsonValueKind.Array then
                                Error(sprintf "section `%s` is not an array of rows" name)
                            else
                                let rows = value.EnumerateArray() |> Seq.mapi (rowOf name) |> List.ofSeq

                                match
                                    rows
                                    |> List.tryPick (function
                                        | Error e -> Some e
                                        | Ok _ -> None)
                                with
                                | Some e -> Error e
                                | None ->
                                    let rows = rows |> List.choose Result.toOption

                                    match rows |> List.countBy _.Path |> List.tryFind (fun (_, n) -> n > 1) with
                                    | Some(path, _) -> Error(sprintf "section `%s` names `%s` twice" name path)
                                    | None -> Ok(name, rows))

                    match
                        folded
                        |> List.tryPick (function
                            | Error e -> Some e
                            | Ok _ -> None)
                    with
                    | Some e -> Error e
                    | None -> Ok(folded |> List.choose Result.toOption |> Map.ofList)
            | _ -> Error "no `gates` object"
    with :? JsonException as ex ->
        Error(sprintf "not JSON: %s" ex.Message)

/// The record at the root of `root`: `Ok None` when the tree carries none
/// (it then excuses nothing), a refusal when it does not parse.
let read (root: string) : Result<Record option, string> =
    let path = Path.Combine(root, FileName)

    if not (File.Exists path) then
        Ok None
    else
        parse (File.ReadAllText path)
        |> Result.map Some
        |> Result.mapError (sprintf "%s: %s" FileName)

/// A section's rows, empty when the record has none.
let section (name: string) (record: Record) : Row list =
    record |> Map.tryFind name |> Option.defaultValue []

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