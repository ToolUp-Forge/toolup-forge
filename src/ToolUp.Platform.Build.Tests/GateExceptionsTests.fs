// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

/// The census of the gate's held lists: `gate-exceptions.json` parses with
/// every section its gates read, no row names a file that is gone, and no
/// row excuses more sites than its file holds. Each arm is first shown red
/// over a fixture tree, then held over the real one. `GateExceptions.fs` is
/// source-linked from the repository root, so the `VerifyScopeLiterals`
/// target and these proofs run one implementation.
module ToolUp.Platform.Build.Tests.GateExceptionsTests

open System.IO
open Expecto
open ToolUp.Platform.Testing
open ToolUp.Forge
open ToolUp.Forge.GateExceptions

let private repoRoot = GateReadsCensusTests.repoRoot

let private recordText (rows: string) =
    sprintf """{ "kind": "gateExceptions", "gates": { "VerifyScopeLiterals": [ %s ] } }""" rows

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

[<Tests>]
let tests =
    testList "GateExceptions" [
        testList "the record parses" [
            testCase "the committed record parses with every section its gates read, and no other"
            <| fun () ->
                match read repoRoot with
                | Ok(Some record) ->
                    Expect.equal (record |> Map.keys |> List.ofSeq) sections "the record's sections"
                    Expect.isNonEmpty (section ScopeLiteralsSection record) "the scope-literal section is empty"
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
    ]