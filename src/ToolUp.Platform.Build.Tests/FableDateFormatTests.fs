// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

/// No browser-compiled source prints a date with a one-letter format Fable
/// refuses.
///
/// Fable's date printing (`fable-library`, `Date.js`) takes the one-letter
/// formats `D`, `d`, `T`, `t`, `O` and `o`. Any other one compiles, and then
/// throws "Unrecognized Date print format" when the page draws it, so no build
/// catches it. This is a text scan: it cannot tell a date from a number, so a
/// number printed with one of these letters is listed in `numberSites`.
module ToolUp.Platform.Build.Tests.FableDateFormatTests

open System
open System.IO
open System.Text.RegularExpressions
open Expecto

let private repoRoot =
    let rec walkUp (dir: DirectoryInfo) =
        if isNull (box dir) then
            None
        elif File.Exists(Path.Combine(dir.FullName, "ToolUp.Forge.sln")) then
            Some dir.FullName
        else
            walkUp dir.Parent

    match walkUp (DirectoryInfo AppContext.BaseDirectory) with
    | Some root -> root
    | None -> failwith "could not locate the repo root (ToolUp.Forge.sln); the scan would be vacuously green"

/// The one-letter date formats .NET knows and Fable does not print, as an
/// argument of `ToString` (on one line or several) or as the format of an
/// interpolated or composite hole.
let private refused =
    Regex(@"ToString\s*\(?\s*@?""([FfGgMmRrsUuYy])""|\{[^{}""\r\n]*:([FfGgMmRrsUuYy])\}", RegexOptions.Compiled)

/// (line, format) for every refused format in `source`, comment lines aside.
let private scan (source: string) : (int * string) list = [
    let lines = source.Split '\n'

    for m in refused.Matches source do
        let line = 1 + (source.AsSpan(0, m.Index).Count '\n')

        if not (lines[line - 1].TrimStart().StartsWith("//", StringComparison.Ordinal)) then
            yield line, m.Groups[1].Value + m.Groups[2].Value
]

/// Sites whose value is a number, which Fable's number printing handles:
/// (file, format) and how many.
let private numberSites =
    Map.ofList [ ("src/ToolUp.AI.Wire/JsonEncode.fs", "R"), 2 ]

/// The frozen copies of the pages as they shipped before their Fuaran-UI
/// trees, read word for word by the parity tests. The SDK mounts none of them.
let private frozenReferences =
    set [ "src/ToolUp.AI.Client.Tests/FelizReferenceViews.fs" ]

let private relative (path: string) =
    Path.GetRelativePath(repoRoot, path).Replace('\\', '/')

let private skipped =
    set [ "bin"; "obj"; "node_modules"; "output"; "fable_modules" ]

/// The files under `dir` with extension `ext`, never entering a build folder.
let rec private files (ext: string) (dir: string) : seq<string> = seq {
    yield!
        Directory.EnumerateFiles dir
        |> Seq.filter (fun f -> f.EndsWith(ext, StringComparison.Ordinal))

    for sub in Directory.EnumerateDirectories dir do
        if not (skipped.Contains(Path.GetFileName sub)) then
            yield! files ext sub
}

/// Every source Fable compiles: the sources of each project that ships them
/// under `fable/`, and any other source that opens Feliz or a Fable namespace
/// (samples, templates and the client test harness).
let private browserSources () : (string * string) list =
    let under (top: string) (ext: string) = files ext (Path.Combine(repoRoot, top))

    let tops = [ "src"; "samples"; "templates"; "tests" ]

    let shipped =
        tops
        |> Seq.collect (fun top -> under top ".fsproj")
        |> Seq.filter (fun p -> (File.ReadAllText p).Contains("PackagePath=\"fable", StringComparison.Ordinal))
        |> Seq.map (fun p -> Path.GetDirectoryName p + string Path.DirectorySeparatorChar)
        |> List.ofSeq

    tops
    |> Seq.collect (fun top -> under top ".fs")
    |> Seq.map (fun path -> path, File.ReadAllText path)
    |> Seq.filter (fun (path, text) ->
        shipped
        |> List.exists (fun dir -> path.StartsWith(dir, StringComparison.Ordinal))
        || Regex.IsMatch(text, @"(?m)^\s*open (Feliz|Fable)\b"))
    |> Seq.map (fun (path, text) -> relative path, text)
    |> List.ofSeq

[<Tests>]
let tests =
    testList "Fable date formats" [
        test "no browser-compiled source uses a one-letter date format Fable refuses" {
            let sources = browserSources ()

            // Guards the scan itself: a client file and a shared one.
            let names = sources |> List.map fst |> Set.ofList
            Expect.contains names "src/ToolUp.Platform.Client/Client/WebhookAdminUI.fs" "the client tier is read"
            Expect.contains names "src/ToolUp.Platform.Core/Shared/WebhookTypes.fs" "the shared types are read"

            let found =
                sources
                |> List.filter (fun (file, _) -> not (frozenReferences.Contains file))
                |> List.collect (fun (file, text) -> scan text |> List.map (fun (line, f) -> file, line, f))

            let offenders =
                found
                |> List.groupBy (fun (file, _, f) -> file, f)
                |> List.filter (fun (site, hits) ->
                    hits.Length <> (numberSites |> Map.tryFind site |> Option.defaultValue 0))
                |> List.collect snd
                |> List.map (fun (file, line, f) -> sprintf "  %s:%d  \"%s\"" file line f)

            if not offenders.IsEmpty then
                failtestf
                    "one-letter date formats that compile under Fable and throw in the browser; spell the format out (`yyyy-MM-dd HH:mm`), or list the site in `numberSites` if the value is a number:\n%s"
                    (String.Join("\n", offenders))
        }

        test "the scan sees a call, a multi-line call and an interpolated hole" {
            let source =
                "let a = at.ToString(\"u\")\n"
                + "let b = at.ToString\n            \"g\"\n"
                + "let c = $\"seen {at:s}\"\n"
                + "// at.ToString(\"u\") in a comment\n"
                + "let d = at.ToString \"o\" + id.ToString \"N\" + at.ToString \"yyyy-MM-dd\"\n"

            Expect.equal (scan source) [ 1, "u"; 2, "g"; 4, "s" ] "the three refused formats and no other"
        }
    ]