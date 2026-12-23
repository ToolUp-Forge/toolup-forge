// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

/// The census of the gate's held lists: `gate-exceptions.json` and
/// `sample-exclusions.json` parse with every section their gates read, each
/// row in its section's shape, and round-trip through their render; no
/// scope-literal row names a file that is gone or excuses more sites than its
/// file holds; and removing a row a check still needs is red. Each arm is
/// first shown red over a fixture, then held over the real records.
/// `GateExceptions.fs` is source-linked from the repository root, so the
/// gates and these proofs run one implementation.
module ToolUp.Platform.Build.Tests.GateExceptionsTests

open System.IO
open Expecto
open ToolUp.Platform.Testing
open ToolUp.Forge
open ToolUp.Forge.GateExceptions

let private repoRoot = GateReadsCensusTests.repoRoot

/// A record whose section `name` holds `rows` and every other section none.
let private recordWith (name: string) (rows: string) =
    let body =
        sections
        |> List.map (fun s -> sprintf "\"%s\": [ %s ]" s (if s = name then rows else ""))
        |> String.concat ", "

    sprintf """{ "kind": "gateExceptions", "gates": { %s } }""" body

let private recordText (rows: string) = recordWith ScopeLiteralsSection rows

let private row (path: string) (count: int) =
    sprintf """{ "path": "%s", "count": %d, "reason": "a fixture" }""" path count

/// A fixture tree: `src/Pkg/Pkg.fsproj` plus the given files, and the record.
let private tree (scratch: TempDir) (files: (string * string) list) (record: string) =
    let root = scratch.Path
    Directory.CreateDirectory(Path.Combine(root, "src", "Pkg")) |> ignore
    File.WriteAllText(Path.Combine(root, "src", "Pkg", "Pkg.fsproj"), "<Project />")

    for rel, text in files do
        File.WriteAllText(Path.Combine(root, rel), text)

    File.WriteAllText(Path.Combine(root, FileName), record)
    root

let private collecting () =
    let lines = ResizeArray<string>()

    {
        DocGates.Sink.Trace = lines.Add
        DocGates.Sink.Error = fun l -> lines.Add("ERR " + l)
    },
    lines

/// The real record's rows, or a failure naming why it did not read.
let private realRows () =
    match read repoRoot with
    | Ok(Some record) -> section ScopeLiteralsSection record
    | Ok None -> failwithf "no %s at %s" FileName repoRoot
    | Error e -> failwith e

/// Each row's census findings over a tree: a file that is gone, or a count
/// the file has outgrown.
let private findings (root: string) (rows: Row list) =
    let _, excused = excuse rows (scopeLiteralSites root)

    [
        for r in rows do
            if not (File.Exists(Path.Combine(root, r.Path))) then
                yield sprintf "%s: the file is gone; delete its row" r.Path
        for r, held in outgrown rows excused do
            if File.Exists(Path.Combine(root, r.Path)) then
                yield sprintf "%s: holds %d against a count of %d; lower its row" r.Path held r.Count
    ]

/// A valid row of `shape` keyed `key`, with `extra` members appended.
let private rowFor (shape: Shape) (key: string) (extra: string list) =
    [
        sprintf "\"%s\": \"%s\"" shape.Key key
        if shape.Counted then
            "\"count\": 1"
        if not shape.Roles.IsEmpty then
            sprintf "\"role\": \"%s\"" shape.Roles.Head
        "\"reason\": \"a fixture\""
        yield! extra
    ]
    |> String.concat ", "
    |> sprintf "{ %s }"

let private refused (result: Result<Record, string>) =
    match result with
    | Error e -> e
    | Ok r -> failtestf "parsed: %A" r

[<Tests>]
let tests =
    testList "GateExceptions" [
        testList "the record parses" [
            testCase "the committed record parses with every section its gates read, and no other"
            <| fun () ->
                match read repoRoot with
                | Ok(Some record) ->
                    Expect.equal (record |> Map.keys |> Set.ofSeq) (Set.ofList sections) "the record's sections"
                    Expect.isNonEmpty (section ScopeLiteralsSection record) "the scope-literal section is empty"
                    Expect.isNonEmpty (section BlobDownloadsSection record) "the blob-download section is empty"
                    Expect.isNonEmpty (section TestProjectsSection record) "the test-project section is empty"
                    Expect.isNonEmpty (section NotReadSection record) "the notRead section is empty"
                    Expect.isNonEmpty (section NotBuiltSection record) "the notBuilt section is empty"
                | Ok None -> failtestf "no %s at %s" FileName repoRoot
                | Error e -> failtest e

            testCase "go-red: a record of another kind, a missing or unknown section, or a malformed row is refused"
            <| fun () ->
                let refused json =
                    match parse json with
                    | Error e -> e
                    | Ok r -> failtestf "parsed: %A" r

                Expect.stringContains (refused """{ "kind": "gateReads", "gates": {} }""") "kind" "another kind"

                Expect.stringContains
                    (refused """{ "kind": "gateExceptions", "gates": {} }""")
                    "VerifyScopeLiterals"
                    "a missing section"

                Expect.stringContains
                    (refused
                        """{ "kind": "gateExceptions", "gates": { "VerifyScopeLiterals": [], "VerifyOther": [] } }""")
                    "VerifyOther"
                    "an unknown section"

                Expect.stringContains (refused (recordText (row "src/a.fs" 0))) "count" "a zero count"

                Expect.stringContains
                    (refused (recordText """{ "path": "src/a.fs", "count": 1 }"""))
                    "reason"
                    "a row with no reason"

                Expect.stringContains
                    (refused (recordText (row "src/a.fs" 1 + ", " + row "src/a.fs" 1)))
                    "twice"
                    "a path named twice"

            testCase "a record parses to its rows"
            <| fun () ->
                match parse (recordText (row "src/a.fs" 2)) with
                | Ok record ->
                    Expect.equal
                        (section ScopeLiteralsSection record)
                        [
                            {
                                Path = "src/a.fs"
                                Count = 2
                                Role = ""
                                Reason = "a fixture"
                            }
                        ]
                        "the row"
                | Error e -> failtest e
        ]

        testList "the census" [
            testCase "go-red: a row naming a file that is gone is a finding"
            <| fun () ->
                use scratch = TempDir.create "gateexceptions"
                let root = tree scratch [] (recordText (row "src/Pkg/Gone.fs" 1))

                let rows =
                    (read root |> Result.toOption |> Option.flatten |> Option.get).[ScopeLiteralsSection]

                Expect.equal
                    (findings root rows)
                    [ "src/Pkg/Gone.fs: the file is gone; delete its row" ]
                    "the gone file"

            testCase "go-red: a count the file has outgrown is a finding, and a count it holds is not"
            <| fun () ->
                use scratch = TempDir.create "gateexceptions"
                let file = "src/Pkg/A.fs", "module A\nlet c = \"_platform\"\n"
                let root = tree scratch [ file ] (recordText (row "src/Pkg/A.fs" 2))

                let rows =
                    (read root |> Result.toOption |> Option.flatten |> Option.get).[ScopeLiteralsSection]

                Expect.equal
                    (findings root rows)
                    [ "src/Pkg/A.fs: holds 1 against a count of 2; lower its row" ]
                    "the outgrown count"

                let held = [ { rows.Head with Count = 1 } ]
                Expect.isEmpty (findings root held) "falsifier: a count the file holds is not a finding"

            testCase "every row of the committed record names a file that holds at least its count"
            <| fun () -> Expect.isEmpty (findings repoRoot (realRows ())) "rows to delete or lower"
        ]

        testList "the gate reads its section" [
            testCase "a site the record excuses passes, and one site past its count is red"
            <| fun () ->
                use scratch = TempDir.create "gateexceptions"

                let file =
                    "src/Pkg/A.fs", "module A\nlet c = \"_platform\"\nlet d = $\"team-{c}\"\n"

                let root = tree scratch [ file ] (recordText (row "src/Pkg/A.fs" 2))
                let sink, lines = collecting ()
                Expect.equal (verifyScopeLiterals sink root) 0 "both sites are excused"
                Expect.contains lines "  excepted       : 2 site(s) in 1 named file(s)" "the summary"

                File.WriteAllText(Path.Combine(root, FileName), recordText (row "src/Pkg/A.fs" 1))
                let sink, lines = collecting ()
                Expect.equal (verifyScopeLiterals sink root) 1 "the second site is red"
                Expect.contains lines "ERR   Pkg: 1 scope literal(s)" "the package line"
                Expect.contains lines "ERR     src/Pkg/A.fs:3: let d = $\"team-{c}\"" "the site line"

            testCase "an outgrown row prints the count to record and names the record"
            <| fun () ->
                use scratch = TempDir.create "gateexceptions"
                let file = "src/Pkg/A.fs", "module A\nlet c = \"_platform\"\n"
                let root = tree scratch [ file ] (recordText (row "src/Pkg/A.fs" 3))
                let sink, lines = collecting ()
                Expect.equal (verifyScopeLiterals sink root) 0 "an outgrown row is not red at the gate"

                Expect.contains
                    lines
                    "  exception      : src/Pkg/A.fs holds 1 against an exception of 3 — lower its row in gate-exceptions.json (VerifyScopeLiterals)"
                    "the row to lower"

            testCase "a record that does not parse is red, never an empty section"
            <| fun () ->
                use scratch = TempDir.create "gateexceptions"
                let root = tree scratch [] """{ "kind": "gateExceptions" }"""
                let sink, lines = collecting ()
                Expect.equal (verifyScopeLiterals sink root) 1 "an unreadable record passed"

                Expect.exists
                    lines
                    (fun l -> l.StartsWith "ERR VerifyScopeLiterals: gate-exceptions.json:")
                    "the refusal"
        ]
        testList "every section's shape" [
            testCase "go-red: a member the record or a row does not have is refused, naming the section and the row"
            <| fun () ->
                Expect.stringContains
                    (refused (parse """{ "kind": "gateExceptions", "gates": {}, "extra": 1 }"""))
                    "`extra`"
                    "a member the record does not have"

                for name, shape in shapes do
                    let e = refused (parse (recordWith name (rowFor shape "a" [ "\"stray\": true" ])))
                    Expect.stringContains e (sprintf "%s row 1 has `stray`" name) name

                Expect.stringContains
                    (refused (parse (recordWith TempHygieneSection """{ "path": "a", "reason": "r" }""")))
                    "TempHygiene row 1 has `path`"
                    "a TempHygiene row is keyed by its family"

            testCase "go-red: a role outside the section's roles, and a reason left out where none is inherited"
            <| fun () ->
                Expect.stringContains
                    (refused (
                        parse (
                            recordWith BlobDownloadsSection """{ "path": "a.fs", "role": "elsewhere", "reason": "r" }"""
                        )
                    ))
                    "VerifyBlobDownloads row 1 has no `role` of `home` or `allowed`"
                    "an unknown role"

                for name in
                    [
                        BlobDownloadsSection
                        TempHygieneSection
                        TestProjectsSection
                        NotReadSection
                    ] do
                    let shape = shapes |> List.find (fst >> (=) name) |> snd

                    let noReason = (rowFor shape "a" []).Replace(", \"reason\": \"a fixture\"", "")

                    Expect.stringContains (refused (parse (recordWith name noReason))) "no `reason`" name

                match parse (recordWith NotBuiltSection """{ "path": "a.fsproj" }""") with
                | Ok record ->
                    Expect.equal (section NotBuiltSection record).Head.Reason "" "a notBuilt row inherits its reason"
                | Error e -> failtest e

            testCase "go-red: a missing record, and a malformed one, are refused naming the file and the row"
            <| fun () ->
                use scratch = TempDir.create "gateexceptions"

                match load scratch.Path with
                | Error e -> Expect.stringContains e FileName "a missing record names its file"
                | Ok _ -> failtest "a tree with no record loaded"

                File.WriteAllText(
                    Path.Combine(scratch.Path, SampleExclusionsFile),
                    """{ "kind": "sampleExclusions", "gates": { "VerifySamples": [ { "path": "samples/A/A.fsproj" } ] } }"""
                )

                match loadSampleExclusions scratch.Path with
                | Error e ->
                    Expect.stringContains
                        e
                        "sample-exclusions.json: VerifySamples row 1 has no `reason`"
                        "the file and the row"
                | Ok _ -> failtest "a malformed sample record loaded"

            testCase "each record round-trips through its render"
            <| fun () ->
                let fixture =
                    shapes
                    |> List.map (fun (name, shape) -> sprintf "\"%s\": [ %s ]" name (rowFor shape "a" []))
                    |> String.concat ", "
                    |> sprintf """{ "kind": "gateExceptions", "_": "a note", "gates": { %s } }"""

                let inherited = (recordWith NotBuiltSection """{ "path": "a.fsproj" }""")

                for text in [ fixture; inherited ] do
                    match parse text with
                    | Ok record -> Expect.equal (parse (render Kind "a note" shapes record)) (Ok record) "a fixture"
                    | Error e -> failtest e

                match load repoRoot with
                | Ok record ->
                    Expect.equal (parse (render Kind "a note" shapes record)) (Ok record) "the committed record"
                | Error e -> failtest e

                match loadSampleExclusions repoRoot with
                | Ok record ->
                    Expect.equal
                        (parseSampleExclusions (render SampleExclusionsKind "a note" sampleShapes record))
                        (Ok record)
                        "the committed sample record"
                | Error e -> failtest e

            testCase "the sample gate's exclusions are its record's rows"
            <| fun () ->
                match loadSampleExclusions repoRoot with
                | Ok record ->
                    Expect.equal
                        (SampleGate.excluded |> List.map (fun e -> e.Project, e.Reason))
                        (section SamplesSection record |> List.map (fun r -> r.Path, r.Reason))
                        "SampleGate.excluded"
                | Error e -> failtest e
        ]

        testList "removing a row a check still needs is red" [
            testCase "a Download caller with no row is red, and a row whose file no longer calls it"
            <| fun () ->
                let rows =
                    match load repoRoot with
                    | Ok record -> section BlobDownloadsSection record
                    | Error e -> failtest e

                let callers = rows |> List.map _.Path |> Set.ofList
                Expect.equal (blobDownloadFindings rows callers) ([], []) "every caller has its row"

                for r in rows do
                    let without = rows |> List.filter ((<>) r)

                    Expect.equal (blobDownloadFindings without callers) ([ r.Path ], []) (sprintf "%s removed" r.Path)

                Expect.equal
                    (blobDownloadFindings rows (Set.remove rows.Head.Path callers))
                    ([], [ rows.Head.Path ])
                    "a row whose file no longer calls Download"

            testCase
                "a family left behind with no row is red, and an allowed family that left nothing under the full lane"
            <| fun () ->
                let allow = {
                    Path = "fixture"
                    Count = 0
                    Role = ""
                    Reason = "a fixture"
                }

                Expect.equal (tempHygiene [ allow ] [ "fixture", 2 ] true) ([], []) "an allowed family"
                Expect.equal (tempHygiene [] [ "fixture", 2 ] true) ([ "fixture", 2 ], []) "the row removed"
                Expect.equal (tempHygiene [ allow ] [] true) ([], [ "fixture" ]) "a stale row, full lane"
                Expect.equal (tempHygiene [ allow ] [] false) ([], []) "a narrower lane cannot say"
        ]
    ]