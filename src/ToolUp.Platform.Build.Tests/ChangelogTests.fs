// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Build.Tests.ChangelogTests

open System.IO
open System.Reflection
open Expecto
open ToolUp.Forge
open ToolUp.Forge.Changelog

// ─── Phase 262 — the generated CHANGELOG ──────────────────────────────
//
// `Changelog` runs at a release, against fifty tags and a git history.
// This pack runs on every commit against strings, and it is where the
// renderer's rules are decided: a fixture diff renders a section with
// Added, Changed and Removed each represented; a member removed and added
// under one name pairs into ONE Changed line rather than two; the render
// is a pure function of its inputs (twice over the same data is
// byte-identical, and so is the same data in a different order); a list
// past its cap ends with the diff that shows the rest; and the two
// whole-package cases collapse to one line each. The last group pins the
// COMMITTED `CHANGELOG.md` as the generator's own — a hand edit reddens
// here rather than being silently regenerated away at the next release.
// Same split, and same reason, as Phase 260's `SemVerBumpTests`: the
// module is source-linked from the repo root, not copied, so the target
// and these proofs cannot come to different conclusions.
//
// Zero shipped code: test tier plus a repo-root build file (GP 13).

/// Repo root (`toolup-forge`) from the running test assembly, the same
/// walk `SemVerBumpTests` and `V1ReadinessTests` use.
let private repoRoot () =
    let assemblyDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location)

    Path.GetFullPath(Path.Combine(assemblyDir, "..", "..", "..", "..", ".."))

// ─── Fixtures ─────────────────────────────────────────────────────────

let private oldSig = "Demo.T.Alpha(System.String) : System.Int32"
let private newSig = "Demo.T.Alpha(System.String, System.Boolean) : System.Int32"
let private gone = "Demo.T.Beta() : System.String"
let private fresh = "Demo.T.Gamma : System.Int32 { get }"

/// One package that moved in every way at once: `Alpha` retyped, `Beta`
/// removed, `Gamma` added.
let private mixed: SemVerBump.PackageChange = {
    Package = "Demo.Mixed"
    Class = SemVerBump.Breaking
    Removed = [ oldSig; gone ]
    Added = [ newSig; fresh ]
    Withdrawn = false
    Introduced = false
}

let private release (entries: PackageEntry list) (docs: string list) : Release = {
    Version = "0.2.0"
    Tag = Some "v0.2.0"
    Date = Some "2026-01-02"
    Since = Some "v0.1.0"
    Surface = Baselines entries
    MigrationDocs = docs
    Notes = []
    Groups = []
}

let private renderOne (r: Release) = renderRelease defaultLimits r

let private linesOf (text: string) =
    text.Replace("\r\n", "\n").Split('\n') |> List.ofArray

// ─── Tests ────────────────────────────────────────────────────────────

let tests =
    testList "Phase 262 — generated CHANGELOG" [

        testList "member identity" [
            testCase "a method's key is its name up to the parameter list"
            <| fun () -> Expect.equal (memberKey oldSig) "Demo.T.Alpha" "method key"

            testCase "a property's key is its name up to the type annotation"
            <| fun () -> Expect.equal (memberKey fresh) "Demo.T.Gamma" "property key"

            testCase "a type token's key drops the (class) and (obsolete) markers"
            <| fun () ->
                Expect.equal (memberKey "Demo.T (class)") "Demo.T" "class"
                Expect.equal (memberKey "Demo.T (class)  (obsolete)") "Demo.T" "obsolete class"

            testCase "a generic method keeps its arity suffix in the key"
            <| fun () -> Expect.equal (memberKey "Demo.T.Map`2(A, B) : C") "Demo.T.Map`2" "arity"
        ]

        testList "pairing into Changed" [
            testCase "a member removed and added under one name is ONE signature change"
            <| fun () ->
                let e = entryOf mixed

                Expect.equal
                    e.Changed
                    [
                        {
                            Key = "Demo.T.Alpha"
                            Before = oldSig
                            After = newSig
                        }
                    ]
                    "changed"

                Expect.equal e.Removed [ gone ] "what did not pair stays removed"
                Expect.equal e.Added [ fresh ] "what did not pair stays added"

            testCase "the entry is the same whatever order the tokens arrived in"
            <| fun () ->
                let reversed = {
                    mixed with
                        Removed = List.rev mixed.Removed
                        Added = List.rev mixed.Added
                }

                Expect.equal (entryOf reversed) (entryOf mixed) "order-insensitive"

            testCase "an obsolete marker beside an unchanged token is an addition, not a change"
            <| fun () ->
                // Phase 258's renderer emits the marker as a SEPARATE line; the
                // member's own token stays, so nothing pairs.
                let e =
                    entryOf {
                        mixed with
                            Removed = []
                            Added = [ "Demo.T (class)  (obsolete)" ]
                    }

                Expect.isEmpty e.Changed "no change"
                Expect.equal e.Added [ "Demo.T (class)  (obsolete)" ] "the marker is added"

            testCase "two overloads that both moved report as two changes, not four lines"
            <| fun () ->
                let e =
                    entryOf {
                        mixed with
                            Removed = [ "Demo.T.F(A) : R"; "Demo.T.F(A, B) : R" ]
                            Added = [ "Demo.T.F(A2) : R"; "Demo.T.F(A2, B2) : R" ]
                    }

                Expect.equal e.Changed.Length 2 "two changes"
                Expect.isEmpty e.Removed "nothing left removed"
                Expect.isEmpty e.Added "nothing left added"

            testCase "vacuity: an unchanged package yields an empty entry"
            <| fun () ->
                let e =
                    entryOf {
                        mixed with
                            Removed = []
                            Added = []
                            Class = SemVerBump.Unchanged
                    }

                Expect.isEmpty e.Changed "no changed"
                Expect.isEmpty e.Removed "no removed"
                Expect.isEmpty e.Added "no added"
        ]

        testList "a section from a fixture diff" [
            let section =
                renderOne (release [ entryOf mixed ] [ "docs/migrations/0.2.0-alpha-widening.md" ])

            testCase "Added, Changed and Removed are each represented"
            <| fun () ->
                let ls = linesOf section
                Expect.contains ls "### Added" "Added heading"
                Expect.contains ls "### Changed" "Changed heading"
                Expect.contains ls "### Removed" "Removed heading"
                Expect.contains ls ("  - `" + fresh + "`") "the added member"
                Expect.contains ls ("  - `" + gone + "`") "the removed member"

                Expect.contains
                    ls
                    (sprintf "  - `Demo.T.Alpha` — `%s` → `%s`" oldSig newSig)
                    "the change as before → after"

            testCase "the heading carries the version and the tag's date"
            <| fun () -> Expect.stringStarts section "## [0.2.0] — 2026-01-02\n" "heading"

            testCase "the summary line carries the complete counts and the lockstep class"
            <| fun () ->
                Expect.contains
                    (linesOf section)
                    "_Surface since `v0.1.0`: **breaking** — 1 package moved; 1 member added, 1 member changed, 1 member removed._"
                    "summary"

            testCase "the migration note is linked, ahead of the lists"
            <| fun () ->
                let ls = linesOf section

                Expect.contains ls "- [0.2.0-alpha-widening](docs/migrations/0.2.0-alpha-widening.md)" "link"

                Expect.isLessThan
                    (List.findIndex ((=) "Migration notes:") ls)
                    (List.findIndex ((=) "### Added") ls)
                    "notes come first"

            testCase "an additive-only section carries no Changed or Removed heading"
            <| fun () ->
                let s =
                    renderOne (
                        release [
                            entryOf {
                                mixed with
                                    Removed = []
                                    Added = [ fresh ]
                                    Class = SemVerBump.Additive
                            }
                        ] []
                    )

                let ls = linesOf s
                Expect.contains ls "### Added" "Added"
                Expect.isFalse (List.contains "### Changed" ls) "no Changed"
                Expect.isFalse (List.contains "### Removed" ls) "no Removed"
                Expect.stringContains s "**additive**" "class"
        ]

        testList "one section per version group that moved" [
            let line group shippedAt lockstep packages = {
                Group = group
                ShippedAt = shippedAt
                Lockstep = lockstep
                Packages = Set.ofList packages
            }

            let core = {
                mixed with
                    Package = "ToolUp.Platform.Core"
            }

            let sink = {
                mixed with
                    Package = "ToolUp.AuditSinks.Cef"
            }

            let grouped =
                renderOne {
                    release [ entryOf sink; entryOf core ] [] with
                        Groups = [
                            line "audit-sinks" "0.40.0" false [ "ToolUp.AuditSinks.Cef" ]
                            line "core" "0.39.1" true [ "ToolUp.Platform.Core" ]
                            line "storage" "0.39.0" false [ "ToolUp.Storage.AwsS3" ]
                        ]
                }

            testCase "each moved group is headed by its id and the version it shipped at, core first"
            <| fun () ->
                let ls = linesOf grouped
                let coreAt = List.findIndex ((=) "### `core` 0.39.1") ls
                let sinksAt = List.findIndex ((=) "### `audit-sinks` 0.40.0") ls
                Expect.isLessThan coreAt sinksAt "the lockstep line leads"
                Expect.contains ls "#### Removed" "a group's lists sit one level below its heading"

            testCase "a group whose packages did not move has no section"
            <| fun () -> Expect.isFalse (grouped.Contains "`storage`") "storage did not move"

            testCase "a release from before groups renders as the one line it was"
            <| fun () ->
                let ls = linesOf (renderOne (release [ entryOf sink; entryOf core ] []))
                Expect.contains ls "### Removed" "the ungrouped headings are unchanged"
                Expect.isFalse (ls |> List.exists (fun l -> l.StartsWith "#### ")) "no group level"
        ]

        testList "idempotence" [
            testCase "rendering the same data twice is byte-identical"
            <| fun () ->
                let r = release [ entryOf mixed ] [ "docs/migrations/x.md" ]
                Expect.equal (render defaultLimits [ r ]) (render defaultLimits [ r ]) "same bytes"

            testCase "packages and docs in a different order render the same bytes"
            <| fun () ->
                let other =
                    entryOf {
                        mixed with
                            Package = "Demo.Aardvark"
                            Removed = []
                            Class = SemVerBump.Additive
                    }

                let a =
                    release [ entryOf mixed; other ] [ "docs/migrations/b.md"; "docs/migrations/a.md" ]

                let b =
                    release [ other; entryOf mixed ] [ "docs/migrations/a.md"; "docs/migrations/b.md" ]

                Expect.equal (renderOne a) (renderOne b) "order-insensitive"

            testCase "the whole file opens with the pinned header and ends with one newline"
            <| fun () ->
                let doc = render defaultLimits [ release [ entryOf mixed ] [] ]
                Expect.stringStarts doc header "header"
                Expect.stringEnds doc "\n" "trailing newline"
                Expect.isFalse (doc.EndsWith "\n\n") "exactly one"
        ]

        testList "caps and whole-package cases" [
            testCase "an Added list past its cap ends with the diff that shows the rest"
            <| fun () ->
                let many = [ for i in 1..25 -> sprintf "Demo.T.M%02d() : R" i ]

                let s =
                    renderOne (
                        release [
                            entryOf {
                                mixed with
                                    Removed = []
                                    Added = many
                                    Class = SemVerBump.Additive
                            }
                        ] []
                    )

                let ls = linesOf s
                Expect.contains ls "- `Demo.Mixed` — 25 members:" "complete count"

                Expect.contains
                    ls
                    "  - … and 5 more — `git diff v0.1.0 v0.2.0 -- api-baselines/Demo.Mixed.approved.txt`"
                    "the rest"

                Expect.isFalse (List.contains "  - `Demo.T.M25() : R`" ls) "past the cap is not listed"

            testCase "a Removed list under its cap is listed in full"
            <| fun () ->
                let many = [ for i in 1..30 -> sprintf "Demo.T.M%02d() : R" i ]

                let s =
                    renderOne (
                        release [
                            entryOf {
                                mixed with
                                    Removed = many
                                    Added = []
                            }
                        ] []
                    )

                let ls = linesOf s
                Expect.contains ls "  - `Demo.T.M30() : R`" "the thirtieth"
                Expect.isFalse (ls |> List.exists (fun l -> l.Contains "… and")) "nothing truncated"

            testCase "a new package is one line with its member count, under Added"
            <| fun () ->
                let s =
                    renderOne (
                        release [
                            entryOf {
                                mixed with
                                    Removed = []
                                    Added = [ fresh; newSig ]
                                    Introduced = true
                                    Class = SemVerBump.Additive
                            }
                        ] []
                    )

                let ls = linesOf s
                Expect.contains ls "- `Demo.Mixed` — new package (2 public members)" "one line"
                Expect.isFalse (List.contains ("  - `" + fresh + "`") ls) "members not listed"
                Expect.stringContains s "1 package new" "counted in the summary"

            testCase "a withdrawn package is one line naming the PackageReference, under Removed"
            <| fun () ->
                let s =
                    renderOne (
                        release [
                            entryOf {
                                mixed with
                                    Removed = [ gone; oldSig ]
                                    Added = []
                                    Withdrawn = true
                            }
                        ] []
                    )

                Expect.stringContains
                    s
                    "- `Demo.Mixed` — package withdrawn (2 public members); a consumer must drop the `PackageReference` before raising its pin"
                    "one line"

                Expect.stringContains s "**breaking**" "a withdrawal is breaking"

            testCase "a release that predates the baselines says so"
            <| fun () ->
                let s =
                    renderOne {
                        release [] [] with
                            Surface = NoBaselines
                    }

                Expect.stringContains s "_No public-API baselines were recorded at this release" "says so"
                Expect.isFalse (s.Contains "### ") "no lists"

            testCase "a release with baselines and no movement says that instead"
            <| fun () ->
                let s = renderOne (release [] [])
                Expect.stringContains s "_No public-surface change since `v0.1.0`._" "no change"

            testCase "the draft is headed unreleased and carries no date"
            <| fun () ->
                let many = [ for i in 1..25 -> sprintf "Demo.T.M%02d() : R" i ]

                let s =
                    renderOne {
                        release [ entryOf { mixed with Added = many } ] [] with
                            Tag = None
                            Date = None
                            Version = "0.3.0"
                    }

                Expect.stringStarts s "## [0.3.0] — unreleased\n" "heading"

                Expect.stringContains
                    s
                    "… and 5 more — `git diff v0.1.0 -- api-baselines/Demo.Mixed.approved.txt`"
                    "the diff hint has one side — the working tree is the other"
        ]

        testList "migration-doc attribution" [
            let tree = [
                "docs/migrations/0.2.0-alpha-widening.md"
                "docs/migrations/0.1.x-line-note.md"
                "docs/migrations/0.9.0-never-tagged.md"
                "docs/migrations/257-scorecard.md"
                "docs/migrations/inputs-pane-width.md"
            ]

            let released = [ "0.1.0"; "0.1.1"; "0.2.0" ]

            testCase "a doc claims the version its name carries"
            <| fun () ->
                Expect.equal (claimedVersion "docs/migrations/0.2.0-alpha-widening.md") (Some "0.2.0") "exact"
                Expect.equal (claimedVersion "docs/migrations/0.1.x-line-note.md") (Some "0.1.x") "line"
                Expect.equal (claimedVersion "docs/migrations/257-scorecard.md") None "phase number"
                Expect.equal (claimedVersion "docs/migrations/inputs-pane-width.md") None "subject"

            testCase "a release links the docs that claim it and the version-less docs its interval introduced"
            <| fun () ->
                Expect.equal
                    (docsForRelease "0.2.0" released tree [ "docs/migrations/257-scorecard.md" ])
                    [
                        "docs/migrations/0.2.0-alpha-widening.md"
                        "docs/migrations/257-scorecard.md"
                    ]
                    "claimed + introduced"

            testCase "an x-line claim attaches to every release on that line"
            <| fun () ->
                Expect.equal (docsForRelease "0.1.1" released tree []) [ "docs/migrations/0.1.x-line-note.md" ] "0.1.1"
                Expect.equal (docsForRelease "0.1.0" released tree []) [ "docs/migrations/0.1.x-line-note.md" ] "0.1.0"

            testCase "a doc claiming ANOTHER release is left to that release even when this interval introduced it"
            <| fun () ->
                Expect.equal
                    (docsForRelease "0.2.0" released tree [ "docs/migrations/0.1.x-line-note.md" ])
                    [ "docs/migrations/0.2.0-alpha-widening.md" ]
                    "not stolen"

            testCase "a claim no release answers to falls back to the interval that introduced it"
            <| fun () ->
                Expect.equal
                    (docsForRelease "0.2.0" released tree [ "docs/migrations/0.9.0-never-tagged.md" ])
                    [
                        "docs/migrations/0.2.0-alpha-widening.md"
                        "docs/migrations/0.9.0-never-tagged.md"
                    ]
                    "orphan attributed"

            testCase "the result is distinct and ordinal-sorted whatever the input order"
            <| fun () ->
                let a =
                    docsForRelease "0.2.0" released (List.rev tree) [
                        "docs/migrations/257-scorecard.md"
                        "docs/migrations/257-scorecard.md"
                    ]

                let b = docsForRelease "0.2.0" released tree [ "docs/migrations/257-scorecard.md" ]
                Expect.equal a b "same"
        ]

        testList "release notes" [
            let note path line =
                match parseReleaseNote path line with
                | Ok n -> n
                | Error e -> failtestf "expected a note: %s" e

            let alpha =
                note "release-notes/900.md" "- 900 (next release): additive — alpha arrives.\n"

            let beta =
                note "release-notes/1200.md" "- 1200 (0.2.0): breaking (rides the draft) — beta goes.\n"

            let named =
                note "release-notes/a-slug.md" "- a-slug (next release): none — nothing moves.\n"

            testCase "a section lists its notes word for word, before the surface"
            <| fun () ->
                let ls =
                    linesOf (
                        renderOne {
                            release [ entryOf mixed ] [] with
                                Notes = [ alpha; beta ]
                        }
                    )

                let at line = List.findIndex ((=) line) ls
                Expect.isLessThan (at "Release notes:") (at alpha.Line) "under their own line"
                Expect.equal (at beta.Line) (at alpha.Line + 1) "in the order given"
                Expect.isLessThan (at beta.Line) (at "### Added") "ahead of the member lists"

            testCase "a release with no notes renders with no trace of them"
            <| fun () ->
                Expect.isFalse
                    ((renderOne (release [ entryOf mixed ] [])).Contains "Release notes")
                    "a section from before the folder is unchanged"

            testCase "the order is the file name's number, then its name, whatever order they arrive in"
            <| fun () ->
                let second =
                    note "release-notes/900-more.md" "- 900 (next release): none — a second note.\n"

                for arrived in [ [ named; beta; second; alpha ]; [ alpha; second; named; beta ] ] do
                    Expect.equal
                        (orderReleaseNotes arrived |> List.map _.Path)
                        [
                            "release-notes/900-more.md"
                            "release-notes/900.md"
                            "release-notes/1200.md"
                            "release-notes/a-slug.md"
                        ]
                        "900 sorts before 1200, and a name with no number is last"

            testCase "an interval adds what the release before it did not carry, a reused name included"
            <| fun () ->
                let rewritten =
                    note alpha.Path "- 900 (next release): none — another change, after the release.\n"

                Expect.equal (releaseNotesAdded [ alpha; beta ] [ alpha; beta; named ]) [ named ] "only the new one"
                Expect.equal (releaseNotesAdded [ alpha ] [ rewritten ]) [ rewritten ] "same file, other words"

            testCase "a file that is not one line of the form is refused by name"
            <| fun () ->
                for path, text in
                    [
                        "release-notes/1.md", ""
                        "release-notes/1.md", "- 1 (next release): additive — a.\n- 2 (next release): none — b.\n"
                        "release-notes/1.md", "- 1 (next release): minor — an unknown class.\n"
                        "release-notes/1.md", "- 1 (next release): additive - a hyphen, not a dash.\n"
                        "release-notes/1.md", "1 (next release): additive — no bullet.\n"
                        "release-notes/1.txt", "- 1 (next release): additive — not markdown.\n"
                    ] do
                    match parseReleaseNote path text with
                    | Ok n -> failtestf "accepted %A" n
                    | Error e -> Expect.stringContains e path "names the file"

            testCase "the committed notes are all notes, and the README is not read as one"
            <| fun () ->
                let folder = Path.Combine(repoRoot (), ReleaseNotesFolder)
                Expect.isTrue (File.Exists(Path.Combine(folder, "README.md"))) "the folder states its format"

                let refusals =
                    Directory.GetFiles(folder, "*", SearchOption.AllDirectories)
                    |> Array.map (fun p -> Path.GetRelativePath(repoRoot (), p).Replace('\\', '/'))
                    |> Array.filter ((<>) (ReleaseNotesFolder + "/README.md"))
                    |> Array.choose (fun p ->
                        if not (isReleaseNote p) then
                            Some(sprintf "%s is below a sub-folder; notes sit directly in the folder" p)
                        else
                            match parseReleaseNote p (File.ReadAllText(Path.Combine(repoRoot (), p))) with
                            | Ok _ -> None
                            | Error e -> Some e)

                Expect.isEmpty refusals "every file is a note"

            testCase "DRAFT-NOTES.md is closed: a note added there is moved to a file of its own"
            <| fun () ->
                let notes =
                    linesOf (File.ReadAllText(Path.Combine(repoRoot (), "DRAFT-NOTES.md")))
                    |> List.filter _.StartsWith("- ")

                Expect.equal
                    notes.Length
                    426
                    "the list holds the notes released up to 0.54.0 and takes no more; write `release-notes/<phase>.md` (release-notes/README.md)"
        ]

        testList "the committed CHANGELOG.md" [
            testCase "is the generator's own — it opens with the pinned header"
            <| fun () ->
                let path = Path.Combine(repoRoot (), "CHANGELOG.md")
                Expect.isTrue (File.Exists path) "CHANGELOG.md is committed at the repo root"
                let text = File.ReadAllText(path).Replace("\r\n", "\n")
                Expect.stringStarts text header "generated header"
                Expect.stringContains text "\n## [" "at least one release section"

            testCase "carries the released sections only — the draft is rendered on demand, never committed"
            <| fun () ->
                let text =
                    File.ReadAllText(Path.Combine(repoRoot (), "CHANGELOG.md")).Replace("\r\n", "\n")

                let draftHeadings =
                    linesOf text
                    |> List.filter (fun l -> l.StartsWith "## [" && l.EndsWith "— unreleased")

                Expect.isEmpty
                    draftHeadings
                    "an `unreleased` section in the tracked file is the per-change form every concurrent landing conflicted on; `-- Changelog --draft` prints it instead"

            testCase "carries no section for a withdrawn tag"
            <| fun () ->
                let headings =
                    linesOf (File.ReadAllText(Path.Combine(repoRoot (), "CHANGELOG.md")))
                    |> List.filter (fun l -> l.StartsWith "## [")

                for tag, _ in withdrawnTags do
                    let heading = sprintf "## [%s]" (tag.TrimStart 'v')

                    Expect.isFalse
                        (headings |> List.exists (fun l -> l.StartsWith heading))
                        (sprintf "%s was never published, so its interval belongs to the next tag" tag)
        ]

        testList "tags that are not releases" [
            testCase "a withdrawn tag leaves the release line, and the order of the rest is kept"
            <| fun () ->
                let line = [ "v0.1.0", 1; "v0.1.1", 2; "v0.2.0", 3 ]

                Expect.equal
                    (publishedTags [ "v0.1.1", "refused at publish" ] line)
                    [ "v0.1.0", 1; "v0.2.0", 3 ]
                    "the next tag's interval now starts at the release before the withdrawn one"

            testCase "with nothing withdrawn the release line is unchanged"
            <| fun () ->
                let line = [ "v0.1.0", 1; "v0.2.0", 2 ]
                Expect.equal (publishedTags [] line) line "unchanged"

            testCase "every withdrawn tag says why"
            <| fun () ->
                for tag, reason in withdrawnTags do
                    Expect.isTrue (tag.StartsWith "v") (sprintf "%s is a release-tag name" tag)
                    Expect.isNotEmpty (reason.Trim()) (sprintf "%s carries its reason" tag)
        ]

        // The tracked file is rendered at release instead of by each change.
        // That is only safe if dropping the draft moves no released byte, and
        // if the section a release renders is the one the draft showed: the
        // former per-change regeneration and the release render then produce
        // the same released file, which is what the first two cases pin over
        // a fixture release line. The third pins where the render now runs.
        testList "rendered at release" [
            let older = {
                release [ entryOf mixed ] [ "docs/migrations/0.2.0-alpha-widening.md" ] with
                    Version = "0.2.0"
            }

            let oldest = {
                release [] [] with
                    Version = "0.1.0"
                    Tag = Some "v0.1.0"
                    Date = Some "2026-01-01"
                    Since = None
                    Surface = NoBaselines
            }

            let pending = {
                release [ entryOf { mixed with Package = "Demo.Next" } ] [ "docs/migrations/257-scorecard.md" ] with
                    Version = "0.3.0"
                    Tag = None
                    Date = None
                    Since = Some "v0.2.0"
            }

            let released = [ older; oldest ]

            testCase "the former per-change file is the draft section over the release render, byte for byte"
            <| fun () ->
                let perChange = render defaultLimits (pending :: released)
                let atRelease = render defaultLimits released

                Expect.equal
                    perChange
                    (header + renderRelease defaultLimits pending + atRelease.Substring header.Length)
                    "dropping the draft section moves no released byte"

            testCase "a tagged release renders the section its draft showed, under a dated heading"
            <| fun () ->
                let asDraft = renderRelease defaultLimits pending

                let asRelease =
                    renderRelease defaultLimits {
                        pending with
                            Tag = Some "v0.3.0"
                            Date = Some "2026-02-03"
                    }

                let body (s: string) = s.Substring(s.IndexOf '\n')

                Expect.stringStarts asRelease "## [0.3.0] — 2026-02-03\n" "the release heading carries the tag's date"
                Expect.stringStarts asDraft "## [0.3.0] — unreleased\n" "the draft heading carries none"
                Expect.equal (body asRelease) (body asDraft) "everything below the heading is the same bytes"

                // The release render at the tag is the former per-change
                // render of the tagged tree: there the draft is empty, so
                // both are `render` over the same release line.
                let tagged = {
                    pending with
                        Tag = Some "v0.3.0"
                        Date = Some "2026-02-03"
                }

                Expect.equal
                    (render defaultLimits (tagged :: released))
                    (header + asRelease + (render defaultLimits released).Substring header.Length)
                    "the new section lands on top of the released file unchanged"

            testCase "the publish workflow renders the CHANGELOG on the tag, before the pack, and keeps it"
            <| fun () ->
                let path = Path.Combine(repoRoot (), ".github", "workflows", "publish-nuget.yml")
                Expect.isTrue (File.Exists path) "publish-nuget.yml is committed"
                let lines = File.ReadAllLines path |> List.ofArray

                let indexOf (needle: string) =
                    lines |> List.tryFindIndex (fun l -> l.Contains needle)

                match indexOf "Build.fsproj -- Changelog", indexOf "Build.fsproj -- Publish" with
                | Some render, Some publish ->
                    Expect.isLessThan render publish "the CHANGELOG is rendered before the pack"
                | None, _ -> failtest "publish-nuget.yml does not run the Changelog target"
                | _, None -> failtest "publish-nuget.yml does not run the Publish target"

                Expect.isTrue
                    (lines |> List.exists (fun l -> l.Trim() = "name: changelog"))
                    "the rendered file is uploaded as the run's `changelog` artefact"

                Expect.isTrue
                    (lines |> List.exists (fun l -> l.Trim() = "path: CHANGELOG.md"))
                    "the artefact is the rendered CHANGELOG.md"
        ]
    ]