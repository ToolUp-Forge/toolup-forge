// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

/// Whether this repository's Fuaran substrate floors resolve beside the newest
/// PUBLISHED Fuaran.UI release.
///
/// **The defect this decides.** The ToolUp packages depend on published Fuaran
/// substrate packages (`Fuaran.Core.*`, `Fuaran.Compute.*`). So does the Fuaran-UI
/// tier a consumer renders its pages with. NuGet resolves one version of each id
/// for the whole graph, the highest floor any package declares, so when this
/// repository's floor on a substrate package is AHEAD of the floor the published
/// UI tier was built against, every consumer composing both gets the newer
/// substrate underneath a UI tier compiled against the older one. Pre-1.0, a
/// minor release of the substrate may remove what the UI tier calls, and the
/// consumer fails to build: on .NET with FS0193 (`… did not contain 'Row'`), and in
/// its Fable client, which compiles the UI tier's sources against the substrate it
/// resolved. This repository's own build can never see it, because it compiles its
/// Fuaran consumption only against itself.
///
/// **The family is the producing repository.** Fuaran repositories release their
/// packages in lockstep, so a floor moves per producing repository, and that
/// repository is the FAMILY. It is read from explicit data (`Producers`), each entry
/// taken from the package's nuspec repository url on nuget.org, never inferred from
/// the id: one id prefix can span several repositories on separate version lines
/// (`Fuaran.Compute.DataFrame` ships from the compute core, `Fuaran.Compute.Solvers`
/// from the compute mathematics). A `Fuaran.*` id the data does not place is a
/// refusal naming it, wherever the rule meets it: a pin, a snapshot floor, a
/// restore graph.
///
/// **The rule.** For each family this repository pins, its floor is compared with
/// the LOWEST floor any package of the snapshotted UI release declares in that
/// family (the one built against the oldest substrate):
///
/// - ahead across a breaking boundary (a minor below 1.0, a major from 1.0) is a
///   REFUSAL, unless an open lead is declared for exactly that family and floor;
/// - ahead within one compatibility range is a WARNING;
/// - the UI tier ahead across a breaking boundary is a WARNING (this repository was
///   compiled against the older substrate; the co-build probe is the arbiter);
/// - a family the UI tier does not depend on is out of scope.
///
/// Two more refusals keep the inputs honest: an open lead no verdict needed (the UI
/// tier caught up, or the floor it was declared for moved), and a pinned Fuaran.UI
/// newer than the snapshotted release (the snapshot is stale).
///
/// **One substrate version per restore graph.** NuGet resolves one version per
/// package id, never per family, so a graph can hold two packages of one
/// substrate family at different versions when a dependency was built on an older
/// release. Every restore graph of every solution project (read from its
/// `project.assets.json`) holds each substrate family (`substrateFamilies`) at ONE
/// version; a second is a refusal naming the project, the package and both
/// versions. Two families of one id prefix may stand at different versions.
///
/// Pure and BCL-only, compiled into the build driver and source-linked into
/// `ToolUp.Platform.Build.Tests`, so the gate and its go-red proofs run one
/// implementation. The snapshot is read from a committed file and refreshed by a
/// named target; nothing here fetches (`standingOf` is handed the registry's answer).
module ToolUp.Forge.FuaranOneVersionPerFamily

open System
open System.Text.Json
open System.Text.RegularExpressions
open System.Xml.Linq

/// A package version's numeric core and its prerelease label.
type SemVer = {
    Major: int
    Minor: int
    Patch: int
    /// The prerelease label without its `-`, or "" for a release.
    Label: string
}

module SemVer =

    /// `1.2.3`, `1.2` (patch 0) or `1.2.3-label`; anything else is None.
    let tryParse (text: string) : SemVer option =
        if String.IsNullOrWhiteSpace text then
            None
        else
            let text = text.Trim()

            let core, label =
                match text.IndexOf '-' with
                | -1 -> text, ""
                | i -> text.Substring(0, i), text.Substring(i + 1)

            let parts = core.Split '.'

            let num (s: string) =
                match Int32.TryParse s with
                | true, n when n >= 0 -> Some n
                | _ -> None

            match parts |> Array.map num with
            | [| Some a; Some b |] ->
                Some {
                    Major = a
                    Minor = b
                    Patch = 0
                    Label = label
                }
            | [| Some a; Some b; Some c |] ->
                Some {
                    Major = a
                    Minor = b
                    Patch = c
                    Label = label
                }
            | _ -> None

    let text (v: SemVer) =
        let core = sprintf "%d.%d.%d" v.Major v.Minor v.Patch
        if v.Label = "" then core else core + "-" + v.Label

    /// Numeric order; a prerelease sorts below the release of the same core.
    let compare (a: SemVer) (b: SemVer) : int =
        match Operators.compare (a.Major, a.Minor, a.Patch) (b.Major, b.Minor, b.Patch) with
        | 0 ->
            match a.Label, b.Label with
            | "", "" -> 0
            | "", _ -> 1
            | _, "" -> -1
            | x, y -> String.CompareOrdinal(x, y) |> sign
        | c -> c

    /// Whether moving from `older` to `newer` crosses a boundary SemVer allows to
    /// break: a major, or below 1.0 a minor.
    let crossesBreakingBoundary (newer: SemVer) (older: SemVer) : bool =
        newer.Major <> older.Major || (newer.Major = 0 && newer.Minor <> older.Minor)

/// Whether `id` names a Fuaran package: the scope of every check here.
let isFuaranId (id: string) =
    id.StartsWith("Fuaran.", StringComparison.OrdinalIgnoreCase)

/// The producing repository of each Fuaran package, as nuget.org records it (the
/// nuspec's repository url). Data, never inference: a package this does not place
/// is refused by name, so a new package, or a prefix that comes to span a second
/// repository, is decided here once rather than guessed.
module Producers =

    /// Prefixes under which EVERY published id comes from one repository, checked
    /// against the registry's ids when this was written. The prefix is exact only
    /// for these; any other id is listed by itself in `byId`.
    let byPrefix = [
        "Fuaran.UI", "fuaran-dotnet"
        "Fuaran.MVU", "fuaran-mvu"
        "Fuaran.DB", "fuaran-db"
        "Fuaran.Facts", "fuaran-facts"
        "Fuaran.MethodCards", "fuaran-method-cards"
    ]

    /// Ids whose prefix spans more than one repository, each placed on its own.
    /// `Fuaran.Core` holds four ids the compute core ships, and `Fuaran.Compute`
    /// three repositories on separate version lines. `Fuaran.Program` is listed by
    /// id because two of its published ids record no repository.
    let byId = [
        for id in
            [
                "AiSurface"
                "Column"
                "Conformance"
                "ContentAddress"
                "CSharp"
                "Function"
                "Idl"
                "Idl.Cli"
                "Idl.Codegen"
                "Lease"
                "Observer"
                "OpStream"
                "OpStream.Dag"
                "Ops"
                "Projection"
                "Propagation"
                "Query"
                "Relation"
                "Text"
                "Tree"
                "Unit"
                "Validator"
                "Wire"
            ] do
            "Fuaran.Core." + id, "fuaran-core"
        for id in
            [
                "Core.Column.Ops"
                "Core.DataFrame"
                "Core.DataFrame.CSharp"
                "Core.DataFrame.Conformance"
            ] do
            "Fuaran." + id, "fuaran-core-compute"
        for id in
            [
                "ColumnOps"
                "Conformance"
                "DataFrame"
                "DataFrame.Describe"
                "PipelineQuery"
                "PipelineTree"
            ] do
            "Fuaran.Compute." + id, "fuaran-core-compute"
        for id in
            [
                "Describe"
                "Distributions"
                "Elementary"
                "LinearAlgebra"
                "Numbers"
                "Probability"
                "Queueing"
                "Regression"
                "Solvers"
                "VectorAlgebra"
            ] do
            "Fuaran.Compute." + id, "fuaran-compute-math"
        for id in [ "GeometricAlgebra"; "GeometricAlgebraOps" ] do
            "Fuaran.Compute." + id, "fuaran-compute-geometric-algebra"
        for id in [ ""; ".Bounded"; ".Runtime"; ".Server" ] do
            "Fuaran.Program" + id, "fuaran-program-dotnet"
    ]

    let private ids =
        byId |> List.map (fun (id, repo) -> id.ToLowerInvariant(), repo) |> Map.ofList

    /// The repository `id` ships from, or None where the data does not place it.
    let tryFind (id: string) : string option =
        match ids.TryFind(id.ToLowerInvariant()) with
        | Some repo -> Some repo
        | None ->
            byPrefix
            |> List.tryPick (fun (prefix, repo) ->
                if
                    String.Equals(id, prefix, StringComparison.OrdinalIgnoreCase)
                    || id.StartsWith(prefix + ".", StringComparison.OrdinalIgnoreCase)
                then
                    Some repo
                else
                    None)

/// The family an id belongs to: the repository that produces it, for a Fuaran
/// package the data places. None for any other id, and for a Fuaran package the
/// data does not place, which every check refuses by name.
let familyOf (id: string) : string option =
    if isFuaranId id then Producers.tryFind id else None

/// The family of the UI tier itself — compared as a release, never as a substrate.
[<Literal>]
let UiFamily = "fuaran-dotnet"

/// The Fuaran.UI tier packages the snapshot records: the node vocabulary, the chart
/// lowering this repository draws with, and the two renderers a consumer's pages
/// run on (browser and server).
let uiTierPackages = [
    "Fuaran.UI"
    "Fuaran.UI.Charts"
    "Fuaran.UI.Renderer"
    "Fuaran.UI.Renderer.Server"
]

/// One `Fuaran.*` version this repository pins.
type Pin = { Id: string; Version: string }

/// The newest published Fuaran.UI release, as the committed snapshot records it.
type UiSnapshot = {
    /// The Fuaran.UI release version every tier package below was read at.
    Release: string
    /// Tier package id -> its `Fuaran.*` dependency floors (id -> version).
    Packages: Map<string, Map<string, string>>
}

/// A deliberate lead, declared in `docs/platform/open-core-boundary.md`.
type Lead = {
    Family: string
    /// The floor this repository declares ahead.
    ForgeFloor: string
    /// The Fuaran.UI release it was declared against, and that release's floor.
    UiRelease: string
    UiFloor: string
    /// `None` while the lead is open; the closing Fuaran.UI release once closed.
    ClosedBy: string option
    /// The consumer shapes that break until it closes.
    BrokenShapes: string
}

/// The verdict vocabulary — one per compared family, plus the input checks.
type Verdict =
    /// At or behind the UI tier's floor, within one compatibility range.
    | Aligned of family: string * forge: string * ui: string
    /// Ahead within one compatibility range: resolves, compatible by SemVer.
    | AheadCompatible of family: string * forge: string * ui: string
    /// Ahead across a breaking boundary, with no lead declared.
    | AheadBreaking of family: string * forge: string * ui: string * release: string * ids: string list
    /// Ahead across a breaking boundary under an open declared lead.
    | AheadDeclared of family: string * forge: string * ui: string * lead: Lead
    /// The UI tier is ahead of this repository across a breaking boundary.
    | Behind of family: string * forge: string * ui: string
    /// An open lead no comparison needed.
    | LeadNotNeeded of lead: Lead * reason: string
    /// A pinned Fuaran.UI is newer than the snapshotted release.
    | SnapshotBehindPin of id: string * pinned: string * release: string
    /// A version that does not parse.
    | Unreadable of what: string * value: string
    /// A Fuaran package whose producing repository `Producers` does not record.
    | Unplaced of id: string * where: string

type Severity =
    | Pass
    | Warning
    | Refusal

let severity (verdict: Verdict) : Severity =
    match verdict with
    | Aligned _
    | AheadDeclared _ -> Pass
    | AheadCompatible _
    | Behind _ -> Warning
    | AheadBreaking _
    | LeadNotNeeded _
    | SnapshotBehindPin _
    | Unreadable _
    | Unplaced _ -> Refusal

/// Why an unplaced id is refused, and the remedy, in one sentence.
let private unplacedReason (id: string) =
    sprintf
        "%s is a Fuaran package whose producing repository this rule does not record. Read the repository from its nuspec on nuget.org and add the id to Producers in FuaranOneVersionPerFamily.fs; a family is never inferred from an id prefix."
        id

/// One line per verdict, naming every version it compared.
let describe (verdict: Verdict) : string =
    match verdict with
    | Aligned(f, forge, ui) -> sprintf "%s: floor %s, published Fuaran.UI tier floor %s — aligned." f forge ui
    | AheadCompatible(f, forge, ui) ->
        sprintf
            "%s: floor %s is ahead of the published Fuaran.UI tier's %s within one compatibility range — resolves, but the UI tier was built on the older release."
            f
            forge
            ui
    | AheadBreaking(f, forge, ui, release, ids) ->
        sprintf
            "%s: floor %s is ahead of %s, the floor the newest published Fuaran.UI (%s) was built against, across a breaking boundary. NuGet lifts the %s packages to %s for every consumer composing these packages beside Fuaran.UI %s, so a consumer that renders with Fuaran.UI.Renderer.Server (server) or Fuaran.UI.Renderer (Fable client) fails to build against a substrate its UI tier was not compiled for (the FS0193 class). Lower the floor, wait for a Fuaran.UI release built on %s, or declare the lead in docs/platform/open-core-boundary.md. Ids: %s."
            f
            forge
            ui
            release
            f
            forge
            release
            forge
            (String.concat ", " ids)
    | AheadDeclared(f, forge, ui, lead) ->
        sprintf
            "%s: floor %s is ahead of the published Fuaran.UI tier's %s under the lead declared in docs/platform/open-core-boundary.md. Broken until it closes: %s"
            f
            forge
            ui
            lead.BrokenShapes
    | Behind(f, forge, ui) ->
        sprintf
            "%s: the published Fuaran.UI tier is built on %s, ahead of this repository's floor %s across a breaking boundary; a consumer on that tier lifts %s under packages compiled against %s. The co-build probe decides whether it builds."
            f
            ui
            forge
            f
            forge
    | LeadNotNeeded(lead, reason) ->
        sprintf
            "the open lead for %s at %s (declared against Fuaran.UI %s) is not needed: %s. Record it closed in docs/platform/open-core-boundary.md."
            lead.Family
            lead.ForgeFloor
            lead.UiRelease
            reason
    | SnapshotBehindPin(id, pinned, release) ->
        sprintf
            "%s is pinned at %s, newer than the snapshotted Fuaran.UI release %s. Refresh the snapshot: dotnet run --project Build.fsproj -- RefreshFuaranUiFloors"
            id
            pinned
            release
    | Unreadable(what, value) -> sprintf "%s: `%s` is not a version this rule can read." what value
    | Unplaced(id, where) -> sprintf "%s: %s" where (unplacedReason id)

/// The rule.
let evaluate (pins: Pin list) (snapshot: UiSnapshot) (leads: Lead list) : Verdict list =
    let parsed what (v: string) =
        match SemVer.tryParse v with
        | Some s -> Ok s
        | None -> Error(Unreadable(what, v))

    let release = parsed "the snapshotted Fuaran.UI release" snapshot.Release

    let uiFloors = [
        for KeyValue(pkg, deps) in snapshot.Packages do
            for KeyValue(id, v) in deps do
                match familyOf id with
                | Some f when f <> UiFamily -> yield f, id, pkg, v
                | _ -> ()
    ]

    let forgePins =
        pins |> List.choose (fun p -> familyOf p.Id |> Option.map (fun f -> f, p))

    let unplaced = [
        for p in pins do
            if isFuaranId p.Id && (familyOf p.Id).IsNone then
                Unplaced(p.Id, "a Fuaran pin in Directory.Packages.props")
        for KeyValue(pkg, deps) in snapshot.Packages do
            for KeyValue(id, _) in deps do
                if isFuaranId id && (familyOf id).IsNone then
                    Unplaced(id, sprintf "a floor %s %s declares" pkg snapshot.Release)
    ]

    let unreadable = ResizeArray<Verdict>()

    let parseAll what (items: (string * 'a * string) list) =
        items
        |> List.choose (fun (key, payload, v) ->
            match parsed what v with
            | Ok s -> Some(key, payload, s)
            | Error u ->
                unreadable.Add u
                None)

    let forgeByFamily =
        forgePins
        |> List.filter (fun (f, _) -> f <> UiFamily)
        |> List.map (fun (f, p) -> f, p.Id, p.Version)
        |> parseAll "a Fuaran pin in Directory.Packages.props"
        |> List.groupBy (fun (f, _, _) -> f)
        |> List.map (fun (f, rows) ->
            let floor =
                rows
                |> List.map (fun (_, _, v) -> v)
                |> List.reduce (fun a b -> if SemVer.compare a b >= 0 then a else b)

            f, floor, rows |> List.map (fun (_, id, _) -> id))

    let uiByFamily =
        uiFloors
        |> List.map (fun (f, id, pkg, v) -> f, (id, pkg), v)
        |> parseAll "a floor in the Fuaran.UI snapshot"
        |> List.groupBy (fun (f, _, _) -> f)
        |> List.map (fun (f, rows) ->
            let floor =
                rows
                |> List.map (fun (_, _, v) -> v)
                |> List.reduce (fun a b -> if SemVer.compare a b <= 0 then a else b)

            f, (floor, rows |> List.map (fun (_, (id, _), _) -> id) |> List.distinct))
        |> Map.ofList

    let openLeads = leads |> List.filter (fun l -> l.ClosedBy.IsNone)
    let usedLeads = ResizeArray<Lead>()

    let sameVersion (a: string) (b: SemVer) =
        match SemVer.tryParse a with
        | Some a -> SemVer.compare a b = 0
        | None -> false

    let compared = [
        for f, forge, forgeIds in forgeByFamily do
            match uiByFamily.TryFind f with
            | None -> ()
            | Some(ui, uiIds) ->
                let fv, uv = SemVer.text forge, SemVer.text ui
                let c = SemVer.compare forge ui

                if c > 0 && SemVer.crossesBreakingBoundary forge ui then
                    match
                        openLeads
                        |> List.tryFind (fun l -> l.Family = f && sameVersion l.ForgeFloor forge)
                    with
                    | Some lead ->
                        usedLeads.Add lead
                        AheadDeclared(f, fv, uv, lead)
                    | None ->
                        let ids = (forgeIds @ uiIds) |> List.distinct |> List.sort
                        AheadBreaking(f, fv, uv, snapshot.Release, ids)
                elif c > 0 then
                    AheadCompatible(f, fv, uv)
                elif c < 0 && SemVer.crossesBreakingBoundary ui forge then
                    Behind(f, fv, uv)
                else
                    Aligned(f, fv, uv)
    ]

    let staleLeads = [
        for lead in openLeads do
            if not (usedLeads.Contains lead) then
                let forgeFloor =
                    forgeByFamily
                    |> List.tryFind (fun (f, _, _) -> f = lead.Family)
                    |> Option.map (fun (_, v, _) -> v)

                let reason =
                    match forgeFloor, uiByFamily.TryFind lead.Family with
                    | None, _ -> sprintf "this repository no longer pins a %s package" lead.Family
                    | _, None -> sprintf "the published Fuaran.UI tier no longer depends on %s" lead.Family
                    | Some fv, Some(uv, _) when not (sameVersion lead.ForgeFloor fv) ->
                        sprintf
                            "the floor is now %s, not the declared %s (a new lead is a new declaration)"
                            (SemVer.text fv)
                            lead.ForgeFloor
                    | Some _, Some(uv, _) ->
                        sprintf "Fuaran.UI %s is built on %s, which closes it" snapshot.Release (SemVer.text uv)

                yield LeadNotNeeded(lead, reason)
    ]

    let snapshotChecks =
        match release with
        | Error u -> [ u ]
        | Ok rel -> [
            for f, p in forgePins do
                if f = UiFamily then
                    match SemVer.tryParse p.Version with
                    | None -> Unreadable("a Fuaran.UI pin", p.Version)
                    | Some v when SemVer.compare v rel > 0 -> SnapshotBehindPin(p.Id, p.Version, snapshot.Release)
                    | Some _ -> ()
          ]

    unplaced @ List.ofSeq unreadable @ snapshotChecks @ compared @ staleLeads

/// The refusals among `verdicts`.
let refusals (verdicts: Verdict list) : Verdict list =
    verdicts |> List.filter (fun v -> severity v = Refusal)

// ─── Inputs ──────────────────────────────────────────────────────────────

/// Every `Fuaran.*` `PackageVersion` in a central-package-management props file,
/// with `$(Property)` versions resolved against the file's own properties. An
/// unresolvable property is an error rather than a skipped pin: a pin the rule
/// cannot read is a pin it cannot decide.
let pinsOfPackagesProps (text: string) : Result<Pin list, string list> =
    let doc = XDocument.Parse text
    let local (e: XElement) = e.Name.LocalName

    let properties =
        doc.Descendants()
        |> Seq.filter (fun e -> not (isNull e.Parent) && local e.Parent = "PropertyGroup" && not e.HasElements)
        |> Seq.map (fun e -> local e, e.Value.Trim())
        |> Map.ofSeq

    let reference = Regex(@"^\$\((?<name>[A-Za-z_][A-Za-z0-9_.-]*)\)$")

    let rows = [
        for e in doc.Descendants() do
            if local e = "PackageVersion" then
                let id = e.Attribute(XName.Get "Include")
                let version = e.Attribute(XName.Get "Version")

                if not (isNull id) && not (isNull version) && isFuaranId id.Value then
                    let raw = version.Value.Trim()
                    let m = reference.Match raw

                    if m.Success then
                        match properties.TryFind m.Groups["name"].Value with
                        | Some v -> Ok { Id = id.Value; Version = v }
                        | None -> Error(sprintf "%s: version %s names a property the file does not define" id.Value raw)
                    else
                        Ok { Id = id.Value; Version = raw }
    ]

    match
        rows
        |> List.choose (function
            | Error e -> Some e
            | Ok _ -> None)
    with
    | [] ->
        Ok(
            rows
            |> List.choose (function
                | Ok p -> Some p
                | Error _ -> None)
        )
    | errors -> Error errors

/// The `Fuaran.*` dependency floors a nuspec declares, across every target-framework
/// group (the lowest where groups disagree).
let floorsOfNuspec (xml: string) : Map<string, string> =
    let doc = XDocument.Parse xml

    doc.Descendants()
    |> Seq.filter (fun e -> e.Name.LocalName = "dependency")
    |> Seq.choose (fun e ->
        let id = e.Attribute(XName.Get "id")
        let version = e.Attribute(XName.Get "version")

        if isNull id || isNull version || not (isFuaranId id.Value) then
            None
        else
            // A nuspec range `[a, )` or `[a]` names its floor first.
            let v =
                version.Value.Trim().TrimStart('[', '(').Split(',').[0].TrimEnd(']', ')').Trim()

            Some(id.Value, v))
    |> Seq.groupBy fst
    |> Seq.map (fun (id, vs) ->
        let lowest =
            vs
            |> Seq.map snd
            |> Seq.sortWith (fun a b ->
                match SemVer.tryParse a, SemVer.tryParse b with
                | Some x, Some y -> SemVer.compare x y
                | _ -> String.CompareOrdinal(a, b))
            |> Seq.head

        id, lowest)
    |> Map.ofSeq

/// The newest RELEASE (no prerelease label) in a registry's version list.
let newestRelease (versions: string seq) : string option =
    versions
    |> Seq.choose (fun v -> SemVer.tryParse v |> Option.filter (fun s -> s.Label = ""))
    |> Seq.sortWith (fun a b -> SemVer.compare b a)
    |> Seq.tryHead
    |> Option.map SemVer.text

/// Which release a refresh records: the newest published one, or the one asked
/// for — refused when the registry does not serve it.
let chooseRelease (requested: string option) (published: string list) : Result<string, string> =
    match requested with
    | None ->
        match newestRelease published with
        | Some v -> Ok v
        | None -> Error "the registry lists no released Fuaran.UI version."
    | Some r ->
        let served =
            published
            |> List.exists (fun p ->
                match SemVer.tryParse p, SemVer.tryParse r with
                | Some a, Some b -> SemVer.compare a b = 0
                | _ -> p = r)

        if served then
            Ok r
        else
            Error(
                sprintf "Fuaran.UI %s is not published on the registry; a snapshot records a published release only." r
            )

/// Whether the snapshot records the newest published Fuaran.UI release.
type SnapshotStanding =
    /// The registry lists no newer release.
    | Newest
    /// A newer release is published: the one a consumer resolves today.
    | Older of newest: string
    /// The question could not be answered, and why.
    | Unknown of why: string

/// How `snapshot` stands against the versions the registry lists, or against
/// the reason it could not be asked.
let standingOf (snapshot: UiSnapshot) (published: Result<string list, string>) : SnapshotStanding =
    match published with
    | Error why -> Unknown why
    | Ok versions ->
        match newestRelease versions, SemVer.tryParse snapshot.Release with
        | None, _ -> Unknown "the registry lists no released Fuaran.UI version"
        | _, None -> Unknown(sprintf "the snapshot's release `%s` is not a version" snapshot.Release)
        | Some newest, Some held ->
            match SemVer.tryParse newest with
            | Some n when SemVer.compare n held > 0 -> Older newest
            | _ -> Newest

/// What a standing leaves untested, with the remedy; None when the snapshot is
/// the newest release.
let describeStanding (snapshot: UiSnapshot) (standing: SnapshotStanding) : string option =
    match standing with
    | Newest -> None
    | Older newest ->
        Some(
            sprintf
                "Fuaran.UI %s is published and fuaran-ui-floors.json names %s, so the release a consumer resolves today is not the one tested. Raise the Fuaran pins in Directory.Packages.props to Fuaran.UI %s and the substrate it is built on, run `dotnet run --project Build.fsproj -- RefreshFuaranUiFloors`, and commit both. `… -- VerifyFuaranPublishedConsumerBuild --ui-version %s` shows what breaks beside it."
                newest
                snapshot.Release
                newest
                newest
        )
    | Unknown why ->
        Some(
            sprintf
                "nuget.org did not say which Fuaran.UI release is the newest (%s), so whether fuaran-ui-floors.json, at %s, names it is not known. Run this again when nuget.org answers."
                why
                snapshot.Release
        )

/// The snapshot's committed JSON form: stable key order, so a refresh that finds
/// nothing new rewrites nothing.
let snapshotToJson (snapshot: UiSnapshot) (source: string) : string =
    use stream = new IO.MemoryStream()

    do
        use w = new Utf8JsonWriter(stream, JsonWriterOptions(Indented = true))
        w.WriteStartObject()
        w.WriteString("release", snapshot.Release)
        w.WriteString("source", source)
        w.WriteStartObject "packages"

        for KeyValue(pkg, deps) in snapshot.Packages do
            w.WriteStartObject pkg

            for KeyValue(id, v) in deps do
                w.WriteString(id, v)

            w.WriteEndObject()

        w.WriteEndObject()
        w.WriteEndObject()

    Text.Encoding.UTF8.GetString(stream.ToArray()).Replace("\r\n", "\n") + "\n"

let snapshotOfJson (text: string) : Result<UiSnapshot, string> =
    try
        use doc = JsonDocument.Parse text
        let root = doc.RootElement

        match root.TryGetProperty "release", root.TryGetProperty "packages" with
        | (true, release), (true, packages) when packages.ValueKind = JsonValueKind.Object ->
            let pkgs =
                packages.EnumerateObject()
                |> Seq.map (fun p ->
                    p.Name,
                    (p.Value.EnumerateObject()
                     |> Seq.map (fun d -> d.Name, d.Value.GetString())
                     |> Map.ofSeq))
                |> Map.ofSeq

            if pkgs.IsEmpty then
                Error "the snapshot lists no Fuaran.UI tier package."
            else
                Ok {
                    Release = release.GetString()
                    Packages = pkgs
                }
        | _ -> Error "the snapshot needs a `release` string and a `packages` object."
    with ex ->
        Error(sprintf "the snapshot is not valid JSON: %s" ex.Message)

/// The heading the lead declaration lives under in `open-core-boundary.md`.
[<Literal>]
let LeadsHeading = "### Declared leads"

/// The lead table under `LeadsHeading`: columns `Family`, `Floor here`,
/// `Fuaran.UI release`, `Its floor`, `Status` (`open`, or `closed by Fuaran.UI <v>`)
/// and `Broken until closed`, matched by header text, backticks stripped. A missing
/// section is an error: a deleted declaration must not read as "no leads".
let leadsOfMarkdown (text: string) : Result<Lead list, string> =
    let lines = text.Replace("\r\n", "\n").Split '\n'

    match lines |> Array.tryFindIndex (fun l -> l.Trim() = LeadsHeading) with
    | None -> Error(sprintf "no `%s` section — the lead declaration is missing." LeadsHeading)
    | Some start ->
        let section =
            lines
            |> Array.skip (start + 1)
            |> Array.takeWhile (fun l -> not (l.StartsWith "#"))

        let cells (l: string) =
            l.Trim().Trim('|').Split '|' |> Array.map (fun c -> c.Trim().Replace("`", ""))

        let table = section |> Array.filter (fun l -> l.TrimStart().StartsWith "|")

        if table.Length < 2 then
            Error(sprintf "the `%s` section holds no table." LeadsHeading)
        else
            let header = cells table[0] |> Array.map _.ToLowerInvariant()

            let column name =
                header |> Array.tryFindIndex (fun h -> h = name)

            let wanted = [
                "family"
                "floor here"
                "fuaran.ui release"
                "its floor"
                "status"
                "broken until closed"
            ]

            match wanted |> List.filter (fun w -> (column w).IsNone) with
            | _ :: _ as missing -> Error(sprintf "the lead table lacks column(s): %s." (String.concat ", " missing))
            | [] ->
                let at name (row: string[]) =
                    let i = (column name).Value
                    if i < row.Length then row[i] else ""

                table
                |> Array.skip 2
                |> Array.map cells
                |> Array.fold
                    (fun acc row ->
                        match acc with
                        | Error e -> Error e
                        | Ok leads ->
                            let status = at "status" row
                            let lowered = status.ToLowerInvariant()

                            let closedBy =
                                if lowered = "open" then
                                    Ok None
                                elif lowered.StartsWith "closed by fuaran.ui " then
                                    Ok(Some(status.Substring("closed by Fuaran.UI ".Length).Trim()))
                                else
                                    Error(
                                        sprintf
                                            "lead %s: status `%s` is neither `open` nor `closed by Fuaran.UI <version>`."
                                            (at "family" row)
                                            status
                                    )

                            closedBy
                            |> Result.map (fun c ->
                                leads
                                @ [
                                    {
                                        Family = at "family" row
                                        ForgeFloor = at "floor here" row
                                        UiRelease = at "fuaran.ui release" row
                                        UiFloor = at "its floor" row
                                        ClosedBy = c
                                        BrokenShapes = at "broken until closed" row
                                    }
                                ]))
                    (Ok [])

// ─── One substrate version per restore graph ─────────────────────────────

/// The families released as one lockstep line, whose packages a restore graph
/// holds at ONE version. NuGet resolves one version per package id, never per
/// family, so a graph can hold `Fuaran.Core.Column` 0.46.0 beside
/// `Fuaran.Core.AiSurface` 0.44.1: a package built on the older Core running
/// over the newer one, a combination neither release was tested as. These are the
/// repositories every Fuaran release is built on: the core, and the three compute
/// repositories, each on its own version line.
let substrateFamilies = [
    "fuaran-core"
    "fuaran-core-compute"
    "fuaran-compute-math"
    "fuaran-compute-geometric-algebra"
]

/// A substrate family one restore graph holds at more than one version.
type MixedGraph = {
    /// The project whose graph it is, as the caller names it.
    Project: string
    Family: string
    /// The family's newest version in the graph.
    Newest: string
    /// The family's packages resolved at the newest version.
    AtNewest: string list
    /// Every package of the family resolved at an older version, with it.
    Older: (string * string) list
}

/// The restore graphs a `project.assets.json` records, one per target
/// framework (a runtime-specific target repeats its framework's graph and is
/// skipped), each as the package ids and versions it resolved.
let graphsOfAssets (json: string) : Result<(string * (string * string) list) list, string> =
    try
        use doc = JsonDocument.Parse json

        match doc.RootElement.TryGetProperty "targets" with
        | false, _ -> Error "the assets file has no `targets`"
        | true, targets ->
            Ok [
                for target in targets.EnumerateObject() do
                    if not (target.Name.Contains '/') then
                        target.Name,
                        [
                            for entry in target.Value.EnumerateObject() do
                                match entry.Value.TryGetProperty "type" with
                                | true, kind when kind.GetString() = "package" ->
                                    match entry.Name.Split('/', 2) with
                                    | [| id; version |] -> id, version
                                    | _ -> entry.Name, ""
                                | _ -> ()
                        ]
            ]
    with :? JsonException as e ->
        Error(sprintf "the assets file is not JSON: %s" e.Message)

/// The substrate families `graph` (a project's resolved package ids and
/// versions) holds at more than one version.
let mixedFamilies (project: string) (graph: (string * string) list) : MixedGraph list =
    let newestFirst (a: string) (b: string) =
        match SemVer.tryParse a, SemVer.tryParse b with
        | Some x, Some y -> SemVer.compare y x
        | _ -> String.CompareOrdinal(b, a)

    substrateFamilies
    |> List.choose (fun family ->
        let members = graph |> List.filter (fun (id, _) -> familyOf id = Some family)

        match members |> List.map snd |> List.distinct |> List.sortWith newestFirst with
        | newest :: _ :: _ ->
            Some {
                Project = project
                Family = family
                Newest = newest
                AtNewest = members |> List.filter (fun (_, v) -> v = newest) |> List.map fst |> List.sort
                Older = members |> List.filter (fun (_, v) -> v <> newest) |> List.sort
            }
        | _ -> None)

/// One line naming the project, each package resolved at an older version and
/// the version the rest of its family resolves at.
let describeMixed (m: MixedGraph) : string =
    let older =
        m.Older |> List.map (fun (id, v) -> sprintf "%s %s" id v) |> String.concat ", "

    let atNewest =
        match m.AtNewest with
        | first :: second :: _ :: _ -> sprintf "%s, %s and %d more" first second (m.AtNewest.Length - 2)
        | ids -> String.concat ", " ids

    sprintf
        "%s: its restore graph holds the %s packages at more than one version: %s beside %s %s (%s). Raise whatever depends on the older version to a release built on %s %s."
        m.Project
        m.Family
        older
        m.Family
        m.Newest
        atNewest
        m.Family
        m.Newest

/// One refusal line per Fuaran package in `graph` whose producing repository
/// `Producers` does not record: a graph the rule cannot place is a graph it
/// cannot decide.
let unplacedInGraph (project: string) (graph: (string * string) list) : string list =
    graph
    |> List.filter (fun (id, _) -> isFuaranId id && (familyOf id).IsNone)
    |> List.sort
    |> List.map (fun (id, version) ->
        sprintf "%s: its restore graph holds %s %s. %s" project id version (unplacedReason id))

// ─── The co-build probe's scaffold ───────────────────────────────────────

/// The scratch consumer the co-build probe restores, builds, runs and
/// Fable-compiles: the fact tier and every package that emits a chart beside the
/// published Fuaran-UI renderers, server and client, the shapes that failed. Pure
/// text, so the probe's inputs are checked offline.
module PublishedConsumerBuild =

    /// The ToolUp packages the consumer composes on its server: the fact tier,
    /// and the two packages whose assemblies build charts.
    let serverToolUpPackages = [ "ToolUp.Facts.Presentation.Server"; "ToolUp.InterPlatform" ]
    let clientToolUpPackages = [ "ToolUp.Facts.Client" ]

    /// Each half's packages, the ToolUp ones beside their Fuaran-UI half.
    let serverPackages =
        serverToolUpPackages @ [ "Fuaran.UI"; "Fuaran.UI.Renderer.Server" ]

    let clientPackages = clientToolUpPackages @ [ "Fuaran.UI.Renderer" ]

    /// Every chart kind the packed assemblies emit, each built by `serverSource`.
    /// `ToolUp.Platform.Build.Tests` holds the list to the kinds `src/` names.
    let chartKinds = [ "Bar"; "Line"; "Scatter" ]

    /// Only the probe's own feed and nuget.org: `<clear />` drops every source a
    /// parent nuget.config would otherwise merge in, so nothing resolves from a
    /// machine's local feed.
    let nugetConfig (ownFeed: string option) : string =
        let own =
            match ownFeed with
            | Some dir -> sprintf "    <add key=\"own-packs\" value=\"%s\" />\n" (Security.SecurityElement.Escape dir)
            | None -> ""

        "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<configuration>\n  <packageSources>\n    <clear />\n"
        + own
        + "    <add key=\"nuget.org\" value=\"https://api.nuget.org/v3/index.json\" />\n  </packageSources>\n</configuration>\n"

    let private project (sdkComment: string) toolUpVersion uiVersion (packages: string list) (sources: string list) =
        let refs =
            packages
            |> List.map (fun id ->
                let version = if isFuaranId id then uiVersion else toolUpVersion
                sprintf "    <PackageReference Include=\"%s\" Version=\"%s\" />" id version)
            |> String.concat "\n"

        let compiles =
            sources
            |> List.map (sprintf "    <Compile Include=\"%s\" />")
            |> String.concat "\n"

        sprintf
            "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <!-- %s -->\n  <PropertyGroup>\n    <OutputType>Exe</OutputType>\n    <TargetFramework>net10.0</TargetFramework>\n    <ManagePackageVersionsCentrally>false</ManagePackageVersionsCentrally>\n    <TreatWarningsAsErrors>false</TreatWarningsAsErrors>\n    <WarningsAsErrors>NU1603;NU1605</WarningsAsErrors>\n  </PropertyGroup>\n  <ItemGroup>\n%s\n  </ItemGroup>\n  <ItemGroup>\n%s\n  </ItemGroup>\n</Project>\n"
            sdkComment
            compiles
            refs

    /// The server half: a page rendered and encoded through the published server
    /// renderer, and each chart the packed assemblies build.
    let serverProject (toolUpVersion: string) (uiVersion: string) : string =
        project
            "co-build probe: the fact tier and the chart builders beside the published Fuaran-UI server renderer"
            toolUpVersion
            uiVersion
            serverPackages
            [ "Program.fs" ]

    /// Runs every case and reports each, so one missing member never hides the
    /// next. A chart case fails when the packed code draws something other than
    /// the kind it names: a builder that answers with a callout has not run the
    /// chart path.
    let serverSource: string =
        """module PublishedConsumerBuild.Server

open System
open Fuaran.UI
open Fuaran.UI.Types
open ToolUp.Facts
open ToolUp.Facts.Presentation
open ToolUp.InterPlatform

let page () : Node<obj> =
    Fuaran.heading "co-build" {
        Defaults.heading with
            Level = 1
            Text = TextSource.Literal "co-build"
    }

let day (d: int) = DateTime(2026, 10, d, 0, 0, 0, DateTimeKind.Utc)

let point (subject: string) (d: int) (value: decimal) : FactSeriesPoint = {
    Subject = "site/" + subject
    SubjectPath = [ subject ]
    PeriodFrom = day d
    PeriodTo = day (d + 1)
    PeriodLabel = None
    Value = Some value
    Rendering = Some(string value)
    FactId = sprintf "fact-%s-%d" subject d
    AsOf = day 20
    Freshness = "fresh"
    Withheld = false
}

let series: FactSeries = {
    TableId = "co.build"
    Metric = "revenue"
    SubjectPrefix = []
    SubjectLevel = "site"
    PeriodFrom = day 1
    PeriodTo = day 4
    DisplayFormat = ""
    RollUp = ""
    Points = [ for d in 1..3 do point "north" d 100m; point "south" d 200m ]
    MaxPoints = 2000
    WithheldCount = 0
    Withheld = []
    View = None
    Grain = FactPeriodGrain.Native
}

let presentation (kind: PresentationKind) () : Node<obj> =
    let request: PresentationRequest = {
        Kind = kind
        TableId = "co.build"
        Metrics = [ "revenue" ]
        SubjectPrefix = []
        SubjectLevel = None
        Period = PresentationPeriod.Ending(day 3, 3)
        CompareTo = None
        Title = None
        Annotations = []
        View = None
    }

    match Presentation.build request [ SeriesAnswer.Answered series ] with
    | Ok block -> block.Node
    | Error defect -> failwith (PresentationDefect.describe defect)

let fit (diagnostic: string) (shape: OutputShape) (cells: (string * int * float option) list) () : Node<obj> =
    let declaration: FitDiagnosticDeclaration = {
        Bins = None
        Points = []
        Precision = 0.01m
        ResidualThreshold = None
        LeverageThreshold = None
    }

    let answer =
        FitDiagnosticAnswer.Named {
            Shape = shape
            Cells = [ for label, count, value in cells -> { Label = label; Count = count; Value = value } ]
            Withheld = []
        }

    match FitDiagnosticCharts.toChart "fit" diagnostic declaration answer with
    | Ok { Chart = Some node } -> node
    | Ok drawn -> failwithf "nothing was drawn: %A" drawn.Notes
    | Error refusal -> failwith (FitDiagnosticChartRefusal.describe refusal)

let rec charts (node: Node<obj>) : ChartKind list =
    match node.Kind with
    | NodeKind.Chart spec -> [ spec.Kind ]
    | NodeKind.Box spec -> spec.Children |> List.collect charts
    | _ -> []

/// Build, then encode: .NET binds a member at the first call, so each call the
/// packed code makes is made here.
let attempt (name: string) (build: unit -> Node<obj>) (expected: ChartKind list) : bool =
    try
        let node = build ()
        let wire = Generated.encodeNode node

        if charts node <> expected then
            eprintfn "%s: drew %A, not %A" name (charts node) expected
            false
        else
            printfn "%s: %d characters of wire JSON" name wire.Length
            true
    with e ->
        eprintfn "%s: %O" name e
        false

[<EntryPoint>]
let main _ =
    let html =
        Fuaran.UI.Renderer.Server.Render.render Fuaran.UI.Renderer.BindingResolver.empty (page ())

    printfn "%d %s" html.Length typeof<FactBrowseSlice.Held>.Name

    let passed = [
        attempt "page" page []
        attempt "trend" (presentation PresentationKind.Trend) [ ChartKind.Line ]
        attempt "breakdown" (presentation PresentationKind.Breakdown) [ ChartKind.Bar ]
        attempt
            "residual histogram"
            (fit FitDiagnostics.ResidualHistogram Histogram [ "[-1,0)", 20, None; "[0,1)", 22, None ])
            [ ChartKind.Bar ]
        attempt
            "residual summary"
            (fit FitDiagnostics.ResidualSummaryByBin Aggregate [ "[0,1)", 15, Some 0.1; "[1,2)", 14, Some 0.2 ])
            [ ChartKind.Line ]
        attempt
            "quantile comparison"
            (fit FitDiagnostics.QuantileComparison Aggregate [ "0.25", 15, Some -0.9; "0.75", 15, Some 1.1 ])
            [ ChartKind.Scatter ]
    ]

    if List.contains false passed then 1 else 0
"""

    /// The client half: the fact browse's local refinement and a node drawn
    /// through the published browser renderer, compiled by Fable.
    let clientProject (toolUpVersion: string) (uiVersion: string) : string =
        project
            "co-build probe: the fact tier beside the published Fuaran-UI browser renderer, Fable-compiled"
            toolUpVersion
            uiVersion
            clientPackages
            [ "App.fs" ]

    let clientSource: string =
        String.concat "\n" [
            "module PublishedConsumerBuild.Client"
            ""
            "open Fuaran.UI"
            "open Fuaran.UI.Types"
            ""
            "let page: Node<obj> ="
            "    Fuaran.heading \"co-build\" {"
            "        Defaults.heading with"
            "            Level = 1"
            "            Text = TextSource.Literal \"co-build\""
            "    }"
            ""
            "let element = Fuaran.UI.Renderer.Render.renderWithSources Fuaran.UI.Renderer.BindingResolver.empty ignore page"
            "let model = ToolUp.Facts.Client.FactBrowseModel.empty"
            ""
        ]

    /// The probe runs Fable from the consumer's own directory, under its own tool
    /// manifest, pinned to the version the repository's Fable samples use.
    let toolManifest (fableVersion: string) : string =
        sprintf
            "{\n  \"version\": 1,\n  \"isRoot\": true,\n  \"tools\": {\n    \"fable\": {\n      \"version\": \"%s\",\n      \"commands\": [ \"fable\" ],\n      \"rollForward\": false\n    }\n  }\n}\n"
            fableVersion

    /// The server half is run as well as built: .NET binds a member at first call,
    /// so a mismatch the compiler never touched surfaces when the packed code runs.
    let serverAssembly = "bin/Debug/net10.0/PublishedConsumerBuild.Server.dll"

    /// Each missing member or type a failed run names, as the runtime's own
    /// exception spells it. The runtime writes a nested type without its namespace
    /// (`Void ChartSpec`1..ctor(…)`), so the text cannot say which assembly lacks
    /// it; the scan of the same graph does.
    let missingMembers (output: string) : string list =
        Regex.Matches(output, @"(MissingMethodException|MissingFieldException|TypeLoadException): [^\r\n]+")
        |> Seq.map _.Value.Trim()
        |> Seq.distinct
        |> List.ofSeq

    /// Whether a failed step's output is the substrate-mismatch class this probe
    /// exists for, so a red run says so rather than leaving a reader to grep. Three
    /// shapes, one cause: FS0193 on .NET; an error inside a published Fuaran
    /// package's own sources under Fable (it compiles them against the substrate
    /// the consumer resolved); a member or type missing at run time.
    let isSubstrateMismatch (output: string) : bool =
        output.Contains "FS0193"
        || Regex.IsMatch(output, @"did not contain the (namespace, module or type|type)")
        || Regex.IsMatch(output, @"fable_modules[\\/]Fuaran\.[^\\/\r\n]+[\\/][^\r\n]*error")
        || not (missingMembers output).IsEmpty